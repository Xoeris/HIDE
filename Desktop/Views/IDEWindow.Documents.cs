using System;
using HIDE.Services;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HIDE.Models;

namespace HIDE.Views;

/// <summary>Open documents / editor tabs (ported from IDEWindow.EditorTabs.Documents + CloseDocs).</summary>
public partial class IDEWindow
{
    private const long MaxTextFileBytes = 20 * 1024 * 1024;

    public ObservableCollection<TabDocument> OpenDocuments { get; } = new();
    private TabDocument? _activeDoc;
    private bool _suppressEditorEvents;

    // The code editor: the native HIDEEditorCore engine when it loads, otherwise a plain text box.
    private Editor.IEditorSurface? _editor;

    private void InitDocuments()
    {
        var ws = EditorWorkspacePart;
        ws.TabContainer.ItemsSource = OpenDocuments;
        LeftSidebarPart.OpenEditorsList.ItemsSource = OpenDocuments;

        InitSplitHost();
        AttachEditor(new Editor.NativeEditorHost());

        ws.TabContainer.AddHandler(PointerPressedEvent, TabStrip_PointerPressed, RoutingStrategies.Tunnel);
        LeftSidebarPart.OpenEditorsList.AddHandler(PointerPressedEvent, TabStrip_PointerPressed, RoutingStrategies.Tunnel);
        ws.TabContainer.AddHandler(PointerReleasedEvent, TabStrip_PointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        LeftSidebarPart.OpenEditorsList.AddHandler(PointerReleasedEvent, TabStrip_PointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        ws.TabContainer.AddHandler(PointerMovedEvent, TabStrip_PointerMoved, RoutingStrategies.Tunnel);
        ws.TabContainer.AddHandler(InputElement.PointerCaptureLostEvent, TabStrip_PointerCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);
        ws.TabScrollViewer.AddHandler(InputElement.PointerWheelChangedEvent, (_, e) =>
        {
            var delta = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? e.Delta.X : e.Delta.Y;
            if (Math.Abs(delta) < 0.001) return;
            var maxOffset = Math.Max(0, ws.TabScrollViewer.Extent.Width - ws.TabScrollViewer.Viewport.Width);
            ws.TabScrollViewer.Offset = new Vector(Math.Clamp(ws.TabScrollViewer.Offset.X - delta * 60, 0, maxOffset), 0);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);

        TitleBarPart.FileSaveItem.Click += (_, _) => SaveActive();
        TitleBarPart.FileSaveAllItem.Click += (_, _) => SaveAll();

        UpdateEditorVisibility();
    }

    private TabDocument? _tabPressDoc;
    private Point _tabPressPt;
    private PixelPoint _tabLastScreen;
    private bool _tabDragging;
    private bool _tabReordering;
    // Pulled 40 px clear of the strip or out of the window. The release decides (DropDocumentAt): another HIDE window
    // takes the file, its own window cancels, anywhere else opens it in a new HIDE window.
    private bool _tabDragOut;
    private const double TabDragOutDistance = 40;
    private double _tabAnchorX, _tabGrab;      // last X inside the strip; pointer offset inside the tab
    private Control? _tabFollow;
    private Border? _tabDragGhost;
    private TextBlock? _tabDragGhostText;
    private Border? _tabDragGhostBadge;
    private TextBlock? _tabDragGhostBadgeText;
    private ScaleTransform? _tabDragGhostScale;
    private bool _tabDragHooksAttached;
    private Button? _closeArmed;
    private TabDocument? _closeArmedDoc;

    private PixelPoint SafeTabScreen(Point winPos)
    {
        try { return this.PointToScreen(winPos); }
        catch { return default; }
    }

    private static void AnimateIdeTabSlide(Control neighbor, double fromOffsetX)
    {
        if (Math.Abs(fromOffsetX) < 1) return;
        var tt = new TranslateTransform(fromOffsetX, 0);
        neighbor.RenderTransform = tt;
        tt.Transitions = [new DoubleTransition { Property = TranslateTransform.XProperty, Duration = TimeSpan.FromMilliseconds(160), Easing = new CubicEaseOut() }];
        Dispatcher.UIThread.Post(() => tt.X = 0, DispatcherPriority.Render);
        DispatcherTimer.RunOnce(() =>
        {
            if (ReferenceEquals(neighbor.RenderTransform, tt)) neighbor.RenderTransform = null;
        }, TimeSpan.FromMilliseconds(200));
    }

    private static string DragTabOverlayFile()
    {
        var rt = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        return Path.Combine(string.IsNullOrWhiteSpace(rt) ? Path.GetTempPath() : rt, "voltrix-drag-tab.json");
    }

    private string? _lastPublishedTabDragKey;

    private void UpdateTabDragGhost(Point winPos, TabDocument doc, double progress, bool armed)
    {
        string badgeText = doc.IsDirty
            ? "Save first"
            : string.IsNullOrEmpty(doc.FilePath)
                ? "Unsaved"
                : armed ? "↗ New window" : "↩ Keep here";
        var key = doc.Name + "\n" + badgeText;
        if (key != _lastPublishedTabDragKey)
        {
            _lastPublishedTabDragKey = key;
            try
            {
                var path = DragTabOverlayFile();
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(new { pid = Environment.ProcessId, title = doc.Name, badge = badgeText }));
                File.Move(tmp, path, true);
            }
            catch { }
        }
    }

    private void DismissTabDragGhost(bool launchBurst)
    {
        if (_lastPublishedTabDragKey != null)
        {
            _lastPublishedTabDragKey = null;
            try { File.Delete(DragTabOverlayFile()); } catch { }
        }
    }

    private void HookTabDragWindowEvents()
    {
        if (_tabDragHooksAttached) return;
        _tabDragHooksAttached = true;
        AddHandler(InputElement.KeyDownEvent, OnTabDragWindowKeyDown, RoutingStrategies.Tunnel);
    }

    private void UnhookTabDragWindowEvents()
    {
        if (!_tabDragHooksAttached) return;
        _tabDragHooksAttached = false;
        RemoveHandler(InputElement.KeyDownEvent, OnTabDragWindowKeyDown);
    }

    private void OnTabDragWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _tabPressDoc == null) return;
        e.Handled = true;
        EndTabDrag();   // Esc cancels
    }

