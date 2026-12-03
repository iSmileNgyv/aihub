using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Tasks.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Tests;

internal sealed class TestsScope(ICurrentTenant tenant, ICurrentUser user)
{
    public async Task<Subject> CallerAsync(CancellationToken ct) =>
        Subject.ForUser((await tenant.GetAsync(ct)).TenantId, user.UserId);
}

internal sealed record RunInput(string? Scenario, bool Video = false);
internal sealed record AiInput(string AgentId, string Action, string? RunId, int? Step, int? Attempt);

internal sealed class TestsEndpoints : IEndpoint
{
    private const string Root = "/projects/{project_id}/ui-tests";
    private const string Runs = Root + "/runs";
    private const string Run = Runs + "/{run_id}";
    private static ValueTask<ResourceRef?> Project(EndpointFilterInvocationContext context) =>
        ValueTask.FromResult<ResourceRef?>(new ResourceRef(ProjectPermissions.Resource, (string)context.HttpContext.GetRouteValue("project_id")!));

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(Root, async (string project_id, TestsScope scope, ScenarioFiles files, CancellationToken ct) =>
        {
            var caller = await scope.CallerAsync(ct);
            var scenarios = await files.ListAsync(caller.TenantId, project_id, null, ct);
            return Results.Ok(new { items = scenarios.Select(file => new { file.Path, file.Name, file.Error }) });
        }).RequirePermission(ProjectPermissions.Read, Project).WithName("listUiTestScenarios");

        routes.MapGet(Runs, async (string project_id, string? scenario, string? before, TestsScope scope, TestRuns runs, CancellationToken ct) =>
            Results.Ok(await runs.ListAsync(await scope.CallerAsync(ct), project_id, scenario, before, ct)))
            .RequirePermission(ProjectPermissions.Read, Project).WithName("listUiTestRuns");

        routes.MapGet(Root + "/failure-summary", async (string project_id, TestsScope scope, TestRuns runs, CancellationToken ct) =>
            Results.Ok(new { failed_count = await runs.CountLatestFailuresAsync(await scope.CallerAsync(ct), project_id, ct) }))
            .RequirePermission(ProjectPermissions.Read, Project).WithName("getUiTestFailureSummary");

        routes.MapPost(Runs, async (string project_id, RunInput input, TestsScope scope, TestRuns runs, CancellationToken ct) =>
        {
            var caller = await scope.CallerAsync(ct);
            return Results.Accepted(value: await runs.StartAsync(caller.TenantId, project_id, caller.Id, input.Scenario, input.Video, ct));
        }).RequirePermission(ProjectPermissions.Preview, Project).WithTenantIdempotency().WithName("startUiTestRuns");

        routes.MapGet(Run, async (string project_id, string run_id, TestsScope scope, TestRuns runs, CancellationToken ct) =>
        {
            var row = await runs.GetAsync(await scope.CallerAsync(ct), project_id, run_id, ct);
            return Results.Ok(await runs.DetailAsync(row, ct));
        }).RequirePermission(ProjectPermissions.Read, Project).WithName("getUiTestRun");

        routes.MapGet(Run + "/evidence/{artifact_id}", async (string project_id, string run_id, string artifact_id, HttpResponse response,
            TestsScope scope, TestRuns runs, BrowserEvidence evidence, CancellationToken ct) =>
        {
            await runs.GetAsync(await scope.CallerAsync(ct), project_id, run_id, ct);
            return await evidence.ReadAsync(run_id, artifact_id, response, ct);
        }).RequirePermission(ProjectPermissions.Read, Project).WithName("getUiTestEvidence");

        routes.MapPost(Root + "/ai", async (string project_id, AiInput input, TestsScope scope, AiTestTasks tasks, CancellationToken ct) =>
            Results.Accepted(value: new { id = await tasks.StartAsync(await scope.CallerAsync(ct), project_id, input, ct) }))
            .RequirePermission(ProjectPermissions.Update, Project).WithTenantIdempotency().WithName("createUiTestTask");
    }
}
