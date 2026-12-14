using DesktopNMS.Core.Models;
using DesktopNMS.Core.Services.Advisories;
using Xunit;
using static DesktopNMS.Core.Tests.AdvisoryFeedTests;

namespace DesktopNMS.Core.Tests;

public sealed class AdvisoryMatcherTests
{
    [Theory]
    [InlineData("7.0(3)I7(6)", null)]
    [InlineData("7.0(3)I7(7)", AdvisoryApplicability.PotentialMatch)]
    [InlineData("7.0(3)I7(8)", AdvisoryApplicability.PotentialMatch)]
    [InlineData("7.0(3)I7(9)", null)]
    [InlineData("7.0(3)I7(10)", null)]
    [InlineData("7.0(3)S7(8)", AdvisoryApplicability.Unresolved)]
    public async Task Nx_os_respects_release_trains_range_and_excluded_build(string version, AdvisoryApplicability? expected)
    {
        using var http = new HttpClient(new FeedHandler((_, _) => Task.FromResult(Ok(Fixture))));
        var feeds = new AdvisoryFeeds(http, TimeProvider.System, TimeSpan.Zero);
        var result = await feeds.LookupAsync(NxQuery, NvdLookup.Empty, _ => { }, CancellationToken.None);
        var firmware = FirmwareMapping.Map(new(1, "nxos", "", version.ToLowerInvariant())).Firmware!;

        var match = AdvisoryMatcher.Match(firmware, Assert.Single(result.Advisories), null);

        Assert.Equal(expected, match?.Applicability);
    }

    [Theory]
    [InlineData("7.2.1", "FortiGate-60F", null)]
    [InlineData("7.2.2", "FortiGate-60F", AdvisoryApplicability.PotentialMatch)]
    [InlineData("7.2.3", "FortiGate-60F", AdvisoryApplicability.PotentialMatch)]
    [InlineData("7.2.4", "FortiGate-60F", null)]
    [InlineData("7.2.3", "", AdvisoryApplicability.Unresolved)]
    public void Fortios_preserves_hardware_requirement_and_inclusive_end(
        string version, string hardware, AdvisoryApplicability? expected)
    {
        var devices = FirmwareMapping.VisibleDevices([new Device
        {
            DeviceId = 1, Os = "fortigate", Hardware = hardware, Version = version,
        }]);
        var firmware = FirmwareMapping.Map(Assert.Single(devices)).Firmware!;
        var advisory = FortiAdvisory();

        var match = AdvisoryMatcher.Match(firmware, advisory, null);

        Assert.Equal(expected, match?.Applicability);
        if (match is not null)
        {
            Assert.Equal("7.2.3", Assert.Single(match.MatchedRanges).EndIncluding);
        }
    }

    [Theory]
    [InlineData("ios", "15.1(4)M", DeviceAdvisoryStatus.UnsupportedProduct)]
    [InlineData("nxos", null, DeviceAdvisoryStatus.MissingVersion)]
    [InlineData("fortigate", "7.2.1 build 0000", DeviceAdvisoryStatus.Unresolved)]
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
        var vulnerable = config.Nodes[0].CpeMatch[0] with { Criteria = "cpe:2.3:o:fortinet:fortios:*:sp1:*:*:*:*:*:*" };
        var firmware = FirmwareMapping.Map(new(1, "fortigate", "fortigate-60f", "7.2.3")).Firmware!;
        advisory = advisory with { Configurations = [config with
        {
            Operator = "OR",
            Nodes = [new NvdNode("OR", [vulnerable, config.Nodes[1].CpeMatch[0]])],
        }] };

        var match = AdvisoryMatcher.Match(firmware, advisory, null);

        Assert.Equal(AdvisoryApplicability.Unresolved, match?.Applicability);
    }

    private static NvdAdvisory FortiAdvisory() => new("CVE-2099-1002", "Synthetic FortiOS advisory.",
        new DateTime(2099, 1, 1), new DateTime(2099, 1, 2), [], [],
        [new NvdConfiguration([
            new NvdNode("OR", [new("cpe:2.3:o:fortinet:fortios:*:*:*:*:*:*:*:*", true,
                VersionStartExcluding: "7.2.1", VersionEndIncluding: "7.2.3")]),
            new NvdNode("OR", [new("cpe:2.3:h:fortinet:fortigate_60f:-:*:*:*:*:*:*:*", false)]),
        ], "AND")]);
}
