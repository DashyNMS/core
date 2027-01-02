using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using DesktopNMS.Core.Json;
using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Api;

/// <summary>Implementation of <see cref="IAlertsApi"/> over <see cref="ILibreNmsTransport"/>.</summary>
internal sealed class AlertsApi : IAlertsApi
{
    /// <summary>No alert has this state, so /faults answers with an empty list - the cheapest way to see whether the route exists.</summary>
    internal const string ProbeUrl = "faults?state=-1";

    private readonly ILibreNmsTransport _transport;
    private readonly SemaphoreSlim _probeLock = new(1, 1);
    private (LibreNmsConnection? Connection, AlertSource Source)? _detected;

    public AlertsApi(ILibreNmsTransport transport) => _transport = transport;

    public async Task<AlertSource> GetSourceAsync(CancellationToken cancellationToken = default)
    {
        var connection = _transport.Connection;
        if (_detected is { } known && ReferenceEquals(known.Connection, connection))
        {
            return known.Source;
        }

        await _probeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_detected is { } again && ReferenceEquals(again.Connection, connection))
            {
                return again.Source;
            }

            AlertSource source;
            try
            {
                await _transport.GetCollectionAsync<Alert>(ProbeUrl, "alerts", cancellationToken).ConfigureAwait(false);
                source = AlertSource.Fault;

                // /faults only exists from 26.10.0, which checks permissions per resource (#9).
                _transport.Permissions?.NoteServerVersion(ApiPermissions.PerResourceChecksSince);
            }
            catch (LibreNmsApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // No /faults route: LibreNMS before 26.10. Anything else - a
                // 403 above all - is thrown, never taken as "use /alerts".
                source = AlertSource.Alert;
            }

            _detected = (connection, source);
            return source;
        }
        finally
        {
            _probeLock.Release();
        }
    }

    public async Task<IReadOnlyList<Alert>> ListAsync(AlertQuery? query = null, CancellationToken cancellationToken = default)
    {
        var source = await GetSourceAsync(cancellationToken).ConfigureAwait(false);
        var url = (query ?? AlertQuery.Open).ToRelativeUrl(Path(source));
        var alerts = await _transport.GetCollectionAsync<Alert>(url, "alerts", cancellationToken).ConfigureAwait(false);
        return Mark(alerts, source);
    }

    public async Task<Alert?> GetAsync(int alertId, CancellationToken cancellationToken = default)
    {
        var source = await GetSourceAsync(cancellationToken).ConfigureAwait(false);
        var url = Path(source) + "/" + alertId.ToString(CultureInfo.InvariantCulture);
        var alerts = await _transport.GetCollectionAsync<Alert>(url, "alerts", cancellationToken).ConfigureAwait(false);
        return alerts.Count > 0 ? Mark(alerts, source)[0] : null;
    }

    private static string Path(AlertSource source) => source == AlertSource.Fault ? "faults" : "alerts";

    /// <summary>
    /// Tags each row with where it came from. A row carrying fault columns is
    /// a fault whatever the endpoint - belt and braces should /alerts ever
    /// answer with faults on a server the probe saw as legacy.
    /// </summary>
    private IReadOnlyList<Alert> Mark(IReadOnlyList<Alert> alerts, AlertSource source)
    {
        if (source == AlertSource.Alert && alerts.Any(a => a.EntityKey is not null))
        {
            source = AlertSource.Fault;
            _detected = (_transport.Connection, source);
        }

        foreach (var alert in alerts)
        {
            alert.Source = source;
        }

        return alerts;
    }

    public async Task AcknowledgeAsync(int alertId, string? note = null, bool untilClear = true, CancellationToken cancellationToken = default)
    {
        // The server dereferences both fields unconditionally, so always send them.
        var body = new AcknowledgeRequest
        {
            Note = note ?? string.Empty,
            UntilClear = untilClear,
        };

        var path = Path(await GetSourceAsync(cancellationToken).ConfigureAwait(false));
        using var response = await _transport
            .SendAsync(HttpMethod.Put, path + "/" + alertId.ToString(CultureInfo.InvariantCulture), body, cancellationToken)
            .ConfigureAwait(false);
        ThrowIfMissing(response, alertId);
    }

    public async Task UnmuteAsync(int alertId, string? note = null, CancellationToken cancellationToken = default)
    {
        var body = new UnmuteRequest { Note = note ?? string.Empty };

        var path = Path(await GetSourceAsync(cancellationToken).ConfigureAwait(false));
        using var response = await _transport
            .SendAsync(HttpMethod.Put, path + "/unmute/" + alertId.ToString(CultureInfo.InvariantCulture), body, cancellationToken)
            .ConfigureAwait(false);
        ThrowIfMissing(response, alertId);
    }

    /// <summary>
    /// LibreNMS answers a write to a missing alert - or one where nothing
    /// changed - with HTTP 200 and "No Alert by that ID" (#6). That's not a
    /// success, so it's thrown as a 404.
    /// </summary>
    private static void ThrowIfMissing(JsonDocument response, int alertId)
    {
        if (response.RootElement.ValueKind == JsonValueKind.Object
            && response.RootElement.TryGetProperty("message", out var message)
            && message.ValueKind == JsonValueKind.String
            && message.GetString() is { } text
            && text.StartsWith("No alert by that ID", StringComparison.OrdinalIgnoreCase))
        {
            throw new LibreNmsApiException($"Alert {alertId} no longer exists.", System.Net.HttpStatusCode.NotFound, text);
        }
    }
}

/// <summary>Implementation of <see cref="IAlertRulesApi"/>.</summary>
internal sealed class AlertRulesApi : IAlertRulesApi
{
    private readonly ILibreNmsTransport _transport;

    public AlertRulesApi(ILibreNmsTransport transport) => _transport = transport;

    public Task<IReadOnlyList<AlertRule>> ListAsync(CancellationToken cancellationToken = default)
        => _transport.GetCollectionAsync<AlertRule>("rules", "rules", cancellationToken);

    public async Task<AlertRule?> GetAsync(int ruleId, CancellationToken cancellationToken = default)
    {
        var url = "rules/" + ruleId.ToString(CultureInfo.InvariantCulture);
        var rules = await _transport.GetCollectionAsync<AlertRule>(url, "rules", cancellationToken).ConfigureAwait(false);
        return rules.Count > 0 ? rules[0] : null;
    }

