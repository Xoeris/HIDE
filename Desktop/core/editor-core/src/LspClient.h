// LspClient.h — Native C++ LSP 3.17 client for HIDEEditorCore
// Implements the JSON-RPC 2.0 transport layer + Language Server Protocol
// initialization handshake, textDocument synchronization, and diagnostics push.
//
// Threading model:
//   • All public methods are callable from any thread.
//   • The reader pump (stdout of the language server process) runs on a
//     dedicated reader thread (m_readerThread) spawned in Start().
//   • Diagnostics are dispatched via m_diagCallback on the reader thread.
//     Callers that need to marshal to a UI thread must do so in their callback.
//   • All shared state is protected by m_mutex (std::recursive_mutex to allow
//     reentrant calls from within callbacks).
//
// Ownership:
//   • LspClient owns the server process (RAII: killed in destructor).
//   • Caller owns the document URIs and text buffers passed in.
//
// Wire format: Content-Length + \r\n\r\n + JSON body (UTF-8), per LSP spec §4.
//
// Not implemented (out of scope for this pass):
//   • Full LSP workspace/configuration negotiation
//   • Server capabilities discovery beyond textDocumentSync + publishDiagnostics
//   • Completion, hover, etc. (those come in A-part follow-on pass)
//
#pragma once
#ifndef HIDE_LSP_CLIENT_H
#define HIDE_LSP_CLIENT_H

#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <atomic>
#include <condition_variable>
#include <functional>
#include <mutex>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>


namespace HIDEEditor {

// --- Diagnostic severity, matching LSP 3.17 §3.15.1 ---
enum class DiagnosticSeverity : int
{
    Error       = 1,
    Warning     = 2,
    Information = 3,
    Hint        = 4
};

// --- A single diagnostic item from publishDiagnostics ---
struct LspDiagnostic
{
    int         startLine;      // 0-based
    int         startCharacter; // 0-based UTF-16 code unit offset
    int         endLine;
    int         endCharacter;
    DiagnosticSeverity severity;
    std::wstring message;
    std::wstring source;        // e.g. L"clangd", L"pylsp"
    std::wstring code;          // optional diagnostic code
};

// --- Callback types ---

// Diagnostics notification. Called with the document URI and the full
// (replacement) list of diagnostics for that document. Called on the
// reader thread — marshal to UI thread if needed.
using DiagnosticsCallback = std::function<void(
    const std::wstring& uri,
    std::vector<LspDiagnostic> diagnostics)>;

// Generic notification sink for unknown/not-yet-handled LSP notifications.
// Receives the raw method name and parameters as a JSON string.
using RawNotificationCallback = std::function<void(
    const std::wstring& method,
    const std::string&  paramsJson)>;

// Response to a request previously issued by SendRequest.
// |requestId| is the value SendRequest returned.
// |method|    is the method that request was issued for, so a single sink can
//             demultiplex hover/definition/rename/... without its own bookkeeping.
// |resultJson| is the "result" member serialized, or "null" when absent.
// |errorJson|  is the "error" member serialized, or empty when the call succeeded.
// Called on the reader thread — marshal to a UI thread if needed.
using ResponseCallback = std::function<void(
    int                 requestId,
    const std::wstring& method,
    const std::string&  resultJson,
    const std::string&  errorJson)>;

// --- LSP session state ---
enum class LspState : int
{
    Stopped      = 0,   // Not started or fully shut down
    Initializing = 1,   // initialize request sent, response pending
    Ready        = 2,   // initialize + initialized done, normal operation
    ShuttingDown = 3    // shutdown request sent, exit pending
};

// --- LspClient ---
//
// Usage pattern (all on any thread):
//
//   LspClient client;
//   client.SetDiagnosticsCallback([](auto& uri, auto diags) { ... });
//   client.Start(L"clangd", L"--log=error");
//   client.OpenDocument(L"file:///c:/proj/main.cpp", L"cpp", 1, content);
//   // ... edit loop ...
//   client.ChangeDocument(L"file:///c:/proj/main.cpp", 2, newContent);
//   client.CloseDocument(L"file:///c:/proj/main.cpp");
//   client.Stop();
//
class LspClient final
{
public:
    LspClient();
    ~LspClient();

    // Not copyable or movable (owns OS handles).
    LspClient(const LspClient&)            = delete;
    LspClient& operator=(const LspClient&) = delete;
    LspClient(LspClient&&)                 = delete;
    LspClient& operator=(LspClient&&)      = delete;

    // --- Configuration (call before Start) ---

    void SetDiagnosticsCallback(DiagnosticsCallback cb);
    void SetRawNotificationCallback(RawNotificationCallback cb);

    // Sink for responses to SendRequest.  Safe to set after Start().
    void SetResponseCallback(ResponseCallback cb);

