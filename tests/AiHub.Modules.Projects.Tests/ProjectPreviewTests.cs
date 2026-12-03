using AiHub.Modules.Projects.Contracts;

namespace AiHub.Modules.Projects.Tests;

public sealed class ProjectPreviewTests
{
    [Fact]
    public void Editing_follows_the_task_and_holds_the_worktree()
    {
        var preview = ProjectPreview.Editing("task/tsk_1", "tsk_1", "develop");

        Assert.Equal("task/tsk_1", preview.Ref);
        Assert.Equal("tsk_1", preview.FollowingTaskId);
        Assert.False(preview.CanSwitch);
    }

    [Fact]
    public void Review_can_show_base_and_follow_again_without_releasing_the_task()
    {
        var reviewing = ProjectPreview.Editing("task/tsk_1", "tsk_1", "develop").ReadyForReview();
        var onBase = reviewing.SwitchTo("develop");

        Assert.True(onBase.CanSwitch);
        Assert.Null(onBase.FollowingTaskId);
        Assert.Equal("tsk_1", onBase.TaskId);
        Assert.Equal(reviewing, onBase.SwitchTo("task/tsk_1"));
    }

    [Fact]
    public void Returning_to_base_releases_the_task()
    {
        var preview = ProjectPreview.OnBase("develop");

        Assert.Equal("develop", preview.Ref);
        Assert.Null(preview.TaskId);
        Assert.Null(preview.FollowingTaskId);
        Assert.False(preview.CanSwitch);
    }

    [Fact]
    public void Legacy_checkout_conflict_identifies_upgrade_in_progress()
    {
        var problem = ProjectPreview.LegacyCheckoutInUse();

        Assert.Equal(409, problem.Status);
        Assert.Equal("legacy_checkout_in_use", problem.Code);
    }
}
