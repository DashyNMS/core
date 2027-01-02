using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopNMS.Core.Models;

/// <summary>A row from /api/v0/devices/{id}/ports - one network interface on one device.</summary>
public sealed class Port
{
    [JsonPropertyName("port_id")]
    public int PortId { get; set; }

    [JsonPropertyName("device_id")]
    public int DeviceId { get; set; }

    [JsonPropertyName("ifIndex")]
    public int? IfIndex { get; set; }

    [JsonPropertyName("ifName")]
    public string? IfName { get; set; }

    [JsonPropertyName("ifDescr")]
    public string? IfDescr { get; set; }

    /// <summary>
    /// The operator-set description, e.g. "uplink to core". Shown as a subtitle
    /// under the port's identity. Null while <see cref="IsDescriptionAwaitingPoll"/>,
    /// when LibreNMS holds "repoll" in its place.
    /// </summary>
    [JsonPropertyName("ifAlias")]
    public string? IfAlias
    {
        get;
        set
        {
            IsDescriptionAwaitingPoll = value == PortDescription.ClearedText;
            field = IsDescriptionAwaitingPoll ? null : value;
        }
    }

    /// <summary>The description was cleared in LibreNMS, which fills in the device's own at the next poll (#209).</summary>
    [JsonIgnore]
    public bool IsDescriptionAwaitingPoll { get; private set; }

    [JsonPropertyName("ifType")]
    public string? IfType { get; set; }

    /// <summary>Negotiated/configured link speed in bits per second.</summary>
    [JsonPropertyName("ifSpeed")]
    public long? IfSpeed { get; set; }

    [JsonPropertyName("ifDuplex")]
    public string? IfDuplex { get; set; }

    [JsonPropertyName("ifMtu")]
    public int? IfMtu { get; set; }

    [JsonPropertyName("ifPhysAddress")]
    public string? IfPhysAddress { get; set; }

    /// <summary>
    /// The port's own untagged/native VLAN (SNMP dot1qPvid). A trunk port's
    /// other tagged VLANs are not captured by this field - LibreNMS's own
    /// per-device-VLAN-membership endpoint (/devices/{id}/ports/vlan/{vlan})
    /// would cover those too, but errors out server-side on this install, so
    /// this is the reliable subset: which ports have a given VLAN as their
    /// access/native VLAN.
    /// </summary>
    [JsonPropertyName("ifVlan")]
    public int? IfVlan { get; set; }

    /// <summary>The VRF this interface is in - a <see cref="Vrf.Id"/>, or null/0 for none.</summary>
    [JsonPropertyName("ifVrf")]
    public int? IfVrf { get; set; }

    /// <summary>
    /// Every VLAN this interface carries and whether untagged (LibreNMS's
    /// <c>ports_vlans</c>, from the ports route's <c>with=vlans</c>) - trunk
    /// membership that <see cref="IfVlan"/> alone can't show. Empty when the
    /// device reports none, or on a LibreNMS too old to send it. See
    /// <see cref="Topology.VlanMembership"/>.
    /// </summary>
    [JsonPropertyName("vlans")]
    public List<PortVlanMembership> Vlans { get; set; } = new();

    /// <summary>"up", "down", "testing", "unknown", ... (RFC 1213 ifOperStatus).</summary>
    [JsonPropertyName("ifOperStatus")]
    public string? IfOperStatus { get; set; }

    /// <summary>Whether the interface is administratively enabled, independent of link state.</summary>
    [JsonPropertyName("ifAdminStatus")]
    public string? IfAdminStatus { get; set; }

    /// <summary>Inbound throughput, bytes per second, as last polled.</summary>
    [JsonPropertyName("ifInOctets_rate")]
    public double? IfInOctetsRate { get; set; }

    /// <summary>Outbound throughput, bytes per second, as last polled.</summary>
    [JsonPropertyName("ifOutOctets_rate")]
    public double? IfOutOctetsRate { get; set; }

    [JsonPropertyName("ifInErrors_delta")]
    public long? IfInErrorsDelta { get; set; }

    [JsonPropertyName("ifOutErrors_delta")]
    public long? IfOutErrorsDelta { get; set; }

    /// <summary>Inbound errors per second, as last polled.</summary>
    [JsonPropertyName("ifInErrors_rate")]
    public double? IfInErrorsRate { get; set; }

    [JsonPropertyName("ifOutErrors_rate")]
    public double? IfOutErrorsRate { get; set; }

    /// <summary>Unicast packets per second, as last polled.</summary>
    [JsonPropertyName("ifInUcastPkts_rate")]
    public double? IfInUcastPktsRate { get; set; }

    [JsonPropertyName("ifOutUcastPkts_rate")]
    public double? IfOutUcastPktsRate { get; set; }

    /// <summary>The switch's uptime (sysUpTime, hundredths of a second) when the port last changed state - with the switch's own uptime, how long it's been up or down.</summary>
    [JsonPropertyName("ifLastChange")]
    public long? IfLastChange { get; set; }

    /// <summary>Excluded from monitoring/alerting by an operator, independent of link state.</summary>
    [JsonPropertyName("ignore")]
    public bool Ignore { get; set; }

    [JsonPropertyName("disabled")]
    public bool Disabled { get; set; }

    [JsonPropertyName("deleted")]
    public bool Deleted { get; set; }

    /// <summary>
    /// How many MAC addresses this port's forwarding table holds - only set
    /// by /ports/mac/{mac} (<see cref="Api.IPortsApi.FindByLearnedMacAsync"/>).
    /// One means the host plugs in here; many means a shared segment or a
    /// link to another switch.
    /// </summary>
    [JsonPropertyName("fdb_entries_count")]
    public int? FdbEntriesCount { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalData { get; set; }

    /// <summary>
    /// The port's identity, preferring ifDescr then the SNMP ifName.
    /// <see cref="IfAlias"/> - the operator's own description - is
    /// deliberately not part of this: it belongs alongside as a subtitle, not
    /// as the primary name, the same way LibreNMS's own UI shows it.
    /// </summary>
    [JsonIgnore]
    public string DisplayName =>
        !string.IsNullOrWhiteSpace(IfDescr) ? IfDescr! :
        !string.IsNullOrWhiteSpace(IfName) ? IfName! :
        $"port {PortId}";

    [JsonIgnore]
    public bool IsUp => string.Equals(IfOperStatus, "up", StringComparison.OrdinalIgnoreCase);

    public override string ToString() => DisplayName;
}

/// <summary>One VLAN a port carries (a <c>ports_vlans</c> row) - see <see cref="Port.Vlans"/>.</summary>
public sealed class PortVlanMembership
{
    /// <summary>The 802.1Q VLAN number itself (not LibreNMS's internal VLAN row id).</summary>
    [JsonPropertyName("vlan")]
    public int Vlan { get; set; }

    /// <summary>True for the port's untagged (access/native) VLAN, false for one it carries tagged.</summary>
    [JsonPropertyName("untagged")]
    public bool Untagged { get; set; }
}
