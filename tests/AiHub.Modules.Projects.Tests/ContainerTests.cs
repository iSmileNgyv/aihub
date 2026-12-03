using System.Net;
using System.Text.Json;
using AiHub.Modules.Projects.Containers;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.Modules.Projects.Tests;

public sealed class PublishedPortsTests
{
    [Fact]
    public void Only_published_tcp_ports_are_links_and_a_wildcard_bind_is_reached_on_loopback()
    {
        var ports = PublishedPorts.Parse(["0.0.0.0:8080->80/tcp", ":::8080->80/tcp", "3306/tcp", "10.83.0.2:8081->80/tcp", "127.0.0.1:5353->53/udp", "[::1]:9000->9000/tcp", "0.0.0.0:7000-7001->7000-7001/tcp"]);

        Assert.Equal([8080, 8081, 9000, 7000, 7001], ports.Select(x => x.Port));
        Assert.Equal(["127.0.0.1", "10.83.0.2", "::1", "127.0.0.1", "127.0.0.1"], ports.Select(x => x.Address));
        Assert.Equal(80, ports[0].ContainerPort);
        Assert.Equal(7001, ports[4].ContainerPort);
        Assert.Empty(PublishedPorts.Parse(["", "garbage", "0.0.0.0:99999->1/tcp", "0.0.0.0:9-3->1/tcp"]));
    }
}

[Collection(SharedProjectsApiHost.Name)]
public sealed class ContainerApiTests(ProjectsApiFactory factory)
{
    private const string Projects = "/api/v1/projects";
    private const string ContainerId = "a1b2c3d4e5f6a7b8";

    private async Task<(Workspace Workspace, string Id)> ReadyProjectAsync()
    {
        var workspace = await Workspace.CreateAsync(factory);
        factory.Station.For(workspace.TenantId).Repo = new Dictionary<string, string> { ["angular.json"] = "{}", ["package.json"] = "{}" };
        var (status, created) = await workspace.Owner.CallAsync(HttpMethod.Post, Projects,
            new { name = "Docker App", engine = "git", server_id = FakeStation.RunnerFor(workspace.TenantId), source = new { kind = "git", url = "https://github.com/acme/demo.git" } },
            workspace.TenantId, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Accepted, status);
        var id = created.GetProperty("id").GetString()!;
        for (var i = 0; i < 40; i++)
        {
            var (_, project) = await workspace.Owner.GetAsync($"{Projects}/{id}", workspace.TenantId);
            if (project.GetProperty("readiness")[0].GetProperty("status").GetString() == "ready") return (workspace, id);
            await Task.Delay(500);
        }

        throw new TimeoutException("Project did not become ready");
    }

    [Fact]
    public async Task Containers_are_listed_with_usage_and_ask_the_station_only_for_this_projects_compose()
    {
        var (workspace, id) = await ReadyProjectAsync();
        factory.Station.For(workspace.TenantId).Containers =
            [new { id = ContainerId, name = "aihub-x-web-1", image = "node:22", state = "running", status = "Up 5 minutes (healthy)", health = "healthy", service = "web", running_for = "5 minutes ago", ports = new[] { "127.0.0.1:4200->4200/tcp" } }];

        var (status, list) = await workspace.Owner.GetAsync($"{Projects}/{id}/containers", workspace.TenantId);

        Assert.Equal(HttpStatusCode.OK, status);
        var container = Assert.Single(list.GetProperty("containers").EnumerateArray());
        Assert.Equal("web", container.GetProperty("service").GetString());
        Assert.Equal(1.5, container.GetProperty("cpu_percent").GetDouble());
        Assert.Equal(300_000_000L, container.GetProperty("mem_bytes").GetInt64());
        Assert.Equal("5 minutes ago", container.GetProperty("running_for").GetString());
        Assert.Contains(factory.Station.Calls, call => call.Tool == "docker.ps" && call.Input.GetProperty("compose_project").GetString() == "aihub-" + id.ToLowerInvariant());
    }

