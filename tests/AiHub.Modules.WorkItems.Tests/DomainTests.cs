using AiHub.Modules.WorkItems.Domain;

namespace AiHub.Modules.WorkItems.Tests;

public sealed class StatusRulesTests
{
    [Theory]
    [InlineData("backlog", null, "backlog")]
    [InlineData("unstarted", null, "todo")]
    [InlineData("started", "in_progress", "in_progress")]
    [InlineData("started", "review", "review")]
    [InlineData("started", null, "in_progress")]
    [InlineData("done", "done", "done")]
    [InlineData("canceled", "canceled", "done")]
    public void Legacy_status_is_derived_from_the_category(string category, string? key, string expected) =>
        Assert.Equal(expected, StatusRules.Legacy(category, key));

    [Fact]
    public void Defaults_cover_every_category_and_review_is_in_started()
    {
        Assert.Equal(StatusCategories.All.Order(), StatusRules.Defaults.Select(x => x.Category).Distinct().Order());
        Assert.Equal(StatusCategories.Started, StatusRules.Defaults.Single(x => x.Key == StatusKeys.Review).Category);
    }

    [Fact]
    public void Only_done_and_canceled_are_closed() =>
        Assert.Equal(["canceled", "done"], StatusCategories.All.Where(StatusCategories.IsClosed).Order());

    [Theory]
    [InlineData("unstarted", null, true, null, "in_progress")]
    [InlineData("backlog", null, true, null, "in_progress")]
    [InlineData("started", "in_progress", true, "open", "review")]
    [InlineData("started", "review", true, "open", null)]
    [InlineData("started", "review", false, "merged", "done")]
    [InlineData("done", "done", true, "open", null)]
    [InlineData("canceled", "canceled", true, "merged", null)]
    [InlineData("started", "review", true, null, null)]
    [InlineData("started", "in_progress", true, "closed", null)]
    public void Task_and_pull_request_progress_moves_the_item_forward_only(string category, string? key, bool taskActive, string? pullRequest, string? expected) =>
        Assert.Equal(expected, StatusRules.FollowKey(category, key, taskActive, pullRequest));

    [Fact]
    public void Legacy_keys_map_to_system_statuses()
    {
        Assert.Equal("review", StatusRules.KeyOfLegacy("review"));
        Assert.Null(StatusRules.KeyOfLegacy("canceled"));
        Assert.Null(StatusRules.KeyOfLegacy("nonsense"));
    }
}

public sealed class RankTests
{
    [Fact]
    public void Between_always_sorts_strictly_inside_the_bounds()
    {
        var first = Rank.Between(null, null);
        var last = Rank.Between(first, null);
        var middle = Rank.Between(first, last);
        var head = Rank.Between(null, first);
        Assert.True(string.CompareOrdinal(head, first) < 0);
        Assert.True(string.CompareOrdinal(first, middle) < 0);
        Assert.True(string.CompareOrdinal(middle, last) < 0);
    }

    [Fact]
    public void Repeated_insertion_at_the_same_spot_keeps_the_order()
    {
        var ranks = new List<string> { Rank.Between(null, null) };
        for (var i = 0; i < 200; i++)
        {
            ranks.Insert(0, Rank.Between(null, ranks[0]));
        }

        Assert.Equal(ranks.Order(StringComparer.Ordinal), ranks);
        Assert.Equal(ranks.Count, ranks.Distinct().Count());
    }

    [Fact]
    public void Between_rejects_inverted_bounds() => Assert.Throws<ArgumentException>(() => Rank.Between("b", "a"));
}

