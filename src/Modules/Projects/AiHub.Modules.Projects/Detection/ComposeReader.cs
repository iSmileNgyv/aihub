using YamlDotNet.RepresentationModel;

namespace AiHub.Modules.Projects.Detection;

internal sealed record ComposeApp(string Name, string Path, int? Port, string? Command, string? Dockerfile = null);

/// <summary><paramref name="Path"/> is the host folder the first bind mount maps in (where the code of an image-only service lives).</summary>
internal sealed record ComposeService(string Name, string Image, string? Path = null);

internal sealed record ComposeFile(IReadOnlyList<ComposeApp> Apps, IReadOnlyList<ComposeService> Services);

/// <summary>Reads the parts of a compose file Hub cares about: built apps (with context and port) and image services.</summary>
internal static class ComposeReader
{
    public static readonly string[] FileNames = ["docker-compose.yml", "docker-compose.yaml", "compose.yml", "compose.yaml"];

    public static ComposeFile? Read(string directory, string yaml)
    {
        YamlMappingNode? services;
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(yaml));
            if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root
                || !root.Children.TryGetValue(new YamlScalarNode("services"), out var node))
            {
                return null;
            }

            services = node as YamlMappingNode;
        }
        catch (YamlDotNet.Core.YamlException)
        {
            return null;
        }

        if (services is null)
        {
            return null;
        }

        var apps = new List<ComposeApp>();
        var images = new List<ComposeService>();
        foreach (var (key, value) in services.Children)
        {
            if (key is not YamlScalarNode { Value: { } name } || value is not YamlMappingNode body)
            {
                continue;
            }

            var build = Child(body, "build");
            if (build is not null)
            {
                var context = build is YamlScalarNode scalar ? scalar.Value
                    : build is YamlMappingNode map && Child(map, "context") is YamlScalarNode ctx ? ctx.Value : ".";
                var dockerfile = build is YamlMappingNode withFile && Child(withFile, "dockerfile") is YamlScalarNode { Value: { Length: > 0 } file } ? file : "Dockerfile";
                var command = Child(body, "command") switch
                {
                    YamlScalarNode { Value: { Length: > 0 } text } when text is not ("null" or "~") => text,
                    YamlSequenceNode sequence when sequence.Children.Count > 0 && sequence.Children.All(x => x is YamlScalarNode) =>
                        string.Join(' ', sequence.Children.Cast<YamlScalarNode>().Select(x => "'" + (x.Value ?? "").Replace("'", "'\\''", StringComparison.Ordinal) + "'")),
                    _ => null,
                };
                var contextPath = Combine(directory, context ?? ".");
                apps.Add(new ComposeApp(name, contextPath, FirstContainerPort(Child(body, "ports")), command, Combine(contextPath, dockerfile)));
            }
            else if (Child(body, "image") is YamlScalarNode { Value: { } image })
            {
                images.Add(new ComposeService(name, image, BindSource(directory, Child(body, "volumes"))));
            }
        }

        return new ComposeFile(apps, images);
    }

    /// <summary>PHP runtime images (php:8-fpm, php:8-apache, wordpress, frankenphp, webdevops/php-nginx...).</summary>
    public static bool IsPhpImage(string image)
    {
        var name = image.Split('@')[0].Split(':')[0].ToLowerInvariant().Split('/')[^1];
        return name.Contains("php", StringComparison.Ordinal) || name is "wordpress";
    }

    private static string? BindSource(string directory, YamlNode? volumes)
    {
        if (volumes is not YamlSequenceNode sequence)
        {
            return null;
        }

        foreach (var item in sequence)
        {
            var source = item is YamlScalarNode scalar ? scalar.Value?.Split(':')[0]
                : item is YamlMappingNode map && Child(map, "source") is YamlScalarNode { Value: { } from } ? from : null;
            var last = source?.Split('/')[^1] ?? string.Empty;
            if (last.Contains('.', StringComparison.Ordinal) && last is not ("." or ".."))
            {
                continue;
            }

            if (source is { Length: > 0 } && (source.StartsWith('.') || source.Contains('/', StringComparison.Ordinal)) && !source.StartsWith('/') && !source.StartsWith('~'))
            {
                return Combine(directory, source);
            }
        }

        return null;
    }

    public static string? KindOf(string image)
    {
        var name = image.Split(':')[0].Split('/')[^1].ToLowerInvariant();
        return name switch
        {
            "postgres" or "postgis" or "timescaledb" => "postgres",
            "mysql" or "mariadb" => "mysql",
            "redis" or "valkey" => "redis",
            "mongo" or "mongodb" => "mongodb",
            "rabbitmq" => "rabbitmq",
            "minio" => "minio",
            "server" when image.Contains("mssql", StringComparison.OrdinalIgnoreCase) => "mssql",
            "mssql" => "mssql",
            _ => null,
        };
    }

    private static YamlNode? Child(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static string Combine(string directory, string context)
    {
        var parts = new List<string>();
        foreach (var part in (directory + "/" + context).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }

                continue;
            }

            parts.Add(part);
        }

        return string.Join('/', parts);
    }

    private static int? FirstContainerPort(YamlNode? ports)
    {
        if (ports is not YamlSequenceNode sequence)
        {
            return null;
        }

        foreach (var item in sequence)
        {
            var text = item is YamlScalarNode scalar ? scalar.Value
                : item is YamlMappingNode map && Child(map, "target") is YamlScalarNode target ? target.Value : null;
            var last = text?.Split(':')[^1].Split('/')[0];
            if (int.TryParse(last, out var port) && port is > 0 and < 65536)
            {
                return port;
            }
        }

        return null;
    }
}
