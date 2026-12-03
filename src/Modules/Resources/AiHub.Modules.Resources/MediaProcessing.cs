using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AiHub.Modules.Plugins.Contracts;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Resources;

internal sealed class ResourceOptions
{
    public string OcrLanguages { get; set; } = "eng";
    public string? WhisperModel { get; set; }
    public string? ImageCaptionCommand { get; set; }
}

internal sealed record ProcessedResource(string Summary, IReadOnlyList<ProcessedPart> Parts);
internal sealed record ProcessedPart(string Key, string Label, string? Text, byte[]? Jpeg, bool Query = false)
{
    public int Tokens => (Encoding.UTF8.GetByteCount(Text ?? "") + 3) / 4 + (Jpeg is null ? 0 : 765);
}

internal sealed partial class MediaProcessing(IOptions<ResourceOptions> options)
{
    internal const int MaxText = 12_000;
    internal const int MaxJpeg = 384 * 1024;
    internal const int MaxParts = 600;

    [GeneratedRegex(@"(?m)^Pages:\s+(\d+)")]
    private static partial Regex PageCount();
    [GeneratedRegex(@"(?m)^(\d\d:\d\d:\d\d,\d{3}) --> \d\d:\d\d:\d\d,\d{3}\s*\n([\s\S]+?)(?=\n\n|\z)")]
    private static partial Regex Subtitle();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    public async Task<ProcessedResource> ProcessAsync(string kind, byte[] bytes, CancellationToken ct)
    {
        var temporary = Directory.CreateTempSubdirectory("aihub-resource-");
        try
        {
            var source = Path.Combine(temporary.FullName, "source");
            await File.WriteAllBytesAsync(source, bytes, ct);
            return kind switch
            {
                ResourceTypes.Pdf => await PdfAsync(source, temporary.FullName, ct),
                ResourceTypes.Image => await ImageAsync(source, temporary.FullName, ct),
                ResourceTypes.Video => await VideoAsync(source, temporary.FullName, ct),
                _ => throw new InvalidDataException("unsupported_type"),
            };
        }
        finally
        {
            temporary.Delete(true);
        }
    }

    private async Task<ProcessedResource> PdfAsync(string source, string folder, CancellationToken ct)
    {
        var info = await RunAsync("pdfinfo", ["-enc", "UTF-8", source], ct);
        if (!int.TryParse(PageCount().Match(info).Groups[1].Value, out var count) || count is < 1 or > 300)
            throw new InvalidDataException("pdf_page_limit");

        var parts = new List<ProcessedPart>();
        for (var page = 1; page <= count; page++)
        {
            var number = page.ToString(CultureInfo.InvariantCulture);
            var text = (await RunAsync("pdftotext", ["-f", number, "-l", number, "-enc", "UTF-8", source, "-"], ct)).Trim();
            var thumbnail = Path.Combine(folder, "page");
            await RunAsync("pdftoppm", ["-f", number, "-l", number, "-singlefile", "-scale-to", "960", "-jpeg", source, thumbnail], ct);
            var imagePath = thumbnail + ".jpg";
            if (string.IsNullOrWhiteSpace(text))
                text = await OcrAsync(imagePath, ct);
            AddTextParts(parts, "page-" + number, "Page " + number, text, await ReadJpegAsync(imagePath, ct));
        }

        return new ProcessedResource($"PDF with {count} pages. {Excerpt(parts.Select(part => part.Text), "Page previews are available.")}", parts);
    }

