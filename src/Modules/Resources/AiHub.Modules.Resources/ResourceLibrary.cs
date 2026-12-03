using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Resources.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Wolverine.EntityFrameworkCore;

namespace AiHub.Modules.Resources;

internal sealed record ResourcePage(ResourceCard[] Items, string? NextCursor);
internal sealed record ResourceDetail(ResourceCard Card, ResourcePartIndex[] Parts, int[] Versions, ResourceUsage[] Usage);

internal sealed class ResourceLibrary(IDbContextOutbox<ResourcesDbContext> outbox, IPrefixedIdGenerator ids, TimeProvider clock,
    IAuthorizer auth, IProjectDirectory projects, IPluginResourceTypes plugins, IEnumerable<IResourceTaskAccess> tasks)
{
    private const int PageSize = 30;
    private const int MaxFileSize = 24 * 1024 * 1024;
    private ResourcesDbContext Db => outbox.DbContext;

    public async Task<ResourcePage> ListAsync(Subject subject, string? project, string? query, string? after, string? scope, CancellationToken ct)
    {
        await CheckScopeAsync(subject, project, false, ct);
        var rows = Current(subject.TenantId, subject.Id).Where(x => x.Row.ProjectId == project);
        if (scope == "mine")
            rows = rows.Where(x => x.Row.OwnerUserId == subject.Id);
        else if (scope == "workspace")
            rows = rows.Where(x => x.Row.OwnerUserId == null);
        else if (scope is not (null or "" or "all"))
            throw Problems.BadRequest("invalid_resource_scope", "Scope must be all, mine or workspace");
        if (!string.IsNullOrWhiteSpace(query))
        {
            if (query.Length > 200)
                throw Problems.BadRequest("invalid_resource_query", "Resource query is too long");
            var escaped = "%" + query.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
            rows = rows.Where(x => EF.Functions.ILike(x.Row.Name, escaped)
                || EF.Functions.ILike(x.Row.Folder, escaped) || EF.Functions.ILike(x.Version.Summary!, escaped) || x.Row.Tags.Contains(query));
        }
        if (after is not null)
            rows = rows.Where(x => string.Compare(x.Row.Id, after) < 0);
        var found = await rows.OrderByDescending(x => x.Row.Id).Take(PageSize + 1).ToListAsync(ct);
        return new ResourcePage(found.Take(PageSize).Select(x => x.Version.Card(x.Row)).ToArray(),
            found.Count > PageSize ? found[PageSize - 1].Row.Id : null);
    }

    public async Task<IReadOnlyList<PluginResourceType>> TypesAsync(Subject subject, string? project, CancellationToken ct)
    {
        await CheckScopeAsync(subject, project, false, ct);
        return [.. ResourceTypes.BuiltIn, .. await plugins.ListAsync(subject.TenantId, project, ct)];
    }

    public async Task<ResourceCard> UploadAsync(HttpContext http, Subject subject, IFormCollection form, string? id, CancellationToken ct)
    {
        var row = id is null ? null : await GetRowAsync(subject, id, ct);
        var project = row is null ? EmptyToNull(form["project_id"].ToString()) : row.ProjectId;
        await CheckScopeAsync(subject, project, true, ct);
        await EndpointAuthorizationExtensions.EnsureAllowedAsync(http,
            project is null ? ResourcePermissions.Upload : ProjectPermissions.Update,
            project is null ? null : () => ValueTask.FromResult<ResourceRef?>(new(ProjectPermissions.Resource, project)));

        var file = form.Files.GetFile("file");
        if (file is null || form.Files.Count != 1 || file.Length is <= 0 or > MaxFileSize)
            throw Problems.BadRequest("invalid_resource_file", "Upload one file of at most 24 MiB");

        var bytes = new byte[(int)file.Length];
        await using (var stream = file.OpenReadStream())
            await stream.ReadExactlyAsync(bytes, ct);

        var contentType = file.ContentType.Split(';', 2)[0].Trim().ToLowerInvariant();
        if (contentType.Length is 0 or > 120)
            contentType = "application/octet-stream";

        var kind = row?.Type ?? EmptyToNull(form["type"].ToString()) ?? ResourceTypes.Infer(contentType, bytes);
        if (kind is null || (kind.StartsWith(IPluginResourceTypes.Prefix, StringComparison.Ordinal)
            ? !(await plugins.ListAsync(subject.TenantId, project, ct)).Any(x => x.Key == kind)
            : ResourceTypes.Infer(contentType, bytes) != kind))
            throw Problems.BadRequest("invalid_resource_type", "The file does not match an available resource type");

        if (row is null)
        {
            var folder = form["folder"].ToString().Trim();
            var tags = form["tags"].ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var name = Path.GetFileName(file.FileName.Replace('\\', '/')).Trim();
            if (name.Length is 0 or > 240 || folder.Length > 200 || tags.Length > 20 || tags.Any(x => x.Length > 60)
                || name.Any(char.IsControl) || folder.Any(char.IsControl) || tags.Any(tag => tag.Any(char.IsControl)))
                throw Problems.BadRequest("invalid_resource_metadata", "Resource name, folder or tags are invalid");

            var scope = form["scope"].ToString();
            if (scope is not ("" or "workspace" or "personal"))
                throw Problems.BadRequest("invalid_resource_scope", "Scope must be workspace or personal");
            row = new ResourceRow { TenantId = subject.TenantId, ProjectId = project, Id = ids.Create("res"), Type = kind,
                Name = name, Folder = folder, Tags = tags, OwnerUserId = scope == "personal" ? subject.Id : null };
            Db.Resources.Add(row);
        }

        var revision = new ResourceVersion { TenantId = row.TenantId, ResourceId = row.Id, Version = ++row.Latest,
            Status = ResourceStatus.Queued, CreatedAt = clock.GetUtcNow() };
        Db.Versions.Add(revision);
        Db.Blobs.Add(new() { TenantId = row.TenantId, ResourceId = row.Id, Version = revision.Version, Bytes = bytes, ContentType = contentType });
        await outbox.PublishAsync(new ProcessResource(row.TenantId, row.Id, revision.Version));
        try
        {
            await outbox.SaveChangesAndFlushMessagesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw Problems.Conflict("resource_version_conflict", "A new version was uploaded concurrently");
        }

        return revision.Card(row);
    }

    public async Task<ResourceDetail> DetailAsync(Subject subject, string id, int? version, CancellationToken ct)
    {
        var row = await GetRowAsync(subject, id, ct);
        var revision = await GetVersionAsync(row, version, ct);
        var parts = await PartRows(row, revision.Version).OrderBy(x => x.Position)
            .Select(x => new ResourcePartIndex(x.Key, x.Label, x.EstimatedTokens, x.Query)).ToArrayAsync(ct);
        var versions = await Db.Versions.AsNoTracking().Where(x => x.TenantId == row.TenantId && x.ResourceId == row.Id)
            .OrderByDescending(x => x.Version).Select(x => x.Version).ToArrayAsync(ct);

        ResourceUsage[] usage = [];
        if (tasks.SingleOrDefault() is { } taskAccess)
        {
            var entries = await Db.Usage.AsNoTracking().Where(x => x.TenantId == row.TenantId && x.ResourceId == row.Id)
                .OrderByDescending(x => x.OccurredAt).ThenByDescending(x => x.Id).Take(250).ToArrayAsync(ct);
            var visible = await taskAccess.VisibleAsync(row.TenantId, subject.Id, entries.Select(x => x.TaskId).Distinct().ToArray(), ct);
            usage = entries.Where(x => visible.Contains(x.TaskId)).Select(x => x.View()).ToArray();
        }

        return new ResourceDetail(revision.Card(row), parts, versions, usage);
    }

    public async Task<ResourcePart> PreviewAsync(Subject subject, string id, int? version, string key, CancellationToken ct)
    {
        var row = await GetRowAsync(subject, id, ct);
        var revision = await GetVersionAsync(row, version, ct);
        var part = await GetPartAsync(row, revision.Version, key, ct);
        return part.View();
    }

    public async Task<ResourcePart> QueryAsync(Subject subject, string id, int? version, string key, JsonElement query, CancellationToken ct)
    {
        var row = await GetRowAsync(subject, id, ct);
        var revision = await GetVersionAsync(row, version, ct);
        var part = await GetPartAsync(row, revision.Version, key, ct);
        return await ReadPartAsync(row, part, query, ct);
    }

    internal async Task<ResourcePart> ReadPartAsync(ResourceRow resource, CachedPart part, JsonElement? query, CancellationToken ct)
    {
        if (!part.Query)
        {
            if (query is not null)
                throw Problems.BadRequest("invalid_resource_part", "This part does not accept a query");
            return part.View();
        }

        if (query is not { ValueKind: JsonValueKind.Object } args || args.GetRawText().Length > 2000)
            throw Problems.BadRequest("invalid_resource_part", "The resource part needs a query object");

        try
        {
            var result = ResourceProcessing.ConvertPart(await plugins.ReadAsync(
                ResourceProcessing.Scope(resource, part.Version), part.Key, args, ids.Create("rrq"), ct));
            if (result.Key != part.Key || result.Query)
                throw new InvalidDataException("Unexpected plugin part");
            return new ResourcePart(part.Key, result.Label, result.Text,
                result.Jpeg is null ? null : Convert.ToBase64String(result.Jpeg), result.Tokens);
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or JsonException)
        {
            throw Problems.Conflict("resource_part_unavailable", "The plugin did not return a valid part");
        }
    }

    public async Task<ResourceCard> ShareAsync(HttpContext http, Subject subject, string id, CancellationToken ct)
    {
        var row = await GetRowAsync(subject, id, ct);
        if (row.OwnerUserId is null)
            return (await GetVersionAsync(row, null, ct)).Card(row);
        await CheckScopeAsync(subject, row.ProjectId, true, ct);
        await EndpointAuthorizationExtensions.EnsureAllowedAsync(http,
            row.ProjectId is null ? ResourcePermissions.Upload : ProjectPermissions.Update,
            row.ProjectId is null ? null : () => ValueTask.FromResult<ResourceRef?>(new(ProjectPermissions.Resource, row.ProjectId)));
        row.OwnerUserId = null;
        await Db.SaveChangesAsync(ct);
        return (await GetVersionAsync(row, null, ct)).Card(row);
    }

    internal IQueryable<CatalogEntry> Current(string tenantId, string userId) =>
        from row in Db.Resources.AsNoTracking()
        join version in Db.Versions.AsNoTracking()
            on new { row.TenantId, Id = row.Id, Version = row.Latest } equals new { version.TenantId, Id = version.ResourceId, version.Version }
        where row.TenantId == tenantId && (row.OwnerUserId == null || row.OwnerUserId == userId)
        select new CatalogEntry { Row = row, Version = version };

    internal async Task<ResourceRow> GetRowAsync(Subject subject, string id, CancellationToken ct)
    {
        var row = await Db.Resources.SingleOrDefaultAsync(x => x.TenantId == subject.TenantId && x.Id == id, ct)
            ?? throw Problems.NotFound("Resource not found");
        if (row.OwnerUserId is not null && row.OwnerUserId != subject.Id)
            throw Problems.NotFound("Resource not found");
        await CheckScopeAsync(subject, row.ProjectId, false, ct);
        return row;
    }

    internal async Task<ResourceVersion> GetVersionAsync(ResourceRow row, int? version, CancellationToken ct) =>
        await Db.Versions.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == row.TenantId && x.ResourceId == row.Id && x.Version == (version ?? row.Latest), ct)
            ?? throw Problems.NotFound("Resource version not found");

    internal async Task<CachedPart> GetPartAsync(ResourceRow row, int version, string key, CancellationToken ct) =>
        await PartRows(row, version).SingleOrDefaultAsync(x => x.Key == key, ct)
            ?? throw Problems.NotFound("Resource part not found");

    internal async Task CheckScopeAsync(Subject subject, string? project, bool write, CancellationToken ct)
    {
        var resource = project is null ? (ResourceRef?)null : new ResourceRef(ProjectPermissions.Resource, project);
        var permission = project is null ? (write ? ResourcePermissions.Upload : ResourcePermissions.Read)
            : (write ? ProjectPermissions.Update : ProjectPermissions.Read);
        if (!await auth.CanAsync(subject, permission, resource, ct))
            throw Problems.Forbidden("Resource scope is unavailable");
        if (project is not null && await projects.GetAsync(subject.TenantId, project, ct) is null)
            throw Problems.NotFound("Project not found");
    }

    private IQueryable<CachedPart> PartRows(ResourceRow row, int version) => Db.Parts.AsNoTracking()
        .Where(x => x.TenantId == row.TenantId && x.ResourceId == row.Id && x.Version == version);

    private static string? EmptyToNull(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    internal sealed class CatalogEntry
    {
        public required ResourceRow Row { get; init; }
        public required ResourceVersion Version { get; init; }
    }
}
