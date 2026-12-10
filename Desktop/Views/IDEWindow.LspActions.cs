using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HIDE.Lsp;
using HIDE.Models;

namespace HIDE.Views;

/// <summary>
/// Language-server actions beyond navigation and formatting: rename symbol, quick fix, find references, symbols in the file and
/// signature help. Lists (quick fixes, references, symbols) are shown in the command palette.
/// </summary>
public partial class IDEWindow
{
    private List<CommandPaletteItem>? _paletteCustom;
    private string? _paletteWatermark;

    private void InitLspActions()
    {
    }

    // ---- shared helpers ------------------------------------------------------------

    /// <summary>Shows a fixed list in the command palette; typing filters it by name.</summary>
    private void ShowPaletteList(string placeholderTitle, List<CommandPaletteItem> items)
    {
        _paletteCustom = items;
        ShowCommandPalette("");
        _paletteWatermark ??= ModalOverlaysPart.CommandPaletteInput.Watermark as string ?? "";
        ModalOverlaysPart.CommandPaletteInput.Watermark = placeholderTitle;
    }

    private static string RelPath(string root, string path) => root.Length > 0 && path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? Path.GetRelativePath(root, path) : path;

    private bool Guard(out LspClientManager lsp, out string uri, out string lang, out LspPosition pos)
    {
        lsp = null!; uri = ""; lang = ""; pos = default;
        var c = CurrentLspContext();
        if (c == null || _lsp == null) { StatusText.Text = "No language server for this file."; return false; }
        (uri, lang, pos) = c.Value;
        lsp = _lsp;
        return true;
    }

    private async Task<T?> Lsp<T>(string label, Func<Task<T>> body) where T : class
    {
        StatusText.Text = label + "…";
        try
        {
            await _lspChain.ConfigureAwait(false);
            return await body().ConfigureAwait(false);
        }
        catch (Exception ex) { Dispatcher.UIThread.Post(() => StatusText.Text = $"{label} failed: {ex.Message}"); return null; }
    }

    // ---- rename --------------------------------------------------------------------

    private async Task RenameSymbolAsync()
    {
        if (!Guard(out var lsp, out var uri, out var lang, out var pos)) return;
        // Prefill with the word under the caret.
        string text = _editor!.Text;
        int offset = new LspPositionMapper(text).ToOffset(pos);
        int s = offset, e = offset;
        while (s > 0 && (char.IsLetterOrDigit(text[s - 1]) || text[s - 1] == '_')) s--;
        while (e < text.Length && (char.IsLetterOrDigit(text[e]) || text[e] == '_')) e++;
        string current = text[s..e];

        string? newName = await PromptAsync("Rename Symbol", "New name for '" + current + "':", current);
        if (string.IsNullOrWhiteSpace(newName) || newName == current) return;

        var edit = await Lsp("Rename", () => lsp.RequestRenameAsync(lang, uri, pos, newName.Trim()));
        Dispatcher.UIThread.Post(() =>
        {
            if (edit == null) { StatusText.Text = "The language server declined the rename."; return; }
            ApplyWorkspaceEdit(edit, "Renamed to " + newName.Trim());
        });
    }

    /// <summary>Applies edits to open documents (in memory, left unsaved) and to other files on disk.</summary>
    private void ApplyWorkspaceEdit(LspWorkspaceEdit edit, string summary)
    {
        int files = 0, edits = 0;
        foreach (var (uri, list) in edit.Changes)
        {
            string path = FromFileUri(uri);
            try
            {
                var open = OpenDocuments.FirstOrDefault(d => string.Equals(d.FilePath, path, StringComparison.OrdinalIgnoreCase));
                if (open != null && ReferenceEquals(open, _activeDoc) && _editor != null)
                {
                    var (start, end) = _editor.Selection;
                    string updated = LspPositionMapper.ApplyEdits(_editor.Text, list);
                    _editor.BeginUndoGroup(); _editor.SelectAll(); _editor.InsertText(updated); _editor.EndUndoGroup();
                    _editor.Selection = (Math.Min(start, updated.Length), Math.Min(end, updated.Length));
                }
                else if (open != null)
                {
                    open.Content = LspPositionMapper.ApplyEdits(open.Content, list);
                    open.IsDirty = !string.Equals(open.Content, open.SavedContent, StringComparison.Ordinal);
                    if (LspLanguageFor(open.FilePath) != null)
                    {
                        string u = ToFileUri(open.FilePath), t = open.Content;
                        int v = _lspVersions.TryGetValue(u, out var cur) ? cur + 1 : 2;
                        _lspVersions[u] = v;
                        LspQueue(m => m.ChangeDocument(u, v, t));
                    }
                    if (ReferenceEquals(open, _splitDoc)) RefreshSecondaryFromDoc();
                }
                else if (File.Exists(path))
                {
                    File.WriteAllText(path, LspPositionMapper.ApplyEdits(File.ReadAllText(path), list), new UTF8Encoding(false));
                }
                else continue;
                files++; edits += list.Count;
            }
            catch (Exception ex) { StatusText.Text = $"Could not edit {Path.GetFileName(path)}: {ex.Message}"; }
        }
        StatusText.Text = $"{summary}: {edits} change(s) in {files} file(s). Open files are modified but not saved.";
        RefreshExplorer();
    }

    // ---- quick fix -----------------------------------------------------------------

