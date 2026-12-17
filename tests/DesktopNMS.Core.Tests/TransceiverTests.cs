using System.Net;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Configuration;
using DesktopNMS.Core.Devices;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Services;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>
/// Transceivers from LibreNMS 26.12's devices/{id}/transceivers joined to
/// their ports, inventory and readings, and the fleet's optical readings
/// ranked from the sensor cache (#158), against synthetic responses.
/// </summary>
public class TransceiverTests
{
    private const string Dir = "26.12.0/transceivers/";

    private static (IDevicesApi Devices, LibreNmsFixtureServer Server) Serve(string file, HttpStatusCode status = HttpStatusCode.OK)
    {
        var server = new LibreNmsFixtureServer().Serve("devices/", Dir + file, status);
        return (new LibreNmsResourceApis(server).Devices, server);
    }

    private static Task<IReadOnlyList<Sensor>> Sensors() => LibreNmsFixtures.Read<Sensor>(Dir + "sensors.json", "sensors");

    private static async Task<TransceiverMatch> MatchDevice7()
    {
        var (devices, _) = Serve("device-transceivers.json");
        return TransceiverModules.Match(
            7,
            (await devices.GetTransceiversAsync(7))!,
            await Sensors(),
            await LibreNmsFixtures.Read<Port>(Dir + "ports.json", "ports"),
            await LibreNmsFixtures.Read<InventoryEntry>(Dir + "inventory.json", "inventory"));
    }

    [Fact]
    public async Task A_device_s_modules_come_from_one_request_with_their_identifiers()
    {
        var (devices, server) = Serve("device-transceivers.json");

        var modules = (await devices.GetTransceiversAsync(7))!;

        Assert.Equal("devices/7/transceivers", Assert.Single(server.Requests));
        Assert.Equal(5, modules.Count);
        var sr = modules[0];
        Assert.Equal(1015, sr.PortId);
        Assert.Equal(15, sr.EntityPhysicalIndex);
        Assert.Equal("SFP+SR", sr.Type);
        Assert.Equal("Example Optics", sr.Vendor);
        Assert.Equal("EX-SFP-10G-SR", sr.Model);
        Assert.Equal("EXAMPLE0715", sr.Serial);
        Assert.Equal("LC", sr.Connector);
        Assert.Equal(850, sr.Wavelength);
        Assert.Equal(300, sr.Distance);
        Assert.Equal(1, sr.Channels);
        Assert.True(sr.Ddm);
        Assert.Equal(4, modules[1].Channels);
    }

    [Fact]
    public async Task Blank_and_zero_fields_are_unknown_not_values()
    {
        var (devices, _) = Serve("device-transceivers.json");

        var bare = (await devices.GetTransceiversAsync(7))!.Single(t => t.Id == 23);

        Assert.Null(bare.Vendor);
        Assert.Null(bare.Model);
        Assert.Null(bare.Serial);
        Assert.Null(bare.Revision);
        Assert.Null(bare.ManufactureDate);
        Assert.Null(bare.Ddm);
        Assert.Null(bare.Distance);
        Assert.Null(bare.Wavelength);
        Assert.Null(bare.Channels);
    }

    [Fact]
    public async Task A_device_without_modules_is_an_empty_list()
    {
        var (devices, _) = Serve("device-transceivers-empty.json");

        Assert.Empty((await devices.GetTransceiversAsync(7))!);
    }

    [Fact]
    public async Task A_server_without_the_route_is_null_so_inventory_can_stand_alone()
    {
        var (devices, _) = Serve("route-missing.json", HttpStatusCode.NotFound);

        Assert.Null(await devices.GetTransceiversAsync(7));
    }

    [Fact]
    public async Task A_device_this_account_may_not_see_is_a_403()
    {
        var (devices, _) = Serve("forbidden.json", HttpStatusCode.Forbidden);

        var ex = await Assert.ThrowsAsync<LibreNmsApiException>(() => devices.GetTransceiversAsync(7));

        Assert.True(ex.IsPermissionDenied);
    }

    [Fact]
    public async Task An_implementation_that_does_not_read_modules_reports_none_supported()
    {
        IDevicesApi devices = new NoTransceivers();

        Assert.Null(await devices.GetTransceiversAsync(7));
    }

    [Fact]
    public async Task Readings_join_by_group_device_and_entity_index_with_the_port_and_inventory()
    {
        var match = await MatchDevice7();

        var sr = match.Modules.Single(m => m.Transceiver.Id == 21);
        Assert.True(sr.IsLinked);
        Assert.Equal("1/1/15", sr.Port!.IfName);
        Assert.Equal(915, sr.Inventory!.Id);
        // Its dBm and bias readings, in LibreNMS's order: by class, then sensor.
        Assert.Equal(new[] { 503, 501, 502 }, sr.Readings.Select(r => r.Sensor.SensorId));
        // Signed dBm stays signed.
        Assert.Equal(-3.2, sr.Readings.Single(r => r.Sensor.SensorId == 501).Sensor.Current);
        // A chassis sensor at the same index isn't the module's; neither is another device's.
        Assert.DoesNotContain(sr.Readings, r => r.Sensor.SensorId is 541 or 551);
    }

