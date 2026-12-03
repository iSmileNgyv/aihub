using System.Net;
using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.Modules.Agents.Tests;

[Collection(SharedApiHost.Name)]
public sealed class DefaultAgentTests(AiHubApiFactory factory)
{
    private const string Agents = "/api/v1/agents";
    private const string Accounts = "/api/v1/model-accounts";

    private static async Task<JsonElement[]> ListAsync(Workspace workspace) =>
        (await workspace.Owner.GetAsync(Agents, workspace.TenantId)).Body.GetProperty("items").EnumerateArray().ToArray();

    private static Task<(HttpStatusCode Status, JsonElement Body)> AddAccountAsync(Workspace workspace, string provider, string credential) =>
        workspace.Owner.CallAsync(HttpMethod.Post, Accounts, new { provider, label = "Mine", credential }, workspace.TenantId);

    [Fact]
    public async Task Adding_an_account_creates_one_default_agent_per_provider()
    {
        var workspace = await Workspace.CreateAsync(factory);
        Assert.Empty(await ListAsync(workspace));

        Assert.Equal(HttpStatusCode.Created, (await AddAccountAsync(workspace, "claude-code", "sk-ant-oat-test")).Status);
        var agent = Assert.Single(await ListAsync(workspace));
        Assert.Equal("Claude Code", agent.GetProperty("name").GetString());
        Assert.Equal("claude-code", agent.GetProperty("engine").GetProperty("provider").GetString());
        Assert.Equal("cli", agent.GetProperty("engine").GetProperty("kind").GetString());
        Assert.False(string.IsNullOrEmpty(agent.GetProperty("engine").GetProperty("model").GetString()));

        Assert.Equal(HttpStatusCode.Created, (await AddAccountAsync(workspace, "claude-code", "sk-ant-oat-second")).Status);
        Assert.Single(await ListAsync(workspace));

        Assert.Equal(HttpStatusCode.Created, (await AddAccountAsync(workspace, "codex", "sk-codex-key")).Status);
        Assert.Equal(["Claude Code", "Codex"], (await ListAsync(workspace)).Select(x => x.GetProperty("name").GetString()!).Order().ToArray());
    }

    [Fact]
    public async Task Existing_accounts_get_a_default_agent_by_backfill_and_lazily_on_first_use()
    {
        var workspace = await Workspace.CreateAsync(factory);
        Assert.Equal(HttpStatusCode.Created, (await AddAccountAsync(workspace, "claude-code", "sk-ant-oat-test")).Status);
        var created = Assert.Single(await ListAsync(workspace));

        async Task ArchiveAsync(string id) =>
            Assert.Equal(HttpStatusCode.NoContent, (await workspace.Owner.CallAsync(HttpMethod.Delete, $"{Agents}/{id}", tenantId: workspace.TenantId)).Status);

        // Backfill: an account that predates default agents.
        await ArchiveAsync(created.GetProperty("id").GetString()!);
        Assert.Empty(await ListAsync(workspace));
        await new AgentsModule().MigrateAsync(factory.Services, CancellationToken.None);
        var backfilled = Assert.Single(await ListAsync(workspace));
        Assert.Equal("Claude Code", backfilled.GetProperty("name").GetString());
        await new AgentsModule().MigrateAsync(factory.Services, CancellationToken.None);
        Assert.Single(await ListAsync(workspace));

        // Lazy: the first feature that needs an agent (AI setup, tasks) creates it instead of failing.
        await ArchiveAsync(backfilled.GetProperty("id").GetString()!);
        await using var scope = factory.Services.CreateAsyncScope();
        var directory = scope.ServiceProvider.GetRequiredService<IAgentDirectory>();
        var id = await directory.DefaultAgentIdAsync(Subject.ForUser(workspace.TenantId, workspace.Owner.Subject), CancellationToken.None);
        Assert.NotNull(id);
        Assert.Single(await ListAsync(workspace));
    }

    [Fact]
    public async Task Without_any_account_there_is_no_default_agent()
    {
        var workspace = await Workspace.CreateAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var directory = scope.ServiceProvider.GetRequiredService<IAgentDirectory>();
        Assert.Null(await directory.DefaultAgentIdAsync(Subject.ForUser(workspace.TenantId, workspace.Owner.Subject), CancellationToken.None));
    }
}
