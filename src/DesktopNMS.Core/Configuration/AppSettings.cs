using System.Text.Json;
using System.Text.Json.Serialization;
using DesktopNMS.Core.Alerting;
using DesktopNMS.Core.Intelligence;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Updates;

namespace DesktopNMS.Core.Configuration;

public enum DiagnosticsSharingPreference
{
    Undecided = 0,
    None = 1,
    ErrorsOnly = 2,
    UsageOnly = 3,
    ErrorsAndUsage = 4,
}

/// <summary>
/// Which tab to show when DashyNMS starts. Mirrors DesktopNMS.ViewModels.MainTab,
/// duplicated here rather than referenced so this Core project does not depend
/// on the WPF view-model project.
/// </summary>
public enum StartupTab
{
    Dashboard,
    Devices,
    Health,
    Alerts,
    Groups,
    Locations,
}

/// <summary>
/// The base colour palette the app is styled from - see Themes/Palette.Dark.xaml
/// and Themes/Palette.Light.xaml. Changing this needs a restart to take
/// effect (unlike <see cref="AppSettings.AccentColor"/>, which applies live) -
/// WPF resolves the styles built from it once, when they are first parsed.
/// </summary>
public enum AppTheme
{
    Dark,
    Light,

    /// <summary>Whichever Windows is set to for apps (Settings, Personalisation, Colours) when DashyNMS starts (#81).</summary>
    System,
}

public static class AppThemeExtensions
{
    /// <summary>The palette to actually use: Dark or Light, with <see cref="AppTheme.System"/> resolved from Windows' own app setting.</summary>
    public static AppTheme Resolve(this AppTheme theme, bool windowsUsesLightTheme) => theme switch
    {
        AppTheme.Light => AppTheme.Light,
        AppTheme.System => windowsUsesLightTheme ? AppTheme.Light : AppTheme.Dark,
        _ => AppTheme.Dark,
    };
}

/// <summary>
/// Everything DesktopNMS persists between runs, apart from the API token which
/// is encrypted separately by <see cref="Security.ITokenProtector"/>.
/// </summary>
public sealed class AppSettings
{
    /// <summary>Hard ceiling on <see cref="RecentlyViewedDeviceCount"/> itself, independent of whatever the user picks.</summary>
    public const int MaxRecentlyViewedDeviceCount = 25;

    /// <summary>Root URL of the LibreNMS web UI, e.g. https://nms.example.com/.</summary>
    public string? ServerUrl { get; set; }

    /// <summary>
    /// Another address for the same LibreNMS server - an IP, or another name -
    /// used once the main one stops answering, until switched back by hand.
    /// See <see cref="Api.ServerFailover"/>.
    /// </summary>
    public string? BackupServerAddress { get; set; }

    /// <summary>Ask before trusting a certificate the normal checks reject (self-signed, internal CA, wrong name) - then only the certificates in <see cref="TrustedCertificates"/> are accepted (#189).</summary>
    public bool AllowUntrustedCertificate { get; set; }

    /// <summary>SHA-256 fingerprints ("AB:CD:...") of the LibreNMS server certificates the user has accepted - see <see cref="Security.CertificateTrust"/>.</summary>
    public List<string> TrustedCertificates { get; set; } = new();

    /// <summary>Per-request HTTP timeout.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// How often to refresh, in seconds. Alerts polls continuously in the
    /// background at this interval; Devices and Health use it too, but only
    /// once each has been shown at least once (see AutoRefreshTimer).
    /// </summary>
    public int PollIntervalSeconds { get; set; } = 60;

    /// <summary>Keep the API token on this machine (DPAPI-encrypted) so sign-in is not needed each launch.</summary>
    public bool RememberToken { get; set; } = true;

    /// <summary>
    /// True if the LibreNMS server stores alert timestamps in UTC - the default
    /// (#222). Turn it off for a server that stores them in its local time.
    /// </summary>
    public bool ServerTimestampsAreUtc { get; set; } = true;

    /// <summary>Also fetch alerts in state 0 (recovered) so they can be shown and can raise recovery toasts.</summary>
    public bool IncludeRecoveredAlerts { get; set; }

    /// <summary>Which device name to show in the alert list.</summary>
    public DeviceNameStyle DeviceNameStyle { get; set; } = DeviceNameStyle.SysName;

    /// <summary>
    /// Fetch the faults (the rows the rule matched) for the selected alert.
    /// Costs one extra request per selection, so it can be turned off.
    /// </summary>
    public bool LoadAlertFaults { get; set; } = true;

    /// <summary>Closing the window hides it to the notification area instead of exiting.</summary>
    public bool MinimiseToTrayOnClose { get; set; } = true;

    /// <summary>Start hidden in the notification area.</summary>
    public bool StartMinimised { get; set; }

    /// <summary>Register a Run key so DesktopNMS starts at sign-in.</summary>
    public bool StartWithWindows { get; set; }

    /// <summary>Which tab is showing when the main window first appears.</summary>
    public StartupTab StartupTab { get; set; } = StartupTab.Dashboard;

    /// <summary>Download available updates in the background instead of only notifying.</summary>
    public bool DownloadUpdatesAutomatically { get; set; } = true;

    /// <summary>
    /// The newest release tag DashyNMS has already shown an update toast for,
    /// so the same "update available" notice does not repeat on every launch.
    /// </summary>
    public string? LastNotifiedUpdateVersion { get; set; }

    /// <summary>The version that last ran - a different one at start-up means DashyNMS was just updated, worth saying so.</summary>
    public string? LastRunVersion { get; set; }

    /// <summary>The release whose "What's new" (#227) has been shown, or counted as seen on a fresh install - shown once per release.</summary>
    public string? WhatsNewShownVersion { get; set; }

    /// <summary>The main window's sidebar shows its labels (the hamburger button) rather than icons only.</summary>
    public bool NavExpanded { get; set; }

    /// <summary>Device Details' sidebar shows its labels and section headings (the default) rather than icons only.</summary>
    public bool DeviceNavExpanded { get; set; } = true;

    private UpdateChannel? _updateChannel;
    private bool _includePreviewBuilds;

    /// <summary>
    /// Which builds update checks offer, both for the Settings check and the
    /// background one. Settings saved before the channels use
    /// <see cref="IncludePreviewBuilds"/>: on becomes Nightly, which replaced
    /// the previews.
    /// </summary>
    public UpdateChannel UpdateChannel
    {
        get => _updateChannel ?? (IncludePreviewBuilds ? UpdateChannel.Nightly : UpdateChannel.Stable);
        set
        {
            _updateChannel = value;
            _includePreviewBuilds = value != UpdateChannel.Stable;
        }
    }

    /// <summary>
    /// The choice <see cref="UpdateChannel"/> replaced, still saved so that an
    /// app from before the channels keeps getting prereleases. Changing it
    /// moves the channel when the two would disagree.
    /// </summary>
    public bool IncludePreviewBuilds
    {
        get => _includePreviewBuilds;
        set
        {
            _includePreviewBuilds = value;
            if (_updateChannel is { } channel && value != (channel != UpdateChannel.Stable))
            {
                _updateChannel = value ? UpdateChannel.Nightly : UpdateChannel.Stable;
            }
        }
    }

    /// <summary>Desktop's diagnostics choice. Undecided leaves sharing off and the consent prompt pending.</summary>
    public DiagnosticsSharingPreference DiagnosticsSharing { get; set; }

    /// <summary>
    /// Version of Desktop's diagnostics disclosure explicitly accepted with the choice.
    /// Zero identifies legacy launch-only consent. Consumers must not infer consent to
    /// broader collection from the preference alone, or accept unknown future versions.
    /// This metadata does not itself enable any collection.
    /// </summary>
    public int DiagnosticsConsentVersion { get; set; }

    /// <summary>
    /// Skip the confirmation prompt before a large bulk alert acknowledge/
    /// unacknowledge (see MainViewModel's bulk-confirm threshold). Set when
    /// the user ticks "don't ask me again" on that prompt; re-enabled from
    /// Settings &gt; Alert display.
    /// </summary>
    public bool SuppressBulkAlertActionConfirmation { get; set; }

    /// <summary>A count badge on the main window's Alerts tab - red when any counted alert is critical, orange otherwise.</summary>
    public bool ShowAlertTabBadge { get; set; } = true;

    /// <summary>Whether <see cref="ShowAlertTabBadge"/>'s count includes acknowledged alerts, not just active ones.</summary>
    public bool AlertTabBadgeIncludesAcknowledged { get; set; } = true;

    public NotificationSettings Notifications { get; set; } = new();

    public AlertFilterSettings Filter { get; set; } = new();

    /// <summary>Unimus config-backup integration (issue #115) - see <see cref="UnimusSettings"/>. The API token itself is encrypted separately by <see cref="Security.IUnimusTokenProtector"/>, the same split as the main LibreNMS token.</summary>
    public UnimusSettings Unimus { get; set; } = new();

    public const int DefaultBackupOverdueDays = 7;

    public const int MaxBackupOverdueDays = 365;

    /// <summary>How many days without a configuration backup make a device's overdue (#237). Whichever product takes them.</summary>
    public int BackupOverdueDays { get; set; } = DefaultBackupOverdueDays;

    /// <summary>Graylog log integration (issue #114) - see <see cref="GraylogSettings"/>. The password itself is encrypted separately by <see cref="Security.IGraylogPasswordProtector"/>, the same split as the Unimus token.</summary>
    public GraylogSettings Graylog { get; set; } = new();

    /// <summary>Warning/critical bands applied to dBm sensors on the Health tab.</summary>
    public DbmThresholdSettings DbmThresholds { get; set; } = new();

    /// <summary>Warning/critical bands applied to "signal" sensors on the Health tab.</summary>
    public SignalThresholdSettings SignalThresholds { get; set; } = new();

    /// <summary>Warning/critical bands applied to temperature sensors on the Health tab.</summary>
    public BandThresholdSettings TemperatureThresholds { get; set; } = BandThresholdSettings.TemperatureDefaults();

    /// <summary>Warning/critical bands applied to fan-speed sensors on the Health tab.</summary>
    public BandThresholdSettings FanSpeedThresholds { get; set; } = BandThresholdSettings.FanSpeedDefaults();

    /// <summary>
    /// When a sensor has its own warning/critical limit configured in
    /// LibreNMS, that normally wins over the threshold below it for whichever
    /// bound it specifies (a device-specific limit is more accurate than one
    /// fleet-wide guess). Turning this on reverts to always using the
    /// thresholds below, ignoring what is configured on the sensor itself.
    /// </summary>
    public bool OverrideSensorLimitsWithAppThresholds { get; set; }

