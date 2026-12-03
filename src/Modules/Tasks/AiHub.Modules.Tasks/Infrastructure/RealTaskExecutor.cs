using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Approvals.Contracts;
using AiHub.Modules.Models.Contracts;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Repos.Contracts;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Tasks.Application;
using AiHub.Modules.Tasks.Domain;
using AiHub.Modules.WorkItems.Contracts;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Tasks.Infrastructure;

/// <summary>
/// Runs a task with a coding-agent CLI (<c>agent.cli</c>) on the station of the task's project. Each step reads the new
/// events of the runner job and turns them into the task timeline, answers the CLI's permission requests from the agent
/// permission policy (asking the user through an approval when the policy says so) and detects the end of the job.
/// </summary>
internal sealed class RealTaskExecutor(IProjectDirectory projects, IRunnerDirectory runners, IRunnerJobDispatcher dispatcher,
    IModelCredentialResolver credentials, IAgentPermissionPolicies policies, TaskJournal journal, IOptions<TaskExecutionOptions> options,
    ITaskBranches branches, IProjectEnvironment projectEnvironment, IInboxSuggestions inbox, ITaskFilesReverter reverter,
    TaskPluginHooks? plugins = null, TaskResourceRun? taskResources = null, IProjectRemoteServers? remoteServers = null,
    IManagedVpsTools? vpsTools = null)
    : ITaskExecutor
{
    internal const string Tool = "agent.cli";
    private const string ExecTool = "exec.run";
    private const string EngineUnavailable = "engine_unavailable";
    private const int ProblemTitleMax = 200;
    private const string UsdFormat = "0.############################";
    internal const string ProblemMarker = "AIHUB_PROBLEM:";
    private const string ProblemInstruction = "\n\nIf you notice a problem you did not fix (a failing test, a crash, an error), report it on its own line as: " + ProblemMarker + " <one-line title>.";
    private const string PermissionStep = "permission_request";
    private const string ReadCategory = "read_files";
    private static readonly string[] CliProviders = [ModelProviders.ClaudeCode, ModelProviders.Codex, ModelProviders.Gemini];

    public async ValueTask<ExecutionResult> RunAsync(TaskExecution execution, CancellationToken ct)
    {
        var state = execution.Task.ReadState();
        var active = state.JobId is not null && await dispatcher.GetAsync(execution.Task.TenantId, state.JobId, ct) is { IsFinished: false };
        return execution.Stage == ExecutionStage.Poll || active
            ? await PollAsync(execution, state, ct)
            : await StartAsync(execution, state, false, ct);
    }

    private async ValueTask<ExecutionResult> StartAsync(TaskExecution execution, ExecutionState state, bool retry, CancellationToken ct)
    {
        var task = execution.Task;
        var definition = execution.Definition;
        var provider = definition.Engine.Provider;
        if (provider is null || !CliProviders.Contains(provider))
        {
            return Fail("The selected agent does not use a CLI engine.");
        }

        if (provider == ModelProviders.Codex && HasCostLimit(definition.Budget?.MaxCost)
            && CodexPrice(definition.Engine.Model) is null)
        {
            return Fail("This Codex model needs a configured token price to enforce max_cost.");
        }

        if (CostLimitReason(state.Cost, definition.Budget?.MaxCost) is { } reached)
        {
            return new ExecutionResult(ExecutionOutcome.LimitReached, reached);
        }

        var project = task.ProjectId is null ? null : await projects.GetAsync(task.TenantId, task.ProjectId, ct);
        if (project is null || !project.Ready)
        {
            return Fail("Choose a project whose code is ready on its server.");
        }

        var vps = vpsTools is null ? null : await vpsTools.FindAsync(task.TenantId, project.Id, project.RunnerId, ct);
        if (vps is not null && vps is not { Ready: true, PlatformRunner: true, RunnerId: not null })
        {
            return Fail("The project's managed VPS and platform station must be ready.");
        }

        var runner = (await runners.ListAsync(task.TenantId, ct)).SingleOrDefault(x => x.Id == project.RunnerId);
        if (runner is not { Online: true, Kind: "station" } || !runner.Capabilities.Contains(Tool))
        {
            return Fail(runner is null ? "The project's server no longer exists." : runner.Online
                ? "The project's server cannot run coding agents yet."
                : "The project's server is offline.");
        }

        var mode = TaskModes.Effective(definition, state);
        var gate = plugins is null ? HookOutcome.Allowed : await plugins.BeforeRunAsync(task, provider, mode, ct);
        if (!gate.IsAllowed)
            return Fail(gate.Reason ?? "A plugin blocked this run.");

        var restrictWorkspace = gate.Results.Any(result => result.RestrictWorkspace);
        if (restrictWorkspace && !runner.Capabilities.Contains(TaskActorDirectory.ChangesTool))
            return Fail("Update the station before running tasks with workspace restrictions.");

        if (await CheckEngineAsync(task, runner, project.WorktreeId, provider, ct) is { } setupFailure)
            return setupFailure;

        if (!retry)
        {
            state.ExcludedAccounts.Clear();
        }

        var prompt = state.AttemptPrompt ?? task.LatestInput ?? definition.Input;
        state.LastMessage = null;
        if (mode != TaskModes.Plan)
        {
            state.Plan = null;
        }

        var subject = Subject.ForUser(task.TenantId, task.UserId);
        var account = await credentials.ResolveAsync(subject, provider, definition.Engine.AccountId, task.ProjectId, state.ExcludedAccounts, ct, task.Id);
        if (account.Source == CredentialSource.Unavailable)
        {
            state.AttemptPrompt = prompt;
            task.WriteState(state);
            journal.Append(task, execution.Now, TaskEvents.Error, TaskEvents.System,
                new ErrorData(account.ReasonCode!, account.Reason!, true));
            return new ExecutionResult(ExecutionOutcome.WaitingInput, account.Reason);
        }

        var worktreeId = project.WorktreeId;
        try
        {
            var workspace = await branches.BeginAsync(task.TenantId, project.Id, task.Id, ct);
            worktreeId = workspace.WorktreeId ?? project.WorktreeId;
            if (mode == TaskModes.Agent)
                state.Branch = workspace.Branch;
        }
        catch (ProblemException problem)
        {
            if (account.AccountId is { } accountId)
                await credentials.ReportAsync(accountId, task.TenantId, AccountOutcome.Ok, null, 0, ct, account.PoolUsageId);
            return Fail(problem.Detail ?? problem.Title);
        }

        if (state.WorktreeId is { } previous && previous != worktreeId)
        {
            state.BaselineTree = null;
            state.Session = null;
        }

        var env = account.Env;
        if (state.AccountId != account.AccountId)
        {
            state.Session = null;
        }

        state.AccountId = account.AccountId;
        state.PoolUsageId = account.PoolUsageId;
        state.AccountSource = account.Source.ToString().ToLowerInvariant();
        state.StepStartedAt = execution.Now;
        state.QuotaCheckedAt = null;
        var policy = await policies.GetEffectiveAsync(task.TenantId, task.ProjectId, ct);
        var minutes = definition.Budget?.MaxMinutes is > 0 and var limit ? limit : options.Value.AgentTimeoutMinutes;
        var secrets = env.ToDictionary(pair => "engine_" + pair.Key, pair => pair.Value);
        var secretEnv = env.Keys.ToDictionary(name => name, name => "engine_" + name);
        var agentContext = restrictWorkspace ? AgentEnvironment.Empty : await AgentEnvironment.BuildAsync(projectEnvironment, task.TenantId, project.Id, env.Keys, ct);
        foreach (var (name, value) in agentContext.Values)
        {
            secrets[AgentEnvironment.SecretPrefix + name] = value;
            secretEnv[name] = AgentEnvironment.SecretPrefix + name;
        }

        var extensions = plugins is null ? PluginAgentExtensions.None : await plugins.ExtensionsAsync(task.TenantId, project.Id, new PluginRunScope(task.Id, task.UserId, execution.Now.AddMinutes(minutes + 1), mode), ct);
        var mcpServers = new List<object>();
        for (var index = 0; index < extensions.McpServers.Count; index++)
        {
            var server = extensions.McpServers[index];
            var headers = new Dictionary<string, string>();
            var headerIndex = 0;
            foreach (var (header, value) in server.Headers)
            {
                var secret = $"pluginmcp_{index}_{headerIndex++}";
                secrets[secret] = value;
                headers[header] = secret;
            }

            mcpServers.Add(new { key = McpName(server), url = server.Url, run_scoped = headers.ContainsKey("X-AiHub-Run"), headers });
        }

        var resourceRun = taskResources is null ? null : await taskResources.PrepareAsync(task, minutes, ct);
        if (resourceRun?.ServerUrl is { } resourceUrl)
        {
            secrets[TaskResourceRun.SecretName] = resourceRun.Authorization!;
            mcpServers.Add(new { key = resourceRun.ServerKey, url = resourceUrl, run_scoped = true,
                headers = new Dictionary<string, string> { ["Authorization"] = TaskResourceRun.SecretName } });
        }

        var remote = restrictWorkspace || remoteServers is null ? null : await remoteServers.FindAsync(task.TenantId, project.Id, ct);
        if (remote is not null)
        {
            secrets["remote_ssh_identity"] = remote.PrivateKey;
        }

        var input = JsonSerializer.SerializeToElement(new
        {
            worktree_id = worktreeId,
            managed_vps = !restrictWorkspace && vps?.RunnerId is not null,
            remote_server = remote is null ? null : new { remote.Host, remote.Port, remote.User, remote.HostKey },
            engine = provider,
            model = definition.Engine.Model,
            effort = definition.Engine.Effort,
            prompt = prompt + (restrictWorkspace || vps is null ? string.Empty :
                "\n\nUse the server MCP tools for operations on the managed VPS. Its working directory is /srv/aihub/workspaces/main.") + resourceRun?.PromptNote + agentContext.PromptNote + PluginInstructions(extensions) + ProblemInstruction,
            mcp_servers = mcpServers,
            mode,
            session = state.Session,
            session_scope = provider == ModelProviders.Codex
                ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                    $"{task.TenantId}\n{task.Id}\n{worktreeId}\n{account.AccountId}")))
                : null,
            max_turns = definition.Budget?.MaxTurns is > 0 and var turns ? turns : (long?)null,
            secret_env = secretEnv,
            sandbox_read_only = policy.Categories.GetValueOrDefault("edit_files") == PermissionActions.Never
                || provider == ModelProviders.Codex && policy.Categories.GetValueOrDefault("edit_files") != PermissionActions.Allow,
            ask_commands = AsksForCommands(policy),
            timeout_s = minutes * 60,
            baseline_tree = state.BaselineTree,
            require_change_tracking = gate.Results.Count > 0,
            restrict_workspace = restrictWorkspace,
        }, TaskWire.Json);
        var job = await dispatcher.DispatchAsync(new RunnerJobRequest(task.TenantId, runner.Id, Tool, input, task.Id,
            TimeSpan.FromMinutes(minutes + 1), Interactive: true, Secrets: secrets, JobId: resourceRun?.JobId, Pinned: vps is not null), ct);
        state.VpsRunnerId = vps?.RunnerId;
        state.VpsApprovals.Clear();
        state.VpsJobs.Clear();
        state.JobId = job.Id;
        state.RunnerId = runner.Id;
        state.WorktreeId = worktreeId;
        state.Cursor = 0;
        state.SentInput = task.LatestInput;
        state.AttemptPrompt = prompt;
        state.Review = null;
        state.Decisions.Clear();
        state.LimitReason = null;
        state.QuotaCheckedAt = null;
        task.WriteState(state);
        journal.Append(task, execution.Now, TaskEvents.Log, TaskEvents.System,
            new { stream = "stdout", line = $"Started {provider} on {runner.Name}{(account.Source == CredentialSource.Pool ? " with a shared pool account" : string.Empty)}.", source = Tool });
        return new ExecutionResult(ExecutionOutcome.Continue, NextStage: ExecutionStage.Poll);
    }

    private static string PluginInstructions(PluginAgentExtensions extensions) =>
        string.IsNullOrWhiteSpace(extensions.Instructions) ? string.Empty : "\n\n" + extensions.Instructions.Trim();

    /// <summary>MCP server name for the agent CLI: unique per plugin and key, only letters, digits, <c>_</c> and <c>-</c>.</summary>
    internal static string McpName(PluginMcpServer server)
    {
        var name = new string($"{server.PluginId}_{server.Key}".Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray());
        return name.Length > 60 ? name[..60] : name;
    }

    private async ValueTask<ExecutionResult> PollAsync(TaskExecution execution, ExecutionState state, CancellationToken ct)
    {
        var task = execution.Task;
        var jobId = state.JobId!;
        foreach (var decision in state.Decisions)
        {
            if (state.VpsApprovals.Remove(decision.RequestId, out var vps) && decision.Allow)
            {
                await ScheduleVpsAsync(task, state, decision.RequestId, vps, ct);
                continue;
            }
            await TrySendAsync(task, jobId, new { type = "permission_decision", request_id = decision.RequestId,
                decision = decision.Allow ? "allow" : "deny", reason = decision.Reason }, ct);
        }

        state.Decisions.Clear();
        foreach (var (requestId, remoteJobId) in state.VpsJobs.ToArray())
        {
            if (await dispatcher.GetAsync(task.TenantId, remoteJobId, ct) is not { IsFinished: true } remoteJob)
            {
                continue;
            }
            await TrySendAsync(task, jobId, new { type = "server_result", request_id = requestId,
                output = remoteJob.Output, error = remoteJob.Error?.Message ?? (remoteJob.Status == RunnerJobStatus.Succeeded
                    ? null : "The VPS job did not complete.") }, ct);
            state.VpsJobs.Remove(requestId);
        }
        if (task.LatestInput is { } latest && latest != state.SentInput)
        {
            state.SentInput = latest;
            await TrySendAsync(task, jobId, new { type = "message", message = latest }, ct);
        }

        var events = await dispatcher.GetEventsAsync(task.TenantId, jobId, state.Cursor, ct);
        foreach (var jobEvent in events)
        {
            state.Cursor = jobEvent.Seq;
            if (await HandleAsync(execution, state, jobEvent, ct) is { } ask)
            {
                task.WriteState(state);
                return ask;
            }
        }

        if (state.LimitReason is null && CheckLimits(execution, state) is { } reason)
        {
            state.LimitReason = reason;
            journal.Append(task, execution.Now, TaskEvents.Log, TaskEvents.System, new { stream = "stderr", line = $"Stopping the agent: {reason}", source = Tool });
            try
            {
                await dispatcher.CancelAsync(task.TenantId, jobId, reason, ct);
            }
            catch (ProblemException)
            {
                // The job already ended; the next poll sees its result.
            }
        }

        task.WriteState(state);
        var job = await dispatcher.GetAsync(task.TenantId, jobId, ct) ?? throw Problems.NotFound("Job not found");
        return job.IsFinished && events.Count == 0
            ? await FinishAsync(execution, state, job, ct)
            : new ExecutionResult(ExecutionOutcome.Continue, NextStage: ExecutionStage.Poll);
    }

    /// <summary>The reason to stop the agent now: the task's <c>max_cost</c> reached, (provider limits are observed, not enforced here).</summary>
    private static string? CheckLimits(TaskExecution execution, ExecutionState state)
    {
        if (CostLimitReason(state.Cost, execution.Definition.Budget?.MaxCost) is { } cost)
        {
            return cost;
        }

        return null;
    }

    private static readonly string[] CommandCategories = ["run_commands", "install_packages", "commit", "network", "docker_start_stop"];

    /// <summary>True when the policy does not allow every shell-command category outright: Codex cannot ask, so it must fail closed.</summary>
    internal static bool AsksForCommands(AgentPermissionPolicy policy) =>
        CommandCategories.Any(category => policy.Categories.GetValueOrDefault(category, PermissionActions.Ask) != PermissionActions.Allow)
        || policy.Rules.Any(rule => rule.Action != PermissionActions.Allow);

    private CodexTokenPrice? CodexPrice(string? model) =>
        model is not null && options.Value.CodexPrices.GetValueOrDefault(model) is { Configured: true } price ? price : null;

    private static bool HasCostLimit(string? maxCost) =>
        decimal.TryParse(maxCost, NumberStyles.Number, CultureInfo.InvariantCulture, out var limit) && limit > 0;

    internal static string? CostLimitReason(decimal cost, string? maxCost) =>
        decimal.TryParse(maxCost, NumberStyles.Number, CultureInfo.InvariantCulture, out var max) && max > 0 && cost >= max
            ? $"The task reached its cost limit (${cost.ToString(UsdFormat, CultureInfo.InvariantCulture)} of ${max.ToString(UsdFormat, CultureInfo.InvariantCulture)}). The agent was stopped; raise the budget to continue."
            : null;

    /// <summary>Journals one job event; returns an approval request when the user has to decide.</summary>
    private async ValueTask<ExecutionResult?> HandleAsync(TaskExecution execution, ExecutionState state, RunnerJobEvent jobEvent, CancellationToken ct)
    {
        var task = execution.Task;
        var payload = jobEvent.Payload;
        if (Text(payload, "type") != "job.event")
        {
            return null;
        }

        var at = jobEvent.ReceivedAt;
        switch (Text(payload, "kind"))
        {
            case "log" when Text(payload, "text") is { } line:
                journal.Append(task, at, TaskEvents.Log, TaskEvents.Agent, new { stream = Text(payload, "stream") ?? "stdout", line, source = Tool });
                break;
            case "progress":
                journal.Append(task, at, TaskEvents.Progress, TaskEvents.Agent,
                    new ProgressData((int)(payload.TryGetProperty("percent", out var percent) ? percent.GetDouble() : 0), Text(payload, "text") ?? string.Empty));
                break;
            case "agent" when payload.TryGetProperty("agent", out var agent):
                return await HandleAgentAsync(execution, state, agent, at, ct);
        }

        return null;
    }

    private async ValueTask<ExecutionResult?> HandleAgentAsync(TaskExecution execution, ExecutionState state, JsonElement agent,
        DateTimeOffset at, CancellationToken ct)
    {
        var task = execution.Task;
        if (!agent.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        switch (Text(agent, "step"))
        {
            case "message":
                var content = Text(data, "content") ?? string.Empty;
                if (TaskModes.Effective(execution.Definition, state) == TaskModes.Plan && data.TryGetProperty("plan", out var flagged) && flagged.ValueKind == JsonValueKind.True)
                {
                    // The engine's explicit plan (Claude's ExitPlanMode); it becomes the plan card, not a chat message.
                    state.Plan = string.IsNullOrWhiteSpace(content) ? state.Plan : content;
                    break;
                }

                var streamMode = Text(data, "stream_mode");
                var streamId = Text(data, "stream_id");
                journal.Append(task, at, TaskEvents.Message, TaskEvents.Agent,
                    new MessageData(content, StreamId: streamId is null ? null : $"{state.JobId}:{streamId}", StreamMode: streamMode));
                if (streamMode is "delta" or "snapshot")
                {
                    break;
                }

                state.LastMessage = content;
                foreach (var line in content.Split('\n', StringSplitOptions.TrimEntries).Where(line => line.StartsWith(ProblemMarker, StringComparison.Ordinal)))
                {
                    await ReportProblemAsync(task, at, JsonSerializer.SerializeToElement(new { title = line[ProblemMarker.Length..].Trim() }), ct);
                }

                break;
            case "thinking":
                journal.Append(task, at, TaskEvents.Thinking, TaskEvents.Agent, new { text = Text(data, "text") ?? string.Empty });
                break;
            case "tool_call":
                journal.Append(task, at, TaskEvents.ToolCall, TaskEvents.Agent, new ToolCallData(Text(data, "call_id") ?? string.Empty,
                    Text(data, "tool") ?? "tool", data.TryGetProperty("input", out var input) ? input : new { }, Text(data, "risk") ?? "write"));
                break;
            case "tool_result":
                journal.Append(task, at, TaskEvents.ToolResult, TaskEvents.Agent, new ToolResultData(Text(data, "call_id") ?? string.Empty,
                    !data.TryGetProperty("ok", out var ok) || ok.GetBoolean(), data.TryGetProperty("output", out var output) ? output : new { }, 0,
                    data.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                        ? new ErrorData(Text(error, "code") ?? "tool_failed", Text(error, "message") ?? string.Empty, false)
                        : null));
                break;
            case "usage" when data.TryGetProperty("rate_limits", out var rateLimits) && rateLimits.ValueKind == JsonValueKind.Object:
                if (state.AccountId is { } observed)
                {
                    await credentials.ObserveLimitsAsync(observed, task.TenantId, ParseLimits(rateLimits), ct, state.PoolUsageId);
                }

                break;
            case "usage":
                var inputTokens = Number(data, "input_tokens");
                var outputTokens = Number(data, "output_tokens");
                var cachedTokens = Number(data, "cached_tokens");
                state.InputTokens += inputTokens;
                state.OutputTokens += outputTokens;
                state.CachedTokens += cachedTokens;
                state.Cost += execution.Definition.Engine.Provider == ModelProviders.Codex
                    ? CodexPrice(execution.Definition.Engine.Model)?.Cost(inputTokens, cachedTokens, outputTokens) ?? 0
                    : data.TryGetProperty("cost", out var cost) && cost.ValueKind == JsonValueKind.Number ? cost.GetDecimal() : 0;
                journal.Append(task, at, TaskEvents.Usage, TaskEvents.Agent, new
                {
                    input_tokens = inputTokens,
                    output_tokens = outputTokens,
                    cached_tokens = cachedTokens,
                    cost = state.Cost.ToString(CultureInfo.InvariantCulture),
                });
                break;
            case "problem":
                await ReportProblemAsync(task, at, data, ct);
                break;
            case PermissionStep:
                return await DecideAsync(execution, state, data, ct);
        }

        return null;
    }

    /// <summary>A problem the agent found but did not fix (step <c>problem</c>) goes to the owner's inbox, once per fingerprint.</summary>
    private async ValueTask ReportProblemAsync(TaskSaga task, DateTimeOffset at, JsonElement data, CancellationToken ct)
    {
        var title = Text(data, "title") ?? Text(data, "message");
        if (string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        title = title.Length > ProblemTitleMax ? title[..ProblemTitleMax] : title;
        var details = Text(data, "details") ?? string.Empty;
        journal.Append(task, at, TaskEvents.Error, TaskEvents.Agent, new ErrorData("agent_problem", title, true));
        try
        {
            await inbox.ReportAsync(new InboxSuggestionReport(
                new InboxSuggestionDraft(task.TenantId, task.UserId, InboxSources.Agent, title, details.Length > 0 ? details : null, task.ProjectId, task.Id),
                InboxFingerprint.Create(InboxSources.Agent, task.ProjectId, title)), ct);
        }
        catch (ProblemException)
        {
            // The inbox is a convenience; a rejected report never stops the task.
        }
    }

    private async ValueTask<ExecutionResult?> DecideAsync(TaskExecution execution, ExecutionState state, JsonElement data, CancellationToken ct)
    {
        var task = execution.Task;
        var requestId = Text(data, "request_id") ?? string.Empty;
        var tool = Text(data, "tool") ?? string.Empty;
        var input = data.TryGetProperty("input", out var found) ? found : default;
        var policy = await policies.GetEffectiveAsync(task.TenantId, task.ProjectId, ct);
        var check = PermissionEvaluator.Evaluate(policy, tool, input, WritePolicy(execution.Definition.AgentDefinition));
        if (TaskModes.Effective(execution.Definition, state) != TaskModes.Agent &&
            (check.Category != ReadCategory || tool is VpsTools.Exec or VpsTools.Write))
        {
            // Plan and Ask never write or run commands, whatever the CLI or the policy says.
            check = check with { Verdict = PermissionVerdict.Deny, Reason = "This mode is read-only." };
        }

        if (plugins is not null && check.Verdict != PermissionVerdict.Deny
            && (tool is "Bash" or "Agent" or "Task" or PermissionEvaluator.CodexCommand or "RemoteExec" || VpsTools.IsAgentTool(tool))
            && await plugins.BeforeCommandAsync(task, requestId, tool, ct) is { } commandDenied)
        {
            journal.Append(task, execution.Now, TaskEvents.Error, TaskEvents.System,
                new ErrorData("plugin_denied", commandDenied, true));
            await TrySendAsync(task, state.JobId!, new { type = "permission_decision", request_id = requestId, decision = "deny", reason = commandDenied }, ct);
            return null;
        }

        if (plugins is not null && check.Verdict != PermissionVerdict.Deny && check.Path is { } writePath && TaskPluginHooks.IsWriteTool(tool)
            && TaskModes.Effective(execution.Definition, state) == TaskModes.Agent
            && await plugins.BeforeWriteAsync(task, requestId, tool, writePath, input, Flag(data, "new_file"), ct) is { } denied)
        {
            journal.Append(task, execution.Now, TaskEvents.Error, TaskEvents.System, new ErrorData("plugin_denied", $"{writePath}: {denied}", true));
            await TrySendAsync(task, state.JobId!, new { type = "permission_decision", request_id = requestId, decision = "deny", reason = denied }, ct);
            return null;
        }

        if (VpsTools.IsAgentTool(tool) && check.Verdict != PermissionVerdict.Deny)
        {
            var call = new VpsToolCall(tool, input);
            if (check.Verdict == PermissionVerdict.Allow)
            {
                await ScheduleVpsAsync(task, state, requestId, call, ct);
                return null;
            }
            state.VpsApprovals[requestId] = call;
        }

        if (check.Verdict != PermissionVerdict.Ask)
        {
            var allow = check.Verdict == PermissionVerdict.Allow;
            await TrySendAsync(task, state.JobId!, new { type = "permission_decision", request_id = requestId,
                decision = allow ? "allow" : "deny", reason = check.Reason }, ct);
            return null;
        }

        var approvalInput = new Dictionary<string, object?> { ["category"] = check.Category, ["tool"] = tool };
        if (check.Command is not null)
        {
            approvalInput["command"] = check.Command;
        }

        if (check.Path is not null)
        {
            approvalInput["path"] = check.Path;
        }

        if (check.SuggestedPattern is not null)
        {
            approvalInput["suggested_rule"] = new { pattern = check.SuggestedPattern, action = PermissionActions.Allow, source = PermissionActions.ApprovalSource };
        }

        return new ExecutionResult(ExecutionOutcome.WaitingApproval, $"Approval required: {check.Command ?? check.Path ?? tool}", check.Tool,
            JsonSerializer.SerializeToElement(approvalInput, TaskWire.Json), RequestId: requestId);
    }

    private async Task ScheduleVpsAsync(TaskSaga task, ExecutionState state, string requestId, VpsToolCall call, CancellationToken ct)
    {
        try
        {
            if (vpsTools is null || task.ProjectId is null || state.VpsRunnerId is null || state.RunnerId is null)
            {
                throw Problems.Conflict("vps_unavailable", "The task has no managed VPS.");
            }
            state.VpsJobs[requestId] = await vpsTools.ScheduleAsync(task.TenantId, task.ProjectId, state.VpsRunnerId,
                state.RunnerId, task.Id, requestId, call.Tool, call.Input, ct);
        }
        catch (ProblemException error)
        {
            await TrySendAsync(task, state.JobId!, new { type = "server_result", request_id = requestId,
                error = error.Message }, ct);
        }
    }

    private static AccountLimits ParseLimits(JsonElement limits) => new(Window(limits, "five_hour"), Window(limits, "weekly"));

    private static LimitWindow? Window(JsonElement limits, string name) =>
        limits.TryGetProperty(name, out var window) && window.ValueKind == JsonValueKind.Object
            && window.TryGetProperty("used_percent", out var used) && used.TryGetDouble(out var percent)
            && window.TryGetProperty("resets_at", out var resets) && resets.TryGetInt64(out var epoch)
            ? new LimitWindow(percent, DateTimeOffset.FromUnixTimeSeconds(epoch)) : null;

    private async ValueTask<ExecutionResult> FinishAsync(TaskExecution execution, ExecutionState state, RunnerJob job, CancellationToken ct)
    {
        var task = execution.Task;
        var minutes = state.StepStartedAt is { } started ? Math.Max(0, ((job.FinishedAt ?? execution.Now) - started).TotalMinutes) : 0;
        if (state.LimitReason is { } stopped)
        {
            if (state.AccountId is { } stoppedAccount && state.StepStartedAt is not null)
            {
                await credentials.ReportAsync(stoppedAccount, task.TenantId, AccountOutcome.Ok, null, minutes, ct, state.PoolUsageId);
                state.StepStartedAt = null;
            }

            state.AttemptPrompt = null;
            state.LimitReason = null;
            task.WriteState(state);
            journal.Append(task, execution.Now, TaskEvents.Error, TaskEvents.System, new ErrorData("budget_limit", stopped, true));
            return new ExecutionResult(ExecutionOutcome.LimitReached, stopped);
        }

        if (job.Status != RunnerJobStatus.Succeeded)
        {
            if (state.AccountId is { } used && state.StepStartedAt is not null)
            {
                var limit = AgentLimitDetector.Detect(job.Error?.Message, execution.Now);
                var expired = AgentLimitDetector.CredentialExpired(job.Error?.Message);
                var outcome = limit is not null ? AccountOutcome.RateLimited : expired ? AccountOutcome.Expired : AccountOutcome.Ok;
                await credentials.ReportAsync(used, task.TenantId, outcome, limit?.ResetsAt, minutes, ct, state.PoolUsageId);
                state.StepStartedAt = null;
                task.WriteState(state);
                if (limit is not null || expired)
                {
                    state.ExcludedAccounts.Add(used);
                    state.Session = null;
                    state.AccountId = null;
                    state.JobId = null;
                    journal.Append(task, execution.Now, TaskEvents.Log, TaskEvents.System, new
                    {
                        stream = "stderr",
                        line = expired ? "The agent credential expired; trying the next account."
                            : limit?.ResetsAt is { } at ? $"The agent account hit its usage limit (resets {at:u}); trying the next account."
                            : "The agent account hit its usage limit; trying the next account.",
                        source = Tool,
                    });
                    return await StartAsync(execution, state, true, ct);
                }
            }

            state.AttemptPrompt = null;
            task.WriteState(state);
            return new ExecutionResult(ExecutionOutcome.Failed,
                job.Error?.Message ?? $"The agent job ended as {job.Status.ToString().ToLowerInvariant()}.",
                ErrorCode: job.Error?.Code == EngineUnavailable ? EngineUnavailable : null);
        }

        if (state.AccountId is { } finished && state.StepStartedAt is not null)
        {
            await credentials.ReportAsync(finished, task.TenantId, AccountOutcome.Ok, null, minutes, ct, state.PoolUsageId);
            state.StepStartedAt = null;
        }

        state.AttemptPrompt = null;
        var output = job.Output ?? default;
        state.Session = Text(output, "session") ?? state.Session;
        state.BaselineTree = Text(output, "baseline_tree") ?? state.BaselineTree;
        task.BaseRef = state.BaselineTree;
        task.HeadRef = Text(output, "final_tree");
        var files = new List<TaskFileRow>();
        if (output.ValueKind == JsonValueKind.Object && output.TryGetProperty("files", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            files.AddRange(list.EnumerateArray().Select(ToRow(task.Id)));
        }

        var mode = TaskModes.Effective(execution.Definition, state);
        if (mode != TaskModes.Agent && files.Count > 0)
        {
            // Defence in depth: an engine that cannot be stopped from writing (no permission channel) is undone here.
            journal.Append(task, execution.Now, TaskEvents.Error, TaskEvents.System,
                new ErrorData("read_only_violation", $"The agent changed {files.Count} file(s) in {mode} mode; the changes were discarded.", false));
            state.Paths = files.Select(file => file.Path).ToList();
            task.WriteState(state);
            await reverter.RevertAsync(task, ct);

            files.Clear();
        }

        if (mode == TaskModes.Agent)
        {
            task.WriteState(state);
            await ApplyAfterWriteAsync(execution, output, files, ct);
        }

        if (mode == TaskModes.Agent)
        {
            await journal.ReplaceFilesAsync(task, execution.Now, files, ct);
        }

        state.Paths = files.Select(file => file.Path).ToList();
        state.Review = files.Count > 0 ? ExecutionState.ReviewPending : null;
        if (mode == TaskModes.Agent && state.Branch is not null && task.ProjectId is not null)
        {
            await SubmitAsync(execution, state, files.Count, ct);
        }

        if (mode == TaskModes.Plan && Text(output, "stopped") != "limit")
        {
            var plan = (string.IsNullOrWhiteSpace(state.Plan) ? state.LastMessage : state.Plan)?.Trim();
            if (string.IsNullOrEmpty(plan))
            {
                task.WriteState(state);
                return Fail("The agent finished without producing a plan.");
            }

            state.Plan = plan;
            task.WriteState(state);
            journal.Append(task, execution.Now, TaskEvents.Plan, TaskEvents.Agent, new PlanData(PlanStates.Proposed, plan, PlanText.Steps(plan)));
            return new ExecutionResult(ExecutionOutcome.WaitingPlan, "The plan is ready for your approval.");
        }

        if (mode == TaskModes.Ask && task.ProjectId is { } askProject && Text(output, "stopped") != "limit")
            await branches.DiscardAsync(task.TenantId, askProject, task.Id, ct);

        task.WriteState(state);
        var summary = Text(output, "summary") is { Length: > 0 } text ? text : $"The agent finished. {files.Count} file(s) changed.";
        return Text(output, "stopped") == "limit"
            ? new ExecutionResult(ExecutionOutcome.LimitReached, "The task reached its execution budget.")
            : new ExecutionResult(ExecutionOutcome.Succeeded, summary, SummaryAsMessage: false);
    }

    /// <summary>Commits the work on the task branch and opens (or updates) its pull request; the work is the review.</summary>
    private async ValueTask SubmitAsync(TaskExecution execution, ExecutionState state, int fileCount, CancellationToken ct)
    {
        var task = execution.Task;
        var input = execution.Definition.Input ?? string.Empty;
        var title = input.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? task.Id;
        if (title.Length > 80)
        {
            title = title[..80].TrimEnd() + "…";
        }

        var agentName = Text(execution.Definition.AgentDefinition, "name") ?? "AI Hub agent";
        var result = await branches.SubmitAsync(new TaskSubmission(task.TenantId, task.ProjectId!, task.Id, title, input, task.AgentId, agentName, task.UserId), ct);
        state.PullRequestId = result.PullRequestId;
        state.SubmittedCommit = result.Commit ?? state.SubmittedCommit;
        state.Review = result.Changed || fileCount > 0 ? ExecutionState.ReviewPending : null;
        if (result.Number is { } number)
        {
            journal.Append(task, execution.Now, TaskEvents.Message, TaskEvents.System,
                new MessageData($"Pull request #{number} opened from {state.Branch}."));
        }
    }

    /// <summary>Asks the plugins about every written file; a file a plugin reverts is restored on the station and leaves the review.</summary>
    internal async ValueTask ApplyAfterWriteAsync(TaskExecution execution, JsonElement output, List<TaskFileRow> files, CancellationToken ct)
    {
        if (plugins is null || files.Count == 0)
        {
            return;
        }

        var task = execution.Task;
        var reverts = await plugins.AfterWriteAsync(task, files.Select((file, index) => (file.Path, ShaOf(output, index), file.Change)).ToList(), ct);
        if (reverts.Count == 0)
        {
            return;
        }

        await reverter.RevertPathsAsync(task, reverts.Keys.ToList(), ct);
        foreach (var (path, reason) in reverts)
        {
            journal.Append(task, execution.Now, TaskEvents.Error, TaskEvents.System, new ErrorData("plugin_reverted", $"{path}: {reason}", true));
        }

        files.RemoveAll(file => reverts.ContainsKey(file.Path));
    }

    private static string? ShaOf(JsonElement output, int index) =>
        output.ValueKind == JsonValueKind.Object && output.TryGetProperty("files", out var list) && list.ValueKind == JsonValueKind.Array
        && index < list.GetArrayLength() ? Text(list[index], "sha256") : null;

    private static Func<JsonElement, TaskFileRow> ToRow(string taskId) => file =>
    {
        var path = Text(file, "path") ?? string.Empty;
        var diff = Text(file, "unified_diff") ?? string.Empty;
        return new TaskFileRow
        {
            TaskId = taskId,
            Path = path,
            Change = Text(file, "change") ?? "modified",
            Additions = (int)Number(file, "additions"),
            Deletions = (int)Number(file, "deletions"),
            UnifiedDiff = diff,
            Diff = JsonSerializer.Serialize(UnifiedDiff.ToHunks(path, diff, false), TaskWire.Json),
        };
    };

    private async Task TrySendAsync(TaskSaga task, string jobId, object data, CancellationToken ct)
    {
        try
        {
            await dispatcher.SendInputAsync(task.TenantId, jobId, JsonSerializer.SerializeToElement(data, TaskWire.Json), ct);
        }
        catch (ProblemException)
        {
            // The job is no longer running; the next poll sees its result.
        }
    }

    private async Task<ExecutionResult?> CheckEngineAsync(TaskSaga task, RunnerSummary station, string worktree, string provider, CancellationToken ct)
    {
        // The station advertises agent.cli as a tool even when individual engines are missing.
        // Probe only a fixed executable name with the station's PATH and no job credentials.
        var executable = provider switch
        {
            ModelProviders.ClaudeCode => "claude",
            ModelProviders.Codex => "codex",
            ModelProviders.Gemini => "agy",
            _ => throw new InvalidOperationException("Unsupported CLI provider."),
        };
        if (!station.Capabilities.Contains(ExecTool))
            return Fail("The project's station cannot check the coding-agent CLI.");

        var timeout = TimeSpan.FromSeconds(10);
        var input = JsonSerializer.SerializeToElement(new
        {
            worktree_id = worktree,
            command = $"path=$(command -v {executable}) && test -f \"$path\" && test -x \"$path\"",
            timeout_s = 5,
        });
        var probe = await dispatcher.DispatchAsync(new RunnerJobRequest(task.TenantId, station.Id, ExecTool, input, task.Id,
            Timeout: timeout, Pinned: true), ct);
        if (!probe.IsFinished)
            probe = await dispatcher.WaitAsync(task.TenantId, probe.Id, timeout, ct);

        if (probe.Status != RunnerJobStatus.Succeeded || probe.Output is not { } output ||
            !output.TryGetProperty("exit_code", out var exit) || !exit.TryGetInt32(out var code))
            return Fail("Could not verify the coding-agent CLI on the project's station.");

        return code == 0 ? null : new ExecutionResult(ExecutionOutcome.Failed,
            $"The {executable} CLI is not installed on this station", ErrorCode: EngineUnavailable);
    }

    private static ExecutionResult Fail(string message) => new(ExecutionOutcome.Failed, message);

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool Flag(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static long Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? (long)value.GetDouble()
            : 0;

    private static string? WritePolicy(JsonElement agent) =>
        agent.ValueKind == JsonValueKind.Object && agent.TryGetProperty("approval_policy", out var policy) && policy.ValueKind == JsonValueKind.Object
            ? Text(policy, ApprovalRisks.Write)
            : null;
}
