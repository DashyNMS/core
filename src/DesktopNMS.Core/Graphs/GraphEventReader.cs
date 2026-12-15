using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DesktopNMS.Core.Alerting;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Graylog;
using DesktopNMS.Core.Logs;
using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Graphs;

/// <summary>
/// Reads what happened to a device over a graph's window, for markers on the
/// graph: LibreNMS's event log, alert log and outages (core#156), and the
/// optional Graylog and Unimus integrations (core#157).
/// </summary>
/// <remarks>
/// <para>
/// Each source is read, bounded, and reported on its own: one that fails, is
/// refused or is cut short says so in its <see cref="GraphEventSourceResult"/>
/// and never costs the others their events. LibreNMS, Graylog and Unimus have
/// their own methods so an app can show LibreNMS's events as soon as they
/// arrive and cancel or discard an integration's without losing them.
/// </para>
/// <para>
/// Only the caller's own cancellation is thrown; every other failure is a
/// source's result. Raised on the calling thread, like the rest of Core.
/// </para>
/// <para>
/// Unimus's device list is reused for a minute, so build a new reader when
/// the connection or an integration's settings change.
/// </para>
/// </remarks>
public sealed class GraphEventReader
{
    /// <summary>Unimus backups asked for per page while looking for the version before the window.</summary>
    public const int BackupPageSize = 10;

    /// <summary>Pages of Unimus backups read at most.</summary>
    public const int MaxBackupPages = 20;

    /// <summary>How long Unimus's device list is reused, as the MCP server's directory does.</summary>
    private static readonly TimeSpan UnimusDevicesLifetime = TimeSpan.FromMinutes(1);

    private readonly ILibreNmsClient _client;
    private readonly IGraylogApi? _graylog;
    private readonly IUnimusApi? _unimus;
    private readonly GraphEventOptions _options;
    private readonly TimeProvider _time;
    private readonly LogWindowReader _logs;
    private readonly SemaphoreSlim _unimusGate = new(1, 1);
    private (IReadOnlyList<UnimusDevice> Devices, DateTimeOffset At)? _unimusDevices;

    /// <param name="graylog">The Graylog client, or null when the app has none.</param>
    /// <param name="unimus">The Unimus client, or null when the app has none.</param>
    public GraphEventReader(ILibreNmsClient client, IGraylogApi? graylog, IUnimusApi? unimus, GraphEventOptions options, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        _client = client;
        _graylog = graylog;
        _unimus = unimus;
        _options = options;
        _time = time ?? TimeProvider.System;
        _logs = new LogWindowReader(options.ServerTimestampsAreUtc, _time);
    }

    /// <summary>Every source at once; each still answers for itself.</summary>
    public async Task<GraphEventBatch> ReadAsync(GraphEventRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var libreNms = ReadLibreNmsAsync(request, cancellationToken);
        var graylog = ReadGraylogAsync(request, cancellationToken);
        var unimus = ReadUnimusAsync(request, cancellationToken);
        await Task.WhenAll(libreNms, graylog, unimus).ConfigureAwait(false);
        return libreNms.Result.With(graylog.Result).With(unimus.Result);
    }

    /// <summary>The event log, alert log and outages, as three sources.</summary>
    public async Task<GraphEventBatch> ReadLibreNmsAsync(GraphEventRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var id = request.Device.DeviceId;
        var events = TryAsync(() => _logs.ReadEventLogAsync(_client.Logs, id, request.StartUtc, request.EndUtc, e => InWindow(e.Timestamp, request), cancellationToken), cancellationToken);

        // Every row read, not just the window's: what a change meant depends on those before it.
        var alerts = TryAsync(() => _logs.ReadAlertLogAsync(_client.Logs, id, request.StartUtc, request.EndUtc, keep: null, toNow: false, cancellationToken), cancellationToken);
        var outages = TryAsync(() => _client.Devices.GetOutagesAsync(id, cancellationToken), cancellationToken);
        var rules = TryAsync(() => _client.Rules.ListAsync(cancellationToken), cancellationToken);
        await Task.WhenAll(events, alerts, outages, rules).ConfigureAwait(false);

        // Rule names and severities are a nicety: without them an alert is still "rule 12".
        var ruleById = rules.Result.Value?.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First()) ?? [];

