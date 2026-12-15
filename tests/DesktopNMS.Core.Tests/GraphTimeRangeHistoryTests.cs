using DesktopNMS.Core.Models;
using Xunit;

namespace DesktopNMS.Core.Tests;

public class GraphTimeRangeHistoryTests
{
    private static GraphTimeRange Day(int day) => GraphTimeRange.Between(new DateTimeOffset(2026, 6, day, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 6, day + 1, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Back_and_forward_revisit_windows_and_a_new_one_drops_the_forward_ones()
    {
        var history = new GraphTimeRangeHistory(GraphTimeRange.LastDay);
        history.Navigate(Day(1));
        history.Navigate(Day(2));

        Assert.Equal(Day(1), history.Back());
        Assert.Equal(GraphTimeRange.LastDay, history.Back());
        Assert.False(history.CanGoBack);
        Assert.Equal(GraphTimeRange.LastDay, history.Back());
        Assert.Equal(Day(1), history.Forward());
        Assert.True(history.CanGoForward);

        history.Navigate(Day(3));

        Assert.False(history.CanGoForward);
        Assert.Equal(Day(1), history.Back());
    }

    [Fact]
    public void Reset_returns_to_the_first_window_and_back_undoes_it()
    {
        var history = new GraphTimeRangeHistory(GraphTimeRange.LastWeek);
        Assert.False(history.CanReset);
        history.Navigate(Day(1));

        Assert.True(history.CanReset);
        Assert.Equal(GraphTimeRange.LastWeek, history.Reset());
        Assert.False(history.CanReset);
        Assert.Equal(Day(1), history.Back());
    }

    [Fact]
    public void Showing_the_current_window_again_adds_nothing()
    {
        var history = new GraphTimeRangeHistory(Day(1));

        history.Navigate(Day(1));
        history.Reset();

        Assert.False(history.CanGoBack);
    }

    [Fact]
    public void The_oldest_windows_go_beyond_its_capacity()
    {
        var history = new GraphTimeRangeHistory(GraphTimeRange.LastDay, capacity: 3);
        for (var day = 1; day <= 5; day++)
        {
            history.Navigate(Day(day));
        }

        Assert.Equal(Day(4), history.Back());
        Assert.Equal(Day(3), history.Back());
        Assert.False(history.CanGoBack);
        Assert.Equal(GraphTimeRange.LastDay, history.Initial);
        Assert.Throws<ArgumentOutOfRangeException>(() => new GraphTimeRangeHistory(GraphTimeRange.LastDay, capacity: 1));
    }
}
