using System.Text.RegularExpressions;
using AiHub.Modules.Projects.Detection;

namespace AiHub.Modules.Projects.Runtime;

/// <summary>
/// How one stack runs in a dev container: image, one-time install and the hot-reload command.
/// <c>{port}</c> in a command is replaced by the container port. Cache directories are named volumes so a restart is quick.
/// </summary>
internal sealed record StackProfile(
    string Image,
    string Install,
    string Dev,
    int DefaultPort,
    int MemoryMb,
    IReadOnlyList<string> CacheDirs,
    IReadOnlyDictionary<string, string> Env);

internal static partial class StackProfiles
{
    private const string NodeInstall =
        "(S=node_modules/.aihub-stamp; F=$(cksum package.json package-lock.json npm-shrinkwrap.json 2>/dev/null | cksum); if [ \"$(cat $S 2>/dev/null)\" != \"$F\" ]; then (if [ -f package-lock.json ] || [ -f npm-shrinkwrap.json ]; then npm ci; else npm install --no-package-lock; fi) && printf '%s' \"$F\" > $S; fi)";

    private static readonly Dictionary<string, string> Polling = new()
    {
        ["CHOKIDAR_USEPOLLING"] = "true",
        ["WATCHPACK_POLLING"] = "true",
        ["HOST"] = "0.0.0.0",
    };

    private static readonly string[] NodeCache = ["node_modules"];

