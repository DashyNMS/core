using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace DesktopNMS.Core.CustomMaps;

/// <summary>
/// A custom map - a hand-drawn diagram of devices and links, mirroring
/// LibreNMS's own Custom Maps (its custom_maps / custom_map_nodes /
/// custom_map_edges tables, same options and defaults). Stored as one
/// self-contained ".map" JSON file per map (see <see cref="CustomMapStore"/>),
/// with any images embedded, so the file alone can be exported and
/// imported. Devices and ports are referenced by LibreNMS id only, so a
/// map is tied to the server it was drawn against.
/// </summary>
public sealed class CustomMapDocument
{
    /// <summary>Bumped if the file format changes incompatibly - an older app refuses a newer file rather than misreading it.</summary>
    public const int CurrentFormatVersion = 2;

    /// <summary>The first version that knows about link routes and per-link arrows (core#160).</summary>
    private const int LinkRoutesFormatVersion = 2;

    /// <summary>
    /// The format the file is written in. <see cref="CustomMapSerializer.Serialize"/>
    /// sets it to <see cref="RequiredFormatVersion"/>, so it needn't be kept up to date by hand.
    /// </summary>
    public int FormatVersion { get; set; } = 1;

    /// <summary>
    /// The oldest format that holds everything on this map. A map that uses
    /// link routes or per-link arrows needs version 2, which an older app
    /// refuses to open: it would otherwise drop them silently on its next
    /// save. Any other map stays at version 1, so older apps still open it.
    /// </summary>
    [JsonIgnore]
    public int RequiredFormatVersion => Edges.Append(EdgeDefaults).Any(e => e.HasRouteOrArrows) ? LinkRoutesFormatVersion : 1;

    /// <summary>Stable identity, also the file name - see <see cref="CustomMapStore"/>.</summary>
    public string Id { get; set; } = NewId();

    public string Name { get; set; } = "New map";

    /// <summary>Maps with the same group are listed together - LibreNMS's menu_group.</summary>
    public string? MenuGroup { get; set; }

    /// <summary>The drawing area, in map pixels - LibreNMS's width/height (default 1800 × 800).</summary>
    public int Width { get; set; } = 1800;

    public int Height { get; set; } = 800;

    /// <summary>Grid that nodes snap to while being dragged, in map pixels; 0 turns snapping off - LibreNMS's node_align.</summary>
    public int NodeAlign { get; set; } = 10;

    /// <summary>Arrows point from the middle of a link out to each end, instead of from each end in.</summary>
    public bool ReverseArrows { get; set; }

    /// <summary>Gap, in map pixels, left between the two halves of a link at its midpoint.</summary>
    public int EdgeSeparation { get; set; } = 10;

    /// <summary>
    /// <see cref="CustomMapNodeColouring.Custom"/> keeps every node in its own
    /// colours, for a map whose colours carry their own meaning; the default
    /// lets each device-linked node show its device's live status (core#166).
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public CustomMapNodeColouring NodeColouring { get; set; }

    public CustomMapBackground Background { get; set; } = new();

    public CustomMapLegend Legend { get; set; } = new();

    /// <summary>Settings a newly added node starts with - LibreNMS's newnodeconfig.</summary>
    public CustomMapNode NodeDefaults { get; set; } = CustomMapNode.CreateDefault();

    /// <summary>Settings a newly added link starts with - LibreNMS's newedgeconfig.</summary>
    public CustomMapEdge EdgeDefaults { get; set; } = CustomMapEdge.CreateDefault();

    public List<CustomMapNode> Nodes { get; set; } = new();

    public List<CustomMapEdge> Edges { get; set; } = new();

    /// <summary>Images the map uses (background, node images), embedded so the file is self-contained. Keyed by an id nodes/background refer to.</summary>
    public Dictionary<string, CustomMapImage> Images { get; set; } = new();

    public DateTimeOffset Modified { get; set; } = DateTimeOffset.Now;

    public static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// Whether <paramref name="node"/> is drawn in live status colours rather
    /// than its own: only a node linked to a device or another map has a
    /// status, and either the map or the node can opt out.
    /// </summary>
    public bool UsesStatusColours(CustomMapNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return NodeColouring == CustomMapNodeColouring.Status
            && node.Colouring == CustomMapNodeColouring.Status
            && (node.DeviceId is not null || node.LinkedMapId is not null);
    }

