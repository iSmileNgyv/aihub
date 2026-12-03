using System.Text.RegularExpressions;
using AiHub.BuildingBlocks.Ids;

namespace AiHub.BuildingBlocks.Tests;

public sealed partial class PrefixedIdTests
{
    [GeneratedRegex("^ten_[0-9A-HJKMNP-TV-Z]{26}$")]
    private static partial Regex TenantIdPattern();

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public void Id_has_prefix_and_26_crockford_characters()
    {
        var generator = new PrefixedIdGenerator(TimeProvider.System);

        Assert.Matches(TenantIdPattern(), generator.Create("ten"));
    }

    [Fact]
    public void Ids_sort_by_creation_time_and_are_unique()
    {
        var early = new PrefixedIdGenerator(new FixedClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        var late = new PrefixedIdGenerator(new FixedClock(new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero)));

        var first = early.Create("ten");

        Assert.True(string.CompareOrdinal(first, late.Create("ten")) < 0);
        Assert.NotEqual(first, early.Create("ten"));
    }

    [Fact]
    public void Blank_prefix_is_rejected() =>
        Assert.Throws<ArgumentException>(() => new PrefixedIdGenerator(TimeProvider.System).Create(" "));
}
