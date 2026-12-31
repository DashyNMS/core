using DesktopNMS.Core.Models;
using DesktopNMS.Core.Topology;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>Suggesting parents from the links LibreNMS discovered (desktop#307).</summary>
public class ParentSuggesterTests
{
    private static readonly IReadOnlyDictionary<int, string> Ports = new Dictionary<int, string> { [102] = "1/1/2", [201] = "uplink" };

    [Fact]
    public void In_a_tree_each_device_hangs_off_the_one_nearer_the_root()
    {
        var result = Suggest([Device(1), Device(2), Device(3), Device(4)], [Link(1, 2), Link(2, 3), Link(2, 4)], 1);

        Assert.Equal([(2, 1), (3, 2), (4, 2)], Pairs(result));
        Assert.All(result.Suggestions, s => Assert.Equal((SuggestionConfidence.High, SuggestionReasons.Linked), (s.Confidence, s.Reasons)));
        Assert.Equal(("1/1/2", "uplink"), (result.Suggestions[0].ParentPort, result.Suggestions[0].DevicePort));
    }

    [Fact]
    public void In_a_ring_the_far_side_can_go_either_way()
    {
        // 1 - 2 - 3 - 4 - 1, with 3 the same distance from the root both ways.
        var result = Suggest([Device(1), Device(2, "B"), Device(3, "B"), Device(4, "A")], [Link(1, 2), Link(2, 3), Link(3, 4), Link(4, 1)], 1);

        var far = result.Suggestions.Single(s => s.DeviceId == 3);
        Assert.Equal((2, SuggestionConfidence.Medium), (far.ParentId, far.Confidence));
        Assert.True(far.Reasons.HasFlag(SuggestionReasons.SameLocation));
        Assert.Equal([4], far.Alternatives);
    }

    [Fact]
    public void Two_cores_that_fit_equally_are_a_low_confidence_choice()
    {
        var devices = new[] { Device(1), Device(2), Device(3) };
        var links = new[] { Link(1, 2), Link(1, 3), Link(2, 3) };

        var suggestion = Assert.Single(Suggest(devices, links, 1, 2).Suggestions);
        Assert.Equal((3, 1, SuggestionConfidence.Low), (suggestion.DeviceId, suggestion.ParentId, suggestion.Confidence));
        Assert.Equal([2], suggestion.Alternatives);

        // Already on the other core: nothing to say.
        devices[2].ParentIds = [2];
        Assert.Empty(Suggest(devices, links, 1, 2).Suggestions);
    }

    [Fact]
    public void The_subnet_breaks_a_tie_the_location_doesnt()
    {
        var result = Suggest([Device(1), Device(2, "A", "192.0.2.2"), Device(3, "A", "198.51.100.3"), Device(4, "A", "198.51.100.4")], [Link(1, 2), Link(1, 3), Link(2, 4), Link(3, 4)], 1);

        var suggestion = result.Suggestions.Single(s => s.DeviceId == 4);
        Assert.Equal((3, SuggestionConfidence.Medium), (suggestion.ParentId, suggestion.Confidence));
        Assert.True(suggestion.Reasons.HasFlag(SuggestionReasons.SameSubnet));
    }

    [Fact]
    public void An_unlinked_device_is_placed_by_location_on_something_that_carries_others()
    {
        // 2 carries 1 and 3; 3 is an endpoint at the same place.
        var result = Suggest([Device(1), Device(2, "A"), Device(3, "A"), Device(4, "A"), Device(5, "Z")], [Link(1, 2), Link(2, 3)], 1);

        var suggestion = result.Suggestions.Single(s => s.DeviceId == 4);
        Assert.Equal((2, SuggestionConfidence.Low, SuggestionReasons.SameLocation), (suggestion.ParentId, suggestion.Confidence, suggestion.Reasons));
        Assert.Null(suggestion.ParentPort);
        Assert.Empty(suggestion.Alternatives);
        Assert.Equal([5], result.Unmatched);
    }

    [Fact]
    public void A_parent_someone_set_is_kept_or_flagged_never_guessed_over()
    {
        var kept = Device(2);
        kept.ParentIds = [1];
        var differs = Device(3);
        differs.ParentIds = [1];
        var unlinked = Device(4, "A");
        unlinked.ParentIds = [1];

        var suggestion = Assert.Single(Suggest([Device(1, "A"), kept, differs, unlinked], [Link(1, 2), Link(2, 3)], 1).Suggestions);
        Assert.Equal((3, 2), (suggestion.DeviceId, suggestion.ParentId));
        Assert.True(suggestion.ReplacesExisting);
        Assert.Equal([1], suggestion.CurrentParentIds);
    }

    [Fact]
    public void Disabled_devices_stale_links_and_unknown_roots_are_left_out()
    {
        var disabled = Device(2);
        disabled.Disabled = true;
        var stale = Link(1, 4);
        stale.Active = false;

        var result = Suggest([Device(1), disabled, Device(3), Device(4)], [Link(1, 2), Link(2, 3), stale], 1, 99);

        Assert.Empty(result.Suggestions);
        Assert.Equal([3, 4], result.Unmatched);
    }

    [Fact]
    public void Applying_every_suggestion_never_makes_a_loop()
    {
        // The root already depends on an unlinked firewall at its own site,
        // which would otherwise be placed underneath it.
        var root = Device(1, "A");
        root.ParentIds = [3];
        var devices = new[] { root, Device(2, "B"), Device(3, "A"), Device(4, "A") };

        var result = Suggest(devices, [Link(1, 2)], 1);

        Assert.Equal([3], result.Unmatched);
        var after = DeviceDependencies.Build(devices).With(result.Suggestions.ToDictionary(s => s.DeviceId, s => (IReadOnlyList<int>)[s.ParentId]));
        Assert.Empty(after.Loops);
        Assert.Equal([(2, 1), (4, 1)], Pairs(result));
    }

    [Fact]
    public void A_loop_through_a_disabled_device_is_avoided_too()
    {
        var root = Device(1);
        root.ParentIds = [3];
        var disabled = Device(3);
        disabled.Disabled = true;
        disabled.ParentIds = [2];

        var result = Suggest([root, Device(2), disabled], [Link(1, 2)], 1);

        Assert.Empty(result.Suggestions);
        Assert.Equal([2], result.Unmatched);
    }

    [Fact]
    public void A_device_that_has_a_parent_is_never_unmatched()
    {
        var root = Device(1);
        root.ParentIds = [2];
        var child = Device(2);
        child.ParentIds = [5];

        var result = Suggest([root, child, Device(5)], [Link(1, 2)], 1);

        Assert.Empty(result.Suggestions);
        Assert.Equal([5], result.Unmatched);
    }

    [Fact]
    public void A_device_whose_parents_werent_reported_gets_no_suggestion()
    {
        var unknown = Device(2);
        unknown.ParentIds = null;

        var result = Suggest([Device(1), unknown], [Link(1, 2)], 1);

        Assert.Empty(result.Suggestions);
        Assert.Empty(result.Unmatched);
    }

    [Fact]
    public void Without_roots_nothing_is_suggested()
        => Assert.Empty(Suggest([Device(1, "A"), Device(2, "A")], [Link(1, 2)]).Suggestions);

    [Fact]
    public void Roots_are_the_most_linked_in_each_separate_network()
    {
        var devices = Enumerable.Range(1, 10).Select(i => Device(i)).ToArray();
        var links = new[] { Link(1, 2), Link(1, 3), Link(1, 4), Link(5, 6), Link(6, 7), Link(8, 9) };

        Assert.Equal([1, 6], ParentSuggester.SuggestRoots(devices, links));
        Assert.Empty(ParentSuggester.SuggestRoots(devices, []));
    }

    private static ParentSuggestions Suggest(Device[] devices, NetworkLink[] links, params int[] roots) => ParentSuggester.Suggest(devices, links, roots, Ports);

    private static IEnumerable<(int, int)> Pairs(ParentSuggestions result) => result.Suggestions.Select(s => (s.DeviceId, s.ParentId));

    private static Device Device(int id, string? location = null, string? ip = null) => new() { DeviceId = id, Status = true, Location = location, Ip = ip, ParentIds = [] };

    /// <summary>A cable between two devices, on ports numbered 100 × device + the device at the far end.</summary>
    private static NetworkLink Link(int a, int b) => new() { LocalDeviceId = a, LocalPortId = a * 100 + b, RemoteDeviceId = b, RemotePortId = b * 100 + a };
}
