using AiHub.Modules.Projects.Persistence;

namespace AiHub.Modules.Projects.Runtime;

/// <summary>Where the browser reaches a project's preview service.</summary>
internal interface IPreviewUrlProvider
{
    /// <summary>The preview URL, or <c>null</c> while the project is not running.</summary>
    string? UrlFor(ProjectRow project);

    /// <summary>The port of the project's web entry as it really is (a VPS project's hub-side allocated port means nothing).</summary>
    int PortFor(ProjectRow project) => project.Port;
}

internal static class PreviewUrls
{
    public static IPreviewUrlProvider Create(PreviewOptions options) => new VpsPreviewUrls(options.Mode.ToLowerInvariant() switch
    {
        PreviewOptions.Cloudflare => new CloudflarePreviewUrls(options.Domain),
        PreviewOptions.Disabled => new DisabledPreviewUrls(),
        _ => new LocalPreviewUrls(),
    }, options);

    public static bool TryAddress(string? value, out string? result)
    {
        result = null;
        if (value is not { Length: > 0 and <= 500 } || !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.HostNameType != UriHostNameType.Dns ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            return false;
        result = uri.AbsoluteUri;
        return true;
    }

    internal static string? AddressFor(ProjectRow project) => IsLive(project) ? project.PreviewAddress : null;

    internal static bool IsLive(ProjectRow project) => project.RuntimeState is RuntimeStates.Running or RuntimeStates.Starting;
}

internal sealed class DisabledPreviewUrls : IPreviewUrlProvider
{
    public string? UrlFor(ProjectRow project) => PreviewUrls.AddressFor(project);
}

/// <summary>Development: the station runs natively on this machine, so the preview is the published port.</summary>
internal sealed class LocalPreviewUrls : IPreviewUrlProvider
{
    public string? UrlFor(ProjectRow project) => PreviewUrls.AddressFor(project) ?? (project.VpsId is null && PreviewUrls.IsLive(project) ? $"http://localhost:{project.Port}" : null);
}

/// <summary>
/// Production: <c>&lt;project&gt;.preview.iso.com.az</c>.
/// TODO(cloudflare): create the DNS record / tunnel route through the Cloudflare API when a project starts and remove it when it stops
/// (needs an API token option and a station-side reverse proxy to the project port). Only the URL shape exists today, so this mode is not usable yet.
/// TODO(cloudflare): project names are not unique per tenant; use a slug plus a short id suffix once routing exists.
/// </summary>
internal sealed class CloudflarePreviewUrls(string domain) : IPreviewUrlProvider
{
    public string? UrlFor(ProjectRow project) =>
        PreviewUrls.AddressFor(project) ?? (project.VpsId is null && PreviewUrls.IsLive(project) ? $"https://{ComposeGenerator.Slug(project.Name)}.{domain}" : null);
}

/// <summary>
/// A project on a VPS with a configured tunnel is previewed through the gateway at <c>https://&lt;project&gt;.&lt;domain&gt;/</c>
/// (see <see cref="PreviewGateway"/>). An explicit preview address always wins; other projects use the wrapped provider.
/// </summary>
internal sealed class VpsPreviewUrls(IPreviewUrlProvider inner, PreviewOptions options) : IPreviewUrlProvider
{
    public string? UrlFor(ProjectRow project) =>
        PreviewUrls.AddressFor(project) ?? (options.TunnelFor(project.VpsId) is not null
            ? PreviewUrls.IsLive(project) ? PreviewHosts.Url(project.Id, options.Domain) : null
            : inner.UrlFor(project));

    public int PortFor(ProjectRow project) => options.TunnelFor(project.VpsId)?.Port ?? project.Port;
}
