using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using HIDE.Services;

namespace HIDE.AI.Agent
{
    /// <summary>
    /// Minimal Model Context Protocol client over stdio (Settings → MCP Servers): one child process per configured server,
    /// newline-delimited JSON-RPC 2.0. Supports the parts Assistant needs: initialize, tools/list and tools/call.
    /// </summary>
    public sealed class McpClient : IDisposable
    {
        private readonly Process _proc;
        private readonly Dictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
        private readonly object _lock = new();
        private readonly StringBuilder _stderr = new();
        private long _nextId;
        private bool _disposed;

        public string Name { get; }
        public string Status { get; private set; } = "starting";

        private McpClient(string name, Process proc) { Name = name; _proc = proc; }

        public static async Task<McpClient> StartAsync(string name, string command, IEnumerable<string> args, IDictionary<string, string>? env, string? cwd, CancellationToken ct)
        {
            // Commands like npx are .cmd shims on Windows and cannot be started directly, so go through cmd.exe.
            string commandLine = string.Join(" ", new[] { Quote(command) }.Concat(args.Select(Quote)));
            var psi = new ProcessStartInfo("cmd.exe", "/d /s /c \"" + commandLine + "\"")
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
                WorkingDirectory = !string.IsNullOrEmpty(cwd) && Directory.Exists(cwd) ? cwd : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            };
            if (env != null) foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;

