using System.IO.Compression;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace HIDE.Installer;

public partial class InstallerWindow : Window
{
    private readonly DispatcherTimer _blobTimer;
    private double _blobT;
    private string _targetDirectory = "";

    public InstallerWindow() : this(Array.Empty<string>()) { }

    public InstallerWindow(string[] args)
    {
        InitializeComponent();

        UserModeText.Text = PlatformInstall.UserModeText;
        AdminModeTitle.Text = PlatformInstall.AdminModeTitle;
        AdminModeText.Text = PlatformInstall.AdminModeText;
        CheckStartMenuShortcut.Content = PlatformInstall.StartMenuLabel;

        _blobTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _blobTimer.Tick += (_, _) => StepBlobs();
        _blobTimer.Start();

        // The Windows "all users" choice restarts the installer elevated; it comes back here already past the agreements.
        if (args.Contains("--elevated") && PlatformInstall.IsElevated)
        {
            RadioInstallAdmin.IsChecked = true;
            ShowStep(StepPath);
            FillPathStep();
        }
    }

    private void StepBlobs()
    {
        _blobT += 0.015;
        Canvas.SetLeft(Blob1, -100 + Math.Sin(_blobT * 0.7) * 400 + Math.Cos(_blobT * 0.4) * 200);
        Canvas.SetTop(Blob1, -100 + Math.Cos(_blobT * 0.6) * 300 + Math.Sin(_blobT * 0.3) * 150);
        Canvas.SetLeft(Blob2, 400 + Math.Sin(_blobT * 0.5 + 2) * 250);
        Canvas.SetTop(Blob2, 100 + Math.Cos(_blobT * 0.8 + 1) * 200);
        Canvas.SetLeft(Blob3, 100 + Math.Cos(_blobT * 0.6 + 4) * 300);
        Canvas.SetTop(Blob3, 200 + Math.Sin(_blobT * 0.7 + 3) * 250);
    }

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();

    // ── Wizard navigation ───────────────────────────────────────────────────────

    private void ShowStep(Control step)
    {
        foreach (var s in new Control[] { StepLicense, StepEULA, StepMode, StepPath, StepProgress, StepFinished })
            s.IsVisible = ReferenceEquals(s, step);
    }

    private void CheckLicense_Changed(object? sender, RoutedEventArgs e) => BtnLicenseNext.IsEnabled = CheckLicense.IsChecked == true;
    private void CheckEULA_Changed(object? sender, RoutedEventArgs e) => BtnEULANext.IsEnabled = CheckEULA.IsChecked == true;

    private void BtnLicenseNext_Click(object? sender, RoutedEventArgs e) => ShowStep(StepEULA);
    private void BtnEULABack_Click(object? sender, RoutedEventArgs e) => ShowStep(StepLicense);
    private void BtnEULANext_Click(object? sender, RoutedEventArgs e) => ShowStep(StepMode);
    private void BtnModeBack_Click(object? sender, RoutedEventArgs e) => ShowStep(StepEULA);
    private void BtnPathBack_Click(object? sender, RoutedEventArgs e) => ShowStep(StepMode);

    private void BtnModeNext_Click(object? sender, RoutedEventArgs e)
    {
        // Windows can raise its own UAC prompt; elsewhere the user has to start the installer with sudo.
        if (RadioInstallAdmin.IsChecked == true && !PlatformInstall.IsElevated && PlatformInstall.IsWindows)
        {
            if (PlatformInstall.RelaunchElevated()) Close();
            return;
        }
        ShowStep(StepPath);
        FillPathStep();
    }

    private void FillPathStep()
    {
        bool admin = RadioInstallAdmin.IsChecked == true;
        PathTextBox.Text = admin ? PlatformInstall.AllUsersDir : PlatformInstall.UserDir;
        PathWarningText.Text = admin ? PlatformInstall.AdminWarning : "~300 MB disk space required.";
    }

