using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HIDE.Services;

namespace HIDE.Views.Viewers;

/// <summary>
/// Archive browser for .zip / .jar / .apk and ISO 9660 images (ported from ArchiveViewerView): browse folders, filter by name,
/// extract everything or a selection, and open a file straight from the archive in the editor.
/// </summary>
public sealed class ArchiveViewerView : UserControl
{
    private sealed record Row(string Name, bool IsFolder, string FullName, string Size, string Packed, string Type, string Modified, string Crc32);

    private readonly string _path;
    private readonly bool _isIso;
    private readonly Action<string> _openFile;
    private List<ArchiveEntryModel> _all = new();
    private string _current = "";                    // virtual folder, "" or "a/b/"

    private readonly ListBox _list = new() { SelectionMode = SelectionMode.Multiple, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly WrapPanel _crumbs = new() { Margin = new Thickness(12, 4) };
    private readonly TextBox _find = new() { Width = 180, MinHeight = 0, Padding = new Thickness(6, 3), Watermark = "Filter…", Margin = new Thickness(6, 0) };
    private readonly TextBlock _status = new() { Foreground = HIDE.Services.Theme.Brush("#AAAAAA"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _format = new() { Foreground = HIDE.Services.Theme.Brush("#666672"), FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center };

    public ArchiveViewerView(string path, Action<string> openFile)
    {
        _path = path;
        _openFile = openFile;
        _isIso = path.EndsWith(".iso", StringComparison.OrdinalIgnoreCase);
        Background = HIDE.Services.Theme.Brush("#181818");

        Button Tool(string text, Action click)
        {
            var b = new Button { Content = text, Padding = new Thickness(10, 3), MinHeight = 0, Margin = new Thickness(0, 0, 6, 0), Classes = { "inactive" } };
            b.Click += (_, _) => click();
            return b;
        }
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 6) };
        bar.Children.Add(Tool("Extract All", () => _ = ExtractAsync(_all.Where(e => !e.IsFolder).ToList())));
        bar.Children.Add(Tool("Extract Selected", () => _ = ExtractSelectedAsync()));
        bar.Children.Add(Tool("View", ViewSelected));
        bar.Children.Add(_find);
        bar.Children.Add(Tool("Refresh", Reload));
        _find.TextChanged += (_, _) => Navigate(_current);

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,90,90,90,150,90"), Background = HIDE.Services.Theme.Brush("#202024"), Height = 22 };
        string[] cols = { "Name", "Size", "Packed", "Type", "Modified", "CRC32" };
        for (int i = 0; i < cols.Length; i++)
        {
            var t = new TextBlock { Text = cols[i], Foreground = HIDE.Services.Theme.Brush("#8A8E9B"), FontSize = 11, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0) };
            Grid.SetColumn(t, i);
            header.Children.Add(t);
        }

        _list.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<Row>((r, _) =>
        {
            if (r == null) return new Panel();   // the list recycles rows while its source is being replaced
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,90,90,90,150,90"), Background = Brushes.Transparent };
            void Cell(int c, string s, IBrush? fg = null) { var t = new TextBlock { Text = s, Foreground = fg ?? HIDE.Services.Theme.Brush("#CCCCCC"), FontSize = 12, Margin = new Thickness(8, 3), TextTrimming = TextTrimming.CharacterEllipsis }; Grid.SetColumn(t, c); g.Children.Add(t); }
            Cell(0, (r!.IsFolder ? "📁  " : "📄  ") + r.Name, r.IsFolder ? HIDE.Services.Theme.Brush("#32F18A") : null);
            Cell(1, r.Size); Cell(2, r.Packed); Cell(3, r.Type); Cell(4, r.Modified); Cell(5, r.Crc32);
            return g;
        });
        _list.DoubleTapped += (_, _) =>
        {
            if (_list.SelectedItem is not Row r) return;
            if (r.IsFolder) { _find.Text = ""; Navigate(r.FullName); } else OpenEntry(r.FullName);
        };

        var footer = new Border { Background = HIDE.Services.Theme.Brush("#202024"), Padding = new Thickness(10, 3), Child = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { _status, _format } } };
        Grid.SetColumn(_format, 1);

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        DockPanel.SetDock(_crumbs, Dock.Top);
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(bar); root.Children.Add(_crumbs); root.Children.Add(header); root.Children.Add(footer); root.Children.Add(_list);
        Content = root;

