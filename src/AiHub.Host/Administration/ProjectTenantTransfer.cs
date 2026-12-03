using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Runners.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;

namespace AiHub.Host.Administration;

/// <summary>Moves a quiescent project and its exclusive dependencies. IDs and physical worktree paths stay stable.</summary>
internal static class ProjectTenantTransfer
{
    public static async Task RunAsync(AdminSql sql, IServiceProvider services, string source, string destination, string name,
        string project, string? account, string? installation, string[] credentials, string[] resources, bool dryRun)
    {
        if (source == destination || !IsTenantId(destination) || string.IsNullOrWhiteSpace(name) || name.Length > 100)
            throw new AdminCommandException("Provide a distinct destination tenant ID (ten_ + ULID) and a valid tenant name.");
        var keyRing = services.GetRequiredService<IConfiguration>()["Models:KeyRingPath"];
        if (keyRing is null || !Directory.Exists(keyRing) || !Directory.EnumerateFiles(keyRing, "key-*.xml").Any())
            throw new AdminCommandException("The existing platform Data Protection key ring must be mounted for transfer.");

        var platformIds = (services.GetRequiredService<IConfiguration>().GetSection(PlatformStationScope.ConfigurationKey).Get<string[]>() ?? [])
            .Where(id => !string.IsNullOrWhiteSpace(id)).ToArray();
        sql.Set("platformRunnerIds", platformIds);
        sql.Set("platformScope", PlatformStationScope.OwnerId);
        sql.Set("source", source);
        sql.Set("destination", destination);
        sql.Set("project", project);
        sql.Set("taskWorktreePrefix", TaskWorktreeId.Prefix(project));
        sql.Set("name", name);
        sql.Set("account", account ?? "");
        sql.Set("installation", installation ?? "");
        sql.Set("credentials", credentials);
        sql.Set("resources", resources);
        sql.Set("ownerMemberId", sql.NewId("mem"));
        await sql.ExecuteAsync("SELECT id FROM tenancy.tenants WHERE id IN (@source, @destination) ORDER BY id FOR UPDATE");
        await sql.RequireAsync("""
            SELECT EXISTS(SELECT 1 FROM tenancy.members m JOIN tenancy.member_roles r ON r.member_id = m.id
                WHERE m.tenant_id = @source AND m.user_id = @actor AND m.status = 'Active' AND r.role_id = 'owner')
            """, "The operator must be an active owner of the source tenant.");
        await sql.RequireAsync("""
            SELECT EXISTS(SELECT 1 FROM projects.projects WHERE tenant_id = @source AND id = @project AND work IS NULL AND runtime_work IS NULL)
            """, "The project does not belong to the source tenant or has pending workspace operations.");

        await sql.ExecuteAsync("""
            INSERT INTO tenancy.tenants (id, name, plan, created_at) VALUES (@destination, @name, 'free', now()) ON CONFLICT DO NOTHING;
            INSERT INTO tenancy.members (id, tenant_id, user_id, email, name, status, created_at)
            SELECT @ownerMemberId, @destination, user_id, email, name, 'Active', now()
            FROM tenancy.members WHERE tenant_id = @source AND user_id = @actor
                AND NOT EXISTS(SELECT 1 FROM tenancy.members WHERE tenant_id = @destination AND user_id = @actor)
                AND EXISTS(SELECT 1 FROM tenancy.tenants WHERE id = @destination AND name = @name);
            INSERT INTO tenancy.member_roles (member_id, tenant_id, role_id)
            SELECT id, @destination, 'owner' FROM tenancy.members WHERE id = @ownerMemberId
            """);
        await sql.RequireAsync("""
            SELECT EXISTS(SELECT 1 FROM tenancy.tenants t JOIN tenancy.members m ON m.tenant_id = t.id
                JOIN tenancy.member_roles r ON r.member_id = m.id
                WHERE t.id = @destination AND t.name = @name AND m.user_id = @actor AND m.status = 'Active' AND r.role_id = 'owner')
            """, "The destination must match the requested tenant and have the same active owner.");

        await FindDependenciesAsync(sql);
        var protector = services.GetRequiredService<IDataProtectionProvider>();
        await MoveSecretsAsync(sql, protector, source, destination);
        await MoveResourcesAsync(sql, dryRun);
        await MoveWorkItemsAsync(sql);
        await MoveAsync(sql, ScopedRows, dryRun);
        if (await sql.ScalarAsync<bool>("SELECT to_regnamespace('notifications_integration') IS NOT NULL"))
            await MoveAsync(sql, NotificationRows, dryRun);
        await MoveAsync(sql, InfrastructureRows, dryRun);
        await MoveAsync(sql, [("projects.projects", "tenant_id", "id = @project")], dryRun);
        await sql.ExecuteAsync("UPDATE tenancy.tenants SET authz_version = authz_version + 1 WHERE id IN (@source, @destination)");
        await sql.AuditAsync(source, "tenants.transfer_project_out", project, destination);
        await sql.AuditAsync(destination, "tenants.transfer_project_in", project, source);
    }

