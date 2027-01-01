using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DesktopNMS.Core.Alerting;
using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Demo;

/// <summary>
/// The example network's device groups (#220). Changes are kept until the demo
/// ends, and a dynamic group's rules pick its devices, so making one can be
/// tried from start to finish.
/// </summary>
internal sealed partial class DemoFleet
{
    /// <param name="Devices">A static group's members; a dynamic one's are worked out from its rules.</param>
    private sealed record ExampleGroup(int Id, string Name, string Description, AlertConditionNode? Rules, int[] Devices);

    /// <summary>Guards the list: requests can overlap. Each group is replaced whole.</summary>
    private readonly object _groupsLock = new();
    private readonly List<ExampleGroup> _groups = new();
    private int _nextGroupId = 1;

    private void AddGroups()
    {
        int[] Ids(params string[] names) => names.Select(n => Device(n).Id).ToArray();

        AddGroup("Core network", "Core and distribution switches", null, Ids("core-sw-01", "core-sw-02", "dist-sw-01", "dist-sw-02", "dc2-core-01", "dc2-core-02"));
        AddGroup("DC1 power", "UPS and PDUs in DC1", null, Ids("dc-ups-1", "dc-pdu-2"));
        AddGroup("Wireless", "Controllers and access points", DeviceGroupRules.Parse(
            """{"condition":"AND","rules":[{"id":"devices.type","field":"devices.type","type":"string","input":"text","operator":"equal","value":"wireless"}],"valid":true}"""), []);
    }

    private int AddGroup(string name, string description, AlertConditionNode? rules, int[] devices)
    {
        var id = _nextGroupId++;
        _groups.Add(new ExampleGroup(id, name, description, rules, devices));
        return id;
    }

