using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace HIDE.Views;

/// <summary>
/// Side panel and bottom panel layout (ported from IDEWindow.Sidebar.Toggle / Splitters / PanelMove):
/// minimum widths, a right panel whose minimum follows its toolbar, animated show / hide, dragging a splitter (a panel snaps shut when it
/// is dragged below half its minimum and opens again when dragged back), keeping everything inside a shrinking window, and moving the
/// bottom panel to the right. Voltrix mode does not exist in this build, so only the normal layout is handled.
/// </summary>
public partial class IDEWindow
{
    // Column / row layout of MainContentGrid: 0 activity bar | 1 left panel | 2 splitter | 3 workspace | 4 splitter | 5 right panel | 6 activity bar.
    private const double LeftMinWidth = 200, RightBaseMinWidth = 260, WorkspaceMinWidth = 430, ActivityBarWidth = 32, SplitterThickness = 4;
    private const int AnimationMs = 150;
    private const double VoltrixTaskWidth = 200, VoltrixAssistantMinWidth = 380, VoltrixExplorerMinWidth = 260;

    // Voltrix mode swaps the two sidebars: Assistant docks in the left column (next to the wider task panel) and the Explorer in the right one.
    private bool _isVoltrixActive;
    private double _lastVoltrixAssistantWidth, _lastVoltrixExplorerWidth;
    private bool _voltrixTransitioning;

    // The activity bars are fixed-width icon strips.
    private double LeftActivityW => _isVoltrixActive ? VoltrixTaskWidth : ActivityBarWidth;
    private double RightActivityW => _isVoltrixActive ? 0 : ActivityBarWidth;
    /// <summary>Smallest width of the left column: 200 for the Explorer, or Assistant's toolbar width (at least 380) in Voltrix mode.</summary>
    private double LeftMin => _isVoltrixActive ? Math.Max(VoltrixAssistantMinWidth, GetAdaptiveMinRightSidebarWidth()) : LeftMinWidth;
    /// <summary>Smallest width of the right column: Assistant's toolbar width, or the Explorer's 260 in Voltrix mode.</summary>
    private double RightMin => _isVoltrixActive ? VoltrixExplorerMinWidth : GetAdaptiveMinRightSidebarWidth();
    /// <summary>The column Assistant currently lives in.</summary>
    private ColumnDefinition AssistantCol => _isVoltrixActive ? LeftCol : RightCol;
    private void RememberLeftWidth(double w) { if (_isVoltrixActive) _lastVoltrixAssistantWidth = w; else _lastSidebarWidth = w; }
    private void RememberRightWidth(double w) { if (_isVoltrixActive) _lastVoltrixExplorerWidth = w; else _lastRightSidebarWidth = w; }

    private double _lastSidebarWidth = 260, _lastRightSidebarWidth = 335, _lastTerminalHeight = 300, _lastAdaptiveSidebarWidth;
    private bool _leftHidden, _rightHidden, _panelHidden, _panelOnRight;
    private bool _draggingSplitter;

    private ColumnDefinition LeftCol => MainContentGrid.ColumnDefinitions[1];
    private ColumnDefinition LeftSplitCol => MainContentGrid.ColumnDefinitions[2];
    private ColumnDefinition RightSplitCol => MainContentGrid.ColumnDefinitions[4];
    private ColumnDefinition RightCol => MainContentGrid.ColumnDefinitions[5];

