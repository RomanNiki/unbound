using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>
    /// Prefab assets written from the objects Unbound loaded them into, as the Unity 6000.0.71f1
    /// Editor writes them (tests/projects/scenesave prefab-writes, edit, prefab-api): the root is
    /// named after the file, an object keeps its file id, a new one gets a random one, a destroyed
    /// one's document goes, and the documents are in a prefab's order. The scenes and prefabs nesting
    /// it expand it again, and the loaded instances take the change (<see cref="Change"/>).
    /// </summary>
    internal static class PrefabAssets
    {
        static readonly ConditionalWeakTable<LoadedFile, Dictionary<Object, long>> s_Stripped = new ConditionalWeakTable<LoadedFile, Dictionary<Object, long>>();

        /// <summary>The prefabs that were loaded when a prefab their files' nesting reaches was
        /// written in this session (its variants, the prefabs nesting it, and theirs, through every
        /// file of the chain, loaded or not), with that prefab's path: Unbound does not write them
        /// again in the session (<see cref="RefreshDependents"/>, <see cref="Refusal"/>). A prefab
        /// loaded after the write is expanded from the files as they are then and is not marked.</summary>
        static readonly ConditionalWeakTable<LoadedFile, StaleMark> s_StaleSince = new ConditionalWeakTable<LoadedFile, StaleMark>();

        sealed class StaleMark
        {
            /// <summary>The path of the prefab whose write made it stale (the first one).</summary>
            internal string Source;
            /// <summary>Its refresh could not give all of what the Editor's load from its file
            /// gives (<see cref="Refresh"/> said what it kept).</summary>
            internal bool Incomplete;
        }

        /// <summary>The prefabs written in the session whose nesting prefabs the engine could not
        /// be told to expand again: every prefab whose chain reaches one is stale, loaded before or
        /// after.</summary>
        static readonly HashSet<string> s_NotExpandedAgain = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The loaded prefab of an asset path (null: none).</summary>
        internal static LoadedFile FileAt(string assetPath)
        {
            var guid = AssetDatabaseRuntime.LoadedGuidAt(assetPath) ?? AssetDatabase.AssetPathToGUID(assetPath);
            return string.IsNullOrEmpty(guid) ? null : FileOf(guid);
        }

        internal static LoadedFile FileOf(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            var file = AssetDatabaseRuntime.LoadFile(guid);
            return file?.MainObject is GameObject ? file : null;
        }

        /// <summary>Writes the prefab's hierarchy to its file; false, with the reason logged, when
        /// it cannot be written.</summary>
        internal static bool Save(LoadedFile file, HashSet<long> goneInstances = null)
        {
            if (ProjectInfo.ReadOnly)
            {
                Debug.LogError($"Unbound: {file?.Path} is not saved: the project is read-only.");
                return false;
            }
            if (file?.MainObject is not GameObject root || root == null)
            {
                Debug.LogError($"Unbound: {file?.Path} is not saved: the prefab has no root GameObject.");
                return false;
            }
            // A prefab its nesting reaches was written in the session after it was loaded: the Editor
            // loads it again from its file then; Unbound does not, so it does not write it (its
            // objects could hold that prefab's values from before, written as overrides the Editor
            // does not write).
            if (Refused(file)) return false;
            root.m_Name = Path.GetFileNameWithoutExtension(file.Path);
            var known = new HashSet<Object>(ReferenceEqualityComparer.Instance);
            var ids = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);
            foreach (var pair in file.Objects)
                if (pair.Value is not null)
                {
                    known.Add(pair.Value);
                    ids.TryAdd(pair.Value, pair.Key);
                }
            var target = new SceneFiles.WriteTarget
            {
                Path = file.Path, FileIds = ids, StrippedIds = s_Stripped.GetValue(file, _ => new Dictionary<Object, long>(ReferenceEqualityComparer.Instance)),
                Roots = new List<GameObject> { root },
                ReplaceAll = s_Replacing.Contains(file),
                GoneInstances = goneInstances,
            };
            string text;
            try { text = SceneFiles.Write(target); }
            catch (NotSupportedException e)
            {
                Debug.LogError($"Unbound: {file.Path} is not saved: {e.Message}");
                return false;
            }
            if (text == null) return false;
            var preCaptured = CaptureDependentInstanceChanges(file);
            try { SceneFiles.WriteFile(Path.Combine(ProjectInfo.ProjectPath, file.Path), text); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Debug.LogError($"Unbound: {file.Path} is not saved: {e.Message}");
                return false;
            }
            // The file holds its objects now: they are no longer dirty (prefab-dirty-saves *.saved;
            // after SavePrefabAsset and applies, unmeasured).
            foreach (var pair in file.Objects)
                if (pair.Value is not null && !pair.Value.m_Destroyed) EditorUtility.ClearDirty(pair.Value);
            foreach (var pair in ids)
                if (pair.Key is not null && !pair.Key.m_Destroyed) EditorUtility.ClearDirty(pair.Key);
            // New objects are the asset's under the ids they were written with; destroyed ones are gone.
            var removed = new List<long>();
            foreach (var pair in new List<KeyValuePair<long, Object>>(file.Objects))
                if (pair.Value is null || pair.Value.m_Destroyed)
                {
                    file.Objects.Remove(pair.Key);
                    removed.Add(pair.Key);
                }
            foreach (var pair in ids)
                if (pair.Key is not null && !pair.Key.m_Destroyed && !known.Contains(pair.Key)) file.Objects[pair.Value] = pair.Key;
            var remappedIds = new Dictionary<long, long>();
            SyncNewInstanceFileIds(file, root, target.WrittenStrippedIds, removed, remappedIds);
            AssetDatabaseRuntime.RefreshObjects(file, removed);
            if (remappedIds.Count > 0 && !string.IsNullOrEmpty(file.Guid))
                RemapLiveInstanceSourceIds(file.Guid, remappedIds);
            Unbound.Editor.EditorSession.InvalidatePlayModeRamCache();
            if (Native.IsReady)
            {
                try { Native.Call("prefab-written", System.Text.Json.JsonSerializer.Serialize(new { guid = file.Guid })); }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound: {file.Path}: the prefabs nesting it keep their earlier expansion: {e.Message}");
                    if (file.Guid != null) s_NotExpandedAgain.Add(file.Guid);
                }
            }
            if (file.Guid != null)
            {
                s_Nesting.Remove(file.Guid);
                PrefabUtility.InvalidateAssetKind(file.Guid);
            }
            RefreshDependents(file, preCaptured);
            return true;
        }

        /// <summary>Matches <c>alloc_instance_id</c> in <c>unbound-scene/src/flatten.rs</c>:
        /// uses <c>(instanceId ^ sourceId) &amp; long.MaxValue</c> when nonzero and unused, else a
        /// deterministic SplitMix64 (Steele, Lea, Flood, OOPSLA 2014) fallback avoiding collisions.</summary>
        internal static long AllocInstanceId(long instanceId, long sourceId, HashSet<long> used)
        {
            long preferred = (instanceId ^ sourceId) & long.MaxValue;
            if (preferred != 0 && used.Add(preferred)) return preferred;
            const ulong gamma = 0x9e37_79b9_7f4a_7c15UL;
            const ulong mul1 = 0xbf58_476d_1ce4_e5b9UL;
            const ulong mul2 = 0x94d0_49bb_1331_11ebUL;
            ulong state = unchecked((ulong)instanceId * gamma) ^ unchecked((ulong)sourceId * mul1);
            while (true)
            {
                state = unchecked(state + gamma);
                ulong z = state;
                z = unchecked((z ^ (z >> 30)) * mul1);
                z = unchecked((z ^ (z >> 27)) * mul2);
                z ^= z >> 31;
                long candidate = unchecked((long)z) & long.MaxValue;
                if (candidate != 0 && used.Add(candidate)) return candidate;
            }
        }

        /// <summary>When a saved prefab holds PrefabInstances whose objects were linked with newly
        /// assigned instance file IDs (e.g. overwriting a regular prefab with a variant or adding a
        /// nested instance), ensures <paramref name="file"/>'s Objects map matches the flattened file
        /// IDs the engine produces on reload: emitted stripped stand-in ID if any, else
        /// <c>(instanceFileId ^ sourceFileId) &amp; long.MaxValue</c> (with collision-avoiding
        /// fallback). Records every evicted file ID in <paramref name="removed"/> and surviving
        /// object remappings in <paramref name="remappedIds"/>.</summary>
        internal static void SyncNewInstanceFileIds(LoadedFile file, GameObject root, Dictionary<Object, long> writtenStrippedIds,
            List<long> removed, Dictionary<long, long> remappedIds)
        {
            var allObjects = HierarchyObjects(root);
            var liveSet = new HashSet<Object>(allObjects, ReferenceEqualityComparer.Instance);
            var existingByObj = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);
            var usedIds = new HashSet<long>();
            foreach (var pair in file.Objects)
            {
                if (pair.Value is null) continue;
                existingByObj[pair.Value] = pair.Key;
                // Stale objects about to be evicted must not reserve IDs that will not be written.
                if (pair.Value is GameObject or Component && !liveSet.Contains(pair.Value)) continue;
                var objLink = PrefabLinks.Of(pair.Value);
                if (objLink?.Instance == null || objLink.Instance.FileId == 0 || objLink.SourceFileId == 0)
                    usedIds.Add(pair.Key);
            }
            if (writtenStrippedIds != null)
            {
                foreach (var sid in writtenStrippedIds.Values)
                    if (sid != 0) usedIds.Add(sid);
            }
            // Match SceneFiles.PrefabOrder / unbound-scene flattening: allocate in ascending
            // PrefabInstance FileId order, preserving hierarchy order within each instance.
            var linked = new List<(long InstanceId, int Order, Object Obj, long SourceId)>();
            for (int i = 0; i < allObjects.Count; i++)
            {
                var o = allObjects[i];
                if (o == null || o.m_Destroyed) continue;
                var link = PrefabLinks.Of(o);
                if (link?.Instance == null || link.Instance.FileId == 0) continue;
                usedIds.Add(link.Instance.FileId);
                if (link.SourceFileId != 0)
                    linked.Add((link.Instance.FileId, i, o, link.SourceFileId));
            }
            linked.Sort((a, b) =>
            {
                int c = a.InstanceId.CompareTo(b.InstanceId);
                return c != 0 ? c : a.Order.CompareTo(b.Order);
            });
            var reassigned = new List<(Object Obj, long Current, bool HasCurrent, long Expected)>();
            foreach (var item in linked)
            {
                long expected = writtenStrippedIds != null && writtenStrippedIds.TryGetValue(item.Obj, out var sid) && sid != 0
                    ? sid
                    : AllocInstanceId(item.InstanceId, item.SourceId, usedIds);
                bool hasCurrent = existingByObj.TryGetValue(item.Obj, out var current);
                if (hasCurrent && current == expected) continue;
                reassigned.Add((item.Obj, current, hasCurrent, expected));
            }
            if (reassigned.Count > 0)
            {
                // Two-phase update so removing one object's old ID never evicts another object
                // moving into that same ID.
                foreach (var entry in reassigned)
                {
                    if (entry.HasCurrent && file.Objects.TryGetValue(entry.Current, out var holder) && ReferenceEquals(holder, entry.Obj))
                        file.Objects.Remove(entry.Current);
                }
                foreach (var entry in reassigned)
                {
                    file.Objects[entry.Expected] = entry.Obj;
                    if (entry.HasCurrent) remappedIds[entry.Current] = entry.Expected;
                }
                foreach (var entry in reassigned)
                {
                    if (entry.HasCurrent && !file.Objects.ContainsKey(entry.Current))
                        removed.Add(entry.Current);
                }
                foreach (var pair in new List<KeyValuePair<long, Object>>(file.Objects))
                    if (pair.Value is GameObject or Component && !liveSet.Contains(pair.Value))
                    {
                        file.Objects.Remove(pair.Key);
                        removed.Add(pair.Key);
                    }
            }
        }

        /// <summary>Updates <see cref="PrefabLink.SourceFileId"/>, stored modification targets, and
        /// reference-object keys on live instances of <paramref name="assetGuid"/> when surviving
        /// objects in that prefab changed file IDs (e.g. a Regular prefab overwritten as a Variant).</summary>
        static void RemapLiveInstanceSourceIds(string assetGuid, Dictionary<long, long> remappedIds)
        {
            foreach (var (data, root) in PrefabInstances.InstancesOf(assetGuid))
            {
                foreach (var o in PrefabInstances.ObjectsOf(data, root))
                {
                    var link = PrefabLinks.Of(o);
                    if (link != null && link.Instance == data
                        && string.Equals(link.SourceGuid ?? data.SourceGuid, assetGuid, StringComparison.OrdinalIgnoreCase)
                        && remappedIds.TryGetValue(link.SourceFileId, out var newId))
                        link.SourceFileId = newId;
                }
                for (int i = 0; i < data.Stored.Count; i++)
                {
                    var m = data.Stored[i];
                    var mGuid = m.Target.Guid ?? data.SourceGuid;
                    if (!m.Target.IsNull && string.Equals(mGuid, assetGuid, StringComparison.OrdinalIgnoreCase)
                        && remappedIds.TryGetValue(m.Target.FileId, out var newId))
                    {
                        data.Stored[i] = (new ObjectRef(newId, m.Target.Guid, m.Target.Type), m.Path, m.Value, m.Reference);
                        data.Edited = true;
                    }
                }
                if (data.ReferenceObjects.Count > 0)
                {
                    var updated = new Dictionary<(long, string), Object>();
                    foreach (var kv in data.ReferenceObjects)
                    {
                        long targetId = remappedIds.TryGetValue(kv.Key.TargetFileId, out var newId) ? newId : kv.Key.TargetFileId;
                        updated[(targetId, kv.Key.Path)] = kv.Value;
                    }
                    data.ReferenceObjects.Clear();
                    foreach (var kv in updated) data.ReferenceObjects[kv.Key] = kv.Value;
                }
                for (int i = 0; i < data.RemovedGameObjectRefs.Count; i++)
                {
                    var r = data.RemovedGameObjectRefs[i];
                    var rGuid = r.Guid ?? data.SourceGuid;
                    if (!r.IsNull && string.Equals(rGuid, assetGuid, StringComparison.OrdinalIgnoreCase)
                        && remappedIds.TryGetValue(r.FileId, out var newId))
                        data.RemovedGameObjectRefs[i] = new ObjectRef(newId, r.Guid, r.Type);
                }
                if (data.ConflictDroppedSources != null && data.ConflictDroppedSources.Count > 0)
                {
                    var remappedDropped = new HashSet<(GameObject Owner, long SourceFileId)>();
                    foreach (var entry in data.ConflictDroppedSources)
                    {
                        long fid = remappedIds.TryGetValue(entry.SourceFileId, out var newId) ? newId : entry.SourceFileId;
                        remappedDropped.Add((entry.Owner, fid));
                    }
                    data.ConflictDroppedSources = remappedDropped;
                }
            }
        }

        /// <summary>Why a loaded prefab is not written in this session (null: it is): a prefab its
        /// nesting reaches was written after it was loaded (the Editor loads it again from its file;
        /// what Unbound holds of it may not be that), or a prefab of its chain is held as it could
        /// not be refreshed in full (<see cref="Refresh"/>): its instances' overrides are taken
        /// against that prefab's objects. Every prefab write checks it before it changes anything:
        /// SaveAssets, SaveAssetIfDirty, SavePrefabAsset, applies and their undo, a prefab's
        /// contents saved, a hierarchy saved over a prefab.</summary>
        internal static string Refusal(LoadedFile file)
        {
            if (file == null) return null;
            // A prefab a hierarchy is being written over was judged before its objects were
            // replaced (<see cref="ReplaceRefusal"/>): what it holds then is the hierarchy's.
            if (s_Replacing.Contains(file)) return null;
            if (s_StaleSince.TryGetValue(file, out var mark))
                return $"{mark.Source}, which it holds instances of, was saved in this session";
            return file.Guid == null ? null : ChainRefusal(Chain(file.Guid));
        }

        /// <summary>The prefabs a hierarchy is being written over (<see cref="PrefabContents.Replace"/>).</summary>
        static readonly HashSet<LoadedFile> s_Replacing = new HashSet<LoadedFile>(ReferenceEqualityComparer.Instance);

        /// <summary>Why a prefab holding instances of the prefabs <paramref name="chain"/> names is
        /// not written (null: it is).</summary>
        internal static string ChainRefusal(ICollection<string> chain)
        {
            foreach (var guid in chain)
            {
                if (s_NotExpandedAgain.Contains(guid))
                    return $"{AssetDatabase.GUIDToAssetPath(guid)}, which it holds instances of, was saved in this session and the engine still expands it as it was";
                if (AssetDatabaseRuntime.LoadedOrNull(guid) is LoadedFile held && s_StaleSince.TryGetValue(held, out var heldMark) && heldMark.Incomplete)
                    return $"{held.Path}, which it holds instances of, is held as it was before {heldMark.Source} was saved in this session";
            }
            return null;
        }

        /// <summary>Why a new prefab file holding <paramref name="source"/>'s instances is not
        /// written (null: it is): as <see cref="Refusal"/> for the prefabs they come from.</summary>
        internal static string CreateRefusal(GameObject source)
        {
            var chain = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in source.GetComponentsInChildren<Transform>(true))
                if (PrefabLinks.Of(t.m_GameObject)?.Instance is PrefabInstanceData data && data.SourceGuid != null && chain.Add(data.SourceGuid))
                    chain.UnionWith(Chain(data.SourceGuid));
            return ChainRefusal(chain);
        }

        /// <summary>Why a hierarchy is not written over a prefab (null: it is): as
        /// <see cref="CreateRefusal"/> for the prefabs the hierarchy holds and for the prefab the
        /// target's root comes from (a variant's root keeps its base), which is what the prefab holds
        /// once its objects are the hierarchy's; its file's nesting is the one it is leaving.</summary>
        internal static string ReplaceRefusal(GameObject hierarchy, LoadedFile file)
        {
            if (CreateRefusal(hierarchy) is string reason) return reason;
            if (file.MainObject is GameObject root && PrefabLinks.Of(root)?.Instance?.SourceGuid is string source)
            {
                var chain = Chain(source);
                chain.Add(source);
                return ChainRefusal(chain);
            }
            return null;
        }

        /// <summary>Writes a prefab whose objects a hierarchy replaced (<see cref="PrefabContents.Replace"/>),
        /// judged before by <see cref="ReplaceRefusal"/>: it holds nothing from before, so it is no
        /// longer stale, and its save is not judged again by the file it is leaving.</summary>
        internal static bool CommitReplaced(Change change, Action<List<GameObject>> beforeUpdated = null)
        {
            s_StaleSince.Remove(change.File);
            s_Stripped.Remove(change.File);
            s_Replacing.Add(change.File);
            try { return change.Commit(() => s_Replacing.Remove(change.File), beforeUpdated); }
            finally { s_Replacing.Remove(change.File); }
        }

        /// <summary>Says a write is refused (<see cref="Refusal"/>); true when it is.</summary>
        internal static bool Refused(LoadedFile file, string path = null)
        {
            if (Refusal(file) is not string reason) return false;
            Debug.LogWarning($"Unbound: {path ?? file.Path} is not saved: {reason}, and Unbound does not write a prefab after a prefab it holds was saved (the Editor loads it again); its changes since are not saved either.");
            return true;
        }

        /// <summary>Before <paramref name="written"/> is overwritten on disk, captures live scene
        /// instances of loaded dependent prefabs against each dependent's pre-save disk expansion so
        /// unsaved edits on stripped variant/nested objects cannot create phantom scene overrides.</summary>
        static Dictionary<LoadedFile, Change> CaptureDependentInstanceChanges(LoadedFile written)
        {
            if (!Compat.DependentPrefabReloadMeasured) return null;
            if (!Native.IsReady || string.IsNullOrEmpty(written?.Guid)) return null;
            if (s_NotExpandedAgain.Contains(written.Guid) || HierarchyPostprocessing.Prefabs) return null;
            var chains = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> ChainOf(string guid)
            {
                if (!chains.TryGetValue(guid, out var chain)) chains[guid] = chain = Chain(guid);
                return chain;
            }
            Dictionary<LoadedFile, Change> captured = null;
            foreach (var dependent in AssetDatabaseRuntime.LoadedFiles())
            {
                if (dependent?.Guid == null || string.Equals(dependent.Guid, written.Guid, StringComparison.OrdinalIgnoreCase)) continue;
                if (dependent.MainObject is not GameObject root || root == null) continue;
                if (dependent.Path == null || !dependent.Path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) continue;
                if (!ChainOf(dependent.Guid).Contains(written.Guid)) continue;
                if (!CanReloadFromDisk(dependent, written, ChainOf)) continue;
                if (PrefabInstances.InstancesOf(dependent.Guid).Count == 0) continue;
                var filePath = FilePathOf(dependent.Guid);
                if (filePath == null || !File.Exists(filePath)) continue;
                var (preFresh, registered) = AssetDatabaseRuntime.ReadFileAgain(dependent.Guid, suppressCallbacks: true);
                if (preFresh == null) continue;
                try
                {
                    captured ??= new Dictionary<LoadedFile, Change>(ReferenceEqualityComparer.Instance);
                    captured[dependent] = new Change(dependent, PreSaveValues(preFresh, dependent));
                }
                finally
                {
                    AssetDatabaseRuntime.DestroyFresh(preFresh, registered);
                }
            }
            return captured;
        }

        /// <summary>Baseline values for a dependent prefab's live scene instances taken from its
        /// pre-save disk expansion (remapping internal object references to the kept objects).</summary>
        static Func<Object, ValueReferences, Dictionary<string, YText>> PreSaveValues(LoadedFile preFresh, LoadedFile dependent)
        {
            var fallback = FileValues(dependent);
            var depToPre = new Dictionary<Object, Object>(ReferenceEqualityComparer.Instance);
            var preToDep = new Dictionary<Object, Object>(ReferenceEqualityComparer.Instance);
            foreach (var pair in dependent.Objects)
                if (pair.Value != null && preFresh.Objects.TryGetValue(pair.Key, out var preObj)
                    && preObj != null && !preObj.m_Destroyed && preObj.GetType() == pair.Value.GetType())
                {
                    depToPre[pair.Value] = preObj;
                    preToDep[preObj] = pair.Value;
                }
            Object ToDep(Object x) => x != null && preToDep.TryGetValue(x, out var mapped) ? mapped : x;
            return (source, refs) =>
            {
                if (depToPre.TryGetValue(source, out var preObj) && !preObj.m_Destroyed)
                    return PrefabValues.ByPath(PrefabValues.Flatten(PrefabValues.Fields(preObj, ToDep, refs)));
                return fallback(source);
            };
        }

        /// <summary>
        /// The loaded prefabs whose nesting reaches <paramref name="written"/> through the files (its
        /// variants, the prefabs nesting it, then theirs, by every path, the prefabs between loaded or
        /// not) take it as it was written for what is read of them, as the Editor loads them again
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/prefabreload and
        /// tests/projects/scenesave prefab-dirty-saves): on measured families they reload from disk
        /// into their kept objects; when disk reload is unavailable or unmeasured, each of their
        /// instances that holds it takes the modifications its file has now and its source's values
        /// with a stale-refusal fallback (<see cref="Save"/>, with a warning).
        /// </summary>
        static void RefreshDependents(LoadedFile written, Dictionary<LoadedFile, Change> preCaptured = null)
        {
            if (written.Guid == null) return;
            var chains = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> ChainOf(string guid)
            {
                if (!chains.TryGetValue(guid, out var chain)) chains[guid] = chain = Chain(guid);
                return chain;
            }
            var affected = new List<(string Guid, string Path)>();
            var byGuid = new Dictionary<string, LoadedFile>(StringComparer.OrdinalIgnoreCase);
            foreach (var dependent in AssetDatabaseRuntime.LoadedFiles())
            {
                if (dependent?.Guid == null || string.Equals(dependent.Guid, written.Guid, StringComparison.OrdinalIgnoreCase)) continue;
                if (dependent.MainObject is not GameObject root || root == null) continue;
                if (dependent.Path == null || !dependent.Path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) continue;
                if (!ChainOf(dependent.Guid).Contains(written.Guid)) continue;
                if (!s_StaleSince.TryGetValue(dependent, out _)) s_StaleSince.AddOrUpdate(dependent, new StaleMark { Source = written.Path });
                affected.Add((dependent.Guid, dependent.Path));
                byGuid[dependent.Guid] = dependent;
            }
            // The prefabs a dependent holds are refreshed before it, so it merges with them as they
            // now are. Reload each dependent from disk into its kept objects where possible (matches
            // the Unity 6000.0.71f1 Editor, tests/projects/prefabreload); fall back to in-place
            // refresh with stale refusal when disk re-expansion is unavailable.
            foreach (var guid in SourcesFirst(affected, ChainOf))
            {
                var dependent = byGuid[guid];
                Change pre = null;
                preCaptured?.TryGetValue(dependent, out pre);
                if (!TryReloadFromDisk(dependent, written, ChainOf, pre))
                    Refresh(dependent, written, ChainOf);
            }
        }

        /// <summary>Whether <paramref name="dependent"/> is eligible for in-place disk reload on
        /// the current release family and session state (false for unmeasured families, open
        /// <see cref="PrefabContents"/> sessions, active <c>OnPostprocessPrefab</c> hooks, or
        /// non-re-expanded sources, which fall back to <see cref="Refresh"/> with loud refusal).</summary>
        internal static bool CanReloadFromDisk(LoadedFile dependent, LoadedFile written, Func<string, HashSet<string>> chainOf)
        {
            if (!Compat.DependentPrefabReloadMeasured)
                return false;
            if (dependent == null || string.IsNullOrEmpty(dependent.Guid) || string.IsNullOrEmpty(dependent.Path))
                return false;
            // Open LoadPrefabContents / PrefabStage sessions reload the asset cleanly on 6000.0
            // (matches the Unity 6000.0.71f1 Editor, tests/projects/prefabstructuralsaves); on
            // unmeasured families keep fallback refresh so PrefabContents.Save refuses loudly.
            if (!Compat.PrefabStructuralSavesMeasured && PrefabContents.HasOpen(dependent))
                return false;
            // OnPostprocessPrefab during dependent reload is unmeasured: keep fallback refresh + warning.
            if (HierarchyPostprocessing.Prefabs)
                return false;
            if (written?.Guid != null && s_NotExpandedAgain.Contains(written.Guid))
                return false;
            if (chainOf != null)
                foreach (var g in chainOf(dependent.Guid))
                    if (s_NotExpandedAgain.Contains(g)) return false;
            return true;
        }

        /// <summary>Reloads a loaded dependent prefab from its file on disk after a prefab it nests
        /// or derives from was saved (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/prefabreload, tests/projects/scenesave prefab-dirty-saves): file-id-matched
        /// objects keep their identity, unsaved edits and added components revert, structural changes
        /// in the saved prefab propagate, PrefabLinks are refreshed, dirty flags clear, live scene
        /// instances merge while preserving their own overrides, and the dependent remains saveable.</summary>
        static bool TryReloadFromDisk(LoadedFile dependent, LoadedFile written, Func<string, HashSet<string>> chainOf, Change preCaptured = null)
        {
            if (!CanReloadFromDisk(dependent, written, chainOf) || !Native.IsReady)
                return false;
            var filePath = FilePathOf(dependent.Guid);
            if (filePath == null || !File.Exists(filePath))
                return false;
            if (dependent.MainObject is not GameObject root || root == null)
                return false;

            var (fresh, registered) = AssetDatabaseRuntime.ReadFileAgain(dependent.Guid, suppressCallbacks: true);
            if (fresh == null) return false;
            try
            {
                return ApplyReloadedFile(dependent, fresh, preCaptured);
            }
            finally
            {
                AssetDatabaseRuntime.DestroyFresh(fresh, registered);
            }
        }

        /// <summary>Syncs a freshly loaded expansion of <paramref name="dependent"/> into its kept
        /// objects in place: preserves file-id-matched identities, reverts unsaved edits/components,
        /// propagates structural changes, remaps PrefabLinks and ConflictDroppedSources owners,
        /// updates AssetDatabaseRuntime object registrations, clears dirty flags and stale refusal,
        /// and merges live scene instances.</summary>
        internal static bool ApplyReloadedFile(LoadedFile dependent, LoadedFile fresh, Change preCaptured = null)
        {
            if (dependent?.MainObject is not GameObject root || root == null)
                return false;
            if (fresh?.MainObject is not GameObject freshRoot || freshRoot == null)
                return false;
            if (freshRoot.m_Transform == null || root.m_Transform == null
                || freshRoot.m_Transform.GetType() != root.m_Transform.GetType())
                return false;
            // Embedded non-GameObject, non-Component sub-assets (e.g. Material/Mesh/ScriptableObject
            // added to a .prefab via AddObjectToAsset) are unmeasured: fall back to Refresh + refusal.
            foreach (var o in dependent.Objects.Values)
                if (o != null && !o.m_Destroyed && o is not GameObject && o is not Component)
                    return false;
            foreach (var o in fresh.Objects.Values)
                if (o != null && !o.m_Destroyed && o is not GameObject && o is not Component)
                    return false;

            var change = preCaptured ?? new Change(dependent, FileValues(dependent));

            var map = new Dictionary<Object, Object>(ReferenceEqualityComparer.Instance);
            foreach (var pair in fresh.Objects)
            {
                var freshObj = pair.Value;
                if (freshObj == null || freshObj.m_Destroyed) continue;
                if (dependent.Objects.TryGetValue(pair.Key, out var oldObj)
                    && oldObj != null && !oldObj.m_Destroyed
                    && oldObj.GetType() == freshObj.GetType())
                {
                    if (freshObj is GameObject fgo && oldObj is GameObject ogo
                        && (fgo.m_Transform == null || ogo.m_Transform == null || fgo.m_Transform.GetType() != ogo.m_Transform.GetType()))
                        continue;
                    map[freshObj] = oldObj;
                }
            }
            map[freshRoot] = root;
            map[freshRoot.m_Transform] = root.m_Transform;
            // Drop mapped components whose owning GameObject did not map to their current owner.
            var drop = new List<Object>();
            foreach (var pair in map)
            {
                if (pair.Key is Component fc && pair.Value is Component oc)
                {
                    if (fc.m_GameObject == null || !map.TryGetValue(fc.m_GameObject, out var mappedGo)
                        || !ReferenceEquals(mappedGo, oc.m_GameObject))
                        drop.Add(pair.Key);
                }
            }
            foreach (var k in drop) map.Remove(k);

            using (PrefabRecordTiming.QuietScope.Begin())
            using (EditorUtility.SuppressSetterDirtyScope.Begin())
                PrefabContents.Sync(freshRoot, root, map, change.Refs);

            foreach (var pair in map)
                if (pair.Key != null && pair.Value != null && !pair.Value.m_Destroyed)
                    pair.Value.SetHideFlagsQuietly(pair.Key.HideFlagsNoThrow);
            dependent.PostprocessAnswer = fresh.PostprocessAnswer;

            // Refresh PrefabLinks on the reloaded hierarchy from fresh (remapping ConflictDroppedSources owners).
            foreach (var o in HierarchyObjects(root)) PrefabLinks.Unlink(o);
            var remappedInstances = new HashSet<PrefabInstanceData>(ReferenceEqualityComparer.Instance);
            foreach (var pair in map)
            {
                if (pair.Key == null || pair.Value == null || pair.Value.m_Destroyed) continue;
                if (PrefabLinks.Of(pair.Key) is PrefabLink freshLink)
                {
                    var inst = freshLink.Instance;
                    if (inst != null && remappedInstances.Add(inst) && inst.ConflictDroppedSources != null)
                    {
                        var remapped = new HashSet<(GameObject Owner, long SourceFileId)>();
                        foreach (var entry in inst.ConflictDroppedSources)
                            if (entry.Owner != null && map.TryGetValue(entry.Owner, out var mappedOwner)
                                && mappedOwner is GameObject go && !go.m_Destroyed)
                                remapped.Add((go, entry.SourceFileId));
                        inst.ConflictDroppedSources = remapped;
                    }
                    PrefabLinks.Set(pair.Value, new PrefabLink
                    {
                        SourceGuid = freshLink.SourceGuid,
                        SourceFileId = freshLink.SourceFileId,
                        Instance = inst,
                    });
                }
            }

            // Update dependent.Objects and AssetDatabaseRuntime registrations.
            var oldIds = new List<long>(dependent.Objects.Keys);
            dependent.Objects.Clear();
            foreach (var pair in fresh.Objects)
                if (pair.Value != null && map.TryGetValue(pair.Value, out var target)
                    && target != null && !target.m_Destroyed)
                    dependent.Objects[pair.Key] = target;
            var removed = new List<long>();
            foreach (var id in oldIds)
                if (!dependent.Objects.ContainsKey(id)) removed.Add(id);
            AssetDatabaseRuntime.RefreshObjects(dependent, removed);
            s_Stripped.Remove(dependent);
            if (dependent.Guid != null)
            {
                s_Nesting.Remove(dependent.Guid);
                PrefabUtility.InvalidateAssetKind(dependent.Guid);
            }
            s_StaleSince.Remove(dependent);
            PrefabContents.RebindAsset(dependent);

            foreach (var o in HierarchyObjects(root)) EditorUtility.ClearDirty(o);
            foreach (var o in dependent.Objects.Values)
                if (o is not null && !o.m_Destroyed) EditorUtility.ClearDirty(o);

            change.MergeInstances();
            return true;
        }

        /// <summary>One dependent's refresh (<see cref="RefreshDependents"/>).</summary>
        static void Refresh(LoadedFile dependent, LoadedFile written, Func<string, HashSet<string>> chainOf)
        {
            var root = (GameObject)dependent.MainObject;
            var holding = new List<(PrefabInstanceData Data, GameObject Root)>();
            foreach (var (data, instanceRoot) in InstancesIn(root))
                if (string.Equals(data.SourceGuid, written.Guid, StringComparison.OrdinalIgnoreCase) || chainOf(data.SourceGuid).Contains(written.Guid))
                    holding.Add((data, instanceRoot));
            var saved = new HashSet<Object>(ReferenceEqualityComparer.Instance);
            foreach (var o in dependent.Objects.Values) if (o is not null) saved.Add(o);
            var fileInstances = FileInstances(dependent.Guid);
            // What the Editor's load from the file drops and a refresh would keep: objects added and
            // not saved (not those an instance's merge made, nor those the import's postprocessors
            // added, which are never saved), instances not saved, unsaved changes outside the
            // instances it merges.
            int unsavedObjects = 0;
            bool unsavedChanges = false;
            var merged = new HashSet<Object>(ReferenceEqualityComparer.Instance);
            var unsavedInstances = new List<string>();
            var kept = new List<string>();
            foreach (var (data, instanceRoot) in holding)
            {
                if (data.FileId == 0 || fileInstances == null || !fileInstances.ContainsKey(data.FileId)) unsavedInstances.Add(instanceRoot.name);
                else if (fileInstances[data.FileId].RemovedGameObjects > 0) kept.Add(instanceRoot.name);
                else foreach (var o in PrefabInstances.ObjectsOf(data, instanceRoot)) merged.Add(o);
            }
            foreach (var o in HierarchyObjects(root))
            {
                if ((o.HideFlagsNoThrow & HideFlags.DontSaveInEditor) != 0) continue;
                if (!saved.Contains(o))
                {
                    if (PrefabLinks.Of(o)?.Instance is not PrefabInstanceData linked || linked.FileId == 0) unsavedObjects++;
                }
                else if (!merged.Contains(o) && EditorUtility.IsDirty(o)) unsavedChanges = true;
            }
            var change = new Change(dependent);
            var refs = new ValueReferences();
            foreach (var (data, instanceRoot) in holding)
            {
                if (data.FileId == 0 || fileInstances == null || !fileInstances.TryGetValue(data.FileId, out var fromFile) || fromFile.RemovedGameObjects > 0) continue;
                // The modifications its file has now (an override written earlier in the session
                // included), as the Editor loads them; its unsaved ones are dropped.
                data.Stored.Clear();
                data.Stored.AddRange(fromFile.Stored);
                data.ReferenceObjects.Clear();
                data.Edited = false;
                data.RemovedGameObjectRefs.Clear();
                data.RemovedGameObjectRefs.AddRange(fromFile.Data.RemovedGameObjectRefs);
                var snapshot = PrefabInstances.Capture(data, refs, liveDifferences: false, root: instanceRoot);
                // The components it removes are those its file lists (a component the saved prefab
                // gained is made, one removed and not saved comes back).
                snapshot.Removed.RemoveWhere(c => !fromFile.RemovesComponent(c));
                PrefabInstances.Merge(data, snapshot, instanceRoot);
            }
            foreach (var o in HierarchyObjects(root)) EditorUtility.ClearDirty(o);
            foreach (var o in dependent.Objects.Values)
                if (o is not null && !o.m_Destroyed) EditorUtility.ClearDirty(o);
            // Its scene instances follow it as it is held, what the refresh kept included (the Editor's
            // follow the prefab as loaded from its file: unmeasured, said in the warnings below).
            change.MergeInstances();
            if (kept.Count > 0 || unsavedInstances.Count > 0 || unsavedObjects > 0 || unsavedChanges)
                if (s_StaleSince.TryGetValue(dependent, out var mark)) mark.Incomplete = true;
            if (kept.Count > 0)
                Debug.LogWarning($"Unbound: {dependent.Path} keeps the objects of its instance{(kept.Count > 1 ? "s" : "")} {string.Join(", ", kept)} as they are after {written.Path} was saved: their file removes GameObjects from them, which Unbound does not take again, so what is read of them does not take the saved prefab, as the Editor's load of {dependent.Path} from its file does.");
            if (unsavedInstances.Count > 0)
                Debug.LogWarning($"Unbound: {dependent.Path} keeps its instance{(unsavedInstances.Count > 1 ? "s" : "")} {string.Join(", ", unsavedInstances)}, not saved, as {(unsavedInstances.Count > 1 ? "they are" : "it is")} after {written.Path} was saved; the Editor loads {dependent.Path} again from its file, without {(unsavedInstances.Count > 1 ? "them" : "it")}.");
            if (unsavedObjects > 0)
                Debug.LogWarning($"Unbound: {dependent.Path} keeps {unsavedObjects} object{(unsavedObjects > 1 ? "s" : "")} added to it and not saved after {written.Path} was saved; the Editor loads {dependent.Path} again from its file, without them.");
            if (unsavedChanges)
                Debug.LogWarning($"Unbound: {dependent.Path} keeps its unsaved changes for what is read after {written.Path} was saved; the Editor loads {dependent.Path} again from its file, without them.");
        }

        /// <summary>The GameObjects and components of a prefab asset's hierarchy.</summary>
        static List<Object> HierarchyObjects(GameObject root)
        {
            var list = new List<Object>();
            void Walk(Transform t)
            {
                var go = t.m_GameObject;
                list.Add(go);
                foreach (var c in go.m_Components) if (c is not null && !c.m_Destroyed) list.Add(c);
                foreach (var child in t.m_Children) Walk(child);
            }
            Walk(root.transform);
            return list;
        }

        /// <summary>The prefabs whose instances a loaded prefab holds (its base, the prefabs it
        /// nests), by GUID, as its objects link them now (instances added in the session too).</summary>
        internal static HashSet<string> SourcesHeld(LoadedFile file)
        {
            var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (file?.MainObject is not GameObject root || root == null) return sources;
            foreach (var (data, _) in InstancesIn(root)) sources.Add(data.SourceGuid);
            return sources;
        }

        /// <summary>The prefabs a prefab holds instances of directly: those its file's
        /// PrefabInstance documents name (the nesting the engine expands), and, while it is loaded,
        /// those its objects link (<see cref="SourcesHeld"/>).</summary>
        internal static HashSet<string> HeldSources(string guid)
        {
            var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (FileInstances(guid) is { } instances)
                foreach (var data in instances.Values)
                    if (data.SourceGuid != null) sources.Add(data.SourceGuid);
            if (AssetDatabaseRuntime.LoadedOrNull(guid) is LoadedFile loaded) sources.UnionWith(SourcesHeld(loaded));
            sources.Remove(guid);
            return sources;
        }

        /// <summary>Every prefab a prefab's nesting reaches (<see cref="HeldSources"/>, then theirs),
        /// through files whether or not they are loaded.</summary>
        internal static HashSet<string> Chain(string guid)
        {
            var chain = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>();
            pending.Push(guid);
            while (pending.Count > 0)
                foreach (var held in HeldSources(pending.Pop()))
                    if (!string.Equals(held, guid, StringComparison.OrdinalIgnoreCase) && chain.Add(held)) pending.Push(held);
            return chain;
        }

        /// <summary>A PrefabInstance document of a prefab's file: its source, modifications and the
        /// source components it removes.</summary>
        internal sealed class FileInstance
        {
            internal readonly PrefabInstanceData Data;
            readonly HashSet<(string Guid, long FileId)> m_RemovedComponents = new HashSet<(string, long)>();

            internal FileInstance(PrefabInstanceData data, YText body)
            {
                Data = data;
                foreach (var r in body.Get("m_Modification")?.Get("m_RemovedComponents")?.Items ?? new List<YText>())
                    m_RemovedComponents.Add(((r.Get("guid")?.Text ?? data.SourceGuid ?? "").ToLowerInvariant(), SceneFiles.ParseFileId(r)));
            }

            internal long FileId { get => Data.FileId; set => Data.FileId = value; }
            internal string SourceGuid => Data.SourceGuid;
            internal int RemovedGameObjects => Data.RemovedGameObjects;
            internal List<(ObjectRef Target, string Path, string Value, ObjectRef Reference)> Stored => Data.Stored;

            /// <summary>Whether the document lists a source component as removed.</summary>
            internal bool RemovesComponent(Object component) =>
                AssetDatabaseRuntime.TryGetLocation(component, out var guid, out var fileId) && m_RemovedComponents.Contains((guid.ToLowerInvariant(), fileId));
        }

        sealed class FileNesting
        {
            internal string File;
            internal long Length;
            internal DateTime Written;
            internal Dictionary<long, FileInstance> Instances;
        }

        static readonly Dictionary<string, FileNesting> s_Nesting = new Dictionary<string, FileNesting>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The PrefabInstance documents of a prefab's file as it is on disk, by file id
        /// (null: no prefab file, or not in the text serialization); kept while the file's length
        /// and modification time stay.</summary>
        internal static Dictionary<long, FileInstance> FileInstances(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            // The file found before, while it is there (finding it can ask the engine).
            var path = s_Nesting.TryGetValue(guid, out var known) && File.Exists(known.File) ? known.File : FilePathOf(guid);
            if (path == null) return null;
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            if (s_Nesting.TryGetValue(guid, out var cached) && cached.File == path && cached.Length == info.Length && cached.Written == info.LastWriteTimeUtc)
                return cached.Instances;
            Dictionary<long, FileInstance> instances = null;
            try
            {
                var text = File.ReadAllText(path);
                if (text.StartsWith(UnityYamlText.Preamble, StringComparison.Ordinal) || text.StartsWith(UnityYamlText.Preamble.Replace("\n", "\r\n"), StringComparison.Ordinal))
                {
                    instances = new Dictionary<long, FileInstance>();
                    foreach (var doc in UnityYamlText.Parse(text))
                    {
                        if (doc.ClassId != EngineTypes.PrefabInstanceId || doc.Header.EndsWith(" stripped", StringComparison.Ordinal)) continue;
                        var data = new FileInstance(PrefabLinks.ReadInstance(doc.Body.ToNode(), inAsset: true), doc.Body);
                        data.FileId = doc.FileId;
                        instances[doc.FileId] = data;
                    }
                }
            }
            catch (IOException) { instances = null; }
            s_Nesting[guid] = new FileNesting { File = path, Length = info.Length, Written = info.LastWriteTimeUtc, Instances = instances };
            return instances;
        }

        /// <summary>The file on disk of a prefab asset's GUID (null: none known, or not a prefab).</summary>
        static string FilePathOf(string guid)
        {
            var loaded = AssetDatabaseRuntime.LoadedOrNull(guid);
            var assetPath = loaded?.Path;
            if (assetPath == null)
            {
                try { assetPath = AssetDatabase.GUIDToAssetPath(guid); }
                catch (InvalidOperationException) { assetPath = null; }
            }
            if (string.IsNullOrEmpty(assetPath) || !assetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) return null;
            if (assetPath.StartsWith("Assets/", StringComparison.Ordinal)) return Path.Combine(ProjectInfo.ProjectPath, assetPath);
            if (Native.IsReady)
            {
                try { return AssetDatabaseRuntime.Info(guid)?.File; }
                catch (Exception e) when (e is InvalidOperationException || e is System.Text.Json.JsonException) { return null; }
            }
            return Path.Combine(ProjectInfo.ProjectPath, assetPath);
        }

        /// <summary>The files to write in the order that writes a prefab before the prefabs holding
        /// instances of it, through every prefab between them (in the save or not), else in path
        /// order (<paramref name="chain"/>: every prefab a file's nesting reaches).</summary>
        internal static List<string> SourcesFirst(IEnumerable<(string Guid, string Path)> files, Func<string, ICollection<string>> chain)
        {
            var byPath = new List<(string Guid, string Path)>(files);
            byPath.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
            var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in byPath) pending.Add(f.Guid);
            var order = new List<string>();
            var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Visit(string guid)
            {
                if (!pending.Contains(guid) || !visiting.Add(guid)) return;
                foreach (var held in chain(guid) ?? Array.Empty<string>())
                    if (!string.Equals(held, guid, StringComparison.OrdinalIgnoreCase)) Visit(held);
                pending.Remove(guid);
                order.Add(guid);
            }
            foreach (var f in byPath) Visit(f.Guid);
            return order;
        }

        /// <summary>Marks a loaded prefab as one that could not take a prefab it holds instances of.</summary>
        internal static void MarkStaleForTests(LoadedFile file, string sourcePath, bool incomplete = false) => s_StaleSince.AddOrUpdate(file, new StaleMark { Source = sourcePath, Incomplete = incomplete });

        /// <summary>The instances inside a prefab asset's hierarchy, with their roots, in hierarchy
        /// order.</summary>
        static List<(PrefabInstanceData Data, GameObject Root)> InstancesIn(GameObject root)
        {
            var found = new List<(PrefabInstanceData, GameObject)>();
            var seen = new HashSet<PrefabInstanceData>();
            void Walk(Transform t)
            {
                if (PrefabLinks.Of(t.m_GameObject)?.Instance is PrefabInstanceData data && data.InAsset && data.SourceGuid != null && seen.Add(data))
                    found.Add((data, t.m_GameObject));
                foreach (var child in t.m_Children) Walk(child);
            }
            Walk(root.transform);
            return found;
        }

        /// <summary>
        /// A new prefab asset made of a scene's hierarchy, written as it is: a plain hierarchy or a
        /// prefab's contents (a copy, its root named after the file, a random file id per object),
        /// one holding prefab instances (each written as a new instance of the file: its
        /// modifications, added and removed objects) or an instance's root (a variant of its prefab:
        /// its PrefabInstance, the root named after the file); references to scene objects outside
        /// it are none. The file is then imported (the PrefabImporter's <c>.meta</c>) and loaded
        /// from it; the hierarchy keeps its name and its instances their documents' ids (matches
        /// the Unity 6000.0.71f1 Editor, tests/projects/scenesave edit Made.prefab, prefab-api
        /// Created.prefab, prefab-writes ThingCopy.prefab, ThingVariant.prefab, prefab-nested
        /// Outer.prefab, RichVariant.prefab, VariantOfVariant.prefab). Null, with the reason
        /// logged, when it cannot be written.
        /// </summary>
        internal static LoadedFile Create(string path, GameObject source)
        {
            if (CreateRefusal(source) is string reason)
            {
                Debug.LogWarning($"Unbound: {path} is not saved: {reason}, and Unbound does not write a prefab after a prefab it holds was saved (the Editor loads it again).");
                return null;
            }
            PrefabUtility.RecordHierarchyInstances(source);
            var text = NewPrefabText(path, source);
            return text == null ? null : Imported(path, text);
        }

        /// <summary>The text of <see cref="Create"/>'s file; null with the reason logged.</summary>
        internal static string NewPrefabText(string path, GameObject source)
        {
            var instances = new List<(PrefabInstanceData Data, long FileId)>();
            HashSet<PrefabInstanceData> flattenMissing = null;
            foreach (var t in source.GetComponentsInChildren<Transform>(true))
            {
                if (PrefabLinks.Of(t.m_GameObject)?.Instance is not PrefabInstanceData data) continue;
                if (Compat.PrefabStructuralSavesMeasured && !data.SourceMissing && PrefabUtility.IsPrefabAssetMissing(t.m_GameObject))
                {
                    (flattenMissing ??= new HashSet<PrefabInstanceData>(ReferenceEqualityComparer.Instance)).Add(data);
                    continue;
                }
                if (!Compat.PrefabStructuralSavesMeasured)
                {
                    // Not measured on other families: an instance placed under another instance's
                    // object, or one whose file lists GameObjects removed from it.
                    var parent = t.parent == null ? null : PrefabLinks.Of(t.parent.m_GameObject)?.Instance;
                    if (parent != null && parent != data && t != source.transform)
                        throw new NotSupportedException($"Unbound does not make new prefabs holding an instance under another instance's object yet ({t.name} in {path})");
                    if (data.RemovedGameObjects > 0)
                        throw new NotSupportedException($"Unbound does not make new prefabs of instances with removed GameObjects yet ({t.name} in {path})");
                }
                if (!instances.Exists(i => i.Data == data)) instances.Add((data, data.FileId));
            }
            var name = source.m_Name;
            source.m_Name = Path.GetFileNameWithoutExtension(path);
            foreach (var (data, _) in instances) data.FileId = 0;
            try
            {
                return WriteNew(path, source, flattenMissing);
            }
            finally
            {
                source.m_Name = name;
                foreach (var (data, fileId) in instances) data.FileId = fileId;
            }
        }

        /// <summary>A new prefab file's text with <paramref name="root"/>'s hierarchy; null with
        /// the reason logged.</summary>
        static string WriteNew(string path, GameObject root, HashSet<PrefabInstanceData> flattenInstances = null)
        {
            var target = new SceneFiles.WriteTarget
            {
                Path = path,
                FileIds = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance),
                StrippedIds = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance),
                Roots = new List<GameObject> { root },
                FlattenInstances = flattenInstances,
            };
            try { return SceneFiles.Write(target); }
            catch (NotSupportedException e)
            {
                Debug.LogError($"Unbound: {path} is not saved: {e.Message}");
                return null;
            }
        }

        /// <summary>Writes a new prefab file, imports it and loads it; null with the reason logged.</summary>
        static LoadedFile Imported(string path, string text)
        {
            try { SceneFiles.WriteFile(Path.Combine(ProjectInfo.ProjectPath, path), text); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Debug.LogError($"Unbound: {path} is not saved: {e.Message}");
                return null;
            }
            var guid = AssetDatabase.ImportOne(path);
            if (guid != null) s_Nesting.Remove(guid);
            var file = FileOf(guid);
            if (file == null) Debug.LogError($"Unbound: {path} is written but could not be loaded as a prefab.");
            return file;
        }

        /// <summary>The values a prefab's objects have in its file (for an object or path the file
        /// lacks, those it has now): what its instances were merged from before a script changed
        /// the asset itself.</summary>
        internal static Func<Object, Dictionary<string, YText>> FileValues(LoadedFile file)
        {
            Dictionary<long, YTextDocument> docs = null;
            return source =>
            {
                docs ??= ReadDocuments(file);
                var refs = new ValueReferences();
                var now = PrefabValues.ByPath(PrefabValues.Flatten(PrefabValues.Fields(source, null, refs)));
                long id = IdOf(file, source);
                if (id == 0 || !docs.TryGetValue(id, out var doc)) return now;
                var body = doc.Body.Clone();
                Rename(body, file, refs);
                if (ReferenceEquals(source, file.MainObject)
                    && !string.IsNullOrEmpty(file.Path)
                    && file.Path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                    body.Set("m_Name", YText.Scalar(UnityYamlWriter.Scalar(Path.GetFileNameWithoutExtension(file.Path))));
                if (source is MonoBehaviour) PrefabValues.ExpandHexFields(body, source.GetType());
                var disk = PrefabValues.Flatten(body);
                var replacedArrays = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (path, _) in disk)
                    if (path.EndsWith(".Array.size", StringComparison.Ordinal) && now.ContainsKey(path))
                        replacedArrays.Add(path.Substring(0, path.Length - "size".Length));
                if (replacedArrays.Count > 0)
                {
                    var stale = new List<string>();
                    foreach (var k in now.Keys)
                        foreach (var prefix in replacedArrays)
                            if (k.StartsWith(prefix, StringComparison.Ordinal)) { stale.Add(k); break; }
                    foreach (var k in stale) now.Remove(k);
                }
                foreach (var (path, value) in disk)
                {
                    if (now.ContainsKey(path)) { now[path] = value; continue; }
                    foreach (var prefix in replacedArrays)
                        if (path.StartsWith(prefix, StringComparison.Ordinal)) { now[path] = value; break; }
                }
                return now;
            };
        }

        static Dictionary<long, YTextDocument> ReadDocuments(LoadedFile file)
        {
            var docs = new Dictionary<long, YTextDocument>();
            try
            {
                foreach (var d in UnityYamlText.Parse(File.ReadAllText(Path.Combine(ProjectInfo.ProjectPath, file.Path))))
                    docs[d.FileId] = d;
            }
            catch (IOException) { }
            return docs;
        }

        /// <summary>A document's references as <paramref name="refs"/> names the objects they are.</summary>
        static void Rename(YText v, LoadedFile file, ValueReferences refs)
        {
            switch (v.Kind)
            {
                case YKind.Map when v.Flow && v.Get("fileID") != null:
                {
                    long id = SceneFiles.ParseFileId(v);
                    var guid = v.Get("guid")?.Text;
                    var o = id == 0 ? null : file.Resolve(new ObjectRef(id, guid, 0), typeof(Object));
                    var named = SceneFiles.FlowValue(refs.Text(o) ?? "{fileID: 0}");
                    v.Keys.Clear();
                    v.Values.Clear();
                    v.Keys.AddRange(named.Keys);
                    v.Values.AddRange(named.Values);
                    v.Raw = named.Raw;
                    return;
                }
                case YKind.Map:
                    foreach (var child in v.Values) Rename(child, file, refs);
                    return;
                case YKind.Seq:
                    foreach (var child in v.Items) Rename(child, file, refs);
                    return;
            }
        }

        /// <summary>The file id a saved prefab gave one of its objects (0: none).</summary>
        internal static long IdOf(LoadedFile file, Object o)
        {
            foreach (var pair in file.Objects)
                if (ReferenceEquals(pair.Value, o)) return pair.Key;
            return 0;
        }

        /// <summary>
        /// One change of a prefab asset: the overrides of its loaded instances are taken before it
        /// changes, then it is written and each instance merged with it, keeping its overrides;
        /// prefabInstanceUpdated is called for each instance and their update published (measured:
        /// tests/projects/scenesave prefab-writes *.updated, *.event).
        /// </summary>
        internal sealed class Change
        {
            internal readonly LoadedFile File;
            internal readonly ValueReferences Refs = new ValueReferences();
            readonly List<(PrefabInstanceData Data, GameObject Root, PrefabInstances.Snapshot Snapshot)> m_Instances =
                new List<(PrefabInstanceData, GameObject, PrefabInstances.Snapshot)>();

            /// <param name="baseline">A source object's values the instances were merged from, when
            /// the asset was changed before this (a script's edit saved by SavePrefabAsset).</param>
            internal Change(LoadedFile file, Func<Object, Dictionary<string, YText>> baseline = null)
            {
                File = file;
                foreach (var (data, root) in PrefabInstances.InstancesOf(file.Guid))
                    m_Instances.Add((data, root, PrefabInstances.Capture(data, Refs, baseline)));
            }

            internal Change(LoadedFile file, Func<Object, ValueReferences, Dictionary<string, YText>> baseline)
            {
                File = file;
                Func<Object, Dictionary<string, YText>> bound = baseline == null ? null : source => baseline(source, Refs);
                foreach (var (data, root) in PrefabInstances.InstancesOf(file.Guid))
                    m_Instances.Add((data, root, PrefabInstances.Capture(data, Refs, bound)));
            }

            /// <summary>The overrides an instance is merged with: those given (an undo's) instead of
            /// those it had when the change began.</summary>
            internal void Replace(PrefabInstanceData data, PrefabInstances.Snapshot snapshot)
            {
                for (int i = 0; i < m_Instances.Count; i++)
                    if (m_Instances[i].Data == data) m_Instances[i] = (data, m_Instances[i].Root, snapshot);
            }

            /// <summary>The overrides an instance had when the change began.</summary>
            internal PrefabInstances.Snapshot SnapshotOf(PrefabInstanceData data)
            {
                foreach (var entry in m_Instances) if (entry.Data == data) return entry.Snapshot;
                return null;
            }

            /// <summary>Excludes <paramref name="root"/> from <see cref="MergeInstances"/> (used when
            /// SaveAsPrefabAssetAndConnect reconnects the root itself in the same commit).</summary>
            internal void SkipRoot(GameObject root) => m_Instances.RemoveAll(e => ReferenceEquals(e.Root, root));

            /// <summary>Writes the asset, then merges and tells the instances; false when the asset
            /// could not be written (the instances are left as they are).</summary>
            internal bool Commit(Action saved = null, Action<List<GameObject>> beforeUpdated = null, HashSet<long> goneInstances = null)
            {
                if (!Save(File, goneInstances)) return false;
                saved?.Invoke();
                MergeInstances(beforeUpdated);
                return true;
            }

            /// <summary>The scene instances take the asset as it is now, keeping their overrides,
            /// and are told.</summary>
            internal void MergeInstances(Action<List<GameObject>> beforeUpdated = null)
            {
                var updated = new List<GameObject>();
                foreach (var (data, root, snapshot) in m_Instances)
                {
                    if (root == null) continue;
                    PrefabInstances.Merge(data, snapshot);
                    updated.Add(root);
                }
                beforeUpdated?.Invoke(updated);
                Updated(updated);
            }
        }

        /// <summary>prefabInstanceUpdated for each updated instance root, then one
        /// UpdatePrefabInstances change per scene listing them.</summary>
        internal static void Updated(List<GameObject> roots)
        {
            foreach (var root in roots)
            {
                var callback = PrefabUtility.prefabInstanceUpdated;
                if (callback == null || root == null) continue;
                foreach (PrefabUtility.PrefabInstanceUpdated handler in callback.GetInvocationList())
                {
                    try { handler(root); }
                    catch (Exception e) { Debug.LogException(e); }
                }
            }
            if (!ObjectChangeEvents.Listening) return;
            var byScene = new List<(Scene Scene, List<int> Ids)>();
            foreach (var root in roots)
            {
                if (root == null) continue;
                var scene = root.scene;
                var entry = byScene.Find(e => e.Scene == scene);
                if (entry.Ids == null) byScene.Add(entry = (scene, new List<int>()));
                entry.Ids.Add(root.GetInstanceID());
            }
            foreach (var (scene, ids) in byScene) ObjectChangeEvents.NoteUpdatedInstances(scene, ids.ToArray());
        }
    }
}

