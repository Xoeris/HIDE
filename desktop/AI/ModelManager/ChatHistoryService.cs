using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace HIDE.AI.ModelManager
{
    public class ChatSessionMessage
    {
        public string Role { get; set; } = "user";
        public string Content { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; } = DateTime.Now;
    }

    public class ChatSession
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Title { get; set; } = "New Chat";
        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public DateTime UpdatedAt { get; set; } = DateTime.Now;
        public string ModelName { get; set; } = string.Empty;
        public string WorkspacePath { get; set; } = string.Empty;
        public List<ChatSessionMessage> Messages { get; set; } = new();
    }

    public static class ChatHistoryService
    {
        private static readonly string HistoryDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "HIDE", "chats");
        private static readonly string HistoryFilePath = Path.Combine(HistoryDir, "sessions.json");
        private static readonly object FileLock = new();

        public static List<ChatSession> LoadSessions()
        {
            lock (FileLock)
            {
                try
                {
                    if (!File.Exists(HistoryFilePath)) return new List<ChatSession>();
                    string json = File.ReadAllText(HistoryFilePath);
                    var list = JsonSerializer.Deserialize<List<ChatSession>>(json);
                    return list?.OrderByDescending(s => s.UpdatedAt).ToList() ?? new List<ChatSession>();
                }
                catch
                {
                    return new List<ChatSession>();
                }
            }
        }

        public static void SaveSession(ChatSession session)
        {
            if (session == null || session.Messages.Count == 0) return;

            lock (FileLock)
            {
                try
                {
                    if (!Directory.Exists(HistoryDir))
                    {
                        Directory.CreateDirectory(HistoryDir);
                    }

                    var sessions = LoadSessions();
                    var existingIdx = sessions.FindIndex(s => s.Id == session.Id);

                    session.UpdatedAt = DateTime.Now;
                    if (string.IsNullOrWhiteSpace(session.Title) || session.Title == "New Chat")
                    {
                        var firstUser = session.Messages.FirstOrDefault(m => m.Role.Equals("user", StringComparison.OrdinalIgnoreCase));
                        if (firstUser != null && !string.IsNullOrWhiteSpace(firstUser.Content))
                        {
                            session.Title = firstUser.Content.Trim();
                            if (session.Title.Length > 36)
                                session.Title = session.Title.Substring(0, 36) + "...";
                        }
                    }

                    if (existingIdx >= 0)
                    {
                        sessions[existingIdx] = session;
                    }
                    else
                    {
                        sessions.Insert(0, session);
                    }

                    // Keep up to 50 most recent sessions
                    if (sessions.Count > 50)
                    {
                        sessions = sessions.Take(50).ToList();
                    }

                    var options = new JsonSerializerOptions { WriteIndented = true };
                    string json = JsonSerializer.Serialize(sessions, options);
                    File.WriteAllText(HistoryFilePath, json);
                }
                catch { }
            }
        }

        public static void DeleteSession(string sessionId)
        {
            lock (FileLock)
            {
                try
                {
                    var sessions = LoadSessions();
                    sessions.RemoveAll(s => s.Id == sessionId);
                    var options = new JsonSerializerOptions { WriteIndented = true };
                    string json = JsonSerializer.Serialize(sessions, options);
                    File.WriteAllText(HistoryFilePath, json);
                }
                catch { }
            }
        }

        public static void ClearAllSessions()
        {
            lock (FileLock)
            {
                try
                {
                    if (File.Exists(HistoryFilePath))
                    {
                        File.Delete(HistoryFilePath);
                    }
                }
                catch { }
            }
        }
    }
}
