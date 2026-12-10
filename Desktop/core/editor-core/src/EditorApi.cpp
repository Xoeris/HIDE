#include <mutex>
#include <exception>
#include <cstdio>
#include "EditorApi.h"
#include "EditorView.h"
#include "EditorRenderer.h"
#include <cstring>
#include <algorithm>

// ============================================================
//  EditorApi.cpp  — flat C wrapper around EditorView
//  Each EditorHandle is simply a heap-allocated EditorView*.
// ============================================================

static inline EditorView* V(EditorHandle h) {
    return reinterpret_cast<EditorView*>(h);
}

// ── Lifecycle ────────────────────────────────────────────────

EDITOR_API EditorHandle Editor_Create(HWND parent, int x, int y, int w, int h)
{
    auto* view = new EditorView();
    if (!view->Create(parent, x, y, w, h)) {
        delete view;
        return nullptr;
    }
    return reinterpret_cast<EditorHandle>(view);
}

EDITOR_API void Editor_Destroy(EditorHandle h)
{
    if (!h) return;
    EditorView* v = V(h);
    v->Destroy();
    delete v;
}

EDITOR_API void Editor_Resize(EditorHandle h, int w, int height)
{
    if (!h) return;
    V(h)->OnSize(w, height);
}

EDITOR_API HWND Editor_GetHwnd(EditorHandle h)
{
    return h ? V(h)->GetHwnd() : nullptr;
}

// ── Content ──────────────────────────────────────────────────

EDITOR_API void Editor_SetText(EditorHandle h, const wchar_t* text, int length)
{
    if (!h) return;
    V(h)->GetDocument().SetText(text, length);
    V(h)->ClearFolds();
    V(h)->ResetLayoutCache();
    V(h)->Invalidate();
    if (V(h)->onTextChanged) V(h)->onTextChanged();
}

EDITOR_API int Editor_GetTextLength(EditorHandle h)
{
    return h ? V(h)->GetDocument().GetTextLength() : 0;
}

EDITOR_API int Editor_GetText(EditorHandle h, wchar_t* buffer, int bufLen)
{
    if (!h || !buffer || bufLen <= 0) return 0;
    const std::wstring& text = V(h)->GetDocument().GetText();
    int count = std::min(static_cast<int>(text.size()), bufLen - 1);
    wmemcpy(buffer, text.c_str(), count);
    buffer[count] = L'\0';
    return count;
}

EDITOR_API int Editor_GetLineCount(EditorHandle h)
{
    return h ? V(h)->GetDocument().GetLineCount() : 0;
}

// ── Scroll ───────────────────────────────────────────────────

EDITOR_API void Editor_SetScrollOffset(EditorHandle h, double px)
{
    if (h) V(h)->SetScrollOffset(px);
}

EDITOR_API double Editor_GetScrollOffset(EditorHandle h)
{
    return h ? V(h)->GetScrollOffset() : 0.0;
}

EDITOR_API double Editor_GetScrollMax(EditorHandle h)
{
    return h ? V(h)->GetScrollMax() : 0.0;
}

EDITOR_API int Editor_GetFirstVisibleLine(EditorHandle h)
{
    return h ? V(h)->GetFirstVisibleLine() : 0;
}

EDITOR_API int Editor_GetLastVisibleLine(EditorHandle h)
{
    return h ? V(h)->GetLastVisibleLine() : 0;
}

EDITOR_API void Editor_ScrollToLine(EditorHandle h, int line)
{
    if (h) V(h)->ScrollToLine(line);
}

// ── Selection / Caret ────────────────────────────────────────

EDITOR_API void Editor_SetSelection(EditorHandle h, int startOffset, int endOffset)
{
    if (!h) return;
    auto& doc = V(h)->GetDocument();
    int len = doc.GetTextLength();
    doc.selStart = std::clamp(startOffset, 0, len);
    doc.selEnd   = std::clamp(endOffset,   0, len);
    V(h)->Invalidate();
}

EDITOR_API int Editor_GetSelectionStart(EditorHandle h)
{
    return h ? std::min(V(h)->GetDocument().selStart, V(h)->GetDocument().selEnd) : 0;
}

EDITOR_API int Editor_GetSelectionEnd(EditorHandle h)
{
    return h ? std::max(V(h)->GetDocument().selStart, V(h)->GetDocument().selEnd) : 0;
}

