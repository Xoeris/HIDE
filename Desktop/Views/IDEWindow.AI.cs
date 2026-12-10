using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using HIDE.AI.Agent;
using HIDE.AI.Inference;
using HIDE.AI.ModelManager;
using HIDE.AI.Xalme;
using HIDE.Models;
using UiChat = HIDE.Models.ChatMessage;
using UiFileChange = HIDE.Models.FileChangeItem;
using HIDE.Services;

namespace HIDE.Views;

/// <summary>
/// Assistant: model loading, effort selection and the streaming chat loop
/// (ported from IDEWindow.AI.ModelManagement / ModelLoading / ModelSelector / Send).
/// </summary>
public partial class IDEWindow
{
    private ModelRegistry? _modelRegistry;
    private AgentEngine? _agentEngine;
    private IInferenceProvider? _activeInference;
    private LlamaInferenceProvider? _llamaProvider;
    private LlamaCppServerInferenceProvider? _llamaServerProvider;
    private XalmeInferenceProvider? _xalmeProvider;
    private OllamaInferenceProvider? _ollamaProvider;
    private OpenAIInferenceProvider? _openAiProvider;
    private SlashCommandProcessor? _slashCommands;
    private ModelMetadata? _activeModel;
    private bool _isModelLoaded;
    private bool _workspaceToolsRegistered;
    private bool _aiGenerating;
    private CancellationTokenSource? _genCts;
    private ChatSession? _chatSession;
    private readonly System.Collections.ObjectModel.ObservableCollection<UiChat> _chat = new();

    private HIDE.Views.IDE.RightSidebarView Assistant => RightSidebarPart;

    // ---- setup -------------------------------------------------------------------

    /// <summary>
    /// Where model files (and models.json) live: alongside the install (<see cref="AppDomain.BaseDirectory"/>)
    /// when that's actually writable by the current process - true for a per-user install, or an
    /// admin/elevated install where the installer granted the install dir write access - otherwise
    /// %APPDATA%\HIDE, which is always writable without elevation. Decided live (not by "was setup
    /// run as admin") because what matters is whether THIS process can write there right now.
    /// </summary>
    private static string ResolveModelsBaseDir()
    {
        string installBase = AppDomain.CurrentDomain.BaseDirectory;
        if (IsDirWritable(Path.Combine(installBase, "models")))
            return installBase;

        string appDataBase = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HIDE");
        Directory.CreateDirectory(Path.Combine(appDataBase, "models"));
        MigrateLegacyModelsDir(Path.Combine(installBase, "models"), Path.Combine(appDataBase, "models"));
        return appDataBase;
    }

