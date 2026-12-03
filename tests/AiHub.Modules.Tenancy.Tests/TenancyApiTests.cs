using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace AiHub.Modules.Tenancy.Tests;

[Collection(SharedApiHost.Name)]
public sealed class TenancyApiTests(AiHubApiFactory factory)
{
    private const string ProblemContentType = "application/problem+json";

    private static string NewSubject() => $"user-{Guid.NewGuid():N}";

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var stream = await response.Content.ReadAsStreamAsync();
        using var doc = await JsonDocument.ParseAsync(stream);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task Me_without_token_returns_problem_with_code_and_trace_id()
    {
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/v1/me", CancellationToken.None);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(ProblemContentType, response.Content.Headers.ContentType?.MediaType);
        var problem = await ReadJsonAsync(response);
        Assert.Equal("unauthorized", problem.GetProperty("code").GetString());
        Assert.Equal("https://ai.iso.com.az/errors/unauthorized", problem.GetProperty("type").GetString());
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("trace_id").GetString()));
    }

    [Fact]
    public async Task Me_with_wrong_audience_is_rejected()
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", TestJwt.Create(NewSubject(), audience: "other-api"));

        var response = await client.GetAsync("/api/v1/me", CancellationToken.None);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Me_returns_claims_and_no_tenants_for_a_new_user()
    {
        var subject = NewSubject();
        using var client = factory.CreateAuthenticatedClient(subject, "ada@example.com", "Ada", "az-AZ");

        var response = await client.GetAsync("/api/v1/me", CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var me = await ReadJsonAsync(response);
        Assert.Equal(subject, me.GetProperty("user_id").GetString());
        Assert.Equal("ada@example.com", me.GetProperty("email").GetString());
        Assert.Equal("Ada", me.GetProperty("name").GetString());
        Assert.Equal("az", me.GetProperty("locale").GetString());
        Assert.Equal(0, me.GetProperty("tenants").GetArrayLength());
    }

    [Fact]
    public async Task Create_tenant_makes_the_caller_owner_and_lists_it_in_me()
    {
        using var client = factory.CreateAuthenticatedClient(NewSubject(), "owner@example.com", "Owner");

        var created = await client.PostAsJsonAsync("/api/v1/tenants", new { name = "  Acme  " }, CancellationToken.None);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var tenant = await ReadJsonAsync(created);
        var id = tenant.GetProperty("id").GetString()!;
        Assert.StartsWith("ten_", id, StringComparison.Ordinal);
        Assert.Equal(30, id.Length); // "ten_" + 26-character ULID
        Assert.Equal("Acme", tenant.GetProperty("name").GetString());
        Assert.Equal("free", tenant.GetProperty("plan").GetString());
        Assert.True(tenant.TryGetProperty("created_at", out _));

        var me = await ReadJsonAsync(await client.GetAsync("/api/v1/me", CancellationToken.None));
        var tenants = me.GetProperty("tenants");
        Assert.Equal(1, tenants.GetArrayLength());
        Assert.Equal(id, tenants[0].GetProperty("id").GetString());
        Assert.Equal("owner", tenants[0].GetProperty("roles")[0].GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Create_tenant_with_blank_name_returns_validation_problem(string name)
    {
        using var client = factory.CreateAuthenticatedClient(NewSubject());

        var response = await client.PostAsJsonAsync("/api/v1/tenants", new { name }, CancellationToken.None);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(ProblemContentType, response.Content.Headers.ContentType?.MediaType);
        var problem = await ReadJsonAsync(response);
        Assert.Equal("validation_failed", problem.GetProperty("code").GetString());
        Assert.True(problem.GetProperty("errors").TryGetProperty("name", out _));
    }

    [Fact]
    public async Task Idempotency_key_replays_the_first_response_and_creates_one_tenant()
    {
        using var client = factory.CreateAuthenticatedClient(NewSubject());
        var key = Guid.NewGuid().ToString("N");

        async Task<HttpResponseMessage> PostAsync(string name)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/tenants")
            {
                Content = JsonContent.Create(new { name }),
            };
            request.Headers.Add("Idempotency-Key", key);
            return await client.SendAsync(request, CancellationToken.None);
        }

        var first = await PostAsync("Replay Inc");
        var second = await PostAsync("Replay Inc");

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.False(first.Headers.Contains("Idempotency-Replayed"));
        Assert.Equal("true", second.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.Equal(
            (await ReadJsonAsync(first)).GetProperty("id").GetString(),
            (await ReadJsonAsync(second)).GetProperty("id").GetString());

        var me = await ReadJsonAsync(await client.GetAsync("/api/v1/me", CancellationToken.None));
        Assert.Equal(1, me.GetProperty("tenants").GetArrayLength());

        var reused = await PostAsync("A different body");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reused.StatusCode);
        Assert.Equal("idempotency_key_reused", (await ReadJsonAsync(reused)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Idempotency_keys_are_scoped_per_user()
    {
        var key = Guid.NewGuid().ToString("N");
        using var alice = factory.CreateAuthenticatedClient(NewSubject());
        using var bob = factory.CreateAuthenticatedClient(NewSubject());

        async Task<string?> CreateAsync(HttpClient client)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/tenants")
            {
                Content = JsonContent.Create(new { name = "Shared Key" }),
            };
            request.Headers.Add("Idempotency-Key", key);
            var response = await client.SendAsync(request, CancellationToken.None);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await ReadJsonAsync(response)).GetProperty("id").GetString();
        }

        Assert.NotEqual(await CreateAsync(alice), await CreateAsync(bob));
    }
}
