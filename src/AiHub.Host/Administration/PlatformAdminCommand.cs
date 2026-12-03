using System.Data;
using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Plugins.Contracts;
using Npgsql;

namespace AiHub.Host.Administration;

/// <summary>Offline maintenance commands. Run from a trusted host with the API and worker stopped.</summary>
internal static class PlatformAdminCommand
{
    public const string Name = "platform-admin";

    public static async Task<int> RunAsync(IServiceProvider services, string[] args, CancellationToken ct)
    {
        try
        {
            var actor = Environment.GetEnvironmentVariable("AIHUB_ADMIN_ACTOR")
                ?? throw new AdminCommandException("Set AIHUB_ADMIN_ACTOR to the platform administrator's user ID.");
            if (!services.GetRequiredService<IPlatformAdmins>().IsPlatformAdmin(actor))
                throw new AdminCommandException("The actor is not a configured platform administrator.");

            await using var scope = services.CreateAsyncScope();
            if (args is ["plugin-refresh", var pluginTenant, var pluginInstall, "--apply"])
            {
                var version = await scope.ServiceProvider.GetRequiredService<IPluginMaintenance>().RefreshAsync(pluginTenant, pluginInstall, actor, ct);
                Console.WriteLine($"Plugin manifest refreshed to version {version}.");
                return 0;
            }
            if (args is ["plugin-list-entry", var settingsTenant, var settingsInstall, var key, var entry, "--apply"])
            {
                await scope.ServiceProvider.GetRequiredService<IPluginMaintenance>().SetListEntryAsync(settingsTenant, settingsInstall, key, entry, actor, ct);
                Console.WriteLine("Plugin setting updated.");
                return 0;
            }

            if (args is ["permissions", var tenant, var user, ..] && args.Length is 3 or 5)
            {
                ResourceRef? resource = args.Length == 5 ? new(args[3], args[4]) : null;
                var report = await scope.ServiceProvider.GetRequiredService<IAuthorizer>()
                    .ReportAsync(Subject.ForUser(tenant, user), resource, ct, explain: true);
                Console.WriteLine(JsonSerializer.Serialize(report));
                return 0;
            }

            var apply = args.LastOrDefault() == "--apply";
            var parameters = apply ? args[..^1] : args;
            await using var connection = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var sql = new AdminSql(connection, transaction, actor, services.GetRequiredService<IPrefixedIdGenerator>(), ct);
            await sql.ExecuteAsync("SET LOCAL lock_timeout = '10s'");
            var catalog = services.GetRequiredService<PermissionCatalog>();
            switch (parameters)
            {
                case ["transfer-project", var source, var destination, var destinationName, var project, var account, var installation, var credentials, var resources]:
                    await ProjectTenantTransfer.RunAsync(sql, services, source, destination, destinationName, project,
                        account == "-" ? null : account, installation == "-" ? null : installation, Split(credentials), Split(resources),
                        dryRun: !apply);
                    break;
                case ["add-member", var destination, var userId, var displayName, var role, var permissions, var grants]:
                    await AddMemberAsync(sql, catalog, destination, userId, displayName, role, Split(permissions), Split(grants));
                    break;
                default:
                    throw new AdminCommandException("Usage: platform-admin transfer-project SOURCE DESTINATION DESTINATION_NAME PROJECT MODEL_ACCOUNT PLUGIN_INSTALL CREDENTIAL_IDS RESOURCE_IDS [--apply] | add-member TENANT USER_ID DISPLAY_NAME ROLE PERMISSIONS GRANTS [--apply] | permissions TENANT USER_ID [RESOURCE_TYPE RESOURCE_ID]. Use '-' for empty lists, comma-separated list entries, and RESOURCE_TYPE:RESOURCE_ID:ROLE for grants.");
            }

            if (apply)
                await transaction.CommitAsync(ct);
            else
                await transaction.RollbackAsync(ct);
            Console.WriteLine(apply ? "Committed." : "Dry run rolled back.");
            return 0;
        }
        catch (AdminCommandException error)
        {
            Console.Error.WriteLine(error.Message);
            return 2;
        }
        catch (PostgresException error)
        {
            // A DB diagnostic can contain the row values or credential material.
            Console.Error.WriteLine($"Database operation failed ({error.SqlState}, {error.TableName ?? "unknown table"}). Changes rolled back.");
            return 1;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.Error.WriteLine($"Maintenance operation failed ({error.GetType().Name}). Changes rolled back.");
            return 1;
        }
    }

    private static string[] Split(string value) => value == "-" ? [] : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToArray();

