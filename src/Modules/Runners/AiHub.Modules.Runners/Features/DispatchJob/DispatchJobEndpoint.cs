using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Runners.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Runners.Features.DispatchJob;

/// <summary>
/// Dev/diagnostic access to <see cref="IRunnerJobDispatcher"/>: run one station tool and read its progress.
/// Only mapped when <c>Runners:EnableDevDispatch</c> is true; always needs <c>runners.dispatch</c> (owner).
/// </summary>
internal sealed class DispatchJobEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        if (!routes.ServiceProvider.GetRequiredService<IOptions<RunnerOptions>>().Value.EnableDevDispatch)
        {
            return;
        }

        routes.MapPost(RunnerRoutes.Jobs, async (DispatchJobInput input, DispatchJobHandler handler, CancellationToken ct) =>
                TypedResults.Created((string?)null, await handler.DispatchAsync(input, ct)))
            .RequirePermission(RunnerPermissions.Dispatch)
            .WithoutIdempotency()
            .WithValidation<DispatchJobInput>()
            .WithName("postRunnerJobs").WithTags(RunnersModule.Tag);
        routes.MapGet(RunnerRoutes.Job, async (string job_id, int? wait_s, DispatchJobHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.GetAsync(job_id, wait_s, ct)))
            .RequirePermission(RunnerPermissions.Dispatch)
            .WithName("getRunnerJob").WithTags(RunnersModule.Tag);
    }
}

internal sealed class DispatchJobInput
{
    public string? RunnerId { get; init; }
    public string? Tool { get; init; }
    public JsonElement Input { get; init; }
    public int? TimeoutS { get; init; }
}

internal sealed class DispatchJobValidator : AbstractValidator<DispatchJobInput>
{
    public DispatchJobValidator()
    {
        RuleFor(x => x.RunnerId).NotEmpty();
        RuleFor(x => x.Tool).NotEmpty();
        RuleFor(x => x.TimeoutS).InclusiveBetween(1, 3600).When(x => x.TimeoutS is not null);
        RuleFor(x => x.Input).Must(x => x.ValueKind == JsonValueKind.Object).WithMessage("Input must be an object.");
    }
}

internal sealed record JobResponse(RunnerJob Job, IReadOnlyList<RunnerJobEvent> Events);

internal sealed class DispatchJobHandler(IRunnerJobDispatcher dispatcher, ICurrentTenant tenant, RunnerAccess access,
    IProjectDirectory projects)
{
    public async Task<JobResponse> DispatchAsync(DispatchJobInput input, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var runner = await access.GetAsync(tenantId, input.RunnerId!, ct);
        var arguments = input.Input;
        if (runner.IsPlatformStation())
        {
            // The raw diagnostic endpoint may only list a bound workspace on a shared station.
            // Project services dispatch other operations after authorizing the project.
            if (input.Tool != "fs.tree" ||
                !arguments.TryGetProperty("worktree_id", out var worktree) || worktree.ValueKind != JsonValueKind.String ||
                (arguments.TryGetProperty("path", out var path) && (path.ValueKind != JsonValueKind.String || path.GetString() != ".")) ||
                !(await projects.ListByRunnerAsync(tenantId, runner.Id, ct)).Any(project => project.WorktreeId == worktree.GetString()))
            {
                throw Problems.NotFound("Project workspace not found");
            }

            arguments = JsonSerializer.SerializeToElement(new
            {
                worktree_id = worktree.GetString(), path = ".", depth = 1, ignore_gitignored = true,
            });
        }

        var job = await dispatcher.DispatchAsync(new RunnerJobRequest(tenantId, runner.Id, input.Tool!, arguments,
            Timeout: input.TimeoutS is { } seconds ? TimeSpan.FromSeconds(seconds) : null), ct);
        return new JobResponse(job, []);
    }

    public async Task<JobResponse> GetAsync(string jobId, int? waitSeconds, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var job = waitSeconds is > 0
            ? await dispatcher.WaitAsync(tenantId, jobId, TimeSpan.FromSeconds(Math.Min(waitSeconds.Value, 60)), ct)
            : await dispatcher.GetAsync(tenantId, jobId, ct) ?? throw Problems.NotFound("Job not found");
        return new JobResponse(job, await dispatcher.GetEventsAsync(tenantId, jobId, 0, ct));
    }
}
