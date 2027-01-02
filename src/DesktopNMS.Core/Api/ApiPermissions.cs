using System.Text.RegularExpressions;

namespace DesktopNMS.Core.Api;

/// <summary>
/// A LibreNMS write permission, one per policy check its API routes make
/// (routes/api.php: "can:create,App\Models\AlertRule" and so on). A token
/// carries its user's permissions, and a read-only or limited user's token
/// is refused these with a 403 (#51).
/// </summary>
public enum ApiPermission
{
    AcknowledgeAlerts,
    CreateRules,
    EditRules,
    DeleteRules,

    /// <summary>Creating and editing alert templates - both go through POST alert_templates.</summary>
    ChangeTemplates,

    AddDevices,

    /// <summary>Editing, renaming, scheduling maintenance for and setting the parents of a device - all "can:update" on the device.</summary>
    EditDevices,

    DeleteDevices,
    CreateGroups,

    /// <summary>Editing a group, changing its devices, and scheduling maintenance for it.</summary>
    EditGroups,

    DeleteGroups,
    CreateLocations,
    EditLocations,
    DeleteLocations,
    CreatePortGroups,

    /// <summary>Adding ports to a port group and taking them out - LibreNMS's API has no other change to one (#207).</summary>
    EditPortGroups,

    /// <summary>Changing a port's description - LibreNMS's API has no other change to a port an app makes (#209).</summary>
    EditPorts,
}

/// <summary>
/// What the API token turned out not to be allowed to do, learned as it goes
/// (#51). LibreNMS has no call that lists a token's permissions, and the
/// only way to test a write is to make it - so nothing is probed: the first
/// time a write comes back 403, its <see cref="ApiPermission"/> is remembered
/// here until the connection changes, and the app turns the matching buttons
/// off with the reason.
/// </summary>
public sealed class ApiPermissions
{
    private static readonly (HttpMethod Method, Regex Route, ApiPermission Permission)[] Routes =
    {
        (HttpMethod.Put, Route("alerts/[^/]+"), ApiPermission.AcknowledgeAlerts),
        (HttpMethod.Put, Route("alerts/unmute/[^/]+"), ApiPermission.AcknowledgeAlerts),

        // The same actions on LibreNMS 26.10's per-entity faults (#3).
        (HttpMethod.Put, Route("faults/[^/]+"), ApiPermission.AcknowledgeAlerts),
        (HttpMethod.Put, Route("faults/unmute/[^/]+"), ApiPermission.AcknowledgeAlerts),

        (HttpMethod.Post, Route("rules"), ApiPermission.CreateRules),
        (HttpMethod.Put, Route("rules"), ApiPermission.EditRules),
        (HttpMethod.Delete, Route("rules/[^/]+"), ApiPermission.DeleteRules),

        (HttpMethod.Post, Route("alert_templates"), ApiPermission.ChangeTemplates),
        (HttpMethod.Put, Route("alert_templates"), ApiPermission.ChangeTemplates),

        (HttpMethod.Post, Route("devices"), ApiPermission.AddDevices),
        (HttpMethod.Patch, Route("devices/[^/]+"), ApiPermission.EditDevices),
        (HttpMethod.Patch, Route("devices/[^/]+/rename/[^/]+"), ApiPermission.EditDevices),
        (HttpMethod.Post, Route("devices/[^/]+/maintenance"), ApiPermission.EditDevices),
        (HttpMethod.Post, Route("devices/[^/]+/parents"), ApiPermission.EditDevices),
        (HttpMethod.Delete, Route("devices/[^/]+/parents"), ApiPermission.EditDevices),
        (HttpMethod.Delete, Route("devices/[^/]+"), ApiPermission.DeleteDevices),

        (HttpMethod.Post, Route("devicegroups"), ApiPermission.CreateGroups),
        (HttpMethod.Patch, Route("devicegroups/[^/]+"), ApiPermission.EditGroups),
        (HttpMethod.Post, Route("devicegroups/[^/]+/(devices|maintenance)"), ApiPermission.EditGroups),
        (HttpMethod.Delete, Route("devicegroups/[^/]+/devices"), ApiPermission.EditGroups),
        (HttpMethod.Delete, Route("devicegroups/[^/]+"), ApiPermission.DeleteGroups),

        (HttpMethod.Post, Route("port_groups"), ApiPermission.CreatePortGroups),
        (HttpMethod.Post, Route("port_groups/[^/]+/(assign|remove)"), ApiPermission.EditPortGroups),

        (HttpMethod.Patch, Route("ports/[^/]+/description"), ApiPermission.EditPorts),

        (HttpMethod.Post, Route("locations"), ApiPermission.CreateLocations),
        (HttpMethod.Patch, Route("locations/[^/]+"), ApiPermission.EditLocations),
        (HttpMethod.Post, Route("locations/[^/]+/maintenance"), ApiPermission.EditLocations),
        (HttpMethod.Delete, Route("locations/[^/]+"), ApiPermission.DeleteLocations),
    };