            var proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start " + command);
            var client = new McpClient(name, proc);
            _ = Task.Run(client.ReadLoop);
            _ = Task.Run(() => { try { string? l; while ((l = proc.StandardError.ReadLine()) != null) lock (client._stderr) { if (client._stderr.Length < 4000) client._stderr.AppendLine(l); } } catch { } });

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));   // first start may download the package (npx)
            try
            {
                await client.RequestAsync("initialize", new JsonObject
                {
                    ["protocolVersion"] = "2024-11-05",
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "HIDE", ["version"] = "1.0.0" },
                }, timeout.Token);
                client.Notify("notifications/initialized");
                client.Status = "running";
            }
            catch
            {
                string err; lock (client._stderr) err = client._stderr.ToString().Trim();
                client.Dispose();
                throw new InvalidOperationException(err.Length > 0 ? err : "The server did not answer the initialize request.");
            }
            return client;
        }

        private static string Quote(string s) => s.Length > 0 && s.IndexOfAny(new[] { ' ', '\t', '"' }) < 0 ? s : "\"" + s.Replace("\"", "\\\"") + "\"";

        public async Task<List<McpToolInfo>> ListToolsAsync(CancellationToken ct)
        {
            var res = await RequestAsync("tools/list", new JsonObject(), ct);
            var list = new List<McpToolInfo>();
            if (res?["tools"] is JsonArray arr)
                foreach (var t in arr)
                {
                    string? n = t?["name"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(n)) continue;
                    list.Add(new McpToolInfo(n, t?["description"]?.GetValue<string>() ?? "", t?["inputSchema"]?.ToJsonString() ?? "{\"type\":\"object\"}"));
                }
            return list;
        }

        public async Task<(bool ok, string text)> CallToolAsync(string tool, Dictionary<string, object> args, CancellationToken ct)
        {
            var argNode = JsonSerializer.SerializeToNode(args) ?? new JsonObject();
            var res = await RequestAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = argNode }, ct);
            var sb = new StringBuilder();
            if (res?["content"] is JsonArray content)
                foreach (var c in content)
                {
                    string? type = c?["type"]?.GetValue<string>();
                    if (type == "text") sb.AppendLine(c?["text"]?.GetValue<string>());
                    else if (type != null) sb.AppendLine($"[{type} content omitted]");
                }
            bool isError = res?["isError"]?.GetValue<bool>() ?? false;
            return (!isError, sb.ToString().Trim());
        }

        // ---- JSON-RPC ----------------------------------------------------------------

        private async Task<JsonNode?> RequestAsync(string method, JsonNode @params, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            long id;
            lock (_lock) { id = ++_nextId; _pending[id] = tcs; }
            Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = @params });
            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            try { return await tcs.Task.ConfigureAwait(false); }
            finally { lock (_lock) _pending.Remove(id); }
        }

        private void Notify(string method) => Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method });

        private void Send(JsonNode msg)
        {
            lock (_lock)
            {
                if (_disposed) throw new ObjectDisposedException(Name);
                _proc.StandardInput.WriteLine(msg.ToJsonString());
                _proc.StandardInput.Flush();
            }
        }

        private void ReadLoop()
        {
            try
            {
                string? line;
                while ((line = _proc.StandardOutput.ReadLine()) != null)
                {
                    if (line.Length == 0 || line[0] != '{') continue;      // servers may print banners to stdout
                    JsonNode? msg;
                    try { msg = JsonNode.Parse(line); } catch { continue; }
                    var idNode = msg?["id"];
                    if (idNode == null || msg?["method"] != null) continue; // notifications and server->client requests are ignored
                    long id = idNode.GetValue<long>();
                    TaskCompletionSource<JsonNode?>? tcs;
                    lock (_lock) _pending.TryGetValue(id, out tcs);
                    if (tcs == null) continue;
                    if (msg?["error"] is JsonNode err) tcs.TrySetException(new InvalidOperationException(err["message"]?.GetValue<string>() ?? "MCP error"));
                    else tcs.TrySetResult(msg?["result"]);
                }
            }
            catch { }
            finally
            {
                Status = "stopped";
                lock (_lock) foreach (var t in _pending.Values) t.TrySetException(new IOException("The MCP server " + Name + " exited."));
            }
        }

        public void Dispose()
        {
            lock (_lock) { if (_disposed) return; _disposed = true; }
            try { _proc.StandardInput.Close(); } catch { }
            try { if (!_proc.WaitForExit(1000)) _proc.Kill(entireProcessTree: true); } catch { }
            try { _proc.Dispose(); } catch { }
        }
    }

    public sealed record McpToolInfo(string Name, string Description, string InputSchemaJson);

    /// <summary>A server tool exposed to Assistant as <c>mcp.&lt;server&gt;.&lt;tool&gt;</c>. Always confirmed first: Assistant cannot know what a third-party tool does.</summary>
    public sealed class McpTool : IAgentTool
    {
        private readonly McpClient _client;
        private readonly string _remoteName;

        public McpTool(McpClient client, McpToolInfo info)
        {
            _client = client; _remoteName = info.Name;
            Name = $"mcp.{client.Name}.{info.Name}";
            Description = $"[MCP server '{client.Name}'] {info.Description}";
            ParametersJsonSchema = info.InputSchemaJson;
        }

        public string Name { get; }
        public string Description { get; }
        public string ParametersJsonSchema { get; }
        public ToolRiskLevel RiskLevel => ToolRiskLevel.Destructive;

        public async Task<ToolResult> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct = default)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                var (ok, text) = await _client.CallToolAsync(_remoteName, args, timeout.Token);
                return ok ? ToolResult.Ok(text) : ToolResult.Fail(text.Length > 0 ? text : "The tool reported an error.");
            }
            catch (OperationCanceledException) { return ToolResult.Fail("The MCP tool call was cancelled or timed out."); }
            catch (Exception ex) { return ToolResult.Fail("MCP call failed: " + ex.Message); }
        }
    }

    /// <summary>Starts the servers from <c>mcp.configJson</c> and registers their tools with the engine; restarts when the config changes.</summary>
    public sealed class McpManager : IDisposable
    {
        private readonly AgentEngine _engine;
        private readonly List<McpClient> _clients = new();
        private readonly List<string> _toolNames = new();
        private CancellationTokenSource? _cts;

        public event Action<string>? StatusChanged;

        public McpManager(AgentEngine engine) => _engine = engine;

        public IReadOnlyList<McpClient> Clients => _clients;

        public async Task RestartAsync(string? workspace)
        {
            Stop();
            if (!SettingsService.GetBool("mcp.enabled", false)) { StatusChanged?.Invoke("MCP off"); return; }

            JsonNode? root;
            try { root = JsonNode.Parse(SettingsService.GetString("mcp.configJson", "{}")); }
            catch (Exception ex) { StatusChanged?.Invoke("MCP config is not valid JSON: " + ex.Message); return; }
            if (root?["mcpServers"] is not JsonObject servers || servers.Count == 0) { StatusChanged?.Invoke("MCP: no servers configured"); return; }

            var cts = _cts = new CancellationTokenSource();
            int tools = 0, failed = 0;
            foreach (var (name, cfg) in servers)
            {
                if (cts.IsCancellationRequested) return;
                try
                {
                    string? command = cfg?["command"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(command)) throw new InvalidOperationException("no \"command\"");
                    var args = (cfg?["args"] as JsonArray)?.Select(a => a?.ToString() ?? "").ToList() ?? new List<string>();
                    var env = (cfg?["env"] as JsonObject)?.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? "");
                    StatusChanged?.Invoke($"MCP: starting {name}…");
                    var client = await McpClient.StartAsync(SafeName(name), command!, args, env, workspace, cts.Token);
                    _clients.Add(client);
                    foreach (var t in await client.ListToolsAsync(cts.Token))
                    {
                        var tool = new McpTool(client, t);
                        _engine.RegisterTool(tool);
                        _toolNames.Add(tool.Name);
                        tools++;
                    }
                }
                catch (Exception ex) { failed++; StatusChanged?.Invoke($"MCP server '{name}' failed: {ex.Message}"); }
            }
            StatusChanged?.Invoke($"MCP: {tools} tool(s) from {_clients.Count} server(s)" + (failed > 0 ? $", {failed} failed" : ""));
        }

        private static string SafeName(string s) => new string(s.Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_').ToArray());

        public void Stop()
        {
            _cts?.Cancel();
            foreach (var n in _toolNames) _engine.UnregisterTool(n);
            _toolNames.Clear();
            foreach (var c in _clients) c.Dispose();
            _clients.Clear();
        }

        public void Dispose() => Stop();
    }
}
