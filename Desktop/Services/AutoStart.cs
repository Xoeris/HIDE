using System;
using System.Diagnostics;
using System.IO;

namespace HIDE.Services;

/// <summary>
/// "Start HIDE when I sign in": registers the IDE to start at sign-in (Windows per-user Run key, Linux XDG autostart,
/// macOS LaunchAgent). The command carries <see cref="Flag"/>, so a launch at sign-in can be told apart from one the user
/// started (only the former may open hidden in the tray).
/// </summary>
public static class AutoStart
{
    public const string Flag = "--autostart";
    public const string RunAtStartupKey = "startup.runAtStartup";
    public const string StartInTrayKey = "startup.startInTray";
    private const string Name = "HIDE";

    public static bool IsAutoStartLaunch(string[]? args) =>
        args != null && Array.Exists(args, a => a.Equals(Flag, StringComparison.OrdinalIgnoreCase));

    public static void Apply(bool enabled)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            if (OperatingSystem.IsWindows()) Windows(enabled, exe);
            else if (OperatingSystem.IsMacOS()) Mac(enabled, exe);
            else if (OperatingSystem.IsLinux()) Linux(enabled, exe);
        }
        catch (Exception ex) { Debug.WriteLine("AutoStart: " + ex.Message); }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void Windows(bool enabled, string exe)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
        if (key == null) return;
        if (enabled) key.SetValue(Name, $"\"{exe}\" {Flag}");
        else if (key.GetValue(Name) != null) key.DeleteValue(Name, false);
    }

    private static void Linux(bool enabled, string exe)
    {
        var dir = Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME")
                               ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"), "autostart");
        var file = Path.Combine(dir, "hide.desktop");
        if (!enabled) { if (File.Exists(file)) File.Delete(file); return; }
        Directory.CreateDirectory(dir);
        File.WriteAllText(file, $"[Desktop Entry]\nType=Application\nName=HIDE\nExec=\"{exe}\" {Flag}\nX-GNOME-Autostart-enabled=true\n");
    }

    private static void Mac(bool enabled, string exe)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents");
        var file = Path.Combine(dir, "com.xoeris.hide.plist");
        if (!enabled) { if (File.Exists(file)) File.Delete(file); return; }
        Directory.CreateDirectory(dir);
        var path = System.Security.SecurityElement.Escape(exe);
        File.WriteAllText(file,
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
            "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
            "<plist version=\"1.0\"><dict>\n" +
            "  <key>Label</key><string>com.xoeris.hide</string>\n" +
            $"  <key>ProgramArguments</key><array><string>{path}</string><string>{Flag}</string></array>\n" +
            "  <key>RunAtLoad</key><true/>\n" +
            "</dict></plist>\n");
    }
}
