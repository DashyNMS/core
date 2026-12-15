using DesktopNMS.Core.Alerting;
using DesktopNMS.Core.Configuration;
using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Graphs;

/// <summary>Where a graph event came from. Each is read, and can fail or be cut short, on its own.</summary>
public enum GraphEventSource
{
    EventLog,
    AlertLog,
    Outages,
    Graylog,
    Unimus,
}

/// <summary>What kind of thing a graph event is, for choosing which to show.</summary>
public enum GraphEventCategory
{
    /// <summary>The device going down or coming back: an outage, or an up/down event log entry.</summary>
    Availability,

    /// <summary>LibreNMS saw the device's uptime go back.</summary>
    Reboot,

    /// <summary>A port changed. <see cref="GraphEvent.PortId"/> says which when LibreNMS recorded it.</summary>
    Interface,

    /// <summary>A sensor was added, changed or given new limits.</summary>
    Sensor,

    /// <summary>An alert was raised, gained or lost a fault, or got worse or better.</summary>
    Alert,

    /// <summary>An alert recovered.</summary>
    Recovery,

    /// <summary>An alert was acknowledged.</summary>
    Acknowledgement,

    /// <summary>Unimus saw a new configuration replace an earlier one.</summary>
    ConfigChange,

    /// <summary>Unimus's first known backup, or one whose predecessor wasn't read: a backup time, not a confirmed change.</summary>
    ConfigBackup,

    /// <summary>A Graylog message.</summary>
    Log,

    /// <summary>Any other event log entry.</summary>
    Other,
}

/// <summary>A graph event's severity, on LibreNMS's event log scale.</summary>
public enum GraphEventSeverity
{
    Unknown,
    Ok,
    Info,
    Notice,
    Warning,
    Critical,
}

/// <summary>One thing that happened to a device, to mark on its graph.</summary>
/// <remarks>
/// Every text field holds what the source said, so it's device data rather
/// than ours: show it as such. Raw configuration never appears here; a
/// config change carries only the backups' IDs, so an app opens the diff
/// itself, subject to its own privacy settings.
/// </remarks>
public sealed record GraphEvent
{
    /// <summary>
    /// Stable across reads of the same source: "eventlog:123", "alertlog:45",
    /// "outage:1760000000:down", "graylog:&lt;message id&gt;" or "unimus:67". A
    /// Graylog message without an ID gets "graylog:~" and a hash of its time,
    /// source and text, so identical messages in the same second share one.
    /// </summary>
    public required string Id { get; init; }

    public required GraphEventSource Source { get; init; }

    public required GraphEventCategory Category { get; init; }

    /// <summary>When it happened, in UTC, whatever zone the source keeps time in.</summary>
    public required DateTime Time { get; init; }

    public GraphEventSeverity Severity { get; init; }

    /// <summary>The event log's or Graylog's message.</summary>
    public string? Message { get; init; }

    /// <summary>The event log's own type ("interface", "reboot", ...), as LibreNMS gave it.</summary>
    public string? EventType { get; init; }

    /// <summary>The user an event log entry names, when one made the change.</summary>
    public string? User { get; init; }

    /// <summary>
    /// The port an interface event is about. Set only from the port reference
    /// LibreNMS stores with an "interface" entry, never guessed from the message.
    /// </summary>
    public int? PortId { get; init; }

    /// <summary>The alert rule, for an alert log event.</summary>
    public int? RuleId { get; init; }

    /// <summary>The rule's name, when the rules could be read.</summary>
    public string? RuleName { get; init; }

    /// <summary>What the alert log row meant for its alert.</summary>
    public AlertLogChange? AlertChange { get; init; }

    /// <summary>For an outage, how long the device was down; null while it still is.</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>For a Unimus event, the backup that began here.</summary>
    public int? UnimusBackupId { get; init; }

    /// <summary>For a confirmed config change, the backup it replaced - with <see cref="UnimusBackupId"/>, what to diff.</summary>
    public int? PreviousUnimusBackupId { get; init; }
}

/// <summary>How a source answered.</summary>
public enum GraphEventSourceState
{
    /// <summary>Every event in the window was read.</summary>
    Complete,

