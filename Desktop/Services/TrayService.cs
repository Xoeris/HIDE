using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using HIDE.Views;

namespace HIDE.Services;

/// <summary>The notification-area (tray) icon: click to show HIDE, right-click for Show / Exit.</summary>
public static class TrayService
{
    public const string CloseToTrayKey = "window.closeToTray";
    public const string MinimizeToTrayKey = "window.minimizeToTray";

    /// <summary>Set by the tray's Exit: the next close really quits instead of hiding to the tray.</summary>
    public static bool ExitRequested { get; private set; }

    /// <summary>Holds the IDEWindow when started minimized to tray before desktop.MainWindow is attached.</summary>
    public static IDEWindow? HiddenMainWindow { get; set; }

    public static void Install(Application app)
    {
        var show = new NativeMenuItem("Show HIDE");
        show.Click += (_, _) => ShowMain();
        var exit = new NativeMenuItem("Exit");
        exit.Click += (_, _) => Exit();
        var menu = new NativeMenu();
        menu.Items.Add(show);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exit);

        var icon = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://HIDE/Assets/HIDE.ico"))),
            ToolTipText = "HIDE",
            Menu = menu,
        };
        icon.Clicked += (_, _) => ShowMain();
        TrayIcon.SetIcons(app, new TrayIcons { icon });
    }

    public static void ShowMain()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime life)
            return;
        var w = life.MainWindow as IDEWindow ?? HiddenMainWindow;
        if (w is null) return;
        if (life.MainWindow is null)
        {
            life.MainWindow = w;
            life.ShutdownMode = ShutdownMode.OnMainWindowClose;
            HiddenMainWindow = null;
        }
        w.RestoreFromTray();
    }

    /// <summary>Really quits (the window's close button may only hide the IDE to the tray).</summary>
    public static void Exit()
    {
        ExitRequested = true;
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime life)
        {
            var w = life.MainWindow as IDEWindow ?? HiddenMainWindow;
            if (w is not null)
            {
                if (life.MainWindow is null)
                {
                    life.MainWindow = w;
                    life.ShutdownMode = ShutdownMode.OnMainWindowClose;
                    HiddenMainWindow = null;
                }
                if (!w.IsVisible) w.RestoreFromTray();
                w.Close();
                return;
            }
            life.Shutdown();
        }
    }

    /// <summary>Clears ExitRequested if the user cancels the exit confirmation dialog.</summary>
    public static void CancelExit() => ExitRequested = false;
}
