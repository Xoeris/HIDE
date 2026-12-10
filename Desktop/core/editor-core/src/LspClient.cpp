// LspClient.cpp — Implementation of the native LSP 3.17 client.
// See LspClient.h for interface documentation and threading model.
//
// JSON-RPC wire format (LSP §4):
//   Content-Length: <N>\r\n
//   \r\n
//   <N bytes of UTF-8 njson body>
//
// Server process model (Win32):
//   • CreateProcess with STARTF_USESTDHANDLES.
//   • Stdin  = write end of a Win32 anonymous pipe (m_hStdin).
//   • Stdout = read end of a Win32 anonymous pipe (m_hStdout).
//   • Stderr = inherited (let the server log to our stderr; harmless).
//   • Inheritable handles created with SECURITY_ATTRIBUTES.bInheritHandle = TRUE,
//     then the parent ends are marked non-inheritable via SetHandleInformation.
//

#include <cstdio>
#include "LspClient.h"

// Include via wrapper to suppress nlohmann's ABI-versioned inline namespace
// (avoids MSVC C2872 in the UDL operator section of json.hpp)
#include "nlohmann_json.h"
using njson = nlohmann::json;



#include <cassert>
#include <sstream>
#include <stdexcept>
#include <string_view>

namespace HIDEEditor {

// ─────────────────────────────────────────────────────────────────────────────
// Construction / destruction
// ─────────────────────────────────────────────────────────────────────────────

LspClient::LspClient()  = default;

LspClient::~LspClient()
{
    // Unconditional cleanup: Stop() is safe to call even if never started.
    Stop(1000);
}

// ─────────────────────────────────────────────────────────────────────────────
// Configuration (pre-Start)
// ─────────────────────────────────────────────────────────────────────────────

void LspClient::SetDiagnosticsCallback(DiagnosticsCallback cb)
{
    std::lock_guard lk(m_mutex);
    m_diagCallback = std::move(cb);
}

void LspClient::SetRawNotificationCallback(RawNotificationCallback cb)
{
    std::lock_guard lk(m_mutex);
    m_rawNotifCallback = std::move(cb);
}

void LspClient::SetResponseCallback(ResponseCallback cb)
{
    std::lock_guard lk(m_mutex);
    m_responseCallback = std::move(cb);
}

std::string LspClient::GetServerCapabilities() const
{
    std::lock_guard lk(m_mutex);
    return m_serverCapabilities;
}

void LspClient::SetRootUri(const std::wstring& rootUri)
{
    std::lock_guard lk(m_mutex);
    m_rootUri = rootUri;
}

void LspClient::SetInitializationOptions(const std::string& json)
{
    std::lock_guard lk(m_mutex);
    m_initOptions = json;
}

void LspClient::SetEnvironment(const std::wstring& block)
{
    std::lock_guard lk(m_mutex);
    m_environment = block;
}

// Appends to %TEMP%\HIDE-lsp.log, so a server that refuses to start leaves a trace.
static void LogLspProblem(const char* what, const std::string& detail)
{
    wchar_t dir[MAX_PATH]{};
    if (!GetTempPathW(MAX_PATH, dir)) return;
    std::wstring path = std::wstring(dir) + L"HIDE-lsp.log";
    FILE* f = nullptr;
    if (_wfopen_s(&f, path.c_str(), L"a") != 0 || !f) return;
    SYSTEMTIME t; GetLocalTime(&t);
    fprintf(f, "%02d:%02d:%02d.%03d [LspClient] %s: %s\n", t.wHour, t.wMinute, t.wSecond, t.wMilliseconds, what, detail.c_str());
    fclose(f);
}

// ─────────────────────────────────────────────────────────────────────────────
// Lifecycle
// ─────────────────────────────────────────────────────────────────────────────

bool LspClient::Start(const std::wstring& serverPath,
                      const std::wstring& args,
                      DWORD               timeoutMs)
{
    // Guard: only one Start() per lifetime.
    {
        std::lock_guard lk(m_mutex);
        if (m_state != LspState::Stopped)
            return false;
        m_state = LspState::Initializing;
        m_stopRequested = false;
    }

    // ── Create anonymous pipes for stdin/stdout ──────────────────────────────
    SECURITY_ATTRIBUTES sa{};
    sa.nLength        = sizeof(sa);
    sa.bInheritHandle = TRUE;  // child inherits these ends

    HANDLE hChildStdinR  = INVALID_HANDLE_VALUE;
    HANDLE hChildStdoutW = INVALID_HANDLE_VALUE;
    HANDLE hParentStdinW = INVALID_HANDLE_VALUE;  // -> m_hStdin
    HANDLE hParentStdoutR= INVALID_HANDLE_VALUE;  // -> m_hStdout

    if (!CreatePipe(&hChildStdinR,  &hParentStdinW,  &sa, 0) ||
        !CreatePipe(&hParentStdoutR, &hChildStdoutW, &sa, 0))
    {
        m_state = LspState::Stopped;
        return false;
    }

    // Make the parent-side handles non-inheritable so the child doesn't get
    // extra copies of its own pipes (a classic Win32 gotcha that causes hangs).
    SetHandleInformation(hParentStdinW,  HANDLE_FLAG_INHERIT, 0);
    SetHandleInformation(hParentStdoutR, HANDLE_FLAG_INHERIT, 0);

    // ── Launch the language server process ───────────────────────────────────
    STARTUPINFOW si{};
    si.cb          = sizeof(si);
    si.dwFlags     = STARTF_USESTDHANDLES;
    si.hStdInput   = hChildStdinR;
    si.hStdOutput  = hChildStdoutW;
    si.hStdError   = GetStdHandle(STD_ERROR_HANDLE); // pass through our stderr

    // Quoted so a server under e.g. "C:\Program Files\LLVM\bin" is not split at the first space.
    std::wstring cmdLine = L"\"" + serverPath + L"\"";
    if (!args.empty()) { cmdLine += L' '; cmdLine += args; }
    // CreateProcess modifies the lpCommandLine buffer — must be writable
    std::vector<wchar_t> cmdBuf(cmdLine.begin(), cmdLine.end());
    cmdBuf.push_back(L'\0');

    // Environment block: NAME=VALUE\0...\0\0 (the caller passes '\n'-separated entries).
    std::vector<wchar_t> envBuf;
    if (!m_environment.empty())
    {
        for (wchar_t c : m_environment) envBuf.push_back(c == L'\n' ? L'\0' : c);
        envBuf.push_back(L'\0');
        envBuf.push_back(L'\0');
    }

    PROCESS_INFORMATION pi{};
    bool launched = CreateProcessW(
        nullptr,
        cmdBuf.data(),
        nullptr, nullptr,
        TRUE,            // bInheritHandles — child inherits hChildStdinR/W
        CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT,
        envBuf.empty() ? nullptr : envBuf.data(), nullptr,
        &si, &pi) != 0;

    // Parent-side: close child-facing ends (child has its own copies now)
    CloseHandle(hChildStdinR);
    CloseHandle(hChildStdoutW);

    if (!launched)
    {
        CloseHandle(hParentStdinW);
        CloseHandle(hParentStdoutR);
        m_state = LspState::Stopped;
        return false;
    }

    // We only need the process handle; close the thread handle immediately.
    CloseHandle(pi.hThread);

    {
        std::lock_guard lk(m_mutex);
        m_hProcess = pi.hProcess;
        m_hStdin   = hParentStdinW;
        m_hStdout  = hParentStdoutR;
    }

    // ── Start reader thread ──────────────────────────────────────────────────
    m_readerThread = std::thread([this] { ReaderPump(); });

    // ── Send initialize request ──────────────────────────────────────────────
    int initId = NextId();
    {
        // Remembered so HandleMessage can tell the handshake response apart from
        // an ordinary feature response.
        std::lock_guard lk(m_mutex);
        m_initRequestId = initId;
    }
    std::vector<std::string> folderUris;
    {
        std::wstring all = m_rootUri;
        size_t start = 0;
        while (start <= all.size()) {
            size_t bar = all.find(L'|', start);
            std::wstring one = all.substr(start, bar == std::wstring::npos ? std::wstring::npos : bar - start);
            if (!one.empty()) folderUris.push_back(WideToUtf8(one));
            if (bar == std::wstring::npos) break;
            start = bar + 1;
        }
    }
    std::string rootUri = folderUris.empty() ? "file:///unknown" : folderUris.front();

    // Client capabilities.  Servers gate features on what is declared here, so a
    // request for a feature we never advertised is legitimately refused — which is
    // why this list has to grow alongside the request methods we actually issue.
    njson initParams = {
        { "processId", static_cast<int>(GetCurrentProcessId()) },
        { "clientInfo", { { "name", "HIDE" }, { "version", "1.0" } } },
        { "rootUri", rootUri },
        { "capabilities", {
            { "textDocument", {
                { "synchronization", {
                    { "dynamicRegistration", false },
                    { "didSave", false }
                }},
                { "publishDiagnostics", {
                    { "relatedInformation", false }
                }},
                { "hover", {
                    { "dynamicRegistration", false },
                    // Accept both so servers are free to send the richer form.
                    { "contentFormat", njson::array({ "markdown", "plaintext" }) }
                }},
                { "definition",     { { "dynamicRegistration", false }, { "linkSupport", false } } },
                { "declaration",    { { "dynamicRegistration", false }, { "linkSupport", false } } },
                { "typeDefinition", { { "dynamicRegistration", false }, { "linkSupport", false } } },
                { "implementation", { { "dynamicRegistration", false }, { "linkSupport", false } } },
                { "references",     { { "dynamicRegistration", false } } },
                { "documentSymbol", {
                    { "dynamicRegistration", false },
                    { "hierarchicalDocumentSymbolSupport", true }
                }},
                { "formatting",      { { "dynamicRegistration", false } } },
                { "rangeFormatting", { { "dynamicRegistration", false } } },
                { "rename", {
                    { "dynamicRegistration", false },
                    { "prepareSupport", false }
                }},
                { "codeAction", {
                    { "dynamicRegistration", false },
                    { "codeActionLiteralSupport", {
                        { "codeActionKind", {
                            { "valueSet", njson::array({
                                "quickfix", "refactor", "refactor.extract",
                                "refactor.inline", "refactor.rewrite",
                                "source", "source.organizeImports"
                            })}
                        }}
                    }}
                }},
                { "completion", {
                    { "dynamicRegistration", false },
                    { "contextSupport", true },
                    { "completionItem", {
                        { "snippetSupport", false },
                        { "documentationFormat", njson::array({ "markdown", "plaintext" }) },
                        { "insertReplaceSupport", false },
                        { "resolveSupport", { { "properties", njson::array({ "documentation", "detail" }) } } }
                    }}
                }},
                { "signatureHelp", {
                    { "dynamicRegistration", false },
                    { "signatureInformation", {
                        { "documentationFormat", njson::array({ "markdown", "plaintext" }) },
                        { "parameterInformation", { { "labelOffsetSupport", true } } }
                    }}
                }}
            }},
            { "workspace", {
                { "didChangeWatchedFiles", { { "dynamicRegistration", false } } },
                { "symbol", {
                    { "dynamicRegistration", false }
                }},
                { "applyEdit", false },
                { "workspaceEdit", {
                    { "documentChanges", false }
                }},
                { "workspaceFolders", true }
            }}
        }},
        { "trace", "off" }
    };
    // A multi-root workspace tells the server about every folder; a single folder keeps the plain rootUri handshake.
    if (folderUris.size() > 1) {
        njson folders = njson::array();
        for (const auto& u : folderUris) {
            std::string name = u;
            size_t slash = name.find_last_of('/');
            if (slash != std::string::npos && slash + 1 < name.size()) name = name.substr(slash + 1);
            folders.push_back({ { "uri", u }, { "name", name } });
        }
        initParams["workspaceFolders"] = folders;
    }

    if (!m_initOptions.empty())
    {
        try { initParams["initializationOptions"] = njson::parse(m_initOptions); }
        catch (...) { LogLspProblem("ignored malformed initializationOptions", m_initOptions); }
    }

    njson rpc = {
        { "jsonrpc", "2.0" },
        { "id",      initId },
        { "method",  "initialize" },
        { "params",  initParams }
    };
    SendRaw(rpc.dump());

    // ── Wait for Ready state ─────────────────────────────────────────────────
    {
        std::unique_lock lk(m_mutex);
        bool ready = m_initCv.wait_for(lk,
            std::chrono::milliseconds(timeoutMs),
            [this] { return m_state == LspState::Ready || m_state == LspState::Stopped; });

        return ready && (m_state == LspState::Ready);
    }
}

void LspClient::Stop(DWORD timeoutMs)
{
    // Cleanup must run even when the state is already Stopped: the reader thread sets
    // Stopped itself (server exited, or initialize failed), and skipping the join here
    // would leave m_readerThread joinable -> std::terminate when the client is destroyed.
    bool serverRunning;
    {
        std::lock_guard lk(m_mutex);
        if (m_state == LspState::ShuttingDown)
            return;
        serverRunning = m_state == LspState::Ready || m_state == LspState::Initializing;
        m_state = LspState::ShuttingDown;
        m_stopRequested = true;
    }

    // Send graceful shutdown sequence (§3.17)
    if (serverRunning) try
    {
        njson shutdownRpc = {
            { "jsonrpc", "2.0" },
            { "id",      NextId() },
            { "method",  "shutdown" },
            { "params",  nullptr }
        };
        SendRaw(shutdownRpc.dump());

        njson exitRpc = {
            { "jsonrpc", "2.0" },
            { "method",  "exit" },
            { "params",  nullptr }
        };
        SendRaw(exitRpc.dump());
    }
    catch (...) {} // pipe may already be broken

    // Close write end — this causes the server to see EOF on its stdin
    {
        std::lock_guard lk(m_mutex);
        if (m_hStdin != INVALID_HANDLE_VALUE)
        {
            CloseHandle(m_hStdin);
            m_hStdin = INVALID_HANDLE_VALUE;
        }
    }

    // Wait for reader thread to exit (it exits when it sees EOF on stdout)
    if (m_readerThread.joinable())
        m_readerThread.join();

    // Wait for process exit, then clean up handles
    {
        std::lock_guard lk(m_mutex);
        if (m_hProcess != INVALID_HANDLE_VALUE)
        {
            WaitForSingleObject(m_hProcess, timeoutMs);
            TerminateProcess(m_hProcess, 0);  // unconditional — harmless if already exited
            CloseHandle(m_hProcess);
            m_hProcess = INVALID_HANDLE_VALUE;
        }
        if (m_hStdout != INVALID_HANDLE_VALUE)
        {
            CloseHandle(m_hStdout);
            m_hStdout = INVALID_HANDLE_VALUE;
        }
        m_openDocs.clear();
        m_state = LspState::Stopped;
    }

    // Fail every in-flight request.  The server is gone, so its responses never
    // will arrive; without this, callers awaiting them would hang for good.
    std::unordered_map<int, std::string> orphaned;
    ResponseCallback cb;
    {
        std::lock_guard lk(m_mutex);
        orphaned.swap(m_pendingRequests);
        m_serverCapabilities.clear();
        m_initRequestId = -1;
        cb = m_responseCallback;
    }
    if (cb)
    {
        const std::string err =
            R"({"code":-32099,"message":"Language server stopped before responding"})";
        for (const auto& pending : orphaned)
        {
            try { cb(pending.first, Utf8ToWide(pending.second), "null", err); }
            catch (...) {}
        }
    }
}

LspState LspClient::GetState() const noexcept
{
    return m_state.load();
}

// ─────────────────────────────────────────────────────────────────────────────
// Document synchronization
// ─────────────────────────────────────────────────────────────────────────────

void LspClient::OpenDocument(const std::wstring& uri,
                              const std::wstring& languageId,
                              int                 version,
                              const std::string&  text)
{
    if (m_state != LspState::Ready) return;

    {
        std::lock_guard lk(m_mutex);
        m_openDocs[uri] = version;
    }

    njson params = {
        { "textDocument", {
            { "uri",        WideToUtf8(uri) },
            { "languageId", WideToUtf8(languageId) },
            { "version",    version },
            { "text",       text }
        }}
    };
    njson rpc = {
        { "jsonrpc", "2.0" },
        { "method",  "textDocument/didOpen" },
        { "params",  params }
    };
    SendRaw(rpc.dump());
}

void LspClient::ChangeDocument(const std::wstring& uri,
                                int                 version,
                                const std::string&  newText)
{
    if (m_state != LspState::Ready) return;

    {
        std::lock_guard lk(m_mutex);
        m_openDocs[uri] = version;
    }

    // Full-document sync (no range — simpler and universally supported)
    njson params = {
        { "textDocument", {
            { "uri",     WideToUtf8(uri) },
            { "version", version }
        }},
        { "contentChanges", njson::array({
            { { "text", newText } }
        })}
    };
    njson rpc = {
        { "jsonrpc", "2.0" },
        { "method",  "textDocument/didChange" },
        { "params",  params }
    };
    SendRaw(rpc.dump());
}

void LspClient::CloseDocument(const std::wstring& uri)
{
    if (m_state != LspState::Ready) return;

    {
        std::lock_guard lk(m_mutex);
        m_openDocs.erase(uri);
    }

    njson params = {
        { "textDocument", { { "uri", WideToUtf8(uri) } } }
    };
    njson rpc = {
        { "jsonrpc", "2.0" },
        { "method",  "textDocument/didClose" },
        { "params",  params }
    };
    SendRaw(rpc.dump());
}

// ─────────────────────────────────────────────────────────────────────────────
// Cancellation
// ─────────────────────────────────────────────────────────────────────────────

void LspClient::CancelRequest(int requestId)
{
    njson params = { { "id", requestId } };
    njson rpc = {
        { "jsonrpc", "2.0" },
        { "method",  "$/cancelRequest" },
        { "params",  params }
    };
    try { SendRaw(rpc.dump()); } catch (...) {}
}

// ─────────────────────────────────────────────────────────────────────────────
// Low-level JSON-RPC
// ─────────────────────────────────────────────────────────────────────────────

int LspClient::SendRequest(const std::string& method, const std::string& paramsJson)
{
    // Reject before allocating an id, so the caller is not left awaiting a reply
    // that can never arrive.
    if (m_state != LspState::Ready) return -1;

    njson params;
    try
    {
        params = paramsJson.empty() ? njson::object() : njson::parse(paramsJson);
    }
    catch (...)
    {
        return -1; // malformed params: fail fast rather than desync the stream
    }

    int id = NextId();
    {
        // Recorded before the write so a fast server cannot answer before we know
        // which method the id belongs to.
        std::lock_guard lk(m_mutex);
        m_pendingRequests[id] = method;
    }

    njson rpc = {
        { "jsonrpc", "2.0" },
        { "id",      id },
        { "method",  method },
        { "params",  std::move(params) }
    };

    try
    {
        SendRaw(rpc.dump());
    }
    catch (...)
    {
        std::lock_guard lk(m_mutex);
        m_pendingRequests.erase(id);
        return -1;
    }
    return id;
}

void LspClient::SendNotification(const std::string& method, const std::string& paramsJson)
{
    njson rpc = {
        { "jsonrpc", "2.0" },
        { "method",  method },
        { "params",  njson::parse(paramsJson) }
    };
    SendRaw(rpc.dump());
}

// ─────────────────────────────────────────────────────────────────────────────
// JSON-RPC framing (send)
// ─────────────────────────────────────────────────────────────────────────────

void LspClient::SendRaw(const std::string& jsonBody)
{
    // Build the Content-Length header + body in a single write to the pipe.
    // This avoids interleaving if multiple threads call SendRaw concurrently.
    std::string frame =
        "Content-Length: " + std::to_string(jsonBody.size()) + "\r\n\r\n" + jsonBody;

    std::lock_guard lk(m_writeMutex);

    HANDLE h;
    {
        std::lock_guard lk2(m_mutex);
        h = m_hStdin;
    }
    if (h == INVALID_HANDLE_VALUE) return;

    const char* ptr = frame.data();
    DWORD remaining = static_cast<DWORD>(frame.size());
    while (remaining > 0)
    {
        DWORD written = 0;
        if (!WriteFile(h, ptr, remaining, &written, nullptr) || written == 0)
            break;  // pipe broken — server may have died
        ptr       += written;
        remaining -= written;
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Reader pump (runs on m_readerThread)
// ─────────────────────────────────────────────────────────────────────────────

void LspClient::ReaderPump()
{
    // Each iteration of this loop reads one complete LSP message.
    while (!m_stopRequested)
    {
        // 1. Read headers until \r\n\r\n
        std::string header;
        if (!ReadHeader(header)) break;

        // 2. Parse Content-Length
        int bodyLen = ParseContentLength(header);
        if (bodyLen <= 0) break; // malformed message — unrecoverable

        // 3. Read body
        std::string body(static_cast<size_t>(bodyLen), '\0');
        if (!ReadExact(body.data(), static_cast<DWORD>(bodyLen))) break;

        // 4. Dispatch
        try { HandleMessage(body); }
        catch (...) {} // never let a bad message kill the pump
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Message dispatch
// ─────────────────────────────────────────────────────────────────────────────

void LspClient::HandleMessage(const std::string& body)
{
    njson msg;
    try { msg = njson::parse(body); }
    catch (...) { return; } // silently drop malformed JSON

    // ── Response (has "id" + one of "result"/"error", no "method") ──────────
    if (msg.contains("id") && !msg.contains("method"))
    {
        // The id may be a number, a string, or null (the last for an error the
        // server could not attribute).  Only numeric ids are ours.
        int responseId = -1;
        if (msg["id"].is_number_integer()) responseId = msg["id"].get<int>();

        bool isInitialize;
        {
            std::lock_guard lk(m_mutex);
            isInitialize = (responseId >= 0 && responseId == m_initRequestId);
        }

        // ── Handshake response (§3.17.1) ────────────────────────────────────
        if (isInitialize || m_state == LspState::Initializing)
        {
            if (!msg.contains("error"))
            {
                // Remember what the server says it can do, so callers can skip
                // requests it would only refuse.
                {
                    std::lock_guard lk(m_mutex);
                    m_pendingRequests.erase(responseId);
                    if (msg.contains("result") && msg["result"].is_object() &&
                        msg["result"].contains("capabilities"))
                    {
                        try { m_serverCapabilities = msg["result"]["capabilities"].dump(); }
                        catch (...) { m_serverCapabilities.clear(); }
                    }
                }

                njson initedRpc = {
                    { "jsonrpc", "2.0" },
                    { "method",  "initialized" },
                    { "params",  njson::object() }
                };
                SendRaw(initedRpc.dump());

                {
                    std::lock_guard lk(m_mutex);
                    m_state = LspState::Ready;
                }
                m_initCv.notify_all();
            }
            else
            {
                // Initialize failed — transition to Stopped so Start() returns false
                LogLspProblem("initialize failed", msg.contains("error") ? msg["error"].dump() : body);
                {
                    std::lock_guard lk(m_mutex);
                    m_pendingRequests.erase(responseId);
                    m_state = LspState::Stopped;
                }
                m_initCv.notify_all();
            }
            return;
        }

        // ── Feature response ────────────────────────────────────────────────
        // Match the id against the in-flight table to recover which method this
        // answers, then hand the raw result to the sink.  Parsing the payload is
        // deliberately left to the caller: one generic bridge serves every
        // feature instead of a bespoke marshaller per request type.
        std::string     method;
        ResponseCallback cb;
        {
            std::lock_guard lk(m_mutex);
            auto it = m_pendingRequests.find(responseId);
            if (it != m_pendingRequests.end())
            {
                method = it->second;
                m_pendingRequests.erase(it);
            }
            cb = m_responseCallback;
        }

        // An id we have no record of is a late reply to a cancelled request, or a
        // server bug.  Either way there is nobody left to deliver it to.
        if (method.empty() || !cb) return;

        std::string resultJson = "null";
        std::string errorJson;
        try
        {
            if (msg.contains("result")) resultJson = msg["result"].dump();
            if (msg.contains("error"))  errorJson  = msg["error"].dump();
        }
        catch (...) { return; }

        // Never let a throwing callback kill the reader pump.
        try { cb(responseId, Utf8ToWide(method), resultJson, errorJson); }
        catch (...) {}
        return;
    }

    // ── Notification (has "method", no "id") ─────────────────────────────────
    if (msg.contains("method") && !msg.contains("id"))
    {
        std::string method = msg.value("method", std::string{});
        if (method == "textDocument/publishDiagnostics")
        {
            HandlePublishDiagnostics(body);
        }
        else if (m_rawNotifCallback)
        {
            RawNotificationCallback cb;
            {
                std::lock_guard lk(m_mutex);
                cb = m_rawNotifCallback;
            }
            if (cb)
            {
                std::string paramsStr =
                    msg.contains("params") ? msg["params"].dump() : "{}";
                cb(Utf8ToWide(method), paramsStr);
            }
        }
        return;
    }

    // ── Server-initiated request (has both "id" and "method") ────────────────
    // Respond with Method Not Found for anything we don't handle.
    if (msg.contains("id") && msg.contains("method"))
    {
        auto id = msg["id"];
        njson errResp = {
            { "jsonrpc", "2.0" },
            { "id",      id },
            { "error",   {
                { "code",    -32601 },
                { "message", "Method not found" }
            }}
        };
        try { SendRaw(errResp.dump()); } catch (...) {}
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// publishDiagnostics handler
// ─────────────────────────────────────────────────────────────────────────────

void LspClient::HandlePublishDiagnostics(const std::string& body)
{
    njson msg;
    try { msg = njson::parse(body); }
    catch (...) { return; }

    auto& params = msg["params"];
    if (!params.is_object()) return;

    std::wstring uri = Utf8ToWide(params.value("uri", std::string{}));

    std::vector<LspDiagnostic> diagnostics;
    if (params.contains("diagnostics") && params["diagnostics"].is_array())
    {
        for (auto& d : params["diagnostics"])
        {
            LspDiagnostic diag{};

            if (d.contains("range") && d["range"].is_object())
            {
                auto& r = d["range"];
                auto& s = r["start"];
                auto& e = r["end"];
                diag.startLine      = s.value("line",      0);
                diag.startCharacter = s.value("character", 0);
                diag.endLine        = e.value("line",      0);
                diag.endCharacter   = e.value("character", 0);
            }

            diag.severity = static_cast<DiagnosticSeverity>(d.value("severity", 1));
            diag.message  = Utf8ToWide(d.value("message", std::string{}));
            diag.source   = Utf8ToWide(d.value("source",  std::string{}));

            // code can be int or string per spec
            if (d.contains("code"))
            {
                if (d["code"].is_number())
                    diag.code = std::to_wstring(d["code"].get<int>());
                else if (d["code"].is_string())
                    diag.code = Utf8ToWide(d["code"].get<std::string>());
            }

            diagnostics.push_back(std::move(diag));
        }
    }

    DiagnosticsCallback cb;
    {
        std::lock_guard lk(m_mutex);
        cb = m_diagCallback;
    }
    if (cb) cb(uri, std::move(diagnostics));
}

// ─────────────────────────────────────────────────────────────────────────────
// Pipe I/O helpers
// ─────────────────────────────────────────────────────────────────────────────

bool LspClient::ReadExact(char* buf, DWORD count)
{
    DWORD remaining = count;
    while (remaining > 0)
    {
        DWORD bytesRead = 0;
        HANDLE h;
        {
            std::lock_guard lk(m_mutex);
            h = m_hStdout;
        }
        if (h == INVALID_HANDLE_VALUE) return false;
        if (!ReadFile(h, buf + (count - remaining), remaining, &bytesRead, nullptr)
            || bytesRead == 0)
            return false;
        remaining -= bytesRead;
    }
    return true;
}

bool LspClient::ReadHeader(std::string& header)
{
    // Read byte-by-byte until we see \r\n\r\n.
    // LSP headers are short (< 100 bytes), so this is fine.
    header.clear();
    char ch = '\0';
    while (true)
    {
        if (!ReadExact(&ch, 1)) return false;
        header += ch;
        if (header.size() >= 4 &&
            header[header.size()-4] == '\r' &&
            header[header.size()-3] == '\n' &&
            header[header.size()-2] == '\r' &&
            header[header.size()-1] == '\n')
            return true;
    }
}

/*static*/ int LspClient::ParseContentLength(const std::string& header)
{
    // Find "Content-Length: NNN" (case-sensitive per HTTP/LSP convention)
    static constexpr std::string_view kPrefix = "Content-Length: ";
    auto pos = header.find(kPrefix);
    if (pos == std::string::npos) return -1;
    pos += kPrefix.size();
    auto end = header.find('\r', pos);
    if (end == std::string::npos) end = header.size();
    try { return std::stoi(header.substr(pos, end - pos)); }
    catch (...) { return -1; }
}

// ─────────────────────────────────────────────────────────────────────────────
// Wide/UTF-8 conversion helpers
// ─────────────────────────────────────────────────────────────────────────────

/*static*/ std::string LspClient::WideToUtf8(const std::wstring& w)
{
    if (w.empty()) return {};
    int sz = WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), nullptr, 0, nullptr, nullptr);
    if (sz <= 0) return {};
    std::string out(static_cast<size_t>(sz), '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), out.data(), sz, nullptr, nullptr);
    return out;
}

/*static*/ std::wstring LspClient::Utf8ToWide(const std::string& s)
{
    if (s.empty()) return {};
    int sz = MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), nullptr, 0);
    if (sz <= 0) return {};
    std::wstring out(static_cast<size_t>(sz), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), out.data(), sz);
    return out;
}

} // namespace HIDEEditor





