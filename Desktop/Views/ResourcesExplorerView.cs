using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HIDE.Services.ResourcesExplorer;

namespace HIDE.Views;

/// <summary>
/// Resources Explorer: live CPU / memory / disk figures split by who is using them, a per-process table, a rule-based diagnosis
/// with history, and a network reachability check (ported from ResourcesExplorerView). Polls only while it is visible.
/// </summary>
public sealed class ResourcesExplorerView : UserControl
{
    private static IBrush B(string hex) => HIDE.Services.Theme.Brush(hex);
    private static readonly IBrush Muted = B("#7E7E8C"), Text = B("#E0E0E8"), CardBg = B("#1C1C20"), CardLine = B("#2A2A32"), Gold = B("#32F18A"), Green = B("#10B981");

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private bool _polling;
    private SystemMetrics _m = new();
    private List<ProcessMetric> _procs = new();
    private DiagnosisEntry? _current;
    private string _procFilter = "Community Extension";
    private bool _highOnly;

    private readonly Dictionary<string, TextBlock> _v = new();      // named value labels
    private readonly Dictionary<string, Border> _bars = new();      // named progress bars
    private readonly Dictionary<string, Control> _tabs = new();
    private readonly StackPanel _procList = new(), _diskCats = new(), _netList = new(), _history = new(), _diagBox = new();
    private readonly Border _diagCard = new() { IsVisible = false };
    private readonly TextBlock _netStamp = new() { Foreground = Muted, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Text = "Last Diagnosed --" };
    private readonly Button _netBtn = new() { Content = "Diagnose Network", Classes = { "primary" }, Padding = new Thickness(14, 5) };
    private readonly ContentControl _body = new();
    private ProcessMetric? _selectedProc;
    private List<DomainCheckResult> _netResults = new();

    public ResourcesExplorerView()
    {
        Background = B("#141418");
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Margin = new Thickness(24, 16) };

