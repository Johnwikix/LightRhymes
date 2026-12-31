#include <windows.h>
#include <dwrite_3.h>
#include <icu.h>
#include <wrl/client.h>
#include <cmath>
#include <cstdlib>

using Microsoft::WRL::ComPtr;

namespace
{
    // Fixed offsets shared with WallpaperSceneFont.cs. The only text input
    // consists of bounded scene previews and literal script fragments.
    constexpr UINT32 magic = 0x33474657;
    constexpr UINT32 maxFont = 20 * 1024 * 1024;
    constexpr UINT32 maxGlyphs = 256;
    constexpr UINT32 maxText = 4096, maxLabel = 1024;
    constexpr UINT32 width = 128, height = 96;
    struct Tile
    {
        float advance;
        INT16 x, y;
        BYTE coverage[width * height];
    };
    struct Cluster
    {
        UINT16 length;
        BYTE level, paragraph;
        INT32 tile; // 0 uses scalar lookup, positive is a one-based tile index.
    };
    struct Packet
    {
        UINT32 version, bytes, count;
        float em, line, baseline;
        UINT32 scalars[maxGlyphs];
        UINT32 length, tiles;
        WCHAR text[maxText];
        BYTE starts[maxText];
        Cluster clusters[maxText];
        Tile glyphs[maxGlyphs];
        BYTE data[maxFont];
    };
    static_assert(offsetof(Packet, data) == 32 + 4 * maxGlyphs + 11 * maxText + (8 + width * height) * maxGlyphs);

    bool paint(IDWriteFactory5* factory, const DWRITE_GLYPH_RUN& run, float advance,
        float baseline, Tile& output, UINT32 scalar = 0)
    {
        if (!(advance >= .25f && advance <= width - 4)) return false;
        const float xOrigin = (width + ((run.bidiLevel & 1) ? advance : -advance)) * .5f;
        ComPtr<IDWriteGlyphRunAnalysis> analysis;
        if (FAILED(static_cast<IDWriteFactory2*>(factory)->CreateGlyphRunAnalysis(&run, nullptr,
            DWRITE_RENDERING_MODE_NATURAL_SYMMETRIC, DWRITE_MEASURING_MODE_NATURAL,
            DWRITE_GRID_FIT_MODE_DISABLED, DWRITE_TEXT_ANTIALIAS_MODE_GRAYSCALE,
            xOrigin, baseline, &analysis))) return false;
        constexpr auto texture = DWRITE_TEXTURE_ALIASED_1x1;
        RECT ink{};
        if (FAILED(analysis->GetAlphaTextureBounds(texture, &ink))) return false;
        if (ink.right <= ink.left || ink.bottom <= ink.top)
        {
            // Empty ink is valid for spacing characters. Keep the face's
            // actual advance without uploading a blank texture.
            if (scalar != ' ' && scalar != 0xa0 && scalar != 0x1680 &&
                (scalar < 0x2000 || scalar > 0x200a) && scalar != 0x202f &&
                scalar != 0x205f && scalar != 0x2800 && scalar != 0x3000) return false;
            output.advance = advance;
            return true;
        }
        // Tall accents and italic overhangs can cross a tile edge even when
        // the complete glyph fits. Slide the sampling rectangle, not the ink.
        constexpr LONG w = width, h = height;
        if (ink.left < -w || ink.top < -h || ink.right > 2 * w || ink.bottom > 2 * h ||
            ink.right - ink.left > w - 2 || ink.bottom - ink.top > h - 2) return false;
        const LONG x = ink.left < 1 ? ink.left - 1 : ink.right >= w ? ink.right - w + 1 : 0;
        const LONG y = ink.top < 1 ? ink.top - 1 : ink.bottom >= h ? ink.bottom - h + 1 : 0;
        RECT cell{ x, y, x + w, y + h };
        if (FAILED(analysis->CreateAlphaTexture(texture, &cell, output.coverage, width * height))) return false;
        output.x = static_cast<INT16>(x);
        output.y = static_cast<INT16>(y);
        output.advance = advance;
        return true;
    }

