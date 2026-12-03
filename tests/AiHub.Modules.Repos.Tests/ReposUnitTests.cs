using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Repos.Vcs;

namespace AiHub.Modules.Repos.Tests;

public sealed class ReposUnitTests
{
    [Fact]
    public void Chronovcs_allows_only_merge_and_git_allows_three_methods()
    {
        Assert.Equal(["merge"], VcsEngines.For("chronovcs").MergeMethods);
        Assert.Equal(["merge", "squash", "rebase"], VcsEngines.For("git").MergeMethods);
    }

    [Theory]
    [InlineData("non_fast_forward", 409, "#pull")]
    [InlineData("index_locked", 409, "#unlock")]
    [InlineData("dirty_checkout", 409, "#stash-switch")]
    [InlineData("protected_branch", 403, "#pr")]
    [InlineData("release_mode", 403, "#new-branch")]
    [InlineData("detached_head", 409, "#back-branch")]
    public void Engine_errors_become_problems_with_recovery_actions(string code, int status, string href)
    {
        var problem = VcsProblems.From(VcsEngines.For("git"), code, "raw engine text");
        Assert.Equal(status, problem.Status);
        Assert.Equal(code, problem.Code);
        Assert.Equal("raw engine text", problem.Detail);
        Assert.Contains(problem.Actions!, action => action.Href == href);
    }

    [Fact]
    public void Rebase_is_offered_for_git_only()
    {
        Assert.Contains(VcsProblems.From(VcsEngines.For("git"), "non_fast_forward", null).Actions!, a => a.Href == "#rebase");
        Assert.DoesNotContain(VcsProblems.From(VcsEngines.For("chronovcs"), "non_fast_forward", null).Actions!, a => a.Href == "#rebase");
    }

    [Fact]
    public void Unknown_station_errors_do_not_leak_as_server_errors_of_the_center()
    {
        Assert.Equal("vcs_failed", VcsProblems.From(VcsEngines.For("git"), "weird", "x").Code);
        Assert.Equal(404, VcsProblems.From(VcsEngines.For("git"), "not_found", null).Status);
        Assert.IsType<ProblemException>(VcsProblems.From(VcsEngines.For("git"), "unsupported", null));
    }

    [Fact]
    public void Unified_diffs_become_hunks_per_file()
    {
        const string patch = "diff --git a/a.txt b/a.txt\nindex 1..2 100644\n--- a/a.txt\n+++ b/a.txt\n@@ -1,3 +1,3 @@\n one\n-two\n+agent\n three\n"
            + "diff --git a/b.bin b/b.bin\nBinary files a/b.bin and b/b.bin differ\n";
        var files = UnifiedDiffParser.Parse(patch, false);
        Assert.Equal(["a.txt", "b.bin"], files.Select(f => f.Path));
        var hunk = Assert.Single(files[0].Hunks);
        Assert.Equal((1, 3, 1, 3), (hunk.OldStart, hunk.OldLines, hunk.NewStart, hunk.NewLines));
        Assert.Equal(["context", "del", "add", "context"], hunk.Lines.Select(l => l.Op));
        Assert.Empty(files[1].Hunks);
    }
}
