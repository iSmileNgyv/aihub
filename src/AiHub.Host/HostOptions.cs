namespace AiHub.Host;

/// <summary>Roles one process can play. A single codebase is deployed as <see cref="Api"/> and <see cref="Worker"/>.</summary>
[Flags]
public enum HostRoles
{
    None = 0,

    /// <summary>HTTP API, SignalR hubs, runner WebSocket gateway.</summary>
    Api = 1,

    /// <summary>Background jobs and sagas (Wolverine handlers).</summary>
    Worker = 2,

    All = Api | Worker,
}

/// <summary>The <c>AiHub</c> configuration section.</summary>
public sealed class AiHubOptions
{
    public const string SectionName = "AiHub";

    /// <summary>Comma separated, e.g. <c>Api,Worker</c>.</summary>
    public HostRoles Roles { get; set; } = HostRoles.All;
}

/// <summary>The <c>Cors</c> configuration section: browser origins allowed to call the API (the web UI).</summary>
public sealed class CorsOptions
{
    public const string SectionName = "Cors";

    public const string PolicyName = "web";

    public string[] AllowedOrigins { get; set; } = [];
}

/// <summary>The <c>Database</c> configuration section.</summary>
public sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    /// <summary>Apply module migrations and create platform tables on startup (development and tests).</summary>
    public bool MigrateOnStartup { get; set; }
}
