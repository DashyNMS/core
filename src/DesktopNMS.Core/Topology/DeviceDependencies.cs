using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Topology;

/// <summary>What's wrong with how a device's dependencies are set up.</summary>
[Flags]
public enum DependencyGaps
{
    None = 0,

    /// <summary>Nothing above it and nothing below it, so it was never set up. A device with dependents and no parent is a root, which is fine.</summary>
    NoParent = 1,

    /// <summary>It depends on itself, by way of others. LibreNMS lets this be saved.</summary>
    InLoop = 2,

    /// <summary>A parent isn't polled, so LibreNMS never counts it as down and still sends this device's alerts.</summary>
    DisabledParent = 4,

    /// <summary>A parent isn't in the device list: deleted since, or hidden from this account.</summary>
    MissingParent = 8,
}

/// <summary>
/// Which devices depend on which (#219), worked out from the device list. Apps
/// share it so they agree on what sits behind a device, what is unreachable
/// rather than down, and which changes would make a loop. It's a snapshot:
/// build another when the devices change.
/// </summary>
public sealed class DeviceDependencies
{
    private static readonly IReadOnlyList<int> None = [];

    private readonly Dictionary<int, DeviceState> _states;
    private readonly HashSet<int> _disabled;
    private readonly Dictionary<int, IReadOnlyList<int>> _parents;
    private readonly Dictionary<int, IReadOnlyList<int>> _children;
    private readonly Dictionary<int, int> _loopOf = new();

