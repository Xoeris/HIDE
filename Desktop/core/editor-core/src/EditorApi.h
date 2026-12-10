#pragma once

// ============================================================
//  HIDEEditorCore — Public C API
//  Flat extern "C" interface so any managed host (C#/P-Invoke)
//  can link without a C++/CLI bridge.
// ============================================================

#ifdef _WIN32
  #ifdef EDITORCORE_EXPORTS
    #define EDITOR_API __declspec(dllexport)
  #else
    #define EDITOR_API __declspec(dllimport)
  #endif
#else
  #define EDITOR_API
#endif

#include <Windows.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

// Opaque handle to one editor instance.
typedef struct EditorInstance* EditorHandle;

// ── Callback signatures ──────────────────────────────────────
// Called from the editor's Win32 message thread; marshal to UI
// thread in the C# wrapper before touching WPF elements.

// Fired whenever the scroll position changes (px offset, max px).
typedef void (*EditorScrollCallback)(void* userData, double offsetPx, double maxOffsetPx);
// Fired whenever the document text changes.
typedef void (*EditorTextChangedCallback)(void* userData);
// Fired whenever the caret moves (0-based line and column).
typedef void (*EditorCaretMovedCallback)(void* userData, int line, int col);

// Consulted BEFORE the editor handles a key.  Return non-zero to consume the key:
// the editor ignores it, and the character it would have produced is swallowed too.
//
// Unlike the callbacks above this one is synchronous by necessity — its return
// value decides the keystroke's fate — and it is raised on the thread that created
// the editor HWND (the host's UI thread), so a host may act on it directly.
//
// Intended for host overlays such as a completion list, which needs
// Up/Down/Enter/Tab/Escape while open and must leave every other key to the editor.
typedef int (*EditorKeyFilterCallback)(
    void* userData, int virtualKey, int shift, int ctrl, int alt);

// Right-click on the editor: screen x/y of the click. The host shows the context menu.
typedef void (*EditorContextMenuCallback)(void* userData, int screenX, int screenY);

// ── Lifecycle ────────────────────────────────────────────────
// Create a child HWND inside 'parent' at the given rect.
EDITOR_API EditorHandle Editor_Create(HWND parent, int x, int y, int w, int h);
EDITOR_API void         Editor_Destroy(EditorHandle h);
// Call when the host container is resized.
EDITOR_API void         Editor_Resize(EditorHandle h, int w, int height);
// Return the underlying HWND (needed for HwndHost.BuildWindowCore).
EDITOR_API HWND         Editor_GetHwnd(EditorHandle h);

// ── Content ──────────────────────────────────────────────────
// SetText replaces the entire document (triggers TextChanged callback).
// 'text' is UTF-16, 'length' is wchar_t count (not bytes).
EDITOR_API void Editor_SetText(EditorHandle h, const wchar_t* text, int length);
// Returns the number of wchar_t characters needed (not counting NUL).
EDITOR_API int  Editor_GetTextLength(EditorHandle h);
// Fills 'buffer' with up to 'bufLen' wchar_t characters; returns chars written.
EDITOR_API int  Editor_GetText(EditorHandle h, wchar_t* buffer, int bufLen);
// Returns 0-based line count.
EDITOR_API int  Editor_GetLineCount(EditorHandle h);

// ── Scroll ───────────────────────────────────────────────────
EDITOR_API void   Editor_SetScrollOffset(EditorHandle h, double px);
EDITOR_API double Editor_GetScrollOffset(EditorHandle h);
EDITOR_API double Editor_GetScrollMax(EditorHandle h);
EDITOR_API int    Editor_GetFirstVisibleLine(EditorHandle h);
EDITOR_API int    Editor_GetLastVisibleLine(EditorHandle h);
// Scroll to ensure the given 0-based line is visible.
EDITOR_API void   Editor_ScrollToLine(EditorHandle h, int line);

