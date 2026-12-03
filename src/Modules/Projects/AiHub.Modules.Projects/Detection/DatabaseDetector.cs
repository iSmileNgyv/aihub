using System.Text.RegularExpressions;

namespace AiHub.Modules.Projects.Detection;

internal sealed record DetectedDatabase(string Engine, string Name, string Role, string Image, string Evidence);

/// <summary>Finds databases and caches from connection strings and env files. Only the engine is kept, never the string.</summary>
internal static partial class DatabaseDetector
{
    private static readonly string[] ConfigNames =
    [
        ".env", ".env.example", ".env.local", ".env.development", "appsettings.json", "appsettings.Development.json",
        "application.yml", "application.yaml", "application.properties",
    ];

    public static bool IsConfigFile(string name) =>
        ConfigNames.Contains(name, StringComparer.Ordinal);

    public static IReadOnlyList<DetectedDatabase> Detect(RepoSnapshot repo)
    {
        var found = new Dictionary<string, DetectedDatabase>();
        foreach (var path in repo.Files.Where(x => IsConfigFile(RepoSnapshot.NameOf(x))).Order(StringComparer.Ordinal))
        {
            var text = repo.Read(path);
            if (text is null)
            {
                continue;
            }

            foreach (var database in Scan(text, path))
            {
                found.TryAdd(database.Engine, database);
            }
        }

        return [.. found.Values];
    }

    private static IEnumerable<DetectedDatabase> Scan(string text, string path)
    {
        if (PostgresPattern().IsMatch(text) || NpgsqlPattern().IsMatch(text) || LaravelPattern("pgsql").IsMatch(text))
        {
            yield return new DetectedDatabase("postgres", "db", ServiceRoles.Database, "postgres:16", path);
        }

        if (MysqlPattern().IsMatch(text) || LaravelPattern("mysql|mariadb").IsMatch(text))
        {
            yield return new DetectedDatabase("mysql", "mysql", ServiceRoles.Database, "mysql:8", path);
        }

        if (MssqlPattern().IsMatch(text) || LaravelPattern("sqlsrv").IsMatch(text))
        {
            yield return new DetectedDatabase("mssql", "mssql", ServiceRoles.Database, "mcr.microsoft.com/mssql/server:2022-latest", path);
        }

        if (RedisPattern().IsMatch(text))
        {
            yield return new DetectedDatabase("redis", "cache", ServiceRoles.Cache, "redis:7", path);
        }
    }

    [GeneratedRegex(@"postgres(?:ql)?://|jdbc:postgresql:", RegexOptions.IgnoreCase)]
    private static partial Regex PostgresPattern();

    [GeneratedRegex(@"\bHost\s*=\s*[^;\r\n""]+;[^\r\n""]*\bDatabase\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex NpgsqlPattern();

    [GeneratedRegex(@"mysql://|jdbc:mysql:|jdbc:mariadb:", RegexOptions.IgnoreCase)]
    private static partial Regex MysqlPattern();

    [GeneratedRegex(@"sqlserver://|mssql://|jdbc:sqlserver:|\bServer\s*=\s*[^;\r\n""]+;[^\r\n""]*\bDatabase\s*=[^\r\n""]*;[^\r\n""]*(?:User Id|Trusted_Connection|Integrated Security)", RegexOptions.IgnoreCase)]
    private static partial Regex MssqlPattern();

    [GeneratedRegex(@"rediss?://|\bREDIS_(?:URL|HOST)\s*=|spring\.data\.redis|""Redis""\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex RedisPattern();

    private static Regex LaravelPattern(string drivers) =>
        new($@"^\s*DB_CONNECTION\s*=\s*(?:{drivers})\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline, TimeSpan.FromSeconds(1));
}
