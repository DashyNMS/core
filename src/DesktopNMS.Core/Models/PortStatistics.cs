using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopNMS.Core.Models;

/// <summary>
/// One of a port's counters as LibreNMS last polled it (#159): the running
/// total, how far it rose since the poll before, and LibreNMS's rate. Each
/// part is null when it isn't known, so an app can tell "not reported" from a
/// real zero - no discards, say - which is the reading that matters most.
/// </summary>
/// <param name="Total">The interface's counter (ifInDiscards, ifOutBroadcastPkts, ...), up to 2^64 - 1.</param>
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
    /// of zero, which would read as "nothing happened", so both are left unknown.
    /// </summary>
    public bool WasReset { get; init; }

    /// <summary>Whether LibreNMS has a total for this counter at all.</summary>
    public bool IsReported => Total is not null;

    /// <summary>It rose since the poll before: it's happening now, not just at some point since boot.</summary>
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

/// <summary>One of a port's counters both ways: inbound and outbound (#159, #174).</summary>
public sealed record PortCounters(PortCounter In, PortCounter Out)
{
    /// <summary>
    /// Neither direction is reported: LibreNMS hasn't polled the port's
    /// statistics yet, or is older than the route that returns them.
    /// </summary>
    public static PortCounters Unreported { get; } = new(PortCounter.Unreported, PortCounter.Unreported);

    /// <summary>Whether either direction has a reading.</summary>
    public bool IsReported => In.IsReported || Out.IsReported;
}

/// <summary>
/// One port as LibreNMS last polled it, read for that port alone when it's
/// opened, never with port lists (#174): the port's row, with its traffic,
/// unicast and error rates, and the counters LibreNMS keeps beside it.
/// </summary>
/// <param name="Port">The port's own row, every column.</param>
/// <param name="Discards">Packets the interface dropped though they had no errors, usually because a queue or buffer was full.</param>
/// <param name="Broadcast">Broadcast packets (ifIn/OutBroadcastPkts).</param>
/// <param name="Multicast">Multicast packets (ifIn/OutMulticastPkts).</param>
public sealed record PortStatistics(Port Port, PortCounters Discards, PortCounters Broadcast, PortCounters Multicast)
{
    /// <summary>
    /// The port's row without its counters: before LibreNMS has polled them,
    /// on a server that doesn't send them, or from an implementation that
    /// doesn't read them.
    /// </summary>
    public static PortStatistics Unreported(Port port) => new(port, PortCounters.Unreported, PortCounters.Unreported, PortCounters.Unreported);

    /// <summary>Whether any of the counters has a reading.</summary>
    public bool IsReported => Discards.IsReported || Broadcast.IsReported || Multicast.IsReported;
}

/// <summary>
/// A port row as <c>ports/{id}?with=statistics</c> returns it, read once into
/// both the port's own columns and its <c>statistics</c> relationship, which
/// <see cref="Models.Port"/> doesn't model.
/// </summary>
[JsonConverter(typeof(PortRowWithStatisticsConverter))]
internal sealed record PortRowWithStatistics(Port Port, PortStatisticsRow? Statistics);

/// <summary>Reads a <see cref="PortRowWithStatistics"/>; Core never writes one.</summary>
internal sealed class PortRowWithStatisticsConverter : JsonConverter<PortRowWithStatistics>
{
    public override PortRowWithStatistics Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var row = JsonDocument.ParseValue(ref reader);
        var port = row.RootElement.Deserialize<Port>(options) ?? throw new JsonException("Expected a port row.");
        return new PortRowWithStatistics(port, row.RootElement.Deserialize<PortWithStatistics>(options)?.Statistics?.FirstOrDefault());
    }

    public override void Write(Utf8JsonWriter writer, PortRowWithStatistics value, JsonSerializerOptions options)
        => throw new NotSupportedException();
}

/// <summary>A port row's <c>statistics</c> relationship - the part <see cref="Port"/> doesn't read.</summary>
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

/// <summary>The columns of a <c>ports_statistics</c> row that Core reads.</summary>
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

    [JsonPropertyName("ifInBroadcastPkts")]
    public ulong? IfInBroadcastPkts { get; set; }

    [JsonPropertyName("ifInBroadcastPkts_prev")]
    public ulong? IfInBroadcastPktsPrev { get; set; }

    [JsonPropertyName("ifInBroadcastPkts_delta")]
    public long? IfInBroadcastPktsDelta { get; set; }

    [JsonPropertyName("ifInBroadcastPkts_rate")]
    public double? IfInBroadcastPktsRate { get; set; }

    [JsonPropertyName("ifOutBroadcastPkts")]
    public ulong? IfOutBroadcastPkts { get; set; }

    [JsonPropertyName("ifOutBroadcastPkts_prev")]
    public ulong? IfOutBroadcastPktsPrev { get; set; }

    [JsonPropertyName("ifOutBroadcastPkts_delta")]
    public long? IfOutBroadcastPktsDelta { get; set; }

    [JsonPropertyName("ifOutBroadcastPkts_rate")]
    public double? IfOutBroadcastPktsRate { get; set; }

    [JsonPropertyName("ifInMulticastPkts")]
    public ulong? IfInMulticastPkts { get; set; }

    [JsonPropertyName("ifInMulticastPkts_prev")]
    public ulong? IfInMulticastPktsPrev { get; set; }

    [JsonPropertyName("ifInMulticastPkts_delta")]
    public long? IfInMulticastPktsDelta { get; set; }

    [JsonPropertyName("ifInMulticastPkts_rate")]
    public double? IfInMulticastPktsRate { get; set; }

    [JsonPropertyName("ifOutMulticastPkts")]
    public ulong? IfOutMulticastPkts { get; set; }

    [JsonPropertyName("ifOutMulticastPkts_prev")]
    public ulong? IfOutMulticastPktsPrev { get; set; }

    [JsonPropertyName("ifOutMulticastPkts_delta")]
    public long? IfOutMulticastPktsDelta { get; set; }

    [JsonPropertyName("ifOutMulticastPkts_rate")]
    public double? IfOutMulticastPktsRate { get; set; }

    public PortStatistics ToStatistics(Port port) => new(
        port,
        new(PortCounter.From(IfInDiscards, IfInDiscardsPrev, IfInDiscardsDelta, IfInDiscardsRate),
            PortCounter.From(IfOutDiscards, IfOutDiscardsPrev, IfOutDiscardsDelta, IfOutDiscardsRate)),
        new(PortCounter.From(IfInBroadcastPkts, IfInBroadcastPktsPrev, IfInBroadcastPktsDelta, IfInBroadcastPktsRate),
            PortCounter.From(IfOutBroadcastPkts, IfOutBroadcastPktsPrev, IfOutBroadcastPktsDelta, IfOutBroadcastPktsRate)),
        new(PortCounter.From(IfInMulticastPkts, IfInMulticastPktsPrev, IfInMulticastPktsDelta, IfInMulticastPktsRate),
            PortCounter.From(IfOutMulticastPkts, IfOutMulticastPktsPrev, IfOutMulticastPktsDelta, IfOutMulticastPktsRate)));
}
