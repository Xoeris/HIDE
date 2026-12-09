using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HIDE.AI.Agent.Tools
{
    public class ExplicitXcuTool : IAgentTool
    {
        private readonly XcuTool _baseTool;
        private readonly string _name;
        private readonly string _description;
        private readonly string _jsonSchema;
        private readonly ToolRiskLevel _riskLevel;
        private readonly Func<Dictionary<string, object>, string> _argsToCmdMapper;

        public string Name => _name;
        public string Description => _description;
        public string ParametersJsonSchema => _jsonSchema;
        public ToolRiskLevel RiskLevel => _riskLevel;

        public ExplicitXcuTool(XcuTool baseTool, string name, string description, string jsonSchema,
            Func<Dictionary<string, object>, string> argsToCmdMapper,
            ToolRiskLevel riskLevel = ToolRiskLevel.Safe)
        {
            _baseTool = baseTool;
            _name = name;
            _description = description;
            _jsonSchema = jsonSchema;
            _riskLevel = riskLevel;
            _argsToCmdMapper = argsToCmdMapper;
        }

        public async Task<ToolResult> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct = default)
        {
            try
            {
                string command = _argsToCmdMapper(args);
                var xcuArgs = new Dictionary<string, object> { { "command", command } };
                return await _baseTool.ExecuteAsync(xcuArgs, ct);
            }
            catch (Exception ex)
            {
                return ToolResult.Fail($"Error executing {_name}: {ex.Message}");
            }
        }

        internal void UpdateWorkspace(string ws) => _baseTool?.UpdateWorkspace(ws);
        
        public static IEnumerable<IAgentTool> CreateStandardSuite(string workspacePath)
        {
            var xcu = new XcuTool(workspacePath);
            var fs = new FileSystemTool(workspacePath);

            // Filesystem tools exposed as xcu.* — read ops are Safe, write/delete ops are Destructive
            yield return new NativeFsTool("xcu.read", "Reads a file via XCU",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"} }, \"required\": [\"path\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "read" }, { "path", args["path"] } }, ct), fs,
                ToolRiskLevel.Safe);

            yield return new NativeFsTool("xcu.write", "Writes content to a file via XCU",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"}, \"content\": {\"type\":\"string\"} }, \"required\": [\"path\", \"content\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "write" }, { "path", args["path"] }, { "content", args["content"] } }, ct), fs,
                ToolRiskLevel.Destructive);

            yield return new NativeFsTool("xcu.create", "Creates a file via XCU (alias for write)",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"}, \"content\": {\"type\":\"string\"} }, \"required\": [\"path\"] }",
                async (args, ct) => {
                    string path = args.TryGetValue("path", out var p) ? p.ToString()! : "";
                    string content = args.TryGetValue("content", out var c) ? c.ToString()! : "";
                    return await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "write" }, { "path", path }, { "content", content } }, ct);
                }, fs, ToolRiskLevel.Destructive);

            yield return new NativeFsTool("xcu.patch", "Patches a file via XCU (unique replace)",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"}, \"old_str\": {\"type\":\"string\"}, \"new_str\": {\"type\":\"string\"} }, \"required\": [\"path\", \"old_str\", \"new_str\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "edit" }, { "path", args["path"] }, { "old_str", args["old_str"] }, { "new_str", args["new_str"] } }, ct), fs,
                ToolRiskLevel.Destructive);

            yield return new NativeFsTool("xcu.mkdir", "Creates a directory via XCU",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"} }, \"required\": [\"path\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "create_dir" }, { "path", args["path"] } }, ct), fs,
                ToolRiskLevel.Destructive);

            yield return new NativeFsTool("xcu.remove", "Deletes a file or directory via XCU",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"} }, \"required\": [\"path\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "delete" }, { "path", args["path"] } }, ct), fs,
                ToolRiskLevel.Destructive);

            yield return new NativeFsTool("xcu.move", "Moves/renames via XCU",
                "{ \"type\": \"object\", \"properties\": { \"source\": {\"type\":\"string\"}, \"destination\": {\"type\":\"string\"} }, \"required\": [\"source\", \"destination\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "move" }, { "source", args["source"] }, { "destination", args["destination"] } }, ct), fs,
                ToolRiskLevel.Destructive);

            yield return new NativeFsTool("xcu.copy", "Copies via XCU",
                "{ \"type\": \"object\", \"properties\": { \"source\": {\"type\":\"string\"}, \"destination\": {\"type\":\"string\"} }, \"required\": [\"source\", \"destination\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "copy" }, { "source", args["source"] }, { "destination", args["destination"] } }, ct), fs,
                ToolRiskLevel.Destructive);

            yield return new NativeFsTool("xcu.list", "Lists directory contents via XCU",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"} }, \"required\": [\"path\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "list" }, { "path", args.TryGetValue("path", out var p) ? p.ToString()! : "" } }, ct), fs,
                ToolRiskLevel.Safe);

            yield return new NativeFsTool("xcu.tree", "Recursive tree of directory via XCU",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"} }, \"required\": [\"path\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "list" }, { "path", args.TryGetValue("path", out var p) ? p.ToString()! : "" } }, ct), fs,
                ToolRiskLevel.Safe);

            yield return new NativeFsTool("xcu.stat", "Stat file/directory via XCU",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"} }, \"required\": [\"path\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "list" }, { "path", System.IO.Path.GetDirectoryName(args["path"].ToString()!) ?? "" } }, ct), fs,
                ToolRiskLevel.Safe);

            yield return new NativeFsTool("xcu.search", "Searches files via XCU",
                "{ \"type\": \"object\", \"properties\": { \"query\": {\"type\":\"string\"}, \"path\": {\"type\":\"string\"} }, \"required\": [\"query\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "search" }, { "query", args["query"] }, { "path", args.TryGetValue("path", out var pp) ? pp.ToString()! : "" } }, ct), fs,
                ToolRiskLevel.Safe);

            // Line-number tools: read a range or a window around a line ("go to"), insert after a line, delete or replace a range.
            yield return new NativeFsTool("xcu.lines", "Reads numbered lines of a file: a range (start_line..end_line) or a window around 'line' (+/- 'context', default 5)",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"}, \"start_line\": {\"type\":\"integer\"}, \"end_line\": {\"type\":\"integer\"}, \"line\": {\"type\":\"integer\"}, \"context\": {\"type\":\"integer\"} }, \"required\": [\"path\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object>(args) { ["action"] = "read_lines" }, ct), fs,
                ToolRiskLevel.Safe);

            yield return new NativeFsTool("xcu.insert", "Inserts 'text' AFTER line number 'line' of a file (0 = at the top); keeps the file's line endings",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"}, \"line\": {\"type\":\"integer\"}, \"text\": {\"type\":\"string\"} }, \"required\": [\"path\", \"line\", \"text\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object>(args) { ["action"] = "insert" }, ct), fs,
                ToolRiskLevel.Destructive);

            yield return new NativeFsTool("xcu.delete_lines", "Deletes lines start_line..end_line (end_line defaults to start_line) from a file",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"}, \"start_line\": {\"type\":\"integer\"}, \"end_line\": {\"type\":\"integer\"} }, \"required\": [\"path\", \"start_line\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object>(args) { ["action"] = "delete_lines" }, ct), fs,
                ToolRiskLevel.Destructive);

            yield return new NativeFsTool("xcu.replace_lines", "Replaces lines start_line..end_line with 'text' (which may be several lines)",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"}, \"start_line\": {\"type\":\"integer\"}, \"end_line\": {\"type\":\"integer\"}, \"text\": {\"type\":\"string\"} }, \"required\": [\"path\", \"start_line\", \"text\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object>(args) { ["action"] = "replace_lines" }, ct), fs,
                ToolRiskLevel.Destructive);

            // fs.* aliases — same risk levels as xcu.* equivalents
            yield return new NativeFsTool("fs.read", "Reads a file (alias, prefer xcu.read)",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"} }, \"required\": [\"path\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "read" }, { "path", args["path"] } }, ct), fs,
                ToolRiskLevel.Safe);
            yield return new NativeFsTool("fs.write", "Writes content (alias, prefer xcu.write)",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"}, \"content\": {\"type\":\"string\"} }, \"required\": [\"path\", \"content\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "write" }, { "path", args["path"] }, { "content", args["content"] } }, ct), fs,
                ToolRiskLevel.Destructive);
            yield return new NativeFsTool("fs.create", "Creates a file (alias, prefer xcu.create)",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"}, \"content\": {\"type\":\"string\"} }, \"required\": [\"path\"] }",
                async (args, ct) => {
                    string path = args.TryGetValue("path", out var p) ? p.ToString()! : "";
                    string content = args.TryGetValue("content", out var c) ? c.ToString()! : "";
                    return await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "write" }, { "path", path }, { "content", content } }, ct);
                }, fs, ToolRiskLevel.Destructive);
            yield return new NativeFsTool("fs.mkdir", "Creates a directory (alias, prefer xcu.mkdir)",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"} }, \"required\": [\"path\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "create_dir" }, { "path", args["path"] } }, ct), fs,
                ToolRiskLevel.Destructive);
            yield return new NativeFsTool("fs.remove", "Deletes a file (alias, prefer xcu.remove)",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"} }, \"required\": [\"path\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "delete" }, { "path", args["path"] } }, ct), fs,
                ToolRiskLevel.Destructive);
            yield return new NativeFsTool("fs.list", "Lists directory (alias, prefer xcu.list)",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"} }, \"required\": [\"path\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "list" }, { "path", args.TryGetValue("path", out var p) ? p.ToString()! : "" } }, ct), fs,
                ToolRiskLevel.Safe);
            yield return new NativeFsTool("fs.tree", "Tree directory (alias, prefer xcu.tree)",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"} }, \"required\": [\"path\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "list" }, { "path", args.TryGetValue("path", out var p) ? p.ToString()! : "" } }, ct), fs,
                ToolRiskLevel.Safe);
            yield return new NativeFsTool("fs.stat", "Stat file (alias, prefer xcu.stat)",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"} }, \"required\": [\"path\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "list" }, { "path", System.IO.Path.GetDirectoryName(args["path"].ToString()!) ?? "" } }, ct), fs,
                ToolRiskLevel.Safe);
            yield return new NativeFsTool("fs.search", "Searches files (alias, prefer xcu.search)",
                "{ \"type\": \"object\", \"properties\": { \"query\": {\"type\":\"string\"}, \"path\": {\"type\":\"string\"} }, \"required\": [\"query\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "search" }, { "query", args["query"] }, { "path", args.TryGetValue("path", out var pp) ? pp.ToString()! : "" } }, ct), fs,
                ToolRiskLevel.Safe);
            yield return new NativeFsTool("fs.move", "Moves/renames (alias, prefer xcu.move)",
                "{ \"type\": \"object\", \"properties\": { \"source\": {\"type\":\"string\"}, \"destination\": {\"type\":\"string\"} }, \"required\": [\"source\", \"destination\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "move" }, { "source", args["source"] }, { "destination", args["destination"] } }, ct), fs,
                ToolRiskLevel.Destructive);
            yield return new NativeFsTool("fs.copy", "Copies (alias, prefer xcu.copy)",
                "{ \"type\": \"object\", \"properties\": { \"source\": {\"type\":\"string\"}, \"destination\": {\"type\":\"string\"} }, \"required\": [\"source\", \"destination\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "copy" }, { "source", args["source"] }, { "destination", args["destination"] } }, ct), fs,
                ToolRiskLevel.Destructive);
            yield return new NativeFsTool("fs.patch", "Patches file (alias, prefer xcu.patch)",
                "{ \"type\": \"object\", \"properties\": { \"path\": {\"type\":\"string\"}, \"old_str\": {\"type\":\"string\"}, \"new_str\": {\"type\":\"string\"} }, \"required\": [\"path\", \"old_str\", \"new_str\"] }",
                async (args, ct) => await fs.ExecuteAsync(new Dictionary<string, object> { { "action", "edit" }, { "path", args["path"] }, { "old_str", args["old_str"] }, { "new_str", args["new_str"] } }, ct), fs,
                ToolRiskLevel.Destructive);

            // shell.run is destructive by default (arbitrary commands)
            yield return new ExplicitXcuTool(xcu, "shell.run", "Runs a terminal command via XCU",
                "{ \"type\": \"object\", \"properties\": { \"command\": {\"type\":\"string\"}, \"cwd\": {\"type\":\"string\"} }, \"required\": [\"command\"] }",
                args =>
                {
                    string cmd = args["command"].ToString()!;
                    return $"run \"cmd.exe /c {cmd.Replace("\"", "\\\"")}\"";
                },
                riskLevel: ToolRiskLevel.Destructive);
            // Keep xcu raw for advanced usage, but distinct
            yield return xcu;
        }

        internal sealed class NativeFsTool : IAgentTool
        {
            private readonly string _name;
            private readonly string _desc;
            private readonly string _schema;
            private readonly ToolRiskLevel _risk;
            private readonly Func<Dictionary<string, object>, CancellationToken, Task<ToolResult>> _executor;
            internal readonly FileSystemTool Fs;

            public NativeFsTool(string name, string desc, string schema,
                Func<Dictionary<string, object>, CancellationToken, Task<ToolResult>> executor,
                FileSystemTool fs, ToolRiskLevel riskLevel = ToolRiskLevel.Safe)
            {
                _name = name; _desc = desc; _schema = schema;
                _executor = executor; Fs = fs; _risk = riskLevel;
            }

            public string Name => _name;
            public string Description => _desc;
            public string ParametersJsonSchema => _schema;
            public ToolRiskLevel RiskLevel => _risk;
            public Task<ToolResult> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct = default)
                => _executor(args, ct);
            internal void UpdateWorkspace(string ws) { if (Fs != null) Fs.WorkspacePath = ws; }
        }
    }
}
