using DesktopNMS.Core.Alerting;

namespace DesktopNMS.Core.Backups;

public enum ConfigDiffRowKind
{
    Common,
    Removed,
    Added,

    /// <summary>A run of unchanged lines standing as one row.</summary>
    Hidden,
}

/// <summary>One line of a comparison, with its number on each side it's on.</summary>
/// <param name="HiddenCount">How many lines a <see cref="ConfigDiffRowKind.Hidden"/> row stands for.</param>
/// <param name="HiddenStart">What to put in <see cref="ConfigDiffOptions.ExpandedHiddenStarts"/> to show them.</param>
public sealed record ConfigDiffRow(ConfigDiffRowKind Kind, int? OldNumber, int? NewNumber, string Text, int HiddenCount = 0, int HiddenStart = -1);

/// <summary>How a comparison is shown. The defaults show every line.</summary>
public sealed record ConfigDiffOptions
{
    /// <summary>Stand unchanged lines away from any change behind one row.</summary>
    public bool OnlyChanged { get; init; }

    /// <summary>Leave out blank lines, so a change that only adds or removes them goes too.</summary>
    public bool IgnoreEmptyLines { get; init; }

    /// <summary>Hidden runs to show, by <see cref="ConfigDiffRow.HiddenStart"/>. Clear it when <see cref="IgnoreEmptyLines"/> changes: the positions move.</summary>
    public IReadOnlySet<int> ExpandedHiddenStarts { get; init; } = new HashSet<int>();
}

/// <summary>A comparison as it's shown.</summary>
/// <param name="ChangeStarts">Where in <paramref name="Rows"/> each block of changed lines begins.</param>
public sealed record ConfigDiffView(IReadOnlyList<ConfigDiffRow> Rows, IReadOnlyList<int> ChangeStarts, int AddedCount, int RemovedCount)
{
    public bool HasDifferences => AddedCount + RemovedCount > 0;
}

/// <summary>What differs between two configurations, whichever product compared them.</summary>
public sealed class ConfigDiff
{
    private readonly List<UnimusDiffRow> _rows;

    internal ConfigDiff(List<UnimusDiffRow> rows) => _rows = rows;

    /// <summary>The rows to show.</summary>
    public ConfigDiffView Build(ConfigDiffOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var built = UnimusDiffBuilder.Build(_rows, new UnimusDiffOptions
        {
            OnlyChanged = options.OnlyChanged,
            IgnoreEmptyLines = options.IgnoreEmptyLines,
            ExpandedHiddenStarts = options.ExpandedHiddenStarts,
        });
        return new ConfigDiffView(built.Rows.Select(ToRow).ToList(), built.ChangeStarts, built.AddedCount, built.RemovedCount);
    }

    /// <summary>The whole comparison as a standard unified diff, or empty when nothing differs - see <see cref="UnimusExport.ToUnifiedDiff(Models.UnimusBackupDiff, string, string, int)"/>.</summary>
    public string ToUnifiedDiff(string originalHeader, string revisedHeader) => UnimusExport.ToUnifiedDiff(_rows, originalHeader, revisedHeader);

    private static ConfigDiffRow ToRow(UnimusDiffRow row) => new(
        row.Kind switch
        {
            UnimusDiffRowKind.Removed => ConfigDiffRowKind.Removed,
            UnimusDiffRowKind.Added => ConfigDiffRowKind.Added,
            UnimusDiffRowKind.Hidden => ConfigDiffRowKind.Hidden,
            _ => ConfigDiffRowKind.Common,
        },
        row.OldNumber, row.NewNumber, row.Text, row.HiddenCount, row.HiddenStart);
}
