using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Configuration;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Sensors;
using Microsoft.Extensions.Logging;

namespace DesktopNMS.Core.Services;

/// <summary>Outcome of one sensor polling cycle.</summary>
public sealed class SensorPollResult
{
    public required bool Succeeded { get; init; }

    public required IReadOnlyList<Sensor> Sensors { get; init; }

    public required DateTimeOffset CompletedAt { get; init; }

    public string? ErrorMessage { get; init; }

    /// <summary>LibreNMS refused the token the sensors (403) - see <see cref="LibreNmsApiException.IsPermissionDenied"/>.</summary>
    public bool IsPermissionDenied { get; init; }

    /// <summary>
    /// When these readings were taken, retained across failed refreshes. Null
    /// when there are none to show: before the first successful read, and from
    /// a refusal (403) until the next one.
    /// </summary>
    public DateTimeOffset? ObservedAt { get; init; }

    public bool IsTimeout { get; init; }

    public static SensorPollResult Failed(string message, bool isPermissionDenied = false) => new()
    {
        Succeeded = false,
        Sensors = Array.Empty<Sensor>(),
        CompletedAt = DateTimeOffset.Now,
        ErrorMessage = message,
        IsPermissionDenied = isPermissionDenied,
    };
}

/// <summary>
/// Polls every sensor across the fleet (<c>/resources/sensors</c>) on a
/// timer, shared by the Health tab and the Dashboard's Sensors widgets so
/// the two do not each run their own independent poll of the same data.
/// Mirrors <see cref="AlertMonitor"/>: lazily started by whichever consumer
/// shows first (see <see cref="Start"/>, safe to call repeatedly), running in
/// the background rather than on a UI timer so a slow server cannot freeze
/// the window.
/// </summary>
public sealed class SensorMonitor : IDisposable
{
    private readonly ILibreNmsClient _client;
    private readonly IConnectionState _session;
    private readonly ISettingsStore _settings;
    private readonly IDeviceCache _devices;
    private readonly AlertMonitor _alertMonitor;
    private readonly ILogger<SensorMonitor> _logger;
    private readonly IAppActivity _activity;
    private readonly SensorDefinitionStore? _definitions;
    private DateTimeOffset _lastPolled = DateTimeOffset.MinValue;
    private IReadOnlyList<Sensor> _lastGood = Array.Empty<Sensor>();
    private DateTimeOffset? _lastGoodAt;
    private LibreNmsConnection? _lastConnection;

    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _pollGate = new(1, 1);

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool _disposed;

    public SensorMonitor(
        ILibreNmsClient client,
        IConnectionState session,
        ISettingsStore settings,
        IDeviceCache devices,
        AlertMonitor alertMonitor,
        IAppActivity activity,
        ILogger<SensorMonitor> logger)
        : this(client, session, settings, devices, alertMonitor, activity, logger, null)
    {
    }

    public SensorMonitor(
        ILibreNmsClient client,
        IConnectionState session,
        ISettingsStore settings,
        IDeviceCache devices,
        AlertMonitor alertMonitor,
        IAppActivity activity,
        ILogger<SensorMonitor> logger,
        SensorDefinitionStore? definitions)
    {
        _client = client;
        _session = session;
        _settings = settings;
        _devices = devices;
        _alertMonitor = alertMonitor;
        _logger = logger;
        _activity = activity;
        _definitions = definitions;
        if (_definitions is not null) _definitions.Changed += OnDefinitionsChanged;
        _activity.Changed += OnActivityChanged;
    }

    /// <summary>
    /// The seconds between polls: the setting, or <see cref="AppActivityPolling.BackgroundSlowdown"/>
    /// times it while no window is on screen (#52) - nothing is showing this
    /// data then, and the alert poller still keeps notifications current.
    /// </summary>
    private int CurrentIntervalSeconds => _settings.Current.PollIntervalSeconds * (_activity.IsInBackground ? AppActivityPolling.BackgroundSlowdown : 1);

    // Back on screen: catch up straight away if the last poll is older than
    // the normal interval, rather than waiting out a slowed one.
    private void OnActivityChanged(object? sender, EventArgs e)
    {
        _logger.LogDebug("SensorMonitor {Mode}", _activity.IsInBackground ? "slowed - nothing on screen" : "back to full rate");
        if (!_activity.IsInBackground && DateTimeOffset.UtcNow - _lastPolled > TimeSpan.FromSeconds(_settings.Current.PollIntervalSeconds))
        {
            RequestRefresh();
        }
    }

    /// <summary>Raised on a background thread when a poll starts, so the UI can show a busy indicator.</summary>
    public event EventHandler? PollStarted;

    /// <summary>Raised on a background thread after every polling cycle.</summary>
    public event EventHandler<SensorPollResult>? Polled;

    public bool IsRunning => _loop is { IsCompleted: false };

    /// <summary>
    /// Seconds until this monitor's next aligned tick (see <see cref="PollAlignment"/>),
    /// for a consumer's own countdown display to start from the true
    /// remaining time rather than a full interval.
    /// </summary>
    public int SecondsUntilNextPoll()
        => PollAlignment.GetSecondsRemaining(_alertMonitor.StartedAt, _settings.Current.PollIntervalSeconds);

