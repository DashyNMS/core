using System.Text.Json;
using System.Text.Json.Serialization;
using DesktopNMS.Core.Json;

namespace DesktopNMS.Core.Models;

/// <summary>
/// One pluggable module (SFP, SFP+, QSFP, ...) from LibreNMS's
/// <c>GET devices/{id}/transceivers</c> (#158). Discovery fills it from each
/// vendor's own MIB, so it can name modules ENTITY-MIB inventory leaves out,
/// and every descriptive field may be missing. Blank text, and a distance or
/// wavelength of zero or less, read as null: LibreNMS stores "not reported" as
/// both, and neither is a real value.
/// </summary>
public sealed class Transceiver
{
    private string? _type;
    private string? _vendor;
    private string? _oui;
    private string? _model;
    private string? _revision;
    private string? _serial;
    private string? _manufactureDate;
    private string? _encoding;
    private string? _cable;
    private string? _connector;
    private int? _distance;
    private int? _wavelength;
    private int? _channels;

    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("device_id")]
    public int DeviceId { get; set; }

    /// <summary>The port the module sits in, from discovery; null when LibreNMS couldn't place it.</summary>
    [JsonPropertyName("port_id")]
    public int? PortId { get; set; }

    /// <summary>The vendor MIB's own index for the module, unique per device.</summary>
    [JsonPropertyName("index")]
    [JsonConverter(typeof(LooseStringConverter))]
    public string? Index { get; set; }

    /// <summary>
    /// The module's ENTITY-MIB index - the same number its readings carry in
    /// <see cref="Sensor.EntityPhysicalIndex"/>, and its row's
    /// <see cref="InventoryEntry.Index"/> when inventory lists it.
    /// </summary>
    [JsonPropertyName("entity_physical_index")]
    public int? EntityPhysicalIndex { get; set; }

    /// <summary>The module's type as the device words it, e.g. "SFP+SR" or "10G_BASE_SR_SFP".</summary>
    [JsonPropertyName("type")]
    [JsonConverter(typeof(LooseStringConverter))]
    public string? Type { get => _type; set => _type = Text(value); }

    [JsonPropertyName("vendor")]
    [JsonConverter(typeof(LooseStringConverter))]
    public string? Vendor { get => _vendor; set => _vendor = Text(value); }

    [JsonPropertyName("oui")]
    [JsonConverter(typeof(LooseStringConverter))]
    public string? Oui { get => _oui; set => _oui = Text(value); }

    [JsonPropertyName("model")]
    [JsonConverter(typeof(LooseStringConverter))]
    public string? Model { get => _model; set => _model = Text(value); }

    [JsonPropertyName("revision")]
    [JsonConverter(typeof(LooseStringConverter))]
    public string? Revision { get => _revision; set => _revision = Text(value); }

    [JsonPropertyName("serial")]
    [JsonConverter(typeof(LooseStringConverter))]
    public string? Serial { get => _serial; set => _serial = Text(value); }

    /// <summary>The date of manufacture as the module reports it; kept as text since vendors format it differently.</summary>
    [JsonPropertyName("date")]
    [JsonConverter(typeof(LooseStringConverter))]
    public string? ManufactureDate { get => _manufactureDate; set => _manufactureDate = Text(value); }

    /// <summary>
    /// Whether the module supports digital diagnostics (DDM/DOM). Null when the
    /// device doesn't say - not "no", since many platforms never report it
    /// yet still have readings.
    /// </summary>
    [JsonPropertyName("ddm")]
    public bool? Ddm { get; set; }

    [JsonPropertyName("encoding")]
    [JsonConverter(typeof(LooseStringConverter))]
    public string? Encoding { get => _encoding; set => _encoding = Text(value); }

    /// <summary>The cable or fibre kind, e.g. "SM", "MM" or "Copper".</summary>
    [JsonPropertyName("cable")]
    [JsonConverter(typeof(LooseStringConverter))]
    public string? Cable { get => _cable; set => _cable = Text(value); }

    /// <summary>The physical connector, e.g. "LC" or "RJ45".</summary>
    [JsonPropertyName("connector")]
    [JsonConverter(typeof(LooseStringConverter))]
    public string? Connector { get => _connector; set => _connector = Text(value); }

    /// <summary>Rated reach in metres.</summary>
    [JsonPropertyName("distance")]
    public int? Distance { get => _distance; set => _distance = value > 0 ? value : null; }

    /// <summary>Centre wavelength in nanometres.</summary>
    [JsonPropertyName("wavelength")]
    public int? Wavelength { get => _wavelength; set => _wavelength = value > 0 ? value : null; }

    /// <summary>How many lanes (channels) the module has, e.g. 4 for most QSFP+.</summary>
    [JsonPropertyName("channels")]
    public int? Channels { get => _channels; set => _channels = value > 0 ? value : null; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalData { get; set; }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
