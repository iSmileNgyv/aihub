using AiHub.Modules.Tenancy.Contracts;
using Microsoft.Extensions.Logging;

namespace AiHub.Modules.Tenancy;

// Wolverine discovers nested public handlers while the enclosing module type keeps them assembly-internal.
internal static partial class TenancyMessageHandlers
{
    public sealed partial class InvitationResendConsumer(ILogger<TenancyModule> logger)
    {
        public void Handle(InvitationResendRequested message) => LogRequested(message.InvitationId, message.TenantId);

        [LoggerMessage(Level = LogLevel.Information, Message = "Resend requested for invitation {InvitationId} in {TenantId}")]
        private partial void LogRequested(string invitationId, string tenantId);
    }
}