namespace Unbound.Runtime
{
    /// <summary>
    /// Prefab contents loaded for editing (PrefabUtility.LoadPrefabContents): a copy of a prefab's
    /// hierarchy in a preview scene of its own, not an instance and not the asset (measured:
    /// tests/projects/scenesave prefab-writes contentsCopy.*), each object knowing its asset's.
    /// Saving them to their prefab makes the asset as they are: its objects take their values, the
    /// contents' new objects become the asset's, the asset's objects the contents lost go.
    /// </summary>
    internal sealed class PrefabContents
    {
        internal LoadedFile File;
        internal GameObject Root;
        internal SceneData Scene;
        /// <summary>Contents objects to the asset's.</summary>
        internal readonly Dictionary<Object, Object> ToAsset = new Dictionary<Object, Object>(ReferenceEqualityComparer.Instance);

        static readonly List<PrefabContents> s_Loaded = new List<PrefabContents>();

        internal static PrefabContents Of(GameObject root)
        {
            foreach (var c in s_Loaded) if (ReferenceEquals(c.Root, root)) return c;
            return null;
        }

        internal static bool HasOpen(LoadedFile file)
        {
            if (file == null) return false;
            foreach (var c in s_Loaded) if (ReferenceEquals(c.File, file)) return true;
            return false;
        }