    private List<DashboardWidget> _legacyDashboardWidgets = new();

    /// <summary>
    /// The default dashboard's widgets (grid position/span, title, type, and -
    /// for a Sensors widget - which sensors it shows). Still stored on its own
    /// now that there are several <see cref="Dashboards"/> (desktop#93), so
    /// DashyNMS Mobile and older desktop builds keep reading one layout: it is
    /// the same list as the default dashboard's, never a copy. Before
    /// <see cref="Normalise"/> has seen a settings file from before several
    /// dashboards, it holds that file's single layout.
    /// </summary>
    [JsonIgnore]
    public List<DashboardWidget> DashboardWidgets
    {
        get => DefaultDashboard?.Widgets ?? _legacyDashboardWidgets;
        set
        {
            if (DefaultDashboard is { } dashboard)
            {
                dashboard.Widgets = value ?? new List<DashboardWidget>();
            }
            else
            {
                _legacyDashboardWidgets = value ?? new List<DashboardWidget>();
            }
        }
    }

    /// <summary>
    /// <see cref="DashboardWidgets"/> as stored. Reading always lands in the
    /// legacy list, whatever order the file's properties come in, and
    /// <see cref="Normalise"/> decides: <see cref="Dashboards"/> win when the
    /// file has them, so a hand edit that puts them first can't let this copy
    /// overwrite a dashboard before <see cref="DefaultDashboardId"/> is read.
    /// </summary>
    [JsonInclude]
    [JsonPropertyName("dashboardWidgets")]
    internal List<DashboardWidget> StoredDashboardWidgets
    {
        get => DashboardWidgets;
        set => _legacyDashboardWidgets = value ?? new List<DashboardWidget>();
    }

    /// <summary>Every dashboard, in the order the switcher lists them (desktop#93). Never empty once normalised.</summary>
    public List<DashboardDefinition> Dashboards { get; set; } = new();

    /// <summary>Which of <see cref="Dashboards"/> opens when the app starts; the first one when it names none that exists.</summary>
    public string? DefaultDashboardId { get; set; }

    /// <summary>The dashboard <see cref="DefaultDashboardId"/> names, or the first one; null only before a pre-#93 file is normalised.</summary>
    [JsonIgnore]
    public DashboardDefinition? DefaultDashboard =>
        Dashboards?.FirstOrDefault(d => d.Id == DefaultDashboardId) ?? Dashboards?.FirstOrDefault();

    /// <summary>The empty Dashboard's welcome card (#233) was turned off with "Don't show again".</summary>
    public bool WelcomeDismissed { get; set; }

    /// <summary>
    /// Devices opened in a Device View recently, most-recent first, capped at
    /// <see cref="RecentlyViewedDeviceCount"/>. Shown on the Devices tab (if
    /// <see cref="ShowRecentlyViewedDevices"/> is on) and available as its own
    /// Dashboard widget.
    /// </summary>
    public List<RecentlyViewedDevice> RecentlyViewedDevices { get; set; } = new();

    /// <summary>Shows the recently-viewed strip above the Devices tab's grid. Does not affect the Dashboard widget, which is opt-in by adding it.</summary>
    public bool ShowRecentlyViewedDevices { get; set; } = true;

    /// <summary>
    /// Shows the device's own logo, fetched from the LibreNMS server and kept
    /// on this computer (see Services.DeviceLogoCache), where an app has a
    /// place for it. Off means nothing is fetched.
    /// </summary>
    public bool ShowDeviceLogos { get; set; } = true;

    /// <summary>
    /// Pinning devices to the top of the Devices tab (#98). Off hides the pin
    /// column and actions and stops pinned devices sorting first, and takes
    /// "Pinned devices" off the Dashboard's widget menu - without forgetting
    /// <see cref="PinnedDevices"/>, so turning it back on restores them.
    /// </summary>
    public bool EnablePinnedDevices { get; set; } = true;

    /// <summary>
    /// Whether the Intelligence tab is shown. Off hides it from the sidebar
    /// and stops its network tools; a ChatGPT sign-in is kept, so turning it
    /// back on carries on where it was.
    /// </summary>
    public bool IntelligenceEnabled { get; set; } = true;

    /// <summary>Opt-in cosmetic companion on the Intelligence tab.</summary>
    public bool IntelligenceMascotEnabled { get; set; }

    /// <summary>Use one in-memory chat instead of saving conversation history.</summary>
    public bool IntelligenceSingleChatMode { get; set; }

    /// <summary>Allow current public information to be looked up using hosted web search.</summary>
    public bool IntelligenceWebSearchEnabled { get; set; } = true;

    /// <summary>
    /// The detail level a new chat starts with - see <see cref="IntelligenceDetail"/>. Named for the
    /// reply styles it replaced (#329 in DashyNMS/desktop), so saved settings carry over; read it
    /// through <see cref="IntelligenceDetail.Normalize"/>, which maps the old values.
    /// </summary>
    public string IntelligenceReplyStyle { get; set; } = IntelligenceDetail.Default;

    public bool IntelligenceColourStatusIndicators { get; set; } = true;

    /// <summary>
    /// Use <see cref="IntelligencePersonality"/> in answers (#608 in DashyNMS/desktop).
    /// Off keeps the text for later.
    /// </summary>
    public bool IntelligencePersonalityEnabled { get; set; }

    /// <summary>
    /// How the user would like Dashy to sound - tone and voice only, sent below
    /// DashyNMS's own rules. Read it through <see cref="Intelligence.IntelligencePersonality.Effective"/>.
    /// </summary>
    public string IntelligencePersonality { get; set; } = string.Empty;

    /// <summary>A "what's sent" notice was accepted - possibly an older one; <see cref="IntelligenceConsentVersion"/> says which.</summary>
    public bool IntelligenceConsentGiven { get; set; }

    /// <summary>
    /// Which version of the "what's sent" notice was accepted (#323 in
    /// DashyNMS/desktop). 0 for one accepted before notices had versions;
    /// the notice is shown again until <see cref="Intelligence.IntelligenceConsent.CurrentVersion"/> is accepted.
    /// </summary>
    public int IntelligenceConsentVersion { get; set; }

    /// <summary>The ChatGPT model a new conversation starts with (its slug); the first listed when unset or no longer offered.</summary>
    public string? IntelligenceModel { get; set; }

    /// <summary>
    /// The preferred provider for new conversations, or an empty string to let the app choose:
    /// <see cref="IntelligenceProviderChatGpt"/>,
    /// <see cref="IntelligenceProviderCodex"/>, <see cref="IntelligenceProviderClaudeCode"/>,
    /// <see cref="IntelligenceProviderCopilot"/>, <see cref="IntelligenceProviderGemini"/>
    /// or <see cref="IntelligenceProviderLocal"/>
    /// (#97). Each saved chat keeps its own, so changing this never moves an existing conversation.
    /// </summary>
    public string IntelligenceProvider { get; set; } = string.Empty;

    public const string IntelligenceProviderChatGpt = "chatgpt";
    public const string IntelligenceProviderCodex = "codex";
    public const string IntelligenceProviderClaudeCode = "claude-code";
    public const string IntelligenceProviderCopilot = "copilot";
    public const string IntelligenceProviderGemini = "gemini";

    /// <summary>A model on a server the user runs or chose, reached at <see cref="IntelligenceProviderSettings.Endpoint"/>.</summary>
    public const string IntelligenceProviderLocal = "local";

    /// <summary>ChatGPT answers through DashyNMS's own sign-in - see <see cref="IntelligenceProviderSettings.Connection"/>.</summary>
    public const string IntelligenceConnectionSignIn = "signin";

    /// <summary>ChatGPT answers through Codex on this computer, with Codex's own sign-in.</summary>
    public const string IntelligenceConnectionCodex = "codex";

