using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Features;
using AiHub.Modules.Projects.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Http;

namespace AiHub.Modules.Projects.EnvVars;

internal sealed record EnvVarView(string Name, string Kind, string? Value, bool Masked, bool AgentAccess, DateTimeOffset UpdatedAt, string? UpdatedBy);

internal sealed record EnvVarInput(string? Kind, string? Value, bool? AgentAccess);

internal sealed record EnvRevealView(string Name, string Environment, string Value);

internal sealed record EnvPreviewEntry(string Name, string SuggestedKind, bool Exists, int Line);

internal sealed record EnvPreviewView(IReadOnlyList<EnvPreviewEntry> Entries, IReadOnlyList<string> Errors);

internal sealed record EnvImportInput(string? Environment, string? Text, Dictionary<string, string>? Kinds, bool? Overwrite);

internal sealed record EnvImportResult(int Created, int Updated, int Skipped, IReadOnlyList<string> Errors);

internal sealed record SecretNameView(string? App, string Name, bool Set, DateTimeOffset UpdatedAt);

internal sealed record SecretsPutInput(string? App, Dictionary<string, string?>? Values);

/// <summary>Variables and secrets per project and environment. Secret values are encrypted, never listed, and only leave through an audited reveal.</summary>
internal sealed class EnvHandler(
    ProjectsDbContext db, ProjectScope scope, EnvVault vault, IAuthorizer authorizer, IPrefixedIdGenerator ids, TimeProvider clock, ICurrentUser user)
{
    private const int MaxVariables = 1000;

    public async Task<IReadOnlyList<EnvVarView>> ListAsync(string projectId, string? environment, CancellationToken ct)
    {
        var (caller, env) = await OpenAsync(projectId, environment, ct);
        var showPlain = env != EnvNames.Production || await CanProductionAsync(caller, projectId, ct);
        var rows = await db.EnvVars.AsNoTracking().Where(x => x.ProjectId == projectId && x.Environment == env).OrderBy(x => x.Name).ToListAsync(ct);
        return rows.Select(x => View(x, showPlain)).ToList();
    }

    public async Task<EnvVarView> PutAsync(string projectId, string? environment, string name, EnvVarInput input, HttpContext http, CancellationToken ct)
    {
        var (caller, env) = await OpenAsync(projectId, environment, ct);
        await RequireWriteAsync(caller, projectId, env, ct);
        await RequireSecretStepUpAsync(http, caller, env, ProjectPermissions.SecretsWrite);
        var row = await db.EnvVars.SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Environment == env && x.Name == name, ct);
        var created = row is null;
        await ApplyAsync(caller, row, projectId, env, name, input.Kind, input.Value, input.AgentAccess, ct);
        await db.SaveChangesAsync(ct);
        var saved = await db.EnvVars.AsNoTracking().SingleAsync(x => x.ProjectId == projectId && x.Environment == env && x.Name == name, ct);
        await AuditAsync(caller, projectId, env, name, created ? EnvActions.Create : EnvActions.Update, ct);
        return View(saved, true);
    }

    public async Task DeleteAsync(string projectId, string? environment, string name, HttpContext http, CancellationToken ct)
    {
        var (caller, env) = await OpenAsync(projectId, environment, ct);
        await RequireWriteAsync(caller, projectId, env, ct);
        await RequireSecretStepUpAsync(http, caller, env, ProjectPermissions.SecretsWrite);
        var deleted = await db.EnvVars.Where(x => x.ProjectId == projectId && x.Environment == env && x.Name == name).ExecuteDeleteAsync(ct);
        if (deleted == 0)
        {
            throw Problems.NotFound("Variable not found");
        }

        await AuditAsync(caller, projectId, env, name, EnvActions.Delete, ct);
    }

    public async Task<EnvRevealView> RevealAsync(string projectId, string? environment, string name, HttpContext http, CancellationToken ct)
    {
        var (caller, env) = await OpenAsync(projectId, environment, ct);
        if (env == EnvNames.Production && !await CanProductionAsync(caller, projectId, ct))
        {
            throw Problems.Forbidden("Only a project owner can reveal production values");
        }

        await RequireSecretStepUpAsync(http, caller, env, ProjectPermissions.SecretsReveal);
        var row = await db.EnvVars.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Environment == env && x.Name == name, ct)
                  ?? throw Problems.NotFound("Variable not found");
        await AuditAsync(caller, projectId, env, name, EnvActions.Reveal, ct);
        return new EnvRevealView(name, env, vault.ValueOf(row));
    }

    public async Task<EnvPreviewView> PreviewAsync(string projectId, string? environment, string? text, CancellationToken ct)
    {
        var (_, env) = await OpenAsync(projectId, environment, ct);
        var parsed = EnvFormat.Parse(text ?? string.Empty);
        var existing = (await db.EnvVars.AsNoTracking().Where(x => x.ProjectId == projectId && x.Environment == env).Select(x => x.Name).ToListAsync(ct)).ToHashSet();
        return new EnvPreviewView(parsed.Entries.Select(x => new EnvPreviewEntry(x.Name, x.SuggestedKind, existing.Contains(x.Name), x.Line)).ToList(), parsed.Errors);
    }

    public async Task<EnvImportResult> ImportAsync(string projectId, EnvImportInput input, HttpContext http, CancellationToken ct)
    {
        var (caller, env) = await OpenAsync(projectId, input.Environment, ct);
        await RequireWriteAsync(caller, projectId, env, ct);
        await RequireSecretStepUpAsync(http, caller, env, ProjectPermissions.SecretsWrite);
        var parsed = EnvFormat.Parse(input.Text ?? string.Empty);
        var rows = await db.EnvVars.Where(x => x.ProjectId == projectId && x.Environment == env).ToDictionaryAsync(x => x.Name, ct);
        int created = 0, updated = 0, skipped = 0;
        foreach (var entry in parsed.Entries)
        {
            var kind = input.Kinds is not null && input.Kinds.TryGetValue(entry.Name, out var chosen) && IsKind(chosen) ? chosen : entry.SuggestedKind;
            if (rows.TryGetValue(entry.Name, out var row))
            {
                if (input.Overwrite != true)
                {
                    skipped++;
                    continue;
                }

                await ApplyAsync(caller, row, projectId, env, entry.Name, kind, entry.Value, null, ct);
                updated++;
            }
            else
            {
                await ApplyAsync(caller, null, projectId, env, entry.Name, kind, entry.Value, null, ct);
                created++;
            }
        }

        await db.SaveChangesAsync(ct);
        await AuditAsync(caller, projectId, env, null, EnvActions.Import, ct);
        return new EnvImportResult(created, updated, skipped, parsed.Errors);
    }

    public async Task<string> ExportAsync(string projectId, string? environment, CancellationToken ct)
    {
        var (caller, env) = await OpenAsync(projectId, environment, ct);
        if (env == EnvNames.Production && !await CanProductionAsync(caller, projectId, ct))
        {
            throw Problems.Forbidden("Only a project owner can export production values");
        }

        var rows = await db.EnvVars.AsNoTracking().Where(x => x.ProjectId == projectId && x.Environment == env && x.Kind == EnvKinds.Plain).ToListAsync(ct);
        await AuditAsync(caller, projectId, env, null, EnvActions.Export, ct);
        return EnvFormat.Export(rows.Select(x => KeyValuePair.Create(x.Name, x.Value ?? string.Empty)));
    }

    /// <summary>Contract <c>GET …/secrets</c>: the development secrets, names and state only.</summary>
    public async Task<IReadOnlyList<SecretNameView>> SecretNamesAsync(string projectId, CancellationToken ct)
    {
        await scope.GetAsync(projectId, ct);
        var rows = await db.EnvVars.AsNoTracking().Where(x => x.ProjectId == projectId && x.Environment == EnvNames.Development && x.Kind == EnvKinds.Secret)
            .OrderBy(x => x.Name).ToListAsync(ct);
        return rows.Select(x => new SecretNameView(null, x.Name, true, x.UpdatedAt)).ToList();
    }

    /// <summary>Contract <c>PUT …/secrets</c>: write development secrets, <c>null</c> deletes.</summary>
    public async Task PutSecretsAsync(string projectId, SecretsPutInput input, CancellationToken ct)
    {
        var (caller, env) = await OpenAsync(projectId, EnvNames.Development, ct);
        foreach (var (name, value) in input.Values ?? [])
        {
            if (value is null)
            {
                await db.EnvVars.Where(x => x.ProjectId == projectId && x.Environment == env && x.Name == name).ExecuteDeleteAsync(ct);
                await AuditAsync(caller, projectId, env, name, EnvActions.Delete, ct);
                continue;
            }

            var row = await db.EnvVars.SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Environment == env && x.Name == name, ct);
            await ApplyAsync(caller, row, projectId, env, name, EnvKinds.Secret, value, null, ct);
            await db.SaveChangesAsync(ct);
            await AuditAsync(caller, projectId, env, name, row is null ? EnvActions.Create : EnvActions.Update, ct);
        }
    }

    private async Task ApplyAsync(Subject caller, EnvVarRow? row, string projectId, string env, string name, string? kind, string? value, bool? agentAccess, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (!EnvFormat.ValidName(name))
        {
            errors["name"] = ["Use letters, digits and underscores; do not start with a digit."];
        }

        if (kind is not null && !IsKind(kind))
        {
            errors["kind"] = ["Kind must be plain or secret."];
        }

        if (value is { Length: > EnvFormat.MaxValueLength })
        {
            errors["value"] = ["Value is too long."];
        }

        if (row is null && value is null)
        {
            errors["value"] = ["A value is required."];
        }

        if (row is null && await db.EnvVars.CountAsync(x => x.ProjectId == projectId, ct) >= MaxVariables)
        {
            errors["name"] = ["Too many variables in this project."];
        }

        if (errors.Count > 0)
        {
            throw Problems.Validation(errors);
        }

        var now = clock.GetUtcNow();
        var target = kind ?? row?.Kind ?? EnvKinds.Secret;
        if (row is null)
        {
            row = new EnvVarRow
            {
                Id = ids.Create(EnvVarRow.IdPrefix), TenantId = caller.TenantId, ProjectId = projectId, Environment = env, Name = name,
                Kind = target, CreatedAt = now, UpdatedAt = now,
            };
            db.EnvVars.Add(row);
        }

        var plain = value ?? vault.ValueOf(row);
        row.Kind = target;
        row.Value = target == EnvKinds.Plain ? plain : null;
        row.ProtectedValue = target == EnvKinds.Secret ? vault.Protect(row, plain) : null;
        row.AgentAccess = agentAccess ?? row.AgentAccess;
        row.UpdatedAt = now;
        row.UpdatedBy = user.UserId;
    }

    private async Task<(Subject Caller, string Environment)> OpenAsync(string projectId, string? environment, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        await scope.GetAsync(caller, projectId, ct);
        var env = environment ?? EnvNames.Development;
        if (!EnvNames.All.Contains(env))
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["environment"] = ["Use development, staging or production."] });
        }

        return (caller, env);
    }

    private async Task RequireWriteAsync(Subject caller, string projectId, string env, CancellationToken ct)
    {
        if (env == EnvNames.Production && !await CanProductionAsync(caller, projectId, ct))
        {
            throw Problems.Forbidden("Only a project owner can change production values");
        }
    }

    private static Task RequireSecretStepUpAsync(HttpContext http, Subject caller, string env, PermissionKey permission) =>
        EndpointAuthorizationExtensions.RequireStepUpAsync(http, caller.TenantId, caller.Id, permission,
            env == EnvNames.Production ? ProjectPermissions.SecretsProduction : null);

    private Task<bool> CanProductionAsync(Subject caller, string projectId, CancellationToken ct) =>
        authorizer.CanAsync(caller, ProjectPermissions.SecretsProduction, new ResourceRef(ProjectPermissions.Resource, projectId), ct);

    private async Task AuditAsync(Subject caller, string projectId, string env, string? name, string action, CancellationToken ct)
    {
        db.EnvAudit.Add(new EnvAuditRow
        {
            Id = ids.Create(EnvAuditRow.IdPrefix), TenantId = caller.TenantId, ProjectId = projectId, Environment = env, Name = name, Action = action,
            ActorId = user.UserId, At = clock.GetUtcNow(),
        });
        await db.SaveChangesAsync(ct);
    }

    private static bool IsKind(string? kind) => kind is EnvKinds.Plain or EnvKinds.Secret;

    private static EnvVarView View(EnvVarRow row, bool showPlain) =>
        new(row.Name, row.Kind, row.Kind == EnvKinds.Plain && showPlain ? row.Value : null, row.Kind == EnvKinds.Secret || !showPlain, row.AgentAccess, row.UpdatedAt, row.UpdatedBy);
}

