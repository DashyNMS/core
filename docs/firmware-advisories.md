# Firmware advisories

Core checks firmware against the NIST National Vulnerability Database (NVD) and the CISA Known Exploited Vulnerabilities (KEV) catalogue. It evaluates applicability against LibreNMS API v0 device rows on the client. A potential match means the visible evidence meets the advisory conditions. KEV is a property of the CVE and does not establish that a device was compromised.

Core loads declarative OS-to-CPE mappings and timeout-bounded version-parsing rules from `VulnerabilityDefinitionStore` (mirroring `SensorDefinitionStore`). A baseline `vulnerability-definitions.json` snapshot is embedded inside Core for offline and fresh installs; apps can refresh checksum-verified updates from `DashyNMS/vulnerability-definitions` (or a custom GitHub repository URL) and optionally layer a local custom definitions JSON file on top. Downloading vulnerability definitions is a static public fetch that sends zero device data.

Core looks up the mapped product in NVD's CPE dictionary and compares the parsed release (and optional update) with published CPE version and update fields. If it finds one concrete CPE, it uses that name for the CVE lookup and reads NVD's expanded match criteria to establish membership in version ranges. The client evaluates the advisory's AND, OR, negation, and hardware conditions.

If the dictionary has no unique name for the release, Core reads the product's CVEs and compares the version with their ranges itself. It does this for releases that are dotted numbers and for every release from `productMappings`, and adds the `ReleaseNotListed` caveat. Numbers decide the order; where letters would have to (`17.3.1a` and `17.3.1`, or two IOS trains), the CVE is unresolved. A mapping with two possible products stays unresolved unless exactly one of them lists the release.

NVD can file one product's CVEs under several names. Core checks each name in the definitions' `productNames` and combines the results by CVE. If one name has no answer yet, matches under the others are still shown, with `IsCurrent` false and a `StatusReason`.

A version that cannot be parsed, or evidence that is insufficient, is reported as unresolved with a `StatusReason`.

## Consumer contract

- Create one `AdvisoryRefreshService` for the active account and connection, optionally passing a shared `VulnerabilityDefinitionStore`. Pass stable, opaque application IDs that distinguish access scopes. Dispose the old service when you switch accounts or servers. The default cache lives under `AppPaths.DataDirectory`.
- `AdvisorySnapshot.Definitions` reports the loaded feed version, source (`Bundled`, `Remote`, `BundledWithCustomOverrides`, `RemoteWithCustomOverrides`), and supported OS count; each `DeviceAdvisoryResult` also exposes `OperatingSystem` and `StatusReason` so UIs can explain unsupported or unresolved devices clearly.
- Show `DeviceAdvisoryResult.Caveats` with the result, including when there are no matches. They say why it can be incomplete or wrong, and they don't hide matches. Treat a value your app doesn't know as `Other`.
- To list what the definitions cover, use `VulnerabilityDefinitionStore.GetCoverage()`, and read it again after `Changed`. `PreviewMapping` shows how an OS, model and version would be read. Neither sends anything to NVD, so they work before the user opts in.
- Display `ConsentDisclosure` and wait for acceptance before calling `EnableAfterDisclosure()`. Checks default to off. NVD receives mapped product fields and a published CPE name after a unique release match, plus pagination parameters. When NVD does not list the release, it receives only the product. CISA receives a request for its public catalogue.
- Pass the current connection's authorised `Device` rows to `UpdateVisibleDevices` before reading a snapshot or refreshing. The input replaces the visible set. Use `isComplete: false` for partial or last-known offline inventories. Pass only rows the active scope is still authorised to use. On permission loss, remove the inaccessible rows immediately. An offline restart can show cached advisory evidence after the host supplies those rows again.
- Call `RefreshAsync()` from the active inventory poll. Core limits automatic attempts to once a day per mapped product and version. Pass `manual: true` for a retry and use the cancellation token to stop the poll. Interrupted pages can resume within two days.
- Share `IAdvisorySnapshotProvider` with read-only consumers such as Intelligence. Read `Snapshot` again after an inventory or consent change. Use `SourceRetrievedAt`, `IsCurrent`, `HasPartialCoverage` and `LastSuccess` to explain coverage and age. `IsCurrent` describes the outcome of the latest lookup. Calculate elapsed age from the source timestamp. `IsKevCurrent` describes the latest catalogue attempt. An unavailable source and a complete lookup with no known match have distinct statuses.
- Use the keys returned by `RefreshAsync()` for notifications. The first complete inventory with complete NVD lookups establishes a quiet baseline. Partial or offline inventories leave it intact. Core persists seen device/CVE pairs for the connection across restarts.
- Call `Disable()` when the user turns checks off. It cancels pending work and clears that connection's cache and baseline. On sign-out, call `SignOut()` to cancel pending work and clear the signed-out account's saved connections. `Dispose()` ends the active session and preserves its cache for the next launch.