        /// <summary>The contents of the prefab at a project path, in a preview scene named after
        /// the prefab whose path is the prefab's (measured: tests/projects/scenesave
        /// scene-api-rest contents.scene).</summary>
        internal static GameObject Load(LoadedFile file, string assetPath, Action<Scene> beforeActivate = null, string scenePath = null)
        {
            var assetRoot = (GameObject)file.MainObject;
            var scene = SceneRegistry.CreatePreview(System.IO.Path.GetFileNameWithoutExtension(assetPath), scenePath ?? assetPath);
            var clone = Instantiation.Prepare(assetRoot, assetRoot, scene.Handle, "");
            Instantiation.Place(clone, null, scene.Handle, false, false, null, null);
            var contents = new PrefabContents { File = file, Root = clone.RootGo, Scene = scene };
            var clonedInstances = Compat.PrefabStructuralSavesMeasured
                ? new Dictionary<PrefabInstanceData, PrefabInstanceData>(ReferenceEqualityComparer.Instance)
                : null;
            foreach (var pair in clone.Map)
            {
                contents.ToAsset[pair.Value] = pair.Key;
                // The prefab's nested/variant instances stay instances in its contents. On 6000.0
                // each instance in the preview scene gets its own non-asset PrefabInstanceData so
                // saving a base/nested prefab merges the open contents independently of the asset
                // (matches the Unity 6000.0.71f1 Editor, tests/projects/prefabstructuralsaves).
                if (PrefabLinks.Of(pair.Key) is PrefabLink link)
                {
                    if (clonedInstances != null && link.Instance != null)
                    {
                        if (!clonedInstances.TryGetValue(link.Instance, out var clonedInst))
                            clonedInstances[link.Instance] = clonedInst = CloneInstanceData(link.Instance, inAsset: false, keepFileId: true, clone.Map);
                        PrefabLinks.Set(pair.Value, new PrefabLink
                        {
                            SourceGuid = link.SourceGuid,
                            SourceFileId = link.SourceFileId,
                            Instance = clonedInst,
                        });
                    }
                    else PrefabLinks.Set(pair.Value, link);
                }
            }
            s_Loaded.Add(contents);
            beforeActivate?.Invoke(clone.RootGo.scene);
            Instantiation.Activate(new[] { clone });
            return contents.Root;
        }