// ── Selection / Caret ────────────────────────────────────────
// Offsets are wchar_t positions in the full document text.
EDITOR_API void Editor_SetSelection(EditorHandle h, int startOffset, int endOffset);
EDITOR_API int  Editor_GetSelectionStart(EditorHandle h);
EDITOR_API int  Editor_GetSelectionEnd(EditorHandle h);
EDITOR_API void Editor_GetCaretLineCol(EditorHandle h, int* outLine, int* outCol);
// Returns the char offset of the first character of the given 0-based line.
EDITOR_API int  Editor_GetLineStartOffset(EditorHandle h, int line);
// Returns the 0-based line index containing the given char offset.
EDITOR_API int  Editor_GetLineIndexFromOffset(EditorHandle h, int offset);
// Returns the character length of 'line' (not counting the newline).
EDITOR_API int  Editor_GetLineLength(EditorHandle h, int line);
 // Returns bounding rect of current selection (or caret if no selection) in DIPs relative to editor client area.
EDITOR_API void Editor_GetSelectionBounds(EditorHandle h, int* outX, int* outY, int* outW, int* outH);
// Caret position as a flat char offset (collapses selection to a point).
EDITOR_API int  Editor_GetCaretIndex(EditorHandle h);
EDITOR_API void Editor_SetCaretIndex(EditorHandle h, int offset);
// Returns non-zero while the left mouse button is held down inside the
// editor (i.e. a click-drag selection gesture is in progress). Hosts use
// this to suppress UI (selection toolbars, popups, etc.) that would
// otherwise pop up mid-drag and steal focus/input away from the drag.
EDITOR_API int  Editor_IsMouseDown(EditorHandle h);

// ── Edit operations ──────────────────────────────────────────
EDITOR_API void Editor_Undo(EditorHandle h);
EDITOR_API void Editor_Redo(EditorHandle h);
EDITOR_API void Editor_BeginUndoTransaction(EditorHandle h);
EDITOR_API void Editor_EndUndoTransaction(EditorHandle h);

EDITOR_API void Editor_Cut(EditorHandle h);
EDITOR_API void Editor_Copy(EditorHandle h);
EDITOR_API void Editor_Paste(EditorHandle h);
EDITOR_API void Editor_Delete(EditorHandle h);

// Code folding. Regions are detected from the text (brace pairs, or indentation when the text has no braces).
EDITOR_API void Editor_ToggleFold(EditorHandle h, int line);
EDITOR_API void Editor_FoldAll(EditorHandle h, int fold);        // 1 = fold every region, 0 = unfold all
EDITOR_API void Editor_FoldLevel(EditorHandle h, int level);     // fold the regions nested exactly `level` deep (1 = outermost)
EDITOR_API void Editor_FoldAtCaret(EditorHandle h, int fold);    // 1 = fold the region around the caret, 0 = unfold it
EDITOR_API int  Editor_GetFoldRegionCount(EditorHandle h);
EDITOR_API void Editor_SelectAll(EditorHandle h);
// Insert 'text' at the current caret position, replacing any selection.
EDITOR_API void Editor_InsertText(EditorHandle h, const wchar_t* text, int length);

// Advanced mutation
EDITOR_API void Editor_ToggleCase(EditorHandle h);
EDITOR_API void Editor_JoinLines(EditorHandle h);
EDITOR_API void Editor_SortLines(EditorHandle h);
EDITOR_API void Editor_ReverseLines(EditorHandle h);
EDITOR_API void Editor_Transpose(EditorHandle h);
EDITOR_API void Editor_IndentSelection(EditorHandle h);
EDITOR_API void Editor_UnindentSelection(EditorHandle h);

