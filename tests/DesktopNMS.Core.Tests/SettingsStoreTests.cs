using DesktopNMS.Core.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>Always against a temporary file - never the real per-user settings.</summary>
public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "dashynms-tests-" + Guid.NewGuid().ToString("N"));

    public SettingsStoreTests()
    {
        Directory.CreateDirectory(_folder);
    }

    private string SettingsFile => Path.Combine(_folder, "settings.json");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Save_writes_the_file_even_with_nothing_listening()
    {
        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        store.Current.Theme = AppTheme.Light;

        store.Save();

        Assert.True(File.Exists(SettingsFile));
        var reloaded = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        Assert.Equal(AppTheme.Light, reloaded.Current.Theme);
    }

    [Fact]
    public void Save_raises_Changed_after_writing()
    {
        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        var fileExistedWhenRaised = false;
        store.Changed += (_, _) => fileExistedWhenRaised = File.Exists(SettingsFile);

        store.Save();

        Assert.True(fileExistedWhenRaised);
    }

    [Fact]
    public void Checked_save_notifies_only_after_the_value_is_persisted()
    {
        ICheckedSettingsStore store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        store.Current.IntelligenceEnabled = false;
        var calls = 0;
        store.Changed += (_, _) =>
        {
            calls++;
            Assert.False(new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile).Current.IntelligenceEnabled);
        };
        Assert.True(store.TrySave());
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Checked_save_reports_failure_without_notifying_and_preserves_the_previous_file()
    {
        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        store.Current.IntelligenceEnabled = false;
        Assert.True(store.TrySave());
        // A directory at the temporary-file path fails on Windows, macOS and Linux,
        // including privileged test processes where permissions-based failures do not.
        Directory.CreateDirectory(SettingsFile + ".tmp");
        store.Current.IntelligenceEnabled = true;
        var calls = 0;
        store.Changed += (_, _) => calls++;
        Assert.False(store.TrySave());
        Assert.Equal(0, calls);
        Assert.True(store.Current.IntelligenceEnabled); // The caller owns rollback.
        Assert.False(new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile).Current.IntelligenceEnabled);
    }

    [Fact]
    public void Legacy_save_keeps_its_best_effort_notification_contract_on_failure()
    {
        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        Directory.CreateDirectory(SettingsFile + ".tmp");
        var calls = 0;
        store.Changed += (_, _) => calls++;
        store.Save();
        Assert.Equal(1, calls);
        Assert.False(File.Exists(SettingsFile));
    }

    [Fact]
    public void A_fresh_install_gets_the_shipped_defaults()
    {
        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);

        Assert.True(store.Current.JigglePhysicsOnMaps);
        Assert.Equal(AppTheme.System, store.Current.Theme);
        Assert.True(store.Current.ServerTimestampsAreUtc);
        Assert.True(store.Current.ShowRecentlyViewedDevices);
        Assert.True(store.Current.ShowDeviceLogos);
        Assert.Equal(5, store.Current.RecentlyViewedDeviceCount);
        Assert.Equal(DeviceNameStyle.SysName, store.Current.DeviceNameStyle);
        Assert.Equal(StartupTab.Dashboard, store.Current.StartupTab);
        Assert.True(store.Current.DownloadUpdatesAutomatically);
        Assert.False(store.Current.IntelligenceSingleChatMode);
        Assert.Equal(DiagnosticsSharingPreference.Undecided, store.Current.DiagnosticsSharing);
        Assert.Equal(AppSettings.PortsLayoutTable, store.Current.PortsLayout);
        Assert.False(store.Current.DependencyMapCards);
    }

    [Fact]
    public void The_dependencies_map_choices_survive_a_save()
    {
        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        var changed = store.Current.Clone();
        changed.DefaultMap = AppSettings.DefaultMapDependencies;
        changed.DependencyMapCards = true;
        store.Replace(changed);

        var reopened = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);

        Assert.Equal(AppSettings.DefaultMapDependencies, reopened.Current.DefaultMap);
        Assert.True(reopened.Current.DependencyMapCards);
    }

    [Fact]
    public void An_existing_file_keeps_the_values_it_was_saved_with()
    {
        File.WriteAllText(SettingsFile, """
            {
              "jigglePhysicsOnMaps": false,
              "theme": "Dark",
              "serverTimestampsAreUtc": false,
              "recentlyViewedDeviceCount": 10,
              "deviceNameStyle": "Hostname"
            }
            """);

        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);

        Assert.False(store.Current.JigglePhysicsOnMaps);
        Assert.Equal(AppTheme.Dark, store.Current.Theme);
        Assert.False(store.Current.ServerTimestampsAreUtc);
        Assert.Equal(10, store.Current.RecentlyViewedDeviceCount);
        Assert.Equal(DeviceNameStyle.Hostname, store.Current.DeviceNameStyle);
        Assert.True(store.Current.DownloadUpdatesAutomatically);
        Assert.False(store.Current.IntelligenceSingleChatMode);
        Assert.Equal(DiagnosticsSharingPreference.Undecided, store.Current.DiagnosticsSharing);
        Assert.Equal(AppSettings.PortsLayoutTable, store.Current.PortsLayout);
    }

    [Fact]
    public void Turning_device_logos_off_survives_save_reload_and_clone()
    {
        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        store.Current.ShowDeviceLogos = false;

        store.Save();

        var reloaded = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        Assert.False(reloaded.Current.ShowDeviceLogos);
        Assert.False(reloaded.Current.Clone().ShowDeviceLogos);
    }

    [Fact]
    public void A_settings_file_without_a_diagnostics_choice_keeps_the_prompt_pending()
    {
        File.WriteAllText(SettingsFile, "{}");

        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);

        Assert.Equal(DiagnosticsSharingPreference.Undecided, store.Current.DiagnosticsSharing);
    }

    [Theory]
    [InlineData(DiagnosticsSharingPreference.Undecided)]
    [InlineData(DiagnosticsSharingPreference.None)]
    [InlineData(DiagnosticsSharingPreference.ErrorsOnly)]
    [InlineData(DiagnosticsSharingPreference.UsageOnly)]
    [InlineData(DiagnosticsSharingPreference.ErrorsAndUsage)]
    public void Diagnostics_sharing_choice_survives_save_and_reload(DiagnosticsSharingPreference choice)
    {
        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        store.Current.DiagnosticsSharing = choice;

        store.Save();

        var reloaded = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        Assert.Equal(choice, reloaded.Current.DiagnosticsSharing);
    }

    [Theory]
    [InlineData(DiagnosticsSharingPreference.Undecided)]
    [InlineData(DiagnosticsSharingPreference.None)]
    [InlineData(DiagnosticsSharingPreference.ErrorsOnly)]
    [InlineData(DiagnosticsSharingPreference.UsageOnly)]
    [InlineData(DiagnosticsSharingPreference.ErrorsAndUsage)]
    public void Editing_a_clone_keeps_diagnostics_sharing_choice_until_changed(DiagnosticsSharingPreference choice)
    {
        var settings = new AppSettings { DiagnosticsSharing = choice };

        var edited = settings.Clone();

        Assert.Equal(choice, edited.DiagnosticsSharing);
        edited.DiagnosticsSharing = choice == DiagnosticsSharingPreference.None
            ? DiagnosticsSharingPreference.ErrorsAndUsage
            : DiagnosticsSharingPreference.None;
        Assert.Equal(choice, settings.DiagnosticsSharing);
    }

    [Fact]
    public void Legacy_diagnostics_consent_remains_launch_only_after_reload()
    {
        File.WriteAllText(SettingsFile, "{\"diagnosticsSharing\":\"UsageOnly\"}");
        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        Assert.Equal(DiagnosticsSharingPreference.UsageOnly, store.Current.DiagnosticsSharing);
        Assert.Equal(0, store.Current.DiagnosticsConsentVersion);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(99)]
    public void Diagnostics_consent_version_survives_clone_and_reload(int version)
    {
        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        store.Current.DiagnosticsSharing = DiagnosticsSharingPreference.ErrorsAndUsage;
        store.Current.DiagnosticsConsentVersion = version;
        var edited = store.Current.Clone();
        Assert.Equal(version, edited.DiagnosticsConsentVersion);
        edited.DiagnosticsConsentVersion = version + 1;
        Assert.Equal(version, store.Current.DiagnosticsConsentVersion);
        store.Save();
        var reloaded = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        Assert.Equal(version, reloaded.Current.DiagnosticsConsentVersion);
        Assert.Equal(DiagnosticsSharingPreference.ErrorsAndUsage, reloaded.Current.DiagnosticsSharing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Automatic_update_downloads_survive_save_and_reload(bool enabled)
    {
        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        store.Current.DownloadUpdatesAutomatically = enabled;

        store.Save();

        var reloaded = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        Assert.Equal(enabled, reloaded.Current.DownloadUpdatesAutomatically);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Editing_a_clone_keeps_automatic_downloads_until_changed(bool enabled)
    {
        var settings = new AppSettings { DownloadUpdatesAutomatically = enabled };

        var edited = settings.Clone();

        Assert.Equal(enabled, edited.DownloadUpdatesAutomatically);
        edited.DownloadUpdatesAutomatically = !enabled;
        Assert.Equal(enabled, settings.DownloadUpdatesAutomatically);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Single_chat_mode_survives_save_and_reload(bool enabled)
    {
        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        store.Current.IntelligenceSingleChatMode = enabled;

        store.Save();

        var reloaded = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        Assert.Equal(enabled, reloaded.Current.IntelligenceSingleChatMode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Editing_a_clone_keeps_single_chat_mode_until_changed(bool enabled)
    {
        var settings = new AppSettings { IntelligenceSingleChatMode = enabled };

        var edited = settings.Clone();

        Assert.Equal(enabled, edited.IntelligenceSingleChatMode);
        edited.IntelligenceSingleChatMode = !enabled;
        Assert.Equal(enabled, settings.IntelligenceSingleChatMode);
    }

    [Fact]
    public void Network_search_settings_survive_save_reload_and_clone()
    {
        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        store.Current.NetworkSearchMacFormat = "Dotted";
        store.Current.RememberNetworkSearch("192.0.2.117");
        store.Current.RememberNetworkSearch("00:00:5e:00:53:68");

        store.Save();

        var reloaded = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile).Current;
        Assert.Equal(Search.MacAddressFormat.Dotted, reloaded.NetworkSearchMacFormatValue);
        Assert.Equal(["00:00:5e:00:53:68", "192.0.2.117"], reloaded.NetworkSearchRecent);
        var clone = reloaded.Clone();
        Assert.Equal(["00:00:5e:00:53:68", "192.0.2.117"], clone.NetworkSearchRecent);
        clone.RememberNetworkSearch("192.0.2.1");
        Assert.Equal(2, reloaded.NetworkSearchRecent.Count);
    }

    [Fact]
    public void Recent_network_searches_move_a_repeat_to_the_front_and_stop_at_the_limit()
    {
        var settings = new AppSettings();
        for (var i = 1; i <= 12; i++)
        {
            settings.RememberNetworkSearch($"192.0.2.{i}");
        }

        settings.RememberNetworkSearch(" 192.0.2.5 ");
        settings.RememberNetworkSearch("   ");

        Assert.Equal(AppSettings.MaxNetworkSearchRecent, settings.NetworkSearchRecent.Count);
        Assert.Equal("192.0.2.5", settings.NetworkSearchRecent[0]);
        Assert.Single(settings.NetworkSearchRecent, q => q == "192.0.2.5");
    }

    [Theory]
    [InlineData("\"Morse\"")]
    [InlineData("\"dotted\"")]
    [InlineData("null")]
    public void An_unknown_mac_format_in_the_file_reads_as_colons(string json)
    {
        File.WriteAllText(SettingsFile, "{ \"networkSearchMacFormat\": " + json + ", \"networkSearchRecent\": null }");

        var current = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile).Current;

        Assert.Equal(Search.MacAddressFormat.Colon, current.NetworkSearchMacFormatValue);
        Assert.Equal("Colon", current.NetworkSearchMacFormat);
        Assert.Empty(current.NetworkSearchRecent);
    }

    [Fact]
    public void The_sensor_grouping_defaults_to_none_and_survives_save_reload_and_clone()
    {
        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        Assert.Equal("None", store.Current.SensorGroupBy);
        store.Current.SensorGroupBy = "Measurement";

        store.Save();

        var reloaded = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        Assert.Equal("Measurement", reloaded.Current.SensorGroupBy);
        Assert.Equal("Measurement", reloaded.Current.Clone().SensorGroupBy);
    }

    [Fact]
    public void A_new_settings_object_shows_ports_as_a_table()
    {
        Assert.Equal(AppSettings.PortsLayoutTable, new AppSettings().PortsLayout);
    }

    [Theory]
    [InlineData(AppSettings.PortsLayoutTable)]
    [InlineData(AppSettings.PortsLayoutCards)]
    public void The_ports_layout_survives_save_reload_and_clone(string layout)
    {
        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        store.Current.PortsLayout = layout;

        store.Save();

        var reloaded = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        Assert.Equal(layout, reloaded.Current.PortsLayout);
        Assert.Equal(layout, reloaded.Current.Clone().PortsLayout);
    }

    [Fact]
    public void Editing_a_clone_keeps_the_ports_layout_until_changed()
    {
        var settings = new AppSettings { PortsLayout = AppSettings.PortsLayoutCards };

        var edited = settings.Clone();

        Assert.Equal(AppSettings.PortsLayoutCards, edited.PortsLayout);
        edited.PortsLayout = AppSettings.PortsLayoutTable;
        Assert.Equal(AppSettings.PortsLayoutCards, settings.PortsLayout);
    }

    [Theory]
    [InlineData("\"Grid\"")]
    [InlineData("\"cards\"")]
    [InlineData("\"\"")]
    [InlineData("null")]
    public void An_unknown_ports_layout_in_the_file_reads_as_the_table(string json)
    {
        File.WriteAllText(SettingsFile, "{ \"portsLayout\": " + json + " }");

        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);

        Assert.Equal(AppSettings.PortsLayoutTable, store.Current.PortsLayout);
    }
}