    [Fact]
    public async Task Start_stop_and_restart_are_audited_and_refuse_a_foreign_container_id_or_a_bad_action()
    {
        var (workspace, id) = await ReadyProjectAsync();

        var (status, stopped) = await workspace.Owner.CallAsync(HttpMethod.Post, $"{Projects}/{id}/containers/{ContainerId}/actions", new { action = "stop" }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("exited", stopped.GetProperty("state").GetString());
        var call = Assert.Single(factory.Station.Calls, x => x.Tool == "docker.container.action" && x.Input.GetProperty("container_id").GetString() == ContainerId);
        Assert.Equal("aihub-" + id.ToLowerInvariant(), call.Input.GetProperty("compose_project").GetString());

        Assert.Equal((HttpStatusCode)422, (await workspace.Owner.CallAsync(HttpMethod.Post, $"{Projects}/{id}/containers/{ContainerId}/actions", new { action = "rm" }, workspace.TenantId)).Status);
        Assert.Equal((HttpStatusCode)422, (await workspace.Owner.CallAsync(HttpMethod.Post, $"{Projects}/{id}/containers/not-a-container/actions", new { action = "stop" }, workspace.TenantId)).Status);
        Assert.Equal((HttpStatusCode)422, (await workspace.Owner.CallAsync(HttpMethod.Post, $"{Projects}/{id}/containers/{ContainerId};reboot/actions", new { action = "stop" }, workspace.TenantId)).Status);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AiHub.Modules.Projects.Persistence.ProjectsDbContext>();
        var audit = db.ContainerAudit.Where(x => x.ProjectId == id).ToList();
        var row = Assert.Single(audit);
        Assert.Equal(ContainerActions.Stop, row.Action);
        Assert.Equal(ContainerId, row.ContainerId);
        Assert.Equal(workspace.Owner.Subject, row.ActorId);
    }

    [Fact]
    public async Task A_command_needs_step_up_is_audited_with_its_text_and_is_not_for_viewers_or_other_tenants()
    {
        var (workspace, id) = await ReadyProjectAsync();
        var url = $"{Projects}/{id}/containers/{ContainerId}/exec";

        var (status, result) = await workspace.Owner.CallAsync(HttpMethod.Post, url, new { command = "php -v" }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(0, result.GetProperty("exit_code").GetInt32());
        Assert.Equal("ran: php -v", result.GetProperty("stdout").GetProperty("text").GetString());
        Assert.Equal((HttpStatusCode)422, (await workspace.Owner.CallAsync(HttpMethod.Post, url, new { command = "  " }, workspace.TenantId)).Status);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AiHub.Modules.Projects.Persistence.ProjectsDbContext>();
            Assert.Contains(db.ContainerAudit.Where(x => x.ProjectId == id), x => x.Action == ContainerActions.Exec && x.Detail == "php -v");
        }

        var noStepUp = new TestUser(factory, workspace.Owner.Subject, autoStepUp: false);
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await noStepUp.CallAsync(HttpMethod.Post, url, new { command = "id" }, workspace.TenantId)).Status);
        Assert.DoesNotContain(factory.Station.Calls, x => x.Tool == "docker.container.exec" && x.Input.GetProperty("command").GetString() == "id");

        var viewer = await workspace.AddMemberAsync("viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.CallAsync(HttpMethod.Post, url, new { command = "id" }, workspace.TenantId)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync($"{Projects}/{id}/containers", workspace.TenantId)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.CallAsync(HttpMethod.Post, $"{Projects}/{id}/containers/{ContainerId}/actions", new { action = "stop" }, workspace.TenantId)).Status);

        var stranger = await Workspace.CreateAsync(factory);
        Assert.True((await stranger.Owner.CallAsync(HttpMethod.Post, url, new { command = "id" }, stranger.TenantId)).Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound);
        Assert.True((await stranger.Owner.GetAsync($"{Projects}/{id}/containers", stranger.TenantId)).Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_port_link_needs_the_containers_permission_and_a_tunnel_and_lists_no_links_without_one()
    {
        var (workspace, id) = await ReadyProjectAsync();
        factory.Station.For(workspace.TenantId).Containers =
            [new { id = ContainerId, name = "aihub-x-web-1", image = "node:22", state = "running", status = "Up", health = (string?)null, service = "web", running_for = "1 minute ago", ports = new[] { "127.0.0.1:4200->4200/tcp" } }];

        var (status, access) = await workspace.Owner.CallAsync(HttpMethod.Post, $"{Projects}/{id}/containers/ports/4200/access", null, workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("unavailable", access.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, access.GetProperty("entry_url").ValueKind);

        var (_, list) = await workspace.Owner.GetAsync($"{Projects}/{id}/containers", workspace.TenantId);
        Assert.Empty(list.GetProperty("containers")[0].GetProperty("links").EnumerateArray());

        var viewer = await workspace.AddMemberAsync("viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.CallAsync(HttpMethod.Post, $"{Projects}/{id}/containers/ports/4200/access", null, workspace.TenantId)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await workspace.Owner.CallAsync(HttpMethod.Post, $"{Projects}/{id}/db-admin/access", null, workspace.TenantId)).Status);
    }
}
