using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiHub.Host.Notifications;

internal sealed class NotificationOptions
{
    public string? BaseUrl { get; set; }
    public string? TokenUrl { get; set; }
    public string? ClientSecret { get; set; }
    public string[] CallbackSecrets { get; set; } = [];
    public string? WebUrl { get; set; }
    public string? AttachmentOrigin { get; set; }
    public string? AttachmentDownloadUrl { get; set; }
    public string? DefaultAgentId { get; set; }
    public string? DefaultProjectId { get; set; }
    public string? DefaultTenantId { get; set; }
    public string[] MemoryAlertUsers { get; set; } = [];
    public double MemoryAlertThreshold { get; set; } = 0.9;
    public bool Enabled => !string.IsNullOrWhiteSpace(BaseUrl);

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);
    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Json) ?? throw new JsonException("Empty callback.");
}

internal sealed record CallbackActor(string UserId, string? TenantId, string? Locale);
internal sealed record CallbackAction(string Id, JsonElement? Payload, bool Confirmed);
internal sealed record CallbackCommand(string Name, string? Args);
internal sealed record CallbackAttachment(string Id, string Name, string Mime, int Size, string DownloadUrl);
internal sealed record NotificationCallback(int SchemaVersion, string CallbackId, string Kind, string System,
    CallbackActor Actor, string? Channel, string? NotificationId, string? CorrelationId,
    CallbackAction? Action, CallbackCommand? Command, string? Text, CallbackAttachment[]? Attachments);
internal sealed record PendingNotice(string Id, string Event, string UserId, string? TenantId, string ResourceId,
    string? ProjectId, string? Outcome, int Attempts, DateTimeOffset CreatedAt);
