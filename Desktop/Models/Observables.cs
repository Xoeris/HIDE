using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace HIDE.Models;

public partial class MarketplaceItem : ObservableObject
{
    [ObservableProperty] private string _displayName = "";
    [ObservableProperty] private string _author = "";
    [ObservableProperty] private string _version = "";
    [ObservableProperty] private string _description = "";
    [ObservableProperty] private string _category = "";
    [ObservableProperty] private string _statusMessage = "";
    [ObservableProperty] private string _actionText = "Install";
    [ObservableProperty] private string? _iconUrl;
    [ObservableProperty] private bool _canInstall = true;
    [ObservableProperty] private bool _isInstalled;
    [ObservableProperty] private bool _isInstalling;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? DownloadUrl { get; set; }
    public string? InstalledVersion { get; set; }
    public long InstallCount { get; set; }
    public string VersionText => "v" + Version;
    partial void OnVersionChanged(string value) => OnPropertyChanged(nameof(VersionText));
}

public partial class TerminalSession : ObservableObject
{
    public int Id { get; set; }
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _shellBadge = "";
    [ObservableProperty] private string _shellType = "";
    [ObservableProperty] private string _output = "";
    public System.Diagnostics.Process? Process { get; set; }
    public System.IO.StreamWriter? Input { get; set; }
    /// <summary>The XCU terminal for a shell session; null for task output (and on Windows), which is plain text.</summary>
    public Avalonia.Controls.Control? View { get; set; }
}

public partial class TabDocument : ObservableObject
{
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _filePath = "";
    [ObservableProperty] private Geometry? _iconGeometry;
    [ObservableProperty] private IBrush _iconBrush = HIDE.Services.Theme.Brush("#808080");
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isDirty;
    [ObservableProperty] private bool _isPinned;
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private bool _isPreview;
    [ObservableProperty] private bool _isIncognito;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasGroup))] private string? _groupName;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(GroupBrush))] private string? _groupColor;
    public bool HasGroup => !string.IsNullOrWhiteSpace(GroupName);
    public IBrush GroupBrush
    {
        get { try { if (!string.IsNullOrWhiteSpace(GroupColor)) return new SolidColorBrush(Color.Parse(GroupColor!)); } catch { } return Brushes.Transparent; }
    }
    public bool IsDualarityTab { get; set; }
    /// <summary>"pdf" or "docx" for tabs shown by an inline viewer instead of the text editor.</summary>
    public string? ViewerKind { get; set; }
    /// <summary>Address of an in-app browser tab (ViewerKind "browser").</summary>
    public string? Url { get; set; }
    public string Content { get; set; } = "";
    public string SavedContent { get; set; } = "";
}
