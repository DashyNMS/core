using System.Net;
using System.Text;
using DesktopNMS.Core.Alerting;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Backups;
using DesktopNMS.Core.Configuration;
using DesktopNMS.Core.Demo;
using DesktopNMS.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>Every device's configuration backups, read, compared and started through Unimus (#237).</summary>
public sealed class ConfigBackupSourceTests
{
    private const string ConfigText = "enable secret example-only";

    private static readonly DateTime Now = new(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Every_page_of_devices_is_read_and_no_configuration_is_kept()
    {
        var server = new StubUnimus
        {
            Devices = Enumerable.Range(1, 120).Select(i => Device(i, $"sw-{i}")).ToList(),
            Latest = Enumerable.Range(1, 120).Select(i => Latest(i, i * 10)).ToList(),
        };
        using var api = server.Connect();

        var latest = await api.ListLatestBackupsAsync();
        var statuses = await Source(api).ReadAsync(Enumerable.Range(1, 120).Select(i => LibreNms(i, $"sw-{i}")).ToList());

        Assert.Equal(120, latest.Count);
        Assert.All(latest, b => Assert.Null(b.Backup!.Bytes));
        Assert.Equal(3, server.Requests.Count(r => r.Contains("backups/latest")) / 2);
        Assert.Equal(Enumerable.Range(1, 120), statuses.Select(s => s.DeviceId));
        Assert.All(statuses, s => Assert.Equal(ConfigBackupState.Ok, s.StateAt(Now, TimeSpan.FromDays(7))));
    }

    [Fact]
    public async Task Devices_with_no_match_or_several_are_reported_rather_than_guessed()
    {
        var server = new StubUnimus
        {
            Devices = [Device(1, "one"), Device(2, "twin"), Device(3, "twin"), Device(4, "new", "UNKNOWN"), Device(5, "bad", "FAILED")],
            Latest = [Latest(1, 10), Latest(2, 20), Latest(3, 30), Latest(5, 50)],
        };
        using var api = server.Connect();

        var statuses = await Source(api).ReadAsync([LibreNms(11, "one"), LibreNms(12, "twin"), LibreNms(13, "absent"), LibreNms(14, "new"), LibreNms(15, "bad")]);

        Assert.Equal(
            [ConfigBackupState.Ok, ConfigBackupState.Ambiguous, ConfigBackupState.NotFound, ConfigBackupState.Missing, ConfigBackupState.Failed],
            statuses.Select(s => s.StateAt(Now, TimeSpan.FromDays(7))));
        Assert.Null(statuses[1].SourceDeviceId);
        Assert.Equal("1", statuses[0].SourceDeviceId);
    }

    /// <summary>Checked on a live server: every device backed up last night had a recent validUntil, and a validSince up to 222 days old.</summary>
    [Fact]
    public async Task An_unchanged_configuration_was_last_backed_up_when_it_was_last_seen()
    {
        var server = new StubUnimus
        {
            Devices = [Device(1, "old"), Device(2, "once"), Device(3, "stale")],
            Latest = [Latest(1, 10, Now.AddDays(-222), Now.AddHours(-3)), Latest(2, 20, Now.AddHours(-3), null), Latest(3, 30, Now.AddDays(-30), Now.AddDays(-8))],
        };
        using var api = server.Connect();

        var statuses = await Source(api).ReadAsync([LibreNms(1, "old"), LibreNms(2, "once"), LibreNms(3, "stale")]);

        Assert.Equal([Now.AddHours(-3), Now.AddHours(-3), Now.AddDays(-8)], statuses.Select(s => s.Latest!.LastSeenUtc));
        Assert.Equal(Now.AddDays(-222), statuses[0].Latest!.ChangedUtc);
        Assert.Equal([ConfigBackupState.Ok, ConfigBackupState.Ok, ConfigBackupState.Overdue], statuses.Select(s => s.StateAt(Now, TimeSpan.FromDays(7))));
        Assert.Equal(ConfigBackupState.Ok, statuses[2].StateAt(Now, TimeSpan.FromDays(9)));
    }

    [Fact]
    public async Task Only_versions_that_began_in_the_range_are_changes()
    {
        var server = new StubUnimus
        {
            Devices = [Device(1, "sw")],
            Changed = [$$"""{"id":1,"backups":[{"id":9,"validSince":{{Unix(Now.AddDays(-90))}},"validUntil":{{Unix(Now.AddDays(-2))}}},{"id":10,"validSince":{{Unix(Now.AddDays(-1))}},"validUntil":null}]}""", $$"""{"id":99,"backups":[{"id":990,"validSince":{{Unix(Now.AddDays(-1))}}}]}"""],
        };
        using var api = server.Connect();
        var source = Source(api);

        var changes = await source.ReadChangesAsync(await source.ReadAsync([LibreNms(7, "sw")]), Now.AddDays(-7), Now);

        var change = Assert.Single(changes);
        Assert.Equal((7, "1", "10", Now.AddDays(-1)), (change.DeviceId, change.SourceDeviceId, change.Backup.Id, change.Backup.ChangedUtc));
        Assert.Contains(server.Requests, r => r.Contains($"&until={Unix(Now)}&"));

        // The version before came with it, so finding it needs nothing more from the server.
        server.Requests.Clear();
        Assert.Equal("9", (await source.ReadChangeAsync(change))!.Previous!.Id);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task A_change_whose_earlier_version_wasnt_listed_is_found_in_the_history()
    {
        var server = new StubUnimus
        {
            Devices = [Device(1, "sw")],
            Changed = [$$"""{"id":1,"backups":[{"id":25,"validSince":{{Unix(Now.AddDays(-25))}},"validUntil":null}]}"""],
            History = Enumerable.Range(0, 30).Select(i => $$"""{"id":{{i}},"validSince":{{Unix(Now.AddDays(-i))}},"validUntil":null,"type":"TEXT"}""").ToList(),
        };
        using var api = server.Connect();
        var source = Source(api);
        var change = Assert.Single(await source.ReadChangesAsync(await source.ReadAsync([LibreNms(7, "sw")]), Now.AddDays(-30), Now));

        Assert.Null(change.Previous);
        Assert.Equal("26", (await source.ReadChangeAsync(change))!.Previous!.Id);
        Assert.Null((await source.ReadChangeAsync(change with { Backup = change.Backup with { Id = "29", ChangedUtc = Now.AddDays(-29) } }))!.Previous);
        Assert.Null(await source.ReadChangeAsync(change with { Backup = change.Backup with { Id = "77" } }));
    }

    [Theory]
    [InlineData(99)]
    [InlineData(105)]
    public async Task A_history_too_long_to_search_isnt_mistaken_for_a_first_backup(int version)
    {
        var server = new StubUnimus
        {
            Devices = [Device(1, "sw")],
            History = Enumerable.Range(0, 120).Select(i => $$"""{"id":{{i}},"validSince":{{Unix(Now.AddDays(-i))}},"validUntil":null,"type":"TEXT"}""").ToList(),
        };
        using var api = server.Connect();
        var changed = Now.AddDays(-version);

        await Assert.ThrowsAsync<ConfigBackupException>(() =>
            Source(api).ReadChangeAsync(new ConfigChange(7, "1", new ConfigBackup($"{version}", changed, changed, true), null)));
    }

    [Fact]
    public async Task A_page_that_isnt_Unimuss_answer_is_reported_as_unreadable()
    {
        using var api = new UnimusApi(NullLogger<UnimusApi>.Instance);
        api.Configure(new UnimusConnection(new Uri("https://unimus.example.net"), "token").WithHandler(() => new HtmlPage()));

        await Assert.ThrowsAsync<ConfigBackupException>(() => Source(api).ReadAsync([LibreNms(1, "sw")]));
    }

    [Fact]
    public async Task Several_backups_start_in_one_request_with_what_was_accepted_and_refused()
    {
        var server = new StubUnimus { Job = _ => (202, """{"data":{"accepted":1,"refused":1,"sentForDiscovery":1,"unManaged":0}}""") };
        using var api = server.Connect();

        var start = await Source(api).StartAsync(["3", "4", "5", "5"]);

        Assert.Equal(new ConfigBackupStart(1, 1, 1, 0), start);
        Assert.Equal(["PATCH /api/v2/jobs/backup?id=3,4,5"], server.Requests);
    }

    [Fact]
    public async Task An_empty_list_is_refused_before_anything_is_sent()
    {
        var server = new StubUnimus();
        using var api = server.Connect();

        await Assert.ThrowsAsync<ArgumentException>(() => api.TriggerBackupsAsync([]));
        await Assert.ThrowsAsync<ArgumentException>(() => api.TriggerBackupsAsync([1, 0]));
        await Assert.ThrowsAsync<ArgumentException>(() => Source(api).StartAsync([]));
        await Assert.ThrowsAsync<ArgumentException>(() => Source(api).StartAsync([""]));

        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task What_started_is_still_reported_when_a_later_batch_fails()
    {
        var asked = 0;
        var server = new StubUnimus { Job = _ => ++asked == 1 ? (202, """{"data":{"accepted":200,"refused":0,"sentForDiscovery":0,"unManaged":0}}""") : (503, "{}") };
        using var api = server.Connect();

        var start = await Source(api).StartAsync(Enumerable.Range(1, 450).Select(i => i.ToString()).ToList());

        Assert.Equal((200, 250), (start.Accepted, start.Unconfirmed));
        Assert.NotNull(start.Problem);
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task What_started_is_still_reported_when_a_later_batch_is_cancelled()
    {
        using var cancel = new CancellationTokenSource();
        var asked = 0;
        var server = new StubUnimus
        {
            Job = _ =>
            {
                if (++asked == 2)
                {
                    cancel.Cancel();
                    throw new OperationCanceledException(cancel.Token);
                }

                return (202, """{"data":{"accepted":200,"refused":0,"sentForDiscovery":0,"unManaged":0}}""");
            },
        };
        using var api = server.Connect();
        var ids = Enumerable.Range(1, 450).Select(i => i.ToString()).ToList();

        var start = await Source(api).StartAsync(ids, cancel.Token);

        Assert.Equal((200, 250), (start.Accepted, start.Unconfirmed));
        Assert.NotNull(start.Problem);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Source(api).StartAsync(ids, cancel.Token));
    }

    [Fact]
    public async Task A_device_Unimus_no_longer_has_isnt_blamed_on_the_token()
    {
        var server = new StubUnimus { Job = _ => (403, """{"timestamp":1,"code":404,"error":"Not Found","message":"Devices not found [5]"}""") };
        using var api = server.Connect();

        var error = await Assert.ThrowsAsync<UnimusApiException>(() => api.TriggerBackupsAsync([5]));

        Assert.False(error.IsAuthenticationFailure);
        Assert.Contains("no longer has", error.Message);
        server.Job = _ => (403, "{}");
        Assert.True((await Assert.ThrowsAsync<UnimusApiException>(() => api.TriggerBackupsAsync([5]))).IsAuthenticationFailure);
    }

    [Fact]
    public async Task Two_devices_compare_with_each_side_named_and_placeholder_lines_dropped()
    {
        var server = new StubUnimus
        {
            Diff = """{"data":{"origDeviceInfo":{"id":1},"revDeviceInfo":{"id":2},"lineGroups":[{"type":"COMMON","originalLines":[{"number":1,"text":"a"}],"revisedLines":[{"number":1,"text":"a"}]},{"type":"CHANGED","originalLines":[{"number":2,"text":"b"},{"number":-1,"text":null}],"revisedLines":[{"number":2,"text":"c"},{"number":3,"text":""}]}]}}""",
        };
        using var api = server.Connect();
        var (one, two) = (Side(1, "one", 10), Side(2, "two", 20));

        var comparison = await Source(api).CompareAsync(one, two);
        var view = comparison.Diff!.Build(new ConfigDiffOptions());

        Assert.Same(one, comparison.Original);
        Assert.Same(two, comparison.Revised);
        Assert.Equal((1, 2, 1), (view.RemovedCount, view.AddedCount, view.ChangeStarts.Count));
        Assert.DoesNotContain(view.Rows, r => r.OldNumber == -1 || r.NewNumber == -1);
        Assert.Equal("--- x\n+++ y\n@@ -1,2 +1,3 @@\n a\n-b\n+c\n+\n", comparison.Diff.ToUnifiedDiff("x", "y"));
        Assert.Equal(["GET /api/v2/backups/diff?origId=10&revId=20"], server.Requests);
    }

    [Fact]
    public async Task Another_devices_comparison_is_refused()
    {
        var server = new StubUnimus { Diff = """{"data":{"origDeviceInfo":{"id":2},"revDeviceInfo":{"id":1},"lineGroups":[]}}""" };
        using var api = server.Connect();

        await Assert.ThrowsAsync<ConfigBackupException>(() => Source(api).CompareAsync(Side(1, "one", 10), Side(2, "two", 20)));
    }

    [Fact]
    public async Task A_binary_backup_isnt_sent_to_be_compared()
    {
        var server = new StubUnimus { Devices = [Device(1, "nas")], Latest = [Latest(1, 10, type: "BINARY")] };
        using var api = server.Connect();
        var source = Source(api);
        var backup = Assert.Single(await source.ReadAsync([LibreNms(1, "nas")])).Latest!;
        server.Requests.Clear();

        var comparison = await source.CompareAsync(new ConfigSide(1, "nas", "1", backup), Side(2, "two", 20));

        Assert.False(backup.IsText);
        Assert.False(comparison.IsComparable);
        Assert.Empty(server.Requests);
    }

    [Theory]
    [InlineData(500, ConfigText)]
    [InlineData(200, "<html>" + ConfigText)]
    public async Task Configuration_text_reaches_neither_an_error_nor_the_log(int status, string body)
    {
        var log = new RecordingLogger();
        var server = new StubUnimus { Answer = (status, body) };
        using var api = server.Connect(log);
        var source = Source(api);

        var compare = await Assert.ThrowsAsync<ConfigBackupException>(() => source.CompareAsync(Side(1, "one", 10), Side(2, "two", 20)));
        var latest = await Assert.ThrowsAsync<UnimusApiException>(() => api.ListLatestBackupsAsync());
        var history = await Assert.ThrowsAsync<UnimusApiException>(() => api.GetBackupsAsync(1));
        var changed = await Assert.ThrowsAsync<UnimusApiException>(() => api.ListChangedDevicesAsync(Now, Now));

        Assert.All(new[] { compare.ToString(), latest.ToString(), changed.ToString(), history.ToString(), string.Join('\n', log.Lines) }, text => Assert.DoesNotContain(ConfigText, text));
    }

    [Fact]
    public void Setting_Unimus_up_and_turning_it_off_are_announced()
    {
        using var api = new StubUnimus().Connect();
        var raised = 0;
        Source(api).ConfigurationChanged += (_, _) => raised++;

        api.Configure(new UnimusConnection(new Uri("https://unimus.example.net/"), "token"));
        api.Clear();
        api.Clear();

        Assert.Equal(2, raised);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(14, 14)]
    [InlineData(9999, 365)]
    public void The_overdue_setting_stays_in_range(int days, int expected)
    {
        var settings = new AppSettings { BackupOverdueDays = days };
        settings.Normalise();
        Assert.Equal(expected, settings.Clone().BackupOverdueDays);
        Assert.Equal(7, new AppSettings().BackupOverdueDays);
    }

    // ------------------------------------------------------------ the example network

    [Fact]
    public async Task The_example_network_has_a_device_in_every_state()
    {
        var (source, devices, api) = await DemoAsync();
        using var _ = api;

        var states = (await source.ReadAsync(devices)).ToDictionary(s => devices.Single(d => d.DeviceId == s.DeviceId).Hostname!.Split('.')[0], s => s.StateAt(DateTime.UtcNow, TimeSpan.FromDays(7)));

        Assert.Equal(ConfigBackupState.Failed, states["edge-fw-01"]);
        Assert.Equal(ConfigBackupState.Overdue, states["bristol-rtr-01"]);
        Assert.Equal(ConfigBackupState.Missing, states["ap-lobby-3"]);
        Assert.Equal(ConfigBackupState.Ambiguous, states["dc-pdu-2"]);
        Assert.Equal(ConfigBackupState.NotFound, states["cam-gate-1"]);
        Assert.Equal(18, states.Values.Count(s => s == ConfigBackupState.Ok));
    }

    [Fact]
    public async Task The_example_network_compares_devices_and_shows_what_changed()
    {
        var (source, devices, api) = await DemoAsync();
        using var _ = api;
        var statuses = await source.ReadAsync(devices);
        ConfigSide Of(string name)
        {
            var device = devices.Single(d => d.Hostname!.StartsWith(name, StringComparison.Ordinal));
            var status = statuses.Single(s => s.DeviceId == device.DeviceId);
            return new ConfigSide(device.DeviceId, name, status.SourceDeviceId!, status.Latest!);
        }

        var devicesApart = await source.CompareAsync(Of("dist-sw-01"), Of("dist-sw-02"));
        var changes = await source.ReadChangesAsync(statuses, DateTime.UtcNow.AddDays(-7), DateTime.UtcNow);
        var change = await source.ReadChangeAsync(changes[0]);

        Assert.True(devicesApart.Diff!.Build(new ConfigDiffOptions()).HasDifferences);
        Assert.Equal(4, changes.Count);
        Assert.Equal(Of("dist-sw-01").Backup, change!.Current);
        var before = await source.CompareAsync(Of("dist-sw-01") with { Backup = change.Previous! }, Of("dist-sw-01"));
        Assert.True(before.Diff!.Build(new ConfigDiffOptions()).HasDifferences);
        Assert.False((await source.CompareAsync(Of("nas-01"), Of("mon-01"))).IsComparable);
    }

    [Fact]
    public async Task A_backup_started_in_the_example_network_is_there_on_the_next_read()
    {
        var (source, devices, api) = await DemoAsync();
        using var _ = api;
        var late = (await source.ReadAsync(devices)).Single(s => s.StateAt(DateTime.UtcNow, TimeSpan.FromDays(7)) == ConfigBackupState.Overdue);

        var start = await source.StartAsync([late.SourceDeviceId!]);

        Assert.Equal(1, start.Accepted);
        Assert.Equal(ConfigBackupState.Ok, (await source.ReadAsync(devices)).Single(s => s.DeviceId == late.DeviceId).StateAt(DateTime.UtcNow, TimeSpan.FromDays(7)));
        await Assert.ThrowsAsync<ConfigBackupException>(() => source.StartAsync(["99999"]));
    }

    private static async Task<(IConfigBackupSource Source, IReadOnlyList<Device> Devices, UnimusApi Api)> DemoAsync()
    {
        var demo = new DemoResponder();
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance);
        using var client = new LibreNmsClient(transport, NullLogger<LibreNmsClient>.Instance);
        client.Connect(demo.Connection());
        var api = new UnimusApi(NullLogger<UnimusApi>.Instance);
        api.Configure(demo.BackupConnection());
        return (Source(api), await client.Devices.ListAsync(), api);
    }

    private static UnimusBackupSource Source(IUnimusApi api) => new(api, new StubSettings());

    private static ConfigSide Side(int id, string name, int backup) => new(id, name, id.ToString(), new ConfigBackup(backup.ToString(), Now, Now, IsText: true));

    private static Device LibreNms(int id, string hostname) => new() { DeviceId = id, Hostname = hostname };

    private static long Unix(DateTime utc) => new DateTimeOffset(utc).ToUnixTimeSeconds();

    private static string Device(int id, string name, string status = "SUCCESSFUL") => $$"""{"id":{{id}},"address":"192.0.2.{{id}}","description":"{{name}}","lastJobStatus":"{{status}}"}""";

    private static string Latest(int deviceId, int backupId, DateTime? since = null, DateTime? until = null, string type = "TEXT") =>
        $$$"""{"deviceId":{{{deviceId}}},"address":"192.0.2.1","backup":{"id":{{{backupId}}},"validSince":{{{Unix(since ?? Now.AddHours(-3))}}},"validUntil":{{{(until is { } u ? Unix(u).ToString() : "null")}}},"type":"{{{type}}}","bytes":"{{{Convert.ToBase64String(Encoding.UTF8.GetBytes(ConfigText))}}}"}}""";

    /// <summary>Unimus with synthetic rows, paged as it pages them.</summary>
    private sealed class StubUnimus : HttpMessageHandler
    {
        public List<string> Devices { get; init; } = [];

        public List<string> Latest { get; init; } = [];

        public List<string> Changed { get; init; } = [];

        public List<string> History { get; init; } = [];

        public string Diff { get; init; } = """{"data":{"lineGroups":[]}}""";

        public Func<string, (int, string)> Job { get; set; } = _ => (202, """{"data":{}}""");

        /// <summary>What every request gets instead.</summary>
        public (int Status, string Body)? Answer { get; init; }

        public List<string> Requests { get; } = [];

        public UnimusApi Connect(ILogger<UnimusApi>? log = null)
        {
            var api = new UnimusApi(log ?? NullLogger<UnimusApi>.Instance);
            api.Configure(new UnimusConnection(new Uri("https://unimus.example.net/"), "token").WithHandler(() => this));
            return api;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var target = request.RequestUri!.PathAndQuery;
            lock (Requests)
            {
                Requests.Add($"{request.Method} {target}");
            }

            var (status, body) = Answer
                ?? (target.Contains("jobs/backup") ? Job(target)
                : target.Contains("backups/diff") ? (200, Diff)
                : (200, Page(target.Contains("backups/latest") ? Latest : target.Contains("findByChangedBackup") ? Changed : target.Contains("/backups?") ? History : Devices, target)));
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }

        private static string Page(List<string> rows, string target)
        {
            var query = target.Split('?')[1].Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => p[1]);
            var (page, size) = (int.Parse(query["page"]), int.Parse(query["size"]));
            return $$$"""{"data":[{{{string.Join(',', rows.Skip(page * size).Take(size))}}}],"paginator":{"totalCount":{{{rows.Count}}},"totalPages":{{{(rows.Count + size - 1) / size}}},"page":{{{page}}},"size":{{{size}}}}}""";
        }
    }

    private sealed class StubSettings : ISettingsStore
    {
        public AppSettings Current { get; } = new();

        public event EventHandler<AppSettings>? Changed
        {
            add { }
            remove { }
        }

        public AppSettings Load() => Current;

        public void Save()
        {
        }

        public void SaveQuietly()
        {
        }

        public void Replace(AppSettings settings) => throw new NotSupportedException();
    }

    private sealed class RecordingLogger : ILogger<UnimusApi>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception) + exception);
    }

    /// <summary>A proxy's sign-in page, answering in Unimus's place.</summary>
    private sealed class HtmlPage : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Sign in</html>", Encoding.UTF8, "text/html") });
    }
}
