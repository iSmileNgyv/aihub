using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Features;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Projects.EnvVars;

internal sealed class RemoteServerEndpoints : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup(ProjectRoutes.Item + "/remote-server").WithTags(ProjectsModule.Tag);
        group.MapGet("", async ([FromRoute(Name = ProjectRoutes.Id)] string id, RemoteServerSettings settings, CancellationToken ct) =>
                TypedResults.Ok(await settings.ReadAsync(id, ct)))
            .RequirePermission(ProjectPermissions.SecretsRead, ProjectRoutes.ResourceAsync).WithName("getProjectRemoteServer");
        group.MapPut("", async ([FromRoute(Name = ProjectRoutes.Id)] string id, RemoteServerInput body,
                RemoteServerSettings settings, HttpContext http, CancellationToken ct) =>
                TypedResults.Ok(await settings.PutAsync(id, body, http, ct)))
            .RequirePermission(ProjectPermissions.SecretsWrite, ProjectRoutes.ResourceAsync, deferStepUp: true).WithName("putProjectRemoteServer");
        group.MapDelete("", async ([FromRoute(Name = ProjectRoutes.Id)] string id, RemoteServerSettings settings, HttpContext http, CancellationToken ct) =>
        {
            await settings.DeleteAsync(id, http, ct);
            return TypedResults.NoContent();
        }).RequirePermission(ProjectPermissions.SecretsWrite, ProjectRoutes.ResourceAsync, deferStepUp: true).WithName("deleteProjectRemoteServer");
    }
}

internal sealed record RemoteServerInput(string? Host, int Port, string? User, string? HostKey, string? PrivateKey);

internal sealed partial class RemoteServerSettings(ProjectsDbContext db, EnvVault vault, ProjectScope scope, IPrefixedIdGenerator ids, TimeProvider clock)
    : IProjectRemoteServers
{
    // Dedicated vault slot, outside the environments that are exported or injected into processes.
    private const string Environment = "remote_server";
    private const string Name = "SSH_IDENTITY";

    public async Task<ProjectRemoteServer?> FindAsync(string tenantId, string projectId, CancellationToken cancellationToken)
    {
        var row = await Rows(tenantId, projectId).AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        return Read(row);
    }

    public async Task<object> ReadAsync(string projectId, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        await scope.GetAsync(caller, projectId, ct);
        return View(await FindAsync(caller.TenantId, projectId, ct));
    }

    public async Task<object> PutAsync(string projectId, RemoteServerInput input, HttpContext http, CancellationToken ct)
    {
        var caller = await AuthorizeAsync(http, ct);
        await scope.GetAsync(caller, projectId, ct);
        var host = input.Host?.Trim() ?? "";
        var user = input.User?.Trim() ?? "";
        var hostKey = input.HostKey?.Trim() ?? "";
        if (host.Length > 253 || (!HostPattern().IsMatch(host) && !IPAddress.TryParse(host, out _))
            || input.Port is < 1 or > 65535 || !UserPattern().IsMatch(user))
        {
            throw Invalid("host", "Enter an SSH host, port and account name.");
        }

        if (!SourceRules.IsSshHostKey(hostKey))
        {
            throw Invalid("host_key", "Enter an OpenSSH public host key without its hostname or comment.");
        }

        var row = await Rows(caller.TenantId, projectId).SingleOrDefaultAsync(ct);
        var previous = Read(row);
        var key = input.PrivateKey?.Replace("\r\n", "\n", StringComparison.Ordinal).Trim() ?? (previous is not null && previous.Host == host && previous.Port == input.Port &&
            previous.User == user && previous.HostKey == hostKey ? previous.PrivateKey : "");
        if (key.Length > 24_000 || !key.StartsWith("-----BEGIN OPENSSH PRIVATE KEY-----\n", StringComparison.Ordinal)
            || !key.EndsWith("\n-----END OPENSSH PRIVATE KEY-----", StringComparison.Ordinal))
        {
            throw Invalid("private_key", "Enter an OpenSSH private key for this endpoint.");
        }

        var now = clock.GetUtcNow();
        if (row is null)
        {
            row = new EnvVarRow
            {
                Id = ids.Create(EnvVarRow.IdPrefix), TenantId = caller.TenantId, ProjectId = projectId, Environment = Environment,
                Name = Name, Kind = EnvKinds.Secret, CreatedAt = now, UpdatedAt = now,
            };
            db.EnvVars.Add(row);
        }

        var target = new ProjectRemoteServer(host, input.Port, user, hostKey, key);
        row.ProtectedValue = vault.Protect(row, JsonSerializer.Serialize(target));
        row.UpdatedAt = now;
        row.UpdatedBy = caller.Id;
        await AuditAsync(caller, projectId, previous is null ? EnvActions.Create : EnvActions.Update, ct);
        return View(target);
    }

    public async Task DeleteAsync(string projectId, HttpContext http, CancellationToken ct)
    {
        var caller = await AuthorizeAsync(http, ct);
        await scope.GetAsync(caller, projectId, ct);
        if (await Rows(caller.TenantId, projectId).SingleOrDefaultAsync(ct) is { } row)
        {
            db.EnvVars.Remove(row);
            await AuditAsync(caller, projectId, EnvActions.Delete, ct);
        }
    }

    private IQueryable<EnvVarRow> Rows(string tenantId, string projectId) => db.EnvVars.Where(x =>
        x.TenantId == tenantId && x.ProjectId == projectId && x.Environment == Environment && x.Name == Name);

    private ProjectRemoteServer? Read(EnvVarRow? row) =>
        row is null ? null : JsonSerializer.Deserialize<ProjectRemoteServer>(vault.Unprotect(row));

    private static object View(ProjectRemoteServer? target) =>
        target is null ? new { } : new { target.Host, target.Port, target.User, target.HostKey };

    private async Task<Subject> AuthorizeAsync(HttpContext http, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        await EndpointAuthorizationExtensions.RequireStepUpAsync(http, caller.TenantId, caller.Id, ProjectPermissions.SecretsWrite);
        return caller;
    }

    private async Task AuditAsync(Subject caller, string projectId, string action, CancellationToken ct)
    {
        db.EnvAudit.Add(new EnvAuditRow
        {
            Id = ids.Create(EnvAuditRow.IdPrefix), TenantId = caller.TenantId, ProjectId = projectId, Environment = Environment,
            Name = Name, Action = action, ActorId = caller.Id, At = clock.GetUtcNow(),
        });
        await db.SaveChangesAsync(ct);
    }

    private static ProblemException Invalid(string field, string message) => Problems.Validation(new Dictionary<string, string[]> { [field] = [message] });

    [GeneratedRegex(@"\A[a-zA-Z0-9][a-zA-Z0-9.-]*\z")]
    private static partial Regex HostPattern();

    [GeneratedRegex(@"\A[a-zA-Z_][a-zA-Z0-9_.-]{0,63}\z")]
    private static partial Regex UserPattern();
}
