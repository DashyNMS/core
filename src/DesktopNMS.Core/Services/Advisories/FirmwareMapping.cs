using System.Collections.Immutable;
using System.Text.RegularExpressions;
using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Services.Advisories;

internal sealed record DeviceFirmware(
    int DeviceId, string Os, string Hardware, string Version, bool Conflicting = false);

internal sealed record MappedFirmware(CpeProduct Product, string Version, string VersionCore, CpeProduct? Hardware)
{
    internal AdvisoryQuery Query => new(Product, Version);

    internal bool IsNxOs => Product == FirmwareMapping.NxOs;
}

internal static partial class FirmwareMapping
{
    internal static readonly CpeProduct NxOs = new("o", "cisco", "nx-os");
    private static readonly CpeProduct FortiOs = new("o", "fortinet", "fortios");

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

        var product = device.Os switch
        {
            "nxos" => NxOs,
            "fortigate" => FortiOs,
            _ => null,
        };
        if (product is null)
        {
            return (null, DeviceAdvisoryStatus.UnsupportedProduct);
        }

        if (device.Version.Length == 0)
        {
            return (null, DeviceAdvisoryStatus.MissingVersion);
        }

        var match = (product == NxOs ? NxVersion() : NumericRelease()).Match(device.Version);
        if (!match.Success)
        {
            return (null, DeviceAdvisoryStatus.Unresolved);
        }

        var hardware = device.Hardware switch
        {
            "n9k-c93180yc-fx" or "nexus9000 c93180yc-fx" => new CpeProduct("h", "cisco", "nexus_93180yc-fx"),
            "fortigate-60f" or "fortigate 60f" => new CpeProduct("h", "fortinet", "fortigate_60f"),
            _ => null,
        };
        if (hardware is not null && hardware.Vendor != product.Vendor)
        {
            return (null, DeviceAdvisoryStatus.Unresolved);
        }

        return (new MappedFirmware(product, device.Version,
            product == NxOs ? match.Groups["core"].Value : device.Version, hardware), DeviceAdvisoryStatus.DataUnavailable);
    }

    internal static int? CompareVersions(bool isNxOs, string installed, string bound)
    {
        var regex = isNxOs ? NxVersion() : NumericRelease();
        var left = regex.Match(installed);
        var right = regex.Match(bound);
        if (!left.Success || !right.Success)
        {
            return null;
        }

        var release = (int.Parse(left.Groups["major"].Value), int.Parse(left.Groups["minor"].Value))
            .CompareTo((int.Parse(right.Groups["major"].Value), int.Parse(right.Groups["minor"].Value)));
        if (release != 0)
        {
            return release;
        }

        if (left.Groups["patch"].Success != right.Groups["patch"].Success ||
            left.Groups["train"].Value != right.Groups["train"].Value)
        {
            return null;
        }

        return (Number(left, "patch"), Number(left, "trainNumber"), Number(left, "build"))
            .CompareTo((Number(right, "patch"), Number(right, "trainNumber"), Number(right, "build")));
    }

    private static int Number(Match match, string group) =>
        match.Groups[group].Success ? int.Parse(match.Groups[group].Value) : 0;

    private static string Normalize(string? value) => value?.Trim().ToLowerInvariant() ?? "";

    [GeneratedRegex(@"\A(?<major>[0-9]{1,5})\.(?<minor>[0-9]{1,5})\.(?<patch>[0-9]{1,5})\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex NumericRelease();

    [GeneratedRegex(@"\A(?<core>(?<major>[0-9]{1,5})\.(?<minor>[0-9]{1,5}))(?:\((?<patch>[0-9]{1,5})\)(?:(?<train>[a-z])(?:(?<trainNumber>[0-9]{1,5})\((?<build>[0-9]{1,5})\))?)?)?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex NxVersion();
}
