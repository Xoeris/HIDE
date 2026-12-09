using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using HIDE.Models;
using HIDE.Views.Viewers;

namespace HIDE.Views;

/// <summary>
/// Real-Time Preview (ported from the WPF build): one "Real-Time Preview" tab that shows the workspace's website. A static index.html opens as a
/// file:// page and reloads when the page, its styles or scripts change; a Node, ASP.NET or Python project has its dev server started
/// (the address is read from the server's own output) and the tab points at it. Closing the tab stops the server.
/// </summary>
public partial class IDEWindow
{
    private TabDocument? _realTimePreviewDoc;
    private Process? _realTimePreviewServerProcess;
    private string? _realTimePreviewServerUrl;
    private CancellationTokenSource? _realTimePreviewServerCts;
    private FileSystemWatcher? _realTimePreviewFileWatcher;

    private void InitRealTimePreview()
    {
        PreviewBtn.Click += (_, _) => ToggleRealTimePreview();
        RightSidebarPart.VoltrixPreviewBtn.Click += (_, _) => ToggleRealTimePreview();
    }

    private bool IsRealTimePreviewTab(TabDocument? doc) => doc != null && ReferenceEquals(doc, _realTimePreviewDoc);

    /// <summary>The button opens the preview; pressing it again while the preview is showing closes it and stops the server.</summary>
    private async void ToggleRealTimePreview()
    {
        if (_realTimePreviewDoc != null && OpenDocuments.Contains(_realTimePreviewDoc))
        {
            if (ReferenceEquals(_realTimePreviewDoc, _activeDoc)) { _ = CloseDocumentAsync(_realTimePreviewDoc); return; }
            ActivateDocument(_realTimePreviewDoc);
            await StartRealTimePreviewAsync();
            return;
        }
        await StartRealTimePreviewAsync();
    }

    /// <summary>Shows an already-running localhost server if there is one; otherwise the empty preview page with its address bar.</summary>
    private async Task StartRealTimePreviewAsync()
    {
        string? url = _realTimePreviewServerUrl;
        if (string.IsNullOrEmpty(url))
        {
            StatusText.Text = "Real-Time Preview: Looking for a running localhost server...";
            url = (await BrowserViewerView.FindRunningLocalhostAsync()).FirstOrDefault()?.Url;
        }

        if (string.IsNullOrEmpty(url))
        {
            StatusText.Text = "Real-Time Preview: No localhost server running. Enter a URL in the preview address bar.";
            ShowEmptyPreview();
            return;
        }

        StatusText.Text = $"Real-Time Preview: Showing {url}";
        ShowRealTimePreview(url);
    }

    private void ShowEmptyPreview()
    {
        string empty = "<body style='margin:0;height:100vh;display:flex;align-items:center;justify-content:center;background:#1e1e1e;color:#eee;font-family:Segoe UI,sans-serif'>" +
                       "<h2 style='font-weight:600'>Preview Your Web Application Here</h2></body>";
        ShowRealTimePreview("data:text/html;charset=utf-8," + Uri.EscapeDataString(empty));
    }

    /// <summary>Points the preview tab at an address, creating the tab the first time.</summary>
    private void ShowRealTimePreview(string url)
    {
        if (_realTimePreviewDoc != null && OpenDocuments.Contains(_realTimePreviewDoc))
        {
            ActivateDocument(_realTimePreviewDoc);
            if (_viewers.TryGetValue(_realTimePreviewDoc, out var v) && v is BrowserViewerView b) b.Navigate(url);
            return;
        }
        _realTimePreviewDoc = NewBrowserDoc(url, incognito: false);
        _realTimePreviewDoc.Name = "Preview";
        _realTimePreviewDoc.Url = url;   // NewBrowserDoc would turn a data: page into a web search
        OpenDocuments.Add(_realTimePreviewDoc);
        ActivateDocument(_realTimePreviewDoc);
    }

    /// <summary>Called when a tab's viewer is disposed: closing the preview tab stops its server.</summary>
    private void OnRealTimePreviewClosed(TabDocument doc)
    {
        if (!ReferenceEquals(doc, _realTimePreviewDoc)) return;
        _realTimePreviewDoc = null;
        StopRealTimePreviewServer();
    }