    // Root URI of the workspace (sent in initialize). If empty, a synthetic
    // single-file root is used. Must be a URI (file:///...).
    void SetRootUri(const std::wstring& rootUri);

    // Server-specific JSON sent as initializationOptions in initialize (UTF-8). Empty = omitted.
    void SetInitializationOptions(const std::string& json);

    // Complete environment for the server process: NAME=VALUE entries separated by '\n'. Empty = inherit ours.
    void SetEnvironment(const std::wstring& block);

    // --- Lifecycle ---

    // Spawn the language server at |serverPath| with |args|, send initialize,
    // and wait for the server to become Ready (or timeout after |timeoutMs|).
    // Returns true on success. Thread-safe: can only be called once.
    bool Start(const std::wstring& serverPath,
               const std::wstring& args,
               DWORD               timeoutMs = 8000);

    // Graceful shutdown: sends shutdown + exit. Blocks up to |timeoutMs|.
    void Stop(DWORD timeoutMs = 3000);

    LspState GetState() const noexcept;

    // The "capabilities" object from the initialize response, serialized.
    // Empty until the handshake completes.  Callers use this to avoid issuing
    // requests the server has not advertised support for.
    std::string GetServerCapabilities() const;

    // --- Document synchronization (textDocumentSync = Full, §3.25.9) ---

    // Notify the server a document was opened.
    // |uri| must be a fully-qualified file:// URI.
    // |languageId| e.g. L"cpp", L"python", L"java".
    // |version| starts at 1 and must increment monotonically per document.
    // |text| is the full document text (UTF-8).
    void OpenDocument(const std::wstring& uri,
                      const std::wstring& languageId,
                      int                 version,
                      const std::string&  text);

    // Send a full-document content change.
    void ChangeDocument(const std::wstring& uri,
                        int                 version,
                        const std::string&  newText);

    // Notify the server a document was closed.
    void CloseDocument(const std::wstring& uri);

    // --- Public cancellation ---

    // Cancel an in-progress request by its request ID.
    // Sends $/cancelRequest per LSP spec §3.14. Best-effort only.
    void CancelRequest(int requestId);

    // --- Low-level JSON-RPC ---

    // Send an arbitrary JSON-RPC request and return its request ID.
    int  SendRequest(const std::string& method, const std::string& paramsJson);

    // Send an arbitrary JSON-RPC notification (no response expected).
    void SendNotification(const std::string& method, const std::string& paramsJson);

private:
    // --- JSON-RPC framing ---
    void SendRaw(const std::string& jsonBody);

    // --- Reader pump ---
    void ReaderPump();
    void HandleMessage(const std::string& body);
    void HandlePublishDiagnostics(const std::string& body);

    // --- Helpers ---
    static std::string  WideToUtf8(const std::wstring& w);
    static std::wstring Utf8ToWide(const std::string& s);
    bool ReadExact(char* buf, DWORD count);
    bool ReadHeader(std::string& header);
    static int ParseContentLength(const std::string& header);
    int NextId() noexcept { return ++m_nextId; }

    // --- State ---
    mutable std::recursive_mutex m_mutex;
    std::mutex                   m_writeMutex;  // guards stdin pipe writes only

    std::atomic<LspState> m_state{ LspState::Stopped };
    std::atomic<int>      m_nextId{ 0 };

    // Server process handles
    HANDLE m_hProcess = INVALID_HANDLE_VALUE;
    HANDLE m_hStdin   = INVALID_HANDLE_VALUE;
    HANDLE m_hStdout  = INVALID_HANDLE_VALUE;

    // Reader thread
    std::thread m_readerThread;

    // Condition variable used by Start() to wait for Ready state
    std::condition_variable_any m_initCv;

    // Callbacks
    DiagnosticsCallback     m_diagCallback;
    RawNotificationCallback m_rawNotifCallback;
    ResponseCallback        m_responseCallback;

    // Workspace root
    std::wstring m_rootUri;
    std::string  m_initOptions;
    std::wstring m_environment;

    // Open document tracking
    std::unordered_map<std::wstring, int /*version*/> m_openDocs;

    // In-flight requests: request id -> method name.  Populated by SendRequest,
    // consumed (and erased) by HandleMessage when the matching response arrives.
    // Without this, responses could not be attributed to a method — which is why
    // every response except initialize used to be discarded.
    std::unordered_map<int, std::string> m_pendingRequests;

    // The id of the initialize request, so its response keeps its special
    // handshake handling rather than being dispatched to m_responseCallback.
    int m_initRequestId = -1;

    // Serialized "capabilities" from the initialize result.
    std::string m_serverCapabilities;

    // Set in Stop(), read by ReaderPump to exit gracefully
    std::atomic<bool> m_stopRequested{ false };
};

} // namespace HIDEEditor

#endif // HIDE_LSP_CLIENT_H

