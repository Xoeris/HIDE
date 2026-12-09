using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace HIDE.Lsp
{
    // ─────────────────────────────────────────────────────────────────────────
    // Diagnostics types exposed to the rest of the IDE
    // ─────────────────────────────────────────────────────────────────────────

    public enum LspDiagnosticSeverity
    {
        Error       = 1,
        Warning     = 2,
        Information = 3,
        Hint        = 4
    }

    public sealed class LspDiagnostic
    {
        public int                    StartLine      { get; }
        public int                    StartCharacter { get; }
        public int                    EndLine        { get; }
        public int                    EndCharacter   { get; }
        public LspDiagnosticSeverity  Severity       { get; }
        public string                 Message        { get; }
        public string                 Source         { get; }
        public string?                Code           { get; }

        public LspDiagnostic(int sl, int sc, int el, int ec,
            LspDiagnosticSeverity sev, string msg, string src, string? code)
        {
            StartLine = sl; StartCharacter = sc;
            EndLine   = el; EndCharacter   = ec;
            Severity  = sev;
            Message   = msg;
            Source    = src;
            Code      = code;
        }
    }

    // Fired on the WPF dispatcher thread (marshaled from the LSP reader thread).
    public sealed class LspDiagnosticsEventArgs : EventArgs
    {
        public string              DocumentUri  { get; }
        public IReadOnlyList<LspDiagnostic> Diagnostics { get; }

        public LspDiagnosticsEventArgs(string uri, IReadOnlyList<LspDiagnostic> diags)
        {
            DocumentUri = uri;
            Diagnostics = diags;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Native P/Invoke declarations
    //
    // These mirror the Lsp_* functions declared in EditorApi.h.
    // DllImport is used (not C++/CLI) so we stay in pure C# territory.
    // ─────────────────────────────────────────────────────────────────────────
    internal static class NativeLsp
    {
        private const string Dll = "HIDEEditorLsp.dll";   // the LSP client is its own native DLL (core/editor-core/HIDEEditorLsp.vcxproj)

        // Diagnostics callback delegate — must not be collected while the
        // native LspHandle is live (see LspClientSession.KeepAliveDelegate).
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void LspDiagnosticsCallback(
            [MarshalAs(UnmanagedType.LPWStr)] string   uri,
            IntPtr                                      items,    // LspDiagnosticItem*
            int                                         itemCount,
            IntPtr                                      userData);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr Lsp_Create(
            [MarshalAs(UnmanagedType.LPWStr)] string? rootUri);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Lsp_SetInitializationOptions(
            IntPtr h, [MarshalAs(UnmanagedType.LPUTF8Str)] string? jsonUtf8);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Lsp_SetEnvironment(
            IntPtr h, [MarshalAs(UnmanagedType.LPWStr)] string? block);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Lsp_Start(
            IntPtr h,
            [MarshalAs(UnmanagedType.LPWStr)] string serverPath,
            [MarshalAs(UnmanagedType.LPWStr)] string? args,
            uint timeoutMs);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Lsp_Stop(IntPtr h, uint timeoutMs);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Lsp_Destroy(IntPtr h);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Lsp_GetState(IntPtr h);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Lsp_SetDiagnosticsCallback(
            IntPtr h,
            [MarshalAs(UnmanagedType.FunctionPtr)] LspDiagnosticsCallback? cb,
            IntPtr userData);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Lsp_OpenDocument(
            IntPtr h,
            [MarshalAs(UnmanagedType.LPWStr)] string uri,
            [MarshalAs(UnmanagedType.LPWStr)] string languageId,
            int    version,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string textUtf8);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Lsp_ChangeDocument(
            IntPtr h,
            [MarshalAs(UnmanagedType.LPWStr)] string uri,
            int    version,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string newTextUtf8);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Lsp_CloseDocument(
            IntPtr h,
            [MarshalAs(UnmanagedType.LPWStr)] string uri);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Lsp_CancelRequest(IntPtr h, int requestId);

        // Response callback delegate — like the diagnostics one, this must not be
        // collected while registered natively (see LspClientSession's keep-alive
        // field).  errorJson is null when the request succeeded.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void LspResponseCallback(
            int                                        requestId,
            [MarshalAs(UnmanagedType.LPWStr)] string   method,
            IntPtr                                     resultJsonUtf8,
            IntPtr                                     errorJsonUtf8,
            IntPtr                                     userData);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Lsp_SetResponseCallback(
            IntPtr h,
            [MarshalAs(UnmanagedType.FunctionPtr)] LspResponseCallback? cb,
            IntPtr userData);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Lsp_SendRequest(
            IntPtr h,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string method,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? paramsJsonUtf8);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Lsp_GetServerCapabilities(
            IntPtr h, byte[]? buffer, int bufLen);

        // Layout of the LspDiagnosticItem C struct (must match EditorApi.h exactly)
        [StructLayout(LayoutKind.Sequential)]
        internal struct NativeDiagItem
        {
            public int    startLine;
            public int    startCharacter;
            public int    endLine;
            public int    endCharacter;
            public int    severity;       // LspDiagnosticSeverity
            public IntPtr message;        // wchar_t* (UTF-16, null-terminated)
            public IntPtr source;         // wchar_t*
            public IntPtr code;           // wchar_t* or null
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // LspClientSession
    //
    // Owns a single native LspHandle.  One session per (language server
    // process type), shared across all documents of that language.
    // ─────────────────────────────────────────────────────────────────────────
    internal sealed class LspClientSession : IDisposable
    {
        public string LanguageId { get; }

        private IntPtr _handle = IntPtr.Zero;

        // Pinned delegate reference — MUST be kept alive by this field.
        // If the GC collects the delegate while the native callback is still
        // registered, the process will crash on the next diagnostics push.
        private readonly NativeLsp.LspDiagnosticsCallback _keepAliveDelegate;

        // Same contract as _keepAliveDelegate, for the response sink.
        private readonly NativeLsp.LspResponseCallback _keepAliveResponseDelegate;

        // Action invoked on the native reader thread with the raw diagnostics
        // before marshaling to the UI thread.
        private readonly Action<string, List<LspDiagnostic>> _onDiagnostics;

        // Invoked on the native reader thread with (requestId, method, result, error).
        private readonly Action<int, string, string, string?> _onResponse;

        internal LspClientSession(string languageId,
            Action<string, List<LspDiagnostic>> onDiagnostics,
            Action<int, string, string, string?> onResponse)
        {
            LanguageId     = languageId;
            _onDiagnostics = onDiagnostics;
            _onResponse    = onResponse;

            // Store delegates as fields so GC roots are maintained
            _keepAliveDelegate         = NativeDiagnosticsCallback;
            _keepAliveResponseDelegate = NativeResponseCallback;
        }

        // Start the language server.  Returns true on success.
        internal bool Start(LspServerConfig config, string? rootUri, uint timeoutMs = 8000)
        {
            if (_handle != IntPtr.Zero) return false; // already started

            _handle = NativeLsp.Lsp_Create(rootUri);
            if (_handle == IntPtr.Zero) return false;

            NativeLsp.Lsp_SetDiagnosticsCallback(_handle, _keepAliveDelegate, IntPtr.Zero);
            NativeLsp.Lsp_SetResponseCallback(_handle, _keepAliveResponseDelegate, IntPtr.Zero);

            if (!string.IsNullOrEmpty(config.InitializationOptions))
                NativeLsp.Lsp_SetInitializationOptions(_handle, config.InitializationOptions);
            if (config.Environment != null || config.PathPrepend != null)
                NativeLsp.Lsp_SetEnvironment(_handle, EnvironmentBlock(config));

            int ok = NativeLsp.Lsp_Start(_handle, config.ServerPath, config.Args, timeoutMs);
            if (ok == 0)
            {
                NativeLsp.Lsp_Destroy(_handle);
                _handle = IntPtr.Zero;
                return false;
            }
            return true;
        }

        /// <summary>Our environment plus the server's own variables, as '\n'-separated NAME=VALUE entries.</summary>
        private static string EnvironmentBlock(LspServerConfig config)
        {
            var vars = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry e in System.Environment.GetEnvironmentVariables())
                vars[(string)e.Key] = (string?)e.Value ?? "";
            if (config.Environment != null)
                foreach (var (name, value) in config.Environment) vars[name] = value;
            if (config.PathPrepend is { Count: > 0 } dirs)
                vars["PATH"] = string.Join(System.IO.Path.PathSeparator, dirs) + System.IO.Path.PathSeparator + (vars.TryGetValue("PATH", out var p) ? p : "");
            return string.Join("\n", vars.Where(v => !v.Key.StartsWith('=')).Select(v => v.Key + "=" + v.Value));
        }

        internal bool IsReady => _handle != IntPtr.Zero && NativeLsp.Lsp_GetState(_handle) == 2;

        internal void OpenDocument(string uri, string languageId, int version, string text)
        {
            if (_handle == IntPtr.Zero) return;
            NativeLsp.Lsp_OpenDocument(_handle, uri, languageId, version, text);
        }

        internal void ChangeDocument(string uri, int version, string newText)
        {
            if (_handle == IntPtr.Zero) return;
            NativeLsp.Lsp_ChangeDocument(_handle, uri, version, newText);
        }

        internal void CloseDocument(string uri)
        {
            if (_handle == IntPtr.Zero) return;
            NativeLsp.Lsp_CloseDocument(_handle, uri);
        }

        internal void CancelRequest(int requestId)
        {
            if (_handle == IntPtr.Zero) return;
            NativeLsp.Lsp_CancelRequest(_handle, requestId);
        }

        /// Issue an LSP request.  Returns the request id, or -1 when it could not
        /// be sent (server not ready, malformed params, broken pipe).
        internal int SendRequest(string method, string paramsJson)
        {
            if (_handle == IntPtr.Zero) return -1;
            return NativeLsp.Lsp_SendRequest(_handle, method, paramsJson);
        }

        /// The server's advertised capabilities as raw JSON, or "" before the
        /// handshake completes.
        internal string GetServerCapabilities()
        {
            if (_handle == IntPtr.Zero) return "";

            int needed = NativeLsp.Lsp_GetServerCapabilities(_handle, null, 0);
            if (needed <= 0) return "";

            var buffer = new byte[needed + 1];
            int written = NativeLsp.Lsp_GetServerCapabilities(_handle, buffer, buffer.Length);
            if (written <= 0) return "";

            int length = Math.Min(written, needed);
            return System.Text.Encoding.UTF8.GetString(buffer, 0, length);
        }

        // Native callback — called on the native reader thread.
        private void NativeResponseCallback(
            int    requestId,
            string method,
            IntPtr resultJsonUtf8,
            IntPtr errorJsonUtf8,
            IntPtr userData)
        {
            string result = resultJsonUtf8 != IntPtr.Zero
                ? Marshal.PtrToStringUTF8(resultJsonUtf8) ?? "null"
                : "null";
            string? error = errorJsonUtf8 != IntPtr.Zero
                ? Marshal.PtrToStringUTF8(errorJsonUtf8)
                : null;

            _onResponse(requestId, method, result, error);
        }

        // Native callback — called on the native reader thread.
        // Marshal items to managed, then hand off to _onDiagnostics.
        private void NativeDiagnosticsCallback(
            string uri,
            IntPtr items,
            int    itemCount,
            IntPtr userData)
        {
            var diags = new List<LspDiagnostic>(itemCount);
            int stride = Marshal.SizeOf<NativeLsp.NativeDiagItem>();
            for (int i = 0; i < itemCount; i++)
            {
                var raw = Marshal.PtrToStructure<NativeLsp.NativeDiagItem>(
                    items + i * stride);
                diags.Add(new LspDiagnostic(
                    raw.startLine,
                    raw.startCharacter,
                    raw.endLine,
                    raw.endCharacter,
                    (LspDiagnosticSeverity)raw.severity,
                    raw.message != IntPtr.Zero
                        ? Marshal.PtrToStringUni(raw.message) ?? ""
                        : "",
                    raw.source != IntPtr.Zero
                        ? Marshal.PtrToStringUni(raw.source) ?? ""
                        : "",
                    raw.code != IntPtr.Zero
                        ? Marshal.PtrToStringUni(raw.code)
                        : null));
            }
            _onDiagnostics(uri, diags);
        }

        public void Dispose()
        {
            if (_handle == IntPtr.Zero) return;
            NativeLsp.Lsp_Stop(_handle, 2000);
            NativeLsp.Lsp_Destroy(_handle);
            _handle = IntPtr.Zero;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // LspClientManager
    //
    // Singleton (per-window in future, global for now) that manages a pool of
    // LspClientSession instances — one per active language server.
    //
    // Responsibilities:
    //   • Resolve the right language server for a given file.
    //   • Lazily start a session when the first document of a given language
    //     is opened.
    //   • Marshal diagnostics from the native reader thread to the WPF
    //     dispatcher thread and raise DiagnosticsReceived.
    //   • Keep track of document open/close state to avoid duplicate opens.
    //   • Clean up all sessions on Dispose (called on IDE shutdown).
    // ─────────────────────────────────────────────────────────────────────────
    public sealed class LspClientManager : IDisposable
    {
        // Raised on the WPF dispatcher thread whenever diagnostics arrive.
        public event EventHandler<LspDiagnosticsEventArgs>? DiagnosticsReceived;

        private readonly LspServerRegistry _registry;
        private readonly string?           _rootUri;

        // Active sessions, keyed by languageId.
        private readonly Dictionary<string, LspClientSession> _sessions = new();
        private readonly object _sessionLock = new();

        // Document tracking: uri → (languageId, version)
        private readonly Dictionary<string, (string LangId, int Version)> _openDocs = new();
        private readonly object _docLock = new();

        private bool _disposed;

        /// <summary>Human-readable server lifecycle messages (found / starting / failed); raised on the calling thread.</summary>
        public event Action<string>? Log;
        private readonly HashSet<string> _reportedMissing = new(StringComparer.OrdinalIgnoreCase);

        public LspClientManager(
            LspServerRegistry? registry = null,
            string? rootUri = null)
        {
            _registry   = registry   ?? LspServerRegistry.Instance;
            _rootUri    = rootUri;
        }

        // ── Document lifecycle ────────────────────────────────────────────────

        /// Open a document.  languageId must be an LSP language ID string
        /// (e.g. "cpp", "python").  version starts at 1.
        public void OpenDocument(string uri, string languageId, int version, string text)
        {
            if (_disposed) return;

            var session = GetOrCreateSession(languageId);
            if (session == null) return; // no server for this language

            lock (_docLock) { _openDocs[uri] = (languageId, version); }
            session.OpenDocument(uri, languageId, version, text);
        }

        /// Send a full-content document change.
        public void ChangeDocument(string uri, int version, string newText)
        {
            if (_disposed) return;

            string? langId;
            lock (_docLock)
            {
                if (!_openDocs.TryGetValue(uri, out var info)) return;
                langId = info.LangId;
                _openDocs[uri] = (info.LangId, version);
            }

            LspClientSession? session;
            lock (_sessionLock) { _sessions.TryGetValue(langId, out session); }
            session?.ChangeDocument(uri, version, newText);
        }

        /// Notify the server a document was closed.
        public void CloseDocument(string uri)
        {
            if (_disposed) return;

            string? langId;
            lock (_docLock)
            {
                if (!_openDocs.TryGetValue(uri, out var info)) return;
                langId = info.LangId;
                _openDocs.Remove(uri);
            }

            LspClientSession? session;
            lock (_sessionLock) { _sessions.TryGetValue(langId, out session); }
            session?.CloseDocument(uri);
        }

        // ── Cancellation ──────────────────────────────────────────────────────

        public void CancelRequest(string languageId, int requestId)
        {
            if (_disposed) return;
            LspClientSession? session;
            lock (_sessionLock) { _sessions.TryGetValue(languageId, out session); }
            session?.CancelRequest(requestId);
        }

        // ── Requests ──────────────────────────────────────────────────────────

        /// Thrown when the server answers a request with a JSON-RPC error.
        public sealed class LspRequestException : Exception
        {
            public int    Code   { get; }
            public string Method { get; }

            public LspRequestException(string method, int code, string message)
                : base(message)
            {
                Method = method;
                Code   = code;
            }
        }

        private sealed class PendingRequest
        {
            public TaskCompletionSource<JsonNode?> Completion { get; init; } = null!;
            public string                          Method     { get; init; } = "";
            public CancellationTokenRegistration   Registration;
        }

        // Keyed by (languageId, requestId): ids are per server process, so two
        // languages can legitimately have the same id in flight.
        private readonly Dictionary<(string LangId, int Id), PendingRequest> _pending = new();
        private readonly object _pendingLock = new();

        /// How long to wait for a response before giving up.  A language server that
        /// never answers must not strand the caller's await for the session's life.
        public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Send an LSP request for the given language and await its result.
        /// Returns the "result" member as a JsonNode (null when the server answered
        /// null), or null when the request could not be sent at all.
        /// Throws <see cref="LspRequestException"/> if the server returned an error,
        /// and <see cref="OperationCanceledException"/> on cancellation or timeout.
        /// </summary>
        public async Task<JsonNode?> SendRequestAsync(
            string            languageId,
            string            method,
            JsonObject?       parameters,
            CancellationToken cancellationToken = default)
        {
            if (_disposed) return null;

            LspClientSession? session;
            lock (_sessionLock) { _sessions.TryGetValue(languageId, out session); }
            if (session == null || !session.IsReady) return null;

            // RunContinuationsAsynchronously matters here: the completion runs on the
            // native reader thread (or on whichever thread called Dispose), and an
            // inline continuation there would execute caller code on a thread that
            // must keep pumping messages.
            var completion = new TaskCompletionSource<JsonNode?>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            string paramsJson = parameters?.ToJsonString() ?? "{}";
            int requestId = session.SendRequest(method, paramsJson);
            if (requestId < 0) return null;

            var key = (languageId, requestId);
            var pending = new PendingRequest { Completion = completion, Method = method };
            lock (_pendingLock) { _pending[key] = pending; }

            using var timeout = new CancellationTokenSource(RequestTimeout);
            using var linked  = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, timeout.Token);

            // Tell the server to stop working on it, then fail the await.
            pending.Registration = linked.Token.Register(() =>
            {
                if (TryTakePending(key) == null) return; // already answered
                session.CancelRequest(requestId);
                completion.TrySetCanceled(linked.Token);
            });

            try
            {
                return await completion.Task.ConfigureAwait(false);
            }
            finally
            {
                TryTakePending(key);
                pending.Registration.Dispose();
            }
        }

        private PendingRequest? TryTakePending((string LangId, int Id) key)
        {
            lock (_pendingLock)
            {
                if (!_pending.TryGetValue(key, out var pending)) return null;
                _pending.Remove(key);
                return pending;
            }
        }

        // Called on the native reader thread (or on the disposing thread, when Stop
        // drains requests the server will never answer).
        private void OnNativeResponse(
            string languageId, int requestId, string method, string resultJson, string? errorJson)
        {
            var pending = TryTakePending((languageId, requestId));
            if (pending == null) return; // cancelled, timed out, or a duplicate reply

            if (!string.IsNullOrEmpty(errorJson))
            {
                int    code    = 0;
                string message = "Language server returned an error";
                try
                {
                    if (JsonNode.Parse(errorJson!) is JsonObject err)
                    {
                        code    = LspPosition.IntOf(err["code"]);
                        message = LspLocation.StringOf(err["message"]) ?? message;
                    }
                }
                catch { }
                pending.Completion.TrySetException(
                    new LspRequestException(method, code, message));
                return;
            }

            try
            {
                JsonNode? result = string.IsNullOrEmpty(resultJson) || resultJson == "null"
                    ? null
                    : JsonNode.Parse(resultJson);
                pending.Completion.TrySetResult(result);
            }
            catch (Exception ex)
            {
                pending.Completion.TrySetException(ex);
            }
        }

        /// The server's advertised capabilities for a language, or null when no
        /// session is running.  Used to skip requests a server would only refuse.
        public JsonObject? GetServerCapabilities(string languageId)
        {
            LspClientSession? session;
            lock (_sessionLock) { _sessions.TryGetValue(languageId, out session); }
            if (session == null) return null;

            string json = session.GetServerCapabilities();
            if (string.IsNullOrEmpty(json)) return null;
            try { return JsonNode.Parse(json) as JsonObject; }
            catch { return null; }
        }

        /// Whether the server advertised the capability named by <paramref name="provider"/>
        /// (for example "hoverProvider" or "renameProvider").  Defaults to true when
        /// capabilities are unknown, so a server that reports nothing is still tried.
        public bool SupportsCapability(string languageId, string provider)
        {
            var caps = GetServerCapabilities(languageId);
            if (caps == null) return true;
            if (!caps.TryGetPropertyValue(provider, out var node) || node == null) return false;

            // A provider is advertised either as `true` or as an options object.
            if (node is JsonValue value && value.TryGetValue<bool>(out bool enabled)) return enabled;
            return true;
        }

        /// Start a session for this language if one is not running yet, so a feature
        /// request does not silently no-op on a file whose server has not spun up.
        public bool EnsureSession(string languageId)
        {
            if (_disposed) return false;
            return GetOrCreateSession(languageId) != null;
        }

        // ── Internals ─────────────────────────────────────────────────────────

        private LspClientSession? GetOrCreateSession(string languageId)
        {
            lock (_sessionLock)
            {
                if (_sessions.TryGetValue(languageId, out var existing))
                    return existing.IsReady ? existing : null;

                var config = _registry.Resolve(languageId);
                if (config == null)
                {
                    if (_reportedMissing.Add(languageId))
                        Log?.Invoke($"No language server found for '{languageId}'. {LspServerRegistry.InstallHint(languageId)}");
                    return null;
                }
                config = WithWorkspaceData(config);
                Log?.Invoke($"Starting {languageId} server: {config.ServerPath}");

                // The response handler closes over languageId because request ids
                // are allocated per server process, so the same number can be in
                // flight for two different languages at once.
                var session = new LspClientSession(
                    languageId,
                    OnNativeDiagnostics,
                    (id, method, result, error) =>
                        OnNativeResponse(languageId, id, method, result, error));

                bool ok = session.Start(config, _rootUri, config.StartupTimeoutMs);
                if (!ok)
                {
                    Log?.Invoke($"The {languageId} server failed to start or did not finish initializing in time.");
                    session.Dispose();
                    return null;
                }
                Log?.Invoke($"The {languageId} server is ready.");

                _sessions[languageId] = session;
                return session;
            }
        }

        /// Replaces "${workspaceData}" in a server's arguments with a writable folder for this language and workspace
        /// (jdtls keeps its index there). Kept per workspace so two projects never share an index.
        private LspServerConfig WithWorkspaceData(LspServerConfig config)
        {
            if (!config.Args.Contains("${workspaceData}")) return config;
            string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(_rootUri ?? "no-workspace")))[..16];
            string dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "HIDE", "lsp-data", config.LanguageId, key);
            System.IO.Directory.CreateDirectory(dir);
            return new LspServerConfig(config.LanguageId, config.ServerPath,
                config.Args.Replace("${workspaceData}", "\"" + dir + "\""), config.InitializationOptions, config.StartupTimeoutMs,
                config.Environment, config.PathPrepend);
        }

        // Called on the native reader thread — marshal to WPF dispatcher.
        private void OnNativeDiagnostics(string uri, List<LspDiagnostic> diags)
        {
            var args = new LspDiagnosticsEventArgs(uri, diags);
            // BeginInvoke (fire-and-forget) avoids deadlocks if native reader
            // blocks waiting for the dispatcher.
            Dispatcher.UIThread.Post(() => DiagnosticsReceived?.Invoke(this, args), DispatcherPriority.DataBind);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            // Disposing a session stops its server, which drains that server's
            // in-flight requests through OnNativeResponse with an error.
            lock (_sessionLock)
            {
                foreach (var s in _sessions.Values) s.Dispose();
                _sessions.Clear();
            }

            // Anything the drain did not reach (a session that never started, or a
            // reply lost to a broken pipe) is cancelled here so no await is stranded.
            List<PendingRequest> stranded;
            lock (_pendingLock)
            {
                stranded = new List<PendingRequest>(_pending.Values);
                _pending.Clear();
            }
            foreach (var pending in stranded) pending.Completion.TrySetCanceled();
        }
    }
}
