#include "EditorRenderer.h"
#include <algorithm>
#include <cassert>
#include <cmath>
#include <cwchar>

// ============================================================
//  EditorRenderer implementation
// ============================================================

// Static factory singletons — created once per DLL load.
ID2D1Factory*   EditorRenderer::s_d2dFactory    = nullptr;
IDWriteFactory* EditorRenderer::s_dwriteFactory = nullptr;
IDWriteFontSetBuilder1* EditorRenderer::s_fontSetBuilder = nullptr;
IDWriteFontCollection*  EditorRenderer::s_customFonts    = nullptr;

HRESULT EditorRenderer::AddFontFile(const wchar_t* path)
{
    if (!s_dwriteFactory) { HRESULT hr = InitFactories(); if (FAILED(hr)) return hr; }
    IDWriteFactory5* f5 = nullptr;
    HRESULT hr = s_dwriteFactory->QueryInterface(__uuidof(IDWriteFactory5), reinterpret_cast<void**>(&f5));
    if (FAILED(hr) || !f5) return FAILED(hr) ? hr : E_NOINTERFACE;
    if (!s_fontSetBuilder) { hr = f5->CreateFontSetBuilder(&s_fontSetBuilder); if (FAILED(hr)) { f5->Release(); return hr; } }

    IDWriteFontFile* file = nullptr;
    hr = f5->CreateFontFileReference(path, nullptr, &file);
    if (SUCCEEDED(hr)) { hr = s_fontSetBuilder->AddFontFile(file); file->Release(); }
    if (SUCCEEDED(hr)) {
        IDWriteFontSet* set = nullptr;
        hr = s_fontSetBuilder->CreateFontSet(&set);
        if (SUCCEEDED(hr)) {
            IDWriteFontCollection1* coll = nullptr;
            hr = f5->CreateFontCollectionFromFontSet(set, &coll);
            set->Release();
            if (SUCCEEDED(hr)) {
                if (s_customFonts) s_customFonts->Release();
                s_customFonts = coll;
            }
        }
    }
    f5->Release();
    return hr;
}

HRESULT EditorRenderer::InitFactories()
{
    if (s_d2dFactory) return S_OK;
    HRESULT hr = D2D1CreateFactory(D2D1_FACTORY_TYPE_MULTI_THREADED, &s_d2dFactory);
    if (FAILED(hr)) return hr;
    return DWriteCreateFactory(
        DWRITE_FACTORY_TYPE_SHARED,
        __uuidof(IDWriteFactory),
        reinterpret_cast<IUnknown**>(&s_dwriteFactory));
}

void EditorRenderer::ReleaseFactories()
{
    if (s_dwriteFactory) { s_dwriteFactory->Release(); s_dwriteFactory = nullptr; }
    if (s_d2dFactory)    { s_d2dFactory->Release();    s_d2dFactory    = nullptr; }
}

// ── Lifecycle ────────────────────────────────────────────────

EditorRenderer::EditorRenderer() = default;

EditorRenderer::~EditorRenderer()
{
    ClearLineCache();
    ReleaseDeviceResources();
}

void EditorRenderer::ClearLineCache()
{
    for (auto& kv : m_lineCache) if (kv.second.layout) kv.second.layout->Release();
    m_lineCache.clear();
    m_cacheTick = 0;
    m_lineCacheWidth = 0.0f;
    m_lineCacheHeight = 0.0f;
}

void EditorRenderer::InvalidateLayoutCache()
{
    ClearLineCache();
}

void EditorRenderer::InvalidateLine(int line)
{
    auto it = m_lineCache.find(line);
    if (it == m_lineCache.end()) return;
    if (it->second.layout) it->second.layout->Release();
    m_lineCache.erase(it);
}

std::vector<int> EditorRenderer::CalculateWrapPoints(std::wstring_view content, float wrapWidth)
{
    std::vector<int> result;
    result.push_back(0); // first visual line always starts at offset 0
    if (content.empty() || wrapWidth <= 0.0f) return result;

    bool isAscii = true;
    for (wchar_t c : content) {
        if (c >= 128) {
            isAscii = false;
            break;
        }
    }

    // Fast path: ASCII monospace math calculation
    if (isAscii && m_monospace && m_charWidth > 0.0f) {
        int charsPerLine = static_cast<int>(wrapWidth / m_charWidth);
        if (charsPerLine < 1) charsPerLine = 1;

        int len = static_cast<int>(content.size());
        int lineStart = 0;
        
        while (len - lineStart > charsPerLine) {
            int breakPos = lineStart + charsPerLine;
            // Backtrack to find a whitespace word boundary
            int spacePos = -1;
            for (int i = breakPos; i > lineStart; --i) {
                if (iswspace(content[i])) {
                    spacePos = i + 1; // break right after the space
                    break;
                }
            }
            if (spacePos != -1) {
                breakPos = spacePos;
            }
            result.push_back(breakPos);
            lineStart = breakPos;
        }
        return result;
    }

    // Source of truth path: DirectWrite's layout engine
    IDWriteTextLayout* layout = nullptr;
    HRESULT hr = s_dwriteFactory->CreateTextLayout(
        content.data(), static_cast<UINT32>(content.size()),
        m_fmt, wrapWidth, 10000.0f, &layout);
        
    if (SUCCEEDED(hr) && layout) {
        layout->SetWordWrapping(DWRITE_WORD_WRAPPING_WRAP);
        UINT32 actualLineCount = 0;
        layout->GetLineMetrics(nullptr, 0, &actualLineCount);
        if (actualLineCount > 1) {
            std::vector<DWRITE_LINE_METRICS> metrics(actualLineCount);
            layout->GetLineMetrics(metrics.data(), actualLineCount, &actualLineCount);
            
            int currentOffset = 0;
            // The last line metric does not start a new visual line.
            for (UINT32 i = 0; i < actualLineCount - 1; ++i) {
                currentOffset += metrics[i].length;
                result.push_back(currentOffset);
            }
        }
        layout->Release();
    }
    return result;
}

