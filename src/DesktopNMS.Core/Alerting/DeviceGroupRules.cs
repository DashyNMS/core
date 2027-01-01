using System.Text.Json;
using DesktopNMS.Core.Json;
using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Alerting;

/// <summary>
/// A dynamic device group's rules (#220): the same condition tree an alert
/// rule has, with the differences LibreNMS makes for groups.
/// </summary>
public static class DeviceGroupRules
{
    private static readonly char[] ListSeparators = [',', ' '];

    /// <summary>
    /// The tree in <see cref="DeviceGroup.Rules"/>, or null when there isn't
    /// one this can read in full - show those rules, but don't offer to edit
    /// them, because saving would lose the part that wasn't understood.
    /// </summary>
    public static AlertConditionNode? Parse(string? rulesJson)
    {
        if (string.IsNullOrWhiteSpace(rulesJson))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<AlertConditionNode>(rulesJson, LibreNmsJson.Options) is { IsGroup: true } root && IsReadable(root)
                ? root
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The fields to offer for a new condition: an alert rule's (see
    /// <see cref="AlertRuleCompatibility.FieldGroups"/>) without the macros,
    /// which LibreNMS's own group editor doesn't offer.
    /// </summary>
    public static IReadOnlyList<AlertConditionFieldGroup> FieldGroups(Version? serverVersion)
        => AlertRuleCompatibility.FieldGroups(serverVersion).Where(g => g.Name != "macros").ToList();

    /// <summary>
    /// Whether every group in the tree has a condition. LibreNMS saves one
    /// without, and it matches every device, so
    /// <see cref="Api.IDeviceGroupsApi.CreateDynamicAsync"/> and
    /// <see cref="Api.IDeviceGroupsApi.UpdateDynamicAsync"/> refuse it.
    /// </summary>
    public static bool IsComplete(AlertConditionNode rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return rules.Rules is { Count: > 0 } children && children.All(c => !c.IsGroup || IsComplete(c));
    }

    /// <summary>
    /// The JSON LibreNMS takes. It splits the values of <c>in</c> and
    /// <c>not_in</c> itself, at every comma and space: an array of them
    /// matches no device, and "a, b" also matches devices where the field is
    /// empty. Both are written as "a,b".
    /// </summary>
    public static string ToJson(AlertConditionNode rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return JsonSerializer.Serialize(Prepare(rules));
    }

    private static AlertConditionNode Prepare(AlertConditionNode node) => new()
    {
        Condition = node.Condition,
        Rules = node.Rules?.Select(Prepare).ToList(),
        Id = node.Id,
        Field = node.Field,
        Type = node.Type,
        Input = node.Input,
        Operator = node.Operator,
        Value = node.Operator is "in" or "not_in"
            ? AlertConditionNode.ScalarValue(string.Join(',', node.ValueList.SelectMany(v => v.Split(ListSeparators, StringSplitOptions.RemoveEmptyEntries))))
            : node.Value?.DeepClone(),
        Valid = node.Valid,
    };

    private static bool IsReadable(AlertConditionNode node) => node.IsGroup
        ? node.Condition?.ToUpperInvariant() is "AND" or "OR" && node.Rules!.All(c => c is not null && IsReadable(c))
        : !string.IsNullOrEmpty(node.Field) && !string.IsNullOrEmpty(node.Operator);
}
