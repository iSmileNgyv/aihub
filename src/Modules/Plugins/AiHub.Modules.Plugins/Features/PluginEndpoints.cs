using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Plugins.Runtime;
using AiHub.Modules.Projects.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Plugins.Features;

internal sealed record InstallBody(string? ManifestUrl);

internal sealed record EnabledBody(bool Enabled);

internal sealed record SettingsBody(Dictionary<string, JsonElement>? Values);

internal sealed record InvokeBody(string? TaskId, JsonElement? Input);

internal static class PluginRoutes
{
    public const string Install = "install_id";
    public const string Project = "project_id";
    public const string Collection = "/plugins";
    public const string Item = "/plugins/{" + Install + "}";
    public const string ProjectCollection = "/projects/{" + Project + "}/plugins";
    public const string ProjectItem = ProjectCollection + "/{" + Install + "}";
    public const string Actions = "/projects/{" + Project + "}/plugin-actions";

    public static ValueTask<ResourceRef?> ProjectResourceAsync(EndpointFilterInvocationContext context) =>
        ValueTask.FromResult<ResourceRef?>(new ResourceRef(ProjectPermissions.Resource, (string)context.HttpContext.GetRouteValue(Project)!));
}

internal sealed class PluginEndpoints : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(PluginRoutes.Collection, async (PluginAdmin admin, CancellationToken ct) => TypedResults.Ok(new { items = await admin.ListAsync(ct) }))
            .RequirePermission(PluginPermissions.Read, null).WithName("listPlugins").WithTags(PluginsModule.Tag);

        routes.MapPost(PluginRoutes.Collection, async (InstallBody body, PluginAdmin admin, CancellationToken ct) =>
                TypedResults.Created("/plugins", await admin.InstallAsync(body.ManifestUrl, ct)))
            .RequirePermission(PluginPermissions.Manage, null).WithName("installPlugin").WithTags(PluginsModule.Tag);

        routes.MapGet(PluginRoutes.Item, async (string install_id, PluginAdmin admin, CancellationToken ct) => TypedResults.Ok(await admin.GetAsync(install_id, ct)))
            .RequirePermission(PluginPermissions.Read, null).WithName("getPlugin").WithTags(PluginsModule.Tag);

        routes.MapDelete(PluginRoutes.Item, async (string install_id, PluginAdmin admin, CancellationToken ct) =>
            {
                await admin.DeleteAsync(install_id, ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(PluginPermissions.Manage, null).WithName("uninstallPlugin").WithTags(PluginsModule.Tag);

        routes.MapPut(PluginRoutes.Item + "/enabled", async (string install_id, EnabledBody body, PluginAdmin admin, CancellationToken ct) =>
                TypedResults.Ok(await admin.SetEnabledAsync(install_id, body.Enabled, ct)))
            .RequirePermission(PluginPermissions.Manage, null).WithName("setPluginEnabled").WithTags(PluginsModule.Tag);

        routes.MapPost(PluginRoutes.Item + "/refresh", async (string install_id, PluginAdmin admin, CancellationToken ct) => TypedResults.Ok(await admin.RefreshAsync(install_id, ct)))
            .RequirePermission(PluginPermissions.Manage, null).WithName("refreshPluginManifest").WithTags(PluginsModule.Tag);

        routes.MapPost(PluginRoutes.Item + "/signing-secret", async (string install_id, PluginAdmin admin, CancellationToken ct) =>
                TypedResults.Ok(new { signing_secret = await admin.RotateSecretAsync(install_id, ct) }))
            .RequirePermission(PluginPermissions.Manage, null).WithName("rotatePluginSigningSecret").WithTags(PluginsModule.Tag);

        routes.MapGet(PluginRoutes.Item + "/settings", async (string install_id, PluginAdmin admin, CancellationToken ct) =>
                TypedResults.Ok(await admin.GetSettingsAsync(install_id, null, ct)))
            .RequirePermission(PluginPermissions.Read, null).WithName("getPluginSettings").WithTags(PluginsModule.Tag);

        routes.MapPut(PluginRoutes.Item + "/settings", async (string install_id, SettingsBody body, PluginAdmin admin, CancellationToken ct) =>
                TypedResults.Ok(await admin.PutSettingsAsync(install_id, null, body.Values, ct)))
            .RequirePermission(PluginPermissions.Manage, null).WithName("putPluginSettings").WithTags(PluginsModule.Tag);

        routes.MapGet(PluginRoutes.Item + "/audit", async (string install_id, string? kind, int? limit, PluginAdmin admin, CancellationToken ct) =>
                TypedResults.Ok(new { items = await admin.AuditAsync(install_id, kind, limit, ct) }))
            .RequirePermission(PluginPermissions.Manage, null).WithName("listPluginAudit").WithTags(PluginsModule.Tag);

        routes.MapGet(PluginRoutes.ProjectCollection, async ([FromRoute(Name = PluginRoutes.Project)] string project, PluginAdmin admin, CancellationToken ct) =>
                TypedResults.Ok(new { items = await admin.ListForProjectAsync(project, ct) }))
            .RequirePermission(ProjectPermissions.Read, PluginRoutes.ProjectResourceAsync).WithName("listProjectPlugins").WithTags(PluginsModule.Tag);

        routes.MapPut(PluginRoutes.ProjectItem, async ([FromRoute(Name = PluginRoutes.Project)] string project, string install_id, EnabledBody body, PluginAdmin admin, CancellationToken ct) =>
                TypedResults.Ok(await admin.SetProjectEnabledAsync(project, install_id, body.Enabled, ct)))
            .RequirePermission(ProjectPermissions.Update, PluginRoutes.ProjectResourceAsync).WithName("setProjectPluginEnabled").WithTags(PluginsModule.Tag);

        routes.MapGet(PluginRoutes.ProjectItem + "/settings", async ([FromRoute(Name = PluginRoutes.Project)] string project, string install_id, PluginAdmin admin, CancellationToken ct) =>
                TypedResults.Ok(await admin.GetSettingsAsync(install_id, project, ct)))
            .RequirePermission(ProjectPermissions.Read, PluginRoutes.ProjectResourceAsync).WithName("getProjectPluginSettings").WithTags(PluginsModule.Tag);

        routes.MapPut(PluginRoutes.ProjectItem + "/settings", async ([FromRoute(Name = PluginRoutes.Project)] string project, string install_id, SettingsBody body, PluginAdmin admin,
                CancellationToken ct) => TypedResults.Ok(await admin.PutSettingsAsync(install_id, project, body.Values, ct)))
            .RequirePermission(ProjectPermissions.Update, PluginRoutes.ProjectResourceAsync).WithName("putProjectPluginSettings").WithTags(PluginsModule.Tag);

        routes.MapGet(PluginRoutes.Actions, async ([FromRoute(Name = PluginRoutes.Project)] string project, string? scope, ActionService actions, CancellationToken ct) =>
                TypedResults.Ok(new { items = await actions.ListAsync(project, scope, ct) }))
            .RequirePermission(ProjectPermissions.Read, PluginRoutes.ProjectResourceAsync).WithName("listPluginActions").WithTags(PluginsModule.Tag);

        routes.MapPost(PluginRoutes.Actions + "/{" + PluginRoutes.Install + "}/{action_key}/invoke", async ([FromRoute(Name = PluginRoutes.Project)] string project, string install_id,
                string action_key, InvokeBody? body, ActionService actions, HttpContext http, CancellationToken ct) =>
                TypedResults.Json(await actions.InvokeAsync(http, project, install_id, action_key, new ActionInput(body?.TaskId, body?.Input), ct)))
            .RequirePermission(ProjectPermissions.Read, PluginRoutes.ProjectResourceAsync, deferStepUp: true).WithName("invokePluginAction").WithTags(PluginsModule.Tag);
    }
}
