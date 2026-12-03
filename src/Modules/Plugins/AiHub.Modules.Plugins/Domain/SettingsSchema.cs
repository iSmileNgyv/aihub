using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiHub.Modules.Plugins.Domain;

internal enum ProjectOverride
{
    None,
    Any,
    Tighten,
}

/// <summary>The subset of JSON Schema that plugin settings support, plus secret / x-project / x-stricter.</summary>
internal static class SettingsSchema
{
    private static readonly string[] Types = ["string", "number", "integer", "boolean", "array", "object"];
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    public static IReadOnlyDictionary<string, JsonElement> Properties(JsonElement? schema)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (schema is { } root && root.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in props.EnumerateObject())
            {
                result[property.Name] = property.Value;
            }
        }

        return result;
    }

    public static bool IsSecret(JsonElement property) =>
        property.TryGetProperty("secret", out var value) && value.ValueKind == JsonValueKind.True;

    public static ProjectOverride Override(JsonElement property) =>
        property.TryGetProperty("x-project", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() switch { "any" => ProjectOverride.Any, "tighten" => ProjectOverride.Tighten, _ => ProjectOverride.None }
            : ProjectOverride.None;

    public static IEnumerable<string> ValidateSchema(JsonElement schema)
    {
        if (!schema.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "object")
        {
            yield return "The settings schema must have type \"object\".";
        }

        foreach (var (name, property) in Properties(schema))
        {
            if (property.ValueKind != JsonValueKind.Object)
            {
                yield return $"{name}: must be an object.";
                continue;
            }

            var propertyType = property.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (propertyType is null || !Types.Contains(propertyType))
            {
                yield return $"{name}: type must be one of {string.Join(", ", Types)}.";
                continue;
            }

            if (IsSecret(property) && propertyType != "string")
            {
                yield return $"{name}: a secret must be a string.";
            }

            if (property.TryGetProperty("x-project", out var mode) && (mode.ValueKind != JsonValueKind.String || mode.GetString() is not ("none" or "any" or "tighten")))
            {
                yield return $"{name}: x-project must be none, any or tighten.";
            }

            if (Override(property) == ProjectOverride.Tighten && (IsSecret(property) || StricterOf(property) is null))
            {
                yield return $"{name}: tighten needs a boolean, number, array or ordered enum property (not a secret).";
            }
        }
    }

    /// <summary>The direction in which a project may move a "tighten" value; null when the type cannot be tightened.</summary>
    public static string? StricterOf(JsonElement property)
    {
        var explicitValue = property.TryGetProperty("x-stricter", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        if (explicitValue is "higher" or "lower" or "true" or "false" or "subset" or "later")
        {
            return explicitValue;
        }

        var type = property.TryGetProperty("type", out var t) ? t.GetString() : null;
        return type switch
        {
            "boolean" => "true",
            "number" or "integer" => "lower",
            "array" => "subset",
            _ when property.TryGetProperty("enum", out _) => "later",
            _ => null,
        };
    }

    public static Dictionary<string, JsonElement> Defaults(JsonElement? schema) =>
        Properties(schema).Where(p => p.Value.TryGetProperty("default", out _)).ToDictionary(p => p.Key, p => p.Value.GetProperty("default").Clone());

    /// <summary>Validates values (secrets included in <paramref name="values"/>) against the schema; <paramref name="requireRequired"/> checks the top-level required list.</summary>
    public static Dictionary<string, string[]> Validate(JsonElement? schema, IReadOnlyDictionary<string, JsonElement> values, bool requireRequired,
        IReadOnlySet<string>? present = null)
    {
        var errors = new Dictionary<string, string[]>();
        var properties = Properties(schema);
        foreach (var (key, value) in values)
        {
            var path = "values." + key;
            if (!properties.TryGetValue(key, out var property))
            {
                errors[path] = ["Unknown setting."];
                continue;
            }

            var problems = new List<string>();
            ValidateValue(property, value, problems);
            if (problems.Count > 0)
            {
                errors[path] = [.. problems];
            }
        }

        if (requireRequired && schema is { } root && root.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
        {
            foreach (var name in required.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!))
            {
                if (!values.ContainsKey(name) && present?.Contains(name) != true)
                {
                    errors["values." + name] = ["This setting is required."];
                }
            }
        }

        return errors;
    }

    private static void ValidateValue(JsonElement schema, JsonElement value, List<string> problems)
    {
        var type = schema.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        var ok = type switch
        {
            "string" => value.ValueKind == JsonValueKind.String,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            "array" => value.ValueKind == JsonValueKind.Array,
            "object" => value.ValueKind == JsonValueKind.Object,
            _ => true,
        };
        if (!ok)
        {
            problems.Add($"Expected {type}.");
            return;
        }

        if (schema.TryGetProperty("enum", out var allowed) && allowed.ValueKind == JsonValueKind.Array
            && !allowed.EnumerateArray().Any(x => Same(x, value)))
        {
            problems.Add("Not one of the allowed values.");
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            var number = value.GetDouble();
            if (schema.TryGetProperty("minimum", out var min) && min.ValueKind == JsonValueKind.Number && number < min.GetDouble())
            {
                problems.Add($"Must be at least {min.GetRawText()}.");
            }

            if (schema.TryGetProperty("maximum", out var max) && max.ValueKind == JsonValueKind.Number && number > max.GetDouble())
            {
                problems.Add($"Must be at most {max.GetRawText()}.");
            }
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()!;
            if (schema.TryGetProperty("minLength", out var minLength) && minLength.TryGetInt32(out var lo) && text.Length < lo)
            {
                problems.Add($"Use at least {lo} characters.");
            }

            if (schema.TryGetProperty("maxLength", out var maxLength) && maxLength.TryGetInt32(out var hi) && text.Length > hi)
            {
                problems.Add($"Use at most {hi} characters.");
            }

            if (schema.TryGetProperty("pattern", out var pattern) && pattern.ValueKind == JsonValueKind.String && !MatchesPattern(pattern.GetString()!, text))
            {
                problems.Add("Does not match the required pattern.");
            }
        }

        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in value.EnumerateArray())
            {
                ValidateValue(items, item, problems);
            }
        }

        if (value.ValueKind == JsonValueKind.Object && schema.TryGetProperty("properties", out var nested) && nested.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                if (nested.TryGetProperty(property.Name, out var child))
                {
                    ValidateValue(child, property.Value, problems);
                }
                else if (schema.TryGetProperty("additionalProperties", out var extra) && extra.ValueKind == JsonValueKind.False)
                {
                    problems.Add($"Unknown field {property.Name}.");
                }
            }
        }
    }

    private static bool MatchesPattern(string pattern, string text)
    {
        try
        {
            return Regex.IsMatch(text, pattern, RegexOptions.None, RegexTimeout);
        }
        catch (Exception exception) when (exception is ArgumentException or RegexMatchTimeoutException)
        {
            return false;
        }
    }

    public static bool Same(JsonElement a, JsonElement b) => a.ValueKind == b.ValueKind && a.GetRawText() == b.GetRawText()
        || a.ValueKind == JsonValueKind.Number && b.ValueKind == JsonValueKind.Number && a.GetDouble() == b.GetDouble();

    /// <summary>True when <paramref name="project"/> is at least as strict as <paramref name="tenant"/> in the property's direction.</summary>
    public static bool IsTighter(JsonElement property, JsonElement tenant, JsonElement project)
    {
        switch (StricterOf(property))
        {
            case "true":
                return project.ValueKind == JsonValueKind.True || tenant.ValueKind != JsonValueKind.True;
            case "false":
                return project.ValueKind == JsonValueKind.False || tenant.ValueKind != JsonValueKind.False;
            case "higher":
                return project.GetDouble() >= tenant.GetDouble();
            case "lower":
                return project.GetDouble() <= tenant.GetDouble();
            case "subset":
                return project.EnumerateArray().All(p => tenant.EnumerateArray().Any(t => Same(t, p)));
            case "later":
                var order = property.GetProperty("enum").EnumerateArray().ToList();
                return order.FindIndex(x => Same(x, project)) >= order.FindIndex(x => Same(x, tenant));
            default:
                return false;
        }
    }
}
