using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopNMS.Core.Services.Advisories;

internal sealed record CachedAdvisories(
    DateTimeOffset RetrievedAt, ImmutableArray<NvdAdvisory> Advisories, NvdApplicability? Applicability);

internal sealed record AdvisoryLookupCache(
    AdvisoryQuery Query,
    DateTimeOffset LastAttempt,
    CachedAdvisories? LastComplete,
    NvdLookup Pending,
    DateTimeOffset? PendingSince,
    bool LatestComplete);

internal sealed record AdvisoryCache(
    bool Enabled,
    DateTimeOffset? LastAttempt,
    DateTimeOffset? LastSuccess,
    KevCatalogue? Kev,
    DateTimeOffset? KevLastAttempt,
    bool LatestKevComplete,
    ImmutableArray<AdvisoryLookupCache> Lookups,
    ImmutableHashSet<AdvisoryKey>? Seen)
{
    internal static readonly AdvisoryCache Empty = new(false, null, null, null, null, false, [], null);
}

/// <summary>
/// Source-generated metadata for the advisory cache (#188). The cache holds immutable
/// collections, which the reflection serialiser can't build converters for under iOS's
/// full AOT compilation, so DashyNMS Mobile threw on the first save.
/// </summary>
[JsonSerializable(typeof(AdvisoryCache))]
internal sealed partial class AdvisoryCacheJson : JsonSerializerContext;

internal sealed class AdvisoryCacheFile
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        TypeInfoResolver = AdvisoryCacheJson.Default,
    };

    /// <summary>Writes with the serialiser's defaults, as before, but from generated metadata (#188).</summary>
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        TypeInfoResolver = AdvisoryCacheJson.Default,
    };

    private readonly string _accountDirectory;
    private readonly string _path;

    internal AdvisoryCacheFile(string dataDirectory, string accountId, string connectionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        _accountDirectory = Path.Combine(Path.GetFullPath(dataDirectory), "cache", "advisories", ScopeHash(accountId));
        _path = Path.Combine(_accountDirectory, $"{ScopeHash(connectionId)}.json");
    }

    internal AdvisoryCache Load()
    {
        try
        {
            // Shared for writing and deleting, so reading gets in the owner's way as little as Windows allows (#155).
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var state = JsonSerializer.Deserialize<AdvisoryCache>(stream, ReadOptions);
            return state is { Enabled: true } && !state.Lookups.IsDefault &&
                state.Lookups.All(IsValid) && state.Lookups.Select(lookup => lookup.Query).Distinct().Count() == state.Lookups.Length
                ? state : AdvisoryCache.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return AdvisoryCache.Empty;
        }
    }

    private static bool IsValid(AdvisoryLookupCache? lookup) =>
        lookup is { Query.Product: not null, Pending: not null } &&
        !lookup.Pending.Advisories.IsDefault && lookup.Pending.Advisories.All(advisory => advisory is not null) &&
        (lookup.LastComplete is null || !lookup.LastComplete.Advisories.IsDefault &&
            lookup.LastComplete.Advisories.All(advisory => advisory is not null));

    internal void Save(AdvisoryCache state)
    {
        Directory.CreateDirectory(_accountDirectory);
        var temp = _path + ".tmp";
        using (var stream = File.Create(temp))
        {
            JsonSerializer.Serialize(stream, state, WriteOptions);
        }
        WhenNotBeingRead(() => File.Move(temp, _path, overwrite: true));
    }

    internal void Clear()
    {
        if (Directory.Exists(_accountDirectory))
        {
            try
            {
                WhenNotBeingRead(() => File.Delete(_path));
            }
            finally
            {
                File.Delete(_path + ".tmp");
            }
        }
    }

    internal void ClearAccount()
    {
        if (Directory.Exists(_accountDirectory))
        {
            WhenNotBeingRead(() => Directory.Delete(_accountDirectory, recursive: true));
        }
    }

    /// <summary>
    /// Desktop's bundled MCP server reads this file from its own process to answer Intelligence (#155).
    /// Windows refuses to replace or delete a file while another process has it open, so wait out a
    /// read, which takes milliseconds, rather than fail the refresh or leave results after sign-out.
    /// </summary>
    private static void WhenNotBeingRead(Action change)
    {
        const int attempts = 20;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                change();
                return;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && attempt < attempts && (ex is IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(25);
            }
        }
    }

    private static string ScopeHash(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
}
