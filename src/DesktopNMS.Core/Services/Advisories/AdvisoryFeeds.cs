using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DesktopNMS.Core.Services.Advisories;

internal sealed partial class AdvisoryFeeds(HttpClient http, TimeProvider time, TimeSpan nvdInterval)
{
    private const string NvdEndpoint = "https://services.nvd.nist.gov/rest/json/cves/2.0";
    private const string CpeEndpoint = "https://services.nvd.nist.gov/rest/json/cpes/2.0";
    private const string CpeMatchEndpoint = "https://services.nvd.nist.gov/rest/json/cpematch/2.0";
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
        TypeInfoResolver = FeedJson.Default,
    };

    internal async Task<NvdLookup> LookupAsync(
        NvdApplicability applicability, NvdLookup resume, Action<NvdLookup> checkpoint, CancellationToken token)
    {
        var records = resume.Advisories.ToBuilder();
        var seen = records.Select(advisory => advisory.Id).ToHashSet(StringComparer.Ordinal);
        var total = resume.TotalResults;
        while (total is null || records.Count < total)
        {
            var page = await GetNvdPageAsync(applicability, records.Count, token).ConfigureAwait(false);
            if (page is null)
            {
                return new NvdLookup(total, records.ToImmutable(), applicability);
            }

            if ((total is not null && total != page.TotalResults) ||
                page.Advisories.Any(advisory => !seen.Add(advisory.Id)))
            {
                var restart = NvdLookup.Empty with { Applicability = applicability };
                checkpoint(restart);
                return restart;
            }

            total = page.TotalResults;
            records.AddRange(page.Advisories);
            checkpoint(new NvdLookup(total, records.ToImmutable(), applicability));
        }

        return new NvdLookup(total, records.ToImmutable(), applicability);
    }

    internal async Task<ImmutableArray<CpeIdentity>?> GetCatalogueAsync(CpeProduct product, CancellationToken token)
    {
        if (product.Part is not ("a" or "h" or "o") ||
            !CpeName().IsMatch(product.Vendor) || !CpeName().IsMatch(product.Product))
        {
            return null;
        }

        var uri = $"{CpeEndpoint}?cpeMatchString={Uri.EscapeDataString(product.CatalogueQuery)}&resultsPerPage=2000";
        var entries = await GetPagesAsync<CpeResponse, CpeEntry>(uri, token).ConfigureAwait(false);
        return entries is { } catalogue
            ? [.. catalogue.Where(entry => entry?.Cpe is { Deprecated: false })
                .Select(entry => CpeIdentity.Read(entry.Cpe.CpeName)).OfType<CpeIdentity>()
                .Where(cpe => cpe.Product == product && cpe.Version is not ("*" or "-") &&
                    cpe.Fields.Skip(5).All(field => field == "*"))]
            : null;
    }

    internal async Task<NvdApplicability?> GetApplicabilityAsync(CpeIdentity identity, CancellationToken token)
    {
        var uri = $"{CpeMatchEndpoint}?matchStringSearch={Uri.EscapeDataString(identity.Name)}&resultsPerPage=200";
        var entries = await GetPagesAsync<CpeMatchResponse, CpeMatchEntry>(uri, token).ConfigureAwait(false);
        if (entries is not { } criteria)
        {
            return null;
        }

        var included = ImmutableHashSet.CreateBuilder<Guid>();
        var excluded = ImmutableHashSet.CreateBuilder<Guid>();
        foreach (var criterion in criteria)
        {
            if (criterion?.MatchString is not { Status: "Active" } entry || entry.Matches.IsDefaultOrEmpty)
            {
                continue;
            }

            var membership = entry.Matches.Any(match => string.Equals(match?.CpeName, identity.Name,
                StringComparison.OrdinalIgnoreCase)) ? included : excluded;
            membership.Add(entry.MatchCriteriaId);
        }

        return new NvdApplicability(identity.Name, included.ToImmutable(), excluded.Except(included).ToImmutableHashSet());
    }

    private async Task<ImmutableArray<TItem>?> GetPagesAsync<TResponse, TItem>(string uri, CancellationToken token)
        where TResponse : class, IPagedResponse<TItem>
    {
        var entries = ImmutableArray.CreateBuilder<TItem>();
        int? total = null;
        while (total is null || entries.Count < total)
        {
            var page = await GetAsync<TResponse>(FormattableString.Invariant($"{uri}&startIndex={entries.Count}"),
                isNvd: true, token).ConfigureAwait(false);
            if (page is null || page.StartIndex != entries.Count || page.TotalResults < entries.Count ||
                (total is not null && total != page.TotalResults) || page.Entries.IsDefault ||
                page.Entries.Length > page.TotalResults - entries.Count ||
                (page.Entries.IsEmpty && entries.Count < page.TotalResults))
            {
                return null;
            }

            total = page.TotalResults;
            entries.AddRange(page.Entries);
        }

        return entries.ToImmutable();
    }

    private async Task<NvdPage?> GetNvdPageAsync(NvdApplicability applicability, int start, CancellationToken token)
    {
        // Every CVE for a product is far larger than those for one release: about 13 MB for 500 IOS XE
        // CVEs. The smaller page keeps each response inside the client's size and time limits.
        var (filter, size) = applicability.Inferred
            ? ($"virtualMatchString={Uri.EscapeDataString(CpeIdentity.Read(applicability.CpeName)!.Product.CatalogueQuery)}", 500)
            : ($"cpeName={Uri.EscapeDataString(applicability.CpeName)}", 2000);
        var uri = FormattableString.Invariant($"{NvdEndpoint}?{filter}&startIndex={start}&resultsPerPage={size}");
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

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._/()+&-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CpeName();

    private interface IPagedResponse<T>
    {
        int StartIndex { get; }
        int TotalResults { get; }
        ImmutableArray<T> Entries { get; }
    }

    private sealed record CpeResponse(int StartIndex, int TotalResults, ImmutableArray<CpeEntry> Products)
        : IPagedResponse<CpeEntry>
    {
        public ImmutableArray<CpeEntry> Entries => Products;
    }

    private sealed record CpeEntry(CpeRecord Cpe);
    private sealed record CpeRecord(string CpeName, bool Deprecated);

    private sealed record CpeMatchResponse(int StartIndex, int TotalResults, ImmutableArray<CpeMatchEntry> MatchStrings)
        : IPagedResponse<CpeMatchEntry>
    {
        public ImmutableArray<CpeMatchEntry> Entries => MatchStrings;
    }

    private sealed record CpeMatchEntry(CpeMatchRecord MatchString);
    private sealed record CpeMatchRecord(
        Guid MatchCriteriaId, string Status, ImmutableArray<CpeMatchName> Matches = default);
    private sealed record CpeMatchName(string CpeName);

    private sealed record NvdResponse(int StartIndex, int TotalResults, ImmutableArray<NvdEntry> Vulnerabilities);

    private sealed record NvdEntry(NvdCve Cve);

    private sealed record NvdCve(
        string Id,
        DateTime Published,
        DateTime LastModified,
        ImmutableArray<Description> Descriptions,
        ImmutableArray<Reference> References,
        Dictionary<string, JsonElement>? Metrics = null,
        ImmutableArray<NvdConfiguration> Configurations = default,
        string? VulnStatus = null)
    {
        internal NvdAdvisory ToAdvisory() => new(
            Id, Descriptions.FirstOrDefault(d => d?.Lang == "en")?.Value, Published, LastModified,
            [.. ExtractScores(Metrics)],
            [.. References.Select(r => r?.Url).OfType<string>()
                .Where(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                .Distinct(StringComparer.Ordinal)],
            Configurations.IsDefault ? [] : Configurations, VulnStatus);

        // NVD includes non-CVSS entries under cve.metrics (for example ssvcV203), so read
        // metrics as raw JSON and extract only entries carrying cvssData.
        private static IEnumerable<AdvisoryScore> ExtractScores(Dictionary<string, JsonElement>? metrics)
        {
            if (metrics is null)
            {
                yield break;
            }

            foreach (var entry in metrics.Values)
            {
                if (entry.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var item in entry.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object ||
                        !item.TryGetProperty("cvssData", out var cvssElement) ||
                        cvssElement.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var version = TryGetString(cvssElement, "version");
                    if (string.IsNullOrEmpty(version) ||
                        !cvssElement.TryGetProperty("baseScore", out var scoreElement) ||
                        scoreElement.ValueKind != JsonValueKind.Number ||
                        !scoreElement.TryGetDouble(out var baseScore) ||
                        baseScore is < 0 or > 10)
                    {
                        continue;
                    }

                    var severity = TryGetString(cvssElement, "baseSeverity") ?? TryGetString(item, "baseSeverity");
                    yield return new AdvisoryScore(version, baseScore, severity);
                }
            }
        }

        private static string? TryGetString(JsonElement element, string propertyName) =>
            element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null;
    }

    private sealed record Description(string Lang, string Value);
    private sealed record Reference(string Url);
    private sealed record KevResponse(DateTimeOffset DateReleased, int Count, ImmutableArray<KevEntry> Vulnerabilities);
    private sealed record KevEntry(string CveID, DateOnly DateAdded);

    /// <summary>
    /// Source-generated metadata for the NVD and CISA KEV responses (#188). They hold
    /// immutable collections, which the reflection serialiser can't handle under iOS's
    /// full AOT compilation.
    /// </summary>
    [JsonSerializable(typeof(CpeResponse))]
    [JsonSerializable(typeof(CpeMatchResponse))]
    [JsonSerializable(typeof(NvdResponse))]
    [JsonSerializable(typeof(KevResponse))]
    private sealed partial class FeedJson : JsonSerializerContext;
}
