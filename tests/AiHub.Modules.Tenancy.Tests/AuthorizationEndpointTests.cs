using System.Net;
using System.Text.Json;

namespace AiHub.Modules.Tenancy.Tests;

/// <summary>Every authorization endpoint: happy path, 403 for a caller without the permission, and the rules around them.</summary>
[Collection(SharedApiHost.Name)]
public sealed class AuthorizationEndpointTests(AiHubApiFactory factory)
{
    private const string Api = "/api/v1";

    private static string[] Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString()!).ToArray();

    private static string Joined(JsonElement array) => string.Join(',', Strings(array).Order());

    [Fact]
    public async Task Catalog_lists_permissions_and_resource_roles()
    {
        var ws = await Workspace.CreateAsync(factory);

        var (status, body) = await ws.Owner.GetAsync($"{Api}/permissions", ws.TenantId);

        Assert.Equal(HttpStatusCode.OK, status);
        var codes = body.GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("code").GetString()).ToList();
        Assert.Contains("tenancy.members.invite", codes);
        Assert.Contains("test.projects.edit", codes);
        Assert.Contains(body.GetProperty("resource_roles").EnumerateArray(),
            r => r.GetProperty("resource_type").GetString() == "test_project" && r.GetProperty("role").GetString() == "editor");
    }

    [Fact]
    public async Task My_permissions_show_tenant_and_resource_level_access_with_a_version()
    {
        var ws = await Workspace.CreateAsync(factory);
        var viewer = await ws.AddMemberAsync("viewer");
        await ws.GrantAsync($"user:{viewer.Subject}", "test_project:prj_1", "editor");

        var (status, body) = await viewer.GetAsync($"{Api}/me/permissions?resource=test_project:prj_1", ws.TenantId);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(ws.TenantId, body.GetProperty("tenant_id").GetString());
        Assert.False(body.GetProperty("platform_admin").GetBoolean());
        Assert.True(body.GetProperty("version").GetInt64() > 0);
        Assert.Contains("test.projects.read", Strings(body.GetProperty("permissions")));
        Assert.DoesNotContain("test.projects.edit", Strings(body.GetProperty("permissions")));
        var resource = body.GetProperty("resource");
        Assert.Equal("test_project:prj_1", resource.GetProperty("ref").GetString());
        Assert.Equal("editor", Joined(resource.GetProperty("roles")));
        Assert.Contains("test.projects.edit", Strings(resource.GetProperty("permissions")));
    }

    [Fact]
    public async Task My_permissions_reject_non_members_and_malformed_resources()
    {
        var ws = await Workspace.CreateAsync(factory);
        var outsider = new TestUser(factory);

        var (outsiderStatus, problem) = await outsider.GetAsync($"{Api}/me/permissions", ws.TenantId);
        var (badStatus, _) = await ws.Owner.GetAsync($"{Api}/me/permissions?resource=nonsense", ws.TenantId);

        Assert.Equal(HttpStatusCode.Forbidden, outsiderStatus);
        Assert.Equal("forbidden", problem.GetProperty("code").GetString());
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("trace_id").GetString()));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badStatus);
    }

    [Fact]
    public async Task Roles_can_be_listed_created_changed_and_deleted()
    {
        var ws = await Workspace.CreateAsync(factory);

        var (listStatus, list) = await ws.Owner.GetAsync($"{Api}/roles", ws.TenantId);
        Assert.Equal(HttpStatusCode.OK, listStatus);
        Assert.Equal("admin,member,owner,viewer", Joined(JsonDocument.Parse(
            JsonSerializer.Serialize(list.EnumerateArray().Where(r => r.GetProperty("builtin").GetBoolean())
                .Select(r => r.GetProperty("id").GetString()))).RootElement));

        var (createStatus, created) = await ws.Owner.CallAsync(HttpMethod.Post, $"{Api}/roles",
            new { name = "Reader", description = "reads", permissions = new[] { "tenancy.members.read" } }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Created, createStatus);
        var id = created.GetProperty("id").GetString()!;
        Assert.StartsWith("rol_", id, StringComparison.Ordinal);
        Assert.False(created.GetProperty("builtin").GetBoolean());

        var (putStatus, put) = await ws.Owner.CallAsync(HttpMethod.Put, $"{Api}/roles/{id}",
            new { name = "Reader2", permissions = new[] { "tenancy.members.read", "tenancy.roles.read" } }, ws.TenantId);
        Assert.Equal(HttpStatusCode.OK, putStatus);
        Assert.Equal("Reader2", put.GetProperty("name").GetString());
        Assert.Equal(2, put.GetProperty("permissions").GetArrayLength());

        var member = await ws.AddMemberAsync(id);
        var (deleteStatus, _) = await ws.Owner.CallAsync(HttpMethod.Delete, $"{Api}/roles/{id}", null, ws.TenantId);
        Assert.Equal(HttpStatusCode.NoContent, deleteStatus);

        var (_, members) = await ws.Owner.GetAsync($"{Api}/members", ws.TenantId);
        var entry = members.GetProperty("items").EnumerateArray().Single(m => m.GetProperty("user_id").GetString() == member.Subject);
        Assert.Equal(0, entry.GetProperty("roles").GetArrayLength()); // removed from members too
    }

    [Fact]
    public async Task Role_rules_are_enforced()
    {
        var ws = await Workspace.CreateAsync(factory);
        await ws.CreateRoleAsync("Taken");

        var (builtIn, builtInBody) = await ws.Owner.CallAsync(HttpMethod.Put, $"{Api}/roles/viewer",
            new { name = "x", permissions = Array.Empty<string>() }, ws.TenantId);
        var (duplicate, duplicateBody) = await ws.Owner.CallAsync(HttpMethod.Post, $"{Api}/roles",
            new { name = "taken", permissions = Array.Empty<string>() }, ws.TenantId);
        var (unknown, unknownBody) = await ws.Owner.CallAsync(HttpMethod.Post, $"{Api}/roles",
            new { name = "Bad", permissions = new[] { "nope.nothing" } }, ws.TenantId);
        var (missing, _) = await ws.Owner.CallAsync(HttpMethod.Delete, $"{Api}/roles/rol_missing", null, ws.TenantId);

        Assert.Equal(HttpStatusCode.Conflict, builtIn);
        Assert.Equal("builtin_role_immutable", builtInBody.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Conflict, duplicate);
        Assert.Equal("role_name_taken", duplicateBody.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown);
        Assert.True(unknownBody.GetProperty("errors").EnumerateObject().Any());
        Assert.Equal(HttpStatusCode.NotFound, missing);
    }

    [Fact]
    public async Task Admin_cannot_create_a_role_with_permissions_they_do_not_hold()
    {
        var ws = await Workspace.CreateAsync(factory);
        var admin = await ws.AddMemberAsync("admin");

        var (status, body) = await admin.CallAsync(HttpMethod.Post, $"{Api}/roles",
            new { name = "Sneaky", permissions = new[] { "tenancy.billing.manage" } }, ws.TenantId);

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("forbidden", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Members_can_be_invited_listed_and_get_new_roles()
    {
        var ws = await Workspace.CreateAsync(factory);
        var email = $"new-{Guid.NewGuid():N}@example.com";

        var (inviteStatus, invited) = await ws.Owner.CallAsync(HttpMethod.Post, $"{Api}/members",
            new { email, roles = new[] { "viewer" } }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Created, inviteStatus);
        Assert.Equal("invited", invited.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, invited.GetProperty("user_id").ValueKind);

        var (dupStatus, dup) = await ws.Owner.CallAsync(HttpMethod.Post, $"{Api}/members",
            new { email = email.ToUpperInvariant(), roles = new[] { "viewer" } }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Conflict, dupStatus);
        Assert.Equal("member_exists", dup.GetProperty("code").GetString());

        var member = await ws.AddMemberAsync("viewer");
        var (putStatus, put) = await ws.Owner.CallAsync(HttpMethod.Put, $"{Api}/members/{member.Subject}/roles",
            new { roles = new[] { "member", "viewer" } }, ws.TenantId);
        Assert.Equal(HttpStatusCode.OK, putStatus);
        Assert.Equal("member,viewer", Joined(put.GetProperty("roles")));

        var (listStatus, list) = await ws.Owner.GetAsync($"{Api}/members?limit=1", ws.TenantId);
        Assert.Equal(HttpStatusCode.OK, listStatus);
        Assert.Equal(1, list.GetProperty("items").GetArrayLength());
        Assert.False(string.IsNullOrEmpty(list.GetProperty("next_cursor").GetString()));
        var (_, next) = await ws.Owner.GetAsync($"{Api}/members?limit=1&cursor={list.GetProperty("next_cursor").GetString()}", ws.TenantId);
        Assert.NotEqual(
            list.GetProperty("items")[0].GetProperty("email").GetString(),
            next.GetProperty("items")[0].GetProperty("email").GetString());

        var (_, rejected) = await ws.Owner.CallAsync(HttpMethod.Post, $"{Api}/members",
            new { email = "x@example.com", roles = new[] { "nope" } }, ws.TenantId);
        Assert.True(rejected.GetProperty("errors").TryGetProperty("roles", out _));
    }

    [Fact]
    public async Task Admin_cannot_make_someone_an_owner()
    {
        var ws = await Workspace.CreateAsync(factory);
        var admin = await ws.AddMemberAsync("admin");
        var member = await ws.AddMemberAsync("member");

        var (status, _) = await admin.CallAsync(HttpMethod.Put, $"{Api}/members/{member.Subject}/roles",
            new { roles = new[] { "owner" } }, ws.TenantId);

        Assert.Equal(HttpStatusCode.Forbidden, status);
    }

    [Fact]
    public async Task The_last_owner_cannot_be_demoted()
    {
        var ws = await Workspace.CreateAsync(factory);
        var second = await ws.AddMemberAsync("owner");

        var (first, _) = await ws.Owner.CallAsync(HttpMethod.Put, $"{Api}/members/{ws.Owner.Subject}/roles",
            new { roles = new[] { "member" } }, ws.TenantId);
        var (last, body) = await second.CallAsync(HttpMethod.Put, $"{Api}/members/{second.Subject}/roles",
            new { roles = new[] { "admin" } }, ws.TenantId);

        Assert.Equal(HttpStatusCode.OK, first); // allowed: another owner remains
        Assert.Equal(HttpStatusCode.Conflict, last);
        Assert.Equal("last_owner", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_sole_owner_cannot_demote_themselves()
    {
        var ws = await Workspace.CreateAsync(factory);

        var (status, body) = await ws.Owner.CallAsync(HttpMethod.Put, $"{Api}/members/{ws.Owner.Subject}/roles",
            new { roles = new[] { "admin" } }, ws.TenantId);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("last_owner", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Grants_can_be_created_listed_and_revoked()
    {
        var ws = await Workspace.CreateAsync(factory);
        var viewer = await ws.AddMemberAsync("viewer");
        var input = new { subject = $"user:{viewer.Subject}", resource = "test_project:prj_9", role = "editor" };

        var (createStatus, grant) = await ws.Owner.CallAsync(HttpMethod.Post, $"{Api}/grants", input, ws.TenantId);
        Assert.Equal(HttpStatusCode.Created, createStatus);
        Assert.StartsWith("grt_", grant.GetProperty("id").GetString(), StringComparison.Ordinal);
        Assert.Equal(ws.Owner.Subject, grant.GetProperty("granted_by").GetString());

        var (dupStatus, dup) = await ws.Owner.CallAsync(HttpMethod.Post, $"{Api}/grants", input, ws.TenantId);
        Assert.Equal(HttpStatusCode.Conflict, dupStatus);
        Assert.Equal("grant_exists", dup.GetProperty("code").GetString());

        var (listStatus, list) = await ws.Owner.GetAsync($"{Api}/grants?resource=test_project:prj_9", ws.TenantId);
        Assert.Equal(HttpStatusCode.OK, listStatus);
        Assert.Equal(1, list.GetArrayLength());

        var (deleteStatus, _) = await ws.Owner.CallAsync(HttpMethod.Delete,
            $"{Api}/grants/{grant.GetProperty("id").GetString()}", null, ws.TenantId);
        Assert.Equal(HttpStatusCode.NoContent, deleteStatus);
        Assert.Equal(0, (await ws.Owner.GetAsync($"{Api}/grants?resource=test_project:prj_9", ws.TenantId)).Body.GetArrayLength());
    }

    [Fact]
    public async Task Grant_input_is_validated_against_the_catalog()
    {
        var ws = await Workspace.CreateAsync(factory);
        var viewer = await ws.AddMemberAsync("viewer");

        async Task<(HttpStatusCode Status, JsonElement Body)> Post(string subject, string resource, string role) =>
            await ws.Owner.CallAsync(HttpMethod.Post, $"{Api}/grants", new { subject, resource, role }, ws.TenantId);

        var (type, typeBody) = await Post($"user:{viewer.Subject}", "spaceship:s1", "editor");
        var (role, roleBody) = await Post($"user:{viewer.Subject}", "project:p1", "emperor");
        var (stranger, strangerBody) = await Post("user:nobody-here", "project:p1", "editor");
        var (format, formatBody) = await Post("garbage", "project:p1", "editor");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, type);
        Assert.True(typeBody.GetProperty("errors").TryGetProperty("resource", out _));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, role);
        Assert.True(roleBody.GetProperty("errors").TryGetProperty("role", out _));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, stranger);
        Assert.True(strangerBody.GetProperty("errors").TryGetProperty("subject", out _));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, format);
        Assert.True(formatBody.GetProperty("errors").TryGetProperty("subject", out _));
    }

    [Fact]
    public async Task A_resource_owner_can_manage_grants_on_that_resource_only()
    {
        var ws = await Workspace.CreateAsync(factory);
        var owner = await ws.AddMemberAsync("viewer");
        var friend = await ws.AddMemberAsync("viewer");
        await ws.GrantAsync($"user:{owner.Subject}", "test_project:prj_1", "owner");

        var (own, _) = await owner.CallAsync(HttpMethod.Post, $"{Api}/grants",
            new { subject = $"user:{friend.Subject}", resource = "test_project:prj_1", role = "viewer" }, ws.TenantId);
        var (other, _) = await owner.CallAsync(HttpMethod.Post, $"{Api}/grants",
            new { subject = $"user:{friend.Subject}", resource = "test_project:prj_2", role = "viewer" }, ws.TenantId);

        Assert.Equal(HttpStatusCode.Created, own);
        Assert.Equal(HttpStatusCode.Forbidden, other);
    }

    public static TheoryData<string, string, string?> ForbiddenCalls => new()
    {
        { "GET", "/permissions", null },
        { "GET", "/roles", null },
        { "POST", "/roles", """{"name":"X","permissions":[]}""" },
        { "PUT", "/roles/rol_x", """{"name":"X","permissions":[]}""" },
        { "DELETE", "/roles/rol_x", null },
        { "GET", "/members", null },
        { "POST", "/members", """{"email":"a@example.com","roles":["viewer"]}""" },
        { "PUT", "/members/someone/roles", """{"roles":["viewer"]}""" },
        { "GET", "/grants?resource=test_project:prj_1", null },
        { "POST", "/grants", """{"subject":"user:u","resource":"test_project:prj_1","role":"viewer"}""" },
        { "DELETE", "/grants/grt_x", null },
    };

    [Theory]
    [MemberData(nameof(ForbiddenCalls))]
    public async Task Endpoints_return_403_with_actions_for_a_member_without_the_permission(string method, string path, string? json)
    {
        var ws = await Workspace.CreateAsync(factory);
        var nobody = await ws.AddMemberAsync(await ws.CreateRoleAsync("Nobody"));
        object? body = json is null ? null : JsonSerializer.Deserialize<JsonElement>(json);

        var (status, problem) = await nobody.CallAsync(new HttpMethod(method), Api + path, body, ws.TenantId);

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("forbidden", problem.GetProperty("code").GetString());
        Assert.True(problem.GetProperty("actions").GetArrayLength() > 0);
    }

    [Fact]
    public async Task Version_changes_with_every_role_grant_and_membership_change()
    {
        var ws = await Workspace.CreateAsync(factory);
        var v0 = await ws.VersionAsync();

        var role = await ws.CreateRoleAsync("Versioned");
        var v1 = await ws.VersionAsync();
        var member = await ws.AddMemberAsync("viewer");
        var v2 = await ws.VersionAsync();
        await ws.GrantAsync($"user:{member.Subject}", "test_project:prj_1", "viewer");
        var v3 = await ws.VersionAsync();
        await ws.Owner.CallAsync(HttpMethod.Delete, $"{Api}/roles/{role}", null, ws.TenantId);
        var v4 = await ws.VersionAsync();

        Assert.True(v0 < v1 && v1 < v2 && v2 < v3 && v3 < v4, $"{v0} {v1} {v2} {v3} {v4}");
        Assert.Equal(v4, await ws.VersionAsync()); // reads do not bump
    }

    [Fact]
    public async Task Cached_permissions_are_invalidated_when_a_role_changes()
    {
        var ws = await Workspace.CreateAsync(factory);
        var role = await ws.CreateRoleAsync("Lister", "tenancy.members.read");
        var user = await ws.AddMemberAsync(role);

        Assert.Equal(HttpStatusCode.OK, (await user.GetAsync($"{Api}/members", ws.TenantId)).Status); // warms the cache
        Assert.Equal(HttpStatusCode.OK, (await user.GetAsync($"{Api}/members", ws.TenantId)).Status);

        await ws.Owner.CallAsync(HttpMethod.Put, $"{Api}/roles/{role}",
            new { name = "Lister", permissions = Array.Empty<string>() }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync($"{Api}/members", ws.TenantId)).Status);

        await ws.Owner.CallAsync(HttpMethod.Put, $"{Api}/roles/{role}",
            new { name = "Lister", permissions = new[] { "tenancy.members.read" } }, ws.TenantId);
        Assert.Equal(HttpStatusCode.OK, (await user.GetAsync($"{Api}/members", ws.TenantId)).Status);
    }

    [Fact]
    public async Task Tenant_header_is_optional_for_a_single_tenant_and_required_for_several()
    {
        var ws = await Workspace.CreateAsync(factory);

        var (single, _) = await ws.Owner.GetAsync($"{Api}/members");
        await ws.Owner.CreateTenantAsync("Second");
        var (several, body) = await ws.Owner.GetAsync($"{Api}/members");

        Assert.Equal(HttpStatusCode.OK, single);
        Assert.Equal(HttpStatusCode.BadRequest, several);
        Assert.Equal("tenant_required", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Me_lists_role_ids_per_tenant()
    {
        var ws = await Workspace.CreateAsync(factory);
        var role = await ws.CreateRoleAsync("Extra");
        var user = await ws.AddMemberAsync("viewer", role);

        var (_, me) = await user.GetAsync($"{Api}/me");

        Assert.Equal($"{role},viewer", Joined(me.GetProperty("tenants")[0].GetProperty("roles")));
    }

    [Fact]
    public async Task Unverified_email_cannot_claim_an_invitation()
    {
        var ws = await Workspace.CreateAsync(factory);
        var subject = $"user-{Guid.NewGuid():N}";
        var email = $"{subject}@example.com";
        await ws.Owner.CallAsync(HttpMethod.Post, $"{Api}/members", new { email, roles = new[] { "viewer" } }, ws.TenantId);

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", TestJwt.Create(subject, email, emailVerified: false));
        var me = await client.GetAsync($"{Api}/me");
        var text = await me.Content.ReadAsStringAsync();

        Assert.Contains("\"tenants\":[]", text, StringComparison.Ordinal);
    }
}
