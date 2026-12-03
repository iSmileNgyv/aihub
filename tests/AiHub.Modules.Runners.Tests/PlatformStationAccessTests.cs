using System.Net;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AiHub.Modules.Runners.Tests;

[Collection(SharedApiHost.Name)]
public sealed class PlatformStationAccessTests(AiHubApiFactory factory)
{
    [Theory]
    [InlineData("")]
    [InlineData("/metrics")]
    [InlineData("/projects")]
    [InlineData("/files?path=/")]
    public async Task Bound_tenant_can_read_platform_station(string suffix)
    {
        var customer = await Workspace.CreateAsync(factory);
        var other = await Workspace.CreateAsync(factory);
        var stranger = await Workspace.CreateAsync(factory);
        var runner = $"rnr_{Guid.NewGuid():N}";
        var project = $"prj_{Guid.NewGuid():N}";
        var otherProject = $"prj_{Guid.NewGuid():N}";
        var dataSource = factory.Services.GetRequiredService<NpgsqlDataSource>();

        await using var seed = dataSource.CreateCommand("""
            INSERT INTO runners.runners (id, tenant_id, name, kind, version, public_key, capabilities_json, host_os, host_arch, host_name, created_at)
            VALUES (@runner, @platform, 'Internal station', 'station', '1', 'test', '[]', 'linux', 'arm64', 'internal-host', now());
            INSERT INTO projects.projects (id, tenant_id, name, engine, runner_id, source_kind, status, profile_status, attempts, port, runtime_state, created_at)
            VALUES (@project, @tenant, 'Customer project', 'git', @runner, 'git', 'ready', 'confirmed', 0, 4200, 'stopped', now()),
                   (@otherProject, @otherTenant, 'Other project', 'git', @runner, 'git', 'ready', 'confirmed', 0, 4201, 'stopped', now());
            """);
        seed.Parameters.AddWithValue("runner", runner);
        seed.Parameters.AddWithValue("platform", PlatformStationScope.OwnerId);
        seed.Parameters.AddWithValue("project", project);
        seed.Parameters.AddWithValue("tenant", customer.TenantId);
        seed.Parameters.AddWithValue("otherProject", otherProject);
        seed.Parameters.AddWithValue("otherTenant", other.TenantId);
        await seed.ExecuteNonQueryAsync();

        var url = $"/api/v1/runners/{runner}";
        var result = await customer.Owner.GetAsync(url + suffix, customer.TenantId);
        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Owner.GetAsync(url + suffix, stranger.TenantId)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await customer.Owner.CallAsync(HttpMethod.Delete, url, tenantId: customer.TenantId)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await customer.Owner.GetAsync(url + $"/files?path=/{otherProject}", customer.TenantId)).Status);
        var list = await customer.Owner.GetAsync("/api/v1/runners", customer.TenantId);
        Assert.Equal(HttpStatusCode.OK, list.Status);
        Assert.DoesNotContain(list.Body.EnumerateArray(), entry => entry.GetProperty("id").GetString() == runner);

        switch (suffix)
        {
            case "":
                Assert.True(result.Body.GetProperty("platform_managed").GetBoolean());
                Assert.DoesNotContain("internal-host", result.Body.GetRawText(), StringComparison.Ordinal);
                break;
            case "/metrics":
                Assert.Empty(result.Body.GetProperty("series").EnumerateArray());
                break;
            case "/projects":
                Assert.Equal(project, Assert.Single(result.Body.GetProperty("projects").EnumerateArray()).GetProperty("project_id").GetString());
                break;
            case "/files?path=/":
                Assert.Equal("/" + project, Assert.Single(result.Body.GetProperty("entries").EnumerateArray()).GetProperty("path").GetString());
                const string jobs = "/api/v1/runner-jobs";
                object Tree(string id) => new { runner_id = runner, tool = "fs.tree", input = new { worktree_id = id, path = "." } };
                var dispatched = await customer.Owner.CallAsync(HttpMethod.Post, jobs, Tree(project), customer.TenantId);
                Assert.Equal(HttpStatusCode.Created, dispatched.Status);
                var jobId = dispatched.Body.GetProperty("job").GetProperty("id").GetString();
                Assert.Equal(HttpStatusCode.NotFound, (await other.Owner.GetAsync(jobs + "/" + jobId, other.TenantId)).Status);
                Assert.Equal(HttpStatusCode.NotFound, (await customer.Owner.CallAsync(HttpMethod.Post, jobs, Tree(otherProject), customer.TenantId)).Status);
                break;
        }
    }
}