    private static bool IsTenantId(string value) => value.Length == 30 && value.StartsWith("ten_", StringComparison.Ordinal)
        && value[4] is >= '0' and <= '7' && value[4..].All(c => "0123456789ABCDEFGHJKMNPQRSTVWXYZ".Contains(c, StringComparison.Ordinal));

    private static async Task FindDependenciesAsync(AdminSql sql)
    {
        // Worktree, port and detection rows are keyed by the stable project/runner/task IDs and require no update.
        await sql.ExecuteAsync("""
            CREATE TEMP TABLE move_vps ON COMMIT DROP AS
                SELECT v.id, v.enrollment_id, v.job_id, e.runner_id FROM runners.vps v
                JOIN runners.enrollment_tokens e ON e.id = v.enrollment_id AND e.tenant_id = v.tenant_id
                WHERE v.tenant_id = @source AND v.id = (SELECT vps_id FROM projects.projects WHERE id = @project);
            CREATE TEMP TABLE move_runners ON COMMIT DROP AS
                SELECT id FROM runners.runners WHERE tenant_id = @source AND revoked_at IS NULL
                    AND NOT (kind = 'station' AND id = ANY(@platformRunnerIds))
                    AND (id IN (SELECT runner_id FROM move_vps) OR id = (SELECT runner_id FROM projects.projects WHERE id = @project));
            CREATE TEMP TABLE move_accounts ON COMMIT DROP AS
                SELECT id, provider FROM models.model_accounts WHERE id = @account AND tenant_id = @source;
            CREATE TEMP TABLE move_installs ON COMMIT DROP AS
                SELECT id FROM plugins.installs WHERE id = @installation AND tenant_id = @source;
            CREATE TEMP TABLE move_credentials ON COMMIT DROP AS
                SELECT id FROM projects.repository_credentials WHERE tenant_id = @source
                    AND (id = ANY(@credentials) OR id = (SELECT connection_id FROM projects.projects WHERE id = @project));
            CREATE TEMP TABLE move_agents ON COMMIT DROP AS
                SELECT a.id FROM agents.agents a WHERE a.tenant_id = @source AND (
                    EXISTS(SELECT 1 FROM agents.agent_versions v WHERE v.agent_id = a.id
                        AND v.definition #>> '{engine,account_id}' IN (SELECT id FROM move_accounts))
                    -- DefaultAgentProvisioner writes this description in version 1 and selects accounts by provider.
                    OR EXISTS(SELECT 1 FROM agents.agent_versions initial
                        JOIN agents.agent_versions current ON current.agent_id = a.id AND current.version = a.current_version
                        JOIN move_accounts account ON account.provider = current.definition #>> '{engine,provider}'
                        WHERE initial.agent_id = a.id AND initial.version = 1
                            AND initial.definition->>'description' = 'Created automatically from your account. Edit it only if you want custom instructions or a different model.'
                            AND initial.definition #>> '{engine,provider}' = account.provider
                            AND initial.definition #>> '{engine,account_id}' IS NULL
                            AND current.definition #>> '{engine,account_id}' IS NULL));
            CREATE TEMP TABLE move_tasks ON COMMIT DROP AS
                SELECT "Id" AS id FROM tasks.tasks WHERE "TenantId" = @source
                    AND ("ProjectId" = @project OR ("ProjectId" IS NULL AND "AgentId" IN (SELECT id FROM move_agents)));
            CREATE TEMP TABLE move_work_items ON COMMIT DROP AS
                SELECT id FROM work_items.work_items WHERE tenant_id = @source AND (project_id = @project OR task_id IN (SELECT id FROM move_tasks));
            CREATE TEMP TABLE move_resources ON COMMIT DROP AS
                SELECT "Id" AS id FROM resources.resources WHERE "TenantId" = @source AND ("ProjectId" = @project OR "Id" = ANY(@resources));
            CREATE TEMP TABLE move_grants ON COMMIT DROP AS
                SELECT id FROM tenancy.grants WHERE tenant_id = @source AND (
                    (resource_type = 'project' AND resource_id = @project)
                    OR (resource_type = 'agent' AND resource_id IN (SELECT id FROM move_agents))
                    OR (resource_type = 'model_account' AND resource_id IN (SELECT id FROM move_accounts))
                    OR (resource_type = 'task' AND resource_id IN (SELECT id FROM move_tasks))
                    OR (resource_type = 'runner' AND resource_id IN (SELECT id FROM move_runners))
                    OR (resource_type = 'vps' AND resource_id IN (SELECT id FROM move_vps))
                    OR (resource_type = 'resource' AND resource_id IN (SELECT id FROM move_resources)));
            """);

        await sql.RequireAsync("""
            SELECT (@account = '' OR EXISTS(SELECT 1 FROM move_accounts)) AND (@installation = '' OR EXISTS(SELECT 1 FROM move_installs))
                AND @credentials <@ ARRAY(SELECT id FROM move_credentials) AND @resources <@ ARRAY(SELECT id FROM move_resources)
                AND NOT EXISTS(SELECT 1 FROM projects.projects p WHERE p.id = @project AND p.vps_id IS NOT NULL
                    AND NOT EXISTS(SELECT 1 FROM move_vps v JOIN move_runners r ON r.id = v.runner_id WHERE v.id = p.vps_id))
                AND EXISTS(SELECT 1 FROM projects.projects p JOIN runners.runners r ON r.id = p.runner_id
                    WHERE p.id = @project AND r.revoked_at IS NULL AND
                        (r.tenant_id IN (@source, @destination) OR
                         (r.tenant_id = @platformScope AND r.kind = 'station' AND r.id = ANY(@platformRunnerIds))))
            """, "An explicitly selected dependency, the source station, or the managed VPS guest enrollment is missing.");
        await sql.RequireAsync("""
            SELECT NOT EXISTS(SELECT 1 FROM projects.projects WHERE id <> @project AND
                (vps_id IN (SELECT id FROM move_vps) OR runner_id IN (SELECT id FROM move_runners) OR connection_id IN (SELECT id FROM move_credentials)))
                AND NOT EXISTS(SELECT 1 FROM runners.vps WHERE host_id IN (SELECT id FROM move_runners))
                AND NOT EXISTS(SELECT 1 FROM runners.vps v JOIN runners.enrollment_tokens e ON e.id = v.enrollment_id
                    WHERE e.runner_id IN (SELECT id FROM move_runners) AND v.id NOT IN (SELECT id FROM move_vps))
                AND NOT EXISTS(SELECT 1 FROM plugins.project_enables WHERE (install_id IN (SELECT id FROM move_installs) AND project_id <> @project)
                    OR (tenant_id = @source AND project_id = @project AND install_id NOT IN (SELECT id FROM move_installs)))
                AND NOT EXISTS(SELECT 1 FROM plugins.settings WHERE (install_id IN (SELECT id FROM move_installs) AND project_id NOT IN ('', @project))
                    OR (tenant_id = @source AND project_id = @project AND install_id NOT IN (SELECT id FROM move_installs)))
                AND NOT EXISTS(SELECT 1 FROM tasks.tasks WHERE "TenantId" = @source AND "Id" NOT IN (SELECT id FROM move_tasks)
                    AND ("AgentId" IN (SELECT id FROM move_agents) OR "Definition" #>> '{engine,account_id}' IN (SELECT id FROM move_accounts)))
                AND NOT EXISTS(SELECT 1 FROM resources.resources WHERE "TenantId" = @source AND "Id" = ANY(@resources)
                    AND "ProjectId" IS NOT NULL AND "ProjectId" <> @project)
                AND NOT EXISTS(SELECT 1 FROM resources.usage WHERE "TenantId" = @source AND "ResourceId" IN (SELECT id FROM move_resources)
                    AND "TaskId" NOT IN (SELECT id FROM move_tasks))
                AND NOT EXISTS(SELECT 1 FROM work_items.work_items WHERE tenant_id = @source AND id NOT IN (SELECT id FROM move_work_items)
                    AND (resource_ids && ARRAY(SELECT id FROM move_resources)
                        OR (assignee_type = 'agent' AND assignee_id IN (SELECT id FROM move_agents))))
            """, "A dependency is shared with another project or an unselected plugin is attached. Separate those dependencies before transfer.");
        await sql.RequireAsync("""
            SELECT NOT EXISTS(SELECT 1 FROM resources.resources r WHERE r."TenantId" = @source AND r."Id" NOT IN (SELECT id FROM move_resources)
                AND (EXISTS(SELECT 1 FROM resources.usage u WHERE u."TenantId" = @source AND u."ResourceId" = r."Id"
                        AND u."TaskId" IN (SELECT id FROM move_tasks))
                    OR EXISTS(SELECT 1 FROM work_items.work_items w WHERE w.id IN (SELECT id FROM move_work_items) AND r."Id" = ANY(w.resource_ids))
                    OR EXISTS(SELECT 1 FROM tasks.tasks t CROSS JOIN LATERAL jsonb_array_elements(
                            CASE jsonb_typeof(t."Definition"->'resources') WHEN 'array' THEN t."Definition"->'resources' ELSE '[]'::jsonb END) selection
                        WHERE t."Id" IN (SELECT id FROM move_tasks) AND selection->>'id' = r."Id")))
            """,
            "A moved task or work item references a tenant-wide resource. Select that resource explicitly to transfer it.");
        await sql.RequireAsync("""
            SELECT NOT EXISTS(SELECT 1 FROM tasks.tasks WHERE "Id" IN (SELECT id FROM move_tasks)
                AND "Status" IN ('Queued', 'Running', 'WaitingApproval', 'WaitingPlanApproval', 'WaitingInput'))
                AND NOT EXISTS(SELECT 1 FROM deploy.deployments WHERE tenant_id = @source AND project_id = @project AND finished_at IS NULL)
                AND NOT EXISTS(SELECT 1 FROM runners.jobs WHERE tenant_id = @source AND finished_at IS NULL
                    AND (task_id = @project OR task_id IN (SELECT id FROM move_tasks) OR runner_id IN (SELECT id FROM move_runners)))
                AND NOT EXISTS(SELECT 1 FROM move_vps WHERE job_id IS NOT NULL)
            """, "Finish pending task, deployment and runner operations before transferring the project.");
        await sql.RequireAsync("""
            SELECT NOT EXISTS(SELECT 1 FROM tenancy.grants g WHERE g.id IN (SELECT id FROM move_grants) AND CASE
                WHEN g.subject_type = 'user' THEN NOT EXISTS(SELECT 1 FROM tenancy.members m
                    WHERE m.tenant_id = @destination AND m.user_id = g.subject_id AND m.status = 'Active')
                WHEN g.subject_type = 'role' THEN g.subject_id NOT IN ('owner', 'admin', 'member', 'viewer')
                    AND NOT EXISTS(SELECT 1 FROM tenancy.roles r WHERE r.tenant_id = @destination AND r.id = g.subject_id)
                ELSE true END)
                AND NOT EXISTS(SELECT 1 FROM plugins.grants g WHERE g.tenant_id = @source AND g.install_id IN (SELECT id FROM move_installs)
                    AND NOT EXISTS(SELECT 1 FROM tenancy.members m WHERE m.tenant_id = @destination AND m.user_id = g.user_id AND m.status = 'Active'))
            """, "A transferred grant names a subject without an equivalent destination membership. Review the grant before moving it.");
    }

