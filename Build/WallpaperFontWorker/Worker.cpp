#include <windows.h>
#include <dwrite_3.h>
#include <wrl/client.h>
#include <cmath>
#include <cstdlib>

using Microsoft::WRL::ComPtr;

namespace
{
    // Fixed offsets shared with WallpaperSceneFont.cs. No paths, font names,
    // user text or handles besides the single inherited section are accepted.
    constexpr UINT32 magic = 0x31474657;
    constexpr UINT32 maxFont = 20 * 1024 * 1024;
    constexpr UINT32 maxGlyphs = 256;
    constexpr UINT32 width = 128, height = 96;
    struct Tile
    {
        float advance;
        BYTE coverage[width * height];
    };
    struct Packet
    {
        UINT32 version, bytes, count;
        float em, line;
        UINT32 scalars[maxGlyphs];
        Tile glyphs[maxGlyphs];
        BYTE data[maxFont];
    };
    static_assert(offsetof(Packet, data) == 20 + 4 * maxGlyphs + (4 + width * height) * maxGlyphs);

    bool draw(IDWriteFactory5* factory, IDWriteFontFace* face, UINT32 scalar,
        float em, float design, float baseline, Tile& output)
    {
        UINT16 index{};
        if (scalar > 0x10ffff || (scalar >= 0xd800 && scalar <= 0xdfff) ||
            FAILED(face->GetGlyphIndices(&scalar, 1, &index)) || !index) return false;
        DWRITE_GLYPH_METRICS glyph{};
        if (FAILED(face->GetDesignGlyphMetrics(&index, 1, &glyph))) return false;
        const float advance = glyph.advanceWidth * design;
        if (advance <= 0 || advance > width - 4) return false;

        DWRITE_GLYPH_RUN run{ face, em, 1, &index, &advance, nullptr, FALSE, 0 };
        ComPtr<IDWriteGlyphRunAnalysis> analysis;
        if (FAILED(static_cast<IDWriteFactory2*>(factory)->CreateGlyphRunAnalysis(&run, nullptr,
            DWRITE_RENDERING_MODE_NATURAL_SYMMETRIC, DWRITE_MEASURING_MODE_NATURAL,
            DWRITE_GRID_FIT_MODE_DISABLED, DWRITE_TEXT_ANTIALIAS_MODE_GRAYSCALE,
            (width - advance) / 2, baseline, &analysis))) return false;
        constexpr auto texture = DWRITE_TEXTURE_ALIASED_1x1;
        RECT ink{};
        if (FAILED(analysis->GetAlphaTextureBounds(texture, &ink)) ||
            ink.left < 1 || ink.right >= width || ink.top < 1 || ink.bottom >= height)
        {
            if (scalar != ' ') return false;
        }
        RECT cell{ 0, 0, width, height };
        if (FAILED(analysis->CreateAlphaTexture(texture, &cell, output.coverage, width * height))) return false;
        output.advance = advance;
        return true;
    }

    int raster(Packet& packet)
    {
        const UINT32 bytes = packet.bytes, count = packet.count;
        if (packet.version != magic || bytes < 12 || bytes > maxFont || !count || count > maxGlyphs) return 2;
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
        for (UINT32 i = 0; i < count; ++i)
            if (!draw(factory.Get(), face.Get(), packet.scalars[i], em, design, baseline, packet.glyphs[i]))
                packet.glyphs[i].advance = 0;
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
