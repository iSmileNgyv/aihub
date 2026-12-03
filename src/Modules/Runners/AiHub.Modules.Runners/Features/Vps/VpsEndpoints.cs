using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Runners.Features.CreateEnrollment;
using AiHub.Modules.Runners.Gateway;
using AiHub.Modules.Runners.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Runners.Features.Vps;

internal sealed class VpsEndpoints : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/vps", async (VpsHandler handler, CancellationToken ct) => TypedResults.Ok(await handler.ListAsync(ct)))
            .RequirePermission(RunnerPermissions.Read)
            .WithName("getVps").WithTags(RunnersModule.Tag);
        routes.MapPost("/vps", async (VpsInput input, VpsHandler handler, CancellationToken ct) =>
                TypedResults.Accepted((string?)null, await handler.CreateAsync(input, ct)))
            .RequirePermission(RunnerPermissions.Enroll)
            .WithTenantIdempotency()
            .WithName("createVps").WithTags(RunnersModule.Tag);
        routes.MapPost("/vps/{vps_id}/actions", async (string vps_id, VpsAction input, VpsHandler handler, CancellationToken ct) =>
                TypedResults.Accepted((string?)null, await handler.ActAsync(vps_id, input, ct)))
            .RequirePermission(RunnerPermissions.Enroll)
            .WithTenantIdempotency()
            .WithName("actOnVps").WithTags(RunnersModule.Tag);
    }
}

internal sealed record VpsInput(string Name, string Size);
internal sealed record VpsAction(string Action);
internal sealed record VpsSize(string Id, int Cpus, int MemoryMib, int DiskGib)
{
    internal bool Valid => Cpus is >= 1 and <= 32 && MemoryMib is >= 512 and <= 65536 && DiskGib is >= 10 and <= 1024;
}

internal sealed class VpsOptions
{
    public string? HubUrl { get; init; }
    public string? StationUrl { get; init; }
    public string? StationSha256 { get; init; }
    public string[] PlatformRunnerIds { get; init; } = [];
    public VpsHost[] Hosts { get; init; } = [];
    public VpsSize[] Sizes { get; init; } = [];
    public Dictionary<string, VpsPlan> Tenants { get; init; } = new(StringComparer.Ordinal);
}

internal sealed record VpsHost(string TenantId, string RunnerId, int Slots, int Cpus, int MemoryMib, int DiskGib);
internal sealed record VpsPlan(int Slots, string[] Sizes);
internal sealed record VpsView(string Id, string Name, string? RunnerId, VpsSize Size, string Status, bool Busy, bool Online, string? Error,
    long? MemUsedBytes, long? MemTotalBytes, long? DiskUsedBytes, long? DiskTotalBytes, int? CpuCount);
internal sealed record VpsCatalog(int Slots, VpsSize[] Sizes, VpsView[] Instances);