## Intelligence

`IntelligenceToolAllowlist` allows one advisory lookup, `firmware_vulnerabilities`. It reads the stored `AdvisorySnapshot` and never starts a check, so a question sends nothing to NVD or CISA. What it returns does go to the model the user chose, so the app's Intelligence consent and provider choice apply to it as to any other lookup. The consent notice has to name it, which is why `IntelligenceConsent.CurrentVersion` went up to 4 and is asked again.

The lookup is implemented in `DashyNMS.Agent.Shared` (DashyNMS/mcp#220), from `2.1.0-edge.30`, built from MCP commit `fe6767dc4e3b59d1a61ab19b2fcb0bc795a8f7d7`. Use that or later:

- **In process (Mobile):** pass `() => service.Snapshot` to `HostFirmwareVulnerabilities.Create`.
- **Bundled MCP server (Desktop):** pass the service's data directory, account ID and connection ID in `DASHYNMS_ADVISORIES_DIRECTORY`, `DASHYNMS_ADVISORIES_ACCOUNT` and `DASHYNMS_ADVISORIES_CONNECTION`. Pass its `VulnerabilityDefinitionPaths` in `DASHYNMS_VULNERABILITY_DEFINITIONS_DIRECTORY` and `DASHYNMS_VULNERABILITY_DEFINITIONS_SETTINGS` too, so that both map firmware to products the same way. The server reads the cache file. Its format is private to Core, so build the server and the app on the same Core version.

Saving, disabling and signing out wait briefly on Windows for another process that is reading the cache.

## Coverage

The bundled definitions 26.12.3 cover 167 LibreNMS operating systems. `VulnerabilityDefinitionStore.GetCoverage()` lists them with their products and caveats, and their sources are in [DashyNMS/vulnerability-definitions](https://github.com/DashyNMS/vulnerability-definitions/tree/main/definitions). A definitions file holds an OS in one of two sections:

- `entries`: operating system and firmware CPEs, which every version of Core reads.
- `productMappings`: application CPEs, and an OS that covers several products. Core before this change ignores the section and reports those devices as unsupported.

A custom definitions file can use either section, and replaces the OS whichever one the feed uses.

NVD pairs a model's firmware, `x_firmware`, with its hardware, `x`. When the definitions choose such a product by model, Core treats that hardware as present.

Conditional advisories may require software, hardware or platform data beyond the visible inventory. The synthetic NX-OS fixture includes a range and a negated build. The refresh tests cover affected and fixed releases across the mapped families.

## Sources

This product uses data from the NVD API but is not endorsed or certified by the NVD. [NVD CVE API](https://nvd.nist.gov/developers/vulnerabilities) · [NVD CPE and CPE Match APIs](https://nvd.nist.gov/developers/products)

CISA publishes the Known Exploited Vulnerabilities Catalogue under CC0 1.0. [CISA KEV data and licence](https://github.com/cisagov/kev-data#license)

LibreNMS provides the OS names and NVD aliases used for [NX-OS](https://github.com/librenms/librenms/blob/26.12.0/resources/definitions/os_detection/nxos.yaml) and [FortiOS](https://github.com/librenms/librenms/blob/26.12.0/resources/definitions/os_detection/fortigate.yaml).
