using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiHub.Modules.Projects.Detection;

internal static class ServiceRoles
{
    public const string Frontend = "frontend";
    public const string Backend = "backend";
    public const string Worker = "worker";
    public const string Database = "database";
    public const string Cache = "cache";
    public const string Queue = "queue";
    public const string Storage = "storage";
    public const string Other = "other";
}

internal static class ServiceKinds
{
    public const string App = "app";
    public const string Service = "service";
}

internal static class ServiceSources
{
    public const string DevConfig = "dev_config";
    public const string Compose = "compose";
    public const string Detector = "detector";
    public const string Ai = "ai";
    public const string User = "user";
}

internal static class StackIds
{
    public const string Angular = "angular";
    public const string ViteReact = "vite-react";
    public const string ViteVue = "vite-vue";
    public const string Vite = "vite";
    public const string Nextjs = "nextjs";
    public const string Rust = "rust";
    public const string Spring = "spring";
    public const string Dotnet = "dotnet-web";
    public const string Laravel = "laravel";
    public const string Php = "php";
    public const string Go = "go";
    public const string Python = "python";
    public const string Node = "node";
    public const string Other = "other";
}

/// <summary>A service of a project (OpenAPI <c>ProjectService</c>); also what is stored and written to aihub.yaml.</summary>
internal sealed record ServiceDto
{
    public required string Name { get; init; }
    public string Kind { get; init; } = ServiceKinds.App;
    public string? Role { get; init; }
    public string? Path { get; init; }
    public string? StackId { get; init; }
    public int? Port { get; init; }
    public bool Preview { get; init; }
    public bool Enabled { get; init; } = true;
    public string? Image { get; init; }
    public double Confidence { get; init; } = 1;
    public bool NeedsInput { get; init; }
    public string Source { get; init; } = ServiceSources.User;

    /// <summary>Language/runtime versions, for example <c>{"node": "22"}</c> (additive field, see QUESTIONS.md).</summary>
    public Dictionary<string, string>? Runtime { get; init; }
    public Dictionary<string, string>? Commands { get; init; }
    public Dictionary<string, string>? CommandSources { get; init; }
    public Dictionary<string, string>? DefaultCommands { get; init; }
}

internal sealed record DetectionLogLine(DateTimeOffset At, string? Path, string Level, string Message);

internal sealed record DetectionQuestion(string Service, string Text, IReadOnlyList<string> Options);

internal static class DetectionStatuses
{
    public const string Scanning = "scanning";
    public const string Done = "done";
    public const string NeedsInput = "needs_input";
    public const string Failed = "failed";
}

internal sealed record DetectionResult(
    string Status,
    double Confidence,
    IReadOnlyList<ServiceDto> Services,
    IReadOnlyList<DetectionLogLine> Log,
    IReadOnlyList<DetectionQuestion> Questions,
    string ConfigSource);

internal static class DetectionJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = null,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
