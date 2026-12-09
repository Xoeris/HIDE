#pragma once
#include <Windows.h>
#include <d2d1.h>
#include <dwrite.h>
#include <dwrite_3.h>
#include <stdint.h>
#include <string>
#include <unordered_map>
#include "EditorDocument.h"

// ============================================================
//  EditorRenderer
//  Owns the Direct2D/DirectWrite resources for one editor HWND.
//  All methods must be called from the window's message thread.
// ============================================================

struct EditorTheme {
    D2D1::ColorF background   { 0.122f, 0.122f, 0.122f, 1.0f }; // #1F1F1F
    D2D1::ColorF foreground   { 0.816f, 0.816f, 0.835f, 1.0f }; // #D0D0D5
    D2D1::ColorF lineNumFg    { 0.522f, 0.522f, 0.522f, 1.0f }; // #858585
    D2D1::ColorF lineNumBg    { 0.122f, 0.122f, 0.122f, 1.0f }; // #1F1F1F
    D2D1::ColorF selection    { 0.180f, 0.380f, 0.631f, 0.55f};  // VS-blue semi
    D2D1::ColorF caret        { 1.000f, 1.000f, 1.000f, 1.0f }; // white
    D2D1::ColorF indentGuide  { 1.000f, 1.000f, 1.000f, 0.10f}; // faint white
    D2D1::ColorF stickyBg     { 0.102f, 0.102f, 0.102f, 0.96f}; // #1A1A1A elevated
    D2D1::ColorF stickyBorder { 0.157f, 0.157f, 0.157f, 1.0f }; // #282828 separator
    D2D1::ColorF stickyText   { 0.600f, 0.600f, 0.600f, 1.0f }; // dimmed scope text
    D2D1::ColorF activeGuide  { 0.350f, 0.350f, 0.350f, 1.0f }; // brighter guide
    D2D1::ColorF whitespace   { 1.000f, 1.000f, 1.000f, 0.15f}; // middot color
    D2D1::ColorF keyword      { 0.337f, 0.612f, 0.839f, 1.0f }; // #569CD6
    D2D1::ColorF string       { 0.839f, 0.616f, 0.522f, 1.0f }; // #D69D85
    D2D1::ColorF number       { 0.710f, 0.812f, 0.659f, 1.0f }; // #B5CEA8
    D2D1::ColorF comment      { 0.341f, 0.651f, 0.290f, 1.0f }; // #57A64A
    D2D1::ColorF bracketFill  { 0.750f, 0.850f, 1.000f, 0.22f}; // matching bracket background
    D2D1::ColorF bracketLine  { 0.750f, 0.850f, 1.000f, 0.65f}; // matching bracket outline

    static D2D1::ColorF FromARGB(uint32_t argb) {
        float a = ((argb >> 24) & 0xFF) / 255.0f;
        float r = ((argb >> 16) & 0xFF) / 255.0f;
        float g = ((argb >>  8) & 0xFF) / 255.0f;
        float b = ((argb      ) & 0xFF) / 255.0f;
        return D2D1::ColorF(r, g, b, a);
    }
};

class EditorRenderer {
public:
    EditorRenderer();
    ~EditorRenderer();

    // Call once after HWND is created.
    HRESULT Initialize(HWND hwnd, int width, int height);

    // Update DPI scale factor (call on WM_DPICHANGED).
    // Triggers SetFont recomputation so all pixel metrics stay in physical pixels.
    void SetDpiScale(float scale);

    // Call on WM_SIZE.
    HRESULT Resize(int width, int height);

    // Set font (triggers resource rebuild).
    HRESULT SetFont(const wchar_t* family, float sizePt);
    void    SetLineHeight(float heightPx); // 0 = auto

    void    SetTheme(const EditorTheme& theme);
    void    SetLanguage(int languageId) { m_languageId = languageId; InvalidateLayoutCache(); }
    void    SetGutterWidth(int px);

    // Indentation guides. indentSize = number of spaces per guide level
    // (a tab counts as one indentSize-wide step). Guides are derived from
    // the same line-height/char-width metrics used for text layout, so
    // they cannot drift out of sync with the rendered text.
    void SetIndentGuidesEnabled(bool enabled) { m_indentGuidesEnabled = enabled; }
    void SetIndentSize(int spaces) { m_indentSize = spaces > 0 ? spaces : 4; }

