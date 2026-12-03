using AiHub.Modules.Approvals.Contracts;
using AiHub.Modules.Approvals.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Approvals.Features;

// Wolverine discovers nested public handlers while the enclosing module type keeps them assembly-internal.
internal static class ApprovalMessageHandlers
{
    public sealed class ApprovalRequests
    {
        public static Task Handle(RequestTaskApproval request, ApprovalsDbContext db, CancellationToken ct) =>
            UpsertAsync(db, request.TenantId, request.Approval, ApprovalStates.Pending, ct);

        public static Task Handle(ExpireTaskApproval request, ApprovalsDbContext db, CancellationToken ct) =>
            UpsertAsync(db, request.TenantId, request.Approval, ApprovalStates.Expired, ct);

        private static Task<int> UpsertAsync(ApprovalsDbContext db, string tenantId, ApprovalSnapshot approval,
            string status, CancellationToken ct) => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO approvals.approvals AS row
            ("Id", "TenantId", "TaskId", "Tool", "Risk", "Input", "Status", "CreatedAt")
            VALUES ({approval.Id}, {tenantId}, {approval.TaskId}, {approval.Tool}, {approval.Risk},
                CAST({approval.Input.GetRawText()} AS jsonb), {status}, {approval.CreatedAt})
            ON CONFLICT ("Id") DO UPDATE SET "Status" = EXCLUDED."Status"
            WHERE EXCLUDED."Status" = {ApprovalStates.Expired}
                AND row."Status" = {ApprovalStates.Pending}
                AND row."TenantId" = EXCLUDED."TenantId"
                AND row."TaskId" = EXCLUDED."TaskId"
            """, ct);

    }
}
