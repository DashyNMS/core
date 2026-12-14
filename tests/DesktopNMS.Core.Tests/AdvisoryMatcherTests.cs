using DesktopNMS.Core.Models;
using DesktopNMS.Core.Services.Advisories;
using Xunit;
using static DesktopNMS.Core.Tests.AdvisoryFeedTests;

namespace DesktopNMS.Core.Tests;

public sealed class AdvisoryMatcherTests
{
    [Theory]
    [InlineData(true, false, false, AdvisoryApplicability.PotentialMatch)]
    [InlineData(true, false, true, null)]
    [InlineData(false, true, false, null)]
    [InlineData(false, false, false, AdvisoryApplicability.Unresolved)]
    public async Task Evaluates_nvd_membership_and_negated_builds_without_ordering_versions(
        bool inRange, bool outsideRange, bool excludedBuild, AdvisoryApplicability? expected)
    {
        using var http = new HttpClient(new FeedHandler((_, _) => Task.FromResult(Ok(Fixture))));
        var feeds = new AdvisoryFeeds(http, TimeProvider.System, TimeSpan.Zero);
        var result = await feeds.LookupAsync(NxEvidence, NvdLookup.Empty, _ => { }, CancellationToken.None);
        var name = excludedBuild ? FixedNxName : NxName;
        var evidence = new NvdApplicability(name,
            [.. (inRange ? new[] { RangeId } : []).Concat(excludedBuild ? [NegatedId] : [])],
            [.. (outsideRange ? new[] { RangeId } : []).Concat(excludedBuild ? [] : [NegatedId])]);

        var match = AdvisoryMatcher.Match(null, CpeIdentity.Read(name)!, evidence, Assert.Single(result.Advisories), null);

        Assert.Equal(expected, match?.Applicability);
    }

    [Theory]
    [InlineData("FortiGate-60F", AdvisoryApplicability.PotentialMatch)]
    [InlineData("", AdvisoryApplicability.Unresolved)]
    public void Fortios_preserves_hardware_requirement(string hardware, AdvisoryApplicability expected)
    {
        var devices = FirmwareMapping.VisibleDevices([new Device
        {
            DeviceId = 1, Os = "fortigate", Hardware = hardware, Version = "7.2.3",
        }]);
        var firmware = FirmwareMapping.Map(Assert.Single(devices)).Firmware!;
        var evidence = new NvdApplicability("cpe:2.3:o:fortinet:fortios:7.2.3:*:*:*:*:*:*:*", [RangeId], []);

        var match = AdvisoryMatcher.Match(firmware.Hardware, CpeIdentity.Read(evidence.CpeName)!,
            evidence, FortiAdvisory(), null);

        Assert.Equal(expected, match?.Applicability);
        Assert.Equal("7.2.3", Assert.Single(match!.MatchedRanges).EndIncluding);
    }

    [Theory]
    [InlineData("23.4:r2-s6", "23.4r2-s6", true)]
    [InlineData("23.4:r2-s6", "23.4-r2-s6", true)]
    [InlineData("23.4:r2-s6", "23.4r2-s7", false)]
    [InlineData("23.4:r2-s6", "23.4", false)]
    [InlineData("23.4:*", "23.4", true)]
    public void Resolves_split_cpe_fields_by_exact_spelling(string versionAndUpdate, string reported, bool matches)
    {
        var cpe = CpeIdentity.Read($"cpe:2.3:o:juniper:junos:{versionAndUpdate}:*:*:*:*:*:*")!;

        Assert.Equal(matches, cpe.Describes(reported));
    }

    [Theory]
    [InlineData("arbitrary-os", "15.1(4)M", DeviceAdvisoryStatus.UnsupportedProduct)]
    [InlineData("nxos", null, DeviceAdvisoryStatus.MissingVersion)]
    public void Mapping_distinguishes_coverage_gaps(string os, string? version, DeviceAdvisoryStatus expected)
    {
        var devices = FirmwareMapping.VisibleDevices([new Device { DeviceId = 1, Os = os, Version = version }]);

        Assert.Equal((null, expected), FirmwareMapping.Map(Assert.Single(devices)));
    }

