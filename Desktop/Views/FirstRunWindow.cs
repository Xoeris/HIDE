using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Animation;
using HIDE.AI.Xalme;
using HIDE.Services;

namespace HIDE.Views;

/// <summary>
/// First-run wizard (ported from the WPF FirstRunWindow): Welcome, Editor, Import, Keymap, default shell. Every choice is written to
/// <see cref="SettingsService"/> straight away, and finishing (or closing) marks the first run as done so it is not shown again.
/// The theme screen is left out on purpose: the Avalonia build has only the dark theme.
/// </summary>
public sealed class FirstRunWindow : Window
{
    public const string FirstRunKey = "app.isFirstRun";

    private static readonly IBrush Accent = HIDE.Services.Theme.Brush("#FFC94A");
    private static readonly IBrush TextPrimary = HIDE.Services.Theme.Brush("#EDEDED");
    private static readonly IBrush TextSecondary = HIDE.Services.Theme.Brush("#8A8A96");
    private static readonly IBrush Card = HIDE.Services.Theme.Brush("#26262E");
    private static readonly IBrush Ok = HIDE.Services.Theme.Brush("#2ECC71");

    private readonly Border _stage = new() { MinWidth = 480, MinHeight = 380, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _dots = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 6, Margin = new Thickness(0, 30, 0, 0) };
    private readonly List<Func<Control>> _screens = new();
    private int _index = -1;
    private bool _switching, _finished;

    private ComboBox? _importChoice, _keymapChoice;
    private TextBlock? _importStatus, _xcuStatus;

    /// <summary>Raised once, when the wizard ends (finished, skipped past the last screen, or the window was closed).</summary>
    public event Action? Completed;

    public FirstRunWindow()
    {
        Title = "Welcome to HIDE";
        Width = 1000; Height = 700;
        Background = HIDE.Services.Theme.Brush("#141418");
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        // No system frame: the wizard draws its own title bar with only Minimize and Close, and has a fixed size.
        WindowDecorations = WindowDecorations.None;
        CanResize = false;

        _screens.Add(WelcomeScreen);
        _screens.Add(EditorScreen);
        _screens.Add(ImportScreen);
        _screens.Add(KeymapScreen);
        _screens.Add(XcuScreen);

        _stage.Transitions = new Transitions { new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(170) } };
        for (int i = 0; i < _screens.Count; i++)
        {
            int target = i;
            var dot = new Border { Height = 8, Width = 8, CornerRadius = new CornerRadius(4), Cursor = new Cursor(StandardCursorType.Hand), Background = TextSecondary };
            dot.PointerPressed += async (_, _) => await GoToAsync(target);
            _dots.Children.Add(dot);
        }

