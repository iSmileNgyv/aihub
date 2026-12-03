using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Projects.Features.Runtime;

/// <summary>
/// What the workspace needs to show a project's preview: the clean address (<c>url</c>), the address to load first (<c>entry_url</c>, which
/// carries a short-lived gateway token for VPS projects) and a verdict (<c>state</c>) so a preview that cannot load is explained, not blank.
/// States: <c>ready</c>, <c>stopped</c> (not running), <c>unreachable</c> (the tunnel or the web service does not answer),
/// <c>error</c> (it answers with a 5xx), <c>unavailable</c> (no preview address for this project).
/// </summary>
internal sealed record PreviewAccessView(string? Url, string? EntryUrl, string State, string? Message, int? UpstreamStatus);

internal sealed class PreviewAccessEndpoint : IEndpoint
{
    public const string Route = ProjectRoutes.Item + "/preview/access";
    private static readonly TimeSpan EnterTtl = TimeSpan.FromMinutes(2);

    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapPost(Route, async ([FromRoute(Name = ProjectRoutes.Id)] string id, ProjectScope scope, IPreviewUrlProvider previews, IOptions<PreviewOptions> options,
                PreviewTokens tokens, IHttpClientFactory clients, CancellationToken ct) =>
            {
                var project = await scope.GetAsync(id, ct);
                var url = previews.UrlFor(project);
                if (!PreviewUrls.IsLive(project))
                    return TypedResults.Ok(new PreviewAccessView(url, null, "stopped", "The project is not running.", null));
                if (url is null)
                    return TypedResults.Ok(new PreviewAccessView(null, null, "unavailable", "This project has no preview address yet.", null));
                if (options.Value.TunnelFor(project.VpsId) is not { } tunnel || project.PreviewAddress is not null)
                    return TypedResults.Ok(new PreviewAccessView(url, url, "ready", null, null));

                var (reachable, status) = await PreviewGateway.ProbeAsync(clients.CreateClient(PreviewGateway.HttpClientName), tunnel, ct);
                if (!reachable)
                    return TypedResults.Ok(new PreviewAccessView(url, null, status is null ? "unreachable" : "error",
                        status is null ? "The tunnel to the project's server is down or its web service is not listening."
                            : $"The project's web service answered with HTTP {status}.", status));
                var entry = $"{url.TrimEnd('/')}/__aihub/enter?t={Uri.EscapeDataString(tokens.Issue(PreviewTokens.Enter, project.Id, EnterTtl))}";
                return TypedResults.Ok(new PreviewAccessView(url, entry, "ready", null, status));
            })
            .RequirePermission(ProjectPermissions.Read, ProjectRoutes.ResourceAsync)
            .WithName("postProjectsPreviewAccess").WithTags(ProjectsModule.Tag);
}
