using System.Net;
using System.Text.Json;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Models;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>Explicit windows and the preceding period through LibreNMS API v0 (#152), against synthetic traffic.</summary>
public class GraphImageTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 9, 30, 30, TimeSpan.Zero);

    // A cut-down LibreNMS 26.12 port traffic graph drawn with previous=yes.
    private const string Traffic = """
        <svg xmlns="http://www.w3.org/2000/svg" width="681" height="339" viewBox="0 0 681 339">
        <path fill="none" stroke-width="1.25" stroke="rgb(37.647059%, 52.941176%, 12.54902%)" stroke-opacity="1" d="M 51 200 L 60 190 "/>
        <path fill="none" stroke-width="1.25" stroke="rgb(20%, 20%, 0%)" stroke-opacity="1" d="M 51 205 L 60 195 "/>
        </svg>
        """;

    private const string Denied = """<svg><foreignObject><xhtml:div>No Authorization</xhtml:div></foreignObject></svg>""";

    private static GraphImageRequest Week(GraphTarget target, GraphComparison comparison = GraphComparison.PreviousPeriod)
        => new(target, GraphTimeRange.Between(new DateTimeOffset(2026, 10, 8, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 10, 15, 0, 0, 0, TimeSpan.Zero)), 600, 200, Comparison: comparison);

    [Fact]
    public async Task A_supported_comparison_asks_for_the_window_and_draws_the_equal_interval_before_it()
    {
        var server = new GraphServer("26.12.0");
        var request = Week(GraphTarget.Port(7, "1/1/5", "port_bits"));

        var image = await new GraphsApi(server, new FixedTime(Now)).GetImageAsync(request);

        // 8 to 15 October 2026, in Unix seconds, and the port's slash kept encoded.
        Assert.Equal("devices/7/ports/1%2F1%2F5/port_bits?from=1791417600&width=600&height=200&to=1792022400&previous=yes", Assert.Single(server.Requests));
        Assert.Same(request, image.Request);
        Assert.Equal(Traffic, image.Svg);
        Assert.Equal(request.Range, image.Window);
        Assert.Equal(GraphTimeRange.Between(new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 10, 8, 0, 0, 0, TimeSpan.Zero)), image.ComparedWith);
        Assert.Equal(image.Window.Duration, image.ComparedWith!.Duration);
        Assert.Equal(image.Window.Start, image.ComparedWith.End);
    }

    [Fact]
    public async Task A_preset_compared_is_resolved_once_so_the_image_and_its_label_agree()
    {
        var server = new GraphServer("26.12.1");

        var image = await new GraphsApi(server, new FixedTime(Now)).GetImageAsync(
            new GraphImageRequest(GraphTarget.Device(7, "device_bits"), GraphTimeRange.LastDay, 600, 200, Legend: false, Comparison: GraphComparison.PreviousPeriod));

        Assert.Equal(GraphTimeRange.LastDay.Resolve(Now), image.Window);
        Assert.Equal(GraphTimeRange.LastDay.Preceding(Now), image.ComparedWith);
        Assert.Equal($"devices/7/device_bits?from={Now.ToUnixTimeSeconds() - 86400}&width=600&height=200&to={Now.ToUnixTimeSeconds()}&legend=no&previous=yes", Assert.Single(server.Requests));
    }

    [Theory]
    [InlineData("26.11.0", "port_bits")]
    [InlineData(null, "port_bits")]
    [InlineData("26.12.0", "port_upkts")]
    [InlineData("26.12.0", "port_errors")]
    public async Task Elsewhere_the_graph_renders_as_before_and_claims_no_comparison(string? version, string graphType)
    {
        var server = new GraphServer(version);
        var target = GraphTarget.Port(7, "Gi0/5", graphType);
        var api = new GraphsApi(server, new FixedTime(Now));

        var image = await api.GetImageAsync(new GraphImageRequest(target, GraphTimeRange.LastWeek, 300, 100, Comparison: GraphComparison.PreviousPeriod));

        Assert.False(api.SupportsComparison(target));
        Assert.Null(image.ComparedWith);
        Assert.Equal(GraphTimeRange.LastWeek, image.Window);
        Assert.Equal($"devices/7/ports/Gi0%2F5/{graphType}?from=-1week&width=300&height=100", Assert.Single(server.Requests));
    }

    [Fact]
    public void Sensor_graphs_never_compare()
    {
        var api = new GraphsApi(new GraphServer("26.12.0"));

        Assert.False(api.SupportsComparison(GraphTarget.Sensor(7, "device_temperature", 12)));
        Assert.True(api.SupportsComparison(GraphTarget.Device(7, "device_bits")));
        Assert.True(api.SupportsComparison(GraphTarget.Port(7, "eth0", "port_bits")));
    }

    [Fact]
    public async Task A_denied_comparison_is_denied_not_broken()
    {
        var server = new GraphServer("26.12.0", Denied);

        var ex = await Assert.ThrowsAsync<LibreNmsApiException>(() => new GraphsApi(server, new FixedTime(Now)).GetImageAsync(Week(GraphTarget.Device(7, "device_bits"))));

        Assert.True(ex.IsPermissionDenied);
        Assert.EndsWith("&previous=yes", Assert.Single(server.Requests));
    }

    [Fact]
    public async Task The_existing_methods_ask_for_the_same_parameters()
    {
        var server = new GraphServer("26.12.0");
        var api = new GraphsApi(server);
        var range = GraphTimeRange.Between(new DateTimeOffset(2026, 10, 8, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 10, 15, 0, 0, 0, TimeSpan.Zero));

        await api.GetSvgAsync(7, "device_bits", GraphTimeRange.LastDay, 600, 240);
        await api.GetPortSvgAsync(7, "1/1/5", "port_bits", range, 600, 240, legend: false);
        await api.GetSensorSvgAsync(7, "device_temperature", 12, GraphTimeRange.LastHour, 300, 100);

        Assert.Equal(
            [
                "devices/7/device_bits?from=-1day&width=600&height=240",
                "devices/7/ports/1%2F1%2F5/port_bits?from=1791417600&width=600&height=240&to=1792022400&legend=no",
                "devices/7/graphs/health/device_temperature/12?from=-1hour&width=300&height=100",
            ],
            server.Requests);
    }

    [Fact]
    public async Task An_api_of_an_apps_own_renders_through_its_old_methods_without_a_comparison()
    {
        IGraphsApi wrapper = new OldGraphs();

        var image = await wrapper.GetImageAsync(Week(GraphTarget.Port(7, "1/1/5", "port_bits")));

        Assert.Equal("port 1/1/5 port_bits", image.Svg);
        Assert.Null(image.ComparedWith);
        Assert.False(wrapper.SupportsComparison(GraphTarget.Device(7, "device_bits")));
    }

    [Fact]
    public async Task Replies_carry_their_request_so_a_late_one_can_be_dropped()
    {
        var server = new GraphServer("26.12.0");
        var api = new GraphsApi(server, new FixedTime(Now));
        var first = Week(GraphTarget.Device(7, "device_bits"));
        var current = first with { Range = first.Range.Step(-1, Now) };

        var late = await api.GetImageAsync(first);

        Assert.NotEqual(current, late.Request);
        Assert.Equal(current, (await api.GetImageAsync(current)).Request);
    }

    [Fact]
    public void Cache_keys_keep_comparison_connection_target_size_and_window_apart()
    {
        var connection = new LibreNmsConnection(new Uri("https://nms.example.net/"), "token-one");
        var request = Week(GraphTarget.Port(7, "1/1/5", "port_bits"));
        var key = GraphImageKey.For(connection, request);

        Assert.Equal(key, GraphImageKey.For(new LibreNmsConnection(new Uri("https://nms.example.net/"), "token-one"), Week(GraphTarget.Port(7, "1/1/5", "port_bits"))));
        Assert.DoesNotContain("token-one", key.Connection, StringComparison.Ordinal);

        GraphImageKey[] others =
        [
            GraphImageKey.For(connection, request with { Comparison = GraphComparison.None }),
            GraphImageKey.For(new LibreNmsConnection(new Uri("https://nms.example.net/"), "token-two"), request),
            GraphImageKey.For(new LibreNmsConnection(new Uri("https://other.example.net/"), "token-one"), request),
            GraphImageKey.For(connection, request with { Target = GraphTarget.Port(7, "1/1/6", "port_bits") }),
            GraphImageKey.For(connection, request with { Target = GraphTarget.Device(7, "port_bits") }),
            GraphImageKey.For(connection, request with { Width = 601 }),
            GraphImageKey.For(connection, request with { Legend = false }),
            GraphImageKey.For(connection, request with { Range = request.Range.Step(-1, Now) }),
        ];
        Assert.All(others, other => Assert.NotEqual(key, other));
        Assert.Equal(others.Length + 1, others.Append(key).Distinct().Count());
    }

    [Fact]
    public async Task The_same_ports_in_any_order_are_one_graph()
    {
        var target = GraphTarget.Ports([205, 101, 205, 7]);
        Assert.Equal(target, GraphTarget.Ports([7, 101, 205]));
        Assert.NotEqual(target, GraphTarget.Ports([7, 101]));
        Assert.Throws<ArgumentException>(() => GraphTarget.Ports([]));

        var server = new GraphServer("26.12.2");
        var image = await new GraphsApi(server).GetImageAsync(new GraphImageRequest(target, GraphTimeRange.Between(DateTimeOffset.FromUnixTimeSeconds(1000000), DateTimeOffset.FromUnixTimeSeconds(1086400)), 600, 200, Legend: false));

        Assert.Equal("portgroups/multiport/bits/7,101,205?from=1000000&width=600&height=200&to=1086400&legend=no", Assert.Single(server.Requests));
        Assert.Null(image.ComparedWith);
    }

    [Fact]
    public async Task A_clients_own_graphs_say_they_cant_draw_ports_together()
        => await Assert.ThrowsAsync<NotSupportedException>(() => ((IGraphsApi)new OldGraphs()).GetImageAsync(new GraphImageRequest(GraphTarget.Ports([1]), GraphTimeRange.LastDay, 600, 200)));

    private sealed class GraphServer(string? version, string svg = Traffic) : ILibreNmsTransport
    {
        public List<string> Requests { get; } = new();

        public LibreNmsConnection? Connection { get; } = new(new Uri("https://nms.example.net/"), "token");

        public ApiPermissions Permissions { get; } = Learn(version);

        ApiPermissions? ILibreNmsTransport.Permissions => Permissions;

        public Task<JsonDocument> SendAsync(HttpMethod method, string relativeUrl, object? body = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<T>> GetCollectionAsync<T>(string relativeUrl, string collectionProperty, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<string> SendRawAsync(string relativeUrl, CancellationToken cancellationToken = default)
        {
            Requests.Add(relativeUrl);
            return Task.FromResult(svg);
        }

        private static ApiPermissions Learn(string? version)
        {
            var permissions = new ApiPermissions();
            permissions.NoteServerVersion(Alerting.LibreNmsVersion.Parse(version));
            return permissions;
        }
    }

    /// <summary>An IGraphsApi written before #152, like Mobile's connection-bound one.</summary>
    private sealed class OldGraphs : IGraphsApi
    {
        public Task<IReadOnlyList<GraphType>> ListAsync(int deviceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<GraphType>> ListHealthAsync(int deviceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<GraphType>> ListWirelessAsync(int deviceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<string> GetSvgAsync(int deviceId, string graphName, GraphTimeRange range, int width, int height, CancellationToken cancellationToken = default, bool legend = true)
            => Task.FromResult($"device {graphName}");

        public Task<string> GetPortSvgAsync(int deviceId, string ifName, string graphType, GraphTimeRange range, int width, int height, CancellationToken cancellationToken = default, bool legend = true)
            => Task.FromResult($"port {ifName} {graphType}");

        public Task<string> GetSensorSvgAsync(int deviceId, string graphName, int sensorId, GraphTimeRange range, int width, int height, CancellationToken cancellationToken = default, bool legend = true)
            => Task.FromResult($"sensor {sensorId}");
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
