using System.Net.WebSockets;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Text;
using System.Globalization;
using System.Net;
using System.Text.Json;
using AiHub.BuildingBlocks.Http;

namespace AiHub.Modules.Tenancy.Tests;

[Collection(SharedApiHost.Name)]
public sealed class TaskApprovalFlowTests(AiHubApiFactory factory)
{
    private const string Tasks = "/api/v1/tasks";
    private const string Approvals = "/api/v1/approvals";

    [Fact]
    public async Task Create_is_idempotent_and_events_are_ordered_in_pages_and_SSE()
    {
        var ws = await Workspace.CreateAsync(factory);
        var agentId = await CreateAgentAsync(ws);
        var request = new { agent_id = agentId, input = "Write a test report." };
        var first = await ws.Owner.CallAsync(HttpMethod.Post, Tasks, request, ws.TenantId, "same-task");
        Assert.Equal(HttpStatusCode.Accepted, first.Status);
        Assert.False(first.Body.TryGetProperty("prompt", out _));
        var id = first.Body.GetProperty("id").GetString();
        var replay = await ws.Owner.CallAsync(HttpMethod.Post, Tasks, request, ws.TenantId, "same-task");
        Assert.Equal(id, replay.Body.GetProperty("id").GetString());
        var task = await WaitForStatusAsync(ws, id!, "succeeded");
        Assert.Equal(1, task.GetProperty("agent_version").GetInt32());
        Assert.Equal("codex", task.GetProperty("engine").GetProperty("provider").GetString());

        Assert.Equal(request.input, task.GetProperty("prompt").GetString());
        Assert.Equal("agent", task.GetProperty("mode").GetString());
        var timeline = Tasks + "/" + id + "/events";
        var (_, firstPage) = await ws.Owner.GetAsync(timeline + "?limit=2", ws.TenantId);
        var cursor = firstPage.GetProperty("next_cursor").GetString();
        Assert.NotNull(cursor);
        var (_, nextPage) = await ws.Owner.GetAsync(timeline + "?cursor=" + cursor, ws.TenantId);
        var events = firstPage.GetProperty("items").EnumerateArray().Concat(nextPage.GetProperty("items").EnumerateArray()).ToList();
        Assert.True(events.Count >= 5);
        var initial = events[0];
        Assert.Equal("message", initial.GetProperty("kind").GetString());
        Assert.Equal("user", initial.GetProperty("actor").GetString());
        Assert.Equal(request.input, initial.GetProperty("data").GetProperty("content").GetString());
        Assert.Equal("same-task", initial.GetProperty("data").GetProperty("request_id").GetString());
        Assert.Equal(Enumerable.Range(1, events.Count).Select(i => (long)i), events.Select(row => row.GetProperty("seq").GetInt64()));

        using var client = factory.CreateAuthenticatedClient(ws.Owner.Subject);
        using var streamRequest = new HttpRequestMessage(HttpMethod.Get, timeline);
        streamRequest.Headers.Add(HeaderNames.Tenant, ws.TenantId);
        var secondEventId = events[1].GetProperty("id").GetString()!;
        var thirdEventId = events[2].GetProperty("id").GetString()!;
        streamRequest.Headers.Add("Last-Event-ID", secondEventId);
        streamRequest.Headers.Accept.ParseAdd("text/event-stream");
        using var stream = await client.SendAsync(streamRequest);
        Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
        Assert.Equal("text/event-stream", stream.Content.Headers.ContentType!.MediaType);
        Assert.Equal("no", Assert.Single(stream.Headers.GetValues("X-Accel-Buffering")));
        var sse = await stream.Content.ReadAsStringAsync();
        Assert.Contains($"id: {thirdEventId}", sse, StringComparison.Ordinal);
        Assert.DoesNotContain($"id: {secondEventId}", sse, StringComparison.Ordinal);
        Assert.Contains("event: status", sse, StringComparison.Ordinal);
        Assert.Contains("\"status\":\"succeeded\"", sse, StringComparison.Ordinal);
        Assert.Contains("\"seq\":", sse, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Terminal_stream_replays_final_status_when_the_cursor_already_acknowledged_it()
    {
        var ws = await Workspace.CreateAsync(factory);
        var id = await CreateModeTaskAsync(ws, "ask");
        await WaitForStatusAsync(ws, id, "succeeded");
        var timeline = $"{Tasks}/{id}/events";
        var (_, page) = await ws.Owner.GetAsync(timeline, ws.TenantId);
        var terminalId = page.GetProperty("items").EnumerateArray().Last().GetProperty("id").GetString();
        using var client = factory.CreateAuthenticatedClient(ws.Owner.Subject);
        using var request = new HttpRequestMessage(HttpMethod.Get, timeline);
        request.Headers.Add(HeaderNames.Tenant, ws.TenantId);
        request.Headers.Add("Last-Event-ID", terminalId);
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("event: status", body, StringComparison.Ordinal);
        Assert.Contains("\"status\":\"succeeded\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Waiting_stream_sends_heartbeat_and_denies_access_before_streaming()
    {
        var ws = await Workspace.CreateAsync(factory);
        var id = await CreateModeTaskAsync(ws, "plan");
        await WaitForStatusAsync(ws, id, "waiting_plan_approval");
        var timeline = $"{Tasks}/{id}/events";
        var (_, page) = await ws.Owner.GetAsync(timeline, ws.TenantId);
        var cursor = page.GetProperty("items").EnumerateArray().Last().GetProperty("id").GetString();

        var restrictedRole = await ws.CreateRoleAsync("restricted", "projects.read");
        var restricted = await ws.AddMemberAsync(restrictedRole);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var denied = factory.CreateAuthenticatedClient(restricted.Subject);
        denied.DefaultRequestHeaders.Add(HeaderNames.Tenant, ws.TenantId);
        denied.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
        using var forbidden = await denied.GetAsync(timeline, timeout.Token);
        Assert.Equal(HttpStatusCode.NotFound, forbidden.StatusCode);

        using var client = factory.CreateAuthenticatedClient(ws.Owner.Subject);
        client.DefaultRequestHeaders.Add(HeaderNames.Tenant, ws.TenantId);
        client.DefaultRequestHeaders.Add("Last-Event-ID", cursor);
        client.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
        using var response = await client.GetAsync(timeline, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        Assert.Equal(": keep-alive", await reader.ReadLineAsync(timeout.Token));
        Assert.Equal("", await reader.ReadLineAsync(timeout.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var stillOpen = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            await reader.ReadLineAsync(stillOpen.Token);
        });
    }

    [Fact]
    public async Task Fake_run_streams_coding_steps_and_persists_files_diffs_and_tests()
    {
        var ws = await Workspace.CreateAsync(factory);
        var id = await CreateTaskAsync(ws, "ask");
        var path = Tasks + "/" + id;
        await WaitForStatusAsync(ws, id, "waiting_approval");
        var approval = await WaitForApprovalAsync(ws, id);

        var beforeApproval = (await ws.Owner.GetAsync(path + "/events", ws.TenantId)).Body.GetProperty("items");
        var readCall = Assert.Single(beforeApproval.EnumerateArray(), row => row.GetProperty("kind").GetString() == "tool_call");
        Assert.Equal("fs.read", readCall.GetProperty("data").GetProperty("tool").GetString());
        Assert.Empty((await ws.Owner.GetAsync(path + "/files", ws.TenantId)).Body.GetProperty("files").EnumerateArray());
        Assert.Empty((await ws.Owner.GetAsync(path + "/tests", ws.TenantId)).Body.GetProperty("items").EnumerateArray());

        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(ws.Owner, ws, approval, "approve")).Status);
        var task = await WaitForStatusAsync(ws, id, "succeeded");
        var events = (await ws.Owner.GetAsync(path + "/events", ws.TenantId)).Body.GetProperty("items").EnumerateArray().ToArray();
        var calls = events.Where(row => row.GetProperty("kind").GetString() == "tool_call").ToArray();
        var results = events.Where(row => row.GetProperty("kind").GetString() == "tool_result").ToArray();
        Assert.Equal(new[] { "fs.read", "fs.write", "exec.run" },
            calls.Select(row => row.GetProperty("data").GetProperty("tool").GetString()));
        Assert.Equal(calls.Length, results.Length);
        foreach (var (call, result) in calls.Zip(results))
        {
            Assert.Equal(call.GetProperty("data").GetProperty("call_id").GetString(),
                result.GetProperty("data").GetProperty("call_id").GetString());
            Assert.True(result.GetProperty("at").GetDateTimeOffset() - call.GetProperty("at").GetDateTimeOffset()
                >= TimeSpan.FromMilliseconds(450));
        }

        var approved = Assert.Single(events, row => row.GetProperty("kind").GetString() == "approval"
            && row.GetProperty("data").GetProperty("state").GetString() == "approved");
        Assert.True(approved.GetProperty("seq").GetInt64() < calls[1].GetProperty("seq").GetInt64());
        Assert.Equal("npm test", calls[2].GetProperty("data").GetProperty("input").GetProperty("command").GetString());
        Assert.False(results[2].GetProperty("data").GetProperty("ok").GetBoolean());
        var messages = events.Where(row => row.GetProperty("kind").GetString() == "message"
            && row.GetProperty("actor").GetString() == "agent").ToArray();
        Assert.True(messages.Length >= 2);
        Assert.Equal(task.GetProperty("summary").GetString(), messages[^1].GetProperty("data").GetProperty("content").GetString());

        var files = (await ws.Owner.GetAsync(path + "/files", ws.TenantId)).Body.GetProperty("files").EnumerateArray().ToArray();
        var fileEvents = events.Where(row => row.GetProperty("kind").GetString() == "file_change").ToArray();
        Assert.Equal(2, files.Length);
        Assert.Equal(files.Length, fileEvents.Length);
        using var client = factory.CreateAuthenticatedClient(ws.Owner.Subject);
        client.DefaultRequestHeaders.Add(HeaderNames.Tenant, ws.TenantId);
        foreach (var file in files)
        {
            var filePath = file.GetProperty("path").GetString()!;
            var change = Assert.Single(fileEvents, row => row.GetProperty("data").GetProperty("path").GetString() == filePath);
            Assert.Equal(file.GetProperty("additions").GetInt32(), change.GetProperty("data").GetProperty("additions").GetInt32());
            var diffPath = path + "/files/diff?path=" + Uri.EscapeDataString(filePath);
            var (status, diff) = await ws.Owner.GetAsync(diffPath, ws.TenantId);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(filePath, diff.GetProperty("path").GetString());
            var hunk = Assert.Single(diff.GetProperty("hunks").EnumerateArray());
            Assert.Equal(file.GetProperty("additions").GetInt32(),
                hunk.GetProperty("lines").EnumerateArray().Count(line => line.GetProperty("op").GetString() == "add"));

            using var request = new HttpRequestMessage(HttpMethod.Get, diffPath);
            request.Headers.Accept.ParseAdd("text/x-diff");
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/x-diff", response.Content.Headers.ContentType!.MediaType);
            Assert.Contains($"+++ b/{filePath}\n@@ ", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        var test = Assert.Single((await ws.Owner.GetAsync(path + "/tests", ws.TenantId)).Body.GetProperty("items").EnumerateArray());
        Assert.Equal(id, test.GetProperty("task_id").GetString());
        Assert.Equal("npm test", test.GetProperty("command").GetString());
        Assert.Equal("failed", test.GetProperty("status").GetString());
        Assert.Equal(11, test.GetProperty("totals").GetProperty("passed").GetInt32());
        Assert.Equal(1, test.GetProperty("totals").GetProperty("failed").GetInt32());
        Assert.Equal("failed", Assert.Single(test.GetProperty("cases").EnumerateArray()).GetProperty("status").GetString());
    }

    [Fact]
    public async Task SignalR_replays_events_after_the_requested_id()
    {
        var ws = await Workspace.CreateAsync(factory);
        var id = await CreateTaskAsync(ws);
        await WaitForStatusAsync(ws, id, "succeeded");
        var (_, page) = await ws.Owner.GetAsync(Tasks + "/" + id + "/events", ws.TenantId);
        var events = page.GetProperty("items").EnumerateArray().ToArray();
        Assert.True(events.Length > 1);
        var lastEventId = events[^2].GetProperty("id").GetString();
        var expectedId = events[^1].GetProperty("id").GetString();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var socketClient = factory.Server.CreateWebSocketClient();
        var token = TestJwt.Create(ws.Owner.Subject);
        using var socket = await socketClient.ConnectAsync(
            new Uri($"ws://localhost/hubs/tasks?tenant={ws.TenantId}&access_token={token}"), timeout.Token);
        await SendHubAsync(socket, new { protocol = "json", version = 1 }, timeout.Token);
        await SendHubAsync(socket, new
        {
            type = 1,
            invocationId = "subscribe",
            target = "SubscribeTask",
            arguments = new[] { id, lastEventId },
        }, timeout.Token);

        var replayed = new List<JsonElement>();
        var completed = false;
        while (!completed)
        {
            var messages = await ReadHubAsync(socket, timeout.Token);
            foreach (var message in messages)
            {
                if (!message.TryGetProperty("type", out var type))
                {
                    continue;
                }

                if (type.GetInt32() == 1 && message.GetProperty("target").GetString() == "TaskEvent")
                {
                    replayed.Add(message.GetProperty("arguments")[1]);
                }

                if (type.GetInt32() == 3)
                {
                    Assert.False(message.TryGetProperty("error", out _), message.GetRawText());
                    completed = true;
                }
            }
        }

        Assert.Equal(expectedId, Assert.Single(replayed).GetProperty("id").GetString());
        socket.Abort();
    }

    [Fact]
    public async Task Only_the_creator_can_list_read_or_subscribe_to_a_task()
    {
        var ws = await Workspace.CreateAsync(factory);
        var role = await ws.CreateRoleAsync("Developer", "tasks.create", "tasks.read", "tasks.input", "tasks.cancel",
            "tasks.resume", "tasks.operate_others", "agents.use");
        var creator = await ws.AddMemberAsync(role);
        var peer = await ws.AddMemberAsync(role);
        var admin = await ws.AddMemberAsync("admin");
        var agent = await CreateAgentAsync(ws);
        var created = await creator.CallAsync(HttpMethod.Post, Tasks, new { agent_id = agent, input = "Private prompt." }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Accepted, created.Status);
        var id = created.Body.GetProperty("id").GetString()!;
        var path = $"{Tasks}/{id}";
        await WaitForStatusAsync(ws, id, "succeeded", creator);

        var ownList = await creator.GetAsync(Tasks, ws.TenantId);
        Assert.Equal(HttpStatusCode.OK, ownList.Status);
        Assert.Equal(id, Assert.Single(ownList.Body.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        foreach (var other in new[] { peer, ws.Owner, admin })
        {
            var list = await other.GetAsync(Tasks, ws.TenantId);
            Assert.Equal(HttpStatusCode.OK, list.Status);
            Assert.Empty(list.Body.GetProperty("items").EnumerateArray());

            Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(path, ws.TenantId)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(path + "/events", ws.TenantId)).Status);
            foreach (var (route, body) in new (string, object?)[] { ("/input", new { content = "Denied" }), ("/cancel", null), ("/resume", new { }) })
                Assert.Equal(HttpStatusCode.NotFound, (await other.CallAsync(HttpMethod.Post, path + route, body, ws.TenantId)).Status);

            using var client = factory.CreateAuthenticatedClient(other.Subject);
            client.DefaultRequestHeaders.Add(HeaderNames.Tenant, ws.TenantId);
            client.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
            using var response = await client.GetAsync(path + "/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

            var token = TestJwt.Create(other.Subject);
            using var socket = await factory.Server.CreateWebSocketClient().ConnectAsync(
                new Uri($"ws://localhost/hubs/tasks?tenant={ws.TenantId}&access_token={token}"), timeout.Token);
            await SendHubAsync(socket, new { protocol = "json", version = 1 }, timeout.Token);
            await SendHubAsync(socket, new
            {
                type = 1,
                invocationId = "private",
                target = "SubscribeTask",
                arguments = new string?[] { id, null },
            }, timeout.Token);

            JsonElement completion = default;
            while (completion.ValueKind == JsonValueKind.Undefined)
            {
                foreach (var message in await ReadHubAsync(socket, timeout.Token))
                {
                    if (!message.TryGetProperty("type", out var type))
                        continue;

                    Assert.NotEqual(1, type.GetInt32());
                    if (type.GetInt32() == 3)
                        completion = message;
                }
            }

            Assert.Contains("not_found", completion.GetProperty("error").GetString(), StringComparison.Ordinal);
            socket.Abort();
        }
    }

    [Fact]
    public async Task A_legacy_cached_task_response_cannot_bypass_ownership()
    {
        var ws = await Workspace.CreateAsync(factory);
        var member = await ws.AddMemberAsync("member");
        var id = await CreateTaskAsync(ws);
        var url = $"{Tasks}/{id}/cancel";
        const string key = "legacy-cancel";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"POST {url}\n")));
        await using var command = factory.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand("""
            INSERT INTO platform.idempotency_keys
                (scope, key, request_hash, state, status_code, content_type, response_body, created_at)
            VALUES ($1, $2, $3, 1, 202, 'application/json', $4, now())
            """);
        command.Parameters.AddWithValue(member.Subject);
        command.Parameters.AddWithValue(key);
        command.Parameters.AddWithValue(hash);
        command.Parameters.AddWithValue(JsonSerializer.SerializeToUtf8Bytes(new { id }));
        await command.ExecuteNonQueryAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await member.CallAsync(HttpMethod.Post, url, tenantId: ws.TenantId, idempotencyKey: key)).Status);
    }

    [Fact]
    public async Task Project_subscription_pushes_only_the_callers_tasks()
    {
        var ws = await Workspace.CreateAsync(factory);
        var developer = await ws.AddMemberAsync("member");
        var agent = await CreateAgentAsync(ws);
        const string projectId = "prj_task_privacy";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = TestJwt.Create(ws.Owner.Subject);
        using var socket = await factory.Server.CreateWebSocketClient().ConnectAsync(
            new Uri($"ws://localhost/hubs/tasks?tenant={ws.TenantId}&access_token={token}"), timeout.Token);
        await SendHubAsync(socket, new { protocol = "json", version = 1 }, timeout.Token);
        await SendHubAsync(socket, new { type = 1, invocationId = "project", target = "SubscribeProject", arguments = new[] { projectId } }, timeout.Token);

        while (true)
        {
            var completion = (await ReadHubAsync(socket, timeout.Token)).FirstOrDefault(m =>
                m.TryGetProperty("type", out var type) && type.GetInt32() == 3);
            if (completion.ValueKind == JsonValueKind.Undefined)
                continue;

            Assert.False(completion.TryGetProperty("error", out _), completion.GetRawText());
            break;
        }

        var request = new { agent_id = agent, project_id = projectId, input = "Project task." };
        var other = await developer.CallAsync(HttpMethod.Post, Tasks, request, ws.TenantId);
        Assert.Equal(HttpStatusCode.Accepted, other.Status);
        await WaitForStatusAsync(ws, other.Body.GetProperty("id").GetString()!, "succeeded", developer);
        var own = await ws.Owner.CallAsync(HttpMethod.Post, Tasks, request, ws.TenantId);
        Assert.Equal(HttpStatusCode.Accepted, own.Status);
        var ownId = own.Body.GetProperty("id").GetString();

        while (true)
        {
            var updates = (await ReadHubAsync(socket, timeout.Token)).Where(m =>
                m.TryGetProperty("target", out var target) && target.GetString() == "TaskUpdated").ToArray();
            if (updates.Length == 0)
                continue;

            Assert.All(updates, update => Assert.Equal(ownId, update.GetProperty("arguments")[0].GetProperty("id").GetString()));
            socket.Abort();
            return;
        }
    }

    private static ValueTask SendHubAsync(WebSocket socket, object message, CancellationToken ct) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message) + "\u001e").AsMemory(),
            WebSocketMessageType.Text, true, ct);

    private static async Task<List<JsonElement>> ReadHubAsync(WebSocket socket, CancellationToken ct)
    {
        using var stream = new MemoryStream();
        var buffer = new byte[4096];
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            Assert.Equal(WebSocketMessageType.Text, result.MessageType);
            await stream.WriteAsync(buffer.AsMemory(0, result.Count), ct);
        }
        while (!result.EndOfMessage);

        return Encoding.UTF8.GetString(stream.ToArray()).Split('\u001e', StringSplitOptions.RemoveEmptyEntries)
            .Select(record => JsonSerializer.Deserialize<JsonElement>(record)).ToList();
    }

    [Fact]
    public async Task Cancel_writes_a_checkpoint_and_resume_finishes()
    {
        var ws = await Workspace.CreateAsync(factory);
        var id = await CreateTaskAsync(ws, "ask");
        await WaitForStatusAsync(ws, id, "waiting_approval");
        var originalApproval = await WaitForApprovalAsync(ws, id);
        var cancel = await ws.Owner.CallAsync(HttpMethod.Post, Tasks + "/" + id + "/cancel", tenantId: ws.TenantId);
        Assert.Equal(HttpStatusCode.Accepted, cancel.Status);
        Assert.Equal("cancelled", cancel.Body.GetProperty("status").GetString());
        var (_, timeline) = await ws.Owner.GetAsync(Tasks + "/" + id + "/events", ws.TenantId);
        var checkpoint = Assert.Single(timeline.GetProperty("items").EnumerateArray(), row => row.GetProperty("kind").GetString() == "checkpoint");
        var checkpointId = checkpoint.GetProperty("data").GetProperty("checkpoint_id").GetString();
        var resume = await ws.Owner.CallAsync(HttpMethod.Post, Tasks + "/" + id + "/resume",
            new { from_checkpoint = checkpointId, note = "Continue" }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Accepted, resume.Status);
        await WaitForStatusAsync(ws, id, "waiting_approval");
        var approval = await WaitForApprovalAsync(ws, id);
        Assert.NotEqual(originalApproval, approval);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(ws.Owner, ws, approval, "approve")).Status);
        await WaitForStatusAsync(ws, id, "succeeded");
    }

    [Theory]
    [InlineData("approve", "approved", "succeeded")]
    [InlineData("reject", "rejected", "failed")]
    public async Task Approval_decision_drives_the_saga(string decision, string approvalStatus, string taskStatus)
    {
        var ws = await Workspace.CreateAsync(factory);
        var viewer = await ws.AddMemberAsync("viewer");
        var id = await CreateTaskAsync(ws, "ask");
        await WaitForStatusAsync(ws, id, "waiting_approval");
        var approval = await WaitForApprovalAsync(ws, id);
        Assert.Equal(HttpStatusCode.NotFound, (await DecideAsync(viewer, ws, approval, decision)).Status);
        var result = await DecideAsync(ws.Owner, ws, approval, decision);
        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.Equal(approvalStatus, result.Body.GetProperty("status").GetString());
        Assert.Equal(ws.Owner.Subject, result.Body.GetProperty("decided_by").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await DecideAsync(ws.Owner, ws, approval, decision)).Status);
        await WaitForStatusAsync(ws, id, taskStatus);
        Assert.Empty((await ws.Owner.GetAsync(Approvals, ws.TenantId)).Body.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Developer_can_decide_only_their_own_task_approvals_without_a_tenant_permission()
    {
        var ws = await Workspace.CreateAsync(factory);
        var role = await ws.CreateRoleAsync("Developer", "tasks.create", "tasks.read", "tasks.input", "agents.use");
        var developer = await ws.AddMemberAsync(role);
        var agent = await CreateAgentAsync(ws, "ask");
        Assert.Equal(HttpStatusCode.Forbidden, (await developer.GetAsync(Approvals, ws.TenantId)).Status);
        var otherTask = await CreateTaskAsync(ws, "ask");
        await WaitForStatusAsync(ws, otherTask, "waiting_approval");
        var otherApproval = await WaitForApprovalAsync(ws, otherTask);

        var started = await developer.CallAsync(HttpMethod.Post, Tasks, new { agent_id = agent, input = "Check execution." }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Accepted, started.Status);
        var id = started.Body.GetProperty("id").GetString()!;
        await WaitForStatusAsync(ws, id, "waiting_approval", developer);
        var approval = await WaitForApprovalAsync(ws, id, developer);

        var access = await developer.GetAsync($"/api/v1/me/permissions?resource=task:{id}", ws.TenantId);
        Assert.Equal(HttpStatusCode.OK, access.Status);
        Assert.DoesNotContain(access.Body.GetProperty("permissions").EnumerateArray(), p => p.GetString() == "approvals.read");
        Assert.Contains(access.Body.GetProperty("resource").GetProperty("permissions").EnumerateArray(), p => p.GetString() == "approvals.decide");
        var list = await developer.GetAsync($"{Approvals}?task_id={id}", ws.TenantId);
        Assert.Equal(HttpStatusCode.OK, list.Status);
        Assert.Equal(approval, Assert.Single(list.Body.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
        var unscoped = await developer.GetAsync(Approvals, ws.TenantId);
        Assert.Equal(approval, Assert.Single(unscoped.Body.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());

        Assert.Equal(HttpStatusCode.NotFound, (await developer.GetAsync($"{Approvals}?task_id={otherTask}", ws.TenantId)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await DecideAsync(developer, ws, otherApproval, "approve")).Status);
        var persistent = await developer.CallAsync(HttpMethod.Post, $"{Approvals}/{approval}/decision",
            new { decision = "approve", always_allow = true }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Forbidden, persistent.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await ws.Owner.GetAsync($"{Approvals}?task_id={id}", ws.TenantId)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await DecideAsync(ws.Owner, ws, approval, "approve")).Status);
        var ownerList = await ws.Owner.GetAsync(Approvals, ws.TenantId);
        Assert.Equal(otherApproval, Assert.Single(ownerList.Body.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(developer, ws, approval, "approve")).Status);
        await WaitForStatusAsync(ws, id, "succeeded", developer);
    }

    [Fact]
    public async Task Task_files_are_private_to_the_creator()
    {
        var ws = await Workspace.CreateAsync(factory);
        var outsider = new TestUser(factory);
        var readerRole = await ws.CreateRoleAsync("Task reader", "tasks.read");
        var reader = await ws.AddMemberAsync(readerRole);
        var id = await CreateTaskAsync(ws);
        var path = Tasks + "/" + id;
        await ws.GrantAsync($"user:{reader.Subject}", $"task:{id}", "operator");
        Assert.Equal(HttpStatusCode.NotFound, (await reader.GetAsync(path, ws.TenantId)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(path, ws.TenantId)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await reader.CallAsync(HttpMethod.Post, path + "/cancel", tenantId: ws.TenantId)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync(Approvals, ws.TenantId)).Status);
        foreach (var endpoint in new[] { "/files", "/files/diff?path=file.txt", "/tests" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await reader.GetAsync(path + endpoint, ws.TenantId)).Status);
            Assert.Equal(HttpStatusCode.OK, (await ws.Owner.GetAsync(path + endpoint, ws.TenantId)).Status);
        }
    }

    [Fact]
    public async Task A_budget_limit_can_be_resumed_with_a_new_budget()
    {
        var ws = await Workspace.CreateAsync(factory);
        var agentId = await CreateAgentAsync(ws);
        var (_, row) = await ws.Owner.CallAsync(HttpMethod.Post, Tasks,
            new { agent_id = agentId, input = "Check a budget", budget = new { max_turns = 0 } }, ws.TenantId);
        var id = row.GetProperty("id").GetString()!;
        var paused = await WaitForStatusAsync(ws, id, "paused");
        Assert.Equal("limit", paused.GetProperty("stop_reason").GetString());
        var resumed = await ws.Owner.CallAsync(HttpMethod.Post, Tasks + "/" + id + "/resume",
            new { budget = new { max_turns = 1 } }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Accepted, resumed.Status);
        await WaitForStatusAsync(ws, id, "succeeded");
    }

    [Fact]
    public async Task Plan_mode_proposes_a_plan_and_approving_it_edited_runs_the_coding_steps()
    {
        var ws = await Workspace.CreateAsync(factory);
        var id = await CreateModeTaskAsync(ws, "plan");
        var path = Tasks + "/" + id;
        await WaitForStatusAsync(ws, id, "waiting_plan_approval");

        var proposed = (await ws.Owner.GetAsync(path + "/events", ws.TenantId)).Body.GetProperty("items").EnumerateArray().ToArray();
        var plan = Assert.Single(proposed, row => row.GetProperty("kind").GetString() == "plan").GetProperty("data");
        Assert.Equal("proposed", plan.GetProperty("state").GetString());
        Assert.Equal(2, plan.GetProperty("steps").GetArrayLength());
        Assert.DoesNotContain(proposed, row => row.GetProperty("kind").GetString() is "tool_call" or "file_change");
        Assert.Empty((await ws.Owner.GetAsync(path + "/files", ws.TenantId)).Body.GetProperty("files").EnumerateArray());

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await ws.Owner.CallAsync(HttpMethod.Post, path + "/plan", new { decision = "maybe" }, ws.TenantId)).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await ws.Owner.CallAsync(HttpMethod.Post, path + "/plan", new { decision = "approve", plan = "- [ ] Only trim names" }, ws.TenantId)).Status);
        await WaitForStatusAsync(ws, id, "succeeded");

        var events = (await ws.Owner.GetAsync(path + "/events", ws.TenantId)).Body.GetProperty("items").EnumerateArray().ToArray();
        var approved = Assert.Single(events, row => row.GetProperty("kind").GetString() == "plan" && row.GetProperty("data").GetProperty("state").GetString() == "approved");
        Assert.Equal("user", approved.GetProperty("actor").GetString());
        Assert.Equal("Only trim names", Assert.Single(approved.GetProperty("data").GetProperty("steps").EnumerateArray()).GetProperty("text").GetString());
        Assert.Contains(events, row => row.GetProperty("kind").GetString() == "tool_call");
        Assert.Equal(HttpStatusCode.Conflict, (await ws.Owner.CallAsync(HttpMethod.Post, path + "/plan", new { decision = "approve" }, ws.TenantId)).Status);
    }

    [Fact]
    public async Task Rejecting_a_plan_cancels_the_task_without_running_anything()
    {
        var ws = await Workspace.CreateAsync(factory);
        var id = await CreateModeTaskAsync(ws, "plan");
        await WaitForStatusAsync(ws, id, "waiting_plan_approval");
        Assert.Equal(HttpStatusCode.Accepted, (await ws.Owner.CallAsync(HttpMethod.Post, Tasks + "/" + id + "/plan", new { decision = "reject" }, ws.TenantId)).Status);
        await WaitForStatusAsync(ws, id, "cancelled");
        var events = (await ws.Owner.GetAsync(Tasks + "/" + id + "/events", ws.TenantId)).Body.GetProperty("items").EnumerateArray().ToArray();
        Assert.Contains(events, row => row.GetProperty("kind").GetString() == "plan" && row.GetProperty("data").GetProperty("state").GetString() == "rejected");
        Assert.DoesNotContain(events, row => row.GetProperty("kind").GetString() == "tool_call");
    }

    [Fact]
    public async Task Ask_mode_answers_without_tools_files_or_review()
    {
        var ws = await Workspace.CreateAsync(factory);
        var id = await CreateModeTaskAsync(ws, "ask");
        var task = await WaitForStatusAsync(ws, id, "succeeded");
        Assert.True(task.GetProperty("review").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined);
        var events = (await ws.Owner.GetAsync(Tasks + "/" + id + "/events", ws.TenantId)).Body.GetProperty("items").EnumerateArray().ToArray();
        Assert.Contains(events, row => row.GetProperty("kind").GetString() == "message" && row.GetProperty("actor").GetString() == "agent");
        Assert.DoesNotContain(events, row => row.GetProperty("kind").GetString() is "tool_call" or "file_change" or "approval" or "plan");
        Assert.Empty((await ws.Owner.GetAsync(Tasks + "/" + id + "/files", ws.TenantId)).Body.GetProperty("files").EnumerateArray());
    }

    private static async Task<string> CreateModeTaskAsync(Workspace ws, string mode)
    {
        var agent = await CreateAgentAsync(ws);
        var task = await ws.Owner.CallAsync(HttpMethod.Post, Tasks, new { agent_id = agent, input = "Check task execution.", mode }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Accepted, task.Status);
        return task.Body.GetProperty("id").GetString()!;
    }

    private static async Task<string> CreateAgentAsync(Workspace ws, string approvalPolicy = "auto")
    {
        var response = await ws.Owner.CallAsync(HttpMethod.Post, "/api/v1/agents", new
        {
            name = "Test agent",
            instructions = "Use the deterministic executor.",
            engine = new { kind = "cli", provider = "codex", model = "test-model" },
            approval_policy = new { write = approvalPolicy },
        }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Created, response.Status);
        return response.Body.GetProperty("id").GetString()!;
    }

    private static async Task<string> CreateTaskAsync(Workspace ws, string policy = "auto")
    {
        var agent = await CreateAgentAsync(ws, policy);
        var task = await ws.Owner.CallAsync(HttpMethod.Post, Tasks,
            new { agent_id = agent, input = "Check task execution." }, ws.TenantId);
        Assert.Equal(HttpStatusCode.Accepted, task.Status);
        return task.Body.GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> WaitForStatusAsync(Workspace ws, string id, string status, TestUser? user = null)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        string? lastStatus = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var result = await (user ?? ws.Owner).GetAsync(Tasks + "/" + id, ws.TenantId);
            Assert.Equal(HttpStatusCode.OK, result.Status);
            lastStatus = result.Body.GetProperty("status").GetString();
            if (lastStatus == status)
                return result.Body;

            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }

        throw new TimeoutException($"Task {id} did not reach {status}. Last status: {lastStatus}.");
    }

    private static async Task<string> WaitForApprovalAsync(Workspace ws, string id, TestUser? user = null)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var result = await (user ?? ws.Owner).GetAsync(Approvals, ws.TenantId);
            Assert.Equal(HttpStatusCode.OK, result.Status);
            var rows = result.Body.GetProperty("items").EnumerateArray().Where(row => row.GetProperty("task_id").GetString() == id).ToList();
            if (rows.Count == 1)
                return rows[0].GetProperty("id").GetString()!;

            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }

        throw new TimeoutException(string.Create(CultureInfo.InvariantCulture, $"Task {id} has no pending approval."));
    }

    private static Task<(HttpStatusCode Status, JsonElement Body)> DecideAsync(TestUser user, Workspace ws, string approval, string decision) =>
        user.CallAsync(HttpMethod.Post, Approvals + "/" + approval + "/decision", new { decision, comment = "Verified" }, ws.TenantId);
}
