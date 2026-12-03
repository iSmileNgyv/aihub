using AiHub.Modules.Tasks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AiHub.Modules.Tasks.Persistence.Migrations;

[DbContext(typeof(TasksDbContext))]
[Migration("20261201120000_BackfillApprovalRequesterGrants")]
internal sealed class BackfillApprovalRequesterGrants : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        WITH inserted AS (
            INSERT INTO tenancy.grants
                (id, tenant_id, subject_type, subject_id, resource_type, resource_id, role, granted_by, created_at)
            SELECT 'grt_' || substring(task."Id" from 5), task."TenantId", 'user', task."UserId",
                'task', task."Id", 'approval_requester', task."UserId", now()
            FROM tasks.tasks task
            JOIN tenancy.members member ON member.tenant_id = task."TenantId" AND member.user_id = task."UserId"
            WHERE task."PendingApproval" IS NOT NULL AND member.status = 'Active'
            ON CONFLICT DO NOTHING
            RETURNING tenant_id
        )
        UPDATE tenancy.tenants SET authz_version = authz_version + 1
        WHERE id IN (SELECT tenant_id FROM inserted);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        WITH removed AS (
            DELETE FROM tenancy.grants
            WHERE resource_type = 'task' AND role = 'approval_requester'
                AND id = 'grt_' || substring(resource_id from 5)
            RETURNING tenant_id
        )
        UPDATE tenancy.tenants SET authz_version = authz_version + 1
        WHERE id IN (SELECT tenant_id FROM removed);
        """);
}
