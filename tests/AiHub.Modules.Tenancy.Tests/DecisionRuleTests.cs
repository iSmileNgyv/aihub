using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Tenancy.Contracts;
using AiHub.Modules.Tenancy.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.Modules.Tenancy.Tests;

/// <summary>The decision matrix of AUTHZ.md: tenant role, resource grant via user, via role, no access, non-member.</summary>
[Collection(SharedApiHost.Name)]
public sealed class DecisionRuleTests(AiHubApiFactory factory)
{
    private static readonly ResourceRef Project1 = new(TestAuthorization.ProjectType, "prj_1");
    private static readonly ResourceRef Project2 = new(TestAuthorization.ProjectType, "prj_2");

    private async Task<Decision> DecideAsync(Workspace ws, TestUser user, PermissionKey permission, ResourceRef? resource = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IAuthorizer>()
            .ExplainAsync(Subject.ForUser(ws.TenantId, user.Subject), permission, resource, CancellationToken.None);
    }

    [Fact]
    public async Task Tenant_role_grants_permission_and_applies_to_resources()
    {
        var ws = await Workspace.CreateAsync(factory);
        var member = await ws.AddMemberAsync("member");

        var owner = await DecideAsync(ws, ws.Owner, TenancyPermissions.Members.Invite);
        var onResource = await DecideAsync(ws, member, TestAuthorization.Edit, Project1);

        Assert.True(owner.Allowed);
        Assert.Equal(DecisionReason.TenantRole, owner.Reason);
        Assert.True(onResource.Allowed); // tenant level also covers a resource
        Assert.Equal(DecisionReason.TenantRole, onResource.Reason);
    }

    [Fact]
    public async Task Built_in_roles_differ_in_what_they_allow()
    {
        var ws = await Workspace.CreateAsync(factory);
        var admin = await ws.AddMemberAsync("admin");
        var member = await ws.AddMemberAsync("member");
        var viewer = await ws.AddMemberAsync("viewer");

        Assert.True((await DecideAsync(ws, admin, TenancyPermissions.Members.Invite)).Allowed);
        Assert.False((await DecideAsync(ws, admin, TenancyPermissions.Tenant.Delete)).Allowed);
        Assert.False((await DecideAsync(ws, member, TenancyPermissions.Members.Invite)).Allowed);
        Assert.True((await DecideAsync(ws, viewer, TestAuthorization.Read)).Allowed);
        Assert.False((await DecideAsync(ws, viewer, TestAuthorization.Edit)).Allowed);
    }

    [Fact]
    public async Task Grant_to_a_user_applies_only_to_that_resource()
    {
        var ws = await Workspace.CreateAsync(factory);
        var viewer = await ws.AddMemberAsync("viewer");

        Assert.False((await DecideAsync(ws, viewer, TestAuthorization.Edit, Project1)).Allowed);
        await ws.GrantAsync($"user:{viewer.Subject}", Project1.ToString(), "editor");

        var allowed = await DecideAsync(ws, viewer, TestAuthorization.Edit, Project1);
        Assert.True(allowed.Allowed);
        Assert.Equal(DecisionReason.ResourceGrant, allowed.Reason);
        Assert.False((await DecideAsync(ws, viewer, TestAuthorization.Edit, Project2)).Allowed);
        Assert.False((await DecideAsync(ws, viewer, TestAuthorization.Edit)).Allowed); // no resource -> tenant level only
    }

    [Fact]
    public async Task Grant_to_a_tenant_role_reaches_everyone_holding_the_role()
    {
        var ws = await Workspace.CreateAsync(factory);
        var reviewers = await ws.CreateRoleAsync("Reviewers");
        var holder = await ws.AddMemberAsync("viewer", reviewers);
        var other = await ws.AddMemberAsync("viewer");

        await ws.GrantAsync($"role:{reviewers}", Project1.ToString(), "editor");

        Assert.True((await DecideAsync(ws, holder, TestAuthorization.Edit, Project1)).Allowed);
        Assert.False((await DecideAsync(ws, other, TestAuthorization.Edit, Project1)).Allowed);
    }

