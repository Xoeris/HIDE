using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace HIDE.Views;

/// <summary>
/// Lets a file tab dragged out of one HIDE window be dropped onto another HIDE window, like Chrome. Torn-off files
/// open in their own HIDE process, so the windows find each other through files in $XDG_RUNTIME_DIR/hide-windows
/// (each window's screen rectangle, refreshed as it moves) and hand the file over on a per-process Unix socket.
/// HIDE runs on X11, where window positions are known.
/// </summary>
public partial class IDEWindow
{
    private static string RuntimeDir =>
        Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } dir ? dir : Path.GetTempPath();
    private static string WindowRegistryDir => Path.Combine(RuntimeDir, IsLite ? "hide-lite-windows" : "hide-windows");
    private string WindowRegistryFile => Path.Combine(WindowRegistryDir, $"{Environment.ProcessId}-{GetHashCode():x}.json");
    private static string LinkSocketPath => Path.Combine(RuntimeDir, $"{(IsLite ? "hide-lite" : "hide")}-{Environment.ProcessId}.sock");

    private static Socket? _linkServer;
    private long _lastActivated;

    private sealed record WindowEntry(int Pid, int X, int Y, int W, int H, long Activated, string Sock);

    /// <summary>Starts publishing this window and, once per process, listening for files handed over by other HIDE windows.</summary>
    private void InitTabLink()
    {
        StartLinkServer();
        Opened += (_, _) => PublishWindow();
        Activated += (_, _) => { _lastActivated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); PublishWindow(); };
        PositionChanged += (_, _) => PublishWindow();
        PropertyChanged += (_, e) => { if (e.Property == ClientSizeProperty) PublishWindow(); };
        void Forget() { try { File.Delete(WindowRegistryFile); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        Closed += (_, _) => Forget();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { Forget(); try { File.Delete(LinkSocketPath); } catch (IOException) { } };
    }

    private void PublishWindow()
    {
        if (!IsVisible) return;
        try
        {
            Directory.CreateDirectory(WindowRegistryDir);
            var size = PixelSize.FromSize(ClientSize, RenderScaling);
            var entry = new WindowEntry(Environment.ProcessId, Position.X, Position.Y, size.Width, size.Height, _lastActivated, LinkSocketPath);
            var temporary = WindowRegistryFile + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(entry));
            File.Move(temporary, WindowRegistryFile, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void StartLinkServer()
    {
        if (_linkServer != null) return;
        try
        {
            File.Delete(LinkSocketPath);
            var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            server.Bind(new UnixDomainSocketEndPoint(LinkSocketPath));
            File.SetUnixFileMode(LinkSocketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            server.Listen(4);
            _linkServer = server;
            _ = Task.Run(() => AcceptLoop(server));
        }
        catch (Exception error) when (error is SocketException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"HIDE: tab hand-over socket unavailable: {error.Message}");
        }
    }

    private async Task AcceptLoop(Socket server)
    {
        while (true)
        {
            Socket client;
            try { client = await server.AcceptAsync(); }
            catch (Exception error) when (error is SocketException or ObjectDisposedException) { return; }
            _ = Task.Run(async () =>
            {
                using (client)
                {
                    try
                    {
                        var buffer = new byte[8192];
                        var read = await client.ReceiveAsync(buffer, SocketFlags.None);
                        var raw = Encoding.UTF8.GetString(buffer, 0, read).TrimEnd('\n');
                        var parts = raw.Split('\t', 2);
                        var path = parts[0];
                        int? dropScreenX = parts.Length >= 2 && int.TryParse(parts[1], out var sx) ? sx : null;
                        var ok = path.Length > 0 && File.Exists(path);
                        if (ok)
                            await Dispatcher.UIThread.InvokeAsync(() =>
                            {
                                var window = (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?
                                    .Windows.OfType<IDEWindow>().FirstOrDefault(w => w.IsVisible) ?? this;
                                window.OpenDocument(path, false);
                                if (dropScreenX is { } screenX && window.EditorWorkspacePart.TabContainer.ItemsPanelRoot is Panel panel)
                                {
                                    var doc = window.OpenDocuments.FirstOrDefault(d => string.Equals(d.FilePath, path, StringComparison.OrdinalIgnoreCase));
                                    if (doc != null)
                                    {
                                        var from = window.OpenDocuments.IndexOf(doc);
                                        var stripX = (screenX - window.Position.X) / window.RenderScaling - (panel.TranslatePoint(default, window)?.X ?? 0);
                                        var targetIdx = Math.Clamp(panel.Children.Count(c => c.Bounds.X + c.Bounds.Width / 2 < stripX), 0, window.OpenDocuments.Count - 1);
                                        if (from >= 0 && from != targetIdx) window.OpenDocuments.Move(from, targetIdx);
                                    }
                                }
                                window.Activate();
                            });
                        await client.SendAsync(Encoding.ASCII.GetBytes(ok ? "1" : "0"), SocketFlags.None);
                    }
                    catch (Exception error) when (error is SocketException or IOException or InvalidOperationException) { }
                }
            });
        }
    }

    /// <summary>The topmost other HIDE window at <paramref name="screen"/> (most recently focused wins), if any.</summary>
    private WindowEntry? HideWindowAt(PixelPoint screen)
    {
        try
        {
            if (!Directory.Exists(WindowRegistryDir)) return null;
            // Entries of HIDE processes that were killed (no Closed/ProcessExit) are removed here.
            foreach (var stale in Directory.GetFiles(WindowRegistryDir, "*.json"))
                if (int.TryParse(Path.GetFileName(stale).Split('-')[0], out var pid) && !Directory.Exists($"/proc/{pid}"))
                    try { File.Delete(stale); } catch (IOException) { }
            return Directory.GetFiles(WindowRegistryDir, "*.json")
                .Where(file => !string.Equals(file, WindowRegistryFile, StringComparison.Ordinal))
                .Select(file => { try { return JsonSerializer.Deserialize<WindowEntry>(File.ReadAllText(file)); } catch (Exception e) when (e is IOException or JsonException) { return null; } })
                .Where(entry => entry != null && Directory.Exists($"/proc/{entry.Pid}") && File.Exists(entry.Sock)
                    && new PixelRect(entry.X, entry.Y, entry.W, entry.H).Contains(screen))
                .OrderByDescending(entry => entry!.Activated)
                .FirstOrDefault();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Asks the HIDE window <paramref name="target"/> to open <paramref name="path"/> at <paramref name="dropScreenX"/>; true when it did.</summary>
    private static async Task<bool> HandOverAsync(WindowEntry target, string path, int? dropScreenX = null)
    {
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(target.Sock)).WaitAsync(TimeSpan.FromSeconds(2));
            var msg = dropScreenX is { } x ? $"{path}\t{x}\n" : $"{path}\n";
            await socket.SendAsync(Encoding.UTF8.GetBytes(msg), SocketFlags.None);
            var reply = new byte[1];
            var read = await socket.ReceiveAsync(reply, SocketFlags.None).WaitAsync(TimeSpan.FromSeconds(5));
            return read == 1 && reply[0] == (byte)'1';
        }
        catch (Exception error) when (error is SocketException or IOException or TimeoutException) { return false; }
    }
}
