namespace DesktopNMS.Core.Models;

/// <summary>The five presets the shared time-range picker offers, plus an explicit custom range (issue #13).</summary>
public enum GraphTimeRangePreset
{
    Hour,
    Day,
    Week,
    Month,
    Year,
    Custom,
}

/// <summary>
/// A graph's requested time window - reused by every graph-hosting view
/// (issue #13), and used as-is as part of the per-window graph cache's key
/// (issue #20), since it already has correct value equality via being a
/// record.
/// </summary>
/// <remarks>
/// A preset follows "now" on the server. A custom range is a fixed interval in
/// UTC (#152): navigating a graph resolves the preset once with
/// <see cref="Resolve"/>, then steps, pans and zooms that fixed interval, so
/// every request and cache key for the view names the same seconds whatever
/// the host's or the server's time zone, and a daylight-saving change can't
/// stretch or shrink a step.
/// </remarks>
public sealed record GraphTimeRange(GraphTimeRangePreset Preset, DateTime? CustomFrom = null, DateTime? CustomTo = null)
{
    public static readonly GraphTimeRange LastHour = new(GraphTimeRangePreset.Hour);
    public static readonly GraphTimeRange LastDay = new(GraphTimeRangePreset.Day);
    public static readonly GraphTimeRange LastWeek = new(GraphTimeRangePreset.Week);
    public static readonly GraphTimeRange LastMonth = new(GraphTimeRangePreset.Month);
    public static readonly GraphTimeRange LastYear = new(GraphTimeRangePreset.Year);

