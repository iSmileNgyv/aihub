using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Features;
using AiHub.Modules.Projects.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Projects.Containers;

/// <summary>
/// Docker management of a project: its containers (status, health, uptime, CPU/RAM, ports), start/stop/restart (also of the whole compose,
/// through the runtime actions), live logs, a one-shot command in a container, and links to the published ports. Reads and port links need
/// <c>projects.containers.read</c>, changes <c>projects.containers.manage</c>; a command needs <c>projects.containers.exec</c>, which asks
/// for a step-up (TOTP) by default. Every change is audited.
/// </summary>
internal sealed class ContainerEndpoints : IEndpoint
{
    private const string Containers = ProjectRoutes.Item + "/containers";

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(Containers, async ([FromRoute(Name = ProjectRoutes.Id)] string id, ProjectContainers handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.ListAsync(id, ct)))
            .RequirePermission(ProjectPermissions.ContainersRead, ProjectRoutes.ResourceAsync)
            .WithName("getProjectsContainers").WithTags(ProjectsModule.Tag);

        routes.MapPost(Containers + "/{container_id}/actions", async ([FromRoute(Name = ProjectRoutes.Id)] string id, [FromRoute(Name = "container_id")] string containerId,
                JsonElement body, ProjectContainers handler, CancellationToken ct) =>
            {
                var action = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("action", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                return TypedResults.Ok(await handler.ActionAsync(id, containerId, action ?? "", ct));
            })
            .RequirePermission(ProjectPermissions.ContainersManage, ProjectRoutes.ResourceAsync)
            .WithName("postProjectsContainersActions").WithTags(ProjectsModule.Tag);

        routes.MapPost(Containers + "/{container_id}/exec", async ([FromRoute(Name = ProjectRoutes.Id)] string id, [FromRoute(Name = "container_id")] string containerId,
                JsonElement body, ProjectContainers handler, CancellationToken ct) =>
            {
                var command = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("command", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                return TypedResults.Ok(await handler.ExecAsync(id, containerId, command, ct));
            })
            .RequirePermission(ProjectPermissions.ContainersExec, ProjectRoutes.ResourceAsync)
            .WithName("postProjectsContainersExec").WithTags(ProjectsModule.Tag);

        routes.MapGet(Containers + "/logs", (HttpContext http, [FromRoute(Name = ProjectRoutes.Id)] string id, RuntimeLogsHandler handler, CancellationToken ct, int? tail, string? service) =>
                handler.StreamAsync(http, id, tail ?? 200, service, ct))
            .RequirePermission(ProjectPermissions.ContainersRead, ProjectRoutes.ResourceAsync)
            .WithName("getProjectsContainersLogs").WithTags(ProjectsModule.Tag);

        routes.MapPost(Containers + "/ports/{port:int}/access", async ([FromRoute(Name = ProjectRoutes.Id)] string id, [FromRoute(Name = "port")] int port, ProjectPorts handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.AccessAsync(id, port, ct)))
            .RequirePermission(ProjectPermissions.ContainersRead, ProjectRoutes.ResourceAsync)
            .WithName("postProjectsContainersPortAccess").WithTags(ProjectsModule.Tag);
    }
}
