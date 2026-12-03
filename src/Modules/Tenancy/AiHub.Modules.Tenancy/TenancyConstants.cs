namespace AiHub.Modules.Tenancy;

/// <summary>Module-wide constants (no magic strings).</summary>
internal static class TenancyConstants
{
    public const string Schema = "tenancy";
    public const string MigrationsHistoryTable = "__ef_migrations";
    public const string DefaultPlan = "free";
    public const string DefaultLocale = "en";
    public const string Tag = "Account";
    public const string EventsQueue = "tenancy-events";
    public const int TenantNameMaxLength = 100;
    public const int IdMaxLength = 64;
    public const int RoleNameMaxLength = 64;
    public const int RoleDescriptionMaxLength = 256;
    public const int EmailMaxLength = 320;
    public static readonly TimeSpan SnapshotTtl = TimeSpan.FromMinutes(10);
    public const string AuditTable = "platform_audit_log";

    public static readonly TimeSpan InvitationLifetime = TimeSpan.FromDays(7);

    public static class IdPrefixes
    {
        public const string Tenant = "ten";
        public const string Member = "mem";
        public const string Invitation = "inv";
        public const string Role = "rol";
        public const string Grant = "grt";
        public const string Audit = "aud";
    }

    /// <summary>Locales the API exposes; anything else falls back to <see cref="DefaultLocale"/>.</summary>
    public static readonly string[] SupportedLocales = ["az", "en", "ru"];
}
