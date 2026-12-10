#include "EditorDocument.h"
#include <algorithm>
#include <cassert>

// ============================================================
//  EditorDocument implementation
// ============================================================

EditorDocument::EditorDocument()
{
    RebuildLineTable();
}

void EditorDocument::SetText(const wchar_t* text, int length)
{
    m_text.assign(text, text + length);
    // Normalize CRLF → LF for simpler internal handling.
    std::wstring normalised;
    normalised.reserve(m_text.size());
    for (size_t i = 0; i < m_text.size(); ++i) {
        if (m_text[i] == L'\r') {
            if (i + 1 < m_text.size() && m_text[i + 1] == L'\n')
                ++i; // skip CR of CRLF
            normalised += L'\n';
        } else {
            normalised += m_text[i];
        }
    }
    m_text = std::move(normalised);
    selStart = 0;
    selEnd   = 0;
    extraCarets.clear();  // offsets from the old text mean nothing in the new
    m_dirty  = false;
    m_undoStack.clear();
    m_redoStack.clear();
    RebuildLineTable();
}

void EditorDocument::RebuildLineTable()
{
    m_lineStarts.clear();
    m_lineStarts.push_back(0); // line 0 always starts at offset 0
    for (int i = 0; i < static_cast<int>(m_text.size()); ++i) {
        if (m_text[i] == L'\n')
            m_lineStarts.push_back(i + 1);
    }
}

void EditorDocument::UpdateLineTableForEdit(int editPos, int removedLen, int insertedLen)
{
    size_t oldLineCount = m_lineStarts.size();
    RebuildLineTable();
    int newLineCount = static_cast<int>(m_lineStarts.size());
    m_lastEditLineCountChanged = (newLineCount != oldLineCount);
    m_lastEditLineDelta = newLineCount - static_cast<int>(oldLineCount);

    int l = 0, c = 0;
    OffsetToLineCol(editPos, l, c);
    m_lastEditLine = l;
}

int EditorDocument::GetLineStart(int line) const
{
    if (line <= 0) return 0;
    if (line >= static_cast<int>(m_lineStarts.size()))
        return static_cast<int>(m_text.size());
    return m_lineStarts[line];
}

int EditorDocument::GetLineEnd(int line) const
{
    // The last line has no newline after it (GetLineStart would return the text length for line + 1, and
    // "one before that" would cut off its final character when the file does not end with a newline).
    if (line + 1 >= static_cast<int>(m_lineStarts.size()))
        return static_cast<int>(m_text.size());
    int start = GetLineStart(line);
    int nextStart = GetLineStart(line + 1);
    // nextStart points past the newline; line content ends just before it.
    if (nextStart > start && nextStart <= static_cast<int>(m_text.size())) {
        // The newline itself is at nextStart - 1.
        return nextStart - 1;
    }
    return static_cast<int>(m_text.size());
}

std::wstring EditorDocument::GetLineContent(int line) const
{
    int s = GetLineStart(line);
    int e = GetLineEnd(line);
    if (s >= e || s < 0 || s >= static_cast<int>(m_text.size())) return {};
    e = std::min(e, static_cast<int>(m_text.size()));
    return m_text.substr(s, e - s);
}

std::wstring_view EditorDocument::GetLineView(int line) const
{
    int s = GetLineStart(line);
    int e = GetLineEnd(line);
    if (s >= e || s < 0 || s >= static_cast<int>(m_text.size())) return {};
    e = std::min(e, static_cast<int>(m_text.size()));
    return std::wstring_view(m_text.data() + s, e - s);
}

int EditorDocument::GetLeadingIndentColumns(int line, int indentSize) const
{
    std::wstring_view view = GetLineView(line);
    if (view.empty()) return 0;

    int cols = 0;
    for (wchar_t ch : view) {
        if (ch == L' ') cols += 1;
        else if (ch == L'\t') cols += indentSize - (cols % indentSize);
        else break;
    }
    return cols;
}

