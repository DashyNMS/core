using System.Collections.Immutable;
using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Services.Advisories;

internal sealed record DeviceFirmware(
    int DeviceId, string Os, string Hardware, string Version, bool Conflicting = false);

internal sealed record MappedFirmware(
    CpeProduct Product,
    string Version,
    CpeProduct? Hardware,
    CpeProduct? Alternate = null,
    string? Update = null,
    string? DisplayName = null)
{
    internal AdvisoryQuery Query => new(Product, Version, Alternate, Update);
}

internal static class FirmwareMapping
{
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
        var (firmware, status, _) = MapDetailed(device, VulnerabilityDefinitionCatalogue.Bundled);
        return (firmware, status);
    }

    internal static (MappedFirmware? Firmware, DeviceAdvisoryStatus Status, string? Reason) MapDetailed(
        DeviceFirmware device, VulnerabilityDefinitionCatalogue definitions)
    {
        if (device.Conflicting)
        {
            return (null, DeviceAdvisoryStatus.Unresolved, "Conflicting device firmware rows were reported for this device.");
        }

        if (device.Os.Length == 0 || !definitions.Entries.TryGetValue(device.Os, out var entry))
        {
            var reason = device.Os.Length == 0
                ? "Device operating system is missing."
                : $"Operating system '{device.Os}' is not covered by vulnerability definitions {definitions.FeedVersion}.";
            return (null, DeviceAdvisoryStatus.UnsupportedProduct, reason);
        }

        var hardwareOverride = device.Hardware.Length > 0
            ? entry.HardwareOverrides.FirstOrDefault(item => item.Match.Contains(device.Hardware))
            : null;
        var products = hardwareOverride is not null ? hardwareOverride.Products : entry.Products;
        if (products.IsEmpty)
        {
            return (null, DeviceAdvisoryStatus.UnsupportedProduct,
                $"Hardware model for {entry.DisplayName} is not covered by vulnerability definitions {definitions.FeedVersion}.");
        }

        if (device.Version.Length == 0)
        {
            return (null, DeviceAdvisoryStatus.MissingVersion, "Device firmware version is missing.");
        }

        var patterns = hardwareOverride is { VersionPatterns.IsEmpty: false }
            ? hardwareOverride.VersionPatterns
            : entry.VersionPatterns;
        ParsedFirmwareVersion? parsed = null;
        var timedOut = false;
        foreach (var pattern in patterns)
        {
            if (pattern.TryExtract(device.Version, out parsed, out var patternTimedOut))
            {
                break;
            }

            timedOut |= patternTimedOut;
        }

        if (parsed is null)
        {
            var reason = timedOut
                ? $"Firmware version parsing timed out for {entry.DisplayName}."
                : $"Firmware version format could not be parsed for {entry.DisplayName}.";
            return (null, DeviceAdvisoryStatus.Unresolved, reason);
        }

        var product = products[0];
        var hardware = hardwareOverride?.Hardware
            ?? (device.Hardware.Length > 0 && entry.HardwareAliases.TryGetValue(device.Hardware, out var alias) ? alias : null);
        if (hardware is not null && hardware.Vendor != product.Vendor)
        {
            return (null, DeviceAdvisoryStatus.Unresolved, "Hardware alias vendor does not match the mapped firmware product.");
        }

        return (new MappedFirmware(product, parsed.Version, hardware, products.ElementAtOrDefault(1), parsed.Update, entry.DisplayName),
            DeviceAdvisoryStatus.DataUnavailable, null);
    }

    private static string Normalize(string? value) => value?.Trim().ToLowerInvariant() ?? "";
}
