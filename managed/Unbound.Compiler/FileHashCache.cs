using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Unbound.Compiler;

/// <summary>
/// Persistent, stamp-validated SHA-256 content-hash cache stored under the compiler cache
/// directory (<c>file-hashes-v2.bin</c>) plus per-compile memoization of file identity strings.
/// Entries are validated against each target file's <c>(LastWriteTimeUtc.Ticks, Length)</c>
/// stamp (resolving symbolic links and enforcing a 2-second racy-mtime guard so same-tick edits
/// can never serve stale digests), eliminating full-file reads and SHA-256 hashing of unchanged
/// sources and reference assemblies on warm boots.
/// </summary>
internal sealed class FileHashCache
{
    const uint Magic = 0x31434855; // "UHC1"
    const int FormatVersion = 2;
    const int MaxEntries = 65536;
    const long RacyMtimeMarginTicks = TimeSpan.TicksPerSecond * 2;
    internal const string FileName = "file-hashes-v2.bin";

    readonly string? _path;
    long _recordedAtTicks;
    readonly ConcurrentDictionary<string, (long Ticks, long Length, string Hash)> _hashes =
        new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<(string Key, long Ticks, long Length), string> _sessionHashes = new();
    readonly ConcurrentDictionary<string, string> _identities = new(StringComparer.Ordinal);
    volatile bool _dirty;

    internal bool HasPersistedEntries { get; private set; }

    FileHashCache(string? path)
    {
        _path = path;
    }

    bool IsStampSafe(long ticks) =>
        _recordedAtTicks > ticks && (_recordedAtTicks - ticks) >= RacyMtimeMarginTicks;