    /// <summary>
    /// The shortest window navigation produces: two LibreNMS five-minute
    /// polls, so a zoomed graph still draws a line rather than a dot.
    /// </summary>
    public static TimeSpan MinimumDuration { get; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The longest window navigation produces: about the 1,440 daily averages
    /// LibreNMS's default RRD files keep, beyond which a graph is empty.
    /// </summary>
    public static TimeSpan MaximumDuration { get; } = TimeSpan.FromDays(1440);

    /// <summary>
    /// A custom range. A <see cref="DateTimeKind.Local"/> time is converted
    /// with the host's zone; an unspecified one is read as UTC, as before #152.
    /// Both are cut to whole seconds, as LibreNMS reads them, so the same
    /// interval is the same cache key however it was made.
    /// </summary>
    public static GraphTimeRange Custom(DateTime from, DateTime to)
        => new(GraphTimeRangePreset.Custom, WholeSeconds(new DateTimeOffset(AsUtc(from))).UtcDateTime, WholeSeconds(new DateTimeOffset(AsUtc(to))).UtcDateTime);

    /// <summary>A fixed interval between two instants, held in UTC (#152).</summary>
    /// <exception cref="ArgumentException"><paramref name="to"/> isn't a whole second or more after <paramref name="from"/>.</exception>
    public static GraphTimeRange Between(DateTimeOffset from, DateTimeOffset to)
    {
        // Checked after cutting to whole seconds, so it can't become an empty window.
        var start = WholeSeconds(from);
        var end = WholeSeconds(to);
        if (end <= start)
        {
            throw new ArgumentException("A graph window must end at least a second after it starts.", nameof(to));
        }

        return new(GraphTimeRangePreset.Custom, start.UtcDateTime, end.UtcDateTime);
    }

    /// <summary>
    /// A fixed interval from wall-clock times in <paramref name="zone"/>, as a
    /// person picks them. A time skipped by a daylight-saving change moves on
    /// by the gap; a time that happens twice takes its first occurrence, so
    /// two picks in the repeated hour keep their order.
    /// </summary>
    public static GraphTimeRange FromLocal(DateTime from, DateTime to, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        return Between(Instant(from, zone), Instant(to, zone));
    }

    /// <summary>True for a fixed interval: a custom range with both ends.</summary>
    public bool IsFixed => Preset == GraphTimeRangePreset.Custom && CustomFrom is not null && CustomTo is not null;

    /// <summary>The start of a fixed interval, or null for a preset.</summary>
    public DateTimeOffset? Start => IsFixed ? new DateTimeOffset(AsUtc(CustomFrom!.Value)) : null;

    /// <summary>The end of a fixed interval, or null for a preset.</summary>
    public DateTimeOffset? End => IsFixed ? new DateTimeOffset(AsUtc(CustomTo!.Value)) : null;

    /// <summary>The length of a fixed interval, or null for a preset.</summary>
    public TimeSpan? Duration => IsFixed ? End - Start : null;

    /// <summary>
    /// The fixed interval this range shows at <paramref name="now"/>: a preset
    /// ends at <paramref name="now"/> (to the second) and goes back by its
    /// length, a month or year by the calendar in UTC. A custom range missing
    /// an end takes the same defaults as <see cref="ToFromParameter"/>.
    /// Call it once per view, so later steps all start from the same end.
    /// </summary>
    public GraphTimeRange Resolve(DateTimeOffset now)
    {
        if (IsFixed)
        {
            return Between(Start!.Value, End!.Value);
        }

        var end = WholeSeconds(now).ToUniversalTime();
        if (Preset == GraphTimeRangePreset.Custom)
        {
            var to = CustomTo is { } customTo ? new DateTimeOffset(AsUtc(customTo)) : end;
            // A day before now, not before the end, as ToFromParameter sends it.
            var from = CustomFrom is { } customFrom ? new DateTimeOffset(AsUtc(customFrom)) : end.AddDays(-1);
            return Between(from, to);
        }

        var start = Preset switch
        {
            GraphTimeRangePreset.Hour => end.AddHours(-1),
            GraphTimeRangePreset.Week => end.AddDays(-7),
            GraphTimeRangePreset.Month => end.AddMonths(-1),
            GraphTimeRangePreset.Year => end.AddYears(-1),
            _ => end.AddDays(-1),
        };
        return Between(start, end);
    }

    /// <summary>
    /// The window <paramref name="intervals"/> whole lengths later (negative:
    /// earlier), for previous and next. It never ends after
    /// <paramref name="now"/>.
    /// </summary>
    public GraphTimeRange Step(int intervals, DateTimeOffset now) => Pan(intervals, now);

    /// <summary>
    /// The window moved by <paramref name="fraction"/> of its length, for a
    /// drag: positive moves later. It never ends after <paramref name="now"/>.
    /// </summary>
    public GraphTimeRange Pan(double fraction, DateTimeOffset now)
    {
        var fixedRange = Resolve(now);
        var start = fixedRange.Start!.Value;
        var length = fixedRange.Duration!.Value;

        // In seconds and bounded, so a wild drag can't overflow before Within clamps it.
        var shift = TimeSpan.FromSeconds(double.IsFinite(fraction) ? Math.Clamp(length.TotalSeconds * fraction, -MaxShift.TotalSeconds, MaxShift.TotalSeconds) : 0);
        return Within(start + shift, start + shift + length, now);
    }

    /// <summary>
    /// The window scaled by <paramref name="factor"/> around the point
    /// <paramref name="anchor"/> of the way along it (0 the start, 1 the end),
    /// for a wheel or pinch: below 1 zooms in. The anchor stays where it is
    /// unless a bound moves the window.
    /// </summary>
    public GraphTimeRange Zoom(double factor, double anchor, DateTimeOffset now)
    {
        if (!double.IsFinite(factor) || factor <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(factor), factor, "A zoom factor must be a positive number.");
        }

        anchor = double.IsFinite(anchor) ? Math.Clamp(anchor, 0, 1) : 0.5;
        var fixedRange = Resolve(now);
        var length = fixedRange.Duration!.Value;
        var pivot = fixedRange.Start!.Value + length * anchor;
        // In seconds and bounded first, so a huge factor gives the maximum rather than overflowing.
        var scaled = Clamp(TimeSpan.FromSeconds(Math.Min(length.TotalSeconds * factor, MaximumDuration.TotalSeconds)));
        return Within(pivot - scaled * anchor, pivot + scaled * (1 - anchor), now);
    }

