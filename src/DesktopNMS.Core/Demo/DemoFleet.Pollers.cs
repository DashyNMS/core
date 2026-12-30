namespace DesktopNMS.Core.Demo;

/// <summary>
/// How the example network is polled (#206): a cluster of three nodes. Leeds is
/// close to its limit with devices waiting, and Bristol went silent when the
/// branch did, so its devices are overdue and everything else is on time.
/// </summary>
internal sealed partial class DemoFleet
{
    private const int PollInterval = 300;

    /// <summary>When Bristol went down, as its event log entries say.</summary>
    private DateTime BristolLost => _now.AddMinutes(-19);

    private static int PollerGroupOf(ExampleDevice device) => device.Location switch
    {
        "Office, Leeds" => 1,
        "Branch, Bristol" => 2,
        _ => 0,
    };

    private static string PollerGroupName(int id) => id switch { 1 => "Leeds", 2 => "Bristol", _ => "General" };

    private static IEnumerable<object> PollerGroups() =>
    [
        new { id = 1, group_name = PollerGroupName(1), descr = "Office, Leeds" },
        new { id = 2, group_name = PollerGroupName(2), descr = "Branch, Bristol" },
    ];

    /// <summary>
    /// Read from the clock rather than kept from when the demo started, or a
    /// demo left open would show every device and poller going overdue.
    /// </summary>
    private DateTime LastPolled(ExampleDevice device)
        => PollerGroupOf(device) == 2 ? BristolLost : _time.GetUtcNow().UtcDateTime.AddSeconds(-(20 + device.Id * 7 % 240));

    private static double PollSeconds(ExampleDevice device)
        => device.Name switch
        {
            "core-sw-01" => 31.17,
            "core-sw-02" => 36.52,
            "leeds-sw-01" => 74.2,
            _ => Math.Round(4.2 + device.Id % 5 * 2.31, 2),
        };

    private IEnumerable<object> Pollers()
    {
        var now = _time.GetUtcNow().UtcDateTime;

        object Node(int id, string name, int group, DateTime lastReport, bool master, int workers, double load, int pending)
        {
            object Job(int job, string type, int devices, double share, int depth, int jobWorkers, int frequency) => new
            {
                id = id * 10 + job,
                parent_poller = id,
                poller_type = type,
                depth,
                devices,
                worker_seconds = Math.Round(share * jobWorkers * frequency, 2),
                workers = jobWorkers,
                frequency,
            };

            var devices = Polled().Count(d => PollerGroupOf(d) == group);
            return new
            {
                id,
                node_id = name + ".example.net",
                poller_name = name,
                poller_version = "librenms-service",
                poller_groups = group.ToString(System.Globalization.CultureInfo.InvariantCulture),
                last_report = lastReport.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", System.Globalization.CultureInfo.InvariantCulture),
                master = master ? 1 : 0,
                poller_frequency = (int?)null,
                stats = new[]
                {
                    Job(1, "poller", devices, load, pending, workers, PollInterval),
                    Job(2, "discovery", Math.Min(devices, 2), 0.04, 0, 4, 21600),
                    Job(3, "services", 0, 0, 0, 2, PollInterval),
                    Job(4, "alerting", master ? 1 : 0, master ? 0.02 : 0, 0, 1, 60),
                },
            };
        }

        return
        [
            Node(1, "poller-lon-01", 0, now.AddSeconds(-19), true, 16, 0.38, 0),
            Node(2, "poller-leeds-01", 1, now.AddSeconds(-42), false, 2, 0.94, 2),
            Node(3, "poller-bristol-01", 2, BristolLost, false, 2, 0.21, 0),
        ];
    }

    /// <summary>LibreNMS polls no disabled device, and leaves them out of the log.</summary>
    private IEnumerable<ExampleDevice> Polled() => _devices.Where(d => !d.Disabled);

    private IEnumerable<object> PollerLog(bool overdueOnly)
    {
        var cutoff = _time.GetUtcNow().UtcDateTime.AddSeconds(-PollInterval * 1.2);
        return Polled()
            .Where(d => !overdueOnly || LastPolled(d) <= cutoff)
            .OrderByDescending(PollSeconds)
            .Select(d => new
            {
                hostname = d.Name + ".example.net",
                display_name = d.Name,
                last_polled = Stamp(LastPolled(d)),
                last_polled_timetaken = PollSeconds(d),
                poller_group = PollerGroupName(PollerGroupOf(d)),
                poller_group_id = PollerGroupOf(d),
            });
    }
}
