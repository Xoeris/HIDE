#include "MinimapRenderer.h"
#include <algorithm>

MinimapRenderer::MinimapRenderer()
{
}

MinimapRenderer::~MinimapRenderer()
{
    ReleaseDeviceResources();
}

void MinimapRenderer::ReleaseDeviceResources()
{
    if (m_rt) { m_rt->Release(); m_rt = nullptr; }
    if (m_brBg) { m_brBg->Release(); m_brBg = nullptr; }
    if (m_brFg) { m_brFg->Release(); m_brFg = nullptr; }

    if (m_hdc) {
        if (m_hbmpOld) {
            SelectObject(m_hdc, m_hbmpOld);
            m_hbmpOld = nullptr;
        }
        DeleteDC(m_hdc);
        m_hdc = nullptr;
    }
    if (m_hbmp) {
        DeleteObject(m_hbmp);
        m_hbmp = nullptr;
        m_pixels = nullptr;
    }
}

HRESULT MinimapRenderer::CreateDeviceResources()
{
    if (m_rt) return S_OK;

    ID2D1Factory* factory = EditorRenderer::GetD2DFactory();
    if (!factory) return E_FAIL;

    D2D1_RENDER_TARGET_PROPERTIES props = D2D1::RenderTargetProperties(
        D2D1_RENDER_TARGET_TYPE_SOFTWARE,
        D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED),
        96.0f, 96.0f,
        D2D1_RENDER_TARGET_USAGE_NONE,
        D2D1_FEATURE_LEVEL_DEFAULT
    );

    HRESULT hr = factory->CreateDCRenderTarget(&props, &m_rt);
    if (FAILED(hr)) return hr;

    RebuildBrushes();
    return S_OK;
}

void MinimapRenderer::RebuildBrushes()
{
    if (!m_rt) return;
    if (m_brBg) { m_brBg->Release(); m_brBg = nullptr; }
    if (m_brFg) { m_brFg->Release(); m_brFg = nullptr; }

    m_rt->CreateSolidColorBrush(m_theme.background, &m_brBg);
    // Use VS Code style text block color (often similar to foreground but slightly dimmed)
    // Here we use the theme's foreground color.
    m_rt->CreateSolidColorBrush(m_theme.foreground, &m_brFg);
}

void MinimapRenderer::Resize(int width, int height)
{
    if (width <= 0 || height <= 0) return;
    if (width == m_width && height == m_height) return;

    m_width = width;
    m_height = height;

    if (m_hdc) {
        if (m_hbmpOld) SelectObject(m_hdc, m_hbmpOld);
        DeleteDC(m_hdc);
        m_hdc = nullptr;
    }
    if (m_hbmp) {
        DeleteObject(m_hbmp);
        m_hbmp = nullptr;
        m_pixels = nullptr;
    }

    HDC screenDC = GetDC(nullptr);
    m_hdc = CreateCompatibleDC(screenDC);

    BITMAPINFO bmi = {};
    bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bmi.bmiHeader.biWidth = width;
    bmi.bmiHeader.biHeight = -height; // top-down
    bmi.bmiHeader.biPlanes = 1;
    bmi.bmiHeader.biBitCount = 32;
    bmi.bmiHeader.biCompression = BI_RGB;

    m_hbmp = CreateDIBSection(m_hdc, &bmi, DIB_RGB_COLORS, &m_pixels, nullptr, 0);
    if (m_hbmp) {
        m_hbmpOld = (HBITMAP)SelectObject(m_hdc, m_hbmp);
    }
    ReleaseDC(nullptr, screenDC);
}

void MinimapRenderer::SetTheme(const EditorTheme& theme)
{
    m_theme = theme;
    RebuildBrushes();
}

void MinimapRenderer::Render(const EditorDocument& doc, uint8_t* bgraBuffer, int bmpW, int bmpH, double scrollOffsetPx, double scrollMaxPx, float editorLineHeightPx)
{
    if (bmpW != m_width || bmpH != m_height) {
        Resize(bmpW, bmpH);
    }
    if (bmpW <= 0 || bmpH <= 0 || !m_pixels) return;

    if (FAILED(CreateDeviceResources())) return;

    RECT rect = { 0, 0, m_width, m_height };
    HRESULT hr = m_rt->BindDC(m_hdc, &rect);
    if (FAILED(hr)) return;

    m_rt->BeginDraw();
    m_rt->Clear(m_theme.background);

    // Calculate how many editor lines fit in the minimap height.
    // However, the minimap scrolls proportionally.
    int totalLines = doc.GetLineCount();
    float totalMinimapHeight = totalLines * kMinimapLineHeight;

    // We map the current editor scroll to minimap scroll.
    double scrollPercent = 0.0;
    if (scrollMaxPx > 0.0) {
        scrollPercent = scrollOffsetPx / scrollMaxPx;
    }

    // Maximum scroll for minimap content (if it's larger than the view).
    float minimapScrollMax = (std::max)(0.0f, totalMinimapHeight - m_height);
    float minimapScrollOffset = static_cast<float>(scrollPercent * minimapScrollMax);

    // Find first visible line
    int firstLine = (std::max)(0, static_cast<int>(minimapScrollOffset / kMinimapLineHeight));
    int visibleLinesCount = static_cast<int>(m_height / kMinimapLineHeight) + 2; // +2 for partials
    int lastLine = (std::min)(totalLines - 1, firstLine + visibleLinesCount);

    m_rt->SetAntialiasMode(D2D1_ANTIALIAS_MODE_ALIASED); // Crisp blocks

    // Draw lines
    for (int i = firstLine; i <= lastLine; ++i) {
        float y = (i * kMinimapLineHeight) - minimapScrollOffset;
        std::wstring_view lineText = doc.GetLineView(i);
        
        float x = 0.0f;
        for (wchar_t c : lineText) {
            if (c == L'\t') {
                x += kMinimapCharWidth * 4; // Assuming indent size 4
            } else if (c == L' ') {
                x += kMinimapCharWidth;
            } else if (c != L'\r' && c != L'\n') {
                // Non-whitespace, draw block
                D2D1_RECT_F blockRect = D2D1::RectF(x, y, x + kMinimapCharWidth, y + kBlockHeight);
                m_rt->FillRectangle(&blockRect, m_brFg);
                x += kMinimapCharWidth;
            }
        }
    }

    m_rt->EndDraw();

    // Copy to provided buffer
    if (bgraBuffer && m_pixels) {
        int stride = m_width * 4;
        memcpy(bgraBuffer, m_pixels, stride * m_height);
    }
}
