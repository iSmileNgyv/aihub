using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Modules;
using System.Text.Json;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Runtime;
using AiHub.Modules.Projects.Provisioning;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Tenancy.Contracts;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Projects.Features.CreateProject;

internal sealed class CreateProjectEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapPost(ProjectRoutes.Collection, async (CreateProjectInput input, CreateProjectHandler handler, CancellationToken ct) =>
            {
                var project = await handler.CreateAsync(input, ct);
                return TypedResults.Accepted(ApiRoutes.V1 + ProjectRoutes.Collection + "/" + project.Id, project);
            })
            .RequirePermission(ProjectPermissions.Create)
            .WithTenantIdempotency()
            .WithValidation<CreateProjectInput>()
            .WithName("postProjects").WithTags(ProjectsModule.Tag);
}

internal sealed class SourceInput
{
    public string? Kind { get; init; }
    public string? Url { get; init; }
    public string? Repo { get; init; }
    public string? Idea { get; init; }
    public string? ConnectionId { get; init; }
}

/// <summary>OpenAPI <c>ProjectSource</c>.</summary>
internal sealed class CreateProjectInput
{
    public string? Name { get; init; }
    public string? Engine { get; init; }
    public string? ServerId { get; init; }
    public string? VpsId { get; init; }
    public SourceInput? Source { get; init; }
}

internal sealed class CreateProjectValidator : AbstractValidator<CreateProjectInput>
{
    private static readonly string[] EmptyKinds = ["idea"];
    private static readonly string[] Engines = [VcsEngines.Git, VcsEngines.ChronoVcs];

    public CreateProjectValidator(IOptions<ProjectOptions> options)
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(80);
        RuleFor(x => x.Engine).Must(x => x is null || Engines.Contains(x)).WithMessage("Engine must be git or chronovcs.");
        RuleFor(x => x.ServerId).MaximumLength(100);
        RuleFor(x => x.VpsId).MaximumLength(100).NotEmpty().When(x => x.VpsId is not null);
        RuleFor(x => x.Source).NotNull();
        When(x => x.Source is not null, () =>
        {
            RuleFor(x => x.Source!.Kind).Must(x => x is SourceKinds.Git or SourceKinds.ChronoVcs || EmptyKinds.Contains(x))
                .WithMessage("Source kind must be git, chronovcs or idea (vps and archive are not supported yet).");
            RuleFor(x => x.Source!.Url).Custom((url, context) =>
            {
                if (context.InstanceToValidate.Source!.Kind == SourceKinds.Git && SourceRules.ValidateGitUrl(url, options.Value.AllowLocalSources) is { } error)
                {
                    context.AddFailure(error);
                }
            });
            RuleFor(x => x.Source!.Repo).Custom((repo, context) =>
            {
                if (context.InstanceToValidate.Source!.Kind == SourceKinds.ChronoVcs && SourceRules.ValidateRepoKey(repo) is { } error)
                {
                    context.AddFailure(error);
                }
            });
            RuleFor(x => x.Source!.ConnectionId).MaximumLength(100);
            RuleFor(x => x.Source!.Idea).MaximumLength(4000);
        });
    }
}

internal sealed class CreateProjectHandler(
    ProjectsDbContext db, ProjectScope scope, IPrefixedIdGenerator ids, TimeProvider clock, IResourceOwnership ownership,
    IRunnerDirectory runners, IManagedVpsTools managedVps, IPreviewUrlProvider previews, IGitCredentialSource credentials, IPluginHooks? plugins = null)
{
    public async Task<ProjectView> CreateAsync(CreateProjectInput input, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        var source = input.Source!;
        var (kind, url) = source.Kind switch
        {
            SourceKinds.Git => (SourceKinds.Git, source.Url),
            SourceKinds.ChronoVcs => (SourceKinds.ChronoVcs, source.Repo),
            _ => (SourceKinds.Empty, null),
        };
        var engine = input.Engine ?? (kind == SourceKinds.ChronoVcs ? VcsEngines.ChronoVcs : VcsEngines.Git);
        if ((kind == SourceKinds.Git && engine != VcsEngines.Git) || (kind == SourceKinds.ChronoVcs && engine != VcsEngines.ChronoVcs))
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["engine"] = ["The engine does not match the source."] });
        }

        if (source.ConnectionId is not null &&
            (url is null || await credentials.FindAsync(caller.TenantId, caller.Id, source.ConnectionId, kind, url, ct) is null))
        {
            throw RepositoryAccessProblems.Access(403);
        }

        if (input.VpsId is { } vpsId && !await managedVps.IsSelectableAsync(caller.TenantId, vpsId, ct))
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["vps_id"] = ["Choose one of your servers."] });
        }
        var runner = await PickRunnerAsync(caller.TenantId, input.ServerId, input.VpsId is not null, ct);
        var project = new ProjectRow
        {
            Id = ids.Create(ProjectRow.IdPrefix),
            TenantId = caller.TenantId,
            Name = input.Name!.Trim(),
            Engine = engine,
            RunnerId = runner.Id,
            VpsId = input.VpsId,
            SourceKind = kind,
            SourceUrl = url,
            ConnectionId = source.ConnectionId,
            ProvisionedBy = caller.Id,
            Status = ProjectStatuses.Cloning,
            ProfileStatus = ProfileStatuses.Detecting,
            Work = ProjectWork.Provision,
            CreatedAt = clock.GetUtcNow(),
        };

        await ownership.CreateAsync(new ResourceRef(ProjectPermissions.Resource, project.Id), ProjectPermissions.OwnerRole,
            async (transaction, token) =>
            {
                db.Database.SetDbConnection(transaction.Connection!);
                await using var enlistment = await db.Database.UseTransactionAsync(transaction, token);
                project.Port = (await PortAllocator.AllocateAsync(db, runner.Id, project.Id, null, token))!.Value;
                db.Projects.Add(project);
                await db.SaveChangesAsync(token);
            }, ct);

        if (plugins is not null)
        {
            try
            {
                await plugins.DispatchAsync(new HookRequest(project.TenantId, project.Id, HookEvents.ProjectAdded,
                    JsonSerializer.SerializeToElement(new { name = project.Name }), $"{HookEvents.ProjectAdded}:{project.Id}", caller.Id), ct);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A plugin notification never fails project creation.
            }
        }

        return ProjectView.From(project, null, null, previews);
    }

    private async Task<RunnerSummary> PickRunnerAsync(string tenantId, string? serverId, bool needsPlatform, CancellationToken ct)
    {
        var all = await runners.ListAsync(tenantId, ct);
        var stations = all.Where(x => x.Kind == "station" && x.PlatformManaged == needsPlatform).ToList();
        var runner = serverId is null
            ? stations.OrderByDescending(x => x.Online).ThenBy(x => x.Id, StringComparer.Ordinal).FirstOrDefault()
            : stations.SingleOrDefault(x => x.Id == serverId);
        return runner ?? throw Problems.Validation(new Dictionary<string, string[]>
        {
            ["server_id"] = [needsPlatform ? "A platform execution station is required." : serverId is null ? "Connect a server first." : "Choose one of your servers."],
        });
    }
}