        internal static PrefabInstanceData CloneInstanceData(PrefabInstanceData source, bool inAsset, bool keepFileId, Dictionary<Object, Object> goMap)
        {
            var copy = new PrefabInstanceData
            {
                FileId = keepFileId ? source.FileId : 0,
                SourceGuid = source.SourceGuid,
                InAsset = inAsset,
                SourceMissing = source.SourceMissing,
                Edited = source.Edited,
            };
            copy.Stored.AddRange(source.Stored);
            foreach (var kv in source.ReferenceObjects) copy.ReferenceObjects[kv.Key] = kv.Value;
            copy.RemovedGameObjectRefs.AddRange(source.RemovedGameObjectRefs);
            if (source.ConflictDroppedSources != null)
            {
                var dropped = new HashSet<(GameObject Owner, long SourceFileId)>();
                foreach (var entry in source.ConflictDroppedSources)
                {
                    if (entry.Owner != null && goMap != null && goMap.TryGetValue(entry.Owner, out var mapped) && mapped is GameObject mgo && !mgo.m_Destroyed)
                        dropped.Add((mgo, entry.SourceFileId));
                }
                if (dropped.Count > 0) copy.ConflictDroppedSources = dropped;
            }
            return copy;
        }

        /// <summary>Updates open <see cref="PrefabContents"/> mappings after <paramref name="file"/>
        /// reloaded in place from disk so surviving asset objects stay bound and destroyed ones are dropped.</summary>
        internal static void RebindAsset(LoadedFile file)
        {
            if (file == null) return;
            HashSet<Object> liveAssets = null;
            foreach (var c in s_Loaded)
            {
                if (!ReferenceEquals(c.File, file)) continue;
                if (liveAssets == null)
                {
                    liveAssets = new HashSet<Object>(ReferenceEqualityComparer.Instance);
                    foreach (var o in file.Objects.Values)
                        if (o != null && !o.m_Destroyed) liveAssets.Add(o);
                }
                var stale = new List<Object>();
                foreach (var pair in c.ToAsset)
                    if (pair.Value == null || pair.Value.m_Destroyed || !liveAssets.Contains(pair.Value))
                        stale.Add(pair.Key);
                foreach (var k in stale) c.ToAsset.Remove(k);
            }
        }

