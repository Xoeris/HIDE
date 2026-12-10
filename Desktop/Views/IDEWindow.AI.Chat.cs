using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HIDE.AI.ModelManager;
using HIDE.Models;
using AgentChat = HIDE.AI.Agent.ChatMessage;
using UiChat = HIDE.Models.ChatMessage;

namespace HIDE.Views;

/// <summary>
/// Rest of the Assistant panel: message actions, chat history, export, attachments and the context meter
/// (ported from IDEWindow.AI.ChatUI / ChatHistory / ContextAttach / Attachments).
/// </summary>
public partial class IDEWindow
{
    private readonly ObservableCollection<AttachmentChip> _attachments = new();
    private ChatSession? _pendingDeleteSession;
    private UiChat? _pendingUndo;
    private Grid? _openOverlay;
    private bool _editorHiddenForOverlay;

    private void InitAiChat()
    {
        var s = Assistant;

        // Message action buttons live inside the item template, so they are recognised by tooltip.
        s.AIChatList.AddHandler(Button.ClickEvent, ChatButton_Click, RoutingStrategies.Bubble);

        s.AIHistoryBtn.Click += (_, _) => ShowChatHistory();
        s.AIExportChatBtn.Click += (_, _) => _ = ExportChatAsync();

        // Attachments
        s.AIAttachmentStrip.ItemsSource = _attachments;
        s.AIAttachmentStrip.ItemTemplate = new FuncDataTemplate<AttachmentChip>((chip, _) =>
        {
            var close = new Button { Content = "✕", Padding = new Thickness(4, 0), Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = HIDE.Services.Theme.Brush("#888888"), FontSize = 10, Cursor = new Cursor(StandardCursorType.Hand) };
            close.Click += (_, _) => _attachments.Remove(chip);
            return new Border
            {
                Background = HIDE.Services.Theme.Brush("#25272C"), BorderBrush = HIDE.Services.Theme.Brush("#3A3F48"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 3), Margin = new Thickness(0, 0, 6, 0),
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 6,
                    Children =
                    {
                        new TextBlock { Text = chip.IsFolder ? "📁" : chip.IsImage ? "🖼" : "📄", FontSize = 11, VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = chip.Name, Foreground = HIDE.Services.Theme.Brush("#DDDDDD"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 140, TextTrimming = TextTrimming.CharacterEllipsis },
                        close,
                    },
                },
            };
        });
        _attachments.CollectionChanged += (_, _) => s.AIAttachmentStripScroller.IsVisible = _attachments.Count > 0;

        s.AIAddContextMediaBtn.Click += async (_, _) => { s.AIAddContextToggleBtn.IsChecked = false; await AttachFilesAsync(media: true); };
        s.AIAddContextMentionsBtn.Click += async (_, _) => { s.AIAddContextToggleBtn.IsChecked = false; await AttachFilesAsync(media: false); };
        s.AIAddContextActionsBtn.Click += (_, _) => { s.AIAddContextToggleBtn.IsChecked = false; s.AIInputBox.Text = "/"; s.AIInputBox.Focus(); s.AIInputBox.CaretIndex = 1; };

        // Chat history palette
        var m = ModalOverlaysPart;
        m.AIChatHistoryList.ItemTemplate = new FuncDataTemplate<ChatSession>((cs, _) => new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children =
            {
                new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = cs.Title, Foreground = HIDE.Services.Theme.Brush("#ECECEC"), FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = $"{cs.ModelName}  ·  {cs.Messages.Count} messages", Foreground = HIDE.Services.Theme.Brush("#6C7280"), FontSize = 11 },
                    },
                },
                new TextBlock { [Grid.ColumnProperty] = 1, Text = cs.UpdatedAt.ToString("MMM d, h:mm tt"), Foreground = HIDE.Services.Theme.Brush("#6C7280"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center },
            },
        });
        m.AIChatHistorySearchInput.TextChanged += (_, _) => FilterChatHistory();
        m.AIChatHistorySearchInput.KeyDown += (_, e) =>
        {
            var list = m.AIChatHistoryList;
            switch (e.Key)
            {
                case Key.Escape: HideOverlay(); e.Handled = true; break;
                case Key.Enter: LoadSelectedSession(); e.Handled = true; break;
                case Key.Down: list.SelectedIndex = Math.Min(list.ItemCount - 1, list.SelectedIndex + 1); e.Handled = true; break;
                case Key.Up: list.SelectedIndex = Math.Max(0, list.SelectedIndex - 1); e.Handled = true; break;
                case Key.Delete when e.KeyModifiers.HasFlag(KeyModifiers.Control): AskDeleteSelectedSession(); e.Handled = true; break;
            }
        };
        m.AIChatHistoryList.DoubleTapped += (_, _) => LoadSelectedSession();
        m.AIChatHistoryOverlay.PointerPressed += (_, e) => { if (ReferenceEquals(e.Source, m.AIChatHistoryOverlay)) HideOverlay(); };

        m.DeleteChatCancelBtn.Click += (_, _) => { _pendingDeleteSession = null; ShowChatHistory(keepFilter: true); };
        m.DeleteChatConfirmBtn.Click += (_, _) =>
        {
            if (_pendingDeleteSession != null) ChatHistoryService.DeleteSession(_pendingDeleteSession.Id);
            if (_chatSession?.Id == _pendingDeleteSession?.Id) NewChat();
            _pendingDeleteSession = null;
            ShowChatHistory(keepFilter: true);
        };
        m.UndoChatCancelBtn.Click += (_, _) => { _pendingUndo = null; HideOverlay(); };
        m.UndoChatConfirmBtn.Click += (_, _) => { var u = _pendingUndo; _pendingUndo = null; HideOverlay(); if (u != null) UndoTurn(u); };

        UpdateContextMeter();
    }

    // ---- overlays (native editor must step aside; it always paints above in-window content) -------------

    private void ShowOverlay(Grid overlay)
    {
        if (_openOverlay != null) _openOverlay.IsVisible = false;
        else
        {
            _editorHiddenForOverlay = EditorWorkspacePart.CodeEditor.IsVisible;
            if (_editorHiddenForOverlay) EditorWorkspacePart.CodeEditor.IsVisible = false;
            HideVideoSurface();
        }
        _openOverlay = overlay;
        overlay.IsVisible = true;
    }

    private void HideOverlay()
    {
        if (_openOverlay == null) return;
        _openOverlay.IsVisible = false;
        _openOverlay = null;
        ShowVideoSurface();
        if (_editorHiddenForOverlay) { EditorWorkspacePart.CodeEditor.IsVisible = true; _editorHiddenForOverlay = false; _editor?.FocusEditor(); }
    }

    // ---- message actions ------------------------------------------------------------

    private async void ChatButton_Click(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not Control c) return;
        var button = c as Button ?? c.FindAncestorOfType<Button>();
        if (button?.DataContext is not UiChat msg) return;

        switch (ToolTip.GetTip(button) as string)
        {
            case "Copy prompt":
            case "Copy response":
                if (Clipboard != null) await Clipboard.SetTextAsync(msg.Content);
                StatusText.Text = "Copied to clipboard.";
                e.Handled = true;
                break;
            case "Good response":
                msg.UserFeedback = msg.UserFeedback == true ? null : true; e.Handled = true; break;
            case "Bad response":
                msg.UserFeedback = msg.UserFeedback == false ? null : false; e.Handled = true; break;
            case "Undo this turn":
                _pendingUndo = msg;
                ShowOverlay(ModalOverlaysPart.UndoChatConfirmOverlay);
                e.Handled = true;
                break;
            case "Retry this turn":
                e.Handled = true;
                await RetryTurnAsync(msg);
                break;
        }
    }

    private void UndoTurn(UiChat userMsg)
    {
        int idx = _chat.IndexOf(userMsg);
        if (idx < 0) return;
        _genCts?.Cancel();
        while (_chat.Count > idx) _chat.RemoveAt(_chat.Count - 1);
        SyncEngineHistory();
        if (_chatSession != null)
        {
            while (_chatSession.Messages.Count > idx) _chatSession.Messages.RemoveAt(_chatSession.Messages.Count - 1);
            ChatHistoryService.SaveSession(_chatSession);
        }
        ShowChat(_chat.Count > 0);
        UpdateContextMeter();
    }

    private async Task RetryTurnAsync(UiChat failed)
    {
        if (_aiGenerating) return;
        int idx = _chat.IndexOf(failed);
        if (idx <= 0) return;
        var prompt = _chat[idx - 1];
        if (!prompt.IsUser) return;
        string text = prompt.Content;
        UndoTurn(prompt);
        Assistant.AIInputBox.Text = text;
        await SendOrStopAsync();
    }

    /// <summary>Rebuilds the agent's memory from what is on screen (after undo or loading a saved chat).</summary>
    private void SyncEngineHistory()
    {
        _agentEngine?.SetHistory(_chat
            .Where(m => !string.IsNullOrWhiteSpace(m.Content))
            .Select(m => new AgentChat { Role = m.IsUser ? "user" : "assistant", Content = m.Content }));
    }

    // ---- history -----------------------------------------------------------------------

    private List<ChatSession> _allSessions = new();

    private void ShowChatHistory(bool keepFilter = false)
    {
        var m = ModalOverlaysPart;
        try { _allSessions = ChatHistoryService.LoadSessions().OrderByDescending(x => x.UpdatedAt).ToList(); } catch { _allSessions = new(); }
        ShowOverlay(m.AIChatHistoryOverlay);
        if (!keepFilter) m.AIChatHistorySearchInput.Text = "";
        FilterChatHistory();
        m.AIChatHistorySearchInput.Focus();
    }

    private void FilterChatHistory()
    {
        var m = ModalOverlaysPart;
        string q = (m.AIChatHistorySearchInput.Text ?? "").Trim();
        var items = _allSessions
            .Where(s => q.Length == 0 || s.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || s.Messages.Any(x => x.Content.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        m.AIChatHistoryList.ItemsSource = items;
        if (items.Count > 0) m.AIChatHistoryList.SelectedIndex = 0;
    }

    private void AskDeleteSelectedSession()
    {
        if (ModalOverlaysPart.AIChatHistoryList.SelectedItem is not ChatSession s) return;
        _pendingDeleteSession = s;
        ShowOverlay(ModalOverlaysPart.DeleteChatConfirmOverlay);
    }

    private void LoadSelectedSession()
    {
        if (ModalOverlaysPart.AIChatHistoryList.SelectedItem is not ChatSession s) return;
        HideOverlay();
        LoadSession(s);
    }

    private void LoadSession(ChatSession s)
    {
        _genCts?.Cancel();
        _chat.Clear();
        foreach (var m in s.Messages)
            _chat.Add(new UiChat { Role = m.Role.Equals("user", StringComparison.OrdinalIgnoreCase) ? "User" : "Assistant", Content = m.Content, Time = m.Timestamp.ToString("h:mm tt") });
        _chatSession = s;
        SyncEngineHistory();
        ShowChat(_chat.Count > 0);
        UpdateContextMeter();
        ScrollChatToEnd();
    }

    private async Task ExportChatAsync()
    {
        if (_chat.Count == 0) { StatusText.Text = "Nothing to export."; return; }
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Chat", SuggestedFileName = "assistant-chat.md", DefaultExtension = "md",
            FileTypeChoices = new[] { new FilePickerFileType("Markdown") { Patterns = new[] { "*.md" } } },
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return;

        var sb = new StringBuilder();
        sb.AppendLine($"# Assistant chat — {_activeModel?.Name ?? "no model"}").AppendLine();
        foreach (var m in _chat)
        {
            sb.AppendLine(m.IsUser ? "## You" : "## Assistant").AppendLine();
            if (!string.IsNullOrWhiteSpace(m.ThoughtDetail)) sb.AppendLine("> " + m.ThoughtDetail.Trim().Replace("\n", "\n> ")).AppendLine();
            sb.AppendLine(m.Content).AppendLine();
        }
        try { await File.WriteAllTextAsync(path, sb.ToString()); StatusText.Text = "Chat exported."; }
        catch (Exception ex) { StatusText.Text = "Export failed: " + ex.Message; }
    }

    // ---- attachments -------------------------------------------------------------------

    private async Task AttachFilesAsync(bool media)
    {
        var options = new FilePickerOpenOptions { Title = media ? "Attach media" : "Mention files", AllowMultiple = true };
        if (media) options.FileTypeFilter = new[] { new FilePickerFileType("Images and video") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.gif", "*.bmp", "*.webp", "*.mp4", "*.mov", "*.webm" } } };
        if (!media && _workspacePath != null) options.SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(_workspacePath);
        var files = await StorageProvider.OpenFilePickerAsync(options);
        foreach (var f in files)
        {
            var p = f.TryGetLocalPath();
            if (p != null && _attachments.All(a => a.Path != p)) _attachments.Add(AttachmentChip.From(p));
        }
    }

    /// <summary>Text the model receives for each attachment (files are inlined, others are referenced by path).</summary>
    private string BuildAttachmentContext()
    {
        var sb = new StringBuilder();
        foreach (var a in _attachments)
        {
            try
            {
                if (a.IsFolder)
                {
                    var names = Directory.EnumerateFileSystemEntries(a.Path).Take(80).Select(Path.GetFileName);
                    sb.AppendLine($"[Folder: {a.Path}]").AppendLine(string.Join("\n", names)).AppendLine();
                }
                else if (a.IsImage)
                {
                    sb.AppendLine($"[Image attached: {a.Path}]").AppendLine();
                }
                else if (new FileInfo(a.Path).Length <= 200_000)
                {
                    sb.AppendLine($"[File: {a.Path}]").AppendLine("```").AppendLine(File.ReadAllText(a.Path)).AppendLine("```").AppendLine();
                }
                else sb.AppendLine($"[File too large to inline: {a.Path}]").AppendLine();
            }
            catch (Exception ex) { sb.AppendLine($"[Could not read {a.Path}: {ex.Message}]").AppendLine(); }
        }
        return sb.ToString();
    }

    // ---- context meter ---------------------------------------------------------------

    private void UpdateContextMeter()
    {
        var s = Assistant;
        int chars = _agentEngine?.History.Sum(h => h.Content?.Length ?? 0) ?? 0;
        int used = chars / 4; // rough tokens
        // remote models report no window, and a local GGUF provider (native or llama-server) with
        // nothing loaded yet reports its safe-default 4096 - neither is a real ceiling, so both
        // fall back to the 1M Settings default instead of showing that made-up 4K.
        bool hasResolvedWindow = _activeInference switch
        {
            HIDE.AI.Inference.LlamaInferenceProvider llama => llama.IsLoaded,
            HIDE.AI.Inference.LlamaCppServerInferenceProvider srv => srv.IsLoaded,
            _ => _activeInference?.ResolvedContextTokens > 0
        };
        int limit = hasResolvedWindow ? _activeInference!.ResolvedContextTokens : (int)HIDE.Services.SettingsService.GetDouble("models.contextTokens", 1_000_000);
        double pct = Math.Clamp(used * 100.0 / limit, 0, 100);
        string Fmt(int n) => n >= 1_000_000 ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{n / 1_000_000.0:0.#}M")
            : n >= 1000 ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{n / 1000.0:0.#}K") : n.ToString();

        s.ContextWindowUsageText.Text = $"{Fmt(used)} / {Fmt(limit)} ({(int)Math.Round(pct)}%)";
        s.ContextProgressFill.Width = 256 * pct / 100.0;
        ToolTip.SetTip(s.AIContextToggle, $"Current context: {Fmt(used)} / {Fmt(limit)} tokens ({(int)Math.Round(pct)}%)");

        double theta = Math.Min(pct, 99.9) / 100.0 * 2 * Math.PI;
        double x = 7 + 6 * Math.Sin(theta), y = 7 - 6 * Math.Cos(theta);
        s.ContextRingProgress.Data = Geometry.Parse(FormattableString.Invariant($"M 7,1 A 6,6 0 {(theta > Math.PI ? 1 : 0)} 1 {x:0.###},{y:0.###}"));
        s.ContextRingProgress.Stroke = HIDE.Services.Theme.Brush(pct > 85 ? "#FF3B30" : pct > 60 ? "#FF9F0A" : "#3478F6");
    }
}