// ── Multiple carets ──────────────────────────────────────────
// The editor keeps a set of carets, each with its own selection range.  Index
// 0 is the primary caret (the one the view keeps on screen); the rest follow
// in document order.  Every edit applies to all of them inside one undo step.
EDITOR_API void Editor_AddCursorAbove(EditorHandle h);
EDITOR_API void Editor_AddCursorBelow(EditorHandle h);
EDITOR_API void Editor_AddCursorsToLineEnds(EditorHandle h);
EDITOR_API void Editor_AddNextOccurrence(EditorHandle h);
EDITOR_API void Editor_AddPreviousOccurrence(EditorHandle h);
EDITOR_API void Editor_SelectAllOccurrences(EditorHandle h);

// Place a caret at a character offset, or take one away: an offset that
// already carries a zero-width caret removes it.
EDITOR_API void Editor_AddCaret(EditorHandle h, int offset);
EDITOR_API void Editor_ClearCarets(EditorHandle h);
EDITOR_API int  Editor_GetCaretCount(EditorHandle h);
// Writes caret 'index' into outStart/outEnd.  Returns 0 for an out-of-range
// index and leaves the outputs untouched.
EDITOR_API int  Editor_GetCaretAt(EditorHandle h, int index, int* outStart, int* outEnd);

// Column (block) selection: a drag lays down one caret per line covered.
EDITOR_API void Editor_SetColumnSelectionMode(EditorHandle h, int enabled);
EDITOR_API int  Editor_GetColumnSelectionMode(EditorHandle h);

// Which modifier adds a caret on click: 0 = Alt+Click (default), 1 = Ctrl+Click.
EDITOR_API void Editor_SetMultiCursorUsesCtrl(EditorHandle h, int useCtrl);
EDITOR_API int  Editor_GetMultiCursorUsesCtrl(EditorHandle h);

// ── Appearance ───────────────────────────────────────────────
// All colors are 0xAARRGGBB.
EDITOR_API void Editor_SetFont(EditorHandle h, const wchar_t* family, float sizePt);
// Registers a ttf/otf file so its families can be used by name (no install needed). Returns 1 on success.
EDITOR_API int  Editor_AddFontFile(const wchar_t* path);
EDITOR_API void Editor_SetWordWrap(EditorHandle h, int enabled);
EDITOR_API int  Editor_GetWordWrap(EditorHandle h);
// lineHeight: exact pixel height per line (0 = auto from font metrics).
// Base text direction for the document.  Affects layout, hit-testing and
// caret placement together — not just the visual order of glyphs.
EDITOR_API void Editor_SetTextDirectionRtl(EditorHandle h, int rtl);
EDITOR_API int  Editor_GetTextDirectionRtl(EditorHandle h);

EDITOR_API void Editor_SetLineHeight(EditorHandle h, float lineHeightPx);
EDITOR_API void Editor_SetTheme(
    EditorHandle h,
    uint32_t background,      // editor background
    uint32_t foreground,      // text color
    uint32_t lineNumFg,       // line-number gutter text
    uint32_t lineNumBg,       // line-number gutter background
    uint32_t selectionColor,  // selection highlight
    uint32_t caretColor       // caret color
);
// Sets the language for syntax highlighting (0=PlainText, 1=C/C++/C#, 2=Python, 3=JS/TS, 4=HTML, 5=CSS)
EDITOR_API void Editor_SetLanguage(EditorHandle h, int languageId);
// Pixels scrolled per mouse wheel notch (default 60).
EDITOR_API void Editor_SetScrollPixelsPerNotch(EditorHandle h, double px);
// Left gutter width in pixels (0 = no gutter).
EDITOR_API void Editor_SetGutterWidth(EditorHandle h, int px);
// Vertical indentation guide lines. Enabled by default, indent size 4.
EDITOR_API void Editor_SetIndentGuidesEnabled(EditorHandle h, int enabled);
EDITOR_API void Editor_SetIndentSize(EditorHandle h, int spaces);

// ── Focus ────────────────────────────────────────────────────
EDITOR_API void Editor_Focus(EditorHandle h);

