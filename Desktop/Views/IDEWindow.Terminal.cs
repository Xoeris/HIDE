using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using HIDE.Models;

namespace HIDE.Views;

/// <summary>Integrated terminal sessions (ported from IDEWindow.Terminal.Sessions / SessionMgmt / Kill).</summary>
public partial class IDEWindow
{
    private const int TerminalMaxChars = 200_000;
    private static readonly Regex AnsiRegex = new(@"\x1B\[[0-?]*[ -/]*[@-~]|\x1B\][^\x07]*(\x07|\x1B\\)", RegexOptions.Compiled);

    public ObservableCollection<TerminalSession> TerminalSessions { get; } = new();
    private TerminalSession? _activeTerminal;
    private int _terminalCounter = 1;
    private string _selectedTerminal = HIDE.Services.SettingsService.GetString("terminal.defaultShell", HIDE.AI.Xalme.XalmePaths.FindXcuBinary() != null ? "xcu" : "pwsh");   // xcu ships with HIDE, so it is the default terminal
    private readonly List<string> _termHistory = new();
    private int _termHistoryIndex;

    private void InitTerminal()
    {
        var b = BottomPanelPart;
        b.TerminalSessionsListBox.ItemsSource = TerminalSessions;
        b.TerminalSessionsListBox.SelectionChanged += (_, _) =>
        {
            if (b.TerminalSessionsListBox.SelectedItem is TerminalSession s && !ReferenceEquals(s, FocusedTerminal)) ActivateTerminal(s);
        };
        // The per-row ✕ inside the sessions list.
        b.TerminalSessionsListBox.AddHandler(Button.ClickEvent, (object? _, RoutedEventArgs e) =>
        {
            if (e.Source is Control c && c.DataContext is TerminalSession s) { KillTerminal(s); e.Handled = true; }
        }, RoutingStrategies.Bubble);

        b.TerminalInputBox.KeyDown += TerminalInput_KeyDown;
        b.DockNewBtn.Click += (_, _) => NewTerminal(_selectedTerminal);
        b.DockSplitBtn.Click += (_, _) => SplitTerminal();
        b.DockKillBtn.Click += (_, _) => { if (FocusedTerminal is { } f) KillTerminal(f); };
        b.DockSessionsBtn.Click += (_, _) => ShowTerminalSwitchMenu(b.DockSessionsBtn);
        b.TerminalInputBoxRight.KeyDown += (s, e) => TerminalInput_KeyDown(s, e);
        foreach (var btn in b.TerminalPaneLeft.GetLogicalDescendants().OfType<Button>())
            if (ToolTip.GetTip(btn) is string t0 && t0.StartsWith("Kill Terminal")) btn.Click += (_, _) => { if (FocusedTerminal is { } f) KillTerminal(f); };
        foreach (var btn in b.TerminalPaneRight.GetLogicalDescendants().OfType<Button>())
            if (ToolTip.GetTip(btn) is string t1 && t1.StartsWith("Kill Split")) btn.Click += (_, _) => { if (_splitTerminal != null) KillTerminal(_splitTerminal); };
        b.TerminalHostRight.GotFocus += (_, _) => FollowFocus(split: true);
        b.TerminalHost.GotFocus += (_, _) => FollowFocus(split: false);
        TerminalSessions.CollectionChanged += (_, _) => UpdateSessionList();
        UpdateSessionList();
        b.TabTerminal.Click += (_, _) => { if (TerminalSessions.Count == 0) NewTerminal(_selectedTerminal); else if (FocusedTerminal is { } s) FocusTerminal(s, _focusSplit); };
        if (OperatingSystem.IsLinux())
        {
            Voltrix.Terminal.PtySession.PreferBundledXcu = false;   // HIDE's own xcu is for its agent; the shell gets the system's current one
            void MatchTheme() => Voltrix.Terminal.TerminalTheme.Embed(HIDE.Services.Theme.IsLight, HIDE.Services.Theme.Resolve(Avalonia.Media.Color.Parse("#181818")));
            MatchTheme();
            HIDE.Services.Theme.Changed += MatchTheme;
            var titles = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            titles.Tick += (_, _) => UpdateTerminalTitles();
            titles.Start();
            Closed += (_, _) => { titles.Stop(); HIDE.Services.Theme.Changed -= MatchTheme; };
        }
        b.TerminalOutputRight.GotFocus += (_, _) => { if (_splitTerminal != null) _focusSplit = true; };
        b.TerminalInputBoxRight.GotFocus += (_, _) => _focusSplit = true;
        b.TerminalInputBox.GotFocus += (_, _) => _focusSplit = false;
        ApplyTerminalFont();
        HIDE.Services.SettingsService.Changed += k => { if (k == "terminal.fontSize") Dispatcher.UIThread.Post(ApplyTerminalFont); };

        foreach (var btn in b.TerminalActionControls.GetLogicalDescendants().OfType<Button>())
        {
            switch (ToolTip.GetTip(btn) as string)
            {
                case "New Terminal": btn.Click += (_, _) => NewTerminal(_selectedTerminal); break;
                case "Kill Terminal": btn.Click += (_, _) => { if (FocusedTerminal is { } f) KillTerminal(f); }; break;
                case "Split Terminal": btn.Click += (_, _) => SplitTerminal(); break;
            }
        }
        foreach (var flyout in b.TerminalActionControls.GetLogicalDescendants().OfType<Button>().Select(x => x.ContextFlyout).OfType<MenuFlyout>())
        {
            WireMenu(flyout, new()
            {
                ["New Terminal"] = () => NewTerminal(_selectedTerminal),
                ["PowerShell"] = () => { _selectedTerminal = "powershell"; NewTerminal("powershell"); },
                ["PowerShell Core"] = () => { _selectedTerminal = "pwsh"; NewTerminal("pwsh"); },
                ["Command Prompt"] = () => { _selectedTerminal = "cmd"; NewTerminal("cmd"); },
                ["Git Bash"] = () => { _selectedTerminal = "bash"; NewTerminal("bash"); },
                ["XCU Shell"] = () => { _selectedTerminal = "xcu"; NewTerminal("xcu"); },
                ["Kill Terminal"] = () => { if (FocusedTerminal is { } f) KillTerminal(f); },
                ["Clear Terminal"] = ClearTerminal,
                ["Split Terminal"] = () => SplitTerminal(),
                ["Split: PowerShell"] = () => SplitTerminal("powershell"),
                ["Split: PowerShell Core"] = () => SplitTerminal("pwsh"),
                ["Split: Command Prompt"] = () => SplitTerminal("cmd"),
                ["Split: Git Bash"] = () => SplitTerminal("bash"),
            });
        }

        // Bottom-panel tabs.
        b.TabProblems.Click += (_, _) => ShowBottomTab(b.ProblemsGrid);
        b.TabOutput.Click += (_, _) => ShowBottomTab(b.OutputGrid);
        b.TabDebugConsole.Click += (_, _) => ShowBottomTab(b.DebugConsoleGrid);
        b.TabTerminal.Click += (_, _) => ShowBottomTab(b.TerminalMainGrid);

        Closing += (_, _) => { foreach (var s in TerminalSessions.ToList()) KillProcess(s); };
    }

