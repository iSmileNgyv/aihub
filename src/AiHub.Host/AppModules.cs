using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Approvals;
using AiHub.Modules.Deploy;
using AiHub.Modules.Tasks;
using AiHub.Modules.Tests;
using AiHub.Modules.Agents;
using AiHub.Modules.Models;
using AiHub.Modules.Plugins;
using AiHub.Modules.Projects;
using AiHub.Modules.Repos;
using AiHub.Modules.Resources;
using AiHub.Modules.Runners;
using AiHub.Modules.Tenancy;
using AiHub.Modules.WorkItems;

namespace AiHub.Host;

/// <summary>The modules composed into this deployment. Add new modules here.</summary>
internal static class AppModules
{
    public static IReadOnlyList<IModule> All { get; } = [new TenancyModule(), new ModelsModule(), new RunnersModule(), new ProjectsModule(), new ReposModule(), new AgentsModule(), new ApprovalsModule(), new TasksModule(), new WorkItemsModule(), new DeployModule(), new TestsModule(), new PluginsModule(), new ResourcesModule()];
}