    /// <summary>
    /// Each agent provider's own choices, keyed by its id. ChatGPT keeps
    /// <see cref="IntelligenceModel"/>, so settings saved before providers existed carry on unchanged.
    /// </summary>
    public Dictionary<string, IntelligenceProviderSettings> IntelligenceProviders { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// How much config text the network tools return - the MCP server's
    /// MCP_CONFIG_TEXT: "full" (redacted text), "summary" (when it changed and
    /// by how much) or "off". Summary by default: even redacted, a config is
    /// the network's own detail leaving for the agent's provider.
    /// </summary>
    public string IntelligenceConfigText { get; set; } = IntelligenceConfigTextSummary;

    public const string IntelligenceConfigTextFull = "full";
    public const string IntelligenceConfigTextSummary = "summary";
    public const string IntelligenceConfigTextOff = "off";

    /// <summary>How many devices <see cref="RecentlyViewedDevices"/> remembers - the same number is shown everywhere it appears.</summary>
    public int RecentlyViewedDeviceCount { get; set; } = 5;

    /// <summary>
    /// Devices pinned to the top of the Devices tab's grid (see
    /// DeviceItemViewModel.IsPinned) and available as their own Dashboard
    /// widget. Pinning only changes sort order - a pinned device still
    /// disappears under the Devices tab's own filters like any other row.
    /// </summary>
    public List<PinnedDevice> PinnedDevices { get; set; } = new();

    /// <summary>Device Details sidebar groups the user has folded away ("health", "hardware", "network", "logs", "integrations") - the same for every device window.</summary>
    public List<string> CollapsedDeviceNavGroups { get; set; } = new();

    /// <summary>The Neighbours tab's views, in the order the user made them - see <see cref="NeighbourViewDefinition"/>.</summary>
    public List<NeighbourViewDefinition> NeighbourViews { get; set; } = new();

    /// <summary>The port graphs panel (Device Details' Ports, the Neighbours tab) is folded down, leaving the table the full height.</summary>
    public bool PortGraphsCollapsed { get; set; }

    /// <summary>Device Details' Ports table groups by this (#272): None, Status, Vlan, Type or Speed - text, so an unknown value reads as None. The same for every device.</summary>
    public string PortGroupBy { get; set; } = "None";

    /// <summary>Device Details' Sensors table groups by this (DashyNMS/desktop#688): None, Measurement or Component - text, so an unknown value reads as None. The same for every device.</summary>
    public string SensorGroupBy { get; set; } = "None";

    /// <summary>
    /// Device Details' Ports tab shows its ports as a table or as cards (#82):
    /// <see cref="PortsLayoutTable"/> or <see cref="PortsLayoutCards"/>. The table
    /// by default, so settings saved before the choice existed keep today's view;
    /// text rather than an enum so an unknown value from a newer or hand-edited
    /// file reads as the table (<see cref="Normalise"/>) instead of failing the load.
    /// The same for every device.
    /// </summary>
    public string PortsLayout { get; set; } = PortsLayoutTable;

    public const string PortsLayoutTable = "Table";

    public const string PortsLayoutCards = "Cards";

    /// <summary>
    /// How Network Search writes MAC addresses (#91): a <see cref="Search.MacAddressFormat"/>
    /// name - Colon (LibreNMS's own), Hyphen, Dotted or Bare. Text rather than the
    /// enum so an unknown value from a newer or hand-edited file reads as Colon
    /// (<see cref="Normalise"/>) instead of failing the load.
    /// </summary>
    public string NetworkSearchMacFormat { get; set; } = nameof(Search.MacAddressFormat.Colon);

    /// <summary>
    /// Network Search's recent queries, newest first, at most
    /// <see cref="MaxNetworkSearchRecent"/>, so the user can switch between them.
    /// They name addresses on the user's network, so they stay on this device
    /// and go with the settings file when signing out (<see cref="LocalDataReset"/>).
    /// </summary>
    public List<string> NetworkSearchRecent { get; set; } = new();

    public const int MaxNetworkSearchRecent = 10;

    /// <summary><see cref="NetworkSearchMacFormat"/> as the enum, Colon for anything unknown.</summary>
    public Search.MacAddressFormat NetworkSearchMacFormatValue =>
        Enum.TryParse<Search.MacAddressFormat>(NetworkSearchMacFormat, ignoreCase: false, out var format) && Enum.IsDefined(format)
            ? format
            : Search.MacAddressFormat.Colon;

    /// <summary>Puts <paramref name="query"/> first in <see cref="NetworkSearchRecent"/>, without repeats, trimmed to the limit. Blank queries aren't kept.</summary>
    public void RememberNetworkSearch(string? query)
    {
        var text = query?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        NetworkSearchRecent.RemoveAll(q => string.Equals(q, text, StringComparison.OrdinalIgnoreCase));
        NetworkSearchRecent.Insert(0, text);
        if (NetworkSearchRecent.Count > MaxNetworkSearchRecent)
        {
            NetworkSearchRecent.RemoveRange(MaxNetworkSearchRecent, NetworkSearchRecent.Count - MaxNetworkSearchRecent);
        }
    }

    /// <summary>Map nodes wobble like jelly when dragged, and their links bow and settle (#207). Purely visual - the saved layout is always where a node is dropped. On by default (#222), and does nothing while Windows animations are off.</summary>
    public bool JigglePhysicsOnMaps { get; set; } = true;

    /// <summary>
    /// The accent colour used for buttons, selection highlights and links
    /// throughout the app, as "#RRGGBB". Deliberately separate from the fixed
    /// Critical/Warning/Ok severity colours, which never change.
    /// </summary>
    public string AccentColor { get; set; } = "#3B82F6";

    /// <summary>The base colour palette - see <see cref="AppTheme"/>.</summary>
    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>
    /// The interface language as a BCP 47 tag from
    /// <see cref="Localisation.InterfaceLanguages.Supported"/>, or null to
    /// follow the system (#168). Read it through
    /// <see cref="Localisation.InterfaceLanguages.Resolve"/>, which treats a tag
    /// this version doesn't support as System default. Such a tag is kept as
    /// saved, so a newer app that does support it still finds it. A change
    /// applies after a restart.
    /// </summary>
    public string? Language { get; set; }

    /// <summary>
    /// Which map the Maps tab opens on: "Network", "Geographical",
    /// "Dependencies", or (once custom maps exist) "custom:{id}". A string rather than an enum so a
    /// specific custom map can be named - see <see cref="DefaultMapNetwork"/>.
    /// </summary>
    public string DefaultMap { get; set; } = DefaultMapNetwork;

    /// <summary>Which log the Logs tab opens on (#287): "EventLog", "AlertLog" or "Graylog" - Graylog falls back to the event log while it isn't set up.</summary>
    public string DefaultLog { get; set; } = DefaultLogEvents;

    public const string DefaultLogEvents = "EventLog";

    public const string DefaultLogAlerts = "AlertLog";

    public const string DefaultLogGraylog = "Graylog";

    public const string DefaultMapNetwork = "Network";

    public const string DefaultMapGeographical = "Geographical";

    public const string DefaultMapDependencies = "Dependencies";

    /// <summary>Followed by a custom map's id - see Core.CustomMaps.</summary>
    public const string DefaultMapCustomPrefix = "custom:";

    /// <summary>Draw the Dependencies map's devices as cards rather than dots: the last one picked on the map itself (desktop#308).</summary>
    public bool DependencyMapCards { get; set; }

    /// <summary>
    /// The Geographical map's tile server - null for OpenStreetMap's standard
    /// tiles (LibreNMS's own default). Takes a full {z}/{x}/{y} template or
    /// LibreNMS's host-only leaflet.tile_url form - see Topology.TileUrlTemplate.
    /// </summary>
    public string? MapTileUrl { get; set; }

    public WindowPlacement? Window { get; set; }

    /// <summary>Other resizable windows' size, position and state, by window type (#59) - Device Details, Settings, the editors.</summary>
    public Dictionary<string, WindowPlacement> WindowPlacements { get; set; } = new();

    /// <summary>Remembered column widths/order and sort per DataGrid, keyed by a stable per-grid name (e.g. "Devices", "DeviceDetail.Ports") - see DataGridLayoutHelper.</summary>
    public Dictionary<string, GridLayout> GridLayouts { get; set; } = new();

    /// <summary>
    /// Series turned off in a device's graphs, by name - keyed "{deviceId}:{graph}",
    /// e.g. "12:device_temperature" → ["PSU 1", "PSU 2"]. See GraphLegend.
    /// </summary>
    public Dictionary<string, List<string>> GraphHiddenSeries { get; set; } = new();

    public AppSettings Clone() => new()
    {
        ServerUrl = ServerUrl,
        BackupServerAddress = BackupServerAddress,
        AllowUntrustedCertificate = AllowUntrustedCertificate,
        TrustedCertificates = TrustedCertificates.ToList(),
        TimeoutSeconds = TimeoutSeconds,
        PollIntervalSeconds = PollIntervalSeconds,
        RememberToken = RememberToken,
        ServerTimestampsAreUtc = ServerTimestampsAreUtc,
        IncludeRecoveredAlerts = IncludeRecoveredAlerts,
        DeviceNameStyle = DeviceNameStyle,
        LoadAlertFaults = LoadAlertFaults,
        MinimiseToTrayOnClose = MinimiseToTrayOnClose,
        StartMinimised = StartMinimised,
        StartWithWindows = StartWithWindows,
        StartupTab = StartupTab,
        DownloadUpdatesAutomatically = DownloadUpdatesAutomatically,
        LastNotifiedUpdateVersion = LastNotifiedUpdateVersion,
        LastRunVersion = LastRunVersion,
        WhatsNewShownVersion = WhatsNewShownVersion,
        NavExpanded = NavExpanded,
        DeviceNavExpanded = DeviceNavExpanded,
        IncludePreviewBuilds = IncludePreviewBuilds,
        _updateChannel = _updateChannel,
        DiagnosticsSharing = DiagnosticsSharing,
        DiagnosticsConsentVersion = DiagnosticsConsentVersion,
        SuppressBulkAlertActionConfirmation = SuppressBulkAlertActionConfirmation,
        ShowAlertTabBadge = ShowAlertTabBadge,
        AlertTabBadgeIncludesAcknowledged = AlertTabBadgeIncludesAcknowledged,
        Notifications = Notifications.Clone(),
        Filter = Filter.Clone(),
        Unimus = Unimus.Clone(),
        BackupOverdueDays = BackupOverdueDays,
        Graylog = Graylog.Clone(),
        DbmThresholds = DbmThresholds.Clone(),
        SignalThresholds = SignalThresholds.Clone(),
        TemperatureThresholds = TemperatureThresholds.Clone(),
        FanSpeedThresholds = FanSpeedThresholds.Clone(),
        OverrideSensorLimitsWithAppThresholds = OverrideSensorLimitsWithAppThresholds,
        // Before Dashboards, so a not-yet-normalised layout lands in the
        // legacy list and a normalised one is replaced by the cloned default.
        DashboardWidgets = DashboardWidgets.Select(w => w.Clone()).ToList(),
        Dashboards = Dashboards.Select(d => d.Clone()).ToList(),
        DefaultDashboardId = DefaultDashboardId,
        WelcomeDismissed = WelcomeDismissed,
        RecentlyViewedDevices = RecentlyViewedDevices.Select(d => d.Clone()).ToList(),
        ShowRecentlyViewedDevices = ShowRecentlyViewedDevices,
        ShowDeviceLogos = ShowDeviceLogos,
        EnablePinnedDevices = EnablePinnedDevices,
        IntelligenceEnabled = IntelligenceEnabled,
        IntelligenceMascotEnabled = IntelligenceMascotEnabled,
        IntelligenceSingleChatMode = IntelligenceSingleChatMode,
        IntelligenceWebSearchEnabled = IntelligenceWebSearchEnabled,
        IntelligenceReplyStyle = IntelligenceReplyStyle,
        IntelligenceColourStatusIndicators = IntelligenceColourStatusIndicators,
        IntelligencePersonalityEnabled = IntelligencePersonalityEnabled,
        IntelligencePersonality = IntelligencePersonality,
        IntelligenceConsentGiven = IntelligenceConsentGiven,
        IntelligenceConsentVersion = IntelligenceConsentVersion,
        IntelligenceModel = IntelligenceModel,
        IntelligenceProvider = IntelligenceProvider,
        IntelligenceProviders = IntelligenceProviders.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.Ordinal),
        IntelligenceConfigText = IntelligenceConfigText,
        RecentlyViewedDeviceCount = RecentlyViewedDeviceCount,
        PinnedDevices = PinnedDevices.Select(d => d.Clone()).ToList(),
        CollapsedDeviceNavGroups = CollapsedDeviceNavGroups.ToList(),
        NeighbourViews = NeighbourViews.Select(v => v.Clone()).ToList(),
        PortGraphsCollapsed = PortGraphsCollapsed,
        PortGroupBy = PortGroupBy,
        SensorGroupBy = SensorGroupBy,
        PortsLayout = PortsLayout,
        NetworkSearchMacFormat = NetworkSearchMacFormat,
        NetworkSearchRecent = NetworkSearchRecent.ToList(),
        JigglePhysicsOnMaps = JigglePhysicsOnMaps,
        AccentColor = AccentColor,
        Theme = Theme,
        Language = Language,
        DefaultMap = DefaultMap,
        DefaultLog = DefaultLog,
        DependencyMapCards = DependencyMapCards,
        MapTileUrl = MapTileUrl,
        Window = Window?.Clone(),
        WindowPlacements = WindowPlacements.ToDictionary(kv => kv.Key, kv => kv.Value.Clone()),
        GridLayouts = GridLayouts.ToDictionary(kv => kv.Key, kv => kv.Value.Clone()),
        GraphHiddenSeries = GraphHiddenSeries.ToDictionary(kv => kv.Key, kv => kv.Value.ToList()),
    };

