#pragma once
#include <Windows.h>
#include <windowsx.h>
#include <mmsystem.h>
#include "EditorDocument.h"
#include "EditorRenderer.h"
#include "MinimapRenderer.h"
#include <functional>
#include <string>
#include <utility>
#include <set>
#include <vector>

// ============================================================
//  EditorView
//  Owns the Win32 child window and drives the message pump.
//  One instance == one editor widget.
// ============================================================

class EditorView {
public:
    EditorView();
    ~EditorView();

    // Create the Win32 child window inside 'parent'.
    bool Create(HWND parent, int x, int y, int w, int h);
    void Destroy();
    HWND GetHwnd() const { return m_hwnd; }

    // ── Document ─────────────────────────────────────────────
    EditorDocument& GetDocument() { return m_doc; }
    const EditorDocument& GetDocument() const { return m_doc; }
    MinimapRenderer& GetMinimapRenderer() { return m_minimapRenderer; }

    // ── Scroll ───────────────────────────────────────────────
    double GetScrollOffset() const { return m_scrollOffset; }
    double GetScrollMax()    const;
    void   SetScrollOffset(double px);
    int    GetFirstVisibleLine() const;
    int    GetLastVisibleLine()  const;
    void   ScrollToLine(int line);

    // ── Appearance ───────────────────────────────────────────
    EditorRenderer& GetRenderer() { return m_renderer; }

    // Code folding (see EditorRenderer::FoldRegion).
    void ToggleFold(int line);
    void FoldAll(bool fold);
    void FoldLevel(int level);
    void FoldAtCaret(bool fold);
    void ClearFolds() { m_foldedStarts.clear(); m_foldsDirty = true; }
    int  FoldRegionCount() { SyncFolds(); return (int)m_renderer.FoldRegions().size(); }
    void SetScrollPixelsPerNotch(double px) { m_pixPerNotch = px; }

    // ── Clipboard ────────────────────────────────────────────
    void Cut();
    void Copy();
    void Paste();

    // ── Multiple carets ──────────────────────────────────────
    // Secondary carets live in the document; the view owns the gestures that
    // create them and applies every edit to all of them in one undo step.
    void AddCaretAtOffset(int offset);
    void AddCaretByLine(int direction);          // one line above / below the primary
    void AddCaretsToSelectedLineEnds();
    void AddOccurrenceCaret(int direction);      // next / previous match of the selection
    void SelectAllOccurrences();
    void ClearExtraCarets();
    int  GetCaretCount() const { return m_doc.CaretCount(); }

    // Column (block) selection: a drag lays down one caret per line covered,
    // each spanning the dragged column range.
    void SetColumnSelectionMode(bool on);
    bool GetColumnSelectionMode() const { return m_columnSelect; }

    // Which modifier adds a caret on click.  False (the default) is Alt+Click,
    // true is Ctrl+Click.
    void SetMultiCursorUsesCtrl(bool useCtrl) { m_multiCursorCtrl = useCtrl; }
    bool GetMultiCursorUsesCtrl() const { return m_multiCursorCtrl; }

    void SetWordWrap(bool enabled);
    bool GetWordWrapEnabled() const { return m_wordWrapEnabled; }
    void SetFont(const wchar_t* family, float sizePt);
    void ResetLayoutCache();
    void FireTextChanged();





    // ── Callbacks ────────────────────────────────────────────

    // These are called on the Win32 message thread — the C# wrapper must
    // marshal them to the UI thread (Dispatcher.Invoke) before accessing WPF.
    std::function<void(double, double)> onScroll;      // (offsetPx, maxPx)
    std::function<void()>               onTextChanged;
    std::function<void(int, int)>       onCaretMoved;  // (line, col)

