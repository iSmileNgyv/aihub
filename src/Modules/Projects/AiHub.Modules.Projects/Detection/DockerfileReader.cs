using System.Text.RegularExpressions;

namespace AiHub.Modules.Projects.Detection;

/// <summary>What a Dockerfile says about the stack of the service it builds.</summary>
internal sealed record DockerInference(string StackId, string Evidence, bool Fpm, int? Port);

/// <summary>Infers a stack from the base image(s) of a Dockerfile, so built compose services are not a mystery.</summary>
internal static partial class DockerfileReader
{
    public static bool IsDockerfileName(string name) =>
        name.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".Dockerfile", StringComparison.OrdinalIgnoreCase);

    public static DockerInference? Infer(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var images = new List<string>();
        int? port = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (FromLine().Match(line) is { Success: true } from)
            {
                images.Add(from.Groups["image"].Value);
            }
            else if (port is null && ExposeLine().Match(line) is { Success: true } expose && int.TryParse(expose.Groups["port"].Value, out var value))
            {
                port = value;
            }
        }

        // The last stage that runs a language wins; nginx/alpine/scratch stages only carry files.
        for (var i = images.Count - 1; i >= 0; i--)
        {
            if (StackOf(images[i]) is { } stack)
            {
                var fpm = stack == StackIds.Php && images[i].Contains("fpm", StringComparison.OrdinalIgnoreCase);
                return new DockerInference(stack, $"Dockerfile (FROM {images[i]})", fpm, fpm && port == 9000 ? null : port);
            }
        }

        return PhpInstall().IsMatch(text) ? new DockerInference(StackIds.Php, "Dockerfile installs PHP", text.Contains("fpm", StringComparison.OrdinalIgnoreCase), null) : null;
    }

    private static string? StackOf(string image)
    {
        var lower = image.ToLowerInvariant();
        var name = lower.Split('@')[0].Split(':')[0].Split('/')[^1];
        if (name.Contains("php", StringComparison.Ordinal) || name is "wordpress" or "composer" or "frankenphp" || lower.Contains("/php", StringComparison.Ordinal))
        {
            return StackIds.Php;
        }

        return name switch
        {
            "node" or "bun" => StackIds.Node,
            "python" => StackIds.Python,
            "golang" => StackIds.Go,
            "rust" => StackIds.Rust,
            _ when lower.Contains("mcr.microsoft.com/dotnet/", StringComparison.Ordinal) => StackIds.Dotnet,
            _ => null,
        };
    }

    [GeneratedRegex(@"^FROM\s+(?:--\S+\s+)*(?<image>[^\s$]+)", RegexOptions.IgnoreCase)]
    private static partial Regex FromLine();

    [GeneratedRegex(@"^EXPOSE\s+(?<port>\d{2,5})", RegexOptions.IgnoreCase)]
    private static partial Regex ExposeLine();

    [GeneratedRegex(@"docker-php-ext|php-fpm|apt(-get)?\s+install[^\n]*\bphp\d*(\.\d+)?(-|\s)", RegexOptions.IgnoreCase)]
    private static partial Regex PhpInstall();
}
