using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Api;

/// <summary>
/// Device-wide graph endpoints (issue #14). LibreNMS's per-port and
/// per-sensor graph routes either 404 or 500 via the API token this app
/// authenticates with everywhere else (confirmed live, see issue #8's own
/// investigation) - only the device-wide graphs covered here are actually
/// reachable this way.
/// </summary>
public interface IGraphsApi
{
    /// <summary>GET /api/v0/devices/{id}/graphs - every device-wide graph type this device has.</summary>
    Task<IReadOnlyList<GraphType>> ListAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/devices/{id}/health - every health-category graph type
    /// this device has (processor, mempool, storage, temperature, voltage,
    /// ...). A distinct listing from <see cref="ListAsync"/> - confirmed
    /// live these are never included in the plain /graphs listing - but the
    /// graphs themselves render through the exact same
    /// /devices/{id}/{graphName} mechanism as <see cref="GetSvgAsync"/>
    /// already uses.
    /// </summary>
    Task<IReadOnlyList<GraphType>> ListHealthAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/devices/{id}/wireless - one graph per wireless sensor
    /// class the device has ("device_wireless_clients", ...), a third listing
    /// neither of the others includes (confirmed live). They render through
    /// the same /devices/{id}/{graphName} route as the rest. Descriptions
    /// are rewritten from LibreNMS's bare "Ap-count" to "Wireless: APs".
    /// </summary>
    Task<IReadOnlyList<GraphType>> ListWirelessAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/devices/{id}/{graphName} - the rendered graph, as the raw
    /// SVG LibreNMS returns (confirmed live: image/svg+xml, no cookie
    /// session needed, honours "from"/"width"/"height"). Callers apply their
    /// own theming (see Infrastructure.GraphSvgTheming) before display -
    /// this returns exactly what the server sent. Without
    /// <paramref name="legend"/> LibreNMS leaves out the legend rows under
    /// the graph ("legend=no"), for small graphs that show only the shape.
    /// </summary>
    Task<string> GetSvgAsync(
        int deviceId,
        string graphName,
        GraphTimeRange range,
        int width,
        int height,
        CancellationToken cancellationToken = default,
        bool legend = true);

    /// <summary>
    /// GET /api/v0/devices/{id}/ports/{ifName}/{graphType} - one port's graph
    /// ("port_bits" for traffic), as SVG. An ifName with a slash ("1/1/5",
    /// "Gi0/5") goes as %2F, which LibreNMS decodes (checked live). Without
    /// <paramref name="legend"/>, "legend=no" as for <see cref="GetSvgAsync"/>.
    /// </summary>
    Task<string> GetPortSvgAsync(
        int deviceId,
        string ifName,
        string graphType,
        GraphTimeRange range,
        int width,
        int height,
        CancellationToken cancellationToken = default,
        bool legend = true);

    /// <summary>
    /// GET /api/v0/devices/{id}/graphs/health/{graphName}/{sensorId} - one
    /// sensor's own graph (LibreNMS turns "device_temperature" into that
    /// sensor's "sensor_temperature"), its scale fitted to that sensor alone.
    /// </summary>
    Task<string> GetSensorSvgAsync(
        int deviceId,
        string graphName,
        int sensorId,
        GraphTimeRange range,
        int width,
        int height,
        CancellationToken cancellationToken = default,
        bool legend = true);

    /// <summary>
    /// True when <paramref name="target"/> can draw the preceding period on
    /// this server (#152), so a view offers the comparison only where it will
    /// appear. LibreNMS 26.12.0 and later draw it on traffic graphs, checked
    /// live; anywhere else, or before the server's version is known, it's
    /// false. An implementation that doesn't compare says false.
    /// </summary>
    bool SupportsComparison(GraphTarget target) => false;

    /// <summary>
    /// Renders <paramref name="request"/> through the route its target uses
    /// (#152). A <see cref="GraphComparison.PreviousPeriod"/> request that
    /// <see cref="SupportsComparison"/> allows resolves its range once and
    /// asks for that fixed interval with <c>previous=yes</c>; otherwise the
    /// graph renders as it always has, and <see cref="GraphImage.ComparedWith"/>
    /// is null. A denied graph throws a 403 like the other methods.
    /// </summary>
    async Task<GraphImage> GetImageAsync(GraphImageRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = request.Target;
        var svg = target.Kind switch
        {
            GraphTargetKind.Port => await GetPortSvgAsync(target.DeviceId, target.IfName!, target.GraphType, request.Range, request.Width, request.Height, cancellationToken, request.Legend).ConfigureAwait(false),
            GraphTargetKind.Sensor => await GetSensorSvgAsync(target.DeviceId, target.GraphType, target.SensorId!.Value, request.Range, request.Width, request.Height, cancellationToken, request.Legend).ConfigureAwait(false),
            GraphTargetKind.Ports => throw new NotSupportedException("This client doesn't draw several ports together."),
            _ => await GetSvgAsync(target.DeviceId, target.GraphType, request.Range, request.Width, request.Height, cancellationToken, request.Legend).ConfigureAwait(false),
        };
        return new GraphImage(request, svg, request.Range, null);
    }
}
