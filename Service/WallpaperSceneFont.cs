using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Native = WinExSpectrumTest.Service.WallpaperDialectCompiler.Native;

namespace WinExSpectrumTest.Service;

// Immutable after load. The host never opens a Workshop font with a Windows
// font API. Only scalar-indexed advances and tightly bounded R8 masks return.
internal sealed class WallpaperFont(float em, float line, float baseline)
{
    internal const int FileLimit = 20 * 1024 * 1024;
    internal const int MaxGlyphs = 256;
    private const int Width = WallpaperGlyphs.WideWidth, Height = WallpaperGlyphs.WideHeight;
    private const int Header = 24 + 4 * MaxGlyphs, Tile = 8 + Width * Height;
    private const int Offset = Header + Tile * MaxGlyphs, Capacity = Offset + FileLimit;
    private const int Magic = 0x32474657;
    private readonly Dictionary<int, Glyph> _glyphs = new(MaxGlyphs);
    internal readonly record struct Glyph(float Advance, Vector2 Offset, Vector2 Size, Vector4 Pixels, bool Substitute = false);

    // One horizontal layout unit is half an em. Uncached characters still
    // use the two-column system glyph tile.
    internal Vector2 Cell => new(Width / em, Height / line);
    internal Vector2 Step => new(em * .5f, line);
    internal float Baseline => baseline / line;
    // Empty labels have no saved layout. Use the nominal 300 dpi scale
    // observed in the scene previews. Non-empty previews retain their size.
    internal Vector2 StepPerPoint => Step * (300f / (72 * em));

    internal bool Covers(ReadOnlySpan<char> text, bool includeSubstitutes = false)
    {
        while (!text.IsEmpty)
        {
            int n = StringInfo.GetNextTextElementLength(text);
            if (text[0] is not ('\t' or '\n' or '\r'))
            {
                var glyph = Lookup(text[..n]);
                if (glyph.Advance == 0 || glyph.Substitute && !includeSubstitutes) return false;
            }
            text = text[n..];
        }
        return true;
    }

    internal Glyph Lookup(ReadOnlySpan<char> cluster)
    {
        // Coverage is monochrome. Never split a ZWJ/combining sequence into
        // independent characters, but allow a single presentation selector.
        if (cluster.Length > 1 && cluster[^1] is '\ufe0e' or '\ufe0f') cluster = cluster[..^1];
        if (cluster.Length == 1) return _glyphs.GetValueOrDefault(cluster[0]);
        if (cluster.Length == 2 && char.IsSurrogatePair(cluster[0], cluster[1]))
            return _glyphs.GetValueOrDefault(char.ConvertToUtf32(cluster[0], cluster[1]));
        return default;
    }

    internal bool Missing(int scalar) => !_glyphs.ContainsKey(scalar);

    internal void Substitute(int scalar, WallpaperFont alternate)
    {
        if (_glyphs.Count >= MaxGlyphs || !Missing(scalar) || !alternate._glyphs.TryGetValue(scalar, out var glyph)) return;
        // Share both em size and baseline. Each face's tile was centered on
        // its own line box, whose ascent/descent ratio can be quite different.
        float scale = alternate.Step.Y / alternate.Step.X * Step.X / Step.Y;
        Vector2 factor = new(1, scale);
        var offset = glyph.Offset * factor + new Vector2(0, Baseline - alternate.Baseline * scale);
        _glyphs.Add(scalar, glyph with { Offset = offset, Size = glyph.Size * factor, Substitute = true });
    }

    // Append rows to the shared atlas, keeping both the original ASCII prefix
    // and the rolling dynamic cache. Only the actual used rows are uploaded.
    internal sealed class Page(WallpaperPixels prefix, int remainingPixels)
    {
        // 64 extra rows keep the entire expanded atlas under 16,384 texels.
        private readonly int _maxRows = Math.Clamp(
            (remainingPixels * 4 - prefix.Data.Length) / (prefix.Width * Height), 0, 64);
        private readonly List<byte[]> _rows = [];
        private readonly List<(int Right, int Bottom)> _closed = [];
        private readonly List<(WallpaperFont Face, int Scalar, byte[] Tile)> _pending = [];
        private int _x, _bottom;

        // The final row is often the only place a full em fits. Retry there
        // after all previews, keeping at most one worker batch worth of masks.
        internal void Defer(WallpaperFont face, int scalar, ReadOnlySpan<byte> tile)
        {
            if (_pending.Count == MaxGlyphs) return;
            _pending.Add((face, scalar, tile.ToArray()));
            // Reserve this scalar while choosing fallback batches. It has
            // authored ink and should not cause another font to be loaded.
            face._glyphs[scalar] = default;
        }

