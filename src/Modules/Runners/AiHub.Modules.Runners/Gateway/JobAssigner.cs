using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using AiHub.Modules.Runners.Crypto;
using AiHub.Modules.Runners.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Runners.Gateway;

/// <summary>Job secrets live in memory only, are sent inside <c>job.assign</c> and never written to the database.</summary>
internal sealed class JobSecrets
{
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> secrets = new(StringComparer.Ordinal);

    public void Put(string jobId, IReadOnlyDictionary<string, string>? values)
    {
        if (values is { Count: > 0 })
        {
            secrets[jobId] = values;
        }
    }

    public IReadOnlyDictionary<string, string>? Get(string jobId) => secrets.GetValueOrDefault(jobId);

    public JsonElement Redact(string jobId, JsonElement message)
    {
        if (Get(jobId) is not { } values)
        {
            return message;
        }

        var sensitive = values.Values.Where(value => value.Length > 0).ToHashSet(StringComparer.Ordinal);
        foreach (var value in values.Values.Where(value => value.StartsWith('{')))
        {
            try
            {
                using var document = JsonDocument.Parse(value);
                CollectFileTokens(document.RootElement);
            }
            catch (JsonException)
            {
                // A non-JSON credential is still redacted as a whole.
            }
        }

        var ordered = sensitive.OrderByDescending(value => value.Length).ToArray();
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteRedacted(message, writer, envelope: true);
        }

        using var result = JsonDocument.Parse(buffer.WrittenMemory);
        return result.RootElement.Clone();

        void CollectFileTokens(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var property in element.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String
                    && (property.Name.EndsWith("_token", StringComparison.OrdinalIgnoreCase)
                        || property.Name.Equals("OPENAI_API_KEY", StringComparison.OrdinalIgnoreCase))
                    && property.Value.GetString() is { Length: > 0 } token)
                {
                    sensitive.Add(token);
                }
                else
                {
                    CollectFileTokens(property.Value);
                }
            }
        }

        string RedactText(string text)
        {
            foreach (var secret in ordered)
            {
                text = text.Replace(secret, "[redacted]", StringComparison.Ordinal);
            }

            return text;
        }

        void WriteRedacted(JsonElement element, Utf8JsonWriter writer, bool envelope = false)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (var property in element.EnumerateObject())
                    {
                        if (envelope && property.Name is "type" or "job_id" or "attempt" or "seq" or "kind" or "status")
                        {
                            property.WriteTo(writer);
                            continue;
                        }

                        writer.WritePropertyName(envelope ? property.Name : RedactText(property.Name));
                        WriteRedacted(property.Value, writer);
                    }

                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    foreach (var item in element.EnumerateArray())
                    {
                        WriteRedacted(item, writer);
                    }

                    writer.WriteEndArray();
                    break;
                case JsonValueKind.String:
                    writer.WriteStringValue(RedactText(element.GetString()!));
                    break;
                default:
                    element.WriteTo(writer);
                    break;
            }
        }
    }

    public void Remove(string jobId) => secrets.TryRemove(jobId, out _);
}

/// <summary>Builds and sends the signed <c>job.assign</c> message.</summary>
internal sealed class JobAssigner(HubKeys keys, RunnerConnections connections, JobSecrets secrets, IOptions<RunnerOptions> options, TimeProvider clock)
{
    public static string FormatTime(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Sends the job when its runner is connected; the caller loads <paramref name="job"/> tracked.</summary>
    public async Task<bool> TryAssignAsync(RunnersDbContext db, JobRow job, CancellationToken ct)
    {
        if (job.Status is not (JobStates.Queued or JobStates.Assigned))
        {
            return false;
        }

        var connection = connections.Find(job.RunnerId);
        if (connection is null)
        {
            return false;
        }

        await keys.LoadAsync(ct);
        var now = clock.GetUtcNow();
        job.Status = JobStates.Assigned;
        job.LeaseExpiresAt = now.AddSeconds(options.Value.LeaseSeconds);
        job.NotBefore = null;
        await db.SaveChangesAsync(ct);
        await connection.SendAsync(Build(job), ct);
        return true;
    }

    public object Build(JobRow job)
    {
        var input = JsonDocument.Parse(job.InputJson).RootElement;
        var deadline = FormatTime(job.Deadline);
        var signature = keys.Sign(Jcs.SignedFields(
            job.Id, job.Attempt.ToString(CultureInfo.InvariantCulture), job.Tool, Jcs.Sha256Hex(Jcs.Canonicalize(input)), deadline));
        return new
        {
            Type = "job.assign",
            JobId = job.Id,
            job.Attempt,
            job.TaskId,
            job.Tool,
            Input = input,
            Checkpoint = job.CheckpointJson is null ? (JsonElement?)null : JsonDocument.Parse(job.CheckpointJson).RootElement,
            Deadline = deadline,
            job.Interactive,
            Secrets = secrets.Get(job.Id),
            Limits = job.TimeoutSeconds is { } seconds ? new { TimeoutS = seconds } : null,
            Sig = signature,
        };
    }
}
