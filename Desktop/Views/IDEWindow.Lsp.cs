using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using Avalonia.Threading;
using HIDE.Lsp;
using HIDE.Models;

namespace HIDE.Views;

/// <summary>
/// Language server integration (ported from IDEWindow.LanguageServices): document sync, diagnostics in the Problems tab,
/// go-to-definition, format document, hover and completion.
/// </summary>
public partial class IDEWindow
{
    private LspClientManager? _lsp;
    private readonly Dictionary<string, int> _lspVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _lspSentText = new(StringComparer.OrdinalIgnoreCase);   // what the server last received
    private readonly Dictionary<string, List<LspDiagnostic>> _diagnostics = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObservableCollection<ProblemItem> _problems = new();
    private Task _lspChain = Task.CompletedTask;          // servers start slowly, so every LSP call runs off the UI thread, in order
    private CancellationTokenSource? _lspChangeCts;

    private void InitLsp()
    {
        BottomPanelPart.ProblemsList.ItemsSource = _problems;
        BottomPanelPart.ProblemsList.DoubleTapped += (_, _) =>
        {
            if (BottomPanelPart.ProblemsList.SelectedItem is ProblemItem p) GoTo(p.FilePath, p.Line, p.Character);
        };
        _problems.CollectionChanged += (_, _) =>
        {
            BottomPanelPart.TabProblems.Content = _problems.Count == 0 ? "PROBLEMS" : $"PROBLEMS ({_problems.Count})";
            BottomPanelPart.ProblemsEmptyText.IsVisible = _problems.Count == 0;
        };
        OpenDocuments.CollectionChanged += (_, e) =>
        {
            if (e.OldItems == null) return;
            foreach (TabDocument d in e.OldItems) LspClose(d.FilePath);
        };

        InitCompletionUi();
        Closing += (_, _) => { _lsp?.Dispose(); _lsp = null; };
    }

