using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiHub.Modules.Repos.Vcs;

internal sealed record ChangedFileView(string Path, string? OldPath, string Change, int? Additions, int? Deletions, bool? Binary, bool Staged);

internal sealed record SyncConflictView(string Path, string Kind, string? Ours, string? Theirs);

internal sealed record MergeStateView(bool InProgress, string? Theirs, bool Rebase, IReadOnlyList<SyncConflictView> Conflicts);

/// <summary>OpenAPI <c>VcsStatus</c> plus additive fields (<c>detached</c>, <c>dirty</c>, <c>upstream</c>, <c>merge</c>).</summary>
internal sealed record VcsStatusView(
    string? Branch, string Head, int Ahead, int Behind, bool Detached, bool Dirty, string? Upstream, IReadOnlyList<ChangedFileView> Changed, MergeStateView? Merge)
{
    public static VcsStatusView From(JsonElement status)
    {
        var changed = new List<ChangedFileView>();
        if (status.TryGetProperty("changed", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                changed.Add(new ChangedFileView(
                    StationVcs.Str(item, "path") ?? string.Empty, StationVcs.Str(item, "old_path"), StationVcs.Str(item, "change") ?? "modified",
                    item.TryGetProperty("additions", out var add) && add.ValueKind == JsonValueKind.Number ? add.GetInt32() : null,
                    item.TryGetProperty("deletions", out var del) && del.ValueKind == JsonValueKind.Number ? del.GetInt32() : null,
                    item.TryGetProperty("binary", out var binary) && binary.ValueKind is JsonValueKind.True or JsonValueKind.False ? binary.GetBoolean() : null,
                    StationVcs.Flag(item, "staged")));
            }
        }

        return new VcsStatusView(StationVcs.Str(status, "branch"), StationVcs.Str(status, "head") ?? string.Empty, StationVcs.Int(status, "ahead"),
            StationVcs.Int(status, "behind"), StationVcs.Flag(status, "detached"), StationVcs.Flag(status, "dirty"), StationVcs.Str(status, "upstream"),
            changed, MergeOf(status));
    }

    private static MergeStateView? MergeOf(JsonElement status)
    {
        if (!status.TryGetProperty("merge", out var merge) || merge.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new MergeStateView(true, StationVcs.Str(merge, "theirs"), StationVcs.Flag(merge, "rebase"), Conflicts(merge, "conflicts"));
    }

    public static IReadOnlyList<SyncConflictView> Conflicts(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return list.EnumerateArray().Select(item => new SyncConflictView(
            StationVcs.Str(item, "path") ?? string.Empty, StationVcs.Str(item, "kind") ?? "text", StationVcs.Str(item, "ours"), StationVcs.Str(item, "theirs"))).ToList();
    }
}

internal sealed record HunkLineView(string Op, string Text);

internal sealed record HunkView(int OldStart, int OldLines, int NewStart, int NewLines, IReadOnlyList<HunkLineView> Lines);

internal sealed record FileDiffView(string Path, IReadOnlyList<HunkView> Hunks, bool Truncated);

/// <summary>Turns a unified diff (<c>git show</c> / <c>diff -u</c>) into the API's per-file hunks.</summary>
internal static partial class UnifiedDiffParser
{
    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")]
    private static partial Regex HunkHeader();

    public static IReadOnlyList<FileDiffView> Parse(string patch, bool truncated)
    {
        var files = new List<FileDiffView>();
        string? path = null;
        var hunks = new List<HunkView>();
        List<HunkLineView>? lines = null;
        (int OldStart, int OldLines, int NewStart, int NewLines) header = default;

        void CloseHunk()
        {
            if (lines is not null)
            {
                hunks.Add(new HunkView(header.OldStart, header.OldLines, header.NewStart, header.NewLines, lines));
                lines = null;
            }
        }

        void CloseFile()
        {
            CloseHunk();
            if (path is not null)
            {
                files.Add(new FileDiffView(path, hunks, truncated));
            }

            path = null;
            hunks = [];
        }

        foreach (var line in patch.Split('\n'))
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                CloseFile();
                var split = line.LastIndexOf(" b/", StringComparison.Ordinal);
                path = split > 0 ? line[(split + 3)..] : line["diff --git ".Length..];
            }
            else if (line.StartsWith("@@", StringComparison.Ordinal) && HunkHeader().Match(line) is { Success: true } match)
            {
                CloseHunk();
                header = (int.Parse(match.Groups[1].Value), match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 1,
                    int.Parse(match.Groups[3].Value), match.Groups[4].Success ? int.Parse(match.Groups[4].Value) : 1);
                lines = [];
            }
            else if (lines is not null && line.Length > 0)
            {
                switch (line[0])
                {
                    case '+':
                        lines.Add(new HunkLineView("add", line[1..]));
                        break;
                    case '-':
                        lines.Add(new HunkLineView("del", line[1..]));
                        break;
                    case ' ':
                        lines.Add(new HunkLineView("context", line[1..]));
                        break;
                }
            }
            else if (lines is null && path is not null && line.StartsWith("+++ b/", StringComparison.Ordinal))
            {
                path = line[6..];
            }
        }

        CloseFile();
        return files;
    }
}
