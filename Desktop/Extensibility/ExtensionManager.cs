using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace HIDE.Extensibility;

internal sealed class ExtensionLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;
    public ExtensionLoadContext(string path) : base(isCollectible: true) => _resolver = new AssemblyDependencyResolver(path);

    protected override Assembly? Load(AssemblyName name)
    {
        // Shared host assemblies (HIDE, Avalonia, ...) resolve from the default context so type identity matches.
        var p = _resolver.ResolveAssemblyToPath(name);
        return p == null ? null : LoadFromAssemblyPath(p);
    }

    protected override IntPtr LoadUnmanagedDll(string name)
    {
        var p = _resolver.ResolveUnmanagedDllToPath(name);
        return p == null ? IntPtr.Zero : LoadUnmanagedDllFromPath(p);
    }
}

/// <summary>Loads extension assemblies from the extensions folder and tracks what each one registered so it can be unloaded.</summary>
public sealed class ExtensionManager
{
    private sealed class Record
    {
        public List<AssemblyLoadContext> Contexts { get; } = new();
        public List<IHIDEExtension> Instances { get; } = new();
        public List<string> PanelIds { get; } = new();
    }

    private sealed class Context : IExtensionContext
    {
        private readonly ExtensionManager _m; private readonly Record _rec; private readonly string _key;
        public Context(ExtensionManager m, Record rec, string key, IExtensionHost host, string dir, ExtensionManifest? manifest)
        { _m = m; _rec = rec; _key = key; Host = host; ExtensionDirectory = dir; Manifest = manifest; }
        public IExtensionHost Host { get; }
        public string ExtensionDirectory { get; }
        public ExtensionManifest? Manifest { get; }
        public void RegisterSidebarPanel(ISidebarPanelContribution c)
        {
            if (c == null) return;
            _rec.PanelIds.Add(c.Id);
            _m.Panels.Register(c);
        }
        public void UnregisterSidebarPanel(string id) { _rec.PanelIds.Remove(id); _m.Panels.Unregister(id); }
        public void RegisterCommand(string title, string category, Action run) => _m.CommandRegistered?.Invoke(_key, title, category, run);
    }

    private readonly Dictionary<string, Record> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly IExtensionHost _host;

    public SidebarPanelRegistry Panels { get; } = new();
    public IReadOnlyCollection<string> LoadedIds => _loaded.Keys;
    /// <summary>(extensionKey, title, category, run)</summary>
    public event Action<string, string, string, Action>? CommandRegistered;
    /// <summary>Raised with the extension key when it is unloaded so its commands can be dropped.</summary>
    public event Action<string>? Unloaded;

    public ExtensionManager(IExtensionHost host) => _host = host;

    public void LoadAll(string extensionsDir)
    {
        if (!Directory.Exists(extensionsDir)) return;
        foreach (var dir in Directory.GetDirectories(extensionsDir))
            if (!File.Exists(Path.Combine(dir, ".uninstalled"))) Load(dir);
    }

