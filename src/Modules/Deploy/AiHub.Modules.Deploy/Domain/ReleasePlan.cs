using System.Text;
using AiHub.Modules.Projects.Contracts;

namespace AiHub.Modules.Deploy.Domain;

internal sealed record ReleaseApp(string Name, int Port, string HealthPath);
internal sealed record ReleaseSource(IReadOnlyList<DeployApp> Apps, IReadOnlyList<ReleaseDatabase> Databases);
internal sealed record ReleasePlan(IReadOnlyList<ReleaseApp> Apps);
internal sealed record ReleaseDatabase(string Name, string Kind, string? Version);

internal static class Apps
{
    // The preview app owns the base URL. A named target preserves single-app deployment.
    public static IReadOnlyList<DeployApp> Select(ProjectDeployInfo info, string? targetId) =>
        targetId is null ? info.Apps.OrderByDescending(app => app.Preview).ToList()
            : info.Apps.Where(app => app.Name == targetId).ToList();

    public static string Step(string name, string app) => name + "/" + app;

    public static string Route(ReleasePlan plan, ReleaseApp app) =>
        app == plan.Apps[0] ? "" : "/" + app.Name;
}

internal static class ReleaseFiles
{
    public const string Metadata = ".aihub-release.json";
    public const string GatewayConfig = ".aihub-gateway";
    public const string DatabaseCompose = ".aihub-databases.yml";
    private const string DatabaseEnv = ".aihub-database-";
    internal const string GatewayImage = "caddy:2-alpine";
    internal const string DockerIgnore = """
        .git
        **/.git
        **/node_modules
        **/.venv
        **/.env
        **/.env.*
        **/.aihub
        **/.aihub*
        **/obj
        """;

    public static string AppEnv(string name) => ".aihub-app-" + name + ".env";
    public static string DbEnv(string name) => DatabaseEnv + name + ".env";
    public static string Dockerfile(string name) => ".aihub-" + name + ".Dockerfile";

    public static string Compose(ReleasePlan plan, string environmentId, string releaseId)
    {
        var text = new StringBuilder("services:\n");
        foreach (var app in plan.Apps)
        {
            text.AppendLine($$"""
                  {{app.Name}}:
                    image: {{DeployNames.Image(environmentId, releaseId, app.Name)}}
                    restart: unless-stopped
                    env_file:
                      - path: ./{{AppEnv(app.Name)}}
                    ports:
                      - "127.0.0.1::{{app.Port}}"
                    networks:
                      default: {}
                      environment:
                        aliases: [{{DeployNames.Upstream(releaseId, app.Name)}}]
                """);
        }

        text.Append(Network(environmentId));
        return text.ToString();
    }

    public static string Gateway(ReleasePlan plan, string releaseId)
    {
        var text = new StringBuilder(":8080 {\n");
        foreach (var app in plan.Apps.Skip(1))
        {
            var route = Apps.Route(plan, app);
            text.AppendLine($"  redir {route} {route}/ 308");
            text.AppendLine($"  handle_path {route}/* {{\n    reverse_proxy {DeployNames.Upstream(releaseId, app.Name)}:{app.Port}\n  }}");
        }

        var primary = plan.Apps[0];
        text.AppendLine($"  handle {{\n    reverse_proxy {DeployNames.Upstream(releaseId, primary.Name)}:{primary.Port}\n  }}\n}}");
        return text.ToString();
    }

    private static string Network(string environmentId) =>
        $"networks:\n  environment:\n    external: true\n    name: {DeployNames.Network(environmentId)}\n";

    public static string DatabaseComposeFile(IReadOnlyList<ReleaseDatabase> databases, string environmentId)
    {
        var services = new StringBuilder("services:\n");
        var volumes = new StringBuilder("volumes:\n");
        foreach (var database in databases)
        {
            var (image, fallback, directory, command) = Database(database.Kind);
            var version = database.Version ?? fallback;
            if (database.Kind == "postgres" && int.TryParse(version.Split('.')[0], out var major) && major >= 18)
            {
                directory = "/var/lib/postgresql";
            }

            services.AppendLine($"""
                  {database.Name}:
                    image: {image}:{version}
                    restart: unless-stopped
                    env_file: [./{DbEnv(database.Name)}]
                    networks: [environment]
                    volumes: [{database.Name}-data:{directory}]
                """);
            if (command is not null)
            {
                services.AppendLine("    command: " + command);
            }
            var health = DatabaseHealth(database.Kind);
            if (health is not null)
            {
                services.AppendLine($"    healthcheck:\n      test: {health}\n      interval: 3s\n      timeout: 5s\n      retries: 30");
            }

            volumes.AppendLine($"  {database.Name}-data:");
            volumes.AppendLine($"    name: {DeployNames.Compose(environmentId)}-{database.Name}-data");
        }

        return services.Append(volumes).Append(Network(environmentId)).ToString();
    }

