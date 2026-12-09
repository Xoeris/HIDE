using System.IO;
using Avalonia.Media;

namespace HIDE.Models;

/// <summary>Icon geometry + per-extension colour mapping (Seti-like). Ported from the WPF ExplorerIcons.</summary>
public static class ExplorerIcons
{
    public static readonly Geometry Folder = Geometry.Parse("M10,4H4C2.89,4 2,4.89 2,6V18A2,2 0 0,0 4,20H20A2,2 0 0,0 22,18V8C22,6.89 21.1,6 20,6H12L10,4Z");
    public static readonly Geometry FolderOpen = Geometry.Parse("M19,20H4C2.89,20 2,19.1 2,18V6C2,4.89 2.89,4 4,4H10L12,6H19A2,2 0 0,1 21,8H21L4,8V18L6.14,10H23.21L20.93,18.5C20.7,19.37 19.98,20 19,20Z");
    public static readonly Geometry FileOutline = Geometry.Parse("M13,9V3.5L18.5,9M6,2C4.89,2 4,2.89 4,4V20A2,2 0 0,0 6,22H18A2,2 0 0,0 20,20V8L14,2H6Z");

    public static readonly IBrush FolderBrush = new SolidColorBrush(Color.FromRgb(0xDC, 0xB6, 0x7A));
    private static readonly IBrush CodeBrush = new SolidColorBrush(Color.FromRgb(0x51, 0x9A, 0xBA));
    private static readonly IBrush JsonBrush = new SolidColorBrush(Color.FromRgb(0xCB, 0xCB, 0x41));
    private static readonly IBrush XmlBrush = new SolidColorBrush(Color.FromRgb(0xA0, 0x74, 0xC4));
    private static readonly IBrush TextBrush = new SolidColorBrush(Color.FromRgb(0xC5, 0xC5, 0xC5));
    private static readonly IBrush PyBrush = new SolidColorBrush(Color.FromRgb(0x35, 0x72, 0xA5));
    private static readonly IBrush BinaryBrush = new SolidColorBrush(Color.FromRgb(0xA1, 0xA1, 0xA1));
    private static readonly IBrush SolutionBrush = new SolidColorBrush(Color.FromRgb(0x9E, 0x9E, 0x9E));
    private static readonly IBrush WebBrush = new SolidColorBrush(Color.FromRgb(0xE3, 0x79, 0x33));
    private static readonly IBrush ScriptBrush = new SolidColorBrush(Color.FromRgb(0x89, 0xD1, 0x85));
    private static readonly IBrush GitBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0x73, 0x4A));
    private static readonly IBrush ArchiveBrush = new SolidColorBrush(Color.FromRgb(0xC0, 0x95, 0x53));
    private static readonly IBrush ImageBrush = new SolidColorBrush(Color.FromRgb(0xA0, 0x74, 0xC4));

    public static IBrush GetFileBrush(string fileName)
    {
        switch (Path.GetExtension(fileName).ToLowerInvariant())
        {
            case ".cs": case ".java": case ".ts": case ".tsx": case ".js": case ".jsx":
            case ".c": case ".cpp": case ".h": case ".hpp": case ".rs": case ".go": case ".php": case ".rb":
                return CodeBrush;
            case ".json": case ".yml": case ".yaml": case ".toml":
                return JsonBrush;
            case ".xml": case ".xaml": case ".config": case ".plist": case ".axaml":
                return XmlBrush;
            case ".py":
                return PyBrush;
            case ".exe": case ".dll": case ".so": case ".bin": case ".dat": case ".pdb":
                return BinaryBrush;
            case ".sln": case ".csproj": case ".vbproj": case ".props": case ".targets": case ".gradle":
                return SolutionBrush;
            case ".html": case ".htm": case ".css": case ".scss": case ".less":
                return WebBrush;
            case ".bat": case ".cmd": case ".ps1": case ".psm1": case ".sh":
                return ScriptBrush;
            case ".gitignore": case ".gitattributes": case ".gitmodules":
                return GitBrush;
            case ".zip": case ".rar": case ".7z": case ".tar": case ".gz":
                return ArchiveBrush;
            case ".png": case ".jpg": case ".jpeg": case ".gif": case ".ico": case ".bmp": case ".svg":
                return ImageBrush;
            default:
                return TextBrush;
        }
    }
}
