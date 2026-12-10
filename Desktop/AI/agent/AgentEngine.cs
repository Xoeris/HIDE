using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using HIDE.AI.Inference;
using HIDE.AI.Xalme;

namespace HIDE.AI.Agent
{
    public class AgentEngine
    {
        private IInferenceProvider _inference;
        private readonly Dictionary<string, IAgentTool> _tools = new();
        private readonly List<ChatMessage> _history = new();
        private const int MAX_ITERATIONS = 5;
        private string? _workspacePath;
        private string? _lastWorkspacePath;
        private readonly string _sessionId = Guid.NewGuid().ToString("N").Substring(0, 8);
        public string SessionScratchDir => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "HIDE", "assistant-scratch", _sessionId);

        // --- Loop / repeated-failure guardrails --------------------------------
        // How many times in a row the model may propose the exact same
        // (tool + args) call that already failed before we give up on it
        // entirely and hand control back to the user.
        private const int MAX_DUPLICATE_BLOCKS = 2;
        // How many consecutive tool calls may fail (regardless of whether
        // they're identical calls) before we conclude the agent is thrashing
        // on the task and should stop rather than burn the rest of its
        // iteration budget.
        private const int MAX_CONSECUTIVE_FAILURES = 3;
        // How many of the most recent attempts to surface back into the
        // system prompt as an explicit, model-visible "already tried" log.
        private const int ACTION_HISTORY_CONTEXT_SIZE = 6;
        // Per-tool-name call cap: warn at this count, hard-stop one above it. It is a runaway-loop brake, not a work limit: it used to be 4,
        // which killed legitimate batches ("create five files" stopped after the fourth xcu.write), so it is now generous.
        // Identical repeated calls are caught separately by the exact-match guard.
        private const int MAX_SAME_TOOL_CALLS = 40;

        // Tracks how many times each tool has been called in the current task.
        // Reset at the start of each RunTaskStreamAsync invocation.
        private readonly Dictionary<string, int> _toolCallCounts = new();

        // Whether the currently loaded model natively emits <think> reasoning tokens.
        // Set by SetActiveModelCapabilities() whenever the UI switches models.
        // When false, harness-level [THINKING] emulation is used instead.
        private bool _nativeThinkingSupported = false;

        /// <summary>
        /// Called by the UI layer after every model selection change so the engine
        /// knows whether to rely on native thinking tokens or use CoT prompt emulation.
        /// </summary>
        public void SetActiveModelCapabilities(bool nativeThinking)
        {
            _nativeThinkingSupported = nativeThinking;
            System.Diagnostics.Debug.WriteLine(
                $"[Assistant ENGINE] Model capabilities updated: NativeThinking={nativeThinking}");
        }

        /// <summary>One resolved (tool, args) call plus its outcome, used for
        /// loop detection and for the action-history summary injected into
        /// the system prompt.</summary>
        private sealed class ActionRecord
        {
            public string ToolName = string.Empty;
            public string Fingerprint = string.Empty;
            public string ArgsSummary = string.Empty;
            public bool Success;
            public string ObservationExcerpt = string.Empty;
        }

        private readonly List<ActionRecord> _actionLog = new();

        // ── Cancellation: active tool's CTS so CancelCurrentTool() can abort it cleanly ──
        private CancellationTokenSource? _currentToolCts;

        /// <summary>
        /// Inline-chat confirmation gate for destructive tool calls (B9).
        /// Set by the UI. When null, all destructive calls auto-proceed (headless/test mode).
        /// The delegate receives (toolName, argsSummary) and returns true = confirmed, false = declined.
        /// Must be invoked on a thread that can reach the UI dispatcher if the implementation
        /// shows a dialog — the engine awaits the result but does not marshal the call itself.
        /// </summary>
        public Func<string, string, Task<bool>>? ConfirmDestructiveActionAsync { get; set; }

        // §2: Structured tool-call/result audit log with request ID + timestamp (testable ordering)
        private readonly List<ToolCallLogEntry> _toolCallLog = new();
        public sealed class ToolCallLogEntry
        {
            public string RequestId = string.Empty;
            public DateTime TimestampUtc;
            public string ToolName = string.Empty;
            public string ArgsJson = string.Empty;
            public bool Success;
            public string ObservationExcerpt = string.Empty;
            public long DurationMs;
            public string WorkspacePathAtCall = string.Empty;
        }

        public IReadOnlyList<ToolCallLogEntry> ToolCallLog => _toolCallLog.AsReadOnly();

        public AgentEngine(IInferenceProvider inference)
        {
            _inference = inference;
        }

        /// <summary>
        /// Allows the UI to hot-swap the inference backend (e.g. from GGUF
        /// bridge to the Xalme-XE native engine) without rebuilding history.
        /// </summary>
        public void SetInferenceProvider(IInferenceProvider inference)
        {
            _inference = inference ?? throw new ArgumentNullException(nameof(inference));
        }

        public void RegisterTool(IAgentTool tool)
        {
            _tools[tool.Name] = tool;
        }

        public void UnregisterTool(string name) => _tools.Remove(name);

        public IReadOnlyCollection<IAgentTool> Tools => _tools.Values;

        public string? WorkspacePath
        {
            get => _workspacePath;
            set
            {
                string? normalizedNew = string.IsNullOrWhiteSpace(value) ? null : System.IO.Path.GetFullPath(value.Trim()).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                string? normalizedOld = string.IsNullOrWhiteSpace(_lastWorkspacePath) ? null : System.IO.Path.GetFullPath(_lastWorkspacePath.Trim()).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                bool changed = !string.Equals(normalizedNew, normalizedOld, StringComparison.OrdinalIgnoreCase);
                if (changed)
                {
                    System.Diagnostics.Debug.WriteLine($"[Assistant WORKSPACE] Switching from '{_lastWorkspacePath ?? "none"}' to '{normalizedNew ?? "none"}' - resetting context");
                    _history.Clear();
                    _actionLog.Clear();
                    _toolCallCounts.Clear();
                    try { System.IO.Directory.CreateDirectory(SessionScratchDir); } catch { }
                }
                _workspacePath = normalizedNew;
                _lastWorkspacePath = normalizedNew;

                string effectiveWs = _workspacePath ?? SessionScratchDir;
                try { if (string.IsNullOrEmpty(_workspacePath)) System.IO.Directory.CreateDirectory(SessionScratchDir); } catch { }

                if (_tools.TryGetValue("file_system", out var fsTool) && fsTool is Tools.FileSystemTool fs)
                    fs.WorkspacePath = effectiveWs;
                if (_tools.TryGetValue("terminal", out var termTool) && termTool is Tools.TerminalTool tt)
                    tt.WorkspacePath = effectiveWs;
                foreach (var kv in _tools)
                {
                    if (kv.Value is Tools.ExplicitXcuTool.NativeFsTool nfs)
                        nfs.UpdateWorkspace(effectiveWs);
                    else if (kv.Value is Tools.XcuTool xcu)
                        xcu.UpdateWorkspace(effectiveWs);
                    else if (kv.Value is Tools.ExplicitXcuTool exp)
                        exp.UpdateWorkspace(effectiveWs);
                }
            }
        }

        public string GetEffectiveWorkspaceForTools() => _workspacePath ?? SessionScratchDir;

        public Func<WorkspaceContext>? WorkspaceContextProvider { get; set; }

        /// <summary>Clears conversation history (the /clear command).</summary>
        public void ClearHistory()
        {
            _history.Clear();
        }

        public IReadOnlyList<ChatMessage> History => _history.AsReadOnly();

        /// <summary>
        /// Rolls back conversation history to before a specific turn.
        /// </summary>
        public void TruncateHistoryTo(int count)
        {
            if (count >= 0 && count < _history.Count)
            {
                _history.RemoveRange(count, _history.Count - count);
            }
        }

        /// <summary>
        /// Populates conversation history when restoring a chat session.
        /// </summary>
        public void SetHistory(IEnumerable<ChatMessage> messages)
        {
            _history.Clear();
            if (messages != null)
            {
                _history.AddRange(messages);
            }
        }

        /// <summary>
        /// Backward-compatibility shim. Resolves the legacy <see cref="EffortLevel"/> enum to an
        /// <see cref="EffortProfile"/> (level 1 as the neutral default) and delegates to the
        /// primary <see cref="RunTaskStreamAsync(string, EffortProfile, bool, CancellationToken)"/>
        /// overload. All new call sites should use the profile overload directly.
        /// </summary>
        public IAsyncEnumerable<AgentStreamEvent> RunTaskStreamAsync(
            string taskDescription,
            EffortLevel effort = EffortLevel.Pro,
            bool enableThinking = true,
            CancellationToken ct = default)
        {
            EffortMode mode   = effort == EffortLevel.Max ? EffortMode.Max : EffortMode.Pro;
            bool effortOn     = effort != EffortLevel.Disabled;
            int  defaultLevel = effort == EffortLevel.Disabled ? 0 : 1;
            var  profile      = EffortProfile.Resolve(mode, defaultLevel, effortOn);
            return RunTaskStreamAsync(taskDescription, profile, enableThinking, ct);
        }

