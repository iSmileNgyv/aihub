using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AiHub.BuildingBlocks.Notifications;

namespace AiHub.Host.Notifications;

internal sealed class NotificationClient(IHttpClientFactory clients, NotificationOptions config, TimeProvider clock)
{
    private string? accessToken;
    private DateTimeOffset validUntil;
    private static readonly string[] ConfirmActions = ["approval_approve", "approval_reject", "pr_merge", "task_accept", "task_reject"];

    public Task<int> SendNoticeAsync(PendingNotice item, IReadOnlyList<string> files, CancellationToken ct)
    {
        var path = item.Event switch
        {
            "approval_needed" => "/approvals",
            "inbox_suggestion" => "/inbox",
            "scheduled_auto_start" => $"/tasks",
            "server_memory" => "/settings/runners",
            "deploy_result" => $"/deployments",
            _ when item.ProjectId is not null => $"/projects/{Uri.EscapeDataString(item.ProjectId)}",
            _ => "/tasks"
        };
        var link = $"{config.WebUrl?.TrimEnd('/') ?? "http://localhost:3000"}{path}";
        var actions = item.Event switch
        {
            "approval_needed" => new[] { Action("approval_approve", "Təsdiqlə", "Approve", "Одобрить", item),
                Action("approval_reject", "Rədd et", "Reject", "Отклонить", item) },
            "pr_ready" => [Action("pr_merge", "Birləşdir", "Merge", "Слить", item),
                Action("pr_changes", "Dəyişiklik istə", "Request changes", "Запросить изменения", item)],
            "task_finished" => [Action("task_accept", "Qəbul et", "Accept changes", "Принять", item),
                Action("task_reject", "Rədd et", "Reject changes", "Отклонить", item)],
            _ => []
        };
        var body = new
        {
            @event = item.Event,
            recipient = new { user_id = item.UserId, tenant_id = item.TenantId },
            template = new { key = item.Event, @params = new { id = item.ResourceId, url = link, outcome = item.Outcome ?? "" } },
            actions,
            attachments = files.Count > 0 ? files.Select(id => new { id }) : null,
            correlation_id = item.ResourceId,
            dedupe_key = item.Id.Length <= 128 ? item.Id : null,
            expires_at = item.CreatedAt.AddHours(item.Event == "approval_needed" ? 4 : 24)
        };
        var key = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(item.Id)));
        return RequestAsync(HttpMethod.Post, "/v1/notifications", key, body, ct);
    }

    public Task<int> PatchAsync(string notification, NotificationReply reply, CancellationToken ct) =>
        RequestAsync(HttpMethod.Patch, $"/v1/notifications/{Uri.EscapeDataString(notification)}/message", null, reply, ct);

    public async Task<(int Status, string? Id)> UploadAsync(QueuedResultFile file, CancellationToken ct)
    {
        using var client = clients.CreateClient(nameof(NotificationClient));
        using var request = new HttpRequestMessage(HttpMethod.Post, config.BaseUrl!.TrimEnd('/') + "/v1/attachments");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(client, ct));
        using var form = new MultipartFormDataContent();
        var part = new ByteArrayContent(file.Bytes);
        part.Headers.ContentType = MediaTypeHeaderValue.Parse(file.Mime);
        form.Add(part, "file", file.Name);
        request.Content = form;
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) return ((int)response.StatusCode, null);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return ((int)response.StatusCode, body.GetProperty("attachment_id").GetString());
    }

    private async Task<int> RequestAsync<T>(HttpMethod method, string path, string? key, T body, CancellationToken ct)
    {
        using var client = clients.CreateClient(nameof(NotificationClient));
        using var request = new HttpRequestMessage(method, config.BaseUrl!.TrimEnd('/') + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(client, ct));
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        request.Content = JsonContent.Create(body, options: NotificationOptions.Json);
        using var response = await client.SendAsync(request, ct);
        if ((int)response.StatusCode == 401) validUntil = default;
        return (int)response.StatusCode;
    }

    private async Task<string> TokenAsync(HttpClient client, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (accessToken is not null && now < validUntil) return accessToken;
        using var payload = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = "notify-client-aihub",
            ["client_secret"] = config.ClientSecret ?? "",
            ["scope"] = "notify:send notify:read"
        });
        using var response = await client.PostAsync(config.TokenUrl, payload, ct);
        response.EnsureSuccessStatusCode();
        var value = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        accessToken = value.GetProperty("access_token").GetString() ?? throw new InvalidOperationException("Missing client token.");
        validUntil = now.AddSeconds(Math.Max(0, value.GetProperty("expires_in").GetInt32() - 30));
        return accessToken;
    }

    private static object Action(string action, string az, string en, string ru, PendingNotice item) => new
    {
        id = action, label = new { az, en, ru }, requires_confirmation = ConfirmActions.Contains(action),
        payload = new { id = item.ResourceId }
    };
}