    private async Task<ProcessedResource> ImageAsync(string source, string folder, CancellationToken ct)
    {
        var size = (await RunAsync("ffprobe", ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height",
            "-of", "csv=s=x:p=0", source], ct)).Trim();
        var jpg = Path.Combine(folder, "image.jpg");
        await FrameAsync(source, jpg, [], ct);
        var ocr = await OcrAsync(jpg, ct);
        var caption = string.IsNullOrWhiteSpace(options.Value.ImageCaptionCommand)
            ? $"Image ({size} pixels)."
            : Excerpt([await RunAsync(options.Value.ImageCaptionCommand, [jpg], ct)], $"Image ({size} pixels).");
        var text = string.IsNullOrWhiteSpace(ocr) ? caption : $"{caption}\n\nOCR:\n{ocr}";
        var parts = new List<ProcessedPart>();
        AddTextParts(parts, "image", "Image", text, await ReadJpegAsync(jpg, ct));
        return new ProcessedResource($"{caption} {Excerpt([ocr], "No text was detected.")}", parts);
    }

    private async Task<string> OcrAsync(string imagePath, CancellationToken ct) =>
        (await RunAsync("tesseract", [imagePath, "stdout", "-l", options.Value.OcrLanguages], ct)).Trim();

    private async Task<ProcessedResource> VideoAsync(string source, string folder, CancellationToken ct)
    {
        var durationText = await RunAsync("ffprobe", ["-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", source], ct);
        if (!double.TryParse(durationText, CultureInfo.InvariantCulture, out var duration) || !double.IsFinite(duration) || duration is <= 0 or > 3600)
            throw new InvalidDataException("video_duration_limit");

        var subtitles = await TranscribeAsync(source, folder, ct);
        var parts = new List<ProcessedPart>();
        for (var start = 0; start < duration; start += 30)
        {
            var end = Math.Min(start + 30, duration);
            var stamp = TimeSpan.FromSeconds(start).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
            var last = TimeSpan.FromSeconds(end).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
            var jpg = Path.Combine(folder, "frame.jpg");
            await FrameAsync(source, jpg, ["-ss", (start + (end - start) / 2).ToString("F3", CultureInfo.InvariantCulture)], ct);
            var text = string.Join('\n', subtitles.Where(s => s.Offset >= start && s.Offset < end).Select(s => s.Text));
            AddTextParts(parts, $"segment-{start}", $"{stamp}–{last}", text, await ReadJpegAsync(jpg, ct));
        }

        return new ProcessedResource($"Video with {parts.Count} indexed parts. {Excerpt(subtitles.Select(s => s.Text), "Keyframes are available.")}", parts);
    }

    private async Task<List<(double Offset, string Text)>> TranscribeAsync(string source, string folder, CancellationToken ct)
    {
        var audio = await RunAsync("ffprobe", ["-v", "error", "-select_streams", "a:0", "-show_entries", "stream=index", "-of", "csv=p=0", source], ct);
        if (string.IsNullOrWhiteSpace(audio))
            return [];
        if (string.IsNullOrWhiteSpace(options.Value.WhisperModel))
            throw new InvalidDataException("transcription_unconfigured");

        var wav = Path.Combine(folder, "speech.wav");
        var output = Path.Combine(folder, "transcript");
        await RunAsync("ffmpeg", ["-nostdin", "-v", "error", "-y", "-i", source, "-map", "0:a:0", "-ar", "16000", "-ac", "1", wav], ct);
        await RunAsync("whisper-cli", ["-m", options.Value.WhisperModel, "-l", "auto", "-f", wav, "-osrt", "-of", output], ct);
        var srt = (await File.ReadAllTextAsync(output + ".srt", ct)).Replace("\r\n", "\n", StringComparison.Ordinal);
        return [.. Subtitle().Matches(srt).Select(match =>
            (TimeSpan.ParseExact(match.Groups[1].Value, @"hh\:mm\:ss\,fff", CultureInfo.InvariantCulture).TotalSeconds,
                $"[{match.Groups[1].Value}] {match.Groups[2].Value.Trim()}"))];
    }

    private static Task<string> FrameAsync(string source, string output, string[] inputOptions, CancellationToken ct) =>
        RunAsync("ffmpeg", ["-nostdin", "-v", "error", "-y", .. inputOptions, "-i", source, "-map", "0:v:0",
            "-frames:v", "1", "-vf", "scale=960:960:force_original_aspect_ratio=decrease:force_divisible_by=2", "-q:v", "5", output], ct);

    public static string Excerpt(IEnumerable<string?> texts, string fallback)
    {
        var raw = texts.FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));
        if (raw is null)
            return fallback;
        var text = Whitespace().Replace(raw, " ").Trim();
        var end = text.IndexOfAny(['.', '!', '?']);
        if (end is >= 20 and < 220)
            return text[..(end + 1)];
        return text.Length <= 220 ? text : text[..219] + "…";
    }

    private static void AddTextParts(List<ProcessedPart> parts, string key, string label, string text, byte[] image)
    {
        text = text.Replace("\0", "", StringComparison.Ordinal);
        var chunks = Math.Max(1, (text.Length + MaxText - 1) / MaxText);
        if (parts.Count + chunks > MaxParts)
            throw new InvalidDataException("resource_part_limit");

        var offset = 0;
        var chunk = 0;
        do
        {
            var length = Math.Min(MaxText, text.Length - offset);
            if (length > 0 && offset + length < text.Length && char.IsHighSurrogate(text[offset + length - 1]))
                length--;
            if (parts.Count == MaxParts)
                throw new InvalidDataException("resource_part_limit");
            parts.Add(new(chunk == 0 ? key : $"{key}-{chunk + 1}", chunk == 0 ? label : $"{label} · {chunk + 1}",
                length > 0 ? text.Substring(offset, length) : null, chunk == 0 ? image : null));
            offset += length;
            chunk++;
        } while (offset < text.Length);
    }

    internal static bool IsJpeg(byte[] bytes) => bytes.Length is > 4 and <= MaxJpeg && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff;

    private static async Task<byte[]> ReadJpegAsync(string path, CancellationToken ct)
    {
        if (new FileInfo(path).Length > MaxJpeg)
            throw new InvalidDataException("resource_preview_limit");
        var bytes = await File.ReadAllBytesAsync(path, ct);
        return IsJpeg(bytes) ? bytes : throw new InvalidDataException("invalid_preview");
    }

    private static async Task<string> RunAsync(string tool, string[] args, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(tool == "whisper-cli" ? 25 : 2));
        var start = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["LC_ALL"] = "C";
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            throw new InvalidDataException("media_tool_unavailable");
        }

        try
        {
            var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
            var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
            await Task.WhenAll(stderr, stdout, process.WaitForExitAsync(deadline.Token));
            if (process.ExitCode != 0)
                throw new InvalidDataException("media_tool_failed");
            return await stdout;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidDataException("media_tool_timeout");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }
}

internal static class ResourceTypes
{
    public const string Pdf = "pdf";
    public const string Image = "image";
    public const string Video = "video";
    public static IReadOnlyList<PluginResourceType> BuiltIn { get; } =
        [new(Pdf, "PDF"), new(Image, "Image"), new(Video, "Video")];

    public static string? Infer(string contentType, byte[] bytes)
    {
        var header = bytes.AsSpan();
        if (contentType == "application/pdf" && header.StartsWith("%PDF-"u8))
            return Pdf;
        if ((contentType == "image/png" && header.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            || (contentType == "image/jpeg" && header.StartsWith(new byte[] { 255, 216, 255 }))
            || (contentType == "image/webp" && header.Length >= 12 && header.StartsWith("RIFF"u8) && header[8..].StartsWith("WEBP"u8)))
            return Image;
        if (((contentType is "video/mp4" or "video/quicktime") && header.Length >= 12 && header[4..].StartsWith("ftyp"u8))
            || (contentType == "video/webm" && header.StartsWith(new byte[] { 26, 69, 223, 163 })))
            return Video;
        return null;
    }
}