    bool draw(IDWriteFactory5* factory, IDWriteFontFace* face, UINT32 scalar,
        float em, float design, float baseline, Tile& output)
    {
        UINT16 index{};
        if (scalar > 0x10ffff || (scalar >= 0xd800 && scalar <= 0xdfff) ||
            FAILED(face->GetGlyphIndices(&scalar, 1, &index)) || !index) return false;
        DWRITE_GLYPH_METRICS glyph{};
        if (FAILED(face->GetDesignGlyphMetrics(&index, 1, &glyph))) return false;
        const float advance = glyph.advanceWidth * design;
        DWRITE_GLYPH_RUN run{ face, em, 1, &index, &advance, nullptr, FALSE, 0 };
        return paint(factory, run, advance, baseline, output, scalar);
    }

#include "Shaping.inl"

    int raster(Packet& packet)
    {
        const UINT32 bytes = packet.bytes, count = packet.count;
        if (packet.version != magic || bytes < 12 || bytes > maxFont || !count || count > maxGlyphs ||
            packet.length > maxText) return 2;
        ComPtr<IDWriteFactory5> factory;
        if (FAILED(DWriteCreateFactory(DWRITE_FACTORY_TYPE_ISOLATED, __uuidof(IDWriteFactory5),
            reinterpret_cast<IUnknown**>(factory.GetAddressOf())))) return 3;
        ComPtr<IDWriteInMemoryFontFileLoader> loader;
        if (FAILED(factory->CreateInMemoryFontFileLoader(&loader)) ||
            FAILED(factory->RegisterFontFileLoader(loader.Get()))) return 4;
        ComPtr<IDWriteFontFile> file;
        if (FAILED(loader->CreateInMemoryFontFileReference(factory.Get(), packet.data, bytes, nullptr, &file))) return 5;
        BOOL supported{};
        DWRITE_FONT_FILE_TYPE kind{};
        DWRITE_FONT_FACE_TYPE type{};
        UINT32 faces{};
        if (FAILED(file->Analyze(&supported, &kind, &type, &faces)) || !supported || !faces || faces > 16 ||
            (type != DWRITE_FONT_FACE_TYPE_TRUETYPE && type != DWRITE_FONT_FACE_TYPE_CFF &&
                type != DWRITE_FONT_FACE_TYPE_OPENTYPE_COLLECTION)) return 6;
        ComPtr<IDWriteFontFace> face;
        IDWriteFontFile* files[] = { file.Get() };
        if (FAILED(factory->CreateFontFace(type, 1, files, 0, DWRITE_FONT_SIMULATIONS_NONE, &face))) return 7;
        DWRITE_FONT_METRICS metrics{};
        face->GetMetrics(&metrics);
        const int line = metrics.ascent + metrics.descent;
        if (line <= 0 || !metrics.designUnitsPerEm) return 8;
        const float design = fminf(72.f / metrics.designUnitsPerEm, 88.f / line);
        const float em = design * metrics.designUnitsPerEm;
        const float baseline = (height + (metrics.ascent - metrics.descent) * design) / 2;
        packet.em = em;
        packet.line = line * design;
        packet.baseline = baseline - height * .5f;
        for (UINT32 i = 0; i < count; ++i)
            if (!draw(factory.Get(), face.Get(), packet.scalars[i], em, design, baseline, packet.glyphs[i]))
                packet.glyphs[i].advance = 0;
        packet.tiles = count;
        if (packet.length) shape(packet, factory.Get(), face.Get(), baseline, design);
        face.Reset();
        file.Reset();
        factory->UnregisterFontFileLoader(loader.Get());
        return 0;
    }
}

int wmain(int argc, wchar_t** argv)
{
    if (argc != 2) return 1;
    wchar_t* end{};
    auto section = reinterpret_cast<HANDLE>(_wcstoui64(argv[1], &end, 10));
    if (!section || *end) return 1;
    auto packet = static_cast<Packet*>(MapViewOfFile(section, FILE_MAP_WRITE, 0, 0, sizeof(Packet)));
    if (!packet) return 1;
    const int result = raster(*packet);
    UnmapViewOfFile(packet);
    return result;
}
