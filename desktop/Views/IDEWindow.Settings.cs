using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Threading;

namespace HIDE.Views;

/// <summary>
/// Full-window shell screens (Settings, Resources Explorer), ported from IDEWindow.Shell.Mode. They overlay the editor area,
/// so the native editor is hidden while one is open.
/// </summary>
public partial class IDEWindow
{
    private SettingsView? _settingsView;
    private ResourcesExplorerView? _resourcesView;
    private bool _editorHiddenForShell, _shellClosing;

    private bool IsSettingsOpen => SettingsShellHost.IsVisible && SettingsShellView.IsVisible;
    private bool IsShellOpen => SettingsShellHost.IsVisible;

    private void InitSettings()
    {
        TitleBarPart.TitleSettingsBtn.Click += (_, _) => { if (IsSettingsOpen) CloseShell(); else OpenSettings(); };
        TitleBarPart.FileSettingsItem.Click += (_, _) => OpenSettings();
        TitleBarPart.ViewResourcesItem.Click += (_, _) => OpenResourcesExplorer();
        MenuMetrics.Track(this);
        ShellBackBtn.Click += (_, _) => CloseShell();
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.OemComma, KeyModifiers.Control), Command = new RelayAction(() => { if (IsSettingsOpen) CloseShell(); else OpenSettings(); }) });
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape && IsShellOpen) { CloseShell(); e.Handled = true; }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        // Editor settings take effect immediately when changed on the screen.
        HIDE.Services.SettingsService.Changed += key =>
        {
            if (key.StartsWith("editor.", StringComparison.Ordinal)) Dispatcher.UIThread.Post(ApplyEditorAppearance);
        };
    }

    private void OpenSettings(string? category = null)
    {
        if (_settingsView == null) { _settingsView = new SettingsView(); SettingsShellView.Child = _settingsView; }
        if (category != null) _settingsView.Select(category);
        ShowShell(settings: true);
    }

    private void OpenResourcesExplorer(string? tab = null)
    {
        if (_resourcesView == null) { _resourcesView = new ResourcesExplorerView(); ResourcesShellView.Child = _resourcesView; }
        _resourcesView.Select(tab);
        ShowShell(settings: false);
    }

    private void ShowShell(bool settings)
    {
        SettingsShellView.IsVisible = settings;
        ResourcesShellView.IsVisible = !settings;
        if (IsShellOpen && !_shellClosing) return;
        bool wasClosing = _shellClosing; _shellClosing = false;

        // Re-opening while the way out is still running: the editor is already hidden and still owed a restore, so that flag must survive.
        if (EditorWorkspacePart.CodeEditor.IsVisible)
        {
            _editorHiddenForShell = true;                  // never cleared here: a restore from an earlier close may still be pending
            EditorWorkspacePart.CodeEditor.IsVisible = false;
        }
        HideVideoSurface();

        // Same vocabulary as Voltrix: every rail, sidebar and splitter column folds to nothing while the IDE fades out, and the screen
        // scales up and slides in over the space they vacate.
        ShellColumnsEnter();
        TitleBarShell(true, settings ? "Settings" : "Resource Explorer");
        SettingsShellHost.IsVisible = true;
        double from = wasClosing ? SettingsShellHost.Opacity : 0;
        Animate("shellF", from, 1, v => SettingsShellHost.Opacity = v, null, 200, wasClosing ? 0 : 60);
        Animate("shell", wasClosing ? 1 - from : 0, 1, v => { SetShellOffset(24 * (1 - v)); SetShellScale(0.97 + 0.03 * v); }, null, ShellMs);
    }

    /// <summary>The title bar sheds its menus and toggles while a shell screen is open and shows the screen name instead, as in the WPF shell mode.
    /// The Settings button stays (lit in the accent colour while Settings is the open screen), so it can also close Settings again.</summary>
    private void TitleBarShell(bool on, string? title)
    {
        var t = TitleBarPart;
        CancelAnimations("tb");
        var others = t.TitleBarToggleStack.Children.Where(c => !ReferenceEquals(c, t.TitleSettingsBtn)).ToList();
        t.TitleSettingsBtn.Tag = on && title == "Settings" ? "Active" : null;
        if (on)
        {
            t.TitleBarSettingsLabel.Text = title;
            t.TitleBarSettingsLabel.IsVisible = true;
            Animate("tb", 0, 1, v => { t.TitleBarMenuRoot.Opacity = 1 - v; foreach (var c in others) c.Opacity = 1 - v; t.TitleBarSettingsLabel.Opacity = v; },
                () => { t.TitleBarMenuRoot.IsVisible = false; foreach (var c in others) c.IsVisible = false; }, 200);
        }
        else
        {
            t.TitleBarMenuRoot.IsVisible = true;
            foreach (var c in others) c.IsVisible = true;
            Animate("tb", 0, 1, v => { t.TitleBarMenuRoot.Opacity = v; foreach (var c in others) c.Opacity = v; t.TitleBarSettingsLabel.Opacity = 1 - v; },
                () => t.TitleBarSettingsLabel.IsVisible = false, 200);
        }
    }

    private void SetShellOffset(double y)
    {
        if (SettingsShellHost.RenderTransform is TransformGroup g && g.Children[1] is TranslateTransform t) t.Y = y;
    }

    private void SetShellScale(double k)
    {
        if (SettingsShellHost.RenderTransform is TransformGroup g && g.Children[0] is ScaleTransform sc) { sc.ScaleX = k; sc.ScaleY = k; }
    }

    private void CloseShell()
    {
        if (!SettingsShellHost.IsVisible || _shellClosing) return;
        _shellClosing = true;
        Animate("shellF", SettingsShellHost.Opacity, 0, v => SettingsShellHost.Opacity = v, () => { SettingsShellHost.IsVisible = false; _shellClosing = false; }, 140);
        Animate("shell", 1, 0, v => { SetShellOffset(24 * (1 - v)); SetShellScale(0.97 + 0.03 * v); }, null, ShellMs);
        // Hiding the shell also hides the Resources view, which stops its polling timer.
        ShellColumnsExit();
        TitleBarShell(false, null);
    }

    // ---- the IDE folding away behind the shell ---------------------------------------------------------------

    private const int ShellMs = 260;
    private double[]? _shellSnap;
    private double _shellMinLeft, _shellMinRight;
    private int _shellToken;

    /// <summary>Columns 0 (left rail), 1 (left sidebar), 2 and 4 (splitters), 5 (right sidebar), 6 (right rail). Column 3, the workspace, keeps its star width.</summary>
    private ColumnDefinition[] ShellCols => new[] { 0, 1, 2, 4, 5, 6 }.Select(i => MainContentGrid.ColumnDefinitions[i]).ToArray();

    private void ShellColumnsEnter()
    {
        int token = ++_shellToken;
        CancelAnimations("s:");
        var cols = ShellCols;
        if (_shellSnap == null)   // a re-open during the way out keeps the widths from before the first open
        {
            _shellSnap = cols.Select(c => c.Width.IsAbsolute ? c.Width.Value : c.ActualWidth).ToArray();
            _shellMinLeft = LeftCol.MinWidth; _shellMinRight = RightCol.MinWidth;
        }
        _voltrixTransitioning = true;                      // holds off the adaptive-width and fit-to-window logic while the columns move
        LeftCol.MinWidth = 0; RightCol.MinWidth = 0;       // their limits would stop the collapse partway
        LeftSidebarPart.SidebarContainer.ClearValue(WidthProperty);
        RightSidebarPart.RightSidebarContainer.ClearValue(WidthProperty);
        MainContentGrid.IsHitTestVisible = false;

        for (int i = 0; i < cols.Length; i++)
        {
            var col = cols[i];
            Animate("s:c" + i, col.Width.Value, 0, v => col.Width = new GridLength(v), null, ShellMs);
        }
        Animate("s:main", MainContentGrid.Opacity, 0, v => MainContentGrid.Opacity = v, null, 150);
        _ = token;
    }

    private void ShellColumnsExit()
    {
        if (_shellSnap == null)
        {
            MainContentGrid.Opacity = 1; MainContentGrid.IsHitTestVisible = true;
            RestoreEditorAfterShell();
            return;
        }
        int token = ++_shellToken;
        CancelAnimations("s:");
        var cols = ShellCols; var snap = _shellSnap;
        for (int i = 0; i < cols.Length; i++)
        {
            var col = cols[i];
            Animate("s:c" + i, col.Width.Value, snap[i], v => col.Width = new GridLength(v), null, ShellMs);
        }
        Animate("s:main", MainContentGrid.Opacity, 1, v => MainContentGrid.Opacity = v, null, 200, 60);

        DispatcherTimer.RunOnce(() =>
        {
            if (token != _shellToken) return;              // the shell was opened again in the meantime
            CancelAnimations("s:");
            for (int i = 0; i < cols.Length; i++) cols[i].Width = new GridLength(snap[i]);   // literal final values
            LeftCol.MinWidth = _shellMinLeft; RightCol.MinWidth = _shellMinRight;
            MainContentGrid.Opacity = 1; MainContentGrid.IsHitTestVisible = true;
            _shellSnap = null;
            _voltrixTransitioning = false;
            _lastAdaptiveSidebarWidth = 0;
            UpdateAdaptiveRightSidebarWidth();
            FitSidebarsToWindow();
            RestoreEditorAfterShell();
        }, TimeSpan.FromMilliseconds(ShellMs + 20));
    }

    /// <summary>The editor is a native window and cannot fade, so it comes back once the IDE has finished unfolding.</summary>
    private void RestoreEditorAfterShell()
    {
        ShowVideoSurface();
        if (!_editorHiddenForShell) return;
        EditorWorkspacePart.CodeEditor.IsVisible = true;
        _editorHiddenForShell = false;
        _editor?.FocusEditor();
    }
}