        /// <summary>A preview scene is being closed: contents loaded into it are no longer
        /// contents (unloading them then throws, measured: tests/projects/scenesave scene-api-rest
        /// contents.unloadAfterClose).</summary>
        internal static void SceneClosing(SceneData scene) => s_Loaded.RemoveAll(c => c.Scene == scene);

        internal static bool Unload(GameObject root)
        {
            var contents = root == null ? null : Of(root);
            if (contents == null) return false;
            s_Loaded.Remove(contents);
            Object.DestroyImmediate(contents.Root);
            SceneRegistry.Forget(contents.Scene);
            return true;
        }

        /// <summary>Writes the contents to their prefab.</summary>
        internal static bool Save(PrefabContents contents, Action<List<GameObject>> beforeUpdated = null, GameObject skipMergeRoot = null)
        {
            // Refused before the asset takes the contents.
            if (PrefabAssets.Refused(contents.File)) return false;
            if (Compat.PrefabStructuralSavesMeasured)
                PrefabUtility.RecordHierarchyInstances(contents.Root);
            var assetRoot = (GameObject)contents.File.MainObject;
            if (Compat.PrefabStructuralSavesMeasured)
                MatchLinkedObjects(contents.Root, assetRoot, contents.ToAsset);
            var change = new PrefabAssets.Change(contents.File);
            if (skipMergeRoot != null) change.SkipRoot(skipMergeRoot);
            Sync(contents.Root, assetRoot, contents.ToAsset, change.Refs);
            HashSet<long> goneInstances = null;
            if (Compat.PrefabStructuralSavesMeasured)
                goneInstances = SyncAssetLinks(contents.Root, assetRoot, contents.ToAsset, preserveExistingFileIds: true);
            return change.Commit(beforeUpdated: beforeUpdated, goneInstances: goneInstances);
        }

