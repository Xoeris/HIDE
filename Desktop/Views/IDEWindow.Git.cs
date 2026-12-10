using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.LogicalTree;
using HIDE.Models;

namespace HIDE.Views;

/// <summary>Source Control (ported from IDEWindow.Workspace.Git / Git.Actions). Talks to the git CLI.</summary>
public partial class IDEWindow
{
    public ObservableCollection<GitChangeItem> GitChanges { get; } = new();
    private int _stagedCount;

    private string? ActiveGitRoot => FindGitRoot(GitBase());
    private string? _lastGitBase;

    /// <summary>
    /// In a multi-root workspace source control follows the folder of the file being edited (or, with none open, the first folder that is a repository);
    /// with a single folder it is simply that folder.
    /// </summary>
    private string? GitBase()
    {
        if (_workspaceFolders.Count <= 1) return _workspacePath;
        string? file = _activeDoc?.FilePath;
        if (!string.IsNullOrEmpty(file))
        {
            var owner = _workspaceFolders.FirstOrDefault(f => IsSameOrInside(file, f));
            if (owner != null) return owner;
        }
        return _workspaceFolders.FirstOrDefault(f => FindGitRoot(f) != null) ?? _workspacePath;
    }

    /// <summary>Switching to a file in another workspace folder switches the repository shown in Source Control.</summary>
    private void GitFollowActiveFile()
    {
        if (_workspaceFolders.Count <= 1) return;
        var b = GitBase();
        if (string.Equals(b, _lastGitBase, StringComparison.OrdinalIgnoreCase)) return;
        _lastGitBase = b;
        RefreshGitStatus();
    }

    private static string? FindGitRoot(string? startPath)
    {
        if (string.IsNullOrWhiteSpace(startPath)) return null;
        try
        {
            var dir = new DirectoryInfo(startPath);
            while (dir != null)
            {
                string g = Path.Combine(dir.FullName, ".git");
                if (Directory.Exists(g) || File.Exists(g)) return dir.FullName;
                dir = dir.Parent;
            }
        }
        catch { }
        return null;
    }

