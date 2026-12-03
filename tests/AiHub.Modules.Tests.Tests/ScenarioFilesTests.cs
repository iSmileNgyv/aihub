using System.Text.Json;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Runners.Contracts;

namespace AiHub.Modules.Tests.Tests;

public sealed class ScenarioFilesTests
{
    [Fact]
    public async Task Lists_scenarios_in_the_runtime_ignored_directory()
    {
        var sources = new ScenarioFiles(new ProjectDirectory(), new IgnoringStation());

        var files = await sources.ListAsync("tenant", "project", null, CancellationToken.None);

        var scenario = Assert.Single(files);
        Assert.Equal(".aihub/ui-tests/smoke.yml", scenario.Path);
        Assert.Equal("Smoke", scenario.Name);
        Assert.Null(scenario.Error);
    }

    private sealed class ProjectDirectory : IProjectDirectory
    {
        public Task<ProjectExecutionInfo?> GetAsync(string tenantId, string projectId, CancellationToken ct) =>
            Task.FromResult<ProjectExecutionInfo?>(new(projectId, "Fixture", "runner", projectId, "git", true));

        public Task<IReadOnlyList<ProjectExecutionInfo>> ListByRunnerAsync(string tenantId, string runnerId, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class IgnoringStation : IRunnerJobDispatcher
    {
        private RunnerJob job = null!;

        public Task<RunnerJob> DispatchAsync(RunnerJobRequest request, CancellationToken ct)
        {
            var input = request.Input;
            object output;
            if (request.Tool == "fs.tree")
            {
                Assert.Equal(".aihub/ui-tests", input.GetProperty("path").GetString());
                var entries = input.GetProperty("ignore_gitignored").GetBoolean()
                    ? []
                    : new[] { new { path = ".aihub/ui-tests/smoke.yml", kind = "file", size = 12 } };
                output = new { entries };
            }
            else
            {
                Assert.Equal("fs.read", request.Tool);
                Assert.Equal(".aihub/ui-tests/smoke.yml", input.GetProperty("path").GetString());
                output = new { content = "name: Smoke" };
            }

            job = new("job", request.TenantId, request.RunnerId, "task", request.Tool, 1, RunnerJobStatus.Succeeded,
                input, JsonSerializer.SerializeToElement(output), null, default, default);
            return Task.FromResult(job);
        }

        public Task<RunnerJob> WaitAsync(string tenant, string jobId, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(job);

        public Task<RunnerJob?> GetAsync(string tenant, string jobId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<RunnerJobEvent>> GetEventsAsync(string tenant, string jobId, long afterSeq, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task SendInputAsync(string tenant, string jobId, JsonElement data, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task CancelAsync(string tenant, string jobId, string? reason, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
