using System.Text.Json;
using System.Text.Json.Serialization;
using AiHub.Modules.Runners.Persistence;

namespace AiHub.Modules.Runners.Features;

internal static class RunnerRoutes
{
    public const string Collection = "/runners";
    public const string Item = "/runners/{runner_id}";
    public const string Enrollments = "/runners/enrollments";
    public const string Metrics = "/runners/{runner_id}/metrics";
    public const string Projects = "/runners/{runner_id}/projects";
    public const string ServerMetrics = "/server/metrics";
    public const string Jobs = "/runner-jobs";
    public const string Job = "/runner-jobs/{job_id}";
    public const string Gateway = "/runner/v1";
    public const string Enroll = "/runner/v1/enroll";
}

internal sealed record RunnerHostView(string Os, string Arch, string? Hostname);

internal sealed record RunnerLoadView(
    int Running, double Cpu, double Mem, long DiskFree, long? MemTotalBytes, long? MemUsedBytes, long? DiskTotalBytes, long? DiskUsedBytes, int? CpuCount);

internal sealed record RunnerView(
    string Id,
    string Name,
    string Kind,
    string Version,
    string Status,
    IReadOnlyList<string> Capabilities,
    RunnerHostView Host,
    DateTimeOffset? LastSeenAt,
    DateTimeOffset CreatedAt,
    RunnerLoadView? Load,
    IReadOnlyList<string> FsRoots,
    bool PlatformManaged)
{
    public static RunnerView From(RunnerRow row, bool online, bool platformManaged = false) => new(
        row.Id, row.Name, row.Kind, row.Version,
        row.RevokedAt is not null ? RunnerProtocol.Status.Revoked : online ? RunnerProtocol.Status.Online : RunnerProtocol.Status.Offline,
        ParseCapabilities(row), new RunnerHostView(row.HostOs, row.HostArch, row.HostName), row.LastSeenAt, row.CreatedAt,
        LoadOf(row), row.Kind == "station" ? ["/"] : [], platformManaged);

    public static RunnerView ForCaller(RunnerRow row, bool online, bool platformAdmin) =>
        row.IsPlatformStation() && !platformAdmin
            ? From(row, online, platformManaged: true) with
            {
                Name = "Platform station",
                Version = "",
                Host = new RunnerHostView("", "", null),
                LastSeenAt = null,
                Load = null,
                FsRoots = [],
            }
            : From(row, online, row.IsPlatformStation());

    internal static RunnerLoadView? LoadOf(RunnerRow row) =>
        row is { LoadRunning: { } running, LoadCpu: { } cpu, LoadMem: { } memory, LoadDiskFree: { } diskFree }
            ? new RunnerLoadView(running, cpu, memory, diskFree, row.MemTotalBytes, row.MemUsedBytes, row.DiskTotalBytes, row.DiskUsedBytes, row.CpuCount)
            : null;

    public static string[] ParseCapabilities(RunnerRow row) =>
        JsonSerializer.Deserialize<string[]>(row.CapabilitiesJson) ?? [];
}

/// <summary>OpenAPI <c>MetricPoint</c>. Capacity values are optional.</summary>
internal sealed record MetricPointView(
    DateTimeOffset At,
    double CpuPercent,
    double MemPercent,
    long? MemUsedBytes,
    long DiskFreeBytes,
    int ActiveJobs,
    long? MemTotalBytes = null,
    long? DiskUsedBytes = null,
    long? DiskTotalBytes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? CpuCount = null);