IDWriteTextLayout* EditorRenderer::GetOrCreateLayout(int line, std::wstring_view content, float width, float height)
{
    if (line < 0 || !s_dwriteFactory || !m_fmt) return nullptr;
    if (content.empty()) return nullptr;

    if (width != m_lineCacheWidth || height != m_lineCacheHeight) {
        ClearLineCache();
        m_lineCacheWidth = width;
        m_lineCacheHeight = height;
    }
    auto it = m_lineCache.find(line);
    if (it != m_lineCache.end()) {
        CacheEntry& e = it->second;
        if (e.width == width && e.height == height && e.text.size() == content.size() &&
            (content.empty() || wmemcmp(e.text.data(), content.data(), content.size()) == 0)) {
            e.tick = ++m_cacheTick;
            return e.layout;
        }
        if (e.layout) e.layout->Release();
        m_lineCache.erase(it);
    }
    if (m_lineCache.size() >= kMaxCacheSize) {
        int lruKey = -1; uint64_t oldest = UINT64_MAX;
        for (auto& kv : m_lineCache) if (kv.second.tick < oldest) { oldest = kv.second.tick; lruKey = kv.first; }
        if (lruKey != -1) {
            auto it2 = m_lineCache.find(lruKey);
            if (it2 != m_lineCache.end()) { if (it2->second.layout) it2->second.layout->Release(); m_lineCache.erase(it2); }
        }
    }
    IDWriteTextLayout* layout = nullptr;
    HRESULT hr = s_dwriteFactory->CreateTextLayout(content.data(), static_cast<UINT32>(content.size()),
                                                   m_fmt, width, height, &layout);
    if (SUCCEEDED(hr) && layout) {
        // Simple single-line tokenizer for syntax highlighting
        auto isIdentChar = [](wchar_t c) { return iswalnum(c) || c == L'_' || c == L'-'; };
        int len = static_cast<int>(content.size());
        for (int i = 0; i < len; ) {
            // Comments
            bool isComment = false;
            if (m_languageId == 2 || m_languageId == 7 || m_languageId == 8 || m_languageId == 9 || m_languageId == 11 || m_languageId == 15) { // Python, PowerShell, INI, YAML, Shell, Dockerfile
                if (content[i] == L'#') isComment = true;
                if (m_languageId == 8 && (content[i] == L';' || content[i] == L'!')) isComment = true;
            } else if (m_languageId == 6) { // Batch - REM or :: at line start
                if (i == 0 || iswspace(content[i-1])) {
                    if (i + 1 < len && content[i] == L':' && content[i+1] == L':') isComment = true;
                    else if (i + 2 < len && _wcsnicmp(&content[i], L"REM", 3) == 0 && (i+3==len || iswspace(content[i+3]) || content[i+3]==L'/')) isComment = true;
                }
            } else if (m_languageId == 12) { // SQL
                if (content[i] == L'-' && i + 1 < len && content[i+1] == L'-') isComment = true;
                else if (content[i] == L'/' && i + 1 < len && content[i+1] == L'*') isComment = true;
            } else if (m_languageId == 4) { // HTML
                if (content[i] == L'<' && i + 3 < len && content[i+1] == L'!' && content[i+2] == L'-' && content[i+3] == L'-') isComment = true;
            } else if (m_languageId != 0 && m_languageId != 10) { // C/C++/C#/JS/TS/CSS etc, but not Markdown
                if (content[i] == L'/' && i + 1 < len && content[i+1] == L'/') isComment = true;
            }
            
            if (isComment) {
                DWRITE_TEXT_RANGE range = { static_cast<UINT32>(i), static_cast<UINT32>(len - i) };
                if (m_brComment) layout->SetDrawingEffect(m_brComment, range);
                break;
            } else if (m_languageId != 0 && (content[i] == L'"' || content[i] == L'\'' || content[i] == L'`')) {
                // String/Char literal
                wchar_t quote = content[i];
                int start = i++;
                while (i < len) {
                    if (content[i] == L'\\') {
                        i += 2;
                        if (i > len) i = len;
                    }
                    else if (content[i] == quote) { ++i; break; }
                    else ++i;
                }
                if (i > len) i = len;
                if (i > start) {
                    DWRITE_TEXT_RANGE range = { static_cast<UINT32>(start), static_cast<UINT32>(i - start) };
                    if (m_brString) layout->SetDrawingEffect(m_brString, range);
                }
            } else if (m_languageId != 0 && iswdigit(content[i])) {
                // Number
                int start = i++;
                while (i < len && (iswalnum(content[i]) || content[i] == L'.')) ++i;
                if (i > len) i = len;
                if (i > start) {
                    DWRITE_TEXT_RANGE range = { static_cast<UINT32>(start), static_cast<UINT32>(i - start) };
                    if (m_brNumber) layout->SetDrawingEffect(m_brNumber, range);
                }
            } else if (m_languageId != 0 && isIdentChar(content[i])) {
                // Identifier or Keyword
                int start = i++;
                while (i < len && isIdentChar(content[i])) ++i;
                if (i > len) i = len;
                if (i > start) {
                    std::wstring_view word = content.substr(start, i - start);
                    bool isKeyword = false;
                    
                    if (m_languageId == 1) { // C/C++/C#
                        static const std::wstring_view keywords[] = {
                            L"bool", L"int", L"void", L"return", L"if", L"else", L"while", L"for",
                            L"class", L"public", L"private", L"new", L"var", L"const",
                            L"auto", L"struct", L"switch", L"case", L"break",
                            L"continue", L"true", L"false", L"null", L"this", L"using", L"namespace",
                            L"public", L"protected", L"private", L"virtual", L"override", L"string"
                        };
                        for (auto kw : keywords) if (word == kw) { isKeyword = true; break; }
                    } else if (m_languageId == 2) { // Python
                        static const std::wstring_view keywords[] = {
                            L"and", L"as", L"assert", L"break", L"class", L"continue", L"def", L"del",
                            L"elif", L"else", L"except", L"False", L"finally", L"for", L"from", L"global",
                            L"if", L"import", L"in", L"is", L"lambda", L"None", L"nonlocal", L"not",
                            L"or", L"pass", L"raise", L"return", L"True", L"try", L"while", L"with", L"yield"
                        };
                        for (auto kw : keywords) if (word == kw) { isKeyword = true; break; }
                    } else if (m_languageId == 3) { // JS/TS
                        static const std::wstring_view keywords[] = {
                            L"function", L"return", L"if", L"else", L"while", L"for",
                            L"class", L"new", L"var", L"let", L"const", L"switch", L"case", L"break",
                            L"continue", L"true", L"false", L"null", L"this", L"import", L"export",
                            L"await", L"async", L"try", L"catch", L"typeof", L"instanceof", L"undefined"
                        };
                        for (auto kw : keywords) if (word == kw) { isKeyword = true; break; }
                    } else if (m_languageId == 4) { // HTML
                        static const std::wstring_view keywords[] = {
                            L"html", L"head", L"body", L"div", L"span", L"p", L"a", L"img", L"script", L"style",
                            L"link", L"meta", L"title", L"h1", L"h2", L"h3", L"h4", L"h5", L"h6", L"ul", L"li",
                            L"class", L"id", L"src", L"href", L"rel", L"type"
                        };
                        for (auto kw : keywords) if (word == kw) { isKeyword = true; break; }
                    } else if (m_languageId == 5) { // CSS
                        static const std::wstring_view keywords[] = {
                            L"color", L"background", L"margin", L"padding", L"border", L"width", L"height",
                            L"display", L"flex", L"grid", L"position", L"top", L"left", L"right", L"bottom",
                            L"font", L"text-align", L"align-items", L"justify-content", L"important"
                        };
                        for (auto kw : keywords) if (word == kw) { isKeyword = true; break; }
                    } else if (m_languageId == 6) { // Batch
                        static const std::wstring_view keywords[] = {
                            L"echo", L"off", L"on", L"set", L"if", L"else", L"exist", L"errorlevel", L"goto", L"call", L"exit", L"cd", L"dir", L"for", L"in", L"do", L"rem", L"powershell", L"setlocal", L"endlocal", L"choice", L"shift", L"not", L"equ", L"neq", L"lss", L"leq", L"gtr", L"geq", L"defined", L"enabledelayedexpansion", L"pushd", L"popd", L"del", L"copy", L"move", L"mkdir", L"rmdir", L"where", L"findstr", L"find", L"sort", L"internal_run"
                        };
                        for (auto kw : keywords) {
                            if (word.size() != kw.size()) continue;
                            bool m=true; for (size_t k=0;k<word.size();++k) if (towlower(word[k])!=towlower(kw[k])) {m=false;break;}
                            if (m) { isKeyword = true; break; }
                        }
                    } else if (m_languageId == 7) { // PowerShell
                        static const std::wstring_view keywords[] = {
                            L"powershell", L"if", L"else", L"elseif", L"for", L"foreach", L"while", L"function", L"param", L"return", L"try", L"catch", L"finally", L"throw", L"Get-CimInstance", L"Get-Process", L"Where-Object", L"ForEach-Object", L"Filter", L"Select-Object", L"New-Object", L"Write-Host", L"Write-Output", L"Set-ExecutionPolicy", L"Bypass", L"NoProfile", L"ExecutionPolicy"
                        };
                        for (auto kw : keywords) {
                            if (word.size() != kw.size()) continue;
                            bool m=true; for (size_t k=0;k<word.size();++k) if (towlower(word[k])!=towlower(kw[k])) {m=false;break;}
                            if (m) { isKeyword = true; break; }
                        }
                    } else if (m_languageId == 8) { // INI/Properties
                        static const std::wstring_view keywords[] = { L"true", L"false", L"null" };
                        for (auto kw : keywords) if (word == kw) { isKeyword = true; break; }
                    } else if (m_languageId == 9) { // YAML
                        static const std::wstring_view keywords[] = { L"true", L"false", L"null", L"yes", L"no", L"on", L"off" };
                        for (auto kw : keywords) if (word == kw) { isKeyword = true; break; }
                    } else if (m_languageId == 11) { // Shell
                        static const std::wstring_view keywords[] = {
                            L"if", L"then", L"else", L"elif", L"fi", L"for", L"while", L"do", L"done", L"case", L"esac", L"function", L"return", L"echo", L"export", L"source", L"alias", L"set", L"unset", L"cd", L"ls", L"grep", L"awk", L"sed", L"find"
                        };
                        for (auto kw : keywords) if (word == kw) { isKeyword = true; break; }
                    } else if (m_languageId == 12) { // SQL
                        static const std::wstring_view keywords[] = {
                            L"SELECT", L"FROM", L"WHERE", L"INSERT", L"UPDATE", L"DELETE", L"CREATE", L"ALTER", L"DROP", L"TABLE", L"INDEX", L"VIEW", L"TRIGGER", L"AND", L"OR", L"NOT", L"NULL", L"TRUE", L"FALSE", L"JOIN", L"INNER", L"LEFT", L"RIGHT", L"OUTER", L"GROUP", L"BY", L"HAVING", L"ORDER", L"ASC", L"DESC", L"UNION", L"ALL", L"DISTINCT", L"AS", L"ON", L"INTO", L"VALUES", L"SET"
                        };
                        for (auto kw : keywords) {
                            if (word.size() != kw.size()) continue;
                            bool m=true; for (size_t k=0;k<word.size();++k) if (towlower(word[k])!=towlower(kw[k])) {m=false;break;}
                            if (m) { isKeyword = true; break; }
                        }
                    } else if (m_languageId == 15) { // Dockerfile
                        static const std::wstring_view keywords[] = {
                            L"FROM", L"RUN", L"CMD", L"LABEL", L"MAINTAINER", L"EXPOSE", L"ENV", L"ADD", L"COPY", L"ENTRYPOINT", L"VOLUME", L"USER", L"WORKDIR", L"ARG", L"ONBUILD", L"STOPSIGNAL", L"HEALTHCHECK", L"SHELL"
                        };
                        for (auto kw : keywords) {
                            if (word.size() != kw.size()) continue;
                            bool m=true; for (size_t k=0;k<word.size();++k) if (towlower(word[k])!=towlower(kw[k])) {m=false;break;}
                            if (m) { isKeyword = true; break; }
                        }
                    }
                    
                    if (isKeyword && m_brKeyword) {
                        DWRITE_TEXT_RANGE range = { static_cast<UINT32>(start), static_cast<UINT32>(i - start) };
                        layout->SetDrawingEffect(m_brKeyword, range);
                    }
                }
            } else {
                ++i;
            }
        }

        CacheEntry e; e.layout = layout; e.text.assign(content.data(), content.size()); e.width = width; e.height = height; e.tick = ++m_cacheTick;
        m_lineCache.emplace(line, std::move(e));
        return layout;
    }
    return nullptr;
}

