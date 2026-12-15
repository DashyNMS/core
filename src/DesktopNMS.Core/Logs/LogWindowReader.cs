using DesktopNMS.Core.Api;
using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Logs;

/// <summary>Why a log wasn't read back to the start of the window it was asked about.</summary>
public enum LogReadStop
{
    /// <summary>The bound on entries read or kept was reached first.</summary>
    ReadLimit,

    /// <summary>The time budget ran out before another page was started.</summary>
    TimeLimit,

    /// <summary>A later page failed; what was read before it still stands (see <see cref="LogWindowRead{T}.Error"/>).</summary>
    SourceFailed,
}

/// <summary>A log read back over a window, newest first, and how far back it really reached.</summary>
/// <param name="Items">The entries kept, in the order they came; each appears once.</param>
/// <param name="CoveredSince">
/// The oldest UTC time the read is known to be complete from. At or before the
/// window's start when nothing is missing, and <see cref="DateTime.MinValue"/>
/// when the log ran out of entries altogether.
/// </param>
public sealed record LogWindowRead<T>(IReadOnlyList<T> Items, DateTime CoveredSince)
{
    /// <summary>Why the read stopped short when one of its own bounds or a failure did it; null when the log reached the start, or ran out.</summary>
    public LogReadStop? Stopped { get; init; }

    /// <summary>The failure behind <see cref="LogReadStop.SourceFailed"/>, so a host can classify it (denied, unreachable) its own way.</summary>
    public Exception? Error { get; init; }

    /// <summary>Whether every entry from <paramref name="startUtc"/> onwards was read.</summary>
    public bool Covers(DateTime startUtc) => CoveredSince <= startUtc;
}

/// <summary>
/// Reads LibreNMS's event and alert logs back over a UTC window, however busy
/// they are, or says how far it got and why it stopped. Shared by the graph
/// event markers and the MCP server's timelines (core#156), so both bound and
/// de-duplicate reads the same way.
/// </summary>
/// <remarks>
/// <para>
/// LibreNMS returns the newest entries, optionally at or before a time
/// (<see cref="ILogsApi.ListEventLogUpToAsync"/>), so this goes back a page at a
/// time from the window's end. The v0 routes read a numeric bound as an entry
/// ID, so the bound is always sent as a server-formatted date string, and each
/// page continues from an entry's own timestamp exactly as it came: the
/// server's time zone never comes into the paging. Entries at that second come
/// back again and are matched by ID.
/// </para>
/// <para>
/// A log that can't be asked that way (a host's own bounded wrapper, or a
/// server that ignores the time) is read as it was before, by asking for ever
/// more of the newest entries up to <see cref="MaxDepth"/>.
/// </para>
/// <para>
/// Timestamps are normalised to UTC once, here, with <see cref="ServerTime"/>
/// and the connection's "server stores timestamps in UTC" setting.
/// </para>
/// </remarks>
public sealed class LogWindowReader
{
    public const int FirstPage = 200;
    public const int EventPage = 2000;

    /// <summary>Alert log entries carry what each alert matched, so they're much bigger.</summary>
    public const int AlertPage = 1000;

    /// <summary>The most asked for at once, when more entries than a page share one second: so many pages' worth.</summary>
    public const int MaxPages = 8;

    /// <summary>Entries kept for an answer. An unfiltered read of a busy network stops here.</summary>
    public const int MaxKept = 10_000;

    /// <summary>Entries looked at, kept or not.</summary>
    public const int MaxRead = 100_000;

    /// <summary>The first depth asked of a log that can't be read back from a time.</summary>
    public const int FirstDepth = 200;

    /// <summary>The deepest a log that can't be read back from a time is asked for.</summary>
    public const int MaxDepth = 2000;

    /// <summary>When to stop starting another page: inside the minute most callers will wait.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    /// <summary>A window ending this recently is read from the newest entry: there's little to skip.</summary>
    private static readonly TimeSpan Recent = TimeSpan.FromHours(1);

    private readonly bool _serverTimestampsAreUtc;
    private readonly TimeProvider _time;

