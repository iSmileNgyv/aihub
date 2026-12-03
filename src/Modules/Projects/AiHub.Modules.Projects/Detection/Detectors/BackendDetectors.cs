using System.Text.RegularExpressions;

namespace AiHub.Modules.Projects.Detection.Detectors;

internal sealed class RustDetector : IStackDetector
{
    private static readonly string[] WebCrates = ["axum", "actix-web", "rocket", "warp", "poem", "tide", "salvo", "hyper"];

    public string StackId => Detection.StackIds.Rust;

    public IEnumerable<string> FilesToRead(RepoSnapshot repo, string directory) =>
        repo.HasFile(directory, "Cargo.toml")
            ? [RepoSnapshot.Join(directory, "Cargo.toml"), RepoSnapshot.Join(directory, "rust-toolchain.toml"),
                RepoSnapshot.Join(directory, "rust-toolchain"), RepoSnapshot.Join(directory, ".env")]
            : [];

    public DetectedApp? Detect(RepoSnapshot repo, string directory)
    {
        var cargo = repo.Read(directory, "Cargo.toml");
        if (!repo.HasFile(directory, "Cargo.toml") || cargo is null)
        {
            return null;
        }

        // A virtual workspace root has no code of its own; its members are detected on their own.
        if (!Regex.IsMatch(cargo, @"^\s*\[\s*package\s*\]", RegexOptions.Multiline)
            || Regex.IsMatch(cargo, @"^\s*proc-macro\s*=\s*true\b", RegexOptions.Multiline))
        {
            return null;
        }

        var hasDeclaredBinary = Regex.IsMatch(cargo, @"^\s*\[\[\s*bin\s*\]\]", RegexOptions.Multiline);
        var autoBinaries = !Regex.IsMatch(cargo, @"^\s*autobins\s*=\s*false\b", RegexOptions.Multiline);
        var bin = RepoSnapshot.Join(directory, "src/bin");
        var hasDiscoveredBinary = repo.HasFile(directory, "src/main.rs")
            || repo.Files.Any(path => path.StartsWith(bin + "/", StringComparison.Ordinal)
                && (RepoSnapshot.ParentOf(path) == bin && path.EndsWith(".rs", StringComparison.Ordinal)
                    || RepoSnapshot.ParentOf(RepoSnapshot.ParentOf(path)) == bin && RepoSnapshot.NameOf(path) == "main.rs"));
        if (!hasDeclaredBinary && !(autoBinaries && hasDiscoveredBinary))
        {
            return null;
        }

        var runtime = new Dictionary<string, string>();
        var toolchain = repo.Read(directory, "rust-toolchain.toml") ?? repo.Read(directory, "rust-toolchain");
        if (toolchain is not null && Regex.Match(toolchain, @"channel\s*=\s*""?(?<v>[\w.\-]+)""?|^(?<v>[\w.\-]+)\s*$", RegexOptions.Multiline) is { Success: true } channel)
        {
            runtime["rust"] = channel.Groups["v"].Value;
        }

        var port = DetectorSupport.PortFromEnv(repo, directory, 8080);
        var crate = WebCrates.FirstOrDefault(x => Regex.IsMatch(cargo, $@"^\s*{Regex.Escape(x)}\s*=", RegexOptions.Multiline));
        return crate is not null
            ? new DetectedApp(StackId, ServiceRoles.Backend, directory, port, true, 0.9, runtime, $"Cargo.toml ({crate})")
            : new DetectedApp(StackId, ServiceRoles.Backend, directory, port, true, 0.5, runtime, "Cargo.toml",
                "Is this Rust crate a web service?", ["backend", "ignore"]);
    }
}

internal sealed class SpringDetector : IStackDetector
{
    private static readonly string[] BuildFiles = ["build.gradle", "build.gradle.kts", "pom.xml"];

    public string StackId => Detection.StackIds.Spring;

