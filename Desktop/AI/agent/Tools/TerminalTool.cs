using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace HIDE.AI.Agent.Tools
{
    public class TerminalTool : IAgentTool
    {
        public string Name => "terminal";
        // Shell commands can delete, overwrite, or reconfigure the system.
        public ToolRiskLevel RiskLevel => ToolRiskLevel.Destructive;
        public string Description => "Execute shell commands (CMD, PowerShell, python, java, git, etc.) in the workspace or system.";
        public string ParametersJsonSchema => @"{
            ""type"": ""object"",
            ""properties"": {
                ""command"": { ""type"": ""string"", ""description"": ""The shell command to execute, e.g. 'dir', 'python script.py', 'powershell Get-ChildItem', 'git status'"" },
                ""shell"": { ""type"": ""string"", ""enum"": [""cmd"", ""powershell""], ""description"": ""Shell environment to use (default is cmd)"" }
            },
            ""required"": [""command""]
        }";

        private string _workspacePath;
        public string WorkspacePath
        {
            get => _workspacePath;
            set => _workspacePath = value;
        }

        public TerminalTool(string workspacePath)
        {
            _workspacePath = workspacePath;
        }

        public async Task<ToolResult> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct = default)
        {
            if (!args.TryGetValue("command", out var cmdObj) || string.IsNullOrWhiteSpace(cmdObj?.ToString()))
                return ToolResult.Fail("Error: Missing command.");

            string command = cmdObj.ToString()!.Trim();
            string shell = args.TryGetValue("shell", out var shellObj) ? shellObj?.ToString()?.ToLowerInvariant() ?? "cmd" : "cmd";

            try
            {
                string workingDir = (!string.IsNullOrWhiteSpace(_workspacePath) && System.IO.Directory.Exists(_workspacePath))
                    ? _workspacePath
                    : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

                ProcessStartInfo processInfo;
                if (shell == "powershell" || command.StartsWith("powershell ", StringComparison.OrdinalIgnoreCase))
                {
                    string psCmd = command.StartsWith("powershell ", StringComparison.OrdinalIgnoreCase)
                        ? command.Substring(11).Trim()
                        : command;
                    processInfo = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"{psCmd}\"");
                }
                else
                {
                    processInfo = new ProcessStartInfo("cmd.exe", "/c " + command);
                }

                processInfo.WorkingDirectory = workingDir;
                processInfo.RedirectStandardOutput = true;
                processInfo.RedirectStandardError = true;
                processInfo.UseShellExecute = false;
                processInfo.CreateNoWindow = true;

                using var process = Process.Start(processInfo);
                if (process == null) return ToolResult.Fail("Error: Failed to start process.");

                // Read stdout/stderr concurrently to avoid pipe deadlock on large output
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();
                try
                {
                    await process.WaitForExitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    return ToolResult.Fail("Terminal command was cancelled by the user.");
                }
                string output = await stdoutTask;
                string error  = await stderrTask;

                if (output.Length > 15000) output = output.Substring(0, 15000) + "\n... [truncated]";
                if (error.Length > 5000) error = error.Substring(0, 5000) + "\n... [truncated]";

                // Success is determined SOLELY by the real process exit code.
                // A non-empty stderr with exit code 0 is common and legitimate
                // (progress logs, deprecation warnings, npm/pip notices) and
                // must never be misread as a failure.
                if (process.ExitCode != 0)
                {
                    return ToolResult.Fail($"Exit Code: {process.ExitCode}\nOutput:\n{output}\nError:\n{error}".Trim());
                }

                if (!string.IsNullOrEmpty(error))
                    return ToolResult.Ok($"Output:\n{output}\nErrors:\n{error}".Trim());

                return ToolResult.Ok(string.IsNullOrWhiteSpace(output) ? "(Command completed with no output)" : output);
            }
            catch (Exception ex)
            {
                return ToolResult.Fail($"Error executing command: {ex.Message}");
            }
        }
    }
}