        static bool CompatibleObject(Object source, Object candidate)
        {
            if (source == null || candidate == null || source.GetType() != candidate.GetType()) return false;
            if (source is GameObject sg && candidate is GameObject cg)
                return sg.m_Transform != null && cg.m_Transform != null && sg.m_Transform.GetType() == cg.m_Transform.GetType();
            return true;
        }

        /// <summary>Matches unmapped objects in <paramref name="sourceRoot"/> that carry a
        /// <see cref="PrefabLink"/> (such as components/children gained by a base prefab merge while
        /// contents were open) to their counterpart objects in <paramref name="assetRoot"/> so
        /// <see cref="Sync"/> reuses the existing asset objects and file IDs.</summary>
        static void MatchLinkedObjects(GameObject sourceRoot, GameObject assetRoot, Dictionary<Object, Object> map)
        {
            var assetByKey = new Dictionary<(long FileId, string Guid, long SourceId), Object>();
            var assetBySource = new Dictionary<(string Guid, long SourceId), List<Object>>();
            void IndexAsset(Transform t)
            {
                void Add(Object o)
                {
                    if (o == null || o.m_Destroyed) return;
                    if (PrefabLinks.Of(o) is not PrefabLink l || l.Instance == null || l.SourceGuid == null) return;
                    var guid = l.SourceGuid.ToLowerInvariant();
                    if (l.Instance.FileId != 0) assetByKey.TryAdd((l.Instance.FileId, guid, l.SourceFileId), o);
                    if (!assetBySource.TryGetValue((guid, l.SourceFileId), out var list)) assetBySource[(guid, l.SourceFileId)] = list = new List<Object>();
                    list.Add(o);
                }
                var go = t.m_GameObject;
                Add(go);
                foreach (var c in go.m_Components) Add(c);
                foreach (var child in t.m_Children) IndexAsset(child);
            }
            IndexAsset(assetRoot.transform);
            var used = new HashSet<Object>(ReferenceEqualityComparer.Instance);
            foreach (var v in map.Values) if (v != null && !v.m_Destroyed) used.Add(v);
            void Match(Transform t)
            {
                void TryMap(Object o)
                {
                    if (o == null || o.m_Destroyed) return;
                    if (map.TryGetValue(o, out var cur) && cur != null && !cur.m_Destroyed) return;
                    if (PrefabLinks.Of(o) is not PrefabLink l || l.Instance == null || l.SourceGuid == null) return;
                    var guid = l.SourceGuid.ToLowerInvariant();
                    Object match = null;
                    if (l.Instance.FileId != 0 && assetByKey.TryGetValue((l.Instance.FileId, guid, l.SourceFileId), out var exact)
                        && CompatibleObject(o, exact) && !used.Contains(exact))
                        match = exact;
                    else if (assetBySource.TryGetValue((guid, l.SourceFileId), out var candidates))
                    {
                        foreach (var cand in candidates)
                        {
                            if (!CompatibleObject(o, cand) || used.Contains(cand)) continue;
                            if (o is Component oc && cand is Component cc && oc.m_GameObject != null
                                && map.TryGetValue(oc.m_GameObject, out var mappedGo) && !ReferenceEquals(mappedGo, cc.m_GameObject))
                                continue;
                            match = cand;
                            break;
                        }
                    }
                    if (match != null)
                    {
                        map[o] = match;
                        used.Add(match);
                    }
                }
                var go = t.m_GameObject;
                TryMap(go);
                foreach (var c in go.m_Components) TryMap(c);
                foreach (var child in t.m_Children) Match(child);
            }
            Match(sourceRoot.transform);
        }