    /// <summary>Some were read; <see cref="GraphEventSourceResult.Gap"/> says why not all.</summary>
    Partial,

    /// <summary>The source refused this account.</summary>
    Denied,

    /// <summary>The source couldn't be read; <see cref="GraphEventSourceResult.Error"/> says why.</summary>
    Failed,

    /// <summary>The integration isn't set up.</summary>
    NotConfigured,

    /// <summary>The app turned this source off (<see cref="GraphEventOptions.IncludeConfigChanges"/>).</summary>
    TurnedOff,

    /// <summary>The integration can't identify this device: Unimus has no device matching it, or there is no name or address to search Graylog for.</summary>
    DeviceNotFound,

    /// <summary>Several Unimus devices match this one, so none is used.</summary>
    AmbiguousDevice,
}

/// <summary>Why a source's events stop short of the whole window.</summary>
public enum GraphEventGap
{
    /// <summary>The bound on log entries read was reached.</summary>
    ReadLimit,

    /// <summary>Reading took longer than the budget allows.</summary>
    TimeLimit,

    /// <summary>A later page failed after earlier ones were read.</summary>
    SourceFailed,

    /// <summary>The log can't be read back from a time, and its newest entries didn't reach back far enough.</summary>
    DepthLimit,

    /// <summary>Graylog had more messages than are read; these are the window's newest.</summary>
    NewestSample,

    /// <summary>Graylog had more messages than are read, and the newest are too far back to page to; these are the oldest.</summary>
    OldestSample,

    /// <summary>The bounded backup search didn't reach the version before the window.</summary>
    BackupSearchLimit,
}

/// <summary>One source's events for a window, and how much of the window they cover.</summary>
public sealed record GraphEventSourceResult(GraphEventSource Source, GraphEventSourceState State, IReadOnlyList<GraphEvent> Events)
{
    /// <summary>Why a <see cref="GraphEventSourceState.Partial"/> result stops short.</summary>
    public GraphEventGap? Gap { get; init; }

    /// <summary>For a log cut short, the UTC time it's complete from; events before it may be missing.</summary>
    public DateTime? CoveredSince { get; init; }

    /// <summary>For Graylog, how many messages the window holds, read or not.</summary>
    public long? Total { get; init; }

    /// <summary>The failure behind <see cref="GraphEventSourceState.Denied"/>, <see cref="GraphEventSourceState.Failed"/> or a <see cref="GraphEventGap.SourceFailed"/> gap.</summary>
    public Exception? Error { get; init; }

    /// <summary>Whether this source had anything to say (not off, unset or unmatched).</summary>
    public bool WasRead => State is GraphEventSourceState.Complete or GraphEventSourceState.Partial;

    internal static GraphEventSourceResult Empty(GraphEventSource source, GraphEventSourceState state, Exception? error = null)
        => new(source, state, []) { Error = error };
}

/// <summary>The device and UTC window to read events for.</summary>
/// <remarks>
/// Results carry their request, so an app that has moved to another device or
/// window can recognise a late reply and drop it. A reader serves one
/// connection, and a request names a device only by its ID there, so on
/// switching connection cancel the old reads and drop their batches.
/// </remarks>
public sealed record GraphEventRequest
{
    public GraphEventRequest(Device device, DateTime startUtc, DateTime endUtc)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (startUtc.Kind == DateTimeKind.Local || endUtc.Kind == DateTimeKind.Local)
        {
            throw new ArgumentException("The window is in UTC.");
        }

        if (endUtc <= startUtc)
        {
            throw new ArgumentException("The window must end after it starts.", nameof(endUtc));
        }

        Device = device;
        StartUtc = DateTime.SpecifyKind(startUtc, DateTimeKind.Utc);
        EndUtc = DateTime.SpecifyKind(endUtc, DateTimeKind.Utc);
    }

    public Device Device { get; }

    public DateTime StartUtc { get; }

    public DateTime EndUtc { get; }

    /// <summary>The window a graph shows at <paramref name="now"/>, resolved once as the graph's own request is.</summary>
    public static GraphEventRequest For(Device device, GraphTimeRange range, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(range);
        var fixedRange = range.Resolve(now);
        return new GraphEventRequest(device, fixedRange.Start!.Value.UtcDateTime, fixedRange.End!.Value.UtcDateTime);
    }

    public bool Contains(DateTime utc) => utc >= StartUtc && utc <= EndUtc;

    /// <summary>The same device by ID and the same window: a refreshed device list doesn't make a reply late.</summary>
    public bool Equals(GraphEventRequest? other)
        => other is not null && other.Device.DeviceId == Device.DeviceId && other.StartUtc == StartUtc && other.EndUtc == EndUtc;

    public override int GetHashCode() => HashCode.Combine(Device.DeviceId, StartUtc, EndUtc);
}

