using System;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using HIDE.Dualarity.Model;
using HIDE.Models;
using HIDE.ViewModels;

namespace HIDE.Views;

/// <summary>
/// Dualarity Check as a centre editor tab (ported from IDEWindow.Sidebar.DualarityPanel). A flag on <see cref="TabDocument"/>
/// marks the tab; its view is created lazily and shown in DualarityTabContainer while the native editor is hidden.
/// </summary>
public partial class IDEWindow
{
    private DualarityPanelView? _dualarityView;
    private DualarityPanelViewModel? _dualarityVm;

    private void InitDualarity()
    {
        DualarityBtn.Click += (_, _) => ToggleDualarityTab();
        RightSidebarPart.VoltrixDualarityBtn.Click += (_, _) => ToggleDualarityTab();
    }

    private TabDocument? FindDualarityTab() => OpenDocuments.FirstOrDefault(d => d.IsDualarityTab);

    private void OpenDualarityTab()
    {
        var doc = FindDualarityTab();
        if (doc == null)
        {
            doc = new TabDocument { Name = "Dualarity Check", FilePath = "", IsDualarityTab = true };
            OpenDocuments.Add(doc);
        }
        ActivateDocument(doc);
        SeedDualarityMainDocument();
    }

    private void ToggleDualarityTab()
    {
        var doc = FindDualarityTab();
        if (doc != null && ReferenceEquals(doc, _activeDoc)) _ = CloseDocumentAsync(doc);
        else OpenDualarityTab();
    }

    /// <summary>Called by ActivateDocument for a Dualarity tab: builds the view on first use and shows it.</summary>
    private void ShowDualarityView()
    {
        if (_dualarityView == null)
        {
            _dualarityVm = new DualarityPanelViewModel(OpenDualarityMatch);
            _dualarityView = new DualarityPanelView();
            _dualarityView.Initialize(_dualarityVm);
            EditorWorkspacePart.DualarityTabContainer.Children.Add(_dualarityView);
        }
    }

    private void OpenDualarityMatch(string path, DocumentLocation location)
    {
        // Opening the reference file switches away from the Dualarity tab; the tab stays open for coming back.
        OpenAtLocation(path, location);
        StatusText.Text = $"Opened {Path.GetFileName(path)} at {location}";
    }

    private void SeedDualarityMainDocument()
    {
        if (_dualarityVm == null || !string.IsNullOrEmpty(_dualarityVm.MainDocumentPath)) return;
        var path = OpenDocuments.Where(d => !d.IsDualarityTab && !string.IsNullOrEmpty(d.FilePath)).LastOrDefault()?.FilePath;
        var ext = path == null ? "" : Path.GetExtension(path).ToLowerInvariant();
        if (path != null && ext is ".pdf" or ".docx" or ".txt" or ".md") _dualarityVm.MainDocumentPath = path;
    }
}
