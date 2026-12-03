using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Modules;
using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Agents.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Agents.Features.Permissions;

internal static class PermissionCategories
{
    public static readonly string[] All =
    [
        "read_files", "edit_files", "run_commands", "install_packages", "commit", "push_or_merge_main",
        "docker_start_stop", "docker_remove", "delete_outside_branch", "network", "deploy_staging", "deploy_production",
    ];

    public static IReadOnlyDictionary<string, string> Defaults { get; } = new Dictionary<string, string>
    {
        ["read_files"] = PermissionActions.Allow,
        ["edit_files"] = PermissionActions.Allow,
        ["run_commands"] = PermissionActions.Ask,
        ["install_packages"] = PermissionActions.Ask,
        ["commit"] = PermissionActions.Ask,
        ["push_or_merge_main"] = PermissionActions.Never,
        ["docker_start_stop"] = PermissionActions.Ask,
        ["docker_remove"] = PermissionActions.Never,
        ["delete_outside_branch"] = PermissionActions.Never,
        ["network"] = PermissionActions.Ask,
        ["deploy_staging"] = PermissionActions.Ask,
        ["deploy_production"] = PermissionActions.Never,
    };
}

internal sealed record CommandRuleInput(string? Id, string? Pattern, string? Action, string? Source, DateTimeOffset? CreatedAt);

internal sealed record AgentPermissionsBody(string? ProjectId, Dictionary<string, string>? Categories, List<CommandRuleInput>? Rules, string? SecretsPolicy);

internal sealed record AgentPermissionsResponse(string? ProjectId, IReadOnlyDictionary<string, string> Categories,
    IReadOnlyList<CommandRuleView> Rules, string SecretsPolicy = "names_only");

internal sealed class AgentPermissionsValidator : AbstractValidator<AgentPermissionsBody>
{
    private static readonly string[] Actions = [PermissionActions.Allow, PermissionActions.Ask, PermissionActions.Never];

    public AgentPermissionsValidator()
    {
        RuleFor(x => x.Categories).Must(value => value is null
            || value.All(pair => PermissionCategories.All.Contains(pair.Key) && Actions.Contains(pair.Value)))
            .WithMessage("Unknown category or action.");
        RuleForEach(x => x.Rules).SetValidator(new CommandRuleValidator());
    }
}

internal sealed class CommandRuleValidator : AbstractValidator<CommandRuleInput>
{
    public CommandRuleValidator()
    {
        RuleFor(x => x.Pattern).NotEmpty().MaximumLength(500);
        RuleFor(x => x.Action).Must(action => action is PermissionActions.Allow or PermissionActions.Ask or PermissionActions.Never);
    }
}

