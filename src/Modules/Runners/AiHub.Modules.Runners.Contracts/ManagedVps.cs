using System.Text.Json;

namespace AiHub.Modules.Runners.Contracts;

public static class VpsTools
{
    public const string Exec = "server.exec";
    public const string Read = "server.read_file";
    public const string Write = "server.write_file";
    public const string Create = "vps.create";
    public const string Delete = "vps.delete";
    public static readonly IReadOnlySet<string> HostOperations = new HashSet<string>
        { Create, "vps.start", "vps.stop", Delete, "vps.status" };
    public static readonly IReadOnlySet<string> HandOperations = new HashSet<string>
        { "exec.run", "fs.server_read", "fs.server_write" };
    public static readonly IReadOnlySet<string> ProjectOperations = new HashSet<string>
    {
        "docker.ps", "docker.stats", "docker.compose.up", "docker.compose.down", "docker.compose.action", "docker.compose.logs",
        "docker.compose.apply", "docker.container.action", "docker.container.exec", "runtime.archive.sync", "runtime.archive.remove_task", "runtime.archive.deploy", "runtime.archive.rollback", "exec.run", "fs.write", "fs.read",
    };
    public static bool IsAgentTool(string tool) => tool is Exec or Read or Write;
}

public sealed record ManagedVpsTarget(string? RunnerId, bool Ready, bool PlatformRunner, long? MemTotalBytes = null, long? MemUsedBytes = null);

public interface IManagedVpsTools
{
    Task<bool> IsSelectableAsync(string tenantId, string vpsId, CancellationToken ct);
    Task<ManagedVpsTarget?> FindAsync(string tenantId, string projectId, string platformRunnerId, CancellationToken ct);
    Task<string> ScheduleAsync(string tenantId, string projectId, string runnerId, string platformRunnerId, string taskId, string requestId,
        string tool, JsonElement input, CancellationToken ct);
}
