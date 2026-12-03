using System.Net;
using System.Text.Json;
using AiHub.BuildingBlocks.Ids;
using AiHub.Host.Administration;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AiHub.Modules.Projects.Tests;

[Collection(SharedApiHost.Name)]
public sealed class ProjectTenantTransferTests(AiHubApiFactory factory)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Dry_run_lists_moved_rows_and_apply_moves_default_agent_with_audit(bool platform, bool platformScoped)
    {
        const string agents = "/api/v1/agents";
        var owner = new TestUser(factory, AiHubApiFactory.PlatformAdminSubject);
        var source = await owner.CreateTenantAsync("Source");
        var ids = factory.Services.GetRequiredService<IPrefixedIdGenerator>();
        var destination = ids.Create("ten");
        var project = ids.Create("prj");
        var runner = ids.Create("rnr");
        var resource = ids.Create("res");
        var audit = ids.Create("aud");
        var dataSource = factory.Services.GetRequiredService<NpgsqlDataSource>();

        async Task<string> CreateAccountAsync(string provider, string credential)
        {
            var (status, body) = await owner.CallAsync(HttpMethod.Post, "/api/v1/model-accounts",
                new { provider, label = provider, credential }, source);
            Assert.Equal(HttpStatusCode.Created, status);
            return Id(body);
        }

        var account = await CreateAccountAsync("claude-code", "sk-ant-oat-test");
        await CreateAccountAsync("codex", "sk-codex-key");
        var (_, agentList) = await owner.GetAsync(agents, source);
        var defaults = agentList.GetProperty("items").EnumerateArray().ToArray();
        var defaultAgent = Assert.Single(defaults, agent => agent.GetProperty("name").GetString() == "Claude Code");
        Assert.False(defaultAgent.GetProperty("engine").TryGetProperty("account_id", out _));
        var defaultId = Id(defaultAgent);
        var otherDefaultId = Id(Assert.Single(defaults, agent => agent.GetProperty("name").GetString() == "Codex"));

        async Task<string> CreateAgentAsync(string name, string? accountId)
        {
            var (status, body) = await owner.CallAsync(HttpMethod.Post, agents, new
            {
                name, instructions = "", engine = new { kind = "cli", provider = "claude-code", model = "example-model", account_id = accountId },
            }, source);
            Assert.Equal(HttpStatusCode.Created, status);
            return Id(body);
        }

        var pinnedId = await CreateAgentAsync("Pinned", account);
        var customId = await CreateAgentAsync("Custom", null);
        var originalRunnerOwner = platformScoped ? PlatformStationScope.OwnerId : source;
        await using (var seed = dataSource.CreateCommand("""
            INSERT INTO runners.runners (id, tenant_id, name, kind, version, public_key, capabilities_json, host_os, host_arch, created_at)
            VALUES (@runner, @runnerOwner, 'Test', 'station', '1', 'test', '[]', 'linux', 'arm64', now());
            INSERT INTO projects.projects (id, tenant_id, name, engine, runner_id, source_kind, status, profile_status, attempts, port, runtime_state, created_at)
            VALUES (@project, @source, 'Test', 'git', @runner, 'git', 'ready', 'confirmed', 0, 4200, 'stopped', now());
            INSERT INTO resources.resources ("TenantId", "Id", "ProjectId", "Name", "Type", "Folder", "Tags", "Latest")
            VALUES (@source, @resource, @project, 'Test', 'text', '', '{}', 2);
            INSERT INTO resources.versions ("TenantId", "ResourceId", "Version", "CreatedAt", "Status", "EstimatedTokens")
            VALUES (@source, @resource, 1, now(), 0, 0), (@source, @resource, 2, now(), 0, 0);
            INSERT INTO tenancy.platform_audit_log (id, at, user_id, tenant_id, action, resource, method, path, trace_id)
            VALUES (@audit, now(), @actor, @source, 'test.audit', 'agent:' || @agent, 'POST', '/test', @audit);
            """))
        {
            seed.Parameters.AddWithValue("runner", runner);
            seed.Parameters.AddWithValue("runnerOwner", originalRunnerOwner);
            seed.Parameters.AddWithValue("source", source);
            seed.Parameters.AddWithValue("project", project);
            seed.Parameters.AddWithValue("resource", resource);
            seed.Parameters.AddWithValue("audit", audit);
            seed.Parameters.AddWithValue("actor", owner.Subject);
            seed.Parameters.AddWithValue("agent", defaultId);
            await seed.ExecuteNonQueryAsync();
        }

        using var keyRing = new TemporaryKeyRing(factory.Services.GetRequiredService<IConfiguration>());
        if (platform) keyRing.SetPlatformRunner(runner);
        var args = new[] { "transfer-project", source, destination, "Destination", project, account, "-", "-", "-" };
        var dryRun = await RunCommandAsync(args);
        Assert.True(dryRun.Code == 0, dryRun.Error);
        Assert.Contains($"agents.agents: [\"{defaultId}\"]", dryRun.Output, StringComparison.Ordinal);
        Assert.Contains($"agents.agents: [\"{pinnedId}\"]", dryRun.Output, StringComparison.Ordinal);
        Assert.Contains($"models.model_accounts: [\"{account}\"]", dryRun.Output, StringComparison.Ordinal);
        if (platform)
            Assert.DoesNotContain($"runners.runners: [\"{runner}\"]", dryRun.Output, StringComparison.Ordinal);
        else
            Assert.Contains($"runners.runners: [\"{runner}\"]", dryRun.Output, StringComparison.Ordinal);
        Assert.Contains($"projects.projects: [\"{project}\"]", dryRun.Output, StringComparison.Ordinal);
        Assert.Contains($"tenancy.platform_audit_log: [\"{audit}\"]", dryRun.Output, StringComparison.Ordinal);
        Assert.Contains($"resources.resources: [\"{source}\", \"{resource}\"]", dryRun.Output, StringComparison.Ordinal);
        Assert.Contains($"resources.versions: [\"{source}\", \"{resource}\", 1]", dryRun.Output, StringComparison.Ordinal);
        Assert.Contains($"resources.versions: [\"{source}\", \"{resource}\", 2]", dryRun.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(customId, dryRun.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(otherDefaultId, dryRun.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-ant-oat-test", dryRun.Output, StringComparison.Ordinal);
        Assert.Equal(source, await TenantOfAsync("agents.agents", defaultId));
        Assert.Equal(source, await TenantOfAsync("tenancy.platform_audit_log", audit));

        var apply = await RunCommandAsync([.. args, "--apply"]);
        Assert.True(apply.Code == 0, apply.Error);
        Assert.Equal(platform ? originalRunnerOwner : destination, await TenantOfAsync("runners.runners", runner));
        Assert.Equal(destination, await TenantOfAsync("agents.agents", defaultId));
        Assert.Equal(destination, await TenantOfAsync("agents.agents", pinnedId));
        Assert.Equal(destination, await TenantOfAsync("tenancy.platform_audit_log", audit));
        Assert.Equal(source, await TenantOfAsync("agents.agents", customId));
        Assert.Equal(source, await TenantOfAsync("agents.agents", otherDefaultId));

        async Task<string?> TenantOfAsync(string table, string id)
        {
            await using var query = dataSource.CreateCommand($"SELECT tenant_id FROM {table} WHERE id = $1");
            query.Parameters.AddWithValue(id);
            return (string?)await query.ExecuteScalarAsync();
        }
    }

    private static string Id(JsonElement body) => body.GetProperty("id").GetString()!;

    private async Task<(int Code, string Output, string Error)> RunCommandAsync(string[] args)
    {
        const string actorVariable = "AIHUB_ADMIN_ACTOR";
        var previousActor = Environment.GetEnvironmentVariable(actorVariable);
        var previousOutput = Console.Out;
        var previousError = Console.Error;
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            Environment.SetEnvironmentVariable(actorVariable, AiHubApiFactory.PlatformAdminSubject);
            Console.SetOut(output);
            Console.SetError(error);
            var code = await PlatformAdminCommand.RunAsync(factory.Services, args, CancellationToken.None);
            return (code, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(previousOutput);
            Console.SetError(previousError);
            Environment.SetEnvironmentVariable(actorVariable, previousActor);
        }
    }

    private sealed class TemporaryKeyRing : IDisposable
    {
        private const string Setting = "Models:KeyRingPath";
        private readonly IConfiguration configuration;
        private readonly string? previousPath;
        private const string PlatformSetting = "Vps:PlatformRunnerIds:127";
        private readonly string? previousRunner;
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("aihub-transfer-");

        public TemporaryKeyRing(IConfiguration configuration)
        {
            this.configuration = configuration;
            previousPath = configuration[Setting];
            previousRunner = configuration[PlatformSetting];
            // The test host already uses an ephemeral protector for both the API and the command.
            File.WriteAllText(Path.Combine(directory.FullName, "key-test.xml"), "<key />");
            configuration[Setting] = directory.FullName;
        }

        public void SetPlatformRunner(string runner) => configuration[PlatformSetting] = runner;

        public void Dispose()
        {
            configuration[Setting] = previousPath;
            configuration[PlatformSetting] = previousRunner;
            directory.Delete(recursive: true);
        }
    }
}