    private DemoResponse GroupList(Func<ExampleGroup, bool> wanted)
    {
        lock (_groupsLock)
        {
            var groups = _groups.Where(wanted).OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => new { id = g.Id, name = g.Name, desc = g.Description, type = g.Rules is null ? "static" : "dynamic", rules = g.Rules })
                .ToList<object>();
            return groups.Count > 0 ? Collection("groups", groups) : Fail(404, "No device groups found");
        }
    }

    private DemoResponse GroupMembers(string idOrName)
    {
        ExampleGroup? group;
        lock (_groupsLock)
        {
            group = FindGroup(idOrName);
        }

        if (group is null)
        {
            return Fail(404, "Device group not found");
        }

        var members = MembersOf(group);
        return members.Length > 0
            ? Collection("devices", members.Select(id => new { device_id = id }))
            : Fail(404, "No devices found in group " + idOrName);
    }

    private int[] MembersOf(ExampleGroup group)
        => group.Rules is { } rules ? _devices.Where(d => Matches(rules, d)).Select(d => d.Id).ToArray() : group.Devices;

    /// <summary>A name of digits is read as an id, as LibreNMS reads it.</summary>
    private ExampleGroup? FindGroup(string idOrName) => idOrName.All(char.IsAsciiDigit)
        ? _groups.FirstOrDefault(g => g.Id.ToString(CultureInfo.InvariantCulture) == idOrName)
        : _groups.FirstOrDefault(g => string.Equals(g.Name, idOrName, StringComparison.OrdinalIgnoreCase));

    /// <summary>The writes LibreNMS has for groups, with its own answers; null for another, which is accepted and forgotten.</summary>
    private DemoResponse? WriteGroup(string method, string[] parts, string body)
    {
        var members = parts.Length == 3 && parts[2] == "devices" && method is "POST" or "DELETE";
        if (!members && !(parts.Length == 1 && method == "POST") && !(parts.Length == 2 && method is "PATCH" or "DELETE"))
        {
            return null;
        }

        JsonElement sent;
        try
        {
            sent = JsonSerializer.Deserialize<JsonElement>(body.Length > 0 ? body : "{}");
        }
        catch (JsonException)
        {
            return Fail(400, "We couldn't parse the provided json. Syntax error");
        }

        string? Text(string name) => sent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var devices = sent.TryGetProperty("devices", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(d => d.GetInt32()).Where(id => _devices.Any(d => d.Id == id)).Distinct().ToArray()
            : null;
        var rules = DeviceGroupRules.Parse(Text("rules"));
        var type = Text("type");

        lock (_groupsLock)
        {
            // LibreNMS doesn't leave out the group being edited, so an unchanged name is refused too.
            if (!members && Text("name") is { } taken && _groups.Any(g => string.Equals(g.Name, taken, StringComparison.OrdinalIgnoreCase)))
            {
                return Invalid("name", "The name has already been taken.");
            }

            if (!members && type == "dynamic" && rules is null)
            {
                return Text("rules") is null ? Invalid("rules", "The rules field is required when type is dynamic.") : Fail(500, "We couldn't parse your rule");
            }

            if (parts.Length == 1)
            {
                if (Text("name") is not { Length: > 0 } name)
                {
                    return Invalid("name", "The name field is required.");
                }

                var id = AddGroup(name, Text("desc") ?? string.Empty, type == "dynamic" ? rules : null, devices ?? []);
                return Ok(new() { ["id"] = id, ["message"] = $"Device group {name} created" }) with { Status = 201 };
            }

            if (FindGroup(parts[1]) is not { } group)
            {
                return Fail(404, $"Device group {parts[1]} not found");
            }

            var at = _groups.IndexOf(group);
            if (members)
            {
                if (group.Rules is not null)
                {
                    return Fail(422, "Only static device group can have devices added");
                }

                var changed = devices ?? [];
                _groups[at] = group with { Devices = (method == "POST" ? group.Devices.Union(changed) : group.Devices.Except(changed)).ToArray() };
                return Ok(new() { ["message"] = method == "POST" ? "Devices added" : "Devices removed" });
            }

            if (method == "DELETE")
            {
                _groups.RemoveAt(at);
                return Ok(new() { ["message"] = $"Device group {parts[1]} deleted" });
            }

            _groups[at] = group with
            {
                Name = Text("name") ?? group.Name,
                Description = Text("desc") ?? group.Description,
                Rules = type == "static" ? null : rules ?? group.Rules,
                Devices = type == "static" && devices is not null ? devices : group.Devices,
            };
            return Ok(new() { ["message"] = $"Device group {parts[1]} updated" });
        }
    }

    private static DemoResponse Invalid(string field, string message)
        => new(JsonSerializer.Serialize(new { status = "error", message = new Dictionary<string, string[]> { [field] = [message] } }, Json), Status: 422);

    /// <summary>LibreNMS joins a device to its ports, so one port has to meet the whole tree, and a device without any counts as one with nothing set.</summary>
    private bool Matches(AlertConditionNode node, ExampleDevice device)
    {
        var columns = JsonSerializer.SerializeToElement(DeviceJson(device));
        return UsesPorts(node)
            ? _ports.Where(p => p.DeviceId == device.Id)
                .Select(p => JsonSerializer.SerializeToElement(PortJson(p)))
                .DefaultIfEmpty(JsonSerializer.SerializeToElement(new { }))
                .Any(p => Test(node, p))
            : Test(node, default);

        static bool UsesPorts(AlertConditionNode n)
            => n.IsGroup ? n.Rules!.Any(UsesPorts) : n.Field!.StartsWith("ports.", StringComparison.Ordinal);

        bool Test(AlertConditionNode n, JsonElement port)
        {
            if (n.IsGroup)
            {
                return n.Condition?.ToUpperInvariant() == "OR" ? n.Rules!.Any(r => Test(r, port)) : n.Rules!.All(r => Test(r, port));
            }

            var dot = n.Field!.IndexOf('.');
            var column = n.Field[(dot + 1)..];
            return (dot < 0 ? string.Empty : n.Field[..dot]) switch
            {
                "devices" => Compare(n, columns, column),
                "ports" => Compare(n, port, column),
                "locations" when column == "location" => Compare(n, columns, column),

                // The example network has nothing behind the other tables to test.
                _ => false,
            };
        }
    }

    /// <summary>One condition, as MySQL compares it: without regard to case, and by number where both sides are one.</summary>
    private static bool Compare(AlertConditionNode leaf, JsonElement row, string column)
    {
        var actual = row.EnumerateObject().FirstOrDefault(p => p.Name.Equals(column, StringComparison.OrdinalIgnoreCase)).Value is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } value
            ? value.ToString()
            : null;
        if (leaf.Operator is "is_null" or "is_not_null")
        {
            return actual is null == (leaf.Operator == "is_null");
        }

        if (actual is null)
        {
            return false;
        }

        var wanted = leaf.ValueList;
        var first = wanted.Count > 0 ? wanted[0] : string.Empty;
        const StringComparison NoCase = StringComparison.OrdinalIgnoreCase;
        int Order(string other) => double.TryParse(actual, NumberStyles.Float, CultureInfo.InvariantCulture, out var a) && double.TryParse(other, NumberStyles.Float, CultureInfo.InvariantCulture, out var b)
            ? a.CompareTo(b)
            : string.Compare(actual, other, NoCase);
        bool Between() => wanted.Count > 1 && Order(first) >= 0 && Order(wanted[1]) <= 0;

        // Null for a pattern that can't be run: LibreNMS keeps such a group, with no devices.
        bool? Regular()
        {
            try
            {
                return Regex.IsMatch(actual, first, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            }
            catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
            {
                return null;
            }
        }

        bool Listed() => wanted.SelectMany(v => v.Split([',', ' '])).Any(v => Order(v) == 0);

        return leaf.Operator switch
        {
            "equal" => Order(first) == 0,
            "not_equal" => Order(first) != 0,
            "less" => Order(first) < 0,
            "less_or_equal" => Order(first) <= 0,
            "greater" => Order(first) > 0,
            "greater_or_equal" => Order(first) >= 0,
            "contains" => actual.Contains(first, NoCase),
            "not_contains" => !actual.Contains(first, NoCase),
            "begins_with" => actual.StartsWith(first, NoCase),
            "not_begins_with" => !actual.StartsWith(first, NoCase),
            "ends_with" => actual.EndsWith(first, NoCase),
            "not_ends_with" => !actual.EndsWith(first, NoCase),
            "is_empty" => actual.Length == 0,
            "is_not_empty" => actual.Length > 0,
            "between" => Between(),
            "not_between" => wanted.Count > 1 && !Between(),
            "regex" => Regular() == true,
            "not_regex" => Regular() == false,
            "in" => Listed(),
            "not_in" => !Listed(),
            _ => false,
        };
    }
}
