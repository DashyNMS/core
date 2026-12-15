using DesktopNMS.Core.Models;
using Xunit;

namespace DesktopNMS.Core.Tests;

public class GraphTimeRangeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 9, 30, 30, 500, TimeSpan.Zero);

    // A zone with the UK's rules, built here so the tests read the same on every
    // host and OS: clocks go forward at 01:00 UTC on the last Sunday in March
    // (29 March 2026) and back at 01:00 UTC on the last Sunday in October (25 October 2026).
    private static readonly TimeZoneInfo London = TimeZoneInfo.CreateCustomTimeZone(
        "Test/London",
        TimeSpan.Zero,
        "Test London",
        "GMT",
        "BST",
        [
            TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                DateTime.MinValue.Date,
                DateTime.MaxValue.Date,
                TimeSpan.FromHours(1),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 1, 0, 0), 3, 5, DayOfWeek.Sunday),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 10, 5, DayOfWeek.Sunday)),
        ]);

    private static readonly TimeZoneInfo Kolkata = TimeZoneInfo.CreateCustomTimeZone("Test/Kolkata", TimeSpan.FromHours(5.5), "Test Kolkata", "IST");

    private static DateTimeOffset Utc(int month, int day, int hour, int minute = 0) => new(2026, month, day, hour, minute, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(GraphTimeRangePreset.Hour, "-1hour")]
    [InlineData(GraphTimeRangePreset.Day, "-1day")]
    [InlineData(GraphTimeRangePreset.Week, "-1week")]
    [InlineData(GraphTimeRangePreset.Month, "-1month")]
    [InlineData(GraphTimeRangePreset.Year, "-1year")]
    public void Preset_maps_to_the_expected_relative_from_parameter(GraphTimeRangePreset preset, string expected)
    {
        var range = new GraphTimeRange(preset);

        Assert.Equal(expected, range.ToFromParameter());
        Assert.Null(range.ToToParameter());
        Assert.False(range.IsFixed);
        Assert.Null(range.Duration);
    }

    [Fact]
    public void Custom_range_maps_from_and_to_as_unix_seconds()
    {
        var from = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var range = GraphTimeRange.Custom(from, to);

        Assert.Equal(new DateTimeOffset(from).ToUnixTimeSeconds().ToString(), range.ToFromParameter());
        Assert.Equal(new DateTimeOffset(to).ToUnixTimeSeconds().ToString(), range.ToToParameter());
    }

    [Fact]
    public void An_unspecified_custom_time_is_still_read_as_utc()
    {
        var range = GraphTimeRange.Custom(new DateTime(2026, 1, 1, 0, 0, 0), new DateTime(2026, 1, 2, 0, 0, 0));

        Assert.Equal("1767225600", range.ToFromParameter());
        Assert.Equal(Utc(1, 1, 0), range.Start);
    }

    [Fact]
    public void A_local_custom_time_is_converted_with_the_hosts_zone()
    {
        var local = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Local);
        var range = GraphTimeRange.Custom(local, local.AddHours(1));

        Assert.Equal(new DateTimeOffset(local).ToUnixTimeSeconds().ToString(), range.ToFromParameter());
        Assert.Equal(GraphTimeRange.Between(new DateTimeOffset(local), new DateTimeOffset(local).AddHours(1)), range);
    }

    [Fact]
    public void Same_preset_ranges_are_equal_for_use_as_a_cache_key()
    {
        // GraphsSectionViewModel caches fetched graphs keyed in part by
        // GraphTimeRange (issue #20) - this only works if two separately
        // constructed instances for the same preset compare equal.
        Assert.Equal(GraphTimeRange.LastWeek, new GraphTimeRange(GraphTimeRangePreset.Week));
        Assert.Equal(GraphTimeRange.LastWeek.GetHashCode(), new GraphTimeRange(GraphTimeRangePreset.Week).GetHashCode());
        Assert.NotEqual(GraphTimeRange.LastWeek, GraphTimeRange.LastMonth);
    }

    [Fact]
    public void The_same_interval_is_one_key_however_it_was_made()
    {
        var between = GraphTimeRange.Between(Utc(3, 1, 0), Utc(3, 2, 0));

        Assert.Equal(between, GraphTimeRange.Custom(new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(between, GraphTimeRange.Between(new DateTimeOffset(2026, 3, 1, 5, 30, 0, TimeSpan.FromHours(5.5)), Utc(3, 2, 0)));
        Assert.Equal(between, GraphTimeRange.Between(Utc(3, 1, 0).AddMilliseconds(400), Utc(3, 2, 0).AddMilliseconds(900)));
    }

    [Fact]
    public void An_interval_must_end_after_it_starts()
    {
        Assert.Throws<ArgumentException>(() => GraphTimeRange.Between(Utc(3, 1, 0), Utc(3, 1, 0)));
        Assert.Throws<ArgumentException>(() => GraphTimeRange.Between(Utc(3, 2, 0), Utc(3, 1, 0)));

        // Within one second: nothing left once cut to whole seconds.
        Assert.Throws<ArgumentException>(() => GraphTimeRange.Between(Utc(3, 1, 0).AddMilliseconds(200), Utc(3, 1, 0).AddMilliseconds(800)));
    }

    [Fact]
    public void A_custom_range_with_fractions_of_a_second_is_the_same_key_as_its_whole_seconds()
    {
        var from = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        var custom = GraphTimeRange.Custom(from.AddMilliseconds(400), from.AddDays(1).AddMilliseconds(900));

        Assert.Equal(GraphTimeRange.Between(Utc(3, 1, 0), Utc(3, 2, 0)), custom);
        Assert.Equal(custom, custom.Resolve(Now));
    }

    [Theory]
    [InlineData(GraphTimeRangePreset.Hour, "2026-12-15T08:30:30Z")]
    [InlineData(GraphTimeRangePreset.Day, "2026-12-14T09:30:30Z")]
    [InlineData(GraphTimeRangePreset.Week, "2026-12-08T09:30:30Z")]
    [InlineData(GraphTimeRangePreset.Month, "2026-11-15T09:30:30Z")]
    [InlineData(GraphTimeRangePreset.Year, "2025-12-15T09:30:30Z")]
    public void A_preset_resolves_to_a_fixed_interval_ending_now_to_the_second(GraphTimeRangePreset preset, string start)
    {
        var fixedRange = new GraphTimeRange(preset).Resolve(Now);

        Assert.True(fixedRange.IsFixed);
        Assert.Equal(DateTimeOffset.Parse(start, System.Globalization.CultureInfo.InvariantCulture), fixedRange.Start);
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 9, 30, 30, TimeSpan.Zero), fixedRange.End);
        Assert.Equal(fixedRange, fixedRange.Resolve(Now.AddHours(5)));
    }

    [Fact]
    public void A_custom_range_missing_an_end_resolves_with_the_same_defaults_as_its_parameters()
    {
        // No start: a day before now, as "from" is sent; no end: now.
        var noStart = new GraphTimeRange(GraphTimeRangePreset.Custom, CustomTo: new DateTime(2026, 12, 15, 8, 0, 0, DateTimeKind.Utc)).Resolve(Now);
        var noEnd = new GraphTimeRange(GraphTimeRangePreset.Custom, CustomFrom: new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)).Resolve(Now);

        Assert.Equal(GraphTimeRange.Between(new DateTimeOffset(2026, 12, 14, 9, 30, 30, TimeSpan.Zero), Utc(12, 15, 8)), noStart);
        Assert.Equal(GraphTimeRange.Between(Utc(12, 1, 0), new DateTimeOffset(2026, 12, 15, 9, 30, 30, TimeSpan.Zero)), noEnd);
    }

    [Fact]
    public void Resolving_once_keeps_later_steps_on_the_same_end()
    {
        var view = GraphTimeRange.LastDay.Resolve(Now);

        // An hour on, stepping back still moves from the view's end, not the clock's.
        var previous = view.Step(-1, Now.AddHours(1));

        Assert.Equal(view.Start, previous.End);
        Assert.Equal(TimeSpan.FromDays(1), previous.Duration);
        Assert.Equal(view, previous.Step(1, Now.AddHours(1)));
    }

    [Fact]
    public void Stepping_forward_stops_at_now()
    {
        var latest = GraphTimeRange.LastDay.Resolve(Now);

        Assert.Equal(latest, latest.Step(1, Now));
        Assert.Equal(latest, latest.Step(-3, Now).Step(5, Now));
    }

    [Fact]
    public void Panning_moves_by_a_share_of_the_window_and_keeps_its_length()
    {
        var window = GraphTimeRange.Between(Utc(6, 1, 0), Utc(6, 2, 0));

        var panned = window.Pan(-0.25, Now);

        Assert.Equal(Utc(5, 31, 18), panned.Start);
        Assert.Equal(TimeSpan.FromDays(1), panned.Duration);
    }

    [Fact]
    public void Zooming_keeps_the_point_under_the_pointer_in_place()
    {
        var window = GraphTimeRange.Between(Utc(6, 1, 0), Utc(6, 2, 0));

        var zoomed = window.Zoom(0.5, 0.25, Now);

        // 06:00 was a quarter of the way along, and still is.
        Assert.Equal(Utc(6, 1, 3), zoomed.Start);
        Assert.Equal(Utc(6, 1, 15), zoomed.End);
    }

    [Fact]
    public void Zooming_stays_within_bounds()
    {
        var window = GraphTimeRange.Between(Utc(6, 1, 0), Utc(6, 1, 1));

        Assert.Equal(GraphTimeRange.MinimumDuration, window.Zoom(0.01, 0.5, Now).Duration);
        Assert.Equal(GraphTimeRange.MaximumDuration, GraphTimeRange.LastYear.Zoom(100, 0.5, Now).Duration);

        // Zooming out of the latest day can't run past now.
        var latest = GraphTimeRange.LastDay.Zoom(2, 0.5, Now);
        Assert.Equal(GraphTimeRange.LastDay.Resolve(Now).End, latest.End);
        Assert.Equal(TimeSpan.FromDays(2), latest.Duration);

        // Factors and drags too large to multiply safely still give a bounded window.
        Assert.Equal(GraphTimeRange.MaximumDuration, window.Zoom(1e300, 0.5, Now).Duration);
        var farAhead = window.Pan(1e300, Now);
        Assert.Equal(GraphTimeRange.LastHour.Resolve(Now), farAhead);
        Assert.Equal(TimeSpan.FromHours(1), window.Pan(-1e300, Now).Duration);

        Assert.Throws<ArgumentOutOfRangeException>(() => window.Zoom(0, 0.5, Now));
        Assert.Throws<ArgumentOutOfRangeException>(() => window.Zoom(double.NaN, 0.5, Now));
    }

    [Fact]
    public void A_selection_zoom_takes_either_order_and_widens_a_tiny_selection_about_its_middle()
    {
        Assert.Equal(GraphTimeRange.Between(Utc(6, 1, 10), Utc(6, 1, 12)), GraphTimeRange.Within(Utc(6, 1, 12), Utc(6, 1, 10), Now));

        var tiny = GraphTimeRange.Within(Utc(6, 1, 12, 0), Utc(6, 1, 12, 2), Now);
        Assert.Equal(Utc(6, 1, 11, 56), tiny.Start);
        Assert.Equal(GraphTimeRange.MinimumDuration, tiny.Duration);
    }

    [Fact]
    public void The_preceding_interval_is_the_same_length_and_ends_where_the_window_starts()
    {
        var window = GraphTimeRange.Between(Utc(10, 8, 0), Utc(10, 15, 0));

        Assert.Equal(GraphTimeRange.Between(Utc(10, 1, 0), Utc(10, 8, 0)), window.Preceding(Now));
        Assert.Equal(GraphTimeRange.LastDay.Resolve(Now).Step(-1, Now), GraphTimeRange.LastDay.Preceding(Now));
    }

    [Fact]
    public void Times_picked_on_a_non_utc_host_become_utc()
    {
        var range = GraphTimeRange.FromLocal(new DateTime(2026, 6, 1, 9, 0, 0), new DateTime(2026, 6, 1, 17, 0, 0), Kolkata);

        Assert.Equal(Utc(6, 1, 3, 30), range.Start);
        Assert.Equal(Utc(6, 1, 11, 30), range.End);
        Assert.Equal(range, GraphTimeRange.FromLocal(new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Local), new DateTime(2026, 6, 1, 17, 0, 0, DateTimeKind.Local), Kolkata));
    }

    [Fact]
    public void A_local_day_over_the_clocks_going_forward_is_23_hours_and_steps_by_them()
    {
        var day = GraphTimeRange.FromLocal(new DateTime(2026, 3, 29, 0, 0, 0), new DateTime(2026, 3, 30, 0, 0, 0), London);

        Assert.Equal(TimeSpan.FromHours(23), day.Duration);
        // A step is the window's own length, whatever the clocks do in it.
        Assert.Equal(Utc(3, 28, 1), day.Step(-1, Now).Start);
        Assert.Equal(TimeSpan.FromHours(23), day.Step(-1, Now).Duration);
    }

    [Fact]
    public void A_time_the_clocks_skip_moves_on_by_the_gap()
    {
        // 01:30 never happens on 29 March: it's read as 02:30 BST.
        var range = GraphTimeRange.FromLocal(new DateTime(2026, 3, 29, 1, 30, 0), new DateTime(2026, 3, 29, 4, 0, 0), London);

        Assert.Equal(Utc(3, 29, 1, 30), range.Start);
        Assert.Equal(Utc(3, 29, 3), range.End);
    }

    [Fact]
    public void A_time_that_happens_twice_takes_its_first_occurrence()
    {
        // 01:00-01:59 happens twice on 25 October: first in BST, then in GMT.
        var range = GraphTimeRange.FromLocal(new DateTime(2026, 10, 25, 1, 15, 0), new DateTime(2026, 10, 25, 1, 45, 0), London);

        Assert.Equal(Utc(10, 25, 0, 15), range.Start);
        Assert.Equal(TimeSpan.FromMinutes(30), range.Duration);
        Assert.Equal(TimeSpan.FromHours(25), GraphTimeRange.FromLocal(new DateTime(2026, 10, 25, 0, 0, 0), new DateTime(2026, 10, 26, 0, 0, 0), London).Duration);
    }
}
