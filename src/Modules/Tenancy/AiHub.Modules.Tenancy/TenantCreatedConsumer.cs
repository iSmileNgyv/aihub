using AiHub.Modules.Tenancy.Contracts;
using Microsoft.Extensions.Logging;

namespace AiHub.Modules.Tenancy;

/// <summary>Placeholder consumer proving the outbox round trip; real subscribers (billing, quotas) come later.</summary>
// Wolverine discovers nested public handlers while the enclosing module type keeps them assembly-internal.
internal static partial class TenancyMessageHandlers
{
    public sealed partial class TenantCreatedConsumer(ILogger<TenancyModule> logger)
    {
        public void Handle(TenantCreated message) => LogCreated(message.TenantId, message.OwnerUserId);

        [LoggerMessage(Level = LogLevel.Information, Message = "Tenant {TenantId} created by {OwnerUserId}")]
        private partial void LogCreated(string tenantId, string ownerUserId);
    }
}
