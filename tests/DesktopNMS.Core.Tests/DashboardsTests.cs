using System.Text.Json.Nodes;
using DesktopNMS.Core.Configuration;
using DesktopNMS.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>
/// Several named dashboards (desktop#93): the migration from the single
/// layout, the default's widgets staying readable where Mobile and older
/// builds look, the layout service's dashboard operations, and the dashboard
/// file. Always against a temporary settings file.
/// </summary>
public sealed class DashboardsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "dashynms-tests-" + Guid.NewGuid().ToString("N"));

    public DashboardsTests() => Directory.CreateDirectory(_folder);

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
    public void A_single_layout_from_before_several_dashboards_becomes_the_default_dashboard()
    {
        var store = Load("""{"dashboardWidgets":[{"id":"a","widgetType":"Alerts","title":"Alerts"}]}""");

        var dashboard = Assert.Single(store.Current.Dashboards);
        Assert.Equal("Dashboard", dashboard.Name);
        Assert.Equal(dashboard.Id, store.Current.DefaultDashboardId);
        Assert.Equal("a", Assert.Single(dashboard.Widgets).Id);
        Assert.Same(dashboard.Widgets, store.Current.DashboardWidgets);
    }

    [Fact]
    public void Saving_keeps_the_default_dashboards_widgets_where_older_readers_look()
    {
        var store = Load("""
            {"defaultDashboardId":"two","dashboards":[
              {"id":"one","name":"Overview","widgets":[{"id":"a","widgetType":"Alerts"}]},
              {"id":"two","name":"Wireless","widgets":[{"id":"b","widgetType":"Wireless"}]}]}
            """);

        var saved = Save(store);

        Assert.Equal("b", (string?)saved["dashboardWidgets"]![0]!["id"]);
        Assert.Equal(2, saved["dashboards"]!.AsArray().Count);
        Assert.Equal("two", (string?)saved["defaultDashboardId"]);
    }

    [Fact]
    public void A_default_that_names_no_dashboard_falls_back_to_the_first()
    {
        var store = Load("""{"defaultDashboardId":"gone","dashboards":[{"id":"one"},{"id":"two"}]}""");

        Assert.Equal("one", store.Current.DefaultDashboardId);
    }

    [Fact]
    public void A_clone_keeps_every_dashboard_and_the_default_widgets_together()
    {
        var settings = new AppSettings();
        settings.Normalise();
        settings.DashboardWidgets.Add(new DashboardWidget { Id = "a" });
        settings.Dashboards.Add(new DashboardDefinition { Id = "two", Name = "Second" });

        var clone = settings.Clone();

        Assert.Equal(2, clone.Dashboards.Count);
        Assert.Same(clone.Dashboards[0].Widgets, clone.DashboardWidgets);
        Assert.NotSame(settings.DashboardWidgets, clone.DashboardWidgets);
        Assert.Equal("a", Assert.Single(clone.DashboardWidgets).Id);
    }

    [Fact]
    public void Widgets_are_added_to_the_shown_dashboard_only()
    {
        var store = Load("{}");
        var layout = new DashboardLayoutService(store);
        var second = layout.CreateDashboard("Wireless");

        layout.Show(second.Id);
        layout.AddWidget(DashboardWidgetTypes.Wireless, "Wireless");

        Assert.Single(layout.Widgets);
        Assert.Empty(store.Current.DashboardWidgets);
        Assert.Equal(second.Id, layout.Current.Id);
    }

    [Fact]
    public void Showing_another_dashboard_raises_both_events()
    {
        var store = Load("{}");
        var layout = new DashboardLayoutService(store);
        var second = layout.CreateDashboard("Second");
        var widgetsChanged = 0;
        var dashboardsChanged = 0;
        layout.Changed += (_, _) => widgetsChanged++;
        layout.DashboardsChanged += (_, _) => dashboardsChanged++;

        layout.Show(second.Id);
        layout.Show(second.Id);

        Assert.Equal(1, widgetsChanged);
        Assert.Equal(1, dashboardsChanged);
    }

    [Fact]
    public void New_and_renamed_dashboards_get_unique_names()
    {
        var store = Load("{}");
        var layout = new DashboardLayoutService(store);

        var second = layout.CreateDashboard("dashboard");
        var third = layout.CreateDashboard("  ");
        layout.RenameDashboard(third.Id, "Dashboard 2");

        Assert.Equal("dashboard 2", second.Name);
        Assert.Equal("Dashboard 3", third.Name);
    }

    [Fact]
    public void Duplicating_copies_every_widget_with_new_ids_after_the_original()
    {
        var store = Load("""{"dashboards":[{"id":"one","name":"Core","widgets":[{"id":"a","widgetType":"Alerts","title":"Alerts"}]},{"id":"two"}]}""");
        var layout = new DashboardLayoutService(store);

        var copy = layout.DuplicateDashboard("one")!;

        Assert.Equal("Core (copy)", copy.Name);
        Assert.Equal(new[] { "one", copy.Id, "two" }, layout.Dashboards.Select(d => d.Id));
        var widget = Assert.Single(copy.Widgets);
        Assert.NotEqual("a", widget.Id);
        Assert.Equal("Alerts", widget.Title);
    }

    [Fact]
    public void The_last_dashboard_cannot_be_deleted()
    {
        var layout = new DashboardLayoutService(Load("{}"));

        Assert.False(layout.DeleteDashboard(layout.Current.Id));
        Assert.Single(layout.Dashboards);
    }

    [Fact]
    public void Deleting_the_shown_default_shows_and_defaults_to_the_first_left()
    {
        var store = Load("""{"defaultDashboardId":"two","dashboards":[{"id":"one"},{"id":"two"},{"id":"three"}]}""");
        var layout = new DashboardLayoutService(store);
        var changed = 0;
        layout.Changed += (_, _) => changed++;

        Assert.True(layout.DeleteDashboard("two"));

        Assert.Equal("one", store.Current.DefaultDashboardId);
        Assert.Equal("one", layout.Current.Id);
        Assert.Equal(1, changed);
    }

    [Fact]
    public void Setting_another_default_keeps_the_shown_dashboard()
    {
        var store = Load("""{"dashboards":[{"id":"one"},{"id":"two"}]}""");
        var layout = new DashboardLayoutService(store);

        layout.SetDefaultDashboard("two");

        Assert.Equal("two", layout.Default.Id);
        Assert.Equal("one", layout.Current.Id);
    }

    [Fact]
    public void Moving_reorders_the_switcher_and_clamps_the_position()
    {
        var store = Load("""{"dashboards":[{"id":"one"},{"id":"two"},{"id":"three"}]}""");
        var layout = new DashboardLayoutService(store);

        layout.MoveDashboard("one", 99);
        layout.MoveDashboard("three", 0);

        Assert.Equal(new[] { "three", "two", "one" }, layout.Dashboards.Select(d => d.Id));
    }

    [Fact]
    public void A_dashboard_file_round_trips_its_name_and_widgets_but_no_other_settings()
    {
        var dashboard = new DashboardDefinition
        {
            Name = "Optics",
            Widgets = { new DashboardWidget { WidgetType = DashboardWidgetTypes.TopErrors, Title = "Errors", TopCount = 7 } },
        };

        var json = DashboardFile.Write(dashboard);
        var read = DashboardFile.Read(json);

        Assert.Equal("Optics", read.Name);
        Assert.Equal(7, Assert.Single(read.Widgets).TopCount);
        Assert.DoesNotContain("libreNms", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("dashynms-dashboard", (string?)JsonNode.Parse(json)!["format"]);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"dashboardWidgets":[]}""")]
    [InlineData("""{"format":"something-else","version":1}""")]
    public void A_file_that_is_not_a_dashboard_is_refused(string json)
    {
        var error = Assert.Throws<FormatException>(() => DashboardFile.Read(json));
        Assert.Equal("This file isn't a DashyNMS dashboard.", error.Message);
    }

    [Fact]
    public void A_dashboard_from_a_newer_version_is_refused_with_a_reason()
    {
        var error = Assert.Throws<FormatException>(() => DashboardFile.Read("""{"format":"dashynms-dashboard","version":99}"""));
        Assert.Contains("newer version", error.Message);
    }

    [Fact]
    public void Importing_gives_fresh_ids_and_a_unique_name()
    {
        var store = Load("""{"dashboards":[{"id":"one","name":"Optics","widgets":[{"id":"a"}]}]}""");
        var layout = new DashboardLayoutService(store);
        var file = DashboardFile.Read(DashboardFile.Write(layout.Current));

        var imported = layout.ImportDashboard(file);

        Assert.Equal("Optics 2", imported.Name);
        Assert.NotEqual("one", imported.Id);
        Assert.NotEqual("a", Assert.Single(imported.Widgets).Id);
        Assert.Equal(2, layout.Dashboards.Count);
    }

    [Theory]
    [InlineData("""{"defaultDashboardId":"two","dashboards":[{"id":"one","widgets":[{"id":"a"}]},{"id":"two","widgets":[{"id":"b"}]}],"dashboardWidgets":[{"id":"stale"}]}""")]
    [InlineData("""{"dashboardWidgets":[{"id":"stale"}],"dashboards":[{"id":"one","widgets":[{"id":"a"}]},{"id":"two","widgets":[{"id":"b"}]}],"defaultDashboardId":"two"}""")]
    public void Dashboards_win_over_the_stored_copy_whatever_order_the_file_is_in(string json)
    {
        var store = Load(json);

        Assert.Equal("a", Assert.Single(store.Current.Dashboards[0].Widgets).Id);
        Assert.Equal("b", Assert.Single(store.Current.DashboardWidgets).Id);
    }

    [Fact]
    public void A_snapshot_is_not_restored_onto_another_dashboard()
    {
        var layout = new DashboardLayoutService(Load("""{"dashboards":[{"id":"one","widgets":[{"id":"a"}]},{"id":"two","widgets":[{"id":"b"}]}]}"""));
        var snapshot = layout.Snapshot();

        layout.Show("two");
        layout.Restore(snapshot);

        Assert.Equal("b", Assert.Single(layout.Widgets).Id);
    }

    [Fact]
    public void An_imported_file_drops_null_sensors_and_clamps_runaway_geometry()
    {
        var read = DashboardFile.Read("""
            {"format":"dashynms-dashboard","version":1,"widgets":[
              {"sensors":[null],"column":5,"columnSpan":2147483647,"row":2147483647,"rowSpan":7}]}
            """);

        var widget = Assert.Single(read.Widgets);
        Assert.Empty(widget.Sensors);
        Assert.Equal(DashboardWidget.MaxSpan, widget.ColumnSpan);
        Assert.Equal(DashboardWidget.MaxPosition, widget.Row);
        Assert.NotNull(read.Clone());
    }

    [Fact]
    public void A_custom_map_dashboard_is_added_without_widgets_and_saved()
    {
        var store = Load("""{"dashboards":[{"id":"one","name":"Wall","widgets":[{"id":"a"}]}]}""");
        var layout = new DashboardLayoutService(store);

        var map = layout.CreateCustomMapDashboard("Wall", "map1");

        Assert.Equal("Wall 2", map.Name);
        Assert.True(map.IsCustomMap);
        Assert.Empty(map.Widgets);
        Assert.Equal("map1", (string?)Save(store)["dashboards"]![1]!["customMapId"]);
        Assert.Throws<ArgumentException>(() => layout.CreateCustomMapDashboard("Blank", " "));
    }

    [Fact]
    public void A_grid_dashboard_from_before_custom_maps_is_unchanged_on_load_and_save()
    {
        var store = Load("""{"dashboards":[{"id":"one","name":"Optics","widgets":[{"id":"a","widgetType":"TopErrors"}]}]}""");

        var saved = Save(store)["dashboards"]![0]!.AsObject();
        var dashboard = Assert.Single(store.Current.Dashboards);

        Assert.False(dashboard.IsCustomMap);
        Assert.Equal("a", Assert.Single(dashboard.Widgets).Id);
        Assert.False(saved.ContainsKey("customMapId"));
        Assert.False(saved.ContainsKey("isCustomMap"));
    }

    [Fact]
    public void Cloning_duplicating_and_importing_keep_the_custom_map()
    {
        var store = Load("""{"dashboards":[{"id":"one","name":"Core","customMapId":"map1"}]}""");
        var layout = new DashboardLayoutService(store);

        var duplicate = layout.DuplicateDashboard("one")!;
        var imported = layout.ImportDashboard(DashboardFile.Read(DashboardFile.Write(layout.Current)));

        Assert.Equal("map1", layout.Current.Clone().CustomMapId);
        Assert.Equal("map1", duplicate.CustomMapId);
        Assert.Equal("map1", imported.CustomMapId);
        Assert.NotEqual("one", imported.Id);
    }

    [Fact]
    public void Normalising_a_custom_map_dashboard_trims_the_id_and_drops_stray_widgets()
    {
        var dashboard = new DashboardDefinition { CustomMapId = " map1 ", Widgets = { new DashboardWidget() } };
        dashboard.Normalise();

        Assert.Equal("map1", dashboard.CustomMapId);
        Assert.Empty(dashboard.Widgets);

        var blank = new DashboardDefinition { CustomMapId = "  ", Widgets = { new DashboardWidget() } };
        blank.Normalise();

        Assert.False(blank.IsCustomMap);
        Assert.Single(blank.Widgets);
    }

    [Fact]
    public void A_grid_dashboard_file_stays_version_1_and_a_map_dashboard_file_is_version_2()
    {
        var grid = JsonNode.Parse(DashboardFile.Write(new DashboardDefinition { Name = "Grid" }))!;
        var mapJson = DashboardFile.Write(new DashboardDefinition { Name = "Map", CustomMapId = "map1" });
        var map = JsonNode.Parse(mapJson)!;

        Assert.Equal(1, (int)grid["version"]!);
        Assert.Null(grid["customMapId"]);
        Assert.Equal(2, (int)map["version"]!);
        Assert.Equal("map1", DashboardFile.Read(mapJson).CustomMapId);
    }

    [Fact]
    public void A_map_dashboard_can_be_pointed_at_another_map_but_a_grid_one_is_left_alone()
    {
        var store = Load("""{"dashboards":[{"id":"grid","widgets":[{"id":"a"}]},{"id":"map","customMapId":"gone"}]}""");
        var layout = new DashboardLayoutService(store);

        layout.SetDashboardCustomMap("map", " map2 ");
        layout.SetDashboardCustomMap("grid", "map2");

        Assert.Equal("map2", (string?)Save(store)["dashboards"]![1]!["customMapId"]);
        Assert.False(layout.Dashboards[0].IsCustomMap);
        Assert.Single(layout.Dashboards[0].Widgets);
    }

    [Fact]
    public void A_blank_map_id_is_written_as_a_version_1_grid_dashboard()
    {
        var json = JsonNode.Parse(DashboardFile.Write(new DashboardDefinition { Name = "Grid", CustomMapId = "  " }))!;

        Assert.Equal(1, (int)json["version"]!);
        Assert.Null(json["customMapId"]);
    }

    [Fact]
    public void Widgets_are_not_added_to_a_map_dashboard_but_a_port_graph_goes_to_a_grid_one()
    {
        var store = Load("""{"defaultDashboardId":"grid","dashboards":[{"id":"grid","widgets":[]},{"id":"map","customMapId":"map1"}]}""");
        var layout = new DashboardLayoutService(store);
        layout.Show("map");

        Assert.Throws<InvalidOperationException>(() => layout.AddWidget(DashboardWidgetTypes.Alerts, "Alerts"));
        Assert.Throws<InvalidOperationException>(() => layout.AddWidgets([new DashboardWidget()]));

        var graph = layout.AddPortGraph(12, "ge-0/0/1", "port_bits", "Uplink");

        Assert.Empty(layout.Current.Widgets);
        Assert.Equal(graph.Id, Assert.Single(store.Current.Dashboards.Single(d => d.Id == "grid").Widgets).Id);
    }

    [Fact]
    public void A_port_graph_with_only_map_dashboards_gets_a_new_grid_dashboard()
    {
        var store = Load("""{"dashboards":[{"id":"map","name":"Core","customMapId":"map1"}]}""");
        var layout = new DashboardLayoutService(store);

        layout.AddPortGraph(12, "ge-0/0/1", "port_bits", "Uplink");

        var grid = Assert.Single(layout.Dashboards, d => !d.IsCustomMap);
        Assert.Single(grid.Widgets);
        Assert.Equal(2, Save(store)["dashboards"]!.AsArray().Count);
    }

    [Fact]
    public void A_custom_map_widget_keeps_its_map_and_display_options()
    {
        var store = Load("""{"dashboards":[{"id":"one","widgets":[]}]}""");
        var layout = new DashboardLayoutService(store);
        var widget = layout.AddWidget(DashboardWidgetTypes.CustomMap, "Core");
        var changes = 0;
        layout.Changed += (_, _) => changes++;

        layout.SetCustomMap(widget.Id, " map1 ", autoFit: false, showLegend: false, showLabels: true);
        layout.SetCustomMap(widget.Id, "map1", autoFit: false, showLegend: false, showLabels: true);

        Assert.Equal(1, changes);
        Assert.True(DashboardWidgetTypes.IsKnown(DashboardWidgetTypes.CustomMap));
        var copy = layout.DuplicateWidget(widget.Id)!;
        Assert.Equal("map1", copy.CustomMapId);
        Assert.False(copy.CustomMapAutoFit);
        Assert.False(copy.CustomMapShowLegend);
        Assert.True(copy.CustomMapShowLabels);

        var read = DashboardFile.Read(DashboardFile.Write(layout.Current));
        Assert.Equal("map1", read.Widgets[0].CustomMapId);
        Assert.False(read.Widgets[0].CustomMapAutoFit);
    }

    [Fact]
    public void A_widget_saved_before_custom_maps_reads_with_the_custom_map_defaults()
    {
        var read = DashboardFile.Read("""{"format":"dashynms-dashboard","version":1,"widgets":[{"widgetType":"Alerts"}]}""");

        var widget = Assert.Single(read.Widgets);
        Assert.Null(widget.CustomMapId);
        Assert.True(widget.CustomMapAutoFit);
        Assert.True(widget.CustomMapShowLegend);
        Assert.True(widget.CustomMapShowLabels);
        Assert.Null(widget.Extra);
    }

    private SettingsStore Load(string json)
    {
        File.WriteAllText(SettingsFile, json);
        var store = new SettingsStore(NullLogger<SettingsStore>.Instance, SettingsFile);
        _ = store.Current;
        return store;
    }

    private JsonNode Save(SettingsStore store)
    {
        store.Save();
        return JsonNode.Parse(File.ReadAllText(SettingsFile))!;
    }
}
