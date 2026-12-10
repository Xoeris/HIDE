using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using HIDE.Services.ResourcesExplorer;

namespace HIDE.Views;

/// <summary>
/// Resource Explorer notification (ported from the WPF build): once a minute HIDE checks system memory and, at 90% or more, shows a toast
/// naming the biggest process outside HIDE, with Dismiss Today, Optimize (ends that process after asking), Details and Settings.
/// A shown toast is rate-limited to once every ten minutes, and "Dismiss Today" silences it until tomorrow.
/// </summary>
public partial class IDEWindow
{
    private DispatcherTimer? _resourceMonitorTimer;
    private DateTime _lastToastShown = DateTime.MinValue;
    private readonly TimeSpan _toastRateLimit = TimeSpan.FromMinutes(10);
    private static readonly double ToastThreshold = double.TryParse(Environment.GetEnvironmentVariable("HIDE_TOAST_THRESHOLD"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : 90.0;   // env override is for testing

    private void InitResourceMonitor()
    {
        var p = EditorPopupsPart;
        p.ResourceToastCloseBtn.Click += (_, _) => HideResourceToast();
        p.ResourceToastDismissBtn.Click += (_, _) => { ResourceToastState.MarkDismissToday(); HideResourceToast(); StatusText.Text = "Resource toast dismissed for today."; };
        p.ResourceToastDetailsBtn.Click += (_, _) => { HideResourceToast(); OpenResourcesExplorer("Overview"); };
        p.ResourceToastSettingsBtn.Click += (_, _) => { HideResourceToast(); OpenSettings("General"); };
        p.ResourceToastOptimizeBtn.Click += async (_, _) => { HideResourceToast(); await OptimizeTopProcessAsync(); };

        _resourceMonitorTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _resourceMonitorTimer.Tick += async (_, _) => await CheckResourceToastAsync();
        _resourceMonitorTimer.Start();
        DispatcherTimer.RunOnce(async () => await CheckResourceToastAsync(), TimeSpan.FromSeconds(10));   // first check shortly after start
    }

    private async Task CheckResourceToastAsync()
    {
        try
        {
            if (ResourceToastState.ShouldSuppressToday() || ResourceToastState.ShouldRateLimit(_toastRateLimit)) return;
            if (DateTime.UtcNow - _lastToastShown < _toastRateLimit) return;

            var metrics = await Task.Run(() => SystemMetricsService.CollectOnce());
            if (metrics.SystemMemoryPercent < ToastThreshold) return;

            var procs = await Task.Run(() => SystemMetricsService.GetProcessMetrics());
            var top = procs.Where(x => x.Category == "Non-HIDE").OrderByDescending(x => x.PhysicalMemoryBytes).FirstOrDefault()
                      ?? procs.OrderByDescending(x => x.PhysicalMemoryBytes).FirstOrDefault();
            string msg = top != null
                ? $"System Memory {metrics.SystemMemoryPercent:F0}%. Non-HIDE process '{top.Name}' is consuming {FormatBytesForToast(top.PhysicalMemoryBytes)} memory."
                : $"System Memory {metrics.SystemMemoryPercent:F0}%. High memory pressure detected.";

            ShowResourceToast(msg);
            ResourceToastState.MarkShown();
            _lastToastShown = DateTime.UtcNow;
        }
        catch { }
    }

    private static string FormatBytesForToast(long b) =>
        b < 1024 ? $"{b} B" : b < 1024 * 1024 ? $"{b / 1024.0:F1} KB" : b < 1024L * 1024 * 1024 ? $"{b / (1024.0 * 1024):F1} MB" : $"{b / (1024.0 * 1024 * 1024):F1} GB";

    private void ShowResourceToast(string message)
    {
        EditorPopupsPart.ResourceToastMessage.Text = message;
        EditorPopupsPart.ResourceToastGrid.IsVisible = true;
    }

    private void HideResourceToast() => EditorPopupsPart.ResourceToastGrid.IsVisible = false;

    /// <summary>One-click optimization: the biggest non-HIDE process is ended, but only after the user confirms it by name.</summary>
    private async Task OptimizeTopProcessAsync()
    {
        var top = await Task.Run(() => SystemMetricsService.GetProcessMetrics().Where(x => x.Category == "Non-HIDE").OrderByDescending(x => x.PhysicalMemoryBytes).FirstOrDefault());
        if (top == null) { StatusText.Text = "Nothing to optimize."; return; }
        if (!await ConfirmAsync($"Optimize will terminate:\n\n{top.Name} (PID {top.Pid}, {FormatBytesForToast(top.PhysicalMemoryBytes)})\n\nProceed?", "One-Click Optimization", "Terminate")) return;
        try { Process.GetProcessById(top.Pid).Kill(); StatusText.Text = $"Terminated {top.Name} ({top.Pid})"; }
        catch (Exception ex) { StatusText.Text = "Could not terminate: " + ex.Message; }
    }
}
