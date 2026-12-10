#pragma once
#include <string>
#include <vector>
#include <stdint.h>

// ============================================================
//  EditorDocument
//  Stores the document text as a flat wstring plus a pre-built
//  line-start offset table for O(1) line→offset access.
// ============================================================

class EditorDocument {
public:
    EditorDocument();

    // Replace entire content. Rebuilds line table.
    void SetText(const wchar_t* text, int length);

    // Full text access.
    const std::wstring& GetText() const { return m_text; }
    int GetTextLength() const { return static_cast<int>(m_text.size()); }

    // Line access (0-based).
    int GetLineCount() const { return static_cast<int>(m_lineStarts.size()); }

    // Returns the char offset of the first character of 'line' (0-based).
    // Returns m_text.size() for line == GetLineCount() (sentinel).
    int GetLineStart(int line) const;

    // Returns the char offset just past the last non-newline char of 'line'.
    int GetLineEnd(int line) const;

    // Returns the content of 'line' without the trailing newline.
    std::wstring GetLineContent(int line) const;
    std::wstring_view GetLineView(int line) const;
    int GetLeadingIndentColumns(int line, int indentSize = 4) const;

    // ── Caret & selection ────────────────────────────────────
    // All offsets are wchar_t positions in m_text.
    int selStart{ 0 };
    int selEnd{ 0 };   // selEnd >= selStart always; caret is at selEnd

    // ── Multiple carets ──────────────────────────────────────
    // The primary caret stays in selStart/selEnd, so every existing caller
    // keeps working unchanged with one caret.  Secondary carets live here;
    // code that must treat them uniformly goes through CaretCount()/GetCaret()/
    // SetCaret(), where index 0 is always the primary.
    struct CaretRange { int start{ 0 }; int end{ 0 }; };
    std::vector<CaretRange> extraCarets;

    int  CaretCount() const { return 1 + static_cast<int>(extraCarets.size()); }
    CaretRange GetCaret(int index) const;
    void SetCaret(int index, int start, int end);

    // Adds a secondary caret.  A caret that coincides with one already present
    // is dropped rather than stacking invisibly.
    void AddCaret(int start, int end);
    void ClearExtraCarets() { extraCarets.clear(); }

    // Sorts carets by position and merges any that have come to overlap — an
    // edit at one caret can push another onto it.  The last caret in document
    // order becomes the primary, which is where the view scrolls to.
    void NormalizeCarets();

    // Clamps every caret into [0, text length]; called after any edit that
    // changed the document out from under them.
    void ClampCarets();

    // Convert a flat offset to (line, col) — col is 0-based chars from line start.
    void OffsetToLineCol(int offset, int& outLine, int& outCol) const;
    int  LineColToOffset(int line, int col) const;

    // ── Editing ──────────────────────────────────────────────
    // Insert 'text' replacing [selStart, selEnd). Adjusts sel* after.
    void Insert(const wchar_t* text, int length);
    // Delete [selStart, selEnd). If selStart==selEnd, deletes char before caret.
    void DeleteSelection(bool backspace);
    // Delete [selStart, selEnd+1). If selStart==selEnd, deletes char after caret.
    void DeleteForward();

    bool IsDirty() const { return m_dirty; }
    void ClearDirty() { m_dirty = false; }

    // ── Undo/Redo ────────────────────────────────────────────
    void CommitUndo();  // snapshot current state
    void Undo();
    void Redo();
    bool CanUndo() const;
    bool CanRedo() const;

    void BeginUndoTransaction();
    void EndUndoTransaction();

    // Returns true if the most recently applied edit changed the number of
    // lines in the document (i.e. a newline was inserted or removed).  The
    // view uses this to decide whether the renderer's per-line layout cache
    // can be spot-invalidated (single line) or must be fully cleared
    // (line indices downstream of the edit have shifted).
    bool LastEditChangedLineCount() const { return m_lastEditLineCountChanged; }
    // The line index the most recent edit started on — used together with
    // LastEditChangedLineCount() to invalidate only the affected line.
    int  LastEditLine() const { return m_lastEditLine; }
    int  LastEditLineDelta() const { return m_lastEditLineDelta; }


private:
    std::wstring m_text;
    std::vector<int> m_lineStarts;  // m_lineStarts[i] = offset of first char of line i
    bool m_dirty{ false };
    bool m_lastEditLineCountChanged{ false };
    int  m_lastEditLine{ 0 };
    int  m_lastEditLineDelta{ 0 };
    int  m_transactionDepth{ 0 };

    void RebuildLineTable();
    // Incrementally patches m_lineStarts for a single splice at [editPos,
    // editPos+removedLen) being replaced by insertedLen new chars already
    // written into m_text. O(affected lines) instead of O(document length).
    void UpdateLineTableForEdit(int editPos, int removedLen, int insertedLen);

    // Undo stack: each entry is a snapshot {text, selStart, selEnd}.
    struct Snapshot { std::wstring text; int selStart, selEnd; };
    std::vector<Snapshot> m_undoStack;
    std::vector<Snapshot> m_redoStack;
    static constexpr int kMaxUndoDepth = 200;
};
