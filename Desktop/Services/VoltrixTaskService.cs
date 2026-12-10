using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using HIDE.AI.ModelManager;
using HIDE.Models;

namespace HIDE.Services;

/// <summary>Stores the Voltrix task list in %APPDATA%\HIDE\voltrix\tasks.json (ported from the WPF VoltrixTaskService).</summary>
public static class VoltrixTaskService
{
    private static readonly string TasksDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HIDE", "voltrix");
    private static readonly string TasksFile = Path.Combine(TasksDir, "tasks.json");
    private static readonly object Gate = new();

    public static List<VoltrixTaskItem> LoadTasks()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(TasksFile)) return new List<VoltrixTaskItem>();
                var list = JsonSerializer.Deserialize<List<VoltrixTaskItem>>(File.ReadAllText(TasksFile));
                return list?.OrderByDescending(t => t.UpdatedAt).ToList() ?? new List<VoltrixTaskItem>();
            }
            catch { return new List<VoltrixTaskItem>(); }
        }
    }

    public static void SaveTasks(IEnumerable<VoltrixTaskItem> tasks)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(TasksDir);
                File.WriteAllText(TasksFile, JsonSerializer.Serialize(tasks.OrderByDescending(t => t.UpdatedAt).ToList(), new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }
    }

    /// <summary>Removes the task from disk together with the chat session it owns.</summary>
    public static void DeleteTaskWithChat(VoltrixTaskItem task)
    {
        lock (Gate)
        {
            try
            {
                var tasks = LoadTasks();
                tasks.RemoveAll(t => t.Id == task.Id);
                SaveTasks(tasks);
                if (!string.IsNullOrEmpty(task.ChatSessionId)) ChatHistoryService.DeleteSession(task.ChatSessionId);
            }
            catch { }
        }
    }

    public static string ExportTaskToMarkdown(VoltrixTaskItem task)
    {
        var lines = new List<string> { $"# {task.Title}", "", $"- **Id:** {task.Id}", $"- **Created:** {task.CreatedAt:yyyy-MM-dd HH:mm}",
            $"- **Updated:** {task.UpdatedAt:yyyy-MM-dd HH:mm}", $"- **Status:** {task.StatusText}" };
        if (!string.IsNullOrEmpty(task.Description)) lines.Add($"- **Description:** {task.Description}");
        lines.Add("");
        try
        {
            var session = ChatHistoryService.LoadSessions().FirstOrDefault(s => s.Id == task.ChatSessionId);
            if (session is { Messages.Count: > 0 })
            {
                lines.Add($"## Chat History ({session.Messages.Count} messages)");
                lines.Add("");
                foreach (var m in session.Messages)
                {
                    lines.Add($"### {(m.Role.Equals("user", StringComparison.OrdinalIgnoreCase) ? "User" : "Assistant")} ({m.Timestamp:HH:mm})");
                    lines.Add(m.Content);
                    lines.Add("");
                }
            }
            else lines.Add("_No chat messages yet._");
        }
        catch { }
        return string.Join(Environment.NewLine, lines);
    }
}