    /// <summary>
    /// Permissions whose LibreNMS policy method wants the item itself
    /// (AlertPolicy.update(User, Alert), and the same for device groups and
    /// locations) while the route checks only the type
    /// ("can:update,App\Models\Alert"). For an admin the check is skipped; for
    /// anyone else it crashes, so LibreNMS answers a bare 500 "Server Error"
    /// before the write runs, instead of a 403 (#51).
    /// </summary>
    private static readonly HashSet<ApiPermission> CheckCrashesForNonAdmins = new()
    {
        ApiPermission.AcknowledgeAlerts,
        ApiPermission.EditGroups,
        ApiPermission.DeleteGroups,
        ApiPermission.EditLocations,
        ApiPermission.DeleteLocations,
        ApiPermission.EditPortGroups,
        ApiPermission.EditPorts,
    };

    private readonly object _sync = new();
    private readonly HashSet<ApiPermission> _refused = new();

    // Refused for one item only - LibreNMS 26.10's per-resource checks (#9).
    private readonly HashSet<(ApiPermission Permission, string Resource)> _refusedItems = new();

    // Refused by LibreNMS's API's crashed check rather than the token (#294).
    private readonly HashSet<ApiPermission> _adminOnly = new();

    private Version? _serverVersion;

    /// <summary>
    /// The server's LibreNMS version, once known - from /system, or implied by
    /// the /faults route (26.10+). Decides whether a bare 500 on an
    /// acknowledgement can be LibreNMS's crashed permission check (#294),
    /// which 26.10.0 fixed (#9). Cleared with <see cref="Forget"/>.
    /// </summary>
    public Version? ServerVersion
    {
        get
        {
            lock (_sync)
            {
                return _serverVersion;
            }
        }
    }

    /// <summary>Records the server's version - the highest seen since the last <see cref="Forget"/>.</summary>
    public void NoteServerVersion(Version? version)
    {
        if (version is null)
        {
            return;
        }

        lock (_sync)
        {
            if (_serverVersion is null || version > _serverVersion)
            {
                _serverVersion = version;
            }
        }
    }

    /// <summary>LibreNMS 26.10.0 checks permissions per alert, device, group and location, and no longer crashes for non-admins.</summary>
    public bool HasPerResourceChecks => ServerVersion is { } version && version >= PerResourceChecksSince;

    /// <summary>LibreNMS 26.10.0 (librenms#20913, #20918, #20909).</summary>
    public static Version PerResourceChecksSince { get; } = new(26, 10, 0);

    /// <summary>Raised, on whichever thread made the request, when a permission is first refused or the list is forgotten.</summary>
    public event EventHandler? Changed;

    /// <summary>Whether the token can't do this anywhere - for turning a button off everywhere.</summary>
    public bool IsRefused(ApiPermission permission)
    {
        lock (_sync)
        {
            return _refused.Contains(permission);
        }
    }

