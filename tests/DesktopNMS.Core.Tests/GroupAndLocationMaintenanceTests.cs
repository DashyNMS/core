using System.Net;
using System.Reflection;
using DesktopNMS.Core.Alerting;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Configuration;
using DesktopNMS.Core.Demo;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>Scheduling one maintenance window for a device group or a location (#208).</summary>
public class GroupAndLocationMaintenanceTests
{
    private const string Fixtures = "26.12.2/maintenance/";

    private static readonly DeviceMaintenanceRequest Hour = new() { Duration = "1:00" };

    [Fact]
    public async Task A_groups_window_is_sent_by_id_with_every_field()
    {
        var server = new LibreNmsFixtureServer().Serve("devicegroups/16/maintenance", Fixtures + "group.json");

        var message = await new LibreNmsResourceApis(server).DeviceGroups.ScheduleMaintenanceAsync(16, new DeviceMaintenanceRequest
        {
            Title = "Firmware",
            Notes = "Example change",
            Start = "2026-12-20 09:00:00",
            Duration = "2:30",
            Behavior = (int)MaintenanceBehavior.MuteAlerts,
        });

        Assert.Equal(["POST devicegroups/16/maintenance"], server.Requests);
        Assert.Equal("""{"title":"Firmware","notes":"Example change","start":"2026-12-20 09:00:00","duration":"2:30","behavior":2}""", server.Bodies[0]);
        Assert.Equal("Device group Core switches (16) will begin maintenance mode at 2026-12-20 09:00:00 for 2:30h", message);
    }

    [Fact]
    public async Task A_locations_window_is_sent_by_id_and_leaves_out_what_isnt_set()
    {
        var server = new LibreNmsFixtureServer().Serve("locations/4/maintenance", Fixtures + "location.json");

        var message = await new LibreNmsResourceApis(server).Locations.ScheduleMaintenanceAsync(4, Hour);

        Assert.Equal(["POST locations/4/maintenance"], server.Requests);
        Assert.Equal("""{"duration":"1:00","behavior":1}""", server.Bodies[0]);
        Assert.Equal("Location Example site (4) moved into maintenance mode for 1:00h", message);
    }

    [Theory]
    [InlineData(true, 403, "forbidden.json", "This action is unauthorized.")]
    [InlineData(true, 404, "route-missing.json", "This API route doesn't exist.")]
    [InlineData(true, 404, "group-gone.json", "Device group 16 not found")]
    [InlineData(false, 403, "forbidden.json", "This action is unauthorized.")]
    [InlineData(false, 404, "route-missing.json", "This API route doesn't exist.")]
    [InlineData(false, 404, "location-gone.json", "Location 4 does not exist")]
    public async Task A_refusal_a_missing_route_and_one_that_has_gone_are_told_apart(bool group, int status, string file, string said)
    {
        var answer = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "LibreNMS", Fixtures, file));
        using var server = new ApiPermissionsTests.RefusingLibreNms(status, "Refused", answer);
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance) { RetryTransientFailures = false };
        transport.Configure(new LibreNmsConnection(new Uri($"http://127.0.0.1:{server.Port}/"), "token", timeoutSeconds: 5));
        var apis = new LibreNmsResourceApis(transport);

        var ex = await Assert.ThrowsAsync<LibreNmsApiException>(() => group
            ? apis.DeviceGroups.ScheduleMaintenanceAsync(16, Hour)
            : apis.Locations.ScheduleMaintenanceAsync(4, Hour));

        Assert.Equal(((HttpStatusCode)status, said), (ex.StatusCode!.Value, ex.ServerMessage));
        Assert.Equal(status == 403, ex.IsPermissionDenied);

        // Only the refusal turns the action off, and only for its own kind.
        Assert.Equal(group && status == 403, transport.Permissions!.IsRefused(ApiPermission.EditGroups));
        Assert.Equal(!group && status == 403, transport.Permissions!.IsRefused(ApiPermission.EditLocations));
        Assert.False(transport.Permissions!.IsRefused(ApiPermission.EditDevices));
    }

    [Fact]
    public async Task The_example_network_puts_a_groups_devices_into_maintenance_and_one_that_joins_later()
    {
        using var demo = new Demo();
        var groups = demo.Client.DeviceGroups;
        var core = (await groups.ListAsync()).Single(g => g.Name == "Core network");
        var members = await groups.GetMemberDeviceIdsAsync(core.Id);

        Assert.Empty(await demo.InMaintenance());
        Assert.Equal($"Device group Core network ({core.Id}) moved into maintenance mode for 1:00h", await groups.ScheduleMaintenanceAsync(core.Id, Hour));
        Assert.Equal(members.Order(), await demo.InMaintenance());

        var joining = Enumerable.Range(1, 24).First(id => !members.Contains(id));
        await groups.AddDevicesAsync(core.Id, [joining]);
        Assert.Equal(members.Append(joining).Order(), await demo.InMaintenance());

        demo.Time.Now += TimeSpan.FromHours(1);
        Assert.Empty(await demo.InMaintenance());
    }

    [Fact]
    public async Task The_example_network_covers_the_devices_a_groups_rules_match()
    {
        using var demo = new Demo();
        var groups = demo.Client.DeviceGroups;
        var wireless = (await groups.ListAsync()).Single(g => g.Name == "Wireless");
        var members = await groups.GetMemberDeviceIdsAsync(wireless.Id);

        Assert.NotEmpty(members);
        await groups.ScheduleMaintenanceAsync(wireless.Id, Hour);
        Assert.Equal(members.Order(), await demo.InMaintenance());
    }

    [Fact]
    public async Task The_example_network_accepts_an_empty_group()
    {
        using var demo = new Demo();
        var groups = demo.Client.DeviceGroups;
        var id = (await groups.CreateDynamicAsync("Empty", null, new AlertConditionNode
        {
            Condition = "AND",
            Rules = [new AlertConditionNode { Id = "devices.os", Field = "devices.os", Type = "string", Input = "text", Operator = "equal", Value = "none" }],
        }))!.Value;

        Assert.Empty(await groups.GetMemberDeviceIdsAsync(id));
        Assert.NotEmpty(await groups.ScheduleMaintenanceAsync(id, Hour));
        Assert.Empty(await demo.InMaintenance());
    }

    [Fact]
    public async Task The_example_network_starts_a_locations_window_at_its_time()
    {
        using var demo = new Demo();
        var leeds = (await demo.Client.Locations.ListAsync()).Single(l => l.Name == "Office, Leeds");
        var there = (await demo.Client.Devices.ListAsync()).Where(d => d.Location == leeds.Name).Select(d => d.DeviceId).Order().ToList();

        await demo.Client.Locations.ScheduleMaintenanceAsync(leeds.Id, new DeviceMaintenanceRequest { Start = "2026-11-02 15:00:00", Duration = "0:30" });

        Assert.Empty(await demo.InMaintenance());
        demo.Time.Now += TimeSpan.FromMinutes(30);
        Assert.NotEmpty(there);
        Assert.Equal(there, await demo.InMaintenance());
    }

    [Fact]
    public async Task The_example_network_schedules_one_device_and_turns_down_what_LibreNMS_would()
    {
        using var demo = new Demo();

        Assert.Contains("(3) moved into maintenance mode", await demo.Client.Devices.ScheduleMaintenanceAsync(3, Hour), StringComparison.Ordinal);
        Assert.Equal([3], await demo.InMaintenance());

        var gone = await Assert.ThrowsAsync<LibreNmsApiException>(() => demo.Client.Locations.ScheduleMaintenanceAsync(99, Hour));
        var blank = await Assert.ThrowsAsync<LibreNmsApiException>(() => demo.Client.Devices.ScheduleMaintenanceAsync(3, new DeviceMaintenanceRequest { Duration = "" }));
        var malformed = await Assert.ThrowsAsync<LibreNmsApiException>(() => demo.Client.Devices.ScheduleMaintenanceAsync(3, new DeviceMaintenanceRequest { Start = "tomorrow" }));

        Assert.Equal((HttpStatusCode.NotFound, "Location 99 does not exist"), (gone.StatusCode, gone.ServerMessage));
        Assert.Equal((HttpStatusCode.BadRequest, "Duration not provided"), (blank.StatusCode, blank.ServerMessage));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("not json")]
    [InlineData("""{"duration":"2"}""")]
    [InlineData("""{"duration":"1:00","start":"tomorrow"}""")]
    public void The_example_network_answers_a_malformed_request_with_a_400(string body)
        => Assert.Equal(400, new DemoResponder().Respond("POST", "/api/v0/devicegroups/1/maintenance", body).Status);

    [Fact]
    public async Task A_window_just_scheduled_shows_without_waiting_for_the_next_scan()
    {
        using var demo = new Demo();
        var settings = new AppSettings { PollIntervalSeconds = 3600 };
        var session = Proxy<IConnectionState>(_ => true);
        var store = Proxy<ISettingsStore>(name => name == "get_Current" ? settings : null);
        var cache = new DeviceCache(demo.Client, session, NullLogger<DeviceCache>.Instance);
        using var alerts = new AlertMonitor(demo.Client, session, store, Proxy<INotificationStateStore>(_ => null), cache, NullLogger<AlertMonitor>.Instance);
        using var monitor = new DeviceMonitor(demo.Client, session, store, cache, alerts, Proxy<IAppActivity>(name => name == "get_IsInBackground" ? false : null), NullLogger<DeviceMonitor>.Instance);
        var polls = System.Threading.Channels.Channel.CreateUnbounded<DevicePollResult>();
        monitor.Polled += (_, result) => polls.Writer.TryWrite(result);
        async Task<IReadOnlySet<int>> Next() => (await polls.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10))).DeviceIdsUnderMaintenance;

        monitor.Start();
        Assert.Empty(await Next());
        await demo.Client.Devices.ScheduleMaintenanceAsync(3, Hour);

        // An ordinary refresh reuses the scan from a moment ago.
        monitor.RequestRefresh();
        Assert.Empty(await Next());

        monitor.RequestMaintenanceRefresh();
        Assert.Equal([3], await Next());
    }

    private static T Proxy<T>(Func<string, object?> answer) where T : class
    {
        var proxy = DispatchProxy.Create<T, Stub>();
        ((Stub)(object)proxy).Answer = answer;
        return proxy;
    }

    public class Stub : DispatchProxy
    {
        public Func<string, object?> Answer = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args) => Answer(method!.Name);
    }

    /// <summary>An example network with a clock the test moves.</summary>
    private sealed class Demo : IDisposable
    {
        private readonly LibreNmsTransport _transport = new(NullLogger<LibreNmsTransport>.Instance);

        public Demo()
        {
            Client = new LibreNmsClient(_transport, NullLogger<LibreNmsClient>.Instance);
            Client.Connect(new DemoResponder(time: Time).Connection());
        }

        public Clock Time { get; } = new();

        public LibreNmsClient Client { get; }

        public async Task<IReadOnlyList<int>> InMaintenance()
        {
            var ids = new List<int>();
            foreach (var id in Enumerable.Range(1, 24))
            {
                if (await Client.Devices.IsUnderMaintenanceAsync(id))
                {
                    ids.Add(id);
                }
            }

            return ids;
        }

        public void Dispose()
        {
            Client.Dispose();
            _transport.Dispose();
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 2, 14, 30, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
