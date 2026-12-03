using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AiHub.Modules.Deploy.Tests;

internal sealed class ScriptedPlugins : IPluginHooks, IPluginDeployTargets
{
    public ConcurrentQueue<HookRequest> Hooks { get; } = new();
    public ConcurrentQueue<PluginDeployRequest> Deploys { get; } = new();
    public volatile bool DenyDeploys;

    public Task<HookOutcome> DispatchAsync(HookRequest request, CancellationToken cancellationToken)
    {
        Hooks.Enqueue(request);
        return Task.FromResult(request.Event == HookEvents.DeployBefore && DenyDeploys
            ? new HookOutcome(HookDecision.Deny, "Change freeze.", "com.example.guard", [])
            : HookOutcome.Allowed);
    }

    public Task<IReadOnlyList<PluginDeployTargetInfo>> ListAsync(string tenantId, string projectId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PluginDeployTargetInfo>>([new PluginDeployTargetInfo("custom", "Custom cloud", "com.example.guard")]);

    public Task<PluginDeployResult?> DeployAsync(PluginDeployRequest request, CancellationToken cancellationToken)
    {
        Deploys.Enqueue(request);
        return Task.FromResult<PluginDeployResult?>(new PluginDeployResult(true, "https://custom.example/live", null, ["uploaded"]));
    }
}

public sealed class DeployPluginFactory : DeployApiFactory
{
    internal ScriptedPlugins Plugins { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPluginHooks>();
            services.RemoveAll<IPluginDeployTargets>();
            services.AddSingleton<IPluginHooks>(Plugins);
            services.AddSingleton<IPluginDeployTargets>(Plugins);
        });
    }
}

public sealed class DeployPluginTests(DeployPluginFactory factory) : IClassFixture<DeployPluginFactory>
{
    private static string Base => $"/api/v1/projects/{FakeDeployStation.Project}";

    private static async Task<JsonElement> WaitAsync(TestUser user, string tenantId, string id)
    {
        for (var i = 0; i < 60; i++)
        {
            var (_, body) = await user.GetAsync($"{Base}/deployments/{id}", tenantId);
            if (body.GetProperty("status").GetString() is "live" or "failed")
            {
                return body;
            }

            await Task.Delay(500);
        }

        throw new TimeoutException("The deployment did not finish");
    }

    [Fact]
    public async Task A_plugin_can_block_a_deployment_and_is_told_how_it_ended()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var (_, envs) = await workspace.Owner.CallAsync(HttpMethod.Put, Base + "/environments", new object[] { new { name = "Staging", kind = "staging", port = 4300 } }, workspace.TenantId);
        var environment = envs[0].GetProperty("id").GetString();
        var request = new { environment_id = environment, source = new { type = "branch", name = "main" } };

        factory.Plugins.DenyDeploys = true;
        var (blocked, problem) = await workspace.Owner.CallAsync(HttpMethod.Post, Base + "/deployments", request, workspace.TenantId, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Conflict, blocked);
        Assert.Equal("plugin_denied", problem.GetProperty("code").GetString());
        Assert.Contains("Change freeze.", problem.GetRawText(), StringComparison.Ordinal);

        factory.Plugins.DenyDeploys = false;
        var (accepted, deployment) = await workspace.Owner.CallAsync(HttpMethod.Post, Base + "/deployments", request, workspace.TenantId, Guid.NewGuid().ToString());
        Assert.True(accepted == HttpStatusCode.Accepted, deployment.GetRawText());
        var done = await WaitAsync(workspace.Owner, workspace.TenantId, deployment.GetProperty("id").GetString()!);
        Assert.Equal("live", done.GetProperty("status").GetString());

        Assert.Contains(factory.Plugins.Hooks, h => h.TenantId == workspace.TenantId && h.Event == HookEvents.DeployBefore && h.ProjectId == FakeDeployStation.Project);
        var after = Assert.Single(factory.Plugins.Hooks, h => h.TenantId == workspace.TenantId && h.Event == HookEvents.DeployAfter);
        Assert.Equal("live", after.Data.GetProperty("status").GetString());
    }

    [Fact]
    public async Task An_environment_with_a_plugin_target_is_deployed_by_the_plugin()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var (emptyStatus, empty) = await workspace.Owner.GetAsync(Base + "/environments", workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, emptyStatus);
        Assert.Empty(empty.EnumerateArray());
        var (targetStatus, targets) = await workspace.Owner.GetAsync(Base + "/environments/targets", workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, targetStatus);
        var target = Assert.Single(targets.EnumerateArray());
        Assert.Equal("Custom cloud", target.GetProperty("label").GetString());
        var targetId = target.GetProperty("id").GetString();
        var (put, envs) = await workspace.Owner.CallAsync(HttpMethod.Put, Base + "/environments",
            new object[] { new { name = "Staging", kind = "staging", port = 4301, target_id = targetId } }, workspace.TenantId);
        Assert.True(put == HttpStatusCode.OK, envs.GetRawText());
        var (accepted, deployment) = await workspace.Owner.CallAsync(HttpMethod.Post, Base + "/deployments",
            new { environment_id = envs[0].GetProperty("id").GetString(), source = new { type = "branch", name = "main" } }, workspace.TenantId, Guid.NewGuid().ToString());
        Assert.True(accepted == HttpStatusCode.Accepted, deployment.GetRawText());
        var done = await WaitAsync(workspace.Owner, workspace.TenantId, deployment.GetProperty("id").GetString()!);
        Assert.True("live" == done.GetProperty("status").GetString(), done.GetRawText());
        Assert.Equal("https://custom.example/live", done.GetProperty("url").GetString());
        var request = Assert.Single(factory.Plugins.Deploys, d => d.TenantId == workspace.TenantId);
        Assert.Equal("plugin:custom", request.Target);
        Assert.Equal("main", request.RefName);
    }
}
