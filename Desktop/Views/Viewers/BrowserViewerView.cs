using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HIDE.Services;

namespace HIDE.Views.Viewers;

/// <summary>
/// In-app browser tab (the "Aurevia" browser of the WPF build), on the platform's native web engine (WebView2 on Windows).
/// Toolbar: back, forward, reload / stop, home, an address bar that also searches, and "open in the system browser".
/// The page is a native child window, so overlays hide it like the code editor.
/// </summary>
public sealed class BrowserViewerView : UserControl, IDisposable
{
    private readonly NativeWebView _web = new();
    private readonly TextBox _address = new() { MinHeight = 0, Padding = new Thickness(8, 4), VerticalContentAlignment = VerticalAlignment.Center, Watermark = "Enter URL or select a running service" };
    private readonly Button _back, _forward, _reload;
    private readonly ProgressBar _progress = new() { IsIndeterminate = true, Height = 2, IsVisible = false, Foreground = HIDE.Services.Theme.Brush("#FFC94A"), Background = Brushes.Transparent };
    private readonly TextBlock _error = new() { Foreground = Brushes.IndianRed, FontSize = 12, Margin = new Thickness(12, 4), IsVisible = false, TextWrapping = TextWrapping.Wrap };
    private bool _loading, _disposed;

    /// <summary>Raised with the page title once it is known, so the tab can be renamed.</summary>
    public event Action<string>? TitleChanged;

    public string CurrentUrl => _web.Source?.AbsoluteUri ?? _address.Text ?? "";

    public static string Homepage => Normalize(SettingsService.GetString("browser.homepage", "https://duckduckgo.com"));

