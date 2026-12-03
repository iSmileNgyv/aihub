namespace AiHub.Modules.Projects.Detection.Detectors;

internal sealed class AngularDetector : IStackDetector
{
    public string StackId => Detection.StackIds.Angular;

    public IEnumerable<string> FilesToRead(RepoSnapshot repo, string directory) =>
        repo.HasFile(directory, "angular.json")
            ? [RepoSnapshot.Join(directory, "package.json"), .. DetectorSupport.NodeFiles(directory), ".nvmrc"]
            : [];

    public DetectedApp? Detect(RepoSnapshot repo, string directory)
    {
        if (!repo.HasFile(directory, "angular.json"))
        {
            return null;
        }

        var runtime = new Dictionary<string, string>();
        var package = PackageJson.Parse(repo.Read(directory, "package.json"));
        if ((Versions.FromNodeFiles(repo, directory) ?? package?.NodeEngine()) is { } node)
        {
            runtime["node"] = node;
        }

        return new DetectedApp(StackId, ServiceRoles.Frontend, directory, DetectorSupport.PortFromEnv(repo, directory, 4200),
            true, 0.95, runtime, "angular.json");
    }
}

/// <summary>Vite apps: React and Vue are told apart by their dependency; plain Vite stays a question.</summary>
internal sealed class ViteDetector : IStackDetector
{
    public string StackId => Detection.StackIds.Vite;

    public IEnumerable<string> FilesToRead(RepoSnapshot repo, string directory) =>
        repo.HasFile(directory, "package.json")
            ? [RepoSnapshot.Join(directory, "package.json"), .. DetectorSupport.NodeFiles(directory), ".nvmrc"]
            : [];

    public DetectedApp? Detect(RepoSnapshot repo, string directory)
    {
        var package = PackageJson.Parse(repo.Read(directory, "package.json"));
        var hasConfig = repo.FileNames(directory).Any(x => x.StartsWith("vite.config.", StringComparison.Ordinal));
        if (package is null || (!package.HasDependency("vite") && !hasConfig) || package.HasDependency("next") || repo.HasFile(directory, "angular.json"))
        {
            return null;
        }

        var runtime = new Dictionary<string, string>();
        if ((Versions.FromNodeFiles(repo, directory) ?? package.NodeEngine()) is { } node)
        {
            runtime["node"] = node;
        }

        var port = DetectorSupport.PortFromEnv(repo, directory, 5173);
        if (package.HasDependency("react"))
        {
            return new DetectedApp(Detection.StackIds.ViteReact, ServiceRoles.Frontend, directory, port, true, 0.9, runtime, "package.json (vite + react)");
        }

        if (package.HasDependency("vue"))
        {
            return new DetectedApp(Detection.StackIds.ViteVue, ServiceRoles.Frontend, directory, port, true, 0.9, runtime, "package.json (vite + vue)");
        }

        return new DetectedApp(Detection.StackIds.Vite, ServiceRoles.Frontend, directory, port, true, 0.6, runtime, "package.json (vite)",
            "Which UI library does this Vite app use?", ["react", "vue", "other"]);
    }
}

internal sealed class NextDetector : IStackDetector
{
    public string StackId => Detection.StackIds.Nextjs;

    public IEnumerable<string> FilesToRead(RepoSnapshot repo, string directory) =>
        repo.HasFile(directory, "package.json")
            ? [RepoSnapshot.Join(directory, "package.json"), .. DetectorSupport.NodeFiles(directory), ".nvmrc"]
            : [];

    public DetectedApp? Detect(RepoSnapshot repo, string directory)
    {
        var package = PackageJson.Parse(repo.Read(directory, "package.json"));
        if (package is null || !package.HasDependency("next"))
        {
            return null;
        }

        var runtime = new Dictionary<string, string>();
        if ((Versions.FromNodeFiles(repo, directory) ?? package.NodeEngine()) is { } node)
        {
            runtime["node"] = node;
        }

        return new DetectedApp(StackId, ServiceRoles.Frontend, directory, DetectorSupport.PortFromEnv(repo, directory, 3000), true, 0.95, runtime,
            "package.json (next)");
    }
}

/// <summary>Express servers; other Node servers with only a start script are reported with low confidence and a question.</summary>
internal sealed class NodeServerDetector : IStackDetector
{
    public string StackId => Detection.StackIds.Node;

    public IEnumerable<string> FilesToRead(RepoSnapshot repo, string directory) =>
        repo.HasFile(directory, "package.json")
            ? [RepoSnapshot.Join(directory, "package.json"), .. DetectorSupport.NodeFiles(directory), ".nvmrc"]
            : [];

    public DetectedApp? Detect(RepoSnapshot repo, string directory)
    {
        var package = PackageJson.Parse(repo.Read(directory, "package.json"));
        if (package is null || package.HasDependency("next") || package.HasDependency("vite") || repo.HasFile(directory, "angular.json"))
        {
            return null;
        }

        var runtime = new Dictionary<string, string>();
        if ((Versions.FromNodeFiles(repo, directory) ?? package.NodeEngine()) is { } node)
        {
            runtime["node"] = node;
        }

        var port = DetectorSupport.PortFromEnv(repo, directory, 3000);
        if (package.HasDependency("express"))
        {
            return new DetectedApp(StackId, ServiceRoles.Backend, directory, port, true, 0.8, runtime, "package.json (express)");
        }

        if (package.HasDependency("fastify") || package.HasDependency("koa") || package.HasDependency("@nestjs/core"))
        {
            return new DetectedApp(StackId, ServiceRoles.Backend, directory, port, true, 0.65, runtime, "package.json (node server framework)");
        }

        var hasEntry = repo.HasFile(directory, "server.js") || repo.HasFile(directory, "index.js") || repo.HasFile(directory, "app.js");
        return package.HasScript("start") && hasEntry
            ? new DetectedApp(StackId, ServiceRoles.Backend, directory, port, true, 0.4, runtime, "package.json (start script)",
                "Is this folder a runnable Node service?", ["backend", "ignore"])
            : null;
    }
}
