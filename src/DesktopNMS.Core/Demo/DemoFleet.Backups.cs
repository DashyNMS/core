using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DesktopNMS.Core.Demo;

/// <summary>
/// The example network's backup server (#237): Unimus's API v2 beside the
/// LibreNMS one. Nearly every device was backed up last night; one job failed,
/// one is overdue, one has never been backed up, one is there twice, two aren't
/// there and one is binary, so each state has a device in it.
/// </summary>
internal sealed partial class DemoFleet
{
    private const int UnimusOffset = 500;

    /// <summary>The second entry for <c>dc-pdu-2</c>, below every other device's id.</summary>
    private const int TwinId = 400;

    /// <summary>Versions each device has, oldest first.</summary>
    private const int VersionCount = 3;

    /// <summary>When a backup asked for in the demo ran.</summary>
    private readonly ConcurrentDictionary<int, DateTime> _backedUp = new();

    private DateTime LastNight => _now.Date.AddHours(2) is var two && two <= _now ? two : two.AddDays(-1);

    private static bool IsInUnimus(ExampleDevice d) => d.Name is not ("cam-gate-1" or "printer-2f");

    private static bool HasBackup(ExampleDevice d) => IsInUnimus(d) && d.Name is not ("ap-lobby-3" or "dc-pdu-2");

    private DemoResponse UnimusRoute(string method, string path, IReadOnlyDictionary<string, string> query)
    {
        var parts = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        switch (method, parts)
        {
            case ("GET", ["devices"]):
                return UnimusPage(_devices.Where(IsInUnimus).Select(d => UnimusDeviceJson(d, UnimusOffset + d.Id))
                    .Append(UnimusDeviceJson(Device("dc-pdu-2"), TwinId)), query);

            case ("GET", ["devices", "backups", "latest"]):
                var wanted = query.TryGetValue("id", out var ids) ? Ids(ids).ToHashSet() : null;
                return UnimusPage(_devices.Where(HasBackup).Where(d => wanted is null || wanted.Contains(UnimusOffset + d.Id)), query,
                    d => new { deviceId = UnimusOffset + d.Id, address = d.Ip, backup = BackupJson(d, VersionCount - 1) });

            case ("GET", ["devices", "findByChangedBackup"]):
                var since = From(query, "since", DateTime.UnixEpoch);
                var until = From(query, "until", _time.GetUtcNow().UtcDateTime);
                return UnimusPage(_devices.Where(HasBackup)
                    .Select(d => (Device: d, Versions: Enumerable.Range(0, VersionCount).Where(v => ChangedAt(d, v) <= until && LastSeen(d, v) >= since).ToList()))
                    .Where(d => d.Versions.Any(v => ChangedAt(d.Device, v) >= since))
                    .Select(d => new
                    {
                        id = UnimusOffset + d.Device.Id,
                        address = d.Device.Ip,
                        backups = d.Versions.Select(v => new { id = BackupId(d.Device, v), validSince = Seconds(ChangedAt(d.Device, v)), validUntil = Seconds(LastSeen(d.Device, v)) }),
                    }), query);

            case ("GET", ["devices", "findByAddress", _]):
                return UnimusFail(404, "Device not found");

            case ("GET", ["devices", var id, "backups"]) when UnimusDevice(id) is { } device:
                return UnimusPage(HasBackup(device) ? Enumerable.Range(0, VersionCount).Reverse().Select(v => BackupJson(device, v)) : [], query);

            case ("GET", ["devices", var id, "backups", "latest"]) when UnimusDevice(id) is { } device:
                return UnimusOk(HasBackup(device) ? BackupJson(device, VersionCount - 1) : null);

            case ("GET", ["backups", "diff"]):
                return FindBackup(query.GetValueOrDefault("origId")) is { } original && FindBackup(query.GetValueOrDefault("revId")) is { } revised
                    && !IsBinary(original.Device) && !IsBinary(revised.Device)
                    ? UnimusOk(new
                    {
                        origDeviceInfo = UnimusDeviceJson(original.Device, UnimusOffset + original.Device.Id),
                        revDeviceInfo = UnimusDeviceJson(revised.Device, UnimusOffset + revised.Device.Id),
                        lineGroups = LineGroups(Config(original.Device, original.Version), Config(revised.Device, revised.Version)),
                    })
                    : UnimusFail(500, "Internal Server Error");

            case ("PATCH", ["jobs", "backup"]):
                return StartBackups(query);

            default:
                return UnimusFail(404, "Not found");
        }
    }

