using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using HIDE.AI.ModelManager;

namespace HIDE.Views;

/// <summary>The "+ Add Models..." footer of the model picker: copies .gguf / .xesc files into the managed models folder (ported from the WPF Import Model action).</summary>
public partial class IDEWindow
{
    private bool _isImportingModels;

    /// <summary>Appends the separator and the "+ Add Models..." button at the bottom of the model list.</summary>
    private void AppendImportFooter()
    {
        var s = Assistant;
        s.AIModelListPanel.Children.Add(new Border { Height = 1, Background = HIDE.Services.Theme.Brush("#333333"), Margin = new Thickness(8, 6, 8, 6) });
        var add = new Button
        {
            Content = "+ Add Models...",
            Classes = { "accentFlat" },
            Margin = new Thickness(8, 0, 8, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        ToolTip.SetTip(add, "Import .gguf / .xesc model files into the managed models folder");
        add.Click += (_, _) => _ = ImportModelsAsync();
        s.AIModelListPanel.Children.Add(add);
    }

    private async Task ImportModelsAsync()
    {
        if (_modelRegistry == null || _isImportingModels) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import Model",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Supported models (*.gguf, *.xesc)") { Patterns = new[] { "*.gguf", "*.xesc" } },
                new FilePickerFileType("GGUF model") { Patterns = new[] { "*.gguf" } },
                new FilePickerFileType("Xalme model") { Patterns = new[] { "*.xesc" } },
                FilePickerFileTypes.All,
            },
        });
        var paths = files.Select(f => f.TryGetLocalPath()).Where(p => !string.IsNullOrEmpty(p)).Cast<string>().ToList();
        if (paths.Count == 0) return;

        await ImportModelFilesAsync(paths);
    }

    /// <summary>Copies the files into the models folder, rescans, and selects the first imported model.</summary>
    internal async Task ImportModelFilesAsync(System.Collections.Generic.IReadOnlyList<string> sources)
    {
        if (_modelRegistry == null || _isImportingModels) return;
        Assistant.AIModelToggleBtn.IsChecked = false;   // close the popup first
        _isImportingModels = true;
        try
        {
            // Whichever folder the registry actually resolved to at startup - see ResolveModelsBaseDir()
            // in IDEWindow.AI.cs (install dir if writable, %APPDATA%\HIDE otherwise).
            string modelsDir = _modelRegistry.ModelsDir;
            Directory.CreateDirectory(modelsDir);

            string? firstId = null;
            int imported = 0;
            foreach (string src in sources)
            {
                try
                {
                    string dest = Path.Combine(modelsDir, Path.GetFileName(src));
                    if (!string.Equals(Path.GetFullPath(dest), Path.GetFullPath(src), StringComparison.OrdinalIgnoreCase))
                    {
                        StatusText.Text = $"Importing {Path.GetFileName(src)}...";
                        await Task.Run(() => File.Copy(src, dest, overwrite: true));
                    }
                    firstId ??= Path.GetFileName(dest).ToLowerInvariant();
                    imported++;
                }
                catch (Exception ex)
                {
                    StatusText.Text = $"Failed to import {Path.GetFileName(src)}: {ex.Message}";
                }
            }
            if (imported == 0) return;

            _modelRegistry.ScanLocalModels();
            RefreshModelList();
            SettingsView.NotifyModelsChanged();

            var added = firstId != null ? _modelRegistry.GetModel(firstId) : null;
            if (added != null) SelectModel(added);   // selecting it loads it
            StatusText.Text = imported == 1 ? $"Imported {firstId}." : $"Imported {imported} models.";
        }
        finally { _isImportingModels = false; }
    }
}
