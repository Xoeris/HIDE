using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using HIDE.Models;
using HIDE.Views.Viewers;

namespace HIDE.Views;

/// <summary>Inline viewer tabs for PDF, DOCX, images, video and archives (ported from IDEWindow.EditorTabs.ContentHosts). Each tab owns one viewer, created on first show.</summary>
public partial class IDEWindow
{
    private readonly Dictionary<TabDocument, Control> _viewers = new();

    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".ico", ".tif", ".tiff" };
    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".m4v", ".flv", ".mpg", ".mpeg" };
    private static readonly HashSet<string> ArchiveExts = new(StringComparer.OrdinalIgnoreCase) { ".zip", ".jar", ".apk", ".iso" };

    /// <summary>"pdf", "docx", "image", "video", "archive" or null when the file belongs in the text editor.</summary>
    private static string? ViewerKindFor(string path)
    {
        var ext = Path.GetExtension(path);
        if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return "pdf";
        if (ext.Equals(".docx", StringComparison.OrdinalIgnoreCase)) return "docx";
        if (ImageExts.Contains(ext)) return "image";
        if (VideoExts.Contains(ext)) return "video";
        if (ArchiveExts.Contains(ext)) return "archive";
        return null;
    }

    private void OpenViewerTab(string path)
    {
        var name = Path.GetFileName(path);
        var doc = new TabDocument
        {
            Name = name, FilePath = path, ViewerKind = ViewerKindFor(path),
            IconGeometry = ExplorerIcons.FileOutline, IconBrush = ExplorerIcons.GetFileBrush(name),
        };
        OpenDocuments.Add(doc);
        ActivateDocument(doc);
    }

    /// <summary>Shows this tab's viewer in ViewerHostContainer, creating it the first time.</summary>
    private void ShowViewer(TabDocument doc)
    {
        var host = EditorWorkspacePart.ViewerHostContainer;
        if (!_viewers.TryGetValue(doc, out var view))
        {
            view = doc.ViewerKind switch
            {
                "pdf" => new PdfViewerView(doc.FilePath),
                "docx" => CreateDocxView(doc),
                "image" => new ImageViewerView(doc.FilePath),
                "video" => new VideoViewerView(doc.FilePath),
                "browser" => CreateBrowserView(doc),
                _ => new ArchiveViewerView(doc.FilePath, f => OpenDocument(f, preview: false)),
            };
            _viewers[doc] = view;
        }
        PauseVideos(except: view);
        // Viewers stay in the host and are shown one at a time, so a tab keeps its state (a page's scroll position, a video's place)
        // when you switch away and back.
        if (!host.Children.Contains(view)) host.Children.Add(view);
        foreach (var child in host.Children) child.IsVisible = ReferenceEquals(child, view);
    }

    private void DisposeViewer(TabDocument doc)
    {
        OnRealTimePreviewClosed(doc);
        if (!_viewers.Remove(doc, out var view)) return;
        EditorWorkspacePart.ViewerHostContainer.Children.Remove(view);
        (view as IDisposable)?.Dispose();
    }

    private void PauseVideos(Control? except = null)
    {
        foreach (var v in _viewers.Values.OfType<VideoViewerView>())
            if (!ReferenceEquals(v, except)) v.Pause();
    }

    // A video is a native child window, so overlays (palette, settings, chat history) must hide it just like the code editor.
    private int _videoHidden;
    private void HideVideoSurface()
    {
        if (_activeDoc?.ViewerKind is "video" or "browser" && EditorWorkspacePart.ViewerHostContainer.IsVisible)
        {
            EditorWorkspacePart.ViewerHostContainer.IsVisible = false;
            _videoHidden++;
            PauseVideos();
        }
    }

    private void ShowVideoSurface()
    {
        if (_videoHidden == 0) return;
        _videoHidden = 0;
        if (_activeDoc?.ViewerKind is "video" or "browser") EditorWorkspacePart.ViewerHostContainer.IsVisible = true;
    }

    /// <summary>Opens a file and, for the inline viewers, moves to the page / paragraph a Dualarity match points at.</summary>
    private void OpenAtLocation(string path, HIDE.Dualarity.Model.DocumentLocation location)
    {
        OpenDocument(path, preview: false);
        if (_activeDoc == null || !_viewers.TryGetValue(_activeDoc, out var view)) return;
        switch (view)
        {
            case PdfViewerView pdf when location.PageNumber.HasValue: pdf.GoToPage(location.PageNumber.Value); break;
            case DocxViewerView docx when location.ParagraphIndex.HasValue: docx.GoToParagraph(location.ParagraphIndex.Value); break;
        }
    }
}

public partial class IDEWindow
{
    private TabDocument NewBrowserDoc(string urlOrQuery, bool incognito) => new()
    {
        Name = incognito ? "Incognito Tab" : "New Tab", FilePath = "", ViewerKind = "browser", Url = BrowserViewerView.Normalize(urlOrQuery), IsIncognito = incognito,
        IconGeometry = incognito ? IncognitoGlyph : ExplorerIcons.FileOutline,
        IconBrush = incognito ? new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#BB86FC")) : ExplorerIcons.GetFileBrush("page.html"),
    };

    /// <summary>Opens an address (or a search) in a new in-app browser tab.</summary>
    private void OpenBrowserTab(string urlOrQuery, bool incognito = false)
    {
        var doc = NewBrowserDoc(urlOrQuery, incognito);
        OpenDocuments.Add(doc);
        ActivateDocument(doc);
    }

    private Control CreateBrowserView(TabDocument doc)
    {
        var view = new BrowserViewerView(doc.Url ?? BrowserViewerView.Homepage, doc.IsIncognito, allowLocal: ReferenceEquals(doc, _realTimePreviewDoc));
        view.TitleChanged += title => { if (ReferenceEquals(doc, _realTimePreviewDoc)) return; var t = title.Length > 40 ? title[..40] + "…" : title; doc.Name = doc.IsIncognito ? t : t; };
        return view;
    }

    private async System.Threading.Tasks.Task OpenBrowserPromptAsync()
    {
        string? input = await PromptAsync("Open in Browser", "Address or search:", "");
        if (!string.IsNullOrWhiteSpace(input)) OpenBrowserTab(input);
    }
}

public partial class IDEWindow
{
    private Control CreateDocxView(TabDocument doc)
    {
        var view = new DocxViewerView(doc.FilePath);
        view.DirtyChanged += dirty => doc.IsDirty = dirty;      // shows the dot on the tab and triggers the save prompt on close
        return view;
    }

    /// <summary>Saves a viewer tab. Only DOCX tabs have anything to save (their edited text); other viewers are read-only here.</summary>
    private bool SaveViewerDoc(TabDocument doc)
    {
        if (doc.ViewerKind == "docx" && _viewers.TryGetValue(doc, out var v) && v is DocxViewerView dv)
        {
            bool ok = dv.SaveNow();
            if (ok) StatusText.Text = "Saved " + doc.Name;
            return ok;
        }
        return true;
    }
}