internal sealed class AgentPermissionPolicies(AgentsDbContext db, IPrefixedIdGenerator ids, TimeProvider clock) : IAgentPermissionPolicies
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private const string TenantScope = "";

    public async Task<AgentPermissionPolicy> GetEffectiveAsync(string tenantId, string? projectId, CancellationToken ct)
    {
        var rows = await db.PermissionPolicies.AsNoTracking()
            .Where(x => x.TenantId == tenantId && (x.ProjectId == TenantScope || x.ProjectId == projectId)).ToListAsync(ct);
        var row = rows.SingleOrDefault(x => x.ProjectId == projectId && projectId is not null)
            ?? rows.SingleOrDefault(x => x.ProjectId == TenantScope);
        return row is null ? new AgentPermissionPolicy(projectId, PermissionCategories.Defaults, []) : Read(row, projectId);
    }

    public async Task ReplaceAsync(string tenantId, string? projectId, AgentPermissionsBody body, CancellationToken ct)
    {
        var rules = (body.Rules ?? []).Select(rule => new CommandRuleView(rule.Id ?? ids.Create("rul"), rule.Pattern!, rule.Action!,
            rule.Source ?? PermissionActions.ManualSource, rule.CreatedAt ?? clock.GetUtcNow())).ToList();
        var categories = new Dictionary<string, string>(PermissionCategories.Defaults);
        foreach (var (key, value) in body.Categories ?? [])
        {
            categories[key] = value;
        }

        await SaveAsync(tenantId, projectId, categories, rules, ct);
    }

    public async Task AddRuleAsync(string tenantId, string? projectId, string pattern, string action, string source, CancellationToken ct)
    {
        var policy = await GetEffectiveAsync(tenantId, projectId, ct);
        var rules = policy.Rules.ToList();
        if (rules.Any(rule => rule.Pattern == pattern && rule.Action == action))
        {
            return;
        }

        rules.Add(new CommandRuleView(ids.Create("rul"), pattern, action, source, clock.GetUtcNow()));
        await SaveAsync(tenantId, projectId, policy.Categories, rules, ct);
    }

    private async Task SaveAsync(string tenantId, string? projectId, IReadOnlyDictionary<string, string> categories,
        IReadOnlyList<CommandRuleView> rules, CancellationToken ct)
    {
        var scope = projectId ?? TenantScope;
        var row = await db.PermissionPolicies.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProjectId == scope, ct);
        var categoriesJson = JsonSerializer.Serialize(categories, Json);
        var rulesJson = JsonSerializer.Serialize(rules, Json);
        if (row is null)
        {
            db.PermissionPolicies.Add(new PermissionPolicyRow
            {
                TenantId = tenantId, ProjectId = scope, Categories = categoriesJson, Rules = rulesJson, UpdatedAt = clock.GetUtcNow(),
            });
        }
        else
        {
            row.Categories = categoriesJson;
            row.Rules = rulesJson;
            row.UpdatedAt = clock.GetUtcNow();
        }

        await db.SaveChangesAsync(ct);
    }

    private static AgentPermissionPolicy Read(PermissionPolicyRow row, string? projectId) => new(projectId,
        JsonSerializer.Deserialize<Dictionary<string, string>>(row.Categories, Json)!,
        JsonSerializer.Deserialize<List<CommandRuleView>>(row.Rules, Json)!);
}

internal sealed class PermissionEndpoints : IEndpoint
{
    private const string Route = "/agent-permissions";
    private const string ProjectQuery = "project_id";

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(Route, async ([FromQuery(Name = ProjectQuery)] string? projectId, AgentPermissionPolicies policies, AgentScope scope, CancellationToken ct) =>
                TypedResults.Ok(Respond(await policies.GetEffectiveAsync((await scope.CallerAsync(ct)).TenantId, projectId, ct), projectId)))
            .RequirePermission(AgentPermissions.Permissions).WithName("getAgentPermissions").WithTags(AgentsModule.Tag);
        routes.MapPut(Route, async ([FromQuery(Name = ProjectQuery)] string? projectId, AgentPermissionsBody body, AgentPermissionPolicies policies, AgentScope scope, CancellationToken ct) =>
            {
                var tenantId = (await scope.CallerAsync(ct)).TenantId;
                await policies.ReplaceAsync(tenantId, projectId, body, ct);
                return TypedResults.Ok(Respond(await policies.GetEffectiveAsync(tenantId, projectId, ct), projectId));
            })
            .RequirePermission(AgentPermissions.Permissions).WithValidation<AgentPermissionsBody>().WithName("putAgentPermissions").WithTags(AgentsModule.Tag);
        routes.MapPost(Route + "/rules", async ([FromQuery(Name = ProjectQuery)] string? projectId, CommandRuleInput rule, AgentPermissionPolicies policies, AgentScope scope, CancellationToken ct) =>
            {
                var tenantId = (await scope.CallerAsync(ct)).TenantId;
                await policies.AddRuleAsync(tenantId, projectId, rule.Pattern!, rule.Action!, rule.Source ?? PermissionActions.ManualSource, ct);
                return TypedResults.Created((string?)null, Respond(await policies.GetEffectiveAsync(tenantId, projectId, ct), projectId));
            })
            .RequirePermission(AgentPermissions.Permissions).WithoutIdempotency().WithValidation<CommandRuleInput>().WithName("postAgentPermissionsRules").WithTags(AgentsModule.Tag);
    }

    private static AgentPermissionsResponse Respond(AgentPermissionPolicy policy, string? projectId) =>
        new(projectId, policy.Categories, policy.Rules);
}