    /// <summary>
    /// Which way <paramref name="edge"/>'s arrows point: its own choice, or
    /// the map's (<see cref="ReverseArrows"/>). Never <see cref="CustomMapArrows.MapDefault"/>.
    /// </summary>
    public CustomMapArrows ArrowsOf(CustomMapEdge edge)
    {
        ArgumentNullException.ThrowIfNull(edge);
        return edge.Arrows != CustomMapArrows.MapDefault ? edge.Arrows
            : ReverseArrows ? CustomMapArrows.Outwards
            : CustomMapArrows.Inwards;
    }

    /// <summary>A deep copy - the editor works on one, so Cancel can simply throw it away.</summary>
    public CustomMapDocument Clone() => CustomMapSerializer.Deserialize(CustomMapSerializer.Serialize(this));

    /// <summary>Removes images nothing refers to any more, so replaced images don't bloat the file forever.</summary>
    public void PruneImages()
    {
        var used = Nodes.Select(n => n.ImageId).Append(NodeDefaults.ImageId).Append(Background.ImageId).Where(id => id is not null).ToHashSet();
        foreach (var id in Images.Keys.Where(k => !used.Contains(k)).ToList())
        {
            Images.Remove(id);
        }
    }
}

/// <summary>How a node linked to a device or another map is coloured.</summary>
public enum CustomMapNodeColouring
{
    /// <summary>By live status - up, down, maintenance, warning or disabled. Unlinked nodes have no status and keep their own colours.</summary>
    Status,

    /// <summary>Always in the node's own background, border and text colours.</summary>
    Custom,
}

public enum CustomMapBackgroundType
{
    None,
    Colour,
    Image,

    /// <summary>A geographic map (web map tiles) centred on <see cref="CustomMapBackground.Latitude"/>/<see cref="CustomMapBackground.Longitude"/> - LibreNMS's "map" background.</summary>
    Map,
}

public sealed class CustomMapBackground
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public CustomMapBackgroundType Type { get; set; }

    public string Colour { get; set; } = "#FFFFFF";

    /// <summary>Key into <see cref="CustomMapDocument.Images"/> when <see cref="Type"/> is Image.</summary>
    public string? ImageId { get; set; }

    public double Latitude { get; set; } = 51.48;

    public double Longitude { get; set; }

    public int Zoom { get; set; } = 10;
}

/// <summary>The link-utilisation legend - LibreNMS's legend_x/y/steps/font_size/hide_invalid/hide_overspeed/colours.</summary>
public sealed class CustomMapLegend
{
    /// <summary>Map position of the legend's top-left corner; a negative X hides it (as in LibreNMS).</summary>
    public int X { get; set; } = -1;

    public int Y { get; set; } = -1;

    /// <summary>How many percentage steps the default (gradient) legend shows.</summary>
    public int Steps { get; set; } = 7;

    public int FontSize { get; set; } = 14;

    /// <summary>Leave out the "Unknown" row (links with no speed/port data).</summary>
    public bool HideInvalid { get; set; }

    /// <summary>Scale the legend to 100% rather than 150% (don't show overspeed).</summary>
    public bool HideOverspeed { get; set; }

    /// <summary>
    /// Optional fixed colour steps, keyed by percentage ("0", "50", ...),
    /// plus "-1" for unknown and "-2" for down - LibreNMS's legend_colours.
    /// Null uses the smooth green→yellow→red→purple gradient instead.
    /// </summary>
    public Dictionary<string, string>? Colours { get; set; }

    public bool IsVisible => X >= 0;
}

/// <summary>
/// LibreNMS's node styles (custom_map.node_type), including the device
/// image ones - drawn here with a generic device symbol, as the app has no
/// copy of LibreNMS's OS images.
/// </summary>
public static class CustomMapNodeStyles
{
    public const string Box = "box";
    public const string Circle = "circle";
    public const string Database = "database";
    public const string Ellipse = "ellipse";
    public const string Text = "text";
    public const string DeviceImage = "device_image";
    public const string DeviceImageCircle = "device_image_circle";
    public const string Diamond = "diamond";
    public const string Dot = "dot";
    public const string Star = "star";
    public const string Triangle = "triangle";
    public const string TriangleInverted = "triangle_inverted";
    public const string Hexagon = "hexagon";
    public const string Square = "square";
    public const string Icon = "icon";

    /// <summary>A node drawn with one of the map's embedded images.</summary>
    public const string Image = "image";

    /// <summary>An embedded image cropped to a circle - vis.js's circularImage.</summary>
    public const string ImageCircle = "image_circle";

