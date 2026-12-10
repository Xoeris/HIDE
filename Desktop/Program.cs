using Avalonia;
using System;

namespace HIDE;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    private static bool _isLite;

    [STAThread]
    public static void Main(string[] args)
    {
        _isLite = Array.Exists(args, a => a.Equals("--lite", StringComparison.OrdinalIgnoreCase));
        HIDE.Services.SettingsService.MigrateLegacyAppDataDir();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }


    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // ARM Linux boards (set-top boxes, SBCs) have Mali-class GPUs that speak OpenGL ES through EGL; GLX is often
            // missing or software-only there. Try EGL first, keep GLX, and fall back to CPU rendering rather than failing.
            .With(new X11PlatformOptions
            {
                WmClass = _isLite ? "HIDE-Lite" : "HIDE",
                RenderingMode = OperatingSystem.IsLinux() && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture is
                        System.Runtime.InteropServices.Architecture.Arm64 or System.Runtime.InteropServices.Architecture.Arm
                    ? new[] { X11RenderingMode.Egl, X11RenderingMode.Glx, X11RenderingMode.Software }
                    : new[] { X11RenderingMode.Glx, X11RenderingMode.Egl, X11RenderingMode.Software },
            })
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
