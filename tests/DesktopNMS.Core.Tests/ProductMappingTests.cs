using System.Text;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Services.Advisories;
using Xunit;
using static DesktopNMS.Core.Tests.AdvisoryFeedTests;

namespace DesktopNMS.Core.Tests;

/// <summary>Definitions that map application CPEs, several products per OS, other NVD names and caveats.</summary>
public sealed class ProductMappingTests : IDisposable
{
    private const string Definitions = """
        {
          "schemaVersion": 1,
          "feedVersion": "1.0.0",
          "entries": {
            "exampleos": {
              "displayName": "ExampleOS", "manufacturer": "Example",
              "products": [{"part": "o", "vendor": "example", "product": "exampleos"}],
              "versionPatterns": [{"pattern": "^(?<version>[0-9a-z.]+)$"}]
            }
          },
          "productMappings": {
            "examplewall": {
              "displayName": "Example Wall", "manufacturer": "Example",
              "mappings": [
                {
                  "name": "Example Wall X1", "hardwarePrefixes": ["X1"],
                  "product": {"part": "o", "vendor": "example", "product": "x1_firmware"},
                  "versionPatterns": [{"pattern": "^(?<version>[0-9.]+)"}]
                },
                {
                  "name": "Example Wall", "hardwarePrefixes": ["Virtual", "Y"],
                  "product": {"part": "a", "vendor": "example", "product": "wall"},
                  "versionPatterns": [
                    {"pattern": "^R(?<major>[0-9]+)(?:-(?<minor>[0-9]+))?", "versionFormat": "{major}.{minor}"},
                    {"pattern": "^(?<version>[0-9.]+)"}
                  ],
                  "caveats": ["patch-level-not-reported", "a-later-caveat"]
                }
              ]
            }
          },
          "productNames": [
            {
              "product": {"part": "a", "vendor": "example", "product": "wall"},
              "alsoKnownAs": [{"part": "a", "vendor": "old", "product": "wall//fw"}]
            }
          ]
        }
        """;

    private readonly string _directory = Directory.CreateTempSubdirectory("dashynms-mappings-").FullName;

    [Theory]
    [InlineData("17.3", "17.3.0", 0)]
    [InlineData("v2.7.2", "2.7.2", 0)]
    [InlineData("9.1(7)", "9.1.10", -1)]
    [InlineData("10.06.0170", "10.6.171", -1)]
    [InlineData("99999999999999999999", "100000000000000000000", -1)]
    [InlineData("15.2(4)m5", "15.2(4)m3", 1)]
    [InlineData("17.3.1a", "17.3.2", -1)]
    [InlineData("17.3.1a", "17.3.1", null)]
    [InlineData("15.2(4)e", "15.2(4)m", null)]
    public void Orders_versions_only_when_their_numbers_settle_it(string left, string right, int? expected)
    {
        Assert.Equal(expected, FirmwareVersion.Compare(left, right));
        Assert.Equal(-expected, FirmwareVersion.Compare(right, left));
    }

