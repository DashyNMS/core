using System.Net;
using System.Reflection;
using System.Text.Json;
using DesktopNMS.Core.Alerting;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Configuration;
using DesktopNMS.Core.Graphs;
using DesktopNMS.Core.Models;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>Device events, alerts and outages for a graph window, with Graylog and Unimus beside them (core#156, core#157).</summary>
public sealed class GraphEventReaderTests
{
    private static readonly DateTime Now = LogWindowReaderTests.Now;
    private static readonly DateTime Start = Now.AddHours(-6);

    private static readonly Device Router = new() { DeviceId = 1, Hostname = "router.example.net", Ip = "192.0.2.1" };

    private readonly LogWindowReaderTests.TestClock _time = new(Now);
    private readonly FakeLogs _logs = new();
    private readonly List<DeviceOutage> _outages = [];
    private readonly List<AlertRule> _rules = [];
    private readonly FakeGraylog _graylog = new();
    private readonly FakeUnimus _unimus = new();
    private Exception? _outagesFail;
    private Exception? _rulesFail;

    private GraphEventRequest Request(DateTime? start = null, DateTime? end = null) => new(Router, start ?? Start, end ?? Now);

    private GraphEventReader Reader(GraphEventOptions? options = null, bool integrations = true)
        => new(Client(), integrations ? _graylog.Api : null, integrations ? _unimus.Api : null, options ?? new GraphEventOptions(), _time);

    [Fact]
    public async Task Events_alerts_and_outages_are_combined_for_the_window_with_stable_ids()
    {
        _logs.Events.AddRange(
        [
            Event(1, Now.AddHours(-7), "interface", 4, "before the window"),
            Event(2, Now.AddHours(-5), "down", 2, "Device status changed to Down from icmp check."),
            Event(3, Now.AddHours(-4), "interface", 4, "ifOperStatus: up -> down", reference: 42),
            Event(4, Now.AddHours(-4), "system", 3, "Gi0/42 description changed", reference: 42),
            Event(5, Now.AddHours(-3), "reboot", 4, "Device rebooted after 3 days"),
            Event(6, Now.AddHours(-2), "sensor", 3, "Sensor High Limit Updated"),
            Event(7, Now.AddHours(-1), "interface", 3, "ifAlias set", reference: "17"),
        ]);
        _logs.Alerts.AddRange(
        [
            Alert(10, Now.AddHours(-8), 1, rule: 3),
            Alert(11, Now.AddHours(-5), 2, rule: 3),
            Alert(12, Now.AddHours(-4), 0, rule: 3),
            Alert(13, Now.AddHours(-3), 1, rule: 9),
        ]);
        _rules.Add(new AlertRule { Id = 3, Name = "Device down", SeverityText = "critical" });
        _outages.Add(new DeviceOutage { GoingDown = Now.AddHours(-5), UpAgain = Now.AddHours(-4.5) });
        _outages.Add(new DeviceOutage { GoingDown = Now.AddDays(-3), UpAgain = Now.AddDays(-2.9) });
        _outages.Add(new DeviceOutage { GoingDown = Now.AddMinutes(-10) });

        var batch = await Reader().ReadLibreNmsAsync(Request());

        Assert.All(batch.Sources, s => Assert.Equal(GraphEventSourceState.Complete, s.State));
        Assert.Equal(
            ["alertlog:11", "eventlog:2", "outage:" + Unix(Now.AddHours(-5)) + ":down", "outage:" + Unix(Now.AddHours(-5)) + ":up", "alertlog:12", "eventlog:3", "eventlog:4",
             "alertlog:13", "eventlog:5", "eventlog:6", "eventlog:7", "outage:" + Unix(Now.AddMinutes(-10)) + ":down"],
            batch.Events.Select(e => e.Id));

        var down = batch.Events.Single(e => e.Id == "eventlog:2");
        Assert.Equal((GraphEventSource.EventLog, GraphEventCategory.Availability, GraphEventSeverity.Info), (down.Source, down.Category, down.Severity));
        Assert.Equal(Now.AddHours(-5), down.Time);
        Assert.Equal(DateTimeKind.Utc, down.Time.Kind);

        // A port only from an interface entry's own reference, never from the message.
        Assert.Equal(42, batch.Events.Single(e => e.Id == "eventlog:3").PortId);
        Assert.Null(batch.Events.Single(e => e.Id == "eventlog:4").PortId);
        Assert.Equal(17, batch.Events.Single(e => e.Id == "eventlog:7").PortId);
        Assert.Equal(GraphEventCategory.Other, batch.Events.Single(e => e.Id == "eventlog:4").Category);
        Assert.Equal(GraphEventCategory.Reboot, batch.Events.Single(e => e.Id == "eventlog:5").Category);
        Assert.Equal(GraphEventCategory.Sensor, batch.Events.Single(e => e.Id == "eventlog:6").Category);

        var acknowledged = batch.Events.Single(e => e.Id == "alertlog:11");
        Assert.Equal((GraphEventCategory.Acknowledgement, GraphEventSeverity.Critical, "Device down"), (acknowledged.Category, acknowledged.Severity, acknowledged.RuleName));
        var recovered = batch.Events.Single(e => e.Id == "alertlog:12");
        Assert.Equal((GraphEventCategory.Recovery, GraphEventSeverity.Ok, AlertLogChange.Recovered), (recovered.Category, recovered.Severity, recovered.AlertChange));
        var unnamed = batch.Events.Single(e => e.Id == "alertlog:13");
        Assert.Equal((GraphEventCategory.Alert, GraphEventSeverity.Unknown, null), (unnamed.Category, unnamed.Severity, unnamed.RuleName));

        Assert.Equal(TimeSpan.FromMinutes(30), batch.Events.Single(e => e.Id.EndsWith(":up", StringComparison.Ordinal)).Duration);
        Assert.Null(batch.Events.Last().Duration);
    }

    [Fact]
    public async Task Reading_again_gives_the_same_ids()
    {
        _logs.Events.Add(Event(1, Now.AddHours(-1), "interface", 3, "x"));
        _outages.Add(new DeviceOutage { GoingDown = Now.AddHours(-2), UpAgain = Now.AddHours(-1) });

        var first = await Reader().ReadLibreNmsAsync(Request());
        var second = await Reader().ReadLibreNmsAsync(Request());

        Assert.Equal(first.Events.Select(e => e.Id), second.Events.Select(e => e.Id));
    }

    [Fact]
    public async Task A_server_keeping_local_time_is_normalised_once()
    {
        _logs.Events.Add(Event(1, Now.AddHours(-1).ToLocalTime(), "reboot", 4, "rebooted"));
        _logs.Alerts.Add(Alert(2, Now.AddHours(-1).ToLocalTime(), 1, rule: 1));

        var batch = await Reader(new GraphEventOptions { ServerTimestampsAreUtc = false }).ReadLibreNmsAsync(Request());

        Assert.Equal(["alertlog:2", "eventlog:1"], batch.Events.Select(e => e.Id));
        Assert.All(batch.Events, e => Assert.Equal(Now.AddHours(-1), e.Time));
    }

    [Fact]
    public async Task A_denied_or_failed_source_is_reported_on_its_own()
    {
        _logs.Events.Add(Event(1, Now.AddHours(-1), "reboot", 4, "rebooted"));
        _logs.AlertsFail = new LibreNmsApiException("Forbidden", HttpStatusCode.Forbidden);
        _outagesFail = new LibreNmsApiException("Bad gateway", HttpStatusCode.BadGateway);
        _rulesFail = new LibreNmsApiException("Forbidden", HttpStatusCode.Forbidden);

        var batch = await Reader().ReadLibreNmsAsync(Request());

        Assert.Equal(GraphEventSourceState.Complete, Source(batch, GraphEventSource.EventLog).State);
        Assert.Equal(GraphEventSourceState.Denied, Source(batch, GraphEventSource.AlertLog).State);
        Assert.Equal(GraphEventSourceState.Failed, Source(batch, GraphEventSource.Outages).State);
        Assert.IsType<LibreNmsApiException>(Source(batch, GraphEventSource.Outages).Error);
        Assert.Equal(["eventlog:1"], batch.Events.Select(e => e.Id));
        Assert.False(batch.IsComplete);
    }

    [Fact]
    public async Task A_truncated_log_says_how_far_it_reached()
    {
        // An entry a second for a day: more than the reader keeps.
        _logs.Events.AddRange(Enumerable.Range(0, 86_400).Select(i => Event(86_400 - i, Now.AddSeconds(-i), "interface", 3, "flap")));

        var batch = await Reader().ReadLibreNmsAsync(Request(Now.AddDays(-1)));

        var events = Source(batch, GraphEventSource.EventLog);
        Assert.Equal(GraphEventSourceState.Partial, events.State);
        Assert.Equal(GraphEventGap.ReadLimit, events.Gap);
        Assert.True(events.CoveredSince > Now.AddDays(-1));
        Assert.All(events.Events, e => Assert.True(e.Time >= events.CoveredSince!.Value.AddSeconds(-1)));
        Assert.Equal(GraphEventSourceState.Complete, Source(batch, GraphEventSource.AlertLog).State);
    }

    [Fact]
    public async Task Equal_timestamps_on_the_windows_edges_are_kept_once()
    {
        _logs.Events.AddRange(Enumerable.Range(0, 450).Select(i => Event(1000 - i, i < 300 ? Start : Now, "interface", 3, "edge")));

        var batch = await Reader().ReadLibreNmsAsync(Request());

        Assert.Equal(450, batch.Events.Count);
        Assert.Equal(450, batch.Events.Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public async Task Graylog_reads_a_range_ending_yesterday_without_the_newer_messages()
    {
        var end = Now.AddDays(-1);
        var start = end.AddHours(-2);
        _graylog.Messages.AddRange(Enumerable.Range(0, 20).Select(i => Message($"new-{i}", Now.AddHours(-i), 6)));
        _graylog.Messages.AddRange(Enumerable.Range(0, 5).Select(i => Message($"old-{i}", end.AddMinutes(-10 - (20 * i)), i)));
        _graylog.Messages.Add(Message("before", start.AddMinutes(-1), 6));

        var batch = await Reader().ReadGraylogAsync(Request(start, end));

        var graylog = Source(batch, GraphEventSource.Graylog);
        Assert.Equal(GraphEventSourceState.Complete, graylog.State);
        Assert.Equal(5, graylog.Total);
        Assert.Equal(["graylog:old-4", "graylog:old-3", "graylog:old-2", "graylog:old-1", "graylog:old-0"], batch.Events.Select(e => e.Id));
        Assert.Equal(
            [GraphEventSeverity.Warning, GraphEventSeverity.Critical, GraphEventSeverity.Critical, GraphEventSeverity.Critical, GraphEventSeverity.Critical],
            batch.Events.Select(e => e.Severity));
        Assert.Contains("router.example.net", _graylog.Queries[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Graylog_beyond_the_page_is_counted_and_disclosed()
    {
        _graylog.Messages.AddRange(Enumerable.Range(0, 40).Select(i => Message($"m-{i}", Now.AddMinutes(-i - 1), 6)));

        var batch = await Reader(new GraphEventOptions { GraylogMessages = 10 }).ReadGraylogAsync(Request());

        var graylog = Source(batch, GraphEventSource.Graylog);
        Assert.Equal(GraphEventSourceState.Partial, graylog.State);
        Assert.Equal(GraphEventGap.NewestSample, graylog.Gap);
        Assert.Equal(40, graylog.Total);
        Assert.Equal(10, graylog.Events.Count);
        Assert.Contains(graylog.Events, e => e.Id == "graylog:m-0");
    }

    [Fact]
    public async Task Graylog_is_not_searched_for_a_device_with_no_name_or_address()
    {
        _graylog.Messages.Add(Message("anyone", Now.AddMinutes(-1), 6));

        var batch = await Reader().ReadGraylogAsync(new GraphEventRequest(new Device { DeviceId = 9 }, Start, Now));

        Assert.Equal(GraphEventSourceState.DeviceNotFound, Source(batch, GraphEventSource.Graylog).State);
        Assert.Empty(_graylog.Queries);
    }

    [Fact]
    public async Task A_Graylog_message_without_an_id_keeps_its_id_as_newer_ones_arrive()
    {
        var unnamed = Message("x", Now.AddMinutes(-30), 6);
        ((Dictionary<string, JsonElement>)unnamed.Message.Fields).Remove("_id");
        _graylog.Messages.Add(unnamed);

        var before = (await Reader().ReadGraylogAsync(Request())).Events.Single().Id;
        _graylog.Messages.Add(Message("newer", Now.AddMinutes(-1), 6));
        var after = (await Reader().ReadGraylogAsync(Request())).Events.Single(e => e.Id != "graylog:newer").Id;

        Assert.StartsWith("graylog:~", before, StringComparison.Ordinal);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task A_Unimus_answer_that_is_not_json_costs_only_Unimus()
    {
        _logs.Events.Add(Event(1, Now.AddHours(-1), "reboot", 4, "rebooted"));
        _unimus.Fail = new JsonException("'<' is an invalid start of a value.");

        var batch = await Reader().ReadAsync(Request());

        Assert.Equal(GraphEventSourceState.Failed, Source(batch, GraphEventSource.Unimus).State);
        Assert.Contains(batch.Events, e => e.Id == "eventlog:1");
    }

    [Fact]
    public async Task Integrations_not_set_up_or_turned_off_say_so()
    {
        _graylog.Configured = false;

        var unset = await Reader(integrations: false).ReadAsync(Request());
        var off = await Reader(new GraphEventOptions { IncludeConfigChanges = false }).ReadAsync(Request());

        Assert.Equal(GraphEventSourceState.NotConfigured, Source(unset, GraphEventSource.Graylog).State);
        Assert.Equal(GraphEventSourceState.NotConfigured, Source(unset, GraphEventSource.Unimus).State);
        Assert.Equal(GraphEventSourceState.NotConfigured, Source(off, GraphEventSource.Graylog).State);
        Assert.Equal(GraphEventSourceState.TurnedOff, Source(off, GraphEventSource.Unimus).State);
        Assert.All(_unimus.Calls, c => Assert.Equal("get_IsConfigured", c));
        Assert.True(off.IsComplete);
    }

    [Fact]
    public async Task One_failed_integration_costs_only_its_own_events()
    {
        _logs.Events.Add(Event(1, Now.AddHours(-1), "reboot", 4, "rebooted"));
        _graylog.Fail = new GraylogApiException("Unavailable", HttpStatusCode.ServiceUnavailable);
        AddUnimusDevice(5, "192.0.2.1");
        _unimus.Backups[5] = [Backup(51, Now.AddHours(-2)), Backup(50, Now.AddDays(-30))];

        var batch = await Reader().ReadAsync(Request());

        Assert.Equal(GraphEventSourceState.Failed, Source(batch, GraphEventSource.Graylog).State);
        Assert.Equal(GraphEventSourceState.Complete, Source(batch, GraphEventSource.Unimus).State);
        Assert.Equal(["unimus:51", "eventlog:1"], batch.Events.Select(e => e.Id));

        _graylog.Fail = null;
        _unimus.Fail = new UnimusApiException("Forbidden", HttpStatusCode.Forbidden);
        var other = await Reader().ReadAsync(Request());
        Assert.Equal(GraphEventSourceState.Complete, Source(other, GraphEventSource.Graylog).State);
        Assert.Equal(GraphEventSourceState.Denied, Source(other, GraphEventSource.Unimus).State);
        Assert.Contains(other.Events, e => e.Id == "eventlog:1");
    }

    [Fact]
    public async Task Unimus_tells_a_confirmed_change_from_a_backup_and_reads_no_configuration()
    {
        AddUnimusDevice(5, "router.example.net");
        _unimus.Backups[5] = [Backup(53, Now.AddHours(-1)), Backup(52, Now.AddHours(-3)), Backup(51, Now.AddDays(-2))];
        AddUnimusDevice(6, "192.0.2.6");
        _unimus.Backups[6] = [Backup(60, Now.AddHours(-2))];

        var changed = await Reader().ReadUnimusAsync(Request());
        var first = await Reader().ReadUnimusAsync(new GraphEventRequest(new Device { DeviceId = 2, Hostname = "192.0.2.6" }, Start, Now));

        Assert.Equal(
            [("unimus:52", GraphEventCategory.ConfigChange, 51), ("unimus:53", GraphEventCategory.ConfigChange, 52)],
            changed.Events.Select(e => (e.Id, e.Category, e.PreviousUnimusBackupId!.Value)));
        var backup = Assert.Single(first.Events);
        Assert.Equal((GraphEventCategory.ConfigBackup, (int?)null), (backup.Category, backup.PreviousUnimusBackupId));
        Assert.All(changed.Events.Concat(first.Events), e => Assert.Null(e.Message));
        Assert.DoesNotContain(_unimus.Calls, c => c is "GetLatestBackupAsync" or "GetBackupContentAsync" or "GetDiffAsync");
    }

    [Fact]
    public async Task Unimus_search_that_stops_short_is_partial()
    {
        AddUnimusDevice(5, "router.example.net");
        _unimus.Backups[5] = Enumerable.Range(0, 300).Select(i => Backup(1000 - i, Now.AddMinutes(-1 - i))).ToList();

        var batch = await Reader().ReadUnimusAsync(Request());

        var unimus = Source(batch, GraphEventSource.Unimus);
        Assert.Equal(GraphEventSourceState.Partial, unimus.State);
        Assert.Equal(GraphEventGap.BackupSearchLimit, unimus.Gap);
        Assert.Equal(GraphEventCategory.ConfigBackup, unimus.Events.MinBy(e => e.Time)!.Category);
        Assert.Equal(GraphEventReader.MaxBackupPages, _unimus.Calls.Count(c => c == "GetBackupsAsync"));
    }

    [Fact]
    public async Task An_ambiguous_or_unknown_Unimus_device_is_skipped()
    {
        AddUnimusDevice(5, "192.0.2.1");
        AddUnimusDevice(8, "192.0.2.1");
        _unimus.Backups[5] = [Backup(51, Now.AddHours(-1))];

        var ambiguous = await Reader().ReadUnimusAsync(Request());
        var unknown = await Reader().ReadUnimusAsync(new GraphEventRequest(new Device { DeviceId = 3, Hostname = "switch.example.net" }, Start, Now));

        Assert.Equal(GraphEventSourceState.AmbiguousDevice, Source(ambiguous, GraphEventSource.Unimus).State);
        Assert.Equal(GraphEventSourceState.DeviceNotFound, Source(unknown, GraphEventSource.Unimus).State);
        Assert.Empty(ambiguous.Events);
        Assert.DoesNotContain("GetBackupsAsync", _unimus.Calls);
    }

    [Fact]
    public async Task Cancelling_an_integration_keeps_the_LibreNMS_events_already_read()
    {
        _logs.Events.Add(Event(1, Now.AddHours(-1), "reboot", 4, "rebooted"));
        var libreNms = await Reader().ReadLibreNmsAsync(Request());
        using var switched = new CancellationTokenSource();
        _graylog.Searching = switched.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Reader().ReadGraylogAsync(Request(), switched.Token));

        Assert.Equal(["eventlog:1"], libreNms.Events.Select(e => e.Id));
    }

    [Fact]
    public async Task A_late_batch_for_another_window_is_not_merged()
    {
        var libreNms = await Reader().ReadLibreNmsAsync(Request());
        var late = await Reader().ReadGraylogAsync(Request(Start.AddHours(-1)));

        Assert.Throws<ArgumentException>(() => libreNms.With(late));

        // The same device from a refreshed list is the same request.
        var refreshed = await Reader().ReadGraylogAsync(new GraphEventRequest(new Device { DeviceId = Router.DeviceId, Hostname = Router.Hostname }, Start, Now));
        Assert.Equal(4, libreNms.With(refreshed).Sources.Count);
    }

    [Fact]
    public void A_graph_range_resolves_to_its_utc_window()
    {
        var request = GraphEventRequest.For(Router, GraphTimeRange.LastDay, new DateTimeOffset(Now));

        Assert.Equal((Now.AddDays(-1), Now), (request.StartUtc, request.EndUtc));
    }

    [Fact]
    public void Options_come_from_the_connections_settings()
    {
        var settings = new AppSettings { ServerTimestampsAreUtc = false };
        settings.Graylog.QueryField = "gl2_remote_ip";
        settings.Graylog.MatchAnyAddress = true;
        settings.Graylog.DeviceLogLevel = 4;
        settings.Unimus.MyDomain = "example.net";

        var options = GraphEventOptions.FromSettings(settings);

        Assert.Equal(
            (false, "gl2_remote_ip", true, (int?)4, "example.net", true),
            (options.ServerTimestampsAreUtc, options.GraylogQueryField, options.GraylogMatchAnyAddress, options.GraylogMaxLevel, options.UnimusMyDomain, options.IncludeConfigChanges));
    }

    [Fact]
    public void Matching_names_several_Unimus_devices_only_when_the_best_candidate_does()
    {
        var devices = new List<UnimusDevice>
        {
            new() { Id = 1, Address = "192.0.2.1" },
            new() { Id = 2, Address = "192.0.2.1" },
            new() { Id = 3, Description = "router" },
        };

        Assert.Equal(3, UnimusDeviceMatcher.MatchUnique(devices, ["router", "192.0.2.1"]).Device?.Id);
        Assert.True(UnimusDeviceMatcher.MatchUnique(devices, ["192.0.2.1", "router"]).IsAmbiguous);
        Assert.Equal(new UnimusMatch(null, false), UnimusDeviceMatcher.MatchUnique(devices, ["198.51.100.1"]));
    }

    private static GraphEventSourceResult Source(GraphEventBatch batch, GraphEventSource source) => batch.Sources.Single(s => s.Source == source);

    private static string Unix(DateTime utc) => new DateTimeOffset(utc).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>As the server writes it: no zone.</summary>
    private static DateTime Written(DateTime time) => DateTime.SpecifyKind(new DateTime(time.Ticks - (time.Ticks % TimeSpan.TicksPerSecond)), DateTimeKind.Unspecified);

    private static EventLogEntry Event(int id, DateTime at, string type, int severity, string message, object? reference = null) => new()
    {
        Id = id,
        DeviceId = 1,
        Timestamp = Written(at),
        Type = type,
        Severity = severity,
        Message = message,
        AdditionalData = reference is null ? null : new() { ["reference"] = JsonSerializer.SerializeToElement(reference) },
    };

    private static AlertLogEntry Alert(int id, DateTime at, int state, int rule) => new()
    {
        Id = id, DeviceId = 1, RuleId = rule, StateValue = state, TimeLogged = Written(at),
    };

    private static UnimusBackup Backup(int id, DateTime since) => new()
    {
        Id = id, ValidSince = new DateTimeOffset(since).ToUnixTimeSeconds(), ValidUntil = new DateTimeOffset(Now).ToUnixTimeSeconds(),
    };

    private static GraylogMessageEnvelope Message(string id, DateTime at, int level) => new()
    {
        Message = new GraylogMessage(new Dictionary<string, JsonElement>
        {
            ["_id"] = JsonSerializer.SerializeToElement(id),
            ["timestamp"] = JsonSerializer.SerializeToElement(at.ToString("O")),
            ["level"] = JsonSerializer.SerializeToElement(level),
            ["message"] = JsonSerializer.SerializeToElement("link " + id),
        }),
    };

    private void AddUnimusDevice(int id, string address) => _unimus.Devices.Add(new UnimusDevice { Id = id, Address = address });

    private ILibreNmsClient Client()
    {
        var devices = Proxy<IDevicesApi>((method, _) => method.Name == nameof(IDevicesApi.GetOutagesAsync)
            ? _outagesFail is { } outagesFail ? Task.FromException<IReadOnlyList<DeviceOutage>>(outagesFail) : Task.FromResult<IReadOnlyList<DeviceOutage>>(_outages.ToList())
            : throw new NotSupportedException(method.Name));
        var rules = Proxy<IAlertRulesApi>((method, _) => method.Name == nameof(IAlertRulesApi.ListAsync)
            ? _rulesFail is { } rulesFail ? Task.FromException<IReadOnlyList<AlertRule>>(rulesFail) : Task.FromResult<IReadOnlyList<AlertRule>>(_rules.ToList())
            : throw new NotSupportedException(method.Name));
        return Proxy<ILibreNmsClient>((method, _) => method.Name switch
        {
            "get_Logs" => _logs,
            "get_Devices" => devices,
            "get_Rules" => rules,
            _ => throw new NotSupportedException(method.Name),
        });
    }

    public class Stub : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Handler = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args);
    }

    private static T Proxy<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = DispatchProxy.Create<T, Stub>();
        ((Stub)(object)proxy).Handler = handler;
        return proxy;
    }

    /// <summary>A device's logs, newest first, read up to a time as LibreNMS does.</summary>
    private sealed class FakeLogs : ILogsApi
    {
        public List<EventLogEntry> Events { get; } = [];

        public List<AlertLogEntry> Alerts { get; } = [];

        public Exception? AlertsFail { get; set; }

        public bool CanReadUpTo => true;

        public Task<IReadOnlyList<EventLogEntry>> ListEventLogAsync(int? deviceId, int limit = 50, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<EventLogEntry>>(Events.OrderByDescending(e => e.Timestamp).Take(limit).ToList());

        public Task<IReadOnlyList<EventLogEntry>> ListEventLogUpToAsync(int? deviceId, DateTime upTo, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<EventLogEntry>>(Events.Where(e => e.Timestamp <= upTo).OrderByDescending(e => e.Timestamp).Take(limit).ToList());

        public Task<IReadOnlyList<AlertLogEntry>> ListAlertLogAsync(int? deviceId, int limit = 50, CancellationToken cancellationToken = default)
            => AlertsFail is { } fail
                ? Task.FromException<IReadOnlyList<AlertLogEntry>>(fail)
                : Task.FromResult<IReadOnlyList<AlertLogEntry>>(Alerts.OrderByDescending(a => a.TimeLogged).Take(limit).ToList());

        public Task<IReadOnlyList<AlertLogEntry>> ListAlertLogUpToAsync(int? deviceId, DateTime upTo, int limit, CancellationToken cancellationToken = default)
            => AlertsFail is { } fail
                ? Task.FromException<IReadOnlyList<AlertLogEntry>>(fail)
                : Task.FromResult<IReadOnlyList<AlertLogEntry>>(Alerts.Where(a => a.TimeLogged <= upTo).OrderByDescending(a => a.TimeLogged).Take(limit).ToList());

        public Task<AlertLogEntry?> GetLatestForRuleAsync(int deviceId, int ruleId, int searchDepth = 50, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    /// <summary>Graylog's relative search: messages from so many seconds back to now, sorted and paged.</summary>
    private sealed class FakeGraylog
    {
        public FakeGraylog()
        {
            Api = Proxy<IGraylogApi>((method, args) => method.Name switch
            {
                "get_IsConfigured" => Configured,
                nameof(IGraylogApi.SearchAsync) => Search((string)args![0]!, (int)args[1]!, (int)args[2]!, (int)args[3]!, (string?)args[4], (CancellationToken)args[6]!),
                _ => throw new NotSupportedException(method.Name),
            });
        }

        public IGraylogApi Api { get; }

        public bool Configured { get; set; } = true;

        public Exception? Fail { get; set; }

        public Action? Searching { get; set; }

        public List<GraylogMessageEnvelope> Messages { get; } = [];

        public List<string> Queries { get; } = [];

        private Task<GraylogSearchResult> Search(string query, int range, int limit, int offset, string? sort, CancellationToken cancellationToken)
        {
            Queries.Add(query);
            Searching?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (Fail is { } fail)
            {
                return Task.FromException<GraylogSearchResult>(fail);
            }

            var matching = Messages.Where(m => range == 0 || m.Message.Timestamp >= new DateTimeOffset(Now).AddSeconds(-range)).ToList();
            var sorted = sort == "timestamp:asc" ? matching.OrderBy(m => m.Message.Timestamp) : matching.OrderByDescending(m => m.Message.Timestamp);
            return Task.FromResult(new GraylogSearchResult { TotalResults = matching.Count, Messages = sorted.Skip(offset).Take(limit).ToList() });
        }
    }

    /// <summary>Unimus's devices and paged backup lists, recording each call.</summary>
    private sealed class FakeUnimus
    {
        public FakeUnimus()
        {
            Api = Proxy<IUnimusApi>((method, args) =>
            {
                Calls.Add(method.Name);
                if (method.Name == "get_IsConfigured")
                {
                    return true;
                }

                if (Fail is { } fail)
                {
                    return method.Name switch
                    {
                        nameof(IUnimusApi.ListAllDevicesAsync) => Task.FromException<IReadOnlyList<UnimusDevice>>(fail),
                        _ => Task.FromException<UnimusBackupPage>(fail),
                    };
                }

                return method.Name switch
                {
                    nameof(IUnimusApi.ListAllDevicesAsync) => Task.FromResult<IReadOnlyList<UnimusDevice>>(Devices.ToList()),
                    nameof(IUnimusApi.GetBackupsAsync) => Task.FromResult(Page((int)args![0]!, (int)args[1]!, (int)args[2]!)),
                    _ => throw new NotSupportedException(method.Name),
                };
            });
        }

        public IUnimusApi Api { get; }

        public List<string> Calls { get; } = [];

        public Exception? Fail { get; set; }

        public List<UnimusDevice> Devices { get; } = [];

        public Dictionary<int, List<UnimusBackup>> Backups { get; } = [];

        private UnimusBackupPage Page(int device, int page, int size)
        {
            var all = Backups.GetValueOrDefault(device) ?? [];
            return new UnimusBackupPage
            {
                Backups = all.Skip(page * size).Take(size).ToList(),
                TotalCount = all.Count,
                TotalPages = (all.Count + size - 1) / size,
                Page = page,
            };
        }
    }
}
