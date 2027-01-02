using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Api;

/// <summary>
/// Entry point for the LibreNMS API.
/// </summary>
/// <remarks>
/// Grouped by resource so new areas of the LibreNMS API (ports, services,
/// inventory, health graphs, ...) can be added as new properties without
/// disturbing existing callers.
/// </remarks>
public interface ILibreNmsClient
{
    IAlertsApi Alerts { get; }

    IAlertRulesApi Rules { get; }

    IAlertTemplatesApi AlertTemplates { get; }

    IDevicesApi Devices { get; }

    ISensorsApi Sensors { get; }

    IPortsApi Ports { get; }

    ILinksApi Links { get; }

    IDeviceHealthApi Health { get; }

    IFdbApi Fdb { get; }

    IArpApi Arp { get; }
    IIpNetworksApi Networks { get; }

    IVlansApi Vlans { get; }

    IDeviceGroupsApi DeviceGroups { get; }

    /// <summary>Groups of ports. A client of an app's own keeps building without it, and throws until it implements it.</summary>
    IPortGroupsApi PortGroups => throw new NotSupportedException("This client doesn't read port groups.");

    ILocationsApi Locations { get; }

    IRoutingApi Routing { get; }

    IPollerGroupsApi PollerGroups { get; }

    /// <summary>The pollers and how polling is going. A client of an app's own keeps building without it, and throws until it implements it.</summary>
    IPollersApi Pollers => throw new NotSupportedException("This client doesn't read pollers.");

    ILogsApi Logs { get; }

    ISystemApi System { get; }

    IGraphsApi Graphs { get; }

    /// <summary>The connection in use, or null when not signed in.</summary>
    LibreNmsConnection? Connection { get; }

    /// <summary>True once <see cref="Connect"/> has been called with a connection.</summary>
    bool IsConnected { get; }

    /// <summary>Points the client at an instance. Does not perform any network I/O.</summary>
    /// <param name="startOnBackup">Dial the connection's backup address from the start - see <see cref="ConnectionTestResult.UsedBackupAddress"/>.</param>
    void Connect(LibreNmsConnection connection, bool startOnBackup = false);

    /// <summary>The backup address state for the live connection - see <see cref="ServerFailover"/>.</summary>
    ServerFailover Failover { get; }

    /// <summary>Writes the token has been refused this session (#51), so the app can turn their buttons off.</summary>
    ApiPermissions Permissions { get; }

    /// <summary>Forgets the current connection.</summary>
    void Disconnect();

    /// <summary>A request failed on a certificate that isn't trusted yet (see <see cref="LibreNmsTransport.CertificateRejected"/>).</summary>
    event EventHandler<Security.CertificateDetails>? CertificateRejected;

    /// <summary>Accept this certificate from now on, without signing in again.</summary>
    void TrustCertificate(string fingerprint);

    /// <summary>Use this request timeout from now on, without signing in again.</summary>
    void SetTimeout(int timeoutSeconds);

    /// <summary>
    /// Verifies the address and token by calling /api/v0/system.
    /// Never throws; inspect the result.
    /// </summary>
    Task<ConnectionTestResult> TestAsync(LibreNmsConnection connection, CancellationToken cancellationToken = default);
}

/// <summary>Outcome of a credential check.</summary>
public sealed class ConnectionTestResult
{
    private ConnectionTestResult(bool succeeded, SystemInfo? systemInfo, string? errorMessage, bool isAuthenticationFailure)
    {
        Succeeded = succeeded;
        SystemInfo = systemInfo;
        ErrorMessage = errorMessage;
        IsAuthenticationFailure = isAuthenticationFailure;
    }

    public bool Succeeded { get; }

    public SystemInfo? SystemInfo { get; }

    public string? ErrorMessage { get; }

    public bool IsAuthenticationFailure { get; }

    /// <summary>The main address couldn't be reached, but the backup address answered - connect on the backup.</summary>
    public bool UsedBackupAddress { get; private init; }

    /// <summary>Set when the test failed only because the server's certificate needs the user's say-so - show it and ask, then test again (#189).</summary>
    public Security.CertificateDetails? UntrustedCertificate { get; private init; }

    public static ConnectionTestResult Success(SystemInfo info, bool usedBackupAddress = false) => new(true, info, null, false) { UsedBackupAddress = usedBackupAddress };

    public static ConnectionTestResult Failure(string message, bool isAuthenticationFailure = false, Security.CertificateDetails? untrustedCertificate = null)
        => new(false, null, message, isAuthenticationFailure) { UntrustedCertificate = untrustedCertificate };
}