        internal void CompleteHints()
        {
            if (_rows.Count != 0) _closed.Add((_x, _bottom));
            foreach (var (face, scalar, tile) in _pending)
            {
                face._glyphs.Remove(scalar);
                face.Add(this, scalar, tile, optional: true, retry: false);
            }
            _pending.Clear();
        }

        internal Vector4 Place(ReadOnlySpan<byte> pixels, int x, int y, int w, int h, bool optional = false)
        {
            int index, start, top = 0;
            if (optional)
            {
                // Only use the margins of a closed row. Neither subsequent
                // preview glyphs nor the texture budget can lose space to hints.
                start = 0;
                for (index = 0; index < _closed.Count; index++)
                {
                    var (right, bottom) = _closed[index];
                    if (right + w <= prefix.Width)
                    {
                        start = right;
                        _closed[index] = (right + w, Math.Max(bottom, h));
                        break;
                    }
                    if (bottom + h > Height) continue;
                    top = bottom;
                    _closed[index] = (Math.Max(right, w), bottom + h);
                    break;
                }
                if (index == _closed.Count) return default;
            }
            else
            {
                if (_rows.Count == 0 || _x + w > prefix.Width)
                {
                    if (_rows.Count >= _maxRows) return default;
                    if (_rows.Count != 0) _closed.Add((_x, _bottom));
                    _rows.Add(new byte[prefix.Width * Height]);
                    _x = 0;
                    _bottom = 0;
                }
                index = _rows.Count - 1;
                start = _x;
                _x += w;
                _bottom = Math.Max(_bottom, h);
            }
            byte[] row = _rows[index];
            for (int j = 0; j < h; j++)
                pixels.Slice((y + j) * Width + x, w).CopyTo(row.AsSpan((top + j) * prefix.Width + start));
            return new(start, prefix.Height + index * Height + top, w, h);
        }

        internal WallpaperPixels Finish()
        {
            if (_rows.Count == 0) return prefix;
            int height = prefix.Height + _rows.Count * Height;
            var bytes = new byte[height * prefix.Width];
            prefix.Data.CopyTo(bytes, 0);
            int start = prefix.Data.Length;
            foreach (byte[] row in _rows)
            {
                row.CopyTo(bytes, start);
                start += row.Length;
            }
            return new(prefix.Width, height, bytes, false) { Channels = 1, GlyphCoverage = true };
        }
    }

    private void Add(Page page, int scalar, ReadOnlySpan<byte> tile, bool optional, bool retry = true)
    {
        float advance = MemoryMarshal.Read<float>(tile);
        if (!(advance >= .25f && advance <= Width - 4)) return;
        int dx = MemoryMarshal.Read<short>(tile[4..]), dy = MemoryMarshal.Read<short>(tile[6..]);
        if (Math.Abs(dx) > Width + 1 || Math.Abs(dy) > Height + 1) return;
        var data = tile[8..];
        int left = Width, top = Height, right = -1, bottom = -1;
        for (int y = 0; y < Height; y++)
        {
            var row = data.Slice(y * Width, Width);
            int first = row.IndexOfAnyExcept((byte)0);
            if (first < 0) continue;
            left = Math.Min(first, left);
            top = Math.Min(top, y);
            right = Math.Max(right, row.LastIndexOfAnyExcept((byte)0));
            bottom = y;
        }
        float units = advance / Step.X;
        if (bottom < 0)
        {
            _glyphs[scalar] = new(units, default, default, default);
            return;
        }
        // A transparent texel on every edge prevents bilinear filtering from
        // leaking the adjacent glyph even for rotated, subpixel labels.
        if (left < 1 || top < 1 || right >= Width - 1 || bottom >= Height - 1) return;
        int w = right - left + 3, h = bottom - top + 3;
        Vector4 frame = page.Place(data, left - 1, top - 1, w, h, optional);
        if (frame == default)
        {
            if (optional && retry) page.Defer(this, scalar, tile);
            return;
        }
        Vector2 center = new(dx + left - 1 + .5f * (w - Width), dy + top - 1 + .5f * (h - Height));
        _glyphs[scalar] = new(units, center / Step, new Vector2(w, h) / Step, frame);
    }

