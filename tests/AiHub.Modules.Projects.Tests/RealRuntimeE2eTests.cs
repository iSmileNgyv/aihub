using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AiHub.BuildingBlocks.Http;
using AiHub.Modules.Tenancy.Tests;

namespace AiHub.Modules.Projects.Tests;

/// <summary>
/// End-to-end with a real <c>aihub-station</c>, real Docker and a real Vite dev server: create, scan, start, load the preview,
/// change a file through <c>fs.write</c>, read the live logs, stop. Runs only when <c>AIHUB_STATION_BIN</c> is set and Docker answers.
/// The compose volumes (node_modules cache) are left in place on purpose; nothing is ever deleted from Docker.
/// </summary>
public sealed class RealRuntimeE2eTests(KestrelApiFactory factory) : IClassFixture<KestrelApiFactory>
{
    private static readonly HttpClient Browser = new() { Timeout = TimeSpan.FromSeconds(10) };

    [Fact]
    public async Task A_vite_project_starts_serves_a_preview_reloads_on_change_and_stops()
    {
        var binary = Environment.GetEnvironmentVariable("AIHUB_STATION_BIN");
        if (string.IsNullOrEmpty(binary) || !File.Exists(binary) || !await DockerAnswersAsync())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "aihub-rt-" + Guid.NewGuid().ToString("N"));
        var state = Path.Combine(root, "station");
        Directory.CreateDirectory(Path.Combine(state, "workspaces"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(state, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await File.WriteAllTextAsync(Path.Combine(state, "station.json"), """{"workspaces_dir":"workspaces"}""");
        var repo = await CreateViteRepoAsync(root);

        factory.UseKestrel(0);
        factory.StartServer();
        var hub = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/').Replace("[::]", "127.0.0.1", StringComparison.Ordinal).Replace("0.0.0.0", "127.0.0.1", StringComparison.Ordinal);
        var workspace = await Workspace.CreateAsync(factory);
        var owner = workspace.Owner;
        var token = await FakeEnrollment.CreateTokenAsync(owner, workspace.TenantId);
        await RunAsync(binary, ["--state-dir", state, "enroll", "--hub", hub, "--token", token], root);
        using var station = Process.Start(new ProcessStartInfo(binary, ["--state-dir", state, "run"]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        string? projectId = null;
        try
        {
            var runnerId = await WaitForRunnerAsync(owner, workspace.TenantId);
            var (created, project) = await owner.CallAsync(HttpMethod.Post, "/api/v1/projects",
                new { name = "Vite Fixture", engine = "git", server_id = runnerId, source = new { kind = "git", url = "file://" + repo } },
                workspace.TenantId, Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Accepted, created);
            projectId = project.GetProperty("id").GetString()!;
            var detection = await PollAsync(90, async () =>
            {
                var (_, body) = await owner.GetAsync($"/api/v1/projects/{projectId}/detection", workspace.TenantId);
                return body.GetProperty("status").GetString() is "done" or "needs_input" or "failed" ? body : null;
            });
            Assert.Equal("vite", detection.GetProperty("services")[0].GetProperty("stack_id").GetString());
            var (saved, _) = await owner.CallAsync(HttpMethod.Put, $"/api/v1/projects/{projectId}/detection/services",
                new { services = detection.GetProperty("services") }, workspace.TenantId);
            Assert.Equal(HttpStatusCode.OK, saved);

            using var portProbe = new TcpListener(IPAddress.Loopback, 0);
            portProbe.Start();
            var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
            portProbe.Stop();
            var (portSaved, _) = await owner.CallAsync(HttpMethod.Patch, $"/api/v1/projects/{projectId}/runtime",
                new { port }, workspace.TenantId);
            Assert.Equal(HttpStatusCode.OK, portSaved);

            var (started, runtime) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/projects/{projectId}/runtime/actions", new { action = "start" }, workspace.TenantId);
            Assert.True(started == HttpStatusCode.Accepted, runtime.GetRawText());
            var last = string.Empty;
            try
            {
                runtime = await PollAsync(300, async () =>
                {
                    var (_, body) = await owner.GetAsync($"/api/v1/projects/{projectId}/runtime", workspace.TenantId);
                    last = body.GetRawText();
                    var current = body.GetProperty("state").GetString();
                    Assert.True(current is "starting" or "running", last);
                    return current == "running" ? body : null;
                });
            }
            catch (TimeoutException)
            {
                var compose = "aihub-" + projectId.ToLowerInvariant();
                throw new TimeoutException($"{last}\n{await DockerAsync("ps", "-a", "--filter", "label=com.docker.compose.project=" + compose)}\n"
                    + await DockerAsync("compose", "-p", compose, "logs", "--tail", "40"));
            }
            var url = runtime.GetProperty("preview_url").GetString()!;
            Assert.Equal($"http://localhost:{port}", url);
            var exclude = Path.Combine(state, "workspaces", projectId, ".git", "info", "exclude");
            Assert.Contains("/node_modules/", await File.ReadAllLinesAsync(exclude), StringComparer.Ordinal);

            Assert.Equal(HttpStatusCode.OK, (await Browser.GetAsync(url)).StatusCode);
            Assert.Contains("hello v1", await Browser.GetStringAsync(url + "/src/main.js"), StringComparison.Ordinal);

            var client = factory.CreateAuthenticatedClient(owner.Subject, owner.Email, owner.Subject);
            var logs = await ReadLogsAsync(client, workspace.TenantId, projectId, "ready in");
            Assert.Contains("ready in", logs, StringComparison.OrdinalIgnoreCase);

            var (written, job) = await owner.CallAsync(HttpMethod.Post, "/api/v1/runner-jobs", new
            {
                runner_id = runnerId, tool = "fs.write", input = new { worktree_id = projectId, path = "src/main.js", content = "document.body.textContent = 'hello v2';\n" },
            }, workspace.TenantId);
            Assert.Equal(HttpStatusCode.Created, written);
            var (_, done) = await owner.GetAsync($"/api/v1/runner-jobs/{job.GetProperty("job").GetProperty("id").GetString()}?wait_s=20", workspace.TenantId);
            Assert.Equal("succeeded", done.GetProperty("job").GetProperty("status").GetString()!.ToLowerInvariant());
            var changed = await PollAsync(40, async () => (await Browser.GetStringAsync(url + "/src/main.js")).Contains("hello v2", StringComparison.Ordinal) ? "yes" : null, 500);
            Assert.Equal("yes", changed);

            var (stopped, _) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/projects/{projectId}/runtime/actions", new { action = "stop" }, workspace.TenantId);
            Assert.Equal(HttpStatusCode.Accepted, stopped);
            await PollAsync(120, async () =>
            {
                var (_, body) = await owner.GetAsync($"/api/v1/projects/{projectId}/runtime", workspace.TenantId);
                return body.GetProperty("state").GetString() == "stopped" ? body : null;
            });
            Assert.Empty(await DockerAsync("ps", "-aq", "--filter", "label=com.docker.compose.project=aihub-" + projectId.ToLowerInvariant()));
        }
        finally
        {
            if (projectId is not null)
            {
                await DockerAsync("compose", "-p", "aihub-" + projectId.ToLowerInvariant(), "down", "--remove-orphans");
            }

            station.Kill(entireProcessTree: true);
            await station.WaitForExitAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<string> ReadLogsAsync(HttpClient client, string tenantId, string projectId, string needle)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/projects/{projectId}/runtime/logs?tail=100");
        request.Headers.Add(HeaderNames.Tenant, tenantId);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel.Token);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancel.Token));
        var seen = new System.Text.StringBuilder();
        try
        {
            while (await reader.ReadLineAsync(cancel.Token) is { } line)
            {
                seen.AppendLine(line);
                if (line.StartsWith("data:", StringComparison.Ordinal) && line.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Report what was read.
        }

        return seen.ToString();
    }

    internal static async Task<JsonElement> PollAsync(int seconds, Func<Task<JsonElement?>> probe, int delayMs = 1000) =>
        await PollAsync<JsonElement>(seconds, async () => await probe() ?? default, delayMs);

    internal static async Task<string> PollAsync(int seconds, Func<Task<string?>> probe, int delayMs) =>
        await PollAsync<string>(seconds, async () => await probe() ?? string.Empty, delayMs);

    internal static async Task<T> PollAsync<T>(int seconds, Func<Task<T>> probe, int delayMs)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            var value = await probe();
            if (!EqualityComparer<T>.Default.Equals(value, default) && value is not "" && !(value is JsonElement { ValueKind: JsonValueKind.Undefined }))
            {
                return value;
            }

            await Task.Delay(delayMs);
        }

        throw new TimeoutException("The condition was not met in time");
    }

    internal static async Task<string> WaitForRunnerAsync(TestUser owner, string tenantId)
    {
        return await PollAsync(30, async () =>
        {
            var (_, runners) = await owner.GetAsync("/api/v1/runners", tenantId);
            var online = runners.EnumerateArray().FirstOrDefault(x => x.TryGetProperty("status", out var s) && s.GetString() == "online");
            return online.ValueKind == JsonValueKind.Object ? online.GetProperty("id").GetString() : null;
        }, 500);
    }

    internal static async Task<bool> DockerAnswersAsync()
    {
        try
        {
            return (await DockerAsync("info", "--format", "{{.ServerVersion}}")).Length > 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    internal static async Task<string> DockerAsync(params string[] args)
    {
        using var process = Process.Start(new ProcessStartInfo("docker", args) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return output.Trim();
    }

    internal static async Task<string> CreateViteRepoAsync(string root)
    {
        var work = Path.Combine(root, "work");
        var bare = Path.Combine(root, "remote.git");
        Directory.CreateDirectory(Path.Combine(work, "src"));
        await File.WriteAllTextAsync(Path.Combine(work, "package.json"),
            """{"name":"vite-fixture","private":true,"type":"module","scripts":{"dev":"vite"},"devDependencies":{"vite":"^5.4.0"}}""");
        await File.WriteAllTextAsync(Path.Combine(work, "vite.config.js"), "export default { server: { watch: { usePolling: true, interval: 200 } } };\n");
        await File.WriteAllTextAsync(Path.Combine(work, "index.html"), "<!doctype html><html><head><title>Fixture Title</title></head><body><script type=\"module\" src=\"/src/main.js\"></script></body></html>\n");
        await File.WriteAllTextAsync(Path.Combine(work, "src", "main.js"), "document.body.textContent = 'hello v1';\n");
        await File.WriteAllTextAsync(Path.Combine(work, ".gitignore"), ".aihub\n");
        await RunAsync("git", ["init", "-q", "-b", "main"], work);
        await RunAsync("git", ["-c", "user.name=t", "-c", "user.email=t@t", "add", "."], work);
        await RunAsync("git", ["-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "init"], work);
        await RunAsync("git", ["clone", "-q", "--bare", work, bare], root);
        return bare;
    }

    internal static async Task RunAsync(string file, string[] args, string directory)
    {
        using var process = Process.Start(new ProcessStartInfo(file, args) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"{file} {string.Join(' ', args)} failed: {error}");
    }
}