public sealed class RecurrenceTests
{
    private static readonly DateTimeOffset Monday = new(2026, 11, 23, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Daily_with_interval_steps_by_days()
    {
        Assert.True(Recurrence.TryParse("FREQ=DAILY;INTERVAL=2", out var rule));
        Assert.Equal(Monday.AddDays(2), rule.NextAfter(Monday, Monday));
        Assert.Equal(Monday.AddDays(4), rule.NextAfter(Monday, Monday.AddDays(2)));
    }

    [Fact]
    public void Weekly_by_day_picks_the_next_listed_weekday()
    {
        Assert.True(Recurrence.TryParse("FREQ=WEEKLY;BYDAY=MO,WE,FR", out var rule));
        Assert.Equal(Monday.AddDays(2), rule.NextAfter(Monday, Monday));
        Assert.Equal(Monday.AddDays(4), rule.NextAfter(Monday, Monday.AddDays(2)));
        Assert.Equal(Monday.AddDays(7), rule.NextAfter(Monday, Monday.AddDays(4)));
    }

    [Fact]
    public void Weekly_every_monday_from_a_monday_start()
    {
        Assert.True(Recurrence.TryParse("FREQ=WEEKLY;BYDAY=MO", out var rule));
        Assert.Equal(Monday.AddDays(7), rule.NextAfter(Monday, Monday.AddHours(1)));
    }

    [Fact]
    public void Monthly_skips_months_without_the_day()
    {
        Assert.True(Recurrence.TryParse("FREQ=MONTHLY", out var rule));
        var start = new DateTimeOffset(2026, 1, 31, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2026, 3, 31, 9, 0, 0, TimeSpan.Zero), rule.NextAfter(start, start));
    }

    [Fact]
    public void Count_and_until_end_the_series()
    {
        Assert.True(Recurrence.TryParse("FREQ=DAILY;COUNT=3", out var counted));
        Assert.Equal(3, counted.Occurrences(Monday).Count());
        Assert.Null(counted.NextAfter(Monday, Monday.AddDays(2)));

        Assert.True(Recurrence.TryParse("FREQ=DAILY;UNTIL=20261125", out var until));
        Assert.Equal(3, until.Occurrences(Monday).Count());
    }

    [Theory]
    [InlineData("")]
    [InlineData("FREQ=HOURLY")]
    [InlineData("INTERVAL=2")]
    [InlineData("FREQ=DAILY;INTERVAL=0")]
    [InlineData("FREQ=WEEKLY;BYDAY=XX")]
    [InlineData("FREQ=DAILY;FREQ=DAILY")]
    public void Unsupported_rules_are_rejected(string rule) => Assert.False(Recurrence.TryParse(rule, out _));

    [Fact]
    public void Next_run_for_a_one_off_schedule_is_its_start_until_it_has_passed()
    {
        var schedule = new ScheduleData(Monday, 30, null, true);
        Assert.Equal(Monday, ScheduleMath.NextRun(schedule, Monday.AddHours(-1)));
        Assert.Equal(Monday, ScheduleMath.NextRun(schedule, Monday.AddSeconds(20)));
        Assert.Null(ScheduleMath.NextRun(schedule, Monday.AddHours(1)));
        Assert.Null(ScheduleMath.NextAfter(schedule, Monday));
    }

    [Fact]
    public void Next_run_for_a_recurring_schedule_skips_past_occurrences()
    {
        var schedule = new ScheduleData(Monday, null, "FREQ=WEEKLY;BYDAY=MO", true);
        Assert.Equal(Monday.AddDays(14), ScheduleMath.NextRun(schedule, Monday.AddDays(8)));
        Assert.Equal(Monday.AddDays(7), ScheduleMath.NextAfter(schedule, Monday));
    }

    [Theory]
    [InlineData("agent", true, true)]
    [InlineData("agent", false, false)]
    [InlineData("user", true, false)]
    [InlineData(null, true, false)]
    public void Auto_start_only_applies_to_agents_with_the_flag(string? assignee, bool autoStart, bool expected) =>
        Assert.Equal(expected, ScheduleMath.ShouldAutoStart(assignee, new ScheduleData(Monday, null, null, autoStart)));

    [Fact]
    public void Auto_start_needs_a_schedule() => Assert.False(ScheduleMath.ShouldAutoStart("agent", null));
}
