using System;
using System.Collections.Generic;
using System.Linq;
using DesktopNMS.Core.Configuration;
using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Services;

/// <summary>
/// Owns the Dashboard tab's layouts: the named dashboards (desktop#93) and,
/// for the one being shown, which widgets exist, their type, title, grid
/// position/span, and - for a Sensors widget - which sensors it shows. A thin
/// wrapper over <see cref="ISettingsStore"/>. Every widget member works on
/// <see cref="Current"/>.
/// </summary>
public interface IDashboardLayoutService
{
    /// <summary>The shown dashboard's widgets.</summary>
    IReadOnlyList<DashboardWidget> Widgets { get; }

    /// <summary>Every dashboard, in switcher order.</summary>
    IReadOnlyList<DashboardDefinition> Dashboards { get; }

    /// <summary>
    /// The dashboard being shown. Kept for this run only rather than saved:
    /// the default is what opens at the next start, by design.
    /// </summary>
    DashboardDefinition Current { get; }

    /// <summary>The dashboard that opens when the app starts.</summary>
    DashboardDefinition Default { get; }

    /// <summary>Raised whenever a widget or its sensors change in any way, including when another dashboard is shown.</summary>
    event EventHandler? Changed;

    /// <summary>Raised when a dashboard is added, renamed, moved or removed, the default changes, or another one is shown.</summary>
    event EventHandler? DashboardsChanged;

    /// <summary>Shows another dashboard. A no-op for an id that doesn't exist.</summary>
    void Show(string dashboardId);

    /// <summary>An empty dashboard, named uniquely, added at the end. It isn't shown until <see cref="Show"/>.</summary>
    DashboardDefinition CreateDashboard(string name);

    /// <summary>Renames a dashboard, made unique among the others; a blank name becomes "Dashboard".</summary>
    void RenameDashboard(string dashboardId, string name);

    /// <summary>A copy of a dashboard and every widget on it, titled "(copy)", placed after it. Null when there's no such dashboard.</summary>
    DashboardDefinition? DuplicateDashboard(string dashboardId);

    /// <summary>
    /// Removes a dashboard. The last one can't be removed. Removing the
    /// default makes the first remaining one the default; removing the shown
    /// one shows the default.
    /// </summary>
    bool DeleteDashboard(string dashboardId);

    /// <summary>Moves a dashboard to <paramref name="index"/> in switcher order, clamped to the list.</summary>
    void MoveDashboard(string dashboardId, int index);

    void SetDefaultDashboard(string dashboardId);

    /// <summary>
    /// Adds a dashboard read with <see cref="DashboardFile.Read"/>, with fresh
    /// ids and a unique name, at the end. It isn't shown until <see cref="Show"/>.
    /// </summary>
    DashboardDefinition ImportDashboard(DashboardDefinition dashboard);

    /// <summary>Adds a widget beside the others where there's room. Throws <see cref="InvalidOperationException"/> while a custom map dashboard is shown.</summary>
    DashboardWidget AddWidget(string widgetType, string title);

    /// <summary>
    /// Adds several widgets at the positions they already have, in one save -
    /// the welcome card's starter dashboard (#233). Throws
    /// <see cref="InvalidOperationException"/> while a custom map dashboard is
    /// shown, which has no grid to add to.
    /// </summary>
    void AddWidgets(IEnumerable<DashboardWidget> widgets);

    void RemoveWidget(string id);

    /// <summary>
    /// A copy of a widget with everything it shows - its sensors, graph and
    /// options - titled "(copy)", in the next free space (#279). Null when
    /// there's no such widget.
    /// </summary>
    DashboardWidget? DuplicateWidget(string id);

    /// <summary>The shown dashboard's widgets as they are now, copied - for Undo and Cancel (#276). It remembers which dashboard it came from.</summary>
    IReadOnlyList<DashboardWidget> Snapshot();