    internal static byte[]? Read(WallpaperScenePackage assets, string key)
    {
        // No system path is ever derived from an untrusted file name.
        string? local = key switch
        {
            "systemfont_arial" => "arial.ttf",
            "systemfont_calibri" => "calibri.ttf",
            "systemfont_cambria" => "cambria.ttc",
            "systemfont_comicsans" => "comic.ttf",
            "systemfont_consolas" => "consola.ttf",
            "systemfont_sansserif" => "micross.ttf",
            "systemfont_segoe" => "segoeui.ttf",
            "systemfont_verdana" => "verdana.ttf",
            _ => null
        };
        return local == null ? assets.ReadFont(key) : ReadSystem(local);
    }

    internal enum Alternate { Latin, Symbol, Emoji, Cjk, Hangul }

    internal static Alternate Select(int scalar) => scalar switch
    {
        >= 0x1f000 and <= 0x1faff => Alternate.Emoji,
        >= 0x1100 and <= 0x11ff or >= 0xac00 and <= 0xd7af => Alternate.Hangul,
        >= 0x2e80 and <= 0x9fff or >= 0xf900 and <= 0xfaff or >= 0xff00 and <= 0xffef => Alternate.Cjk,
        >= 0x2190 and <= 0x2bff => Alternate.Symbol,
        _ => Alternate.Latin
    };

    internal static byte[]? ReadAlternate(Alternate alternate) => ReadSystem(alternate switch
    {
        Alternate.Emoji => "seguiemj.ttf",
        Alternate.Symbol => "seguisym.ttf",
        Alternate.Cjk => "msyh.ttc",
        Alternate.Hangul => "malgun.ttf",
        _ => "arial.ttf"
    });

    private static byte[]? ReadSystem(string local)
    {
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        if (folder.Length == 0 || WallpaperLibrary.ResolveAsset(folder, local) is not { } file) return null;
        using var stream = File.OpenRead(file);
        if (stream.Length is < 12 or > FileLimit) return null;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    // Repeated loads share raster data only. Atlas offsets belong to one
    // loader, and no font bytes, project paths or native handles are retained.
    private const int CacheLimit = 16 * 1024 * 1024;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Queue<(string Key, long Time, byte[] Masks)> Cache = new();
    private static int _cachedBytes;

    internal static WallpaperFont Load(Page page, byte[] data, ReadOnlySpan<int> scalars, CancellationToken cancel,
        int required = MaxGlyphs)
    {
        if (data.Length is < 12 or > FileLimit || scalars.Length is 0 or > MaxGlyphs)
            throw new InvalidDataException();
        cancel.ThrowIfCancellationRequested();
        string key = Convert.ToHexString(SHA256.HashData(data)) +
            Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(scalars)));
        byte[]? result = null;
        if (!Gate.Wait(3000, cancel)) throw new TimeoutException();
        try
        {
            while (Cache.TryPeek(out var first) && Stopwatch.GetElapsedTime(first.Time).TotalMinutes >= 2)
                _cachedBytes -= Cache.Dequeue().Masks.Length;
            foreach (var entry in Cache)
            {
                if (entry.Key != key) continue;
                result = entry.Masks;
                break;
            }
            if (result == null)
            {
                result = Rasterize(data, scalars, cancel);
                while (_cachedBytes + result.Length > CacheLimit || Cache.Count >= 32)
                    _cachedBytes -= Cache.Dequeue().Masks.Length;
                Cache.Enqueue((key, Stopwatch.GetTimestamp(), result));
                _cachedBytes += result.Length;
            }
        }
        finally { Gate.Release(); }
        cancel.ThrowIfCancellationRequested();
        var font = new WallpaperFont(BitConverter.ToSingle(result, 12), BitConverter.ToSingle(result, 16),
            BitConverter.ToSingle(result, 20));
        for (int i = 0; i < scalars.Length; i++)
            font.Add(page, scalars[i], result.AsSpan(Header + i * Tile, Tile), i >= required);
        return font;
    }

    private static unsafe byte[] Rasterize(byte[] data, ReadOnlySpan<int> scalars, CancellationToken cancel)
    {
        using var manifest = typeof(WallpaperFont).Assembly.GetManifestResourceStream("Spectrum.FontWorker.Integrity")
            ?? throw new NotSupportedException();
        using var hashes = new StreamReader(manifest);
        string directory = Path.Combine(AppContext.BaseDirectory, "SceneScript");
        string exe = Path.Combine(directory, "WallpaperFontWorker.exe");
        if (((File.GetAttributes(directory) | File.GetAttributes(exe)) & FileAttributes.ReparsePoint) != 0)
            throw new NotSupportedException();
        using var binary = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (binary.Length > 16 << 20 || !string.Equals(Convert.ToHexString(SHA256.HashData(binary)),
            hashes.ReadLine(), StringComparison.OrdinalIgnoreCase)) throw new NotSupportedException();
        cancel.ThrowIfCancellationRequested();
        using var container = new Native.Container();
        using var job = Native.Job(resident: false);
        using var section = Native.Section(Capacity);
        void* mapped = Native.Map(section, Capacity);
        try
        {
            var packet = new Span<byte>(mapped, Capacity);
            var header = MemoryMarshal.Cast<byte, int>(packet[..Header]);
            header[0] = Magic;
            header[1] = data.Length;
            header[2] = scalars.Length;
            scalars.CopyTo(header[6..]);
            data.AsSpan().CopyTo(packet[Offset..]);
            cancel.ThrowIfCancellationRequested();
            using var process = Native.StartFont(container, directory, exe, job, section);
            try
            {
                long start = Stopwatch.GetTimestamp();
                while (true)
                {
                    cancel.ThrowIfCancellationRequested();
                    uint status = Native.WaitForSingleObject(process, 25);
                    if (status == 0) break;
                    if (status != 258) throw new Win32Exception(Marshal.GetLastPInvokeError());
                    if (Stopwatch.GetElapsedTime(start).TotalSeconds > 3) throw new TimeoutException();
                }
                if (Native.GetExitCodeProcess(process, out uint code) == 0 || code != 0)
                    throw new InvalidDataException();
            }
            finally
            {
                job.Dispose();
                Native.WaitForSingleObject(process, 1000);
            }
            cancel.ThrowIfCancellationRequested();
            var em = BitConverter.Int32BitsToSingle(header[3]);
            var line = BitConverter.Int32BitsToSingle(header[4]);
            var baseline = BitConverter.Int32BitsToSingle(header[5]);
            if (header[0] != Magic || header[1] != data.Length || header[2] != scalars.Length ||
                !scalars.SequenceEqual(header.Slice(6, scalars.Length)) ||
                !(em is >= 16 and <= 72 && line is >= 16 and <= 89 && Math.Abs(baseline) <= line * .5f + .001f))
                throw new InvalidDataException();
            return packet[..(Header + scalars.Length * Tile)].ToArray();
        }
        finally { Native.UnmapViewOfFile(mapped); }
    }
}