    private static async Task MoveSecretsAsync(AdminSql sql, IDataProtectionProvider protector, string source, string destination)
    {
        await RewrapAsync(sql, protector, source, destination, "models.model_accounts", "protected_credential", "id IN (SELECT id FROM move_accounts)",
            "AiHub.Models.ModelAccountCredential.v1", ["id"], ["id"]);
        await RewrapAsync(sql, protector, source, destination, "projects.repository_credentials", "protected_secret", "id IN (SELECT id FROM move_credentials)",
            "AiHub.Projects.RepositoryCredential.v1", ["COALESCE(user_id, '')", "id", "kind", "target"], ["id"]);
        await RewrapAsync(sql, protector, source, destination, "projects.env_vars", "protected_value", "project_id = @project",
            "AiHub.Projects.EnvSecret.v1", ["project_id", "id"], ["id"]);
        await RewrapAsync(sql, protector, source, destination, "plugins.installs", "protected_signing_secret", "id IN (SELECT id FROM move_installs)",
            "AiHub.Plugins.SigningSecret.v1", ["id"], ["id"]);
        await RewrapAsync(sql, protector, source, destination, "plugins.settings", "protected_secrets", "install_id IN (SELECT id FROM move_installs)",
            "AiHub.Plugins.Settings.v1", ["install_id", "project_id"], ["install_id", "project_id"]);
    }

