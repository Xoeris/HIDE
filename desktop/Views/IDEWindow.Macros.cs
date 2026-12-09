using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;

namespace HIDE.Views;

/// <summary>
/// Macros (ported from the Edit > Macros menu): Record / Stop, Playback and Load from Disk.
/// A macro is what the edits did, relative to the caret, so it replays anywhere: an edit is (offset from the caret, characters removed, text
/// inserted) and a caret move is (lines down, column). Typing runs are merged into one step. The last macro is kept in
/// %APPDATA%\HIDE\macros so it survives a restart.
/// </summary>
public partial class IDEWindow
{
    private sealed class MacroStep
    {
        public string K { get; set; } = "e";        // "e" edit, "m" caret move
        public int D { get; set; }                  // edit: where it starts relative to the caret
        public int Del { get; set; }                // edit: characters removed
        public string Ins { get; set; } = "";       // edit: text inserted
        public int Lines { get; set; }              // move: lines down (negative = up)
        public int Col { get; set; }                // move: target column
    }

    private static string MacroDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HIDE", "macros");
    private static string LastMacroPath => Path.Combine(MacroDir, "last.json");

    private List<MacroStep> _macro = new();
    private bool _macroRec, _macroPlaying;
    private string _macroText = "";
    private int _macroCaret, _macroLine;
    private long _macroEditTick;

    private void InitMacros()
    {
        void Add(string title, Action run) { if (!_commands.Any(c => c.Title == title)) _commands.Add(new Cmd(title, "Edit", run)); }
        var actions = new (string Header, Action Run)[]
        {
            ("Record / Stop", ToggleMacroRecording),
            ("Playback", () => PlayMacro(1)),
            ("Load from Disk", () => _ = LoadMacroAsync()),
        };
        foreach (var a in actions) Add(a.Header, a.Run);
        Add("Playback Macro Multiple Times...", () => _ = PlayMacroManyAsync());
        Add("Save Macro As...", () => _ = SaveMacroAsAsync());

        foreach (var mi in TitleBarPart.GetLogicalDescendants().OfType<MenuItem>())
        {
            var a = actions.FirstOrDefault(x => x.Header == MenuHeaderText(mi));
            if (a.Run != null && mi.Items.Count == 0) mi.Click += (_, _) => a.Run();
        }

        try
        {
            if (File.Exists(LastMacroPath)) _macro = JsonSerializer.Deserialize<List<MacroStep>>(File.ReadAllText(LastMacroPath)) ?? new();
        }
        catch { _macro = new(); }
    }

    // ---- recording -------------------------------------------------------------------------

    private void ToggleMacroRecording()
    {
        if (Ed == null) return;
        if (!_macroRec)
        {
            _macro = new();
            _macroText = Doc;
            _macroCaret = Ed.Selection.End;
            _macroLine = CaretLine();
            _macroRec = true;
            StatusText.Text = "● Recording macro — Edit > Macros > Record / Stop to finish";
            return;
        }
        _macroRec = false;
        SaveMacroTo(LastMacroPath);
        StatusText.Text = _macro.Count == 0 ? "Macro is empty." : $"Macro recorded ({_macro.Count} step{(_macro.Count == 1 ? "" : "s")}).";
    }

    private void MacroOnTextChanged()
    {
        if (!_macroRec || _macroPlaying || Ed == null) return;
        string now = Doc, old = _macroText;
        int max = Math.Min(old.Length, now.Length), p = 0;
        while (p < max && old[p] == now[p]) p++;
        int s = 0;
        while (s < max - p && old[old.Length - 1 - s] == now[now.Length - 1 - s]) s++;
        int del = old.Length - p - s;
        string ins = now.Substring(p, now.Length - p - s);
        if (del != 0 || ins.Length != 0)
        {
            int delta = p - _macroCaret;
            var last = _macro.Count > 0 ? _macro[^1] : null;
            // Keystrokes typed one after another become a single "insert this text" step.
            if (last is { K: "e", Del: 0 } && last.Ins.Length > 0 && del == 0 && delta == 0) last.Ins += ins;
            else _macro.Add(new MacroStep { K = "e", D = delta, Del = del, Ins = ins });
        }
        _macroText = now;
        _macroCaret = Ed.Selection.End;
        _macroLine = CaretLine();
        _macroEditTick = Stopwatch.GetTimestamp();
    }

