using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Unbound.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>
    /// The AssetDatabase calls that change the project's files, as the Editor makes them (matches
    /// the Unity 6000.0.71f1 Editor in Edit and Play mode, tests/projects/projectwrites): a new
    /// file or folder gets its <c>.meta</c> when it is imported (Refresh, ImportAsset, a new
    /// folder; the importer's defaults, written by the engine's asset database), labels are
    /// written into the <c>.meta</c> at once, and copies, moves, renames and deletions take the
    /// <c>.meta</c> along. Between StartAssetEditing and StopAssetEditing imports wait for the
    /// last StopAssetEditing; files an API writes itself are written at once.
    /// </summary>
    public sealed partial class AssetDatabase
    {
        static int s_Editing;
        static readonly List<string> s_PendingImports = new List<string>();
        static bool s_PendingRefresh;

        /// <summary>Assets deleted in this session: the default AssetPathToGUID options and
        /// GUIDToAssetPath still answer for them (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/projectwrites 06.delete).</summary>
        static readonly Dictionary<string, string> s_DeletedGuidByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, string> s_DeletedPathByGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        internal sealed class ImportRequest
        {
            public string Path { get; set; }
            public long? Main { get; set; }
            /// <summary>A bake's image, whose importer the bake sets next: a Default texture's
            /// section in a 2D project too (unmeasured there).</summary>
            public bool Baked { get; set; }
        }

        sealed class Imported
        {
            public string Path { get; set; }
            public string Guid { get; set; }
            public string Kind { get; set; }
            /// <summary>The importer the Editor gives the asset.</summary>
            public string Importer { get; set; }
            public string[] Labels { get; set; }
            /// <summary>The AssetBundle name and variant its .meta gives it, in lower case.</summary>
            public string Bundle { get; set; }
            public string Variant { get; set; }
            /// <summary>Why the path was not imported (no .meta is written for it).</summary>
            public string Error { get; set; }
            /// <summary>The GUID of an asset a refresh found gone.</summary>
            public string Removed { get; set; }
            /// <summary>The GUID the asset's .meta had, which another asset holds (it got a new one).</summary>
            public Conflict Conflict { get; set; }
            /// <summary>Its new .meta names a project's ScriptedImporter, whose fields are written
            /// here (<see cref="Unbound.Runtime.ScriptedImports.WriteOwnSection"/>).</summary>
            public bool OwnSection { get; set; }
            /// <summary>The asset's .meta was just created by this import (preprocessors see
            /// <see cref="AssetImporter.importSettingsMissing"/> true).</summary>
            public bool NewMeta { get; set; }
        }

        sealed class Conflict
        {
            public string Guid { get; set; }
            public string Owner { get; set; }
        }

        /// <summary>What the Editor says when a .meta repeats another asset's GUID
        /// (tests/projects/projectwrites 07.batch.logs, which keeps the first line; the whole
        /// message as the reference runs' Editor log has it).</summary>
        static void SayConflict(string path, Imported asset)
        {
            if (asset?.Conflict == null) return;
            Debug.LogWarning($"GUID [{asset.Conflict.Guid}] for asset '{path}' conflicts with:\n  '{asset.Conflict.Owner}' (current owner)\nAssigning a new guid.");
        }

        sealed class ImportResult
        {
            public Imported[] Assets { get; set; }
        }

        /// <summary>The engine's asset database brought up to date for these paths (a missing
        /// <c>.meta</c> written, a gone asset dropped), and the listing with it; each path's GUID,
        /// "" for a gone one or one that was not imported (said in a warning: its importer is not
        /// measured, it is hidden, ...).</summary>
        internal static string[] Import(IEnumerable<ImportRequest> requests) => Import(requests, out _);

        static string[] Import(IEnumerable<ImportRequest> requests, out HashSet<string> newMetas)
        {
            newMetas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = requests.ToList();
            if (list.Count == 0) return Array.Empty<string>();
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i].Path;
                if (p == null || !p.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                {
                    AssetDatabaseRuntime.BumpPrefabAssetRevision();
                    break;
                }
            }
            // The project's scripts hear of each .meta file about to be written for a new asset
            // (tests/projects/projectwindowutil create.*). The .meta files a refresh writes are not
            // reported yet: the engine writes them without listing the new paths first.
            foreach (var request in list)
                if (!AssetPaths.Hidden(request.Path) && Exists(request.Path) && !File.Exists(FileOf(request.Path) + ".meta"))
                    AssetModificationProcessorInternal.OnWillCreateAsset(request.Path + ".meta");
            var assets = Native.IsReady
                ? (JsonSerializer.Deserialize<ImportResult>(Native.Call("asset-import", JsonSerializer.Serialize(new { paths = list }, s_Json)), s_Json)?.Assets ?? Array.Empty<Imported>())
                : ImportOffline(list);
            var guids = new string[list.Count];
            // A large batch is listed again from the engine when next asked (cheaper than each edit).
            bool relist = list.Count <= RelistLimit;
            for (int i = 0; i < list.Count; i++)
            {
                var asset = i < assets.Length ? assets[i] : null;
                if (asset != null) asset.Path ??= list[i].Path;
                guids[i] = asset?.Guid ?? "";
                AssetDatabaseRuntime.ImportedInSession(guids[i]);
                if (!string.IsNullOrEmpty(asset?.Error))
                {
                    Debug.LogWarning("Unbound: " + asset.Error);
                    continue;
                }
                SayConflict(list[i].Path, asset);
                AssetDatabaseRuntime.InvalidateInfo(guids[i], list[i].Path);
                if (!string.IsNullOrEmpty(asset?.Removed)) AssetDatabaseRuntime.InvalidateInfo(asset.Removed, list[i].Path);
                TextureImporter.InvalidateSourceCache(guids[i]);
                if (!string.IsNullOrEmpty(asset?.Removed)) TextureImporter.InvalidateSourceCache(asset.Removed);
                InvalidateMainTypeAndScriptForGuid(guids[i]);
                if (!string.IsNullOrEmpty(asset?.Removed)) InvalidateMainTypeAndScriptForGuid(asset.Removed);
                if (relist) Relist(list[i].Path, asset);
                if (!string.IsNullOrEmpty(guids[i])) SessionImports.Imported(list[i].Path);
                if (asset?.NewMeta == true && !list[i].Baked) newMetas.Add(list[i].Path);
            }
            if (!relist) Invalidate();
            else if (list.Count > 0) AssetDatabaseRuntime.InvalidateMissingInfo();
            if (list.Count > 0)
            {
                UnityEditor.Presets.Preset.ResetDefaultsCache();
                UnityEngine.U2D.SpriteAtlasPacking.InvalidateIndex();
            }
            WriteOwnSections(assets);
            return guids;
        }

        static Imported[] ImportOffline(List<ImportRequest> requests)
        {
            _ = Entries;
            var results = new Imported[requests.Count];
            var batchTaken = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < requests.Count; i++)
            {
                var req = requests[i];
                string path = req.Path ?? "";
                string full = FileOf(path);
                if (string.IsNullOrEmpty(full))
                {
                    results[i] = new Imported { Path = path, Guid = "" };
                    continue;
                }
                string metaPath = full + ".meta";
                bool isDir = Directory.Exists(full);
                bool isFile = !isDir && File.Exists(full);
                if (!isDir && !isFile)
                {
                    string removedGuid = "";
                    if (s_ByPath != null && s_ByPath.TryGetValue(path, out var prev))
                        removedGuid = prev.Guid ?? "";
                    else if (File.Exists(metaPath))
                        removedGuid = ReadGuidFromMetaFile(metaPath) ?? "";
                    try { if (File.Exists(metaPath)) File.Delete(metaPath); } catch { }
                    results[i] = new Imported
                    {
                        Path = path,
                        Guid = "",
                        Removed = removedGuid,
                    };
                    continue;
                }

                bool newMeta = false;
                string guid = File.Exists(metaPath) ? ReadGuidFromMetaFile(metaPath) : null;
                if (string.IsNullOrEmpty(guid))
                {
                    if (s_DeletedGuidByPath.TryGetValue(path, out var deletedGuid)
                        && !string.IsNullOrEmpty(deletedGuid)
                        && (!batchTaken.TryGetValue(deletedGuid, out var batchOwner)
                            || string.Equals(batchOwner, path, StringComparison.OrdinalIgnoreCase))
                        && (s_ByGuid == null || !s_ByGuid.TryGetValue(deletedGuid, out var owner)
                            || string.Equals(owner.Path, path, StringComparison.OrdinalIgnoreCase)))
                    {
                        guid = deletedGuid;
                    }
                    else
                    {
                        guid = Guid.NewGuid().ToString("N");
                    }
                    newMeta = true;
                    try
                    {
                        string ext = isDir ? "" : Path.GetExtension(full).ToLowerInvariant();
                        long mainId = req.Main ?? 0;
                        string metaBody = isDir
                            ? $"fileFormatVersion: 2\nguid: {guid}\nfolderAsset: yes\nDefaultImporter:\n  externalObjects: {{}}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n"
                            : (ext == ".asset" || ext == ".mat" || ext == ".prefab" || ext == ".anim" || ext == ".controller")
                                ? $"fileFormatVersion: 2\nguid: {guid}\nNativeFormatImporter:\n  externalObjects: {{}}\n  mainObjectFileID: {mainId}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n"
                                : $"fileFormatVersion: 2\nguid: {guid}\nDefaultImporter:\n  externalObjects: {{}}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n";
                        File.WriteAllText(metaPath, metaBody);
                    }
                    catch { }
                }
                if (!string.IsNullOrEmpty(guid))
                    batchTaken[guid] = path;

                string kind = isDir ? "folder" : Path.GetExtension(full).ToLowerInvariant() switch
                {
                    ".cs" => "script",
                    ".unity" => "scene",
                    ".prefab" => "prefab",
                    ".mat" => "material",
                    ".asset" => "yaml",
                    ".png" or ".jpg" or ".jpeg" or ".tga" or ".psd" or ".exr" => "texture",
                    ".fbx" or ".obj" => "model",
                    ".wav" or ".mp3" or ".ogg" => "audio",
                    ".shader" => "shader",
                    ".txt" or ".json" or ".bytes" or ".xml" => "text",
                    _ => "other",
                };

                var (_, labels) = File.Exists(metaPath) ? ReadMetaSummary(metaPath) : (null, Array.Empty<string>());

                results[i] = new Imported
                {
                    Path = path,
                    Guid = guid,
                    Kind = kind,
                    Importer = "",
                    Labels = labels ?? Array.Empty<string>(),
                    Bundle = "",
                    Variant = "",
                    NewMeta = newMeta,
                };
            }
            return results;
        }

        /// <summary>The most paths whose listing entries are edited in place; more are listed again
        /// from the engine when next asked.</summary>
        const int RelistLimit = 64;

        /// <summary>The listing's entry for a path as an import left it.</summary>
        static void Relist(string path, Imported asset)
        {
            UnityEditor.Presets.Preset.ResetDefaultsCache();
            InvalidateDependencyHash(asset?.Guid, path);
            InvalidateMainTypeAndScriptForGuid(asset?.Guid);
            if (s_Entries == null) return;  // listed from the engine when first asked
            Entry replaced = null;
            if (s_ByPath.TryGetValue(path, out var old))
            {
                replaced = old;
                InvalidateDependencyHash(old.Guid, old.Path);
                InvalidateMainTypeAndScriptForGuid(old.Guid);
                InvalidateUnicodeIconPath(old.Path);
                s_Entries.Remove(old);
                s_ByPath.Remove(path);
                if (s_ByGuid.TryGetValue(old.Guid, out var same) && same == old) s_ByGuid.Remove(old.Guid);
                BumpPathTableVersion();
            }
            if (asset == null || string.IsNullOrEmpty(asset.Guid)) return;
            if (s_ByGuid.TryGetValue(asset.Guid, out var moved))
            {
                InvalidateDependencyHash(moved.Guid, moved.Path);
                InvalidateUnicodeIconPath(moved.Path);
                s_Entries.Remove(moved);
                s_ByPath.Remove(moved.Path);
            }
            var entry = new Entry
            {
                Guid = asset.Guid, Path = path, Kind = asset.Kind, Importer = asset.Importer, Labels = asset.Labels ?? Array.Empty<string>(),
                Bundle = asset.Bundle ?? "", Variant = asset.Variant ?? "",
            };
            InvalidateUnicodeIconPath(path);
            s_Entries.Add(entry);
            s_ByPath[path] = entry;
            s_ByGuid[asset.Guid] = entry;
            BumpPathTableVersion();
            BundleListed(entry, replaced);
        }

        /// <summary>Writes a file a bake makes at <paramref name="path"/> (one there is replaced,
        /// its .meta and GUID kept) and imports it; its GUID ("" where the path is not the
        /// project's own).</summary>
        internal static string WriteBakedFile(string path, byte[] bytes, long? main = null)
        {
            if (!Editable(path))
            {
                Refused("Lightmapping.Bake", path);
                return "";
            }
            File.WriteAllBytes(FileOf(path), bytes);
            ProjectImports.Wrote(path);
            // (A bake's files are not reported to OnPostprocessAllAssets: not measured.)
            using (SessionImports.Muted()) return Import(new[] { new ImportRequest { Path = path, Main = main, Baked = true } }).FirstOrDefault() ?? "";
        }

        internal static string ImportOne(string path, long? main = null) =>
            Import(new[] { new ImportRequest { Path = path, Main = main } }).FirstOrDefault() ?? "";

        sealed class Root
        {
            public string Path { get; set; }
            public bool Editable { get; set; }
        }

        static Root[] s_Roots;

        /// <summary>The asset database's roots: <c>Assets</c> and each package, and whether the
        /// project holds it (Assets, embedded and local packages) or it is read-only.</summary>
        static Root[] Roots => s_Roots ??= Native.IsReady
            ? (JsonSerializer.Deserialize<Root[]>(Native.Call("asset-roots", "{}"), s_Json) ?? Array.Empty<Root>())
            : new[] { new Root { Path = "Assets", Editable = true } };

        /// <summary>The roots for the managed tests, which have no engine to ask (null: ask it again).</summary>
        internal static void SetRootsForTests(params (string Path, bool Editable)[] roots) =>
            s_Roots = roots?.Select(r => new Root { Path = r.Path, Editable = r.Editable }).ToArray();

        static bool IsRoot(string path) =>
            string.Equals(path, "Packages", StringComparison.OrdinalIgnoreCase) || Roots.Any(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));

        /// <summary>Whether the Editor writes at <paramref name="path"/>: inside <c>Assets</c> or a
        /// package the project holds; never a root itself, nor a registry or built-in package.</summary>
        internal static bool Editable(string path)
        {
            if (string.IsNullOrEmpty(path) || AssetPaths.Hidden(path)) return false;
            var roots = Roots;
            Root best = null;
            for (int i = 0; i < roots.Length; i++)
            {
                var r = roots[i];
                var rp = r.Path;
                if (string.Equals(rp, path, StringComparison.OrdinalIgnoreCase)) return false;
                if (path.Length > rp.Length
                    && path[rp.Length] == '/'
                    && path.StartsWith(rp, StringComparison.OrdinalIgnoreCase)
                    && (best == null || rp.Length > best.Path.Length))
                    best = r;
            }
            if (best == null || !best.Editable) return false;
            return !AssetPaths.HasFolderPluginAncestor(path.AsSpan(best.Path.Length + 1));
        }

        /// <summary>Whether a path is in a package the project does not hold (built-in, registry, Git).</summary>
        static bool InReadOnlyPackage(string path) =>
            Roots.Any(r => !r.Editable && path.StartsWith(r.Path + "/", StringComparison.OrdinalIgnoreCase));

        internal static void Refused(string operation, string path) =>
            Debug.LogError($"{operation}: '{path}' is not in the project's own assets (Assets/, or a package embedded or kept locally); nothing is written there.");

        /// <summary>The instance ID of the main asset at <paramref name="assetPath"/> (a folder's
        /// too); 0 for no asset.</summary>
        internal static int GetMainAssetOrInProgressProxyInstanceID(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath)) return 0;
            var main = LoadMainAssetAtPath(assetPath);
            return main == null ? 0 : main.GetInstanceID();
        }

        /// <summary>The file or folder a project path names (absolute).</summary>
        internal static string FileOf(string path)
        {
            if (!Native.IsReady && ResolveOfflinePackageFile(path) is { } pkgFile)
                return pkgFile;
            var physical = FileUtil.GetPhysicalPath(path);
            return Path.IsPathRooted(physical) ? physical : Path.Combine(ProjectInfo.ProjectPath, physical);
        }

        static bool Exists(string path) => File.Exists(FileOf(path)) || Directory.Exists(FileOf(path));

        internal static string Normalize(string path) => path?.Replace('\\', '/').TrimEnd('/');

        /// <summary>A new file or folder at <paramref name="path"/>, and each parent folder
        /// without a <c>.meta</c>, imported now or (between Start/StopAssetEditing) later.</summary>
        static void ImportNew(string path)
        {
            if (!Editable(path)) return;
            if (s_Editing > 0)
            {
                s_PendingImports.Add(path);
                return;
            }
            ImportNew(new[] { path });
        }

        /// <summary>Imports a file Unbound wrote (a saved scene): a new one gets its <c>.meta</c>,
        /// a new folder's parents too, as an import of a new file does (tests/projects/scenesave
        /// Fresh.unity.meta, tests/projects/projectwrites 02.import).</summary>
        internal static void ImportWritten(string path)
        {
            if (Unbound.Runtime.Native.IsReady) ImportNew(path);
        }

        static void ImportNew(IReadOnlyList<string> paths)
        {
            var requests = new List<string>();
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                if (AssetPaths.Hidden(path)) continue;
                var folders = new List<string>();
                for (var folder = Path.GetDirectoryName(path)?.Replace('\\', '/'); Editable(folder); folder = Path.GetDirectoryName(folder)?.Replace('\\', '/'))
                {
                    if (File.Exists(FileOf(folder) + ".meta") || listed.Contains(folder)) break;
                    folders.Add(folder);
                }
                folders.Reverse();
                foreach (var p in folders.Append(path))
                    if (listed.Add(p)) requests.Add(p);
            }
            Import(requests.Select(p => new ImportRequest { Path = p }), out var newMetas);
            foreach (var p in requests) ProjectImports.Wrote(p);
            for (int i = 0; i < requests.Count; i++)
            {
                if (IsShaderSourcePath(requests[i]))
                {
                    InvalidateManagedShaderCaches();
                    break;
                }
            }
            // The import runs the assets' preprocessors (with importSettingsMissing true for newly
            // created .meta files, so PresetManager default presets apply and their .meta keeps them).
            foreach (var path in paths)
            {
                var kind = Kind(path);
                if (newMetas.Contains(path))
                {
                    AssetPostprocessing.PreprocessNewAsset(path, kind);
                    if (Compat.AssetPostprocessorParityMeasured && AssetPostprocessing.HasPostprocessorsFor(kind))
                    {
                        var guid = AssetPathToGUID(path);
                        if (!string.IsNullOrEmpty(guid))
                        {
                            AssetDatabaseRuntime.ImportedInSession(guid);
                            AssetDatabaseRuntime.LoadFile(guid);
                        }
                    }
                }
                else AssetPostprocessing.EnsurePreprocessed(path, kind);
            }
        }

        [Unbound.EditorFaithful("tests/projects/projectwrites 01.refresh: new files and folders get their .meta, the database is scanned again")]
        public static void Refresh() => Refresh(ImportAssetOptions.Default);

        internal static int s_RefreshDepth;
        internal static bool IsUpdating => s_RefreshDepth > 0;

        [Unbound.EditorFaithful("tests/projects/projectwrites 01.refresh: new files and folders get their .meta, the database is scanned again")]
        public static void Refresh(ImportAssetOptions options)
        {
            if (s_Editing > 0)
            {
                s_PendingRefresh = true;
                return;
            }
            s_RefreshDepth++;
            long traceStart = Trace.PerfOn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            try
            {
                using var write = SessionImports.Write();
                if (!Native.IsReady)
                {
                    Invalidate();
                    return;
                }
                if (!ProjectImports.HasSession)
                {
                    AssetDatabaseRuntime.ClearInfoCache();
                    AssetDatabaseRuntime.BumpPrefabAssetRevision();
                    TextureImporter.InvalidateSourceCache(null);
                    UnityEditor.Build.Content.ContentBuildInterface.ClearInspectCache();
                    ClearMainTypeAndScriptCaches();
                    ApplyRefresh(Native.Call("asset-refresh", "{}"));
                    return;
                }
                bool hadRefreshChanges = ApplyRefresh(Native.Call("asset-refresh", "{}"));
                var changed = ProjectImports.ChangedSinceSeen();
                if (hadRefreshChanges || changed.Count > 0)
                {
                    AssetDatabaseRuntime.BumpPrefabAssetRevision();
                    UnityEditor.Build.Content.ContentBuildInterface.ClearInspectCache();
                }
                if (changed.Count > 0) ReimportChanged(changed);
            }
            finally
            {
                s_RefreshDepth--;
                if (traceStart != 0) Trace.Perf("AssetDatabase.Refresh", traceStart);
            }
        }

        /// <summary>Assets whose file or .meta changed on disk since the session saw them are
        /// imported again, their loaded objects kept, and reported imported (matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/scenesave refresh-changes; scripts and assembly
        /// definitions are left to the script compilation). One an importer makes objects of that is
        /// not loaded is imported now too, its import's callbacks run now (tests/projects/refreshchanged
        /// refresh.events: a texture's and a scripted importer's, loaded or not); a native asset not
        /// loaded is read at its next load (a prefab's postprocessors too: not measured). An asset
        /// whose import fails is said and the others are imported.</summary>
        internal static void ReimportChanged(IEnumerable<string> paths)
        {
            bool shadersChanged = false;
            foreach (var path in paths)
            {
                if (IsShaderSourcePath(path)) shadersChanged = true;
                var guid = AssetPathToGUID(path);
                if (string.IsNullOrEmpty(guid)) continue;
                InvalidateDependencyHash(guid, path);
                AssetDatabaseRuntime.InvalidateInfo(guid, path);
                TextureImporter.InvalidateSourceCache(guid);
                InvalidateMainTypeAndScriptForGuid(guid);
                // A folder has nothing to import again; scripts go to the compilation (and are not
                // reported: SessionImports).
                if (IsValidFolder(path))
                {
                    if (Compat.AssetPostprocessorParityMeasured)
                    {
                        string canonical = GUIDToAssetPath(guid);
                        if (string.IsNullOrEmpty(canonical)) canonical = path;
                        ImporterMeta.ClearNativeImportSettings(canonical);
                        AssetImporter.Evict(canonical);
                        AssetPostprocessing.PreprocessOnImport(canonical, guid);
                    }
                }
                else if (!CompilesScripts(path))
                {
                    // (A failed earlier load counts as not loaded: its file is imported now.)
                    bool unloaded = AssetDatabaseRuntime.LoadedOrNull(guid) == null;
                    string canonical = GUIDToAssetPath(guid);
                    if (string.IsNullOrEmpty(canonical)) canonical = path;
                    if (!unloaded && Compat.PackageExtractCompressMeasured && Kind(canonical) == "model")
                        AssetImporter.Evict(canonical);
                    if (Compat.ImporterReimportMeasured)
                    {
                        ImporterMeta.ClearNativeImportSettings(canonical);
                        AssetImporter.Evict(canonical);
                    }
                    if (Compat.AssetPostprocessorParityMeasured && NativeFormat(canonical)
                        && (Kind(canonical) != "prefab" || !unloaded))
                    {
                        if (!Compat.ImporterReimportMeasured)
                        {
                            ImporterMeta.ClearNativeImportSettings(canonical);
                            AssetImporter.Evict(canonical);
                        }
                        AssetPostprocessing.PreprocessOnImport(canonical, guid);
                    }
                    if (!unloaded && Compat.PackageExtractCompressMeasured && IsModelImporterAsset(canonical))
                    {
                        try { ReimportModelFromDiskMeta(guid, canonical); }
                        catch (Exception e) when (e is not OutOfMemoryException)
                        {
                            Debug.LogError($"Unbound: '{canonical}' changed and could not be imported again: {e.Message}");
                        }
                    }
                    else
                    {
                        AssetDatabaseRuntime.ReimportInPlace(guid);
                        if (unloaded && !NativeFormat(path))
                        {
                            // One asset's failed import does not stop the others' (said).
                            try { ImportUnloadedNow(guid); }
                            catch (Exception e) when (e is not OutOfMemoryException)
                            {
                                Debug.LogError($"Unbound: '{path}' changed and could not be imported again: {e.Message}");
                            }
                        }
                    }
                }
                else if (Compat.EditorWindowGuiMeasured && Kind(path) == "script")
                {
                    ReimportScriptMetadata(path, guid);
                }
                ProjectImports.Wrote(path);
                SessionImports.Imported(path);
            }
            if (shadersChanged) InvalidateManagedShaderCaches();
        }

        /// <summary>Changed assets ImportAsset was asked for while StartAssetEditing held imports
        /// back: imported again at the last StopAssetEditing.</summary>
        static readonly List<string> s_PendingReimports = new List<string>();
        static bool s_PendingTransformFlush;

        /// <summary>How many assets wait for the last StopAssetEditing to be imported again, changed
        /// or not (tests).</summary>
        internal static int PendingReimportCount => s_PendingReimports.Count + s_PendingImportsAgain.Count;

        static bool CompilesScripts(string path) =>
            path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".asmref", StringComparison.OrdinalIgnoreCase);

        internal static bool IsShaderSourcePath(string path) =>
            !string.IsNullOrEmpty(path) && (
                path.EndsWith(".shader", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".cginc", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".glslinc", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".compute", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".shadergraph", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".shadersubgraph", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".raytrace", StringComparison.OrdinalIgnoreCase));

        internal static void InvalidateManagedShaderCaches()
        {
            Shader.InvalidateProjectCache();
            ShaderDeclarations.InvalidateCache();
            ShaderPassInfo.InvalidateCache();
        }

        /// <summary>The listing brought up to date with what a refresh found changed.</summary>
        internal static bool ApplyRefresh(string json) => ApplyRefresh(JsonSerializer.Deserialize<ImportResult>(json, s_Json)?.Assets, session: true);

        /// <summary>The assets the engine imported when the project's ScriptedImporters became
        /// known (files left without a .meta as the project opened): listed, as imports of the
        /// project's opening, not of the session.</summary>
        internal static void ApplyFound(string json) =>
            ApplyRefresh(JsonSerializer.Deserialize<Imported[]>(json, s_Json), session: false);

        /// <summary>The fields of the new .meta files naming a project's ScriptedImporter, once
        /// the assets are listed.</summary>
        static void WriteOwnSections(Imported[] assets)
        {
            foreach (var asset in assets)
                if (asset != null && asset.OwnSection && string.IsNullOrEmpty(asset.Error) && !string.IsNullOrEmpty(asset.Path))
                    Unbound.Runtime.ScriptedImports.WriteOwnSection(asset.Path);
        }

        static bool ApplyRefresh(Imported[] changes, bool session)
        {
            using var write = SessionImports.Write();
            changes ??= Array.Empty<Imported>();
            bool shadersChanged = false;
            foreach (var change in changes)
            {
                // A path the engine could not import (a .meta without a GUID line, ...) keeps its
                // listing entry, as the engine keeps its asset.
                if (!string.IsNullOrEmpty(change.Error))
                {
                    Debug.LogWarning("Unbound: " + change.Error);
                    continue;
                }
                if (IsShaderSourcePath(change.Path) || change.Kind is "shader" or "compute")
                    shadersChanged = true;
                SayConflict(change.Path, change);
                AssetDatabaseRuntime.InvalidateInfo(change.Guid, change.Path);
                if (!string.IsNullOrEmpty(change.Removed)) AssetDatabaseRuntime.InvalidateInfo(change.Removed, change.Path);
                TextureImporter.InvalidateSourceCache(change.Guid);
                if (!string.IsNullOrEmpty(change.Removed)) TextureImporter.InvalidateSourceCache(change.Removed);
                InvalidateMainTypeAndScriptForGuid(change.Guid);
                if (!string.IsNullOrEmpty(change.Removed)) InvalidateMainTypeAndScriptForGuid(change.Removed);
                // What the session imports is not imported again at the next start.
                ProjectImports.Wrote(change.Path);
                // An asset gone from disk is remembered as deleted (tests/projects/projectwrites 07.outside).
                if (!string.IsNullOrEmpty(change.Removed))
                {
                    s_DeletedGuidByPath[change.Path] = change.Removed;
                    s_DeletedPathByGuid[change.Removed] = change.Path;
                    BumpPathTableVersion();
                    InvalidateDependencyHash(change.Removed, change.Path);
                    AssetDatabaseRuntime.Invalidate(change.Removed);
                    AssetDatabaseRuntime.ForgetPersistentIds(change.Removed);
                    SpeedTreeImporter.ForgetImported(change.Removed, change.Path);
                    SessionImports.Deleted(change.Path);
                }
                // A new or changed asset is imported in this session (its messages are logged at its load).
                else if (session)
                {
                    AssetDatabaseRuntime.ImportedInSession(change.Guid);
                    SessionImports.Imported(change.Path);
                }
                if (changes.Length <= RelistLimit) Relist(change.Path, change);
            }
            if (changes.Length > RelistLimit) Invalidate();
            else if (changes.Length > 0) AssetDatabaseRuntime.InvalidateMissingInfo();
            if (changes.Length > 0)
            {
                UnityEditor.Presets.Preset.ResetDefaultsCache();
                UnityEngine.U2D.SpriteAtlasPacking.InvalidateIndex();
            }
            if (shadersChanged) InvalidateManagedShaderCaches();
            WriteOwnSections(changes);
            foreach (var change in changes)
            {
                if (change == null || !change.NewMeta || !string.IsNullOrEmpty(change.Error) || !string.IsNullOrEmpty(change.Removed)
                    || string.IsNullOrEmpty(change.Path) || change.Kind == "folder")
                    continue;
                if (session) AssetPostprocessing.PreprocessNewAsset(change.Path, change.Kind, change.Guid);
                else AssetPostprocessing.NoteStartupNewMeta(change.Path);
            }
            return changes.Length > 0;
        }

        /// <summary>Holds back imports (Refresh, ImportAsset of new files) until the matching
        /// StopAssetEditing; calls nest (tests/projects/projectwrites 07.batch).</summary>
        public static void StartAssetEditing() => s_Editing++;

        /// <summary>Whether StartAssetEditing holds imports back now.</summary>
        internal static bool Editing => s_Editing > 0;

        public static void StopAssetEditing()
        {
            if (s_Editing == 0) return;
            if (--s_Editing > 0) return;
            using (SessionImports.Write())
            {
                var pending = s_PendingImports.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                s_PendingImports.Clear();
                if (pending.Count > 0) ImportNew(pending);
                var reimports = s_PendingReimports.Distinct(StringComparer.Ordinal).ToList();
                s_PendingReimports.Clear();
                if (reimports.Count > 0) ReimportChanged(reimports);
                var again = s_PendingImportsAgain.Distinct(StringComparer.Ordinal).ToList();
                s_PendingImportsAgain.Clear();
                foreach (var path in again) ImportAgain(path);
                var scriptReimports = s_PendingScriptReimports.Distinct(StringComparer.Ordinal).ToList();
                s_PendingScriptReimports.Clear();
                foreach (var path in scriptReimports)
                {
                    var guid = AssetPathToGUID(path);
                    if (!string.IsNullOrEmpty(guid)) ReimportScriptMetadata(path, guid);
                }
                VisualEffectImports.ReimportPending();
                if (s_PendingRefresh)
                {
                    s_PendingRefresh = false;
                    Refresh();
                }
                if (s_PendingTransformFlush)
                {
                    s_PendingTransformFlush = false;
                    Transform.FlushAllPendingDirty();
                }
            }
        }

        // ------------------------------------------------------------------ folders and paths

        /// <summary>A new folder in <paramref name="parentFolder"/>, named uniquely as
        /// GenerateUniqueAssetPath names it; its GUID, "" when the parent is not a folder of the
        /// project's own assets.</summary>
        public static string CreateFolder(string parentFolder, string newFolderName)
        {
            parentFolder = Normalize(parentFolder);
            if (!IsValidFolder(parentFolder) || string.IsNullOrEmpty(newFolderName)) return "";
            var path = GenerateUniqueAssetPath(parentFolder + "/" + newFolderName);
            if (string.IsNullOrEmpty(path)) return "";
            if (!Editable(path) || AssetPaths.Hidden(path))
            {
                Refused("AssetDatabase.CreateFolder", path);
                return "";
            }
            Directory.CreateDirectory(FileOf(path));
            ProjectImports.Wrote(path);
            return ImportOne(path);
        }


        /// <summary>The path itself when nothing is there, else the first free "name N.ext"
        /// (a name's own " N" replaced); "" when its folder does not exist. The folder is
        /// spelled as the project spells it, the name as given (matches the Unity 6000.0.71f1
        /// Editor, tests/projects/projectwrites 05.unique).</summary>
        public static string GenerateUniqueAssetPath(string path)
        {
            path = Normalize(path);
            if (string.IsNullOrEmpty(path)) return "";
            int slash = path.LastIndexOf('/');
            if (slash < 0) return "";
            var folder = ProjectFolder(path.Substring(0, slash));
            if (folder == null) return "";
            return AssetPaths.Unique(folder, path.Substring(slash + 1), Taken);
        }

        /// <summary>Whether an asset, a file or a <c>.meta</c> has this path, its case ignored as
        /// Unity's paths compare.</summary>
        static bool Taken(string path)
        {
            if (ExistingGuid(path).Length > 0) return true;
            var file = FileOf(path);
            var directory = Path.GetDirectoryName(file);
            if (directory == null || !Directory.Exists(directory)) return false;
            var name = Path.GetFileName(file);
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var other = Path.GetFileName(entry);
                if (string.Equals(other, name, StringComparison.OrdinalIgnoreCase) || string.Equals(other, name + ".meta", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>A folder path as the project spells it, or null when there is none.</summary>
        static string ProjectFolder(string folder)
        {
            if (!string.Equals(folder, "Assets", StringComparison.OrdinalIgnoreCase)
                && !folder.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) && !folder.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)) return null;
            _ = Entries;
            if (s_ByPath.TryGetValue(folder, out var entry) && entry.Kind == "folder") return entry.Path;
            return Directory.Exists(FileOf(folder)) ? folder : null;
        }

        // ------------------------------------------------------------------ copy, move, rename

        static readonly Regex s_GuidLine = new Regex("^guid: [0-9a-fA-F]{32}(?=\\r?$)", RegexOptions.Multiline);

        /// <summary>A copy of the asset at <paramref name="newPath"/> with a new GUID; its
        /// <c>.meta</c> is the original's with that GUID (tests/projects/projectwrites 05.copy).</summary>
        public static bool CopyAsset(string path, string newPath)
        {
            path = Normalize(path);
            newPath = Normalize(newPath);
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(newPath) || !Exists(path) || Taken(newPath)) return false;
            var parent = Path.GetDirectoryName(newPath)?.Replace('\\', '/');
            if (string.IsNullOrEmpty(parent) || ProjectFolder(parent) == null) return false;
            if (!Editable(newPath))
            {
                Refused("AssetDatabase.CopyAsset", newPath);
                return false;
            }
            if (File.Exists(FileOf(path) + ".meta") && AssetPaths.WithGuid(File.ReadAllText(FileOf(path) + ".meta"), "0") == null)
            {
                Debug.LogError($"AssetDatabase.CopyAsset: the .meta of '{path}' has no GUID line; nothing is copied.");
                return false;
            }
            var copied = new List<string>();
            using var write = SessionImports.Write();
            CopyTree(FileOf(path), FileOf(newPath), newPath, copied);
            RenameMainObject(newPath, path);
            Import(copied.Select(p => new ImportRequest { Path = p }));
            // A copied folder is reported by itself, then what it holds.
            SessionImports.ReportFirst(newPath);
            return true;
        }

        /// <summary>Copies a file or folder with its <c>.meta</c> (a new GUID in it); hidden files
        /// go along as no assets, a folder plug-in goes whole as one asset.</summary>
        static void CopyTree(string source, string target, string assetPath, List<string> copied)
        {
            if (Directory.Exists(source) && AssetPaths.FolderPlugin(assetPath)) CopyAll(source, target);
            else if (Directory.Exists(source))
            {
                Directory.CreateDirectory(target);
                foreach (var entry in Directory.EnumerateFileSystemEntries(source).OrderBy(e => e, StringComparer.Ordinal))
                {
                    var name = Path.GetFileName(entry);
                    if (name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                    // A hidden file goes along, as no asset (tests/projects/projectwrites 06.folder).
                    if (AssetPaths.HiddenName(name))
                    {
                        if (Directory.Exists(entry)) CopyAll(entry, Path.Combine(target, name));
                        else File.Copy(entry, Path.Combine(target, name));
                        continue;
                    }
                    CopyTree(entry, Path.Combine(target, name), assetPath + "/" + name, copied);
                }
            }
            else File.Copy(source, target);
            ProjectImports.Wrote(target, tree: true);
            if (File.Exists(source + ".meta"))
            {
                var meta = AssetPaths.WithGuid(File.ReadAllText(source + ".meta"), GUID.Generate().ToString());
                if (meta != null) File.WriteAllText(target + ".meta", meta);
            }
            copied.Add(assetPath);
        }

        static void CopyAll(string source, string target) => Trash.CopyAll(source, target);

        public static bool CopyAssets(string[] paths, string[] newPaths)
        {
            if (paths == null || newPaths == null || paths.Length != newPaths.Length) return false;
            bool all = true;
            for (int i = 0; i < paths.Length; i++) all &= CopyAsset(paths[i], newPaths[i]);
            return all;
        }

        /// <summary>Why the asset cannot move there, or "" (the Editor's messages:
        /// tests/projects/projectwrites 05.move).</summary>
        public static string ValidateMoveAsset(string oldPath, string newPath)
        {
            oldPath = Normalize(oldPath);
            newPath = Normalize(newPath);
            if (string.IsNullOrEmpty(oldPath) || !Exists(oldPath)) return $"Trying to move asset that does not exist {oldPath}";
            var parent = Path.GetDirectoryName(newPath ?? "")?.Replace('\\', '/');
            if (string.IsNullOrEmpty(parent) || ProjectFolder(parent) == null)
                return $"Trying to move asset as a sub directory of a directory that does not exist {newPath}";
            if (Taken(newPath) && !string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
                return $"Cannot move asset from {oldPath} to {newPath}. Destination path name does already exist";
            // An asset of a read-only package passes the validation; MoveAsset refuses it
            // (tests/projects/projectwrites 06.readonly).
            return "";
        }

        /// <summary>Moves the asset and its <c>.meta</c>: it keeps its GUID. "" on success, else
        /// why not.</summary>
        public static string MoveAsset(string oldPath, string newPath)
        {
            var error = ValidateMoveAsset(oldPath, newPath);
            if (error.Length > 0) return error;
            oldPath = Normalize(oldPath);
            newPath = Normalize(newPath);
            foreach (var end in new[] { oldPath, newPath })
            {
                if (Editable(end)) continue;
                if (InReadOnlyPackage(end) || IsRoot(end)) return $"Cannot move asset. {end} is an immutable path.";
                Refused("AssetDatabase.MoveAsset", end);
                return $"Cannot move asset. {end} is not an asset of the project's own.";
            }
            var moved = TreeOf(oldPath);
            using var write = SessionImports.Write();
            var source = FileOf(oldPath);
            var target = FileOf(newPath);
            if (Directory.Exists(source)) Directory.Move(source, target);
            else File.Move(source, target);
            if (File.Exists(source + ".meta")) File.Move(source + ".meta", target + ".meta");
            ProjectImports.Wrote(source, tree: true);
            ProjectImports.Wrote(target, tree: true);
            foreach (var created in s_Created.Values)
                if (created.Path.Equals(oldPath, StringComparison.OrdinalIgnoreCase) || created.Path.StartsWith(oldPath + "/", StringComparison.OrdinalIgnoreCase))
                    created.Path = newPath + created.Path.Substring(oldPath.Length);
            foreach (var loaded in AssetDatabaseRuntime.LoadedFiles())
                if (loaded?.Path != null && (loaded.Path.Equals(oldPath, StringComparison.OrdinalIgnoreCase) || loaded.Path.StartsWith(oldPath + "/", StringComparison.OrdinalIgnoreCase)))
                {
                    loaded.Path = newPath + loaded.Path.Substring(oldPath.Length);
                    if (loaded.MainObject is TextAsset movedText)
                        movedText.RelocateSourceFile(FileOf(loaded.Path));
                }
            RenameMainObject(newPath, oldPath);
            using (SessionImports.Muted())
                Import(moved.Select(p => new ImportRequest { Path = p })
                    .Concat(moved.Select(p => new ImportRequest { Path = newPath + p.Substring(oldPath.Length) })));
            // Reported as the Editor reports a move: the asset (a folder alone, not what it holds)
            // imported at its new path, and it and all it holds moved.
            SessionImports.Imported(newPath);
            foreach (var p in moved) SessionImports.Moved(p, newPath + p.Substring(oldPath.Length));
            return "";
        }

        /// <summary>The asset at <paramref name="pathName"/> named <paramref name="newName"/>
        /// (its extension kept): a move within its folder, with the move's messages.</summary>
        public static string RenameAsset(string pathName, string newName)
        {
            pathName = Normalize(pathName);
            if (string.IsNullOrEmpty(pathName) || string.IsNullOrEmpty(newName)) return "Invalid asset or name";
            var folder = Path.GetDirectoryName(pathName)?.Replace('\\', '/');
            var extension = Directory.Exists(FileOf(pathName)) ? "" : Path.GetExtension(pathName);
            return MoveAsset(pathName, folder + "/" + newName + extension);
        }

        static readonly Regex s_MainObjectFileId = new Regex("^  mainObjectFileID: (-?[0-9]+)(?=\\r?$)", RegexOptions.Multiline);
        static readonly Regex s_TextScriptImporter = new Regex("^TextScriptImporter:(?=\\r?$)", RegexOptions.Multiline);
        static readonly Regex s_PrefabImporter = new Regex("^PrefabImporter:(?=\\r?$)", RegexOptions.Multiline);
        static readonly Regex s_ImporterOverride = new Regex("^importerOverride:[ \\t]*(?=\\r?$)", RegexOptions.Multiline);

        /// <summary>An asset's main object named after its file/folder when copied, moved or renamed:
        /// native assets (nonzero <c>mainObjectFileID</c>) update their file on disk and loaded
        /// in-memory name; plain folders and non-overridden <c>TextScriptImporter</c> text assets
        /// update their loaded in-memory name without dirtying (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/projectwrites 05.copy, 05.rename and tests/projects/editorutils
        /// names.smart.folder, names.smart.textAsset); non-overridden <c>PrefabImporter</c> prefabs
        /// whose filename stem changed update their loaded in-memory root name without dirtying and,
        /// for plain prefabs whose root GameObject is directly in the file, update its on-disk
        /// <c>m_Name</c> (variants keep their file untouched; tests/projects/prefabrootname). Other
        /// non-native asset kinds (shaders, plug-ins, scripted importers and importer overrides) keep
        /// their importer-assigned names.</summary>
        internal static void RenameMainObject(string path, string oldPath = null)
        {
            var file = FileOf(path);
            bool isPlainFolder = Directory.Exists(file) && !AssetPaths.FolderPlugin(path);
            if ((!isPlainFolder && !File.Exists(file)) || !File.Exists(file + ".meta")) return;
            var meta = File.ReadAllText(file + ".meta");
            string name;
            bool quietInMemory = false;
            if (isPlainFolder)
            {
                name = Path.GetFileName(path);
            }
            else
            {
                var main = s_MainObjectFileId.Match(meta);
                bool isNative = main.Success && main.Groups[1].Value != "0";
                bool isSpecialDefaultFolder =
                    path.StartsWith("Assets/StreamingAssets/", StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("Assets/WebGLTemplates/", StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("Assets/WebPlayerTemplates/", StringComparison.OrdinalIgnoreCase);
                bool hasOverride = s_ImporterOverride.IsMatch(meta);
                bool isTextAsset = !isNative && !isSpecialDefaultFolder && !hasOverride && s_TextScriptImporter.IsMatch(meta);
                bool isPrefab = !isNative && !isSpecialDefaultFolder && !hasOverride
                    && (s_PrefabImporter.IsMatch(meta)
                        || (path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) && !AssetPaths.HasImporterSection(meta)));
                if (!isNative && !isTextAsset && !isPrefab) return;
                name = Path.GetFileNameWithoutExtension(path);
                if (isPrefab)
                {
                    if (oldPath != null && string.Equals(Path.GetFileNameWithoutExtension(oldPath), name, StringComparison.Ordinal))
                        return;
                    quietInMemory = true;
                    var text = File.ReadAllText(file);
                    if (TryFindDirectPrefabRootId(text, out long rootId))
                    {
                        var renamed = AssetPaths.WithMainObjectName(text, rootId.ToString(System.Globalization.CultureInfo.InvariantCulture), name);
                        if (renamed != null)
                        {
                            File.WriteAllText(file, renamed);
                            ProjectImports.Wrote(file);
                        }
                    }
                }
                else if (isNative)
                {
                    var renamed = AssetPaths.WithMainObjectName(File.ReadAllText(file), main.Groups[1].Value, name);
                    if (renamed == null) return;
                    File.WriteAllText(file, renamed);
                    ProjectImports.Wrote(file);
                }
            }
            var guid = s_GuidLine.Match(meta);
            if (guid.Success)
            {
                var guidStr = guid.Value.Substring("guid: ".Length);
                var loaded = AssetDatabaseRuntime.LoadedMainObject(guidStr);
                if (loaded != null)
                {
                    if (quietInMemory || loaded is TextAsset { Unloaded: true }) loaded.m_Name = name;
                    else loaded.name = name;
                }
            }
        }

        /// <summary>The fileID of a plain text-serialized prefab's direct root GameObject document
        /// (false for variants whose root comes from a PrefabInstance or non-YAML files).</summary>
        static bool TryFindDirectPrefabRootId(string text, out long rootGameObjectId)
        {
            rootGameObjectId = 0;
            if (!text.StartsWith("%YAML", StringComparison.Ordinal)) return false;
            var docs = UnityYamlText.Parse(text);
            var gameObjectIds = new HashSet<long>();
            var addedTransformIds = new HashSet<long>();
            foreach (var doc in docs)
            {
                if (doc.Header.EndsWith(" stripped", StringComparison.Ordinal)) continue;
                if (doc.ClassId == 1001)
                {
                    var modification = doc.Body.Get("m_Modification");
                    if (SceneFiles.ParseFileId(modification?.Get("m_TransformParent")) == 0)
                        return false;
                    var added = modification?.Get("m_AddedGameObjects")?.Items;
                    if (added != null)
                        foreach (var entry in added)
                        {
                            long addedId = SceneFiles.ParseFileId(entry.Get("addedObject"));
                            if (addedId != 0) addedTransformIds.Add(addedId);
                        }
                }
                else if (doc.ClassId == 1)
                {
                    gameObjectIds.Add(doc.FileId);
                }
            }
            if (gameObjectIds.Count == 0) return false;
            long bestOrder = long.MaxValue;
            bool found = false;
            var nonRootGos = new HashSet<long>();
            foreach (var doc in docs)
            {
                if (doc.Header.EndsWith(" stripped", StringComparison.Ordinal)) continue;
                if (doc.ClassId != 4 && doc.ClassId != 224) continue;
                long goId = SceneFiles.ParseFileId(doc.Body.Get("m_GameObject"));
                long fatherId = SceneFiles.ParseFileId(doc.Body.Get("m_Father"));
                if (fatherId != 0 || addedTransformIds.Contains(doc.FileId))
                {
                    nonRootGos.Add(goId);
                    continue;
                }
                if (!gameObjectIds.Contains(goId)) continue;
                long order = long.TryParse(doc.Body.Get("m_RootOrder")?.Text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var o) ? o : 0;
                if (!found || order < bestOrder)
                {
                    bestOrder = order;
                    rootGameObjectId = goId;
                    found = true;
                }
            }
            if (found) return true;
            foreach (var doc in docs)
            {
                if (doc.Header.EndsWith(" stripped", StringComparison.Ordinal)) continue;
                if (doc.ClassId == 1 && !nonRootGos.Contains(doc.FileId))
                {
                    rootGameObjectId = doc.FileId;
                    return true;
                }
            }
            return false;
        }

        /// <summary>The asset paths of a file or folder and everything the database lists in it.</summary>
        static List<string> TreeOf(string path)
        {
            _ = Entries;
            var list = new List<string> { path };
            var prefix = path + "/";
            list.AddRange(s_Entries.Where(e => e.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Select(e => e.Path));
            return list;
        }

        // ------------------------------------------------------------------ delete, trash

        /// <summary>Deletes the asset (a folder with everything in it) and its <c>.meta</c>;
        /// false when nothing is there (tests/projects/projectwrites 06.delete).</summary>
        public static bool DeleteAsset(string path) => Remove(Normalize(path), trash: false);

        public static bool DeleteAssets(string[] paths, List<string> outFailedPaths) => RemoveAll(paths, outFailedPaths, trash: false);

        /// <summary>Moves the asset and its <c>.meta</c> to the user's trash; false when nothing
        /// is there.</summary>
        public static bool MoveAssetToTrash(string path) => Remove(Normalize(path), trash: true);

        public static bool MoveAssetsToTrash(string[] paths, List<string> outFailedPaths) => RemoveAll(paths, outFailedPaths, trash: true);

        static bool RemoveAll(string[] paths, List<string> outFailedPaths, bool trash)
        {
            bool all = true;
            foreach (var path in paths ?? Array.Empty<string>())
            {
                if (Remove(Normalize(path), trash)) continue;
                all = false;
                outFailedPaths?.Add(path);
            }
            return all;
        }

        static bool Remove(string path, bool trash)
        {
            if (string.IsNullOrEmpty(path) || !Exists(path)) return false;
            if (!Editable(path))
            {
                // An asset of a read-only package is not deleted: false, nothing logged
                // (tests/projects/projectwrites 06.readonly); other paths are said so.
                if (!InReadOnlyPackage(path) && !IsRoot(path)) Refused(trash ? "AssetDatabase.MoveAssetToTrash" : "AssetDatabase.DeleteAsset", path);
                return false;
            }
            var removed = TreeOf(path);
            using var write = SessionImports.Write();
            foreach (var p in removed)
            {
                var guid = ExistingGuid(p);
                if (string.IsNullOrEmpty(guid)) continue;
                s_DeletedGuidByPath[p] = guid;
                s_DeletedPathByGuid[guid] = p;
                BumpPathTableVersion();
                InvalidateDependencyHash(guid, p);
                PrefabUtility.InvalidateAssetKind(guid);
                AssetDatabaseRuntime.Invalidate(guid);
                AssetDatabaseRuntime.ForgetPersistentIds(guid);
                SpeedTreeImporter.ForgetImported(guid, p);
            }
            var file = FileOf(path);
            ProjectImports.Wrote(file, tree: true);
            if (trash) Trash.Move(file);
            else if (Directory.Exists(file)) Directory.Delete(file, true);
            else File.Delete(file);
            if (File.Exists(file + ".meta"))
            {
                if (trash) Trash.Move(file + ".meta");
                else File.Delete(file + ".meta");
            }
            using (SessionImports.Muted()) Import(removed.Select(p => new ImportRequest { Path = p }));
            // Reported deleted: the asset and all it holds.
            foreach (var p in removed) SessionImports.Deleted(p);
            return true;
        }

        static string DeletedGuid(string path) => path != null && s_DeletedGuidByPath.TryGetValue(path, out var guid) ? guid : "";

        static string DeletedPath(string guid) => guid != null && s_DeletedPathByGuid.TryGetValue(guid, out var path) ? path : "";

        // ------------------------------------------------------------------ labels


        /// <summary>The labels written into the asset's <c>.meta</c> at once, after its GUID, in
        /// ordinal order with repeats kept; none: no labels block (matches the Unity 6000.0.71f1
        /// Editor, tests/projects/projectwrites 09.labels). A <c>.meta</c> holding the GUID alone
        /// gets its importer's section with them, where it is measured (tests/projects/scenesave
        /// label-metas).</summary>
        public static void SetLabels(Object obj, string[] labels)
        {
            var path = obj != null ? GetAssetPath(obj) : null;
            if (string.IsNullOrEmpty(path)) return;
            if (!Editable(path))
            {
                Refused("AssetDatabase.SetLabels", path);
                return;
            }
            var meta = FileOf(path) + ".meta";
            if (!File.Exists(meta)) return;
            // A script's .meta written again gets its importer's section (09.labels.script).
            var section = path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ? ScriptMetaSection : null;
            try
            {
                var text = File.ReadAllText(meta);
                // A plug-in's .meta without platform settings written again gets the PluginImporter
                // section with those the Editor gives it by its kind and folders, in place of any
                // other section (tests/projects/plugindefaults *.labelled).
                if (section == null && PluginImporter.IsPluginPath(path))
                {
                    var plugin = PluginMetaSection(path);
                    if (plugin.Length > 0) text = AssetPaths.WithImporterSection(text, plugin);
                }
                // A .meta holding its GUID alone gets the section a new asset of its kind gets
                // (tests/projects/scenesave label-metas labelled.*), where that is measured; one
                // with other lines (a folder's folderAsset, a timeCreated) keeps them as they are.
                if (string.IsNullOrEmpty(section) && AssetPaths.HoldsGuidAlone(text)) section = LabelMetaSection(path);
                // A `.meta` naming another importer than its file's (or none, where no new-asset
                // section is known) is written with its importer's own section (importerpick labels.*).
                if (string.IsNullOrEmpty(section) && OwnImporterSection(path, text) is { } own)
                {
                    if (AssetPaths.HoldsGuidAlone(text)) section = own;
                    else text = AssetPaths.WithImporterSection(text, own);
                }
                if (string.IsNullOrEmpty(section) && !AssetPaths.HasImporterSection(text))
                    Debug.LogWarning($"Unbound: {path}.meta is written without its importer's settings: Unbound does not know the settings the Editor writes there yet.");
                File.WriteAllText(meta, AssetPaths.WithLabels(text, labels, section));
                ProjectImports.Wrote(meta);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Debug.LogError($"AssetDatabase.SetLabels: writing {path}.meta: {e.Message}");
                return;
            }
            // (Not reported to OnPostprocessAllAssets: not measured.)
            using (SessionImports.Muted()) ImportOne(path);
        }

        public static void ClearLabels(Object obj) => SetLabels(obj, Array.Empty<string>());

        /// <summary>The PluginImporter section the Editor writes into a plug-in's .meta that has no
        /// platform settings ("" for one that has them, and for a release family whose files are
        /// not measured).</summary>
        static string PluginMetaSection(string path) =>
            Native.IsReady
                ? (JsonDocument.Parse(Native.Call("plugin-meta-section", JsonSerializer.Serialize(new { path }))).RootElement.GetProperty("section").GetString() ?? "")
                : "";

        /// <summary>The section the Editor writes into a .meta that holds the GUID alone: a new
        /// asset's, or the texture and audio importers' oldest settings ("" where it is not
        /// measured).</summary>
        internal static string LabelMetaSection(string path) =>
            Native.IsReady
                ? (JsonDocument.Parse(Native.Call("label-meta-section", JsonSerializer.Serialize(new { path }))).RootElement.GetProperty("section").GetString() ?? "")
                : "";

        static string s_ScriptMetaSection;

        /// <summary>The MonoImporter section a script's .meta gets when it is written again
        /// (empty for a release family whose files are not measured).</summary>
        static string ScriptMetaSection => s_ScriptMetaSection ??=
            Native.IsReady
                ? (JsonDocument.Parse(Native.Call("script-meta-section", "{}")).RootElement.GetProperty("section").GetString() ?? "")
                : "";
    }
}

namespace Unbound.Runtime
{
    /// <summary>The user's trash, where AssetDatabase.MoveAssetToTrash puts files: on macOS
    /// <c>~/.Trash</c>, elsewhere the freedesktop.org trash (<c>$XDG_DATA_HOME/Trash</c>, with
    /// the <c>.trashinfo</c> file that says where it came from).</summary>
    internal static class Trash
    {
        internal static void Move(string file)
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string files, info = null;
            if (OperatingSystem.IsMacOS()) files = Path.Combine(home, ".Trash");
            else
            {
                var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
                var trash = Path.Combine(string.IsNullOrEmpty(data) ? Path.Combine(home, ".local", "share") : data, "Trash");
                files = Path.Combine(trash, "files");
                info = Path.Combine(trash, "info");
                Directory.CreateDirectory(info);
            }
            Directory.CreateDirectory(files);
            var name = Path.GetFileName(file);
            var target = Path.Combine(files, name);
            for (int i = 2; File.Exists(target) || Directory.Exists(target); i++)
                target = Path.Combine(files, Path.GetFileNameWithoutExtension(name) + " " + i + Path.GetExtension(name));
            if (info != null)
                File.WriteAllText(Path.Combine(info, Path.GetFileName(target) + ".trashinfo"),
                    "[Trash Info]\nPath=" + Uri.EscapeDataString(file).Replace("%2F", "/") + "\nDeletionDate=" + DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss") + "\n");
            try
            {
                if (Directory.Exists(file)) Directory.Move(file, target);
                else File.Move(file, target);
            }
            catch (IOException) when (Directory.Exists(file))
            {
                // Another volume: copied into the trash, then removed here.
                CopyAll(file, target);
                Directory.Delete(file, true);
            }
        }

        /// <summary>A folder copied file by file (a move across volumes, a copy of a folder plug-in).</summary>
        internal static void CopyAll(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (var f in Directory.EnumerateFiles(source)) File.Copy(f, Path.Combine(target, Path.GetFileName(f)));
            foreach (var d in Directory.EnumerateDirectories(source)) CopyAll(d, Path.Combine(target, Path.GetFileName(d)));
        }
    }
}