    [Fact]
    public void Conflicting_rows_for_one_device_are_unresolved()
    {
        var devices = FirmwareMapping.VisibleDevices([
            new Device { DeviceId = 1, Os = "nxos", Version = "7.0(3)I7(8)" },
            new Device { DeviceId = 1, Os = "fortigate", Version = "7.2.3" },
        ]);

        Assert.Equal((null, DeviceAdvisoryStatus.Unresolved), FirmwareMapping.Map(Assert.Single(devices)));
    }

    [Fact]
    public void A_known_environmental_branch_cannot_confirm_an_unknown_vulnerable_branch()
    {
        var advisory = FortiAdvisory();
        var config = Assert.Single(advisory.Configurations);
        var vulnerable = config.Nodes[0].CpeMatch[0];
        var firmware = FirmwareMapping.Map(new(1, "fortigate", "fortigate-60f", "7.2.3")).Firmware!;
        var evidence = new NvdApplicability("cpe:2.3:o:fortinet:fortios:7.2.3:*:*:*:*:*:*:*", [], []);
        advisory = advisory with { Configurations = [config with
        {
            Operator = "OR",
            Nodes = [new NvdNode("OR", [vulnerable, config.Nodes[1].CpeMatch[0]])],
        }] };

        var match = AdvisoryMatcher.Match(firmware.Hardware, CpeIdentity.Read(evidence.CpeName)!,
            evidence, advisory, null);

        Assert.Equal(AdvisoryApplicability.Unresolved, match?.Applicability);
    }

    [Theory]
    [InlineData("cpe:2.3:h:cisco:nexus_9000:-:*:*:*:*:*:*:*", false)]
    [InlineData("cpe:2.3:a:cisco:unobserved_application:*:*:*:*:*:*:*:*", true)]
    public async Task Missing_dependency_evidence_does_not_remove_a_firmware_match(string criteria, bool vulnerable)
    {
        using var http = new HttpClient(new FeedHandler((_, _) => Task.FromResult(Ok(Fixture))));
        var feeds = new AdvisoryFeeds(http, TimeProvider.System, TimeSpan.Zero);
        var lookup = await feeds.LookupAsync(NxEvidence, NvdLookup.Empty, _ => { }, CancellationToken.None);
        var advisory = Assert.Single(lookup.Advisories);
        var configuration = Assert.Single(advisory.Configurations);
        advisory = advisory with { Configurations = [configuration with
        {
            Nodes = configuration.Nodes.Add(new NvdNode("OR", [new NvdCriterion(criteria, vulnerable)])),
        }] };

        var hardware = FirmwareMapping.Map(new(1, "nxos", "n9k-c93180yc-fx", "7.0(3)i7(8)")).Firmware!.Hardware;
        var finding = AdvisoryMatcher.Match(hardware, CpeIdentity.Read(NxName)!, NxEvidence, advisory, null);

        Assert.NotNull(finding);
        Assert.Equal(AdvisoryApplicability.Unresolved, finding.Applicability);
        Assert.False(string.IsNullOrEmpty(finding.MissingEvidence));
    }

    private static NvdAdvisory FortiAdvisory() => new("CVE-2099-1002", "Synthetic FortiOS advisory.",
        new DateTime(2099, 1, 1), new DateTime(2099, 1, 2), [], [],
        [new NvdConfiguration([
            new NvdNode("OR", [new("cpe:2.3:o:fortinet:fortios:*:*:*:*:*:*:*:*", true,
                VersionStartExcluding: "7.2.1", VersionEndIncluding: "7.2.3", MatchCriteriaId: RangeId)]),
            new NvdNode("OR", [new("cpe:2.3:h:fortinet:fortigate_60f:-:*:*:*:*:*:*:*", false)]),
        ], "AND")]);
}
