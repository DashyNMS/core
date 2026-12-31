using System.Text.Json.Serialization;

namespace DesktopNMS.Core.Models;

/// <summary>
/// One device's latest backup - a row of <c>devices/backups/latest</c>. Its
/// <see cref="UnimusBackup.Bytes"/> is always null: Unimus sends every
/// configuration whole, and a network's worth isn't kept to read some dates.
/// </summary>
public sealed class UnimusLatestBackup
{
    [JsonPropertyName("deviceId")]
    public int DeviceId { get; set; }

    [JsonPropertyName("backup")]
    public UnimusBackup? Backup { get; set; }
}

/// <summary>
/// A device from <c>devices/findByChangedBackup</c>. Its backups include ones
/// that began before the range, so check <see cref="UnimusBackup.ValidSince"/>,
/// and carry neither type nor content.
/// </summary>
public sealed class UnimusChangedDevice
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("backups")]
    public List<UnimusBackup> Backups { get; set; } = new();
}
