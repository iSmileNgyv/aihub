using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Pagination;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.WorkItems.Contracts;
using AiHub.Modules.WorkItems.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.WorkItems.Features.PromptTemplates;

internal sealed record PromptTemplateInput(string Name, string Prompt, string Mode, string? ProjectId);

internal sealed class PromptTemplateValidator : AbstractValidator<PromptTemplateInput>
{
    public PromptTemplateValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Prompt).NotEmpty();
        RuleFor(x => x.Mode).Must(mode => mode is "agent" or "plan" or "ask");
        RuleFor(x => x.ProjectId).Must(id => id is null || !string.IsNullOrWhiteSpace(id));
    }
}

internal sealed class PromptTemplateEndpoints : IEndpoint
{
    public const string Collection = "/prompt-templates";
    private const string Item = Collection + "/{template_id}";

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(Collection, async (string? cursor, int? limit, PromptTemplateHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.ListAsync(cursor, limit, ct)))
            .RequirePermission(WorkItemPermissions.PromptTemplatesSelf).WithName("listPromptTemplates");

        routes.MapPost(Collection, async (PromptTemplateInput input, PromptTemplateHandler handler, CancellationToken ct) =>
            {
                var template = await handler.SaveAsync(null, input, ct);
                return TypedResults.Created("/api/v1" + Collection + "/" + template.Id, template);
            })
            .RequirePermission(WorkItemPermissions.PromptTemplatesSelf).WithValidation<PromptTemplateInput>()
            .WithTenantIdempotency().WithName("createPromptTemplate");

        routes.MapGet(Item, async (string template_id, PromptTemplateHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.GetAsync(template_id, ct)))
            .RequirePermission(WorkItemPermissions.PromptTemplatesSelf).WithName("getPromptTemplate");

        routes.MapPut(Item, async (string template_id, PromptTemplateInput input, PromptTemplateHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.SaveAsync(template_id, input, ct)))
            .RequirePermission(WorkItemPermissions.PromptTemplatesSelf).WithValidation<PromptTemplateInput>()
            .WithName("updatePromptTemplate");

        routes.MapDelete(Item, async (string template_id, PromptTemplateHandler handler, CancellationToken ct) =>
            {
                await handler.DeleteAsync(template_id, ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(WorkItemPermissions.PromptTemplatesSelf).WithName("deletePromptTemplate");
    }
}

internal sealed record PromptTemplate(string Id, string Name, string Prompt, string Mode, string? ProjectId);

internal sealed class PromptTemplateHandler(
    WorkItemScope scope, WorkItemsDbContext db, IPrefixedIdGenerator ids, IProjectDirectory projects, IAuthorizer authorizer)
{
    public async Task<CursorPage<PromptTemplate>> ListAsync(string? cursor, int? limit, CancellationToken ct)
    {
        var page = PageRequest.Create(cursor, limit);
        var query = Owned(await scope.CallerAsync(ct)).AsNoTracking();
        if (page.After is { } after)
        {
            query = query.Where(row => string.Compare(row.Id, after) < 0);
        }

        var rows = await query.OrderByDescending(row => row.Id).Take(page.FetchSize).ToListAsync(ct);
        return CursorPage.From(rows.Select(View).ToList(), page.Limit, row => row.Id);
    }

    public async Task<PromptTemplate> GetAsync(string id, CancellationToken ct) =>
        View(await FindAsync(await scope.CallerAsync(ct), id, ct));

    public async Task<PromptTemplate> SaveAsync(string? id, PromptTemplateInput input, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        var row = id is null
            ? new PromptTemplateRow { Id = ids.Create("ptpl"), TenantId = caller.TenantId, OwnerId = caller.Id }
            : await FindAsync(caller, id, ct);
        if (input.ProjectId is { } project &&
            (await projects.GetAsync(caller.TenantId, project, ct) is null ||
             !await authorizer.CanAsync(caller, ProjectPermissions.Read, new ResourceRef(ProjectPermissions.Resource, project), ct)))
        {
            throw Problems.NotFound("Project not found");
        }

        row.Name = input.Name.Trim();
        row.Prompt = input.Prompt;
        row.Mode = input.Mode;
        row.ProjectId = input.ProjectId;
        if (id is null)
        {
            db.PromptTemplates.Add(row);
        }

        await db.SaveChangesAsync(ct);
        return View(row);
    }

    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        if (await Owned(caller).Where(row => row.Id == id).ExecuteDeleteAsync(ct) == 0)
        {
            throw Problems.NotFound("Prompt template not found");
        }
    }

    private IQueryable<PromptTemplateRow> Owned(Subject caller) =>
        db.PromptTemplates.Where(row => row.TenantId == caller.TenantId && row.OwnerId == caller.Id);

    private async Task<PromptTemplateRow> FindAsync(Subject caller, string id, CancellationToken ct) =>
        await Owned(caller).SingleOrDefaultAsync(row => row.Id == id, ct) ?? throw Problems.NotFound("Prompt template not found");

    private static PromptTemplate View(PromptTemplateRow row) => new(row.Id, row.Name, row.Prompt, row.Mode, row.ProjectId);
}
