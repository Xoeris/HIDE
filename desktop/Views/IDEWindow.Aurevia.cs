using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using HIDE.Models;
using HIDE.Views.Viewers;

namespace HIDE.Views;

/// <summary>Aurevia (the in-app browser): incognito tabs, tab groups and the browser-tab menu, ported from IDEWindow.EditorTabs.AureviaMenu / Menu.Browser.</summary>
public partial class IDEWindow
{
    private static readonly Geometry IncognitoGlyph = Geometry.Parse("M12,1.5L4,5.5V7H20V5.5L12,1.5M4,8V9.5H20V8H4M7.5,11A2.5,2.5 0 0,0 5,13.5A2.5,2.5 0 0,0 7.5,16A2.5,2.5 0 0,0 10,13.5A2.5,2.5 0 0,0 7.5,11M16.5,11A2.5,2.5 0 0,0 14,13.5A2.5,2.5 0 0,0 16.5,16A2.5,2.5 0 0,0 19,13.5A2.5,2.5 0 0,0 16.5,11M11,13H13V14H11V13Z");

    /// <summary>Runs an async action from a menu click; a failure is shown in the status bar instead of vanishing.</summary>
    private async void Fire(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { StatusText.Text = "Failed: " + ex.Message; }
    }

    private void InitAurevia()
    {
        BindMenu(TitleBarPart.MenuAureviaItem, new()
        {
            ["New Tab"] = () => OpenBrowserTab(BrowserViewerView.Homepage),
            ["New Incognito Tab"] = () => OpenBrowserTab(BrowserViewerView.Homepage, incognito: true),
            ["New Tab Group..."] = () => Fire(NewTabGroupAsync),
            ["Group All Aurevia Tabs"] = GroupAllBrowserTabs,
            ["Ungroup Aurevia Tabs"] = UngroupBrowserTabs,
        });
    }

    private static bool IsBrowserTab(TabDocument d) => d.ViewerKind == "browser";
    private BrowserViewerView? BrowserOf(TabDocument d) => _viewers.TryGetValue(d, out var v) ? v as BrowserViewerView : null;

    private string BrowserUrlOf(TabDocument d)
    {
        var v = BrowserOf(d);
        return v != null && !string.IsNullOrWhiteSpace(v.CurrentUrl) ? v.CurrentUrl : d.Url ?? BrowserViewerView.Homepage;
    }

    // ---- groups -----------------------------------------------------------------------

    private async Task NewTabGroupAsync()
    {
        var target = _activeDoc;
        var g = await PromptTabGroupAsync(target != null && IsBrowserTab(target) ? "Aurevia Group" : "Group 1");
        if (g == null) return;
        if (target == null) { OpenBrowserTab(BrowserViewerView.Homepage); target = _activeDoc; }
        if (target == null) return;
        target.GroupName = g.Value.Name; target.GroupColor = g.Value.Color;
        StatusText.Text = $"Aurevia: Tab '{target.Name}' added to group '{g.Value.Name}'";
    }

    private void GroupAllBrowserTabs()
    {
        var tabs = OpenDocuments.Where(IsBrowserTab).ToList();
        if (tabs.Count == 0) { OpenBrowserTab(BrowserViewerView.Homepage); tabs = OpenDocuments.Where(IsBrowserTab).ToList(); }
        foreach (var d in tabs) { d.GroupName = "Aurevia"; d.GroupColor = "#FFDE00"; }
        StatusText.Text = $"Aurevia: Grouped {tabs.Count} browser tab(s) into 'Aurevia'";
    }

    private void UngroupBrowserTabs()
    {
        int n = 0;
        foreach (var d in OpenDocuments.Where(d => IsBrowserTab(d) && d.HasGroup)) { d.GroupName = null; d.GroupColor = null; n++; }
        StatusText.Text = $"Aurevia: Ungrouped {n} tab(s)";
    }

