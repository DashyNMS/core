using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Api;

/// <summary>
/// Alert endpoints of the LibreNMS API. On LibreNMS 26.10 and later every call
/// uses /faults (per-entity faults); on older servers, /alerts. Which one is
/// worked out once per connection - see <see cref="GetSourceAsync"/> - and
/// each returned <see cref="Alert"/> says which it is (<see cref="Alert.Source"/>).
/// </summary>
public interface IAlertsApi
{
    /// <summary>
    /// Whether this server lists per-entity faults (26.10+) or legacy alerts,
    /// by asking for an impossible state on /faults (an empty, cheap reply) -
    /// a 404 means the route doesn't exist yet. Any other failure, a 403
    /// included, is thrown rather than taken as "legacy", so a denied token
    /// never quietly falls back to the other endpoint.
    /// </summary>
    Task<AlertSource> GetSourceAsync(CancellationToken cancellationToken = default);

    /// <summary>GET /api/v0/faults, or /api/v0/alerts before 26.10.</summary>
    Task<IReadOnlyList<Alert>> ListAsync(AlertQuery? query = null, CancellationToken cancellationToken = default);

    /// <summary>GET /api/v0/faults/{id} (or alerts/{id}). Returns null when it no longer exists.</summary>
    Task<Alert?> GetAsync(int alertId, CancellationToken cancellationToken = default);

    /// <summary>
    /// PUT /api/v0/faults/{id} (or alerts/{id}). Moves it to state 2
    /// (acknowledged). On 26.10 LibreNMS may acknowledge every open fault for
    /// the same device and rule - see #6.
    /// </summary>
    /// <param name="note">Appended to the alert's note by the server, with your username and a timestamp.</param>
    /// <param name="untilClear">
    /// When true the acknowledgement holds until the alert clears. When false it
    /// is dropped as soon as the alert changes state, so it re-notifies.
    /// </param>
    Task AcknowledgeAsync(int alertId, string? note = null, bool untilClear = true, CancellationToken cancellationToken = default);

    /// <summary>PUT /api/v0/faults/unmute/{id} (or alerts/unmute/{id}). Returns it to state 1 (active).</summary>
    Task UnmuteAsync(int alertId, string? note = null, CancellationToken cancellationToken = default);
}

/// <summary>Alert rule endpoints.</summary>
public interface IAlertRulesApi
{
    /// <summary>GET /api/v0/rules</summary>
    Task<IReadOnlyList<AlertRule>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>GET /api/v0/rules/{id}</summary>
    Task<AlertRule?> GetAsync(int ruleId, CancellationToken cancellationToken = default);

    /// <summary>POST /api/v0/rules. <paramref name="request"/>.RuleId is ignored - always creates a new rule.</summary>
    Task CreateAsync(AlertRuleWriteRequest request, CancellationToken cancellationToken = default);

    /// <summary>PUT /api/v0/rules. <paramref name="request"/>.RuleId identifies which rule to update - LibreNMS's own edit_rule route takes the id in the body, not the URL.</summary>
    Task UpdateAsync(AlertRuleWriteRequest request, CancellationToken cancellationToken = default);