    /// <summary>Returns <c>null</c> for stacks that have no dev profile (the caller reports <c>unsupported_stack</c>).</summary>
    public static StackProfile? For(string? stackId, IReadOnlyDictionary<string, string>? runtime) => stackId switch
    {
        StackIds.Angular => Node(runtime, "npx ng serve --host 0.0.0.0 --port {port} --poll 2000", 4200, 1024),
        StackIds.Vite or StackIds.ViteReact or StackIds.ViteVue => Node(runtime, "npx vite --host 0.0.0.0 --port {port} --strictPort", 5173, 512),
        StackIds.Nextjs => Node(runtime, "npx next dev -H 0.0.0.0 -p {port}", 3000, 768),
        StackIds.Node => Node(runtime, "node --watch \"$(node -p \"require('./package.json').main || 'index.js'\")\"", 3000, 256),
        StackIds.Rust => new StackProfile("rust:1", "command -v cargo-watch >/dev/null || cargo install cargo-watch --locked",
            "cargo watch -x run", 8080, 1536, ["target", "/usr/local/cargo/registry"], new Dictionary<string, string>()),
        StackIds.Spring => new StackProfile("gradle:jdk21", "true",
            "if [ -f gradlew ]; then chmod +x gradlew; ./gradlew bootRun; elif [ -f mvnw ]; then chmod +x mvnw; ./mvnw spring-boot:run; else gradle bootRun; fi",
            8080, 1024, ["/home/gradle/.gradle", "/root/.m2"], new Dictionary<string, string> { ["SERVER_PORT"] = "{port}", ["SPRING_DEVTOOLS_RESTART_ENABLED"] = "true" }),
        StackIds.Dotnet => new StackProfile($"mcr.microsoft.com/dotnet/sdk:{LanguageVersion(runtime, "dotnet", "10.0")}", "true",
            "dotnet watch run --non-interactive --urls http://0.0.0.0:{port}", 5000, 512, ["obj", "bin", "/root/.nuget"],
            new Dictionary<string, string> { ["DOTNET_USE_POLLING_FILE_WATCHER"] = "1", ["DOTNET_WATCH_SUPPRESS_LAUNCH_BROWSER"] = "1", ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1" }),
        StackIds.Laravel => new StackProfile("composer:2", "(S=vendor/.aihub-stamp; F=$(cksum composer.json composer.lock 2>/dev/null | cksum); if [ \"$(cat $S 2>/dev/null)\" != \"$F\" ]; then composer install --no-interaction && printf '%s' \"$F\" > $S; fi)",
            "php artisan serve --host=0.0.0.0 --port={port}", 8000, 256, ["vendor"], new Dictionary<string, string>()),
        StackIds.Php => new StackProfile("composer:2", "(if [ -f composer.json ]; then S=vendor/.aihub-stamp; F=$(cksum composer.json composer.lock 2>/dev/null | cksum); if [ \"$(cat $S 2>/dev/null)\" != \"$F\" ]; then composer install --no-interaction --ignore-platform-reqs && printf '%s' \"$F\" > $S; fi; fi)",
            "D=.; for d in public web public_html www htdocs; do if [ -f \"$d/index.php\" ]; then D=$d; break; fi; done; php -S 0.0.0.0:{port} -t \"$D\"", 8000, 256, ["vendor"], new Dictionary<string, string>()),
        StackIds.Go => new StackProfile("golang:1.23", "command -v air >/dev/null || go install github.com/air-verse/air@latest",
            "air --build.cmd \"go build -o /tmp/app .\" --build.bin /tmp/app", 8080, 512, ["/go/pkg"], new Dictionary<string, string>()),
        StackIds.Python => new StackProfile($"python:{LanguageVersion(runtime, "python", "3.12")}-slim",
            "pip install --quiet uvicorn && if [ -f requirements.txt ]; then pip install --quiet -r requirements.txt; fi",
            "uvicorn main:app --reload --host 0.0.0.0 --port {port}", 8000, 256, [], new Dictionary<string, string>()),
        "static" => new StackProfile("python:3.12-slim", "true", "python -m http.server {port} --bind 0.0.0.0", 8000, 64, [], new Dictionary<string, string>()),
        _ => null,
    };

    private static StackProfile Node(IReadOnlyDictionary<string, string>? runtime, string dev, int port, int memory) =>
        new($"node:{LanguageVersion(runtime, "node", "22")}-alpine", NodeInstall, dev, port, memory, NodeCache, Polling);

    /// <summary>A language version from <c>aihub.yaml</c> <c>runtime</c>, restricted to digits and dots (it becomes an image tag).</summary>
    internal static string LanguageVersion(IReadOnlyDictionary<string, string>? runtime, string key, string fallback) =>
        runtime is not null && runtime.TryGetValue(key, out var value) && VersionPattern().IsMatch(value) ? value : fallback;

    [GeneratedRegex(@"^\d{1,3}(\.\d{1,3}){0,2}$")]
    private static partial Regex VersionPattern();
}

/// <summary>A database or cache from an image; the memory figures feed the "will it fit" check.</summary>
internal sealed record ServiceProfile(string Image, int MemoryMb, IReadOnlyDictionary<string, string> Env, string? DataDir, string? Health);

internal static class ServiceProfiles
{
    public static ServiceProfile For(string? kind, string? image)
    {
        var tag = image ?? string.Empty;
        switch (kind)
        {
            case "postgres":
                var major = int.TryParse(tag.Split(':').ElementAtOrDefault(1)?.Split('.', '-')[0], out var m) ? m : 16;
                return new ServiceProfile(image ?? "postgres:16", 256,
                    new Dictionary<string, string> { ["POSTGRES_USER"] = "aihub", ["POSTGRES_PASSWORD"] = "aihub", ["POSTGRES_DB"] = "app" },
                    major >= 18 ? "/var/lib/postgresql" : "/var/lib/postgresql/data", "pg_isready -U aihub -d app");
            case "mysql" or "mariadb":
                return new ServiceProfile(image ?? "mysql:8", 512,
                    new Dictionary<string, string> { ["MYSQL_ROOT_PASSWORD"] = "aihub", ["MYSQL_DATABASE"] = "app" }, "/var/lib/mysql",
                    "mysqladmin ping -h 127.0.0.1 -paihub --silent");
            case "mssql":
                return new ServiceProfile(image ?? "mcr.microsoft.com/mssql/server:2022-latest", 2048,
                    new Dictionary<string, string> { ["ACCEPT_EULA"] = "Y", ["MSSQL_SA_PASSWORD"] = "Aihub-Passw0rd" }, "/var/opt/mssql", null);
            case "redis":
                return new ServiceProfile(image ?? "redis:7", 64, new Dictionary<string, string>(), null, "redis-cli ping");
            case "mongodb" or "mongo":
                return new ServiceProfile(image ?? "mongo:7", 512, new Dictionary<string, string>(), "/data/db", null);
            default:
                return new ServiceProfile(image ?? "busybox", 256, new Dictionary<string, string>(), null, null);
        }
    }
}
