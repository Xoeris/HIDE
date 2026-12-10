// LspApi.cpp - the flat C Lsp_* API (P/Invoke from Lsp/LspClientManager.cs) over the native LspClient class.
// Built into HIDEEditorLsp.dll (HIDEEditorLsp.vcxproj) together with LspClient.cpp; the code editor itself stays in
// HIDEEditorCore.dll. The declarations (LspHandle, LspDiagnosticItem, ...) are shared through EditorApi.h.
#include "EditorApi.h"

#include <cstdio>
#include <exception>
#include <mutex>

// ============================================================
//  LSP Client flat C API implementation
// ============================================================
//
// LspClientInstance boxes a HIDEEditor::LspClient on the heap
// and stores the C-side diagnostics callback + userData so the
// thunk below can convert from the C++ vector<LspDiagnostic> to
// the flat LspDiagnosticItem* array without any heap allocation.
//

#include "LspClient.h"
#include <vector>
#include <string>

// C++ exceptions must never cross the C ABI into .NET: that ends in std::terminate -> abort().
// Every Lsp_* entry point runs its body through LspGuard, which logs and swallows them.
static void LspLog(const char* where, const char* what)
{
    wchar_t dir[MAX_PATH]{};
    if (!GetTempPathW(MAX_PATH, dir)) return;
    std::wstring path = std::wstring(dir) + L"HIDE-lsp.log";
    FILE* f = nullptr;
    if (_wfopen_s(&f, path.c_str(), L"a") != 0 || !f) return;
    SYSTEMTIME t; GetLocalTime(&t);
    fprintf(f, "%02d:%02d:%02d.%03d [%s] %s\n", t.wHour, t.wMinute, t.wSecond, t.wMilliseconds, where, what);
    fclose(f);
}

template <typename Fn, typename R>
static R LspGuard(const char* where, R fallback, Fn&& body)
{
    try { return body(); }
    catch (const std::exception& e) { LspLog(where, e.what()); }
    catch (...) { LspLog(where, "unknown exception"); }
    return fallback;
}

template <typename Fn>
static void LspGuardVoid(const char* where, Fn&& body)
{
    try { body(); }
    catch (const std::exception& e) { LspLog(where, e.what()); }
    catch (...) { LspLog(where, "unknown exception"); }
}

// Records what killed the process if an exception escapes on a background thread (where no guard can catch it).
static void LspInstallTerminateLogger()
{
    static std::once_flag once;
    std::call_once(once, [] {
        std::set_terminate([] {
            if (auto ex = std::current_exception())
            {
                try { std::rethrow_exception(ex); }
                catch (const std::exception& e) { LspLog("terminate", e.what()); }
                catch (...) { LspLog("terminate", "unknown exception"); }
            }
            else LspLog("terminate", "called without an active exception (e.g. a joinable std::thread destroyed)");
            std::abort();
        });
    });
}

// Internal box visible only to this translation unit.
struct LspClientInstance
{
    HIDEEditor::LspClient client;

    // C-side callback registered via Lsp_SetDiagnosticsCallback
    LspDiagnosticsCallback diagCb   = nullptr;
    void*                  diagData = nullptr;

    // C-side callback registered via Lsp_SetResponseCallback
    LspResponseCallback    respCb   = nullptr;
    void*                  respData = nullptr;
};

static inline LspClientInstance* L(LspHandle h)
{
    return reinterpret_cast<LspClientInstance*>(h);
}

// ── Lifecycle ────────────────────────────────────────────────

EDITOR_API LspHandle Lsp_Create(const wchar_t* rootUri)
{
    LspInstallTerminateLogger();
    return LspGuard("Lsp_Create", LspHandle{}, [&] {
        auto* inst = new LspClientInstance();
        if (rootUri)
            inst->client.SetRootUri(rootUri);
        return reinterpret_cast<LspHandle>(inst);
    });
}

EDITOR_API void Lsp_SetInitializationOptions(LspHandle h, const char* jsonUtf8)
{
    if (!h) return;
    LspGuardVoid("Lsp_SetInitializationOptions", [&] { L(h)->client.SetInitializationOptions(jsonUtf8 ? jsonUtf8 : ""); });
}

EDITOR_API void Lsp_SetEnvironment(LspHandle h, const wchar_t* block)
{
    if (!h) return;
    LspGuardVoid("Lsp_SetEnvironment", [&] { L(h)->client.SetEnvironment(block ? block : L""); });
}

EDITOR_API int Lsp_Start(LspHandle h,
                         const wchar_t* serverPath,
                         const wchar_t* args,
                         unsigned int   timeoutMs)
{
    if (!h || !serverPath) return 0;
    std::wstring path(serverPath);
    std::wstring argsStr = args ? std::wstring(args) : std::wstring{};
    return LspGuard("Lsp_Start", 0, [&] {
        return L(h)->client.Start(path, argsStr, static_cast<DWORD>(timeoutMs)) ? 1 : 0;
    });
}

EDITOR_API void Lsp_Stop(LspHandle h, unsigned int timeoutMs)
{
    if (!h) return;
    LspGuardVoid("Lsp_Stop", [&] { L(h)->client.Stop(static_cast<DWORD>(timeoutMs)); });
}

EDITOR_API void Lsp_Destroy(LspHandle h)
{
    if (!h) return;
    // Stop() is safe to call even if not started
    LspGuardVoid("Lsp_Destroy", [&] { L(h)->client.Stop(1000); });
    delete L(h);
}

