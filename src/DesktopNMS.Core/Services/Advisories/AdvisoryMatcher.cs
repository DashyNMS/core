using System.Collections.Immutable;

namespace DesktopNMS.Core.Services.Advisories;

internal static class AdvisoryMatcher
{
    private enum Truth { No, Unknown, Yes }

    private sealed record Evaluation(
        Truth Condition, Truth Affected, ImmutableArray<AdvisoryRange> Ranges, string? Missing = null);

    private static readonly Evaluation UnknownProduct = new(Truth.Unknown, Truth.No, [],
        "The inventory does not establish whether the required product or hardware model is present.");
    private static readonly Evaluation MissingCriteria = new(Truth.Unknown, Truth.Unknown, [],
        "NVD did not supply usable applicability criteria.");

    internal static DeviceAdvisory? Match(CpeProduct? hardware, CpeIdentity installed,
        NvdApplicability applicability, NvdAdvisory advisory, KevCatalogue? kev)
    {
        if (string.Equals(advisory.Status, "Rejected", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var result = advisory.Configurations.IsEmpty
            ? MissingCriteria
            : Combine("OR", false, advisory.Configurations.Select(config => Evaluate(hardware, installed, applicability, config)));
        if (result.Affected == Truth.No)
        {
            return null;
        }

        var isPotential = result.Affected == Truth.Yes;
        var kevEntry = kev?.Entries.TryGetValue(advisory.Id, out var dateAdded) == true
            ? new AdvisoryKev(dateAdded, kev.Published, kev.RetrievedAt)
            : null;
        return new DeviceAdvisory(advisory.Id, advisory.Summary,
            AsUtc(advisory.Published), AsUtc(advisory.LastModified),
            advisory.Scores, kevEntry,
            [.. advisory.References.Prepend($"https://nvd.nist.gov/vuln/detail/{advisory.Id}").Distinct()],
            isPotential ? AdvisoryApplicability.PotentialMatch : AdvisoryApplicability.Unresolved,
            result.Ranges,
            isPotential ? null : result.Missing);
    }

    private static Evaluation Evaluate(CpeProduct? hardware, CpeIdentity installed,
        NvdApplicability applicability, NvdConfiguration? config)
    {
        if (config is null || config.Nodes.IsDefaultOrEmpty)
        {
            return MissingCriteria;
        }

        var operation = config.Operator ?? (config.Nodes.Length == 1 ? "OR" : null);
        return Combine(operation, config.Negate, config.Nodes.Select(node =>
            node is null || node.CpeMatch.IsDefaultOrEmpty
                ? MissingCriteria
                : Combine(node.Operator, node.Negate, node.CpeMatch.Select(item => Evaluate(hardware, installed, applicability, item)))));
    }

    private static Evaluation Combine(string? operation, bool negate, IEnumerable<Evaluation> children)
    {
        var nodes = children.ToArray();
        if (operation is not ("AND" or "OR"))
        {
            return new Evaluation(Truth.Unknown,
                nodes.Any(node => node.Affected != Truth.No) ? Truth.Unknown : Truth.No, [], MissingCriteria.Missing);
        }

        var and = operation == "AND";
        var condition = and ? nodes.Min(node => node.Condition) : nodes.Max(node => node.Condition);
        var missing = nodes.FirstOrDefault(node => node.Missing is not null)?.Missing;
        if (negate)
        {
            return new Evaluation(condition switch { Truth.Yes => Truth.No, Truth.No => Truth.Yes, _ => Truth.Unknown },
                Truth.No, [], missing);
        }

        var affected = nodes.Max(node => node.Affected);
        if (and)
        {
            affected = (Truth)Math.Min((int)affected, (int)condition);
        }

        return new Evaluation(condition, affected, affected == Truth.No ? [] :
            [.. nodes.Where(node => node.Affected != Truth.No).SelectMany(node => node.Ranges).Distinct()], missing);
    }

    private static Evaluation Evaluate(CpeProduct? hardware, CpeIdentity installed,
        NvdApplicability applicability, NvdCriterion? item)
    {
        if (item is null || CpeIdentity.Read(item.Criteria) is not { } criterion)
        {
            return MissingCriteria;
        }

        var fields = criterion.Fields;
        var identity = criterion.Product;
        var isHardware = identity.Part == "h";
        if (identity.Part is not ("h" or "o") && identity != installed.Product)
        {
            return UnknownProduct;
        }

        var target = isHardware ? hardware : installed.Product;
        var hasWildcardIdentity = fields.Take(3).Any(field => field.Contains('*') || field.Contains('?'));
        if (hasWildcardIdentity || target is null)
        {
            return item.Vulnerable ? UnknownProduct with { Affected = Truth.Unknown } : UnknownProduct;
        }

        if (target != identity)
        {
            return !isHardware && item.Vulnerable ? new Evaluation(Truth.No, Truth.No, []) : UnknownProduct;
        }

        var hasVersionBounds = item.VersionStartIncluding is not null || item.VersionStartExcluding is not null ||
            item.VersionEndIncluding is not null || item.VersionEndExcluding is not null;
        var condition = isHardware
            ? !hasVersionBounds && (fields[3] is "*" or "-") && fields.Skip(4).All(value => value == "*")
                ? Truth.Yes : Truth.Unknown
            : VersionMatches(installed, applicability, criterion, item, hasVersionBounds);
        var range = new AdvisoryRange(item.Criteria, item.VersionStartIncluding, item.VersionStartExcluding,
            item.VersionEndIncluding, item.VersionEndExcluding);
        return new Evaluation(condition, item.Vulnerable ? condition : Truth.No,
            item.Vulnerable && condition != Truth.No ? [range] : [],
            condition == Truth.Unknown ? "The reported release or platform does not establish the required CPE attributes." : null);
    }

    private static Truth VersionMatches(CpeIdentity installed, NvdApplicability applicability,
        CpeIdentity criterion, NvdCriterion item, bool hasVersionBounds)
    {
        if (item.MatchCriteriaId is { } id)
        {
            if (applicability.Included.Contains(id))
            {
                return Truth.Yes;
            }
            if (applicability.Excluded.Contains(id))
            {
                return Truth.No;
            }
        }

        if (applicability.Inferred)
        {
            return InferredMatch(installed, criterion, item, hasVersionBounds);
        }

        if (hasVersionBounds || criterion.Fields.Skip(5).Any(value => value != "*") ||
            (criterion.Version != "*" && criterion.Version.Any(c => c is '*' or '?')))
        {
            return Truth.Unknown;
        }

        return ReleaseMatches(installed, criterion);
    }

    /// <summary>
    /// Compares a release that NVD's dictionary doesn't list. A version outside the range rules the
    /// criterion out whatever its other attributes say; those only matter once the version fits.
    /// </summary>
    private static Truth InferredMatch(
        CpeIdentity installed, CpeIdentity criterion, NvdCriterion item, bool hasVersionBounds)
    {
        if (criterion.Version != "*" && (hasVersionBounds || criterion.Version.Any(c => c is '*' or '?')))
        {
            return Truth.Unknown;
        }

        var matches = hasVersionBounds
            ? (Truth)Math.Min((int)WithinRange(installed, item), (int)UpdateMatches(installed, criterion))
            : criterion.Version != "*" && FirmwareVersion.Compare(installed.Version, criterion.Version) == 0
                ? UpdateMatches(installed, criterion)
                : ReleaseMatches(installed, criterion);
        return matches == Truth.Yes && criterion.Fields.Skip(5).Any(value => value != "*") ? Truth.Unknown : matches;
    }

    private static Truth WithinRange(CpeIdentity installed, NvdCriterion item)
    {
        return new[]
        {
            Satisfies(item.VersionStartIncluding, order => order >= 0),
            Satisfies(item.VersionStartExcluding, order => order > 0),
            Satisfies(item.VersionEndIncluding, order => order <= 0),
            Satisfies(item.VersionEndExcluding, order => order < 0),
        }.Min();

        Truth Satisfies(string? bound, Func<int, bool> test)
        {
            if (bound is null)
            {
                return Truth.Yes;
            }

            var order = FirmwareVersion.Compare(installed.Version, bound);
            if (order is null or 0 && installed.Update is not ("*" or "-"))
            {
                // The bound may name an update of the same release, such as 21.4r3-s5.
                order = FirmwareVersion.Compare(installed.Version + installed.Update, bound);
            }

            return order is not { } known ? Truth.Unknown : test(known) ? Truth.Yes : Truth.No;
        }
    }

    private static Truth UpdateMatches(CpeIdentity installed, CpeIdentity criterion) =>
        criterion.Update == "*" || criterion.Update == installed.Update ? Truth.Yes : Truth.Unknown;

    private static Truth ReleaseMatches(CpeIdentity installed, CpeIdentity criterion)
    {
        if (criterion.Version == "*" || criterion.Version == installed.Version)
        {
            return UpdateMatches(installed, criterion);
        }

        return ((criterion.Update is "*" or "-") && installed.Describes(criterion.Version)) ||
            ((installed.Update is "*" or "-") && criterion.Describes(installed.Version))
            ? Truth.Yes : Truth.No;
    }

    private static DateTime AsUtc(DateTime source) => source.Kind == DateTimeKind.Unspecified
        ? DateTime.SpecifyKind(source, DateTimeKind.Utc)
        : source.ToUniversalTime();
}