    private string? FindWebProjectRoot()
    {
        string? ws = _workspacePath;
        if (string.IsNullOrEmpty(ws) || !Directory.Exists(ws)) return null;

        static bool IsWeb(string dir) =>
            File.Exists(Path.Combine(dir, "package.json")) || File.Exists(Path.Combine(dir, "index.html")) ||
            File.Exists(Path.Combine(dir, "vite.config.js")) || File.Exists(Path.Combine(dir, "vite.config.ts")) ||
            File.Exists(Path.Combine(dir, "next.config.js")) || File.Exists(Path.Combine(dir, "next.config.mjs"));

        if (IsWeb(ws)) return ws;
        try
        {
            foreach (var dir in Directory.GetDirectories(ws))
            {
                string name = Path.GetFileName(dir);
                if (IsIgnoredName(name) || name.StartsWith('.')) continue;
                if (IsWeb(dir)) return dir;
                try
                {
                    foreach (var sub in Directory.GetDirectories(dir))
                    {
                        string subName = Path.GetFileName(sub);
                        if (IsIgnoredName(subName) || subName.StartsWith('.')) continue;
                        if (IsWeb(sub)) return sub;
                    }
                }
                catch { }
            }
        }
        catch { }

        return ws;
    }

    private static (string command, string? workDir, bool isFilePreview, string? fileUrl) ResolvePreviewCommand(string projectRoot)
    {
        // 1) Node project
        string pkgPath = Path.Combine(projectRoot, "package.json");
        if (File.Exists(pkgPath))
        {
            try
            {
                var scripts = JsonNode.Parse(File.ReadAllText(pkgPath))?["scripts"]?.AsObject();
                string cmd = "npm run dev";
                if (scripts != null)
                {
                    if (scripts.ContainsKey("dev")) cmd = "npm run dev";
                    else if (scripts.ContainsKey("start")) cmd = "npm start";
                    else if (scripts.ContainsKey("serve")) cmd = "npm run serve";
                    else if (scripts.ContainsKey("preview")) cmd = "npm run preview";
                    else if (scripts.ContainsKey("build")) cmd = "npm run build";
                }
                return (cmd, projectRoot, false, null);
            }
            catch { }
        }

        // 2) Static page: file:// preview, instant and needs no server
        foreach (var page in new[] { Path.Combine(projectRoot, "index.html"), Path.Combine(projectRoot, "public", "index.html") })
            if (File.Exists(page)) { string u = new Uri(page).AbsoluteUri; return (u, projectRoot, true, u); }

        // 3) ASP.NET
        try
        {
            static bool IsWebProj(string p) => File.ReadAllText(p).Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase);
            var top = Directory.GetFiles(projectRoot, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault(IsWebProj);
            if (top != null) return ("dotnet watch run --urls http://localhost:5000", projectRoot, false, null);
            var deep = Directory.EnumerateFiles(projectRoot, "*.csproj", SearchOption.AllDirectories)
                .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}bin") && !p.Contains($"{Path.DirectorySeparatorChar}obj"))
                .FirstOrDefault(IsWebProj);
            if (deep != null) return ("dotnet watch run --urls http://localhost:5000", Path.GetDirectoryName(deep)!, false, null);
        }
        catch { }

        // 4) Python
        if (File.Exists(Path.Combine(projectRoot, "app.py")) || File.Exists(Path.Combine(projectRoot, "main.py")) || File.Exists(Path.Combine(projectRoot, "manage.py")))
            return ("python -m http.server 8000", projectRoot, false, null);

