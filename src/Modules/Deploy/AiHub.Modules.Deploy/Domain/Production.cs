using YamlDotNet.Serialization;

namespace AiHub.Modules.Deploy.Domain;

internal sealed record YamlApp(IReadOnlyDictionary<string, string> Commands, int? Port, string? Health);

internal static class AihubYamlReader
{
    /// <summary>Reads the commands, port and health path of one app from a repository's <c>aihub.yaml</c> (null when absent or unreadable).</summary>
    public static YamlApp? ReadApp(string? yaml, string appName)
    {
        if (string.IsNullOrWhiteSpace(yaml))
        {
            return null;
        }

        try
        {
            var root = new DeserializerBuilder().Build().Deserialize<Dictionary<string, object?>>(yaml);
            if (root is null || !root.TryGetValue("apps", out var apps) || apps is not List<object?> list)
            {
                return null;
            }

            foreach (var item in list.OfType<Dictionary<object, object?>>())
            {
                if (!item.TryGetValue("name", out var name) || !string.Equals(name?.ToString(), appName, StringComparison.Ordinal))
                {
                    continue;
                }

                var commands = item.TryGetValue("commands", out var raw) && raw is Dictionary<object, object?> map
                    ? map.Where(x => x.Value is not null).ToDictionary(x => x.Key.ToString()!, x => x.Value!.ToString()!)
                    : [];
                int? port = item.TryGetValue("port", out var p) && int.TryParse(p?.ToString(), out var parsed) ? parsed : null;
                var health = item.TryGetValue("health", out var h) ? h?.ToString() : null;
                return new YamlApp(commands, port, health is { Length: > 0 } && health[0] == '/' ? health : null);
            }
        }
        catch (YamlDotNet.Core.YamlException)
        {
            return null;
        }

        return null;
    }
    public static IReadOnlyList<ReleaseDatabase> ReadDatabases(string? yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
        {
            return [];
        }

        try
        {
            var root = new DeserializerBuilder().Build().Deserialize<Dictionary<string, object?>>(yaml);
            if (root?.GetValueOrDefault("services") is not List<object?> services)
            {
                return [];
            }

            return services.OfType<Dictionary<object, object?>>()
                .Where(x => !string.Equals(x.GetValueOrDefault("enabled")?.ToString(), "false", StringComparison.OrdinalIgnoreCase))
                .Select(x =>
                {
                    var kind = x.GetValueOrDefault("kind")?.ToString();
                    var image = x.GetValueOrDefault("image")?.ToString();
                    if (kind == "custom" && image?.StartsWith("mcr.microsoft.com/mssql/server:", StringComparison.Ordinal) == true)
                    {
                        kind = "mssql";
                    }

                    var name = x.GetValueOrDefault("name")?.ToString();
                    var version = x.GetValueOrDefault("version")?.ToString() ?? image?.Split(':').LastOrDefault();
                    return new ReleaseDatabase(name ?? "", kind ?? "", version);
                })
                .Where(x => x.Kind is "postgres" or "mysql" or "redis" or "mongodb" or "mssql")
                .Select(x => x.Version is { } v && !System.Text.RegularExpressions.Regex.IsMatch(v, @"^[0-9][a-zA-Z0-9_.-]{0,39}$")
                    ? x with { Version = null } : x)
                .ToList();
        }
        catch (YamlDotNet.Core.YamlException)
        {
            return [];
        }
    }

}

/// <summary>Shell building blocks. Every user-influenced value goes through <see cref="Quote"/>; secrets never appear in a command line.</summary>
internal static class Sh
{
    public static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>Common prefix: strict mode, a HOME (the station starts commands with an empty environment) and the usual Docker locations.</summary>
    public const string Prelude =
        "set -eu; export HOME=\"$(eval echo ~\"$(id -un)\")\"; export PATH=\"$PATH:/usr/local/bin:/opt/homebrew/bin:/Applications/Docker.app/Contents/Resources/bin\"; " +
        "export AIHUB_UID=\"$(id -u)\" AIHUB_GID=\"$(id -g)\"; ";
}

internal static class DeployNames
{
    public static string Release(string deploymentId) => "releases/" + deploymentId;