        /// <summary>Clones <see cref="PrefabLink"/> instances from source objects in <paramref name="map"/>
        /// onto their mapped asset objects as asset-owned (<c>InAsset = true</c>) instances, skipping
        /// <paramref name="skipInstance"/> and in-session deleted-prefab instances.</summary>
        static void CloneLinksToAsset(Dictionary<Object, Object> map, PrefabInstanceData skipInstance, HashSet<long> preserveFileIds)
        {
            var instMap = new Dictionary<PrefabInstanceData, PrefabInstanceData>(ReferenceEqualityComparer.Instance);
            foreach (var pair in map)
            {
                if (pair.Key == null || pair.Value == null || pair.Value.m_Destroyed) continue;
                var link = PrefabLinks.Of(pair.Key);
                if (link?.Instance == null || link.Instance == skipInstance) continue;
                if (!link.Instance.SourceMissing && PrefabUtility.IsPrefabAssetMissing(pair.Key)) continue;
                if (!instMap.TryGetValue(link.Instance, out var assetInst))
                {
                    bool keepId = preserveFileIds != null && link.Instance.FileId != 0 && preserveFileIds.Contains(link.Instance.FileId);
                    assetInst = CloneInstanceData(link.Instance, inAsset: true, keepFileId: keepId, map);
                    assetInst.Edited = true;
                    instMap[link.Instance] = assetInst;
                }
                PrefabLinks.Set(pair.Value, new PrefabLink
                {
                    SourceGuid = link.SourceGuid,
                    SourceFileId = link.SourceFileId,
                    Instance = assetInst,
                });
            }
        }

        /// <summary>Synchronizes <see cref="PrefabLinks"/> from <paramref name="sourceRoot"/> onto
        /// <paramref name="assetRoot"/> via <paramref name="map"/>, returning any prior asset
        /// <see cref="PrefabInstanceData.FileId"/>s that are no longer present after syncing.</summary>
        static HashSet<long> SyncAssetLinks(GameObject sourceRoot, GameObject assetRoot, Dictionary<Object, Object> map, bool preserveExistingFileIds)
        {
            var priorIds = new HashSet<long>();
            void CollectIds(Transform t)
            {
                if (PrefabLinks.Of(t.m_GameObject)?.Instance is PrefabInstanceData d && d.FileId != 0) priorIds.Add(d.FileId);
                foreach (var child in t.m_Children) CollectIds(child);
            }
            CollectIds(assetRoot.transform);

            void UnlinkAll(Transform t)
            {
                var go = t.m_GameObject;
                PrefabLinks.Unlink(go);
                foreach (var c in go.m_Components) if (c != null) PrefabLinks.Unlink(c);
                foreach (var child in t.m_Children) UnlinkAll(child);
            }
            UnlinkAll(assetRoot.transform);

            CloneLinksToAsset(map, skipInstance: null, preserveFileIds: preserveExistingFileIds ? priorIds : null);

            if (priorIds.Count == 0) return null;
            void RemoveLiveIds(Transform t)
            {
                if (PrefabLinks.Of(t.m_GameObject)?.Instance is PrefabInstanceData d && d.FileId != 0) priorIds.Remove(d.FileId);
                foreach (var child in t.m_Children) RemoveLiveIds(child);
            }
            RemoveLiveIds(assetRoot.transform);
            return priorIds.Count > 0 ? priorIds : null;
        }

        /// <summary>Matches objects of <paramref name="source"/> to <paramref name="asset"/> by
        /// hierarchy (root to root, children by name and transform type in order, components by type
        /// in order) in linear time so overwriting an existing prefab preserves file IDs of matching
        /// objects and overrides on existing scene instances (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/prefabstructuralsaves).</summary>
        static void MatchByHierarchy(GameObject source, GameObject asset, Dictionary<Object, Object> map)
        {
            map[source] = asset;
            if (source.m_Transform != null && asset.m_Transform != null
                && source.m_Transform.GetType() == asset.m_Transform.GetType())
                map[source.m_Transform] = asset.m_Transform;

            if (source.m_Components.Count > 1 && asset.m_Components.Count > 1)
            {
                var compsByType = new Dictionary<Type, Queue<Component>>();
                foreach (var ac in asset.m_Components)
                {
                    if (ac == null || ac.m_Destroyed || ac is Transform) continue;
                    var t = ac.GetType();
                    if (!compsByType.TryGetValue(t, out var q)) compsByType[t] = q = new Queue<Component>();
                    q.Enqueue(ac);
                }
                foreach (var c in source.m_Components)
                {
                    if (c == null || c.m_Destroyed || c is Transform) continue;
                    if (compsByType.TryGetValue(c.GetType(), out var q) && q.Count > 0)
                        map[c] = q.Dequeue();
                }
            }

            if (source.transform.m_Children.Count > 0 && asset.transform.m_Children.Count > 0)
            {
                var childrenByKey = new Dictionary<(string Name, Type TransformType), Queue<Transform>>();
                foreach (var ac in asset.transform.m_Children)
                {
                    if (ac.m_GameObject == null || ac.m_GameObject.m_Destroyed) continue;
                    var key = (ac.m_GameObject.m_Name, ac.GetType());
                    if (!childrenByKey.TryGetValue(key, out var q)) childrenByKey[key] = q = new Queue<Transform>();
                    q.Enqueue(ac);
                }
                foreach (var child in source.transform.m_Children)
                {
                    var childGo = child.m_GameObject;
                    if (childGo == null || childGo.m_Destroyed) continue;
                    var key = (childGo.m_Name, child.GetType());
                    if (childrenByKey.TryGetValue(key, out var q) && q.Count > 0)
                        MatchByHierarchy(childGo, q.Dequeue().m_GameObject, map);
                }
            }
        }