        /// <summary>
        /// Primary run overload. All behaviour — iteration budget, token limit, temperature,
        /// plan-first pass, verify pass, and emulated thinking budget — is governed by the
        /// resolved <see cref="EffortProfile"/>.
        /// </summary>
        public async IAsyncEnumerable<AgentStreamEvent> RunTaskStreamAsync(
            string taskDescription,
            EffortProfile profile,
            bool enableThinking = true,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            // Ensure XEM knowledge is fresh before building the prompt,
            // mirroring run_agent_turn's per-turn system prompt refresh in
            // xalme_cli/agent.py.
            await XemKnowledge.EnsureLoadedAsync(ct);

            // ── 1M-token session compaction ──────────────────────────────────
            // Keep the accumulated session history under approximately 1M tokens
            // (estimated at 4 chars per token). Drop oldest turns (pairs of
            // user + assistant) first, never the user's current message.
            const int MaxSessionChars = 4_000_000; // ≈ 1M tokens
            int totalChars = _history.Sum(m => m.Content?.Length ?? 0);
            while (totalChars > MaxSessionChars && _history.Count > 1)
            {
                // Remove the oldest message; it may be user or assistant/tool.
                int removed = _history[0].Content?.Length ?? 0;
                _history.RemoveAt(0);
                totalChars -= removed;
            }

            // Settings → Conversation → Max turns kept: forget the oldest turns beyond the limit. A turn starts at a
            // user message, so trimming always cuts on one (never leaves an orphaned tool result at the front).
            int maxTurns = HIDE.Services.SettingsService.GetInt("conversation.maxTurns", 40);
            if (maxTurns > 0)
            {
                int userMsgs = _history.Count(m => m.Role == "user");
                while (userMsgs >= maxTurns && _history.Count > 0)
                {
                    int next = _history.FindIndex(1, m => m.Role == "user");
                    if (next < 0) { _history.Clear(); break; }
                    _history.RemoveRange(0, next);
                    userMsgs = _history.Count(m => m.Role == "user");
                }
            }

            _history.Add(new ChatMessage { Role = "user", Content = taskDescription });
            _actionLog.Clear();

            // ── Clamp profile to the loaded model's context window ───────────
            // EstimatePromptTokens uses a rough char/4 heuristic on the history;
            // precise enough to avoid NoKvSlot on small models.
            int estimatedPromptTokens = _history.Sum(m => (m.Content?.Length ?? 0) / 4);
            int originalMaxTokens = profile.MaxTokens;
            profile = profile.ClampTo(_inference.ResolvedContextTokens, estimatedPromptTokens);
            bool wasClamped = profile.MaxTokens < originalMaxTokens;

            // ── [Assistant EFFORT] log line ──────────────────────────────────────
            Console.WriteLine(
                $"[Assistant EFFORT] mode={profile.Mode} level={profile.Level} label={profile.Label} " +
                $"tokens={originalMaxTokens}→{profile.MaxTokens}{(wasClamped ? " (clamped)" : "")} " +
                $"steps={profile.MaxIterations} plan={profile.PlanFirst} verify={profile.VerifyPass} " +
                $"thinkBudget={profile.ThinkingBudget} effortEnabled={profile.EffortEnabled}");

            int maxIterations = profile.MaxIterations;

            var options = InferenceOptions.FromProfile(profile);
            // §2: Hard stop sequences so model cannot free-text a fake Observation after emitting a tool JSON
            options.StopSequences = new List<string> { "Observation:", "Observation :", "Result:", "Result :", "<|im_start|>", "<|im_end|>", "Observation :" };

            int duplicateBlockStreak = 0;
            int consecutiveFailureStreak = 0;
            int groundingRetryCount = 0;
            bool hasProducedFinalAnswer = false;
            string? lastAssistantTextForFallback = null;

            // Plan-first: capture the [PLAN]…[/PLAN] block from iteration 0
            // and re-inject it as a system note on every subsequent iteration.
            string? capturedPlan = null;

            // Verify pass: when set, one extra review iteration fires after a
            // final-answer candidate is detected.
            bool verifyPending = false;
            bool verifyDone    = false;

            // Reset per-tool call counter and escalation state for this task invocation
            _toolCallCounts.Clear();
            var _escalation = new EscalationState();

            for (int i = 0; i < maxIterations; i++)
            {
                string systemPrompt = BuildSystemPrompt(profile, enableThinking, capturedPlan, verifyPending);

                var sb = new System.Text.StringBuilder();
                bool hasAction = false;

                bool isThinking = false;
                // Tracks when we're inside a harness-level [THINKING]...[/THINKING] emulated CoT block.
                // Emitted as AgentThoughtEvent { IsNative = false } so the UI can badge it "(emulated)".
                bool isEmulatedThinking = false;
                string buffer = "";

                // Emulated thinking budget: accumulated character count inside [THINKING] blocks
                // for this iteration. When profile.ThinkingBudget > 0 and the model is not using
                // native thinking tokens, we force-close the block past the budget to prevent
                // runaway thought streams that eat into the generation token budget.
                // Budget is expressed in tokens; we estimate chars × 0.25 (4 chars per token).
                int emulatedThinkCharsAccum = 0;
                int emulatedThinkCharBudget = profile.ThinkingBudget > 0 && !_nativeThinkingSupported
                    ? profile.ThinkingBudget * 4  // convert token budget → char budget
                    : int.MaxValue;               // unlimited when native or budget disabled

                // Visible text withheld because it may be a tool call rather than prose.
                // Flushed below if the finished response contains no dispatchable action.
                bool suppressingJson = false;
                var heldText = new System.Text.StringBuilder();


                await foreach (var token in _inference.GenerateStreamAsync(_history, systemPrompt, options, ct))
                {
                    sb.Append(token);
                    buffer += token;

                    while (buffer.Length > 0)
                    {
                        // ── Emulated [THINKING] blocks (non-native CoT, IsNative = false) ──
                        if (isEmulatedThinking)
                        {
                            int emEnd = buffer.IndexOf("[/THINKING]", StringComparison.OrdinalIgnoreCase);
                            if (emEnd == 0)
                            {
                                isEmulatedThinking = false;
                                emulatedThinkCharsAccum = 0; // reset per block
                                buffer = buffer.Substring(11);
                                continue;
                            }
                            else if (emEnd > 0)
                            {
                                string thoughtChunk = buffer.Substring(0, emEnd);
                                emulatedThinkCharsAccum += thoughtChunk.Length;
                                yield return new AgentThoughtEvent { Text = thoughtChunk, IsNative = false };
                                buffer = buffer.Substring(emEnd);
                                continue;
                            }
                            else
                            {
                                // Check budget before emitting more thought text.
                                // If we are over budget, force-close the block and stop thought accumulation.
                                if (emulatedThinkCharsAccum >= emulatedThinkCharBudget)
                                {
                                    // Force-close: stop accumulating, emit truncation notice, exit thinking mode.
                                    yield return new AgentThoughtEvent { Text = " [...thinking budget reached...]" , IsNative = false };
                                    isEmulatedThinking = false;
                                    emulatedThinkCharsAccum = 0;
                                    buffer = "";
                                    break; // stop processing this token chunk; outer loop continues
                                }

                                // Hold back a trailing partial "[/THINKING]" so the closing marker
                                // is recognised when its remaining tokens arrive.
                                int hold = PartialMarkerSuffixLength(buffer, "[/THINKING]");
                                if (hold > 0)
                                {
                                    if (buffer.Length > hold)
                                    {
                                        string thoughtChunk = buffer.Substring(0, buffer.Length - hold);
                                        emulatedThinkCharsAccum += thoughtChunk.Length;
                                        yield return new AgentThoughtEvent { Text = thoughtChunk, IsNative = false };
                                        buffer = buffer.Substring(buffer.Length - hold);
                                    }
                                    break;
                                }
                                emulatedThinkCharsAccum += buffer.Length;
                                yield return new AgentThoughtEvent { Text = buffer, IsNative = false };
                                buffer = "";
                            }
                        }
                        // ── Check for emulated [THINKING] start (before native <think> check) ──
                        else if (!isThinking)
                        {
                            int emStart = buffer.IndexOf("[THINKING]", StringComparison.OrdinalIgnoreCase);
                            if (emStart == 0)
                            {
                                isEmulatedThinking = true;
                                buffer = buffer.Substring(10);
                                continue;
                            }
                            // ── Native <think> blocks ──
                            int thinkStart = buffer.IndexOf("<think>");
                            if (emStart > 0 && (thinkStart < 0 || emStart < thinkStart))
                            {
                                // Emulated block starts first
                                string text = SplitVisibleText(buffer.Substring(0, emStart), ref suppressingJson, heldText);
                                if (text.Length > 0) yield return new AgentTextEvent { Text = text };
                                buffer = buffer.Substring(emStart);
                                continue;
                            }
                            if (thinkStart == 0)
                            {
                                isThinking = true;
                                buffer = buffer.Substring(7);
                                continue;
                            }
                            else if (thinkStart > 0)
                            {
                                string text = SplitVisibleText(buffer.Substring(0, thinkStart), ref suppressingJson, heldText);
                                if (text.Length > 0) yield return new AgentTextEvent { Text = text };
                                buffer = buffer.Substring(thinkStart);
                                continue;
                            }
                            else
                            {
                                // Hold back a trailing run that could still become either marker.
                                // "<think>" was already handled here; "[THINKING]" was not, which is
                                // why its tokens were flushed as literal text.
                                int hold = PartialMarkerSuffixLength(buffer, "<think>", "[THINKING]");
                                if (hold > 0)
                                {
                                    if (buffer.Length > hold)
                                    {
                                        string text = SplitVisibleText(buffer.Substring(0, buffer.Length - hold), ref suppressingJson, heldText);
                                        if (text.Length > 0) yield return new AgentTextEvent { Text = text };
                                        buffer = buffer.Substring(buffer.Length - hold);
                                    }
                                    break;
                                }
                                else
                                {
                                    string text = SplitVisibleText(buffer, ref suppressingJson, heldText);
                                    if (text.Length > 0) yield return new AgentTextEvent { Text = text };
                                    buffer = "";
                                }
                            }
                        }
                        else
                        {
                            int thinkEnd = buffer.IndexOf("</think>");
                            if (thinkEnd == 0)
                            {
                                isThinking = false;
                                buffer = buffer.Substring(8);
                                continue;
                            }
                            else if (thinkEnd > 0)
                            {
                                string text = buffer.Substring(0, thinkEnd);
                                yield return new AgentThoughtEvent { Text = text, IsNative = true };
                                buffer = buffer.Substring(thinkEnd);
                                continue;
                            }
                            else
                            {
                                int lastLt = buffer.LastIndexOf('<');
                                if (lastLt != -1 && "</think>".StartsWith(buffer.Substring(lastLt)))
                                {
                                    if (lastLt > 0)
                                    {
                                        yield return new AgentThoughtEvent { Text = buffer.Substring(0, lastLt), IsNative = true };
                                        buffer = buffer.Substring(lastLt);
                                    }
                                    break;
                                }
                                else
                                {
                                    yield return new AgentThoughtEvent { Text = buffer, IsNative = true };
                                    buffer = "";
                                }
                            }
                        }
                    }
                }

                if (buffer.Length > 0)
                {
                    if (isThinking) yield return new AgentThoughtEvent { Text = buffer, IsNative = true };
                    else if (isEmulatedThinking) yield return new AgentThoughtEvent { Text = buffer, IsNative = false };
                    else
                    {
                        // A marker held back for continuation that never came is just text — but a
                        // stream that ended mid-"[THINKING]" has no block to open, so emit it.
                        string text = SplitVisibleText(buffer, ref suppressingJson, heldText);
                        if (text.Length > 0) yield return new AgentTextEvent { Text = text };
                    }
                }

                string response = sb.ToString();
                // §1: Backend raw error mapping - never surface NoKvSlot verbatim per terminal-state contract
                if (response.Contains("NoKvSlot", StringComparison.OrdinalIgnoreCase) || response.Contains("llama_decode failed", StringComparison.OrdinalIgnoreCase))
                {
                    string friendly = "Assistant's local model ran out of memory mid-task and had to restart its context — retrying now. If this repeats, try clearing the chat or switching workspace to reduce context.";
                    System.Diagnostics.Debug.WriteLine($"[Assistant BACKEND] Mapped raw NoKvSlot ({response.Length} chars) to friendly message");
                    yield return new AgentActivityEvent { Type = "Observation", Summary = "Backend error (mapped)", Details = friendly, IsSuccess = false };
                    // Trim history to keep context small (replace, not append, to avoid KV bloat)
                    if (_history.Count > 4)
                    {
                        var keep = _history.TakeLast(2).ToList();
                        _history.Clear();
                        _history.AddRange(keep);
                    }
                    _history.Add(new ChatMessage { Role = "assistant", Content = friendly });
                    lastAssistantTextForFallback = friendly;
                    hasAction = false;
                    groundingRetryCount++;
                    if (groundingRetryCount > 2)
                    {
                        string cap = $"Backend memory error persisted after {groundingRetryCount} retries. {BuildEscalationStopMessage(_escalation)}";
                        yield return new AgentTextEvent { Text = cap };
                        _history.Add(new ChatMessage { Role = "assistant", Content = cap });
                        hasProducedFinalAnswer = true;
                        break;
                    }
                    // Continue to next iteration with trimmed context (retry)
                    continue;
                }
                // §2: Validate no fabricated Observation in same turn as tool call
                var preValidationAction = ParseAction(response);

                // Text withheld as a possible tool call turned out to be prose — show it. When it
                // really was a call, it stays hidden: the dispatch below reports it as an activity,
                // which is the grounded record of what ran, not a guess pasted into the reply.
                if (suppressingJson && heldText.Length > 0 && preValidationAction == null)
                {
                    yield return new AgentTextEvent { Text = heldText.ToString() };
                }

                if (preValidationAction != null)
                {
                    int obsIdx = FindFabricatedObservationIndex(response);
                    int jsonIdx = response.IndexOf('{');
                    if (obsIdx != -1 && obsIdx > jsonIdx)
                    {
                        string truncated = response.Substring(0, obsIdx).TrimEnd();
                        System.Diagnostics.Debug.WriteLine($"[Assistant GUARDRAIL] Blocked fabricated Observation ({response.Length - truncated.Length} chars) in turn with tool {preValidationAction.ToolName}");
                        // Yield guardrail activity so UI shows it was blocked
                        yield return new AgentActivityEvent { Type = "Guardrail", Summary = "Blocked fabricated Observation", Details = $"Model hallucinated a tool result; truncated {response.Length - truncated.Length} chars and will use real tool output.", IsSuccess = false };
                        response = truncated;
                        groundingRetryCount++;
                        if (groundingRetryCount > 2)
                        {
                            string capMsg = $"Grounding validator blocked fabricated Observation {groundingRetryCount} times — stopping to avoid context bloat. {BuildEscalationStopMessage(_escalation)}";
                            yield return new AgentTextEvent { Text = capMsg };
                            _history.Add(new ChatMessage { Role = "assistant", Content = capMsg });
                            hasProducedFinalAnswer = true;
                            break;
                        }
                    }
                    else
                    {
                        groundingRetryCount = 0; // reset on clean turn
                    }
                }

                _history.Add(new ChatMessage { Role = "assistant", Content = response });
                lastAssistantTextForFallback = response;

                var action = ParseAction(response);
                // §3: Schema validator - exact tool name routing, no fuzzy fallback
                if (action != null && !_tools.ContainsKey(action.ToolName))
                {
                    string available = string.Join(", ", _tools.Keys.OrderBy(k => k));
                    string errMsg = $"Observation: [SYSTEM] Unknown tool '{action.ToolName}'. Available: {available}. Use exact name per schema. Example filesystem read is 'xcu.read' with {{\"path\":\"...\"}} (or raw 'xcu' with {{\"command\":\"read ...\"}}), not shell.";
                    yield return new AgentActivityEvent { Type = "Observation", Summary = $"Observation from {action.ToolName} (invalid)", Details = errMsg, IsSuccess = false };
                    // Inject as distinct tool role (harness-populated, never model-generated)
                    var failLog = new ToolCallLogEntry
                    {
                        RequestId = Guid.NewGuid().ToString("N").Substring(0, 8),
                        TimestampUtc = DateTime.UtcNow,
                        ToolName = action.ToolName,
                        ArgsJson = SummarizeArgs(action.Arguments),
                        Success = false,
                        ObservationExcerpt = Truncate(errMsg, 200),
                        DurationMs = 0,
                        WorkspacePathAtCall = _workspacePath ?? ""
                    };
                    _toolCallLog.Add(failLog);
                    System.Diagnostics.Debug.WriteLine($"[Assistant TOOL] {failLog.RequestId} {failLog.ToolName} -> FAIL (unknown tool) {failLog.TimestampUtc:O}");
                    _history.Add(new ChatMessage { Role = "tool", Content = errMsg });
                    _actionLog.Add(new ActionRecord { ToolName = action.ToolName, Fingerprint = ComputeFingerprint(action.ToolName, action.Arguments), ArgsSummary = SummarizeArgs(action.Arguments), Success = false, ObservationExcerpt = Truncate(errMsg, 200) });
                    consecutiveFailureStreak++;
                    hasAction = true;
                    // Do not break - let model self-correct with error feedback
                }
                else if (action != null && _tools.ContainsKey(action.ToolName))
                {
                    // §STATED-PLAN ENFORCEMENT: buffer-then-check approach.
                    // After the full generation is collected (response is finalized),
                    // extract any tool intent stated in the think block and compare
                    // against the actual emitted tool call. If they differ, inject a
                    // correction and skip dispatch this turn (the model revises next turn).
                    string? statedTool = ExtractStatedToolFromThinkBlock(response);
                    if (statedTool != null &&
                        !string.Equals(statedTool, action.ToolName, StringComparison.OrdinalIgnoreCase) &&
                        _tools.ContainsKey(statedTool))
                    {
                        string planMismatchMsg =
                            $"Observation: [SYSTEM] Your reasoning stated you would run `{statedTool}` next, " +
                            $"but your tool call is `{action.ToolName}`. These are different tools — if you meant to " +
                            $"try `{statedTool}`, correct the JSON and emit that instead. If `{action.ToolName}` is " +
                            $"intentional despite the stated plan, begin your <think> block with an explicit note " +
                            "explaining the change before the tool call.";
                        System.Diagnostics.Debug.WriteLine(
                            $"[Assistant GUARD] Stated-plan mismatch: think said '{statedTool}' but call is '{action.ToolName}' — skipping dispatch");
                        yield return new AgentActivityEvent
                        {
                            Type = "Guardrail",
                            Summary = $"Plan mismatch: stated '{statedTool}' but emitted '{action.ToolName}'",
                            Details = planMismatchMsg,
                            IsSuccess = false
                        };
                        _history.Add(new ChatMessage { Role = "user", Content = planMismatchMsg });
                        hasAction = true;
                        goto ContinueIteration;
                    }

                    string fingerprint = ComputeFingerprint(action.ToolName, action.Arguments);
                    var lastRecord = _actionLog.Count > 0 ? _actionLog[^1] : null;
                    bool isRepeatOfLastFailure = lastRecord != null && !lastRecord.Success && lastRecord.Fingerprint == fingerprint;

                    // ── TIER 0 ENFORCEMENT: If a hint is pending, the model's next call must
                    // execute that hint. Block anything else and re-inject the directive.
                    // This converts the soft [SYSTEM HINT] into a hard harness-level gate.
                    if (_escalation.CurrentTier == 0 && !string.IsNullOrEmpty(_escalation.PendingHint))
                    {
                        // Check: does the proposed call actually execute the hint?
                        // Heuristic: the hint typically names a command or tool — if the
                        // proposed call's tool name or command arg doesn't contain the hint's
                        // key token, it's a deviation.
                        string hintLower = _escalation.PendingHint.ToLowerInvariant();
                        string callSig = (action.ToolName + " " + SummarizeArgs(action.Arguments)).ToLowerInvariant();
                        bool followingHint = callSig.Contains(hintLower.Split(' ')[0])  // first word of hint must appear
                            || hintLower.Length < 4;  // trivially short hints can't be enforced precisely

                        if (!followingHint)
                        {
                            string mandatoryMsg =
                                $"Observation: [MANDATORY — DO NOT SKIP] You have not followed the required next step.\n" +
                                $"The failed tool provided an explicit suggestion: \"{_escalation.PendingHint}\"\n" +
                                $"Your proposed call `{action.ToolName}` does not execute this suggestion.\n" +
                                "Your ONLY permitted next action is to execute the suggested step above. " +
                                "Do not propose any other tool call until you have done so.";

                            System.Diagnostics.Debug.WriteLine(
                                $"[Assistant ESCALATION] Tier 0 blocked: hint='{_escalation.PendingHint}' proposed='{action.ToolName}'");
                            yield return new AgentClearTextEvent();
                            yield return new AgentActivityEvent
                            {
                                Type = "Guardrail",
                                Summary = "Tier 0: Must follow hint before proceeding",
                                Details = mandatoryMsg,
                                IsSuccess = false
                            };
                            _history.Add(new ChatMessage { Role = "user", Content = mandatoryMsg });
                            hasAction = true;
                            goto ContinueIteration;
                        }
                        else
                        {
                            // Model is following the hint — clear it and advance to Tier 1
                            System.Diagnostics.Debug.WriteLine(
                                $"[Assistant ESCALATION] Tier 0 hint followed: advancing to Tier 1");
                            _escalation.PendingHint = null;
                            _escalation.CurrentTier = 1;
                        }
                    }

                    if (isRepeatOfLastFailure)
                    {
                        // HARD GUARDRAIL: do not waste a real tool invocation
                        // re-running something we already deterministically
                        // know just failed with the exact same inputs. Force
                        // the model to change course instead.
                        duplicateBlockStreak++;

                        yield return new AgentClearTextEvent();
                        yield return new AgentActivityEvent
                        {
                            Type = "Blocked",
                            Summary = $"Blocked repeat of failing {action.ToolName} call",
                            Details = $"This exact call ({SummarizeArgs(action.Arguments)}) just failed and was not re-executed.",
                            IsSuccess = false
                        };

                        if (duplicateBlockStreak > MAX_DUPLICATE_BLOCKS)
                        {
                            _escalation.CurrentTier = 3;
                            string giveUpMsg = BuildEscalationStopMessage(_escalation);
                            yield return new AgentTextEvent { Text = giveUpMsg };
                            _history.Add(new ChatMessage { Role = "assistant", Content = giveUpMsg });
                            break;
                        }

                        // Strengthen the correction with any structured suggestion from the last failed observation
                        string? suggestion = lastRecord != null ? ExtractSuggestionFromObservation(lastRecord.ObservationExcerpt) : null;
                        string correctionBase =
                            $"Observation: [SYSTEM] The call `{action.ToolName}` with {SummarizeArgs(action.Arguments)} " +
                            "was NOT executed because it is byte-for-byte identical to the call that just failed above. " +
                            "Re-running it will produce the exact same error.";
                        if (!string.IsNullOrEmpty(suggestion))
                            correctionBase += $" The error message suggested: '{suggestion}'. Follow this suggestion in your next action instead of retrying the same call.";
                        correctionBase += " In your <think> block, name what is actually different this time (a different path, argument, tool, or approach) before proposing another action.";
                        _history.Add(new ChatMessage { Role = "user", Content = correctionBase });
                        hasAction = true;
                    }
                    else
                    {
                        duplicateBlockStreak = 0;

                        // Per-tool-name call cap: tracks across exact and near-identical variants.
                        // Fires BEFORE dispatch so no iteration is wasted on a capped tool.
                        _toolCallCounts.TryGetValue(action.ToolName, out int callCount);
                        callCount++;
                        _toolCallCounts[action.ToolName] = callCount;

                        if (callCount > MAX_SAME_TOOL_CALLS)
                        {
                            _escalation.CurrentTier = 3;
                            string capMsg = BuildEscalationStopMessage(_escalation);
                            yield return new AgentClearTextEvent();
                            yield return new AgentTextEvent { Text = capMsg };
                            _history.Add(new ChatMessage { Role = "assistant", Content = capMsg });
                            hasProducedFinalAnswer = true;
                            break;
                        }
                        else if (callCount == MAX_SAME_TOOL_CALLS)
                        {
                            System.Diagnostics.Debug.WriteLine(
                                $"[Assistant GUARD] Per-tool cap warning: '{action.ToolName}' called {callCount}x in this task — one more and the task will be stopped.");
                        }

                        // ── B9: Destructive action confirmation (inline chat, Antigravity-style) ──
                        // Classify this specific call as destructive: either the tool declares
                        // Destructive, or it's a well-known mutating operation by name.
                        bool isDestructiveCall =
                            _tools[action.ToolName].RiskLevel == ToolRiskLevel.Destructive ||
                            action.ToolName is "xcu.write" or "xcu.create" or "xcu.remove" or
                                              "xcu.patch" or "xcu.move" or "xcu.mkdir" or
                                              "fs.write" or "fs.create" or "fs.remove" or
                                              "fs.patch" or "fs.move" or "fs.mkdir" or
                                              "terminal" or "shell.run";

                        // Settings → Permissions decides which kinds of call need the user's approval.
                        bool isTerminalCall = action.ToolName is "terminal" or "shell.run";
                        bool isEditCall = isDestructiveCall && !isTerminalCall;
                        bool isReadCall = !isDestructiveCall && (action.ToolName.StartsWith("xcu.", StringComparison.Ordinal) || action.ToolName.StartsWith("fs.", StringComparison.Ordinal));
                        bool needsConfirm =
                            isTerminalCall ? HIDE.Services.SettingsService.GetBool("permissions.promptTerminal", true)
                            : isEditCall ? HIDE.Services.SettingsService.GetBool("permissions.promptFileEdit", true)
                            : isReadCall && !HIDE.Services.SettingsService.GetBool("permissions.autoApproveRead", true);

                        if (needsConfirm && ConfirmDestructiveActionAsync != null)
                        {
                            bool confirmed = await ConfirmDestructiveActionAsync(action.ToolName, SummarizeArgs(action.Arguments));
                            if (!confirmed)
                            {
                                // User declined — inject a tool-role observation and loop back
                                string declinedMsg =
                                    "Observation: [SYSTEM] The user declined this action. " +
                                    $"(`{action.ToolName}` with {SummarizeArgs(action.Arguments)} was NOT executed.) " +
                                    "Choose a different, safe approach, or ask the user what they would like to do instead.";
                                System.Diagnostics.Debug.WriteLine(
                                    $"[Assistant ESCALATION] Destructive call declined by user: {action.ToolName}");
                                yield return new AgentClearTextEvent();
                                yield return new AgentActivityEvent
                                {
                                    Type = "Guardrail",
                                    Summary = $"User declined: {action.ToolName}",
                                    Details = declinedMsg,
                                    IsSuccess = false
                                };
                                _history.Add(new ChatMessage { Role = "user", Content = declinedMsg });
                                hasAction = true;
                                goto ContinueIteration;
                            }
                        }

                        // Clear the raw JSON text from the UI
                        yield return new AgentClearTextEvent();

                        string activityType = "Command";
                        // Command type: include arg summary so the header is descriptive (not just "Ran xcu")
                        string activitySummary = $"Executing {action.ToolName} — {Truncate(SummarizeArgs(action.Arguments), 60)}";
                        string? filePath = null;

                        if (action.ToolName == "xcu.list" || action.ToolName == "xcu.tree" || action.ToolName == "xcu.read" || action.ToolName == "xcu.stat" || action.ToolName == "xcu.search" ||
                            action.ToolName == "fs.list" || action.ToolName == "fs.tree" || action.ToolName == "fs.read" || action.ToolName == "fs.stat" || action.ToolName == "fs.search" ||
                            (action.ToolName == "xcu" && action.Arguments.TryGetValue("command", out var cmdChk) && (cmdChk.ToString()!.TrimStart().StartsWith("ls") || cmdChk.ToString()!.TrimStart().StartsWith("read") || cmdChk.ToString()!.TrimStart().StartsWith("find") || cmdChk.ToString()!.TrimStart().StartsWith("here"))))
                        {
                            activityType = "FileExplore";
                            if (action.Arguments.TryGetValue("path", out var pObj)) filePath = pObj?.ToString();
                            else if (action.Arguments.TryGetValue("command", out var cObj)) filePath = cObj?.ToString();
                            activitySummary = $"Explored {filePath ?? "files"}";
                        }
                        else if (action.ToolName == "xcu.write" || action.ToolName == "xcu.create" || action.ToolName == "xcu.patch" || action.ToolName == "xcu.move" || action.ToolName == "xcu.copy" || action.ToolName == "xcu.remove" || action.ToolName == "xcu.mkdir" ||
                                 action.ToolName == "fs.write" || action.ToolName == "fs.create" || action.ToolName == "fs.patch" || action.ToolName == "fs.move" || action.ToolName == "fs.copy" || action.ToolName == "fs.remove" || action.ToolName == "fs.mkdir" ||
                                 (action.ToolName == "xcu" && action.Arguments.TryGetValue("command", out var cmdChk2) && (cmdChk2.ToString()!.TrimStart().StartsWith("new") || cmdChk2.ToString()!.TrimStart().StartsWith("mk") || cmdChk2.ToString()!.TrimStart().StartsWith("del") || cmdChk2.ToString()!.TrimStart().StartsWith("cp") || cmdChk2.ToString()!.TrimStart().StartsWith("mv") || cmdChk2.ToString()!.TrimStart().StartsWith("replace"))))
                        {
                            activityType = "FileEdit";
                            if (action.Arguments.TryGetValue("path", out var pObj)) filePath = pObj?.ToString();
                            else if (action.Arguments.TryGetValue("source", out var sObj)) filePath = sObj?.ToString();
                            else if (action.Arguments.TryGetValue("command", out var cObj2)) filePath = cObj2?.ToString();
                            
                            string actionVerb = action.ToolName.Replace("xcu.", "").Replace("fs.", "");
                            actionVerb = char.ToUpper(actionVerb[0]) + actionVerb.Substring(1) + (actionVerb.EndsWith("e") ? "d" : "ed");
                            
                            activitySummary = $"Modified {filePath ?? "files"}";
                        }

                        bool isDaemon = false;
                        if (action.Arguments.TryGetValue("IsDaemon", out var dObj) || action.Arguments.TryGetValue("is_daemon", out dObj))
                        {
                            if (dObj is JsonElement je && (je.ValueKind == JsonValueKind.True || je.ValueKind == JsonValueKind.False)) isDaemon = je.GetBoolean();
                            else if (dObj is bool b) isDaemon = b;
                            else if (dObj?.ToString()?.Equals("true", StringComparison.OrdinalIgnoreCase) == true) isDaemon = true;
                        }

                        if (isDaemon || action.ToolName == "manage_task")
                        {
                            yield return new AgentBackgroundTaskEvent
                            {
                                TaskId = Guid.NewGuid().ToString("N").Substring(0, 8),
                                TaskName = action.ToolName,
                                Status = "Starting",
                                ResultText = $"Executing {action.ToolName} with {JsonSerializer.Serialize(action.Arguments)}"
                            };
                        }
                        else
                        {
                            // Yield structured activity instead of plain string
                            yield return new AgentActivityEvent
                            {
                                Type = activityType,
                                Summary = activitySummary,
                                Details = $"Executing {action.ToolName} with {JsonSerializer.Serialize(action.Arguments)}",
                                FilePath = filePath
                            };
                        }

                        string requestId = Guid.NewGuid().ToString("N").Substring(0, 8);
                        DateTime startTs = DateTime.UtcNow;
                        var swTool = System.Diagnostics.Stopwatch.StartNew();

                        // B10: Create a linked CTS so CancelCurrentTool() can abort this specific call
                        _currentToolCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        ToolResult toolResult;
                        try
                        {
                            toolResult = await _tools[action.ToolName].ExecuteAsync(action.Arguments, _currentToolCts.Token);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            // Tool-level cancel (CancelCurrentTool) — not a task-level cancel
                            toolResult = ToolResult.Fail("Tool execution was cancelled.");
                        }
                        finally
                        {
                            _currentToolCts.Dispose();
                            _currentToolCts = null;
                        }
                        swTool.Stop();
                        string observation = toolResult.Output;
                        bool success = toolResult.Success;

                        // §2: Structured logging with request ID + timestamp (testable ordering)
                        var logEntry = new ToolCallLogEntry
                        {
                            RequestId = requestId,
                            TimestampUtc = startTs,
                            ToolName = action.ToolName,
                            ArgsJson = SummarizeArgs(action.Arguments),
                            Success = success,
                            ObservationExcerpt = Truncate(observation, 200),
                            DurationMs = swTool.ElapsedMilliseconds,
                            WorkspacePathAtCall = _workspacePath ?? ""
                        };
                        _toolCallLog.Add(logEntry);
                        System.Diagnostics.Debug.WriteLine($"[Assistant TOOL] {logEntry.RequestId} {logEntry.ToolName} {logEntry.ArgsJson} -> {(success ? "OK" : "FAIL")} {logEntry.DurationMs}ms {logEntry.TimestampUtc:O} ws:{logEntry.WorkspacePathAtCall}");

                        Match bgMatch = Regex.Match(observation, @"Tool is running as a background task with task id:\s*(.*?)\nTask Description:\s*(.*?)(?:\n|$)", RegexOptions.IgnoreCase);

                        if (isDaemon || bgMatch.Success)
                        {
                            string tId = bgMatch.Success ? bgMatch.Groups[1].Value.Trim() : "unknown";
                            string tName = bgMatch.Success ? bgMatch.Groups[2].Value.Trim() : action.ToolName;
                            
                            yield return new AgentBackgroundTaskEvent
                            {
                                TaskId = tId,
                                TaskName = tName,
                                Status = success ? "Running" : "Failed",
                                ResultText = observation
                            };
                        }
                        else
                        {
                            yield return new AgentActivityEvent
                            {
                                Type = "Observation",
                                Summary = $"Observation from {action.ToolName}",
                                Details = observation,
                                IsSuccess = success
                            };
                        }

                        string observationForHistory = $"Observation: {observation}";

                        // §SUGGESTION SURFACING + ESCALATION LADDER (B8):
                        // When a tool provides a structured 'suggestion' on failure, this is the
                        // strongest possible corrective signal available. Promote it to a mandatory
                        // Tier-0 directive (not just a hint) and enforce it at the harness level.
                        if (!success)
                        {
                            // Check ToolResult.Suggestion first (structured), then fall back to JSON in observation
                            string? suggestion = toolResult.Suggestion ?? ExtractSuggestionFromObservation(observation);
                            if (!string.IsNullOrEmpty(suggestion))
                            {
                                // Store as pending Tier-0 hint — enforced at dispatch before the next call
                                _escalation.PendingHint = suggestion;
                                _escalation.CurrentTier = 0;

                                observationForHistory +=
                                    $"\n[MANDATORY NEXT STEP] The error provided an explicit corrective action: \"{suggestion}\"\n" +
                                    "Your next tool call MUST execute this step. " +
                                    "Do not propose any other action first. " +
                                    "The harness will block any call that does not follow this instruction.";
                                System.Diagnostics.Debug.WriteLine(
                                    $"[Assistant ESCALATION] Tier 0 hint set from {action.ToolName}: {suggestion}");
                            }
                            else
                            {
                                // No structured hint — advance escalation tier if we're still at 0
                                if (_escalation.CurrentTier == 0)
                                    _escalation.CurrentTier = 1;
                            }

                            // Track for dynamic stop-message generation
                            _escalation.ToolsAttempted.Add(action.ToolName);
                            _escalation.ErrorsSeen.Add(Truncate(observation, 120));
                        }
                        else
                        {
                            // Successful call — clear any pending hint (it was resolved)
                            _escalation.PendingHint = null;
                        }

                        // If this exact call has failed before (not necessarily
                        // just now — e.g. tried, moved on, came back to it),
                        // make that explicit so the model can't quietly loop
                        // back into it a few turns later.
                        int priorFailuresOfThis = _actionLog.Count(r => r.Fingerprint == fingerprint && !r.Success);
                        if (!success && priorFailuresOfThis > 0)
                        {
                            observationForHistory +=
                                $"\n[SYSTEM] Note: this exact {action.ToolName} call has now failed " +
                                $"{priorFailuresOfThis + 1} time(s) total. Do not try it again unchanged — " +
                                "diagnose a genuinely different cause or ask the user for guidance.";
                        }

                        // §0: Hard structural separation - tool results are distinct `tool` role, never model-generated
                        _history.Add(new ChatMessage { Role = "tool", Content = observationForHistory });

                        _actionLog.Add(new ActionRecord
                        {
                            ToolName = action.ToolName,
                            Fingerprint = fingerprint,
                            ArgsSummary = SummarizeArgs(action.Arguments),
                            Success = success,
                            ObservationExcerpt = Truncate(observation, 200)
                        });

                        consecutiveFailureStreak = success ? 0 : consecutiveFailureStreak + 1;
                        hasAction = true;

                        if (consecutiveFailureStreak >= MAX_CONSECUTIVE_FAILURES)
                        {
                            _escalation.CurrentTier = 3;
                            string stuckMsg = BuildEscalationStopMessage(_escalation);
                            yield return new AgentClearTextEvent();
                            yield return new AgentTextEvent { Text = stuckMsg };
                            _history.Add(new ChatMessage { Role = "assistant", Content = stuckMsg });
                            break;
                        }
                    }
                }
                ContinueIteration:;  // goto label for stated-plan enforcement skip-dispatch

                // ── Plan capture (PlanFirst, iteration 0) ───────────────────
                // Extract any [PLAN]…[/PLAN] block the model emitted so it can
                // be re-injected into subsequent system prompts as a self-check.
                if (profile.PlanFirst && i == 0 && capturedPlan == null)
                {
                    int planStart = response.IndexOf("[PLAN]", StringComparison.OrdinalIgnoreCase);
                    int planEnd   = response.IndexOf("[/PLAN]", StringComparison.OrdinalIgnoreCase);
                    if (planStart >= 0 && planEnd > planStart)
                        capturedPlan = response.Substring(planStart, planEnd - planStart + 7).Trim();
                }

                // ── Final-answer detection and verify-pass ───────────────────
                if (!hasAction || response.Contains("Final Answer:"))
                {
                    // If verify pass is required and not yet done, fire one review iteration
                    if (profile.VerifyPass && !verifyDone && !verifyPending)
                    {
                        verifyPending = true;
                        // Inject a verify directive into history so the next iteration
                        // reviews the answer rather than emitting a new one blindly.
                        string verifyDirective =
                            "[SYSTEM — VERIFY PASS] Review your answer above against the plan " +
                            "and every Observation in this conversation. " +
                            "If everything is correct and complete, confirm and reply normally. " +
                            "If you find an error or gap, fix it now. " +
                            "This is your final check — do not loop further after this.";
                        _history.Add(new ChatMessage { Role = "user", Content = verifyDirective });
                        // Ensure we have at least one more iteration for the verify pass
                        if (i >= maxIterations - 1) maxIterations = i + 2;
                        continue;
                    }

                    if (verifyPending) verifyDone = true;
                    verifyPending = false;

                    hasProducedFinalAnswer = true;
                    break;
                }
                // Track that we produced some final text for fallback logic
                if (!hasAction) hasProducedFinalAnswer = true;
            }
            // §4: Terminal-state contract — never end silent after tool error
            bool lastWasTool = _history.Count > 0 && _history[^1].Role == "tool";
            bool lastAssistantEmpty = string.IsNullOrWhiteSpace(lastAssistantTextForFallback) || lastAssistantTextForFallback.TrimStart().StartsWith("{");
            if (!hasProducedFinalAnswer && (lastWasTool || lastAssistantEmpty) && _actionLog.Count > 0)
            {
                string fallback = BuildEscalationStopMessage(_escalation);
                yield return new AgentTextEvent { Text = fallback };
                _history.Add(new ChatMessage { Role = "assistant", Content = fallback });
                hasProducedFinalAnswer = true;
            }
        }

