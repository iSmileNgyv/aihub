using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Tenancy.Features.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Tenancy.Features.CreateTenant;

/// <summary>POST /tenants: creates a tenant; the creator becomes its owner.</summary>
internal sealed class CreateTenantEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapPost("/tenants", async (CreateTenantRequest request, CreateTenantHandler handler, CancellationToken ct) =>
            {
                TenantResponse tenant = await handler.ExecuteAsync(request, ct);
                return Results.Json(tenant, statusCode: StatusCodes.Status201Created);
            })
            .RequireAuthenticatedOnly()
            .WithValidation<CreateTenantRequest>()
            .WithName("postTenants")
            .WithTags(TenancyConstants.Tag)
            .WithSummary("Create a tenant; the creator becomes owner");
}
