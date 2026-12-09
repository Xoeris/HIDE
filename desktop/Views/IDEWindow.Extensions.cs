using System;
using System.Collections.Generic;
using System.Linq;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using HIDE.Models;
using HIDE.Services;

namespace HIDE.Views;

/// <summary>Extensions panel: marketplace search, category chips, Installed tab, install / uninstall (ported from IDEWindow.Misc.Marketplace).</summary>
public partial class IDEWindow
{
    private readonly MarketplaceService _market = new();
    private readonly ObservableCollection<MarketplaceItem> _marketItems = new();
    private bool _marketInstalledTab;
    private string _marketCategory = "All";
    private CancellationTokenSource? _marketCts;

    private void InitExtensions()
    {
        MarketplaceService.CleanupPending();
        InitExtensionHost();
        var l = LeftSidebarPart;
        l.MarketplaceList.ItemsSource = _marketItems;

        l.ExtTabMarketplaceBtn.Click += (_, _) => SetMarketTab(false);
        l.ExtTabInstalledBtn.Click += (_, _) => SetMarketTab(true);
        l.ExtensionSearchBox.TextChanged += (_, _) =>
        {
            l.ClearExtSearchBtn.IsVisible = !string.IsNullOrEmpty(l.ExtensionSearchBox.Text);
            _ = RefreshMarketplaceAsync(delay: 350);
        };
        l.ClearExtSearchBtn.Click += (_, _) => l.ExtensionSearchBox.Text = "";

        if (l.ExtCategoryChipsScroller.Content is Panel chips)
            foreach (var child in chips.Children)
                if (child is Button b)
                    b.Click += (_, _) => SetMarketCategory(b.Tag as string ?? "All");

        // Buttons inside the card template report through one handler on the list.
        l.MarketplaceList.AddHandler(Button.ClickEvent, OnMarketButton, RoutingStrategies.Bubble);

        l.ExtensionsSideBtn.Click += (_, _) => { if (_marketItems.Count == 0) _ = RefreshMarketplaceAsync(); };
    }

    private void SetMarketTab(bool installed)
    {
        _marketInstalledTab = installed;
        var l = LeftSidebarPart;
        var on = HIDE.Services.Theme.Brush("#2D2D32");
        l.ExtTabMarketplaceBtn.Background = installed ? Brushes.Transparent : on;
        l.ExtTabMarketplaceBtn.Foreground = installed ? HIDE.Services.Theme.Brush("#888888") : HIDE.Services.Theme.Brush("#FFFFFF");
        l.ExtTabInstalledBtn.Background = installed ? on : Brushes.Transparent;
        l.ExtTabInstalledBtn.Foreground = installed ? HIDE.Services.Theme.Brush("#FFFFFF") : HIDE.Services.Theme.Brush("#888888");
        l.ExtCategoryChipsScroller.IsVisible = !installed;
        l.ExtensionSearchBox.Watermark = installed ? "Search installed extensions..." : "Search extensions in Marketplace...";
        _ = RefreshMarketplaceAsync();
    }

    private void SetMarketCategory(string cat)
    {
        _marketCategory = cat;
        if (LeftSidebarPart.ExtCategoryChipsScroller.Content is Panel chips)
            foreach (var child in chips.Children)
                if (child is Button b)
                {
                    bool sel = string.Equals(b.Tag as string, cat, StringComparison.OrdinalIgnoreCase);
                    b.Background = new SolidColorBrush(Color.Parse(sel ? "#333339" : "#1E1E22"));
                    b.Foreground = new SolidColorBrush(Color.Parse(sel ? "#FFDE00" : "#888899"));
                }
        _ = RefreshMarketplaceAsync();
    }

    private async Task RefreshMarketplaceAsync(int delay = 0)
    {
        _marketCts?.Cancel();
        var cts = _marketCts = new CancellationTokenSource();
        try
        {
            if (delay > 0) await Task.Delay(delay, cts.Token);
            var l = LeftSidebarPart;
            string query = l.ExtensionSearchBox.Text?.Trim() ?? "";
            bool installedOnly = _marketInstalledTab;
            string cat = _marketCategory;
            StatusText.Text = installedOnly ? "Loading installed extensions…" : "Searching marketplace…";
            var result = await Task.Run(() => _market.SearchAsync(query, cat, installedOnly));
            if (cts.IsCancellationRequested) return;
            _marketItems.Clear();
            foreach (var it in result) _marketItems.Add(it);
            l.MarketplaceEmptyNotice.IsVisible = _marketItems.Count == 0;
            StatusText.Text = "Ready";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { StatusText.Text = "Marketplace: " + ex.Message; }
    }

    private async void OnMarketButton(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not Button { Tag: MarketplaceItem item } btn) return;
        e.Handled = true;

        try
        {
            if (btn.Name == "InstallExtBtn")
            {
                item.CanInstall = false; item.IsInstalling = true;
                await _market.InstallAsync(item, msg => Dispatcher.UIThread.Post(() => item.StatusMessage = msg));
                _extMgr.Load(System.IO.Path.Combine(MarketplaceService.ExtensionsDir, item.Id));
                item.IsInstalling = false; item.IsInstalled = true;
                item.InstalledVersion = item.Version; item.StatusMessage = "Installed";
                StatusText.Text = $"Installed {item.DisplayName}";
            }
            else if (btn.Name == "UninstallExtBtn")
            {
                if (!await ConfirmAsync($"Uninstall {item.DisplayName}?", "Uninstall Extension", "Uninstall")) return;
                await Task.Run(() => _extMgr.Unload(item.Id));
                await _market.UninstallAsync(item);
                item.IsInstalled = false; item.CanInstall = true; item.StatusMessage = "";
                StatusText.Text = $"Uninstalled {item.DisplayName}";
                if (_marketInstalledTab) _marketItems.Remove(item);
                LeftSidebarPart.MarketplaceEmptyNotice.IsVisible = _marketItems.Count == 0;
            }
        }
        catch (Exception ex)
        {
            item.IsInstalling = false;
            item.CanInstall = !item.IsInstalled;
            item.StatusMessage = ex.Message;
            StatusText.Text = "Extension error: " + ex.Message;
        }
    }
}

