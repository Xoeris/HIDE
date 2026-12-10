#include "EditorView.h"
#include <algorithm>
#include <cassert>
#include <cstdarg>
#include <cmath>
#include <cstdio>
#include <string>
#include <timeapi.h>
#include <dwmapi.h>
#pragma comment(lib, "winmm.lib")
#pragma comment(lib, "dwmapi.lib")

// ── Diagnostic tracing ──────────────────────────────────────
// Opt-in via env var so normal use never pays for it. Set
// HIDE_EDITOR_TRACE=1 before launching HIDE, then watch the output in
// DebugView (https://learn.microsoft.com/sysinternals/downloads/debugview)
// or the Visual Studio Output window while reproducing a stuck drag.
static bool TraceEnabled()
{
    static int cached = -1;
    if (cached < 0) {
        wchar_t buf[8]{};
        cached = (GetEnvironmentVariableW(L"HIDE_EDITOR_TRACE", buf, 8) > 0 && buf[0] == L'1') ? 1 : 0;
    }
    return cached == 1;
}
// NOTE: forwarded through a variadic helper (instead of passing fmt +
// __VA_ARGS__ straight to swprintf_s) so calls with no extra arguments —
// e.g. HIDE_TRACE(L"...") — compile on both MSVC and Clang. A bare
// `, __VA_ARGS__` with empty args is rejected by Clang ("expected
// expression") even though MSVC accepts it.
static void TraceImpl(const wchar_t* fmt, ...)
{
    wchar_t _b[256];
    va_list ap;
    va_start(ap, fmt);
    vswprintf_s(_b, sizeof(_b) / sizeof(_b[0]), fmt, ap);
    va_end(ap);
    OutputDebugStringW(_b);
}
#define HIDE_TRACE(...) do { if (TraceEnabled()) TraceImpl(__VA_ARGS__); } while (0)

// ============================================================
//  EditorView — Win32 message pump + editor orchestration
// ============================================================

constexpr wchar_t EditorView::kClassName[];

// ── Window class registration ────────────────────────────────

bool EditorView::RegisterWindowClass(HINSTANCE hInst)
{
    WNDCLASSEXW wc{};
    wc.cbSize        = sizeof(wc);
    wc.style         = CS_DBLCLKS;
    wc.lpfnWndProc   = EditorView::WndProc;
    wc.hInstance     = hInst;
    wc.hCursor       = LoadCursor(nullptr, IDC_IBEAM);
    static HBRUSH s_darkBgBrush = CreateSolidBrush(RGB(0x1F, 0x1F, 0x1F));
    wc.hbrBackground = s_darkBgBrush;
    wc.lpszClassName = kClassName;
    return RegisterClassExW(&wc) != 0;
}

void EditorView::UnregisterWindowClass(HINSTANCE hInst)
{
    UnregisterClassW(kClassName, hInst);
}

// ── Lifecycle ────────────────────────────────────────────────

EditorView::EditorView() = default;

EditorView::~EditorView()
{
    if (m_hwnd) Destroy();
}

bool EditorView::Create(HWND parent, int x, int y, int w, int h)
{
    HINSTANCE hInst = (HINSTANCE)GetModuleHandle(nullptr);
    m_width  = (w > 0) ? w : 100;
    m_height = (h > 0) ? h : 100;

    // Ensure parent window has WS_CLIPCHILDREN so it never paints over or erases the child editor area
    if (parent) {
        LONG_PTR parentStyle = GetWindowLongPtrW(parent, GWL_STYLE);
        if (!(parentStyle & WS_CLIPCHILDREN)) {
            SetWindowLongPtrW(parent, GWL_STYLE, parentStyle | WS_CLIPCHILDREN);
        }
    }

    // Ensure factories and window class are registered
    EditorRenderer::InitFactories();
    RegisterWindowClass(hInst);

    m_hwnd = CreateWindowExW(
        0, kClassName, L"",
        WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
        x, y, m_width, m_height,
        parent, nullptr, hInst, this);

    return m_hwnd != nullptr;
}

void EditorView::Destroy()
{
    if (m_hwnd) {
        DestroyWindow(m_hwnd);
        m_hwnd = nullptr;
    }
}

// ── Static WndProc → instance dispatch ──────────────────────

LRESULT CALLBACK EditorView::WndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
{
    EditorView* self = nullptr;
    if (msg == WM_CREATE) {
        auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
        self = reinterpret_cast<EditorView*>(cs->lpCreateParams);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(self));
        self->m_hwnd = hwnd;
    } else {
        self = reinterpret_cast<EditorView*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    }

    if (self) return self->HandleMessage(msg, wp, lp);
    return DefWindowProcW(hwnd, msg, wp, lp);
}

