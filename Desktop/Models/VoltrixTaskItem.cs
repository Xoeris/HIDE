using System;
using System.ComponentModel;
using System.Text.Json.Serialization;
using Avalonia.Media;

namespace HIDE.Models;

public enum VoltrixTaskKind
{
    UserTask,   // created by the user
    AgentRun,   // created automatically when the agent starts a multi-step run
}

public enum VoltrixTaskStatus { Idle, Running, Completed, Failed, Cancelled }

/// <summary>
/// One entry in the Voltrix task panel (ported from the WPF VoltrixTaskItem). Every task is linked to a chat session through
/// <see cref="ChatSessionId"/>, so selecting a task brings its whole conversation back into Assistant.
/// </summary>
public class VoltrixTaskItem : INotifyPropertyChanged
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public VoltrixTaskKind Kind { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
    public string ChatSessionId { get; set; } = Guid.NewGuid().ToString();
    public int MessageCount { get; set; }

    private string _title = "New Task";
    public string Title { get => _title; set { _title = value; UpdatedAt = DateTime.Now; Raise(nameof(Title)); } }

    private string? _subTitle;
    public string? SubTitle { get => _subTitle; set { _subTitle = value; UpdatedAt = DateTime.Now; Raise(nameof(SubTitle)); } }

    private string? _description;
    public string? Description { get => _description; set { _description = value; UpdatedAt = DateTime.Now; Raise(nameof(Description)); } }

    private VoltrixTaskStatus _status = VoltrixTaskStatus.Idle;
    public VoltrixTaskStatus Status
    {
        get => _status;
        set { _status = value; Raise(nameof(Status)); Raise(nameof(StatusColor)); Raise(nameof(StatusText)); Raise(nameof(HasStatus)); Raise(nameof(IsRunning)); }
    }

    [JsonIgnore] public bool IsRunning => _status == VoltrixTaskStatus.Running;

    /// <summary>The status badge only shows once the task has actually done something.</summary>
    [JsonIgnore] public bool HasStatus => _status != VoltrixTaskStatus.Idle;

    [JsonIgnore]
    public IBrush StatusColor => new SolidColorBrush(Color.Parse(_status switch
    {
        VoltrixTaskStatus.Running => "#32F18A",
        VoltrixTaskStatus.Completed => "#00C896",
        VoltrixTaskStatus.Failed => "#FF5555",
        VoltrixTaskStatus.Cancelled => "#888888",
        _ => "#555555",
    }));

    [JsonIgnore]
    public string StatusText => _status switch
    {
        VoltrixTaskStatus.Running => "Running",
        VoltrixTaskStatus.Completed => "Completed",
        VoltrixTaskStatus.Failed => "Failed",
        VoltrixTaskStatus.Cancelled => "Cancelled",
        _ => "Idle",
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