internal sealed class VpsHandler(RunnersDbContext db, ICurrentTenant tenant, ICurrentUser user,
    IRunnerJobDispatcher dispatcher, RunnerConnections connections,
    IPrefixedIdGenerator ids, IOptions<VpsOptions> options, TimeProvider clock)
{
    private VpsOptions Options => options.Value;

    public async Task<VpsCatalog> ListAsync(CancellationToken ct)
    {
        var caller = await CallerAsync(ct);
        await using var transaction = await LockAsync(ct);
        var rows = await db.Vps.Where(x => x.TenantId == caller.TenantId).OrderBy(x => x.Id).ToListAsync(ct);
        var instances = new List<VpsView>();
        foreach (var row in rows)
        {
            if (await RefreshAsync(row, ct))
            {
                instances.Add(await ViewAsync(row, ct));
            }
        }
        await transaction.CommitAsync(ct);
        var plan = Options.Tenants.GetValueOrDefault(caller.TenantId);
        return new VpsCatalog(plan?.Slots ?? 0, Sizes(plan), instances.ToArray());
    }

    internal async Task ReconcileAsync(CancellationToken ct)
    {
        if (!await db.Vps.AnyAsync(r => r.JobId != null, ct))
        {
            return;
        }
        await using var transaction = await LockAsync(ct);
        var rows = await db.Vps.Where(r => r.JobId != null).ToListAsync(ct);
        foreach (var row in rows)
        {
            await RefreshAsync(row, ct);
        }
        await transaction.CommitAsync(ct);
    }

    public async Task<VpsView> CreateAsync(VpsInput input, CancellationToken ct)
    {
        var caller = await CallerAsync(ct);
        var name = input.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 80)
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["name"] = ["Enter a server name of up to 80 characters."] });
        }

        var plan = Options.Tenants.GetValueOrDefault(caller.TenantId);
        var size = Sizes(plan).SingleOrDefault(s => s.Id == input.Size) ??
            throw Problems.Validation(new Dictionary<string, string[]> { ["size"] = ["Choose a size available to this tenant."] });
        await using var transaction = await LockAsync(ct);
        var rows = await db.Vps.ToListAsync(ct);
        var owned = rows.Where(r => r.TenantId == caller.TenantId).ToArray();
        if (owned.Length >= plan!.Slots)
        {
            throw Problems.Conflict("vps_limit", "The tenant has reached its VPS limit.");
        }

        var host = Options.Hosts.FirstOrDefault(h => connections.IsOnline(h.RunnerId) && Fits(h, rows, size));
        if (host is null)
        {
            throw Problems.Conflict("vps_host_unavailable", "No VPS host has enough available capacity.");
        }

        var token = CreateEnrollmentHandler.NewToken();
        var userData = VpsCloudInit.Render(Options, token);
        var now = clock.GetUtcNow();
        var enrollment = new EnrollmentTokenRow
        {
            Id = ids.Create(EnrollmentTokenRow.IdPrefix),
            TenantId = caller.TenantId,
            Kind = RunnerProtocol.HandKind,
            Name = name,
            TokenHash = CreateEnrollmentHandler.HashToken(token),
            CreatedBy = caller.Id,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(60),
        };
        var row = new VpsRow
        {
            Id = ids.Create("vps"),
            TenantId = caller.TenantId,
            Name = name,
            HostId = host.RunnerId,
            HostTenantId = host.TenantId,
            EnrollmentId = enrollment.Id,
            Size = size.Id,
            Cpus = size.Cpus,
            MemoryMib = size.MemoryMib,
            DiskGib = size.DiskGib,
        };
        db.EnrollmentTokens.Add(enrollment);
        db.Vps.Add(row);
        await ScheduleAsync(row, VpsTools.Create, new Dictionary<string, string>
        {
            ["user_data"] = userData, ["enroll_token"] = token,
        }, ct);
        await transaction.CommitAsync(ct);
        return await ViewAsync(row, ct);
    }

    public async Task<VpsView> ActAsync(string id, VpsAction input, CancellationToken ct)
    {
        var tool = input.Action is "start" or "stop" or "delete" or "status" ? "vps." + input.Action
            : throw Problems.Validation(new Dictionary<string, string[]> { ["action"] = ["Choose a supported VPS action."] });
        var caller = await CallerAsync(ct);
        await using var transaction = await LockAsync(ct);
        var row = await db.Vps.SingleOrDefaultAsync(r => r.Id == id && r.TenantId == caller.TenantId, ct)
            ?? throw Problems.NotFound("VPS not found");
        if (!await RefreshAsync(row, ct))
        {
            await transaction.CommitAsync(ct);
            throw Problems.NotFound("VPS not found");
        }
        if (row.JobId is not null)
        {
            throw Problems.Conflict("vps_busy", "A VPS operation is already in progress.");
        }
        if (!connections.IsOnline(row.HostId))
        {
            throw Problems.Conflict("vps_host_unavailable", "The VPS host is offline.");
        }
        await ScheduleAsync(row, tool, null, ct);
        await transaction.CommitAsync(ct);
        return await ViewAsync(row, ct);
    }

    private async Task ScheduleAsync(VpsRow row, string tool, IReadOnlyDictionary<string, string>? secrets, CancellationToken ct)
    {
        var name = "ah-" + row.Id[4..].ToLowerInvariant();
        var input = JsonSerializer.SerializeToElement(new { name, cpus = row.Cpus, memory_mib = row.MemoryMib, disk_gib = row.DiskGib });
        var job = await dispatcher.DispatchAsync(new RunnerJobRequest(row.HostTenantId, row.HostId, tool, input,
            Timeout: TimeSpan.FromMinutes(tool == VpsTools.Create ? 20 : 3), Secrets: secrets, Pinned: true), ct);
        row.JobId = job.Id;
        row.Error = null;
        await db.SaveChangesAsync(ct);
    }

    private async Task<bool> RefreshAsync(VpsRow row, CancellationToken ct)
    {
        if (row.JobId is not { } jobId ||
            await dispatcher.GetAsync(row.HostTenantId, jobId, ct) is not { IsFinished: true } job)
        {
            return true;
        }

        if (job.Tool == VpsTools.Delete && job.Status == RunnerJobStatus.Succeeded)
        {
            var now = clock.GetUtcNow();
            await db.EnrollmentTokens.Where(x => x.Id == row.EnrollmentId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAt, now), ct);
            var runnerId = await GuestIdAsync(row, ct);
            if (runnerId is not null)
            {
                await db.Runners.Where(x => x.Id == runnerId && x.TenantId == row.TenantId)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), ct);
                if (connections.Find(runnerId) is { } connection)
                {
                    await connection.CloseAsync(RunnerProtocol.CloseCode.Unauthorized, "VPS deleted");
                }
            }
            db.Vps.Remove(row);
            await db.SaveChangesAsync(ct);
            return false;
        }

        row.JobId = null;
        var status = job.Status == RunnerJobStatus.Succeeded && job.Output is { } output &&
            output.ValueKind == JsonValueKind.Object && output.TryGetProperty("status", out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (status is "running" or "stopped")
        {
            row.Status = status;
        }
        else
        {
            if (job.Tool == VpsTools.Create || status == "missing")
            {
                row.Status = "failed";
            }
            row.Error = job.Error?.Code ?? "vps_unavailable";
        }
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task<VpsView> ViewAsync(VpsRow row, CancellationToken ct)
    {
        var runnerId = await GuestIdAsync(row, ct);
        var online = runnerId is not null && connections.IsOnline(runnerId);
        var metrics = online ? await db.Runners.AsNoTracking().Where(x => x.TenantId == row.TenantId && x.Id == runnerId)
            .Select(x => new { x.MemUsedBytes, x.MemTotalBytes, x.DiskUsedBytes, x.DiskTotalBytes, x.CpuCount }).SingleOrDefaultAsync(ct) : null;
        return new VpsView(row.Id, row.Name, runnerId, new VpsSize(row.Size, row.Cpus, row.MemoryMib, row.DiskGib),
            row.Status, row.JobId is not null, online, row.Error,
            metrics?.MemUsedBytes, metrics?.MemTotalBytes, metrics?.DiskUsedBytes, metrics?.DiskTotalBytes, metrics?.CpuCount);
    }

    private Task<string?> GuestIdAsync(VpsRow row, CancellationToken ct) => db.EnrollmentTokens
        .Where(x => x.Id == row.EnrollmentId).Select(x => x.RunnerId).SingleAsync(ct);

    private VpsSize[] Sizes(VpsPlan? plan) => plan is { Slots: > 0 }
        ? Options.Sizes.Where(s => s.Valid && plan.Sizes.Contains(s.Id)).ToArray() : [];

    private static bool Fits(VpsHost host, List<VpsRow> rows, VpsSize size)
    {
        var assigned = rows.Where(r => r.HostId == host.RunnerId).ToArray();
        return assigned.Length < host.Slots && assigned.Sum(r => r.Cpus) + size.Cpus <= host.Cpus
            && assigned.Sum(r => r.MemoryMib) + size.MemoryMib <= host.MemoryMib
            && assigned.Sum(r => r.DiskGib) + size.DiskGib <= host.DiskGib;
    }

    private async Task<IDbContextTransaction> LockAsync(CancellationToken ct)
    {
        var transaction = await db.Database.BeginTransactionAsync(ct);
        try
        {
            // Capacity is shared across tenants. Lock allocation and state changes until their jobs are committed.
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(1238402304)", ct);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    private async Task<Subject> CallerAsync(CancellationToken ct) =>
        Subject.ForUser((await tenant.GetAsync(ct)).TenantId, user.UserId);

}
