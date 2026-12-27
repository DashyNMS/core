using System.Collections.Immutable;
using System.Text.RegularExpressions;
using DesktopNMS.Core.Configuration;
using DesktopNMS.Core.Models;

namespace DesktopNMS.Core.Services.Advisories;

public interface IAdvisorySnapshotProvider
{
    AdvisorySnapshot Snapshot { get; }
}

public sealed partial class AdvisoryRefreshService : IAdvisorySnapshotProvider, IDisposable
{
    public const string ConsentDisclosure =
        "Vulnerability checks send the mapped vendor, product and firmware version directly to NIST's National Vulnerability Database (NVD).";

    public const string NvdNotice =
        "This product uses data from the NVD API but is not endorsed or certified by the NVD.";
    public const string KevNotice = "Source: CISA Known Exploited Vulnerabilities Catalog (CC0 1.0).";

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromDays(1);
    private static readonly TimeSpan ResumeWindow = TimeSpan.FromDays(2);
    private static readonly AdvisorySnapshot Disabled = new(false, false, null, null, null, null, false, []);

    private readonly AdvisoryCacheFile _file;
    private readonly AdvisoryFeeds _feeds;
    private readonly TimeProvider _time;
    private readonly VulnerabilityDefinitionStore? _definitionsStore;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private AdvisoryCache _state;
    private AdvisorySnapshot _snapshot;
    private ImmutableArray<DeviceFirmware> _devices = [];
    private ImmutableArray<AdvisoryQuery> _queries = [];
    private bool _hasInventory;
    private bool _inventoryComplete;
    private bool _disposed;
    private CancellationTokenSource? _refresh;
    private AdvisoryQuery? _activeQuery;

    public AdvisoryRefreshService(string accountId, string connectionId, VulnerabilityDefinitionStore? definitionsStore = null)
        : this(AppPaths.DataDirectory, accountId, connectionId, definitionsStore)
    {
    }

    public AdvisoryRefreshService(string dataDirectory, string accountId, string connectionId, VulnerabilityDefinitionStore? definitionsStore = null)
        : this(dataDirectory, accountId, connectionId, AdvisoryFeeds.Public, TimeProvider.System, definitionsStore)
    {
    }

    internal AdvisoryRefreshService(
        string dataDirectory,
        string accountId,
        string connectionId,
        AdvisoryFeeds feeds,
        TimeProvider time,
        VulnerabilityDefinitionStore? definitionsStore = null)
    {
        _file = new AdvisoryCacheFile(dataDirectory, accountId, connectionId);
        _feeds = feeds;
        _time = time;
        _definitionsStore = definitionsStore;
        _state = _file.Load();
        if (_definitionsStore is not null)
        {
            _definitionsStore.Changed += OnDefinitionsChanged;
        }
        _snapshot = BuildSnapshot();
    }

    public AdvisorySnapshot Snapshot => Volatile.Read(ref _snapshot);

