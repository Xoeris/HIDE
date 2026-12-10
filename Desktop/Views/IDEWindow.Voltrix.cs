using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HIDE.AI.ModelManager;
using HIDE.Models;
using HIDE.Services;
using HIDE.Views.Viewers;

namespace HIDE.Views;

/// <summary>
/// VOLTRIX mode (ported from VoltrixModeManager / IDEWindow.AI.Voltrix / VoltrixAnim): a focus layout with a task list on the far left, Assistant
/// docked beside it, the editor in the middle and the Explorer docked on the right. The terminal and the right activity bar step aside.
/// Entering and leaving is one 220ms transition: the columns resize together while the panels slide and fade.
/// </summary>
public partial class IDEWindow
{
    private const double VoltrixCooldownSeconds = 0.75;
    private const int VoltrixMs = 220;

    private readonly ObservableCollection<VoltrixTaskItem> VoltrixTasks = new();
    private DateTime _lastVoltrixToggle = DateTime.MinValue;
    private double _previousMinWidth;
    private bool _voltrixHidTerminal, _suppressTaskSelection;
    private int _voltrixToken;

    private ColumnDefinition LeftActivityCol => MainContentGrid.ColumnDefinitions[0];
    private ColumnDefinition RightActivityCol => MainContentGrid.ColumnDefinitions[6];

    private VoltrixTaskItem? SelectedTask => LeftSidebarPart.VoltrixTaskList.SelectedItem as VoltrixTaskItem;

    // ---- setup ------------------------------------------------------------------

    private void InitVoltrix()
    {
        var l = LeftSidebarPart;
        var r = RightSidebarPart;

        foreach (var t in VoltrixTaskService.LoadTasks()) { VoltrixTasks.Add(t); t.PropertyChanged += (_, _) => SaveTasks(); }
        if (VoltrixTasks.Count == 0)
        {
            var seed = new VoltrixTaskItem { Title = "Task 1", Kind = VoltrixTaskKind.UserTask, SubTitle = "Just now" };
            seed.PropertyChanged += (_, _) => SaveTasks();
            VoltrixTasks.Add(seed);
            SaveTasks();
        }
        l.VoltrixTaskList.ItemsSource = VoltrixTasks;
        VoltrixTasks.CollectionChanged += OnTasksChanged;
        RefreshTaskPanel();

        l.VoltrixTaskList.SelectionChanged += (_, _) => { if (!_suppressTaskSelection && _isVoltrixActive && SelectedTask is { } t) OpenTask(t); };
        l.VoltrixNewTaskBtn.Click += (_, _) => NewVoltrixTask();
        l.VoltrixTaskAddChipItem.Click += (_, _) => AddTaskAsChip();
        l.VoltrixTaskRenameItem.Click += async (_, _) => await RenameTaskAsync();
        l.VoltrixTaskDuplicateItem.Click += (_, _) => DuplicateTask();
        l.VoltrixTaskSaveAsItem.Click += async (_, _) => await SaveTaskAsAsync();
        l.VoltrixTaskDeleteItem.Click += async (_, _) => await DeleteTaskAsync();

        // The mini activity rail above the docked Explorer and the agent header rail.
        l.VoltrixRailExplorerBtn.Click += (_, _) => Run("Show Explorer");
        l.VoltrixRailSearchBtn.Click += (_, _) => Run("Show Search");
        l.VoltrixRailGitBtn.Click += (_, _) => Run("Show Source Control");
        l.VoltrixRailRunBtn.Click += (_, _) => Run("Show Run and Debug");
        l.VoltrixRailExtensionsBtn.Click += (_, _) => Run("Show Extensions");
        r.VoltrixNewChatBtn.Click += (_, _) => NewChat();
        r.VoltrixHistoryBtn.Click += (_, _) => ShowChatHistory();

        // The title-bar switch. The toggle sits inside a menu item, so both can report the click; the cooldown ignores the second one.
        TitleBarPart.VoltrixToggle.Click += (_, _) => ToggleVoltrix();
        TitleBarPart.VoltrixMenuBtn.Click += (_, _) => ToggleVoltrix();
        // While the switch is cooling down it must not react at all: the press is swallowed before the toggle button can flip and start
        // its thumb animation, so spamming it does not make the switch jitter.
        foreach (Control c in new Control[] { TitleBarPart.VoltrixToggle, TitleBarPart.VoltrixMenuBtn })
        {
            c.AddHandler(PointerPressedEvent, (_, e) => { if (!CanToggleVoltrix) e.Handled = true; }, RoutingStrategies.Tunnel);
            c.AddHandler(KeyDownEvent, (_, e) => { if (!CanToggleVoltrix && e.Key is Key.Space or Key.Enter) e.Handled = true; }, RoutingStrategies.Tunnel);
        }

        Opened += (_, _) => DispatcherTimer.RunOnce(WarmUpVoltrix, TimeSpan.FromSeconds(2));
        AddCommand("Toggle Voltrix Mode", "View", ToggleVoltrix);
        AddCommand("New Voltrix Task", "View", () => { if (_isVoltrixActive) NewVoltrixTask(); });
    }

