using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DesktopNMS.Core.Services.Advisories;
using Xunit;

namespace DesktopNMS.Core.Tests;

public sealed class AdvisoryFeedTests
{
    internal static readonly Guid RangeId = new("00000000-0000-0000-0000-000000000001");
    internal static readonly Guid NegatedId = new("00000000-0000-0000-0000-000000000002");
    internal const string NxName = @"cpe:2.3:o:cisco:nx-os:7.0\(3\)i7\(8\):*:*:*:*:*:*:*";
    internal const string FixedNxName = @"cpe:2.3:o:cisco:nx-os:7.0\(3\)i7\(9\):*:*:*:*:*:*:*";
    internal static readonly NvdApplicability NxEvidence = new(NxName, [RangeId], [NegatedId]);

    internal static string Fixture => File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "Advisories", "nvd-nxos.json"));

    [Fact]
    public async Task Retries_and_reads_all_pages_with_only_public_query_parameters()
    {
        var requests = new List<string>();
        var rateLimited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
        using var http = new HttpClient(new FeedHandler((request, _) =>
        {
            Assert.Null(request.Headers.Authorization);
            Assert.Equal("services.nvd.nist.gov", request.RequestUri!.Host);
            requests.Add(Uri.UnescapeDataString(request.RequestUri.Query));
            return Task.FromResult(requests.Count switch
            {
                1 => rateLimited,
                2 => Ok(Fixture.Replace("\"totalResults\": 1", "\"totalResults\": 2")),
                _ => Ok(Fixture.Replace("\"totalResults\": 1", "\"totalResults\": 2")
                    .Replace("\"startIndex\": 0", "\"startIndex\": 1")
                    .Replace("CVE-2099-1001", "CVE-2099-1002")),
            });
        }));

        var feeds = new AdvisoryFeeds(http, TimeProvider.System, TimeSpan.Zero);
        var result = await feeds.LookupAsync(NxEvidence, NvdLookup.Empty, _ => { }, CancellationToken.None);

        Assert.True(result.IsComplete);
        Assert.Equal(2, result.Advisories.Length);
        Assert.Equal("Synthetic NX-OS advisory.", result.Advisories[0].Summary);
        Assert.Equal(new DateTime(2099, 1, 3, 3, 4, 5), result.Advisories[0].LastModified);
        Assert.Equal(new AdvisoryScore("3.1", 8.6, "HIGH"), Assert.Single(result.Advisories[0].Scores));
        Assert.Equal("https://example.test/advisory", Assert.Single(result.Advisories[0].References));
        Assert.True(Assert.Single(result.Advisories[0].Configurations).Nodes[1].Negate);
        const string query = @"?cpeName=cpe:2.3:o:cisco:nx-os:7.0\(3\)i7\(8\):*:*:*:*:*:*:*";
        Assert.Equal([query + "&startIndex=0&resultsPerPage=2000", query + "&startIndex=0&resultsPerPage=2000",
            query + "&startIndex=1&resultsPerPage=2000"], requests);
    }

    [Fact]
    public async Task Resumes_a_truncated_response_and_propagates_cancellation()
    {
        using var http = new HttpClient(new FeedHandler((request, _) =>
            Task.FromResult(request.RequestUri!.Query.Contains("startIndex=0", StringComparison.Ordinal)
                ? Ok(Fixture.Replace("\"totalResults\": 1", "\"totalResults\": 2"))
                : Ok("""{"startIndex":1,"totalResults":2,"vulnerabilities":[]}"""))));
        var feeds = new AdvisoryFeeds(http, TimeProvider.System, TimeSpan.Zero);

        var partial = await feeds.LookupAsync(NxEvidence, NvdLookup.Empty, _ => { }, CancellationToken.None);
        Assert.False(partial.IsComplete);
        Assert.Single(partial.Advisories);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            feeds.LookupAsync(NxEvidence, partial, _ => { }, cancellation.Token));
    }

    [Fact]
    public async Task Rejects_invalid_query_without_sending()
    {
        using var http = new HttpClient(new FeedHandler((_, _) => throw new InvalidOperationException()));
        var feeds = new AdvisoryFeeds(http, TimeProvider.System, TimeSpan.Zero);

        var result = await feeds.GetCatalogueAsync(new CpeProduct("o", "cisco:secret", "nx-os"),
            CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task Uses_the_expanded_concrete_names_for_range_membership()
    {
        var identity = CpeIdentity.Read(NxName)!;
        using var http = new HttpClient(new FeedHandler((request, _) =>
        {
            Assert.Equal("/rest/json/cpematch/2.0", request.RequestUri!.AbsolutePath);
            Assert.Contains($"matchStringSearch={NxName}", Uri.UnescapeDataString(request.RequestUri.Query));
            return Task.FromResult(Ok(CpeMatches((RangeId, NxName), (NegatedId, FixedNxName))));
        }));
        var feeds = new AdvisoryFeeds(http, TimeProvider.System, TimeSpan.Zero);

        var evidence = await feeds.GetApplicabilityAsync(identity, CancellationToken.None);

        Assert.NotNull(evidence);
        Assert.Equal(RangeId, Assert.Single(evidence.Included));
        Assert.Equal(NegatedId, Assert.Single(evidence.Excluded));
    }

    internal static string CpeCatalogue(params string[] names) => JsonSerializer.Serialize(new
    {
        startIndex = 0, totalResults = names.Length,
        products = names.Select(name => new { cpe = new { cpeName = name, deprecated = false } }),
    });

    internal static string CpeMatches(params (Guid Id, string Name)[] criteria) => JsonSerializer.Serialize(new
    {
        startIndex = 0, totalResults = criteria.Length,
        matchStrings = criteria.Select(item => new
        {
            matchString = new
            {
                matchCriteriaId = item.Id, status = "Active", matches = new[] { new { cpeName = item.Name } },
            },
        }),
    });

    [Fact]
    public async Task Ignores_non_cvss_metric_entries_such_as_ssvc_in_nvd_responses()
    {
        const string payload = """
            {
              "startIndex": 0,
              "totalResults": 1,
              "vulnerabilities": [
                {
                  "cve": {
                    "id": "CVE-2099-2001",
                    "published": "2099-02-01T00:00:00.000",
                    "lastModified": "2099-02-02T00:00:00.000",
                    "vulnStatus": "Analyzed",
                    "descriptions": [{ "lang": "en", "value": "Synthetic advisory with SSVC metrics." }],
                    "references": [{ "url": "https://example.net/advisory/2001" }],
                    "metrics": {
                      "cvssMetricV31": [
                        {
                          "cvssData": { "version": "3.1", "baseScore": 8.3, "baseSeverity": "HIGH" }
                        }
                      ],
                      "cvssMetricV2": [
                        {
                          "baseSeverity": "MEDIUM",
                          "cvssData": { "version": "2.0", "baseScore": 5.0 }
                        }
                      ],
                      "ssvcV203": [
                        {
                          "source": "00000000-0000-0000-0000-000000000099",
                          "ssvcData": {
                            "version": "2.0.3",
                            "role": "CISA Coordinator",
                            "options": [{ "exploitation": "none" }]
                          }
                        }
                      ],
                      "futureMetricObject": { "score": 0.42 }
                    },
                    "configurations": []
                  }
                }
              ]
            }
            """;

        using var http = new HttpClient(new FeedHandler((_, _) => Task.FromResult(Ok(payload))));
        var feeds = new AdvisoryFeeds(http, TimeProvider.System, TimeSpan.Zero);

        var result = await feeds.LookupAsync(NxEvidence, NvdLookup.Empty, _ => { }, CancellationToken.None);

        Assert.True(result.IsComplete);
        var advisory = Assert.Single(result.Advisories);
        Assert.Equal("CVE-2099-2001", advisory.Id);
        Assert.Equal<AdvisoryScore>(
            [new AdvisoryScore("3.1", 8.3, "HIGH"), new AdvisoryScore("2.0", 5.0, "MEDIUM")],
            advisory.Scores);
    }

    [Fact]
    public async Task Reads_public_kev_catalogue_without_query_parameters()
    {
        using var http = new HttpClient(new FeedHandler((request, _) =>
        {
            Assert.Equal("https://www.cisa.gov/sites/default/files/feeds/known_exploited_vulnerabilities.json",
                request.RequestUri!.AbsoluteUri);
            return Task.FromResult(Ok("""
                {"dateReleased":"2099-01-04T00:00:00Z","count":1,
                 "vulnerabilities":[{"cveID":"CVE-2099-1001","dateAdded":"2099-01-03"}]}
                """));
        }));
        var feeds = new AdvisoryFeeds(http, TimeProvider.System, TimeSpan.Zero);

        var catalogue = await feeds.GetKevAsync(CancellationToken.None);

        Assert.NotNull(catalogue);
        Assert.Equal(new DateOnly(2099, 1, 3), catalogue.Entries["CVE-2099-1001"]);
    }

    internal static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    internal sealed class FeedHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