    /// <summary>Clamps anything a hand-edited settings file could have made nonsensical.</summary>
    public void Normalise()
    {
        if (TimeoutSeconds < 5) TimeoutSeconds = 5;
        TrustedCertificates ??= new List<string>();
        if (TimeoutSeconds > 300) TimeoutSeconds = 300;
        if (PollIntervalSeconds < 15) PollIntervalSeconds = 15;
        if (PollIntervalSeconds > 3600) PollIntervalSeconds = 3600;

        // A hand-edited or damaged file can hold nulls here; Clone and the providers page assume none.
        if (string.IsNullOrWhiteSpace(IntelligenceProvider)) IntelligenceProvider = string.Empty;
        IntelligencePersonality ??= string.Empty;
        IntelligenceProviders = (IntelligenceProviders ?? new())
            .Where(kv => kv.Value is not null)
            .ToDictionary(kv => kv.Key, kv => { kv.Value.HiddenModels ??= new(); return kv.Value; }, StringComparer.Ordinal);

        Notifications ??= new NotificationSettings();
        Filter ??= new AlertFilterSettings();
        Unimus ??= new UnimusSettings();
        BackupOverdueDays = Math.Clamp(BackupOverdueDays, 1, MaxBackupOverdueDays);
        Unimus.TrustedCertificates ??= new List<string>();
        Graylog ??= new GraylogSettings();
        Graylog.TrustedCertificates ??= new List<string>();

        if (string.IsNullOrWhiteSpace(DefaultMap))
        {
            DefaultMap = DefaultMapNetwork;
        }

        if (DefaultLog is not (DefaultLogEvents or DefaultLogAlerts or DefaultLogGraylog))
        {
            DefaultLog = DefaultLogEvents;
        }

        if (PortsLayout is not (PortsLayoutTable or PortsLayoutCards))
        {
            PortsLayout = PortsLayoutTable;
        }

        NetworkSearchMacFormat = NetworkSearchMacFormatValue.ToString();
        NetworkSearchRecent = (NetworkSearchRecent ?? new List<string>())
            .Where(q => !string.IsNullOrWhiteSpace(q))
            .Select(q => q.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxNetworkSearchRecent)
            .ToList();

        if (string.IsNullOrWhiteSpace(MapTileUrl))
        {
            MapTileUrl = null;
        }
        NormaliseDashboards();

        if (RecentlyViewedDeviceCount < 1) RecentlyViewedDeviceCount = 1;
        if (RecentlyViewedDeviceCount > MaxRecentlyViewedDeviceCount) RecentlyViewedDeviceCount = MaxRecentlyViewedDeviceCount;

        RecentlyViewedDevices ??= new List<RecentlyViewedDevice>();
        if (RecentlyViewedDevices.Count > RecentlyViewedDeviceCount)
        {
            RecentlyViewedDevices = RecentlyViewedDevices.Take(RecentlyViewedDeviceCount).ToList();
        }
        PinnedDevices ??= new List<PinnedDevice>();
        CollapsedDeviceNavGroups ??= new List<string>();
        NeighbourViews ??= new List<NeighbourViewDefinition>();
        NeighbourViews.RemoveAll(v => v is null);
        foreach (var view in NeighbourViews)
        {
            view.Normalise();
        }

        GridLayouts ??= new Dictionary<string, GridLayout>();
        GraphHiddenSeries ??= new Dictionary<string, List<string>>();
        DbmThresholds ??= new DbmThresholdSettings();
        SignalThresholds ??= new SignalThresholdSettings();
        TemperatureThresholds ??= BandThresholdSettings.TemperatureDefaults();
        FanSpeedThresholds ??= BandThresholdSettings.FanSpeedDefaults();
        Notifications.Normalise();
        DbmThresholds.Normalise();
        SignalThresholds.Normalise();
        TemperatureThresholds.Normalise(BandThresholdSettings.TemperatureDefaults());
        FanSpeedThresholds.Normalise(BandThresholdSettings.FanSpeedDefaults());

    }

    /// <summary>
    /// Turns a pre-#93 file's single layout into the first dashboard, drops
    /// duplicate ids a hand edit could leave, and points the default at a
    /// dashboard that exists.
    /// </summary>
    private void NormaliseDashboards()
    {
        Dashboards ??= new List<DashboardDefinition>();
        Dashboards.RemoveAll(d => d is null);
        // A file from before several dashboards brings its one layout; a newer
        // file's dashboardWidgets is only a copy of its default, so the
        // dashboards win.
        if (Dashboards.Count == 0)
        {
            Dashboards.Add(new DashboardDefinition { Widgets = _legacyDashboardWidgets ?? new List<DashboardWidget>() });
        }

        _legacyDashboardWidgets = new List<DashboardWidget>();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dashboard in Dashboards)
        {
            dashboard.Normalise();
            if (!seen.Add(dashboard.Id))
            {
                dashboard.Id = Guid.NewGuid().ToString("N");
                seen.Add(dashboard.Id);
            }
        }

        DefaultDashboardId = DefaultDashboard!.Id;
    }
}

/// <summary>
/// Classifies a sensor reading into a severity. Implemented by each Health
/// tab category's threshold settings, so the sensor list can evaluate a row
/// without knowing which shape of thresholds it is governed by.
/// </summary>
public interface IThresholdEvaluator
{
    AlertSeverity Evaluate(double value);

    /// <summary>Absent readings have no severity; they are never compared with limits.</summary>
    AlertSeverity Evaluate(double? value) => value is { } reading && double.IsFinite(reading) ? Evaluate(reading) : AlertSeverity.Unknown;
}

/// <summary>
/// The dBm bands used to colour sensors on the Health tab. Optical power
/// readings run negative, so weaker signal means more negative: warning and
/// critical sit below the healthy range, not above it.
/// </summary>
public sealed class DbmThresholdSettings : IThresholdEvaluator
{
    /// <summary>At or below this (and above <see cref="CriticalThreshold"/>) is a warning.</summary>
    public double WarningThreshold { get; set; } = -12.5;

    /// <summary>At or below this is critical (signal too weak).</summary>
    public double CriticalThreshold { get; set; } = -14;

    /// <summary>
    /// At or above this, the reading is treated as "no data" (an unplugged
    /// port reporting a nonsensical high value) and is not flagged at all.
    /// </summary>
    public double IgnoreAtOrAbove { get; set; } = 39;

    /// <summary>
    /// At or below this, the reading is also treated as "no data": some
    /// hardware reports a fixed low sentinel (e.g. -39 dBm) for an unplugged
    /// or down port instead of a genuinely weak signal.
    /// </summary>
    public double IgnoreAtOrBelow { get; set; } = -39;

    public DbmThresholdSettings Clone() => new()
    {
        WarningThreshold = WarningThreshold,
        CriticalThreshold = CriticalThreshold,
        IgnoreAtOrAbove = IgnoreAtOrAbove,
        IgnoreAtOrBelow = IgnoreAtOrBelow,
    };

    /// <summary>Recovers a sane ordering if a hand-edited settings file breaks it.</summary>
    public void Normalise()
    {
        if (CriticalThreshold > WarningThreshold || WarningThreshold >= IgnoreAtOrAbove || IgnoreAtOrBelow >= CriticalThreshold)
        {
            WarningThreshold = -12.5;
            CriticalThreshold = -14;
            IgnoreAtOrAbove = 39;
            IgnoreAtOrBelow = -39;
        }
    }

    /// <summary>Classifies a dBm reading using these bands.</summary>
    public AlertSeverity Evaluate(double value)
    {
        if (!double.IsFinite(value)) return AlertSeverity.Unknown;
        if (value >= IgnoreAtOrAbove || value <= IgnoreAtOrBelow)
        {
            return AlertSeverity.Unknown;
        }

        if (value <= CriticalThreshold)
        {
            return AlertSeverity.Critical;
        }

        if (value <= WarningThreshold)
        {
            return AlertSeverity.Warning;
        }

        return AlertSeverity.Ok;
    }

    /// <summary>This category's low-side bounds, in the common shape <see cref="HybridThresholdEvaluator"/> merges against a sensor's own limits. There is no high side here - see the class remarks.</summary>
    public ThresholdBounds ToBounds() => new(LowCritical: CriticalThreshold, LowWarning: WarningThreshold, HighWarning: null, HighCritical: null);
}

/// <summary>
/// The bands used to colour LibreNMS's generic "signal" class sensors on the
/// Health tab. Same shape as <see cref="DbmThresholdSettings"/> (a weak
/// signal is bad, and hardware can report a sentinel value at either extreme
/// for "no signal"), kept as its own settings type since the two are
/// configured, displayed and persisted independently.
/// </summary>
public sealed class SignalThresholdSettings : IThresholdEvaluator
{
    /// <summary>At or below this (and above <see cref="CriticalThreshold"/>) is a warning.</summary>
    public double WarningThreshold { get; set; } = -70;

    /// <summary>At or below this is critical (signal too weak).</summary>
    public double CriticalThreshold { get; set; } = -80;

    /// <summary>At or above this, the reading is treated as "no data" rather than flagged.</summary>
    public double IgnoreAtOrAbove { get; set; } = 0;

    /// <summary>At or below this, the reading is also treated as "no data".</summary>
    public double IgnoreAtOrBelow { get; set; } = -100;

    public SignalThresholdSettings Clone() => new()
    {
        WarningThreshold = WarningThreshold,
        CriticalThreshold = CriticalThreshold,
        IgnoreAtOrAbove = IgnoreAtOrAbove,
        IgnoreAtOrBelow = IgnoreAtOrBelow,
    };

    /// <summary>Recovers a sane ordering if a hand-edited settings file breaks it.</summary>
    public void Normalise()
    {
        if (CriticalThreshold > WarningThreshold || WarningThreshold >= IgnoreAtOrAbove || IgnoreAtOrBelow >= CriticalThreshold)
        {
            WarningThreshold = -70;
            CriticalThreshold = -80;
            IgnoreAtOrAbove = 0;
            IgnoreAtOrBelow = -100;
        }
    }

    public AlertSeverity Evaluate(double value)
    {
        if (!double.IsFinite(value)) return AlertSeverity.Unknown;
        if (value >= IgnoreAtOrAbove || value <= IgnoreAtOrBelow)
        {
            return AlertSeverity.Unknown;
        }

        if (value <= CriticalThreshold)
        {
            return AlertSeverity.Critical;
        }

        if (value <= WarningThreshold)
        {
            return AlertSeverity.Warning;
        }

        return AlertSeverity.Ok;
    }

