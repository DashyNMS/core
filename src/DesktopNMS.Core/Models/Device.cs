using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopNMS.Core.Models;

/// <summary>
/// A row from /api/v0/devices. Present so the alert list can be enriched and so
/// a device view can be added without reworking the client.
/// </summary>
public sealed class Device
{
    [JsonPropertyName("device_id")]
    public int DeviceId { get; set; }

    [JsonPropertyName("hostname")]
    public string? Hostname { get; set; }

    [JsonPropertyName("sysName")]
    public string? SysName { get; set; }

    [JsonPropertyName("display")]
    public string? Display { get; set; }

    /// <summary>
    /// The editable override behind <see cref="Display"/> - a literal name or
    /// a "{{ $hostname }}"-style template LibreNMS itself resolves into
    /// <see cref="Display"/> server-side (see LibreNMS's own
    /// Device::regenerateDisplayName) whenever hostname/sysName/ip changes.
    /// Blank means LibreNMS falls back to its global default template.
    /// Saving a new <see cref="Display"/> value directly does nothing
    /// durable - it is recomputed from this field, not the other way round.
    /// </summary>
    [JsonPropertyName("display_template")]
    public string? DisplayTemplate { get; set; }

    [JsonPropertyName("ip")]
    public string? Ip { get; set; }

    [JsonPropertyName("os")]
    public string? Os { get; set; }

    /// <summary>
    /// The logo LibreNMS picked for this device, as a bare file name (hpe.svg)
    /// under the web root's images/logos/ - see Services.DeviceLogoCache.
    /// LooseStringConverter as with <see cref="Location"/>: it comes from the
    /// server, so an odd shape must not break the rest of the row.
    /// </summary>
    [JsonPropertyName("icon")]
    [JsonConverter(typeof(DesktopNMS.Core.Json.LooseStringConverter))]
    public string? Icon { get; set; }

    [JsonPropertyName("hardware")]
    public string? Hardware { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }

    /// <summary>
    /// LooseStringConverter because LibreNMS's geocoding feature can return
    /// this as a nested object (resolved coordinates) instead of a plain
    /// string, depending on server configuration - confirmed against a live
    /// instance, where a plain string-typed read of this field threw and
    /// broke every call that touches this device's row, not just Location's
    /// own display.
    /// </summary>
    [JsonPropertyName("location")]
    [JsonConverter(typeof(DesktopNMS.Core.Json.LooseStringConverter))]
    public string? Location { get; set; }

    /// <summary>The LibreNMS location this device belongs to - what the Geographical map groups devices into pins by.</summary>
    [JsonPropertyName("location_id")]
    public int? LocationId { get; set; }

    /// <summary>The location's coordinates, joined onto the device row by /devices (null when the location has none).</summary>
    [JsonPropertyName("lat")]
    [JsonConverter(typeof(DesktopNMS.Core.Json.LooseNullableDoubleConverter))]
    public double? Latitude { get; set; }

    [JsonPropertyName("lng")]
    [JsonConverter(typeof(DesktopNMS.Core.Json.LooseNullableDoubleConverter))]
    public double? Longitude { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("purpose")]
    public string? Purpose { get; set; }

    [JsonPropertyName("notes")]
    public string? Notes { get; set; }

    /// <summary>Forces <see cref="Location"/> to win over whatever the device's own sysLocation reports, instead of LibreNMS preferring sysLocation.</summary>
    [JsonPropertyName("override_sysLocation")]
    public bool? ReportedOverrideSysLocation { get; set; }

    /// <summary>Compatibility accessor; use ReportedOverrideSysLocation when an omitted value must remain unknown.</summary>
    [JsonIgnore]
    public bool OverrideSysLocation { get => ReportedOverrideSysLocation ?? false; set => ReportedOverrideSysLocation = value; }

    /// <summary>Which poller in a distributed-poller setup owns this device - see <see cref="Api.AddDeviceRequest.PollerGroup"/>.</summary>
    [JsonPropertyName("poller_group")]
    public int? ReportedPollerGroup { get; set; }

    /// <summary>Compatibility accessor; use ReportedPollerGroup when an omitted value must remain unknown.</summary>
    [JsonIgnore]
    public int PollerGroup { get => ReportedPollerGroup ?? 0; set => ReportedPollerGroup = value; }

    /// <summary>The raw SNMP system description, e.g. "Onyx,SN2010M,SWv3.10.4408" - a one-line hardware/firmware summary LibreNMS's own device page shows prominently at the top.</summary>
    [JsonPropertyName("sysDescr")]
    public string? SysDescr { get; set; }

    [JsonPropertyName("sysContact")]
    public string? Contact { get; set; }

    /// <summary>
    /// Forces <see cref="Contact"/> to win over whatever the device's own
    /// sysContact reports, mirroring <see cref="OverrideSysLocation"/>. Null
    /// when the server doesn't say: LibreNMS 26.10's device resource
    /// (librenms#20595) leaves it out, so it's unknown - never "off" - and
    /// must not be written back from a default (#8). See <see cref="IsSysContactOverrideKnown"/>.
    /// </summary>
    [JsonPropertyName("override_sysContact")]
    public bool? OverrideSysContact { get; set; }

    /// <summary>Whether <see cref="OverrideSysContact"/> was reported, so it can be shown and edited. When not, point to LibreNMS for that setting.</summary>
    [JsonIgnore]
    public bool IsSysContactOverrideKnown => OverrideSysContact is not null;