/// <summary>Resolves values for the runtime and for other modules; this is the only place besides reveal that decrypts.</summary>
internal sealed class EnvResolver(ProjectsDbContext db, EnvVault vault) : IProjectEnvironment
{
    public async Task<IReadOnlyDictionary<string, string>> DevelopmentValuesAsync(string tenantId, string projectId, CancellationToken ct)
    {
        var rows = await db.EnvVars.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProjectId == projectId && x.Environment == EnvNames.Development).ToListAsync(ct);
        return rows.ToDictionary(x => x.Name, vault.ValueOf, StringComparer.Ordinal);
    }

    public async Task<IReadOnlyList<string>> NamesAsync(string tenantId, string projectId, CancellationToken cancellationToken) =>
        await db.EnvVars.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProjectId == projectId && x.Environment == EnvNames.Development)
            .OrderBy(x => x.Name).Select(x => x.Name).ToListAsync(cancellationToken);

    public async Task<IReadOnlyDictionary<string, string>> AgentValuesAsync(string tenantId, string projectId, CancellationToken cancellationToken)
    {
        var rows = await db.EnvVars.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ProjectId == projectId && x.Environment == EnvNames.Development && x.AgentAccess).ToListAsync(cancellationToken);
        return rows.ToDictionary(x => x.Name, vault.ValueOf, StringComparer.Ordinal);
    }

    public async Task<IReadOnlyList<string>> NamesAsync(string tenantId, string projectId, string environment, CancellationToken cancellationToken) =>
        await db.EnvVars.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProjectId == projectId && x.Environment == environment)
            .OrderBy(x => x.Name).Select(x => x.Name).ToListAsync(cancellationToken);

    public async Task<IReadOnlyDictionary<string, string>> ValuesAsync(string tenantId, string projectId, string environment, CancellationToken cancellationToken)
    {
        var rows = await db.EnvVars.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProjectId == projectId && x.Environment == environment).ToListAsync(cancellationToken);
        return rows.ToDictionary(x => x.Name, vault.ValueOf, StringComparer.Ordinal);
    }
}