    private static async Task RewrapAsync(AdminSql sql, IDataProtectionProvider root, string source, string destination, string table,
        string column, string selection, string purpose, string[] purposes, string[] keyColumns)
    {
        var rewritten = new List<(string[] Keys, string Ciphertext)>();
        await using (var command = sql.Command($"SELECT {column}, {string.Join(", ", purposes.Concat(keyColumns))} FROM {table} WHERE tenant_id = @source AND {column} IS NOT NULL AND {column} <> '' AND ({selection}) FOR UPDATE"))
        await using (var rows = await command.ExecuteReaderAsync(sql.Cancellation))
        {
            while (await rows.ReadAsync(sql.Cancellation))
            {
                var fields = Enumerable.Range(1, purposes.Length).Select(rows.GetString).ToArray();
                var keys = Enumerable.Range(purposes.Length + 1, keyColumns.Length).Select(rows.GetString).ToArray();
                var original = root.CreateProtector(purpose, [source, .. fields]);
                var replacement = root.CreateProtector(purpose, [destination, .. fields]);
                rewritten.Add((keys, replacement.Protect(original.Unprotect(rows.GetString(0)))));
            }
        }

        var where = string.Join(" AND ", keyColumns.Select((key, index) => $"{key} = @key{index}"));
        foreach (var (keys, ciphertext) in rewritten)
        {
            for (var index = 0; index < keys.Length; index++)
                sql.Set($"key{index}", keys[index]);
            sql.Set("ciphertext", ciphertext);
            await sql.ExecuteAsync($"UPDATE {table} SET {column} = @ciphertext WHERE tenant_id = @source AND {where}");
        }
    }