    /// <summary>This category's low-side bounds - see <see cref="DbmThresholdSettings.ToBounds"/>.</summary>
    public ThresholdBounds ToBounds() => new(LowCritical: CriticalThreshold, LowWarning: WarningThreshold, HighWarning: null, HighCritical: null);
}

/// <summary>
/// A symmetric band used where both a low and a high extreme are a fault -
/// temperature and fan speed on the Health tab. Unlike
/// <see cref="DbmThresholdSettings"/>, there is no "no data" sentinel: the
/// healthy range simply sits between the two warning thresholds.
/// </summary>
public sealed class BandThresholdSettings : IThresholdEvaluator
{
    /// <summary>At or below this is critical (too low).</summary>
    public double LowCritical { get; set; }

    /// <summary>At or below this (and above <see cref="LowCritical"/>) is a warning.</summary>
    public double LowWarning { get; set; }

    /// <summary>At or above this (and below <see cref="HighCritical"/>) is a warning.</summary>
    public double HighWarning { get; set; }

    /// <summary>At or above this is critical (too high).</summary>
    public double HighCritical { get; set; }

    /// <summary>
    /// Starting-point thresholds for temperature (degrees Celsius). Network
    /// hardware varies a lot in what counts as hot, so these are a generic
    /// guideline meant to be tuned in Settings, not a precise default.
    /// </summary>
    public static BandThresholdSettings TemperatureDefaults() => new()
    {
        LowCritical = -10,
        LowWarning = 0,
        HighWarning = 60,
        HighCritical = 75,
    };

    /// <summary>
    /// Starting-point thresholds for fan speed (RPM). Absolute RPM varies far
    /// more by fan size than temperature does by device, so these defaults
    /// are even more of a placeholder - tune them per fleet in Settings.
    /// </summary>
    public static BandThresholdSettings FanSpeedDefaults() => new()
    {
        LowCritical = 500,
        LowWarning = 1000,
        HighWarning = 20000,
        HighCritical = 25000,
    };

    public BandThresholdSettings Clone() => new()
    {
        LowCritical = LowCritical,
        LowWarning = LowWarning,
        HighWarning = HighWarning,
        HighCritical = HighCritical,
    };

    /// <summary>Recovers a sane ordering if a hand-edited settings file breaks it.</summary>
    public void Normalise(BandThresholdSettings defaults)
    {
        if (!(LowCritical <= LowWarning && LowWarning <= HighWarning && HighWarning <= HighCritical))
        {
            LowCritical = defaults.LowCritical;
            LowWarning = defaults.LowWarning;
            HighWarning = defaults.HighWarning;
            HighCritical = defaults.HighCritical;
        }
    }

    public AlertSeverity Evaluate(double value)
    {
        if (!double.IsFinite(value)) return AlertSeverity.Unknown;
        if (value <= LowCritical || value >= HighCritical)
        {
            return AlertSeverity.Critical;
        }

        if (value <= LowWarning || value >= HighWarning)
        {
            return AlertSeverity.Warning;
        }

        return AlertSeverity.Ok;
    }

    /// <summary>This category's bounds - see <see cref="DbmThresholdSettings.ToBounds"/>. Unlike dBm/signal, both sides are real bounds here, not just a low side.</summary>
    public ThresholdBounds ToBounds() => new(LowCritical, LowWarning, HighWarning, HighCritical);
}

/// <summary>
/// Four optional boundaries - at-or-below/at-or-above is a fault - shared by
/// every Health tab category's settings (see each type's <c>ToBounds()</c>)
/// and by a sensor's own LibreNMS-configured limits, so
/// <see cref="HybridThresholdEvaluator"/> can merge the two without caring
/// which shape of settings produced either side.
/// </summary>
public readonly record struct ThresholdBounds(double? LowCritical, double? LowWarning, double? HighWarning, double? HighCritical);

/// <summary>
/// Classifies a reading against whichever of a sensor's own LibreNMS-configured
/// limits (sensor_limit/_warn/_low/_low_warn) are actually set, falling back to
/// the app's own configured threshold for any bound the sensor leaves
/// unconfigured - or, if <see cref="AppSettings.OverrideSensorLimitsWithAppThresholds"/>
/// is on, always uses the app's bound regardless of what the sensor specifies.
/// A device-specific limit is normally the more accurate one: LibreNMS's app
/// threshold is one fleet-wide guess, while a sensor's own limit (when the
/// device or its discovery module set one) reflects that specific hardware.
/// </summary>
public sealed class HybridThresholdEvaluator : IThresholdEvaluator
{
    private readonly double? _lowCritical;
    private readonly double? _lowWarning;
    private readonly double? _highWarning;
    private readonly double? _highCritical;
    private readonly double? _ignoreAtOrAbove;
    private readonly double? _ignoreAtOrBelow;

    public HybridThresholdEvaluator(
        ThresholdBounds appBounds,
        ThresholdBounds sensorBounds,
        bool overrideSensorLimitsWithAppThresholds,
        double? ignoreAtOrAbove = null,
        double? ignoreAtOrBelow = null)
    {
        double? Merge(double? sensorValue, double? appValue) =>
            !overrideSensorLimitsWithAppThresholds && sensorValue.HasValue ? sensorValue : appValue;

        _lowCritical = Merge(sensorBounds.LowCritical, appBounds.LowCritical);
        _lowWarning = Merge(sensorBounds.LowWarning, appBounds.LowWarning);
        _highWarning = Merge(sensorBounds.HighWarning, appBounds.HighWarning);
        _highCritical = Merge(sensorBounds.HighCritical, appBounds.HighCritical);

        // The "this reading means the port is unplugged/down" sentinel bands
        // (dBm/signal only) are a DashyNMS concept with no equivalent on the
        // sensor itself, so these always come from the app's own settings.
        _ignoreAtOrAbove = ignoreAtOrAbove;
        _ignoreAtOrBelow = ignoreAtOrBelow;
    }

    /// <summary>The bounds <see cref="Evaluate(double)"/> applies after merging, so a caller can say how close a reading is to one (#158).</summary>
    public ThresholdBounds Bounds => new(_lowCritical, _lowWarning, _highWarning, _highCritical);

    public AlertSeverity Evaluate(double value)
    {
        if (!double.IsFinite(value)) return AlertSeverity.Unknown;
        if (_ignoreAtOrAbove is { } above && value >= above)
        {
            return AlertSeverity.Unknown;
        }

        if (_ignoreAtOrBelow is { } below && value <= below)
        {
            return AlertSeverity.Unknown;
        }

        if (_lowCritical is { } lowCritical && value <= lowCritical)
        {
            return AlertSeverity.Critical;
        }

        if (_highCritical is { } highCritical && value >= highCritical)
        {
            return AlertSeverity.Critical;
        }

        if (_lowWarning is { } lowWarning && value <= lowWarning)
        {
            return AlertSeverity.Warning;
        }

        if (_highWarning is { } highWarning && value >= highWarning)
        {
            return AlertSeverity.Warning;
        }

        return AlertSeverity.Ok;
    }
}

/// <summary>
/// One entry in the Devices tab's "recently viewed" strip. DisplayName is a
/// snapshot taken at the moment the device was opened - like
/// <see cref="PinnedSensor"/>, a cached label so the strip has something to
/// show even before the device list itself has loaded this session, not a
/// live-updating name.
/// </summary>
public sealed class RecentlyViewedDevice
{
    public int DeviceId { get; set; }

    public string? DisplayName { get; set; }

    public DateTimeOffset ViewedAt { get; set; }

    public RecentlyViewedDevice Clone() => new()
    {
        DeviceId = DeviceId,
        DisplayName = DisplayName,
        ViewedAt = ViewedAt,
    };
}

/// <summary>
/// A device pinned to the top of the Devices tab (see <see cref="AppSettings.PinnedDevices"/>).
/// DisplayName is a snapshot taken at the moment it was pinned - same
/// reasoning as <see cref="RecentlyViewedDevice"/> and <see cref="PinnedSensor"/>.
/// </summary>
public sealed class PinnedDevice
{
    public int DeviceId { get; set; }

    public string? DisplayName { get; set; }

    public DateTimeOffset PinnedAt { get; set; }

    public PinnedDevice Clone() => new()
    {
        DeviceId = DeviceId,
        DisplayName = DisplayName,
        PinnedAt = PinnedAt,
    };
}

/// <summary>
/// A sensor added to a Sensors dashboard widget. Identified by <see cref="SensorId"/>
/// (stable and unique across the whole LibreNMS instance); the rest is a
/// cached label so the widget has something to show even before the next
/// live fetch confirms the sensor still exists.
/// </summary>
public sealed class PinnedSensor
{
    public int SensorId { get; set; }

    public int DeviceId { get; set; }

    /// <summary>e.g. "dbm", "signal", "temperature", "fanspeed" - decides which thresholds apply.</summary>
    public string SensorClass { get; set; } = string.Empty;

    public string? DeviceName { get; set; }

    public string? Description { get; set; }

    public PinnedSensor Clone() => new()
    {
        SensorId = SensorId,
        DeviceId = DeviceId,
        SensorClass = SensorClass,
        DeviceName = DeviceName,
        Description = Description,
    };
}

/// <summary>
/// A widget placed on the Dashboard tab's free-form canvas: its type, title,
/// and where the user dragged/resized it to. Identified by <see cref="Id"/>
/// so it survives being moved or renamed.
/// </summary>
public sealed class DashboardWidget
{
    /// <summary>
    /// Pixels per grid cell (both axes - cells are square). Fixed rather than
    /// computed from the viewport, so a widget's Column/Row/span are already
    /// resolution-independent: the same layout just reveals more or fewer
    /// cells on a bigger or smaller display, with no rescaling needed.
    /// </summary>
    public const double CellSize = 40;

    public const int DefaultColumnSpan = 10;
    public const int DefaultRowSpan = 7;
    public const int MinColumnSpan = 6;
    public const int MinRowSpan = 4;

    /// <summary>
    /// Bounds well past any real screen, so a hand-edited or imported layout
    /// can't make a widget's far edge overflow an int in
    /// <see cref="DashboardGrid.Overlaps"/> and be placed on top of another.
    /// </summary>
    public const int MaxPosition = 10_000;

    public const int MaxSpan = 1_000;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>e.g. "Sensors" - which kind of widget content to render.</summary>
    public string WidgetType { get; set; } = "Sensors";

    public string Title { get; set; } = "Widget";

