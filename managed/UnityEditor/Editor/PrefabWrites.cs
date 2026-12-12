using System;
using System.Collections.Generic;
using System.IO;
using Unbound.Runtime;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>
    /// The prefab writes: overrides of an instance applied to its prefab or reverted, a prefab's
    /// contents loaded and saved, a prefab asset saved, a plain GameObject made an instance, as the
    /// Unity 6000.0.71f1 Editor does them (tests/projects/scenesave prefab-writes, prefab-api, edit).
    /// An apply writes the prefab (<see cref="PrefabAssets"/>), and every loaded instance of it takes
    /// the change keeping its own overrides (prefabInstanceUpdated is called for each); a revert
    /// changes the instance only (no callback). A user action dirties the instance's scene and can be
    /// undone (an undo of an apply writes the prefab again); an automated one does neither. New
    /// prefab assets (SaveAsPrefabAsset to a new path, CreatePrefab, SaveAsPrefabAssetAndConnect) are
    /// written, imported and loaded as the Editor makes them (<see cref="PrefabAssets.Create"/>).
    /// </summary>
    public sealed partial class PrefabUtility
    {
        const string NotInstanceMessage = "Calling apply or revert methods on an object which is not part of a Prefab instance is not supported.";

        /// <summary>The instance an object belongs to: its own, its GameObject's, or (an added
        /// GameObject) its nearest linked parent's.</summary>
        static PrefabInstanceData InstanceOf(Object o)
        {
            if (o == null) return null;
            if (PrefabLinks.Of(o)?.Instance is PrefabInstanceData own) return own;
            for (var t = GameObjectOf(o)?.transform; t != null; t = t.parent)
                if (PrefabLinks.Of(t.m_GameObject)?.Instance is PrefabInstanceData data) return data;
            return null;
        }

        static PrefabInstanceData RequireInstance(Object o)
        {
            var data = o == null ? null : InstanceOf(o);
            if (data == null || IsPartOfPrefabAsset(o)) throw new ArgumentException(NotInstanceMessage, "prefabInstanceObject");
            return data;
        }

        static LoadedFile PrefabOf(PrefabInstanceData data, string assetPath)
        {
            var file = PrefabAssets.FileOf(data.SourceGuid)
                ?? throw new InvalidOperationException("The Prefab asset of the instance could not be loaded.");
            if (assetPath != null && !string.Equals(SceneFiles.ProjectRelative(assetPath), file.Path, StringComparison.Ordinal))
                throw new NotSupportedException($"Unbound applies an instance's overrides to its own prefab ({file.Path}) only, not to {assetPath} yet");
            return file;
        }

        /// <summary>A reference that cannot go into an asset: an object of a scene.</summary>
        static bool SceneObject(Object o) => o is not null && o != null && !o.IsPersistentAsset;

        /// <summary>References of an instance's object as its prefab's: the instance's objects as their
        /// sources, a scene's objects as none.</summary>
        static Func<Object, Object> ForAsset(Func<Object, Object> toSource) => x =>
        {
            var mapped = toSource(x);
            return SceneObject(mapped) && (mapped is GameObject || mapped is Component) ? null : mapped;
        };

        static void Dirty(Object o, InteractionMode mode)
        {
            if (mode == InteractionMode.UserAction && GameObjectOf(o)?.scene.Data is SceneData scene) EditorSceneManager.Dirty(scene);
        }

        static void RemoveStored(PrefabInstanceData data, Object o, Func<string, bool> selected)
        {
            var link = PrefabLinks.Of(o);
            if (link == null) return;
            PrefabRecords.Drop(o);
            int removed = data.Stored.RemoveAll(m => !m.Target.IsNull && m.Target.FileId == link.SourceFileId
                && string.Equals(m.Target.Guid ?? data.SourceGuid, link.SourceGuid, StringComparison.OrdinalIgnoreCase) && selected(m.Path));
            if (removed > 0) data.Edited = true;
            foreach (var key in new List<(long, string)>(data.ReferenceObjects.Keys))
                if (key.Item1 == link.SourceFileId && selected(key.Item2)) data.ReferenceObjects.Remove(key);
        }

        // ------------------------------------------------------------------ apply

        /// <summary>What one apply takes to the prefab.</summary>
        sealed class ApplyPlan
        {
            /// <summary>Objects and the properties to apply (null: every override but the default ones).</summary>
            internal readonly List<(Object Instance, string Property)> Properties = new List<(Object, string)>();
            internal readonly List<Component> AddedComponents = new List<Component>();
            internal readonly List<(GameObject Instance, Component Asset)> RemovedComponents = new List<(GameObject, Component)>();
            internal readonly List<GameObject> AddedGameObjects = new List<GameObject>();
            internal bool Structural => AddedComponents.Count + RemovedComponents.Count + AddedGameObjects.Count > 0;
        }

        static void Apply(PrefabInstanceData data, LoadedFile file, ApplyPlan plan, InteractionMode mode, string name)
        {
            // Refused before anything changes, so the instance keeps its overrides.
            if (PrefabAssets.Refused(file)) return;
            var change = new PrefabAssets.Change(file);
            var refs = change.Refs;
            var snapshot = change.SnapshotOf(data) ?? new PrefabInstances.Snapshot { Refs = refs };
            var before = snapshot.Copy();
            var storedBefore = new List<(ObjectRef, string, string, ObjectRef)>(data.Stored);
            bool editedBefore = data.Edited;
            var toSource = PrefabInstances.ToSource(data);
            var forAsset = ForAsset(toSource);
            var assetStates = new List<(Object Asset, ObjectState Before)>();
            var applied = new List<Object>();

            foreach (var (o, property) in plan.Properties)
            {
                var source = PrefabLinks.Source(o);
                if (source == null || !snapshot.Values.TryGetValue(o, out var overrides)) continue;
                var chosen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (path, _) in overrides)
                    if (property == null ? !IsDefaultOverrideProperty(o, path) : PrefabValues.Within(path, property)) chosen.Add(path);
                var values = new List<(string, YText)>();
                foreach (var (path, value) in PrefabValues.Flatten(PrefabValues.Fields(o, toSource, refs)))
                {
                    if (!chosen.Contains(path)) continue;
                    // A reference to a scene object stays the instance's override (measured:
                    // tests/projects/scenesave prefab-api apply.mods.count).
                    if (value.Kind == YKind.Map && SceneObject(refs.ObjectOf(value))) continue;
                    values.Add((path, value));
                }
                if (values.Count == 0) continue;
                assetStates.Add((source, ObjectState.Capture(source)));
                PrefabValues.Write(source, values, refs);
                var done = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (path, _) in values) done.Add(path);
                snapshot.Forget(o, path => done.Contains(path));
                RemoveStored(data, o, path => done.Contains(path));
                applied.Add(o);
            }
            foreach (var o in applied)
            {
                // Measured: an applied object's change is published twice, then the instances' update.
                ObjectChangeEvents.NoteProperties(o);
                ObjectChangeEvents.NoteProperties(o);
            }

            var madeComponents = new List<(Component Instance, Component Asset)>();
            foreach (var c in plan.AddedComponents)
            {
                if (PrefabLinks.Source(c.m_GameObject) is not GameObject sourceGo) continue;
                madeComponents.Add((c, AssetComponent(sourceGo, c, forAsset, refs)));
                var scene = c.gameObject.scene;
                ObjectChangeEvents.Note(ObjectChangeKind.ChangeGameObjectStructureHierarchy, new ChangeGameObjectStructureHierarchyEventArgs(c.gameObject.GetInstanceID(), scene));
                ObjectChangeEvents.Note(ObjectChangeKind.ChangeGameObjectStructure, new ChangeGameObjectStructureEventArgs(c.gameObject.GetInstanceID(), scene));
            }
            foreach (var (go, asset) in plan.RemovedComponents)
            {
                snapshot.Removed.Remove(asset);
                Object.DestroyImmediate(asset, true);
                ObjectChangeEvents.NoteInstanceProperties(data.Handle, go.scene);
            }
            var madeObjects = new List<Dictionary<Object, Object>>();
            foreach (var go in plan.AddedGameObjects)
            {
                if (go.transform.parent == null || PrefabLinks.Source(go.transform.parent.m_GameObject) is not GameObject sourceParent) continue;
                madeObjects.Add(AssetHierarchy(go, sourceParent.transform, toSource, refs));
                var root = PrefabInstances.RootOf(data);
                if (root != null)
                    ObjectChangeEvents.Note(ObjectChangeKind.ChangeGameObjectStructureHierarchy, new ChangeGameObjectStructureHierarchyEventArgs(root.GetInstanceID(), root.scene));
            }

            bool written = change.Commit(() =>
            {
                foreach (var (instance, asset) in madeComponents) Link(instance, file, asset, data);
                foreach (var map in madeObjects)
                    foreach (var pair in map) Link(pair.Key, file, pair.Value, data);
            });
            if (!written) return;
            foreach (var (instance, asset) in madeComponents)
            {
                ObjectChangeEvents.Note(ObjectChangeKind.CreateAssetObject, new CreateAssetObjectEventArgs(new GUID(file.Guid), asset.GetInstanceID(), default));
                ObjectChangeEvents.Note(ObjectChangeKind.ChangeGameObjectStructure, new ChangeGameObjectStructureEventArgs(instance.gameObject.GetInstanceID(), instance.gameObject.scene));
            }
            foreach (var go in plan.AddedGameObjects)
                if (go != null && PrefabLinks.Of(go) != null)
                    ObjectChangeEvents.Note(ObjectChangeKind.CreateGameObjectHierarchy, new CreateGameObjectHierarchyEventArgs(go.GetInstanceID(), go.scene));
            foreach (var (o, _) in plan.Properties) Dirty(o, mode);
            if (mode != InteractionMode.UserAction) return;
            if (plan.Structural)
            {
                Undo.RegisterOperation(name,
                    () => Debug.LogError($"Unbound: undoing {name} is not supported (the prefab's new or removed objects are not restored)."),
                    () => { });
                return;
            }
            var assetAfter = new List<(Object Asset, ObjectState After)>();
            foreach (var (asset, _) in assetStates) assetAfter.Add((asset, ObjectState.Capture(asset)));
            var storedAfter = new List<(ObjectRef, string, string, ObjectRef)>(data.Stored);
            var after = snapshot.Copy();
            void Swap(List<(Object, ObjectState)> states, List<(ObjectRef, string, string, ObjectRef)> stored, bool edited, PrefabInstances.Snapshot overrides)
            {
                if (PrefabAssets.Refused(file)) return;
                var undoChange = new PrefabAssets.Change(file);
                undoChange.Replace(data, overrides.Copy());
                foreach (var (asset, state) in states) if (asset != null) state.Restore(asset);
                data.Stored.Clear();
                data.Stored.AddRange(stored);
                data.Edited = edited;
                foreach (var o in applied)
                {
                    ObjectChangeEvents.NoteProperties(o);
                    ObjectChangeEvents.NoteProperties(o);
                }
                undoChange.Commit();
            }
            Undo.RegisterOperation(name,
                () => Swap(assetStates, storedBefore, editedBefore, before),
                () => Swap(assetAfter, storedAfter, true, after));
        }

        static void Link(Object instance, LoadedFile file, Object asset, PrefabInstanceData data)
        {
            long id = PrefabAssets.IdOf(file, asset);
            if (id != 0 && instance != null) PrefabLinks.Set(instance, new PrefabLink { SourceGuid = file.Guid, SourceFileId = id, Instance = data });
        }

        /// <summary>A new component of a prefab asset's GameObject with another's values.</summary>
        static Component AssetComponent(GameObject assetGo, Component from, Func<Object, Object> remap, ValueReferences refs)
        {
            Component made;
            using (ObjectRegistry.AsAssets()) made = ComponentFactory.Create(from.GetType(), assetGo, deserializing: true);
            made.IsPersistentAsset = true;
            assetGo.m_Components.Add(made);
            PrefabValues.Write(made, PrefabValues.Flatten(PrefabValues.Fields(from, remap, refs)), refs);
            return made;
        }

        /// <summary>A copy of a GameObject hierarchy made a prefab asset's, under one of its
        /// Transforms (references into the copied hierarchy as the copies, others through
        /// <paramref name="remap"/>, a scene's objects as none). Originals to copies.</summary>
        static Dictionary<Object, Object> AssetHierarchy(GameObject from, Transform assetParent, Func<Object, Object> remap, ValueReferences refs)
        {
            var map = new Dictionary<Object, Object>(ReferenceEqualityComparer.Instance);
            void Make(Transform t, Transform parent)
            {
                var source = t.m_GameObject;
                GameObject go;
                using (ObjectRegistry.AsAssets())
                {
                    go = new GameObject(source.m_Name, bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                    map[source] = go;
                    foreach (var c in source.m_Components)
                    {
                        if (c == null || c.m_Destroyed) continue;
                        var made = ComponentFactory.Create(c.GetType(), go, deserializing: true);
                        made.IsPersistentAsset = true;
                        if (made is Transform made_t)
                        {
                            go.m_Transform = made_t;
                            go.m_Components.Insert(0, made_t);
                        }
                        else go.m_Components.Add(made);
                        map[c] = made;
                    }
                }
                var transform = go.m_Transform;
                transform.m_Parent = parent;
                parent.m_Children.Add(transform);
                foreach (var child in t.m_Children) Make(child, transform);
            }
            Make(from.transform, assetParent);
            assetParent.root.RebuildNativeHierarchy();
            var forAsset = ForAsset(x => x != null && map.TryGetValue(x, out var copy) ? copy : remap(x));
            foreach (var pair in map)
                PrefabValues.Write(pair.Value, PrefabValues.Flatten(PrefabValues.Fields(pair.Key, forAsset, refs)), refs);
            return map;
        }

        public static void ApplyPropertyOverride(SerializedProperty instanceProperty, string assetPath, InteractionMode action)
        {
            if (instanceProperty == null) throw new ArgumentNullException(nameof(instanceProperty));
            var target = instanceProperty.serializedObject.targetObject;
            var data = RequireInstance(target);
            var plan = new ApplyPlan();
            plan.Properties.Add((target, instanceProperty.propertyPath));
            Apply(data, PrefabOf(data, assetPath), plan, action, "Apply Property");
        }

        public static void ApplyObjectOverride(Object instanceComponentOrGameObject, string assetPath, InteractionMode action)
        {
            var data = RequireInstance(instanceComponentOrGameObject);
            var plan = new ApplyPlan();
            plan.Properties.Add((instanceComponentOrGameObject, null));
            Apply(data, PrefabOf(data, assetPath), plan, action, "Apply Object Override");
        }

        /// <summary>Every override of the instance: its objects' properties (not the root's name
        /// and pose), its added and removed components and its added GameObjects.</summary>
        public static void ApplyPrefabInstance(GameObject instanceRoot, InteractionMode action)
        {
            using var write = SessionImports.Write();
            var data = RequireInstance(instanceRoot);
            var plan = new ApplyPlan();
            foreach (var o in PrefabInstances.ObjectsOf(data))
            {
                plan.Properties.Add((o, null));
                if (o is not GameObject go) continue;
                foreach (var c in go.m_Components)
                    if (c != null && !c.m_Destroyed && PrefabLinks.Of(c) == null) plan.AddedComponents.Add(c);
                if (PrefabLinks.Source(go) is GameObject sourceGo)
                    foreach (var sc in sourceGo.m_Components)
                        if (sc != null && !sc.m_Destroyed && PrefabInstances.Counterpart(go, sc, data) == null) plan.RemovedComponents.Add((go, sc));
                foreach (var child in go.transform.m_Children)
                    if (PrefabLinks.Of(child.m_GameObject) == null) plan.AddedGameObjects.Add(child.m_GameObject);
            }
            Apply(data, PrefabOf(data, null), plan, action, "Apply Prefab Instance");
        }

        public static void ApplyPrefabInstances(GameObject[] instanceRoots, InteractionMode action)
        {
            if (instanceRoots == null) throw new ArgumentNullException(nameof(instanceRoots));
            foreach (var root in instanceRoots) ApplyPrefabInstance(root, action);
        }

        public static void ApplyAddedComponent(Component component, string assetPath, InteractionMode action)
        {
            if (component == null) throw new ArgumentNullException(nameof(component));
            var data = RequireInstance(component);
            if (!IsAddedComponentOverride(component)) throw new ArgumentException("Cannot apply component: it is not an added component override.", nameof(component));
            var plan = new ApplyPlan();
            plan.AddedComponents.Add(component);
            Apply(data, PrefabOf(data, assetPath), plan, action, "Apply Added Component");
        }

        public static void ApplyRemovedComponent(GameObject instanceGameObject, Component assetComponent, InteractionMode action)
        {
            if (instanceGameObject == null) throw new ArgumentNullException(nameof(instanceGameObject));
            if (assetComponent == null) throw new ArgumentNullException(nameof(assetComponent));
            var data = RequireInstance(instanceGameObject);
            var plan = new ApplyPlan();
            plan.RemovedComponents.Add((instanceGameObject, assetComponent));
            Apply(data, PrefabOf(data, null), plan, action, "Apply Removed Component");
        }

        public static void ApplyAddedGameObject(GameObject gameObject, string assetPath, InteractionMode action)
        {
            if (gameObject == null) throw new ArgumentNullException(nameof(gameObject));
            var data = RequireInstance(gameObject);
            if (!IsAddedGameObjectOverride(gameObject)) throw new ArgumentException("Cannot apply GameObject: it is not an added GameObject override.", nameof(gameObject));
            var plan = new ApplyPlan();
            plan.AddedGameObjects.Add(gameObject);
            Apply(data, PrefabOf(data, assetPath), plan, action, "Apply Added GameObject");
        }

        public static void ApplyAddedGameObjects(GameObject[] gameObjects, string assetPath, InteractionMode action)
        {
            if (gameObjects == null) throw new ArgumentNullException(nameof(gameObjects));
            foreach (var go in gameObjects) ApplyAddedGameObject(go, assetPath, action);
        }

        // ------------------------------------------------------------------ revert

        /// <summary>The instance takes its prefab's values again but for the overrides
        /// <paramref name="edit"/> keeps (its objects as they are otherwise).</summary>
        static void Revert(PrefabInstanceData data, Action<PrefabInstances.Snapshot> edit, Object changed, InteractionMode mode)
        {
            var snapshot = PrefabInstances.Capture(data, new ValueReferences());
            edit(snapshot);
            PrefabInstances.Merge(data, snapshot);
            Dirty(changed, mode);
        }

        static void RevertWithUndo(
            PrefabInstanceData data,
            Action removeStored,
            Action<PrefabInstances.Snapshot> edit,
            Object changed,
            InteractionMode mode,
            string undoName,
            Action afterMerge = null)
        {
            if (mode != InteractionMode.UserAction)
            {
                removeStored();
                Revert(data, edit, changed, mode);
                afterMerge?.Invoke();
                return;
            }

            var beforeSnapshot = PrefabInstances.Capture(data, new ValueReferences());
            var storedBefore = new List<(ObjectRef, string, string, ObjectRef)>(data.Stored);
            var refsBefore = new Dictionary<(long, string), Object>(data.ReferenceObjects);
            bool editedBefore = data.Edited;
            var removedGoRefsBefore = new List<ObjectRef>(data.RemovedGameObjectRefs);
            var conflictBefore = data.ConflictDroppedSources != null
                ? new HashSet<(GameObject, long)>(data.ConflictDroppedSources)
                : null;

            removeStored();
            var afterSnapshot = beforeSnapshot.Copy();
            edit(afterSnapshot);
            PrefabInstances.Merge(data, afterSnapshot.Copy());
            afterMerge?.Invoke();
            Dirty(changed, mode);

            var storedAfter = new List<(ObjectRef, string, string, ObjectRef)>(data.Stored);
            var refsAfter = new Dictionary<(long, string), Object>(data.ReferenceObjects);
            bool editedAfter = data.Edited;
            var removedGoRefsAfter = new List<ObjectRef>(data.RemovedGameObjectRefs);
            var conflictAfter = data.ConflictDroppedSources != null
                ? new HashSet<(GameObject, long)>(data.ConflictDroppedSources)
                : null;

            void Swap(
                List<(ObjectRef, string, string, ObjectRef)> stored,
                Dictionary<(long, string), Object> refObjs,
                bool edited,
                List<ObjectRef> removedGoRefs,
                HashSet<(GameObject, long)> conflictDropped,
                PrefabInstances.Snapshot overrides)
            {
                data.Stored.Clear();
                data.Stored.AddRange(stored);
                data.ReferenceObjects.Clear();
                foreach (var kv in refObjs) data.ReferenceObjects[kv.Key] = kv.Value;
                data.Edited = edited;
                data.RemovedGameObjectRefs.Clear();
                data.RemovedGameObjectRefs.AddRange(removedGoRefs);
                data.ConflictDroppedSources = conflictDropped != null ? new HashSet<(GameObject, long)>(conflictDropped) : null;

                // Destroy live counterparts of components/GameObjects that are marked removed in `overrides`
                // before merging so Undo of a RevertRemovedComponent/RevertPrefabInstance removes them cleanly.
                if (overrides.Removed.Count > 0 || overrides.RemovedGameObjects.Count > 0)
                {
                    Destruction.SuppressPrefabRemovedTracking++;
                    try
                    {
                        foreach (var o in PrefabInstances.ObjectsOf(data))
                        {
                            if (o == null || o.m_Destroyed) continue;
                            var source = PrefabLinks.Source(o);
                            if (source is Component sc && overrides.Removed.Contains(sc))
                                Object.DestroyImmediate(o);
                            else if (source is GameObject sgo && overrides.RemovedGameObjects.Contains(sgo))
                                Object.DestroyImmediate(o);
                        }
                    }
                    finally
                    {
                        Destruction.SuppressPrefabRemovedTracking--;
                    }
                }

                PrefabInstances.Merge(data, overrides.Copy());
                foreach (var o in PrefabInstances.ObjectsOf(data))
                {
                    if (o is MonoBehaviour mb && !mb.m_Destroyed)
                    {
                        if (overrides.Values.ContainsKey(mb)) PrefabRecords.Record(mb);
                        else PrefabRecords.Drop(mb);
                    }
                }
                PrefabInstances.Record(data);
                Dirty(changed, mode);
            }

            Undo.RegisterOperation(
                undoName,
                () => Swap(storedBefore, refsBefore, editedBefore, removedGoRefsBefore, conflictBefore, beforeSnapshot),
                () => Swap(storedAfter, refsAfter, editedAfter, removedGoRefsAfter, conflictAfter, afterSnapshot));
        }

        public static void RevertPropertyOverride(SerializedProperty instanceProperty, InteractionMode action)
        {
            if (instanceProperty == null) throw new ArgumentNullException(nameof(instanceProperty));
            var target = instanceProperty.serializedObject.targetObject;
            var data = RequireInstance(target);
            var property = instanceProperty.propertyPath;
            RevertWithUndo(
                data,
                () => RemoveStored(data, target, path => PrefabValues.Within(path, property)),
                s => s.Forget(target, path => PrefabValues.Within(path, property)),
                target,
                action,
                "Revert Property Override");
            ObjectChangeEvents.NoteProperties(target);
        }

        public static void RevertObjectOverride(Object instanceComponentOrGameObject, InteractionMode action)
        {
            var data = RequireInstance(instanceComponentOrGameObject);
            var o = instanceComponentOrGameObject;
            RevertWithUndo(
                data,
                () => RemoveStored(data, o, path => !IsDefaultOverrideProperty(o, path)),
                s => s.Forget(o, path => !IsDefaultOverrideProperty(o, path)),
                o,
                action,
                "Revert Object Override");
            ObjectChangeEvents.NoteProperties(o);
        }

        public static void RevertAddedComponent(Component component, InteractionMode action)
        {
            if (component == null) throw new ArgumentNullException(nameof(component));
            RequireInstance(component);
            if (!IsAddedComponentOverride(component)) throw new ArgumentException("Cannot revert component: it is not an added component override.", nameof(component));
            var go = component.gameObject;
            Dirty(go, action);
            if (action == InteractionMode.UserAction) Undo.DestroyObjectImmediate(component);
            else
            {
                Object.DestroyImmediate(component);
                ObjectChangeEvents.Note(ObjectChangeKind.ChangeGameObjectStructure, new ChangeGameObjectStructureEventArgs(go.GetInstanceID(), go.scene));
            }
        }

        public static void RevertAddedGameObject(GameObject gameObject, InteractionMode action)
        {
            if (gameObject == null) throw new ArgumentNullException(nameof(gameObject));
            RequireInstance(gameObject);
            if (!IsAddedGameObjectOverride(gameObject)) throw new ArgumentException("Cannot revert GameObject: it is not an added GameObject override.", nameof(gameObject));
            Dirty(gameObject, action);
            if (action == InteractionMode.UserAction) Undo.DestroyObjectImmediate(gameObject);
            else
            {
                var parent = gameObject.transform.parent;
                var (id, scene) = (gameObject.GetInstanceID(), gameObject.scene);
                Object.DestroyImmediate(gameObject);
                ObjectChangeEvents.Note(ObjectChangeKind.DestroyGameObjectHierarchy, new DestroyGameObjectHierarchyEventArgs(id, ObjectChangeEvents.ParentId(parent), scene));
            }
        }

        public static void RevertRemovedComponent(GameObject instanceGameObject, Component assetComponent, InteractionMode action)
        {
            if (instanceGameObject == null) throw new ArgumentNullException(nameof(instanceGameObject));
            if (assetComponent == null) throw new ArgumentNullException(nameof(assetComponent));
            var data = RequireInstance(instanceGameObject);
            ObjectChangeEvents.NoteProperties(instanceGameObject);
            RevertWithUndo(
                data,
                () => { },
                s => s.Removed.Remove(assetComponent),
                instanceGameObject,
                action,
                "Revert Removed Component");
            // Measured: the component made again is published as a created object of no asset.
            if (PrefabInstances.Counterpart(instanceGameObject, assetComponent, data) is Component made)
                ObjectChangeEvents.Note(ObjectChangeKind.CreateAssetObject, new CreateAssetObjectEventArgs(default, made.GetInstanceID(), default));
            ObjectChangeEvents.Note(ObjectChangeKind.ChangeGameObjectStructure, new ChangeGameObjectStructureEventArgs(instanceGameObject.GetInstanceID(), instanceGameObject.scene));
        }

        /// <summary>Every override but the root's name and pose: added components and GameObjects
        /// go, removed components come back, every object takes its prefab's values.</summary>
        public static void RevertPrefabInstance(GameObject instanceRoot, InteractionMode action)
        {
            var data = RequireInstance(instanceRoot);
            var objects = PrefabInstances.ObjectsOf(data);
            foreach (var o in objects)
            {
                if (o is not GameObject go || go == null) continue;
                foreach (var c in go.m_Components.ToArray())
                    if (c != null && !c.m_Destroyed && !(c is Transform) && PrefabLinks.Of(c) == null)
                    {
                        if (action == InteractionMode.UserAction) Undo.DestroyObjectImmediate(c);
                        else Object.DestroyImmediate(c);
                    }
                foreach (var child in go.transform.m_Children.ToArray())
                    if (PrefabLinks.Of(child.m_GameObject) == null)
                    {
                        if (action == InteractionMode.UserAction) Undo.DestroyObjectImmediate(child.m_GameObject);
                        else Object.DestroyImmediate(child.m_GameObject);
                    }
            }
            RevertWithUndo(
                data,
                () =>
                {
                    foreach (var o in objects) RemoveStored(data, o, path => !IsDefaultOverrideProperty(o, path));
                },
                s =>
                {
                    foreach (var o in objects) s.Forget(o, path => !IsDefaultOverrideProperty(o, path));
                    s.Removed.Clear();
                    s.RemovedGameObjects.Clear();
                },
                instanceRoot,
                action,
                "Revert Prefab Instance",
                afterMerge: () =>
                {
                    data.RemovedGameObjectRefs.Clear();
                    data.ConflictDroppedSources?.Clear();
                });
            var root = PrefabInstances.RootOf(data);
            if (root != null)
                ObjectChangeEvents.Note(ObjectChangeKind.ChangeGameObjectStructureHierarchy, new ChangeGameObjectStructureHierarchyEventArgs(root.GetInstanceID(), root.scene));
        }

        // ------------------------------------------------------------------ modifications

        /// <summary>The instance's modifications become these (ordered by target, as the Editor keeps
        /// them) and its objects take its prefab's values with them (measured: tests/projects/scenesave
        /// prefab-api set.*: no callback, the scene not dirtied).</summary>
        public static void SetPropertyModifications(Object targetPrefab, PropertyModification[] modifications)
        {
            if (modifications == null) throw new ArgumentNullException(nameof(modifications));
            var data = RequireInstance(targetPrefab);
            var refs = new ValueReferences();
            data.Stored.Clear();
            data.ReferenceObjects.Clear();
            foreach (var m in modifications)
            {
                if (m == null) continue;
                var target = m.target != null && AssetDatabaseRuntime.TryGetLocation(m.target, out var guid, out var fileId) ? new ObjectRef(fileId, guid, 3) : default;
                var reference = default(ObjectRef);
                if (m.objectReference != null)
                {
                    if (AssetDatabaseRuntime.TryGetLocation(m.objectReference, out var refGuid, out var refId)) reference = new ObjectRef(refId, refGuid, 2);
                    data.ReferenceObjects[(target.FileId, m.propertyPath ?? "")] = m.objectReference;
                }
                data.Stored.Add((target, m.propertyPath ?? "", m.value ?? "", reference));
            }
            data.OrderByTarget();
            data.Edited = true;
            var snapshot = new PrefabInstances.Snapshot { Refs = refs };
            foreach (var o in PrefabInstances.ObjectsOf(data))
            {
                var link = PrefabLinks.Of(o);
                var paths = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (path, _) in PrefabValues.Flatten(PrefabValues.Fields(o, null, refs))) paths.Add(path);
                foreach (var m in data.Stored)
                {
                    if (m.Target.IsNull || m.Target.FileId != link.SourceFileId || !string.Equals(m.Target.Guid ?? data.SourceGuid, link.SourceGuid, StringComparison.OrdinalIgnoreCase)) continue;
                    data.ReferenceObjects.TryGetValue((m.Target.FileId, m.Path), out var referenced);
                    if (paths.Contains(m.Path))
                    {
                        var value = referenced != null || !m.Reference.IsNull
                            ? SceneFiles.FlowValue(refs.Text(referenced))
                            : YText.Scalar(UnityYamlWriter.Scalar(m.Value));
                        if (!snapshot.Values.TryGetValue(o, out var list)) snapshot.Values[o] = list = new List<(string, YText)>();
                        list.Add((m.Path, value));
                    }
                    else
                    {
                        if (!snapshot.Unmatched.TryGetValue(o, out var unmatched)) snapshot.Unmatched[o] = unmatched = new List<(string, string, Object)>();
                        unmatched.Add((m.Path, m.Value, referenced));
                    }
                }
            }
            PrefabInstances.Merge(data, snapshot);
        }

        public static List<AddedComponent> GetAddedComponents(GameObject prefabInstance)
        {
            var data = RequireOverridesInstance(prefabInstance);
            var list = new List<AddedComponent>();
            foreach (var o in PrefabInstances.ObjectsOf(data))
                if (o is GameObject go)
                    foreach (var c in go.m_Components)
                        if (c != null && !c.m_Destroyed && PrefabLinks.Of(c) == null) list.Add(new AddedComponent { instanceComponent = c });
            return list;
        }

        public static List<RemovedComponent> GetRemovedComponents(GameObject prefabInstance)
        {
            var data = RequireOverridesInstance(prefabInstance);
            var list = new List<RemovedComponent>();
            foreach (var o in PrefabInstances.ObjectsOf(data))
                if (o is GameObject go && PrefabLinks.Source(go) is GameObject sourceGo)
                    foreach (var sc in sourceGo.m_Components)
                        if (sc != null && !sc.m_Destroyed && PrefabInstances.Counterpart(go, sc, data) == null)
                            list.Add(new RemovedComponent { containingInstanceGameObject = go, assetComponent = sc });
            return list;
        }

        public static List<AddedGameObject> GetAddedGameObjects(GameObject prefabInstance)
        {
            var data = RequireOverridesInstance(prefabInstance);
            var list = new List<AddedGameObject>();
            foreach (var o in PrefabInstances.ObjectsOf(data))
                if (o is GameObject go)
                    for (int i = 0; i < go.transform.m_Children.Count; i++)
                        if (PrefabLinks.Of(go.transform.m_Children[i].m_GameObject) == null)
                            list.Add(new AddedGameObject { instanceGameObject = go.transform.m_Children[i].m_GameObject, siblingIndex = i });
            return list;
        }

        /// <summary>As GetObjectOverrides checks its argument (measured: tests/projects/scenesave
        /// overrides.null, overrides.plain).</summary>
        static PrefabInstanceData RequireOverridesInstance(GameObject prefabInstance)
        {
            if (prefabInstance == null) throw new ArgumentNullException(nameof(prefabInstance));
            if (!IsPartOfPrefabInstance(prefabInstance)) throw new ArgumentException("Provided GameObject is not a Prefab instance");
            return PrefabLinks.Of(GetOutermostPrefabInstanceRoot(prefabInstance))?.Instance;
        }

        public static event Action<GameObject, PrefabUnpackMode> prefabInstanceUnpacking;
        public static event Action<GameObject, PrefabUnpackMode> prefabInstanceUnpacked;

        /// <summary>Unpacks an outermost prefab instance (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/prefabdebug pf.unpack.*).</summary>
        public static void UnpackPrefabInstance(GameObject instanceRoot, PrefabUnpackMode unpackMode, InteractionMode action)
        {
            if (instanceRoot == null) throw new ArgumentNullException(nameof(instanceRoot));
            if (!IsPartOfNonAssetPrefabInstance(instanceRoot))
                throw new ArgumentException("UnpackPrefabInstance must be called with a Prefab instance.");
            if (!IsOutermostPrefabInstanceRoot(instanceRoot))
                throw new ArgumentException("UnpackPrefabInstance must be called with a root Prefab instance GameObject.");

            if (action == InteractionMode.UserAction)
            {
                const string undoActionName = "Unpack Prefab instance";
                var before = CaptureHierarchyLinks(instanceRoot.transform);
                UnpackPrefabInstanceAndReturnNewOutermostRoots(instanceRoot, unpackMode);
                var after = CaptureHierarchyLinks(instanceRoot.transform);
                Dirty(instanceRoot, action);
                Undo.RegisterOperation(undoActionName, () => RestoreHierarchyLinks(before), () => RestoreHierarchyLinks(after));
            }
            else
            {
                UnpackPrefabInstanceAndReturnNewOutermostRoots(instanceRoot, unpackMode);
            }
        }

        /// <summary>Unpacks <paramref name="instanceRoot"/> and returns any newly outermost nested or
        /// variant-base prefab instance roots (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/prefabdebug pf.unpack.*).</summary>
        public static GameObject[] UnpackPrefabInstanceAndReturnNewOutermostRoots(GameObject instanceRoot, PrefabUnpackMode unpackMode)
        {
            if (instanceRoot == null) throw new ArgumentNullException(nameof(instanceRoot));

            prefabInstanceUnpacking?.Invoke(instanceRoot, unpackMode);
            if (instanceRoot == null)
                throw new InvalidOperationException($"The input '{nameof(instanceRoot)}' was destroyed in the prefabInstanceUnpacking callback");

            var newRoots = new List<GameObject>();
            if (IsPartOfNonAssetPrefabInstance(instanceRoot) && IsOutermostPrefabInstanceRoot(instanceRoot))
            {
                var outer = PrefabLinks.Of(instanceRoot)?.Instance;
                if (outer != null)
                {
                    if (unpackMode == PrefabUnpackMode.Completely)
                    {
                        UnlinkHierarchyCompletely(instanceRoot.transform);
                    }
                    else
                    {
                        var promoted = new Dictionary<PrefabInstanceData, (PrefabInstanceData NewInst, GameObject Root)>(ReferenceEqualityComparer.Instance);
                        var remappedTargets = new Dictionary<(string Guid, long FileId), (PrefabInstanceData NewInst, ObjectRef NewTarget)>();
                        UnpackOutermostWalk(instanceRoot.transform, outer, promoted, remappedTargets, newRoots);
                        PopulatePromotedOverrides(outer, promoted, remappedTargets);
                    }
                }
            }

            prefabInstanceUnpacked?.Invoke(instanceRoot, unpackMode);
            return newRoots.ToArray();
        }

        public static void UnpackAllInstancesOfPrefab(GameObject prefabRoot, PrefabUnpackMode unpackMode, InteractionMode action)
        {
            foreach (var instance in FindAllInstancesOfPrefab(prefabRoot))
                UnpackPrefabInstance(instance, unpackMode, action);
        }

        static List<(Object Target, PrefabLink Link)> CaptureHierarchyLinks(Transform root)
        {
            var list = new List<(Object, PrefabLink)>();
            void Walk(Transform t)
            {
                var go = t.m_GameObject;
                list.Add((go, PrefabLinks.Of(go)));
                foreach (var c in go.m_Components)
                    if (c != null) list.Add((c, PrefabLinks.Of(c)));
                for (int i = 0; i < t.m_Children.Count; i++)
                    Walk(t.m_Children[i]);
            }
            Walk(root);
            return list;
        }

        static void RestoreHierarchyLinks(List<(Object Target, PrefabLink Link)> snapshot)
        {
            foreach (var (target, link) in snapshot)
            {
                if (target == null) continue;
                if (link == null) PrefabLinks.Unlink(target);
                else PrefabLinks.Set(target, link);
            }
        }

        static void UnlinkHierarchyCompletely(Transform t)
        {
            var go = t.m_GameObject;
            PrefabLinks.Unlink(go);
            foreach (var c in go.m_Components)
                if (c != null) PrefabLinks.Unlink(c);
            for (int i = 0; i < t.m_Children.Count; i++)
                UnlinkHierarchyCompletely(t.m_Children[i]);
        }

        static void UnpackOutermostWalk(Transform t, PrefabInstanceData outer,
            Dictionary<PrefabInstanceData, (PrefabInstanceData NewInst, GameObject Root)> promoted,
            Dictionary<(string Guid, long FileId), (PrefabInstanceData NewInst, ObjectRef NewTarget)> remappedTargets,
            List<GameObject> newRoots)
        {
            var go = t.m_GameObject;
            var link = PrefabLinks.Of(go);
            if (link != null && link.Instance == outer)
            {
                var src = PrefabLinks.Source(go);
                var inner = PrefabLinks.Of(src);
                if (inner?.Instance == null)
                {
                    PrefabLinks.Unlink(go);
                    foreach (var c in go.m_Components)
                        if (c != null && PrefabLinks.Of(c)?.Instance == outer)
                            PrefabLinks.Unlink(c);
                }
                else
                {
                    if (!promoted.TryGetValue(inner.Instance, out var entry))
                    {
                        var newInst = new PrefabInstanceData
                        {
                            SourceGuid = inner.Instance.SourceGuid,
                            SourceMissing = inner.Instance.SourceMissing,
                            Edited = inner.Instance.Edited || outer.Edited,
                            InstantiatedStamp = PrefabRecordTiming.Stamp,
                        };
                        newInst.RemovedGameObjectRefs.AddRange(inner.Instance.RemovedGameObjectRefs);
                        entry = (newInst, go);
                        promoted[inner.Instance] = entry;
                        newRoots.Add(go);
                    }
                    remappedTargets[((link.SourceGuid ?? outer.SourceGuid ?? "").ToLowerInvariant(), link.SourceFileId)] =
                        (entry.NewInst, new ObjectRef(inner.SourceFileId, inner.SourceGuid ?? entry.NewInst.SourceGuid, 3));
                    PrefabLinks.Set(go, new PrefabLink
                    {
                        SourceGuid = inner.SourceGuid,
                        SourceFileId = inner.SourceFileId,
                        Instance = entry.NewInst,
                    });
                    foreach (var c in go.m_Components)
                    {
                        if (c == null) continue;
                        var cLink = PrefabLinks.Of(c);
                        if (cLink == null || cLink.Instance != outer) continue;
                        var cSrc = PrefabLinks.Source(c);
                        var cInner = PrefabLinks.Of(cSrc);
                        if (cInner != null && cInner.Instance == inner.Instance)
                        {
                            remappedTargets[((cLink.SourceGuid ?? outer.SourceGuid ?? "").ToLowerInvariant(), cLink.SourceFileId)] =
                                (entry.NewInst, new ObjectRef(cInner.SourceFileId, cInner.SourceGuid ?? entry.NewInst.SourceGuid, 3));
                            PrefabLinks.Set(c, new PrefabLink
                            {
                                SourceGuid = cInner.SourceGuid,
                                SourceFileId = cInner.SourceFileId,
                                Instance = entry.NewInst,
                            });
                        }
                        else
                        {
                            PrefabLinks.Unlink(c);
                        }
                    }
                }
            }
            for (int i = 0; i < t.m_Children.Count; i++)
                UnpackOutermostWalk(t.m_Children[i], outer, promoted, remappedTargets, newRoots);
        }

        static void PopulatePromotedOverrides(PrefabInstanceData outer,
            Dictionary<PrefabInstanceData, (PrefabInstanceData NewInst, GameObject Root)> promoted,
            Dictionary<(string Guid, long FileId), (PrefabInstanceData NewInst, ObjectRef NewTarget)> remappedTargets)
        {
            var seenPerInst = new Dictionary<PrefabInstanceData, HashSet<(long, string, string)>>(ReferenceEqualityComparer.Instance);
            static void UpsertStored(PrefabInstanceData inst, HashSet<(long, string, string)> seen, ObjectRef target, string path, string value, ObjectRef objRef)
            {
                var targetGuid = (target.Guid ?? inst.SourceGuid ?? "").ToLowerInvariant();
                var key = (target.FileId, targetGuid, path ?? "");
                if (!seen.Add(key))
                {
                    inst.Stored.RemoveAll(e => e.Target.FileId == target.FileId
                        && string.Equals(e.Target.Guid ?? inst.SourceGuid, target.Guid ?? inst.SourceGuid, StringComparison.OrdinalIgnoreCase)
                        && e.Path == path);
                }
                inst.Stored.Add((target, path, value, objRef));
            }

            foreach (var (innerInst, (newInst, root)) in promoted)
            {
                var seen = new HashSet<(long, string, string)>();
                seenPerInst[newInst] = seen;
                // 1. Default overrides from the live promoted instance root (matches Convert).
                GameObject assetRoot = null;
                if (!string.IsNullOrEmpty(newInst.SourceGuid))
                {
                    try { assetRoot = AssetDatabaseRuntime.LoadMain(newInst.SourceGuid, typeof(GameObject)) as GameObject; }
                    catch (Exception) { }
                }
                if (assetRoot != null)
                {
                    foreach (var (target, path) in DefaultOverrides(assetRoot))
                        if (AssetDatabaseRuntime.TryGetLocation(target, out var targetGuid, out var targetId))
                        {
                            Object live = target is GameObject ? root : root.transform;
                            UpsertStored(newInst, seen, new ObjectRef(targetId, targetGuid, 3), path, DefaultOverrideValue(live, path), default);
                        }
                }
                // 2. Carried-over modifications and ReferenceObjects from the promoted nested/variant instance (supersede Step 1 defaults).
                foreach (var m in innerInst.Stored)
                    UpsertStored(newInst, seen, m.Target, m.Path, m.Value, m.Reference);
                foreach (var kv in innerInst.ReferenceObjects)
                    newInst.ReferenceObjects[kv.Key] = kv.Value;
            }

            // 3. Carry over any outer instance modifications and ReferenceObjects targeting objects promoted into a new instance.
            foreach (var m in outer.Stored)
            {
                if (m.Target.IsNull) continue;
                var key = ((m.Target.Guid ?? outer.SourceGuid ?? "").ToLowerInvariant(), m.Target.FileId);
                if (!remappedTargets.TryGetValue(key, out var mapped)) continue;
                var seen = seenPerInst[mapped.NewInst];
                UpsertStored(mapped.NewInst, seen, mapped.NewTarget, m.Path, m.Value, m.Reference);
                if (outer.ReferenceObjects.TryGetValue((m.Target.FileId, m.Path), out var refObj))
                    mapped.NewInst.ReferenceObjects[(mapped.NewTarget.FileId, m.Path)] = refObj;
            }

            // 4. Finalize target order and record promoted MonoBehaviour overrides so GetPropertyModifications
            // and SaveScene observe retained variant/nested values immediately.
            foreach (var (_, (newInst, root)) in promoted)
            {
                newInst.OrderByTarget();
                foreach (var o in PrefabInstances.ObjectsOf(newInst, root))
                    if (o is MonoBehaviour) PrefabRecords.Record(o);
                PrefabInstances.Record(newInst);
            }
        }

        // ------------------------------------------------------------------ prefab assets and contents

        /// <summary>Writes a prefab asset Unbound loaded, after its objects were changed by script;
        /// its loaded instances take the change (measured: tests/projects/scenesave prefab-writes
        /// assetSave.*).</summary>
        public static GameObject SavePrefabAsset(GameObject asset, out bool savedSuccessfully)
        {
            using var write = SessionImports.Write();
            savedSuccessfully = false;
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            if (!IsPartOfPrefabAsset(asset) || asset.transform.parent != null)
                throw new ArgumentException("Can't save part of a Prefab: the GameObject must be the root of a Prefab asset.", nameof(asset));
            var file = PrefabAssets.FileOf(GuidOf(asset)) ?? throw new ArgumentException("The Prefab asset could not be found.", nameof(asset));
            var change = new PrefabAssets.Change(file, PrefabAssets.FileValues(file));
            savedSuccessfully = change.Commit();
            return file.MainObject as GameObject;
        }

        public static GameObject SavePrefabAsset(GameObject asset) => SavePrefabAsset(asset, out _);

        /// <summary>A prefab's contents, loaded for editing: a copy of its hierarchy in a preview
        /// scene of its own (not an instance, nor the asset), each object remembering its asset's.</summary>
        public static GameObject LoadPrefabContents(string assetPath)
        {
            if (assetPath == null) throw new ArgumentNullException(nameof(assetPath));
            var file = PrefabAssets.FileAt(SceneFiles.ProjectRelative(assetPath));
            if (file == null) throw new ArgumentException($"Path: {assetPath}, does not exist");
            return PrefabContents.Load(file, SceneFiles.ProjectRelative(assetPath));
        }

        /// <summary>A prefab's contents loaded for the scope's lifetime, then saved to the prefab
        /// and unloaded (the Scripting API's EditPrefabContentsScope).</summary>
        public partial struct EditPrefabContentsScope : IDisposable
        {
            public readonly string assetPath;
            public readonly GameObject prefabContentsRoot;

            public EditPrefabContentsScope(string assetPath)
            {
                this.assetPath = assetPath;
                prefabContentsRoot = LoadPrefabContents(assetPath);
            }

            public void Dispose()
            {
                SaveAsPrefabAsset(prefabContentsRoot, assetPath);
                UnloadPrefabContents(prefabContentsRoot);
            }
        }

