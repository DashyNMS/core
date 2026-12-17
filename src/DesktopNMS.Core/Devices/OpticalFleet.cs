using DesktopNMS.Core.Configuration;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Services;

namespace DesktopNMS.Core.Devices;

/// <summary>One optical power reading on the fleet's at-risk list (#158).</summary>
/// <param name="Severity">From the same rules as the Health tab: the sensor's own limits, falling back to the app's dBm thresholds. Unknown for no reading or a no-light sentinel.</param>
/// <param name="Headroom">
/// How far, in dBm, the reading is inside the nearest warning limit (the
/// critical one when there's no warning one) - negative once past it. Null
/// without a usable reading or any limit, so neither sorts as "safe".
/// </param>
/// <param name="Lane">See <see cref="TransceiverReading.Lane"/>.</param>
/// <param name="UsesSensorLimits">
/// At least one bound came from the sensor's own LibreNMS limits; false when
/// it has none (or the app overrides them) and only the app's dBm thresholds
/// judge it - worth saying, since those are one fleet-wide guess.
/// </param>
public sealed record OpticalReading(Sensor Sensor, AlertSeverity Severity, double? Headroom, int? Lane, bool UsesSensorLimits);

/// <summary>The fleet's optical power readings, worst first, and how much of the fleet they cover.</summary>
/// <param name="Readings">Critical, then warning, then the rest; within each, least headroom first, and readings without a limit or a value last.</param>
/// <param name="ObservedAt">When the cached readings were taken.</param>
/// <param name="IsStale">The last refresh failed: any readings are from before it, and none at all may only mean none were kept, not a fleet without optics.</param>
/// <param name="IsPermissionDenied">This account may not read sensors at all, so there's nothing to show rather than nothing wrong.</param>
public sealed record OpticalFleetSummary(
    IReadOnlyList<OpticalReading> Readings,
    DateTimeOffset? ObservedAt,
    bool IsStale,
    bool IsPermissionDenied)
{
    public static OpticalFleetSummary None { get; } = new(Array.Empty<OpticalReading>(), null, false, false);

    public int Critical => Readings.Count(r => r.Severity == AlertSeverity.Critical);

    public int Warning => Readings.Count(r => r.Severity == AlertSeverity.Warning);

    /// <summary>Readings with no value, or a value the app treats as no light (see <see cref="DbmThresholdSettings.IgnoreAtOrBelow"/>).</summary>
    public int NoData => Readings.Count(r => r.Severity == AlertSeverity.Unknown);

    /// <summary>Readings judged only by the app's thresholds, without limits of their own.</summary>
    public int WithoutSensorLimits => Readings.Count(r => !r.UsesSensorLimits);

    /// <summary>How many devices the readings come from.</summary>
    public int Devices => Readings.Select(r => r.Sensor.DeviceId).Distinct().Count();
}

/// <summary>
/// The at-risk optics list (#158) from the sensor cache <see cref="SensorMonitor"/>
/// already keeps - one fleet-wide request LibreNMS limits to what the account
/// may see - with no per-device transceiver requests. Each reading carries
/// its device and ENTITY-MIB index, which is enough to open the device on that
/// module; <see cref="TransceiverModules"/> does the full join there.
/// </summary>
public static class OpticalFleet
{
    /// <summary>Every dBm reading in <paramref name="poll"/>, ranked by risk.</summary>
    public static OpticalFleetSummary Summarise(SensorPollResult poll, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(poll);
        ArgumentNullException.ThrowIfNull(settings);

        if (poll.IsPermissionDenied)
        {
            return OpticalFleetSummary.None with { IsPermissionDenied = true };
        }

        var readings = Rank(poll.Sensors.Where(s => s is not null && s.IsDbm).Select(s => Evaluate(s, settings)));
        return new OpticalFleetSummary(readings, poll.ObservedAt, IsStale: !poll.Succeeded, IsPermissionDenied: false);
    }

    /// <summary>One reading's severity and headroom under the Health tab's dBm rules.</summary>
    public static OpticalReading Evaluate(Sensor sensor, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(sensor);
        ArgumentNullException.ThrowIfNull(settings);

        var evaluator = (HybridThresholdEvaluator)SensorCategoryRegistry.Resolve("dbm")!.Thresholds(settings, sensor);
        var severity = sensor.StateDefinition?.Severity ?? ((IThresholdEvaluator)evaluator).Evaluate(sensor.Current);
        var headroom = sensor.HasReading && severity != AlertSeverity.Unknown ? Headroom(sensor.Current!.Value, evaluator.Bounds) : null;
        var own = !settings.OverrideSensorLimitsWithAppThresholds
                  && (sensor.LimitLow is not null || sensor.LimitLowWarn is not null || sensor.LimitHighWarn is not null || sensor.LimitHigh is not null);
        return new OpticalReading(sensor, severity, headroom, TransceiverModules.LaneOf(sensor), own);
    }

    /// <summary>Critical, warning, OK, then no data; least headroom first within each.</summary>
    public static IReadOnlyList<OpticalReading> Rank(IEnumerable<OpticalReading> readings)
    {
        ArgumentNullException.ThrowIfNull(readings);

        return readings
            .OrderBy(r => r.Severity switch
            {
                AlertSeverity.Critical => 0,
                AlertSeverity.Warning => 1,
                AlertSeverity.Ok => 2,
                _ => 3,
            })
            .ThenBy(r => r.Headroom is null ? 1 : 0)
            .ThenBy(r => r.Headroom ?? 0)
            .ThenBy(r => r.Sensor.DeviceId)
            .ThenBy(r => r.Sensor.SensorId)
            .ToList();
    }

    private static double? Headroom(double value, ThresholdBounds bounds)
    {
        var low = bounds.LowWarning ?? bounds.LowCritical;
        var high = bounds.HighWarning ?? bounds.HighCritical;
        return (low, high) switch
        {
            ({ } l, { } h) => Math.Min(value - l, h - value),
            ({ } l, null) => value - l,
            (null, { } h) => h - value,
            _ => null,
        };
    }
}
