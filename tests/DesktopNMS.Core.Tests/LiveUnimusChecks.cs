using System.Diagnostics;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Backups;
using DesktopNMS.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace DesktopNMS.Core.Tests;

/// <summary>Runs only when <c>DASHYNMS_LIVE_UNIMUS_URL</c> and <c>DASHYNMS_LIVE_UNIMUS_TOKEN</c> are set - never in CI.</summary>
public sealed class LiveUnimusFactAttribute : FactAttribute
{
    public LiveUnimusFactAttribute()
    {
        if (LiveUnimusChecks.Url is null || LiveUnimusChecks.Token is null)
        {
            Skip = "Set DASHYNMS_LIVE_UNIMUS_URL and DASHYNMS_LIVE_UNIMUS_TOKEN to check a live Unimus server (#237).";
        }
    }
}

/// <summary>
/// Unimus read as the Backups page reads it (#237), against a real server.
/// Nothing is written and no backup is started. The output is counts and ages
/// only - no names, addresses or configuration - so it can go on the issue.
/// </summary>
public class LiveUnimusChecks(ITestOutputHelper output)
{
    internal static string? Url => Environment.GetEnvironmentVariable("DASHYNMS_LIVE_UNIMUS_URL") is { Length: > 0 } url ? url : null;

    internal static string? Token => Environment.GetEnvironmentVariable("DASHYNMS_LIVE_UNIMUS_TOKEN") is { Length: > 0 } token ? token : null;

    [LiveUnimusFact]
    public async Task Every_devices_backups_changes_and_a_comparison_of_two()
    {
        Assert.True(UnimusConnection.TryParseWebRoot(Url, out var root, out _));
        using var api = new UnimusApi(NullLogger<UnimusApi>.Instance);
        api.Configure(new UnimusConnection(root!, Token!));
        var source = new UnimusBackupSource(api, new SettingsStoreStub());

        // Unimus's own devices stand in for LibreNMS's, by address.
        var known = await api.ListAllDevicesAsync();
        var devices = known.Select(d => new Device { DeviceId = d.Id, Hostname = d.Address ?? string.Empty }).ToList();
        var clock = Stopwatch.StartNew();
        var statuses = await source.ReadAsync(devices);
        output.WriteLine($"{statuses.Count} devices in {clock.ElapsedMilliseconds} ms: {string.Join(", ", statuses.GroupBy(s => s.StateAt(DateTime.UtcNow, TimeSpan.FromDays(7))).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}"))}");

        var working = statuses.Where(s => s is { LastJob: ConfigBackupJob.Successful, Latest: not null }).Select(s => s.Latest!).ToList();
        if (working.Count > 0)
        {
            output.WriteLine($"Last job successful: last seen at most {working.Max(b => (DateTime.UtcNow - b.LastSeenUtc).TotalDays):0.0} days ago, changed at most {working.Max(b => (DateTime.UtcNow - b.ChangedUtc).TotalDays):0.0}");
        }

        var changes = await source.ReadChangesAsync(statuses, DateTime.UtcNow.AddDays(-7), DateTime.UtcNow);
        Assert.All(changes, c => Assert.True(c.Backup.ChangedUtc >= DateTime.UtcNow.AddDays(-7).AddMinutes(-1)));
        output.WriteLine($"{changes.Count} changes to {changes.Select(c => c.DeviceId).Distinct().Count()} devices in a week");
        if (changes.Count > 0)
        {
            var versions = await source.ReadChangeAsync(changes[0]);
            Assert.NotNull(versions);
            output.WriteLine($"The newest change {(versions.Previous is null ? "is a first backup" : "has an earlier version")}");
        }

        var text = statuses.Where(s => s.Latest is { IsText: true }).Take(2).Select(s => new ConfigSide(s.DeviceId, "device", s.SourceDeviceId!, s.Latest!)).ToList();
        if (text.Count == 2)
        {
            var view = (await source.CompareAsync(text[0], text[1])).Diff!.Build(new ConfigDiffOptions());
            Assert.DoesNotContain(view.Rows, r => r.OldNumber < 0 || r.NewNumber < 0 || r.Text is null);
            Assert.False((await source.CompareAsync(text[0], text[0])).Diff!.Build(new ConfigDiffOptions()).HasDifferences);
            output.WriteLine($"Two devices compared: {view.ChangeStarts.Count} changes, +{view.AddedCount} -{view.RemovedCount}");
        }
    }

    private sealed class SettingsStoreStub : Configuration.ISettingsStore
    {
        public Configuration.AppSettings Current { get; } = new();

        public event EventHandler<Configuration.AppSettings>? Changed
        {
            add { }
            remove { }
        }

        public Configuration.AppSettings Load() => Current;

        public void Save()
        {
        }

        public void SaveQuietly()
        {
        }

        public void Replace(Configuration.AppSettings settings) => throw new NotSupportedException();
    }
}