    private static async Task AddMemberAsync(AdminSql sql, PermissionCatalog catalog, string tenant, string user,
        string name, string roleName, string[] permissions, string[] resources)
    {
        if (string.IsNullOrWhiteSpace(user) || user.Length > 128 || string.IsNullOrWhiteSpace(name) || name.Length > 256
            || string.IsNullOrWhiteSpace(roleName) || roleName.Length > 64 || BuiltInRoles.IsBuiltIn(roleName.ToLowerInvariant())
            || permissions.Length == 0 || permissions.Any(permission => !catalog.IsKnown(permission)))
            throw new AdminCommandException("Provide a valid user, display name, custom role and recognized tenant permissions.");

        sql.Set("tenant", tenant);
        sql.Set("userId", user);
        sql.Set("name", name);
        sql.Set("roleName", roleName);
        sql.Set("permissions", permissions);
        await sql.RequireAsync("SELECT EXISTS(SELECT 1 FROM tenancy.tenants WHERE id = @tenant FOR UPDATE)", "The tenant does not exist.");
        var roleId = await sql.ScalarAsync<string>("SELECT id FROM tenancy.roles WHERE tenant_id = @tenant AND name = @roleName");
        if (roleId is null)
        {
            roleId = sql.NewId("rol");
            sql.Set("roleId", roleId);
            await sql.ExecuteAsync("INSERT INTO tenancy.roles (id, tenant_id, name, permissions, created_at) VALUES (@roleId, @tenant, @roleName, @permissions, now())");
        }
        else
        {
            sql.Set("roleId", roleId);
            await sql.RequireAsync("SELECT permissions @> @permissions AND permissions <@ @permissions FROM tenancy.roles WHERE id = @roleId",
                "The existing role uses different permissions. Choose another role or edit its permissions explicitly.");
        }

        var memberId = await sql.ScalarAsync<string>("SELECT id FROM tenancy.members WHERE tenant_id = @tenant AND user_id = @userId AND status = 'Active'");
        sql.Set("memberId", memberId ?? sql.NewId("mem"));
        if (memberId is null)
        {
            await sql.RequireAsync("SELECT NOT EXISTS(SELECT 1 FROM tenancy.members WHERE tenant_id = @tenant AND user_id = @userId)",
                "An inactive membership already exists. Resolve its status before assigning roles.");
            await sql.ExecuteAsync("INSERT INTO tenancy.members (id, tenant_id, user_id, name, status, created_at, invited_by) VALUES (@memberId, @tenant, @userId, @name, 'Active', now(), @actor)");
        }
        await sql.ExecuteAsync("INSERT INTO tenancy.member_roles (member_id, tenant_id, role_id) VALUES (@memberId, @tenant, @roleId) ON CONFLICT DO NOTHING");

        foreach (var resource in resources)
        {
            if (resource.Split(':', 3) is not [var type, var id, var resourceRole] || catalog.ResourceRolePermissions(type, resourceRole) is null)
                throw new AdminCommandException("Invalid resource grant.");
            var table = type switch
            {
                "project" => "projects.projects",
                "agent" => "agents.agents",
                "model_account" => "models.model_accounts",
                _ => throw new AdminCommandException("This maintenance command does not support that resource type."),
            };
            sql.Set("resourceType", type);
            sql.Set("resourceId", id);
            sql.Set("resourceRole", resourceRole);
            sql.Set("grantId", sql.NewId("grt"));
            await sql.RequireAsync($"SELECT EXISTS(SELECT 1 FROM {table} WHERE tenant_id = @tenant AND id = @resourceId)", "The resource does not belong to the tenant.");
            await sql.ExecuteAsync("""
                INSERT INTO tenancy.grants (id, tenant_id, subject_type, subject_id, resource_type, resource_id, role, granted_by, created_at)
                VALUES (@grantId, @tenant, 'user', @userId, @resourceType, @resourceId, @resourceRole, @actor, now()) ON CONFLICT DO NOTHING
                """);
        }

        await sql.ExecuteAsync("UPDATE tenancy.tenants SET authz_version = authz_version + 1 WHERE id = @tenant");
        await sql.AuditAsync(tenant, "members.add_direct", user, roleName);
        Console.WriteLine($"Member role {roleId} with {permissions.Length} permissions and {resources.Length} explicit grants.");
    }
}

internal sealed class AdminCommandException(string message) : Exception(message);

internal sealed class AdminSql(NpgsqlConnection connection, NpgsqlTransaction transaction, string actor, IPrefixedIdGenerator ids, CancellationToken ct)
{
    private readonly Dictionary<string, object> parameters = new(StringComparer.Ordinal) { ["actor"] = actor };
    public CancellationToken Cancellation => ct;
    public void Set(string name, object value) => parameters[name] = value;
    public string NewId(string prefix) => ids.Create(prefix);

    public NpgsqlCommand Command(string query)
    {
        var command = new NpgsqlCommand(query, connection, transaction);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }

    public async Task<int> ExecuteAsync(string query)
    {
        await using var command = Command(query);
        return await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<T?> ScalarAsync<T>(string query)
    {
        await using var command = Command(query);
        return await command.ExecuteScalarAsync(ct) is T value ? value : default;
    }

    public async Task RequireAsync(string query, string message)
    {
        if (!await ScalarAsync<bool>(query))
            throw new AdminCommandException(message);
    }

    public async Task AuditAsync(string tenant, string action, string resource, string path)
    {
        Set("auditId", NewId("aud"));
        Set("auditTenant", tenant);
        Set("auditAction", action);
        Set("auditResource", resource);
        Set("auditPath", path);
        await ExecuteAsync("""
            INSERT INTO tenancy.platform_audit_log (id, at, user_id, tenant_id, action, resource, method, path, trace_id)
            VALUES (@auditId, now(), @actor, @auditTenant, @auditAction, @auditResource, 'CLI', @auditPath, @auditId)
            """);
    }
}
