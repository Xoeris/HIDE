using System.Linq;
using System;
using System.IO;
using System.Threading.Tasks;

namespace HIDE.Views;

public partial class IDEWindow
{
    /// <summary>Opens folders/files passed on the command line (ported from IDEWindow.Core.StartupArgs).</summary>
    private async Task OpenStartupArgsAsync()
    {
        var args = Environment.GetCommandLineArgs();
        bool opened = false;
        for (int i = 1; i < args.Length; i++)
        {
            var a = args[i].Trim('"');
            if (a == "--torn-off" || a == "--carry" || a.StartsWith("--pos=", StringComparison.Ordinal)) continue;
            if (Directory.Exists(a)) { await OpenFolderAsync(a); opened = true; }
            else if (File.Exists(a) && a.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase)) { await OpenWorkspacePathAsync(a); opened = true; }   // a workspace file opens its folders, not as text
            else if (File.Exists(a)) { OpenDocument(a, preview: false); opened = true; }
        }
        // Started without anything to open: pick up where the last session left off (Settings key startup.restoreLastWorkspace).
        if (!opened && !IsLite && HIDE.Services.SettingsService.GetBool("startup.restoreLastWorkspace", true))
        {
            var last = LoadRecent("workspace.recentFolders").FirstOrDefault(p => Directory.Exists(p) || File.Exists(p));
            if (last != null) await OpenWorkspacePathAsync(last);
        }
    }
}