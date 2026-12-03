using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using AiHub.Modules.Tenancy.Contracts;
using AiHub.Modules.WorkItems.Contracts;

namespace AiHub.Modules.Projects.Runtime;

/// <summary>
/// Turns a crashed preview service or a console error of the running preview into inbox suggestions for the project's owners.
/// De-duplication and rate limiting live in the inbox (by fingerprint); a failing inbox never affects the project.
/// </summary>
internal sealed class PreviewProblems(IInboxSuggestions inbox, IResourceOwners owners, ILogger<PreviewProblems> logger)
{
    internal const int MaxText = 2000;

    public Task ReportCrashAsync(ProjectRow project, string service, int? exitCode, IReadOnlyList<string>? lastLines, CancellationToken ct)
    {
        var title = $"{project.Name}: {service} stopped unexpectedly" + (exitCode is { } code ? $" (exit {code})" : string.Empty);
        var description = lastLines is { Count: > 0 } ? "Last log lines:\n" + string.Join('\n', lastLines) : "The service stopped and its logs are empty.";
        return ReportAsync(project.TenantId, project.Id, title, description, InboxFingerprint.Create(InboxSources.PreviewError, project.Id, "crash", service, exitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture)), ct);
    }

    public Task ReportConsoleErrorAsync(string tenantId, string projectId, string projectName, string message, string? stack, string? url, CancellationToken ct)
    {
        var first = message.Split('\n', 2)[0].Trim();
        var title = $"{projectName}: browser error - {(first.Length > 120 ? first[..120] : first)}";
        var description = Trim(string.Join("\n\n", new[] { message, stack, url is null ? null : "Page: " + url }.Where(x => !string.IsNullOrWhiteSpace(x))));
        return ReportAsync(tenantId, projectId, title, description, InboxFingerprint.Create(InboxSources.PreviewError, projectId, "console", first, FirstFrame(stack)), ct);
    }

    private async Task ReportAsync(string tenantId, string projectId, string title, string description, string fingerprint, CancellationToken ct)
    {
        try
        {
            foreach (var owner in await owners.UserIdsAsync(tenantId, new ResourceRef(ProjectPermissions.Resource, projectId), ProjectPermissions.OwnerRole, ct))
            {
                await inbox.ReportAsync(new InboxSuggestionReport(
                    new InboxSuggestionDraft(tenantId, owner, InboxSources.PreviewError, title, Trim(description), projectId), fingerprint), ct);
            }
        }
        catch (ProblemException exception)
        {
            ProjectLog.InboxReportFailed(logger, projectId, exception.Message);
        }
    }

    private static string Trim(string value) => value.Length > MaxText ? value[..MaxText] : value;

    private static string? FirstFrame(string? stack) =>
        stack?.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(line => line.StartsWith("at ", StringComparison.Ordinal));
}
