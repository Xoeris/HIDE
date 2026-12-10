using System;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace HIDE.Models;

public class FileChangeItem
{
    public string FilePath { get; set; } = "";
    public string Status { get; set; } = "";
}

/// <summary>One tool call / background task shown in a reply's activity list.</summary>
public partial class AgentActivityItem : ObservableObject
{
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private string _type = "";
    [ObservableProperty] private string _details = "";
    [ObservableProperty] private string _additions = "";
    [ObservableProperty] private string _deletions = "";
    [ObservableProperty] private bool _isSuccess = true;
    public bool HasSummary => !string.IsNullOrEmpty(Summary);
    public bool HasType => string.IsNullOrEmpty(Summary) && !string.IsNullOrEmpty(Type);
    public bool UseDetailsAsTitle => string.IsNullOrEmpty(Summary) && string.IsNullOrEmpty(Type);
    public bool IsFailed => !IsSuccess;

    partial void OnSummaryChanged(string value) { OnPropertyChanged(nameof(HasSummary)); OnPropertyChanged(nameof(HasType)); OnPropertyChanged(nameof(UseDetailsAsTitle)); }
    partial void OnTypeChanged(string value) { OnPropertyChanged(nameof(HasType)); OnPropertyChanged(nameof(UseDetailsAsTitle)); }
    partial void OnIsSuccessChanged(bool value) => OnPropertyChanged(nameof(IsFailed));
}

public partial class ChatMessage : ObservableObject
{
    public string Role { get; set; } = "";
    public bool IsUser => Role.Equals("User", StringComparison.OrdinalIgnoreCase);
    public bool IsAssistant => !IsUser;
    public ObservableCollection<AgentActivityItem> Activities { get; } = new();
    public ObservableCollection<FileChangeItem> FileChanges { get; } = new();

    [ObservableProperty] private string _content = "";
    [ObservableProperty] private string _time = DateTime.Now.ToString("h:mm tt");
    [ObservableProperty] private string? _thoughtSummary;
    [ObservableProperty] private string? _thoughtDetail;
    [ObservableProperty] private bool _isThoughtExpanded;
    [ObservableProperty] private bool _isThinking;
    [ObservableProperty] private bool _isNativeThinking = true;
    [ObservableProperty] private string? _fileChangesSummary;
    [ObservableProperty] private string? _additionsCount;
    [ObservableProperty] private string? _deletionsCount;
    [ObservableProperty] private bool? _userFeedback;
    [ObservableProperty] private string? _notice;
    [ObservableProperty] private string? _noticeActionLabel;
    [ObservableProperty] private string? _turnStatus;
    /// <summary>The line shown while Assistant works: "55s · 1.2k tokens · Thinking some more…".</summary>
    [ObservableProperty] private string? _liveStatus;
    [ObservableProperty] private string? _effortBadge;

    public string? ThoughtTitle =>
        !string.IsNullOrWhiteSpace(ThoughtSummary) ? ThoughtSummary :
        !string.IsNullOrWhiteSpace(ThoughtDetail) ? "Thought" :
        !string.IsNullOrWhiteSpace(Content) ? "Response" : null;
    public bool HasThoughts => !string.IsNullOrWhiteSpace(ThoughtTitle);
    public bool HasThoughtDetail => !string.IsNullOrWhiteSpace(ThoughtDetail);
    public bool ShowThoughtDetail => IsThoughtExpanded && HasThoughtDetail;
    public bool ShowActivities => !HasThoughts || IsThoughtExpanded;
    public bool HasFileChanges => !string.IsNullOrWhiteSpace(FileChangesSummary);
    public bool ShowFileChanges => HasFileChanges && ShowActivities;
    public bool IsThumbsUp => UserFeedback == true;
    public bool IsThumbsDown => UserFeedback == false;
    public bool HasNotice => !string.IsNullOrWhiteSpace(Notice);
    public bool HasNoticeAction => !string.IsNullOrWhiteSpace(NoticeActionLabel);
    public bool HasTurnStatus => !string.IsNullOrWhiteSpace(TurnStatus);
    public bool HasNoTurnStatus => !HasTurnStatus;
    public bool HasEffortBadge => !string.IsNullOrWhiteSpace(EffortBadge);

    [RelayCommand] private void ToggleThought() => IsThoughtExpanded = !IsThoughtExpanded;

    private void ThoughtChanged()
    {
        OnPropertyChanged(nameof(ThoughtTitle)); OnPropertyChanged(nameof(HasThoughts));
        OnPropertyChanged(nameof(HasThoughtDetail)); OnPropertyChanged(nameof(ShowThoughtDetail));
        OnPropertyChanged(nameof(ShowActivities)); OnPropertyChanged(nameof(ShowFileChanges));
    }
    partial void OnContentChanged(string value) => ThoughtChanged();
    partial void OnThoughtSummaryChanged(string? value) => ThoughtChanged();
    partial void OnThoughtDetailChanged(string? value) => ThoughtChanged();
    partial void OnIsThoughtExpandedChanged(bool value) => ThoughtChanged();
    partial void OnFileChangesSummaryChanged(string? value) { OnPropertyChanged(nameof(HasFileChanges)); OnPropertyChanged(nameof(ShowFileChanges)); }
    partial void OnUserFeedbackChanged(bool? value) { OnPropertyChanged(nameof(IsThumbsUp)); OnPropertyChanged(nameof(IsThumbsDown)); }
    partial void OnNoticeChanged(string? value) => OnPropertyChanged(nameof(HasNotice));
    partial void OnNoticeActionLabelChanged(string? value) => OnPropertyChanged(nameof(HasNoticeAction));
    partial void OnTurnStatusChanged(string? value) { OnPropertyChanged(nameof(HasTurnStatus)); OnPropertyChanged(nameof(HasNoTurnStatus)); }
    partial void OnEffortBadgeChanged(string? value) => OnPropertyChanged(nameof(HasEffortBadge));
}
