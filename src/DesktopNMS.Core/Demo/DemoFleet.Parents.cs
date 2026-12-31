using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace DesktopNMS.Core.Demo;

/// <summary>
/// What each example device depends on (#219). Most of the network is set up,
/// Bristol's switch sits behind its router that is down, and a few devices have
/// no parent yet so there is something to find and suggest.
/// </summary>
internal sealed partial class DemoFleet
{
    /// <summary>Replaced whole on a write, so a reader never sees half a change.</summary>
    private readonly ConcurrentDictionary<int, int[]> _parents = new();

    private void AddParents()
    {
        void Parents(string device, params string[] parents) => _parents[Device(device).Id] = parents.Select(p => Device(p).Id).ToArray();

        Parents("edge-fw-01", "edge-rtr-01");
        Parents("core-sw-01", "edge-fw-01");
        Parents("core-sw-02", "edge-fw-01");
        Parents("dist-sw-01", "core-sw-01", "core-sw-02");
        Parents("dist-sw-02", "core-sw-01", "core-sw-02");
        Parents("esx-01", "dist-sw-01", "dist-sw-02");
        Parents("esx-02", "dist-sw-01", "dist-sw-02");
        Parents("mon-01", "dist-sw-01");
        Parents("dc-ups-1", "dist-sw-01");
        Parents("wlc-01", "dist-sw-02");
        Parents("dc2-core-01", "edge-rtr-01");
        Parents("dc2-fw-01", "dc2-core-01");
        Parents("leeds-sw-01", "edge-rtr-01");
        Parents("ap-lobby-3", "leeds-sw-01");
        Parents("bristol-rtr-01", "edge-rtr-01");
        Parents("bristol-sw-01", "bristol-rtr-01");

        // The opt-in extra switches hang off each other, 24 to a switch, so a
        // dependency tree can be measured at the size of a large network.
        var scaled = _devices.Where(d => d.Name.StartsWith("lab-sw-", StringComparison.Ordinal)).ToList();
        for (var i = 0; i < scaled.Count; i++)
        {
            _parents[scaled[i].Id] = [i == 0 ? Device("core-sw-01").Id : scaled[(i - 1) / 24].Id];
        }
    }

    /// <summary>LibreNMS joins them with commas, and sends null for none.</summary>
    private string? JoinParents(int[] ids, Func<ExampleDevice, string> text)
        => ids.Length > 0
            ? string.Join(',', ids.Select(id => text(_devices[id - 1])))
            : null;

    /// <summary>POST replaces the set and DELETE takes some or all away, with LibreNMS's own answers.</summary>
    private DemoResponse WriteParents(string method, string idOrName, string body)
    {
        ExampleDevice? Find(string text) => _devices.FirstOrDefault(d => d.Id.ToString(CultureInfo.InvariantCulture) == text || d.Name + ".example.net" == text);

        if (Find(idOrName) is not { } device)
        {
            return Fail(400, method == "DELETE" ? "Check your device ID!" : "Check your parent and device IDs");
        }

        var text = ParentIdsIn(body);
        var ids = new List<int>();
        if (method == "POST" || text.Length > 0)
        {
            foreach (var name in text.Split(',', StringSplitOptions.TrimEntries))
            {
                if (Find(name) is not { } parent)
                {
                    return Fail(400, "Parent device IDs/Hostname does not exist: " + name);
                }

                ids.Add(parent.Id);
            }
        }

        switch (method)
        {
            case "POST" when ids.Contains(device.Id):
                return Fail(400, "Check your parent and device IDs");

            case "POST":
                _parents[device.Id] = ids.Distinct().ToArray();
                return Ok(new() { ["message"] = "Device dependencies have been saved" }) with { Status = 201 };

            case "DELETE":
                // Requests can overlap, so a removal starts again if another write got in first.
                int[] current, left;
                do
                {
                    current = _parents.GetOrAdd(device.Id, _ => []);
                    left = ids.Count == 0 ? [] : current.Except(ids).ToArray();
                    if (left.Length == current.Length)
                    {
                        return Fail(400, "Device dependency cannot be deleted check device and parents ids");
                    }
                }
                while (!_parents.TryUpdate(device.Id, left, current));

                return Ok(new() { ["message"] = "All device dependencies have been removed" }) with { Status = 201 };

            default:
                return Fail(404, "Route does not exist");
        }
    }

    private static string ParentIdsIn(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("parent_ids", out var ids)
                ? ids.ToString()
                : string.Empty;
        }
        catch (JsonException)
        {
            // No body at all is how every parent is removed.
            return string.Empty;
        }
    }
}
