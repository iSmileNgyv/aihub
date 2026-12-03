using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using AiHub.Modules.Projects.Runtime;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Projects.Containers;

/// <summary>A TCP port a running container of the project publishes on its server, and the address it is bound to there.</summary>
internal sealed record PublishedPort(int Port, string Address, int? ContainerPort);

/// <summary>A published port as the workspace shows it: a link that opens the port in the browser behind the hub login.</summary>
internal sealed record PortLink(int Port, int? ContainerPort, string Url);

/// <summary>An address that already carries a one-shot gateway token, ready to be opened by the (logged-in) hub user.</summary>
internal sealed record PortAccessView(string State, string? Url, string? EntryUrl, string? Message);

/// <summary>Reads the <c>ports</c> text of <c>docker ps</c> (<c>127.0.0.1:8080-&gt;80/tcp, :::8080-&gt;80/tcp, 3306/tcp</c>).</summary>
internal static class PublishedPorts
{
    public static IReadOnlyList<PublishedPort> Parse(IEnumerable<string> texts)
    {
        var result = new List<PublishedPort>();
        foreach (var text in texts)
        {
            var arrow = text.IndexOf("->", StringComparison.Ordinal);
            if (arrow < 0 || !text.EndsWith("/tcp", StringComparison.OrdinalIgnoreCase)) continue;
            var left = text[..arrow];
            var colon = left.LastIndexOf(':');
            if (colon < 0) continue;
            var bind = left[..colon].Trim('[', ']');
            var inner = text[(arrow + 2)..^4];
            var hostRange = left[(colon + 1)..].Split('-');
            var innerRange = inner.Split('-');
            if (!int.TryParse(hostRange[0], NumberStyles.None, CultureInfo.InvariantCulture, out var first) ||
                !int.TryParse(hostRange[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var last) || last < first || last - first > 64) continue;
            var address = bind is "" or "0.0.0.0" or "::" ? "127.0.0.1" : bind;
            int.TryParse(innerRange[0], NumberStyles.None, CultureInfo.InvariantCulture, out var innerFirst);
            for (var port = first; port <= last; port++)
                if (port is >= 1 and <= 65535 && result.All(x => x.Port != port))
                    result.Add(new PublishedPort(port, address, innerFirst > 0 ? innerFirst + (port - first) : null));
        }
        return result;
    }
}

/// <summary>
/// The ports a project's running containers publish on its server. The gateway only forwards to these (anything else is 404), so the hub
/// asks the station and remembers the answer for a few seconds.
/// </summary>
internal sealed class PreviewPorts(RuntimePlacement placement, StationClient station)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(20);
    private static readonly ConcurrentDictionary<string, (DateTimeOffset At, IReadOnlyList<PublishedPort> Ports)> Cache = new();

    public static void Remember(string projectId, IReadOnlyList<PublishedPort> ports) => Cache[projectId] = (DateTimeOffset.UtcNow, ports);

    public async Task<IReadOnlyList<PublishedPort>> ListAsync(ProjectRow row, bool fresh, CancellationToken ct)
    {
        if (!fresh && Cache.TryGetValue(row.Id, out var known) && DateTimeOffset.UtcNow - known.At < Ttl) return known.Ports;
        var target = await placement.ResolveAsync(row, ct);
        var (_, ps) = await station.RunAsync(row.TenantId, target.Id, "docker.ps",
            new { all = false, compose_project = ProjectRuntimeNames.ComposeProject(row.Id), worktree_id = row.Id }, ct: ct, managedProjectId: target.ProjectId);
        var texts = new List<string>();
        if (ps.ValueKind == JsonValueKind.Object && ps.TryGetProperty("containers", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var item in list.EnumerateArray())
                if (item.TryGetProperty("ports", out var ports) && ports.ValueKind == JsonValueKind.Array)
                    texts.AddRange(ports.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0));
        var parsed = PublishedPorts.Parse(texts);
        Remember(row.Id, parsed);
        return parsed;
    }

    /// <summary>The published port, or <c>null</c> when no running container of the project publishes it (or the server cannot be asked).</summary>
    public async Task<PublishedPort?> FindAsync(ProjectRow row, int port, bool fresh, CancellationToken ct)
    {
        try
        {
            return (await ListAsync(row, fresh, ct)).FirstOrDefault(x => x.Port == port);
        }
        catch (Exception exception) when (exception is StationException or AiHub.BuildingBlocks.Errors.ProblemException)
        {
            return null;
        }
    }
}

/// <summary>Opens a published port of a project's container in the browser, like the port links of Docker Desktop, behind the hub login.</summary>
internal sealed class ProjectPorts(ProjectContainers containers, PreviewPorts ports, IOptions<PreviewOptions> options, PreviewTokens tokens)
{
    private static readonly TimeSpan EnterTtl = TimeSpan.FromMinutes(2);

    /// <summary>The token is bound to this project's port host; a session for one port never opens another port or the app.</summary>
    public async Task<PortAccessView> AccessAsync(string projectId, int port, CancellationToken ct)
    {
        var (row, _, _) = await containers.ResolveAsync(projectId, ct);
        if (options.Value.TunnelFor(row.VpsId) is not { PortsProxy.Length: > 0 })
            return new PortAccessView("unavailable", null, null, "This server has no port tunnel.");
        var url = PreviewHosts.Url(row.Id, options.Value.Domain, port);
        if (await ports.FindAsync(row, port, fresh: true, ct) is null)
            return new PortAccessView("unavailable", url, null, "No running container of this project publishes that port.");
        var token = tokens.Issue(PreviewTokens.Enter, PreviewHosts.Scope(row.Id, port), EnterTtl);
        await containers.AuditAsync(row, ContainerActions.PortOpen, null, null, $"port {port}", ct);
        return new PortAccessView("ready", url, $"{url.TrimEnd('/')}/__aihub/enter?t={Uri.EscapeDataString(token)}", null);
    }
}
