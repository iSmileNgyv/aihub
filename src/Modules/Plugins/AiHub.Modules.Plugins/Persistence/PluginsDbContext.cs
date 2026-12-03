using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Plugins.Persistence;

internal sealed class InstallRow
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string PluginId { get; set; }
    public required string Name { get; set; }
    public required string Version { get; set; }
    public required string Publisher { get; set; }
    public required string ManifestUrl { get; set; }
    public required string ManifestJson { get; set; }
    public bool Enabled { get; set; }
    public required string ProtectedSigningSecret { get; set; }
    public required string InstalledBy { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class ProjectEnableRow
{
    public required string InstallId { get; init; }
    public required string ProjectId { get; init; }
    public required string TenantId { get; init; }
    public bool Enabled { get; set; }
    public required string UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Settings of one plugin at one level: tenant (<see cref="ProjectId"/> empty) or project.</summary>
internal sealed class SettingsRow
{
    public required string InstallId { get; init; }
    public required string ProjectId { get; init; }
    public required string TenantId { get; init; }
    public string ValuesJson { get; set; } = "{}";
    public string ProtectedSecrets { get; set; } = string.Empty;
    public required string UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class AuditRow
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string InstallId { get; init; }
    public required string PluginId { get; init; }
    public string? ProjectId { get; init; }
    public required string Kind { get; init; }
    public required string Action { get; init; }
    public string? Actor { get; init; }
    public string? Status { get; init; }
    public string? Decision { get; init; }
    public string? Reason { get; init; }
    public int? Attempt { get; init; }
    public int? DurationMs { get; init; }
    public string? IdempotencyKey { get; init; }
    public string? DetailJson { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>A sensitive action the user passed step-up for, valid until <see cref="ExpiresAt"/>.</summary>
internal sealed class GrantRow
{
    public required string TenantId { get; init; }
    public required string UserId { get; init; }
    public required string ProjectId { get; init; }
    public required string InstallId { get; init; }
    public required string ActionKey { get; init; }
    public DateTimeOffset ExpiresAt { get; set; }
}

internal sealed class PluginsDbContext(DbContextOptions<PluginsDbContext> options) : DbContext(options)
{
    public DbSet<InstallRow> Installs => Set<InstallRow>();
    public DbSet<ProjectEnableRow> ProjectEnables => Set<ProjectEnableRow>();
    public DbSet<SettingsRow> Settings => Set<SettingsRow>();
    public DbSet<AuditRow> Audit => Set<AuditRow>();
    public DbSet<GrantRow> Grants => Set<GrantRow>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema(PluginsModule.Schema);
        model.Entity<InstallRow>(e =>
        {
            e.ToTable("installs");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.TenantId).HasColumnName("tenant_id");
            e.Property(x => x.PluginId).HasColumnName("plugin_id");
            e.Property(x => x.Name).HasColumnName("name");
            e.Property(x => x.Version).HasColumnName("version");
            e.Property(x => x.Publisher).HasColumnName("publisher");
            e.Property(x => x.ManifestUrl).HasColumnName("manifest_url");
            e.Property(x => x.ManifestJson).HasColumnName("manifest_json");
            e.Property(x => x.Enabled).HasColumnName("enabled");
            e.Property(x => x.ProtectedSigningSecret).HasColumnName("protected_signing_secret");
            e.Property(x => x.InstalledBy).HasColumnName("installed_by");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            e.HasIndex(x => new { x.TenantId, x.PluginId }).IsUnique();
        });
        model.Entity<ProjectEnableRow>(e =>
        {
            e.ToTable("project_enables");
            e.HasKey(x => new { x.InstallId, x.ProjectId });
            e.Property(x => x.InstallId).HasColumnName("install_id");
            e.Property(x => x.ProjectId).HasColumnName("project_id");
            e.Property(x => x.TenantId).HasColumnName("tenant_id");
            e.Property(x => x.Enabled).HasColumnName("enabled");
            e.Property(x => x.UpdatedBy).HasColumnName("updated_by");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            e.HasIndex(x => new { x.TenantId, x.ProjectId });
        });
        model.Entity<SettingsRow>(e =>
        {
            e.ToTable("settings");
            e.HasKey(x => new { x.InstallId, x.ProjectId });
            e.Property(x => x.InstallId).HasColumnName("install_id");
            e.Property(x => x.ProjectId).HasColumnName("project_id");
            e.Property(x => x.TenantId).HasColumnName("tenant_id");
            e.Property(x => x.ValuesJson).HasColumnName("values_json");
            e.Property(x => x.ProtectedSecrets).HasColumnName("protected_secrets");
            e.Property(x => x.UpdatedBy).HasColumnName("updated_by");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });
        model.Entity<AuditRow>(e =>
        {
            e.ToTable("audit");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.TenantId).HasColumnName("tenant_id");
            e.Property(x => x.InstallId).HasColumnName("install_id");
            e.Property(x => x.PluginId).HasColumnName("plugin_id");
            e.Property(x => x.ProjectId).HasColumnName("project_id");
            e.Property(x => x.Kind).HasColumnName("kind");
            e.Property(x => x.Action).HasColumnName("action");
            e.Property(x => x.Actor).HasColumnName("actor");
            e.Property(x => x.Status).HasColumnName("status");
            e.Property(x => x.Decision).HasColumnName("decision");
            e.Property(x => x.Reason).HasColumnName("reason");
            e.Property(x => x.Attempt).HasColumnName("attempt");
            e.Property(x => x.DurationMs).HasColumnName("duration_ms");
            e.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key");
            e.Property(x => x.DetailJson).HasColumnName("detail_json");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.HasIndex(x => new { x.TenantId, x.InstallId, x.CreatedAt });
        });
        model.Entity<GrantRow>(e =>
        {
            e.ToTable("grants");
            e.HasKey(x => new { x.TenantId, x.UserId, x.ProjectId, x.InstallId, x.ActionKey });
            e.Property(x => x.TenantId).HasColumnName("tenant_id");
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.ProjectId).HasColumnName("project_id");
            e.Property(x => x.InstallId).HasColumnName("install_id");
            e.Property(x => x.ActionKey).HasColumnName("action_key");
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
        });
    }
}

/// <summary>Design-time factory used by <c>dotnet ef</c> only.</summary>
internal sealed class PluginsDbContextFactory : Microsoft.EntityFrameworkCore.Design.IDesignTimeDbContextFactory<PluginsDbContext>
{
    public PluginsDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<PluginsDbContext>()
            .UseNpgsql("Host=localhost;Database=aihub_design", npg => npg.MigrationsHistoryTable(PluginsModule.MigrationsHistoryTable, PluginsModule.Schema))
            .Options;
        return new PluginsDbContext(options);
    }
}