    /// <summary>Compose project of the environment's live release; Docker needs lower-case names.</summary>
    public static string Compose(string environmentId) => "aihub-dpl-" + environmentId.Replace("env_", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    public static string ReleaseProject(string environmentId, string releaseId) => Compose(environmentId) + "-" + releaseId.ToLowerInvariant().Replace('_', '-');
    public static string Network(string environmentId) => Compose(environmentId) + "-net";
    public static string Gateway(string environmentId) => Compose(environmentId) + "-gateway";
    public static string Databases(string environmentId) => Compose(environmentId) + "-db";
    public static string ImagePrefix(string environmentId, string releaseId) => ReleaseProject(environmentId, releaseId);
    public static string Image(string environmentId, string releaseId, string app) => ImagePrefix(environmentId, releaseId) + ":" + app;
    public static string Upstream(string releaseId, string app) =>
        "app-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(releaseId + "/" + app)))[..32];

    public const string ComposeFile = ".aihub-compose.yml";
}

internal static class ProductionScripts
{
    /// <summary>Unpacks a revision of the project's repository into a new release directory (no clone, no network) and prints <c>AIHUB_COMMIT=&lt;sha&gt;</c>.</summary>
    public static string Checkout(string projectWorktree, string release, string revision) =>
        Sh.Prelude +
        $"REL={Sh.Quote(release)}; rm -rf \"$REL\"; mkdir -p \"$REL/source\"; " +
        $"COMMIT=$(git -C ../{Sh.Quote(projectWorktree)} rev-parse --verify {Sh.Quote(revision + "^{commit}")}); " +
        $"git -C ../{Sh.Quote(projectWorktree)} archive --format=tar \"$COMMIT\" > \"$REL/source.tar\"; tar -xf \"$REL/source.tar\" -C \"$REL/source\"; rm \"$REL/source.tar\"; echo \"AIHUB_COMMIT=$COMMIT\"";

    public static string CheckSource(string worktree, string revision, IReadOnlyList<AppPlan> plans) =>
        Sh.Prelude + $"TMP=$(mktemp -d); trap 'rm -rf \"$TMP\"' EXIT; " +
        $"git -C ../{Sh.Quote(worktree)} rev-parse --verify {Sh.Quote(revision + "^{commit}")} > \"$TMP/commit\"; " +
        $"git -C ../{Sh.Quote(worktree)} archive --format=tar \"$(cat \"$TMP/commit\")\" > \"$TMP/source.tar\"; " +
        "mkdir \"$TMP/source\"; tar -xf \"$TMP/source.tar\" -C \"$TMP/source\"; find \"$TMP/source\" -type l -exec rm {} +; " +
        "echo \"AIHUB_COMMIT=$(cat \"$TMP/commit\")\"; " +
        string.Join("; ", plans.Select((plan, index) =>
            $"(cd \"$TMP/source\"/{Sh.Quote(plan.Path)} 2>/dev/null && {Checks(plan, index)}) || echo AIHUB_PATH_{index}=missing")) +
        (plans.Count == 0 ? "" : "; ") +
        "find \"$TMP/source\" -type d \\( -name migrations -o -name migrate \\) | grep -q . && echo AIHUB_MIGRATIONS=1; " +
        "echo AIHUB_PROBE_DONE";

    private static string Checks(AppPlan plan, int index) => string.Join("; ", plan.Checks.Select(check =>
        $"if ! ( {check.Condition} ) >/dev/null 2>&1; then echo AIHUB_CHECK_{index}={check.Code}; fi")) + "; true";

    public const string ManifestMarker = "AIHUB_MANIFEST=";

    public static string ReadManifest(string worktree, string revision) =>
        Sh.Prelude +
        $"cd ../{Sh.Quote(worktree)}; COMMIT=$(git rev-parse --verify {Sh.Quote(revision + "^{commit}")}); " +
        "echo \"AIHUB_COMMIT=$COMMIT\"; " +
        // Encode and wrap, so large manifests can be reconstructed from the station's log events.
        $"git show \"$COMMIT:aihub.yaml\" 2>/dev/null | base64 | tr -d '\\r\\n' | fold -w 256 | sed 's/^/{ManifestMarker}/'; echo";

    public static string WriteEnv(string path) =>
        Sh.Prelude + $"umask 077; printf '%s' \"$AIHUB_ENV_FILE\" > {Sh.Quote(path)}; chmod 600 {Sh.Quote(path)}";

    public static string Build(string folder, string dockerfile, string image, bool dependencies) =>
        Sh.Prelude + $"cd {Sh.Quote(folder)}; docker build -f {Sh.Quote(dockerfile)} " +
        (dependencies ? "--target dependencies " : $"-t {Sh.Quote(image)} ") + "./source";

    public static string EnsureNetwork(string environmentId) =>
        Sh.Prelude + $"docker network inspect {Sh.Quote(DeployNames.Network(environmentId))} >/dev/null 2>&1 || " +
        $"docker network create {Sh.Quote(DeployNames.Network(environmentId))}";

    private static string Compose(string folder, string project) =>
        $"docker compose --project-directory {Sh.Quote(folder)} -p {Sh.Quote(project)} -f {Sh.Quote(folder + "/" + DeployNames.ComposeFile)}";

    public static string Up(string folder, string project) =>
        Sh.Prelude + Compose(folder, project) + " up -d --pull never";

    public static string Databases(string environmentId) =>
        Sh.Prelude + $"docker compose -p {Sh.Quote(DeployNames.Databases(environmentId))} -f {ReleaseFiles.DatabaseCompose} up -d --no-recreate --wait --wait-timeout 120";

    public static string Migrate(string folder, string project, string name, string command) =>
        Sh.Prelude + Compose(folder, project) + $" run --rm --no-deps --entrypoint sh {Sh.Quote(name)} -c {Sh.Quote(command)}";

