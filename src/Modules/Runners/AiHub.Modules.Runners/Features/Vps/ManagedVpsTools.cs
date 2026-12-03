using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Runners.Gateway;
using AiHub.Modules.Runners.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Runners.Features.Vps;

internal sealed class ManagedVpsTools(RunnersDbContext db, RunnerConnections connections, IOptions<VpsOptions> options,
    IRunnerJobDispatcher dispatcher, IProjectDirectory projects) : IManagedVpsTools
{
    public Task<bool> IsSelectableAsync(string tenantId, string vpsId, CancellationToken ct) =>
        db.Vps.AnyAsync(vps => vps.TenantId == tenantId && vps.Id == vpsId, ct);

    public async Task<ManagedVpsTarget?> FindAsync(string tenantId, string projectId, string platformRunnerId, CancellationToken ct)
    {
        var project = await projects.GetAsync(tenantId, projectId, ct);
        if (project?.VpsId is null)
        {
            return null;
        }

        var binding = await (from vps in db.Vps.AsNoTracking()
            join token in db.EnrollmentTokens on vps.EnrollmentId equals token.Id
            where vps.TenantId == tenantId && vps.Id == project.VpsId
            select new { token.RunnerId, vps.Status, vps.JobId }).SingleOrDefaultAsync(ct);
        if (binding is null)
        {
            return new ManagedVpsTarget(null, false, options.Value.PlatformRunnerIds.Contains(platformRunnerId));
        }

        var metrics = await db.Runners.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == binding.RunnerId && x.RevokedAt == null)
            .Select(x => new { x.MemTotalBytes, x.MemUsedBytes }).SingleOrDefaultAsync(ct);
        return new ManagedVpsTarget(binding.RunnerId,
            binding.Status == "running" && binding.JobId is null && binding.RunnerId is { } runner && metrics is not null && connections.IsOnline(runner),
            options.Value.PlatformRunnerIds.Contains(platformRunnerId), metrics?.MemTotalBytes, metrics?.MemUsedBytes);
    }

    public async Task<string> ScheduleAsync(string tenantId, string projectId, string runnerId, string platformRunnerId,
        string taskId, string requestId, string tool, JsonElement input, CancellationToken ct)
    {
        var target = await FindAsync(tenantId, projectId, platformRunnerId, ct);
        if (target is not { Ready: true, PlatformRunner: true } || target.RunnerId != runnerId)
        {
            throw Problems.Conflict("vps_unavailable", "The project's VPS is unavailable.");
        }

        var (stationTool, payload, timeout) = Translate(tool, input);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{tenantId}\n{taskId}\n{requestId}"));
        var id = "job_" + Convert.ToHexStringLower(hash);
        var job = await dispatcher.GetAsync(tenantId, id, ct) ??
            await dispatcher.DispatchAsync(new RunnerJobRequest(tenantId, runnerId, stationTool, payload,
                taskId, timeout, JobId: id, Pinned: true), ct);
        return job.Id;
    }

    internal static (string Tool, JsonElement Payload, TimeSpan Timeout) Translate(string tool, JsonElement input)
    {
        const string worktree = "main";
        var text = tool == VpsTools.Exec ? Text(input, "command") : Text(input, "file_path");
        if (string.IsNullOrWhiteSpace(text) || text.Length > 32768 || text.Contains('\0'))
        {
            throw InvalidInput();
        }

        if (tool == VpsTools.Exec)
        {
            var seconds = input.TryGetProperty("timeout_s", out var value) && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt32(out var number) ? number : 300;
            if (seconds is < 1 or > 3600)
            {
                throw InvalidInput();
            }
            return ("exec.run", JsonSerializer.SerializeToElement(new { worktree_id = worktree, command = text, timeout_s = seconds }),
                TimeSpan.FromSeconds(seconds + 15));
        }

        var path = text;
        var timeout = TimeSpan.FromSeconds(30);
        return tool switch
        {
            VpsTools.Read => ("fs.server_read", JsonSerializer.SerializeToElement(new { path }), timeout),
            VpsTools.Write when Text(input, "content") is { } content && Encoding.UTF8.GetByteCount(content) <= 65536 =>
                ("fs.server_write", JsonSerializer.SerializeToElement(new { path, content }), timeout),
            _ => throw InvalidInput(),
        };
    }

    private static string? Text(JsonElement input, string key) => input.ValueKind == JsonValueKind.Object &&
        input.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static ProblemException InvalidInput() =>
        Problems.Validation(new Dictionary<string, string[]> { ["input"] = ["Invalid VPS tool input."] });
}