    private static async Task MoveResourcesAsync(AdminSql sql, bool dryRun)
    {
        // The composite foreign keys are immediate. Install equivalent destination parents before moving children.
        await sql.ExecuteAsync("""
            INSERT INTO resources.resources ("TenantId", "Id", "ProjectId", "Name", "Type", "Folder", "Tags", "Latest")
            SELECT @destination, "Id", "ProjectId", "Name", "Type", "Folder", "Tags", "Latest"
                FROM resources.resources WHERE "TenantId" = @source AND "Id" IN (SELECT id FROM move_resources);
            INSERT INTO resources.versions ("TenantId", "ResourceId", "Version", "CreatedAt", "Status", "Summary", "EstimatedTokens", "Error")
            SELECT @destination, "ResourceId", "Version", "CreatedAt", "Status", "Summary", "EstimatedTokens", "Error"
                FROM resources.versions WHERE "TenantId" = @source AND "ResourceId" IN (SELECT id FROM move_resources)
            """);
        await MoveAsync(sql,
        [
            ("resources.blobs", "\"TenantId\"", "\"ResourceId\" IN (SELECT id FROM move_resources)"),
            ("resources.parts", "\"TenantId\"", "\"ResourceId\" IN (SELECT id FROM move_resources)"),
            ("resources.usage", "\"TenantId\"", "\"TaskId\" IN (SELECT id FROM move_tasks)"),
            ("resources.outcomes", "\"TenantId\"", "\"ProjectId\" = @project OR \"TaskId\" IN (SELECT id FROM move_tasks)"),
        ], dryRun);
        await ExecuteMoveAsync(sql, "resources.versions",
            """DELETE FROM resources.versions WHERE "TenantId" = @source AND "ResourceId" IN (SELECT id FROM move_resources)""", dryRun);
        await ExecuteMoveAsync(sql, "resources.resources",
            """DELETE FROM resources.resources WHERE "TenantId" = @source AND "Id" IN (SELECT id FROM move_resources)""", dryRun);
    }