    [Fact]
    public async Task Lanes_are_kept_in_order_including_one_without_a_reading()
    {
        var match = await MatchDevice7();

        var lr4 = match.Modules.Single(m => m.Transceiver.Id == 22);

        Assert.Equal(new[] { 1, 2, 3, 4 }, lr4.Lanes);
        Assert.Equal(new int?[] { 1, 2, 3, 4 }, lr4.Readings.Select(r => r.Lane));
        Assert.False(lr4.Readings.Single(r => r.Lane == 4).Sensor.HasReading);
        Assert.Null(lr4.Inventory);
    }

    [Fact]
    public async Task A_module_in_a_port_that_was_not_found_keeps_its_port_id_unlinked()
    {
        var match = await MatchDevice7();

        var unlinked = match.Modules.Single(m => m.Transceiver.Id == 23);

        Assert.False(unlinked.IsLinked);
        Assert.Equal(1999, unlinked.Transceiver.PortId);
        Assert.Empty(unlinked.Readings);
    }

    [Fact]
    public async Task An_index_two_modules_share_claims_no_readings()
    {
        var match = await MatchDevice7();

        Assert.Equal(new[] { 3 }, match.AmbiguousIndices);
        Assert.All(match.Modules.Where(m => m.Transceiver.EntityPhysicalIndex == 3), m => Assert.Empty(m.Readings));
        Assert.Contains(match.Unmatched, r => r.Sensor.SensorId == 521);
    }

    [Fact]
    public async Task Readings_no_module_claims_are_kept_rather_than_guessed_by_name()
    {
        var match = await MatchDevice7();

        // An index no module has, a reading with no index, and the ambiguous one.
        Assert.Equal(new[] { 521, 531, 532 }, match.Unmatched.Select(r => r.Sensor.SensorId).Order());
    }

    [Fact]
    public async Task Inventory_rows_that_are_modules_can_be_left_out_of_the_inventory()
    {
        var match = await MatchDevice7();
        var inventory = await LibreNmsFixtures.Read<InventoryEntry>(Dir + "inventory.json", "inventory");

        Assert.Equal(new[] { 915 }, inventory.Where(match.Covers).Select(e => e.Id));
    }

    [Fact]
    public async Task Without_ports_or_inventory_modules_still_carry_their_readings()
    {
        var (devices, _) = Serve("device-transceivers.json");

        var match = TransceiverModules.Match(7, (await devices.GetTransceiversAsync(7))!, await Sensors());

        Assert.All(match.Modules, m => Assert.Null(m.Port));
        Assert.All(match.Modules, m => Assert.Null(m.Inventory));
        Assert.Equal(3, match.Modules.Single(m => m.Transceiver.Id == 21).Readings.Count);
    }

    [Fact]
    public void No_modules_and_no_readings_match_to_nothing()
    {
        var match = TransceiverModules.Match(7, Array.Empty<Transceiver>(), Array.Empty<Sensor>());

        Assert.Empty(match.Modules);
        Assert.Empty(match.Unmatched);
        Assert.Empty(match.AmbiguousIndices);
    }

    [Fact]
    public async Task The_fleet_ranks_critical_then_warning_then_least_headroom()
    {
        var poll = Poll(await Sensors());

        var summary = OpticalFleet.Summarise(poll, new AppSettings());

        // Only dBm readings, from every device in the cache.
        Assert.Equal(10, summary.Readings.Count);
        Assert.Equal(2, summary.Devices);
        Assert.Equal(new[] { 513, 512, 551 }, summary.Readings.Take(3).Select(r => r.Sensor.SensorId));
        Assert.Equal(AlertSeverity.Critical, summary.Readings[0].Severity);
        Assert.Equal(-15.2 - -10.4, summary.Readings[0].Headroom!.Value, 6);
        Assert.Equal(3, summary.Readings[0].Lane);
        Assert.Equal(1, summary.Critical);
        Assert.Equal(2, summary.Warning);
        // OK readings after, closest to a limit first: the RX at -3.2 is 2.2 under its -1 high warning,
        // tied with the TX 2.2 over its -5 low one, and the lower sensor id breaks the tie.
        Assert.Equal(new[] { 501, 502 }, summary.Readings.Skip(3).Take(2).Select(r => r.Sensor.SensorId));
        Assert.Equal(2.2, summary.Readings[3].Headroom!.Value, 6);
    }

