using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using System.Threading;

namespace WinExSpectrumTest.Service;

// Only the IPC thread opens a store. Neither the project path nor a host file
// name is sent to QuickJS. Each slot is one bounded, independently resettable
// JSON object. Inactive projects have no timers or retained in-memory cache.
internal sealed class WallpaperScriptStorage : IDisposable
{
    internal const int Limit = 100_000;

    internal sealed record Location(string Root, string Project, Guid Window)
    {
        private string Prefix => Path.Combine(Root, "SceneStorage",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(Project).ToUpperInvariant()))));

        internal string Screen => Path.Combine(Prefix, Window.ToString("N") + ".json");
        internal string Global => Path.Combine(Prefix, "shared.json");

        internal void Reset()
        {
            lock (Gate)
            {
                Clear(Screen);
                Clear(Global);
            }

            static void Clear(string path)
            {
                if (Open.TryGetValue(path, out var entry))
                {
                    // A reply already in flight belongs to the previous generation.
                    entry.Generation++;
                    entry.Data = "{}"u8.ToArray();
                    entry.Dirty = true;
                    entry.Flush(reportFailure: true);
                }
                else Delete(path);
            }
        }
    }

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, Entry> Open = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false };
    private readonly Slot[] _slots;
    private readonly int _screenGeneration;
    private bool _disposed;
    internal bool Volatile => _slots[0].Entry.Failed || _slots[1].Entry.Failed;
    internal bool MergeExceededLimit { get; private set; }

    private sealed class Entry(string path)
    {
        internal readonly string PathName = path;
        internal int Users, Generation;
        internal volatile byte[] Data = "{}"u8.ToArray();
        internal volatile bool Dirty;
        internal volatile bool Failed;
        internal long LastFlush = Stopwatch.GetTimestamp();

        internal void Flush(bool reportFailure = false)
        {
            if (!Dirty) return;
            LastFlush = Stopwatch.GetTimestamp();
            try
            {
                if (Data.AsSpan().SequenceEqual("{}"u8))
                {
                    Delete(PathName);
                }
                else
                {
                    var folder = Directory.CreateDirectory(Path.GetDirectoryName(PathName)!);
                    if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
                    string temp = Path.Combine(folder.FullName, Path.GetRandomFileName());
                    var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    try
                    {
                        using (file) file.Write(Data);
                        File.Move(temp, PathName, overwrite: true);
                    }
                    catch
                    {
                        File.Delete(temp);
                        throw;
                    }
                }
                Dirty = Failed = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Failed = true;
                if (reportFailure) throw;
            }
        }
    }

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) { }
    }

    private sealed class Slot(Entry entry)
    {
        internal readonly Entry Entry = entry;
        internal byte[]? WorkerData;
        internal int Generation;
    }

    internal WallpaperScriptStorage(Location location)
    {
        string screen = location.Screen, global = location.Global;
        lock (Gate)
        {
            _slots = [Acquire(screen), Acquire(global)];
            _screenGeneration = _slots[0].Entry.Generation;
        }
    }

    private static Slot Acquire(string path)
    {
        if (!Open.TryGetValue(path, out var entry))
        {
            entry = new(path);
            try
            {
                if (File.Exists(path))
                {
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException();
                    using var file = File.OpenRead(path);
                    if (file.Length is < 2 or > Limit) throw new InvalidDataException();
                    var data = new byte[(int)file.Length];
                    file.ReadExactly(data);
                    Validate(data);
                    entry.Data = data;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                entry.Failed = true;
            }
            Open.Add(path, entry);
        }
        entry.Users++;
        return new(entry);
    }

    private static void Validate(byte[] data)
    {
        if (!Utf8.IsValid(data)) throw new InvalidDataException();
        if (data.AsSpan().IndexOf("\\u"u8) < 0)
        {
            using var root = JsonDocument.Parse(data, Options);
            if (root.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
            return;
        }

        // JsonDocument's duplicate check rejects unpaired UTF-16 escapes in
        // names. JSON.stringify can emit those even for nested object keys.
        var reader = new Utf8JsonReader(data);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException();
        var names = new HashSet<string>?[64];
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                var keys = names[reader.CurrentDepth - 1] ??= new(StringComparer.Ordinal);
                if (!keys.Add(ReadName(ref reader))) throw new InvalidDataException();
            }
            else if (reader.TokenType == JsonTokenType.EndObject)
                names[reader.CurrentDepth]?.Clear();
        }
    }

    // The reader has already validated JSON escape syntax. All JSON escapes
    // are accepted by Unescape, which preserves individual UTF-16 code units.
    private static string ReadName(ref Utf8JsonReader reader) => reader.ValueIsEscaped
        ? Regex.Unescape(Encoding.UTF8.GetString(reader.ValueSpan))
        : reader.GetString()!;

    internal void Send(Span<uint> sizes, Span<byte> buffer)
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            sizes[i] = 0;
            if (slot.WorkerData == slot.Entry.Data) continue;
            lock (Gate)
            {
                slot.Generation = slot.Entry.Generation;
                slot.WorkerData = slot.Entry.Data;
            }
            slot.WorkerData.CopyTo(buffer.Slice(i * Limit, Limit));
            sizes[i] = (uint)slot.WorkerData.Length;
        }
    }

    internal void Receive(ReadOnlySpan<uint> sizes, ReadOnlySpan<byte> buffer)
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            var entry = slot.Entry;
            if (sizes[i] == 0)
            {
                // A single write can be followed by hours of read-only ticks.
                if (entry.Dirty && Stopwatch.GetElapsedTime(entry.LastFlush).TotalSeconds >= 2)
                {
                    lock (Gate)
                    {
                        if (Stopwatch.GetElapsedTime(entry.LastFlush).TotalSeconds >= 2) entry.Flush();
                    }
                }
                continue;
            }
            if (sizes[i] > Limit) throw new InvalidDataException();
            byte[] data = buffer.Slice(i * Limit, (int)sizes[i]).ToArray();
            Validate(data);
            lock (Gate)
            {
                // Reset reloads this screen asynchronously. Discard all writes
                // from its retired worker, including a later destroy() callback.
                // Other windows may resume writing after receiving the reset.
                if (_screenGeneration != _slots[0].Entry.Generation || slot.Generation != entry.Generation) continue;
                // Concurrent windows can edit different keys between two
                // ticks. Apply only this worker's changes to the latest object.
                // destroy() can reply without another Send. Its edits must be
                // compared with what the worker saw, even on quota rejection.
                var baseline = slot.WorkerData ?? throw new InvalidDataException();
                slot.WorkerData = data;
                if (entry.Data != baseline)
                {
                    var merged = Merge(baseline, data, entry.Data);
                    if (merged == null)
                    {
                        // Send will restore the last committed snapshot next tick.
                        MergeExceededLimit = true;
                        continue;
                    }
                    data = merged;
                }
                entry.Data = data;
                entry.Dirty = true;
                if (Stopwatch.GetElapsedTime(entry.LastFlush).TotalSeconds >= 2) entry.Flush();
            }
        }
    }

    private readonly record struct Field(ReadOnlyMemory<byte> Pair, ReadOnlyMemory<byte> Value);

    // All three snapshots have already passed Validate. Keep the worker's
    // exact UTF-8 spelling for quota accounting and escaped lone surrogates.
    private static Dictionary<string, Field> Fields(byte[] data)
    {
        var fields = new Dictionary<string, Field>(StringComparer.Ordinal);
        var reader = new Utf8JsonReader(data);
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            int start = (int)reader.TokenStartIndex;
            string key = ReadName(ref reader);
            reader.Read();
            int value = (int)reader.TokenStartIndex;
            reader.Skip();
            int end = (int)reader.BytesConsumed;
            fields.Add(key, new(data.AsMemory(start, end - start), data.AsMemory(value, end - value)));
        }
        return fields;
    }

    private static bool Equivalent(Field before, Field after)
    {
        if (before.Value.Span.SequenceEqual(after.Value.Span)) return true;
        // A previous host may have escaped characters that QuickJS now
        // writes literally. Don't overwrite another window's edit on reload.
        using var original = JsonDocument.Parse(before.Value);
        using var changed = JsonDocument.Parse(after.Value);
        try { return JsonElement.DeepEquals(original.RootElement, changed.RootElement); }
        catch (InvalidOperationException) { return false; } // Unpaired UTF-16 escape.
    }

    private static byte[]? Merge(byte[] sent, byte[] incoming, byte[] current)
    {
        var fields = Fields(current);
        var previous = Fields(sent);
        foreach (var (key, item) in Fields(incoming))
            if (!previous.Remove(key, out var value) || !Equivalent(value, item))
                fields[key] = item;
        foreach (var deleted in previous.Keys) fields.Remove(deleted);
        int length = 2 + Math.Max(0, fields.Count - 1);
        foreach (var field in fields.Values) length += field.Pair.Length;
        if (length > Limit) return null;
        var bytes = new byte[length];
        int offset = 0;
        bytes[offset++] = (byte)'{';
        foreach (var field in fields.Values)
        {
            if (offset > 1) bytes[offset++] = (byte)',';
            field.Pair.Span.CopyTo(bytes.AsSpan(offset));
            offset += field.Pair.Length;
        }
        bytes[offset] = (byte)'}';
        return bytes;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (Gate)
        {
            foreach (var slot in _slots)
            {
                slot.Entry.Flush();
                if (--slot.Entry.Users == 0) Open.Remove(slot.Entry.PathName);
            }
        }
    }
}