        Reload();
    }

    // ---- menu access (XoArx) ----
    public void ExtractAllNow() => _ = ExtractAsync(_all.Where(e => !e.IsFolder).ToList());
    public void ExtractSelectedNow() => _ = ExtractSelectedAsync();
    public void ViewSelectedNow() => ViewSelected();
    public void RefreshNow() => Reload();

    private void Reload()
    {
        _all.Clear();
        try
        {
            if (_isIso)
            {
                _format.Text = "ISO 9660 DISC IMAGE";
                _all = IsoReader.ReadEntries(_path);
            }
            else
            {
                _format.Text = Path.GetExtension(_path).ToLowerInvariant() switch { ".jar" => "JAVA ARCHIVE (.JAR)", ".apk" => "ANDROID PACKAGE (.APK)", _ => "ZIP ARCHIVE" };
                using var zip = ZipFile.OpenRead(_path);
                foreach (var e in zip.Entries)
                    _all.Add(new ArchiveEntryModel
                    {
                        FullName = e.FullName, Name = e.Name, Size = e.Length, Packed = e.CompressedLength, Modified = e.LastWriteTime.DateTime,
                        Crc32 = e.Crc32.ToString("X8"), IsFolder = string.IsNullOrEmpty(e.Name) || e.FullName.EndsWith('/'),
                    });
            }
        }
        catch (Exception ex) { _status.Text = "Failed to read archive: " + ex.Message; }
        Navigate(_current);
    }

    private static string Fmt(long b) => b < 1024 ? b + " B" : b < 1024 * 1024 ? (b / 1024.0).ToString("0.#") + " KB" : b < 1024L * 1024 * 1024 ? (b / 1048576.0).ToString("0.#") + " MB" : (b / 1073741824.0).ToString("0.##") + " GB";

    private void Navigate(string folder)
    {
        _current = folder;
        string filter = _find.Text?.Trim() ?? "";
        var rows = new List<Row>();
        if (folder.Length > 0) rows.Add(new Row("..", true, ParentOf(folder), "", "", "Folder", "", ""));

        var seen = new HashSet<string>();
        foreach (var e in _all)
        {
            if (!e.FullName.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) continue;
            string rel = e.FullName[folder.Length..];
            if (rel.Length == 0) continue;
            int slash = rel.IndexOf('/');
            if (slash >= 0)
            {
                string name = rel[..slash];
                if (seen.Add(name) && (filter.Length == 0 || name.Contains(filter, StringComparison.OrdinalIgnoreCase)))
                    rows.Add(new Row(name, true, folder + name + "/", "", "", "Folder", "", ""));
            }
            else if (!e.IsFolder && (filter.Length == 0 || e.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)))
                rows.Add(new Row(e.Name, false, e.FullName, Fmt(e.Size), Fmt(e.Packed), Path.GetExtension(e.Name),
                    e.Modified != DateTime.MinValue ? e.Modified.ToString("yyyy-MM-dd HH:mm") : "-", e.Crc32));
        }
        _list.ItemsSource = rows.OrderBy(r => r.Name != "..").ThenBy(r => !r.IsFolder).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        _status.Text = $"{rows.Count(r => !r.IsFolder)} file(s) here · {_all.Count(e => !e.IsFolder)} in archive";
        BuildCrumbs();
    }

    private static string ParentOf(string folder)
    {
        var t = folder.TrimEnd('/');
        int i = t.LastIndexOf('/');
        return i < 0 ? "" : t[..(i + 1)];
    }

    private void BuildCrumbs()
    {
        _crumbs.Children.Clear();
        void Crumb(string text, string target)
        {
            var b = new Button { Content = text, Padding = new Thickness(6, 1), MinHeight = 0, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = HIDE.Services.Theme.Brush("#32F18A") };
            b.Click += (_, _) => { _find.Text = ""; Navigate(target); };
            _crumbs.Children.Add(b);
            _crumbs.Children.Add(new TextBlock { Text = "›", Foreground = HIDE.Services.Theme.Brush("#808080"), VerticalAlignment = VerticalAlignment.Center });
        }
        Crumb(Path.GetFileName(_path), "");
        string acc = "";
        foreach (var part in _current.Split('/', StringSplitOptions.RemoveEmptyEntries)) { acc += part + "/"; Crumb(part, acc); }
    }

    // ---- extraction ----------------------------------------------------------------

    private IStorageProvider Storage() => TopLevel.GetTopLevel(this)!.StorageProvider;

    private async System.Threading.Tasks.Task ExtractSelectedAsync()
    {
        var picked = _list.SelectedItems?.OfType<Row>().Where(r => r.Name != "..").ToList() ?? new();
        if (picked.Count == 0) { _status.Text = "Select files or folders to extract."; return; }
        var entries = new List<ArchiveEntryModel>();
        foreach (var r in picked)
            entries.AddRange(r.IsFolder ? _all.Where(e => !e.IsFolder && e.FullName.StartsWith(r.FullName, StringComparison.OrdinalIgnoreCase))
                                        : _all.Where(e => e.FullName.Equals(r.FullName, StringComparison.OrdinalIgnoreCase)));
        await ExtractAsync(entries);
    }

    private async System.Threading.Tasks.Task ExtractAsync(List<ArchiveEntryModel> entries)
    {
        if (entries.Count == 0) { _status.Text = "Nothing to extract."; return; }
        var folders = await Storage().OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Extract to…", AllowMultiple = false });
        if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } dest) return;
        _status.Text = "Extracting…";
        try
        {
            int n = await System.Threading.Tasks.Task.Run(() => ExtractTo(entries, dest));
            _status.Text = $"Extracted {n} file(s) to {Path.GetFileName(dest.TrimEnd('\\', '/'))}";
        }
        catch (Exception ex) { _status.Text = "Failed to extract: " + ex.Message; }
    }

    /// <summary>Writes the entries under <paramref name="dest"/>, refusing any name that would land outside it (zip-slip).</summary>
    private int ExtractTo(List<ArchiveEntryModel> entries, string dest)
    {
        string root = Path.GetFullPath(dest).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        int count = 0;
        ZipArchive? zip = _isIso ? null : ZipFile.OpenRead(_path);
        try
        {
            foreach (var e in entries)
            {
                if (e.IsFolder) continue;
                string target = Path.GetFullPath(Path.Combine(dest, e.FullName.Replace('/', Path.DirectorySeparatorChar)));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (_isIso) IsoReader.ExtractFile(_path, e.Offset, e.Size, target);
                else if (zip!.GetEntry(e.FullName) is { } ze) ze.ExtractToFile(target, true);
                else continue;
                count++;
            }
        }
        finally { zip?.Dispose(); }
        return count;
    }

    // ---- open a file from inside the archive ----------------------------------------

    private void ViewSelected()
    {
        if (_list.SelectedItem is Row { IsFolder: false } r) OpenEntry(r.FullName);
        else _status.Text = "No file selected to view.";
    }

    private void OpenEntry(string fullName)
    {
        try
        {
            var model = _all.FirstOrDefault(e => e.FullName.Equals(fullName, StringComparison.OrdinalIgnoreCase));
            if (model == null) return;
            string dir = Path.Combine(Path.GetTempPath(), "HIDE", "ArchiveView", Path.GetFileNameWithoutExtension(_path));
            Directory.CreateDirectory(dir);
            string temp = Path.Combine(dir, Path.GetFileName(model.Name));    // GetFileName drops any path part an archive might smuggle in
            if (File.Exists(temp)) File.Delete(temp);
            ExtractTo(new List<ArchiveEntryModel> { model }, dir);
            string extracted = Path.Combine(dir, model.FullName.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(extracted)) _openFile(extracted);
        }
        catch (Exception ex) { _status.Text = "Failed to extract and view file: " + ex.Message; }
    }
}