    public void EnableAfterDisclosure()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_state.Enabled)
            {
                Save(_state with { Enabled = true });
                PublishSnapshot();
            }
        }
    }

    public void Disable()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Reset();
            _file.Clear();
        }
    }

    public void SignOut()
    {
        lock (_sync)
        {
            _disposed = true;
            if (_definitionsStore is not null)
            {
                _definitionsStore.Changed -= OnDefinitionsChanged;
            }
            Reset();
            _file.ClearAccount();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            if (_definitionsStore is not null)
            {
                _definitionsStore.Changed -= OnDefinitionsChanged;
            }
            Reset();
        }
    }

    public void UpdateVisibleDevices(IEnumerable<Device> devices, bool isComplete)
    {
        var visible = FirmwareMapping.VisibleDevices(devices);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_state.Enabled || (_hasInventory && _inventoryComplete == isComplete && _devices.SequenceEqual(visible)))
            {
                return;
            }

            var definitions = ActiveDefinitions;
            _queries = [.. visible.Select(device => FirmwareMapping.MapDetailed(device, definitions))
                .SelectMany(mapping => mapping.Firmware?.Queries ?? []).Distinct()];
            if (_activeQuery is not null && !_queries.Contains(_activeQuery))
            {
                CancelRefresh();
            }
            _devices = visible;
            _hasInventory = true;
            _inventoryComplete = isComplete;
            PublishSnapshot();
        }
    }

    /// <summary>Call from the active connection's inventory poll. Manual retries bypass the daily limit.</summary>
    public Task<ImmutableArray<AdvisoryKey>> RefreshAsync(
        bool manual = false, CancellationToken cancellationToken = default) =>
        RefreshAsync(manual, progress: null, cancellationToken);

    /// <summary>Call from the active connection's inventory poll, reporting live lookup progress.</summary>
    public async Task<ImmutableArray<AdvisoryKey>> RefreshAsync(
        bool manual, IProgress<AdvisoryRefreshProgress>? progress, CancellationToken cancellationToken = default)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RefreshVisibleAsync(manual, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<ImmutableArray<AdvisoryKey>> RefreshVisibleAsync(
        bool manual, IProgress<AdvisoryRefreshProgress>? progress, CancellationToken cancellationToken)
    {
        CancellationTokenSource operation;
        ImmutableArray<AdvisoryQuery> dueQueries;
        lock (_sync)
        {
            if (_disposed || !_state.Enabled || !_hasInventory)
            {
                return [];
            }

            var now = _time.GetUtcNow();
            dueQueries = manual
                ? _queries
                : [.. _queries.Where(query =>
                    IsDue(_state.Lookups.FirstOrDefault(entry => entry.Query == query)?.LastAttempt, now))];
            operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _refresh = operation;
        }

        try
        {
            var catalogues = new Dictionary<CpeProduct, ImmutableArray<CpeIdentity>?>();
            var completed = new Dictionary<string, NvdLookup>(StringComparer.OrdinalIgnoreCase);
            var total = dueQueries.Length;
            for (var index = 0; index < total; index++)
            {
                var query = dueQueries[index];
                progress?.Report(new AdvisoryRefreshProgress(
                    index,
                    total,
                    AdvisoryRefreshPhase.FirmwareLookup,
                    $"{query.Product.Vendor}/{query.Product.Product}",
                    query.Version));
                await RefreshLookupAsync(query, manual, operation, catalogues, completed).ConfigureAwait(false);
            }

            bool needsKev;
            lock (_sync)
            {
                _activeQuery = null;
                needsKev = !_queries.IsEmpty && (manual || IsDue(_state.KevLastAttempt, _time.GetUtcNow()));
            }
            if (needsKev)
            {
                progress?.Report(new AdvisoryRefreshProgress(total, total, AdvisoryRefreshPhase.KevCatalogue));
                await RefreshKevAsync(manual, operation).ConfigureAwait(false);
            }

            lock (_sync)
            {
                operation.Token.ThrowIfCancellationRequested();
                return CommitBaseline();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return [];
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_refresh, operation))
                {
                    _refresh = null;
                    _activeQuery = null;
                    PublishSnapshot();
                }

                operation.Dispose();
            }
        }
    }

    private async Task RefreshLookupAsync(AdvisoryQuery query, bool manual, CancellationTokenSource operation,
        Dictionary<CpeProduct, ImmutableArray<CpeIdentity>?> catalogues, Dictionary<string, NvdLookup> completed)
    {
        AdvisoryLookupCache lookup;
        lock (_sync)
        {
            operation.Token.ThrowIfCancellationRequested();
            var now = _time.GetUtcNow();
            var cached = _state.Lookups.FirstOrDefault(entry => entry.Query == query);
            if (!_queries.Contains(query) || (!manual && !IsDue(cached?.LastAttempt, now)))
            {
                return;
            }

            var canResume = cached?.PendingSince is { } since && now >= since && now - since < ResumeWindow;
            lookup = new AdvisoryLookupCache(query, now, cached?.LastComplete,
                canResume ? cached!.Pending : NvdLookup.Empty, canResume ? cached!.PendingSince : now, false);
            _activeQuery = query;
            SaveLookup(lookup);
        }

        var result = await ResolveLookupAsync(query, lookup.Pending, completed, catalogues, SaveProgress,
            operation.Token).ConfigureAwait(false);
        if (result.IsComplete)
        {
            lock (_sync)
            {
                operation.Token.ThrowIfCancellationRequested();
                SaveLookup(lookup with
                {
                    LatestComplete = true,
                    Pending = NvdLookup.Empty,
                    PendingSince = null,
                    LastComplete = new CachedAdvisories(_time.GetUtcNow(), result.Advisories, result.Applicability),
                });
            }
        }

        void SaveProgress(NvdLookup progress)
        {
            lock (_sync)
            {
                operation.Token.ThrowIfCancellationRequested();
                SaveLookup(lookup with { Pending = progress });
            }
        }
    }

    private async Task<NvdLookup> ResolveLookupAsync(AdvisoryQuery query, NvdLookup pending,
        Dictionary<string, NvdLookup> completed, Dictionary<CpeProduct, ImmutableArray<CpeIdentity>?> catalogues,
        Action<NvdLookup> checkpoint, CancellationToken token)
    {
        var applicability = pending.Applicability;
        if (applicability is null)
        {
            var names = ImmutableArray.CreateBuilder<CpeIdentity>();
            CpeProduct[] candidates = query.Alternate is { } alternate ? [query.Product, alternate] : [query.Product];
            foreach (var product in candidates)
            {
                if (!catalogues.TryGetValue(product, out var catalogue))
                {
                    catalogue = await _feeds.GetCatalogueAsync(product, token).ConfigureAwait(false);
                    catalogues[product] = catalogue;
                }

                if (catalogue is not { } entries)
                {
                    return NvdLookup.Empty;
                }

                names.AddRange(entries.Where(cpe => cpe.Describes(query.Version, query.Update)));
            }

            var matches = names.DistinctBy(cpe => cpe.Name, StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            if (matches.Length != 1)
            {
                // With two possible products the release can't say which one the device runs.
                if (query.Alternate is not null || !(query.CompareRanges || DottedNumber().IsMatch(query.Version)) ||
                    query.Product.Release(query.Version, query.Update) is not { } release)
                {
                    return new NvdLookup(0, []);
                }

                applicability = new NvdApplicability(release.Name, [], [], Inferred: true);
                if (completed.TryGetValue(query.Product.CatalogueQuery, out var product))
                {
                    return KeepRelevant(product, applicability);
                }

                pending = pending with { Applicability = applicability };
                checkpoint(pending);
                return await LookupProductAsync(applicability, pending, completed, checkpoint, token).ConfigureAwait(false);
            }

            var identity = matches[0];
            if (completed.TryGetValue(identity.Name, out var cached))
            {
                return cached;
            }

            applicability = await _feeds.GetApplicabilityAsync(identity, token).ConfigureAwait(false);
            if (applicability is null)
            {
                return NvdLookup.Empty;
            }

            pending = pending with { Applicability = applicability };
            checkpoint(pending);
        }

        if (applicability.Inferred)
        {
            return await LookupProductAsync(applicability, pending, completed, checkpoint, token).ConfigureAwait(false);
        }

        var result = await _feeds.LookupAsync(applicability, pending, checkpoint, token).ConfigureAwait(false);
        if (result.IsComplete)
        {
            completed[applicability.CpeName] = result;
        }

        return result;
    }

    /// <summary>Reads every CVE for the product once per refresh, however many of its releases are in use.</summary>
    private async Task<NvdLookup> LookupProductAsync(NvdApplicability applicability, NvdLookup pending,
        Dictionary<string, NvdLookup> completed, Action<NvdLookup> checkpoint, CancellationToken token)
    {
        var result = await _feeds.LookupAsync(applicability, pending, checkpoint, token).ConfigureAwait(false);
        if (!result.IsComplete || CpeIdentity.Read(applicability.CpeName) is not { } release)
        {
            return result;
        }

        completed[release.Product.CatalogueQuery] = result;
        return KeepRelevant(result, applicability);
    }

    /// <summary>
    /// Drops the product's CVEs that can't apply to this release, so the cache doesn't hold thousands of
    /// them. Leaving the hardware out keeps any that depend on it.
    /// </summary>
    private static NvdLookup KeepRelevant(NvdLookup product, NvdApplicability applicability)
    {
        var release = CpeIdentity.Read(applicability.CpeName)!;
        ImmutableArray<NvdAdvisory> relevant = [.. product.Advisories.Where(advisory =>
            AdvisoryMatcher.Match(null, release, applicability, advisory, null) is not null)];
        return new NvdLookup(relevant.Length, relevant, applicability);
    }

    [GeneratedRegex(@"\A[0-9]+(\.[0-9]+)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex DottedNumber();

    private async Task RefreshKevAsync(bool manual, CancellationTokenSource operation)
    {
        lock (_sync)
        {
            operation.Token.ThrowIfCancellationRequested();
            var now = _time.GetUtcNow();
            if (!manual && !IsDue(_state.KevLastAttempt, now))
            {
                return;
            }

            Save(_state with { LastAttempt = now, KevLastAttempt = now, LatestKevComplete = false });
        }

        var catalogue = await _feeds.GetKevAsync(operation.Token).ConfigureAwait(false);
        lock (_sync)
        {
            operation.Token.ThrowIfCancellationRequested();
            if (catalogue is not null && (_state.Kev is null || catalogue.Published >= _state.Kev.Published))
            {
                Save(_state with { Kev = catalogue, LatestKevComplete = true });
            }
        }
    }

    private ImmutableArray<AdvisoryKey> CommitBaseline()
    {
        var snapshot = BuildSnapshot();
        if (!_inventoryComplete || snapshot.Devices.Any(d =>
                (d.SourceRetrievedAt is not null && !d.IsCurrent) || d.Status == DeviceAdvisoryStatus.DataUnavailable))
        {
            return [];
        }

        var matches = snapshot.Devices.SelectMany(d => d.Advisories
            .Where(a => a.Applicability == AdvisoryApplicability.PotentialMatch)
            .Select(a => new AdvisoryKey(d.DeviceId, a.CveId)));
        var seen = _state.Seen ?? ImmutableHashSet<AdvisoryKey>.Empty;
        var updated = seen.Union(matches);
        ImmutableArray<AdvisoryKey> additions = _state.Seen is null ? [] :
            [.. updated.Except(seen).OrderBy(key => key.DeviceId).ThenBy(key => key.CveId, StringComparer.Ordinal)];
        var sourceRetrievedAt = snapshot.Devices.Select(d => d.SourceRetrievedAt).Max();
        var lastSuccess = sourceRetrievedAt is { } nvd && _state is { LatestKevComplete: true, Kev: { } kev }
            ? (nvd > kev.RetrievedAt ? nvd : kev.RetrievedAt)
            : _state.LastSuccess;
        if (_state.Seen is null || additions.Length > 0 || lastSuccess > _state.LastSuccess ||
            (lastSuccess is not null && _state.LastSuccess is null))
        {
            Save(_state with
            {
                Seen = updated,
                LastSuccess = _state.LastSuccess > lastSuccess ? _state.LastSuccess : lastSuccess,
            });
        }

        return additions;
    }

    private VulnerabilityDefinitionCatalogue ActiveDefinitions =>
        _definitionsStore?.Current ?? VulnerabilityDefinitionCatalogue.Bundled;

    private VulnerabilityDefinitionsMetadata ActiveDefinitionsMetadata =>
        _definitionsStore?.Metadata ?? VulnerabilityDefinitionCatalogue.Bundled.ToMetadata();

    private void OnDefinitionsChanged(object? sender, EventArgs e)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            if (_state.Enabled && _hasInventory)
            {
                var definitions = ActiveDefinitions;
                _queries = [.. _devices.Select(device => FirmwareMapping.MapDetailed(device, definitions))
                    .SelectMany(mapping => mapping.Firmware?.Queries ?? []).Distinct()];
                if (_activeQuery is not null && !_queries.Contains(_activeQuery))
                {
                    CancelRefresh();
                }
            }

            PublishSnapshot();
        }
    }

    private AdvisorySnapshot BuildSnapshot()
    {
        var metadata = ActiveDefinitionsMetadata;
        if (!_state.Enabled)
        {
            return Disabled with { Definitions = metadata };
        }

        var definitions = ActiveDefinitions;
        var lookups = _state.Lookups.ToDictionary(entry => entry.Query);
        ImmutableArray<DeviceAdvisoryResult> devices = [.. _devices.Select(device => BuildDeviceResult(device, lookups, definitions))];
        // A reason alongside matches means another of the product's names has no answer.
        var partial = !_inventoryComplete || devices.Any(d => !d.IsCurrent || d.StatusReason is not null ||
            d.Status == DeviceAdvisoryStatus.Unresolved ||
            d.Advisories.Any(a => a.Applicability == AdvisoryApplicability.Unresolved)) ||
            (devices.Any(d => d.SourceRetrievedAt is not null) && !_state.LatestKevComplete);
        return new AdvisorySnapshot(true, partial, _state.LastAttempt, _state.LastSuccess,
            _state.Kev?.Published, _state.Kev?.RetrievedAt, _state.LatestKevComplete, devices, metadata);
    }

    private DeviceAdvisoryResult BuildDeviceResult(
        DeviceFirmware device,
        Dictionary<AdvisoryQuery, AdvisoryLookupCache> lookups,
        VulnerabilityDefinitionCatalogue definitions)
    {
        var os = device.Os.Length > 0 ? device.Os : null;
        var (firmware, status, reason) = FirmwareMapping.MapDetailed(device, definitions);
        if (firmware is null)
        {
            return new DeviceAdvisoryResult(device.DeviceId, status, null, false, [], os, reason);
        }

        var caveats = firmware.Caveats.IsDefault ? [] : firmware.Caveats;

        var sources = firmware.Queries.Select(query => (Query: query, Lookup: FindLookup(query, lookups))).ToArray();
        var available = sources.Where(source => source.Lookup?.LastComplete is not null)
            .Select(source => (source.Query, Lookup: source.Lookup!, Evidence: source.Lookup!.LastComplete!)).ToArray();
        if (available.Length == 0)
        {
            return new DeviceAdvisoryResult(device.DeviceId, DeviceAdvisoryStatus.DataUnavailable, null, false, [], os,
                "Vulnerability lookup data is not yet available for this release.") { Caveats = caveats };
        }

        // The oldest of the lookups is how old the combined result is.
        var retrievedAt = available.Min(source => source.Evidence.RetrievedAt);
        var isCurrent = available.Length == sources.Length && available.All(source => source.Lookup.LatestComplete);
        var matches = available
            .Select(source => (source.Query, source.Evidence.Advisories, source.Evidence.Applicability,
                Release: CpeIdentity.Read(source.Evidence.Applicability?.CpeName)))
            .Where(source => source.Release is not null)
            .Select(source => (Inferred: source.Applicability!.Inferred, Advisories: source.Advisories
                .Select(advisory => AdvisoryMatcher.Match(firmware.HardwareFor(source.Query), source.Release!,
                    source.Applicability, advisory, _state.Kev))
                .OfType<DeviceAdvisory>().ToArray())).ToArray();
        if (matches.Length > 0 && (matches.All(source => source.Inferred) ||
            matches.Any(source => source.Inferred && source.Advisories.Length > 0)))
        {
            caveats = caveats.Add(VulnerabilityCaveat.ReleaseNotListed);
        }

        var advisories = matches.SelectMany(source => source.Advisories)
            .GroupBy(advisory => advisory.CveId, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(Merge)
            .ToImmutableArray();

        // What one name found still counts when another name has no answer, but finding nothing doesn't.
        reason = available.Length < sources.Length
            ? "Vulnerability lookup data is not yet available under every name NVD uses for this product."
            : matches.Length < available.Length ? "NVD did not return a unique CPE entry for this firmware release." : null;
        status = advisories.Any(a => a.Applicability == AdvisoryApplicability.PotentialMatch) ? DeviceAdvisoryStatus.PotentialMatches
            : available.Length < sources.Length ? DeviceAdvisoryStatus.DataUnavailable
            : advisories.Length > 0 || reason is not null ? DeviceAdvisoryStatus.Unresolved
            : DeviceAdvisoryStatus.NoKnownMatches;
        return new DeviceAdvisoryResult(device.DeviceId, status, retrievedAt, isCurrent, advisories, os, reason) { Caveats = caveats };
    }

    /// <summary>
    /// A product that gains another name starts comparing ranges, which changes its cache key. What NVD said
    /// about the listed release still holds, so show it as out of date until the new lookup completes.
    /// </summary>
    private static AdvisoryLookupCache? FindLookup(
        AdvisoryQuery query, Dictionary<AdvisoryQuery, AdvisoryLookupCache> lookups)
    {
        var lookup = lookups.GetValueOrDefault(query);
        return lookup?.LastComplete is null && query.CompareRanges &&
            lookups.GetValueOrDefault(query with { CompareRanges = false }) is { LastComplete.Applicability: not null } earlier
                ? earlier with { LatestComplete = false }
                : lookup;
    }

    /// <summary>One CVE can name the product several ways. A name that matches outweighs one that can't tell.</summary>
    private static DeviceAdvisory Merge(IGrouping<string, DeviceAdvisory> sameCve)
    {
        var best = sameCve.MinBy(advisory => advisory.Applicability)!;
        return best with
        {
            MatchedRanges = [.. sameCve.Where(advisory => advisory.Applicability == best.Applicability)
                .SelectMany(advisory => advisory.MatchedRanges).Distinct()],
        };
    }

    private static bool IsDue(DateTimeOffset? lastAttempt, DateTimeOffset now) =>
        lastAttempt is null || now - lastAttempt >= RefreshInterval || now < lastAttempt;

    private void SaveLookup(AdvisoryLookupCache lookup)
    {
        var entries = _state.Lookups;
        var previous = entries.FirstOrDefault(entry => entry.Query == lookup.Query);
        Save(_state with
        {
            Lookups = previous is null ? entries.Add(lookup) : entries.Replace(previous, lookup),
            LastAttempt = lookup.LastAttempt,
        });
    }

    private void Save(AdvisoryCache state)
    {
        _file.Save(state);
        _state = state;
    }

    private void PublishSnapshot() => Volatile.Write(ref _snapshot, BuildSnapshot());

    private void CancelRefresh()
    {
        _refresh?.Cancel();
        _refresh = null;
        _activeQuery = null;
    }

    private void Reset()
    {
        CancelRefresh();
        _state = AdvisoryCache.Empty;
        _devices = [];
        _queries = [];
        _hasInventory = false;
        _inventoryComplete = false;
        PublishSnapshot();
    }
}