    private static async Task MoveWorkItemsAsync(AdminSql sql)
    {
        await sql.RequireAsync("""
            SELECT NOT EXISTS(SELECT 1 FROM work_items.work_items WHERE id IN (SELECT id FROM move_work_items) AND
                (schedule_next_run_at IS NOT NULL OR space_id IS NOT NULL
                    OR (parent_id IS NOT NULL AND parent_id NOT IN (SELECT id FROM move_work_items))
                    OR (sprint_id IS NOT NULL AND sprint_id NOT IN (SELECT id FROM work_items.sprints WHERE tenant_id = @source AND project_id = @project))
                    OR status_id NOT IN (SELECT id FROM work_items.statuses WHERE tenant_id = @source AND (key IS NOT NULL OR project_id = @project))))
                AND NOT EXISTS(SELECT 1 FROM work_items.work_items WHERE tenant_id = @source
                    AND parent_id IN (SELECT id FROM move_work_items) AND id NOT IN (SELECT id FROM move_work_items))
            """, "Resolve shared work-item parents, statuses, spaces, sprints or scheduled runs before transfer.");
        if (!await sql.ScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM move_work_items)"))
            return;

        // Preserve sequence numbers and map shared system statuses to tenant-local copies.
        await using (var command = sql.Command("SELECT key, name, category, color, position FROM work_items.statuses WHERE tenant_id = @source AND key IS NOT NULL"))
        {
            var statuses = new List<(string Key, string Name, string Category, string? Color, int Position)>();
            await using (var rows = await command.ExecuteReaderAsync(sql.Cancellation))
            {
                while (await rows.ReadAsync(sql.Cancellation))
                    statuses.Add((rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.IsDBNull(3) ? null : rows.GetString(3), rows.GetInt32(4)));
            }
            foreach (var status in statuses)
            {
                sql.Set("statusId", sql.NewId("wis"));
                sql.Set("statusKey", status.Key);
                sql.Set("statusName", status.Name);
                sql.Set("statusCategory", status.Category);
                sql.Set("statusColor", status.Color ?? "");
                sql.Set("statusPosition", status.Position);
                await sql.ExecuteAsync("""
                    INSERT INTO work_items.statuses (id, tenant_id, key, name, category, color, position)
                    VALUES (@statusId, @destination, @statusKey, @statusName, @statusCategory, NULLIF(@statusColor, ''), @statusPosition)
                    ON CONFLICT DO NOTHING
                    """);
            }
        }
        await sql.ExecuteAsync("""
            UPDATE work_items.work_items w SET status_id = target.id FROM work_items.statuses old, work_items.statuses target
                WHERE w.id IN (SELECT id FROM move_work_items) AND w.status_id = old.id AND old.key = target.key AND target.tenant_id = @destination;
            INSERT INTO work_items.counters (tenant_id, value)
                SELECT @destination, max(number) FROM work_items.work_items WHERE id IN (SELECT id FROM move_work_items)
                ON CONFLICT (tenant_id) DO UPDATE SET value = greatest(work_items.counters.value, EXCLUDED.value)
            """);
    }