#pragma warning disable CS0067 // Nothing asks it yet.
        /// <summary>Handlers that may refuse the recording of an object's prefab overrides. Kept;
        /// Unbound does not ask them (when the Editor does is not measured).</summary>
        internal static event Func<Object, bool> allowRecordingPrefabPropertyOverridesFor;
#pragma warning restore CS0067

        public static void UnloadPrefabContents(GameObject contentsRoot)
        {
            if (!PrefabContents.Unload(contentsRoot)) throw new ArgumentException("Specified object is not part of Prefab contents");
        }

        public static GameObject SaveAsPrefabAsset(GameObject instanceRoot, string assetPath) => SaveAsPrefabAsset(instanceRoot, assetPath, out _);

        /// <summary>A prefab's contents saved to its own or another file, a plain hierarchy or
        /// instance saved over an existing prefab, or a new prefab / variant saved to a new path
        /// (<see cref="PrefabAssets.Create"/>; matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/scenesave, tests/projects/prefabstructuralsaves).</summary>
        public static GameObject SaveAsPrefabAsset(GameObject instanceRoot, string assetPath, out bool success)
        {
            using var write = SessionImports.Write();
            success = false;
            var path = PrefabPath(instanceRoot, assetPath, connect: false);
            CheckMissingPrefabSource(instanceRoot, path);
            var file = PrefabAssets.FileAt(path);
            var contents = PrefabContents.Of(instanceRoot);
            if (file == null)
            {
                bool variant = contents == null && IsPartOfAnyPrefab(instanceRoot);
                if (variant && IsPartOfPrefabAsset(instanceRoot))
                {
                    if (!Compat.PrefabStructuralSavesMeasured || instanceRoot.transform.parent != null)
                        throw new NotSupportedException($"Unbound makes new prefabs of plain GameObjects, prefab contents and prefab instance roots in scenes only (not {instanceRoot.name} to {path})");
                    RequireNewPrefabPath(path);
                    file = PrefabAssets.Create(path, instanceRoot);
                    success = file != null;
                }
                else
                {
                    if (variant && !IsOutermostPrefabInstanceRoot(instanceRoot))
                        throw new NotSupportedException($"Unbound makes new prefabs of plain GameObjects, prefab contents and prefab instance roots in scenes only (not {instanceRoot.name} to {path})");
                    if (variant) RequireVariantSource(instanceRoot, path);
                    RequireNewPrefabPath(path);
                    file = PrefabAssets.Create(path, instanceRoot);
                    success = file != null;
                }
            }
            else if (contents != null && contents.File == file)
            {
                if (Compat.PrefabStructuralSavesMeasured)
                {
                    var ownInst = PrefabLinks.Of(instanceRoot)?.Instance;
                    bool connectedToOwn = ownInst != null
                        && string.Equals(ownInst.SourceGuid, file.Guid, StringComparison.OrdinalIgnoreCase);
                    CheckCyclicNestingForSave(instanceRoot, file, connectedToOwn ? ownInst : null);
                    success = connectedToOwn
                        ? PrefabContents.Replace(instanceRoot, file, matchHierarchy: true, ownInstance: ownInst)
                        : PrefabContents.Save(contents);
                }
                else success = PrefabContents.Save(contents);
            }
            else if (contents == null && !IsPartOfAnyPrefab(instanceRoot))
            {
                if (Compat.PrefabStructuralSavesMeasured) CheckCyclicNestingForSave(instanceRoot, file, ownInstance: null);
                success = PrefabContents.Replace(instanceRoot, file, matchHierarchy: Compat.PrefabStructuralSavesMeasured);
            }
            else if (Compat.PrefabStructuralSavesMeasured)
            {
                if (IsPartOfPrefabAsset(instanceRoot) && instanceRoot.transform.parent != null)
                    throw new NotSupportedException($"Unbound saves root prefab assets only (not {instanceRoot.name} to {path})");
                if (ReferenceEquals(instanceRoot, file.MainObject))
                {
                    success = new PrefabAssets.Change(file, PrefabAssets.FileValues(file)).Commit();
                }
                else
                {
                    var ownInst = PrefabLinks.Of(instanceRoot)?.Instance;
                    bool isOwnPrefab = ownInst != null && !IsPartOfPrefabAsset(instanceRoot)
                        && string.Equals(ownInst.SourceGuid, file.Guid, StringComparison.OrdinalIgnoreCase);
                    CheckCyclicNestingForSave(instanceRoot, file, isOwnPrefab ? ownInst : null);
                    success = PrefabContents.Replace(instanceRoot, file, matchHierarchy: true, ownInstance: isOwnPrefab ? ownInst : null);
                }
            }
            else throw new NotSupportedException($"Unbound saves a prefab's contents to its own file, or a plain GameObject over a prefab, only (not {instanceRoot.name} to {path})");
            return success ? file.MainObject as GameObject : null;
        }

        // Saving an instance (or a plain hierarchy holding nested instances) takes script changes
        // into modifications (scenesave prefab-nested variant.*; prefabdebug pf.save.plainNestedVal,
        // pf.save.connectPlainNestedVal, pf.unpack.var.state). Called inside PrefabAssets.Create
        // after CreateRefusal succeeds so refused writes leave state untouched.
        internal static void RecordHierarchyInstances(GameObject root)
        {
            var seen = new HashSet<PrefabInstanceData>(ReferenceEqualityComparer.Instance);
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                if (PrefabLinks.Of(t.m_GameObject)?.Instance is PrefabInstanceData inst && seen.Add(inst))
                {
                    foreach (var o in PrefabInstances.ObjectsOf(inst, t.m_GameObject))
                        if (o is MonoBehaviour) PrefabRecords.Record(o);
                    PrefabInstances.Record(inst);
                }
            }
        }

        public static GameObject SaveAsPrefabAssetAndConnect(GameObject instanceRoot, string assetPath, InteractionMode action) =>
            SaveAsPrefabAssetAndConnect(instanceRoot, assetPath, action, out _);

        /// <summary>
        /// Saves a hierarchy (plain GameObject, scene prefab instance, or loaded prefab contents)
        /// to a new or existing prefab asset and connects <paramref name="instanceRoot"/> to the
        /// saved prefab keeping its name, pose, and unapplicable scene references as overrides
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/scenesave prefab-writes connect.*,
        /// create-assets named.*, outside.*, tests/projects/prefabstructuralsaves). On unmeasured
        /// release families, overwriting an existing prefab or connecting an instance or contents
        /// remains refused.
        /// </summary>
        public static GameObject SaveAsPrefabAssetAndConnect(GameObject instanceRoot, string assetPath, InteractionMode action, out bool success)
        {
            using var write = SessionImports.Write();
            success = false;
            var path = PrefabPath(instanceRoot, assetPath, connect: true);
            CheckMissingPrefabSource(instanceRoot, path);
            var file = PrefabAssets.FileAt(path);
            var contents = PrefabContents.Of(instanceRoot);
            if (!Compat.PrefabStructuralSavesMeasured && (file != null || contents != null || IsPartOfAnyPrefab(instanceRoot)))
                throw new NotSupportedException($"Unbound saves and connects a plain GameObject to a new prefab only (not {instanceRoot.name} to {path})");

            if (file == null)
            {
                RequireNewPrefabPath(path);
                file = PrefabAssets.Create(path, instanceRoot);
                if (file == null) return null;
                var assetRoot = (GameObject)file.MainObject;
                UnlinkHierarchyCompletely(instanceRoot.transform);
                Connect(instanceRoot, assetRoot, action);
                success = true;
                return assetRoot;
            }

            var ownInst = PrefabLinks.Of(instanceRoot)?.Instance;
            bool isOwnPrefab = ownInst != null
                && string.Equals(ownInst.SourceGuid, file.Guid, StringComparison.OrdinalIgnoreCase);
            CheckCyclicNestingForSave(instanceRoot, file, isOwnPrefab ? ownInst : null);

            GameObject connectedAsset = (GameObject)file.MainObject;
            void ConnectInCommit(List<GameObject> updated)
            {
                UnlinkHierarchyCompletely(instanceRoot.transform);
                Convert(instanceRoot, connectedAsset,
                    new ConvertToPrefabInstanceSettings { changeRootNameToAssetName = false, recordPropertyOverridesOfMatches = true },
                    action, storeScripts: true);
                if (action == InteractionMode.UserAction)
                    ObjectChangeEvents.Note(ObjectChangeKind.ChangeGameObjectStructureHierarchy,
                        new ChangeGameObjectStructureHierarchyEventArgs(instanceRoot.GetInstanceID(), instanceRoot.scene));
                if (!updated.Contains(instanceRoot)) updated.Add(instanceRoot);
            }

            if (contents != null && contents.File == file && !isOwnPrefab)
                success = PrefabContents.Save(contents, ConnectInCommit, skipMergeRoot: instanceRoot);
            else
                success = PrefabContents.Replace(instanceRoot, file, matchHierarchy: true,
                    ownInstance: isOwnPrefab ? ownInst : null, beforeUpdated: ConnectInCommit,
                    skipMergeRoot: instanceRoot);

            if (!success) return null;
            if (action == InteractionMode.UserAction && PrefabLinks.Of(instanceRoot)?.Instance is PrefabInstanceData connected)
                ObjectChangeEvents.Note(ObjectChangeKind.CreateAssetObject,
                    new CreateAssetObjectEventArgs(default, connected.Handle.GetInstanceID(), default));
            return connectedAsset;
        }

        /// <summary>A plain hierarchy made an instance of the prefab saved from it (<see
        /// cref="SaveAsPrefabAssetAndConnect(GameObject, string, InteractionMode, out bool)"/>), keeping
        /// its values: where they differ from the prefab's (its name, references the prefab cannot
        /// hold), they are the instance's stored modifications.</summary>
        internal static void Connect(GameObject instanceRoot, GameObject assetRoot, InteractionMode action)
        {
            Convert(instanceRoot, assetRoot, new ConvertToPrefabInstanceSettings { changeRootNameToAssetName = false, recordPropertyOverridesOfMatches = true },
                action, storeScripts: true);
            if (!Compat.PrefabStructuralSavesMeasured || action == InteractionMode.UserAction)
                ObjectChangeEvents.Note(ObjectChangeKind.ChangeGameObjectStructureHierarchy, new ChangeGameObjectStructureHierarchyEventArgs(instanceRoot.GetInstanceID(), instanceRoot.scene));
            PrefabAssets.Updated(new List<GameObject> { instanceRoot });
            // A user action records the instance's handle as a created object for its undo, which
            // publishes it (Unity's PrefabUtility C#; the undo itself is not recorded by Unbound).
            if (action == InteractionMode.UserAction)
            {
                var handle = PrefabLinks.Of(instanceRoot).Instance.Handle;
                ObjectChangeEvents.Note(ObjectChangeKind.CreateAssetObject, new CreateAssetObjectEventArgs(default, handle.GetInstanceID(), default));
            }
        }

        /// <summary>Rejects saving a missing-prefab placeholder instance loaded from disk with
        /// Unity's exact ArgumentException (matches Unity 6000.0.71f1,
        /// tests/projects/prefabstructuralsaves).</summary>
        static void CheckMissingPrefabSource(GameObject instanceRoot, string path)
        {
            if (PrefabLinks.Of(instanceRoot)?.Instance is not PrefabInstanceData own || !own.SourceMissing) return;
            if (Compat.PrefabStructuralSavesMeasured)
                throw new ArgumentException("Can't save Prefab instance with missing asset and scene backup as a Prefab. You may unpack the instance and save the unpacked GameObjects as a Prefab.");
        }

        /// <summary>Rejects saving a hierarchy over <paramref name="targetFile"/> when any nested
        /// prefab instance inside it (or a variant root deriving from <paramref name="targetFile"/>)
        /// would introduce cyclic nesting (matches Unity 6000.0.71f1,
        /// tests/projects/prefabstructuralsaves).</summary>
        static void CheckCyclicNestingForSave(GameObject instanceRoot, LoadedFile targetFile, PrefabInstanceData ownInstance)
        {
            if (targetFile == null || string.IsNullOrEmpty(targetFile.Guid)) return;
            var seen = new HashSet<PrefabInstanceData>(ReferenceEqualityComparer.Instance);
            foreach (var t in instanceRoot.GetComponentsInChildren<Transform>(true))
            {
                if (PrefabLinks.Of(t.m_GameObject)?.Instance is not PrefabInstanceData inst || inst == ownInstance || !seen.Add(inst)) continue;
                if (string.IsNullOrEmpty(inst.SourceGuid)) continue;
                if (string.Equals(inst.SourceGuid, targetFile.Guid, StringComparison.OrdinalIgnoreCase)
                    || PrefabAssets.Chain(inst.SourceGuid).Contains(targetFile.Guid))
                    throw new ArgumentException("Cyclic nesting detected");
            }
        }

        /// <summary>The project path a prefab is saved to, after the argument checks in the order and
        /// with Unity's messages (measured for a null root, a path that is no prefab's and a missing
        /// folder: tests/projects/scenesave prefab-writes errors.*; the other checks unmeasured): the
        /// root, a persistent root to connect, part of an instance, then
        /// the path (valid, no folder there, no immutable folder, an existing folder) and, to connect,
        /// not under StreamingAssets.</summary>
        static string PrefabPath(GameObject instanceRoot, string assetPath, bool connect)
        {
            if (instanceRoot == null) throw new ArgumentNullException("Parameter root is null");
            if (connect && instanceRoot.IsPersistentAsset)
                throw new ArgumentException("Can't save persistent Objects and connect them to the saved Prefab");
            var outermost = GetOutermostPrefabInstanceRoot(instanceRoot);
            if (outermost != null && outermost != instanceRoot)
                throw new ArgumentException("Can't save part of a Prefab instance as a Prefab");
            if (string.IsNullOrEmpty(assetPath)) throw new ArgumentNullException("path is null or empty");
            if (!assetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Given path is not valid: '{assetPath}'");
            var path = SceneFiles.ProjectRelative(assetPath).Replace('\\', '/');
            if (Directory.Exists(Path.Combine(ProjectInfo.ProjectPath, path)))
                throw new ArgumentException($"Overwriting a folder with an Asset is not allowed: '{assetPath}'");
            // An asset folder of a package the project does not hold, its root included (the Editor
            // calls such a folder immutable: tests/projects/projectwrites 06.readonly.logs; inferred
            // for prefab saves, unmeasured); a
            // folder that is no asset folder falls through to the next check (Unity's PrefabUtility C#).
            var folder = Path.GetDirectoryName(path)?.Replace('\\', '/');
            if (!string.IsNullOrEmpty(folder) && AssetDatabase.IsImmutablePackagePath(folder)
                && (AssetDatabase.IsValidFolder(folder) || UnityEditor.PackageManager.PackageInfo.FindForAssetPath(folder)?.assetPath == folder))
                throw new ArgumentException($"Saving Prefab to immutable folder is not allowed: '{assetPath}'");
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(Path.Combine(ProjectInfo.ProjectPath, folder)))
                throw new ArgumentException($"Given path does not exist: '{assetPath}'");
            // The project's StreamingAssets folder (Unity's message; this check is unmeasured).
            if (connect && path.StartsWith("Assets/StreamingAssets/", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Can't connect a Prefab in the StreamingAssets folder to GameObjects in the scene. To save a Prefab to the StreamingAssets folder use SaveAsPrefabAsset instead.");
            return path;
        }

        /// <summary>A new prefab goes to the project's own assets, where no file is (a file there that
        /// is no prefab Unbound loads is not overwritten: unmeasured).</summary>
        static void RequireNewPrefabPath(string path)
        {
            if (!AssetDatabase.Editable(path))
                throw new NotSupportedException($"Unbound makes new prefabs in the project's own assets only (Assets/, or a package embedded or kept locally), not at {path}");
            if (File.Exists(Path.Combine(ProjectInfo.ProjectPath, path)))
                throw new NotSupportedException($"Unbound does not overwrite {path}: the file there is no prefab it can load");
        }

        /// <summary>On unmeasured release families, refuses variants of missing prefabs or of
        /// instances holding other instances; on 6000.0, both are supported (missing-prefab
        /// placeholders throw Unity's ArgumentException in <see cref="CheckMissingPrefabSource"/>).</summary>
        static void RequireVariantSource(GameObject instanceRoot, string path)
        {
            if (Compat.PrefabStructuralSavesMeasured) return;
            var own = PrefabLinks.Of(instanceRoot).Instance;
            if (own.SourceMissing)
                throw new NotSupportedException($"Unbound does not make new prefab variants of instances whose prefab is missing ({instanceRoot.name} to {path})");
            foreach (var t in instanceRoot.GetComponentsInChildren<Transform>(true))
                if (PrefabLinks.Of(t.m_GameObject)?.Instance is PrefabInstanceData data && data != own)
                    throw new NotSupportedException($"Unbound does not make new prefab variants of instances holding other prefab instances yet ({t.m_GameObject.name} in {path})");
        }

#pragma warning disable CS0618 // ReplacePrefabOptions is obsolete, as the methods taking it.
        [Obsolete("Use SaveAsPrefabAsset or SaveAsPrefabAssetAndConnect with a path instead.")]
        public static GameObject ReplacePrefab(GameObject go, Object targetPrefab, ReplacePrefabOptions replaceOptions)
        {
            if (go == null) throw new ArgumentNullException(nameof(go));
            var file = (targetPrefab == null ? null : PrefabAssets.FileOf(GuidOf(targetPrefab)))
                ?? throw new ArgumentException("The target is not a Prefab asset.", nameof(targetPrefab));
            if (replaceOptions != ReplacePrefabOptions.Default)
                throw new NotSupportedException($"Unbound replaces prefabs with ReplacePrefabOptions.Default only, not {replaceOptions}");
            return PrefabContents.Replace(go, file) ? file.MainObject as GameObject : null;
        }

        [Obsolete("Use SaveAsPrefabAsset with a path instead.")]
        public static GameObject ReplacePrefab(GameObject go, Object targetPrefab) => ReplacePrefab(go, targetPrefab, ReplacePrefabOptions.Default);

        // CreatePrefab is SaveAsPrefabAsset, or SaveAsPrefabAssetAndConnect as an automated action
        // with ConnectToPrefab (ReplaceNameBased is ignored), as Unity's PrefabUtility C# has it
        // (measured: tests/projects/scenesave prefab-api create.*).
        [Obsolete("Use SaveAsPrefabAsset instead.")]
        public static GameObject CreatePrefab(string path, GameObject go) => SaveAsPrefabAsset(go, path);

        [Obsolete("Use SaveAsPrefabAsset or SaveAsPrefabAssetAndConnect instead.")]
        public static GameObject CreatePrefab(string path, GameObject go, ReplacePrefabOptions options) =>
            (options & ReplacePrefabOptions.ConnectToPrefab) != 0
                ? SaveAsPrefabAssetAndConnect(go, path, InteractionMode.AutomatedAction)
                : SaveAsPrefabAsset(go, path);
#pragma warning restore CS0618

        // ------------------------------------------------------------------ conversion

        /// <summary>
        /// A plain GameObject made an instance of a prefab: its objects matched to the prefab's
        /// (by hierarchy: the root to the root, children by name in order, components by class in
        /// order), those not matched removed unless the settings keep them as added overrides, the
        /// prefab's objects it lacks made, every matched object taking the prefab's values unless
        /// the settings record them as overrides, the root renamed to the prefab's name made unique
        /// among its siblings (measured: tests/projects/scenesave prefab-api convert.*, the settings'
        /// defaults: prefab-writes settings.defaults; other match modes fail loudly).
        /// </summary>
        public static void ConvertToPrefabInstance(GameObject plainGameObject, GameObject prefabAssetRoot, ConvertToPrefabInstanceSettings settings, InteractionMode mode) =>
            Convert(plainGameObject, prefabAssetRoot, settings, mode, storeScripts: false);

        /// <summary><see cref="ConvertToPrefabInstance"/>; <paramref name="storeScripts"/>: the scripts'
        /// differences from the prefab are stored modifications (their changes need no record).</summary>
        static void Convert(GameObject plainGameObject, GameObject prefabAssetRoot, ConvertToPrefabInstanceSettings settings, InteractionMode mode, bool storeScripts)
        {
            if (plainGameObject == null) throw new ArgumentNullException(nameof(plainGameObject));
            if (prefabAssetRoot == null) throw new ArgumentNullException(nameof(prefabAssetRoot));
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (IsPartOfAnyPrefab(plainGameObject)) throw new ArgumentException("The GameObject to convert must be a plain GameObject, not part of a Prefab.", nameof(plainGameObject));
            if (!IsPartOfPrefabAsset(prefabAssetRoot) || prefabAssetRoot.transform.parent != null)
                throw new ArgumentException("The Prefab to convert to must be the root of a Prefab asset.", nameof(prefabAssetRoot));
            if (settings.objectMatchMode != ObjectMatchMode.ByHierarchy)
                throw new NotSupportedException($"Unbound converts to prefab instances with ObjectMatchMode.ByHierarchy only, not {settings.objectMatchMode}");
            var guid = GuidOf(prefabAssetRoot);
            var data = new PrefabInstanceData { SourceGuid = guid };
            void Match(GameObject plain, GameObject asset)
            {
                LinkTo(plain, asset, data);
                var used = new HashSet<Component>(ReferenceEqualityComparer.Instance);
                foreach (var c in plain.m_Components.ToArray())
                {
                    if (c == null || c.m_Destroyed) continue;
                    Component found = null;
                    foreach (var ac in asset.m_Components)
                        if (ac != null && !ac.m_Destroyed && ac.GetType() == c.GetType() && used.Add(ac)) { found = ac; break; }
                    if (found != null) LinkTo(c, found, data);
                    else if (!settings.componentsNotMatchedBecomesOverride && !(c is Transform)) Object.DestroyImmediate(c);
                }
                var usedChildren = new HashSet<Transform>(ReferenceEqualityComparer.Instance);
                foreach (var child in plain.transform.m_Children.ToArray())
                {
                    Transform found = null;
                    foreach (var ac in asset.transform.m_Children)
                        if (ac.m_GameObject.m_Name == child.m_GameObject.m_Name && usedChildren.Add(ac)) { found = ac; break; }
                    if (found != null) Match(child.m_GameObject, found.m_GameObject);
                    else if (!settings.gameObjectsNotMatchedBecomesOverride) Object.DestroyImmediate(child.m_GameObject);
                }
            }
            Match(plainGameObject, prefabAssetRoot);
            if (settings.changeRootNameToAssetName)
                plainGameObject.m_Name = UniqueSiblingName(plainGameObject, prefabAssetRoot.m_Name);
            foreach (var (target, path) in DefaultOverrides(prefabAssetRoot))
                if (AssetDatabaseRuntime.TryGetLocation(target, out var targetGuid, out var targetId))
                {
                    Object live = target is GameObject ? plainGameObject : plainGameObject.transform;
                    data.Stored.Add((new ObjectRef(targetId, targetGuid, 3), path, DefaultOverrideValue(live, path), default));
                }
            // Stored first: the capture keeps the live value of every stored path.
            if (storeScripts) StoreScriptDifferences(data);
            data.OrderByTarget();
            var refs = new ValueReferences();
            var snapshot = PrefabInstances.Capture(data, refs, liveDifferences: settings.recordPropertyOverridesOfMatches);
            // The prefab's objects the plain one lacks are made (none is a removed override).
            snapshot.Removed.Clear();
            PrefabInstances.Merge(data, snapshot);
            // The instance it becomes holds its values as taken (unmeasured: convert.* rows read
            // the modifications after an update).
            PrefabInstances.Record(data);
            Dirty(plainGameObject, mode);
        }

        /// <summary>Stores each value an instance's scripts have that differs from their source's as a
        /// modification of the instance (a reference by its object), as an instance's file holds them
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/scenesave create-assets outside.*).</summary>
        static void StoreScriptDifferences(PrefabInstanceData data)
        {
            var refs = new ValueReferences();
            var toSource = PrefabInstances.ToSource(data);
            foreach (var o in PrefabInstances.ObjectsOf(data))
            {
                if (o is not MonoBehaviour || PrefabLinks.Of(o) is not PrefabLink link || PrefabLinks.Source(o) is not Object source) continue;
                var before = PrefabValues.ByPath(PrefabValues.Flatten(PrefabValues.Fields(source, null, refs)));
                foreach (var (path, value) in PrefabValues.Flatten(PrefabValues.Fields(o, toSource, refs)))
                {
                    if (before.TryGetValue(path, out var was) && PrefabValues.Same(was, value)) continue;
                    bool reference = value.Kind == YKind.Map;
                    data.Stored.Add((new ObjectRef(link.SourceFileId, link.SourceGuid, 3), path, reference ? "" : value.Text, default));
                    if (reference) data.ReferenceObjects[(link.SourceFileId, path)] = refs.ObjectOf(value);
                    data.Edited = true;
                }
            }
        }

        static void LinkTo(Object instance, Object asset, PrefabInstanceData data)
        {
            if (AssetDatabaseRuntime.TryGetLocation(asset, out var guid, out var fileId))
                PrefabLinks.Set(instance, new PrefabLink { SourceGuid = guid, SourceFileId = fileId, Instance = data });
        }

        /// <summary>A name no other sibling has: the name, else "name (n)" with the smallest n from 1.</summary>
        static string UniqueSiblingName(GameObject go, string name)
        {
            var taken = new HashSet<string>(StringComparer.Ordinal);
            var parent = go.transform.parent;
            if (parent != null)
            {
                foreach (var t in parent.m_Children) if (t.m_GameObject != go) taken.Add(t.m_GameObject.m_Name);
            }
            else if (go.scene.Data is SceneData scene)
            {
                foreach (var root in scene.Roots) if (root != null && root != go) taken.Add(root.m_Name);
            }
            if (!taken.Contains(name)) return name;
            for (int n = 1; ; n++)
            {
                var candidate = $"{name} ({n})";
                if (!taken.Contains(candidate)) return candidate;
            }
        }
    }

    [Flags]
    [Obsolete("This has turned into the more explicit APIs, SavePrefabAsset, SaveAsPrefabAsset, SaveAsPrefabAssetAndConnect")]
    public enum ReplacePrefabOptions
    {
        Default = 0,
        ConnectToPrefab = 1,
        ReplaceNameBased = 2,
    }

    public enum ObjectMatchMode
    {
        NoMatchingPerformed = 0,
        ByName = 1,
        ByHierarchy = 2,
    }

    /// <summary>The settings of PrefabUtility.ConvertToPrefabInstance; a new one has the
    /// release's defaults (measured: tests/projects/scenesave prefab-writes settings.defaults).</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public partial class ConvertToPrefabInstanceSettings
    {
        public ConvertToPrefabInstanceSettings() { }

        public ObjectMatchMode objectMatchMode { get; set; } = ObjectMatchMode.ByHierarchy;
        public bool componentsNotMatchedBecomesOverride { get; set; }
        public bool gameObjectsNotMatchedBecomesOverride { get; set; }
        public bool recordPropertyOverridesOfMatches { get; set; }
        public bool changeRootNameToAssetName { get; set; } = true;
        public bool logInfo { get; set; }
    }
}