    // Base text direction for the whole document.  Right-to-left flips where
    // a line starts, which column an x coordinate lands in, and where the
    // caret sits — so it changes layout, hit-testing and caret geometry
    // together, not just the visual order of glyphs.
    void SetReadingDirectionRtl(bool rtl);
    bool IsRtl() const { return m_rtl; }

    // Sticky Scroll
    void SetStickyScrollEnabled(bool enabled) { m_stickyScrollEnabled = enabled; }
    bool IsStickyScrollEnabled() const { return m_stickyScrollEnabled; }
    std::vector<int> GetStickyLines(const EditorDocument& doc, double scrollOffsetPx) const;

    // Primary render call — called from WM_PAINT.
    // scrollOffsetPx: current scroll in pixels (can be fractional).
    // caretVisible:   whether to draw the blinking caret this frame.
    // isScrolling:    true during wheel/touchpad glide → skip heavy
    //                 gutter/indent/sticky work for max fps (VS Code does same).
    void Render(const EditorDocument& doc, double scrollOffsetPx, bool caretVisible, bool isScrolling = false);

    // ---- Code folding -------------------------------------------------------------
    // A folded region hides lines start+1 .. end-1 (the closing line stays visible). Everything that turns a line
    // into a pixel row, or a pixel row into a line, goes through RowOfLine()/LineOfRow(), so hidden lines simply
    // take no space. With nothing folded these are the identity and cost one branch.
    struct FoldRegion { int start; int end; int depth; bool folded; };
    void SetFoldRegions(std::vector<FoldRegion> regions, int lineCount);
    const std::vector<FoldRegion>& FoldRegions() const { return m_folds; }
    int  FoldRegionAt(int line) const { return (line >= 0 && line < (int)m_foldAt.size()) ? m_foldAt[line] : -1; }
    bool AnyFolded() const { return m_anyFolded; }
    bool IsLineHidden(int line) const { return m_anyFolded && line >= 0 && line < (int)m_hidden.size() && m_hidden[line]; }
    int  RowOfLine(int line) const;
    int  LineOfRow(int row, int lineCount) const;
    int  RowCount(int lineCount) const;

    // Returns the pixel Y of the top of line 'line' minus scrollOffset.
    float LineTop(int line, double scrollOffsetPx) const;

    // Hit-test: given a pixel (x,y) relative to the client area, return
    // the document offset of the closest character.
    int HitTest(const EditorDocument& doc, double scrollOffsetPx, float x, float y,
                int* outLine, int* outCol) const;

    float LineHeightPx() const { return (m_lineHeight > 0.0f) ? m_lineHeight : m_autoLineH; }
    float CharWidth()    const { return m_charWidth; }
    // True when every ASCII glyph has the same advance, so column * CharWidth() is a valid x position.
    bool  IsMonospace()  const { return m_monospace; }
    // X (DIPs) of a column on a line, measured the way the text is drawn.
    float ColumnX(const EditorDocument& doc, int line, int col, float lh) const;
    int   GutterWidth()  const { return m_gutterWidth; }
    // Padding in D2D DIPs — the same unit as LineTop(), HitTest(), and scroll offsets.
    // These are NOT scaled by DPI because D2D coordinates are DIPs, not physical pixels.
    float PaddingTop()   const { return kPaddingTopRef; }
    float PaddingLeft()  const { return kPaddingLeftRef; }
    // DPI scale factor (physical_px / DIP).  Used only to convert incoming physical
    // WM_SIZE dimensions to DIPs for m_width/m_height, and to convert physical
    // Win32 mouse coordinates to DIPs in EditorView before calling HitTest.
    float DpiScale()     const { return m_dpiScale; }