    public IEnumerable<string> FilesToRead(RepoSnapshot repo, string directory) =>
        BuildFiles.Any(x => repo.HasFile(directory, x))
            ? [.. BuildFiles.Select(x => RepoSnapshot.Join(directory, x)), RepoSnapshot.Join(directory, ".java-version"), RepoSnapshot.Join(directory, ".env")]
            : [];

    public DetectedApp? Detect(RepoSnapshot repo, string directory)
    {
        var build = BuildFiles.Select(x => repo.Read(directory, x)).FirstOrDefault(x => x is not null);
        if (build is null || !(DetectorSupport.Contains(build, "spring-boot") || DetectorSupport.Contains(build, "org.springframework.boot")))
        {
            return null;
        }

        var runtime = new Dictionary<string, string>();
        var java = Regex.Match(build, @"JavaLanguageVersion\.of\((?<v>\d+)\)").Groups["v"].Value;
        if (java.Length == 0)
        {
            java = Regex.Match(build, @"<java\.version>(?<v>\d+)").Groups["v"].Value;
        }

        if (java.Length == 0)
        {
            java = Regex.Match(build, @"(?:sourceCompatibility|jvmTarget)\s*=\s*['""]?(?:JavaVersion\.VERSION_)?(?<v>\d+)").Groups["v"].Value;
        }

        if (java.Length == 0 && Versions.Major(repo.Read(directory, ".java-version")) is { } fromFile)
        {
            java = fromFile;
        }

        if (java.Length > 0)
        {
            runtime["java"] = java;
        }

        return new DetectedApp(StackId, ServiceRoles.Backend, directory, DetectorSupport.PortFromEnv(repo, directory, 8080), true, 0.9, runtime,
            "build file (spring-boot)");
    }
}

internal sealed class DotnetDetector : IStackDetector
{
    public string StackId => Detection.StackIds.Dotnet;

    public IEnumerable<string> FilesToRead(RepoSnapshot repo, string directory) =>
        repo.FileNamesMatching(directory, IsProject).Any()
            ? [.. repo.FileNamesMatching(directory, IsProject).Select(x => RepoSnapshot.Join(directory, x)), "global.json",
                RepoSnapshot.Join(directory, "global.json")]
            : [];