    /// <summary>0-based grid column the widget's left edge sits at.</summary>
    public int Column { get; set; }

    /// <summary>0-based grid row the widget's top edge sits at.</summary>
    public int Row { get; set; }

    public int ColumnSpan { get; set; } = DefaultColumnSpan;

    public int RowSpan { get; set; } = DefaultRowSpan;

    /// <summary>For a "Sensors" widget: which sensors it shows. Unused by other widget types.</summary>
    public List<PinnedSensor> Sensors { get; set; } = new();

    /// <summary>For an "Alerts" widget: which severities to show. Unused by other widget types.</summary>
    public bool AlertsShowCritical { get; set; } = true;

    public bool AlertsShowWarning { get; set; } = true;

    /// <summary>For an "Alerts" widget: whether acknowledged alerts count towards the two severities above.</summary>
    public bool AlertsIncludeAcknowledged { get; set; }

    /// <summary>For a "Graph" widget: which device's graph it shows. Unused by other widget types.</summary>
    public int? GraphDeviceId { get; set; }

    /// <summary>For a "Graph" widget: the graph name (from that device's /graphs or /health listing), null until chosen.</summary>
    public string? GraphName { get; set; }

    /// <summary>For a "Graph" widget showing a port's graph (#285): the port's ifName, with <see cref="GraphName"/> its graph type ("port_bits" and so on). Null for one of the device's own graphs.</summary>
    public string? GraphPortIfName { get; set; }

    public GraphTimeRangePreset GraphTimeRangePreset { get; set; } = GraphTimeRangePreset.Day;

    /// <summary>For a "Graph" widget with a Custom time range.</summary>
    public DateTime? GraphCustomFrom { get; set; }

    public DateTime? GraphCustomTo { get; set; }

    /// <summary>For a Top interfaces, Top errors or Top devices widget: how many rows to show.</summary>
    public int TopCount { get; set; } = 3;

    /// <summary>For a Top widget: rank by traffic (or errors) in, out, or both together.</summary>
    [JsonIgnore]
    public Devices.RankBy TopRankBy
    {
        get => Enum.TryParse<Devices.RankBy>(TopRankByName, ignoreCase: true, out var by) && Enum.IsDefined(by) ? by : Devices.RankBy.Total;
        set => TopRankByName = value.ToString();
    }

    /// <summary>
    /// <see cref="TopRankBy"/> as stored. Text rather than the enum so a value
    /// this version doesn't know (from DashyNMS Mobile or a newer desktop) reads
    /// as Total instead of failing the whole settings file (see #197).
    /// </summary>
    [JsonPropertyName("topRankBy")]
    public string TopRankByName { get; set; } = nameof(Devices.RankBy.Total);

    /// <summary>For a Top errors widget: leave out ports with no errors, so a healthy network shows "No interface errors" rather than a list of zeros.</summary>
    public bool TopHideQuiet { get; set; } = true;

    /// <summary>For an Event log or Graylog widget (#202, #203): how many entries to show.</summary>
    public int LogCount { get; set; } = 10;

    /// <summary>For an Event log widget: only entries of this LibreNMS type ("system", "interface", …), or null for every type.</summary>
    public string? LogType { get; set; }

    /// <summary>
    /// For an Event log widget, text the entries must contain; for a Graylog
    /// widget, a search in Graylog's own syntax. Null or blank shows everything.
    /// </summary>
    public string? LogSearch { get; set; }

    /// <summary>For a Graylog widget: one stream's id, or null for every stream.</summary>
    public string? GraylogStreamId { get; set; }

    /// <summary>For a Graylog widget: how far back to search, in seconds.</summary>
    public int GraylogRangeSeconds { get; set; } = 900;

    /// <summary>
    /// For an Event log or Graylog widget (desktop#552): the devices, groups
    /// and locations it's kept to - see <see cref="Spotlights.SpotlightResolver"/>.
    /// Empty for the whole network, which is what a layout saved before this
    /// existed reads as.
    /// </summary>
    public List<Spotlights.SpotlightTarget> Spotlight { get; set; } = new();

    /// <summary>
    /// For a Custom map widget (desktop#787): the saved map it shows, null
    /// until one is picked. The map stays in the custom map store rather than
    /// being copied in, so editing it updates every widget that shows it.
    /// </summary>
    public string? CustomMapId { get; set; }

    /// <summary>For a Custom map widget: refit the whole map to the tile whenever it's resized, rather than keeping the zoom someone set.</summary>
    public bool CustomMapAutoFit { get; set; } = true;

    /// <summary>For a Custom map widget: show the link-utilisation legend. Off suits a small diagram used as a status tile.</summary>
    public bool CustomMapShowLegend { get; set; } = true;

    /// <summary>For a Custom map widget: show node and link labels. Off leaves just the coloured shapes, for a compact status tile.</summary>
    public bool CustomMapShowLabels { get; set; } = true;

    /// <summary>
    /// Anything in the stored widget this version doesn't model - another
    /// widget type's settings, written by DashyNMS Mobile or a newer desktop -
    /// kept as it was so saving here never strips it (#196).
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    public DashboardWidget Clone() => new()
    {
        Id = Id,
        WidgetType = WidgetType,
        Title = Title,
        Column = Column,
        Row = Row,
        ColumnSpan = ColumnSpan,
        RowSpan = RowSpan,
        Sensors = Sensors.Select(s => s.Clone()).ToList(),
        AlertsShowCritical = AlertsShowCritical,
        AlertsShowWarning = AlertsShowWarning,
        AlertsIncludeAcknowledged = AlertsIncludeAcknowledged,
        GraphDeviceId = GraphDeviceId,
        GraphName = GraphName,
        GraphPortIfName = GraphPortIfName,
        GraphTimeRangePreset = GraphTimeRangePreset,
        GraphCustomFrom = GraphCustomFrom,
        GraphCustomTo = GraphCustomTo,
        TopCount = TopCount,
        TopRankByName = TopRankByName,
        TopHideQuiet = TopHideQuiet,
        LogCount = LogCount,
        LogType = LogType,
        LogSearch = LogSearch,
        GraylogStreamId = GraylogStreamId,
        GraylogRangeSeconds = GraylogRangeSeconds,
        Spotlight = Spotlight.Select(t => t.Clone()).ToList(),
        CustomMapId = CustomMapId,
        CustomMapAutoFit = CustomMapAutoFit,
        CustomMapShowLegend = CustomMapShowLegend,
        CustomMapShowLabels = CustomMapShowLabels,
        Extra = Extra is null ? null : new Dictionary<string, JsonElement>(Extra),
    };

    /// <summary>Clamps anything a hand-edited settings file could have made nonsensical.</summary>
    public void Normalise()
    {
        if (string.IsNullOrWhiteSpace(Id)) Id = Guid.NewGuid().ToString("N");
        if (string.IsNullOrWhiteSpace(WidgetType)) WidgetType = DashboardWidgetTypes.Sensors;
        if (string.IsNullOrWhiteSpace(Title)) Title = "Widget";
        if (Column < 0) Column = 0;
        if (Row < 0) Row = 0;
        if (ColumnSpan < MinColumnSpan) ColumnSpan = MinColumnSpan;
        if (RowSpan < MinRowSpan) RowSpan = MinRowSpan;
        if (Column > MaxPosition) Column = MaxPosition;
        if (Row > MaxPosition) Row = MaxPosition;
        if (ColumnSpan > MaxSpan) ColumnSpan = MaxSpan;
        if (RowSpan > MaxSpan) RowSpan = MaxSpan;
        if (TopCount < 1) TopCount = 1;
        if (TopCount > 50) TopCount = 50;
        if (LogCount < 1) LogCount = 1;
        if (LogCount > 100) LogCount = 100;
        if (GraylogRangeSeconds < 60) GraylogRangeSeconds = 60;
        Sensors ??= new List<PinnedSensor>();
        Sensors.RemoveAll(s => s is null);
        Spotlight ??= new List<Spotlights.SpotlightTarget>();
        Spotlight.RemoveAll(t => t is null);
        if (string.IsNullOrWhiteSpace(CustomMapId)) CustomMapId = null;
    }
}

/// <summary>
/// Maps a sensor's LibreNMS class to the Warning/Critical thresholds and unit
/// that apply to it. The single place both the Health tab and the Dashboard's
/// pinned-sensor widget go to classify a reading, so adding a sensor class to
/// one automatically covers the other.
/// </summary>
public static class SensorCategoryRegistry
{
    /// <summary>
    /// <see cref="Thresholds"/> takes the sensor being classified, not just
    /// the app's settings: the resulting evaluator is a <see cref="HybridThresholdEvaluator"/>
    /// that prefers that sensor's own configured limit for whichever bound it
    /// specifies, over the app's fleet-wide one.
    /// </summary>
    public sealed record Entry(Func<AppSettings, Sensor, IThresholdEvaluator> Thresholds, string UnitSuffix, string DisplayName);

    private static ThresholdBounds SensorBounds(Sensor sensor) => new(sensor.LimitLow, sensor.LimitLowWarn, sensor.LimitHighWarn, sensor.LimitHigh);

    private static readonly Dictionary<string, Entry> ByClass = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dbm"] = new Entry(
            (settings, sensor) => new HybridThresholdEvaluator(
                settings.DbmThresholds.ToBounds(), SensorBounds(sensor), settings.OverrideSensorLimitsWithAppThresholds,
                settings.DbmThresholds.IgnoreAtOrAbove, settings.DbmThresholds.IgnoreAtOrBelow),
            " dBm", "dBm"),
        ["signal"] = new Entry(
            (settings, sensor) => new HybridThresholdEvaluator(
                settings.SignalThresholds.ToBounds(), SensorBounds(sensor), settings.OverrideSensorLimitsWithAppThresholds,
                settings.SignalThresholds.IgnoreAtOrAbove, settings.SignalThresholds.IgnoreAtOrBelow),
            string.Empty, "Signal"),
        ["temperature"] = new Entry(
            (settings, sensor) => new HybridThresholdEvaluator(
                settings.TemperatureThresholds.ToBounds(), SensorBounds(sensor), settings.OverrideSensorLimitsWithAppThresholds),
            " °C", "Temperature"),
        ["fanspeed"] = new Entry(
            (settings, sensor) => new HybridThresholdEvaluator(
                settings.FanSpeedThresholds.ToBounds(), SensorBounds(sensor), settings.OverrideSensorLimitsWithAppThresholds),
            " RPM", "Fan speed"),
    };

    /// <summary>All sensor classes the app understands, in display order.</summary>
    public static IReadOnlyList<string> KnownClasses { get; } = new[] { "dbm", "signal", "temperature", "fanspeed" };

    public static Entry? Resolve(string? sensorClass)
        => sensorClass is not null && ByClass.TryGetValue(sensorClass, out var entry) ? entry : null;
}