// ---- extension host (loaded extension assemblies, sidebar panels, commands) ---------------------------
public partial class IDEWindow
{
    private HIDE.Extensibility.ExtensionManager _extMgr = null!;
    private readonly Dictionary<string, List<Cmd>> _extCommands = new(StringComparer.OrdinalIgnoreCase);

    private sealed class ExtHost : HIDE.Extensibility.IExtensionHost
    {
        private readonly IDEWindow _w;
        public ExtHost(IDEWindow w) => _w = w;
        public string? WorkspacePath => _w._workspacePath;
        public string? ActiveFilePath => _w._activeDoc?.FilePath;
        public string? GetActiveText() => _w._editor?.Text;
        public void OpenFile(string path) => Dispatcher.UIThread.Post(() => _w.OpenDocument(path, preview: false));
        public void ShowStatus(string message) => Dispatcher.UIThread.Post(() => _w.StatusText.Text = message);
        public void RunCommand(string title) => Dispatcher.UIThread.Post(() => _w.Run(title));
    }

    private void InitExtensionHost()
    {
        _extMgr = new HIDE.Extensibility.ExtensionManager(new ExtHost(this));
        _extMgr.Panels.PanelsChanged += RebuildExtensionActivity;
        _extMgr.CommandRegistered += (key, title, cat, run) =>
        {
            var c = new Cmd(title, cat, () => { try { run(); } catch (Exception ex) { StatusText.Text = $"{title}: {ex.Message}"; } });
            if (!_extCommands.TryGetValue(key, out var l)) _extCommands[key] = l = new();
            l.Add(c);
            _commands.Add(c);
        };
        _extMgr.Unloaded += key =>
        {
            if (_extCommands.Remove(key, out var l)) foreach (var c in l) _commands.Remove(c);
        };
        _extMgr.LoadAll(MarketplaceService.ExtensionsDir);
    }

    private void RebuildExtensionActivity()
    {
        var l = LeftSidebarPart;
        var panels = _extMgr.Panels.GetPanels(HIDE.Extensibility.SidebarSide.Left)
            .Concat(_extMgr.Panels.GetPanels(HIDE.Extensibility.SidebarSide.Right)).ToList();
        l.LeftExtensionActivityStack.Children.Clear();
        // the separator under the fixed icons is always shown; extension panels sit below it
        foreach (var p in panels)
        {
            var btn = new Button { Classes = { "activity" }, Tag = null };
            ToolTip.SetTip(btn, p.DisplayName);
            btn.Content = p.Icon != null
                ? new Image { Source = p.Icon, Width = 18, Height = 18 }
                : new SvgIcon { Source = "avares://HIDE/resources/svgs/xoeris_extensions.svg", Width = 18, Height = 18 };
            string id = p.Id;
            btn.Click += (_, _) => ShowExtensionPanel(id);
            l.LeftExtensionActivityStack.Children.Add(btn);
        }
        foreach (var (id, dockBtn) in _dockButtons) if (_dockSide[id] == DockSide.Left) l.LeftExtensionActivityStack.Children.Add(dockBtn);
    }

    private void ShowExtensionPanel(string id)
    {
        var l = LeftSidebarPart;
        var p = _extMgr.Panels.Find(id);
        if (p == null) return;
        EnsureLeftVisible();
        foreach (var panel in new Control[] { l.ExplorerGrid, l.SearchPanel, l.GitPanel, l.RunPanel, l.ExtensionsPanel }) panel.IsVisible = false;
        foreach (var b in new[] { l.ExplorerBtn, l.SearchBtn, l.GitBtn, l.RunBtn, l.ExtensionsSideBtn }) b.Tag = null;
        foreach (var c in l.LeftExtensionActivityStack.Children.OfType<Button>()) c.Tag = null;
        var idx = _extMgr.Panels.GetPanels(HIDE.Extensibility.SidebarSide.Left).Concat(_extMgr.Panels.GetPanels(HIDE.Extensibility.SidebarSide.Right)).ToList().FindIndex(x => x.Id == id);
        if (idx >= 0 && idx < l.LeftExtensionActivityStack.Children.Count) ((Button)l.LeftExtensionActivityStack.Children[idx]).Tag = "Active";
        l.SidebarTitle.Text = p.DisplayName.ToUpperInvariant();
        l.ExtensionPanelHost.Content = _extMgr.Panels.GetOrCreateContent(id);
        l.ExtensionPanelHost.IsVisible = true;
    }
}
