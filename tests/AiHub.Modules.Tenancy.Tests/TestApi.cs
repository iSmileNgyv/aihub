using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AiHub.BuildingBlocks.Http;

namespace AiHub.Modules.Tenancy.Tests;

/// <summary>A signed-in test user and the helpers to call the API as them.</summary>
internal sealed class TestUser
{
    private readonly HttpClient client;

    public TestUser(AiHubApiFactory factory, string? subject = null, bool autoStepUp = true)
    {
        Subject = subject ?? $"user-{Guid.NewGuid():N}";
        Email = $"{Subject}@example.com";
        client = factory.CreateAuthenticatedClient(Subject, Email, Subject, autoStepUp: autoStepUp);
    }

    public string Subject { get; }
    public string Email { get; }

    public async Task<(HttpStatusCode Status, JsonElement Body)> CallAsync(
        HttpMethod method, string url, object? body = null, string? tenantId = null, string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (tenantId is not null)
        {
            request.Headers.Add(HeaderNames.Tenant, tenantId);
        }

        if (idempotencyKey is not null)
        {
            request.Headers.Add(HeaderNames.IdempotencyKey, idempotencyKey);
        }

        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    /// <summary>GET that returns the raw body (for non-JSON responses).</summary>
    public async Task<(HttpStatusCode Status, string Text)> GetTextAsync(string url, string? tenantId = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (tenantId is not null)
        {
            request.Headers.Add(HeaderNames.Tenant, tenantId);
        }

        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    public Task<(HttpStatusCode Status, JsonElement Body)> GetAsync(string url, string? tenantId = null) =>
        CallAsync(HttpMethod.Get, url, null, tenantId);

    public async Task<string> CreateTenantAsync(string name = "Acme")
    {
        var (status, body) = await CallAsync(HttpMethod.Post, "/api/v1/tenants", new { name });
        Assert.Equal(HttpStatusCode.Created, status);
        return body.GetProperty("id").GetString()!;
    }
}

/// <summary>A tenant with an owner, plus helpers to add members and roles.</summary>
internal sealed class Workspace
{
    private readonly AiHubApiFactory factory;

    private Workspace(AiHubApiFactory factory, TestUser owner, string tenantId)
    {
        this.factory = factory;
        Owner = owner;
        TenantId = tenantId;
    }

    public TestUser Owner { get; }
    public string TenantId { get; }

    public static async Task<Workspace> CreateAsync(AiHubApiFactory factory)
    {
        var owner = new TestUser(factory);
        return new Workspace(factory, owner, await owner.CreateTenantAsync());
    }

    /// <summary>Invites a new user with the given role ids and signs them in so the invitation becomes a membership.</summary>
    public async Task<TestUser> AddMemberAsync(params string[] roles)
    {
        var user = new TestUser(factory);
        var (status, _) = await Owner.CallAsync(HttpMethod.Post, "/api/v1/members", new { email = user.Email, roles }, TenantId);
        Assert.Equal(HttpStatusCode.Created, status);
        await user.GetAsync("/api/v1/me"); // accepting happens when the invited person signs in
        return user;
    }

    public async Task<string> CreateRoleAsync(string name, params string[] permissions)
    {
        var (status, body) = await Owner.CallAsync(HttpMethod.Post, "/api/v1/roles", new { name, permissions }, TenantId);
        Assert.Equal(HttpStatusCode.Created, status);
        return body.GetProperty("id").GetString()!;
    }

    public async Task GrantAsync(string subject, string resource, string role)
    {
        var (status, _) = await Owner.CallAsync(HttpMethod.Post, "/api/v1/grants", new { subject, resource, role }, TenantId);
        Assert.Equal(HttpStatusCode.Created, status);
    }

    public async Task<long> VersionAsync() =>
        (await Owner.GetAsync("/api/v1/me/permissions", TenantId)).Body.GetProperty("version").GetInt64();
}
