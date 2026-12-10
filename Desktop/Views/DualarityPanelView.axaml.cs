using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HIDE.Dualarity.Diff;
using HIDE.ViewModels;

namespace HIDE.Views;

public static class DualarityConverters
{
    private static readonly IBrush Low = HIDE.Services.Theme.Brush("#6EC27A");
    private static readonly IBrush Medium = HIDE.Services.Theme.Brush("#E8C45C");
    private static readonly IBrush High = HIDE.Services.Theme.Brush("#E06C6C");
    private static readonly IBrush Equal = HIDE.Services.Theme.Brush("#553E7A46");
    private static readonly IBrush Removed = HIDE.Services.Theme.Brush("#558B3A3A");
    private static readonly IBrush Added = HIDE.Services.Theme.Brush("#552F5A8B");

    public static readonly IValueConverter BandBrush = new FuncValueConverter<ScoreBand, IBrush>(b => b switch
    {
        ScoreBand.High => High, ScoreBand.Medium => Medium, _ => Low,
    });

    public static readonly IValueConverter DiffBrush = new FuncValueConverter<DiffKind, IBrush>(k => k switch
    {
        DiffKind.Equal => Equal, DiffKind.Removed => Removed, DiffKind.Added => Added, _ => Brushes.Transparent,
    });
}

/// <summary>Dualarity Check tool (hosted as a centre editor tab). Compares a document against references and, optionally, the web.</summary>
public partial class DualarityPanelView : UserControl
{
    private static readonly FilePickerFileType Docs = new("Documents") { Patterns = new[] { "*.pdf", "*.docx", "*.txt", "*.md" } };

    public DualarityPanelView() => InitializeComponent();

    private DualarityPanelViewModel? Model => DataContext as DualarityPanelViewModel;

    public void Initialize(DualarityPanelViewModel model)
    {
        DataContext = model;
        model.LoadSettings();
        WebProviderBox.SelectedIndex = model.IsGoogleSelected ? 1 : 0;
        WebProviderBox.SelectionChanged += (_, _) =>
        {
            if (WebProviderBox.SelectedItem is ComboBoxItem { Content: string s }) model.WebProviderName = s;
        };
        model.ExportReportRequested += async (_, _) => await ExportAsync();

        ChooseMainBtn.Click += async (_, _) =>
        {
            var files = await StorageProvider().OpenFilePickerAsync(new FilePickerOpenOptions
            { Title = "Choose the document to check", AllowMultiple = false, FileTypeFilter = new[] { Docs, FilePickerFileTypes.All } });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } p) model.MainDocumentPath = p;
        };
        AddRefsBtn.Click += async (_, _) =>
        {
            var files = await StorageProvider().OpenFilePickerAsync(new FilePickerOpenOptions
            { Title = "Add reference documents", AllowMultiple = true, FileTypeFilter = new[] { Docs, FilePickerFileTypes.All } });
            model.AddReferences(files.Select(f => f.TryGetLocalPath()).Where(p => p != null)!);
        };
        ReferenceList.AddHandler(Button.ClickEvent, (object? _, RoutedEventArgs e) =>
        {
            if (e.Source is Button { Name: "RemoveRefBtn", Tag: ReferenceDocument r }) { model.RemoveReferenceCommand.Execute(r); e.Handled = true; }
        }, RoutingStrategies.Bubble);
        ResultsList.DoubleTapped += (_, _) => { if (model.SelectedRow != null) model.OpenMatchCommand.Execute(model.SelectedRow); };
    }

    private IStorageProvider StorageProvider() => TopLevel.GetTopLevel(this)!.StorageProvider;

    /// <summary>Exports the results as a standalone HTML report (the WPF build wrote XPS, which has no Avalonia equivalent).</summary>
    private async System.Threading.Tasks.Task ExportAsync()
    {
        var m = Model;
        if (m == null || m.Results.Count == 0) return;
        var file = await StorageProvider().SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Dualarity Report", DefaultExtension = "html",
            SuggestedFileName = "Dualarity Report - " + Path.GetFileNameWithoutExtension(m.MainDocumentPath ?? "document") + ".html",
            FileTypeChoices = new[] { new FilePickerFileType("HTML report") { Patterns = new[] { "*.html" } } },
        });
        if (file?.TryGetLocalPath() is not { } path) return;

        string E(string? s) => WebUtility.HtmlEncode(s ?? "");
        var sb = new StringBuilder();
        sb.Append("<!doctype html><meta charset=utf-8><title>Dualarity Report</title>")
          .Append("<style>body{font:14px Segoe UI,sans-serif;margin:24px;color:#222}table{border-collapse:collapse;width:100%}")
          .Append("td,th{border:1px solid #ccc;padding:6px;vertical-align:top;text-align:left}.hi{background:#f3b6b6}.md{background:#f3e3a6}.lo{background:#bfe3c4}</style>");
        sb.Append("<h1>Dualarity Report</h1><p><b>Main document:</b> ").Append(E(m.MainDocumentPath))
          .Append("<br><b>Generated:</b> ").Append(DateTime.Now.ToString("g", CultureInfo.CurrentCulture))
          .Append("<br>").Append(E(m.SummaryText)).Append("</p><table><tr><th>%</th><th>Segment</th><th>Source</th><th>At</th><th>Matched text</th></tr>");
        foreach (var r in m.Results)
        {
            string cls = r.Band == ScoreBand.High ? "hi" : r.Band == ScoreBand.Medium ? "md" : "lo";
            sb.Append("<tr><td class=").Append(cls).Append('>').Append(r.ScorePercent.ToString("0")).Append("</td><td>").Append(E(r.SentenceText))
              .Append("</td><td>").Append(E(r.SourceName)).Append("</td><td>").Append(E(r.LocationText)).Append("</td><td>").Append(E(r.MatchedText));
            foreach (var w in r.WebMatches) sb.Append("<br><small>").Append(E(w.Url)).Append("</small>");
            sb.Append("</td></tr>");
        }
        sb.Append("</table>");
        try
        {
            await File.WriteAllTextAsync(path, sb.ToString(), new UTF8Encoding(false));
            m.StatusText = "Report saved to " + path;
        }
        catch (Exception ex) { m.StatusText = "Export failed: " + ex.Message; }
    }
}
