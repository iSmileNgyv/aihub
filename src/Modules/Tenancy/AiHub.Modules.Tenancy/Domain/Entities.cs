namespace AiHub.Modules.Tenancy.Domain;

/// <summary>A company or personal workspace.</summary>
internal sealed class Tenant
{
    public required string Id { get; init; }
    public required string Name { get; set; }
    public required string Plan { get; set; }
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Bumped (in the same transaction) on every role, grant or membership change; keys the permission cache.</summary>
    public long AuthzVersion { get; set; } = 1;
}

internal enum MemberStatus
{
    Invited,
    Active,
    Revoked,
}

/// <summary>A user's membership in a tenant. Invited members have no <see cref="UserId"/> until they sign in.</summary>
internal sealed class Member
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public string? UserId { get; set; }
    public string? Email { get; set; }
    public string? Name { get; set; }
    public string? InvitationId { get; init; }
    public string? InvitedBy { get; init; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public required MemberStatus Status { get; set; }
    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>Assignment of a tenant role (built-in id or custom role id) to a member. Roles are additive.</summary>
internal sealed class MemberRole
{
    public required string MemberId { get; init; }
    public required string TenantId { get; init; }
    public required string RoleId { get; init; }
}

/// <summary>A tenant-defined role: a named set of catalog permissions.</summary>
internal sealed class CustomRole
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string Name { get; set; }
    public string? Description { get; set; }
    public required string[] Permissions { get; set; }
    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>Subject (user, tenant role or API key) -> resource -> resource role. The only access table in the system.</summary>
internal sealed class Grant
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string SubjectType { get; init; }
    public required string SubjectId { get; init; }
    public required string ResourceType { get; init; }
    public required string ResourceId { get; init; }
    public required string Role { get; init; }
    public required string GrantedBy { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
}
