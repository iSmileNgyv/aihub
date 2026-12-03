using Iso.Access;
using AiHub.Modules.Tenancy.Domain;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Tenancy.Persistence;

/// <summary>Owns the <c>tenancy</c> schema: tenants, memberships, roles, the single grants table and the platform audit log.</summary>
internal sealed class TenancyDbContext(DbContextOptions<TenancyDbContext> options) : DbContext(options)
{
    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<Member> Members => Set<Member>();
    public DbSet<MemberRole> MemberRoles => Set<MemberRole>();
    public DbSet<CustomRole> Roles => Set<CustomRole>();
    public DbSet<Grant> Grants => Set<Grant>();
    public DbSet<AuditRow> AuditLog => Set<AuditRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasDefaultSchema(TenancyConstants.Schema);
        modelBuilder.MapStepUp();

        modelBuilder.Entity<Tenant>(e =>
        {
            e.ToTable("tenants");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasMaxLength(TenancyConstants.IdMaxLength);
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(TenancyConstants.TenantNameMaxLength);
            e.Property(x => x.Plan).HasColumnName("plan").HasMaxLength(32);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.AuthzVersion).HasColumnName("authz_version").HasDefaultValue(1L);
        });

        modelBuilder.Entity<Member>(e =>
        {
            e.ToTable("members");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasMaxLength(TenancyConstants.IdMaxLength);
            e.Property(x => x.TenantId).HasColumnName("tenant_id").HasMaxLength(TenancyConstants.IdMaxLength);
            e.Property(x => x.UserId).HasColumnName("user_id").HasMaxLength(128);
            e.Property(x => x.Email).HasColumnName("email").HasMaxLength(TenancyConstants.EmailMaxLength);
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(256);
            e.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.HasIndex(x => new { x.TenantId, x.UserId }).IsUnique();
            e.Property(x => x.InvitationId).HasColumnName("invitation_id").HasMaxLength(TenancyConstants.IdMaxLength);
            e.Property(x => x.InvitedBy).HasColumnName("invited_by").HasMaxLength(128);
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.HasIndex(x => new { x.TenantId, x.InvitationId }).IsUnique();
            e.HasIndex(x => x.UserId);
        });

        modelBuilder.Entity<MemberRole>(e =>
        {
            e.ToTable("member_roles");
            e.HasKey(x => new { x.MemberId, x.RoleId });
            e.Property(x => x.MemberId).HasColumnName("member_id").HasMaxLength(TenancyConstants.IdMaxLength);
            e.Property(x => x.TenantId).HasColumnName("tenant_id").HasMaxLength(TenancyConstants.IdMaxLength);
            e.Property(x => x.RoleId).HasColumnName("role_id").HasMaxLength(TenancyConstants.IdMaxLength);
            e.HasIndex(x => new { x.TenantId, x.RoleId });
        });

        modelBuilder.Entity<CustomRole>(e =>
        {
            e.ToTable("roles");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasMaxLength(TenancyConstants.IdMaxLength);
            e.Property(x => x.TenantId).HasColumnName("tenant_id").HasMaxLength(TenancyConstants.IdMaxLength);
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(TenancyConstants.RoleNameMaxLength);
            e.Property(x => x.Description).HasColumnName("description").HasMaxLength(TenancyConstants.RoleDescriptionMaxLength);
            e.Property(x => x.Permissions).HasColumnName("permissions");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.HasIndex(x => new { x.TenantId, x.Name }).IsUnique();
        });

        modelBuilder.Entity<Grant>(e =>
        {
            e.ToTable("grants");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasMaxLength(TenancyConstants.IdMaxLength);
            e.Property(x => x.TenantId).HasColumnName("tenant_id").HasMaxLength(TenancyConstants.IdMaxLength);
            e.Property(x => x.SubjectType).HasColumnName("subject_type").HasMaxLength(16);
            e.Property(x => x.SubjectId).HasColumnName("subject_id").HasMaxLength(128);
            e.Property(x => x.ResourceType).HasColumnName("resource_type").HasMaxLength(64);
            e.Property(x => x.ResourceId).HasColumnName("resource_id").HasMaxLength(128);
            e.Property(x => x.Role).HasColumnName("role").HasMaxLength(64);
            e.Property(x => x.GrantedBy).HasColumnName("granted_by").HasMaxLength(128);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.HasIndex(x => new { x.TenantId, x.SubjectType, x.SubjectId, x.ResourceType, x.ResourceId, x.Role }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.ResourceType, x.ResourceId });
        });

        // Append-only audit log of platform admin actions (written with raw SQL by PlatformAuditLog).
        modelBuilder.Entity<AuditRow>(e =>
        {
            e.ToTable(TenancyConstants.AuditTable);
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasMaxLength(TenancyConstants.IdMaxLength);
            e.Property(x => x.At).HasColumnName("at");
            e.Property(x => x.UserId).HasColumnName("user_id").HasMaxLength(128);
            e.Property(x => x.TenantId).HasColumnName("tenant_id").HasMaxLength(TenancyConstants.IdMaxLength);
            e.Property(x => x.Action).HasColumnName("action").HasMaxLength(128);
            e.Property(x => x.Resource).HasColumnName("resource").HasMaxLength(256);
            e.Property(x => x.Method).HasColumnName("method").HasMaxLength(16);
            e.Property(x => x.Path).HasColumnName("path").HasMaxLength(512);
            e.Property(x => x.TraceId).HasColumnName("trace_id").HasMaxLength(64);
            e.HasIndex(x => x.At);
        });
    }
}

/// <summary>Row of <c>platform_audit_log</c>.</summary>
internal sealed class AuditRow
{
    public required string Id { get; init; }
    public required DateTimeOffset At { get; init; }
    public required string UserId { get; init; }
    public string? TenantId { get; init; }
    public required string Action { get; init; }
    public string? Resource { get; init; }
    public string? Method { get; init; }
    public string? Path { get; init; }
    public string? TraceId { get; init; }
}
