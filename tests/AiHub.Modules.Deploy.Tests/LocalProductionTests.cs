using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using AiHub.Modules.Deploy.Domain;
using AiHub.Modules.Projects.Contracts;

namespace AiHub.Modules.Deploy.Tests;

internal sealed class LocalProductionFactAttribute : FactAttribute
{
    public LocalProductionFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AIHUB_TEST_LOCAL_DEPLOY") != "1")
        {
            Skip = "Set AIHUB_TEST_LOCAL_DEPLOY=1 to build and run production images with local Docker.";
        }
    }
}

public sealed class LocalProductionTests
{
    [LocalProductionFact]
    public async Task Preview_prod_serves_vite_and_go_and_restores_both_routes()
    {
        var worktree = Directory.CreateTempSubdirectory("aihub-preview-prod-");
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var environment = "env_" + suffix;
        string[] releases = ["dpl_01" + suffix, "dpl_02" + suffix];
        var cache = new ReleaseDatabase("cache", "redis", null);
        var databaseProject = Sh.Quote(DeployNames.Databases(environment));
        var databaseCompose = $"docker compose -p {databaseProject} -f {ReleaseFiles.DatabaseCompose}";
        var apps = new ReleasePlan([new("frontend", 5173, "/"), new("backend", 8080, "/health")]);
        var reserve = new TcpListener(IPAddress.Loopback, 0);
        reserve.Start();
        var port = ((IPEndPoint)reserve.LocalEndpoint).Port;
        reserve.Stop();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var ct = timeout.Token;
        try
        {
            await RunAsync(worktree.FullName, ProductionScripts.EnsureNetwork(environment), ct);
            await File.WriteAllTextAsync(Path.Combine(worktree.FullName, ReleaseFiles.DatabaseCompose),
                ReleaseFiles.DatabaseComposeFile([cache], environment), ct);
            await File.WriteAllTextAsync(Path.Combine(worktree.FullName, ReleaseFiles.DbEnv(cache.Name)), "", ct);
            await RunAsync(worktree.FullName, ProductionScripts.Databases(environment), ct);
            await RunAsync(worktree.FullName, Sh.Prelude + $"{databaseCompose} exec -T cache redis-cli set preview-persisted 1", ct);
            foreach (var (release, index) in releases.Select((id, index) => (id, index)))
            {
                await FixtureAsync(worktree.FullName, environment, apps, release, index + 1, ct);
                await StartAndCheckAsync(worktree.FullName, environment, apps, release, ct);
                if (index == 1)
                {
                    await AssertRoutesAsync(port, 1, ct);
                }
                await RunAsync(worktree.FullName, ProductionScripts.Switch(environment, release, port), ct);
                await AssertRoutesAsync(port, index + 1, ct);
                if (index == 1)
                {
                    await RunAsync(worktree.FullName, ProductionScripts.Down(environment, releases[0]), ct);
                }
            }

            await StartAndCheckAsync(worktree.FullName, environment, apps, releases[0], ct);
            await RunAsync(worktree.FullName, ProductionScripts.Switch(environment, releases[0], port), ct);
            await AssertRoutesAsync(port, 1, ct);

            await RunAsync(worktree.FullName, Sh.Prelude + $"{databaseCompose} down", ct);
            await RunAsync(worktree.FullName, ProductionScripts.Databases(environment), ct);
            await RunAsync(worktree.FullName, Sh.Prelude + $"[ \"$({databaseCompose} exec -T cache redis-cli get preview-persisted)\" = 1 ]", ct);
        }
        finally
        {
            var cleanup = Sh.Prelude + $"docker rm -f {Sh.Quote(DeployNames.Gateway(environment))} >/dev/null 2>&1 || true; rm -f current";
            await RunAsync(worktree.FullName, cleanup, CancellationToken.None);
            foreach (var release in releases)
            {
                await RunAsync(worktree.FullName, ProductionScripts.Remove(environment, release), CancellationToken.None);
            }
            if (File.Exists(Path.Combine(worktree.FullName, ReleaseFiles.DatabaseCompose)))
            {
                await RunAsync(worktree.FullName, Sh.Prelude + $"{databaseCompose} down --volumes", CancellationToken.None);
            }
            await RunAsync(worktree.FullName, Sh.Prelude + $"docker network rm {Sh.Quote(DeployNames.Network(environment))}", CancellationToken.None);
            worktree.Delete(recursive: true);
        }
    }