internal sealed partial record WallpaperScene
{
    private sealed partial class Loader
    {
        private readonly Dictionary<string, WallpaperFont> _fonts = new(StringComparer.OrdinalIgnoreCase);
        private WallpaperObjectIr[] _fontSources = [];

        private WallpaperPixels PrepareFonts(WallpaperPixels prefix)
        {
            var page = new WallpaperFont.Page(prefix, _remainingPixels);
            var sets = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
            var literals = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in _fontSources)
            {
                cancellation.ThrowIfCancellationRequested();
                var item = node.Instance;
                var text = Field(item, "text");
                if (text.ValueKind == System.Text.Json.JsonValueKind.Undefined) continue;
                string? name = WallpaperScript.TextPreview(Value(Field(item, "font")));
                if (name is not { Length: > 0 and <= 1024 }) continue;
                if (!sets.TryGetValue(name, out var scalars))
                {
                    if (sets.Count >= 12) continue;
                    sets[name] = scalars = [];
                    for (int ch = ' '; ch <= '~'; ch++) scalars.Add(ch);
                }
                if (Field(text, "script") is { ValueKind: System.Text.Json.JsonValueKind.String } script &&
                    _hints.TryGetValue(script.GetString()!, out var hints) && hints.LiteralGlyphs is { } glyphs)
                {
                    if (!literals.TryGetValue(name, out var extra)) literals[name] = extra = [];
                    AddHints(extra, glyphs);
                }
                if (WallpaperScript.TextPreview(Value(text)) is not { Length: <= WallpaperScript.Value.LabelLimit } preview)
                    continue;
                foreach (Rune rune in preview.EnumerateRunes())
                {
                    if (scalars.Count == WallpaperFont.MaxGlyphs) break;
                    if (rune.Value > '~') scalars.Add(rune.Value);
                }
            }
            // A controller on a different property can update an existing
            // label or create one with a preloaded face. Direct text scripts
            // keep priority over these shared, speculative characters.
            HashSet<int> shared = [];
            foreach (var hints in _hints.Values)
                if (hints.LiteralGlyphs is { } glyphs &&
                    (hints.Code.Contains(".text=", StringComparison.Ordinal) ||
                     hints.Code.Contains(".text+=", StringComparison.Ordinal) ||
                     hints.Code.Contains(".createLayer(", StringComparison.Ordinal)))
                    AddHints(shared, glyphs);
            foreach (var (name, scalars) in sets)
            {
                if (shared.Count == 0) break;
                if (!literals.TryGetValue(name, out var extra)) literals[name] = extra = [];
                foreach (int scalar in shared)
                    if (extra.Count < WallpaperScriptHints.MaximumLiteralGlyphs && !scalars.Contains(scalar))
                        extra.Add(scalar);
            }

