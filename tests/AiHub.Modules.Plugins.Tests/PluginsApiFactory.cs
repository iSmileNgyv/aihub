using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AiHub.Modules.Plugins.Tests;

internal sealed class FakeProjects : IProjectDeployInfo
{
    public const string Project = "prj_demo";

    public Task<ProjectDeployInfo?> GetAsync(string tenantId, string projectId, CancellationToken cancellationToken) =>
        Task.FromResult<ProjectDeployInfo?>(projectId != Project ? null : new ProjectDeployInfo(Project, "Demo", "rnr_" + tenantId, Project, "git", "main", 4200, []));
}

public sealed class PluginsApiFactory : AiHubApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Plugins:AllowInsecureHttp", "true");
        builder.UseSetting("Plugins:AllowPrivateNetwork", "true");
        builder.UseSetting("Plugins:RetryDelayMs", "10");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IProjectDeployInfo>();
            services.AddSingleton<IProjectDeployInfo>(new FakeProjects());
        });
    }
}
