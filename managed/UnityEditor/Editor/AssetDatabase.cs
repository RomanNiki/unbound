using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using Unbound.Runtime;
using Unity.Collections;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>
    /// The Editor's asset database, as game code uses it in Play mode (under UNITY_EDITOR): paths and
    /// GUIDs, loading assets by path, FindAssets with type, label and name filters. Unbound reads the
    /// project's assets directly, so these answer as the Editor would.
    /// </summary>
    public sealed partial class AssetDatabase
    {
        sealed class Entry
        {
            public string Guid { get; set; }
            public string Path { get; set; }
            public string File { get; set; }
            public string Kind { get; set; }
            /// <summary>The importer the Editor gives the asset by its path.</summary>
            public string Importer { get; set; }
            /// <summary>The importer section recorded in the asset's <c>.meta</c> file, if any.</summary>
            public string MetaImporter { get; set; }
            public string[] Labels { get; set; }
            /// <summary>The AssetBundle name and variant its .meta gives it, in lower case.</summary>
            public string Bundle { get; set; }
            public string Variant { get; set; }
            public string EffectiveKind { get; set; }
            public long MainFileId { get; set; }
            public string ImporterGuid { get; set; }
            public long ImporterFileId { get; set; }
            public bool ImporterOverride { get; set; }
            public bool InfoComplete { get; set; }

            // Cached search metadata (populated lazily by SearchIndex, never serialized).
            internal int ListIndex;
            internal string FileName;
            internal string RawFileName;
            internal string ExtLower;
            internal bool SearchMetaReady;

            internal void EnsureSearchMeta()
            {
                if (SearchMetaReady) return;
                var path = Path ?? "";
                RawFileName = System.IO.Path.GetFileName(path);
                FileName = Kind == "folder" ? RawFileName : System.IO.Path.GetFileNameWithoutExtension(path);
                ExtLower = System.IO.Path.GetExtension(path).ToLowerInvariant();
                SearchMetaReady = true;
            }
        }

        sealed class SearchIndex
        {
            internal readonly long Version;
            internal readonly Entry[] ByPathSorted;
            internal readonly Entry[] AssetExtEntries;
            internal readonly Dictionary<string, Entry[]> ByKind;
            internal readonly Dictionary<string, Entry[]> ByExt;
            internal readonly bool HasVfx;

            internal SearchIndex(long version, List<Entry> entries)
            {
                Version = version;
                int n = entries.Count;
                var nonRoot = new List<Entry>(n);
                var assetExt = new List<Entry>();
                var byKind = new Dictionary<string, List<Entry>>(StringComparer.Ordinal);
                var byExt = new Dictionary<string, List<Entry>>(StringComparer.Ordinal);
                bool hasVfx = false;
                for (int i = 0; i < n; i++)
                {
                    var e = entries[i];
                    e.ListIndex = i;
                    e.EnsureSearchMeta();
                    if (IsRootFolder(e.Path)) continue;
                    nonRoot.Add(e);
                    if (e.ExtLower == ".asset") assetExt.Add(e);
                    if (e.Kind == "vfx") hasVfx = true;
                    if (!string.IsNullOrEmpty(e.Kind))
                    {
                        if (!byKind.TryGetValue(e.Kind, out var kl)) byKind[e.Kind] = kl = new List<Entry>();
                        kl.Add(e);
                    }
                    if (!string.IsNullOrEmpty(e.ExtLower))
                    {
                        if (!byExt.TryGetValue(e.ExtLower, out var el)) byExt[e.ExtLower] = el = new List<Entry>();
                        el.Add(e);
                    }
                }
                var sorted = nonRoot.ToArray();
                Array.Sort(sorted, static (a, b) => string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase));
                ByPathSorted = sorted;
                AssetExtEntries = assetExt.ToArray();
                ByKind = new Dictionary<string, Entry[]>(byKind.Count, StringComparer.Ordinal);
                foreach (var kv in byKind) ByKind[kv.Key] = kv.Value.ToArray();
                ByExt = new Dictionary<string, Entry[]>(byExt.Count, StringComparer.Ordinal);
                foreach (var kv in byExt) ByExt[kv.Key] = kv.Value.ToArray();
                HasVfx = hasVfx;
            }
        }

        readonly struct MainTypePeekEntry
        {
            internal readonly byte Tag; // 0=Fallback, 1=Default, 2=Tex2D, 3=Cube, 4=Tex2DArray, 5=Tex3D, 6=Object
            internal readonly int ClassId;
            internal readonly string ScriptGuid;
            internal readonly long ScriptFileId;

            internal MainTypePeekEntry(byte tag, int classId = 0, string scriptGuid = null, long scriptFileId = 0)
            {
                Tag = tag;
                ClassId = classId;
                ScriptGuid = scriptGuid;
                ScriptFileId = scriptFileId;
            }
        }

        static SearchIndex s_SearchIndex;
        static readonly Dictionary<string, MainTypePeekEntry> s_MainTypeCache =
            new Dictionary<string, MainTypePeekEntry>(StringComparer.OrdinalIgnoreCase);
        static bool s_MainTypeBatchLoaded;
        static int s_SingleMainTypeMisses;
        static bool s_ScriptBatchLoaded;
        static int s_SingleScriptMisses;

        internal static void ClearMainTypeAndScriptCaches()
        {
            s_MainTypeCache.Clear();
            s_MainTypeBatchLoaded = false;
            s_SingleMainTypeMisses = 0;
            s_ScriptOfAsset.Clear();
            s_ScriptBatchLoaded = false;
            s_SingleScriptMisses = 0;
        }

        internal static void InvalidateMainTypeAndScriptForGuid(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return;
            s_MainTypeCache.Remove(guid);
            s_ScriptOfAsset.Remove(guid);
        }

        static SearchIndex EnsureSearchIndex()
        {
            var entries = Entries;
            long ver = PathTableVersion;
            var idx = s_SearchIndex;
            if (idx != null && idx.Version == ver) return idx;
            idx = new SearchIndex(ver, entries);
            s_SearchIndex = idx;
            return idx;
        }

        static List<Entry> s_Entries;
        static Dictionary<string, Entry> s_ByGuid;
        static Dictionary<string, Entry> s_ByPath;
        static HashSet<string> s_UnicodeIconPaths;
        static readonly Dictionary<string, (Hash128 Hash, bool IsShader)> s_DependencyHashes =
            new Dictionary<string, (Hash128, bool)>(StringComparer.OrdinalIgnoreCase);
        static readonly System.Text.RegularExpressions.Regex s_ShaderIncludeDirective =
            new System.Text.RegularExpressions.Regex(@"^\s*#\s*include(?:_with_pragmas)?\s+""([^""]+)""",
                System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        static readonly JsonSerializerOptions s_Json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        internal static bool HasListing => s_Entries != null;

        static List<Entry> Entries
        {
            get
            {
                if (s_Entries != null) return s_Entries;
                if (!Native.IsReady)
                {
                    PopulateEntriesFromProjectFiles();
                    return s_Entries;
                }
                List(Native.Call("asset-list", "{}"));
                return s_Entries;
            }
        }

        static Dictionary<string, string> s_OfflinePackageRoots;
        static List<(string Name, string Root, bool Editable)> s_RegisteredOfflinePackages;

        internal static void RegisterOfflinePackages(IEnumerable<(string Name, string Root)> packages) =>
            RegisterOfflinePackages(packages?.Select(p => (p.Name, p.Root, false)));

        internal static void RegisterOfflinePackages(IEnumerable<(string Name, string Root, bool Editable)> packages)
        {
            var list = new List<(string Name, string Root, bool Editable)>();
            if (packages != null)
            {
                foreach (var (name, root, editable) in packages)
                {
                    if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(root))
                        list.Add((name, root, editable));
                }
            }
            s_RegisteredOfflinePackages = list;
            s_Entries = null;
            s_ByGuid = null;
            s_ByPath = null;
            ClearMainTypeAndScriptCaches();
            s_OfflinePackageRoots = null;
            if (!Native.IsReady)
            {
                var roots = new List<(string Path, bool Editable)> { ("Assets", true) };
                foreach (var (name, _, editable) in list)
                    roots.Add(("Packages/" + name, editable));
                SetRootsForTests(roots.ToArray());
            }
            BumpPathTableVersion();
        }

        internal static string ResolveOfflinePackageFile(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath) || s_OfflinePackageRoots == null) return null;
            string norm = assetPath.Replace('\\', '/');
            if (!norm.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)) return null;
            int slash = norm.IndexOf('/', 9);
            string pkgName = slash < 0 ? norm.Substring(9) : norm.Substring(9, slash - 9);
            if (!s_OfflinePackageRoots.TryGetValue(pkgName, out var pkgRoot)) return null;
            string tail = slash < 0 ? "" : norm.Substring(slash + 1);
            return string.IsNullOrEmpty(tail) ? pkgRoot : System.IO.Path.Combine(pkgRoot, tail);
        }

        static void PopulateEntriesFromProjectFiles()
        {
            var list = new List<Entry>();
            var pkgRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string root = ProjectInfo.ProjectPath;

            void ScanTree(string dir, string unityPrefix)
            {
                if (!System.IO.Directory.Exists(dir)) return;
                try
                {
                    foreach (string metaPath in System.IO.Directory.EnumerateFiles(dir, "*.meta", System.IO.SearchOption.AllDirectories))
                    {
                        string assetFull = metaPath.Substring(0, metaPath.Length - 5);
                        string tail = System.IO.Path.GetRelativePath(dir, assetFull).Replace('\\', '/');
                        string rel = string.IsNullOrEmpty(tail) || tail == "." ? unityPrefix : $"{unityPrefix}/{tail}";
                        var (guid, labels) = ReadMetaSummary(metaPath);
                        if (string.IsNullOrEmpty(guid)) continue;
                        bool isDir = System.IO.Directory.Exists(assetFull);
                        bool isPlugin = PluginImporter.IsPluginPath(assetFull);
                        string ext = isDir ? "" : System.IO.Path.GetExtension(assetFull).ToLowerInvariant();
                        string kind = isPlugin ? "plugin" : isDir ? "folder" : ext switch
                        {
                            ".cs" => "script",
                            ".unity" => "scene",
                            ".prefab" => "prefab",
                            ".mat" => "material",
                            ".asset" => "asset",
                            ".png" or ".jpg" or ".jpeg" or ".tga" or ".psd" or ".exr" => "texture",
                            ".fbx" or ".obj" => "model",
                            ".wav" or ".mp3" or ".ogg" => "audio",
                            ".shader" => "shader",
                            ".txt" or ".json" or ".bytes" or ".xml" => "text",
                            _ => "other",
                        };
                        string importer = kind switch
                        {
                            "script" => "MonoImporter",
                            "texture" => "TextureImporter",
                            "model" => "ModelImporter",
                            "audio" => "AudioImporter",
                            "shader" => "ShaderImporter",
                            "plugin" => "PluginImporter",
                            "prefab" or "material" or "asset" or "scene" => "NativeFormatImporter",
                            _ => "DefaultImporter",
                        };
                        list.Add(new Entry
                        {
                            Guid = guid,
                            Path = rel,
                            Kind = kind,
                            Importer = importer,
                            Labels = labels,
                            Bundle = "",
                            Variant = "",
                        });
                    }
                }
                catch { }
            }

            if (!string.IsNullOrEmpty(root))
            {
                ScanTree(System.IO.Path.Combine(root, "Assets"), "Assets");

                if (s_RegisteredOfflinePackages != null)
                {
                    foreach (var (pkgName, pkgRoot, _) in s_RegisteredOfflinePackages)
                    {
                        if (System.IO.Directory.Exists(pkgRoot) && pkgRoots.TryAdd(pkgName, pkgRoot))
                            ScanTree(pkgRoot, "Packages/" + pkgName);
                    }
                }

                string pkgCache = System.IO.Path.Combine(root, "Library", "PackageCache");
                if (System.IO.Directory.Exists(pkgCache))
                {
                    try
                    {
                        foreach (string dir in System.IO.Directory.EnumerateDirectories(pkgCache))
                        {
                            string folder = System.IO.Path.GetFileName(dir);
                            int at = folder.IndexOf('@');
                            string pkgName = at > 0 ? folder.Substring(0, at) : folder;
                            if (!string.IsNullOrEmpty(pkgName) && pkgRoots.TryAdd(pkgName, dir))
                                ScanTree(dir, "Packages/" + pkgName);
                        }
                    }
                    catch { }
                }

                string packagesDir = System.IO.Path.Combine(root, "Packages");
                if (System.IO.Directory.Exists(packagesDir))
                {
                    try
                    {
                        foreach (string dir in System.IO.Directory.EnumerateDirectories(packagesDir))
                        {
                            string pkgName = System.IO.Path.GetFileName(dir);
                            if (!string.IsNullOrEmpty(pkgName) && pkgRoots.TryAdd(pkgName, dir))
                                ScanTree(dir, "Packages/" + pkgName);
                        }
                    }
                    catch { }
                }
            }
            s_OfflinePackageRoots = pkgRoots;
            ClearMainTypeAndScriptCaches();
            s_Entries = list;
            s_ByGuid = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            s_ByPath = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in s_Entries)
            {
                s_ByGuid[e.Guid] = e;
                s_ByPath[e.Path] = e;
            }
            BumpPathTableVersion();
        }

        static string ReadGuidFromMetaFile(string metaPath) => ReadMetaSummary(metaPath).Guid;

        static (string Guid, string[] Labels) ReadMetaSummary(string metaPath)
        {
            string guid = null;
            List<string> labels = null;
            bool inLabels = false;
            try
            {
                foreach (string raw in System.IO.File.ReadLines(metaPath))
                {
                    if (inLabels)
                    {
                        if (raw.StartsWith("- ", StringComparison.Ordinal) || raw.StartsWith("  - ", StringComparison.Ordinal))
                        {
                            int dash = raw.IndexOf('-');
                            string lbl = raw.Substring(dash + 1).Trim().Trim('\'', '"');
                            if (!string.IsNullOrEmpty(lbl)) (labels ??= new List<string>()).Add(lbl);
                            continue;
                        }
                        inLabels = false;
                    }
                    string t = raw.Trim();
                    if (guid == null && t.StartsWith("guid:", StringComparison.Ordinal))
                    {
                        string g = t.Substring(5).Trim();
                        if (g.Length == 32) guid = g.ToLowerInvariant();
                    }
                    else if (t == "labels:")
                    {
                        inLabels = true;
                    }
                }
            }
            catch { }
            return (guid, labels != null ? labels.ToArray() : Array.Empty<string>());
        }

        /// <summary>The listing taken from the engine's answer to <c>asset-list</c>.</summary>
        internal static void List(string json)
        {
            var previous = s_ByPath;
            s_UnicodeIconPaths = null;
            s_DependencyHashes.Clear();
            ClearMainTypeAndScriptCaches();
            s_Entries = JsonSerializer.Deserialize<List<Entry>>(json, s_Json) ?? new List<Entry>();
            s_ByGuid = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            s_ByPath = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            bool hasNativeInfo = false;
            foreach (var e in s_Entries)
            {
                s_ByGuid[e.Guid] = e;
                s_ByPath[e.Path] = e;
                if (!hasNativeInfo && !string.IsNullOrEmpty(e.File)) hasNativeInfo = true;
                // An asset listed anew, or whose name changed since, brings its name (AssetBundle names).
                Entry was = null;
                previous?.TryGetValue(e.Path, out was);
                BundleListed(e, was);
            }
            if (hasNativeInfo && AssetDatabaseRuntime.InfoOverride == null)
                SeedRuntimeInfoCache(respectScriptedFilter: false);
            BumpPathTableVersion();
        }

        internal static void ReseedRuntimeInfoCacheAfterScriptedRegistration()
        {
            if (s_Entries == null || AssetDatabaseRuntime.InfoOverride != null) return;
            bool hasNativeInfo = false;
            for (int i = 0; i < s_Entries.Count; i++)
                if (!string.IsNullOrEmpty(s_Entries[i].File)) { hasNativeInfo = true; break; }
            if (hasNativeInfo) SeedRuntimeInfoCache(respectScriptedFilter: true);
        }

        static void SeedRuntimeInfoCache(bool respectScriptedFilter)
        {
            AssetDatabaseRuntime.SeedFromAssetList(s_Entries.Count, add =>
            {
                for (int i = 0; i < s_Entries.Count; i++)
                {
                    var e = s_Entries[i];
                    if (string.IsNullOrEmpty(e.Guid)) continue;
                    bool affectedByScripted = respectScriptedFilter
                        && ScriptedImports.MayAffectAsset(e.Path, e.Importer, e.ImporterGuid, e.ImporterOverride);
                    if (!affectedByScripted && e.InfoComplete && !string.IsNullOrEmpty(e.File))
                    {
                        add(e.Guid, new AssetDatabaseRuntime.AssetInfo
                        {
                            Guid = e.Guid,
                            Path = e.Path,
                            File = e.File,
                            Kind = e.EffectiveKind ?? e.Kind,
                            MainFileId = e.MainFileId,
                            Importer = e.ImporterGuid,
                            ImporterFileId = e.ImporterFileId,
                            Managed = false,
                            ListedKind = e.Kind,
                            ImporterOverride = e.ImporterOverride,
                        }, true);
                    }
                    else
                    {
                        add(e.Guid, null, false);
                    }
                }
            });
        }

        static long s_AssetChangeGeneration = 1;
        internal static long AssetChangeGeneration => System.Threading.Volatile.Read(ref s_AssetChangeGeneration);

        static long s_PathTableVersion = 1;
        internal static long PathTableVersion => System.Threading.Volatile.Read(ref s_PathTableVersion);
        static void BumpPathTableVersion() => System.Threading.Interlocked.Increment(ref s_PathTableVersion);

        internal static void Invalidate()
        {
            System.Threading.Interlocked.Increment(ref s_AssetChangeGeneration);
            BumpPathTableVersion();
            s_Entries = null;
            s_UnicodeIconPaths = null;
            ClearMainTypeAndScriptCaches();
            s_DependencyHashes.Clear();
            ScriptedImports.InvalidateRegistrationCache();
            ScriptedImporterArtifactCache.ClearSessionMemo();
            AssetDatabaseRuntime.ClearInfoCache();
            TextureImporter.InvalidateSourceCache(null);
            UnityEditor.Presets.Preset.ResetDefaultsCache();
            EditorSession.InvalidatePlayModeRamCache();
        }

        /// <summary>For tests: the listing of <paramref name="json"/> until disposed, then the one
        /// before, as it was (a later test sees the engine's listing, not a stale index).</summary>
        internal static IDisposable ListForTests(string json)
        {
            var saved = (s_Entries, s_ByGuid, s_ByPath);
            List(json);
            return new ListingScope(saved);
        }

        sealed class ListingScope : IDisposable
        {
            readonly (List<Entry>, Dictionary<string, Entry>, Dictionary<string, Entry>) m_Saved;
            internal ListingScope((List<Entry>, Dictionary<string, Entry>, Dictionary<string, Entry>) saved) => m_Saved = saved;
            public void Dispose()
            {
                (s_Entries, s_ByGuid, s_ByPath) = m_Saved;
                s_UnicodeIconPaths = null;
                ClearMainTypeAndScriptCaches();
                s_DependencyHashes.Clear();
                BumpPathTableVersion();
            }
        }

        /// <summary>Whether the asset database lists an asset of this GUID.</summary>
        internal static bool Lists(string guid)
        {
            _ = Entries;
            return guid != null && s_ByGuid.ContainsKey(guid);
        }

        public static string GUIDToAssetPath(string guid)
        {
            if (SettingsAssets.ByGuid(guid) is SettingsFile settings) return settings.AssetPath;
            _ = Entries;
            return guid != null && s_ByGuid.TryGetValue(guid, out var e) ? e.Path : DeletedPath(guid);
        }

        public static string GUIDToAssetPath(GUID guid) => GUIDToAssetPath(guid.ToString());

        public static string AssetPathToGUID(string path) => AssetPathToGUID(path, AssetPathToGUIDOptions.IncludeRecentlyDeletedAssets);

        /// <summary>The asset's GUID; by default also a recently deleted asset's
        /// (<see cref="AssetPathToGUIDOptions.IncludeRecentlyDeletedAssets"/>).</summary>
        public static string AssetPathToGUID(string path, AssetPathToGUIDOptions options)
        {
            var guid = ExistingGuid(path);
            return guid.Length > 0 || options == AssetPathToGUIDOptions.OnlyExistingAssets ? guid : DeletedGuid(path?.Replace('\\', '/'));
        }

        static string ExistingGuid(string path)
        {
            if (SettingsAssets.AtPath(path) is SettingsFile settings) return settings.Guid;
            return ListedEntry(path)?.Guid ?? "";
        }

        internal static bool HasIndexedIconPath(string path)
        {
            if (path.AsSpan().IndexOfAnyInRange('\uD800', '\uDFFF') >= 0)
            {
                var chars = path.ToCharArray();
                path = new string(chars.AsSpan(0, RepairAssetPathUtf16(chars)));
            }
            int nul = path.IndexOf('\0');
            if (nul >= 0)
            {
                if (!OperatingSystem.IsMacOS()) return false;
                path = path[..nul];
            }
            path = path.Replace('\\', '/');
            if (path.StartsWith('/') || path.EndsWith('/')) return false;
            if (path.Contains("//", StringComparison.Ordinal))
                path = string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries));

            path = NormalizeIconPath(path);
            if (Ascii.IsValid(path))
            {
                if (SettingsAssets.HasFileAtPath(path)) return true;
                if (ListedEntry(path) is Entry listed && Ascii.IsValid(listed.Path)) return true;
                if (!OperatingSystem.IsMacOS()) return false;
            }

            var entries = Entries;
            // Keep the additional index to names whose Unicode spelling needs special handling.
            s_UnicodeIconPaths ??= new HashSet<string>(entries.Where(e => !Ascii.IsValid(e.Path))
                .Select(e => FoldAsciiCase(NormalizeIconPath(e.Path))), StringComparer.Ordinal);
            return s_UnicodeIconPaths.Contains(FoldAsciiCase(path));
        }

        // Compose before folding ASCII so the case of accented characters stays significant.
        static string NormalizeIconPath(string path) =>
            OperatingSystem.IsMacOS() && !Ascii.IsValid(path) ? NormalizeAssetPath(path, NormalizationForm.FormC) : path;

        static void InvalidateUnicodeIconPath(string path)
        {
            if (s_UnicodeIconPaths != null && !Ascii.IsValid(path)) s_UnicodeIconPaths = null;
        }

        static Entry ListedEntry(string path)
        {
            var normalized = path?.Replace('\\', '/').TrimEnd('/');
            _ = Entries;
            return normalized != null && s_ByPath.TryGetValue(normalized, out var e) ? e : null;
        }

        public static GUID GUIDFromAssetPath(string path) => new GUID(AssetPathToGUID(path));

        /// <summary>A folder asset's path: Assets, a package's root and the folders in them;
        /// Packages itself is none (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/packagefolders packages.isValidFolder).</summary>
        public static bool IsValidFolder(string path)
        {
            path = path?.Replace('\\', '/').TrimEnd('/');
            _ = Entries;
            return path != null && s_ByPath.TryGetValue(path, out var e) && e.Kind == "folder";
        }

        /// <summary>The folders directly in a folder, in EditorUtility.NaturalCompare's order;
        /// none for a path that is no folder (Packages too: tests/projects/packagefolders
        /// subFolders.*).</summary>
        public static string[] GetSubFolders(string path)
        {
            path = path.TrimEnd('/');
            if (!IsValidFolder(path)) return Array.Empty<string>();
            path += "/";
            var folders = Entries.Where(e => e.Kind == "folder" && e.Path.StartsWith(path, StringComparison.OrdinalIgnoreCase) && e.Path.IndexOf('/', path.Length) < 0)
                .Select(e => e.Path).ToArray();
            // Names equal but for case (two folders on a case-sensitive disk) in ordinal order, so
            // the listing does not depend on the database's order.
            Array.Sort(folders, (a, b) => EditorUtility.NaturalCompare(a, b) is var order && order != 0 ? order : string.CompareOrdinal(a, b));
            return folders;
        }

        /// <summary>A root folder without a .meta: Assets, or a package's root (Packages/name).</summary>
        static bool IsRootFolder(string path) =>
            string.Equals(path, "Assets", StringComparison.OrdinalIgnoreCase)
            || (path.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase) && path.Length > "Packages/".Length && path.IndexOf('/', "Packages/".Length) < 0);

        public static string[] GetAllAssetPaths() => Entries.Select(e => e.Path).ToArray();

        internal static List<string> GetModelAssetPaths()
        {
            var entries = Entries;
            var models = new List<string>();
            for (int i = 0; i < entries.Count; i++)
                if (entries[i].Kind == "model") models.Add(entries[i].Path);
            return models;
        }

        /// <summary>What the native side imports an asset as (texture, model, audio, folder, ...).</summary>
        internal static string Kind(string path)
        {
            _ = Entries;
            return path != null && s_ByPath.TryGetValue(path, out var e) ? e.Kind : null;
        }

        /// <summary>Whether the asset's main object is in memory: loaded (a scene that references it
        /// loaded it too) and not unloaded since (Resources.UnloadAsset). Matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/assetloaded.</summary>
        public static bool IsMainAssetAtPathLoaded(string assetPath)
        {
            var guid = AssetPathToGUID(assetPath);
            return !string.IsNullOrEmpty(guid) && AssetDatabaseRuntime.IsMainLoaded(guid);
        }

        public static Object GetBuiltinExtraResource(Type type, string path) => BuiltinResources.GetExtra(type, path);

        public static T GetBuiltinExtraResource<T>(string path) where T : Object => (T)GetBuiltinExtraResource(typeof(T), path);

        public static Object LoadAssetAtPath(string assetPath, Type type)
        {
            if (SettingsAssets.AtPath(assetPath) is SettingsFile settings)
                return type == null || type.IsInstanceOfType(settings.Object) ? settings.Object : null;
            var guid = AssetPathToGUID(assetPath);
            if (string.IsNullOrEmpty(guid)) return null;
            var main = AssetDatabaseRuntime.LoadMain(guid, type ?? typeof(Object));
            if (main != null) return main;
            if (MissingScripts.IsMissing(main)) return MissingScripts.Loaded(main);
            if (type == null) return null;
            WarnIfScriptsUnknown(assetPath, guid);
            foreach (var o in AssetDatabaseRuntime.LoadAll(guid))
                if (type.IsInstanceOfType(o)) return MissingScripts.Loaded(o);
            return null;
        }

        public static T LoadAssetAtPath<T>(string assetPath) where T : Object => LoadAssetAtPath(assetPath, typeof(T)) as T;

        public static Object LoadMainAssetAtPath(string assetPath) =>
            MainTakenOut(assetPath) ? null : LoadAssetAtPath(assetPath, typeof(Object));

        public static Object[] LoadAllAssetsAtPath(string assetPath)
        {
            if (SettingsAssets.AtPath(assetPath) is SettingsFile settings) return new[] { settings.Object };
            var guid = AssetPathToGUID(assetPath);
            if (string.IsNullOrEmpty(guid)) return Array.Empty<Object>();
            // The object the Editor stands in for a file without objects of its own (a folder's,
            // a scene's, a plug-in's DefaultAsset or SceneAsset) is not among them; a managed
            // plug-in's scripts are (matches the Unity 6000.0.71f1 Editor,
            // tests/projects/defaultasset asset.* and dllScripts.main).
            // Objects of a missing script are given as null (and said once: MissingScripts).
            var listed = AssetDatabaseRuntime.LoadAll(guid, hierarchy: true).Where(o => !IsPlaceholder(o));
            // A main object of a missing script (which compares equal to null) is listed too,
            // first (tests/projects/missingscripts 04.asset.all).
            if (MissingScripts.IsMissing(AssetDatabaseRuntime.LoadFile(guid)?.MainObject))
                listed = listed.Prepend(AssetDatabaseRuntime.LoadFile(guid).MainObject);
            var all = listed.Select(MissingScripts.Loaded).ToArray();
            WarnIfScriptsUnknown(assetPath, guid);
            return all;
        }

        static bool IsPlaceholder(Object o) => o is DefaultAsset || o is SceneAsset;

        static readonly HashSet<string> s_ScriptsUnknownWarned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Says once that a managed plug-in the game domain did not load lists no scripts.</summary>
        static void WarnIfScriptsUnknown(string assetPath, string guid)
        {
            if (AssetDatabaseRuntime.LoadFile(guid) is { ScriptsUnknown: true } && s_ScriptsUnknownWarned.Add(guid))
                Debug.LogWarning($"Unbound: {assetPath} is not loaded for the Editor, so its scripts are not listed as its sub-assets (not supported yet).");
        }

        public static Object[] LoadAllAssetRepresentationsAtPath(string assetPath)
        {
            var guid = AssetPathToGUID(assetPath);
            if (string.IsNullOrEmpty(guid)) return Array.Empty<Object>();
            var main = AssetDatabaseRuntime.LoadMain(guid, null);
            WarnIfScriptsUnknown(assetPath, guid);
            return AssetDatabaseRuntime.LoadAll(guid).Where(o => (MissingScripts.IsMissing(o) || o != main) && !AssetDatabaseRuntime.IsTakePreview(o))
                .Select(MissingScripts.Loaded).ToArray();
        }

        /// <summary>The type of the asset's main object. The Editor answers from the asset's import
        /// and leaves the asset unloaded (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/firstimport types.*, tests/projects/maintypeunloaded); so does Unbound
        /// for an asset not loaded whose importer or file header decides the type alone (folders,
        /// models, audio clips, TextureImporter textures of every shape, IHV textures, prefabs,
        /// scenes, scripts, shaders, text/font files, USS/UXML, and YAML/binary native-format
        /// assets) without decoding pixels or loading referenced PPtr graphs. Any other asset is
        /// loaded to answer.</summary>
        public static Type GetMainAssetTypeAtPath(string assetPath)
        {
            long traceStart = Trace.PerfOn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            try { return TryGetMainTypeUnloaded(assetPath, out var type) ? type : LoadMainAssetAtPath(assetPath)?.GetType(); }
            finally { if (traceStart != 0) Trace.Perf("AssetDatabase.GetMainAssetTypeAtPath", traceStart); }
        }

        /// <summary>Optional test hook returning the JSON payload of <c>asset-main-type</c> by GUID
        /// when running managed unit tests without the native runtime.</summary>
        internal static Func<string, string> PeekMainTypeForTests;

        static bool TryPeekMainTypeEntry(string guid, out MainTypePeekEntry entry)
        {
            if (s_MainTypeCache.TryGetValue(guid, out entry))
                return true;
            if (PeekMainTypeForTests != null)
            {
                string json = PeekMainTypeForTests(guid);
                if (TryParseMainTypeJson(json, out entry))
                {
                    s_MainTypeCache[guid] = entry;
                    if (entry.Tag == 6 && entry.ClassId == EngineTypes.MonoBehaviourId)
                        s_ScriptOfAsset[guid] = (entry.ScriptGuid, entry.ScriptFileId);
                    return true;
                }
                return false;
            }
            if (!Native.IsReady)
            {
                entry = default;
                return false;
            }
            if (!s_MainTypeBatchLoaded && Native.HasCallBinary && ++s_SingleMainTypeMisses >= 4)
            {
                PopulateMainTypesBatchNative(mode: 0);
                if (s_MainTypeCache.TryGetValue(guid, out entry))
                    return true;
            }
            try
            {
                string json = Native.Call("asset-main-type", JsonSerializer.Serialize(new { guid }));
                if (TryParseMainTypeJson(json, out entry))
                {
                    s_MainTypeCache[guid] = entry;
                    if (entry.Tag == 6 && entry.ClassId == EngineTypes.MonoBehaviourId)
                        s_ScriptOfAsset[guid] = (entry.ScriptGuid, entry.ScriptFileId);
                    return true;
                }
            }
            catch (Exception) { }
            entry = default;
            return false;
        }

        static bool TryParseMainTypeJson(string json, out MainTypePeekEntry entry)
        {
            entry = default;
            if (string.IsNullOrEmpty(json)) return false;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var status = root.TryGetProperty("status", out var st) ? st.GetString() : null;
            if (status == "default")
            {
                entry = new MainTypePeekEntry(1);
                return true;
            }
            if (status == "texture")
            {
                var shape = root.TryGetProperty("shape", out var sh) ? sh.GetString() : null;
                byte tag = shape switch
                {
                    "2d" => 2,
                    "cube" => 3,
                    "2darray" => 4,
                    "3d" => 5,
                    _ => 0,
                };
                entry = new MainTypePeekEntry(tag);
                return true;
            }
            if (status == "object")
            {
                int classId = root.GetProperty("classId").GetInt32();
                string scriptGuid = root.TryGetProperty("scriptGuid", out var sg) && sg.ValueKind == JsonValueKind.String ? sg.GetString() : null;
                long scriptFileId = root.TryGetProperty("scriptFileId", out var sf) ? sf.GetInt64() : 0;
                entry = new MainTypePeekEntry(6, classId, scriptGuid, scriptFileId);
                return true;
            }
            entry = new MainTypePeekEntry(0);
            return true;
        }

        static void PopulateMainTypesBatchNative(byte mode)
        {
            if (mode == 0)
            {
                s_MainTypeBatchLoaded = true;
                // Mode 0 already peeks every "yaml" asset (including all YAML .asset files), so
                // populating s_ScriptOfAsset here avoids a redundant second batch scan in mode 1.
                s_ScriptBatchLoaded = true;
            }
            else
            {
                s_ScriptBatchLoaded = true;
            }
            try
            {
                Native.CallBinary("asset-main-types-batch", mode == 0 ? "{\"mode\":0}" : "{\"mode\":1}", ReadOnlySpan<byte>.Empty, out var blob);
                if (blob == null || blob.Length < 4) return;
                var span = blob.AsSpan();
                int count = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(0, 4));
                int pos = 4;
                for (int i = 0; i < count; i++)
                {
                    if (pos + 33 > span.Length) break;
                    string guid = Encoding.ASCII.GetString(span.Slice(pos, 32));
                    pos += 32;
                    byte tag = span[pos++];
                    if (tag == 6)
                    {
                        if (pos + 5 > span.Length) break;
                        int classId = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(span.Slice(pos, 4));
                        pos += 4;
                        int sgLen = span[pos++];
                        if (pos + sgLen + 8 > span.Length) break;
                        string scriptGuid = sgLen > 0 ? Encoding.ASCII.GetString(span.Slice(pos, sgLen)) : null;
                        pos += sgLen;
                        long scriptFileId = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(span.Slice(pos, 8));
                        pos += 8;
                        s_MainTypeCache[guid] = new MainTypePeekEntry(6, classId, scriptGuid, scriptFileId);
                        if (classId == EngineTypes.MonoBehaviourId)
                        {
                            long effectiveFileId = scriptFileId != 0 ? scriptFileId : (!string.IsNullOrEmpty(scriptGuid) ? MonoScript.ScriptFileId : 0);
                            s_ScriptOfAsset[guid] = (scriptGuid, effectiveFileId);
                        }
                        else
                        {
                            s_ScriptOfAsset[guid] = (null, 0);
                        }
                    }
                    else if (tag == 7)
                    {
                        if (pos + 1 > span.Length) break;
                        int sgLen = span[pos++];
                        if (pos + sgLen + 8 > span.Length) break;
                        string scriptGuid = sgLen > 0 ? Encoding.ASCII.GetString(span.Slice(pos, sgLen)) : null;
                        pos += sgLen;
                        long scriptFileId = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(span.Slice(pos, 8));
                        pos += 8;
                        long effectiveFileId = scriptFileId != 0 ? scriptFileId : (!string.IsNullOrEmpty(scriptGuid) ? MonoScript.ScriptFileId : 0);
                        s_ScriptOfAsset[guid] = (scriptGuid, effectiveFileId);
                    }
                    else
                    {
                        s_MainTypeCache[guid] = new MainTypePeekEntry(tag);
                        if ((tag == 0 || tag == 1) && s_ByGuid != null && s_ByGuid.TryGetValue(guid, out var entry) && entry.Kind == "yaml")
                            s_ScriptOfAsset[guid] = (null, 0);
                    }
                }
            }
            catch (Exception) { }
        }

        static bool TryGetMainTypeUnloaded(string path, out Type type)
        {
            type = null;
            if (string.IsNullOrEmpty(path)) return false;
            path = path.Replace('\\', '/').TrimEnd('/');
            _ = Entries;
            if (!s_ByPath.TryGetValue(path, out var e) || string.IsNullOrEmpty(e.Guid)) return false;
            if (MainTakenOut(path)) return true;
            if (AssetDatabaseRuntime.IsMainLoaded(e.Guid)) return false;
            // A .meta that omits its importer section (common in Unity UPM packages) resolves to
            // e.Importer in load_importer_settings, so an empty MetaImporter matches e.Importer.
            bool metaMatchesImporter = string.IsNullOrEmpty(e.MetaImporter)
                || string.Equals(e.MetaImporter, e.Importer, StringComparison.Ordinal);
            bool cleanNative = !string.IsNullOrEmpty(e.EffectiveKind)
                && e.EffectiveKind == e.Kind
                && !e.ImporterOverride
                && string.IsNullOrEmpty(e.ImporterGuid)
                && metaMatchesImporter
                && !ScriptedImports.MayAffectAsset(path, e.Importer, e.ImporterGuid, e.ImporterOverride)
                && AssetImporter.TryGetCached(path) == null;
            switch (e.Kind)
            {
                case "folder": type = typeof(DefaultAsset); return true;
                case "model":
                    if ((cleanNative && e.Importer == "ModelImporter") || AssetImporter.GetAtPath(path)?.GetType() == typeof(ModelImporter))
                    {
                        type = typeof(GameObject);
                        return true;
                    }
                    return false;
                case "audio":
                    if ((cleanNative && e.Importer == "AudioImporter") || AssetImporter.GetAtPath(path)?.GetType() == typeof(AudioImporter))
                    {
                        type = typeof(AudioClip);
                        return true;
                    }
                    return false;
                case "texture":
                    return TryMainTextureTypeUnloaded(path, e, out type);
                case "prefab": type = typeof(GameObject); return true;
                case Unbound.SpeedTree.SpeedTree8Imports.Kind:
                    if (Compat.SpeedTreeImporterEditsMeasured
                        && path.EndsWith(".spm", StringComparison.OrdinalIgnoreCase)
                        && AssetImporter.GetAtPath(path) is SpeedTreeImporter stImp
                        && stImp.LODHeights.Length == 0)
                        return false;
                    type = typeof(GameObject);
                    return true;
                case "scene": type = typeof(SceneAsset); return true;
                case "script":
                    if ((cleanNative && e.Importer == "MonoImporter") || AssetImporter.GetAtPath(path)?.GetType() == typeof(MonoImporter))
                    {
                        type = typeof(MonoScript);
                        return true;
                    }
                    return false;
                case "shader":
                    if (path.EndsWith(".shader", StringComparison.OrdinalIgnoreCase)
                        && ((cleanNative && e.Importer == "ShaderImporter") || AssetImporter.GetAtPath(path)?.GetType() == typeof(ShaderImporter)))
                    {
                        type = typeof(Shader);
                        return true;
                    }
                    return false;
                // By the importer the path and the .meta both name (a package manifest is a
                // PackageManifest, a ScriptedImporter's asset its importer's main object).
                case "text":
                    if (e.Importer == "TextScriptImporter" && (cleanNative || MetaImporter(path) == "TextScriptImporter")) { type = typeof(TextAsset); return true; }
                    return false;
                case "font":
                    if (e.Importer == "TrueTypeFontImporter" && (cleanNative || MetaImporter(path) == "TrueTypeFontImporter")) { type = typeof(Font); return true; }
                    return false;
                case "plugin":
                    if (cleanNative && e.Importer == "PluginImporter") { type = typeof(DefaultAsset); return true; }
                    return false;
                case "unknown":
                    if (cleanNative && e.Importer == "DefaultImporter") { type = typeof(DefaultAsset); return true; }
                    return false;
                case "uss": type = typeof(UnityEngine.UIElements.StyleSheet); return true;
                case "uxml": type = typeof(UnityEngine.UIElements.VisualTreeAsset); return true;
                case "yaml":
                    return TryMainYamlTypeUnloaded(path, e, out type);
            }
            return false;
        }

        static bool TryMainTextureTypeUnloaded(string path, Entry e, out Type type)
        {
            type = null;
            var cached = AssetImporter.TryGetCached(path);
            if (cached != null && cached.GetType() != typeof(TextureImporter) && cached.GetType() != typeof(IHVImageFormatImporter))
                return false;

            if (TryPeekMainTypeEntry(e.Guid, out var peek))
            {
                if (peek.Tag == 1)
                {
                    type = typeof(DefaultAsset);
                    return true;
                }
                type = peek.Tag switch
                {
                    2 => typeof(Texture2D),
                    3 => typeof(Cubemap),
                    4 => typeof(Texture2DArray),
                    5 => typeof(Texture3D),
                    _ => null,
                };
                return type != null;
            }

            if (AssetImporter.GetAtPath(path) is TextureImporter t && t.GetType() == typeof(TextureImporter))
            {
                if (t.textureType == TextureImporterType.Cookie)
                {
                    type = MetaSettings.Int(t.m_Settings, "cookieLightType") == 2 ? typeof(Cubemap) : typeof(Texture2D);
                    return true;
                }
                type = t.textureShape switch
                {
                    TextureImporterShape.Texture2D => typeof(Texture2D),
                    TextureImporterShape.TextureCube => typeof(Cubemap),
                    TextureImporterShape.Texture2DArray => typeof(Texture2DArray),
                    TextureImporterShape.Texture3D => typeof(Texture3D),
                    _ => null,
                };
                return type != null;
            }
            return false;
        }

        static bool TryMainYamlTypeUnloaded(string path, Entry e, out Type type)
        {
            type = null;
            if (TryPeekMainTypeEntry(e.Guid, out var peek))
            {
                if (peek.Tag == 1)
                {
                    type = typeof(DefaultAsset);
                    return true;
                }
                if (peek.Tag == 6)
                {
                    if (peek.ClassId == EngineTypes.MonoBehaviourId)
                    {
                        type = !string.IsNullOrEmpty(peek.ScriptGuid) && peek.ScriptFileId != 0
                            ? GameDomain.ResolveScript(peek.ScriptGuid, peek.ScriptFileId)
                            : null;
                        return true;
                    }
                    type = EngineTypeForUnloadedClassId(peek.ClassId);
                    return type != null;
                }
                return false;
            }

            // Offline fallback (no native runtime): extensions whose main object's class is fixed.
            if (path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase)) { type = typeof(Material); return true; }
            if (path.EndsWith(".spriteatlas", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".spriteatlasv2", StringComparison.OrdinalIgnoreCase)) { type = typeof(UnityEngine.U2D.SpriteAtlas); return true; }
            if (path.EndsWith(".anim", StringComparison.OrdinalIgnoreCase)) { type = typeof(AnimationClip); return true; }
            if (path.EndsWith(".controller", StringComparison.OrdinalIgnoreCase)) { type = typeof(UnityEditor.Animations.AnimatorController); return true; }
            return false;
        }

        static Type s_LightmapParametersType;

        static Type EngineTypeForUnloadedClassId(int classId) => classId switch
        {
            1029 => typeof(DefaultAsset),
            1113 => s_LightmapParametersType ??= typeof(AssetDatabase).Assembly.GetType("UnityEditor.LightmapParameters"),
            1120 => typeof(LightingDataAsset),
            _ => EngineTypes.ForClassId(classId, "", warn: false),
        };

        /// <summary>The importer an asset's .meta names, or null.</summary>
        static string MetaImporter(string path) => AssetImporter.GetAtPath(path)?.m_SettingsType;

        public static string GetAssetPath(Object assetObject)
        {
            if (assetObject == null) return "";
            if (assetObject is AssetImporter importer)
            {
                if (!string.IsNullOrEmpty(importer.m_Guid))
                    return GUIDToAssetPath(importer.m_Guid);
                return importer.m_AssetPath ?? "";
            }
            if (SettingsAssets.Of(assetObject) is SettingsFile settings) return settings.AssetPath;
            if (assetObject is LightingDataAsset lightingData)
                return lightingData.ProjectGuid != null ? GUIDToAssetPath(lightingData.ProjectGuid)
                    : lightingData.IsPersistentAsset && Compat.LightmappingHooksMeasured ? "Resources/unity_builtin_extra" : "";
            if (assetObject is UnityEditor.VFX.VisualEffectResource vfxResource && Lists(vfxResource.m_AssetGuid))
                return GUIDToAssetPath(vfxResource.m_AssetGuid);
            if (AssetDatabaseRuntime.TryGetLocation(assetObject, out var guid, out _) || BuiltinObjects.TryGetLocation(assetObject, out guid, out _))
                return BuiltinResourcePath(guid) ?? GUIDToAssetPath(guid);
            if (assetObject is Component c && c.m_GameObject != null && c.m_GameObject.m_IsPrefabAsset)
                return GetAssetPath(c.m_GameObject.transform.root.gameObject);
            if (assetObject is GameObject go && go.m_IsPrefabAsset && go.transform.parent != null)
                return GetAssetPath(go.transform.root.gameObject);
            return "";
        }

        /// <summary>The file the Editor loads a built-in resource from, which its asset path names
        /// (tests/projects/modelimport: an imported model's Default-Material slot); null for any other GUID.</summary>
        static string BuiltinResourcePath(string guid) =>
            string.Equals(guid, BuiltinShaders.ExtraGuid, StringComparison.OrdinalIgnoreCase) ? "Resources/unity_builtin_extra"
            : string.Equals(guid, BuiltinShaders.DefaultGuid, StringComparison.OrdinalIgnoreCase) ? "Library/unity default resources"
            : null;

        public static string GetAssetPath(int instanceID)
        {
            var live = ObjectRegistry.FindById(instanceID);
            if (live != null) return GetAssetPath(live);
            if (AssetDatabaseRuntime.TryGetPersistentLocation(instanceID, out var guid, out _))
                return BuiltinResourcePath(guid) ?? GUIDToAssetPath(guid);
            return "";
        }

        public static bool Contains(Object obj) => obj != null && obj.IsPersistentAsset;

        public static bool Contains(int instanceID) =>
            Contains(ObjectRegistry.FindById(instanceID)) || AssetDatabaseRuntime.HasPersistentId(instanceID);

        public static bool IsMainAsset(Object obj) =>
            obj != null
            && ((Compat.AssetDbHelpersMeasured && SettingsAssets.Of(obj) != null)
                || (AssetDatabaseRuntime.TryGetLocation(obj, out var guid, out _)
                    && (Compat.AssetDbHelpersMeasured
                        ? AssetDatabaseRuntime.LoadedMainObject(guid) == obj
                        : AssetDatabaseRuntime.LoadMain(guid, null) == obj)));

        /// <summary>Whether the object identified by <paramref name="instanceID"/> is a main asset,
        /// without loading an unloaded persistent asset (matches Unity 6000.0.71f1,
        /// tests/projects/assetdbhelpers idFlags.*, mainId.*).</summary>
        [Unbound.ImplementedIn(Compat.AssetDbHelpersFamily)]
        public static bool IsMainAsset(int instanceID)
        {
            if (!Compat.AssetDbHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AssetDatabase.IsMainAsset");
                return false;
            }
            var live = ObjectRegistry.FindById(instanceID);
            if (live != null && !(live is TextAsset { Unloaded: true })) return IsMainAsset(live);
            return AssetDatabaseRuntime.TryGetPersistentLocation(instanceID, out _, out _)
                && AssetDatabaseRuntime.IsKnownMainAssetId(instanceID);
        }

        /// <summary>A visible object of an asset file other than its main one; objects hidden in
        /// the hierarchy (a controller's state machines, states, transitions, behaviours) and
        /// prefab components / child GameObjects are not sub-assets (Unity 6000.0.71f1,
        /// tests/projects/animatorapi, tests/projects/assetdbhelpers idFlags.*).</summary>
        public static bool IsSubAsset(Object obj) =>
            obj != null
            && obj.IsPersistentAsset
            && !IsMainAsset(obj)
            && (obj.hideFlags & HideFlags.HideInHierarchy) == 0
            && !AddedUnsaved(obj)
            && (!Compat.AssetDbHelpersMeasured || (obj is not Component && (obj is not GameObject go || !go.m_IsPrefabAsset)));

        [Unbound.ImplementedIn(Compat.AssetDbHelpersFamily)]
        public static bool IsSubAsset(int instanceID)
        {
            if (!Compat.AssetDbHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AssetDatabase.IsSubAsset");
                return false;
            }
            var live = ObjectRegistry.FindById(instanceID);
            if (live != null && !(live is TextAsset { Unloaded: true })) return IsSubAsset(live);
            return AssetDatabaseRuntime.TryGetPersistentLocation(instanceID, out _, out _)
                && !AssetDatabaseRuntime.IsKnownMainAssetId(instanceID)
                && !AssetDatabaseRuntime.IsNonSubAssetId(instanceID);
        }

        /// <summary>Whether the object is stored in a file of the Editor's own format: a project
        /// settings file or an asset of the NativeFormatImporter, whatever its kind and whether it
        /// is the main object or not (a prefab, of the PrefabImporter, is not; matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/defaultasset native.*).</summary>
        public static bool IsNativeAsset(Object obj)
        {
            if (ReferenceEquals(obj, null)) throw new ArgumentNullException(nameof(obj));
            if (SettingsAssets.Of(obj) != null) return true;
            return ImporterOf(GetAssetPath(obj)) == "NativeFormatImporter";
        }

        [Unbound.ImplementedIn(Compat.AssetDbHelpersFamily)]
        public static bool IsNativeAsset(int instanceID)
        {
            if (!Compat.AssetDbHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AssetDatabase.IsNativeAsset");
                return false;
            }
            var live = ObjectRegistry.FindById(instanceID);
            if (live != null)
            {
                if (SettingsAssets.Of(live) != null) return true;
                return live.IsPersistentAsset && IsNativeAsset(live);
            }
            if (AssetDatabaseRuntime.TryGetPersistentLocation(instanceID, out var guid, out _))
            {
                if (SettingsAssets.ByGuid(guid) != null) return true;
                return ImporterOf(GUIDToAssetPath(guid)) == "NativeFormatImporter";
            }
            return false;
        }

        /// <summary>Whether the object is an asset imported from a file of another format: any
        /// asset but a native one and a folder (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/defaultasset native.*).</summary>
        public static bool IsForeignAsset(Object obj)
        {
            if (ReferenceEquals(obj, null)) throw new ArgumentNullException(nameof(obj));
            if (!obj.IsPersistentAsset || IsNativeAsset(obj)) return false;
            var path = GetAssetPath(obj);
            return path.Length > 0 && !IsValidFolder(path);
        }

        [Unbound.ImplementedIn(Compat.AssetDbHelpersFamily)]
        public static bool IsForeignAsset(int instanceID)
        {
            if (!Compat.AssetDbHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AssetDatabase.IsForeignAsset");
                return false;
            }
            var live = ObjectRegistry.FindById(instanceID);
            if (live != null)
                return live.IsPersistentAsset && SettingsAssets.Of(live) == null && IsForeignAsset(live);
            if (AssetDatabaseRuntime.TryGetPersistentLocation(instanceID, out var guid, out _))
            {
                if (SettingsAssets.ByGuid(guid) != null) return false;
                var path = GUIDToAssetPath(guid);
                return path.Length > 0 && ImporterOf(path) != "NativeFormatImporter" && !IsValidFolder(path);
            }
            return false;
        }

        /// <summary>The importer of a listed asset, by its path; null for one the database does not list.</summary>
        internal static string ImporterOf(string path)
        {
            _ = Entries;
            return !string.IsNullOrEmpty(path) && s_ByPath.TryGetValue(path, out var e) ? e.Importer : null;
        }

        public static bool TryGetGUIDAndLocalFileIdentifier(Object obj, out string guid, out long localId)
        {
            if (obj != null && (AssetDatabaseRuntime.TryGetLocation(obj, out guid, out localId) || BuiltinObjects.TryGetLocation(obj, out guid, out localId)))
                return true;
            guid = "";
            localId = 0;
            return false;
        }

        public static bool TryGetGUIDAndLocalFileIdentifier(int instanceID, out string guid, out long localId)
        {
            var live = ObjectRegistry.FindById(instanceID);
            if (live != null) return TryGetGUIDAndLocalFileIdentifier(live, out guid, out localId);
            if (AssetDatabaseRuntime.TryGetPersistentLocation(instanceID, out guid, out localId)) return true;
            guid = "";
            localId = 0;
            return false;
        }

        /// <summary>Resolves a <see cref="LazyLoadReference{T}"/> to its GUID and local file ID
        /// without loading an unloaded persistent asset; returns the all-zero GUID string and 0
        /// on failure (matches Unity 6000.0.71f1, tests/projects/assetdbhelpers lazy.*).</summary>
        [Unbound.ImplementedIn(Compat.AssetDbHelpersFamily)]
        public static bool TryGetGUIDAndLocalFileIdentifier<T>(LazyLoadReference<T> assetRef, out string guid, out long localId) where T : Object
        {
            if (!Compat.AssetDbHelpersMeasured)
            {
                guid = default;
                localId = default;
                Stubs.NotImplemented("UnityEditor.AssetDatabase.TryGetGUIDAndLocalFileIdentifier");
                return false;
            }
            if (assetRef.instanceID != 0 && TryGetGUIDAndLocalFileIdentifier(assetRef.instanceID, out var foundGuid, out localId))
            {
                guid = foundGuid;
                return true;
            }
            guid = default(GUID).ToString();
            localId = 0;
            return false;
        }

        /// <summary>Maps each instance ID in <paramref name="instanceIDs"/> to its asset
        /// <see cref="GUID"/> (all-zero for non-persistent/invalid IDs); throws
        /// <see cref="ArgumentException"/> on length mismatch (matches Unity 6000.0.71f1,
        /// tests/projects/assetdbhelpers idsToGuids.*).</summary>
        [Unbound.ImplementedIn(Compat.AssetDbHelpersFamily)]
        public static void InstanceIDsToGUIDs(NativeArray<int> instanceIDs, NativeArray<GUID> guidsOut)
        {
            if (!Compat.AssetDbHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AssetDatabase.InstanceIDsToGUIDs");
                return;
            }
            if (!instanceIDs.IsCreated)
                throw new ArgumentException("NativeArray is uninitialized", nameof(instanceIDs));
            if (!guidsOut.IsCreated)
                throw new ArgumentException("NativeArray is uninitialized", nameof(guidsOut));
            if (instanceIDs.Length != guidsOut.Length)
                throw new ArgumentException("instanceIDs and guidsOut size mismatch!");
            for (int i = 0; i < instanceIDs.Length; i++)
            {
                int id = instanceIDs[i];
                guidsOut[i] = id != 0 && TryGetGUIDAndLocalFileIdentifier(id, out var g, out _) && !string.IsNullOrEmpty(g)
                    ? new GUID(g)
                    : default;
            }
        }

        public static string[] FindAssets(string filter) => FindAssets(filter, null);

        /// <summary>`t:Type` (by asset type or script class, base classes included), `l:label`, and name
        /// words (all must appear in the file name), within the given folders.</summary>
        public static string[] FindAssets(string filter, string[] searchInFolders)
        {
            long traceStart = Trace.PerfOn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            try { return FindAssetsCore(filter, searchInFolders); }
            finally { if (traceStart != 0) Trace.Perf("AssetDatabase.FindAssets", traceStart); }
        }

        static string[] FindAssetsCore(string filter, string[] searchInFolders)
        {
            var types = new List<string>();
            var names = new List<string>();
            var labels = new List<string>();
            var globs = new List<(System.Text.RegularExpressions.Regex Pattern, bool WholePath)>();
            foreach (var token in (filter ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (token.StartsWith("t:", StringComparison.OrdinalIgnoreCase)) types.Add(token.Substring(2));
                else if (token.StartsWith("l:", StringComparison.OrdinalIgnoreCase)) labels.Add(token.Substring(2));
                else if (token.StartsWith("glob:", StringComparison.OrdinalIgnoreCase)) globs.Add(Glob(token.Substring(5).Trim('"')));
                else if (token.StartsWith("ref:", StringComparison.OrdinalIgnoreCase)) { }
                else names.Add(token);
            }
            string[] folders = null;
            if (searchInFolders != null)
            {
                if (Compat.CollectHierarchyDepsMeasured)
                {
                    if (searchInFolders.Length > 0)
                    {
                        _ = Entries;
                        var valid = new List<string>(searchInFolders.Length);
                        bool expandedPackages = false;
                        foreach (var raw in searchInFolders)
                        {
                            if (!expandedPackages && string.Equals(raw, "Packages", StringComparison.Ordinal))
                            {
                                expandedPackages = true;
                                valid.Add("Packages/");
                                continue;
                            }
                            string sanitized = raw.Replace('\\', '/').TrimEnd('/');
                            if (s_ByPath.TryGetValue(sanitized, out var entry))
                            {
                                if (entry.Kind == "folder")
                                    valid.Add(sanitized + "/");
                                continue;
                            }
                            Debug.LogWarning($"AssetDatabase.FindAssets: Folder not found: '{sanitized}'");
                        }
                        if (valid.Count == 0) return Array.Empty<string>();
                        folders = valid.ToArray();
                    }
                }
                else
                {
                    folders = searchInFolders.Select(f => f.TrimEnd('/') + "/").ToArray();
                }
            }
            var index = EnsureSearchIndex();
            string[] typesArr = types.Count > 0 ? new string[types.Count] : null;
            for (int i = 0; i < types.Count; i++) typesArr[i] = types[i].ToLowerInvariant();
            string[] namesArr = names.Count > 0 ? names.ToArray() : null;
            string[] labelsArr = labels.Count > 0 ? labels.ToArray() : null;
            var globsArr = globs.Count > 0 ? globs.ToArray() : null;

            if (folders != null)
            {
                var sorted = index.ByPathSorted;
                if (folders.Length == 1)
                {
                    FindRangeByPrefix(sorted, folders[0], out int lo, out int hi);
                    if (lo >= hi) return Array.Empty<string>();
                    var matched = new List<Entry>();
                    for (int i = lo; i < hi; i++)
                    {
                        var e = sorted[i];
                        if (MatchesFilter(e, namesArr, labelsArr, typesArr, globsArr))
                            matched.Add(e);
                    }
                    if (matched.Count == 0) return Array.Empty<string>();
                    if (matched.Count > 1) matched.Sort(static (a, b) => a.ListIndex.CompareTo(b.ListIndex));
                    var guids = new string[matched.Count];
                    for (int i = 0; i < matched.Count; i++) guids[i] = matched[i].Guid;
                    return guids;
                }
                else
                {
                    var matched = new List<Entry>();
                    HashSet<int> seen = null;
                    for (int f = 0; f < folders.Length; f++)
                    {
                        FindRangeByPrefix(sorted, folders[f], out int lo, out int hi);
                        for (int i = lo; i < hi; i++)
                        {
                            var e = sorted[i];
                            if (!MatchesFilter(e, namesArr, labelsArr, typesArr, globsArr)) continue;
                            if ((seen ??= new HashSet<int>()).Add(e.ListIndex))
                                matched.Add(e);
                        }
                    }
                    if (matched.Count == 0) return Array.Empty<string>();
                    if (matched.Count > 1) matched.Sort(static (a, b) => a.ListIndex.CompareTo(b.ListIndex));
                    var guids = new string[matched.Count];
                    for (int i = 0; i < matched.Count; i++) guids[i] = matched[i].Guid;
                    return guids;
                }
            }

            if (typesArr != null && typesArr.Length == 1 && TryPickTypeBucket(index, typesArr[0], out var bucket))
            {
                if (bucket == null || bucket.Length == 0) return Array.Empty<string>();
                var result = new List<string>();
                for (int i = 0; i < bucket.Length; i++)
                {
                    var e = bucket[i];
                    if (MatchesFilter(e, namesArr, labelsArr, typesArr, globsArr))
                        result.Add(e.Guid);
                }
                return result.ToArray();
            }

            {
                var entries = Entries;
                var result = new List<string>();
                for (int i = 0; i < entries.Count; i++)
                {
                    var e = entries[i];
                    // The Assets folder and package roots are listed, but no search finds them
                    // (tests/projects/defaultasset folder.assetsRoot.listed, packagefolders find.*).
                    if (IsRootFolder(e.Path)) continue;
                    if (MatchesFilter(e, namesArr, labelsArr, typesArr, globsArr))
                        result.Add(e.Guid);
                }
                return result.ToArray();
            }
        }

        static void FindRangeByPrefix(Entry[] sorted, string prefix, out int lo, out int hi)
        {
            int left = 0, right = sorted.Length;
            while (left < right)
            {
                int mid = left + ((right - left) >> 1);
                if (string.Compare(sorted[mid].Path, prefix, StringComparison.OrdinalIgnoreCase) < 0)
                    left = mid + 1;
                else
                    right = mid;
            }
            lo = left;
            int end = lo;
            while (end < sorted.Length && sorted[end].Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                end++;
            hi = end;
        }

        static bool TryPickTypeBucket(SearchIndex index, string lowerType, out Entry[] bucket)
        {
            switch (lowerType)
            {
                case "prefab":
                    index.ByExt.TryGetValue(".prefab", out bucket);
                    return true;
                case "scene":
                case "sceneasset":
                    index.ByExt.TryGetValue(".unity", out bucket);
                    return true;
                case "texture":
                case "texture2d":
                case "sprite":
                    index.ByKind.TryGetValue("texture", out bucket);
                    return true;
                case "material":
                    if (!index.HasVfx) { index.ByExt.TryGetValue(".mat", out bucket); return true; }
                    bucket = null; return false;
                case "audioclip":
                    index.ByKind.TryGetValue("audio", out bucket);
                    return true;
                case "animationclip":
                    index.ByExt.TryGetValue(".anim", out bucket);
                    return true;
                case "animatorcontroller":
                case "runtimeanimatorcontroller":
                    index.ByExt.TryGetValue(".controller", out bucket);
                    return true;
                case "textasset":
                    index.ByKind.TryGetValue("text", out bucket);
                    return true;
                case "shader":
                    if (!index.HasVfx) { index.ByKind.TryGetValue("shader", out bucket); return true; }
                    bucket = null; return false;
                case "computeshader":
                    if (!index.HasVfx) { index.ByKind.TryGetValue("compute", out bucket); return true; }
                    bucket = null; return false;
                case "visualeffectobject":
                case "visualeffectasset":
                case "visualeffectsubgraph":
                    index.ByKind.TryGetValue("vfx", out bucket);
                    return true;
                case "visualeffectsubgraphoperator":
                    index.ByExt.TryGetValue(UnityEditor.VFX.VisualEffectSubgraphOperator.Extension, out bucket);
                    return true;
                case "visualeffectsubgraphblock":
                    index.ByExt.TryGetValue(UnityEditor.VFX.VisualEffectSubgraphBlock.Extension, out bucket);
                    return true;
                case "font":
                    index.ByKind.TryGetValue("font", out bucket);
                    return true;
                case "model":
                case "mesh":
                    index.ByKind.TryGetValue("model", out bucket);
                    return true;
                case "monoscript":
                case "script":
                    index.ByKind.TryGetValue("script", out bucket);
                    return true;
                case "folder":
                    index.ByKind.TryGetValue("folder", out bucket);
                    return true;
                case "themestylesheet":
                    index.ByExt.TryGetValue(".tss", out bucket);
                    return true;
                case "visualtreeasset":
                    index.ByExt.TryGetValue(".uxml", out bucket);
                    return true;
                case "gameobject":
                case "spriteatlas":
                case "defaultasset":
                case "object":
                    bucket = null;
                    return false;
                default:
                    // Any other type filter is a ScriptableObject / custom MonoBehaviour asset (`.asset` only).
                    bucket = index.AssetExtEntries;
                    return true;
            }
        }

        static bool MatchesFilter(
            Entry e,
            string[] names,
            string[] labels,
            string[] lowerTypes,
            (System.Text.RegularExpressions.Regex Pattern, bool WholePath)[] globs)
        {
            if (names != null)
            {
                var fileName = e.FileName;
                for (int i = 0; i < names.Length; i++)
                {
                    if (!MatchesNameToken(fileName, e.RawFileName, names[i])) return false;
                }
            }
            if (labels != null)
            {
                var entryLabels = e.Labels;
                if (entryLabels == null || entryLabels.Length == 0) return false;
                bool anyLabel = false;
                for (int i = 0; i < labels.Length; i++)
                {
                    var want = labels[i];
                    for (int j = 0; j < entryLabels.Length; j++)
                    {
                        if (string.Equals(entryLabels[j], want, StringComparison.OrdinalIgnoreCase))
                        {
                            anyLabel = true;
                            break;
                        }
                    }
                    if (anyLabel) break;
                }
                if (!anyLabel) return false;
            }
            if (lowerTypes != null)
            {
                bool anyType = false;
                for (int i = 0; i < lowerTypes.Length; i++)
                {
                    if (MatchesLowerType(e, lowerTypes[i])) { anyType = true; break; }
                }
                if (!anyType) return false;
            }
            if (globs != null)
            {
                for (int i = 0; i < globs.Length; i++)
                {
                    var g = globs[i];
                    if (!g.Pattern.IsMatch(g.WholePath ? e.Path : e.RawFileName)) return false;
                }
            }
            return true;
        }

        static bool MatchesNameToken(string fileName, string rawFileName, string token)
        {
            if (string.IsNullOrEmpty(token)) return true;
            if (token.IndexOf('*') < 0 && token.IndexOf('?') < 0)
                return fileName.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
            return WildcardMatch(fileName, token)
                || (!string.IsNullOrEmpty(rawFileName) && WildcardMatch(rawFileName, token));
        }

        static bool WildcardMatch(string text, string pattern)
        {
            int ti = 0, pi = 0, starIdx = -1, matchIdx = 0;
            while (ti < text.Length)
            {
                if (pi < pattern.Length && (pattern[pi] == '?'
                    || char.ToUpperInvariant(pattern[pi]) == char.ToUpperInvariant(text[ti])))
                {
                    ti++;
                    pi++;
                }
                else if (pi < pattern.Length && pattern[pi] == '*')
                {
                    starIdx = pi++;
                    matchIdx = ti;
                }
                else if (starIdx >= 0)
                {
                    pi = starIdx + 1;
                    ti = ++matchIdx;
                }
                else
                {
                    return false;
                }
            }
            while (pi < pattern.Length && pattern[pi] == '*') pi++;
            return pi == pattern.Length;
        }

        /// <summary>A `glob:` pattern: `**` any path, `*` any name characters, `?` one; a pattern
        /// without a folder matches file names.</summary>
        static (System.Text.RegularExpressions.Regex, bool) Glob(string pattern)
        {
            var regex = new System.Text.StringBuilder("^");
            for (int i = 0; i < pattern.Length; i++)
            {
                char c = pattern[i];
                if (c == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    regex.Append(".*");
                    i++;
                    if (i + 1 < pattern.Length && pattern[i + 1] == '/') i++;
                }
                else if (c == '*') regex.Append("[^/]*");
                else if (c == '?') regex.Append("[^/]");
                else regex.Append(System.Text.RegularExpressions.Regex.Escape(c.ToString()));
            }
            regex.Append('$');
            return (new System.Text.RegularExpressions.Regex(regex.ToString(), System.Text.RegularExpressions.RegexOptions.IgnoreCase), pattern.Contains('/'));
        }

        static bool MatchesLowerType(Entry e, string lowerType)
        {
            var ext = e.ExtLower;
            switch (lowerType)
            {
                case "prefab": return ext == ".prefab";
                // SpeedTree 7 and 8 trees are GameObjects (corrupt .spm files import as DefaultAsset).
                case "gameobject":
                    return ext == ".prefab" || e.Kind == "model"
                        || (e.Kind == Unbound.SpeedTree.SpeedTree8Imports.Kind && !IsCorruptSpeedTree7(e));
                case "scene": case "sceneasset": return ext == ".unity";
                case "texture": case "texture2d": return e.Kind == "texture";
                case "sprite": return e.Kind == "texture";
                case "material": return ext == ".mat" || e.Kind == "vfx" && VisualEffectImports.Imports<Material>(e.Guid);
                case "audioclip": return e.Kind == "audio";
                case "animationclip": return ext == ".anim";
                case "animatorcontroller": case "runtimeanimatorcontroller": return ext == ".controller";
                case "textasset": return e.Kind == "text";
                case "shader": return e.Kind == "shader" || e.Kind == "vfx" && VisualEffectImports.Imports<Shader>(e.Guid);
                case "computeshader": return e.Kind == "compute" || e.Kind == "vfx" && VisualEffectImports.Imports<ComputeShader>(e.Guid);
                // Graph files by what they import to: an effect asset, or a subgraph by its extension
                // (and, above, the shaders, compute shaders and materials a compiled graph has).
                case "visualeffectobject": return e.Kind == "vfx";
                case "visualeffectasset": return e.Kind == "vfx" && ext == UnityEditor.VFX.VisualEffectResource.Extension;
                case "visualeffectsubgraph": return e.Kind == "vfx" && ext != UnityEditor.VFX.VisualEffectResource.Extension;
                case "visualeffectsubgraphoperator": return ext == UnityEditor.VFX.VisualEffectSubgraphOperator.Extension;
                case "visualeffectsubgraphblock": return ext == UnityEditor.VFX.VisualEffectSubgraphBlock.Extension;
                case "font": return e.Kind == "font";
                // V1 atlases and the SpriteAtlas a V2 atlas imports to (tests/projects/spriteatlaseditor,
                // each in its own Sprite Packer mode).
                case "spriteatlas": return ext == ".spriteatlas" || ext == ".spriteatlasv2";
                case "model": case "mesh": return e.Kind == "model";
                case "monoscript": case "script": return e.Kind == "script";
                case "defaultasset":
                    return e.Kind == "folder" || e.Kind == "unknown" || e.Kind == "plugin" || e.Kind == "scene"
                        || (e.Kind == Unbound.SpeedTree.SpeedTree8Imports.Kind && IsCorruptSpeedTree7(e));
                case "folder": return e.Kind == "folder";
                case "stylesheet": return ext == ".uss" || ext == ".tss";
                case "themestylesheet": return ext == ".tss";
                case "visualtreeasset": return ext == ".uxml";
                case "object": return true;
            }
            if (ext != ".asset") return false;
            // A ScriptableObject asset: compare with its script class and base classes.
            var scriptType = ScriptTypeOfAsset(e.Guid);
            if (lowerType == "scriptableobject") return scriptType != null;
            for (var t = scriptType; t != null; t = t.BaseType)
                if (t.Name.Equals(lowerType, StringComparison.OrdinalIgnoreCase) || (t.FullName ?? "").Equals(lowerType, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Whether a SpeedTree 7 (<c>.spm</c>) asset is corrupt (imports as a
        /// <see cref="DefaultAsset"/> instead of a <see cref="GameObject"/>, measured on Unity
        /// 6000.0.71f1 in <c>tests/projects/speedtree7</c> profile <c>synthetic</c>).</summary>
        static bool IsCorruptSpeedTree7(Entry e)
        {
            if (!Compat.SpeedTreeImporterEditsMeasured || !e.Path.EndsWith(".spm", StringComparison.OrdinalIgnoreCase))
                return false;
            if (AssetDatabaseRuntime.IsMainLoaded(e.Guid))
                return AssetDatabaseRuntime.LoadFile(e.Guid)?.MainObject is DefaultAsset;
            return AssetImporter.GetAtPath(e.Path) is SpeedTreeImporter imp && imp.LODHeights.Length == 0;
        }

        static readonly Dictionary<string, (string Guid, long FileId)> s_ScriptOfAsset =
            new Dictionary<string, (string Guid, long FileId)>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The script class of a native-format asset's scriptable object (the file's first
        /// script reference, read without loading it), or null.</summary>
        static Type ScriptTypeOfAsset(string guid)
        {
            if (!s_ScriptOfAsset.TryGetValue(guid, out var scriptRef))
            {
                if (!Native.IsReady)
                {
                    scriptRef = ReadScriptRefFromAssetFile(guid);
                    s_ScriptOfAsset[guid] = scriptRef;
                }
                else
                {
                    if (!s_ScriptBatchLoaded && Native.HasCallBinary && ++s_SingleScriptMisses >= 8)
                    {
                        PopulateMainTypesBatchNative(mode: 1);
                        if (s_ScriptOfAsset.TryGetValue(guid, out scriptRef))
                            return string.IsNullOrEmpty(scriptRef.Guid) || scriptRef.FileId == 0
                                ? null
                                : GameDomain.ResolveScript(scriptRef.Guid, scriptRef.FileId);
                    }
                    using var doc = JsonDocument.Parse(Native.Call("asset-script", JsonSerializer.Serialize(new { guid })));
                    var root = doc.RootElement;
                    string scriptGuid = root.TryGetProperty("script", out var sg) && sg.ValueKind == JsonValueKind.String ? sg.GetString() : null;
                    long scriptFileId = root.TryGetProperty("fileId", out var sf) && sf.ValueKind == JsonValueKind.Number
                        ? sf.GetInt64()
                        : (!string.IsNullOrEmpty(scriptGuid) ? MonoScript.ScriptFileId : 0);
                    scriptRef = (scriptGuid, scriptFileId);
                    s_ScriptOfAsset[guid] = scriptRef;
                }
            }
            return string.IsNullOrEmpty(scriptRef.Guid) || scriptRef.FileId == 0
                ? null
                : GameDomain.ResolveScript(scriptRef.Guid, scriptRef.FileId);
        }

        static string StripYamlInlineComment(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            bool inSingle = false;
            bool inDouble = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (inSingle)
                {
                    if (c == '\'')
                    {
                        if (i + 1 < s.Length && s[i + 1] == '\'') { i++; continue; }
                        inSingle = false;
                    }
                }
                else if (inDouble)
                {
                    if (c == '\\') { i++; continue; }
                    if (c == '"') inDouble = false;
                }
                else
                {
                    if (c == '\'') inSingle = true;
                    else if (c == '"') inDouble = true;
                    else if (c == '#' && (i == 0 || char.IsWhiteSpace(s[i - 1])))
                        return s.Substring(0, i);
                }
            }
            return s;
        }

        static string UnquoteYamlScalar(string s)
        {
            s = s.Trim();
            if (s.Length >= 2 && s[0] == '\'' && s[s.Length - 1] == '\'')
                return s.Substring(1, s.Length - 2).Replace("''", "'");
            if (s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"')
                return s.Substring(1, s.Length - 2);
            return s;
        }

        static string NormalizeHexGuid(string raw)
        {
            string g = UnquoteYamlScalar(StripYamlInlineComment(raw));
            if (g.Length != 32) return null;
            for (int i = 0; i < 32; i++)
                if (!Uri.IsHexDigit(g[i])) return null;
            return g.ToLowerInvariant();
        }

        static (string Guid, long FileId) ParseScriptFlowRef(string text)
        {
            int open = text.IndexOf('{');
            int close = text.LastIndexOf('}');
            string inner = open >= 0 && close > open
                ? text.Substring(open + 1, close - open - 1)
                : text.Trim().Trim('{', '}');
            string scriptGuid = null;
            long fileId = 0;
            foreach (string rawPart in inner.Split(','))
            {
                string part = rawPart.Trim();
                if (part.StartsWith("fileID:", StringComparison.Ordinal))
                {
                    string v = StripYamlInlineComment(part.Substring(7)).Trim();
                    if (!long.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out fileId))
                        return default;
                }
                else if (part.StartsWith("guid:", StringComparison.Ordinal))
                {
                    scriptGuid = NormalizeHexGuid(part.Substring(5));
                }
            }
            return !string.IsNullOrEmpty(scriptGuid) && fileId != 0 ? (scriptGuid, fileId) : default;
        }

        static (string Guid, long FileId) ReadScriptRefFromAssetFile(string guid)
        {
            string path = GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path)) return default;
            string full = FileOf(path);
            if (string.IsNullOrEmpty(full) || !System.IO.File.Exists(full)) return default;
            try
            {
                const int MaxFlowChars = 4096;
                var head = new byte[20];
                int headLen;
                using (var fs = System.IO.File.OpenRead(full))
                    headLen = fs.Read(head, 0, head.Length);
                if (headLen == 0) return default;
                for (int i = 0; i < headLen; i++)
                    if (head[i] == 0) return default;

                string fileStem = System.IO.Path.GetFileNameWithoutExtension(path) ?? "";
                var docs = new List<(string Name, string Guid, long FileId)>();
                bool inDoc114 = false;
                bool sawRootType = false;
                int topIndent = -1;
                bool seenScript = false;
                bool inScriptBlock = false;
                System.Text.StringBuilder flowBuf = null;
                string curName = "";
                string curGuid = null;
                long curFileId = 0;
                bool curBlockFileIdBad = false;
                bool firstLine = true;

                void FinishDoc()
                {
                    if (!inDoc114) return;
                    if (flowBuf != null)
                    {
                        var parsed = ParseScriptFlowRef(flowBuf.ToString());
                        curGuid = parsed.Guid;
                        curFileId = parsed.FileId;
                    }
                    else if (curBlockFileIdBad)
                    {
                        curFileId = 0;
                    }
                    docs.Add((curName, curGuid, curFileId));
                }

                foreach (string rawLine in System.IO.File.ReadLines(full))
                {
                    if (rawLine.IndexOf('\0') >= 0) return default;
                    string line = firstLine && rawLine.Length > 0 && rawLine[0] == '\uFEFF'
                        ? rawLine.Substring(1)
                        : rawLine;
                    firstLine = false;

                    if (line.StartsWith("--- !u!", StringComparison.Ordinal))
                    {
                        FinishDoc();
                        inDoc114 = false;
                        sawRootType = false;
                        topIndent = -1;
                        seenScript = false;
                        inScriptBlock = false;
                        flowBuf = null;
                        curName = "";
                        curGuid = null;
                        curFileId = 0;
                        curBlockFileIdBad = false;

                        string[] parts = line.Substring(7).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2
                            && int.TryParse(parts[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int classId)
                            && classId == 114
                            && parts[1].Length > 1 && parts[1][0] == '&'
                            && !(parts.Length >= 3 && parts[2] == "stripped"))
                        {
                            inDoc114 = true;
                        }
                        continue;
                    }

                    if (!inDoc114) continue;

                    if (flowBuf != null)
                    {
                        string piece = line.Trim();
                        if (flowBuf.Length + 1 + piece.Length > MaxFlowChars)
                        {
                            flowBuf = null;
                            seenScript = true;
                            continue;
                        }
                        flowBuf.Append(' ').Append(piece);
                        if (line.IndexOf('}') >= 0)
                        {
                            var parsed = ParseScriptFlowRef(flowBuf.ToString());
                            curGuid = parsed.Guid;
                            curFileId = parsed.FileId;
                            flowBuf = null;
                            seenScript = true;
                        }
                        continue;
                    }

                    string trimmedStart = line.TrimStart();
                    if (trimmedStart.Length == 0 || trimmedStart[0] == '#') continue;

                    int indent = 0;
                    while (indent < line.Length && line[indent] == ' ') indent++;

                    if (!sawRootType)
                    {
                        if (indent == 0 && line.TrimEnd().EndsWith(":", StringComparison.Ordinal))
                            sawRootType = true;
                        continue;
                    }

                    if (topIndent < 0)
                    {
                        if (indent <= 0) continue;
                        topIndent = indent;
                    }

                    if (inScriptBlock)
                    {
                        if (indent > topIndent)
                        {
                            string trimmed = line.Substring(indent).Trim();
                            if (trimmed.StartsWith("fileID:", StringComparison.Ordinal))
                            {
                                string v = StripYamlInlineComment(trimmed.Substring(7)).Trim();
                                if (long.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedId))
                                    curFileId = parsedId;
                                else
                                    curBlockFileIdBad = true;
                            }
                            else if (trimmed.StartsWith("guid:", StringComparison.Ordinal))
                            {
                                string g = NormalizeHexGuid(trimmed.Substring(5));
                                if (!string.IsNullOrEmpty(g)) curGuid = g;
                            }
                            continue;
                        }
                        inScriptBlock = false;
                        seenScript = true;
                        if (curBlockFileIdBad) curFileId = 0;
                    }

                    if (indent != topIndent) continue;
                    string field = line.Substring(topIndent);
                    if (field.Length == 0 || field[0] == '-') continue;

                    if (!seenScript && field.StartsWith("m_Script:", StringComparison.Ordinal))
                    {
                        string val = StripYamlInlineComment(field.Substring(9)).Trim();
                        if (val.Length == 0)
                        {
                            inScriptBlock = true;
                        }
                        else if (val[0] == '{')
                        {
                            if (val.IndexOf('}') >= 0)
                            {
                                var parsed = ParseScriptFlowRef(val);
                                curGuid = parsed.Guid;
                                curFileId = parsed.FileId;
                                seenScript = true;
                            }
                            else if (val.Length <= MaxFlowChars)
                            {
                                flowBuf = new System.Text.StringBuilder(val);
                            }
                            else
                            {
                                seenScript = true;
                            }
                        }
                        else
                        {
                            seenScript = true;
                        }
                    }
                    else if (curName.Length == 0 && field.StartsWith("m_Name:", StringComparison.Ordinal))
                    {
                        curName = UnquoteYamlScalar(StripYamlInlineComment(field.Substring(7)));
                    }
                }
                FinishDoc();
                if (docs.Count == 0) return default;
                var chosen = docs[0];
                if (docs.Count > 1 && !string.IsNullOrEmpty(fileStem))
                {
                    foreach (var d in docs)
                    {
                        if (string.Equals(d.Name, fileStem, StringComparison.Ordinal))
                        {
                            chosen = d;
                            break;
                        }
                    }
                }
                return !string.IsNullOrEmpty(chosen.Guid) && chosen.FileId != 0 ? (chosen.Guid, chosen.FileId) : default;
            }
            catch { }
            return default;
        }

        static Entry EntryOf(Object obj)
        {
            var path = obj != null ? GetAssetPath(obj) : null;
            if (string.IsNullOrEmpty(path)) return null;
            _ = Entries;
            return s_ByPath.TryGetValue(path, out var e) ? e : null;
        }

        /// <summary>The labels the asset's .meta lists.</summary>
        public static string[] GetLabels(Object obj) => (string[])(EntryOf(obj)?.Labels ?? Array.Empty<string>()).Clone();

        internal static string[] GetLabelsByPathInternal(string path)
        {
            if (string.IsNullOrEmpty(path)) return Array.Empty<string>();
            _ = Entries;
            return s_ByPath.TryGetValue(path, out var e) && e.Labels != null
                ? e.Labels
                : Array.Empty<string>();
        }

        /// <summary>The labels assigned to the asset identified by <paramref name="guid"/>
        /// (matches Unity 6000.0.71f1, tests/projects/assetdbhelpers labels.*).</summary>
        [Unbound.ImplementedIn(Compat.AssetDbHelpersFamily)]
        public static string[] GetLabels(GUID guid)
        {
            if (!Compat.AssetDbHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AssetDatabase.GetLabels");
                return Array.Empty<string>();
            }
            if (guid.Empty()) return Array.Empty<string>();
            _ = Entries;
            return s_ByGuid.TryGetValue(guid.ToString(), out var e) && e.Labels != null
                ? (string[])e.Labels.Clone()
                : Array.Empty<string>();
        }

        /// <summary>Every asset label present across the database with its asset count
        /// (case-sensitive; labels with count 0 are omitted; matches Unity 6000.0.71f1,
        /// tests/projects/assetdbtexturerest assetdb/allLabels/custom).</summary>
        [Unbound.ImplementedIn(Compat.AssetDbTextureRestFamily)]
        internal static Dictionary<string, float> GetAllLabels()
        {
            var result = new Dictionary<string, float>(StringComparer.Ordinal);
            if (!Compat.AssetDbTextureRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AssetDatabase.GetAllLabels");
                return result;
            }
            foreach (var entry in Entries)
            {
                if (entry.Labels == null || entry.Labels.Length == 0) continue;
                foreach (var label in entry.Labels)
                {
                    if (string.IsNullOrEmpty(label)) continue;
                    result.TryGetValue(label, out float count);
                    result[label] = count + 1f;
                }
            }
            return result;
        }

        /// <summary>A content hash identifying the imported state of the asset at
        /// <paramref name="path"/>, its <c>.meta</c>, active target platform (for
        /// platform-dependent importers), and transitive shader <c>#include</c> files; returns an
        /// invalid all-zero hash for null, empty, or missing assets (matches Unity 6000.0.71f1,
        /// tests/projects/assetdbtexturerest assetdb/depHash/*).</summary>
        [Unbound.ImplementedIn(Compat.AssetDbTextureRestFamily)]
        public static Hash128 GetAssetDependencyHash(string path)
        {
            if (!Compat.AssetDbTextureRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AssetDatabase.GetAssetDependencyHash");
                return default;
            }
            if (string.IsNullOrEmpty(path)) return default;
            if (SettingsAssets.AtPath(path) is SettingsFile settings)
                return CachedAssetDependencyHash(settings.Guid, settings.AssetPath, importer: null);
            var entry = ListedEntry(path);
            return entry == null ? default : CachedAssetDependencyHash(entry.Guid, entry.Path, entry.Importer);
        }

        /// <summary>A content hash identifying the imported state of the asset with
        /// <paramref name="guid"/>, its <c>.meta</c>, active target platform (for
        /// platform-dependent importers), and transitive shader <c>#include</c> files; returns an
        /// invalid all-zero hash for empty or unknown GUIDs (matches Unity 6000.0.71f1,
        /// tests/projects/assetdbtexturerest assetdb/depHash/*).</summary>
        [Unbound.ImplementedIn(Compat.AssetDbTextureRestFamily)]
        public static Hash128 GetAssetDependencyHash(GUID guid)
        {
            if (!Compat.AssetDbTextureRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AssetDatabase.GetAssetDependencyHash");
                return default;
            }
            if (guid.Empty()) return default;
            string guidStr = guid.ToString();
            if (SettingsAssets.ByGuid(guidStr) is SettingsFile settings)
                return CachedAssetDependencyHash(settings.Guid, settings.AssetPath, importer: null);
            _ = Entries;
            return s_ByGuid.TryGetValue(guidStr, out var entry)
                ? CachedAssetDependencyHash(entry.Guid, entry.Path, entry.Importer)
                : default;
        }

        internal static void InvalidateDependencyHash(string guid, string path = null)
        {
            InvalidateMainTypeAndScriptForGuid(guid);
            if (s_DependencyHashes.Count == 0) return;
            if (!string.IsNullOrEmpty(guid))
            {
                s_DependencyHashes.Remove(guid);
                string prefix = guid + "|";
                var matching = new List<string>();
                foreach (var key in s_DependencyHashes.Keys)
                    if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) matching.Add(key);
                foreach (var key in matching) s_DependencyHashes.Remove(key);
            }
            if (!string.IsNullOrEmpty(path) && IsShaderIncludeExtension(path))
            {
                var toRemove = new List<string>();
                foreach (var kv in s_DependencyHashes)
                    if (kv.Value.IsShader) toRemove.Add(kv.Key);
                foreach (var key in toRemove) s_DependencyHashes.Remove(key);
            }
        }

        static bool IsPlatformDependentImporter(string importer) => importer is
            "TextureImporter" or "AudioImporter" or "ModelImporter" or "ShaderImporter"
            or "ComputeShaderImporter" or "RayTracingShaderImporter" or "SpriteAtlasImporter"
            or "PluginImporter" or "VideoClipImporter" or "SpeedTreeImporter";

        static bool IsShaderIncludeExtension(string path)
        {
            string ext = System.IO.Path.GetExtension(path);
            return ext.Equals(".cginc", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".hlsl", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".glslinc", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".shader", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".compute", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".raytrace", StringComparison.OrdinalIgnoreCase);
        }

        static bool IsShaderImporter(string importer, string path) =>
            importer is "ShaderImporter" or "ComputeShaderImporter" or "RayTracingShaderImporter"
            || IsShaderIncludeExtension(path ?? "");

        static Hash128 CachedAssetDependencyHash(string guid, string canonicalPath, string importer)
        {
            bool platformDep = IsPlatformDependentImporter(importer);
            string cacheKey = platformDep
                ? (guid ?? "") + "|" + ((int)EditorUserBuildSettings.activeBuildTarget).ToString(CultureInfo.InvariantCulture)
                : (guid ?? "");
            if (s_DependencyHashes.TryGetValue(cacheKey, out var cached))
                return cached.Hash;
            bool isShader = IsShaderImporter(importer, canonicalPath);
            var hash = ComputeAssetDependencyHash(guid, canonicalPath, importer, isShader);
            if (hash.isValid)
                s_DependencyHashes[cacheKey] = (hash, isShader);
            return hash;
        }

        static Hash128 ComputeAssetDependencyHash(string guid, string canonicalPath, string importer, bool isShader)
        {
            using var hasher = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            void AppendString(string s)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(s ?? "");
                hasher.AppendData(BitConverter.GetBytes(bytes.Length));
                hasher.AppendData(bytes);
            }
            void AppendFile(string diskPath)
            {
                if (string.IsNullOrEmpty(diskPath))
                {
                    hasher.AppendData(new byte[] { 0 });
                    return;
                }
                if (System.IO.File.Exists(diskPath))
                {
                    hasher.AppendData(new byte[] { 1 });
                    using var stream = System.IO.File.OpenRead(diskPath);
                    hasher.AppendData(BitConverter.GetBytes(stream.Length));
                    byte[] buffer = new byte[8192];
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                        hasher.AppendData(buffer, 0, read);
                }
                else if (System.IO.Directory.Exists(diskPath))
                {
                    hasher.AppendData(new byte[] { 2 });
                }
                else
                {
                    hasher.AppendData(new byte[] { 0 });
                }
            }
            AppendString("Unbound.AssetDependencyHash.v2");
            AppendString((guid ?? "").ToLowerInvariant());
            AppendString(canonicalPath ?? "");
            if (IsPlatformDependentImporter(importer))
                AppendString(((int)EditorUserBuildSettings.activeBuildTarget).ToString(CultureInfo.InvariantCulture));
            string file = string.IsNullOrEmpty(ProjectInfo.ProjectPath) ? null : FileOf(canonicalPath);
            try
            {
                AppendFile(file);
                AppendFile(file != null ? file + ".meta" : null);
                if (isShader && !string.IsNullOrEmpty(file) && System.IO.File.Exists(file))
                {
                    var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { System.IO.Path.GetFullPath(file) };
                    AppendShaderIncludes(file, visited, AppendString, AppendFile);
                }
            }
            catch (System.IO.IOException)
            {
                return default;
            }
            catch (UnauthorizedAccessException)
            {
                return default;
            }
            byte[] digest = hasher.GetHashAndReset();
            ulong lo = BitConverter.ToUInt64(digest, 0);
            ulong hi = BitConverter.ToUInt64(digest, 8);
            if (lo == 0 && hi == 0) lo = 1;
            return new Hash128(lo, hi);
        }

        static void AppendShaderIncludes(string diskFile, HashSet<string> visited, Action<string> appendString, Action<string> appendFile)
        {
            string source = System.IO.File.ReadAllText(diskFile);
            string dir = System.IO.Path.GetDirectoryName(diskFile) ?? "";
            foreach (System.Text.RegularExpressions.Match match in s_ShaderIncludeDirective.Matches(source))
            {
                string includePath = match.Groups[1].Value.Replace('\\', '/');
                string resolved = ResolveShaderInclude(dir, includePath);
                if (resolved == null) continue;
                string full = System.IO.Path.GetFullPath(resolved);
                if (!visited.Add(full)) continue;
                appendString("include:" + includePath);
                appendFile(full);
                AppendShaderIncludes(full, visited, appendString, appendFile);
            }
        }

        /// <summary>Collects project-relative asset paths of <c>#include</c> files reachable from
        /// a shader/compute/raytrace/include asset, reusing <see cref="AppendShaderIncludes"/>.</summary>
        internal static void CollectShaderIncludeAssetPaths(string assetPath, List<string> results)
        {
            if (string.IsNullOrEmpty(assetPath) || string.IsNullOrEmpty(ProjectInfo.ProjectPath)) return;
            if (!IsShaderIncludeExtension(assetPath))
                return;
            string disk = FileOf(assetPath);
            if (string.IsNullOrEmpty(disk) || !System.IO.File.Exists(disk)) return;
            string root = System.IO.Path.GetFullPath(ProjectInfo.ProjectPath);
            if (!root.EndsWith(System.IO.Path.DirectorySeparatorChar)) root += System.IO.Path.DirectorySeparatorChar;
            string physicalRoot = null;
            try
            {
                string resolved = ConsoleLogPath.Resolve(ProjectInfo.ProjectPath);
                if (!string.IsNullOrEmpty(resolved))
                {
                    if (!resolved.EndsWith(System.IO.Path.DirectorySeparatorChar)) resolved += System.IO.Path.DirectorySeparatorChar;
                    if (!string.Equals(resolved, root, StringComparison.OrdinalIgnoreCase)) physicalRoot = resolved;
                }
            }
            catch (Exception) { }
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { System.IO.Path.GetFullPath(disk) };
            try
            {
                AppendShaderIncludes(disk, visited, _ => { }, full =>
                {
                    string rel;
                    if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        rel = full.Substring(root.Length).Replace('\\', '/');
                    else if (physicalRoot != null && full.StartsWith(physicalRoot, StringComparison.OrdinalIgnoreCase))
                        rel = full.Substring(physicalRoot.Length).Replace('\\', '/');
                    else
                        return;
                    if (!string.IsNullOrEmpty(AssetPathToGUID(rel, AssetPathToGUIDOptions.OnlyExistingAssets)))
                        results.Add(rel);
                });
            }
            catch (System.IO.IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        static string ResolveShaderInclude(string currentDir, string includePath)
        {
            if (string.IsNullOrEmpty(includePath)) return null;
            if (!string.IsNullOrEmpty(currentDir))
            {
                string rel = System.IO.Path.Combine(currentDir, includePath);
                if (System.IO.File.Exists(rel)) return rel;
            }
            if (!string.IsNullOrEmpty(ProjectInfo.ProjectPath))
            {
                if (includePath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
                    || includePath.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
                {
                    string assetFile = FileOf(includePath);
                    if (System.IO.File.Exists(assetFile)) return assetFile;
                }
                string fromAssets = System.IO.Path.Combine(ProjectInfo.ProjectPath, "Assets", includePath);
                if (System.IO.File.Exists(fromAssets)) return fromAssets;
            }
            return null;
        }

        /// <summary>Writes edited settings assets (in Edit mode, as the Editor) and the files of
        /// dirty assets, in both modes (<see cref="AssetFiles"/>).</summary>
        public static void SaveAssets()
        {
            using var write = SessionImports.Write();
            AssetFiles.SaveDirty(willSave: true, settings: true, writePrefabs: true);
            s_DependencyHashes.Clear();
        }

        /// <summary>Writes the asset of <paramref name="obj"/> when it is dirty. A prefab asset is
        /// one: its file is written when any of its objects is dirty, whichever of them is given
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/scenesave prefab-dirty-saves
        /// single.*: the root given, its script dirty).</summary>
        public static void SaveAssetIfDirty(Object obj)
        {
            // As Unity's own C# does: the file of the object, by its GUID, found by instance id (so
            // null throws, and a destroyed object with a file is still found).
            if (TryGetGUIDAndLocalFileIdentifier(obj.GetInstanceID(), out var guid, out _)) SaveAssetIfDirty(new GUID(guid));
        }

        /// <summary>Saves an asset file that has something to save (AssetFiles.SaveFileIfDirty). A
        /// project settings file is not written, edited or not: SaveAssets writes it (matches the
        /// Unity 6000.0.71f1 Editor, tests/projects/vfxwrites settings save if dirty guid).</summary>
        public static void SaveAssetIfDirty(GUID guid)
        {
            using var write = SessionImports.Write();
            string guidStr = guid.ToString();
            if (SettingsAssets.ByGuid(guidStr) == null) AssetFiles.SaveFileIfDirty(guidStr);
            InvalidateMainTypeAndScriptForGuid(guidStr);
            if (s_DependencyHashes.Count > 0)
            {
                string path = s_ByGuid != null && s_ByGuid.TryGetValue(guidStr, out var entry) ? entry.Path : null;
                InvalidateDependencyHash(guidStr, path);
            }
        }


        public static void ImportAsset(string path) => ImportAsset(path, ImportAssetOptions.Default);

        /// <summary>An asset of the database is imported again during the call, with or without
        /// <c>ForceUpdate</c>, whether or not it changed: its preprocessors, importer and
        /// postprocessors run again and the objects loaded before take the new import in place
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/importselfload plain.*, plain2.*,
        /// reimport.*, kept.*: textures and ScriptedImporter assets; <see cref="ImportAgain"/>). A
        /// loaded Visual Effect Graph compiles again (<see cref="VisualEffectImports.Reimport"/>),
        /// an asset not loaded yet is imported now (tests/projects/toolapis imported.during). A
        /// native-format asset (a YAML asset, prefab or scene), whose loaded objects are the asset,
        /// is read again only when its file changed on disk.</summary>
        public static void ImportAsset(string path, ImportAssetOptions options)
        {
            // Asked for while the editor domain loads: it runs once the load has ended.
            if (EditorInitialization.DeferImport(path, options)) return;
            s_RefreshDepth++;
            long traceStart = Trace.PerfOn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            try { ImportAssetCore(path, options); }
            finally
            {
                s_RefreshDepth--;
                if (traceStart != 0) Trace.Perf("AssetDatabase.ImportAsset", traceStart);
            }
        }

        static void ImportAssetCore(string path, ImportAssetOptions options)
        {
            using var write = SessionImports.Write();
            // A file or folder the database does not list yet is imported: its .meta written
            // (tests/projects/projectwrites 02.import).
            var normalized = path?.Replace('\\', '/').TrimEnd('/');
            if (!string.IsNullOrEmpty(normalized) && ExistingGuid(normalized).Length == 0 && Editable(normalized) && Exists(normalized))
            {
                ImportNew(normalized);
                return;
            }
            var existing = normalized;
            var guid = string.IsNullOrEmpty(existing) ? null : AssetPathToGUID(existing);
            if (string.IsNullOrEmpty(guid)) return;
            if (Editing) s_PendingTransformFlush = true;
            else Transform.FlushAllPendingDirty();
            bool force = (options & ImportAssetOptions.ForceUpdate) != 0;
            bool changed = ProjectImports.ChangedSinceSeen(existing);
            // What an import imports is the session's import, not the next start's.
            if (!changed && VisualEffectImports.Reimport(existing))
            {
                ProjectImports.Wrote(existing);
                SessionImports.Imported(existing);
                return;
            }
            // A V2 sprite atlas is imported by SpriteAtlasImporter; a forced import
            // flushes any dirty cached importer to `.meta`, evicts the cached importer,
            // and reloads a fresh clean SpriteAtlas from its source and `.meta` (matches
            // the Unity 6000.0.71f1 Editor, tests/projects/spriteatlaseditor v2include and
            // v2importerplatformset).
            if (force && !IsValidFolder(existing) && existing.EndsWith(".spriteatlasv2", StringComparison.OrdinalIgnoreCase))
            {
                if (AssetImporter.TryGetCached(existing) is UnityEditor.U2D.SpriteAtlasImporter cached && EditorUtility.IsDirty(cached))
                    ImporterMeta.Write(cached);
                UnityEditor.U2D.SpriteAtlasImporter.ReimportAsset(existing, guid);
                InvalidateDependencyHash(guid, existing);
                ProjectImports.Wrote(GUIDToAssetPath(guid));
                SessionImports.Imported(GUIDToAssetPath(guid));
                return;
            }
            // An asset whose file or .meta changed on disk is imported again, its loaded objects
            // kept (tests/projects/scenesave refresh-changes import); held back by StartAssetEditing
            // like the other imports (Scripting API 6000.0, AssetDatabase.StartAssetEditing: no
            // imports until StopAssetEditing).
            bool imports = !IsValidFolder(existing) && !CompilesScripts(existing);
            if (changed)
            {
                if (Editing) s_PendingReimports.Add(existing);
                // Not loaded yet: imported during the call, as an unchanged one (any asset when
                // forced, tests/projects/toolapis imported.during).
                else if (!IsValidFolder(existing) && !AssetDatabaseRuntime.IsLoaded(guid) && (force || (imports && !NativeFormat(existing)))) ImportNow(guid);
                else ReimportChanged(new[] { existing });
                return;
            }
            if (!imports || NativeFormat(existing))
            {
                // On 6000.0.71f1, importing a folder or native-format asset (.mat, .asset, .unity)
                // invokes OnPreprocessAsset and persists any importer edits to .meta
                // (tests/projects/assetpostprocessors2). Loaded prefabs still keep the
                // Stubs.Ignored notice below since they are not reimported in memory.
                bool isFolderOrNonPrefabNative = IsValidFolder(existing) || (NativeFormat(existing) && Kind(existing) != "prefab");
                bool ranPreprocess = false;
                if (Compat.AssetPostprocessorParityMeasured && !Editing
                    && (isFolderOrNonPrefabNative || (Kind(existing) == "prefab" && AssetDatabaseRuntime.IsLoaded(guid))))
                {
                    AssetPostprocessing.PreprocessOnImport(existing, guid);
                    ranPreprocess = isFolderOrNonPrefabNative;
                }
                // A forced import of one not loaded yet imports it now (tests/projects/toolapis
                // imported.during).
                if (force && !IsValidFolder(existing) && !AssetDatabaseRuntime.IsLoaded(guid))
                {
                    ImportNow(guid);
                    return;
                }
                if (!Editing) InvalidateDependencyHash(guid, existing);
                // Reimporting an unchanged .cs script reloads its MonoImporter .meta settings
                // and resets any transient EditorGUIUtility.SetIconForObject override
                // (tests/projects/objecticons pre.overrideAndReimport, importer.roundTrip).
                bool isScript = Compat.EditorWindowGuiMeasured && Kind(existing) == "script";
                if (force && isScript)
                {
                    if (Editing) s_PendingScriptReimports.Add(existing);
                    else ReimportScriptMetadata(existing, guid);
                }
                // Reported imported whether or not it changed (tests/projects/scenesave
                // session-imports plain-import, force-import).
                SessionImports.Imported(existing);
                if (force && !IsValidFolder(existing) && !isScript && !ranPreprocess)
                    Stubs.Ignored("AssetDatabase.ImportAsset", "a forced import of an unchanged native-format asset or script does not import it again");
                return;
            }
            if (Editing) s_PendingImportsAgain.Add(existing);
            else ImportAgain(existing);
        }

        /// <summary>Unchanged assets ImportAsset was asked for while StartAssetEditing held imports
        /// back: imported again at the last StopAssetEditing.</summary>
        static readonly List<string> s_PendingImportsAgain = new List<string>();
        static readonly List<string> s_PendingScriptReimports = new List<string>();

        internal static void ReimportScriptMetadata(string path, string guid)
        {
            MonoScript.ResetMetaIconCache(guid);
            if (AssetImporter.TryGetCached(path) is MonoImporter cachedMono)
                cachedMono.Reimported();
        }

        /// <summary>Whether an asset's loaded objects are the asset itself, read from its file (a
        /// YAML asset, a prefab, a scene), not made by an importer from it.</summary>
        static bool NativeFormat(string path) => Kind(path) is "yaml" or "prefab" or "scene";

        /// <summary>An unchanged asset that an importer makes objects of, imported again now: one not
        /// loaded yet is loaded (its import runs, tests/projects/importselfload plain.*); a loaded one
        /// reads its file again into its loaded objects, its preprocessors, importer and
        /// postprocessors run (<see cref="AssetDatabaseRuntime.ReimportInPlace"/>), unless they
        /// cannot take a new import (said once per kind, the asset kept as it is). Reported
        /// imported.</summary>
        static void ImportAgain(string path)
        {
            var guid = AssetPathToGUID(path);
            if (string.IsNullOrEmpty(guid)) return;
            string canonical = GUIDToAssetPath(guid);
            if (!string.IsNullOrEmpty(canonical)) path = canonical;
            InvalidateDependencyHash(guid, path);
            // Asked for by the asset's own import (its importer or postprocessors): not measured.
            if (AssetDatabaseRuntime.Importing(guid))
                Stubs.Ignored("AssetDatabase.ImportAsset from an asset's own import", $"does not import it again ({path})");
            else if (!AssetDatabaseRuntime.IsLoaded(guid))
            {
                ImportNow(guid);
                return;
            }
            else if (Compat.PackageExtractCompressMeasured && IsModelImporterAsset(path))
                ReimportModelFromDiskMeta(guid, path);
            else if (AssetDatabaseRuntime.LoadedRefusal(guid) is string why)
            {
                if (Compat.AssetPostprocessorParityMeasured && Kind(path) == "font")
                    AssetPostprocessing.PreprocessOnImport(path, guid);
                Stubs.Ignored("AssetDatabase.ImportAsset of " + (Kind(path) ?? "an") + " asset", $"does not import a loaded asset again ({path}: {why})");
            }
            else AssetDatabaseRuntime.ReimportInPlace(guid, changed: false);
            ProjectImports.Wrote(path);
            SessionImports.Imported(path);
        }

        /// <summary>Whether <paramref name="path"/> is a model asset imported by <see cref="ModelImporter"/>
        /// rather than overridden by a <see cref="ScriptedImporter"/>.</summary>
        internal static bool IsModelImporterAsset(string path)
        {
            if (Kind(path) != "model") return false;
            string guid = AssetPathToGUID(path);
            if (!string.IsNullOrEmpty(guid))
            {
                string canonical = GUIDToAssetPath(guid);
                if (!string.IsNullOrEmpty(canonical)) path = canonical;
            }
            if (Native.IsReady) return AssetImporter.GetAtPath(path) is ModelImporter;
            if (AssetImporter.TryGetCached(path) is AssetImporter cached) return cached is ModelImporter;
            return ImporterOf(path) == "ModelImporter";
        }

        /// <summary>Reimports a loaded <see cref="ModelImporter"/> asset from its <c>.meta</c> on
        /// disk (running preprocessors, native import, and postprocessors during the call) so edits
        /// written to <c>.meta</c> (such as <see cref="ExtractAsset"/>'s <c>externalObjects</c>
        /// remaps) take effect without leaking unsaved in-memory importer mutations.</summary>
        internal static void ReimportModelFromDiskMeta(string guid, string path)
        {
            string canonical = GUIDToAssetPath(guid);
            if (!string.IsNullOrEmpty(canonical)) path = canonical;
            string disk = FileOf(path);
            string metaFile = string.IsNullOrEmpty(disk) ? null : disk + ".meta";
            if (!string.IsNullOrEmpty(metaFile) && System.IO.File.Exists(metaFile) && Native.IsReady)
            {
                try
                {
                    var section = UnityYamlText.ParseTopLevel(System.IO.File.ReadAllText(metaFile)).Get("ModelImporter");
                    if (section != null && section.Kind == YKind.Map)
                    {
                        EditorSession.InvalidatePlayModeRamCache();
                        Native.Call("import-settings", "{\"guid\":" + System.Text.Json.JsonSerializer.Serialize(guid)
                            + ",\"importer\":\"ModelImporter\",\"settings\":" + MetaSettings.ToJson(section.ToNode()) + "}");
                    }
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound: {path} imports with its .meta's settings: {e.Message}");
                }
            }
            AssetPostprocessing.ForgetPreprocessed(path);
            AssetImporter.Evict(path);
            if (Compat.ImporterReimportMeasured && AssetDatabaseRuntime.IsLoaded(guid))
            {
                AssetDatabaseRuntime.ReimportModelInPlace(guid);
                return;
            }
            AssetDatabaseRuntime.Invalidate(guid);
            if (Native.IsReady)
                ImportUnloadedNow(guid);
        }

        /// <summary>An asset not loaded yet imported now, its preprocessors run again (they run
        /// before every import, Scripting API 6000.0 AssetPostprocessor.OnPreprocessTexture), its
        /// import's messages logged now, and reported imported.</summary>
        static void ImportNow(string guid)
        {
            string path = GUIDToAssetPath(guid);
            InvalidateMainTypeAndScriptForGuid(guid);
            InvalidateDependencyHash(guid, path);
            if (Compat.EditorWindowGuiMeasured && Kind(path) == "script")
                ReimportScriptMetadata(path, guid);
            ImportUnloadedNow(guid);
            ProjectImports.Wrote(path);
            SessionImports.Imported(path);
        }

        /// <summary>An asset not loaded imported now: its preprocessors run again and Unbound's import
        /// of it (a load) runs its importer and postprocessors.</summary>
        static void ImportUnloadedNow(string guid)
        {
            AssetDatabaseRuntime.ImportedInSession(guid);
            AssetPostprocessing.ForgetPreprocessed(GUIDToAssetPath(guid));
            ScriptedImporterArtifactCache.InvalidateForReimport(guid);
            VisualEffectCompiledCache.InvalidateForReimport(guid);
            AssetDatabaseRuntime.LoadFile(guid);
        }

        [Unbound.EditorFaithful("Unbound keeps no asset files open")]
        public static void ReleaseCachedFileHandles() { }

    }

    /// <summary>A script asset: its source text and the class it declares.</summary>
    [global::UnityEngine.@ExcludeFromPresetAttribute] public partial class MonoScript : TextAsset
    {
        internal string m_Guid;
        /// <summary>The script's file id in its file: a script file's own, or a built-in script's.</summary>
        internal long m_FileId = ScriptFileId;
        /// <summary>A plugin DLL's script: the class it stands for, which GetClass answers.</summary>
        Type m_PluginClass;
        internal bool m_FromPlugin;
        /// <summary>The fileID emitted when serializing a reference to this script in Unity YAML.</summary>
        internal long SerializedFileId => m_FromPlugin ? m_FileId : (m_FileId != 0 ? m_FileId : ScriptFileId);
        /// <summary>Transient custom icons for persistent scripts keyed by (guid, fileId), so
        /// held MonoScript references stay synchronized across MonoImporter reimports.</summary>
        static readonly Dictionary<(string Guid, long FileId), Texture2D> s_TransientIcons = new Dictionary<(string, long), Texture2D>();
        /// <summary>Lazily cached .cs.meta MonoImporter icon refs keyed by script GUID.</summary>
        static readonly Dictionary<string, ObjectRef> s_MetaIconRefs = new Dictionary<string, ObjectRef>(StringComparer.OrdinalIgnoreCase);
        Texture2D m_Icon;
        bool m_HasIconOverride;

        internal bool HoldsDomainType(System.Runtime.Loader.AssemblyLoadContext context) =>
            m_PluginClass != null && GameDomain.BelongsTo(m_PluginClass, context);

        internal static void ClearAllIconCaches()
        {
            s_TransientIcons.Clear();
            s_MetaIconRefs.Clear();
        }

        internal static void ResetMetaIconCache(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return;
            s_MetaIconRefs.Remove(guid);
            if (s_TransientIcons.Count == 0) return;
            List<(string, long)> remove = null;
            foreach (var key in s_TransientIcons.Keys)
            {
                if (string.Equals(key.Guid, guid, StringComparison.OrdinalIgnoreCase))
                    (remove ??= new List<(string, long)>()).Add(key);
            }
            if (remove != null)
                for (int i = 0; i < remove.Count; i++) s_TransientIcons.Remove(remove[i]);
        }

        static ObjectRef ReadMetaIconRef(string guid)
        {
            if (string.IsNullOrEmpty(guid) || !Native.IsReady) return default;
            List<YDocument> docs;
            try { docs = Native.LoadDocuments("meta:" + guid); }
            catch (InvalidOperationException) { return default; }
            if (docs.Count == 0 || docs[0].TypeName != "MonoImporter") return default;
            return docs[0].Body.Ref("icon");
        }

        internal Texture2D GetCustomIcon()
        {
            if (!string.IsNullOrEmpty(m_Guid))
            {
                if (s_TransientIcons.TryGetValue((m_Guid, m_FileId), out var transient))
                    return transient ? transient : null;
                if (m_FromPlugin) return null;
                if (!s_MetaIconRefs.TryGetValue(m_Guid, out var metaRef))
                    s_MetaIconRefs[m_Guid] = metaRef = ReadMetaIconRef(m_Guid);
                if (metaRef.IsNull) return null;
                var resolved = ImporterMetaRefs.ResolveStored(metaRef, typeof(Texture2D)) as Texture2D;
                return resolved ? resolved : null;
            }
            if (m_HasIconOverride)
                return m_Icon ? m_Icon : null;
            return null;
        }

        internal void SetCustomIcon(Texture2D icon)
        {
            var live = icon ? icon : null;
            if (!string.IsNullOrEmpty(m_Guid))
            {
                s_TransientIcons[(m_Guid, m_FileId)] = live;
                return;
            }
            m_HasIconOverride = true;
            m_Icon = live;
        }

        internal const long ScriptFileId = 11500000;

        public MonoScript() { }

        internal MonoScript(byte[] bytes, string name, string guid) : base(bytes, name)
        {
            m_Guid = guid;
        }

        internal MonoScript(string file, string name, long size, string guid) : base(file, name, size)
        {
            m_Guid = guid;
        }

        /// <summary>The script of a class a plugin DLL declares, named after the class.</summary>
        internal static MonoScript ForPluginClass(Type type, string guid, long fileId)
        {
            using (ObjectRegistry.AsAssets())
                return new MonoScript(Array.Empty<byte>(), type.Name, guid)
                {
                    m_FileId = fileId,
                    m_FromPlugin = true,
                    // A nested class's script has no class (matches the Unity 6000.0.71f1 Editor,
                    // tests/projects/defaultasset dllScripts.objects).
                    m_PluginClass = type.IsNested ? null : type,
                    IsPersistentAsset = true,
                };
        }

        public Type GetClass() => m_FromPlugin ? m_PluginClass : m_Guid != null ? GameDomain.ResolveScript(m_Guid, m_FileId) : null;

        public static MonoScript FromMonoBehaviour(MonoBehaviour behaviour) => FromType(behaviour?.GetType());

        public static MonoScript FromScriptableObject(ScriptableObject scriptableObject) => FromType(scriptableObject?.GetType());

        internal static MonoScript FromType(Type type)
        {
            if (GameDomain.TryGetPluginScriptLocation(type, out var pluginGuid, out var fileId))
                return AssetDatabaseRuntime.Load(pluginGuid, fileId, typeof(MonoScript)) as MonoScript;
            var guid = type != null ? GameDomain.GuidOfScript(type) : null;
            return guid == null ? null : AssetDatabaseRuntime.LoadMain(guid, typeof(MonoScript)) as MonoScript;
        }
    }

    [global::System.Serializable]
    public partial struct GUID : IEquatable<GUID>, IComparable, IComparable<GUID>
    {
        uint m_Value0, m_Value1, m_Value2, m_Value3;

        internal GUID(uint v0, uint v1, uint v2, uint v3)
        {
            m_Value0 = v0;
            m_Value1 = v1;
            m_Value2 = v2;
            m_Value3 = v3;
        }

        internal Unbound.Runtime.AssetGuid ToAssetGuid() => new Unbound.Runtime.AssetGuid(m_Value0, m_Value1, m_Value2, m_Value3);
        internal static GUID FromAssetGuid(Unbound.Runtime.AssetGuid g) => new GUID(g.m_Value0, g.m_Value1, g.m_Value2, g.m_Value3);

        public GUID(string hexRepresentation)
        {
            m_Value0 = 0;
            m_Value1 = 0;
            m_Value2 = 0;
            m_Value3 = 0;
            TryParse(hexRepresentation, out this);
        }

        public bool Empty() => m_Value0 == 0 && m_Value1 == 0 && m_Value2 == 0 && m_Value3 == 0;

        public bool IsEmpty() => Empty();

        public override string ToString()
        {
            Span<char> chars = stackalloc char[32];
            WriteWord(chars, 0, m_Value0);
            WriteWord(chars, 8, m_Value1);
            WriteWord(chars, 16, m_Value2);
            WriteWord(chars, 24, m_Value3);
            return new string(chars);
        }

        public override bool Equals(object obj) => obj is GUID other && Equals(other);

        public bool Equals(GUID obj) => this == obj;

        public override int GetHashCode()
        {
            unchecked
            {
                int hashCode = (int)m_Value0;
                hashCode = (hashCode * 397) ^ (int)m_Value1;
                hashCode = (hashCode * 397) ^ (int)m_Value2;
                hashCode = (hashCode * 397) ^ (int)m_Value3;
                return hashCode;
            }
        }

        public int CompareTo(object obj)
        {
            if (obj == null) return 1;
            return CompareTo((GUID)obj);
        }

        public int CompareTo(GUID rhs)
        {
            if (this < rhs) return -1;
            if (this > rhs) return 1;
            return 0;
        }

        public static bool operator ==(GUID x, GUID y) =>
            x.m_Value0 == y.m_Value0 && x.m_Value1 == y.m_Value1 && x.m_Value2 == y.m_Value2 && x.m_Value3 == y.m_Value3;

        public static bool operator !=(GUID x, GUID y) => !(x == y);

        public static bool operator <(GUID x, GUID y)
        {
            if (x.m_Value0 != y.m_Value0) return x.m_Value0 < y.m_Value0;
            if (x.m_Value1 != y.m_Value1) return x.m_Value1 < y.m_Value1;
            if (x.m_Value2 != y.m_Value2) return x.m_Value2 < y.m_Value2;
            return x.m_Value3 < y.m_Value3;
        }

        public static bool operator >(GUID x, GUID y) => !(x < y) && x != y;

        [Obsolete("Use TryParse instead")]
        public bool ParseExact(string hex) => TryParse(hex, out this);

        public static bool TryParse(string hex, out GUID result) =>
            TryParseWords(hex, out result) && !result.Empty();

        /// <summary>Parses 32 hex digits into Unity's 4-uint word layout, accepting the all-zero GUID.</summary>
        internal static bool TryParseWords(string hex, out GUID result)
        {
            result = default;
            if (hex == null || hex.Length != 32) return false;
            if (!TryReadWord(hex, 0, out uint v0) || !TryReadWord(hex, 8, out uint v1)
                || !TryReadWord(hex, 16, out uint v2) || !TryReadWord(hex, 24, out uint v3))
                return false;
            result = new GUID(v0, v1, v2, v3);
            return true;
        }

        public static GUID Generate() => new GUID(Guid.NewGuid().ToString("N"));

        /// <summary>Packs a 64-bit integer into a GUID as Unity 6000.0.71f1 does (low/high 32-bit
        /// words in m_Value0/m_Value1 and 0x80 in m_Value2; tests/projects/editortoolsapi).</summary>
        internal static GUID CreateGUIDFromSInt64(long value) =>
            new GUID((uint)value, (uint)((ulong)value >> 32), 0x80u, 0u);

        static bool TryReadWord(string hex, int offset, out uint word)
        {
            uint v = 0;
            for (int i = 0; i < 8; i++)
            {
                int nibble = HexNibble(hex[offset + i]);
                if (nibble < 0)
                {
                    word = 0;
                    return false;
                }
                v |= (uint)nibble << (i * 4);
            }
            word = v;
            return true;
        }

        static void WriteWord(Span<char> dst, int offset, uint word)
        {
            const string Hex = "0123456789abcdef";
            for (int i = 0; i < 8; i++)
                dst[offset + i] = Hex[(int)((word >> (i * 4)) & 0xFu)];
        }

        static int HexNibble(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }
    }

    public enum LineEndingsMode
    {
        OSNative = 0,
        Unix = 1,
        Windows = 2,
    }

    public sealed partial class EditorSettings : Object
    {
        /// <summary>The root namespace of new scripts: the file's, saved there as the Editor saves
        /// settings (SettingsAssets.Edit; tests/projects/projectwrites 12.editorsettings).</summary>
        public static string projectGenerationRootNamespace
        {
            get => SettingsAssets.Value("EditorSettings", "m_ProjectGenerationRootNamespace");
            set => SettingsAssets.Edit("EditorSettings", body => body.Set("m_ProjectGenerationRootNamespace", YText.Scalar(UnityYamlWriter.Scalar(value ?? ""))), keptFromPlayMode: Compat.SettingsPersistenceMeasured);
        }

        public enum NamingScheme
        {
            SpaceParenthesis = 0,
            Dot = 1,
            Underscore = 2,
        }

        /// <summary>Whether a bake stitches the shadowmask's seams (EditorSettings.asset
        /// m_ShadowmaskStitching, saved there as the Editor saves settings). A project without the
        /// key: on (not measured).</summary>
        public static bool shadowmaskStitching
        {
            get => SettingsAssets.Value("EditorSettings", "m_ShadowmaskStitching").Trim() != "0";
            set => SettingsAssets.Edit("EditorSettings", body => body.Set("m_ShadowmaskStitching", YText.Scalar(value ? "1" : "0")), keptFromPlayMode: Compat.SettingsPersistenceMeasured);
        }

        /// <summary>The project's naming scheme for duplicated GameObjects (EditorSettings.asset
        /// m_GameObjectNamingScheme; SpaceParenthesis without one), saved there as the Editor saves
        /// settings.</summary>
        public static NamingScheme gameObjectNamingScheme
        {
            get => int.TryParse(SettingsAssets.Value("EditorSettings", "m_GameObjectNamingScheme"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? (NamingScheme)value : NamingScheme.SpaceParenthesis;
            set => SettingsAssets.Edit("EditorSettings", body => body.Set("m_GameObjectNamingScheme", YText.Scalar(((int)value).ToString(CultureInfo.InvariantCulture))), keptFromPlayMode: Compat.SettingsPersistenceMeasured);
        }

        /// <summary>The digits of the number (EditorSettings.asset m_GameObjectNamingDigits; 1
        /// without one).</summary>
        public static int gameObjectNamingDigits
        {
            get => int.TryParse(SettingsAssets.Value("EditorSettings", "m_GameObjectNamingDigits"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value : 1;
            set => SettingsAssets.Edit("EditorSettings", body => body.Set("m_GameObjectNamingDigits", YText.Scalar(value.ToString(CultureInfo.InvariantCulture))), keptFromPlayMode: Compat.SettingsPersistenceMeasured);
        }

        /// <summary>The line endings of new scripts and text assets (EditorSettings.asset
        /// m_LineEndingsForNewScripts, saved there as the Editor saves settings). A project without
        /// the key gets OSNative: not measured (new projects write 1, Unix).</summary>
        public static LineEndingsMode lineEndingsForNewScripts
        {
            get => int.TryParse(SettingsAssets.Value("EditorSettings", "m_LineEndingsForNewScripts"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? (LineEndingsMode)value : LineEndingsMode.OSNative;
            set => SettingsAssets.Edit("EditorSettings", body => body.Set("m_LineEndingsForNewScripts", YText.Scalar(((int)value).ToString(CultureInfo.InvariantCulture))), keptFromPlayMode: Compat.SettingsPersistenceMeasured);
        }

        static volatile bool s_Loaded;
        static readonly object s_LoadLock = new object();
        static bool s_EnterPlayModeOptionsEnabled;
        static EnterPlayModeOptions s_EnterPlayModeOptions;
        static int s_SpritePackerMode;
        static bool s_InspectorUseIMGUIDefaultInspector;
        // The Editor's default for a project whose asset does not set it (new projects write 1;
        // a project without the key is not measured).
        const bool ForceAssetUnloadAndGCOnSceneLoadDefault = true;
        static bool s_ForceAssetUnloadAndGCOnSceneLoad = ForceAssetUnloadAndGCOnSceneLoadDefault;

        /// <summary>The project's ProjectSettings/EditorSettings.asset (class 159), read once (from any
        /// thread, the flag published after the values); a project without one, or with one that
        /// cannot be read, keeps the defaults (Enter Play Mode Options off and None, the forced unload
        /// on), as the host's reader of the file does.</summary>
        static void Load()
        {
            if (s_Loaded) return;
            string failure = null;
            lock (s_LoadLock)
            {
                if (s_Loaded) return;
                try
                {
                    string projectPath = ProjectInfo.ProjectPath;
                    string path = string.IsNullOrEmpty(projectPath)
                        ? null
                        : System.IO.Path.Combine(projectPath, "ProjectSettings", "EditorSettings.asset");
                    if (path != null && System.IO.File.Exists(path))
                    {
                        if (Unbound.Runtime.Native.IsReady)
                        {
                            foreach (var doc in Unbound.Runtime.Native.LoadDocuments(path))
                            {
                                if (doc.ClassId != EditorSettingsClassId) continue;
                                ApplyCachedFields(doc.Body);
                            }
                        }
                        else
                        {
                            var text = System.IO.File.ReadAllText(path);
                            if (text.StartsWith("%YAML", StringComparison.Ordinal))
                                foreach (var doc in UnityYamlText.Parse(text))
                                    if (doc.ClassId == EditorSettingsClassId && doc.Body != null)
                                        ApplyCachedFields(doc.Body.ToNode());
                        }
                    }
                }
                catch (Exception e)
                {
                    ResetCachedFields();
                    failure = e.Message;
                }
                finally { s_Loaded = true; }
            }
            // Logged once loaded: a log listener reading these settings does not come back here.
            if (failure != null)
                Debug.LogWarning("Unbound: ProjectSettings/EditorSettings.asset cannot be read (" + failure + "): its settings keep their defaults");
        }

        static void ApplyCachedFields(YNode body)
        {
            s_EnterPlayModeOptionsEnabled = body.Bool("m_EnterPlayModeOptionsEnabled");
            s_EnterPlayModeOptions = (EnterPlayModeOptions)body.Int("m_EnterPlayModeOptions", 0);
            s_SpritePackerMode = body.Int("m_SpritePackerMode", 0);
            s_InspectorUseIMGUIDefaultInspector = body.Bool("m_InspectorUseIMGUIDefaultInspector");
            s_ForceAssetUnloadAndGCOnSceneLoad = body.Bool("m_ForceAssetUnloadAndGCOnSceneLoad", ForceAssetUnloadAndGCOnSceneLoadDefault);
            Native.SetAsyncShaderCompilation(body.Bool("m_AsyncShaderCompilation", true));
        }

        static void ResetCachedFields()
        {
            s_EnterPlayModeOptionsEnabled = false;
            s_EnterPlayModeOptions = EnterPlayModeOptions.None;
            s_SpritePackerMode = 0;
            s_InspectorUseIMGUIDefaultInspector = false;
            s_ForceAssetUnloadAndGCOnSceneLoad = ForceAssetUnloadAndGCOnSceneLoadDefault;
            Native.SetAsyncShaderCompilation(true);
        }

        /// <summary>Keeps cached fields synchronized when a <see cref="SerializedObject"/> applies
        /// changes to EditorSettings.asset.</summary>
        internal static void ApplyCachedSettings(YNode body)
        {
            if (body == null) return;
            Load();
            lock (s_LoadLock)
            {
                s_SpritePackerMode = body.Int("m_SpritePackerMode", s_SpritePackerMode);
                if (Compat.SettingsPersistenceMeasured)
                {
                    s_EnterPlayModeOptionsEnabled = body.Bool("m_EnterPlayModeOptionsEnabled", s_EnterPlayModeOptionsEnabled);
                    s_EnterPlayModeOptions = (EnterPlayModeOptions)body.Int("m_EnterPlayModeOptions", (int)s_EnterPlayModeOptions);
                    s_InspectorUseIMGUIDefaultInspector = body.Bool("m_InspectorUseIMGUIDefaultInspector", s_InspectorUseIMGUIDefaultInspector);
                    s_ForceAssetUnloadAndGCOnSceneLoad = body.Bool("m_ForceAssetUnloadAndGCOnSceneLoad", s_ForceAssetUnloadAndGCOnSceneLoad);
                }
                Native.SetAsyncShaderCompilation(body.Bool("m_AsyncShaderCompilation", true));
            }
        }

        internal static void ResetCachedSettings()
        {
            lock (s_LoadLock)
            {
                ResetCachedFields();
                s_Loaded = false;
            }
        }

        internal const int SpritePackerModeDisabled = 0;
        internal const int SpritePackerModeBuildTimeOnly = 1;
        internal const int SpritePackerModeAlwaysOn = 2;
        internal const int SpritePackerModeBuildTimeOnlyAtlas = 3;
        internal const int SpritePackerModeAlwaysOnAtlas = 4;
        internal const int SpritePackerModeSpriteAtlasV2 = 5;
        internal const int SpritePackerModeSpriteAtlasV2Build = 6;

        /// <summary>The project's configured Sprite Packer mode (`m_SpritePackerMode`, Disabled when unset).</summary>
        internal static int SpritePackerModeValue
        {
            get { Load(); return s_SpritePackerMode; }
            set
            {
                Load();
                s_SpritePackerMode = value;
                if (SettingsAssets.ReadBody("EditorSettings") != null)
                    SettingsAssets.Edit("EditorSettings", body => body.Set("m_SpritePackerMode", YText.Scalar(value.ToString(CultureInfo.InvariantCulture))), keptFromPlayMode: Compat.SettingsPersistenceMeasured);
            }
        }

        /// <summary>Whether the project's Sprite Packer mode packs atlases for Play mode
        /// (`AlwaysOnAtlas` or `SpriteAtlasV2`).</summary>
        internal static bool IsPlayModeAtlasPackingActive
        {
            get
            {
                int mode = SpritePackerModeValue;
                return mode == SpritePackerModeAlwaysOnAtlas || mode == SpritePackerModeSpriteAtlasV2;
            }
        }

        /// <summary>The options Play mode is entered with: the project's when enabled, else None.</summary>
        internal static EnterPlayModeOptions ActiveEnterPlayModeOptions =>
            enterPlayModeOptionsEnabled ? enterPlayModeOptions : EnterPlayModeOptions.None;

        const int EditorSettingsClassId = 159;

        /// <summary>Whether generic inspectors draw with IMGUI instead of UI Toolkit: the project's
        /// m_InspectorUseIMGUIDefaultInspector, off when unset.</summary>
        internal static bool inspectorUseIMGUIDefaultInspector
        {
            get { Load(); return s_InspectorUseIMGUIDefaultInspector; }
            set
            {
                Load();
                s_InspectorUseIMGUIDefaultInspector = value;
                if (!Compat.SettingsPersistenceMeasured)
                {
                    Stubs.Ignored("UnityEditor.EditorSettings.m_InspectorUseIMGUIDefaultInspector", "keeps the value for the session on unmeasured Unity release families");
                    return;
                }
                if (SettingsAssets.ReadBody("EditorSettings") == null)
                    Stubs.Ignored("UnityEditor.EditorSettings.m_InspectorUseIMGUIDefaultInspector", "the project has no readable EditorSettings.asset");
                else
                    SettingsAssets.Edit("EditorSettings", body => body.Set("m_InspectorUseIMGUIDefaultInspector", YText.Scalar(value ? "1" : "0")), keptFromPlayMode: true);
            }
        }

        /// <summary>In Unity 6000.0, enterPlayModeOptionsEnabled reflects whether
        /// <see cref="enterPlayModeOptions"/> is non-None: setting false clears options to None and
        /// setting true from None enables DisableDomainReload | DisableSceneReload (measured on
        /// Unity 6000.0.71f1, tests/projects/scenesave settings-persistence es.init/epmOff/epmOn/soOff/epmOnFrom1).</summary>
        public static bool enterPlayModeOptionsEnabled
        {
            get
            {
                Load();
                return Compat.SettingsPersistenceMeasured ? s_EnterPlayModeOptions != EnterPlayModeOptions.None : s_EnterPlayModeOptionsEnabled;
            }
            set
            {
                Load();
                if (!Compat.SettingsPersistenceMeasured)
                {
                    Stubs.Ignored("UnityEditor.EditorSettings.enterPlayModeOptionsEnabled", "keeps the value for the session on unmeasured Unity release families");
                    s_EnterPlayModeOptionsEnabled = value;
                    return;
                }
                if (!value)
                {
                    if (s_EnterPlayModeOptions != EnterPlayModeOptions.None)
                        enterPlayModeOptions = EnterPlayModeOptions.None;
                }
                else if (s_EnterPlayModeOptions == EnterPlayModeOptions.None)
                {
                    enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload | EnterPlayModeOptions.DisableSceneReload;
                }
            }
        }

        public static EnterPlayModeOptions enterPlayModeOptions
        {
            get { Load(); return s_EnterPlayModeOptions; }
            set
            {
                Load();
                s_EnterPlayModeOptions = value;
                if (!Compat.SettingsPersistenceMeasured)
                {
                    Stubs.Ignored("UnityEditor.EditorSettings.m_EnterPlayModeOptions", "keeps the value for the session on unmeasured Unity release families");
                    return;
                }
                if (SettingsAssets.ReadBody("EditorSettings") == null)
                    Stubs.Ignored("UnityEditor.EditorSettings.m_EnterPlayModeOptions", "the project has no readable EditorSettings.asset");
                else
                    SettingsAssets.Edit("EditorSettings", body => body.Set("m_EnterPlayModeOptions", YText.Scalar(((int)value).ToString(CultureInfo.InvariantCulture))), keptFromPlayMode: true);
            }
        }

        /// <summary>Whether a Single scene load in the Editor is followed by an unused-asset unload
        /// and a managed heap collection (Scripting API 6000.0); the project's
        /// m_ForceAssetUnloadAndGCOnSceneLoad, on when unset.</summary>
        public static bool forceAssetUnloadAndGCOnSceneLoad
        {
            get { Load(); return s_ForceAssetUnloadAndGCOnSceneLoad; }
            set
            {
                Load();
                s_ForceAssetUnloadAndGCOnSceneLoad = value;
                if (!Compat.SettingsPersistenceMeasured)
                {
                    Stubs.Ignored("UnityEditor.EditorSettings.m_ForceAssetUnloadAndGCOnSceneLoad", "keeps the value for the session on unmeasured Unity release families");
                    return;
                }
                if (SettingsAssets.ReadBody("EditorSettings") == null)
                    Stubs.Ignored("UnityEditor.EditorSettings.m_ForceAssetUnloadAndGCOnSceneLoad", "the project has no readable EditorSettings.asset");
                else
                    SettingsAssets.Edit("EditorSettings", body => body.Set("m_ForceAssetUnloadAndGCOnSceneLoad", YText.Scalar(value ? "1" : "0")), keptFromPlayMode: true);
            }
        }
    }

    [Flags]
    public enum EnterPlayModeOptions
    {
        None = 0,
        DisableDomainReload = 1,
        DisableSceneReload = 2,
        [global::System.@ObsoleteAttribute("Option has no effect and is deprecated.")] DisableSceneBackupUnlessDirty = 4,
    }
}
