using System.Data.Common;
using AiHub.BuildingBlocks.Authorization;

namespace AiHub.Modules.Tenancy.Contracts;

/// <summary>Creates a resource and grants its creator ownership in the same database transaction.</summary>
public interface IResourceOwnership
{
    Task CreateAsync(ResourceRef resource, string ownerRole,
        Func<DbTransaction, CancellationToken, Task> persistResource, CancellationToken cancellationToken);
}

/// <summary>Who holds a role on a resource, for modules that must tell a person about it (inbox suggestions) and have no owner column of their own.</summary>
public interface IResourceOwners
{
    /// <summary>User ids granted <paramref name="role"/> directly on the resource, oldest grant first.</summary>
    Task<IReadOnlyList<string>> UserIdsAsync(string tenantId, ResourceRef resource, string role, CancellationToken cancellationToken);
}

/// <summary>Grants a resource role to its owner from a trusted background operation.</summary>
public interface IResourceOwnerGrants
{
    Task EnsureAsync(Subject owner, ResourceRef resource, string role, CancellationToken cancellationToken);
}