    // Consulted before the editor handles a key.  Returning true consumes the key:
    // the editor does nothing with it, and the WM_CHAR it would have produced is
    // swallowed too.
    //
    // This exists so a host-side overlay (the completion list) can take
    // Up/Down/Enter/Tab/Escape while it is open and leave every other key alone.
    // Unlike the notify callbacks above, this one must answer synchronously — the
    // verdict decides what happens to the keystroke — and it runs on the same
    // thread that created the HWND, so a host may act on it directly.
    //
    // Signature: (virtualKey, shift, ctrl, alt) -> consumed
    std::function<bool(int, bool, bool, bool)> onKeyFilter;

    // Right-click: the host shows its own context menu. Arguments are the click's screen coordinates.
    std::function<void(int, int)> onContextMenu;

    // Queue a deferred repaint (lets the OS coalesce WM_PAINT messages).
    // Use for scroll/animation frames — never blocks the message pump.
    void Invalidate();

    // Direct D2D present without going through WM_PAINT queue.
    // Used for high-fps animation ticks (5 ms) to avoid 1-frame queue
    // latency that made 144/240 Hz feel laggy vs Invalidate().
    void PaintImmediate();

    // Force synchronous repaint. Use only for keyboard input echo.
    void InvalidateImmediate();

    void OnSize(int w, int h);

    // True while the left mouse button is held down for a click-drag
    // selection gesture. Hosts (the WPF wrapper) poll this to avoid opening
    // floating UI — e.g. a selection quick-action toolbar — mid-drag, which
    // can visually and functionally interfere with the in-progress drag.
    bool IsMouseDown() const { return m_mouseDown; }

    // Static WNDCLASSEX registration (called once per DLL load).
    static bool RegisterWindowClass(HINSTANCE hInstance);
    static void UnregisterWindowClass(HINSTANCE hInstance);

private:
    static LRESULT CALLBACK WndProc(HWND, UINT, WPARAM, LPARAM);
    LRESULT HandleMessage(UINT msg, WPARAM wp, LPARAM lp);

    // Message handlers
    void OnCreate();
    void OnDestroy();
    void OnPaint();
    void OnMouseWheel(int delta, UINT keyFlags);
    void OnKeyDown(WPARAM vk, UINT flags);
    void OnChar(wchar_t ch);
    void OnLButtonDown(int x, int y, UINT keyFlags);
    void OnLButtonDblClk(int x, int y, UINT keyFlags);
    void OnMouseMove(int x, int y, UINT keyFlags);
    void OnLButtonUp(int x, int y);
    void OnTimer(UINT_PTR id);
    void OnSetFocus();
    void OnKillFocus();

    // Advances the momentum-scroll physics one tick (called from the scroll timer).
    void TickScrollAnimation();

    // High-FPS smooth-target helpers (discrete wheel animation)
    void StartSmoothScroll(double targetPx, double durationMs);
    void UpdateSmoothScroll();
    void CancelSmoothScroll();
    static uint64_t NowTicksMs();
    static double   EaseOutCubic(double t);

    // Runs 'op' once per caret, lowest offset last, so an edit at one caret
    // never invalidates the offset of a caret not yet visited.  The whole
    // sweep is one undo transaction.  With a single caret it is a direct call.
    void ApplyAtEachCaret(const std::function<void()>& op);

    // Offsets of every match of 'needle' in the document, in order.
    std::vector<int> FindAllMatches(const std::wstring& needle) const;
    // The text the primary caret has selected, or the word under it when the
    // selection is empty — what the occurrence commands search for.
    std::wstring CurrentSearchTerm(int* outStart, int* outEnd);

    // Rebuilds the caret set from a column-selection drag rectangle.
    void ApplyColumnSelection(int anchorOffset, int hitOffset);

    // Edit helpers
    void InsertChar(wchar_t ch);
    void InsertText(const wchar_t* text, int len);
public:
    void CopyLinesUp();
    void CopyLinesDown();
    void MoveLinesUp();
    void MoveLinesDown();
    void DeleteBack();
    void DeleteForward();
    void MoveCaret(int newOffset, bool extendSelection);
    void MoveCaretByLine(int deltaLines, bool extend);
    void MoveCaretByWord(int direction, bool extend);
    void ScrollByLines(int delta);
    std::pair<int, int> GetWordBoundsAt(int offset);
    void UpdateDragSelection(int hitOffset);
    void SelectAll();
    void CopyToClipboard();
    void PasteFromClipboard();