void EditorRenderer::ReleaseDeviceResources()
{
    auto rel = [](auto*& p) { if (p) { p->Release(); p = nullptr; } };
    rel(m_brFg); rel(m_brBg); rel(m_brLnFg); rel(m_brLnBg);
    rel(m_brSel); rel(m_brCar); rel(m_brBracketFill); rel(m_brBracketLine); rel(m_brGuide); rel(m_fmt); rel(m_rt);
    rel(m_brStickyBg); rel(m_brStickyBrd); rel(m_brStickyTxt);
    rel(m_brKeyword); rel(m_brString); rel(m_brNumber); rel(m_brComment);
    rel(m_brWhitespace); rel(m_brActiveGuide);
}

HRESULT EditorRenderer::Initialize(HWND hwnd, int width, int height)
{
    m_hwnd = hwnd;

    // Query the DPI of this window.  On a Per-Monitor DPI V2 process (.NET 8 WPF)
    // GetDpiForWindow returns the actual monitor DPI (e.g. 192 for 200% scale).
    // We need this to:
    //   1. Resize D2D target in physical pixels (m_physWidth/m_physHeight)
    //   2. Store DIP dimensions in m_width/m_height for D2D coordinate math
    //   3. Expose DpiScale() so EditorView can convert WM_LBUTTONDOWN physical
    //      coords to DIPs before calling HitTest.
        UINT dpi = 96;
    HMODULE hUser32 = GetModuleHandleW(L"user32.dll");
    if (hUser32) {
        auto pGetDpiForWindow = (UINT(WINAPI*)(HWND))GetProcAddress(hUser32, "GetDpiForWindow");
        if (pGetDpiForWindow) {
            dpi = pGetDpiForWindow(hwnd);
        } else {
            HDC hdc = GetDC(hwnd);
            if (hdc) {
                dpi = GetDeviceCaps(hdc, LOGPIXELSX);
                ReleaseDC(hwnd, hdc);
            }
        }
    }
    if (dpi == 0) dpi = 96;
    m_dpiScale = static_cast<float>(dpi) / 96.0f;

    // Physical dimensions for the D2D render target.
    m_physWidth  = width;
    m_physHeight = height;
    // DIP dimensions for all D2D drawing coordinate calculations.
    m_width  = (m_dpiScale > 0.0f) ? static_cast<int>(width  / m_dpiScale) : width;
    m_height = (m_dpiScale > 0.0f) ? static_cast<int>(height / m_dpiScale) : height;

    HRESULT hr = CreateDeviceResources(hwnd);
    if (FAILED(hr)) return hr;
    hr = SetFont(m_fontFamily.c_str(), m_fontSizePt);
    return hr;
}

void EditorRenderer::SetDpiScale(float scale)
{
    if (scale < 0.5f) scale = 1.0f; // sanity guard
    m_dpiScale = scale;
    ClearLineCache();
    // m_autoLineH and m_charWidth are in DIPs and don't change with DPI.
    // Only m_width/m_height need recomputing when the physical size changes,
    // which happens automatically via Resize() called from EditorView::OnSize
    // after WM_DPICHANGED triggers a SetWindowPos → WM_SIZE chain.
}

HRESULT EditorRenderer::CreateDeviceResources(HWND hwnd)
{
    if (m_rt) return S_OK;

    D2D1_RENDER_TARGET_PROPERTIES rtp = D2D1::RenderTargetProperties(
        D2D1_RENDER_TARGET_TYPE_HARDWARE,
        D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_IGNORE),
        0, 0, D2D1_RENDER_TARGET_USAGE_GDI_COMPATIBLE, D2D1_FEATURE_LEVEL_DEFAULT);

    D2D1_HWND_RENDER_TARGET_PROPERTIES hwndRtp = D2D1::HwndRenderTargetProperties(
        hwnd,
        D2D1::SizeU(m_physWidth, m_physHeight), // physical pixels for D2D target
        D2D1_PRESENT_OPTIONS_IMMEDIATELY);

    HRESULT hr = s_d2dFactory->CreateHwndRenderTarget(rtp, hwndRtp, &m_rt);
    if (FAILED(hr)) {
        // Fallback to WARP if hardware not available (remote desktop)
        rtp = D2D1::RenderTargetProperties(
            D2D1_RENDER_TARGET_TYPE_DEFAULT,
            D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_IGNORE));
        hr = s_d2dFactory->CreateHwndRenderTarget(rtp, hwndRtp, &m_rt);
        if (FAILED(hr)) return hr;
    }

    // Aliased geometry + grayscale text = 30% faster than ClearType at 240Hz, still smooth
    m_rt->SetAntialiasMode(D2D1_ANTIALIAS_MODE_ALIASED);
    m_rt->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);

    RebuildBrushes();
    return S_OK;
}

HRESULT EditorRenderer::Resize(int width, int height)
{
    // width/height arrive as physical pixels from WM_SIZE (Per-Monitor DPI V2).
    // Store physical dimensions for the D2D render target (which takes pixels),
    // and DIP dimensions for all drawing coordinate calculations (D2D DIPs).
    m_physWidth  = width;
    m_physHeight = height;
    m_width  = (m_dpiScale > 0.0f) ? static_cast<int>(width  / m_dpiScale) : width;
    m_height = (m_dpiScale > 0.0f) ? static_cast<int>(height / m_dpiScale) : height;
    ClearLineCache();
    if (!m_rt) return S_OK;
    return m_rt->Resize(D2D1::SizeU(m_physWidth, m_physHeight));
}

// ── Font / Appearance ────────────────────────────────────────