    private static string ToFileUri(string path) => new Uri(Path.GetFullPath(path)).AbsoluteUri;
    /// <summary>Local path for a file URI. Servers such as typescript-language-server send "file:///c%3A/...", which .NET
    /// turns into "/c:/..."; the leading slash is dropped so the result is a usable Windows path.</summary>
    private static string FromFileUri(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u) || !u.IsFile) return uri;
        string path = u.LocalPath;
        if (path.Length >= 3 && path[0] == '/' && char.IsLetter(path[1]) && path[2] == ':') path = path[1..];
        try { return Path.GetFullPath(path); } catch { return path; }
    }

    /// <summary>One spelling per file, so the server's URI and the IDE's URI for the same document match.</summary>
    private static string NormalizeFileUri(string uri) => Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.IsFile ? ToFileUri(FromFileUri(uri)) : uri;

    private void ResetLspForWorkspace()
    {
        _lsp?.Dispose();
        _lsp = null;
        _diagnostics.Clear();
        _problems.Clear();
        _lspVersions.Clear();
        _lspSentText.Clear();
        if (_workspacePath == null) return;
        // every folder of a multi-root workspace goes to the server ('|' separates them for the native client)
        string roots = _workspaceFolders.Count > 1 ? string.Join("|", _workspaceFolders.Select(ToFileUri)) : ToFileUri(_workspacePath);
        _lsp = new LspClientManager(rootUri: roots);
        _lsp.DiagnosticsReceived += OnLspDiagnostics;
        _lsp.Log += msg => Dispatcher.UIThread.Post(() => AppendOutput("[LSP] " + msg));
    }

    private string? LspLanguageFor(string? path) => path == null ? null : HIDE.Services.LanguageService.DetectLspId(path);

    private void LspQueue(Action<LspClientManager> work)
    {
        var lsp = _lsp;
        if (lsp == null) return;
        _lspChain = _lspChain.ContinueWith(_ => { try { work(lsp); } catch { } }, TaskScheduler.Default);
    }

    private void LspOpen(TabDocument doc)
    {
        var lang = LspLanguageFor(doc.FilePath);
        if (lang == null) return;
        string uri = ToFileUri(doc.FilePath), text = doc.Content;
        _lspVersions[uri] = 1;
        _lspSentText[uri] = text;
        LspQueue(m => m.OpenDocument(uri, lang, 1, text));
    }

    private void LspClose(string filePath)
    {
        if (string.IsNullOrEmpty(filePath) || LspLanguageFor(filePath) == null) return;
        string uri = ToFileUri(filePath);
        _lspVersions.Remove(uri);
        _lspSentText.Remove(uri);
        LspQueue(m => m.CloseDocument(uri));
        _diagnostics.Remove(uri);
        RebuildProblems();
    }

    private void OnLspTextChanged()
    {
        if (_activeDoc == null || LspLanguageFor(_activeDoc.FilePath) == null || _lsp == null) return;
        string uri = ToFileUri(_activeDoc.FilePath);
        _lspChangeCts?.Cancel();
        var cts = _lspChangeCts = new CancellationTokenSource();
        _ = Task.Delay(400, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_editor == null || _activeDoc == null || ToFileUri(_activeDoc.FilePath) != uri) return;
                SendLspChange(uri, _editor.Text);
            });
        }, TaskScheduler.Default);
    }

    private void SendLspChange(string uri, string text)
    {
        if (_lspSentText.TryGetValue(uri, out var sent) && sent == text) return;
        int v = _lspVersions.TryGetValue(uri, out var cur) ? cur + 1 : 2;
        _lspVersions[uri] = v;
        _lspSentText[uri] = text;
        LspQueue(m => m.ChangeDocument(uri, v, text));
    }

    /// <summary>Sends the active document's pending edit now instead of after the typing debounce, so a request
    /// queued right after it (completion on '.', hover, go to definition...) sees the text the user is looking at.</summary>
    private void FlushLspChange()
    {
        if (_lsp == null || _editor == null || _activeDoc == null || LspLanguageFor(_activeDoc.FilePath) == null) return;
        _lspChangeCts?.Cancel();
        SendLspChange(ToFileUri(_activeDoc.FilePath), _editor.Text);
    }

    // ---- diagnostics -----------------------------------------------------------

    private void OnLspDiagnostics(object? sender, LspDiagnosticsEventArgs e)
    {
        _diagnostics[NormalizeFileUri(e.DocumentUri)] = e.Diagnostics.ToList();
        RebuildProblems();
    }

    private void RebuildProblems()
    {
        _problems.Clear();
        foreach (var (uri, list) in _diagnostics.OrderBy(k => k.Key))
        {
            string path = FromFileUri(uri);
            foreach (var d in list.OrderBy(x => x.StartLine).ThenBy(x => x.StartCharacter))
            {
                _problems.Add(new ProblemItem
                {
                    Text = d.Message.Replace('\n', ' '),
                    Location = $"{Path.GetFileName(path)} [{d.StartLine + 1}:{d.StartCharacter + 1}]",
                    Glyph = d.Severity switch { LspDiagnosticSeverity.Error => "✕", LspDiagnosticSeverity.Warning => "⚠", _ => "ⓘ" },
                    Brush = new SolidColorBrush(Color.Parse(d.Severity switch { LspDiagnosticSeverity.Error => "#F14C4C", LspDiagnosticSeverity.Warning => "#CCA700", _ => "#3794FF" })),
                    FilePath = path, Line = d.StartLine, Character = d.StartCharacter,
                });
            }
        }
    }

    // ---- navigation ------------------------------------------------------------

    private void GoTo(string filePath, int line, int character)
    {
        OpenDocument(filePath, preview: false);
        Dispatcher.UIThread.Post(() =>
        {
            if (_editor == null) return;
            var text = _editor.Text;
            int offset = new LspPositionMapper(text).ToOffset(new LspPosition(line, character));
            _editor.Selection = (offset, offset);
            _editor.ScrollToLine(Math.Max(0, line - 3));
            _editor.FocusEditor();
        }, DispatcherPriority.Loaded);
    }

    private (string uri, string lang, LspPosition pos)? CurrentLspContext()
    {
        if (_lsp == null || _editor == null || _activeDoc == null) return null;
        FlushLspChange();
        var lang = LspLanguageFor(_activeDoc.FilePath);
        if (lang == null) return null;
        int offset = _editor.Selection.End;
        return (ToFileUri(_activeDoc.FilePath), lang, new LspPositionMapper(_editor.Text).ToPosition(offset));
    }

    private async Task RunLspAsync(string label, Func<LspClientManager, Task> body)
    {
        var lsp = _lsp;
        if (lsp == null) { StatusText.Text = "No language server for this file."; return; }
        StatusText.Text = label + "…";
        try
        {
            await _lspChain.ConfigureAwait(false);
            await body(lsp).ConfigureAwait(false);
        }
        catch (Exception ex) { Dispatcher.UIThread.Post(() => StatusText.Text = $"{label} failed: {ex.Message}"); }
    }

    private void LspGoToDefinition()
    {
        var c = CurrentLspContext();
        if (c == null) { StatusText.Text = "No language server for this file."; return; }
        var (uri, lang, pos) = c.Value;
        _ = RunLspAsync("Go to Definition", async m =>
        {
            var locs = await m.RequestDefinitionAsync(lang, uri, pos);
            Dispatcher.UIThread.Post(() =>
            {
                if (locs.Count == 0) { StatusText.Text = "No definition found."; return; }
                var l = locs[0];
                GoTo(FromFileUri(l.Uri), l.Range.Start.Line, l.Range.Start.Character);
                StatusText.Text = locs.Count > 1 ? $"{locs.Count} definitions found; showing the first." : "Ready";
            });
        });
    }

    private void LspFormatDocument()
    {
        var c = CurrentLspContext();
        if (c == null || _editor == null) { StatusText.Text = "No language server for this file."; return; }
        var (uri, lang, _) = c.Value;
        int tab = HIDE.Services.SettingsService.GetInt(HIDE.Services.SettingsService.Keys.EditorTabSize, 4);
        _ = RunLspAsync("Format Document", async m =>
        {
            var edits = await m.RequestFormattingAsync(lang, uri, tab);
            Dispatcher.UIThread.Post(() =>
            {
                if (edits.Count == 0 || _editor == null) { StatusText.Text = "Nothing to format."; return; }
                var formatted = LspPositionMapper.ApplyEdits(_editor.Text, edits);
                _editor.BeginUndoGroup();
                _editor.SelectAll();
                _editor.InsertText(formatted);
                _editor.EndUndoGroup();
                StatusText.Text = "Document formatted.";
            });
        });
    }

    private void LspHover()
    {
        var c = CurrentLspContext();
        if (c == null) { StatusText.Text = "No language server for this file."; return; }
        var (uri, lang, pos) = c.Value;
        _ = RunLspAsync("Hover", async m =>
        {
            var hover = await m.RequestHoverAsync(lang, uri, pos);
            Dispatcher.UIThread.Post(() =>
            {
                if (hover == null || hover.IsEmpty) { StatusText.Text = "No hover information."; return; }
                ShowHover(hover.Contents);
            });
        });
    }

    private void ShowHover(string contents)
    {
        var p = EditorPopupsPart;
        var lines = contents.Replace("```", "").Split('\n', StringSplitOptions.None);
        p.HoverSignatureText.Text = lines.FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
        p.HoverDocText.Text = string.Join("\n", lines.SkipWhile(l => l.Trim().Length == 0).Skip(1)).Trim();
        p.HoverSeparator.IsVisible = p.HoverDocText.Text.Length > 0;
        p.HoverDocScroller.IsVisible = p.HoverDocText.Text.Length > 0;
        PlacePopupAtCaret(p.EditorHoverPopup);
        p.EditorHoverPopup.IsOpen = true;
        StatusText.Text = "Ready";
    }

    private void PlacePopupAtCaret(Avalonia.Controls.Primitives.Popup popup)
    {
        var target = EditorWorkspacePart.CodeEditor;
        popup.PlacementTarget = target;
        popup.Placement = Avalonia.Controls.PlacementMode.BottomEdgeAlignedLeft;
        if (_editor is Editor.NativeEditorHost host && host.GetCaretRect() is { } r)
            popup.PlacementRect = r;
    }
}
