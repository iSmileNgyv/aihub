using System.Net;
using AiHub.Modules.Tenancy.Tests;
using AiHub.Modules.Tests.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.Modules.Tests.Tests;

[Collection(SharedApiHost.Name)]
public sealed class UiFailureSummaryTests(AiHubApiFactory factory)
{
    [Fact]
    public async Task Counts_only_the_latest_completed_result_per_scenario_in_the_project_and_tenant()
    {
        var ws = await Workspace.CreateAsync(factory);
        var other = await Workspace.CreateAsync(factory);
        const string project = "prj_ui";
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestsDbContext>();

        var sequence = 0;
        void Run(string scenario, string status, string? tenant = null, string? projectId = null) =>
            db.Runs.Add(new RunRow
            {
                Id = $"run_summary_{++sequence:D3}", TenantId = tenant ?? ws.TenantId, ProjectId = projectId ?? project,
                OwnerId = ws.Owner.Subject, Name = scenario, Scenario = scenario, Source = "", Status = status, CreatedAt = DateTimeOffset.UtcNow,
            });

        Run("checkout", RunStates.Failed);
        Run("checkout", RunStates.Failed);
        Run("checkout", RunStates.Running);
        Run("invoice", RunStates.Failed);
        Run("invoice", RunStates.Passed);
        Run("export", RunStates.Failed);
        Run("export", RunStates.Flaky);
        Run("checkout", RunStates.Passed, other.TenantId);
        Run("external", RunStates.Failed, other.TenantId);
        Run("external", RunStates.Failed, projectId: "prj_other");
        await db.SaveChangesAsync();

        var (status, result) = await ws.Owner.GetAsync($"/api/v1/projects/{project}/ui-tests/failure-summary", ws.TenantId);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, result.GetProperty("failed_count").GetInt32());
    }
}