HRESULT EditorRenderer::SetFont(const wchar_t* family, float sizePt)
{
    m_fontFamily = family;
    m_fontSizePt = sizePt;

    if (!s_dwriteFactory) return E_FAIL;

    // Release old format.
    if (m_fmt) { m_fmt->Release(); m_fmt = nullptr; }

    // DWrite always works in DIPs at 96 DPI.  Convert pt → DWrite DIP:
    //   dip = pt * (96.0 / 72.0)
    // This gives the correct glyph visual size on-screen when rendered into a
    // D2D render target whose pixels == physical pixels (i.e. at actual DPI).
    const float dipPerPt = 96.0f / 72.0f;
    float sizeInDip = sizePt * dipPerPt;

    // A bundled family (registered through AddFontFile) wins over a system font of the same name.
    IDWriteFontCollection* useColl = nullptr;
    if (s_customFonts) {
        UINT32 ci = 0; BOOL has = FALSE;
        if (SUCCEEDED(s_customFonts->FindFamilyName(family, &ci, &has)) && has) useColl = s_customFonts;
    }

    HRESULT hr = s_dwriteFactory->CreateTextFormat(
        family,
        useColl,                       // null = system collection
        DWRITE_FONT_WEIGHT_NORMAL,
        DWRITE_FONT_STYLE_NORMAL,
        DWRITE_FONT_STRETCH_NORMAL,
        sizeInDip,
        L"en-us",
        &m_fmt);
    if (FAILED(hr)) return hr;

    m_fmt->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_LEADING);
    m_fmt->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_NEAR);
    m_fmt->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP);
    // A format rebuilt after a font change must keep the base direction, or
    // an RTL document would silently flip back to left-to-right.
    m_fmt->SetReadingDirection(m_rtl ? DWRITE_READING_DIRECTION_RIGHT_TO_LEFT
                                     : DWRITE_READING_DIRECTION_LEFT_TO_RIGHT);

    // Measure line height from font metrics in DWrite DIPs, then convert to
    // PHYSICAL PIXELS by multiplying by m_dpiScale.
    // Failure to scale is why HitTest returns a line ~38 rows wrong at 150% DPI:
    // the renderer places line 500 at physical y=500*29.25px but HitTest divides
    // by 19.5 (the DIP value), landing on line 500*29.25/19.5 = line 750.
    IDWriteFontCollection* coll = nullptr;
    IDWriteFontFamily*     family2 = nullptr;
    IDWriteFont*           font = nullptr;
    DWRITE_FONT_METRICS    metrics{};
    if (SUCCEEDED(m_fmt->GetFontCollection(&coll)) && coll) {
        UINT32 idx = 0; BOOL exists = FALSE;
        if (SUCCEEDED(coll->FindFamilyName(m_fontFamily.c_str(), &idx, &exists)) && exists) {
            coll->GetFontFamily(idx, &family2);
            if (family2) {
                family2->GetFirstMatchingFont(DWRITE_FONT_WEIGHT_NORMAL,
                    DWRITE_FONT_STRETCH_NORMAL, DWRITE_FONT_STYLE_NORMAL, &font);
                if (font) {
                    font->GetMetrics(&metrics);
                    float scale = sizeInDip / static_cast<float>(metrics.designUnitsPerEm);
                    // Compute line height in DWrite DIPs — the same coordinate space D2D
                    // uses for drawing.  Do NOT multiply by m_dpiScale here; doing so would
                    // make lines 2x too tall on a 200% display because D2D already converts
                    // DIPs → physical pixels when blitting to the HWND.
                    m_autoLineH = (metrics.ascent + metrics.descent + metrics.lineGap) * scale;
                    font->Release();
                }
                family2->Release();
            }
        }
        coll->Release();
    }

    if (m_autoLineH < 1.0f) m_autoLineH = 19.5f; // fallback (DIPs)

    // Advance widths in DIPs (same coordinate space as D2D drawing). DWrite metrics are already DIPs.
    auto advance = [&](wchar_t ch) -> float {
        float w = 0.0f;
        IDWriteTextLayout* probe = nullptr;
        if (s_dwriteFactory && SUCCEEDED(s_dwriteFactory->CreateTextLayout(&ch, 1, m_fmt, 10000.0f, 1000.0f, &probe)) && probe) {
            DWRITE_TEXT_METRICS tm{};
            if (SUCCEEDED(probe->GetMetrics(&tm)))
                w = tm.widthIncludingTrailingWhitespace > 0.0f ? tm.widthIncludingTrailingWhitespace : tm.width;
            probe->Release();
        }
        return w;
    };
    m_charWidth = advance(L'M');
    if (m_charWidth < 1.0f) m_charWidth = sizeInDip * 0.6f; // fallback estimate (DIPs)
    m_spaceWidth = advance(L' ');
    if (m_spaceWidth < 0.5f) m_spaceWidth = m_charWidth;
    // The column * m_charWidth shortcuts are only valid when narrow and wide glyphs share one advance. With a
    // proportional font (the default Clear Sans) they would draw the caret and selection far from the real text.
    const float narrow = advance(L'i');
    m_monospace = std::fabs(narrow - m_charWidth) < 0.01f && std::fabs(m_spaceWidth - m_charWidth) < 0.01f;

    ClearLineCache();
    return S_OK;
}

void EditorRenderer::SetLineHeight(float heightPx)
{
    m_lineHeight = heightPx; // 0 = use m_autoLineH
    ClearLineCache();
}

void EditorRenderer::SetTheme(const EditorTheme& theme)
{
    m_theme = theme;
    RebuildBrushes();
}

void EditorRenderer::SetGutterWidth(int px)
{
    m_gutterWidth = px;
}

void EditorRenderer::RebuildBrushes()
{
    if (!m_rt) return;
    auto rel = [](ID2D1SolidColorBrush*& p) { if (p) { p->Release(); p = nullptr; } };
    rel(m_brFg); rel(m_brBg); rel(m_brLnFg); rel(m_brLnBg); rel(m_brSel); rel(m_brCar); rel(m_brBracketFill); rel(m_brBracketLine); rel(m_brGuide);
    rel(m_brStickyBg); rel(m_brStickyBrd); rel(m_brStickyTxt);
    rel(m_brKeyword); rel(m_brString); rel(m_brNumber); rel(m_brComment);
    rel(m_brWhitespace); rel(m_brActiveGuide);

    m_rt->CreateSolidColorBrush(m_theme.foreground,   &m_brFg);
    m_rt->CreateSolidColorBrush(m_theme.background,   &m_brBg);
    m_rt->CreateSolidColorBrush(m_theme.lineNumFg,    &m_brLnFg);
    m_rt->CreateSolidColorBrush(m_theme.lineNumBg,    &m_brLnBg);
    m_rt->CreateSolidColorBrush(m_theme.selection,    &m_brSel);
    m_rt->CreateSolidColorBrush(m_theme.caret,        &m_brCar);
    m_rt->CreateSolidColorBrush(m_theme.bracketFill,  &m_brBracketFill);
    m_rt->CreateSolidColorBrush(m_theme.bracketLine,  &m_brBracketLine);
    m_rt->CreateSolidColorBrush(m_theme.indentGuide,  &m_brGuide);
    m_rt->CreateSolidColorBrush(m_theme.stickyBg,     &m_brStickyBg);
    m_rt->CreateSolidColorBrush(m_theme.stickyBorder, &m_brStickyBrd);
    m_rt->CreateSolidColorBrush(m_theme.stickyText,   &m_brStickyTxt);
    
    m_rt->CreateSolidColorBrush(m_theme.keyword,      &m_brKeyword);
    m_rt->CreateSolidColorBrush(m_theme.string,       &m_brString);
    m_rt->CreateSolidColorBrush(m_theme.number,       &m_brNumber);
    m_rt->CreateSolidColorBrush(m_theme.comment,      &m_brComment);
    m_rt->CreateSolidColorBrush(m_theme.whitespace,   &m_brWhitespace);
    m_rt->CreateSolidColorBrush(m_theme.activeGuide,  &m_brActiveGuide);
}

// ── Geometry helpers ─────────────────────────────────────────

void EditorRenderer::SetFoldRegions(std::vector<FoldRegion> regions, int lineCount)
{
    m_folds = std::move(regions);
    m_foldAt.assign(lineCount, -1);
    m_hidden.assign(lineCount, 0);
    m_anyFolded = false;
    for (int i = 0; i < (int)m_folds.size(); ++i) {
        const FoldRegion& f = m_folds[i];
        if (f.start < 0 || f.start >= lineCount) continue;
        m_foldAt[f.start] = i;
        if (!f.folded) continue;
        for (int l = f.start + 1; l < f.end && l < lineCount; ++l) { m_hidden[l] = 1; m_anyFolded = true; }
    }
    m_rowOf.clear();
    m_lineOfRow.clear();
    if (m_anyFolded) {
        m_rowOf.assign(lineCount + 1, 0);
        int row = 0;
        for (int l = 0; l < lineCount; ++l) {
            if (m_hidden[l]) { m_rowOf[l] = std::max(0, row - 1); continue; }
            m_rowOf[l] = row;
            m_lineOfRow.push_back(l);
            ++row;
        }
        m_rowOf[lineCount] = row;
    }
    ClearLineCache();
}

