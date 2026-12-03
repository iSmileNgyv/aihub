using System.Net;
using System.Text.Json;
using AiHub.Modules.Tenancy.Tests;

namespace AiHub.Modules.WorkItems.Tests;

[Collection(SharedApiHost.Name)]
public sealed class PromptTemplateApiTests(AiHubApiFactory factory)
{
    private const string Templates = "/api/v1/prompt-templates";

    [Fact]
    public async Task Crud_is_scoped_to_the_owner_and_tenant()
    {
        var ws = await Workspace.CreateAsync(factory);
        var viewer = await ws.AddMemberAsync("viewer");
        var otherTenant = await viewer.CreateTenantAsync("Another workspace");
        var input = new { name = "  Summarize changes  ", prompt = "Summarize the changes.", mode = "ask" };
        var key = Guid.NewGuid().ToString();
        var (created, body) = await viewer.CallAsync(HttpMethod.Post, Templates, input, ws.TenantId, key);
        Assert.Equal(HttpStatusCode.Created, created);
        Assert.Equal("Summarize changes", body.GetProperty("name").GetString());
        var id = body.GetProperty("id").GetString();
        Assert.StartsWith("ptpl_", id, StringComparison.Ordinal);
        var url = $"{Templates}/{id}";

        var (replayed, original) = await viewer.CallAsync(HttpMethod.Post, Templates, input, ws.TenantId, key);
        Assert.Equal(HttpStatusCode.Created, replayed);
        Assert.Equal(id, original.GetProperty("id").GetString());
        Assert.Single(await ListAsync(viewer, ws.TenantId));
        Assert.Empty(await ListAsync(ws.Owner, ws.TenantId));
        Assert.Empty(await ListAsync(viewer, otherTenant));
        foreach (var (caller, tenant) in new[] { (ws.Owner, ws.TenantId), (viewer, otherTenant) })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await caller.GetAsync(url, tenant)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await caller.CallAsync(HttpMethod.Put, url, input, tenant)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await caller.CallAsync(HttpMethod.Delete, url, null, tenant)).Status);
        }

        var (updated, _) = await viewer.CallAsync(HttpMethod.Put, url, new { name = "Plan fixes", prompt = "Plan the fixes.", mode = "plan", project_id = (string?)null }, ws.TenantId);
        Assert.Equal(HttpStatusCode.OK, updated);
        var (read, template) = await viewer.GetAsync(url, ws.TenantId);
        Assert.Equal(HttpStatusCode.OK, read);
        Assert.Equal("Plan fixes", template.GetProperty("name").GetString());
        Assert.Equal("Plan the fixes.", template.GetProperty("prompt").GetString());
        Assert.Equal("plan", template.GetProperty("mode").GetString());
        Assert.Equal(JsonValueKind.Null, template.GetProperty("project_id").ValueKind);

        Assert.Equal(HttpStatusCode.NoContent, (await viewer.CallAsync(HttpMethod.Delete, url, null, ws.TenantId)).Status);
        Assert.Empty(await ListAsync(viewer, ws.TenantId));
    }

    [Fact]
    public async Task Invalid_fields_and_unknown_projects_are_rejected()
    {
        var ws = await Workspace.CreateAsync(factory);
        var (invalid, problem) = await ws.Owner.CallAsync(HttpMethod.Post, Templates,
            new { name = " ", prompt = "", mode = "deploy" }, ws.TenantId, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid);
        Assert.Equal(3, problem.GetProperty("errors").EnumerateObject().Count());
        var (unknown, _) = await ws.Owner.CallAsync(HttpMethod.Post, Templates,
            new { name = "My template", prompt = "Read the files", mode = "ask", project_id = "prj_missing" }, ws.TenantId, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.NotFound, unknown);
        Assert.Empty(await ListAsync(ws.Owner, ws.TenantId));
    }

    private static async Task<JsonElement[]> ListAsync(TestUser user, string tenant)
    {
        var (status, page) = await user.GetAsync(Templates, tenant);
        Assert.Equal(HttpStatusCode.OK, status);
        return page.GetProperty("items").EnumerateArray().ToArray();
    }
}
