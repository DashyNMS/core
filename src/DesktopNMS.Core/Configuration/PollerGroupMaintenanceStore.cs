using System.Text.Json;
using DesktopNMS.Core.Services;
using Microsoft.Extensions.Logging;

namespace DesktopNMS.Core.Configuration;

/// <summary>Remembers which poller groups were put into maintenance from here, so a restart carries on (#243).</summary>
public interface IPollerGroupMaintenanceStore
{
    IReadOnlyList<PollerGroupMaintenanceRun> Load();

    void Save(IReadOnlyList<PollerGroupMaintenanceRun> runs);
}

public sealed class PollerGroupMaintenanceStore(ILogger<PollerGroupMaintenanceStore> logger) : IPollerGroupMaintenanceStore
{
    public IReadOnlyList<PollerGroupMaintenanceRun> Load()
    {
        try
        {
            return File.Exists(AppPaths.PollerGroupMaintenanceFile) ? Read(File.ReadAllText(AppPaths.PollerGroupMaintenanceFile)) : [];
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read poller group maintenance; starting from empty");
            return [];
        }
    }

    public void Save(IReadOnlyList<PollerGroupMaintenanceRun> runs)
    {
        try
        {
            var temp = AppPaths.PollerGroupMaintenanceFile + ".tmp";
            File.WriteAllText(temp, Write(runs));
            File.Move(temp, AppPaths.PollerGroupMaintenanceFile, overwrite: true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not write poller group maintenance");
        }
    }

    internal static IReadOnlyList<PollerGroupMaintenanceRun> Read(string json) => JsonSerializer.Deserialize<List<PollerGroupMaintenanceRun>>(json) ?? [];

    internal static string Write(IReadOnlyList<PollerGroupMaintenanceRun> runs) => JsonSerializer.Serialize(runs);
}