/// <summary>Several sources' events for one request, merged oldest first.</summary>
public sealed record GraphEventBatch
{
    public GraphEventBatch(GraphEventRequest request, IReadOnlyList<GraphEventSourceResult> sources)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(sources);
        Request = request;
        Sources = sources;
        Events = sources
            .SelectMany(s => s.Events)
            .DistinctBy(e => e.Id)
            .OrderBy(e => e.Time)
            .ThenBy(e => e.Id, StringComparer.Ordinal)
            .ToList();
    }

    public GraphEventRequest Request { get; }

    public IReadOnlyList<GraphEventSourceResult> Sources { get; }

    /// <summary>Every source's events, each once, oldest first.</summary>
    public IReadOnlyList<GraphEvent> Events { get; }

    /// <summary>Whether every source that was read covers the whole window.</summary>
    public bool IsComplete => Sources.All(s => s.State is not (GraphEventSourceState.Partial or GraphEventSourceState.Failed or GraphEventSourceState.Denied));

    /// <summary>
    /// This batch with <paramref name="other"/>'s sources added, replacing any
    /// it already has - how an app shows LibreNMS's events first and adds
    /// Graylog's and Unimus's as they arrive.
    /// </summary>
    /// <exception cref="ArgumentException">The batches answer different requests.</exception>
    public GraphEventBatch With(GraphEventBatch other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (!Equals(other.Request, Request))
        {
            throw new ArgumentException("The batches answer different requests.", nameof(other));
        }

        var replaced = other.Sources.Select(s => s.Source).ToHashSet();
        return new GraphEventBatch(Request, Sources.Where(s => !replaced.Contains(s.Source)).Concat(other.Sources).ToList());
    }
}

/// <summary>How to read a connection's events, from its settings.</summary>
public sealed record GraphEventOptions
{
    /// <summary>The connection's "server stores timestamps in UTC" setting.</summary>
    public bool ServerTimestampsAreUtc { get; init; } = true;

    /// <summary>The Graylog field matched against the device's addresses.</summary>
    public string GraylogQueryField { get; init; } = GraylogSettings.DefaultQueryField;

    /// <summary>Match every address on the device in Graylog, not just its names and primary address.</summary>
    public bool GraylogMatchAnyAddress { get; init; }

    /// <summary>The highest syslog level (0-7) read from Graylog; null or 7 for every level.</summary>
    public int? GraylogMaxLevel { get; init; }

    /// <summary>How many Graylog messages to read for a window; the rest are counted.</summary>
    public int GraylogMessages { get; init; } = Graylog.GraylogWindowSearch.PageSize;

    /// <summary>LibreNMS's discovery domain, for matching a device to Unimus by hostname.</summary>
    public string? UnimusMyDomain { get; init; }

    /// <summary>Whether to read Unimus at all. An app whose privacy settings keep configuration out turns this off.</summary>
    public bool IncludeConfigChanges { get; init; } = true;

    /// <summary>The options a desktop or mobile connection's settings give.</summary>
    public static GraphEventOptions FromSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new GraphEventOptions
        {
            ServerTimestampsAreUtc = settings.ServerTimestampsAreUtc,
            GraylogQueryField = string.IsNullOrWhiteSpace(settings.Graylog?.QueryField) ? GraylogSettings.DefaultQueryField : settings.Graylog.QueryField,
            GraylogMatchAnyAddress = settings.Graylog?.MatchAnyAddress ?? false,
            GraylogMaxLevel = settings.Graylog?.DeviceLogLevel,
            UnimusMyDomain = settings.Unimus?.MyDomain,
        };
    }
}
