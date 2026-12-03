namespace AiHub.Modules.Tenancy.Contracts;

/// <summary>Integration event: a tenant was created. Published through the transactional outbox.</summary>
public sealed record TenantCreated(string TenantId, string Name, string OwnerUserId, DateTimeOffset OccurredAt);

public sealed record InvitationResendRequested(string TenantId, string InvitationId, DateTimeOffset RequestedAt);
