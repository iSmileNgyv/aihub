using AiHub.BuildingBlocks.Authorization;

namespace AiHub.Modules.Plugins.Runtime;

internal sealed class PluginActors(IAuthorizer authorizer)
{
    public async Task<bool> IsAdminAsync(string tenantId, string? userId, CancellationToken ct)
    {
        if (userId is null)
        {
            return false;
        }

        var access = await authorizer.ReportAsync(Subject.ForUser(tenantId, userId), null, ct);
        return access.PlatformAdmin || (access.IsMember && access.RoleIds.Any(role => role is BuiltInRoles.Owner or BuiltInRoles.Admin));
    }
}