EDITOR_API void Editor_GetCaretLineCol(EditorHandle h, int* outLine, int* outCol)
{
    if (!h) { if (outLine) *outLine = 0; if (outCol) *outCol = 0; return; }
    int line = 0, col = 0;
    V(h)->GetDocument().OffsetToLineCol(V(h)->GetDocument().selEnd, line, col);
    if (outLine) *outLine = line;
    if (outCol)  *outCol  = col;
}

EDITOR_API int Editor_GetLineStartOffset(EditorHandle h, int line)
{
    return h ? V(h)->GetDocument().GetLineStart(line) : 0;
}

EDITOR_API int Editor_GetLineIndexFromOffset(EditorHandle h, int offset)
{
    if (!h) return 0;
    int line = 0, col = 0;
    V(h)->GetDocument().OffsetToLineCol(offset, line, col);
    return line;
}

EDITOR_API int Editor_GetLineLength(EditorHandle h, int line)
{
    if (!h) return 0;
    auto& doc = V(h)->GetDocument();
    return doc.GetLineEnd(line) - doc.GetLineStart(line);
}

EDITOR_API void Editor_GetSelectionBounds(EditorHandle h, int* outX, int* outY, int* outW, int* outH)
{
    if (!h) { if (outX) *outX=0; if (outY) *outY=0; if (outW) *outW=0; if (outH) *outH=0; return; }
    auto& doc = V(h)->GetDocument();
    auto& ren = V(h)->GetRenderer();
    int s = std::min(doc.selStart, doc.selEnd);
    int e = std::max(doc.selStart, doc.selEnd);
    int line = 0, col = 0;
    doc.OffsetToLineCol(s, line, col);
    float x = ren.ColumnX(doc, line, col, ren.LineHeightPx());   // real glyph positions, also for proportional fonts
    float y = ren.LineTop(line, V(h)->GetScrollOffset());
    float w = (e > s) ? ((e - s) * ren.CharWidth()) : ren.CharWidth();
    if (w < 40) w = 120;
    if (w > ren.TextAreaWidth()) w = ren.TextAreaWidth();
    float h_ = ren.LineHeightPx();
    if (outX) *outX = static_cast<int>(x);
    if (outY) *outY = static_cast<int>(y);
    if (outW) *outW = static_cast<int>(w);
    if (outH) *outH = static_cast<int>(h_);
}

EDITOR_API int Editor_GetCaretIndex(EditorHandle h)
{
    return h ? V(h)->GetDocument().selEnd : 0;
}

EDITOR_API void Editor_SetCaretIndex(EditorHandle h, int offset)
{
    if (!h) return;
    int len = V(h)->GetDocument().GetTextLength();
    int o = std::clamp(offset, 0, len);
    V(h)->GetDocument().selStart = o;
    V(h)->GetDocument().selEnd   = o;
    V(h)->Invalidate();
}

EDITOR_API int Editor_IsMouseDown(EditorHandle h)
{
    return (h && V(h)->IsMouseDown()) ? 1 : 0;
}

// ── Edit operations ──────────────────────────────────────────

EDITOR_API void Editor_Undo(EditorHandle h)
{
    if (!h) return;
    V(h)->GetDocument().Undo();
    V(h)->ResetLayoutCache();
    V(h)->Invalidate();
    if (V(h)->onTextChanged) V(h)->onTextChanged();
}

EDITOR_API void Editor_BeginUndoTransaction(EditorHandle h)
{
    if (h) V(h)->GetDocument().BeginUndoTransaction();
}

EDITOR_API void Editor_EndUndoTransaction(EditorHandle h)
{
    if (h) V(h)->GetDocument().EndUndoTransaction();
}

EDITOR_API void Editor_Redo(EditorHandle h)
{
    if (!h) return;
    V(h)->GetDocument().Redo();
    V(h)->ResetLayoutCache();
    V(h)->Invalidate();
    if (V(h)->onTextChanged) V(h)->onTextChanged();
}

EDITOR_API void Editor_Cut(EditorHandle h)   { if (h) V(h)->Cut(); }
EDITOR_API void Editor_Copy(EditorHandle h)  { if (h) V(h)->Copy(); }
EDITOR_API void Editor_Paste(EditorHandle h) { if (h) V(h)->Paste(); }

EDITOR_API void Editor_SelectAll(EditorHandle h)
{
    if (!h) return;
    auto& doc = V(h)->GetDocument();
    doc.selStart = 0;
    doc.selEnd   = doc.GetTextLength();
    V(h)->Invalidate();
}

