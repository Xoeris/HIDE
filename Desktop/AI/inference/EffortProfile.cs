using System;

namespace HIDE.AI.Inference
{
    /// <summary>
    /// The two operating modes for the Assistant agent.
    /// Pro = assistant-first (answer, use tools only when needed).
    /// Max = agent-first (plan → act → verify).
    /// </summary>
    public enum EffortMode
    {
        Pro,
        Max
    }

    /// <summary>
    /// Immutable snapshot of all effort parameters resolved from a (mode, level, effortEnabled)
    /// triple. Used by both the UI (labels, hint text) and the engine (budgets).
    /// Nothing downstream switches on <see cref="EffortLevel"/> any more — use this record.
    /// </summary>
    public sealed record EffortProfile(
        EffortMode Mode,
        int Level,
        string Label,
        int MaxTokens,
        float Temperature,
        float TopP,
        int MaxIterations,
        bool PlanFirst,
        bool VerifyPass,
        int ThinkingBudget,
        string Directive,
        bool EffortEnabled)
    {
        // ── Resolve table ──────────────────────────────────────────────────────
        // Tokens are requested ceilings; ClampTo brings them to what the model
        // can actually serve. Temperature is intentionally low on every level:
        // more effort = more budget + more checking, not more randomness.
        // Hot samplers break tool-call JSON far more often.

        private static readonly EffortProfile[] _pro =
        {
            // level 0 — Low
            new(EffortMode.Pro, 0, "Low",   768,  0.20f, 0.92f, 2,  false, false, 256,
                "Mode: Pro. Provide a concise, direct answer. Use tools only when you cannot answer from knowledge alone.", true),
            // level 1 — Medium
            new(EffortMode.Pro, 1, "Medium", 1536, 0.25f, 0.93f, 4,  false, false, 512,
                "Mode: Pro. Plan briefly, then act. Use tools to verify facts. Produce clean, production-grade output.", true),
            // level 2 — High
            new(EffortMode.Pro, 2, "High",  2560, 0.30f, 0.95f, 6,  false, true,  1024,
                "Mode: Pro (High). Reason through requirements, use tools to inspect and verify, and produce a complete, reviewed solution.", true),
            // level 3 — Ultra
            new(EffortMode.Pro, 3, "Ultra", 4096, 0.30f, 0.95f, 8,  true,  true,  2048,
                "Mode: Pro (Ultra). Produce an explicit plan first, then execute it methodically. Verify your final answer against the plan before replying.", true),
        };

        private static readonly EffortProfile[] _max =
        {
            // level 0 — Mini
            new(EffortMode.Max, 0, "Mini",  1536, 0.20f, 0.92f, 4,  false, false, 512,
                "Mode: Max. Reason step-by-step. Use tools proactively. Aim for complete, robust implementations.", true),
            // level 1 — Low
            new(EffortMode.Max, 1, "Low",   2560, 0.25f, 0.93f, 8,  false, false, 1024,
                "Mode: Max (Low). Analyze architecture and requirements carefully. Use tools to explore, then produce a thorough solution.", true),
            // level 2 — High
            new(EffortMode.Max, 2, "High",  4096, 0.30f, 0.95f, 12, true,  false, 2048,
                "Mode: Max (High). Emit a numbered plan before any tool call. Execute it step by step, verifying each step before moving on.", true),
            // level 3 — Super
            new(EffortMode.Max, 3, "Super", 8192, 0.30f, 0.95f, 20, true,  true,  4096,
                "Mode: Max (Super). Plan first. Execute methodically. Verify your final answer end-to-end against every observation before replying.", true),
        };

        /// <summary>
        /// Resolve the full profile from a (mode, level, effortEnabled) triple.
        /// When <paramref name="effortEnabled"/> is <c>false</c> (Enhanced off), the slider level
        /// still contributes to token and step budgets, but <see cref="PlanFirst"/>,
        /// <see cref="VerifyPass"/> are suppressed and <see cref="ThinkingBudget"/> is halved.
        /// </summary>
        public static EffortProfile Resolve(EffortMode mode, int level, bool effortEnabled)
        {
            // Clamp level to valid range
            if (level < 0) level = 0;
            if (level > 3) level = 3;

            EffortProfile base_ = mode == EffortMode.Max ? _max[level] : _pro[level];

            if (!effortEnabled)
            {
                // Enhanced-off: keep step/token budgets, suppress planning overhead.
                return base_ with
                {
                    PlanFirst       = false,
                    VerifyPass      = false,
                    ThinkingBudget  = Math.Max(128, base_.ThinkingBudget / 2),
                    Directive       = base_.Directive.Replace("Emit a numbered plan before any tool call. ", "")
                                                     .Replace("Plan first. ", "")
                                                     .Replace("Verify your final answer end-to-end against every observation before replying.", "")
                                                     .Replace("Verify your final answer against the plan before replying.", "")
                                                     .TrimEnd('.').TrimEnd() + ". (Planning overhead disabled.)",
                    EffortEnabled   = false
                };
            }

            return base_;
        }

        /// <summary>
        /// Returns a new profile with <see cref="MaxTokens"/> clamped to what the provider
        /// can actually serve: <c>modelContextTokens − promptTokens − 512</c> (reserve for
        /// overhead).  If the model context is unknown or tiny the result is floored at 256 so
        /// inference never gets a zero/negative budget.
        /// </summary>
        /// <param name="modelContextTokens">
        /// Token capacity reported by the loaded model (e.g. from the GGUF header, capped at 32768).
        /// </param>
        /// <param name="promptTokens">
        /// Estimated tokens already consumed by the current prompt + history.
        /// </param>
        public EffortProfile ClampTo(int modelContextTokens, int promptTokens)
        {
            const int Reserve = 512;
            int available = Math.Max(256, modelContextTokens - promptTokens - Reserve);
            if (MaxTokens <= available)
                return this; // no clamping needed

            return this with { MaxTokens = available };
        }

        /// <summary>
        /// Human-readable hint shown under the slider: e.g. "≈4k tokens · up to 12 steps · plans first".
        /// </summary>
        public string HintText
        {
            get
            {
                string tokens = MaxTokens >= 1024
                    ? $"≈{MaxTokens / 1024}k tokens"
                    : $"≈{MaxTokens} tokens";

                string thinking = ThinkingBudget >= 1024
                    ? $"{ThinkingBudget / 1024}k thinking"
                    : $"{ThinkingBudget} thinking";

                string steps = $"up to {MaxIterations} steps";

                string extras = PlanFirst && VerifyPass ? " · plans & verifies"
                              : PlanFirst               ? " · plans first"
                              : VerifyPass              ? " · verifies answer"
                              : string.Empty;

                return $"{tokens} ({thinking}) · {steps}{extras} · temp {Temperature:F2}";
            }
        }
    }
}
