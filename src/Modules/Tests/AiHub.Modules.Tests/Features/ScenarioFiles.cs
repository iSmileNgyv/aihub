using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Runners.Contracts;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace AiHub.Modules.Tests;

internal sealed record ScenarioFile(string Path, string Name, string? Error, string? Source);

internal sealed class ScenarioFiles(IProjectDirectory projects, IRunnerJobDispatcher jobs)
{
    public const string Directory = ".aihub/ui-tests";
    public const int MaxBytes = 32768;
    public const int MaxFiles = 32;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public async Task<IReadOnlyList<ScenarioFile>> ListAsync(string tenant, string projectId, string? selected, CancellationToken ct, string? workspace = null)
    {
        var project = await projects.GetAsync(tenant, projectId, ct) ?? throw Problems.NotFound("Project not found");
        // Runtime ignores .aihub for VCS. A scenario already tracked there is still readable.
        var tree = await CallAsync(tenant, project, "fs.tree", new { worktree_id = workspace ?? project.WorktreeId, path = Directory, depth = 1, ignore_gitignored = false }, ct);
        if (tree.Error?.Code == "not_found")
            return selected is null ? [] : throw Problems.NotFound("Scenario not found");

        var output = Output(tree);
        var files = output.GetProperty("entries").EnumerateArray()
            .Where(entry => entry.GetProperty("kind").GetString() == "file")
            .Select(entry => (Path: entry.GetProperty("path").GetString()!, Size: entry.GetProperty("size").GetInt64()))
            .Where(entry => IsScenarioPath(entry.Path))
            .OrderBy(entry => entry.Path, StringComparer.Ordinal).ToArray();
        if (selected is not null)
        {
            files = files.Where(file => file.Path == selected).ToArray();
            if (files.Length == 0) throw Problems.NotFound("Scenario not found");
        }
        if (files.Length > MaxFiles) throw Problems.BadRequest("too_many_scenarios", $"A project can have up to {MaxFiles} browser scenarios.");

        var result = new List<ScenarioFile>(files.Length);
        foreach (var (path, size) in files)
        {
            if (size > MaxBytes)
            {
                result.Add(new(path, Path.GetFileNameWithoutExtension(path), "Scenario exceeds 32 KiB", null));
                continue;
            }
            var read = await CallAsync(tenant, project, "fs.read", new { worktree_id = workspace ?? project.WorktreeId, path, offset = 0, length = MaxBytes + 1 }, ct);
            result.Add(Describe(path, Output(read).GetProperty("content").GetString()!));
        }
        return result;
    }

    public static bool IsScenarioPath(string path) =>
        path.StartsWith(Directory + "/", StringComparison.Ordinal)
        && !path.AsSpan(Directory.Length + 1).Contains('/')
        && path.EndsWith(".yml", StringComparison.Ordinal);

    internal static ScenarioFile Describe(string path, string source)
    {
        var fallback = Path.GetFileNameWithoutExtension(path);
        if (System.Text.Encoding.UTF8.GetByteCount(source) > MaxBytes) return new(path, fallback, "Scenario exceeds 32 KiB", null);
        try
        {
            var parser = new Parser(new StringReader(source));
            var depth = 0;
            while (parser.MoveNext())
            {
                depth += parser.Current?.NestingIncrease ?? 0;
                if (depth > 32 || parser.Current is AnchorAlias)
                    return new(path, fallback, "Scenario uses unsupported YAML aliases or nesting", null);
            }
            var stream = new YamlStream();
            stream.Load(new StringReader(source));
            if (stream.Documents.Count == 1 && stream.Documents[0].RootNode is YamlMappingNode mapping
                && mapping.Children.TryGetValue(new YamlScalarNode("name"), out var name)
                && name is YamlScalarNode { Value.Length: > 0 and <= 120 } scalar)
                return new(path, scalar.Value!, null, source);
        }
        catch (YamlException)
        {
            return new(path, fallback, "Invalid scenario YAML", null);
        }
        return new(path, fallback, "Scenario needs a name", null);
    }

    private async Task<RunnerJob> CallAsync(string tenant, ProjectExecutionInfo project, string tool, object input, CancellationToken ct)
    {
        var job = await jobs.DispatchAsync(new(tenant, project.RunnerId, tool, JsonSerializer.SerializeToElement(input), Timeout: Timeout), ct);
        return await jobs.WaitAsync(tenant, job.Id, Timeout, ct);
    }

    private static JsonElement Output(RunnerJob job) => job.Status == RunnerJobStatus.Succeeded && job.Output is { } output
        ? output : throw Problems.Conflict("scenario_files_unavailable", job.Error?.Message ?? "The project station did not return scenario files.");
}