    private static async Task MoveAsync(AdminSql sql, (string Table, string TenantColumn, string Filter)[] rules, bool dryRun)
    {
        foreach (var (table, tenantColumn, filter) in rules)
            await ExecuteMoveAsync(sql, table,
                $"UPDATE {table} SET {tenantColumn} = @destination WHERE {tenantColumn} = @source AND ({filter})", dryRun);
    }

    private static async Task ExecuteMoveAsync(AdminSql sql, string table, string statement, bool dryRun)
    {
        if (!dryRun)
        {
            var count = await sql.ExecuteAsync(statement);
            if (count > 0)
                Console.WriteLine($"{table}: {count}");
            return;
        }

        // Report only keys, including composite keys. RETURNING uses the rows actually moved by this transaction.
        sql.Set("moveTable", table);
        var keys = await sql.ScalarAsync<string>("""
            SELECT string_agg(quote_ident(a.attname), ', ' ORDER BY k.ordinality)
            FROM pg_index i
            CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY AS k(attnum, ordinality)
            JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
            WHERE i.indrelid = to_regclass(@moveTable) AND i.indisprimary AND k.ordinality <= i.indnkeyatts
            """) ?? throw new AdminCommandException($"No primary key found for {table}.");
        await using var command = sql.Command($"""
            WITH moved AS ({statement} RETURNING jsonb_build_array({keys})::text AS row_key)
            SELECT row_key FROM moved ORDER BY row_key
            """);
        await using var rows = await command.ExecuteReaderAsync(sql.Cancellation);
        while (await rows.ReadAsync(sql.Cancellation))
            Console.WriteLine($"{table}: {rows.GetString(0)}");
    }

