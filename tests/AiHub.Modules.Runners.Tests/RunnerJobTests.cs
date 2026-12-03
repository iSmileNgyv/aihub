using System.Net;
using System.Text.Json;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Runners.Features.Vps;
using AiHub.Modules.Runners.Gateway;
using AiHub.Modules.Projects.Contracts;
using AiHub.BuildingBlocks.Ids;
using Microsoft.Extensions.Options;
using AiHub.Modules.Runners.Persistence;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.Modules.Runners.Tests;

[Collection(SharedApiHost.Name)]
public sealed class RunnerJobTests(AiHubApiFactory factory)
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private async Task<RunnerJob> DispatchAsync(FakeRunner runner, string tool = "fs.tree", string input = """{"worktree_id":"w","path":".","n":1.0,"z":"é"}""")
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IRunnerJobDispatcher>()
            .DispatchAsync(new RunnerJobRequest(runner.TenantId, runner.RunnerId, tool, Json(input)), CancellationToken.None);
    }

    private async Task<RunnerJob?> GetAsync(FakeRunner runner, string jobId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IRunnerJobDispatcher>().GetAsync(runner.TenantId, jobId, CancellationToken.None);
    }

    [Fact]
    public async Task Platform_station_executes_for_another_tenant_but_jobs_remain_tenant_scoped()
    {
        var operatorWorkspace = await Workspace.CreateAsync(factory);
        var customer = await Workspace.CreateAsync(factory);
        await using var station = await FakeRunner.EnrollAsync(factory, operatorWorkspace.Owner, operatorWorkspace.TenantId);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<RunnersDbContext>();
        var options = Options.Create(new VpsOptions { PlatformRunnerIds = [station.RunnerId] });
        await RunnerScope.AssignPlatformOwnershipAsync(db, options.Value.PlatformRunnerIds, default);
        await station.ConnectAsync();
        Assert.Equal(PlatformStationScope.OwnerId, await db.Runners.Where(row => row.Id == station.RunnerId)
            .Select(row => row.TenantId).SingleAsync());
        Assert.Equal(PlatformStationScope.OwnerId, await db.EnrollmentTokens.Where(row => row.RunnerId == station.RunnerId)
            .Select(row => row.TenantId).SingleAsync());
        var connections = services.GetRequiredService<RunnerConnections>();
        var projects = services.GetRequiredService<IProjectDirectory>();
        var directory = new RunnerDirectory(db, connections, options, projects);
        Assert.Contains(await directory.ListAsync(customer.TenantId, default),
            row => row.Id == station.RunnerId && row.Online && row.PlatformManaged);
        Assert.DoesNotContain(await new RunnerDirectory(db, connections, Options.Create(new VpsOptions()), projects)
            .ListAsync(customer.TenantId, default), row => row.Id == station.RunnerId);

        var dispatcher = new RunnerJobDispatcher(db, services.GetRequiredService<JobAssigner>(),
            services.GetRequiredService<JobSecrets>(), connections, services.GetRequiredService<IPrefixedIdGenerator>(),
            services.GetRequiredService<IOptions<RunnerOptions>>(), services.GetRequiredService<TimeProvider>(),
            projects, new RunnerAccess(db, projects, options));
        var job = await dispatcher.DispatchAsync(new(customer.TenantId, station.RunnerId, "fs.tree", Json("""{"worktree_id":"w"}""")), default);
        Assert.Equal(job.Id, (await station.ReceiveTypeAsync("job.assign")).GetProperty("job_id").GetString());
        Assert.Null(await dispatcher.GetAsync(operatorWorkspace.TenantId, job.Id, default));
        Assert.NotNull(await dispatcher.GetAsync(customer.TenantId, job.Id, default));
        var (status, _) = await customer.Owner.CallAsync(HttpMethod.Post, "/api/v1/runner-jobs",
            new { runner_id = station.RunnerId, tool = "exec.run", input = new { } }, customer.TenantId);
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task Job_is_signed_assigned_acked_and_completed()
    {
        var workspace = await Workspace.CreateAsync(factory);
        await using var runner = await FakeRunner.EnrollAsync(factory, workspace.Owner, workspace.TenantId);
        await runner.ConnectAsync();

        var job = await DispatchAsync(runner);
        Assert.Equal(RunnerJobStatus.Assigned, job.Status);
        var assign = await runner.ReceiveTypeAsync("job.assign");
        Assert.Equal(job.Id, assign.GetProperty("job_id").GetString());
        Assert.Equal(1, assign.GetProperty("attempt").GetInt32());
        Assert.True(runner.VerifyAssignment(assign), "job.assign signature must verify with the hub signing key");

        await runner.SendAsync(new { type = "job.accept", job_id = job.Id, attempt = 1 });
        for (var seq = 1; seq <= 2; seq++)
        {
            await runner.SendAsync(new { type = "job.event", job_id = job.Id, attempt = 1, seq, at = DateTimeOffset.UtcNow, kind = "log", stream = "stdout", text = $"line {seq}" });
            var ack = await runner.ReceiveTypeAsync("ack");
            Assert.Equal(seq, ack.GetProperty("seq").GetInt64());
        }

        await runner.SendAsync(new { type = "job.result", job_id = job.Id, attempt = 1, seq = 3, status = "succeeded", output = new { entries = new[] { "a" } } });
        Assert.Equal(3, (await runner.ReceiveTypeAsync("ack")).GetProperty("seq").GetInt64());

        await using var scope = factory.Services.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRunnerJobDispatcher>();
        var done = await dispatcher.WaitAsync(runner.TenantId, job.Id, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(RunnerJobStatus.Succeeded, done.Status);
        Assert.Equal("a", done.Output!.Value.GetProperty("entries")[0].GetString());
        var events = await dispatcher.GetEventsAsync(runner.TenantId, job.Id, 0, CancellationToken.None);
        Assert.Equal([1L, 2L, 3L], events.Select(x => x.Seq).ToArray());
        Assert.Equal("job.result", events[^1].Type);
    }

    [Fact]
    public async Task Offline_runner_gets_the_queued_job_on_connect_and_failed_result_is_reported()
    {
        var workspace = await Workspace.CreateAsync(factory);
        await using var runner = await FakeRunner.EnrollAsync(factory, workspace.Owner, workspace.TenantId);

        var job = await DispatchAsync(runner, "exec.run", """{"worktree_id":"w","command":"false"}""");
        Assert.Equal(RunnerJobStatus.Queued, job.Status);

        await runner.ConnectAsync();
        var assign = await runner.ReceiveTypeAsync("job.assign");
        Assert.Equal(job.Id, assign.GetProperty("job_id").GetString());
        await runner.SendAsync(new { type = "job.accept", job_id = job.Id, attempt = 1 });
        await runner.SendAsync(new
        {
            type = "job.result", job_id = job.Id, attempt = 1, seq = 1, status = "failed",
            error = new { code = "invalid_input", message = "nope", retryable = false },
        });
        await runner.ReceiveTypeAsync("ack");

        await RunnerApiTests.Eventually(async () => (await GetAsync(runner, job.Id))!.Status == RunnerJobStatus.Failed);
        var failed = await GetAsync(runner, job.Id);
        Assert.Equal("invalid_input", failed!.Error!.Code);
    }

    [Fact]
    public async Task Reconnect_reports_acked_seq_and_duplicate_events_are_dropped()
    {
        var workspace = await Workspace.CreateAsync(factory);
        await using var runner = await FakeRunner.EnrollAsync(factory, workspace.Owner, workspace.TenantId);
        await runner.ConnectAsync();
        var job = await DispatchAsync(runner);
        await runner.ReceiveTypeAsync("job.assign");
        await runner.SendAsync(new { type = "job.accept", job_id = job.Id, attempt = 1 });
        foreach (var seq in new[] { 1, 2 })
        {
            await runner.SendAsync(new { type = "job.event", job_id = job.Id, attempt = 1, seq, at = DateTimeOffset.UtcNow, kind = "log", stream = "stdout", text = "x" });
            await runner.ReceiveTypeAsync("ack");
        }

        // Network drop, then the runner reconnects: ready lists the lease and the cumulative ack.
        await runner.DropAsync();
        var ready = await runner.ConnectAsync();
        Assert.Equal("ready", ready.GetProperty("type").GetString());
        Assert.Equal(job.Id, ready.GetProperty("leases")[0].GetProperty("job_id").GetString());
        var acked = ready.GetProperty("acked")[0];
        Assert.Equal(job.Id, acked.GetProperty("job_id").GetString());
        Assert.Equal(2, acked.GetProperty("seq").GetInt64());

        // The runner re-sends seq 2 (it never saw the ack) and the new seq 3: the duplicate is acked but stored once.
        foreach (var seq in new[] { 2, 3 })
        {
            await runner.SendAsync(new { type = "job.event", job_id = job.Id, attempt = 1, seq, at = DateTimeOffset.UtcNow, kind = "log", stream = "stdout", text = "x" });
            Assert.Equal(seq, (await runner.ReceiveTypeAsync("ack")).GetProperty("seq").GetInt64());
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RunnersDbContext>();
        Assert.Equal(3, await db.JobEvents.CountAsync(x => x.JobId == job.Id));
    }

    [Fact]
    public async Task Stale_attempt_gets_revoked_and_a_second_connection_replaces_the_first()
    {
        var workspace = await Workspace.CreateAsync(factory);
        await using var runner = await FakeRunner.EnrollAsync(factory, workspace.Owner, workspace.TenantId);
        await runner.ConnectAsync();
        var job = await DispatchAsync(runner);
        await runner.ReceiveTypeAsync("job.assign");

        await runner.SendAsync(new { type = "job.event", job_id = job.Id, attempt = 9, seq = 1, at = DateTimeOffset.UtcNow, kind = "log", stream = "stdout", text = "x" });
        var revoked = await runner.ReceiveTypeAsync("job.revoked");
        Assert.Equal(9, revoked.GetProperty("attempt").GetInt32());

        await using var twin = new FakeRunner(factory) { Capabilities = runner.Capabilities };
        twin.CopyIdentity(runner);
        Assert.Equal("ready", (await twin.ConnectAsync()).GetProperty("type").GetString());
        Assert.Equal(4409, (await runner.ReceiveTypeAsync("__close")).GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Cancel_sends_job_cancel_and_dev_endpoint_runs_a_job_for_owners_only()
    {
        var workspace = await Workspace.CreateAsync(factory);
        await using var runner = await FakeRunner.EnrollAsync(factory, workspace.Owner, workspace.TenantId);
        await runner.ConnectAsync();

        var created = await workspace.Owner.CallAsync(HttpMethod.Post, "/api/v1/runner-jobs",
            new { runner_id = runner.RunnerId, tool = "fs.tree", input = new { worktree_id = "w", path = "." } }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var jobId = created.Body.GetProperty("job").GetProperty("id").GetString()!;
        await runner.ReceiveTypeAsync("job.assign");

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IRunnerJobDispatcher>()
                .CancelAsync(runner.TenantId, jobId, "user", CancellationToken.None);
        }

        var cancel = await runner.ReceiveTypeAsync("job.cancel");
        Assert.Equal(jobId, cancel.GetProperty("job_id").GetString());
        await runner.SendAsync(new { type = "job.result", job_id = jobId, attempt = 1, seq = 1, status = "cancelled" });
        await runner.ReceiveTypeAsync("ack");

        var read = await workspace.Owner.GetAsync($"/api/v1/runner-jobs/{jobId}?wait_s=5", workspace.TenantId);
        Assert.Equal("cancelled", read.Body.GetProperty("job").GetProperty("status").GetString());

        var admin = await workspace.AddMemberAsync("member");
        var denied = await admin.CallAsync(HttpMethod.Post, "/api/v1/runner-jobs",
            new { runner_id = runner.RunnerId, tool = "fs.tree", input = new { } }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Forbidden, denied.Status);
    }

    [Fact]
    public async Task Retryable_failure_requeues_with_next_attempt_on_supervisor_tick()
    {
        var workspace = await Workspace.CreateAsync(factory);
        await using var runner = await FakeRunner.EnrollAsync(factory, workspace.Owner, workspace.TenantId);
        await runner.ConnectAsync();
        var job = await DispatchAsync(runner);
        await runner.ReceiveTypeAsync("job.assign");
        await runner.SendAsync(new { type = "job.accept", job_id = job.Id, attempt = 1 });
        await runner.SendAsync(new
        {
            type = "job.result", job_id = job.Id, attempt = 1, seq = 1, status = "failed",
            error = new { code = "flaky", message = "try again", retryable = true },
        });
        await runner.ReceiveTypeAsync("ack");

        // Backoff is 1 s for the second attempt; the supervisor (5 s tick) re-sends it as attempt 2.
        var again = await runner.ReceiveTypeAsync("job.assign");
        Assert.Equal(2, again.GetProperty("attempt").GetInt32());
        Assert.True(runner.VerifyAssignment(again));
    }
}
