using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesktopNMS.Core.Demo;

/// <summary>
/// Acknowledging in the example network (#243). It's kept until the demo ends,
/// so an app that reads back what it acknowledged finds it, as on a server.
/// </summary>
internal sealed partial class DemoFleet
{
    /// <summary>Alert id to its state and note, for alerts acknowledged or returned to active during the demo.</summary>
    private readonly ConcurrentDictionary<int, (int State, string Note)> _acknowledgements = new();

    /// <summary>The example alerts as they are now.</summary>
    private IEnumerable<JsonObject> CurrentAlerts() => _alerts.Select(alert =>
    {
        var row = JsonSerializer.SerializeToNode(alert, Json)!.AsObject();
        if (_acknowledgements.TryGetValue(IdOf(alert), out var changed))
        {
            row["state"] = changed.State;
            row["note"] = changed.Note;
        }

        return row;
    });

    /// <summary>LibreNMS's answers for <c>PUT alerts/{id}</c> and <c>alerts/unmute/{id}</c>; null for any other route.</summary>
    private DemoResponse? WriteAcknowledgement(string[] parts, string body)
    {
        var unmute = parts.Length == 3 && parts[1] == "unmute";
        if (!unmute && parts.Length != 2)
        {
            return null;
        }

        var wanted = int.Parse(parts[^1], CultureInfo.InvariantCulture);
        if (_alerts.FirstOrDefault(a => IdOf(a) == wanted) is not { } alert)
        {
            return Ok(new() { ["message"] = "No Alert by that ID" });
        }

        string written;
        try
        {
            written = JsonNode.Parse(body.Length > 0 ? body : "{}") is JsonObject sent && sent["note"] is JsonValue text ? text.ToString() : string.Empty;
        }
        catch (JsonException)
        {
            return Fail(400, "We couldn't parse the provided json. Syntax error");
        }

        var line = _time.GetUtcNow().UtcDateTime.ToString("ddd, d MMM yyyy HH:mm:ss", CultureInfo.InvariantCulture) + " - Ack (demo) " + written;
        var original = (string)alert.GetType().GetProperty("note")!.GetValue(alert)!;
        string Append(string note) => note.Length == 0 ? line : note + "\n" + line;
        var state = unmute ? 1 : 2;
        _acknowledgements.AddOrUpdate(wanted, _ => (state, Append(original)), (_, before) => (state, Append(before.Note)));

        return Ok(new() { ["message"] = unmute ? "Alert has been unmuted" : "Alert has been acknowledged" });
    }
}
