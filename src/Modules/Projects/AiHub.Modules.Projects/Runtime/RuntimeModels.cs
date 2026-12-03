using System.Text.Json;
using AiHub.Modules.Projects.Detection;
using AiHub.Modules.Projects.Persistence;

namespace AiHub.Modules.Projects.Runtime;

internal static class ServiceStates
{
    public const string Starting = "starting";
    public const string Running = "running";
    public const string Crashed = "crashed";
    public const string Stopped = "stopped";
}

/// <summary>One service of the running project (additive to the contract's <c>ProjectRuntime</c>).</summary>
internal sealed record ServiceStatus(string Name, string Kind, string State, int? ExitCode, IReadOnlyList<string>? LastLines);

/// <summary>What the runtime worker last saw; stored as <c>runtime_detail_json</c> and returned inside <c>ProjectRuntime</c>.</summary>
internal sealed record RuntimeDetail
{
    public IReadOnlyList<ServiceStatus> Services { get; init; } = [];
    public string? Message { get; init; }
    public string? ErrorCode { get; init; }
    public long? MemUsedBytes { get; init; }
    public int? MemEstimateMb { get; init; }
    public RepositoryRuntime? Repository { get; init; }
    public DateTimeOffset? StartedAt { get; init; }

    public static RuntimeDetail Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<RuntimeDetail>(json, DetectionJson.Options) ?? new RuntimeDetail();
        }
        catch (JsonException)
        {
            return new RuntimeDetail();
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, DetectionJson.Options);
}

/// <summary>Decides whether a project's estimated memory fits in the free memory of its server.</summary>
internal static class MemoryGuard
{
    private const long Mb = 1024 * 1024;

    /// <summary>
    /// <c>null</c> when it fits or the station has not reported totals yet; otherwise the numbers for the error message.
    /// <paramref name="ownUsedBytes"/> is what the project itself already uses (a restart frees it first).
    /// </summary>
    public static (long NeededMb, long FreeMb)? Shortfall(int estimateMb, long? memTotalBytes, long? memUsedBytes, long ownUsedBytes, int reserveMb)
    {
        if (memTotalBytes is not > 0 || memUsedBytes is null)
        {
            return null;
        }

        var freeMb = (memTotalBytes.Value - memUsedBytes.Value + ownUsedBytes) / Mb - reserveMb;
        return estimateMb > freeMb ? (estimateMb, Math.Max(0, freeMb)) : null;
    }
}

/// <summary>Reads docker log lines out of station job events.</summary>
internal static class LogLines
{
    public sealed record Line(string Stream, string Service, string Text);

    /// <summary>
    /// A <c>log</c> job event (<c>{event:{type:"log",stream,text}}</c>); compose lines look like <c>service-1  | text</c>.
    /// Returns <c>null</c> for other events.
    /// </summary>
    public static Line? Parse(JsonElement payload, string composeProject)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var source = payload.TryGetProperty("event", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : payload;
        if (!source.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var stream = source.TryGetProperty("stream", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "stdout";
        var line = text.GetString() ?? string.Empty;
        var bar = line.IndexOf(" | ", StringComparison.Ordinal);
        if (bar > 0)
        {
            var prefix = line[..bar].Trim();
            if (prefix.Length > 0 && !prefix.Contains(' '))
            {
                var service = prefix.StartsWith(composeProject + "-", StringComparison.Ordinal) ? prefix[(composeProject.Length + 1)..] : prefix;
                var dash = service.LastIndexOf('-');
                service = dash > 0 && int.TryParse(service[(dash + 1)..], out _) ? service[..dash] : service;
                return new Line(stream, service, line[(bar + 3)..]);
            }
        }

        return new Line(stream, string.Empty, line);
    }
}
