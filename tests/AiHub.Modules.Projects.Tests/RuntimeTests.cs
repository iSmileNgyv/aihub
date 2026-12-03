using System.Net;
using System.Text.Json;
using AiHub.Modules.Projects.Detection;
using AiHub.Modules.Projects.Runtime;
using AiHub.Modules.Tenancy.Tests;

namespace AiHub.Modules.Projects.Tests;

public sealed class RuntimeRulesTests
{
    private static ServiceDto App(string name, string stack, string path = ".", int? port = null, bool preview = true) =>
        new() { Name = name, Kind = ServiceKinds.App, Role = ServiceRoles.Frontend, StackId = stack, Path = path, Port = port, Preview = preview };

    [Fact]
    public void Compose_runs_the_preview_app_on_the_project_port_with_hot_reload()
    {
        var plan = ComposeGenerator.Build(
            [App("web", StackIds.ViteReact, "frontend"), new ServiceDto { Name = "db", Kind = ServiceKinds.Service, StackId = "postgres", Image = "postgres:17", Role = ServiceRoles.Database }], 4207);

        Assert.Empty(plan.Problems);
        Assert.Equal("web", plan.Preview!.Name);
        Assert.Contains("127.0.0.1:4207:4207", plan.Yaml, StringComparison.Ordinal);
        Assert.Contains("vite --host 0.0.0.0 --port 4207", plan.Yaml, StringComparison.Ordinal);
        Assert.Contains("/workspace/frontend", plan.Yaml, StringComparison.Ordinal);
        Assert.Contains("node:22-alpine", plan.Yaml, StringComparison.Ordinal);
        Assert.Contains("service_healthy", plan.Yaml, StringComparison.Ordinal);
        Assert.Equal(512 + 256, plan.EstimateMb);
    }

    [Fact]
    public void Preview_port_belongs_to_the_console_proxy_and_the_app_stays_unpublished()
    {
        var plan = ComposeGenerator.Build([App("web", StackIds.ViteReact), App("api", StackIds.Node, port: 3001, preview: false)], 4207);

        Assert.Empty(plan.Problems);
        var published = plan.Yaml.Split('\n').Where(line => line.TrimStart().StartsWith("- \"127.0.0.1:", StringComparison.Ordinal)).ToList();
        Assert.Equal(new[] { "127.0.0.1:3001:3001", "127.0.0.1:4207:4207" }, published.Select(line => line.Trim().TrimStart('-', ' ').Trim('"')).Order());
        var proxy = plan.Yaml[plan.Yaml.IndexOf("  aihub-preview:", StringComparison.Ordinal)..];
        Assert.Contains("127.0.0.1:4207:4207", proxy, StringComparison.Ordinal);
        Assert.Contains("/etc/nginx/conf.d:ro", proxy, StringComparison.Ordinal);
        Assert.Contains("web: { condition: service_started }", proxy, StringComparison.Ordinal);
        Assert.DoesNotContain(plan.Services, x => x.Name == PreviewProxy.Service);
        Assert.Equal("aihub-preview-2", ComposeGenerator.Build([App("aihub-preview", StackIds.Vite)], 4200).Services[0].Name);
    }

    [Fact]
    public void Proxy_config_injects_the_reporter_and_proxies_websockets_lazily()
    {
        var config = PreviewProxy.Config("web", 4207);
        Assert.Contains("listen 4207;", config, StringComparison.Ordinal);
        Assert.Contains("set $aihub_upstream web:4207;", config, StringComparison.Ordinal);
        Assert.Contains("proxy_set_header Upgrade $http_upgrade;", config, StringComparison.Ordinal);
        Assert.Contains("proxy_set_header Accept-Encoding \"\";", config, StringComparison.Ordinal);
        Assert.Contains("sub_filter '</head>'", config, StringComparison.Ordinal);
        Assert.Contains("/__aihub/preview.js", config, StringComparison.Ordinal);
        Assert.All(new[] { "addEventListener(\"error\"", "unhandledrejection", "console.error", "postMessage", "aihub-preview" },
            token => Assert.Contains(token, PreviewProxy.Script, StringComparison.Ordinal));
    }

    [Fact]
    public void Compose_escapes_dollar_signs_and_refuses_stacks_without_a_dev_runtime()
    {
        var plan = ComposeGenerator.Build([App("api", StackIds.Node), App("legacy", StackIds.Other)], 4200);
        Assert.Contains("$$(node -p", plan.Yaml, StringComparison.Ordinal);
        var problem = Assert.Single(plan.Problems);
        Assert.Equal("unsupported_stack", problem.Code);
        Assert.Equal("no_runnable_services", ComposeGenerator.Build([], 4200).Problems[0].Code);
    }