    private static readonly (string Table, string TenantColumn, string Filter)[] ScopedRows =
    [
        ("projects.task_previews", "tenant_id", "project_id = @project"),
        ("projects.env_vars", "tenant_id", "project_id = @project"),
        ("projects.env_audit", "tenant_id", "project_id = @project"),
        ("projects.container_audit", "tenant_id", "project_id = @project"),
        ("projects.repository_credentials", "tenant_id", "id IN (SELECT id FROM move_credentials)"),
        ("repos.pull_requests", "tenant_id", "project_id = @project"),
        ("repos.task_branches", "tenant_id", "project_id = @project"),
        ("deploy.environments", "tenant_id", "project_id = @project"),
        ("deploy.deployments", "tenant_id", "project_id = @project"),
        ("ui_tests.runs", "tenant_id", "project_id = @project"),
        ("tasks.tasks", "\"TenantId\"", "\"Id\" IN (SELECT id FROM move_tasks)"),
        ("approvals.approvals", "\"TenantId\"", "\"TaskId\" IN (SELECT id FROM move_tasks)"),
        ("work_items.work_items", "tenant_id", "id IN (SELECT id FROM move_work_items)"),
        ("work_items.comments", "tenant_id", "work_item_id IN (SELECT id FROM move_work_items)"),
        ("work_items.activity", "tenant_id", "work_item_id IN (SELECT id FROM move_work_items)"),
        ("work_items.statuses", "tenant_id", "project_id = @project"),
        ("work_items.sprints", "tenant_id", "project_id = @project"),
        ("work_items.prompt_templates", "tenant_id", "project_id = @project"),
        ("work_items.suggestions", "tenant_id", "project_id = @project OR task_id IN (SELECT id FROM move_tasks) OR work_item_id IN (SELECT id FROM move_work_items)"),
        ("agents.agents", "tenant_id", "id IN (SELECT id FROM move_agents)"),
        ("agents.permission_policies", "tenant_id", "project_id = @project"),
        ("models.model_accounts", "tenant_id", "id IN (SELECT id FROM move_accounts)"),
        ("models.pool_rules", "tenant_id", "project_id = @project"),
        ("models.pool_usage", "tenant_id", "project_id = @project OR task_id IN (SELECT id FROM move_tasks) OR account_id IN (SELECT id FROM move_accounts)"),
        ("plugins.project_enables", "tenant_id", "install_id IN (SELECT id FROM move_installs)"),
        ("plugins.settings", "tenant_id", "install_id IN (SELECT id FROM move_installs)"),
        ("plugins.audit", "tenant_id", "project_id = @project OR install_id IN (SELECT id FROM move_installs)"),
        ("plugins.grants", "tenant_id", "install_id IN (SELECT id FROM move_installs)"),
        ("plugins.installs", "tenant_id", "id IN (SELECT id FROM move_installs)"),
        ("tenancy.grants", "tenant_id", "id IN (SELECT id FROM move_grants)"),
        ("tenancy.platform_audit_log", "tenant_id", """
            resource = 'project:' || @project OR resource IN (
                SELECT 'agent:' || id FROM move_agents UNION ALL
                SELECT 'model_account:' || id FROM move_accounts UNION ALL
                SELECT 'task:' || id FROM move_tasks UNION ALL
                SELECT 'resource:' || id FROM move_resources UNION ALL
                SELECT 'runner:' || id FROM move_runners UNION ALL
                SELECT 'vps:' || id FROM move_vps)
            """),
    ];

    private static readonly (string Table, string TenantColumn, string Filter)[] NotificationRows =
    [
        ("notifications_integration.outbox", "tenant_id", "project_id = @project OR resource_id IN (SELECT id FROM move_tasks UNION SELECT id FROM move_work_items)"),
        ("notifications_integration.task_attachment", "tenant_id", "task_id IN (SELECT id FROM move_tasks)"),
    ];

    private static readonly (string Table, string TenantColumn, string Filter)[] InfrastructureRows =
    [
        ("runners.jobs", "tenant_id", """
            task_id = @project OR task_id IN (SELECT id FROM move_tasks) OR runner_id IN (SELECT runner_id FROM move_vps)
            OR input_json->>'worktree_id' IN (@project, @project || '-artifacts')
            OR starts_with(input_json->>'worktree_id', @taskWorktreePrefix)
            """),
        ("runners.runners", "tenant_id", "id IN (SELECT id FROM move_runners)"),
        ("runners.enrollment_tokens", "tenant_id", "id IN (SELECT enrollment_id FROM move_vps) OR runner_id IN (SELECT id FROM move_runners)"),
        ("runners.vps", "tenant_id", "id IN (SELECT id FROM move_vps)"),
    ];
}
