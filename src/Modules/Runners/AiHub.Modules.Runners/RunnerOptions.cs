namespace AiHub.Modules.Runners;

internal sealed class RunnerOptions
{
    public const string SectionName = "Runners";

    /// <summary>Base64 Ed25519 seed that signs jobs. Optional: without it a key pair is generated and stored in the database.</summary>
    public string? HubSigningKey { get; init; }

    /// <summary>Hub URL put into the install command; defaults to the request's scheme and host.</summary>
    public string? PublicHubUrl { get; init; }

    public string InstallCommandTemplate { get; init; } = "aihub-station enroll --hub {hub} --token {token} && aihub-station run";

    public string BrowserInstallCommandTemplate { get; init; } = "AIHUB_BROWSER_HUB={hub} AIHUB_BROWSER_ENROLL_TOKEN={token} tools/browser-runner.sh";

    /// <summary>Maps <c>POST /runner-jobs</c>, which runs a station tool directly (dev and diagnostics).</summary>
    public bool EnableDevDispatch { get; init; }

    public int LeaseSeconds { get; init; } = 60;
    public int PingSeconds { get; init; } = 15;
    public int DeadSeconds { get; init; } = 45;
    public int SupervisorSeconds { get; init; } = 5;
    public int DefaultJobTimeoutSeconds { get; init; } = 600;
    public int MaxAttempts { get; init; } = 3;
}

internal static class RunnerProtocol
{
    public const int Version = 1;
    public const string EnrollmentTokenPrefix = "enr_";
    public static readonly TimeSpan EnrollmentTtl = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan MetricsRetention = TimeSpan.FromHours(24);
    public static readonly TimeSpan MetricsInterval = TimeSpan.FromSeconds(5);
    public const int MaxFrameBytes = 1024 * 1024;
    public const string StationKind = "station";
    public const string HostKind = "vps_host";
    public const string HandKind = "vps_hand";
    public const string BrowserKind = "browser";
    public static readonly string[] Kinds = [StationKind, "render", BrowserKind, "desktop", "plugin_host"];

    public static class CloseCode
    {
        public const int ProtocolError = 4400;
        public const int Unauthorized = 4401;
        public const int Duplicate = 4409;
        public const int OutdatedProtocol = 4426;
    }

    public static class Status
    {
        public const string Online = "online";
        public const string Offline = "offline";
        public const string Revoked = "revoked";
    }
}

internal static class JobStates
{
    public const string Queued = "queued";
    public const string Assigned = "assigned";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static bool IsActive(string status) => status is Assigned or Running;
    public static bool IsFinished(string status) => status is Succeeded or Failed or Cancelled;
}