    private async void BrowseButton_Click(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Select Installation Folder", AllowMultiple = false });
        var picked = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(picked)) PathTextBox.Text = Path.Combine(picked, "HIDE");
    }

    private async void InstallButton_Click(object? sender, RoutedEventArgs e)
    {
        _targetDirectory = (PathTextBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(_targetDirectory)) return;

        bool desktop = CheckDesktopShortcut.IsChecked == true;
        bool startMenu = CheckStartMenuShortcut.IsChecked == true;

        bool clean = CheckCleanInstall.IsChecked == true;

        ShowStep(StepProgress);
        if (clean) { string dir = _targetDirectory; await Task.Run(() => PlatformInstall.RemoveUserData(dir)); }
        bool success = await ExtractPayloadAsync(_targetDirectory);

        if (!success) { ShowStep(StepPath); return; }

        PlatformInstall.CreateShortcuts(_targetDirectory, desktop, startMenu);
        PlatformInstall.RegisterInAddRemovePrograms(_targetDirectory, RadioInstallAdmin.IsChecked == true);
        string place = PlatformInstall.IsWindows ? "Start Menu" : PlatformInstall.IsMac ? "Launchpad" : "Applications Menu";
        FinishedShortcutText.Text =
            desktop && startMenu ? $"Desktop and {place} shortcuts created."
            : desktop ? "A Desktop shortcut has been created."
            : startMenu ? $"A {place} shortcut has been created."
            : "Installation completed successfully.";
        ShowStep(StepFinished);
    }

    // ── Extraction ──────────────────────────────────────────────────────────────

    private async Task<bool> ExtractPayloadAsync(string targetPath)
    {
        string? error = null, title = "Installation Error";
        bool success = false;
        await Task.Run(() =>
        {
            try
            {
                using Stream stream = Payload.Open();
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
                int total = Math.Max(1, archive.Entries.Count), current = 0, lastPct = -1;

                Directory.CreateDirectory(targetPath);
                string root = Path.GetFullPath(targetPath);
                if (!root.EndsWith(Path.DirectorySeparatorChar)) root += Path.DirectorySeparatorChar;

                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    string dest = Path.GetFullPath(Path.Combine(targetPath, entry.FullName));
                    if (!dest.StartsWith(root, StringComparison.Ordinal)) continue;   // zip-slip guard

                    if (string.IsNullOrEmpty(entry.Name)) Directory.CreateDirectory(dest);
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        entry.ExtractToFile(dest, true);
                        PlatformInstall.ApplyUnixMode(dest, entry.ExternalAttributes);
                    }

                    current++;
                    int pct = (int)((double)current / total * 100);
                    if (pct != lastPct)
                    {
                        lastPct = pct;
                        string name = entry.Name;
                        Dispatcher.UIThread.Post(() =>
                        {
                            InstallProgressBar.Value = pct;
                            InstallStatusText.Text = "Extracting: " + name;
                            InstallPercentageText.Text = pct + "%";
                        });
                    }
                }
                // A payload without the launcher would "install" fine and leave broken shortcuts behind, so fail loudly instead.
                if (!File.Exists(Path.Combine(targetPath, PlatformInstall.ExeName)))
                    throw new Exception("Error: The installation payload does not contain " + PlatformInstall.ExeName + ". Rebuild the installer with a complete HIDE build.");
                PlatformInstall.MakeLauncherExecutable(targetPath);
                success = true;
            }
            catch (UnauthorizedAccessException)
            {
                title = "Permission Denied";
                error = PlatformInstall.IsWindows
                    ? "Installation failed! The installer requires Administrator permissions to write to the chosen directory. Please select another location or choose \"Install for all users\"."
                    : "Installation failed! The installer cannot write to the chosen directory. Pick a folder you own, or start the installer with sudo for a system-wide install.";
            }
            catch (Exception ex) { error = ex.Message; }
        });

        if (error != null) await ShowMessageAsync(title!, error);
        return success;
    }

    private void LaunchButton_Click(object? sender, RoutedEventArgs e)
    {
        try { PlatformInstall.Launch(_targetDirectory); } catch { }
        Close();
    }

    // ── Message box ─────────────────────────────────────────────────────────────

    private async Task ShowMessageAsync(string title, string message)
    {
        var dlg = new Window
        {
            Title = title, Width = 460, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = new SolidColorBrush(Color.Parse("#1B1B1F")),
            Topmost = true,
        };
        var ok = new Button { Content = "OK", Classes = { "yellow" }, HorizontalAlignment = HorizontalAlignment.Right };
        ok.Click += (_, _) => dlg.Close();
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(24), Spacing = 20,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.Parse("#F0F0F5")), FontSize = 14 },
                ok,
            },
        };
        await dlg.ShowDialog(this);
    }
}
