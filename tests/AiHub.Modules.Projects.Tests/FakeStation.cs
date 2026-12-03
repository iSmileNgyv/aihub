using System.Collections.Concurrent;
using System.Text.Json;
using AiHub.Modules.Runners.Contracts;

namespace AiHub.Modules.Projects.Tests;

/// <summary>An in-memory station: a virtual repo per worktree and the four tools Projects uses.</summary>
internal sealed class FakeStation : IRunnerJobDispatcher, IRunnerDirectory
{
    public static string RunnerFor(string tenantId) => "rnr_" + tenantId;

    private readonly ConcurrentDictionary<string, RunnerJob> jobs = new();
    private readonly ConcurrentDictionary<string, IReadOnlyList<RunnerJobEvent>> events = new();

    private readonly ConcurrentDictionary<string, StationFixture> fixtures = new();

    public ConcurrentBag<(string Tool, JsonElement Input)> Calls { get; } = [];
    public ConcurrentBag<(string Tool, JsonElement Input, IReadOnlyDictionary<string, string> Secrets)> JobSecrets { get; } = [];
    public ConcurrentDictionary<(string Worktree, string Path), string> Written { get; } = new();

    public StationFixture For(string tenantId) => fixtures.GetOrAdd(tenantId, _ => new StationFixture());

    public Task<IReadOnlyList<RunnerSummary>> ListAsync(string tenantId, CancellationToken cancellationToken)
    {
        var fixture = For(tenantId);
        return Task.FromResult<IReadOnlyList<RunnerSummary>>([new RunnerSummary(RunnerFor(tenantId), tenantId, "fake", "station",
            true, ["exec.run", "fs.tree", "fs.read", "fs.write"], fixture.MemTotalBytes, fixture.MemUsedBytes)]);
    }

    internal sealed class StationFixture
    {
        public Dictionary<string, string> Repo { get; set; } = [];
        public bool FailClone { get; set; }
        public long? MemTotalBytes { get; set; }
        public long? MemUsedBytes { get; set; }
        public object[] Containers { get; set; } = [];
    }

    public Task<RunnerJob> DispatchAsync(RunnerJobRequest request, CancellationToken cancellationToken)
    {
        Calls.Add((request.Tool, request.Input.Clone()));
        if (request.Secrets is { Count: > 0 })
        {
            JobSecrets.Add((request.Tool, request.Input.Clone(), request.Secrets));
        }

        var id = "job_" + Guid.NewGuid().ToString("N");
        (JsonElement? output, RunnerJobError? error) = Handle(request);
        var job = new RunnerJob(id, request.TenantId, request.RunnerId, "task_x", request.Tool, 1,
            error is null ? RunnerJobStatus.Succeeded : RunnerJobStatus.Failed, request.Input, output, error, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        jobs[id] = job;
        events[id] = [new RunnerJobEvent(1, 1, "job.event", JsonSerializer.SerializeToElement(new { @event = new { kind = "log", line = "Cloning into '.'..." } }), DateTimeOffset.UtcNow)];
        return Task.FromResult(job);
    }

    public Task<RunnerJob?> GetAsync(string tenantId, string jobId, CancellationToken cancellationToken) => Task.FromResult(jobs.GetValueOrDefault(jobId));

    public Task<IReadOnlyList<RunnerJobEvent>> GetEventsAsync(string tenantId, string jobId, long afterSeq, CancellationToken cancellationToken) =>
        Task.FromResult(events.GetValueOrDefault(jobId) ?? []);

    public Task<RunnerJob> WaitAsync(string tenantId, string jobId, TimeSpan timeout, CancellationToken cancellationToken) =>
        Task.FromResult(jobs[jobId]);

    public Task SendInputAsync(string tenantId, string jobId, JsonElement data, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task CancelAsync(string tenantId, string jobId, string? reason, CancellationToken cancellationToken) => Task.CompletedTask;

    private (JsonElement? Output, RunnerJobError? Error) Handle(RunnerJobRequest request)
    {
        var input = request.Input;
        var fixture = For(request.TenantId);
        switch (request.Tool)
        {
            case "exec.run":
                if (fixture.FailClone)
                {
                    return (JsonSerializer.SerializeToElement(new { exit_code = 128, stdout_tail = "", stderr_tail = "fatal: repository not found\n" }), null);
                }

                return (JsonSerializer.SerializeToElement(new { exit_code = 0, stdout_tail = "main\n", stderr_tail = "" }), null);
            case "fs.tree":
                var entries = fixture.Repo.Keys.SelectMany(Expand).Distinct().Select(x => new { path = x.Path, kind = x.IsDirectory ? "directory" : "file", size = 1 });
                return (JsonSerializer.SerializeToElement(new { entries }), null);
            case "fs.read":
                return fixture.Repo.TryGetValue(input.GetProperty("path").GetString()!, out var text)
                    ? (JsonSerializer.SerializeToElement(new { content = text }), null)
                    : (null, new RunnerJobError("not_found", "No such file", false));
            case "fs.write":
                Written[(input.GetProperty("worktree_id").GetString()!, input.GetProperty("path").GetString()!)] = input.GetProperty("content").GetString()!;
                return (JsonSerializer.SerializeToElement(new { sha256 = "x" }), null);
            case "docker.compose.up" or "docker.compose.down" or "docker.compose.action":
                return (JsonSerializer.SerializeToElement(new { project = input.GetProperty("project").GetString(), exit_code = 0 }), null);
            case "docker.ps":
                return (JsonSerializer.SerializeToElement(new { containers = fixture.Containers }), null);
            case "docker.stats":
                return (JsonSerializer.SerializeToElement(new
                {
                    mem_bytes = 300_000_000L,
                    containers = new[] { new { id = "a1b2c3d4e5f6a7b8", name = "web", cpu_percent = 1.5, mem_bytes = 300_000_000L, mem_limit_bytes = 1_000_000_000L } },
                }), null);
            case "docker.container.action":
                return (JsonSerializer.SerializeToElement(new
                {
                    project = input.GetProperty("compose_project").GetString(),
                    container = new { id = input.GetProperty("container_id").GetString(), name = "web", image = "node", state = input.GetProperty("action").GetString() == "stop" ? "exited" : "running", status = "x", service = "web" },
                }), null);
            case "docker.container.exec":
                return (JsonSerializer.SerializeToElement(new
                {
                    exit_code = 0, stdout = new { text = "ran: " + input.GetProperty("command").GetString(), truncated = false }, stderr = new { text = "", truncated = false },
                }), null);
            case "docker.compose.logs":
                return (JsonSerializer.SerializeToElement(new { lines = 0 }), null);
            default:
                return (null, new RunnerJobError("unsupported_tool", request.Tool, false));
        }
    }

    private static IEnumerable<(string Path, bool IsDirectory)> Expand(string file)
    {
        var parts = file.Split('/');
        for (var i = 1; i < parts.Length; i++)
        {
            yield return (string.Join('/', parts.Take(i)), true);
        }

        yield return (file, false);
    }
}
