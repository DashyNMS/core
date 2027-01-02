using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesktopNMS.Core.Demo;

/// <summary>The example network's port descriptions (#209). Changes are kept until the demo ends.</summary>
internal sealed partial class DemoFleet
{
    /// <summary>How long a cleared description takes to come back: a real poll is up to five minutes away, too long to wait in a demo.</summary>
    internal static readonly TimeSpan DescriptionPollTime = TimeSpan.FromSeconds(30);

    /// <summary>What was set by port, or null and when it was cleared.</summary>
    private readonly ConcurrentDictionary<int, (string? Text, DateTime At)> _descriptions = new();

    /// <summary>The port's ifAlias now: what was set, "repoll" just after clearing it, or the device's own.</summary>
    private string AliasNow(ExamplePort port)
        => !_descriptions.TryGetValue(port.Id, out var change) ? port.Alias
            : change.Text ?? (_time.GetUtcNow().UtcDateTime < change.At + DescriptionPollTime ? Models.PortDescription.ClearedText : port.Alias);

    /// <summary>PATCH ports/{id}/description, with LibreNMS's own answers.</summary>
    private DemoResponse WriteDescription(string portId, string body)
    {
        if (PortById(portId) is not { } port)
        {
            return Fail(400, "Invalid port ID.");
        }

        string? text;
        try
        {
            text = JsonNode.Parse(body.Length > 0 ? body : "{}") is JsonObject sent && sent["description"] is JsonValue value ? value.ToString() : null;
        }
        catch (JsonException)
        {
            return Fail(400, "We couldn't parse the provided json. Syntax error");
        }

        // As PHP's empty() reads it.
        var cleared = text is null or "" or "0" or Models.PortDescription.ClearedText;
        _descriptions[port.Id] = (cleared ? null : text, _time.GetUtcNow().UtcDateTime);
        return Ok(new() { ["message"] = cleared ? "Port description cleared." : "Port description updated." });
    }

    private DemoResponse ReadDescription(string portId)
        => PortById(portId) is { } port ? Ok(new() { ["port_description"] = AliasNow(port) }) : Fail(400, "Invalid port ID.");

    private ExamplePort? PortById(string portId) => int.TryParse(portId, out var id) ? _ports.FirstOrDefault(p => p.Id == id) : null;
}