int EditorRenderer::RowOfLine(int line) const
{
    if (line < 0) return 0;
    if (!m_anyFolded) return line;
    return line < (int)m_rowOf.size() ? m_rowOf[line] : (int)m_lineOfRow.size();
}

int EditorRenderer::LineOfRow(int row, int lineCount) const
{
    if (lineCount <= 0) return 0;
    if (row < 0) row = 0;
    if (!m_anyFolded) return std::min(row, lineCount - 1);
    return m_lineOfRow.empty() ? 0 : m_lineOfRow[std::min(row, (int)m_lineOfRow.size() - 1)];
}

int EditorRenderer::RowCount(int lineCount) const { return m_anyFolded ? (int)m_lineOfRow.size() : lineCount; }

void EditorRenderer::DrawFoldMarks(int line, float top, float lh)
{
    int ri = FoldRegionAt(line);
    if (ri < 0 || !m_brLnFg) return;
    bool folded = m_folds[ri].folded;
    float cx = static_cast<float>(m_gutterWidth) - 9.0f, cy = top + lh * 0.5f;
    if (folded) {
        m_rt->DrawLine(D2D1::Point2F(cx - 1.5f, cy - 3.5f), D2D1::Point2F(cx + 1.5f, cy), m_brLnFg, 1.2f);
        m_rt->DrawLine(D2D1::Point2F(cx + 1.5f, cy), D2D1::Point2F(cx - 1.5f, cy + 3.5f), m_brLnFg, 1.2f);
    } else {
        m_rt->DrawLine(D2D1::Point2F(cx - 3.5f, cy - 1.5f), D2D1::Point2F(cx, cy + 1.5f), m_brLnFg, 1.2f);
        m_rt->DrawLine(D2D1::Point2F(cx, cy + 1.5f), D2D1::Point2F(cx + 3.5f, cy - 1.5f), m_brLnFg, 1.2f);
    }
}

float EditorRenderer::LineTop(int line, double scrollOffsetPx) const
{
    float lh = (m_lineHeight > 0.0f) ? m_lineHeight : m_autoLineH;
    return PaddingTop() + RowOfLine(line) * lh - static_cast<float>(scrollOffsetPx);
}

D2D1_RECT_F EditorRenderer::LineRect(int line, double scrollOffsetPx) const
{
    float lh  = (m_lineHeight > 0.0f) ? m_lineHeight : m_autoLineH;
    float top = LineTop(line, scrollOffsetPx);
    float left = static_cast<float>(m_gutterWidth) + PaddingLeft();
    return D2D1::RectF(left, top,
                       static_cast<float>(m_width),
                       top + lh);
}

D2D1_RECT_F EditorRenderer::GutterRect(int line, double scrollOffsetPx) const
{
    float lh  = (m_lineHeight > 0.0f) ? m_lineHeight : m_autoLineH;
    float top = LineTop(line, scrollOffsetPx);
    return D2D1::RectF(0.0f, top, static_cast<float>(m_gutterWidth), top + lh);
}

float EditorRenderer::TextAreaWidth() const
{
    return static_cast<float>(m_width) - m_gutterWidth - PaddingLeft();
}

// ── Main render ──────────────────────────────────────────────

void EditorRenderer::Render(const EditorDocument& doc,
                            double scrollOffsetPx,
                            bool   caretVisible,
                            bool   isScrolling)
{
    if (!m_rt || !m_fmt) return;

    HRESULT hr = CreateDeviceResources(m_hwnd);
    if (FAILED(hr)) return;

    m_rt->BeginDraw();

    DrawBackground();
    DrawGutter(doc, scrollOffsetPx);
    if (m_indentGuidesEnabled) DrawIndentGuides(doc, scrollOffsetPx);
    DrawSelection(doc, scrollOffsetPx);
    DrawBracketMatch(doc, scrollOffsetPx);
    DrawWhitespace(doc, scrollOffsetPx);
    DrawText(doc, scrollOffsetPx);
    if (caretVisible) DrawCaret(doc, scrollOffsetPx);

    // Draw Sticky Scroll overlay on top of scrolled content
    if (m_stickyScrollEnabled) DrawStickyScroll(doc, scrollOffsetPx);

    hr = m_rt->EndDraw();
    if (hr == D2DERR_RECREATE_TARGET) {
        // Device lost — release and recreate next paint.
        ReleaseDeviceResources();
    }
}

void EditorRenderer::DrawBackground()
{
    m_rt->Clear(m_theme.background);

    // Gutter background (slightly different shade handled via lineNumBg brush).
    D2D1_RECT_F gutterRect = D2D1::RectF(
        0.0f, 0.0f,
        static_cast<float>(m_gutterWidth),
        static_cast<float>(m_height));
    m_rt->FillRectangle(gutterRect, m_brLnBg);
}

void EditorRenderer::DrawGutter(const EditorDocument& doc, double scrollOffsetPx)
{
    if (!m_gutterWidth || !m_brLnFg || !m_fmt) return;

    float lh  = (m_lineHeight > 0.0f) ? m_lineHeight : m_autoLineH;
    int lineCount = doc.GetLineCount();
    int firstLine = LineOfRow(std::max(0, static_cast<int>((scrollOffsetPx - PaddingTop()) / lh)), lineCount);
    int lastLine  = LineOfRow(static_cast<int>((scrollOffsetPx + m_height - PaddingTop()) / lh) + 1, lineCount);

    const bool foldable = !m_folds.empty();
    for (int i = firstLine; i <= lastLine; ++i) {
        if (IsLineHidden(i)) continue;
        float top = LineTop(i, scrollOffsetPx);
        if (top > m_height) break;

        wchar_t buf[16];
        int len = swprintf_s(buf, L"%d", i + 1); // 1-based display

        // Draw number right-aligned in the gutter, with 4px right margin.
        D2D1_RECT_F r = D2D1::RectF(0.0f, top, static_cast<float>(m_gutterWidth) - (foldable ? 16.0f : 4.0f), top + lh);
        m_fmt->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_TRAILING);
        m_rt->DrawTextW(buf, len, m_fmt, r, m_brLnFg,
                        D2D1_DRAW_TEXT_OPTIONS_CLIP);
        m_fmt->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_LEADING);
        if (foldable) DrawFoldMarks(i, top, lh);
    }
}

void EditorRenderer::SetReadingDirectionRtl(bool rtl)
{
    if (m_rtl == rtl) return;
    m_rtl = rtl;
    if (m_fmt) {
        m_fmt->SetReadingDirection(rtl ? DWRITE_READING_DIRECTION_RIGHT_TO_LEFT
                                       : DWRITE_READING_DIRECTION_LEFT_TO_RIGHT);
    }
    // Every cached layout was shaped in the old direction.
    InvalidateLayoutCache();
}

void EditorRenderer::DrawSelection(const EditorDocument& doc, double scrollOffsetPx)
{
    if (!m_brSel) return;
    DrawSelectionRange(doc, std::min(doc.selStart, doc.selEnd),
                            std::max(doc.selStart, doc.selEnd), scrollOffsetPx);
    for (const auto& c : doc.extraCarets)
        DrawSelectionRange(doc, std::min(c.start, c.end),
                                std::max(c.start, c.end), scrollOffsetPx);
}

