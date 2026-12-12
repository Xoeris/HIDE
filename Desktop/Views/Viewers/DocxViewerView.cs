using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HIDE.Dualarity.Ingestion;
using HIDE.Services;

namespace HIDE.Views.Viewers;

/// <summary>
/// Inline DOCX viewer and text editor (ported from DocxViewerView).
/// <para><b>Read</b>: a selectable preview. Headings, bold / italic / underline, font sizes and list items are honoured; page layout,
/// floats, columns, images and footnotes are not.</para>
/// <para><b>Edit</b>: every paragraph becomes an editable box, and <b>Save</b> writes the new text back into the .docx. Only the text
/// changes: styles, numbering, run formatting, tables, images, headers and footnotes stay as they were (see <see cref="DocxTextSaver"/>).
/// New lines inside a paragraph become line breaks. Paragraphs cannot be added or removed here.</para>
/// </summary>
public sealed class DocxViewerView : UserControl
{
    private const double DefaultSize = 14;

    private readonly string _path;
    private readonly StackPanel _stack = new() { Spacing = 8, Margin = new Thickness(48, 32), MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly ScrollViewer _scroll = new();
    private readonly LayoutTransformControl _zoomHost = new();
    private readonly TextBlock _status = new() { Foreground = HIDE.Services.Theme.Brush("#808080"), Margin = new Thickness(12, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _editBtn, _saveBtn;
    private readonly List<Border> _blocks = new();
    private readonly List<TextBox?> _boxes = new();
    private IReadOnlyList<DocxParagraph> _paragraphs = Array.Empty<DocxParagraph>();
    private int _pendingParagraph = -1;
    private double _zoom = 1.0;
    private bool _editing, _dirty;

    /// <summary>Raised when unsaved edits appear or are cleared.</summary>
    public event Action<bool>? DirtyChanged;

    public bool IsDirty => _dirty;
    public bool IsEditing => _editing;

    public DocxViewerView(string path)
    {
        _path = path;
        Background = HIDE.Services.Theme.Brush("#1F1F1F");

        Button Tool(string text, Action click)
        {
            var b = new Button { Content = text, Padding = new Thickness(10, 3), MinHeight = 0, Margin = new Thickness(2, 0), Classes = { "inactive" } };
            b.Click += (_, _) => click();
            return b;
        }
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 6) };
        bar.Children.Add(Tool("−", () => SetZoom(_zoom - 0.1)));
        bar.Children.Add(Tool("+", () => SetZoom(_zoom + 0.1)));
        bar.Children.Add(Tool("100%", () => SetZoom(1)));
        _editBtn = Tool("Edit", () => _ = ToggleEditAsync());
        _saveBtn = Tool("Save", () => SaveNow());
        _saveBtn.Classes.Remove("inactive"); _saveBtn.Classes.Add("primary");
        _saveBtn.IsVisible = false;
        bar.Children.Add(new Border { Width = 12 });
        bar.Children.Add(_editBtn);
        bar.Children.Add(_saveBtn);
        bar.Children.Add(_status);

        var root = new DockPanel();
        root.Children.Add(new Border { Background = HIDE.Services.Theme.Brush("#1F1F1F"), BorderBrush = HIDE.Services.Theme.Brush("#2B2B2B"), BorderThickness = new Thickness(0, 0, 0, 1), Child = bar, [DockPanel.DockProperty] = Dock.Top });
        _zoomHost.Child = _stack;
        _scroll.Content = _zoomHost;
        root.Children.Add(_scroll);
        Content = root;

        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        _status.Text = "Loading…";
        try
        {
            var paragraphs = await Task.Run(() => DocxIngestor.ExtractParagraphs(_path));
            _paragraphs = paragraphs;
            _stack.Children.Clear(); _blocks.Clear(); _boxes.Clear();
            foreach (var p in paragraphs)
            {
                var block = new Border { Child = ReadBlock(p), Margin = Margin(p) };
                _blocks.Add(block); _boxes.Add(null);
                _stack.Children.Add(block);
            }
            SetDirty(false);
            _status.Text = $"{Path.GetFileName(_path)} · {paragraphs.Count} paragraphs";
            if (_pendingParagraph >= 0) { GoToParagraph(_pendingParagraph); _pendingParagraph = -1; }
        }
        catch (Exception ex) { _status.Text = "Could not open " + Path.GetFileName(_path) + ": " + ex.Message; }
    }

    private static bool IsHeading(DocxParagraph p) =>
        p.OutlineLevel > 0 || (p.StyleId?.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) ?? false) || string.Equals(p.StyleId, "Title", StringComparison.OrdinalIgnoreCase);

    private static double HeadingSize(DocxParagraph p) => p.OutlineLevel switch { 1 => 26, 2 => 21, 3 => 18, _ when IsHeading(p) => 18, _ => 0 };