    /// <summary>Turns typed text into a URL: addresses are opened, anything else is searched with the provider from Settings → Browser.</summary>
    public static string Normalize(string input)
    {
        input = (input ?? "").Trim();
        if (input.Length == 0) return "https://duckduckgo.com";
        if (input.Contains("://")) return input;
        if (input.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || input.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return input;
        bool looksLikeHost = !input.Contains(' ') && (input.Contains('.') || input.StartsWith("localhost", StringComparison.OrdinalIgnoreCase));
        if (looksLikeHost) return (input.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ? "http://" : "https://") + input;
        string template = SettingsService.GetString("browser.searchProvider", "https://duckduckgo.com/?q=");
        return (string.IsNullOrWhiteSpace(template) ? "https://duckduckgo.com/?q=" : template) + Uri.EscapeDataString(input);
    }

    private readonly bool _allowLocal;   // the Real-Time Preview tab may show file:// pages and its own error page; ordinary browser tabs may not

    public BrowserViewerView(string url, bool incognito = false, bool allowLocal = false)
    {
        _allowLocal = allowLocal;
        // an incognito tab gets a private web-view profile (WebView2 InPrivate): no shared cookies, cache or history
        if (incognito) _web.EnvironmentRequested += (_, e) => { try { e.GetType().GetProperty("IsInPrivateModeEnabled")?.SetValue(e, true); } catch { } };
        Background = HIDE.Services.Theme.Brush("#1E1E1E");

        Button Tool(string text, string tip, Action click)
        {
            var b = new Button { Content = text, Padding = new Thickness(10, 3), MinHeight = 0, Margin = new Thickness(2, 0), Classes = { "inactive" } };
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) => click();
            return b;
        }

        _back = Tool("←", "Back", () => { if (_web.CanGoBack) _web.GoBack(); });
        _forward = Tool("→", "Forward", () => { if (_web.CanGoForward) _web.GoForward(); });
        _reload = Tool("⟳", "Reload", () => { if (_loading) _web.Stop(); else _web.Refresh(); });
        var home = Tool("⌂", "Home", () => Go(Homepage));
        var external = Tool("↗", "Open in the system browser", OpenExternal);

        _address.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Go(_address.Text ?? ""); e.Handled = true; }
        };
        _address.GotFocus += (_, _) => Dispatcher.UIThread.Post(() => _address.SelectAll());

        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,Auto,*,Auto,Auto"), Margin = new Thickness(8, 6) };
        void Put(Control c, int col) { Grid.SetColumn(c, col); bar.Children.Add(c); }
        Put(_back, 0); Put(_forward, 1); Put(_reload, 2); Put(home, 3); Put(_address, 4); Put(external, 6);
        if (_allowLocal)
        {
            Button? services = null;
            services = Tool("▾", "Running services", () => _ = ShowRunningServicesAsync(services!));
            Put(services, 5);
        }
        _address.Margin = new Thickness(6, 0);

        var top = new StackPanel { Children = { new Border { Background = HIDE.Services.Theme.Brush("#1F1F1F"), BorderBrush = HIDE.Services.Theme.Brush("#2B2B2B"), BorderThickness = new Thickness(0, 0, 0, 1), Child = bar }, _progress, _error } };
        var root = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        root.Children.Add(_web);
        Content = root;

        _web.NavigationStarted += (_, e) => Dispatcher.UIThread.Post(() =>
        {
            SetLoading(true);
            _error.IsVisible = false;
            string? u = TryUri(e);
            if (!string.IsNullOrEmpty(u)) _address.Text = Shown(u);
        });
        _web.NavigationCompleted += async (_, e) =>
        {
            await Dispatcher.UIThread.InvokeAsync(() => { SetLoading(false); UpdateNav(); });
            if (_disposed) return;
            try
            {
                string? title = await _web.InvokeScript("document.title");
                title = title?.Trim('"');
                if (!string.IsNullOrWhiteSpace(title)) Dispatcher.UIThread.Post(() => TitleChanged?.Invoke(title));
                Dispatcher.UIThread.Post(() => { if (_web.Source != null && !_address.IsFocused) _address.Text = Shown(_web.Source.AbsoluteUri); });
            }
            catch { }
        };

        Go(url);
    }

    // The event-args types vary by platform adapter, so the request URI is read reflectively rather than by a fixed type.
    private static string? TryUri(object args)
    {
        try
        {
            var req = args.GetType().GetProperty("Request")?.GetValue(args);
            return (req?.GetType().GetProperty("Uri")?.GetValue(req) as Uri)?.AbsoluteUri;
        }
        catch { return null; }
    }

    private void Go(string input)
    {
        string target = Normalize(input);
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != "about" && !(_allowLocal && (uri.Scheme == Uri.UriSchemeFile || uri.Scheme == "data"))))
        {
            _error.Text = "Only http and https addresses can be opened here.";
            _error.IsVisible = true;
            return;
        }
        _address.Text = Shown(uri.AbsoluteUri);
        try { _web.Navigate(uri); }
        catch (Exception ex) { _error.Text = "Could not open the page: " + ex.Message; _error.IsVisible = true; }
    }

    private void SetLoading(bool on)
    {
        if (_allowLocal) on = false;
        _loading = on;
        _progress.IsVisible = on;
        _reload.Content = on ? "✕" : "⟳";
        ToolTip.SetTip(_reload, on ? "Stop" : "Reload");
    }

    private void UpdateNav()
    {
        _back.IsEnabled = _web.CanGoBack;
        _forward.IsEnabled = _web.CanGoForward;
    }

    private void OpenExternal()
    {
        try { Process.Start(new ProcessStartInfo(CurrentUrl) { UseShellExecute = true }); } catch { }
    }

    private bool _muted;

    /// <summary>Mutes or unmutes the page's audio and video. Applied by script, so it covers media on the current page and keeps up with media the page adds.</summary>
    public async Task<bool> ToggleMuteAsync()
    {
        _muted = !_muted;
        try
        {
            await _web.InvokeScript("(()=>{window.__hm=" + (_muted ? "true" : "false") + ";const f=()=>document.querySelectorAll('video,audio').forEach(m=>m.muted=window.__hm);f();if(!window.__hmI){window.__hmI=setInterval(f,800);}return 1;})()");
        }
        catch { }
        return _muted;
    }

    public void FocusAddressBar() { _address.Focus(); }

    public void Reload() => _web.Refresh();

    /// <summary>Points the page at an address (used by the Real-Time Preview tab).</summary>
    public void Navigate(string url) => Go(url);

    private static readonly int[] PreferredPorts = { 5173, 5174, 3000, 3001, 8080, 8081, 4200, 5000, 5001, 8000, 5500, 4321, 1234, 8888, 4000, 7000 };
    private static readonly HashSet<string> SystemProcesses = new(StringComparer.OrdinalIgnoreCase)
        { "System", "Idle", "svchost", "lsass", "wininit", "services", "spoolsv", "smss", "csrss", "winlogon" };

    /// <summary>A localhost HTTP server: its address and the name of the process listening on the port.</summary>
    public sealed record LocalService(string Url, int Port, string Process);

    /// <summary>Every local TCP listener (port 1024+) that answers HTTP, labelled with its process; common dev-server ports first.</summary>
    public static async Task<LocalService[]> FindRunningLocalhostAsync()
    {
        var listeners = await Task.Run(ListLocalListeners);
        int self = Environment.ProcessId;
        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(800) };
        var results = await Task.WhenAll(listeners.Where(l => l.Pid != self).Select(async l =>
        {
            string url = $"http://localhost:{l.Port}/";
            try { using var r = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead); }
            catch { return null; }
            string name;
            try { using var proc = System.Diagnostics.Process.GetProcessById(l.Pid); name = proc.ProcessName; } catch { name = "unknown"; }
            return SystemProcesses.Contains(name) ? null : new LocalService(url, l.Port, name);
        }));
        return results.Where(r => r != null).Select(r => r!)
            .OrderBy(r => Array.IndexOf(PreferredPorts, r.Port) is var i && i >= 0 ? i : int.MaxValue).ThenBy(r => r.Port).ToArray();
    }

    /// <summary>Listening loopback / any-address TCP ports and their owning PIDs, read from "netstat -ano".</summary>
    private static List<(int Port, int Pid)> ListLocalListeners()
    {
        var found = new Dictionary<int, int>();
        try
        {
            var psi = new ProcessStartInfo("netstat", "-ano -p TCP") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = System.Diagnostics.Process.Start(psi)!;
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            psi.Arguments = "-ano -p TCPv6";
            using (var p6 = System.Diagnostics.Process.Start(psi)!) { output += p6.StandardOutput.ReadToEnd(); p6.WaitForExit(3000); }
            foreach (var line in output.Split('\n'))
            {
                var cols = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (cols.Length < 5 || !cols[3].Equals("LISTENING", StringComparison.OrdinalIgnoreCase)) continue;
                string local = cols[1];
                int colon = local.LastIndexOf(':');
                if (colon < 0 || !int.TryParse(local[(colon + 1)..], out int port) || port < 1024) continue;
                string host = local[..colon];
                if (host is not ("127.0.0.1" or "0.0.0.0" or "[::]" or "[::1]")) continue;
                if (int.TryParse(cols[4], out int pid) && pid > 4) found.TryAdd(port, pid);
            }
        }
        catch { }
        return found.Select(kv => (kv.Key, kv.Value)).ToList();
    }

    private async Task ShowRunningServicesAsync(Button anchor)
    {
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        flyout.Items.Add(new MenuItem { Header = "Scanning localhost...", IsEnabled = false });
        flyout.ShowAt(anchor);
        var found = await FindRunningLocalhostAsync();
        flyout.Items.Clear();
        if (found.Length == 0) flyout.Items.Add(new MenuItem { Header = "No running services found", IsEnabled = false });
        foreach (var svc in found)
        {
            var item = new MenuItem { Header = $"localhost:{svc.Port}   ·   {svc.Process}" };
            item.Click += (_, _) => Go(svc.Url);
            flyout.Items.Add(item);
        }
    }

    // built-in pages (empty state, error page) are data: URLs; keep the address bar clean for them
    private static string Shown(string url) => url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? "" : url;

    public void Dispose() { _disposed = true; }
}
