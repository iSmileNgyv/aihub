using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiHub.Modules.Projects.Detection;

namespace AiHub.Modules.Projects.Runtime;

internal sealed record PlannedService(string Name, string Source, bool IsApp, bool IsPreview, int? Port, int MemoryMb);

internal sealed record PlanProblem(string Service, string Code, string Message);

/// <summary>The compose file for a project plus what is needed to run it.</summary>
internal sealed record ComposePlan(string Yaml, IReadOnlyList<PlannedService> Services, IReadOnlyList<PlanProblem> Problems, int EstimateMb,
    IReadOnlyList<string> WorktreeCacheDirectories, IReadOnlyList<string> DatabaseVolumes)
{
    public PlannedService? Preview => Services.FirstOrDefault(x => x.IsPreview);
}

/// <summary>
/// Turns the saved services (<c>aihub.yaml</c>) into one compose file. App services run a dev image with the whole worktree
/// mounted at <c>/workspace</c> and a hot-reload command; databases come from images. The preview service listens on the project's
/// allocated port, published on loopback only (a reverse proxy or the local browser reaches it).
/// </summary>
internal static partial class ComposeGenerator
{
    public const string SharedDatabaseFilePath = ".aihub/shared-databases.yml";
    public const string FilePath = ".aihub/docker-compose.yml";

    /// <summary>The project's development variables. The station runs compose with <c>--project-directory</c> = the worktree, so this resolves from the worktree root like the <c>./:/workspace</c> mount.</summary>
    public const string EnvFilePath = ".aihub/app.env";
    private const string Workspace = "/workspace";

    public static ComposePlan Build(IReadOnlyList<ServiceDto> services, int previewPort, bool task = false, string? sharedNetwork = null, string? runtimeDirectory = null, string worktreeMount = ".")
    {
        var enabled = services.Where(x => x.Enabled).ToList();
        var names = new HashSet<string> { PreviewProxy.Service };
        var named = enabled.Select(x => (Service: x, Name: Unique(Slug(x.Name), names))).ToList();
        var apps = named.Where(x => x.Service.Kind == ServiceKinds.App).ToList();
        var preview = apps.FirstOrDefault(x => x.Service.Preview && x.Service.Role == ServiceRoles.Frontend);
        preview = preview == default ? apps.FirstOrDefault(x => x.Service.Preview) : preview;
        preview = preview == default ? apps.FirstOrDefault() : preview;

        var problems = new List<PlanProblem>();
        var planned = new List<PlannedService>();
        var yaml = new StringBuilder("services:\n");
        var volumes = new SortedSet<string>(StringComparer.Ordinal);
        var worktreeCaches = new SortedSet<string>(StringComparer.Ordinal);
        var databases = named.Where(x => x.Service.Kind == ServiceKinds.Service).ToList();

        var databaseVolumes = new List<string>();
        foreach (var (service, name) in sharedNetwork is null ? databases : [])
        {
            var profile = ServiceProfiles.For(service.StackId, service.Image);
            planned.Add(new PlannedService(name, service.Name, false, false, null, profile.MemoryMb));
            yaml.Append("  ").Append(name).Append(":\n    image: ").Append(Quote(profile.Image)).Append("\n    restart: \"no\"\n");
            AppendMap(yaml, "environment", profile.Env);
            if (profile.DataDir is not null)
            {
                yaml.Append("    volumes:\n      - ").Append(Quote($"{name}-data:{profile.DataDir}")).Append('\n');
                volumes.Add($"{name}-data");
                databaseVolumes.Add($"{name}-data");
            }

            if (profile.Health is not null)
            {
                yaml.Append("    healthcheck:\n      test: [\"CMD-SHELL\", ").Append(Quote(profile.Health)).Append("]\n      interval: 3s\n      timeout: 3s\n      retries: 60\n");
            }
        }

        var dependencies = (sharedNetwork is null ? databases : []).Select(x => (x.Name, Healthy: ServiceProfiles.For(x.Service.StackId, x.Service.Image).Health is not null)).ToList();
        foreach (var (service, name) in apps)
        {
            var profile = StackProfiles.For(service.StackId, service.Runtime);
            if (profile is null)
            {
                problems.Add(new PlanProblem(service.Name, "unsupported_stack",
                    $"{service.Name} has no dev runtime for stack '{service.StackId ?? "unknown"}'. Choose the stack in the services list."));
                continue;
            }

            var isPreview = preview != default && preview.Name == name;
            var port = isPreview ? previewPort : service.Port ?? profile.DefaultPort;
            var fpm = service.StackId == StackIds.Php &&
                (service.Commands?.ContainsKey("run") != true || service.Runtime?.GetValueOrDefault("mode") == "fpm");
            var webName = fpm ? Unique(name + "-nginx", names) : name;
            planned.Add(new PlannedService(webName, service.Name, true, isPreview, port, profile.MemoryMb));
            if (fpm)
            {
                planned.Add(new PlannedService(name, name, true, false, 9000, 64));
                AppendPhp(yaml, name, webName, service, profile, port, dependencies, volumes, worktreeCaches,
                    publish: !isPreview && !task, sharedNetwork is not null, runtimeDirectory, worktreeMount);
            }
            else
            {
                AppendApp(yaml, name, service, profile, port, dependencies, volumes, worktreeCaches,
                    publish: !isPreview && !task, sharedNetwork is not null, runtimeDirectory, worktreeMount);
            }
            if (isPreview)
            {
                AppendPreviewProxy(yaml, webName, port, runtimeDirectory);
            }
        }

        if (volumes.Count > 0)
        {
            yaml.Append("volumes:\n");
            foreach (var volume in volumes)
            {
                yaml.Append("  ").Append(Quote(volume)).Append(": {}\n");
            }
        }

        if (sharedNetwork is not null)
        {
            yaml.Append("networks:\n  shared-db:\n    external: true\n    name: ").Append(Quote(sharedNetwork)).Append('\n');
        }

        if (apps.Count == 0)
        {
            problems.Add(new PlanProblem(string.Empty, "no_runnable_services", "The project has no app service to run."));
        }

        return new ComposePlan(yaml.ToString(), planned, problems, planned.Sum(x => x.MemoryMb), worktreeCaches.ToArray(), databaseVolumes);
    }

