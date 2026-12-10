using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HIDE.AI.Xalme;

namespace HIDE.AI.Agent.Tools
{
    /// <summary>
    /// Built-in XCU (Xalme Command Utilities) tool for Assistant.
    /// XCU is bundled directly with HIDE (xcu.exe next to the app)
    /// so it works offline without requiring a separate installation.
    /// Mirrors the full XCU surface: filesystem, dev, time, data, network, etc.
    /// See engine/xalme_xe and utilities crates for the canonical command list.
    /// </summary>
    public class XcuTool : IAgentTool
    {
        public string Name => "xcu";
        // Raw xcu is classified Safe; destructive action detection is done at the
        // AgentEngine dispatch level by inspecting the command argument.
        public ToolRiskLevel RiskLevel => ToolRiskLevel.Safe;
        public string Description => "Universal Xalme Command Utilities (built-in). Use for: ls/cp/mv/del/mk/new/read/here/find/replace, compile/run/detect/test/clean/format/watch, time/date/calendar/timer/stopwatch/alarm, calc/hash/base64/uuid/json/random/size/unit, get/dns/ip, and more. One unified binary for filesystem, dev, time, data, network and system tasks.";
        public string ParametersJsonSchema => @"{
            ""type"": ""object"",
            ""properties"": {
                ""command"": { ""type"": ""string"", ""description"": ""Full XCU command without the leading 'xcu', e.g. 'ls --json src' or 'read main.py' or 'calc 25*4'"" }
            },
            ""required"": [""command""]
        }";

        private string _workspacePath;

        public XcuTool(string workspacePath)
        {
            _workspacePath = workspacePath;
        }

        internal void UpdateWorkspace(string ws) => _workspacePath = ws;

        public async Task<ToolResult> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct = default)
        {
            if (!args.TryGetValue("command", out var cmdObj) || string.IsNullOrWhiteSpace(cmdObj?.ToString()))
                return ToolResult.Fail("Error: Missing 'command' (e.g. 'ls --json .')");

            string commandLine = cmdObj.ToString()!.Trim();
            // Strip accidental leading "xcu " if the model includes it
            if (commandLine.StartsWith("xcu ", StringComparison.OrdinalIgnoreCase))
                commandLine = commandLine.Substring(4).TrimStart();

            string? xcuBin = XalmePaths.FindXcuBinary();
            // Fallback to PATH resolution via 'where' semantics
            if (xcuBin == null || !File.Exists(xcuBin))
            {
                // Try PATH lookup for xcu
                var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
                foreach (var dir in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    try
                    {
                        var cand = Path.Combine(dir, "xcu.exe");
                        if (File.Exists(cand)) { xcuBin = cand; break; }
                        cand = Path.Combine(dir, "xcu");
                        if (File.Exists(cand)) { xcuBin = cand; break; }
                    }
                    catch { }
                }
            }

            if (xcuBin == null || !File.Exists(xcuBin))
                return ToolResult.Fail("ERROR: Built-in XCU binary not found. Expected next to HIDE (xcu.exe) or at Xalme/utilities/target/release/xcu.exe. Run cargo build --release in Xalme/utilities to produce it, or set XCU_BIN.");

            try
            {
                var psi = new ProcessStartInfo(xcuBin, commandLine)
                {
                    WorkingDirectory = Directory.Exists(_workspacePath) ? _workspacePath : Path.GetTempPath(),
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var proc = Process.Start(psi);
                if (proc == null) return ToolResult.Fail("Error: Failed to start XCU process.");

                // Limit output to avoid flooding the model context
                // Read stdout/stderr concurrently to avoid pipe deadlock on large output
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();
                try
                {
                    await proc.WaitForExitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    // Cancellation requested — kill the process cleanly before returning
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    return ToolResult.Fail("XCU command was cancelled by the user.");
                }
                string output = await stdoutTask;
                string error  = await stderrTask;

                if (output.Length > 12000) output = output.Substring(0, 12000) + "\n... [truncated]";
                if (error.Length > 4000) error = error.Substring(0, 4000) + "\n... [truncated]";

                // Success is determined SOLELY by the real process exit code,
                // never by whether stdout/stderr happen to contain certain
                // words. This also fixes a latent bug in the old text-only
                // fallback: a non-zero exit with non-empty stdout and empty
                // stderr used to silently fall through and get returned as
                // if it were a success — it's now correctly reported as a
                // failure regardless of which text branch produced the output.
                bool success = proc.ExitCode == 0;

                string resultText;
                if (proc.ExitCode != 0 && string.IsNullOrWhiteSpace(output))
                    resultText = $"Exit {proc.ExitCode}: {error}".Trim();
                else if (!string.IsNullOrWhiteSpace(error) && proc.ExitCode != 0)
                    resultText = $"Output:\n{output}\nErrors:\n{error}\nExit: {proc.ExitCode}";
                else if (proc.ExitCode != 0)
                    resultText = $"Exit {proc.ExitCode}:\n{output}".Trim();
                else
                    resultText = string.IsNullOrWhiteSpace(output) ? (string.IsNullOrWhiteSpace(error) ? $"Exit {proc.ExitCode}" : error) : output;

                return success ? ToolResult.Ok(resultText) : ToolResult.Fail(resultText);
            }
            catch (Exception ex)
            {
                return ToolResult.Fail($"Error executing XCU: {ex.Message}");
            }
        }
    }
}