    internal static FileHashCache Load(string? cacheDir)
    {
        if (string.IsNullOrEmpty(cacheDir))
            return new FileHashCache(null);
        var path = Path.Combine(cacheDir, FileName);
        var cache = new FileHashCache(path);
        if (!File.Exists(path))
            return cache;
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            if (reader.ReadUInt32() != Magic || reader.ReadInt32() != FormatVersion)
            {
                cache._dirty = true;
                return cache;
            }
            long recordedAtTicks = reader.ReadInt64();
            int count = reader.ReadInt32();
            if (count < 0 || count > MaxEntries)
            {
                cache._dirty = true;
                return cache;
            }
            for (int i = 0; i < count; i++)
            {
                string key = reader.ReadString();
                long ticks = reader.ReadInt64();
                long length = reader.ReadInt64();
                string hash = reader.ReadString();
                cache._hashes[key] = (ticks, length, hash);
            }
            if (stream.Position != stream.Length)
            {
                cache._hashes.Clear();
                cache._dirty = true;
                return cache;
            }
            cache._recordedAtTicks = recordedAtTicks;
            cache.HasPersistedEntries = !cache._hashes.IsEmpty;
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is EndOfStreamException || e is FormatException)
        {
            // Corrupt or truncated cache file: start fresh cleanly and rewrite on next save.
            cache._hashes.Clear();
            cache._recordedAtTicks = 0;
            cache.HasPersistedEntries = false;
            cache._dirty = true;
        }
        return cache;
    }

    internal static (string ResolvedPath, long Ticks, long Length, bool Exists) StatTarget(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            return (info.FullName, 0, 0, false);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            try
            {
                if (info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target)
                    info = target;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
            }
            if (!info.Exists)
                return (info.FullName, 0, 0, false);
        }
        return (info.FullName, info.LastWriteTimeUtc.Ticks, info.Length, true);
    }

    /// <summary>Returns the memoized content-addressed <c>path=sha256</c> identity string for this
    /// compile run (reusing the persisted stamp-validated SHA-256 cache when unchanged so mtime-only
    /// rewrites of identical reference, plugin, or analyzer DLLs never invalidate compilation keys).</summary>
    internal string GetFileIdentity(string path)
    {
        return _identities.GetOrAdd(path, p =>
        {
            var (resolved, ticks, length, exists) = StatTarget(p);
            if (!exists)
                return $"{p}:missing";
            try
            {
                var hash = GetHashWithStamp(resolved, p, ticks, length, out _);
                return $"{p}={hash}";
            }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
            {
                return $"{p}:missing";
            }
        });
    }

    /// <summary>Returns the SHA-256 hex digest of <paramref name="path"/>, reusing the persisted
    /// digest when its resolved target <c>(LastWriteTimeUtc.Ticks, Length)</c> stamp matches.</summary>
    internal string GetHash(string path)
    {
        var (resolved, ticks, length, _) = StatTarget(path);
        return GetHashWithStamp(resolved, path, ticks, length, out _);
    }

    /// <summary>Same as <see cref="GetHash(string)"/> when the caller already has the file's
    /// target stamp (for plain non-symlink files, avoiding a duplicate stat).</summary>
    internal string GetHashForPlainFile(string path, long ticks, long length)
    {
        return GetHashWithStamp(path, path, ticks, length, out _);
    }

    /// <summary>Like <see cref="GetHashForPlainFile"/>, returning the raw bytes in
    /// <paramref name="readBytes"/> when a cache miss required reading the file from disk so cold
    /// compiles can reuse the buffer for Roslyn parsing and source-store persistence without
    /// re-reading the file.</summary>
    internal string GetHashForPlainFile(string path, long ticks, long length, out byte[]? readBytes)
    {
        return GetHashWithStamp(path, path, ticks, length, out readBytes);
    }

    string GetHashWithStamp(string cacheKey, string readPath, long ticks, long length, out byte[]? readBytes)
    {
        readBytes = null;
        if (ticks != 0)
        {
            if (_sessionHashes.TryGetValue((cacheKey, ticks, length), out var sessionHash))
                return sessionHash;
            if (_hashes.TryGetValue(cacheKey, out var cached)
                && cached.Ticks == ticks
                && cached.Length == length
                && IsStampSafe(cached.Ticks))
            {
                _sessionHashes[(cacheKey, ticks, length)] = cached.Hash;
                return cached.Hash;
            }
        }
        var bytes = File.ReadAllBytes(readPath);
        readBytes = bytes;
        string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (ticks != 0)
        {
            _sessionHashes[(cacheKey, ticks, length)] = hash;
            if (_hashes.ContainsKey(cacheKey) || _hashes.Count < MaxEntries)
            {
                _hashes[cacheKey] = (ticks, length, hash);
                _dirty = true;
            }
        }
        return hash;
    }

    internal void RecordHash(string path, long ticks, long length, string hash)
    {
        if (ticks == 0) return;
        _sessionHashes[(path, ticks, length)] = hash;
        if (!_hashes.ContainsKey(path) && _hashes.Count >= MaxEntries) return;
        if (_hashes.TryGetValue(path, out var existing)
            && existing.Ticks == ticks
            && existing.Length == length
            && existing.Hash == hash
            && IsStampSafe(existing.Ticks))
            return;
        _hashes[path] = (ticks, length, hash);
        _dirty = true;
    }

    internal void SaveIfDirty()
    {
        if (!_dirty || string.IsNullOrEmpty(_path)) return;
        string? temp = null;
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            long recordedAtTicks = DateTime.UtcNow.Ticks;
            temp = _path + "." + Environment.ProcessId + "." + Environment.CurrentManagedThreadId + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = File.Create(temp))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                var snapshot = _hashes.ToArray();
                int count = Math.Min(snapshot.Length, MaxEntries);
                writer.Write(Magic);
                writer.Write(FormatVersion);
                writer.Write(recordedAtTicks);
                writer.Write(count);
                for (int i = 0; i < count; i++)
                {
                    var (key, val) = snapshot[i];
                    writer.Write(key);
                    writer.Write(val.Ticks);
                    writer.Write(val.Length);
                    writer.Write(val.Hash);
                }
            }
            File.Move(temp, _path, overwrite: true);
            _recordedAtTicks = recordedAtTicks;
            _dirty = false;
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            if (temp != null)
            {
                try { File.Delete(temp); } catch { }
            }
        }
    }
}
