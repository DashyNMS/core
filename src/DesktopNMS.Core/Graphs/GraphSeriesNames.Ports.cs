namespace DesktopNMS.Core.Graphs;

public static partial class GraphSeriesNames
{
    /// <summary>The port graph of a port's Power over Ethernet draw (#159), when the switch reports it per port.</summary>
    public const string PortPoeGraph = "port_poe";

    /// <summary>
    /// The port graphs, read by hand from LibreNMS's
    /// includes/html/graphs/port/*.inc.php (at <see cref="LibreNmsCommit"/>)
    /// and the templates they use, and from app/Graphs/Port in 26.12.0, which
    /// redrew errors and PoE - not generated, there being only a few.
    /// </summary>
    private static readonly Dictionary<string, Definition> Ports = new(StringComparer.Ordinal)
    {
        // bits.inc.php → generic_data.inc.php: the In and Out lines. A
        // "Highest" rule (rrdgraph_real_percentile) or a prediction (a range
        // into the future) adds an entry this can't name - LibreNMS's legend stays.
        ["port_bits"] = new([new("In", "#608720"), new("Out", "#606090")], LegendInOrder: true),

        // upkts.inc.php → generic_duplex.inc.php: its own line colours.
        ["port_upkts"] = new([new("In", "#330033"), new("Out", "#FF6600")], LegendInOrder: true),

        // nupkts.inc.php → generic_multi_seperated.inc.php: each one's In area, then its Out.
        ["port_nupkts"] = new([new("Broadcast in", "#085F63"), new("Broadcast out", "#49BEB7"), new("Multicast in", "#FACF5A"), new("Multicast out", "#FF5959")], LegendInOrder: true),

        // errors.inc.php → generic_multi_seperated.inc.php lists errors in and
        // out, then discards; 26.12's ErrorsGraph lists both inbound, then both
        // outbound. The colours are the same in both, so they name the series.
        ["port_errors"] = new([new("Errors in", "#FF3300"), new("Errors out", "#FF6633"), new("Discards in", "#805080"), new("Discards out", "#C0A060")], LegendInOrder: false),

        // Watts, as LibreNMS scales the milliwatts its RRD keeps. Before 26.12,
        // poe.inc.php drew consumption, available, allocated and peak in the
        // "mixed" palette; 26.12's PoeGraph draws consumption (Used), peak
        // (HighWarning), allocated (the "blues" palette) and available (Total).
        // The first colour is the same; the others differ, so either names them.
        [PortPoeGraph] = new(
        [
            new("Consumption", "#CC0000"),
            new("Peak", "#FFA420"),
            new("Allocated", "#A9A9F2"),
            new("Available", "#708090"),
            new("Available", "#008C00"),
            new("Allocated", "#4096EE"),
            new("Peak", "#73880A"),
        ], LegendInOrder: false),
    };
}
