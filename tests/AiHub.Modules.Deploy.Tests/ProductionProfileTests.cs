using AiHub.Modules.Deploy.Domain;
using AiHub.Modules.Projects.Contracts;

namespace AiHub.Modules.Deploy.Tests;

public sealed class ProductionProfileTests
{
    [Theory]
    [InlineData("angular")]
    [InlineData("vite")]
    [InlineData("vite-react")]
    [InlineData("vite-vue")]
    [InlineData("nextjs")]
    [InlineData("node")]
    [InlineData("rust")]
    [InlineData("spring")]
    [InlineData("dotnet")]
    [InlineData("laravel")]
    [InlineData("go")]
    [InlineData("python")]
    public void Detected_stacks_have_production_recipes_and_prechecks(string stack)
    {
        var app = new DeployApp("web", "frontend", stack, 4321, true, null);
        var plan = Assert.IsType<AppPlan>(ProductionProfiles.For(app));
        Assert.Equal(4321, plan.ContainerPort);
        Assert.NotEmpty(plan.Checks);
        Snapshot(stack + ".Dockerfile", plan.Dockerfile);
    }

    [Fact]
    public void Compose_keeps_database_data_separate_from_the_release_and_other_environments()
    {
        const string environment = "env_01";
        const string release = "dpl_02";
        var plan = new ReleasePlan([new("web", 3000, "/"), new("api", 8080, "/up")]);
        var databases = AihubYamlReader.ReadDatabases("""
            services:
              - { name: db, kind: postgres, version: "17" }
              - { name: cache, kind: redis, version: "7" }
              - { name: mysql, kind: mysql }
              - { name: mongo, kind: mongodb }
              - { name: sql, kind: custom, image: "mcr.microsoft.com/mssql/server:2022-latest" }
              - { name: disabled-db, kind: postgres, enabled: false }
            """);
        Snapshot("apps.yml", ReleaseFiles.Compose(plan, environment, release));
        Snapshot("gateway.caddyfile", ReleaseFiles.Gateway(plan, release));
        var compose = ReleaseFiles.DatabaseComposeFile(databases, environment);
        Snapshot("databases.yml", compose);
        Assert.NotEqual(compose, ReleaseFiles.DatabaseComposeFile(databases, "env_09"));
        Assert.DoesNotContain("ports:", compose, StringComparison.Ordinal);
    }

    [Fact]
    public void Preview_deploy_uses_staging_variables_instead_of_development()
    {
        Assert.Equal("staging", EnvKinds.VariableSet("preview"));
    }

    [Fact]
    public void Explicit_target_keeps_single_app_and_default_uses_all_apps()
    {
        var api = new DeployApp("api", "backend", "go", 8080, false, null);
        var web = new DeployApp("web", "frontend", "vite", 3000, true, null);
        var project = new ProjectDeployInfo("p", "demo", "r", "p", "git", "main", 4200, [api, web]);
        Assert.Equal([web, api], Apps.Select(project, null));
        Assert.Equal([api], Apps.Select(project, "api"));
        Assert.Empty(Apps.Select(project, "unknown"));
    }

    private static void Snapshot(string file, string actual)
    {
        var output = Environment.GetEnvironmentVariable("AIHUB_DEPLOY_UPDATE_SNAPSHOTS");
        if (output is not null)
        {
            File.WriteAllText(Path.Combine(output, file), actual);
            return;
        }

        Assert.Equal(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Snapshots", file)), actual, ignoreLineEndingDifferences: true);
    }
}
