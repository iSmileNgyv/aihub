using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AiHub.BuildingBlocks.Http;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Resources.Contracts;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace AiHub.Modules.Resources.Tests;

public sealed class ResourceTests
{
    [Theory]
    [InlineData("index", 1)]
    [InlineData("index-20", 20)]
    [InlineData("index-21", null)]
    [InlineData("page-2", null)]
    public void Metadata_selector_cannot_alias_a_page(string key, int? index) =>
        Assert.Equal(index, TaskResources.IndexPage(key));

    [Fact]
    public void File_signature_must_match_the_claimed_format()
    {
        Assert.Equal("pdf", ResourceTypes.Infer("application/pdf", "%PDF-1.4"u8.ToArray()));
        Assert.Null(ResourceTypes.Infer("image/png", "%PDF-1.4"u8.ToArray()));
        Assert.Null(ResourceTypes.Infer("video/mp4", []));
    }

    [ResourcesSmokeFact]
    public async Task Uploads_are_cached_mcp_reads_one_page_and_history_ranks_helpful_resources()
    {
        await using var factory = new ResourcesSmokeHost();
        using var client = factory.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        const string user = "resources-smoke-owner";
        client.DefaultRequestHeaders.Authorization = new("Bearer", TestJwt.Create(user, "resources-smoke@example.test"));
        using var tenantResponse = await client.PostAsJsonAsync("/api/v1/tenants", new { name = "Resources smoke" }, ct);
        Assert.Equal(HttpStatusCode.Created, tenantResponse.StatusCode);
        var tenantId = (await tenantResponse.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!;
        client.DefaultRequestHeaders.Add(HeaderNames.Tenant, tenantId);
        var pdf = await UploadAsync(client, "AIHUB_RESOURCES_SMOKE_PDF", "application/pdf", ct);
        var image = await UploadAsync(client, "AIHUB_RESOURCES_SMOKE_IMAGE", "image/png", ct);
        var library = await client.GetFromJsonAsync<JsonElement>("/api/v1/resources", ct);
        Assert.Contains(library.GetProperty("items").EnumerateArray(), item => item.GetProperty("id").GetString() == pdf);
        var imagePart = await client.GetFromJsonAsync<JsonElement>($"/api/v1/resources/{image}/parts/image", ct);
        Assert.NotNull(imagePart.GetProperty("jpeg_base64").GetString());
        Assert.Contains("OCR:", imagePart.GetProperty("text").GetString(), StringComparison.Ordinal);

        using var agentResponse = await client.PostAsJsonAsync("/api/v1/agents", new
        {
            name = "Resources agent",
            instructions = "Use the resource cards.",
            engine = new { kind = "cli", provider = "codex", model = "test-model" },
            approval_policy = new { write = "auto" },
        }, ct);
        Assert.Equal(HttpStatusCode.Created, agentResponse.StatusCode);
        var agentId = (await agentResponse.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!;
        using var create = await client.PostAsJsonAsync("/api/v1/work-items", new
        {
            title = "Regression follow up",
            project_id = SmokeProject.Id,
            resource_ids = new[] { pdf },
        }, ct);
        Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync(ct));
        var itemId = (await create.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!;
        using var launch = await client.PostAsJsonAsync($"/api/v1/work-items/{itemId}/assign-agent", new { agent_id = agentId }, ct);
        Assert.True(launch.StatusCode == HttpStatusCode.Accepted, await launch.Content.ReadAsStringAsync(ct));
        var taskId = (await launch.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("task").GetProperty("id").GetString()!;
        var task = new ResourceTask(tenantId, SmokeProject.Id, taskId, user);

        var auditPath = $"/api/v1/tasks/{taskId}/resources";
        JsonElement initial;
        do
        {
            initial = await client.GetFromJsonAsync<JsonElement>(auditPath, ct);
            if (initial.GetArrayLength() == 0)
                await Task.Delay(250, ct);
        } while (initial.GetArrayLength() == 0);
        Assert.Equal(pdf, initial[0].GetProperty("resource_id").GetString());
        Assert.Equal(user, initial[0].GetProperty("actor_id").GetString());
        using var duplicate = await client.PostAsJsonAsync(auditPath, new { resource_id = pdf }, ct);
        Assert.Equal(HttpStatusCode.OK, duplicate.StatusCode);
        Assert.Equal(initial[0].GetProperty("id").GetString(),
            (await duplicate.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString());

        await using var scope = factory.Services.CreateAsyncScope();
        var resources = scope.ServiceProvider.GetRequiredService<ITaskResources>();
        var agent = new ResourceAgent(tenantId, task.ProjectId, task.TaskId, user, agentId, "run_smoke");
        using var mcp = factory.CreateClient();
        mcp.DefaultRequestHeaders.Authorization = new("Bearer", resources.IssueAgentToken(agent, TimeSpan.FromMinutes(5)));
        var search = await ToolAsync(mcp, "resources.search", new { query = "" }, ct);
        Assert.Contains(pdf, search.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("jpeg_base64", search.GetRawText(), StringComparison.Ordinal);
        await ToolAsync(mcp, "resources.attach", new { id = image }, ct);
        var index = await ToolAsync(mcp, "resources.read", new { id = pdf, part = "index" }, ct);
        Assert.Contains("page-2", index.GetRawText(), StringComparison.Ordinal);
        var page = await ToolAsync(mcp, "resources.read", new { id = pdf, part = "page-2" }, ct);
        var text = page.GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.Contains("SECOND PAGE", text, StringComparison.Ordinal);
        Assert.DoesNotContain("FIRST PAGE", text, StringComparison.Ordinal);
        var visual = page.GetProperty("content")[1];
        Assert.Equal("image", visual.GetProperty("type").GetString());
        Assert.Equal("image/jpeg", visual.GetProperty("mimeType").GetString());
        var usage = await resources.UsageAsync(task, ct);
        Assert.Equal(3, usage.Count);
        Assert.Contains(usage, item => item.ResourceId == image && item.ActorKind == ResourceActor.Agent && item.Part == null);
        Assert.Contains(usage, item => item.Part == "page-2" && item.EstimatedTokens > 0 && item.ActorId == agentId);
        Assert.Equal(2, (await resources.SummariesAsync(task, ct)).Count);
        await resources.RecordOutcomeAsync(tenantId, task.ProjectId, task.TaskId, "regression follow up", ResourceOutcome.Merged, ct);
        var ranked = await resources.SuggestAsync(tenantId, task.ProjectId, user, "regression", ct);
        Assert.Equal(pdf, ranked[0].Card.Id);
        Assert.True(ranked[0].UsefulInSimilarTasks);
        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/resources/{pdf}", ct);
        Assert.Contains(detail.GetProperty("usage").EnumerateArray(), item => item.GetProperty("task_id").GetString() == task.TaskId);
    }

    [ResourcesSmokeFact]
    public async Task Personal_resources_are_visible_only_to_their_owner_until_shared()
    {
        await using var factory = new ResourcesSmokeHost();
        using var owner = factory.CreateDefaultClient(new TestStepUpHandler());
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        owner.DefaultRequestHeaders.Authorization = new("Bearer", TestJwt.Create("personal-owner", "personal-owner@example.test"));
        using var tenantResponse = await owner.PostAsJsonAsync("/api/v1/tenants", new { name = "Personal resources" }, ct);
        Assert.Equal(HttpStatusCode.Created, tenantResponse.StatusCode);
        var tenantId = (await tenantResponse.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!;
        owner.DefaultRequestHeaders.Add(HeaderNames.Tenant, tenantId);
        using var invite = await owner.PostAsJsonAsync("/api/v1/members", new { email = "personal-a@example.test", roles = new[] { "member" } }, ct);
        Assert.True(invite.StatusCode == HttpStatusCode.Created, await invite.Content.ReadAsStringAsync(ct));
        using var invite2 = await owner.PostAsJsonAsync("/api/v1/members", new { email = "personal-b@example.test", roles = new[] { "member" } }, ct);
        Assert.Equal(HttpStatusCode.Created, invite2.StatusCode);
        using var a = Member(factory, "personal-a", tenantId);
        using var b = Member(factory, "personal-b", tenantId);
        Assert.True((await a.GetAsync("/api/v1/me", ct)).IsSuccessStatusCode);
        Assert.True((await b.GetAsync("/api/v1/me", ct)).IsSuccessStatusCode);

        var personal = await UploadAsync(a, "AIHUB_RESOURCES_SMOKE_PDF", "application/pdf", ct, "personal");
        var shared = await UploadAsync(a, "AIHUB_RESOURCES_SMOKE_PDF", "application/pdf", ct);
        Assert.Equal("personal", (await a.GetFromJsonAsync<JsonElement>($"/api/v1/resources/{personal}", ct)).GetProperty("card").GetProperty("scope").GetString());

        foreach (var other in new[] { b, owner })
        {
            var list = (await other.GetFromJsonAsync<JsonElement>("/api/v1/resources", ct)).GetProperty("items").EnumerateArray()
                .Select(x => x.GetProperty("id").GetString()).ToArray();
            Assert.DoesNotContain(personal, list);
            Assert.Contains(shared, list);
            Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/v1/resources/{personal}", ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/v1/resources/{personal}/parts/index", ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync($"/api/v1/resources/{personal}/share", null, ct)).StatusCode);
        }
        var mine = (await a.GetFromJsonAsync<JsonElement>("/api/v1/resources?scope=mine", ct)).GetProperty("items").EnumerateArray()
            .Select(x => x.GetProperty("id").GetString()).ToArray();
        Assert.Equal(personal, Assert.Single(mine));

        using var share = await a.PostAsync($"/api/v1/resources/{personal}/share", null, ct);
        Assert.True(share.IsSuccessStatusCode, await share.Content.ReadAsStringAsync(ct));
        Assert.Equal("workspace", (await share.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("scope").GetString());
        Assert.Contains(personal, (await b.GetFromJsonAsync<JsonElement>("/api/v1/resources", ct)).GetProperty("items").EnumerateArray()
            .Select(x => x.GetProperty("id").GetString()));
    }

    private static HttpClient Member(ResourcesSmokeHost factory, string subject, string tenantId)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", TestJwt.Create(subject, subject + "@example.test"));
        client.DefaultRequestHeaders.Add(HeaderNames.Tenant, tenantId);
        return client;
    }

    private static async Task<string> UploadAsync(HttpClient client, string fixture, string type, CancellationToken ct, string? scope = null)
    {
        var path = Environment.GetEnvironmentVariable(fixture)!;
        using var multipart = new MultipartFormDataContent();
        using var file = new ByteArrayContent(await File.ReadAllBytesAsync(path, ct));
        file.Headers.ContentType = new MediaTypeHeaderValue(type);
        multipart.Add(file, "file", Path.GetFileName(path));
        if (scope is not null)
            multipart.Add(new StringContent(scope), "scope");
        using var response = await client.PostAsync("/api/v1/resources", multipart, ct);
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(ct));
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!;
        while (true)
        {
            var resource = await client.GetFromJsonAsync<JsonElement>($"/api/v1/resources/{id}", ct);
            var card = resource.GetProperty("card");
            var status = card.GetProperty("status").GetString();
            Assert.True(status != "failed", card.GetRawText());
            if (status == "ready")
                return id;
            await Task.Delay(250, ct);
        }
    }

    private static async Task<JsonElement> ToolAsync(HttpClient client, string name, object arguments, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync("/api/v1/resources/mcp",
            new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments } }, ct);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.True(response.IsSuccessStatusCode && json.TryGetProperty("result", out _), json.GetRawText());
        var result = json.GetProperty("result");
        Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), json.GetRawText());
        return result;
    }
}