    public void Load(string dir)
    {
        string key = Path.GetFileName(dir);
        if (_loaded.ContainsKey(key)) return;
        string mp = Path.Combine(dir, File.Exists(Path.Combine(dir, "extension.json")) ? "extension.json" : "package.json");
        var manifest = ExtensionManifest.LoadFromFile(mp);
        var rec = new Record();
        _loaded[key] = rec;
        var ctx = new Context(this, rec, key, _host, dir, manifest);

        var dlls = new List<string>();
        if (manifest != null && manifest.Main.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            var main = Path.Combine(dir, manifest.Main);
            if (File.Exists(main)) dlls.Add(main);
        }
        foreach (var d in Directory.GetFiles(dir, "*.dll"))
            if (!dlls.Contains(d, StringComparer.OrdinalIgnoreCase)) dlls.Add(d);

        foreach (var dll in dlls)
        {
            try
            {
                var alc = new ExtensionLoadContext(dll);
                rec.Contexts.Add(alc);
                var asm = alc.LoadFromAssemblyPath(dll);
                foreach (var t in asm.GetTypes().Where(t => typeof(IHIDEExtension).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface))
                {
                    if (Activator.CreateInstance(t) is IHIDEExtension ext)
                    {
                        ext.Activate(ctx);
                        rec.Instances.Add(ext);
                    }
                }
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Extension load failed ({dll}): {ex.Message}"); }
        }

        // Declarative panels from the manifest, or one default panel so every installed extension is visible.
        if (manifest != null && rec.Instances.Count == 0)
        {
            var entries = manifest.Contributes.SidebarPanels;
            if (entries.Count == 0)
                entries = new() { new SidebarPanelManifestEntry { Id = key, DisplayName = FirstNonEmpty(manifest.DisplayName, manifest.Name, key), Icon = manifest.Icon } };
            foreach (var e in entries)
            {
                if (Panels.Find(e.Id) != null) continue;
                var icon = LoadIcon(dir, e.Icon);
                var title = FirstNonEmpty(e.DisplayName, manifest.DisplayName, manifest.Name, e.Id);
                ctx.RegisterSidebarPanel(new SidebarPanelContribution
                {
                    Id = e.Id, DisplayName = title, Icon = icon,
                    Side = string.Equals(e.Side, "right", StringComparison.OrdinalIgnoreCase) ? SidebarSide.Right : SidebarSide.Left,
                    ContentFactory = () => BuildInfoPanel(title, manifest),
                });
            }
        }
    }

    public void Unload(string key)
    {
        if (!_loaded.Remove(key, out var rec)) return;
        foreach (var ext in rec.Instances) { try { ext.Deactivate(); } catch { } }
        foreach (var id in rec.PanelIds.ToList()) Panels.Unregister(id);
        Unloaded?.Invoke(key);
        foreach (var c in rec.Contexts) { try { c.Unload(); } catch { } }
        // Collectible contexts release their files on a later GC; callers deleting the folder should wait for that.
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
    }

    private static string FirstNonEmpty(params string?[] s) => s.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "";

    private static IImage? LoadIcon(string dir, string? rel)
    {
        try
        {
            var cands = new List<string>();
            if (!string.IsNullOrEmpty(rel)) cands.Add(Path.IsPathRooted(rel) ? rel : Path.Combine(dir, rel));
            foreach (var n in new[] { "icon.png", "logo.png", "extension.png", "icon.jpg" }) cands.Add(Path.Combine(dir, n));
            var f = cands.FirstOrDefault(c => File.Exists(c) && !c.EndsWith(".svg", StringComparison.OrdinalIgnoreCase));
            return f == null ? null : new Bitmap(f);
        }
        catch { return null; }
    }

    private static Control BuildInfoPanel(string title, ExtensionManifest m)
    {
        var sp = new StackPanel { Margin = new Avalonia.Thickness(14), Spacing = 6 };
        sp.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.Bold, FontSize = 13, Foreground = HIDE.Services.Theme.Brush("#FFFFFF"), TextWrapping = TextWrapping.Wrap });
        sp.Children.Add(new TextBlock { Text = "v" + m.Version, FontSize = 10, Foreground = HIDE.Services.Theme.Brush("#888899") });
        if (!string.IsNullOrWhiteSpace(m.Description))
            sp.Children.Add(new TextBlock { Text = m.Description, FontSize = 11, Foreground = HIDE.Services.Theme.Brush("#B0B0BC"), TextWrapping = TextWrapping.Wrap });
        sp.Children.Add(new TextBlock
        {
            Text = "This extension has no HIDE-native code, so it only appears here. VS Code extension logic does not run in HIDE.",
            FontSize = 10, Foreground = HIDE.Services.Theme.Brush("#77777F"), TextWrapping = TextWrapping.Wrap, Margin = new Avalonia.Thickness(0, 8, 0, 0),
        });
        return new ScrollViewer { Content = sp };
    }
}
