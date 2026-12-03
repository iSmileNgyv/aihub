using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using AiHub.Modules.Runners.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.AspNetCore.Hosting;

namespace AiHub.Modules.Projects.Tests;

/// <summary>The real host on a real port with the real Runners module (no fakes).</summary>
public sealed class KestrelApiFactory : AiHubApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Projects:AllowLocalSources", "true");
        builder.UseSetting("Projects:PollSeconds", "1");
    }
}

/// <summary>
/// End-to-end with a real <c>aihub-station</c> process: clone a local two-stack repo, scan it, confirm the services.
/// Runs only when <c>AIHUB_STATION_BIN</c> points at the built station binary (<c>cargo build -p aihub-station</c>); otherwise it returns at once.
/// </summary>
public sealed class RealStationE2eTests
{
    [Theory]
    [InlineData("local")]
    [InlineData("http")]
    [InlineData("chronovcs")]
    public async Task Station_clones_a_local_repo_and_the_hub_detects_both_stacks(string sourceKind)
    {
        var binary = Environment.GetEnvironmentVariable("AIHUB_STATION_BIN");
        var chronoServer = Environment.GetEnvironmentVariable("AIHUB_CHRONO_TEST_ADDR");
        if (string.IsNullOrEmpty(binary) || !File.Exists(binary) ||
            (sourceKind == "chronovcs" && (!Uri.TryCreate(chronoServer, UriKind.Absolute, out var testServer) || !testServer.IsLoopback)))
        {
            return;
        }

        var factory = new KestrelApiFactory();
        await factory.InitializeAsync();
        try
        {
            await RunScenarioAsync(factory, binary, sourceKind, chronoServer);
        }
        finally
        {
            await factory.DisposeAsync();
        }
    }

