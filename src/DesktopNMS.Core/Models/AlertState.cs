using DesktopNMS.Core.Localisation;

namespace DesktopNMS.Core.Models;

/// <summary>
/// Value of the alerts.state column in LibreNMS.
/// </summary>
public enum AlertState
{
    /// <summary>The condition has cleared. LibreNMS calls this "recovered".</summary>
    Recovered = 0,

    /// <summary>Firing and not acknowledged.</summary>
    Active = 1,

    /// <summary>Acknowledged by an operator.</summary>
    Acknowledged = 2,

    /// <summary>Condition worsened (seen in alert history rather than the alerts table).</summary>
    Worse = 3,

    /// <summary>Condition improved but has not cleared.</summary>
    Better = 4,
}

public static class AlertStateExtensions
{
    public static AlertState FromValue(int value) => value switch
    {
        0 => AlertState.Recovered,
        1 => AlertState.Active,
        2 => AlertState.Acknowledged,
        3 => AlertState.Worse,
        4 => AlertState.Better,
        _ => AlertState.Active,
    };

    /// <summary>The state as the interface shows it, in the current interface language (#169) - not for logs or matching.</summary>
    public static string ToDisplayString(this AlertState state) => state switch
    {
        AlertState.Recovered => Strings.AlertState_Recovered,
        AlertState.Active => Strings.AlertState_Active,
        AlertState.Acknowledged => Strings.AlertState_Acknowledged,
        AlertState.Worse => Strings.AlertState_Worse,
        AlertState.Better => Strings.AlertState_Better,
        _ => Strings.AlertState_Unknown,
    };
}
