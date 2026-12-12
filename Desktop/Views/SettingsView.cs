using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Path = Avalonia.Controls.Shapes.Path;
using HIDE.Services;

namespace HIDE.Views;

/// <summary>
/// Settings screen. The WPF version was ~2400 lines of hand-written XAML and code-behind; here every pane is described as data
/// (key, label, kind, default) and rendered by one builder, so a setting is added in exactly one place. Values persist through
/// <see cref="SettingsService"/> the moment they change.
/// </summary>
public sealed class SettingsView : UserControl
{
    private enum Kind { Bool, Text, Secret, Number, Choice, ChoiceInt, Language, Multiline, File, Info, Providers, Keybindings, Account, Action, ImportedModels }

    private sealed record Opt(string Value, string Label);
    private sealed record Item(string Label, Kind Kind, string Key = "", object? Default = null, string? Help = null, Opt[]? Options = null, string? Path = null, double Step = 1);
    private sealed record Category(string Name, string Title, string? Subtitle, Item[] Items);

    private static readonly string AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static readonly string RulesFile = System.IO.Path.Combine(AppData, "HIDE", "rules", "user_global.md");
    private static readonly string MemoriesFile = System.IO.Path.Combine(AppData, "HIDE", "memories.json");

    private static Opt[] FontOptions() =>
        EditorFonts.Available(SettingsService.GetString("editor.fontFamily", EditorFonts.Default)).Select(f => new Opt(f, f)).ToArray();

    private static Opt[] O(params (string v, string l)[] o) => o.Select(x => new Opt(x.v, x.l)).ToArray();

