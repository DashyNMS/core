using System.Collections.Immutable;

namespace DesktopNMS.Core.Services.Advisories;

public enum DeviceAdvisoryStatus
{
    MissingVersion,
    UnsupportedProduct,
    Unresolved,
    DataUnavailable,
    NoKnownMatches,
    PotentialMatches,
}

/// <summary>A reason a vulnerability result can be uncertain. More may be added, so treat an unknown value as <see cref="Other"/>.</summary>
public enum VulnerabilityCaveat
{
    /// <summary>A reason added by newer definitions that this version of Core can't name.</summary>
    Other,

    /// <summary>NVD has few or no recent CVEs for the product, so no matches may only mean nobody files them.</summary>
    FewRecentCves,

    /// <summary>NVD's CVEs name single releases rather than ranges, so other affected releases can be missed.</summary>
    ExactVersionsOnly,

    /// <summary>LibreNMS doesn't report the patch level, so a fixed device can still show a CVE.</summary>
    PatchLevelNotReported,

    /// <summary>LibreNMS doesn't report enough to tell which of several products the device is.</summary>
    ProductNotCertain,

    /// <summary>NVD doesn't list this release, so Core compared its version with the ranges in the CVEs.</summary>
    ReleaseNotListed,
}

public enum AdvisoryApplicability
{
    PotentialMatch,
    Unresolved,
}

public sealed record AdvisoryRange(
    string CpeCriteria,
    string? StartIncluding,
    string? StartExcluding,
    string? EndIncluding,
    string? EndExcluding);

public sealed record DeviceAdvisory(
    string CveId,
    string? Summary,
    DateTime Published,
    DateTime LastModified,
    ImmutableArray<AdvisoryScore> Scores,
    AdvisoryKev? Kev,
    ImmutableArray<string> EvidenceLinks,
    AdvisoryApplicability Applicability,
    ImmutableArray<AdvisoryRange> MatchedRanges,
    string? MissingEvidence);

public sealed record DeviceAdvisoryResult(
    int DeviceId,
    DeviceAdvisoryStatus Status,
    DateTimeOffset? SourceRetrievedAt,
    bool IsCurrent,
    ImmutableArray<DeviceAdvisory> Advisories,
    string? OperatingSystem = null,
    string? StatusReason = null)
{
    /// <summary>Why this result can be incomplete or wrong. Show these with the result; they don't hide matches.</summary>
    public ImmutableArray<VulnerabilityCaveat> Caveats { get; init; } = [];
}

public sealed record AdvisoryKey(int DeviceId, string CveId);

/// <summary>Stage reached during an <see cref="AdvisoryRefreshService"/> run.</summary>
public enum AdvisoryRefreshPhase
{
    FirmwareLookup,
    KevCatalogue,
}

/// <summary>
/// Live progress reported while <see cref="AdvisoryRefreshService"/> queries NVD
/// per distinct mapped firmware version and refreshes the CISA KEV catalogue.
/// </summary>
public sealed record AdvisoryRefreshProgress(
    int Completed,
    int Total,
    AdvisoryRefreshPhase Phase,
    string? CurrentProduct = null,
    string? CurrentVersion = null);

public sealed record AdvisorySnapshot(
    bool Enabled,
    bool HasPartialCoverage,
    DateTimeOffset? LastAttempt,
    DateTimeOffset? LastSuccess,
    DateTimeOffset? KevCataloguePublished,
    DateTimeOffset? KevRetrievedAt,
    bool IsKevCurrent,
    ImmutableArray<DeviceAdvisoryResult> Devices,
    VulnerabilityDefinitionsMetadata? Definitions = null);