EDITOR_API int Lsp_GetState(LspHandle h)
{
    if (!h) return 0;
    return static_cast<int>(L(h)->client.GetState());
}

// ── Callbacks ────────────────────────────────────────────────

EDITOR_API void Lsp_SetDiagnosticsCallback(
    LspHandle h, LspDiagnosticsCallback cb, void* userData)
{
    if (!h) return;
    auto* inst = L(h);
    inst->diagCb   = cb;
    inst->diagData = userData;

    if (!cb)
    {
        // Unregister from the native client
        inst->client.SetDiagnosticsCallback(nullptr);
        return;
    }

    // Thunk: convert C++ vector<LspDiagnostic> → flat C array and invoke cb.
    // The thunk captures inst by pointer (inst is owned by the caller via
    // LspHandle, so the lifetime is safe as long as Lsp_Destroy is called
    // after Lsp_Stop).
    inst->client.SetDiagnosticsCallback(
        [inst](const std::wstring& uri,
               std::vector<HIDEEditor::LspDiagnostic> diags)
        {
            if (!inst->diagCb) return;

            // Build a flat array with string pointers into the C++ structs.
            // This avoids heap allocation — pointers are valid for the
            // duration of this lambda call (LIFO, all on the stack side).
            std::vector<LspDiagnosticItem> items;
            items.reserve(diags.size());
            for (auto& d : diags)
            {
                LspDiagnosticItem item{};
                item.startLine      = d.startLine;
                item.startCharacter = d.startCharacter;
                item.endLine        = d.endLine;
                item.endCharacter   = d.endCharacter;
                item.severity       = static_cast<int>(d.severity);
                item.message        = d.message.c_str();
                item.source         = d.source.c_str();
                item.code           = d.code.empty() ? nullptr : d.code.c_str();
                items.push_back(item);
            }

            inst->diagCb(
                uri.c_str(),
                items.empty() ? nullptr : items.data(),
                static_cast<int>(items.size()),
                inst->diagData);
        });
}

// ── Document synchronization ─────────────────────────────────

EDITOR_API void Lsp_OpenDocument(
    LspHandle h,
    const wchar_t* uri,
    const wchar_t* languageId,
    int            version,
    const char*    textUtf8)
{
    if (!h || !uri || !languageId) return;
    LspGuardVoid("Lsp_OpenDocument", [&] {
        L(h)->client.OpenDocument(uri, languageId, version, textUtf8 ? std::string(textUtf8) : std::string{});
    });
}

EDITOR_API void Lsp_ChangeDocument(
    LspHandle h,
    const wchar_t* uri,
    int            version,
    const char*    newTextUtf8)
{
    if (!h || !uri) return;
    LspGuardVoid("Lsp_ChangeDocument", [&] {
        L(h)->client.ChangeDocument(uri, version, newTextUtf8 ? std::string(newTextUtf8) : std::string{});
    });
}

EDITOR_API void Lsp_CloseDocument(LspHandle h, const wchar_t* uri)
{
    if (!h || !uri) return;
    LspGuardVoid("Lsp_CloseDocument", [&] { L(h)->client.CloseDocument(uri); });
}

// ── Requests ─────────────────────────────────────────────────

EDITOR_API void Lsp_SetResponseCallback(
    LspHandle h, LspResponseCallback cb, void* userData)
{
    if (!h) return;
    auto* inst = L(h);
    inst->respCb   = cb;
    inst->respData = userData;

    if (!cb)
    {
        inst->client.SetResponseCallback(nullptr);
        return;
    }

    // Thunk: widen the C++ std::string payloads into the flat C signature.
    // inst outlives the client (Lsp_Destroy stops the client before deleting
    // inst), so capturing by pointer is safe.
    inst->client.SetResponseCallback(
        [inst](int                 requestId,
               const std::wstring& method,
               const std::string&  resultJson,
               const std::string&  errorJson)
        {
            if (!inst->respCb) return;
            inst->respCb(
                requestId,
                method.c_str(),
                resultJson.c_str(),
                errorJson.empty() ? nullptr : errorJson.c_str(),
                inst->respData);
        });
}

EDITOR_API int Lsp_SendRequest(
    LspHandle   h,
    const char* method,
    const char* paramsJsonUtf8)
{
    if (!h || !method || !*method) return -1;
    try
    {
        return L(h)->client.SendRequest(
            std::string(method),
            paramsJsonUtf8 ? std::string(paramsJsonUtf8) : std::string{});
    }
    catch (...) { return -1; }
}

EDITOR_API int Lsp_GetServerCapabilities(LspHandle h, char* buffer, int bufLen)
{
    if (!h) return 0;

    std::string caps;
    try { caps = L(h)->client.GetServerCapabilities(); }
    catch (...) { return 0; }

    int needed = static_cast<int>(caps.size());
    if (!buffer || bufLen <= 0) return needed;   // size query

    int copy = needed < (bufLen - 1) ? needed : (bufLen - 1);
    if (copy > 0) memcpy(buffer, caps.data(), static_cast<size_t>(copy));
    buffer[copy] = '\0';
    return needed;
}

// ── Cancellation ─────────────────────────────────────────────

EDITOR_API void Lsp_CancelRequest(LspHandle h, int requestId)
{
    if (!h) return;
    LspGuardVoid("Lsp_CancelRequest", [&] { L(h)->client.CancelRequest(requestId); });
}
