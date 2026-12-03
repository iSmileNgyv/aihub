using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;

namespace AiHub.Modules.Approvals.Contracts;

public static class ApprovalPermissions
{
    public const string Module = "approvals";
    public const string Resource = "task";
    public const string RequesterRole = "approval_requester";
    public static readonly PermissionKey Read = new("approvals.read");
    public static readonly PermissionKey Decide = new("approvals.decide");

    public static ModuleAuthorizationManifest Manifest { get; } = new(Module,
        [
            new(Read, "Read task approvals", RoleSet.Everyone),
            new(Decide, "Decide task approvals", RoleSet.Administrators),
        ],
        [
            new(Resource, "approver", [Read, Decide]),
            new(Resource, RequesterRole, [Read, Decide]),
        ]);
}

public static class ApprovalStates
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Expired = "expired";
}

public static class ApprovalRisks
{
    public const string Write = "write";
    public const string Money = "money";
    public const string Destroy = "destroy";
}

public sealed record ApprovalSnapshot(string Id, string TaskId, string Tool, string Risk, JsonElement Input,
    string Status, bool RequiresOtp, string? DecidedBy, DateTimeOffset CreatedAt)
{
    /// <summary>The rule "always allow" would add, carried inside the input as <c>suggested_rule</c>.</summary>
    public JsonElement? SuggestedRule =>
        Input.ValueKind == JsonValueKind.Object && Input.TryGetProperty("suggested_rule", out var rule) && rule.ValueKind == JsonValueKind.Object
            ? rule
            : null;
}

public sealed record RequestTaskApproval(string TenantId, ApprovalSnapshot Approval);
public sealed record ExpireTaskApproval(string TenantId, ApprovalSnapshot Approval);
public sealed record TaskApprovalDecided(string TenantId, string Id, ApprovalSnapshot Approval, string? Comment,
    bool AlwaysAllow = false, string? RulePattern = null);
