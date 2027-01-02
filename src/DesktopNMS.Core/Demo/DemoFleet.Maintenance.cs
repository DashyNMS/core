using System.Globalization;
using System.Text.Json;

namespace DesktopNMS.Core.Demo;

/// <summary>
/// Maintenance windows in the example network (#208), for a device, a device
/// group or a location. They're kept until the demo ends, so scheduling one
/// and seeing its devices in maintenance can be tried from start to finish.
/// </summary>
internal sealed partial class DemoFleet
{
    /// <param name="Resource">"devices", "devicegroups" or "locations", as in the route.</param>
    private sealed record MaintenanceWindow(string Resource, int Id, DateTime Start, DateTime End);

    /// <summary>Guards the list: requests can overlap.</summary>
    private readonly object _maintenanceLock = new();
    private readonly List<MaintenanceWindow> _maintenance = new();

    /// <summary>LibreNMS's answers for the three routes; null for any other resource.</summary>
    private DemoResponse? ScheduleMaintenance(string resource, string idOrName, string body)
    {
        JsonElement sent;
        try
        {
            sent = JsonSerializer.Deserialize<JsonElement>(body.Length > 0 ? body : "{}");
        }
        catch (JsonException)
        {
            return Fail(400, "We couldn't parse the provided json. Syntax error");
        }

        (int Id, string Described)? target;
        string missing;
        switch (resource)
        {
            case "devices":
                target = _devices.FirstOrDefault(d => d.Id.ToString(CultureInfo.InvariantCulture) == idOrName || d.Name + ".example.net" == idOrName) is { } device
                    ? (device.Id, $"Device {device.Name}.example.net ({device.Id})")
                    : null;
                missing = $"Device {idOrName} not found";
                break;

            case "devicegroups":
                lock (_groupsLock)
                {
                    target = FindGroup(idOrName) is { } group ? (group.Id, $"Device group {group.Name} ({group.Id})") : null;
                }

                missing = $"Device group {idOrName} not found";
                break;

            case "locations":
                // A name of digits is read as an id, as for groups.
                target = _locations.Where(l => idOrName.All(char.IsAsciiDigit)
                        ? l.Value.Id.ToString(CultureInfo.InvariantCulture) == idOrName
                        : string.Equals(l.Key, idOrName, StringComparison.OrdinalIgnoreCase))
                    .Select(l => ((int, string)?)(l.Value.Id, $"Location {l.Key} ({l.Value.Id})"))
                    .FirstOrDefault();
                missing = $"Location {idOrName} does not exist";
                break;

            default:
                return null;
        }

        if (target is not { } found)
        {
            return Fail(404, missing);
        }

        string? Text(string name) => sent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (Text("duration") is not { Length: > 0 } duration)
        {
            return Fail(400, "Duration not provided");
        }

        // The example server's own clock is UTC. A malformed time or duration is answered as an invalid request.
        var start = Text("start") is { } at
            ? DateTime.ParseExact(at, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : _time.GetUtcNow().UtcDateTime;
        var length = duration.Split(':');
        var end = start.AddHours(int.Parse(length[0], CultureInfo.InvariantCulture)).AddMinutes(int.Parse(length[1], CultureInfo.InvariantCulture));

        lock (_maintenanceLock)
        {
            _maintenance.Add(new MaintenanceWindow(resource, found.Id, start, end));
        }

        return Ok(new()
        {
            ["message"] = found.Described + (Text("start") is { } begins ? $" will begin maintenance mode at {begins}" : " moved into maintenance mode") + $" for {duration}h",
        }) with { Status = 201 };
    }

    /// <summary>A group's or location's window covers whatever devices it holds now, as in LibreNMS.</summary>
    private bool IsUnderMaintenance(ExampleDevice device)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        List<MaintenanceWindow> active;
        lock (_maintenanceLock)
        {
            active = _maintenance.Where(w => w.Start <= now && now < w.End).ToList();
        }

        return active.Any(window => window.Resource switch
        {
            "devices" => window.Id == device.Id,
            "locations" => _locations[device.Location].Id == window.Id,
            _ => HoldsDevice(window.Id),
        });

        bool HoldsDevice(int groupId)
        {
            lock (_groupsLock)
            {
                // Only this device is tested: every device asks, so listing the members each time is slow in a large network.
                return _groups.FirstOrDefault(g => g.Id == groupId) is { } group
                    && (group.Rules is { } rules ? Matches(rules, device) : group.Devices.Contains(device.Id));
            }
        }
    }
}