void EditorDocument::OffsetToLineCol(int offset, int& outLine, int& outCol) const
{
    if (m_lineStarts.empty()) {
        outLine = 0;
        outCol = 0;
        return;
    }
    offset = std::clamp(offset, 0, static_cast<int>(m_text.size()));
    // Binary search for the line containing 'offset'.
    int lo = 0, hi = static_cast<int>(m_lineStarts.size()) - 1;
    while (lo < hi) {
        int mid = (lo + hi + 1) / 2;
        if (m_lineStarts[mid] <= offset) lo = mid;
        else hi = mid - 1;
    }
    outLine = lo;
    outCol  = offset - m_lineStarts[lo];
}

int EditorDocument::LineColToOffset(int line, int col) const
{
    int start = GetLineStart(line);
    int end   = GetLineEnd(line);
    return std::clamp(start + col, start, end);
}

void EditorDocument::Insert(const wchar_t* text, int length)
{
    if (!text || length <= 0) return;

    // Normalize CRLF → LF to maintain consistent single '\n' indexing
    std::wstring normalized;
    normalized.reserve(length);
    for (int i = 0; i < length; ++i) {
        if (text[i] == L'\r') {
            if (i + 1 < length && text[i + 1] == L'\n')
                ++i;
            normalized += L'\n';
        } else {
            normalized += text[i];
        }
    }

    // Replace [selStart, selEnd) with the new text.
    int lo = std::min(selStart, selEnd);
    int hi = std::max(selStart, selEnd);
    lo = std::clamp(lo, 0, static_cast<int>(m_text.size()));
    hi = std::clamp(hi, 0, static_cast<int>(m_text.size()));

    int removedLen = hi - lo;
    int insLen = static_cast<int>(normalized.size());
    m_text.replace(lo, removedLen, normalized.data(), insLen);
    UpdateLineTableForEdit(lo, removedLen, insLen);
    selStart = selEnd = lo + insLen;
    m_dirty = true;
}

void EditorDocument::DeleteSelection(bool backspace)
{
    int lo = std::min(selStart, selEnd);
    int hi = std::max(selStart, selEnd);
    lo = std::clamp(lo, 0, static_cast<int>(m_text.size()));
    hi = std::clamp(hi, 0, static_cast<int>(m_text.size()));

    if (lo == hi) {
        // Nothing selected — delete the character before the caret.
        if (backspace && lo > 0) {
            lo -= 1;
            hi  = lo + 1;
        } else {
            return; // nothing to do
        }
    }
    int removedLen = hi - lo;
    m_text.erase(lo, removedLen);
    UpdateLineTableForEdit(lo, removedLen, 0);
    selStart = selEnd = lo;
    m_dirty = true;
}

void EditorDocument::DeleteForward()
{
    int lo = std::min(selStart, selEnd);
    int hi = std::max(selStart, selEnd);
    lo = std::clamp(lo, 0, static_cast<int>(m_text.size()));
    hi = std::clamp(hi, 0, static_cast<int>(m_text.size()));

    if (lo < hi) {
        // Selection present — delete it.
        DeleteSelection(false);
        return;
    }
    if (lo < static_cast<int>(m_text.size())) {
        m_text.erase(lo, 1);
        UpdateLineTableForEdit(lo, 1, 0);
        selStart = selEnd = lo;
        m_dirty = true;
    }
}

// ── Undo / Redo ──────────────────────────────────────────────

void EditorDocument::BeginUndoTransaction()
{
    if (m_transactionDepth == 0) CommitUndo();
    m_transactionDepth++;
}

void EditorDocument::EndUndoTransaction()
{
    if (m_transactionDepth > 0) m_transactionDepth--;
}

void EditorDocument::CommitUndo()
{
    if (m_transactionDepth > 0) return;
    if (m_undoStack.size() >= kMaxUndoDepth)
        m_undoStack.erase(m_undoStack.begin());
    m_undoStack.push_back({ m_text, selStart, selEnd });
    m_redoStack.clear();
}

