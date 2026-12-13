using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Unbound.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>
    /// Assets made from live objects (matches the Unity 6000.0.71f1 Editor in Edit and Play mode,
    /// tests/projects/projectwrites 04.create): CreateAsset writes the file and its <c>.meta</c>
    /// at once (also between StartAssetEditing and StopAssetEditing), the object becomes the
    /// asset's main object, named after the file, with its class's main file id (the class id
    /// times 100000: 11400000 for a script object, 2100000 for a material); AddObjectToAsset adds
    /// an object under a random 64-bit file id, written into the file by the next SaveAssets, the
    /// documents in ascending file id order; RemoveObjectFromAsset takes an object out
    /// again (14.remove). Unbound writes script objects (ScriptableObject,
    /// MonoBehaviour), materials, physics materials, readable meshes and textures and animation
    /// clips made by script this way (tests/projects/scenesave create-assets, engine-assets,
    /// clip-assets); other objects, and those of these it cannot write yet
    /// (<see cref="Unbound.Runtime.UnityYamlWriter.WritesNew"/>), are refused with an error.
    /// </summary>
    public sealed partial class AssetDatabase
    {
        /// <summary>A main object's file id is its class id times this.</summary>
        const long MainFileIdPerClassId = 100000;

        static long MainFileId(Object o) => EngineTypes.EngineClassIdOf(o.GetType()) * MainFileIdPerClassId;

        public static void CreateAsset(Object asset, string path)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            path = Normalize(path);
            if (asset.IsPersistentAsset)
            {
                Debug.LogError($"Couldn't create asset file because the {asset.GetType().Name} '{asset.name}' is already an asset at '{GetAssetPath(asset)}'.");
                return;
            }
            var folder = string.IsNullOrEmpty(path) ? null : Path.GetDirectoryName(path)?.Replace('\\', '/');
            if (string.IsNullOrEmpty(folder) || ProjectFolder(folder) == null || string.IsNullOrEmpty(Path.GetExtension(path)))
            {
                Debug.LogError($"Couldn't create asset file at '{path}': its folder does not exist or it has no extension.");
                return;
            }
            if (!Editable(path))
            {
                Refused("AssetDatabase.CreateAsset", path);
                return;
            }
            if (!UnityYamlWriter.WritesNew(asset))
            {
                var reason = Unwritable(asset);
                Debug.LogError(reason != null
                    ? $"Unbound does not write this {asset.GetType().Name} yet: {reason}; '{path}' is not created."
                    : $"Unbound does not write {asset.GetType().Name} assets yet: '{path}' is not created.");
                return;
            }
            AssetModificationProcessorInternal.OnWillCreateAsset(path);
            using var write = SessionImports.Write();
            // An asset already at the path is replaced.
            if (Exists(path)) Remove(path, trash: false);
            asset.name = Path.GetFileNameWithoutExtension(path);
            var created = new CreatedAsset { Path = path, Main = asset };
            long mainId = MainFileId(asset);
            created.Objects[asset] = mainId;
            File.WriteAllText(FileOf(path), created.Text());
            AssetFiles.Written(created.Objects.Keys);
            ProjectImports.Wrote(path);
            Track(ImportOne(path, mainId), created);
        }

        /// <summary>Extracts an embedded material from a model asset into a standalone <c>.mat</c>
        /// asset at <paramref name="newPath"/> and adds an <c>externalObjects</c> remap on the
        /// model's importer (marking it dirty without writing its <c>.meta</c> until
        /// <see cref="WriteImportSettingsIfDirty"/> is called), matching Unity 6000.0.71f1
        /// (<c>tests/projects/packageextractcompress</c>).</summary>
        [Unbound.ImplementedIn(Compat.PackageExtractCompressFamily)]
        public static string ExtractAsset(Object asset, string newPath)
        {
            if (!Compat.PackageExtractCompressMeasured)
            {
                Stubs.NotImplemented("UnityEditor.AssetDatabase.ExtractAsset");
                return default;
            }
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            if (string.IsNullOrEmpty(newPath)) throw new ArgumentException("newPath cannot be null or empty.", nameof(newPath));

            if (!asset.IsPersistentAsset)
                return $"Asset '{asset.name}' is not a persistent asset.";
            string srcPath = GetAssetPath(asset);
            if (string.IsNullOrEmpty(srcPath) || IsMainAsset(asset))
                return $"Asset '{asset.name}' is not an embedded sub-asset.";
            if (asset is not Material sourceMaterial || !IsModelImporterAsset(srcPath))
                return $"Cannot extract {asset.GetType().Name} '{asset.name}' from '{srcPath}': only materials embedded in model assets can be extracted.";
            if (string.IsNullOrEmpty(sourceMaterial.name))
                return $"Cannot extract unnamed material from '{srcPath}'.";

            string normalized = Normalize(newPath);
            if (string.IsNullOrEmpty(normalized) || !Editable(normalized))
            {
                Debug.LogError("Couldn't create asset file!");
                return $"Couldn't create asset file at '{newPath}'.";
            }
            string folder = Path.GetDirectoryName(normalized)?.Replace('\\', '/');
            if (string.IsNullOrEmpty(folder) || ProjectFolder(folder) == null)
            {
                Debug.LogError($"Parent directory must exist before creating asset at {normalized}.");
                return $"Parent directory must exist before creating asset at {normalized}.";
            }
            if (string.IsNullOrEmpty(Path.GetExtension(normalized)))
            {
                Debug.LogError($"Couldn't create asset file at '{normalized}': it has no extension.");
                return $"Couldn't create asset file at '{normalized}': it has no extension.";
            }

            var id = new AssetImporter.SourceAssetIdentifier(typeof(Material), sourceMaterial.name);
            var copy = new Material(sourceMaterial);
            string existingGuid = AssetPathToGUID(normalized, AssetPathToGUIDOptions.OnlyExistingAssets);
            Material extracted;
            if (!string.IsNullOrEmpty(existingGuid) && Exists(normalized) && !IsValidFolder(normalized))
            {
                // Extracting over an existing asset overwrites its file, preserves its .meta GUID,
                // replaces the loaded asset object, and leaves it clean (measured on Unity 6000.0.71f1,
                // tests/projects/packageextractcompress extract/existingDestDetails).
                string canonicalDst = GUIDToAssetPath(existingGuid);
                if (string.IsNullOrEmpty(canonicalDst)) canonicalDst = normalized;
                using var write = SessionImports.Write();
                copy.name = Path.GetFileNameWithoutExtension(canonicalDst);
                var created = new CreatedAsset { Path = canonicalDst, Main = copy };
                long mainId = MainFileId(copy);
                created.Objects[copy] = mainId;
                File.WriteAllText(FileOf(canonicalDst), created.Text());
                AssetFiles.Written(created.Objects.Keys);
                ProjectImports.Wrote(canonicalDst);
                if (Native.IsReady)
                {
                    ImportOne(canonicalDst, mainId);
                    InvalidateDependencyHash(existingGuid, canonicalDst);
                }
                if (AssetDatabaseRuntime.LoadedOrNull(existingGuid) is { } replaced)
                {
                    foreach (var old in replaced.Objects.Values)
                    {
                        if (old == null) continue;
                        old.IsPersistentAsset = false;
                        EditorUtility.ClearDirty(old);
                    }
                }
                AssetDatabaseRuntime.Invalidate(existingGuid);
                AssetDatabaseRuntime.ForgetPersistentIds(existingGuid);
                Track(existingGuid, created);
                EditorUtility.ClearDirty(copy);
                extracted = copy;
            }
            else
            {
                CreateAsset(copy, normalized);
                extracted = LoadAssetAtPath<Material>(normalized) ?? copy;
            }
            var importer = AssetImporter.GetAtPath(srcPath);
            if (importer != null)
                importer.AddRemap(id, extracted);
            return "";
        }

        /// <summary>A written asset under its GUID: its main object is the file's from here on,
        /// and the saves keep the file in step with its objects.</summary>
        static void Track(string guid, CreatedAsset created)
        {
            created.File = AssetDatabaseRuntime.Adopt(guid, created.Path, created.Main, created.Objects[created.Main]);
            s_Created[guid] = created;
        }

        /// <summary>CreateAsset past its checks, file write and import, for a file the database
        /// lists under this GUID already (the managed tests, which have no importer).</summary>
        internal static void TrackCreated(string guid, string path, Object asset)
        {
            var created = new CreatedAsset { Path = path, Main = asset };
            created.Objects[asset] = MainFileId(asset);
            Track(guid, created);
        }

        public static void AddObjectToAsset(Object objectToAdd, string path) =>
            AddObjectToAsset(objectToAdd, LoadMainAssetAtPath(Normalize(path)));

        public static void AddObjectToAsset(Object objectToAdd, Object assetObject)
        {
            if (objectToAdd == null) throw new ArgumentNullException(nameof(objectToAdd));
            if (assetObject == null || !assetObject.IsPersistentAsset)
            {
                Debug.LogError("AddObjectToAsset can only be used with an asset already in the project.");
                return;
            }
            if (objectToAdd.IsPersistentAsset)
            {
                Debug.LogError($"Couldn't add object to asset file because the {objectToAdd.GetType().Name} '{objectToAdd.name}' is already an asset at '{GetAssetPath(objectToAdd)}'.");
                return;
            }
            var guid = AssetPathToGUID(GetAssetPath(assetObject));
            if (!s_Created.TryGetValue(guid, out var created) && (created = Adopt(guid)) == null)
            {
                Debug.LogError($"Unbound adds objects only to assets it created in this session, or animator controllers and materials it can write whole: '{GetAssetPath(assetObject)}' is left as it is.");
                return;
            }
            if (!UnityYamlWriter.WritesNew(objectToAdd))
            {
                var reason = Unwritable(objectToAdd);
                Debug.LogError(reason != null
                    ? $"Unbound does not write this {objectToAdd.GetType().Name} yet: {reason}; it is not added to '{created.Path}'."
                    : $"Unbound does not write {objectToAdd.GetType().Name} objects into assets yet: it is not added to '{created.Path}'.");
                return;
            }
            long id;
            do id = System.Random.Shared.NextInt64(long.MinValue, long.MaxValue);
            while (id == 0 || created.Objects.ContainsValue(id));
            created.Objects[objectToAdd] = id;
            AssetDatabaseRuntime.AddObject(created.File, objectToAdd, id);
            created.Added.Add(objectToAdd);
            EditorUtility.SetDirty(objectToAdd);
            created.Unsaved = true;
        }

        /// <summary>An animator controller or a material read from its file that objects are added to:
        /// written whole from its objects from then on, as one CreateAsset made, its documents by
        /// file id (matches the Unity 6000.0.71f1 Editor, tests/projects/scenesave
        /// controller-additions, and a pipeline's version object added to a material,
        /// tests/projects/firstimport); null when that would lose anything of the file (see
        /// <see cref="AdoptionRefusal"/>), or for another kind of asset (unmeasured).</summary>
        static CreatedAsset Adopt(string guid)
        {
            var info = AssetDatabaseRuntime.Info(guid);
            var loaded = AssetDatabaseRuntime.LoadFile(guid);
            if (info == null || loaded == null || info.Kind != "yaml" || string.IsNullOrEmpty(info.File)) return null;
            AssetDatabaseRuntime.ReloadDomainEvictedSubAssets(loaded);
            if (loaded.MainObject is not UnityEditor.Animations.AnimatorController && loaded.MainObject is not Material) return null;
            if (!Editable(info.Path) || IsImmutablePackagePath(info.Path) || !File.Exists(info.File)) return null;
            var stamp = (File.GetLastWriteTimeUtc(info.File), new FileInfo(info.File).Length);
            if (s_Refused.TryGetValue(guid, out var refused) && refused == stamp) return null;
            var text = File.ReadAllText(info.File);
            string reason = AdoptionRefusal(text, loaded.Objects, null);
            CreatedAsset created = null;
            if (reason == null)
            {
                created = new CreatedAsset { Path = info.Path, Main = loaded.MainObject, File = loaded };
                foreach (var pair in loaded.Objects) created.Objects[pair.Value] = pair.Key;
                // Written whole now, the file must keep every reference it has.
                try { reason = AdoptionRefusal(text, loaded.Objects, created.Text()); }
                catch (NotSupportedException e) { reason = e.Message; }
            }
            if (reason != null)
            {
                s_Refused[guid] = stamp;
                Debug.LogWarning($"{Log.DiagnosticPrefix}'{info.Path}' is kept as read, nothing is added to it: {reason}.");
                return null;
            }
            s_Created[guid] = created;
            return created;
        }

        /// <summary>The controllers refused (by their file's time and size, so a changed file is
        /// looked at again).</summary>
        static readonly Dictionary<string, (DateTime, long)> s_Refused = new Dictionary<string, (DateTime, long)>(StringComparer.OrdinalIgnoreCase);

        static readonly System.Text.RegularExpressions.Regex s_Reference = new System.Text.RegularExpressions.Regex(
            @"\{fileID: (-?\d+)(?:, guid: ([0-9a-fA-F]{32}), type: -?\d+)?\}", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>The file's references to objects (none excluded), sorted.</summary>
        static List<string> References(string text)
        {
            var found = new List<string>();
            foreach (System.Text.RegularExpressions.Match m in s_Reference.Matches(text))
                if (m.Groups[1].Value != "0") found.Add(m.Groups[1].Value + ":" + m.Groups[2].Value.ToLowerInvariant());
            found.Sort(StringComparer.Ordinal);
            return found;
        }

        /// <summary>Why a file read as <paramref name="objects"/> cannot be written whole from them,
        /// or null: it is not in Unity's text serialization; a document has no live object (one the
        /// load skipped or a missing script's stand-in, which the Editor keeps); an object is one
        /// Unbound does not write; or, given the file as written whole from them
        /// (<paramref name="written"/>), a reference of the file is not in it (one Unbound cannot
        /// resolve, which the Editor keeps as it is, would be written as none).</summary>
        internal static string AdoptionRefusal(string text, IReadOnlyDictionary<long, Object> objects, string written)
        {
            if (!text.StartsWith(UnityYamlText.Preamble, StringComparison.Ordinal)
                && !text.StartsWith(UnityYamlText.Preamble.Replace("\n", "\r\n"), StringComparison.Ordinal))
                return "it is not in Unity's text serialization";
            var docs = UnityYamlText.Parse(text);
            if (docs.Count != objects.Count) return "Unbound did not read every object of it";
            foreach (var doc in docs)
            {
                if (!objects.TryGetValue(doc.FileId, out var o) || o == null || MissingScripts.IsMissing(o))
                    return "Unbound did not read every object of it";
                if (!UnityYamlWriter.WritesNew(o)) return $"Unbound does not write its {o.GetType().Name} objects";
            }
            if (written != null)
            {
                // The references the whole write would not keep (each counted as often as it occurs).
                var kept = References(written);
                var lost = new List<string>();
                foreach (var reference in References(text))
                    if (!kept.Remove(reference)) lost.Add(reference);
                if (lost.Count > 0)
                    return $"it holds references Unbound cannot write back as they are ({string.Join(", ", lost.Take(3))}{(lost.Count > 3 ? ", ..." : "")})";
            }
            return null;
        }

        /// <summary>Whether objects can be added to the asset: one CreateAsset made, or a controller
        /// read from its file that is written whole from then on.</summary>
        internal static bool AddsObjectsTo(Object assetObject)
        {
            var path = GetAssetPath(assetObject);
            if (path.Length == 0) return false;
            var guid = AssetPathToGUID(path);
            return s_Created.ContainsKey(guid) || Adopt(guid) != null;
        }

        /// <summary>Whether the object was added to an asset that has not been saved since: it is
        /// of the asset at once (path, Contains, LoadAllAssetsAtPath) and dirty, and counts as a
        /// sub-asset from the save on (tests/projects/projectwrites 14.remove.readded.*).</summary>
        static bool AddedUnsaved(Object o)
        {
            foreach (var created in s_Created.Values)
                if (created.Added.Contains(o)) return true;
            return false;
        }

        /// <summary>Whether the asset's main object was taken out and no save gave it another yet:
        /// LoadMainAssetAtPath answers null then (tests/projects/projectwrites
        /// 14.remove.main.mainAsset).</summary>
        static bool MainTakenOut(string path)
        {
            // Only assets made in this session can be so: no lookup for any other project.
            if (s_Created.Count == 0) return false;
            return s_Created.TryGetValue(AssetPathToGUID(path), out var created) && created.MainRemoved;
        }

        /// <summary>Takes an object out of its asset: at once it is an object of no asset, alive
        /// and unchanged, and the asset's listing is without it; the file loses its document with
        /// the next SaveAssets, where references to it are written as none. An object that is no
        /// part of an asset is left alone without a word. The main object can be taken out too:
        /// the asset then has no main object until the save, which makes the first object left
        /// the main one and says when its name is not the file's (matches the Unity 6000.0.71f1
        /// Editor in Edit and Play mode, tests/projects/projectwrites 14.remove). Like
        /// AddObjectToAsset, for the assets CreateAsset made in this session.</summary>
        public static void RemoveObjectFromAsset(Object objectToRemove)
        {
            if (objectToRemove == null) throw new ArgumentNullException(nameof(objectToRemove));
            if (!objectToRemove.IsPersistentAsset) return;
            foreach (var created in s_Created.Values)
            {
                if (!created.Objects.TryGetValue(objectToRemove, out long id)) continue;
                created.Objects.Remove(objectToRemove);
                created.Added.Remove(objectToRemove);
                AssetDatabaseRuntime.RemoveObject(created.File, objectToRemove, id);
                if (ReferenceEquals(created.Main, objectToRemove))
                {
                    created.Main = null;
                    created.MainRemoved = true;
                }
                created.Unsaved = true;
                return;
            }
            Debug.LogError($"Unbound removes objects only from assets it created in this session: '{GetAssetPath(objectToRemove)}' is left as it is.");
        }

        /// <summary>Why a clip Unbound writes cannot be written yet (null otherwise).</summary>
        static string Unwritable(Object o) =>
            o is AnimationClip clip ? AnimationClipFiles.Unwritable(clip)
            : null;

        /// <summary>Whether the object is part of an asset CreateAsset made in this session (one Unbound
        /// writes whole from its objects).</summary>
        internal static bool CreatedThisSession(Object o)
        {
            foreach (var created in s_Created.Values)
                if (created.Objects.ContainsKey(o)) return true;
            return false;
        }

        /// <summary>Whether the asset CreateAsset made at a GUID has changes to save.</summary>
        internal static bool CreatedHasChanges(string guid) => s_Created.TryGetValue(guid, out var created) && Live(created) && HasChanges(created);

        /// <summary>The GUIDs of the assets CreateAsset made that have changes to save (of
        /// <paramref name="only"/>'s asset, of <paramref name="onlyFiles"/>, when given).</summary>
        internal static List<string> CreatedWithChanges(Object only = null, ICollection<string> onlyFiles = null)
        {
            var guids = new List<string>();
            foreach (var pair in s_Created)
            {
                if (only is not null && !pair.Value.Objects.ContainsKey(only)) continue;
                if (onlyFiles != null && !onlyFiles.Contains(pair.Key)) continue;
                if (Live(pair.Value) && HasChanges(pair.Value)) guids.Add(pair.Key);
            }
            return guids;
        }

        internal static bool HasCreated(string guid) => !string.IsNullOrEmpty(guid) && s_Created.ContainsKey(guid);

        internal static List<string> CreatedGuidsForDomain(System.Runtime.Loader.AssemblyLoadContext context)
        {
            var result = new List<string>();
            foreach (var pair in s_Created)
            {
                if (pair.Value == null) continue;
                bool matches = false;
                foreach (var obj in pair.Value.Objects.Keys)
                    if (obj != null && GameDomain.BelongsTo(obj.GetType(), context)) { matches = true; break; }
                if (matches) result.Add(pair.Key);
            }
            return result;
        }

        internal static void RemoveCreatedForDomainReload(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return;
            s_Created.Remove(guid);
            s_Refused.Remove(guid);
        }

        internal static bool IsCreated(string guid) =>
            !string.IsNullOrEmpty(guid) && s_Created.TryGetValue(guid, out var created) && Live(created);

        internal static bool TryCaptureCreated(string guid, out string path, out string yaml, out long mainFileId, out bool unsaved,
            out bool mainRemoved, out List<long> addedFileIds, out List<(long FileId, int DirtyCount)> dirty)
        {
            path = null;
            yaml = null;
            mainFileId = 0;
            unsaved = false;
            mainRemoved = false;
            addedFileIds = null;
            dirty = null;
            if (!s_Created.TryGetValue(guid, out var created) || !Live(created)) return false;
            try { yaml = created.Text(); }
            catch (NotSupportedException e)
            {
                Debug.LogWarning($"Unbound: {created.Path} is not preserved across the Edit-to-Play startup reload: {e.Message}");
                return false;
            }
            path = created.Path;
            mainFileId = created.Main != null && created.Objects.TryGetValue(created.Main, out long mid) ? mid : 0;
            unsaved = created.Unsaved;
            mainRemoved = created.MainRemoved;
            addedFileIds = new List<long>();
            foreach (var added in created.Added)
                if (added != null && created.Objects.TryGetValue(added, out long aid)) addedFileIds.Add(aid);
            dirty = new List<(long, int)>();
            foreach (var pair in created.Objects)
                if (pair.Key != null && EditorUtility.IsDirty(pair.Key))
                    dirty.Add((pair.Value, EditorUtility.GetDirtyCount(pair.Key)));
            return true;
        }

        internal static void RestoreCreated(string guid, string path, LoadedFile file, long mainFileId, bool unsaved,
            bool mainRemoved, IReadOnlyList<long> addedFileIds)
        {
            if (file == null) return;
            Object main = null;
            if (!mainRemoved)
            {
                if (mainFileId != 0 && file.Objects.TryGetValue(mainFileId, out var byId)) main = byId;
                else main = file.MainObject;
            }
            file.MainObject = mainRemoved ? null : main;
            AssetDatabaseRuntime.RecordFileRoles(file);
            var created = new CreatedAsset
            {
                Path = path,
                Main = main,
                File = file,
                Unsaved = unsaved,
                MainRemoved = mainRemoved,
            };
            foreach (var pair in file.Objects)
                if (pair.Value is not null) created.Objects[pair.Value] = pair.Key;
            if (addedFileIds != null)
            {
                foreach (long id in addedFileIds)
                    if (file.Objects.TryGetValue(id, out var o) && o != null) created.Added.Add(o);
            }
            s_Created[guid] = created;
        }

        /// <summary>The asset still has a main object (or one to give it) and its file.</summary>
        static bool Live(CreatedAsset created) => (created.Main != null || created.MainRemoved) && System.IO.File.Exists(FileOf(created.Path));

        /// <summary>Objects added or removed since the file was written, or one of them dirty.</summary>
        static bool HasChanges(CreatedAsset created) => created.Unsaved || created.Objects.Keys.Any(o => o != null && EditorUtility.IsDirty(o));

        /// <summary>The assets CreateAsset made in this session, by GUID.</summary>
        static readonly Dictionary<string, CreatedAsset> s_Created = new Dictionary<string, CreatedAsset>(StringComparer.OrdinalIgnoreCase);

        sealed class CreatedAsset
        {
            internal string Path;
            internal Object Main;
            internal LoadedFile File;
            internal readonly Dictionary<Object, long> Objects = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);
            /// <summary>Objects were added or removed since the file was written.</summary>
            internal bool Unsaved;
            /// <summary>The main object was taken out of the asset (not destroyed): the next save
            /// gives it another.</summary>
            internal bool MainRemoved;
            /// <summary>The objects added since the last save.</summary>
            internal readonly HashSet<Object> Added = new HashSet<Object>(ReferenceEqualityComparer.Instance);

            /// <summary>After the main object was taken out: the object of the lowest file id left
            /// becomes the main one, with a warning when its name is not the file's; false, with an
            /// error, when no object is left (what the Editor writes then, and which of several objects
            /// left it picks, is not measured).</summary>
            internal bool NewMain()
            {
                var left = Objects.Where(p => p.Key != null).OrderBy(p => p.Value).Select(p => p.Key).FirstOrDefault();
                if (left == null)
                {
                    Debug.LogError($"{Log.DiagnosticPrefix}'{Path}' has no object left; it is not saved.");
                    return false;
                }
                Main = left;
                File.MainObject = left;
                AssetDatabaseRuntime.RecordFileRoles(File);
                MainRemoved = false;
                var fileName = System.IO.Path.GetFileNameWithoutExtension(Path);
                if (left.name != fileName) Debug.LogWarning($"Main Object Name '{left.name}' does not match filename '{fileName}'");
                return true;
            }

            internal string Text() =>
                UnityYamlWriter.Write(Objects.Where(p => p.Key != null).OrderBy(p => p.Value).Select(p => p.Key).ToArray(), Objects);
        }

        /// <summary>The saves of the assets CreateAsset made (<see cref="AssetFiles.SaveDirty"/>):
        /// each one with objects added or marked dirty since it was written is written again
        /// (<paramref name="only"/>: the one holding that object).</summary>
        internal static void SaveCreated(Object only = null, ICollection<string> onlyFiles = null)
        {
            foreach (var pair in s_Created.ToList())
            {
                var created = pair.Value;
                if (!Live(created))
                {
                    s_Created.Remove(pair.Key);
                    continue;
                }
                if (only is not null && !created.Objects.ContainsKey(only)) continue;
                if (onlyFiles != null && !onlyFiles.Contains(pair.Key)) continue;
                if (!HasChanges(created)) continue;
                string text;
                try { text = created.Text(); }
                catch (NotSupportedException e)
                {
                    Debug.LogError($"Unbound: {created.Path} is not saved: {e.Message}");
                    continue;
                }
                if (created.MainRemoved && !created.NewMain()) continue;
                SceneFiles.WriteFile(FileOf(created.Path), text);
                created.Unsaved = false;
                created.Added.Clear();
                foreach (var o in created.Objects.Keys) if (o != null) EditorUtility.ClearDirty(o);
                AssetFiles.Written(created.Objects.Keys);
            }
        }
    }
}
