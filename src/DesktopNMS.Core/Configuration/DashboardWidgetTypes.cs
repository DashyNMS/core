namespace DesktopNMS.Core.Configuration;

/// <summary>
/// The <see cref="DashboardWidget.WidgetType"/> values the desktop app knows
/// how to show. A dashboard can hold any number of widgets of one type, each
/// with its own <see cref="DashboardWidget.Id"/>, title and settings. A type
/// not listed here - one DashyNMS Mobile or a newer version added - is shown
/// as "not supported in this version" and kept untouched (#196).
/// </summary>
public static class DashboardWidgetTypes
{
    public const string Sensors = "Sensors";
    public const string Alerts = "Alerts";
    public const string AlertsGauge = "AlertsGauge";
    public const string DeviceStatus = "DeviceStatus";
    public const string RecentlyViewed = "RecentlyViewed";
    public const string PinnedDevices = "PinnedDevices";
    public const string Graph = "Graph";
    public const string Wireless = "Wireless";
    public const string TopInterfaces = "TopInterfaces";
    public const string TopErrors = "TopErrors";
    public const string TopDevices = "TopDevices";
    public const string EventLog = "EventLog";
    public const string Graylog = "Graylog";

    /// <summary>
    /// A saved custom map drawn live inside a tile (desktop#787). Its settings
    /// are <see cref="DashboardWidget.CustomMapId"/>,
    /// <see cref="DashboardWidget.CustomMapAutoFit"/>,
    /// <see cref="DashboardWidget.CustomMapShowLegend"/> and
    /// <see cref="DashboardWidget.CustomMapShowLabels"/>; the tile's title is
    /// <see cref="DashboardWidget.Title"/>.
    /// </summary>
    public const string CustomMap = "CustomMap";

    public static IReadOnlySet<string> Known { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Sensors, Alerts, AlertsGauge, DeviceStatus, RecentlyViewed, PinnedDevices, Graph, Wireless,
        TopInterfaces, TopErrors, TopDevices, EventLog, Graylog, CustomMap,
    };

    public static bool IsKnown(string? widgetType) => widgetType is not null && Known.Contains(widgetType);
}
