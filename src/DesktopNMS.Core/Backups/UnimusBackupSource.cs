using System.Globalization;
using DesktopNMS.Core.Alerting;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Configuration;
using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Backups;

/// <summary>Unimus as an <see cref="IConfigBackupSource"/> (#237).</summary>
public sealed class UnimusBackupSource : IConfigBackupSource
{
    /// <summary>Devices per request to start backups: their ids go in the address, which servers limit to about 8,000 characters.</summary>
    internal const int StartBatchSize = 200;

    /// <summary>Unimus sends each version's whole configuration, which can be megabytes: a live server took longer than the timeout over 50 of them.</summary>
    private const int HistoryPageSize = 10;

    /// <summary>How far back a change is looked for: 100 versions.</summary>
    private const int MaxHistoryPages = 10;

    /// <summary>How much earlier than asked changes are read from, to catch when the version before the first one was last fetched.</summary>
    private static readonly TimeSpan LookBack = TimeSpan.FromDays(2);

    private readonly IUnimusApi _unimus;
    private readonly ISettingsStore _settings;

    public UnimusBackupSource(IUnimusApi unimus, ISettingsStore settings)
    {
        _unimus = unimus;
        _settings = settings;
    }

    public string Name => "Unimus";

    public bool IsConfigured => _unimus.IsConfigured;

    public event EventHandler? ConfigurationChanged
    {
        add => _unimus.ConfigurationChanged += value;
        remove => _unimus.ConfigurationChanged -= value;
    }

    public Task<IReadOnlyList<DeviceBackupStatus>> ReadAsync(IReadOnlyCollection<Device> devices, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var domain = _settings.Current.Unimus.MyDomain;

        // Off the caller's thread: matching a large network is a few million comparisons.
        return Task.Run(() => AskAsync<IReadOnlyList<DeviceBackupStatus>>(async () =>
        {
            var known = _unimus.ListAllDevicesAsync(cancellationToken);
            var latest = _unimus.ListLatestBackupsAsync(cancellationToken);
            await Task.WhenAll(known, latest).ConfigureAwait(false);

            var backups = latest.Result.ToDictionary(b => b.DeviceId);
            return devices.Select(device =>
            {
                var match = UnimusDeviceMatcher.MatchUnique(known.Result, UnimusAddressCandidates.ForDevice(device, domain));
                return match.Device is { } found
                    ? new DeviceBackupStatus(device.DeviceId, ConfigBackupMatch.Matched, Text(found.Id), Job(found.LastJobStatus), ToBackup(backups.GetValueOrDefault(found.Id)?.Backup))
                    : new DeviceBackupStatus(device.DeviceId, match.IsAmbiguous ? ConfigBackupMatch.Ambiguous : ConfigBackupMatch.NotFound, null, ConfigBackupJob.Unknown, null);
            }).ToList();
        }), cancellationToken);
    }

    public Task<IReadOnlyList<ConfigChange>> ReadChangesAsync(IReadOnlyCollection<DeviceBackupStatus> devices, DateTime sinceUtc, DateTime untilUtc, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(devices);
        return AskAsync<IReadOnlyList<ConfigChange>>(async () =>
        {
            var changed = await _unimus.ListChangedDevicesAsync(sinceUtc - LookBack, untilUtc, cancellationToken).ConfigureAwait(false);
            var bySource = devices.Where(d => d.SourceDeviceId is not null).ToLookup(d => d.SourceDeviceId!);

            return changed
                .SelectMany(d => bySource[Text(d.Id)].SelectMany(status => Changes(status, d)))
                .OrderByDescending(c => c.Backup.ChangedUtc)
                .ThenBy(c => c.DeviceId)
                .ToList();

            // Unimus also lists the version a change ended, and ones it only fetched again, so
            // only those that began in the range are changes (confirmed live). It leaves out
            // whether they're text, which doesn't vary for a device.
            IEnumerable<ConfigChange> Changes(DeviceBackupStatus status, UnimusChangedDevice device)
            {
                var versions = device.Backups.Select(ToBackup).OfType<ConfigBackup>()
                    .DistinctBy(b => b.Id)
                    .Select(b => b with { IsText = status.Latest?.IsText ?? true })
                    .OrderByDescending(b => b.ChangedUtc)
                    .ToList();
                return versions
                    .Select((version, i) => new ConfigChange(status.DeviceId, status.SourceDeviceId!, version, versions.ElementAtOrDefault(i + 1)))
                    .Where(c => c.Backup.ChangedUtc >= sinceUtc && c.Backup.ChangedUtc <= untilUtc);
            }
        });
    }

    public Task<ConfigBackupPage> ReadHistoryAsync(string sourceDeviceId, int page = 0, CancellationToken cancellationToken = default) =>
        AskAsync(async () =>
        {
            var read = await _unimus.GetBackupsAsync(Number(sourceDeviceId), page, HistoryPageSize, cancellationToken).ConfigureAwait(false);
            var backups = read.Backups.Select(ToBackup).OfType<ConfigBackup>().OrderByDescending(b => b.ChangedUtc).ToList();
            return new ConfigBackupPage(backups, read.Page, read.TotalPages, read.TotalCount);
        });

