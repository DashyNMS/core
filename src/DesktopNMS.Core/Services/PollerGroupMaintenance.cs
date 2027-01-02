using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Serialization;
using DesktopNMS.Core.Alerting;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Configuration;
using DesktopNMS.Core.Models;
using Microsoft.Extensions.Logging;

namespace DesktopNMS.Core.Services;

/// <summary>What putting a poller group into maintenance would affect, to show before asking.</summary>
/// <param name="Devices">The group's devices, without disabled ones: LibreNMS neither polls nor alerts on those.</param>
/// <param name="UnacknowledgedAlerts">Their open alerts nobody has acknowledged, or null when alerts couldn't be read.</param>
public sealed record PollerGroupPreview(IReadOnlyList<Device> Devices, int? UnacknowledgedAlerts);

/// <summary>A device LibreNMS wouldn't put into maintenance, and why.</summary>
public sealed record PollerGroupDeviceFailure(int DeviceId, string Name, string Reason);

/// <summary>An alert acknowledged for a poller group, and the note it was given, which tells it from one a person acknowledged.</summary>
public sealed record PollerGroupAcknowledgement(AlertKey Alert, string Note);

/// <summary>A poller group that was put into maintenance from here. Saved as it is, so a restart carries on.</summary>
public sealed record PollerGroupMaintenanceRun
{
    /// <summary>The LibreNMS address it was started on. Another server's groups and alerts have the same ids.</summary>
    public required string Server { get; init; }

    public required int GroupId { get; init; }

    public required string GroupName { get; init; }

    /// <summary>When the windows end. LibreNMS's API can't end one sooner.</summary>
    public required DateTimeOffset EndsAt { get; init; }

    /// <summary>What was asked for, to ask again for devices that failed.</summary>
    public required DeviceMaintenanceRequest Request { get; init; }

    /// <summary>The note put on each alert.</summary>
    public required string Note { get; init; }

    /// <summary>Whether open and new alerts are being acknowledged. Only happens while an app calls <see cref="PollerGroupMaintenance.CheckAsync"/>.</summary>
    public bool IsAcknowledging { get; init; }

    /// <summary>Every device in the group when it started.</summary>
    public required IReadOnlyList<int> DeviceIds { get; init; }

    /// <summary>Devices that were in maintenance already, so no window was added. Theirs may end at another time.</summary>
    public IReadOnlyList<int> AlreadyInMaintenance { get; init; } = [];

    public IReadOnlyList<PollerGroupDeviceFailure> Failed { get; init; } = [];

    /// <summary>Alerts acknowledged here that are still open, and that nobody has changed since.</summary>
    public IReadOnlyList<PollerGroupAcknowledgement> Acknowledged { get; init; } = [];

    /// <summary>Alerts a person returned to active during the window. They're left alone until they clear.</summary>
    public IReadOnlyList<AlertGroupKey> Released { get; init; } = [];

    /// <summary>Why the last attempt to acknowledge didn't work, or null. It's tried again at the next check.</summary>
    public string? Problem { get; init; }

    /// <summary>Devices this put into maintenance.</summary>
    [JsonIgnore]
    public int ScheduledCount => DeviceIds.Count - AlreadyInMaintenance.Count - Failed.Count;
}

/// <summary>
/// Puts a poller group's devices into maintenance, and acknowledges their
/// alerts, while none of its pollers are running (#243). Nothing starts by itself: an
/// app calls <see cref="StartAsync"/> when someone chooses it, and then
/// <see cref="CheckAsync"/> after each alert poll for as long as it runs.
/// </summary>
/// <remarks>
/// LibreNMS has no maintenance route for a poller group, so it's one window for
/// each device. It can't acknowledge alerts that haven't been raised yet
/// either, so later ones are only acknowledged while an app is running.
/// </remarks>
public sealed class PollerGroupMaintenance
{
    private const int MaxConcurrentRequests = 8;

