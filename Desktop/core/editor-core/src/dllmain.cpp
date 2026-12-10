#include <Windows.h>
#include "EditorRenderer.h"
#include "EditorView.h"

// ============================================================
//  dllmain.cpp
//  DLL entry point — initialises D2D/DWrite factory singletons
//  and registers the Win32 window class once per DLL load.
// ============================================================

static HINSTANCE g_hInstance = nullptr;

BOOL WINAPI DllMain(HINSTANCE hInst, DWORD reason, LPVOID /*reserved*/)
{
    switch (reason) {
    case DLL_PROCESS_ATTACH:
        g_hInstance = hInst;
        DisableThreadLibraryCalls(hInst);

        // Initialise the module-lifetime D2D1 and DirectWrite factories.
        if (FAILED(EditorRenderer::InitFactories()))
            return FALSE;

        // Register the Win32 window class used by EditorView.
        if (!EditorView::RegisterWindowClass(hInst))
            return FALSE;
        break;

    case DLL_PROCESS_DETACH:
        EditorView::UnregisterWindowClass(hInst);
        EditorRenderer::ReleaseFactories();
        break;
    }
    return TRUE;
}