        /// <summary>
        /// Produces a stable fingerprint for a (tool, args) pair so that two
        /// calls are considered "the same command" purely on structure —
        /// independent of JSON key ordering or incidental whitespace — rather
        /// than relying on the model (or a human) eyeballing raw JSON strings.
        /// </summary>
        private static string ComputeFingerprint(string toolName, Dictionary<string, object> arguments)
        {
            var canonicalArgs = arguments
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(kv => kv.Key, kv => NormalizeArgValue(kv.Value));

            string canonicalJson = JsonSerializer.Serialize(canonicalArgs);
            string raw = toolName.Trim().ToLowerInvariant() + "::" + canonicalJson;

            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));
            return Convert.ToHexString(hash);
        }

        private static object NormalizeArgValue(object value)
        {
            // Collapse incidental formatting differences (trailing slashes,
            // mixed slash direction, surrounding whitespace, casing on
            // Windows-style paths) that would otherwise make two
            // functionally-identical calls hash differently.
            if (value is JsonElement je && je.ValueKind == JsonValueKind.String)
                value = je.GetString() ?? string.Empty;

            if (value is string s)
            {
                string normalized = s.Trim().Replace('\\', '/');
                normalized = Regex.Replace(normalized, "/+$", "");
                return normalized;
            }
            return value?.ToString() ?? string.Empty;
        }

        /// <summary>
        /// NOTE: success/failure classification used to live here as a text
        /// heuristic (looking for "Error:", non-zero "Exit" markers, etc.).
        /// That was replaced by having every IAgentTool report a structured
        /// ToolResult.Success directly, so the engine never has to guess from
        /// output text again. See ToolResult in IAgentTool.cs.
        /// </summary>

        private static string SummarizeArgs(Dictionary<string, object> args)
        {
            try
            {
                string json = JsonSerializer.Serialize(args);
                return Truncate(json, 160);
            }
            catch
            {
                return "(args)";
            }
        }

        private static string Truncate(string text, int maxLen)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxLen) return text;
            return text.Substring(0, maxLen) + "...";
        }

        // §2: Detect hallucinated Observation text in same turn as tool JSON
        private static int FindFabricatedObservationIndex(string text)
        {
            if (string.IsNullOrEmpty(text)) return -1;
            // Patterns that look like a tool result narrated by the model
            var patterns = new[] { "Observation:", "Observation :", "Result:", "Result :", "The file", "does not exist", "exists", "XCU_NOT_FOUND" };
            // Quick check for Observation: anywhere
            int obs = text.IndexOf("Observation:", StringComparison.OrdinalIgnoreCase);
            if (obs != -1) return obs;
            obs = text.IndexOf("Result:", StringComparison.OrdinalIgnoreCase);
            if (obs != -1) return obs;
            // More heuristic: "The file \"...\" does not exist" immediately after JSON
            var m = Regex.Match(text, @"The file\s+""[^""]+""\s+does not exist", RegexOptions.IgnoreCase);
            if (m.Success) return m.Index;
            return -1;
        }

        /// <summary>
        /// Cancels the tool call that is currently executing without cancelling the
        /// outer task loop. The dispatch block catches the OperationCanceledException
        /// and returns a clean Fail result, allowing the loop to inform the model and
        /// continue (or stop, depending on streak counts).
        /// </summary>
        public void CancelCurrentTool() => _currentToolCts?.Cancel();

        /// <summary>
        /// Nested class tracking per-task escalation state so the engine can
        /// make informed, non-repetitive stop-and-ask messages. Reset at the
        /// start of each RunTaskStreamAsync invocation.
        /// </summary>
        private sealed class EscalationState
        {
            /// <summary>Current tier: 0=hint-follow, 1=discovery, 2=tool-fallback, 3=ask-user.</summary>
            public int CurrentTier { get; set; } = 0;

            /// <summary>
            /// Mandatory hint from the last failed tool's structured error response.
            /// When non-null the engine enforces Tier 0: the model's next call must
            /// execute this hint. Cleared once the model follows it or after Tier advance.
            /// </summary>
            public string? PendingHint { get; set; }

            /// <summary>Tool names attempted during failure sequences (for stop message).</summary>
            public List<string> ToolsAttempted { get; } = new();

            /// <summary>Corresponding error excerpts (parallel to ToolsAttempted).</summary>
            public List<string> ErrorsSeen { get; } = new();

            /// <summary>
            /// The text of the last stop-and-ask message emitted. Used to guarantee
            /// no two consecutive ask-user messages are textually identical.
            /// </summary>
            public string? LastStopMessage { get; set; }
        }

        /// <summary>
        /// Generates a dynamic, state-derived stop-and-ask message from the current
        /// EscalationState. Never produces the same text twice in a row (last text
        /// is tracked in escalation.LastStopMessage). Replaces the old static
        /// "Want me to retry with a different approach?" template.
        /// </summary>
        private string BuildEscalationStopMessage(EscalationState escalation)
        {
            var sb = new System.Text.StringBuilder();

            int attemptCount = escalation.ToolsAttempted.Count;

            if (attemptCount == 0 && _actionLog.Count == 0)
            {
                // Nothing was attempted at all (e.g. backend crash before first tool call)
                sb.AppendLine("I wasn't able to start on this task — the backend may have failed silently before any tool was run.");
                sb.AppendLine("Could you try again, or let me know if you'd like to approach it differently?");
            }
            else
            {
                // Show what was tried — use actionLog for full picture if escalation list is thin
                var tried = escalation.ToolsAttempted.Count > 0
                    ? escalation.ToolsAttempted
                    : _actionLog.Where(r => !r.Success).Select(r => r.ToolName).ToList();

                var errors = escalation.ErrorsSeen.Count > 0
                    ? escalation.ErrorsSeen
                    : _actionLog.Where(r => !r.Success).Select(r => Truncate(r.ObservationExcerpt, 100)).ToList();

                if (tried.Count == 1)
                {
                    sb.AppendLine($"I tried `{tried[0]}` but it failed:");
                    if (errors.Count > 0) sb.AppendLine($"  → {errors[0]}");
                }
                else if (tried.Count > 1)
                {
                    sb.AppendLine("I worked through the available recovery steps but couldn't complete the task:");
                    for (int i = 0; i < tried.Count; i++)
                    {
                        string err = i < errors.Count ? errors[i] : "(failed)";
                        sb.AppendLine($"  {i + 1}. `{tried[i]}` → {err}");
                    }
                }
                else
                {
                    // actionLog has history but escalation.ToolsAttempted is empty (only safe calls failed)
                    sb.AppendLine($"I ran into {_actionLog.Count(r => !r.Success)} failure(s) while working on this:");
                    sb.AppendLine(BuildActionHistorySummary(plain: true));
                }

                sb.AppendLine();

                // Tier-appropriate closing question — varies by attempt count so it never repeats verbatim
                string question;
                if (escalation.CurrentTier >= 3)
                {
                    question = tried.Count switch
                    {
                        0 => "I'm not sure how to start — do you know the correct approach?",
                        1 => $"After trying `{tried[0]}`, I'm stuck. Could you point me in the right direction?",
                        2 => $"After two different approaches both failed, I need your help. Do you know what the right path is here?",
                        _ => $"After {tried.Count} attempts across different approaches, I can't make further progress automatically. Could you share what I might be missing, or tell me how you'd like to handle this?"
                    };
                }
                else
                {
                    question = tried.Count switch
                    {
                        0 => "I'm not sure how to proceed — would you like me to try a different approach?",
                        _ => $"I've exhausted the automatic recovery options for this path. Should I try something else, or would you like to handle this step manually?"
                    };
                }

                // Guarantee non-repetition: if this exact question was the last stop message, append context
                if (escalation.LastStopMessage != null &&
                    escalation.LastStopMessage.Contains(question.Substring(0, Math.Min(40, question.Length))))
                {
                    question += $" (I've now tried {_actionLog.Count} tool call(s) total with {_actionLog.Count(r => !r.Success)} failure(s)."  +
                                " Additional context or a different instruction would help.)";
                }

                sb.Append(question);
            }

            string msg = sb.ToString().TrimEnd();
            escalation.LastStopMessage = msg;
            return msg;
        }

        /// <summary>
        /// Renders the most recent attempted actions and their outcomes as
        /// either a system-prompt-injectable block (compact, per call) or a
        /// plain human-readable summary (used in the "I'm stuck" message).
        /// </summary>
        private string BuildActionHistorySummary(bool plain = false)
        {
            if (_actionLog.Count == 0) return plain ? "(no tool calls attempted yet)" : string.Empty;

            var recent = _actionLog.Skip(Math.Max(0, _actionLog.Count - ACTION_HISTORY_CONTEXT_SIZE));
            var lines = new List<string>();
            int idx = 1;
            foreach (var r in recent)
            {
                string status = r.Success ? "OK" : "FAILED";
                if (plain)
                {
                    lines.Add($"{idx}. {r.ToolName} {r.ArgsSummary} -> {status}: {r.ObservationExcerpt}");
                }
                else
                {
                    lines.Add($"- [{status}] {r.ToolName} {r.ArgsSummary}" + (r.Success ? "" : $" (error excerpt: {r.ObservationExcerpt})"));
                }
                idx++;
            }
            return string.Join("\n", lines);
        }

        /// <summary>The global rules file from Settings → Rules, capped so a huge file cannot crowd out the context window.</summary>
        private static string ReadUserRules()
        {
            try
            {
                string path = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HIDE", "rules", "user_global.md");
                if (!System.IO.File.Exists(path)) return "";
                string text = System.IO.File.ReadAllText(path).Trim();
                return text.Length > 8000 ? text.Substring(0, 8000) : text;
            }
            catch { return ""; }
        }

        private string BuildSystemPrompt(EffortProfile profile, bool enableThinking = true, string? capturedPlan = null, bool verifyPending = false)
        {
            var sb = new System.Text.StringBuilder();

            // The persona, tone, safety and working-contract text lives in AssistantSystemPrompt (built in code, per effort mode).
            sb.Append(AssistantSystemPrompt.Build(profile.Mode, DateTime.Now, _inference.ResolvedContextTokens));

            // User instructions: Settings → Rules (user_global.md) and Settings → Conversation → Custom system prompt.
            string userRules = ReadUserRules(), customPrompt = HIDE.Services.SettingsService.GetString("conversation.customPrompt", "").Trim();
            if (userRules.Length > 0 || customPrompt.Length > 0)
            {
                sb.AppendLine("## User Instructions (from the developer's settings; follow them unless they conflict with the Working contract)");
                if (userRules.Length > 0) sb.AppendLine(userRules);
                if (customPrompt.Length > 0) sb.AppendLine(customPrompt);
                sb.AppendLine();
            }

            string userContext = UserContext.BuildPromptSection(_workspacePath);
            if (userContext.Length > 0) sb.Append(userContext);

            // Inject Real-time Workspace Context (namespaced per workspace, §1)
            var ctx = WorkspaceContextProvider?.Invoke();
            string? rawWs = ctx?.WorkspacePath ?? _workspacePath;
            string wsPath = rawWs ?? "";
            bool isScratch = wsPath.Contains("assistant-scratch", StringComparison.OrdinalIgnoreCase);
            bool hasWorkspace = !string.IsNullOrEmpty(rawWs) && !isScratch && System.IO.Directory.Exists(rawWs);
            sb.AppendLine("# Workspace & Environment Context");
            if (hasWorkspace)
            {
                sb.AppendLine($"- Current Workspace Root: {wsPath} (Workspace: {System.IO.Path.GetFileName(wsPath.TrimEnd(System.IO.Path.DirectorySeparatorChar))})");
                sb.AppendLine($"- Scratch (session { _sessionId}): {SessionScratchDir} (use only when explicitly asked or when no workspace path is given)");
            }
            else
            {
                sb.AppendLine($"- Workspace: none open");
                sb.AppendLine($"- Session scratch: {SessionScratchDir} (default for file ops when no folder is open — say so explicitly)");
                sb.AppendLine($"- Rule: When no workspace is open and a request implies a file operation, do NOT invent or reuse an absolute path from memory (e.g., prior session's D:\\...). Either ask the user where to create the file, or use the scratch directory above and state it clearly.");
            }
            if (hasWorkspace && ctx?.AdditionalFolders is { Count: > 0 })
                sb.AppendLine($"- Other Workspace Folders (same workspace, use absolute paths): {string.Join("; ", ctx.AdditionalFolders)}");
            if (!string.IsNullOrEmpty(ctx?.ActiveFileName))
            {
                sb.AppendLine($"- Currently Active Editor Tab: {ctx.ActiveFileName} ({ctx.ActiveFilePath})");
            }
            if (ctx?.OpenFiles != null && ctx.OpenFiles.Count > 0)
            {
                sb.AppendLine($"- Open Editor Tabs: {string.Join(", ", ctx.OpenFiles)}");
            }
            sb.AppendLine();
            sb.AppendLine("RAG/Memory Note: Any prior session context is namespaced per workspace root. Do not leak prior workspace's paths, file lists, or conventions into current workspace. Treat \"no folder opened\" as a distinct state.");
            sb.AppendLine();

            // Inject Available Tools Documentation — XCU unified (was fs.*)
            sb.AppendLine("# Available Interactive Tools");
            sb.AppendLine("You have access to explicit tools that execute via XCU.exe (unified XCU, not legacy fs.*):");
            sb.AppendLine("- `xcu.read`: {\"path\": \"...\"}");
            sb.AppendLine("- `xcu.write`: {\"path\": \"...\", \"content\": \"...\"}");
            sb.AppendLine("- `xcu.patch`: {\"path\": \"...\", \"old_str\": \"...\", \"new_str\": \"...\"}");
            sb.AppendLine("- `xcu.create`: {\"path\": \"...\", \"content\": \"...\"}");
            sb.AppendLine("- `xcu.mkdir`: {\"path\": \"...\"}");
            sb.AppendLine("- `xcu.remove`: {\"path\": \"...\", \"recursive\": true/false}");
            sb.AppendLine("- `xcu.move`: {\"source\": \"...\", \"destination\": \"...\"}");
            sb.AppendLine("- `xcu.copy`: {\"source\": \"...\", \"destination\": \"...\"}");
            sb.AppendLine("- `xcu.list`: {\"path\": \"...\"}");
            sb.AppendLine("- `xcu.tree`: {\"path\": \"...\"}");
            sb.AppendLine("- `xcu.search`: {\"query\": \"...\", \"path\": \"...\"}");
            sb.AppendLine("- `xcu.stat`: {\"path\": \"...\"}");
            sb.AppendLine("- `xcu`: {\"command\": \"...\"}  // raw XCU, e.g. \"read test.txt\" or \"ls --json .\" or \"calc 2+2\"");
            sb.AppendLine("- `shell.run`: {\"command\": \"...\", \"cwd\": \"...\"}");
            sb.AppendLine("- `build.run`: {\"command\": \"...\"}");
            sb.AppendLine("- `test.run`: {\"command\": \"...\"}");
            // Tools contributed by MCP servers (Settings → MCP Servers) are not in the fixed list above.
            var mcpTools = _tools.Values.Where(t => t.Name.StartsWith("mcp.", StringComparison.Ordinal)).ToList();
            if (mcpTools.Count > 0)
            {
                sb.AppendLine("- MCP tools from the developer's configured servers (call them exactly like the tools above):");
                foreach (var t in mcpTools) sb.AppendLine($"- `{t.Name}`: {t.Description} Parameters (JSON schema): {t.ParametersJsonSchema.Replace("\r", "").Replace("\n", " ")}");
            }
            sb.AppendLine();
            sb.AppendLine("## How to Call Tools");
            sb.AppendLine("When you need to call a tool, you MUST first explain your reasoning in a <think> block, then provide the tool call as a JSON object.");
            sb.AppendLine();
            if (_actionLog.Count > 0)
            {
                sb.AppendLine("## Previous Action History (Most recent at bottom)");
                sb.AppendLine(BuildActionHistorySummary());
                sb.AppendLine("Do not propose a call that is byte-for-byte identical to any FAILED entry above.");
                sb.AppendLine();
            }

            sb.AppendLine("## Error Recovery Strategy (mandatory when the last Observation was a failure)");
            sb.AppendLine("Before writing your next tool call, use your <think> block to explicitly work through these steps in order:");
            sb.AppendLine("1. Quote or paraphrase the exact error from the Observation. Do not skip straight to a fix without naming the error first.");
            sb.AppendLine("2. Classify the failure, then apply the matching fix:");
            sb.AppendLine("   - Wrong/malformed command or arguments -> work out the corrected command syntax.");
            sb.AppendLine("   - Path targets a file when a directory was expected (e.g. a `.code-workspace`, `.sln`, or other file path passed to a directory-only operation) -> retarget the parent directory instead.");
            sb.AppendLine("   - Path/file does not exist -> use `xcu.list` or `xcu.tree` (or raw `xcu ls`) on the nearest existing parent to discover the real path before retrying.");
            sb.AppendLine("   - Permission/access denied -> try an alternate location or approach; do not just retry the same privileged action.");
            sb.AppendLine("   - Tool/command not found -> check for an equivalent tool or a different invocation syntax.");
            sb.AppendLine("   - Unrecognized or unexpected error -> do not force-fit it into one of the above categories. Treat it as a new, unknown problem: state explicitly that this is a different failure than before, form a fresh hypothesis about the cause from scratch, and choose a genuinely different next action to test that hypothesis.");
            sb.AppendLine("3. Compare your planned next action against every command you have already tried in this task. If it is identical (same tool, same arguments) to a call that already failed, you MUST change something concrete (path, arguments, tool, or approach) before calling it again.");
            sb.AppendLine("RULE: DO NOT repeat the exact same failing command. If two consecutive attempts at fixing the same issue also fail, stop iterating on that approach entirely, explain the situation to the user in plain text, and ask how they'd like to proceed instead of trying a third variant blindly.");
            sb.AppendLine();
            sb.AppendLine("Format your response exactly like this:");
            sb.AppendLine("<think>");
            sb.AppendLine("[Your reasoning here. Analyze observations, errors, and decide next steps.]");
            sb.AppendLine("</think>");
            sb.AppendLine("{");
            sb.AppendLine("  \"tool\": \"<tool_name>\",");
            sb.AppendLine("  \"args\": { \"path\": \"...\" }");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("The system will execute the tool and provide the real output in the next message as `Observation: ...`.");
            sb.AppendLine("Once you have the answer, respond with normal text to the user without a tool call.");
            sb.AppendLine();

            sb.AppendLine("# HIDE Knowledge Base");
            sb.AppendLine();
            sb.AppendLine("## What is XCU?");
            sb.AppendLine("XCU (Xalme Command Utilities) is a portable command ecosystem written in Rust that provides deterministic output, stable exit codes, an optional JSON envelope (`--json`), and platform parity contracts.");
            sb.AppendLine();

            // Emit the profile directive (replaces the three hardcoded mode lines)
            sb.AppendLine(profile.Directive);

            // Plan-first instruction
            if (profile.PlanFirst)
            {
                sb.AppendLine();
                sb.AppendLine("## Plan-First Requirement");
                sb.AppendLine("Before any tool call, emit a short numbered plan (max 5 items) prefixed with [PLAN] and closed with [/PLAN].");
                sb.AppendLine("Example: [PLAN]\n1. List the workspace files.\n2. Read the largest file.\n3. Summarise it.\n[/PLAN]");
                sb.AppendLine("Stick to this plan for the rest of the task.");
            }

            // Re-inject captured plan on subsequent iterations
            if (!string.IsNullOrEmpty(capturedPlan))
            {
                sb.AppendLine();
                sb.AppendLine("## Active Plan (from iteration 0 — follow this)");
                sb.AppendLine(capturedPlan);
            }

            // Verify-pass instruction
            if (verifyPending)
            {
                sb.AppendLine();
                sb.AppendLine("## Verify Pass");
                sb.AppendLine("Review your candidate answer against the plan above and every Observation in this conversation.");
                sb.AppendLine("If correct and complete: confirm and reply normally.");
                sb.AppendLine("If you find an error or gap: fix it now. Do not loop after this step.");
            }

            if (enableThinking)
            {
                if (_nativeThinkingSupported)
                {
                    // Model natively emits <think>...</think> reasoning tokens.
                    // Reinforce the native format explicitly.
                    sb.AppendLine("Thinking: Enabled (Native). Use your internal <think>...</think> reasoning tokens to plan thoroughly before every tool call and final answer.");
                    if (profile.ThinkingBudget > 0)
                        sb.AppendLine($"Keep internal reasoning under ~{profile.ThinkingBudget} tokens.");
                }
                else
                {
                    // Model does not have native reasoning tokens. Use harness-level CoT emulation:
                    // the harness strips [THINKING]...[/THINKING] from the visible response and routes
                    // it to the thought panel with an '(emulated)' badge.
                    sb.AppendLine("Thinking: Enabled (Emulated). Before proposing any tool call or final answer, write out your step-by-step reasoning inside a [THINKING]...[/THINKING] block. This block will be hidden from the user and shown only in the thought panel. Then give your actual tool call JSON or response after the closing [/THINKING] tag.");
                    if (profile.ThinkingBudget > 0)
                        sb.AppendLine($"Keep your [THINKING] block under ~{profile.ThinkingBudget} tokens.");
                    sb.AppendLine("Example:");
                    sb.AppendLine("[THINKING]");
                    sb.AppendLine("The user asked about X. I need to first check Y because Z. I'll use xcu.list to explore the directory.");
                    sb.AppendLine("[/THINKING]");
                    sb.AppendLine("{ \"tool\": \"xcu.list\", \"args\": { \"path\": \".\" } }");
                }
            }
            else
            {
                sb.AppendLine("Thinking: Disabled. Provide immediate, direct answers without extended internal thinking monologues.");
            }

            string xemBlock = XemKnowledge.BuildKnowledgeBlock();
            if (!string.IsNullOrWhiteSpace(xemBlock))
                sb.AppendLine(xemBlock.Trim());

            return sb.ToString();
        }

        /// <summary>
        /// Length of the trailing run of <paramref name="buffer"/> that could still grow into one of
        /// <paramref name="markers"/>, and so must be held back rather than emitted.
        /// <para>
        /// Tokenizers split "[THINKING]" into several tokens ("[", "TH", "INK", "ING", "]"), so a
        /// marker almost never arrives whole. Without this, the partial prefix fails the
        /// <c>IndexOf</c> test, gets flushed to the UI as ordinary text, and the remainder then
        /// matches nothing — which is exactly how the literal markers ended up rendered in the chat
        /// body. The native &lt;think&gt; path always had this guard; the emulated path did not.
        /// </para>
        /// </summary>
        private static int PartialMarkerSuffixLength(string buffer, params string[] markers)
        {
            int hold = 0;
            foreach (string marker in markers)
            {
                // Longest proper prefix of marker that is also a suffix of buffer.
                int max = Math.Min(buffer.Length, marker.Length - 1);
                for (int len = max; len > 0; len--)
                {
                    if (string.Compare(buffer, buffer.Length - len, marker, 0, len,
                                       StringComparison.OrdinalIgnoreCase) == 0)
                    {
                        if (len > hold) hold = len;
                        break;
                    }
                }
            }
            return hold;
        }

        /// <summary>
        /// Splits streamed text into the part safe to show and the part that might be a tool call.
        /// <para>
        /// A tool call is only recognised once the whole response is buffered
        /// (<see cref="ParseAction"/>), but text is streamed to the UI as it arrives — so the call's
        /// JSON was always shown to the user as if it were prose before anyone knew what it was.
        /// From the first '{' onward — the same point <c>ParseAction</c>'s direct-JSON format keys
        /// on — output is withheld into <paramref name="held"/>. The caller flushes it verbatim if
        /// the turn turns out not to contain a tool call, so ordinary prose with braces in it (code,
        /// JSON the user asked about) is delayed, never dropped.
        /// </para>
        /// </summary>
        private static string SplitVisibleText(string text, ref bool suppressing, System.Text.StringBuilder held)
        {
            if (suppressing)
            {
                held.Append(text);
                return "";
            }

            int brace = text.IndexOf('{');
            if (brace < 0) return text;

            suppressing = true;
            held.Append(text.Substring(brace));
            return text.Substring(0, brace);
        }

        private AgentAction? ParseAction(string text)
        {
            try
            {
                // Format 1: Action: <toolName>\nAction Input: <json>
                int actionIdx = text.IndexOf("Action:", StringComparison.OrdinalIgnoreCase);
                int inputIdx = text.IndexOf("Action Input:", StringComparison.OrdinalIgnoreCase);
                if (actionIdx != -1 && inputIdx != -1 && inputIdx > actionIdx)
                {
                    int actionEnd = text.IndexOf('\n', actionIdx);
                    if (actionEnd == -1 || actionEnd > inputIdx) actionEnd = inputIdx;
                    string toolName = text.Substring(actionIdx + 7, actionEnd - (actionIdx + 7)).Trim();

                    string inputRemainder = text.Substring(inputIdx + 13).Trim();
                    string json = ExtractBalancedJson(inputRemainder);
                    if (!string.IsNullOrEmpty(json))
                    {
                        var args = JsonSerializer.Deserialize<Dictionary<string, object>>(RepairJson(json));
                        if (args != null)
                        {
                            return new AgentAction { ToolName = toolName, Arguments = args };
                        }
                    }
                }

                // Format 2: Direct tool call JSON block: {"tool": "file_system", "args": {...}}
                int braceIdx = text.IndexOf('{');
                if (braceIdx != -1)
                {
                    string candJson = RepairJson(ExtractBalancedJson(text.Substring(braceIdx)));
                    if (!string.IsNullOrEmpty(candJson))
                    {
                        using var doc = JsonDocument.Parse(candJson);
                        if (doc.RootElement.TryGetProperty("tool", out var toolProp) && _tools.ContainsKey(toolProp.GetString() ?? ""))
                        {
                            string toolName = toolProp.GetString()!;
                            var args = doc.RootElement.TryGetProperty("args", out var argsProp)
                                ? JsonSerializer.Deserialize<Dictionary<string, object>>(argsProp.GetRawText()) ?? new()
                                : new();
                            return new AgentAction { ToolName = toolName, Arguments = args };
                        }
                    }
                }

                return null;
            }
            catch { return null; }
        }

        /// <summary>
        /// Small local models often write Windows paths with single backslashes inside JSON strings ("C:\Tests\chat"), which is invalid JSON.
        /// Valid JSON is returned untouched; otherwise every backslash that does not start a legal escape is doubled.
        /// </summary>
        internal static string RepairJson(string json)
        {
            if (string.IsNullOrEmpty(json)) return json;
            try { using var _ = JsonDocument.Parse(json); return json; } catch (JsonException) { }

            var sb = new System.Text.StringBuilder(json.Length + 16);
            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];
                if (c != '\\') { sb.Append(c); continue; }
                char n = i + 1 < json.Length ? json[i + 1] : ' ';
                bool hex4 = n == 'u' && i + 5 < json.Length && Uri.IsHexDigit(json[i + 2]) && Uri.IsHexDigit(json[i + 3]) && Uri.IsHexDigit(json[i + 4]) && Uri.IsHexDigit(json[i + 5]);
                if (n == '\\' || n == '"' || n == '/' || n == 'n' || n == 't' || n == 'r' || n == 'b' || n == 'f' || hex4)
                {
                    sb.Append(c).Append(n); i++;   // legal escape (an escaped backslash consumes both characters)
                }
                else sb.Append("\\\\");
            }
            return sb.ToString();
        }

        private static string ExtractBalancedJson(string text)
        {
            int start = text.IndexOf('{');
            if (start == -1) return string.Empty;

            int depth = 0;
            bool inString = false;
            bool escape = false;

            for (int i = start; i < text.Length; i++)
            {
                char c = text[i];
                if (escape)
                {
                    escape = false;
                    continue;
                }
                if (c == '\\')
                {
                    escape = true;
                    continue;
                }
                if (c == '"')
                {
                    inString = !inString;
                    continue;
                }
                if (!inString)
                {
                    if (c == '{') depth++;
                    else if (c == '}')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            return text.Substring(start, i - start + 1);
                        }
                    }
                }
            }
            return string.Empty;
        }

        /// <summary>
        /// Extracts the structured 'suggestion' field from an XCU-style JSON error observation.
        /// XCU errors look like: { "success": false, "error": { "suggestion": "run 'xcu cmds'..." } }
        /// Returns null if no suggestion is present or the text isn't parseable JSON.
        /// Never throws — safe to call on any observation string.
        /// </summary>
        private static string? ExtractSuggestionFromObservation(string observation)
        {
            if (string.IsNullOrWhiteSpace(observation)) return null;
            try
            {
                // Find the first JSON object in the observation
                int jsonStart = observation.IndexOf('{');
                if (jsonStart < 0) return null;
                string jsonText = ExtractBalancedJson(observation.Substring(jsonStart));
                if (string.IsNullOrEmpty(jsonText)) return null;

                using var doc = JsonDocument.Parse(jsonText);
                var root = doc.RootElement;

                // Check root-level 'suggestion'
                if (root.TryGetProperty("suggestion", out var s1) && s1.ValueKind == JsonValueKind.String)
                    return s1.GetString()?.Trim();

                // Check nested 'error.suggestion' (XCU standard format)
                if (root.TryGetProperty("error", out var errNode) && errNode.ValueKind == JsonValueKind.Object)
                {
                    if (errNode.TryGetProperty("suggestion", out var s2) && s2.ValueKind == JsonValueKind.String)
                        return s2.GetString()?.Trim();
                    // Also check 'error.hint' as a fallback key some tools use
                    if (errNode.TryGetProperty("hint", out var s3) && s3.ValueKind == JsonValueKind.String)
                        return s3.GetString()?.Trim();
                }

                return null;
            }
            catch { return null; }
        }

        /// <summary>
        /// Scans the model's full response (including any &lt;think&gt; block) for statements of
        /// intent like "I'll try xcu cmds" or "I should run xcu.list" and extracts the
        /// most recently stated tool name. Used for stated-plan enforcement: if the model
        /// says it plans to call X but emits a call to Y, the harness surfaces a correction.
        ///
        /// This is intentionally conservative: it only returns a match when the stated tool
        /// name exactly matches a known tool in the registry. Unknown/ambiguous tokens are
        /// ignored so the guard doesn't fire on every free-text mention of a tool.
        /// </summary>
        private string? ExtractStatedToolFromThinkBlock(string response)
        {
            if (string.IsNullOrWhiteSpace(response)) return null;
            try
            {
                // Extract think block content
                int thinkStart = response.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
                int thinkEnd   = response.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
                string thinkText;
                if (thinkStart >= 0 && thinkEnd > thinkStart)
                {
                    thinkText = response.Substring(thinkStart + 7, thinkEnd - thinkStart - 7);
                }
                else
                {
                    // If there's no think block, try the emulated [THINKING] format
                    int emStart = response.IndexOf("[THINKING]", StringComparison.OrdinalIgnoreCase);
                    int emEnd   = response.IndexOf("[/THINKING]", StringComparison.OrdinalIgnoreCase);
                    if (emStart >= 0 && emEnd > emStart)
                        thinkText = response.Substring(emStart + 10, emEnd - emStart - 10);
                    else
                        return null;
                }

                // Patterns: "I'll [try|run|use|call|switch to|execute] `<tool>` or <tool>"
                // Also: "let me [try|run...] <tool>" / "I should [use|try...] <tool>"
                // Intent verbs followed by tool name (backtick or bare)
                var intentPattern = new Regex(
                    @"(?:I(?:'ll| will| should| need to| am going to)|[Ll]et me|[Ll]et's try|[Tt]ry(?:ing)?|[Rr]un(?:ning)?)\s+" +
                    @"(?:to\s+)?(?:`([^`]+)`|([\w.]+))",
                    RegexOptions.IgnoreCase);

                string? lastStatedTool = null;
                foreach (Match m in intentPattern.Matches(thinkText))
                {
                    // Group 1 = backtick-quoted, Group 2 = bare word
                    string candidate = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim();
                    if (_tools.ContainsKey(candidate))
                        lastStatedTool = candidate;
                }

                return lastStatedTool;
            }
            catch { return null; }
        }
    }

    public class WorkspaceContext
    {
        public string? WorkspacePath { get; set; }
        /// <summary>The other folders of a multi-root workspace (the first one is <see cref="WorkspacePath"/>).</summary>
        public List<string> AdditionalFolders { get; set; } = new();
        public string? ActiveFilePath { get; set; }
        public string? ActiveFileName { get; set; }
        public List<string> OpenFiles { get; set; } = new();
    }

    public class ChatMessage
    {
        public string Role { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
    }

    public class AgentAction
    {
        public string ToolName { get; set; } = string.Empty;
        public Dictionary<string, object> Arguments { get; set; } = new();
    }

    public abstract class AgentStreamEvent {}
    
    public class AgentClearTextEvent : AgentStreamEvent {}
    
    public class AgentTextEvent : AgentStreamEvent 
    { 
        public string Text { get; set; } = string.Empty;
    }
    
    public class AgentActivityEvent : AgentStreamEvent 
    {
        public string Type { get; set; } = string.Empty; // e.g. "Explore", "Edit", "Command", "Thought"
        public string Summary { get; set; } = string.Empty; // e.g. "Explored 3 files", "Edited core.rs"
        public string Details { get; set; } = string.Empty; // Raw output/diff
        public string? Additions { get; set; }
        public string? Deletions { get; set; }
        public bool IsSuccess { get; set; } = true;
        public string? FilePath { get; set; }
    }

    public class AgentThoughtEvent : AgentStreamEvent
    {
        public string Text { get; set; } = string.Empty;
        /// <summary>
        /// True when the thought came from real native reasoning tokens (e.g. &lt;think&gt;...&lt;/think&gt;).
        /// False when it came from harness-level [THINKING] CoT emulation.
        /// The UI uses this to show an "(emulated)" badge on non-native thought blocks.
        /// </summary>
        public bool IsNative { get; set; } = true;
    }

    public class AgentBackgroundTaskEvent : AgentStreamEvent
    {
        public string TaskId { get; set; } = string.Empty;
        public string TaskName { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string ResultText { get; set; } = string.Empty;
    }
}