namespace UnityEditor.SceneManagement
{
    public partial class ObjectOverride
    {
        public override void Apply(string prefabAssetPath, InteractionMode mode) => PrefabUtility.ApplyObjectOverride(instanceObject, prefabAssetPath, mode);

        public override void Revert(InteractionMode mode) => PrefabUtility.RevertObjectOverride(instanceObject, mode);
    }

    public partial class AddedComponent : PrefabOverride
    {
        public AddedComponent() { }

        public Component instanceComponent { get; set; }

        public override void Apply(string prefabAssetPath, InteractionMode mode) => PrefabUtility.ApplyAddedComponent(instanceComponent, prefabAssetPath, mode);

        public override void Revert(InteractionMode mode) => PrefabUtility.RevertAddedComponent(instanceComponent, mode);

        [Unbound.EditorFaithful("an added component has no object in the prefab (unmeasured)")]
        public override Object GetAssetObject() => null;

        internal override Object GetObject() => instanceComponent;
    }

    public partial class RemovedComponent : PrefabOverride
    {
        public RemovedComponent() { }

        public GameObject containingInstanceGameObject { get; set; }

        public Component assetComponent { get; set; }

        public override void Apply(string prefabAssetPath, InteractionMode mode) => PrefabUtility.ApplyRemovedComponent(containingInstanceGameObject, assetComponent, mode);

        public override void Revert(InteractionMode mode) => PrefabUtility.RevertRemovedComponent(containingInstanceGameObject, assetComponent, mode);

        public override Object GetAssetObject() => assetComponent;

        internal override Object GetObject() => assetComponent;
    }

    public partial class AddedGameObject : PrefabOverride
    {
        public AddedGameObject() { }

        public GameObject instanceGameObject { get; set; }

        public int siblingIndex { get; set; }

        public override void Apply(string prefabAssetPath, InteractionMode mode) => PrefabUtility.ApplyAddedGameObject(instanceGameObject, prefabAssetPath, mode);

        public override void Revert(InteractionMode mode) => PrefabUtility.RevertAddedGameObject(instanceGameObject, mode);

        [Unbound.EditorFaithful("an added GameObject has no object in the prefab (unmeasured)")]
        public override Object GetAssetObject() => null;

        internal override Object GetObject() => instanceGameObject;
    }
}
