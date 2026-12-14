using System.Collections.Immutable;

namespace DesktopNMS.Core.Services.Advisories;

public sealed record AdvisoryScore(string Version, double BaseScore, string? Severity);

public sealed record AdvisoryKev(DateOnly DateAdded, DateTimeOffset CataloguePublished, DateTimeOffset RetrievedAt);

internal sealed record CpeProduct(string Part, string Vendor, string Product);

internal sealed record AdvisoryQuery(CpeProduct Product, string Version)
{
    internal string VirtualMatchString =>
        $"cpe:2.3:{Product.Part}:{Product.Vendor}:{Product.Product}:{Escape(Version)}:*:*:*:*:*:*:*";

    private static string Escape(string value) =>
        string.Concat(value.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c.ToString() : $"\\{c}"));
}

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
    string? VersionEndExcluding = null);

internal sealed record NvdPage(int TotalResults, ImmutableArray<NvdAdvisory> Advisories);

internal sealed record NvdLookup(int? TotalResults, ImmutableArray<NvdAdvisory> Advisories)
{
    internal static readonly NvdLookup Empty = new(null, []);
    internal bool IsComplete => TotalResults == Advisories.Length;
}

internal sealed record KevCatalogue(
    DateTimeOffset Published, DateTimeOffset RetrievedAt, ImmutableDictionary<string, DateOnly> Entries);