    public static string Health(string folder, string project, ReleaseApp app, int attempts, int intervalSeconds) =>
        Sh.Prelude + $"PORT=$({Compose(folder, project)} port {Sh.Quote(app.Name)} {app.Port}); " +
        $"URL=\"http://$PORT\"{Sh.Quote(app.HealthPath)}; i=1; while [ \"$i\" -le {attempts} ]; do " +
        "CODE=$(curl --globoff -s -o /dev/null -w '%{http_code}' --max-time 5 \"$URL\" || true); echo \"attempt $i: GET $URL -> HTTP ${CODE:-000}\"; " +
        $"case \"$CODE\" in 2??) exit 0;; esac; i=$((i+1)); sleep {intervalSeconds}; done; " +
        "echo 'the app did not answer with HTTP 2xx'; exit 1";

    public static string Switch(string environmentId, string releaseId, int port)
    {
        var folder = DeployNames.Release(releaseId);
        var gateway = Sh.Quote(DeployNames.Gateway(environmentId));
        var legacy = "AIHUB_PORT=" + port + " docker compose -p " + Sh.Quote(DeployNames.Compose(environmentId)) + " -f \"$PREV/" + DeployNames.ComposeFile + "\"";
        return Sh.Prelude +
            $"REL={Sh.Quote(folder)}; PREV=$(readlink current 2>/dev/null || true); mkdir -p gateway; " +
            $"cp \"$REL/{ReleaseFiles.GatewayConfig}\" gateway/next; " +
            $"docker run --rm --mount \"type=bind,src=$PWD/gateway,dst=/routes,readonly\" {ReleaseFiles.GatewayImage} caddy validate --config /routes/next --adapter caddyfile; " +
            "LEGACY=0; CREATED=0; RELOADED=0; " +
            $"restore() {{ if [ \"$CREATED\" = 1 ]; then docker rm -f {gateway} >/dev/null 2>&1 || true; " +
            $"elif [ \"$RELOADED\" = 1 ] && [ -n \"$PREV\" ]; then cp \"$PREV/{ReleaseFiles.GatewayConfig}\" gateway/Caddyfile; " +
            $"docker exec {gateway} caddy reload --config /routes/Caddyfile --adapter caddyfile; fi; " +
            $"if [ \"$LEGACY\" = 1 ]; then {legacy} up -d; fi; rm -f current.next; }}; trap restore EXIT; trap 'exit 1' HUP INT TERM; " +
            "rm -f current.next; ln -s \"$REL\" current.next; " +
            $"if docker inspect {gateway} >/dev/null 2>&1; then docker start {gateway} >/dev/null; " +
            $"docker exec {gateway} caddy reload --config /routes/next --adapter caddyfile; RELOADED=1; mv -f gateway/next gateway/Caddyfile; " +
            "else " +
            $"if [ -n \"$PREV\" ] && [ ! -f \"$PREV/{ReleaseFiles.Metadata}\" ]; then LEGACY=1; {legacy} down; fi; " +
            $"mv -f gateway/next gateway/Caddyfile; CREATED=1; docker run -d --name {gateway} --restart unless-stopped " +
            $"--network {Sh.Quote(DeployNames.Network(environmentId))} -p 127.0.0.1:{port}:8080 " +
            $"--mount \"type=bind,src=$PWD/gateway,dst=/routes,readonly\" {ReleaseFiles.GatewayImage} caddy run --config /routes/Caddyfile --adapter caddyfile; " +
            $"i=0; until docker exec {gateway} caddy reload --config /routes/Caddyfile --adapter caddyfile; do i=$((i+1)); [ \"$i\" -lt 10 ] || exit 1; sleep 1; done; fi; " +
            "(mv -fT current.next current 2>/dev/null || mv -fh current.next current); trap - EXIT HUP INT TERM; echo \"traffic switched to $REL\"";
    }

    public static string Down(string environmentId, string releaseId)
    {
        var folder = DeployNames.Release(releaseId);
        return Sh.Prelude + $"if [ \"$(readlink current 2>/dev/null || true)\" != {Sh.Quote(folder)} ] && [ -f {Sh.Quote(folder + "/" + ReleaseFiles.Metadata)} ]; then " +
            Compose(folder, DeployNames.ReleaseProject(environmentId, releaseId)) + " down; fi";
    }

    public static string Remove(string environmentId, string releaseId)
    {
        var folder = DeployNames.Release(releaseId);
        var image = Sh.Quote(DeployNames.ImagePrefix(environmentId, releaseId));
        return Down(environmentId, releaseId) + $"; if [ \"$(readlink current 2>/dev/null || true)\" != {Sh.Quote(folder)} ]; then " +
            $"docker image ls {image} --format '{{{{.Repository}}}}:{{{{.Tag}}}}' | while IFS= read -r image; do docker image rm \"$image\" || exit 1; done; " +
            $"rm -rf {Sh.Quote(folder)}; fi";
    }
}
