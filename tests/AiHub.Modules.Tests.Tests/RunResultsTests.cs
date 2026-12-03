using System.Text.Json;
using AiHub.Modules.Tests.Persistence;

namespace AiHub.Modules.Tests.Tests;

public sealed class RunResultsTests
{
    [Theory]
    [InlineData(RunStates.Passed, 1, RunStates.Passed)]
    [InlineData(RunStates.Passed, 2, RunStates.Flaky)]
    [InlineData(RunStates.Failed, 1, RunStates.Failed)]
    [InlineData(RunStates.Failed, 2, RunStates.Failed)]
    public void Attempt_outcomes_are_aggregated(string outcome, int attempt, string expected) =>
        Assert.Equal(expected, RunStates.Aggregate(outcome, attempt));

    [Theory]
    [InlineData(RunStates.Flaky, "passed")]
    [InlineData(RunStates.Failed, "failed")]
    [InlineData(RunStates.Running, "running")]
    [InlineData(RunStates.Queued, "pending")]
    public void Stored_result_maps_to_pull_request_check(string status, string expected)
    {
        var result = new BrowserResult(RunStates.Failed, 4100, "Expected one row, got zero",
            [new(0, "expect_count", null, RunStates.Failed, 4000, "Expected one row", "blob_screenshot", null, null)],
            ["render error"], ["GET /items 500"], null);
        var row = new RunRow { Id = "uit_test", Name = "Smoke", ProjectId = "project", TenantId = "tenant", OwnerId = "owner",
            Scenario = ".aihub/ui-tests/smoke.yml", Source = "", Status = status,
            ResultJson = RunStates.Finished(status) ? JsonSerializer.Serialize(result, RunView.Json) : null };
        var view = RunView.From(row);
        var check = UiTaskChecks.Map(view);
        Assert.Equal(expected, check.Status);
        Assert.Equal(row.Id, check.RunId);
        if (status == RunStates.Flaky) Assert.Contains("flaky", check.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Flaky_runs_retain_the_first_attempt_evidence()
    {
        var failed = new BrowserResult(RunStates.Failed, 4100, "Expected one row, got zero",
            [new(0, "expect_count", null, RunStates.Failed, 4000, "Expected one row", "blob_screenshot", null, null)],
            ["render error"], ["GET /items 500"], null);
        var passed = new BrowserResult(RunStates.Passed, 400, null, [], [], [], null, failed);
        var row = new RunRow { Id = "uit_test", Name = "Smoke", ProjectId = "project", TenantId = "tenant", OwnerId = "owner",
            Scenario = ".aihub/ui-tests/smoke.yml", Source = "", Status = RunStates.Flaky, Attempt = 2,
            ResultJson = JsonSerializer.Serialize(passed, RunView.Json) };
        var view = RunView.From(row);
        Assert.Equal(400, view.DurationMs);
        Assert.Equal(4100, view.PreviousAttempt!.DurationMs);
        Assert.Equal("blob_screenshot", Assert.Single(view.PreviousAttempt.Steps).ScreenshotBlobId);
        Assert.Equal("render error", Assert.Single(view.PreviousAttempt.ConsoleErrors));
    }

    [Fact]
    public void Catalog_parses_named_YAML_and_rejects_invalid_source()
    {
        const string path = ".aihub/ui-tests/smoke.yml";
        Assert.True(ScenarioFiles.IsScenarioPath(path));
        Assert.False(ScenarioFiles.IsScenarioPath(".aihub/ui-tests/nested/smoke.yml"));
        Assert.Equal("Checkout", ScenarioFiles.Describe(path, "name: Checkout\nstart: /\nsteps: []").Name);
        Assert.NotNull(ScenarioFiles.Describe(path, "name: [").Error);
        Assert.NotNull(ScenarioFiles.Describe(path, "name: One\n---\nname: Two").Error);
    }
}
