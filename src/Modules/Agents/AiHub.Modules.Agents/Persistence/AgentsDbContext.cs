using AiHub.BuildingBlocks.Errors;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Agents.Persistence;

internal sealed class AgentsDbContext(DbContextOptions<AgentsDbContext> options) : DbContext(options)
{
    private const string AgentsTable = "agents";

    public DbSet<Agent> Agents => Set<Agent>();
    public DbSet<AgentVersion> Versions => Set<AgentVersion>();
    public DbSet<PermissionPolicyRow> PermissionPolicies => Set<PermissionPolicyRow>();

    public IQueryable<Agent> ActiveAgents(string tenantId) =>
        Agents.Where(x => x.TenantId == tenantId && x.ArchivedAt == null);

    public IQueryable<AgentSnapshot> CurrentVersions(string tenantId) =>
        from agent in ActiveAgents(tenantId)
        join version in Versions on new { AgentId = agent.Id, Number = agent.CurrentVersion }
            equals new { version.AgentId, version.Number }
        select new AgentSnapshot { Agent = agent, Version = version };

    public async Task<Agent> LockActiveAgentAsync(string tenantId, string id, CancellationToken ct)
    {
        const string query = "SELECT * FROM " + AgentsModule.Schema + "." + AgentsTable
            + " WHERE tenant_id = {0} AND id = {1} AND archived_at IS NULL FOR UPDATE";
        var rows = await Agents.FromSqlRaw(query, tenantId, id).ToListAsync(ct);
        return rows.SingleOrDefault() ?? throw Problems.NotFound("Agent not found");
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema(AgentsModule.Schema);
        model.Entity<Agent>(agent =>
        {
            agent.ToTable(AgentsTable);
            agent.HasKey(x => x.Id);
            agent.Property(x => x.Id).HasColumnName("id");
            agent.Property(x => x.TenantId).HasColumnName("tenant_id");
            agent.Property(x => x.CurrentVersion).HasColumnName("current_version");
            agent.Property(x => x.CreatedAt).HasColumnName("created_at");
            agent.Property(x => x.ArchivedAt).HasColumnName("archived_at");
            agent.HasIndex(x => new { x.TenantId, x.Id }).HasFilter("archived_at IS NULL");
        });

        model.Entity<AgentVersion>(version =>
        {
            version.ToTable("agent_versions");
            version.HasKey(x => new { x.AgentId, x.Number });
            version.Property(x => x.AgentId).HasColumnName("agent_id");
            version.Property(x => x.Number).HasColumnName("version");
            version.Property(x => x.Definition).HasColumnName("definition").HasColumnType("jsonb");
            version.Property(x => x.CreatedAt).HasColumnName("created_at");
            version.HasOne<Agent>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<PermissionPolicyRow>(policy =>
        {
            policy.ToTable("permission_policies");
            policy.HasKey(x => new { x.TenantId, x.ProjectId });
            policy.Property(x => x.TenantId).HasColumnName("tenant_id");
            policy.Property(x => x.ProjectId).HasColumnName("project_id");
            policy.Property(x => x.Categories).HasColumnName("categories").HasColumnType("jsonb");
            policy.Property(x => x.Rules).HasColumnName("rules").HasColumnType("jsonb");
            policy.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });
    }
}

internal sealed class Agent
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public int CurrentVersion { get; set; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

internal sealed class AgentVersion
{
    public required string AgentId { get; init; }
    public required int Number { get; init; }
    public required string Definition { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }

    public static DateTimeOffset ReadTimestamp(TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        // PostgreSQL timestamps have microsecond precision.
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
    }
}

internal sealed class AgentSnapshot
{
    public required Agent Agent { get; init; }
    public required AgentVersion Version { get; init; }
}

/// <summary>One policy per tenant (<c>ProjectId</c> empty) or per project override.</summary>
internal sealed class PermissionPolicyRow
{
    public required string TenantId { get; init; }
    public required string ProjectId { get; init; }
    public required string Categories { get; set; }
    public required string Rules { get; set; }
    public required DateTimeOffset UpdatedAt { get; set; }
}
