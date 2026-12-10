using System;
using System.Collections.Concurrent;

namespace HIDE.Services
{
    public enum ModelLoadState { Unknown, Working, Error }

    /// <summary>
    /// Tracks the outcome of the most recent load attempt for each model, keyed by
    /// <see cref="HIDE.AI.ModelManager.ModelMetadata.Id"/>. Populated by IDEWindow.AI.cs every time
    /// Assistant tries to load a model; read by the Settings → Models "Imported models" list so a model
    /// that fails (e.g. an unsupported GGUF architecture) is visibly flagged rather than silently
    /// sitting in the list looking identical to one that actually works.
    /// </summary>
    public static class ModelLoadStatusService
    {
        public sealed record Status(ModelLoadState State, string? Error);

        private static readonly ConcurrentDictionary<string, Status> _status = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Status Unknown = new(ModelLoadState.Unknown, null);

        /// <summary>Raised after any status changes, so an open Settings page can refresh without polling.</summary>
        public static event Action? Changed;

        public static void SetWorking(string modelId)
        {
            _status[modelId] = new Status(ModelLoadState.Working, null);
            Changed?.Invoke();
        }

        public static void SetError(string modelId, string error)
        {
            _status[modelId] = new Status(ModelLoadState.Error, error);
            Changed?.Invoke();
        }

        public static Status Get(string modelId) => _status.TryGetValue(modelId, out var s) ? s : Unknown;

        public static void Clear(string modelId)
        {
            if (_status.TryRemove(modelId, out _)) Changed?.Invoke();
        }
    }
}
