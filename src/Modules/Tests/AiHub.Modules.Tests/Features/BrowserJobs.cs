using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Runners.Contracts;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Tests;

internal interface IBrowserPreviewTarget
{
    Task<string> ResolveAsync(string tenant, string project, CancellationToken ct);
    Task<string> ResolveTaskAsync(string tenant, string project, string taskId, CancellationToken ct);
}

internal sealed class BrowserPreviewTarget(IProjectPreviewAddress previews, ITaskPreviewLifecycle tasks, TimeProvider clock) : IBrowserPreviewTarget
{
    public async Task<string> ResolveAsync(string tenant, string project, CancellationToken ct)
    {
        var url = await previews.GetAddressAsync(tenant, project, ct);
        return Origin(url);
    }

    public async Task<string> ResolveTaskAsync(string tenant, string project, string taskId, CancellationToken ct)
    {
        var preview = await tasks.SetOpenAsync(tenant, project, taskId, true, ct);
        var deadline = clock.GetUtcNow() + BrowserJobs.Timeout;
        while (preview.State == "starting" && clock.GetUtcNow() < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), clock, ct);
            preview = await tasks.GetAsync(tenant, project, taskId, ct);
        }
        if (preview.State != "running")
            throw Problems.Conflict("task_preview_unavailable", "The task preview did not start.", preview.Message);
        return Origin(preview.PreviewUrl);
    }

    private static string Origin(string? url)
    {
        if (url is null) throw Problems.Conflict("preview_not_running", "Start the project's preview before using browser tests.");
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "http" && uri.Host == "localhost" && !uri.IsDefaultPort)
            return uri.GetLeftPart(UriPartial.Authority);
        // TODO: acquire a short-lived, project-scoped station tunnel on the shared browser network.
        throw Problems.Conflict("preview_tunnel_unavailable", "The station tunnel for browser tests is unavailable.");
    }
}

internal sealed class BrowserJobs(IRunnerDirectory runners, IRunnerJobDispatcher jobs, IOptions<UiTestsOptions> config)
{
    public const string Run = "browser.run_scenario";
    public const string Inspect = "browser.inspect";
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    public async Task<RunnerSummary> ResolveAsync(string tenant, string tool, CancellationToken ct)
    {
        var runnerTenant = config.Value.RunnerTenant ?? tenant;
        if (config.Value.RunnerTenant is not null && config.Value.RunnerId is null)
            throw Problems.Conflict("browser_runner_unconfigured", "Set the shared browser runner ID.");
        var candidates = await runners.ListAsync(runnerTenant, ct);
        return candidates.FirstOrDefault(runner => runner.Kind == "browser" && runner.Online && runner.Capabilities.Contains(tool)
                   && (config.Value.RunnerId is null || config.Value.RunnerId == runner.Id))
               ?? throw Problems.Conflict("browser_runner_offline", "The browser runner is offline.");
    }

    public Task<RunnerJob> DispatchAsync(RunnerSummary runner, string tool, object input, string token, string? taskId, CancellationToken ct) =>
        jobs.DispatchAsync(new(runner.TenantId, runner.Id, tool, JsonSerializer.SerializeToElement(input), taskId,
            Timeout, Secrets: new Dictionary<string, string> { ["browser_evidence"] = token }), ct);
}
