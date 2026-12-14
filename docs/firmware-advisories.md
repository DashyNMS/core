# Firmware advisories

Core checks firmware against the NIST National Vulnerability Database (NVD) and the CISA Known Exploited Vulnerabilities (KEV) catalogue. It evaluates applicability against LibreNMS API v0 device rows on the client. A potential match means the visible evidence meets the advisory conditions. KEV is a property of the CVE and does not establish that a device was compromised.

## Consumer contract

- Create one `AdvisoryRefreshService` for the active account and connection. Pass stable, opaque application IDs that distinguish access scopes. Dispose the old service when you switch accounts or servers. The default cache lives under `AppPaths.DataDirectory`.
- Display `ConsentDisclosure` and wait for acceptance before calling `EnableAfterDisclosure()`. Checks default to off. NVD receives the mapped CPE vendor, product and firmware version, plus pagination parameters. CISA receives a request for its public catalogue.
- Pass the current connection's authorised `Device` rows to `UpdateVisibleDevices` before reading a snapshot or refreshing. The input replaces the visible set. Use `isComplete: false` for partial or last-known offline inventories. Pass only rows the active scope is still authorised to use. On permission loss, remove the inaccessible rows immediately. An offline restart can show cached advisory evidence after the host supplies those rows again.
- Call `RefreshAsync()` from the active inventory poll. Core limits automatic attempts to once a day per mapped product and version. Pass `manual: true` for a retry and use the cancellation token to stop the poll. Interrupted pages can resume within two days.
- Share `IAdvisorySnapshotProvider` with read-only consumers such as Intelligence. Read `Snapshot` again after an inventory or consent change. Use `SourceRetrievedAt`, `IsCurrent`, `HasPartialCoverage` and `LastSuccess` to explain coverage and age. `IsCurrent` describes the outcome of the latest lookup. Calculate elapsed age from the source timestamp. `IsKevCurrent` describes the latest catalogue attempt. An unavailable source and a complete lookup with no known match have distinct statuses.
- Use the keys returned by `RefreshAsync()` for notifications. The first complete inventory with complete NVD lookups establishes a quiet baseline. Partial or offline inventories leave it intact. Core persists seen device/CVE pairs for the connection across restarts.
- Call `Disable()` when the user turns checks off. It cancels pending work and clears that connection's cache and baseline. On sign-out, call `SignOut()` to cancel pending work and clear the signed-out account's saved connections. `Dispose()` ends the active session and preserves its cache for the next launch.

## Coverage

| Family | LibreNMS OS | Support |
| --- | --- | --- |
| Cisco IOS | `ios` | Unsupported |
| Cisco IOS XE | | Unsupported |
| Cisco IOS XR | `iosxr` | Unsupported |
| Cisco NX-OS | `nxos` | Numeric major/minor and validated parenthesised builds such as `7.0(3)I7(8)`. Verified hardware alias for Nexus 93180YC-FX. |
| Fortinet FortiOS | `fortigate` | Three-component releases such as `7.2.3`. Verified hardware alias for FortiGate 60F. |
| Juniper Junos | `junos` | Unsupported |
| MikroTik RouterOS | `routeros` | Unsupported |
| ArubaOS | | Unsupported |
| ArubaOS-CX | | Unsupported |
| Palo Alto PAN-OS | `panos` | Unsupported |
| UniFi | | Unsupported |

Conditional advisories may require software, hardware or platform data beyond the visible inventory. Core reports unresolved applicability when it cannot establish a required condition or compare release trains. The synthetic NX-OS fixture includes a range and a negated build. It is shared by the feed, applicability and refresh tests.

## Sources

This product uses data from the NVD API but is not endorsed or certified by the NVD. [NVD CVE API](https://nvd.nist.gov/developers/vulnerabilities)

CISA publishes the Known Exploited Vulnerabilities Catalogue under CC0 1.0. [CISA KEV data and licence](https://github.com/cisagov/kev-data#license)

LibreNMS provides the OS names and NVD aliases used for [NX-OS](https://github.com/librenms/librenms/blob/26.12.0/resources/definitions/os_detection/nxos.yaml) and [FortiOS](https://github.com/librenms/librenms/blob/26.12.0/resources/definitions/os_detection/fortigate.yaml).