            long start = Stopwatch.GetTimestamp();
            Span<int> buffer = stackalloc int[WallpaperFont.MaxGlyphs];
            var missing = new Dictionary<WallpaperFont.Alternate, HashSet<int>>();
            foreach (var (name, scalars) in sets)
            {
                cancellation.ThrowIfCancellationRequested();
                if (Stopwatch.GetElapsedTime(start).TotalSeconds > 4) break;
                try
                {
                    if (WallpaperFont.Read(assets, name) is not { } data) continue;
                    int count = 0;
                    foreach (int scalar in scalars) buffer[count++] = scalar;
                    if (literals.TryGetValue(name, out var extra))
                    {
                        extra.ExceptWith(scalars);
                        foreach (int scalar in extra)
                        {
                            if (count == buffer.Length) break;
                            buffer[count++] = scalar;
                        }
                    }
                    var font = WallpaperFont.Load(page, data, buffer[..count], cancellation, scalars.Count);
                    _fonts[name] = font;
                    foreach (int scalar in scalars)
                    {
                        if (!font.Missing(scalar) || scalar is 0xfe0e or 0xfe0f) continue;
                        var choice = WallpaperFont.Select(scalar);
                        if (!missing.TryGetValue(choice, out var group)) missing[choice] = group = [];
                        if (group.Count < WallpaperFont.MaxGlyphs) group.Add(scalar);
                    }
                }
                catch (Exception error) when (FontUnavailable(error))
                {
                    // The label reports a missing face at admission. Never retry
                    // in the host or relax the AppContainer launch restrictions.
                }
            }
            // System faces needed only by scripts run last, after all required
            // batches, under the same time limit and with no new atlas rows.
            foreach (var (name, extra) in literals)
            {
                if (!_fonts.TryGetValue(name, out var primary)) continue;
                foreach (int scalar in extra)
                {
                    var choice = WallpaperFont.Select(scalar);
                    if (primary.Missing(scalar) && !missing.ContainsKey(choice)) missing[choice] = [];
                }
            }
            var alternates = new Dictionary<WallpaperFont.Alternate, WallpaperFont>();
            foreach (var (choice, scalars) in missing)
            {
                cancellation.ThrowIfCancellationRequested();
                if (Stopwatch.GetElapsedTime(start).TotalSeconds > 4) break;
                try
                {
                    if (WallpaperFont.ReadAlternate(choice) is not { } data) continue;
                    int count = 0;
                    foreach (int scalar in scalars) buffer[count++] = scalar;
                    int limit = Math.Min(buffer.Length, count + WallpaperScriptHints.MaximumLiteralGlyphs);
                    foreach (var (name, extra) in literals)
                    {
                        if (!_fonts.TryGetValue(name, out var primary)) continue;
                        foreach (int scalar in extra)
                            if (count < limit && primary.Missing(scalar) && WallpaperFont.Select(scalar) == choice &&
                                !buffer[..count].Contains(scalar)) buffer[count++] = scalar;
                    }
                    alternates[choice] = WallpaperFont.Load(page, data, buffer[..count], cancellation, scalars.Count);
                }
                catch (Exception error) when (FontUnavailable(error)) { }
            }
            cancellation.ThrowIfCancellationRequested();
            page.CompleteHints();
            foreach (var (name, font) in _fonts)
            {
                Substitute(font, sets[name]);
                if (literals.TryGetValue(name, out var extra)) Substitute(font, extra);
            }
            return page.Finish();

            void Substitute(WallpaperFont font, HashSet<int> scalars)
            {
                foreach (int scalar in scalars)
                    if (font.Missing(scalar) && alternates.TryGetValue(WallpaperFont.Select(scalar), out var face))
                        font.Substitute(scalar, face);
            }

            static void AddHints(HashSet<int> target, string glyphs)
            {
                foreach (Rune rune in glyphs.EnumerateRunes())
                {
                    if (target.Count >= WallpaperScriptHints.MaximumLiteralGlyphs) break;
                    target.Add(rune.Value);
                }
            }
        }

        private static bool FontUnavailable(Exception error) =>
            error is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException
                or ArgumentException or NotSupportedException or Win32Exception or TimeoutException;
    }
}
