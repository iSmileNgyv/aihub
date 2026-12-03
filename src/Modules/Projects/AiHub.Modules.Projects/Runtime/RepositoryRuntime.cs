using AiHub.Modules.Projects.Detection;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using YamlDotNet.RepresentationModel;

namespace AiHub.Modules.Projects.Runtime;

internal sealed record RepositoryRuntime(string File, string[] Profiles, string[] Services, string? Dockerfile = null, string? TaskFile = null, string? ApplyService = null, string? ApplyExecutable = null)
{
    public const string BuildFile = ".aihub/repository-build.yml";

    public static async Task<RepositoryRuntime?> ReadAsync(ProjectRow row, StationClient station, CancellationToken ct)
    {
        var (_, tree) = await station.RunAsync(row.TenantId, row.RunnerId, "fs.tree",
            new { worktree_id = row.Id, path = ".", depth = 1, ignore_gitignored = false }, ct: ct);
        var entries = tree.GetProperty("entries").EnumerateArray().Where(entry => entry.GetProperty("kind").GetString() == "file")
            .Select(entry => entry.GetProperty("path").GetString()!).ToHashSet(StringComparer.Ordinal);

        RepositoryRuntime? selected = null;
        if (entries.Contains(AihubYaml.FileName))
        {
            var (_, result) = await station.RunAsync(row.TenantId, row.RunnerId, "fs.read",
                new { worktree_id = row.Id, path = AihubYaml.FileName, length = 64 * 1024 + 1 }, ct: ct);
            selected = ReadConfig(result.GetProperty("content").GetString() ?? "");
        }
        if (selected is not null)
            return selected;

        var compose = ComposeReader.FileNames.FirstOrDefault(entries.Contains);
        if (compose is not null)
            return new RepositoryRuntime(compose, [], []);

        return entries.Contains("Dockerfile") ? new RepositoryRuntime(BuildFile, [], [], "Dockerfile") : null;
    }

    internal static RepositoryRuntime? ReadConfig(string contents)
    {
        try
        {
            var yaml = new YamlStream();
            yaml.Load(new StringReader(contents));
            if (yaml.Documents.FirstOrDefault()?.RootNode is not YamlMappingNode root ||
                !root.Children.TryGetValue(new YamlScalarNode("compose"), out var value))
                return null;

            if (value is not YamlMappingNode map || !map.Children.TryGetValue(new YamlScalarNode("file"), out var fileNode) || fileNode is not YamlScalarNode { Value: { } file }
                || !SafePath(file))
                throw InvalidConfig();

            string? taskFile = null;
            if (map.Children.TryGetValue(new YamlScalarNode("task_file"), out var taskNode))
            {
                if (taskNode is not YamlScalarNode { Value: { } valuePath } || !SafePath(valuePath))
                    throw InvalidConfig();
                taskFile = valuePath;
            }
            string? applyService = null;
            string? applyExecutable = null;
            if (map.Children.TryGetValue(new YamlScalarNode("task_apply"), out var applyNode))
            {
                if (taskFile is null || applyNode is not YamlMappingNode apply ||
                    !apply.Children.TryGetValue(new YamlScalarNode("service"), out var serviceNode) ||
                    serviceNode is not YamlScalarNode { Value: { Length: > 0 and <= 80 } service } ||
                    !char.IsAsciiLetterOrDigit(service[0]) || service.Replace("{mode}", "shared", StringComparison.Ordinal).Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')) ||
                    !apply.Children.TryGetValue(new YamlScalarNode("executable"), out var executableNode) ||
                    executableNode is not YamlScalarNode { Value: { Length: > 1 } executable } ||
                    executable[0] != '/' || !SafePath(executable[1..]))
                    throw InvalidConfig();
                applyService = service;
                applyExecutable = executable;
            }
            return new RepositoryRuntime(file, List(map, "profiles"), List(map, "services"), TaskFile: taskFile,
                ApplyService: applyService, ApplyExecutable: applyExecutable);
        }
        catch (YamlDotNet.Core.YamlException)
        {
            throw InvalidConfig();
        }
    }

    internal static bool SafePath(string text) => text.Length is > 0 and <= 240 &&
        text.Split('/').All(part => part is not ("" or "." or "..") && !part.StartsWith(".aihub", StringComparison.Ordinal) &&
            part.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'));

    private static string[] List(YamlMappingNode node, string key)
    {
        if (!node.Children.TryGetValue(new YamlScalarNode(key), out var value))
            return [];
        if (value is not YamlSequenceNode sequence || sequence.Children.Count > 100)
            throw InvalidConfig();
        return sequence.Select(item => item is YamlScalarNode { Value: { Length: > 0 and <= 80 } name } &&
            char.IsAsciiLetterOrDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')
            ? name : throw InvalidConfig()).Distinct(StringComparer.Ordinal).ToArray();
    }

    internal string BuildYaml(int hostPort, int containerPort) => $$"""
        services:
          app:
            build:
              context: .
              dockerfile: {{ComposeGenerator.Quote(Dockerfile!)}}
            ports: [{{ComposeGenerator.Quote($"127.0.0.1:{hostPort}:{containerPort}")}}]
            env_file: [".aihub/app.env"]
        """;

    private static StationException InvalidConfig() =>
        new("invalid_runtime_config", "The compose configuration in aihub.yaml is invalid.");
}
