using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace HIDE.Editor;

/// <summary>Managed fallback used when the native editor engine cannot load (or on non-Windows).</summary>
public sealed class PlainEditorSurface : TextBox, IEditorSurface
{
    protected override Type StyleKeyOverride => typeof(TextBox);

    public new string Text
    {
        get => base.Text ?? "";
        set => base.Text = value;
    }

    public event Action? TextChanged;
    public event Action<int, int>? CaretMoved;
    public bool IsNative => false;

    public PlainEditorSurface()
    {
        AcceptsReturn = true;
        AcceptsTab = true;
        TextWrapping = TextWrapping.NoWrap;
        FontFamily = new FontFamily("Consolas");
        FontSize = 13;
        Background = Brushes.Transparent;
        Foreground = HIDE.Services.Theme.Brush("#D4D4D4");
        BorderThickness = new Thickness(0);
        Padding = new Thickness(12, 8);
        base.TextChanged += (_, _) => TextChanged?.Invoke();
        PropertyChanged += (_, e) =>
        {
            if (e.Property != CaretIndexProperty) return;
            var t = base.Text ?? "";
            int idx = Math.Min(CaretIndex, t.Length);
            int line = 0, last = -1;
            for (int i = 0; i < idx; i++) if (t[i] == '\n') { line++; last = i; }
            CaretMoved?.Invoke(line, idx - last - 1);
        };
    }

    /// <summary>Ctrl+Up / Ctrl+Down jump to the top / bottom of the text; with Shift they select up to there.</summary>
    protected override void OnKeyDown(Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key is Avalonia.Input.Key.Up or Avalonia.Input.Key.Down
            && (e.KeyModifiers & ~Avalonia.Input.KeyModifiers.Shift) == Avalonia.Input.KeyModifiers.Control)
        {
            var target = e.Key == Avalonia.Input.Key.Up ? 0 : (base.Text ?? "").Length;
            if (e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Shift)) { SelectionEnd = target; CaretIndex = target; }
            else { CaretIndex = target; SelectionStart = SelectionEnd = target; }
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    public (int Start, int End) Selection
    {
        get => (Math.Min(SelectionStart, SelectionEnd), Math.Max(SelectionStart, SelectionEnd));
        set { SelectionStart = value.Start; SelectionEnd = value.End; }
    }
    public void InsertText(string text)
    {
        var (s, e) = Selection;
        var t = base.Text ?? "";
        base.Text = t.Substring(0, s) + text + t.Substring(e);
        CaretIndex = s + text.Length;
    }
    public void BeginUndoGroup() { }
    public void EndUndoGroup() { }
    public void ApplyAppearance(string family, float sizePt, int tabSize, bool wordWrap)
    {
        FontFamily = new FontFamily(family);
        FontSize = sizePt * 96.0 / 72.0;
        TextWrapping = wordWrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
    }
    public void SetLanguage(int languageId) { }
    public void FocusEditor() => Focus();
    public void Undo() => base.Undo();
    public void Redo() => base.Redo();
    public new void Cut() => base.Cut();
    public new void Copy() => base.Copy();
    public new void Paste() => base.Paste();
    public new void SelectAll() => base.SelectAll();
    public void ScrollToLine(int line) { }
}
