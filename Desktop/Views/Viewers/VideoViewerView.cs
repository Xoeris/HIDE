using Avalonia.Input;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using HIDE.Services;
using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LibVLCSharp.Avalonia;
using LibVLCSharp.Shared;

namespace HIDE.Views.Viewers;

/// <summary>
/// Inline video player (ported from VideoViewerView). Playback is libVLC, which brings its own decoders, so it does not depend on
/// whatever codecs the machine has. The picture is a native child window, so the transport controls sit below it, not on top.
/// </summary>
public sealed class VideoViewerView : UserControl, IDisposable
{
    // One LibVLC per process: each instance loads a full decoder stack.
    private static LibVLC? _libVlc;
    private static LibVLC Lib => _libVlc ??= CreateLib();
    private static LibVLC CreateLib() { Core.Initialize(); return new LibVLC("--no-video-title-show"); }

    private readonly string _path;
    private readonly MediaPlayer? _player;
    private readonly VideoView _video = new();
    private readonly Button _play = new() { Content = "▶", Padding = new Thickness(14, 4), MinHeight = 0, Classes = { "primary" } };
    private readonly Slider _seek = new() { Minimum = 0, Maximum = 1, Width = 400, VerticalAlignment = VerticalAlignment.Center };
    private readonly Slider _volume = new() { Minimum = 0, Maximum = 100, Value = 80, Width = 110, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _time = new() { Foreground = HIDE.Services.Theme.Brush("#808080"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0), FontSize = 12 };
    private readonly TextBlock _status = new() { Foreground = Brushes.IndianRed, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0), FontSize = 12 };
    private readonly Button _markIn = new() { Content = "[ In", Padding = new Thickness(8, 4), MinHeight = 0 };
    private readonly Button _markOut = new() { Content = "Out ]", Padding = new Thickness(8, 4), MinHeight = 0 };
    private readonly Button _markClear = new() { Content = "✕", Padding = new Thickness(7, 4), MinHeight = 0 };
    private readonly TextBlock _trimText = new() { Foreground = HIDE.Services.Theme.Brush("#FFC94A"), VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private bool _seeking, _disposed;

    /// <summary>Trim markers in milliseconds; null means the start / end of the file.</summary>
    public long? TrimStartMs { get; private set; }
    public long? TrimEndMs { get; private set; }
    public bool HasTrim => TrimStartMs.HasValue || TrimEndMs.HasValue;

    /// <summary>Outcome of the most recent export, for the status bar.</summary>
    public string? LastExportMessage { get; private set; }
    private long _length;

    public VideoViewerView(string path)
    {
        _path = path;
        Background = HIDE.Services.Theme.Brush("#000000");

        try
        {
            _player = new MediaPlayer(Lib) { EnableKeyInput = false, EnableMouseInput = false, Volume = 80 };
            _video.MediaPlayer = _player;
            _player.LengthChanged += (_, e) => Dispatcher.UIThread.Post(() => { _length = e.Length; _seek.Maximum = Math.Max(1, e.Length); UpdateTime(0); });
            _player.TimeChanged += (_, e) => Dispatcher.UIThread.Post(() => { if (!_seeking) { _seek.Value = e.Time; UpdateTime(e.Time); } });
            _player.Playing += (_, _) => Dispatcher.UIThread.Post(() => _play.Content = "❚❚");
            _player.Paused += (_, _) => Dispatcher.UIThread.Post(() => _play.Content = "▶");
            _player.Stopped += (_, _) => Dispatcher.UIThread.Post(() => _play.Content = "▶");
            _player.EndReached += (_, _) => Dispatcher.UIThread.Post(() => { _play.Content = "▶"; });
            _player.EncounteredError += (_, _) => Dispatcher.UIThread.Post(() => _status.Text = "Playback error. The file may use an unsupported container or be corrupt.");
        }
        catch (Exception ex) { _status.Text = "Video playback is unavailable: " + ex.Message; }

        _play.Click += (_, _) => Toggle();
        _markIn.Click += (_, _) => SetInPoint();
        _markOut.Click += (_, _) => SetOutPoint();
        _markClear.Click += (_, _) => ClearTrim();
        ToolTip.SetTip(_markIn, "Set the trim in-point at the current time");
        ToolTip.SetTip(_markOut, "Set the trim out-point at the current time");
        ToolTip.SetTip(_markClear, "Clear the trim markers");
        _seek.PointerPressed += (_, _) => _seeking = true;
        // the slider handles its own release, so listen even for handled events, and also when capture moves away mid-drag
        _seek.AddHandler(InputElement.PointerReleasedEvent, (_, _) => EndSeek(), Avalonia.Interactivity.RoutingStrategies.Tunnel | Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        _seek.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => EndSeek(), Avalonia.Interactivity.RoutingStrategies.Tunnel | Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        _volume.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty && _player != null) _player.Volume = (int)_volume.Value; };

        var controls = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 8), Spacing = 8 };
        controls.Children.Add(_play);
        controls.Children.Add(_seek);
        controls.Children.Add(_time);
        controls.Children.Add(new TextBlock { Text = "🔊", VerticalAlignment = VerticalAlignment.Center, Foreground = HIDE.Services.Theme.Brush("#808080") });
        controls.Children.Add(_volume);
        controls.Children.Add(_markIn);
        controls.Children.Add(_markOut);
        controls.Children.Add(_markClear);
        controls.Children.Add(_trimText);
        controls.Children.Add(_status);

        var root = new DockPanel();
        root.Children.Add(new Border { Background = HIDE.Services.Theme.Brush("#1F1F1F"), Child = controls, [DockPanel.DockProperty] = Dock.Bottom });
        root.Children.Add(_video);
        Content = root;

        AttachedToVisualTree += (_, _) => StartOnce();
    }

    private bool _started;
    private void StartOnce()
    {
        if (_started || _player == null) return;
        _started = true;
        try
        {
            using var media = new Media(Lib, new Uri(_path));
            _player.Play(media);
        }
        catch (Exception ex) { _status.Text = "Could not open " + Path.GetFileName(_path) + ": " + ex.Message; }
    }

    private void EndSeek()
    {
        if (!_seeking) return;
        _seeking = false;
        if (_player != null && _length > 0) _player.Time = (long)_seek.Value;
    }

    private void Toggle()
    {
        if (_player == null) return;
        if (_player.State == VLCState.Ended || _player.State == VLCState.Stopped) { StartOnce_Restart(); return; }
        if (_player.IsPlaying) _player.Pause(); else _player.Play();
    }

    private void StartOnce_Restart()
    {
        try { using var media = new Media(Lib, new Uri(_path)); _player!.Play(media); } catch { }
    }

    private void UpdateTime(long ms) => _time.Text = $"{Fmt(ms)} / {Fmt(_length)}";
    private static string Fmt(long ms) => TimeSpan.FromMilliseconds(Math.Max(0, ms)).ToString(ms >= 3600_000 ? @"h\:mm\:ss" : @"m\:ss");

    /// <summary>Pauses without tearing the player down (used when the tab is switched away from).</summary>
    /// <summary>Saves the frame on screen as a picture. False when nothing has been rendered yet.</summary>
    public bool TakeSnapshot(string path) { try { return _player != null && _player.TakeSnapshot(0, path, 0, 0); } catch { return false; } }

    public void Pause() { if (_player is { IsPlaying: true }) _player.Pause(); }

    // ---- trim -------------------------------------------------------------------

    private long CurrentMs => _player?.Time ?? 0;

    public void SetInPoint()
    {
        long t = CurrentMs;
        if (TrimEndMs is { } end && t >= end) TrimEndMs = null;
        TrimStartMs = t; RefreshTrimText();
    }

    public void SetOutPoint()
    {
        long t = CurrentMs;
        if (TrimStartMs is { } start && t <= start) TrimStartMs = null;
        TrimEndMs = t; RefreshTrimText();
    }

    public void ClearTrim() { TrimStartMs = null; TrimEndMs = null; RefreshTrimText(); }

    private void RefreshTrimText() =>
        _trimText.Text = !HasTrim ? "" : $"In {(TrimStartMs.HasValue ? Fmt(TrimStartMs.Value) : "start")}  ·  Out {(TrimEndMs.HasValue ? Fmt(TrimEndMs.Value) : "end")}";

    /// <summary>
    /// Exports the video, applying the trim markers when set. Stream copy through ffmpeg.exe (see <see cref="VideoExportService"/>):
    /// lossless, and the cut lands on the nearest keyframe.
    /// </summary>
    public async Task ExportAsAsync(Window owner, CancellationToken cancellationToken = default)
    {
        if (!VideoExportService.IsAvailable) { _status.Text = VideoExportService.UnavailableMessage; LastExportMessage = VideoExportService.UnavailableMessage; return; }

        string ext = Path.GetExtension(_path);
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = HasTrim ? "Export trimmed video" : "Export video",
            SuggestedFileName = Path.GetFileNameWithoutExtension(_path) + (HasTrim ? "-trimmed" : "-export") + (string.IsNullOrEmpty(ext) ? ".mp4" : ext),
            DefaultExtension = (string.IsNullOrEmpty(ext) ? ".mp4" : ext).TrimStart('.'),
            FileTypeChoices = new[]
            {
                new FilePickerFileType("MP4 video") { Patterns = new[] { "*.mp4" } }, new FilePickerFileType("Matroska video") { Patterns = new[] { "*.mkv" } },
                new FilePickerFileType("QuickTime video") { Patterns = new[] { "*.mov" } }, new FilePickerFileType("WebM video") { Patterns = new[] { "*.webm" } },
            },
        });
        if (file?.TryGetLocalPath() is not { } dest) return;
        // ffmpeg cannot write over the file libVLC is holding open
        if (string.Equals(Path.GetFullPath(dest), Path.GetFullPath(_path), StringComparison.OrdinalIgnoreCase))
        {
            _status.Text = "Choose a different file: a video cannot be exported over itself while it is open.";
            LastExportMessage = _status.Text;
            return;
        }

        Pause();
        _status.Text = "";
        try
        {
            var result = await VideoExportService.TrimAsync(_path, dest, TrimStartMs, TrimEndMs, cancellationToken);
            _status.Text = result.Success ? "" : result.Message;
            LastExportMessage = result.Message;
        }
        catch (OperationCanceledException) { LastExportMessage = "Export cancelled."; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _video.MediaPlayer = null;
            _player?.Stop();
            _player?.Dispose();
        }
        catch { }
    }
}
