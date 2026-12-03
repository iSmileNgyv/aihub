using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Models.Contracts;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Repos.Contracts;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Tasks.Application;
using AiHub.Modules.Tasks.Domain;
using AiHub.Modules.Tasks.Infrastructure;
using AiHub.Modules.Tasks.Infrastructure.Persistence;
using AiHub.Modules.WorkItems.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TaskStatus = AiHub.Modules.Tasks.Domain.TaskStatus;
using TaskSaga = AiHub.Modules.Tasks.Application.TaskLifecycle.TaskSaga;

namespace AiHub.Modules.Tasks.Tests;

public sealed class RealTaskExecutorTests
{
    private const string SecretValue = "s3cr3t-token-value";
    private const string HiddenValue = "hidden-db-password";
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("station")]
    [InlineData("vps_hand")]
    public async Task Cli_is_never_dispatched_when_the_engine_is_unavailable(string kind)
    {
        var rig = new Rig { RunnerKind = kind };
        rig.Dispatcher.CliPresent = false;

        var result = await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Plan, null), default);

        Assert.Equal(ExecutionOutcome.Failed, result.Outcome);
        Assert.DoesNotContain(rig.Dispatcher.Requests, request => request.Tool == RealTaskExecutor.Tool);
        if (kind == "vps_hand") Assert.Empty(rig.Dispatcher.Requests);
    }

    [Fact]
    public async Task Agent_gets_env_names_and_only_agent_access_values_as_job_secrets()
    {
        var rig = new Rig();
        var result = await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Plan, null), default);

        Assert.Equal(ExecutionOutcome.Continue, result.Outcome);
        var request = Assert.Single(rig.Dispatcher.Requests);
        var args = request.Input.GetRawText();
        Assert.DoesNotContain(SecretValue, args, StringComparison.Ordinal);
        Assert.DoesNotContain(HiddenValue, args, StringComparison.Ordinal);
        Assert.Contains("API_TOKEN", request.Input.GetProperty("prompt").GetString(), StringComparison.Ordinal);
        Assert.Contains("DB_PASSWORD", request.Input.GetProperty("prompt").GetString(), StringComparison.Ordinal);
        Assert.Equal(SecretValue, request.Secrets!["projenv_API_TOKEN"]);
        Assert.DoesNotContain(HiddenValue, request.Secrets.Values);
        Assert.Equal("projenv_API_TOKEN", request.Input.GetProperty("secret_env").GetProperty("API_TOKEN").GetString());
        Assert.False(request.Input.GetProperty("secret_env").TryGetProperty("DB_PASSWORD", out _));
        Assert.All(rig.Db.Events.Local, row => Assert.DoesNotContain(SecretValue, row.Data, StringComparison.Ordinal));
        Assert.DoesNotContain(SecretValue, rig.Task.Execution ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Agent_env_never_overrides_engine_credentials_or_accepts_bad_names()
    {
        var env = new FakeEnvironment(["ANTHROPIC_API_KEY", "bad name"], new Dictionary<string, string> { ["ANTHROPIC_API_KEY"] = "x", ["bad name"] = "y" });
        var context = await AgentEnvironment.BuildAsync(env, "ten_1", "prj_1", ["ANTHROPIC_API_KEY"], default);
        Assert.Empty(context.Values);
        Assert.DoesNotContain("bad name", context.PromptNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reaching_max_cost_stops_the_agent_and_pauses_the_task_with_a_reason()
    {
        var rig = new Rig { MaxCost = "1.50" };
        var state = rig.Running();
        rig.Dispatcher.Events.Add(Usage(1, cost: 2.0));
        rig.Task.WriteState(state);

        var running = await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Poll, state), default);
        Assert.Equal(ExecutionOutcome.Continue, running.Outcome);
        Assert.Single(rig.Dispatcher.Cancelled);

        rig.Dispatcher.Events.Clear();
        rig.Dispatcher.Job = rig.Dispatcher.Job with { Status = RunnerJobStatus.Cancelled, FinishedAt = Now };
        var done = await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Poll, rig.Task.ReadState()), default);
        Assert.Equal(ExecutionOutcome.LimitReached, done.Outcome);
        Assert.Contains("cost limit", done.Summary, StringComparison.Ordinal);
        Assert.Contains(rig.Db.Events.Local, row => row.Kind == "error" && row.Data.Contains("budget_limit", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cost_under_the_limit_keeps_running()
    {
        var rig = new Rig { MaxCost = "5" };
        var state = rig.Running();
        rig.Dispatcher.Events.Add(Usage(1, cost: 2.0));
        var result = await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Poll, state), default);
        Assert.Equal(ExecutionOutcome.Continue, result.Outcome);
        Assert.Empty(rig.Dispatcher.Cancelled);
    }

    [Fact]
    public async Task Codex_token_usage_cancels_the_live_job_then_pauses_the_task()
    {
        var rig = new Rig { Provider = ModelProviders.Codex, Model = "gpt-6.2-sol", MaxCost = "0.00004" };
        var state = rig.Running();
        rig.Dispatcher.Events.Add(new RunnerJobEvent(1, 1, "job.event", JsonSerializer.SerializeToElement(
            new { type = "job.event", kind = "agent", agent = new { step = "usage", data = new { input_tokens = 10, cached_tokens = 4, output_tokens = 3 } } }), Now));

        var polling = await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Poll, state), default);
        Assert.Equal(ExecutionOutcome.Continue, polling.Outcome);
        Assert.Equal(0.0000424m, rig.Task.ReadState().Cost);
        Assert.Single(rig.Dispatcher.Cancelled);

        rig.Dispatcher.Job = rig.Dispatcher.Job with { Status = RunnerJobStatus.Cancelled, FinishedAt = Now };
        var ended = await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Poll, null), default);
        Assert.Equal(ExecutionOutcome.LimitReached, ended.Outcome);
        Assert.Contains("$0.00004", ended.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_codex_price_blocks_a_budgeted_run_before_dispatch()
    {
        var rig = new Rig { Provider = ModelProviders.Codex, Model = "unpriced-model", MaxCost = "1" };
        var result = await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Plan, null), default);
        Assert.Equal(ExecutionOutcome.Failed, result.Outcome);
        Assert.Empty(rig.Dispatcher.Requests);
    }

    [Fact]
    public async Task Missing_cli_usage_does_not_block_later_events()
    {
        var rig = new Rig();
        var state = rig.Running();
        rig.Dispatcher.Events.Add(new RunnerJobEvent(1, 1, "job.event",
            JsonSerializer.SerializeToElement(new { type = "job.event", kind = "agent", agent = new { step = "usage", data = (object?)null } }), Now));
        rig.Dispatcher.Events.Add(Usage(2, cost: 2.0));

        var result = await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Poll, state), default);

        Assert.Equal(ExecutionOutcome.Continue, result.Outcome);
        Assert.Equal(2m, rig.Task.ReadState().Cost);
        Assert.Single(rig.Db.Events.Local, row => row.Kind == "usage");
    }

    [Fact]
    public async Task Provider_rate_limits_are_forwarded_to_the_account_without_a_usage_event()
    {
        var rig = new Rig();
        var state = rig.Running();
        state.AccountId = "acc_1";
        rig.Dispatcher.Events.Add(new RunnerJobEvent(1, 1, "job.event",
            JsonSerializer.SerializeToElement(new { type = "job.event", kind = "agent", agent = new { step = "usage", data = new
            {
                rate_limits = new { five_hour = new { used_percent = 22.5, resets_at = 1796141400 }, weekly = new { used_percent = 43.0, resets_at = 1796508000 } },
            } } }), Now));

        await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Poll, state), default);

        var seen = Assert.Single(rig.Credentials.Observed);
        Assert.Equal(22.5, seen.FiveHour!.UsedPercent);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796508000), seen.Weekly!.ResetsAt);
        Assert.DoesNotContain(rig.Db.Events.Local, row => row.Kind == "usage");
    }

    [Fact]
    public async Task An_agent_reported_problem_goes_to_the_inbox_with_a_stable_fingerprint()
    {
        var rig = new Rig();
        var state = rig.Running();
        rig.Dispatcher.Events.Add(Message(1, "Done.\nAIHUB_PROBLEM: Test 12 fails on /api/users"));
        rig.Dispatcher.Events.Add(Message(2, "AIHUB_PROBLEM: Test 99 fails on /api/users"));
        await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Poll, state), default);

        Assert.Equal(2, rig.Inbox.Reports.Count);
        Assert.Equal(rig.Inbox.Reports[0].Fingerprint, rig.Inbox.Reports[1].Fingerprint);
        var draft = rig.Inbox.Reports[0].Draft;
        Assert.Equal((InboxSources.Agent, "usr_1", "prj_1", "tsk_1"), (draft.Source, draft.OwnerId, draft.ProjectId, draft.TaskId));
        Assert.Contains("fails", draft.Title, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_inbox_never_stops_the_task()
    {
        var rig = new Rig();
        rig.Inbox.Throw = true;
        var state = rig.Running();
        rig.Dispatcher.Events.Add(Message(1, "AIHUB_PROBLEM: boom"));
        var result = await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Poll, state), default);
        Assert.Equal(ExecutionOutcome.Continue, result.Outcome);
    }


    [Theory]
    [InlineData("plan")]
    [InlineData("ask")]
    public async Task Plan_and_ask_start_read_only_in_a_task_workspace(string mode)
    {
        var rig = new Rig { Mode = mode };
        var result = await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Plan, null), default);

        Assert.Equal(ExecutionOutcome.Continue, result.Outcome);
        Assert.Equal(1, rig.Branches.Begun);
        Assert.Equal(mode, Assert.Single(rig.Dispatcher.Requests).Input.GetProperty("mode").GetString());
    }

    [Fact]
    public async Task A_finished_plan_run_waits_for_approval_with_structured_steps()
    {
        var rig = new Rig { Mode = "plan" };
        var state = rig.Running();
        rig.Dispatcher.Events.Add(PlanMessage(1, "- [ ] Reproduce the bug\n- [ ] Fix it\n2. Add tests"));
        rig.Dispatcher.Events.Add(Message(2, "The plan is above."));
        await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Poll, state), default);
        rig.Dispatcher.Events.Clear();
        rig.Dispatcher.Job = rig.Dispatcher.Job with { Status = RunnerJobStatus.Succeeded, FinishedAt = Now, Output = JsonSerializer.SerializeToElement(new { session = "ses_1" }) };

        var done = await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Poll, rig.Task.ReadState()), default);

        Assert.Equal(ExecutionOutcome.WaitingPlan, done.Outcome);
        var plan = Assert.Single(rig.Db.Events.Local, row => row.Kind == "plan");
        using var data = JsonDocument.Parse(plan.Data);
        Assert.Equal("proposed", data.RootElement.GetProperty("state").GetString());
        Assert.Equal(["Reproduce the bug", "Fix it", "Add tests"], data.RootElement.GetProperty("steps").EnumerateArray().Select(step => step.GetProperty("text").GetString()));
        Assert.DoesNotContain(rig.Db.Events.Local, row => row.Kind == "message" && row.Data.Contains("Reproduce the bug", StringComparison.Ordinal));
        Assert.Equal(0, rig.Branches.Begun);
        Assert.Null(rig.Task.ReadState().Review);
    }

    [Fact]
    public async Task A_plan_without_ExitPlanMode_falls_back_to_the_last_agent_message()
    {
        var rig = new Rig { Mode = "plan" };
        var state = rig.Running();
        rig.Dispatcher.Events.Add(Message(1, "- [ ] Only step"));
        await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Poll, state), default);
        rig.Dispatcher.Events.Clear();
        rig.Dispatcher.Job = rig.Dispatcher.Job with { Status = RunnerJobStatus.Succeeded, FinishedAt = Now, Output = JsonSerializer.SerializeToElement(new { }) };

        var done = await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Poll, rig.Task.ReadState()), default);

        Assert.Equal(ExecutionOutcome.WaitingPlan, done.Outcome);
        Assert.Equal("- [ ] Only step", rig.Task.ReadState().Plan);
    }

    [Fact]
    public async Task An_approved_plan_continues_the_same_session_in_agent_mode_on_a_task_branch()
    {
        var rig = new Rig { Mode = "plan" };
        var state = new ExecutionState { Mode = "agent", AccountId = "acc_1", Session = "ses_1", Plan = "- [ ] Fix it", AttemptPrompt = "Follow the plan: - [ ] Fix it" };
        var result = await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Plan, state), default);

        Assert.Equal(ExecutionOutcome.Continue, result.Outcome);
        var input = Assert.Single(rig.Dispatcher.Requests).Input;
        Assert.Equal("agent", input.GetProperty("mode").GetString());
        Assert.Equal("ses_1", input.GetProperty("session").GetString());
        Assert.Contains("Follow the plan", input.GetProperty("prompt").GetString(), StringComparison.Ordinal);
        Assert.Equal(1, rig.Branches.Begun);
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("ask")]
    public async Task Writes_and_commands_are_denied_in_read_only_modes_even_when_the_policy_allows_them(string mode)
    {
        var rig = new Rig { Mode = mode, AllowAll = true };
        var state = rig.Running();
        rig.Dispatcher.Events.Add(PermissionRequest(1, "req_edit", "Edit", new { file_path = "/w/a.txt" }));
        rig.Dispatcher.Events.Add(PermissionRequest(2, "req_bash", "Bash", new { command = "npm test" }));
        rig.Dispatcher.Events.Add(PermissionRequest(3, "req_read", "Read", new { file_path = "/w/a.txt" }));
        await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Poll, state), default);

        var decisions = rig.Dispatcher.Sent.ToDictionary(x => x.GetProperty("request_id").GetString()!, x => x.GetProperty("decision").GetString());
        Assert.Equal("deny", decisions["req_edit"]);
        Assert.Equal("deny", decisions["req_bash"]);
        Assert.Equal("allow", decisions["req_read"]);
    }

    [Fact]
    public async Task Ask_that_changed_files_anyway_is_reverted_and_never_reviewed()
    {
        var rig = new Rig { Mode = "ask" };
        var state = rig.Running();
        rig.Dispatcher.Job = rig.Dispatcher.Job with
        {
            Status = RunnerJobStatus.Succeeded, FinishedAt = Now,
            Output = JsonSerializer.SerializeToElement(new { summary = "Answer.", files = new[] { new { path = "a.txt", change = "modified", additions = 1, deletions = 0, unified_diff = "" } } }),
        };

        var done = await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Poll, state), default);

        Assert.Equal(ExecutionOutcome.Succeeded, done.Outcome);
        Assert.Equal(1, rig.Reverter.Calls);
        Assert.Null(rig.Task.ReadState().Review);
        Assert.Contains(rig.Db.Events.Local, row => row.Kind == "error" && row.Data.Contains("read_only_violation", StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Db.Events.Local, row => row.Kind == "file_change");
    }


    [Fact]
    public async Task Plugin_before_write_deny_denies_the_tool_with_the_plugin_reason_and_respects_allowed_paths()
    {
        var rig = new Rig { AllowAll = true };
        var state = rig.Running();
        rig.Dispatcher.Events.Add(PermissionRequest(1, "req_bad", "Write", new { file_path = "site/extensions/forbidden.obj", content = "x" }));
        rig.Dispatcher.Events.Add(PermissionRequest(2, "req_ok", "Edit", new { file_path = "site/extensions/ok.obj", old_string = "a", new_string = "b" }));
        await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Poll, state), default);

        var decisions = rig.Dispatcher.Sent.ToDictionary(x => x.GetProperty("request_id").GetString()!);
        Assert.Equal("deny", decisions["req_bad"].GetProperty("decision").GetString());
        Assert.Equal("Writing here is not allowed.", decisions["req_bad"].GetProperty("reason").GetString());
        Assert.Equal("allow", decisions["req_ok"].GetProperty("decision").GetString());
        var gate = Assert.Single(rig.Hooks.Requests, x => x.Event == HookEvents.FileBeforeWrite && x.Data.GetProperty("path").GetString() == "site/extensions/forbidden.obj");
        Assert.Contains(rig.Hooks.Requests, request => request.Event == HookEvents.FileBeforeWrite
            && request.Data.GetProperty("path").GetString() == "site/extensions/ok.obj");
        Assert.Equal(rig.Task.UserId, gate.UserId);
        Assert.Equal("tsk_1", gate.Data.GetProperty("task_id").GetString());
        Assert.Equal(AiHub.Modules.Tasks.Application.TaskPluginHooks.Sha("x"), gate.Data.GetProperty("content_sha256").GetString());
        Assert.Equal(1, gate.Data.GetProperty("size").GetInt32());
        Assert.Contains(rig.Db.Events.Local, row => row.Kind == "error" && row.Data.Contains("plugin_denied", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Plugin_gate_is_not_asked_for_reads_or_in_read_only_modes()
    {
        var rig = new Rig { Mode = "plan", AllowAll = true };
        var state = rig.Running();
        rig.Dispatcher.Events.Add(PermissionRequest(1, "req_read", "Read", new { file_path = "src/a.ts" }));
        rig.Dispatcher.Events.Add(PermissionRequest(2, "req_edit", "Edit", new { file_path = "src/a.ts", new_string = "b" }));
        await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Poll, state), default);
        Assert.Empty(rig.Hooks.Requests);
    }

    [Fact]
    public async Task Plugin_after_write_revert_restores_only_that_file_and_drops_it_from_review()
    {
        var rig = new Rig();
        rig.Running();
        var output = JsonSerializer.SerializeToElement(new
        {
            files = new[]
            {
                new { path = "src/revert-me.ts", change = "modified", sha256 = "aa" },
                new { path = "src/keep.ts", change = "modified", sha256 = "bb" },
            },
        });
        var files = new List<TaskFileRow> { new() { TaskId = "tsk_1", Path = "src/revert-me.ts", Change = "modified" }, new() { TaskId = "tsk_1", Path = "src/keep.ts", Change = "modified" } };

        await rig.Executor.ApplyAfterWriteAsync(rig.Execution(ExecutionStage.Poll, null), output, files, default);

        Assert.Equal(["src/revert-me.ts"], rig.Reverter.RevertedPaths);
        Assert.Equal(["src/keep.ts"], files.Select(x => x.Path));
        var after = rig.Hooks.Requests.Where(x => x.Event == HookEvents.FileAfterWrite).ToList();
        Assert.Equal(2, after.Count);
        Assert.Equal("aa", after[0].Data.GetProperty("content_sha256").GetString());
        Assert.Contains(rig.Db.Events.Local, row => row.Kind == "error" && row.Data.Contains("plugin_reverted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Plugin_instructions_are_appended_to_the_prompt_and_mcp_servers_reach_the_station_with_secret_headers()
    {
        var rig = new Rig
        {
            Extensions = new PluginAgentExtensions("Follow the checker rules.",
                [new PluginMcpServer("com.example.checker", "lint", "https://plugin.example/mcp", ["lint.run"], new Dictionary<string, string> { ["Authorization"] = "Bearer plugin-secret" })]),
        };
        await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Plan, null), default);

        var request = Assert.Single(rig.Dispatcher.Requests);
        var prompt = request.Input.GetProperty("prompt").GetString()!;
        Assert.Contains("Follow the checker rules.", prompt, StringComparison.Ordinal);
        Assert.True(prompt.IndexOf("Follow the checker rules.", StringComparison.Ordinal) > prompt.IndexOf("Fix the bug", StringComparison.Ordinal));
        var server = Assert.Single(request.Input.GetProperty("mcp_servers").EnumerateArray());
        Assert.Equal("com_example_checker_lint", server.GetProperty("key").GetString());
        Assert.Equal("https://plugin.example/mcp", server.GetProperty("url").GetString());
        var secretName = server.GetProperty("headers").GetProperty("Authorization").GetString()!;
        Assert.Equal("Bearer plugin-secret", request.Secrets![secretName]);
        Assert.DoesNotContain("plugin-secret", request.Input.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_plugins_the_station_input_has_no_mcp_servers()
    {
        var rig = new Rig();
        await rig.Executor.RunAsync(rig.Execution(ExecutionStage.Plan, null), default);
        Assert.Empty(Assert.Single(rig.Dispatcher.Requests).Input.GetProperty("mcp_servers").EnumerateArray());
    }

    [Fact]
    public async Task Task_lifecycle_notifications_use_one_idempotency_key_per_task()
    {
        var rig = new Rig();
        var hooks = new TaskPluginHooks(rig.Hooks);
        await hooks.StartedAsync(rig.Task, default);
        await hooks.FinishedAsync(rig.Task, default);
        Assert.Equal(["task.started:tsk_1", "task.finished:tsk_1"], rig.Hooks.Requests.Select(x => x.IdempotencyKey));
        Assert.Equal("started", rig.Hooks.Requests[0].Data.GetProperty("status").GetString());
        Assert.Equal("finished", rig.Hooks.Requests[1].Data.GetProperty("status").GetString());
    }

    private static RunnerJobEvent PlanMessage(long seq, string content) => new(1, seq, "job.event",
        JsonSerializer.SerializeToElement(new { type = "job.event", kind = "agent", agent = new { step = "message", data = new { content, plan = true } } }), Now);

    private static RunnerJobEvent PermissionRequest(long seq, string requestId, string tool, object input) => new(1, seq, "job.event",
        JsonSerializer.SerializeToElement(new { type = "job.event", kind = "agent", agent = new { step = "permission_request", data = new { request_id = requestId, tool, input } } }), Now);

    private static RunnerJobEvent Message(long seq, string content) => new(1, seq, "job.event",
        JsonSerializer.SerializeToElement(new { type = "job.event", kind = "agent", agent = new { step = "message", data = new { content } } }), Now);

    private sealed class FakeInbox : IInboxSuggestions
    {
        public List<InboxSuggestionReport> Reports { get; } = [];
        public bool Throw { get; set; }

        public Task<string> AddAsync(InboxSuggestionDraft draft, CancellationToken cancellationToken) => Task.FromResult("sug_1");

        public Task<InboxReportResult> ReportAsync(InboxSuggestionReport report, CancellationToken cancellationToken)
        {
            if (Throw)
            {
                throw AiHub.BuildingBlocks.Errors.Problems.Validation(new Dictionary<string, string[]> { ["x"] = ["y"] });
            }

            Reports.Add(report);
            return Task.FromResult(new InboxReportResult(InboxReportOutcome.Created, "sug_1"));
        }
    }

    [Fact]
    public void Command_categories_that_are_not_allowed_make_codex_fail_closed()
    {
        var allowAll = new Dictionary<string, string> { ["run_commands"] = "allow", ["install_packages"] = "allow", ["commit"] = "allow", ["network"] = "allow", ["docker_start_stop"] = "allow" };
        Assert.False(RealTaskExecutor.AsksForCommands(new AgentPermissionPolicy(null, allowAll, [])));
        Assert.True(RealTaskExecutor.AsksForCommands(new AgentPermissionPolicy(null, allowAll,
            [new CommandRuleView("rule_1", "echo *", "never", "manual", Now)])));
        allowAll["install_packages"] = "ask";
        Assert.True(RealTaskExecutor.AsksForCommands(new AgentPermissionPolicy(null, allowAll, [])));
        Assert.True(RealTaskExecutor.AsksForCommands(new AgentPermissionPolicy(null, new Dictionary<string, string>(), [])));
    }

    [Theory]
    [InlineData("1", 1.0, true)]
    [InlineData("1", 0.99, false)]
    [InlineData(null, 100, false)]
    [InlineData("0", 5, false)]
    [InlineData("abc", 5, false)]
    public void Cost_limit_reason(string? max, double cost, bool stops) =>
        Assert.Equal(stops, RealTaskExecutor.CostLimitReason((decimal)cost, max) is not null);

    private static RunnerJobEvent Usage(long seq, double cost) => new(1, seq, "job.event",
        JsonSerializer.SerializeToElement(new { type = "job.event", kind = "agent", agent = new { step = "usage", data = new { input_tokens = 10, output_tokens = 5, cost } } }), Now);

    private sealed class Rig
    {
        public string RunnerKind { get; init; } = "station";
        public string? MaxCost { get; init; }
        public string? Mode { get; init; }
        public bool AllowAll { get; init; }
        public FakeBranches Branches { get; } = new();
        public FakeReverter Reverter { get; } = new();
        private FakeCredentials? credentials;
        public FakeCredentials Credentials => credentials ??= new(Account);
        public CredentialResolution? Account { get; init; }
        public string Provider { get; init; } = ModelProviders.ClaudeCode;
        public string? Model { get; init; }
        public FakeDispatcher Dispatcher { get; } = new();
        public TasksDbContext Db { get; } = new(new DbContextOptionsBuilder<TasksDbContext>().UseNpgsql("Host=unused").Options);
        public TaskSaga Task { get; } = new()
        {
            Id = "tsk_1", TenantId = "ten_1", UserId = "usr_1", AgentId = "agt_1", AgentVersion = 1, ProjectId = "prj_1",
            Definition = "{}", CreatedAt = Now, Status = TaskStatus.Running,
        };

        public RealTaskExecutor Executor => new(new FakeProjects(), new FakeRunners(RunnerKind), Dispatcher, Credentials, new FakePolicies(AllowAll),
            new TaskJournal(Db, new FakeIds()), Options.Create(new TaskExecutionOptions()), Branches,
            new FakeEnvironment(["API_TOKEN", "DB_PASSWORD"], new Dictionary<string, string> { ["API_TOKEN"] = SecretValue }), Inbox, Reverter,
            new TaskPluginHooks(Hooks, new ExtensionsOf(this)));

        public PluginStub Hooks { get; } = new();
        public PluginAgentExtensions Extensions { get; set; } = PluginAgentExtensions.None;

        public FakeInbox Inbox { get; } = new();

        public ExecutionState Running()
        {
            var state = new ExecutionState { JobId = "job_1", RunnerId = "run_1", WorktreeId = "wt_1", AccountSource = "ambient", StepStartedAt = Now.AddMinutes(-1) };
            Task.WriteState(state);
            return state;
        }

        public TaskExecution Execution(ExecutionStage stage, ExecutionState? state)
        {
            if (state is not null)
            {
                Task.WriteState(state);
            }

            var budget = MaxCost is null ? null : new TaskBudget(MaxCost, null, null);
            var definition = new TaskDefinition(new TaskEngine("cli", Provider, Model, null, null), budget, default, "Fix the bug", null, Mode);
            return new TaskExecution(Task, definition, stage, Now, null);
        }
    }

    private sealed class FakeDispatcher : IRunnerJobDispatcher
    {
        public List<RunnerJobRequest> Requests { get; } = [];
        public bool CliPresent { get; set; } = true;
        public List<string> Cancelled { get; } = [];
        public List<RunnerJobEvent> Events { get; } = [];
        public RunnerJob Job { get; set; } = new("job_1", "ten_1", "run_1", "tsk_1", "agent.cli", 1, RunnerJobStatus.Running, default, null, null, Now, null);

        public Task<RunnerJob> DispatchAsync(RunnerJobRequest request, CancellationToken cancellationToken)
        {
            if (request.Tool == "exec.run")
                return Task.FromResult(Job with { Status = RunnerJobStatus.Succeeded, Output = JsonSerializer.SerializeToElement(new { exit_code = CliPresent ? 0 : 1 }) });
            Requests.Add(request);
            return Task.FromResult(Job with { Input = request.Input });
        }

        public Task<RunnerJob?> GetAsync(string tenantId, string jobId, CancellationToken cancellationToken) => Task.FromResult<RunnerJob?>(Job);

        public Task<IReadOnlyList<RunnerJobEvent>> GetEventsAsync(string tenantId, string jobId, long afterSeq, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RunnerJobEvent>>(Events.Where(x => x.Seq > afterSeq).ToList());

        public Task<RunnerJob> WaitAsync(string tenantId, string jobId, TimeSpan timeout, CancellationToken cancellationToken) => Task.FromResult(Job);
        public List<JsonElement> Sent { get; } = [];

        public Task SendInputAsync(string tenantId, string jobId, JsonElement data, CancellationToken cancellationToken)
        {
            Sent.Add(data);
            return System.Threading.Tasks.Task.CompletedTask;
        }

        public Task CancelAsync(string tenantId, string jobId, string? reason, CancellationToken cancellationToken)
        {
            Cancelled.Add(reason ?? string.Empty);
            return System.Threading.Tasks.Task.CompletedTask;
        }
    }

    private sealed class FakeProjects : IProjectDirectory
    {
        public Task<ProjectExecutionInfo?> GetAsync(string tenantId, string projectId, CancellationToken cancellationToken) =>
            Task.FromResult<ProjectExecutionInfo?>(new ProjectExecutionInfo("prj_1", "demo", "run_1", "wt_1", "git", true));

        public Task<IReadOnlyList<ProjectExecutionInfo>> ListByRunnerAsync(string tenantId, string runnerId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProjectExecutionInfo>>([]);
    }

    private sealed class FakeRunners(string kind) : IRunnerDirectory
    {
        public Task<IReadOnlyList<RunnerSummary>> ListAsync(string tenantId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RunnerSummary>>([new RunnerSummary("run_1", tenantId, "station", kind, true, [RealTaskExecutor.Tool, "exec.run"])]);
    }

    private sealed class FakeCredentials(CredentialResolution? account) : IModelCredentialResolver
    {
        public List<AccountLimits> Observed { get; } = [];

        public Task<CredentialResolution> ResolveAsync(Subject caller, string provider, string? accountId, string? projectId,
            IReadOnlyCollection<string> excluded, CancellationToken cancellationToken, string? taskId = null) =>
            Task.FromResult(account ?? new CredentialResolution(CredentialSource.Own, "acc_1", new Dictionary<string, string> { ["ANTHROPIC_API_KEY"] = "sk-engine" }));

        public Task ObserveLimitsAsync(string accountId, string tenantId, AccountLimits limits, CancellationToken cancellationToken, string? poolUsageId = null)
        {
            Observed.Add(limits);
            return System.Threading.Tasks.Task.CompletedTask;
        }

        public Task ReportAsync(string accountId, string tenantId, AccountOutcome outcome, DateTimeOffset? resetsAt, double minutes,
            CancellationToken cancellationToken, string? poolUsageId = null) => System.Threading.Tasks.Task.CompletedTask;
    }

    private sealed class FakePolicies(bool allowAll) : IAgentPermissionPolicies
    {
        public Task<AgentPermissionPolicy> GetEffectiveAsync(string tenantId, string? projectId, CancellationToken cancellationToken) =>
            Task.FromResult(new AgentPermissionPolicy(null, allowAll
                ? new Dictionary<string, string> { ["read_files"] = "allow", ["edit_files"] = "allow", ["run_commands"] = "allow" }
                : new Dictionary<string, string>(), []));

        public Task AddRuleAsync(string tenantId, string? projectId, string pattern, string action, string source, CancellationToken cancellationToken) =>
            System.Threading.Tasks.Task.CompletedTask;
    }

    /// <summary>Behaves like the fake plugin server: denies paths with "forbidden", reverts "revert-me", records every hook.</summary>
    private sealed class PluginStub : IPluginHooks, IPluginAgentExtensions
    {
        public List<HookRequest> Requests { get; } = [];

        public Task<HookOutcome> DispatchAsync(HookRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var path = request.Data.TryGetProperty("path", out var p) ? p.GetString() ?? string.Empty : string.Empty;
            return Task.FromResult(request.Event switch
            {
                HookEvents.FileBeforeWrite when path.Contains("forbidden", StringComparison.Ordinal) =>
                    new HookOutcome(HookDecision.Deny, "Writing here is not allowed.", "com.example.checker", []),
                HookEvents.FileAfterWrite when path.Contains("revert-me", StringComparison.Ordinal) =>
                    new HookOutcome(HookDecision.Revert, "Lint failed.", "com.example.checker", []),
                _ => HookOutcome.Allowed,
            });
        }

        public Task<PluginAgentExtensions> GetAsync(string tenantId, string projectId, CancellationToken cancellationToken) =>
            Task.FromResult(PluginAgentExtensions.None);
    }

    private sealed class ExtensionsOf(Rig rig) : IPluginAgentExtensions
    {
        public Task<PluginAgentExtensions> GetAsync(string tenantId, string projectId, CancellationToken cancellationToken) => Task.FromResult(rig.Extensions);
    }

    private sealed class FakeReverter : ITaskFilesReverter
    {
        public int Calls { get; private set; }
        public List<string> RevertedPaths { get; } = [];

        public Task RevertPathsAsync(TaskSaga task, IReadOnlyList<string> paths, CancellationToken ct)
        {
            RevertedPaths.AddRange(paths);
            return System.Threading.Tasks.Task.CompletedTask;
        }

        public Task RevertAsync(TaskSaga task, CancellationToken ct)
        {
            Calls++;
            return System.Threading.Tasks.Task.CompletedTask;
        }
    }

    private sealed class FakeBranches : ITaskBranches
    {
        public int Begun { get; private set; }

        public Task<TaskBranchInfo> BeginAsync(string tenantId, string projectId, string taskId, CancellationToken cancellationToken)
        {
            Begun++;
            return Task.FromResult(new TaskBranchInfo("task/" + taskId, "main"));
        }

        public Task<TaskSubmitResult> SubmitAsync(TaskSubmission submission, CancellationToken cancellationToken) => Task.FromResult(new TaskSubmitResult(false, null, null, null));
        public Task ReleaseAsync(string tenantId, string projectId, string taskId, CancellationToken cancellationToken) => System.Threading.Tasks.Task.CompletedTask;
        public Task DiscardAsync(string tenantId, string projectId, string taskId, CancellationToken cancellationToken) => System.Threading.Tasks.Task.CompletedTask;
    }

    private sealed class FakeEnvironment(IReadOnlyList<string> names, IReadOnlyDictionary<string, string> agentValues) : IProjectEnvironment
    {
        public Task<IReadOnlyList<string>> NamesAsync(string tenantId, string projectId, CancellationToken cancellationToken) => Task.FromResult(names);
        public Task<IReadOnlyDictionary<string, string>> AgentValuesAsync(string tenantId, string projectId, CancellationToken cancellationToken) => Task.FromResult(agentValues);
        public Task<IReadOnlyList<string>> NamesAsync(string tenantId, string projectId, string environment, CancellationToken cancellationToken) => Task.FromResult(names);

        public Task<IReadOnlyDictionary<string, string>> ValuesAsync(string tenantId, string projectId, string environment, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["API_TOKEN"] = SecretValue, ["DB_PASSWORD"] = HiddenValue });
    }

    private sealed class FakeIds : IPrefixedIdGenerator
    {
        private int next;
        public string Create(string prefix) => $"{prefix}_{++next}";
    }
}
