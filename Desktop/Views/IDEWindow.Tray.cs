using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using HIDE.Services;

namespace HIDE.Views;

public partial class IDEWindow
{
    /// <summary>Normal or maximized, whichever the window was before it was last minimized.</summary>
    private WindowState _stateBeforeMinimize = WindowState.Normal;
    private bool _exitConfirmed;
    private bool _exitDialogOpen;

    private void InitTray()
    {
        PropertyChanged += (_, e) =>
        {
            if (e.Property != WindowStateProperty || e.NewValue is not WindowState.Minimized) return;
            if (e.OldValue is WindowState old and not WindowState.Minimized) _stateBeforeMinimize = old;
            // Minimize hides the window from the taskbar too (Settings -> General); the tray icon brings it back.
            if (SettingsService.GetBool(TrayService.MinimizeToTrayKey, false)) Hide();
        };
    }

    /// <summary>
    /// Close hides to the tray when enabled (Settings -> General); otherwise (or on tray Exit) prompts with
    /// an exit confirmation dialog whenever unsaved files, open tabs, or terminal sessions exist.
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!TrayService.ExitRequested && e.CloseReason == WindowCloseReason.WindowClosing
            && SettingsService.GetBool(TrayService.CloseToTrayKey, false))
        {
            e.Cancel = true;
            Hide();
            return;
        }

        if (!_exitConfirmed && e.CloseReason != WindowCloseReason.OSShutdown)
        {
            var dirty = OpenDocuments.Where(d => d.IsDirty).ToList();
            bool offerTray = !TrayService.ExitRequested && e.CloseReason == WindowCloseReason.WindowClosing;
            if (offerTray || dirty.Count > 0 || OpenDocuments.Count > 0 || TerminalSessions.Count > 0)
            {
                e.Cancel = true;
                _ = PromptConfirmExitAsync(dirty, offerTray);
                return;
            }
        }

        base.OnClosing(e);
    }

    private enum IdeExitChoice { Cancel, CloseToTray, SaveAndExit, DiscardAndExit }

    private async Task PromptConfirmExitAsync(List<HIDE.Models.TabDocument> dirty, bool offerTray)
    {
        if (_exitDialogOpen) return;
        _exitDialogOpen = true;
        try
        {
            var choice = await ShowExitConfirmationDialogAsync(dirty, offerTray);
            if (choice == IdeExitChoice.CloseToTray)
            {
                TrayService.CancelExit();
                Hide();
                return;
            }
            if (choice == IdeExitChoice.Cancel)
            {
                TrayService.CancelExit();
                return;
            }
            if (choice == IdeExitChoice.SaveAndExit)
            {
                foreach (var doc in dirty)
                {
                    if (!OpenDocuments.Contains(doc)) continue;
                    if (!await SaveDocumentAsync(doc))
                    {
                        TrayService.CancelExit();
                        return;
                    }
                }
            }
            _exitConfirmed = true;
            Close();
        }
        finally
        {
            _exitDialogOpen = false;
        }
    }

    private async Task<IdeExitChoice> ShowExitConfirmationDialogAsync(List<HIDE.Models.TabDocument> dirty, bool offerTray)
    {
        var result = IdeExitChoice.Cancel;
        bool hasDirty = dirty.Count > 0;
        string title = hasDirty ? "Unsaved changes in HIDE" : "Exit HIDE?";
        string message;
        if (hasDirty)
        {
            var names = string.Join(", ", dirty.Take(4).Select(d => d.Name));
            if (dirty.Count > 4) names += $", and {dirty.Count - 4} more";
            message = dirty.Count == 1
                ? $"“{dirty[0].Name}” has unsaved changes. Save before exiting HIDE?"
                : $"You have {dirty.Count} unsaved files ({names}). Save before exiting HIDE?";
        }
        else if (OpenDocuments.Count > 0 || TerminalSessions.Count > 0)
        {
            var parts = new List<string>();
            if (OpenDocuments.Count > 0) parts.Add($"{OpenDocuments.Count} open editor tab{(OpenDocuments.Count == 1 ? "" : "s")}");
            if (TerminalSessions.Count > 0) parts.Add($"{TerminalSessions.Count} terminal session{(TerminalSessions.Count == 1 ? "" : "s")}");
            message = $"Close {string.Join(" and ", parts)} and exit HIDE?";
        }
        else
        {
            message = "Do you want to close HIDE to the Tray-System (keep running in background) or exit completely?";
        }

        var dlg = new Window
        {
            Title = title,
            Width = offerTray ? (hasDirty ? 560 : 490) : 450,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = HIDE.Services.Theme.Brush("#1C1C22"),
        };

        Button MakeBtn(string text, IdeExitChoice c, string classes)
        {
            var b = new Button { Content = text, MinWidth = 94, Padding = new Thickness(14, 7), HorizontalContentAlignment = HorizontalAlignment.Center };
            foreach (var cls in classes.Split(' ', StringSplitOptions.RemoveEmptyEntries)) b.Classes.Add(cls);
            b.Click += (_, _) => { result = c; dlg.Close(); };
            return b;
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(MakeBtn("Cancel", IdeExitChoice.Cancel, "inactive"));
        if (offerTray)
        {
            var trayBtn = MakeBtn("Close to Tray-System", IdeExitChoice.CloseToTray, "inactive");
            trayBtn.Background = HIDE.Services.Theme.Brush("#28FFC94A");
            trayBtn.Foreground = HIDE.Services.Theme.Brush("#FFC94A");
            trayBtn.BorderBrush = HIDE.Services.Theme.Brush("#88FFC94A");
            trayBtn.BorderThickness = new Thickness(1);
            actions.Children.Add(trayBtn);
        }
        if (hasDirty)
        {
            actions.Children.Add(MakeBtn("Discard & Exit", IdeExitChoice.DiscardAndExit, "inactive"));
            actions.Children.Add(MakeBtn("Save All & Exit", IdeExitChoice.SaveAndExit, "primary"));
        }
        else
        {
            actions.Children.Add(MakeBtn("Exit", IdeExitChoice.DiscardAndExit, "primary"));
        }

        dlg.Content = new Border
        {
            Padding = new Thickness(22),
            BorderBrush = HIDE.Services.Theme.Brush("#32323D"),
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = HIDE.Services.Theme.Brush("#F2F2F7") },
                    new TextBlock { Text = message, FontSize = 13, Foreground = HIDE.Services.Theme.Brush("#A8A8B6"), TextWrapping = TextWrapping.Wrap, LineHeight = 19 },
                    actions,
                },
            },
        };
        dlg.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { result = IdeExitChoice.Cancel; dlg.Close(); e.Handled = true; }
            else if (e.Key == Key.Enter) { result = hasDirty ? IdeExitChoice.SaveAndExit : IdeExitChoice.DiscardAndExit; dlg.Close(); e.Handled = true; }
        };

        await dlg.ShowDialog(this);
        return result;
    }

    public void RestoreFromTray()
    {
        // Hiding keeps the window's size, position and maximized state; only undo a taskbar minimize.
        if (WindowState == WindowState.Minimized) WindowState = _stateBeforeMinimize;
        Show();
        Activate();
        // Windows can still leave a restored window behind others: bring it to the top once.
        Topmost = true;
        Topmost = false;
        Focus();
    }
}
