using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.LogicalTree;

namespace HIDE.Views;

/// <summary>Find / Replace in the active editor (ported, simplified, from IDEWindow.Editor.Find).</summary>
public partial class IDEWindow
{
    private List<(int Start, int Length)> _findMatches = new();
    private int _findIndex = -1;

    private void InitFind()
    {
        var p = EditorPopupsPart;
        var popup = p.EditorFindPopup;
        popup.PlacementTarget = EditorWorkspacePart.CodeEditor;
        popup.Placement = PlacementMode.AnchorAndGravity;
        popup.PlacementAnchor = PopupAnchor.TopRight;
        popup.PlacementGravity = PopupGravity.BottomLeft;
        popup.HorizontalOffset = -24;
        popup.VerticalOffset = 6;
        popup.IsLightDismissEnabled = false;

        p.FindInputBox.TextChanged += (_, _) => RunFind(moveSelection: true);
        p.FindInputBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { FindStep(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1); e.Handled = true; }
            else if (e.Key == Key.Escape) { CloseFind(); e.Handled = true; }
        };
        p.ReplaceInputBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { if (e.KeyModifiers.HasFlag(KeyModifiers.Control)) ReplaceAll(); else ReplaceCurrent(); e.Handled = true; }
            else if (e.Key == Key.Escape) { CloseFind(); e.Handled = true; }
        };
        foreach (var t in new[] { p.FindCaseBtn, p.FindWordBtn, p.FindRegexBtn })
            t.IsCheckedChanged += (_, _) => RunFind(moveSelection: true);
        p.ToggleReplaceBtn.IsCheckedChanged += (_, _) => p.ReplaceRow.IsVisible = p.ToggleReplaceBtn.IsChecked == true;

        foreach (var b in popup.GetLogicalDescendants().OfType<Button>())
        {
            switch (ToolTip.GetTip(b) as string)
            {
                case "Next Match (Enter)": b.Click += (_, _) => FindStep(1); break;
                case "Previous Match (Shift+Enter)": b.Click += (_, _) => FindStep(-1); break;
                case "Close (Escape)": b.Click += (_, _) => CloseFind(); break;
                case "Replace (Enter)": b.Click += (_, _) => ReplaceCurrent(); break;
                case "Replace All (Ctrl+Alt+Enter)": b.Click += (_, _) => ReplaceAll(); break;
            }
        }
    }

    private void OpenFind(bool replace)
    {
        if (_editor == null || _activeDoc == null) return;
        var p = EditorPopupsPart;
        var (s, e) = _editor.Selection;
        var text = _editor.Text;
        if (e > s && e - s < 200 && !text.Substring(s, e - s).Contains('\n')) p.FindInputBox.Text = text.Substring(s, e - s);
        if (replace) p.ToggleReplaceBtn.IsChecked = true;
        p.EditorFindPopup.IsOpen = true;
        p.FindInputBox.Focus();
        p.FindInputBox.SelectAll();
        RunFind(moveSelection: false);
    }

    private void CloseFind()
    {
        EditorPopupsPart.EditorFindPopup.IsOpen = false;
        _editor?.FocusEditor();
    }

    private Regex? BuildFindRegex()
    {
        var p = EditorPopupsPart;
        string q = p.FindInputBox.Text ?? "";
        if (q.Length == 0) return null;
        try
        {
            string pattern = p.FindRegexBtn.IsChecked == true ? q : Regex.Escape(q);
            if (p.FindWordBtn.IsChecked == true) pattern = @"\b(?:" + pattern + @")\b";
            var opts = RegexOptions.Multiline | (p.FindCaseBtn.IsChecked == true ? RegexOptions.None : RegexOptions.IgnoreCase);
            return new Regex(pattern, opts);
        }
        catch (ArgumentException) { return null; }
    }

    private void RunFind(bool moveSelection)
    {
        var p = EditorPopupsPart;
        _findMatches = new();
        _findIndex = -1;
        var rx = BuildFindRegex();
        if (rx == null || _editor == null)
        {
            p.FindCounterText.Text = (p.FindInputBox.Text ?? "").Length == 0 ? "" : "No results";
            return;
        }
        var text = _editor.Text;
        foreach (Match m in rx.Matches(text))
        {
            if (m.Length == 0) continue;
            _findMatches.Add((m.Index, m.Length));
            if (_findMatches.Count >= 20000) break;
        }
        if (_findMatches.Count == 0) { p.FindCounterText.Text = "No results"; return; }

        int caret = _editor.Selection.Start;
        int idx = _findMatches.FindIndex(m => m.Start >= caret);
        _findIndex = idx < 0 ? 0 : idx;
        if (moveSelection) SelectMatch();
        else UpdateFindCounter();
    }

    private void FindStep(int dir)
    {
        if (_findMatches.Count == 0) { RunFind(moveSelection: true); return; }
        _findIndex = (_findIndex + dir + _findMatches.Count) % _findMatches.Count;
        SelectMatch();
    }

    private void SelectMatch()
    {
        if (_editor == null || _findIndex < 0 || _findIndex >= _findMatches.Count) return;
        var (s, len) = _findMatches[_findIndex];
        _editor.Selection = (s, s + len);
        UpdateFindCounter();
    }

    private void UpdateFindCounter() =>
        EditorPopupsPart.FindCounterText.Text = _findMatches.Count == 0 ? "No results" : $"{_findIndex + 1}/{_findMatches.Count}";

    private string ReplacementFor(Match m, Regex rx)
    {
        var p = EditorPopupsPart;
        string rep = p.ReplaceInputBox.Text ?? "";
        string result = p.FindRegexBtn.IsChecked == true ? m.Result(rep) : rep;
        if (p.ReplacePreserveCaseBtn.IsChecked == true && m.Value.Length > 0)
        {
            if (m.Value.All(c => !char.IsLetter(c) || char.IsUpper(c))) result = result.ToUpperInvariant();
            else if (char.IsUpper(m.Value[0])) result = char.ToUpperInvariant(result.FirstOrDefault()) + (result.Length > 1 ? result.Substring(1) : "");
        }
        return result;
    }

    private void ReplaceCurrent()
    {
        var rx = BuildFindRegex();
        if (rx == null || _editor == null || _findMatches.Count == 0) return;
        var (s, len) = _findMatches[Math.Max(0, _findIndex)];
        var text = _editor.Text;
        var m = rx.Match(text, s);
        if (!m.Success || m.Index != s) { RunFind(true); return; }

        _editor.Selection = (s, s + len);
        _editor.InsertText(ReplacementFor(m, rx));
        RunFind(moveSelection: true);
    }

    private void ReplaceAll()
    {
        var rx = BuildFindRegex();
        if (rx == null || _editor == null) return;
        var text = _editor.Text;
        int count = 0;
        string result = rx.Replace(text, m => { if (m.Length == 0) return m.Value; count++; return ReplacementFor(m, rx); });
        if (count == 0) return;

        // One undo step for the whole replacement.
        _editor.BeginUndoGroup();
        _editor.SelectAll();
        _editor.InsertText(result);
        _editor.EndUndoGroup();
        RunFind(moveSelection: false);
        StatusText.Text = $"Replaced {count} occurrence{(count == 1 ? "" : "s")}";
    }
}