    private static (string Image, string Version, string Directory, string? Command) Database(string kind) => kind switch
    {
        "postgres" => ("postgres", "16", "/var/lib/postgresql/data", null),
        "mysql" => ("mysql", "8", "/var/lib/mysql", null),
        "redis" => ("redis", "7", "/data", """["redis-server", "--appendonly", "yes"]"""),
        "mongodb" => ("mongo", "7", "/data/db", null),
        "mssql" => ("mcr.microsoft.com/mssql/server", "2022-latest", "/var/opt/mssql", null),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static string? DatabaseHealth(string kind) => kind switch
    {
        "postgres" => """["CMD", "pg_isready", "-h", "127.0.0.1"]""",
        "mysql" => """["CMD", "mysqladmin", "ping", "-h", "127.0.0.1", "--silent"]""",
        "redis" => """["CMD", "redis-cli", "ping"]""",
        "mongodb" => """["CMD", "mongosh", "--quiet", "--eval", "db.adminCommand('ping')"]""",
        _ => null,
    };

    public static string AppEnvironment(IReadOnlyDictionary<string, string> values, int port, string kind)
    {
        var all = new Dictionary<string, string>(values, StringComparer.Ordinal)
        {
            ["PORT"] = port.ToString(),
            ["NODE_ENV"] = "production",
            ["APP_ENV"] = "production",
            ["APP_DEBUG"] = "false",
            ["ASPNETCORE_URLS"] = $"http://0.0.0.0:{port}",
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["DOTNET_ENVIRONMENT"] = "Production",
            ["SERVER_PORT"] = port.ToString(),
            ["AIHUB_ENVIRONMENT"] = kind,
        };
        return EnvFile(all);
    }

    public static string DatabaseEnvironment(ReleaseDatabase database, IReadOnlyDictionary<string, string> values) =>
        EnvFile(values.Where(x => DatabaseKeys(database.Kind).Contains(x.Key)).ToDictionary());

    private static string[] DatabaseKeys(string kind) => kind switch
    {
        "postgres" => ["POSTGRES_USER", "POSTGRES_PASSWORD", "POSTGRES_DB"],
        "mysql" => ["MYSQL_ROOT_PASSWORD", "MYSQL_DATABASE", "MYSQL_USER", "MYSQL_PASSWORD"],
        "mongodb" => ["MONGO_INITDB_ROOT_USERNAME", "MONGO_INITDB_ROOT_PASSWORD", "MONGO_INITDB_DATABASE"],
        "mssql" => ["ACCEPT_EULA", "MSSQL_SA_PASSWORD", "MSSQL_PID"],
        _ => [],
    };

    public static string[] RequiredDatabaseKeys(string kind) => kind switch
    {
        "postgres" => ["POSTGRES_PASSWORD"],
        "mysql" => ["MYSQL_ROOT_PASSWORD"],
        "mongodb" => ["MONGO_INITDB_ROOT_USERNAME", "MONGO_INITDB_ROOT_PASSWORD"],
        "mssql" => ["ACCEPT_EULA", "MSSQL_SA_PASSWORD"],
        _ => [],
    };

    private static string EnvFile(IReadOnlyDictionary<string, string> values)
    {
        // Double-quoted Compose dotenv values preserve whitespace and allow literal dollars via "$$".
        var text = new StringBuilder();
        foreach (var (key, value) in values.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var escaped = value.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal)
                .Replace("$", "$$", StringComparison.Ordinal)
                .Replace("\r", "\\r", StringComparison.Ordinal)
                .Replace("\n", "\\n", StringComparison.Ordinal)
                .Replace("\t", "\\t", StringComparison.Ordinal);
            text.Append(key).Append("=\"").Append(escaped).Append("\"\n");
        }

        return text.ToString();
    }
}
