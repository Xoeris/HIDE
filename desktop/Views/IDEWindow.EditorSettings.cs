using System;
using System.IO;
using HIDE.Services;

namespace HIDE.Views;

/// <summary>Editor appearance settings (ported from IDEWindow.Editor.Appearance).</summary>
public partial class IDEWindow
{
    private void ApplyEditorAppearance()
    {
        if (_editor == null) return;
        string family = SettingsService.GetString(SettingsService.Keys.EditorFontFamily, EditorFonts.Default);
        int comma = family.IndexOf(',');
        if (comma > 0) family = family.Substring(0, comma).Trim().Trim('\'', '"');
        if (string.IsNullOrWhiteSpace(family)) family = EditorFonts.Default;

        double size = SettingsService.GetDouble(SettingsService.Keys.EditorFontSize, 10.5);
        if (size <= 0) size = 10.5;
        double scale = Math.Clamp(SettingsService.GetDouble(SettingsService.Keys.EditorFontScale, 1.0), 0.5, 4.0);
        int tab = SettingsService.GetInt(SettingsService.Keys.EditorTabSize, 4);
        if (tab <= 0) tab = 4;

        bool wrap = SettingsService.GetBool(SettingsService.Keys.EditorWordWrap, false);
        _editor.ApplyAppearance(family, (float)(size * scale), tab, wrap);
        _editor2?.ApplyAppearance(family, (float)(size * scale), tab, wrap);
    }

    private void ZoomEditor(double delta)
    {
        double scale = SettingsService.GetDouble(SettingsService.Keys.EditorFontScale, 1.0);
        scale = delta == 0 ? 1.0 : Math.Clamp(Math.Round(scale + delta, 2), 0.5, 4.0);
        SettingsService.Set(SettingsService.Keys.EditorFontScale, scale);
        ApplyEditorAppearance();
        StatusText.Text = $"Editor zoom {(int)Math.Round(scale * 100)}%";
    }

    private void ToggleWordWrap()
    {
        bool on = !SettingsService.GetBool(SettingsService.Keys.EditorWordWrap, false);
        SettingsService.Set(SettingsService.Keys.EditorWordWrap, on);
        ApplyEditorAppearance();
        StatusText.Text = on ? "Word wrap on" : "Word wrap off";
    }

    private void OpenSettingsFile()
    {
        try
        {
            if (!File.Exists(SettingsService.FilePath)) SettingsService.Set(SettingsService.Keys.EditorTabSize, SettingsService.GetInt(SettingsService.Keys.EditorTabSize, 4));
            OpenDocument(SettingsService.FilePath, preview: false);
        }
        catch (Exception ex) { StatusText.Text = "Cannot open settings: " + ex.Message; }
    }
}
