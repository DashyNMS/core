using System.Net;
using DesktopNMS.Core.Api;

namespace DesktopNMS.Core.Models;

/// <summary>A port's description as LibreNMS holds it (#209).</summary>
/// <param name="Text">The description, or null for none.</param>
/// <param name="IsAwaitingPoll">It was cleared, and LibreNMS fills in the device's own at the next poll. <paramref name="Text"/> is null until then.</param>
public sealed record PortDescription(string? Text, bool IsAwaitingPoll)
{
    /// <summary>LibreNMS's column length. It answers a longer one with a bare 500, which can't be told from its failed permission check.</summary>
    public const int MaxLength = 255;

    /// <summary>What LibreNMS stores in place of a cleared description until the next poll.</summary>
    internal const string ClearedText = "repoll";

    /// <summary>
    /// "0" and "repoll", which LibreNMS takes as a request to clear the
    /// description instead of saving them. An editor should say so rather
    /// than send them.
    /// </summary>
    public static bool IsReserved(string? text) => text?.Trim() is "0" or ClearedText;

    /// <summary>
    /// The port has gone, or this account can't see it: LibreNMS answers both
    /// with the same 400, where a server without the route answers 404.
    /// </summary>
    public static bool IsPortUnavailable(LibreNmsApiException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.StatusCode == HttpStatusCode.BadRequest
            && exception.ServerMessage?.StartsWith("Invalid port ID", StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>Reads what LibreNMS stores, so "repoll" is never shown as if someone wrote it.</summary>
    internal static PortDescription FromStored(string? stored)
        => stored == ClearedText ? new(null, true) : new(string.IsNullOrWhiteSpace(stored) ? null : stored, false);
}
