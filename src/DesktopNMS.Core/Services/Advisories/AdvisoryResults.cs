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
    string? StatusReason = null);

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