// ── Minimap ──────────────────────────────────────────────────
EDITOR_API void Editor_RenderMinimap(EditorHandle h, uint8_t* bgraBuffer, int bmpW, int bmpH, double scrollOffsetPx, double scrollMaxPx);
EDITOR_API void Editor_ResizeMinimap(EditorHandle h, int w, int height);

// ── Callbacks ────────────────────────────────────────────────
EDITOR_API void Editor_SetScrollCallback(
    EditorHandle h, EditorScrollCallback cb, void* userData);
EDITOR_API void Editor_SetTextChangedCallback(
    EditorHandle h, EditorTextChangedCallback cb, void* userData);
EDITOR_API void Editor_SetCaretMovedCallback(
    EditorHandle h, EditorCaretMovedCallback cb, void* userData);
// Pass NULL to unregister and let every key reach the editor again.
EDITOR_API void Editor_SetKeyFilterCallback(
    EditorHandle h, EditorKeyFilterCallback cb, void* userData);
// Pass NULL to unregister.
EDITOR_API void Editor_SetContextMenuCallback(
    EditorHandle h, EditorContextMenuCallback cb, void* userData);

// ============================================================
//  LSP Client API
//  Flat C wrappers around the native LspClient class.
//  Opaque handle; one per language server process.
//
//  Threading: Lsp_* functions are thread-safe (locks inside).
//  The diagnostics callback is invoked on the LSP reader thread —
//  callers (C# P/Invoke) must marshal to the UI thread if needed.
// ============================================================

typedef struct LspClientInstance* LspHandle;

// Severity mirrors LSP 3.17 §3.15.1 (1=Error,2=Warning,3=Info,4=Hint).
typedef int LspDiagnosticSeverity;

// A single published diagnostic.  All string pointers are valid only for
// the duration of the callback — copy if needed.
typedef struct LspDiagnosticItem
{
    int                   startLine;
    int                   startCharacter;
    int                   endLine;
    int                   endCharacter;
    LspDiagnosticSeverity severity;
    const wchar_t*        message;   // UTF-16, null-terminated
    const wchar_t*        source;    // e.g. L"clangd"
    const wchar_t*        code;      // optional, may be NULL
} LspDiagnosticItem;

// Diagnostics callback type.
// |uri|         — document URI (file:///...), UTF-16, null-terminated.
// |items|       — pointer to array of LspDiagnosticItem.
// |itemCount|   — number of elements in |items|. 0 means diagnostics cleared.
// |userData|    — opaque pointer passed to Lsp_SetDiagnosticsCallback.
typedef void (*LspDiagnosticsCallback)(
    const wchar_t*         uri,
    const LspDiagnosticItem* items,
    int                    itemCount,
    void*                  userData);

// ── Lifecycle ────────────────────────────────────────────────

// Create a new LSP client (not started yet).
// |rootUri|: UTF-16 workspace root URI (file:///...).  May be NULL.
EDITOR_API LspHandle Lsp_Create(const wchar_t* rootUri);

// Server-specific initializationOptions (UTF-8 JSON) for the next Lsp_Start. NULL/empty clears them.
EDITOR_API void Lsp_SetInitializationOptions(LspHandle h, const char* jsonUtf8);

// Complete environment for the next Lsp_Start: NAME=VALUE entries separated by '\n'. NULL/empty = inherit the host's.
EDITOR_API void Lsp_SetEnvironment(LspHandle h, const wchar_t* block);

// Spawn the language server and perform the LSP initialize handshake.
// |serverPath|: full path to the language server executable, UTF-16.
// |args|:       command-line arguments, UTF-16.  May be NULL.
// |timeoutMs|:  max milliseconds to wait for initialize to complete.
// Returns 1 on success, 0 on failure.
EDITOR_API int Lsp_Start(LspHandle h,
                         const wchar_t* serverPath,
                         const wchar_t* args,
                         unsigned int   timeoutMs);