    private static readonly Category[] Categories =
    {
        new("Account", "Account", null, new[] { new Item("", Kind.Account) }),
        new("About", "About HIDE", null, new[] { new Item("", Kind.Info) }),
        new("General", "General", "How HIDE starts and behaves.", new[]
        {
            new Item("Language", Kind.Language, "app.language", "en", "Choose the language of the interface. Text that is not translated yet stays in English."),
            new Item("Theme", Kind.Choice, "app.theme", "Dark", "Colour theme of the whole IDE.", O(("Dark", "Dark"), ("Light", "Light"), ("DeepBlue", "Deep Blue"))),
            new Item("Keymap", Kind.Choice, "keybindings.keymap", "xoeris-default", "Shortcut profile.", O(("xoeris-default", "HIDE"), ("vscode-compat", "VS Code Compatibility"))),
            new Item("Open folders", Kind.Choice, "window.openFoldersInNewWindow", "off", "Where a folder opens from the menu.", O(("off", "Open in current window"), ("on", "Open in new window"))),
            new Item("Show splash screen", Kind.Bool, App.ShowSplashKey, true, "Show the HIDE splash while it starts. Turn off to open the IDE window directly."),
            new Item("Start on boot", Kind.Bool, AutoStart.RunAtStartupKey, false, "Start HIDE when you sign in to this computer."),
            new Item("Start minimized to tray", Kind.Bool, AutoStart.StartInTrayKey, true, "When started at sign-in, stay in the notification area instead of opening the window."),
            new Item("Minimize to tray on close", Kind.Bool, TrayService.CloseToTrayKey, false, "The window's close button hides HIDE to the notification area; terminals and language servers keep running. Exit in the tray menu quits."),
            new Item("Minimize to tray on minimize", Kind.Bool, TrayService.MinimizeToTrayKey, false, "The minimize button hides HIDE from the taskbar into the notification area. Click the tray icon to bring it back."),
            new Item("Performance mode", Kind.Choice, HIDE.Services.PerformanceMode.SettingKey, "auto",
                "Lite turns off decorative animations for small machines such as ARM boards. Auto uses Lite with 3 GB of RAM or less. Takes effect after a restart.",
                O(("auto", "Auto"), ("lite", "Lite"), ("full", "Full"))),
            new Item("Restore last workspace", Kind.Bool, "startup.restoreLastWorkspace", true, "Reopen the folder or workspace you had open when you start HIDE without a file or folder."),
            new Item("Settings file", Kind.Action, "settings.openJson", "Open settings.json", "Every setting is stored in this file; it can be edited by hand."),
            new Item("Keybindings file", Kind.Action, "keybindings.openJson", "Open keybindings.json"),
        }),
        new("Keyboard", "Keyboard Shortcuts", "Click a shortcut, then press the new keys. Esc cancels; Backspace clears it.", new[] { new Item("", Kind.Keybindings) }),
        new("Editor", "Editor", "Fonts, indentation and saving.", new[]
        {
            new Item("Font family", Kind.Choice, "editor.fontFamily", EditorFonts.Default, "Fonts shipped with HIDE plus the code fonts installed on this computer.", FontOptions()),
            new Item("Font size", Kind.Number, "editor.fontSize", 14.0, "Points."),
            new Item("Tab size", Kind.Number, "editor.tabSize", 4.0),
            new Item("Insert spaces", Kind.Bool, "editor.insertSpaces", true, "Use spaces when Tab is pressed."),
            new Item("Word wrap", Kind.Bool, "editor.wordWrap", false),
            new Item("Minimap", Kind.Bool, "editor.minimap.enabled", true),
            new Item("Format on save", Kind.Bool, "editor.formatOnSave", false, "Runs the language server formatter before saving."),
            new Item("Auto save", Kind.Choice, "files.autoSave", "off", null, O(("off", "Off"), ("afterDelay", "After a delay"), ("onFocusChange", "On focus change"))),
            new Item("Auto save delay (ms)", Kind.Number, "files.autoSaveDelay", 1000.0),
        }),
        new("Terminal", "Development Environment", "Terminal and shell.", new[]
        {
            new Item("Default shell", Kind.Choice, "terminal.defaultShell", HIDE.AI.Xalme.XalmePaths.FindXcuBinary() != null ? "xcu" : "pwsh", null, O(("xcu", "XCU (xcu.exe)"), ("pwsh", "PowerShell (pwsh.exe)"), ("powershell", "Windows PowerShell (powershell.exe)"), ("cmd", "Command Prompt (cmd.exe)"), ("bash", "Git Bash (bash.exe)"), ("wsl", "WSL (wsl.exe)"))),
            new Item("Shell arguments", Kind.Text, "terminal.integrated.shellArgs.windows", ""),
            new Item("Working directory", Kind.Text, "terminal.cwd", "", "Blank uses the workspace folder."),
            new Item("Font size", Kind.ChoiceInt, "terminal.fontSize", 13, null, O(("11", "11 pt"), ("12", "12 pt"), ("13", "13 pt"), ("14", "14 pt"), ("16", "16 pt"))),
            new Item("Cursor style", Kind.Choice, "terminal.cursorStyle", "block", null, O(("block", "Block"), ("line", "Line"), ("underline", "Underline"))),
            new Item("Clear on launch", Kind.Bool, "terminal.clearOnLaunch", false),
        }),
        new("Permissions", "Permission Approval...", "What Assistant may do without asking.", new[]
        {
            new Item("Prompt before running terminal commands", Kind.Bool, "permissions.promptTerminal", true),
            new Item("Prompt before editing files", Kind.Bool, "permissions.promptFileEdit", true),
            new Item("Auto-approve read-only tools", Kind.Bool, "permissions.autoApproveRead", true),
            new Item("Allow web fetch", Kind.Bool, "permissions.allowWebFetch", true),
        }),
        new("MCP", "MCP", "Model Context Protocol tool servers.", new[]
        {
            new Item("Enable MCP", Kind.Bool, "mcp.enabled", false),
            new Item("Default configuration", Kind.Action, "mcp.reset", "Reset default MCP", "Puts the sample filesystem server configuration back."),
            new Item("Configuration (JSON)", Kind.Multiline, "mcp.configJson",
                "{\n  \"mcpServers\": {\n    \"filesystem\": {\n      \"command\": \"npx\",\n      \"args\": [\"-y\", \"@modelcontextprotocol/server-filesystem\", \".\"]\n    }\n  }\n}"),
        }),
        new("Models", "Models", "Where Assistant gets its models.", new[]
        {
            new Item("Model providers", Kind.Providers, Help: "Any number of OpenAI-compatible endpoints (routers, hosted APIs, local servers). Assistant fetches each one's models automatically and lists them in the model picker."),
            new Item("Imported models", Kind.ImportedModels, Help: "Local models Assistant has imported or auto-discovered, with the outcome of the last time each one was loaded."),
        }),
        new("Conversation", "Conversation", "Chat behaviour.", new[]
        {
            new Item("Max turns kept", Kind.ChoiceInt, "conversation.maxTurns", 40, null, O(("20", "20 turns"), ("40", "40 turns"), ("60", "60 turns"), ("100", "100 turns"))),
            new Item("Auto-save chats", Kind.Bool, "conversation.autoSave", true),
            new Item("Stream tokens", Kind.Bool, "conversation.streamTokens", true),
            new Item("Custom system prompt", Kind.Multiline, "conversation.customPrompt", ""),
        }),
        new("Browser", "Browser", "In-line browser.", new[]
        {
            new Item("Search provider", Kind.Choice, "browser.searchProvider", "https://duckduckgo.com/?q=", null,
                O(("https://www.google.com/search?q=", "Google"), ("https://duckduckgo.com/?q=", "DuckDuckGo"), ("https://www.bing.com/search?q=", "Bing"), ("https://www.baidu.com/s?wd=", "Baidu"))),
            new Item("Homepage", Kind.Text, "browser.homepage", "https://duckduckgo.com"),
            new Item("GPU acceleration", Kind.Bool, "browser.gpuAcceleration", true),
            new Item("Open DevTools automatically", Kind.Bool, "browser.devTools.autoOpen", false),
            new Item("Browser cache", Kind.Action, "browser.clearCache", "Clear Browser Cache"),
        }),
        new("Indexing", "Indexing", "Workspace index used by Assistant.", new[]
        {
            new Item("Enable indexing", Kind.Bool, "indexing.enabled", true),
            new Item("Max file size", Kind.ChoiceInt, "indexing.maxFileSize", 2, null, O(("1", "1 MB"), ("2", "2 MB"), ("5", "5 MB"), ("10", "10 MB"))),
            new Item("Excluded folders", Kind.Text, "indexing.excludes", ".git, bin, obj, node_modules, .vs, dist, build", "Comma separated."),
            new Item("Symbol index", Kind.Action, "index.rebuild", "Rebuild Codebase Index Now"),
        }),
        new("Docs", "Docs", "Documentation lookup.", new[]
        {
            new Item("Offline cache", Kind.Bool, "docs.offlineCache", true),
            new Item("Docs hub URL", Kind.Text, "docs.hubUrl", "https://learn.microsoft.com/en-us/dotnet/"),
            new Item("Offline docs", Kind.Action, "docs.openFolder", "Open Offline Docs Folder"),
        }),
        new("Skills", "Skills", "Reusable agent skills.", new[]
        {
            new Item("Enable skills", Kind.Bool, "skills.enabled", true),
            new Item("Auto-discover from workspace", Kind.Bool, "skills.autoDiscover", true),
            new Item("Skills folder", Kind.Action, "skills.openFolder", "Open Skills Folder"),
        }),
        new("Commands", "Commands", "Slash commands in the chat.", new[]
        {
            new Item("Enable slash commands", Kind.Bool, "commands.slashEnabled", true),
            new Item("Aliases (JSON)", Kind.Multiline, "commands.aliases", "{}"),
        }),
        new("Rules", "Rules", "Global instructions Assistant follows in every chat.", new[]
        {
            new Item("user_global.md", Kind.File, Path: RulesFile),
        }),
        new("Memories", "Memories", "Facts Assistant remembers between chats.", new[]
        {
            new Item("Enable memories", Kind.Bool, "memories.enabled", true),
            new Item("memories.json", Kind.File, Path: MemoriesFile, Help: "Edit or delete entries directly."),
            new Item("Learned memories", Kind.Action, "memories.clear", "Clear All Learned Memories"),
        }),
        new("Hooks", "Hooks", "Scripts run at editor events.", new[]
        {
            new Item("Run before save", Kind.Bool, "hooks.preSave", false),
            new Item("Run after build", Kind.Bool, "hooks.postBuild", false),
            new Item("Script path", Kind.Text, "hooks.scriptPath", ""),
        }),
        new("Beta", "Beta", "Experimental. May change or disappear.", new[]
        {
            new Item("Deep reasoning", Kind.Bool, "beta.deepReasoning", false),
            new Item("Voltrix split view", Kind.Bool, "beta.voltrixSplit", false),
            new Item("Smali verifier", Kind.Bool, "beta.smaliVerifier", true),
        }),
    };