void EditorRenderer::DrawSelectionRange(const EditorDocument& doc, int lo, int hi, double scrollOffsetPx)
{
    if (!m_brSel) return;
    if (lo == hi) return; // no selection

    float lh      = (m_lineHeight > 0.0f) ? m_lineHeight : m_autoLineH;
    float textLeft = static_cast<float>(m_gutterWidth) + PaddingLeft();

    int startLine, startCol, endLine, endCol;
    doc.OffsetToLineCol(lo, startLine, startCol);
    doc.OffsetToLineCol(hi, endLine,   endCol);

    // Fast monospace path: column→x via m_charWidth + tab stops.
    // This removes per-line CreateTextLayout (≈50 allocs/frame) which was
    // the dominant CPU cost at 120-240 fps.  Layout allocs do heap + bidi
    // + font fallback per line — far too heavy for a per-frame hot path.
    // The fast column→x path walks characters left to right from textLeft, so
    // it is only correct in a left-to-right paragraph.  RTL always measures
    // through DWrite, which knows where the line actually starts.
    const bool useFast = m_monospace && m_charWidth > 1.0f && !m_rtl;
    const float tabW = m_indentSize * m_charWidth;

    auto colToXFast = [&](std::wstring_view line, int col) -> float {
        // Clamp col to line length.
        int len = static_cast<int>(line.size());
        if (col > len) col = len;
        if (col <= 0) return textLeft;
        float x = textLeft;
        for (int i = 0; i < col; ++i) {
            wchar_t c = line[i];
            if (c == L'\t') {
                // Snap to next tab stop (multiples of tabW from textLeft).
                float off = x - textLeft;
                // Avoid fp wobble: add tiny epsilon before ceil.
                float next = std::ceil((off + 0.01f) / tabW) * tabW;
                if (next <= off) next = off + tabW;
                x = textLeft + next;
            } else {
                x += m_charWidth;
            }
        }
        return x;
    };

    for (int line = startLine; line <= endLine; ++line) {
        if (IsLineHidden(line)) continue;
        float top  = LineTop(line, scrollOffsetPx);
        if (top > m_height) break;
        if (top + lh < 0.0f) continue; // above viewport (fast scroll)

        std::wstring_view content = doc.GetLineView(line);
        float lineW = static_cast<float>(m_width) - textLeft;

        float x0 = textLeft;
        float x1 = static_cast<float>(m_width);

        // Per-line wide-char check: CJK/emoji need DWrite's shaping,
        // fast monospace would misplace them.  Scanning is ~nanoseconds
        // vs ~microseconds for a layout alloc, so we keep fast path for
        // the 99% ASCII-code case and only fallback when actually needed.
        bool hasWide = false;
        if (useFast && !content.empty()) {
            for (wchar_t c : content) { if (c > 127) { hasWide = true; break; } }
        }
        bool fastForLine = useFast && !hasWide;

        if (fastForLine) {
            if (line == startLine) x0 = colToXFast(content, startCol);
            if (line == endLine)   x1 = colToXFast(content, endCol);
        } else {
            // DWrite layout: proportional fonts (the default Clear Sans), unknown
            // charWidth or wide chars. Avoid string copy via view.
            IDWriteTextLayout* layout = nullptr;
            const wchar_t* txt = content.empty() ? L" " : content.data();
            UINT32 txtLen = content.empty() ? 1u : static_cast<UINT32>(content.size());
            if (SUCCEEDED(s_dwriteFactory->CreateTextLayout(txt, txtLen, m_fmt, lineW, lh, &layout)) && layout) {
                auto measureX = [&](int col) -> float {
                    DWRITE_HIT_TEST_METRICS htm{};
                    float px = 0.0f, py = 0.0f;
                    layout->HitTestTextPosition(
                        static_cast<UINT32>(std::min(col, static_cast<int>(content.size()))),
                        FALSE, &px, &py, &htm);
                    return textLeft + px;
                };
                if (line == startLine) x0 = measureX(startCol);
                if (line == endLine)   x1 = measureX(endCol);
                layout->Release();
            }
        }

        // In a right-to-left paragraph the start column measures to the right
        // of the end column, which would make an inverted rectangle that D2D
        // draws as nothing.
        if (x0 > x1) std::swap(x0, x1);
        D2D1_RECT_F selRect = D2D1::RectF(x0, top, x1, top + lh);
        m_rt->FillRectangle(selRect, m_brSel);
    }
}

int EditorRenderer::LeadingIndentColumns(const EditorDocument& doc, int line) const
{
    if (line < 0 || line >= doc.GetLineCount()) return 0;
    std::wstring_view content = doc.GetLineView(line);

    // Blank (whitespace-only) line: inherit indent from surrounding context,
    // matching whichever neighbor is shallower so the guide doesn't imply a
    // nesting level the blank line doesn't actually belong to.
    bool isBlank = content.find_first_not_of(L" \t\r\n") == std::wstring_view::npos;
    if (isBlank) {
        int prev = -1, next = -1;
        for (int l = line - 1; l >= 0 && l >= line - 15; --l) {
            std::wstring_view c = doc.GetLineView(l);
            if (c.find_first_not_of(L" \t\r\n") != std::wstring_view::npos) { prev = doc.GetLeadingIndentColumns(l, m_indentSize); break; }
        }
        int lineCount = doc.GetLineCount();
        for (int l = line + 1; l < lineCount && l <= line + 15; ++l) {
            std::wstring_view c = doc.GetLineView(l);
            if (c.find_first_not_of(L" \t\r\n") != std::wstring_view::npos) { next = doc.GetLeadingIndentColumns(l, m_indentSize); break; }
        }
        if (prev < 0 && next < 0) return 0;
        if (prev < 0) return next;
        if (next < 0) return prev;
        return std::min(prev, next);
    }

    return doc.GetLeadingIndentColumns(line, m_indentSize);
}

void EditorRenderer::DrawIndentGuides(const EditorDocument& doc, double scrollOffsetPx)
{
    if (!m_brGuide || !m_rt || m_charWidth <= 0.0f) return;

    float lh = (m_lineHeight > 0.0f) ? m_lineHeight : m_autoLineH;
    float left = static_cast<float>(m_gutterWidth) + PaddingLeft();
    float clientH = static_cast<float>(m_height);

    // Only iterate lines actually visible on screen — same visible-range
    // math DrawText/DrawGutter use, so guides never fall out of sync with
    // scrolling and stay cheap even on huge files.
    int firstLine = LineOfRow((std::max)(0, static_cast<int>(scrollOffsetPx / lh) - 1), doc.GetLineCount());
    int lastLine  = LineOfRow(static_cast<int>((scrollOffsetPx + clientH) / lh) + 1, doc.GetLineCount());

    int caretLine, caretCol;
    doc.OffsetToLineCol(doc.selEnd, caretLine, caretCol);
    int activeLevel = LeadingIndentColumns(doc, caretLine) / m_indentSize;

    for (int line = firstLine; line <= lastLine; ++line) {
        if (IsLineHidden(line)) continue;
        int cols = LeadingIndentColumns(doc, line);
        int levels = cols / m_indentSize;
        if (levels <= 0) continue;

        float top = LineTop(line, scrollOffsetPx);
        float bottom = top + lh;
        if (bottom < 0.0f || top > clientH) continue;

        for (int lvl = 1; lvl <= levels; ++lvl) {
            float x = left + (lvl - 1) * m_indentSize * m_spaceWidth;
            ID2D1SolidColorBrush* brush = (m_brActiveGuide && lvl == activeLevel) ? m_brActiveGuide : m_brGuide;
            m_rt->DrawLine(D2D1::Point2F(x, top), D2D1::Point2F(x, bottom), brush, 1.0f);
        }
    }
}