// Graceful shutdown (sends shutdown + exit).
EDITOR_API void Lsp_Stop(LspHandle h, unsigned int timeoutMs);

// Destroy the handle and free all resources.  Always safe to call.
EDITOR_API void Lsp_Destroy(LspHandle h);

// Returns the current state:
//   0 = Stopped, 1 = Initializing, 2 = Ready, 3 = ShuttingDown
EDITOR_API int Lsp_GetState(LspHandle h);

// ── Callbacks ────────────────────────────────────────────────

// Register the diagnostics callback.  Pass NULL to unregister.
EDITOR_API void Lsp_SetDiagnosticsCallback(
    LspHandle h, LspDiagnosticsCallback cb, void* userData);

// Response callback type for requests issued via Lsp_SendRequest.
// |requestId|  — the value Lsp_SendRequest returned.
// |method|     — the method the request was issued for, UTF-16.  Lets one sink
//                demultiplex hover/definition/rename/... without its own table.
// |resultJson| — the response "result" member as UTF-8 JSON, "null" if absent.
// |errorJson|  — the response "error" member as UTF-8 JSON, NULL on success.
// All pointers are valid only for the duration of the call — copy what you keep.
// Invoked on the LSP reader thread; marshal to the UI thread before touching UI.
typedef void (*LspResponseCallback)(
    int                    requestId,
    const wchar_t*         method,
    const char*            resultJson,
    const char*            errorJson,
    void*                  userData);

// Register the response callback.  Pass NULL to unregister.
EDITOR_API void Lsp_SetResponseCallback(
    LspHandle h, LspResponseCallback cb, void* userData);

// ── Document synchronization ─────────────────────────────────

// Notify the server a document was opened.
// |uri|        — file:// URI, UTF-16.
// |languageId| — e.g. L"cpp", L"python", UTF-16.
// |version|    — document version (starts at 1, must increment).
// |textUtf8|   — full document text, UTF-8.
EDITOR_API void Lsp_OpenDocument(
    LspHandle h,
    const wchar_t* uri,
    const wchar_t* languageId,
    int            version,
    const char*    textUtf8);

// Send a full-content change notification.
EDITOR_API void Lsp_ChangeDocument(
    LspHandle h,
    const wchar_t* uri,
    int            version,
    const char*    newTextUtf8);

// Notify the server a document was closed.
EDITOR_API void Lsp_CloseDocument(LspHandle h, const wchar_t* uri);

// ── Requests ─────────────────────────────────────────────────

// Issue an arbitrary LSP request and return its request id, or -1 if it could
// not be sent (no handle, server not Ready, or malformed params).
//
// |method|         — LSP method name, UTF-8 (e.g. "textDocument/hover").
// |paramsJsonUtf8| — the "params" object as UTF-8 JSON.  NULL or "" sends {}.
//
// The reply arrives on the callback registered with Lsp_SetResponseCallback,
// carrying the same request id.  This is deliberately a single generic bridge
// rather than one export per feature: the JSON shape of each LSP result is
// parsed on the managed side, so adding a feature needs no native change.
EDITOR_API int Lsp_SendRequest(
    LspHandle   h,
    const char* method,
    const char* paramsJsonUtf8);

// Copy the server's advertised capabilities (the "capabilities" object from the
// initialize response) as UTF-8 JSON into |buffer|.
//
// Returns the number of bytes the full value needs, excluding the NUL.  Pass
// buffer = NULL (or bufLen = 0) to query the size first.  Returns 0 before the
// handshake completes.  Callers use this to avoid issuing requests the server
// never advertised support for.
EDITOR_API int Lsp_GetServerCapabilities(
    LspHandle h, char* buffer, int bufLen);

// ── Cancellation ─────────────────────────────────────────────

// Cancel an in-flight request by its request ID (best-effort).
EDITOR_API void Lsp_CancelRequest(LspHandle h, int requestId);

#ifdef __cplusplus
} // extern "C"
#endif