using AiHub.Modules.Projects.Provisioning;

namespace AiHub.Modules.Projects.Tests;

public sealed class RulesTests
{
    [Theory]
    [InlineData("https://github.com/a/b.git", false, true)]
    [InlineData("git@github.com:a/b.git", false, true)]
    [InlineData("ssh://git@host:2222/a/b", false, true)]
    [InlineData("https://user:pass@github.com/a/b.git", false, false)]
    [InlineData("--upload-pack=evil", false, false)]
    [InlineData("https://host/a b", false, false)]
    [InlineData("/tmp/repo.git", false, false)]
    [InlineData("/tmp/repo.git", true, true)]
    [InlineData("file:///tmp/repo.git", true, true)]
    [InlineData("", false, false)]
    public void Git_urls(string url, bool allowLocal, bool valid) =>
        Assert.Equal(valid, SourceRules.ValidateGitUrl(url, allowLocal) is null);

    [Theory]
    [InlineData(new int[0], 4200)]
    [InlineData(new[] { 4200, 4201 }, 4202)]
    [InlineData(new[] { 4201 }, 4200)]
    [InlineData(new[] { 4200, 4202 }, 4201)]
    public void First_free_port_starts_at_4200(int[] used, int expected) =>
        Assert.Equal(expected, PortAllocator.FirstFree(used));

    [Fact]
    public void Hosts_are_read_from_urls_and_scp_style() =>
        Assert.Equal("github.com|gitlab.com", SourceRules.Host("https://github.com/a/b") + "|" + SourceRules.Host("git@gitlab.com:a/b.git"));
}
