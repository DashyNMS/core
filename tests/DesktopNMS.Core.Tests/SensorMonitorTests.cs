using System.Net;
using System.Reflection;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Sensors;
using DesktopNMS.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DesktopNMS.Core.Tests;

public sealed class SensorMonitorTests
{
    [Fact]
    public async Task A_slow_poll_skips_overlapping_refreshes_and_retains_readings_on_timeout()
    {
        var connection = new LibreNmsConnection(new Uri("https://nms.example.net/"), "example-token");
        var pending = new TaskCompletionSource<IReadOnlyList<Sensor>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Func<Task<IReadOnlyList<Sensor>>> load = () => pending.Task;
        var api = Proxy<ISensorsApi>((_, _) => { calls++; return load(); });
        var client = Proxy<ILibreNmsClient>((method, _) => method.Name == "get_Connection" ? connection : api);
        var session = Proxy<IConnectionState>((_, _) => true);
        var devices = Proxy<IDeviceCache>((_, _) => Task.CompletedTask);
        var activity = Proxy<IAppActivity>((method, _) => method.Name == "get_IsInBackground" ? false : null);
        using var monitor = new SensorMonitor(client, session, null!, devices, null!, activity, NullLogger<SensorMonitor>.Instance);
        var results = new List<SensorPollResult>();
        monitor.Polled += (_, result) => results.Add(result);

        var first = monitor.PollOnceAsync(CancellationToken.None);
        await monitor.PollOnceAsync(CancellationToken.None);
        Assert.Equal(1, calls);
        Assert.Empty(results);
        pending.SetResult(new[] { new Sensor { SensorId = 1, DeviceId = 1 } });
        await first;
        var good = Assert.Single(results);
        Assert.True(good.Succeeded);
        Assert.NotNull(good.ObservedAt);

        load = () => Task.FromException<IReadOnlyList<Sensor>>(new LibreNmsApiException("Too slow") { IsTimeout = true });
        await monitor.PollOnceAsync(CancellationToken.None);
        var failed = results.Last();
        Assert.False(failed.Succeeded);
        Assert.True(failed.IsTimeout);
        Assert.Same(good.Sensors, failed.Sensors);
        Assert.Equal(good.ObservedAt, failed.ObservedAt);

        connection = new LibreNmsConnection(new Uri("https://other.example.net/"), "other-token");
        await monitor.PollOnceAsync(CancellationToken.None);
        Assert.Empty(results.Last().Sensors);
        Assert.Null(results.Last().ObservedAt);
    }

    [Fact]
    public async Task A_timeout_after_a_refusal_does_not_bring_back_the_refused_readings()
    {
        using var refused = await RefusedMonitor.CreateAsync();

        refused.Load = () => Task.FromException<IReadOnlyList<Sensor>>(new LibreNmsApiException("Too slow") { IsTimeout = true });
        await refused.Monitor.PollOnceAsync(CancellationToken.None);

        Assert.Equal(3, refused.Results.Count);
        var timedOut = refused.Results[^1];
        Assert.False(timedOut.Succeeded);
        Assert.True(timedOut.IsTimeout);
        Assert.Empty(timedOut.Sensors);
        Assert.Null(timedOut.ObservedAt);
    }

    [Fact]
    public async Task A_presentation_refresh_after_a_refusal_publishes_nothing_until_a_read_succeeds()
    {
        using var refused = await RefusedMonitor.CreateAsync();

        await refused.Monitor.RefreshDefinitionsAsync();
        Assert.Equal(2, refused.Results.Count);

        refused.Load = RefusedMonitor.Readings;
        await refused.Monitor.PollOnceAsync(CancellationToken.None);
        await refused.Monitor.RefreshDefinitionsAsync();

        Assert.Equal(4, refused.Results.Count);
        Assert.All(refused.Results.Skip(2), result => Assert.True(result.Succeeded));
        Assert.Same(refused.Results[2].Sensors, refused.Results[3].Sensors);
        Assert.Equal(refused.Results[2].ObservedAt, refused.Results[3].ObservedAt);
    }

    /// <summary>A monitor whose first poll succeeded and whose second LibreNMS refused, on one connection.</summary>
    private sealed class RefusedMonitor : IDisposable
    {
        // Never configured, so it stays off and touches neither disk nor network.
        private readonly SensorDefinitionStore _definitions = new(new(
            Path.Combine(Path.GetTempPath(), "dashynms-sensor-monitor-tests", "settings.json"),
            Path.Combine(Path.GetTempPath(), "dashynms-sensor-monitor-tests", "definitions")));

        private RefusedMonitor()
        {
            var connection = new LibreNmsConnection(new Uri("https://nms.example.net/"), "example-token");
            var api = Proxy<ISensorsApi>((_, _) => Load());
            Monitor = new SensorMonitor(
                Proxy<ILibreNmsClient>((method, _) => method.Name == "get_Connection" ? connection : api),
                Proxy<IConnectionState>((_, _) => true),
                null!,
                Proxy<IDeviceCache>((method, _) => method.ReturnType == typeof(Task) ? Task.CompletedTask : null),
                null!,
                Proxy<IAppActivity>((method, _) => method.Name == "get_IsInBackground" ? false : null),
                NullLogger<SensorMonitor>.Instance,
                _definitions);
            Monitor.Polled += (_, result) => Results.Add(result);
        }

        public SensorMonitor Monitor { get; }

        public List<SensorPollResult> Results { get; } = [];

        public Func<Task<IReadOnlyList<Sensor>>> Load { get; set; } = Readings;

        public static Task<IReadOnlyList<Sensor>> Readings()
            => Task.FromResult<IReadOnlyList<Sensor>>(new[] { new Sensor { SensorId = 1, DeviceId = 1 } });

        public static async Task<RefusedMonitor> CreateAsync()
        {
            var refused = new RefusedMonitor();
            await refused.Monitor.PollOnceAsync(CancellationToken.None);
            Assert.True(Assert.Single(refused.Results).Succeeded);

            refused.Load = () => Task.FromException<IReadOnlyList<Sensor>>(new LibreNmsApiException("Refused", HttpStatusCode.Forbidden));
            await refused.Monitor.PollOnceAsync(CancellationToken.None);
            Assert.Equal(2, refused.Results.Count);
            Assert.True(refused.Results[1].IsPermissionDenied);
            Assert.Empty(refused.Results[1].Sensors);
            Assert.Null(refused.Results[1].ObservedAt);
            return refused;
        }

        public void Dispose()
        {
            Monitor.Dispose();
            _definitions.Dispose();
        }
    }

    public class Stub : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Handler = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args);
    }

    private static T Proxy<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var proxy = DispatchProxy.Create<T, Stub>();
        ((Stub)(object)proxy).Handler = handler;
        return proxy;
    }
}