    public static IReadOnlyList<(string Value, string Label)> All { get; } = new[]
    {
        (Box, "Box"),
        (Circle, "Circle"),
        (Database, "Database"),
        (Ellipse, "Ellipse"),
        (Text, "Text"),
        (DeviceImage, "Device image"),
        (DeviceImageCircle, "Device image (circular)"),
        (Diamond, "Diamond"),
        (Dot, "Dot"),
        (Star, "Star"),
        (Triangle, "Triangle"),
        (TriangleInverted, "Triangle inverted"),
        (Hexagon, "Hexagon"),
        (Square, "Square"),
        (Icon, "Icon"),
        (Image, "Image"),
        (ImageCircle, "Image (circular)"),
    };

    /// <summary>Styles drawn with one of the map's embedded images, so <see cref="CustomMapNode.ImageId"/> applies.</summary>
    public static bool UsesImage(string style) => style is Image or ImageCircle;

    /// <summary>Shapes whose label sits inside them (like vis.js) rather than below.</summary>
    public static bool HasLabelInside(string style) => style is Box or Circle or Database or Ellipse or Text;
}

public sealed class CustomMapNode
{
    public string Id { get; set; } = CustomMapDocument.NewId();

    public string Label { get; set; } = string.Empty;

    /// <summary>The LibreNMS device this node represents - colours it by that device's state, and opens it on double-click.</summary>
    public int? DeviceId { get; set; }

    /// <summary>Another custom map this node links to - shown as down if anything on that map is down, and opens it on double-click.</summary>
    public string? LinkedMapId { get; set; }

    public string Style { get; set; } = CustomMapNodeStyles.Box;

    /// <summary>
    /// The Icon style's symbol: a name such as "router", or the Segoe Fluent
    /// Icons code (e.g. "E774") that maps saved before 2.1.0 hold. Kept as
    /// written, so an app that doesn't know it can still save the map unharmed.
    /// </summary>
    public string? Icon { get; set; }

    /// <summary>Key into <see cref="CustomMapDocument.Images"/> for the Image style.</summary>
    public string? ImageId { get; set; }

    public int Size { get; set; } = 25;

    public int BorderWidth { get; set; } = 1;

    public string TextFace { get; set; } = "arial";

    public int TextSize { get; set; } = 14;

    public string TextColour { get; set; } = "#343434";

    public string BackgroundColour { get; set; } = "#D2E5FF";

    public string BorderColour { get; set; } = "#2B7CE9";

    /// <summary>Set to <see cref="CustomMapNodeColouring.Custom"/> to keep this node in its own colours even while linked - see <see cref="CustomMapDocument.UsesStatusColours"/>.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public CustomMapNodeColouring Colouring { get; set; }

    public double X { get; set; }

    public double Y { get; set; }

    /// <summary>LibreNMS's out-of-the-box node settings.</summary>
    public static CustomMapNode CreateDefault() => new();

    /// <summary>A fresh node (new id, no device/link, no position) with this one's look - for "new node from defaults".</summary>
    public CustomMapNode CopyStyle() => new()
    {
        Style = Style,
        Icon = Icon,
        ImageId = ImageId,
        Size = Size,
        BorderWidth = BorderWidth,
        TextFace = TextFace,
        TextSize = TextSize,
        TextColour = TextColour,
        BackgroundColour = BackgroundColour,
        BorderColour = BorderColour,
        Colouring = Colouring,
    };
}

/// <summary>Where a link's label sits relative to its line - vis.js's font.align, as LibreNMS offers it.</summary>
public enum CustomMapTextAlign
{
    /// <summary>Level, centred on the line.</summary>
    Horizontal,

    /// <summary>Along the line, above it.</summary>
    Top,

    /// <summary>Along the line, on it.</summary>
    Middle,

    /// <summary>Along the line, below it.</summary>
    Bottom,
}

public enum CustomMapLineStyle
{
    Solid,
    Dashed,
    Dotted,
}

/// <summary>How a link gets from one point on its route to the next (core#160).</summary>
public enum CustomMapRouting
{
    /// <summary>Straight from point to point.</summary>
    Direct,

    /// <summary>Along horizontal and vertical lines only, turning corners as needed.</summary>
    RightAngles,
}

/// <summary>Which way a link's two arrows point (core#160).</summary>
public enum CustomMapArrows
{
    /// <summary>As the map says - <see cref="CustomMapDocument.ReverseArrows"/>.</summary>
    MapDefault,

    /// <summary>From each end in to where the halves meet.</summary>
    Inwards,

    /// <summary>From where the halves meet out to each end.</summary>
    Outwards,