internal sealed class ResourcesSmokeFactAttribute : FactAttribute
{
    public ResourcesSmokeFactAttribute()
    {
        if (new[] { "AIHUB_RESOURCES_SMOKE_DB", "AIHUB_RESOURCES_SMOKE_PDF", "AIHUB_RESOURCES_SMOKE_IMAGE" }
            .Any(key => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key))))
            Skip = "Set the three AIHUB_RESOURCES_SMOKE_* variables for PostgreSQL and media fixtures.";
    }
}

internal sealed class ResourcesSmokeHost : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");
        builder.UseSetting("ConnectionStrings:aihub", Environment.GetEnvironmentVariable("AIHUB_RESOURCES_SMOKE_DB"));
        builder.UseSetting("Database:MigrateOnStartup", "true");
        builder.UseSetting("Authentication:Authority", TestJwt.Issuer);
        builder.UseSetting("Authentication:Audience", TestJwt.Audience);
        builder.UseSetting("Authentication:RequireHttpsMetadata", "false");
        builder.UseSetting("AiHub:Roles", "Api,Worker");
        builder.UseSetting("Tasks:UseFakeExecutor", "true");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IProjectDirectory>();
            services.AddSingleton<IProjectDirectory, SmokeProject>();
            services.AddSingleton<Iso.Access.IStepUpVerifier, TestStepUpVerifier>();
            services.RemoveAll<IResourceTaskAccess>();
            services.AddSingleton<IResourceTaskAccess, SmokeTaskAccess>();
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(
                    new OpenIdConnectConfiguration { Issuer = TestJwt.Issuer });
                options.TokenValidationParameters.IssuerSigningKey = TestJwt.Key;
            });
        });
    }
}