    private void MacroOnCaretMoved(int line, int col)
    {
        if (!_macroRec || _macroPlaying || Ed == null) return;
        // The caret event that follows an edit is the edit's own doing, not a move by the user.
        bool afterEdit = Stopwatch.GetElapsedTime(_macroEditTick).TotalMilliseconds < 40;
        if (!afterEdit && Doc == _macroText)
        {
            int dl = line - _macroLine;
            var last = _macro.Count > 0 ? _macro[^1] : null;
            if (last is { K: "m" }) { last.Lines += dl; last.Col = col; }
            else _macro.Add(new MacroStep { K = "m", Lines = dl, Col = col });
        }
        _macroLine = line;
        _macroCaret = Ed.Selection.End;
    }

    // ---- playback --------------------------------------------------------------------------

    private void PlayMacro(int times)
    {
        if (Ed == null) return;
        if (_macroRec) { StatusText.Text = "Stop recording before playing the macro."; return; }
        if (_macro.Count == 0) { StatusText.Text = "No macro recorded yet."; return; }
        _macroPlaying = true;
        try
        {
            Ed.BeginUndoGroup();
            for (int t = 0; t < times; t++)
                foreach (var step in _macro)
                {
                    if (step.K == "m")
                    {
                        int lines = Doc.Count(c => c == '\n') + 1;
                        MoveCaretTo(Math.Clamp(CaretLine() + step.Lines, 0, lines - 1), Math.Max(0, step.Col));
                        continue;
                    }
                    string text = Doc;
                    int caret = Math.Min(Ed.Selection.End, text.Length);
                    int start = Math.Clamp(caret + step.D, 0, text.Length);
                    int del = Math.Min(step.Del, text.Length - start);
                    Edit(start, start + del, step.Ins, start + step.Ins.Length, start + step.Ins.Length);
                }
        }
        finally { Ed.EndUndoGroup(); _macroPlaying = false; }
        StatusText.Text = times == 1 ? "Macro played." : $"Macro played {times} times.";
    }

    private async Task PlayMacroManyAsync()
    {
        string? s = await PromptAsync("Playback Macro", "How many times?", "10");
        if (int.TryParse(s, out int n) && n > 0) PlayMacro(Math.Min(n, 10000));
    }

    // ---- files -----------------------------------------------------------------------------

    private void SaveMacroTo(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(_macro, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { StatusText.Text = "Could not save the macro: " + ex.Message; }
    }

    private async Task SaveMacroAsAsync()
    {
        if (_macro.Count == 0) { StatusText.Text = "No macro recorded yet."; return; }
        Directory.CreateDirectory(MacroDir);
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Macro", SuggestedFileName = "macro.json", DefaultExtension = "json",
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(MacroDir),
        });
        if (file?.TryGetLocalPath() is { } path) { SaveMacroTo(path); StatusText.Text = "Macro saved."; }
    }

    private async Task LoadMacroAsync()
    {
        Directory.CreateDirectory(MacroDir);
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Load Macro", AllowMultiple = false,
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(MacroDir),
            FileTypeFilter = new[] { new FilePickerFileType("Macro") { Patterns = new[] { "*.json" } } },
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        try
        {
            _macro = JsonSerializer.Deserialize<List<MacroStep>>(File.ReadAllText(path)) ?? new();
            SaveMacroTo(LastMacroPath);
            StatusText.Text = $"Macro loaded ({_macro.Count} step{(_macro.Count == 1 ? "" : "s")}).";
        }
        catch (Exception ex) { StatusText.Text = "Could not load the macro: " + ex.Message; }
    }
}
