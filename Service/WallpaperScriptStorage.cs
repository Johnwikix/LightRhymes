using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
        internal byte[]? Sent;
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
        using var root = JsonDocument.Parse(data, Options);
        if (root.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
    }

    internal void Send(Span<uint> sizes, Span<byte> buffer)
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            sizes[i] = 0;
            if (slot.Sent == slot.Entry.Data) continue;
            lock (Gate)
            {
                slot.Generation = slot.Entry.Generation;
                slot.Sent = slot.Entry.Data;
            }
            slot.Sent.CopyTo(buffer.Slice(i * Limit, Limit));
            sizes[i] = (uint)slot.Sent.Length;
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
                if (entry.Data != slot.Sent)
                {
                    var merged = Merge(slot.Sent!, data, entry.Data);
                    if (merged.Length > Limit) continue;
                    data = merged;
                }
                else slot.Sent = data;
                entry.Data = data;
                entry.Dirty = true;
                if (Stopwatch.GetElapsedTime(entry.LastFlush).TotalSeconds >= 2) entry.Flush();
            }
        }
    }

    private static byte[] Merge(byte[] sent, byte[] incoming, byte[] current)
    {
        using var original = JsonDocument.Parse(sent, Options);
        using var changed = JsonDocument.Parse(incoming, Options);
        using var latest = JsonDocument.Parse(current, Options);
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var item in latest.RootElement.EnumerateObject()) fields.Add(item.Name, item.Value);
        var previous = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var item in original.RootElement.EnumerateObject()) previous.Add(item.Name, item.Value);
        foreach (var item in changed.RootElement.EnumerateObject())
        {
            var name = item.Name;
            if (!previous.Remove(name, out var value) || !JsonElement.DeepEquals(item.Value, value))
                fields[name] = item.Value;
        }
        foreach (var deleted in previous.Keys) fields.Remove(deleted);
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes, new JsonWriterOptions
            { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            foreach (var field in fields)
            {
                writer.WritePropertyName(field.Key);
                field.Value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return bytes.ToArray();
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
