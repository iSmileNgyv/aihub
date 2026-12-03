using System.Text;
using Iso.Access;
using Microsoft.AspNetCore.Http;

namespace AiHub.BuildingBlocks.Tests;

public sealed class RequestBoundAccessTests
{
    private const string OperationCode = "projects.archive";
    private const string Tenant = "tenant-a";
    private const string User = "user-a";

    [Fact]
    public void Role_matrix_combines_only_granted_cells()
    {
        var roles = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["reader"] = new HashSet<string>(["projects.read"], StringComparer.Ordinal),
            ["editor"] = new HashSet<string>(["projects.read", "projects.update"], StringComparer.Ordinal),
        };

        Assert.Equal(["projects.read", "projects.update"], RoleMatrix.OperationsFor(roles.Values).Order());
        Assert.Equal("editor", RoleMatrix.GrantingRole(roles, "projects.update"));
        Assert.Null(RoleMatrix.GrantingRole(roles, OperationCode));
    }

    [Fact]
    public async Task Challenge_rejects_a_changed_request_and_can_only_be_consumed_once()
    {
        var gate = NewGate(new TestClock());
        var required = await Assert.ThrowsAsync<StepUpException>(() => gate.RequireAsync(Request("first"), Tenant, User, OperationCode));
        Assert.Equal(428, required.Status);
        Assert.NotNull(required.Challenge);

        foreach (var (body, path, query, scope, user) in new[]
        {
            ("second", "/projects", "?name=a", Tenant, User),
            ("first", "/other", "?name=a", Tenant, User),
            ("first", "/projects", "?name=b", Tenant, User),
            ("first", "/projects", "?name=a", "tenant-b", User),
            ("first", "/projects", "?name=a", Tenant, "user-b"),
        })
        {
            var changed = Request(body, required.Challenge);
            changed.Request.Path = path;
            changed.Request.QueryString = new QueryString(query);
            var rejected = await Assert.ThrowsAsync<StepUpException>(() => gate.RequireAsync(changed, scope, user, OperationCode));
            Assert.Equal(StepUp.Invalid, rejected.Code);
        }

        await gate.RequireAsync(Request("first", required.Challenge), Tenant, User, OperationCode);
        var replay = await Assert.ThrowsAsync<StepUpException>(() =>
            gate.RequireAsync(Request("first", required.Challenge), Tenant, User, OperationCode));
        Assert.Equal(StepUp.Invalid, replay.Code);
    }

    [Fact]
    public async Task Challenge_expires_at_the_deadline()
    {
        var clock = new TestClock();
        var gate = NewGate(clock);
        var required = await Assert.ThrowsAsync<StepUpException>(() => gate.RequireAsync(Request("body"), Tenant, User, OperationCode));
        clock.Now = clock.Now.AddSeconds(required.ExpiresIn!.Value);

        var rejected = await Assert.ThrowsAsync<StepUpException>(() =>
            gate.RequireAsync(Request("body", required.Challenge), Tenant, User, OperationCode));

        Assert.Equal(StepUp.Invalid, rejected.Code);
    }

    private static StepUp NewGate(TimeProvider clock)
    {
        var policy = new OperationPolicy(new Catalog(), new PolicyStore());
        return new StepUp(policy, new Challenges(), new Verifier(), clock);
    }

    private static DefaultHttpContext Request(string body, string? challenge = null)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = HttpMethods.Post;
        http.Request.Path = "/projects";
        http.Request.QueryString = new QueryString("?name=a");
        http.Request.ContentType = "application/json";
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        if (challenge is not null)
        {
            http.Request.Headers[StepUp.ChallengeHeader] = challenge;
            http.Request.Headers[StepUp.CodeHeader] = "123456";
        }

        return http;
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Catalog : IOperationCatalog
    {
        public IReadOnlyList<Operation> Operations { get; } = [new(OperationCode, "projects", "Archive", RequiresStepUpByDefault: true)];
    }

    private sealed class PolicyStore : IAccessStore
    {
        public Task<bool?> GetStepUpOverrideAsync(string scope, string operation, CancellationToken ct) =>
            Task.FromResult<bool?>(null);

        public Task<IReadOnlyDictionary<string, bool>> GetStepUpOverridesAsync(string scope, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, bool>>(new Dictionary<string, bool>());

        public Task SetStepUpOverrideAsync(string scope, string operation, bool required, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class Verifier : IStepUpVerifier
    {
        public string EnrollmentUrl => "https://identity.example/account";
        public Task<TotpResult> CheckAsync(HttpContext http, string? code, CancellationToken ct) =>
            Task.FromResult(code is null or "123456" ? TotpResult.Valid : TotpResult.Invalid);
    }

    private sealed class Challenges : IStepUpChallenges
    {
        private readonly Dictionary<string, (string Fingerprint, DateTimeOffset Expires)> entries = new(StringComparer.Ordinal);

        public Task IssueAsync(string challenge, string fingerprint, DateTimeOffset now, DateTimeOffset expires, CancellationToken ct)
        {
            entries.Add(challenge, (fingerprint, expires));
            return Task.CompletedTask;
        }

        public Task<bool> ConsumeAsync(string challenge, string fingerprint, DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult(entries.TryGetValue(challenge, out var entry)
                && entry.Fingerprint == fingerprint && entry.Expires > now && entries.Remove(challenge));
    }
}