    private static bool IsDirWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, $".hide-write-test-{Guid.NewGuid():N}.tmp");
            File.WriteAllBytes(probe, Array.Empty<byte>());
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// One-time carry-over for models that landed in the install-directory models folder from an
    /// earlier run that had write access there (e.g. an elevated launch) but this run doesn't.
    /// Copies rather than moves: the source may not be writable (or deletable) either.
    /// </summary>
    private static void MigrateLegacyModelsDir(string legacyDir, string newModelsDir)
    {
        try
        {
            if (!Directory.Exists(legacyDir)) return;
            if (string.Equals(Path.GetFullPath(legacyDir), Path.GetFullPath(newModelsDir), StringComparison.OrdinalIgnoreCase)) return;

            foreach (var file in Directory.GetFiles(legacyDir, "*.*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(legacyDir, file);
                string dest = Path.Combine(newModelsDir, rel);
                if (File.Exists(dest)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                try { File.Copy(file, dest); } catch { /* best-effort: skip files we can't read/write */ }
            }
        }
        catch { /* legacy dir may be inaccessible entirely - nothing to migrate then */ }
    }

    private void InitAI()
    {
        var s = Assistant;
        s.AIChatList.ItemsSource = _chat;

        try
        {
            string appDir = ResolveModelsBaseDir();
            Directory.CreateDirectory(Path.Combine(appDir, "models"));
            _modelRegistry = new ModelRegistry(appDir);
            _modelRegistry.ScanLocalModels();

            _llamaProvider = new LlamaInferenceProvider();
            _llamaServerProvider = new LlamaCppServerInferenceProvider();
            _xalmeProvider = new XalmeInferenceProvider();
            _ollamaProvider = new OllamaInferenceProvider();
            _openAiProvider = new OpenAIInferenceProvider();
            ApplyRouterSettings();
            HIDE.Services.SettingsService.Changed += k => { if (k.StartsWith("models.", StringComparison.Ordinal)) Dispatcher.UIThread.Post(ApplyRouterSettings); };
            _activeInference = _llamaProvider;
            _agentEngine = new AgentEngine(_llamaProvider)
            {
                WorkspaceContextProvider = () => new WorkspaceContext
                {
                    WorkspacePath = _workspacePath,
                    AdditionalFolders = _workspaceFolders.Skip(1).ToList(),
                    ActiveFilePath = _activeDoc?.FilePath,
                    ActiveFileName = _activeDoc?.Name,
                    OpenFiles = OpenDocuments.Select(d => d.FilePath).ToList(),
                },
            };
            _agentEngine.WorkspacePath = null;
            try { Directory.CreateDirectory(_agentEngine.SessionScratchDir); } catch { }

            _slashCommands = new SlashCommandProcessor
            {
                ResolveCwd = () => _workspacePath,
                ResolveCurrentModelName = () => _activeModel?.Name,
                ResolveTools = () => _agentEngine?.Tools ?? (IReadOnlyCollection<IAgentTool>)Array.Empty<IAgentTool>(),
                ResetConversation = NewChat,
            };

            // Tools that touch the workspace can change files, so keep the Explorer in step.
            HIDE.AI.Agent.Tools.FileSystemTool.OnFileSystemChanged += () =>
                Dispatcher.UIThread.Post(() => { if (_workspacePath != null) { RefreshExplorer(); RefreshGitStatus(); } }, DispatcherPriority.Background);
        }
        catch (Exception ex) { StatusText.Text = "Assistant failed to initialise: " + ex.Message; }

        // Send / stop, new chat, Enter-to-send.
        s.AISendBtn.Click += (_, _) => _ = SendOrStopAsync();
        s.AINewChatBtn.Click += (_, _) => NewChat();
        // Enter sends, Shift+Enter inserts a newline. Tunnelling, so this runs before the TextBox turns Enter into a line break.
        s.AIInputBox.AddHandler(KeyDownEvent, (_, e) =>
        {
            if ((e.Key == Key.Enter || e.Key == Key.Return) && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)) { e.Handled = true; _ = SendOrStopAsync(); }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        InitAiSelectors();
        RefreshModelList();
        // Automatic model retrieval: providers are queried at start, whenever the provider list changes, and each time the picker opens.
        _ = RefreshRemoteModelsAsync();
        SettingsService.Changed += k => { if (k == ModelProviders.SettingKey || k == "models.ollamaUrl") Dispatcher.UIThread.Post(() => _ = RefreshRemoteModelsAsync()); };
        s.AIModelToggleBtn.IsCheckedChanged += (_, _) => { if (s.AIModelToggleBtn.IsChecked == true) _ = RefreshRemoteModelsAsync(); };

        s.AssistantBannerRetryBtn.Click += (_, _) => { s.AssistantOfflineBanner.IsVisible = false; if (_activeModel != null) _ = LoadActiveModelAsync(); else _ = CheckAssistantEndpointAsync(); };
        s.AssistantBannerDismissBtn.Click += (_, _) => s.AssistantOfflineBanner.IsVisible = false;
        // The banner sits over the top of the chat area; push the chat down by its height while it is showing.
        s.AssistantOfflineBanner.PropertyChanged += (_, e) =>
        {
            if (e.Property != Visual.BoundsProperty && e.Property != Visual.IsVisibleProperty) return;
            var m = new Thickness(0, s.AssistantOfflineBanner.IsVisible ? s.AssistantOfflineBanner.Bounds.Height : 0, 0, 0);
            s.AIChatList.Margin = m;
            s.AssistantEmptyState.Margin = new Thickness(20, 20 + m.Top, 20, 20);
        };
        _ = CheckAssistantEndpointAsync();
        UpdateWorkspaceChip();
    }

    /// <summary>Point the agent at the opened folder and give it its tools (called when a folder opens).</summary>
    private void ConfigureAgentWorkspace(string dir)
    {
        try
        {
            if (_agentEngine == null) return;
            _agentEngine.WorkspacePath = dir;
            if (!_workspaceToolsRegistered)
            {
                foreach (var tool in HIDE.AI.Agent.Tools.ExplicitXcuTool.CreateStandardSuite(dir)) _agentEngine.RegisterTool(tool);
                _workspaceToolsRegistered = true;
            }
        }
        catch { }
        UpdateWorkspaceChip();
    }

    private void UpdateWorkspaceChip()
    {
        var s = Assistant;
        bool has = _workspacePath != null;
        s.AssistantWorkspaceChip.Text = has ? "Workspace: " + Path.GetFileName(_workspacePath!.TrimEnd('\\', '/')) : "Workspace: none open";
        s.AssistantWorkspaceChip.Foreground = HIDE.Services.Theme.Brush(has ? "#7FD99A" : "#E08080");
        s.AssistantWorkspaceChipBorder.Background = HIDE.Services.Theme.Brush(has ? "#15261B" : "#2A1518");
        s.AssistantWorkspaceChipBorder.BorderBrush = HIDE.Services.Theme.Brush(has ? "#2F6A45" : "#6A3A3A");
    }

    // ---- models ------------------------------------------------------------------

    private List<ModelMetadata> _remoteModels = new();
    private int _discoverGen;

    /// <summary>Queries every enabled provider (and Ollama) for its models and refreshes the picker. Latest call wins.</summary>
    private async Task RefreshRemoteModelsAsync()
    {
        int gen = ++_discoverGen;
        List<ModelMetadata> found;
        try { found = await ModelProviders.DiscoverAsync(); } catch { found = new(); }
        if (gen != _discoverGen) return;
        Dispatcher.UIThread.Post(() =>
        {
            _remoteModels = found;
            RefreshModelList();
            if (found.Count > 0 && !_isModelLoaded) Assistant.AssistantOfflineBanner.IsVisible = false;
        });
    }

    private void RefreshModelList()
    {
        var s = Assistant;
        _modelRegistry?.ScanLocalModels();
        s.AIModelListPanel.Children.Clear();
        s.AIModelListPanel.Children.Add(new TextBlock { Text = "Models", Foreground = HIDE.Services.Theme.Brush("#888888"), FontSize = 11, Margin = new Thickness(12, 8, 12, 6) });

        var models = _modelRegistry?.ListModels() ?? new List<ModelMetadata>();
        if (models.Count == 0 && _remoteModels.Count == 0)
        {
            if (_activeModel == null) s.AIModelSelectedText.Text = "No models found";
            s.AIModelListPanel.Children.Add(new TextBlock
            {
                Text = "No models found",
                Foreground = HIDE.Services.Theme.Brush("#A0A0A0"), FontSize = 11, Margin = new Thickness(12, 4, 12, 10),
            });
        }
        void AddRow(ModelMetadata model)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            row.Children.Add(new TextBlock { Text = model.Name, Foreground = HIDE.Services.Theme.Brush("#DDDDDD"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            var check = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse("M12 2C6.5 2 2 6.5 2 12S6.5 22 12 22 22 17.5 22 12 17.5 2 12 2M10 17L5 12L6.41 10.59L10 14.17L17.59 6.58L19 8L10 17Z"),
                Fill = HIDE.Services.Theme.Brush("#00C896"), Width = 14, Height = 14, Stretch = Stretch.Uniform,
                Margin = new Thickness(8, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center,
                Opacity = _activeModel != null && _activeModel.Id == model.Id ? 1 : 0,
            };
            Grid.SetColumn(check, 1);
            row.Children.Add(check);
            var btn = new Button { Content = row, Tag = model };
            btn.Classes.Add("popRow");
            btn.Click += (_, _) => { s.AIModelToggleBtn.IsChecked = false; SelectModel(model); };
            s.AIModelListPanel.Children.Add(btn);
        }
        foreach (var m in models.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)) AddRow(m);

        // models the providers reported, grouped under the provider's name
        var remote = _remoteModels;
        foreach (var group in remote.GroupBy(m => m.Repo ?? "").OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            s.AIModelListPanel.Children.Add(new TextBlock { Text = group.Key, Foreground = HIDE.Services.Theme.Brush("#888888"), FontSize = 11, Margin = new Thickness(12, 10, 12, 4) });
            foreach (var m in group.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)) AddRow(m);
        }
        AppendImportFooter();
        if (models.Count == 0 && remote.Count > 0 && _activeModel == null) s.AIModelSelectedText.Text = "Select a model";
        models = models.Concat(remote).ToList();

        // Restore the last used model.
        var last = SettingsService.GetString("assistant.model", "");
        var restore = models.FirstOrDefault(x => x.Id == last || x.Name == last);
        if (restore != null && _activeModel == null) SelectModel(restore);
    }

    /// <summary>Shows the check icon on the row of the active model only.</summary>
    private void UpdateModelCheckmarks()
    {
        foreach (var child in Assistant.AIModelListPanel.Children)
            if (child is Button { Content: Grid g, Tag: ModelMetadata m })
                foreach (var check in g.Children.OfType<Avalonia.Controls.Shapes.Path>())
                    check.Opacity = _activeModel != null && _activeModel.Id == m.Id ? 1 : 0;
    }

    private static bool HasMagic(string? path, string magic)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            using var fs = File.OpenRead(path);
            Span<byte> b = stackalloc byte[4];
            return fs.Read(b) == 4 && b[0] == (byte)magic[0] && b[1] == (byte)magic[1] && b[2] == (byte)magic[2] && b[3] == (byte)magic[3];
        }
        catch { return false; }
    }
    private static bool IsXescContainer(string? path) => HasMagic(path, "XESC");
    private static bool IsGgufContainer(string? path) => HasMagic(path, "GGUF");

    /// <summary>Tells the engine whether the model emits native reasoning tokens (or needs prompt-level emulation) and labels the toggle honestly.</summary>
    private void UpdateCapabilityToggles(ModelMetadata model)
    {
        bool native = model.SupportsThinking;
        Assistant.EnableThinkingSwitch.IsEnabled = true;
        ToolTip.SetTip(Assistant.EnableThinkingSwitch, native
            ? $"Enable native reasoning tokens for {model.Name}. The model emits extended step-by-step reasoning before each response."
            : $"{model.Name} does not support native reasoning tokens. When enabled, Assistant uses prompt-level chain-of-thought emulation instead.");
        _agentEngine?.SetActiveModelCapabilities(native);
    }

    private void SelectModel(ModelMetadata model)
    {
        _activeModel = model;
        _isModelLoaded = false;
        SettingsService.Set("assistant.model", model.Id);
        UpdateModelCheckmarks();
        Assistant.AIModelSelectedText.Text = model.Name.Length > 14 ? model.Name.Substring(0, 14) + "…" : model.Name;
        _ = LoadActiveModelAsync();
        UpdateContextMeter();
    }

    private async Task LoadActiveModelAsync()
    {
        var model = _activeModel;
        var engine = _agentEngine;
        if (model == null || engine == null) return;

        var providers = new List<IInferenceProvider>();
        // the magic bytes at the start of the file win over its extension (a mis-named .gguf or .xesc still goes to the right engine)
        bool xesc = model.Format == ModelFormat.XESC || IsXescContainer(model.Path) || (!IsGgufContainer(model.Path) && (model.Path?.EndsWith(".xesc", StringComparison.OrdinalIgnoreCase) ?? false));
        if (model.Format == ModelFormat.OpenAI)
        {
            var prov = ModelProviders.Find(model.Repo ?? "");
            _openAiProvider?.Initialize(prov?.Url ?? "", prov?.Key ?? "");
            if (_openAiProvider != null) providers.Add(_openAiProvider);
        }
        else if (model.Format == ModelFormat.Ollama)
        {
            if (_ollamaProvider != null) providers.Add(_ollamaProvider);
        }
        else if (xesc)
        {
            if (_xalmeProvider != null) providers.Add(_xalmeProvider);
            if (_llamaProvider != null) providers.Add(_llamaProvider);
        }
        else
        {
            if (_llamaProvider != null) providers.Add(_llamaProvider);
            // Second attempt: a standalone llama-server binary, for GGUF architectures newer than
            // the llama.cpp snapshot LLamaSharp bundles (e.g. "unknown model architecture" errors
            // from the native provider above). Only kicks in if the user has one on their machine -
            // see XalmePaths.FindLlamaServerBinary - so it's a no-op today for everyone else.
            if (_llamaServerProvider != null) providers.Add(_llamaServerProvider);
            if (_xalmeProvider != null) providers.Add(_xalmeProvider);
        }
        // A model file on disk is run by the local engines only: falling back to Ollama would report it "ready" without ever loading it.
        bool isFile = !string.IsNullOrEmpty(model.Path) && File.Exists(model.Path);
        if (_ollamaProvider != null && !isFile && model.Format != ModelFormat.OpenAI && model.Format != ModelFormat.Ollama) providers.Add(_ollamaProvider);

        StatusText.Text = $"Loading {model.Name}…";
        var reasons = new List<string>();
        foreach (var provider in providers)
        {
            try
            {
                await Task.Run(() => provider.LoadModelAsync(model));
                _activeInference = provider;
                engine.SetInferenceProvider(provider);
                _isModelLoaded = true;
                Assistant.AssistantOfflineBanner.IsVisible = false;
                UpdateCapabilityToggles(model);
                StatusText.Text = $"{model.Name} ready ({provider.GetType().Name.Replace("InferenceProvider", "")}).";
                HIDE.Services.ModelLoadStatusService.SetWorking(model.Id);
                return;
            }
            catch (Exception ex) { reasons.Add($"{provider.GetType().Name}: {ex.Message}"); }
        }
        _isModelLoaded = false;
        StatusText.Text = $"Failed to load {model.Name}.";
        string failureDetail = reasons.Count > 0 ? string.Join("; ", reasons) : "no compatible inference engine.";
        AddSystemMessage($"Failed to load {model.Name}: " + failureDetail);
        HIDE.Services.ModelLoadStatusService.SetError(model.Id, failureDetail);
    }

    private async Task CheckAssistantEndpointAsync()
    {
        if (_isModelLoaded) { Assistant.AssistantOfflineBanner.IsVisible = false; return; }
        if (_modelRegistry?.ListModels().Any(m => m.Format != ModelFormat.Ollama) == true) { Assistant.AssistantOfflineBanner.IsVisible = false; return; }
        bool up = false;
        try { up = await OllamaInferenceProvider.CheckEndpointAsync(); } catch { }
        Dispatcher.UIThread.Post(() => Assistant.AssistantOfflineBanner.IsVisible = !up && !_isModelLoaded);
    }

    // ---- effort / thinking / approval -------------------------------------------

    private void InitAiSelectors()
    {
        var s = Assistant;
        void PickEffort(string tag)
        {
            s.AIEffortToggleBtn.Tag = tag;
            s.AIEffortToggleBtn.IsChecked = false;
            s.SelectedIcon.Source = ImageAssets.EffortIcon(tag == "Max");
            SettingsService.Set("assistant.effort", tag.ToLowerInvariant());
            UpdateEffortLabel();
        }
        s.AIEffortProBtn.Click += (_, _) => PickEffort("Pro");
        s.AIEffortMaxBtn.Click += (_, _) => PickEffort("Max");
        s.EffortSlider.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty) UpdateEffortLabel(); };
        s.EnableEffortSwitch.IsCheckedChanged += (_, _) => { s.EffortSliderSection.Opacity = s.EnableEffortSwitch.IsChecked == true ? 1 : 0.4; UpdateEffortLabel(); };
        s.EnableThinkingSwitch.IsCheckedChanged += (_, _) =>
            s.ThinkingIcon.Fill = HIDE.Services.Theme.Brush(s.EnableThinkingSwitch.IsChecked == true ? "#00C896" : "#666666");

        void PickApproval(string tag, string svg, string color)
        {
            s.AIApprovalToggleBtn.Tag = tag;
            s.AIApprovalToggleBtn.IsChecked = false;
            s.ApprovalIcon.Source = "avares://HIDE/resources/svgs/" + svg;
            s.ApprovalIcon.Foreground = HIDE.Services.Theme.Brush(color);
            SettingsService.Set("assistant.approval", tag);
        }
        s.AIApprovalManualBtn.Click += (_, _) => PickApproval("Manual", "xoeris_manual_approval.svg", "#CCCCCC");
        s.AIApprovalAutoBtn.Click += (_, _) => PickApproval("Auto", "xoeris_auto_approval.svg", "#CCCCCC");
        s.AIApprovalFullBtn.Click += (_, _) => PickApproval("Full", "xoeris_bypass_approval.svg", "#D97706");

        // Destructive actions ask first unless the user chose Bypass.
        if (_agentEngine != null)
            _agentEngine.ConfirmDestructiveActionAsync = async (title, message) =>
            {
                string mode = s.AIApprovalToggleBtn.Tag as string ?? "Manual";
                if (mode == "Full") return true;
                // Auto: Assistant reviews each action and only asks when it matters - running commands and deleting. Creating, editing, copying and moving go through.
                if (mode == "Auto" && title is not ("terminal" or "shell.run" or "xcu.remove" or "fs.remove" or "xcu.delete_lines")) return true;
                return await Dispatcher.UIThread.InvokeAsync(() => ConfirmAsync(message, string.IsNullOrEmpty(title) ? "Assistant wants to make a change" : title, "Allow"));
            };

        // Restore the last selections: approval mode, effort tier, effort on/off, effort level and thinking.
        switch (SettingsService.GetString("assistant.approval", "Manual"))
        {
            case "Auto": PickApproval("Auto", "xoeris_auto_approval.svg", "#CCCCCC"); break;
            case "Full": PickApproval("Full", "xoeris_bypass_approval.svg", "#D97706"); break;
        }
        s.EffortSlider.Value = Math.Clamp(SettingsService.GetInt("assistant.effortLevel", (int)s.EffortSlider.Value), 0, 3);
        s.EnableEffortSwitch.IsChecked = SettingsService.GetBool("assistant.effortEnabled", true);
        s.EnableThinkingSwitch.IsChecked = SettingsService.GetBool("assistant.thinking", true);
        if (SettingsService.GetString("assistant.effort", "pro") == "max") PickEffort("Max"); else UpdateEffortLabel();

        // ...and keep them saved from now on (registered after the restore so it cannot overwrite what was just read).
        s.EffortSlider.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty) SettingsService.Set("assistant.effortLevel", (int)Math.Round(s.EffortSlider.Value)); };
        s.EnableEffortSwitch.IsCheckedChanged += (_, _) => SettingsService.Set("assistant.effortEnabled", s.EnableEffortSwitch.IsChecked == true);
        s.EnableThinkingSwitch.IsCheckedChanged += (_, _) => SettingsService.Set("assistant.thinking", s.EnableThinkingSwitch.IsChecked == true);
    }

    private EffortProfile CurrentEffortProfile()
    {
        var s = Assistant;
        var mode = (s.AIEffortToggleBtn.Tag as string)?.ToLowerInvariant() is "max" or "agent" ? EffortMode.Max : EffortMode.Pro;
        int level = Math.Clamp((int)Math.Round(s.EffortSlider.Value), 0, 3);
        return EffortProfile.Resolve(mode, level, s.EnableEffortSwitch.IsChecked != false);
    }

    private void UpdateEffortLabel()
    {
        var p = CurrentEffortProfile();
        Assistant.EffortValueText.Text = p.Label;
        Assistant.EffortHintText.Text = p.HintText;
    }

    // ---- chat --------------------------------------------------------------------

    private void ShowChat(bool any)
    {
        Assistant.AssistantEmptyState.IsVisible = !any;
        Assistant.AIChatList.IsVisible = any;
    }

    /// <summary>A message from Assistant that is not model output. Errors use the amber notice callout; plain info stays as text.</summary>
    private void AddSystemMessage(string text, bool asNotice = true)
    {
        ShowChat(true);
        _chat.Add(asNotice ? new UiChat { Role = "Assistant", Notice = text } : new UiChat { Role = "Assistant", Content = text });
    }

    private void NewChat()
    {
        _genCts?.Cancel();
        _agentEngine?.ClearHistory();
        _chat.Clear();
        _chatSession = null;
        ShowChat(false);
        SetGenerating(false);
    }

    private void SetGenerating(bool on)
    {
        _aiGenerating = on;
        VoltrixOnGenerating(on);
        Assistant.AISendIcon.IsVisible = !on;
        Assistant.AIStopIcon.IsVisible = on;
    }

    private void ScrollChatToEnd()
    {
        if (_chat.Count > 0) Assistant.AIChatList.ScrollIntoView(_chat[^1]);
    }

    private async Task SendOrStopAsync()
    {
        if (_aiGenerating) { _genCts?.Cancel(); SetGenerating(false); return; }

        string prompt = (Assistant.AIInputBox.Text ?? "").Trim();
        if (prompt.Length == 0) return;

        // Slash commands are handled locally (Xalme CLI parity).
        // Settings → Commands can switch slash commands off entirely; the text then goes to the model as written.
        if (prompt.StartsWith('/') && UserContext.SlashEnabled)
        {
            // /learn, /memories, /skills and custom commands from Settings → Commands.
            var local = UserContext.HandleSlash(prompt, _workspacePath);
            if (local.Handled)
            {
                Assistant.AIInputBox.Text = "";
                if (!string.IsNullOrEmpty(local.Response)) AddSystemMessage(local.Response, asNotice: false);
                return;
            }
            if (local.ExpandedPrompt != null) prompt = local.ExpandedPrompt;
            else
            {
                var slash = _slashCommands?.Handle(prompt);
                if (slash is { Handled: true })
                {
                    Assistant.AIInputBox.Text = "";
                    if (!string.IsNullOrEmpty(slash.Response)) AddSystemMessage(slash.Response, asNotice: false);
                    return;
                }
            }
        }

        if (_activeModel == null || _agentEngine == null)
        {
            AddSystemMessage("Please select a model first (bottom of this panel).");
            return;
        }

        Assistant.AIInputBox.Text = "";
        // What the user sees (and what is saved) is what they typed plus the attachment names; the model also gets the file contents.
        string shown = prompt;
        if (_attachments.Count > 0)
        {
            shown = prompt + "\n📎 " + string.Join(", ", _attachments.Select(a => a.Name));
            prompt = BuildAttachmentContext() + prompt;
            _attachments.Clear();
        }
        var notes = _slashCommands?.TakeNotes();
        if (!string.IsNullOrEmpty(notes)) prompt = notes + "\n\n" + prompt;

        ShowChat(true);
        _chatSession ??= new ChatSession { ModelName = _activeModel.Name, WorkspacePath = _workspacePath ?? "" };
        if (_chatSession.Title == "New Chat" || string.IsNullOrWhiteSpace(_chatSession.Title))
        {
            var first = shown.Replace("\r", " ").Replace("\n", " ").Trim();
            _chatSession.Title = first.Length > 60 ? first.Substring(0, 60) + "…" : first;
        }

        _genCts?.Cancel();
        var cts = _genCts = new CancellationTokenSource();
        var ct = cts.Token;

        _chat.Add(new UiChat { Role = "User", Content = shown });
        _chatSession.Messages.Add(new ChatSessionMessage { Role = "user", Content = shown });
        var ai = new UiChat { Role = "Assistant", IsThinking = true };
        _chat.Add(ai);
        ScrollChatToEnd();
        SetGenerating(true);

        var sw = Stopwatch.StartNew();
        var profile = CurrentEffortProfile();
        bool thinking = Assistant.EnableThinkingSwitch.IsChecked == true;
        bool streamTokens = HIDE.Services.SettingsService.GetBool("conversation.streamTokens", true);

        // Live status line, in the style "55s · 1.2k tokens · 1 running task · Thinking some more…". The action word follows what Assistant is doing.
        string phase = "Thinking…";
        int chars = 0;
        var idle = Stopwatch.StartNew();
        var runningTasks = new Dictionary<string, bool>();
        string Elapsed() => sw.Elapsed.TotalMinutes >= 1 ? $"{(int)sw.Elapsed.TotalMinutes}m {sw.Elapsed.Seconds}s" : $"{Math.Max(0, (int)sw.Elapsed.TotalSeconds)}s";
        string Compose()
        {
            int tokens = chars / 4;
            var parts = new List<string> { Elapsed() };
            if (tokens > 0) parts.Add(tokens >= 1000 ? $"{tokens / 1000.0:0.#}k tokens" : $"{tokens} tokens");
            int running = runningTasks.Count(kv => kv.Value);
            if (running > 0) parts.Add($"{running} running task{(running > 1 ? "s" : "")}");
            string label = phase == "Thinking…" && idle.Elapsed.TotalSeconds > 8 ? "Thinking some more…" : phase;
            parts.Add(label);
            return string.Join(" · ", parts);
        }
        static string PhaseFor(string? type, string? summary)
        {
            var k = ((type ?? "") + " " + (summary ?? "")).ToLowerInvariant();
            if (k.Contains("edit") || k.Contains("write") || k.Contains("creat") || k.Contains("patch")) return "Editing files…";
            if (k.Contains("read") || k.Contains("open") || k.Contains("view")) return "Reading files…";
            if (k.Contains("search") || k.Contains("grep") || k.Contains("find") || k.Contains("index")) return "Searching the workspace…";
            if (k.Contains("terminal") || k.Contains("command") || k.Contains("shell") || k.Contains("run") || k.Contains("build")) return "Running command…";
            return "Running tools…";
        }
        ai.LiveStatus = Compose();
        // Normal priority: the default (Background) can starve while a reply is streaming in, freezing the clock.
        var ticker = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(500) };
        ticker.Tick += (_, _) => ai.LiveStatus = Compose();
        ticker.Start();
        try
        {
            var buffer = new System.Text.StringBuilder();
            var flush = Stopwatch.StartNew();
            await foreach (var ev in _agentEngine.RunTaskStreamAsync(prompt, profile, thinking, ct))
            {
                if (ct.IsCancellationRequested) break;
                switch (ev)
                {
                    case AgentTextEvent t:
                        buffer.Append(t.Text);
                        chars += t.Text.Length; phase = "Writing response…"; idle.Restart();
                        if (streamTokens && (flush.ElapsedMilliseconds > 60 || t.Text.Contains('\n')))
                        {
                            ai.Content += buffer.ToString(); buffer.Clear(); flush.Restart(); ScrollChatToEnd();
                        }
                        break;
                    case AgentClearTextEvent:
                        ai.Content = ""; buffer.Clear();
                        break;
                    case AgentThoughtEvent th:
                        chars += th.Text.Length; phase = "Thinking…"; idle.Restart();
                        ai.ThoughtDetail = (ai.ThoughtDetail ?? "") + th.Text;
                        if (!th.IsNative) ai.IsNativeThinking = false;
                        break;
                    case AgentActivityEvent a:
                        phase = PhaseFor(a.Type, a.Summary); idle.Restart();
                        ai.Activities.Add(new AgentActivityItem
                        {
                            Summary = a.Summary, Type = a.Type, Details = a.Details,
                            Additions = a.Additions ?? "", Deletions = a.Deletions ?? "", IsSuccess = a.IsSuccess,
                        });
                        if (a.Type == "FileEdit" && !string.IsNullOrEmpty(a.FilePath))
                        {
                            if (ai.FileChanges.All(f => f.FilePath != a.FilePath))
                                ai.FileChanges.Add(new UiFileChange { FilePath = a.FilePath, Status = "M" });
                            int n = ai.FileChanges.Count;
                            ai.FileChangesSummary = $"Modified {n} file{(n > 1 ? "s" : "")}";
                            if (!string.IsNullOrEmpty(a.Additions)) ai.AdditionsCount = a.Additions;
                            if (!string.IsNullOrEmpty(a.Deletions)) ai.DeletionsCount = a.Deletions;
                        }
                        break;
                    case AgentBackgroundTaskEvent bt:
                        runningTasks[bt.TaskName ?? ""] = (bt.Status ?? "").Contains("run", StringComparison.OrdinalIgnoreCase) || (bt.Status ?? "").Contains("start", StringComparison.OrdinalIgnoreCase);
                        ai.Activities.Add(new AgentActivityItem { Summary = bt.TaskName, Type = bt.Status, Details = bt.ResultText });
                        break;
                }
            }
            if (buffer.Length > 0) ai.Content += buffer.ToString();
            if (ct.IsCancellationRequested) ai.TurnStatus = "Stopped";

            sw.Stop();
            ai.ThoughtSummary = sw.Elapsed.TotalMinutes >= 1 ? $"Worked for {(int)sw.Elapsed.TotalMinutes}m"
                : sw.Elapsed.TotalSeconds >= 1 ? $"Worked for {Math.Max(1, (int)sw.Elapsed.TotalSeconds)}s"
                : sw.Elapsed.TotalMilliseconds < 10 ? "Thought for <1s" : $"Thought for {(int)Math.Ceiling(sw.Elapsed.TotalMilliseconds)}ms";
            ai.EffortBadge = $"{profile.Mode} · {profile.Label}";

            _chatSession.Messages.Add(new ChatSessionMessage { Role = "assistant", Content = ai.Content });
            _chatSession.ModelName = _activeModel.Name;
            if (HIDE.Services.SettingsService.GetBool("conversation.autoSave", true)) ChatHistoryService.SaveSession(_chatSession);
        }
        catch (OperationCanceledException) { ai.TurnStatus = "Stopped"; }
        catch (System.Net.Http.HttpRequestException ex) when (ex.StatusCode != null)
        {
            // The service was reached and refused or failed the request: show what it said instead of "check that it is running".
            ai.Notice = ex.Message;
            ai.TurnStatus = "Abnormally stopped";
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or System.Net.Sockets.SocketException)
        {
            Assistant.AssistantOfflineBanner.IsVisible = true;
            ai.Notice = "Assistant couldn't reach the model service, so this request cannot continue. Check that it is running, then retry.";
            ai.TurnStatus = "Abnormally stopped";
        }
        catch (Exception ex)
        {
            // An exception message is not a reply, so it is shown as a notice rather than as content.
            ai.Notice = ex.Message;
            ai.TurnStatus = "Abnormally stopped";
        }
        finally
        {
            _genCts = null;
            ticker.Stop();
            ai.LiveStatus = null;
            ai.IsThinking = false;
            SetGenerating(false);
            ScrollChatToEnd();
            UpdateContextMeter();
        }
    }
}

public partial class IDEWindow
{
    /// <summary>The OpenAI-compatible provider is pointed at the chosen model's own provider when a model loads; nothing is preset here.</summary>
    private void ApplyRouterSettings() { }
}

public partial class IDEWindow
{
    private HIDE.AI.Agent.McpManager? _mcp;

    /// <summary>Starts (or restarts) the MCP servers from Settings → MCP Servers and registers their tools with Assistant.</summary>
    private void InitMcp()
    {
        if (_agentEngine == null || _mcp != null) return;
        _mcp = new HIDE.AI.Agent.McpManager(_agentEngine);
        _mcp.StatusChanged += msg => Dispatcher.UIThread.Post(() => StatusText.Text = msg);
        SettingsService.Changed += k => { if (k.StartsWith("mcp.", StringComparison.Ordinal)) Dispatcher.UIThread.Post(RestartMcp); };
        Closing += (_, _) => _mcp?.Dispose();
        RestartMcp();
    }

    private void RestartMcp() { if (_mcp != null) _ = _mcp.RestartAsync(_workspacePath); }
}