    public async Task<ConfigChangeVersions?> ReadChangeAsync(ConfigChange change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.Previous is { } known)
        {
            return new ConfigChangeVersions(change.Backup, known);
        }

        ConfigBackup? current = null;
        for (var number = 0; number < MaxHistoryPages; number++)
        {
            var page = await ReadHistoryAsync(change.SourceDeviceId, number, cancellationToken).ConfigureAwait(false);
            current ??= page.Backups.FirstOrDefault(b => b.Id == change.Backup.Id);
            if (current is not null && page.Backups.FirstOrDefault(b => b.ChangedUtc < current.ChangedUtc) is { } previous)
            {
                return new ConfigChangeVersions(current, previous);
            }

            if (!page.HasMore)
            {
                return current is null ? null : new ConfigChangeVersions(current, null);
            }
        }

        // Not "it's gone" or "it's the first": there are older versions that weren't looked at.
        throw new ConfigBackupException("This device has too many backups to find the one before this change.");
    }

    public Task<ConfigComparison> CompareAsync(ConfigSide original, ConfigSide revised, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(revised);
        if (!original.Backup.IsText || !revised.Backup.IsText)
        {
            return Task.FromResult(new ConfigComparison(original, revised, null));
        }

        return AskAsync(async () =>
        {
            var diff = await _unimus.GetDiffAsync(Number(original.Backup.Id), Number(revised.Backup.Id), cancellationToken).ConfigureAwait(false)
                ?? throw new ConfigBackupException("Unimus sent an empty comparison.");

            // Unimus says whose each side is. A comparison under the wrong device's name is worse than none.
            if (!Belongs(diff.OriginalDevice, original) || !Belongs(diff.RevisedDevice, revised))
            {
                throw new ConfigBackupException("Unimus compared other devices' backups than the ones asked for. Refresh and try again.");
            }

            return new ConfigComparison(original, revised, new ConfigDiff(UnimusDiffBuilder.Flatten(diff)));
        });

        static bool Belongs(UnimusDevice? device, ConfigSide side) => device is null || Text(device.Id) == side.SourceDeviceId;
    }

    public async Task<ConfigBackupStart> StartAsync(IReadOnlyCollection<string> sourceDeviceIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceDeviceIds);
        var ids = sourceDeviceIds.Select(Number).Distinct().ToList();
        if (ids.Count == 0)
        {
            throw new ArgumentException("There are no devices to back up.", nameof(sourceDeviceIds));
        }

        var total = new ConfigBackupStart(0, 0, 0, 0);
        var asked = 0;
        foreach (var batch in ids.Chunk(StartBatchSize))
        {
            try
            {
                var result = await AskAsync(() => _unimus.TriggerBackupsAsync(batch, cancellationToken)).ConfigureAwait(false);
                asked += batch.Length;
                total = total with
                {
                    Accepted = total.Accepted + result.Accepted,
                    Refused = total.Refused + result.Refused,
                    Discovering = total.Discovering + result.SentForDiscovery,
                    Unmanaged = total.Unmanaged + result.UnManaged,
                };
            }
            catch (ConfigBackupException ex) when (asked > 0)
            {
                // Backups are already running, so what did start is still reported.
                return total with { Unconfirmed = ids.Count - asked, Problem = ex.Message };
            }
            catch (OperationCanceledException) when (asked > 0)
            {
                // Stopping here doesn't stop those, so the caller still hears about them.
                return total with { Unconfirmed = ids.Count - asked, Problem = "Starting the rest was cancelled." };
            }
        }

        return total;
    }

    private static async Task<T> AskAsync<T>(Func<Task<T>> ask)
    {
        try
        {
            return await ask().ConfigureAwait(false);
        }
        catch (UnimusApiException ex)
        {
            throw new ConfigBackupException(ex.ToUserMessage(), ex) { UntrustedCertificate = ex.UntrustedCertificate };
        }
    }

    private static ConfigBackup? ToBackup(UnimusBackup? backup) => backup?.ValidSinceUtc is { } since
        // Unimus leaves the end out of a version it has only fetched once.
        ? new ConfigBackup(Text(backup.Id), since, backup.ValidUntilUtc is { } until && until > since ? until : since, backup.IsText)
        : null;

    private static ConfigBackupJob Job(string? status) => status?.ToUpperInvariant() switch
    {
        "SUCCESSFUL" => ConfigBackupJob.Successful,
        "FAILED" => ConfigBackupJob.Failed,
        _ => ConfigBackupJob.Unknown,
    };

    private static string Text(int id) => id.ToString(CultureInfo.InvariantCulture);

    private static int Number(string id) => int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
        ? number
        : throw new ArgumentException("That isn't one of Unimus's ids.", nameof(id));
}
