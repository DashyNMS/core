using System.Text.Json.Serialization;

namespace DesktopNMS.Core.Models;

/// <summary>
/// One of a port's discard counters as LibreNMS last polled it (#159): the
/// running total, how far it rose since the poll before, and LibreNMS's rate.
/// Each part is null when it isn't known, so an app can tell "not reported"
/// from a real zero - no discards - which is the reading that matters most.
/// </summary>
/// <param name="Total">The interface's counter (ifInDiscards or ifOutDiscards), up to 2^64 - 1.</param>
/// <param name="Change">How much it rose between the last two polls. Null after a reset, or before a second poll.</param>
/// <param name="PerSecond">
/// LibreNMS's rate over that poll. LibreNMS stores it as a whole number, so a
/// slow trickle reads 0/s while <paramref name="Change"/> still shows it.
/// </param>
public sealed record PortCounter(ulong? Total, ulong? Change, double? PerSecond)
{
    /// <summary>A counter LibreNMS doesn't report for this port.</summary>
    public static PortCounter Unreported { get; } = new(null, null, null);

    /// <summary>
    /// The counter went backwards between polls - the switch restarted or the
    /// counter was cleared or wrapped. LibreNMS then stores a change and rate
    /// of zero, which would read as "no discards", so both are left unknown.
    /// </summary>
    public bool WasReset { get; init; }

    /// <summary>Whether LibreNMS has a total for this counter at all.</summary>
    public bool IsReported => Total is not null;

    /// <summary>It rose since the poll before: discards are happening now, not just at some point since boot.</summary>
    public bool Increased => Change > 0;

    /// <summary>
    /// Reads a <c>ports_statistics</c> counter. The change comes from the two
    /// totals when both are known - exact at any size, where LibreNMS's own
    /// delta passes through PHP's signed integers - and from its delta otherwise.
    /// </summary>
    internal static PortCounter From(ulong? total, ulong? previous, long? delta, double? rate)
    {
        if (total is null)
        {
            return Unreported;
        }

        if (previous is { } before && total < before)
        {
            return new PortCounter(total, null, null) { WasReset = true };
        }

        var change = previous is { } prior ? total - prior
            : delta is >= 0 ? (ulong)delta.Value
            : null;
        var perSecond = rate is { } r && double.IsFinite(r) && r >= 0 ? r : (double?)null;
        return new PortCounter(total, change, perSecond);
    }
}

/// <summary>
/// A port's inbound and outbound discards (#159): packets the interface
/// dropped though they had no errors, usually because a queue or buffer was
/// full. Read for one port at a time, when it's opened, never with port lists.
/// </summary>
public sealed record PortDiscards(PortCounter In, PortCounter Out)
{
    /// <summary>
    /// Neither direction is reported: LibreNMS hasn't polled the port's
    /// statistics yet, or is older than the route that returns them.
    /// </summary>
    public static PortDiscards Unreported { get; } = new(PortCounter.Unreported, PortCounter.Unreported);

    /// <summary>Whether either direction has a reading.</summary>
    public bool IsReported => In.IsReported || Out.IsReported;
}

/// <summary>A port row as <c>ports/{id}?with=statistics</c> returns it - only the part Core reads.</summary>
internal sealed class PortWithStatistics
{
    /// <summary>
    /// LibreNMS's <c>statistics</c> relationship: a list with the port's one
    /// <c>ports_statistics</c> row, empty before it's polled, and missing on a
    /// server whose route doesn't accept <c>with=statistics</c>.
    /// </summary>
    [JsonPropertyName("statistics")]
    public List<PortStatisticsRow>? Statistics { get; set; }
}

/// <summary>The discard columns of a <c>ports_statistics</c> row; the others aren't read.</summary>
internal sealed class PortStatisticsRow
{
    [JsonPropertyName("ifInDiscards")]
    public ulong? IfInDiscards { get; set; }

    [JsonPropertyName("ifInDiscards_prev")]
    public ulong? IfInDiscardsPrev { get; set; }

    [JsonPropertyName("ifInDiscards_delta")]
    public long? IfInDiscardsDelta { get; set; }

    [JsonPropertyName("ifInDiscards_rate")]
    public double? IfInDiscardsRate { get; set; }

    [JsonPropertyName("ifOutDiscards")]
    public ulong? IfOutDiscards { get; set; }

    [JsonPropertyName("ifOutDiscards_prev")]
    public ulong? IfOutDiscardsPrev { get; set; }

    [JsonPropertyName("ifOutDiscards_delta")]
    public long? IfOutDiscardsDelta { get; set; }

    [JsonPropertyName("ifOutDiscards_rate")]
    public double? IfOutDiscardsRate { get; set; }

    public PortDiscards ToDiscards() => new(
        PortCounter.From(IfInDiscards, IfInDiscardsPrev, IfInDiscardsDelta, IfInDiscardsRate),
        PortCounter.From(IfOutDiscards, IfOutDiscardsPrev, IfOutDiscardsDelta, IfOutDiscardsRate));
}