        return new GraphEventBatch(request,
        [
            FromLog(GraphEventSource.EventLog, request, events.Result, read => read.Items.Select(ToEvent).OfType<GraphEvent>()),
            // A fault's history is only known whole when the log ran out before it did.
            FromLog(GraphEventSource.AlertLog, request, alerts.Result, read => AlertEvents(read.Items, read.CoveredSince == DateTime.MinValue, ruleById, request)),
            outages.Result.Error is { } error
                ? GraphEventSourceResult.Empty(GraphEventSource.Outages, StateOf(error), error)
                : new GraphEventSourceResult(GraphEventSource.Outages, GraphEventSourceState.Complete, OutageEvents(outages.Result.Value!, request)),
        ]);
    }

    /// <summary>The device's Graylog messages in the window, the newest read and the rest counted.</summary>
    public async Task<GraphEventBatch> ReadGraylogAsync(GraphEventRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new GraphEventBatch(request, [await GraylogAsync(request, cancellationToken).ConfigureAwait(false)]);
    }

    /// <summary>Configuration versions Unimus saw begin in the window. Unimus's backup list includes each version's content, but only IDs and start times are kept; no event carries configuration.</summary>
    public async Task<GraphEventBatch> ReadUnimusAsync(GraphEventRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new GraphEventBatch(request, [await UnimusAsync(request, cancellationToken).ConfigureAwait(false)]);
    }

    private async Task<GraphEventSourceResult> GraylogAsync(GraphEventRequest request, CancellationToken cancellationToken)
    {
        if (_graylog is not { IsConfigured: true } graylog)
        {
            return GraphEventSourceResult.Empty(GraphEventSource.Graylog, GraphEventSourceState.NotConfigured);
        }

        try
        {
            // A caller asking for every address must not get a silently narrower search.
            var interfaces = _options.GraylogMatchAnyAddress
                ? await _client.Ports.ListIpAddressesAsync(request.Device.DeviceId, cancellationToken).ConfigureAwait(false)
                : null;
            var addresses = GraylogQuery.DeviceAddresses(request.Device, resolvedHostname: null, interfaces);
            if (addresses.Count == 0)
            {
                // With nothing to match, the query would be every device's messages.
                return GraphEventSourceResult.Empty(GraphEventSource.Graylog, GraphEventSourceState.DeviceNotFound);
            }

            var level = _options.GraylogMaxLevel is >= 0 and < 7 ? _options.GraylogMaxLevel : null;
            var query = GraylogQuery.WithMaxLevel(GraylogQuery.BuildSimpleQuery(null, _options.GraylogQueryField, addresses), level);

            var found = await GraylogWindowSearch.SearchAsync(
                graylog, query, filter: null, request.StartUtc, request.EndUtc, _time.GetUtcNow().UtcDateTime,
                pageSize: Math.Max(0, _options.GraylogMessages), cancellationToken: cancellationToken).ConfigureAwait(false);

            var events = found.Messages
                .Select(GraylogEvent)
                .OfType<GraphEvent>()
                .ToList();
            var complete = found.IsComplete && events.Count == found.Messages.Count;
            return new GraphEventSourceResult(GraphEventSource.Graylog, complete ? GraphEventSourceState.Complete : GraphEventSourceState.Partial, events)
            {
                Gap = complete ? null : found.NewestRead ? GraphEventGap.NewestSample : GraphEventGap.OldestSample,
                Total = found.Count,
            };
        }
        catch (Exception ex) when (IsSourceFailure(ex, cancellationToken))
        {
            return GraphEventSourceResult.Empty(GraphEventSource.Graylog, StateOf(ex), ex);
        }
    }

    private async Task<GraphEventSourceResult> UnimusAsync(GraphEventRequest request, CancellationToken cancellationToken)
    {
        if (_unimus is not { IsConfigured: true } unimus)
        {
            return GraphEventSourceResult.Empty(GraphEventSource.Unimus, GraphEventSourceState.NotConfigured);
        }

        if (!_options.IncludeConfigChanges)
        {
            return GraphEventSourceResult.Empty(GraphEventSource.Unimus, GraphEventSourceState.TurnedOff);
        }

        try
        {
            var devices = await UnimusDevicesAsync(unimus, cancellationToken).ConfigureAwait(false);
            var match = UnimusDeviceMatcher.MatchUnique(devices, UnimusAddressCandidates.ForDevice(request.Device, _options.UnimusMyDomain));
            if (match.Device is not { } device)
            {
                return GraphEventSourceResult.Empty(GraphEventSource.Unimus,
                    match.IsAmbiguous ? GraphEventSourceState.AmbiguousDevice : GraphEventSourceState.DeviceNotFound);
            }

            // Unimus's backup list carries each version's content; only the ID and
            // start are kept, so configuration goes no further than this loop.
            var backups = new List<(int Id, DateTime Since)>();
            var ids = new HashSet<int>();
            var readBefore = false;
            var complete = false;
            for (var page = 0; page < MaxBackupPages && !complete; page++)
            {
                var read = await unimus.GetBackupsAsync(device.Id, page, BackupPageSize, cancellationToken).ConfigureAwait(false);
                var added = read.Backups.Where(b => ids.Add(b.Id)).ToList();
                backups.AddRange(added.Where(b => b.ValidSinceUtc is not null).Select(b => (b.Id, b.ValidSinceUtc!.Value)));

                // One version from before the window, so the first one in it has something it replaced.
                readBefore |= added.Any(b => b.ValidSinceUtc is { } began && began < request.StartUtc);
                complete = readBefore
                    || read.Backups.Count < BackupPageSize
                    || (read.TotalPages > 0 && page + 1 >= read.TotalPages);
                if (added.Count == 0)
                {
                    break;
                }
            }

            var newestFirst = backups.OrderByDescending(b => b.Since).ToList();
            var events = new List<GraphEvent>();
            for (var i = 0; i < newestFirst.Count; i++)
            {
                var began = newestFirst[i].Since;
                if (!request.Contains(began))
                {
                    continue;
                }

                // Unimus starts a version only when the configuration differs, so one
                // after a known version is a change; the oldest known is only a backup.
                int? previous = i + 1 < newestFirst.Count ? newestFirst[i + 1].Id : null;
                events.Add(new GraphEvent
                {
                    Id = "unimus:" + newestFirst[i].Id.ToString(CultureInfo.InvariantCulture),
                    Source = GraphEventSource.Unimus,
                    Category = previous is null ? GraphEventCategory.ConfigBackup : GraphEventCategory.ConfigChange,
                    Time = began,
                    Severity = GraphEventSeverity.Notice,
                    UnimusBackupId = newestFirst[i].Id,
                    PreviousUnimusBackupId = previous,
                });
            }

            return new GraphEventSourceResult(GraphEventSource.Unimus, complete ? GraphEventSourceState.Complete : GraphEventSourceState.Partial, events)
            {
                Gap = complete ? null : GraphEventGap.BackupSearchLimit,
            };
        }
        catch (Exception ex) when (IsSourceFailure(ex, cancellationToken))
        {
            return GraphEventSourceResult.Empty(GraphEventSource.Unimus, StateOf(ex), ex);
        }
    }

    private async Task<IReadOnlyList<UnimusDevice>> UnimusDevicesAsync(IUnimusApi unimus, CancellationToken cancellationToken)
    {
        await _unimusGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_unimusDevices is { } cached && _time.GetUtcNow() - cached.At < UnimusDevicesLifetime)
            {
                return cached.Devices;
            }

            var devices = await unimus.ListAllDevicesAsync(cancellationToken).ConfigureAwait(false);
            _unimusDevices = (devices, _time.GetUtcNow());
            return devices;
        }
        finally
        {
            _unimusGate.Release();
        }
    }

    private static GraphEventSourceResult FromLog<T>(
        GraphEventSource source,
        GraphEventRequest request,
        Fetched<LogWindowRead<T>> fetched,
        Func<LogWindowRead<T>, IEnumerable<GraphEvent>> events)
    {
        if (fetched.Error is { } error)
        {
            return GraphEventSourceResult.Empty(source, StateOf(error), error);
        }

        var read = fetched.Value!;
        var list = events(read).ToList();
        if (read.Covers(request.StartUtc))
        {
            return new GraphEventSourceResult(source, GraphEventSourceState.Complete, list);
        }

        return new GraphEventSourceResult(source, GraphEventSourceState.Partial, list)
        {
            Gap = read.Stopped switch
            {
                LogReadStop.ReadLimit => GraphEventGap.ReadLimit,
                LogReadStop.TimeLimit => GraphEventGap.TimeLimit,
                LogReadStop.SourceFailed => GraphEventGap.SourceFailed,
                _ => GraphEventGap.DepthLimit,
            },
            CoveredSince = read.CoveredSince,
            Error = read.Error,
        };
    }

    private GraphEvent? ToEvent(EventLogEntry entry)
    {
        if (_logs.ToUtc(entry.Timestamp) is not { } at)
        {
            return null;
        }

        var type = entry.Type?.Trim().ToLowerInvariant();
        var category = type switch
        {
            "up" or "down" => GraphEventCategory.Availability,
            "reboot" => GraphEventCategory.Reboot,
            "interface" => GraphEventCategory.Interface,
            "sensor" => GraphEventCategory.Sensor,
            _ => GraphEventCategory.Other,
        };

        return new GraphEvent
        {
            Id = "eventlog:" + entry.Id.ToString(CultureInfo.InvariantCulture),
            Source = GraphEventSource.EventLog,
            Category = category,
            Time = at,
            Severity = entry.Severity switch
            {
                1 => GraphEventSeverity.Ok,
                2 => GraphEventSeverity.Info,
                3 => GraphEventSeverity.Notice,
                4 => GraphEventSeverity.Warning,
                5 => GraphEventSeverity.Critical,
                _ => GraphEventSeverity.Unknown,
            },
            Message = entry.Message,
            EventType = entry.Type,
            User = string.IsNullOrWhiteSpace(entry.Username) ? null : entry.Username,
            PortId = category == GraphEventCategory.Interface ? PortReference(entry) : null,
        };
    }

    /// <summary>
    /// The port LibreNMS stored with an interface entry, in the event log's
    /// <c>reference</c> column - the only reliable evidence: other types use the
    /// column for sensors, uptimes and the like.
    /// </summary>
    private static int? PortReference(EventLogEntry entry)
    {
        if (entry.AdditionalData?.TryGetValue("reference", out var reference) != true)
        {
            return null;
        }

        var id = reference.ValueKind switch
        {
            JsonValueKind.Number when reference.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(reference.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => 0,
        };
        return id > 0 ? id : null;
    }

    private IEnumerable<GraphEvent> AlertEvents(IReadOnlyList<AlertLogEntry> entries, bool earlierFaultsKnown, Dictionary<int, AlertRule> rules, GraphEventRequest request)
    {
        var changes = AlertLogChanges.Describe(entries, earlierFaultsKnown);
        foreach (var entry in entries)
        {
            if (_logs.ToUtc(entry.TimeLogged) is not { } at || !request.Contains(at) || !changes.TryGetValue(entry, out var change))
            {
                continue;
            }

            var rule = rules.GetValueOrDefault(entry.RuleId);
            yield return new GraphEvent
            {
                Id = "alertlog:" + entry.Id.ToString(CultureInfo.InvariantCulture),
                Source = GraphEventSource.AlertLog,
                Category = change switch
                {
                    AlertLogChange.Recovered => GraphEventCategory.Recovery,
                    AlertLogChange.Acknowledged => GraphEventCategory.Acknowledgement,
                    _ => GraphEventCategory.Alert,
                },
                Time = at,
                Severity = change is AlertLogChange.Recovered or AlertLogChange.FaultCleared ? GraphEventSeverity.Ok : RuleSeverity(rule?.SeverityText),
                RuleId = entry.RuleId,
                RuleName = string.IsNullOrWhiteSpace(rule?.Name) ? null : rule.Name,
                AlertChange = change,
            };
        }
    }

    /// <summary>An alert rule's severity, as LibreNMS's <c>Severity::fromAlertRule</c> reads it.</summary>
    private static GraphEventSeverity RuleSeverity(string? severity) => severity?.Trim().ToLowerInvariant() switch
    {
        "ok" => GraphEventSeverity.Ok,
        "warning" => GraphEventSeverity.Warning,
        "critical" => GraphEventSeverity.Critical,
        _ => GraphEventSeverity.Unknown,
    };

    private static List<GraphEvent> OutageEvents(IReadOnlyList<DeviceOutage> outages, GraphEventRequest request)
    {
        var events = new List<GraphEvent>();
        foreach (var outage in outages)
        {
            // Outage times are Unix timestamps, so already UTC.
            if (outage.GoingDown?.ToUniversalTime() is not { } down)
            {
                continue;
            }

            var up = outage.UpAgain?.ToUniversalTime();
            var key = "outage:" + new DateTimeOffset(down).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var duration = up - down;
            if (request.Contains(down))
            {
                events.Add(new GraphEvent
                {
                    Id = key + ":down",
                    Source = GraphEventSource.Outages,
                    Category = GraphEventCategory.Availability,
                    Time = down,
                    Severity = GraphEventSeverity.Critical,
                    Duration = duration,
                });
            }

            if (up is { } cameBack && request.Contains(cameBack))
            {
                events.Add(new GraphEvent
                {
                    Id = key + ":up",
                    Source = GraphEventSource.Outages,
                    Category = GraphEventCategory.Availability,
                    Time = cameBack,
                    Severity = GraphEventSeverity.Ok,
                    Duration = duration,
                });
            }
        }

        return events;
    }

    private static GraphEvent? GraylogEvent(GraylogMessage message)
    {
        if (message.Timestamp is not { } at)
        {
            return null;
        }

        var time = at.UtcDateTime;
        return new GraphEvent
        {
            // A message without an ID (an unusual input) gets one from what it says, so it
            // stays the same however many messages arrive after it.
            Id = "graylog:" + (message.Id ?? FallbackId(message, time)),
            Source = GraphEventSource.Graylog,
            Category = GraphEventCategory.Log,
            Time = time,
            Severity = message.Level switch
            {
                >= 0 and <= 3 => GraphEventSeverity.Critical,
                4 => GraphEventSeverity.Warning,
                5 => GraphEventSeverity.Notice,
                6 or 7 => GraphEventSeverity.Info,
                _ => GraphEventSeverity.Unknown,
            },
            Message = message.Text,
        };
    }

    private static string FallbackId(GraylogMessage message, DateTime time)
    {
        var text = string.Join('\n', time.Ticks.ToString(CultureInfo.InvariantCulture), message.Source, message.Text);
        return "~" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }

    private bool InWindow(DateTime? serverTime, GraphEventRequest request)
        => _logs.ToUtc(serverTime) is { } at && request.Contains(at);

    private static GraphEventSourceState StateOf(Exception error) => error switch
    {
        LibreNmsApiException { IsPermissionDenied: true } or LibreNmsApiException { IsAdminOnlyInApi: true } => GraphEventSourceState.Denied,
        GraylogApiException { StatusCode: HttpStatusCode.Forbidden } or UnimusApiException { StatusCode: HttpStatusCode.Forbidden } => GraphEventSourceState.Denied,
        _ => GraphEventSourceState.Failed,
    };

    /// <summary>A source answered with an error or timed out: its own result, not a bug, and not the caller cancelling.</summary>
    private static bool IsSourceFailure(Exception error, CancellationToken cancellationToken) => error switch
    {
        LibreNmsApiException or GraylogApiException or UnimusApiException => true,

        // A server answering with something other than its JSON (an HTML error
        // page with status 200) is that source's failure, not ours.
        JsonException => true,
        OperationCanceledException => !cancellationToken.IsCancellationRequested,
        _ => false,
    };

    private static async Task<Fetched<T>> TryAsync<T>(Func<Task<T>> call, CancellationToken cancellationToken)
    {
        try
        {
            return new Fetched<T>(await call().ConfigureAwait(false), null);
        }
        catch (Exception ex) when (IsSourceFailure(ex, cancellationToken))
        {
            return new Fetched<T>(default, ex);
        }
    }

    private sealed record Fetched<T>(T? Value, Exception? Error);
}
