using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;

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

    internal static DeviceAdvisory? Match(MappedFirmware firmware, NvdAdvisory advisory, KevCatalogue? kev)
    {
        if (string.Equals(advisory.Status, "Rejected", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var result = advisory.Configurations.IsEmpty
            ? MissingCriteria
            : Combine("OR", false, advisory.Configurations.Select(config => Evaluate(firmware, config)));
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

    private static Evaluation Evaluate(MappedFirmware firmware, NvdConfiguration? config)
    {
        if (config is null || config.Nodes.IsDefaultOrEmpty)
        {
            return MissingCriteria;
        }

        var operation = config.Operator ?? (config.Nodes.Length == 1 ? "OR" : null);
        return Combine(operation, config.Negate, config.Nodes.Select(node =>
            node is null || node.CpeMatch.IsDefaultOrEmpty
                ? MissingCriteria
                : Combine(node.Operator, node.Negate, node.CpeMatch.Select(item => Evaluate(firmware, item)))));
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

    private static Evaluation Evaluate(MappedFirmware firmware, NvdCriterion? item)
    {
        if (item is null || !TryReadCpe(item.Criteria, out var fields))
        {
            return MissingCriteria;
        }

        var identity = new CpeProduct(fields[0], fields[1], fields[2]);
        var hardware = identity.Part == "h";
        var target = hardware ? firmware.Hardware : firmware.Product;
        var hasWildcardIdentity = fields.Take(3).Any(field => field.Contains('*') || field.Contains('?'));
        if (hasWildcardIdentity || target is null)
        {
            return item.Vulnerable ? UnknownProduct with { Affected = Truth.Unknown } : UnknownProduct;
        }

        if (target != identity)
        {
            // A different OS can be an environmental dependency. Its presence is unknown.
            return hardware || item.Vulnerable ? new Evaluation(Truth.No, Truth.No, []) : UnknownProduct;
        }

        var hasVersionBounds = item.VersionStartIncluding is not null || item.VersionStartExcluding is not null ||
            item.VersionEndIncluding is not null || item.VersionEndExcluding is not null;
        var condition = hardware
            ? !hasVersionBounds && (fields[3] is "*" or "-") ? Truth.Yes : Truth.Unknown
            : VersionMatches(firmware, fields[3], fields[4], item);
        if (condition == Truth.Yes && fields.Skip(hardware ? 4 : 5).Any(value => value != "*"))
        {
            condition = Truth.Unknown;
        }

        var range = new AdvisoryRange(item.Criteria, item.VersionStartIncluding, item.VersionStartExcluding,
            item.VersionEndIncluding, item.VersionEndExcluding);
        return new Evaluation(condition, item.Vulnerable ? condition : Truth.No,
            item.Vulnerable && condition != Truth.No ? [range] : [],
            condition == Truth.Unknown ? "The reported release or platform does not establish the required CPE attributes." : null);
    }

    private static Truth VersionMatches(MappedFirmware firmware, string version, string update, NvdCriterion item)
    {
        var exact = version switch
        {
            "*" => Truth.Yes,
            "-" => Truth.No,
            _ when version.Contains('*') || version.Contains('?') => Truth.Unknown,
            _ => version == firmware.Version ? Truth.Yes : Truth.No,
        };
        if (firmware.IsNxOs && version == firmware.VersionCore && version != firmware.Version)
        {
            exact = update is "*" ? Truth.Yes :
                update == firmware.Version[firmware.VersionCore.Length..] ? Truth.Yes : Truth.Unknown;
        }
        else if (firmware.IsNxOs && update is not ("*" or "-") && version + update == firmware.Version)
        {
            exact = Truth.Yes;
        }
        else if (firmware.IsNxOs && exact == Truth.No && firmware.Version.StartsWith(version, StringComparison.Ordinal) &&
            char.IsAsciiLetter(firmware.Version[version.Length]))
        {
            exact = Truth.Unknown;
        }
        else if (exact == Truth.Yes && update is not ("*" or "-"))
        {
            exact = Truth.Unknown;
        }

        var bounds = new (string? Value, Func<int, bool> Includes)[]
        {
            (item.VersionStartIncluding, comparison => comparison >= 0),
            (item.VersionStartExcluding, comparison => comparison > 0),
            (item.VersionEndIncluding, comparison => comparison <= 0),
            (item.VersionEndExcluding, comparison => comparison < 0),
        };
        foreach (var (value, includes) in bounds)
        {
            if (value is null)
            {
                continue;
            }

            var comparison = FirmwareMapping.CompareVersions(firmware.IsNxOs, firmware.Version, Unescape(value));
            if (comparison is int order && !includes(order))
            {
                return Truth.No;
            }
            if (comparison is null && exact == Truth.Yes)
            {
                exact = Truth.Unknown;
            }
        }

        return exact;
    }

    private static bool TryReadCpe(string? criteria, out string[] fields)
    {
        fields = [];
        if (criteria is null || !criteria.StartsWith("cpe:2.3:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parts = new List<string>(11);
        var part = new StringBuilder();
        var escaped = false;
        foreach (var character in criteria.AsSpan("cpe:2.3:".Length))
        {
            if (!escaped && character == ':')
            {
                parts.Add(part.ToString());
                part.Clear();
            }
            else if (!escaped && character == '\\')
            {
                escaped = true;
                continue;
            }
            else
            {
                part.Append(char.ToLowerInvariant(character));
            }

            escaped = false;
        }

        parts.Add(part.ToString());
        if (escaped || parts.Count != 11 || parts.Any(string.IsNullOrEmpty))
        {
            return false;
        }

        fields = [.. parts];
        return true;
    }

    private static string Unescape(string value) =>
        Regex.Replace(value, @"\\(.)", "$1").ToLowerInvariant();

    private static DateTime AsUtc(DateTime source) => source.Kind == DateTimeKind.Unspecified
        ? DateTime.SpecifyKind(source, DateTimeKind.Utc)
        : source.ToUniversalTime();
}