    private async Task QuickFixAsync()
    {
        if (!Guard(out var lsp, out var uri, out var lang, out var pos)) return;
        var (selStart, selEnd) = _editor!.Selection;
        var mapper = new LspPositionMapper(_editor.Text);
        var range = new LspRange(mapper.ToPosition(selStart), mapper.ToPosition(selEnd));
        // Diagnostics that touch the caret line, so the server can offer fixes for them.
        _diagnostics.TryGetValue(uri, out var all);
        var here = (all ?? new List<LspDiagnostic>()).Where(d => d.StartLine <= range.End.Line && d.EndLine >= range.Start.Line).ToList();

        var actions = await Lsp("Quick Fix", () => lsp.RequestCodeActionsAsync(lang, uri, range, here));
        Dispatcher.UIThread.Post(() =>
        {
            if (actions == null) return;
            if (actions.Count == 0) { StatusText.Text = "No quick fixes available here."; return; }
            var items = actions.OrderByDescending(a => a.IsPreferred).Select(a => new CommandPaletteItem
            {
                Name = a.Title, Subtext = a.Kind,
                Action = () =>
                {
                    if (a.Edit != null) ApplyWorkspaceEdit(a.Edit, a.Title);
                    else StatusText.Text = "\"" + a.Title + "\" runs a server command, which HIDE does not support yet.";
                },
            }).ToList();
            ShowPaletteList("Quick fixes and refactorings", items);
        });
    }

    // ---- references, symbols, signature ---------------------------------------------

    private async Task FindReferencesAsync()
    {
        if (!Guard(out var lsp, out var uri, out var lang, out var pos)) return;
        var refs = await Lsp("Find References", () => lsp.RequestReferencesAsync(lang, uri, pos));
        Dispatcher.UIThread.Post(() =>
        {
            if (refs == null) return;
            if (refs.Count == 0) { StatusText.Text = "No references found."; return; }
            string root = _workspacePath ?? "";
            var items = refs.Select(r =>
            {
                string path = FromFileUri(r.Uri);
                string line = "";
                try { line = File.ReadLines(path).Skip(r.Range.Start.Line).FirstOrDefault()?.Trim() ?? ""; } catch { }
                return new CommandPaletteItem
                {
                    Name = line.Length > 0 ? line : Path.GetFileName(path),
                    Subtext = $"{RelPath(root, path)}:{r.Range.Start.Line + 1}",
                    Action = () => GoTo(path, r.Range.Start.Line, r.Range.Start.Character),
                };
            }).ToList();
            ShowPaletteList($"{refs.Count} references", items);
        });
    }

    private async Task DocumentSymbolsAsync()
    {
        if (!Guard(out var lsp, out var uri, out var lang, out _)) return;
        var syms = await Lsp("Symbols", () => lsp.RequestDocumentSymbolsAsync(lang, uri));
        Dispatcher.UIThread.Post(() =>
        {
            if (syms == null) return;
            if (syms.Count == 0) { StatusText.Text = "No symbols reported for this file."; return; }
            string path = FromFileUri(uri);
            var items = syms.Select(s => new CommandPaletteItem
            {
                Name = s.Name, Subtext = s.ContainerName.Length > 0 ? $"{s.Kind} · {s.ContainerName}" : s.Kind.ToString(),
                Action = () => GoTo(path, s.Range.Start.Line, s.Range.Start.Character),
            }).ToList();
            ShowPaletteList("Go to symbol in file", items);
        });
    }

    private async Task SignatureHelpAsync()
    {
        if (!Guard(out var lsp, out var uri, out var lang, out var pos)) return;
        var help = await Lsp("Signature Help", () => lsp.RequestSignatureHelpAsync(lang, uri, pos));
        Dispatcher.UIThread.Post(() =>
        {
            var sig = help?.Active;
            if (sig == null) { StatusText.Text = "No signature help here."; return; }
            var text = new StringBuilder(sig.Label);
            if (help!.ActiveParameter >= 0 && help.ActiveParameter < sig.Parameters.Count)
                text.Append("\n\nParameter: ").Append(sig.Parameters[help.ActiveParameter].Label);
            if (sig.Documentation.Length > 0) text.Append("\n\n").Append(sig.Documentation);
            ShowHover(text.ToString());
        });
    }

    // ---- small input dialog ----------------------------------------------------------

    private async Task<string?> PromptAsync(string title, string message, string initial)
    {
        string? result = null;
        var box = new TextBox { Text = initial, MinWidth = 320, SelectionStart = 0, SelectionEnd = initial.Length };
        var ok = new Button { Content = "OK", MinWidth = 84, Classes = { "primary" } };
        var cancel = new Button { Content = "Cancel", MinWidth = 84, Classes = { "inactive" } };
        var dlg = new Window
        {
            Title = title, Width = 420, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = HIDE.Services.Theme.Brush("#1F1F1F"),
        };
        void Accept() { result = box.Text; dlg.Close(); }
        ok.Click += (_, _) => Accept();
        cancel.Click += (_, _) => dlg.Close();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Accept(); e.Handled = true; } else if (e.Key == Key.Escape) dlg.Close(); };
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children =
            {
                new TextBlock { Text = message, Foreground = HIDE.Services.Theme.Brush("#FFFFFF") },
                box,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } },
            },
        };
        dlg.Opened += (_, _) => box.Focus();
        await dlg.ShowDialog(this);
        return result;
    }
}