    /// <summary>No arrowheads.</summary>
    None,
}

/// <summary>A place on the map, in map pixels. Both coordinates are required, so a file that leaves one out is refused rather than read as 0.</summary>
public sealed record CustomMapPoint
{
    [SetsRequiredMembers]
    public CustomMapPoint(double x, double y) => (X, Y) = (x, y);

    [JsonConstructor]
    public CustomMapPoint()
    {
    }

    public required double X { get; init; }

    public required double Y { get; init; }
}

/// <summary>
/// A link between two nodes. Drawn, like LibreNMS's, as two halves: with a
/// port set, each half is coloured by that direction's utilisation (see
/// <see cref="LinkUtilisation"/>). The halves meet at a movable midpoint
/// (<see cref="MidX"/>, <see cref="MidY"/>), or halfway along the route once
/// the link has <see cref="Waypoints"/>.
/// </summary>
public sealed class CustomMapEdge
{
    public string Id { get; set; } = CustomMapDocument.NewId();

    public string Node1Id { get; set; } = string.Empty;

    public string Node2Id { get; set; } = string.Empty;

    /// <summary>The port whose traffic colours this link; null for a plain line.</summary>
    public int? PortId { get; set; }

    /// <summary>Swap which half shows in and which shows out - for a port on the far end of the link.</summary>
    public bool Reverse { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public CustomMapLineStyle LineStyle { get; set; }

    public bool ShowPercent { get; set; } = true;

    public bool ShowBps { get; set; }

    public string Label { get; set; } = string.Empty;

    /// <summary>A fixed line width; null sizes it by link speed, as LibreNMS does.</summary>
    public double? FixedWidth { get; set; }

    public string TextFace { get; set; } = "arial";

    public int TextSize { get; set; } = 12;

    public string TextColour { get; set; } = "#343434";

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public CustomMapTextAlign TextAlign { get; set; }

    /// <summary>
    /// The bends the link passes through, in order from node 1 to node 2.
    /// Empty for a link with only its midpoint, as every link was before
    /// core#160; with any, the midpoint isn't drawn or passed through.
    /// </summary>
    public List<CustomMapPoint> Waypoints { get; set; } = new();

    [JsonConverter(typeof(JsonStringEnumConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public CustomMapRouting Routing { get; set; }

    /// <summary>This link's own arrows, or the map's by default - read it through <see cref="CustomMapDocument.ArrowsOf"/>.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public CustomMapArrows Arrows { get; set; }

    /// <summary>Holds something a version 1 reader would lose - see <see cref="CustomMapDocument.RequiredFormatVersion"/>.</summary>
    internal bool HasRouteOrArrows => Waypoints.Count > 0 || Routing != CustomMapRouting.Direct || Arrows != CustomMapArrows.MapDefault;

    /// <summary>The midpoint the two halves meet at - dragged in the editor; "recentred" puts it back halfway.</summary>
    public double MidX { get; set; }

    public double MidY { get; set; }

    public static CustomMapEdge CreateDefault() => new();

    /// <summary>
    /// Back to a straight line between its two nodes: no bends, no right
    /// angles and the midpoint halfway. Arrows are a matter of style, so they stay.
    /// </summary>
    public void ResetRoute(CustomMapNode node1, CustomMapNode node2)
    {
        ArgumentNullException.ThrowIfNull(node1);
        ArgumentNullException.ThrowIfNull(node2);
        Waypoints.Clear();
        Routing = CustomMapRouting.Direct;
        MidX = double.Lerp(node1.X, node2.X, 0.5);
        MidY = double.Lerp(node1.Y, node2.Y, 0.5);
    }

    /// <summary>A fresh link with this one's look, for "new link from defaults" - not its ends, port, midpoint or bends, which belong to one place on the map.</summary>
    public CustomMapEdge CopyStyle() => new()
    {
        LineStyle = LineStyle,
        ShowPercent = ShowPercent,
        ShowBps = ShowBps,
        FixedWidth = FixedWidth,
        TextFace = TextFace,
        TextSize = TextSize,
        TextColour = TextColour,
        TextAlign = TextAlign,
        Routing = Routing,
        Arrows = Arrows,
    };
}

/// <summary>An image embedded in a map file.</summary>
public sealed class CustomMapImage
{
    /// <summary>e.g. "image/png".</summary>
    public string MimeType { get; set; } = "image/png";

    /// <summary>The image bytes, base64.</summary>
    public string Data { get; set; } = string.Empty;
}