    /// <summary>
    /// Whether this one request would be refused: the permission refused
    /// everywhere, or for this item (#9) - one device the account can't
    /// touch doesn't turn the action off for every other.
    /// </summary>
    public bool IsRefusedFor(HttpMethod method, string relativeUrl)
    {
        if (For(method, relativeUrl) is not { } permission)
        {
            return false;
        }

        lock (_sync)
        {
            return _refused.Contains(permission) || _refusedItems.Contains((permission, ResourceOf(relativeUrl)));
        }
    }

    /// <summary>Whether acknowledging or unmuting this alert or fault was refused, everywhere or for it alone.</summary>
    public bool IsAcknowledgeRefused(Models.AlertKey alert)
        => IsRefusedFor(HttpMethod.Put, (alert.Source == Models.AlertSource.Fault ? "faults/" : "alerts/") + alert.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// Remembers the permission behind a request that came back 403.
    /// Anything else - another status, a read, a route that isn't a write
    /// listed here - is ignored. True when this is news.
    /// </summary>
    public bool Learn(HttpMethod method, string relativeUrl, LibreNmsApiException exception)
    {
        if (!exception.IsPermissionDenied || For(method, relativeUrl) is not { } permission)
        {
            return false;
        }

        lock (_sync)
        {
            if (exception.IsAdminOnlyInApi)
            {
                _adminOnly.Add(permission);
            }

            // LibreNMS 26.10's handlers refuse one item ("Insufficient
            // permissions to update this alert") after the route let the
            // type through; that's about the item, not the token.
            var added = IsItemRefusal(exception)
                ? _refusedItems.Add((permission, ResourceOf(relativeUrl)))
                : _refused.Add(permission);
            if (!added)
            {
                return false;
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>
    /// Why a refused action is off - the token's permissions, or LibreNMS's
    /// API allowing it only for admins (#294).
    /// </summary>
    public string Reason(ApiPermission permission)
    {
        lock (_sync)
        {
            return _adminOnly.Contains(permission) ? DescribeAdminOnly(permission) : Describe(permission);
        }
    }

    /// <summary>Starts over - a new connection may be a different token, with different permissions.</summary>
    public void Forget()
    {
        lock (_sync)
        {
            _serverVersion = null;
            if (_refused.Count == 0 && _refusedItems.Count == 0)
            {
                return;
            }

            _refused.Clear();
            _refusedItems.Clear();
            _adminOnly.Clear();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// True for LibreNMS's crashed permission check (see
    /// <see cref="CheckCrashesForNonAdmins"/>): a bare 500 "Server Error" on
    /// one of those routes. A crash further into the write would look the
    /// same, but those handlers are plain database updates, so this is far
    /// likelier the check - which fails before anything changes. The
    /// transport turns it into the 403 it should have been.
    /// </summary>
    public static bool IsCrashedPermissionCheck(HttpMethod method, string relativeUrl, LibreNmsApiException exception)
        => exception.StatusCode == System.Net.HttpStatusCode.InternalServerError
           && string.Equals(exception.ServerMessage?.Trim(), "Server Error", StringComparison.Ordinal)
           && For(method, relativeUrl) is { } permission
           && CheckCrashesForNonAdmins.Contains(permission);

    /// <summary>
    /// <see cref="IsCrashedPermissionCheck(HttpMethod, string, LibreNmsApiException)"/>,
    /// but only on a server that can still have that bug: LibreNMS 26.10.0
    /// fixed it (#9), and 26.12.0 for port groups, so there a 500 is just a failure, never "only admins can".
    /// Nothing up to 26.12.2 fixes it for ports (#209).
    /// An unknown version keeps the old handling.
    /// </summary>
    public bool IsCrashedPermissionCheckOnThisServer(HttpMethod method, string relativeUrl, LibreNmsApiException exception)
        => IsCrashedPermissionCheck(method, relativeUrl, exception)
           && For(method, relativeUrl) switch
           {
               ApiPermission.EditPorts => true,
               ApiPermission.EditPortGroups => !(ServerVersion >= PortGroupChecksSince),
               _ => !HasPerResourceChecks,
           };

    /// <summary>LibreNMS 26.12.0 let the port group check run without a group; 26.11's source still wants one (#207).</summary>
    private static Version PortGroupChecksSince { get; } = new(26, 12, 0);

    /// <summary>A 403 from a 26.10 handler's own check on one item, rather than the route's check on the type.</summary>
    public static bool IsItemRefusal(LibreNmsApiException exception)
        => exception.ServerMessage is { } message
           && message.StartsWith("Insufficient permissions to ", StringComparison.OrdinalIgnoreCase)
           && (message.Contains(" this ", StringComparison.OrdinalIgnoreCase) || message.Contains(" the target ", StringComparison.OrdinalIgnoreCase));

    /// <summary>The item a write is about - its path without the query, "faults/9001". Unmuting is about the same alert as acknowledging it.</summary>
    public static string ResourceOf(string relativeUrl)
    {
        var path = relativeUrl.Split('?', 2)[0].Trim('/').ToLowerInvariant();
        return path.StartsWith("alerts/unmute/", StringComparison.Ordinal) || path.StartsWith("faults/unmute/", StringComparison.Ordinal)
            ? path.Replace("/unmute/", "/", StringComparison.Ordinal)
            : path;
    }

    /// <summary>The permission a write request needs, or null for a read or a route not listed.</summary>
    public static ApiPermission? For(HttpMethod method, string relativeUrl)
    {
        var path = relativeUrl.Split('?', 2)[0].Trim('/');

        foreach (var (routeMethod, route, permission) in Routes)
        {
            if (routeMethod == method && route.IsMatch(path))
            {
                return permission;
            }
        }

        return null;
    }

    /// <summary>
    /// Why the sensor list (<c>resources/sensors</c>) came back 403. Its
    /// check (SensorPolicy::viewAny) passes only LibreNMS's built-in user or
    /// admin role, or sensor.view/viewAll/update permissions LibreNMS doesn't
    /// define - so a custom role can't be given anything that lets it through
    /// (#294).
    /// </summary>
    public const string SensorsNeedUserRole =
        "LibreNMS's API only lets accounts with its built-in user or admin role load sensors. A LibreNMS admin can add the user role to this account.";

    /// <summary>Why a button is off: "Your API token isn't allowed to delete devices in LibreNMS."</summary>
    public static string Describe(ApiPermission permission) =>
        $"Your API token isn't allowed to {Verb(permission)} in LibreNMS.";

    /// <summary>
    /// Why a button is off when LibreNMS's API, not the token, refused it
    /// (#294): "LibreNMS's API only lets admins acknowledge alerts. You can
    /// still acknowledge alerts on the LibreNMS website."
    /// </summary>
    public static string DescribeAdminOnly(ApiPermission permission) =>
        $"LibreNMS's API only lets admins {Verb(permission)}. You can still {Verb(permission)} on the LibreNMS website.";

    private static string Verb(ApiPermission permission) => permission switch
    {
        ApiPermission.AcknowledgeAlerts => "acknowledge alerts",
        ApiPermission.CreateRules => "create alert rules",
        ApiPermission.EditRules => "edit alert rules",
        ApiPermission.DeleteRules => "delete alert rules",
        ApiPermission.ChangeTemplates => "create or edit alert templates",
        ApiPermission.AddDevices => "add devices",
        ApiPermission.EditDevices => "edit devices",
        ApiPermission.DeleteDevices => "delete devices",
        ApiPermission.CreateGroups => "create device groups",
        ApiPermission.EditGroups => "edit device groups",
        ApiPermission.DeleteGroups => "delete device groups",
        ApiPermission.CreateLocations => "create locations",
        ApiPermission.EditLocations => "edit locations",
        ApiPermission.DeleteLocations => "delete locations",
        ApiPermission.CreatePortGroups => "create port groups",
        ApiPermission.EditPortGroups => "add or remove ports in port groups",
        ApiPermission.EditPorts => "change port descriptions",
        _ => "do this",
    };

    private static Regex Route(string pattern) =>
        new("^" + pattern + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
}
