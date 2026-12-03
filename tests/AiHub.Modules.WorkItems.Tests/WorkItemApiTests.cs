using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using AiHub.Modules.WorkItems.Scheduling;
using Wolverine;
using AiHub.Modules.Tenancy.Tests;

namespace AiHub.Modules.WorkItems.Tests;

[Collection(SharedApiHost.Name)]
public sealed class WorkItemApiTests(AiHubApiFactory factory)
{
    private const string Api = "/api/v1";
    private const string Items = Api + "/work-items";

    private static string Id(JsonElement body) => body.GetProperty("id").GetString()!;

    private static async Task<JsonElement> CreateAsync(Workspace ws, object body)
    {
        var (status, created) = await ws.Owner.CallAsync(HttpMethod.Post, Items, body, ws.TenantId);
        Assert.True(status == HttpStatusCode.Created, status + " " + created);
        return created;
    }

    private static async Task<string> CreateAgentAsync(Workspace ws)
    {
        var (status, agent) = await ws.Owner.CallAsync(HttpMethod.Post, Api + "/agents", new
        {
            name = "Scheduled agent",
            instructions = "Use the deterministic executor.",
            engine = new { kind = "cli", provider = "codex", model = "test-model" },
            approval_policy = new { write = "auto" },
        }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Created, status);
        return Id(agent);
    }

    private static async Task<JsonElement> WaitForAsync(Workspace ws, string id, Func<JsonElement, bool> done)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var (_, item) = await ws.Owner.GetAsync($"{Items}/{id}", ws.TenantId);
            if (done(item))
            {
                return item;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }

