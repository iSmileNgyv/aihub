using System.Text.Json;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Resources.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AiHub.Modules.Resources;

internal sealed record ProcessResource(string TenantId, string ResourceId, int Version);

internal static class ResourceMessageHandlers
{
    public sealed class ProcessResourceHandler
    {
        public static Task Handle(ProcessResource message, ResourceProcessing processing, CancellationToken ct) =>
            processing.RunAsync(message, ct);
    }
}

internal sealed partial class ResourceProcessing(ResourcesDbContext db, MediaProcessing media,
    IPluginResourceTypes plugins, ILogger<ResourceProcessing> logger)
{
    public async Task RunAsync(ProcessResource message, CancellationToken ct)
    {
        var (tenant, id, version) = message;
        var lockKey = $"resources:{tenant}:{id}:{version}";
        // An overlapping delivery must wait; closing the connection also releases the lock after a crash.
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_lock(hashtextextended({lockKey}, 0))", ct);
            try
            {
                await ProcessAsync(message, ct);
            }
            finally
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_unlock(hashtextextended({lockKey}, 0))", CancellationToken.None);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private async Task ProcessAsync(ProcessResource message, CancellationToken ct)
    {
        var (tenant, id, version) = message;
        var row = await db.Versions.FindAsync([tenant, id, version], ct);
        if (row is null || row.Status is ResourceStatus.Ready or ResourceStatus.Failed)
            return;

        row.Status = ResourceStatus.Processing;
        await db.SaveChangesAsync(ct);
        var resource = (await db.Resources.FindAsync([tenant, id], ct))!;
        var blob = (await db.Blobs.FindAsync([tenant, id, version], ct))!;
        ProcessedResource result;
        try
        {
            result = resource.Type.StartsWith(IPluginResourceTypes.Prefix, StringComparison.Ordinal)
                ? await FromPluginAsync(resource, version, blob, ct)
                : await media.ProcessAsync(resource.Type, blob.Bytes, ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or FormatException or JsonException)
        {
            ProcessingFailed(logger, id, version, ex);
            row.Status = ResourceStatus.Failed;
            row.Error = ex is InvalidDataException ? ex.Message : "resource_processing_failed";
            await db.SaveChangesAsync(ct);
            return;
        }

        db.Parts.AddRange(result.Parts.Select((part, position) => new CachedPart
        {
            TenantId = tenant, ResourceId = id, Version = version, Position = position,
            Key = part.Key, Label = part.Label, Text = part.Text, Jpeg = part.Jpeg, Query = part.Query,
            EstimatedTokens = part.Tokens,
        }));
        row.Summary = result.Summary;
        row.EstimatedTokens = result.Parts.Sum(part => part.Tokens);
        row.Status = ResourceStatus.Ready;
        await db.SaveChangesAsync(ct);
    }

    private async Task<ProcessedResource> FromPluginAsync(ResourceRow row, int version, ResourceBlob blob, CancellationToken ct)
    {
        var result = await plugins.ProcessAsync(new(Scope(row, version), row.Name, blob.ContentType, blob.Bytes), ct);
        if (result is null || string.IsNullOrWhiteSpace(result.Summary) || result.Summary.Length > 650 || result.Summary.Contains('\0')
            || result.Parts is not { Length: > 0 and <= MediaProcessing.MaxParts })
            throw new InvalidDataException("plugin_resource_invalid");

        var parts = result.Parts.Select(ConvertPart).ToArray();
        if (parts.Select(part => part.Key).Distinct(StringComparer.Ordinal).Count() != parts.Length)
            throw new InvalidDataException("plugin_resource_invalid");
        return new ProcessedResource(result.Summary, parts);
    }

    internal static PluginResourceScope Scope(ResourceRow row, int version) => new(row.TenantId, row.ProjectId, row.Id, version, row.Type);

    internal static ProcessedPart ConvertPart(PluginResourcePart? part)
    {
        if (part is null || !ValidKey(part.Key) || TaskResources.IndexPage(part.Key) is not null || part.Label is not { Length: > 0 and <= 180 }
            || part.Text is { Length: > MediaProcessing.MaxText } || part.Label.Contains('\0') || part.Text?.Contains('\0') == true || (part.Query && part.JpegBase64 is not null)
            || (!part.Query && string.IsNullOrWhiteSpace(part.Text) && part.JpegBase64 is null))
            throw new InvalidDataException("plugin_resource_invalid");
        byte[]? jpeg = part.JpegBase64 is null ? null : Convert.FromBase64String(part.JpegBase64);
        if (jpeg is not null && !MediaProcessing.IsJpeg(jpeg))
            throw new InvalidDataException("plugin_resource_invalid");
        return new ProcessedPart(part.Key, part.Label, part.Text, jpeg, part.Query);
    }

    internal static bool ValidKey(string? key) =>
        key is { Length: > 0 and <= 120 } && key.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.');

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resource {ResourceId} version {Version} could not be processed")]
    private static partial void ProcessingFailed(ILogger logger, string resourceId, int version, Exception exception);
}
