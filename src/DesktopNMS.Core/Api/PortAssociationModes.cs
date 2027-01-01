namespace DesktopNMS.Core.Api;

/// <summary>
/// How LibreNMS recognises a port it already knows when the device renumbers
/// its ports, for <see cref="AddDeviceRequest.PortAssociationMode"/>. Names
/// rather than an enum, because LibreNMS takes the name on every release:
/// before 26.11 it stored a number, and turned the name into it itself.
/// </summary>
public static class PortAssociationModes
{
    /// <summary>By number - LibreNMS's own default. A renumbered port loses its history.</summary>
    public const string IfIndex = "ifIndex";

    /// <summary>By short name, such as "Gi1/0/1".</summary>
    public const string IfName = "ifName";

    /// <summary>By description, such as "GigabitEthernet1/0/1".</summary>
    public const string IfDescr = "ifDescr";

    /// <summary>By the description an administrator gave it, so each has to be set and different.</summary>
    public const string IfAlias = "ifAlias";

    /// <summary>Every mode, in LibreNMS's order.</summary>
    public static IReadOnlyList<string> All { get; } = [IfIndex, IfName, IfDescr, IfAlias];

    /// <summary>The mode as LibreNMS spells it, whatever case it was typed in, or null if there's no such mode. LibreNMS is strict about the case.</summary>
    public static string? Parse(string? value)
        => All.FirstOrDefault(mode => string.Equals(mode, value?.Trim(), StringComparison.OrdinalIgnoreCase));
}