    /// <summary>
    /// The first swap of the sidebar content is slow (code that has never run, styles applied for the first time). Doing it once at idle,
    /// swapped and straight back within one UI-thread turn so nothing is drawn in between, makes the first real switch as quick as the rest.
    /// </summary>
    private void WarmUpVoltrix()
    {
        if (_isVoltrixActive || _voltrixTransitioning || Assistant.AIInputBox.IsFocused) return;
        try { SwapVoltrixSidebarContent(enter: true); SwapVoltrixSidebarContent(enter: false); }
        catch { }
    }

    private void SaveTasks() { try { VoltrixTaskService.SaveTasks(VoltrixTasks); } catch { } }

    private void OnTasksChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RefreshTaskPanel();
        if (e.NewItems != null)
            foreach (VoltrixTaskItem t in e.NewItems) { t.PropertyChanged -= TaskChanged; t.PropertyChanged += TaskChanged; EnsureSession(t); }
        SaveTasks();
    }

    private void TaskChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => SaveTasks();

    private void RefreshTaskPanel()
    {
        var l = LeftSidebarPart;
        l.VoltrixTaskCountLabel.Text = $"Task  {VoltrixTasks.Count}";
        l.VoltrixTaskEmptyState.IsVisible = VoltrixTasks.Count == 0;
        l.VoltrixTaskList.IsVisible = VoltrixTasks.Count > 0;
    }

    // ---- tasks ------------------------------------------------------------------

    /// <summary>Every task owns a chat session; make sure it exists so selecting the task always has a conversation to show.</summary>
    private ChatSession EnsureSession(VoltrixTaskItem task)
    {
        var sessions = ChatHistoryService.LoadSessions();
        var found = sessions.FirstOrDefault(s => s.Id == task.ChatSessionId);
        if (found != null) return found;
        var created = new ChatSession { Id = task.ChatSessionId, Title = task.Title, WorkspacePath = _workspacePath ?? "", ModelName = _activeModel?.Name ?? "" };
        ChatHistoryService.SaveSession(created);
        return created;
    }

    private void OpenTask(VoltrixTaskItem task)
    {
        try
        {
            task.SubTitle = $"{task.StatusText} • {RelativeTime(task.UpdatedAt)}";
            LoadSession(EnsureSession(task));
            StatusText.Text = $"Switched to {task.Title}";
        }
        catch (Exception ex) { StatusText.Text = $"Task switch error: {ex.Message}"; }
    }

    private void NewVoltrixTask()
    {
        var task = new VoltrixTaskItem { Title = $"Task {VoltrixTasks.Count + 1}", Kind = VoltrixTaskKind.UserTask, SubTitle = "Just now" };
        VoltrixTasks.Add(task);
        _suppressTaskSelection = true;
        LeftSidebarPart.VoltrixTaskList.SelectedItem = task;
        _suppressTaskSelection = false;
        LeftSidebarPart.VoltrixTaskList.ScrollIntoView(task);
        try { LoadSession(EnsureSession(task)); } catch { }
        StatusText.Text = $"Created {task.Title}";
    }

    private void AddTaskAsChip()
    {
        if (SelectedTask is not { } task) return;
        // Like a file chip this only adds to the current input: it does not switch conversations.
        _attachments.Add(new AttachmentChip { Name = task.Title, Path = task.ChatSessionId, IsFolder = false });
        StatusText.Text = $"Added task '{task.Title}' as chip";
    }

    private async System.Threading.Tasks.Task RenameTaskAsync()
    {
        if (SelectedTask is not { } task) return;
        string? name = await PromptAsync("Rename Task", "Enter new task name:", task.Title);
        if (string.IsNullOrWhiteSpace(name) || name.Trim() == task.Title) return;
        name = name.Trim();
        task.Title = name;
        task.SubTitle = $"Renamed • {RelativeTime(DateTime.Now)}";
        var session = ChatHistoryService.LoadSessions().FirstOrDefault(s => s.Id == task.ChatSessionId);
        if (session != null)
        {
            session.Title = name;
            ChatHistoryService.SaveSession(session);
            if (_chatSession?.Id == session.Id) _chatSession.Title = name;
        }
        StatusText.Text = $"Renamed to {name}";
    }

    private async System.Threading.Tasks.Task DeleteTaskAsync()
    {
        if (SelectedTask is not { } task) return;
        if (!await ViewerDialogs.ConfirmAsync(this, $"Delete '{task.Title}'?\nThis will also delete its chat history.", "Delete")) return;
        bool wasActive = _chatSession?.Id == task.ChatSessionId;
        VoltrixTasks.Remove(task);
        VoltrixTaskService.DeleteTaskWithChat(task);
        if (wasActive)
        {
            if (VoltrixTasks.Count > 0)
            {
                _suppressTaskSelection = true;
                LeftSidebarPart.VoltrixTaskList.SelectedItem = VoltrixTasks[0];
                _suppressTaskSelection = false;
                OpenTask(VoltrixTasks[0]);
            }
            else NewChat();
        }
        StatusText.Text = $"Deleted {task.Title}";
    }

    private void DuplicateTask()
    {
        if (SelectedTask is not { } task) return;
        var copy = new VoltrixTaskItem { Title = task.Title + " (Copy)", Kind = task.Kind, SubTitle = "Duplicated • Just now", Description = task.Description };
        var source = ChatHistoryService.LoadSessions().FirstOrDefault(s => s.Id == task.ChatSessionId);
        ChatHistoryService.SaveSession(new ChatSession
        {
            Id = copy.ChatSessionId, Title = copy.Title, WorkspacePath = source?.WorkspacePath ?? _workspacePath ?? "", ModelName = source?.ModelName ?? _activeModel?.Name ?? "",
            Messages = source?.Messages.Select(m => new ChatSessionMessage { Role = m.Role, Content = m.Content, Timestamp = m.Timestamp }).ToList() ?? new List<ChatSessionMessage>(),
        });
        VoltrixTasks.Insert(VoltrixTasks.IndexOf(task) + 1, copy);
        _suppressTaskSelection = true;
        LeftSidebarPart.VoltrixTaskList.SelectedItem = copy;
        _suppressTaskSelection = false;
        LeftSidebarPart.VoltrixTaskList.ScrollIntoView(copy);
        StatusText.Text = $"Duplicated {task.Title}";
    }

    private async System.Threading.Tasks.Task SaveTaskAsAsync()
    {
        if (SelectedTask is not { } task) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Task", SuggestedFileName = SafeFileName(task.Title) + ".md", DefaultExtension = "md",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("Markdown") { Patterns = new[] { "*.md" } },
                new FilePickerFileType("Text") { Patterns = new[] { "*.txt" } },
                new FilePickerFileType("JSON") { Patterns = new[] { "*.json" } },
            },
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return;
        string content;
        if (Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            var session = ChatHistoryService.LoadSessions().FirstOrDefault(s => s.Id == task.ChatSessionId) ?? new ChatSession { Id = task.ChatSessionId, Title = task.Title };
            content = JsonSerializer.Serialize(session, new JsonSerializerOptions { WriteIndented = true });
        }
        else content = VoltrixTaskService.ExportTaskToMarkdown(task);
        File.WriteAllText(path, content);
        task.SubTitle = $"Saved • {RelativeTime(DateTime.Now)}";
        StatusText.Text = $"Saved {task.Title} to {Path.GetFileName(path)}";
    }

    private static string SafeFileName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "task" : name.Trim();
    }

    private static string RelativeTime(DateTime t)
    {
        var d = DateTime.Now - t;
        if (d.TotalSeconds < 45) return "Just now";
        if (d.TotalMinutes < 60) return $"{(int)Math.Max(1, d.TotalMinutes)}m ago";
        if (d.TotalHours < 24) return $"{(int)d.TotalHours}h ago";
        return $"{(int)d.TotalDays}d ago";
    }

    /// <summary>Tracks the selected task's status while Assistant is working: Running, then Completed.</summary>
    private void VoltrixOnGenerating(bool on)
    {
        if (!_isVoltrixActive || SelectedTask is not { } task) return;
        if (on) { task.Status = VoltrixTaskStatus.Running; task.SubTitle = "Running • Just now"; }
        else if (task.Status == VoltrixTaskStatus.Running) { task.Status = VoltrixTaskStatus.Completed; task.SubTitle = $"Completed • {RelativeTime(DateTime.Now)}"; }
    }

    // ---- switching --------------------------------------------------------------

    public double GetVoltrixModeMinWidth()
    {
        double assistant = Math.Max(VoltrixAssistantMinWidth, GetAdaptiveMinRightSidebarWidth());
        double explorer = Math.Max(VoltrixExplorerMinWidth, _lastSidebarWidth > 50 ? _lastSidebarWidth : 0);
        return Math.Ceiling(VoltrixTaskWidth + assistant + WorkspaceMinWidth + explorer + 2 * SplitterThickness);
    }

    /// <summary>False for a short time after each switch, so the transition (and the switch itself) cannot be restarted by spamming.</summary>
    private bool CanToggleVoltrix => (DateTime.UtcNow - _lastVoltrixToggle).TotalSeconds >= VoltrixCooldownSeconds;

    private void ToggleVoltrix()
    {
        if (CanToggleVoltrix)
        {
            _lastVoltrixToggle = DateTime.UtcNow;
            if (_isVoltrixActive) ExitVoltrix(); else EnterVoltrix();
        }
        TitleBarPart.VoltrixToggle.IsChecked = _isVoltrixActive;      // keeps the switch honest when a click was ignored
    }

    private void EnterVoltrix()
    {
        // Task list + Assistant + editor + Explorer side by side need more room than the IDE layout: raise the window minimum (and grow the window).
        _previousMinWidth = MinWidth;
        double needed = GetVoltrixModeMinWidth();
        if (MinWidth < needed) MinWidth = needed;
        if (WindowState == WindowState.Normal && Width < needed) Width = needed;

        // Numbers that depend on the IDE layout are read before the mode flips.
        if (!_leftHidden && LeftCol.ActualWidth > 50) _lastSidebarWidth = LeftCol.ActualWidth;
        if (!_rightHidden && RightCol.ActualWidth > 50) _lastRightSidebarWidth = RightCol.ActualWidth;
        double targetAssistant = Math.Max(VoltrixAssistantMinWidth, GetAdaptiveMinRightSidebarWidth());
        double targetExplorer = Math.Max(VoltrixExplorerMinWidth, _lastSidebarWidth);

        _voltrixTransitioning = true;
        _isVoltrixActive = true;
        _lastVoltrixAssistantWidth = targetAssistant;
        _lastVoltrixExplorerWidth = targetExplorer;
        TitleBarPart.VoltrixToggle.IsChecked = true;

        // A full-height editor: the terminal panel steps aside and its buttons go with it.
        if (!_panelHidden) { _voltrixHidTerminal = true; SetPanel(false, animate: true); } else _voltrixHidTerminal = false;
        TitleBarPart.TerminalToggleBtn.IsVisible = false;
        TitleBarPart.MenuTerminalItem.IsVisible = false;

        // A sidebar that was hidden in the IDE layout is opened by Voltrix.
        _leftHidden = _rightHidden = false;
        LeftSidebarPart.SidebarContainer.IsVisible = true;
        RightSidebarPart.RightSidebarContainer.IsVisible = true;
        LeftSidebarSplitter.IsVisible = RightSidebarSplitter.IsVisible = true;
        SetToggleState(TitleBarPart.SidebarToggleBtn, true);
        SetToggleState(TitleBarPart.RightSidebarToggleBtn, true);

        SwapVoltrixSidebarContent(enter: true);
        AnimateVoltrixTransition(true, targetAssistant, targetExplorer);

        if (SelectedTask == null && VoltrixTasks.Count > 0) { _suppressTaskSelection = true; LeftSidebarPart.VoltrixTaskList.SelectedIndex = 0; _suppressTaskSelection = false; }
        // Reading the chat file and rebuilding the conversation is heavy: it waits until the animation has finished.
        DispatcherTimer.RunOnce(() => { if (_isVoltrixActive && SelectedTask is { } t) OpenTask(t); }, TimeSpan.FromMilliseconds(VoltrixMs + 60));
    }

    private void ExitVoltrix()
    {
        // Back to the IDE minimum; the size the user left the window at is theirs.
        MinWidth = _previousMinWidth;

        _voltrixTransitioning = true;
        _isVoltrixActive = false;
        TitleBarPart.VoltrixToggle.IsChecked = false;

        TitleBarPart.TerminalToggleBtn.IsVisible = true;
        TitleBarPart.MenuTerminalItem.IsVisible = true;
        if (_voltrixHidTerminal) { _voltrixHidTerminal = false; SetPanel(true, animate: true); }

        double normalExplorer = _lastSidebarWidth > 50 ? _lastSidebarWidth : LeftMinWidth;
        double normalAssistant = _lastRightSidebarWidth > 50 ? _lastRightSidebarWidth : GetAdaptiveMinRightSidebarWidth();

        SwapVoltrixSidebarContent(enter: false);
        AnimateVoltrixTransition(false, normalExplorer, normalAssistant);
    }

    /// <summary>Moves the Assistant and Explorer content between the two sidebar views. A control can only have one parent, so each is
    /// detached before it is attached elsewhere.</summary>
    private void SwapVoltrixSidebarContent(bool enter)
    {
        var assistant = RightSidebarPart.RightSidebarClip;
        var explorer = LeftSidebarPart.SidebarClip;
        var leftGrid = LeftSidebarPart.LeftSidebarRootGrid;
        if (enter)
        {
            RightSidebarPart.Content = null;
            leftGrid.Children.Remove(explorer);
            leftGrid.Children.Add(assistant);
            Grid.SetColumn(assistant, 1);
            RightSidebarPart.Content = explorer;
        }
        else
        {
            RightSidebarPart.Content = null;
            leftGrid.Children.Remove(assistant);
            RightSidebarPart.Content = assistant;
            leftGrid.Children.Add(explorer);
            Grid.SetColumn(explorer, 1);
        }
    }

    // ---- the transition ---------------------------------------------------------

    private static TranslateTransform Slider(Control c)
    {
        if (c.RenderTransform is TranslateTransform t) return t;
        var created = new TranslateTransform();
        c.RenderTransform = created;
        return created;
    }

    private void Slide(string key, Control c, double from, double to)
    {
        var t = Slider(c);
        Animate(key, from, to, v => t.X = v, null, VoltrixMs);
    }

    private void GrowColumn(string key, ColumnDefinition col, double to) =>
        Animate(key, col.Width.Value, to, v => col.Width = new GridLength(v), null, VoltrixMs);

    private void Fade(string key, Control c, double from, double to, int ms = VoltrixMs, int delay = 0) =>
        Animate(key, from, to, v => c.Opacity = v, null, ms, delay);

    /// <summary>
    /// The morph. Entering: the activity column widens into the task panel, Assistant takes the left panel column and slides in from the
    /// right, the Explorer takes the right column, and the right activity bar closes. Leaving does the reverse. Everything runs in
    /// lockstep for 220ms and a completion step then writes the final literal values.
    /// </summary>
    private void AnimateVoltrixTransition(bool enter, double leftTarget, double rightTarget)
    {
        var l = LeftSidebarPart;
        var r = RightSidebarPart;
        int token = ++_voltrixToken;
        CancelAnimations("v:");

        Control taskPanel = l.VoltrixTaskPanel, activityStack = l.LeftActivityStack, rail = l.VoltrixActivityRail;
        Control assistantClip = r.RightSidebarClip;
        Control explorerClip = l.SidebarClip;

        // Column limits would clamp the animation, so they are lifted until the end; the splitter columns close so they do not fight it.
        double taskW = VoltrixTaskWidth, idleW = ActivityBarWidth;
        LeftCol.MinWidth = 0; RightCol.MinWidth = 0;
        LeftSplitCol.Width = new GridLength(0); RightSplitCol.Width = new GridLength(0);
        l.SidebarContainer.ClearValue(WidthProperty); r.RightSidebarContainer.ClearValue(WidthProperty);
        RightActivityBorder.IsVisible = true;
        double startInner = l.InnerLeftActivityCol.Width.Value > 0 ? l.InnerLeftActivityCol.Width.Value : idleW;

        taskPanel.IsVisible = true; activityStack.IsVisible = true; rail.IsVisible = true;
        r.AssistantHeader.IsVisible = true; r.VoltrixAgentHeader.IsVisible = true;


        if (enter)
        {
            taskPanel.Opacity = 0; rail.Opacity = 0; r.VoltrixAgentHeader.Opacity = 0; r.AssistantHeader.Opacity = 1; activityStack.Opacity = 1;
            GrowColumn("v:col0", LeftActivityCol, taskW);
            Animate("v:inner", startInner, taskW, v => l.InnerLeftActivityCol.Width = new GridLength(v), null, VoltrixMs);
            GrowColumn("v:col1", LeftCol, leftTarget);
            GrowColumn("v:col5", RightCol, rightTarget);
            GrowColumn("v:col6", RightActivityCol, 0);

            Slide("v:task", taskPanel, -30, 0);          Fade("v:taskF", taskPanel, 0, 1);
            Slide("v:stack", activityStack, 0, -30);     Fade("v:stackF", activityStack, 1, 0, 180);
            Slide("v:assistant", assistantClip, 50, 0);
            Fade("v:hdrOut", r.AssistantHeader, 1, 0, 120);  Fade("v:hdrIn", r.VoltrixAgentHeader, 0, 1, 150, 60);
            Slide("v:explorer", explorerClip, -30, 0);
            Fade("v:rail", rail, 0, 1, 80, 140);
        }
        else
        {
            taskPanel.Opacity = 1; activityStack.Opacity = 0; r.AssistantHeader.Opacity = 0; r.VoltrixAgentHeader.Opacity = 1; rail.Opacity = 1;
            GrowColumn("v:col0", LeftActivityCol, idleW);
            Animate("v:inner", startInner, idleW, v => l.InnerLeftActivityCol.Width = new GridLength(v), null, VoltrixMs);
            GrowColumn("v:col1", LeftCol, leftTarget);
            GrowColumn("v:col5", RightCol, rightTarget);
            GrowColumn("v:col6", RightActivityCol, idleW);

            Slide("v:task", taskPanel, 0, -30);          Fade("v:taskF", taskPanel, 1, 0, 180);
            Slide("v:stack", activityStack, -30, 0);     Fade("v:stackF", activityStack, 0, 1);
            Slide("v:explorer", explorerClip, -30, 0);
            Slide("v:assistant", assistantClip, 50, 0);
            Fade("v:hdrOut", r.VoltrixAgentHeader, 1, 0, 120); Fade("v:hdrIn", r.AssistantHeader, 0, 1, 150, 60);
            Fade("v:rail", rail, 1, 0, 100);
        }

        // Completion (a little after the animations): literal final values, limits, visibilities, and the state flags.
        DispatcherTimer.RunOnce(() =>
        {
            if (token != _voltrixToken) return;
            CancelAnimations("v:");
            Slider(taskPanel).X = 0; Slider(activityStack).X = 0; Slider(assistantClip).X = 0; Slider(explorerClip).X = 0;

            LeftActivityCol.Width = new GridLength(enter ? taskW : idleW);
            l.InnerLeftActivityCol.Width = new GridLength(enter ? taskW : idleW);
            LeftCol.Width = new GridLength(leftTarget);
            RightCol.Width = new GridLength(rightTarget);
            RightActivityCol.Width = new GridLength(enter ? 0 : idleW);
            LeftSplitCol.Width = new GridLength(SplitterThickness); RightSplitCol.Width = new GridLength(SplitterThickness);
            _leftHidden = _rightHidden = false;
            SetToggleState(TitleBarPart.SidebarToggleBtn, true);
            SetToggleState(TitleBarPart.RightSidebarToggleBtn, true);

            if (enter)
            {
                LeftCol.MinWidth = VoltrixAssistantMinWidth; RightCol.MinWidth = VoltrixExplorerMinWidth;
                activityStack.IsVisible = false; activityStack.Opacity = 1;
                taskPanel.Opacity = 1; rail.Opacity = 1;
                r.AssistantHeader.IsVisible = false; r.AssistantHeader.Opacity = 1; r.VoltrixAgentHeader.Opacity = 1;
                RightActivityBorder.IsVisible = false;
            }
            else
            {
                LeftCol.MinWidth = LeftMinWidth;
                RightCol.MinWidth = GetAdaptiveMinRightSidebarWidth();
                taskPanel.IsVisible = false; taskPanel.Opacity = 1;
                activityStack.Opacity = 1;
                r.VoltrixAgentHeader.IsVisible = false; r.VoltrixAgentHeader.Opacity = 1; r.AssistantHeader.Opacity = 1;
                rail.IsVisible = false; rail.Opacity = 1;
            }

            _voltrixTransitioning = false;
            _lastAdaptiveSidebarWidth = 0;
            UpdateAdaptiveRightSidebarWidth();
            FitSidebarsToWindow();
        }, TimeSpan.FromMilliseconds(VoltrixMs + 20));
    }




}
