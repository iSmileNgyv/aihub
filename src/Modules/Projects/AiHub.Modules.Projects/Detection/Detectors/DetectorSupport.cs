using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiHub.Modules.Projects.Detection.Detectors;

/// <summary>One app a detector found in a folder.</summary>
internal sealed record DetectedApp(
    string StackId,
    string Role,
    string Path,
    int Port,
    bool Preview,
    double Confidence,
    Dictionary<string, string> Runtime,
    string Evidence,
    string? Question = null,
    IReadOnlyList<string>? Options = null);

internal interface IStackDetector
{
    string StackId { get; }

    /// <summary>Files (repo-relative) worth reading for <paramref name="directory"/>, decided from the tree alone.</summary>
    IEnumerable<string> FilesToRead(RepoSnapshot repo, string directory);

    DetectedApp? Detect(RepoSnapshot repo, string directory);
}

internal sealed class PackageJson
{
    private PackageJson(JsonElement root) => Root = root;

    public JsonElement Root { get; }

    public static PackageJson? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            var document = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            return document.RootElement.ValueKind == JsonValueKind.Object ? new PackageJson(document.RootElement.Clone()) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public bool HasDependency(string name) => Section("dependencies", name) || Section("devDependencies", name);

    public bool HasScript(string name) => Section("scripts", name);

    public string? Dependency(string name) => Value("dependencies", name) ?? Value("devDependencies", name);

    public string? NodeEngine() =>
        Root.TryGetProperty("engines", out var engines) && engines.ValueKind == JsonValueKind.Object
        && engines.TryGetProperty("node", out var node) && node.ValueKind == JsonValueKind.String
            ? Versions.Major(node.GetString()) : null;

    private bool Section(string section, string name) =>
        Root.TryGetProperty(section, out var element) && element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out _);

    private string? Value(string section, string name) =>
        Root.TryGetProperty(section, out var element) && element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

internal static partial class Versions
{
    /// <summary>First numeric part of a version/range such as <c>^22.3.1</c>, <c>v20</c> or <c>&gt;=3.11</c>; keeps minor when it is meaningful.</summary>
    public static string? Major(string? raw, bool keepMinor = false)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var match = VersionPattern().Match(raw);
        if (!match.Success)
        {
            return null;
        }

        return keepMinor && match.Groups["minor"].Success ? $"{match.Groups["major"].Value}.{match.Groups["minor"].Value}" : match.Groups["major"].Value;
    }

    public static string? FromNodeFiles(RepoSnapshot repo, string directory)
    {
        foreach (var name in new[] { ".nvmrc", ".node-version" })
        {
            if (Major(repo.Read(directory, name)) is { } version)
            {
                return version;
            }
        }

        // Root-level files apply to nested apps too.
        if (directory.Length > 0)
        {
            return FromNodeFiles(repo, RepoSnapshot.ParentOf(directory));
        }

        return ToolVersions(repo.Read(string.Empty, ".tool-versions"), "nodejs");
    }

    public static string? ToolVersions(string? text, string tool)
    {
        if (text is null)
        {
            return null;
        }

        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length >= 2 && parts[0] == tool)
            {
                return Major(parts[1], keepMinor: tool == "python");
            }
        }

        return null;
    }

    [GeneratedRegex(@"(?<major>\d+)(?:\.(?<minor>\d+))?")]
    private static partial Regex VersionPattern();
}

internal static class DetectorSupport
{
    /// <summary><c>PORT=…</c> from .env files next to the app, otherwise <paramref name="fallback"/>.</summary>
    public static int PortFromEnv(RepoSnapshot repo, string directory, int fallback)
    {
        foreach (var name in new[] { ".env", ".env.example", ".env.development", ".env.local" })
        {
            var text = repo.Read(directory, name);
            if (text is null)
            {
                continue;
            }

            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("PORT=", StringComparison.Ordinal)
                    && int.TryParse(trimmed[5..].Trim().Trim('"', '\''), out var port) && port is > 0 and < 65536)
                {
                    return port;
                }
            }
        }

        return fallback;
    }

    public static bool Contains(string? text, string value) => text?.Contains(value, StringComparison.OrdinalIgnoreCase) == true;

    public static IEnumerable<string> NodeFiles(string directory) =>
        [RepoSnapshot.Join(directory, ".nvmrc"), RepoSnapshot.Join(directory, ".node-version"), RepoSnapshot.Join(directory, ".env")];
}