    /// <param name="serverTimestampsAreUtc">The connection's setting for zone-less LibreNMS timestamps (see <see cref="ServerTime"/>).</param>
    /// <param name="time">The clock for the budget and for deciding whether a window is recent; the system clock by default.</param>
    public LogWindowReader(bool serverTimestampsAreUtc, TimeProvider? time = null)
    {
        _serverTimestampsAreUtc = serverTimestampsAreUtc;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>A LibreNMS timestamp in UTC, by the connection's rule for zone-less ones.</summary>
    public DateTime? ToUtc(DateTime? serverTime)
        => serverTime is { } value ? ServerTime.ToLocal(value, _serverTimestampsAreUtc).ToUniversalTime() : null;

    /// <summary>Reads the event log back to <paramref name="startUtc"/>.</summary>
    /// <param name="deviceId">One device's log, or null for every device's.</param>
    /// <param name="keep">The entries worth keeping; null for every one. Ones left out still count towards <see cref="MaxRead"/>.</param>
    /// <exception cref="LibreNmsApiException">The first page failed; nothing was read.</exception>
    public Task<LogWindowRead<EventLogEntry>> ReadEventLogAsync(
        ILogsApi logs, int? deviceId, DateTime startUtc, DateTime endUtc, Func<EventLogEntry, bool>? keep, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(logs);
        return ReadAsync(
            depth => logs.ListEventLogAsync(deviceId, depth, cancellationToken),
            logs.CanReadUpTo ? (upTo, limit) => logs.ListEventLogUpToAsync(deviceId, upTo, limit, cancellationToken) : null,
            e => e.Id,
            e => e.Timestamp,
            EventPage,
            startUtc,
            endUtc,
            // Each event stands alone, so none after the window is needed.
            Start(endUtc),
            keep,
            cancellationToken);
    }

    /// <summary>Reads the alert log back to <paramref name="startUtc"/>.</summary>
    /// <param name="toNow">
    /// Whether to read from the newest entry, because a recovery after the
    /// window says how an alert in it ended. What a change meant depends only
    /// on those before it, so markers don't need this.
    /// </param>
    /// <exception cref="LibreNmsApiException">The first page failed; nothing was read.</exception>
    public Task<LogWindowRead<AlertLogEntry>> ReadAlertLogAsync(
        ILogsApi logs, int? deviceId, DateTime startUtc, DateTime endUtc, Func<AlertLogEntry, bool>? keep, bool toNow, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(logs);
        return ReadAsync(
            depth => logs.ListAlertLogAsync(deviceId, depth, cancellationToken),
            logs.CanReadUpTo ? (upTo, limit) => logs.ListAlertLogUpToAsync(deviceId, upTo, limit, cancellationToken) : null,
            a => a.Id,
            a => a.TimeLogged,
            AlertPage,
            startUtc,
            endUtc,
            toNow ? null : Start(endUtc),
            keep,
            cancellationToken);
    }

    /// <summary>
    /// Reads a newest-first log until it reaches <paramref name="startUtc"/> or
    /// <see cref="MaxDepth"/>. A log that returns fewer entries than asked for
    /// has nothing older, so it covers everything. Only for a log that can't be
    /// read back from a time.
    /// </summary>
    /// <param name="read">Asks for the newest so many entries.</param>
    /// <param name="utcTimeOf">An entry's time in UTC.</param>
    public static async Task<LogWindowRead<T>> ReadNewestAsync<T>(Func<int, Task<IReadOnlyList<T>>> read, Func<T, DateTime?> utcTimeOf, DateTime startUtc)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(utcTimeOf);
        var depth = FirstDepth;
        while (true)
        {
            var items = await read(depth).ConfigureAwait(false);
            var oldest = items.Select(utcTimeOf).Where(t => t is not null).Select(t => t!.Value).DefaultIfEmpty(DateTime.MaxValue).Min();

            if (items.Count < depth)
            {
                return new LogWindowRead<T>(items, DateTime.MinValue);
            }

            // Entries at the oldest second may run past the page, so a full page
            // covers only from the next one: a start on that second needs more.
            if (oldest < startUtc || depth >= MaxDepth)
            {
                return new LogWindowRead<T>(items, oldest == DateTime.MaxValue ? oldest : oldest.AddSeconds(1));
            }

            depth = Math.Min(depth * 5, MaxDepth);
        }
    }

