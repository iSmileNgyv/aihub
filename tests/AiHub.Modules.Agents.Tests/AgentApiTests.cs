using System.Net;
using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Agents.Persistence;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.Modules.Agents.Tests;

[Collection(SharedApiHost.Name)]
public sealed class AgentApiTests(AiHubApiFactory factory)
{
    private const string Agents = "/api/v1/agents";

    private static object Agent(string name, string kind = "cli", string provider = "codex", string? accountId = null) => new
    {
        name,
        instructions = "Follow the workspace instructions.",
        engine = new { kind, provider, model = "example-model", effort = "high", account_id = accountId },
        tools = new[] { "fs.read" },
        skills = new[] { "review" },
        budget = new { max_turns = 5, max_minutes = 10, max_cost = "2.50" },
        approval_policy = new { write = "ask" },
    };

    [Fact]
    public async Task Create_replays_and_lists_agents_with_an_opaque_cursor()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var request = Agent("First");
        var key = Guid.NewGuid().ToString("N");
        var first = await workspace.Owner.CallAsync(HttpMethod.Post, Agents, request, workspace.TenantId, key);
        var replay = await workspace.Owner.CallAsync(HttpMethod.Post, Agents, request, workspace.TenantId, key);
        var mismatch = await workspace.Owner.CallAsync(HttpMethod.Post, Agents, Agent("Other"), workspace.TenantId, key);
        var second = await workspace.Owner.CallAsync(HttpMethod.Post, Agents, Agent("Second"), workspace.TenantId);

