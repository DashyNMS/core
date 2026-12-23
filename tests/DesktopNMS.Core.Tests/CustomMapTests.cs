using DesktopNMS.Core.CustomMaps;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DesktopNMS.Core.Tests;

public sealed class CustomMapStoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "dashynms-maps-" + Guid.NewGuid().ToString("N"));
    private readonly CustomMapStore _store;

    public CustomMapStoreTests()
    {
        _store = new CustomMapStore(_folder, NullLogger<CustomMapStore>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private static CustomMapDocument SampleMap(string name = "Core network")
    {
        var map = new CustomMapDocument { Name = name, MenuGroup = "Sites" };
        var a = new CustomMapNode { Label = "sw1", DeviceId = 12, X = 100, Y = 100 };
        var b = new CustomMapNode { Label = "sw2", DeviceId = 13, X = 400, Y = 100 };
        map.Nodes.AddRange(new[] { a, b });
        map.Edges.Add(new CustomMapEdge { Node1Id = a.Id, Node2Id = b.Id, PortId = 991, MidX = 250, MidY = 100 });
        return map;
    }

    [Fact]
    public void Saved_maps_round_trip_as_one_map_file_each()
    {
        var map = SampleMap();
        _store.Save(map);

        Assert.True(File.Exists(Path.Combine(_folder, map.Id + ".map")));

        var loaded = _store.Load(map.Id)!;
        Assert.Equal("Core network", loaded.Name);
        Assert.Equal(2, loaded.Nodes.Count);
        Assert.Equal(991, loaded.Edges[0].PortId);
        Assert.Equal(12, loaded.Nodes[0].DeviceId);
    }

    [Fact]
    public void List_is_grouped_by_menu_group_then_name()
    {
        _store.Save(new CustomMapDocument { Name = "Zeta", MenuGroup = "B" });
        _store.Save(new CustomMapDocument { Name = "Alpha", MenuGroup = "B" });
        _store.Save(new CustomMapDocument { Name = "Beta", MenuGroup = "A" });

        Assert.Equal(new[] { "Beta", "Alpha", "Zeta" }, _store.List().Select(m => m.Name));
    }

    [Fact]
    public void Export_then_import_makes_a_separate_copy_without_overwriting()
    {
        var map = SampleMap();
        _store.Save(map);
        var exported = Path.Combine(_folder, "..", Guid.NewGuid().ToString("N") + ".map");

        try
        {
            _store.Export(map.Id, exported);
            var imported = _store.Import(exported);

            Assert.NotEqual(map.Id, imported.Id);
            Assert.Equal("Core network (imported)", imported.Name);
            Assert.Equal(2, _store.List().Count);
            Assert.Equal("Core network", _store.Load(map.Id)!.Name);
        }
        finally
        {
            File.Delete(exported);
        }
    }

    [Fact]
    public void Importing_something_that_isnt_a_map_is_refused()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".map");
        File.WriteAllText(path, "this is not json");

        try
        {
            Assert.Throws<CustomMapFormatException>(() => _store.Import(path));
            Assert.Empty(_store.List());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_map_from_a_newer_app_version_is_refused()
    {
        var json = CustomMapSerializer.Serialize(new CustomMapDocument { FormatVersion = CustomMapDocument.CurrentFormatVersion + 1 });

        var ex = Assert.Throws<CustomMapFormatException>(() => CustomMapSerializer.Deserialize(json));
        Assert.Contains("newer version", ex.Message);
    }

    [Fact]
    public void An_unsafe_id_in_an_imported_file_is_replaced()
    {
        var map = SampleMap();
        map.Id = "..\\..\\evil";
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".map");
        File.WriteAllText(path, CustomMapSerializer.Serialize(map));

        try
        {
            var imported = _store.Import(path);

            Assert.True(imported.Id.All(char.IsAsciiLetterOrDigit));
            Assert.True(File.Exists(Path.Combine(_folder, imported.Id + ".map")));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Links_to_missing_nodes_are_dropped_when_read()
    {
        var map = SampleMap();
        map.Edges.Add(new CustomMapEdge { Node1Id = map.Nodes[0].Id, Node2Id = "gone" });

        var read = CustomMapSerializer.Deserialize(CustomMapSerializer.Serialize(map));

        Assert.Single(read.Edges);
    }

    [Fact]
    public void Unused_embedded_images_are_pruned_on_save()
    {
        var map = SampleMap();
        map.Images["used"] = new CustomMapImage { Data = "AAAA" };
        map.Images["orphan"] = new CustomMapImage { Data = "BBBB" };
        map.Images["default"] = new CustomMapImage { Data = "CCCC" };
        map.NodeDefaults.ImageId = "default"; // new nodes start with it, so it stays before any use it
        map.Nodes[0].Style = CustomMapNodeStyles.Image;
        map.Nodes[0].ImageId = "used";

        _store.Save(map);

        Assert.Equal(new[] { "used", "default" }, _store.Load(map.Id)!.Images.Keys);
    }

    [Fact]
    public void A_map_saved_before_status_colouring_loads_with_device_nodes_in_status_colours()
    {
        // Synthetic .map written before core#166: no colouring or text alignment.
        const string legacy = """
            {
              "formatVersion": 1,
              "id": "legacymap",
              "name": "Legacy",
              "nodes": [
                { "id": "a", "label": "sw1", "deviceId": 12, "backgroundColour": "#112233" },
                { "id": "b", "label": "Internet", "backgroundColour": "#445566" },
                { "id": "c", "label": "Site B", "linkedMapId": "other" }
              ],
              "edges": [ { "id": "e", "node1Id": "a", "node2Id": "b", "portId": 991 } ]
            }
            """;

        var map = CustomMapSerializer.Deserialize(legacy);

        Assert.Equal(CustomMapNodeColouring.Status, map.NodeColouring);
        Assert.True(map.UsesStatusColours(map.Nodes[0]));
        Assert.False(map.UsesStatusColours(map.Nodes[1]));
        Assert.True(map.UsesStatusColours(map.Nodes[2]));
        Assert.Equal("#112233", map.Nodes[0].BackgroundColour);
        Assert.Equal(CustomMapTextAlign.Horizontal, Assert.Single(map.Edges).TextAlign);
    }

    [Fact]
    public void Custom_colouring_opts_out_per_node_or_for_the_whole_map()
    {
        var map = SampleMap();
        map.Nodes[0].Colouring = CustomMapNodeColouring.Custom;

        Assert.False(map.UsesStatusColours(map.Nodes[0]));
        Assert.True(map.UsesStatusColours(map.Nodes[1]));

        map.NodeColouring = CustomMapNodeColouring.Custom;
        Assert.False(map.UsesStatusColours(map.Nodes[1]));
    }

    [Fact]
    public void Colouring_text_alignment_and_circular_images_round_trip_through_save_clone_and_export()
    {
        var map = SampleMap();
        map.NodeColouring = CustomMapNodeColouring.Custom;
        map.Nodes[0].Colouring = CustomMapNodeColouring.Custom;
        map.Nodes[1].Style = CustomMapNodeStyles.ImageCircle;
        map.Nodes[1].ImageId = "logo";
        map.Images["logo"] = new CustomMapImage { Data = "AAAA" };
        map.Edges[0].TextAlign = CustomMapTextAlign.Bottom;
        map.EdgeDefaults.TextAlign = CustomMapTextAlign.Top;
        _store.Save(map);

        var loaded = _store.Load(map.Id)!;
        var clone = loaded.Clone();
        var exported = Path.Combine(_folder, "exported.map");
        _store.Export(map.Id, exported);
        var imported = _store.Import(exported);

        foreach (var copy in new[] { loaded, clone, imported })
        {
            Assert.Equal(CustomMapNodeColouring.Custom, copy.NodeColouring);
            Assert.Equal(CustomMapNodeColouring.Custom, copy.Nodes[0].Colouring);
            Assert.Equal(CustomMapNodeColouring.Status, copy.Nodes[1].Colouring);
            Assert.Equal(CustomMapNodeStyles.ImageCircle, copy.Nodes[1].Style);
            Assert.Equal(new[] { "logo" }, copy.Images.Keys);
            Assert.Equal(CustomMapTextAlign.Bottom, copy.Edges[0].TextAlign);
            Assert.Equal(CustomMapTextAlign.Top, copy.EdgeDefaults.TextAlign);
        }

        Assert.Contains("\"textAlign\": \"Bottom\"", File.ReadAllText(Path.Combine(_folder, map.Id + ".map")));
    }

    [Fact]
    public void New_nodes_and_links_from_defaults_keep_colouring_and_text_alignment()
    {
        var node = new CustomMapNode { Colouring = CustomMapNodeColouring.Custom }.CopyStyle();
        var edge = new CustomMapEdge { TextAlign = CustomMapTextAlign.Middle }.CopyStyle();

        Assert.Equal(CustomMapNodeColouring.Custom, node.Colouring);
        Assert.Equal(CustomMapTextAlign.Middle, edge.TextAlign);
        Assert.True(CustomMapNodeStyles.UsesImage(CustomMapNodeStyles.ImageCircle));
        Assert.Contains(CustomMapNodeStyles.All, s => s.Value == CustomMapNodeStyles.ImageCircle);
    }

    [Fact]
    public void A_map_saved_before_link_routes_keeps_its_midpoint_and_map_wide_arrows()
    {
        // Synthetic .map written before core#160: no waypoints, routing or arrows.
        const string legacy = """
            {
              "formatVersion": 1,
              "id": "legacymap",
              "name": "Legacy",
              "reverseArrows": true,
              "nodes": [ { "id": "a", "x": 0, "y": 0 }, { "id": "b", "x": 100, "y": 0 } ],
              "edges": [ { "id": "e", "node1Id": "a", "node2Id": "b", "midX": 50, "midY": 40 } ]
            }
            """;

        var map = CustomMapSerializer.Deserialize(legacy);
        var edge = Assert.Single(map.Edges);

        Assert.Equal((50, 40), (edge.MidX, edge.MidY));
        Assert.Empty(edge.Waypoints);
        Assert.Equal(CustomMapRouting.Direct, edge.Routing);
        Assert.Equal(CustomMapArrows.MapDefault, edge.Arrows);
        Assert.Equal(CustomMapArrows.Outwards, map.ArrowsOf(edge));

        map.ReverseArrows = false;
        Assert.Equal(CustomMapArrows.Inwards, map.ArrowsOf(edge));

        // Saving it again leaves it readable by the version that wrote it.
        Assert.Contains("\"formatVersion\": 1,", CustomMapSerializer.Serialize(map));
    }

    [Fact]
    public void Link_routes_and_arrows_round_trip_through_save_clone_and_export()
    {
        var map = SampleMap();
        map.Edges[0].Waypoints.AddRange([new(150, 40), new(300.5, -20), new(150, 40)]);
        map.Edges[0].Routing = CustomMapRouting.RightAngles;
        map.Edges[0].Arrows = CustomMapArrows.None;
        map.EdgeDefaults.Arrows = CustomMapArrows.Outwards;
        _store.Save(map);

        var loaded = _store.Load(map.Id)!;
        var clone = loaded.Clone();
        var exported = Path.Combine(_folder, "exported.map");
        _store.Export(map.Id, exported);
        var imported = _store.Import(exported);

        foreach (var copy in new[] { loaded, clone, imported })
        {
            Assert.Equal([new(150, 40), new(300.5, -20), new(150, 40)], copy.Edges[0].Waypoints);
            Assert.Equal((250, 100), (copy.Edges[0].MidX, copy.Edges[0].MidY));
            Assert.Equal(CustomMapRouting.RightAngles, copy.Edges[0].Routing);
            Assert.Equal(CustomMapArrows.None, copy.ArrowsOf(copy.Edges[0]));
            Assert.Equal(CustomMapArrows.Outwards, copy.EdgeDefaults.Arrows);
        }

        // The clone is its own: editing its bends leaves the original's alone.
        clone.Edges[0].Waypoints.Clear();
        Assert.Equal(3, loaded.Edges[0].Waypoints.Count);
    }

    public static TheoryData<Action<CustomMapDocument>> RouteAndArrowChanges => new()
    {
        map => map.Edges[0].Waypoints.Add(new(1, 2)),
        map => map.Edges[0].Routing = CustomMapRouting.RightAngles,
        map => map.Edges[0].Arrows = CustomMapArrows.None,
        map => map.EdgeDefaults.Routing = CustomMapRouting.RightAngles,
    };

    [Theory]
    [MemberData(nameof(RouteAndArrowChanges))]
    public void Only_a_map_that_uses_routes_or_arrows_is_closed_to_older_versions(Action<CustomMapDocument> change)
    {
        var map = SampleMap();
        CustomMapSerializer.Serialize(map);
        Assert.Equal(1, map.FormatVersion);

        // Version 1 readers refuse anything above 1, so they can't drop it on save.
        change(map);
        Assert.Equal(2, CustomMapSerializer.Deserialize(CustomMapSerializer.Serialize(map)).FormatVersion);
    }

    [Fact]
    public void Resetting_a_route_straightens_the_link_keeps_its_arrows_and_reopens_the_file_to_older_versions()
    {
        var map = SampleMap();
        var edge = map.Edges[0];
        edge.Waypoints.Add(new(10, 20));
        edge.Routing = CustomMapRouting.RightAngles;
        (edge.MidX, edge.MidY) = (7, 9);
        CustomMapSerializer.Serialize(map);
        Assert.Equal(2, map.FormatVersion);

        edge.ResetRoute(map.Nodes[0], map.Nodes[1]);
        Assert.Empty(edge.Waypoints);
        Assert.Equal(CustomMapRouting.Direct, edge.Routing);
        Assert.Equal((250, 100), (edge.MidX, edge.MidY));
        CustomMapSerializer.Serialize(map);
        Assert.Equal(1, map.FormatVersion);

        edge.Arrows = CustomMapArrows.None;
        edge.ResetRoute(map.Nodes[0], map.Nodes[1]);
        Assert.Equal(CustomMapArrows.None, edge.Arrows);
    }

    [Theory]
    [InlineData("""{ "x": 1e999, "y": 0 }""")]
    [InlineData("""{ "x": 0, "y": -2000000 }""")]
    [InlineData("""{ "x": 5 }""")]
    [InlineData("""{ "x": "left", "y": 0 }""")]
    [InlineData("null")]
    public void A_bend_without_a_real_position_is_refused(string waypoint)
    {
        var json = $$"""
            {
              "formatVersion": 2, "id": "damaged", "name": "Damaged",
              "nodes": [ { "id": "a" }, { "id": "b" } ],
              "edges": [ { "id": "e", "node1Id": "a", "node2Id": "b", "waypoints": [ {{waypoint}} ] } ]
            }
            """;

        Assert.Throws<CustomMapFormatException>(() => CustomMapSerializer.Deserialize(json));
    }

    [Fact]
    public void A_map_with_an_invalid_position_is_not_saved_over_the_good_one()
    {
        var map = SampleMap();
        _store.Save(map);
        map.Edges[0].Waypoints.Add(new(double.NaN, 0));

        map.Images["unused"] = new CustomMapImage { Data = "AAAA" };

        Assert.Throws<CustomMapFormatException>(() => _store.Save(map));
        Assert.Empty(_store.Load(map.Id)!.Edges[0].Waypoints);
        Assert.Contains("unused", map.Images.Keys); // refused before anything was tidied away

        map.Edges[0].Waypoints.Clear();
        map.NodeDefaults.X = double.PositiveInfinity;
        Assert.Throws<CustomMapFormatException>(() => CustomMapSerializer.Serialize(map));
    }

    [Fact]
    public void A_null_bend_list_reads_as_none_and_new_links_take_the_look_but_not_the_bends()
    {
        var read = CustomMapSerializer.Deserialize("""
            { "id": "m", "nodes": [ { "id": "a" }, { "id": "b" } ], "edges": [ { "node1Id": "a", "node2Id": "b", "waypoints": null } ] }
            """);
        Assert.Empty(read.Edges[0].Waypoints);

        var edge = new CustomMapEdge { Routing = CustomMapRouting.RightAngles, Arrows = CustomMapArrows.Outwards, Waypoints = [new(1, 2)] }.CopyStyle();
        Assert.Equal(CustomMapRouting.RightAngles, edge.Routing);
        Assert.Equal(CustomMapArrows.Outwards, edge.Arrows);
        Assert.Empty(edge.Waypoints);
    }

    [Fact]
    public void Deleting_removes_the_file()
    {
        var map = SampleMap();
        _store.Save(map);

        _store.Delete(map.Id);

        Assert.Null(_store.Load(map.Id));
        Assert.Empty(_store.List());
    }
}

public class LinkUtilisationTests
{
    [Theory]
    [InlineData(0, "#00ff00")]
    // 5.1 * 50 is 254.999... in floating point, which LibreNMS's own
    // parseInt truncates to 254 - so its 50% is #fffe00, not #ffff00.
    [InlineData(50, "#fffe00")]
    [InlineData(100, "#ff0000")]
    [InlineData(200, "#ff00ff")]
    [InlineData(-1, "#000000")]
    public void Gradient_matches_librenms(double percent, string expected)
    {
        Assert.Equal(expected, LinkUtilisation.GradientColour(percent), ignoreCase: true);
    }

    [Fact]
    public void Percent_is_minus_one_without_a_speed()
    {
        Assert.Equal(-1, LinkUtilisation.Percent(500, 0));
        Assert.Equal(-1, LinkUtilisation.Percent(500, null));
        Assert.Equal(50, LinkUtilisation.Percent(500_000_000, 1_000_000_000));
    }

    [Fact]
    public void Fixed_colours_use_the_highest_step_at_or_below()
    {
        var colours = new Dictionary<string, string> { ["0"] = "#00AA00", ["60"] = "#AAAA00", ["90"] = "#AA0000", ["-1"] = "#111111" };

        Assert.Equal("#00AA00", LinkUtilisation.Colour(59.9, colours));
        Assert.Equal("#AAAA00", LinkUtilisation.Colour(60, colours));
        Assert.Equal("#AA0000", LinkUtilisation.Colour(150, colours));
        Assert.Equal("#111111", LinkUtilisation.Colour(-1, colours));
    }

    [Theory]
    [InlineData(100_000L, 1.0)]
    [InlineData(1_000_000_000L, 2.5)]
    [InlineData(10_000_000_000L, 3.0)]
    public void Width_grows_with_speed_like_librenms(long speed, double width)
    {
        Assert.Equal(width, LinkUtilisation.Width(speed));
    }

    [Fact]
    public void Rates_are_formatted_with_units()
    {
        Assert.Equal("1.25 Gbps", LinkUtilisation.Rate(1_250_000_000));
        Assert.Equal("800 bps", LinkUtilisation.Rate(800));
    }

    [Fact]
    public void Default_legend_samples_the_gradient_to_150_percent()
    {
        var rows = LinkUtilisation.LegendRows(new CustomMapLegend { Steps = 7 });

        Assert.Equal("Unknown", rows[0].Label);
        Assert.Equal(8, rows.Count);
        Assert.Equal("150%", rows[^1].Label.Trim());
    }
}