/// <summary>How long a Windows toast stays on screen.</summary>
public enum ToastPersistence
{
    /// <summary>Standard toast: shows for a few seconds, then moves to the notification centre.</summary>
    Transient = 0,

    /// <summary>Stays on screen until the user dismisses or acts on it (toast scenario "Reminder").</summary>
    UntilDismissed = 1,

    /// <summary>Stays on screen and loops an alarm sound (toast scenario "Alarm").</summary>
    UntilDismissedWithAlarm = 2,
}

/// <summary>Per-severity notification behaviour.</summary>
public sealed class SeverityNotificationSettings
{
    public bool Enabled { get; set; } = true;

    public ToastPersistence Persistence { get; set; } = ToastPersistence.Transient;

    public bool PlaySound { get; set; } = true;

    public SeverityNotificationSettings Clone() => new()
    {
        Enabled = Enabled,
        Persistence = Persistence,
        PlaySound = PlaySound,
    };
}

/// <summary>Notification settings, including the per-severity "stickiness".</summary>
public sealed class NotificationSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>Critical alerts stay on screen by default.</summary>
    public SeverityNotificationSettings Critical { get; set; } = new()
    {
        Enabled = true,
        Persistence = ToastPersistence.UntilDismissed,
        PlaySound = true,
    };

    /// <summary>Warnings are transient by default.</summary>
    public SeverityNotificationSettings Warning { get; set; } = new()
    {
        Enabled = true,
        Persistence = ToastPersistence.Transient,
        PlaySound = true,
    };

    /// <summary>Alerts from rules with severity "ok", which are rare.</summary>
    public SeverityNotificationSettings Ok { get; set; } = new()
    {
        Enabled = false,
        Persistence = ToastPersistence.Transient,
        PlaySound = false,
    };

    /// <summary>Toast when an alert clears.</summary>
    public bool NotifyOnRecovery { get; set; } = true;

    /// <summary>Toast when an alert is acknowledged (usually by someone else).</summary>
    public bool NotifyOnAcknowledge { get; set; }

    /// <summary>
    /// Do not toast for everything already outstanding when the app starts.
    /// Only alerts that appear after the first successful poll raise a toast.
    /// </summary>
    public bool SuppressOnFirstPoll { get; set; } = true;

    /// <summary>
    /// Above this many new alerts in one poll, collapse them into a single
    /// summary toast rather than flooding the notification centre.
    /// </summary>
    public int MaxToastsPerPoll { get; set; } = 5;

    /// <summary>Suppress toasts between <see cref="QuietHoursStartHour"/> and <see cref="QuietHoursEndHour"/>.</summary>
    public bool QuietHoursEnabled { get; set; }

    /// <summary>Local hour (0-23) at which quiet hours begin.</summary>
    public int QuietHoursStartHour { get; set; } = 22;

    /// <summary>Local hour (0-23) at which quiet hours end.</summary>
    public int QuietHoursEndHour { get; set; } = 7;

    /// <summary>Critical alerts still toast during quiet hours.</summary>
    public bool QuietHoursAllowCritical { get; set; } = true;

    /// <summary>Which alerts notify: every one, every one except <see cref="ExceptRules"/>, or only <see cref="OnlyRules"/> (#268). Only notifications - every alert still lists and counts.</summary>
    [JsonIgnore]
    public NotificationRuleMode RuleMode
    {
        get => Enum.TryParse<NotificationRuleMode>(RuleModeName, ignoreCase: true, out var mode) && Enum.IsDefined(mode) ? mode : NotificationRuleMode.All;
        set => RuleModeName = value.ToString();
    }

    /// <summary><see cref="RuleMode"/> as stored - text, so a value this version doesn't know reads as All rather than failing the settings file.</summary>
    [JsonPropertyName("ruleMode")]
    public string RuleModeName { get; set; } = nameof(NotificationRuleMode.All);

    /// <summary>The rules "All except…" leaves out. Kept while another mode is chosen, so switching loses nothing.</summary>
    [JsonConverter(typeof(TolerantRuleListConverter))]
    public List<NotificationRuleEntry> ExceptRules { get; set; } = new();

    /// <summary>The rules "Only…" notifies about. Kept while another mode is chosen, so switching loses nothing.</summary>
    [JsonConverter(typeof(TolerantRuleListConverter))]
    public List<NotificationRuleEntry> OnlyRules { get; set; } = new();

    /// <summary>
    /// The least serious alert the tray icon and the Alerts badge count (#269):
    /// <see cref="AlertSeverity.Ok"/> (every alert, the default and how it
    /// always worked), Warning, or Critical. See <see cref="AlertCounting"/>.
    /// </summary>
    [JsonIgnore]
    public AlertSeverity CountFrom
    {
        get => Enum.TryParse<AlertSeverity>(CountFromName, ignoreCase: true, out var value) && AlertCounting.Choices.Contains(value) ? value : AlertSeverity.Ok;
        set => CountFromName = value.ToString();
    }

    /// <summary><see cref="CountFrom"/> as stored, as text for the same reason as <see cref="RuleModeName"/>.</summary>
    [JsonPropertyName("countFrom")]
    public string CountFromName { get; set; } = nameof(AlertSeverity.Ok);

    /// <summary>The list <paramref name="mode"/> uses - empty for <see cref="NotificationRuleMode.All"/>, which has none.</summary>
    public List<NotificationRuleEntry> RulesFor(NotificationRuleMode mode) => mode switch
    {
        NotificationRuleMode.AllExcept => ExceptRules,
        NotificationRuleMode.Only => OnlyRules,
        _ => new List<NotificationRuleEntry>(),
    };

    /// <summary>Whether <paramref name="alert"/> may notify at all under <see cref="RuleMode"/> - before severity and quiet hours.</summary>
    public bool AllowsRule(Alert alert)
    {
        ArgumentNullException.ThrowIfNull(alert);
        return RuleMode switch
        {
            NotificationRuleMode.AllExcept => !ExceptRules.Any(e => e.Covers(alert)),
            NotificationRuleMode.Only => OnlyRules.Any(e => e.Covers(alert)),
            _ => true,
        };
    }

    public SeverityNotificationSettings ForSeverity(AlertSeverity severity) => severity switch
    {
        AlertSeverity.Critical => Critical,
        AlertSeverity.Warning => Warning,
        _ => Ok,
    };

    /// <summary>True if a toast should be suppressed right now because of quiet hours.</summary>
    public bool IsInQuietHours(DateTime localNow, AlertSeverity severity)
    {
        if (!QuietHoursEnabled)
        {
            return false;
        }

        if (QuietHoursAllowCritical && severity == AlertSeverity.Critical)
        {
            return false;
        }

        var hour = localNow.Hour;

        // A window that wraps past midnight, e.g. 22:00 -> 07:00.
        return QuietHoursStartHour <= QuietHoursEndHour
            ? hour >= QuietHoursStartHour && hour < QuietHoursEndHour
            : hour >= QuietHoursStartHour || hour < QuietHoursEndHour;
    }

    public void Normalise()
    {
        Critical ??= new SeverityNotificationSettings();
        Warning ??= new SeverityNotificationSettings();
        Ok ??= new SeverityNotificationSettings();

        if (MaxToastsPerPoll < 1) MaxToastsPerPoll = 1;
        if (MaxToastsPerPoll > 25) MaxToastsPerPoll = 25;
        if (QuietHoursStartHour is < 0 or > 23) QuietHoursStartHour = 22;
        if (QuietHoursEndHour is < 0 or > 23) QuietHoursEndHour = 7;

        ExceptRules ??= new List<NotificationRuleEntry>();
        OnlyRules ??= new List<NotificationRuleEntry>();
        ExceptRules.RemoveAll(e => e is null || string.IsNullOrEmpty(e.RuleName));
        OnlyRules.RemoveAll(e => e is null || string.IsNullOrEmpty(e.RuleName));
        RuleMode = RuleMode;
        CountFrom = CountFrom;
    }

    public NotificationSettings Clone() => new()
    {
        Enabled = Enabled,
        Critical = Critical.Clone(),
        Warning = Warning.Clone(),
        Ok = Ok.Clone(),
        NotifyOnRecovery = NotifyOnRecovery,
        NotifyOnAcknowledge = NotifyOnAcknowledge,
        SuppressOnFirstPoll = SuppressOnFirstPoll,
        MaxToastsPerPoll = MaxToastsPerPoll,
        QuietHoursEnabled = QuietHoursEnabled,
        QuietHoursStartHour = QuietHoursStartHour,
        QuietHoursEndHour = QuietHoursEndHour,
        QuietHoursAllowCritical = QuietHoursAllowCritical,
        RuleModeName = RuleModeName,
        ExceptRules = ExceptRules.ToList(),
        OnlyRules = OnlyRules.ToList(),
        CountFromName = CountFromName,
    };
}

/// <summary>The filter chips the user last had selected.</summary>
/// <summary>
/// One agent provider's choices in Settings › Intelligence (#97). The agent
/// keeps its own sign-in and configuration; DashyNMS stores only where to find
/// it and what a new conversation starts with.
/// </summary>
public sealed class IntelligenceProviderSettings
{
    /// <summary>The agent's executable as the user chose it, or null to look for an installed one.</summary>
    public string? ExecutablePath { get; set; }

    /// <summary>The model a new conversation starts with, or null for the agent's own default.</summary>
    public string? Model { get; set; }

    /// <summary>The reasoning level a new conversation starts with, or null for the model's default.</summary>
    public string? Effort { get; set; }

    /// <summary>
    /// Whether Settings lists the provider: true once added, false once
    /// removed - then it stays off the list even when installed - and null
    /// until either, when it's listed if it's found installed. ChatGPT is always listed.
    /// </summary>
    public bool? Added { get; set; }

    /// <summary>Models left out of the model picker, by id. New models a provider adds appear until hidden.</summary>
    public List<string> HiddenModels { get; set; } = new();

    /// <summary>
    /// How a provider with more than one route connects - for ChatGPT,
    /// <see cref="AppSettings.IntelligenceConnectionSignIn"/> or
    /// <see cref="AppSettings.IntelligenceConnectionCodex"/>. One route at a
    /// time; chats made through the other stay saved for when it's chosen again.
    /// </summary>
    public string? Connection { get; set; }

    /// <summary>
    /// The address of the server that answers for a provider reached over HTTP -
    /// <see cref="AppSettings.IntelligenceProviderLocal"/>. Never a credential:
    /// an API key belongs in the app's protected store, not in settings.
    /// </summary>
    public string? Endpoint { get; set; }

