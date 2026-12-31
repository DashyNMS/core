# LibreNMS response fixtures

API responses from specific LibreNMS releases, for testing Core against each (#10). They follow
the shapes in that release's source (`api_functions.inc.php`, the models and migrations) and are
sanitised: names are `example.net`, addresses come from the documentation ranges, and the values
are invented. Never commit a response copied from a real network.

| Release | What changed that these cover |
|---|---|
| 26.9.1.1 | Legacy alerts: one row per rule and device (`/alerts`), no `fault_id` in the alert log; rules without per-entity settings, one using the since-removed `devices.last_ping_timetaken`; devices as every `devices` column, `override_sysContact` included |
| 26.10.0 | Per-entity faults (`/faults`, `alert_faults`), `fault_id` in the alert log; rules with `notify_per_entity` and `max_entities` (inherited and set); devices as the explicit device resource (librenms#20595), no `override_sysContact`, credentials nulled; eight cores faulting together and their alert log (with older legacy and per-fault rows); device groups, a group's members, LibreNMS's empty-group 404, and the per-resource 403s for an alert and a device group; a forwarding table with internal VLAN ids (`vlan_id`) and the VLAN table they resolve through |
| 26.11.0 | Forwarding-table entries with the direct 802.1Q `vlan` number instead of `vlan_id` (librenms#21152), including null, reserved and table-less numbers; `search/`: a synthetic network for Network Search (#91) - ARP, forwarding tables, ports by MAC, links, networks and their interfaces, an address with two MACs, a MAC on two access ports, and LibreNMS's "nothing found" and missing-route 404s |
| 26.12.0 | `ports/`: one port with `with=statistics` (#159) - discards rising, a counter reset, counters past 2^63, a first poll, an unpolled port (empty relationship), a server that ignores `with=statistics`, a missing port, the 403 for a port the account may not see, and a device port list with `with=vlans` only; `transceivers/`: a device's modules (#158) - single and four-lane modules, blank and zero fields, one in a port that isn't listed, two sharing an ENTITY-MIB index, the empty list, the older server's 404 and the 403 - with their transceiver-group readings, inventory and ports |
| 26.12.2 | `pollers/`: cluster nodes with their jobs, including a queue worker with none, and the plain pollers sent when there is no cluster (#206); the poller log, with a device never polled; empty lists, the 403 and the missing-route 404; `parents/`: devices with none and two parents (#219), the same device from `devices/{id}`, which leaves them out, the answers to setting and removing them, the 400 for removing none, the 403s for the token and for one device, and the missing-route 404; `routing/`: BGP sessions, OSPF and OSPFv3 neighbours and VRFs for every device (#221), empty lists, the 500 and 404 that mean none for OSPFv3 and VRFs, the 403 and the missing-route 404 |

`LibreNms2610ScenarioTests` runs the #10 scenarios through Core against these. `LiveServerChecks` runs the
read-only part of the integration run against a real server when `DASHYNMS_LIVE_URL` and
`DASHYNMS_LIVE_TOKEN` are set (see the class for how), and skips otherwise.