    /// <summary>The terminal the user is working in: the right pane of a split when it has the focus, else the left one.</summary>
    private TerminalSession? FocusedTerminal => _focusSplit && _splitTerminal != null ? _splitTerminal : _activeTerminal;

    private void FollowFocus(bool split)
    {
        _focusSplit = split && _splitTerminal != null;
        if (FocusedTerminal is not { } s) return;
        BottomPanelPart.TerminalSessionsListBox.SelectedItem = s;
        BottomPanelPart.ActiveTerminalName.Text = s.ShellBadge;
    }

    /// <summary>As in VS Code, the session list only shows once there is something to switch between.</summary>
    private void UpdateSessionList() => BottomPanelPart.TerminalMainGrid.ColumnDefinitions[3].Width =
        new GridLength(AtBottom("terminal") && TerminalSessions.Count > 1 ? 140 : 0);

    /// <summary>Names each shell session after the program running in it, or the shell when idle.</summary>
    private void UpdateTerminalTitles()
    {
        foreach (var s in TerminalSessions)
        {
            if (s.View is not Voltrix.Terminal.TerminalView view) continue;
            var name = view.ForegroundCommandName ?? s.ShellType;
            if (s.ShellBadge == name) continue;
            s.ShellBadge = name;
            s.Title = $"{s.Id}: {name}";
            if (ReferenceEquals(s, FocusedTerminal)) BottomPanelPart.ActiveTerminalName.Text = name;
            if (ReferenceEquals(s, _activeTerminal)) BottomPanelPart.TerminalLeftTitle.Text = s.Title;
            if (ReferenceEquals(s, _splitTerminal)) BottomPanelPart.TerminalRightTitle.Text = s.Title;
        }
    }

