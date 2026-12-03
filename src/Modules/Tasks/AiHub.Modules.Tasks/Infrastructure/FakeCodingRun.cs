using System.Text.Json;
using AiHub.Modules.Tasks.Domain;

namespace AiHub.Modules.Tasks.Infrastructure;

internal static class FakeCodingRun
{
    public const string SourcePath = "src/profile/display-name.ts";
    private const string TestPath = "src/profile/display-name.test.ts";
    public const string TestCommand = "npm test";
    public const string FailureMessage = "Expected null, received an empty string.";
    public const string FailedCase = "returns null for a whitespace-only name";
    public const string Summary = "Trimmed display names and added regression tests in two TypeScript files. "
        + "npm test reported 11 passed and 1 failed. Whitespace-only names still return an empty string.";
    public const string TestOutput = "FAIL " + TestPath + "\n  " + FailedCase + "\n  " + FailureMessage
        + "\nTests: 1 failed, 11 passed, 12 total";

    public static IReadOnlyList<FakeFileChange> Changes { get; } =
    [
        new(SourcePath, """
             export function normalizeDisplayName(value: string | null): string | null {
            -  return value;
            +  return value?.trim() ?? null;
             }
            """),
        new(TestPath, $$"""
            +import { describe, expect, it } from 'vitest';
            +import { normalizeDisplayName } from './display-name';
            +
            +describe('normalizeDisplayName', () => {
            +  it('trims surrounding whitespace', () => {
            +    expect(normalizeDisplayName('  Ada Lovelace  ')).toBe('Ada Lovelace');
            +  });
            +
            +  it('{{FailedCase}}', () => {
            +    expect(normalizeDisplayName('   ')).toBeNull();
            +  });
            +});
            """),
    ];

    public static string OriginalSource => Changes[0].OriginalContent;
}

internal sealed class FakeFileChange(string path, string patch)
{
    private const char Add = '+';
    private const char Delete = '-';
    private readonly string[] lines = patch.ReplaceLineEndings("\n").Split('\n');

    public string Path => path;

    public string OriginalContent => string.Join('\n', lines.Where(line => line[0] != Add).Select(line => line[1..])) + "\n";

    public TaskFileRow ToRow(string taskId)
    {
        var additions = lines.Count(line => line[0] == Add);
        var deletions = lines.Count(line => line[0] == Delete);
        var oldLines = lines.Length - additions;
        var newLines = lines.Length - deletions;
        var oldStart = oldLines == 0 ? 0 : 1;
        var oldPath = oldLines == 0 ? "/dev/null" : $"a/{Path}";
        var operations = lines.Select(line => new
        {
            op = line[0] switch { Add => "add", Delete => "del", _ => "context" },
            text = line[1..],
        });
        return new TaskFileRow
        {
            TaskId = taskId,
            Path = Path,
            Change = oldLines == 0 ? "added" : "modified",
            Additions = additions,
            Deletions = deletions,
            UnifiedDiff = FormattableString.Invariant(
                $"--- {oldPath}\n+++ b/{Path}\n@@ -{oldStart},{oldLines} +1,{newLines} @@\n{string.Join('\n', lines)}\n"),
            Diff = JsonSerializer.Serialize(new
            {
                Path,
                hunks = new[] { new { oldStart, oldLines, newStart = 1, newLines, lines = operations } },
                truncated = false,
            }, TaskWire.Json),
        };
    }
}

internal sealed record FakeTestRun(DateTimeOffset StartedAt, DateTimeOffset FinishedAt, int DurationMs)
{
    public object ToData(string id, string taskId) => new
    {
        id,
        taskId,
        command = FakeCodingRun.TestCommand,
        status = "failed",
        totals = new { passed = 11, failed = 1, skipped = 0 },
        DurationMs,
        cases = new[]
        {
            new
            {
                name = FakeCodingRun.FailedCase,
                suite = "normalizeDisplayName",
                status = "failed",
                duration_ms = 2,
                message = FakeCodingRun.FailureMessage,
            },
        },
        StartedAt,
        FinishedAt,
    };
}