    /// <summary>Where to start for a window that ended a while ago, in the server's terms and never before the window's end.</summary>
    private DateTime? Start(DateTime endUtc)
    {
        if (endUtc >= _time.GetUtcNow().UtcDateTime - Recent)
        {
            return null;
        }

        // A local time may be one of two when the clocks go back, so allow for both.
        return _serverTimestampsAreUtc
            ? DateTime.SpecifyKind(endUtc.AddMinutes(1), DateTimeKind.Unspecified)
            : DateTime.SpecifyKind(DateTime.SpecifyKind(endUtc, DateTimeKind.Utc).ToLocalTime().AddHours(2), DateTimeKind.Unspecified);
    }

    private async Task<LogWindowRead<T>> ReadAsync<T>(
        Func<int, Task<IReadOnlyList<T>>> newest,
        Func<DateTime, int, Task<IReadOnlyList<T>>>? upTo,
        Func<T, int> idOf,
        Func<T, DateTime?> timeOf,
        int pageSize,
        DateTime startUtc,
        DateTime endUtc,
        DateTime? start,
        Func<T, bool>? keep,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var read = upTo is null
            ? null
            : await PagesAsync(newest, upTo, idOf, timeOf, pageSize, startUtc, endUtc, start, keep, cancellationToken).ConfigureAwait(false);
        if (read is not null)
        {
            return read;
        }

        // Coverage comes from every entry read; only the ones worth keeping are returned.
        var all = await ReadNewestAsync(newest, e => ToUtc(timeOf(e)), startUtc).ConfigureAwait(false);
        return keep is null ? all : all with { Items = all.Items.Where(keep).ToList() };
    }

    /// <summary>Null when the server ignores the time it's given.</summary>
    private async Task<LogWindowRead<T>?> PagesAsync<T>(
        Func<int, Task<IReadOnlyList<T>>> newest,
        Func<DateTime, int, Task<IReadOnlyList<T>>> upTo,
        Func<T, int> idOf,
        Func<T, DateTime?> timeOf,
        int pageSize,
        DateTime startUtc,
        DateTime endUtc,
        DateTime? start,
        Func<T, bool>? keep,
        CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        var kept = new List<T>();
        var seen = new HashSet<int>();
        var read = 0;
        var cursor = start;
        var limit = FirstPage;
        DateTime? reached = null;

        // Entries at the second reached may be missing, so it's covered from the next.
        LogWindowRead<T> Stopped(LogReadStop why, Exception? error = null)
            => new(kept, reached?.AddSeconds(1) ?? endUtc) { Stopped = why, Error = error };

        while (true)
        {
            IReadOnlyList<T> page;
            try
            {
                page = cursor is { } back ? await upTo(back, limit).ConfigureAwait(false) : await newest(limit).ConfigureAwait(false);
            }
            catch (Exception ex) when (read > 0 && IsSourceFailure(ex, cancellationToken))
            {
                // What was read still stands.
                return Stopped(LogReadStop.SourceFailed, ex);
            }

            if (cursor is { } asked && page.Any(e => timeOf(e) is { } at && at >= asked.AddSeconds(1)))
            {
                return null;
            }

            var fresh = page.Where(e => idOf(e) == 0 || seen.Add(idOf(e))).ToList();
            read += fresh.Count;
            kept.AddRange(keep is null ? fresh : fresh.Where(keep));
            if (page.Count < limit)
            {
                return new(kept, DateTime.MinValue);
            }

            var oldest = page.Select(timeOf).Where(t => t is not null).Min();
            reached = ToUtc(oldest);
            if (reached < startUtc)
            {
                return new(kept, reached.Value);
            }

            if (oldest is null || read >= MaxRead || kept.Count >= MaxKept)
            {
                return Stopped(LogReadStop.ReadLimit);
            }

            if (_time.GetElapsedTime(started) >= Budget)
            {
                return Stopped(LogReadStop.TimeLimit);
            }

            // A page all of one second says nothing about what's before it.
            if (fresh.Count == 0 || cursor == oldest)
            {
                if (limit >= pageSize * MaxPages)
                {
                    return Stopped(LogReadStop.ReadLimit);
                }

                limit = Math.Min(limit * 4, pageSize * MaxPages);
            }
            else
            {
                limit = pageSize;
            }

            cursor = oldest;
        }
    }

    /// <summary>LibreNMS answered with an error or a request timed out - not a bug, and not the caller cancelling.</summary>
    private static bool IsSourceFailure(Exception error, CancellationToken cancellationToken) => error switch
    {
        LibreNmsApiException => true,
        OperationCanceledException => !cancellationToken.IsCancellationRequested,
        _ => false,
    };
}
