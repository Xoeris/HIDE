using System;

namespace HIDE.Editor;

/// <summary>What the IDE needs from a code editor, whether it is the native Direct2D engine or the plain fallback.</summary>
public interface IEditorSurface
{
    string Text { get; set; }
    /// <summary>Raised after the user edits the text (may also fire once after <see cref="Text"/> is set).</summary>
    event Action? TextChanged;
    /// <summary>0-based line and column.</summary>
    event Action<int, int>? CaretMoved;
    void SetLanguage(int languageId);
    void FocusEditor();
    void Undo();
    void Redo();
    void Cut();
    void Copy();
    void Paste();
    void SelectAll();
    void ScrollToLine(int line);
    /// <summary>Selected range as character offsets (start == end for a bare caret).</summary>
    (int Start, int End) Selection { get; set; }
    /// <summary>Replaces the current selection (or inserts at the caret).</summary>
    void InsertText(string text);
    void BeginUndoGroup();
    void EndUndoGroup();
    /// <summary>Font family, size in points, tab width and word wrap.</summary>
    void ApplyAppearance(string family, float sizePt, int tabSize, bool wordWrap);
    bool IsNative { get; }
}