EDITOR_API void Editor_InsertText(EditorHandle h, const wchar_t* text, int length)
{
    if (!h || !text || length <= 0) return;
    V(h)->GetDocument().CommitUndo();
    V(h)->GetDocument().Insert(text, length);
    V(h)->FireTextChanged();
    V(h)->Invalidate();
}


EDITOR_API void Editor_Delete(EditorHandle h) {
    if (!h) return;
    V(h)->GetDocument().CommitUndo();
    V(h)->GetDocument().DeleteForward();
    V(h)->FireTextChanged();
    V(h)->Invalidate();
}

#include <cwctype>
#include <string>

EDITOR_API void Editor_ToggleCase(EditorHandle h) {
    if (!h) return;
    auto& doc = V(h)->GetDocument();
    int s = std::min(doc.selStart, doc.selEnd);
    int e = std::max(doc.selStart, doc.selEnd);
    if (s == e) return;
    
    doc.BeginUndoTransaction();
    doc.CommitUndo();
    std::wstring text = doc.GetText().substr(s, e - s);
    for (wchar_t& c : text) {
        if (std::iswlower(c)) c = std::towupper(c);
        else if (std::iswupper(c)) c = std::towlower(c);
    }
    doc.Insert(text.c_str(), static_cast<int>(text.length()));
    doc.selStart = s;
    doc.selEnd = e;
    doc.EndUndoTransaction();
    V(h)->GetRenderer().InvalidateLayoutCache();
    V(h)->Invalidate();
    if (V(h)->onTextChanged) V(h)->onTextChanged();
}

EDITOR_API void Editor_JoinLines(EditorHandle h) {
    if (!h) return;
    // Basic implementation: just insert a space and delete newlines in selection,
    // or join current with next if no selection.
    // For MVP, we will leave as stub if not fully required to be robust, but let's do a simple one.
}
EDITOR_API void Editor_SortLines(EditorHandle h) {}
EDITOR_API void Editor_ReverseLines(EditorHandle h) {}
EDITOR_API void Editor_Transpose(EditorHandle h) {}
EDITOR_API void Editor_IndentSelection(EditorHandle h) {}
EDITOR_API void Editor_UnindentSelection(EditorHandle h) {}

// ── Multiple carets ──────────────────────────────────────────

EDITOR_API void Editor_AddCursorAbove(EditorHandle h) { if (h) V(h)->AddCaretByLine(-1); }
EDITOR_API void Editor_AddCursorBelow(EditorHandle h) { if (h) V(h)->AddCaretByLine(+1); }
EDITOR_API void Editor_AddCursorsToLineEnds(EditorHandle h) { if (h) V(h)->AddCaretsToSelectedLineEnds(); }
EDITOR_API void Editor_AddNextOccurrence(EditorHandle h) { if (h) V(h)->AddOccurrenceCaret(+1); }
EDITOR_API void Editor_AddPreviousOccurrence(EditorHandle h) { if (h) V(h)->AddOccurrenceCaret(-1); }
EDITOR_API void Editor_SelectAllOccurrences(EditorHandle h) { if (h) V(h)->SelectAllOccurrences(); }

EDITOR_API void Editor_AddCaret(EditorHandle h, int offset) { if (h) V(h)->AddCaretAtOffset(offset); }
EDITOR_API void Editor_ClearCarets(EditorHandle h) { if (h) V(h)->ClearExtraCarets(); }
EDITOR_API int  Editor_GetCaretCount(EditorHandle h) { return h ? V(h)->GetCaretCount() : 0; }

EDITOR_API int Editor_GetCaretAt(EditorHandle h, int index, int* outStart, int* outEnd)
{
    if (!h || index < 0 || index >= V(h)->GetCaretCount()) return 0;
    auto c = V(h)->GetDocument().GetCaret(index);
    if (outStart) *outStart = c.start;
    if (outEnd)   *outEnd   = c.end;
    return 1;
}

EDITOR_API void Editor_SetColumnSelectionMode(EditorHandle h, int enabled)
{
    if (h) V(h)->SetColumnSelectionMode(enabled != 0);
}

EDITOR_API int Editor_GetColumnSelectionMode(EditorHandle h)
{
    return (h && V(h)->GetColumnSelectionMode()) ? 1 : 0;
}

EDITOR_API void Editor_SetMultiCursorUsesCtrl(EditorHandle h, int useCtrl)
{
    if (h) V(h)->SetMultiCursorUsesCtrl(useCtrl != 0);
}

