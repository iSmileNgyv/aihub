using System.Text.Json;
using AiHub.Modules.Tests.Persistence;

namespace AiHub.Modules.Tests;

internal static class RunStates
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string Flaky = "flaky";

    public static bool Finished(string status) => status is Passed or Failed or Flaky;

    public static string Aggregate(string outcome, int attempt) =>
        outcome == Passed ? attempt > 1 ? Flaky : Passed : Failed;
}

internal sealed record StepResult(int Index, string Action, string? Label, string Status, int DurationMs, string? Error,
    string? ScreenshotBlobId, double? CursorX, double? CursorY);

internal sealed record BrowserResult(string Status, int DurationMs, string? Error, StepResult[] Steps,
    string[] ConsoleErrors, string[] NetworkFailures, string? VideoBlobId, BrowserResult? PreviousAttempt = null)
{
    public static BrowserResult Failure(string error) => new(RunStates.Failed, 0, error, [], [], [], null);
}

internal sealed record RunView(string Id, string ProjectId, string Scenario, string Name, string? TaskId, string Status, int Attempt,
    DateTimeOffset CreatedAt, int DurationMs, StepResult[] Steps, string[] ConsoleErrors, string[] NetworkFailures, string? Error, string? VideoBlobId, BrowserResult? PreviousAttempt)
{
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static RunView From(RunRow row, StepResult[]? live = null)
    {
        var result = row.ResultJson is null ? null : JsonSerializer.Deserialize<BrowserResult>(row.ResultJson, Json);
        var previous = row.Status == RunStates.Running ? result : result?.PreviousAttempt;
        if (row.Status == RunStates.Running) result = null;
        return new(row.Id, row.ProjectId, row.Scenario, row.Name, row.TaskId, row.Status, row.Attempt, row.CreatedAt,
            result?.DurationMs ?? 0, live ?? result?.Steps ?? [], result?.ConsoleErrors ?? [], result?.NetworkFailures ?? [],
            result?.Error, result?.VideoBlobId, previous);
    }
}
