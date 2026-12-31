// All DirectWrite callbacks are synchronous. The caller owns the analysis
// object and its arrays until both passes over this paragraph have returned.
class Paragraph final : public IDWriteTextAnalysisSource, public IDWriteTextAnalysisSink
{
public:
    const WCHAR* text;
    UINT32 length;
    BYTE direction;
    DWRITE_SCRIPT_ANALYSIS scripts[maxLabel]{};
    BYTE levels[maxLabel]{};

    Paragraph(const WCHAR* value, UINT32 size) : text(value), length(size),
        direction(ubidi_getBaseDirection(reinterpret_cast<const UChar*>(value), size) == UBIDI_RTL) {}

    IFACEMETHOD(QueryInterface)(REFIID iid, void** result) override
    {
        if (iid == __uuidof(IUnknown) || iid == __uuidof(IDWriteTextAnalysisSource))
            *result = static_cast<IDWriteTextAnalysisSource*>(this);
        else if (iid == __uuidof(IDWriteTextAnalysisSink))
            *result = static_cast<IDWriteTextAnalysisSink*>(this);
        else
        {
            *result = nullptr;
            return E_NOINTERFACE;
        }
        AddRef();
        return S_OK;
    }
    IFACEMETHOD_(ULONG, AddRef)() override { return 2; }
    IFACEMETHOD_(ULONG, Release)() override { return 1; }

    IFACEMETHOD(GetTextAtPosition)(UINT32 at, const WCHAR** value, UINT32* size) override
    {
        *value = at < length ? text + at : nullptr;
        *size = at < length ? length - at : 0;
        return S_OK;
    }
    IFACEMETHOD(GetTextBeforePosition)(UINT32 at, const WCHAR** value, UINT32* size) override
    {
        *value = at && at <= length ? text : nullptr;
        *size = at <= length ? at : 0;
        return S_OK;
    }
    IFACEMETHOD_(DWRITE_READING_DIRECTION, GetParagraphReadingDirection)() override
    {
        return direction ? DWRITE_READING_DIRECTION_RIGHT_TO_LEFT : DWRITE_READING_DIRECTION_LEFT_TO_RIGHT;
    }
    IFACEMETHOD(GetLocaleName)(UINT32 at, UINT32* size, const WCHAR** name) override
    {
        *size = at < length ? length - at : 0;
        *name = L"und";
        return S_OK;
    }
    IFACEMETHOD(GetNumberSubstitution)(UINT32 at, UINT32* size, IDWriteNumberSubstitution** value) override
    {
        *size = at < length ? length - at : 0;
        *value = nullptr;
        return S_OK;
    }
    IFACEMETHOD(SetScriptAnalysis)(UINT32 at, UINT32 size, const DWRITE_SCRIPT_ANALYSIS* script) override
    {
        if (at > length || size > length - at) return E_INVALIDARG;
        for (UINT32 i = at; i < at + size; ++i) scripts[i] = *script;
        return S_OK;
    }
    IFACEMETHOD(SetBidiLevel)(UINT32 at, UINT32 size, UINT8, UINT8 level) override
    {
        if (at > length || size > length - at) return E_INVALIDARG;
        memset(levels + at, level, size);
        return S_OK;
    }
    IFACEMETHOD(SetLineBreakpoints)(UINT32, UINT32, const DWRITE_LINE_BREAKPOINT*) override { return E_NOTIMPL; }
    IFACEMETHOD(SetNumberSubstitution)(UINT32, UINT32, IDWriteNumberSubstitution*) override { return E_NOTIMPL; }
};

// Glyph indices alone are insufficient: a mark can have different offsets
// on different bases. Cache the full placement within each bounded cluster.
constexpr UINT32 maxMarks = 32;
struct Placement
{
    UINT32 count, rtl;
    UINT16 indices[maxMarks];
    float advances[maxMarks];
    DWRITE_GLYPH_OFFSET offsets[maxMarks];
};

struct Shaper
{
    Packet& packet;
    IDWriteFactory5* factory;
    IDWriteFontFace* face;
    IDWriteTextAnalyzer* analyzer;
    float baseline, design;
    Placement saved[maxGlyphs];

