using System;
using Avalonia.Controls;
using Avalonia.Media;

namespace HIDE.Extensibility;

public enum SidebarSide { Left, Right }

/// <summary>
/// Entry point of an extension assembly. HIDE creates one instance per implementing type in the extension's DLLs
/// (public parameterless constructor required).
/// </summary>
public interface IHIDEExtension
{
    string Name { get; }
    string Description { get; }
    string Version { get; }
    void Activate(IExtensionContext context);
    void Deactivate();
}

/// <summary>What an extension may do to the IDE. Deliberately narrow: no window or control tree is exposed.</summary>
public interface IExtensionHost
{
    string? WorkspacePath { get; }
    string? ActiveFilePath { get; }
    string? GetActiveText();
    void OpenFile(string path);
    void ShowStatus(string message);
    /// <summary>Runs a command by its palette title (built-in or contributed).</summary>
    void RunCommand(string title);
}

public interface IExtensionContext
{
    IExtensionHost Host { get; }
    string ExtensionDirectory { get; }
    ExtensionManifest? Manifest { get; }
    void RegisterSidebarPanel(ISidebarPanelContribution contribution);
    void UnregisterSidebarPanel(string panelId);
    /// <summary>Adds an entry to the command palette. Removed automatically when the extension is unloaded.</summary>
    void RegisterCommand(string title, string category, Action run);
}

public interface ISidebarPanelContribution
{
    string Id { get; }
    string DisplayName { get; }
    /// <summary>Activity-bar icon (bitmap); null shows a generic icon.</summary>
    IImage? Icon { get; }
    SidebarSide Side { get; }
    /// <summary>Built lazily on first activation, on the UI thread.</summary>
    Control CreatePanelContent();
}

public sealed class SidebarPanelContribution : ISidebarPanelContribution
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public IImage? Icon { get; set; }
    public SidebarSide Side { get; set; } = SidebarSide.Left;
    public Func<Control>? ContentFactory { get; set; }
    public Control CreatePanelContent() => ContentFactory?.Invoke() ?? new Border();
}