    // Scroll helper: clamp and fire callback.
    void ApplyScroll(double newOffsetPx);
    void ApplyScrollNoNotify(double newOffsetPx); // internal for throttled path

    // Notify callbacks.
    void FireScroll();
    void FireScrollThrottled(bool force = false);
    void FireCaretMoved();


    HWND              m_hwnd       { nullptr };
    EditorDocument    m_doc;
    EditorRenderer    m_renderer;
    MinimapRenderer   m_minimapRenderer;

    bool m_wordWrapEnabled { false };
    // Caches the start offsets of visual lines within each document line.
    std::vector<std::vector<int>> m_wrapCache;
    // Maps docLine -> visualLine index. Size is docCount + 1 (the last element is the total visual lines).
    std::vector<int> m_docLineToVisualLine;
    
    int DocLineToVisualLine(int docLine) const;
    int VisualLineToDocLine(int visualLine, int* outVisualRowInDocLine = nullptr) const;

    void RebuildWrapCache(int startLine, int endLine);
    void EnsureWrapCacheSize();

    double  m_scrollOffset   { 0.0 };

    // ---- code folding ------------------------------------------------------
    // The view owns which regions are folded (as a set of header lines, so the state survives re-detection after edits);
    // the renderer only receives the resulting region list and turns it into hidden lines.
    std::set<int> m_foldedStarts;
    bool          m_foldsDirty { true };
    void SyncFolds();
    void RevealLine(int line);
    void AfterFoldChange();


    double  m_pixPerNotch    { 60.0 };

    // ── High-FPS smooth scrolling ────────────────────────────────────────
    // Two paths:
    //  1. Precision touchpad / high-res wheel (fractional WHEEL_DELTA) →
    //     direct 1:1 ApplyScroll per event, no animation, Invalidate coalescing.
    //     This gives finger-following, zero-latency response at the device's
    //     native report rate (60-240 Hz).
    //  2. Classic discrete wheel (multiples of WHEEL_DELTA = 120) →
    //     animated glide to a target offset using a time-based cubic ease-out
    //     driven by a high-frequency timer (~200-240 fps). The animation is
    //     clocked with QPC so it stays smooth on 120/144/165/240 Hz displays,
    //     instead of the old fixed 60 Hz tick that juddered on high-refresh
    //     panels. Accumulates wheel delta so LOGITECH smooth-scroll (30 per
    //     tick) and multi-notch bursts coalesce correctly.
    double  m_scrollVelocity { 0.0 }; // kept for legacy momentum path
    bool    m_scrollAnimating{ false };
    // High-res wheel accumulation — carries remainder of WHEEL_DELTA across
    // events so 30-units-per-tick high-res mice and multi-notch bursts don't
    // lose precision (e.g. 30+30+30+30 → 1 full notch, not 0).
    int     m_wheelAccumDelta { 0 };
    // Touchpad vsync-sampled pending scroll — touchpad now queued at vsync
    // like VS Code's rAF instead of immediate per-event PaintImmediate (which
    // was at input Hz, not DWM vsync, causing judder vs smooth mouse).
    double  m_touchpadPendingPx { 0.0 };
    // Smooth-target animation for discrete wheel notches (vsync-aligned).
    double   m_scrollTarget      { 0.0 };
    bool     m_smoothActive      { false };
    uint64_t m_smoothStartTicks  { 0 };
    double   m_smoothStartOffset { 0.0 };
    double   m_smoothDurationMs  { 180.0 };
    static constexpr double kSmoothDurationMs      = 180.0; // ease-out duration for one wheel notch burst
    static constexpr double kScrollFriction        = 0.85;  // per-tick decay (legacy momentum)
    static constexpr double kScrollVelocityStopEps = 0.05;  // px/tick below which we snap to rest

