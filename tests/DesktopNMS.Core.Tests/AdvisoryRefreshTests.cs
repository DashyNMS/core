using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Services.Advisories;
using Xunit;
using static DesktopNMS.Core.Tests.AdvisoryFeedTests;

namespace DesktopNMS.Core.Tests;

public sealed class AdvisoryRefreshTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("dashynms-advisories-").FullName;
    private readonly TestClock _clock = new();
    private const string Cve = "CVE-2099-1001";
    private const string NextCve = "CVE-2099-1002";
    private const string Kev = """
        {"dateReleased":"2099-01-04T00:00:00Z","count":1,
         "vulnerabilities":[{"cveID":"CVE-2099-1001","dateAdded":"2099-01-03"}]}
        """;

    [Fact]
    public async Task Reports_live_progress_per_due_firmware_lookup_and_kev_phase()
    {
        using var http = new HttpClient(new FeedHandler((request, _) => Task.FromResult(Response(request))));
        using var service = Service(http);
        service.EnableAfterDisclosure();
        service.UpdateVisibleDevices([Nx(1), Nx(2, "7.0(3)I7(9)")], true);

        var updates = new List<AdvisoryRefreshProgress>();
        var progress = new InlineProgress<AdvisoryRefreshProgress>(updates.Add);

        await service.RefreshAsync(manual: false, progress, CancellationToken.None);

        Assert.Equal(3, updates.Count);
        Assert.Equal(new AdvisoryRefreshProgress(0, 2, AdvisoryRefreshPhase.FirmwareLookup, "cisco/nx-os", "7.0(3)i7(8)"), updates[0]);
        Assert.Equal(new AdvisoryRefreshProgress(1, 2, AdvisoryRefreshPhase.FirmwareLookup, "cisco/nx-os", "7.0(3)i7(9)"), updates[1]);
        Assert.Equal(new AdvisoryRefreshProgress(2, 2, AdvisoryRefreshPhase.KevCatalogue), updates[2]);

        // Fresh lookups within the daily interval report no work on automatic polls.
        updates.Clear();
        await service.RefreshAsync(manual: false, progress, CancellationToken.None);
        Assert.Empty(updates);
    }

    private sealed class InlineProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    [Fact]
    public async Task Consent_gates_requests_deduplicates_visible_versions_and_throttles_automatic_refresh()
    {
        var requests = new List<Uri>();
        using var http = new HttpClient(new FeedHandler((request, _) =>
        {
            requests.Add(request.RequestUri!);
            Assert.Empty(request.Headers);
            return Task.FromResult(Response(request));
        }));
        using var service = Service(http);
        Device[] devices =
        [
            Nx(12),
            Nx(13, " 7.0(3)i7(8) "),
            Nx(14, "7.0(3)I7(8) raw secret"),
            new() { DeviceId = 15, Os = "unmapped", Version = "99.2.3" },
            Nx(16, "v7.0(3)I7(8)"),
        ];

        service.UpdateVisibleDevices(devices, true);
        Assert.Empty(await service.RefreshAsync(manual: true));
        Assert.Empty(requests);

        service.EnableAfterDisclosure();
        service.UpdateVisibleDevices(devices, true);
        Assert.Empty(await service.RefreshAsync());
        Assert.Empty(await service.RefreshAsync());
        Assert.Equal(4, requests.Count);
        Assert.Equal("services.nvd.nist.gov", requests[0].Host);
        Assert.Equal("/rest/json/cpes/2.0", requests[0].AbsolutePath);
        Assert.Equal("?cpeMatchString=cpe:2.3:o:cisco:nx-os:*:*:*:*:*:*:*:*&resultsPerPage=2000&startIndex=0",
            Uri.UnescapeDataString(requests[0].Query));
        Assert.Equal("/rest/json/cpematch/2.0", requests[1].AbsolutePath);
        Assert.Contains($"matchStringSearch={NxName}", Uri.UnescapeDataString(requests[1].Query));
        Assert.Equal(@"?cpeName=cpe:2.3:o:cisco:nx-os:7.0\(3\)i7\(8\):*:*:*:*:*:*:*&startIndex=0&resultsPerPage=2000",
            Uri.UnescapeDataString(requests[2].Query));
        Assert.Empty(requests[3].Query);
        Assert.Equal(DeviceAdvisoryStatus.Unresolved, service.Snapshot.Devices[2].Status);
        Assert.Equal(DeviceAdvisoryStatus.UnsupportedProduct, service.Snapshot.Devices[3].Status);

        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Empty(await service.RefreshAsync());
        Assert.Equal(8, requests.Count);
        Assert.Empty(await service.RefreshAsync(manual: true));
        Assert.Equal(12, requests.Count);
    }

    [Fact]
    public async Task Offline_restart_requires_visible_inventory_and_retains_last_complete_cve_and_kev()
    {
        using var liveHttp = new HttpClient(new FeedHandler((request, _) => Task.FromResult(Response(request))));
        AdvisorySnapshot original;
        using (var originalService = Service(liveHttp))
        {
            originalService.EnableAfterDisclosure();
            originalService.UpdateVisibleDevices([Nx(1), Nx(2)], true);
            await originalService.RefreshAsync();
            original = originalService.Snapshot;
        }

        using var offline = new HttpClient(new FeedHandler((_, _) => throw new HttpRequestException()));
        using var otherAccount = Service(offline, "other-account");
        using var otherServer = Service(offline, connection: "other-connection");
        Assert.False(otherAccount.Snapshot.Enabled);
        Assert.False(otherServer.Snapshot.Enabled);

        using var service = Service(offline);
        Assert.True(service.Snapshot.Enabled);
        Assert.Empty(service.Snapshot.Devices);
        service.UpdateVisibleDevices([Nx(2)], true);
        Assert.Equal(2, Assert.Single(service.Snapshot.Devices).DeviceId);
        Assert.Equal(Cve, Assert.Single(service.Snapshot.Devices[0].Advisories).CveId);

        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Empty(await service.RefreshAsync());
        var failed = service.Snapshot;
        Assert.True(failed.HasPartialCoverage);
        Assert.False(failed.IsKevCurrent);
        Assert.Equal(original.LastSuccess, failed.LastSuccess);
        Assert.Equal(original.KevRetrievedAt, failed.KevRetrievedAt);
        var retained = Assert.Single(failed.Devices);
        Assert.False(retained.IsCurrent);
        Assert.Equal(original.Devices[1].SourceRetrievedAt, retained.SourceRetrievedAt);
        Assert.Equal(new DateOnly(2099, 1, 3), Assert.Single(retained.Advisories).Kev?.DateAdded);

        service.UpdateVisibleDevices([Nx(2, "7.0(3)I7(9)")], true);
        var upgraded = Assert.Single(service.Snapshot.Devices);
        Assert.Equal(DeviceAdvisoryStatus.DataUnavailable, upgraded.Status);
        Assert.Empty(upgraded.Advisories);
        service.UpdateVisibleDevices([], false);
        Assert.Empty(service.Snapshot.Devices);
        otherServer.EnableAfterDisclosure();
        otherServer.Dispose();
        otherAccount.EnableAfterDisclosure();
        otherAccount.Dispose();
        service.SignOut();

        using var afterSignOut = Service(liveHttp);
        using var otherServerAfterSignOut = Service(liveHttp, connection: "other-connection");
        using var otherAccountAfterSignOut = Service(liveHttp, "other-account");
        Assert.False(afterSignOut.Snapshot.Enabled);
        Assert.Empty(afterSignOut.Snapshot.Devices);
        Assert.False(otherServerAfterSignOut.Snapshot.Enabled);
        Assert.True(otherAccountAfterSignOut.Snapshot.Enabled);
        Assert.Single(Directory.EnumerateFiles(_directory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Baseline_waits_for_a_complete_read_and_remembers_new_device_cve_pairs_across_restarts()
    {
        var next = false;
        using var http = new HttpClient(new FeedHandler((request, _) =>
            Task.FromResult(Response(request, next ? Fixture.Replace(Cve, NextCve) : Fixture))));
        using (var service = Service(http))
        {
            service.EnableAfterDisclosure();
            service.UpdateVisibleDevices([Nx(1)], false);
            Assert.Empty(await service.RefreshAsync());
            Assert.True(service.Snapshot.HasPartialCoverage);
            service.UpdateVisibleDevices([Nx(1), Nx(2)], true);
            Assert.Empty(await service.RefreshAsync());
            Assert.False(service.Snapshot.HasPartialCoverage);

            next = true;
            service.UpdateVisibleDevices([Nx(1)], false);
            Assert.Empty(await service.RefreshAsync(manual: true));
            service.UpdateVisibleDevices([Nx(1), Nx(2)], true);
            Assert.Equal([new AdvisoryKey(1, NextCve), new AdvisoryKey(2, NextCve)],
                (await service.RefreshAsync()).AsEnumerable());
        }

        using var restarted = Service(http);
        restarted.UpdateVisibleDevices([Nx(1)], true);
        Assert.Empty(await restarted.RefreshAsync(manual: true));
        Assert.Single(restarted.Snapshot.Devices);
        restarted.UpdateVisibleDevices([Nx(1), Nx(2), Nx(3)], true);
        Assert.Equal(new AdvisoryKey(3, NextCve), Assert.Single(await restarted.RefreshAsync()));
    }

    [Fact]
    public async Task Resumes_interrupted_pagination_after_restart_and_publishes_only_complete_results()
    {
        var allowSecondPage = false;
        var starts = new List<int>();
        using var http = new HttpClient(new FeedHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath != "/rest/json/cves/2.0")
            {
                return Task.FromResult(Response(request));
            }

            var secondPage = request.RequestUri.Query.Contains("startIndex=1", StringComparison.Ordinal);
            starts.Add(secondPage ? 1 : 0);
            if (secondPage && !allowSecondPage)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            var body = Fixture.Replace("\"totalResults\": 1", "\"totalResults\": 2");
            return Task.FromResult(Ok(secondPage
                ? body.Replace("\"startIndex\": 0", "\"startIndex\": 1").Replace(Cve, NextCve)
                : body));
        }));

        using (var service = Service(http))
        {
            service.EnableAfterDisclosure();
            service.UpdateVisibleDevices([Nx(1)], true);
            Assert.Empty(await service.RefreshAsync());
            Assert.Equal(DeviceAdvisoryStatus.DataUnavailable, Assert.Single(service.Snapshot.Devices).Status);
            Assert.Equal([0, 1, 1, 1], starts);
        }

        allowSecondPage = true;
        using var restarted = Service(http);
        restarted.UpdateVisibleDevices([Nx(1)], true);
        Assert.Empty(await restarted.RefreshAsync(manual: true));
        Assert.Equal([0, 1, 1, 1, 1], starts);
        Assert.Equal([Cve, NextCve], Assert.Single(restarted.Snapshot.Devices).Advisories.Select(a => a.CveId));
    }

    [Fact]
    public async Task Disable_cancels_the_request_and_concurrent_readers_never_see_resurrected_results()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new ConcurrentQueue<CancellationToken>();
        using var http = new HttpClient(new FeedHandler(async (request, token) =>
        {
            requests.Enqueue(token);
            started.SetResult();
            await release.Task;
            return Response(request);
        }));
        using var service = Service(http);
        IAdvisorySnapshotProvider reader = service;
        service.EnableAfterDisclosure();
        service.UpdateVisibleDevices([Nx(1)], true);
        var refresh = service.RefreshAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
            Assert.Equal(DeviceAdvisoryStatus.DataUnavailable, Assert.Single(reader.Snapshot.Devices).Status))));
        service.Disable();
        try
        {
            Assert.True(Assert.Single(requests).IsCancellationRequested);
            Assert.False(reader.Snapshot.Enabled);
            Assert.Empty(reader.Snapshot.Devices);
        }
        finally
        {
            release.SetResult();
        }
        Assert.Empty(await refresh.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(reader.Snapshot.Enabled);
        Assert.Single(requests);

        using var restarted = Service(http);
        Assert.False(restarted.Snapshot.Enabled);
    }

    [Fact]
    public async Task An_upgrade_with_a_complete_response_removes_the_old_finding()
    {
        using var http = new HttpClient(new FeedHandler((request, _) => Task.FromResult(Response(request))));
        using var service = Service(http);
        service.EnableAfterDisclosure();
        service.UpdateVisibleDevices([Nx(1)], true);
        await service.RefreshAsync();
        Assert.Single(Assert.Single(service.Snapshot.Devices).Advisories);

        service.UpdateVisibleDevices([Nx(1, "7.0(3)I7(9)")], true);
        await service.RefreshAsync();
        var upgraded = Assert.Single(service.Snapshot.Devices);
        Assert.Equal(DeviceAdvisoryStatus.NoKnownMatches, upgraded.Status);
        Assert.Empty(upgraded.Advisories);
    }

    [Fact]
    public async Task Keeps_an_inflight_query_when_another_visible_device_uses_it()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new FeedHandler(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/rest/json/cves/2.0")
            {
                started.SetResult(token);
                await release.Task.WaitAsync(token);
            }
            return Response(request);
        }));
        using var service = Service(http);
        service.EnableAfterDisclosure();
        service.UpdateVisibleDevices([Nx(1)], false);
        var refresh = service.RefreshAsync();
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        service.UpdateVisibleDevices([Nx(1), Nx(2)], true);
        try
        {
            Assert.False(token.IsCancellationRequested);
        }
        finally
        {
            release.TrySetResult();
        }
        Assert.Empty(await refresh.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.All(service.Snapshot.Devices, result => Assert.Equal(DeviceAdvisoryStatus.PotentialMatches, result.Status));
        Assert.Equal(2, service.Snapshot.Devices.Length);
    }

    [Fact]
    public async Task Removing_a_failed_query_does_not_advance_last_success()
    {
        using var http = new HttpClient(new FeedHandler((request, _) =>
            Task.FromResult(request.RequestUri!.AbsolutePath == "/rest/json/cves/2.0" &&
                Uri.UnescapeDataString(request.RequestUri.Query).Contains(FixedNxName, StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Response(request))));
        using var service = Service(http);
        service.EnableAfterDisclosure();
        service.UpdateVisibleDevices([Nx(1)], true);
        await service.RefreshAsync();
        var success = service.Snapshot.LastSuccess;
        Assert.NotNull(success);

        _clock.Advance(TimeSpan.FromMinutes(5));
        service.UpdateVisibleDevices([Nx(1), Nx(2, "7.0(3)I7(9)")], true);
        await service.RefreshAsync();
        Assert.Equal(_clock.GetUtcNow(), service.Snapshot.LastAttempt);
        service.UpdateVisibleDevices([Nx(1)], true);
        await service.RefreshAsync();

        Assert.Equal(success, service.Snapshot.LastSuccess);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_or_duplicate_cache_entries_disable_cache_recovery(bool duplicate)
    {
        using var http = new HttpClient(new FeedHandler((request, _) => Task.FromResult(Response(request))));
        using (var service = Service(http))
        {
            service.EnableAfterDisclosure();
            service.UpdateVisibleDevices([Nx(1)], true);
            await service.RefreshAsync();
        }

        var path = Assert.Single(Directory.EnumerateFiles(_directory, "*.json", SearchOption.AllDirectories));
        var state = JsonNode.Parse(File.ReadAllText(path))!;
        var entries = state["Lookups"]!.AsArray();
        entries.Add(duplicate ? entries[0]!.DeepClone() : new JsonObject());
        File.WriteAllText(path, state.ToJsonString());

        using var reopened = Service(http);
        Assert.False(reopened.Snapshot.Enabled);
        Assert.Empty(reopened.Snapshot.Devices);
    }

    [Fact]
    public async Task Reads_a_cache_saved_before_versions_were_compared()
    {
        using var http = new HttpClient(new FeedHandler((request, _) => Task.FromResult(Response(request))));
        using (var service = Service(http))
        {
            service.EnableAfterDisclosure();
            service.UpdateVisibleDevices([Nx(1)], true);
            await service.RefreshAsync();
        }

        var path = Assert.Single(Directory.GetFiles(_directory, "*.json", SearchOption.AllDirectories));
        var saved = await File.ReadAllTextAsync(path);
        var earlier = saved.Replace(",\"CompareRanges\":false", "", StringComparison.Ordinal)
            .Replace(",\"Inferred\":false", "", StringComparison.Ordinal);
        Assert.NotEqual(saved, earlier);
        Assert.DoesNotContain("CompareRanges", earlier, StringComparison.Ordinal);
        Assert.DoesNotContain("Inferred", earlier, StringComparison.Ordinal);
        await File.WriteAllTextAsync(path, earlier);

        using var reopened = Service(http);
        reopened.UpdateVisibleDevices([Nx(1)], true);
        Assert.Equal(Cve, Assert.Single(Assert.Single(reopened.Snapshot.Devices).Advisories).CveId);
    }

    [Fact]
    public async Task Uses_a_catalogued_split_release_and_leaves_an_ambiguous_product_unresolved()
    {
        const string ambiguousNvidia = "cpe:2.3:o:nvidia:cumulus_linux:5.9.1:*:*:*:*:*:*:*";
        const string ambiguousCumulus = "cpe:2.3:o:cumulusnetworks:cumulus_linux:5.9.1:*:*:*:*:*:*:*";
        const string junos = "cpe:2.3:o:juniper:junos:23.4:r2-s6:*:*:*:*:*:*";
        var queried = new List<string>();
        using var http = new HttpClient(new FeedHandler((request, _) =>
        {
            var uri = request.RequestUri!;
            var query = Uri.UnescapeDataString(uri.Query);
            if (uri.AbsolutePath == "/rest/json/cpes/2.0")
            {
                string[] names = query switch
                {
                    var q when q.Contains(":juniper:junos:", StringComparison.Ordinal) => [junos],
                    var q when q.Contains(":nvidia:cumulus_linux:", StringComparison.Ordinal) => [ambiguousNvidia],
                    var q when q.Contains(":cumulusnetworks:cumulus_linux:", StringComparison.Ordinal) => [ambiguousCumulus],
                    _ => [],
                };
                return Task.FromResult(Ok(CpeCatalogue(names)));
            }

            if (uri.Host == "services.nvd.nist.gov")
            {
                Assert.Contains(junos, query, StringComparison.Ordinal);
                queried.Add(uri.AbsolutePath);
            }
            return Task.FromResult(Response(request, """{"startIndex":0,"totalResults":0,"vulnerabilities":[]}"""));
        }));
        using var service = Service(http);
        service.EnableAfterDisclosure();
        service.UpdateVisibleDevices([
            new Device { DeviceId = 1, Os = "cumulus", Version = "5.9.1" },
            new Device { DeviceId = 2, Os = "junos", Version = "23.4R2-S6" },
        ], true);

        await service.RefreshAsync();

        Assert.Equal(["/rest/json/cpematch/2.0", "/rest/json/cves/2.0"], queried);
        Assert.Equal(DeviceAdvisoryStatus.Unresolved, service.Snapshot.Devices[0].Status);
        Assert.Equal(DeviceAdvisoryStatus.NoKnownMatches, service.Snapshot.Devices[1].Status);
    }

    [Theory]
    [InlineData("ios", "cisco", "ios", "15.1", "15.2")]
    [InlineData("iosxe", "cisco", "ios_xe", "17.9.4", "17.9.5")]
    [InlineData("iosxr", "cisco", "ios_xr", "7.9.1", "7.9.2")]
    [InlineData("junos", "juniper", "junos", "23.4", "24.1")]
    [InlineData("routeros", "mikrotik", "routeros", "7.12.1", "7.12.2")]
    [InlineData("panos", "paloaltonetworks", "pan-os", "10.1.12-h1", "10.1.12-h2")]
    [InlineData("arubaos", "arubanetworks", "arubaos", "8.10.0.4", "8.10.0.5")]
    [InlineData("arubaos-cx", "hpe", "arubaos-cx", "10.06.0001", "10.06.0170")]
    [InlineData("unifi", "ui", "unifi_ap_ac_lite_firmware", "5.2.7", "5.2.8", "UAP-AC-LITE")]
    public async Task Applies_catalogued_ranges_to_each_family_without_a_version_comparator(
        string os, string vendor, string product, string affected, string fixedVersion, string? hardware = null)
    {
        var affectedName = $"cpe:2.3:o:{vendor}:{product}:{affected}:*:*:*:*:*:*:*";
        var fixedName = $"cpe:2.3:o:{vendor}:{product}:{fixedVersion}:*:*:*:*:*:*:*";
        var advisory = Fixture.Replace(":cisco:nx-os:", $":{vendor}:{product}:", StringComparison.Ordinal);
        using var http = new HttpClient(new FeedHandler((request, _) =>
        {
            var uri = request.RequestUri!;
            var query = Uri.UnescapeDataString(uri.Query);
            return Task.FromResult(Ok(uri.AbsolutePath switch
            {
                "/rest/json/cpes/2.0" when query.Contains($":{vendor}:{product}:", StringComparison.Ordinal) =>
                    CpeCatalogue(affectedName, fixedName),
                "/rest/json/cpes/2.0" => CpeCatalogue(),
                "/rest/json/cpematch/2.0" => CpeMatches((RangeId, affectedName)),
                "/rest/json/cves/2.0" => advisory,
                _ => Kev,
            }));
        }));
        using var service = Service(http);
        service.EnableAfterDisclosure();
        service.UpdateVisibleDevices([
            new Device { DeviceId = 1, Os = os, Version = affected, Hardware = hardware },
            new Device { DeviceId = 2, Os = os, Version = fixedVersion, Hardware = hardware },
        ], true);

        await service.RefreshAsync();

        Assert.Equal(DeviceAdvisoryStatus.PotentialMatches, service.Snapshot.Devices[0].Status);
        Assert.Equal(DeviceAdvisoryStatus.NoKnownMatches, service.Snapshot.Devices[1].Status);
    }

    private AdvisoryRefreshService Service(HttpClient http, string account = "private-account", string connection = "private-server")
        => new(_directory, account, connection, new AdvisoryFeeds(http, _clock, TimeSpan.Zero), _clock);

    private static HttpResponseMessage Response(HttpRequestMessage request, string? nvd = null) =>
        Ok(request.RequestUri!.AbsolutePath switch
        {
            "/rest/json/cpes/2.0" => CpeCatalogue(NxName, FixedNxName),
            "/rest/json/cpematch/2.0" when Uri.UnescapeDataString(request.RequestUri.Query).Contains(
                FixedNxName, StringComparison.Ordinal) => CpeMatches((RangeId, FixedNxName), (NegatedId, FixedNxName)),
            "/rest/json/cpematch/2.0" => CpeMatches((RangeId, NxName), (NegatedId, FixedNxName)),
            "/rest/json/cves/2.0" => nvd ?? Fixture,
            _ => Kev,
        });

    private static Device Nx(int id, string version = "7.0(3)I7(8)") => new()
    {
        DeviceId = id,
        Os = "nxos",
        Version = version,
        Hostname = "private-host.example.test",
        Hardware = "private-hardware-label",
        Ip = "192.0.2.64",
        Serial = "private-serial",
        SysDescr = "raw description with a synthetic token",
    };

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _time = new(2099, 1, 5, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _time;
        internal void Advance(TimeSpan interval) => _time += interval;
    }
}
