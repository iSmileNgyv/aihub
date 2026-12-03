using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Resources.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Resources;

internal sealed partial class TaskResources(ResourcesDbContext db, ResourceLibrary library, IAuthorizer auth,
    IEnumerable<IResourceTaskAccess> tasks, IPrefixedIdGenerator ids, TimeProvider clock,
    IDataProtectionProvider protection) : ITaskResources
{
    private ITimeLimitedDataProtector Tokens => protection.CreateProtector("AiHub.Resources.Mcp.v1").ToTimeLimitedDataProtector();

    public string IssueAgentToken(ResourceAgent agent, TimeSpan lifetime) => Tokens.Protect(JsonSerializer.Serialize(agent), lifetime);

    public async Task<ResourceAgent?> AuthenticateAsync(string token, CancellationToken ct)
    {
        if (token.Length is < 1 or > 4096 || tasks.SingleOrDefault() is not { } directory)
            return null;
        try
        {
            var agent = JsonSerializer.Deserialize<ResourceAgent>(Tokens.Unprotect(token));
            return agent is not null && await directory.IsCurrentRunAsync(agent, ct) ? agent : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<ResourceSuggestion>> SuggestAsync(string tenantId, string projectId, string userId, string query, CancellationToken ct)
    {
        var subject = Subject.ForUser(tenantId, userId);
        await library.CheckScopeAsync(subject, projectId, false, ct);
        var canReadTenant = await auth.CanAsync(subject, ResourcePermissions.Read, null, ct);
        var terms = Terms(query);
        var ranked = await db.Database.SqlQuery<RankedResource>($"""
            WITH past AS (
                SELECT reads."ResourceId", SUM(CASE WHEN reads."Outcome" = {(int)ResourceOutcome.Rejected} THEN -1 ELSE 1 END) AS score
                FROM (
                    SELECT DISTINCT usage."ResourceId", outcome."TaskId", outcome."Outcome"
                    FROM resources.usage AS usage
                    JOIN resources.outcomes AS outcome USING ("TenantId", "TaskId")
                    WHERE usage."TenantId" = {tenantId} AND outcome."ProjectId" = {projectId}
                        AND usage."Part" IS NOT NULL AND outcome."Terms" && {terms}
                ) AS reads
                GROUP BY reads."ResourceId"
            )
            SELECT resource."Id", (COALESCE(past.score, 0) > 0) AS "Useful"
            FROM resources.resources AS resource
            JOIN resources.versions AS version ON resource."TenantId" = version."TenantId"
                AND resource."Id" = version."ResourceId" AND resource."Latest" = version."Version"
            LEFT JOIN past ON resource."Id" = past."ResourceId"
            CROSS JOIN LATERAL (
                SELECT COALESCE(SUM(
                    (CASE WHEN EXISTS (SELECT FROM unnest(resource."Tags") AS tag WHERE lower(tag) = term) THEN 3 ELSE 0 END)
                    + (CASE WHEN strpos(lower(resource."Name"), term) > 0 OR strpos(lower(version."Summary"), term) > 0 THEN 1 ELSE 0 END)
                ), 0) AS score
                FROM unnest({terms}) AS term
            ) AS words
            WHERE resource."TenantId" = {tenantId} AND version."Status" = {(int)ResourceStatus.Ready}
                AND (resource."OwnerUserId" IS NULL OR resource."OwnerUserId" = {userId})
                AND (resource."ProjectId" = {projectId} OR ({canReadTenant} AND resource."ProjectId" IS NULL))
                AND (words.score > 0 OR COALESCE(past.score, 0) > 0 OR cardinality({terms}) = 0)
            ORDER BY words.score * 3 + COALESCE(past.score, 0) DESC, resource."Id" DESC
            LIMIT 12
            """).ToArrayAsync(ct);
        var keys = ranked.Select(x => x.Id).ToArray();
        var cards = await library.Current(tenantId, userId).Where(x => keys.Contains(x.Row.Id))
            .ToDictionaryAsync(x => x.Row.Id, x => x.Version.Card(x.Row), ct);
        return [.. ranked.Where(x => cards.ContainsKey(x.Id)).Select(x => new ResourceSuggestion(cards[x.Id], x.Useful))];
    }

    public async Task<ResourceSelection[]> ResolveSelectionsAsync(string tenantId, string projectId, string userId,
        IReadOnlyList<string> resourceIds, CancellationToken ct)
    {
        if (resourceIds.Count > 12 || resourceIds.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 120))
            throw Problems.BadRequest("invalid_resource_selection", "Choose up to 12 valid resource IDs");

        var task = new ResourceTask(tenantId, projectId, string.Empty, userId);
        var selections = new List<ResourceSelection>();
        foreach (var id in resourceIds.Distinct(StringComparer.Ordinal))
        {
            var resource = await ForTaskAsync(task, id, ct);
            var version = await library.GetVersionAsync(resource, null, ct);
            if (version.Status != ResourceStatus.Ready)
                throw Problems.Conflict("resource_not_ready", "Resource processing is incomplete");
            selections.Add(new(id, version.Version));
        }
        return [.. selections];
    }

    public async Task AttachSelectionsAsync(ResourceTask task, IReadOnlyList<ResourceSelection> selections, CancellationToken ct)
    {
        await CheckTaskAsync(task, true, ct);
        var rows = new List<UsageRow>();
        foreach (var selection in selections)
        {
            var resource = await ForTaskAsync(task, selection.Id, ct);
            await library.GetVersionAsync(resource, selection.Version, ct);
            rows.Add(NewUsage(task, selection.Id, selection.Version, null, 0, task.UserId, ResourceActor.User));
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO resources.usage ("Id", "TenantId", "TaskId", "ResourceId", "Version", "Part",
                "EstimatedTokens", "ActorId", "ActorKind", "OccurredAt")
            SELECT item.id, {task.TenantId}, {task.TaskId}, item.resource_id, item.version, NULL,
                0, {task.UserId}, {(int)ResourceActor.User}, item.occurred_at
            FROM unnest({rows.Select(row => row.Id).ToArray()}, {rows.Select(row => row.ResourceId).ToArray()},
                {rows.Select(row => row.Version).ToArray()}, {rows.Select(row => row.OccurredAt).ToArray()})
                AS item(id, resource_id, version, occurred_at)
            ON CONFLICT ("TenantId", "TaskId", "ResourceId") WHERE "Part" IS NULL DO NOTHING
            """, ct);
    }

    public async Task<ResourceUsage> AttachAsync(ResourceTask task, string resourceId, CancellationToken ct)
    {
        await CheckTaskAsync(task, true, ct);
        return await AttachCoreAsync(task, resourceId, task.UserId, ResourceActor.User, ct);
    }

    public async Task<ResourceUsage> AttachAgentAsync(ResourceAgent agent, string resourceId, CancellationToken ct)
    {
        var task = ForAgent(agent);
        await CheckTaskAsync(task, true, ct);
        return await AttachCoreAsync(task, resourceId, agent.AgentId, ResourceActor.Agent, ct);
    }

    private async Task<ResourceUsage> AttachCoreAsync(ResourceTask task, string id, string actorId, ResourceActor actor, CancellationToken ct)
    {
        var resource = await ForTaskAsync(task, id, ct);
        var previous = await Attachments(task).SingleOrDefaultAsync(x => x.ResourceId == id, ct);
        if (previous is not null)
            return previous.View();
        var version = await library.GetVersionAsync(resource, null, ct);
        if (version.Status != ResourceStatus.Ready)
            throw Problems.Conflict("resource_not_ready", "Resource processing is incomplete");
        var row = NewUsage(task, id, version.Version, null, 0, actorId, actor);

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO resources.usage ("Id", "TenantId", "TaskId", "ResourceId", "Version", "Part",
                "EstimatedTokens", "ActorId", "ActorKind", "OccurredAt")
            VALUES ({row.Id}, {row.TenantId}, {row.TaskId}, {row.ResourceId}, {row.Version}, NULL,
                0, {row.ActorId}, {(int)row.ActorKind}, {row.OccurredAt})
            ON CONFLICT ("TenantId", "TaskId", "ResourceId") WHERE "Part" IS NULL DO NOTHING
            """, ct);
        return (await Attachments(task).SingleAsync(x => x.ResourceId == id, ct)).View();
    }

    public async Task<IReadOnlyList<ResourceUsage>> UsageAsync(ResourceTask task, CancellationToken ct)
    {
        await CheckTaskAsync(task, false, ct);
        var visible = await VisibleResourcesAsync(task, ct);
        var rows = await (from usage in TaskUsage(task)
                          join resource in db.Resources.AsNoTracking()
                              on new { usage.TenantId, Id = usage.ResourceId } equals new { resource.TenantId, resource.Id }
                          where visible.Contains(usage.ResourceId)
                          orderby usage.OccurredAt, usage.Id
                          select new { Usage = usage, resource.Name }).ToArrayAsync(ct);
        return [.. rows.Select(x => x.Usage.View() with { ResourceName = x.Name })];
    }

    public async Task<IReadOnlyList<string>> SummariesAsync(ResourceTask task, CancellationToken ct) =>
        [.. (await AttachedCardsAsync(task, ct)).Select(card => card.Summary!)];

    public async Task<IReadOnlyList<ResourceCard>> AttachedCardsAsync(ResourceTask task, CancellationToken ct)
    {
        await CheckTaskAsync(task, false, ct);
        var visible = await VisibleResourcesAsync(task, ct);
        var rows = await (from attachment in Attachments(task)
                      join version in db.Versions.AsNoTracking()
                          on new { attachment.TenantId, attachment.ResourceId, attachment.Version }
                          equals new { version.TenantId, version.ResourceId, version.Version }
                      join resource in db.Resources.AsNoTracking()
                          on new { attachment.TenantId, Id = attachment.ResourceId } equals new { resource.TenantId, resource.Id }
                      where visible.Contains(attachment.ResourceId) && version.Summary != null
                      orderby attachment.OccurredAt, attachment.Id
                      select new { Version = version, Row = resource }).ToArrayAsync(ct);
        return [.. rows.Select(x => x.Version.Card(x.Row))];
    }

    public async Task RecordOutcomeAsync(string tenantId, string projectId, string taskId, string taskText, ResourceOutcome outcome, CancellationToken ct)
    {
        var terms = Terms(taskText);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO resources.outcomes ("TenantId", "TaskId", "ProjectId", "Terms", "Outcome")
            VALUES ({tenantId}, {taskId}, {projectId}, {terms}, {(int)outcome})
            ON CONFLICT ("TenantId", "TaskId") DO UPDATE SET "Terms" = EXCLUDED."Terms", "Outcome" = EXCLUDED."Outcome"
            WHERE outcomes."Outcome" <> {(int)ResourceOutcome.Merged}
            """, ct);
    }

    public static int? IndexPage(string key) => key == "index" ? 1 :
        key.StartsWith("index-", StringComparison.Ordinal) && int.TryParse(key.AsSpan(6), out var page) && page is >= 2 and <= 20 ? page : null;

    public async Task<AgentPartIndex> IndexAsync(ResourceAgent agent, string id, int page, CancellationToken ct)
    {
        const int size = 30;
        var task = ForAgent(agent);
        var resource = await ForTaskAsync(task, id, ct);
        var pinned = await Attachments(task).Where(x => x.ResourceId == id).Select(x => (int?)x.Version).SingleOrDefaultAsync(ct);
        var version = await library.GetVersionAsync(resource, pinned, ct);
        var index = await db.Parts.AsNoTracking().Where(x => x.TenantId == task.TenantId && x.ResourceId == id && x.Version == version.Version)
            .OrderBy(x => x.Position).Skip((page - 1) * size).Take(size + 1)
            .Select(x => new ResourcePartIndex(x.Key, x.Label, x.EstimatedTokens, x.Query)).ToArrayAsync(ct);
        return new([.. index.Take(size)], index.Length > size ? $"index-{page + 1}" : null);
    }

    public async Task<ResourcePart> ReadAgentAsync(ResourceAgent agent, string id, string key, JsonElement? query, CancellationToken ct)
    {
        var task = ForAgent(agent);
        var resource = await ForTaskAsync(task, id, ct);
        var pinned = await Attachments(task).Where(x => x.ResourceId == id).Select(x => (int?)x.Version).SingleOrDefaultAsync(ct);
        var version = await library.GetVersionAsync(resource, pinned, ct);
        var part = await library.GetPartAsync(resource, version.Version, key, ct);
        var response = await library.ReadPartAsync(resource, part, query, ct);

        db.Usage.Add(NewUsage(task, id, version.Version, key, response.EstimatedTokens, agent.AgentId, ResourceActor.Agent));
        await db.SaveChangesAsync(ct);
        return response;
    }

    private async Task<string[]> VisibleResourcesAsync(ResourceTask task, CancellationToken ct)
    {
        var subject = Subject.ForUser(task.TenantId, task.UserId);
        var canReadTenant = await auth.CanAsync(subject, ResourcePermissions.Read, null, ct);
        await library.CheckScopeAsync(subject, task.ProjectId, false, ct);
        return await (from resource in db.Resources.AsNoTracking()
                      join usage in TaskUsage(task) on resource.Id equals usage.ResourceId
                      where resource.TenantId == task.TenantId && (resource.OwnerUserId == null || resource.OwnerUserId == task.UserId) &&
                          (resource.ProjectId == task.ProjectId || (canReadTenant && resource.ProjectId == null))
                      select resource.Id).Distinct().ToArrayAsync(ct);
    }

    private async Task<ResourceRow> ForTaskAsync(ResourceTask task, string id, CancellationToken ct)
    {
        var row = await library.GetRowAsync(Subject.ForUser(task.TenantId, task.UserId), id, ct);
        return row.ProjectId is null || row.ProjectId == task.ProjectId ? row : throw Problems.NotFound("Resource not found");
    }

    private async Task CheckTaskAsync(ResourceTask task, bool write, CancellationToken ct)
    {
        if (tasks.SingleOrDefault() is not { } directory || !await directory.CanAccessAsync(task, write, ct))
            throw Problems.Forbidden("Task resources are unavailable");
    }

    private UsageRow NewUsage(ResourceTask task, string id, int version, string? part, int tokens, string actorId, ResourceActor actor) =>
        new() { Id = ids.Create("rus"), TenantId = task.TenantId, TaskId = task.TaskId, ResourceId = id, Version = version,
            Part = part, EstimatedTokens = tokens, ActorId = actorId, ActorKind = actor, OccurredAt = clock.GetUtcNow() };

    private IQueryable<UsageRow> TaskUsage(ResourceTask task) => db.Usage.AsNoTracking()
        .Where(x => x.TenantId == task.TenantId && x.TaskId == task.TaskId);

    private IQueryable<UsageRow> Attachments(ResourceTask task) => TaskUsage(task).Where(x => x.Part == null);

    private static ResourceTask ForAgent(ResourceAgent agent) => new(agent.TenantId, agent.ProjectId, agent.TaskId, agent.UserId);

    [GeneratedRegex(@"[\p{L}\p{Nd}]{3,40}")]
    private static partial Regex Words();

    private static string[] Terms(string text) => [.. Words().Matches(text[..Math.Min(text.Length, 4_000)])
        .Select(x => x.Value.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Take(16)];
}

internal sealed record AgentPartIndex(ResourcePartIndex[] Parts, string? NextPart);

internal sealed record RankedResource(string Id, bool Useful);
