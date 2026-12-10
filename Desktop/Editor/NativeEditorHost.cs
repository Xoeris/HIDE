using System;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace HIDE.Editor;

/// <summary>
/// Hosts the native C++ Direct2D editor (HIDEEditorCore.dll) as a child window inside Avalonia
/// (ported from the WPF EditorHwndHost). Native callbacks arrive on the Win32 thread and are marshalled
/// to the UI thread before anything else sees them.
/// </summary>
public sealed class NativeEditorHost : NativeControlHost, IEditorSurface
{
    private const string Dll = "HIDEEditorCore.dll";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void TextChangedCallback(IntPtr user);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void CaretMovedCallback(IntPtr user, int line, int col);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int KeyFilterCallback(IntPtr user, int virtualKey, int shift, int ctrl, int alt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ScrollCallback(IntPtr user, double offsetPx, double maxPx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ContextMenuCallback(IntPtr user, int screenX, int screenY);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr Editor_Create(IntPtr parent, int x, int y, int w, int h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_Destroy(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_Resize(IntPtr h, int w, int height);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr Editor_GetHwnd(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private static extern void Editor_SetText(IntPtr h, string text, int length);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int Editor_GetTextLength(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private static extern int Editor_GetText(IntPtr h, StringBuilder buffer, int bufLen);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_Undo(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_Redo(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_Cut(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_Copy(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_Paste(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SelectAll(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_ScrollToLine(IntPtr h, int line);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetScrollOffset(IntPtr h, double px);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern double Editor_GetScrollOffset(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern double Editor_GetScrollMax(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_RenderMinimap(IntPtr h, IntPtr bgraBuffer, int bmpW, int bmpH, double scrollOffsetPx, double scrollMaxPx);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_ResizeMinimap(IntPtr h, int w, int height);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private static extern void Editor_SetFont(IntPtr h, string family, float sizePt);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private static extern int Editor_AddFontFile(string path);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetLineHeight(IntPtr h, float px);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetTheme(IntPtr h, uint bg, uint fg, uint lnFg, uint lnBg, uint sel, uint caret);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetLanguage(IntPtr h, int languageId);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetGutterWidth(IntPtr h, int px);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetScrollPixelsPerNotch(IntPtr h, double px);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetIndentGuidesEnabled(IntPtr h, int enabled);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetIndentSize(IntPtr h, int spaces);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_Focus(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_GetSelectionBounds(IntPtr h, out int x, out int y, out int w, out int height);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetSelection(IntPtr h, int start, int end);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int Editor_GetSelectionStart(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int Editor_GetSelectionEnd(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private static extern void Editor_InsertText(IntPtr h, string text, int length);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_BeginUndoTransaction(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_EndUndoTransaction(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetWordWrap(IntPtr h, int enabled);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetTextChangedCallback(IntPtr h, TextChangedCallback? cb, IntPtr user);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetCaretMovedCallback(IntPtr h, CaretMovedCallback? cb, IntPtr user);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetKeyFilterCallback(IntPtr h, KeyFilterCallback? cb, IntPtr user);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetScrollCallback(IntPtr h, ScrollCallback? cb, IntPtr user);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetContextMenuCallback(IntPtr h, ContextMenuCallback? cb, IntPtr user);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_AddCursorAbove(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_AddCursorBelow(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_AddCursorsToLineEnds(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_AddNextOccurrence(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_AddPreviousOccurrence(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SelectAllOccurrences(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_ClearCarets(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetColumnSelectionMode(IntPtr h, int enabled);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int Editor_GetColumnSelectionMode(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetMultiCursorUsesCtrl(IntPtr h, int useCtrl);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int Editor_GetMultiCursorUsesCtrl(IntPtr h);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_Delete(IntPtr h);
    /// <summary>Deletes the current selection (inserting an empty string does not).</summary>
    public void DeleteSelection() { if (_handle != IntPtr.Zero) Editor_Delete(_handle); }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_ToggleFold(IntPtr h, int line);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_FoldAll(IntPtr h, int fold);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_FoldLevel(IntPtr h, int level);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_FoldAtCaret(IntPtr h, int fold);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int Editor_GetFoldRegionCount(IntPtr h);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetTextDirectionRtl(IntPtr h, int rtl);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int Editor_GetTextDirectionRtl(IntPtr h);
    public bool TextDirectionRtl { get => _handle != IntPtr.Zero && Editor_GetTextDirectionRtl(_handle) != 0; set { if (_handle != IntPtr.Zero) Editor_SetTextDirectionRtl(_handle, value ? 1 : 0); } }

    // ---- code folding (regions are detected by the native core) ----
    public void ToggleFold(int line) { if (_handle != IntPtr.Zero) Editor_ToggleFold(_handle, line); }
    public void FoldAll(bool fold) { if (_handle != IntPtr.Zero) Editor_FoldAll(_handle, fold ? 1 : 0); }
    public void FoldLevel(int level) { if (_handle != IntPtr.Zero) Editor_FoldLevel(_handle, level); }
    public void FoldAtCaret(bool fold) { if (_handle != IntPtr.Zero) Editor_FoldAtCaret(_handle, fold ? 1 : 0); }
    public int FoldRegionCount => _handle != IntPtr.Zero ? Editor_GetFoldRegionCount(_handle) : 0;

    // ---- multi-cursor (the native carets) ----
    public void AddCursorAbove() { if (_handle != IntPtr.Zero) Editor_AddCursorAbove(_handle); }
    public void AddCursorBelow() { if (_handle != IntPtr.Zero) Editor_AddCursorBelow(_handle); }
    public void AddCursorsToLineEnds() { if (_handle != IntPtr.Zero) Editor_AddCursorsToLineEnds(_handle); }
    public void AddNextOccurrence() { if (_handle != IntPtr.Zero) Editor_AddNextOccurrence(_handle); }
    public void AddPreviousOccurrence() { if (_handle != IntPtr.Zero) Editor_AddPreviousOccurrence(_handle); }
    public void SelectAllOccurrences() { if (_handle != IntPtr.Zero) Editor_SelectAllOccurrences(_handle); }
    public void ClearCarets() { if (_handle != IntPtr.Zero) Editor_ClearCarets(_handle); }
    public bool ColumnSelection { get => _handle != IntPtr.Zero && Editor_GetColumnSelectionMode(_handle) != 0; set { if (_handle != IntPtr.Zero) Editor_SetColumnSelectionMode(_handle, value ? 1 : 0); } }
    public bool MultiCursorUsesCtrl { get => _handle != IntPtr.Zero && Editor_GetMultiCursorUsesCtrl(_handle) != 0; set { if (_handle != IntPtr.Zero) Editor_SetMultiCursorUsesCtrl(_handle, value ? 1 : 0); } }

    private IntPtr _handle;
    private string _pendingText = "";
    private int _pendingLanguage;
    private TextChangedCallback? _textCb;   // delegates must stay referenced while native code can call them
    private CaretMovedCallback? _caretCb;
    private KeyFilterCallback? _keyCb;

    /// <summary>
    /// A key the native window received before the editor handled it: (virtual key, shift, ctrl, alt).
    /// Return true to consume it. Needed because a native child window swallows keys Avalonia would otherwise see,
    /// so app-level shortcuts such as Ctrl+S have to be routed back by the host.
    /// </summary>
    public event Func<int, bool, bool, bool, bool>? KeyFilter;

    public bool IsNative => _handle != IntPtr.Zero;
    /// <summary>Why the native engine could not load, or null if it did.</summary>
    public string? LoadError { get; private set; }

    public event Action? TextChanged;
    /// <summary>Vertical scroll position and maximum, in device pixels (raised on the UI thread).</summary>
    public event Action<double, double>? ScrollChanged;
    private ScrollCallback? _scrollCb;
    private ContextMenuCallback? _ctxCb;
    /// <summary>The user right-clicked the editor; the argument is the click's position in screen pixels.</summary>
    public event Action<PixelPoint>? ContextMenuRequested;

    public double ScrollOffset => _handle != IntPtr.Zero ? Editor_GetScrollOffset(_handle) : 0;
    public double ScrollMax => _handle != IntPtr.Zero ? Editor_GetScrollMax(_handle) : 0;
    public void SetScrollOffset(double px) { if (_handle != IntPtr.Zero) Editor_SetScrollOffset(_handle, px); }
    public void ResizeMinimap(int w, int h) { if (_handle != IntPtr.Zero) Editor_ResizeMinimap(_handle, w, h); }
    public void RenderMinimap(IntPtr buffer, int w, int h) { if (_handle != IntPtr.Zero) Editor_RenderMinimap(_handle, buffer, w, h, 0, 0); }
    public event Action<int, int>? CaretMoved;

    public string Text
    {
        get
        {
            if (_handle == IntPtr.Zero) return _pendingText;
            int len = Editor_GetTextLength(_handle);
            if (len <= 0) return "";
            var sb = new StringBuilder(len + 1);
            Editor_GetText(_handle, sb, len + 1);
            return sb.ToString();
        }
        set
        {
            _pendingText = value ?? "";
            if (_handle != IntPtr.Zero) Editor_SetText(_handle, _pendingText, _pendingText.Length);
        }
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        double scale = (VisualRoot as TopLevel)?.RenderScaling ?? 1.0;
        int w = Math.Max(1, (int)((Bounds.Width > 0 ? Bounds.Width : 800) * scale));
        int h = Math.Max(1, (int)((Bounds.Height > 0 ? Bounds.Height : 600) * scale));
        try
        {
            _handle = Editor_Create(parent.Handle, 0, 0, w, h);
            if (_handle == IntPtr.Zero) throw new InvalidOperationException("Editor_Create returned a null handle.");

            ApplyDefaults();
            Editor_SetLanguage(_handle, _pendingLanguage);
            Editor_SetText(_handle, _pendingText, _pendingText.Length);

            _textCb = _ => Dispatcher.UIThread.Post(() => TextChanged?.Invoke());
            _caretCb = (_, line, col) => Dispatcher.UIThread.Post(() => CaretMoved?.Invoke(line, col));
            Editor_SetTextChangedCallback(_handle, _textCb, IntPtr.Zero);
            Editor_SetCaretMovedCallback(_handle, _caretCb, IntPtr.Zero);
            _keyCb = (_, vk, shift, ctrl, alt) => KeyFilter?.Invoke(vk, shift != 0, ctrl != 0, alt != 0) == true ? 1 : 0;
            Editor_SetKeyFilterCallback(_handle, _keyCb, IntPtr.Zero);
            _scrollCb = (_, offset, max) => Dispatcher.UIThread.Post(() => ScrollChanged?.Invoke(offset, max), DispatcherPriority.Render);
            Editor_SetScrollCallback(_handle, _scrollCb, IntPtr.Zero);
            _ctxCb = (_, x, y) => Dispatcher.UIThread.Post(() => ContextMenuRequested?.Invoke(new PixelPoint(x, y)));
            try { Editor_SetContextMenuCallback(_handle, _ctxCb, IntPtr.Zero); } catch (EntryPointNotFoundException) { }   // an older prebuilt DLL simply has no menu

            return new PlatformHandle(Editor_GetHwnd(_handle), "HWND");
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or InvalidOperationException)
        {
            HIDE.Services.Theme.Changed -= ApplyTheme;
            _handle = IntPtr.Zero;
            LoadError = ex.Message;
            return base.CreateNativeControlCore(parent);
        }
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        if (_handle != IntPtr.Zero)
        {
            // Keep the text so a re-created native window (after being hidden/re-parented) starts where we left off.
            try { _pendingText = Text; } catch { }
            Editor_SetTextChangedCallback(_handle, null, IntPtr.Zero);
            Editor_SetCaretMovedCallback(_handle, null, IntPtr.Zero);
            Editor_SetKeyFilterCallback(_handle, null, IntPtr.Zero);
            Editor_SetScrollCallback(_handle, null, IntPtr.Zero);
            try { Editor_SetContextMenuCallback(_handle, null, IntPtr.Zero); } catch (EntryPointNotFoundException) { }
            HIDE.Services.Theme.Changed -= ApplyTheme;
            Editor_Destroy(_handle);
            _handle = IntPtr.Zero;
            return;
        }
        base.DestroyNativeControlCore(control);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_handle == IntPtr.Zero) return;
        double scale = (VisualRoot as TopLevel)?.RenderScaling ?? 1.0;
        Editor_Resize(_handle, Math.Max(1, (int)(e.NewSize.Width * scale)), Math.Max(1, (int)(e.NewSize.Height * scale)));
    }

    private static bool _fontsRegistered;

    /// <summary>Makes the fonts shipped in resources/fonts usable by name in the native editor (once per process).</summary>
    private static void RegisterBundledFonts()
    {
        if (_fontsRegistered) return;
        _fontsRegistered = true;
        try
        {
            foreach (var f in HIDE.Services.EditorFonts.BundledFiles()) Editor_AddFontFile(f);
        }
        catch { /* the editor falls back to system fonts */ }
    }

    private static uint Argb(string dark) { var c = HIDE.Services.Theme.Resolve(Avalonia.Media.Color.Parse(dark)); return (uint)(c.A << 24 | c.R << 16 | c.G << 8 | c.B); }

    /// <summary>Editor surface, text, gutter, selection and caret colours for the current Light/Dark theme.</summary>
    private void ApplyTheme()
    {
        if (_handle == IntPtr.Zero) return;
        Editor_SetTheme(_handle, Argb("#1F1F1F"), Argb("#D0D0D5"), Argb("#858585"), Argb("#1A1A1A"), HIDE.Services.Theme.IsLight ? 0x88A8CBF0 : 0x882D5B8A, Argb("#FFFFFF"));
    }

    private void ApplyDefaults()
    {
        // 0xAARRGGBB — matches the IDE palette used by the WPF build.
        ApplyTheme();
        HIDE.Services.Theme.Changed += ApplyTheme;
        const float sizePt = 10.5f;
        RegisterBundledFonts();
        Editor_SetFont(_handle, HIDE.Services.EditorFonts.Default, sizePt);
        Editor_SetLineHeight(_handle, (float)Math.Round(sizePt * 1.85));
        Editor_SetGutterWidth(_handle, 52);
        Editor_SetScrollPixelsPerNotch(_handle, 60.0);
        Editor_SetIndentGuidesEnabled(_handle, 1);
        Editor_SetIndentSize(_handle, 4);
        if (_pendingAppearance is { } a) ApplyAppearance(a.family, a.size, a.tab, a.wrap);
    }

    public void SetLanguage(int languageId)
    {
        _pendingLanguage = languageId;
        if (_handle != IntPtr.Zero) Editor_SetLanguage(_handle, languageId);
    }

    public (int Start, int End) Selection
    {
        get => _handle == IntPtr.Zero ? (0, 0) : (Editor_GetSelectionStart(_handle), Editor_GetSelectionEnd(_handle));
        set { if (_handle != IntPtr.Zero) Editor_SetSelection(_handle, value.Start, value.End); }
    }
    /// <summary>Caret rectangle in device-independent units, relative to this control.</summary>
    public Rect? GetCaretRect()
    {
        if (_handle == IntPtr.Zero) return null;
        Editor_GetSelectionBounds(_handle, out int x, out int y, out int w, out int h);
        double scale = (VisualRoot as TopLevel)?.RenderScaling ?? 1.0;
        return new Rect(x / scale, y / scale, Math.Max(1, w / scale), Math.Max(16, h / scale));
    }

    public void InsertText(string text) { if (_handle != IntPtr.Zero) Editor_InsertText(_handle, text, text.Length); }
    public void BeginUndoGroup() { if (_handle != IntPtr.Zero) Editor_BeginUndoTransaction(_handle); }
    public void EndUndoGroup() { if (_handle != IntPtr.Zero) Editor_EndUndoTransaction(_handle); }

    private (string family, float size, int tab, bool wrap)? _pendingAppearance;
    public void ApplyAppearance(string family, float sizePt, int tabSize, bool wordWrap)
    {
        _pendingAppearance = (family, sizePt, tabSize, wordWrap);
        if (_handle == IntPtr.Zero) return;
        Editor_SetFont(_handle, family, sizePt);
        Editor_SetLineHeight(_handle, (float)Math.Round(sizePt * 1.85));
        Editor_SetIndentSize(_handle, tabSize);
        Editor_SetWordWrap(_handle, wordWrap ? 1 : 0);
    }

    public void FocusEditor() { if (_handle != IntPtr.Zero) Editor_Focus(_handle); }
    public void Undo() { if (_handle != IntPtr.Zero) Editor_Undo(_handle); }
    public void Redo() { if (_handle != IntPtr.Zero) Editor_Redo(_handle); }
    public void Cut() { if (_handle != IntPtr.Zero) Editor_Cut(_handle); }
    public void Copy() { if (_handle != IntPtr.Zero) Editor_Copy(_handle); }
    public void Paste() { if (_handle != IntPtr.Zero) Editor_Paste(_handle); }
    public void SelectAll() { if (_handle != IntPtr.Zero) Editor_SelectAll(_handle); }
    public void ScrollToLine(int line) { if (_handle != IntPtr.Zero) Editor_ScrollToLine(_handle, line); }
}
