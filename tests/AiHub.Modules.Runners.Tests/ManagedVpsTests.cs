using System.Net;
using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Runners.Features.Vps;
using AiHub.Modules.Runners.Gateway;
using AiHub.Modules.Runners.Persistence;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Runners.Tests;

[Collection(SharedApiHost.Name)]
public sealed class ManagedVpsTests(AiHubApiFactory factory)
{
    private static readonly string[] GuestCapabilities = ["exec.run", "fs.server_read", "fs.server_write", "runtime.archive.sync"];
    private static readonly string[] Sizes = ["small"];

    [Fact]
    public async Task Provisions_pinned_guest_routes_command_and_revokes_on_delete()
    {
        const string project = "prj_fixture";
        var customer = await Workspace.CreateAsync(factory);
        var other = await Workspace.CreateAsync(factory);
        var @operator = await Workspace.CreateAsync(factory);
        var tenant = customer.TenantId;
        var admin = new TestUser(factory, AiHubApiFactory.PlatformAdminSubject);
        var (issued, enrollment) = await admin.CallAsync(HttpMethod.Post, "/api/v1/runners/enrollments",
            new { kind = "vps_host" }, @operator.TenantId);
        Assert.Equal(HttpStatusCode.Created, issued);
        await using var host = await FakeRunner.EnrollWithTokenAsync(factory,
            enrollment.GetProperty("enroll_token").GetString()!, "vps_host", VpsTools.HostOperations.ToArray());
        Assert.Equal("ready", (await host.ConnectAsync()).GetProperty("type").GetString());
        await using var platform = await FakeRunner.EnrollAsync(factory, customer.Owner, tenant);

        var options = Options.Create(new VpsOptions
        {
            HubUrl = "https://hub.example",
            StationUrl = "https://download.example/station",
            StationSha256 = new string('a', 64),
            PlatformRunnerIds = [platform.RunnerId],
            Hosts = [new VpsHost(@operator.TenantId, host.RunnerId, 1, 2, 2048, 25)],
            Sizes = [new VpsSize("small", 1, 1024, 20)],
            Tenants = { [tenant] = new VpsPlan(1, Sizes) },
        });
        var ct = CancellationToken.None;
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var dispatcher = services.GetRequiredService<IRunnerJobDispatcher>();
        var db = services.GetRequiredService<RunnersDbContext>();
        var connections = services.GetRequiredService<RunnerConnections>();
        var directory = new FixtureProject(project, platform.RunnerId);
        VpsHandler For(Workspace workspace) => new(db, new FixedTenant(workspace.TenantId), new FixedUser(workspace.Owner.Subject),
            dispatcher, connections,
            services.GetRequiredService<IPrefixedIdGenerator>(), options, TimeProvider.System);
        var handler = For(customer);
        var created = await handler.CreateAsync(new VpsInput("tabus", "small"), ct);
        directory.VpsId = created.Id;
        Assert.Equal("tabus", created.Name);
        Assert.True(created.Busy);
        Assert.Equal("provisioning", created.Status);
        Assert.Null(created.CpuCount);
        await Assert.ThrowsAsync<ProblemException>(() => For(other).ActAsync(created.Id, new VpsAction("delete"), ct));
        await Assert.ThrowsAsync<ProblemException>(() => handler.CreateAsync(new VpsInput("another", "small"), ct));
        var create = await host.ReceiveTypeAsync("job.assign");
        Assert.True(host.VerifyAssignment(create));
        Assert.Equal("vps.create", create.GetProperty("tool").GetString());
        var userData = create.GetProperty("secrets").GetProperty("user_data").GetString();
        Assert.StartsWith("#cloud-config\n", userData, StringComparison.Ordinal);
        Assert.Contains("docker.io", userData, StringComparison.Ordinal);
        Assert.False(create.GetProperty("input").TryGetProperty("user_data", out _));
        var token = create.GetProperty("secrets").GetProperty("enroll_token").GetString()!;
        await using var guest = await FakeRunner.EnrollWithTokenAsync(factory, token, "vps_hand", GuestCapabilities);
        await guest.ConnectAsync();
        await FinishAsync(host, create, new { status = "running" });

        // Use a new scope, as an independent API request would.
        await using var relayScope = factory.Services.CreateAsyncScope();
        var relayServices = relayScope.ServiceProvider;
        var relayDb = relayServices.GetRequiredService<RunnersDbContext>();
        var relayDispatcher = relayServices.GetRequiredService<IRunnerJobDispatcher>();
        await relayServices.GetRequiredService<VpsHandler>().ReconcileAsync(ct);
        await guest.SendAsync(new { type = "ping", load = new { running = 0, cpu = 0.1, cpu_count = 8, mem = 0.25, disk_free = 123456 } });
        await guest.ReceiveTypeAsync("pong");
        db.ChangeTracker.Clear();
        var measured = Assert.Single((await handler.ListAsync(ct)).Instances);
        Assert.Equal(8, measured.CpuCount);
        Assert.Equal(1, measured.Size.Cpus);
        await guest.SendAsync(new { type = "ping", load = new { running = 0, cpu = 0.1, mem = 0.25, disk_free = 123456 } });
        await guest.ReceiveTypeAsync("pong");
        Assert.Null(Assert.Single((await handler.ListAsync(ct)).Instances).CpuCount);
        var tools = new ManagedVpsTools(relayDb, connections, options, relayDispatcher, directory);
        Assert.Equal(new ManagedVpsTarget(guest.RunnerId, true, true), await tools.FindAsync(tenant, project, platform.RunnerId, ct));
        Assert.Equal(new ManagedVpsTarget(guest.RunnerId, true, true), await tools.FindAsync(tenant, "prj_second", platform.RunnerId, ct));
        Assert.False(await tools.IsSelectableAsync(other.TenantId, created.Id, ct));
        var command = JsonSerializer.SerializeToElement(new { command = "printf fixture", timeout_s = 10 });
        await Assert.ThrowsAsync<ProblemException>(() => tools.ScheduleAsync(other.TenantId, project, guest.RunnerId,
            platform.RunnerId, "task_fixture", "request", VpsTools.Exec, command, ct));
        await Assert.ThrowsAsync<ProblemException>(() => tools.ScheduleAsync(tenant, project, host.RunnerId,
            platform.RunnerId, "task_fixture", "request", VpsTools.Exec, command, ct));
        await Assert.ThrowsAsync<ProblemException>(() => relayDispatcher.DispatchAsync(
            new RunnerJobRequest(tenant, guest.RunnerId, "agent.cli", command), ct));
        var jobId = await tools.ScheduleAsync(tenant, project, guest.RunnerId, platform.RunnerId,
            "task_fixture", "request", VpsTools.Exec, command, ct);
        Assert.Equal(jobId, await tools.ScheduleAsync(tenant, project, guest.RunnerId, platform.RunnerId,
            "task_fixture", "request", VpsTools.Exec, command, ct));
        var execute = await guest.ReceiveTypeAsync("job.assign");
        Assert.True(guest.VerifyAssignment(execute));
        Assert.Equal("exec.run", execute.GetProperty("tool").GetString());
        Assert.Equal("printf fixture", execute.GetProperty("input").GetProperty("command").GetString());
        Assert.False(execute.TryGetProperty("secrets", out _));
        await FinishAsync(guest, execute, new { stdout_tail = new[] { "fixture" } });
        var result = await relayDispatcher.WaitAsync(tenant, jobId, TimeSpan.FromSeconds(3), ct);
        Assert.Equal("fixture", result.Output?.GetProperty("stdout_tail")[0].GetString());

        const string registered = project + "-tsk_01M8P7BGNGJDNHFJQYD58E4QCK";
        directory.TaskWorktree = registered;
        var managed = new RunnerJobDispatcher(relayDb, relayServices.GetRequiredService<JobAssigner>(),
            relayServices.GetRequiredService<JobSecrets>(), connections, services.GetRequiredService<IPrefixedIdGenerator>(),
            relayServices.GetRequiredService<IOptions<RunnerOptions>>(), TimeProvider.System, directory,
            relayServices.GetRequiredService<RunnerAccess>());
        RunnerJobRequest Sync(string worktree) => new(tenant, guest.RunnerId, "runtime.archive.sync",
            JsonSerializer.SerializeToElement(new { worktree_id = worktree }), Pinned: true, ManagedProjectId: project);
        foreach (var denied in new[] { project + "-task_01M8P7BGNGJDNHFJQYD58E4QCK",
            project + "-tsk_01M8P7BGNGJDNHFJQYD58E4QCM", "prj_other-tsk_01M8P7BGNGJDNHFJQYD58E4QCK" })
        {
            var error = await Assert.ThrowsAsync<ProblemException>(() => managed.DispatchAsync(Sync(denied), ct));
            Assert.Equal("runner_tool_unavailable", error.Code);
        }
        var sync = await managed.DispatchAsync(Sync(registered), ct);
        var assignment = await guest.ReceiveTypeAsync("job.assign");
        Assert.Equal(sync.Id, assignment.GetProperty("job_id").GetString());
        await FinishAsync(guest, assignment, new { });

        db.ChangeTracker.Clear();
        await handler.ActAsync(created.Id, new VpsAction("delete"), ct);
        var delete = await host.ReceiveTypeAsync("job.assign");
        Assert.Equal("vps.delete", delete.GetProperty("tool").GetString());
        await FinishAsync(host, delete, new { status = "missing" });
        Assert.Empty((await handler.ListAsync(ct)).Instances);
        Assert.Equal(RunnerProtocol.CloseCode.Unauthorized, (await guest.ReceiveTypeAsync("__close")).GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Tenant_owner_cannot_issue_host_or_hand_enrollment_tokens()
    {
        var tenant = await Workspace.CreateAsync(factory);
        var host = await tenant.Owner.CallAsync(HttpMethod.Post, "/api/v1/runners/enrollments", new { kind = "vps_host" }, tenant.TenantId);
        var hand = await tenant.Owner.CallAsync(HttpMethod.Post, "/api/v1/runners/enrollments", new { kind = "vps_hand" }, tenant.TenantId);
        Assert.Equal(HttpStatusCode.Forbidden, host.Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, hand.Status);
    }

    private static async Task FinishAsync(FakeRunner runner, JsonElement assignment, object output)
    {
        var jobId = assignment.GetProperty("job_id").GetString();
        var attempt = assignment.GetProperty("attempt").GetInt32();
        await runner.SendAsync(new { type = "job.accept", job_id = jobId, attempt });
        await runner.SendAsync(new { type = "job.result", job_id = jobId, attempt, seq = 1, status = "succeeded", output });
        await runner.ReceiveTypeAsync("ack");
    }

    private sealed class FixtureProject(string id, string runner) : IProjectDirectory
    {
        public string? VpsId { get; set; }
        public string? TaskWorktree { get; set; }

        public Task<bool> OwnsTaskWorktreeAsync(string tenantId, string projectId, string worktreeId, CancellationToken ct) =>
            Task.FromResult(projectId == id && worktreeId == TaskWorktree);

        public Task<ProjectExecutionInfo?> GetAsync(string tenantId, string projectId, CancellationToken cancellationToken) =>
            Task.FromResult<ProjectExecutionInfo?>(projectId == id || projectId == "prj_second" ? new(projectId, "Fixture", runner, projectId, "git", true, VpsId) : null);

        public Task<IReadOnlyList<ProjectExecutionInfo>> ListByRunnerAsync(string tenantId, string runnerId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProjectExecutionInfo>>([]);
    }

    private sealed record FixedTenant(string TenantId) : ICurrentTenant
    {
        public Task<TenantContext> GetAsync(CancellationToken cancellationToken) => Task.FromResult(new TenantContext(TenantId, false));
    }

    private sealed record FixedUser(string UserId) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public bool IsPlatformAdmin => false;
        public bool EmailVerified => true;
        public string? Email => null;
        public string? Name => null;
        public string? Locale => null;
    }
}