    [Fact]
    public async Task Missing_readings_and_no_light_sentinels_are_no_data_and_sort_last()
    {
        var summary = OpticalFleet.Summarise(Poll(await Sensors()), new AppSettings());

        Assert.Equal(2, summary.NoData);
        Assert.Equal(new[] { 514, 531 }, summary.Readings.TakeLast(2).Select(r => r.Sensor.SensorId).Order());
        Assert.All(summary.Readings.TakeLast(2), r => Assert.Null(r.Headroom));
    }

    [Fact]
    public async Task Readings_without_their_own_limits_are_judged_by_the_app_thresholds_and_say_so()
    {
        var summary = OpticalFleet.Summarise(Poll(await Sensors()), new AppSettings());

        var appOnly = summary.Readings.Single(r => r.Sensor.SensorId == 551);
        Assert.False(appOnly.UsesSensorLimits);
        // -13 dBm against the app's -12.5 warning.
        Assert.Equal(AlertSeverity.Warning, appOnly.Severity);
        Assert.Equal(-0.5, appOnly.Headroom!.Value, 6);
        Assert.True(summary.Readings.Single(r => r.Sensor.SensorId == 501).UsesSensorLimits);
        Assert.Equal(4, summary.WithoutSensorLimits);
    }

    [Fact]
    public async Task Overriding_sensor_limits_uses_the_app_thresholds_for_every_reading()
    {
        var settings = new AppSettings { OverrideSensorLimitsWithAppThresholds = true };

        var summary = OpticalFleet.Summarise(Poll(await Sensors()), settings);

        Assert.All(summary.Readings, r => Assert.False(r.UsesSensorLimits));
        // -11.1 is a warning against its own -10.4, but healthy against the app's -12.5.
        Assert.Equal(AlertSeverity.Ok, summary.Readings.Single(r => r.Sensor.SensorId == 512).Severity);
    }

    [Fact]
    public async Task Readings_kept_from_before_a_failed_refresh_are_stale()
    {
        var observed = new DateTimeOffset(2026, 12, 16, 8, 0, 0, TimeSpan.Zero);
        var poll = new SensorPollResult { Succeeded = false, Sensors = await Sensors(), CompletedAt = observed.AddMinutes(10), ObservedAt = observed, ErrorMessage = "timed out" };

        var summary = OpticalFleet.Summarise(poll, new AppSettings());

        Assert.True(summary.IsStale);
        Assert.Equal(observed, summary.ObservedAt);
        Assert.NotEmpty(summary.Readings);
    }

    [Fact]
    public void An_account_that_may_not_read_sensors_is_denied_not_healthy()
    {
        var summary = OpticalFleet.Summarise(SensorPollResult.Failed("denied", isPermissionDenied: true), new AppSettings());

        Assert.True(summary.IsPermissionDenied);
        Assert.Empty(summary.Readings);
        Assert.False(summary.IsStale);
    }

    [Fact]
    public void A_fleet_without_optics_is_empty()
    {
        var summary = OpticalFleet.Summarise(Poll(Array.Empty<Sensor>()), new AppSettings());

        Assert.Empty(summary.Readings);
        Assert.Equal(0, summary.Critical);
        Assert.False(summary.IsStale);
    }

    [Fact]
    public void A_failed_refresh_with_nothing_kept_is_stale_not_an_empty_fleet()
    {
        var summary = OpticalFleet.Summarise(SensorPollResult.Failed("timed out"), new AppSettings());

        Assert.Empty(summary.Readings);
        Assert.True(summary.IsStale);
        Assert.False(summary.IsPermissionDenied);
    }

    private static SensorPollResult Poll(IReadOnlyList<Sensor> sensors) => new()
    {
        Succeeded = true,
        Sensors = sensors,
        CompletedAt = DateTimeOffset.UnixEpoch,
        ObservedAt = DateTimeOffset.UnixEpoch,
    };

    private sealed class NoTransceivers : IDevicesApi
    {
        public Task<IReadOnlyList<Device>> ListAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Device?> GetAsync(string idOrHostname, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> IsUnderMaintenanceAsync(int deviceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> ScheduleMaintenanceAsync(int deviceId, DeviceMaintenanceRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<AvailabilityWindow>> GetAvailabilityAsync(int deviceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DeviceOutage>> GetOutagesAsync(int deviceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<InventoryEntry>> GetInventoryAsync(int deviceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<WirelessSensor>> GetWirelessSensorsAsync(int deviceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> DiscoverAsync(int deviceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AddDeviceResult> AddAsync(AddDeviceRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> DeleteAsync(int deviceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateFieldsAsync(int deviceId, IReadOnlyDictionary<string, string?> fields, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RenameAsync(int deviceId, string newHostname, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