    /// <summary>
    /// Puts the dashboard back to a <see cref="Snapshot"/>, in one save. A
    /// snapshot of another dashboard than the one shown is refused, so an
    /// Undo kept across a switch can't overwrite the wrong layout.
    /// </summary>
    void Restore(IReadOnlyList<DashboardWidget> widgets);

    void Rename(string id, string title);

    /// <summary>
    /// Persists every given widget's grid position/span in one shot - e.g.
    /// after a drag or resize displaced other widgets out of the way, so the
    /// whole affected set commits as a single save and a single
    /// <see cref="Changed"/>, not one per widget.
    /// </summary>
    void CommitLayout(IEnumerable<(string Id, int Column, int Row, int ColumnSpan, int RowSpan)> widgets);

    /// <summary>Adds a sensor to a Sensors widget. A no-op if it is already there.</summary>
    void AddSensor(string widgetId, Sensor sensor, string deviceName);

    void RemoveSensor(string widgetId, int sensorId);

    /// <summary>Sets which severities an Alerts widget shows and whether acknowledged alerts count.</summary>
    void SetAlertsFilter(string widgetId, bool showCritical, bool showWarning, bool includeAcknowledged);

    /// <summary>Sets a Graph widget's device and graph name (issue #12). Passing a null graphName leaves the device chosen but the graph itself unpicked.</summary>
    void SetGraph(string widgetId, int? deviceId, string? graphName, string? portIfName = null);

    /// <summary>
    /// Adds a Graph widget already set to one port's graph (#285), where
    /// there's room. It's asked for from outside the Dashboard, so while a
    /// custom map dashboard is shown it goes to the default dashboard, or the
    /// first grid one, or a new one, rather than being refused.
    /// </summary>
    DashboardWidget AddPortGraph(int deviceId, string ifName, string graphType, string title);

    void SetGraphTimeRange(string widgetId, GraphTimeRangePreset preset, DateTime? customFrom, DateTime? customTo);

    /// <summary>Sets a Top interfaces, Top errors or Top devices widget's row count, ranking and (for errors) whether quiet ports are hidden (#199-#201).</summary>
    void SetTopOptions(string widgetId, int count, DesktopNMS.Core.Devices.RankBy rankBy, bool hideQuiet);

    /// <summary>Sets an Event log or Graylog widget's options (#202, #203): how many entries, the Event log's type filter, the search, and Graylog's stream and time range.</summary>
    void SetLogOptions(string widgetId, int count, string? type, string? search, string? graylogStreamId, int graylogRangeSeconds);

    /// <summary>Keeps an Event log or Graylog widget to a Spotlight (desktop#552): devices, groups and locations, each once. Empty is the whole network.</summary>
    void SetSpotlight(string widgetId, IReadOnlyList<DesktopNMS.Core.Spotlights.SpotlightTarget> spotlight);

    /// <summary>
    /// A dashboard that shows one saved custom map full-page (desktop#788),
    /// named uniquely and added at the end. It isn't shown until <see cref="Show"/>.
    /// </summary>
    DashboardDefinition CreateCustomMapDashboard(string name, string customMapId);

    /// <summary>
    /// Points a custom map dashboard at another saved map - when its map was
    /// deleted, or an imported dashboard's map isn't on this computer. A no-op
    /// for a grid dashboard, which this never turns into a map one.
    /// </summary>
    void SetDashboardCustomMap(string dashboardId, string customMapId);

    /// <summary>Sets a Custom map widget's map (null to unpick it) and display options (desktop#787).</summary>
    void SetCustomMap(string widgetId, string? customMapId, bool autoFit, bool showLegend, bool showLabels);
}

public sealed class DashboardLayoutService : IDashboardLayoutService
{
    private readonly ISettingsStore _settings;
    private string? _currentId;

    public DashboardLayoutService(ISettingsStore settings)
    {
        _settings = settings;
    }

    public event EventHandler? Changed;

    public event EventHandler? DashboardsChanged;

    public IReadOnlyList<DashboardWidget> Widgets => CurrentWidgets;

