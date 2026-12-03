using AiHub.Modules.Runners.Features.ServerInspection;

namespace AiHub.Modules.Runners.Tests;

public sealed class ServerInspectionVisibilityTests
{
    [Theory]
    [InlineData(".gitignore")]
    [InlineData(".env.example")]
    [InlineData(".editorconfig")]
    public void Reading_allows_dotfiles(string name) =>
        Assert.True(ServerInspection.Visible(name, "file", hidden: false, includeDotfiles: true));

    [Theory]
    [InlineData(".git")]
    [InlineData(".aihub")]
    [InlineData(".vcs")]
    public void Protected_directories_stay_hidden_even_when_reading(string name)
    {
        Assert.False(ServerInspection.Visible(name, "directory", hidden: true, includeDotfiles: true));
    }

    [Fact]
    public void Listings_hide_dotfiles_unless_requested()
    {
        Assert.False(ServerInspection.Visible(".gitignore", "file", hidden: false, includeDotfiles: false));
        Assert.True(ServerInspection.Visible(".gitignore", "file", hidden: true, includeDotfiles: false));
        Assert.False(ServerInspection.Visible("x", "socket", hidden: true, includeDotfiles: true));
    }
}