        /// <summary>When saving an instance back over its own Variant or nested-holding prefab,
        /// records asset children about to be destroyed by <see cref="Sync"/> into their owning
        /// <c>InAsset</c> <see cref="PrefabInstanceData.RemovedGameObjectRefs"/> (non-recursively,
        /// only when the child's parent in the same instance survives).</summary>
        static void RecordRemovedInAssetVariant(GameObject assetRoot, Dictionary<Object, Object> map)
        {
            var kept = new HashSet<Object>(ReferenceEqualityComparer.Instance);
            foreach (var v in map.Values) if (v != null && !v.m_Destroyed) kept.Add(v);
            void Walk(Transform t)
            {
                var go = t.m_GameObject;
                if (go == null || go.m_Destroyed) return;
                if (!kept.Contains(go))
                {
                    if (PrefabLinks.Of(go) is PrefabLink link && link.Instance != null && link.Instance.InAsset
                        && link.SourceFileId != 0 && t.m_Parent != null && kept.Contains(t.m_Parent.m_GameObject)
                        && PrefabLinks.Of(t.m_Parent.m_GameObject)?.Instance == link.Instance)
                    {
                        var guid = link.SourceGuid ?? link.Instance.SourceGuid;
                        var rRef = new ObjectRef(link.SourceFileId, guid, 3);
                        bool exists = false;
                        foreach (var existing in link.Instance.RemovedGameObjectRefs)
                            if (existing.FileId == rRef.FileId && string.Equals(existing.Guid, rRef.Guid, StringComparison.OrdinalIgnoreCase))
                            { exists = true; break; }
                        if (!exists) link.Instance.RemovedGameObjectRefs.Add(rRef);
                    }
                    return;
                }
                foreach (var child in t.m_Children) Walk(child);
            }
            Walk(assetRoot.transform);
        }

        /// <summary>A hierarchy written over an existing prefab (plain hierarchy, other prefab
        /// contents, persistent prefab asset, or an instance of the same or another prefab).
        /// Preserves matching file IDs and reloads dependents/instances.</summary>
        internal static bool Replace(GameObject root, LoadedFile file, bool matchHierarchy = false,
            PrefabInstanceData ownInstance = null, Action<List<GameObject>> beforeUpdated = null,
            GameObject skipMergeRoot = null)
        {
            var assetRoot = (GameObject)file.MainObject;
            var map = new Dictionary<Object, Object>(ReferenceEqualityComparer.Instance)
            {
                [root] = assetRoot,
                [root.transform] = assetRoot.transform,
            };
            if (ownInstance != null)
            {
                if (PrefabAssets.Refused(file)) return false;
                // Check any OTHER nested instances inside root for stale refusal.
                var extraChain = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in root.GetComponentsInChildren<Transform>(true))
                    if (PrefabLinks.Of(t.m_GameObject)?.Instance is PrefabInstanceData d && d != ownInstance && d.SourceGuid != null && extraChain.Add(d.SourceGuid))
                        extraChain.UnionWith(PrefabAssets.Chain(d.SourceGuid));
                if (PrefabAssets.ChainRefusal(extraChain) is string extraReason)
                {
                    Debug.LogWarning($"Unbound: {file.Path} is not saved: {extraReason}, and Unbound does not write a prefab after a prefab it holds was saved (the Editor loads it again).");
                    return false;
                }
                // Map every object linked to ownInstance directly to its counterpart in file.
                void MapOwn(Transform t)
                {
                    void TryOwn(Object o)
                    {
                        if (o == null || o.m_Destroyed) return;
                        if (PrefabLinks.Of(o)?.Instance != ownInstance) return;
                        if (PrefabLinks.Source(o) is Object src && src != null && !src.m_Destroyed && src.GetType() == o.GetType())
                        {
                            if (o is GameObject og && src is GameObject sg
                                && (og.m_Transform == null || sg.m_Transform == null || og.m_Transform.GetType() != sg.m_Transform.GetType()))
                                return;
                            map[o] = src;
                        }
                    }
                    var go = t.m_GameObject;
                    TryOwn(go);
                    foreach (var c in go.m_Components) TryOwn(c);
                    foreach (var child in t.m_Children) MapOwn(child);
                }
                MapOwn(root.transform);
            }
            else
            {
                // Its objects are replaced by the hierarchy's: what it held before a save of a
                // prefab it held does not matter, the prefabs the hierarchy holds do.
                if (PrefabAssets.ReplaceRefusal(root, file) is string reason)
                {
                    Debug.LogWarning($"Unbound: {file.Path} is not saved: {reason}, and Unbound does not write a prefab after a prefab it holds was saved (the Editor loads it again).");
                    return false;
                }
                if (matchHierarchy) MatchByHierarchy(root, assetRoot, map);
            }
            if (Compat.PrefabStructuralSavesMeasured)
                PrefabUtility.RecordHierarchyInstances(root);
            var change = new PrefabAssets.Change(file);
            if (skipMergeRoot != null) change.SkipRoot(skipMergeRoot);
            if (ownInstance != null && Compat.PrefabStructuralSavesMeasured)
                RecordRemovedInAssetVariant(assetRoot, map);
            Sync(root, assetRoot, map, change.Refs);
            if (ownInstance != null)
            {
                // Keep file's own variant/nested links on matched objects; clone any newly added
                // nested PrefabInstances inside root as InAsset = true links on their new asset objects.
                CloneLinksToAsset(map, skipInstance: ownInstance, preserveFileIds: null);
                return change.Commit(beforeUpdated: beforeUpdated);
            }
            if (Compat.PrefabStructuralSavesMeasured)
                SyncAssetLinks(root, assetRoot, map, preserveExistingFileIds: false);
            return PrefabAssets.CommitReplaced(change, beforeUpdated);
        }

        /// <summary>A prefab asset's new GameObject with its transform (a <paramref name="transformType"/>).</summary>
        static GameObject NewAssetGameObject(string name, Type transformType)
        {
            GameObject made;
            using (ObjectRegistry.AsAssets()) made = new GameObject(name, bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
            Transform t;
            using (ObjectRegistry.AsAssets()) t = (Transform)ComponentFactory.Create(transformType, made, deserializing: true);
            t.IsPersistentAsset = true;
            made.m_Transform = t;
            made.m_Components.Add(t);
            return made;
        }

        static readonly Dictionary<Type, (bool CopyFrom, bool ReadSerialized)> s_ComponentCopySupport =
            new Dictionary<Type, (bool, bool)>();

        internal static void ClearDomainCaches() => s_ComponentCopySupport.Clear();

        internal static (bool CopyFrom, bool ReadSerialized) ComponentCopySupport(Type type)
        {
            if (s_ComponentCopySupport.TryGetValue(type, out var info)) return info;
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var copyFrom = type.GetMethod(nameof(Component.CopyFrom), flags)?.DeclaringType != typeof(Component);
            var readSer = type.GetMethod(nameof(Component.ReadSerialized), flags)?.DeclaringType != typeof(Component);
            return s_ComponentCopySupport[type] = (copyFrom, readSer);
        }

        /// <summary>Makes an asset hierarchy as another one is, objects matched by
        /// <paramref name="map"/> (which takes the new asset objects): matched objects take the
        /// values, unmatched ones are made in the asset, the asset's unmatched objects are destroyed.</summary>
        internal static void Sync(GameObject from, GameObject asset, Dictionary<Object, Object> map, ValueReferences refs)
        {
            var allBefore = new List<GameObject>();
            void CollectExisting(Transform t)
            {
                allBefore.Add(t.m_GameObject);
                foreach (var child in t.m_Children) CollectExisting(child);
            }
            CollectExisting(asset.transform);

            var keptGos = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
            void Structure(GameObject source, GameObject target)
            {
                map[source] = target;
                keptGos.Add(target);
                var kept = new HashSet<Object>(ReferenceEqualityComparer.Instance);
                var order = new List<Component>();
                foreach (var c in source.m_Components)
                {
                    if (c == null || c.m_Destroyed) continue;
                    if (!map.TryGetValue(c, out var made) || made == null || made.m_Destroyed || ReferenceEquals(((Component)made).m_GameObject, target) == false)
                    {
                        if (c is Transform) made = target.m_Transform;
                        else
                        {
                            Component created;
                            using (ObjectRegistry.AsAssets()) created = ComponentFactory.Create(c.GetType(), target, deserializing: true);
                            created.IsPersistentAsset = true;
                            target.m_Components.Add(created);
                            made = created;
                        }
                        map[c] = made;
                    }
                    kept.Add(made);
                    order.Add((Component)made);
                }
                foreach (var c in target.m_Components.ToArray())
                    if (c != null && !kept.Contains(c)) Object.DestroyImmediate(c, true);
                target.m_Components.Clear();
                target.m_Components.AddRange(order);
                var children = new List<Transform>();
                foreach (var child in source.transform.m_Children)
                {
                    var childGo = child.m_GameObject;
                    if (!map.TryGetValue(childGo, out var existing) || existing == null || existing.m_Destroyed)
                    {
                        var made = NewAssetGameObject(childGo.m_Name, child.GetType());
                        existing = made;
                        map[child] = made.m_Transform;
                    }
                    var targetChild = (GameObject)existing;
                    var parent = targetChild.m_Transform.m_Parent;
                    if (parent != null && !ReferenceEquals(parent, target.m_Transform)) parent.m_Children.Remove(targetChild.m_Transform);
                    targetChild.m_Transform.m_Parent = target.m_Transform;
                    children.Add(targetChild.m_Transform);
                    Structure(childGo, targetChild);
                }
                // Detach remaining children without destroying yet so children reparented to a later
                // sibling keep their identity; Pass 2 below destroys any unkept GameObjects.
                foreach (var child in target.m_Transform.m_Children)
                    if (!children.Contains(child)) child.m_Parent = null;
                target.m_Transform.m_Children.Clear();
                target.m_Transform.m_Children.AddRange(children);
            }
            Structure(from, asset);
            asset.transform.root.RebuildNativeHierarchyWithUnkept(allBefore, keptGos);
            foreach (var oldGo in allBefore)
                if (oldGo != null && !oldGo.m_Destroyed && !keptGos.Contains(oldGo))
                    Object.DestroyImmediate(oldGo, true);

            Object ToAsset(Object x)
            {
                if (x is null) return null;
                if (map.TryGetValue(x, out var mapped)) return mapped;
                // An object of a scene cannot be referenced by an asset.
                return !x.IsPersistentAsset && (x is GameObject || x is Component) ? null : x;
            }
            foreach (var pair in map)
            {
                if (pair.Key == null || pair.Value == null || pair.Value.m_Destroyed) continue;
                if (pair.Key is Component src && pair.Value is Component dst
                    && src is not MonoBehaviour && !SceneFiles.Writable(src.GetType()))
                {
                    var (hasCopyFrom, hasReadSer) = ComponentCopySupport(src.GetType());
                    if (hasCopyFrom) dst.CopyFrom(src, ToAsset);
                    else if (hasReadSer)
                        Debug.LogWarning($"Unbound: {src.GetType().Name} has no CopyFrom override; syncing prefab asset keeps its existing fields.");
                }
                PrefabValues.Write(pair.Value, PrefabValues.Flatten(PrefabValues.Fields(pair.Key, ToAsset, refs)), refs);
            }
        }
    }
}
