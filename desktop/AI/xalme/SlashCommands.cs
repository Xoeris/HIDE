using System;
using System.Collections.Generic;
using System.Linq;
using HIDE.AI.Agent;
using HIDE.AI.ModelManager;

namespace HIDE.AI.Xalme
{
    public class SlashCommandResult
    {
        public bool Handled { get; set; }
        public string? Response { get; set; }

        public static SlashCommandResult NotHandled() => new SlashCommandResult { Handled = false };
        public static SlashCommandResult Ok(string response) => new SlashCommandResult { Handled = true, Response = response };
    }

    /// <summary>
    /// Ports the Xalme CLI's slash-command REPL behavior into the Assistant chat
    /// panel. Commands that make sense in a GUI are handled locally and echo
    /// a system bubble; everything else falls through to the agent.
    /// </summary>
    public class SlashCommandProcessor
    {
        private readonly List<string> _pendingNotes = new();

        /// <summary>Injected so this class stays decoupled from IDEWindow.</summary>
        public Func<string?>? ResolveCwd { get; set; }
        public Func<string?>? ResolveCurrentModelName { get; set; }
        public Func<IReadOnlyCollection<IAgentTool>>? ResolveTools { get; set; }
        public Action? ResetConversation { get; set; }

        public void AttachNote(string note) => _pendingNotes.Add(note);

        /// <summary>
        /// Returns queued /btw notes formatted like the CLI does, or null.
        /// </summary>
        public string? TakeNotes()
        {
            if (_pendingNotes.Count == 0) return null;
            var joined = string.Join("\n", _pendingNotes.Select(n =>
                $"[Note from user, not a request to act on yet] {n}"));
            _pendingNotes.Clear();
            return joined;
        }

        public bool IsSlashCommand(string input)
        {
            return input.StartsWith("/") && input.Trim().Length > 1;
        }

        public SlashCommandResult Handle(string input)
        {
            var trimmed = input.Trim();
            if (!IsSlashCommand(trimmed)) return SlashCommandResult.NotHandled();

            var parts = trimmed.Split(new[] { ' ' }, 2);
            var cmd = parts[0].ToLowerInvariant();
            var arg = parts.Length > 1 ? parts[1].Trim() : "";

            switch (cmd)
            {
                case "/help":
                    return SlashCommandResult.Ok(HelpText());

                case "/clear":
                    ResetConversation?.Invoke();
                    return SlashCommandResult.Ok("L (no content)");

                case "/cwd":
                    return SlashCommandResult.Ok("L " + (ResolveCwd?.Invoke() ?? "(no workspace open)"));

                case "/tools":
                    return SlashCommandResult.Ok(ToolsText());

                case "/xtf":
                    return SlashCommandResult.Ok(HandleXtf(arg));

                case "/docs":
                    return SlashCommandResult.Ok(HandleDocs(arg));

                case "/models":
                    return SlashCommandResult.Ok(HandleModels(arg));

                case "/model":
                    return SlashCommandResult.Ok(string.IsNullOrEmpty(arg)
                        ? $"Current model: {ResolveCurrentModelName?.Invoke() ?? "(none selected)"}\nUse the LOCAL LLM dropdown to switch between Xalme Models (.xesc) and GGUF models."
                        : $"Model switching in HIDE happens via the LOCAL LLM dropdown below the chat.");

                case "/btw":
                    if (string.IsNullOrEmpty(arg)) return SlashCommandResult.Ok("Usage: /btw <note>");
                    AttachNote(arg);
                    return SlashCommandResult.Ok("Noted - will be included as context with your next message.");

                case "/xem":
                    return SlashCommandResult.Ok(GetXemStatusSync());

                case "/providers":
                    return SlashCommandResult.Ok(ProvidersText());

                case "/release-notes":
                    return SlashCommandResult.Ok(
                        "HIDE - Assistant (Xalme integration)\n" +
                        "  v1.0.0 - Assistant agent with ReAct tools inside the right sidebar.\n" +
                        "  v1.1.0 - Xalme-XE native engine + Xalme Models (.xesc) support.\n" +
                        "  v1.1.1 - XEM knowledge injection and Xalme CLI slash commands.");

                case "/exit":
                case "/quit":
                    return SlashCommandResult.Ok("Tip: close the window to exit HIDE.");

                default:
                    return SlashCommandResult.Ok($"Unknown command: {cmd}  (try /help)");
            }
        }

        private static string HelpText()
        {
            return
                "Available commands:\n" +
                "  /help            Show this help\n" +
                "  /clear           Clear conversation history\n" +
                "  /cwd             Show current workspace directory\n" +
                "  /tools           Show agent tools available to Assistant\n" +
                "  /xtf [path]      Render an .xtf document as readable Markdown\n" +
                "  /docs            List available .xtf docs (cli/models/apex/engine/utilities)\n" +
                "  /models          List registered Xalme Models (.xesc) - forge/atlas\n" +
                "  /model [name]    Show current model info\n" +
                "  /btw <note>      Add side-note to next message without a full turn\n" +
                "  /xem             XEM knowledge repository status\n" +
                "  /providers       List available inference providers\n" +
                "  /release-notes   Version history";
        }