    private static async Task FixtureAsync(string directory, string environment, ReleasePlan apps, string release, int version, CancellationToken ct)
    {
        var relative = DeployNames.Release(release);
        var folder = Path.Combine(directory, relative);
        var frontend = Directory.CreateDirectory(Path.Combine(folder, "source", "frontend")).FullName;
        var backend = Directory.CreateDirectory(Path.Combine(folder, "source", "backend")).FullName;
        await File.WriteAllTextAsync(Path.Combine(frontend, "package.json"),
            """{"private":true,"scripts":{"build":"vite build"},"devDependencies":{"vite":"6.3.5"}}""", ct);
        await File.WriteAllTextAsync(Path.Combine(frontend, "index.html"), $"<!doctype html><p>frontend-{version}</p>", ct);
        await File.WriteAllTextAsync(Path.Combine(backend, "go.mod"), "module fixture\n\ngo 1.22\n", ct);
        await File.WriteAllTextAsync(Path.Combine(backend, "main.go"), $$"""
            package main
            import ("fmt"; "log"; "net/http"; "os")
            func main() {
                http.HandleFunc("/health", func(w http.ResponseWriter, r *http.Request) { fmt.Fprint(w, "backend-{{version}}") })
                log.Fatal(http.ListenAndServe(":" + os.Getenv("PORT"), nil))
            }
            """, ct);

        await File.WriteAllTextAsync(Path.Combine(folder, DeployNames.ComposeFile), ReleaseFiles.Compose(apps, environment, release), ct);
        await File.WriteAllTextAsync(Path.Combine(folder, ReleaseFiles.GatewayConfig), ReleaseFiles.Gateway(apps, release), ct);
        await File.WriteAllTextAsync(Path.Combine(folder, ReleaseFiles.Metadata), Json.Write(apps), ct);
        foreach (var app in apps.Apps)
        {
            var stack = app.Name == "frontend" ? "vite-react" : "go";
            var plan = ProductionProfiles.For(new DeployApp(app.Name, app.Name, stack, app.Port, false, null))!;
            var dockerfile = ReleaseFiles.Dockerfile(app.Name);
            await File.WriteAllTextAsync(Path.Combine(folder, dockerfile), plan.Dockerfile, ct);
            await File.WriteAllTextAsync(Path.Combine(folder, dockerfile + ".dockerignore"), ReleaseFiles.DockerIgnore, ct);
            await File.WriteAllTextAsync(Path.Combine(folder, ReleaseFiles.AppEnv(app.Name)), ReleaseFiles.AppEnvironment(new Dictionary<string, string>(), app.Port, EnvKinds.Preview), ct);
            await RunAsync(directory, ProductionScripts.Build(relative, dockerfile, DeployNames.Image(environment, release, app.Name), dependencies: false), ct);
        }
    }

    private static async Task StartAndCheckAsync(string directory, string environment, ReleasePlan apps, string release, CancellationToken ct)
    {
        var folder = DeployNames.Release(release);
        var project = DeployNames.ReleaseProject(environment, release);
        await RunAsync(directory, ProductionScripts.Up(folder, project), ct);
        foreach (var app in apps.Apps)
        {
            await RunAsync(directory, ProductionScripts.Health(folder, project, app, 25, 1), ct);
        }
    }

    private static async Task AssertRoutesAsync(int port, int version, CancellationToken ct)
    {
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        Assert.Contains($"frontend-{version}", await http.GetStringAsync("/", ct), StringComparison.Ordinal);
        Assert.Equal($"backend-{version}", await http.GetStringAsync("/backend/health", ct));
    }

    private static async Task RunAsync(string directory, string script, CancellationToken ct)
    {
        var settings = new ProcessStartInfo("/bin/sh")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        settings.ArgumentList.Add("-c");
        settings.ArgumentList.Add(script);
        using var process = Process.Start(settings)!;
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        Assert.True(process.ExitCode == 0, await output + "\n" + await errors);
    }
}