void EditorRenderer::DrawText(const EditorDocument& doc, double scrollOffsetPx)
{
    if (!m_brFg || !m_fmt) return;

    float lh  = (m_lineHeight > 0.0f) ? m_lineHeight : m_autoLineH;
    int lineCount = doc.GetLineCount();
    int firstLine = LineOfRow(std::max(0, static_cast<int>((scrollOffsetPx - PaddingTop()) / lh)), lineCount);
    int lastLine  = LineOfRow(static_cast<int>((scrollOffsetPx + m_height - PaddingTop()) / lh) + 1, lineCount);

    float textLeft = static_cast<float>(m_gutterWidth) + PaddingLeft();
    float layoutW = static_cast<float>(m_width) - textLeft;

    for (int i = firstLine; i <= lastLine; ++i) {
        if (IsLineHidden(i)) continue;
        float top = LineTop(i, scrollOffsetPx);
        if (top > m_height) break;
        if (top + lh < 0.0f) continue; // above viewport (fast scroll)

        std::wstring_view content = doc.GetLineView(i);
        if (content.empty()) continue;

        // Use cached layout for ~10x less CPU at 200fps.  First frame
        // shapes the line, subsequent scroll frames just blit the glyphs.
        // Cache is invalidated on text/font/size/width changes.
        if (IDWriteTextLayout* layout = GetOrCreateLayout(i, content, layoutW, lh)) {
            D2D1_POINT_2F origin = D2D1::Point2F(textLeft, top);
            m_rt->DrawTextLayout(origin, layout, m_brFg, D2D1_DRAW_TEXT_OPTIONS_CLIP);
            int fr = FoldRegionAt(i);
            if (fr >= 0 && m_folds[fr].folded && m_brGuide) {
                // The folded lines are represented by a small "..." chip after the header text.
                DWRITE_TEXT_METRICS tm{};
                layout->GetMetrics(&tm);
                float x = textLeft + tm.widthIncludingTrailingWhitespace + 6.0f;
                D2D1_ROUNDED_RECT chip = D2D1::RoundedRect(D2D1::RectF(x, top + 3.0f, x + 24.0f, top + lh - 3.0f), 3.0f, 3.0f);
                m_rt->FillRoundedRectangle(chip, m_brGuide);
                D2D1_RECT_F tr = D2D1::RectF(x, top, x + 24.0f, top + lh);
                m_fmt->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_CENTER);
                m_rt->DrawTextW(L"\u2026", 1, m_fmt, tr, m_brFg, D2D1_DRAW_TEXT_OPTIONS_CLIP);
                m_fmt->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_LEADING);
            }
        } else {
            // Fallback (should be rare): direct draw.
            D2D1_RECT_F r = D2D1::RectF(textLeft, top, static_cast<float>(m_width), top + lh);
            m_rt->DrawTextW(content.data(), static_cast<UINT32>(content.size()),
                            m_fmt, r, m_brFg, D2D1_DRAW_TEXT_OPTIONS_CLIP);
        }
    }
}

void EditorRenderer::DrawWhitespace(const EditorDocument& doc, double scrollOffsetPx)
{
    if (!m_brWhitespace || doc.selStart == doc.selEnd) return;

    int lo = std::min(doc.selStart, doc.selEnd);
    int hi = std::max(doc.selStart, doc.selEnd);

    float lh  = (m_lineHeight > 0.0f) ? m_lineHeight : m_autoLineH;
    int firstLine, lastLine;
    int startLine, startCol, endLine, endCol;
    doc.OffsetToLineCol(lo, startLine, startCol);
    doc.OffsetToLineCol(hi, endLine, endCol);

    int viewFirst = LineOfRow(std::max(0, static_cast<int>((scrollOffsetPx - PaddingTop()) / lh)), doc.GetLineCount());
    int viewLast  = LineOfRow(static_cast<int>((scrollOffsetPx + m_height - PaddingTop()) / lh) + 1, doc.GetLineCount());

    firstLine = std::max(startLine, viewFirst);
    lastLine  = std::min(endLine, viewLast);

    float textLeft = static_cast<float>(m_gutterWidth) + PaddingLeft();
    float layoutW = static_cast<float>(m_width) - textLeft;

    for (int i = firstLine; i <= lastLine; ++i) {
        if (IsLineHidden(i)) continue;
        float top = LineTop(i, scrollOffsetPx);
        if (top > m_height) break;
        if (top + lh < 0.0f) continue;

        std::wstring_view content = doc.GetLineView(i);
        if (content.empty()) continue;

        int lineStartCol = (i == startLine) ? startCol : 0;
        int lineEndCol   = (i == endLine) ? endCol : static_cast<int>(content.size());
        lineEndCol = std::min(lineEndCol, static_cast<int>(content.size()));

        if (lineStartCol >= lineEndCol) continue;

        IDWriteTextLayout* layout = GetOrCreateLayout(i, content, layoutW, lh);
        if (!layout) continue;

        const wchar_t middot[2] = L"\u00B7";

        for (int col = lineStartCol; col < lineEndCol; ++col) {
            if (content[col] == L' ') {
                float px = 0.0f, py = 0.0f;
                DWRITE_HIT_TEST_METRICS htm{};
                layout->HitTestTextPosition(static_cast<UINT32>(col), FALSE, &px, &py, &htm);
                
                D2D1_RECT_F r = D2D1::RectF(textLeft + px, top, textLeft + px + m_charWidth, top + lh);
                m_rt->DrawTextW(middot, 1, m_fmt, r, m_brWhitespace, D2D1_DRAW_TEXT_OPTIONS_CLIP);
            }
        }
    }
}

void EditorRenderer::DrawCaret(const EditorDocument& doc, double scrollOffsetPx)
{
    if (!m_brCar) return;
    DrawCaretAt(doc, doc.selEnd, scrollOffsetPx);
    for (const auto& c : doc.extraCarets)
        DrawCaretAt(doc, c.end, scrollOffsetPx);
}

float EditorRenderer::ColumnX(const EditorDocument& doc, int line, int col, float lh) const
{
    float textLeft = static_cast<float>(m_gutterWidth) + PaddingLeft();
    // Fast path for monospace fonts: col * charWidth with tab stops, avoiding a per-frame CreateTextLayout. Proportional
    // fonts (including the default Clear Sans) and lines with wide characters are measured through DWrite below.
    float x = textLeft;
    std::wstring_view content = doc.GetLineView(line);
    bool hasWide = false;
    for (wchar_t c : content) if (c > 127) { hasWide = true; break; }
    if (m_monospace && m_charWidth > 1.0f && !hasWide && !m_rtl) {
        int len = static_cast<int>(content.size());
        int targetCol = std::min(col, len);
        const float tabW = m_indentSize * m_charWidth;
        for (int i = 0; i < targetCol; ++i) {
            wchar_t c = content[i];
            if (c == L'\t') {
                float off = x - textLeft;
                float next = std::ceil((off + 0.01f) / tabW) * tabW;
                if (next <= off) next = off + tabW;
                x = textLeft + next;
            } else {
                x += m_charWidth;
            }
        }
        // a column past the end of the text keeps counting cells
        if (col > len) x += (col - len) * m_charWidth;
    } else if (!content.empty()) {
        // Proportional font, unknown charWidth, or a line with wide chars (CJK/emoji).
        float lineW = static_cast<float>(m_width) - textLeft;
        IDWriteTextLayout* layout = nullptr;
        if (SUCCEEDED(s_dwriteFactory->CreateTextLayout(
                content.data(), static_cast<UINT32>(content.size()),
                m_fmt, lineW, lh, &layout)) && layout) {
            DWRITE_HIT_TEST_METRICS htm{};
            float cx = 0.0f, cy = 0.0f;
            layout->HitTestTextPosition(
                static_cast<UINT32>(std::min(col, static_cast<int>(content.size()))),
                FALSE, &cx, &cy, &htm);
            x = textLeft + cx;
            layout->Release();
        }
    }
    return x;
}

// The bracket next to the caret (before or after it, as in VS Code) and its partner get a box, so the pair is easy to see.
static bool FindBracketPair(const EditorDocument& doc, int caret, int& a, int& b)
{
    const std::wstring& t = doc.GetText();
    const int n = static_cast<int>(t.size());
    auto isOpen  = [](wchar_t c) { return c == L'(' || c == L'[' || c == L'{'; };
    auto isClose = [](wchar_t c) { return c == L')' || c == L']' || c == L'}'; };
    auto partner = [](wchar_t c) -> wchar_t {
        switch (c) { case L'(': return L')'; case L')': return L'('; case L'[': return L']'; case L']': return L'[';
                     case L'{': return L'}'; case L'}': return L'{'; default: return 0; }
    };
    int pos = -1;
    if (caret >= 0 && caret < n && (isOpen(t[caret]) || isClose(t[caret]))) pos = caret;
    else if (caret > 0 && caret <= n && (isOpen(t[caret - 1]) || isClose(t[caret - 1]))) pos = caret - 1;
    if (pos < 0) return false;

    const wchar_t c = t[pos], p = partner(c);
    const int kMaxScan = 200000;   // a runaway scan on a huge file must not stall painting
    int depth = 0;
    if (isOpen(c)) {
        for (int i = pos, steps = 0; i < n && steps < kMaxScan; ++i, ++steps) {
            if (t[i] == c) ++depth;
            else if (t[i] == p && --depth == 0) { a = pos; b = i; return true; }
        }
    } else {
        for (int i = pos, steps = 0; i >= 0 && steps < kMaxScan; --i, ++steps) {
            if (t[i] == c) ++depth;
            else if (t[i] == p && --depth == 0) { a = i; b = pos; return true; }
        }
    }
    return false;
}

