using System.Net;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Demo;
using DesktopNMS.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>Poller status and overdue devices (#206).</summary>
public class PollersTests
{
    private const string Fixtures = "26.12.2/pollers/";

    [Fact]
    public async Task Cluster_nodes_come_with_their_groups_and_jobs()
    {
        var pollers = await Api("pollers", "cluster.json").ListAsync();

        Assert.Equal(2, pollers.Count);
        var node = pollers[0];
        Assert.True(node.IsClusterNode);
        Assert.True(node.IsMaster);
        Assert.Equal(new[] { 0, 2 }, node.GroupIds);
        Assert.Equal(new DateTime(2026, 12, 20, 10, 30, 0, DateTimeKind.Utc), node.LastContact);
        Assert.Equal(DateTimeKind.Utc, node.LastContact!.Value.Kind);
        Assert.Equal(TimeSpan.FromMinutes(5), node.Interval);
        Assert.Null(node.Devices);
        Assert.Null(node.TimeTakenSeconds);

        var polling = node.PollingJob!;
        Assert.Equal(50, polling.Devices);
        Assert.Equal(3, polling.Pending);
        Assert.Equal(1200.5 / 4800, polling.Load!.Value, 6);
    }

    [Fact]
    public async Task A_queue_worker_has_no_jobs_and_keeps_its_own_interval()
    {
        var worker = (await Api("pollers", "cluster.json").ListAsync())[1];

        Assert.True(worker.IsClusterNode);
        Assert.Empty(worker.GroupIds);
        Assert.Null(worker.PollingJob);
        Assert.Equal(TimeSpan.FromMinutes(1), worker.Interval);
    }

    [Fact]
    public async Task Plain_pollers_come_with_their_last_run()
    {
        var poller = Assert.Single(await Api("pollers", "plain.json").ListAsync());

        Assert.False(poller.IsClusterNode);
        Assert.Equal(new DateTime(2026, 12, 20, 10, 30, 0), poller.LastContact);
        Assert.Equal(DateTimeKind.Unspecified, poller.LastContact!.Value.Kind);
        Assert.Equal(50, poller.Devices);
        Assert.Equal(120.5, poller.TimeTakenSeconds);
        Assert.Null(poller.Jobs);
        Assert.Empty(poller.GroupIds);
        Assert.Equal(Poller.DefaultInterval, poller.Interval);
    }

    [Fact]
    public async Task The_log_says_when_each_device_was_polled()
    {
        var log = await Api("pollers/log", "log.json").ListDevicePollsAsync();

        Assert.Equal(("rtr-01.example.net", "Router 1", 2.45, "General", 0), (log[0].Hostname, log[0].DisplayName, log[0].TimeTakenSeconds, log[0].PollerGroup, log[0].PollerGroupId));
        Assert.Equal(new DateTime(2026, 12, 20, 10, 30, 0), log[0].LastPolled);
        Assert.Null(log[1].LastPolled);
        Assert.Null(log[1].DisplayName);
        Assert.Equal(2, log[1].PollerGroupId);
    }

    [Fact]
    public async Task Overdue_devices_are_the_servers_to_say()
    {
        var server = new LibreNmsFixtureServer().Serve("pollers/log", Fixtures + "log.json");
        var api = new LibreNmsResourceApis(server).Pollers;

        await api.ListDevicePollsAsync();
        await api.ListDevicePollsAsync(overdueOnly: true);

        Assert.Equal(new[] { "pollers/log", "pollers/log?unpolled=1" }, server.Requests);
    }

    [Fact]
    public async Task None_refused_and_no_such_route_are_told_apart()
    {
        Func<IPollersApi, Task>[] calls = [api => api.ListAsync(), api => api.ListDevicePollsAsync()];

        Assert.Empty(await Api("pollers", "empty.json").ListAsync());
        Assert.Empty(await Api("pollers", "empty.json").ListDevicePollsAsync());
        foreach (var call in calls)
        {
            var refused = await Assert.ThrowsAsync<LibreNmsApiException>(() => call(Api("pollers", "forbidden.json", HttpStatusCode.Forbidden)));
            Assert.True(refused.IsPermissionDenied);

            var missing = await Assert.ThrowsAsync<LibreNmsApiException>(() => call(Api("pollers", "route-missing.json", HttpStatusCode.NotFound)));
            Assert.False(missing.IsPermissionDenied);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(330, true)] // between reports, inside the fifth over
    [InlineData(400, false)]
    public void A_poller_is_reporting_for_a_fifth_over_its_interval(int secondsAgo, bool reporting)
    {
        var now = DateTime.UtcNow;

        Assert.Equal(reporting, new Poller { LastReport = now.AddSeconds(-secondsAgo) }.IsReporting(serverTimestampsAreUtc: false));
        Assert.Equal(reporting, new Poller { LastPolled = DateTime.SpecifyKind(now.AddSeconds(-secondsAgo), DateTimeKind.Unspecified) }.IsReporting(serverTimestampsAreUtc: true));
    }

    [Fact]
    public void A_poller_never_heard_from_isnt_reporting() => Assert.False(new Poller().IsReporting(true));

    [Theory]
    [InlineData(0, 300, 10.0)]
    [InlineData(16, 0, 10.0)]
    [InlineData(16, 300, null)]
    public void Load_is_unknown_without_something_to_measure_against(int workers, int frequency, double? used)
        => Assert.Null(new PollerJob { Workers = workers, FrequencySeconds = frequency, WorkerSeconds = used }.Load);

    [Fact]
    public async Task The_example_network_has_a_silent_poller_and_its_devices_overdue()
    {
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance);
        using var client = new LibreNmsClient(transport, NullLogger<LibreNmsClient>.Instance);
        client.Connect(new DemoResponder().Connection());

        var pollers = await client.Pollers.ListAsync();
        var log = await client.Pollers.ListDevicePollsAsync();
        var overdue = await client.Pollers.ListDevicePollsAsync(overdueOnly: true);
        var devices = (await client.Devices.ListAsync()).ToDictionary(d => d.Hostname);
        var groups = await client.PollerGroups.ListAsync();

        var silent = Assert.Single(pollers, p => !p.IsReporting(serverTimestampsAreUtc: true));
        Assert.Equal("poller-bristol-01", silent.Name);
        Assert.Equal(new[] { "bristol-rtr-01", "bristol-sw-01" }, overdue.Select(d => d.DisplayName).Order());
        Assert.All(overdue, d => Assert.Contains(d.PollerGroupId, silent.GroupIds));
        Assert.Contains(pollers, p => p.PollingJob is { Load: > 0.9, Pending: > 0 });
        Assert.Contains(log, d => d.TimeTakenSeconds > 60);
        Assert.Equal(devices.Values.Count(d => !d.Disabled), log.Count);
        Assert.Equal(log.Select(d => d.TimeTakenSeconds).OrderDescending(), log.Select(d => d.TimeTakenSeconds));

        // The device list and the poller groups tell the same story.
        Assert.All(log, d => Assert.Equal(d.PollerGroupId, devices[d.Hostname].PollerGroup));
        Assert.All(log.Where(d => d.PollerGroupId != 0), d => Assert.Equal(d.PollerGroup, groups.Single(g => g.Id == d.PollerGroupId).GroupName));
    }

    [Fact]
    public async Task A_demo_left_open_doesnt_fall_overdue()
    {
        var time = new MovingTime();
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance);
        using var client = new LibreNmsClient(transport, NullLogger<LibreNmsClient>.Instance);
        client.Connect(new DemoResponder(time: time).Connection());

        time.Now += TimeSpan.FromHours(3);

        Assert.Equal(2, (await client.Pollers.ListDevicePollsAsync(overdueOnly: true)).Count);
    }

    private static IPollersApi Api(string prefix, string file, HttpStatusCode status = HttpStatusCode.OK)
        => new LibreNmsResourceApis(new LibreNmsFixtureServer().Serve(prefix, Fixtures + file, status)).Pollers;

    private sealed class MovingTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