        var tabBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 0, 0, 12) };
        foreach (var name in new[] { "Overview", "CPU & Memory", "Disk", "Network" })
        {
            var rb = new RadioButton { Content = name, GroupName = "ResTab", Classes = { "tabToggle" }, IsChecked = name == "Overview" };
            rb.IsCheckedChanged += (_, _) => { if (rb.IsChecked == true) ShowTab(name); };
            tabBar.Children.Add(rb);
        }
        root.Children.Add(tabBar);
        Grid.SetRow(_body, 1);
        root.Children.Add(_body);
        Content = root;

        _tabs["Overview"] = BuildOverview();
        _tabs["CPU & Memory"] = BuildCpuMem();
        _tabs["Disk"] = BuildDisk();
        _tabs["Network"] = BuildNetwork();
        ShowTab("Overview");

        _timer.Tick += async (_, _) => await RefreshAsync();
        AttachedToVisualTree += (_, _) => Start();
        DetachedFromVisualTree += (_, _) => _timer.Stop();
        RefreshHistory();
        LoadNetStamp();
    }

    /// <summary>Selects a tab by name ("Overview", "CPU & Memory", "Disk", "Network").</summary>
    public void Select(string? tab)
    {
        if (string.IsNullOrEmpty(tab) || !_tabs.ContainsKey(tab)) return;
        if (Content is Grid g && g.Children[0] is StackPanel sp)
            foreach (var rb in sp.Children.OfType<RadioButton>()) rb.IsChecked = (string?)rb.Content == tab;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty) { if (IsVisible) Start(); else _timer.Stop(); }
    }

    private void Start() { if (!_timer.IsEnabled) { _timer.Start(); _ = RefreshAsync(); } }
    private void ShowTab(string name) => _body.Content = _tabs[name];

    // ---- widgets -----------------------------------------------------------------

    private static TextBlock T(string s, double size = 12, IBrush? fg = null, FontWeight w = FontWeight.Normal) =>
        new() { Text = s, FontSize = size, Foreground = fg ?? Text, FontWeight = w };

    private static Border Card(Control child, double minWidth = 0) => new()
    {
        Background = CardBg, BorderBrush = CardLine, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
        Padding = new Thickness(14), MinWidth = minWidth, Child = child, Margin = new Thickness(0, 0, 12, 12),
    };

    private TextBlock Val(string key, string init = "--")
    {
        var t = new TextBlock { Text = init, Foreground = Text, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right };
        _v[key] = t;
        return t;
    }

    private TextBlock Left(string key) { var t = Val(key); t.HorizontalAlignment = HorizontalAlignment.Left; return t; }

    private Control Line(string label, string key, string? dot = null)
    {
        var g = new Grid { Margin = new Thickness(0, 2), ColumnDefinitions = new ColumnDefinitions(dot != null ? "Auto,*,Auto" : "*,Auto") };
        int c = 0;
        if (dot != null) { g.Children.Add(new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = B(dot), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center }); c = 1; }
        var l = T(label, 11, Muted); Grid.SetColumn(l, c); g.Children.Add(l);
        var v = Val(key); Grid.SetColumn(v, c + 1); g.Children.Add(v);
        return g;
    }

    private Control Bar(string key)
    {
        var fill = new Border { Background = Gold, CornerRadius = new CornerRadius(4), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
        _bars[key] = fill;
        return new Border { Background = B("#1A1A1E"), CornerRadius = new CornerRadius(4), Height = 14, Margin = new Thickness(0, 4, 0, 10), Child = fill };
    }

    private static Button Btn(string text, Action click, string cls = "inactive")
    {
        var b = new Button { Content = text, Padding = new Thickness(12, 5), Margin = new Thickness(0, 0, 8, 0), Classes = { cls } };
        b.Click += (_, _) => click();
        return b;
    }

    // ---- tabs --------------------------------------------------------------------

    private Control BuildOverview()
    {
        var cards = new WrapPanel();
        cards.Children.Add(Card(new StackPanel { Children = { T("CPU (System)", 12, Muted), Big("CpuPct"), Line("IDE Basic Service", "CpuIde"), Line("User Terminal", "CpuTerm"), Line("Community Extension", "CpuExt"), Line("Others", "CpuOth"), Line("Non-HIDE Occupation", "CpuNon") }, Width = 250 }));
        cards.Children.Add(Card(new StackPanel { Children = { T("Memory (System)", 12, Muted), Big("MemPct"), Line("IDE Basic Service", "MemIde"), Line("User Terminal", "MemTerm"), Line("Community Extension", "MemExt"), Line("Others", "MemOth"), Line("Non-HIDE Occupation", "MemNon") }, Width = 250 }));
        cards.Children.Add(Card(new StackPanel { Children = { T("Disk (System)", 12, Muted), Big("DiskPct"), Line("Log Files", "DiskLog"), Line("Others", "DiskOth"), Line("CKG Index Storage", "DiskCkg"), Line("Chat Snapshot Files", "DiskChat"), Line("Non-HIDE Occupation", "DiskNon") }, Width = 250 }));

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        actions.Children.Add(Btn("AI Diagnose", () => Diagnose("MANUAL"), "primary"));

        BuildDiagCard();
        var hist = new StackPanel { Children = { T("Diagnosis History", 11, Muted), _history } };
        return new ScrollViewer { Content = new StackPanel { Children = { actions, cards, _diagCard, hist } } };
    }

    private TextBlock Big(string key)
    {
        var t = Val(key, "--%"); t.FontSize = 28; t.FontWeight = FontWeight.Bold; t.HorizontalAlignment = HorizontalAlignment.Left; t.Margin = new Thickness(0, 2, 0, 10);
        return t;
    }

    private void BuildDiagCard()
    {
        _diagBox.Spacing = 6;
        _diagCard.Background = CardBg; _diagCard.BorderBrush = CardLine; _diagCard.BorderThickness = new Thickness(1);
        _diagCard.CornerRadius = new CornerRadius(8); _diagCard.Padding = new Thickness(14); _diagCard.Margin = new Thickness(0, 0, 0, 12);
        _diagCard.Child = _diagBox;
    }

    private Control BuildCpuMem()
    {
        var cpu = new StackPanel { Width = 300, Children = { T("CPU", 13, Text, FontWeight.SemiBold), Left("CpuName"), Bar("CpuBar"),
            Line("IDE Basic Service", "CpuIde2", "#FF8C42"), Line("User Terminal", "CpuTerm2", "#32F18A"), Line("Community Extension", "CpuExt2", "#9B6BFF"), Line("Others", "CpuOth2", "#4ECDC4"), Line("Non-HIDE Occupation", "CpuNon2", "#5A5A66") } };
        var mem = new StackPanel { Width = 300, Children = { T("Memory", 13, Text, FontWeight.SemiBold), Left("MemTotal"), Bar("MemBar"),
            Line("IDE Basic Service", "MemIde2", "#FF8C42"), Line("User Terminal", "MemTerm2", "#4ECDC4"), Line("Community Extension", "MemExt2", "#32F18A"), Line("Others", "MemOth2", "#9B6BFF"), Line("Non-HIDE Occupation", "MemNon2", "#5A5A66") } };
        _bars["MemBar"].Background = B("#E0E0E8");

        var top = new WrapPanel { Children = { Card(cpu), Card(mem) } };

        var filters = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 0, 0, 8) };
        foreach (var f in new[] { "Community Extension", "User Terminal", "IDE Basic Service", "Others" })
        {
            var rb = new RadioButton { Content = f, GroupName = "ProcFilter", Classes = { "tabToggle" }, Padding = new Thickness(12, 4), IsChecked = f == _procFilter };
            rb.IsCheckedChanged += (_, _) => { if (rb.IsChecked == true) { _procFilter = f; RefreshProcs(); } };
            filters.Children.Add(rb);
        }
        var high = new CheckBox { Content = "Show only high occupancy", Foreground = Muted, Margin = new Thickness(12, 0, 0, 0) };
        high.IsCheckedChanged += (_, _) => { _highOnly = high.IsChecked == true; RefreshProcs(); };
        filters.Children.Add(high);

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,90,120,80"), Background = B("#202024"), Height = 24 };
        header.Children.Add(T("Process Name", 11, Muted));
        var h2 = T("CPU %", 11, Muted); Grid.SetColumn(h2, 1); h2.HorizontalAlignment = HorizontalAlignment.Right; header.Children.Add(h2);
        var h3 = T("Physical Memory", 11, Muted); Grid.SetColumn(h3, 2); h3.HorizontalAlignment = HorizontalAlignment.Right; header.Children.Add(h3);
        var h4 = T("PID", 11, Muted); Grid.SetColumn(h4, 3); h4.HorizontalAlignment = HorizontalAlignment.Right; header.Children.Add(h4);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        btns.Children.Add(Btn("Copy All", () => CopyAsync(_visibleProcs)));
        btns.Children.Add(Btn("Copy", () => { if (_selectedProc != null) CopyAsync(new[] { _selectedProc }); }));
        btns.Children.Add(Btn("Close Process", ClosePid, "inactive"));

        var table = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        table.Children.Add(header);
        var scroll = new ScrollViewer { Content = _procList, MaxHeight = 320 }; Grid.SetRow(scroll, 1); table.Children.Add(scroll);
        Grid.SetRow(btns, 2); table.Children.Add(btns);

        return new ScrollViewer { Content = new StackPanel { Children = { top, filters, Card(table) } } };
    }

    private Control BuildDisk()
    {
        var left = new StackPanel { Width = 300, Children = { T("Disk", 13, Text, FontWeight.SemiBold), Left("DiskAvail"), Bar("DiskBar"),
            Line("Log Files", "DiskLog2", "#FF8C42"), Line("Others", "DiskOth2", "#32F18A"), Line("CKG Index Storage", "DiskCkg2", "#9B6BFF"), Line("Chat Snapshot Files", "DiskChat2", "#4ECDC4") } };
        var right = new StackPanel { Width = 380, Children = { T("Storage details", 13, Text, FontWeight.SemiBold), _diskCats } };
        return new ScrollViewer { Content = new WrapPanel { Children = { Card(left), Card(right) } } };
    }

    private Control BuildNetwork()
    {
        _netBtn.Click += async (_, _) => await DiagnoseNetworkAsync();
        var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(0, 0, 0, 10), Children = { _netBtn, _netStamp } };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,80,140,90,80,90,90"), Background = B("#202024"), Height = 24 };
        string[] cols = { "Domain", "Status", "Server IP", "Net Error", "Protocol", "Request", "Connect" };
        for (int i = 0; i < cols.Length; i++) { var t = T(cols[i], 11, Muted); Grid.SetColumn(t, i); t.Margin = new Thickness(6, 4); header.Children.Add(t); }
        return new ScrollViewer { Content = new StackPanel { Children = { top, header, _netList } } };
    }

    // ---- polling -----------------------------------------------------------------

    private async Task RefreshAsync()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            var (m, p, d) = await Task.Run(() => (SystemMetricsService.CollectOnce(), SystemMetricsService.GetProcessMetrics(), DiskUsageService.GetHIDEDiskBreakdown()));
            Apply(m, p, d);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Resources refresh failed: " + ex.Message); }
        finally { _polling = false; }
    }

    private static string Bytes(long b) => DiskUsageService.FormatBytes(b);
    private void Set(string k, string s) { if (_v.TryGetValue(k, out var t)) t.Text = s; }
    private void Fill(string k, double pct, double width) { if (_bars.TryGetValue(k, out var b)) b.Width = Math.Clamp(pct / 100.0 * width, 0, width); }

    private void Apply(SystemMetrics m, List<ProcessMetric> procs, List<DiskCategory> cats)
    {
        _m = m; _procs = procs;
        Set("CpuPct", $"{m.SystemCpuPercent:F0}%"); Set("MemPct", $"{m.SystemMemoryPercent:F0}%"); Set("DiskPct", $"{m.SystemDiskPercent:F0}%");
        foreach (var s in new[] { "", "2" })
        {
            Set("CpuIde" + s, $"{m.IdeBasicServiceCpu:F1}%"); Set("CpuTerm" + s, $"{m.UserTerminalCpu:F1}%"); Set("CpuExt" + s, $"{m.CommunityExtensionCpu:F1}%");
            Set("CpuOth" + s, $"{m.OthersCpu:F1}%"); Set("CpuNon" + s, $"{m.NonHIDECpu:F0}%");
            Set("MemIde" + s, Bytes(m.IdeBasicServiceMemory)); Set("MemTerm" + s, Bytes(m.UserTerminalMemory)); Set("MemExt" + s, Bytes(m.CommunityExtensionMemory));
            Set("MemOth" + s, Bytes(m.OthersMemory)); Set("MemNon" + s, Bytes(m.NonHIDEMemory));
        }
        long Of(string n) => cats.FirstOrDefault(c => c.Name == n)?.Bytes ?? 0;
        long others = Of("Others"), hideSum = cats.Where(c => c.Name != "Others").Sum(c => c.Bytes) + others;
        long nonHide = Math.Max(0, (m.DiskTotalBytes - m.DiskAvailableBytes) - hideSum);
        foreach (var s in new[] { "", "2" })
        {
            Set("DiskLog" + s, Bytes(Of("Log Files"))); Set("DiskOth" + s, Bytes(others)); Set("DiskCkg" + s, Bytes(Of("CKG Index Storage"))); Set("DiskChat" + s, Bytes(Of("Chat Snapshot Files")));
        }
        Set("DiskNon", Bytes(nonHide));
        Set("DiskAvail", $"{Bytes(m.DiskAvailableBytes)} free of {Bytes(m.DiskTotalBytes)}");
        Set("CpuName", m.ProcessorName);
        Set("MemTotal", Bytes(m.TotalPhysicalMemoryBytes) + " installed");
        Fill("CpuBar", m.SystemCpuPercent, 270); Fill("MemBar", m.SystemMemoryPercent, 270); Fill("DiskBar", m.SystemDiskPercent, 270);

        _diskCats.Children.Clear();
        foreach (var c in cats.OrderByDescending(c => c.Bytes))
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 4) };
            var name = T(c.Name, 11.5, Text); g.Children.Add(name);
            var sz = T(Bytes(c.Bytes), 11.5, Muted); Grid.SetColumn(sz, 1); g.Children.Add(sz);
            if (!string.IsNullOrEmpty(c.FolderPath) && Directory.Exists(c.FolderPath))
            {
                var open = new Button { Content = "Open", Padding = new Thickness(8, 2), Margin = new Thickness(8, 0, 0, 0), FontSize = 10, Classes = { "inactive" }, MinHeight = 0 };
                string path = c.FolderPath;
                open.Click += (_, _) => { try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { } };
                Grid.SetColumn(open, 2); g.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto)); g.Children.Add(open);
            }
            _diskCats.Children.Add(g);
        }
        RefreshProcs();
    }

    // ---- processes ---------------------------------------------------------------

    private List<ProcessMetric> _visibleProcs = new();

    private void RefreshProcs()
    {
        var list = _procs.Where(p => p.Category == _procFilter);
        if (_highOnly) list = list.Where(p => p.CpuPercent > 1.0 || p.PhysicalMemoryBytes > 100L * 1024 * 1024);
        _visibleProcs = list.OrderByDescending(p => p.CpuPercent).ThenByDescending(p => p.PhysicalMemoryBytes).ToList();
        _procList.Children.Clear();
        foreach (var p in _visibleProcs)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,90,120,80"), Margin = new Thickness(0, 1), Background = ReferenceEquals(_selectedProc?.Pid, p.Pid) ? B("#2A2D37") : Brushes.Transparent };
            g.Children.Add(T(p.Name, 11.5, Text));
            var c = T($"{p.CpuPercent:F1}", 11.5, Muted); Grid.SetColumn(c, 1); c.HorizontalAlignment = HorizontalAlignment.Right; g.Children.Add(c);
            var m = T(Bytes(p.PhysicalMemoryBytes), 11.5, Muted); Grid.SetColumn(m, 2); m.HorizontalAlignment = HorizontalAlignment.Right; g.Children.Add(m);
            var i = T(p.Pid.ToString(), 11.5, Muted); Grid.SetColumn(i, 3); i.HorizontalAlignment = HorizontalAlignment.Right; g.Children.Add(i);
            var proc = p;
            g.PointerPressed += (_, _) => { _selectedProc = proc; RefreshProcs(); };
            _procList.Children.Add(g);
        }
    }

    private async void CopyAsync(IEnumerable<ProcessMetric> procs)
    {
        var text = string.Join(Environment.NewLine, procs.Select(p => $"{p.Name}\t[{p.Pid}]\tCPU {p.CpuPercent:F1}%\t{Bytes(p.PhysicalMemoryBytes)}"));
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb) await cb.SetTextAsync(text);
    }

    private async void ClosePid()
    {
        var p = _selectedProc;
        if (p == null) return;
        if (!await ConfirmAsync($"Terminate {p.Name} (PID {p.Pid})?\nUnsaved work in that process will be lost.")) return;
        try { Process.GetProcessById(p.Pid).Kill(); _selectedProc = null; await RefreshAsync(); } catch { }
    }

    private async Task<bool> ConfirmAsync(string message)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner == null) return false;
        bool ok = false;
        var dlg = new Window { Title = "HIDE", Width = 440, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = B("#1F1F1F") };
        var yes = new Button { Content = "Proceed", Classes = { "primary" }, MinWidth = 84 };
        var no = new Button { Content = "Cancel", Classes = { "inactive" }, MinWidth = 84 };
        yes.Click += (_, _) => { ok = true; dlg.Close(); };
        no.Click += (_, _) => dlg.Close();
        dlg.Content = new StackPanel { Margin = new Thickness(20), Spacing = 18, Children = { new TextBlock { Text = message, Foreground = HIDE.Services.Theme.Brush("#FFFFFF"), TextWrapping = TextWrapping.Wrap },
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { yes, no } } } };
        await dlg.ShowDialog(owner);
        return ok;
    }

    // ---- diagnosis ---------------------------------------------------------------

    private void Diagnose(string trigger)
    {
        var metrics = SystemMetricsService.CollectOnce();
        var procs = SystemMetricsService.GetProcessMetrics().OrderByDescending(p => p.PhysicalMemoryBytes).ToList();
        var offenders = new List<ProcessMetric>();
        if (metrics.SystemMemoryPercent > 85) offenders.AddRange(procs.Where(p => p.Category == "Non-HIDE").Take(3));
        if (offenders.Count == 0) offenders.AddRange(procs.Take(2));

        long hideMem = metrics.IdeBasicServiceMemory + metrics.CommunityExtensionMemory + metrics.OthersMemory + metrics.UserTerminalMemory;
        string names = string.Join(", ", offenders.Select(o => $"\"{o.Name}\" (PID {o.Pid}, {Bytes(o.PhysicalMemoryBytes)} / {o.CpuPercent:F1}% CPU)").Take(3));
        string t1 = $"CPU is at {metrics.SystemCpuPercent:F0}%, memory at {metrics.SystemMemoryPercent:F0}% ({Bytes(metrics.TotalPhysicalMemoryBytes - metrics.AvailablePhysicalMemoryBytes)} of {Bytes(metrics.TotalPhysicalMemoryBytes)}), disk at {metrics.SystemDiskPercent:F0}%. "
                  + (metrics.SystemMemoryPercent > 85 ? "High memory pressure may be slowing the whole system." : "The resource balance looks healthy.");
        string t2 = $"HIDE uses {Bytes(hideMem)} in total. " + (metrics.SystemMemoryPercent > 85 ? $"The biggest consumers are outside HIDE: {names}." : "No dominant external consumer was found.");
        string summary = metrics.SystemMemoryPercent >= 85
            ? $"System memory is high at {metrics.SystemMemoryPercent:F1}%. HIDE itself uses {Bytes(hideMem)}; the main consumers are {names}."
            : $"System resources are healthy: CPU {metrics.SystemCpuPercent:F0}%, memory {metrics.SystemMemoryPercent:F0}%, disk {metrics.SystemDiskPercent:F0}%. No action needed.";

        var entry = new DiagnosisEntry
        {
            TriggeredBy = trigger, Timestamp = DateTime.Now, CpuPercent = metrics.SystemCpuPercent, MemoryPercent = metrics.SystemMemoryPercent, DiskPercent = metrics.SystemDiskPercent,
            Summary = summary,
            ThoughtProcess = new List<DiagnosisThoughtStep> { new() { Title = "Analyzing System Performance", Detail = t1 }, new() { Title = "Investigating Memory Use", Detail = t2 } },
            TopOffenders = offenders.Select(o => $"{o.Name} (PID {o.Pid}, {Bytes(o.PhysicalMemoryBytes)})").ToList(),
            OffenderPids = offenders.Select(o => o.Pid).ToList(), Status = "completed",
        };
        DiagnosisHistoryService.Append(entry);
        ShowDiagnosis(entry);
        RefreshHistory();
    }

    private void ShowDiagnosis(DiagnosisEntry e)
    {
        _current = e;
        _diagCard.IsVisible = true;
        _diagBox.Children.Clear();
        _diagBox.Children.Add(T($"AI Diagnosis Result · Triggered by {e.TriggeredBy}", 13, Text, FontWeight.SemiBold));
        _diagBox.Children.Add(T($"{DiagnosisHistoryService.FormatRelative(e.Timestamp)} · {e.Timestamp:M/d/yyyy, h:mm:ss tt} · CPU {e.CpuPercent:F0}% · Memory {e.MemoryPercent:F0}% · Disk {e.DiskPercent:F0}%", 11, Muted));
        foreach (var s in e.ThoughtProcess)
        {
            _diagBox.Children.Add(T(s.Title, 12, Text, FontWeight.SemiBold));
            var d = T(s.Detail, 11.5, B("#B0B0B8")); d.TextWrapping = TextWrapping.Wrap; _diagBox.Children.Add(d);
        }
        var sum = T(e.Summary, 12.5, Text); sum.TextWrapping = TextWrapping.Wrap; sum.Margin = new Thickness(0, 6); _diagBox.Children.Add(sum);

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Btn("Re-Diagnose", () => Diagnose("MANUAL"), "inactive"));
        if (e.OffenderPids.Count > 0) row.Children.Add(Btn("One-Click Optimization", () => Optimize(e), "secondary"));
        _diagBox.Children.Add(row);
    }

    private async void Optimize(DiagnosisEntry e)
    {
        if (e.OffenderPids.Count == 0) return;
        if (!await ConfirmAsync("These processes will be terminated:\n\n" + string.Join("\n", e.TopOffenders) + "\n\nThey can only be brought back by restarting the applications. Proceed?")) return;
        int killed = 0;
        foreach (var pid in e.OffenderPids) { try { Process.GetProcessById(pid).Kill(); killed++; } catch { } }
        _diagBox.Children.Add(T($"Optimization completed. Terminated {killed} process(es).", 11.5, Green));
        await RefreshAsync();
    }

    private void RefreshHistory()
    {
        _history.Children.Clear();
        var list = DiagnosisHistoryService.Load();
        if (list.Count == 0) { _history.Children.Add(T("No diagnosis history yet. Run AI Diagnose to generate a report.", 11.5, B("#5A5A66"))); return; }
        foreach (var e in list.Take(6))
        {
            var s = new StackPanel { Spacing = 4 };
            s.Children.Add(T($"Triggered by {e.TriggeredBy} · {DiagnosisHistoryService.FormatRelative(e.Timestamp)} · CPU {e.CpuPercent:F0}% · Memory {e.MemoryPercent:F0}% · Disk {e.DiskPercent:F0}%", 10.5, Muted));
            var sum = T(e.Summary, 11.5, B("#CCCCD6")); sum.TextWrapping = TextWrapping.Wrap; s.Children.Add(sum);
            var card = Card(s); card.Cursor = new Cursor(StandardCursorType.Hand); card.Margin = new Thickness(0, 0, 0, 8);
            var entry = e; card.PointerPressed += (_, _) => ShowDiagnosis(entry);
            _history.Children.Add(card);
        }
    }

    // ---- network -----------------------------------------------------------------

    private static string StampPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HIDE", "resources", "lastNetworkDiagnosed.txt");

    private void LoadNetStamp()
    {
        try { if (File.Exists(StampPath) && DateTime.TryParse(File.ReadAllText(StampPath), out var dt)) _netStamp.Text = $"Last Diagnosed {dt:yyyy-MM-dd HH:mm:ss}"; } catch { }
    }

    private async Task DiagnoseNetworkAsync()
    {
        _netBtn.IsEnabled = false; _netBtn.Content = "Diagnosing...";
        try
        {
            _netResults = await NetworkDiagnosticsService.DiagnoseAllAsync();
            BuildNet();
            _netStamp.Text = $"Last Diagnosed {DateTime.Now:yyyy-MM-dd HH:mm:ss}";
            try { Directory.CreateDirectory(Path.GetDirectoryName(StampPath)!); File.WriteAllText(StampPath, DateTime.Now.ToString("o")); } catch { }
        }
        finally { _netBtn.IsEnabled = true; _netBtn.Content = "Diagnose Network"; }
    }

    private void BuildNet()
    {
        _netList.Children.Clear();
        foreach (var r in _netResults)
        {
            bool ok = r.Status == "success";
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,80,140,90,80,90,90"), Margin = new Thickness(0, 2) };
            void Cell(int col, string s, IBrush? fg = null) { var t = T(s, 11.5, fg ?? B("#B4B4BE")); t.Margin = new Thickness(6, 3); Grid.SetColumn(t, col); g.Children.Add(t); }
            Cell(0, (r.Expanded ? "⌄ " : "› ") + r.Domain, Text);
            Cell(1, r.Status, ok ? Green : Brushes.IndianRed); Cell(2, r.ServerIp); Cell(3, r.NetError, Muted); Cell(4, r.Protocol, Muted);
            Cell(5, $"{r.RequestTimeMs}ms"); Cell(6, $"{r.ConnectTimeMs}ms");

            var inner = new StackPanel { Children = { g } };
            if (r.Expanded)
            {
                var d = new StackPanel { Margin = new Thickness(24, 4, 8, 8), Spacing = 2 };
                foreach (var line in new[]
                {
                    $"DNS resolve: {r.DnsResolveTimeMs}ms  ·  Connect: {r.ConnectTimeMs}ms  ·  TLS handshake: {r.TlsHandshakeTimeMs}ms  ·  Request: {r.RequestTimeMs}ms",
                    $"HTTP status: {r.HttpStatusCode}  ·  Sent {r.SentBytes} B  ·  Received {r.ReceivedBytes} B",
                    $"Certificate: {r.CertIssuer} → {r.CertSubject}  ({r.CertValidFrom} – {r.CertValidTo})",
                    $"Resolved: {r.DnsResolvedIp}",
                }) { var t = T(line, 11, Muted); t.TextWrapping = TextWrapping.Wrap; d.Children.Add(t); }
                inner.Children.Add(d);
            }
            var card = Card(inner); card.Padding = new Thickness(0, 4); card.Margin = new Thickness(0, 0, 0, 6); card.Cursor = new Cursor(StandardCursorType.Hand);
            var res = r; card.PointerPressed += (_, _) => { res.Expanded = !res.Expanded; BuildNet(); };
            _netList.Children.Add(card);
        }
    }
}
