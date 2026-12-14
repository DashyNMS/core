using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DesktopNMS.Core.Services.Advisories;

internal sealed partial class AdvisoryFeeds(HttpClient http, TimeProvider time, TimeSpan nvdInterval)
{
    private const string NvdEndpoint = "https://services.nvd.nist.gov/rest/json/cves/2.0";
    private const string KevEndpoint = "https://www.cisa.gov/sites/default/files/feeds/known_exploited_vulnerabilities.json";
    private readonly SemaphoreSlim _nvdGate = new(1, 1);
    private DateTimeOffset _nextNvdRequest;

    internal static AdvisoryFeeds Public { get; } = new(
        new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = 32 * 1024 * 1024,
        },
        TimeProvider.System, TimeSpan.FromSeconds(6));

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
    };

    internal async Task<NvdLookup> LookupAsync(
        AdvisoryQuery query, NvdLookup resume, Action<NvdLookup> checkpoint, CancellationToken token)
    {
        var records = resume.Advisories.ToBuilder();
        var seen = records.Select(advisory => advisory.Id).ToHashSet(StringComparer.Ordinal);
        var total = resume.TotalResults;
        while (total is null || records.Count < total)
        {
            var page = await GetNvdPageAsync(query, records.Count, token).ConfigureAwait(false);
            if (page is null)
            {
                return new NvdLookup(total, records.ToImmutable());
            }

            if ((total is not null && total != page.TotalResults) ||
                page.Advisories.Any(advisory => !seen.Add(advisory.Id)))
            {
                checkpoint(NvdLookup.Empty);
                return NvdLookup.Empty;
            }

            total = page.TotalResults;
            records.AddRange(page.Advisories);
            checkpoint(new NvdLookup(total, records.ToImmutable()));
        }

        return new NvdLookup(total, records.ToImmutable());
    }

    private async Task<NvdPage?> GetNvdPageAsync(AdvisoryQuery query, int start, CancellationToken token)
    {
        if (query.Product.Part is not ("a" or "h" or "o") ||
            !CpeName().IsMatch(query.Product.Vendor) || !CpeName().IsMatch(query.Product.Product) ||
            !CpeVersion().IsMatch(query.Version))
        {
            return null;
        }

        var uri = FormattableString.Invariant(
            $"{NvdEndpoint}?virtualMatchString={Uri.EscapeDataString(query.VirtualMatchString)}&startIndex={start}&resultsPerPage=2000");
        var page = await GetAsync<NvdResponse>(uri, isNvd: true, token).ConfigureAwait(false);
        if (page is null || page.StartIndex != start || page.TotalResults < 0 ||
            page.Vulnerabilities.IsDefault || page.Vulnerabilities.Length > Math.Max(0, page.TotalResults - start) ||
            (page.Vulnerabilities.IsEmpty && start < page.TotalResults) ||
            page.Vulnerabilities.Any(v => v?.Cve is null || !IsCveId(v.Cve.Id)))
        {
            return null;
        }

        return new NvdPage(page.TotalResults, [.. page.Vulnerabilities.Select(v => v.Cve.ToAdvisory())]);
    }

    internal async Task<KevCatalogue?> GetKevAsync(CancellationToken token)
    {
        var response = await GetAsync<KevResponse>(KevEndpoint, isNvd: false, token).ConfigureAwait(false);
        if (response is null || response.Vulnerabilities.IsDefaultOrEmpty ||
            response.Count != response.Vulnerabilities.Length)
        {
            return null;
        }

        var entries = ImmutableDictionary.CreateBuilder<string, DateOnly>(StringComparer.Ordinal);
        foreach (var entry in response.Vulnerabilities)
        {
            if (entry is null || !IsCveId(entry.CveID) || !entries.TryAdd(entry.CveID, entry.DateAdded))
            {
                return null;
            }
        }

        return new KevCatalogue(response.DateReleased, time.GetUtcNow(), entries.ToImmutable());
    }

    private async Task<T?> GetAsync<T>(string uri, bool isNvd, CancellationToken token) where T : class
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            TimeSpan? retryAfter = null;
            try
            {
                using var response = await SendAsync(uri, isNvd, token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return await response.Content.ReadFromJsonAsync<T>(Json, token).ConfigureAwait(false);
                }

                if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout) &&
                    (int)response.StatusCode is not (>= 500 and < 600))
                {
                    return null;
                }

                retryAfter = response.Headers.RetryAfter?.Delta ??
                    response.Headers.RetryAfter?.Date - time.GetUtcNow();
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException ||
                                       ex is OperationCanceledException && !token.IsCancellationRequested)
            {
            }
            catch (JsonException)
            {
                return null;
            }

            var delay = retryAfter ?? nvdInterval * (1 << attempt);
            if (attempt < 2 && delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, time, token).ConfigureAwait(false);
            }
        }

        return null;
    }

    private async Task<HttpResponseMessage> SendAsync(string uri, bool isNvd, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!isNvd)
        {
            return await http.GetAsync(uri, token).ConfigureAwait(false);
        }

        await _nvdGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var wait = _nextNvdRequest - time.GetUtcNow();
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, time, token).ConfigureAwait(false);
            }

            try
            {
                var response = await http.GetAsync(uri, token).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                {
                    var retryAt = response.Headers.RetryAfter?.Date ??
                        time.GetUtcNow() + (response.Headers.RetryAfter?.Delta ?? nvdInterval);
                    if (retryAt > _nextNvdRequest)
                    {
                        _nextNvdRequest = retryAt;
                    }
                }

                return response;
            }
            finally
            {
                var earliest = time.GetUtcNow() + nvdInterval;
                if (earliest > _nextNvdRequest)
                {
                    _nextNvdRequest = earliest;
                }
            }
        }
        finally
        {
            _nvdGate.Release();
        }
    }

    private static bool IsCveId(string? value) => value is not null && CveId().IsMatch(value);

    [GeneratedRegex(@"\ACVE-[0-9]{4}-[0-9]{4,}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CveId();

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CpeName();

    [GeneratedRegex(@"\A[0-9][a-z0-9.()_-]{0,39}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CpeVersion();

    private sealed record NvdResponse(int StartIndex, int TotalResults, ImmutableArray<NvdEntry> Vulnerabilities);

    private sealed record NvdEntry(NvdCve Cve);

    private sealed record NvdCve(
        string Id,
        DateTime Published,
        DateTime LastModified,
        ImmutableArray<Description> Descriptions,
        ImmutableArray<Reference> References,
        Dictionary<string, CvssMetric[]>? Metrics = null,
        ImmutableArray<NvdConfiguration> Configurations = default,
        string? VulnStatus = null)
    {
        internal NvdAdvisory ToAdvisory() => new(
            Id, Descriptions.FirstOrDefault(d => d?.Lang == "en")?.Value, Published, LastModified,
            Metrics is null ? [] : [.. Metrics.Values
                .SelectMany(metrics => metrics ?? [])
                .Where(metric => metric?.CvssData is { Version.Length: > 0, BaseScore: >= 0 and <= 10 })
                .Select(metric => new AdvisoryScore(metric.CvssData.Version, metric.CvssData.BaseScore,
                    metric.CvssData.BaseSeverity ?? metric.BaseSeverity))],
            [.. References.Select(r => r?.Url).OfType<string>()
                .Where(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                .Distinct(StringComparer.Ordinal)],
            Configurations.IsDefault ? [] : Configurations, VulnStatus);
    }

    private sealed record Description(string Lang, string Value);
    private sealed record Reference(string Url);
    private sealed record CvssMetric(CvssData CvssData, string? BaseSeverity = null);
    private sealed record CvssData(string Version, double BaseScore, string? BaseSeverity = null);
    private sealed record KevResponse(DateTimeOffset DateReleased, int Count, ImmutableArray<KevEntry> Vulnerabilities);
    private sealed record KevEntry(string CveID, DateOnly DateAdded);
}