    [Theory]
    [InlineData("x1-pro", "2.4", "cpe:2.3:o:example:x1_firmware", "2.4", null)]
    [InlineData("Virtual machine", "R81-20 build 5", "cpe:2.3:a:example:wall", "81.20", null)]
    [InlineData("virtual", "R81", null, null, "could not be parsed")]
    [InlineData("Z9", "2.4", null, null, "Hardware model")]
    [InlineData("virtual", "", null, null, "missing")]
    public void Picks_the_first_product_whose_model_and_version_match(
        string hardware, string version, string? cpe, string? release, string? reason)
    {
        var preview = VulnerabilityMappingPreview.From(Load(Definitions), "ExampleWall", hardware, version);

        Assert.Equal((cpe, release, cpe is not null), (preview.Cpe, preview.Version, preview.IsMapped));
        if (reason is null)
        {
            Assert.Null(preview.Reason);
        }
        else
        {
            Assert.Contains(reason, preview.Reason, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Coverage_lists_models_other_names_and_caveats_including_unknown_ones()
    {
        var coverage = VulnerabilityDefinitionCoverage.From(Load(Definitions));

        Assert.Equal(["examplewall", "exampleos"], coverage.Select(item => item.OperatingSystem));
        Assert.All(coverage, item => Assert.False(item.IsCustom));
        var wall = coverage[0].Products[1];
        Assert.Equal(["virtual", "y"], wall.Hardware.ToArray());
        Assert.True(wall.HardwareIsPrefix);
        Assert.Equal([@"cpe:2.3:a:old:wall\/\/fw"], wall.OtherNames.ToArray());
        Assert.Equal([VulnerabilityCaveat.PatchLevelNotReported, VulnerabilityCaveat.Other], wall.Caveats.ToArray());
        Assert.Empty(coverage[1].Products[0].Hardware);
        Assert.Equal(2, Load(Definitions).ToMetadata().SupportedOsCount);
    }

    [Fact]
    public void A_custom_file_replaces_an_os_whichever_format_either_side_uses()
    {
        const string overlay = """
            {
              "schemaVersion": 1,
              "entries": {
                "examplewall": {
                  "displayName": "My Wall", "manufacturer": "Example",
                  "products": [{"part": "o", "vendor": "example", "product": "mywall"}],
                  "versionPatterns": [{"pattern": "^(?<version>.+)$"}]
                }
              },
              "productMappings": {
                "exampleos": {
                  "displayName": "My OS", "manufacturer": "Example",
                  "mappings": [{
                    "name": "My OS",
                    "product": {"part": "a", "vendor": "example", "product": "myos"},
                    "versionPatterns": [{"pattern": "^(?<version>.+)$"}]
                  }]
                }
              }
            }
            """;
        var merged = Load(Definitions).WithCustomOverrides(VulnerabilityDefinitionCatalogue.Load(
            Encoding.UTF8.GetBytes(overlay), VulnerabilityDefinitionSource.BundledWithCustomOverrides, isCustomOverlay: true));

        Assert.Equal("cpe:2.3:o:example:mywall", VulnerabilityMappingPreview.From(merged, "examplewall", null, "1.0").Cpe);
        Assert.Equal("cpe:2.3:a:example:myos", VulnerabilityMappingPreview.From(merged, "exampleos", null, "1.0").Cpe);
        Assert.Equal(2, merged.SupportedOsCount);
        Assert.All(VulnerabilityDefinitionCoverage.From(merged), item => Assert.True(item.IsCustom));
    }

    [Theory]
    [InlineData("\"versionFormat\": \"{major}.{minor}\"", "\"versionFormat\": \"{major}.{patch}\"")]
    [InlineData("\"versionFormat\": \"{major}.{minor}\"", "\"versionFormat\": \"{major}.{minor}.{other}\"")]
    [InlineData("\"product\": \"wall\"},\n          \"versionPatterns\"", "\"product\": \"wa*ll\"},\n          \"versionPatterns\"")]
    [InlineData("[\"X1\"]", "[\" \"]")]
    public void Refuses_an_invalid_mapping(string valid, string invalid)
    {
        Assert.Contains(valid, Definitions, StringComparison.Ordinal);

        Assert.Throws<InvalidDataException>(() => Load(Definitions.Replace(valid, invalid, StringComparison.Ordinal)));
    }

    [Theory]
    // Within the range, at the fixed release and past it.
    [InlineData("2.6", DeviceAdvisoryStatus.PotentialMatches)]
    [InlineData("2.7.0", DeviceAdvisoryStatus.NoKnownMatches)]
    [InlineData("2.10", DeviceAdvisoryStatus.NoKnownMatches)]
    public async Task Compares_an_unlisted_application_release_under_every_name(string version, DeviceAdvisoryStatus expected)
    {
        var requests = new List<string>();
        using var http = new HttpClient(new FeedHandler((request, _) =>
        {
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            requests.Add(query);
            return Task.FromResult(Ok(request.RequestUri.AbsolutePath switch
            {
                "/rest/json/cpes/2.0" => CpeCatalogue(),
                // Only the old name has a CVE with a range.
                "/rest/json/cves/2.0" when query.Contains(":old:", StringComparison.Ordinal) =>
                    Cves(@"cpe:2.3:a:old:wall\/\/fw:*:*:*:*:*:*:*:*", "2.7"),
                "/rest/json/cves/2.0" => """{"startIndex":0,"totalResults":0,"vulnerabilities":[]}""",
                _ => KevFeed,
            }));
        }));
        using var service = await RefreshAsync(http, [
            new Device { DeviceId = 1, Os = "examplewall", Hardware = "Virtual", Version = version },
            new Device { DeviceId = 2, Os = "examplewall", Hardware = "Virtual", Version = "1.0" },
        ]);

        var result = service.Snapshot.Devices[0];
        Assert.Equal(expected, result.Status);
        Assert.True(result.IsCurrent);
        Assert.Equal([VulnerabilityCaveat.PatchLevelNotReported, VulnerabilityCaveat.Other, VulnerabilityCaveat.ReleaseNotListed],
            result.Caveats.ToArray());
        Assert.Equal(DeviceAdvisoryStatus.PotentialMatches, service.Snapshot.Devices[1].Status);

        // Both releases share one read of each name's CVEs, and neither release is sent.
        Assert.Equal(2, requests.Count(query => query.Contains("virtualMatchString", StringComparison.Ordinal)));
        Assert.Contains(requests, query => query.StartsWith(@"?virtualMatchString=cpe:2.3:a:old:wall\/\/fw:*:", StringComparison.Ordinal));
        Assert.DoesNotContain(requests, query => query.Contains("cpeName", StringComparison.Ordinal));

        // A restart reads the comparison back from the cache.
        using var offline = new HttpClient(new FeedHandler((_, _) => throw new HttpRequestException()));
        using var store = await StoreAsync(offline);
        using var restarted = new AdvisoryRefreshService(_directory, "account", "server",
            new AdvisoryFeeds(offline, TimeProvider.System, TimeSpan.Zero), TimeProvider.System, store);
        restarted.UpdateVisibleDevices([new Device { DeviceId = 1, Os = "examplewall", Hardware = "Virtual", Version = version }], true);
        Assert.Equal(expected, Assert.Single(restarted.Snapshot.Devices).Status);
    }

    [Theory]
    [InlineData("example", DeviceAdvisoryStatus.PotentialMatches)]
    [InlineData("old", DeviceAdvisoryStatus.DataUnavailable)]
    public async Task A_failed_name_keeps_the_other_names_matches_and_never_reports_none(
        string answering, DeviceAdvisoryStatus expected)
    {
        // Only the main name has a CVE, so the old name answering alone finds nothing.
        using var http = new HttpClient(new FeedHandler((request, _) =>
        {
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            return Task.FromResult(request.RequestUri.AbsolutePath switch
            {
                "/rest/json/cpes/2.0" => Ok(CpeCatalogue()),
                "/rest/json/cves/2.0" when !query.Contains($":{answering}:", StringComparison.Ordinal) =>
                    new HttpResponseMessage(System.Net.HttpStatusCode.NotFound),
                "/rest/json/cves/2.0" when answering == "example" => Ok(Cves("cpe:2.3:a:example:wall:*:*:*:*:*:*:*:*", "2.0")),
                "/rest/json/cves/2.0" => Ok("""{"startIndex":0,"totalResults":0,"vulnerabilities":[]}"""),
                _ => Ok(KevFeed),
            });
        }));
        using var service = await RefreshAsync(http,
            [new Device { DeviceId = 1, Os = "examplewall", Hardware = "Virtual", Version = "1.0" }]);

        var result = Assert.Single(service.Snapshot.Devices);
        Assert.Equal(expected, result.Status);
        Assert.False(result.IsCurrent);
        Assert.NotNull(result.StatusReason);
        Assert.True(service.Snapshot.HasPartialCoverage);
    }

    [Fact]
    public async Task A_match_beside_a_name_nvd_cannot_identify_is_current_but_partial()
    {
        // Two candidate products that both lack the release can't be told apart; the other name still matches.
        const string product = """{"part": "o", "vendor": "example", "product": "exampleos"}""";
        var definitions = Definitions
            .Replace($"[{product}]", $$"""[{{product}}, {"part": "o", "vendor": "example", "product": "secondos"}]""", StringComparison.Ordinal)
            .Replace("\"productNames\": [", $$"""
                "productNames": [
                {"product": {{product}}, "alsoKnownAs": [{"part": "o", "vendor": "old", "product": "exampleos"}]},
                """, StringComparison.Ordinal);
        using var http = Nvd("cpe:2.3:o:old:exampleos:*:*:*:*:*:*:*:*", "2.0");
        using var service = await RefreshAsync(http, [new Device { DeviceId = 1, Os = "exampleos", Version = "1.0" }], definitions);

        var result = Assert.Single(service.Snapshot.Devices);
        Assert.Equal(DeviceAdvisoryStatus.PotentialMatches, result.Status);
        Assert.NotNull(result.StatusReason);
        Assert.True(result.IsCurrent);
        Assert.True(service.Snapshot.HasPartialCoverage);
    }

    [Fact]
    public async Task A_product_that_gains_a_name_keeps_showing_its_earlier_evidence()
    {
        const string listed = "cpe:2.3:o:example:exampleos:1.0:*:*:*:*:*:*:*";
        using var http = new HttpClient(new FeedHandler((request, _) => Task.FromResult(Ok(request.RequestUri!.AbsolutePath switch
        {
            "/rest/json/cpes/2.0" => CpeCatalogue(listed),
            "/rest/json/cpematch/2.0" => CpeMatches(),
            "/rest/json/cves/2.0" => Cves(listed, null),
            _ => KevFeed,
        }))));
        Device[] devices = [new Device { DeviceId = 1, Os = "exampleos", Version = "1.0" }];
        using (var service = await RefreshAsync(http, devices))
        {
            Assert.True(Assert.Single(service.Snapshot.Devices).IsCurrent);
        }

        var renamed = Definitions.Replace("\"productNames\": [", """
            "productNames": [
            {
              "product": {"part": "o", "vendor": "example", "product": "exampleos"},
              "alsoKnownAs": [{"part": "o", "vendor": "old", "product": "exampleos"}]
            },
            """, StringComparison.Ordinal);
        using var offline = new HttpClient(new FeedHandler((_, _) => throw new HttpRequestException()));
        using var store = await StoreAsync(offline, renamed);
        using var restarted = new AdvisoryRefreshService(_directory, "account", "server",
            new AdvisoryFeeds(offline, TimeProvider.System, TimeSpan.Zero), TimeProvider.System, store);
        restarted.UpdateVisibleDevices(devices, true);
        await restarted.RefreshAsync();

        var result = Assert.Single(restarted.Snapshot.Devices);
        Assert.Equal(DeviceAdvisoryStatus.PotentialMatches, result.Status);
        Assert.False(result.IsCurrent);
    }

    [Theory]
    [InlineData("1.0", DeviceAdvisoryStatus.PotentialMatches)]
    [InlineData("1.0b", DeviceAdvisoryStatus.Unresolved)]
    public async Task Compares_an_unlisted_firmware_release_only_when_it_is_dotted_numbers(
        string version, DeviceAdvisoryStatus expected)
    {
        using var http = Nvd("cpe:2.3:o:example:exampleos:*:*:*:*:*:*:*:*", "2.0");
        using var service = await RefreshAsync(http, [new Device { DeviceId = 1, Os = "exampleos", Version = version }]);

        Assert.Equal(expected, Assert.Single(service.Snapshot.Devices).Status);
    }

    [Fact]
    public async Task A_model_specific_firmware_product_meets_the_cves_hardware_condition()
    {
        using var http = Nvd("cpe:2.3:o:example:x1_firmware:*:*:*:*:*:*:*:*", "2.0", hardware: "cpe:2.3:h:example:x1:-:*:*:*:*:*:*:*");
        using var service = await RefreshAsync(http,
            [new Device { DeviceId = 1, Os = "examplewall", Hardware = "X1", Version = "1.0" }]);

        Assert.Equal(AdvisoryApplicability.PotentialMatch,
            Assert.Single(Assert.Single(service.Snapshot.Devices).Advisories).Applicability);
    }

    [Fact]
    public void An_unlisted_release_outside_the_range_is_ruled_out_before_other_attributes_matter()
    {
        const string lts = "cpe:2.3:a:example:wall:*:*:*:*:lts:*:*:*";

        Assert.Null(Match("3.0", lts));
        Assert.Equal(AdvisoryApplicability.Unresolved, Match("1.0", lts)?.Applicability);

        // The same goes for an update that the device doesn't report.
        const string servicePack = "cpe:2.3:a:example:wall:*:sp1:*:*:*:*:*:*";
        Assert.Null(Match("3.0", servicePack));
        Assert.Equal(AdvisoryApplicability.Unresolved, Match("1.0", servicePack)?.Applicability);

        static DeviceAdvisory? Match(string version, string criteria)
        {
            var release = new CpeProduct("a", "example", "wall").Release(version, null)!;
            var advisory = new NvdAdvisory("CVE-2099-3001", null, default, default, [], [],
                [new NvdConfiguration([new NvdNode("OR", [new NvdCriterion(criteria, true, VersionEndExcluding: "2.0")])])]);
            return AdvisoryMatcher.Match(null, release, new NvdApplicability(release.Name, [], [], Inferred: true), advisory, null);
        }
    }

    private const string KevFeed = """
        {"dateReleased":"2099-01-04T00:00:00Z","count":1,
         "vulnerabilities":[{"cveID":"CVE-2099-1001","dateAdded":"2099-01-03"}]}
        """;

    private static VulnerabilityDefinitionCatalogue Load(string json) =>
        VulnerabilityDefinitionCatalogue.Load(Encoding.UTF8.GetBytes(json), VulnerabilityDefinitionSource.Remote);

    private static HttpClient Nvd(string criteria, string fixedIn, string? hardware = null) =>
        new(new FeedHandler((request, _) => Task.FromResult(Ok(request.RequestUri!.AbsolutePath switch
        {
            "/rest/json/cpes/2.0" => CpeCatalogue(),
            "/rest/json/cves/2.0" => Cves(criteria, fixedIn, hardware),
            _ => KevFeed,
        }))));

    private static string Cves(string criteria, string? fixedIn, string? hardware = null)
    {
        var node = Node($$"""{"criteria":"{{criteria.Replace(@"\", @"\\", StringComparison.Ordinal)}}","vulnerable":true{{(fixedIn is null ? "" : $",\"versionEndExcluding\":\"{fixedIn}\"")}}}""");
        var nodes = hardware is null ? node : node + "," + Node($$"""{"criteria":"{{hardware}}","vulnerable":false}""");
        return $$"""
            {"startIndex":0,"totalResults":1,"vulnerabilities":[{"cve":{
              "id":"CVE-2099-3001","published":"2099-01-01T00:00:00","lastModified":"2099-01-02T00:00:00",
              "descriptions":[],"references":[],
              "configurations":[{"operator":"AND","nodes":[{{nodes}}]}]
              } }]}
            """;

        static string Node(string match) => $$"""{"operator":"OR","negate":false,"cpeMatch":[{{match}}]}""";
    }

    private async Task<VulnerabilityDefinitionStore> StoreAsync(HttpClient http, string definitions = Definitions)
    {
        var custom = Path.Combine(_directory, "custom.json");
        await File.WriteAllTextAsync(custom, definitions);
        var store = new VulnerabilityDefinitionStore(new VulnerabilityDefinitionPaths(
            Path.Combine(_directory, "definitions.json"), Path.Combine(_directory, "definitions")), http);
        await store.ConfigureAsync(new VulnerabilityDefinitionOptions { AutoRefresh = false, CustomDefinitionsPath = custom });
        return store;
    }

    private async Task<AdvisoryRefreshService> RefreshAsync(
        HttpClient http, Device[] devices, string definitions = Definitions)
    {
        using var store = await StoreAsync(http, definitions);
        Assert.NotEmpty(store.GetCoverage());
        Assert.True(store.PreviewMapping("exampleos", null, "1.0").IsMapped);
        var service = new AdvisoryRefreshService(_directory, "account", "server",
            new AdvisoryFeeds(http, TimeProvider.System, TimeSpan.Zero), TimeProvider.System, store);
        service.EnableAfterDisclosure();
        service.UpdateVisibleDevices(devices, true);
        await service.RefreshAsync();
        return service;
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