        throw new TimeoutException("The work item did not reach the expected state.");
    }

    [Fact]
    public async Task Create_derives_status_and_category_and_numbers_items()
    {
        var ws = await Workspace.CreateAsync(factory);
        var first = await CreateAsync(ws, new { title = "Write docs", labels = new[] { "docs" }, priority = "high", due_on = "2026-12-01" });
        var second = await CreateAsync(ws, new { title = "Ship it", status = "review" });

        Assert.Equal("backlog", first.GetProperty("status").GetString());
        Assert.Equal("backlog", first.GetProperty("status_category").GetString());
        Assert.Equal("review", second.GetProperty("status").GetString());
        Assert.Equal("started", second.GetProperty("status_category").GetString());
        Assert.Equal("AH-1", first.GetProperty("key").GetString());
        Assert.Equal("AH-2", second.GetProperty("key").GetString());
        Assert.Equal("2026-12-01", first.GetProperty("due_on").GetString());
        Assert.StartsWith("wi_", Id(first), StringComparison.Ordinal);

        var (invalidStatus, invalid) = await ws.Owner.CallAsync(HttpMethod.Post, Items, new { title = "", priority = "huge" }, ws.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidStatus);
        Assert.True(invalid.GetProperty("errors").TryGetProperty("title", out _));
    }

    [Fact]
    public async Task Default_statuses_are_seeded_and_custom_statuses_bind_to_a_category()
    {
        var ws = await Workspace.CreateAsync(factory);
        var (_, defaults) = await ws.Owner.GetAsync(Api + "/work-item-statuses", ws.TenantId);
        Assert.Equal(6, defaults.GetArrayLength());
        Assert.All(defaults.EnumerateArray(), x => Assert.True(x.GetProperty("system").GetBoolean()));

        var (status, custom) = await ws.Owner.CallAsync(HttpMethod.Post, Api + "/work-item-statuses", new { name = "Blocked", category = "started", color = "#f00" }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Created, status);
        var item = await CreateAsync(ws, new { title = "Stuck", status_id = Id(custom) });
        Assert.Equal("started", item.GetProperty("status_category").GetString());
        Assert.Equal("in_progress", item.GetProperty("status").GetString());

        var (badStatus, _) = await ws.Owner.CallAsync(HttpMethod.Post, Api + "/work-item-statuses", new { name = "X", category = "weird" }, ws.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badStatus);
        var (categoryChange, _) = await ws.Owner.CallAsync(HttpMethod.Patch, $"{Api}/work-item-statuses/{Id(custom)}", new { category = "done" }, ws.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, categoryChange);

        var (deleted, _) = await ws.Owner.CallAsync(HttpMethod.Delete, $"{Api}/work-item-statuses/{Id(custom)}", null, ws.TenantId);
        Assert.Equal(HttpStatusCode.NoContent, deleted);
        var (_, moved) = await ws.Owner.GetAsync($"{Items}/{Id(item)}", ws.TenantId);
        Assert.Equal("started", moved.GetProperty("status_category").GetString());
        Assert.NotEqual(Id(custom), moved.GetProperty("status_id").GetString());

        var other = await ws.AddMemberAsync("member");
        var (_, others) = await other.GetAsync(Api + "/work-item-statuses", ws.TenantId);
        Assert.Equal(6, others.GetArrayLength());
    }

    [Fact]
    public async Task Board_order_follows_position_and_filters_narrow_the_list()
    {
        var ws = await Workspace.CreateAsync(factory);
        var (_, space) = await ws.Owner.CallAsync(HttpMethod.Post, Api + "/spaces", new { name = "Personal", color = "#0af" }, ws.TenantId);
        var a = await CreateAsync(ws, new { title = "A", status = "todo", space_id = Id(space), project_id = "prj_x" });
        var b = await CreateAsync(ws, new { title = "B", status = "todo" });
        var c = await CreateAsync(ws, new { title = "C", status = "todo", assignee = new { type = "user", id = ws.Owner.Subject } });

        async Task<string[]> TitlesAsync(string query)
        {
            var (_, page) = await ws.Owner.GetAsync(Items + query, ws.TenantId);
            return page.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("title").GetString()!).ToArray();
        }

        Assert.Equal(["A", "B", "C"], await TitlesAsync("?status_category=unstarted"));

        var (moved, _) = await ws.Owner.CallAsync(HttpMethod.Patch, $"{Items}/{Id(c)}", new { position = new { after_id = (string?)null } }, ws.TenantId);
        Assert.Equal(HttpStatusCode.OK, moved);
        Assert.Equal(["C", "A", "B"], await TitlesAsync("?status=todo"));
        await ws.Owner.CallAsync(HttpMethod.Patch, $"{Items}/{Id(a)}", new { position = new { after_id = Id(b) } }, ws.TenantId);
        Assert.Equal(["C", "B", "A"], await TitlesAsync("?status=todo"));

        Assert.Equal(["C"], await TitlesAsync("?assignee=me"));
        Assert.Equal(["A"], await TitlesAsync($"?space_id={Id(space)}"));
        Assert.Equal(["A"], await TitlesAsync("?project_id=prj_x"));
        Assert.Empty(await TitlesAsync("?status_category=done"));

        var (_, first) = await ws.Owner.GetAsync(Items + "?limit=2", ws.TenantId);
        var cursor = first.GetProperty("next_cursor").GetString();
        Assert.False(string.IsNullOrEmpty(cursor));
        var (_, rest) = await ws.Owner.GetAsync($"{Items}?limit=2&cursor={cursor}", ws.TenantId);
        Assert.Equal(["A"], rest.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("title").GetString()!).ToArray());
    }

    [Fact]
    public async Task Subtasks_comments_and_delete_cascade()
    {
        var ws = await Workspace.CreateAsync(factory);
        var parent = await CreateAsync(ws, new { title = "Parent" });
        var child = await CreateAsync(ws, new { title = "Child", parent_id = Id(parent) });
        await ws.Owner.CallAsync(HttpMethod.Patch, $"{Items}/{Id(child)}", new { status = "done" }, ws.TenantId);
        var (_, comment) = (await ws.Owner.CallAsync(HttpMethod.Post, $"{Items}/{Id(parent)}/comments", new { body = "Looks good" }, ws.TenantId));
        Assert.Equal("Looks good", comment.GetProperty("body").GetString());

        var (_, loaded) = await ws.Owner.GetAsync($"{Items}/{Id(parent)}", ws.TenantId);
        Assert.Equal(1, loaded.GetProperty("subtask_count").GetInt32());
        Assert.Equal(1, loaded.GetProperty("subtask_done").GetInt32());
        Assert.Equal(1, loaded.GetProperty("comment_count").GetInt32());
        var (_, comments) = await ws.Owner.GetAsync($"{Items}/{Id(parent)}/comments", ws.TenantId);
        Assert.Single(comments.GetProperty("items").EnumerateArray());
        var (_, activity) = await ws.Owner.GetAsync($"{Items}/{Id(parent)}/activity", ws.TenantId);
        Assert.Contains(activity.GetProperty("items").EnumerateArray(), x => x.GetProperty("kind").GetString() == "commented");

        var (deleted, _) = await ws.Owner.CallAsync(HttpMethod.Delete, $"{Items}/{Id(parent)}", null, ws.TenantId);
        Assert.Equal(HttpStatusCode.NoContent, deleted);
        Assert.Equal(HttpStatusCode.NotFound, (await ws.Owner.GetAsync($"{Items}/{Id(child)}", ws.TenantId)).Status);
    }

    [Fact]
    public async Task Sprints_start_one_at_a_time_and_closing_carries_unfinished_items_over()
    {
        var ws = await Workspace.CreateAsync(factory);
        var (status, one) = await ws.Owner.CallAsync(HttpMethod.Post, Api + "/sprints", new { name = "S1", starts_on = "2026-11-01", ends_on = "2026-11-14", project_id = "prj_a" }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Created, status);
        var (_, two) = await ws.Owner.CallAsync(HttpMethod.Post, Api + "/sprints", new { name = "S2", starts_on = "2026-11-15", ends_on = "2026-11-28", project_id = "prj_a" }, ws.TenantId);
        var open = await CreateAsync(ws, new { title = "Open", sprint_id = Id(one) });
        var finished = await CreateAsync(ws, new { title = "Finished", sprint_id = Id(one), status = "done" });

        Assert.Equal(HttpStatusCode.OK, (await ws.Owner.CallAsync(HttpMethod.Patch, $"{Api}/sprints/{Id(one)}", new { state = "active" }, ws.TenantId)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await ws.Owner.CallAsync(HttpMethod.Patch, $"{Api}/sprints/{Id(two)}", new { state = "active" }, ws.TenantId)).Status);
        var (_, closed) = await ws.Owner.CallAsync(HttpMethod.Patch, $"{Api}/sprints/{Id(one)}", new { state = "closed", carry_over_to = Id(two) }, ws.TenantId);
        Assert.Equal("closed", closed.GetProperty("state").GetString());

        var (_, movedOpen) = await ws.Owner.GetAsync($"{Items}/{Id(open)}", ws.TenantId);
        var (_, keptFinished) = await ws.Owner.GetAsync($"{Items}/{Id(finished)}", ws.TenantId);
        Assert.Equal(Id(two), movedOpen.GetProperty("sprint_id").GetString());
        Assert.Equal(Id(one), keptFinished.GetProperty("sprint_id").GetString());
        var (_, detail) = await ws.Owner.GetAsync($"{Api}/sprints/{Id(two)}", ws.TenantId);
        Assert.Equal(1, detail.GetProperty("counts").GetProperty("backlog").GetInt32());
        Assert.NotEmpty(detail.GetProperty("burndown").EnumerateArray());
    }

    [Fact]
    public async Task Permissions_gate_reading_writing_and_personal_resources()
    {
        var ws = await Workspace.CreateAsync(factory);
        var viewer = await ws.AddMemberAsync("viewer");
        var (readStatus, _) = await viewer.GetAsync(Items, ws.TenantId);
        var (writeStatus, _) = await viewer.CallAsync(HttpMethod.Post, Items, new { title = "Nope" }, ws.TenantId);
        var (sprintStatus, _) = await viewer.CallAsync(HttpMethod.Post, Api + "/sprints", new { name = "S", starts_on = "2026-11-01", ends_on = "2026-11-02" }, ws.TenantId);
        var (spaceStatus, _) = await viewer.CallAsync(HttpMethod.Post, Api + "/spaces", new { name = "Mine" }, ws.TenantId);
        Assert.Equal(HttpStatusCode.OK, readStatus);
        Assert.Equal(HttpStatusCode.Forbidden, writeStatus);
        Assert.Equal(HttpStatusCode.Forbidden, sprintStatus);
        Assert.Equal(HttpStatusCode.Created, spaceStatus);

        var outsider = new TestUser(factory);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(Items, ws.TenantId)).Status);

        var (_, ownSpaces) = await ws.Owner.GetAsync(Api + "/spaces", ws.TenantId);
        Assert.Empty(ownSpaces.GetProperty("items").EnumerateArray());
        var (_, viewerSpaces) = await viewer.GetAsync(Api + "/spaces", ws.TenantId);
        Assert.Single(viewerSpaces.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Inbox_suggestions_are_private_and_accepting_creates_a_work_item()
    {
        var ws = await Workspace.CreateAsync(factory);
        var (_, empty) = await ws.Owner.GetAsync(Api + "/inbox/suggestions", ws.TenantId);
        Assert.Empty(empty.GetProperty("items").EnumerateArray());

        string first, second;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var inbox = scope.ServiceProvider.GetRequiredService<Contracts.IInboxSuggestions>();
            first = await inbox.AddAsync(new Contracts.InboxSuggestionDraft(ws.TenantId, ws.Owner.Subject, Contracts.InboxSources.UiTest,
                "Login test failed", "Button is hidden", "prj_x", null, ["blob_1"]), CancellationToken.None);
            second = await inbox.AddAsync(new Contracts.InboxSuggestionDraft(ws.TenantId, ws.Owner.Subject, Contracts.InboxSources.PreviewError,
                "Preview crashed", null), CancellationToken.None);
        }

        var (_, list) = await ws.Owner.GetAsync(Api + "/inbox/suggestions?source=ui_test", ws.TenantId);
        var suggestion = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal(first, Id(suggestion));
        Assert.Equal("blob_1", suggestion.GetProperty("evidence")[0].GetString());

        var other = await ws.AddMemberAsync("member");
        Assert.Equal(HttpStatusCode.NotFound, (await other.CallAsync(HttpMethod.Post, $"{Api}/inbox/suggestions/{first}/dismiss", null, ws.TenantId)).Status);

        var (acceptStatus, item) = await ws.Owner.CallAsync(HttpMethod.Post, $"{Api}/inbox/suggestions/{first}/accept",
            new { overrides = new { priority = "urgent" } }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Created, acceptStatus);
        Assert.Equal("Login test failed", item.GetProperty("title").GetString());
        Assert.Equal("urgent", item.GetProperty("priority").GetString());
        Assert.Equal("prj_x", item.GetProperty("project_id").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await ws.Owner.CallAsync(HttpMethod.Post, $"{Api}/inbox/suggestions/{first}/accept", new { }, ws.TenantId)).Status);

        Assert.Equal(HttpStatusCode.NoContent, (await ws.Owner.CallAsync(HttpMethod.Post, $"{Api}/inbox/suggestions/{second}/dismiss", null, ws.TenantId)).Status);
        var (_, accepted) = await ws.Owner.GetAsync(Api + "/inbox/suggestions?state=accepted", ws.TenantId);
        Assert.Equal(Id(item), Assert.Single(accepted.GetProperty("items").EnumerateArray()).GetProperty("work_item_id").GetString());
    }

    [Fact]
    public async Task Reported_problems_are_deduplicated_by_fingerprint_and_rate_limited()
    {
        var ws = await Workspace.CreateAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var inbox = scope.ServiceProvider.GetRequiredService<Contracts.IInboxSuggestions>();
        Contracts.InboxSuggestionReport Report(string title, string fingerprint) => new(
            new Contracts.InboxSuggestionDraft(ws.TenantId, ws.Owner.Subject, Contracts.InboxSources.PreviewError, title, null, "prj_x"), fingerprint);

        var first = await inbox.ReportAsync(Report("Crash", "fp-1"), CancellationToken.None);
        var again = await inbox.ReportAsync(Report("Crash", "fp-1"), CancellationToken.None);
        Assert.Equal(Contracts.InboxReportOutcome.Created, first.Outcome);
        Assert.Equal(Contracts.InboxReportOutcome.Duplicate, again.Outcome);
        Assert.Equal(first.SuggestionId, again.SuggestionId);

        var (_, list) = await ws.Owner.GetAsync(Api + "/inbox/suggestions?source=preview_error", ws.TenantId);
        Assert.Single(list.GetProperty("items").EnumerateArray());

        await ws.Owner.CallAsync(HttpMethod.Post, $"{Api}/inbox/suggestions/{first.SuggestionId}/dismiss", null, ws.TenantId);
        Assert.Equal(Contracts.InboxReportOutcome.Duplicate, (await inbox.ReportAsync(Report("Crash", "fp-1"), CancellationToken.None)).Outcome);

        var outcomes = new List<Contracts.InboxReportOutcome>();
        for (var i = 0; i < 12; i++)
        {
            outcomes.Add((await inbox.ReportAsync(Report("Other " + i, "fp-other-" + i), CancellationToken.None)).Outcome);
        }

        Assert.Equal(9, outcomes.Count(x => x == Contracts.InboxReportOutcome.Created));
        Assert.Equal(3, outcomes.Count(x => x == Contracts.InboxReportOutcome.RateLimited));
    }

    [Fact]
    public async Task Scheduled_auto_start_creates_an_agent_task_for_an_agent_assignee_only()
    {
        var ws = await Workspace.CreateAsync(factory);
        var agentId = await CreateAgentAsync(ws);
        var startsAt = DateTimeOffset.UtcNow.AddSeconds(5);
        object Schedule() => new { starts_at = startsAt, duration_minutes = 30, auto_start = true };

        var byUser = await CreateAsync(ws, new { title = "Human work", status = "todo", assignee = new { type = "user", id = ws.Owner.Subject }, schedule = Schedule() });
        var byAgent = await CreateAsync(ws, new { title = "Agent work", status = "todo", assignee = new { type = "agent", id = agentId }, schedule = Schedule() });
        Assert.Null(byAgent.GetProperty("task_id").GetString());
        Assert.NotNull(byAgent.GetProperty("schedule").GetProperty("next_run_at").GetString());

        var started = await WaitForAsync(ws, Id(byAgent), x => x.GetProperty("task_id").GetString() is not null);
        Assert.Equal("in_progress", started.GetProperty("status").GetString());
        Assert.Null(started.GetProperty("schedule").GetProperty("next_run_at").GetString());
        var taskId = started.GetProperty("task_id").GetString()!;
        var (taskStatus, task) = await ws.Owner.GetAsync($"{Api}/tasks/{taskId}", ws.TenantId);
        Assert.Equal(HttpStatusCode.OK, taskStatus);
        Assert.Equal(agentId, task.GetProperty("agent_id").GetString());

        var (_, untouched) = await ws.Owner.GetAsync($"{Items}/{Id(byUser)}", ws.TenantId);
        Assert.Null(untouched.GetProperty("task_id").GetString());
        Assert.Equal("todo", untouched.GetProperty("status").GetString());

        var (_, activity) = await ws.Owner.GetAsync($"{Items}/{Id(byAgent)}/activity", ws.TenantId);
        Assert.Contains(activity.GetProperty("items").EnumerateArray(), x => x.GetProperty("kind").GetString() == "auto_started");
    }

    [Fact]
    public async Task Recurring_schedule_moves_on_to_its_next_occurrence_and_edits_cancel_stale_timers()
    {
        var ws = await Workspace.CreateAsync(factory);
        var agentId = await CreateAgentAsync(ws);
        var startsAt = DateTimeOffset.UtcNow.AddSeconds(2);
        var item = await CreateAsync(ws, new
        {
            title = "Nightly",
            assignee = new { type = "agent", id = agentId },
            schedule = new { starts_at = startsAt, recurrence = "FREQ=DAILY", auto_start = true },
        });
        var started = await WaitForAsync(ws, Id(item), x => x.GetProperty("task_id").GetString() is not null);
        var next = started.GetProperty("schedule").GetProperty("next_run_at").GetDateTimeOffset();
        Assert.True(Math.Abs((startsAt.AddDays(1) - next).TotalSeconds) < 2);

        var staleAt = DateTimeOffset.UtcNow.AddHours(1);
        var stale = await CreateAsync(ws, new
        {
            title = "Edited away",
            assignee = new { type = "agent", id = agentId },
            schedule = new { starts_at = staleAt, auto_start = true },
        });
        var (_, edited) = await ws.Owner.CallAsync(HttpMethod.Patch, $"{Items}/{Id(stale)}", new { schedule = (object?)null }, ws.TenantId);
        Assert.Equal(JsonValueKind.Null, edited.GetProperty("schedule").ValueKind);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
            await bus.InvokeAsync(new StartScheduledWorkItem(ws.TenantId, Id(stale), 1, staleAt));
        }
        var (_, after) = await ws.Owner.GetAsync($"{Items}/{Id(stale)}", ws.TenantId);
        Assert.Null(after.GetProperty("task_id").GetString());
    }

    [Fact]
    public async Task Assigning_an_agent_creates_a_task_and_moves_the_item_to_in_progress()
    {
        var ws = await Workspace.CreateAsync(factory);
        var agentId = await CreateAgentAsync(ws);
        var item = await CreateAsync(ws, new { title = "Do the thing", description = "In detail", status = "todo" });

        var (status, result) = await ws.Owner.CallAsync(HttpMethod.Post, $"{Items}/{Id(item)}/assign-agent", new { agent_id = agentId }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Accepted, status);
        var workItem = result.GetProperty("work_item");
        Assert.Equal("in_progress", workItem.GetProperty("status").GetString());
        Assert.Equal("agent", workItem.GetProperty("assignee").GetProperty("type").GetString());
        Assert.Equal(result.GetProperty("task").GetProperty("id").GetString(), workItem.GetProperty("task_id").GetString());

        var viewer = await ws.AddMemberAsync("viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.CallAsync(HttpMethod.Post, $"{Items}/{Id(item)}/assign-agent", new { agent_id = agentId }, ws.TenantId)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await ws.Owner.CallAsync(HttpMethod.Post, $"{Items}/wi_missing/assign-agent", new { agent_id = agentId }, ws.TenantId)).Status);
    }
}