LRESULT EditorView::HandleMessage(UINT msg, WPARAM wp, LPARAM lp)
{
    switch (msg) {
    case WM_CREATE:      OnCreate();   return 0;
    case WM_DESTROY:     OnDestroy();  return 0;
    case WM_SIZE:        OnSize(LOWORD(lp), HIWORD(lp)); return 0;
    case WM_PAINT:       OnPaint();   return 0;
    case WM_ERASEBKGND:  return 1;    // prevent flicker — we repaint everything
    case WM_NCCALCSIZE:  if (wp) return 0; break; // suppress GDI non-client bit-blits / erasing
    case WM_WINDOWPOSCHANGING: {
        auto* pos = reinterpret_cast<WINDOWPOS*>(lp);
        if (pos) {
            pos->flags |= SWP_NOCOPYBITS; // prevent stale GDI bit-blits during window resizing
        }
        break;
    }

    case WM_MOUSEWHEEL:
        OnMouseWheel(GET_WHEEL_DELTA_WPARAM(wp), GET_KEYSTATE_WPARAM(wp));
        return 0;

    case WM_KEYDOWN:
        OnKeyDown(wp, static_cast<UINT>(lp));
        return 0;

    case WM_CHAR:
        OnChar(static_cast<wchar_t>(wp));
        return 0;

    case WM_LBUTTONDOWN:
        SetCapture(m_hwnd);
        OnLButtonDown(GET_X_LPARAM(lp), GET_Y_LPARAM(lp), static_cast<UINT>(wp));
        return 0;

    case WM_RBUTTONDOWN:
        // A right-click outside any selection first puts the caret there, as in other editors; inside a selection it keeps it.
        SetFocus(m_hwnd);
        if (GetDocument().selStart == GetDocument().selEnd)
        {
            OnLButtonDown(GET_X_LPARAM(lp), GET_Y_LPARAM(lp), 0);
            OnLButtonUp(GET_X_LPARAM(lp), GET_Y_LPARAM(lp));
        }
        return 0;

    case WM_RBUTTONUP: {
        POINT pt{ GET_X_LPARAM(lp), GET_Y_LPARAM(lp) };
        ClientToScreen(m_hwnd, &pt);
        if (onContextMenu) onContextMenu(pt.x, pt.y);
        return 0;
    }

    case WM_CONTEXTMENU:
        return 0;   // the host draws the menu (WM_RBUTTONUP above); the default handler would not

    case WM_LBUTTONDBLCLK:
        OnLButtonDblClk(GET_X_LPARAM(lp), GET_Y_LPARAM(lp), static_cast<UINT>(wp));
        return 0;

    case WM_MOUSEMOVE:
        OnMouseMove(GET_X_LPARAM(lp), GET_Y_LPARAM(lp), static_cast<UINT>(wp));
        return 0;

    case WM_LBUTTONUP:
        ReleaseCapture();
        OnLButtonUp(GET_X_LPARAM(lp), GET_Y_LPARAM(lp));
        return 0;

    case WM_CAPTURECHANGED: {
        // Sent by Windows whenever mouse capture moves to a DIFFERENT window —
        // not just on our own ReleaseCapture(). Any other window in this
        // process (a WPF Popup activating, a ContextMenu, a ToolTip, even a
        // transient DWM/composition window) can silently steal capture out
        // from under us mid-drag. Until now we had no handler for this at
        // all, so once that happened WM_MOUSEMOVE stopped arriving here —
        // the drag would freeze exactly where it was, with the physical
        // mouse button still down, which looks identical to "the selection
        // got stuck after one line/word". This is the self-healing fix:
        // if the button is still physically down when we lose capture,
        // immediately reclaim it and keep the gesture alive instead of
        // silently dying.
        HWND newCaptureOwner = reinterpret_cast<HWND>(lp);
        HIDE_TRACE(L"[HIDE] CAPTURECHANGED new=0x%p mouseDown=%d async=%d\n", (void*)newCaptureOwner, (int)m_mouseDown, (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0);
        if (newCaptureOwner != m_hwnd && m_mouseDown && (GetAsyncKeyState(VK_LBUTTON) & 0x8000)) {
            HIDE_TRACE(L"[HIDE] capture stolen by HWND 0x%p mid-drag - reclaiming\n", (void*)newCaptureOwner);
            SetCapture(m_hwnd);
        } else if (m_mouseDown && !(GetAsyncKeyState(VK_LBUTTON) & 0x8000)) {
            // Lost capture with the physical button UP: no live drag can
            // exist — the matching WM_LBUTTONUP either already ran or will
            // never arrive (gesture aborted by the system). Clear the flag so
            // hosts polling IsMouseDown() (the selection-toolbar gate) don't
            // stay suppressed forever. A normal mouse-up is unaffected:
            // OnLButtonUp clears the same flag right after this (it called
            // ReleaseCapture() first, which is what sent us here).
            m_mouseDown = false;
            HIDE_TRACE(L"[HIDE] CAPTURECHANGED with button up - cleared stale mouseDown\n");
        }
        return 0;
    }

    case WM_CANCELMODE:
        // The system is aborting the current interaction (menu loop, modal
        // dialog, focus yanked away, etc.). Any in-progress drag is dead and
        // its WM_LBUTTONUP may never arrive — clear the gesture flag so
        // IsMouseDown() can't stick true forever. Clearing FIRST matters: it
        // stops the WM_CAPTURECHANGED handler below from "reclaiming" capture
        // for a gesture the system just cancelled. Falls through to
        // DefWindowProc so capture is released normally.
        m_mouseDown = false;
        break;

    case WM_TIMER:
        OnTimer(static_cast<UINT_PTR>(wp));
        return 0;

    case WM_SETFOCUS:    OnSetFocus();  return 0;
    case WM_KILLFOCUS:   OnKillFocus(); return 0;

    case WM_DPICHANGED:
    {
        // HIWORD(wp) = new DPI.  lp = suggested new window RECT from the OS.
        UINT newDpi = HIWORD(wp);
        m_dpi = (newDpi > 0) ? newDpi : 96; // keep PhysToDip() accurate
        m_renderer.SetDpiScale(static_cast<float>(m_dpi) / 96.0f);
        UpdateVsyncInterval();
        // Move/resize to the OS-suggested rect.  This triggers WM_SIZE, which
        // calls OnSize → Resize, so m_width/m_height and the D2D target are
        // all updated to the new DPI before the next paint.
        const RECT* pRect = reinterpret_cast<const RECT*>(lp);
        SetWindowPos(m_hwnd, nullptr,
            pRect->left, pRect->top,
            pRect->right - pRect->left, pRect->bottom - pRect->top,
            SWP_NOZORDER | SWP_NOACTIVATE);
        return 0;
    }
    case WM_DISPLAYCHANGE:
        UpdateVsyncInterval();
        return 0;
    case WM_WINDOWPOSCHANGED:
        // Moving between monitors with different Hz (e.g., 60Hz laptop → 240Hz desktop)
        // doesn't always fire DISPLAYCHANGE, but WINDOWPOSCHANGED does.
        UpdateVsyncInterval();
        break;

    // Let the parent chain handle activation/focus forwarding.
    case WM_MOUSEACTIVATE:
        SetFocus(m_hwnd);
        return MA_ACTIVATE;
    }

    return DefWindowProcW(m_hwnd, msg, wp, lp);
}

// ── Message handlers ─────────────────────────────────────────

void EditorView::OnCreate()
{
    // Read the actual DPI of this HWND's monitor.  On .NET 8 WPF (Per-Monitor
    // DPI V2), this returns the physical monitor DPI (e.g. 192 for 200% scale).
        m_dpi = 96;
    HMODULE hUser32 = GetModuleHandleW(L"user32.dll");
    if (hUser32) {
        auto pGetDpiForWindow = (UINT(WINAPI*)(HWND))GetProcAddress(hUser32, "GetDpiForWindow");
        if (pGetDpiForWindow) {
            m_dpi = pGetDpiForWindow(m_hwnd);
        } else {
            HDC hdc = GetDC(m_hwnd);
            if (hdc) {
                m_dpi = GetDeviceCaps(hdc, LOGPIXELSX);
                ReleaseDC(m_hwnd, hdc);
            }
        }
    }
    if (m_dpi == 0) m_dpi = 96;

    // Initialize Direct2D renderer with physical pixel dimensions.
    RECT rc;
    GetClientRect(m_hwnd, &rc);
    m_renderer.Initialize(m_hwnd, rc.right, rc.bottom);

    // Adaptive vsync: query monitor refresh so discrete-wheel glide ticks
    // at the panel's native Hz (240Hz→4ms, 360Hz→2ms) → true max fps.
    // Falls back to 5ms (200fps) until UpdateVsyncInterval runs.
    UpdateVsyncInterval();

    // High-resolution timer: request 1ms system granularity so our vsync
    // timer actually fires at 4ms on 240Hz instead of the default 15.6ms.
    // This is what makes 120/144/240 Hz scroll feel glassy instead of
    // juddery.  timeEndPeriod is called in OnDestroy.
    timeBeginPeriod(1);

    // Start caret blink timer.
    SetTimer(m_hwnd, kCaretTimerId, kCaretBlinkMs, nullptr);
}

void EditorView::OnDestroy()
{
    KillTimer(m_hwnd, kCaretTimerId);
    StopVsyncTimer();
    m_scrollAnimating = false;
    m_smoothActive = false;
    timeEndPeriod(1);
}

void EditorView::OnSize(int w, int h)
{
    // w, h are physical pixels from WM_SIZE (per-monitor DPI V2 process).
    // Pass physical to the renderer so D2D can resize its render target correctly,
    // then store DIP dimensions locally for scroll-max and layout math.
    m_renderer.Resize(w, h);
    m_width  = static_cast<int>(PhysToDip(w));
    m_height = static_cast<int>(PhysToDip(h));
    
    if (m_wordWrapEnabled) {
        RebuildWrapCache(0, m_doc.GetLineCount() - 1);
    }
    
    // Clamp scroll to new max.
    ApplyScroll(m_scrollOffset);
    PaintImmediate();
}

void EditorView::SetWordWrap(bool enabled)
{
    if (m_wordWrapEnabled == enabled) return;
    m_wordWrapEnabled = enabled;
    
    if (m_wordWrapEnabled) {
        RebuildWrapCache(0, m_doc.GetLineCount() - 1);
    }
    
    ApplyScroll(m_scrollOffset);
    Invalidate();
}

void EditorView::SetFont(const wchar_t* family, float sizePt)
{
    m_renderer.SetFont(family, sizePt);
    if (m_wordWrapEnabled) {
        RebuildWrapCache(0, m_doc.GetLineCount() - 1);
        ApplyScroll(m_scrollOffset);
    }
    Invalidate();
}

void EditorView::ResetLayoutCache()
{
    m_renderer.InvalidateLayoutCache();
    if (m_wordWrapEnabled) {
        RebuildWrapCache(0, m_doc.GetLineCount() - 1);
    }
}

void EditorView::OnPaint()
{
    PAINTSTRUCT ps;
    BeginPaint(m_hwnd, &ps);
    SyncFolds();
    m_renderer.Render(m_doc, m_scrollOffset, m_caretVisible);
    EndPaint(m_hwnd, &ps);
}

void EditorView::OnMouseWheel(int delta, UINT /*keyFlags*/)
{
    // Classify high-res / precision input vs classic discrete wheel.
    // Classic mice deliver exact multiples of WHEEL_DELTA (120) per notch.
    // Precision touchpads and Logitech Smooth-Scroll mice deliver fractional
    // values (e.g. 30, 15, 60) and often at a much higher report rate
    // (up to 1000 Hz).  For finger-following we must scroll 1:1 without
    // animation; for discrete notches we animate with a high-fps ease-out.
    bool isHighRes = (std::abs(delta) % WHEEL_DELTA) != 0 || std::abs(delta) < WHEEL_DELTA;

    if (isHighRes) {
        // Precision touchpad: vsync-sampled direct 1:1 at panel Hz
        // (not eased 85ms) → 10→2 lag. Mouse keeps 180ms eased glide.
        // Queued pending + Tick at 16ms vsync = no input-Hz judder.
        if (m_smoothActive) CancelSmoothScroll();
        if (m_scrollAnimating) {
            m_scrollAnimating = false;
            m_scrollVelocity = 0.0;
        }
        double directPx = -(static_cast<double>(delta) / WHEEL_DELTA) * m_pixPerNotch * 0.60;
        m_touchpadPendingPx += directPx;
        m_wheelAccumDelta = 0;
        StartVsyncTimer();
        return;
    }

    // Classic discrete wheel (exact multiples of 120):
    // Accumulate across events so multi-notch bursts (e.g. delta=240/360
    // when the user flicks the wheel fast) don't lose precision and so
    // Logitech's 30-per-tick mode that sometimes lands on 120 boundaries
    // still coalesces correctly when it does align.
    m_wheelAccumDelta += delta;
    int notches = m_wheelAccumDelta / WHEEL_DELTA;
    if (notches == 0) return; // waiting for accumulation (rare for discrete)
    m_wheelAccumDelta -= notches * WHEEL_DELTA;

    float lh = m_renderer.LineHeightPx();
    if (lh <= 0.0f) lh = 19.5f;

    // Windows standard is 3 lines per notch.
    double stepPx = -static_cast<double>(notches * 3) * static_cast<double>(lh);

    // If a glide is already in-flight, extend its target rather than
    // jumping — this makes rapid wheel flicks feel like one continuous
    // weighted motion instead of stuttering restarts (VS Code / Chrome style).
    double base = m_smoothActive ? m_scrollTarget : m_scrollOffset;
    double target = std::clamp(base + stepPx, 0.0, GetScrollMax());

    if (std::abs(target - m_scrollOffset) < 0.5 && !m_smoothActive) {
        ApplyScroll(target);
        PaintImmediate();
        FireScrollThrottled(true); // ensure WPF sees final
        return;
    }

    StartSmoothScroll(target, kSmoothDurationMs);

    // If dragging to select, update selEnd during wheel scroll
    // (word-aware when a double-click started word-select mode).
    if (m_mouseDown) {
        float xDip = PhysToDip(m_lastMouseX >= 0 ? m_lastMouseX : m_width / 2);
        float yDip = PhysToDip(m_lastMouseY >= 0 ? m_lastMouseY : m_height / 2);
        int offset = m_renderer.HitTest(m_doc, m_scrollOffset, xDip, yDip, nullptr, nullptr);
        UpdateDragSelection(offset);
        m_caretVisible = true;
        FireCaretMoved();
    }
}

void EditorView::TickScrollAnimation()
{
    bool needsPaint = false;
    double before = m_scrollOffset;

    // Touchpad vsync-sampled: consume accumulated finger delta at panel Hz
    bool touchpadActive = std::abs(m_touchpadPendingPx) > 0.01;
    if (touchpadActive) {
        double pend = m_touchpadPendingPx;
        m_touchpadPendingPx = 0.0;
        ApplyScroll(m_scrollOffset + pend);
        if (m_scrollOffset != before) needsPaint = true;
        before = m_scrollOffset;
    }

    if (m_smoothActive) {
        UpdateSmoothScroll();
        if (m_scrollOffset != before) needsPaint = true;
        before = m_scrollOffset;
    }

    if (m_scrollAnimating) {
        ApplyScroll(m_scrollOffset + m_scrollVelocity);
        m_scrollVelocity *= kScrollFriction;
        bool atTop    = m_scrollVelocity < 0 && m_scrollOffset <= 0.0;
        bool atBottom = m_scrollVelocity > 0 && m_scrollOffset >= GetScrollMax();
        if (std::fabs(m_scrollVelocity) < kScrollVelocityStopEps || atTop || atBottom) {
            m_scrollVelocity  = 0.0;
            m_scrollAnimating = false;
            FireScrollThrottled(true);
        }
        if (m_scrollOffset != before) needsPaint = true;
    }

    // Drag-selection boundary autoscroll: when mouse is dragged above/below the viewport while held
    bool dragAutoscrollActive = false;
    if (m_mouseDown && m_hwnd) {
        POINT pt;
        if (GetCursorPos(&pt) && ScreenToClient(m_hwnd, &pt)) {
            float xDip = PhysToDip(pt.x);
            float yDip = PhysToDip(pt.y);
            m_lastMouseX = pt.x;
            m_lastMouseY = pt.y;

            if (yDip < 0.0f) {
                float dist = -yDip;
                float speed = std::min(45.0f, (dist / 8.0f) * 4.0f + 6.0f);
                ApplyScroll(m_scrollOffset - speed);
                int offset = m_renderer.HitTest(m_doc, m_scrollOffset, xDip, 0.0f, nullptr, nullptr);
                UpdateDragSelection(offset);
                m_caretVisible = true;
                FireCaretMoved();
                needsPaint = true;
                dragAutoscrollActive = (m_scrollOffset > 0.0);
            } else if (yDip > static_cast<float>(m_height)) {
                float dist = yDip - static_cast<float>(m_height);
                float speed = std::min(45.0f, (dist / 8.0f) * 4.0f + 6.0f);
                ApplyScroll(m_scrollOffset + speed);
                int offset = m_renderer.HitTest(m_doc, m_scrollOffset, xDip, static_cast<float>(m_height), nullptr, nullptr);
                UpdateDragSelection(offset);
                m_caretVisible = true;
                FireCaretMoved();
                needsPaint = true;
                dragAutoscrollActive = (m_scrollOffset < GetScrollMax());
            } else {
                int offset = m_renderer.HitTest(m_doc, m_scrollOffset, xDip, yDip, nullptr, nullptr);
                int prevStart = m_doc.selStart;
                int prevEnd = m_doc.selEnd;
                UpdateDragSelection(offset);
                if (m_doc.selStart != prevStart || m_doc.selEnd != prevEnd) {
                    m_caretVisible = true;
                    FireCaretMoved();
                    needsPaint = true;
                }
            }
        }
    }

    // Set a flag on the class or pass it to PaintImmediate
    m_isScrolling = touchpadActive || m_smoothActive || m_scrollAnimating || dragAutoscrollActive;

    if (needsPaint) PaintImmediate();

    if (!m_smoothActive && !m_scrollAnimating && !touchpadActive && !dragAutoscrollActive) {
        StopVsyncTimer();
        // Flush final scroll position to WPF so minimap/scrollbar don't end stale due to throttling.
        FireScrollThrottled(true);
    }
}

// ── High-FPS smooth-target helpers ─────────────────────────────────────

uint64_t EditorView::NowTicksMs()
{
    LARGE_INTEGER freq{}, cnt{};
    QueryPerformanceFrequency(&freq);
    QueryPerformanceCounter(&cnt);
    // Convert QPC ticks → milliseconds (avoid overflow: do mul before div in 64-bit)
    return (static_cast<uint64_t>(cnt.QuadPart) * 1000ULL) / static_cast<uint64_t>(freq.QuadPart);
}

double EditorView::EaseOutCubic(double t)
{
    // t in [0,1].  1 - (1-t)^3  → fast start, gentle landing; matches
    // VS Code / Chrome wheel easing.  Cheap, branchless.
    double inv = 1.0 - t;
    return 1.0 - inv * inv * inv;
}

void EditorView::UpdateVsyncInterval()
{
    // Adaptive 60-125Hz: VS Code caps at ~60Hz for low-end, 120Hz max.
    // 240Hz→4ms saturated UI thread (D2D+WPF same thread) → lag. Clamp
    // to 8-16ms (62-125Hz) gives max fps without lag on low-end.
    UINT refresh = 0;
    if (m_hwnd) {
        HMONITOR mon = MonitorFromWindow(m_hwnd, MONITOR_DEFAULTTONEAREST);
        if (mon) {
            MONITORINFOEXW mi{}; mi.cbSize = sizeof(mi);
            if (GetMonitorInfoW(mon, reinterpret_cast<MONITORINFO*>(&mi))) {
                DEVMODEW dm{}; dm.dmSize = sizeof(dm);
                if (EnumDisplaySettingsW(mi.szDevice, ENUM_CURRENT_SETTINGS, &dm) && dm.dmDisplayFrequency > 1)
                    refresh = dm.dmDisplayFrequency;
            }
        }
        if (!refresh) { HDC hdc = GetDC(m_hwnd); if (hdc) { int v = GetDeviceCaps(hdc, VREFRESH); if (v>1) refresh = v; ReleaseDC(m_hwnd,hdc); } }
    }
    if (!refresh) refresh = 60;
    if (refresh < 60) refresh = 60;
    if (refresh > 240) refresh = 240;
    UINT interval = 1000 / refresh;
    if (interval < 8) interval = 8;
    if (interval > 16) interval = 16;
    m_vsyncIntervalMs = interval;
    m_targetRefresh = refresh;
    if (m_smoothActive || m_scrollAnimating || std::abs(m_touchpadPendingPx) > 0.01) {
        StopVsyncTimer();
        StartVsyncTimer();
    }
}

void EditorView::StartVsyncTimer()
{
    if (m_vsyncTimerRunning) return; // Already running

    if (!m_hwnd) return;
    m_vsyncTimerRunning = true;
    // Multimedia timer gives 1 ms resolution vs SetTimer's 15.6 ms coalesce.
    // This is required for 240/360 Hz where SetTimer at 2-4 ms would otherwise
    // fire at ~10 ms and cap fps to ~100.  Falls back to SetTimer if mm fails.
    m_scrollMMTimer = timeSetEvent(m_vsyncIntervalMs, 1, MMScrollCallback,
                                   reinterpret_cast<DWORD_PTR>(this),
                                   TIME_PERIODIC);
    if (!m_scrollMMTimer) {
        SetTimer(m_hwnd, kScrollTimerId, m_vsyncIntervalMs, nullptr);
    }
}

void EditorView::StopVsyncTimer()
{
    m_vsyncTimerRunning = false;
    if (m_scrollMMTimer) {
        timeKillEvent(m_scrollMMTimer);
        m_scrollMMTimer = 0;
    }
    if (m_hwnd) KillTimer(m_hwnd, kScrollTimerId);
}

void CALLBACK EditorView::MMScrollCallback(UINT, UINT, DWORD_PTR dwUser, DWORD_PTR, DWORD_PTR)
{
    EditorView* self = reinterpret_cast<EditorView*>(dwUser);
    if (!self || !self->m_hwnd) return;
    // SendMessage (not Post) → mm thread blocks until UI finishes PaintImmediate
    // → backpressure to vsync, no queue buildup → no stutter. Post would flood
    // 500 WM_TIMER/s and coalesce laggy.
    SendMessageW(self->m_hwnd, WM_TIMER, kScrollTimerId, 0);
}

void EditorView::StartSmoothScroll(double targetPx, double durationMs)
{
    // Clamp once more in case max changed since caller computed it.
    targetPx = std::clamp(targetPx, 0.0, GetScrollMax());
    if (std::abs(targetPx - m_scrollOffset) < 0.5) {
        m_smoothActive = false;
        return;
    }
    m_smoothStartOffset = m_scrollOffset;
    m_scrollTarget      = targetPx;
    m_smoothStartTicks  = NowTicksMs();
    m_smoothDurationMs  = durationMs > 0.0 ? durationMs : kSmoothDurationMs;
    m_smoothActive      = true;

    // Ensure the vsync-aligned high-precision timer is running.  Uses
    // multimedia timer (1 ms) for 240/360 Hz, fallback to SetTimer.
    StartVsyncTimer();
}

void EditorView::UpdateSmoothScroll()
{
    if (!m_smoothActive) return;

    uint64_t now = NowTicksMs();
    double elapsed = static_cast<double>(now - m_smoothStartTicks);
    double t = elapsed / m_smoothDurationMs;

    if (t >= 1.0 || std::abs(m_scrollTarget - m_smoothStartOffset) < 0.5) {
        // Final frame — force WPF notify so minimap doesn't stay throttled.
        ApplyScrollNoNotify(m_scrollTarget);
        FireScrollThrottled(true);
        m_smoothActive = false;
        return;
    }

    if (t < 0.0) t = 0.0;
    if (t > 1.0) t = 1.0;

    double eased = EaseOutCubic(t);
    double cur = m_smoothStartOffset + (m_scrollTarget - m_smoothStartOffset) * eased;

    // Clamp mid-flight in case content shrank.
    cur = std::clamp(cur, 0.0, GetScrollMax());
    ApplyScroll(cur); // realtime minimap via Render coalesce

    // Early-out if we've hit a bound mid-animation (e.g. overscroll).
    if ((cur <= 0.0 && m_scrollTarget < m_smoothStartOffset) ||
        (cur >= GetScrollMax() && m_scrollTarget > m_smoothStartOffset)) {
        m_smoothActive = false;
        FireScrollThrottled(true);
    }
}

void EditorView::CancelSmoothScroll()
{
    if (!m_smoothActive) return;
    m_smoothActive = false;
    if (!m_scrollAnimating) StopVsyncTimer();
}

void EditorView::OnKeyDown(WPARAM vk, UINT /*flags*/)
{
    bool shift   = (GetKeyState(VK_SHIFT)   & 0x8000) != 0;
    bool ctrl    = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
    bool extend  = shift;

    // Give the host first refusal on the key.  Used by the completion list so its
    // Up/Down/Enter/Tab/Escape do not also move the caret or insert text.
    m_suppressNextChar = false;
    if (onKeyFilter)
    {
        bool alt = (GetKeyState(VK_MENU) & 0x8000) != 0;
        bool consumed = false;
        try { consumed = onKeyFilter(static_cast<int>(vk), shift, ctrl, alt); }
        catch (...) { consumed = false; } // a throwing host must not break typing
        if (consumed)
        {
            m_suppressNextChar = true;
            return;
        }
    }

    int caretOffset = m_doc.selEnd;
    int line, col;
    m_doc.OffsetToLineCol(caretOffset, line, col);

    switch (vk) {
    case VK_LEFT:
        if (!extend && m_doc.selStart != m_doc.selEnd)
            MoveCaret(std::min(m_doc.selStart, m_doc.selEnd), false);
        else if (ctrl)
            MoveCaretByWord(-1, extend);
        else
            MoveCaret(std::max(0, caretOffset - 1), extend);
        break;
    case VK_RIGHT:
        if (!extend && m_doc.selStart != m_doc.selEnd)
            MoveCaret(std::max(m_doc.selStart, m_doc.selEnd), false);
        else if (ctrl)
            MoveCaretByWord(+1, extend);
        else
            MoveCaret(std::min(m_doc.GetTextLength(), caretOffset + 1), extend);
        break;
    case VK_UP:
        if (ctrl)
            ScrollByLines(-1);
        else
            MoveCaretByLine(-1, extend);
        break;
    case VK_DOWN:
        if (ctrl)
            ScrollByLines(+1);
        else
            MoveCaretByLine(+1, extend);
        break;
    case VK_HOME:
        if (ctrl)
            MoveCaret(0, extend);
        else
            MoveCaret(m_doc.GetLineStart(line), extend);
        break;
    case VK_END:
        if (ctrl)
            MoveCaret(m_doc.GetTextLength(), extend);
        else
            MoveCaret(m_doc.GetLineEnd(line), extend);
        break;
    case VK_PRIOR: // Page Up
        MoveCaretByLine(-GetLastVisibleLine() + GetFirstVisibleLine(), extend);
        break;
    case VK_NEXT:  // Page Down
        MoveCaretByLine(GetLastVisibleLine() - GetFirstVisibleLine(), extend);
        break;
    case VK_BACK:
        m_doc.CommitUndo();
        DeleteBack();
        break;
    case VK_DELETE:
        m_doc.CommitUndo();
        DeleteForward();
        break;
    case 'A':
        if (ctrl) SelectAll();
        break;
    case VK_ESCAPE:
        // VS Code / normal-editor behavior: Escape collapses an active
        // selection down to the caret (at the selection's active end)
        // without touching the text. Previously there was no case for
        // VK_ESCAPE at all, so it fell through and did nothing — pressing
        // Esc never deselected. With no selection, still stop any in-flight
        // drag/word-select gesture so a stray key doesn't leave stale state.
        // With several carets down, Escape drops back to one first — the
        // extra carets are the more disruptive state to be stuck in.
        if (!m_doc.extraCarets.empty()) {
            ClearExtraCarets();
        } else if (m_doc.selStart != m_doc.selEnd) {
            MoveCaret(m_doc.selEnd, false);
        }
        m_mouseDown = false;
        m_wordSelectMode = false;
        break;
    case 'Z':
        if (ctrl) { m_doc.Undo(); FireTextChanged(); Invalidate(); }
        break;
    case 'Y':
        if (ctrl) { m_doc.Redo(); FireTextChanged(); Invalidate(); }
        break;
    case 'C':
        if (ctrl) CopyToClipboard();
        break;
    case 'X':
        if (ctrl) Cut();
        break;
    case 'V':
        if (ctrl) PasteFromClipboard();
        break;
    }
}

void EditorView::OnChar(wchar_t ch)
{
    // The host consumed the key down that produced this char (see OnKeyDown).
    if (m_suppressNextChar)
    {
        m_suppressNextChar = false;
        return;
    }

    // Skip control characters (handled by WM_KEYDOWN).
    if (ch < 0x20 && ch != L'\t' && ch != L'\r' && ch != L'\n') return;
    if (ch == 0x7F) return; // DEL

    m_doc.CommitUndo();

    if (ch == L'\r') ch = L'\n'; // normalize Enter → LF

    InsertChar(ch);
}

void EditorView::OnLButtonDown(int x, int y, UINT keyFlags)
{
    // GetMessageExtraInfo bit 0xFF515700 flags touch/pen-synthesized mouse.
    // Logging it answers "mouse vs touchpad vs touchscreen?" without extra msgs.
    LONG_PTR extra = GetMessageExtraInfo();
    HIDE_TRACE(L"[HIDE] LBUTTONDOWN x=%d y=%d extra=0x%p\n", x, y, (void*)extra);
    // Win32 delivers WM_LBUTTONDOWN in physical pixels on a Per-Monitor DPI V2
    // process (.NET 8 WPF).  All D2D/DWrite coordinates are in DIPs, so convert
    // here before any geometry test.  At 200% DPI: physical 760px → DIP 380px.
    // Without this, clicking on line 500 near the bottom of a 4K screen registers
    // as line 538 because HitTest divides physical y by the DIP line height (19.5).
    float xDip = PhysToDip(x);
    float yDip = PhysToDip(y);

    // Every fresh left-button-down starts a brand-new gesture, regardless of
    // which branch below handles it (sticky-header jump or plain click).
    // These resets used to live below the sticky-header early-return, which
    // meant a click landing on the sticky header never armed m_mouseDown and
    // never cleared a leftover m_wordSelectMode from a previous double-click.
    // The practical symptom: click-dragging starting anywhere in that band
    // (very common once you've scrolled at all) looked like the drag was
    // stuck selecting a single line, because every subsequent WM_MOUSEMOVE
    // was silently dropped by the "!m_mouseDown" guard. Doing the resets
    // first — before the early return — fixes that for both branches.
    m_mouseDown = true;
    // A fresh click ends any previous word-drag mode so plain click-drag
    // stays character-granular until/unless this click is itself a double-click.
    m_wordSelectMode = false;
    // Reset the stale-coordinate guard so the first WM_MOUSEMOVE of this drag
    // is always processed, even if it shares coordinates with a previous drag.
    m_lastMouseX = -1;
    m_lastMouseY = -1;
    m_scrollDirtyDuringDrag = false;

    // Check if clicked inside the sticky scroll header region (coords in DIPs).
    if (m_renderer.IsStickyScrollEnabled() && m_scrollOffset > 0.0) {
        std::vector<int> sticky = m_renderer.GetStickyLines(m_doc, m_scrollOffset);
        float lh = m_renderer.LineHeightPx();
        float totalH = static_cast<float>(sticky.size()) * lh;
        if (!sticky.empty() && yDip >= 0.0f && yDip < totalH) {
            size_t idx = static_cast<size_t>(yDip / lh);
            if (idx < sticky.size()) {
                ScrollToLine(sticky[idx]);
                MoveCaret(m_doc.GetLineStart(sticky[idx]), false);
                SetFocus(m_hwnd);
                Invalidate();
                // Still return here (single click just jumps) — but unlike
                // before, m_mouseDown/m_wordSelectMode were already reset
                // above, so if the user keeps holding the button down and
                // drags, the next WM_MOUSEMOVE is no longer silently dropped:
                // the drag continues normally into the real document instead
                // of the gesture being permanently "eaten" by this branch.
                return;
            }
        }
    }

    if (!m_renderer.FoldRegions().empty() && xDip >= m_renderer.GutterWidth() - 18 && xDip < m_renderer.GutterWidth()) {
        float lhg = m_renderer.LineHeightPx() > 0.0f ? m_renderer.LineHeightPx() : 19.5f;
        int rowAtY = static_cast<int>((yDip - m_renderer.PaddingTop() + static_cast<float>(m_scrollOffset)) / lhg);
        int lineAtY = m_renderer.LineOfRow(std::max(0, rowAtY), m_doc.GetLineCount());
        if (m_renderer.FoldRegionAt(lineAtY) >= 0) {
            m_mouseDown = false;
            ToggleFold(lineAtY);
            SetFocus(m_hwnd);
            return;
        }
    }

    bool extend = (keyFlags & MK_SHIFT) != 0;
    int  offset = m_renderer.HitTest(m_doc, m_scrollOffset, xDip, yDip, nullptr, nullptr);

    // The drag anchor is kept for column selection, which rebuilds its block
    // from this corner on every mouse move.
    m_dragAnchorOffset = offset;

    // The multi-cursor modifier adds a caret instead of moving the one caret.
    // MK_* has no Alt bit, so Alt comes from the key state directly.
    bool altDown  = (GetKeyState(VK_MENU) & 0x8000) != 0;
    bool ctrlDown = (keyFlags & MK_CONTROL) != 0;
    if (!extend && (m_multiCursorCtrl ? ctrlDown : altDown)) {
        AddCaretAtOffset(offset);
        SetFocus(m_hwnd);
        return;
    }

    MoveCaret(offset, extend);
    SetFocus(m_hwnd);
    Invalidate();
}

std::pair<int, int> EditorView::GetWordBoundsAt(int offset)
{
    const std::wstring& text = m_doc.GetText();
    int len = static_cast<int>(text.size());
    if (len == 0) return { 0, 0 };
    if (offset < 0) return { 0, 0 };
    if (offset >= len) return { len, len };

    auto isAlnum = [](wchar_t c) { return iswalnum(c) || c == L'_'; };
    bool isWhitespace = iswspace(text[offset]) != 0;
    bool isWordChar = isAlnum(text[offset]) != 0;

    int start = offset;
    int end = offset;

    if (isWhitespace) {
        while (start > 0 && iswspace(text[start - 1])) --start;
        while (end < len && iswspace(text[end])) ++end;
    } else if (isWordChar) {
        while (start > 0 && isAlnum(text[start - 1])) --start;
        while (end < len && isAlnum(text[end])) ++end;
    } else {
        ++end; // select the single symbol
    }
    return { start, end };
}

void EditorView::UpdateDragSelection(int hitOffset)
{
    // Block mode replaces the caret set on every move rather than extending
    // one range, so the selection is a rectangle the whole way through.
    if (m_columnSelect) {
        ApplyColumnSelection(m_dragAnchorOffset, hitOffset);
        return;
    }
    if (m_wordSelectMode) {
        auto [wStart, wEnd] = GetWordBoundsAt(hitOffset);
        if (hitOffset >= m_wordSelectAnchorStart) {
            m_doc.selStart = m_wordSelectAnchorStart;
            m_doc.selEnd   = wEnd;
        } else {
            m_doc.selStart = m_wordSelectAnchorEnd;
            m_doc.selEnd   = wStart;
        }
    } else {
        // Plain character-granular drag.
        m_doc.selEnd = hitOffset;
    }
}

void EditorView::OnLButtonDblClk(int x, int y, UINT keyFlags)
{
    HIDE_TRACE(L"[HIDE] LDBLCLK x=%d y=%d\n", x, y);
    float xDip = PhysToDip(x);
    float yDip = PhysToDip(y);
    int offset = m_renderer.HitTest(m_doc, m_scrollOffset, xDip, yDip, nullptr, nullptr);

    const std::wstring& text = m_doc.GetText();
    int len = static_cast<int>(text.size());

    if (offset < 0 || offset >= len) return;

    auto [start, end] = GetWordBoundsAt(offset);

    m_doc.selStart = start;
    m_doc.selEnd = end;
    // Remember word-drag mode so subsequent OnMouseMove ticks keep snapping
    // to whole-word boundaries from this anchor, including across lines.
    m_wordSelectMode = true;
    m_wordSelectAnchorStart = start;
    m_wordSelectAnchorEnd = end;
    // WM_LBUTTONDBLCLK replaces the second WM_LBUTTONDOWN (CS_DBLCLKS), so
    // re-arm the drag state here — otherwise OnMouseMove early-returns and
    // double-click-drag would never extend the selection.
    m_mouseDown = true;
    m_lastMouseX = x;
    m_lastMouseY = y;
    if (m_hwnd) SetCapture(m_hwnd);
    m_caretVisible = true;
    FireCaretMoved();
    Invalidate();
}

void EditorView::OnMouseMove(int x, int y, UINT keyFlags)
{
    // Prefer the real, live button state over the wParam key-state flags.
    // wParam's MK_LBUTTON bit is normally reliable, but if a WPF popup (or
    // any other window in this process) briefly steals foreground/activation
    // mid-drag, some WM_MOUSEMOVE messages can arrive with a stale/zeroed
    // key-state even though the physical button is still down and this HWND
    // still holds mouse capture. Falling back to GetAsyncKeyState avoids
    // treating that as "button released" and silently freezing the drag.
    bool hasMk = (keyFlags & MK_LBUTTON) != 0;
    bool asyncDown = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
    bool lButtonPhysicallyDown = hasMk || asyncDown;
    if (!m_mouseDown || !lButtonPhysicallyDown) {
        // Only log ignores mid-gesture (m_mouseDown==true) to avoid flooding
        // DebugView with every hover move. The line names exactly which
        // condition is false so a stuck drag is unambiguous.
        if (TraceEnabled() && m_mouseDown) HIDE_TRACE(L"[HIDE] MOUSEMOVE ignored: x=%d y=%d mouseDown=%d hasMk=%d async=%d capture=%d\n", x, y, (int)m_mouseDown, (int)hasMk, (int)asyncDown, (int)(GetCapture() == m_hwnd));
        return;
    }

    // Save physical coordinates
    m_lastMouseX = x;
    m_lastMouseY = y;

    // Convert physical → DIP for HitTest
    float xDip = PhysToDip(x);
    float yDip = PhysToDip(y);

    int offset = m_renderer.HitTest(m_doc, m_scrollOffset, xDip, yDip, nullptr, nullptr);

    // Word-aware drag: when a double-click started word-select mode, snap the
    // current end out to its own word boundary from the anchor; otherwise
    // extend character-granular without moving selStart.
    int prevSelEnd = m_doc.selEnd;
    UpdateDragSelection(offset);
    HIDE_TRACE(L"[HIDE] MOUSEMOVE x=%d y=%d offset=%d selStart=%d selEnd=%d (was %d) word=%d\n", x, y, offset, m_doc.selStart, m_doc.selEnd, prevSelEnd, (int)m_wordSelectMode);
    m_caretVisible = true;
    FireCaretMoved();
    Invalidate();

    // If mouse is dragged outside viewport boundaries, trigger autoscroll timer
    if (yDip < 0.0f || yDip > static_cast<float>(m_height)) {
        StartVsyncTimer();
    }
}

void EditorView::OnLButtonUp(int x, int y)
{
    HIDE_TRACE(L"[HIDE] LBUTTONUP x=%d y=%d finalSel=[%d,%d]\n", x, y, m_doc.selStart, m_doc.selEnd);
    m_mouseDown = false;
    // NOTE: m_wordSelectMode intentionally persists here — it is cleared on the
    // next OnLButtonDown / OnLButtonDblClk. Resetting here would revert to
    // char-mode on incidental post-up MouseMove events mid-drag.
}

void EditorView::OnTimer(UINT_PTR id)
{
    if (id == kCaretTimerId) {
        m_caretVisible = !m_caretVisible;
        Invalidate();
    } else if (id == kScrollTimerId) {
        TickScrollAnimation();
    }
}

void EditorView::OnSetFocus()
{
    m_caretVisible = true;
    Invalidate();
}

void EditorView::OnKillFocus()
{
    m_caretVisible = false;
    Invalidate();
}

// ── Edit helpers ─────────────────────────────────────────────

// ── Multiple carets ──────────────────────────────────────────

void EditorView::ApplyAtEachCaret(const std::function<void()>& op)
{
    if (m_doc.extraCarets.empty()) { op(); return; }

    // Snapshot the full caret set, then run highest offset first: an edit at a
    // later caret cannot move an earlier one, so no offset fix-up is needed.
    std::vector<EditorDocument::CaretRange> carets;
    carets.reserve(m_doc.extraCarets.size() + 1);
    carets.push_back({ m_doc.selStart, m_doc.selEnd });
    for (const auto& c : m_doc.extraCarets) carets.push_back(c);
    std::sort(carets.begin(), carets.end(),
              [](const EditorDocument::CaretRange& a, const EditorDocument::CaretRange& b) {
                  return a.start > b.start;
              });

    // 'op' is written against a single-caret document and must not see the
    // others, or an edit helper could try to apply itself recursively.
    m_doc.extraCarets.clear();

    std::vector<EditorDocument::CaretRange> result;
    result.reserve(carets.size());

    // One transaction, so the whole sweep undoes as a single step.
    m_doc.BeginUndoTransaction();
    for (const auto& c : carets) {
        m_doc.selStart = c.start;
        m_doc.selEnd   = c.end;
        op();
        result.push_back({ m_doc.selStart, m_doc.selEnd });
    }
    m_doc.EndUndoTransaction();

    // result is in descending order; the lowest offset becomes the seed and
    // the document sorts, merges and picks the primary.
    m_doc.selStart = result.back().start;
    m_doc.selEnd   = result.back().end;
    m_doc.extraCarets.assign(result.begin(), result.end() - 1);
    m_doc.NormalizeCarets();
}

void EditorView::ClearExtraCarets()
{
    if (m_doc.extraCarets.empty()) return;
    m_doc.extraCarets.clear();
    Invalidate();
}

void EditorView::AddCaretAtOffset(int offset)
{
    offset = std::clamp(offset, 0, m_doc.GetTextLength());

    // Clicking an existing caret removes it — the same gesture toggles, which
    // is how a caret placed by mistake gets taken back.
    for (size_t i = 0; i < m_doc.extraCarets.size(); ++i) {
        const auto& c = m_doc.extraCarets[i];
        if (c.start == c.end && c.start == offset) {
            m_doc.extraCarets.erase(m_doc.extraCarets.begin() + i);
            Invalidate();
            return;
        }
    }

    // Removing the primary means promoting a secondary in its place.
    if (m_doc.selStart == m_doc.selEnd && m_doc.selEnd == offset && !m_doc.extraCarets.empty()) {
        m_doc.selStart = m_doc.extraCarets.back().start;
        m_doc.selEnd   = m_doc.extraCarets.back().end;
        m_doc.extraCarets.pop_back();
        Invalidate();
        return;
    }

    // The new caret becomes the primary so typing continues where the user
    // just clicked; the old primary joins the secondaries.
    m_doc.extraCarets.push_back({ m_doc.selStart, m_doc.selEnd });
    m_doc.selStart = m_doc.selEnd = offset;
    m_doc.NormalizeCarets();
    m_caretVisible = true;
    FireCaretMoved();
    Invalidate();
}

void EditorView::AddCaretByLine(int direction)
{
    // Grow from whichever edge of the caret set faces the direction of travel,
    // so repeating the gesture extends the column instead of toggling.
    int edge = m_doc.selEnd;
    for (const auto& c : m_doc.extraCarets)
        edge = (direction < 0) ? std::min(edge, c.end) : std::max(edge, c.end);

    int line, col;
    m_doc.OffsetToLineCol(edge, line, col);
    int target = line + direction;
    if (target < 0 || target >= m_doc.GetLineCount()) return;

    AddCaretAtOffset(m_doc.LineColToOffset(target, col));
    ScrollToLine(target);
}

void EditorView::AddCaretsToSelectedLineEnds()
{
    int lo = std::min(m_doc.selStart, m_doc.selEnd);
    int hi = std::max(m_doc.selStart, m_doc.selEnd);
    if (lo == hi) return;   // nothing selected: no lines to put carets on

    int startLine, startCol, endLine, endCol;
    m_doc.OffsetToLineCol(lo, startLine, startCol);
    m_doc.OffsetToLineCol(hi, endLine,   endCol);

    m_doc.extraCarets.clear();
    for (int line = startLine; line <= endLine; ++line) {
        int end = m_doc.GetLineEnd(line);
        if (line == endLine) { m_doc.selStart = m_doc.selEnd = end; continue; }
        m_doc.extraCarets.push_back({ end, end });
    }
    m_doc.NormalizeCarets();
    m_caretVisible = true;
    FireCaretMoved();
    Invalidate();
}

std::vector<int> EditorView::FindAllMatches(const std::wstring& needle) const
{
    std::vector<int> hits;
    if (needle.empty()) return hits;
    const std::wstring& text = m_doc.GetText();
    for (size_t pos = text.find(needle); pos != std::wstring::npos;
         pos = text.find(needle, pos + needle.size()))
    {
        hits.push_back(static_cast<int>(pos));
        if (hits.size() > 10000u) break;   // guard against a one-char needle
    }
    return hits;
}

std::wstring EditorView::CurrentSearchTerm(int* outStart, int* outEnd)
{
    int lo = std::min(m_doc.selStart, m_doc.selEnd);
    int hi = std::max(m_doc.selStart, m_doc.selEnd);

    // No selection: take the word under the caret and select it, which is
    // what makes a bare Ctrl+D useful on the first press.
    if (lo == hi) {
        auto [ws, we] = GetWordBoundsAt(lo);
        if (we <= ws) return L"";
        lo = ws; hi = we;
        m_doc.selStart = ws;
        m_doc.selEnd   = we;
    }
    if (outStart) *outStart = lo;
    if (outEnd)   *outEnd   = hi;
    return m_doc.GetText().substr(lo, hi - lo);
}

void EditorView::AddOccurrenceCaret(int direction)
{
    int lo = 0, hi = 0;
    std::wstring term = CurrentSearchTerm(&lo, &hi);
    if (term.empty()) return;

    auto hits = FindAllMatches(term);
    if (hits.empty()) return;

    // Skip matches a caret already covers, so repeating the gesture walks
    // forward instead of re-selecting the same occurrence.
    auto taken = [&](int at) {
        if (std::min(m_doc.selStart, m_doc.selEnd) == at) return true;
        for (const auto& c : m_doc.extraCarets)
            if (std::min(c.start, c.end) == at) return true;
        return false;
    };

    int anchor = direction > 0 ? hi : lo;
    int chosen = -1;
    int n = static_cast<int>(hits.size());
    for (int step = 0; step < n; ++step) {
        int at;
        if (direction > 0) {
            // First match at or after the anchor, wrapping past the end.
            int idx = 0;
            while (idx < n && hits[idx] < anchor) ++idx;
            at = hits[(idx + step) % n];
        } else {
            int idx = n - 1;
            while (idx >= 0 && hits[idx] >= anchor) --idx;
            if (idx < 0) idx = n - 1;
            at = hits[((idx - step) % n + n) % n];
        }
        if (!taken(at)) { chosen = at; break; }
    }
    if (chosen < 0) return;   // every occurrence already has a caret

    m_doc.extraCarets.push_back({ m_doc.selStart, m_doc.selEnd });
    m_doc.selStart = chosen;
    m_doc.selEnd   = chosen + static_cast<int>(term.size());
    m_doc.NormalizeCarets();

    int line, col;
    m_doc.OffsetToLineCol(m_doc.selEnd, line, col);
    ScrollToLine(line);
    m_caretVisible = true;
    FireCaretMoved();
    Invalidate();
}

void EditorView::SelectAllOccurrences()
{
    int lo = 0, hi = 0;
    std::wstring term = CurrentSearchTerm(&lo, &hi);
    if (term.empty()) return;

    auto hits = FindAllMatches(term);
    if (hits.empty()) return;

    int len = static_cast<int>(term.size());
    m_doc.extraCarets.clear();
    for (int at : hits) m_doc.extraCarets.push_back({ at, at + len });
    m_doc.selStart = m_doc.extraCarets.back().start;
    m_doc.selEnd   = m_doc.extraCarets.back().end;
    m_doc.extraCarets.pop_back();
    m_doc.NormalizeCarets();

    m_caretVisible = true;
    FireCaretMoved();
    Invalidate();
}

void EditorView::SetColumnSelectionMode(bool on)
{
    if (m_columnSelect == on) return;
    m_columnSelect = on;
    // Leaving block mode collapses back to the primary caret; staying in it
    // with stale carets from a normal drag would be confusing.
    if (!on) m_doc.extraCarets.clear();
    Invalidate();
}

void EditorView::ApplyColumnSelection(int anchorOffset, int hitOffset)
{
    int aLine, aCol, bLine, bCol;
    m_doc.OffsetToLineCol(anchorOffset, aLine, aCol);
    m_doc.OffsetToLineCol(hitOffset,    bLine, bCol);

    int topLine = std::min(aLine, bLine), botLine = std::max(aLine, bLine);
    // Columns keep their drag direction so the caret sits on the edge the
    // mouse is on, the same as a normal selection.
    int fromCol = aCol, toCol = bCol;

    m_doc.extraCarets.clear();
    for (int line = topLine; line <= botLine; ++line) {
        int s = m_doc.LineColToOffset(line, fromCol);
        int e = m_doc.LineColToOffset(line, toCol);
        if (line == bLine) { m_doc.selStart = s; m_doc.selEnd = e; continue; }
        m_doc.extraCarets.push_back({ std::min(s, e), std::max(s, e) });
    }
    m_caretVisible = true;
    FireCaretMoved();
    Invalidate();
}

// ── Editing ──────────────────────────────────────────────────

void EditorView::InsertChar(wchar_t ch)
{
    InsertText(&ch, 1);
}

void EditorView::InsertText(const wchar_t* text, int len)
{
    ApplyAtEachCaret([&] { m_doc.Insert(text, len); });
    FireTextChanged();
    FireCaretMoved();
    m_caretVisible = true;
    // Ensure caret is visible after insert.
    int caretLine, caretCol;
    m_doc.OffsetToLineCol(m_doc.selEnd, caretLine, caretCol);
    ScrollToLine(caretLine);
    // Synchronous repaint: the user expects to see typed characters immediately.
    InvalidateImmediate();
}

void EditorView::DeleteBack()
{
    ApplyAtEachCaret([&] { m_doc.DeleteSelection(true); });
    FireTextChanged();
    FireCaretMoved();
    InvalidateImmediate();
}

void EditorView::DeleteForward()
{
    ApplyAtEachCaret([&] { m_doc.DeleteForward(); });
    FireTextChanged();
    FireCaretMoved();
    InvalidateImmediate();
}

void EditorView::MoveCaret(int newOffset, bool extendSelection)
{
    newOffset = std::clamp(newOffset, 0, m_doc.GetTextLength());
    // Plain caret movement collapses a multi-caret set back to one caret,
    // matching what every other editor does with an arrow key or a click.
    m_doc.extraCarets.clear();
    if (!extendSelection) m_doc.selStart = newOffset;
    m_doc.selEnd = newOffset;
    m_caretVisible = true;

    // Auto-scroll to keep caret visible.
    int caretLine, caretCol;
    m_doc.OffsetToLineCol(m_doc.selEnd, caretLine, caretCol);
    ScrollToLine(caretLine);

    FireCaretMoved();
    Invalidate();
}

void EditorView::MoveCaretByLine(int deltaLines, bool extend)
{
    int line, col;
    m_doc.OffsetToLineCol(m_doc.selEnd, line, col);
    // Up/Down move by visible rows, so a folded block counts as one line.
    int row = std::clamp(m_renderer.RowOfLine(line) + deltaLines, 0, std::max(0, m_renderer.RowCount(m_doc.GetLineCount()) - 1));
    int newLine = m_renderer.LineOfRow(row, m_doc.GetLineCount());
    int newOffset = m_doc.LineColToOffset(newLine, col);
    MoveCaret(newOffset, extend);
}

void EditorView::ScrollByLines(int delta)
{
    // VS Code-style Ctrl+Up/Down: scroll the viewport by one line without
    // moving the caret or touching the selection. Clamping is handled by
    // ApplyScroll (stops at document start/end). Must not call MoveCaret.
    float lh = m_renderer.LineHeightPx() > 0.0f ? m_renderer.LineHeightPx() : 19.5f;
    ApplyScroll(m_scrollOffset + static_cast<double>(delta) * static_cast<double>(lh));
    Invalidate();
}

void EditorView::MoveCaretByWord(int direction, bool extend)
{
    // Simple word boundary: move to next whitespace transition.
    int offset = m_doc.selEnd;
    const std::wstring& text = m_doc.GetText();
    int len = static_cast<int>(text.size());

    if (direction > 0) {
        // Skip current word characters.
        while (offset < len && !iswspace(text[offset])) ++offset;
        // Skip trailing whitespace.
        while (offset < len && iswspace(text[offset])) ++offset;
    } else {
        if (offset > 0) --offset;
        // Skip preceding whitespace.
        while (offset > 0 && iswspace(text[offset])) --offset;
        // Skip to start of word.
        while (offset > 0 && !iswspace(text[offset - 1])) --offset;
    }
    MoveCaret(offset, extend);
}

void EditorView::SelectAll()
{
    m_doc.selStart = 0;
    m_doc.selEnd   = m_doc.GetTextLength();
    FireCaretMoved();
    Invalidate();
}

void EditorView::CopyToClipboard()
{
    int lo = std::min(m_doc.selStart, m_doc.selEnd);
    int hi = std::max(m_doc.selStart, m_doc.selEnd);
    if (lo == hi) return;

    std::wstring selected = m_doc.GetText().substr(lo, hi - lo);
    // Convert internal LF → CRLF for clipboard.
    std::wstring crlf;
    crlf.reserve(selected.size() + 64);
    for (wchar_t c : selected) {
        if (c == L'\n') crlf += L'\r';
        crlf += c;
    }

    size_t bytes = (crlf.size() + 1) * sizeof(wchar_t);
    HGLOBAL hMem = GlobalAlloc(GMEM_MOVEABLE, bytes);
    if (!hMem) return;
    memcpy(GlobalLock(hMem), crlf.c_str(), bytes);
    GlobalUnlock(hMem);
    if (OpenClipboard(m_hwnd)) {
        EmptyClipboard();
        SetClipboardData(CF_UNICODETEXT, hMem);
        CloseClipboard();
    } else {
        GlobalFree(hMem);
    }
}

void EditorView::PasteFromClipboard()
{
    if (!OpenClipboard(m_hwnd)) return;
    HGLOBAL hMem = GetClipboardData(CF_UNICODETEXT);
    if (hMem) {
        const wchar_t* pText = static_cast<const wchar_t*>(GlobalLock(hMem));
        if (pText) {
            std::wstring clipText(pText);
            GlobalUnlock(hMem);
            CloseClipboard();

            m_doc.CommitUndo();
            m_doc.Insert(clipText.c_str(), static_cast<int>(clipText.size()));
            FireTextChanged();
            FireCaretMoved();
            InvalidateImmediate();
            return;
        }
        GlobalUnlock(hMem);
    }
    CloseClipboard();
}

// ── Scroll helpers ────────────────────────────────────────────

void EditorView::EnsureWrapCacheSize()
{
    int docCount = m_doc.GetLineCount();
    if (m_wrapCache.size() != static_cast<size_t>(docCount)) {
        m_wrapCache.resize(docCount, {0});
    }
    if (m_docLineToVisualLine.size() != static_cast<size_t>(docCount + 1)) {
        m_docLineToVisualLine.resize(docCount + 1, 0);
    }
}

void EditorView::RebuildWrapCache(int startLine, int endLine)
{
    EnsureWrapCacheSize();
    startLine = std::max(0, startLine);
    endLine = std::min(endLine, m_doc.GetLineCount() - 1);
    
    if (startLine > endLine) return;

    if (!m_wordWrapEnabled || m_width <= 0) {
        for (int i = startLine; i <= endLine; ++i) {
            m_wrapCache[i] = {0};
        }
    } else {
        float wrapWidth = m_renderer.TextAreaWidth();
        for (int i = startLine; i <= endLine; ++i) {
            int lineStart = m_doc.GetLineStart(i);
            int len = m_doc.GetLineEnd(i) - lineStart;
            const wchar_t* text = m_doc.GetText().c_str() + lineStart;
            m_wrapCache[i] = m_renderer.CalculateWrapPoints(std::wstring_view(text, len), wrapWidth);
        }
    }

    // Recompute visual line prefix sum from startLine onwards
    int visualTotal = (startLine == 0) ? 0 : m_docLineToVisualLine[startLine];
    int docCount = m_doc.GetLineCount();
    for (int i = startLine; i < docCount; ++i) {
        m_docLineToVisualLine[i] = visualTotal;
        visualTotal += static_cast<int>(m_wrapCache[i].size());
    }
    m_docLineToVisualLine[docCount] = visualTotal;
}

int EditorView::DocLineToVisualLine(int docLine) const
{
    if (docLine < 0) return 0;
    if (docLine >= (int)m_docLineToVisualLine.size() - 1) {
        return m_docLineToVisualLine.empty() ? 0 : m_docLineToVisualLine.back();
    }
    return m_docLineToVisualLine[docLine];
}

int EditorView::VisualLineToDocLine(int visualLine, int* outVisualRowInDocLine) const
{
    if (m_docLineToVisualLine.empty()) {
        if (outVisualRowInDocLine) *outVisualRowInDocLine = 0;
        return 0;
    }
    if (visualLine <= 0) {
        if (outVisualRowInDocLine) *outVisualRowInDocLine = 0;
        return 0;
    }
    if (visualLine >= m_docLineToVisualLine.back()) {
        if (outVisualRowInDocLine) *outVisualRowInDocLine = 0;
        return (int)m_docLineToVisualLine.size() - 2;
    }
    
    auto it = std::upper_bound(m_docLineToVisualLine.begin(), m_docLineToVisualLine.end(), visualLine);
    int docLine = static_cast<int>(std::distance(m_docLineToVisualLine.begin(), it)) - 1;
    if (outVisualRowInDocLine) {
        *outVisualRowInDocLine = visualLine - m_docLineToVisualLine[docLine];
    }
    return docLine;
}

double EditorView::GetScrollMax() const
{
    float lh = m_renderer.LineHeightPx() > 0.0f
        ? m_renderer.LineHeightPx()
        : 19.5f;
        
    int totalLines = m_wordWrapEnabled 
        ? (m_docLineToVisualLine.empty() ? 0 : m_docLineToVisualLine.back())
        : m_renderer.RowCount(m_doc.GetLineCount());
        
    double contentH = totalLines * lh + 40.0; // top+bottom padding
    double max = std::max(0.0, contentH - m_height);
    return max;
}

void EditorView::SetScrollOffset(double px)
{
    // A programmatic jump (Go To Line, Find, etc.) should win outright —
    // don't let leftover wheel momentum or smooth glide fight it.
    m_scrollVelocity = 0.0;
    m_scrollAnimating = false;
    if (m_smoothActive) CancelSmoothScroll();
    m_wheelAccumDelta = 0;
    ApplyScrollNoNotify(px);
    FireScrollThrottled(true);
    PaintImmediate();
}

void EditorView::ApplyScroll(double newOffsetPx)
{
    double clamped = std::clamp(newOffsetPx, 0.0, GetScrollMax());
    if (std::abs(clamped - m_scrollOffset) < 0.01) return;
    m_scrollOffset = clamped;
    // If the user is holding the mouse button (drag-select), note that the
    // viewport moved.  The next WM_MOUSEMOVE will re-anchor the selection so
    // the stale pre-scroll coordinates don't cause a line-jump.
    if (m_mouseDown) m_scrollDirtyDuringDrag = true;
    FireScrollThrottled(false);
}

void EditorView::ApplyScrollNoNotify(double newOffsetPx)
{
    double clamped = std::clamp(newOffsetPx, 0.0, GetScrollMax());
    if (std::abs(clamped - m_scrollOffset) < 0.01) return;
    m_scrollOffset = clamped;
    if (m_mouseDown) m_scrollDirtyDuringDrag = true;
}

int EditorView::GetFirstVisibleLine() const
{
    float lh  = m_renderer.LineHeightPx() > 0.0f ? m_renderer.LineHeightPx() : 19.5f;
    float padT = m_renderer.PaddingTop();
    int visualLine = std::max(0, static_cast<int>((m_scrollOffset - padT) / lh));
    return m_wordWrapEnabled 
        ? VisualLineToDocLine(visualLine) 
        : m_renderer.LineOfRow(visualLine, m_doc.GetLineCount());
}

int EditorView::GetLastVisibleLine() const
{
    float lh  = m_renderer.LineHeightPx() > 0.0f ? m_renderer.LineHeightPx() : 19.5f;
    float padT = m_renderer.PaddingTop();
    int visualLine = std::max(0, static_cast<int>((m_scrollOffset + m_height - padT) / lh));
    return m_wordWrapEnabled 
        ? VisualLineToDocLine(visualLine) 
        : m_renderer.LineOfRow(visualLine, m_doc.GetLineCount());
}

void EditorView::ScrollToLine(int line)
{
    // Caret-driven scroll should be instant and cancel any wheel glide.
    if (m_smoothActive) CancelSmoothScroll();
    m_scrollAnimating = false;
    m_scrollVelocity = 0.0;

    if (m_renderer.IsLineHidden(line)) RevealLine(line);
    int visualLine = m_wordWrapEnabled ? DocLineToVisualLine(line) : m_renderer.RowOfLine(line);
    float lh   = m_renderer.LineHeightPx() > 0.0f ? m_renderer.LineHeightPx() : 19.5f;
    float padT = m_renderer.PaddingTop();
    double lineTop = padT + visualLine * lh;
    double lineBot = lineTop + lh;

    bool didScroll = false;
    double prev = m_scrollOffset;
    if (lineTop < m_scrollOffset) {
        ApplyScrollNoNotify(lineTop - padT);
        didScroll = true;
    } else if (lineBot > m_scrollOffset + m_height) {
        ApplyScrollNoNotify(lineBot - m_height + padT);
        didScroll = true;
    }
    if (didScroll) {
        if (std::abs(m_scrollOffset - prev) > 0.01) FireScrollThrottled(true);
        PaintImmediate();
    }
}

// ── Clipboard public API ──────────────────────────────────────

void EditorView::Cut()
{
    CopyToClipboard();
    m_doc.CommitUndo();
    m_doc.DeleteSelection(false);
    FireTextChanged();
    FireCaretMoved();
    InvalidateImmediate();
}

void EditorView::Copy() { CopyToClipboard(); }
void EditorView::Paste() { PasteFromClipboard(); }

// ── Utility ──────────────────────────────────────────────────

void EditorView::Invalidate()
{
    // Deferred/lazy repaint: post a WM_PAINT to the queue without blocking.
    // The OS will coalesce multiple Invalidate() calls into a single WM_PAINT
    // delivery, which is exactly what we want for low-frequency events
    // (caret blink, text change).  For high-fps scroll we use PaintImmediate()
    // instead to avoid the 1-frame WM_PAINT queue lag.
    if (m_hwnd) InvalidateRect(m_hwnd, nullptr, FALSE);
}

void EditorView::PaintImmediate()
{
    // Bypass WM_PAINT queue entirely — render synchronously on the current
    // (UI) thread and present via D2D.  This is what makes 144/240 Hz feel
    // instant: the 5 ms timer tick → pixels on screen in <1 ms, not
    // timer→Invalidate→next-msg-loop→WM_PAINT (≈10-16 ms extra lag).
    // Must be called only from the window's thread (it is: WM_TIMER).
    if (!m_hwnd || !IsWindowVisible(m_hwnd)) {
        Invalidate();
        return;
    }
    // Ensure device resources exist and render at the current scroll offset.
    // ValidateRect prevents a spurious WM_PAINT right after.
    SyncFolds();
    m_renderer.Render(m_doc, m_scrollOffset, m_caretVisible, m_isScrolling);
    ValidateRect(m_hwnd, nullptr);
}

void EditorView::InvalidateImmediate()
{
    // Synchronous repaint — use sparingly (keyboard char echo, paste, etc.)
    // where the user genuinely expects to see the result before the next event.
    if (m_hwnd) {
        InvalidateRect(m_hwnd, nullptr, FALSE);
        UpdateWindow(m_hwnd);
    }
}

// ── Callback helpers ─────────────────────────────────────────

void EditorView::FireScroll()
{
    if (onScroll) onScroll(m_scrollOffset, GetScrollMax());
}

void EditorView::FireTextChanged()
{
    int editLine = m_doc.LastEditLine();
    if (m_doc.LastEditChangedLineCount() && !m_foldedStarts.empty()) {
        int d = m_doc.LastEditLineDelta();
        std::set<int> moved;
        for (int st : m_foldedStarts) {
            if (d > 0) moved.insert(st <= editLine ? st : st + d);
            else if (st <= editLine) moved.insert(st);
            else if (st >= editLine - d) moved.insert(st + d);      // headers inside the removed span are dropped
        }
        m_foldedStarts.swap(moved);
    }
    m_foldsDirty = true;
    if (m_doc.LastEditChangedLineCount()) {
        int delta = m_doc.LastEditLineDelta();
        if (delta > 0) {
            if (editLine < (int)m_wrapCache.size()) {
                m_wrapCache.insert(m_wrapCache.begin() + editLine, delta, {0});
            }
            if (editLine < (int)m_docLineToVisualLine.size()) {
                m_docLineToVisualLine.insert(m_docLineToVisualLine.begin() + editLine, delta, 0);
            }
        } else if (delta < 0) {
            int removeCount = -delta;
            if (editLine + removeCount <= (int)m_wrapCache.size()) {
                m_wrapCache.erase(m_wrapCache.begin() + editLine, m_wrapCache.begin() + editLine + removeCount);
            }
            if (editLine + removeCount <= (int)m_docLineToVisualLine.size()) {
                m_docLineToVisualLine.erase(m_docLineToVisualLine.begin() + editLine, m_docLineToVisualLine.begin() + editLine + removeCount);
            }
        }
        m_renderer.InvalidateLayoutCache();
        RebuildWrapCache(editLine, m_doc.GetLineCount() - 1);
    } else {
        m_renderer.InvalidateLine(editLine);
        RebuildWrapCache(editLine, editLine);
    }
    
    if (onTextChanged) onTextChanged();
}


void EditorView::FireScrollThrottled(bool force)
{
    // Realtime minimap via Render coalesce at vsync, cap push to ~60Hz
    // (16 ms) to avoid 240Hz flood → all three would lag.
    uint64_t now = NowTicksMs();
    if (!force && m_lastScrollNotifyMs != 0 && (now - m_lastScrollNotifyMs) < 16) return;
    m_lastScrollNotifyMs = now;
    FireScroll();
}

void EditorView::FireCaretMoved()
{
    if (m_renderer.AnyFolded()) {
        int cl, cc;
        m_doc.OffsetToLineCol(m_doc.selEnd, cl, cc);
        if (m_renderer.IsLineHidden(cl)) RevealLine(cl);
    }
    if (onCaretMoved) {
        int line, col;
        m_doc.OffsetToLineCol(m_doc.selEnd, line, col);
        onCaretMoved(line, col);
    }
}

void EditorView::CopyLinesUp()
{
    m_doc.BeginUndoTransaction();
    ApplyAtEachCaret([this]() {
        int startLine, startCol, endLine, endCol;
        m_doc.OffsetToLineCol(m_doc.selStart, startLine, startCol);
        m_doc.OffsetToLineCol(m_doc.selEnd, endLine, endCol);
        int loLine = std::min(startLine, endLine);
        int hiLine = std::max(startLine, endLine);
        
        int insertPos = m_doc.GetLineStart(loLine);
        std::wstring textToCopy;
        for (int l = loLine; l <= hiLine; ++l) {
            textToCopy += m_doc.GetLineContent(l);
            textToCopy += L"\n";
        }
        
        int selStartDiff = m_doc.selStart - insertPos;
        int selEndDiff = m_doc.selEnd - insertPos;
        
        m_doc.selStart = insertPos;
        m_doc.selEnd = insertPos;
        m_doc.Insert(textToCopy.c_str(), static_cast<int>(textToCopy.length()));
        
        m_doc.selStart = insertPos + selStartDiff;
        m_doc.selEnd = insertPos + selEndDiff;
    });
    m_doc.EndUndoTransaction();
    FireTextChanged();
    FireCaretMoved();
    InvalidateImmediate();
}

void EditorView::CopyLinesDown()
{
    m_doc.BeginUndoTransaction();
    ApplyAtEachCaret([this]() {
        int startLine, startCol, endLine, endCol;
        m_doc.OffsetToLineCol(m_doc.selStart, startLine, startCol);
        m_doc.OffsetToLineCol(m_doc.selEnd, endLine, endCol);
        int loLine = std::min(startLine, endLine);
        int hiLine = std::max(startLine, endLine);
        
        int insertPos = m_doc.GetLineStart(loLine);
        std::wstring textToCopy;
        for (int l = loLine; l <= hiLine; ++l) {
            textToCopy += m_doc.GetLineContent(l);
            textToCopy += L"\n";
        }
        
        int selStartDiff = m_doc.selStart - insertPos;
        int selEndDiff = m_doc.selEnd - insertPos;
        
        int insertPosDown = (hiLine + 1 < m_doc.GetLineCount()) ? m_doc.GetLineStart(hiLine + 1) : m_doc.GetTextLength();
        if (hiLine + 1 == m_doc.GetLineCount()) {
            textToCopy = L"\n" + textToCopy.substr(0, textToCopy.length() - 1);
        }
        
        m_doc.selStart = insertPosDown;
        m_doc.selEnd = insertPosDown;
        m_doc.Insert(textToCopy.c_str(), static_cast<int>(textToCopy.length()));
        
        m_doc.selStart = insertPosDown + selStartDiff;
        m_doc.selEnd = insertPosDown + selEndDiff;
        if (hiLine + 1 == m_doc.GetLineCount()) {
            m_doc.selStart += 1;
            m_doc.selEnd += 1;
        }
    });
    m_doc.EndUndoTransaction();
    FireTextChanged();
    FireCaretMoved();
    InvalidateImmediate();
}

void EditorView::MoveLinesUp()
{
    m_doc.BeginUndoTransaction();
    ApplyAtEachCaret([this]() {
        int startLine, startCol, endLine, endCol;
        m_doc.OffsetToLineCol(m_doc.selStart, startLine, startCol);
        m_doc.OffsetToLineCol(m_doc.selEnd, endLine, endCol);
        int loLine = std::min(startLine, endLine);
        int hiLine = std::max(startLine, endLine);
        
        if (loLine == 0) return;
        
        int targetPos = m_doc.GetLineStart(loLine - 1);
        int blockStart = m_doc.GetLineStart(loLine);
        int blockEnd = (hiLine + 1 < m_doc.GetLineCount()) ? m_doc.GetLineStart(hiLine + 1) : m_doc.GetTextLength();
        
        int selStartDiff = m_doc.selStart - blockStart;
        int selEndDiff = m_doc.selEnd - blockStart;
        
        std::wstring textToMove = m_doc.GetText().substr(blockStart, blockEnd - blockStart);
        if (hiLine + 1 == m_doc.GetLineCount()) {
            textToMove += L"\n";
            // also need to remove the newline from the previous line which is now at the end of the doc
            // this gets complicated, so let's just do a naive swap
        }
        
        m_doc.selStart = blockStart;
        m_doc.selEnd = blockEnd;
        m_doc.DeleteSelection(true);
        
        m_doc.selStart = targetPos;
        m_doc.selEnd = targetPos;
        m_doc.Insert(textToMove.c_str(), static_cast<int>(textToMove.length()));
        
        m_doc.selStart = targetPos + selStartDiff;
        m_doc.selEnd = targetPos + selEndDiff;
    });
    m_doc.EndUndoTransaction();
    FireTextChanged();
    FireCaretMoved();
    InvalidateImmediate();
}

void EditorView::MoveLinesDown()
{
    m_doc.BeginUndoTransaction();
    ApplyAtEachCaret([this]() {
        int startLine, startCol, endLine, endCol;
        m_doc.OffsetToLineCol(m_doc.selStart, startLine, startCol);
        m_doc.OffsetToLineCol(m_doc.selEnd, endLine, endCol);
        int loLine = std::min(startLine, endLine);
        int hiLine = std::max(startLine, endLine);
        
        if (hiLine + 1 >= m_doc.GetLineCount()) return;
        
        int blockStart = m_doc.GetLineStart(loLine);
        int blockEnd = m_doc.GetLineStart(hiLine + 1);
        
        int nextLineEnd = (hiLine + 2 < m_doc.GetLineCount()) ? m_doc.GetLineStart(hiLine + 2) : m_doc.GetTextLength();
        
        std::wstring textToMoveDown = m_doc.GetText().substr(blockStart, blockEnd - blockStart);
        
        int selStartDiff = m_doc.selStart - blockStart;
        int selEndDiff = m_doc.selEnd - blockStart;
        
        m_doc.selStart = blockStart;
        m_doc.selEnd = blockEnd;
        m_doc.DeleteSelection(true);
        
        int targetPos = (hiLine + 1 < m_doc.GetLineCount()) ? m_doc.GetLineStart(hiLine + 1) : m_doc.GetTextLength(); // this offset shifted!
        // actually, because we deleted blockEnd - blockStart characters BEFORE the next line, the targetPos shifted.
        targetPos = nextLineEnd - (blockEnd - blockStart);
        
        m_doc.selStart = targetPos;
        m_doc.selEnd = targetPos;
        m_doc.Insert(textToMoveDown.c_str(), static_cast<int>(textToMoveDown.length()));
        
        m_doc.selStart = targetPos + selStartDiff;
        m_doc.selEnd = targetPos + selEndDiff;
    });
    m_doc.EndUndoTransaction();
    FireTextChanged();
    FireCaretMoved();
    InvalidateImmediate();
}


// ── Code folding ─────────────────────────────────────────────

// Finds the foldable regions of the document. Brace languages fold every multi-line (), [] and {} pair; a document with no
// braces at all (Python, YAML, Markdown...) folds by indentation. A region hides the lines between its first and last line,
// so a closing brace stays visible and "} else {" chains keep working.
static std::vector<EditorRenderer::FoldRegion> DetectFoldRegions(const EditorDocument& doc)
{
    std::vector<EditorRenderer::FoldRegion> out;
    const std::wstring& t = doc.GetText();
    if (t.size() > 3000000) return out;                 // huge file: leave folding off rather than stall typing
    const int lineCount = doc.GetLineCount();

    if (t.find(L'{') != std::wstring::npos) {
        struct Open { int line; };
        std::vector<Open> stack;
        enum State { Code, Str, LineComment, BlockComment } st = Code;
        wchar_t quote = 0;
        int line = 0;
        const size_t n = t.size();
        for (size_t i = 0; i < n; ++i) {
            wchar_t c = t[i];
            if (c == L'\n') {
                ++line;
                if (st == LineComment || (st == Str && quote != L'`')) st = Code;
                continue;
            }
            switch (st) {
            case Code:
                if (c == L'/' && i + 1 < n && t[i + 1] == L'/') { st = LineComment; ++i; }
                else if (c == L'/' && i + 1 < n && t[i + 1] == L'*') { st = BlockComment; ++i; }
                else if (c == L'"' || c == L'\'' || c == L'`') { st = Str; quote = c; }
                else if (c == L'{' || c == L'(' || c == L'[') stack.push_back({ line });
                else if (c == L'}' || c == L')' || c == L']') {
                    if (!stack.empty()) {
                        int startLine = stack.back().line;
                        stack.pop_back();
                        if (line - startLine >= 2) out.push_back({ startLine, line, static_cast<int>(stack.size()) + 1, false });
                    }
                }
                break;
            case Str:
                if (c == L'\\') { ++i; if (i < n && t[i] == L'\n') ++line; }
                else if (c == quote) st = Code;
                break;
            case LineComment: break;
            case BlockComment:
                if (c == L'*' && i + 1 < n && t[i + 1] == L'/') { st = Code; ++i; }
                break;
            }
        }
    } else {
        struct Ent { int indent; int line; };
        std::vector<Ent> stack;
        int lastNonBlank = -1;
        auto finish = [&](const Ent& e) {
            if (lastNonBlank - e.line >= 1) out.push_back({ e.line, lastNonBlank + 1, static_cast<int>(stack.size()) + 1, false });
        };
        for (int l = 0; l < lineCount; ++l) {
            std::wstring_view v = doc.GetLineView(l);
            int indent = 0; size_t k = 0; bool blank = true;
            for (; k < v.size(); ++k) {
                if (v[k] == L' ') ++indent;
                else if (v[k] == L'\t') indent += 4;
                else if (v[k] == L'\r') continue;
                else { blank = false; break; }
            }
            if (blank) continue;
            while (!stack.empty() && stack.back().indent >= indent) { Ent e = stack.back(); stack.pop_back(); finish(e); }
            stack.push_back({ indent, l });
            lastNonBlank = l;
        }
        while (!stack.empty()) { Ent e = stack.back(); stack.pop_back(); finish(e); }
    }

    // One region per header line: the outermost wins. Sorted so the renderer and the callers can rely on header order.
    std::sort(out.begin(), out.end(), [](const auto& a, const auto& b) { return a.start != b.start ? a.start < b.start : a.end > b.end; });
    out.erase(std::unique(out.begin(), out.end(), [](const auto& a, const auto& b) { return a.start == b.start; }), out.end());
    return out;
}

void EditorView::SyncFolds()
{
    if (!m_foldsDirty) return;
    m_foldsDirty = false;
    if (m_wordWrapEnabled) {                            // wrapped text has its own row model; folding stays off there
        m_renderer.SetFoldRegions({}, m_doc.GetLineCount());
        return;
    }
    auto regions = DetectFoldRegions(m_doc);
    std::set<int> kept;
    for (auto& r : regions) {
        r.folded = m_foldedStarts.count(r.start) != 0;
        if (r.folded) kept.insert(r.start);
    }
    m_foldedStarts.swap(kept);
    m_renderer.SetFoldRegions(std::move(regions), m_doc.GetLineCount());
}

void EditorView::AfterFoldChange()
{
    m_foldsDirty = true;
    SyncFolds();
    ApplyScroll(m_scrollOffset);                       // the document got shorter or taller: clamp to it
    FireCaretMoved();
    FireScrollThrottled(true);
    Invalidate();
}

// Opens every folded region that hides `line`.
void EditorView::RevealLine(int line)
{
    bool changed = false;
    for (const auto& r : m_renderer.FoldRegions())
        if (r.folded && line > r.start && line < r.end) { m_foldedStarts.erase(r.start); changed = true; }
    if (changed) { m_foldsDirty = true; SyncFolds(); }
}

void EditorView::ToggleFold(int line)
{
    SyncFolds();
    int i = m_renderer.FoldRegionAt(line);
    if (i < 0) return;
    const auto& r = m_renderer.FoldRegions()[i];
    if (r.folded) m_foldedStarts.erase(r.start);
    else {
        m_foldedStarts.insert(r.start);
        // A caret inside the block would reopen it at once; park it on the header instead.
        int cl, cc;
        m_doc.OffsetToLineCol(m_doc.selEnd, cl, cc);
        if (cl > r.start && cl < r.end) { m_doc.selStart = m_doc.selEnd = m_doc.GetLineEnd(r.start); m_doc.extraCarets.clear(); }
    }
    AfterFoldChange();
}

void EditorView::FoldAll(bool fold)
{
    SyncFolds();
    m_foldedStarts.clear();
    if (fold) {
        for (const auto& r : m_renderer.FoldRegions()) m_foldedStarts.insert(r.start);
        int cl, cc;
        m_doc.OffsetToLineCol(m_doc.selEnd, cl, cc);
        for (const auto& r : m_renderer.FoldRegions())
            if (cl > r.start && cl < r.end) { m_doc.selStart = m_doc.selEnd = m_doc.GetLineEnd(r.start); m_doc.extraCarets.clear(); break; }
    }
    AfterFoldChange();
}

void EditorView::FoldLevel(int level)
{
    SyncFolds();
    m_foldedStarts.clear();
    for (const auto& r : m_renderer.FoldRegions()) if (r.depth == level) m_foldedStarts.insert(r.start);
    int cl, cc;
    m_doc.OffsetToLineCol(m_doc.selEnd, cl, cc);
    for (const auto& r : m_renderer.FoldRegions())
        if (r.depth == level && cl > r.start && cl < r.end) { m_doc.selStart = m_doc.selEnd = m_doc.GetLineEnd(r.start); m_doc.extraCarets.clear(); break; }
    AfterFoldChange();
}

// Fold: the innermost open region that contains the caret. Unfold: the region the caret sits on, else the innermost folded one around it.
void EditorView::FoldAtCaret(bool fold)
{
    SyncFolds();
    int cl, cc;
    m_doc.OffsetToLineCol(m_doc.selEnd, cl, cc);
    const auto& regs = m_renderer.FoldRegions();
    int best = -1;
    for (int i = 0; i < (int)regs.size(); ++i) {
        const auto& r = regs[i];
        bool inside = cl >= r.start && cl < r.end;
        if (!inside || r.folded == fold) continue;
        if (best < 0 || r.start >= regs[best].start) best = i;
    }
    if (best >= 0) ToggleFold(regs[best].start);
}