    /// <summary>
    /// A fixed interval from <paramref name="from"/> to <paramref name="to"/>,
    /// in either order, kept within bounds, for a selection zoom: at least
    /// <see cref="MinimumDuration"/> (widened about its middle), at most
    /// <see cref="MaximumDuration"/>, and ending no later than
    /// <paramref name="now"/>.
    /// </summary>
    public static GraphTimeRange Within(DateTimeOffset from, DateTimeOffset to, DateTimeOffset now)
    {
        if (to < from)
        {
            (from, to) = (to, from);
        }

        // Whole seconds throughout, so a pan keeps the window's exact length.
        var length = Clamp(TimeSpan.FromSeconds(Math.Round((to - from).TotalSeconds)));
        var start = WholeSeconds(from + (to - from) / 2 - length / 2);
        var end = start + length;
        var latest = WholeSeconds(now);
        if (end > latest)
        {
            end = latest;
            start = end - length;
        }

        return Between(start, end);
    }

    /// <summary>
    /// The interval of the same length just before this one, which LibreNMS
    /// draws for <c>previous=yes</c>: it starts its length before this
    /// one starts and ends where this one starts.
    /// </summary>
    public GraphTimeRange Preceding(DateTimeOffset now)
    {
        var fixedRange = Resolve(now);
        return Between(fixedRange.Start!.Value - fixedRange.Duration!.Value, fixedRange.Start!.Value);
    }

    /// <summary>
    /// The graph endpoint's "from" query value - LibreNMS/RRDtool's own
    /// relative-time shorthand for a preset (confirmed live: "-1week" is
    /// honoured and changes the rendered range), or a Unix timestamp for a
    /// custom range.
    /// </summary>
    public string ToFromParameter() => Preset switch
    {
        GraphTimeRangePreset.Hour => "-1hour",
        GraphTimeRangePreset.Day => "-1day",
        GraphTimeRangePreset.Week => "-1week",
        GraphTimeRangePreset.Month => "-1month",
        GraphTimeRangePreset.Year => "-1year",
        GraphTimeRangePreset.Custom => ToUnixSeconds(CustomFrom ?? DateTime.UtcNow.AddDays(-1)),
        _ => "-1day",
    };

    /// <summary>The "to" query value - omitted for a preset (the server defaults to "now"), a Unix timestamp for a custom range.</summary>
    public string? ToToParameter() => Preset == GraphTimeRangePreset.Custom
        ? ToUnixSeconds(CustomTo ?? DateTime.UtcNow)
        : null;

    private static string ToUnixSeconds(DateTime value) =>
        new DateTimeOffset(AsUtc(value)).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);

    // Unspecified stays UTC, as callers before #152 relied on.
    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Utc => value,
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    // Far enough to reach any graph LibreNMS keeps, near enough never to overflow.
    private static readonly TimeSpan MaxShift = TimeSpan.FromDays(36_525);

    // LibreNMS takes whole seconds, so equal requests make equal cache keys.
    private static DateTimeOffset WholeSeconds(DateTimeOffset value) => value.AddTicks(-(value.Ticks % TimeSpan.TicksPerSecond));

    private static TimeSpan Clamp(TimeSpan length)
        => length < MinimumDuration ? MinimumDuration : length > MaximumDuration ? MaximumDuration : length;

    private static DateTimeOffset Instant(DateTime wallClock, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
        {
            // The clocks went forward over this time: move on by the gap.
            var before = zone.GetUtcOffset(local.AddHours(-12));
            var after = zone.GetUtcOffset(local.AddHours(12));
            local = local + (after - before);
        }

        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }
}