    bool    m_caretVisible   { true };   // blink state
    bool    m_mouseDown      { false };
    bool    m_isScrolling    { false };

    // Word-drag selection state: set by double-click, cleared by single click.
    // While true, mouse-drag extends by whole-word boundaries from the anchor.
    // Multi-caret gesture state.
    bool    m_columnSelect          { false };
    bool    m_multiCursorCtrl       { false };
    // Anchor of the current drag, kept so a column-selection drag can rebuild
    // its block from the original corner on every mouse move.
    int     m_dragAnchorOffset      { 0 };

    bool    m_wordSelectMode        { false };
    int     m_wordSelectAnchorStart { 0 };
    int     m_wordSelectAnchorEnd   { 0 };

    // Last mouse position seen in WM_MOUSEMOVE; used to discard duplicate/stale
    // messages that arrive after a scroll has shifted the viewport.
    int     m_lastMouseX     { -1 };
    int     m_lastMouseY     { -1 };
    // Set whenever ApplyScroll moves the viewport while the left button is held.
    // On the next WM_MOUSEMOVE we re-anchor selStart so the selection doesn't
    // jump to a wrong line caused by stale pre-scroll coordinates.
    bool    m_scrollDirtyDuringDrag { false };

    // Width/height cached for scroll-max calculation (in D2D DIPs, not physical px).
    // Physical dimensions are only used by the renderer for D2D target sizing.
    int     m_width          { 0 };
    int     m_height         { 0 };

    // DPI of the monitor this HWND is currently on (updated from GetDpiForWindow
    // on creation and on WM_DPICHANGED).  Used to convert WM_LBUTTONDOWN /
    // WM_MOUSEMOVE physical pixel coordinates to D2D DIPs before HitTest.
    UINT    m_dpi            { 96 };

    // Set when onKeyFilter consumed a WM_KEYDOWN.  TranslateMessage runs in the
    // host's message loop and has already queued the matching WM_CHAR by the time
    // our window proc sees the key, so consuming the key down is not enough on its
    // own — Enter and Tab would still insert text.
    bool    m_suppressNextChar { false };
    // Convert a physical pixel coordinate to a D2D DIP coordinate.
    float   PhysToDip(int px) const { return px * 96.0f / static_cast<float>(m_dpi); }

    // Throttle scroll callbacks to WPF (~60 Hz) — native scroll runs at
    // 200 Hz but marshaling every tick floods Dispatcher + minimap layout
    // and starves D2D paint on the shared UI thread (the "still lags"
    // after the first fix).  Last notify timestamp in QPC ms.
    uint64_t m_lastScrollNotifyMs { 0 };

    static constexpr UINT_PTR kCaretTimerId  = 1;
    static constexpr UINT_PTR kScrollTimerId = 2;
    static constexpr UINT     kCaretBlinkMs  = 530; // matches Windows default
    static constexpr UINT     kScrollTickMs  = 5;   // fallback ~200fps; actual interval is m_vsyncIntervalMs computed from monitor refresh
    UINT m_vsyncIntervalMs { 5 }; // adaptive to monitor Hz for true max fps (240Hz→4ms, 144Hz→7ms, 360Hz→2ms)
    UINT m_targetRefresh   { 60 };
    void UpdateVsyncInterval();
    // High-precision scroll timer (multimedia timer, 1 ms resolution) — SetTimer is coalesced and cannot hit 240/360 Hz.
    MMRESULT m_scrollMMTimer { 0 };
    bool m_vsyncTimerRunning { false };
    void StartVsyncTimer();
    void StopVsyncTimer();
    static void CALLBACK MMScrollCallback(UINT uTimerID, UINT uMsg, DWORD_PTR dwUser, DWORD_PTR dw1, DWORD_PTR dw2);

    static constexpr wchar_t kClassName[] = L"HIDEEditorView";
};