    /// <summary>DELETE /api/v0/rules/{id}.</summary>
    Task DeleteAsync(int ruleId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Alert template endpoints. Unlike <see cref="IAlertRulesApi"/>, LibreNMS's
/// API has no delete route for templates (confirmed live via the server's
/// own /api/v0 route map) - list/create/edit is the whole surface.
/// </summary>
public interface IAlertTemplatesApi
{
    /// <summary>GET /api/v0/alert_templates</summary>
    Task<IReadOnlyList<AlertTemplate>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>GET /api/v0/alert_templates/{id}</summary>
    Task<AlertTemplate?> GetAsync(int templateId, CancellationToken cancellationToken = default);

    /// <summary>POST /api/v0/alert_templates. <paramref name="request"/>.TemplateId is ignored - always creates a new template.</summary>
    Task CreateAsync(AlertTemplateWriteRequest request, CancellationToken cancellationToken = default);

    /// <summary>POST /api/v0/alert_templates with <paramref name="request"/>.TemplateId set - LibreNMS's own edit_alert_template route reuses the create route, addressed by that field rather than a distinct PUT/PATCH verb.</summary>
    Task UpdateAsync(AlertTemplateWriteRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Device endpoints.</summary>
public interface IDevicesApi
{
    /// <summary>GET /api/v0/devices</summary>
    Task<IReadOnlyList<Device>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>GET /api/v0/devices/{idOrHostname}</summary>
    Task<Device?> GetAsync(string idOrHostname, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/devices/{id}/maintenance. Whether the device currently sits
    /// inside an active maintenance window.
    /// </summary>
    /// <remarks>
    /// This is the only maintenance-related read the versioned LibreNMS API
    /// exposes: there is no endpoint to list, edit or cancel a maintenance
    /// window, only to create a new one and to ask this one boolean question
    /// per device. Checking every device therefore costs one request each;
    /// callers should batch with bounded concurrency and cache the result.
    /// </remarks>
    Task<bool> IsUnderMaintenanceAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST /api/v0/devices/{id}/maintenance. Schedules a maintenance window
    /// for this device - see <see cref="DeviceMaintenanceRequest"/>. Returns
    /// the server's own confirmation message. There is no corresponding
    /// cancel/delete route (see this interface's remarks on
    /// <see cref="IsUnderMaintenanceAsync"/>): once scheduled, a window can
    /// only be ended early from LibreNMS's own web UI.
    /// </summary>
    Task<string> ScheduleMaintenanceAsync(int deviceId, DeviceMaintenanceRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/devices/{id}/availability. Uptime percentage over four
    /// fixed windows (1 day, 7 days, 30 days, 1 year).
    /// </summary>
    Task<IReadOnlyList<AvailabilityWindow>> GetAvailabilityAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>GET /api/v0/devices/{id}/outages. Every downtime incident LibreNMS has recorded for the device.</summary>
    Task<IReadOnlyList<DeviceOutage>> GetOutagesAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/inventory/{id}/all - every ENTITY-MIB physical inventory
    /// row for the device in one call (#164). The route without /all only
    /// returns one level at a time, as LibreNMS's website expands its tree.
    /// </summary>
    Task<IReadOnlyList<InventoryEntry>> GetInventoryAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/devices/{id}/transceivers - the device's pluggable modules
    /// (#158), one request when the device is opened, never a fleet sweep.
    /// LibreNMS lists only the modules on ports this account may see. Null
    /// when the server has no such route (before LibreNMS 26.x), so an app can
    /// keep showing ordinary inventory instead; an empty list when it has none.
    /// Join them to readings with <see cref="Devices.TransceiverModules.Match"/>.
    /// An implementation that doesn't read them returns null.
    /// </summary>
    Task<IReadOnlyList<Transceiver>?> GetTransceiversAsync(int deviceId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<Transceiver>?>(null);

    /// <summary>
    /// GET /api/v0/devices/{id}/wireless-sensors - the device's wireless
    /// readings (#55): AP and client counts on a controller, signal and
    /// noise on a radio link. Empty for anything without a radio.
    /// </summary>
    Task<IReadOnlyList<WirelessSensor>> GetWirelessSensorsAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/devices/{id}/discover. Queues an on-demand rediscovery of
    /// the device - a GET despite the side effect, per LibreNMS's own API.
    /// There is no separate "poll now" endpoint; discovery is the closest the
    /// versioned API exposes. Returns the server's own confirmation message
    /// (e.g. "Device will be rediscovered") rather than waiting for the
    /// rediscovery itself to finish, which happens asynchronously on LibreNMS's side.
    /// </summary>
    Task<string> DiscoverAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST /api/v0/devices. Adds a new device - see <see cref="AddDeviceRequest"/>
    /// for what can be set. Only <see cref="AddDeviceRequest.Hostname"/> is
    /// required; LibreNMS tries each configured system SNMP credential in
    /// turn when none are given on the request itself.
    /// </summary>
    Task<AddDeviceResult> AddAsync(AddDeviceRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// PATCH /api/v0/devices/{id}. Updates one or more columns on the device
    /// (LibreNMS's own "update_device_field" endpoint) - e.g. location,
    /// purpose, notes. <paramref name="fields"/> maps LibreNMS's own column
    /// name to the new value; a null value clears that field.
    /// </summary>
    Task UpdateFieldsAsync(int deviceId, IReadOnlyDictionary<string, string?> fields, CancellationToken cancellationToken = default);

    /// <summary>
    /// PATCH /api/v0/devices/{id}/rename/{newHostname}. Changes the polled
    /// hostname/address itself - a distinct operation from
    /// <see cref="UpdateFieldsAsync"/>, since this is the identifier LibreNMS
    /// actually polls, not just a stored column. The device id is unchanged
    /// by a rename.
    /// </summary>
    Task RenameAsync(int deviceId, string newHostname, CancellationToken cancellationToken = default);

    /// <summary>
    /// DELETE /api/v0/devices/{id}. Permanently removes the device and its
    /// history from LibreNMS - there is no undo. Returns the server's own
    /// confirmation message.
    /// </summary>
    Task<string> DeleteAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/devices?type=device_id. The devices this one depends on,
    /// read afresh (#219): <see cref="GetAsync"/>'s route leaves them out. Read
    /// them this way just before adding one, because
    /// <see cref="SetParentsAsync"/> replaces the whole set. Empty when it has
    /// none; null when the device isn't there or the server doesn't say.
    /// </summary>
    Task<IReadOnlyList<int>?> GetParentIdsAsync(int deviceId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This client doesn't read a device's parents.");

    /// <summary>
    /// POST /api/v0/devices/{id}/parents. Replaces every parent the device
    /// has with these (#219), so adding one means sending the rest too. An
    /// empty set removes them all. A device can't be its own parent; LibreNMS
    /// doesn't check for longer loops, so ask
    /// <see cref="Topology.DeviceDependencies.WouldLoop"/> first. A refusal is
    /// a 403, and a server without the route a 404 (an unknown device is a 400).
    /// </summary>
    Task SetParentsAsync(int deviceId, IReadOnlyCollection<int> parentIds, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This client doesn't change a device's parents.");

    /// <summary>
    /// DELETE /api/v0/devices/{id}/parents. Removes these parents, or every
    /// one when <paramref name="parentIds"/> is null. Removing what isn't there
    /// succeeds: LibreNMS calls it an error, but the device ends up as asked.
    /// </summary>
    Task RemoveParentsAsync(int deviceId, IReadOnlyCollection<int>? parentIds = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This client doesn't change a device's parents.");
}

/// <summary>Distributed-poller group endpoints - see <see cref="AddDeviceRequest.PollerGroup"/>.</summary>
public interface IPollerGroupsApi
{
    /// <summary>GET /api/v0/poller_group. Every poller group configured on the instance - empty on a single-poller setup with none defined.</summary>
    Task<IReadOnlyList<PollerGroup>> ListAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Whether polling is keeping up (#206). LibreNMS 26.4 and later: an older
/// server answers 404. Listing pollers and reading the log are separate
/// permissions, so either can be refused (403) while the other works. Both
/// are thrown as <see cref="LibreNmsApiException"/>; an empty list means
/// LibreNMS answered and had none.
/// </summary>
public interface IPollersApi
{
    /// <summary>GET /api/v0/pollers. The cluster's nodes with their statistics, or the plain pollers when there is no cluster.</summary>
    Task<IReadOnlyList<Poller>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/pollers/log. When each device the account can see was last
    /// polled, slowest first. Disabled and ignored devices are left out.
    /// </summary>
    /// <param name="overdueOnly">
    /// Only devices LibreNMS calls overdue: not polled for 1.2 polling
    /// intervals, which only the server knows. It leaves out a device that has
    /// never been polled; the full list has those, with no <see cref="DevicePoll.LastPolled"/>.
    /// </param>
    Task<IReadOnlyList<DevicePoll>> ListDevicePollsAsync(bool overdueOnly = false, CancellationToken cancellationToken = default);
}

/// <summary>Instance-level endpoints.</summary>
public interface ISystemApi
{
    /// <summary>GET /api/v0/system. Doubles as the credential check.</summary>
    Task<SystemInfo> GetAsync(CancellationToken cancellationToken = default);
}

/// <summary>Sensor (health graph) endpoints.</summary>
public interface ISensorsApi
{
    /// <summary>
    /// GET /api/v0/resources/sensors. Unlike device maintenance status, this
    /// returns every sensor on every device in one call, so it is the one to
    /// use for a fleet-wide health view.
    /// </summary>
    Task<IReadOnlyList<Sensor>> ListAsync(CancellationToken cancellationToken = default);
}

/// <summary>Layer-2 neighbour discovery endpoints.</summary>
public interface ILinksApi
{
    /// <summary>
    /// GET /api/v0/devices/{id}/links. The neighbours LibreNMS has discovered
    /// (via LLDP/CDP/FDP/etc.) attached to this device's ports.
    /// </summary>
    Task<IReadOnlyList<NetworkLink>> ListForDeviceAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/resources/links. Every discovered link on every device in
    /// one call - what the network map (issue #56) is built from. Each
    /// connection between two monitored devices usually appears twice, once
    /// from each end (see <see cref="Topology.NetworkTopology"/>).
    /// </summary>
    Task<IReadOnlyList<NetworkLink>> ListAllAsync(CancellationToken cancellationToken = default);
}

/// <summary>Port (network interface) endpoints.</summary>
public interface IPortsApi
{
    /// <summary>
    /// GET /api/v0/devices/{id}/ports - one device's interfaces with
    /// everything the Ports tab shows, fetched on demand rather than by a
    /// shared poller.
    /// </summary>
    Task<IReadOnlyList<Port>> ListForDeviceAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/ports with just port_id, device_id, ifName, ifDescr
    /// and ifVrf - every port in the fleet, for naming the ends of the network
    /// map's links (see <see cref="Topology.NetworkTopology.Build"/>), the
    /// interfaces OSPF neighbours are on, and those in each VRF (#221). Checked
    /// live: about 1.4 MB for 9,000 ports, fine to fetch alongside the links.
    /// </summary>
    Task<IReadOnlyList<Port>> ListAllNamesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/ports with names plus status, speed, duplex, VLAN, MTU, last change, whether it's monitored, and traffic, error and packet rates -
    /// every port in the fleet, for the Access points page (#55) to show the
    /// state of each AP's switch port. Checked live: about 9,000 ports in
    /// 1.4 seconds.
    /// </summary>
    Task<IReadOnlyList<Port>> ListAllStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/devices/{id}/ip. Every IPv4/IPv6 address bound to any of
    /// the device's interfaces, keyed by <see cref="DeviceIpAddress.PortId"/>
    /// rather than returned per-port - a device can have several addresses
    /// on one interface (secondaries, HSRP/VRRP), or none at all on plenty
    /// (an access-only switchport, an unrouted management VLAN).
    /// </summary>
    Task<IReadOnlyList<DeviceIpAddress>> ListIpAddressesAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>GET /api/v0/ports/{id}. One port, or null when it no longer exists.</summary>
    Task<Port?> GetAsync(int portId, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/ports/{id}?with=statistics - one port as LibreNMS last
    /// polled it, for when the port is opened (#159, #174): its row, with its
    /// traffic, unicast and error rates, and its discards, broadcast and
    /// multicast both ways. One request for one port, never part of
    /// <see cref="ListForDeviceAsync"/>, whose route can't add them. The
    /// counters are <see cref="PortCounters.Unreported"/> before LibreNMS has
    /// polled them, or on a server that doesn't send them; null when the port
    /// no longer exists. A port this account may not see throws a 403.
    /// An implementation that doesn't read the counters returns
    /// <see cref="GetAsync"/>'s row with them unreported.
    /// </summary>
    async Task<PortStatistics?> GetStatisticsAsync(int portId, CancellationToken cancellationToken = default)
        => await GetAsync(portId, cancellationToken).ConfigureAwait(false) is { } port ? PortStatistics.Unreported(port) : null;

    /// <summary>
    /// GET /api/v0/ports/mac/{mac}. Every port whose forwarding table has
    /// learned <paramref name="mac"/>, with <see cref="Port.FdbEntriesCount"/>
    /// set - the fewest-MACs port first, usually the one the host plugs into.
    /// An unlearned MAC (a 404 upstream) is returned as empty.
    /// </summary>
    Task<IReadOnlyList<Port>> FindByLearnedMacAsync(string mac, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/ports/{id}/description, read afresh for an editor (#209).
    /// A refusal is a 403, a server without the route a 404, and a port that
    /// has gone or can't be seen <see cref="PortDescription.IsPortUnavailable"/>.
    /// </summary>
    Task<PortDescription> GetDescriptionAsync(int portId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This client doesn't read a port's description.");

    /// <summary>
    /// PATCH /api/v0/ports/{id}/description. Changes LibreNMS only, never the
    /// device, and stops LibreNMS replacing it from the device (#209). The text
    /// is trimmed. Blank, longer than <see cref="PortDescription.MaxLength"/>
    /// or <see cref="PortDescription.IsReserved"/> is an <see cref="ArgumentException"/>.
    /// Fails as <see cref="GetDescriptionAsync"/> does.
    /// </summary>
    Task SetDescriptionAsync(int portId, string description, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This client doesn't change a port's description.");

    /// <summary>
    /// PATCH /api/v0/ports/{id}/description with an empty one: LibreNMS fills in
    /// the device's own at the next poll (#209). Until then the port is
    /// <see cref="Port.IsDescriptionAwaitingPoll"/>. Fails as <see cref="GetDescriptionAsync"/> does.
    /// </summary>
    Task ClearDescriptionAsync(int portId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This client doesn't change a port's description.");
}

/// <summary>MAC address forwarding table (FDB) endpoints.</summary>
public interface IFdbApi
{
    /// <summary>GET /api/v0/devices/{id}/fdb. Every MAC address the switch has learned, and which port/VLAN it was seen on.</summary>
    Task<IReadOnlyList<FdbEntry>> ListForDeviceAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/resources/fdb/{mac} - every forwarding-table entry,
    /// fleet-wide, for one MAC address (12 hex digits, any case or
    /// separators). LibreNMS answers a MAC no switch has learned with a 404,
    /// which this returns as an empty list: no entry, not a failure.
    /// </summary>
    Task<IReadOnlyList<FdbEntry>> FindByMacAsync(string mac, CancellationToken cancellationToken = default);

    /// <summary>
    /// The vendor LibreNMS's OUI table names for <paramref name="mac"/>, from
    /// GET /api/v0/resources/fdb/{mac}/detail. Null when it has none, or no
    /// switch has learned the MAC (the endpoint only answers for learned ones).
    /// </summary>
    Task<string?> FindVendorAsync(string mac, CancellationToken cancellationToken = default);
}

/// <summary>ARP table endpoints.</summary>
public interface IArpApi
{
    /// <summary>
    /// GET /api/v0/resources/ip/arp/all?device={id}. Every IPv4-to-MAC
    /// mapping the device has resolved. Unlike most per-device endpoints,
    /// this one lives under /resources rather than /devices/{id} - LibreNMS's
    /// own API groups ARP by IP/network/MAC query first, device second.
    /// </summary>
    Task<IReadOnlyList<ArpEntry>> ListForDeviceAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/resources/ip/arp/{mac} - every ARP entry, fleet-wide, for
    /// one MAC address (12 hex digits, any case). How an LLDP neighbour that
    /// announces its MAC is traced to a monitored device's IP.
    /// </summary>
    Task<IReadOnlyList<ArpEntry>> FindByMacAsync(string mac, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/resources/ip/arp/all - every IPv4-to-MAC mapping in the
    /// fleet (checked live: about 9,500 entries in 1.4 seconds). How the
    /// Neighbours tab gives an IP to a neighbour LibreNMS doesn't monitor.
    /// </summary>
    Task<IReadOnlyList<ArpEntry>> ListAllAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/resources/ip/arp/{address} - every ARP entry, fleet-wide,
    /// for one IPv4 address. ARP is IPv4 only; LibreNMS's API has no
    /// equivalent for IPv6 neighbour discovery.
    /// </summary>
    Task<IReadOnlyList<ArpEntry>> FindByAddressAsync(System.Net.IPAddress address, CancellationToken cancellationToken = default);

    /// <summary>GET /api/v0/resources/ip/arp/{network}/{prefix} - every ARP entry, fleet-wide, inside one IPv4 network.</summary>
    Task<IReadOnlyList<ArpEntry>> FindInNetworkAsync(System.Net.IPAddress network, int prefixLength, CancellationToken cancellationToken = default);
}

/// <summary>IP network endpoints - the subnets LibreNMS has seen configured on monitored interfaces.</summary>
public interface IIpNetworksApi
{
    /// <summary>
    /// GET /api/v0/resources/ip/networks/{ipv4|ipv6}. Every network of one
    /// family. LibreNMS answers "none" with a 404, returned here as empty.
    /// </summary>
    Task<IReadOnlyList<IpNetwork>> ListAsync(System.Net.Sockets.AddressFamily family, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/resources/ip/networks/{id}/ip. The interface addresses
    /// LibreNMS has in one network - the monitored routers and hosts on it.
    /// An empty network (a 404 upstream) is returned as empty. IPv4 and IPv6
    /// networks are numbered separately and LibreNMS answers an id with both
    /// tables' addresses, so pass the network's <paramref name="family"/> to
    /// get only its own.
    /// </summary>
    Task<IReadOnlyList<IpNetworkAddress>> ListAddressesAsync(int networkId, System.Net.Sockets.AddressFamily? family = null, CancellationToken cancellationToken = default);
}

/// <summary>VLAN endpoints.</summary>
public interface IVlansApi
{
    /// <summary>
    /// GET /api/v0/resources/vlans. Every VLAN LibreNMS knows about, across
    /// every device - there is no per-device variant that also returns the
    /// internal <see cref="Vlan.VlanId"/> a caller would need to resolve
    /// <see cref="FdbEntry.VlanId"/> (the per-device /devices/{id}/vlans
    /// endpoint omits it), so this fetches the whole list and callers filter
    /// by <see cref="Vlan.DeviceId"/> themselves. Read forwarding-table VLANs
    /// through <see cref="DesktopNMS.Core.Devices.FdbVlanResolver"/>, which also
    /// handles 26.11's direct numbers.
    /// </summary>
    Task<IReadOnlyList<Vlan>> ListAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Port group endpoints (#207). LibreNMS has no route to rename or delete a
/// port group, so neither is here: apps send people to its website for those.
/// </summary>
public interface IPortGroupsApi
{
    /// <summary>
    /// GET /api/v0/port_groups. Every port group this account can see, or none -
    /// LibreNMS answers that with a 404, so it isn't mistaken for a server
    /// without the route, which still throws one.
    /// </summary>
    Task<IReadOnlyList<PortGroup>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/port_groups/{id}?full=1. The group's ports with their status,
    /// traffic and errors; empty for a group without any, or whose ports this
    /// account can't see. A group that has gone is a 404.
    /// </summary>
    Task<IReadOnlyList<Port>> GetPortsAsync(int groupId, CancellationToken cancellationToken = default);

    /// <summary>As <see cref="GetPortsAsync"/>, with only the ports' ids, for a caller that already has every port.</summary>
    Task<IReadOnlyList<int>> GetPortIdsAsync(int groupId, CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="GetPortIdsAsync"/> for each group, with bounded concurrency,
    /// by group id. A group LibreNMS refuses, or that went while this ran, is
    /// left out rather than given as empty, so show it as unknown.
    /// </summary>
    Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> GetPortIdsByGroupAsync(IReadOnlyList<PortGroup> groups, CancellationToken cancellationToken = default);

    /// <summary>POST /api/v0/port_groups. Creates an empty group and returns its id (null if the server doesn't say). A name in use is a 422 and a refusal a 403.</summary>
    Task<int?> CreateAsync(string name, string? description, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST /api/v0/port_groups/{id}/assign, for the ports that aren't in the
    /// group yet: LibreNMS fails the whole request over one that is, so the
    /// group is read first. Returns the ids added, and sends nothing when
    /// there are none.
    /// </summary>
    Task<IReadOnlyList<int>> AddPortsAsync(int groupId, IReadOnlyCollection<int> portIds, CancellationToken cancellationToken = default);

    /// <summary>POST /api/v0/port_groups/{id}/remove. Takes these ports out and leaves the rest; one that isn't in the group is ignored.</summary>
    Task RemovePortsAsync(int groupId, IReadOnlyCollection<int> portIds, CancellationToken cancellationToken = default);
}

/// <summary>Device group endpoints.</summary>
public interface IDeviceGroupsApi
{
    /// <summary>
    /// GET /api/v0/devicegroups. Every saved device group (dynamic or static)
    /// defined on the server, or none - LibreNMS answers that with a 404, so
    /// it isn't mistaken for a server without the route.
    /// </summary>
    Task<IReadOnlyList<DeviceGroup>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /api/v0/devices/{id}/groups. Every device group this one specific
    /// device belongs to - a device commonly belongs to more than one (e.g.
    /// both a site group and a role group). Cheap (one call), so this is
    /// what a single device's own view should use - see
    /// <see cref="GetMembershipByDeviceAsync"/> for the fleet-wide case.
    /// </summary>
    Task<IReadOnlyList<DeviceGroup>> ListForDeviceAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every group's membership as one reverse index (device id -> the names
    /// of every group it belongs to), for filtering a whole device list at
    /// once. There is no bulk fleet-wide "groups per device" endpoint (only
    /// the single-device <see cref="ListForDeviceAsync"/>, too many calls to
    /// use for every device in the fleet, and the group-centric
    /// GET /api/v0/devicegroups/{id}, used here instead), so this calls that
    /// once per group (see <see cref="ListAsync"/>) and merges the results.
    /// </summary>
    Task<IReadOnlyDictionary<int, IReadOnlyList<string>>> GetMembershipByDeviceAsync(CancellationToken cancellationToken = default);

    /// <summary>GET /api/v0/devicegroups/{id}. The device ids belonging to one specific group - used to pre-check a static group's members when opening it for editing.</summary>
    Task<IReadOnlyList<int>> GetMemberDeviceIdsAsync(int groupId, CancellationToken cancellationToken = default);

    /// <summary>Member count per group id, one <see cref="GetMemberDeviceIdsAsync"/> call per group with bounded concurrency - for the Groups tab's Devices column.</summary>
    Task<IReadOnlyDictionary<int, int>> GetMemberCountsAsync(IReadOnlyList<DeviceGroup> groups, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST /api/v0/devicegroups. Creates a new static (explicit device-list)
    /// group. <see cref="CreateDynamicAsync"/> creates one that LibreNMS fills
    /// by rule.
    /// </summary>
    Task CreateAsync(string name, string? description, IReadOnlyList<int> deviceIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// PATCH /api/v0/devicegroups/{currentName}. Addressed by the group's
    /// current name - <paramref name="newName"/> renames it via the request
    /// body, same convention as <see cref="IDevicesApi.RenameAsync"/> using a
    /// separate identifier for "where" versus "what it becomes". Like
    /// <see cref="CreateAsync"/>, always a static-group update. The name is
    /// sent only when it changes: LibreNMS refuses a group its own name as
    /// already taken (#220).
    /// </summary>
    Task UpdateAsync(string currentName, string newName, string? description, IReadOnlyList<int> deviceIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST /api/v0/devicegroups. Creates a group LibreNMS fills by
    /// <paramref name="rules"/>, and returns its id (null if the server
    /// doesn't say). Throws <see cref="ArgumentException"/> for rules that
    /// aren't <see cref="Alerting.DeviceGroupRules.IsComplete"/>. A name in
    /// use is a 422 and a refusal a 403.
    /// </summary>
    /// <remarks>
    /// A 500 can leave the group behind: LibreNMS saves it before it runs the
    /// rules, so ones its database rejects (a bad regular expression) fail
    /// only then. Read the list again before offering another try.
    /// </remarks>
    Task<int?> CreateDynamicAsync(string name, string? description, AlertConditionNode rules, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This client doesn't create dynamic device groups.");

    /// <summary>
    /// PATCH /api/v0/devicegroups/{id}. Changes a dynamic group's name,
    /// description and rules. Null <paramref name="rules"/> leaves them as
    /// they are, for a group whose rules <see cref="Alerting.DeviceGroupRules.Parse"/>
    /// can't read. Throws as <see cref="CreateDynamicAsync"/> does, and a group
    /// that has gone is a 404. After a 500 LibreNMS may have kept the new rules
    /// while the group's devices stayed as they were.
    /// </summary>
    Task UpdateDynamicAsync(DeviceGroup group, string newName, string? description, AlertConditionNode? rules, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This client doesn't change dynamic device groups.");

    /// <summary>
    /// POST /api/v0/devicegroups/{id}/devices. Adds devices to a static group
    /// and leaves its others alone, so members this account can't see are
    /// kept. LibreNMS answers 422 for a dynamic group.
    /// </summary>
    Task AddDevicesAsync(int groupId, IReadOnlyCollection<int> deviceIds, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This client doesn't add devices to a group.");

    /// <summary>DELETE /api/v0/devicegroups/{id}/devices. Takes devices out of a static group; any that aren't in it are ignored.</summary>
    Task RemoveDevicesAsync(int groupId, IReadOnlyCollection<int> deviceIds, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This client doesn't take devices out of a group.");

    /// <summary>
    /// POST /api/v0/devicegroups/{id}/maintenance. Schedules one maintenance
    /// window for the whole group and returns LibreNMS's confirmation. It
    /// covers whatever devices the group holds while it's active, so one
    /// that joins later is covered too, and LibreNMS accepts an empty group.
    /// As for a device, a window can't be listed or ended through the API.
    /// </summary>
    /// <remarks>
    /// A refusal is a 403. A group that has gone and a server without the
    /// route are both a 404: only the first has a
    /// <see cref="LibreNmsApiException.ServerMessage"/> naming the group.
    /// </remarks>
    Task<string> ScheduleMaintenanceAsync(int groupId, DeviceMaintenanceRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This client doesn't schedule maintenance for a group.");

    /// <summary>DELETE /api/v0/devicegroups/{name}. Works for a group of either type - deleting does not require understanding its rules.</summary>
    Task DeleteAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>
/// LibreNMS's own Locations resource - a named, geocoded site (see
/// <see cref="Location"/>). Distinct from <see cref="Device.Location"/>,
/// which is just a free-text column on the device itself: LibreNMS has no
/// bulk "assign these devices to this location" endpoint, so a device only
/// ends up "at" a location by having that exact name typed into its own
/// Location field (see <see cref="IDevicesApi.UpdateFieldsAsync"/>).
/// </summary>
public interface ILocationsApi
{
    /// <summary>GET /api/v0/resources/locations. Every location LibreNMS knows about.</summary>
    Task<IReadOnlyList<Location>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>POST /api/v0/locations/. Requires coordinates - LibreNMS has no "location with no coordinates" concept.</summary>
    Task CreateAsync(string name, double lat, double lng, bool fixedCoordinates, CancellationToken cancellationToken = default);

    /// <summary>
    /// PATCH /api/v0/locations/{id}: renames and/or moves a location.
    /// LibreNMS's edit_location applies every key sent
    /// (<c>$location->fill($request->all())</c>) and only location, lat and
    /// lng are fillable - so the name is always sent (a missing one used to
    /// go as null and wipe it, #169), and "fixed coordinates" can't be
    /// changed after a location is created.
    /// </summary>
    Task UpdateAsync(int id, string name, double lat, double lng, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST /api/v0/locations/{id}/maintenance. Schedules one maintenance
    /// window for every device at the location, with the same rules and
    /// errors as <see cref="IDeviceGroupsApi.ScheduleMaintenanceAsync"/>. A
    /// location this account can't see is a 404, as one that has gone is.
    /// </summary>
    Task<string> ScheduleMaintenanceAsync(int locationId, DeviceMaintenanceRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This client doesn't schedule maintenance for a location.");

    /// <summary>DELETE /api/v0/locations/{id}.</summary>
    Task DeleteAsync(int id, CancellationToken cancellationToken = default);
}

/// <summary>
/// CPU/memory/disk endpoints. LibreNMS keeps these in separate tables from
/// <see cref="Sensor"/> and has no fleet-wide listing for them either - like
/// <see cref="ILinksApi"/> and <see cref="IPortsApi"/>, each is fetched on
/// demand for one device at a time.
/// </summary>
public interface IDeviceHealthApi
{
    /// <summary>
    /// GET /api/v0/devices/{id}/health/processor(/{sensor_id}). LibreNMS's
    /// list call for a health type only returns each sensor's id and
    /// description - the actual reading needs a second call per id, which
    /// this issues concurrently (bounded) rather than one by one.
    /// </summary>
    Task<IReadOnlyList<ProcessorSensor>> ListProcessorsAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>GET /api/v0/devices/{id}/health/mempool(/{sensor_id}) - see <see cref="ListProcessorsAsync"/>.</summary>
    Task<IReadOnlyList<MempoolSensor>> ListMempoolsAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>GET /api/v0/devices/{id}/health/storage(/{sensor_id}) - see <see cref="ListProcessorsAsync"/>.</summary>
    Task<IReadOnlyList<StorageVolume>> ListStorageAsync(int deviceId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Routing data for one device (#53) or for every device this account can see
/// (#221): BGP sessions, OSPF/OSPFv3 neighbours and VRFs. LibreNMS answers
/// "none" differently per route - an empty list, a 404 ("VRFs do not exist")
/// or a 500 ("Error retrieving ospfv3_nbrs") - so every method here turns
/// "none" into an empty list and only throws for a real failure: a 403 when
/// the account may not see routing, and any other 404 when the server has no
/// such route. BGP is allowed separately from OSPF and VRFs, so one can be
/// refused while the others answer.
/// </summary>
public interface IRoutingApi
{
    /// <summary>GET /api/v0/bgp?hostname={id}.</summary>
    Task<IReadOnlyList<BgpSession>> ListBgpSessionsAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>GET /api/v0/ospf?hostname={id}.</summary>
    Task<IReadOnlyList<OspfNeighbour>> ListOspfNeighboursAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>GET /api/v0/ospfv3?hostname={id} - a 500 when there are none.</summary>
    Task<IReadOnlyList<Ospfv3Neighbour>> ListOspfv3NeighboursAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>GET /api/v0/routing/vrf?hostname={id} - a 404 when there are none.</summary>
    Task<IReadOnlyList<Vrf>> ListVrfsAsync(int deviceId, CancellationToken cancellationToken = default);

    /// <summary>GET /api/v0/bgp - every device's sessions in one request, or those matching <paramref name="filter"/>.</summary>
    Task<IReadOnlyList<BgpSession>> ListAllBgpSessionsAsync(BgpSessionFilter? filter = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This client doesn't read the whole network's routing.");

    /// <summary>GET /api/v0/ospf - every device's neighbours in one request.</summary>
    Task<IReadOnlyList<OspfNeighbour>> ListAllOspfNeighboursAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This client doesn't read the whole network's routing.");

    /// <summary>GET /api/v0/ospfv3 - every device's neighbours in one request.</summary>
    Task<IReadOnlyList<Ospfv3Neighbour>> ListAllOspfv3NeighboursAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This client doesn't read the whole network's routing.");

    /// <summary>GET /api/v0/routing/vrf - every device's VRFs in one request.</summary>
    Task<IReadOnlyList<Vrf>> ListAllVrfsAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This client doesn't read the whole network's routing.");
}