    // Width of the text area (client width minus gutter and right padding).
    float TextAreaWidth() const;
    float ClientWidth()   const { return static_cast<float>(m_width); }
    float ClientHeight()  const { return static_cast<float>(m_height); }
    void InvalidateLayoutCache();
    // Evicts only the cached layout for a single line, shifting nothing else.
    // Use this on single-line edits (the overwhelming majority of keystrokes)
    // instead of InvalidateLayoutCache() so the other ~N cached visible lines
    // don't get thrown away and re-shaped by DirectWrite every keypress.
    void InvalidateLine(int line);
    
    // Calculates visual line breaks for a given text.
    // Returns a vector of offsets into the string where each visual line begins.
    // The first element is always 0.
    std::vector<int> CalculateWrapPoints(std::wstring_view content, float wrapWidth);

private:
    void ReleaseDeviceResources();
    HRESULT CreateDeviceResources(HWND hwnd);
    void    RebuildBrushes();
    void    RebuildTextFormat();

    // Rendering helpers
    void DrawBackground();
    void DrawGutter(const EditorDocument& doc, double scrollOffsetPx);
    void DrawIndentGuides(const EditorDocument& doc, double scrollOffsetPx);
    void DrawText(const EditorDocument& doc, double scrollOffsetPx);
    // Draw* iterate every caret the document holds; the *Range/*At helpers do
    // the work for one of them.  With a single caret this is exactly the
    // previous behaviour, one call deep.
    void DrawSelection(const EditorDocument& doc, double scrollOffsetPx);
    void DrawSelectionRange(const EditorDocument& doc, int lo, int hi, double scrollOffsetPx);
    void DrawWhitespace(const EditorDocument& doc, double scrollOffsetPx);
    void DrawCaret(const EditorDocument& doc, double scrollOffsetPx);
    void DrawCaretAt(const EditorDocument& doc, int offset, double scrollOffsetPx);
    void DrawBracketMatch(const EditorDocument& doc, double scrollOffsetPx);
    void DrawStickyScroll(const EditorDocument& doc, double scrollOffsetPx);

    // Leading-whitespace column count for a line (tabs expanded to m_indentSize).
    // For blank lines, returns the indent of the nearest non-blank neighbor
    // (matches min of the two neighbors when they differ), or 0 if none found.
    int LeadingIndentColumns(const EditorDocument& doc, int line) const;

    // Geometry helpers
    D2D1_RECT_F LineRect(int line, double scrollOffsetPx) const;
    D2D1_RECT_F GutterRect(int line, double scrollOffsetPx) const;

    // D2D/DWrite factories (module-lifetime singletons via DLL init).
    static ID2D1Factory*   s_d2dFactory;
    static IDWriteFactory* s_dwriteFactory;

public:
    // Registers a font file (ttf/otf) so families inside it can be used by name without being installed.
    static HRESULT AddFontFile(const wchar_t* path);
private:
    static IDWriteFontSetBuilder1* s_fontSetBuilder;
    static IDWriteFontCollection*  s_customFonts;

    // Per-instance device resources
    int                    m_languageId  { 0 };
    ID2D1HwndRenderTarget* m_rt          { nullptr };
    ID2D1SolidColorBrush*  m_brFg        { nullptr }; // foreground text
    ID2D1SolidColorBrush*  m_brBg        { nullptr }; // background fill
    ID2D1SolidColorBrush*  m_brLnFg      { nullptr }; // line number text
    ID2D1SolidColorBrush*  m_brLnBg      { nullptr }; // line number gutter bg
    ID2D1SolidColorBrush*  m_brSel       { nullptr }; // selection
    ID2D1SolidColorBrush*  m_brCar       { nullptr }; // caret
    ID2D1SolidColorBrush*  m_brBracketFill { nullptr }; // matching bracket background
    ID2D1SolidColorBrush*  m_brBracketLine { nullptr }; // matching bracket outline
    ID2D1SolidColorBrush*  m_brGuide     { nullptr }; // indentation guides
    ID2D1SolidColorBrush*  m_brStickyBg  { nullptr }; // sticky scroll background
    ID2D1SolidColorBrush*  m_brStickyBrd { nullptr }; // sticky scroll bottom border
    ID2D1SolidColorBrush*  m_brStickyTxt { nullptr }; // sticky scroll text
    ID2D1SolidColorBrush*  m_brKeyword   { nullptr };
    ID2D1SolidColorBrush*  m_brString    { nullptr };
    ID2D1SolidColorBrush*  m_brNumber    { nullptr };
    ID2D1SolidColorBrush*  m_brComment   { nullptr };
    ID2D1SolidColorBrush*  m_brWhitespace{ nullptr };
    ID2D1SolidColorBrush*  m_brActiveGuide{ nullptr };

