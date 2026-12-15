using System.Globalization;
using System.Net;
using DesktopNMS.Core.Alerting;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Logs;
using DesktopNMS.Core.Models;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>
/// Reading a log back over a window on a network too busy to read it in one go
/// (core#156), with the cases the MCP server's timeline was tested on: equal
/// timestamps across a page edge, local server time and a truncated read.
/// </summary>
public sealed class LogWindowReaderTests
{
    internal static readonly DateTime Now = new(2026, 10, 20, 12, 0, 0, DateTimeKind.Utc);

    private readonly TestClock _time = new(Now);

    private LogWindowReader Reader(bool utc = true) => new(utc, _time);

    private Task<LogWindowRead<EventLogEntry>> Read(BusyLog log, DateTime start, DateTime end, Func<EventLogEntry, bool>? keep = null, bool utc = true)
        => Reader(utc).ReadEventLogAsync(log, null, start, end, keep);

    private static bool Within(DateTime at, DateTime start, DateTime end) => at >= start && at <= end;

    [Fact]
    public async Task A_filtered_week_on_a_busy_network_is_complete()
    {
        // An event every 10 seconds for ten days, a reboot every hour.
        var log = BusyLog.Every(TimeSpan.FromSeconds(10), TimeSpan.FromDays(10), i => i % 360 == 0 ? "reboot" : "interface");
        var start = Now.AddDays(-7);

        var read = await Read(log, start, Now, e => e.Type == "reboot" && Within(Utc(e), start, Now));

        Assert.True(read.Covers(start));
        Assert.Null(read.Stopped);
        Assert.Equal((7 * 24) + 1, read.Items.Count);
        Assert.Equal(read.Items.Count, read.Items.Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public async Task Entries_sharing_a_second_across_a_page_edge_are_neither_missed_nor_doubled()
    {
        // Seven to a second, so no page ends where a second does.
        var log = new BusyLog(Enumerable.Range(0, 30_000).Select(i => (Now.AddSeconds(-(i / 7)), "interface")));
        var start = Now.AddMinutes(-20);

        var read = await Read(log, start, Now, e => Within(Utc(e), start, Now));

        Assert.Null(read.Stopped);
        Assert.Equal(7 * 1201, read.Items.Count);
        Assert.Equal(read.Items.Count, read.Items.Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public async Task More_in_one_second_than_a_page_are_read_with_a_bigger_one()
    {
        var log = new BusyLog(Enumerable.Range(0, 5000).Select(_ => (Now.AddMinutes(-1), "interface"))
            .Concat(Enumerable.Range(0, 10).Select(i => (Now.AddMinutes(-2 - i), "interface"))));

        var read = await Read(log, Now.AddHours(-1), Now);

        Assert.Null(read.Stopped);
        Assert.Equal(5010, read.Items.Count);
    }

    [Fact]
    public async Task A_truncated_read_stops_at_the_limit_and_says_where()
    {
        var log = BusyLog.Every(TimeSpan.FromSeconds(1), TimeSpan.FromDays(1), _ => "interface");
        var start = Now.AddDays(-1);

        var read = await Read(log, start, Now);

        Assert.Equal(LogReadStop.ReadLimit, read.Stopped);
        Assert.False(read.Covers(start));
        Assert.All(read.Items, e => Assert.True(Utc(e) >= read.CoveredSince.AddSeconds(-1)));

        // Asking for the rest, as the gap says to, covers it without a hole.
        var rest = await Read(log, read.CoveredSince.AddHours(-2), read.CoveredSince);
        Assert.Null(rest.Stopped);
        Assert.Contains(rest.Items, e => Utc(e) == read.CoveredSince);
    }

    [Fact]
    public async Task A_window_in_the_past_starts_at_its_end_with_a_date_string()
    {
        var log = BusyLog.Every(TimeSpan.FromSeconds(1), TimeSpan.FromDays(2), _ => "interface");
        var start = Now.AddHours(-30);
        var end = Now.AddHours(-29.9);

        var read = await Read(log, start, end);

        Assert.Null(read.Stopped);
        Assert.Equal(361, read.Items.Count(e => Within(Utc(e), start, end)));
        Assert.True(log.Asked.Sum() < 5000, string.Join(", ", log.Asked));

        // The first bound is a time a minute after the window, never an ID.
        Assert.Equal(DateTimeKind.Unspecified, log.UpTo[0].Kind);
        Assert.Equal(end.AddMinutes(1), DateTime.SpecifyKind(log.UpTo[0], DateTimeKind.Utc));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Alert_changes_in_the_past_start_at_the_windows_end_unless_what_came_after_matters(bool toNow)
    {
        var log = BusyLog.Every(TimeSpan.FromSeconds(1), TimeSpan.FromDays(2), _ => "alert");
        var start = Now.AddHours(-30);
        var end = Now.AddHours(-29.9);

        var read = await Reader().ReadAlertLogAsync(log, null, start, end, keep: null, toNow);

        Assert.Equal(toNow ? LogReadStop.ReadLimit : null, read.Stopped);
        Assert.Equal(toNow ? 0 : 361, read.Items.Count(a => Within(DateTime.SpecifyKind(a.TimeLogged!.Value, DateTimeKind.Utc), start, end)));
    }

    [Fact]
    public async Task A_window_in_the_past_allows_for_a_server_keeping_local_time()
    {
        var log = BusyLog.Every(TimeSpan.FromMinutes(1), TimeSpan.FromDays(2), _ => "interface");
        log.Shift = time => time.ToLocalTime();
        var reader = Reader(utc: false);
        var start = Now.AddHours(-30);
        var end = Now.AddHours(-29);

        var read = await reader.ReadEventLogAsync(log, null, start, end, e => reader.ToUtc(e.Timestamp) is { } at && Within(at, start, end));

        Assert.Null(read.Stopped);
        Assert.Equal(61, read.Items.Count);
    }

    [Fact]
    public async Task A_window_across_the_clocks_going_back_is_read_whole()
    {
        // The hour after the local clocks last went back is written twice by a
        // server keeping local time. On a machine without daylight saving any
        // hour will do, and the case is the ordinary local one.
        var back = LastFallBack(Now) ?? Now.AddDays(-3);
        var start = back.AddHours(-2);
        var end = back.AddHours(2);
        var log = BusyLog.Every(TimeSpan.FromMinutes(1), Now - start + TimeSpan.FromHours(6), _ => "interface");
        log.Shift = time => time.ToLocalTime();
        var reader = Reader(utc: false);

        var read = await reader.ReadEventLogAsync(log, null, start, end, keep: null);

        Assert.Null(read.Stopped);
        Assert.True(read.Covers(start));
        Assert.Equal(read.Items.Count, read.Items.Select(e => e.Id).Distinct().Count());

        // Every entry from the window came back, the repeated hour included.
        var expected = log.Ids(t => Within(t, start, end));
        Assert.Subset(read.Items.Select(e => e.Id).ToHashSet(), expected);
    }

    [Fact]
    public async Task Reading_that_takes_too_long_stops_and_says_so()
    {
        var log = BusyLog.Every(TimeSpan.FromSeconds(1), TimeSpan.FromDays(2), _ => "interface");
        log.Reading = () => _time.Advance(TimeSpan.FromSeconds(7));

        var read = await Read(log, Now.AddDays(-1), Now, _ => false);

        Assert.Equal(LogReadStop.TimeLimit, read.Stopped);
        Assert.Equal(3, log.Asked.Count);
    }

    [Fact]
    public async Task A_failure_part_way_keeps_what_was_read()
    {
        var log = BusyLog.Every(TimeSpan.FromSeconds(1), TimeSpan.FromDays(2), _ => "interface");
        log.Reading = () =>
        {
            if (log.Asked.Count == 3)
            {
                throw new LibreNmsApiException("Gateway timeout", HttpStatusCode.GatewayTimeout);
            }
        };

        var read = await Read(log, Now.AddDays(-1), Now);

        Assert.Equal(LogReadStop.SourceFailed, read.Stopped);
        Assert.IsType<LibreNmsApiException>(read.Error);
        Assert.NotEmpty(read.Items);
    }

    [Fact]
    public async Task A_failure_at_the_start_is_thrown()
    {
        var log = BusyLog.Every(TimeSpan.FromSeconds(1), TimeSpan.FromHours(1), _ => "interface");
        log.Reading = () => throw new LibreNmsApiException("Forbidden", HttpStatusCode.Forbidden);

        await Assert.ThrowsAsync<LibreNmsApiException>(() => Read(log, Now.AddDays(-1), Now));
    }

    [Fact]
    public async Task A_bug_part_way_is_not_taken_for_a_failed_source()
    {
        var log = BusyLog.Every(TimeSpan.FromSeconds(1), TimeSpan.FromDays(2), _ => "interface");
        log.Reading = () =>
        {
            if (log.Asked.Count == 2)
            {
                throw new InvalidOperationException("bug");
            }
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(log, Now.AddDays(-1), Now));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_log_that_cannot_be_read_back_from_a_time_is_read_as_before(bool ignoresTime)
    {
        var log = BusyLog.Every(TimeSpan.FromSeconds(1), TimeSpan.FromDays(1), _ => "interface");
        log.IgnoresTime = ignoresTime;
        log.CanReadUpTo = ignoresTime;

        // In the past, so a server that ignores the time gives itself away at once.
        var start = Now.AddHours(-20);
        var read = await Read(log, start, Now.AddHours(-10));

        Assert.Equal([200, 1000, 2000], log.Asked.TakeLast(3));
        Assert.False(read.Covers(start));
        Assert.Null(read.Stopped);
    }

    [Fact]
    public async Task A_short_log_covers_everything()
    {
        var log = BusyLog.Every(TimeSpan.FromHours(1), TimeSpan.FromDays(1), _ => "interface");

        var read = await Read(log, Now.AddDays(-30), Now);

        Assert.Equal(DateTime.MinValue, read.CoveredSince);
        Assert.Single(log.Asked);
    }

    [Fact]
    public void Alert_rows_mean_what_they_did_for_their_alert()
    {
        AlertLogEntry Row(int id, int state, int? fault, int minute) => new()
        {
            Id = id, DeviceId = 1, RuleId = 7, StateValue = state, FaultId = fault, TimeLogged = Now.AddMinutes(minute),
        };

        var rows = new[]
        {
            Row(1, 1, 10, 0), Row(2, 1, 11, 1), Row(3, 0, 10, 2), Row(4, 2, null, 3), Row(5, 0, 11, 4),
            Row(6, 0, 99, 5), Row(7, 5, null, 6), Row(8, 3, null, 7), Row(9, 4, null, 8),
            new AlertLogEntry { Id = 10, DeviceId = 1, RuleId = 7, StateValue = 1 },
        };

        var changes = AlertLogChanges.Describe(rows);

        Assert.Equal(
            [AlertLogChange.Raised, AlertLogChange.FaultAdded, AlertLogChange.FaultCleared, AlertLogChange.Acknowledged, AlertLogChange.Recovered,
             AlertLogChange.FaultCleared, AlertLogChange.Changed, AlertLogChange.Worse, AlertLogChange.Better],
            rows.Take(9).Select(r => changes[r]));
        Assert.False(changes.ContainsKey(rows[9]));
    }

    [Fact]
    public void Faults_never_start_or_end_an_alert_when_earlier_ones_are_unknown()
    {
        // Fault 10 may have opened before these rows; 11 opening and clearing proves nothing about the alert.
        var rows = new[]
        {
            new AlertLogEntry { Id = 1, DeviceId = 1, RuleId = 7, StateValue = 1, FaultId = 11, TimeLogged = Now.AddMinutes(1) },
            new AlertLogEntry { Id = 2, DeviceId = 1, RuleId = 7, StateValue = 0, FaultId = 11, TimeLogged = Now.AddMinutes(2) },
            new AlertLogEntry { Id = 3, DeviceId = 1, RuleId = 8, StateValue = 0, TimeLogged = Now.AddMinutes(3) },
        };

        var changes = AlertLogChanges.Describe(rows, earlierFaultsKnown: false);

        Assert.Equal([AlertLogChange.FaultAdded, AlertLogChange.FaultCleared, AlertLogChange.Recovered], rows.Select(r => changes[r]));
    }

    [Fact]
    public async Task A_full_page_ending_on_the_windows_first_second_reads_on()
    {
        // 250 entries on the window's first second, more before it: a page of 200 can't hold them all.
        var start = Now.AddHours(-1);
        var log = new BusyLog(Enumerable.Range(0, 250).Select(_ => (start, "interface"))
            .Concat(Enumerable.Range(1, 10).Select(i => (start.AddMinutes(-i), "interface"))))
        { CanReadUpTo = false };

        var read = await Read(log, start, Now, e => Utc(e) >= start);

        Assert.True(read.Covers(start));
        Assert.Equal(250, read.Items.Count);
        Assert.Equal([200, 1000], log.Asked);
    }

    [Fact]
    public async Task A_log_read_from_the_newest_keeps_only_what_was_asked_for()
    {
        var log = BusyLog.Every(TimeSpan.FromMinutes(1), TimeSpan.FromDays(1), _ => "interface");
        log.CanReadUpTo = false;
        var start = Now.AddHours(-2);
        var end = Now.AddHours(-1);

        var read = await Read(log, start, end, e => Within(Utc(e), start, end));

        Assert.Equal(61, read.Items.Count);
        Assert.True(read.Covers(start));
    }

    private static DateTime Utc(EventLogEntry e) => DateTime.SpecifyKind(e.Timestamp!.Value, DateTimeKind.Utc);

    /// <summary>The UTC time the local clocks last went back before <paramref name="before"/>, within a year.</summary>
    private static DateTime? LastFallBack(DateTime before)
    {
        var zone = TimeZoneInfo.Local;
        for (var at = before; at > before.AddYears(-1); at = at.AddHours(-1))
        {
            if (zone.GetUtcOffset(at) > zone.GetUtcOffset(at.AddHours(1)))
            {
                return at.AddHours(1);
            }
        }

        return null;
    }

    /// <summary>LibreNMS's logs: newest first, at most so many, optionally at or before a time to the second.</summary>
    internal sealed class BusyLog : ILogsApi
    {
        private readonly List<(int Id, DateTime Time, string Type)> _entries;

        public BusyLog(IEnumerable<(DateTime Time, string Type)> newestFirst)
        {
            var entries = newestFirst.ToList();
            _entries = entries.Select((e, i) => (entries.Count - i, e.Time, e.Type)).ToList();
        }

        public static BusyLog Every(TimeSpan gap, TimeSpan span, Func<int, string> type)
            => new(Enumerable.Range(0, (int)(span / gap)).Select(i => (Now - (gap * i), type(i))));

        public List<int> Asked { get; } = [];

        public List<DateTime> UpTo { get; } = [];

        public Action? Reading { get; set; }

        public Func<DateTime, DateTime> Shift { get; set; } = time => time;

        public bool IgnoresTime { get; set; }

        public bool CanReadUpTo { get; set; } = true;

        public HashSet<int> Ids(Func<DateTime, bool> utcTime) => _entries.Where(e => utcTime(e.Time)).Select(e => e.Id).ToHashSet();

        public Task<IReadOnlyList<EventLogEntry>> ListEventLogAsync(int? deviceId, int limit = 50, CancellationToken cancellationToken = default)
            => Answer(Written(), limit);

        public Task<IReadOnlyList<EventLogEntry>> ListEventLogUpToAsync(int? deviceId, DateTime upTo, int limit, CancellationToken cancellationToken = default)
        {
            if (!CanReadUpTo)
            {
                throw new NotSupportedException();
            }

            UpTo.Add(upTo);
            return Answer(IgnoresTime ? Written() : Written().Where(e => e.At <= upTo), limit);
        }

        public async Task<IReadOnlyList<AlertLogEntry>> ListAlertLogAsync(int? deviceId, int limit = 50, CancellationToken cancellationToken = default)
            => Alerts(await ListEventLogAsync(deviceId, limit, cancellationToken));

        public async Task<IReadOnlyList<AlertLogEntry>> ListAlertLogUpToAsync(int? deviceId, DateTime upTo, int limit, CancellationToken cancellationToken = default)
            => Alerts(await ListEventLogUpToAsync(deviceId, upTo, limit, cancellationToken));

        private static List<AlertLogEntry> Alerts(IReadOnlyList<EventLogEntry> entries)
            => entries.Select(e => new AlertLogEntry { Id = e.Id, DeviceId = e.DeviceId, RuleId = 1, StateValue = 1, TimeLogged = e.Timestamp }).ToList();

        public Task<AlertLogEntry?> GetLatestForRuleAsync(int deviceId, int ruleId, int searchDepth = 50, CancellationToken cancellationToken = default)
            => Task.FromResult<AlertLogEntry?>(null);

        private List<(int Id, DateTime At, string Type)>? _written;

        /// <summary>
        /// As the server writes them: no zone, whole seconds, sorted on the column
        /// as written - so a repeated local hour interleaves. Worked out on first
        /// read, after <see cref="Shift"/> is set.
        /// </summary>
        private List<(int Id, DateTime At, string Type)> Written()
            => _written ??= _entries
                .Select(e => (e.Id, DateTime.ParseExact(Shift(e.Time).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), e.Type))
                .OrderByDescending(e => e.Item2)
                .ToList();

        private Task<IReadOnlyList<EventLogEntry>> Answer(IEnumerable<(int Id, DateTime At, string Type)> entries, int limit)
        {
            Asked.Add(limit);
            Reading?.Invoke();
            return Task.FromResult<IReadOnlyList<EventLogEntry>>(entries.Take(limit).Select(e => new EventLogEntry
            {
                Id = e.Id,
                DeviceId = 1,
                Timestamp = e.At,
                Type = e.Type,
            }).ToList());
        }
    }

    /// <summary>A clock that moves only when told to.</summary>
    internal sealed class TestClock(DateTime now) : TimeProvider
    {
        private DateTimeOffset _now = new(now);

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;

        public override long GetTimestamp() => _now.UtcTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }
}