    [Fact]
    public void Disabled_services_are_left_out_and_runtime_versions_pick_the_image()
    {
        var node20 = App("web", StackIds.Vite) with { Runtime = new Dictionary<string, string> { ["node"] = "20" } };
        var plan = ComposeGenerator.Build([node20, App("old", StackIds.Angular) with { Enabled = false }], 4200);
        Assert.Contains("node:20-alpine", plan.Yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("old", plan.Yaml, StringComparison.Ordinal);
        var evil = App("web", StackIds.Vite) with { Runtime = new Dictionary<string, string> { ["node"] = "22; rm -rf" } };
        Assert.Contains("node:22-alpine", ComposeGenerator.Build([evil], 4200).Yaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Memory_guard_compares_the_estimate_with_free_memory()
    {
        const long gb = 1024L * 1024 * 1024;
        Assert.Null(MemoryGuard.Shortfall(1000, 8 * gb, 2 * gb, 0, 256));
        var short1 = MemoryGuard.Shortfall(2000, 2 * gb, gb, 0, 256);
        Assert.Equal(2000, short1!.Value.NeededMb);
        Assert.Equal(768, short1.Value.FreeMb);
        Assert.Null(MemoryGuard.Shortfall(2000, 2 * gb, gb, 1500L * 1024 * 1024, 256));
        Assert.Null(MemoryGuard.Shortfall(99999, null, null, 0, 256));
    }

    [Fact]
    public void Classifier_maps_containers_to_service_and_project_states()
    {
        var web = new PlannedService("web", "web", true, true, 4200, 512);
        Assert.Equal("starting", RuntimeClassifier.Classify(web, new ContainerInfo("web", "running", "starting", null), false).State);
        Assert.Equal("running", RuntimeClassifier.Classify(web, new ContainerInfo("web", "running", "healthy", null), false).State);
        Assert.Equal("crashed", RuntimeClassifier.Classify(web, new ContainerInfo("web", "exited", null, 1), false).State);
        Assert.Equal("stopped", RuntimeClassifier.Classify(web, new ContainerInfo("web", "exited", null, 0), false).State);
        Assert.Equal("starting", RuntimeClassifier.Classify(web, null, true).State);
        var up = new ServiceStatus("web", "app", "running", null, null);
        Assert.Equal("running", RuntimeClassifier.ProjectState("starting", [up], web));
        Assert.Equal("crashed", RuntimeClassifier.ProjectState("running", [up with { State = "crashed" }], web));
        Assert.Equal("stopped", RuntimeClassifier.ProjectState("running", [up with { State = "stopped" }], web));
        Assert.Equal("starting", RuntimeClassifier.ProjectState("starting", [up with { State = "starting" }], web));
    }

    [Fact]
    public void Log_lines_are_split_into_service_and_text()
    {
        var payload = JsonSerializer.SerializeToElement(new { @event = new { type = "log", stream = "stdout", text = "aihub-prj_x-web-1  | VITE ready in 300 ms" } });
        var line = LogLines.Parse(payload, "aihub-prj_x")!;
        Assert.Equal("web", line.Service);
        Assert.Equal("VITE ready in 300 ms", line.Text);
        var plain = LogLines.Parse(JsonSerializer.SerializeToElement(new { @event = new { stream = "stderr", text = "no prefix" } }), "aihub-prj_x")!;
        Assert.Equal(string.Empty, plain.Service);
        Assert.Equal("stderr", plain.Stream);
        Assert.Null(LogLines.Parse(JsonSerializer.SerializeToElement(new { @event = new { type = "progress" } }), "p"));
    }
}

[Collection(SharedProjectsApiHost.Name)]
public sealed class RuntimeApiTests(ProjectsApiFactory factory)
{
    private const string Projects = "/api/v1/projects";

    private static async Task<JsonElement> WaitForAsync(TestUser user, string tenantId, string id, string state)
    {
        for (var i = 0; i < 40; i++)
        {
            var (_, body) = await user.GetAsync($"{Projects}/{id}/runtime", tenantId);
            if (body.GetProperty("state").GetString() == state)
            {
                return body;
            }

            await Task.Delay(500);
        }

        throw new TimeoutException($"Runtime never became {state}");
    }

    private static async Task<string> ServiceAsync(Workspace workspace, string id)
    {
        var (_, detection) = await workspace.Owner.GetAsync($"{Projects}/{id}/detection", workspace.TenantId);
        return ComposeGenerator.Slug(detection.GetProperty("services")[0].GetProperty("name").GetString()!);
    }

    private static async Task<string> CreateReadyAsync(ProjectsApiFactory factory, Workspace workspace, string name)
    {
        factory.Station.For(workspace.TenantId).Repo = new Dictionary<string, string> { ["angular.json"] = "{}", ["package.json"] = "{}" };
        var (status, created) = await workspace.Owner.CallAsync(HttpMethod.Post, Projects,
            new { name, engine = "git", server_id = FakeStation.RunnerFor(workspace.TenantId), source = new { kind = "git", url = "https://github.com/acme/demo.git" } },
            workspace.TenantId, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Accepted, status);
        var id = created.GetProperty("id").GetString()!;
        for (var i = 0; i < 40; i++)
        {
            var (_, detection) = await workspace.Owner.GetAsync($"{Projects}/{id}/detection", workspace.TenantId);
            var (_, project) = await workspace.Owner.GetAsync($"{Projects}/{id}", workspace.TenantId);
            if (detection.GetProperty("status").GetString() == "done" && project.GetProperty("readiness")[0].GetProperty("status").GetString() == "ready")
            {
                return id;
            }

            await Task.Delay(500);
        }

        throw new TimeoutException("Project did not become ready");
    }

    [Fact]
    public async Task Start_brings_the_project_up_then_sleep_and_stop_take_it_down()
    {
        var station = factory.Station;
        var workspace = await Workspace.CreateAsync(factory);
        var fixture = station.For(workspace.TenantId);
        var owner = workspace.Owner;
        var id = await CreateReadyAsync(factory, workspace, "Vite App");
        var service = await ServiceAsync(workspace, id);

        var (status, started) = await owner.CallAsync(HttpMethod.Post, $"{Projects}/{id}/runtime/actions", new { action = "start" }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal("starting", started.GetProperty("state").GetString());

        var composeName = "aihub-" + id.ToLowerInvariant();
        bool Up(string tool, JsonElement input) => tool == "docker.compose.up" && input.GetProperty("project").GetString() == composeName;
        for (var i = 0; i < 40 && !station.Calls.Any(x => Up(x.Tool, x.Input)); i++)
        {
            await Task.Delay(250);
        }

        Assert.Single(station.Calls, x => Up(x.Tool, x.Input));
        var compose = station.Written[(id, ".aihub/docker-compose.yml")];
        Assert.Contains("ng serve --host 0.0.0.0 --port 4200", compose, StringComparison.Ordinal);

        fixture.Containers = [new { id = "c1", name = "web", image = "node", state = "running", status = "Up 2s (health: starting)", health = "starting", exit_code = (int?)null, service }];
        var (_, starting) = await owner.GetAsync($"{Projects}/{id}/runtime", workspace.TenantId);
        Assert.NotEqual("running", starting.GetProperty("state").GetString());

        fixture.Containers = [new { id = "c1", name = "web", image = "node", state = "running", status = "Up 5s (healthy)", health = "healthy", exit_code = (int?)null, service }];
        var running = await WaitForAsync(owner, workspace.TenantId, id, "running");
        Assert.Equal("http://localhost:4200", running.GetProperty("preview_url").GetString());
        Assert.Equal("running", running.GetProperty("services")[0].GetProperty("state").GetString());
        var (_, project) = await owner.GetAsync($"{Projects}/{id}", workspace.TenantId);
        Assert.Equal("http://localhost:4200", project.GetProperty("preview_url").GetString());

        await owner.CallAsync(HttpMethod.Post, $"{Projects}/{id}/runtime/actions", new { action = "sleep" }, workspace.TenantId);
        var asleep = await WaitForAsync(owner, workspace.TenantId, id, "sleeping");
        Assert.True(asleep.GetProperty("preview_url").ValueKind == JsonValueKind.Null);
        Assert.Contains(station.Calls, x => x.Tool == "docker.compose.action" && x.Input.GetProperty("project").GetString() == composeName && x.Input.GetProperty("action").GetString() == "stop");

        await owner.CallAsync(HttpMethod.Post, $"{Projects}/{id}/runtime/actions", new { action = "stop" }, workspace.TenantId);
        await WaitForAsync(owner, workspace.TenantId, id, "stopped");
        Assert.Contains(station.Calls, x => x.Tool == "docker.compose.down" && x.Input.GetProperty("project").GetString() == composeName);
    }

    [Fact]
    public async Task A_crashed_service_is_reported_and_start_is_refused_when_memory_will_not_fit()
    {
        var station = factory.Station;
        var workspace = await Workspace.CreateAsync(factory);
        var fixture = station.For(workspace.TenantId);
        var owner = workspace.Owner;
        var id = await CreateReadyAsync(factory, workspace, "Crashy");
        var service = await ServiceAsync(workspace, id);

        fixture.MemTotalBytes = 1024L * 1024 * 1024;
        fixture.MemUsedBytes = 900L * 1024 * 1024;
        var (refused, problem) = await owner.CallAsync(HttpMethod.Post, $"{Projects}/{id}/runtime/actions", new { action = "start" }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Conflict, refused);
        Assert.Equal("insufficient_memory", problem.GetProperty("code").GetString());

        fixture.MemTotalBytes = null;
        fixture.Containers = [new { id = "c9", name = "web", image = "node", state = "exited", status = "Exited (1) 2s ago", exit_code = 1, service }];
        var (accepted, _) = await owner.CallAsync(HttpMethod.Post, $"{Projects}/{id}/runtime/actions", new { action = "start" }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Accepted, accepted);
        var crashed = await WaitForAsync(owner, workspace.TenantId, id, "crashed");
        Assert.Equal("crashed", crashed.GetProperty("services")[0].GetProperty("state").GetString());
        Assert.Contains("stopped unexpectedly", crashed.GetProperty("message").GetString(), StringComparison.Ordinal);

        var (bad, _) = await owner.CallAsync(HttpMethod.Post, $"{Projects}/{id}/runtime/actions", new { action = "explode" }, workspace.TenantId);
        Assert.Equal((HttpStatusCode)422, bad);
    }
}
