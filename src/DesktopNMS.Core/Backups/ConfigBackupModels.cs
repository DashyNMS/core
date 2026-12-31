namespace DesktopNMS.Core.Backups;

/// <summary>Whether the backup server knows a LibreNMS device.</summary>
public enum ConfigBackupMatch
{
    Matched,

    /// <summary>The backup server has no device at any of its addresses or names.</summary>
    NotFound,

    /// <summary>Several devices there fit equally well. None is picked: showing another device's configuration as this one's would be worse than showing none.</summary>
    Ambiguous,
}

/// <summary>How a device's last backup job ended, as far as the backup server says.</summary>
public enum ConfigBackupJob
{
    /// <summary>No job has run, or the server doesn't say.</summary>
    Unknown,
    Successful,
    Failed,
}

/// <summary>What a device's backups need, the ones to look at first.</summary>
public enum ConfigBackupState
{
    /// <summary>The last job failed, however recent the backup before it.</summary>
    Failed,

    /// <summary>There is a backup, but it's older than it should be.</summary>
    Overdue,

    /// <summary>The backup server has the device but no backup of it.</summary>
    Missing,
    Ambiguous,
    NotFound,
    Ok,
}

/// <summary>
/// One version of a device's configuration, without its content: that can hold
/// secrets, so it's only ever fetched as part of a comparison.
/// </summary>
/// <param name="Id">The backup server's id for it.</param>
/// <param name="ChangedUtc">When this version was first fetched, which is when the configuration changed.</param>
/// <param name="LastSeenUtc">
/// When it was last fetched, still unchanged. This is when the device was last
/// backed up: a configuration nobody touches keeps the same version for
/// months, so <paramref name="ChangedUtc"/> would call it old.
/// </param>
/// <param name="IsText">False for a binary backup, which can be listed but not compared.</param>
public sealed record ConfigBackup(string Id, DateTime ChangedUtc, DateTime LastSeenUtc, bool IsText);

/// <summary>A LibreNMS device's backups, as they stood when they were read.</summary>
/// <param name="DeviceId">LibreNMS's id.</param>
/// <param name="SourceDeviceId">The backup server's id; null unless <paramref name="Match"/> is <see cref="ConfigBackupMatch.Matched"/>.</param>
/// <param name="Latest">Null when it has never been backed up, or wasn't matched.</param>
public sealed record DeviceBackupStatus(int DeviceId, ConfigBackupMatch Match, string? SourceDeviceId, ConfigBackupJob LastJob, ConfigBackup? Latest)
{
    /// <summary>What it needs at <paramref name="nowUtc"/>, with a backup due every <paramref name="overdueAfter"/>.</summary>
    public ConfigBackupState StateAt(DateTime nowUtc, TimeSpan overdueAfter) => Match switch
    {
        ConfigBackupMatch.NotFound => ConfigBackupState.NotFound,
        ConfigBackupMatch.Ambiguous => ConfigBackupState.Ambiguous,
        _ when LastJob == ConfigBackupJob.Failed => ConfigBackupState.Failed,
        _ when Latest is null => ConfigBackupState.Missing,
        _ => nowUtc - Latest.LastSeenUtc > overdueAfter ? ConfigBackupState.Overdue : ConfigBackupState.Ok,
    };
}

/// <summary>A configuration change: a version that began in the range asked about.</summary>
/// <param name="Previous">The version before it, where the server gave it. Null doesn't mean there is none: <see cref="IConfigBackupSource.ReadChangeAsync"/> finds out.</param>
public sealed record ConfigChange(int DeviceId, string SourceDeviceId, ConfigBackup Backup, ConfigBackup? Previous);

/// <summary>The version a change began and the one before it, for comparing the two.</summary>
/// <param name="Previous">Null when it was the device's first backup.</param>
public sealed record ConfigChangeVersions(ConfigBackup Current, ConfigBackup? Previous);

/// <summary>One page of a device's versions, newest first.</summary>
public sealed record ConfigBackupPage(IReadOnlyList<ConfigBackup> Backups, int Page, int TotalPages, int TotalCount)
{
    public bool HasMore => Page + 1 < TotalPages;
}

/// <summary>What the backup server did when asked to back up several devices.</summary>
/// <param name="Accepted">Backups started.</param>
/// <param name="Refused">Refused, usually because one is already running.</param>
/// <param name="Discovering">Devices it has to discover first, then backs up if that works.</param>
/// <param name="Unmanaged">Devices it's set not to manage.</param>
/// <param name="Unconfirmed">Devices whose request failed after others had gone through: they may or may not have started.</param>
/// <param name="Problem">Why, when any are <paramref name="Unconfirmed"/>.</param>
public sealed record ConfigBackupStart(int Accepted, int Refused, int Discovering, int Unmanaged, int Unconfirmed = 0, string? Problem = null);

/// <summary>One side of a comparison: whose configuration, and which version of it.</summary>
public sealed record ConfigSide(int DeviceId, string DeviceName, string SourceDeviceId, ConfigBackup Backup);

/// <summary>Two configurations side by side, with which device and version each is.</summary>
/// <param name="Diff">Null when either side is binary, so there is nothing to compare line by line.</param>
public sealed record ConfigComparison(ConfigSide Original, ConfigSide Revised, ConfigDiff? Diff)
{
    public bool IsComparable => Diff is not null;
}
