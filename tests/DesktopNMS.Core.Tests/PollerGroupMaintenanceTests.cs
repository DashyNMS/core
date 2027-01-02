using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DesktopNMS.Core.Alerting;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Configuration;
using DesktopNMS.Core.Demo;
using DesktopNMS.Core.Devices;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>Putting a poller group whose pollers are all off into maintenance (#243), against the example network.</summary>
public sealed class PollerGroupMaintenanceTests : IDisposable
{
    private const int Bristol = 2;
    private const int Leeds = 1;

    private static readonly DeviceMaintenanceRequest TwoHours = new() { Duration = "2:00", Behavior = (int)MaintenanceBehavior.MuteAlerts };

    private readonly Server _server = new();

    public void Dispose() => _server.Dispose();

    // ------------------------------------------------------------ which groups are off

    [Fact]
    public void A_group_is_off_only_when_every_poller_that_serves_it_is_silent()
    {
        var pollers = new[] { Node(1, "0,1", minutesAgo: 1), Node(2, "1,2", minutesAgo: 30), Node(3, "2", minutesAgo: null) };

        var status = PollerGroupStatus.Evaluate(pollers, [new PollerGroup { Id = 1 }, new PollerGroup { Id = 2 }, new PollerGroup { Id = 7 }], serverTimestampsAreUtc: true);

        Assert.Equal([0, 1, 2, 7], status.Select(g => g.GroupId));
        Assert.Equal([(1, 1, false), (1, 2, false), (0, 2, true), (0, 0, false)], status.Select(g => (g.Reporting, g.Pollers.Count, g.IsOff)));
    }

    [Fact]
    public void Nothing_is_off_when_the_pollers_cant_be_read_or_dont_say_what_they_serve()
    {
        var plain = new Poller { Id = 1, LastPolled = DateTime.UtcNow.AddHours(-1) };

        Assert.DoesNotContain(PollerGroupStatus.Evaluate(null, [new PollerGroup { Id = 1 }], true), g => g.IsOff);
        Assert.DoesNotContain(PollerGroupStatus.Evaluate([plain], null, true), g => g.IsOff);
    }

    [Fact]
    public async Task The_example_network_has_a_group_whose_pollers_are_all_off()
    {
        using var demo = new Server(TimeProvider.System);

        var status = PollerGroupStatus.Evaluate(await demo.Client.Pollers.ListAsync(), await demo.Client.PollerGroups.ListAsync(), true);

        Assert.Equal(Bristol, Assert.Single(status, g => g.IsOff).GroupId);
    }

    // ------------------------------------------------------------ starting

    [Fact]
    public async Task The_preview_counts_the_devices_and_the_alerts_nobody_has_acknowledged()
    {
        var bristol = await _server.Create().PreviewAsync(Bristol);
        var leeds = await _server.Create().PreviewAsync(Leeds);

        Assert.Equal(["bristol-rtr-01", "bristol-sw-01"], bristol.Devices.Select(d => d.BestName).Order());
        Assert.Equal(2, bristol.UnacknowledgedAlerts);
        Assert.Equal((await _server.Open()).Count(a => leeds.Devices.Any(d => d.DeviceId == a.DeviceId) && !a.IsAcknowledged), leeds.UnacknowledgedAlerts);

        _server.Refuse = (method, path) => path.Contains("/alerts", StringComparison.Ordinal);
        Assert.Null((await _server.Create().PreviewAsync(Bristol)).UnacknowledgedAlerts);
    }

    [Fact]
    public async Task Starting_puts_the_devices_in_maintenance_and_acknowledges_their_alerts_with_why()
    {
        var run = await _server.Create().StartAsync(Bristol, "Bristol", new() { Duration = "2:00", Notes = "Site has\nno power" }, acknowledgeAlerts: true);

        Assert.Equal((2, 0, 0), (run.ScheduledCount, run.AlreadyInMaintenance.Count, run.Failed.Count));
        Assert.All(run.DeviceIds, id => Assert.True(_server.Client.Devices.IsUnderMaintenanceAsync(id).Result));
        Assert.Equal(new DateTimeOffset(2026, 11, 2, 16, 30, 0, TimeSpan.Zero), run.EndsAt);
        Assert.All(_server.Scheduled, body => Assert.Equal("Bristol", body["title"]!.ToString()));

        var alerts = await _server.Bristols();
        Assert.Equal(2, alerts.Count);
        Assert.All(alerts, a =>
        {
            Assert.True(a.IsAcknowledged);
            Assert.EndsWith(
                "Acknowledged from DashyNMS by maintenance window \"Bristol\": poller group Bristol, whose pollers have all stopped reporting, 2 h, Skip alerts. Notes: Site has no power",
                a.Note,
                StringComparison.Ordinal);
        });
        Assert.Equal(2, run.Acknowledged.Count);
        Assert.Equal(alerts.Select(a => a.Id), _server.SelfActions.Order());

        // Everyone else's alerts are as they were.
        Assert.Equal(6, (await _server.Open()).Count(a => !a.IsAcknowledged));
    }

    [Fact]
    public async Task Alerts_are_left_alone_unless_asked_for()
    {
        var service = _server.Create();

        var run = await service.StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: false);
        await service.CheckAsync();

        Assert.Equal(2, run.ScheduledCount);
        Assert.Empty(_server.AlertWrites);
        Assert.NotNull(service.Find(Bristol));
    }

    [Fact]
    public async Task Without_permission_nothing_is_acknowledged_or_kept()
    {
        _server.Refuse = (method, path) => method == "POST";
        var service = _server.Create();

        var run = await service.StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);

        Assert.Equal(2, run.Failed.Count);
        Assert.All(run.Failed, f => Assert.Equal(LibreNmsApiException.PermissionDeniedMessage, f.Reason));
        Assert.Empty(_server.AlertWrites);
        Assert.Empty(service.Active);
        Assert.Empty(_server.Store.Load());
    }

    [Fact]
    public async Task Not_being_allowed_to_acknowledge_is_reported_and_leaves_the_maintenance()
    {
        _server.Refuse = (method, path) => method == "PUT";

        var run = await _server.Create().StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);

        Assert.Equal(2, run.ScheduledCount);
        Assert.Empty(run.Acknowledged);
        Assert.NotNull(run.Problem);
    }

    [Fact]
    public async Task A_device_that_fails_doesnt_stop_the_rest_and_can_be_retried_for_the_time_left()
    {
        var failing = (await _server.Create().PreviewAsync(Bristol)).Devices[0];
        _server.Refuse = (method, path) => method == "POST" && path.Contains($"/devices/{failing.DeviceId}/", StringComparison.Ordinal);
        var service = _server.Create();

        var run = await service.StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);
        Assert.Equal((failing.DeviceId, failing.BestName), (Assert.Single(run.Failed).DeviceId, run.Failed[0].Name));
        Assert.Equal(1, run.ScheduledCount);

        // Its alerts aren't silenced: it isn't in maintenance.
        await service.CheckAsync();
        Assert.Equal([failing.DeviceId], (await _server.Bristols()).Where(a => !a.IsAcknowledged).Select(a => a.DeviceId));

        _server.Refuse = null;
        _server.Time.Now += TimeSpan.FromMinutes(45);
        run = (await service.RetryAsync(Bristol))!;

        Assert.Empty(run.Failed);
        Assert.Equal(2, run.ScheduledCount);
        Assert.Equal(2, run.Acknowledged.Count);
        Assert.Equal("1:15", _server.Scheduled.Last()["duration"]!.ToString());
        Assert.Equal((int)MaintenanceBehavior.MuteAlerts, (int)_server.Scheduled.Last()["behavior"]!);
    }

    [Fact]
    public async Task A_device_in_maintenance_already_gets_no_second_window()
    {
        var service = _server.Create();
        var device = (await service.PreviewAsync(Bristol)).Devices[0].DeviceId;
        await _server.Client.Devices.ScheduleMaintenanceAsync(device, new() { Duration = "0:30" });
        _server.Scheduled.Clear();

        var run = await service.StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);

        Assert.Equal([device], run.AlreadyInMaintenance);
        Assert.Equal(1, run.ScheduledCount);
        Assert.Single(_server.Scheduled);
    }

    [Fact]
    public async Task It_cant_be_started_twice_or_for_later()
    {
        var service = _server.Create();
        await service.StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: false);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(Bristol, "Bristol", TwoHours, false));
        await Assert.ThrowsAsync<ArgumentException>(() => service.StartAsync(Leeds, "Leeds", new() { Start = "2026-11-02 15:00:00" }, false));
        await Assert.ThrowsAsync<ArgumentException>(() => service.StartAsync(Leeds, "Leeds", new() { Duration = "0:00" }, false));
    }

    // ------------------------------------------------------------ while it lasts

    [Fact]
    public async Task An_alert_raised_later_is_acknowledged_until_someone_stops_it()
    {
        var alerts = await _server.Bristols();
        _server.Hidden.Add(alerts[0].Id);
        _server.Hidden.Add(alerts[1].Id);
        var service = _server.Create();
        await service.StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);
        Assert.False(await service.CheckAsync());

        _server.Hidden.Remove(alerts[0].Id);
        Assert.True(await service.CheckAsync());
        Assert.Equal(alerts[0].Id, Assert.Single(service.Find(Bristol)!.Acknowledged).Alert.Id);

        service.StopAcknowledging(Bristol);
        _server.Hidden.Remove(alerts[1].Id);
        Assert.False(await service.CheckAsync());

        Assert.Equal([alerts[0].Id], (await _server.Bristols()).Where(a => a.IsAcknowledged).Select(a => a.Id));
        Assert.False(service.Find(Bristol)!.IsAcknowledging);
    }

    [Fact]
    public async Task An_alert_someone_returns_to_active_is_left_alone_until_it_clears()
    {
        var service = _server.Create();
        await service.StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);
        var theirs = (await _server.Bristols())[0];

        await _server.Client.Alerts.UnmuteAsync(theirs.Id, "I want to see this one");
        Assert.False(await service.CheckAsync());
        Assert.False((await _server.Alert(theirs.Id)).IsAcknowledged);

        // Cleared, then raised afresh: nobody has touched that one.
        _server.Hidden.Add(theirs.Id);
        await service.CheckAsync();
        _server.Hidden.Remove(theirs.Id);
        Assert.True(await service.CheckAsync());
        Assert.True((await _server.Alert(theirs.Id)).IsAcknowledged);
    }

    // ------------------------------------------------------------ the end, and a restart

    [Fact]
    public async Task When_it_ends_only_what_it_acknowledged_returns_to_active()
    {
        var alerts = await _server.Bristols();
        await _server.Client.Alerts.AcknowledgeAsync(alerts[0].Id, "On my way there");
        var service = _server.Create();
        await service.StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);

        _server.Time.Now += TimeSpan.FromHours(2);
        Assert.Empty(service.Active);
        Assert.True(await service.CheckAsync());

        Assert.True((await _server.Alert(alerts[0].Id)).IsAcknowledged);
        Assert.False((await _server.Alert(alerts[1].Id)).IsAcknowledged);
        Assert.Empty(_server.Store.Load());
        Assert.False(await service.CheckAsync());
    }

    [Fact]
    public async Task One_a_person_had_acknowledged_stays_so_when_LibreNMS_adds_our_note_to_it()
    {
        // As when it acts on all of a rule's faults at once.
        var theirs = (await _server.Bristols())[0];
        await _server.Client.Alerts.AcknowledgeAsync(theirs.Id, "On my way there");
        var service = _server.Create();
        var run = await service.StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);
        await _server.Client.Alerts.AcknowledgeAsync(theirs.Id, run.Note);
        await service.CheckAsync();

        _server.Time.Now += TimeSpan.FromHours(2);
        await service.CheckAsync();

        Assert.Equal([theirs.Id], (await _server.Bristols()).Where(a => a.IsAcknowledged).Select(a => a.Id));
    }

    [Fact]
    public async Task One_someone_acknowledged_again_since_stays_acknowledged()
    {
        var service = _server.Create();
        await service.StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);
        var theirs = (await _server.Bristols())[0];
        await _server.Client.Alerts.UnmuteAsync(theirs.Id, "Mine");
        await _server.Client.Alerts.AcknowledgeAsync(theirs.Id, "Looking into it");

        _server.Time.Now += TimeSpan.FromHours(3);
        await service.CheckAsync();

        Assert.Equal([theirs.Id], (await _server.Bristols()).Where(a => a.IsAcknowledged).Select(a => a.Id));
    }

    [Fact]
    public async Task Stopping_early_still_returns_its_alerts_when_the_window_ends()
    {
        var service = _server.Create();
        await service.StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);
        service.StopAcknowledging(Bristol);
        Assert.All(await _server.Bristols(), a => Assert.True(a.IsAcknowledged));

        _server.Time.Now += TimeSpan.FromHours(2);
        await service.CheckAsync();

        Assert.All(await _server.Bristols(), a => Assert.False(a.IsAcknowledged));
    }

    [Fact]
    public async Task A_restart_carries_on_and_finishes_a_window_that_ended_while_closed()
    {
        var alerts = await _server.Bristols();
        _server.Hidden.Add(alerts[0].Id);
        await _server.Create().StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);

        var second = _server.Create();
        Assert.Equal("Bristol", Assert.Single(second.Active).GroupName);
        _server.Hidden.Clear();
        Assert.True(await second.CheckAsync());

        _server.Time.Now += TimeSpan.FromHours(5);
        var third = _server.Create();
        Assert.Empty(third.Active);
        Assert.True(await third.CheckAsync());
        Assert.All(await _server.Bristols(), a => Assert.False(a.IsAcknowledged));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Alerts_acknowledged_just_before_the_server_stopped_answering_are_still_returned(bool checkedInBetween)
    {
        // The writes go through, then nothing can be read to confirm them.
        _server.Refuse = (method, path) => method == "GET" && path.Contains("/alerts", StringComparison.Ordinal) && !_server.AlertWrites.IsEmpty;
        var run = await _server.Create().StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);
        Assert.Empty(run.Acknowledged);
        Assert.NotNull(run.Problem);

        _server.Refuse = null;
        var service = _server.Create();
        if (checkedInBetween)
        {
            Assert.True(await service.CheckAsync());
            Assert.Equal(2, service.Find(Bristol)!.Acknowledged.Count);
            Assert.Null(service.Find(Bristol)!.Problem);
        }

        _server.Time.Now += TimeSpan.FromHours(2);
        Assert.True(await service.CheckAsync());
        Assert.All(await _server.Bristols(), a => Assert.False(a.IsAcknowledged));
    }

    [Fact]
    public async Task A_server_that_fails_at_the_end_is_tried_again()
    {
        var service = _server.Create();
        await service.StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);
        _server.Time.Now += TimeSpan.FromHours(2);

        _server.Refuse = (method, path) => method == "PUT";
        Assert.False(await service.CheckAsync());
        Assert.Single(_server.Store.Load());

        _server.Refuse = (method, path) => true;
        Assert.False(await service.CheckAsync());
        Assert.Single(_server.Store.Load());

        _server.Refuse = null;
        Assert.True(await service.CheckAsync());
        Assert.Empty(_server.Store.Load());
    }

    [Fact]
    public async Task One_that_cant_be_returned_without_a_persons_is_tried_again_once_theirs_clears()
    {
        // Two faults of one rule on one device, which LibreNMS only acts on together.
        var alerts = await _server.Bristols();
        _server.SameFaults = (alerts[0], alerts[1].Id);
        await _server.Client.Alerts.AcknowledgeAsync(alerts[0].Id, "On my way there");
        var service = _server.Create();
        await service.StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);

        _server.Time.Now += TimeSpan.FromHours(2);
        Assert.False(await service.CheckAsync());
        Assert.All(await _server.Bristols(), a => Assert.True(a.IsAcknowledged));
        Assert.Single(_server.Store.Load());

        _server.Hidden.Add(alerts[0].Id);
        Assert.True(await service.CheckAsync());
        Assert.False((await _server.Alert(alerts[1].Id)).IsAcknowledged);
        Assert.Empty(_server.Store.Load());
    }

    [Fact]
    public async Task Signing_in_to_another_server_part_way_keeps_it_for_its_own()
    {
        var service = _server.Create();
        await service.StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);
        _server.AlertWrites.Clear();
        _server.Refuse = (_, _) =>
        {
            _server.Settings.ServerUrl = "https://other.example.net/";
            return false;
        };

        // Once while it lasts, once when it has ended.
        foreach (var later in new[] { TimeSpan.Zero, TimeSpan.FromHours(2) })
        {
            _server.Settings.ServerUrl = "https://demo.example.net/";
            _server.Time.Now += later;
            Assert.False(await service.CheckAsync());
            Assert.Empty(_server.AlertWrites);
            Assert.Equal(2, Assert.Single(_server.Store.Load()).Acknowledged.Count);
        }

        _server.Refuse = null;
        _server.Settings.ServerUrl = "https://demo.example.net/";
        Assert.True(await service.CheckAsync());
    }

    [Fact]
    public async Task A_device_that_has_left_the_group_still_gets_its_alerts_returned()
    {
        await _server.Create().StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);
        var run = _server.Store.Load()[0];
        _server.Store.Save([run with { DeviceIds = [run.DeviceIds[0]] }]);

        _server.Time.Now += TimeSpan.FromHours(2);
        Assert.True(await _server.Create().CheckAsync());

        Assert.All(await _server.Bristols(), a => Assert.False(a.IsAcknowledged));
    }

    [Fact]
    public async Task Cancelling_part_way_still_records_the_windows_already_made()
    {
        using var cancel = new CancellationTokenSource();
        _server.Refuse = (method, _) =>
        {
            if (method == "POST")
            {
                cancel.Cancel();
            }

            return false;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _server.Create().StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true, cancel.Token));

        Assert.Equal(2, Assert.Single(_server.Store.Load()).ScheduledCount);
    }

    [Fact]
    public async Task Alerts_from_a_window_long_over_are_left_as_they_are()
    {
        var service = _server.Create();
        await service.StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);

        _server.Time.Now += TimeSpan.FromHours(27);
        Assert.False(await service.CheckAsync());

        Assert.Empty(_server.Store.Load());
        Assert.All(await _server.Bristols(), a => Assert.True(a.IsAcknowledged));
    }

    [Fact]
    public async Task Another_servers_groups_are_neither_shown_nor_touched()
    {
        var service = _server.Create();
        await service.StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);
        _server.AlertWrites.Clear();

        _server.Settings.ServerUrl = "https://other.example.net/";
        _server.Time.Now += TimeSpan.FromHours(3);
        Assert.False(await service.CheckAsync());
        Assert.Empty(service.Active);
        Assert.Empty(_server.AlertWrites);

        _server.Settings.ServerUrl = "https://demo.example.net/";
        Assert.True(await service.CheckAsync());
    }

    [Fact]
    public async Task What_is_saved_reads_back_the_same()
    {
        var service = _server.Create();
        await service.StartAsync(Bristol, "Bristol", TwoHours, acknowledgeAlerts: true);
        await _server.Client.Alerts.UnmuteAsync((await _server.Bristols())[0].Id, "Mine");
        await service.CheckAsync();
        var saved = _server.Store.Load().Select(r => r with { Failed = [new(7, "example-sw-01", "No answer")] }).ToList();

        var json = PollerGroupMaintenanceStore.Write(saved);
        var read = Assert.Single(PollerGroupMaintenanceStore.Read(json));

        Assert.Equal(json, PollerGroupMaintenanceStore.Write([read]));
        Assert.Equal(saved[0].Acknowledged, read.Acknowledged);
        Assert.Equal(saved[0].Released, read.Released);
        Assert.Equal(saved[0].Failed, read.Failed);
        Assert.NotEmpty(read.Acknowledged);
        Assert.NotEmpty(read.Released);
        Assert.Equal(saved[0].EndsAt, read.EndsAt);
    }

    // ------------------------------------------------------------ the note

    [Theory]
    [InlineData(null, "2:30", null, "\"Core switches\": device group Core switches, 2 h 30 min, Skip alerts")]
    [InlineData("Firmware", "0:45", null, "\"Firmware\": device group Core switches, 45 min, Skip alerts")]
    [InlineData("Firmware", "1:00", "2026-12-20 09:00:00", "\"Firmware\": device group Core switches, 1 h from 2026-12-20 09:00:00, Skip alerts")]
    public void The_note_names_the_window_and_its_details(string? title, string duration, string? start, string expected)
        => Assert.Equal(
            "Acknowledged from DashyNMS by maintenance window " + expected,
            MaintenanceNote.For(new() { Title = title, Duration = duration, Start = start }, "device group Core switches", "Core switches"));

    [Fact]
    public void What_someone_types_cant_pass_for_an_acknowledgement()
    {
        var note = MaintenanceNote.For(new() { Title = "A - Ack (sam) b", Notes = "c\n- UnAck (sam) d", Start = "x\ny - Ack (sam)" }, "device e - Ack (sam)", "e");

        Assert.Contains("\"A Ack (sam) b\"", note, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", note, StringComparison.Ordinal);
        Assert.True(MaintenanceNote.IsLastAction("Sat - Ack (jo) " + note, note));
        Assert.True(MaintenanceNote.IsOnlyAction("Sat - Ack (jo) " + note, note));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("Edited by hand", false)]
    [InlineData("Sat - Ack (jo) ours", true)]
    [InlineData("Sat - Ack (jo) ours\nSun - UnAck (sam) no", false)]
    [InlineData("Sat - Ack (jo) ours\nSun - Ack (sam) mine", false)]
    [InlineData("Sat - Ack (sam) mine\nSun - Ack (jo) ours", true)]
    public void The_last_line_says_who_acted_last(string? note, bool ours) => Assert.Equal(ours, MaintenanceNote.IsLastAction(note, "ours"));

    [Theory]
    [InlineData(null, false)]
    [InlineData("Edited by hand", false)]
    [InlineData("Sat - Ack (jo) ours", true)]
    [InlineData("Sat - Ack (jo) ours\nSat - Ack (jo) ours", true)]
    [InlineData("Sat - Ack (sam) mine\nSun - Ack (jo) ours", false)]
    [InlineData("Sat - Ack (jo) ours\nSun - UnAck (sam) no", false)]
    public void An_alert_anyone_else_acted_on_isnt_ours_alone(string? note, bool ours) => Assert.Equal(ours, MaintenanceNote.IsOnlyAction(note, "ours"));

    [Fact]
    public async Task Several_devices_alerts_are_acknowledged_with_few_reads()
    {
        var result = await new AlertActions(_server.Client.Alerts, _server.Client.Rules).AcknowledgeDevicesAsync((await _server.Bristols()).Select(a => a.DeviceId).ToList(), "x");

        Assert.Equal(2, result.Changed.Count);
        Assert.Equal(2, _server.AlertWrites.Count);
    }

    private static Poller Node(int id, string groups, int? minutesAgo) => new()
    {
        Id = id,
        NodeId = "node-" + id,
        Groups = groups,
        LastReport = minutesAgo is { } ago ? DateTime.UtcNow.AddMinutes(-ago) : null,
    };

    /// <summary>The example network, with requests to refuse and alerts that haven't been raised yet.</summary>
    private sealed class Server : IDisposable
    {
        private readonly LibreNmsTransport _transport = new(NullLogger<LibreNmsTransport>.Instance) { RetryTransientFailures = false };

        public Server(TimeProvider? time = null)
        {
            var responder = new DemoResponder(time: time ?? Time);
            Client = new LibreNmsClient(_transport, NullLogger<LibreNmsClient>.Instance);
            Client.Connect(new LibreNmsConnection(DemoResponder.Address, DemoResponder.Token).WithHandler(() => new Handler(this, responder)));
        }

        public Clock Time { get; } = new();

        public LibreNmsClient Client { get; }

        public AppSettings Settings { get; } = new() { ServerUrl = "https://demo.example.net/" };

        public MemoryStore Store { get; } = new();

        public ConcurrentBag<int> SelfActions { get; } = new();

        public Func<string, string, bool>? Refuse { get; set; }

        public HashSet<int> Hidden { get; } = new();

        /// <summary>An alert, and the id of another to report as the same rule on the same device.</summary>
        public (Alert First, int Second)? SameFaults { get; set; }

        public ConcurrentQueue<JsonObject> Scheduled { get; } = new();

        public ConcurrentQueue<string> AlertWrites { get; } = new();

        public PollerGroupMaintenance Create() => new(
            Client,
            Proxy<ISettingsStore>((name, _) => name == "get_Current" ? Settings : null),
            Store,
            NullLogger<PollerGroupMaintenance>.Instance,
            Proxy<ISelfActionTracker>((_, args) =>
            {
                SelfActions.Add((int)args![0]!);
                return null;
            }),
            Time);

        public Task<IReadOnlyList<Alert>> Open() => Client.Alerts.ListAsync(AlertQuery.Open);

        public async Task<IReadOnlyList<Alert>> Bristols() => (await Open()).Where(a => a.Hostname!.StartsWith("bristol", StringComparison.Ordinal)).OrderBy(a => a.Id).ToList();

        public async Task<Alert> Alert(int id) => (await Open()).Single(a => a.Id == id);

        public void Dispose()
        {
            Client.Dispose();
            _transport.Dispose();
        }

        private sealed class Handler(Server server, DemoResponder responder) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.PathAndQuery;
                var body = request.Content is { } content ? await content.ReadAsStringAsync(cancellationToken) : null;
                if (server.Refuse?.Invoke(request.Method.Method, path) == true)
                {
                    return Answer(HttpStatusCode.Forbidden, """{"status":"error","message":"This action is unauthorized."}""");
                }

                if (request.Method == HttpMethod.Put)
                {
                    server.AlertWrites.Enqueue(path);
                }
                else if (request.Method == HttpMethod.Post)
                {
                    server.Scheduled.Enqueue(JsonNode.Parse(body!)!.AsObject());
                }

                if (server.SameFaults is not null)
                {
                    path = Regex.Replace(path, "alert_rule=[0-9]+&?", string.Empty);
                }

                var answer = responder.Respond(request.Method.Method, path, body);
                if (path.Contains("/alerts?", StringComparison.Ordinal) && (server.Hidden.Count > 0 || server.SameFaults is not null))
                {
                    var json = JsonNode.Parse(answer.Body)!;
                    var shown = json["alerts"]!.AsArray().Where(a => !server.Hidden.Contains((int)a!["id"]!)).Select(a => a!.DeepClone()).ToArray();
                    foreach (var row in shown.Where(a => (int)a["id"]! == server.SameFaults?.Second))
                    {
                        row["device_id"] = server.SameFaults!.Value.First.DeviceId;
                        row["rule_id"] = server.SameFaults!.Value.First.RuleId;
                    }

                    json["alerts"] = new JsonArray(shown);
                    return Answer(HttpStatusCode.OK, json.ToJsonString());
                }

                return Answer((HttpStatusCode)answer.Status, answer.Body);
            }

            private static HttpResponseMessage Answer(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class MemoryStore : IPollerGroupMaintenanceStore
    {
        private string _saved = "[]";

        public IReadOnlyList<PollerGroupMaintenanceRun> Load() => PollerGroupMaintenanceStore.Read(_saved);

        public void Save(IReadOnlyList<PollerGroupMaintenanceRun> runs) => _saved = PollerGroupMaintenanceStore.Write(runs);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 2, 14, 30, 20, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static T Proxy<T>(Func<string, object?[]?, object?> answer) where T : class
    {
        var proxy = DispatchProxy.Create<T, Stub>();
        ((Stub)(object)proxy).Answer = answer;
        return proxy;
    }

    public class Stub : DispatchProxy
    {
        public Func<string, object?[]?, object?> Answer { get; set; } = (_, _) => null;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var answer = Answer(method!.Name, args);
            return answer ?? (method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null);
        }
    }
}
