using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace HIDE.Views;

public partial class IDEWindow : Window
{
    public IDEWindow()
    {
        StartupProgress.Report("Building the interface…", 0.02);
        InitializeComponent();
        Xoeris.Shared.ManualDpiScale.ApplySaved(this);
        StartupProgress.Report("Setting up sidebars…", 0.079);
        InitSidebar();
        StartupProgress.Report("Loading images…", 0.108);
        InitImages();
        StartupProgress.Report("Preparing workspace…", 0.137);
        InitWorkspace();
        StartupProgress.Report("Preparing editors…", 0.166);
        InitDocuments();
        StartupProgress.Report("Preparing the explorer…", 0.195);
        InitExplorerOps();
        StartupProgress.Report("Connecting source control…", 0.224);
        if (!IsLite) InitGit();
        StartupProgress.Report("Preparing search…", 0.253);
        InitSearch();
        StartupProgress.Report("Preparing the terminal…", 0.282);
        InitTerminal();
        StartupProgress.Report("Registering commands…", 0.311);
        InitCommands();
        InitTray();
        StartupProgress.Report("Loading editor actions…", 0.340);
        InitEditorActions();
        StartupProgress.Report("Loading file tools…", 0.369);
        InitFiles();
        StartupProgress.Report("Loading macros…", 0.398);
        InitMacros();
        StartupProgress.Report("Loading refactoring…", 0.427);
        InitRefactor();
        StartupProgress.Report("Loading code tools…", 0.456);
        InitCodeTools();
        StartupProgress.Report("Loading workspaces…", 0.485);
        InitWorkspaces();
        InitMouseExtras();
        if (!IsLite) InitAurevia();
        InitBlobAnimation();
        StartupProgress.Report("Restoring panels…", 0.515);
        InitPanelDock();
        StartupProgress.Report("Preparing find…", 0.544);
        InitFind();
        StartupProgress.Report("Starting language services…", 0.573);
        if (!IsLite) InitLsp();
        StartupProgress.Report("Starting Assistant…", 0.602);
        if (!IsLite) InitAI();
        StartupProgress.Report("Loading conversations…", 0.631);
        if (!IsLite) InitAiChat();
        StartupProgress.Report("Loading extensions…", 0.660);
        if (!IsLite) InitExtensions();
        StartupProgress.Report("Preparing Dualarity…", 0.689);
        if (!IsLite) InitDualarity();
        if (!IsLite) InitRealTimePreview();
        if (!IsLite) InitResourceMonitor();
        StartupProgress.Report("Loading settings…", 0.718);
        InitSettings();
        SettingsView.AccountAction = SignInOrOutAsync;
        SettingsView.ActionRunner = RunSettingsActionAsync;
        SettingsView.ListModelsAction = () => { _modelRegistry?.ScanLocalModels(); return _modelRegistry?.ListModels() ?? new List<HIDE.AI.ModelManager.ModelMetadata>(); };
        SettingsView.RemoveModelAction = id => { _modelRegistry?.RemoveModel(id); HIDE.Services.ModelLoadStatusService.Clear(id); RefreshModelList(); SettingsView.NotifyModelsChanged(); };
        SettingsView.ImportModelsAction = () => _ = ImportModelsAsync();
        InitAccount();
        StartupProgress.Report("Preparing the index…", 0.747);
        if (!IsLite) InitIndexing();
        StartupProgress.Report("Preparing the minimap…", 0.776);
        InitMinimap();
        StartupProgress.Report("Loading language actions…", 0.805);
        InitLspActions();
        StartupProgress.Report("Connecting MCP servers…", 0.834);
        if (!IsLite) InitMcp();
        StartupProgress.Report("Loading key bindings…", 0.863);
        InitKeymap();
        StartupProgress.Report("Laying out panels…", 0.892);
        InitSidebarLayout();
        StartupProgress.Report("Finishing up…", 0.921);
        if (!IsLite) InitVoltrix();
        InitMenuGaps();
        SyncLayoutToggles();
        if (IsLite) ApplyLiteLayout();
        StartupProgress.Report("Ready", 1.0);
        ApplyTearOffStartupArgs();
        InitTabLink();
        Opened += async (_, _) => { SquareCorners(); await OpenStartupArgsAsync(); if (!IsLite) StartInitialTerminal(); };   // after the workspace opens, so the shell starts in it
    }

    private void ApplyTearOffStartupArgs()
    {
        var args = Environment.GetCommandLineArgs();
        bool tornOff = false;
        foreach (var raw in args.Skip(1))
        {
            if (raw == "--torn-off") { tornOff = true; continue; }
            if (raw == "--carry") continue;   // older HIDE versions passed this; the drop now happens on release
            if (raw.StartsWith("--pos=", StringComparison.Ordinal))
            {
                var parts = raw["--pos=".Length..].Split(',');
                if (parts.Length == 2 && int.TryParse(parts[0], out int x) && int.TryParse(parts[1], out int y))
                {
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Position = new PixelPoint(Math.Max(0, x), Math.Max(0, y));
                }
            }
        }
        if (!tornOff) return;
        // The Voltrix compositor performs the GPU morph from the floating tab release point (voltrix-morph-spawn).
    }

    /// <summary>The bundled logos are decoded at display size (see ImageAssets) instead of being drawn from their huge originals.</summary>
    private void InitImages()
    {
        EditorWorkspacePart.WelcomeLogo.Source = ImageAssets.WelcomeLogo();
        var r = RightSidebarPart;
        r.SelectedIcon.Source = ImageAssets.EffortIcon(max: true);
        r.MaxEffortIcon.Source = ImageAssets.EffortIcon(max: true);
        r.ProEffortIcon.Source = ImageAssets.EffortIcon(max: false);
        r.AssistantEmptyLogo.Source = ImageAssets.AssistantEmptyLogo();
    }

    private void SquareCorners() => WindowFrame.Square(this);
}