    // DWrite resources
    IDWriteTextFormat*     m_fmt   { nullptr };

    // High-fps line layout cache — DrawText previously created 50
    // IDWriteTextLayouts per frame (≈10k/sec at 200fps) → heap + shaping
    // was the dominant jank source after the timer fix.  Cache one layout
    // per line, rebuilt only when that line's text / width / font changes.
    // LRU capped to 500 entries to avoid 100k-line file blowing up to 100k
    // layouts (was vector sized to max line index → 500 MB + resize stalls).
    struct CacheEntry { IDWriteTextLayout* layout {nullptr}; std::wstring text; float width {0}; float height {0}; uint64_t tick {0}; };
    std::unordered_map<int, CacheEntry> m_lineCache;
    uint64_t m_cacheTick {0};
    static constexpr size_t kMaxCacheSize = 512;
    float m_lineCacheWidth  { 0.0f };
    float m_lineCacheHeight { 0.0f };
    void ClearLineCache();
    IDWriteTextLayout* GetOrCreateLayout(int line, std::wstring_view content, float width, float height);

    std::vector<FoldRegion> m_folds;
    std::vector<int>        m_foldAt;     // line -> index into m_folds (or -1)
    std::vector<char>       m_hidden;     // line -> hidden by a fold
    std::vector<int>        m_rowOf;      // line -> visible row (a hidden line takes its header's row)
    std::vector<int>        m_lineOfRow;  // visible row -> line
    bool                    m_anyFolded { false };
    void DrawFoldMarks(int line, float top, float lh);

    EditorTheme m_theme;
    std::wstring m_fontFamily { L"Consolas" };
    float        m_fontSizePt { 10.5f };       // pt (DWrite uses pts)
    float        m_lineHeight { 0.0f };        // 0 = auto-computed
    float        m_autoLineH  { 19.5f };       // computed from font metrics
    int          m_gutterWidth{ 52 };
    float        m_charWidth  { 0.0f };        // advance of 'M' (the cell width when the font is monospace)
    float        m_spaceWidth { 0.0f };        // advance of ' ' (indent guides are multiples of it)
    bool         m_monospace  { true };        // false for proportional fonts such as Clear Sans: measure via DWrite
    bool         m_indentGuidesEnabled { true };
    int          m_indentSize { 4 };
    bool         m_rtl        { false };
    bool         m_stickyScrollEnabled { true };
    static constexpr float kCaretWidth   = 2.0f;
    // Logical padding values in 96-DPI reference pixels.
    // Used by public PaddingTop()/PaddingLeft() methods to compute physical pixels.
    static constexpr float kPaddingTopRef  = 20.0f;
    static constexpr float kPaddingLeftRef =  8.0f;

    // m_width, m_height: DIP dimensions for D2D coordinate calculations
    //   (physical / m_dpiScale).  All drawing math uses these.
    // m_physWidth, m_physHeight: physical pixel dimensions for D2D target resize.
    int m_width     { 0 };
    int m_height    { 0 };
    int m_physWidth { 0 };
    int m_physHeight{ 0 };
    HWND m_hwnd  { nullptr };
    // DPI scale: physical_px / DIP.  Queried from GetDpiForWindow on Initialize
    // and updated on WM_DPICHANGED via SetDpiScale().
    // IMPORTANT: m_autoLineH and m_charWidth are stored as PLAIN DIPs (not scaled)
    // because D2D's coordinate system is DIPs.  Only m_width/m_height and the
    // mouse coordinate conversion in EditorView use this scale factor.
    float m_dpiScale { 1.0f };

public:
    static HRESULT InitFactories();
    static void    ReleaseFactories();
    static ID2D1Factory* GetD2DFactory() { return s_d2dFactory; }
};
