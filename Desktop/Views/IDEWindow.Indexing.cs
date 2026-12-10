using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using HIDE.Lsp;
using HIDE.Models;
using HIDE.Services;

namespace HIDE.Views;

/// <summary>
/// Workspace symbol index (Settings → Indexing) and the pre-save hook (Settings → Hooks / Editor → Format on save).
/// The index feeds the "#" mode of the command palette.
/// </summary>
public partial class IDEWindow
{
    private void InitIndexing()
    {
        // Changing the index settings re-runs the index so the new limits apply immediately.
        SettingsService.Changed += key =>
        {
            if (key.StartsWith("indexing.", StringComparison.Ordinal)) Dispatcher.UIThread.Post(StartIndexing);
        };
    }

    private void StartIndexing()
    {
        var root = _workspacePath;
        if (root == null) return;
        var progress = new Progress<string>(msg => { if (msg.StartsWith("Indexed") || msg.StartsWith("Indexing disabled") || msg.StartsWith("Indexing failed")) StatusText.Text = msg; });
        _ = _workspaceFolders.Count > 1
            ? WorkspaceSymbolIndex.Instance.RebuildAsync(_workspaceFolders, progress)   // every folder of a multi-root workspace
            : WorkspaceSymbolIndex.Instance.RebuildAsync(root, progress);
    }

    private List<CommandPaletteItem> SymbolResults(string query)
    {
        if (_workspacePath == null)
            return new() { new CommandPaletteItem { Name = "No folder open", Subtext = "Open a folder to search its symbols" } };
        if (!SettingsService.GetBool("indexing.enabled", true))
            return new() { new CommandPaletteItem { Name = "Indexing is turned off", Subtext = "Enable it in Settings → Indexing" } };

        var index = WorkspaceSymbolIndex.Instance;
        if (index.IsIndexing && index.Count == 0)
            return new() { new CommandPaletteItem { Name = "Indexing…", Subtext = "Symbols will appear when the scan finishes" } };

        var hits = index.Search(query, 100);
        if (hits.Count == 0) return new() { new CommandPaletteItem { Name = "No matching symbols" } };
        return hits.Select(s => new CommandPaletteItem
        {
            Name = s.Name,
            Subtext = $"{s.Kind} · {Path.GetRelativePath(_workspacePath, s.FilePath)}:{s.Line + 1}",
            Action = () => GoTo(s.FilePath, s.Line, Math.Max(0, s.Character)),
        }).ToList();
    }

    /// <summary>hooks.preSave / editor.formatOnSave: ask the language server to format the active document before it is written.</summary>
    private async Task FormatBeforeSaveAsync()
    {
        if (!SettingsService.GetBool("hooks.preSave", false) && !SettingsService.GetBool("editor.formatOnSave", false)) return;
        var c = CurrentLspContext();
        var lsp = _lsp;
        if (c == null || lsp == null || _editor == null) return;
        var (uri, lang, _) = c.Value;
        int tab = SettingsService.GetInt(SettingsService.Keys.EditorTabSize, 4);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));   // a slow server must not block saving
            var edits = await Task.Run(async () =>
            {
                await _lspChain.ConfigureAwait(false);
                return await lsp.RequestFormattingAsync(lang, uri, tab).WaitAsync(cts.Token).ConfigureAwait(false);
            }, cts.Token);
            if (edits.Count == 0 || _editor == null) return;
            var formatted = LspPositionMapper.ApplyEdits(_editor.Text, edits);
            if (formatted == _editor.Text) return;
            _editor.BeginUndoGroup();
            _editor.SelectAll();
            _editor.InsertText(formatted);
            _editor.EndUndoGroup();
        }
        catch { /* formatting is best effort; the save proceeds unformatted */ }
    }
}
