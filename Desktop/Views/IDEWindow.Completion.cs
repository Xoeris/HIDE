using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HIDE.Lsp;

namespace HIDE.Views;

/// <summary>Completion list (ported from IDEWindow.LanguageServices.Completion).</summary>
public partial class IDEWindow
{
    private List<LspCompletionItem> _completionAll = new();
    private int _completionAnchor = -1;      // offset where the word being completed starts
    private CancellationTokenSource? _completionCts;
    private bool CompletionOpen => EditorPopupsPart.EditorCompletionPopup.IsOpen;

    private void InitCompletionUi()
    {
        var list = EditorPopupsPart.CompletionList;
        list.ItemTemplate = new FuncDataTemplate<LspCompletionItem>((it, _) =>
        {
            if (it == null) return new Grid();   // Avalonia builds with null while recycling rows on a refilter
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(2, 1) };
            row.Children.Add(new TextBlock { Text = KindGlyph(it.Kind), Foreground = HIDE.Services.Theme.Brush("#4EC9B0"), Width = 18, FontFamily = new FontFamily("Consolas"), FontSize = 12 });
            var label = new TextBlock { Text = it.Label, Foreground = HIDE.Services.Theme.Brush("#FFFFFF"), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(label, 1);
            row.Children.Add(label);
            var detail = new TextBlock { Text = it.Detail, Foreground = HIDE.Services.Theme.Brush("#888888"), FontSize = 11, Margin = new Thickness(12, 0, 0, 0), MaxWidth = 160, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(detail, 2);
            row.Children.Add(detail);
            return row;
        });
        list.DoubleTapped += (_, _) => AcceptCompletion();
        list.SelectionChanged += (_, _) => UpdateCompletionDetail();
    }

    private static string KindGlyph(LspCompletionItemKind k) => k switch
    {
        LspCompletionItemKind.Method or LspCompletionItemKind.Function or LspCompletionItemKind.Constructor => "ƒ",
        LspCompletionItemKind.Field or LspCompletionItemKind.Property or LspCompletionItemKind.Variable => "▫",
        LspCompletionItemKind.Class or LspCompletionItemKind.Struct or LspCompletionItemKind.Interface => "◇",
        LspCompletionItemKind.Keyword => "k",
        LspCompletionItemKind.Module => "▣",
        _ => "·",
    };

    private int WordStart(string text, int caret)
    {
        int i = Math.Min(caret, text.Length);
        while (i > 0 && (char.IsLetterOrDigit(text[i - 1]) || text[i - 1] == '_')) i--;
        return i;
    }

    /// <summary>Called after every editor change: opens the list on '.', and refilters while it is open.</summary>
    private void OnCompletionTextChanged()
    {
        if (_editor == null || _activeDoc == null || _lsp == null) return;
        var text = _editor.Text;
        int caret = _editor.Selection.End;
        if (CompletionOpen)
        {
            int start = WordStart(text, caret);
            if (_completionAnchor < 0 || start < _completionAnchor || (start == caret && (caret == 0 || text[caret - 1] != '.'))) { CloseCompletion(); return; }
            FilterCompletion(text.Substring(_completionAnchor, Math.Max(0, caret - _completionAnchor)));
        }
        else if (caret > 0 && text[caret - 1] == '.')
        {
            TriggerCompletion(".");
        }
    }

    private void TriggerCompletion(string? triggerChar)
    {
        var c = CurrentLspContext();
        if (c == null || _editor == null) { StatusText.Text = "No language server for this file."; return; }
        var (uri, lang, pos) = c.Value;
        string text = _editor.Text;
        int caret = _editor.Selection.End;
        int anchor = triggerChar == "." ? caret : WordStart(text, caret);

        _completionCts?.Cancel();
        var cts = _completionCts = new CancellationTokenSource();
        _ = RunLspAsync("Completion", async m =>
        {
            var items = await m.RequestCompletionAsync(lang, uri, pos, triggerChar, cts.Token);
            if (cts.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_editor == null || items.Count == 0) { StatusText.Text = "No suggestions."; return; }
                _completionAll = items.OrderBy(i => i.SortText.Length > 0 ? i.SortText : i.Label, StringComparer.OrdinalIgnoreCase).ToList();
                _completionAnchor = anchor;
                var t = _editor.Text;
                int now = _editor.Selection.End;
                FilterCompletion(now >= anchor ? t.Substring(anchor, now - anchor) : "");
                StatusText.Text = "Ready";
            });
        });
    }

    private void FilterCompletion(string prefix)
    {
        var p = EditorPopupsPart;
        var matches = _completionAll
            .Where(i => prefix.Length == 0 || i.MatchText.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || i.MatchText.Contains(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(i => i.MatchText.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Take(60).ToList();
        if (matches.Count == 0) { CloseCompletion(); return; }
        p.CompletionList.ItemsSource = matches;
        p.CompletionList.SelectedIndex = 0;
        if (!p.EditorCompletionPopup.IsOpen)
        {
            PlacePopupAtCaret(p.EditorCompletionPopup);
            p.EditorCompletionPopup.IsOpen = true;
            // The popup is its own window on Windows and takes activation when it opens; give the keyboard back to
            // the editor so typing keeps going there and its key filter drives the list (arrows, Enter/Tab, Esc).
            Dispatcher.UIThread.Post(() => _editor?.FocusEditor(), DispatcherPriority.Input);
        }
    }

    private void UpdateCompletionDetail()
    {
        var p = EditorPopupsPart;
        if (p.CompletionList.SelectedItem is LspCompletionItem it && (it.Documentation.Length > 0 || it.Detail.Length > 0))
        {
            p.CompletionDetailText.Text = it.Documentation.Length > 0 ? it.Documentation : it.Detail;
            p.CompletionDetailBorder.IsVisible = true;
        }
        else p.CompletionDetailBorder.IsVisible = false;
    }

    private void CloseCompletion()
    {
        EditorPopupsPart.EditorCompletionPopup.IsOpen = false;
        _completionAnchor = -1;
    }

    private void MoveCompletion(int delta)
    {
        var l = EditorPopupsPart.CompletionList;
        if (l.ItemCount == 0) return;
        l.SelectedIndex = Math.Clamp(l.SelectedIndex + delta, 0, l.ItemCount - 1);
        l.ScrollIntoView(l.SelectedIndex);
    }

    private void AcceptCompletion()
    {
        if (_editor == null || EditorPopupsPart.CompletionList.SelectedItem is not LspCompletionItem item || _completionAnchor < 0) { CloseCompletion(); return; }
        int caret = _editor.Selection.End;
        int start = _completionAnchor;   // read before CloseCompletion resets it to -1
        string insert = item.TextEdit?.NewText is { Length: > 0 } ne ? ne : (item.InsertText.Length > 0 ? item.InsertText : item.Label);
        // A server textEdit says exactly which range to replace (TypeScript's can include the '.'); it was computed
        // when the list was requested, so it is extended to the caret to also cover what was typed since.
        if (item.TextEdit is { } edit)
        {
            var mapper = new LspPositionMapper(_editor.Text);
            start = Math.Min(mapper.ToOffset(edit.Range.Start), caret);
            caret = Math.Max(mapper.ToOffset(edit.Range.End), caret);
        }
        // Snippet placeholders ($1, ${1:name}, $0) are not supported yet, so strip them to plain text.
        insert = System.Text.RegularExpressions.Regex.Replace(insert, @"\$\{\d+:([^}]*)\}|\$\d+", m => m.Groups[1].Success ? m.Groups[1].Value : "");
        CloseCompletion();
        _editor.Selection = (start, caret);
        _editor.InsertText(insert);
        _editor.FocusEditor();
    }

    /// <summary>Keys the completion list needs while it is open (called from the native key filter).</summary>
    private bool HandleCompletionKey(int vk)
    {
        if (!CompletionOpen) return false;
        switch (vk)
        {
            case 0x26: MoveCompletion(-1); return true;                 // Up
            case 0x28: MoveCompletion(1); return true;                  // Down
            case 0x0D: case 0x09: AcceptCompletion(); return true;      // Enter / Tab
            case 0x1B: CloseCompletion(); return true;                  // Escape
            case 0x25: case 0x27: CloseCompletion(); return false;      // Left / Right just dismiss
        }
        return false;
    }
}