    private DemoResponse StartBackups(IReadOnlyDictionary<string, string> query)
    {
        var devices = query.TryGetValue("id", out var ids)
            ? Ids(ids).Select(id => UnimusDevice(id.ToString(CultureInfo.InvariantCulture))).ToList()
            : _devices.Where(IsInUnimus).Cast<ExampleDevice?>().ToList();
        if (devices.Any(d => d is null))
        {
            // As Unimus does: a 403, saying 404 inside.
            return UnimusFail(404, "Devices not found", status: 403);
        }

        var ready = devices.OfType<ExampleDevice>().Where(HasBackup).ToList();
        foreach (var device in ready.Where(d => !HasFailed(d)))
        {
            _backedUp[device.Id] = _time.GetUtcNow().UtcDateTime;
        }

        return UnimusOk(new { accepted = ready.Count, refused = 0, sentForDiscovery = devices.Count - ready.Count, unManaged = 0 }, status: 202);
    }

    private static bool HasFailed(ExampleDevice d) => d.Name == "edge-fw-01";

    private static bool IsBinary(ExampleDevice d) => d.Name == "nas-01";

    private ExampleDevice? UnimusDevice(string id) => int.TryParse(id, CultureInfo.InvariantCulture, out var number)
        ? number == TwinId ? Device("dc-pdu-2") : _devices.FirstOrDefault(d => d.Id == number - UnimusOffset && IsInUnimus(d))
        : null;

    private static int BackupId(ExampleDevice d, int version) => ((UnimusOffset + d.Id) * 10) + version;

    private (ExampleDevice Device, int Version)? FindBackup(string? id) =>
        int.TryParse(id, CultureInfo.InvariantCulture, out var number) && number % 10 < VersionCount
        && UnimusDevice((number / 10).ToString(CultureInfo.InvariantCulture)) is { } device && HasBackup(device)
            ? (device, number % 10)
            : null;

    private DateTime ChangedAt(ExampleDevice d, int version) => version switch
    {
        0 => LastNight.AddDays(-160 - (d.Id % 40)),
        1 => LastNight.AddDays(-60 - (d.Id % 30)),
        _ => LastNight.AddDays(-(d.Name switch
        {
            "dist-sw-01" => 0,
            "dist-sw-02" => 1,
            "core-sw-01" or "core-sw-02" => 3,
            _ => 15 + (d.Id * 7 % 40),
        })),
    };

    /// <summary>A version lasts until the night before the next one began; the newest until the last backup.</summary>
    private DateTime LastSeen(ExampleDevice d, int version) => version < VersionCount - 1 ? ChangedAt(d, version + 1).AddDays(-1)
        : _backedUp.TryGetValue(d.Id, out var at) ? at
        : d.Name switch
        {
            "edge-fw-01" => LastNight.AddDays(-2),
            "bristol-rtr-01" => LastNight.AddDays(-13),
            _ => LastNight,
        };

    private object BackupJson(ExampleDevice d, int version)
    {
        var (since, until) = (Seconds(ChangedAt(d, version)), Seconds(LastSeen(d, version)));
        return new
        {
            id = BackupId(d, version),
            validSince = since,
            validUntil = until > since ? until : (long?)null,
            type = IsBinary(d) ? "BINARY" : "TEXT",
            bytes = Convert.ToBase64String(IsBinary(d) ? [0x44, 0x53, 0x4D, 0, (byte)version] : Encoding.UTF8.GetBytes(string.Join('\n', Config(d, version)))),
        };
    }

    private object UnimusDeviceJson(ExampleDevice d, int id) => new
    {
        id,
        createTime = Seconds(LastNight.AddDays(-400)),
        address = d.Ip,
        description = d.Name,
        vendor = d.Os,
        type = d.Type,
        model = d.Hardware,
        lastJobStatus = !HasBackup(d) ? "UNKNOWN" : HasFailed(d) ? "FAILED" : "SUCCESSFUL",
        managed = true,
        zoneId = id == TwinId ? "1" : "0",
    };

    /// <summary>A short, plausible configuration. Two switches of a kind differ as real ones do: by name, ports and what somebody forgot.</summary>
    private string[] Config(ExampleDevice d, int version)
    {
        var ports = _ports.Where(p => p.DeviceId == d.Id).ToList();
        var lines = new List<string>();
        if (d.Os is "iosxe" or "arista_eos" or "arubaos-cx")
        {
            lines.AddRange([$"hostname {d.Name}", "!", "service timestamps log datetime msec", "ip domain name example.net", "!"]);
            foreach (var (vlan, name) in new[] { (10, "SERVERS"), (20, "DISPLAYS"), (30, "VOICE"), (40, "CAMERAS") }.Where(v => v.Item1 != 40 || version > 0))
            {
                lines.AddRange([$"vlan {vlan}", $" name {name}"]);
            }

            lines.AddRange(["!", "spanning-tree mode rapid-pvst", d.Name == "dist-sw-02" ? "no spanning-tree portfast bpduguard default" : "spanning-tree portfast bpduguard default", "!"]);
            foreach (var port in ports)
            {
                var alias = Alias(d, port.Name);
                lines.Add($"interface {port.Name}");
                if (alias.Length > 0)
                {
                    lines.Add($" description {alias}");
                }

                lines.AddRange([version > 0 ? " switchport trunk allowed vlan 10,20,30,40" : " switchport trunk allowed vlan 10,20,30", " switchport mode trunk", "!"]);
            }

            lines.AddRange(["interface Vlan10", $" ip address {d.Ip} 255.255.255.0", "!"]);
            lines.Add("ntp server 192.0.2.70");
            if (version > 1)
            {
                lines.Add("ntp server 198.51.100.70");
            }

            lines.Add(version > 1 && d.Name != "dist-sw-02" ? "logging host 192.0.2.71" : "logging host 192.0.2.70");
            lines.AddRange([$"snmp-server location {d.Location}", "line vty 0 4", " transport input ssh", "end"]);
        }
        else
        {
            lines.AddRange([$"set system host-name {d.Name}", "set system domain-name example.net", "set system services ssh", "set system ntp server 192.0.2.70"]);
            if (version > 1)
            {
                lines.Add("set system ntp server 198.51.100.70");
            }

            lines.Add($"set system syslog host {(version > 0 ? "192.0.2.71" : "192.0.2.70")}");
            lines.AddRange(ports.Select(p => $"set interfaces {p.Name} enable"));
            lines.AddRange([$"set interfaces management address {d.Ip}", $"set snmp location \"{d.Location}\""]);
        }

        return lines.ToArray();
    }

