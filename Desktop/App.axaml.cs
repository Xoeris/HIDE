using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using HIDE.Services;
using HIDE.Views;

namespace HIDE;

public partial class App : Application
{
    private static readonly TimeSpan MinSplash = TimeSpan.FromMilliseconds(1100);
    private static readonly TimeSpan WizardToSplashDelay = TimeSpan.FromMilliseconds(600);   // pause after the wizard closes, before the splash appears
    private static readonly TimeSpan SplashToIdeDelay = TimeSpan.FromMilliseconds(450);      // pause after the splash closes, before the IDE appears

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Theme.Initialize();
        Theme.RegisterResources(Resources, ThemePalette.Colors);
        foreach (var (k, h) in ThemeNamed.Brushes) Resources[k] = Theme.Brush(h);
        Theme.Apply(SettingsService.GetString(Theme.Key, "Dark"));
    }

    public override void OnFrameworkInitializationCompleted()
    {
        HIDE.Loc.Init();
        HIDE.Views.HoverReset.Install();
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // The splash and the first-run wizard are not the main window, so closing one of them must not end the app.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            if (!IDEWindow.IsLite) TrayService.Install(this);
            if (SettingsService.GetBool(AutoStart.RunAtStartupKey, false)) AutoStart.Apply(true); // keep the entry pointing at this copy
            _ = StartAsync(desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }

    public const string ShowSplashKey = "startup.showSplash";

    private static async Task StartAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        // HIDE-Lite opens straight into the editor: no first-run wizard, splash or hidden start.
        if (IDEWindow.IsLite)
        {
            var lite = new IDEWindow();
            desktop.MainWindow = lite;
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            lite.Show();
            return;
        }
        var args = desktop.Args ?? Array.Empty<string>();
        bool forceFirstRun = args.Any(a => a.Equals("--first-run", StringComparison.OrdinalIgnoreCase) || a.Equals("--reset-first-run", StringComparison.OrdinalIgnoreCase));
        bool firstRun = forceFirstRun || SettingsService.GetBool(FirstRunWindow.FirstRunKey, true);

        if (firstRun)
        {
            var wizard = new FirstRunWindow();
            wizard.Completed += () => _ = LaunchIdeAsync(desktop, WizardToSplashDelay);
            wizard.Show();
            return;
        }
        await LaunchIdeAsync(desktop, TimeSpan.Zero);
    }

    /// <summary>Shows the splash, builds the IDE window behind it, keeps the splash up for a minimum time, then swaps them.</summary>
    private static async Task LaunchIdeAsync(IClassicDesktopStyleApplicationLifetime desktop, TimeSpan delayBeforeSplash)
    {
        // Started at sign-in with "Start minimized to tray": no splash, no window, only the tray icon.
        // Do NOT assign desktop.MainWindow here: StartAsync runs synchronously until the first await,
        // and Avalonia automatically calls MainWindow.Show() if desktop.MainWindow is set during startup.
        bool startHidden = SettingsService.GetBool(AutoStart.RunAtStartupKey, false)
            && SettingsService.GetBool(AutoStart.StartInTrayKey, true)
            && AutoStart.IsAutoStartLaunch(desktop.Args);
        if (startHidden)
        {
            IDEWindow hidden;
            try { hidden = new IDEWindow(); }
            catch { desktop.Shutdown(1); throw; }
            TrayService.HiddenMainWindow = hidden;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            return;
        }

        if (!SettingsService.GetBool(ShowSplashKey, true))
        {
            IDEWindow direct;
            try { direct = new IDEWindow(); }
            catch { desktop.Shutdown(1); throw; }
            desktop.MainWindow = direct;
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            direct.Show();
            return;
        }

        if (delayBeforeSplash > TimeSpan.Zero) await Task.Delay(delayBeforeSplash);
        var clock = Stopwatch.StartNew();
        var splash = new SplashWindow();
        splash.Show();
        await Task.Delay(60);                       // let the splash paint before the IDE window blocks the UI thread

        splash.SetStatus("Starting…");
        HIDE.Views.StartupProgress.Sink = splash.SetProgress;
        IDEWindow ide;
        try { ide = new IDEWindow(); }
        catch { HIDE.Views.StartupProgress.Sink = null; splash.Close(); desktop.Shutdown(1); throw; }
        HIDE.Views.StartupProgress.Sink = null;

        // the bar eases up to 100% before the splash goes away
        splash.SetProgress("Ready", 1.0);
        var left = MinSplash - clock.Elapsed;
        await Task.Delay(left > TimeSpan.FromMilliseconds(350) ? left : TimeSpan.FromMilliseconds(350));

        splash.Close();
        await Task.Delay(SplashToIdeDelay);
        desktop.MainWindow = ide;
        desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
        ide.Show();
    }
}
