using DesktopNMS.Core.Models;
using DesktopNMS.Core.Topology;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>Working out what sits behind a device, and what's wrong with the set-up (#219).</summary>
public class DeviceDependenciesTests
{
    [Fact]
    public void A_tree_has_a_root_and_everything_below_each_device()
    {
        var tree = Build(Up(1), Up(2, 1), Up(3, 2), Up(4, 2), Up(5));

        Assert.Equal([1], tree.Roots);
        Assert.Equal([2, 3, 4], tree.DependentsOf(1).Order());
        Assert.Equal([1, 2], tree.DependsOn(3).Order());
        Assert.Equal([3, 4], tree.ChildrenOf(2));
        Assert.Equal(DependencyGaps.None, tree.GapsOf(1));
        Assert.Equal(DependencyGaps.NoParent, tree.GapsOf(5));
    }

    [Fact]
    public void Only_a_device_whose_every_parent_is_down_is_unreachable()
    {
        var tree = Build(Down(1), Up(2), Down(3, 1), Down(4, 1, 2), Down(5, 3), Up(6, 1), Down(7, 1, 99), Down(8, 9), Off(9));

        Assert.False(tree.IsUnreachable(1));
        Assert.True(tree.IsUnreachable(3));
        Assert.False(tree.IsUnreachable(4));
        Assert.True(tree.IsUnreachable(5));
        Assert.False(tree.IsUnreachable(6));
        Assert.False(tree.IsUnreachable(7));
        Assert.False(tree.IsUnreachable(8));
        Assert.Equal(DependencyGaps.MissingParent, tree.GapsOf(7));
        Assert.Equal(DependencyGaps.DisabledParent, tree.GapsOf(8));
    }

    [Fact]
    public void Loops_are_found_and_dont_hide_a_fault()
    {
        var tree = Build(Down(1, 3), Down(2, 1), Down(3, 2), Down(4, 3), Up(5, 5), Up(6, 4));

        Assert.Equal(2, tree.Loops.Count);
        Assert.Contains(tree.Loops, l => l.SequenceEqual([1, 2, 3]));
        Assert.Contains(tree.Loops, l => l.SequenceEqual([5]));
        Assert.Equal(DependencyGaps.InLoop, tree.GapsOf(1));
        Assert.Equal(DependencyGaps.None, tree.GapsOf(4));
        Assert.False(tree.IsUnreachable(1));
        Assert.True(tree.IsUnreachable(4));
        Assert.DoesNotContain(1, tree.DependentsOf(1));
        Assert.Empty(tree.Roots);
    }

    [Fact]
    public void Two_loops_joined_by_a_device_stay_two()
    {
        var tree = Build(Up(1, 2), Up(2, 1), Up(3, 2), Up(4, 3, 5), Up(5, 4));

        Assert.Equal(2, tree.Loops.Count);
        Assert.Equal(DependencyGaps.None, tree.GapsOf(3));
    }

    [Fact]
    public void A_change_that_would_loop_is_seen_before_its_made()
    {
        var tree = Build(Up(1), Up(2, 1), Up(3, 2));

        Assert.True(tree.WouldLoop(1, [3]));
        Assert.True(tree.WouldLoop(1, [1]));
        Assert.False(tree.WouldLoop(3, [1, 2]));

        var changed = tree.With(new Dictionary<int, IReadOnlyList<int>> { [2] = [], [1] = [3] });
        Assert.Empty(changed.Loops);
        Assert.Equal([2], changed.Roots);
        Assert.True(changed.WouldLoop(2, [1]));
        Assert.Equal([1], tree.ParentsOf(2));
    }

    [Fact]
    public void Changing_a_device_afterwards_leaves_the_snapshot_alone()
    {
        var parents = new List<int> { 1 };
        var parent = Down(1);
        var child = new Device { DeviceId = 2, Status = false, ParentIds = parents };
        var tree = Build(parent, child);

        parents.Clear();
        parent.Status = true;

        Assert.Equal([1], tree.ParentsOf(2));
        Assert.True(tree.IsUnreachable(2));
    }

    [Fact]
    public void A_very_long_chain_doesnt_overflow()
    {
        const int length = 50_000;
        var chain = Enumerable.Range(1, length).Select(i => i == 1 ? Up(1) : Up(i, i - 1)).Reverse().ToArray();

        var tree = Build(chain);

        Assert.Empty(tree.Loops);
        Assert.Equal(length - 1, tree.DependentsOf(1).Count);
        Assert.Single(tree.With(new Dictionary<int, IReadOnlyList<int>> { [1] = [length] }).Loops);
    }

    [Fact]
    public void Parents_the_server_didnt_report_count_as_none()
        => Assert.Equal(DependencyGaps.NoParent, Build(new Device { DeviceId = 1 }).GapsOf(1));

    private static DeviceDependencies Build(params Device[] devices) => DeviceDependencies.Build(devices);

    private static Device Up(int id, params int[] parents) => new() { DeviceId = id, Status = true, ParentIds = parents };

    private static Device Down(int id, params int[] parents) => new() { DeviceId = id, Status = false, ParentIds = parents };

    private static Device Off(int id) => new() { DeviceId = id, Disabled = true, ParentIds = [] };
}