    [Fact]
    public async Task Roles_are_additive()
    {
        var ws = await Workspace.CreateAsync(factory);
        var editors = await ws.CreateRoleAsync("Editors", TestAuthorization.Edit.Code);
        var user = await ws.AddMemberAsync("viewer", editors);

        Assert.True((await DecideAsync(ws, user, TestAuthorization.Read)).Allowed);
        Assert.True((await DecideAsync(ws, user, TestAuthorization.Edit)).Allowed);
        Assert.False((await DecideAsync(ws, user, TenancyPermissions.Members.Invite)).Allowed);
    }

    [Fact]
    public async Task Member_without_matching_role_or_grant_has_no_access()
    {
        var ws = await Workspace.CreateAsync(factory);
        var nobody = await ws.AddMemberAsync(await ws.CreateRoleAsync("Nobody"));

        var decision = await DecideAsync(ws, nobody, TestAuthorization.Read, Project1);

        Assert.False(decision.Allowed);
        Assert.Equal(DecisionReason.NoAccess, decision.Reason);
    }

    [Fact]
    public async Task Non_member_is_denied_even_with_a_resource()
    {
        var ws = await Workspace.CreateAsync(factory);
        var outsider = new TestUser(factory);

        var decision = await DecideAsync(ws, outsider, TestAuthorization.Read, Project1);

        Assert.False(decision.Allowed);
        Assert.Equal(DecisionReason.NotMember, decision.Reason);
    }

    [Fact]
    public async Task Visible_ids_filter_lists_by_grants()
    {
        var ws = await Workspace.CreateAsync(factory);
        var viewer = await ws.AddMemberAsync("viewer");
        var nobody = await ws.AddMemberAsync(await ws.CreateRoleAsync("Nobody"));
        await ws.GrantAsync($"user:{viewer.Subject}", Project1.ToString(), "editor");
        await ws.GrantAsync($"user:{viewer.Subject}", "test_project:prj_5", "editor");
        await ws.GrantAsync($"user:{nobody.Subject}", Project2.ToString(), "viewer");

        await using var scope = factory.Services.CreateAsyncScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IAuthorizer>();
        Task<VisibleResources> Visible(TestUser user, PermissionKey permission) => authorizer.VisibleIdsAsync(
            Subject.ForUser(ws.TenantId, user.Subject), permission, TestAuthorization.ProjectType, CancellationToken.None);

        var owner = await Visible(ws.Owner, TestAuthorization.Edit);
        var editable = await Visible(viewer, TestAuthorization.Edit);
        var readable = await Visible(nobody, TestAuthorization.Read);
        var outsider = await Visible(new TestUser(factory), TestAuthorization.Read);

        Assert.True(owner.All);
        Assert.False(editable.All);
        Assert.Equal("prj_1,prj_5", string.Join(',', editable.Ids.Order()));
        Assert.Equal("prj_2", string.Join(',', readable.Ids));
        Assert.False(outsider.All);
        Assert.Empty(outsider.Ids);
    }

    [Fact]
    public async Task Platform_admin_passes_without_membership_and_is_audited()
    {
        var ws = await Workspace.CreateAsync(factory);
        var admin = new TestUser(factory, AiHubApiFactory.PlatformAdminSubject);
        var normal = new TestUser(factory);

        var (adminStatus, _) = await admin.GetAsync("/api/v1/members", ws.TenantId);
        var (normalStatus, _) = await normal.GetAsync("/api/v1/members", ws.TenantId);

        Assert.Equal(System.Net.HttpStatusCode.OK, adminStatus);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, normalStatus);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
        var actions = await db.AuditLog.AsNoTracking()
            .Where(a => a.TenantId == ws.TenantId && a.UserId == AiHubApiFactory.PlatformAdminSubject)
            .Select(a => a.Action).ToListAsync();
        Assert.Contains(TenancyPermissions.Members.Read.Code, actions);
        Assert.Contains("tenant.access", actions);
        Assert.DoesNotContain(await db.AuditLog.AsNoTracking().Select(a => a.UserId).ToListAsync(), u => u == normal.Subject);
    }

    [Fact]
    public async Task Api_key_and_role_subjects_are_not_evaluated_yet()
    {
        var ws = await Workspace.CreateAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();

        var decision = await scope.ServiceProvider.GetRequiredService<IAuthorizer>().ExplainAsync(
            new Subject(ws.TenantId, SubjectKind.ApiKey, "ahk_1"), TestAuthorization.Read, null, CancellationToken.None);

        Assert.False(decision.Allowed);
        Assert.Equal(DecisionReason.Unsupported, decision.Reason);
    }
}