    /// <summary>Runs git with pre-split arguments, so user input (commit messages, branch names) can never inject extra arguments.</summary>
    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunGitAsync(string[] args, string workingDir, CancellationToken token = default)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git", RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8, WorkingDirectory = workingDir,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = new Process { StartInfo = psi };
            p.Start();
            var outTask = p.StandardOutput.ReadToEndAsync(token);
            var errTask = p.StandardError.ReadToEndAsync(token);
            await p.WaitForExitAsync(token);
            return (p.ExitCode, await outTask, await errTask);
        }
        catch (Exception ex) { return (-1, "", ex.Message); }
    }

    private void InitGit()
    {
        var l = LeftSidebarPart;
        l.GitChangesList.ItemsSource = GitChanges;
        l.GitCommitButton.Click += async (_, _) => await CommitAsync();
        l.GitInitButton.Click += async (_, _) => await InitRepoAsync();
        l.GitBtn.Click += (_, _) => RefreshGitStatus();

        // The toolbar buttons have no names; they are identified by their tooltip.
        foreach (var b in l.GitPanel.GetLogicalDescendants().OfType<Button>())
        {
            switch (ToolTip.GetTip(b) as string)
            {
                case "Refresh": b.Click += (_, _) => RefreshGitStatus(); break;
                case "Pull (fast-forward only)": b.Click += async (_, _) => await GitSimpleAsync("Pull", "pull", "--ff-only"); break;
                case "Push": b.Click += async (_, _) => await GitSimpleAsync("Push", "push"); break;
                case "History (git log)": b.Click += async (_, _) => await ShowLogAsync(); break;
            }
        }

        WireMenu(l.GitChangesList.ContextFlyout as MenuFlyout, new()
        {
            ["Open File"] = () => { if (l.GitChangesList.SelectedItem is GitChangeItem { IsFile: true } g) OpenDocument(g.FullPath, preview: false); },
            ["Stage"] = () => _ = StageSelectedAsync(true),
            ["Unstage"] = () => _ = StageSelectedAsync(false),
            ["Discard Changes…"] = () => _ = DiscardSelectedAsync(),
        });
        l.GitChangesList.DoubleTapped += (_, _) => { if (l.GitChangesList.SelectedItem is GitChangeItem { IsFile: true } g) OpenDocument(g.FullPath, preview: false); };
    }

    private void SetGitEmptyState(bool noRepo)
    {
        var l = LeftSidebarPart;
        l.GitInitButton.IsVisible = noRepo;
        l.GitCommitButton.IsVisible = !noRepo;
        l.CommitMsgInput.IsVisible = !noRepo;
    }

    private void RefreshGitStatus() => _ = RefreshGitStatusAsync();

    private async Task RefreshGitStatusAsync()
    {
        string? root = ActiveGitRoot;
        if (root == null)
        {
            StatusBranchText.Text = "";
            GitChanges.Clear();
            GitChanges.Add(new GitChangeItem { FilePath = _workspacePath == null ? "Open a folder to use Source Control" : "No Git repository in this workspace", StatusBrush = HIDE.Services.Theme.Brush("#808080"), IsPlaceholder = true });
            _stagedCount = 0;
            SetGitEmptyState(_workspacePath != null);
            if (_workspacePath == null) { LeftSidebarPart.GitInitButton.IsVisible = false; }
            return;
        }
        SetGitEmptyState(false);

        var (bc, bo, _) = await RunGitAsync(new[] { "rev-parse", "--abbrev-ref", "HEAD" }, root);
        StatusBranchText.Text = bc == 0 && !string.IsNullOrWhiteSpace(bo) ? bo.Trim() : "(detached)";

        var (code, output, err) = await RunGitAsync(new[] { "status", "--porcelain" }, root);
        GitChanges.Clear();
        _stagedCount = 0;
        if (code != 0)
        {
            GitChanges.Add(new GitChangeItem { FilePath = $"git status failed: {err.Trim()}", StatusLetter = "!", StatusBrush = Brushes.Red, IsPlaceholder = true });
            return;
        }

        var staged = new List<GitChangeItem>();
        var unstaged = new List<GitChangeItem>();
        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length < 4) continue;
            char x = line[0], y = line[1];
            string rawPath = line.Substring(3).Trim().Trim('"');
            if (rawPath.Contains("->")) rawPath = rawPath.Split("->", StringSplitOptions.TrimEntries)[1].Trim('"');

            string full = Path.GetFullPath(Path.Combine(root, rawPath));
            string display = _workspacePath != null && full.StartsWith(_workspacePath, StringComparison.OrdinalIgnoreCase) ? Path.GetRelativePath(_workspacePath, full) : rawPath;

            if (x == '?' && y == '?') { unstaged.Add(MakeChange(display, full, 'U', false)); continue; }
            // A file edited after staging appears in both groups, like other source control views.
            if (x != ' ' && x != '?') staged.Add(MakeChange(display, full, x, true));
            if (y != ' ' && y != '?') unstaged.Add(MakeChange(display, full, y, false));
        }

        _stagedCount = staged.Count;
        if (staged.Count > 0)
        {
            GitChanges.Add(new GitChangeItem { FilePath = $"STAGED CHANGES ({staged.Count})", IsHeader = true, StatusBrush = HIDE.Services.Theme.Brush("#808080") });
            foreach (var i in staged) GitChanges.Add(i);
        }
        if (unstaged.Count > 0)
        {
            GitChanges.Add(new GitChangeItem { FilePath = $"CHANGES ({unstaged.Count})", IsHeader = true, StatusBrush = HIDE.Services.Theme.Brush("#808080") });
            foreach (var i in unstaged) GitChanges.Add(i);
        }
        if (staged.Count == 0 && unstaged.Count == 0)
            GitChanges.Add(new GitChangeItem { FilePath = "No changes detected", StatusBrush = HIDE.Services.Theme.Brush("#808080"), IsPlaceholder = true });

        LeftSidebarPart.GitCommitButton.Content = _stagedCount > 0 ? $"Commit ({_stagedCount} staged)" : "Commit All";
    }

    private static GitChangeItem MakeChange(string display, string full, char code, bool staged)
    {
        (string letter, IBrush brush, string desc) = code switch
        {
            'M' => ("M", (IBrush)Brushes.Orange, "Modified"),
            'A' => ("A", (IBrush)Brushes.LimeGreen, "Added"),
            'D' => ("D", (IBrush)Brushes.IndianRed, "Deleted"),
            'R' => ("R", (IBrush)Brushes.DeepSkyBlue, "Renamed"),
            'C' => ("C", (IBrush)Brushes.DeepSkyBlue, "Copied"),
            'U' when staged => ("U", (IBrush)Brushes.Gold, "Unmerged"),
            'U' => ("U", (IBrush)Brushes.MediumSeaGreen, "Untracked"),
            'T' => ("T", (IBrush)Brushes.Orange, "Type changed"),
            _ => (code.ToString(), (IBrush)HIDE.Services.Theme.Brush("#808080"), "Changed"),
        };
        return new GitChangeItem
        {
            FilePath = display, FullPath = full, StatusLetter = letter, StatusBrush = brush, IsStaged = staged,
            StatusDescription = $"{desc} — {(staged ? "staged" : "not staged")}\n{full}",
        };
    }

    private async Task CommitAsync()
    {
        string? root = ActiveGitRoot;
        if (root == null) { StatusText.Text = "Not a Git repository."; return; }
        string msg = (LeftSidebarPart.CommitMsgInput.Text ?? "").Trim();
        if (msg.Length == 0) { StatusText.Text = "Please enter a commit message."; return; }

        SaveAll();
        // Honour the staging area; only stage everything when nothing is staged.
        if (_stagedCount == 0)
        {
            StatusText.Text = "Git: staging all changes…";
            var (ac, _, ae) = await RunGitAsync(new[] { "add", "-A" }, root);
            if (ac != 0) { StatusText.Text = $"Git: add failed — {ae.Trim()}"; return; }
        }
        StatusText.Text = "Git: committing…";
        var (code, o, e) = await RunGitAsync(new[] { "commit", "-m", msg }, root);
        if (code == 0) { LeftSidebarPart.CommitMsgInput.Text = ""; StatusText.Text = "Git: committed."; }
        else StatusText.Text = "Git: commit failed — " + (string.IsNullOrWhiteSpace(e) ? o : e).Trim();
        await RefreshGitStatusAsync();
    }

    private async Task InitRepoAsync()
    {
        if (_workspacePath == null) return;
        var (c, _, e) = await RunGitAsync(new[] { "init" }, _workspacePath);
        StatusText.Text = c == 0 ? "Git: repository initialized." : "Git: init failed — " + e.Trim();
        await RefreshGitStatusAsync();
    }

    private async Task GitSimpleAsync(string label, params string[] args)
    {
        string? root = ActiveGitRoot;
        if (root == null) { StatusText.Text = "Not a Git repository."; return; }
        StatusText.Text = $"Git: {label.ToLowerInvariant()}…";
        var (c, o, e) = await RunGitAsync(args, root);
        StatusText.Text = c == 0 ? $"Git: {label.ToLowerInvariant()} done." : $"Git: {label.ToLowerInvariant()} failed — {(string.IsNullOrWhiteSpace(e) ? o : e).Trim()}";
        await RefreshGitStatusAsync();
    }

    private async Task StageSelectedAsync(bool stage)
    {
        string? root = ActiveGitRoot;
        if (root == null || LeftSidebarPart.GitChangesList.SelectedItem is not GitChangeItem { IsFile: true } g) return;
        var args = stage ? new[] { "add", "--", g.FullPath } : new[] { "reset", "-q", "HEAD", "--", g.FullPath };
        var (c, _, e) = await RunGitAsync(args, root);
        if (c != 0) StatusText.Text = "Git: " + e.Trim();
        await RefreshGitStatusAsync();
    }

    private async Task DiscardSelectedAsync()
    {
        string? root = ActiveGitRoot;
        if (root == null || LeftSidebarPart.GitChangesList.SelectedItem is not GitChangeItem { IsFile: true } g) return;
        if (!await ConfirmAsync($"Discard changes to '{Path.GetFileName(g.FullPath)}'? This cannot be undone.", "Discard Changes", "Discard")) return;

        bool untracked = g.StatusLetter == "U" && !g.IsStaged;
        var args = untracked ? new[] { "clean", "-f", "--", g.FullPath } : new[] { "checkout", "--", g.FullPath };
        var (c, _, e) = await RunGitAsync(args, root);
        if (c != 0) StatusText.Text = "Git: " + e.Trim();
        else
        {
            var doc = OpenDocuments.FirstOrDefault(d => string.Equals(d.FilePath, g.FullPath, StringComparison.OrdinalIgnoreCase));
            if (doc != null) ReloadDocumentFromDisk(doc);
        }
        await RefreshGitStatusAsync();
    }

    private async Task ShowLogAsync()
    {
        string? root = ActiveGitRoot;
        if (root == null) return;
        var (c, o, e) = await RunGitAsync(new[] { "log", "--oneline", "-n", "50" }, root);
        GitChanges.Clear();
        GitChanges.Add(new GitChangeItem { FilePath = "HISTORY (last 50)", IsHeader = true, StatusBrush = HIDE.Services.Theme.Brush("#808080") });
        if (c != 0) { GitChanges.Add(new GitChangeItem { FilePath = e.Trim(), IsPlaceholder = true, StatusBrush = HIDE.Services.Theme.Brush("#808080") }); return; }
        foreach (var line in o.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            GitChanges.Add(new GitChangeItem { FilePath = line.Trim(), IsPlaceholder = true, StatusBrush = HIDE.Services.Theme.Brush("#808080") });
    }

    private void ReloadDocumentFromDisk(TabDocument doc)
    {
        try
        {
            var text = File.ReadAllText(doc.FilePath);
            doc.Content = text; doc.SavedContent = text; doc.IsDirty = false;
            if (ReferenceEquals(doc, _activeDoc)) { _suppressEditorEvents = true; _editor!.Text = text; _suppressEditorEvents = false; }
        }
        catch { }
    }
}