        private string ToolsText()
        {
            var tools = ResolveTools?.Invoke();
            if (tools == null || tools.Count == 0)
                return "No agent tools registered (open a workspace first).";

            var lines = tools.Select(t => $"- {t.Name}: {t.Description}");
            return "Tools available to Assistant:\n" + string.Join("\n", lines);
        }

        private static string ProvidersText()
        {
            var lines = new List<string>
            {
                "Available providers:",
                "- Xalme-XE (Native Transformer) - runs .xesc Xalme Models via xalme_xe (forge=default, atlas=co-installed)"
            };

            try
            {
                var caps = XalmeWorker.Instance.Capabilities;
                if (caps != null && caps.EngineFound && !string.IsNullOrEmpty(caps.EnginePath))
                    lines.Add($"    engine: {caps.EnginePath}");
                else
                    lines.Add("    engine: not found (set XALME_ENGINE_PATH)");
            }
            catch
            {
                lines.Add("    engine: not probed yet");
            }

            lines.Add("- Llama Native (GGUF via HIDEBridge.dll)");
            lines.Add("- Ollama (local server at localhost:11434)");
            lines.Add("");
            lines.Add("XCU utilities (xcu) and APEX toolchain are available as agent tools when the workspace trusts local execution.");
            return string.Join("\n", lines);
        }

        private static string HandleXtf(string arg)
        {
            try
            {
                string path = arg.Trim().Trim('"');
                if (string.IsNullOrEmpty(path))
                    return "Usage: /xtf <path-to-.xtf>\nExample: /xtf E:\\...\\Xalme\\docs\\cli.xtf";

                if (!System.IO.File.Exists(path))
                {
                    // Try resolving relative to Xalme docs
                    var xalmeDocs = XalmePaths.FindXtfDocs();
                    var match = xalmeDocs.FirstOrDefault(p => p.EndsWith(path, StringComparison.OrdinalIgnoreCase));
                    if (match != null) path = match;
                }

                if (!System.IO.File.Exists(path))
                    return $"File not found: {arg}";

                // Prefer native C# renderer; falls back to worker if file is large or has engine-specific extensions
                try
                {
                    return XtfDocument.RenderFile(path);
                }
                catch (Exception ex)
                {
                    return $"XTF parse error: {ex.Message}";
                }
            }
            catch (Exception ex)
            {
                return $"XTF error: {ex.Message}";
            }
        }

        private static string HandleDocs(string arg)
        {
            var docs = XalmePaths.FindXtfDocs().ToList();
            if (docs.Count == 0) return "No .xtf docs found. Ensure Xalme/docs/*.xtf exists.";
            var lines = new List<string> { "Available XTF docs:" };
            foreach (var d in docs) lines.Add($"- {System.IO.Path.GetFileName(d)}  ({d})");
            lines.Add("\nUse /xtf <path> to render one.");
            lines.Add("Also available via engine: xalme-xe render <file> --no-meta");
            return string.Join("\n", lines);
        }

        private static string HandleModels(string arg)
        {
            var (preferred, all) = XalmePaths.FindPreferredAndAllModels();
            if (all.Count == 0) return "No .xesc models found. Check Xalme/cli/xalme_cli/models/ and HIDE models folder.";
            var lines = new List<string> { "Registered Xalme Models (.xesc):" };
            foreach (var p in all)
            {
                var marker = p == preferred ? " [default]" : "";
                var name = System.IO.Path.GetFileName(p);
                string arch = "";
                if (XescFormat.TryReadHeader(p, out var hdr) && hdr != null)
                {
                    var paramStr = hdr.ApproxParameterCount > 0 ? $"~{hdr.ApproxParameterCount / 1_000_000}M" : "";
                    var ctx = hdr.BlockSize?.ToString() ?? "?";
                    arch = $" - {hdr.Name ?? name} v{hdr.Version ?? "?"} {paramStr} ctx={ctx}";
                }
                lines.Add($"- {name}{marker}{arch}");
            }
            lines.Add($"\nDefault: {System.IO.Path.GetFileName(preferred ?? all[0])} (xalme1.1-forge.xesc when present)");
            return string.Join("\n", lines);
        }

        private static string GetXemStatusSync()
        {
            // Fire-and-forget refresh with a short wait; keeps handler sync.
            var task = XemKnowledge.GetStatusSummaryAsync();
            try
            {
                if (task.Wait(TimeSpan.FromSeconds(5))) return task.Result;
            }
            catch { }
            return "XEM status unavailable (worker not reachable).";
        }
    }
}
