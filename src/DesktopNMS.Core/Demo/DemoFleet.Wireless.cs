using System.Globalization;
using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Demo;

/// <summary>
/// The example network's wireless readings (#233): a controller counting its
/// APs and clients, and two access points with a reading per radio. The
/// lobby's signal is below its limit, as its alert rule and event log say.
/// </summary>
internal sealed partial class DemoFleet
{
    /// <summary>Clear of the ordinary sensors' ids, though LibreNMS numbers the two apart.</summary>
    private const int FirstWirelessSensorId = 9001;

    private readonly List<ExampleWireless> _wireless = [];

    private void AddWireless()
    {
        void Add(string device, string sensorClass, string description, double current, double? low = null, double? high = null)
            => _wireless.Add(new ExampleWireless(FirstWirelessSensorId + _wireless.Count, Device(device).Id, sensorClass, description, current, low, high));

        Add("wlc-01", WirelessSensorClasses.ApCount, "Connected APs", 29, low: 25);
        Add("wlc-01", WirelessSensorClasses.Clients, "Clients: Staff", 98);
        Add("wlc-01", WirelessSensorClasses.Clients, "Clients: Guest", 33);

        void AddRadio(string device, string band, int clients, double signal, double noise, double utilisation)
        {
            Add(device, WirelessSensorClasses.Clients, band, clients);
            Add(device, "power", band, signal, low: -75);
            Add(device, "noise-floor", band, noise);
            Add(device, "utilization", band, utilisation, high: 80);
        }

        AddRadio("ap-lobby-3", "2.4 GHz", 3, -71, -89, 46);
        AddRadio("ap-lobby-3", "5 GHz", 11, -79, -92, 38);
        AddRadio("ap-floor2-1", "2.4 GHz", 6, -64, -90, 31);
        AddRadio("ap-floor2-1", "5 GHz", 16, -61, -94, 24);
    }

    private IEnumerable<object> WirelessSensors(ExampleDevice device) => _wireless
        .Where(s => s.DeviceId == device.Id)
        .Select(s => new
        {
            sensor_id = s.Id,
            sensor_deleted = 0,
            sensor_class = s.SensorClass,
            device_id = s.DeviceId,
            sensor_index = s.Id.ToString(CultureInfo.InvariantCulture),
            sensor_descr = s.Description,
            sensor_current = s.Current,
            sensor_limit = s.High,
            sensor_limit_low = s.Low,
        });

    /// <summary>A graph for each class the device reports, with LibreNMS's bare descriptions.</summary>
    private IEnumerable<object> WirelessGraphs(ExampleDevice device) => _wireless
        .Where(s => s.DeviceId == device.Id)
        .Select(s => s.SensorClass)
        .Distinct()
        .Select(c => new { name = WirelessSensorClasses.GraphName(c), desc = char.ToUpperInvariant(c[0]) + c[1..] });

    /// <summary>The readings a wireless graph draws a line for each of; empty for any other graph.</summary>
    private List<(string Name, double Current)> WirelessLines(ExampleDevice device, string graph) => _wireless
        .Where(s => s.DeviceId == device.Id && s.SensorClass == WirelessSensorClasses.ClassOfGraph(graph))
        .OrderBy(s => s.Description, StringComparer.OrdinalIgnoreCase)
        .Select(s => (s.Description, s.Current))
        .ToList();

    private sealed record ExampleWireless(int Id, int DeviceId, string SensorClass, string Description, double Current, double? Low, double? High);
}
