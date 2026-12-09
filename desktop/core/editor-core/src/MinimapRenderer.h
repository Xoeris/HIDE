#pragma once
#include <Windows.h>
#include <d2d1.h>
#include <stdint.h>
#include <vector>
#include "EditorDocument.h"
#include "EditorRenderer.h" // For EditorTheme

// ============================================================
//  MinimapRenderer
//  Maintains an off-screen D2D render target (DC-based) to
//  draw the simplified minimap, which is then copied to a 
//  C# WriteableBitmap.
// ============================================================

class MinimapRenderer {
public:
    MinimapRenderer();
    ~MinimapRenderer();

    // Resize the off-screen buffer.
    void Resize(int width, int height);

    // Update theme
    void SetTheme(const EditorTheme& theme);

    // Renders the minimap to the internal buffer, then copies it to bgraBuffer.
    void Render(const EditorDocument& doc, uint8_t* bgraBuffer, int bmpW, int bmpH, double scrollOffsetPx, double scrollMaxPx, float editorLineHeightPx);

private:
    void ReleaseDeviceResources();
    HRESULT CreateDeviceResources();
    void RebuildBrushes();

    // Expose s_d2dFactory access in EditorRenderer (it's public via InitFactories but the variable is private).
    // Wait, EditorRenderer has s_d2dFactory private. We can either make it public or use a getter.
    // Actually, EditorApi.cpp has access to it via InitFactories? No, InitFactories just initializes.
    // Let's declare our own factory accessor or use D2D1CreateFactory directly, but better to share.
    // I will modify EditorRenderer to expose GetD2DFactory().

    ID2D1DCRenderTarget* m_rt { nullptr };
    ID2D1SolidColorBrush* m_brBg { nullptr };
    ID2D1SolidColorBrush* m_brFg { nullptr }; // VS-Code style block color

    EditorTheme m_theme;

    int m_width { 0 };
    int m_height { 0 };
    
    HDC m_hdc { nullptr };
    HBITMAP m_hbmp { nullptr };
    HBITMAP m_hbmpOld { nullptr };
    void* m_pixels { nullptr };

    // Minimap geometry constants
    static constexpr float kMinimapLineHeight = 3.0f; // Each line is 3px high
    static constexpr float kMinimapCharWidth = 1.5f; // Each char is 1.5px wide
    static constexpr float kBlockHeight = 2.0f; // Actual colored block height
};