    INT32 tile(const DWRITE_GLYPH_RUN& run, const WCHAR* text, UINT32 length)
    {
        const UINT32 n = run.glyphCount;
        if (!n || n > maxMarks) return -1;
        UINT32 scalar = 0;
        if (n == 1 && (length == 1 || (length == 2 && IS_SURROGATE_PAIR(text[0], text[1]))) &&
            !run.glyphOffsets[0].advanceOffset && !run.glyphOffsets[0].ascenderOffset)
        {
            scalar = length == 1 ? text[0] :
                0x10000 + (text[0] - 0xd800) * 1024 + text[1] - 0xdc00;
            UINT16 nominal{};
            // Pair positioning can change the advance without changing the
            // glyph ID. A nominal tile is centered on the unkerned advance.
            DWRITE_GLYPH_METRICS metrics{};
            if (SUCCEEDED(face->GetGlyphIndices(&scalar, 1, &nominal)) && nominal && nominal == run.glyphIndices[0] &&
                SUCCEEDED(face->GetDesignGlyphMetrics(&nominal, 1, &metrics)) &&
                fabsf(metrics.advanceWidth * design - run.glyphAdvances[0]) < .0001f)
                return 0;
        }
        float advance = 0;
        for (UINT32 i = 0; i < n; ++i)
        {
            if (!run.glyphIndices[i]) return -1;
            advance += run.glyphAdvances[i];
        }
        Placement key{};
        key.count = n;
        key.rtl = run.bidiLevel & 1;
        memcpy(key.indices, run.glyphIndices, n * sizeof(UINT16));
        memcpy(key.advances, run.glyphAdvances, n * sizeof(float));
        memcpy(key.offsets, run.glyphOffsets, n * sizeof(DWRITE_GLYPH_OFFSET));
        for (UINT32 i = packet.count; i < packet.tiles; ++i)
            if (!memcmp(&saved[i], &key, sizeof(key))) return i + 1;
        if (packet.tiles == maxGlyphs) return -1;
        Tile& output = packet.glyphs[packet.tiles];
        if (!paint(factory, run, advance, baseline, output, scalar)) return -1;
        saved[packet.tiles] = key;
        return ++packet.tiles;
    }

    void segment(UINT32 start, UINT32 length, const DWRITE_SCRIPT_ANALYSIS& script, BYTE level)
    {
        if (script.shapes == DWRITE_SCRIPT_SHAPES_NO_VISUAL) return;
        constexpr UINT32 maxOutput = maxLabel * 2 + 16;
        UINT16 indices[maxOutput], map[maxLabel];
        DWRITE_SHAPING_TEXT_PROPERTIES chars[maxLabel];
        DWRITE_SHAPING_GLYPH_PROPERTIES glyphs[maxOutput];
        DWRITE_GLYPH_OFFSET offsets[maxOutput];
        float advances[maxOutput];
        const BOOL rtl = level & 1;
        const WCHAR* text = packet.text + start;
        UINT32 count{};
        if (FAILED(analyzer->GetGlyphs(text, length, face, FALSE, rtl, &script, L"und", nullptr,
            nullptr, nullptr, 0, maxOutput, map, chars, indices, glyphs, &count)) ||
            !count || count > maxOutput || map[0] != 0 ||
            FAILED(analyzer->GetGlyphPlacements(text, map, chars, length, indices, glyphs, count,
                face, packet.em, FALSE, rtl, &script, L"und", nullptr, nullptr, 0, advances, offsets))) return;

        // Intersect DirectWrite's cluster boundaries with the source grapheme
        // boundaries. Neither a conjunct nor an extended grapheme may split.
        for (UINT32 i = 0; i < length;)
        {
            UINT32 next = i + 1;
            while (next < length && (!packet.starts[start + next] || map[next] == map[next - 1])) ++next;
            const UINT32 first = map[i], last = next < length ? map[next] : count;
            if (last <= first || last > count) return;
            DWRITE_GLYPH_RUN run{ face, packet.em, last - first, indices + first, advances + first,
                offsets + first, FALSE, level };
            auto& cluster = packet.clusters[start + i];
            cluster.length = static_cast<UINT16>(next - i);
            cluster.tile = tile(run, text + i, next - i);
            i = next;
        }
    }

    void paragraph(UINT32 start, UINT32 length)
    {
        Paragraph source(packet.text + start, length);
        if (FAILED(analyzer->AnalyzeScript(&source, 0, length, &source)) ||
            FAILED(analyzer->AnalyzeBidi(&source, 0, length, &source))) return;
        for (UINT32 i = 0; i < length; ++i)
        {
            auto& cluster = packet.clusters[start + i];
            cluster.level = source.levels[i];
            cluster.paragraph = source.direction;
        }
        for (UINT32 i = 0; i < length;)
        {
            const auto script = source.scripts[i];
            const BYTE level = source.levels[i];
            UINT32 next = i + 1;
            while (next < length && (!packet.starts[start + next] ||
                (source.levels[next] == level && source.scripts[next].script == script.script &&
                 source.scripts[next].shapes == script.shapes))) ++next;
            segment(start + i, next - i, script, level);
            i = next;
        }
    }
};

void shape(Packet& packet, IDWriteFactory5* factory, IDWriteFontFace* face, float baseline, float design)
{
    ComPtr<IDWriteTextAnalyzer> analyzer;
    if (FAILED(factory->CreateTextAnalyzer(&analyzer))) return;
    Shaper shaper{ packet, factory, face, analyzer.Get(), baseline, design, {} };
    for (UINT32 i = 0; i < packet.length;)
    {
        UINT32 end = i;
        while (end < packet.length && packet.text[end] && packet.text[end] != L'\r' && packet.text[end] != L'\n') ++end;
        if (end > i && end - i <= maxLabel) shaper.paragraph(i, end - i);
        i = end + 1;
    }
}