    /// <summary>Excludes this device from fleet-wide up/down availability figures without disabling polling or alerting for it - distinct from <see cref="Ignore"/>.</summary>
    [JsonPropertyName("ignore_status")]
    public bool? ReportedIgnoreStatus { get; set; }

    /// <summary>Compatibility accessor; use ReportedIgnoreStatus when an omitted value must remain unknown.</summary>
    [JsonIgnore]
    public bool IgnoreStatus { get => ReportedIgnoreStatus ?? false; set => ReportedIgnoreStatus = value; }

    /// <summary>The device's SNMP sysObjectID, e.g. ".1.3.6.1.4.1.33049.1.1.1.201015" - identifies the vendor/model MIB, mainly useful for cross-referencing against vendor documentation.</summary>
    [JsonPropertyName("sysObjectID")]
    public string? SysObjectId { get; set; }

    /// <summary>Hardware serial number, when the vendor's MIB exposes one - not every vendor does.</summary>
    [JsonPropertyName("serial")]
    public string? Serial { get; set; }

    /// <summary>Hostname(s) of whatever this device is recorded as depending on, comma-separated - most devices have none.</summary>
    [JsonPropertyName("dependency_parent_hostname")]
    public string? DependencyParentHostname { get; set; }

    /// <summary>
    /// The devices this one depends on (#219). Empty when it has none. Null
    /// when the response didn't say: only the device list carries them, and
    /// <c>GET devices/{id}</c> leaves them out, so null must never be shown or
    /// written back as "none". An id that isn't in the list is a device this
    /// account can't see.
    /// </summary>
    [JsonPropertyName("dependency_parent_id")]
    [JsonConverter(typeof(DesktopNMS.Core.Json.DeviceIdListConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<int>? ParentIds { get; set; }

    /// <summary>When LibreNMS first added this device.</summary>
    [JsonPropertyName("inserted")]
    public DateTime? Inserted { get; set; }

    /// <summary>When LibreNMS last ran full discovery (not just a poll) against this device.</summary>
    [JsonPropertyName("last_discovered")]
    public DateTime? LastDiscovered { get; set; }

    /// <summary>When LibreNMS last finished polling this device - "2026-10-01 08:12:41" (server time, no zone) or, from a Laravel datetime cast, "2026-10-01T08:12:41.000000Z" (UTC). Null if it has never been polled.</summary>
    [JsonPropertyName("last_polled")]
    public DateTime? LastPolled { get; set; }

    /// <summary>How long that last poll took, in seconds (a fraction, e.g. 1.70).</summary>
    [JsonPropertyName("last_polled_timetaken")]
    public double? LastPolledTimeTaken { get; set; }

    /// <summary>1 = up, 0 = down.</summary>
    [JsonPropertyName("status")]
    public bool? ReportedStatus { get; set; }

    /// <summary>Compatibility accessor; use ReportedStatus when an omitted value must remain unknown.</summary>
    [JsonIgnore]
    public bool Status { get => ReportedStatus ?? false; set => ReportedStatus = value; }

    [JsonPropertyName("disabled")]
    public bool? ReportedDisabled { get; set; }

    /// <summary>Compatibility accessor; use ReportedDisabled when an omitted value must remain unknown.</summary>
    [JsonIgnore]
    public bool Disabled { get => ReportedDisabled ?? false; set => ReportedDisabled = value; }

    [JsonPropertyName("ignore")]
    public bool? ReportedIgnore { get; set; }

    /// <summary>Compatibility accessor; use ReportedIgnore when an omitted value must remain unknown.</summary>
    [JsonIgnore]
    public bool Ignore { get => ReportedIgnore ?? false; set => ReportedIgnore = value; }

    [JsonPropertyName("uptime")]
    public long? ReportedUptime { get; set; }

    /// <summary>Compatibility accessor; use ReportedUptime when an omitted value must remain unknown.</summary>
    [JsonIgnore]
    public long Uptime { get => ReportedUptime ?? 0; set => ReportedUptime = value; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalData { get; set; }

    [JsonIgnore]
    public string BestName =>
        !string.IsNullOrWhiteSpace(Display) ? Display! :
        !string.IsNullOrWhiteSpace(SysName) ? SysName! :
        !string.IsNullOrWhiteSpace(Hostname) ? Hostname! :
        $"device {DeviceId}";

    /// <summary>
    /// The single state to show for this device. Disabled and ignored both take
    /// priority over the raw up/down reading, since a disabled device's stale
    /// "status" value says nothing about whether it is actually reachable.
    /// </summary>
    [JsonIgnore]
    public DeviceState State =>
        Disabled ? DeviceState.Disabled :
        Ignore ? DeviceState.Ignored :
        Status ? DeviceState.Up :
        DeviceState.Down;

    /// <summary>
    /// The state established by the returned flags. A hidden flag can change
    /// the interpretation of status, so incomplete flags never imply up or down.
    /// The legacy State accessor remains available for existing consumers.
    /// </summary>
    [JsonIgnore]
    public DeviceState ReportedState => ReportedDisabled == true ? DeviceState.Disabled
        : ReportedDisabled is null ? DeviceState.Unknown
        : ReportedIgnore == true ? DeviceState.Ignored
        : ReportedIgnore is null || ReportedStatus is null ? DeviceState.Unknown
        : ReportedStatus.Value ? DeviceState.Up : DeviceState.Down;

    public override string ToString() => BestName;
}
