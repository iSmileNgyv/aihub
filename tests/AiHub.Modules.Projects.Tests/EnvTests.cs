using System.Net;
using System.Text.Json;
using AiHub.Modules.Projects.EnvVars;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.Modules.Projects.Tests;

public sealed class EnvParserTests
{
    [Fact]
    public void Parses_comments_export_quotes_and_multiline_values()
    {
        var parsed = EnvFormat.Parse("# c\nexport A=1\nB = two # tail\nC=\"x\\ny\"\nD='a $b # not'\nE=\"line1\nline2\"\nbad line\nF=\n");
        Assert.Equal(["A", "B", "C", "D", "E", "F"], parsed.Entries.Select(x => x.Name));
        Assert.Equal("1", parsed.Entries[0].Value);
        Assert.Equal("two", parsed.Entries[1].Value);
        Assert.Equal("x\ny", parsed.Entries[2].Value);
        Assert.Equal("a $b # not", parsed.Entries[3].Value);
        Assert.Equal("line1\nline2", parsed.Entries[4].Value);
        Assert.Equal(string.Empty, parsed.Entries[5].Value);
        Assert.Single(parsed.Errors);
    }

    [Fact]
    public void Last_duplicate_wins_and_unterminated_quotes_are_reported()
    {
        var parsed = EnvFormat.Parse("A=1\nA=2\nB=\"oops\n");
        Assert.Equal("2", Assert.Single(parsed.Entries).Value);
        Assert.Contains("unterminated", Assert.Single(parsed.Errors), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("JWT_SECRET", "x", "secret")]
    [InlineData("STRIPE_API_KEY", "x", "secret")]
    [InlineData("DATABASE_URL", "postgres://u:p@h/db", "secret")]
    [InlineData("API_URL", "https://a.b", "plain")]
    [InlineData("NEXT_PUBLIC_KEY", "x", "plain")]
    [InlineData("GREETING", "hi", "plain")]
    public void Suggests_a_kind_from_the_name(string name, string value, string kind) => Assert.Equal(kind, EnvFormat.SuggestKind(name, value));

    [Fact]
    public void Env_file_lines_keep_dollars_quotes_and_newlines_literal()
    {
        Assert.Equal("A='p$ss'", EnvFormat.Line("A", "p$ss"));
        Assert.Equal("B=\"it's\\n\\$x\"", EnvFormat.Line("B", "it's\n$x"));
        Assert.Equal("A='1'\nB='2'\n", EnvFormat.File(new Dictionary<string, string> { ["B"] = "2", ["A"] = "1" }));
    }
}

[Collection(SharedProjectsApiHost.Name)]
public sealed class EnvApiTests(ProjectsApiFactory factory)
{
    private const string Projects = "/api/v1/projects";
    private const string Secret = "s3cr3t-value-Zq9";

    private static async Task<string> ProjectAsync(ProjectsApiFactory factory, Workspace workspace)
    {
        factory.Station.For(workspace.TenantId).Repo = new Dictionary<string, string> { ["angular.json"] = "{}", ["package.json"] = "{}" };
        var (status, created) = await workspace.Owner.CallAsync(HttpMethod.Post, Projects,
            new { name = "Env", engine = "git", server_id = FakeStation.RunnerFor(workspace.TenantId), source = new { kind = "git", url = "https://github.com/acme/demo.git" } },
            workspace.TenantId, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Accepted, status);
        return created.GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task Secrets_are_encrypted_masked_in_lists_and_every_reveal_is_audited()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var owner = workspace.Owner;
        var id = await ProjectAsync(factory, workspace);

        var (put, saved) = await owner.CallAsync(HttpMethod.Put, $"{Projects}/{id}/env/API_KEY", new { kind = "secret", value = Secret }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, put);
        Assert.DoesNotContain(Secret, saved.GetRawText(), StringComparison.Ordinal);
        await owner.CallAsync(HttpMethod.Put, $"{Projects}/{id}/env/GREETING", new { kind = "plain", value = "salam" }, workspace.TenantId);

        var (_, list) = await owner.GetAsync($"{Projects}/{id}/env?environment=development", workspace.TenantId);
        Assert.DoesNotContain(Secret, list.GetRawText(), StringComparison.Ordinal);
        var key = list.EnumerateArray().Single(x => x.GetProperty("name").GetString() == "API_KEY");
        Assert.True(key.GetProperty("masked").GetBoolean());
        Assert.Equal(JsonValueKind.Null, key.GetProperty("value").ValueKind);
        Assert.Equal("salam", list.EnumerateArray().Single(x => x.GetProperty("name").GetString() == "GREETING").GetProperty("value").GetString());
        var (_, contractList) = await owner.GetAsync($"{Projects}/{id}/secrets", workspace.TenantId);
        Assert.DoesNotContain(Secret, contractList.GetRawText(), StringComparison.Ordinal);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
            var row = await db.EnvVars.AsNoTracking().SingleAsync(x => x.ProjectId == id && x.Name == "API_KEY");
            Assert.NotNull(row.ProtectedValue);
            Assert.Null(row.Value);
            Assert.DoesNotContain(Secret, row.ProtectedValue, StringComparison.Ordinal);
        }

