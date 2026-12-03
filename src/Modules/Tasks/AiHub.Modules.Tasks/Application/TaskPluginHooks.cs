using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Tasks.Domain;
using Microsoft.Extensions.Logging;

namespace AiHub.Modules.Tasks.Application;

/// <summary>
/// The Tasks side of the generic plugin system: file write gates, task lifecycle notifications and what plugins add to an
/// agent run. Knows nothing about any particular plugin; a plugin fault never breaks a task (gates follow the plugin's own failure mode).
/// </summary>
internal sealed partial class TaskPluginHooks(IPluginHooks? hooks = null, IPluginAgentExtensions? extensions = null, ILogger<TaskPluginHooks>? logger = null)
{
    private static readonly string[] WriteTools = ["Write", "Edit", "MultiEdit", "NotebookEdit"];

    public static bool IsWriteTool(string tool) => tool == VpsTools.Write || WriteTools.Contains(tool);

    public async ValueTask<HookOutcome> BeforeRunAsync(TaskSaga task, string provider, string mode, CancellationToken ct)
    {
        if (hooks is null)
            return HookOutcome.Allowed;

        var data = JsonSerializer.SerializeToElement(new { task_id = task.Id, provider, mode });
        return await SendAsync(new HookRequest(task.TenantId, task.ProjectId, HookEvents.AgentRunBefore, data, UserId: task.UserId), ct)
            ?? HookOutcome.Allowed;
    }

    public async ValueTask<string?> BeforeCommandAsync(TaskSaga task, string requestId, string tool, CancellationToken ct)
    {
        if (hooks is null)
            return null;

        var data = JsonSerializer.SerializeToElement(new { task_id = task.Id, tool });
        var outcome = await SendAsync(new HookRequest(task.TenantId, task.ProjectId, HookEvents.CommandBefore, data,
            $"{task.Id}:command:{requestId}", task.UserId), ct);
        return outcome is { IsAllowed: false } ? outcome.Reason ?? "Denied by a plugin." : null;
    }

    /// <summary><c>agent.file.before_write</c> for one Write/Edit tool use. Null when the write may go ahead.</summary>
    public async ValueTask<string?> BeforeWriteAsync(TaskSaga task, string requestId, string tool, string path, JsonElement input, bool newFile, CancellationToken ct)
    {
        if (hooks is null)
        {
            return null;
        }

        var content = ContentOf(tool, input);
        var sha = Sha(content);
        var data = JsonSerializer.SerializeToElement(new
        {
            task_id = task.Id, path, content_sha256 = sha, size = Encoding.UTF8.GetByteCount(content), new_file = newFile,
        });
        var outcome = await SendAsync(new HookRequest(task.TenantId, task.ProjectId, HookEvents.FileBeforeWrite, data,
            $"{task.Id}:file:{path}:{sha}:{requestId}", task.UserId), ct);
        return outcome is { IsAllowed: false } ? outcome.Reason ?? "Denied by a plugin." : null;
    }

    /// <summary><c>agent.file.after_write</c> per changed file; returns the paths a plugin wants reverted with its reason.</summary>
    public async ValueTask<IReadOnlyDictionary<string, string>> AfterWriteAsync(TaskSaga task, IEnumerable<(string Path, string? Sha, string Change)> files, CancellationToken ct)
    {
        var reverts = new Dictionary<string, string>(StringComparer.Ordinal);
        if (hooks is null)
        {
            return reverts;
        }

        foreach (var (path, sha, change) in files)
        {
            var data = JsonSerializer.SerializeToElement(new { task_id = task.Id, path, content_sha256 = sha, change });
            var outcome = await SendAsync(new HookRequest(task.TenantId, task.ProjectId, HookEvents.FileAfterWrite, data,
                $"{task.Id}:after:{path}:{sha ?? "-"}:{change}", task.UserId), ct);
            if (outcome is { IsAllowed: false })
            {
                reverts[path] = outcome.Reason ?? "Reverted by a plugin.";
            }
        }

        return reverts;
    }

    /// <summary><c>task.started</c>/<c>task.finished</c>; the key matches the one WorkItems uses so a plugin hears each only once.</summary>
    public ValueTask StartedAsync(TaskSaga task, CancellationToken ct) => NotifyAsync(task, HookEvents.TaskStarted, "started", ct);

    public ValueTask FinishedAsync(TaskSaga task, CancellationToken ct) => NotifyAsync(task, HookEvents.TaskFinished, "finished", ct);

    public async ValueTask<PluginAgentExtensions> ExtensionsAsync(string tenantId, string projectId, PluginRunScope scope, CancellationToken ct)
    {
        if (extensions is null)
        {
            return PluginAgentExtensions.None;
        }

        try
        {
            return await extensions.GetAsync(tenantId, projectId, scope, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (logger is not null)
            {
                LogExtensionsFailed(logger, exception);
            }

            return PluginAgentExtensions.None;
        }
    }

    private async ValueTask NotifyAsync(TaskSaga task, string name, string status, CancellationToken ct)
    {
        if (hooks is null)
        {
            return;
        }

        var data = JsonSerializer.SerializeToElement(new { task_id = task.Id, status, task_status = task.Status.ToString().ToLowerInvariant() });
        await SendAsync(new HookRequest(task.TenantId, task.ProjectId, name, data, $"{name}:{task.Id}", task.UserId), ct);
    }

    private async ValueTask<HookOutcome?> SendAsync(HookRequest request, CancellationToken ct)
    {
        try
        {
            return await hooks!.DispatchAsync(request, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (logger is not null)
            {
                LogHookFailed(logger, request.Event, exception);
            }

            return HookEvents.IsGate(request.Event)
                ? new HookOutcome(HookDecision.Deny, "The plugin policy could not be verified.", null, [])
                : null;
        }
    }

    private static string ContentOf(string tool, JsonElement input)
    {
        string? Text(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        if (tool is "Write" or VpsTools.Write)
        {
            return Text(input, "content") ?? string.Empty;
        }

        if (input.ValueKind == JsonValueKind.Object && input.TryGetProperty("edits", out var edits) && edits.ValueKind == JsonValueKind.Array)
        {
            return string.Concat(edits.EnumerateArray().Select(edit => Text(edit, "new_string")));
        }

        return Text(input, "new_string") ?? Text(input, "new_source") ?? string.Empty;
    }

    public static string Sha(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin agent extensions could not be loaded")]
    private static partial void LogExtensionsFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin hook {Event} failed")]
    private static partial void LogHookFailed(ILogger logger, string @event, Exception exception);
}