    /// <summary>Ctrl+` as in VS Code: show and focus the terminal; pressed again inside it, hide the panel.</summary>
    private void ToggleTerminalFocus(bool inTerminal)
    {
        if (inTerminal && !_panelHidden && AtBottom("terminal")) { SetPanel(false, animate: true); return; }
        EnsurePanelVisible();
        ShowBottomTab(BottomPanelPart.TerminalMainGrid);
        if (FocusedTerminal is { } s) FocusTerminal(s, _focusSplit); else NewTerminal(_selectedTerminal);
    }

    /// <summary>Lists the terminal sessions so one can be picked when the sessions list is not on screen (the terminal is docked in a sidebar).</summary>
    private void ShowTerminalSwitchMenu(Control anchor)
    {
        var menu = new ContextMenu();
        foreach (var s in TerminalSessions.ToList())
        {
            var session = s;
            var mi = new MenuItem { Header = (ReferenceEquals(session, _activeTerminal) ? "● " : "   ") + session.Title };
            mi.Click += (_, _) => ActivateTerminal(session);
            menu.Items.Add(mi);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "No terminals", IsEnabled = false });
        menu.Open(anchor);
    }

    private TerminalSession? _splitTerminal;
    private bool _focusSplit;

    /// <summary>Opens a second shell next to the active one (right pane); the sessions list still holds both.</summary>
    private void SplitTerminal(string? shell = null)
    {
        var b = BottomPanelPart;
        if (_splitTerminal != null) { ActivateSplitFocus(); return; }
        if (_activeTerminal == null) { NewTerminal(shell ?? _selectedTerminal); return; }   // nothing to split yet
        var left = _activeTerminal;
        var s = NewTerminal(shell ?? _selectedTerminal);
        ActivateTerminal(left!);
        _splitTerminal = s;
        b.TerminalMainGrid.ColumnDefinitions[2].Width = new Avalonia.Controls.GridLength(1, Avalonia.Controls.GridUnitType.Star);
        b.TerminalPaneRight.IsVisible = true;
        b.TerminalPaneSplitter.IsVisible = true;
        b.TerminalRightTitle.Text = s.Title;
        ShowInPane(s, right: true);
        ActivateSplitFocus();
    }

    private void ActivateSplitFocus() { _focusSplit = true; if (_splitTerminal != null) FocusTerminal(_splitTerminal, right: true); }

    private void CloseSplitPane()
    {
        var b = BottomPanelPart;
        _splitTerminal = null; _focusSplit = false;
        b.TerminalHostRight.Content = null;
        if (_activeTerminal != null) { b.ActiveTerminalName.Text = _activeTerminal.ShellBadge; b.TerminalSessionsListBox.SelectedItem = _activeTerminal; }
        b.TerminalPaneRight.IsVisible = false;
        b.TerminalPaneSplitter.IsVisible = false;
        b.TerminalMainGrid.ColumnDefinitions[2].Width = new Avalonia.Controls.GridLength(0);
    }

    private void ShowBottomTab(Control target)
    {
        var b = BottomPanelPart;
        // a panel docked in a sidebar stays visible there; only the ones still in the bottom panel take turns
        if (AtBottom("problems")) b.ProblemsGrid.IsVisible = ReferenceEquals(target, b.ProblemsGrid);
        if (AtBottom("output")) b.OutputGrid.IsVisible = ReferenceEquals(target, b.OutputGrid);
        if (AtBottom("debugConsole")) b.DebugConsoleGrid.IsVisible = ReferenceEquals(target, b.DebugConsoleGrid);
        if (AtBottom("terminal")) b.TerminalMainGrid.IsVisible = ReferenceEquals(target, b.TerminalMainGrid);
        b.TerminalActionControls.IsVisible = ReferenceEquals(target, b.TerminalMainGrid) && AtBottom("terminal");
        void Style(Button tab, bool on) { tab.Foreground = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(on ? "#CCCCCC" : "#888888")); tab.FontWeight = on ? Avalonia.Media.FontWeight.Bold : Avalonia.Media.FontWeight.Normal; }
        Style(b.TabProblems, ReferenceEquals(target, b.ProblemsGrid));
        Style(b.TabOutput, ReferenceEquals(target, b.OutputGrid));
        Style(b.TabDebugConsole, ReferenceEquals(target, b.DebugConsoleGrid));
        Style(b.TabTerminal, ReferenceEquals(target, b.TerminalMainGrid));
        UpdateBottomPanelResponsive();
    }

    private void StartInitialTerminal()
    {
        if (TerminalSessions.Count == 0) NewTerminal(_selectedTerminal);
    }

    private static (string file, string args) ResolveShell(string tag)
    {
        static string? OnPath(string exe)
        {
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                try { var p = Path.Combine(dir.Trim('"'), exe); if (File.Exists(p)) return p; } catch { }
            }
            return null;
        }
        string t = tag.ToLowerInvariant();
        if (t == "xcu" && !OperatingSystem.IsLinux())   // on Linux "xcu" is the Voltrix XCU terminal: the login shell in a real PTY
            return (HIDE.AI.Xalme.XalmePaths.FindXcuBinary() ?? throw new InvalidOperationException(
                $"XCU is not available for this system. Put a {HIDE.AI.Xalme.XalmePaths.XcuFileName} built for it next to HIDE or on your PATH " +
                "(from the Xalme sources: \"cargo build --release\" in Xalme/utilities), or set XCU_BIN to its path."), "");

        if (!OperatingSystem.IsWindows())
        {
            // Linux / macOS: the shell named by the tab if installed, otherwise the user's login shell.
            string login = Environment.GetEnvironmentVariable("SHELL") is { Length: > 0 } sh && File.Exists(sh) ? sh
                : File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh";
            return t switch
            {
                "bash" => (OnPath("bash") ?? login, ""),
                "pwsh" or "powershell" => OnPath("pwsh") is { } pwsh ? (pwsh, "-NoProfile") : (login, ""),
                _ => (login, ""),
            };
        }

        switch (t)
        {
            case "cmd": return ("cmd.exe", "");
            case "bash":
                foreach (var p in new[] { @"C:\Program Files\Git\bin\bash.exe", @"C:\Program Files (x86)\Git\bin\bash.exe" })
                    if (File.Exists(p)) return (p, "--login -i");
                return ("bash.exe", "--login -i");
            case "pwsh": return (OnPath("pwsh.exe") ?? "powershell.exe", "-NoProfile");
            default: return ("powershell.exe", "-NoProfile");
        }
    }

    public TerminalSession NewTerminal(string shellTag)
    {
        int id = _terminalCounter++;
        string badge = shellTag.ToLowerInvariant() is "powershell" or "pwsh" ? "pwsh" : shellTag.ToLowerInvariant();
        var session = new TerminalSession
        {
            Id = id, ShellType = shellTag, ShellBadge = badge, Title = $"{id}: {badge}",
            Output = HIDE.Services.SettingsService.GetBool("terminal.clearOnLaunch", false) ? "" : $"[{badge}] shell ready — type a command and press Enter\n",
        };

        try
        {
            var (file, args) = ResolveShell(shellTag);
            if (OperatingSystem.IsLinux())
            {
                var shellName = Path.GetFileName(file);
                session.ShellType = shellName;
                session.ShellBadge = shellName;
                session.Title = $"{id}: {shellName}";
                var command = args.Length > 0 ? new[] { file }.Concat(args.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray() : new[] { file };
                var view = new Voltrix.Terminal.TerminalView(command, TerminalWorkingDirectory(), TerminalFontSize());
                view.ProcessExited += () => { if (TerminalSessions.Contains(session)) KillTerminal(session); };
                session.View = view;
                foreach (var (header, action) in new (string, Action)[] { ("Split Terminal", () => SplitTerminal()), ("Kill Terminal", () => KillTerminal(session)) })
                {
                    var item = new MenuItem { Header = header };
                    item.Click += (_, _) => action();
                    view.ContextMenu!.Items.Add(item);
                }
                session.Output = "";
                TerminalSessions.Add(session);
                ActivateTerminal(session);
                return session;
            }
            var p = new Process();
            p.StartInfo.FileName = file;
            var extra = OperatingSystem.IsWindows() ? HIDE.Services.SettingsService.GetString("terminal.integrated.shellArgs.windows", "").Trim() : "";
            p.StartInfo.Arguments = extra.Length > 0 ? extra : args;
            p.StartInfo.UseShellExecute = false;
            p.StartInfo.RedirectStandardInput = true;
            p.StartInfo.RedirectStandardOutput = true;
            p.StartInfo.RedirectStandardError = true;
            p.StartInfo.StandardOutputEncoding = Encoding.UTF8;
            p.StartInfo.StandardErrorEncoding = Encoding.UTF8;
            p.StartInfo.CreateNoWindow = true;
            p.StartInfo.WorkingDirectory = TerminalWorkingDirectory();

            p.OutputDataReceived += (_, e) => { if (e.Data != null) AppendTerminal(session, e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) AppendTerminal(session, e.Data); };
            p.EnableRaisingEvents = true;
            p.Exited += (_, _) => AppendTerminal(session, $"[process exited with code {SafeExit(p)}]");
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            session.Process = p;
            session.Input = p.StandardInput;
            session.Input.AutoFlush = true;
        }
        catch (Exception ex) { session.Output += $"Failed to start terminal: {ex.Message}\n"; }

        TerminalSessions.Add(session);
        ActivateTerminal(session);
        return session;
    }

    private string TerminalWorkingDirectory()
    {
        var setting = HIDE.Services.SettingsService.GetString("terminal.cwd", "").Trim();
        return setting.Length > 0 && Directory.Exists(setting) ? setting
            : _workspacePath != null && Directory.Exists(_workspacePath)
            ? _workspacePath : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private static int TerminalFontSize() => Math.Clamp(HIDE.Services.SettingsService.GetInt("terminal.fontSize", 13), 8, 40);

    /// <summary>Puts a session in the left or right pane: its XCU view, or the text box and input line.</summary>
    private void ShowInPane(TerminalSession? session, bool right)
    {
        var b = BottomPanelPart;
        var host = right ? b.TerminalHostRight : b.TerminalHost;
        var other = right ? b.TerminalHost : b.TerminalHostRight;
        var view = session?.View;
        if (view != null && ReferenceEquals(other.Content, view)) other.Content = null;   // a control has one parent
        host.Content = view;
        host.IsVisible = view != null;
        (right ? b.TerminalOutputRight : b.TerminalOutput).IsVisible = view == null;
        (right ? b.TerminalInputRowRight : b.TerminalInputRow).IsVisible = view == null;
        if (view == null) { var box = right ? b.TerminalOutputRight : b.TerminalOutput; box.Text = session?.Output ?? ""; box.CaretIndex = box.Text.Length; }
    }

    private void FocusTerminal(TerminalSession session, bool right = false) => Dispatcher.UIThread.Post(() =>
    {
        if (session.View is { } view) view.Focus();
        else (right ? BottomPanelPart.TerminalInputBoxRight : BottomPanelPart.TerminalInputBox).Focus();
    }, DispatcherPriority.Background);

    private static int SafeExit(Process p) { try { return p.ExitCode; } catch { return -1; } }

    private void AppendTerminal(TerminalSession session, string line)
    {
        line = AnsiRegex.Replace(line, "");
        Dispatcher.UIThread.Post(() =>
        {
            var text = session.Output + line + "\n";
            if (text.Length > TerminalMaxChars) text = text.Substring(text.Length - TerminalMaxChars);
            session.Output = text;
            if (ReferenceEquals(session, _activeTerminal)) ShowTerminalText(text);
            if (ReferenceEquals(session, _splitTerminal)) { var r = BottomPanelPart.TerminalOutputRight; r.Text = text; r.CaretIndex = text.Length; }
        }, DispatcherPriority.Background);
    }

    private void ShowTerminalText(string text)
    {
        var box = BottomPanelPart.TerminalOutput;
        box.Text = text;
        box.CaretIndex = text.Length;
    }

    private void ActivateTerminal(TerminalSession session)
    {
        if (ReferenceEquals(session, _splitTerminal)) { ActivateSplitFocus(); return; }   // already on screen, in the right pane
        _activeTerminal = session;
        _focusSplit = false;
        var b = BottomPanelPart;
        if (!ReferenceEquals(b.TerminalSessionsListBox.SelectedItem, session)) b.TerminalSessionsListBox.SelectedItem = session;
        b.ActiveTerminalName.Text = session.ShellBadge;
        b.TerminalLeftTitle.Text = session.Title;
        ShowInPane(session, right: false);
        FocusTerminal(session);
    }

    private void TerminalInput_KeyDown(object? sender, KeyEventArgs e)
    {
        var box = ReferenceEquals(sender, BottomPanelPart.TerminalInputBoxRight) ? BottomPanelPart.TerminalInputBoxRight : BottomPanelPart.TerminalInputBox;
        var target = ReferenceEquals(box, BottomPanelPart.TerminalInputBoxRight) ? _splitTerminal : _activeTerminal;
        if (e.Key == Key.Enter)
        {
            var cmd = box.Text ?? "";
            box.Text = "";
            e.Handled = true;
            if (target?.Input == null) return;
            if (cmd.Trim().Length > 0) { _termHistory.Add(cmd); }
            _termHistoryIndex = _termHistory.Count;
            AppendTerminal(target, "> " + cmd);
            try { target.Input.WriteLine(cmd); } catch (Exception ex) { AppendTerminal(target, "[write failed: " + ex.Message + "]"); }
        }
        else if (e.Key == Key.Up && _termHistory.Count > 0)
        {
            _termHistoryIndex = Math.Max(0, _termHistoryIndex - 1);
            box.Text = _termHistory[_termHistoryIndex]; box.CaretIndex = box.Text.Length; e.Handled = true;
        }
        else if (e.Key == Key.Down && _termHistory.Count > 0)
        {
            _termHistoryIndex = Math.Min(_termHistory.Count, _termHistoryIndex + 1);
            box.Text = _termHistoryIndex >= _termHistory.Count ? "" : _termHistory[_termHistoryIndex]; box.CaretIndex = box.Text.Length; e.Handled = true;
        }
    }

    private void ClearTerminal()
    {
        var focused = _focusSplit && _splitTerminal != null ? _splitTerminal : _activeTerminal;
        if (focused?.View is Voltrix.Terminal.TerminalView view) { view.ClearTab(); return; }
        if (_focusSplit && _splitTerminal != null) { _splitTerminal.Output = ""; BottomPanelPart.TerminalOutputRight.Text = ""; return; }
        if (_activeTerminal == null) return;
        _activeTerminal.Output = "";
        ShowTerminalText("");
    }

    private static void KillProcess(TerminalSession s)
    {
        (s.View as Voltrix.Terminal.TerminalView)?.Shutdown();
        try { if (s.Process is { HasExited: false } p) p.Kill(entireProcessTree: true); } catch { }
        try { s.Process?.Dispose(); } catch { }
        s.Process = null; s.Input = null;
    }

    public void KillTerminal(TerminalSession session)
    {
        KillProcess(session);
        if (ReferenceEquals(session, _splitTerminal)) { TerminalSessions.Remove(session); CloseSplitPane(); return; }
        int idx = TerminalSessions.IndexOf(session);
        TerminalSessions.Remove(session);
        if (!ReferenceEquals(_activeTerminal, session)) return;
        _activeTerminal = null;
        if (TerminalSessions.Count > 0)
        {
            var left = TerminalSessions.Where(s => !ReferenceEquals(s, _splitTerminal)).ElementAtOrDefault(Math.Max(0, idx - 1))
                ?? TerminalSessions.FirstOrDefault(s => !ReferenceEquals(s, _splitTerminal));
            if (left == null) { left = TerminalSessions[0]; CloseSplitPane(); }   // only the split is left: it takes the whole panel
            ActivateTerminal(left);
        }
        else if (OperatingSystem.IsLinux()) { ShowInPane(null, right: false); BottomPanelPart.TerminalInputRow.IsVisible = false; BottomPanelPart.ActiveTerminalName.Text = "terminal"; if (AtBottom("terminal") && BottomPanelPart.TerminalMainGrid.IsVisible) SetPanel(false, animate: true); }   // last one closed: the panel goes too
        else { ShowInPane(null, right: false); BottomPanelPart.ActiveTerminalName.Text = "terminal"; BottomPanelPart.TerminalLeftTitle.Text = ""; }
    }
}

public partial class IDEWindow
{
    private void ApplyTerminalFont()
    {
        double size = HIDE.Services.SettingsService.GetInt("terminal.fontSize", 13);
        if (size < 8 || size > 40) return;
        foreach (var s in TerminalSessions) (s.View as Voltrix.Terminal.TerminalView)?.SetFontSize(size);
        BottomPanelPart.TerminalOutput.FontSize = size;
        BottomPanelPart.TerminalInputBox.FontSize = size;
    }
}