    public void Start()
    {
        if (IsRunning)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loop = Task.Run(() => RunAsync(token), CancellationToken.None);

        _logger.LogInformation(
            "Sensor monitor started; polling every {Interval}s",
            _settings.Current.PollIntervalSeconds);
    }

    /// <summary>Asks the loop to poll immediately rather than waiting for the timer.</summary>
    public void RequestRefresh()
    {
        try
        {
            if (_wake.CurrentCount == 0)
            {
                _wake.Release();
            }
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
            // Refresh requested while shutting down.
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await PollOnceAsync(cancellationToken).ConfigureAwait(false);
            _lastPolled = DateTimeOffset.UtcNow;

            // Aligned to AlertMonitor's schedule rather than a plain fixed
            // interval, so this tab's countdown reaches zero at the same
            // moment as every other tab's, regardless of when this monitor
            // itself was started.
            var wait = PollAlignment.GetAlignedWait(_alertMonitor.StartedAt, CurrentIntervalSeconds);

            try
            {
                await _wake.WaitAsync(wait, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    internal async Task PollOnceAsync(CancellationToken cancellationToken)
    {
        if (!_session.IsConnected)
        {
            return;
        }

        // A manual refresh landing on top of a timer tick must not double-fetch.
        if (!await _pollGate.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var connection = _client.Connection;
            if (!ReferenceEquals(connection, _lastConnection))
            {
                ForgetReadings();
                _lastConnection = connection;
            }

            PollStarted?.Invoke(this, EventArgs.Empty);

            var sensors = await _client.Sensors.ListAsync(cancellationToken).ConfigureAwait(false);

            // Device names for consumers' lists come from here, not from the
            // sensor rows, so refresh before publishing the result. This never
            // throws, and pre-warming it here means every consumer's own
            // handler can stay a plain synchronous update.
            await _devices
                .EnsureCurrentAsync(GetDistinctDeviceIds(sensors), cancellationToken)
                .ConfigureAwait(false);

            if (_definitions is not null)
                await _definitions.ApplyWithDevicesAsync(sensors, id => _devices.Get(id), cancellationToken).ConfigureAwait(false);

            _logger.LogDebug("Polled {Count} sensors", sensors.Count);

            // A sign-out or server switch while the request was in flight
            // mustn't publish another connection's readings.
            if (!ReferenceEquals(connection, _client.Connection)) return;
            _lastGood = sensors;
            _lastGoodAt = DateTimeOffset.Now;

            Polled?.Invoke(this, new SensorPollResult
            {
                Succeeded = true,
                Sensors = sensors,
                CompletedAt = _lastGoodAt.Value,
                ObservedAt = _lastGoodAt,
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        catch (LibreNmsApiException ex)
        {
            _logger.LogWarning(ex, "Sensor poll failed");

            // The account may no longer see these, so nothing later may bring
            // them back until LibreNMS allows a read again (#182).
            if (ex.IsPermissionDenied) ForgetReadings();
            Polled?.Invoke(this, Failure(ex.ToUserMessage(), ex.IsPermissionDenied, ex.IsTimeout));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Sensor poll failed unexpectedly");
            Polled?.Invoke(this, Failure(ex.Message));
        }
        finally
        {
            _pollGate.Release();
        }
    }

    private static IEnumerable<int> GetDistinctDeviceIds(IReadOnlyList<Sensor> sensors)
        => sensors.Select(s => s.DeviceId).Distinct();

    private void OnDefinitionsChanged(object? sender, EventArgs e) => _ = RefreshDefinitionsAsync();

    internal async Task RefreshDefinitionsAsync()
    {
        if (_disposed || _definitions is null) return;
        try
        {
            await _pollGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed || !_session.IsConnected || !ReferenceEquals(_lastConnection, _client.Connection) || _lastGoodAt is null) return;
                await _definitions.ApplyWithDevicesAsync(_lastGood, id => _devices.Get(id)).ConfigureAwait(false);
                if (_disposed || !ReferenceEquals(_lastConnection, _client.Connection)) return;
                Polled?.Invoke(this, new SensorPollResult { Succeeded = true, Sensors = _lastGood, CompletedAt = DateTimeOffset.Now, ObservedAt = _lastGoodAt });
            }
            finally { _pollGate.Release(); }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
        {
            // Shutdown can race a queued presentation refresh.
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not refresh sensor definition presentation"); }
    }

    private void ForgetReadings()
    {
        _lastGood = Array.Empty<Sensor>();
        _lastGoodAt = null;
    }

    private SensorPollResult Failure(string message, bool refused = false, bool timedOut = false)
    {
        var keep = ReferenceEquals(_lastConnection, _client.Connection);
        return new SensorPollResult
        {
            Succeeded = false,
            Sensors = keep ? _lastGood : Array.Empty<Sensor>(),
            CompletedAt = DateTimeOffset.Now,
            ObservedAt = keep ? _lastGoodAt : null,
            ErrorMessage = message,
            IsPermissionDenied = refused,
            IsTimeout = timedOut,
        };
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_definitions is not null) _definitions.Changed -= OnDefinitionsChanged;

        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _cts?.Dispose();
        _wake.Dispose();
        _pollGate.Dispose();
    }
}