void EditorRenderer::DrawBracketMatch(const EditorDocument& doc, double scrollOffsetPx)
{
    if (!m_brBracketFill || !m_brBracketLine) return;
    if (doc.selStart != doc.selEnd) return;   // with a selection the brackets are just text
    int a, b;
    if (!FindBracketPair(doc, doc.selEnd, a, b)) return;

    float lh = (m_lineHeight > 0.0f) ? m_lineHeight : m_autoLineH;
    for (int off : { a, b }) {
        int line, col;
        doc.OffsetToLineCol(off, line, col);
        if (IsLineHidden(line)) continue;
        float top = LineTop(line, scrollOffsetPx);
        if (top > m_height || top + lh < 0.0f) continue;
        float x0 = ColumnX(doc, line, col, lh);
        float x1 = ColumnX(doc, line, col + 1, lh);
        if (x1 <= x0) x1 = x0 + (m_charWidth > 1.0f ? m_charWidth : 8.0f);
        D2D1_RECT_F r = D2D1::RectF(x0, top + 1.0f, x1, top + lh - 1.0f);
        m_rt->FillRectangle(r, m_brBracketFill);
        m_rt->DrawRectangle(r, m_brBracketLine, 1.0f);
    }
}

void EditorRenderer::DrawCaretAt(const EditorDocument& doc, int offset, double scrollOffsetPx)
{
    if (!m_brCar) return;

    int line, col;
    doc.OffsetToLineCol(offset, line, col);

    float lh      = (m_lineHeight > 0.0f) ? m_lineHeight : m_autoLineH;
    float top     = LineTop(line, scrollOffsetPx);
    // Off-screen carets are common once there are many of them; skip the
    // column measurement entirely rather than letting D2D clip it away.
    if (top > m_height || top + lh < 0.0f) return;
    float textLeft = static_cast<float>(m_gutterWidth) + PaddingLeft();

    float caretX = ColumnX(doc, line, col, lh);
    if (m_rtl && doc.GetLineView(line).empty()) {
        // Empty line, right-to-left: the caret belongs at the start of the
        // line, which is its right edge.
        caretX = static_cast<float>(m_width) - kCaretWidth;
    }

    D2D1_RECT_F caretRect = D2D1::RectF(caretX, top, caretX + kCaretWidth, top + lh);
    m_rt->FillRectangle(caretRect, m_brCar);
}

// ── Hit testing ──────────────────────────────────────────────

int EditorRenderer::HitTest(const EditorDocument& doc,
                             double scrollOffsetPx,
                             float x, float y,
                             int* outLine, int* outCol) const
{
    float lh      = (m_lineHeight > 0.0f) ? m_lineHeight : m_autoLineH;
    float textLeft = static_cast<float>(m_gutterWidth) + PaddingLeft();

    // Convert y → line index.
    int row = static_cast<int>((y - PaddingTop() + scrollOffsetPx) / lh);
    int line = LineOfRow(std::max(0, row), doc.GetLineCount());

    // Convert x → column within line using DWrite hit-test.
    std::wstring content = doc.GetLineContent(line);
    int col = 0;

    if (!content.empty() && s_dwriteFactory) {
        IDWriteTextLayout* layout = nullptr;
        float lineW = static_cast<float>(m_width) - textLeft;
        if (SUCCEEDED(s_dwriteFactory->CreateTextLayout(
                content.c_str(), static_cast<UINT32>(content.size()),
                m_fmt, lineW, lh, &layout))) {
            BOOL isTrailing = FALSE, isInside = FALSE;
            DWRITE_HIT_TEST_METRICS htm{};
            layout->HitTestPoint(x - textLeft, 0.0f, &isTrailing, &isInside, &htm);
            col = static_cast<int>(htm.textPosition);
            if (isTrailing) ++col;
            col = std::clamp(col, 0, static_cast<int>(content.size()));
            layout->Release();
        }
    }

    if (outLine) *outLine = line;
    if (outCol)  *outCol  = col;

    return doc.LineColToOffset(line, col);
}

// ── Sticky Scroll implementation ─────────────────────────────

std::vector<int> EditorRenderer::GetStickyLines(const EditorDocument& doc, double scrollOffsetPx) const
{
    std::vector<int> sticky;
    float lh = (m_lineHeight > 0.0f) ? m_lineHeight : m_autoLineH;
    int firstVisibleRow = static_cast<int>((scrollOffsetPx - PaddingTop()) / lh);
    if (firstVisibleRow <= 0 || firstVisibleRow >= RowCount(doc.GetLineCount())) return sticky;
    int firstVisibleLine = LineOfRow(firstVisibleRow, doc.GetLineCount());
    if (firstVisibleLine <= 0) return sticky;

    int currentIndent = LeadingIndentColumns(doc, firstVisibleLine);

    // Scan backwards up to 3 parent scopes (lines with strictly less indentation)
    // Bound scan to 200 lines max for instant response
    int maxLookback = std::max(0, firstVisibleLine - 200);
    for (int i = firstVisibleLine - 1; i >= maxLookback && sticky.size() < 3; --i) {
        std::wstring_view line = doc.GetLineView(i);
        bool hasNonSpace = false;
        for (wchar_t c : line) {
            if (c != L' ' && c != L'\t' && c != L'\r' && c != L'\n') { hasNonSpace = true; break; }
        }
        if (!hasNonSpace) continue; // skip blank lines

        int indent = LeadingIndentColumns(doc, i);
        if (indent < currentIndent) {
            sticky.insert(sticky.begin(), i);
            currentIndent = indent;
        }
        if (indent == 0) break; // reached global scope
    }

    return sticky;
}

void EditorRenderer::DrawStickyScroll(const EditorDocument& doc, double scrollOffsetPx)
{
    if (!m_rt || !m_fmt || !m_brStickyBg || !m_brStickyBrd || !m_brStickyTxt) return;

    std::vector<int> sticky = GetStickyLines(doc, scrollOffsetPx);
    if (sticky.empty()) return;

    float lh = (m_lineHeight > 0.0f) ? m_lineHeight : m_autoLineH;
    float totalH = static_cast<float>(sticky.size()) * lh;
    float textLeft = static_cast<float>(m_gutterWidth) + PaddingLeft();
    float width = static_cast<float>(m_width);

    // 1. Draw elevated background across the entire sticky header (gutter + text area)
    D2D1_RECT_F bgRect = D2D1::RectF(0.0f, 0.0f, width, totalH);
    m_rt->FillRectangle(bgRect, m_brStickyBg);

    // 2. Draw each sticky header row
    for (size_t idx = 0; idx < sticky.size(); ++idx) {
        int lineIdx = sticky[idx];
        float rowTop = static_cast<float>(idx) * lh;
        float rowBot = rowTop + lh;

        // Line number in gutter
        wchar_t buf[16];
        int len = swprintf_s(buf, L"%d", lineIdx + 1);
        D2D1_RECT_F gutR = D2D1::RectF(0.0f, rowTop, static_cast<float>(m_gutterWidth) - 4.0f, rowBot);
        m_fmt->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_TRAILING);
        m_rt->DrawTextW(buf, len, m_fmt, gutR, m_brLnFg, D2D1_DRAW_TEXT_OPTIONS_CLIP);
        m_fmt->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_LEADING);

        // Header line content
        std::wstring_view content = doc.GetLineView(lineIdx);
        if (!content.empty()) {
            D2D1_RECT_F textR = D2D1::RectF(textLeft, rowTop, width, rowBot);
            m_rt->DrawTextW(content.data(), static_cast<UINT32>(content.size()),
                            m_fmt, textR, m_brStickyTxt, D2D1_DRAW_TEXT_OPTIONS_CLIP);
        }
    }

    // 3. Draw 1px bottom separator border
    m_rt->DrawLine(D2D1::Point2F(0.0f, totalH), D2D1::Point2F(width, totalH), m_brStickyBrd, 1.0f);
}
