using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopNMS.Core.Configuration;

/// <summary>
/// Reads and writes one dashboard as a file to share or move to another
/// computer (desktop#93). Its own small envelope, not a slice of the settings
/// file, so a dashboard file never carries server addresses, credentials or
/// any other setting, and a later version can tell it's a dashboard and which
/// shape it has.
/// </summary>
public static class DashboardFile
{
    /// <summary>The extension the save and open dialogs offer.</summary>
    public const string Extension = ".dashboard";

    /// <summary>Written as <c>format</c> so a file picked by mistake - a settings file, say - is refused rather than read as an empty dashboard.</summary>
    public const string Format = "dashynms-dashboard";

    /// <summary>
    /// The newest shape this version writes and reads. Version 2 added
    /// <see cref="DashboardDefinition.CustomMapId"/>; a grid dashboard is
    /// still written as version 1, so older versions keep opening it, while
    /// they refuse a map dashboard rather than open it as an empty grid.
    /// </summary>
    public const int CurrentVersion = 2;

    private const int GridVersion = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Write(DashboardDefinition dashboard)
    {
        ArgumentNullException.ThrowIfNull(dashboard);

        var file = new Envelope
        {
            Format = Format,
            Version = string.IsNullOrWhiteSpace(dashboard.CustomMapId) ? GridVersion : CurrentVersion,
            Name = dashboard.Name,
            Widgets = dashboard.Clone().Widgets,
            CustomMapId = string.IsNullOrWhiteSpace(dashboard.CustomMapId) ? null : dashboard.CustomMapId.Trim(),
        };
        return JsonSerializer.Serialize(file, Options);
    }

    /// <summary>
    /// The dashboard in <paramref name="json"/>, normalised, with the ids it
    /// was saved with - give it fresh ones before adding it. Throws
    /// <see cref="FormatException"/> with a message fit to show when the file
    /// isn't a dashboard or comes from a newer version.
    /// </summary>
    public static DashboardDefinition Read(string json)
    {
        Envelope? file;
        try
        {
            file = JsonSerializer.Deserialize<Envelope>(json, Options);
        }
        catch (JsonException)
        {
            throw new FormatException("This file isn't a DashyNMS dashboard.");
        }

        if (file is null || !string.Equals(file.Format, Format, StringComparison.Ordinal))
        {
            throw new FormatException("This file isn't a DashyNMS dashboard.");
        }

        if (file.Version > CurrentVersion)
        {
            throw new FormatException("This dashboard was saved by a newer version of DashyNMS. Update DashyNMS to open it.");
        }

        var dashboard = new DashboardDefinition
        {
            Name = file.Name ?? DashboardDefinition.DefaultName,
            Widgets = file.Widgets ?? new List<DashboardWidget>(),
            CustomMapId = file.CustomMapId,
        };
        dashboard.Normalise();
        return dashboard;
    }

    private sealed class Envelope
    {
        public string? Format { get; set; }

        public int Version { get; set; }

        public string? Name { get; set; }

        public List<DashboardWidget>? Widgets { get; set; }

        public string? CustomMapId { get; set; }
    }
}