        var (reveal, revealed) = await owner.CallAsync(HttpMethod.Post, $"{Projects}/{id}/env/API_KEY/reveal", null, workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, reveal);
        Assert.Equal(Secret, revealed.GetProperty("value").GetString());

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
            var audit = await db.EnvAudit.AsNoTracking().Where(x => x.ProjectId == id && x.Action == EnvActions.Reveal).ToListAsync();
            var entry = Assert.Single(audit);
            Assert.Equal("API_KEY", entry.Name);
            Assert.Equal(EnvNames.Development, entry.Environment);
            Assert.False(string.IsNullOrEmpty(entry.ActorId));
        }

        var (_, exported) = await owner.GetTextAsync($"{Projects}/{id}/env/export", workspace.TenantId);
        Assert.Contains("GREETING='salam'", exported, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, exported, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Remote_identity_is_project_scoped_encrypted_and_excluded_from_agent_environment()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var id = await ProjectAsync(factory, workspace);
        const string identity = "-----BEGIN OPENSSH PRIVATE KEY-----\nfixture-only\n-----END OPENSSH PRIVATE KEY-----";
        const string hostKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var route = $"{Projects}/{id}/remote-server";
        var (status, saved) = await workspace.Owner.CallAsync(HttpMethod.Put, route,
            new { host = "fixture.invalid", port = 2222, user = "fixture", host_key = hostKey, private_key = identity }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("fixture.invalid", saved.GetProperty("host").GetString());
        Assert.False(saved.TryGetProperty("private_key", out _));

        await using var scope = factory.Services.CreateAsyncScope();
        var resolver = scope.ServiceProvider.GetRequiredService<AiHub.Modules.Projects.Contracts.IProjectRemoteServers>();
        var target = await resolver.FindAsync(workspace.TenantId, id, CancellationToken.None);
        Assert.Equal(identity, target?.PrivateKey);
        Assert.Null(await resolver.FindAsync("ten_other", id, CancellationToken.None));
        var env = scope.ServiceProvider.GetRequiredService<AiHub.Modules.Projects.Contracts.IProjectEnvironment>();
        Assert.Empty(await env.AgentValuesAsync(workspace.TenantId, id, CancellationToken.None));
        Assert.Empty(await env.NamesAsync(workspace.TenantId, id, CancellationToken.None));
        var db = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
        var row = await db.EnvVars.AsNoTracking().SingleAsync(x => x.ProjectId == id && x.Name == "SSH_IDENTITY");
        Assert.Null(row.Value);
        Assert.NotNull(row.ProtectedValue);
        Assert.DoesNotContain("fixture-only", row.ProtectedValue, StringComparison.Ordinal);

        var (updated, _) = await workspace.Owner.CallAsync(HttpMethod.Put, route,
            new { host = "other.invalid", port = 2222, user = "fixture", host_key = hostKey }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, updated);
        var (deleted, _) = await workspace.Owner.CallAsync(HttpMethod.Delete, route, null, workspace.TenantId);
        Assert.Equal(HttpStatusCode.NoContent, deleted);
        Assert.Null(await resolver.FindAsync(workspace.TenantId, id, CancellationToken.None));
    }

    [Fact]
    public async Task Production_values_can_only_be_changed_or_revealed_by_owners()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var id = await ProjectAsync(factory, workspace);
        var admin = await workspace.AddMemberAsync("admin");

        var (devStatus, _) = await admin.CallAsync(HttpMethod.Put, $"{Projects}/{id}/env/A?environment=staging", new { kind = "plain", value = "1" }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, devStatus);
        var (prod, _) = await admin.CallAsync(HttpMethod.Put, $"{Projects}/{id}/env/A?environment=production", new { kind = "plain", value = "1" }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Forbidden, prod);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.CallAsync(HttpMethod.Delete, $"{Projects}/{id}/env/A?environment=production", null, workspace.TenantId)).Status);

        Assert.Equal(HttpStatusCode.OK, (await workspace.Owner.CallAsync(HttpMethod.Put, $"{Projects}/{id}/env/A?environment=production", new { kind = "secret", value = Secret }, workspace.TenantId)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.CallAsync(HttpMethod.Post, $"{Projects}/{id}/env/A/reveal?environment=production", null, workspace.TenantId)).Status);
        Assert.Equal(HttpStatusCode.OK, (await workspace.Owner.CallAsync(HttpMethod.Post, $"{Projects}/{id}/env/A/reveal?environment=production", null, workspace.TenantId)).Status);
        Assert.Equal((HttpStatusCode)422, (await workspace.Owner.CallAsync(HttpMethod.Put, $"{Projects}/{id}/env/A?environment=qa", new { kind = "plain", value = "x" }, workspace.TenantId)).Status);
    }

    [Fact]
    public async Task Import_previews_kinds_and_creates_variables()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var owner = workspace.Owner;
        var id = await ProjectAsync(factory, workspace);
        const string text = "PORT=3000\nJWT_SECRET=abc\nbroken\n";

        var (_, preview) = await owner.CallAsync(HttpMethod.Post, $"{Projects}/{id}/env/import/preview", new { text }, workspace.TenantId);
        Assert.DoesNotContain("abc", preview.GetRawText(), StringComparison.Ordinal);
        Assert.Equal("secret", preview.GetProperty("entries").EnumerateArray().Single(x => x.GetProperty("name").GetString() == "JWT_SECRET").GetProperty("suggested_kind").GetString());
        Assert.Single(preview.GetProperty("errors").EnumerateArray());

        var (status, result) = await owner.CallAsync(HttpMethod.Post, $"{Projects}/{id}/env/import", new { environment = "development", text, kinds = new Dictionary<string, string> { ["PORT"] = "secret" } }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(2, result.GetProperty("created").GetInt32());
        var (_, list) = await owner.GetAsync($"{Projects}/{id}/env", workspace.TenantId);
        Assert.All(list.EnumerateArray(), x => Assert.Equal("secret", x.GetProperty("kind").GetString()));
    }

    [Fact]
    public async Task Start_writes_the_development_env_file_through_a_job_secret_and_the_agent_sees_names_only()
    {
        var station = factory.Station;
        var workspace = await Workspace.CreateAsync(factory);
        var owner = workspace.Owner;
        var id = await ProjectAsync(factory, workspace);
        for (var i = 0; i < 40; i++)
        {
            var (_, detection) = await owner.GetAsync($"{Projects}/{id}/detection", workspace.TenantId);
            if (detection.GetProperty("status").GetString() == "done")
            {
                break;
            }

            await Task.Delay(500);
        }

        await owner.CallAsync(HttpMethod.Put, $"{Projects}/{id}/env/API_KEY", new { kind = "secret", value = Secret }, workspace.TenantId);
        await owner.CallAsync(HttpMethod.Put, $"{Projects}/{id}/env/GREETING", new { kind = "plain", value = "salam", agent_access = true }, workspace.TenantId);
        await owner.CallAsync(HttpMethod.Put, $"{Projects}/{id}/env/PROD_ONLY?environment=production", new { kind = "plain", value = "no" }, workspace.TenantId);

        Assert.Equal(HttpStatusCode.Accepted, (await owner.CallAsync(HttpMethod.Post, $"{Projects}/{id}/runtime/actions", new { action = "start" }, workspace.TenantId)).Status);
        for (var i = 0; i < 40 && !station.Calls.Any(x => x.Tool == "docker.compose.up" && x.Input.GetProperty("worktree_id").GetString() == id); i++)
        {
            await Task.Delay(250);
        }

        var write = Assert.Single(station.JobSecrets, x => x.Tool == "exec.run" && x.Input.GetProperty("worktree_id").GetString() == id && x.Secrets.ContainsKey("env_file"));
        var content = write.Secrets["env_file"];
        Assert.Contains($"API_KEY='{Secret}'", content, StringComparison.Ordinal);
        Assert.Contains("GREETING='salam'", content, StringComparison.Ordinal);
        Assert.DoesNotContain("PROD_ONLY", content, StringComparison.Ordinal);
        var call = station.Calls.Single(x => x.Tool == "exec.run" && x.Input.GetProperty("worktree_id").GetString() == id && x.Input.GetProperty("command").GetString()!.Contains("chmod 600 .aihub/app.env", StringComparison.Ordinal));
        Assert.Contains("umask 077", call.Input.GetProperty("command").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, call.Input.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, station.Written[(id, ".aihub/docker-compose.yml")], StringComparison.Ordinal);
        Assert.Contains("env_file: [\".aihub/app.env\"]", station.Written[(id, ".aihub/docker-compose.yml")], StringComparison.Ordinal);

        await using var scope = factory.Services.CreateAsyncScope();
        var env = scope.ServiceProvider.GetRequiredService<AiHub.Modules.Projects.Contracts.IProjectEnvironment>();
        Assert.Equal(["API_KEY", "GREETING"], await env.NamesAsync(workspace.TenantId, id, CancellationToken.None));
        var agent = await env.AgentValuesAsync(workspace.TenantId, id, CancellationToken.None);
        Assert.Equal(["GREETING"], agent.Keys);
    }
}