    private static IBrush B(string c) => HIDE.Services.Theme.Brush(c);
    private static readonly IBrush Bg = B("#181818");
    private static readonly IBrush Card = B("#1C1C22");
    private static readonly IBrush CardLine = B("#282832");
    private static readonly IBrush RowLine = B("#23232C");
    private static readonly IBrush Dim = B("#7E7E8C");
    private static readonly IBrush Field = B("#24242E");
    private static readonly IBrush FieldLine = B("#353545");

    /// <summary>Sidebar order and grouping, as in the WPF settings: separators fall between the groups.</summary>
    private static readonly string[][] NavGroups =
    {
        new[] { "Account", "General", "Keyboard", "Editor", "Terminal" },
        new[] { "Permissions", "MCP", "Models", "Conversation", "Browser" },
        new[] { "Indexing", "Docs", "Skills", "Commands", "Rules", "Memories", "Hooks" },
        new[] { "Beta" },
        new[] { "About" },
    };

    private static readonly Dictionary<string, string> IconKey = new()
    {
        ["Account"] = "Account", ["General"] = "General", ["Keyboard"] = "Keyboard", ["Editor"] = "Dev", ["Terminal"] = "Dev", ["Permissions"] = "Permission", ["MCP"] = "MCP",
        ["Models"] = "Models", ["Conversation"] = "Conversation", ["Browser"] = "Browser", ["Indexing"] = "Indexing", ["Docs"] = "Docs",
        ["Skills"] = "Skills", ["Commands"] = "Commands", ["Rules"] = "Rules", ["Memories"] = "Memories", ["Hooks"] = "Hooks", ["Beta"] = "Beta", ["About"] = "About",
    };

    private sealed class NavEntry
    {
        public required Category Cat; public required Border Box; public required Path Icon; public required TextBlock Label; public Path? Popout; public bool Selected;
    }

