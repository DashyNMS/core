using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace DesktopNMS.Core.Services.Advisories;

public sealed record AdvisoryScore(string Version, double BaseScore, string? Severity);

public sealed record AdvisoryKev(DateOnly DateAdded, DateTimeOffset CataloguePublished, DateTimeOffset RetrievedAt);

internal sealed partial record CpeProduct(string Part, string Vendor, string Product)
{
    internal string Name => $"cpe:2.3:{Part}:{Escape(Vendor)}:{Escape(Product)}";
    internal string CatalogueQuery => Name + ":*:*:*:*:*:*:*:*";

    internal CpeIdentity? Release(string version, string? update) =>
        CpeIdentity.Read($"{Name}:{Escape(version)}:{(update is null ? "*" : Escape(update))}:*:*:*:*:*:*");

    /// <summary>NVD quotes punctuation in CPE names, for example <c>purity\/\/fa</c>.</summary>
    private static string Escape(string value) => Punctuation().Replace(value, @"\$0");

    [GeneratedRegex("[^a-z0-9._-]", RegexOptions.CultureInvariant)]
    private static partial Regex Punctuation();
}

/// <param name="CompareRanges">
/// Compare the release with the CVEs' version ranges when NVD's dictionary doesn't list it. Other
/// lookups do this only for dotted numbers, whose order is certain.
/// </param>
internal sealed record AdvisoryQuery(
    CpeProduct Product, string Version, CpeProduct? Alternate = null, string? Update = null,
    bool CompareRanges = false);

internal sealed record NvdAdvisory(
    string Id,
    string? Summary,
    DateTime Published,
    DateTime LastModified,
    ImmutableArray<AdvisoryScore> Scores,
    ImmutableArray<string> References,
    ImmutableArray<NvdConfiguration> Configurations,
    string? Status = null);

internal sealed record NvdConfiguration(ImmutableArray<NvdNode> Nodes, string? Operator = null, bool Negate = false);

internal sealed record NvdNode(string Operator, ImmutableArray<NvdCriterion> CpeMatch, bool Negate = false);

internal sealed record NvdCriterion(
    string Criteria,
    bool Vulnerable,
    string? VersionStartIncluding = null,
    string? VersionStartExcluding = null,
    string? VersionEndIncluding = null,
    string? VersionEndExcluding = null,
    Guid? MatchCriteriaId = null);

internal sealed record NvdPage(int TotalResults, ImmutableArray<NvdAdvisory> Advisories);

internal sealed record NvdLookup(
    int? TotalResults, ImmutableArray<NvdAdvisory> Advisories, NvdApplicability? Applicability = null)
{
    internal static readonly NvdLookup Empty = new(null, []);
    internal bool IsComplete => TotalResults == Advisories.Length;
}

internal sealed record KevCatalogue(
    DateTimeOffset Published, DateTimeOffset RetrievedAt, ImmutableDictionary<string, DateOnly> Entries);
