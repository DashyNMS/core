using System.Security.Cryptography;
using System.Text;
using DesktopNMS.Core.Api;

namespace DesktopNMS.Core.Models;

/// <summary>What a graph draws alongside its window (#152).</summary>
public enum GraphComparison
{
    /// <summary>The window alone.</summary>
    None,

    /// <summary>The interval of the same length just before the window, as LibreNMS's <c>previous=yes</c> draws it.</summary>
    PreviousPeriod,
}

/// <summary>Which of LibreNMS's graph routes a <see cref="GraphTarget"/> uses.</summary>
public enum GraphTargetKind
{
    /// <summary><c>/devices/{id}/{graph}</c>.</summary>
    Device,

    /// <summary><c>/devices/{id}/ports/{ifName}/{graph}</c>.</summary>
    Port,

    /// <summary><c>/devices/{id}/graphs/health/{graph}/{sensorId}</c>.</summary>
    Sensor,
}

/// <summary>
/// One graph to draw: a device's, one port's or one sensor's (#152). A value,
/// so a cache can tell two targets apart by comparing them.
/// </summary>
public sealed record GraphTarget
{
    private GraphTarget(GraphTargetKind kind, int deviceId, string graphType, string? ifName, int? sensorId)
    {
        ArgumentException.ThrowIfNullOrEmpty(graphType);
        Kind = kind;
        DeviceId = deviceId;
        GraphType = graphType;
        IfName = ifName;
        SensorId = sensorId;
    }

    public GraphTargetKind Kind { get; }

    public int DeviceId { get; }

    /// <summary>"device_bits", "port_bits", "device_temperature".</summary>
    public string GraphType { get; }

    /// <summary>The port's ifName as LibreNMS knows it, unencoded ("1/1/5"); only for <see cref="GraphTargetKind.Port"/>.</summary>
    public string? IfName { get; }

    /// <summary>Only for <see cref="GraphTargetKind.Sensor"/>.</summary>
    public int? SensorId { get; }

    public static GraphTarget Device(int deviceId, string graphName) => new(GraphTargetKind.Device, deviceId, graphName, null, null);

    public static GraphTarget Port(int deviceId, string ifName, string graphType)
    {
        ArgumentException.ThrowIfNullOrEmpty(ifName);
        return new(GraphTargetKind.Port, deviceId, graphType, ifName, null);
    }

    public static GraphTarget Sensor(int deviceId, string graphName, int sensorId) => new(GraphTargetKind.Sensor, deviceId, graphName, null, sensorId);
}

/// <summary>
/// Everything that changes a rendered graph except the connection: what,
/// when, how big, with or without its legend, and any comparison (#152).
/// Equal requests on one connection get the same image, so it's a cache key
/// with <see cref="GraphImageKey"/>. A preset <see cref="Range"/> follows
/// "now", so cache only fixed windows, or expire preset ones.
/// </summary>
public sealed record GraphImageRequest(
    GraphTarget Target,
    GraphTimeRange Range,
    int Width,
    int Height,
    bool Legend = true,
    GraphComparison Comparison = GraphComparison.None);

/// <summary>A rendered graph and what it shows (#152).</summary>
/// <param name="Request">What was asked for, so a reply that arrives after the view has moved on can be recognised and dropped.</param>
/// <param name="Svg">The SVG exactly as LibreNMS sent it.</param>
/// <param name="Window">The interval drawn: the request's range, or its resolved fixed interval when a comparison was drawn.</param>
/// <param name="ComparedWith">
/// The preceding interval drawn with it, or null when the graph has no
/// comparison - because none was asked for, or the server or graph type
/// can't draw one. Label a comparison only when this is set.
/// </param>
public sealed record GraphImage(GraphImageRequest Request, string Svg, GraphTimeRange Window, GraphTimeRange? ComparedWith);

/// <summary>
/// A graph cache key that also keeps connections apart (#152): a graph is the
/// same only on the same server for the same account, since a restricted
/// account gets a "No Authorization" image another can't be shown.
/// </summary>
/// <param name="Connection">The server's web root and a short fingerprint of the token, never the token itself.</param>
public sealed record GraphImageKey(string Connection, GraphImageRequest Request)
{
    public static GraphImageKey For(LibreNmsConnection connection, GraphImageRequest request)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(request);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(connection.ApiToken)), 0, 8);
        return new(connection.WebRoot.AbsoluteUri + "#" + fingerprint, request);
    }
}