        Content = new Border
        {
            BorderThickness = new Thickness(1),
            [PanelGradient.EnabledProperty] = true,
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("37.5,*"),
                Children =
                {
                    BuildTitleBar(),
                    new StackPanel { [Grid.RowProperty] = 1, VerticalAlignment = VerticalAlignment.Center, Children = { _stage, _dots } },
                },
            },
        };

        Opened += async (_, _) => { WindowFrame.Square(this); await GoToAsync(0); };
        Closed += (_, _) => Finish();
    }

    private Control BuildTitleBar()
    {
        var caption = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), Spacing = 8, IsHitTestVisible = false,
            Children =
            {
                new SvgIcon { Source = "resources/svgs/xoeris_hide.svg", Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = "HIDE Setup", Foreground = HIDE.Services.Theme.Brush("#E0E0E8"), FontWeight = FontWeight.SemiBold, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center },
            },
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, [Grid.ColumnProperty] = 1 };
        buttons.Children.Add(CaptionButton("M0,0 M10,10 M0,5 L10,5", "#2A2A32", () => WindowState = WindowState.Minimized));
        buttons.Children.Add(CaptionButton("M0,0 L10,10 M10,0 L0,10", "#E81123", Close));

        var bar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Background = HIDE.Services.Theme.Brush("#181818"),
            Children = { caption, buttons },
        };
        bar.PointerPressed += (_, e) => { if (e.Source is not Avalonia.Controls.Shapes.Path && e.GetCurrentPoint(bar).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };
        return new Border { BorderBrush = HIDE.Services.Theme.Brush("#2B2B2B"), BorderThickness = new Thickness(0, 0, 0, 1), Child = bar };
    }

    private static Control CaptionButton(string glyph, string hover, Action click)
    {
        var path = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(glyph), Stroke = HIDE.Services.Theme.Brush("#AAAAAA"), StrokeThickness = 1.2, Width = 10, Height = 10, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        var b = new Border { Width = 46, Background = Brushes.Transparent, Child = path, Cursor = new Cursor(StandardCursorType.Arrow) };
        b.PointerEntered += (_, _) => { b.Background = new SolidColorBrush(Color.Parse(hover)); path.Stroke = HIDE.Services.Theme.Brush("#FFFFFF"); };
        b.PointerExited += (_, _) => { b.Background = Brushes.Transparent; path.Stroke = HIDE.Services.Theme.Brush("#AAAAAA"); };
        b.PointerReleased += (_, e) => { if (b.IsPointerOver) click(); };
        return b;
    }

    // ---- navigation -----------------------------------------------------------------

    private async Task GoToAsync(int index)
    {
        if (_switching || index == _index) return;
        if (index >= _screens.Count) { Close(); return; }
        _switching = true;
        if (_index >= 0) { _stage.Opacity = 0; await Task.Delay(180); }
        _index = index;
        _stage.Child = _screens[index]();
        for (int i = 0; i < _dots.Children.Count; i++)
        {
            var d = (Border)_dots.Children[i];
            d.Width = i == index ? 24 : 8;
            d.Background = i == index ? Accent : TextSecondary;
        }
        _stage.Opacity = 1;
        _switching = false;
    }

    private Task NextAsync() => GoToAsync(_index + 1);

    /// <summary>Marks the first run done and reports completion once. The caller opens the main window from <see cref="Completed"/>.</summary>
    private void Finish()
    {
        if (_finished) return;
        _finished = true;
        SettingsService.Set(FirstRunKey, false);
        Completed?.Invoke();
    }

    // ---- building blocks -------------------------------------------------------------

    private static TextBlock Title1(string text, double size = 22) =>
        new() { Text = text, FontSize = size, FontWeight = FontWeight.Bold, Foreground = TextPrimary, HorizontalAlignment = HorizontalAlignment.Center };

    private static TextBlock Sub(string text) =>
        new() { Text = text, FontSize = 13, Foreground = TextSecondary, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };

    private static Button Primary(string text, Func<Task> click)
    {
        var b = new Button { Content = text, Width = 280, HorizontalContentAlignment = HorizontalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Classes = { "primary" } };
        b.Click += async (_, _) => await click();
        return b;
    }

    private TextBlock SkipLink()
    {
        var t = new TextBlock { Text = "Skip", FontSize = 12, Foreground = TextSecondary, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 15, 0, 0), Cursor = new Cursor(StandardCursorType.Hand) };
        t.PointerPressed += async (_, _) => await NextAsync();
        return t;
    }

    private static StackPanel Page(params Control[] children)
    {
        var p = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        foreach (var c in children) p.Children.Add(c);
        return p;
    }

    private static ComboBox Combo(double width, string[] items, int selected)
    {
        var c = new ComboBox { Width = width, HorizontalAlignment = HorizontalAlignment.Center, ItemsSource = items, SelectedIndex = selected, Margin = new Thickness(0, 0, 0, 10) };
        return c;
    }

    private static Control Row(string label, Control editor, double width = 380)
    {
        var g = new Grid { Width = width, ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 12) };
        g.Children.Add(new TextBlock { Text = label, Foreground = TextPrimary, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(editor, 1);
        g.Children.Add(editor);
        return g;
    }

    // ---- screens ------------------------------------------------------------------

    private Control WelcomeScreen() => Page(
        new SvgIcon { Source = "resources/svgs/xoeris_hide.svg", Width = 110, Height = 110, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 32) },
        Title1("Welcome to HIDE", 26),
        new Border { Height = 50 },
        Primary("Get Started", NextAsync));

    private Control EditorScreen()
    {
        var size = new NumericUpDown { Minimum = 8, Maximum = 48, Increment = 1, FormatString = "0", Width = 120, Value = (decimal)SettingsService.GetDouble("editor.fontSize", 14) };
        size.ValueChanged += (_, e) => { if (e.NewValue is decimal v) SettingsService.Set("editor.fontSize", (double)v); };
        var tab = new NumericUpDown { Minimum = 1, Maximum = 16, Increment = 1, FormatString = "0", Width = 120, Value = (decimal)SettingsService.GetDouble("editor.tabSize", 4) };
        tab.ValueChanged += (_, e) => { if (e.NewValue is decimal v) SettingsService.Set("editor.tabSize", (double)v); };
        var wrap = new ToggleSwitch { IsChecked = SettingsService.GetBool("editor.wordWrap", false), OnContent = "", OffContent = "" };
        wrap.IsCheckedChanged += (_, _) => SettingsService.Set("editor.wordWrap", wrap.IsChecked == true);

        return Page(
            Title1("Set up the editor"),
            new Border { Height = 10 },
            Sub("You can change all of this later in Settings"),
            new Border { Height = 36 },
            Row("Font size", size), Row("Tab size", tab), Row("Word wrap", wrap),
            new Border { Height = 24 },
            Primary("Continue", NextAsync));
    }

    private Control ImportScreen()
    {
        _importChoice = Combo(280, new[] { "Import from VS Code", "No import" }, 0);
        _importStatus = new TextBlock { FontSize = 11, Foreground = Accent, TextWrapping = TextWrapping.Wrap, Width = 280, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 12), MinHeight = 16 };
        return Page(
            Title1("Preferences"),
            new Border { Height = 10 },
            Sub("Bring your font, tab size and word wrap over from VS Code"),
            new Border { Height = 36 },
            _importChoice,
            _importStatus,
            Primary("Import and Continue", ImportAsync),
            SkipLink());
    }

    private async Task ImportAsync()
    {
        if (_importChoice?.SelectedIndex == 0)
        {
            var (ok, message) = ImportFromVsCode();
            if (_importStatus != null) { _importStatus.Text = message; _importStatus.Foreground = ok ? Ok : Accent; }
            if (ok) await Task.Delay(900);
        }
        await NextAsync();
    }

    /// <summary>Copies editor.fontSize / fontFamily / tabSize / wordWrap from VS Code's (or Insiders') user settings.json.</summary>
    private static (bool ok, string message) ImportFromVsCode()
    {
        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var dir = Path.Combine(appData, "Code", "User");
            if (!Directory.Exists(dir)) dir = Path.Combine(appData, "Code - Insiders", "User");
            if (!Directory.Exists(dir)) return (false, "VS Code not found. Continuing with defaults.");

            var file = Path.Combine(dir, "settings.json");
            if (!File.Exists(file)) return (true, "VS Code found, but it has no custom settings. Nothing to import.");

            using var doc = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = doc.RootElement;
            int copied = 0;
            if (root.TryGetProperty("editor.fontSize", out var fs) && fs.ValueKind == JsonValueKind.Number) { SettingsService.Set("editor.fontSize", fs.GetDouble()); copied++; }
            if (root.TryGetProperty("editor.tabSize", out var ts) && ts.ValueKind == JsonValueKind.Number) { SettingsService.Set("editor.tabSize", ts.GetDouble()); copied++; }
            if (root.TryGetProperty("editor.fontFamily", out var ff) && ff.ValueKind == JsonValueKind.String) { SettingsService.Set("editor.fontFamily", ff.GetString() ?? ""); copied++; }
            if (root.TryGetProperty("editor.wordWrap", out var ww))
            {
                bool? wrap = ww.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, JsonValueKind.String => ww.GetString() != "off", _ => null };
                if (wrap != null) { SettingsService.Set("editor.wordWrap", wrap.Value); copied++; }
            }
            SettingsService.Set("importedFrom", "VSCode");
            return (true, copied == 0 ? "VS Code settings found, but none of the supported ones were set." : $"Imported {copied} setting{(copied == 1 ? "" : "s")} from VS Code.");
        }
        catch (Exception ex) { return (false, "Import error: " + ex.Message); }
    }

    private Control KeymapScreen()
    {
        _keymapChoice = Combo(400, new[] { "HIDE", "VS Code compatibility" },
            SettingsService.GetString("keybindings.keymap", "xoeris-default") == "vscode-compat" ? 1 : 0);
        return Page(
            Title1("Keybindings"),
            new Border { Height = 10 },
            Sub("Choose the shortcut profile. The VS Code profile replaces some default shortcuts."),
            new Border { Height = 40 },
            _keymapChoice,
            new Border { Height = 30 },
            Primary("Continue", async () =>
            {
                SettingsService.Set("keybindings.keymap", _keymapChoice.SelectedIndex == 1 ? "vscode-compat" : "xoeris-default");
                await NextAsync();
            }));
    }

    private Control XcuScreen()
    {
        _xcuStatus = new TextBlock { FontSize = 11, Foreground = Accent, TextWrapping = TextWrapping.Wrap, Width = 280, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 12), MinHeight = 16 };
        return Page(
            new Border { Background = Card, CornerRadius = new CornerRadius(12), Width = 100, Height = 70, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 40),
                Child = new TextBlock { Text = "xcu", FontSize = 24, FontWeight = FontWeight.Bold, Foreground = Accent, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } },
            Title1("Default shell"),
            new Border { Height = 10 },
            Sub("XCU, the Xalme Command Utilities built into HIDE, opens in every new terminal"),
            new Border { Height = 40 },
            _xcuStatus,
            Primary("Use XCU as default shell", UseXcuAsDefaultAsync),
            new TextBlock { Text = "Keep my current shell", FontSize = 12, Foreground = TextSecondary, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 15, 0, 0), Cursor = new Cursor(StandardCursorType.Hand) }
                .With(t => t.PointerPressed += (_, _) => Close()));
    }

    private async Task UseXcuAsDefaultAsync()
    {
        bool found = XalmePaths.FindXcuBinary() != null;
        if (found) SettingsService.Set("terminal.defaultShell", "xcu");
        if (_xcuStatus != null)
        {
            _xcuStatus.Text = found ? "XCU is now your default shell. Change it any time in Settings." : "The XCU binary was not found next to HIDE, so PowerShell stays the default.";
            _xcuStatus.Foreground = found ? Ok : Accent;
        }
        if (found) { await Task.Delay(1200); Close(); }
    }
}

internal static class ControlExtensions
{
    public static T With<T>(this T control, Action<T> configure) { configure(control); return control; }
}