    private DeviceDependencies(Dictionary<int, DeviceState> states, HashSet<int> disabled, Dictionary<int, IReadOnlyList<int>> parents)
    {
        _states = states;
        _disabled = disabled;
        _parents = parents;
        _children = parents
            .SelectMany(p => p.Value.Select(parent => (Parent: parent, Child: p.Key)))
            .GroupBy(p => p.Parent, p => p.Child)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<int>)g.Order().ToList());

        Loops = FindLoops();
        for (var i = 0; i < Loops.Count; i++)
        {
            foreach (var id in Loops[i])
            {
                _loopOf[id] = i;
            }
        }

        Roots = states.Keys.Where(id => ParentsOf(id).Count == 0 && ChildrenOf(id).Count > 0).Order().ToList();
    }

    /// <summary>
    /// Builds it from the device list (<see cref="Api.IDevicesApi.ListAsync"/>).
    /// A device whose <see cref="Device.ParentIds"/> weren't reported counts
    /// as having none here.
    /// </summary>
    public static DeviceDependencies Build(IEnumerable<Device> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);

        var byId = new Dictionary<int, Device>();
        foreach (var device in devices)
        {
            byId[device.DeviceId] = device;
        }

        // Copied rather than kept: devices and their lists can be changed by whoever owns them.
        return new DeviceDependencies(
            byId.ToDictionary(d => d.Key, d => d.Value.State),
            byId.Values.Where(d => d.Disabled).Select(d => d.DeviceId).ToHashSet(),
            byId.ToDictionary(d => d.Key, d => (IReadOnlyList<int>)(d.Value.ParentIds ?? None).ToArray()));
    }

    /// <summary>The same devices with some parents changed, to see what a set of changes would do before making them.</summary>
    public DeviceDependencies With(IReadOnlyDictionary<int, IReadOnlyList<int>> parents)
    {
        ArgumentNullException.ThrowIfNull(parents);

        return new DeviceDependencies(_states, _disabled, _parents.ToDictionary(p => p.Key, p => parents.GetValueOrDefault(p.Key)?.ToArray() ?? p.Value));
    }

    /// <summary>Devices with dependents and no parent: where each tree starts.</summary>
    public IReadOnlyList<int> Roots { get; }

    /// <summary>Each group of devices that depend on each other in a circle.</summary>
    public IReadOnlyList<IReadOnlyList<int>> Loops { get; }

    /// <summary>The devices it depends on directly, which may include one that isn't in the list - see <see cref="DependencyGaps.MissingParent"/>.</summary>
    public IReadOnlyList<int> ParentsOf(int deviceId) => _parents.GetValueOrDefault(deviceId) ?? None;

    /// <summary>The devices that depend on it directly.</summary>
    public IReadOnlyList<int> ChildrenOf(int deviceId) => _children.GetValueOrDefault(deviceId) ?? None;

    /// <summary>Everything that depends on it, directly or through others. Never itself, even in a loop.</summary>
    public IReadOnlySet<int> DependentsOf(int deviceId) => Walk(deviceId, ChildrenOf);

    /// <summary>Everything it depends on, directly or through others. Never itself, even in a loop.</summary>
    public IReadOnlySet<int> DependsOn(int deviceId) => Walk(deviceId, ParentsOf);

    public DependencyGaps GapsOf(int deviceId)
    {
        var parents = ParentsOf(deviceId);
        var gaps = DependencyGaps.None;
        if (parents.Count == 0 && ChildrenOf(deviceId).Count == 0)
        {
            gaps |= DependencyGaps.NoParent;
        }

        if (_loopOf.ContainsKey(deviceId))
        {
            gaps |= DependencyGaps.InLoop;
        }

        foreach (var parent in parents)
        {
            gaps |= !_states.ContainsKey(parent) ? DependencyGaps.MissingParent
                : _disabled.Contains(parent) ? DependencyGaps.DisabledParent
                : DependencyGaps.None;
        }

        return gaps;
    }

    /// <summary>
    /// The device is down and so is every parent it has, so the fault is most
    /// likely above it. That's LibreNMS's own rule for holding back a device's
    /// alerts: one parent still up, ignored or disabled means the device
    /// itself is at fault. Devices in a loop don't excuse each other, or a
    /// whole loop going down would show no fault at all.
    /// </summary>
    public bool IsUnreachable(int deviceId)
    {
        var parents = ParentsOf(deviceId);
        return parents.Count > 0
               && IsDown(deviceId)
               && parents.All(p => IsDown(p) && !InSameLoop(p, deviceId));
    }

    /// <summary>
    /// Whether giving a device these parents would make it depend on itself.
    /// LibreNMS turns down only a device that is its own parent, and saves any
    /// longer loop.
    /// </summary>
    public bool WouldLoop(int deviceId, IEnumerable<int> parentIds)
    {
        ArgumentNullException.ThrowIfNull(parentIds);

        var below = DependentsOf(deviceId);
        return parentIds.Any(p => p == deviceId || below.Contains(p));
    }

    private bool IsDown(int deviceId) => _states.TryGetValue(deviceId, out var state) && state == DeviceState.Down;

    private bool InSameLoop(int a, int b) => _loopOf.TryGetValue(a, out var loopA) && _loopOf.TryGetValue(b, out var loopB) && loopA == loopB;

    private static HashSet<int> Walk(int from, Func<int, IReadOnlyList<int>> next)
    {
        var seen = new HashSet<int>();
        var queue = new Queue<int>(next(from));
        while (queue.TryDequeue(out var id))
        {
            if (id != from && seen.Add(id))
            {
                foreach (var other in next(id))
                {
                    queue.Enqueue(other);
                }
            }
        }

        return seen;
    }

    /// <summary>
    /// The strongly connected groups (Tarjan's algorithm), with a stack of its
    /// own rather than recursion: a long chain of devices would overflow.
    /// </summary>
    private List<IReadOnlyList<int>> FindLoops()
    {
        var loops = new List<IReadOnlyList<int>>();
        var index = new Dictionary<int, int>();
        var low = new Dictionary<int, int>();
        var open = new Stack<int>();
        var isOpen = new HashSet<int>();
        var work = new Stack<(int Id, int NextParent)>();

        foreach (var start in _parents.Keys.Order())
        {
            if (index.ContainsKey(start))
            {
                continue;
            }

            work.Push((start, 0));
            while (work.TryPop(out var step))
            {
                var (id, next) = step;
                if (next == 0)
                {
                    index[id] = low[id] = index.Count;
                    open.Push(id);
                    isOpen.Add(id);
                }

                var parents = ParentsOf(id);
                if (next > 0)
                {
                    low[id] = Math.Min(low[id], isOpen.Contains(parents[next - 1]) ? low[parents[next - 1]] : low[id]);
                }

                while (next < parents.Count && index.ContainsKey(parents[next]))
                {
                    if (isOpen.Contains(parents[next]))
                    {
                        low[id] = Math.Min(low[id], index[parents[next]]);
                    }

                    next++;
                }

                if (next < parents.Count)
                {
                    work.Push((id, next + 1));
                    work.Push((parents[next], 0));
                    continue;
                }

                if (low[id] != index[id])
                {
                    continue;
                }

                var group = new List<int>();
                int member;
                do
                {
                    member = open.Pop();
                    isOpen.Remove(member);
                    group.Add(member);
                }
                while (member != id);

                if (group.Count > 1 || parents.Contains(id))
                {
                    group.Sort();
                    loops.Add(group);
                }
            }
        }

        return loops;
    }
}