    private void InitSidebarLayout()
    {
        LeftCol.MinWidth = LeftMinWidth;
        RightCol.MinWidth = RightBaseMinWidth;

        LeftSidebarSplitter.Dragged += OnLeftSplitterDragged;
        RightSidebarSplitter.Dragged += OnRightSplitterDragged;
        TerminalSplitter.Dragged += OnTerminalSplitterDragged;
        foreach (var s in new[] { LeftSidebarSplitter, RightSidebarSplitter, TerminalSplitter })
            s.DragCompleted += (_, _) => FinishSplitterDrag();

        // The right panel's minimum width follows what its toolbar needs, so re-measure whenever that changes.
        var r = RightSidebarPart;
        foreach (Control c in new Control[] { r.AIAddContextToggleBtn, r.AIModelToggleBtn, r.AIApprovalToggleBtn, r.AIEffortToggleBtn, r.AIThinkingToggleBtn, r.AIContextToggle, r.AISendBtn })
            c.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) ScheduleAdaptiveUpdate(); };
        r.AIModelSelectedText.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) ScheduleAdaptiveUpdate(); };

        MainContentGrid.SizeChanged += (_, _) => FitSidebarsToWindow();
        var bp = BottomPanelPart;
        bp.TerminalContentGrid.SizeChanged += (_, _) => UpdateBottomPanelResponsive();
        bp.HambItemProblems.Click += (_, _) => ShowBottomTab(bp.ProblemsGrid);
        bp.HambItemOutput.Click += (_, _) => ShowBottomTab(bp.OutputGrid);
        bp.HambItemDebugConsole.Click += (_, _) => ShowBottomTab(bp.DebugConsoleGrid);
        bp.HambItemTerminal.Click += (_, _) => ShowBottomTab(bp.TerminalMainGrid);
        Opened += (_, _) => { UpdateAdaptiveRightSidebarWidth(); FitSidebarsToWindow(); };

        AddCommand("Move Panel to Right", "View", () => MovePanel(true));
        AddCommand("Move Panel to Bottom", "View", () => MovePanel(false));
    }

    private void AddCommand(string title, string category, Action run) => _commands.Add(new Cmd(title, category, run));

    /// <summary>The layout toggles show an outline icon when their area is hidden and a filled one when it is shown (first child = off, second = on).</summary>
    private void SetToggleState(Button b, bool on)
    {
        b.Tag = on ? "Active" : null;
        if (b.Content is Panel p && p.Children.Count >= 2) { p.Children[0].IsVisible = !on; p.Children[1].IsVisible = on; }
    }

    /// <summary>Puts the three title-bar toggles in step with what is actually shown (the icons start as outlines).</summary>
    private void SyncLayoutToggles()
    {
        SetToggleState(TitleBarPart.SidebarToggleBtn, !_leftHidden);
        SetToggleState(TitleBarPart.TerminalToggleBtn, !_panelHidden);
        SetToggleState(TitleBarPart.RightSidebarToggleBtn, !_rightHidden);
    }

    // ---- animation --------------------------------------------------------------

    private sealed class AnimState { public bool Cancelled; }
    private readonly Dictionary<object, AnimState> _animations = new();

    /// <summary>
    /// Eases a value from → to over <paramref name="ms"/> (cubic ease-out). Starting a new animation on the same key cancels the old one.
    /// Steps run from the window's animation-frame callback, so each one lines up with a real screen refresh (a timer drifts against it,
    /// and the uneven frame spacing looks like lag).
    /// </summary>
    private void Animate(object key, double from, double to, Action<double> apply, Action? done = null, int ms = AnimationMs, int delayMs = 0)
    {
        if (_animations.Remove(key, out var old)) old.Cancelled = true;
        if (delayMs <= 0 && (ms <= 0 || Math.Abs(from - to) < 0.5)) { apply(to); done?.Invoke(); return; }

        var state = new AnimState();
        _animations[key] = state;
        var clock = Stopwatch.StartNew();
        void Frame(TimeSpan _)
        {
            if (state.Cancelled) return;
            double elapsed = clock.Elapsed.TotalMilliseconds - delayMs;
            if (elapsed < 0) { RequestAnimationFrame(Frame); return; }
            double t = ms <= 0 ? 1 : Math.Min(1, elapsed / ms);
            apply(from + (to - from) * (1 - Math.Pow(1 - t, 3)));
            if (t < 1) { RequestAnimationFrame(Frame); return; }
            if (_animations.TryGetValue(key, out var current) && ReferenceEquals(current, state)) _animations.Remove(key);
            done?.Invoke();
        }
        RequestAnimationFrame(Frame);
    }

    private void CancelAnimations(string prefix)
    {
        foreach (var k in _animations.Keys.Where(k => k is string str && str.StartsWith(prefix)).ToList())
        {
            _animations[k].Cancelled = true;
            _animations.Remove(k);
        }
    }

    // ---- limits -----------------------------------------------------------------

    private double TotalWidth => MainContentGrid.Bounds.Width > 0 ? MainContentGrid.Bounds.Width : Bounds.Width;

    private double MaxLeftWidth() =>
        Math.Max(LeftMin, TotalWidth - LeftActivityW - RightActivityW - (_rightHidden ? 0 : RightCol.Width.Value) - 2 * SplitterThickness - WorkspaceMinWidth);

    private double MaxRightWidth() =>
        Math.Max(RightMin, TotalWidth - LeftActivityW - RightActivityW - (_leftHidden ? 0 : LeftCol.Width.Value) - 2 * SplitterThickness - WorkspaceMinWidth);

    private double _toolbarChrome = 69;      // panel width minus toolbar width: borders, card margin / border / padding

    /// <summary>How wide the right (Assistant) panel must be for its toolbar to fit exactly: the real desired width of the visible toolbar
    /// buttons (the flexible spacer column is left out) plus the fixed space around the toolbar.</summary>
    public double GetAdaptiveMinRightSidebarWidth()
    {
        try
        {
            var r = RightSidebarPart;
            var grid = r.AIToolbarGrid;
            double need = 0;
            foreach (var child in grid.Children)
            {
                if (child is not Control c || !c.IsVisible || Grid.GetColumn(c) == 6) continue;    // column 6 is the spacer
                c.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                need += c.DesiredSize.Width;
            }
            var host = AssistantCol;
            if ((_isVoltrixActive || !_rightHidden) && host.ActualWidth > 0 && grid.Bounds.Width > 0 && _animations.Count == 0 && !_voltrixTransitioning)
                _toolbarChrome = host.ActualWidth - grid.Bounds.Width;
            return Math.Ceiling(Math.Max(RightBaseMinWidth, need + _toolbarChrome + 2));
        }
        catch { return 280; }
    }

    private bool _adaptivePending;
    private void ScheduleAdaptiveUpdate()
    {
        if (_adaptivePending) return;
        _adaptivePending = true;
        Dispatcher.UIThread.Post(() => { _adaptivePending = false; UpdateAdaptiveRightSidebarWidth(); }, DispatcherPriority.Loaded);
    }

    /// <summary>Sets the right panel's minimum from its toolbar. The panel follows the minimum while it is at (or below) the width the
    /// last measurement gave; a width the user dragged wider is respected and only the new floor is enforced.</summary>
    public void UpdateAdaptiveRightSidebarWidth()
    {
        if (_voltrixTransitioning) return;
        if (_isVoltrixActive)
        {
            // Assistant is docked left; its column follows the toolbar (never below 380). The Explorer on the right only keeps its floor.
            double minS = LeftMin;
            LeftCol.MinWidth = minS;
            double cur = LeftCol.ActualWidth > 0 ? LeftCol.ActualWidth : _lastVoltrixAssistantWidth;
            double tgt = cur <= _lastAdaptiveSidebarWidth + 0.5 ? minS : Math.Max(cur, minS);
            tgt = Math.Min(tgt, MaxLeftWidth());
            LeftCol.Width = new GridLength(tgt);
            _lastVoltrixAssistantWidth = tgt;
            _lastAdaptiveSidebarWidth = minS;
            RightCol.MinWidth = VoltrixExplorerMinWidth;
            return;
        }
        if (_rightHidden) return;
        double minW = GetAdaptiveMinRightSidebarWidth();
        RightCol.MinWidth = minW;
        double current = RightCol.ActualWidth > 0 ? RightCol.ActualWidth : _lastRightSidebarWidth;
        double target = current <= _lastAdaptiveSidebarWidth + 0.5 ? minW : Math.Max(current, minW);
        target = Math.Min(target, MaxRightWidth());
        RightCol.Width = new GridLength(target);
        _lastRightSidebarWidth = target;
        _lastAdaptiveSidebarWidth = minW;
    }

    /// <summary>When the window gets smaller, shrinks the right panel and then the left one toward their minimums so the workspace keeps its minimum.</summary>
    private void FitSidebarsToWindow()
    {
        if (_draggingSplitter || _animations.Count > 0 || _voltrixTransitioning) return;
        double available = TotalWidth - LeftActivityW - RightActivityW - 2 * SplitterThickness - WorkspaceMinWidth;
        double left = _leftHidden ? 0 : LeftCol.Width.Value, right = _rightHidden ? 0 : RightCol.Width.Value;
        double over = left + right - available;
        if (over <= 0) return;
        if (!_rightHidden)
        {
            double give = Math.Min(over, right - RightMin);
            if (give > 0) { RightCol.Width = new GridLength(right - give); RememberRightWidth(right - give); over -= give; }
        }
        if (over > 0 && !_leftHidden)
        {
            double give = Math.Min(over, left - LeftMin);
            if (give > 0) { LeftCol.Width = new GridLength(left - give); RememberLeftWidth(left - give); over -= give; }
        }
        if (over > 0.5) GrowWindowBy(over);
    }

    /// <summary>
    /// Both panels are already at their minimum and the columns still don't fit: widen the
    /// window instead of letting the right edge be cropped, keeping it on its screen (sliding it left if needed).
    /// </summary>
    private void GrowWindowBy(double over)
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (WindowState != WindowState.Normal || screen == null) return;
        double scale = screen.Scaling;
        var area = screen.WorkingArea;                                   // physical pixels
        double maxW = area.Width / scale;
        double want = Math.Ceiling(Bounds.Width + over);
        if (want > maxW) want = Math.Min(want, maxW);
        if (want <= Bounds.Width + 0.5) return;
        Width = want;
        int right = Position.X + (int)Math.Ceiling(want * scale);
        if (right > area.Right) Position = new PixelPoint(Math.Max(area.X, area.Right - (int)Math.Ceiling(want * scale)), Position.Y);
    }

    // ---- left sidebar -----------------------------------------------------------

    private void ToggleLeftSidebar() => SetLeftSidebar(_leftHidden, animate: true);
    private void EnsureLeftVisible() { if (_leftHidden) SetLeftSidebar(true, animate: true); }

    /// <param name="keepSplitter">true while the user is dragging: the splitter must stay alive so the drag can continue.</param>
    private void SetLeftSidebar(bool show, bool animate, bool keepSplitter = false)
    {
        if (_isVoltrixActive || show != _leftHidden) return;    // already in that state (the sidebars cannot be hidden in Voltrix mode)
        var box = LeftSidebarPart.SidebarContainer;
        if (!show)
        {
            double w = LeftCol.ActualWidth > 50 ? LeftCol.ActualWidth : LeftCol.Width.Value;
            if (w > 50) _lastSidebarWidth = w;
            _leftHidden = true;
            SetToggleState(TitleBarPart.SidebarToggleBtn, false);
            box.Width = _lastSidebarWidth; box.HorizontalAlignment = HorizontalAlignment.Left;      // clip instead of squeezing the content
            LeftCol.MinWidth = 0;
            Animate("left", w, 0, v => LeftCol.Width = new GridLength(v), () =>
            {
                box.IsVisible = false; box.ClearValue(WidthProperty); box.ClearValue(HorizontalAlignmentProperty);
                if (!keepSplitter) { LeftSplitCol.Width = new GridLength(0); LeftSidebarSplitter.IsVisible = false; }
            }, animate ? AnimationMs : 0);
        }
        else
        {
            _leftHidden = false;
            SetToggleState(TitleBarPart.SidebarToggleBtn, true);
            double target = Math.Clamp(Math.Max(_lastSidebarWidth, LeftMinWidth), LeftMinWidth, MaxLeftWidth());
            box.IsVisible = true; box.Width = target; box.HorizontalAlignment = HorizontalAlignment.Left;
            LeftSplitCol.Width = new GridLength(SplitterThickness); LeftSidebarSplitter.IsVisible = true;
            LeftCol.MinWidth = LeftMinWidth;
            Animate("left", LeftCol.Width.Value, target, v => LeftCol.Width = new GridLength(v), () =>
            {
                box.ClearValue(WidthProperty); box.ClearValue(HorizontalAlignmentProperty);
                _lastSidebarWidth = target;
            }, animate ? AnimationMs : 0);
        }
    }

    private void OnLeftSplitterDragged(double dx, double dy, Point pointer)
    {
        _draggingSplitter = true;
        // Dragged left of half the minimum: snap the panel shut. Dragged back past that point: open it again.
        // (In Voltrix mode the columns hold Assistant and the Explorer and cannot be snapped shut: the drag just stays within the limits.)
        if (!_isVoltrixActive && pointer.X < LeftActivityW + LeftMin / 2) { SetLeftSidebar(false, animate: false, keepSplitter: true); LeftCol.Width = new GridLength(0); return; }
        if (_leftHidden) { SetLeftSidebar(true, animate: false); LeftCol.Width = new GridLength(Math.Max(_lastSidebarWidth, LeftMin)); return; }
        double current = LeftCol.ActualWidth > 0 ? LeftCol.ActualWidth : (_isVoltrixActive ? _lastVoltrixAssistantWidth : _lastSidebarWidth);
        double width = Math.Clamp(current + dx, LeftMin, MaxLeftWidth());
        LeftCol.Width = new GridLength(width);
        RememberLeftWidth(width);
    }

    // ---- right sidebar ----------------------------------------------------------

    private void ToggleRightSidebar() => SetRightSidebar(_rightHidden, animate: true);

    private void SetRightSidebar(bool show, bool animate, bool keepSplitter = false)
    {
        if (_isVoltrixActive || show != _rightHidden) return;
        var box = RightSidebarPart.RightSidebarContainer;
        if (!show)
        {
            double w = RightCol.ActualWidth > 50 ? RightCol.ActualWidth : RightCol.Width.Value;
            if (w > 50) _lastRightSidebarWidth = w;
            _rightHidden = true;
            SetToggleState(TitleBarPart.RightSidebarToggleBtn, false);
            box.Width = _lastRightSidebarWidth; box.HorizontalAlignment = HorizontalAlignment.Right;
            RightCol.MinWidth = 0;
            Animate("right", w, 0, v => RightCol.Width = new GridLength(v), () =>
            {
                box.IsVisible = false; box.ClearValue(WidthProperty); box.ClearValue(HorizontalAlignmentProperty);
                if (!keepSplitter) { RightSplitCol.Width = new GridLength(0); RightSidebarSplitter.IsVisible = false; }
            }, animate ? AnimationMs : 0);
        }
        else
        {
            _rightHidden = false;
            SetToggleState(TitleBarPart.RightSidebarToggleBtn, true);
            double min = GetAdaptiveMinRightSidebarWidth();
            double target = Math.Clamp(Math.Max(_lastRightSidebarWidth, min), min, MaxRightWidth());
            box.IsVisible = true; box.Width = target; box.HorizontalAlignment = HorizontalAlignment.Right;
            RightSplitCol.Width = new GridLength(SplitterThickness); RightSidebarSplitter.IsVisible = true;
            RightCol.MinWidth = min;
            Animate("right", RightCol.Width.Value, target, v => RightCol.Width = new GridLength(v), () =>
            {
                box.ClearValue(WidthProperty); box.ClearValue(HorizontalAlignmentProperty);
                _lastRightSidebarWidth = target;
                UpdateAdaptiveRightSidebarWidth();
            }, animate ? AnimationMs : 0);
        }
    }

    private void OnRightSplitterDragged(double dx, double dy, Point pointer)
    {
        _draggingSplitter = true;
        double min = RightMin;
        if (!_isVoltrixActive && Bounds.Width - pointer.X < RightActivityW + min / 2) { SetRightSidebar(false, animate: false, keepSplitter: true); RightCol.Width = new GridLength(0); return; }
        if (_rightHidden) { SetRightSidebar(true, animate: false); RightCol.Width = new GridLength(Math.Max(_lastRightSidebarWidth, min)); return; }
        double current = RightCol.ActualWidth > 0 ? RightCol.ActualWidth : (_isVoltrixActive ? _lastVoltrixExplorerWidth : _lastRightSidebarWidth);
        double width = Math.Clamp(current - dx, min, MaxRightWidth());
        RightCol.Width = new GridLength(width);
        RememberRightWidth(width);
    }

    // ---- bottom panel -----------------------------------------------------------

    private RowDefinition PanelRow => WorkspaceGrid.RowDefinitions[2];
    private ColumnDefinition PanelCol => WorkspaceGrid.ColumnDefinitions[2];

    private void TogglePanel() { if (!_isVoltrixActive) SetPanel(_panelHidden, animate: true); }
    private void EnsurePanelVisible() { if (!_isVoltrixActive && _panelHidden) SetPanel(true, animate: true); }

    private void SetPanel(bool show, bool animate, bool keepSplitter = false)
    {
        if (show != _panelHidden) return;
        var box = BottomPanelPart;
        var rows = WorkspaceGrid.RowDefinitions;
        var cols = WorkspaceGrid.ColumnDefinitions;
        if (!show)
        {
            double size = _panelOnRight ? PanelCol.ActualWidth : PanelRow.ActualHeight;
            if (size > 50) _lastTerminalHeight = size;
            _panelHidden = true;
            SetToggleState(TitleBarPart.TerminalToggleBtn, false);
            if (_panelOnRight) { box.Width = _lastTerminalHeight; box.HorizontalAlignment = HorizontalAlignment.Right; }
            else { box.Height = _lastTerminalHeight; box.VerticalAlignment = VerticalAlignment.Bottom; }
            Animate("panel", size, 0, v => { if (_panelOnRight) PanelCol.Width = new GridLength(v); else PanelRow.Height = new GridLength(v); }, () =>
            {
                box.IsVisible = false; box.ClearValue(WidthProperty); box.ClearValue(HeightProperty);
                box.ClearValue(HorizontalAlignmentProperty); box.ClearValue(VerticalAlignmentProperty);
                if (!keepSplitter) { TerminalSplitter.IsVisible = false; rows[1].MaxHeight = 0; if (_panelOnRight) cols[1].MaxWidth = 0; }
            }, animate ? AnimationMs : 0);
        }
        else
        {
            _panelHidden = false;
            SetToggleState(TitleBarPart.TerminalToggleBtn, true);
            box.IsVisible = true; TerminalSplitter.IsVisible = true;
            if (_panelOnRight) { cols[1].MaxWidth = double.PositiveInfinity; box.Width = _lastTerminalHeight; box.HorizontalAlignment = HorizontalAlignment.Right; }
            else { rows[1].MaxHeight = double.PositiveInfinity; box.Height = _lastTerminalHeight; box.VerticalAlignment = VerticalAlignment.Bottom; }
            double from = _panelOnRight ? PanelCol.Width.Value : PanelRow.Height.Value;
            Animate("panel", from, _lastTerminalHeight, v => { if (_panelOnRight) PanelCol.Width = new GridLength(v); else PanelRow.Height = new GridLength(v); }, () =>
            {
                box.ClearValue(WidthProperty); box.ClearValue(HeightProperty);
                box.ClearValue(HorizontalAlignmentProperty); box.ClearValue(VerticalAlignmentProperty);
            }, animate ? AnimationMs : 0);
        }
    }

    private void OnTerminalSplitterDragged(double dx, double dy, Point pointer)
    {
        _draggingSplitter = true;
        if (_panelOnRight)
        {
            double current = PanelCol.ActualWidth > 0 ? PanelCol.ActualWidth : _lastTerminalHeight;
            double width = current - dx;
            if (width < 80) { SetPanel(false, animate: false, keepSplitter: true); PanelCol.Width = new GridLength(0); return; }
            if (_panelHidden) { SetPanel(true, animate: false); PanelCol.Width = new GridLength(Math.Max(_lastTerminalHeight, 100)); return; }
            width = Math.Clamp(width, 100, Math.Max(100, Bounds.Width - 250));
            PanelCol.Width = new GridLength(width); _lastTerminalHeight = width;
        }
        else
        {
            double current = PanelRow.ActualHeight > 0 ? PanelRow.ActualHeight : _lastTerminalHeight;
            double height = current - dy;
            if (height < 50) { SetPanel(false, animate: false, keepSplitter: true); PanelRow.Height = new GridLength(0); return; }
            if (_panelHidden) { SetPanel(true, animate: false); PanelRow.Height = new GridLength(Math.Max(_lastTerminalHeight, 80)); return; }
            height = Math.Clamp(height, 80, Math.Max(80, Bounds.Height - 150));
            PanelRow.Height = new GridLength(height); _lastTerminalHeight = height;
        }
    }

    /// <summary>Puts the panel beside the editor (right) or under it (bottom), keeping its size.</summary>
    private void MovePanel(bool toRight)
    {
        if (toRight == _panelOnRight) return;
        var rows = WorkspaceGrid.RowDefinitions;
        var cols = WorkspaceGrid.ColumnDefinitions;
        _panelOnRight = toRight;
        double size = toRight ? Math.Max(_lastTerminalHeight, 420) : Math.Max(_lastTerminalHeight, 120);
        _lastTerminalHeight = size;
        BottomPanelPart.ClearValue(WidthProperty); BottomPanelPart.ClearValue(HeightProperty);
        if (toRight)
        {
            rows[2].Height = new GridLength(0); rows[1].MaxHeight = 0;
            cols[1].MaxWidth = _panelHidden ? 0 : double.PositiveInfinity;
            cols[2].Width = new GridLength(_panelHidden ? 0 : size);
            Grid.SetRow(BottomPanelPart, 0); Grid.SetColumn(BottomPanelPart, 2);
            Grid.SetRow(TerminalSplitter, 0); Grid.SetColumn(TerminalSplitter, 1);
            TerminalSplitter.Width = SplitterThickness; TerminalSplitter.Height = double.NaN;
            TerminalSplitter.ResizeDirection = GridResizeDirection.Columns;
            TerminalSplitter.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.SizeWestEast);
        }
        else
        {
            cols[2].Width = new GridLength(0); cols[1].MaxWidth = 0;
            rows[1].MaxHeight = _panelHidden ? 0 : double.PositiveInfinity;
            rows[2].Height = new GridLength(_panelHidden ? 0 : size);
            Grid.SetRow(BottomPanelPart, 2); Grid.SetColumn(BottomPanelPart, 0);
            Grid.SetRow(TerminalSplitter, 1); Grid.SetColumn(TerminalSplitter, 0);
            TerminalSplitter.Width = double.NaN; TerminalSplitter.Height = SplitterThickness;
            TerminalSplitter.ResizeDirection = GridResizeDirection.Rows;
            TerminalSplitter.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.SizeNorthSouth);
        }
        StatusText.Text = toRight ? "Panel moved to the right." : "Panel moved to the bottom.";
    }

    /// <summary>Folds the panel's tabs into the hamburger menu as the panel gets narrower; the active tab always stays visible.</summary>
    private void UpdateBottomPanelResponsive()
    {
        var b = BottomPanelPart;
        double width = b.TerminalContentGrid.Bounds.Width;
        if (width <= 0) return;
        double actions = b.TerminalActionControls.Bounds.Width > 0 ? b.TerminalActionControls.Bounds.Width + 40 : 360;
        double room = width - actions;

        bool aP = b.ProblemsGrid.IsVisible, aO = b.OutputGrid.IsVisible, aD = b.DebugConsoleGrid.IsVisible, aT = b.TerminalMainGrid.IsVisible;
        bool p = aP, o = aO, d = aD, t = aT;
        if (room >= 340) { p = o = d = t = true; }
        else if (room >= 260) { p = aP; o = d = t = true; }
        else if (room >= 200) { p = aP; o = aO; d = aD; t = true; }

        // a panel docked in a sidebar has no bottom tab at all, folded or not
        p &= AtBottom("problems"); o &= AtBottom("output"); d &= AtBottom("debugConsole"); t &= AtBottom("terminal");
        bool anyFolded = (!p && AtBottom("problems")) || (!o && AtBottom("output")) || (!d && AtBottom("debugConsole")) || (!t && AtBottom("terminal"));
        b.BottomPanelMenu.IsVisible = anyFolded; b.BottomPanelHamburgerItem.IsVisible = anyFolded;
        b.TabProblems.IsVisible = p; b.TabOutput.IsVisible = o; b.TabDebugConsole.IsVisible = d; b.TabTerminal.IsVisible = t;
        b.HambItemProblems.IsVisible = !p && AtBottom("problems"); b.HambItemOutput.IsVisible = !o && AtBottom("output"); b.HambItemDebugConsole.IsVisible = !d && AtBottom("debugConsole"); b.HambItemTerminal.IsVisible = !t && AtBottom("terminal");
    }

    // ---- shared -----------------------------------------------------------------

    /// <summary>After a drag: a panel that was snapped shut gives up its splitter, and everything is re-checked against the window.</summary>
    private void FinishSplitterDrag()
    {
        _draggingSplitter = false;
        if (_leftHidden) { LeftSplitCol.Width = new GridLength(0); LeftSidebarSplitter.IsVisible = false; }
        if (_rightHidden) { RightSplitCol.Width = new GridLength(0); RightSidebarSplitter.IsVisible = false; }
        if (_panelHidden)
        {
            TerminalSplitter.IsVisible = false;
            WorkspaceGrid.RowDefinitions[1].MaxHeight = 0;
            if (_panelOnRight) WorkspaceGrid.ColumnDefinitions[1].MaxWidth = 0;
        }
        if (!_rightHidden) UpdateAdaptiveRightSidebarWidth();
    }

}
