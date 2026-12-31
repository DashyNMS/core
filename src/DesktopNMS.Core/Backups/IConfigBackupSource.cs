using DesktopNMS.Core.Models;
using DesktopNMS.Core.Security;

namespace DesktopNMS.Core.Backups;

/// <summary>
/// Where the network's configuration backups are kept. The apps' Backups pages
/// use this rather than a particular product's API, so another can be added
/// without changing them.
/// </summary>
/// <remarks>Every call throws <see cref="ConfigBackupException"/> when the server can't be read. No message carries configuration text.</remarks>
public interface IConfigBackupSource
{
    /// <summary>The product's name, for the few places that have to say it: "Unimus".</summary>
    string Name { get; }

    bool IsConfigured { get; }

    /// <summary>Raised when it's set up, changed or turned off, on the calling thread. What was read before may be another server's.</summary>
    event EventHandler? ConfigurationChanged;

    /// <summary>How every one of <paramref name="devices"/> stands, in the same order, matched or not.</summary>
    Task<IReadOnlyList<DeviceBackupStatus>> ReadAsync(IReadOnlyCollection<Device> devices, CancellationToken cancellationToken = default);

    /// <summary>The changes to <paramref name="devices"/> between two times, newest first.</summary>
    /// <param name="devices">From <see cref="ReadAsync"/>: who is who is worked out there.</param>
    Task<IReadOnlyList<ConfigChange>> ReadChangesAsync(IReadOnlyCollection<DeviceBackupStatus> devices, DateTime sinceUtc, DateTime untilUtc, CancellationToken cancellationToken = default);

    /// <summary>A device's versions, newest first, a page at a time from 0.</summary>
    Task<ConfigBackupPage> ReadHistoryAsync(string sourceDeviceId, int page = 0, CancellationToken cancellationToken = default);

    /// <summary>The version a change began and the one before it; null when the server no longer has it. Asks the server only when the change doesn't say already.</summary>
    Task<ConfigChangeVersions?> ReadChangeAsync(ConfigChange change, CancellationToken cancellationToken = default);

    /// <summary>What differs from <paramref name="original"/> to <paramref name="revised"/>, which can be different devices.</summary>
    Task<ConfigComparison> CompareAsync(ConfigSide original, ConfigSide revised, CancellationToken cancellationToken = default);

    /// <summary>Starts a backup of each device. Refuses an empty list, as a server may take that to mean every device it has.</summary>
    /// <exception cref="ArgumentException">There are no devices.</exception>
    Task<ConfigBackupStart> StartAsync(IReadOnlyCollection<string> sourceDeviceIds, CancellationToken cancellationToken = default);
}

/// <summary>The backup server couldn't be reached, or didn't do what was asked. The message is for the user.</summary>
public sealed class ConfigBackupException(string message, Exception? innerException = null) : Exception(message, innerException)
{
    /// <summary>Set when only an untrusted certificate stood in the way, so the app can show it and ask.</summary>
    public CertificateDetails? UntrustedCertificate { get; init; }
}
