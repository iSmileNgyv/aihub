using System.Text.RegularExpressions;
using AiHub.Modules.Projects.Contracts;

namespace AiHub.Modules.Deploy.Domain;

internal sealed record ProfileCheck(string Code, string Condition, string Action);

internal sealed record AppPlan(
    string Name, string Path, int ContainerPort, string HealthPath,
    string Dockerfile, string? Migrate, IReadOnlyList<ProfileCheck> Checks);

internal abstract partial class ProductionProfile
{
    public abstract AppPlan Plan(DeployApp app, YamlApp? yaml, bool test);

    protected static string Version(DeployApp app, string key, string fallback) =>
        app.Runtime?.GetValueOrDefault(key) is { } value && VersionPattern().IsMatch(value) ? value : fallback;

    protected static int Port(DeployApp app, YamlApp? yaml, int fallback) =>
        yaml?.Port ?? app.Port ?? fallback;

    protected static string? Command(YamlApp? yaml, string key) =>
        yaml?.Commands.GetValueOrDefault(key) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;

    protected static AppPlan Recipe(DeployApp app, YamlApp? yaml, int port, string builder, string install,
        string build, string runtime, IReadOnlyList<ProfileCheck> checks, bool test, string? setup = null)
    {
        var path = app.Path.StartsWith("./", StringComparison.Ordinal) ? app.Path[2..] : app.Path;
        var directory = path is "." or "" ? "/src" : "/src/" + path;
        var dependencies = setup is null ? $"FROM {builder} AS dependencies"
            : $"FROM {builder} AS runtime-base\nRUN {setup}\nFROM runtime-base AS dependencies";
        var dockerfile = $"""
            {dependencies}
            COPY . /src/
            WORKDIR {directory}
            RUN {install}
            FROM dependencies AS build
            RUN {build}
            {runtime}
            """;
        if (test && Command(yaml, "test") is { } testCommand)
        {
            dockerfile = dockerfile.Replace("FROM dependencies AS build\n", "FROM dependencies AS build\nRUN sh -c " + Sh.Quote(testCommand.Replace("\r", "").Replace("\n", " ")) + "\n", StringComparison.Ordinal);
        }

        return new(app.Name, app.Path, port, yaml?.Health ?? "/", dockerfile + "\n", Command(yaml, "migrate"), checks);
    }

    [GeneratedRegex(@"^\d{1,3}(\.\d{1,3}){0,2}$")]
    private static partial Regex VersionPattern();
}

internal static partial class ProductionProfiles
{
    private static readonly ViteProfile Vite = new();
    private static readonly Dictionary<string, ProductionProfile> Profiles = new(StringComparer.Ordinal)
    {
        ["angular"] = new AngularProfile(),
        ["vite"] = Vite,
        ["vite-react"] = Vite,
        ["vite-vue"] = Vite,
        ["nextjs"] = new NextProfile(),
        ["node"] = new NodeProfile(),
        ["rust"] = new RustProfile(),
        ["spring"] = new SpringProfile(),
        ["dotnet"] = new DotnetProfile(),
        ["laravel"] = new LaravelProfile(),
        ["go"] = new GoProfile(),
        ["python"] = new PythonProfile(),
    };

    public static bool Supports(string? stack) => stack is not null && Profiles.ContainsKey(stack);

    public static AppPlan? For(DeployApp app, YamlApp? yaml = null, bool test = false) =>
        Supports(app.StackId) ? Profiles[app.StackId!].Plan(app, yaml, test) : null;

    public static bool SafeName(string name) => NamePattern().IsMatch(name);

    public static bool SafePath(string path) =>
        path is "" or "." || PathPattern().IsMatch(path.StartsWith("./", StringComparison.Ordinal) ? path[2..].TrimEnd('/') : path.TrimEnd('/'));

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,62}$")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^(?!.*(?:^|/)\.{1,2}(?:/|$))[a-zA-Z0-9_.-]+(?:/[a-zA-Z0-9_.-]+)*$")]
    private static partial Regex PathPattern();
}