    /// <summary>The longest common subsequence, grouped and evened up with placeholder lines as Unimus does.</summary>
    private static List<object> LineGroups(string[] original, string[] revised)
    {
        var common = new int[original.Length + 1, revised.Length + 1];
        for (var i = original.Length - 1; i >= 0; i--)
        {
            for (var j = revised.Length - 1; j >= 0; j--)
            {
                common[i, j] = original[i] == revised[j] ? common[i + 1, j + 1] + 1 : Math.Max(common[i + 1, j], common[i, j + 1]);
            }
        }

        var groups = new List<object>();
        var (a, b) = (0, 0);
        while (a < original.Length || b < revised.Length)
        {
            var (fromA, fromB) = (a, b);
            while (a < original.Length && b < revised.Length && original[a] == revised[b])
            {
                a++;
                b++;
            }

            if (a > fromA)
            {
                groups.Add(Group("COMMON", fromA, a, fromB, b));
                continue;
            }

            while ((a < original.Length || b < revised.Length) && !(a < original.Length && b < revised.Length && original[a] == revised[b]))
            {
                if (b >= revised.Length || (a < original.Length && common[a + 1, b] >= common[a, b + 1]))
                {
                    a++;
                }
                else
                {
                    b++;
                }
            }

            groups.Add(Group(a == fromA ? "INSERTED" : b == fromB ? "DELETED" : "CHANGED", fromA, a, fromB, b));
        }

        return groups;

        object Group(string type, int fromA, int toA, int fromB, int toB)
        {
            var length = Math.Max(toA - fromA, toB - fromB);
            return new { type, originalLines = Side(original, fromA, toA, length), revisedLines = Side(revised, fromB, toB, length) };
        }

        static List<object> Side(string[] lines, int from, int to, int length) => Enumerable.Range(from, length)
            .Select(i => (object)(i < to ? new { number = i + 1, text = (string?)lines[i] } : new { number = -1, text = (string?)null }))
            .ToList();
    }

    private static IEnumerable<int> Ids(string text) => text.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(id => int.Parse(id, CultureInfo.InvariantCulture));

    private static long Seconds(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds();

    private static DateTime From(IReadOnlyDictionary<string, string> query, string key, DateTime otherwise) =>
        query.TryGetValue(key, out var text) ? DateTimeOffset.FromUnixTimeSeconds(long.Parse(text, CultureInfo.InvariantCulture)).UtcDateTime : otherwise;

    private static DemoResponse UnimusPage<T>(IEnumerable<T> rows, IReadOnlyDictionary<string, string> query) => UnimusPage(rows, query, row => row);

    /// <summary>One page, writing out only its own rows: a large demo has thousands of configurations.</summary>
    private static DemoResponse UnimusPage<T, TJson>(IEnumerable<T> rows, IReadOnlyDictionary<string, string> query, Func<T, TJson> write)
    {
        var all = rows.ToList();
        var page = query.TryGetValue("page", out var p) ? int.Parse(p, CultureInfo.InvariantCulture) : 0;
        var size = Math.Clamp(query.TryGetValue("size", out var s) ? int.Parse(s, CultureInfo.InvariantCulture) : 20, 1, 500);
        var pages = (all.Count + size - 1) / size;
        return new DemoResponse(JsonSerializer.Serialize(new { data = all.Skip(page * size).Take(size).Select(write), paginator = new { totalCount = all.Count, totalPages = pages, page, size } }, Json));
    }

    private static DemoResponse UnimusOk(object? data, int status = 200) => new(JsonSerializer.Serialize(new { data }, Json), Status: status);

    private static DemoResponse UnimusFail(int code, string message, int? status = null) =>
        new(JsonSerializer.Serialize(new { timestamp = 0, code, error = "Error", message }, Json), Status: status ?? code);
}