    private static Thickness Margin(DocxParagraph p) => new(p.IsListItem ? 24 : 0, IsHeading(p) ? 10 : 0, 0, 0);

    private static Control ReadBlock(DocxParagraph p)
    {
        var tb = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, Foreground = HIDE.Services.Theme.Brush("#E6E6E6"), FontSize = DefaultSize };
        bool heading = IsHeading(p);
        double headingSize = HeadingSize(p);

        if (p.IsListItem) tb.Inlines!.Add(new Run("•  "));
        if (p.Runs.Count == 0) tb.Inlines!.Add(new Run(p.Text));
        foreach (var r in p.Runs)
        {
            var run = new Run(r.Text);
            if (r.Bold || heading) run.FontWeight = FontWeight.Bold;
            if (r.Italic) run.FontStyle = FontStyle.Italic;
            if (r.Underline) run.TextDecorations = TextDecorations.Underline;
            run.FontSize = r.FontSize ?? (headingSize > 0 ? headingSize : DefaultSize);
            tb.Inlines!.Add(run);
        }
        return tb;
    }

    private Control EditBlock(int index, DocxParagraph p)
    {
        var box = new TextBox
        {
            Text = p.Text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 0,
            Background = HIDE.Services.Theme.Brush("#26FFFFFF"), BorderThickness = new Thickness(0), Padding = new Thickness(6, 3),
            Foreground = HIDE.Services.Theme.Brush("#EDEDED"), FontSize = HeadingSize(p) > 0 ? HeadingSize(p) : DefaultSize,
            FontWeight = IsHeading(p) ? FontWeight.Bold : FontWeight.Normal,
        };
        box.TextChanged += (_, _) => { if (_editing) SetDirty(true); };
        _boxes[index] = box;
        return box;
    }

    // ---- editing -------------------------------------------------------------------

    private async Task ToggleEditAsync()
    {
        if (!_editing)
        {
            for (int i = 0; i < _blocks.Count; i++) _blocks[i].Child = EditBlock(i, _paragraphs[i]);
            _editing = true;
            _editBtn.Content = "Done";
            _saveBtn.IsVisible = true;
            _status.Text = "Editing text. Formatting is kept as it was; Save writes the changes into the file.";
            return;
        }
        if (_dirty && !await ViewerDialogs.ConfirmAsync(this, "Leave edit mode and discard the unsaved changes?", "Discard"))
            return;
        _editing = false;
        _editBtn.Content = "Edit";
        _saveBtn.IsVisible = false;
        await LoadAsync();      // shows what is really in the file
    }

    /// <summary>Writes the edited paragraphs into the .docx (small files, so it runs inline). Returns false when nothing was saved.</summary>
    public bool SaveNow()
    {
        if (!_editing || _boxes.Any(b => b == null)) return true;
        var texts = _boxes.Select(b => (b!.Text ?? "").Replace("\r\n", "\n").Replace('\r', '\n')).ToList();
        var result = DocxTextSaver.ApplyTexts(_path, texts, _paragraphs.Count);
        if (result.Outcome == DocxTextSaver.SaveOutcome.Saved)
        {
            SetDirty(false);
            _status.Text = "Saved " + Path.GetFileName(_path) + ".";
            return true;
        }
        _status.Text = result.Outcome == DocxTextSaver.SaveOutcome.FileLocked
            ? "The file is open in another program (Word?). Close it and save again."
            : (result.ErrorMessage ?? "Could not save.");
        return false;
    }
    private void SetDirty(bool dirty)
    {
        if (_dirty == dirty) return;
        _dirty = dirty;
        DirtyChanged?.Invoke(dirty);
    }

    // ---- view ----------------------------------------------------------------------

    private void SetZoom(double z)
    {
        _zoom = Math.Clamp(z, 0.5, 3.0);
        _zoomHost.LayoutTransform = new ScaleTransform(_zoom, _zoom);
        _status.Text = $"{Math.Round(_zoom * 100)}%";
    }

    /// <summary>Scrolls to the paragraph with the given index (the index the Dualarity engine reports).</summary>
    public void GoToParagraph(int index)
    {
        if (_blocks.Count == 0) { _pendingParagraph = index; return; }
        index = Math.Clamp(index, 0, _blocks.Count - 1);
        var block = _blocks[index];
        Dispatcher.UIThread.Post(() =>
        {
            var p = block.TranslatePoint(new Point(0, 0), _stack);
            if (p != null) _scroll.Offset = new Vector(0, Math.Max(0, p.Value.Y * _zoom - 24));
            block.Background = HIDE.Services.Theme.Brush("#4032F18A");
            DispatcherTimer.RunOnce(() => block.Background = null, TimeSpan.FromSeconds(2.5));
        }, DispatcherPriority.Loaded);
    }
}
