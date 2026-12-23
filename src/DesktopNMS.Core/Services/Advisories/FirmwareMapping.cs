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
    string? DisplayName = null,
    ImmutableArray<CpeProduct> OtherNames = default,
    ImmutableArray<VulnerabilityCaveat> Caveats = default,
    bool IsProductMapping = false)
{
    /// <summary>One lookup per name NVD uses for the product, because it splits the CVEs between them.</summary>
    internal ImmutableArray<AdvisoryQuery> Queries
    {
        get
        {
            var names = OtherNames.IsDefault ? [] : OtherNames;
            var primary = new AdvisoryQuery(Product, Version, Alternate, Update, IsProductMapping || !names.IsEmpty);
            return [primary, .. names.Select(name => new AdvisoryQuery(name, Version, null, Update, true))];
        }
    }

    /// <summary>
    /// The model a lookup's CVEs require. NVD pairs <c>x_firmware</c> with hardware <c>x</c>, and the
    /// firmware was chosen by model, so the hardware is known even without an alias.
    /// </summary>
    internal CpeProduct? HardwareFor(AdvisoryQuery query)
    {
        const string suffix = "_firmware";
        var product = query.Product;
        return Hardware ?? (product.Product.Length > suffix.Length && product.Product.EndsWith(suffix, StringComparison.Ordinal)
            ? new CpeProduct("h", product.Vendor, product.Product[..^suffix.Length])
            : null);
    }
}

internal static class FirmwareMapping
{
    internal static ImmutableArray<DeviceFirmware> VisibleDevices(IEnumerable<Device> devices) =>
        [.. devices.Where(d => d.DeviceId > 0)
            .Select(d => Read(d.DeviceId, d.Os, d.Hardware, d.Version))
            .GroupBy(d => d.DeviceId)
            .OrderBy(group => group.Key)
            .Select(group => group.Distinct().Take(2).Count() == 1
                ? group.First()
                : new DeviceFirmware(group.Key, "", "", "", Conflicting: true))];

    internal static DeviceFirmware Read(int deviceId, string? os, string? hardware, string? version) =>
        new(deviceId, Normalize(os), Normalize(hardware), Normalize(version));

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

        if (definitions.Mappings.TryGetValue(device.Os, out var mapping))
        {
            return MapProduct(device, mapping, definitions);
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
        var timedOut = false;
        if (Parse(patterns, device.Version, ref timedOut) is not { } parsed)
        {
            return (null, DeviceAdvisoryStatus.Unresolved, Unparsed(entry.DisplayName, timedOut));
        }

        var product = products[0];
        var hardware = hardwareOverride?.Hardware
            ?? (device.Hardware.Length > 0 && entry.HardwareAliases.TryGetValue(device.Hardware, out var alias) ? alias : null);
        if (hardware is not null && hardware.Vendor != product.Vendor)
        {
            return (null, DeviceAdvisoryStatus.Unresolved, "Hardware alias vendor does not match the mapped firmware product.");
        }

        return (new MappedFirmware(product, parsed.Version, hardware, products.ElementAtOrDefault(1), parsed.Update,
                entry.DisplayName, definitions.OtherNames(product)),
            DeviceAdvisoryStatus.DataUnavailable, null);
    }

    private static (MappedFirmware? Firmware, DeviceAdvisoryStatus Status, string? Reason) MapProduct(
        DeviceFirmware device, VulnerabilityOsMapping definition, VulnerabilityDefinitionCatalogue definitions)
    {
        var candidates = definition.Mappings.Where(item => item.Covers(device.Hardware)).ToArray();
        if (candidates.Length == 0)
        {
            return (null, DeviceAdvisoryStatus.UnsupportedProduct,
                $"Hardware model for {definition.DisplayName} is not covered by vulnerability definitions {definitions.FeedVersion}.");
        }

        if (device.Version.Length == 0)
        {
            return (null, DeviceAdvisoryStatus.MissingVersion, "Device firmware version is missing.");
        }

        var timedOut = false;
        foreach (var candidate in candidates)
        {
            if (Parse(candidate.VersionPatterns, device.Version, ref timedOut) is { } parsed)
            {
                return (new MappedFirmware(candidate.Product, parsed.Version, null, null, parsed.Update, definition.DisplayName,
                    definitions.OtherNames(candidate.Product), candidate.Caveats, IsProductMapping: true),
                    DeviceAdvisoryStatus.DataUnavailable, null);
            }
        }

        return (null, DeviceAdvisoryStatus.Unresolved, Unparsed(definition.DisplayName, timedOut));
    }

    private static ParsedFirmwareVersion? Parse(
        ImmutableArray<CompiledVersionPattern> patterns, string version, ref bool timedOut)
    {
        foreach (var pattern in patterns)
        {
            if (pattern.TryExtract(version, out var parsed, out var patternTimedOut))
            {
                return parsed;
            }

            timedOut |= patternTimedOut;
        }

        return null;
    }

    private static string Unparsed(string displayName, bool timedOut) => timedOut
        ? $"Firmware version parsing timed out for {displayName}."
        : $"Firmware version format could not be parsed for {displayName}.";

    private static string Normalize(string? value) => value?.Trim().ToLowerInvariant() ?? "";
}