        Assert.Equal(HttpStatusCode.Created, first.Status);
        Assert.Equal(HttpStatusCode.Created, replay.Status);
        Assert.Equal(first.Body.GetRawText(), replay.Body.GetRawText());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mismatch.Status);
        Assert.Equal(HttpStatusCode.Created, second.Status);
        Assert.Equal("custom", first.Body.GetProperty("source").GetString());
        Assert.Equal(1, first.Body.GetProperty("version").GetInt32());
        Assert.Equal("2.50", first.Body.GetProperty("budget").GetProperty("max_cost").GetString());

        var page = await workspace.Owner.GetAsync(Agents + "?limit=1", workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, page.Status);
        var firstPageId = page.Body.GetProperty("items").EnumerateArray().Single().GetProperty("id").GetString();
        var cursor = page.Body.GetProperty("next_cursor").GetString();
        Assert.False(string.IsNullOrEmpty(cursor));
        var last = await workspace.Owner.GetAsync(Agents + $"?limit=1&cursor={cursor}", workspace.TenantId);
        var secondPageId = last.Body.GetProperty("items").EnumerateArray().Single().GetProperty("id").GetString();
        Assert.NotEqual(firstPageId, secondPageId);
        Assert.Null(last.Body.GetProperty("next_cursor").GetString());

        var anotherTenant = await workspace.Owner.CreateTenantAsync("Other workspace");
        var crossTenantReplay = await workspace.Owner.CallAsync(HttpMethod.Post, Agents, request, anotherTenant, key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, crossTenantReplay.Status);
        var otherList = await workspace.Owner.GetAsync(Agents, anotherTenant);
        Assert.Empty(otherList.Body.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Replay_rechecks_create_permission_after_role_changes()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var role = await workspace.CreateRoleAsync("Agent creator", AgentPermissions.Create.Code);
        var creator = await workspace.AddMemberAsync(role);
        var input = Agent("Before revocation");
        var key = Guid.NewGuid().ToString("N");
        var created = await creator.CallAsync(HttpMethod.Post, Agents, input, workspace.TenantId, key);
        Assert.Equal(HttpStatusCode.Created, created.Status);

        var changed = await workspace.Owner.CallAsync(HttpMethod.Put, "/api/v1/roles/" + role,
            new { name = "Agent creator", permissions = Array.Empty<string>() }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, changed.Status);
        var denied = await creator.CallAsync(HttpMethod.Post, Agents, input, workspace.TenantId, key);
        Assert.Equal(HttpStatusCode.Forbidden, denied.Status);
    }

    [Fact]
    public async Task Creator_can_update_and_archive_with_immutable_version_history()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var member = await workspace.AddMemberAsync(BuiltInRoles.Member);
        var created = await member.CallAsync(HttpMethod.Post, Agents, Agent("Original"), workspace.TenantId);
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var agentId = created.Body.GetProperty("id").GetString();
        var url = Agents + "/" + agentId;
        var grants = await member.GetAsync($"/api/v1/grants?resource=agent:{agentId}", workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, grants.Status);
        Assert.Equal("owner", grants.Body.EnumerateArray().Single().GetProperty("role").GetString());

        var edits = await Task.WhenAll(
            member.CallAsync(HttpMethod.Patch, url, Agent("Changed A"), workspace.TenantId),
            member.CallAsync(HttpMethod.Patch, url, Agent("Changed B"), workspace.TenantId));
        Assert.All(edits, edit => Assert.Equal(HttpStatusCode.OK, edit.Status));
        Assert.Equal([2, 3], edits.Select(edit => edit.Body.GetProperty("version").GetInt32()).Order());

        var current = await member.GetAsync(url, workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, current.Status);
        Assert.Equal(3, current.Body.GetProperty("version").GetInt32());
        Assert.Equal(created.Body.GetProperty("created_at").GetDateTimeOffset(),
            current.Body.GetProperty("created_at").GetDateTimeOffset());

        var archive = await member.CallAsync(HttpMethod.Delete, url, tenantId: workspace.TenantId);
        Assert.Equal(HttpStatusCode.NoContent, archive.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync(url, workspace.TenantId)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await member.CallAsync(HttpMethod.Patch, url, Agent("Retry"), workspace.TenantId)).Status);
        var list = await member.GetAsync(Agents, workspace.TenantId);
        Assert.Empty(list.Body.GetProperty("items").EnumerateArray());

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AgentsDbContext>();
        var versions = await db.Versions.Where(x => x.AgentId == agentId).OrderBy(x => x.Number).ToListAsync();
        Assert.Equal([1, 2, 3], versions.Select(x => x.Number));
        Assert.Contains("Original", versions[0].Definition, StringComparison.Ordinal);
        var row = await db.Agents.SingleAsync(x => x.Id == agentId);
        Assert.Equal(3, row.CurrentVersion);
        Assert.NotNull(row.ArchivedAt);
    }

    [Fact]
    public async Task Resource_grants_filter_lists_and_unauthorized_changes_return_403()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var owner = workspace.Owner;
        var tenant = workspace.TenantId;
        var created = await owner.CallAsync(HttpMethod.Post, Agents, Agent("Visible"), tenant);
        var hidden = await owner.CallAsync(HttpMethod.Post, Agents, Agent("Hidden"), tenant);
        Assert.Equal(HttpStatusCode.Created, hidden.Status);
        var id = created.Body.GetProperty("id").GetString();
        var url = Agents + "/" + id;
        var viewer = await workspace.AddMemberAsync(BuiltInRoles.Viewer);
        var denied = await viewer.CallAsync(HttpMethod.Post, Agents, new { }, tenant);
        Assert.Equal(HttpStatusCode.Forbidden, denied.Status);
        Assert.Equal("forbidden", denied.Body.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.CallAsync(HttpMethod.Patch, url, new { }, tenant)).Status);

        var readerRole = await workspace.CreateRoleAsync("Agent list", AgentPermissions.List.Code);
        var reader = await workspace.AddMemberAsync(readerRole);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync(url, tenant)).Status);
        await workspace.GrantAsync($"user:{reader.Subject}", $"agent:{id}", AgentPermissions.UserRole);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync(url, tenant)).Status);
        var list = await reader.GetAsync(Agents, tenant);
        Assert.Equal(id, list.Body.GetProperty("items").EnumerateArray().Single().GetProperty("id").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.CallAsync(HttpMethod.Delete, url, tenantId: tenant)).Status);
    }

    [Theory]
    [InlineData("api", "codex", "engine.provider")]
    [InlineData("cli", "openai", "engine.provider")]
    [InlineData("browser", "codex", "engine.kind")]
    public async Task Invalid_engine_returns_snake_case_validation(string kind, string provider, string field)
    {
        var workspace = await Workspace.CreateAsync(factory);
        var result = await workspace.Owner.CallAsync(HttpMethod.Post, Agents, Agent("Invalid", kind, provider), workspace.TenantId);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, result.Status);
        Assert.Equal("validation_failed", result.Body.GetProperty("code").GetString());
        Assert.True(result.Body.GetProperty("errors").TryGetProperty(field, out _));
    }

    [Fact]
    public async Task Account_reference_requires_matching_provider_and_tenant()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var account = await workspace.Owner.CallAsync(HttpMethod.Post, "/api/v1/model-accounts",
            new { provider = "openai", credential = "test-key" }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Created, account.Status);
        var id = account.Body.GetProperty("id").GetString();
        var accepted = await workspace.Owner.CallAsync(HttpMethod.Post, Agents,
            Agent("BYOK", "api", "openai", id), workspace.TenantId);
        Assert.Equal(HttpStatusCode.Created, accepted.Status);
        Assert.Equal(id, accepted.Body.GetProperty("engine").GetProperty("account_id").GetString());

        var mismatch = await workspace.Owner.CallAsync(HttpMethod.Patch,
            Agents + "/" + accepted.Body.GetProperty("id").GetString(), Agent("Mismatch", "api", "anthropic", id), workspace.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mismatch.Status);
        Assert.True(mismatch.Body.GetProperty("errors").TryGetProperty("engine.account_id", out _));

        var other = await workspace.Owner.CreateTenantAsync("Other workspace");
        var foreign = await workspace.Owner.CallAsync(HttpMethod.Post, Agents, Agent("Foreign", "api", "openai", id), other);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, foreign.Status);
        Assert.Equal(mismatch.Body.GetProperty("errors").GetRawText(), foreign.Body.GetProperty("errors").GetRawText());
    }
}
