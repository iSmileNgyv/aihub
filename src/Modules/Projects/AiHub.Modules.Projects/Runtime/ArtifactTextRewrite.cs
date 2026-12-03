using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Projects.Detection;

namespace AiHub.Modules.Projects.Runtime;

internal sealed record ArtifactTextRewrite(string Path, string Find, string Replace)
{
    private const int Limit = 512 * 1024;

    public static ArtifactTextRewrite? Load(string? json) => json is null
        ? null : JsonSerializer.Deserialize<ArtifactTextRewrite>(json, DetectionJson.Options);

    public static bool TryParse(JsonElement json, out ArtifactTextRewrite? rewrite)
    {
        rewrite = null;
        if (json.ValueKind == JsonValueKind.Null)
            return true;
        if (json.ValueKind != JsonValueKind.Object ||
            Text("path") is not { } path || !RepositoryRuntime.SafePath(path) ||
            Text("find") is not { Length: > 0 and <= 4096 } find ||
            Text("replace") is not { Length: <= 4096 } replacement)
            return false;

        rewrite = new ArtifactTextRewrite(path, find, replacement);
        return true;

        string? Text(string key) => json.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
    }

    public async Task ApplyAsync(string archivePath, CancellationToken ct)
    {
        try
        {
            await using var file = File.Open(archivePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            await using var zip = await ZipArchive.CreateAsync(file, ZipArchiveMode.Update, leaveOpen: false, entryNameEncoding: null, ct);
            var entries = zip.Entries.Where(entry => entry.FullName == Path).ToArray();
            if (entries.Length != 1 || entries[0].Length > Limit || (entries[0].ExternalAttributes >> 16 & 0xF000) is not (0 or 0x8000))
                throw Invalid("The configured rewrite must identify one regular ZIP entry of at most 512 KiB.");

            var entry = entries[0];
            var bytes = new byte[checked((int)entry.Length)];
            await using (var input = await entry.OpenAsync(ct))
                await input.ReadExactlyAsync(bytes, ct);
            var encoding = new UTF8Encoding(false, true);
            var text = encoding.GetString(bytes);
            var first = text.IndexOf(Find, StringComparison.Ordinal);
            if (first < 0)
            {
                if (Replace.Length > 0 && text.Contains(Replace, StringComparison.Ordinal))
                    return;
                throw Invalid("The configured text was not found in the archive.");
            }
            if (text.IndexOf(Find, first + Find.Length, StringComparison.Ordinal) >= 0)
                throw Invalid("The configured text matched more than once.");

            var edited = encoding.GetBytes(string.Concat(text.AsSpan(0, first), Replace, text.AsSpan(first + Find.Length)));
            var attributes = entry.ExternalAttributes;
            entry.Delete();
            var outputEntry = zip.CreateEntry(Path);
            outputEntry.ExternalAttributes = attributes;
            await using var output = await outputEntry.OpenAsync(ct);
            await output.WriteAsync(edited, ct);
        }
        catch (Exception error) when (error is InvalidDataException or DecoderFallbackException or EndOfStreamException)
        {
            throw Invalid("The ZIP archive or the configured UTF-8 entry could not be read.");
        }
    }

    private static ProblemException Invalid(string message) => Problems.BadRequest("artifact_rewrite_failed", message);
}