    private void TabStrip_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        // Capture lost without a release: cancel, never open a window.
        if (_tabPressDoc == null || _tabReordering) return;
        EndTabDrag();
    }

    private void TabStrip_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Visual v) return;
        var doc = (v as Control)?.DataContext as TabDocument ?? v.FindAncestorOfType<Control>()?.DataContext as TabDocument;
        if (doc == null) return;

        var props = e.GetCurrentPoint(this).Properties;
        var button = v as Button ?? v.FindAncestorOfType<Button>();
        if (button != null && button.Classes.Contains("iconToolbar"))
        {
            // A close button acts on release, like any button: pressing it and sliding off cancels, and the tab under the cursor never shifts mid-click.
            e.Handled = true;
            if (props.IsLeftButtonPressed) { _closeArmed = button; _closeArmedDoc = doc; }
            return;
        }
        if (props.IsMiddleButtonPressed) { e.Handled = true; _ = CloseDocumentAsync(doc); return; }
        ActivateDocument(doc);                                                   // any button activates, so a right-click also selects the tab
        if (props.IsRightButtonPressed)
        {
            e.Handled = true;
            ShowTabMenu(doc, v as Control ?? v.FindAncestorOfType<Control>()!);
            return;
        }
        if (e.ClickCount == 2 && props.IsLeftButtonPressed) doc.IsPreview = false;   // double-click pins a preview tab
        if (props.IsLeftButtonPressed && ReferenceEquals(sender, EditorWorkspacePart.TabContainer))
        {
            _tabPressDoc = doc;
            _tabPressPt = e.GetPosition(this);
            _tabAnchorX = e.GetPosition(EditorWorkspacePart.TabContainer).X;
            var panel = EditorWorkspacePart.TabContainer.ItemsPanelRoot;
            var index = OpenDocuments.IndexOf(doc);
            _tabGrab = panel != null && index >= 0 && index < panel.Children.Count ? e.GetPosition(panel).X - panel.Children[index].Bounds.X : 0;
            _tabLastScreen = SafeTabScreen(_tabPressPt);
            _tabDragging = false;
            _tabDragOut = false;
            HookTabDragWindowEvents();
        }
    }

    private void TabStrip_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var btn = _closeArmed; var doc = _closeArmedDoc;
        var dropped = _tabDragging && _tabDragOut ? _tabPressDoc : null;
        var pt = dropped != null ? SafeTabScreen(e.GetPosition(this)) : default;
        if (dropped != null && pt.X == 0 && pt.Y == 0) pt = _tabLastScreen;
        EndTabDrag(e.Pointer, launchBurst: dropped != null);
        if (dropped != null) { e.Handled = true; _ = DropDocumentAt(dropped, pt); return; }
        if (btn != null && doc != null && e.Source is Visual s && (ReferenceEquals(s, btn) || ReferenceEquals(s.FindAncestorOfType<Button>(), btn)))
        {
            e.Handled = true;
            _ = CloseDocumentAsync(doc);
        }
    }

    private void EndTabDrag(IPointer? pointer = null, bool launchBurst = false)
    {
        _closeArmed = null; _closeArmedDoc = null;
        bool was = _tabDragging;
        _tabPressDoc = null; _tabDragging = false; _tabDragOut = false;
        if (_tabFollow != null) { _tabFollow.RenderTransform = null; _tabFollow = null; }
        DismissTabDragGhost(launchBurst);
        UnhookTabDragWindowEvents();
        if (was && pointer != null && ReferenceEquals(pointer.Captured, EditorWorkspacePart.TabContainer)) pointer.Capture(null);
    }

    /// <summary>Dragging a tab sideways reorders it live; pulling it off the strip or out of the window opens it in a new HIDE window.</summary>
    private void TabStrip_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_tabPressDoc == null) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { EndTabDrag(e.Pointer); return; }
        var ws = EditorWorkspacePart;
        var winPos = e.GetPosition(this);
        var screenNow = SafeTabScreen(winPos);
        if (screenNow.X != 0 || screenNow.Y != 0) _tabLastScreen = screenNow;

        if (!_tabDragging)
        {
            bool vertical = Math.Abs(winPos.Y - _tabPressPt.Y) >= 6;
            if (Math.Abs(winPos.X - _tabPressPt.X) < 6 && !vertical) return;
            _tabDragging = true;
            e.Pointer.Capture(ws.TabContainer);
            if (_tabPressDoc == null || !_tabDragging) return;
        }

        // Only a deliberate pull (40 px clear of the strip) or leaving the window picks the tab up; coming back near the
        // strip puts it down again, so a wobbly sideways drag never tears a tab off.
        double ty = e.GetPosition(ws.TabContainer).Y;
        double pullAbove = Math.Max(0.0, -ty);
        double pullBelow = Math.Max(0.0, ty - ws.TabContainer.Bounds.Height);
        double pullPx = Math.Max(pullAbove, pullBelow);
        bool outside = !new Rect(Bounds.Size).Contains(winPos);
        // Steeper than ~30 degrees since leaving the strip is a pull-out; a shallower diagonal keeps reordering.
        double tx = e.GetPosition(ws.TabContainer).X;
        if (pullPx == 0) _tabAnchorX = tx;
        _tabDragOut = pullPx >= 3 * TabDragOutDistance || pullPx >= TabDragOutDistance && pullPx >= 0.58 * Math.Abs(tx - _tabAnchorX)
                      || outside && (winPos.X < -TabDragOutDistance || winPos.X > Bounds.Width + TabDragOutDistance);

        if (_tabDragOut || pullPx >= TabDragOutDistance / 2)
            UpdateTabDragGhost(winPos, _tabPressDoc, Math.Clamp(pullPx / TabDragOutDistance, 0.0, 1.0), _tabDragOut);
        else
            DismissTabDragGhost(launchBurst: false);

        if (_tabDragOut)
        {
            if (_tabFollow != null) _tabFollow.RenderTransform = null;
            e.Handled = true; return;
        }
        if (ws.TabContainer.ItemsPanelRoot is Panel panel)
        {
            double x = e.GetPosition(panel).X;
            int from = OpenDocuments.IndexOf(_tabPressDoc);
            for (int i = 0; i < panel.Children.Count && from >= 0 && from < OpenDocuments.Count; i++)
            {
                var b = panel.Children[i].Bounds;
                if (x < b.Left || x >= b.Right) continue;
                double mid = b.Left + b.Width / 2;
                if ((i > from && x > mid || i < from && x < mid) && i < OpenDocuments.Count)
                {
                    var oldPositions = new System.Collections.Generic.Dictionary<Control, double>(panel.Children.Count);
                    foreach (var child in panel.Children) oldPositions[child] = child.Bounds.X;

                    _tabReordering = true;
                    try
                    {
                        OpenDocuments.Move(from, i);
                        panel.UpdateLayout();
                    }
                    finally
                    {
                        _tabReordering = false;
                    }

                    foreach (var (child, oldX) in oldPositions)
                    {
                        double delta = oldX - child.Bounds.X;
                        if (Math.Abs(delta) >= 1) AnimateIdeTabSlide(child, delta);
                    }
                }
                break;
            }
            // The tab follows the pointer along the strip only, whatever the vertical wobble.
            int now = OpenDocuments.IndexOf(_tabPressDoc);
            if (now >= 0 && now < panel.Children.Count)
            {
                var header = panel.Children[now];
                if (_tabFollow != null && _tabFollow != header) _tabFollow.RenderTransform = null;
                _tabFollow = header;
                header.RenderTransform = new TranslateTransform(
                    Math.Clamp(x - _tabGrab, 0, Math.Max(0, panel.Bounds.Width - header.Bounds.Width)) - header.Bounds.X, 0);
            }
        }
        var sv = ws.TabScrollViewer; double sx = e.GetPosition(sv).X;
        if (sx < 30) sv.Offset = new Vector(Math.Max(0, sv.Offset.X - 15), 0);
        else if (sx > sv.Bounds.Width - 30) sv.Offset = new Vector(sv.Offset.X + 15, 0);
        e.Handled = true;
    }

    private bool IsOverOwnTabStrip(PixelPoint screen)
    {
        var strip = EditorWorkspacePart.TabContainer;
        var origin = strip.TranslatePoint(default, this);
        if (origin is not { } o) return false;
        double lx = (screen.X - Position.X) / RenderScaling;
        double ly = (screen.Y - Position.Y) / RenderScaling;
        return lx >= 0 && lx <= Bounds.Width && ly >= Math.Max(0, o.Y - 14) && ly <= o.Y + strip.Bounds.Height + 14;
    }

    /// <summary>
    /// The release of a pulled-out tab, like Windows 11 / Chrome: over another HIDE window the file moves into its tab
    /// bar at the drop position; over this window's own tab strip nothing happens; anywhere else (including over the
    /// editor body when maximized) it opens in a new HIDE window with a morph transition.
    /// </summary>
    private async Task DropDocumentAt(TabDocument doc, PixelPoint screen)
    {
        if (HideWindowAt(screen) is { } target)
        {
            if (doc.IsDirty) { StatusText.Text = $"Save \"{doc.Name}\" before moving it to another window"; return; }
            if (string.IsNullOrEmpty(doc.FilePath) || !File.Exists(doc.FilePath)) { StatusText.Text = "Only file tabs can be moved to another window"; return; }
            if (await HandOverAsync(target, doc.FilePath, screen.X)) { await CloseDocumentAsync(doc); return; }
            StatusText.Text = "The other HIDE window did not answer; opening the file in a new window instead";
        }
        if (IsOverOwnTabStrip(screen)) return;
        TearOffDocument(doc, screen);
    }

    /// <summary>A file tab dropped off the strip opens in a new HIDE window (its own process, like opening the file from outside).</summary>
    private void TearOffDocument(TabDocument doc, PixelPoint screen = default)
    {
        if (OpenDocuments.Count < 2 || !OpenDocuments.Contains(doc)) return;
        if (doc.IsDirty) { StatusText.Text = $"Save \"{doc.Name}\" before moving it to a new window"; return; }
        if (string.IsNullOrEmpty(doc.FilePath) || !File.Exists(doc.FilePath)) { StatusText.Text = "Only file tabs can be moved to a new window"; return; }
        try
        {
            var exe = Environment.ProcessPath!;
            var start = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false };
            if (System.IO.Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(IDEWindow).Assembly.Location);
            start.ArgumentList.Add("--torn-off");
            if (screen.X > 0 || screen.Y > 0)
            {
                start.ArgumentList.Add($"--pos={Math.Max(0, screen.X - 160)},{Math.Max(0, screen.Y - 24)}");
                try
                {
                    var rt = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
                    if (!string.IsNullOrWhiteSpace(rt))
                    {
                        var p = Path.Combine(rt, "voltrix-morph-spawn");
                        File.WriteAllText(p + ".tmp", $"{screen.X} {screen.Y}\n");
                        File.Move(p + ".tmp", p, true);
                    }
                }
                catch { }
            }
            start.ArgumentList.Add(doc.FilePath);
            System.Diagnostics.Process.Start(start)?.Dispose();
            _ = CloseDocumentAsync(doc);
            StatusText.Text = $"Opened \"{doc.Name}\" in a new window";
        }
        catch (Exception ex) { StatusText.Text = "Could not open a new window: " + ex.Message; }
    }

    public void OpenDocument(string path, bool preview)
    {
        if (!File.Exists(path)) return;
        var existing = OpenDocuments.FirstOrDefault(d => string.Equals(d.FilePath, path, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            if (!preview) existing.IsPreview = false;
            ActivateDocument(existing);
            return;
        }

        if (ViewerKindFor(path) != null)
        {
            OpenViewerTab(path);
            return;
        }

        string text;
        try
        {
            if (new FileInfo(path).Length > MaxTextFileBytes) { StatusText.Text = "File too large to open"; return; }
            text = File.ReadAllText(path);
        }
        catch (Exception ex) { StatusText.Text = "Cannot open file: " + ex.Message; return; }

        // Replace the previous preview tab, like VS Code.
        if (preview)
        {
            var oldPreview = OpenDocuments.FirstOrDefault(d => d.IsPreview && !d.IsDirty);
            if (oldPreview != null) OpenDocuments.Remove(oldPreview);
        }

        var name = Path.GetFileName(path);
        var doc = new TabDocument
        {
            Name = name, FilePath = path, IsPreview = preview,
            IconGeometry = ExplorerIcons.FileOutline, IconBrush = ExplorerIcons.GetFileBrush(name),
            Content = text, SavedContent = text,
        };
        OpenDocuments.Add(doc);
        LspOpen(doc);
        AddRecent("workspace.recentFiles", path);
        ActivateDocument(doc);
    }

    private void ActivateDocument(TabDocument doc)
    {
        if (_activeDoc == doc) { UpdateEditorVisibility(); return; }
        CommitEditorText();
        foreach (var d in OpenDocuments) d.IsActive = ReferenceEquals(d, doc);
        _activeDoc = doc;
        GitFollowActiveFile();
        if (doc.ViewerKind != null)
        {
            ShowViewer(doc);
            UpdateBreadcrumbs();
            UpdateEditorVisibility();
            StatusText.Text = doc.Name;
            Title = $"{doc.Name} - HIDE";
            return;
        }
        if (doc.IsDualarityTab)
        {
            ShowDualarityView();
            UpdateBreadcrumbs();
            UpdateEditorVisibility();
            StatusText.Text = "Dualarity Check";
            Title = "Dualarity Check - HIDE";
            return;
        }
        _suppressEditorEvents = true;
        _editor!.Text = doc.Content;
        _editor.SetLanguage(_appliedLanguage = LanguageFor(doc));
        _suppressEditorEvents = false;
        UpdateEditorVisibility();
        UpdateStatusForActive();
        UpdateBreadcrumbs();
        ScheduleMinimapRender();
        _ = FallBackToPlainEditorIfNeededAsync();
        Title = $"{doc.Name} - HIDE";
    }

    private void CommitEditorText()
    {
        if (_activeDoc != null && _editor != null) _activeDoc.Content = _editor.Text;
    }

    private void OnEditorTextChanged()
    {
        if (_suppressEditorEvents || _activeDoc == null || _editor == null) return;
        _activeDoc.Content = _editor.Text;
        TrackEditLocation();
        ScheduleAutoSave();
        MacroOnTextChanged();
        bool dirty = !string.Equals(_activeDoc.Content, _activeDoc.SavedContent, StringComparison.Ordinal);
        _activeDoc.IsDirty = dirty;
        if (dirty) _activeDoc.IsPreview = false;
        MirrorToSplit();
        OnLspTextChanged();
        OnCompletionTextChanged();
        if (string.IsNullOrEmpty(_activeDoc.FilePath)) ScheduleUntitledLanguageCheck();
    }

    private int _appliedLanguage;
    private Avalonia.Threading.DispatcherTimer? _untitledLangTimer;

    /// <summary>The highlighting language of a document: from its file name, or for an untitled tab from its content.</summary>
    private static int LanguageFor(TabDocument doc) => string.IsNullOrEmpty(doc.FilePath)
        ? HIDE.Services.LanguageService.DetectLanguageFromContent(doc.Content)
        : HIDE.Services.LanguageService.DetectLanguage(doc.FilePath);

    /// <summary>
    /// An untitled tab is re-checked 400 ms after typing or pasting stops (not on every keystroke), and its highlighting
    /// switches as soon as the content says what language it is, without saving the file first.
    /// </summary>
    private void ScheduleUntitledLanguageCheck()
    {
        _untitledLangTimer ??= new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _untitledLangTimer.Tick -= OnUntitledLanguageTimer;
        _untitledLangTimer.Tick += OnUntitledLanguageTimer;
        _untitledLangTimer.Stop();
        _untitledLangTimer.Start();
    }

    private async void OnUntitledLanguageTimer(object? s, EventArgs e)
    {
        _untitledLangTimer!.Stop();
        var doc = _activeDoc;
        if (doc == null || _editor == null || !string.IsNullOrEmpty(doc.FilePath)) return;
        // Scoring the text takes tens of milliseconds (hundreds on a small ARM board): do it off the UI thread and use
        // the answer only if the user is still on the same, unchanged tab.
        string text = doc.Content;
        int lang = await System.Threading.Tasks.Task.Run(() => HIDE.Services.LanguageService.DetectLanguageFromContent(text));
        if (!ReferenceEquals(doc, _activeDoc) || !ReferenceEquals(text, doc.Content) || _editor == null || lang == _appliedLanguage) return;
        _appliedLanguage = lang;
        _editor.SetLanguage(lang);
        if (_editor2 != null && ReferenceEquals(_splitDoc, doc)) _editor2.SetLanguage(lang);
    }

    private void UpdateEditorVisibility()
    {
        var ws = EditorWorkspacePart;
        bool any = OpenDocuments.Count > 0;
        ws.WelcomeScreen.IsVisible = !any;
        ws.EditorContainer.IsVisible = any;
        bool dual = _activeDoc?.IsDualarityTab == true;
        bool viewer = _activeDoc?.ViewerKind != null;
        ws.CodeEditor.IsVisible = !dual && !viewer;
        ws.ViewerHostContainer.IsVisible = viewer;
        if (!viewer) PauseVideos();
        ws.DualarityTabContainer.IsVisible = dual;
        StatusRightPanel.IsVisible = any;
    }

    private void UpdateStatusForActive()
    {
        StatusText.Text = _activeDoc == null ? "Ready" : string.IsNullOrEmpty(_activeDoc.FilePath) ? _activeDoc.Name : Path.GetFileName(_activeDoc.FilePath);
    }

    public bool SaveDocument(TabDocument doc)
    {
        if (doc.ViewerKind != null) return SaveViewerDoc(doc);
        try
        {
            if (ReferenceEquals(doc, _activeDoc)) CommitEditorText();
            File.WriteAllText(doc.FilePath, doc.Content, new UTF8Encoding(false));
            doc.SavedContent = doc.Content;
            WorkspaceSymbolIndex.Instance.NotifyFileChanged(doc.FilePath);
            doc.IsDirty = false;
            doc.IsPreview = false;   // Ctrl+S keeps the file: the italic preview tab becomes a normal tab and the next file opens in a new one
            if (string.Equals(doc.FilePath, HIDE.Services.SettingsService.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                HIDE.Services.SettingsService.Reload();
                ApplyEditorAppearance();
            }
            RefreshGitStatus();
            return true;
        }
        catch (Exception ex) { StatusText.Text = "Save failed: " + ex.Message; return false; }
    }

    private async void SaveActive()
    {
        var doc = SaveTarget();
        if (doc == null || doc.IsDualarityTab || (doc.ViewerKind != null && doc.ViewerKind != "docx")) return;
        if (string.IsNullOrEmpty(doc.FilePath) && doc.ViewerKind == null) { await SaveAsDocumentAsync(doc); return; }   // untitled: ask for a name
        if (ReferenceEquals(doc, _activeDoc)) await FormatBeforeSaveAsync();   // formatting goes through the left pane's language-server session
        if (OpenDocuments.Contains(doc)) SaveDocument(doc);
    }
    private async void SaveAll() { foreach (var d in OpenDocuments.Where(d => d.IsDirty).ToList()) await SaveDocumentAsync(d); }

    public async Task<bool> CloseDocumentAsync(TabDocument doc)
    {
        if (doc.IsDirty)
        {
            var choice = await AskSaveAsync(doc.Name);
            if (choice == SaveChoice.Cancel) return false;
            if (choice == SaveChoice.Save && !await SaveDocumentAsync(doc)) return false;
        }

        int index = OpenDocuments.IndexOf(doc);
        if (!string.IsNullOrEmpty(doc.FilePath)) _recentlyClosed.Push(doc.FilePath);
        OpenDocuments.Remove(doc);
        DisposeViewer(doc);
        OnDocumentClosedForSplit(doc);
        if (ReferenceEquals(_activeDoc, doc))
        {
            _activeDoc = null;
            var next = OpenDocuments.Count == 0 ? null : OpenDocuments[Math.Clamp(index, 0, OpenDocuments.Count - 1)];
            if (next != null) ActivateDocument(next);
            else { _suppressEditorEvents = true; _editor!.Text = ""; _suppressEditorEvents = false; UpdateStatusForActive(); }
        }
        UpdateEditorVisibility();
        return true;
    }

    public async Task<bool> CloseAllDocumentsAsync()
    {
        foreach (var d in OpenDocuments.ToList())
            if (!await CloseDocumentAsync(d)) return false;
        return true;
    }

    private enum SaveChoice { Save, Discard, Cancel }

    private async Task<SaveChoice> AskSaveAsync(string name)
    {
        var result = SaveChoice.Cancel;
        var dlg = new Window
        {
            Title = "HIDE", Width = 420, Height = 150, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = HIDE.Services.Theme.Brush("#1F1F1F"),
        };
        Button Make(string text, SaveChoice c, string classes)
        {
            var b = new Button { Content = text, MinWidth = 84 };
            foreach (var cls in classes.Split(' ')) b.Classes.Add(cls);
            b.Click += (_, _) => { result = c; dlg.Close(); };
            return b;
        }
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 18,
            Children =
            {
                new TextBlock { Text = $"Do you want to save the changes you made to {name}?", Foreground = HIDE.Services.Theme.Brush("#FFFFFF"), TextWrapping = TextWrapping.Wrap },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { Make("Save", SaveChoice.Save, "primary"), Make("Don't Save", SaveChoice.Discard, "inactive"), Make("Cancel", SaveChoice.Cancel, "inactive") }
                }
            }
        };
        await dlg.ShowDialog(this);
        return result;
    }

    private void AttachEditor(Editor.IEditorSurface surface)
    {
        if (_editor != null) { _editor.TextChanged -= OnEditorTextChanged; _editor.CaretMoved -= OnEditorCaretMoved; }
        _editor = surface;
        _editor.TextChanged += OnEditorTextChanged;
        _editor.CaretMoved += OnEditorCaretMoved;
        if (surface is Editor.NativeEditorHost native) { native.KeyFilter += OnNativeEditorKey; native.ContextMenuRequested += p => ShowEditorMenu(native, p); }
        _primarySlot.Child = (Control)surface;
        WireMinimap(surface);
        ApplyEditorAppearance();
    }

    /// <summary>Routes app shortcuts (Ctrl+S, Ctrl+P, …) that the native editor window would otherwise swallow.</summary>
    private bool OnNativeEditorKey(int vk, bool shift, bool ctrl, bool alt)
    {
        if (!ctrl && !alt && HandleCompletionKey(vk)) return true;
        if (HandleEditorTyping(vk, shift, ctrl, alt)) return true;
        if (ctrl && !shift && !alt && vk == 0x20) { TriggerCompletion(null); return true; }   // Ctrl+Space
        Key? key = vk switch
        {
            >= 0x41 and <= 0x5A => (Key)((int)Key.A + (vk - 0x41)),
            >= 0x30 and <= 0x39 => (Key)((int)Key.D0 + (vk - 0x30)),
            >= 0x70 and <= 0x87 => (Key)((int)Key.F1 + (vk - 0x70)),
            0x60 => Key.NumPad0,
            0x1B => Key.Escape, 0x20 => Key.Space,
            0x25 => Key.Left, 0x26 => Key.Up, 0x27 => Key.Right, 0x28 => Key.Down,
            0xBB => Key.OemPlus, 0xBD => Key.OemMinus, 0xBC => Key.OemComma, 0xBE => Key.OemPeriod, 0xBF => Key.OemQuestion,
            0xBA => Key.OemSemicolon, 0xDE => Key.OemQuotes, 0xDB => Key.OemOpenBrackets, 0xDD => Key.OemCloseBrackets,
            0xDC => Key.OemPipe, 0xC0 => Key.OemTilde,
            _ => null,
        };
        if (key == null) return false;
        var mods = (ctrl ? KeyModifiers.Control : 0) | (shift ? KeyModifiers.Shift : 0) | (alt ? KeyModifiers.Alt : 0);
        if (HandleKeyStep(new HIDE.Services.KeyStep(key.Value, mods))) return true;
        foreach (var kb in KeyBindings)
        {
            if (kb.Gesture is { } g && g.Key == key && g.KeyModifiers == mods && kb.Command?.CanExecute(null) == true)
            {
                kb.Command.Execute(null);
                return true;
            }
        }
        return false;
    }

    private void OnEditorCaretMoved(int line, int col) { StatusCaretText.Text = $"Ln {line + 1}, Col {col + 1}"; TrackCaretForHistory(line, col); MacroOnCaretMoved(line, col); }

    /// <summary>If the native engine could not load (missing/incompatible DLL), swap in the managed editor so editing still works.</summary>
    private async Task FallBackToPlainEditorIfNeededAsync()
    {
        await Task.Delay(800);
        if (_editor is Editor.NativeEditorHost { IsNative: false, LoadError: not null })
        {
            var text = _editor!.Text;
            AttachEditor(new Editor.PlainEditorSurface { Text = text });
            StatusText.Text = "Native editor unavailable — using the basic editor.";
        }
    }
    /// <summary>Minimal ICommand so KeyBindings can call plain actions.</summary>
    private sealed class RelayAction : System.Windows.Input.ICommand
    {
        private readonly Action _run;
        public RelayAction(Action run) => _run = run;
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => _run();
    }
}
