using Avalonia.Media;

namespace HIDE.Models;

public class GitChangeItem
{
    public string FilePath { get; set; } = "";
    public string FullPath { get; set; } = "";
    public string StatusLetter { get; set; } = "";
    public IBrush StatusBrush { get; set; } = HIDE.Services.Theme.Brush("#808080");
    public bool IsStaged { get; set; }
    public bool IsHeader { get; set; }
    public bool IsPlaceholder { get; set; }
    public bool IsFile => !IsHeader && !IsPlaceholder && !string.IsNullOrEmpty(FullPath);
    public string StatusDescription { get; set; } = "";
}

public class SearchResultItem
{
    public string FileName { get; set; } = "";
    public string LineText { get; set; } = "";
    public string LocationText { get; set; } = "";
    public string FilePath { get; set; } = "";
    public int LineNumber { get; set; }
    /// <summary>Where the match sits on its line (0-based) and how long it is.</summary>
    public int Column { get; set; }
    public int MatchLength { get; set; }
    /// <summary>Shows the per-result Replace button (only while the replace box is open).</summary>
    public bool CanReplace { get; set; }
}

public class LocalHistoryItem
{
    public string DisplayTime { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string HistoryFilePath { get; set; } = "";
}

public class ProblemItem
{
    public string Text { get; set; } = "";
    public string Location { get; set; } = "";
    public string Glyph { get; set; } = "";
    public IBrush Brush { get; set; } = HIDE.Services.Theme.Brush("#808080");
    public string FilePath { get; set; } = "";
    public int Line { get; set; }
    public int Character { get; set; }
}

public class AttachmentChip
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public bool IsFolder { get; set; }
    public bool IsImage { get; set; }

    public static AttachmentChip From(string path)
    {
        bool folder = System.IO.Directory.Exists(path);
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        return new AttachmentChip
        {
            Name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/')),
            Path = path,
            IsFolder = folder,
            IsImage = ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".mp4" or ".mov" or ".webm",
        };
    }
}