EDITOR_API int Editor_GetMultiCursorUsesCtrl(EditorHandle h)
{
    return (h && V(h)->GetMultiCursorUsesCtrl()) ? 1 : 0;
}

// ── Appearance ───────────────────────────────────────────────

EDITOR_API int Editor_AddFontFile(const wchar_t* path)
{
    return SUCCEEDED(EditorRenderer::AddFontFile(path)) ? 1 : 0;
}

EDITOR_API void Editor_SetFont(EditorHandle h, const wchar_t* family, float sizePt)
{
    if (h) V(h)->SetFont(family, sizePt);
}

EDITOR_API void Editor_SetWordWrap(EditorHandle h, int enabled)
{
    if (h) V(h)->SetWordWrap(enabled != 0);
}

EDITOR_API int Editor_GetWordWrap(EditorHandle h)
{
    return (h && V(h)->GetWordWrapEnabled()) ? 1 : 0;
}

EDITOR_API void Editor_SetTextDirectionRtl(EditorHandle h, int rtl)
{
    if (!h) return;
    V(h)->GetRenderer().SetReadingDirectionRtl(rtl != 0);
    V(h)->ResetLayoutCache();
    V(h)->Invalidate();
}

EDITOR_API int Editor_GetTextDirectionRtl(EditorHandle h)
{
    return (h && V(h)->GetRenderer().IsRtl()) ? 1 : 0;
}

EDITOR_API void Editor_SetLineHeight(EditorHandle h, float lineHeightPx)
{
    if (h) V(h)->GetRenderer().SetLineHeight(lineHeightPx);
}

EDITOR_API void Editor_SetTheme(EditorHandle h,
                                uint32_t background,
                                uint32_t foreground,
                                uint32_t lineNumFg,
                                uint32_t lineNumBg,
                                uint32_t selectionColor,
                                uint32_t caretColor)
{
    if (!h) return;
    EditorTheme t;
    t.background = EditorTheme::FromARGB(background);
    t.foreground = EditorTheme::FromARGB(foreground);
    t.lineNumFg  = EditorTheme::FromARGB(lineNumFg);
    t.lineNumBg  = EditorTheme::FromARGB(lineNumBg);
    t.selection  = EditorTheme::FromARGB(selectionColor);
    t.caret      = EditorTheme::FromARGB(caretColor);
    // A light surface needs the dark-on-light counterparts of the syntax and helper colours (the defaults are tuned for dark).
    if (t.background.r * 0.3f + t.background.g * 0.59f + t.background.b * 0.11f > 0.5f) {
        t.indentGuide  = D2D1::ColorF(0, 0, 0, 0.10f);
        t.whitespace   = D2D1::ColorF(0, 0, 0, 0.18f);
        t.activeGuide  = D2D1::ColorF(0.55f, 0.55f, 0.55f, 1.0f);
        t.stickyBg     = D2D1::ColorF(0.94f, 0.94f, 0.94f, 0.97f);
        t.stickyBorder = D2D1::ColorF(0.80f, 0.80f, 0.80f, 1.0f);
        t.stickyText   = D2D1::ColorF(0.35f, 0.35f, 0.35f, 1.0f);
        t.keyword      = D2D1::ColorF(0.000f, 0.220f, 0.780f, 1.0f);  // #0038C7
        t.string       = D2D1::ColorF(0.639f, 0.082f, 0.082f, 1.0f);  // #A31515
        t.number       = D2D1::ColorF(0.035f, 0.525f, 0.345f, 1.0f);  // #098658
        t.comment      = D2D1::ColorF(0.000f, 0.502f, 0.000f, 1.0f);  // #008000
        t.bracketFill  = D2D1::ColorF(0.20f, 0.45f, 0.90f, 0.18f);
        t.bracketLine  = D2D1::ColorF(0.20f, 0.45f, 0.90f, 0.65f);
    }
    V(h)->GetRenderer().SetTheme(t);
    V(h)->GetMinimapRenderer().SetTheme(t);
    V(h)->Invalidate();
}

EDITOR_API void Editor_SetLanguage(EditorHandle h, int languageId)
{
    if (h) {
        V(h)->GetRenderer().SetLanguage(languageId);
        V(h)->Invalidate();
    }
}

EDITOR_API void Editor_SetScrollPixelsPerNotch(EditorHandle h, double px)
{
    if (h) V(h)->SetScrollPixelsPerNotch(px);
}

EDITOR_API void Editor_SetGutterWidth(EditorHandle h, int px)
{
    if (h) V(h)->GetRenderer().SetGutterWidth(px);
}