    private readonly List<NavEntry> _entries = new();
    private readonly List<Control> _separators = new();
    private readonly StackPanel _navStack = new() { Margin = new Thickness(0, 2, 0, 12) };
    private readonly ScrollViewer _pane = new() { Background = Bg, Padding = new Thickness(40, 32, 48, 40), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly Dictionary<string, Control> _panes = new();
    private NavEntry? _current;

    public SettingsView()
    {
        Background = Bg;
        Resources["ToggleSwitchFillOn"] = B("#32F18A");
        Resources["ToggleSwitchFillOnPointerOver"] = B("#FFD670");
        Resources["ToggleSwitchFillOnPressed"] = B("#E8B63F");
        Resources["ToggleSwitchKnobFillOn"] = HIDE.Services.Theme.Brush("#000000");
        Resources["ToggleSwitchKnobFillOnPointerOver"] = HIDE.Services.Theme.Brush("#000000");
        Resources["ToggleSwitchKnobFillOnPressed"] = HIDE.Services.Theme.Brush("#000000");

        // ---- identity block: rounded-square avatar, name and plan
        var avatar = new Border
        {
            Width = 36, Height = 36, CornerRadius = new CornerRadius(8), Background = B("#2A2A38"), BorderBrush = B("#3A3A4C"), BorderThickness = new Thickness(1),
            Child = new TextBlock { Text = "?", FontSize = 16, FontWeight = FontWeight.Bold, Foreground = B("#32F18A"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        var who = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        who.Children.Add(new TextBlock { Text = "Guest", FontWeight = FontWeight.SemiBold, FontSize = 13, Foreground = HIDE.Services.Theme.Brush("#FFFFFF"), TextTrimming = TextTrimming.CharacterEllipsis });
        who.Children.Add(new TextBlock { Text = "Free", FontSize = 11, Foreground = Dim, Margin = new Thickness(0, 2, 0, 0) });
        var identity = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(16, 16, 16, 8) };
        identity.Children.Add(avatar);
        Grid.SetColumn(who, 1);
        identity.Children.Add(who);

        // ---- search
        var search = new TextBox
        {
            Watermark = "Ctrl+F to search", Height = 30, MinHeight = 0, Padding = new Thickness(10, 0), FontSize = 12, Foreground = B("#DDDDDD"), CaretBrush = B("#32F18A"),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), VerticalContentAlignment = VerticalAlignment.Center,
        };
        search.TextChanged += (_, _) => FilterNav(search.Text ?? "");
        var searchBox = new Border { Margin = new Thickness(12, 8), Background = B("#1D1D23"), CornerRadius = new CornerRadius(6), BorderBrush = B("#282832"), BorderThickness = new Thickness(1), Child = search };

        // ---- nav
        for (int g = 0; g < NavGroups.Length; g++)
        {
            if (g > 0)
            {
                var sep = new Border { Height = 1, Background = B("#222228"), Margin = new Thickness(14, 6) };
                _separators.Add(sep);
                _navStack.Children.Add(sep);
            }
            foreach (var name in NavGroups[g])
            {
                var cat = Categories.First(c => c.Name == name);
                var e = MakeNavEntry(cat);
                _entries.Add(e);
                _navStack.Children.Add(e.Box);
            }
        }

        var sidebar = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*"), Background = Bg };
        sidebar.Children.Add(identity);
        Grid.SetRow(searchBox, 1);
        sidebar.Children.Add(searchBox);
        var scroll = new ScrollViewer { Content = _navStack, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 2);
        sidebar.Children.Add(scroll);

        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("240,*"), Background = Bg };
        root.Children.Add(sidebar);
        Grid.SetColumn(_pane, 1);
        root.Children.Add(_pane);
        Content = root;
        Choose(_entries.First(e => e.Cat.Name == "About"));
    }

    private NavEntry MakeNavEntry(Category cat)
    {
        var icon = new Path { Fill = B("#7E7E8C"), Width = 14, Height = 14, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        if (SettingsIcons.Paths.TryGetValue(IconKey[cat.Name], out var d)) icon.Data = Geometry.Parse(d);
        var label = new TextBlock { Text = cat.Title, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = B("#9E9EA8") };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        grid.Children.Add(icon);
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        Path? popout = null;
        if (cat.Name == "MCP")
        {
            popout = new Path { Data = Geometry.Parse("M19 19H5V5h7V3H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2v-7h-2v7zM14 3v2h3.59l-9.83 9.83 1.41 1.41L19 6.41V10h2V3h-7z"),
                Fill = B("#555562"), Width = 11, Height = 11, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(popout, 2);
            grid.Children.Add(popout);
        }
        var box = new Border { Background = Brushes.Transparent, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 7), Margin = new Thickness(8, 1), Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand), Child = grid };
        var entry = new NavEntry { Cat = cat, Box = box, Icon = icon, Label = label, Popout = popout };
        box.PointerEntered += (_, _) => Paint(entry, hover: true);
        box.PointerExited += (_, _) => Paint(entry, hover: false);
        box.PointerPressed += (_, _) => Choose(entry);
        return entry;
    }

    private static void Paint(NavEntry e, bool hover)
    {
        if (e.Selected)
        {
            e.Box.Background = B("#25252D"); e.Label.Foreground = HIDE.Services.Theme.Brush("#FFFFFF"); e.Label.FontWeight = FontWeight.SemiBold; e.Icon.Fill = HIDE.Services.Theme.Brush("#FFFFFF");
            if (e.Popout != null) e.Popout.Fill = HIDE.Services.Theme.Brush("#FFFFFF");
        }
        else
        {
            e.Box.Background = hover ? B("#1F1F24") : Brushes.Transparent;
            e.Label.Foreground = hover ? B("#E0E0E8") : B("#9E9EA8"); e.Label.FontWeight = FontWeight.Normal;
            e.Icon.Fill = hover ? B("#B0B0C0") : B("#7E7E8C");
            if (e.Popout != null) e.Popout.Fill = hover ? B("#888899") : B("#555562");
        }
    }

    private void Choose(NavEntry entry)
    {
        if (_current != null) { _current.Selected = false; Paint(_current, false); }
        _current = entry; entry.Selected = true; Paint(entry, false);
        if (!_panes.TryGetValue(entry.Cat.Name, out var pane)) _panes[entry.Cat.Name] = pane = Build(entry.Cat);
        _pane.Content = pane;
    }

    private void FilterNav(string q)
    {
        q = q.Trim();
        foreach (var e in _entries) e.Box.IsVisible = q.Length == 0 || e.Cat.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || e.Cat.Items.Any(i => i.Label.Contains(q, StringComparison.OrdinalIgnoreCase));
        foreach (var s in _separators) s.IsVisible = q.Length == 0;
    }

    /// <summary>Jump to a category by name (e.g. "Editor").</summary>
    public void Select(string name)
    {
        var e = _entries.FirstOrDefault(x => x.Cat.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (e != null) Choose(e);
    }

    private static void OpenUrl(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private static Control LinkRow(string text, string? url, Action? action = null)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var label = new TextBlock { Text = text, FontSize = 13, Foreground = B("#CCCCCC"), VerticalAlignment = VerticalAlignment.Center };
        g.Children.Add(label);
        Path? glyph = null;
        if (url != null)
        {
            glyph = new Path { Data = Geometry.Parse("M5,17.59L15.59,7H9V5H19V15H17V8.41L6.41,19L5,17.59Z"), Fill = B("#656575"), Width = 11, Height = 11, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(glyph, 1);
            g.Children.Add(glyph);
        }
        var box = new Border { Padding = new Thickness(18, 13), Background = Brushes.Transparent, BorderBrush = RowLine, BorderThickness = new Thickness(0, 1, 0, 0), Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand), Child = g };
        box.PointerEntered += (_, _) => { box.Background = B("#22222A"); label.Foreground = HIDE.Services.Theme.Brush("#FFFFFF"); if (glyph != null) glyph.Fill = B("#B0B0C0"); };
        box.PointerExited += (_, _) => { box.Background = Brushes.Transparent; label.Foreground = B("#CCCCCC"); if (glyph != null) glyph.Fill = B("#656575"); };
        box.PointerPressed += (_, _) => { if (url != null) OpenUrl(url); action?.Invoke(); };
        return box;
    }

    private Control BuildAbout()
    {
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(18, 16) };
        head.Children.Add(new HIDE.SvgIcon { Source = "avares://HIDE/resources/svgs/xoeris_hide.svg", Width = 38, Height = 38, VerticalAlignment = VerticalAlignment.Center });
        var ver = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
        ver.Children.Add(new TextBlock { Text = "Version: " + HIDE.Services.UpdateService.CurrentVersion, FontWeight = FontWeight.Bold, FontSize = 13.5, Foreground = HIDE.Services.Theme.Brush("#FFFFFF") });
        ver.Children.Add(new TextBlock { Text = HIDE.Services.UpdateService.BuildDate, FontSize = 11.5, Foreground = Dim, Margin = new Thickness(0, 3, 0, 0) });
        Grid.SetColumn(ver, 1);
        head.Children.Add(ver);

        var status = new TextBlock { FontSize = 11.5, Foreground = Dim, Margin = new Thickness(18, 0, 18, 12), IsVisible = false };
        var card = new StackPanel();
        card.Children.Add(head);
        card.Children.Add(LinkRow("Terms of Service", HIDE.Services.UpdateService.TermsUrl));
        card.Children.Add(LinkRow("Privacy Policy", HIDE.Services.UpdateService.PrivacyUrl));
        card.Children.Add(LinkRow("Opensource Software Statement", HIDE.Services.UpdateService.OpenSourceUrl));
        card.Children.Add(LinkRow("Help Document", HIDE.Services.UpdateService.HelpUrl));
        card.Children.Add(LinkRow("Contact Us", HIDE.Services.UpdateService.ContactUrl));
        card.Children.Add(LinkRow("Check for Updates", null, async () =>
        {
            status.Text = "Checking for updates…";
            status.IsVisible = true;
            var r = await HIDE.Services.UpdateService.CheckAsync();
            status.Text = r.Message;
            if (r.UpdateAvailable && r.ReleaseUrl != null) OpenUrl(r.ReleaseUrl);
        }));
        card.Children.Add(status);   // the update result sits right under "Check for Updates"
        card.Children.Add(LinkRow("Report Issue", HIDE.Services.UpdateService.ReportIssueUrl));
        return card;
    }

    private Control Build(Category cat)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = cat.Title, FontSize = 22, FontWeight = FontWeight.Bold, Foreground = HIDE.Services.Theme.Brush("#FFFFFF"), Margin = new Thickness(0, 0, 0, cat.Subtitle != null ? 6 : 22) });
        if (cat.Subtitle != null) stack.Children.Add(new TextBlock { Text = cat.Subtitle, Foreground = Dim, FontSize = 12, Margin = new Thickness(0, 0, 0, 22) });

        var card = new StackPanel();
        if (cat.Name == "About") card.Children.Add(BuildAbout());
        else
            for (int i = 0; i < cat.Items.Length; i++)
            {
                if (i > 0) card.Children.Add(new Border { Height = 1, Background = RowLine });
                card.Children.Add(BuildRow(cat.Items[i]));
            }
        stack.Children.Add(new Border { Background = Card, BorderBrush = CardLine, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = card });
        if (cat.Name == "General")
        {
            var blur = new Grid { Margin = new Thickness(18, 12), ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            blur.Children.Add(new TextBlock { Text = "Blur style of menus, popups and dialogs", FontSize = 13, Foreground = B("#CCCCCC"), VerticalAlignment = VerticalAlignment.Center });
            var picker = Xoeris.Shared.GlassBlur.Picker();
            Grid.SetColumn(picker, 1);
            blur.Children.Add(picker);
            stack.Children.Add(new Border { Background = Card, BorderBrush = CardLine, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 12, 0, 0), Child = blur });
            stack.Children.Add(new Xoeris.Shared.DpiSettingsSection());
        }
        return stack;
    }

    private static Control BuildRow(Item it)
    {
        if (it.Kind == Kind.Account) return BuildAccount();
        if (it.Kind == Kind.Info)
            return new TextBlock { Text = it.Default as string, Foreground = B("#CCCCCC"), FontSize = 13, Margin = new Thickness(18, 16), TextWrapping = TextWrapping.Wrap };

        bool wide = it.Kind is Kind.Multiline or Kind.File or Kind.Providers or Kind.Keybindings;
        var label = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 20, 0) };
        label.Children.Add(new TextBlock { Text = it.Label, FontSize = 13, Foreground = B("#CCCCCC"), TextWrapping = TextWrapping.Wrap });
        if (it.Help != null) label.Children.Add(new TextBlock { Text = it.Help, Foreground = Dim, FontSize = 11.5, TextWrapping = TextWrapping.Wrap });

        var editor = BuildEditor(it);
        if (wide)
        {
            var s = new StackPanel { Margin = new Thickness(18, 14), Spacing = 8 };
            s.Children.Add(label);
            s.Children.Add(editor);
            return s;
        }
        var g = new Grid { Margin = new Thickness(18, 12), ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        g.Children.Add(label);
        Grid.SetColumn(editor, 1);
        g.Children.Add(editor);
        return g;
    }

    /// <summary>The provider list: any number of rows, each saved the moment it changes (which also re-runs Assistant's model retrieval).</summary>
    private static Control BuildProviders()
    {
        var items = HIDE.Services.ModelProviders.Load();
        var host = new StackPanel { Spacing = 8 };

        void Save()
        {
            for (int i = 0; i < items.Count; i++) if (string.IsNullOrWhiteSpace(items[i].Name)) items[i].Name = "Provider " + (i + 1);
            HIDE.Services.ModelProviders.Save(items);
        }

        void Render()
        {
            host.Children.Clear();
            host.Children.Add(new TextBlock { Text = "Add any number of OpenAI-compatible endpoints (routers, hosted APIs, local servers). Assistant fetches each one's models automatically and lists them in the model picker.", Foreground = Dim, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) });
            foreach (var p in items.ToList())
            {
                var nameBox = new TextBox { Text = p.Name, Watermark = "Name", Width = 140, Background = Field, BorderBrush = FieldLine, MinHeight = 0, Padding = new Thickness(8, 5) };
                var urlBox = new TextBox { Text = p.Url, Watermark = "https://host/v1", Background = Field, BorderBrush = FieldLine, MinHeight = 0, Padding = new Thickness(8, 5) };
                var key = new TextBox { Text = p.Key, Watermark = "API key", PasswordChar = '•', Width = 200, Background = Field, BorderBrush = FieldLine, MinHeight = 0, Padding = new Thickness(8, 5) };
                var on = new ToggleSwitch { IsChecked = p.Enabled, OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center };
                var del = new Button { Content = "✕", Padding = new Thickness(8, 4), Background = Brushes.Transparent, Foreground = B("#9E9EA8"), VerticalAlignment = VerticalAlignment.Center };
                ToolTip.SetTip(del, "Remove provider");
                nameBox.LostFocus += (_, _) => { p.Name = (nameBox.Text ?? "").Trim(); Save(); };
                urlBox.LostFocus += (_, _) => { p.Url = (urlBox.Text ?? "").Trim(); Save(); };
                Control name = nameBox, url = urlBox;
                key.LostFocus += (_, _) => { p.Key = (key.Text ?? "").Trim(); Save(); };
                on.IsCheckedChanged += (_, _) => { p.Enabled = on.IsChecked == true; Save(); };
                del.Click += (_, _) => { items.Remove(p); Save(); Render(); };
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto"), ColumnSpacing = 8 };
                row.Children.Add(name);
                Grid.SetColumn(url, 1); row.Children.Add(url);
                Grid.SetColumn(key, 2); row.Children.Add(key);
                Grid.SetColumn(on, 3); row.Children.Add(on);
                Grid.SetColumn(del, 4); row.Children.Add(del);
                host.Children.Add(row);
            }
            var add = new Button { Content = "+ Add provider", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(12, 5), Background = B("#2A2D37"), BorderBrush = FieldLine, BorderThickness = new Thickness(1), Foreground = B("#E0E0E8"), Margin = new Thickness(0, 4, 0, 0) };
            add.Click += (_, _) => { items.Add(new HIDE.Services.ModelProvider { Name = "Provider " + (items.Count + 1) }); Render(); };
            host.Children.Add(add);
        }
        Render();
        return host;
    }

    /// <summary>Set by the window: lists the models Assistant has imported/discovered (rescans first, so this always reflects disk).</summary>
    internal static Func<List<HIDE.AI.ModelManager.ModelMetadata>>? ListModelsAction;

    /// <summary>Set by the window: removes a model (by <see cref="HIDE.AI.ModelManager.ModelMetadata.Id"/>) from the registry and refreshes the model picker.</summary>
    internal static Action<string>? RemoveModelAction;

    /// <summary>Set by the window: opens the same "+ Add Models..." file picker used by the chat sidebar's model list.</summary>
    internal static Action? ImportModelsAction;

    /// <summary>Raised whenever the model list changes for a reason this page didn't itself trigger (an import from the chat sidebar, e.g.) so an open Settings page stays in sync.</summary>
    internal static event Action? ModelsChanged;
    internal static void NotifyModelsChanged() => ModelsChanged?.Invoke();

    private static Control BuildImportedModels()
    {
        var host = new StackPanel { Spacing = 8 };

        void Render()
        {
            host.Children.Clear();
            var models = ListModelsAction?.Invoke() ?? new List<HIDE.AI.ModelManager.ModelMetadata>();
            if (models.Count == 0)
                host.Children.Add(new TextBlock { Text = "No models imported yet.", Foreground = Dim, FontSize = 12 });
            foreach (var m in models.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                var status = HIDE.Services.ModelLoadStatusService.Get(m.Id);
                var (badgeText, badgeFg, badgeBg) = status.State switch
                {
                    HIDE.Services.ModelLoadState.Working => ("Working", B("#0B1F14"), B("#2ECC71")),
                    HIDE.Services.ModelLoadState.Error => ("Error", B("#2A0E0E"), B("#E5484D")),
                    _ => ("Not loaded", B("#CCCCCC"), B("#33333D")),
                };
                var badge = new Border { Background = badgeBg, CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 2), VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = badgeText, FontSize = 10.5, FontWeight = FontWeight.SemiBold, Foreground = badgeFg } };
                if (status.State == HIDE.Services.ModelLoadState.Error && !string.IsNullOrWhiteSpace(status.Error))
                    ToolTip.SetTip(badge, status.Error);

                var name = new TextBlock { Text = m.Name, FontSize = 13, Foreground = B("#DDDDDD"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                var sub = new TextBlock { Text = m.Quantization ?? m.Format.ToString(), FontSize = 11, Foreground = Dim, VerticalAlignment = VerticalAlignment.Center };
                var names = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                names.Children.Add(name); names.Children.Add(sub);

                var del = new Button { Content = "✕", Padding = new Thickness(8, 4), Background = Brushes.Transparent, Foreground = B("#9E9EA8"), VerticalAlignment = VerticalAlignment.Center };
                ToolTip.SetTip(del, "Remove model");
                var id = m.Id;
                del.Click += (_, _) => { RemoveModelAction?.Invoke(id); Render(); };

                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 10, Margin = new Thickness(0, 4) };
                row.Children.Add(names);
                Grid.SetColumn(badge, 1); row.Children.Add(badge);
                Grid.SetColumn(del, 2); row.Children.Add(del);
                host.Children.Add(row);
            }
            var add = new Button { Content = "+ Add Models...", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(12, 5), Background = B("#2A2D37"), BorderBrush = FieldLine, BorderThickness = new Thickness(1), Foreground = B("#E0E0E8"), Margin = new Thickness(0, 4, 0, 0) };
            add.Click += (_, _) => ImportModelsAction?.Invoke();
            host.Children.Add(add);
        }
        HIDE.Services.ModelLoadStatusService.Changed += Render;
        ModelsChanged += Render;
        Render();
        return host;
    }

    /// <summary>True while a shortcut is being recorded; the window's own shortcut handling stands down so the keys reach the recorder.</summary>
    internal static bool RecordingShortcut { get; private set; }

    /// <summary>Set by the window: runs a button action of a settings page (open a file, test a connection, rebuild the index...) and returns a short result line.</summary>
    internal static Func<string, System.Threading.Tasks.Task<string?>>? ActionRunner;

    /// <summary>Set by the window: signs in (opens the dialog) or out (asks first).</summary>
    internal static Func<System.Threading.Tasks.Task>? AccountAction;
    private static Border? _accountCard;

    /// <summary>The Account page reflects the Xoeris session; the window calls this after every sign-in or sign-out.</summary>
    internal void RefreshAccount() { if (_accountCard != null) _accountCard.Child = AccountBody(); }

    private static Control BuildAccount() { _accountCard = new Border { Child = AccountBody() }; return _accountCard; }

    private static Control AccountBody()
    {
        bool on = UserIdentity.IsLoggedIn;
        var avatar = new Border { Width = 56, Height = 56, CornerRadius = new CornerRadius(28), Background = B("#32F18A"),
            Child = new TextBlock { Text = UserIdentity.AvatarInitial, FontSize = 24, FontWeight = FontWeight.Bold, Foreground = B("#141418"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        var plan = new Border { Background = B("#252838"), CornerRadius = new CornerRadius(3), Padding = new Thickness(6, 2), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0),
            Child = new TextBlock { Text = UserIdentity.PlanTier, FontSize = 11, Foreground = B("#32F18A") } };
        var who = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
        who.Children.Add(new TextBlock { Text = UserIdentity.DisplayName, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = HIDE.Services.Theme.Brush("#FFFFFF") });
        if (on) who.Children.Add(new TextBlock { Text = UserIdentity.UserEmail, FontSize = 12, Foreground = Dim });
        who.Children.Add(plan);
        var head = new StackPanel { Orientation = Orientation.Horizontal }; head.Children.Add(avatar); head.Children.Add(who);

        var btn = new Button { Content = on ? "Log Out" : "Sign In with Xoeris", Padding = new Thickness(16, 6), Margin = new Thickness(0, 14, 0, 0) };
        if (!on) btn.Classes.Add("accentFlat");
        btn.Click += async (_, _) => { if (AccountAction != null) await AccountAction(); };

        var p = new StackPanel { Margin = new Thickness(18, 16) };
        p.Children.Add(head);
        p.Children.Add(new TextBlock { Text = on ? $"Signed in as {UserIdentity.DisplayName} ({UserIdentity.UserEmail})" : "Not signed in — use your Levelist credentials (the account backend).",
            Foreground = Dim, FontSize = 11.5, Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap });
        p.Children.Add(btn);
        return p;
    }

    private sealed record KeyRow(string Id, string Title);

    /// <summary>Every shortcut the app can rebind, filterable, with click-to-record editing. Edits are stored as overrides and applied live.</summary>
    private static Control BuildKeybindings()
    {
        var rows = HIDE.Views.IDEWindow.EditableShortcuts().Select(x => new KeyRow(x.Id, x.Title)).OrderBy(r => r.Title, StringComparer.OrdinalIgnoreCase).ToList();
        var filter = new TextBox { Watermark = "Filter commands or shortcuts", Background = Field, BorderBrush = FieldLine, MinHeight = 0, Padding = new Thickness(8, 5) };
        var note = new TextBlock { Foreground = Dim, FontSize = 11.5, Margin = new Thickness(0, 6, 0, 0) };
        var list = new StackPanel();
        var host = new ScrollViewer { Content = list, MaxHeight = 520, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        TextBlock? recording = null; Button? recordingBtn = null; HIDE.Services.KeyStep? firstStep = null;

        // the effective shortcut: the user's override, else the profile's (the live keymap reloads a moment after a save, so read the override directly)
        string Current(string id) => HIDE.Services.KeymapService.LoadOverrides().TryGetValue(id, out var o) ? o
            : HIDE.Services.KeymapService.Instance.Gestures.TryGetValue(id, out var g) ? g : "";

        void Render()
        {
            list.Children.Clear();
            var q = (filter.Text ?? "").Trim();
            var overrides = HIDE.Services.KeymapService.LoadOverrides();
            int shown = 0;
            foreach (var r in rows)
            {
                var g = Current(r.Id);
                if (q.Length > 0 && !r.Title.Contains(q, StringComparison.OrdinalIgnoreCase) && !g.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                shown++;
                var label = new TextBlock { Text = r.Title, Foreground = B("#CCCCCC"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
                var keyText = new TextBlock { Text = g.Length == 0 ? "—" : g, Foreground = g.Length == 0 ? Dim : HIDE.Services.Theme.Brush("#FFFFFF"), FontSize = 12, FontFamily = new FontFamily("Cascadia Code,Consolas,monospace") };
                var keyBtn = new Button { Content = keyText, MinWidth = 190, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 4), Background = Field, BorderBrush = FieldLine, BorderThickness = new Thickness(1) };
                ToolTip.SetTip(keyBtn, "Click, then press the new shortcut");
                var reset = new Button { Content = "↺", Padding = new Thickness(8, 4), Background = Brushes.Transparent, Foreground = B("#9E9EA8"), Opacity = overrides.ContainsKey(r.Id) ? 1 : 0, IsHitTestVisible = overrides.ContainsKey(r.Id) };
                ToolTip.SetTip(reset, "Restore the default shortcut");
                var id = r.Id;
                reset.Click += (_, _) => { HIDE.Services.KeymapService.ClearOverride(id); Render(); };
                keyBtn.Click += (_, _) =>
                {
                    if (recording != null) { recording.Text = Current(recordingBtn!.Tag as string ?? "") is { Length: > 0 } old ? old : "—"; }
                    recording = keyText; recordingBtn = keyBtn; keyBtn.Tag = id; firstStep = null;
                    RecordingShortcut = true;
                    keyText.Text = "Press keys…"; keyText.Foreground = B("#32F18A");
                    keyBtn.Focus();
                };
                keyBtn.KeyDown += (_, e) =>
                {
                    if (!ReferenceEquals(recordingBtn, keyBtn)) return;
                    if (e.Key is Avalonia.Input.Key.LeftCtrl or Avalonia.Input.Key.RightCtrl or Avalonia.Input.Key.LeftShift or Avalonia.Input.Key.RightShift
                        or Avalonia.Input.Key.LeftAlt or Avalonia.Input.Key.RightAlt or Avalonia.Input.Key.LWin or Avalonia.Input.Key.RWin) return;   // wait for the real key
                    e.Handled = true;
                    bool plain = e.KeyModifiers == Avalonia.Input.KeyModifiers.None;
                    var step = new HIDE.Services.KeyStep(e.Key, e.KeyModifiers);
                    string gesture;
                    if (plain && e.Key == Avalonia.Input.Key.Escape) { recording = null; recordingBtn = null; RecordingShortcut = false; firstStep = null; Render(); return; }
                    if (firstStep is { } fs)
                    {
                        // Enter keeps the single step; any other key is the second half of a chord such as Ctrl+K Ctrl+S
                        gesture = plain && e.Key == Avalonia.Input.Key.Enter ? HIDE.Services.KeymapService.Format(fs)
                            : HIDE.Services.KeymapService.Format(fs) + " " + HIDE.Services.KeymapService.Format(step);
                        firstStep = null;
                    }
                    else if (plain && e.Key == Avalonia.Input.Key.Back) gesture = "";
                    else if (!plain)
                    {
                        firstStep = step;
                        keyText.Text = HIDE.Services.KeymapService.Format(step) + " — second key, or Enter to finish";
                        return;
                    }
                    else gesture = HIDE.Services.KeymapService.Format(step);
                    recording = null; recordingBtn = null; RecordingShortcut = false;
                    HIDE.Services.KeymapService.SetOverride(id, gesture);
                    var clash = gesture.Length == 0 ? new List<string>() : HIDE.Services.KeymapService.Instance.Gestures.Keys.Where(k => k != id && Current(k).Equals(gesture, StringComparison.OrdinalIgnoreCase)).ToList();
                    Render();
                    note.Text = gesture.Length == 0 ? "Shortcut cleared." : clash.Count > 0 ? $"{gesture} is also used by {string.Join(", ", clash.Take(3))}." : $"Saved {gesture}.";
                };
                keyBtn.LostFocus += (_, _) => { if (ReferenceEquals(recordingBtn, keyBtn)) { recording = null; recordingBtn = null; RecordingShortcut = false; Render(); } };
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Margin = new Thickness(0, 3), ColumnSpacing = 8 };
                row.Children.Add(label);
                Grid.SetColumn(keyBtn, 1); row.Children.Add(keyBtn);
                Grid.SetColumn(reset, 2); row.Children.Add(reset);
                list.Children.Add(row);
            }
            if (shown == 0) list.Children.Add(new TextBlock { Text = "No commands match.", Foreground = Dim, Margin = new Thickness(0, 6) });
        }
        filter.TextChanged += (_, _) => Render();
        Render();
        var root = new StackPanel { Spacing = 8 };
        root.Children.Add(filter); root.Children.Add(host); root.Children.Add(note);
        return root;
    }

    private static Control BuildEditor(Item it)
    {
        switch (it.Kind)
        {
            case Kind.Bool:
            {
                var t = new ToggleSwitch { IsChecked = SettingsService.GetBool(it.Key, (bool)it.Default!), OnContent = "", OffContent = "" };
                t.IsCheckedChanged += (_, _) =>
                {
                    SettingsService.Set(it.Key, t.IsChecked == true);
                    if (it.Key == AutoStart.RunAtStartupKey) AutoStart.Apply(t.IsChecked == true);
                };
                return t;
            }
            case Kind.Text:
            case Kind.Secret:
            {
                var t = new TextBox { Text = SettingsService.GetString(it.Key, (string)it.Default!), Width = 300, Background = Field, BorderBrush = FieldLine, MinHeight = 0, Padding = new Thickness(8, 5) };
                if (it.Kind == Kind.Secret) t.PasswordChar = '•';
                t.LostFocus += (_, _) => SettingsService.Set(it.Key, t.Text ?? "");
                return t;
            }
            case Kind.Number:
            {
                var n = new NumericUpDown { Value = (decimal)SettingsService.GetDouble(it.Key, (double)it.Default!), Width = it.Step > 1 ? 180 : 140, Minimum = 0, FormatString = it.Step > 1 ? "N0" : "0.##", Increment = (decimal)it.Step };
                n.ValueChanged += (_, e) => { if (e.NewValue is decimal d) SettingsService.Set(it.Key, (double)d); };
                return n;
            }
            case Kind.Choice:
            case Kind.ChoiceInt:
            {
                bool isInt = it.Kind == Kind.ChoiceInt;
                string current = isInt ? SettingsService.GetInt(it.Key, (int)it.Default!).ToString(CultureInfo.InvariantCulture) : SettingsService.GetString(it.Key, (string)it.Default!);
                var c = new ComboBox { ItemsSource = it.Options!.Select(o => o.Label).ToList(), Width = 260 };
                int idx = Array.FindIndex(it.Options!, o => o.Value.Equals(current, StringComparison.OrdinalIgnoreCase));
                c.SelectedIndex = idx >= 0 ? idx : 0;
                c.SelectionChanged += (_, _) =>
                {
                    if (c.SelectedIndex < 0) return;
                    var v = it.Options![c.SelectedIndex].Value;
                    if (isInt) SettingsService.Set(it.Key, int.Parse(v, CultureInfo.InvariantCulture)); else SettingsService.Set(it.Key, v);
                    if (it.Key == HIDE.Services.Theme.Key) HIDE.Services.Theme.Apply(v);
                };
                return c;
            }
            case Kind.Language:
            {
                var c = new ComboBox { ItemsSource = Loc.Languages.Select(l => l.Name).ToList(), Width = 260 };
                int idx = Array.FindIndex(Loc.Languages.ToArray(), l => l.Code == Loc.Current);
                c.SelectedIndex = idx >= 0 ? idx : 0;
                c.SelectionChanged += (_, _) =>
                {
                    if (c.SelectedIndex < 0) return;
                    string code = Loc.Languages[c.SelectedIndex].Code;
                    if (code != Loc.Current) Loc.Set(code);
                };
                return c;
            }
            case Kind.Action:
            {
                var btn = new Button { Content = it.Default as string ?? it.Label, Padding = new Thickness(14, 6), MinHeight = 0 };
                var msg = new TextBlock { Foreground = Dim, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 300 };
                btn.Click += async (_, _) =>
                {
                    btn.IsEnabled = false; msg.Text = "";
                    try { msg.Text = (ActionRunner != null ? await ActionRunner(it.Key) : null) ?? ""; }
                    catch (Exception ex) { msg.Text = ex.Message; }
                    finally { btn.IsEnabled = true; }
                };
                btn.HorizontalAlignment = HorizontalAlignment.Right;
                msg.HorizontalAlignment = HorizontalAlignment.Right; msg.TextAlignment = TextAlignment.Right;   // the result sits under the button so it never squeezes the label
                var row = new StackPanel { Orientation = Orientation.Vertical, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
                row.Children.Add(btn); row.Children.Add(msg);
                return row;
            }
            case Kind.Providers:
                return BuildProviders();
            case Kind.ImportedModels:
                return BuildImportedModels();
            case Kind.Keybindings:
                return BuildKeybindings();
            case Kind.Multiline:
            {
                var t = new TextBox { Text = SettingsService.GetString(it.Key, (string)it.Default!), AcceptsReturn = true, Height = 180, Background = Field, BorderBrush = FieldLine, Padding = new Thickness(10, 8), CornerRadius = new CornerRadius(6), FontFamily = new FontFamily("Cascadia Code,Consolas,monospace"), TextWrapping = TextWrapping.NoWrap };
                t.LostFocus += (_, _) => SettingsService.Set(it.Key, t.Text ?? "");
                return t;
            }
            default: // File
            {
                string path = it.Path!;
                string text = "";
                try { if (File.Exists(path)) text = File.ReadAllText(path); } catch { }
                var t = new TextBox { Text = text, AcceptsReturn = true, Height = 260, Background = Field, BorderBrush = FieldLine, Padding = new Thickness(10, 8), CornerRadius = new CornerRadius(6), FontFamily = new FontFamily("Cascadia Code,Consolas,monospace") };
                var status = new TextBlock { Foreground = Dim, FontSize = 11 };
                t.LostFocus += (_, _) =>
                {
                    try
                    {
                        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                        File.WriteAllText(path, t.Text ?? "");
                        status.Text = "Saved " + DateTime.Now.ToString("T");
                    }
                    catch (Exception ex) { status.Text = "Save failed: " + ex.Message; }
                };
                var s = new StackPanel { Spacing = 4 };
                s.Children.Add(t);
                s.Children.Add(status);
                return s;
            }
        }
    }
}
