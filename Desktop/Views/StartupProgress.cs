using System;
using Avalonia.Threading;

namespace HIDE.Views;

/// <summary>
/// Startup progress. The IDE window is built on the UI thread, which would freeze the splash for the whole load; instead the
/// constructor reports each stage here, the splash shows it, and the dispatcher is pumped so the splash really repaints and animates.
/// </summary>
public static class StartupProgress
{
    /// <summary>Set by the splash: (what is loading, 0..1).</summary>
    public static Action<string, double>? Sink { get; set; }

    public static void Report(string label, double fraction)
    {
        Sink?.Invoke(label, Math.Clamp(fraction, 0, 1));
        // Let the splash's timer tick and its frame be composed before the next (blocking) stage starts.
        Dispatcher.UIThread.RunJobs();
    }
}
