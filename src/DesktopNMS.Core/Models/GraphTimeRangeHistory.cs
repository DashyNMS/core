namespace DesktopNMS.Core.Models;

/// <summary>
/// The windows one graph view has shown, for back, forward and reset (#152).
/// Each navigation adds a window and drops any forward ones, as a browser
/// does; reset is a navigation too, so back returns to where the person was.
/// </summary>
/// <remarks>
/// One view owns it and calls it on one thread; it isn't safe to share. The
/// oldest windows go once there are more than <see cref="Capacity"/>.
/// </remarks>
public sealed class GraphTimeRangeHistory
{
    private readonly List<GraphTimeRange> _entries = new();
    private int _index;

    /// <param name="initial">The view's first window, usually a preset that follows "now"; <see cref="Reset"/> returns to it.</param>
    /// <param name="capacity">How many windows to keep, at least two.</param>
    public GraphTimeRangeHistory(GraphTimeRange initial, int capacity = 50)
    {
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 2);
        Initial = initial;
        Capacity = capacity;
        _entries.Add(initial);
    }

    /// <summary>The window <see cref="Reset"/> returns to.</summary>
    public GraphTimeRange Initial { get; }

    /// <summary>How many windows are kept.</summary>
    public int Capacity { get; }

    /// <summary>The window being shown.</summary>
    public GraphTimeRange Current => _entries[_index];

    public bool CanGoBack => _index > 0;

    public bool CanGoForward => _index < _entries.Count - 1;

    /// <summary>True when the view shows something other than its first window.</summary>
    public bool CanReset => Current != Initial;

    /// <summary>Shows <paramref name="range"/>, dropping any forward windows. Showing the current window again changes nothing.</summary>
    public GraphTimeRange Navigate(GraphTimeRange range)
    {
        ArgumentNullException.ThrowIfNull(range);
        if (range == Current)
        {
            return Current;
        }

        _entries.RemoveRange(_index + 1, _entries.Count - _index - 1);
        _entries.Add(range);
        if (_entries.Count > Capacity)
        {
            _entries.RemoveAt(0);
        }

        _index = _entries.Count - 1;
        return Current;
    }

    /// <summary>The previous window, or the current one when there is none.</summary>
    public GraphTimeRange Back()
    {
        if (CanGoBack)
        {
            _index--;
        }

        return Current;
    }

    /// <summary>The next window after going back, or the current one when there is none.</summary>
    public GraphTimeRange Forward()
    {
        if (CanGoForward)
        {
            _index++;
        }

        return Current;
    }

    /// <summary>Shows <see cref="Initial"/> again, as a new step back can undo.</summary>
    public GraphTimeRange Reset() => Navigate(Initial);
}
