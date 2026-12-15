using DesktopNMS.Core.Api;
using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Graylog;

/// <summary>How many messages fell in one slice of a window.</summary>
public sealed record GraylogWindowBucket(DateTime StartUtc, long Count);

/// <summary>A Graylog search over a fixed UTC window, and how much of it was read.</summary>
/// <param name="Count">Messages in the window. Counted, not read, so it can be far more than <see cref="Messages"/>.</param>
/// <param name="Buckets">The window cut into equal slices, oldest first; each message counts once, in the later slice when it falls on an edge.</param>
/// <param name="Messages">The messages read, all inside the window: the newest, or the oldest when <see cref="NewestRead"/> is false.</param>
/// <param name="NewestRead">
/// False when the window ends so long ago that its newest messages are past
/// the furthest Graylog pages to; the oldest were read instead.
/// </param>
public sealed record GraylogWindowSearchResult(long Count, IReadOnlyList<GraylogWindowBucket> Buckets, IReadOnlyList<GraylogMessage> Messages, bool NewestRead)
{
    /// <summary>Every message in the window was read.</summary>
    public bool IsComplete => Messages.Count >= Count;
}

/// <summary>
/// Searches Graylog over a window that may have ended in the past, though its
/// API only searches back from now (core#157). The rules are the MCP server's
/// tested ones, moved here so desktop, mobile and MCP agree.
/// </summary>
/// <remarks>
/// <para>
/// Each edge of the window becomes "seconds back from now", and the count up to
/// each edge is asked for at once; each difference is a slice's count. The
/// messages after the window are then skipped by offset, so the page read is the
/// window's newest. Past <see cref="MaxOffset"/>, Graylog won't page that far,
/// so the window's oldest are read instead and the result says so.
/// </para>
/// <para>
/// Messages arrive while the counts are taken, so a few may land either side of
/// an edge; every message returned is checked against the window itself.
/// </para>
/// </remarks>
public static class GraylogWindowSearch
{
    /// <summary>Messages read for a window.</summary>
    public const int PageSize = 150;

    /// <summary>The furthest offset Graylog's default index settings page to.</summary>
    public const int MaxOffset = 10_000;

    /// <summary>A window ending this close to now is treated as ending now, so the newest messages aren't cut by the clock moving on.</summary>
    public static readonly TimeSpan NowSlack = TimeSpan.FromMinutes(2);

    /// <param name="query">A Graylog query, such as <see cref="GraylogQuery.BuildSimpleQuery"/> for a device.</param>
    /// <param name="filter">A stream filter (<see cref="GraylogQuery.StreamFilter"/>), or null for every stream.</param>
    /// <param name="nowUtc">Now, as the caller's clock has it; Graylog's ranges count back from it.</param>
    /// <param name="buckets">How many slices to count the window in; at least one.</param>
    /// <param name="pageSize">How many messages to read; 0 counts only.</param>
    /// <exception cref="GraylogApiException">Graylog refused or failed a request.</exception>
    public static async Task<GraylogWindowSearchResult> SearchAsync(
        IGraylogApi graylog,
        string query,
        string? filter,
        DateTime startUtc,
        DateTime endUtc,
        DateTime nowUtc,
        int buckets = 1,
        int pageSize = PageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graylog);
        ArgumentOutOfRangeException.ThrowIfLessThan(buckets, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(pageSize);
        if (endUtc <= startUtc)
        {
            throw new ArgumentException("The window must end after it starts.", nameof(endUtc));
        }

        var endsNow = endUtc >= nowUtc - NowSlack;
        var width = (endUtc - startUtc) / buckets;
        var edges = Enumerable.Range(0, buckets + 1)
            .Select(i => i == buckets && endsNow ? 0 : SecondsBack(nowUtc, startUtc + (width * i)))
            .ToArray();

        var totals = await Task.WhenAll(edges.Select(seconds => CountBackAsync(graylog, query, seconds, filter, cancellationToken))).ConfigureAwait(false);
        var count = Math.Max(0, totals[0] - totals[buckets]);
        var slices = Enumerable.Range(0, buckets)
            .Select(i => new GraylogWindowBucket(startUtc + (width * i), Math.Max(0, totals[i] - totals[i + 1])))
            .ToList();

        List<GraylogMessage> read = [];
        var newestRead = true;
        if (count > 0 && pageSize > 0)
        {
            var newer = totals[buckets];
            newestRead = newer + pageSize <= MaxOffset;
            var page = newestRead
                ? await graylog.SearchAsync(query, edges[0], pageSize, (int)newer, "timestamp:desc", filter, cancellationToken).ConfigureAwait(false)
                : await graylog.SearchAsync(query, edges[0], pageSize, 0, "timestamp:asc", filter, cancellationToken).ConfigureAwait(false);
            read = page.Messages.Select(m => m.Message).Where(m => InWindow(m, startUtc, endUtc, endsNow)).ToList();
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new GraylogWindowSearchResult(count, slices, read, newestRead);
    }

    /// <summary>How many messages match from <paramref name="seconds"/> ago to now - one row asked for, only the total kept.</summary>
    private static async Task<long> CountBackAsync(IGraylogApi graylog, string query, int seconds, string? filter, CancellationToken cancellationToken)
    {
        // Graylog reads a range of 0 as all time, so "from now to now" is answered here.
        if (seconds <= 0)
        {
            return 0;
        }

        var result = await graylog.SearchAsync(query, seconds, 1, 0, null, filter, cancellationToken).ConfigureAwait(false);
        return result.TotalResults;
    }

    /// <summary>Whole seconds back from now to a time, rounded up so the time itself is inside the range.</summary>
    private static int SecondsBack(DateTime now, DateTime at)
        => (int)Math.Min(int.MaxValue, Math.Max(0, Math.Ceiling((now - at).TotalSeconds)));

    /// <summary>
    /// From the start up to, not including, the end - as the count has it - unless
    /// the window ends now. A message without a timestamp is kept: Graylog
    /// matched it for the window it was asked about.
    /// </summary>
    private static bool InWindow(GraylogMessage message, DateTime startUtc, DateTime endUtc, bool endsNow)
        => message.Timestamp is not { } at
           || (at.UtcDateTime >= startUtc && (endsNow || at.UtcDateTime < endUtc));
}