    /// <summary>How long after a window ends to keep trying to un-acknowledge its alerts, for a server that can't be reached or refuses.</summary>
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromDays(1);

    private readonly ILibreNmsClient _client;
    private readonly ISettingsStore _settings;
    private readonly IPollerGroupMaintenanceStore _store;
    private readonly ISelfActionTracker? _selfActions;
    private readonly ILogger<PollerGroupMaintenance> _logger;
    private readonly TimeProvider _time;
    private readonly AlertActions _actions;

    /// <summary>One start, retry or check at a time, so an alert isn't written twice.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    private readonly object _sync = new();
    private IReadOnlyList<PollerGroupMaintenanceRun>? _runs;

    /// <param name="selfActions">Told what was acknowledged here, so the app doesn't announce it back.</param>
    public PollerGroupMaintenance(
        ILibreNmsClient client,
        ISettingsStore settings,
        IPollerGroupMaintenanceStore store,
        ILogger<PollerGroupMaintenance> logger,
        ISelfActionTracker? selfActions = null,
        TimeProvider? time = null)
    {
        _client = client;
        _settings = settings;
        _store = store;
        _logger = logger;
        _selfActions = selfActions;
        _time = time ?? TimeProvider.System;
        _actions = new AlertActions(client.Alerts, client.Rules);
    }

    /// <summary>Raised on the thread that did the work when <see cref="Active"/> changes.</summary>
    public event EventHandler? Changed;

    /// <summary>The groups in maintenance on this server now.</summary>
    public IReadOnlyList<PollerGroupMaintenanceRun> Active => Here().Where(r => r.EndsAt > _time.GetUtcNow()).ToList();

    /// <summary>The group's maintenance while it lasts, or null.</summary>
    public PollerGroupMaintenanceRun? Find(int groupId) => Active.FirstOrDefault(r => r.GroupId == groupId);

    /// <summary>What <see cref="StartAsync"/> would affect.</summary>
    public async Task<PollerGroupPreview> PreviewAsync(int groupId, CancellationToken cancellationToken = default)
    {
        var devices = await DevicesAsync(groupId, cancellationToken).ConfigureAwait(false);
        try
        {
            var ids = devices.Select(d => d.DeviceId).ToHashSet();
            var alerts = await _client.Alerts.ListAsync(AlertQuery.Open, cancellationToken).ConfigureAwait(false);
            return new PollerGroupPreview(devices, alerts.Count(a => ids.Contains(a.DeviceId) && !a.IsAcknowledged));
        }
        catch (LibreNmsApiException ex)
        {
            _logger.LogWarning(ex, "Could not count the alerts in poller group {Group}", groupId);
            return new PollerGroupPreview(devices, null);
        }
    }

    /// <summary>
    /// Schedules the window on each of the group's devices, then acknowledges
    /// their open alerts if asked to. When no device could be put
    /// into maintenance, or there are none, nothing is acknowledged or kept, and
    /// the result's <see cref="PollerGroupMaintenanceRun.Failed"/> says why.
    /// </summary>
    /// <param name="request">The window. It has to start now, and is named after the group when it has no title.</param>
    /// <param name="acknowledgeAlerts">Acknowledge the devices' open alerts, and new ones until the window ends.</param>
    /// <exception cref="InvalidOperationException">The group is in maintenance from here already.</exception>
    public async Task<PollerGroupMaintenanceRun> StartAsync(
        int groupId,
        string groupName,
        DeviceMaintenanceRequest request,
        bool acknowledgeAlerts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!string.IsNullOrWhiteSpace(request.Start))
        {
            throw new ArgumentException("A poller group's maintenance starts now.", nameof(request));
        }

        var length = ParseDuration(request.Duration);

