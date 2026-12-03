using System.Net;

namespace AiHub.Modules.Tenancy.Tests;

[Collection(SharedApiHost.Name)]
public sealed class TenancyContractTests(AiHubApiFactory factory)
{
    [Fact]
    public async Task Member_removal_revokes_direct_grants_and_protects_the_last_owner()
    {
        var ws = await Workspace.CreateAsync(factory);
        var member = await ws.AddMemberAsync("viewer");
        await ws.GrantAsync($"user:{member.Subject}", "test_project:prj_remove", "editor");
        var before = await ws.VersionAsync();
        var forbidden = await member.CallAsync(HttpMethod.Delete, $"/api/v1/members/{ws.Owner.Subject}", tenantId: ws.TenantId);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.Status);
        var last = await ws.Owner.CallAsync(HttpMethod.Delete, $"/api/v1/members/{ws.Owner.Subject}", tenantId: ws.TenantId);
        Assert.Equal(HttpStatusCode.Conflict, last.Status);
        Assert.Equal("last_owner", last.Body.GetProperty("code").GetString());

        var removed = await ws.Owner.CallAsync(HttpMethod.Delete, $"/api/v1/members/{member.Subject}", tenantId: ws.TenantId);
        Assert.Equal(HttpStatusCode.NoContent, removed.Status);
        Assert.True(await ws.VersionAsync() > before);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync("/api/v1/members", ws.TenantId)).Status);
        var grants = await ws.Owner.GetAsync("/api/v1/grants?resource=test_project:prj_remove", ws.TenantId);
        Assert.Empty(grants.Body.EnumerateArray());
    }

    [Fact]
    public async Task Pending_invitations_can_be_listed_edited_resent_and_revoked()
    {
        var ws = await Workspace.CreateAsync(factory);
        var invited = new TestUser(factory);
        var result = await ws.Owner.CallAsync(HttpMethod.Post, "/api/v1/members",
            new { email = invited.Email, roles = new[] { "viewer" } }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Created, result.Status);
        Assert.Null(result.Body.GetProperty("user_id").GetString());
        var id = result.Body.GetProperty("invitation_id").GetString();
        Assert.StartsWith("inv_", id, StringComparison.Ordinal);
        var path = $"/api/v1/invitations/{id}";
        var list = await ws.Owner.GetAsync("/api/v1/invitations", ws.TenantId);
        var invitation = Assert.Single(list.Body.GetProperty("items").EnumerateArray());
        Assert.Equal(id, invitation.GetProperty("id").GetString());
        Assert.Equal(ws.Owner.Subject, invitation.GetProperty("invited_by").GetString());

        var edited = await ws.Owner.CallAsync(HttpMethod.Put, path, new { roles = new[] { "member" } }, ws.TenantId);
        Assert.Equal(HttpStatusCode.OK, edited.Status);
        Assert.Equal("member", Assert.Single(edited.Body.GetProperty("roles").EnumerateArray()).GetString());
        Assert.Equal(HttpStatusCode.Accepted, (await ws.Owner.CallAsync(HttpMethod.Post, path + "/resend", tenantId: ws.TenantId)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await ws.Owner.CallAsync(HttpMethod.Delete, path, tenantId: ws.TenantId)).Status);
        list = await ws.Owner.GetAsync("/api/v1/invitations", ws.TenantId);
        Assert.Empty(list.Body.GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await ws.Owner.CallAsync(HttpMethod.Post, path + "/resend", tenantId: ws.TenantId)).Status);
        Assert.Empty((await invited.GetAsync("/api/v1/me")).Body.GetProperty("tenants").EnumerateArray());
    }

    [Fact]
    public async Task First_sign_in_claims_a_pending_invitation_using_the_verified_email()
    {
        var ws = await Workspace.CreateAsync(factory);
        var invited = new TestUser(factory);
        var result = await ws.Owner.CallAsync(HttpMethod.Post, "/api/v1/members",
            new { email = invited.Email.ToUpperInvariant(), roles = new[] { "viewer" } }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Created, result.Status);
        Assert.Equal("invited", result.Body.GetProperty("status").GetString());
        Assert.Null(result.Body.GetProperty("user_id").GetString());

        var (status, body) = await invited.GetAsync("/api/v1/me");
        Assert.Equal(HttpStatusCode.OK, status);
        var tenant = Assert.Single(body.GetProperty("tenants").EnumerateArray());
        Assert.Equal(ws.TenantId, tenant.GetProperty("id").GetString());
        Assert.Equal("viewer", Assert.Single(tenant.GetProperty("roles").EnumerateArray()).GetString());

        var pending = await ws.Owner.GetAsync("/api/v1/invitations", ws.TenantId);
        Assert.Empty(pending.Body.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Permission_explanation_lists_every_matching_role_and_grant()
    {
        var ws = await Workspace.CreateAsync(factory);
        var member = await ws.AddMemberAsync("viewer");
        await ws.GrantAsync($"user:{member.Subject}", "test_project:prj_explain", "editor");
        await ws.GrantAsync("role:viewer", "test_project:prj_explain", "editor");

        var url = "/api/v1/me/permissions?resource=test_project:prj_explain";
        Assert.Empty((await member.GetAsync(url, ws.TenantId)).Body.GetProperty("sources").EnumerateArray());
        var (_, report) = await member.GetAsync(url + "&explain=true", ws.TenantId);
        var sources = report.GetProperty("sources").EnumerateArray().ToList();
        Assert.Contains(sources, row => row.GetProperty("source").GetString() == "role"
            && row.GetProperty("role_id").GetString() == "viewer");
        var grants = sources.Where(row => row.GetProperty("source").GetString() == "grant"
            && row.GetProperty("permission").GetString() == "test.projects.edit").ToList();
        Assert.Equal(2, grants.Count);
        Assert.All(grants, grant => Assert.StartsWith("grt_", grant.GetProperty("grant_id").GetString(), StringComparison.Ordinal));
        Assert.Contains(grants, grant => grant.GetProperty("via").GetString() == "role:viewer");
        Assert.Contains(grants, grant => grant.GetProperty("via").GetString() is null);
    }
}