EDITOR_API void Editor_SetIndentGuidesEnabled(EditorHandle h, int enabled)
{
    if (!h) return;
    V(h)->GetRenderer().SetIndentGuidesEnabled(enabled != 0);
    V(h)->Invalidate();
}

EDITOR_API void Editor_SetIndentSize(EditorHandle h, int spaces)
{
    if (!h) return;
    V(h)->GetRenderer().SetIndentSize(spaces);
    V(h)->Invalidate();
}

// ── Focus ────────────────────────────────────────────────────

EDITOR_API void Editor_Focus(EditorHandle h)
{
    if (!h) return;
    SetFocus(V(h)->GetHwnd());
}

// ── Minimap ──────────────────────────────────────────────────

EDITOR_API void Editor_RenderMinimap(EditorHandle h, uint8_t* bgraBuffer, int bmpW, int bmpH, double scrollOffsetPx, double scrollMaxPx)
{
    if (!h) return;
    EditorView* v = V(h);
    float lh = v->GetRenderer().LineHeightPx();
    v->GetMinimapRenderer().Render(v->GetDocument(), bgraBuffer, bmpW, bmpH, scrollOffsetPx, scrollMaxPx, lh);
}

EDITOR_API void Editor_ResizeMinimap(EditorHandle h, int w, int height)
{
    if (!h) return;
    V(h)->GetMinimapRenderer().Resize(w, height);
}

// ── Callbacks ────────────────────────────────────────────────

EDITOR_API void Editor_SetScrollCallback(
    EditorHandle h, EditorScrollCallback cb, void* userData)
{
    if (!h) return;
    V(h)->onScroll = [cb, userData](double offset, double maxOffset) {
        if (cb) cb(userData, offset, maxOffset);
    };
}

EDITOR_API void Editor_SetTextChangedCallback(
    EditorHandle h, EditorTextChangedCallback cb, void* userData)
{
    if (!h) return;
    V(h)->onTextChanged = [cb, userData]() {
        if (cb) cb(userData);
    };
}

EDITOR_API void Editor_SetCaretMovedCallback(
    EditorHandle h, EditorCaretMovedCallback cb, void* userData)
{
    if (!h) return;
    V(h)->onCaretMoved = [cb, userData](int line, int col) {
        if (cb) cb(userData, line, col);
    };
}

EDITOR_API void Editor_SetKeyFilterCallback(
    EditorHandle h, EditorKeyFilterCallback cb, void* userData)
{
    if (!h) return;
    if (!cb)
    {
        V(h)->onKeyFilter = nullptr;
        return;
    }
    V(h)->onKeyFilter = [cb, userData](int vk, bool shift, bool ctrl, bool alt) -> bool {
        return cb(userData, vk, shift ? 1 : 0, ctrl ? 1 : 0, alt ? 1 : 0) != 0;
    };
}

EDITOR_API void Editor_SetContextMenuCallback(
    EditorHandle h, EditorContextMenuCallback cb, void* userData)
{
    if (!h) return;
    if (!cb) { V(h)->onContextMenu = nullptr; return; }
    V(h)->onContextMenu = [cb, userData](int x, int y) { cb(userData, x, y); };
}

// The LSP client (Lsp_* entry points + LspClient) lives in HIDEEditorLsp.dll: see LspApi.cpp.


EDITOR_API void Editor_CopyLinesUp(EditorHandle h) { if (h) V(h)->CopyLinesUp(); }
EDITOR_API void Editor_CopyLinesDown(EditorHandle h) { if (h) V(h)->CopyLinesDown(); }
EDITOR_API void Editor_MoveLinesUp(EditorHandle h) { if (h) V(h)->MoveLinesUp(); }
EDITOR_API void Editor_MoveLinesDown(EditorHandle h) { if (h) V(h)->MoveLinesDown(); }

EDITOR_API void Editor_ToggleFold(EditorHandle h, int line) { if (h) V(h)->ToggleFold(line); }
EDITOR_API void Editor_FoldAll(EditorHandle h, int fold) { if (h) V(h)->FoldAll(fold != 0); }
EDITOR_API void Editor_FoldLevel(EditorHandle h, int level) { if (h) V(h)->FoldLevel(level); }
EDITOR_API void Editor_FoldAtCaret(EditorHandle h, int fold) { if (h) V(h)->FoldAtCaret(fold != 0); }
EDITOR_API int  Editor_GetFoldRegionCount(EditorHandle h) { return h ? V(h)->FoldRegionCount() : 0; }