internal sealed class SmokeProject : IProjectDirectory
{
    public const string Id = "prj_resources_smoke";
    private static readonly ProjectExecutionInfo Project = new(Id, "Smoke", "runner", "worktree", "git", true);
    public Task<ProjectExecutionInfo?> GetAsync(string tenantId, string projectId, CancellationToken cancellationToken) =>
        Task.FromResult(projectId == Id ? Project : null);
    public Task<IReadOnlyList<ProjectExecutionInfo>> ListByRunnerAsync(string tenantId, string runnerId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ProjectExecutionInfo>>([]);
}

internal sealed class SmokeTaskAccess : IResourceTaskAccess
{
    public Task<bool> CanAccessAsync(ResourceTask task, bool write, CancellationToken ct) => Task.FromResult(true);
    public Task<bool> IsCurrentRunAsync(ResourceAgent agent, CancellationToken ct) => Task.FromResult(agent.RunId == "run_smoke");
    public Task<IReadOnlySet<string>> VisibleAsync(string tenantId, string userId, IReadOnlyList<string> taskIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<string>>(taskIds.ToHashSet(StringComparer.Ordinal));
}

internal sealed class TestStepUpVerifier : Iso.Access.IStepUpVerifier
{
    internal const string Code = "123456";
    public string EnrollmentUrl => "https://identity.example.test/realms/iso/account";

    public Task<Iso.Access.TotpResult> CheckAsync(Microsoft.AspNetCore.Http.HttpContext http, string? code, CancellationToken ct) =>
        Task.FromResult(code is null or Code ? Iso.Access.TotpResult.Valid : Iso.Access.TotpResult.Invalid);
}

internal sealed class TestStepUpHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if ((int)response.StatusCode != 428)
            return response;
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        using var retry = new HttpRequestMessage(request.Method, request.RequestUri);
        foreach (var (name, values) in request.Headers)
            retry.Headers.TryAddWithoutValidation(name, values);
        if (request.Content is { } content)
        {
            retry.Content = new ByteArrayContent(await content.ReadAsByteArrayAsync(cancellationToken));
            foreach (var (name, values) in content.Headers)
                retry.Content.Headers.TryAddWithoutValidation(name, values);
        }
        retry.Headers.Add(Iso.Access.StepUp.ChallengeHeader, problem.GetProperty("challenge").GetString());
        retry.Headers.Add(Iso.Access.StepUp.CodeHeader, TestStepUpVerifier.Code);
        response.Dispose();
        return await base.SendAsync(retry, cancellationToken);
    }
}
