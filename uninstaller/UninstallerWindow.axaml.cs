using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace HIDE.Uninstaller;

public partial class UninstallerWindow : Window
{
    private readonly DispatcherTimer _blobTimer;
    private double _blobT;
    private readonly string _installDir;

    public UninstallerWindow()
    {
        InitializeComponent();

        // uninstall.exe ships next to HIDE.exe inside the install folder - that folder is what gets removed.
        _installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        InstallDirText.Text = _installDir;
        ConfirmSubtitle.Text = $"This removes HIDE from {_installDir}. Your projects and files elsewhere are not touched.";

        if (PlatformUninstall.NeedsElevationFor(_installDir))
        {
            ElevationWarning.Text = PlatformUninstall.RelaunchElevatedNote;
            ElevationWarning.IsVisible = true;
            BtnUninstall.Content = PlatformUninstall.IsWindows ? "Uninstall (Admin)" : "Uninstall (root)";
        }

        _blobTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _blobTimer.Tick += (_, _) => StepBlobs();
        _blobTimer.Start();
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

    private async void BtnUninstall_Click(object? sender, RoutedEventArgs e)
    {
        if (PlatformUninstall.NeedsElevationFor(_installDir))
        {
            if (PlatformUninstall.RelaunchElevated()) Close();
            return;
        }

        bool deleteData = CheckDeleteData.IsChecked == true;
        ShowStep(StepProgress);

        await Task.Run(() =>
        {
            Post("Closing HIDE, if it is running...");
            TryCloseRunningHide();

            Post("Removing shortcuts...");
            PlatformUninstall.RemoveShortcuts(_installDir);
            PlatformUninstall.RemoveFromAddRemovePrograms();

            if (deleteData)
            {
                Post("Removing settings, chats and models...");
                foreach (var dir in new[] { PlatformUninstall.UserDataDir, PlatformUninstall.LegacyUserDataDir })
                    try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
            }

            Post("Removing program files...");
        });

        FinishedNoteText.Text = deleteData
            ? "The program files, shortcuts and your HIDE settings have been removed."
            : "The program files and shortcuts have been removed. Your settings, chats and imported models were kept" +
              (OperatingSystem.IsWindows() ? $" in {PlatformUninstall.UserDataDir}." : $" at {PlatformUninstall.UserDataDir}.");
        ShowStep(StepFinished);

        // The install folder (this .exe included) is deleted by a detached helper after this window closes and the process exits.
        PlatformUninstall.ScheduleSelfDelete(_installDir);
    }

    private void Post(string status) => Dispatcher.UIThread.Post(() => ProgressStatusText.Text = status);

    private static void TryCloseRunningHide()
    {
        try
        {
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("HIDE").Concat(System.Diagnostics.Process.GetProcessesByName("HIDE")))
            {
                try { p.CloseMainWindow(); if (!p.WaitForExit(3000)) p.Kill(); } catch { }
            }
        }
        catch { }
    }

    private void ShowStep(Control step)
    {
        foreach (var s in new Control[] { StepConfirm, StepProgress, StepFinished })
            s.IsVisible = ReferenceEquals(s, step);
    }
}
