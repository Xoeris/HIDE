using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using HIDE.Editor;
using HIDE.Models;

namespace HIDE.Views;

/// <summary>
/// Split editor: a second code editor beside the first. It shows one document (initially the active one); switching tabs then
/// changes only the left pane, so two files can be read or edited side by side. When both panes show the same document their text
/// is kept in step.
/// </summary>
public partial class IDEWindow
{
    private readonly Border _primarySlot = new();
    private readonly Border _secondarySlot = new();
    private readonly GridSplitter _splitter = new() { Width = 4, Background = HIDE.Services.Theme.Brush("#2B2B2B"), IsVisible = false };
    private Grid? _editorGrid;
    private NativeEditorHost? _editor2;
    private TabDocument? _splitDoc;
    private bool _syncing, _secondaryFocused;

    private bool IsSplit => _editor2 != null;

    /// <summary>Builds the two-slot grid that hosts the editors. Called once, before the first editor is attached.</summary>
    private void InitSplitHost()
    {
        _editorGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,0") };
        _editorGrid.Children.Add(_primarySlot);
        Grid.SetColumn(_splitter, 1);
        _editorGrid.Children.Add(_splitter);
        Grid.SetColumn(_secondarySlot, 2);
        _editorGrid.Children.Add(_secondarySlot);
        EditorWorkspacePart.CodeEditor.Child = _editorGrid;
        EditorWorkspacePart.SplitEditorBtn.Click += (_, _) => ToggleSplit();
    }

    private void ToggleSplit()
    {
        if (IsSplit) { CloseSplit(); return; }
        if (_activeDoc == null || _activeDoc.ViewerKind != null || _activeDoc.IsDualarityTab) { StatusText.Text = "Open a text file to split the editor."; return; }
        if (_editor is not NativeEditorHost) { StatusText.Text = "Split editor needs the native editor engine."; return; }

        _editor2 = new NativeEditorHost();
        _editor2.TextChanged += OnSecondaryTextChanged;
        _editor2.CaretMoved += (l, c) => { _secondaryFocused = true; StatusCaretText.Text = $"Ln {l + 1}, Col {c + 1}"; };
        _editor2.KeyFilter += OnNativeEditorKey;
        _editor2.ContextMenuRequested += p => ShowEditorMenu(_editor2, p);
        _secondarySlot.Child = _editor2;
        _editorGrid!.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
        _splitter.IsVisible = true;

        ShowInSecondary(_activeDoc);
        ApplyEditorAppearance();
        StatusText.Text = "Split editor";
    }

    private void ShowInSecondary(TabDocument doc)
    {
        if (_editor2 == null) return;
        _splitDoc = doc;
        _syncing = true;
        _editor2.Text = doc.Content;
        _editor2.SetLanguage(LanguageFor(doc));
        _syncing = false;
    }

    private void CloseSplit()
    {
        if (_editor2 == null) return;
        if (_splitDoc != null && !ReferenceEquals(_splitDoc, _activeDoc)) { /* content already lives on the document */ }
        _secondarySlot.Child = null;
        _editorGrid!.ColumnDefinitions[2].Width = new GridLength(0);
        _splitter.IsVisible = false;
        _editor2 = null;
        _splitDoc = null;
        _secondaryFocused = false;
        _editor?.FocusEditor();
        StatusText.Text = "Ready";
    }

    /// <summary>The right pane was edited: update its document, and the left pane when it shows the same one.</summary>
    private void OnSecondaryTextChanged()
    {
        if (_syncing || _editor2 == null || _splitDoc == null) return;
        _secondaryFocused = true;
        string text = _editor2.Text;
        _splitDoc.Content = text;
        _splitDoc.IsDirty = !string.Equals(text, _splitDoc.SavedContent, StringComparison.Ordinal);
        if (ReferenceEquals(_splitDoc, _activeDoc) && _editor != null && _editor.Text != text)
        {
            _syncing = true; _suppressEditorEvents = true;
            _editor.Text = text;
            _suppressEditorEvents = false; _syncing = false;
            OnLspTextChanged();
        }
    }

    /// <summary>The left pane was edited: mirror into the right pane when it shows the same document.</summary>
    private void MirrorToSplit()
    {
        _secondaryFocused = false;
        if (_editor2 == null || _syncing || !ReferenceEquals(_splitDoc, _activeDoc) || _activeDoc == null) return;
        if (_editor2.Text == _activeDoc.Content) return;
        _syncing = true;
        _editor2.Text = _activeDoc.Content;
        _syncing = false;
    }

    /// <summary>The document a save should write: the one in the pane that was last used.</summary>
    private TabDocument? SaveTarget() => IsSplit && _secondaryFocused && _splitDoc != null ? _splitDoc : _activeDoc;

    private void OnDocumentClosedForSplit(TabDocument doc)
    {
        if (ReferenceEquals(doc, _splitDoc)) CloseSplit();
    }

    /// <summary>The right pane keeps showing its document when another tab is activated on the left; refresh it if that document changed elsewhere.</summary>
    private void RefreshSecondaryFromDoc()
    {
        if (_editor2 == null || _splitDoc == null || _editor2.Text == _splitDoc.Content) return;
        _syncing = true; _editor2.Text = _splitDoc.Content; _syncing = false;
    }
}
