namespace AiHub.Modules.Projects;

internal sealed class ProjectOptions
{
    public const string SectionName = "Projects";

    /// <summary>First preview port handed out on a server.</summary>
    public const int FirstPort = 4200;

    /// <summary>Base URL of the ChronoVCS server used by <c>chrono clone</c>.</summary>
    public string? ChronoServerUrl { get; init; }

    /// <summary>Allows absolute paths and <c>file://</c> sources (a station-local repo). Development only.</summary>
    public bool AllowLocalSources { get; init; }

    public int PollSeconds { get; init; } = 2;
    public int LeaseSeconds { get; init; } = 900;
    public int MaxAttempts { get; init; } = 3;
    public int CloneTimeoutSeconds { get; init; } = 600;
    public int ToolTimeoutSeconds { get; init; } = 60;

    /// <summary>How often the runtime worker checks starting and running projects.</summary>
    public int RuntimeMonitorSeconds { get; init; } = 3;

    /// <summary>Lease on a claimed runtime action; pulling images and installing dependencies can take minutes.</summary>
    public int RuntimeLeaseSeconds { get; init; } = 1800;

    /// <summary>Timeout of <c>docker compose up</c> (image pulls included).</summary>
    public int RuntimeUpTimeoutSeconds { get; init; } = 900;

    /// <summary>A project that is still starting after this long is reported as crashed.</summary>
    public int StartTimeoutSeconds { get; init; } = 900;

    /// <summary>Memory kept free for the system when deciding whether a project fits on a server.</summary>
    public int MemoryReserveMb { get; init; } = 256;
}

/// <summary>Where a preview is reachable. <c>local</c>: <c>http://localhost:&lt;port&gt;</c> (station on this machine); <c>cloudflare</c>: a subdomain.</summary>
internal sealed class PreviewOptions
{
    public const string SectionName = "Preview";
    public const string Local = "local";
    public const string Disabled = "disabled";
    public const string Cloudflare = "cloudflare";

    public string Mode { get; init; } = Local;

    /// <summary>Wildcard preview domain for <c>cloudflare</c> mode, for example <c>preview.iso.com.az</c>.</summary>
    public string Domain { get; init; } = "preview.iso.com.az";

    /// <summary>
    /// Per-VPS tunnels keyed by VPS id (<c>Preview:Tunnels:&lt;vps_id&gt;:Upstream</c>). A tunnel is any reverse tunnel the platform keeps open
    /// from a VPS (for example a chisel relay) whose far end is reachable from the hub; the VPS project's web entry is served through the
    /// preview gateway at <c>&lt;project&gt;.&lt;Domain&gt;</c> behind the hub login.
    /// </summary>
    public Dictionary<string, PreviewTunnel> Tunnels { get; init; } = [];

    /// <summary>Origin of the hub web app: the only site allowed to embed a gateway preview in a frame.</summary>
    public string HubOrigin { get; init; } = "https://hub.iso.com.az";

    /// <summary>HMAC key for gateway tokens; falls back to <c>Runners:HubSigningKey</c>.</summary>
    public string? SigningKey { get; init; }

    public PreviewTunnel? TunnelFor(string? vpsId) =>
        vpsId is null ? null : Tunnels.FirstOrDefault(x => string.Equals(x.Key, vpsId, StringComparison.OrdinalIgnoreCase)).Value;
}

/// <summary>A hub-reachable endpoint of a VPS web entry. <c>Port</c> is the VPS-side port it forwards to (for display).</summary>
internal sealed class PreviewTunnel
{
    public string Upstream { get; init; } = "";
    public int? Port { get; init; }

    /// <summary>
    /// Hub-reachable SOCKS5 endpoint of the tunnel's second forward (<c>socks5://relay:18083</c>): a reverse SOCKS proxy whose far end is the
    /// VPS, so the gateway can reach any port that a container of a project publishes there (<c>prj-…--&lt;port&gt;.preview…</c>).
    /// Empty = this VPS has no port links.
    /// </summary>
    public string PortsProxy { get; init; } = "";
}