    public IntelligenceProviderSettings Clone() => new()
    {
        Endpoint = Endpoint,
        ExecutablePath = ExecutablePath,
        Model = Model,
        Effort = Effort,
        Added = Added,
        HiddenModels = HiddenModels.ToList(),
        Connection = Connection,
    };
}

/// <summary>
/// Configuration for the Unimus config-backup integration (issue #115) - a
/// second, independent API this app talks to directly (its own URL, its own
/// token, its own SSL trust setting) rather than through LibreNMS, even
/// though LibreNMS ships its own server-side Unimus client
/// (<c>app/ApiClients/Unimus.php</c>) - that integration lives entirely in
/// LibreNMS's web UI and isn't reachable via its versioned API.
/// </summary>
public sealed class UnimusSettings
{
    public bool Enabled { get; set; }

    /// <summary>Root URL of the Unimus instance, e.g. https://unimus.example.com/.</summary>
    public string? Url { get; set; }

    /// <summary>
    /// Accept self-signed or internally-issued certificates - deliberately
    /// separate from the LibreNMS connection's own
    /// <see cref="AppSettings.AllowUntrustedCertificate"/>, since Unimus is
    /// commonly run as an internal-only tool with its own, unrelated
    /// certificate trust story.
    /// </summary>
    public bool AllowUntrustedCertificate { get; set; }

    /// <summary>SHA-256 fingerprints of the Unimus certificates the user has accepted - see <see cref="Security.CertificateTrust"/>.</summary>
    public List<string> TrustedCertificates { get; set; } = new();

    /// <summary>
    /// LibreNMS's own discovery domain suffix (its <c>mydomain</c> config) -
    /// one of the candidates tried when matching a LibreNMS device to a
    /// Unimus one by hostname. Not exposed via LibreNMS's API, so this has
    /// to be entered here too if it's set on the LibreNMS side.
    /// </summary>
    public string? MyDomain { get; set; }

    public UnimusSettings Clone() => new()
    {
        Enabled = Enabled,
        Url = Url,
        AllowUntrustedCertificate = AllowUntrustedCertificate,
        TrustedCertificates = TrustedCertificates.ToList(),
        MyDomain = MyDomain,
    };
}

/// <summary>
/// Configuration for the Graylog log integration (issue #114) - mirrors
/// LibreNMS's own Graylog settings (Settings, External, Graylog; the
/// <c>graylog.*</c> keys in its <c>config_definitions.json</c>) field for
/// field, since LibreNMS's API doesn't expose its config for this app to
/// read. Like Unimus, this app talks to Graylog directly with its own
/// credentials rather than through LibreNMS, whose Graylog pages only exist
/// in its web UI.
/// </summary>
public sealed class GraylogSettings
{
    /// <summary>LibreNMS's <c>graylog.version</c> values.</summary>
    public const string Version20 = "2.0";

    public const string Version21 = "2.1";

    public const string VersionOther = "other";

    /// <summary>LibreNMS's <c>graylog.device-page.loglevel</c> default - every level.</summary>
    public const int DefaultLogLevel = 7;

    /// <summary>LibreNMS's <c>graylog.device-page.rowCount</c> default.</summary>
    public const int DefaultRowCount = 10;

    /// <summary>LibreNMS's <c>graylog.query.field</c> default.</summary>
    public const string DefaultQueryField = "source";

    /// <summary>The most messages a page can ask Graylog for - LibreNMS's own largest page size is 250; this leaves room without asking for a huge page.</summary>
    public const int MaxRowCount = 500;

    public bool Enabled { get; set; }

    /// <summary><c>graylog.server</c> - the Graylog server's address, e.g. https://graylog.example.com.</summary>
    public string? Server { get; set; }

    /// <summary><c>graylog.port</c> - optional; blank means the scheme's default (80/443).</summary>
    public int? Port { get; set; }

    /// <summary><c>graylog.version</c> - "2.1" (2.1 or newer, the API lives under /api), "2.0" (older, no /api prefix) or "other" (use <see cref="BaseUri"/>).</summary>
    public string Version { get; set; } = Version21;

    /// <summary><c>graylog.base_uri</c> - the search path to use instead of the default, only when <see cref="Version"/> is "other".</summary>
    public string? BaseUri { get; set; }

    /// <summary><c>graylog.username</c>. For a Graylog access token, this is the token and the password is the word "token".</summary>
    public string? Username { get; set; }

    /// <summary>Accept a self-signed or internally-issued certificate - not a LibreNMS setting (LibreNMS uses its own server-wide HTTP client options), but the same per-integration choice Unimus has here.</summary>
    public bool AllowUntrustedCertificate { get; set; }

    /// <summary>SHA-256 fingerprints of the Graylog certificates the user has accepted - see <see cref="Security.CertificateTrust"/>.</summary>
    public List<string> TrustedCertificates { get; set; } = new();

    /// <summary><c>graylog.timezone</c> - show message times in this zone rather than this PC's own. Takes a Windows or IANA name (e.g. "Europe/London", as LibreNMS itself would); blank means local time.</summary>
    public string? Timezone { get; set; }

    /// <summary><c>graylog.device-page.loglevel</c> - the highest syslog level (0-7) shown by default on a device's Graylog tab.</summary>
    public int DeviceLogLevel { get; set; } = DefaultLogLevel;

    /// <summary><c>graylog.device-page.rowCount</c> - how many messages a device's Graylog tab shows per page by default.</summary>
    public int DeviceRowCount { get; set; } = DefaultRowCount;

    /// <summary><c>graylog.query.field</c> - the Graylog message field matched against a device's addresses.</summary>
    public string QueryField { get; set; } = DefaultQueryField;

    /// <summary><c>graylog.match-any-address</c> - match every IP address on the device, not just its primary addresses and names.</summary>
    public bool MatchAnyAddress { get; set; }

    /// <summary>Whether the Logs tab's Graylog view re-fetches on its own - its Auto-update toggle, remembered between sessions. Not a LibreNMS setting.</summary>
    public bool LogsAutoUpdate { get; set; } = true;

    /// <summary>How often the Logs tab auto-updates, in seconds.</summary>
    public int LogsAutoUpdateSeconds { get; set; } = DefaultLogsAutoUpdateSeconds;

    public const int DefaultLogsAutoUpdateSeconds = 30;

    /// <summary>How many messages the Logs tab loads per page by default.</summary>
    public const int DefaultLogsRowCount = 50;

    public GraylogSettings Clone() => new()
    {
        Enabled = Enabled,
        Server = Server,
        Port = Port,
        Version = Version,
        BaseUri = BaseUri,
        Username = Username,
        AllowUntrustedCertificate = AllowUntrustedCertificate,
        TrustedCertificates = TrustedCertificates.ToList(),
        Timezone = Timezone,
        DeviceLogLevel = DeviceLogLevel,
        DeviceRowCount = DeviceRowCount,
        QueryField = QueryField,
        MatchAnyAddress = MatchAnyAddress,
        LogsAutoUpdate = LogsAutoUpdate,
        LogsAutoUpdateSeconds = LogsAutoUpdateSeconds,
    };
}

public sealed class AlertFilterSettings
{
    public bool ShowCritical { get; set; } = true;

    public bool ShowWarning { get; set; } = true;

    public bool ShowUnknownSeverity { get; set; } = true;

    public bool ShowAcknowledged { get; set; } = true;

    public string? SearchText { get; set; }

    public AlertFilterSettings Clone() => new()
    {
        ShowCritical = ShowCritical,
        ShowWarning = ShowWarning,
        ShowUnknownSeverity = ShowUnknownSeverity,
        ShowAcknowledged = ShowAcknowledged,
        SearchText = SearchText,
    };
}

/// <summary>Remembered size and position of the main window.</summary>
public sealed class WindowPlacement
{
    public double Left { get; set; }

    public double Top { get; set; }

    public double Width { get; set; }

    public double Height { get; set; }

    public bool Maximised { get; set; }

    public WindowPlacement Clone() => new()
    {
        Left = Left,
        Top = Top,
        Width = Width,
        Height = Height,
        Maximised = Maximised,
    };
}

/// <summary>
/// Remembered column widths, visibility, order and sort for one DataGrid -
/// see DataGridLayoutHelper. Columns are matched by position (list index =
/// the column's original XAML declaration order) rather than a separately
/// invented string id; a saved layout with a different column count than
/// the live grid (e.g. after a future column-set change) is simply
/// ignored rather than mis-applied, since this is a remembered preference,
/// not data. <see cref="ColumnOrder"/> is separate from that positional
/// list precisely because DataGridColumn.DisplayIndex cannot safely be
/// reassigned one column at a time from code in declaration order (WPF
/// validates the whole column set as a permutation at every intermediate
/// assignment, and a naive restore loop can throw
/// ArgumentOutOfRangeException by passing through an invalid in-between
/// state - confirmed against a live crash, issue #15); see
/// DataGridLayoutHelper.Apply for the ascending-target-order assignment
/// that avoids it (issue #40).
/// </summary>
public sealed class GridLayout
{
    public List<GridColumnLayout> Columns { get; set; } = new();

    /// <summary>
    /// For each visual position 0..N-1, the declaration-index (into
    /// <see cref="Columns"/>/the live grid's own Columns collection) of the
    /// column that sits there - null means "leave the live order alone",
    /// so an older saved layout with no order at all is unaffected.
    /// </summary>
    public List<int>? ColumnOrder { get; set; }

    public int? SortColumnIndex { get; set; }

    public bool SortDescending { get; set; }

    public GridLayout Clone() => new()
    {
        Columns = Columns.Select(c => c.Clone()).ToList(),
        ColumnOrder = ColumnOrder?.ToList(),
        SortColumnIndex = SortColumnIndex,
        SortDescending = SortDescending,
    };
}

/// <summary>One column's remembered width and visibility within a <see cref="GridLayout"/>.</summary>
public sealed class GridColumnLayout
{
    /// <summary>A pixel width, or - when <see cref="IsStarWidth"/> - the star factor (e.g. 1, 2) rather than a pixel count.</summary>
    public double Width { get; set; }

    /// <summary>True when this column was originally star-sized ("fill remaining space") - <see cref="Width"/> is then its star factor, not a pixel count, so it never gets pinned to a fixed size just because its layout was saved once.</summary>
    public bool IsStarWidth { get; set; }

    /// <summary>False when the user hid this column via a grid's "Columns" chooser (issue #40). Absent in an older saved layout, which defaults to true - a column no earlier version of the app could ever hide.</summary>
    public bool IsVisible { get; set; } = true;

    public GridColumnLayout Clone() => new() { Width = Width, IsStarWidth = IsStarWidth, IsVisible = IsVisible };
}
