using AiHub.Modules.Projects.Detection.Detectors;

namespace AiHub.Modules.Projects.Detection;

/// <summary>
/// Pure, station-independent detection: given the repo tree and the text of the files it asked for, decides the services.
/// Priority: existing aihub.yaml, then docker-compose, then the per-folder detectors.
/// </summary>
internal static class DetectionEngine
{
    public const int MaxDepth = 4;
    public const int MaxFilesToRead = 80;
    public const int MaxFileBytes = 64 * 1024;

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "bin", "obj", "target", "dist", "build", "out", "vendor", ".git", ".vcs", ".next", ".angular", ".idea", ".vscode",
        "venv", ".venv", "__pycache__", "coverage", "tests", "test", "__tests__", "e2e", "docs", "examples", "example",
    };

    public static IReadOnlyList<IStackDetector> Detectors { get; } =
    [
        new AngularDetector(), new NextDetector(), new ViteDetector(), new NodeServerDetector(), new RustDetector(), new SpringDetector(),
        new DotnetDetector(), new LaravelDetector(), new PhpDetector(), new GoDetector(), new PythonDetector(),
    ];

    /// <summary>Repo-relative files to read, decided from the tree alone (so the station is asked once).</summary>
    public static IReadOnlyList<string> PlanReads(RepoSnapshot tree)
    {
        var wanted = new List<string> { AihubYaml.FileName };
        wanted.AddRange(ComposeReader.FileNames);
        foreach (var directory in CandidateDirectories(tree))
        {
            wanted.AddRange(tree.FileNames(directory).Where(DatabaseDetector.IsConfigFile).Select(x => RepoSnapshot.Join(directory, x)));
            wanted.AddRange(tree.FileNames(directory).Where(x => ComposeReader.FileNames.Contains(x) || DockerfileReader.IsDockerfileName(x)).Select(x => RepoSnapshot.Join(directory, x)));
            foreach (var detector in Detectors)
            {
                wanted.AddRange(detector.FilesToRead(tree, directory));
            }
        }

        wanted.AddRange([".nvmrc", ".node-version", ".tool-versions", "global.json"]);
        return [.. wanted.Select(RepoSnapshot.Normalize).Where(tree.FileExists).Distinct(StringComparer.Ordinal).Take(MaxFilesToRead)];
    }

    public static DetectionResult Run(RepoSnapshot repo, DateTimeOffset now)
    {
        var log = new List<DetectionLogLine>();
        void Info(string message, string? path = null) => log.Add(new DetectionLogLine(now, path, "info", message));
        void Warn(string message, string? path = null) => log.Add(new DetectionLogLine(now, path, "warn", message));

        Info($"Scanned {repo.Files.Count} files in {repo.Directories.Count} folders");

        if (repo.Read(AihubYaml.FileName) is { } yaml)
        {
            if (AihubYaml.Read(yaml) is { Count: > 0 } configured)
            {
                Info("Found aihub.yaml; it takes priority over detectors", AihubYaml.FileName);
                var compose = FindCompose(repo).File;
                var resolved = compose is null ? configured : configured.Select(service => WithComposeCommand(service, compose)).ToArray();
                return Finish(resolved, log, [], ServiceSources.DevConfig, now);
            }

            Warn("aihub.yaml exists but has no readable apps; falling back to detectors", AihubYaml.FileName);
        }

        var services = new List<ServiceDto>();
        var questions = new List<DetectionQuestion>();
        var composeServices = FromCompose(repo, services, questions, log, now);
        var source = composeServices ? ServiceSources.Compose : ServiceSources.Detector;

        if (!services.Any(x => x.Kind == ServiceKinds.App))
        {
            DetectFolders(repo, services, questions, log, now);
        }

        AddDatabases(repo, services, log, now);
        return Finish(services, log, questions, source, now);
    }

    private static bool FromCompose(RepoSnapshot repo, List<ServiceDto> services, List<DetectionQuestion> questions, List<DetectionLogLine> log, DateTimeOffset now)
    {
        var (composePath, compose) = FindCompose(repo);
        if (compose is null)
        {
            return false;
        }

        log.Add(new DetectionLogLine(now, composePath, "info", "Found docker-compose; it takes priority over detectors"));
        foreach (var composeApp in compose.Apps)
        {
            var app = composeApp;
            Dictionary<string, string>? commands = app.Command is { } command ? new() { ["run"] = command } : null;
            Dictionary<string, string>? commandSources = commands is not null ? new() { ["run"] = ServiceSources.Compose } : null;
            var best = BestFor(repo, app.Path, out var ambiguous);
            var docker = app.Dockerfile is null ? null : DockerfileReader.Infer(repo.Read(app.Dockerfile));
            if (best is null && docker is not null)
            {
                var port = docker.Fpm && app.Port == 9000 ? null : app.Port;
                best = new DetectedApp(docker.StackId, ServiceRoles.Backend, app.Path, port ?? docker.Port ?? DefaultPort(docker.StackId), true, 0.8,
                    new Dictionary<string, string>(), docker.Evidence);
                app = app with { Port = null };
            }

            if (best is null)
            {
                if (app.Dockerfile is not null && repo.FileExists(app.Dockerfile))
                {
                    // It has its own image but not a stack Hub knows: keep it visible and off, never block the project on a question.
                    services.Add(new ServiceDto
                    {
                        Name = app.Name, Kind = ServiceKinds.Service, Role = ServiceRoles.Other, StackId = "custom", Port = app.Port, Preview = false,
                        Enabled = false, Confidence = 0.7, Source = ServiceSources.Compose,
                    });
                    log.Add(new DetectionLogLine(now, app.Dockerfile, "info",
                        $"Compose service '{app.Name}' builds its own image that is not a known stack; kept as a custom service (off)"));
                    continue;
                }

                services.Add(new ServiceDto
                {
                    Name = app.Name, Role = ServiceRoles.Backend, Path = app.Path, StackId = StackIds.Other, Port = app.Port, Preview = true,
                    Confidence = 0.5, NeedsInput = true, Source = ServiceSources.Compose,
                    Commands = commands, CommandSources = commandSources,
                });
                questions.Add(new DetectionQuestion(app.Name, $"Which stack does '{app.Name}' use?", StackOptions));
                log.Add(new DetectionLogLine(now, app.Path, "warn", $"Compose service '{app.Name}' builds {app.Path} but no stack was recognised"));
                continue;
            }

            services.Add(ToService(app.Name, best with { Port = app.Port ?? best.Port }, ServiceSources.Compose, ambiguous)
                with { Commands = commands, CommandSources = commandSources });
            log.Add(new DetectionLogLine(now, app.Path, "info", $"Compose service '{app.Name}': {best.StackId} ({best.Evidence})"));
        }

        foreach (var image in compose.Services)
        {
            if (ComposeReader.IsPhpImage(image.Image) && ComposeReader.KindOf(image.Image) is null)
            {
                var path = image.Path ?? string.Empty;
                var php = BestFor(repo, path, out var phpAmbiguous) ?? new DetectedApp(StackIds.Php, ServiceRoles.Backend, path, DefaultPort(StackIds.Php), true, 0.75,
                    new Dictionary<string, string>(), $"compose image {image.Image}");
                services.Add(ToService(image.Name, php, ServiceSources.Compose, phpAmbiguous));
                log.Add(new DetectionLogLine(now, composePath, "info", $"Compose service '{image.Name}': {php.StackId} ({image.Image})"));
                continue;
            }

            var kind = ComposeReader.KindOf(image.Image);
            if (kind is null)
            {
                log.Add(new DetectionLogLine(now, composePath, "info", $"Compose service '{image.Name}' uses an unrecognised image; kept as a custom service"));
                services.Add(new ServiceDto
                {
                    Name = image.Name, Kind = ServiceKinds.Service, Role = ServiceRoles.Other, StackId = "custom", Image = image.Image,
                    Preview = true, Confidence = 0.7, Source = ServiceSources.Compose,
                });
                continue;
            }

            services.Add(new ServiceDto
            {
                Name = image.Name, Kind = ServiceKinds.Service, Role = AihubYaml.RoleOfKind(kind), StackId = kind, Image = image.Image,
                Preview = true, Confidence = 0.95, Source = ServiceSources.Compose,
            });
            log.Add(new DetectionLogLine(now, composePath, "info", $"Compose service '{image.Name}': {kind}"));
        }

        return true;
    }

    /// <summary>Stacks the user can pick when a service could not be recognised.</summary>
    internal static readonly IReadOnlyList<string> StackOptions =
        [StackIds.Php, StackIds.Laravel, StackIds.Node, StackIds.Python, StackIds.Go, StackIds.Rust, StackIds.Spring, StackIds.Dotnet, StackIds.Other];

    private static int DefaultPort(string stackId) => stackId switch
    {
        StackIds.Node => 3000,
        StackIds.Go or StackIds.Rust or StackIds.Spring => 8080,
        StackIds.Dotnet => 5000,
        _ => 8000,
    };

    private static (string? Path, ComposeFile? File) FindCompose(RepoSnapshot repo)
    {
        var path = repo.Files.Where(x => ComposeReader.FileNames.Contains(RepoSnapshot.NameOf(x)) && repo.Read(x) is not null)
            .OrderBy(x => x.Count(c => c == '/')).ThenBy(x => x, StringComparer.Ordinal).FirstOrDefault();
        return path is null ? (null, null) : (path, ComposeReader.Read(RepoSnapshot.ParentOf(path), repo.Read(path)!));
    }

    private static ServiceDto WithComposeCommand(ServiceDto service, ComposeFile compose)
    {
        if (service.Kind != ServiceKinds.App || service.Commands?.ContainsKey("run") == true) return service;

        var candidates = compose.Apps.Where(app => app.Path == RepoSnapshot.Normalize(service.Path ?? ".")).ToArray();
        var match = candidates.FirstOrDefault(app => app.Name == service.Name) ?? (candidates.Length == 1 ? candidates[0] : null);
        if (match?.Command is not { } command) return service;

        return service with
        {
            Commands = new Dictionary<string, string>(service.Commands ?? []) { ["run"] = command },
            CommandSources = new Dictionary<string, string>(service.CommandSources ?? []) { ["run"] = ServiceSources.Compose },
        };
    }

    private static void DetectFolders(RepoSnapshot repo, List<ServiceDto> services, List<DetectionQuestion> questions, List<DetectionLogLine> log, DateTimeOffset now)
    {
        foreach (var directory in CandidateDirectories(repo).OrderBy(x => x.Count(c => c == '/')).ThenBy(x => x, StringComparer.Ordinal))
        {
            var best = BestFor(repo, directory, out var ambiguous);
            if (best is null)
            {
                continue;
            }

            var name = UniqueName(Naming(best), services);
            var service = ToService(name, best, ServiceSources.Detector, ambiguous);
            services.Add(service);
            var where = directory.Length == 0 ? "repository root" : directory;
            log.Add(new DetectionLogLine(now, directory.Length == 0 ? null : directory, service.NeedsInput ? "warn" : "info",
                $"{best.StackId} in {where} ({best.Evidence}), confidence {best.Confidence:0.00}"));
            if (service.NeedsInput)
            {
                questions.Add(new DetectionQuestion(name, best.Question ?? $"Is '{where}' a {best.StackId} app? Pick the right stack.",
                    best.Options ?? [best.StackId, StackIds.Other]));
            }
        }
    }

    private static void AddDatabases(RepoSnapshot repo, List<ServiceDto> services, List<DetectionLogLine> log, DateTimeOffset now)
    {
        foreach (var database in DatabaseDetector.Detect(repo))
        {
            if (services.Any(x => x.Kind == ServiceKinds.Service && x.StackId == database.Engine))
            {
                continue;
            }

            services.Add(new ServiceDto
            {
                Name = UniqueName(database.Name, services), Kind = ServiceKinds.Service, Role = database.Role, StackId = database.Engine,
                Image = database.Image, Preview = true, Confidence = 0.8, Source = ServiceSources.Detector,
            });
            log.Add(new DetectionLogLine(now, database.Evidence, "info", $"{database.Engine} connection found in {database.Evidence}"));
        }
    }

    private static DetectionResult Finish(IReadOnlyList<ServiceDto> services, List<DetectionLogLine> log, List<DetectionQuestion> questions,
        string source, DateTimeOffset now)
    {
        var ordered = services
            .OrderBy(x => x.Kind == ServiceKinds.Service ? 1 : 0)
            .ThenBy(x => x.Role == ServiceRoles.Frontend ? 0 : 1)
            .ToList();
        if (ordered.Count == 0 || ordered.All(x => x.Kind == ServiceKinds.Service))
        {
            questions.Add(new DetectionQuestion(string.Empty, "No runnable app was recognised. Describe it or let AI set it up.", []));
            log.Add(new DetectionLogLine(now, null, "warn", "No runnable app recognised"));
        }

        var needsInput = questions.Count > 0 || ordered.Any(x => x.NeedsInput);
        var apps = ordered.Where(x => x.Kind == ServiceKinds.App).ToList();
        var confidence = apps.Count == 0 ? 0 : apps.Min(x => x.Confidence);
        return new DetectionResult(needsInput ? DetectionStatuses.NeedsInput : DetectionStatuses.Done, Math.Round(confidence, 2), ordered, log, questions, source);
    }

    private static ServiceDto ToService(string name, DetectedApp app, string source, bool ambiguous)
    {
        var needsInput = ambiguous || app.Question is not null || app.Confidence < 0.6;
        return new ServiceDto
        {
            Name = AihubYaml.Slug(name, "app"),
            Kind = ServiceKinds.App,
            Role = app.Role,
            Path = app.Path.Length == 0 ? "." : app.Path,
            StackId = app.StackId,
            Port = app.Port,
            Preview = app.Preview,
            Confidence = app.Confidence,
            NeedsInput = needsInput,
            Source = source,
            Runtime = app.Runtime.Count > 0 ? app.Runtime : null,
        };
    }

    private static DetectedApp? BestFor(RepoSnapshot repo, string directory, out bool ambiguous)
    {
        var hits = Detectors.Select(x => x.Detect(repo, directory)).OfType<DetectedApp>().OrderByDescending(x => x.Confidence).ToList();
        ambiguous = hits.Count > 1 && hits[0].StackId != hits[1].StackId && hits[0].Confidence - hits[1].Confidence < 0.1;
        return hits.FirstOrDefault();
    }

    private static string Naming(DetectedApp app) =>
        app.Path.Length > 0 ? RepoSnapshot.NameOf(app.Path) : app.Role == ServiceRoles.Frontend ? "web" : "api";

    private static string UniqueName(string wanted, IEnumerable<ServiceDto> existing)
    {
        var taken = existing.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        var name = AihubYaml.Slug(wanted, "app");
        for (var i = 2; taken.Contains(name); i++)
        {
            name = $"{AihubYaml.Slug(wanted, "app", 27)}-{i}";
        }

        return name;
    }

    private static IEnumerable<string> CandidateDirectories(RepoSnapshot repo) =>
        repo.Directories.Where(directory => directory.Length == 0
            || (directory.Count(c => c == '/') < MaxDepth && !directory.Split('/').Any(IgnoredDirectories.Contains)));
}