    private static void AppendApp(StringBuilder yaml, string name, ServiceDto service, StackProfile profile, int port,
        List<(string Name, bool Healthy)> dependencies, SortedSet<string> volumes, SortedSet<string> worktreeCaches, bool publish, bool sharedDatabase, string? runtimeDirectory, string worktreeMount,
        string? dockerfile = null, string? customProbe = null)
    {
        var directory = string.IsNullOrWhiteSpace(service.Path) || service.Path == "." ? Workspace : $"{Workspace}/{service.Path.Trim('/')}";
        string Expand(string command) => command.Replace("{port}", port.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        var install = Expand(service.Commands?.GetValueOrDefault("install") ?? profile.Install);
        var run = Expand(service.Commands?.GetValueOrDefault("run") ?? profile.Dev);
        var migrate = service.Commands?.GetValueOrDefault("migrate") is { } migration ? $" && ( {Expand(migration)} )" : "";
        var script = $"( {install} ){migrate} && {run}";
        yaml.Append("  ").Append(name).Append(":\n");
        if (dockerfile is null)
        {
            yaml.Append("    image: ").Append(Quote(profile.Image)).Append('\n');
        }
        else
        {
            yaml.Append("    build:\n      context: .\n      dockerfile_inline: ").Append(Quote(dockerfile)).Append('\n');
        }
        yaml.Append("    working_dir: ").Append(Quote(directory)).Append('\n');
        yaml.Append("    command: [\"sh\", \"-c\", ").Append(Quote(script)).Append("]\n    restart: \"no\"\n    init: true\n");
        var env = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["PORT"] = port.ToString() };
        foreach (var (key, value) in profile.Env)
        {
            env[key] = value.Replace("{port}", port.ToString(), StringComparison.Ordinal);
        }

        AppendMap(yaml, "environment", env);
        yaml.Append("    env_file: [").Append(Quote(runtimeDirectory is null ? EnvFilePath : runtimeDirectory + "/app.env")).Append("]\n");
        if (publish)
        {
            yaml.Append("    ports:\n      - ").Append(Quote($"127.0.0.1:{port}:{port}")).Append('\n');
        }

        yaml.Append("    volumes:\n      - ").Append(Quote($"{worktreeMount}/:{Workspace}")).Append('\n');
        foreach (var cache in profile.CacheDirs)
        {
            var target = cache.StartsWith('/') ? cache : $"{directory}/{cache}";
            if (target.StartsWith(Workspace + "/", StringComparison.Ordinal))
            {
                worktreeCaches.Add(target[(Workspace.Length + 1)..]);
            }
            var volume = $"{name}-{Regex.Replace(cache.Trim('/'), "[^a-z0-9]+", "-")}";
            yaml.Append("      - ").Append(Quote($"{volume}:{target}")).Append('\n');
            volumes.Add(volume);
        }

        if (sharedDatabase)
        {
            yaml.Append("    networks:\n      default: { priority: 100, gw_priority: 100 }\n      shared-db: {}\n");
        }

        if (dependencies.Count > 0)
        {
            yaml.Append("    depends_on:\n");
            foreach (var (dependency, healthy) in dependencies)
            {
                yaml.Append("      ").Append(dependency).Append(": { condition: ").Append(healthy ? "service_healthy" : "service_started").Append(" }\n");
            }
        }

        var probe = customProbe ?? $"nc -z 127.0.0.1 {port} 2>/dev/null || bash -c 'echo > /dev/tcp/127.0.0.1/{port}' 2>/dev/null || wget -q -O /dev/null http://127.0.0.1:{port}/ 2>/dev/null";
        yaml.Append("    healthcheck:\n      test: [\"CMD-SHELL\", ").Append(Quote(probe)).Append("]\n      interval: 3s\n      timeout: 3s\n      retries: 300\n");
    }