    public IReadOnlyList<DashboardDefinition> Dashboards => AllDashboards;

    public DashboardDefinition Default => DefaultDashboard();

    /// <summary>Falls back to the default when the shown one has gone - deleted, or replaced by a settings restore.</summary>
    public DashboardDefinition Current =>
        AllDashboards.FirstOrDefault(d => d.Id == _currentId) ?? DefaultDashboard();

    private List<DashboardWidget> CurrentWidgets => Current.Widgets;

    /// <summary>Never empty: settings that haven't been normalised yet get their single layout as the first dashboard.</summary>
    private List<DashboardDefinition> AllDashboards
    {
        get
        {
            var settings = _settings.Current;
            if (settings.Dashboards is not { Count: > 0 })
            {
                var legacy = settings.DashboardWidgets;
                settings.Dashboards = new List<DashboardDefinition> { new() { Widgets = legacy } };
                settings.DefaultDashboardId = settings.Dashboards[0].Id;
            }

            return settings.Dashboards;
        }
    }

    private DashboardDefinition DefaultDashboard()
    {
        var all = AllDashboards;
        return all.FirstOrDefault(d => d.Id == _settings.Current.DefaultDashboardId) ?? all[0];
    }

    public void Show(string dashboardId)
    {
        if (Current.Id == dashboardId || AllDashboards.All(d => d.Id != dashboardId))
        {
            return;
        }

        _currentId = dashboardId;
        DashboardsChanged?.Invoke(this, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public DashboardDefinition CreateDashboard(string name)
    {
        var all = AllDashboards;
        var dashboard = new DashboardDefinition { Name = DashboardDefinition.UniqueName(name, all) };
        all.Add(dashboard);
        SaveDashboards();
        return dashboard;
    }

    public DashboardDefinition CreateCustomMapDashboard(string name, string customMapId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(customMapId);

        var all = AllDashboards;
        var dashboard = new DashboardDefinition { Name = DashboardDefinition.UniqueName(name, all), CustomMapId = customMapId.Trim() };
        all.Add(dashboard);
        SaveDashboards();
        return dashboard;
    }

    public void SetDashboardCustomMap(string dashboardId, string customMapId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(customMapId);

        var mapId = customMapId.Trim();
        if (AllDashboards.FirstOrDefault(d => d.Id == dashboardId) is not { IsCustomMap: true } dashboard || dashboard.CustomMapId == mapId)
        {
            return;
        }

        dashboard.CustomMapId = mapId;
        SaveDashboards();
        if (dashboard.Id == Current.Id)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void RenameDashboard(string dashboardId, string name)
    {
        var all = AllDashboards;
        if (all.FirstOrDefault(d => d.Id == dashboardId) is not { } dashboard)
        {
            return;
        }

        var unique = DashboardDefinition.UniqueName(name, all, exceptId: dashboardId);
        if (dashboard.Name == unique)
        {
            return;
        }

        dashboard.Name = unique;
        SaveDashboards();
    }

    public DashboardDefinition? DuplicateDashboard(string dashboardId)
    {
        var all = AllDashboards;
        var index = all.FindIndex(d => d.Id == dashboardId);
        if (index < 0)
        {
            return null;
        }

        var copy = all[index].CopyWithNewIds(DashboardDefinition.UniqueName(all[index].Name + " (copy)", all));
        all.Insert(index + 1, copy);
        SaveDashboards();
        return copy;
    }

    public bool DeleteDashboard(string dashboardId)
    {
        var all = AllDashboards;
        if (all.Count <= 1)
        {
            return false;
        }

        var wasShown = Current.Id == dashboardId;
        if (all.RemoveAll(d => d.Id == dashboardId) == 0)
        {
            return false;
        }

        if (_settings.Current.DefaultDashboardId == dashboardId)
        {
            _settings.Current.DefaultDashboardId = all[0].Id;
        }

        if (wasShown)
        {
            _currentId = null;
        }

        SaveDashboards();
        if (wasShown)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return true;
    }

    public void MoveDashboard(string dashboardId, int index)
    {
        var all = AllDashboards;
        var from = all.FindIndex(d => d.Id == dashboardId);
        if (from < 0)
        {
            return;
        }

        var to = Math.Clamp(index, 0, all.Count - 1);
        if (from == to)
        {
            return;
        }

        var dashboard = all[from];
        all.RemoveAt(from);
        all.Insert(to, dashboard);
        SaveDashboards();
    }

    public void SetDefaultDashboard(string dashboardId)
    {
        if (DefaultDashboard().Id == dashboardId || AllDashboards.All(d => d.Id != dashboardId))
        {
            return;
        }

        // Pin the shown dashboard first: Current falls back to the default,
        // so without this the shown dashboard would change along with it.
        _currentId = Current.Id;
        _settings.Current.DefaultDashboardId = dashboardId;
        SaveDashboards();
    }

    public DashboardDefinition ImportDashboard(DashboardDefinition dashboard)
    {
        ArgumentNullException.ThrowIfNull(dashboard);

        var all = AllDashboards;
        var imported = dashboard.CopyWithNewIds(DashboardDefinition.UniqueName(dashboard.Name, all));
        imported.Normalise();
        all.Add(imported);
        SaveDashboards();
        return imported;
    }

    /// <summary>A map dashboard keeps no widgets (core#167), so adding one there would look done and then vanish on save.</summary>
    private void RequireGrid()
    {
        if (Current.IsCustomMap)
        {
            throw new InvalidOperationException("The dashboard shown is a custom map, which has no widgets. Show a grid dashboard first.");
        }
    }

    /// <summary>The shown dashboard when it's a grid, else the default or first grid one, else a new grid dashboard.</summary>
    private DashboardDefinition GridForAddition()
    {
        if (!Current.IsCustomMap)
        {
            return Current;
        }

        var all = AllDashboards;
        var grid = DefaultDashboard() is { IsCustomMap: false } fallback ? fallback : all.FirstOrDefault(d => !d.IsCustomMap);
        if (grid is null)
        {
            grid = new DashboardDefinition { Name = DashboardDefinition.UniqueName(DashboardDefinition.DefaultName, all) };
            all.Add(grid);
            DashboardsChanged?.Invoke(this, EventArgs.Empty);
        }

        return grid;
    }

    private void SaveDashboards()
    {
        _settings.Save();
        DashboardsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void AddWidgets(IEnumerable<DashboardWidget> widgets)
    {
        RequireGrid();
        CurrentWidgets.AddRange(widgets);
        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public DashboardWidget AddWidget(string widgetType, string title)
    {
        RequireGrid();
        var list = CurrentWidgets;
        // Beside the others where there's room (#90) - see DashboardGrid.FindFreeSpot.
        var (column, row) = DashboardGrid.FindFreeSpot(list.Select(GridItem.From), DashboardWidget.DefaultColumnSpan, DashboardWidget.DefaultRowSpan);

        var widget = new DashboardWidget
        {
            WidgetType = widgetType,
            Title = title,
            Column = column,
            Row = row,
        };

        list.Add(widget);
        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return widget;
    }

    public void RemoveWidget(string id)
    {
        var list = CurrentWidgets;
        if (list.RemoveAll(w => w.Id == id) == 0)
        {
            return;
        }

        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public DashboardWidget? DuplicateWidget(string id)
    {
        var list = CurrentWidgets;
        if (Find(id) is not { } original)
        {
            return null;
        }

        var copy = original.Clone();
        copy.Id = Guid.NewGuid().ToString("N");
        copy.Title = original.Title + " (copy)";
        (copy.Column, copy.Row) = DashboardGrid.FindFreeSpot(list.Select(GridItem.From), original.ColumnSpan, original.RowSpan);

        list.Add(copy);
        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return copy;
    }

    public IReadOnlyList<DashboardWidget> Snapshot() => new DashboardSnapshot(Current.Id, CurrentWidgets.Select(w => w.Clone()).ToList());

    public void Restore(IReadOnlyList<DashboardWidget> widgets)
    {
        if (widgets is DashboardSnapshot snapshot && snapshot.DashboardId != Current.Id)
        {
            return;
        }

        var list = CurrentWidgets;
        list.Clear();
        list.AddRange(widgets.Select(w => w.Clone()));
        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Rename(string id, string title)
    {
        var widget = Find(id);
        if (widget is null || widget.Title == title)
        {
            return;
        }

        widget.Title = string.IsNullOrWhiteSpace(title) ? "Widget" : title;
        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void CommitLayout(IEnumerable<(string Id, int Column, int Row, int ColumnSpan, int RowSpan)> widgets)
    {
        var byId = CurrentWidgets.ToDictionary(w => w.Id);
        var changed = false;

        foreach (var (id, column, row, columnSpan, rowSpan) in widgets)
        {
            if (!byId.TryGetValue(id, out var widget))
            {
                continue;
            }

            var newColumn = Math.Max(0, column);
            var newRow = Math.Max(0, row);
            var newColumnSpan = Math.Max(DashboardWidget.MinColumnSpan, columnSpan);
            var newRowSpan = Math.Max(DashboardWidget.MinRowSpan, rowSpan);

            if (widget.Column == newColumn && widget.Row == newRow && widget.ColumnSpan == newColumnSpan && widget.RowSpan == newRowSpan)
            {
                continue;
            }

            widget.Column = newColumn;
            widget.Row = newRow;
            widget.ColumnSpan = newColumnSpan;
            widget.RowSpan = newRowSpan;
            changed = true;
        }

        if (!changed)
        {
            return;
        }

        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void AddSensor(string widgetId, Sensor sensor, string deviceName)
    {
        var widget = Find(widgetId);
        if (widget is null || widget.Sensors.Any(s => s.SensorId == sensor.SensorId))
        {
            return;
        }

        widget.Sensors.Add(new PinnedSensor
        {
            SensorId = sensor.SensorId,
            DeviceId = sensor.DeviceId,
            SensorClass = sensor.SensorClass ?? string.Empty,
            DeviceName = deviceName,
            Description = sensor.Description,
        });

        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void RemoveSensor(string widgetId, int sensorId)
    {
        var widget = Find(widgetId);
        if (widget is null || widget.Sensors.RemoveAll(s => s.SensorId == sensorId) == 0)
        {
            return;
        }

        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetAlertsFilter(string widgetId, bool showCritical, bool showWarning, bool includeAcknowledged)
    {
        var widget = Find(widgetId);
        if (widget is null)
        {
            return;
        }

        if (widget.AlertsShowCritical == showCritical
            && widget.AlertsShowWarning == showWarning
            && widget.AlertsIncludeAcknowledged == includeAcknowledged)
        {
            return;
        }

        widget.AlertsShowCritical = showCritical;
        widget.AlertsShowWarning = showWarning;
        widget.AlertsIncludeAcknowledged = includeAcknowledged;
        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetTopOptions(string widgetId, int count, DesktopNMS.Core.Devices.RankBy rankBy, bool hideQuiet)
    {
        var widget = Find(widgetId);
        if (widget is null || (widget.TopCount == count && widget.TopRankBy == rankBy && widget.TopHideQuiet == hideQuiet))
        {
            return;
        }

        widget.TopCount = count;
        widget.TopRankBy = rankBy;
        widget.TopHideQuiet = hideQuiet;
        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetLogOptions(string widgetId, int count, string? type, string? search, string? graylogStreamId, int graylogRangeSeconds)
    {
        var widget = Find(widgetId);
        if (widget is null
            || (widget.LogCount == count
                && widget.LogType == type
                && widget.LogSearch == search
                && widget.GraylogStreamId == graylogStreamId
                && widget.GraylogRangeSeconds == graylogRangeSeconds))
        {
            return;
        }

        widget.LogCount = count;
        widget.LogType = type;
        widget.LogSearch = search;
        widget.GraylogStreamId = graylogStreamId;
        widget.GraylogRangeSeconds = graylogRangeSeconds;
        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetSpotlight(string widgetId, IReadOnlyList<DesktopNMS.Core.Spotlights.SpotlightTarget> spotlight)
    {
        ArgumentNullException.ThrowIfNull(spotlight);

        var widget = Find(widgetId);
        if (widget is null)
        {
            return;
        }

        var distinct = new List<DesktopNMS.Core.Spotlights.SpotlightTarget>();
        foreach (var target in spotlight)
        {
            if (!distinct.Any(t => t.SameAs(target)))
            {
                distinct.Add(target.Clone());
            }
        }

        if (widget.Spotlight.Count == distinct.Count
            && widget.Spotlight.Zip(distinct).All(pair => pair.First.SameAs(pair.Second) && pair.First.Name == pair.Second.Name))
        {
            return;
        }

        widget.Spotlight = distinct;
        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetCustomMap(string widgetId, string? customMapId, bool autoFit, bool showLegend, bool showLabels)
    {
        var mapId = string.IsNullOrWhiteSpace(customMapId) ? null : customMapId.Trim();
        var widget = Find(widgetId);
        if (widget is null
            || (widget.CustomMapId == mapId
                && widget.CustomMapAutoFit == autoFit
                && widget.CustomMapShowLegend == showLegend
                && widget.CustomMapShowLabels == showLabels))
        {
            return;
        }

        widget.CustomMapId = mapId;
        widget.CustomMapAutoFit = autoFit;
        widget.CustomMapShowLegend = showLegend;
        widget.CustomMapShowLabels = showLabels;
        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public DashboardWidget AddPortGraph(int deviceId, string ifName, string graphType, string title)
    {
        var list = GridForAddition().Widgets;
        var (column, row) = DashboardGrid.FindFreeSpot(list.Select(GridItem.From), DashboardWidget.DefaultColumnSpan, DashboardWidget.DefaultRowSpan);

        var widget = new DashboardWidget
        {
            WidgetType = DashboardWidgetTypes.Graph,
            Title = title,
            Column = column,
            Row = row,
            GraphDeviceId = deviceId,
            GraphName = graphType,
            GraphPortIfName = ifName,
        };

        list.Add(widget);
        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return widget;
    }

    public void SetGraph(string widgetId, int? deviceId, string? graphName, string? portIfName = null)
    {
        var widget = Find(widgetId);
        if (widget is null || (widget.GraphDeviceId == deviceId && widget.GraphName == graphName && widget.GraphPortIfName == portIfName))
        {
            return;
        }

        widget.GraphDeviceId = deviceId;
        widget.GraphName = graphName;
        widget.GraphPortIfName = portIfName;
        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetGraphTimeRange(string widgetId, GraphTimeRangePreset preset, DateTime? customFrom, DateTime? customTo)
    {
        var widget = Find(widgetId);
        if (widget is null)
        {
            return;
        }

        if (widget.GraphTimeRangePreset == preset && widget.GraphCustomFrom == customFrom && widget.GraphCustomTo == customTo)
        {
            return;
        }

        widget.GraphTimeRangePreset = preset;
        widget.GraphCustomFrom = customFrom;
        widget.GraphCustomTo = customTo;
        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private DashboardWidget? Find(string id) => CurrentWidgets.FirstOrDefault(w => w.Id == id);
}

/// <summary>
/// What <see cref="DashboardLayoutService.Snapshot"/> returns: the widgets,
/// and which dashboard they belong to. Still just a list to callers, so the
/// interface keeps its shape.
/// </summary>
internal sealed class DashboardSnapshot(string dashboardId, IList<DashboardWidget> widgets)
    : System.Collections.ObjectModel.ReadOnlyCollection<DashboardWidget>(widgets)
{
    public string DashboardId { get; } = dashboardId;
}