    private static async Task RunScenarioAsync(KestrelApiFactory factory, string binary, string sourceKind, string? chronoServer)
    {
        var root = Path.Combine(Path.GetTempPath(), "aihub-e2e-" + Guid.NewGuid().ToString("N"));
        var state = Path.Combine(root, "station");
        Directory.CreateDirectory(state);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(state, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Directory.CreateDirectory(Path.Combine(state, "workspaces"));
        await File.WriteAllTextAsync(Path.Combine(state, "station.json"), """{"workspaces_dir":"workspaces"}""");
        var chrono = sourceKind == "chronovcs";
        var privately = sourceKind == "http";
        var repo = await CreateFixtureRepoAsync(root);
        var secret = "test-" + Guid.NewGuid().ToString("N");
        await using var gitHost = privately ? await StartPrivateGitAsync(root, secret) : null;
        var url = gitHost is null ? "file://" + repo
            : gitHost.Url;
        var chronoOrigin = chrono ? await SeedChronoAsync(chronoServer!, root) : null;

        factory.UseKestrel(0);
        await Task.Run(factory.StartServer);
        var hub = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/').Replace("[::]", "127.0.0.1", StringComparison.Ordinal).Replace("0.0.0.0", "127.0.0.1", StringComparison.Ordinal);
        var workspace = await Workspace.CreateAsync(factory);
        var token = await FakeEnrollment.CreateTokenAsync(workspace.Owner, workspace.TenantId);

        await RunAsync(binary, ["--state-dir", state, "enroll", "--hub", hub, "--token", token], root);
        using var station = Process.Start(new ProcessStartInfo(binary, ["--state-dir", state, "run"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        try
        {
            string runnerId = string.Empty;
            for (var i = 0; i < 40 && runnerId.Length == 0; i++)
            {
                var (_, runners) = await workspace.Owner.GetAsync("/api/v1/runners", workspace.TenantId);
                var online = runners.EnumerateArray().FirstOrDefault(x => x.TryGetProperty("status", out var s) && s.GetString() == "online");
                runnerId = online.ValueKind == JsonValueKind.Object ? online.GetProperty("id").GetString()! : string.Empty;
                if (runnerId.Length == 0)
                {
                    await Task.Delay(500);
                }
            }

            Assert.NotEmpty(runnerId);
            string engine = chrono ? "chronovcs" : "git";
            object source = new { kind = "git", url };
            if (chronoOrigin is not null)
            {
                var (added, connection) = await workspace.Owner.CallAsync(HttpMethod.Post, "/api/v1/repository-access",
                    new { kind = "chronovcs", target = chronoServer, username = chronoOrigin.Email, secret = chronoOrigin.Token }, workspace.TenantId);
                Assert.True(added == HttpStatusCode.OK, connection.GetRawText());
                Assert.DoesNotContain(chronoOrigin.Token, connection.GetRawText(), StringComparison.Ordinal);
                Assert.DoesNotContain(chronoOrigin.Email, connection.GetRawText(), StringComparison.Ordinal);
                var connectionId = connection.GetProperty("id").GetString()!;
                var (verified, _) = await workspace.Owner.CallAsync(HttpMethod.Post, $"/api/v1/repository-access/{connectionId}/test",
                    new { runner_id = runnerId }, workspace.TenantId);
                Assert.Equal(HttpStatusCode.NoContent, verified);
                source = new { kind = engine, repo = chronoOrigin.Key, connection_id = connectionId };
            }

            var (status, created) = await workspace.Owner.CallAsync(HttpMethod.Post, "/api/v1/projects",
                new { name = "two-stacks", engine, server_id = runnerId, source },
                workspace.TenantId, Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Accepted, status);
            var id = created.GetProperty("id").GetString()!;

            if (privately)
            {
                await VerifyPrivateRecoveryAsync(workspace, factory, id, url, secret, runnerId);
            }

            JsonElement detection = default;
            for (var i = 0; i < 90; i++)
            {
                (_, detection) = await workspace.Owner.GetAsync($"/api/v1/projects/{id}/detection", workspace.TenantId);
                if (!detection.TryGetProperty("status", out var stateStatus) || stateStatus.ValueKind == JsonValueKind.Number)
                {
                    Assert.Fail(detection.GetRawText());
                }
                if (stateStatus.GetString() is "done" or "needs_input" or "failed")
                {
                    break;
                }

                await Task.Delay(500);
            }

            Assert.True(detection.GetProperty("status").GetString() == "done", detection.GetRawText());
            Assert.Equal(["angular", "rust", "postgres"], detection.GetProperty("services").EnumerateArray().Select(x => x.GetProperty("stack_id").GetString()));
            var projectPath = Path.Combine(state, "workspaces", id);
            Assert.True(Directory.Exists(Path.Combine(projectPath, chrono ? ".vcs" : ".git")));
            if (chronoOrigin is not null)
            {
                await File.WriteAllTextAsync(Path.Combine(projectPath, "pushed.txt"), "ChronoVCS smoke test");
                await RunAsync("chrono", ["add", "pushed.txt"], projectPath);
                await RunAsync("chrono", ["commit", "-m", "Station push"], projectPath);
                var (push, pushResult) = await workspace.Owner.CallAsync(HttpMethod.Post, $"/api/v1/projects/{id}/sync",
                    new { action = "push" }, workspace.TenantId);
                Assert.True(push == HttpStatusCode.Accepted, pushResult.GetRawText());
                await RunAsync("chrono", ["clone", chronoServer!, chronoOrigin.Key, "verification"], root, chronoOrigin);
                Assert.True(File.Exists(Path.Combine(root, "verification", "pushed.txt")));
                var config = await File.ReadAllTextAsync(Path.Combine(projectPath, ".vcs", "remote.json"));
                Assert.DoesNotContain(chronoOrigin.Token, config, StringComparison.Ordinal);
                using var chronoClient = new HttpClient { BaseAddress = new Uri(chronoServer!) };
                chronoClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", chronoOrigin.AdminToken);
                using var settings = await chronoClient.PutAsJsonAsync($"/api/repositories/{chronoOrigin.Key}/settings", new { releaseEnabled = true });
                settings.EnsureSuccessStatusCode();

                var tags = $"/api/v1/runners/{runnerId}/vcs/repos/{id}/tags";
                var (tagged, release) = await workspace.Owner.CallAsync(HttpMethod.Post, tags,
                    new { name = "1.0.0", message = new string('x', 9000) }, workspace.TenantId);
                Assert.True(tagged == HttpStatusCode.Created, release.GetRawText());
                var (releases, releaseList) = await workspace.Owner.GetAsync(tags, workspace.TenantId);
                Assert.True(releases == HttpStatusCode.OK, releaseList.GetRawText());
                Assert.Equal("1.0.0", Assert.Single(releaseList.EnumerateArray()).GetString());
                await VerifyJobLogsAsync(factory, workspace.TenantId, id, chronoOrigin.Token, chronoOrigin.Email);
            }
            if (privately)
            {
                var config = await File.ReadAllTextAsync(Path.Combine(state, "workspaces", id, ".git", "config"));
                Assert.DoesNotContain(secret, config, StringComparison.Ordinal);
                Assert.DoesNotContain("extraHeader", config, StringComparison.OrdinalIgnoreCase);
                var (fetch, fetchResult) = await workspace.Owner.CallAsync(HttpMethod.Post, $"/api/v1/projects/{id}/sync", new { action = "fetch" }, workspace.TenantId);
                Assert.True(fetch == HttpStatusCode.Accepted, fetchResult.GetRawText());
                var (pull, pullResult) = await workspace.Owner.CallAsync(HttpMethod.Post, $"/api/v1/projects/{id}/sync", new { action = "pull" }, workspace.TenantId);
                Assert.True(pull == HttpStatusCode.Accepted, pullResult.GetRawText());
                await File.WriteAllTextAsync(Path.Combine(projectPath, "pushed.txt"), "Git smoke test");
                await RunAsync("git", ["add", "pushed.txt"], projectPath);
                await RunAsync("git", ["-c", "user.name=fixture", "-c", "user.email=fixture@example.org", "commit", "-m", "Station push"], projectPath);
                var (push, pushResult) = await workspace.Owner.CallAsync(HttpMethod.Post, $"/api/v1/projects/{id}/sync", new { action = "push" }, workspace.TenantId);
                Assert.True(push == HttpStatusCode.Accepted, pushResult.GetRawText());
                await VerifyJobLogsAsync(factory, workspace.TenantId, id, secret);
            }

            var (put, _) = await workspace.Owner.CallAsync(HttpMethod.Put, $"/api/v1/projects/{id}/detection/services",
                new { services = detection.GetProperty("services") }, workspace.TenantId);
            Assert.Equal(HttpStatusCode.OK, put);
            var yaml = await File.ReadAllTextAsync(Path.Combine(state, "workspaces", id, "aihub.yaml"));
            Assert.Contains("stack_id: angular", yaml, StringComparison.Ordinal);
            Assert.Contains("stack_id: rust", yaml, StringComparison.Ordinal);
            Assert.DoesNotContain("secret", yaml, StringComparison.Ordinal);
        }
        finally
        {
            station.Kill(entireProcessTree: true);
            await station.WaitForExitAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task VerifyPrivateRecoveryAsync(Workspace workspace, KestrelApiFactory factory, string projectId, string url,
        string secret, string runnerId)
    {
        var owner = workspace.Owner;
        var path = $"/api/v1/projects/{projectId}/detection";
        JsonElement problem = default;
        var status = HttpStatusCode.OK;
        for (var i = 0; i < 40 && status == HttpStatusCode.OK; i++)
        {
            (status, problem) = await owner.GetAsync(path, workspace.TenantId);
            if (status == HttpStatusCode.OK)
            {
                await Task.Delay(500);
            }
        }
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("repository_access_required", problem.GetProperty("code").GetString());
        Assert.Equal("/settings/repositories", problem.GetProperty("actions")[0].GetProperty("href").GetString());

        const string access = "/api/v1/repository-access";
        var (added, credential) = await owner.CallAsync(HttpMethod.Post, access,
            new { kind = "https", target = url, username = "fixture", secret }, workspace.TenantId);
        Assert.True(added == HttpStatusCode.OK, credential.GetRawText());
        Assert.DoesNotContain(secret, credential.GetRawText(), StringComparison.Ordinal);
        var id = credential.GetProperty("id").GetString()!;
        var (_, listed) = await owner.GetAsync(access, workspace.TenantId);
        Assert.DoesNotContain(secret, listed.GetRawText(), StringComparison.Ordinal);
        var teammate = await workspace.AddMemberAsync(BuiltInRoles.Member);
        var (_, theirList) = await teammate.GetAsync(access, workspace.TenantId);
        Assert.Equal(0, theirList.GetArrayLength());

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
            var stored = await db.RepositoryCredentials.AsNoTracking().SingleAsync(x => x.Id == id);
            Assert.DoesNotContain(secret, stored.ProtectedSecret, StringComparison.Ordinal);
        }

        var (tested, testProblem) = await owner.CallAsync(HttpMethod.Post, $"{access}/{id}/test", new { runner_id = runnerId }, workspace.TenantId);
        Assert.True(tested == HttpStatusCode.NoContent, testProblem.ValueKind == JsonValueKind.Undefined ? tested.ToString() : testProblem.GetRawText());
        var (retry, _) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/projects/{projectId}/repository-access/retry",
            new { connection_id = id }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.NoContent, retry);
    }

    private static async Task VerifyJobLogsAsync(KestrelApiFactory factory, string tenantId, string projectId, string secret, string username = "fixture")
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
        var row = await db.Projects.AsNoTracking().SingleAsync(x => x.Id == projectId);
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRunnerJobDispatcher>();
        var job = (await dispatcher.GetAsync(tenantId, row.CloneJobId!, CancellationToken.None))!;
        Assert.DoesNotContain(secret, job.Input.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(RepositoryTargets.Basic(username, secret), job.Input.GetRawText(), StringComparison.Ordinal);
        var events = await dispatcher.GetEventsAsync(tenantId, row.CloneJobId!, 0, CancellationToken.None);
        Assert.NotEmpty(events);
        foreach (var item in events)
        {
            var serialized = item.Payload.GetRawText();
            Assert.DoesNotContain(secret, serialized, StringComparison.Ordinal);
            Assert.DoesNotContain(RepositoryTargets.Basic(username, secret), serialized, StringComparison.Ordinal);
        }
    }

    internal static async Task<PrivateGitHost> StartPrivateGitAsync(string root, string secret)
    {
        const string server = """
            import base64, http.server, os, subprocess, threading, time
            from urllib.parse import urlsplit

            expected = "Basic " + base64.b64encode(
                ("fixture:" + os.environ.pop("AIHUB_HTTP_TEST_SECRET")).encode()
            ).decode()

            class Handler(http.server.BaseHTTPRequestHandler):
                def log_message(self, *_):
                    pass

                def do_GET(self):
                    self.serve()

                do_POST = do_GET

                def serve(self):
                    if self.headers.get("Authorization") != expected:
                        self.send_response(403 if self.headers.get("Authorization") else 401)
                        self.send_header("WWW-Authenticate", 'Basic realm="Git fixture"')
                        self.end_headers()
                        return
                    path = urlsplit(self.path)
                    length = int(self.headers.get("Content-Length", "0"))
                    env = dict(os.environ, GIT_PROJECT_ROOT=os.getcwd(), GIT_HTTP_EXPORT_ALL="1",
                               REMOTE_USER="fixture", REQUEST_METHOD=self.command,
                               PATH_INFO=path.path, QUERY_STRING=path.query,
                               CONTENT_TYPE=self.headers.get("Content-Type", ""), CONTENT_LENGTH=str(length))
                    backend = subprocess.run(["git", "http-backend"], env=env, input=self.rfile.read(length),
                                             capture_output=True, timeout=20)
                    headers, _, body = backend.stdout.partition(b"\r\n\r\n")
                    pairs = [line.decode().split(":", 1) for line in headers.splitlines() if b":" in line]
                    status = next((int(value.split()[0]) for name, value in pairs if name == "Status"), 200)
                    self.send_response(status)
                    for name, value in pairs:
                        if name != "Status":
                            self.send_header(name, value.strip())
                    self.end_headers()
                    self.wfile.write(body)

            parent = os.getppid()

            def stop_when_parent_exits():
                while os.getppid() == parent:
                    time.sleep(1)
                os._exit(0)

            threading.Thread(target=stop_when_parent_exits, daemon=True).start()
            with http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
                print(server.server_address[1], flush=True)
                server.serve_forever()
            """;
        var start = new ProcessStartInfo("python3", ["-c", server])
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["AIHUB_HTTP_TEST_SECRET"] = secret;
        var process = Process.Start(start)!;
        try
        {
            var port = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(int.TryParse(port, out _), "The local HTTP Git fixture failed to start.");
            return new PrivateGitHost(process, $"http://127.0.0.1:{port}/remote.git");
        }
        catch
        {
            await new PrivateGitHost(process, "").DisposeAsync();
            throw;
        }
    }

    internal sealed class PrivateGitHost(Process process, string url) : IAsyncDisposable
    {
        public string Url { get; } = url;

        public async ValueTask DisposeAsync()
        {
            using (process)
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
        }
    }

    private sealed record ChronoOrigin(string Key, string Email, string Token, string AdminToken);

    private static async Task<ChronoOrigin> SeedChronoAsync(string server, string root)
    {
        using var client = new HttpClient { BaseAddress = new Uri(server) };
        var suffix = Guid.NewGuid().ToString("N");
        var email = suffix + "@example.org";
        using var register = await client.PostAsJsonAsync("/api/auth/register",
            new { email, password = "test-" + suffix, displayName = "AI Hub smoke test" });
        register.EnsureSuccessStatusCode();
        var identity = await register.Content.ReadFromJsonAsync<JsonElement>();
        var adminToken = identity.GetProperty("accessToken").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        using var repository = await client.PostAsJsonAsync("/api/repositories",
            new { name = "aihub-" + suffix, versioningMode = "project" });
        repository.EnsureSuccessStatusCode();
        var repo = await repository.Content.ReadFromJsonAsync<JsonElement>();
        var key = repo.GetProperty("key").GetString()!;
        using var tokenResponse = await client.PostAsJsonAsync($"/api/repositories/{key}/tokens/cli", new { tokenName = "AI Hub smoke test" });
        tokenResponse.EnsureSuccessStatusCode();
        var token = await tokenResponse.Content.ReadFromJsonAsync<JsonElement>();
        var origin = new ChronoOrigin(key, email, token.GetProperty("token").GetProperty("rawToken").GetString()!, adminToken);
        var work = Path.Combine(root, "work");
        await RunAsync("chrono", ["init"], work);
        await RunAsync("chrono", ["add", "frontend", "backend"], work);
        await RunAsync("chrono", ["commit", "-m", "Seed ChronoVCS"], work);
        await RunAsync("chrono", ["remote-config", "--url", server, "--repo", key], work);
        await RunAsync("chrono", ["push"], work, origin);
        return origin;
    }

    internal static async Task<string> CreateFixtureRepoAsync(string root)
    {
        var work = Path.Combine(root, "work");
        var bare = Path.Combine(root, "remote.git");
        Directory.CreateDirectory(Path.Combine(work, "frontend"));
        Directory.CreateDirectory(Path.Combine(work, "backend", "src"));
        await File.WriteAllTextAsync(Path.Combine(work, "frontend", "angular.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(work, "frontend", "package.json"), """{"dependencies":{"@angular/core":"^20"}}""");
        await File.WriteAllTextAsync(Path.Combine(work, "backend", "Cargo.toml"), "[package]\nname = \"api\"\nversion = \"0.1.0\"\n[dependencies]\naxum = \"0.8\"\n");
        await File.WriteAllTextAsync(Path.Combine(work, "backend", "src", "main.rs"), "fn main() {}");
        await File.WriteAllTextAsync(Path.Combine(work, "backend", ".env"), "DATABASE_URL=postgres://app:secret@localhost:5432/app\n");
        await RunAsync("git", ["init", "-q", "-b", "main"], work);
        await RunAsync("git", ["-c", "user.name=t", "-c", "user.email=t@t", "add", "."], work);
        await RunAsync("git", ["-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "init"], work);
        await RunAsync("git", ["clone", "-q", "--bare", work, bare], root);
        return bare;
    }

    private static async Task RunAsync(string file, string[] args, string directory, ChronoOrigin? origin = null)
    {
        var info = new ProcessStartInfo(file, args) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        if (origin is not null)
        {
            info.Environment["CHRONOVCS_EMAIL"] = origin.Email;
            info.Environment["CHRONOVCS_TOKEN"] = origin.Token;
        }
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await output;
        Assert.True(process.ExitCode == 0, $"{file} failed: {error}");
    }
}

internal static class FakeEnrollment
{
    public static async Task<string> CreateTokenAsync(TestUser owner, string tenantId)
    {
        var (status, body) = await owner.CallAsync(HttpMethod.Post, "/api/v1/runners/enrollments", new { kind = "station", name = "Mac" }, tenantId);
        Assert.Equal(HttpStatusCode.Created, status);
        return body.GetProperty("enroll_token").GetString()!;
    }
}