    public DetectedApp? Detect(RepoSnapshot repo, string directory)
    {
        foreach (var name in repo.FileNamesMatching(directory, IsProject))
        {
            var project = repo.Read(directory, name);
            if (project is null || !project.Contains("Microsoft.NET.Sdk.Web", StringComparison.Ordinal))
            {
                continue;
            }

            var runtime = new Dictionary<string, string>();
            var global = Regex.Match(repo.Read(directory, "global.json") ?? repo.Read(string.Empty, "global.json") ?? string.Empty,
                @"""version""\s*:\s*""(?<v>\d+\.\d+)").Groups["v"].Value;
            var framework = Regex.Match(project, @"<TargetFramework>net(?<v>\d+\.\d+)</TargetFramework>").Groups["v"].Value;
            var dotnet = global.Length > 0 ? global : framework;
            if (dotnet.Length > 0)
            {
                runtime["dotnet"] = dotnet;
            }

            return new DetectedApp(StackId, ServiceRoles.Backend, directory, DetectorSupport.PortFromEnv(repo, directory, 5000), true, 0.9, runtime,
                name);
        }

        return null;
    }

    private static bool IsProject(string name) => name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
}

internal sealed class LaravelDetector : IStackDetector
{
    public string StackId => Detection.StackIds.Laravel;

    public IEnumerable<string> FilesToRead(RepoSnapshot repo, string directory) =>
        repo.HasFile(directory, "composer.json") ? [RepoSnapshot.Join(directory, "composer.json"), RepoSnapshot.Join(directory, ".env")] : [];

    public DetectedApp? Detect(RepoSnapshot repo, string directory)
    {
        var composer = repo.Read(directory, "composer.json");
        if (composer is null || !repo.HasFile(directory, "artisan") || !composer.Contains("laravel/framework", StringComparison.Ordinal))
        {
            return null;
        }

        var runtime = new Dictionary<string, string>();
        var php = Regex.Match(composer, @"""php""\s*:\s*""[^""\d]*(?<v>\d+\.\d+)").Groups["v"].Value;
        if (php.Length > 0)
        {
            runtime["php"] = php;
        }

        return new DetectedApp(StackId, ServiceRoles.Backend, directory, DetectorSupport.PortFromEnv(repo, directory, 8000), true, 0.95, runtime,
            "composer.json + artisan");
    }
}

internal sealed class PhpDetector : IStackDetector
{
    private static readonly string[] IndexFolders = ["public", "web", "public_html", "www", "htdocs"];
    private static readonly string[] Frameworks =
        ["symfony/framework-bundle", "slim/slim", "cakephp/cakephp", "yiisoft/yii2", "codeigniter4/framework", "laminas/", "drupal/core", "mezzio/", "slim/", "roots/"];

    public string StackId => Detection.StackIds.Php;

    public IEnumerable<string> FilesToRead(RepoSnapshot repo, string directory) =>
        repo.HasFile(directory, "composer.json") ? [RepoSnapshot.Join(directory, "composer.json"), RepoSnapshot.Join(directory, ".env")] : [];

    public DetectedApp? Detect(RepoSnapshot repo, string directory)
    {
        var composer = repo.Read(directory, "composer.json");
        var hasComposer = repo.HasFile(directory, "composer.json");
        var index = IndexFolders.Select(folder => RepoSnapshot.Join(directory, folder)).Prepend(directory).Any(folder => repo.HasFile(folder, "index.php"));
        var evidence = new List<string>();
        double confidence;
        if (hasComposer)
        {
            // Laravel has its own, more precise detector; libraries are not runnable.
            if (composer is not null && (composer.Contains("laravel/framework", StringComparison.Ordinal)
                || Regex.IsMatch(composer, @"""type""\s*:\s*""(library|metapackage|composer-plugin|phpstan-extension|project-template)""")))
            {
                return null;
            }

            var framework = composer is not null && Frameworks.Any(x => composer.Contains(x, StringComparison.Ordinal));
            if (!index && !framework)
            {
                return null;
            }

            confidence = framework || index ? 0.85 : 0.6;
            evidence.Add("composer.json");
            if (index)
            {
                evidence.Add("index.php");
            }
        }
        else
        {
            // Plain PHP: an index.php at the folder itself, not a docroot folder of an app that has composer.json above it.
            if (!repo.HasFile(directory, "index.php") || HasComposerAbove(repo, directory))
            {
                return null;
            }

            confidence = 0.7;
            evidence.Add("index.php");
        }

        var runtime = new Dictionary<string, string>();
        var php = composer is null ? string.Empty : Regex.Match(composer, @"""php""\s*:\s*""[^""\d]*(?<v>\d+\.\d+)").Groups["v"].Value;
        if (php.Length > 0)
        {
            runtime["php"] = php;
        }

        return new DetectedApp(StackId, ServiceRoles.Backend, directory, DetectorSupport.PortFromEnv(repo, directory, 8000), true, confidence, runtime,
            string.Join(" + ", evidence));
    }

    private static bool HasComposerAbove(RepoSnapshot repo, string directory)
    {
        for (var parent = directory; parent.Length > 0;)
        {
            parent = RepoSnapshot.ParentOf(parent);
            if (repo.HasFile(parent, "composer.json"))
            {
                return true;
            }
        }

        return false;
    }
}

internal sealed class GoDetector : IStackDetector
{
    public string StackId => Detection.StackIds.Go;

    public IEnumerable<string> FilesToRead(RepoSnapshot repo, string directory) =>
        repo.HasFile(directory, "go.mod")
            ? [RepoSnapshot.Join(directory, "go.mod"), RepoSnapshot.Join(directory, ".env"), .. Sources(repo, directory)]
            : [];

    private static IEnumerable<string> Sources(RepoSnapshot repo, string directory) =>
        repo.FileNamesMatching(directory, name => name.EndsWith(".go", StringComparison.Ordinal)
            && !name.EndsWith("_test.go", StringComparison.Ordinal))
            .OrderBy(name => name == "main.go" ? 0 : 1)
            .ThenBy(name => name, StringComparer.Ordinal).Take(8).Select(name => RepoSnapshot.Join(directory, name));

    public DetectedApp? Detect(RepoSnapshot repo, string directory)
    {
        var mod = repo.Read(directory, "go.mod");
        if (mod is null || !Sources(repo, directory).Any(path =>
                Regex.IsMatch(repo.Read(path) ?? string.Empty, @"^\s*package\s+main\b", RegexOptions.Multiline)))
        {
            return null;
        }

        var runtime = new Dictionary<string, string>();
        var go = Regex.Match(mod ?? string.Empty, @"^go\s+(?<v>\d+\.\d+)", RegexOptions.Multiline).Groups["v"].Value;
        if (go.Length > 0)
        {
            runtime["go"] = go;
        }

        var port = DetectorSupport.PortFromEnv(repo, directory, 8080);
        return new DetectedApp(StackId, ServiceRoles.Backend, directory, port, true, 0.8, runtime, "go.mod + package main");
    }
}

internal sealed class PythonDetector : IStackDetector
{
    private static readonly string[] Manifests = ["pyproject.toml", "requirements.txt", "Pipfile", "setup.py"];
    private static readonly (string Name, int Port)[] Frameworks = [("fastapi", 8000), ("django", 8000), ("flask", 5000)];

    public string StackId => Detection.StackIds.Python;

    public IEnumerable<string> FilesToRead(RepoSnapshot repo, string directory) =>
        Manifests.Any(x => repo.HasFile(directory, x))
            ? [.. Manifests.Select(x => RepoSnapshot.Join(directory, x)), RepoSnapshot.Join(directory, ".python-version"), RepoSnapshot.Join(directory, ".env"), ".tool-versions"]
            : [];

    public DetectedApp? Detect(RepoSnapshot repo, string directory)
    {
        if (!Manifests.Any(x => repo.HasFile(directory, x)))
        {
            return null;
        }

        var text = string.Join('\n', Manifests.Select(x => repo.Read(directory, x)).Where(x => x is not null));
        var runtime = new Dictionary<string, string>();
        var python = Versions.Major(repo.Read(directory, ".python-version"), keepMinor: true)
            ?? Versions.ToolVersions(repo.Read(string.Empty, ".tool-versions"), "python")
            ?? Versions.Major(Regex.Match(text, @"requires-python\s*=\s*""(?<v>[^""]+)""").Groups["v"].Value, keepMinor: true);
        if (python is not null)
        {
            runtime["python"] = python;
        }

        foreach (var (name, defaultPort) in Frameworks)
        {
            if (Regex.IsMatch(text, $@"(?im)(^|[\s""'\[,]){name}\b"))
            {
                return new DetectedApp(StackId, ServiceRoles.Backend, directory, DetectorSupport.PortFromEnv(repo, directory, defaultPort), true, 0.85,
                    runtime, $"python manifest ({name})");
            }
        }

        return repo.HasFile(directory, "main.py") || repo.HasFile(directory, "app.py") || repo.HasFile(directory, "manage.py")
            ? new DetectedApp(StackId, ServiceRoles.Backend, directory, DetectorSupport.PortFromEnv(repo, directory, 8000), true, 0.4, runtime,
                "python manifest",
                "Is this Python project a web service?", ["backend", "ignore"])
            : null;
    }
}