        return (null!, null, false, null);
    }

    private async Task<string?> LaunchPreviewServerAsync(string command, string workDir)
    {
        StopRealTimePreviewServer(false);
        _realTimePreviewServerCts = new CancellationTokenSource();
        var tcs = new TaskCompletionSource<string?>();
        var urlRegex = new Regex(@"https?://(?:localhost|127\.0\.0\.1):\d+/?[^\s]*", RegexOptions.IgnoreCase);

        void Line(string? data)
        {
            if (string.IsNullOrEmpty(data)) return;
            Dispatcher.UIThread.Post(() => StatusText.Text = "Real-Time Preview: " + data.Trim());
            var m = urlRegex.Match(data);
            if (m.Success) tcs.TrySetResult(m.Value.Trim().TrimEnd('/', '.', ',', ';'));
        }

        try
        {
            bool win = OperatingSystem.IsWindows();
            var psi = new ProcessStartInfo
            {
                FileName = win ? "cmd.exe" : "/bin/sh",
                Arguments = win ? $"/c {command}" : $"-c \"{command.Replace("\"", "\\\"")}\"",
                WorkingDirectory = workDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            _realTimePreviewServerProcess = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _realTimePreviewServerProcess.OutputDataReceived += (_, e) => Line(e.Data);
            _realTimePreviewServerProcess.ErrorDataReceived += (_, e) => Line(e.Data);
            _realTimePreviewServerProcess.Exited += (_, _) => tcs.TrySetResult(null);
            _realTimePreviewServerProcess.Start();
            _realTimePreviewServerProcess.BeginOutputReadLine();
            _realTimePreviewServerProcess.BeginErrorReadLine();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            using (timeout.Token.Register(() => tcs.TrySetResult(null)))
            {
                var result = await tcs.Task;
                if (!string.IsNullOrEmpty(result))
                {
                    _realTimePreviewServerUrl = result;
                    await Task.Delay(800);                                   // let the dev server finish starting
                    if (!await IsUrlReachableAsync(result, _realTimePreviewServerCts.Token)) await Task.Delay(1200);
                    return result;
                }
            }

            // no address in the output: try the framework's usual port
            string fallback = GuessFallbackUrl(command);
            _realTimePreviewServerUrl = fallback;
            await Task.Delay(2000);
            return fallback;
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => StatusText.Text = $"Real-Time Preview: Failed to launch ({ex.Message})");
            return null;
        }
    }

    private static string GuessFallbackUrl(string command)
    {
        if (command.Contains("5173")) return "http://localhost:5173";
        if (command.Contains("5000")) return "http://localhost:5000";
        if (command.Contains("8000")) return "http://localhost:8000";
        if (command.Contains("dev") || command.Contains("vite")) return "http://localhost:5173";
        if (command.Contains("start")) return "http://localhost:3000";
        if (command.Contains("dotnet")) return "http://localhost:5000";
        return "http://localhost:3000";
    }

    private static async Task<bool> IsUrlReachableAsync(string url, CancellationToken token)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            return resp.IsSuccessStatusCode || resp.StatusCode == System.Net.HttpStatusCode.NotFound;
        }
        catch { return false; }
    }

    /// <summary>For a static page the tab reloads when its html, styles, scripts or data change (a dev server reloads itself).</summary>
    private void SetupPreviewFileWatcher(string projectRoot)
    {
        try
        {
            _realTimePreviewFileWatcher?.Dispose();
            _realTimePreviewFileWatcher = new FileSystemWatcher(projectRoot)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
                Filter = "*.*",
            };
            DateTime lastReload = DateTime.MinValue;
            _realTimePreviewFileWatcher.Changed += (_, e) =>
            {
                if ((DateTime.Now - lastReload).TotalMilliseconds < 800) return;
                string ext = Path.GetExtension(e.FullPath).ToLowerInvariant();
                if (ext is not (".html" or ".htm" or ".css" or ".js" or ".json")) return;
                if (_realTimePreviewServerUrl != null && !_realTimePreviewServerUrl.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
                    _realTimePreviewDoc != null && _viewers.ContainsKey(_realTimePreviewDoc) && _realTimePreviewServerProcess is { HasExited: false }) return;   // HMR handles it
                lastReload = DateTime.Now;
                Dispatcher.UIThread.Post(() => { if (_realTimePreviewDoc != null && _viewers.TryGetValue(_realTimePreviewDoc, out var v) && v is BrowserViewerView b) b.Reload(); });
            };
            _realTimePreviewFileWatcher.EnableRaisingEvents = true;
        }
        catch { }
    }

    private void StopRealTimePreviewServer(bool clearUrl = true)
    {
        try { _realTimePreviewServerCts?.Cancel(); _realTimePreviewServerCts?.Dispose(); } catch { }
        _realTimePreviewServerCts = null;
        try { if (_realTimePreviewServerProcess is { HasExited: false }) _realTimePreviewServerProcess.Kill(entireProcessTree: true); _realTimePreviewServerProcess?.Dispose(); } catch { }
        _realTimePreviewServerProcess = null;
        if (clearUrl) _realTimePreviewServerUrl = null;
        try { _realTimePreviewFileWatcher?.Dispose(); } catch { }
        _realTimePreviewFileWatcher = null;
    }
}
