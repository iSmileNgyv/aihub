using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;

namespace AiHub.Modules.Projects.EnvVars;

internal static class EnvNames
{
    public const string Development = "development";
    public const string Staging = "staging";
    public const string Production = "production";
    public static readonly string[] All = [Development, Staging, Production];
}

internal static class EnvKinds
{
    public const string Plain = "plain";
    public const string Secret = "secret";
}

internal static class EnvActions
{
    public const string Reveal = "reveal";
    public const string Create = "create";
    public const string Update = "update";
    public const string Delete = "delete";
    public const string Import = "import";
    public const string Export = "export";
}

internal sealed class EnvVarRow
{
    internal const string IdPrefix = "env";

    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string ProjectId { get; init; }
    public required string Environment { get; init; }
    public required string Name { get; init; }
    public required string Kind { get; set; }

    /// <summary>The value for <c>plain</c> variables; always null for secrets.</summary>
    public string? Value { get; set; }

    /// <summary>The data-protected value of a secret; always null for plain variables.</summary>
    public string? ProtectedValue { get; set; }

    /// <summary>Only a variable with this flag may reach the agent process; default false (the agent sees the name only).</summary>
    public bool AgentAccess { get; set; }

    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

/// <summary>Every reveal, change and export of a variable; never holds a value.</summary>
internal sealed class EnvAuditRow
{
    internal const string IdPrefix = "eau";

    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string ProjectId { get; init; }
    public required string Environment { get; init; }
    public string? Name { get; init; }
    public required string Action { get; init; }
    public required string ActorId { get; init; }
    public required DateTimeOffset At { get; init; }
}

/// <summary>Encrypts secret values with the shared data-protection key ring (same master key as model credentials), bound to tenant and project.</summary>
internal sealed class EnvVault(IDataProtectionProvider protection)
{
    internal const string Purpose = "AiHub.Projects.EnvSecret.v1";

    public string Protect(EnvVarRow row, string value) => Protector(row.TenantId, row.ProjectId, row.Id).Protect(value);

    public string Unprotect(EnvVarRow row) =>
        row.ProtectedValue is null ? string.Empty : Protector(row.TenantId, row.ProjectId, row.Id).Unprotect(row.ProtectedValue);

    /// <summary>The plain text value of any row.</summary>
    public string ValueOf(EnvVarRow row) => row.Kind == EnvKinds.Secret ? Unprotect(row) : row.Value ?? string.Empty;

    private IDataProtector Protector(string tenantId, string projectId, string id) => protection.CreateProtector(Purpose, tenantId, projectId, id);
}

internal sealed record ParsedEnvEntry(string Name, string Value, string SuggestedKind, int Line);

internal sealed record ParsedEnv(IReadOnlyList<ParsedEnvEntry> Entries, IReadOnlyList<string> Errors);

/// <summary>Parses <c>.env</c> text (dotenv rules) and writes the compose <c>env_file</c> format.</summary>
internal static partial class EnvFormat
{
    public const int MaxEntries = 500;
    public const int MaxValueLength = 32 * 1024;

    private static readonly string[] SecretHints = ["SECRET", "PASSWORD", "PASSWD", "TOKEN", "KEY", "PRIVATE", "CREDENTIAL", "AUTH", "DSN", "SALT", "PWD", "CONNECTION"];

    private static readonly string[] PublicPrefixes = ["NEXT_PUBLIC_", "VITE_", "PUBLIC_", "REACT_APP_"];

    public static bool ValidName(string name) => name.Length is > 0 and <= 128 && NamePattern().IsMatch(name);

    /// <summary>Names that look like keys, tokens, passwords or connection strings with credentials are secrets; the rest is plain config.</summary>
    public static string SuggestKind(string name, string value)
    {
        var upper = name.ToUpperInvariant();
        if (PublicPrefixes.Any(x => upper.StartsWith(x, StringComparison.Ordinal)))
        {
            return EnvKinds.Plain;
        }

        if (upper.EndsWith("_URL", StringComparison.Ordinal) || upper.EndsWith("_URI", StringComparison.Ordinal))
        {
            return value.Contains('@') ? EnvKinds.Secret : EnvKinds.Plain;
        }

        return SecretHints.Any(upper.Contains) ? EnvKinds.Secret : EnvKinds.Plain;
    }

    public static ParsedEnv Parse(string text)
    {
        var entries = new List<ParsedEnvEntry>();
        var errors = new List<string>();
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (line.StartsWith("export ", StringComparison.Ordinal))
            {
                line = line[7..].TrimStart();
            }

            var eq = line.IndexOf('=', StringComparison.Ordinal);
            var name = eq < 0 ? line : line[..eq].Trim();
            if (eq < 0 || !ValidName(name))
            {
                errors.Add($"Line {i + 1}: expected NAME=value.");
                continue;
            }

            var rest = line[(eq + 1)..].TrimStart();
            string value;
            if (rest.Length > 0 && (rest[0] == '"' || rest[0] == '\''))
            {
                var quote = rest[0];
                var builder = new StringBuilder();
                var j = 1;
                var closed = false;
                var current = i;
                var buffer = rest;
                while (true)
                {
                    for (; j < buffer.Length; j++)
                    {
                        if (buffer[j] == quote)
                        {
                            closed = true;
                            break;
                        }

                        if (quote == '"' && buffer[j] == '\\' && j + 1 < buffer.Length)
                        {
                            j++;
                            builder.Append(buffer[j] switch { 'n' => '\n', 'r' => '\r', 't' => '\t', var c => c });
                            continue;
                        }

                        builder.Append(buffer[j]);
                    }

                    if (closed || current + 1 >= lines.Length)
                    {
                        break;
                    }

                    builder.Append('\n');
                    current++;
                    buffer = lines[current];
                    j = 0;
                }

                if (!closed)
                {
                    errors.Add($"Line {i + 1}: unterminated quote.");
                    continue;
                }

                i = current;
                value = builder.ToString();
            }
            else
            {
                var hash = rest.IndexOf(" #", StringComparison.Ordinal);
                value = (hash < 0 ? rest : rest[..hash]).Trim();
            }

            if (value.Length > MaxValueLength)
            {
                errors.Add($"Line {i + 1}: value is too long.");
                continue;
            }

            entries.RemoveAll(x => x.Name == name);
            entries.Add(new ParsedEnvEntry(name, value, SuggestKind(name, value), i + 1));
        }

        if (entries.Count > MaxEntries)
        {
            errors.Add($"At most {MaxEntries} variables per import.");
            entries.RemoveRange(MaxEntries, entries.Count - MaxEntries);
        }

        return new ParsedEnv(entries, errors);
    }

    /// <summary>One compose <c>env_file</c> line. Single quotes keep compose from interpolating; values with a quote or newline use escaped double quotes.</summary>
    public static string Line(string name, string value)
    {
        if (!value.Contains('\'') && !value.Contains('\n') && !value.Contains('\r'))
        {
            return $"{name}='{value}'";
        }

        var escaped = value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal).Replace("$", "\\$", StringComparison.Ordinal);
        return $"{name}=\"{escaped}\"";
    }

    public static string File(IEnumerable<KeyValuePair<string, string>> values) =>
        string.Concat(values.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => Line(x.Key, x.Value) + "\n"));

    /// <summary>Plain variables as <c>.env</c> text for export (secrets are never exported).</summary>
    public static string Export(IEnumerable<KeyValuePair<string, string>> plain) => File(plain);

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex NamePattern();
}
