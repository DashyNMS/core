using System.Globalization;
using System.Text.Json.Serialization;
using DesktopNMS.Core.Json;

namespace DesktopNMS.Core.Models;

/// <summary>
/// One of the server's pollers, from <c>GET pollers</c>. LibreNMS sends its
/// cluster nodes (the dispatcher service and queue workers) when there are any,
/// and otherwise the plain pollers cron runs, so a server only ever answers
/// with one kind. The two share an id and a name and nothing else: what the
/// other kind has is null or empty here, never a made-up zero.
/// </summary>
public sealed class Poller
{
    /// <summary>
    /// LibreNMS's default polling interval, for a poller that doesn't say what
    /// its own is. The API has no route for the server's <c>rrd.step</c>.
    /// </summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(5);

    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("poller_name")]
    public string Name { get; set; } = string.Empty;

    // ------------------------------------------------------------ cluster nodes

    /// <summary>The cluster node's own id; null for a plain poller.</summary>
    [JsonPropertyName("node_id")]
    public string? NodeId { get; set; }

    /// <summary>What runs the node, such as "librenms-service" or "librenms-worker" - not a LibreNMS release.</summary>
    [JsonPropertyName("poller_version")]
    public string? Version { get; set; }

    /// <summary>The ids of the poller groups it serves as LibreNMS keeps them, "0,2" - see <see cref="GroupIds"/>.</summary>
    [JsonPropertyName("poller_groups")]
    [JsonConverter(typeof(LooseStringConverter))]
    public string? Groups { get; set; }

    [JsonPropertyName("last_report")]
    public DateTime? LastReport { get; set; }

    /// <summary>The node that hands out the cluster's maintenance work. False for a plain poller, which has no cluster to be master of.</summary>
    [JsonPropertyName("master")]
    public bool IsMaster { get; set; }

    /// <summary>The node's own polling interval in seconds, when it overrides the server's.</summary>
    [JsonPropertyName("poller_frequency")]
    public int? FrequencySeconds { get; set; }

    /// <summary>What each of the node's jobs did in its last interval. Queue workers share their queues, and have none.</summary>
    [JsonPropertyName("stats")]
    public IReadOnlyList<PollerJob>? Jobs { get; set; }

    // ------------------------------------------------------------ plain pollers

    [JsonPropertyName("last_polled")]
    public DateTime? LastPolled { get; set; }

    /// <summary>How many devices a plain poller's last run polled; null for a cluster node, whose <see cref="PollingJob"/> has it.</summary>
    [JsonPropertyName("devices")]
    public int? Devices { get; set; }

    /// <summary>How long a plain poller's last run took, in seconds.</summary>
    [JsonPropertyName("time_taken")]
    [JsonConverter(typeof(LooseNullableDoubleConverter))]
    public double? TimeTakenSeconds { get; set; }

    // ------------------------------------------------------------ either kind

    [JsonIgnore]
    public bool IsClusterNode => NodeId is not null;

    /// <summary>When LibreNMS last heard from it, whichever kind it is. Pass it through <see cref="ServerTime"/> to show it.</summary>
    [JsonIgnore]
    public DateTime? LastContact => LastReport ?? LastPolled;

    /// <summary>The poller groups a cluster node serves; 0 is LibreNMS's General group. Empty for a plain poller.</summary>
    [JsonIgnore]
    public IReadOnlyList<int> GroupIds => (Groups ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(id => int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : (int?)null)
        .OfType<int>()
        .Distinct()
        .ToList();

    /// <summary>The cluster node's polling itself, as opposed to discovery, services and the rest.</summary>
    [JsonIgnore]
    public PollerJob? PollingJob => Jobs?.FirstOrDefault(job => string.Equals(job.Type, "poller", StringComparison.OrdinalIgnoreCase));

    /// <summary>How often it should be heard from: its own interval, then the one its polling job reports, then <see cref="DefaultInterval"/>.</summary>
    [JsonIgnore]
    public TimeSpan Interval => FrequencySeconds is { } own and > 0 ? TimeSpan.FromSeconds(own)
        : PollingJob is { FrequencySeconds: > 0 } job ? TimeSpan.FromSeconds(job.FrequencySeconds)
        : DefaultInterval;

    /// <summary>
    /// Whether it has been heard from recently enough. It reports once an
    /// interval, so it's given the fifth over that LibreNMS gives a device
    /// before calling it overdue; without it, a healthy poller would look
    /// silent for a moment before each report. One never heard from isn't reporting.
    /// </summary>
    /// <param name="serverTimestampsAreUtc">The Settings option - see <see cref="ServerTime"/>.</param>
    public bool IsReporting(bool serverTimestampsAreUtc)
        => LastContact is { } last && ServerTime.Age(last, serverTimestampsAreUtc) <= Interval * 1.2;
}

/// <summary>One kind of work a cluster node does, and how it went over the last interval.</summary>
public sealed class PollerJob
{
    /// <summary>LibreNMS's name for it: "poller", "discovery", "services", "alerting", "billing" or "ping".</summary>
    [JsonPropertyName("poller_type")]
    public string Type { get; set; } = string.Empty;

    /// <summary>Devices still waiting when it reported.</summary>
    [JsonPropertyName("depth")]
    public int Pending { get; set; }

    /// <summary>Devices worked on in the last interval.</summary>
    [JsonPropertyName("devices")]
    public int Devices { get; set; }

    /// <summary>Seconds its workers spent, added together.</summary>
    [JsonPropertyName("worker_seconds")]
    [JsonConverter(typeof(LooseNullableDoubleConverter))]
    public double? WorkerSeconds { get; set; }

    [JsonPropertyName("workers")]
    public int Workers { get; set; }

    [JsonPropertyName("frequency")]
    public int FrequencySeconds { get; set; }

    /// <summary>
    /// The share of its workers' time it used, 0 to 1 and over when work ran
    /// past the interval - LibreNMS's "worker seconds, consumed / maximum".
    /// Null when it has no workers or interval to measure against.
    /// </summary>
    [JsonIgnore]
    public double? Load => WorkerSeconds is { } used && Workers > 0 && FrequencySeconds > 0
        ? used / ((double)Workers * FrequencySeconds)
        : null;
}

/// <summary>When one device was last polled and how long it took, from <c>GET pollers/log</c>.</summary>
public sealed class DevicePoll
{
    /// <summary>The device's hostname as LibreNMS has it. The log carries no device id, so this is what matches it to a <see cref="Device"/>.</summary>
    [JsonPropertyName("hostname")]
    public string Hostname { get; set; } = string.Empty;

    [JsonPropertyName("display_name")]
    public string? DisplayName { get; set; }

    /// <summary>Null for a device that has never been polled.</summary>
    [JsonPropertyName("last_polled")]
    public DateTime? LastPolled { get; set; }

    /// <summary>In seconds. LibreNMS sends 0 for a device that has never been polled.</summary>
    [JsonPropertyName("last_polled_timetaken")]
    [JsonConverter(typeof(LooseNullableDoubleConverter))]
    public double? TimeTakenSeconds { get; set; }

    /// <summary>The poller group's name, "General" for a device in none.</summary>
    [JsonPropertyName("poller_group")]
    public string PollerGroup { get; set; } = string.Empty;

    [JsonPropertyName("poller_group_id")]
    public int PollerGroupId { get; set; }
}
