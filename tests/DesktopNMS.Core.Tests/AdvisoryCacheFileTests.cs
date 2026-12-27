using System.Collections.Immutable;
using DesktopNMS.Core.Services.Advisories;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>
/// The advisory cache round-trips through source-generated metadata only (#188), so a
/// type the generated context misses fails here rather than on an iPhone, where the
/// reflection serialiser can't build immutable collection converters under full AOT.
/// </summary>
public sealed class AdvisoryCacheFileTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("dashynms-advisory-cache-").FullName;

    [Fact]
    public void Generated_metadata_covers_the_cache()
    {
        Assert.NotNull(AdvisoryCacheJson.Default.GetTypeInfo(typeof(AdvisoryCache)));
    }

    [Fact]
    public void Round_trips_a_fully_populated_cache()
    {
        var now = new DateTimeOffset(2099, 1, 4, 12, 0, 0, TimeSpan.Zero);
        var included = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var excluded = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var applicability = new NvdApplicability(
            "cpe:2.3:o:cisco:nx-os:7.0\\(3\\)i7\\(8\\):*:*:*:*:*:*:*", [included], [excluded]);
        var advisory = new NvdAdvisory(
            "CVE-2099-1001",
            "Example advisory",
            new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2099, 1, 2, 0, 0, 0, DateTimeKind.Utc),
            [new AdvisoryScore("3.1", 9.8, "CRITICAL")],
            ["https://example.net/advisory"],
            [new NvdConfiguration([new NvdNode("OR", [new NvdCriterion(
                "cpe:2.3:o:cisco:nx-os:*:*:*:*:*:*:*:*", true, VersionEndExcluding: "7.0(3)I7(9)",
                MatchCriteriaId: included)])])],
            "Analyzed");
        var lookup = new AdvisoryLookupCache(
            new AdvisoryQuery(new CpeProduct("o", "cisco", "nx-os"), "7.0(3)i7(8)"),
            now,
            new CachedAdvisories(now, [advisory], applicability),
            new NvdLookup(1, [advisory], applicability),
            null,
            true);
        var state = new AdvisoryCache(
            true, now, now,
            new KevCatalogue(now, now, ImmutableDictionary<string, DateOnly>.Empty.Add("CVE-2099-1001", new DateOnly(2099, 1, 3))),
            now,
            true,
            [lookup],
            [new AdvisoryKey(1, "CVE-2099-1001")]);

        var file = new AdvisoryCacheFile(_directory, "account", "connection");
        file.Save(state);
        var loaded = file.Load();

        Assert.True(loaded.Enabled);
        Assert.Equal(now, loaded.LastSuccess);
        Assert.Equal(new DateOnly(2099, 1, 3), loaded.Kev!.Entries["CVE-2099-1001"]);
        Assert.Equal([new AdvisoryKey(1, "CVE-2099-1001")], loaded.Seen!);
        var saved = Assert.Single(loaded.Lookups);
        Assert.Equal(lookup.Query, saved.Query);
        Assert.Equal(included, Assert.Single(saved.Pending.Applicability!.Included));
        Assert.Equal(excluded, Assert.Single(saved.LastComplete!.Applicability!.Excluded));
        var criterion = Assert.Single(Assert.Single(Assert.Single(saved.Pending.Advisories).Configurations).Nodes).CpeMatch;
        Assert.Equal("7.0(3)I7(9)", Assert.Single(criterion).VersionEndExcluding);
        Assert.Equal(9.8, Assert.Single(saved.Pending.Advisories[0].Scores).BaseScore);
    }

    /// <summary>What an earlier Core's reader in another process does: share the file for reading alone.</summary>
    [WindowsFact]
    public void Changes_wait_for_another_process_to_finish_reading()
    {
        var file = new AdvisoryCacheFile(_directory, "account", "connection");
        var saved = AdvisoryCache.Empty with { Enabled = true, LastSuccess = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero) };

        WhileRead(() => file.Save(saved));
        Assert.Equal(saved.LastSuccess, file.Load().LastSuccess);

        var (path, _) = WhileRead(file.Clear);
        Assert.False(File.Exists(path));

        var (_, account) = WhileRead(file.ClearAccount);
        Assert.False(Directory.Exists(account));

        (string Path, string Account) WhileRead(Action change)
        {
            file.Save(AdvisoryCache.Empty with { Enabled = true });
            var cache = Directory.GetFiles(_directory, "*.json", SearchOption.AllDirectories).Single();
            var reader = new FileStream(cache, FileMode.Open, FileAccess.Read, FileShare.Read);
            var reading = new Thread(() =>
            {
                Thread.Sleep(100);
                reader.Dispose();
            });
            reading.Start();
            change();
            reading.Join();
            return (cache, Path.GetDirectoryName(cache)!);
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