    public async Task CreateAsync(AlertRuleWriteRequest request, CancellationToken cancellationToken = default)
    {
        using var _ = await _transport.SendAsync(HttpMethod.Post, "rules", body: request, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateAsync(AlertRuleWriteRequest request, CancellationToken cancellationToken = default)
    {
        using var _ = await _transport.SendAsync(HttpMethod.Put, "rules", body: request, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(int ruleId, CancellationToken cancellationToken = default)
    {
        var url = "rules/" + ruleId.ToString(CultureInfo.InvariantCulture);
        using var _ = await _transport.SendAsync(HttpMethod.Delete, url, cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Implementation of <see cref="IAlertTemplatesApi"/>.</summary>
internal sealed class AlertTemplatesApi : IAlertTemplatesApi
{
    private readonly ILibreNmsTransport _transport;

    public AlertTemplatesApi(ILibreNmsTransport transport) => _transport = transport;

    public Task<IReadOnlyList<AlertTemplate>> ListAsync(CancellationToken cancellationToken = default)
        => _transport.GetCollectionAsync<AlertTemplate>("alert_templates", "alert_templates", cancellationToken);

    public async Task<AlertTemplate?> GetAsync(int templateId, CancellationToken cancellationToken = default)
    {
        var url = "alert_templates/" + templateId.ToString(CultureInfo.InvariantCulture);
        var templates = await _transport.GetCollectionAsync<AlertTemplate>(url, "alert_templates", cancellationToken).ConfigureAwait(false);
        return templates.Count > 0 ? templates[0] : null;
    }

    public async Task CreateAsync(AlertTemplateWriteRequest request, CancellationToken cancellationToken = default)
    {
        using var _ = await _transport.SendAsync(HttpMethod.Post, "alert_templates", body: request, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateAsync(AlertTemplateWriteRequest request, CancellationToken cancellationToken = default)
    {
        using var _ = await _transport.SendAsync(HttpMethod.Post, "alert_templates", body: request, cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Implementation of <see cref="IDevicesApi"/>.</summary>
internal sealed class DevicesApi : IDevicesApi
{
    private readonly ILibreNmsTransport _transport;

    public DevicesApi(ILibreNmsTransport transport) => _transport = transport;

    public Task<IReadOnlyList<Device>> ListAsync(CancellationToken cancellationToken = default)
        => _transport.GetCollectionAsync<Device>("devices", "devices", cancellationToken);

    public async Task<Device?> GetAsync(string idOrHostname, CancellationToken cancellationToken = default)
    {
        var url = "devices/" + Uri.EscapeDataString(idOrHostname);
        var devices = await _transport.GetCollectionAsync<Device>(url, "devices", cancellationToken).ConfigureAwait(false);
        return devices.Count > 0 ? devices[0] : null;
    }

    public async Task<bool> IsUnderMaintenanceAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        var url = "devices/" + deviceId.ToString(CultureInfo.InvariantCulture) + "/maintenance";
        using var document = await _transport.SendAsync(HttpMethod.Get, url, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!document.RootElement.TryGetProperty("is_under_maintenance", out var element))
        {
            return false;
        }

        // Reuse the same tolerant bool parsing as every other endpoint in this
        // client, in case this ever arrives as "1"/"0" like other columns do.
        return JsonSerializer.Deserialize<bool>(element.GetRawText(), LibreNmsJson.Options);
    }

    public Task<string> ScheduleMaintenanceAsync(int deviceId, DeviceMaintenanceRequest request, CancellationToken cancellationToken = default)
        => MaintenanceScheduling.PostAsync(_transport, "devices", deviceId, request, cancellationToken);

    public Task<IReadOnlyList<AvailabilityWindow>> GetAvailabilityAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        var url = "devices/" + deviceId.ToString(CultureInfo.InvariantCulture) + "/availability";
        return _transport.GetCollectionAsync<AvailabilityWindow>(url, "availability", cancellationToken);
    }

    public Task<IReadOnlyList<DeviceOutage>> GetOutagesAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        var url = "devices/" + deviceId.ToString(CultureInfo.InvariantCulture) + "/outages";
        return _transport.GetCollectionAsync<DeviceOutage>(url, "outages", cancellationToken);
    }

    public Task<IReadOnlyList<InventoryEntry>> GetInventoryAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        // The {hostname} route segment takes an all-digits value as a device id.
        var url = "inventory/" + deviceId.ToString(CultureInfo.InvariantCulture) + "/all";
        return _transport.GetCollectionAsync<InventoryEntry>(url, "inventory", cancellationToken);
    }

    public async Task<IReadOnlyList<Transceiver>?> GetTransceiversAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        var url = "devices/" + deviceId.ToString(CultureInfo.InvariantCulture) + "/transceivers";
        try
        {
            return await _transport.GetCollectionAsync<Transceiver>(url, "transceivers", cancellationToken).ConfigureAwait(false);
        }
        catch (LibreNmsApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // A server with the route answers an unknown device with an empty
            // list, so a 404 means an older one, whose devices/{id}/{type}
            // graph route took the request ("Invalid Graph").
            return null;
        }
    }

    public Task<IReadOnlyList<WirelessSensor>> GetWirelessSensorsAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        var url = "devices/" + deviceId.ToString(CultureInfo.InvariantCulture) + "/wireless-sensors";
        // LibreNMS answers a device without any with a 404, not an empty list.
        return NoneFound.AsEmpty(
            _transport.GetCollectionAsync<WirelessSensor>(url, "wireless_sensors", cancellationToken),
            System.Net.HttpStatusCode.NotFound,
            "No wireless sensors found");
    }

    public async Task<string> DiscoverAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        var url = "devices/" + deviceId.ToString(CultureInfo.InvariantCulture) + "/discover";
        using var document = await _transport.SendAsync(HttpMethod.Get, url, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (document.RootElement.TryGetProperty("result", out var result)
            && result.TryGetProperty("message", out var message)
            && message.GetString() is { Length: > 0 } text)
        {
            return text;
        }

        return "Device will be rediscovered.";
    }

    public async Task<AddDeviceResult> AddAsync(AddDeviceRequest request, CancellationToken cancellationToken = default)
    {
        using var document = await _transport.SendAsync(HttpMethod.Post, "devices", body: request, cancellationToken: cancellationToken).ConfigureAwait(false);

        var message = document.RootElement.TryGetProperty("message", out var messageElement)
            && messageElement.ValueKind == JsonValueKind.String
            && messageElement.GetString() is { Length: > 0 } text
                ? text
                : "Device added.";

        int? deviceId = null;
        if (document.RootElement.TryGetProperty("devices", out var devices)
            && devices.ValueKind == JsonValueKind.Array
            && devices.GetArrayLength() > 0
            && devices[0].TryGetProperty("device_id", out var idElement))
        {
            deviceId = JsonSerializer.Deserialize<int?>(idElement.GetRawText(), LibreNmsJson.Options);
        }

        return new AddDeviceResult(message, deviceId);
    }

    public async Task UpdateFieldsAsync(int deviceId, IReadOnlyDictionary<string, string?> fields, CancellationToken cancellationToken = default)
    {
        var url = "devices/" + deviceId.ToString(CultureInfo.InvariantCulture);
        var request = new UpdateDeviceFieldsRequest
        {
            Field = fields.Keys.ToArray(),
            Data = fields.Values.ToArray(),
        };

        // Response is a bare JSON array (unlike almost every other endpoint's
        // object envelope), e.g. [{"status":"ok","message":"..."}] - nothing
        // here needs its content, since SendAsync already throws on a
        // non-success HTTP status.
        using var _ = await _transport.SendAsync(HttpMethod.Patch, url, body: request, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task RenameAsync(int deviceId, string newHostname, CancellationToken cancellationToken = default)
    {
        var url = "devices/" + deviceId.ToString(CultureInfo.InvariantCulture) + "/rename/" + Uri.EscapeDataString(newHostname);

        try
        {
            using var _ = await _transport.SendAsync(HttpMethod.Patch, url, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (LibreNmsApiException renameException)
        {
            // Confirmed against a live instance: this endpoint sometimes
            // renames the device successfully while still reporting failure
            // to this client - a malformed (non-JSON) body on an otherwise
            // successful request, or even an HTTP 500 after the rename had
            // already committed server-side. Guessing from the status code
            // alone was not reliable enough (both shapes have been observed
            // for a rename that did go through), so this re-reads the device
            // directly and only re-throws if the hostname genuinely did not
            // change to what was requested.
            //
            // The verification read can itself fail for an unrelated reason
            // (also confirmed live: a device whose Location LibreNMS's own
            // geocoding feature had resolved to an object instead of a plain
            // string, tripping a completely different deserialisation error)
            // - caught explicitly by name (renameException, not a bare
            // throw;) so a failure here re-raises the original rename
            // failure rather than a confusing second error about something
            // the caller never asked about.
            Device? confirmed;
            try
            {
                confirmed = await GetAsync(deviceId.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
            }
            catch (LibreNmsApiException)
            {
                ExceptionDispatchInfo.Capture(renameException).Throw();
                return;
            }

            if (confirmed is null || !string.Equals(confirmed.Hostname, newHostname, StringComparison.OrdinalIgnoreCase))
            {
                ExceptionDispatchInfo.Capture(renameException).Throw();
            }
        }
    }

    public async Task<string> DeleteAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        var url = "devices/" + deviceId.ToString(CultureInfo.InvariantCulture);
        using var document = await _transport.SendAsync(HttpMethod.Delete, url, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (document.RootElement.TryGetProperty("message", out var messageElement)
            && messageElement.ValueKind == JsonValueKind.String
            && messageElement.GetString() is { Length: > 0 } text)
        {
            return text;
        }

        return "Device deleted.";
    }

    public async Task<IReadOnlyList<int>?> GetParentIdsAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        var url = "devices?type=device_id&query=" + deviceId.ToString(CultureInfo.InvariantCulture);
        var devices = await _transport.GetCollectionAsync<Device>(url, "devices", cancellationToken).ConfigureAwait(false);
        return devices.FirstOrDefault(d => d.DeviceId == deviceId)?.ParentIds;
    }

    public async Task SetParentsAsync(int deviceId, IReadOnlyCollection<int> parentIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parentIds);
        if (parentIds.Contains(deviceId))
        {
            throw new ArgumentException("A device can't be its own parent.", nameof(parentIds));
        }

        if (parentIds.Count == 0)
        {
            // POST has no way to say "none": an empty list is a 400.
            await RemoveParentsAsync(deviceId, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var _ = await _transport.SendAsync(HttpMethod.Post, ParentsUrl(deviceId), new DeviceParentsRequest(parentIds), cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveParentsAsync(int deviceId, IReadOnlyCollection<int>? parentIds = null, CancellationToken cancellationToken = default)
    {
        // LibreNMS reads an empty list as "all of them", which is not what
        // removing none of them means.
        if (parentIds is { Count: 0 })
        {
            return;
        }

        // "0" on its own reads as empty in PHP too, so it would also remove them all.
        if (parentIds?.Any(id => id <= 0) == true)
        {
            throw new ArgumentOutOfRangeException(nameof(parentIds), "Device ids are positive.");
        }

        try
        {
            using var _ = await _transport.SendAsync(HttpMethod.Delete, ParentsUrl(deviceId), parentIds is null ? null : new DeviceParentsRequest(parentIds), cancellationToken).ConfigureAwait(false);
        }
        catch (LibreNmsApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.BadRequest
                                              && ex.ServerMessage?.StartsWith("Device dependency cannot be deleted", StringComparison.OrdinalIgnoreCase) == true)
        {
            // Its answer when nothing was removed: unknown devices get other messages.
        }
    }

    private static string ParentsUrl(int deviceId) => "devices/" + deviceId.ToString(CultureInfo.InvariantCulture) + "/parents";
}

/// <summary>The body of both parent writes: LibreNMS takes the ids as one comma-separated string, not an array.</summary>
internal sealed class DeviceParentsRequest(IEnumerable<int> parentIds)
{
    [System.Text.Json.Serialization.JsonPropertyName("parent_ids")]
    public string ParentIds { get; } = string.Join(',', parentIds.Distinct().Select(id => id.ToString(CultureInfo.InvariantCulture)));
}

internal sealed class UpdateDeviceFieldsRequest
{
    [System.Text.Json.Serialization.JsonPropertyName("field")]
    public string[] Field { get; set; } = Array.Empty<string>();

    [System.Text.Json.Serialization.JsonPropertyName("data")]
    public string?[] Data { get; set; } = Array.Empty<string?>();
}

/// <summary>Implementation of <see cref="ISensorsApi"/>.</summary>
internal sealed class SensorsApi : ISensorsApi
{
    private readonly ILibreNmsTransport _transport;

    public SensorsApi(ILibreNmsTransport transport) => _transport = transport;

    public Task<IReadOnlyList<Sensor>> ListAsync(CancellationToken cancellationToken = default)
        => _transport.GetCollectionAsync<Sensor>("resources/sensors", "sensors", cancellationToken);
}

/// <summary>Implementation of <see cref="ILinksApi"/>.</summary>
internal sealed class LinksApi : ILinksApi
{
    private readonly ILibreNmsTransport _transport;

    public LinksApi(ILibreNmsTransport transport) => _transport = transport;

    public Task<IReadOnlyList<NetworkLink>> ListForDeviceAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        var url = "devices/" + deviceId.ToString(CultureInfo.InvariantCulture) + "/links";
        return _transport.GetCollectionAsync<NetworkLink>(url, "links", cancellationToken);
    }

    public Task<IReadOnlyList<NetworkLink>> ListAllAsync(CancellationToken cancellationToken = default)
        => _transport.GetCollectionAsync<NetworkLink>("resources/links", "links", cancellationToken);
}

/// <summary>Implementation of <see cref="IPortsApi"/>.</summary>
internal sealed class PortsApi : IPortsApi
{
    /// <summary>
    /// Without an explicit "columns" query parameter, LibreNMS's ports-for-device
    /// endpoint returns only ifName per port - confirmed by inspecting the raw
    /// response, not documented behaviour worth relying on from memory alone.
    /// Everything the Ports tab shows has to be asked for by name.
    /// </summary>
    private const string Columns =
        "port_id,device_id,ifIndex,ifName,ifDescr,ifAlias,ifType,ifSpeed,ifDuplex,ifMtu," +
        "ifPhysAddress,ifOperStatus,ifAdminStatus,ifInOctets_rate,ifOutOctets_rate," +
        "ifInErrors_delta,ifOutErrors_delta,ifVlan,ifVrf,ignore,disabled,deleted";

    private readonly ILibreNmsTransport _transport;

    public PortsApi(ILibreNmsTransport transport) => _transport = transport;

    public Task<IReadOnlyList<Port>> ListAllNamesAsync(CancellationToken cancellationToken = default)
        => _transport.GetCollectionAsync<Port>("ports?columns=port_id,device_id,ifName,ifDescr,ifVrf", "ports", cancellationToken);

    public Task<IReadOnlyList<Port>> ListAllStatusAsync(CancellationToken cancellationToken = default)
        => _transport.GetCollectionAsync<Port>(
            "ports?columns=port_id,device_id,ifName,ifDescr,ifAlias,ifOperStatus,ifAdminStatus,ifSpeed,ifDuplex,ifMtu,ifVlan,ifLastChange,ignore,disabled,"
            + "ifInOctets_rate,ifOutOctets_rate,ifInErrors_rate,ifOutErrors_rate,ifInUcastPkts_rate,ifOutUcastPkts_rate",
            "ports",
            cancellationToken);

    public Task<IReadOnlyList<Port>> ListForDeviceAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        // with=vlans adds each port's VLAN memberships, tagged and untagged
        // (#99) - an older LibreNMS that doesn't know it just ignores it.
        var url = "devices/" + deviceId.ToString(CultureInfo.InvariantCulture) + "/ports?columns=" + Columns + "&with=vlans";

        // A device without any - every ping-only device - is a 404, not an
        // empty list (get_device_ports, #309).
        return NoneFound.AsEmpty(
            _transport.GetCollectionAsync<Port>(url, "ports", cancellationToken),
            System.Net.HttpStatusCode.NotFound,
            "No ports found");
    }

    public Task<IReadOnlyList<DeviceIpAddress>> ListIpAddressesAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        var url = "devices/" + deviceId.ToString(CultureInfo.InvariantCulture) + "/ip";
        return _transport.GetCollectionAsync<DeviceIpAddress>(url, "addresses", cancellationToken);
    }

    public async Task<Port?> GetAsync(int portId, CancellationToken cancellationToken = default)
    {
        var url = "ports/" + portId.ToString(CultureInfo.InvariantCulture);
        return (await _transport.GetCollectionAsync<Port>(url, "port", cancellationToken).ConfigureAwait(false)).FirstOrDefault();
    }

    public async Task<PortStatistics?> GetStatisticsAsync(int portId, CancellationToken cancellationToken = default)
    {
        // The single-port route is the only one that takes with=statistics;
        // the device's port list accepts only with=vlans.
        var url = "ports/" + portId.ToString(CultureInfo.InvariantCulture) + "?with=statistics";

        // Parsed as part of the transport's own read, so a row that can't be read
        // fails that request rather than one already counted as a success.
        var rows = await _transport.GetCollectionAsync<PortRowWithStatistics>(url, "port", cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return null;
        }

        return rows[0].Statistics?.ToStatistics(rows[0].Port) ?? PortStatistics.Unreported(rows[0].Port);
    }

    public async Task<IReadOnlyList<Port>> FindByLearnedMacAsync(string mac, CancellationToken cancellationToken = default)
    {
        try
        {
            return await _transport.GetCollectionAsync<Port>("ports/mac/" + FdbApi.RequireMac(mac), "ports", cancellationToken).ConfigureAwait(false);
        }
        catch (LibreNmsApiException ex) when (FdbApi.IsNoResults(ex))
        {
            return Array.Empty<Port>();
        }
    }

    public async Task<PortDescription> GetDescriptionAsync(int portId, CancellationToken cancellationToken = default)
    {
        // A port without one is an answer without the property.
        using var answer = await _transport.SendAsync(HttpMethod.Get, DescriptionRoute(portId), cancellationToken: cancellationToken).ConfigureAwait(false);
        return PortDescription.FromStored(
            answer.RootElement.TryGetProperty("port_description", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null);
    }

    public Task SetDescriptionAsync(int portId, string description, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        var text = description.Trim();
        if (text.Length > PortDescription.MaxLength || PortDescription.IsReserved(text))
        {
            throw new ArgumentException("LibreNMS can't store this description.", nameof(description));
        }

        return WriteDescriptionAsync(portId, text, cancellationToken);
    }

    public Task ClearDescriptionAsync(int portId, CancellationToken cancellationToken = default)
        => WriteDescriptionAsync(portId, string.Empty, cancellationToken);

    private async Task WriteDescriptionAsync(int portId, string description, CancellationToken cancellationToken)
    {
        var request = new Dictionary<string, string> { ["description"] = description };
        using var _ = await _transport.SendAsync(HttpMethod.Patch, DescriptionRoute(portId), body: request, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static string DescriptionRoute(int portId) => "ports/" + portId.ToString(CultureInfo.InvariantCulture) + "/description";
}

/// <summary>Implementation of <see cref="IFdbApi"/>.</summary>
internal sealed class FdbApi : IFdbApi
{
    private readonly ILibreNmsTransport _transport;

    public FdbApi(ILibreNmsTransport transport) => _transport = transport;

    public Task<IReadOnlyList<FdbEntry>> ListForDeviceAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        var url = "devices/" + deviceId.ToString(CultureInfo.InvariantCulture) + "/fdb";
        return _transport.GetCollectionAsync<FdbEntry>(url, "ports_fdb", cancellationToken);
    }

    public async Task<IReadOnlyList<FdbEntry>> FindByMacAsync(string mac, CancellationToken cancellationToken = default)
    {
        // The route compares the stored form exactly: twelve lowercase digits.
        var url = "resources/fdb/" + RequireMac(mac);
        try
        {
            return await _transport.GetCollectionAsync<FdbEntry>(url, "ports_fdb", cancellationToken).ConfigureAwait(false);
        }
        catch (LibreNmsApiException ex) when (IsNoResults(ex))
        {
            return Array.Empty<FdbEntry>();
        }
    }

    public async Task<string?> FindVendorAsync(string mac, CancellationToken cancellationToken = default)
    {
        try
        {
            using var document = await _transport.SendAsync(HttpMethod.Get, "resources/fdb/" + RequireMac(mac) + "/detail", cancellationToken: cancellationToken).ConfigureAwait(false);
            return document.RootElement.TryGetProperty("mac_oui", out var vendor) && vendor.ValueKind == System.Text.Json.JsonValueKind.String
                   && !string.IsNullOrWhiteSpace(vendor.GetString())
                ? vendor.GetString()!.Trim()
                : null;
        }
        catch (LibreNmsApiException ex) when (IsNoResults(ex))
        {
            return null;
        }
    }

    internal static string RequireMac(string mac)
        => DesktopNMS.Core.Search.MacAddresses.Normalise(mac) ?? throw new ArgumentException("Not a MAC address.", nameof(mac));

    /// <summary>
    /// A 404 that means "nothing matched" - LibreNMS's search endpoints answer
    /// an empty result that way - as opposed to a route the server doesn't
    /// have, which an older LibreNMS answers with "This API route doesn't exist."
    /// </summary>
    internal static bool IsNoResults(LibreNmsApiException ex)
        => ex.StatusCode == System.Net.HttpStatusCode.NotFound
           && !string.IsNullOrWhiteSpace(ex.ServerMessage)
           && !ex.ServerMessage.Contains("route doesn't exist", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Implementation of <see cref="IIpNetworksApi"/>.</summary>
internal sealed class IpNetworksApi : IIpNetworksApi
{
    private readonly ILibreNmsTransport _transport;

    public IpNetworksApi(ILibreNmsTransport transport) => _transport = transport;

    public async Task<IReadOnlyList<IpNetwork>> ListAsync(System.Net.Sockets.AddressFamily family, CancellationToken cancellationToken = default)
    {
        var url = "resources/ip/networks/" + (family == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "ipv6" : "ipv4");
        try
        {
            return await _transport.GetCollectionAsync<IpNetwork>(url, "ip_networks", cancellationToken).ConfigureAwait(false);
        }
        catch (LibreNmsApiException ex) when (FdbApi.IsNoResults(ex))
        {
            return Array.Empty<IpNetwork>();
        }
    }

    public async Task<IReadOnlyList<IpNetworkAddress>> ListAddressesAsync(int networkId, System.Net.Sockets.AddressFamily? family = null, CancellationToken cancellationToken = default)
    {
        var url = "resources/ip/networks/" + networkId.ToString(CultureInfo.InvariantCulture) + "/ip";
        try
        {
            var members = await _transport.GetCollectionAsync<IpNetworkAddress>(url, "addresses", cancellationToken).ConfigureAwait(false);
            return family switch
            {
                System.Net.Sockets.AddressFamily.InterNetwork => members.Where(m => m.Ipv4Address is not null).ToList(),
                System.Net.Sockets.AddressFamily.InterNetworkV6 => members.Where(m => m.Ipv6Address is not null).ToList(),
                _ => members,
            };
        }
        catch (LibreNmsApiException ex) when (FdbApi.IsNoResults(ex))
        {
            return Array.Empty<IpNetworkAddress>();
        }
    }
}

/// <summary>Implementation of <see cref="IArpApi"/>.</summary>
internal sealed class ArpApi : IArpApi
{
    private readonly ILibreNmsTransport _transport;

    public ArpApi(ILibreNmsTransport transport) => _transport = transport;

    public Task<IReadOnlyList<ArpEntry>> ListForDeviceAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        var url = "resources/ip/arp/all?device=" + deviceId.ToString(CultureInfo.InvariantCulture);
        return _transport.GetCollectionAsync<ArpEntry>(url, "arp", cancellationToken);
    }

    public Task<IReadOnlyList<ArpEntry>> ListAllAsync(CancellationToken cancellationToken = default)
        => _transport.GetCollectionAsync<ArpEntry>("resources/ip/arp/all", "arp", cancellationToken);

    public Task<IReadOnlyList<ArpEntry>> FindByMacAsync(string mac, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mac);

        // LibreNMS only recognises a MAC in the route (PHP's
        // FILTER_VALIDATE_MAC) with separators - colons here.
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray()).ToLowerInvariant();
        if (hex.Length != 12)
        {
            throw new ArgumentException("Not a MAC address.", nameof(mac));
        }

        var colons = string.Join(":", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
        return _transport.GetCollectionAsync<ArpEntry>("resources/ip/arp/" + colons, "arp", cancellationToken);
    }

    public Task<IReadOnlyList<ArpEntry>> FindByAddressAsync(System.Net.IPAddress address, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        RequireIpv4(address);
        return _transport.GetCollectionAsync<ArpEntry>("resources/ip/arp/" + address, "arp", cancellationToken);
    }

    public Task<IReadOnlyList<ArpEntry>> FindInNetworkAsync(System.Net.IPAddress network, int prefixLength, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(network);
        RequireIpv4(network);
        ArgumentOutOfRangeException.ThrowIfNegative(prefixLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(prefixLength, 32);

        // LibreNMS reads a /0 as "no prefix" and looks up the single address.
        if (prefixLength == 0)
        {
            return ListAllAsync(cancellationToken);
        }

        return _transport.GetCollectionAsync<ArpEntry>(
            "resources/ip/arp/" + network + "/" + prefixLength.ToString(CultureInfo.InvariantCulture), "arp", cancellationToken);
    }

    private static void RequireIpv4(System.Net.IPAddress address)
    {
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            throw new ArgumentException("ARP is IPv4 only.", nameof(address));
        }
    }
}

/// <summary>Implementation of <see cref="IPortGroupsApi"/>.</summary>
internal sealed class PortGroupsApi : IPortGroupsApi
{
    /// <summary>As <see cref="DeviceGroupsApi"/>'s: many groups don't all go in one burst.</summary>
    private const int MaxConcurrency = 6;

    private readonly ILibreNmsTransport _transport;

    public PortGroupsApi(ILibreNmsTransport transport) => _transport = transport;

    public Task<IReadOnlyList<PortGroup>> ListAsync(CancellationToken cancellationToken = default)
        => NoneFound.AsEmpty(
            _transport.GetCollectionAsync<PortGroup>("port_groups", "groups", cancellationToken),
            System.Net.HttpStatusCode.NotFound,
            "No port groups found");

    public Task<IReadOnlyList<Port>> GetPortsAsync(int groupId, CancellationToken cancellationToken = default)
        => PortsAsync(groupId, "?full=1", cancellationToken);

    public async Task<IReadOnlyList<int>> GetPortIdsAsync(int groupId, CancellationToken cancellationToken = default)
        => (await PortsAsync(groupId, string.Empty, cancellationToken).ConfigureAwait(false)).Select(p => p.PortId).ToArray();

    public async Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> GetPortIdsByGroupAsync(IReadOnlyList<PortGroup> groups, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groups);
        using var gate = new SemaphoreSlim(MaxConcurrency);
        var reads = groups.Select(g => g.Id).Distinct().Select(async id =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return (Id: id, Ports: (IReadOnlyList<int>?)await GetPortIdsAsync(id, cancellationToken).ConfigureAwait(false));
            }
            catch (LibreNmsApiException ex) when (ex.IsPermissionDenied || ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return (Id: id, Ports: null);
            }
            finally
            {
                gate.Release();
            }
        });

        return (await Task.WhenAll(reads).ConfigureAwait(false)).Where(r => r.Ports is not null).ToDictionary(r => r.Id, r => r.Ports!);
    }

    public async Task<int?> CreateAsync(string name, string? description, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        // LibreNMS reads desc without checking it was sent, so it always is.
        var request = new Dictionary<string, string> { ["name"] = name, ["desc"] = description ?? string.Empty };
        using var answer = await _transport.SendAsync(HttpMethod.Post, "port_groups", body: request, cancellationToken: cancellationToken).ConfigureAwait(false);
        return answer.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var value) ? value : null;
    }

    public async Task<IReadOnlyList<int>> AddPortsAsync(int groupId, IReadOnlyCollection<int> portIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(portIds);
        if (portIds.Count == 0)
        {
            return Array.Empty<int>();
        }

        var added = portIds.Except(await GetPortIdsAsync(groupId, cancellationToken).ConfigureAwait(false)).ToArray();
        await ChangePortsAsync(groupId, "assign", added, cancellationToken).ConfigureAwait(false);
        return added;
    }

    public Task RemovePortsAsync(int groupId, IReadOnlyCollection<int> portIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(portIds);
        return ChangePortsAsync(groupId, "remove", portIds.Distinct().ToArray(), cancellationToken);
    }

    private async Task ChangePortsAsync(int groupId, string action, int[] portIds, CancellationToken cancellationToken)
    {
        if (portIds.Length == 0)
        {
            return;
        }

        var request = new Dictionary<string, int[]> { ["port_ids"] = portIds };
        using var _ = await _transport.SendAsync(HttpMethod.Post, Route(groupId) + "/" + action, body: request, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Always by id: LibreNMS reads a name made of digits as one.</summary>
    private Task<IReadOnlyList<Port>> PortsAsync(int groupId, string query, CancellationToken cancellationToken)
        => NoneFound.AsEmpty(
            _transport.GetCollectionAsync<Port>(Route(groupId) + query, "ports", cancellationToken),
            System.Net.HttpStatusCode.NotFound,
            "No ports found in group " + groupId.ToString(CultureInfo.InvariantCulture));

    private static string Route(int groupId) => "port_groups/" + groupId.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Implementation of <see cref="IDeviceGroupsApi"/>.</summary>
internal sealed class DeviceGroupsApi : IDeviceGroupsApi
{
    /// <summary>
    /// Caps how many /devicegroups/{id} calls run at once, so a server with
    /// many groups does not get them all fired in one burst - same reasoning
    /// as <see cref="DeviceHealthApi"/>'s own concurrency cap.
    /// </summary>
    private const int MaxConcurrency = 6;

    private readonly ILibreNmsTransport _transport;

    public DeviceGroupsApi(ILibreNmsTransport transport) => _transport = transport;

    public Task<IReadOnlyList<DeviceGroup>> ListAsync(CancellationToken cancellationToken = default)
        => ListGroupsAsync("devicegroups", cancellationToken);

    public Task<IReadOnlyList<DeviceGroup>> ListForDeviceAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        var url = "devices/" + deviceId.ToString(CultureInfo.InvariantCulture) + "/groups";
        return ListGroupsAsync(url, cancellationToken);
    }

    /// <summary>LibreNMS answers "No device groups found" with a 404, which means none, not a missing route (#220).</summary>
    private async Task<IReadOnlyList<DeviceGroup>> ListGroupsAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            return await _transport.GetCollectionAsync<DeviceGroup>(url, "groups", cancellationToken).ConfigureAwait(false);
        }
        catch (LibreNmsApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound
            && ex.ServerMessage?.StartsWith("No device groups found", StringComparison.OrdinalIgnoreCase) == true)
        {
            return Array.Empty<DeviceGroup>();
        }
    }

    public Task<string> ScheduleMaintenanceAsync(int groupId, DeviceMaintenanceRequest request, CancellationToken cancellationToken = default)
        => MaintenanceScheduling.PostAsync(_transport, "devicegroups", groupId, request, cancellationToken);

    public async Task<IReadOnlyDictionary<int, IReadOnlyList<string>>> GetMembershipByDeviceAsync(CancellationToken cancellationToken = default)
    {
        var groups = await ListAsync(cancellationToken).ConfigureAwait(false);
        if (groups.Count == 0)
        {
            return new Dictionary<int, IReadOnlyList<string>>();
        }

        var results = await FetchAllMembershipsAsync(groups, cancellationToken).ConfigureAwait(false);

        var membership = new Dictionary<int, List<string>>();
        foreach (var (group, deviceIds) in results)
        {
            foreach (var deviceId in deviceIds)
            {
                if (!membership.TryGetValue(deviceId, out var names))
                {
                    names = new List<string>();
                    membership[deviceId] = names;
                }

                names.Add(group.Name);
            }
        }

        return membership.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value);
    }

    public async Task<IReadOnlyDictionary<int, int>> GetMemberCountsAsync(IReadOnlyList<DeviceGroup> groups, CancellationToken cancellationToken = default)
    {
        if (groups.Count == 0)
        {
            return new Dictionary<int, int>();
        }

        var results = await FetchAllMembershipsAsync(groups, cancellationToken).ConfigureAwait(false);
        return results.ToDictionary(r => r.Group.Id, r => r.DeviceIds.Count);
    }

    public async Task<IReadOnlyList<int>> GetMemberDeviceIdsAsync(int groupId, CancellationToken cancellationToken = default)
    {
        var url = "devicegroups/" + groupId.ToString(CultureInfo.InvariantCulture);
        try
        {
            var members = await _transport.GetCollectionAsync<DeviceGroupMember>(url, "devices", cancellationToken).ConfigureAwait(false);
            return members.Select(m => m.DeviceId).ToArray();
        }
        catch (LibreNmsApiException ex) when (IsEmptyGroup(ex))
        {
            // LibreNMS answers an empty group - or one whose devices this account can't see - with a 404 (#10).
            return Array.Empty<int>();
        }
    }

    /// <summary>LibreNMS's "No devices found in group ..." 404, which means empty, not missing.</summary>
    internal static bool IsEmptyGroup(LibreNmsApiException ex)
        => ex.StatusCode == System.Net.HttpStatusCode.NotFound
           && ex.ServerMessage?.StartsWith("No devices found in group", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Shared by <see cref="GetMembershipByDeviceAsync"/> and <see cref="GetMemberCountsAsync"/> - one bounded-concurrency pass over every group's own membership call.</summary>
    private async Task<IReadOnlyList<(DeviceGroup Group, IReadOnlyList<int> DeviceIds)>> FetchAllMembershipsAsync(IReadOnlyList<DeviceGroup> groups, CancellationToken cancellationToken)
    {
        using var gate = new SemaphoreSlim(MaxConcurrency);

        var tasks = groups.Select(async group =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var deviceIds = await GetMemberDeviceIdsAsync(group.Id, cancellationToken).ConfigureAwait(false);
                return (Group: group, DeviceIds: deviceIds);
            }
            catch (LibreNmsApiException ex) when (ex.IsPermissionDenied)
            {
                // LibreNMS 26.10 refuses a group this account can't view (#9) - one such group mustn't fail the rest.
                return (Group: group, DeviceIds: (IReadOnlyList<int>)Array.Empty<int>());
            }
            finally
            {
                gate.Release();
            }
        });

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public async Task CreateAsync(string name, string? description, IReadOnlyList<int> deviceIds, CancellationToken cancellationToken = default)
    {
        var request = new DeviceGroupWriteRequest
        {
            Name = name,
            Description = description ?? string.Empty,
            Devices = deviceIds.ToArray(),
        };

        using var _ = await _transport.SendAsync(HttpMethod.Post, "devicegroups", body: request, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateAsync(string currentName, string newName, string? description, IReadOnlyList<int> deviceIds, CancellationToken cancellationToken = default)
    {
        var url = "devicegroups/" + Uri.EscapeDataString(currentName);
        var request = new DeviceGroupWriteRequest
        {
            Name = NewName(currentName, newName),
            Description = description ?? string.Empty,
            Devices = deviceIds.ToArray(),
        };

        using var _ = await _transport.SendAsync(HttpMethod.Patch, url, body: request, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<int?> CreateDynamicAsync(string name, string? description, AlertConditionNode rules, CancellationToken cancellationToken = default)
    {
        var request = new DeviceGroupWriteRequest
        {
            Name = name,
            Description = description ?? string.Empty,
            Type = "dynamic",
            Rules = RulesJson(rules),
        };

        using var answer = await _transport.SendAsync(HttpMethod.Post, "devicegroups", body: request, cancellationToken: cancellationToken).ConfigureAwait(false);
        return answer.RootElement.TryGetProperty("id", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.Number && id.TryGetInt32(out var value) ? value : null;
    }

    public async Task UpdateDynamicAsync(DeviceGroup group, string newName, string? description, AlertConditionNode? rules, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        var request = new DeviceGroupWriteRequest
        {
            Name = NewName(group.Name, newName),
            Description = description ?? string.Empty,

            // LibreNMS wants the rules whenever the type is sent, so without them it stays out too.
            Type = rules is null ? null : "dynamic",
            Rules = rules is null ? null : RulesJson(rules),
        };

        // By id: a name of digits is read as an id, and one with a slash matches no route.
        using var _ = await _transport.SendAsync(HttpMethod.Patch, GroupUrl(group.Id), body: request, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public Task AddDevicesAsync(int groupId, IReadOnlyCollection<int> deviceIds, CancellationToken cancellationToken = default)
        => ChangeDevicesAsync(HttpMethod.Post, groupId, deviceIds, cancellationToken);

    public Task RemoveDevicesAsync(int groupId, IReadOnlyCollection<int> deviceIds, CancellationToken cancellationToken = default)
        => ChangeDevicesAsync(HttpMethod.Delete, groupId, deviceIds, cancellationToken);

    private async Task ChangeDevicesAsync(HttpMethod method, int groupId, IReadOnlyCollection<int> deviceIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deviceIds);
        if (deviceIds.Count == 0)
        {
            return;
        }

        var request = new DeviceGroupMembersRequest { Devices = deviceIds.Distinct().ToArray() };
        using var _ = await _transport.SendAsync(method, GroupUrl(groupId) + "/devices", body: request, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static string GroupUrl(int groupId) => "devicegroups/" + groupId.ToString(CultureInfo.InvariantCulture);

    /// <summary>Null, so not sent, for a name that stays: LibreNMS's uniqueness check doesn't leave out the group being edited.</summary>
    private static string? NewName(string currentName, string newName)
        => string.Equals(currentName, newName, StringComparison.Ordinal) ? null : newName;

    private static string RulesJson(AlertConditionNode rules)
        => Alerting.DeviceGroupRules.IsComplete(rules)
            ? Alerting.DeviceGroupRules.ToJson(rules)
            : throw new ArgumentException("Every group of conditions needs at least one: LibreNMS matches every device to an empty one.", nameof(rules));

    public async Task DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        var url = "devicegroups/" + Uri.EscapeDataString(name);
        using var _ = await _transport.SendAsync(HttpMethod.Delete, url, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The membership call's own shape - just enough to know which device this row is.</summary>
    private sealed class DeviceGroupMember
    {
        [System.Text.Json.Serialization.JsonPropertyName("device_id")]
        public int DeviceId { get; set; }
    }
}

/// <summary>
/// Body for creating or updating a device group. Members left null aren't
/// sent: LibreNMS keeps what an update leaves out. The description is never
/// null, which an update refuses.
/// </summary>
internal sealed class DeviceGroupWriteRequest
{
    [System.Text.Json.Serialization.JsonPropertyName("name")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("desc")]
    public string Description { get; set; } = string.Empty;

    [System.Text.Json.Serialization.JsonPropertyName("type")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Type { get; set; } = "static";

    /// <summary>A static group's members.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("devices")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int[]? Devices { get; set; }

    /// <summary>A dynamic group's condition tree, as a JSON string rather than an object.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("rules")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Rules { get; set; }
}

/// <summary>Body for adding devices to a static group or taking them out.</summary>
internal sealed class DeviceGroupMembersRequest
{
    [System.Text.Json.Serialization.JsonPropertyName("devices")]
    public int[] Devices { get; set; } = Array.Empty<int>();
}

/// <summary>
/// The one call behind scheduling maintenance for a device, a device group
/// and a location (#208): LibreNMS takes the same body and answers the same
/// way for all three. Always by id, because it reads a name made only of
/// digits as an id.
/// </summary>
internal static class MaintenanceScheduling
{
    public static async Task<string> PostAsync(ILibreNmsTransport transport, string resource, int id, DeviceMaintenanceRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var url = resource + "/" + id.ToString(CultureInfo.InvariantCulture) + "/maintenance";
        using var document = await transport.SendAsync(HttpMethod.Post, url, body: request, cancellationToken: cancellationToken).ConfigureAwait(false);

        // api_success_noresult puts the message at the envelope's top level
        // ({"status":"ok","message":"..."}), unlike DiscoverAsync's endpoint.
        return document.RootElement.TryGetProperty("message", out var message) && message.GetString() is { Length: > 0 } text
            ? text
            : "Maintenance scheduled.";
    }
}

/// <summary>Implementation of <see cref="ILocationsApi"/>.</summary>
internal sealed class LocationsApi : ILocationsApi
{
    private readonly ILibreNmsTransport _transport;

    public LocationsApi(ILibreNmsTransport transport) => _transport = transport;

    public Task<IReadOnlyList<Location>> ListAsync(CancellationToken cancellationToken = default)
        => _transport.GetCollectionAsync<Location>("resources/locations", "locations", cancellationToken);

    public async Task CreateAsync(string name, double lat, double lng, bool fixedCoordinates, CancellationToken cancellationToken = default)
    {
        var request = new LocationWriteRequest
        {
            Name = name,
            Latitude = lat,
            Longitude = lng,
            FixedCoordinates = fixedCoordinates ? 1 : 0,
        };

        using var _ = await _transport.SendAsync(HttpMethod.Post, "locations/", body: request, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateAsync(int id, string name, double lat, double lng, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var url = "locations/" + id.ToString(CultureInfo.InvariantCulture);

        // Exactly the keys LibreNMS's edit_location can change: it does
        // $location->fill($request->all()), so every key present is applied
        // (a null "location" wiped the name - #169), and only location, lat
        // and lng are fillable - fixed_coordinates would be ignored.
        var request = new LocationWriteRequest
        {
            Name = name,
            Latitude = lat,
            Longitude = lng,
        };

        using var _ = await _transport.SendAsync(HttpMethod.Patch, url, body: request, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public Task<string> ScheduleMaintenanceAsync(int locationId, DeviceMaintenanceRequest request, CancellationToken cancellationToken = default)
        => MaintenanceScheduling.PostAsync(_transport, "locations", locationId, request, cancellationToken);

    public async Task DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var url = "locations/" + id.ToString(CultureInfo.InvariantCulture);
        using var _ = await _transport.SendAsync(HttpMethod.Delete, url, cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Body for creating/updating a location. Every key present is applied by
/// LibreNMS, so the name is always sent (never null), and
/// fixed_coordinates - which only add_location reads - is left out of an
/// update entirely.
/// </summary>
internal sealed class LocationWriteRequest
{
    [System.Text.Json.Serialization.JsonPropertyName("location")]
    public string Name { get; set; } = string.Empty;

    [System.Text.Json.Serialization.JsonPropertyName("lat")]
    public double Latitude { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("lng")]
    public double Longitude { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("fixed_coordinates")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? FixedCoordinates { get; set; }
}

/// <summary>Implementation of <see cref="IPollerGroupsApi"/>.</summary>
internal sealed class PollerGroupsApi : IPollerGroupsApi
{
    private readonly ILibreNmsTransport _transport;

    public PollerGroupsApi(ILibreNmsTransport transport) => _transport = transport;

    public Task<IReadOnlyList<PollerGroup>> ListAsync(CancellationToken cancellationToken = default)
        => _transport.GetCollectionAsync<PollerGroup>("poller_group", "get_poller_group", cancellationToken);
}

/// <summary>Implementation of <see cref="IPollersApi"/>.</summary>
internal sealed class PollersApi : IPollersApi
{
    private readonly ILibreNmsTransport _transport;

    public PollersApi(ILibreNmsTransport transport) => _transport = transport;

    public Task<IReadOnlyList<Poller>> ListAsync(CancellationToken cancellationToken = default)
        => _transport.GetCollectionAsync<Poller>("pollers", "pollers", cancellationToken);

    public Task<IReadOnlyList<DevicePoll>> ListDevicePollsAsync(bool overdueOnly = false, CancellationToken cancellationToken = default)
        => _transport.GetCollectionAsync<DevicePoll>(overdueOnly ? "pollers/log?unpolled=1" : "pollers/log", "log", cancellationToken);
}

/// <summary>Implementation of <see cref="IVlansApi"/>.</summary>
internal sealed class VlansApi : IVlansApi
{
    private readonly ILibreNmsTransport _transport;

    public VlansApi(ILibreNmsTransport transport) => _transport = transport;

    public Task<IReadOnlyList<Vlan>> ListAsync(CancellationToken cancellationToken = default)
        => _transport.GetCollectionAsync<Vlan>("resources/vlans", "vlans", cancellationToken);
}

/// <summary>Implementation of <see cref="IDeviceHealthApi"/>.</summary>
internal sealed class DeviceHealthApi : IDeviceHealthApi
{
    /// <summary>
    /// Caps how many per-sensor detail requests run at once, so a device with
    /// many CPUs or disks (a 16-core box, a device with a dozen mount points)
    /// does not fire that many requests in one burst.
    /// </summary>
    private const int MaxConcurrency = 6;

    private readonly ILibreNmsTransport _transport;

    public DeviceHealthApi(ILibreNmsTransport transport) => _transport = transport;

    public Task<IReadOnlyList<ProcessorSensor>> ListProcessorsAsync(int deviceId, CancellationToken cancellationToken = default)
        => ListAsync<ProcessorSensor>(deviceId, "processor", cancellationToken);

    public Task<IReadOnlyList<MempoolSensor>> ListMempoolsAsync(int deviceId, CancellationToken cancellationToken = default)
        => ListAsync<MempoolSensor>(deviceId, "mempool", cancellationToken);

    public Task<IReadOnlyList<StorageVolume>> ListStorageAsync(int deviceId, CancellationToken cancellationToken = default)
        => ListAsync<StorageVolume>(deviceId, "storage", cancellationToken);

    private async Task<IReadOnlyList<T>> ListAsync<T>(int deviceId, string healthType, CancellationToken cancellationToken)
        where T : class
    {
        var baseUrl = "devices/" + deviceId.ToString(CultureInfo.InvariantCulture) + "/health/" + healthType;
        var refs = await _transport.GetCollectionAsync<HealthGraphRef>(baseUrl, "graphs", cancellationToken).ConfigureAwait(false);

        if (refs.Count == 0)
        {
            return Array.Empty<T>();
        }

        using var gate = new SemaphoreSlim(MaxConcurrency);

        var detailTasks = refs.Select(async reference =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var url = baseUrl + "/" + reference.SensorId.ToString(CultureInfo.InvariantCulture);
                var detail = await _transport.GetCollectionAsync<T>(url, "graphs", cancellationToken).ConfigureAwait(false);
                return detail.Count > 0 ? detail[0] : null;
            }
            finally
            {
                gate.Release();
            }
        });

        var results = await Task.WhenAll(detailTasks).ConfigureAwait(false);
        return results.Where(r => r is not null).Select(r => r!).ToList();
    }

    /// <summary>The list call's own shape - just enough to know which ids to fetch detail for.</summary>
    private sealed class HealthGraphRef
    {
        [System.Text.Json.Serialization.JsonPropertyName("sensor_id")]
        public int SensorId { get; set; }
    }
}

/// <summary>Implementation of <see cref="ISystemApi"/>.</summary>
internal sealed class SystemApi : ISystemApi
{
    private readonly ILibreNmsTransport _transport;

    public SystemApi(ILibreNmsTransport transport) => _transport = transport;

    public async Task<SystemInfo> GetAsync(CancellationToken cancellationToken = default)
    {
        var entries = await _transport.GetCollectionAsync<SystemInfo>("system", "system", cancellationToken)
            .ConfigureAwait(false);

        var info = entries.Count > 0 ? entries[0] : new SystemInfo();
        _transport.Permissions?.NoteServerVersion(Alerting.LibreNmsVersion.Parse(info.LocalVersion));
        return info;
    }
}

internal sealed class AcknowledgeRequest
{
    [System.Text.Json.Serialization.JsonPropertyName("note")]
    public string Note { get; set; } = string.Empty;

    [System.Text.Json.Serialization.JsonPropertyName("until_clear")]
    public bool UntilClear { get; set; }
}

internal sealed class UnmuteRequest
{
    [System.Text.Json.Serialization.JsonPropertyName("note")]
    public string Note { get; set; } = string.Empty;
}

/// <summary>Implementation of <see cref="ILogsApi"/>.</summary>
internal sealed class LogsApi : ILogsApi
{
    private readonly ILibreNmsTransport _transport;

    public LogsApi(ILibreNmsTransport transport) => _transport = transport;

    /// <summary>"/42" for one device, or nothing at all for every device - LibreNMS treats the segment as optional (#194).</summary>
    private static string DeviceSegment(int? deviceId)
        => deviceId is { } id ? "/" + id.ToString(CultureInfo.InvariantCulture) : string.Empty;

    public Task<IReadOnlyList<AlertLogEntry>> ListAlertLogAsync(
        int? deviceId,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        if (limit < 1)
        {
            limit = 1;
        }

        var url = string.Create(
            CultureInfo.InvariantCulture,
            $"logs/alertlog{DeviceSegment(deviceId)}?limit={limit}&sortorder=DESC");

        return _transport.GetCollectionAsync<AlertLogEntry>(url, "logs", cancellationToken);
    }

    public async Task<AlertLogEntry?> GetLatestForRuleAsync(
        int deviceId,
        int ruleId,
        int searchDepth = 50,
        CancellationToken cancellationToken = default)
    {
        // The endpoint filters by device but not by rule, so pull a window of
        // recent entries and pick the newest one for this rule.
        var entries = await ListAlertLogAsync(deviceId, searchDepth, cancellationToken).ConfigureAwait(false);

        AlertLogEntry? best = null;

        foreach (var entry in entries)
        {
            if (entry.RuleId != ruleId)
            {
                continue;
            }

            // Highest alert_log id wins; the server's sort order is not worth trusting blindly.
            if (best is null || entry.Id > best.Id)
            {
                best = entry;
            }
        }

        return best;
    }

    public Task<IReadOnlyList<EventLogEntry>> ListEventLogAsync(
        int? deviceId,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        if (limit < 1)
        {
            limit = 1;
        }

        var url = string.Create(
            CultureInfo.InvariantCulture,
            $"logs/eventlog{DeviceSegment(deviceId)}?limit={limit}&sortorder=DESC");

        return _transport.GetCollectionAsync<EventLogEntry>(url, "logs", cancellationToken);
    }

    public bool CanReadUpTo => true;

    public Task<IReadOnlyList<EventLogEntry>> ListEventLogUpToAsync(
        int? deviceId,
        DateTime upTo,
        int limit,
        CancellationToken cancellationToken = default)
        => _transport.GetCollectionAsync<EventLogEntry>(UpTo("eventlog", deviceId, upTo, limit), "logs", cancellationToken);

    public Task<IReadOnlyList<AlertLogEntry>> ListAlertLogUpToAsync(
        int? deviceId,
        DateTime upTo,
        int limit,
        CancellationToken cancellationToken = default)
        => _transport.GetCollectionAsync<AlertLogEntry>(UpTo("alertlog", deviceId, upTo, limit), "logs", cancellationToken);

    /// <summary>
    /// The time is written as the column stores it ("2026-10-01 08:12:41"), never
    /// converted: LibreNMS hands it to the database as text. A purely numeric
    /// "to" would be taken as an entry ID, which this never is.
    /// </summary>
    private static string UpTo(string log, int? deviceId, DateTime upTo, int limit)
    {
        // Rounding down would leave out the entry it came from. The last second
        // there is can't be rounded up, and nothing comes after it anyway.
        var part = upTo.Ticks % TimeSpan.TicksPerSecond;
        var second = part == 0 || DateTime.MaxValue - upTo < TimeSpan.FromSeconds(1) ? upTo : upTo.AddTicks(TimeSpan.TicksPerSecond - part);
        var to = Uri.EscapeDataString(second.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        return string.Create(
            CultureInfo.InvariantCulture,
            $"logs/{log}{DeviceSegment(deviceId)}?limit={Math.Max(1, limit)}&sortorder=DESC&to={to}");
    }
}

/// <summary>Implementation of <see cref="IGraphsApi"/>.</summary>
internal sealed class GraphsApi : IGraphsApi
{
    private readonly ILibreNmsTransport _transport;
    private readonly TimeProvider _time;

    public GraphsApi(ILibreNmsTransport transport, TimeProvider? time = null)
    {
        _transport = transport;
        _time = time ?? TimeProvider.System;
    }

    public Task<IReadOnlyList<GraphType>> ListAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        var url = "devices/" + deviceId.ToString(CultureInfo.InvariantCulture) + "/graphs";
        return _transport.GetCollectionAsync<GraphType>(url, "graphs", cancellationToken);
    }

    public Task<IReadOnlyList<GraphType>> ListHealthAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        var url = "devices/" + deviceId.ToString(CultureInfo.InvariantCulture) + "/health";
        return _transport.GetCollectionAsync<GraphType>(url, "graphs", cancellationToken);
    }

    public async Task<IReadOnlyList<GraphType>> ListWirelessAsync(int deviceId, CancellationToken cancellationToken = default)
    {
        var url = "devices/" + deviceId.ToString(CultureInfo.InvariantCulture) + "/wireless";
        var graphs = await _transport.GetCollectionAsync<GraphType>(url, "graphs", cancellationToken).ConfigureAwait(false);

        foreach (var graph in graphs)
        {
            if (WirelessSensorClasses.ClassOfGraph(graph.Name) is { } sensorClass)
            {
                graph.Description = "Wireless: " + WirelessSensorClasses.NameOf(sensorClass);
            }
        }

        return graphs;
    }

    public Task<string> GetSvgAsync(
        int deviceId,
        string graphName,
        GraphTimeRange range,
        int width,
        int height,
        CancellationToken cancellationToken = default,
        bool legend = true)
        => RenderAsync(GraphTarget.Device(deviceId, graphName), range, width, height, legend, previous: false, cancellationToken);

    public Task<string> GetPortSvgAsync(
        int deviceId,
        string ifName,
        string graphType,
        GraphTimeRange range,
        int width,
        int height,
        CancellationToken cancellationToken = default,
        bool legend = true)
        => RenderAsync(GraphTarget.Port(deviceId, ifName, graphType), range, width, height, legend, previous: false, cancellationToken);

    public Task<string> GetSensorSvgAsync(
        int deviceId,
        string graphName,
        int sensorId,
        GraphTimeRange range,
        int width,
        int height,
        CancellationToken cancellationToken = default,
        bool legend = true)
        => RenderAsync(GraphTarget.Sensor(deviceId, graphName, sensorId), range, width, height, legend, previous: false, cancellationToken);

    public bool SupportsComparison(GraphTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return _transport.Permissions?.ServerVersion is { } version
            && version >= ComparisonSince
            && target.Kind != GraphTargetKind.Sensor
            && ComparedGraphs.Contains(target.GraphType);
    }

    public async Task<GraphImage> GetImageAsync(GraphImageRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Comparison != GraphComparison.PreviousPeriod || !SupportsComparison(request.Target))
        {
            var plain = await RenderAsync(request.Target, request.Range, request.Width, request.Height, request.Legend, previous: false, cancellationToken).ConfigureAwait(false);
            return new GraphImage(request, plain, request.Range, null);
        }

        // Resolved once, so the image and its label name the same seconds.
        var now = _time.GetUtcNow();
        var window = request.Range.Resolve(now);
        var svg = await RenderAsync(request.Target, window, request.Width, request.Height, request.Legend, previous: true, cancellationToken).ConfigureAwait(false);
        return new GraphImage(request, svg, window, window.Preceding(now));
    }

    /// <summary>LibreNMS 26.12.0's graph rewrite (librenms#21279, #21381): the first version checked drawing the preceding period.</summary>
    internal static Version ComparisonSince { get; } = new(26, 12, 0);

    // Traffic graphs draw the preceding period for every series. Others draw it
    // only for some devices' stacked series, or not at all (checked live on 26.12.0).
    private static readonly HashSet<string> ComparedGraphs = new(StringComparer.Ordinal) { "device_bits", "port_bits" };

    private async Task<string> RenderAsync(GraphTarget target, GraphTimeRange range, int width, int height, bool legend, bool previous, CancellationToken cancellationToken)
    {
        var route = target.Kind switch
        {
            // An ifName with a slash ("1/1/5", "Gi0/5") goes as %2F, which LibreNMS decodes (checked live).
            GraphTargetKind.Port => $"devices/{target.DeviceId}/ports/{Uri.EscapeDataString(target.IfName!)}/{Uri.EscapeDataString(target.GraphType)}",
            GraphTargetKind.Sensor => string.Create(CultureInfo.InvariantCulture, $"devices/{target.DeviceId}/graphs/health/{Uri.EscapeDataString(target.GraphType)}/{target.SensorId}"),
            GraphTargetKind.Ports => "portgroups/multiport/bits/" + target.PortIds,
            _ => $"devices/{target.DeviceId}/" + Uri.EscapeDataString(target.GraphType),
        };
        var from = Uri.EscapeDataString(range.ToFromParameter());
        var url = string.Create(
            CultureInfo.InvariantCulture,
            $"{route}?from={from}&width={width}&height={height}");

        if (range.ToToParameter() is { } to)
        {
            url += "&to=" + Uri.EscapeDataString(to);
        }

        if (!legend)
        {
            url += "&legend=no";
        }

        if (previous)
        {
            url += "&previous=yes";
        }

        var svg = await _transport.SendRawAsync(url, cancellationToken).ConfigureAwait(false);
        GraphImages.ThrowIfDenied(svg);
        return svg;
    }
}

/// <summary>Implementation of <see cref="IRoutingApi"/>.</summary>
internal sealed class RoutingApi : IRoutingApi
{
    private readonly ILibreNmsTransport _transport;

    public RoutingApi(ILibreNmsTransport transport) => _transport = transport;

    public Task<IReadOnlyList<BgpSession>> ListBgpSessionsAsync(int deviceId, CancellationToken cancellationToken = default)
        => Bgp(OneDevice(deviceId), cancellationToken);

    public Task<IReadOnlyList<OspfNeighbour>> ListOspfNeighboursAsync(int deviceId, CancellationToken cancellationToken = default)
        => Ospf(OneDevice(deviceId), cancellationToken);

    public Task<IReadOnlyList<Ospfv3Neighbour>> ListOspfv3NeighboursAsync(int deviceId, CancellationToken cancellationToken = default)
        => Ospfv3(OneDevice(deviceId), cancellationToken);

    public Task<IReadOnlyList<Vrf>> ListVrfsAsync(int deviceId, CancellationToken cancellationToken = default)
        => Vrfs(OneDevice(deviceId), cancellationToken);

    public Task<IReadOnlyList<BgpSession>> ListAllBgpSessionsAsync(BgpSessionFilter? filter = null, CancellationToken cancellationToken = default)
        => Bgp(filter?.ToQueryString() ?? string.Empty, cancellationToken);

    public Task<IReadOnlyList<OspfNeighbour>> ListAllOspfNeighboursAsync(CancellationToken cancellationToken = default)
        => Ospf(string.Empty, cancellationToken);

    public Task<IReadOnlyList<Ospfv3Neighbour>> ListAllOspfv3NeighboursAsync(CancellationToken cancellationToken = default)
        => Ospfv3(string.Empty, cancellationToken);

    public Task<IReadOnlyList<Vrf>> ListAllVrfsAsync(CancellationToken cancellationToken = default)
        => Vrfs(string.Empty, cancellationToken);

    private Task<IReadOnlyList<BgpSession>> Bgp(string query, CancellationToken cancellationToken)
        => _transport.GetCollectionAsync<BgpSession>("bgp" + query, "bgp_sessions", cancellationToken);

    private Task<IReadOnlyList<OspfNeighbour>> Ospf(string query, CancellationToken cancellationToken)
        => _transport.GetCollectionAsync<OspfNeighbour>("ospf" + query, "ospf_neighbours", cancellationToken);

    private Task<IReadOnlyList<Ospfv3Neighbour>> Ospfv3(string query, CancellationToken cancellationToken)
        => EmptyWhen(
            _transport.GetCollectionAsync<Ospfv3Neighbour>("ospfv3" + query, "ospfv3_neighbours", cancellationToken),
            System.Net.HttpStatusCode.InternalServerError,
            "Error retrieving ospfv3_nbrs");

    private Task<IReadOnlyList<Vrf>> Vrfs(string query, CancellationToken cancellationToken)
        => EmptyWhen(
            _transport.GetCollectionAsync<Vrf>("routing/vrf" + query, "vrfs", cancellationToken),
            System.Net.HttpStatusCode.NotFound,
            "VRFs do not exist");

    private static string OneDevice(int deviceId) => "?hostname=" + deviceId.ToString(CultureInfo.InvariantCulture);

    private static Task<IReadOnlyList<T>> EmptyWhen<T>(Task<IReadOnlyList<T>> request, System.Net.HttpStatusCode status, string message)
        => NoneFound.AsEmpty(request, status, message);
}

/// <summary>
/// Some LibreNMS routes say "there are none" with an error - a 404 "VRFs do
/// not exist", a 404 "No wireless sensors found" - rather than an empty list.
/// </summary>
internal static class NoneFound
{
    /// <summary>That exact status and message becomes an empty list; anything else still throws.</summary>
    public static async Task<IReadOnlyList<T>> AsEmpty<T>(Task<IReadOnlyList<T>> request, System.Net.HttpStatusCode status, string message)
    {
        try
        {
            return await request.ConfigureAwait(false);
        }
        catch (LibreNmsApiException ex) when (ex.StatusCode == status
                                              && string.Equals(ex.ServerMessage?.Trim(), message, StringComparison.OrdinalIgnoreCase))
        {
            return Array.Empty<T>();
        }
    }
}