    private static void AppendPhp(StringBuilder yaml, string name, string webName, ServiceDto service, StackProfile profile, int port,
        List<(string Name, bool Healthy)> dependencies, SortedSet<string> volumes, SortedSet<string> caches, bool publish,
        bool sharedDatabase, string? runtimeDirectory, string worktreeMount)
    {
        var version = StackProfiles.LanguageVersion(service.Runtime, "php", "8.3");
        var dockerfile = $"""
            FROM php:{version}-fpm
            RUN apt-get update && apt-get install -y --no-install-recommends git unzip && rm -rf /var/lib/apt/lists/* && docker-php-ext-install pdo_mysql
            COPY --from=composer:2 /usr/bin/composer /usr/local/bin/composer
            RUN printf '[www]\nclear_env = no\n' > /usr/local/etc/php-fpm.d/zz-aihub-env.conf
            """;
        var fpm = service with { Commands = new Dictionary<string, string>(service.Commands ?? []) { ["run"] = "exec php-fpm" } };
        AppendApp(yaml, name, fpm, profile, 9000, dependencies, volumes, caches, false, sharedDatabase, runtimeDirectory, worktreeMount,
            dockerfile, "php -r 'exit(@fsockopen(\"127.0.0.1\", 9000) ? 0 : 1);'");
        const string docroot = """
            D="$PWD"
            for d in public web public_html www htdocs; do
              if [ -f "$d/index.php" ]; then D="$PWD/$d"; break; fi
            done
            """;
        var script = docroot + "\n" + $$"""
            cat > /etc/nginx/conf.d/default.conf <<EOF
            server {
                listen {{port}};
                root "$D";
                index index.php index.html;
                location / { try_files \$uri \$uri/ /index.php?\$query_string; }
                location ~ \.php$ {
                    try_files \$uri =404;
                    include fastcgi_params;
                    fastcgi_param SCRIPT_FILENAME \$document_root\$fastcgi_script_name;
                    fastcgi_pass {{name}}:9000;
                }
                location ~ /\. { deny all; }
                location = /aihub-health { return 200; }
            }
            EOF
            exec nginx -g 'daemon off;'
            """;
        var nginx = new StackProfile(PreviewProxy.Image, "true", script, port, 64, [], new Dictionary<string, string>());
        AppendApp(yaml, webName, service with { Commands = null }, nginx, port, [(name, true)], volumes, caches,
            publish, false, runtimeDirectory, worktreeMount, customProbe: $"wget -q -O /dev/null http://127.0.0.1:{port}/aihub-health");
    }

    /// <summary>The nginx sidecar that owns the published preview port and injects the console reporter (see <see cref="PreviewProxy"/>).</summary>
    private static void AppendPreviewProxy(StringBuilder yaml, string app, int port, string? runtimeDirectory)
    {
        yaml.Append("  ").Append(PreviewProxy.Service).Append(":\n    image: ").Append(Quote(PreviewProxy.Image)).Append("\n    restart: \"no\"\n");
        yaml.Append("    ports:\n      - ").Append(Quote($"127.0.0.1:{port}:{port}")).Append('\n');
        var proxy = runtimeDirectory is null ? PreviewProxy.Directory : runtimeDirectory + "/preview-proxy";
        yaml.Append("    volumes:\n      - ").Append(Quote($"./{proxy}:/etc/nginx/conf.d:ro")).Append('\n');
        yaml.Append("    depends_on:\n      ").Append(app).Append(": { condition: service_started }\n");
    }

    private static void AppendMap(StringBuilder yaml, string key, IEnumerable<KeyValuePair<string, string>> values)
    {
        var list = values.ToList();
        if (list.Count == 0)
        {
            return;
        }

        yaml.Append("    ").Append(key).Append(":\n");
        foreach (var (name, value) in list)
        {
            yaml.Append("      ").Append(Quote(name)).Append(": ").Append(Quote(value)).Append('\n');
        }
    }

    /// <summary>A double-quoted YAML scalar; <c>$</c> is doubled so compose does not interpolate it.</summary>
    internal static string Quote(string value) => JsonSerializer.Serialize(value).Replace("$", "$$", StringComparison.Ordinal);

    internal static string Slug(string name)
    {
        var slug = NonSlug().Replace(name.ToLowerInvariant(), "-").Trim('-');
        return slug.Length == 0 ? "app" : slug.Length > 40 ? slug[..40] : slug;
    }

    private static string Unique(string slug, HashSet<string> taken)
    {
        var name = slug;
        for (var i = 2; !taken.Add(name); i++)
        {
            name = $"{slug}-{i}";
        }

        return name;
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonSlug();
}