void EditorDocument::Undo()
{
    if (m_undoStack.empty()) return;
    // Push current state to redo stack.
    m_redoStack.push_back({ m_text, selStart, selEnd });
    auto& snap = m_undoStack.back();
    m_text    = snap.text;
    selStart  = snap.selStart;
    selEnd    = snap.selEnd;
    // A snapshot restores one caret; secondary carets belonged to the edit
    // being undone and have no meaning against the restored text.
    extraCarets.clear();
    m_undoStack.pop_back();
    m_dirty = true;
    RebuildLineTable();
    // Whole-text swap: force the view to fully clear its layout cache
    // rather than trusting stale per-edit line-diff bookkeeping.
    m_lastEditLineCountChanged = true;
}

void EditorDocument::Redo()
{
    if (m_redoStack.empty()) return;
    m_undoStack.push_back({ m_text, selStart, selEnd });
    auto& snap = m_redoStack.back();
    m_text    = snap.text;
    selStart  = snap.selStart;
    selEnd    = snap.selEnd;
    // A snapshot restores one caret; secondary carets belonged to the edit
    // being undone and have no meaning against the restored text.
    extraCarets.clear();
    m_redoStack.pop_back();
    m_dirty = true;
    RebuildLineTable();
    m_lastEditLineCountChanged = true;
}

bool EditorDocument::CanUndo() const { return !m_undoStack.empty(); }
bool EditorDocument::CanRedo() const { return !m_redoStack.empty(); }

// ── Multiple carets ─────────────────────────────────────────

EditorDocument::CaretRange EditorDocument::GetCaret(int index) const
{
    if (index <= 0) return { selStart, selEnd };
    int i = index - 1;
    if (i >= static_cast<int>(extraCarets.size())) return { selStart, selEnd };
    return extraCarets[i];
}

void EditorDocument::SetCaret(int index, int start, int end)
{
    if (start > end) std::swap(start, end);
    if (index <= 0) { selStart = start; selEnd = end; return; }
    int i = index - 1;
    if (i < static_cast<int>(extraCarets.size())) extraCarets[i] = { start, end };
}

void EditorDocument::AddCaret(int start, int end)
{
    if (start > end) std::swap(start, end);
    int len = static_cast<int>(m_text.size());
    start = std::clamp(start, 0, len);
    end   = std::clamp(end,   0, len);

    if (start == selStart && end == selEnd) return;
    for (const auto& c : extraCarets)
        if (c.start == start && c.end == end) return;

    extraCarets.push_back({ start, end });
}

void EditorDocument::ClampCarets()
{
    int len = static_cast<int>(m_text.size());
    selStart = std::clamp(selStart, 0, len);
    selEnd   = std::clamp(selEnd,   0, len);
    for (auto& c : extraCarets) {
        c.start = std::clamp(c.start, 0, len);
        c.end   = std::clamp(c.end,   0, len);
    }
}

void EditorDocument::NormalizeCarets()
{
    if (extraCarets.empty()) return;
    ClampCarets();

    std::vector<CaretRange> all;
    all.reserve(extraCarets.size() + 1);
    all.push_back({ selStart, selEnd });
    all.insert(all.end(), extraCarets.begin(), extraCarets.end());

    std::sort(all.begin(), all.end(), [](const CaretRange& a, const CaretRange& b) {
        return a.start != b.start ? a.start < b.start : a.end < b.end;
    });

    // Merge carets that have collided.  Two zero-width carets at the same
    // offset are the same caret; two selections that touch become one.
    std::vector<CaretRange> merged;
    for (const auto& c : all) {
        if (!merged.empty() && c.start <= merged.back().end) {
            merged.back().end = std::max(merged.back().end, c.end);
            continue;
        }
        merged.push_back(c);
    }

    // The last caret in document order is the primary: that is the one the
    // view keeps on screen, which matches where typing visibly continues.
    selStart = merged.back().start;
    selEnd   = merged.back().end;
    merged.pop_back();
    extraCarets = std::move(merged);
}