    /// <summary>Name and colour for a tab group. Null when cancelled.</summary>
    private async Task<(string Name, string Color)?> PromptTabGroupAsync(string defaultName)
    {
        (string, string)? result = null;
        string selected = "#FFDE00";
        var name = new TextBox { Text = defaultName, Background = HIDE.Services.Theme.Brush("#24242E"), Padding = new Thickness(8, 6), MinHeight = 0 };
        var dots = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 14) };
        var borders = new List<Border>();
        foreach (var hex in new[] { "#FFDE00", "#32F18A", "#00D2D3", "#A29BFE", "#FF7675" })
        {
            var b = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Background = new SolidColorBrush(Color.Parse(hex)),
                BorderThickness = new Thickness(2), BorderBrush = hex == selected ? HIDE.Services.Theme.Brush("#FFFFFF") : Brushes.Transparent, Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
            };
            string h = hex;
            b.PointerPressed += (_, _) => { selected = h; foreach (var o in borders) o.BorderBrush = ReferenceEquals(o, b) ? HIDE.Services.Theme.Brush("#FFFFFF") : Brushes.Transparent; };
            borders.Add(b); dots.Children.Add(b);
        }
        var ok = new Button { Content = "Save", MinWidth = 76, HorizontalContentAlignment = HorizontalAlignment.Center, Classes = { "accentFlat" } };
        var cancel = new Button { Content = "Cancel", MinWidth = 76, HorizontalContentAlignment = HorizontalAlignment.Center };
        var dlg = new Window
        {
            Title = "Tab Group", Width = 380, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = HIDE.Services.Theme.Brush("#1B1B22"),
        };
        void Accept() { if (!string.IsNullOrWhiteSpace(name.Text)) { result = (name.Text.Trim(), selected); dlg.Close(); } }
        ok.Click += (_, _) => Accept();
        cancel.Click += (_, _) => dlg.Close();
        name.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { Accept(); e.Handled = true; } else if (e.Key == Avalonia.Input.Key.Escape) { dlg.Close(); e.Handled = true; } };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(cancel); row.Children.Add(ok);
        var body = new StackPanel { Margin = new Thickness(24, 20), Spacing = 4 };
        body.Children.Add(new TextBlock { Text = "Tab group", FontSize = 18, FontWeight = FontWeight.SemiBold, Foreground = HIDE.Services.Theme.Brush("#FFFFFF"), Margin = new Thickness(0, 0, 0, 10) });
        body.Children.Add(new TextBlock { Text = "Group name", Foreground = HIDE.Services.Theme.Brush("#CCCCCC"), FontSize = 12 });
        body.Children.Add(name);
        body.Children.Add(new TextBlock { Text = "Group color", Foreground = HIDE.Services.Theme.Brush("#CCCCCC"), FontSize = 12, Margin = new Thickness(0, 10, 0, 0) });
        body.Children.Add(dots); body.Children.Add(row);
        dlg.Content = body;
        dlg.Opened += (_, _) => { name.Focus(); name.SelectAll(); };
        await dlg.ShowDialog(this);
        return result is { } r ? (r.Item1, r.Item2) : null;
    }

    // ---- browser tab menu -------------------------------------------------------------

    /// <summary>The Aurevia entries that come first in a browser tab's right-click menu.</summary>
    private void AddBrowserTabItems(ContextMenu menu, TabDocument doc)
    {
        void Item(string header, Action run) { var mi = new MenuItem { Header = header }; mi.Click += (_, _) => run(); menu.Items.Add(mi); }
        Item("Reload", () => { ActivateDocument(doc); BrowserOf(doc)?.Reload(); StatusText.Text = "Aurevia: Reloaded"; });
        Item("Duplicate", () =>
        {
            var copy = NewBrowserDoc(BrowserUrlOf(doc), doc.IsIncognito);
            copy.Name = doc.Name; copy.GroupName = doc.GroupName; copy.GroupColor = doc.GroupColor;
            int at = OpenDocuments.IndexOf(doc) + 1;
            OpenDocuments.Insert(Math.Clamp(at, 0, OpenDocuments.Count), copy);
            ActivateDocument(copy);
            StatusText.Text = $"Aurevia: Duplicated tab '{copy.Name}'";
        });
        Item(doc.IsPinned ? "Unpin tab" : "Pin tab", () =>
        {
            doc.IsPinned = !doc.IsPinned;
            if (doc.IsPinned)
            {
                int from = OpenDocuments.IndexOf(doc), to = 0;
                for (int i = 0; i < OpenDocuments.Count; i++) if (OpenDocuments[i].IsPinned && OpenDocuments[i] != doc) to = i + 1;
                if (from != to && from >= 0 && to < OpenDocuments.Count) OpenDocuments.Move(from, to);   // pinned tabs sit at the front
            }
            StatusText.Text = $"Aurevia: {(doc.IsPinned ? "Pinned" : "Unpinned")} tab '{doc.Name}'";
        });
        Item(doc.IsMuted ? "Unmute site" : "Mute site", () => Fire(() => ToggleMuteAsync(doc)));
        menu.Items.Add(new Separator());
        Item("Copy Link", async () =>
        {
            if (Clipboard == null) return;
            string url = BrowserUrlOf(doc);
            await Clipboard.SetTextAsync(url);
            StatusText.Text = $"Aurevia: Link copied to clipboard ({url})";
        });
        Item("Edit Name...", () => Fire(() => RenameTabAsync(doc)));
        Item("Set as Homepage", () => { string url = BrowserUrlOf(doc); HIDE.Services.SettingsService.Set("browser.homepage", url); StatusText.Text = "Aurevia: Homepage set to " + url; });
        menu.Items.Add(new Separator());
        Item(doc.HasGroup ? "Change Group..." : "Add to Group...", () => Fire(() => AddToGroupAsync(doc)));
        if (doc.HasGroup) Item("Remove from Group", () => { doc.GroupName = null; doc.GroupColor = null; StatusText.Text = $"Aurevia: Tab '{doc.Name}' removed from group"; });
        menu.Items.Add(new Separator());
    }

    private async Task AddToGroupAsync(TabDocument doc)
    {
        var g = await PromptTabGroupAsync(!string.IsNullOrWhiteSpace(doc.GroupName) ? doc.GroupName! : "Aurevia Group");
        if (g == null) return;
        doc.GroupName = g.Value.Name; doc.GroupColor = g.Value.Color;
        StatusText.Text = $"Aurevia: Tab '{doc.Name}' added to group '{g.Value.Name}'";
    }

    private async Task RenameTabAsync(TabDocument doc)
    {
        string? name = await PromptAsync("Edit Tab Name", "Enter new tab name:", doc.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        doc.Name = name.Trim();
        StatusText.Text = $"Aurevia: Tab renamed to '{doc.Name}'";
    }

    private async Task ToggleMuteAsync(TabDocument doc)
    {
        var view = BrowserOf(doc);
        if (view == null) return;
        bool muted = await view.ToggleMuteAsync();
        doc.IsMuted = muted;
        StatusText.Text = muted ? "Aurevia: Site muted" : "Aurevia: Site unmuted";
    }
}
