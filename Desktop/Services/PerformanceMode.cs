using System;

namespace HIDE.Services;

/// <summary>
/// Lite mode for small machines (ARM boards and set-top boxes with a few GB of RAM and no real GPU driver): drops purely
/// decorative work that costs CPU on every frame, such as the drifting background glows. "auto" turns it on at 3 GB of
/// RAM or less; the setting can force it on or off. Read once at startup: switching needs a restart.
/// </summary>
public static class PerformanceMode
{
    public const string SettingKey = "performance.mode";   // "auto" | "lite" | "full"
    private const long AutoLiteBytes = 3L * 1024 * 1024 * 1024 + 256L * 1024 * 1024;   // "3 GB" boards report a bit under 3 GiB

    public static bool IsLite { get; } = Decide();

    /// <summary>Physical memory the runtime can use (the whole machine, unless a container limit is lower).</summary>
    public static long TotalMemoryBytes { get; } = ReadTotalMemory();

    private static bool Decide()
    {
        string mode = Environment.GetEnvironmentVariable("HIDE_PERFORMANCE_MODE")
                      ?? SettingsService.GetString(SettingKey, "auto");
        return mode.ToLowerInvariant() switch
        {
            "lite" => true,
            "full" => false,
            _ => TotalMemoryBytes is > 0 and <= AutoLiteBytes,
        };
    }

    private static long ReadTotalMemory()
    {
        try { return GC.GetGCMemoryInfo().TotalAvailableMemoryBytes; }
        catch { return 0; }
    }
}
