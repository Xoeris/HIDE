using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace HIDE.AI.Agent
{
    /// <summary>
    /// Risk classification for a tool. The dispatch layer uses this to gate
    /// destructive operations behind a confirmation step — independently of
    /// which feature triggered the call, so newly registered tools can't
    /// accidentally ship without the same protection as existing ones.
    /// </summary>
    public enum ToolRiskLevel
    {
        /// <summary>Read-only or otherwise safe to run without confirmation.</summary>
        Safe,
        /// <summary>
        /// May write, delete, move, or overwrite data. Requires user
        /// confirmation before dispatch (enforced at the AgentEngine level,
        /// not per-feature).
        /// </summary>
        Destructive
    }

    /// <summary>
    /// Structured outcome of a tool invocation. Replaces the old convention
    /// of encoding success/failure inside the output string itself (e.g. a
    /// leading "Error:") — that convention is ambiguous whenever a
    /// successful result (like raw file content) could itself legitimately
    /// start with the word "Error". Every IAgentTool implementation is
    /// responsible for setting Success accurately at each return point; the
    /// engine trusts this field completely and no longer has to guess from
    /// text.
    ///
    /// The optional Suggestion field carries a structured, actionable hint
    /// for the agent escalation ladder. When set on a Fail result, the engine
    /// promotes it to a mandatory directive (Tier 0) rather than a soft hint,
    /// ensuring the model follows it before trying anything else.
    /// </summary>
    public sealed class ToolResult
    {
        public bool Success { get; init; }
        public string Output { get; init; } = string.Empty;

        /// <summary>
        /// Optional actionable hint for the escalation ladder.
        /// Populated by tools that know the corrective action (e.g. XCU
        /// error responses with a "suggestion" field). When non-null on a
        /// failed result, the harness enforces this as Tier-0 next action.
        /// </summary>
        public string? Suggestion { get; init; }

        public static ToolResult Ok(string output) =>
            new() { Success = true, Output = output };

        public static ToolResult Fail(string output, string? suggestion = null) =>
            new() { Success = false, Output = output, Suggestion = suggestion };
    }

    public interface IAgentTool
    {
        string Name { get; }
        string Description { get; }
        string ParametersJsonSchema { get; }

        /// <summary>
        /// Risk level for this tool. The dispatch layer enforces confirmation
        /// before running any Destructive tool — no feature-specific code required.
        /// </summary>
        ToolRiskLevel RiskLevel { get; }

        /// <summary>
        /// Execute the tool with the given arguments.
        /// Implementations MUST honour the CancellationToken: pass it through
        /// to any async I/O (process wait, file read, network call) so that
        /// AgentEngine.CancelCurrentTool() produces a prompt, clean abort
        /// rather than a timeout or hang.
        /// </summary>
        Task<ToolResult> ExecuteAsync(Dictionary<string, object> args, CancellationToken ct = default);
    }
}
