using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor
{
    /// <summary>
    /// What the project's import at a session's start imports, as the Editor's import at its
    /// start does (matches the Unity 6000.0.71f1 Editor, tests/projects/firstimport): every asset
    /// of a project opened for the first time (no import record), else the assets new or changed
    /// since the last session (their file or their <c>.meta</c>; a file only touched is not, except
    /// an uncached asset larger than 64 KiB whose first-open hash was deferred, which hashes and
    /// upgrades on its first mtime change — see <c>docs/COMPATIBILITY_GAPS.md</c>), with
    /// the assets deleted and those moved (same GUID, another path, not listed as imported unless
    /// changed). The assets are those of the asset database (<c>Assets</c> and its files and
    /// folders, the packages' files and folders) and the project's settings files
    /// (<c>ProjectSettings/&lt;manager&gt;.asset</c>); the Editor also lists two files of its own
    /// <c>Library/</c>, which Unbound does not have. Their order is the database's (the Editor's is
    /// a hash order Unity does not specify).
    /// Unbound keeps what it saw of each asset (GUID, size, time, content hash of the file and of its
    /// <c>.meta</c>) in <c>ImportRecord.bin</c> of its project directory: written after the start's
    /// import and its writes, and as the session ends for the files the session itself wrote, moved
    /// or deleted, so that those are not imported again at the next start (the Editor imports them
    /// during the session) while changes made outside are.
    /// </summary>
    internal static class ProjectImports
    {
        /// <summary>The record's format; a record of another format is not used (a first open).</summary>
        internal const int FormatVersion = 4;
        const int LegacyJsonFormatVersion = 1;
        internal const string RecordFile = "ImportRecord.bin";
        internal const string LegacyRecordFile = "ImportRecord.json";

        // 8-byte binary header magic: ASCII "UBIMPREC".
        static ReadOnlySpan<byte> BinaryMagic => "UBIMPREC"u8;
        const int HeaderBytes = 20; // 8 magic + 4 version + 4 count + 4 flags
        const int FooterBytes = 4;  // 4 IEEE CRC-32
        const int MinEntryBytes = 22; // 2 path varints + 1 guid tag + 1 size + 8 time + 1 hash + 1 metaSize + 8 metaTime + 1 metaHash - conservative lower bound (22)
        const int MaxPathBytes = 65536;
        const int MaxStringBytes = 65536;
        const int BufferBytes = 65536;

        internal enum ContentHashKind : byte
        {
            Empty = 0,
            Folder = 1,
            Unreadable = 2,
            Sha256 = 3,
            Other = 4,
            Blake3 = 5,
            /// <summary>First-open large asset whose content hash was deferred until its size or
            /// timestamp changes (warm opens match on size+time; any change computes BLAKE3).</summary>
            Deferred = 6,
        }

        /// <summary>Compact content hash value avoiding per-asset 64-char hex string allocations.</summary>
        internal readonly struct ContentHash : IEquatable<ContentHash>
        {
            internal readonly ContentHashKind Kind;
            readonly ulong m_H0;
            readonly ulong m_H1;
            readonly ulong m_H2;
            readonly ulong m_H3;
            readonly string m_Other;

            internal static readonly ContentHash Empty = default;
            internal static readonly ContentHash Folder = new ContentHash(ContentHashKind.Folder);
            internal static readonly ContentHash Unreadable = new ContentHash(ContentHashKind.Unreadable);
            internal static readonly ContentHash Deferred = new ContentHash(ContentHashKind.Deferred);

            ContentHash(ContentHashKind kind)
            {
                Kind = kind;
                m_H0 = m_H1 = m_H2 = m_H3 = 0;
                m_Other = null;
            }

            ContentHash(ContentHashKind kind, ulong h0, ulong h1, ulong h2, ulong h3)
            {
                Kind = kind;
                m_H0 = h0;
                m_H1 = h1;
                m_H2 = h2;
                m_H3 = h3;
                m_Other = null;
            }

            internal ContentHash(string other)
            {
                if (string.IsNullOrEmpty(other))
                {
                    Kind = ContentHashKind.Empty;
                    m_H0 = m_H1 = m_H2 = m_H3 = 0;
                    m_Other = null;
                }
                else
                {
                    Kind = ContentHashKind.Other;
                    m_H0 = m_H1 = m_H2 = m_H3 = 0;
                    m_Other = other;
                }
            }

            internal bool IsEmpty => Kind == ContentHashKind.Empty;
            internal string OtherText => m_Other ?? "";

            internal static ContentHash FromSha256(ReadOnlySpan<byte> digest) => new ContentHash(
                ContentHashKind.Sha256,
                BinaryPrimitives.ReadUInt64LittleEndian(digest),
                BinaryPrimitives.ReadUInt64LittleEndian(digest.Slice(8)),
                BinaryPrimitives.ReadUInt64LittleEndian(digest.Slice(16)),
                BinaryPrimitives.ReadUInt64LittleEndian(digest.Slice(24)));

            internal static ContentHash FromBlake3(ReadOnlySpan<byte> digest) => new ContentHash(
                ContentHashKind.Blake3,
                BinaryPrimitives.ReadUInt64LittleEndian(digest),
                BinaryPrimitives.ReadUInt64LittleEndian(digest.Slice(8)),
                BinaryPrimitives.ReadUInt64LittleEndian(digest.Slice(16)),
                BinaryPrimitives.ReadUInt64LittleEndian(digest.Slice(24)));

            internal void WriteSha256(Span<byte> dest)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(dest, m_H0);
                BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(8), m_H1);
                BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(16), m_H2);
                BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(24), m_H3);
            }

            internal static ContentHash FromLegacyString(string value)
            {
                if (string.IsNullOrEmpty(value)) return Empty;
                if (value == "folder") return Folder;
                if (value == "unreadable") return Unreadable;
                if (value.Length == 64)
                {
                    Span<byte> raw = stackalloc byte[32];
                    if (TryParseHex(value, raw, allowMixedCase: true, out _)) return FromSha256(raw);
                }
                return new ContentHash(value);
            }

            public bool Equals(ContentHash other)
            {
                if (Kind != other.Kind) return false;
                return Kind switch
                {
                    ContentHashKind.Sha256 or ContentHashKind.Blake3 => m_H0 == other.m_H0 && m_H1 == other.m_H1 && m_H2 == other.m_H2 && m_H3 == other.m_H3,
                    ContentHashKind.Other => string.Equals(m_Other, other.m_Other, StringComparison.Ordinal),
                    _ => true,
                };
            }

            public override bool Equals(object obj) => obj is ContentHash other && Equals(other);

            public override int GetHashCode() => Kind switch
            {
                ContentHashKind.Sha256 or ContentHashKind.Blake3 => HashCode.Combine((int)Kind, m_H0, m_H1, m_H2, m_H3),
                ContentHashKind.Other => HashCode.Combine((int)Kind, m_Other),
                _ => (int)Kind,
            };

            public static bool operator ==(ContentHash a, ContentHash b) => a.Equals(b);
            public static bool operator !=(ContentHash a, ContentHash b) => !a.Equals(b);
        }

        internal sealed class Changes
        {
            internal string[] Imported = Array.Empty<string>();
            internal string[] Deleted = Array.Empty<string>();
            internal string[] Moved = Array.Empty<string>();
            internal string[] MovedFrom = Array.Empty<string>();
            /// <summary>No record: the project's first open.</summary>
            internal bool First;
        }

        /// <summary>An asset as the session's import finds it: its project path, GUID and file.</summary>
        internal readonly struct Asset
        {
            internal readonly string Path;
            internal readonly string Guid;
            internal readonly string File;

            internal Asset(string path, string guid, string file)
            {
                Path = path;
                Guid = guid ?? "";
                File = file;
            }
        }

        internal sealed class Entry
        {
            public string Path { get; set; }
            public string Guid { get; set; }
            public long Size { get; set; }
            public long Time { get; set; }
            public ContentHash Hash { get; set; }
            public long MetaSize { get; set; }
            public long MetaTime { get; set; }
            public ContentHash MetaHash { get; set; }
        }

        sealed class LegacyEntry
        {
            public string Path { get; set; }
            public string Guid { get; set; }
            public long Size { get; set; }
            public long Time { get; set; }
            public string Hash { get; set; }
            public long MetaSize { get; set; }
            public long MetaTime { get; set; }
            public string MetaHash { get; set; }
        }

        sealed class LegacyRecord
        {
            public int Format { get; set; }
            public List<LegacyEntry> Assets { get; set; }
        }

        static bool s_Taken;
        /// <summary>The record the session's end brings up to date (null: no record kept).</summary>
        static List<Entry> s_Base;
        static List<Entry> s_Pending;
        static bool s_PendingMatchesDisk;
        static bool s_BaseMatchesDisk;
        /// <summary>The project paths the session wrote, imported, created, moved or deleted.</summary>
        static readonly HashSet<string> s_Written = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>The folders the session moved, copied or deleted whole: all they hold.</summary>
        static readonly HashSet<string> s_WrittenTrees = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>Each asset of the database as the session last saw it (the start's scan, then
        /// what Unbound wrote and imported): a Refresh imports again what changed on disk since
        /// (null: no project, nothing is compared).</summary>
        static Dictionary<string, Entry> s_Session;
        internal static bool HasSession => s_Session != null;
        /// <summary>What Unbound wrote since the session view last took it in (a folder with
        /// everything it holds): taken in again without being reported.</summary>
        static readonly HashSet<string> s_Unseen = new HashSet<string>(StringComparer.Ordinal);
        static readonly HashSet<string> s_UnseenTrees = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>The start's import, once per process: null after the first call, and for a
        /// session relaunched for a script edit (its start lists nothing and the record stays as it
        /// is, so the next start lists what changed meanwhile; the Editor imports the edit during
        /// the session). The record is written by <see cref="CommitStart"/>, once the start's
        /// postprocessing and its writes are done. Without the native side (unit tests) there is
        /// no project: null.</summary>
        internal static Changes TakeStart()
        {
            if (s_Taken) return null;
            s_Taken = true;
            if (!Native.IsReady || string.IsNullOrEmpty(ProjectInfo.ProjectPath)) return null;
            var file = RecordPath();
            if (EditorInitialization.ContinuesScriptReload())
            {
                s_Base = Load(file, out _);
                // As the last session left the record: what changed outside since is found by a Refresh.
                See(s_Base);
                return null;
            }
            var changes = Scan(ProjectAssets(), file, out s_Pending, out s_PendingMatchesDisk);
            See(s_Pending);
            return changes;
        }

        /// <summary>Writes the record of what the start's import found, with the files the start
        /// itself wrote as they are now.</summary>
        internal static void CommitStart()
        {
            if (s_Pending == null) return;
            s_Base = s_Pending;
            s_Pending = null;
            if (s_PendingMatchesDisk && s_Written.Count == 0 && s_WrittenTrees.Count == 0)
            {
                s_PendingMatchesDisk = false;
                s_BaseMatchesDisk = true;
                return;
            }
            s_PendingMatchesDisk = false;
            s_BaseMatchesDisk = false;
            Settle();
        }

        static int s_WriteGeneration;
        internal static int WriteGeneration => s_WriteGeneration;

        /// <summary>Unbound wrote, imported, created, moved or deleted <paramref name="file"/> (a
        /// project path or a file of the project; a .meta stands for its asset); with
        /// <paramref name="tree"/>, a folder with everything it holds (a move, a copy, a deletion).</summary>
        internal static void Wrote(string file, bool tree = false)
        {
            var path = AssetPathOf(file);
            if (path == null) return;
            s_WriteGeneration++;
            ScriptedImporterArtifactCache.ClearSessionMemo();
            s_Written.Add(path);
            if (tree) s_WrittenTrees.Add(path);
            s_BaseMatchesDisk = false;
            if (s_Session == null) return;
            s_Unseen.Add(path);
            if (tree) s_UnseenTrees.Add(path);
        }

        static void See(List<Entry> entries)
        {
            if (entries == null) return;
            s_Session = new Dictionary<string, Entry>(entries.Count, StringComparer.Ordinal);
            foreach (var e in entries) s_Session[e.Path] = e;
        }

        /// <summary>A write of Unbound's has ended (the outermost AssetDatabase write): what it
        /// wrote is taken into the session view as it is now, so that only a later change of a
        /// file is imported again by a Refresh. What a folder write holds is taken in at the next
        /// Refresh (a change between the two is not found: unmeasured).</summary>
        static string PhysicalRoot() =>
            !string.IsNullOrEmpty(ProjectInfo.ProjectRootPath) ? ProjectInfo.ProjectRootPath : ProjectInfo.ProjectPath;

        internal static void SeeWrites()
        {
            if (s_Session == null || s_Unseen.Count == 0) return;
            var root = PhysicalRoot();
            var packages = Packages();
            var toObserve = new List<Asset>();
            var knowns = new List<Entry>();
            foreach (var path in s_Unseen)
            {
                if (s_UnseenTrees.Contains(path)) continue;
                var file = Physical(root, packages, path);
                s_Session.TryGetValue(path, out var known);
                if (file != null && (File.Exists(file) || Directory.Exists(file)))
                {
                    toObserve.Add(new Asset(path, known?.Guid, file));
                    knowns.Add(known);
                }
                else
                {
                    s_Session.Remove(path);
                }
            }
            if (toObserve.Count > 0)
            {
                var observed = ObserveBatch(toObserve, knowns);
                for (int i = 0; i < observed.Length; i++)
                    s_Session[observed[i].Path] = observed[i];
            }
            s_Unseen.Clear();
        }

        /// <summary>AssetDatabase.Refresh: the editable assets of the database whose file or .meta
        /// changed since the session last saw them (a file only touched has not once hashed; an
        /// uncached >64 KiB asset whose first-open hash was deferred upgrades to BLAKE3 on its
        /// first mtime change), in the database's order; the session view takes them in. Assets new
        /// to the session view are taken in without being listed (the refresh lists them as new),
        /// and so is what a folder write held.</summary>
        internal static List<string> ChangedSinceSeen()
        {
            var changed = new List<string>();
            if (s_Session == null) return changed;
            SeeWrites();
            var root = PhysicalRoot();
            var packages = Packages();
            var paths = AssetDatabase.GetAllAssetPaths();
            var toObserve = new List<Asset>(paths.Length);
            var knowns = new List<Entry>(paths.Length);
            foreach (var path in paths)
            {
                if (!AssetDatabase.Editable(path)) continue;
                var file = Physical(root, packages, path);
                if (file == null) continue;
                s_Session.TryGetValue(path, out var known);
                toObserve.Add(new Asset(path, AssetDatabase.AssetPathToGUID(path), file));
                knowns.Add(known);
            }
            var observed = ObserveBatch(toObserve, knowns);
            for (int i = 0; i < observed.Length; i++)
            {
                var now = observed[i];
                var known = knowns[i];
                if (known != null && !InUnseenTree(now.Path) && !SameContent(now, known))
                    changed.Add(now.Path);
                s_Session[now.Path] = now;
            }
            s_UnseenTrees.Clear();
            return changed;
        }

        /// <summary>AssetDatabase.ImportAsset of an asset: whether its file or .meta changed since
        /// the session last saw it; the session view takes it in.</summary>
        internal static bool ChangedSinceSeen(string path)
        {
            if (s_Session == null || string.IsNullOrEmpty(path)) return false;
            SeeWrites();
            var file = Physical(PhysicalRoot(), Packages(), path);
            if (file == null || !s_Session.TryGetValue(path, out var known)) return false;
            var now = ObserveSingle(new Asset(path, known.Guid, file), known);
            s_Session[path] = now;
            return !InUnseenTree(path) && !SameContent(now, known);
        }

        static bool InUnseenTree(string path)
        {
            if (s_UnseenTrees.Count == 0) return false;
            for (int slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
                if (s_UnseenTrees.Contains(path.Substring(0, slash))) return true;
            return s_UnseenTrees.Contains(path);
        }

        static Dictionary<string, string> s_Packages;

        /// <summary>The registered packages' folders by name (they do not change in a session).</summary>
        static Dictionary<string, string> Packages()
        {
            if (s_Packages != null) return s_Packages;
            var packages = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var package in PackageManager.PackageInfo.GetAllRegisteredPackages())
                if (!string.IsNullOrEmpty(package.resolvedPath)) packages[package.name] = package.resolvedPath;
            return s_Packages = packages;
        }

        /// <summary>The asset a project path or a file of the project stands for (a .meta for its
        /// asset), or null.</summary>
        internal static string AssetPathOf(string file)
        {
            if (string.IsNullOrEmpty(file)) return null;
            var path = file.Replace('\\', '/');
            if (System.IO.Path.IsPathRooted(path))
            {
                // A file of the project view the game runs in, or of the project itself.
                path = Below(ProjectInfo.ProjectPath, path) ?? Below(ProjectInfo.ProjectRootPath, path);
                if (path == null) return null;
            }
            if (path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) path = path.Substring(0, path.Length - ".meta".Length);
            return path.TrimEnd('/');
        }

        /// <summary>A file's path relative to a folder it is in, or null.</summary>
        static string Below(string root, string file)
        {
            if (string.IsNullOrEmpty(root)) return null;
            var relative = System.IO.Path.GetRelativePath(System.IO.Path.GetFullPath(root), System.IO.Path.GetFullPath(file)).Replace('\\', '/');
            return relative == "." || relative.StartsWith("../", StringComparison.Ordinal) || System.IO.Path.IsPathRooted(relative) ? null : relative;
        }

        static bool IsWritten(string path)
        {
            if (s_Written.Contains(path)) return true;
            for (int slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
                if (s_WrittenTrees.Contains(path.Substring(0, slash))) return true;
            return false;
        }

        /// <summary>The session ends: the record takes what the session itself wrote, created, moved
        /// or deleted as it is now; every other asset keeps its recorded state, so a change made
        /// outside during the session is imported at the next start.</summary>
        internal static void Settle()
        {
            if (s_Base == null) return;
            if (s_BaseMatchesDisk && s_Written.Count == 0 && s_WrittenTrees.Count == 0) return;
            if (s_Written.Count == 0 && s_WrittenTrees.Count == 0)
            {
                Save(RecordPath(), s_Base);
                s_BaseMatchesDisk = true;
                return;
            }
            Settle(ProjectAssets(), RecordPath());
            s_BaseMatchesDisk = true;
        }

        /// <summary><see cref="Settle()"/> of these assets into this record file.</summary>
        internal static void Settle(IReadOnlyList<Asset> assets, string file)
        {
            if (s_Base == null) return;
            var known = new Dictionary<string, Entry>(s_Base.Count, StringComparer.Ordinal);
            foreach (var e in s_Base) known[e.Path] = e;
            var writtenAssets = new List<Asset>();
            var writtenBefore = new List<Entry>();
            var writtenIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var a in assets)
            {
                if (IsWritten(a.Path))
                {
                    known.TryGetValue(a.Path, out var before);
                    writtenIndex[a.Path] = writtenAssets.Count;
                    writtenAssets.Add(a);
                    writtenBefore.Add(before);
                }
            }
            var observedWritten = writtenAssets.Count > 0 ? ObserveBatch(writtenAssets, writtenBefore) : Array.Empty<Entry>();
            var now = new List<Entry>(assets.Count);
            var seen = new HashSet<string>(assets.Count, StringComparer.Ordinal);
            foreach (var a in assets)
            {
                seen.Add(a.Path);
                if (writtenIndex.TryGetValue(a.Path, out int wi)) now.Add(observedWritten[wi]);
                else if (known.TryGetValue(a.Path, out var before)) now.Add(before);
            }
            // Gone from the project: kept unless the session removed it (the next start lists it deleted).
            foreach (var e in s_Base)
                if (!seen.Contains(e.Path) && !IsWritten(e.Path)) now.Add(e);
            Save(file, now);
            s_Base = now;
        }

        /// <summary>The record the session's end brings up to date (tests).</summary>
        internal static void BaseForTests(List<Entry> entries)
        {
            s_Base = entries;
            s_BaseMatchesDisk = false;
        }

        static string RecordPath() => ProjectInfo.UnboundPath(RecordFile);

        /// <summary>The assets the import covers, in the database's order, then the settings files.</summary>
        static List<Asset> ProjectAssets()
        {
            var root = PhysicalRoot();
            var packages = Packages();
            var paths = AssetDatabase.GetAllAssetPaths();
            var settings = SettingsAssets.ProjectFiles();
            var assets = new List<Asset>(paths.Length + settings.Count);
            foreach (var path in paths)
                assets.Add(new Asset(path, AssetDatabase.AssetPathToGUID(path), Physical(root, packages, path)));
            foreach (var path in settings)
                assets.Add(new Asset(path, "", System.IO.Path.Combine(root, path)));
            return assets;
        }

        /// <summary>The file of a project path; null for a package Unbound has no folder of (built-in
        /// module packages).</summary>
        static string Physical(string root, Dictionary<string, string> packages, string path)
        {
            if (!path.StartsWith("Packages/", StringComparison.Ordinal)) return System.IO.Path.Combine(root, path);
            var rest = path.Substring("Packages/".Length);
            int slash = rest.IndexOf('/');
            var name = slash < 0 ? rest : rest.Substring(0, slash);
            if (!packages.TryGetValue(name, out var folder)) return null;
            return slash < 0 ? folder : System.IO.Path.Combine(folder, rest.Substring(slash + 1));
        }

        /// <summary>The changes since the record in <paramref name="recordFile"/> (all assets imported
        /// when it is missing or of another format), and the record of the assets as they are.</summary>
        internal static Changes Scan(IReadOnlyList<Asset> assets, string recordFile, out List<Entry> now) =>
            Scan(assets, recordFile, out now, out _);

        internal static Changes Scan(IReadOnlyList<Asset> assets, string recordFile, out List<Entry> now, out bool matchesDisk)
        {
            var old = Load(recordFile, out var fromLegacy);
            var byPath = new Dictionary<string, Entry>(old?.Count ?? 0, StringComparer.Ordinal);
            var byGuid = new Dictionary<string, Entry>(old?.Count ?? 0, StringComparer.OrdinalIgnoreCase);
            if (old != null)
                foreach (var e in old)
                {
                    byPath[e.Path] = e;
                    if (e.Guid.Length > 0) byGuid[e.Guid] = e;
                }
            var current = new HashSet<string>(assets.Count, StringComparer.Ordinal);
            foreach (var a in assets) current.Add(a.Path);

            var changes = new Changes { First = old == null };
            var imported = new List<string>();
            var moved = new List<string>();
            var movedFrom = new List<string>();
            var gone = new HashSet<string>(StringComparer.Ordinal);
            int count = assets.Count;
            var froms = old != null ? new Entry[count] : null;
            var knownForAsset = new Entry[count];
            for (int i = 0; i < count; i++)
            {
                var a = assets[i];
                byPath.TryGetValue(a.Path, out var before);
                Entry from = null;
                if (before == null && a.Guid.Length > 0 && byGuid.TryGetValue(a.Guid, out var other) && !current.Contains(other.Path))
                    from = other;
                if (froms != null) froms[i] = from;
                knownForAsset[i] = before ?? from;
            }
            var entries = ObserveBatch(assets, knownForAsset, allowDeferredLarge: old == null);
            now = new List<Entry>(count);
            bool exact = old != null && old.Count == count;
            for (int i = 0; i < count; i++)
            {
                var a = assets[i];
                var entry = entries[i];
                now.Add(entry);
                if (exact && !SameEntry(entry, old[i])) exact = false;
                if (old == null) imported.Add(a.Path);
                else if (froms[i] is { } from)
                {
                    moved.Add(a.Path);
                    movedFrom.Add(from.Path);
                    gone.Add(from.Path);
                    if (!SameContent(entry, from)) imported.Add(a.Path);
                }
                else
                {
                    byPath.TryGetValue(a.Path, out var before);
                    if (before == null || !SameContent(entry, before)) imported.Add(a.Path);
                }
            }
            var deleted = new List<string>();
            if (old != null)
                foreach (var e in old)
                    if (!current.Contains(e.Path) && !gone.Contains(e.Path)) deleted.Add(e.Path);
            changes.Imported = imported.ToArray();
            changes.Deleted = deleted.ToArray();
            changes.Moved = moved.ToArray();
            changes.MovedFrom = movedFrom.ToArray();
            matchesDisk = !fromLegacy && exact && imported.Count == 0 && deleted.Count == 0 && moved.Count == 0;
            return changes;
        }

        static Entry ObserveSingle(Asset a, Entry known)
        {
            if (Native.HasCallBinary)
                return ObserveBatch(new[] { a }, new[] { known })[0];
            return Observe(a, known);
        }

        static Entry[] ObserveBatch(IReadOnlyList<Asset> assets, IReadOnlyList<Entry> knowns, bool allowDeferredLarge = false)
        {
            int count = assets.Count;
            if (count == 0) return Array.Empty<Entry>();
            if (Native.HasCallBinary && TryObserveBatchNative(assets, knowns, allowDeferredLarge, out var nativeEntries))
                return nativeEntries;
            var entries = new Entry[count];
            if (count >= 64 && Environment.ProcessorCount > 1)
            {
                int workers = Math.Min(Environment.ProcessorCount, 16);
                int rangeSize = Math.Clamp(count / (workers * 16), 16, 256);
                Parallel.ForEach(
                    Partitioner.Create(0, count, rangeSize),
                    new ParallelOptions { MaxDegreeOfParallelism = workers },
                    () => new HashScratch(),
                    (range, _, scratch) =>
                    {
                        for (int i = range.Item1; i < range.Item2; i++)
                            entries[i] = Observe(assets[i], knowns[i], scratch);
                        return scratch;
                    },
                    scratch => scratch.Dispose());
            }
            else
            {
                using var scratch = new HashScratch();
                for (int i = 0; i < count; i++)
                    entries[i] = Observe(assets[i], knowns[i], scratch);
            }
            return entries;
        }

        static ReadOnlySpan<byte> MetaSuffixUtf8 => ".meta"u8;

        static bool TryObserveBatchNative(IReadOnlyList<Asset> assets, IReadOnlyList<Entry> knowns, bool allowDeferredLarge, out Entry[] entries)
        {
            const int respEntryBytes = 1 + 8 + 8 + 32;
            const byte FlagHasKnown = 1;
            const byte FlagAllowDeferredLarge = 2;
            int count = assets.Count;
            int itemCount = count * 2;
            byte[] resp;
            try
            {
                int totalBytes = 4;
                for (int i = 0; i < count; i++)
                {
                    var file = assets[i].File;
                    int fLen = string.IsNullOrEmpty(file) ? 0 : Encoding.UTF8.GetByteCount(file);
                    int mLen = fLen == 0 ? 0 : fLen + MetaSuffixUtf8.Length;
                    totalBytes += (4 + fLen + 1 + 8 + 8) + (4 + mLen + 1 + 8 + 8);
                }
                var req = new byte[totalBytes];
                BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(0, 4), (uint)itemCount);
                int pos = 4;
                for (int i = 0; i < count; i++)
                {
                    var file = assets[i].File;
                    var k = knowns[i];
                    bool hasKnownFile = k != null && (k.Hash.Kind == ContentHashKind.Blake3 || k.Hash.Kind == ContentHashKind.Sha256 || k.Hash.Kind == ContentHashKind.Deferred);
                    bool hasKnownMeta = k != null && (k.MetaHash.Kind == ContentHashKind.Blake3 || k.MetaHash.Kind == ContentHashKind.Sha256);
                    byte fileFlags = (byte)((hasKnownFile ? FlagHasKnown : 0) | (allowDeferredLarge ? FlagAllowDeferredLarge : 0));
                    byte metaFlags = hasKnownMeta ? FlagHasKnown : (byte)0;
                    WriteNativeStatRequest(req, ref pos, file, appendMeta: false, fileFlags, k?.Size ?? -1, k?.Time ?? 0);
                    WriteNativeStatRequest(req, ref pos, file, appendMeta: true, metaFlags, k?.MetaSize ?? -1, k?.MetaTime ?? 0);
                }
                Native.CallBinary("project-imports-stat", "{}", req, out resp);
            }
            catch (Exception)
            {
                entries = null;
                return false;
            }
            if (resp == null || resp.Length != itemCount * respEntryBytes)
            {
                entries = null;
                return false;
            }
            entries = new Entry[count];
            var span = resp.AsSpan();
            HashScratch shaScratch = null;
            try
            {
                for (int i = 0; i < count; i++)
                {
                    var a = assets[i];
                    var k = knowns[i];
                    ReadNativeStatResponse(span.Slice((i * 2) * respEntryBytes, respEntryBytes),
                        a.File, appendMeta: false, k?.Hash ?? ContentHash.Empty, ref shaScratch,
                        out var size, out var time, out var hash);
                    ReadNativeStatResponse(span.Slice((i * 2 + 1) * respEntryBytes, respEntryBytes),
                        a.File, appendMeta: true, k?.MetaHash ?? ContentHash.Empty, ref shaScratch,
                        out var metaSize, out var metaTime, out var metaHash);
                    entries[i] = new Entry
                    {
                        Path = a.Path,
                        Guid = a.Guid,
                        Size = size,
                        Time = time,
                        Hash = hash,
                        MetaSize = metaSize,
                        MetaTime = metaTime,
                        MetaHash = metaHash,
                    };
                }
            }
            finally
            {
                shaScratch?.Dispose();
            }
            return true;
        }

        static void WriteNativeStatRequest(byte[] req, ref int pos, string file, bool appendMeta, byte flags, long knownSize, long knownTime)
        {
            if (string.IsNullOrEmpty(file))
            {
                BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(pos, 4), 0u);
                pos += 4;
            }
            else
            {
                int baseLen = Encoding.UTF8.GetByteCount(file);
                int totalLen = appendMeta ? baseLen + MetaSuffixUtf8.Length : baseLen;
                BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(pos, 4), (uint)totalLen);
                pos += 4;
                int written = Encoding.UTF8.GetBytes(file, 0, file.Length, req, pos);
                pos += written;
                if (appendMeta)
                {
                    MetaSuffixUtf8.CopyTo(req.AsSpan(pos, MetaSuffixUtf8.Length));
                    pos += MetaSuffixUtf8.Length;
                }
            }
            req[pos++] = flags;
            BinaryPrimitives.WriteInt64LittleEndian(req.AsSpan(pos, 8), knownSize);
            pos += 8;
            BinaryPrimitives.WriteInt64LittleEndian(req.AsSpan(pos, 8), knownTime);
            pos += 8;
        }

        static void ReadNativeStatResponse(
            ReadOnlySpan<byte> rec,
            string file,
            bool appendMeta,
            ContentHash knownHash,
            ref HashScratch shaScratch,
            out long size,
            out long time,
            out ContentHash hash)
        {
            byte status = rec[0];
            size = BinaryPrimitives.ReadInt64LittleEndian(rec.Slice(1, 8));
            time = BinaryPrimitives.ReadInt64LittleEndian(rec.Slice(9, 8));
            hash = status switch
            {
                0 => ContentHash.Empty,
                1 => ContentHash.Folder,
                2 => knownHash,
                3 => ContentHash.FromBlake3(rec.Slice(17, 32)),
                4 => ContentHash.Unreadable,
                5 => ContentHash.Deferred,
                _ => ContentHash.Empty,
            };
            // Migrated legacy SHA-256 entry whose mtime/size changed: compare SHA-256 before
            // switching to BLAKE3 so mtime-only touches on unchanged files stay unchanged.
            if (status == 3 && knownHash.Kind == ContentHashKind.Sha256 && !string.IsNullOrEmpty(file))
            {
                shaScratch ??= new HashScratch();
                string target = appendMeta ? file + ".meta" : file;
                if (TryHashFileSha256(target, shaScratch, out var currentSha) && currentSha == knownHash)
                    hash = knownHash;
            }
        }

        sealed class HashScratch : IDisposable
        {
            internal readonly byte[] Buffer = new byte[BufferBytes];
            IncrementalHash m_Sha256;

            internal IncrementalHash Sha256 => m_Sha256 ??= IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            public void Dispose() => m_Sha256?.Dispose();
        }

        static bool SameEntry(Entry a, Entry b) =>
            a.Path == b.Path && a.Guid == b.Guid
            && a.Size == b.Size && a.Time == b.Time && a.Hash == b.Hash
            && a.MetaSize == b.MetaSize && a.MetaTime == b.MetaTime && a.MetaHash == b.MetaHash;

        static bool SameContent(Entry a, Entry b) =>
            a.Hash == b.Hash && a.MetaHash == b.MetaHash && a.MetaSize == b.MetaSize;

        /// <summary>The asset's entry now; a file whose size and time are those recorded keeps its
        /// recorded hash, any other is hashed.</summary>
        static Entry Observe(Asset a, Entry known, HashScratch scratch = null)
        {
            var entry = new Entry { Path = a.Path, Guid = a.Guid };
            Stat(a.File, known == null ? null : (known.Size, known.Time, known.Hash), scratch, out var size, out var time, out var hash);
            entry.Size = size;
            entry.Time = time;
            entry.Hash = hash;
            Stat(a.File == null ? null : a.File + ".meta", known == null ? null : (known.MetaSize, known.MetaTime, known.MetaHash), scratch, out size, out time, out hash);
            entry.MetaSize = size;
            entry.MetaTime = time;
            entry.MetaHash = hash;
            return entry;
        }

        /// <summary>A file's size, time and content hash; a folder is <see cref="ContentHash.Folder"/>
        /// (its contents are assets of their own), what does not exist size -1.</summary>
        static void Stat(string file, (long Size, long Time, ContentHash Hash)? known, HashScratch scratch, out long size, out long time, out ContentHash hash)
        {
            size = -1;
            time = 0;
            hash = ContentHash.Empty;
            if (file == null) return;
            var info = new FileInfo(file);
            if (!info.Exists)
            {
                if (Directory.Exists(file))
                {
                    size = 0;
                    hash = ContentHash.Folder;
                }
                return;
            }
            size = info.Length;
            time = info.LastWriteTimeUtc.Ticks;
            if (known is { } k && k.Size == size && k.Time == time && !k.Hash.IsEmpty)
            {
                hash = k.Hash;
                return;
            }
            hash = TryHashFileSha256(file, scratch, out var computed) ? computed : ContentHash.Unreadable;
        }

        static bool TryHashFileSha256(string file, HashScratch scratch, out ContentHash hash)
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, scratch != null ? 0 : BufferBytes);
                Span<byte> digest = stackalloc byte[32];
                if (scratch != null)
                {
                    var buffer = scratch.Buffer;
                    int total = 0;
                    while (total < buffer.Length)
                    {
                        int n = stream.Read(buffer, total, buffer.Length - total);
                        if (n == 0) break;
                        total += n;
                    }
                    if (total < buffer.Length)
                    {
                        SHA256.HashData(buffer.AsSpan(0, total), digest);
                    }
                    else
                    {
                        var hasher = scratch.Sha256;
                        bool appended = false;
                        try
                        {
                            hasher.AppendData(buffer, 0, total);
                            appended = true;
                            int n;
                            while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
                                hasher.AppendData(buffer, 0, n);
                            hasher.TryGetHashAndReset(digest, out _);
                            appended = false;
                        }
                        finally
                        {
                            if (appended) hasher.TryGetHashAndReset(digest, out _);
                        }
                    }
                }
                else
                {
                    SHA256.HashData(stream, digest);
                }
                hash = ContentHash.FromSha256(digest);
                return true;
            }
            catch (IOException) { hash = ContentHash.Unreadable; return false; }
            catch (UnauthorizedAccessException) { hash = ContentHash.Unreadable; return false; }
        }

        // ---------------------------------------------------------------- binary & legacy persistence

        static readonly JsonSerializerOptions s_Json = new JsonSerializerOptions { WriteIndented = false };
        static readonly uint[][] s_Crc32Tables = BuildCrc32Tables();
        static readonly byte[] s_HexNibbles = BuildHexNibbles();
        static readonly ushort[] s_HexPairsLower = BuildHexPairs(lower: true);
        static readonly ushort[] s_HexPairsUpper = BuildHexPairs(lower: false);

        static uint[][] BuildCrc32Tables()
        {
            var tables = new uint[8][];
            var t0 = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : (c >> 1);
                t0[i] = c;
            }
            tables[0] = t0;
            for (int t = 1; t < 8; t++)
            {
                var prev = tables[t - 1];
                var curr = new uint[256];
                for (int i = 0; i < 256; i++)
                    curr[i] = (prev[i] >> 8) ^ t0[prev[i] & 0xFF];
                tables[t] = curr;
            }
            return tables;
        }

        static byte[] BuildHexNibbles()
        {
            var table = new byte[128];
            Array.Fill(table, (byte)0xFF);
            for (int i = 0; i < 10; i++) table['0' + i] = (byte)i;
            for (int i = 0; i < 6; i++)
            {
                table['a' + i] = (byte)(10 + i);
                table['A' + i] = (byte)(10 + i);
            }
            return table;
        }

        static ushort[] BuildHexPairs(bool lower)
        {
            const string lowerAlphabet = "0123456789abcdef";
            const string upperAlphabet = "0123456789ABCDEF";
            string alpha = lower ? lowerAlphabet : upperAlphabet;
            var pairs = new ushort[256];
            for (int i = 0; i < 256; i++)
                pairs[i] = (ushort)(alpha[i >> 4] | (alpha[i & 0xF] << 8));
            return pairs;
        }

        internal static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
        {
            var tables = s_Crc32Tables;
            var t0 = tables[0];
            var t1 = tables[1];
            var t2 = tables[2];
            var t3 = tables[3];
            var t4 = tables[4];
            var t5 = tables[5];
            var t6 = tables[6];
            var t7 = tables[7];
            int i = 0;
            int len = data.Length;
            while (i + 8 <= len)
            {
                uint lo = crc ^ BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
                uint hi = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 4, 4));
                crc = t7[lo & 0xFF] ^ t6[(lo >> 8) & 0xFF] ^ t5[(lo >> 16) & 0xFF] ^ t4[lo >> 24]
                    ^ t3[hi & 0xFF] ^ t2[(hi >> 8) & 0xFF] ^ t1[(hi >> 16) & 0xFF] ^ t0[hi >> 24];
                i += 8;
            }
            while (i < len)
                crc = t0[(crc ^ data[i++]) & 0xFF] ^ (crc >> 8);
            return crc;
        }

        internal static List<Entry> Load(string file) => Load(file, out _);

        static List<Entry> Load(string file, out bool fromLegacy)
        {
            fromLegacy = false;
            if (string.IsNullOrEmpty(file)) return null;
            if (File.Exists(file))
                return LoadBinary(file);

            // Migration fallback: if ImportRecord.bin does not exist yet but a legacy sibling
            // ImportRecord.json exists, read it once so the session upgrades seamlessly to binary.
            if (string.Equals(System.IO.Path.GetFileName(file), RecordFile, StringComparison.OrdinalIgnoreCase))
            {
                var dir = System.IO.Path.GetDirectoryName(file);
                var legacy = string.IsNullOrEmpty(dir) ? LegacyRecordFile : System.IO.Path.Combine(dir, LegacyRecordFile);
                if (File.Exists(legacy))
                {
                    var migrated = LoadLegacyJson(legacy);
                    if (migrated != null)
                    {
                        fromLegacy = true;
                        return migrated;
                    }
                }
            }
            return null;
        }

        static List<Entry> LoadLegacyJson(string file)
        {
            try
            {
                var record = JsonSerializer.Deserialize<LegacyRecord>(File.ReadAllBytes(file), s_Json);
                if (record == null || record.Format != LegacyJsonFormatVersion || record.Assets == null) return null;
                var list = new List<Entry>(record.Assets.Count);
                foreach (var e in record.Assets)
                {
                    if (e == null || e.Path == null) return null;
                    list.Add(new Entry
                    {
                        Path = e.Path,
                        Guid = e.Guid ?? "",
                        Size = e.Size,
                        Time = e.Time,
                        Hash = ContentHash.FromLegacyString(e.Hash),
                        MetaSize = e.MetaSize,
                        MetaTime = e.MetaTime,
                        MetaHash = ContentHash.FromLegacyString(e.MetaHash),
                    });
                }
                return list;
            }
            catch (JsonException) { return null; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        static List<Entry> LoadBinary(string file)
        {
            byte[] rented = null;
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, FileOptions.SequentialScan);
                long fileLen = stream.Length;
                if (fileLen < HeaderBytes + FooterBytes || fileLen > int.MaxValue) return null;
                int totalBytes = (int)fileLen;
                rented = ArrayPool<byte>.Shared.Rent(totalBytes);
                int readTotal = 0;
                while (readTotal < totalBytes)
                {
                    int n = stream.Read(rented, readTotal, totalBytes - readTotal);
                    if (n <= 0) return null;
                    readTotal += n;
                }
                return ParseBinary(rented.AsSpan(0, totalBytes));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return null;
            }
            finally
            {
                if (rented != null) ArrayPool<byte>.Shared.Return(rented);
            }
        }

        static List<Entry> ParseBinary(ReadOnlySpan<byte> data)
        {
            int payloadLen = data.Length - FooterBytes;
            if (payloadLen < HeaderBytes) return null;

            uint expectedCrc = ~UpdateCrc32(0xFFFFFFFFu, data.Slice(0, payloadLen));
            uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payloadLen, FooterBytes));
            if (storedCrc != expectedCrc) return null;

            if (!data.Slice(0, 8).SequenceEqual(BinaryMagic)) return null;
            int version = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(8, 4));
            if (version != FormatVersion) return null;
            int count = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(12, 4));
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(16, 4));
            if (flags != 0 || count < 0) return null;
            if ((long)count * MinEntryBytes > payloadLen - HeaderBytes) return null;

            var payload = data.Slice(0, payloadLen);
            int pos = HeaderBytes;
            var list = new List<Entry>(count);
            var pathBuf = new byte[256];
            int prevPathLen = 0;

            for (int i = 0; i < count; i++)
            {
                if (!TryReadVarUInt(payload, ref pos, out uint prefixLen) || !TryReadVarUInt(payload, ref pos, out uint suffixLen)) return null;
                if (prefixLen > (uint)prevPathLen) return null;
                long totalLong = (long)prefixLen + suffixLen;
                if (totalLong > MaxPathBytes || suffixLen > (uint)(payloadLen - pos)) return null;
                int totalLen = (int)totalLong;
                if (totalLen > pathBuf.Length)
                {
                    int nextCap = pathBuf.Length;
                    while (nextCap < totalLen) nextCap *= 2;
                    Array.Resize(ref pathBuf, nextCap);
                }
                if (suffixLen > 0)
                {
                    payload.Slice(pos, (int)suffixLen).CopyTo(pathBuf.AsSpan((int)prefixLen));
                    pos += (int)suffixLen;
                }
                string path = totalLen == 0 ? "" : Encoding.UTF8.GetString(pathBuf, 0, totalLen);
                prevPathLen = totalLen;

                if (!TryReadGuid(payload, ref pos, out var guid)) return null;
                if (!TryReadZigZagLong(payload, ref pos, out long size)) return null;
                if (payloadLen - pos < 8) return null;
                long time = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(pos, 8));
                pos += 8;
                if (!TryReadContentHash(payload, ref pos, out var hash)) return null;
                if (!TryReadZigZagLong(payload, ref pos, out long metaSize)) return null;
                if (payloadLen - pos < 8) return null;
                long metaTime = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(pos, 8));
                pos += 8;
                if (!TryReadContentHash(payload, ref pos, out var metaHash)) return null;

                list.Add(new Entry
                {
                    Path = path,
                    Guid = guid,
                    Size = size,
                    Time = time,
                    Hash = hash,
                    MetaSize = metaSize,
                    MetaTime = metaTime,
                    MetaHash = metaHash,
                });
            }

            return pos == payloadLen ? list : null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool TryReadVarUInt(ReadOnlySpan<byte> data, ref int pos, out uint value)
        {
            if (pos < data.Length)
            {
                byte b0 = data[pos++];
                if (b0 < 0x80) { value = b0; return true; }
                uint result = (uint)(b0 & 0x7F);
                int shift = 7;
                while (shift < 35 && pos < data.Length)
                {
                    byte b = data[pos++];
                    result |= (uint)(b & 0x7F) << shift;
                    if (b < 0x80) { value = result; return true; }
                    shift += 7;
                }
            }
            value = 0;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool TryReadZigZagLong(ReadOnlySpan<byte> data, ref int pos, out long value)
        {
            ulong zz = 0;
            int shift = 0;
            while (shift < 70 && pos < data.Length)
            {
                byte b = data[pos++];
                zz |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80)
                {
                    value = (long)(zz >> 1) ^ -(long)(zz & 1UL);
                    return true;
                }
                shift += 7;
            }
            value = 0;
            return false;
        }

        static bool TryReadUtf8String(ReadOnlySpan<byte> data, ref int pos, out string value)
        {
            value = null;
            if (!TryReadVarUInt(data, ref pos, out uint len) || len > MaxStringBytes) return false;
            int count = (int)len;
            if (data.Length - pos < count) return false;
            value = count == 0 ? "" : Encoding.UTF8.GetString(data.Slice(pos, count));
            pos += count;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool TryReadGuid(ReadOnlySpan<byte> data, ref int pos, out string guid)
        {
            guid = null;
            if (pos >= data.Length) return false;
            byte kind = data[pos++];
            switch (kind)
            {
                case 0:
                    guid = "";
                    return true;
                case 1:
                case 2:
                    if (data.Length - pos < 16) return false;
                    guid = FormatHex16(data.Slice(pos, 16), lower: kind == 1);
                    pos += 16;
                    return true;
                case 3:
                    return TryReadUtf8String(data, ref pos, out guid);
                default:
                    return false;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool TryReadContentHash(ReadOnlySpan<byte> data, ref int pos, out ContentHash hash)
        {
            hash = default;
            if (pos >= data.Length) return false;
            switch ((ContentHashKind)data[pos++])
            {
                case ContentHashKind.Empty:
                    hash = ContentHash.Empty;
                    return true;
                case ContentHashKind.Folder:
                    hash = ContentHash.Folder;
                    return true;
                case ContentHashKind.Unreadable:
                    hash = ContentHash.Unreadable;
                    return true;
                case ContentHashKind.Deferred:
                    hash = ContentHash.Deferred;
                    return true;
                case ContentHashKind.Sha256:
                    if (data.Length - pos < 32) return false;
                    hash = ContentHash.FromSha256(data.Slice(pos, 32));
                    pos += 32;
                    return true;
                case ContentHashKind.Blake3:
                    if (data.Length - pos < 32) return false;
                    hash = ContentHash.FromBlake3(data.Slice(pos, 32));
                    pos += 32;
                    return true;
                case ContentHashKind.Other:
                    if (!TryReadUtf8String(data, ref pos, out var text)) return false;
                    hash = new ContentHash(text);
                    return true;
                default:
                    return false;
            }
        }

        internal static void Save(string file, List<Entry> entries)
        {
            string temp = null;
            try
            {
                var dir = System.IO.Path.GetDirectoryName(file);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                temp = $"{file}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, BufferBytes, FileOptions.SequentialScan))
                {
                    var writer = new BinaryRecordWriter(stream);
                    Span<byte> header = stackalloc byte[HeaderBytes];
                    BinaryMagic.CopyTo(header);
                    BinaryPrimitives.WriteInt32LittleEndian(header.Slice(8, 4), FormatVersion);
                    BinaryPrimitives.WriteInt32LittleEndian(header.Slice(12, 4), entries.Count);
                    BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(16, 4), 0u);
                    writer.WriteBytes(header);

                    var prevPathBuf = new byte[256];
                    var currPathBuf = new byte[256];
                    int prevPathLen = 0;
                    Span<byte> scratch32 = stackalloc byte[32];

                    for (int i = 0; i < entries.Count; i++)
                    {
                        var e = entries[i];
                        var path = e.Path ?? "";
                        int maxBytes = Encoding.UTF8.GetMaxByteCount(path.Length);
                        if (maxBytes > currPathBuf.Length)
                        {
                            int nextCap = currPathBuf.Length;
                            while (nextCap < maxBytes) nextCap *= 2;
                            currPathBuf = new byte[nextCap];
                        }
                        int currLen = Encoding.UTF8.GetBytes(path, currPathBuf);
                        int common = CommonPrefixLength(prevPathBuf, prevPathLen, currPathBuf, currLen);
                        writer.WriteVarUInt((uint)common);
                        writer.WriteVarUInt((uint)(currLen - common));
                        if (currLen > common) writer.WriteBytes(currPathBuf.AsSpan(common, currLen - common));
                        var swap = prevPathBuf;
                        prevPathBuf = currPathBuf;
                        currPathBuf = swap;
                        prevPathLen = currLen;

                        writer.WriteGuid(e.Guid ?? "", scratch32.Slice(0, 16));
                        writer.WriteZigZagLong(e.Size);
                        writer.WriteInt64(e.Time);
                        writer.WriteContentHash(e.Hash, scratch32);
                        writer.WriteZigZagLong(e.MetaSize);
                        writer.WriteInt64(e.MetaTime);
                        writer.WriteContentHash(e.MetaHash, scratch32);
                    }

                    writer.FinishWithCrc();
                }
                File.Move(temp, file, overwrite: true);
                temp = null;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Debug.LogWarning($"Unbound: the project's import record is not saved ({e.Message}); the next start imports the assets changed since the last one saved");
            }
            finally
            {
                if (temp != null)
                {
                    try { if (File.Exists(temp)) File.Delete(temp); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        static int CommonPrefixLength(byte[] a, int aLen, byte[] b, int bLen)
        {
            int limit = Math.Min(aLen, bLen);
            int i = 0;
            while (i < limit && a[i] == b[i]) i++;
            return i;
        }

        static bool TryParseHex(string s, Span<byte> dest, bool allowMixedCase, out bool isLower)
        {
            isLower = true;
            if (s.Length != dest.Length * 2) return false;
            var nibbles = s_HexNibbles;
            bool sawUpper = false;
            bool sawLower = false;
            for (int i = 0; i < dest.Length; i++)
            {
                char c0 = s[i * 2];
                char c1 = s[i * 2 + 1];
                if ((c0 | c1) >= 128) return false;
                byte hi = nibbles[c0];
                byte lo = nibbles[c1];
                if ((hi | lo) == 0xFF) return false;
                if (c0 >= 'A' && c0 <= 'F') sawUpper = true;
                else if (c0 >= 'a' && c0 <= 'f') sawLower = true;
                if (c1 >= 'A' && c1 <= 'F') sawUpper = true;
                else if (c1 >= 'a' && c1 <= 'f') sawLower = true;
                dest[i] = (byte)((hi << 4) | lo);
            }
            if (!allowMixedCase && sawUpper && sawLower) return false; // mixed case preserves exact spelling via UTF-8 fallback
            isLower = !sawUpper;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static string FormatHex16(ReadOnlySpan<byte> bytes, bool lower)
        {
            var pairs = lower ? s_HexPairsLower : s_HexPairsUpper;
            Span<char> chars = stackalloc char[32];
            for (int i = 0; i < 16; i++)
            {
                ushort pair = pairs[bytes[i]];
                chars[i * 2] = (char)(pair & 0xFF);
                chars[i * 2 + 1] = (char)(pair >> 8);
            }
            return new string(chars);
        }

        struct BinaryRecordWriter
        {
            readonly FileStream m_Stream;
            readonly byte[] m_Buffer;
            int m_Pos;
            uint m_Crc;
            byte[] m_StrBuf;

            internal BinaryRecordWriter(FileStream stream)
            {
                m_Stream = stream;
                m_Buffer = new byte[BufferBytes];
                m_Pos = 0;
                m_Crc = 0xFFFFFFFFu;
                m_StrBuf = null;
            }

            void Flush()
            {
                if (m_Pos == 0) return;
                m_Crc = UpdateCrc32(m_Crc, m_Buffer.AsSpan(0, m_Pos));
                m_Stream.Write(m_Buffer, 0, m_Pos);
                m_Pos = 0;
            }

            void Ensure(int needed)
            {
                if (m_Pos + needed > m_Buffer.Length) Flush();
            }

            internal void WriteByte(byte value)
            {
                if (m_Pos == m_Buffer.Length) Flush();
                m_Buffer[m_Pos++] = value;
            }

            internal void WriteBytes(ReadOnlySpan<byte> data)
            {
                if (data.Length <= m_Buffer.Length - m_Pos)
                {
                    data.CopyTo(m_Buffer.AsSpan(m_Pos));
                    m_Pos += data.Length;
                    return;
                }
                Flush();
                if (data.Length >= m_Buffer.Length)
                {
                    m_Crc = UpdateCrc32(m_Crc, data);
                    m_Stream.Write(data);
                    return;
                }
                data.CopyTo(m_Buffer);
                m_Pos = data.Length;
            }

            internal void WriteVarUInt(uint value)
            {
                Ensure(5);
                while (value >= 0x80u)
                {
                    m_Buffer[m_Pos++] = (byte)(value | 0x80u);
                    value >>= 7;
                }
                m_Buffer[m_Pos++] = (byte)value;
            }

            internal void WriteZigZagLong(long value)
            {
                ulong zz = (ulong)((value << 1) ^ (value >> 63));
                Ensure(10);
                while (zz >= 0x80UL)
                {
                    m_Buffer[m_Pos++] = (byte)(zz | 0x80UL);
                    zz >>= 7;
                }
                m_Buffer[m_Pos++] = (byte)zz;
            }

            internal void WriteInt64(long value)
            {
                Ensure(8);
                BinaryPrimitives.WriteInt64LittleEndian(m_Buffer.AsSpan(m_Pos, 8), value);
                m_Pos += 8;
            }

            internal void WriteUtf8String(string value)
            {
                int max = Encoding.UTF8.GetMaxByteCount(value.Length);
                if (m_StrBuf == null || m_StrBuf.Length < max)
                    m_StrBuf = new byte[Math.Max(256, max)];
                int len = Encoding.UTF8.GetBytes(value, m_StrBuf);
                WriteVarUInt((uint)len);
                if (len > 0) WriteBytes(m_StrBuf.AsSpan(0, len));
            }

            internal void WriteGuid(string guid, Span<byte> scratch16)
            {
                if (guid.Length == 0)
                {
                    WriteByte(0);
                    return;
                }
                if (guid.Length == 32 && TryParseHex(guid, scratch16, allowMixedCase: false, out bool lower))
                {
                    Ensure(17);
                    m_Buffer[m_Pos++] = lower ? (byte)1 : (byte)2;
                    scratch16.CopyTo(m_Buffer.AsSpan(m_Pos, 16));
                    m_Pos += 16;
                    return;
                }
                WriteByte(3);
                WriteUtf8String(guid);
            }

            internal void WriteContentHash(ContentHash hash, Span<byte> scratch32)
            {
                WriteByte((byte)hash.Kind);
                if (hash.Kind == ContentHashKind.Sha256 || hash.Kind == ContentHashKind.Blake3)
                {
                    Ensure(32);
                    hash.WriteSha256(m_Buffer.AsSpan(m_Pos, 32));
                    m_Pos += 32;
                }
                else if (hash.Kind == ContentHashKind.Other)
                {
                    WriteUtf8String(hash.OtherText);
                }
            }

            internal void FinishWithCrc()
            {
                Flush();
                uint crc = ~m_Crc;
                Span<byte> footer = stackalloc byte[FooterBytes];
                BinaryPrimitives.WriteUInt32LittleEndian(footer, crc);
                m_Stream.Write(footer);
            }
        }

        /// <summary>Forgets that the start was taken (tests).</summary>
        internal static void ResetForTests()
        {
            s_Taken = false;
            s_Base = null;
            s_Pending = null;
            s_PendingMatchesDisk = false;
            s_BaseMatchesDisk = false;
            s_Written.Clear();
            s_WrittenTrees.Clear();
            s_Session = null;
            s_Unseen.Clear();
            s_UnseenTrees.Clear();
            s_Packages = null;
        }

        /// <summary>The session view as given (tests).</summary>
        internal static void SessionForTests(List<Entry> entries) => See(entries);
    }
}
