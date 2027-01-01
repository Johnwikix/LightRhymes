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
// font API. The worker returns bounded cluster maps, advances and R8 masks.
internal sealed partial class WallpaperFont(float em, float line, float baseline)
{
    internal const int FileLimit = 20 * 1024 * 1024;
    internal const int MaxGlyphs = 256;
    private const int Width = WallpaperGlyphs.WideWidth, Height = WallpaperGlyphs.WideHeight;
    private const int TextStart = 32 + 4 * MaxGlyphs, MapStart = TextStart + 3 * MaxText;
    private const int Header = MapStart + 8 * MaxText, Tile = 8 + Width * Height;
    private const int Offset = Header + Tile * MaxGlyphs, Capacity = Offset + FileLimit;
    private const int Magic = 0x33474657;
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
        var plan = Plan(text);
        while (!text.IsEmpty)
        {
            var shaped = plan.IsEmpty ? default : plan[0];
            int n = shaped.Length > 0 ? shaped.Length : StringInfo.GetNextTextElementLength(text);
            if (text[0] is not ('\t' or '\n' or '\r'))
            {
                var glyph = Lookup(text[..n], shaped.Tile);
                if (!Invisible(text[..n]) && (glyph.Advance == 0 || glyph.Substitute && !includeSubstitutes))
                    return false;
            }
            if (!plan.IsEmpty) plan = plan[n..];
            text = text[n..];
        }
        return true;
    }

    internal Glyph Lookup(ReadOnlySpan<char> cluster, int tile = 0)
    {
        if (tile > 0) return _glyphs.GetValueOrDefault(-tile);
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
        _glyphs.Add(scalar, Align(glyph, alternate));
    }

    private Glyph Align(Glyph glyph, WallpaperFont alternate)
    {
        // Share both em size and baseline. Each face's tile was centered on
        // its own line box, whose ascent/descent ratio can be quite different.
        float scale = alternate.Step.Y / alternate.Step.X * Step.X / Step.Y;
        Vector2 factor = new(1, scale);
        var offset = glyph.Offset * factor + new Vector2(0, Baseline - alternate.Baseline * scale);
        return glyph with { Offset = offset, Size = glyph.Size * factor, Substitute = true };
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

    internal enum Alternate { Latin, Emoji, Unicode, Segoe, Twemoji, Symbol, Cjk, Hangul, Indic, SoutheastAsian, Myanmar, Tibetan }

    // Faces overlap, particularly for punctuation, symbols and fullwidth
    // forms. Ask the isolated rasterizer for coverage in engine order.
    internal static ReadOnlySpan<Alternate> FallbackFaces =>
        [Alternate.Latin, Alternate.Emoji, Alternate.Unicode, Alternate.Segoe,
         Alternate.Twemoji, Alternate.Symbol, Alternate.Cjk, Alternate.Hangul,
         Alternate.Indic, Alternate.SoutheastAsian, Alternate.Myanmar, Alternate.Tibetan];

    // Use script-specific system families as a last resort, as on the live
    // rasterizer. Avoid additional worker launches for unrelated gaps.
    internal static bool MayCover(Alternate alternate, List<int> missing) => alternate switch
    {
        Alternate.Indic => missing.Exists(static c => c is >= 0x0900 and <= 0x0dff or >= 0x1c50 and <= 0x1c7f),
        Alternate.SoutheastAsian => missing.Exists(static c => c is >= 0x0e00 and <= 0x0eff or >= 0x1780 and <= 0x17ff),
        Alternate.Myanmar => missing.Exists(static c => c is >= 0x1000 and <= 0x109f or >= 0xaa60 and <= 0xaa7f or >= 0xa9e0 and <= 0xa9ff),
        Alternate.Tibetan => missing.Exists(static c => c is >= 0x0f00 and <= 0x0fff),
        _ => true
    };

    internal static byte[]? ReadAlternate(Alternate alternate) => alternate switch
    {
        Alternate.Latin => ReadSystem("arial.ttf"),
        Alternate.Emoji => ReadSystem("seguiemj.ttf"),
        Alternate.Unicode => ReadSystem("arialuni.ttf"),
        Alternate.Segoe => ReadSystem("segoeui.ttf"),
        Alternate.Symbol => ReadSystem("seguisym.ttf"),
        Alternate.Cjk => ReadSystem("msyh.ttc"),
        Alternate.Hangul => ReadSystem("malgun.ttf"),
        Alternate.Indic => ReadSystem("Nirmala.ttc") ?? ReadSystem("Nirmala.ttf"),
        Alternate.SoutheastAsian => ReadSystem("LeelawUI.ttf"),
        Alternate.Myanmar => ReadSystem("mmrtext.ttf"),
        Alternate.Tibetan => ReadSystem("himalaya.ttf"),
        _ => throw new ArgumentOutOfRangeException(nameof(alternate))
    };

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
        int required = MaxGlyphs, Samples? samples = null)
    {
        if (data.Length is < 12 or > FileLimit || scalars.Length is 0 or > MaxGlyphs)
            throw new InvalidDataException();
        cancel.ThrowIfCancellationRequested();
        string text = samples?.Text ?? "";
        string key = Convert.ToHexString(SHA256.HashData(data)) +
            Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(scalars))) +
            Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(text.AsSpan())));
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
                result = Rasterize(data, scalars, text, cancel);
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
        if (text.Length != 0)
            font.ReadPlans(page, samples!, result, scalars.Length);
        return font;
    }

    private static unsafe byte[] Rasterize(byte[] data, ReadOnlySpan<int> scalars, string text, CancellationToken cancel)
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
            header[6 + MaxGlyphs] = text.Length;
            MemoryMarshal.AsBytes(text.AsSpan()).CopyTo(packet[TextStart..]);
            var starts = packet[(TextStart + 2 * MaxText)..MapStart];
            for (int i = 0; i < text.Length; i += StringInfo.GetNextTextElementLength(text.AsSpan(i)))
                starts[i] = 1;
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
            int tiles = header[7 + MaxGlyphs];
            if (header[0] != Magic || header[1] != data.Length || header[2] != scalars.Length ||
                header[6 + MaxGlyphs] != text.Length || tiles < scalars.Length || tiles > MaxGlyphs ||
                !scalars.SequenceEqual(header.Slice(6, scalars.Length)) ||
                !(em is >= 16 and <= 72 && line is >= 16 and <= 89 && Math.Abs(baseline) <= line * .5f + .001f))
                throw new InvalidDataException();
            packet[TextStart..MapStart].Clear();
            return packet[..(Header + tiles * Tile)].ToArray();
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
            var samples = new Dictionary<string, WallpaperFont.Samples>(StringComparer.OrdinalIgnoreCase);
            var latin = new List<(WallpaperFont.Samples Target, List<string> Words)>();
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
                    samples[name] = new();
                    for (int ch = ' '; ch <= '~'; ch++) scalars.Add(ch);
                }
                if (Field(text, "script") is { ValueKind: System.Text.Json.JsonValueKind.String } script &&
                    _hints.TryGetValue(script.GetString()!, out var hints))
                {
                    samples[name].Hints(hints.LiteralText);
                    if (hints.LatinText != null) latin.Add((samples[name], hints.LatinText));
                    if (hints.LiteralGlyphs is { } glyphs)
                    {
                        if (!literals.TryGetValue(name, out var extra)) literals[name] = extra = [];
                        AddHints(extra, glyphs);
                    }
                }
                if (WallpaperScript.TextPreview(Value(text)) is not { Length: <= WallpaperScript.Value.LabelLimit } preview)
                    continue;
                samples[name].Preview(preview);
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
                if (hints.Code.Contains(".text=", StringComparison.Ordinal) ||
                     hints.Code.Contains(".text+=", StringComparison.Ordinal) ||
                     hints.Code.Contains(".createLayer(", StringComparison.Ordinal))
                {
                    if (hints.LiteralGlyphs is { } glyphs) AddHints(shared, glyphs);
                    if (hints.LiteralText != null)
                        foreach (var sample in samples.Values) sample.Hints(hints.LiteralText);
                    if (hints.LatinText != null)
                        foreach (var sample in samples.Values) latin.Add((sample, hints.LatinText));
                }
            foreach (var (target, words) in latin) target.Hints(words);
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
            var missing = new HashSet<int>();
            var clusters = new WallpaperFont.ClusterRequests();
            var optionalClusters = new HashSet<int>();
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
                    var font = WallpaperFont.Load(page, data, buffer[..count], cancellation, scalars.Count, samples[name]);
                    _fonts[name] = font;
                    foreach (int scalar in scalars)
                    {
                        if (!font.Missing(scalar) || WallpaperFont.Attachment(scalar)) continue;
                        missing.Add(scalar);
                    }
                    clusters.Collect(font, samples[name], scalars, missing, optionalClusters);
                }
                catch (Exception error) when (FontUnavailable(error))
                {
                    // The label reports a missing face at admission. Never retry
                    // in the host or relax the AppContainer launch restrictions.
                }
            }
            // Keep previews ahead of speculative script text. A single batch
            // may cover multiple labels and different primary fonts.
            var pending = new List<int>(missing);
            int required = pending.Count;
            foreach (var (name, extra) in literals)
            {
                if (!_fonts.TryGetValue(name, out var primary)) continue;
                foreach (int scalar in extra)
                {
                    if (primary.Missing(scalar) && !WallpaperFont.Attachment(scalar) && missing.Add(scalar))
                        pending.Add(scalar);
                }
            }
            foreach (int scalar in optionalClusters)
                if (missing.Add(scalar)) pending.Add(scalar);
            var unresolved = new List<int>(pending.Count);
            var faces = new List<WallpaperFont>();
            foreach (var choice in WallpaperFont.FallbackFaces)
            {
                cancellation.ThrowIfCancellationRequested();
                if (pending.Count == 0 || Stopwatch.GetElapsedTime(start).TotalSeconds > 4) break;
                if (!WallpaperFont.MayCover(choice, pending)) continue;
                try
                {
                    var data = choice == WallpaperFont.Alternate.Twemoji
                        ? assets.ReadEmojiFallback() : WallpaperFont.ReadAlternate(choice);
                    if (data == null) continue;
                    unresolved.Clear();
                    int previews = 0;
                    for (int i = 0; i < pending.Count && Stopwatch.GetElapsedTime(start).TotalSeconds <= 4;)
                    {
                        int count = Math.Min(pending.Count - i, buffer.Length);
                        int needed = Math.Clamp(required - i, 0, count);
                        CollectionsMarshal.AsSpan(pending).Slice(i, count).CopyTo(buffer);
                        var fallback = new WallpaperFont.Samples();
                        foreach (var sample in samples.Values)
                            fallback.IncludeMissing(sample, buffer[..count]);
                        WallpaperFont? face = null;
                        try
                        {
                            face = WallpaperFont.Load(page, data, buffer[..count], cancellation, needed, fallback);
                            faces.Add(face);
                        }
                        catch (Exception error) when (FontUnavailable(error))
                        {
                            // A failed batch is still eligible for the next face.
                        }
                        for (int j = 0; j < count; j++)
                        {
                            if (face != null && clusters.Resolved(buffer[j], face)) continue;
                            unresolved.Add(buffer[j]);
                            if (j < needed) previews++;
                        }
                        i += count;
                    }
                    (pending, unresolved) = (unresolved, pending);
                    required = previews;
                }
                catch (Exception error) when (FontUnavailable(error)) { }
            }
            cancellation.ThrowIfCancellationRequested();
            page.CompleteHints();
            // Deferred masks acquire their atlas slots in CompleteHints.
            var alternates = new Dictionary<int, WallpaperFont>();
            foreach (var face in faces)
                foreach (int scalar in missing)
                    if (!face.Missing(scalar)) alternates.TryAdd(scalar, face);
            foreach (var (name, font) in _fonts)
            {
                Substitute(font, sets[name]);
                if (literals.TryGetValue(name, out var extra)) Substitute(font, extra);
                font.CompletePlans(faces);
            }
            return page.Finish();

            void Substitute(WallpaperFont font, HashSet<int> scalars)
            {
                foreach (int scalar in scalars)
                    if (font.Missing(scalar) && alternates.TryGetValue(scalar, out var face))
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
