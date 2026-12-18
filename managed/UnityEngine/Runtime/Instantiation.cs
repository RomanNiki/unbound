using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>Object.Instantiate: clones a GameObject hierarchy (or a single asset object) the way
    /// Unity does, through serialization: serialized state is copied, references inside the cloned
    /// hierarchy point to the clones, and the clones wake up once they are all built.</summary>
    internal static class Instantiation
    {
        /// <summary>Engine objects that are not GameObjects or components clone through this.</summary>
        internal interface ICloneable
        {
            Object CloneObject();
        }

        internal static Object Clone(Object original, Transform parent, bool instantiateInWorldSpace, Vector3? position, Quaternion? rotation)
        {
            var sourceGo = original as GameObject ?? (original as Component)?.m_GameObject;
            if (sourceGo != null)
                return CloneGameObject(original, sourceGo, parent, instantiateInWorldSpace, position, rotation);

            Object clone;
            if (original is ScriptableObject so)
            {
                var copy = ScriptableObject.CreateInstanceWithoutCallbacks(so.GetType());
                // As Unity's: references to the original inside its data point at the copy
                // (an InputActionAsset's maps name their asset).
                new SerializedCopier(so, copy).CopyScriptObject(so, copy);
                // Named before it wakes: its Awake sees "(Clone)" (Unity 6000.0.71f1,
                // tests/projects/gameinterop ctor.data.instantiate).
                copy.m_Name = so.m_Name + "(Clone)";
                copy.RunCreationCallbacks();
                return copy;
            }
            else if (!AssetAdapters.TryClone(original, out clone))
            {
                throw new ArgumentException($"Instantiating an object of type {original.GetType().Name} is not supported.");
            }
            clone.m_Name = original is Shader ? original.m_Name : original.m_Name + "(Clone)";
            // A clip copy wakes once named (Unity 6000.0.71f1, tests/projects/animatorapi stream.instantiateClip).
            if (clone is AnimationClip clip) EditorHooks.Current.ClipAwake(clip);
            return clone;
        }

        /// <summary>Object.Instantiate with InstantiateParameters: the parent decides the scene, else
        /// the given scene; with a parent, explicit coordinates are local unless worldSpace.</summary>
        internal static Object Clone(Object original, InstantiateParameters parameters, Vector3? position, Quaternion? rotation)
        {
            var sourceGo = original as GameObject ?? (original as Component)?.m_GameObject;
            if (sourceGo == null) return Clone(original, null, false, null, null);
            var parent = WithoutPersistentParent(parameters.parent);
            var scene = TargetScene(parent, parameters.scene);
            var clone = Prepare(original, sourceGo, scene, "(Clone)", initNativeHierarchy: parent == null);
            Place(clone, parent, scene, parameters.worldSpace, !parameters.worldSpace, position, rotation);
            Activate(clone);
            return clone.Result;
        }

        /// <summary>A loaded prefab asset cannot parent a copy: the copy is made without a parent, in
        /// the scene a parentless copy goes to, after one error (Unity 6000.0.71f1,
        /// tests/projects/gameinterop hier.instantiate_under). An importer's own objects can.</summary>
        static Transform WithoutPersistentParent(Transform parent)
        {
            if (parent == null || !Hierarchy.IsLoadedPrefabAsset(parent)) return parent;
            Debug.LogError("Cannot instantiate objects with a parent which is persistent. New object will be created without a parent.");
            return null;
        }

        static Object CloneGameObject(Object original, GameObject sourceGo, Transform parent, bool instantiateInWorldSpace, Vector3? position, Quaternion? rotation)
        {
            parent = WithoutPersistentParent(parent);
            var scene = TargetScene(parent, default);
            var clone = Prepare(original, sourceGo, scene, "(Clone)", initNativeHierarchy: parent == null);
            Place(clone, parent, scene, instantiateInWorldSpace, false, position, rotation);
            Activate(clone);
            return clone.Result;
        }

        /// <summary>PrefabUtility.InstantiatePrefab: a copy named as the original, in the parent or
        /// scene given, whose objects <paramref name="linked"/> sees (originals to copies) before
        /// they wake up.</summary>
        internal static GameObject CloneLinked(GameObject original, Transform parent, Scene? scene, Action<Dictionary<Object, Object>> linked)
        {
            SceneHandle target = parent != null ? parent.m_GameObject.m_Scene
                : scene?.Data is SceneData d ? d.Handle : TargetScene(null, default);
            var clone = Prepare(original, original, target, "", initNativeHierarchy: parent == null);
            Place(clone, parent, target, false, false, null, null);
            linked?.Invoke(clone.Map);
            Activate(clone);
            return clone.RootGo;
        }

        /// <summary>Duplicates one or more scene GameObjects for
        /// <see cref="UnityEditor.GameObjectUtility.DuplicateGameObjects"/>: deduplicates repeated
        /// entries and descendants whose ancestor is already in <paramref name="sources"/>, clones
        /// all surviving hierarchies with one shared reference-remapping table so cross-references
        /// between duplicated peers point at each other's copies, places each clone right after its
        /// original sibling with a unique sibling name, registers Undo, and activates copies.</summary>
        internal static GameObject[] CloneMultipleForDuplicate(GameObject[] sources)
        {
            var uniqueSet = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
            var ordered = new List<GameObject>(sources.Length);
            for (int i = 0; i < sources.Length; i++)
            {
                var go = sources[i];
                if (go != null && uniqueSet.Add(go))
                    ordered.Add(go);
            }

            var roots = new List<GameObject>(ordered.Count);
            for (int i = 0; i < ordered.Count; i++)
            {
                var go = ordered[i];
                bool hasAncestorInSet = false;
                for (var p = go.m_Transform?.m_Parent; p != null; p = p.m_Parent)
                {
                    if (uniqueSet.Contains(p.m_GameObject))
                    {
                        hasAncestorInSet = true;
                        break;
                    }
                }
                if (!hasAncestorInSet)
                    roots.Add(go);
            }

            if (roots.Count == 0)
                return Array.Empty<GameObject>();

            var map = new Dictionary<Object, Object>(ReferenceEqualityComparer.Instance);
            var pairs = new List<(Component Source, Component Clone)>();
            var entries = new List<(GameObject Source, Transform CloneRoot, Transform Parent, SceneHandle Scene)>(roots.Count);

            for (int i = 0; i < roots.Count; i++)
            {
                var src = roots[i];
                var parent = src.m_Transform?.m_Parent;
                var scene = parent != null ? parent.m_GameObject.m_Scene
                    : SceneRegistry.Get(src.m_Scene) != null ? src.m_Scene : TargetScene(null, default);
                var rootClone = CloneTree(src.m_Transform, null, scene, map, pairs);
                rootClone.InitializeHierarchyStorage(allocated: false);
                entries.Add((src, rootClone, parent, scene));
            }

            CopyComponentPairs(map, pairs);

            foreach (var (from, to) in map)
                if (to is GameObject || to is Component)
                    to.CopyHideFlags(from);

            foreach (var (_, dst) in pairs)
                if (dst is Transform moved)
                    moved.InitializePoseSnapshot();

            string undoName = roots.Count == 1
                ? "Paste " + roots[0].m_Name
                : $"Paste {roots.Count} Objects";

            var result = new GameObject[entries.Count];
            var parentsToNotify = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
            using (PrefabRecordTiming.QuietScope.Begin())
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    var (src, cloneRoot, parent, scene) = entries[i];
                    var cloneGo = cloneRoot.m_GameObject;
                    int targetSiblingIndex = src.m_Transform != null ? src.m_Transform.GetSiblingIndex() + 1 : -1;
                    if (parent != null)
                    {
                        AttachCloneRoot(cloneRoot, parent);
                        if (targetSiblingIndex >= 0 && targetSiblingIndex < parent.m_Children.Count)
                        {
                            parent.m_Children.RemoveAt(parent.m_Children.Count - 1);
                            parent.m_Children.Insert(targetSiblingIndex, cloneRoot);
                        }
                        parentsToNotify.Add(parent.m_GameObject);
                    }
                    else
                    {
                        var data = SceneRegistry.Get(scene) ?? SceneRegistry.DefaultCreationScene();
                        cloneGo.m_Scene = data.Handle;
                        int insertAt = targetSiblingIndex >= 0 && targetSiblingIndex <= data.Roots.Count
                            ? targetSiblingIndex
                            : data.Roots.Count;
                        data.Roots.Insert(insertAt, cloneGo);
                        EditorHooks.Current.MarkHierarchyDirty(cloneGo);
                        SceneRegistry.BumpHierarchyRevisionFor(cloneGo);
                    }
                    cloneRoot.InitializePoseSnapshot();
                    cloneRoot.MarkChanged(deferDirty: false);
                    EditorHooks.Current.EnsureUniqueNameForSibling(cloneGo);
                    EditorHooks.Current.RegisterCreatedObjectUndo(cloneGo, undoName);
                    result[i] = cloneGo;
                }
            }

            FinalizeClonedTransformsAndBodies(pairs);

            var activeComponents = new List<Component>();
            for (int i = 0; i < pairs.Count; i++)
            {
                var dst = pairs[i].Clone;
                if (!dst.m_Destroyed && dst.m_GameObject.activeInHierarchy)
                    activeComponents.Add(dst);
            }
            if (activeComponents.Count > 0)
                Lifecycle.Activate(activeComponents);
            foreach (var parentGo in parentsToNotify)
                Messaging.SendFast(parentGo, "OnTransformChildrenChanged");
            return result;
        }

        /// <summary>A copied hierarchy that is in no scene and has not woken up yet: the first half of
        /// Instantiate, which InstantiateAsync does when it is called.</summary>
        internal sealed class Prepared
        {
            internal Object Original;
            internal GameObject RootGo;
            internal Transform Root;
            internal Dictionary<Object, Object> Map;
            internal List<(Component Source, Component Clone)> Pairs;
            internal Vector3 SourcePosition, SourceLossyScale, SourceLocalScale;
            internal Quaternion SourceRotation;
            internal Transform Parent;

            internal Object Result => Original is GameObject ? RootGo : Map[Original];
        }

        /// <summary>The scene a clone goes to: its parent's, else the requested one if it is loaded,
        /// else the default one (the active scene, or the incoming scene while a Single load closes
        /// the scenes it replaces: SceneRegistry.CreationTarget). A scene still loading (its
        /// objects waking up or being processed, when the public isLoaded is false) keeps its
        /// copies, as SetActiveScene and MoveGameObjectToScene accept it; Unity's answer for that
        /// window is unmeasured.</summary>
        internal static SceneHandle TargetScene(Transform parent, Scene scene)
        {
            if (parent != null) return parent.m_GameObject.m_Scene;
            if (scene.Data is SceneData data && data.IsLoaded) return data.Handle;
            return SceneRegistry.DefaultCreationScene().Handle;
        }

        /// <summary>Copies the hierarchy of <paramref name="sourceGo"/> and the serialized state of its
        /// components, references inside it remapped to the copies. Nothing is placed or woken.</summary>
        internal static Prepared Prepare(Object original, GameObject sourceGo, SceneHandle scene, string suffix, bool initNativeHierarchy = true)
        {
            sourceGo.EnsurePrefabHydrated();
            var source = sourceGo.m_Transform;
            int estimatedNodes = Math.Max(1, source.SubtreeNodeCount);
            var map = new Dictionary<Object, Object>(estimatedNodes * 4, ReferenceEqualityComparer.Instance);
            var pairs = new List<(Component Source, Component Clone)>(estimatedNodes * 3);
            var rootClone = CloneTree(source, null, scene, map, pairs);
            if (initNativeHierarchy)
                rootClone.InitializeHierarchyStorage(allocated: false);
            else
                rootClone.InitializeHierarchyCountsOnly(allocated: false);
            var rootGo = rootClone.m_GameObject;
            rootGo.m_Name = sourceGo.m_Name + suffix;

            // Remap references into the cloned set, then copy component state.
            CopyComponentPairs(map, pairs);
            // A copy of a hierarchy made at run time keeps each object's hide flags; a copy of an
            // asset's (a prefab, an imported model) gets none (Unity 6000.0.71f1,
            // tests/projects/toolapis imported.madeInstance, imported.instance).
            if (!sourceGo.m_IsPrefabAsset && !sourceGo.IsPersistentAsset)
                foreach (var (from, to) in map)
                    if (to is GameObject || to is Component) to.CopyHideFlags(from);
            return new Prepared
            {
                Original = original, RootGo = rootGo, Root = rootClone, Map = map, Pairs = pairs,
                SourcePosition = source.position, SourceRotation = source.rotation, SourceLossyScale = source.lossyScale,
                SourceLocalScale = source.m_LocalScale,
            };
        }

        static void CopyComponentPairs(Dictionary<Object, Object> map, List<(Component Source, Component Clone)> pairs)
        {
            var copier = new SerializedCopier(map);
            Func<Object, Object> remap = null;
            for (int i = 0; i < pairs.Count; i++)
            {
                var (src, dst) = pairs[i];
                try
                {
                    if (src is Behaviour b)
                        ((Behaviour)dst).m_Enabled = b.m_Enabled;
                    if (src is MonoBehaviour)
                    {
                        copier.CopyScriptObject(src, dst);
                    }
                    else
                    {
                        remap ??= copier.RemapObject;
                        dst.CopyFrom(src, remap);
                    }
                }
                catch (Exception e)
                {
                    Debug.LogException(e, src);
                }
            }
        }

        static void FinalizeClonedTransformsAndBodies(List<(Component Source, Component Clone)> pairs)
        {
            for (int i = 0; i < pairs.Count; i++)
                if (pairs[i].Clone is Transform t) t.OnHierarchyChanged();

            // Bodies are attached before placement. Their initial inactive physics pose must
            // reflect the completed hierarchy, before callers can edit its Transform again.
            for (int i = 0; i < pairs.Count; i++)
                if (pairs[i].Clone is Rigidbody rb) rb.CaptureInactivePose();
        }

        /// <summary>Puts a prepared copy into its scene or under its parent. With a parent, explicit
        /// coordinates are world coordinates unless <paramref name="localPose"/> (the parent then
        /// applies to them); without explicit coordinates the copied local pose stays unless
        /// <paramref name="instantiateInWorldSpace"/>.</summary>
        internal static void Place(Prepared clone, Transform parent, SceneHandle scene, bool instantiateInWorldSpace, bool localPose,
            Vector3? position, Quaternion? rotation)
        {
            var rootClone = clone.Root;
            // A copy a project's importer makes (on its own or under one of the importer's GameObjects)
            // is part of the asset, as GameObjects the importer creates are: in no scene, never awake.
            bool asset = EditorHooks.Current.IsScriptedImporting && (parent == null || parent.m_GameObject.m_IsPrefabAsset);
            if (asset) scene = default;
            for (int i = 0; i < clone.Pairs.Count; i++)
                if (clone.Pairs[i].Clone is Transform moved)
                {
                    moved.m_GameObject.m_Scene = scene;
                    if (asset) moved.m_GameObject.m_IsPrefabAsset = true;
                    moved.InitializePoseSnapshot();
                }
            using (PrefabRecordTiming.QuietScope.Begin())
            {
                if (parent == null || localPose)
                {
                    // With no parent, Native keeps the copied local pose unless explicit world
                    // coordinates were supplied. A null parent behaves the same for either flag.
                    if (parent == null)
                    {
                        rootClone.EnsureNativeHierarchyAllocated();
                        if (!asset)
                        {
                            var targetScene = SceneRegistry.Get(scene);
                            if (targetScene != null)
                            {
                                targetScene.Roots.Add(clone.RootGo);
                                EditorHooks.Current.MarkHierarchyDirty(clone.RootGo);
                                SceneRegistry.BumpHierarchyRevisionFor(clone.RootGo);
                            }
                        }
                    }
                    else
                    {
                        AttachCloneRoot(rootClone, parent);
                    }
                    if (rotation.HasValue) rootClone.m_LocalRotation = rotation.Value;
                    if (position.HasValue) rootClone.SetLocalPosition(position.Value);
                }
                else
                {
                    AttachCloneRoot(rootClone, parent);
                    if (position.HasValue || rotation.HasValue)
                    {
                        rootClone.KeepWorldPose(position ?? clone.SourcePosition, rotation ?? clone.SourceRotation, clone.SourceLossyScale, parent);
                        rootClone.m_LocalScale = clone.SourceLocalScale;
                    }
                    else if (instantiateInWorldSpace)
                    {
                        rootClone.KeepWorldPose(clone.SourcePosition, clone.SourceRotation, clone.SourceLossyScale, parent);
                    }
                }
                clone.Parent = parent;
                rootClone.InitializePoseSnapshot();
                rootClone.MarkChanged(deferDirty: false);
            }
            FinalizeClonedTransformsAndBodies(clone.Pairs);
        }

        static void AttachCloneRoot(Transform root, Transform parent)
        {
            root.m_Parent = parent;
            parent.m_Children.Add(root);
            root.RecordHierarchyParentChange(null, parent);
            if (!parent.m_GameObject.m_IsPrefabAsset && !SceneRegistry.IsDetached(parent.m_GameObject.m_Scene))
            {
                EditorHooks.Current.MarkHierarchyDirty(root.m_GameObject);
                SceneRegistry.BumpHierarchyRevisionFor(root.m_GameObject);
            }
        }

        /// <summary>Wakes a single placed copy without allocating a wrapper array or component list.</summary>
        internal static void Activate(Prepared clone)
        {
            if (clone.RootGo.activeInHierarchy)
            {
                using var lease = UnityEngine.Pool.ListPool<Component>.Get(out var components);
                var pairs = clone.Pairs;
                GameObject lastGo = null;
                bool lastActive = false;
                for (int j = 0; j < pairs.Count; j++)
                {
                    var dst = pairs[j].Clone;
                    if (dst.m_Destroyed) continue;
                    var go = dst.m_GameObject;
                    if (!ReferenceEquals(go, lastGo))
                    {
                        lastGo = go;
                        lastActive = go.activeInHierarchy;
                    }
                    if (lastActive)
                        components.Add(dst);
                }
                if (components.Count > 0) Lifecycle.Activate(components);
            }
            if (clone.Parent != null)
                Messaging.SendFast(clone.Parent.m_GameObject, "OnTransformChildrenChanged");
        }

        /// <summary>Wakes placed copies together: Awake and OnEnable go through the copies object by
        /// object of the original, each object of every copy before the next object.</summary>
        internal static void Activate(IReadOnlyList<Prepared> clones)
        {
            using var lease = UnityEngine.Pool.ListPool<Component>.Get(out var components);
            int count = clones.Count == 0 ? 0 : clones[0].Pairs.Count;
            for (int j = 0; j < count; j++)
                for (int i = 0; i < clones.Count; i++)
                {
                    var clone = clones[i];
                    var dst = clone.Pairs[j].Clone;
                    if (clone.RootGo.activeInHierarchy && !dst.m_Destroyed && dst.m_GameObject.activeInHierarchy)
                        components.Add(dst);
                }
            if (components.Count > 0) Lifecycle.Activate(components);
            for (int i = 0; i < clones.Count; i++)
                if (clones[i].Parent != null)
                    Messaging.SendFast(clones[i].Parent.m_GameObject, "OnTransformChildrenChanged");
        }

        /// <summary>Drops a prepared copy that was never placed: it never woke, so it gets no messages.</summary>
        internal static void Discard(Prepared clone)
        {
            foreach (var (_, dst) in clone.Pairs) dst.MarkDestroyed();
            foreach (var (_, dst) in clone.Pairs)
                if (dst is Transform t) t.m_GameObject.MarkDestroyed();
        }

        static Transform CloneTree(Transform source, Transform parentClone, SceneHandle scene, Dictionary<Object, Object> map, List<(Component, Component)> pairs)
        {
            var sourceGo = source.m_GameObject;
            var go = new GameObject(sourceGo.m_Name, bare: true)
            {
                m_IsActive = sourceGo.m_IsActive,
                m_Layer = sourceGo.m_Layer,
                m_Tag = sourceGo.m_Tag,
                m_TagIndex = sourceGo.m_TagIndex,
                m_HasTagIndex = sourceGo.m_HasTagIndex,
                m_Scene = scene,
            };
            go.m_StaticEditorFlags = sourceGo.m_StaticEditorFlags;
            go.m_NavMeshLayer = sourceGo.m_NavMeshLayer;
            go.m_Icon = sourceGo.m_Icon;
            go.m_MissingScriptCount = sourceGo.m_MissingScriptCount;
            map[sourceGo] = go;
            Transform transformClone = null;
            foreach (var c in sourceGo.m_Components)
            {
                if (c.m_Destroyed || map.ContainsKey(c)) continue;
                var clone = ComponentFactory.Create(c.GetType(), go, deserializing: true);
                if (clone is Transform t)
                {
                    transformClone = t;
                    go.m_Transform = t;
                    go.m_Components.Insert(0, t);
                    t.m_LocalPosition = source.m_LocalPosition;
                    t.m_LocalRotation = source.m_LocalRotation;
                    t.m_LocalScale = source.m_LocalScale;
                    t.m_LocalEulerAnglesHint = source.m_LocalEulerAnglesHint;
                }
                else
                {
                    go.m_Components.Add(clone);
                    if (clone is MonoBehaviour) PhysicsWorld.NotifyContactTopologyChanged();
                    else if (clone is WheelCollider) PhysicsWorld.NotifyWheelTopologyChanged();
                }
                map[c] = clone;
                pairs.Add((c, clone));
            }
            if (Compat.GameObjectComponentMemoryMeasured && sourceGo.m_ProfilerComponentCapacity != 0)
                go.m_ProfilerComponentCapacity = go.m_Components.Count;
            if (parentClone != null)
            {
                transformClone.m_Parent = parentClone;
                parentClone.m_Children.Add(transformClone);
            }
            foreach (var child in source.m_Children)
                CloneTree(child, transformClone, scene, map, pairs);
            return transformClone;
        }
    }

    /// <summary>Object.Destroy (deferred, or after a delay) and DestroyImmediate.</summary>
    internal static class Destruction
    {
        static readonly List<(Object Target, double Time)> s_Delayed = new List<(Object, double)>();
        /// <summary>Deferred requests in enqueue order, retained for the automatic stop-action
        /// path and the fallback in custom loops without the three scripting delivery points.</summary>
        static readonly List<Object> s_EndOfFrame = new List<Object>();
        /// <summary>Requests awaiting a scripting delivery point. Zero-delay scene object/Behaviour
        /// requests disable Behaviours synchronously; positive delays keep them enabled.</summary>
        static readonly List<Object> s_Requested = new List<Object>();

        internal static void Destroy(Object obj, float delay)
        {
            if (delay > 0f)
            {
                s_Delayed.Add((obj, Time.timeAsDouble + delay));
                return;
            }
            if (obj.m_PendingDestroy) return;
            obj.m_PendingDestroy = true;
            s_EndOfFrame.Add(obj);
            NotifyEngineDestroyRequested(obj);
            bool script = DisablesBehavioursOnRequest(obj);
            if (!script && !(Compat.DestroyPhasesMeasured && Application.IsPlayingRuntime)) return;
            obj.m_DestroyAtScriptingPoint = true;
            // Accounted before any callback: Destroy of the same object from its OnDisable returns
            // above, and destructions requested by the callbacks queue after this one.
            s_Requested.Add(obj);
            if (script) Lifecycle.DisableForDestroyRequest(obj);
        }

        static void NotifyEngineDestroyRequested(Object obj)
        {
            // Audio callbacks leave cleanup to the regular destruction delivery.
            if (MainThreadCheck.t_InAudioCallback) return;
            // A required component survives a refused removal. Destroying its whole
            // GameObject still notifies it through the hierarchy's request.
            if (obj is Component component && RequiredBy(component) != null) return;
            obj.NotifyEngineDestroyRequested();
        }

        /// <summary>Preserves the existing automatic particle stop-action delivery at the end
        /// of the frame, without applying the manual request's script-disable contract.</summary>
        internal static void DestroyAtEndOfFrame(Object obj)
        {
            if (obj == null || obj.m_PendingDestroy) return;
            obj.m_PendingDestroy = true;
            s_EndOfFrame.Add(obj);
            NotifyEngineDestroyRequested(obj);
        }

        /// <summary>Scene GameObjects and removable Behaviours disable synchronously. Other
        /// components and runtime assets still join the same delivery queue in the measured
        /// release, while required components remain enabled until validation at delivery.</summary>
        static bool DisablesBehavioursOnRequest(Object obj)
        {
            if (!Application.IsPlayingRuntime) return false;
            switch (obj)
            {
                case GameObject go:
                    return !go.m_IsPrefabAsset && !go.IsPersistentAsset;
                case Behaviour behaviour:
                    if (!Compat.DestroyPhasesMeasured && !(behaviour is MonoBehaviour)) return false;
                    var owner = behaviour.m_GameObject;
                    return owner != null && !owner.m_IsPrefabAsset && !owner.IsPersistentAsset && RequiredBy(behaviour) == null;
                default:
                    return false;
            }
        }

        static int s_DeliveryCount;

        /// <summary>Freeze the delivery set before Starts, callbacks or coroutines at this
        /// scripting point can queue more requests. Those requests belong to the next point
        /// (Unity 6000.0.71f1, tests/projects/destroyphases).</summary>
        internal static void BeginDelivery()
        {
            if (!Compat.DestroyPhasesMeasured) return;
            if (s_Delayed.Count > 0) RunDelayed();
            s_DeliveryCount = s_Requested.Count;
        }

        /// <summary>Deliver only requests present at entry to this scripting point. Reentrant
        /// requests remain queued. The lists retain capacity between frames.</summary>
        internal static void DeliverRequested()
        {
            if (s_DeliveryCount == 0 && s_Requested.Count == 0 && s_EndOfFrame.Count == 0) return;
            if (!PlayerLoopDriver.HasDestroyDeliveryPoints) return;
            bool measured = Compat.DestroyPhasesMeasured;
            int count = measured ? s_DeliveryCount : s_Requested.Count;
            for (int i = 0; i < count; i++)
            {
                var obj = s_Requested[i];
                obj.m_DestroyAtScriptingPoint = false;
                if (!obj.m_Destroyed)
                {
                    try { DestroyImmediate(obj); }
                    catch (Exception e) { Debug.LogException(e); }
                }
                if (!measured && i + 1 == count && PlayerLoopDriver.HasDestroyDeliveryPoints)
                    count = s_Requested.Count;
            }
            if (count != 0) s_Requested.RemoveRange(0, count);
            s_DeliveryCount = 0;
            CompactDestroyed(s_EndOfFrame);
        }

        static void CompactDestroyed(List<Object> queue)
        {
            int retained = 0;
            for (int i = 0; i < queue.Count; i++)
                if (!queue[i].m_Destroyed && queue[i].m_PendingDestroy) queue[retained++] = queue[i];
            if (retained < queue.Count) queue.RemoveRange(retained, queue.Count - retained);
        }

        /// <summary>Positive delays use scaled time and expire at a later scripting point,
        /// when their deadline is reached. They do not disable scripts when scheduled.</summary>
        internal static void RunDelayed()
        {
            int count = s_Delayed.Count;
            if (count == 0) return;
            int retained = 0;
            double now = Time.timeAsDouble;
            for (int i = 0; i < count; i++)
            {
                var request = s_Delayed[i];
                if (request.Time > now)
                {
                    s_Delayed[retained++] = request;
                    continue;
                }
                var target = request.Target;
                if (target.m_Destroyed || target.m_PendingDestroy) continue;
                target.m_PendingDestroy = true;
                s_EndOfFrame.Add(target);
                NotifyEngineDestroyRequested(target);
                if (Compat.DestroyPhasesMeasured && Application.IsPlayingRuntime)
                {
                    target.m_DestroyAtScriptingPoint = true;
                    s_Requested.Add(target);
                }
            }
            if (retained < count) s_Delayed.RemoveRange(retained, count - retained);
        }

        internal static void FlushEndOfFrame()
        {
            if (s_EndOfFrame.Count == 0) return;
            bool held = PlayerLoopDriver.HasDestroyDeliveryPoints;
            int retained = 0;
            // Callbacks append to this same list. A growing read cursor preserves queue order
            // and avoids copying or searching the request set for each object.
            for (int i = 0; i < s_EndOfFrame.Count; i++)
            {
                var obj = s_EndOfFrame[i];
                if (obj.m_Destroyed) continue;
                if (held && obj.m_DestroyAtScriptingPoint) s_EndOfFrame[retained++] = obj;
                else DestroyImmediate(obj);
            }
            if (retained < s_EndOfFrame.Count) s_EndOfFrame.RemoveRange(retained, s_EndOfFrame.Count - retained);
            if (!held) s_Requested.Clear();
        }

        internal static int ImmediateForbiddenDepth;
        internal static int SuppressPrefabRemovedTracking;

        internal static void DestroyImmediate(Object obj)
        {
            if (Compat.DestroyPhasesMeasured && (obj is GameObject || obj is Component) &&
                (ImmediateForbiddenDepth != 0 || PhysicsWorld.IsStepping || Physics2DWorld.IsStepping))
            {
                Debug.LogError(obj is GameObject
                    ? "Destroying GameObjects immediately is not permitted during physics trigger/contact, animation event callbacks, rendering callbacks or OnValidate. You must use Destroy instead."
                    : "Destroying components immediately is not permitted during physics trigger/contact, animation event callbacks, rendering callbacks or OnValidate. You must use Destroy instead.", obj);
                return;
            }
            if (Physics2DWorld.IsStepping && HasPhysics2D(obj))
            {
                Debug.LogError("DestroyImmediate is not permitted during a 2D physics callback.", obj);
                obj.m_PendingDestroy = false;
                return;
            }
            var owner = obj as GameObject ?? (obj as Component)?.m_GameObject;
            if (Compat.DestroyPhasesMeasured && !ReferenceEquals(owner, null) && owner.m_ActivationTransitionDepth != 0)
            {
                Debug.LogError(obj is GameObject
                    ? "Cannot destroy GameObject while it is being activated or deactivated."
                    : "Cannot destroy Component while GameObject is being activated or deactivated.", obj);
                return;
            }
            switch (obj)
            {
                case GameObject go:
                    DestroyGameObject(go);
                    break;
                case Transform t:
                    if (t.m_GameObject != null && !t.m_GameObject.m_Destroyed)
                    {
                        Debug.LogError("Destroying the transform component is not allowed.", t);
                        obj.m_PendingDestroy = false;
                    }
                    break;
                case Component c:
                    DestroyComponent(c);
                    break;
                case ScriptableObject so:
                    so.m_IsDestroying = true;
                    so.RunDestroyCallbacks();
                    so.MarkDestroyed();
                    break;
                case CustomRenderTexture crt:
                    // textureUnloaded sees the texture before it is destroyed.
                    CustomRenderTextureManager.Unregister(crt);
                    crt.MarkDestroyed();
                    break;
                default:
                    obj.MarkDestroyed();
                    break;
            }
        }

        static bool HasPhysics2D(Object obj)
        {
            if (obj is Rigidbody2D || obj is Collider2D) return true;
            if (!(obj is GameObject go)) return false;
            foreach (var c in go.m_Components)
                if (c is Rigidbody2D || c is Collider2D) return true;
            if (go.m_Transform != null)
                foreach (var child in go.m_Transform.m_Children)
                    if (HasPhysics2D(child.m_GameObject)) return true;
            return false;
        }

        /// <summary>The first live component of <paramref name="c"/>'s GameObject that requires
        /// c's type when no other component satisfies the requirement, or null.</summary>
        internal static Component RequiredBy(Component c)
        {
            var go = c.m_GameObject;
            if (go == null) return null;
            foreach (var other in go.m_Components)
            {
                if (other == c || other.m_Destroyed) continue;
                foreach (var required in ComponentFactory.RequiredComponents(other.GetType()))
                {
                    if (!required.IsInstanceOfType(c)) continue;
                    // Another component of the type could satisfy the requirement.
                    bool replaced = false;
                    foreach (var candidate in go.m_Components)
                        if (candidate != c && !candidate.m_Destroyed && required.IsInstanceOfType(candidate)) replaced = true;
                    if (!replaced) return other;
                }
            }
            return null;
        }

        static void DestroyComponent(Component c)
        {
            var go = c.m_GameObject;
            var other = RequiredBy(c);
            if (other != null)
            {
                Debug.LogError($"Can't remove {c.GetType().Name} because {other.GetType().Name} ({other.GetType().Name}) depends on it", c);
                c.m_PendingDestroy = false;
                return;
            }
            // Removing only the body converts its surviving colliders to static without exits.
            if (c is Rigidbody2D body2D) Physics2DWorld.Remove(body2D, silent: true);
            Lifecycle.OnComponentDestroyed(c);
            if (go != null) IdentityLists.Remove(go.m_Components, c);
            c.MarkDestroyed();
        }

        static void DestroyGameObject(GameObject root)
        {
            Transform.SyncJobs();
            if (Compat.PrefabStructuralSavesMeasured && SuppressPrefabRemovedTracking == 0 && !root.m_Destroyed
                && PrefabLinks.Of(root) is PrefabLink link && link.Instance != null && !link.Instance.InAsset
                && root.m_Transform?.m_Parent != null
                && PrefabLinks.Of(root.m_Transform.m_Parent.m_GameObject)?.Instance == link.Instance
                && link.SourceFileId != 0)
            {
                var guid = link.SourceGuid ?? link.Instance.SourceGuid;
                var removed = new ObjectRef(link.SourceFileId, guid, 3);
                bool exists = false;
                foreach (var r in link.Instance.RemovedGameObjectRefs)
                    if (r.FileId == removed.FileId && string.Equals(r.Guid, removed.Guid, StringComparison.OrdinalIgnoreCase))
                    { exists = true; break; }
                if (!exists) link.Instance.RemovedGameObjectRefs.Add(removed);
            }
            var all = new List<GameObject>();
            if (root.m_Transform != null) Collect(root.m_Transform, all);
            else all.Add(root);
            if (root.activeInHierarchy)
            {
                if (Compat.DestroyPhasesMeasured) root.m_IsActive = false;
                var active = new List<Component>();
                if (Compat.DestroyPhasesMeasured && root.m_Transform != null) Lifecycle.CollectActivePostOrder(root.m_Transform, active, includeRoot: true);
                else
                    foreach (var go in all)
                        if (go.activeInHierarchy)
                            foreach (var c in go.m_Components)
                                if (!c.m_Destroyed) active.Add(c);
                Lifecycle.Deactivate(active, destroying: Compat.DestroyPhasesMeasured);
            }
            foreach (var go in all)
                foreach (var c in go.m_Components.ToArray())
                    if (!c.m_Destroyed) Lifecycle.OnComponentDestroyed(c);

            var parent = root.m_Transform?.m_Parent;
            if (parent != null)
            {
                parent.m_Children.Remove(root.m_Transform);
                root.m_Transform.m_Parent = null;
                root.m_Transform.RecordHierarchyParentChange(parent, null, destroying: true);
                EditorHooks.Current.MarkHierarchyDirty(root);
                SceneRegistry.BumpHierarchyRevisionFor(root);
                // The notification can still see and move the removed wrappers. Each one has
                // already lost its packed hierarchy, independently of the links it retains.
                if (Compat.TransformHierarchyStorageMeasured)
                    foreach (var go in all) go.m_Transform?.ReleaseHierarchyStorage();
                parent.OnHierarchyChanged();
                Messaging.SendFast(parent.m_GameObject, "OnTransformChildrenChanged");
            }
            else
            {
                SceneRegistry.RemoveRoot(root);
            }
            foreach (var go in all)
            {
                foreach (var c in go.m_Components) c.MarkDestroyed();
                go.MarkDestroyed();
            }
        }

        // Children deactivate before their parent; OnDestroy below still walks parent first.
        // Measured for deferred/immediate destruction and scene unload in destroyphases.
        static void Collect(Transform t, List<GameObject> into)
        {
            into.Add(t.m_GameObject);
            foreach (var child in t.m_Children) Collect(child, into);
        }

        internal static void EvictDomainObjects(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            for (int i = s_EndOfFrame.Count - 1; i >= 0; i--)
            {
                var obj = s_EndOfFrame[i];
                if (obj is null || obj.m_Destroyed || GameDomain.BelongsTo(obj.GetType(), oldContext))
                {
                    s_EndOfFrame.RemoveAt(i);
                    EvictPendingDomainObject(obj);
                }
            }
            for (int i = s_Requested.Count - 1; i >= 0; i--)
            {
                var obj = s_Requested[i];
                if (obj is null || obj.m_Destroyed || GameDomain.BelongsTo(obj.GetType(), oldContext))
                {
                    s_Requested.RemoveAt(i);
                    EvictPendingDomainObject(obj);
                }
            }
            for (int i = s_Delayed.Count - 1; i >= 0; i--)
            {
                var obj = s_Delayed[i].Target;
                if (obj is null || obj.m_Destroyed || GameDomain.BelongsTo(obj.GetType(), oldContext))
                {
                    s_Delayed.RemoveAt(i);
                    EvictPendingDomainObject(obj);
                }
            }
        }

        static void EvictPendingDomainObject(Object obj)
        {
            if (obj is null) return;
            obj.m_PendingDestroy = false;
            obj.m_DestroyAtScriptingPoint = false;
            if (!obj.m_Destroyed)
            {
                if (obj is Component c && c.m_GameObject is not null)
                    IdentityLists.Remove(c.m_GameObject.m_Components, c);
                obj.MarkDestroyed();
            }
        }

        internal static void Reset()
        {
            s_Delayed.Clear();
            s_EndOfFrame.Clear();
            s_Requested.Clear();
            s_DeliveryCount = 0;
        }
    }
}