        // Without a title each window would be named after its device, and nothing in LibreNMS would say what it was for.
        request = new DeviceMaintenanceRequest
        {
            Title = string.IsNullOrWhiteSpace(request.Title) ? groupName : request.Title,
            Notes = request.Notes,
            Duration = request.Duration,
            Behavior = request.Behavior,
        };
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Find(groupId) is not null)
            {
                throw new InvalidOperationException($"Poller group {groupId} is in maintenance already.");
            }

            var devices = await DevicesAsync(groupId, cancellationToken).ConfigureAwait(false);

            // LibreNMS starts a window on the minute.
            var now = _time.GetUtcNow();
            var endsAt = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMinute)) + length;
            var (already, failed) = await ScheduleAsync(devices.Select(d => (d.DeviceId, d.BestName)).ToList(), request).ConfigureAwait(false);

            var run = new PollerGroupMaintenanceRun
            {
                Server = Server,
                GroupId = groupId,
                GroupName = groupName,
                EndsAt = endsAt,
                Request = request,
                Note = MaintenanceNote.For(request, $"poller group {groupName}, whose pollers have all stopped reporting", groupName),
                IsAcknowledging = acknowledgeAlerts,
                DeviceIds = devices.Select(d => d.DeviceId).ToList(),
                AlreadyInMaintenance = already,
                Failed = failed,
            };
            if (failed.Count == devices.Count)
            {
                return run with { IsAcknowledging = false };
            }

            // Saved before acknowledging, so closing the app part way doesn't lose it.
            // Alerts an earlier window here hasn't been able to un-acknowledge yet carry over.
            Mutate(runs =>
            {
                var earlier = runs.Where(r => IsHere(r) && r.GroupId == groupId).ToList();
                run = run with { Acknowledged = earlier.SelectMany(r => r.Acknowledged).ToList() };
                return runs.Except(earlier).Append(run).ToList();
            });
            _logger.LogInformation("Put poller group {Group} into maintenance until {End}: {Scheduled} of {Count} devices", groupId, endsAt, run.ScheduledCount, run.DeviceIds.Count);

            await AcknowledgeAsync(groupId, cancellationToken).ConfigureAwait(false);
            return Find(groupId) ?? run;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Tries the devices that failed again, for what's left of the window. Null when the group isn't in maintenance.</summary>
    public async Task<PollerGroupMaintenanceRun?> RetryAsync(int groupId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Find(groupId) is not { Failed.Count: > 0 } run)
            {
                return Find(groupId);
            }

            var minutes = (int)Math.Max(1, Math.Ceiling((run.EndsAt - _time.GetUtcNow()).TotalMinutes));
            var request = new DeviceMaintenanceRequest
            {
                Title = run.Request.Title,
                Notes = run.Request.Notes,
                Behavior = run.Request.Behavior,
                Duration = string.Create(CultureInfo.InvariantCulture, $"{minutes / 60}:{minutes % 60:D2}"),
            };
            var (already, failed) = await ScheduleAsync(run.Failed.Select(f => (f.DeviceId, f.Name)).ToList(), request).ConfigureAwait(false);
            Update(run, r => r with { AlreadyInMaintenance = [.. r.AlreadyInMaintenance, .. already], Failed = failed });
            await AcknowledgeAsync(groupId, cancellationToken).ConfigureAwait(false);
            return Find(groupId);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Stops acknowledging new alerts. Those already acknowledged stay so until
    /// the window ends, and so does the maintenance: LibreNMS's API can't end it.
    /// </summary>
    public void StopAcknowledging(int groupId)
    {
        if (Find(groupId) is { IsAcknowledging: true } run)
        {
            Update(run, r => r with { IsAcknowledging = false, Problem = null });
        }
    }

    /// <summary>
    /// Acknowledges alerts raised since the last check, and un-acknowledges
    /// those of a window that has ended. Call it after each alert poll. It
    /// sends nothing when no group is in maintenance, and never throws for a server
    /// that fails: it tries again next time.
    /// </summary>
    /// <returns>Whether any alert was changed, so a list on screen needs refreshing.</returns>
    public async Task<bool> CheckAsync(CancellationToken cancellationToken = default)
    {
        // Still busy with the last one: the next poll will do.
        if (Here().Count == 0 || !await _gate.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            var changed = false;
            foreach (var run in Here())
            {
                try
                {
                    changed |= run.EndsAt > _time.GetUtcNow()
                        ? await AcknowledgeAsync(run.GroupId, cancellationToken).ConfigureAwait(false)
                        : await FinishAsync(run, cancellationToken).ConfigureAwait(false);
                }
                catch (LibreNmsApiException ex)
                {
                    _logger.LogWarning(ex, "Could not check the alerts of poller group {Group}", run.GroupId);
                }
            }

            return changed;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> AcknowledgeAsync(int groupId, CancellationToken cancellationToken)
    {
        if (Find(groupId) is not { } run || (!run.IsAcknowledging && run.Acknowledged.Count == 0))
        {
            return false;
        }

        try
        {
            var open = (await _client.Alerts.ListAsync(AlertQuery.Open, cancellationToken).ConfigureAwait(false)).ToDictionary(a => a.Identity);

            // Signed in to another server meanwhile: that list isn't this run's.
            if (!IsHere(run))
            {
                return false;
            }

            // Forget what has cleared, or someone has since changed. One they
            // returned to active is theirs to watch, so it's not acknowledged again.
            var kept = new List<PollerGroupAcknowledgement>();
            var released = run.Released.Where(g => open.Values.Any(a => a.Group() == g)).ToHashSet();
            foreach (var ours in run.Acknowledged)
            {
                if (!open.TryGetValue(ours.Alert, out var alert))
                {
                    continue;
                }

                var unchanged = MaintenanceNote.IsLastAction(alert.Note, ours.Note);
                if (alert.IsAcknowledged && unchanged)
                {
                    kept.Add(ours);
                }
                else if (!alert.IsAcknowledged && !unchanged)
                {
                    released.Add(alert.Group());
                }
            }

            var missed = Unrecorded(run, open.Values);
            Record(missed, AlertChangeKind.Acknowledged);
            kept.AddRange(missed.Select(a => new PollerGroupAcknowledgement(a.Identity, run.Note)));

            if (missed.Count > 0 || kept.Count != run.Acknowledged.Count || !released.SetEquals(run.Released))
            {
                Update(run, r => r with { Acknowledged = kept, Released = released.ToList() });
            }

            // Asked again: someone may have stopped it while the list was being read.
            if (Find(groupId) is not { IsAcknowledging: true })
            {
                return missed.Count > 0;
            }

            // A device that isn't in maintenance keeps its alerts: the note would be wrong.
            var devices = run.DeviceIds.Except(run.Failed.Select(f => f.DeviceId)).ToList();
            var result = await _actions.AcknowledgeDevicesAsync(devices, run.Note, untilClear: true, released, cancellationToken).ConfigureAwait(false);
            Record(result.Changed, AlertChangeKind.Acknowledged);
            if (result.Changed.Count > 0 || result.Error != run.Problem)
            {
                Update(run, r => r with
                {
                    Acknowledged = [.. r.Acknowledged, .. result.Changed.Select(a => new PollerGroupAcknowledgement(a.Identity, r.Note))],
                    Problem = result.Error,
                });
            }

            return missed.Count > 0 || result.Changed.Count > 0;
        }
        catch (LibreNmsApiException ex)
        {
            _logger.LogWarning(ex, "Could not acknowledge the alerts of poller group {Group}", groupId);
            Update(run, r => r with { Problem = ex.ToUserMessage() });
            return false;
        }
    }

    /// <summary>
    /// Alerts that carry this run's note but aren't in its record: the app closed
    /// or the server stopped answering between the write and the look that
    /// confirms it, or LibreNMS acknowledged one raised in between along with the rest.
    /// One that anybody else has acted on is left out, even if that means it stays acknowledged until it clears.
    /// </summary>
    private static List<Alert> Unrecorded(PollerGroupMaintenanceRun run, IEnumerable<Alert> open)
    {
        var recorded = run.Acknowledged.Select(a => a.Alert).ToHashSet();
        return open
            .Where(a => a.IsAcknowledged
                && run.DeviceIds.Contains(a.DeviceId)
                && !recorded.Contains(a.Identity)
                && MaintenanceNote.IsOnlyAction(a.Note, run.Note))
            .ToList();
    }

    /// <summary>Returns what was acknowledged here to active once the window ends, then forgets the run.</summary>
    private async Task<bool> FinishAsync(PollerGroupMaintenanceRun run, CancellationToken cancellationToken)
    {
        var changed = false;
        var left = new List<PollerGroupAcknowledgement>();
        if (_time.GetUtcNow() - run.EndsAt < GiveUpAfter)
        {
            var open = await _client.Alerts.ListAsync(AlertQuery.Open, cancellationToken).ConfigureAwait(false);
            if (!IsHere(run))
            {
                return false;
            }

            var notes = run.Acknowledged.DistinctBy(a => a.Alert).ToDictionary(a => a.Alert, a => a.Note);
            foreach (var missed in Unrecorded(run, open))
            {
                notes[missed.Identity] = run.Note;
            }

            bool IsOurs(Alert alert) => notes.TryGetValue(alert.Identity, out var note) && MaintenanceNote.IsLastAction(alert.Note, note);
            var why = $"Returned to active by DashyNMS: poller group {run.GroupName} is no longer in maintenance";

            // A device may have left the group since an earlier window acknowledged its alerts.
            var devices = run.DeviceIds.Concat(open.Where(a => notes.ContainsKey(a.Identity)).Select(a => a.DeviceId)).ToHashSet();
            foreach (var group in open.Where(a => a.IsAcknowledged && devices.Contains(a.DeviceId)).GroupBy(a => a.Group()))
            {
                // Ids mean something else on another server, so this run waits for its own.
                if (!IsHere(run))
                {
                    return changed;
                }

                var ours = group.Where(IsOurs).ToList();
                if (ours.Count == 0)
                {
                    continue;
                }

                // LibreNMS may return the whole group, so where a person has acknowledged
                // some of it, ours go one by one, and only if LibreNMS can do that.
                var results = new List<AlertActionResult>();
                if (ours.Count == group.Count())
                {
                    results.Add(await _actions.UnacknowledgeGroupAsync(group.Key, why, cancellationToken).ConfigureAwait(false));
                }
                else
                {
                    foreach (var alert in ours)
                    {
                        results.Add(await _actions.UnacknowledgeFaultAsync(alert, why, cancellationToken).ConfigureAwait(false));
                    }
                }

                foreach (var result in results)
                {
                    Record(result.Changed, AlertChangeKind.Unacknowledged);
                    changed |= result.Changed.Count > 0;
                }

                // Refused counts too: it can go once the person's own alert clears.
                if (results.Any(r => !r.Succeeded))
                {
                    left.AddRange(ours.Select(a => new PollerGroupAcknowledgement(a.Identity, notes[a.Identity])));
                }
            }
        }

        if (left.Count > 0)
        {
            Update(run, r => r with { Acknowledged = left });
        }
        else
        {
            Mutate(runs => runs.Where(r => !IsSame(r, run)).ToList());
            _logger.LogInformation("Poller group {Group}'s maintenance has ended", run.GroupId);
        }

        return changed;
    }

    /// <summary>
    /// One window for each device that isn't in maintenance already; one failing
    /// doesn't stop the rest. It can't be cancelled part way: a window can't be
    /// taken back, so each one has to end up recorded.
    /// </summary>
    private async Task<(IReadOnlyList<int> Already, IReadOnlyList<PollerGroupDeviceFailure> Failed)> ScheduleAsync(
        IReadOnlyList<(int Id, string Name)> devices,
        DeviceMaintenanceRequest request)
    {
        var already = new ConcurrentBag<int>();
        var failed = new ConcurrentBag<PollerGroupDeviceFailure>();
        await Parallel.ForEachAsync(
            devices,
            new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentRequests },
            async (device, token) =>
            {
                if (await IsInMaintenanceAsync(device.Id, token).ConfigureAwait(false))
                {
                    already.Add(device.Id);
                    return;
                }

                try
                {
                    await _client.Devices.ScheduleMaintenanceAsync(device.Id, request, token).ConfigureAwait(false);
                }
                catch (LibreNmsApiException ex)
                {
                    _logger.LogWarning(ex, "Could not schedule maintenance for device {DeviceId}", device.Id);
                    failed.Add(new PollerGroupDeviceFailure(device.Id, device.Name, ex.ToUserMessage()));
                }
            }).ConfigureAwait(false);

        return (already.Order().ToList(), failed.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList());
    }

    /// <summary>A device that can't be asked about is scheduled anyway: a second window does no harm, and none might.</summary>
    private async Task<bool> IsInMaintenanceAsync(int deviceId, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.Devices.IsUnderMaintenanceAsync(deviceId, cancellationToken).ConfigureAwait(false);
        }
        catch (LibreNmsApiException ex)
        {
            _logger.LogDebug(ex, "Could not check maintenance for device {DeviceId}", deviceId);
            return false;
        }
    }

    /// <summary>A device whose group LibreNMS left out isn't taken to be in General.</summary>
    private async Task<IReadOnlyList<Device>> DevicesAsync(int groupId, CancellationToken cancellationToken)
        => (await _client.Devices.ListAsync(cancellationToken).ConfigureAwait(false))
            .Where(d => d.ReportedPollerGroup == groupId && !d.Disabled)
            .ToList();

    private static TimeSpan ParseDuration(string duration)
    {
        var parts = duration.Split(':');
        return parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            && hours + minutes > 0
                ? new TimeSpan(hours, minutes, 0)
                : throw new ArgumentException("The duration has to be hours and minutes, such as 2:00.", nameof(duration));
    }

    private void Record(IEnumerable<Alert> alerts, AlertChangeKind kind)
    {
        foreach (var alert in alerts)
        {
            _selfActions?.Record(alert.Id, kind);
        }
    }

    private string Server => _settings.Current.ServerUrl ?? string.Empty;

    private bool IsHere(PollerGroupMaintenanceRun run) => string.Equals(run.Server, Server, StringComparison.OrdinalIgnoreCase);

    private static bool IsSame(PollerGroupMaintenanceRun a, PollerGroupMaintenanceRun b) => a.Server == b.Server && a.GroupId == b.GroupId && a.EndsAt == b.EndsAt;

    private IReadOnlyList<PollerGroupMaintenanceRun> Here()
    {
        lock (_sync)
        {
            return (_runs ??= _store.Load()).Where(IsHere).ToList();
        }
    }

    private void Update(PollerGroupMaintenanceRun run, Func<PollerGroupMaintenanceRun, PollerGroupMaintenanceRun> change)
        => Mutate(runs => runs.Select(r => IsSame(r, run) ? change(r) : r).ToList());

    private void Mutate(Func<IReadOnlyList<PollerGroupMaintenanceRun>, IReadOnlyList<PollerGroupMaintenanceRun>> change)
    {
        lock (_sync)
        {
            // Another server's can't be finished from here, so one that's long over is dropped.
            var cutoff = _time.GetUtcNow() - GiveUpAfter;
            _runs = change(_runs ?? _store.Load()).Where(r => IsHere(r) || r.EndsAt > cutoff).ToList();
            _store.Save(_runs);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
