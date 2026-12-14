using System.Collections.Immutable;
using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Services.Advisories;

internal sealed record DeviceFirmware(
    int DeviceId, string Os, string Hardware, string Version, bool Conflicting = false);

internal sealed record MappedFirmware(
    CpeProduct Product, string Version, CpeProduct? Hardware, CpeProduct? Alternate = null)
{
    internal AdvisoryQuery Query => new(Product, Version, Alternate);
}

internal static class FirmwareMapping
{
    private static readonly CpeProduct[] UnifiAcLite = [new("o", "ui", "unifi_ap_ac_lite_firmware")];

    private static readonly Dictionary<string, CpeProduct[]> Products = new(StringComparer.Ordinal)
    {
        ["nxos"] = [new("o", "cisco", "nx-os")],
        ["fortigate"] = [new("o", "fortinet", "fortios")],
        ["ios"] = [new("o", "cisco", "ios")],
        ["iosxe"] = [new("o", "cisco", "ios_xe")],
        ["iosxr"] = [new("o", "cisco", "ios_xr")],
        ["junos"] = [new("o", "juniper", "junos"), new("o", "juniper", "junos_os_evolved")],
        ["routeros"] = [new("o", "mikrotik", "routeros")],
        ["arubaos"] = [new("o", "arubanetworks", "arubaos")],
        ["arubaos-cx"] = [new("o", "hpe", "arubaos-cx")],
        ["panos"] = [new("o", "paloaltonetworks", "pan-os")],
    };

    internal static ImmutableArray<DeviceFirmware> VisibleDevices(IEnumerable<Device> devices) =>
        [.. devices.Where(d => d.DeviceId > 0)
            .Select(d => new DeviceFirmware(d.DeviceId, Normalize(d.Os), Normalize(d.Hardware), Normalize(d.Version)))
            .GroupBy(d => d.DeviceId)
            .OrderBy(group => group.Key)
            .Select(group => group.Distinct().Take(2).Count() == 1
                ? group.First()
                : new DeviceFirmware(group.Key, "", "", "", Conflicting: true))];

    internal static (MappedFirmware? Firmware, DeviceAdvisoryStatus Status) Map(DeviceFirmware device)
    {
        if (device.Conflicting)
        {
            return (null, DeviceAdvisoryStatus.Unresolved);
        }

        var products = device.Os == "unifi" && device.Hardware == "uap-ac-lite"
            ? UnifiAcLite
            : Products.GetValueOrDefault(device.Os);
        if (products is null)
        {
            return (null, DeviceAdvisoryStatus.UnsupportedProduct);
        }

        if (device.Version.Length == 0)
        {
            return (null, DeviceAdvisoryStatus.MissingVersion);
        }

        var product = products[0];
        var hardware = device.Hardware switch
        {
            "n9k-c93180yc-fx" or "nexus9000 c93180yc-fx" => new CpeProduct("h", "cisco", "nexus_93180yc-fx"),
            "fortigate-60f" or "fortigate 60f" => new CpeProduct("h", "fortinet", "fortigate_60f"),
            "uap-ac-lite" => new CpeProduct("h", "ui", "unifi_ap_ac_lite"),
            _ => null,
        };
        if (hardware is not null && hardware.Vendor != product.Vendor)
        {
            return (null, DeviceAdvisoryStatus.Unresolved);
        }

        return (new MappedFirmware(product, device.Version, hardware, products.ElementAtOrDefault(1)),
            DeviceAdvisoryStatus.DataUnavailable);
    }

    private static string Normalize(string? value) => value?.Trim().ToLowerInvariant() ?? "";
}
