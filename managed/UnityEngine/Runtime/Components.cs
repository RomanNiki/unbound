using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace Unbound.Runtime
{
    /// <summary>Creating and attaching components with Unity's rules (RequireComponent,
    /// DisallowMultipleComponent, one Transform).</summary>
    internal static class ComponentFactory
    {
        [ThreadStatic] static int t_Creating, t_Deserializing;

        /// <summary>True while the engine itself constructs a component.</summary>
        internal static bool IsCreating => t_Creating > 0;

        /// <summary>True while a component read from a scene or prefab is attached (its own
        /// serialized state replaces what <see cref="Component.OnAttached"/> sets).</summary>
        internal static bool IsDeserializing => t_Deserializing > 0;

        /// <summary>Constructs a component of a type and attaches it, without lifecycle calls.</summary>
        internal static Component Create(Type type, GameObject go, bool deserializing = false)
        {
            if (deserializing) t_Deserializing++;
            try
            {
                t_Creating++;
                Component c;
                try
                {
                    if (Compat.UncreatedObjectWrappersMeasured)
                        c = (Component)ObjectConstruction.CreateWithBacking(type, deserializing ? null : go?.m_Name);
                    else
                    {
                        using var construction = MainThreadCheck.Construct(typeof(MonoBehaviour).IsAssignableFrom(type) ? type : null,
                            deserializing ? null : go?.m_Name);
                        c = (Component)ObjectConstruction.Create(type);
                    }
                }
                catch (TargetInvocationException e)
                {
                    throw e.InnerException ?? e;
                }
                finally
                {
                    t_Creating--;
                }
                c.m_GameObject = go;
                if (!deserializing && go != null && go.HideFlagsNoThrow != HideFlags.None && Compat.EditorUtilsProgramMeasured)
                    c.SetHideFlagsQuietly(go.HideFlagsNoThrow);
                c.OnAttached();
                return c;
            }
            finally
            {
                if (deserializing) t_Deserializing--;
            }
        }

        /// <summary>GameObject.AddComponent. On the measured release (Unity 6000.0.71f1,
        /// tests/projects/objecterrors and componentlogs) a type that cannot be added is refused
        /// with the engine's diagnostic and no component; other releases keep the earlier,
        /// unmeasured exceptions and error logs. When <paramref name="beforeLifecycle"/> is supplied
        /// (ObjectFactory), it runs on each attached component and required dependency before
        /// lifecycle activation (Awake/OnEnable).</summary>
        internal static Component Add(GameObject go, Type type, Action<Component> beforeLifecycle = null)
        {
            bool measured = Compat.ComponentFactoryEligibilityMeasured;
            if (type == null)
            {
                if (!measured) throw new ArgumentNullException(nameof(type), "Type can not be null.");
                Log.Engine(LogType.Warning, "AddComponent asking for invalid type", go);
                return null;
            }
            if (!typeof(Component).IsAssignableFrom(type))
            {
                if (!measured) throw new ArgumentException($"AddComponent asking for invalid type", nameof(type));
                if (!typeof(UnityEngine.Object).IsAssignableFrom(type))
                    Log.Engine(LogType.Warning, $"AddComponent asking for \"{type.Name}\" which is not a Unity engine type.", go);
                else if (!EditorHooks.IsEngineOrEditorAssembly(type.Assembly))
                    Log.Engine(LogType.Warning, "AddComponent asking for invalid type using [ExtensionOfNativeClass] in its ancestor but cannot be found in the assembly", go);
                else
                    Log.Engine(LogType.Log, $"Can't add component because '{type.Name}' is not derived from Component.", go);
                return null;
            }
            if (measured && type == typeof(MonoBehaviour))
            {
                Debug.LogError("AddComponent with MonoBehaviour is not allowed. Create a class that derives from MonoBehaviour and add it instead.", go);
                return null;
            }
            // A base class the object already has a component of (measured for Component,
            // Behaviour and Transform), or a second engine component of a kind an object holds
            // one of (tests/projects/uniquecomponents); other classes keep their earlier diagnostics.
            var duplicate = Duplicate(go, type, out var existing);
            if (duplicate == DuplicateKind.AlreadyAdded)
            {
                Log.Engine(LogType.Log, DuplicateMessage(go, type, DuplicateKind.AlreadyAdded, existing), go);
                return null;
            }
            if (type.IsAbstract || type.IsInterface || type.ContainsGenericParameters || Compat.NativeComponentIsAbstract(type))
            {
                string message = $"Cannot add component of type '{type.Name}' because it is abstract. Add component of type that is derived from '{type.Name}' instead.";
                if (measured) Log.Engine(LogType.Log, message, go);
                else Debug.LogError(message, go);
                return null;
            }
            if (typeof(Transform).IsAssignableFrom(type))
            {
                if (go.m_Transform == null)
                {
                    var added = go.AddTransform(type);
                    if (!go.m_IsPrefabAsset)
                    {
                        var targetScene = SceneRegistry.IsDetachedRootFlags(go.HideFlagsNoThrow)
                            ? SceneRegistry.Detached
                            : SceneRegistry.DefaultCreationScene();
                        go.m_Scene = targetScene.Handle;
                        SceneRegistry.AddRoot(go);
                    }
                    beforeLifecycle?.Invoke(added);
                    return added;
                }
                if (type == typeof(RectTransform) && !(go.m_Transform is RectTransform))
                {
                    // A loaded prefab asset keeps its Transform (Unity 6000.0.71f1,
                    // tests/projects/gameinterop hier.rect_transform).
                    if (Hierarchy.IsLoadedPrefabAsset(go.m_Transform))
                    {
                        Log.Engine(LogType.Log, $"Changing Transform on a Prefab instance ({go.name}) is not allowed.", go);
                        return null;
                    }
                    var rect = ReplaceTransform(go);
                    beforeLifecycle?.Invoke(rect);
                    return rect;
                }
                Debug.LogError("A GameObject can only contain one 'Transform' component.", go);
                return null;
            }
            if (duplicate != DuplicateKind.None)
            {
                string message = DuplicateMessage(go, type, duplicate, existing);
                // Component rejection reaches Application callbacks independently of the public logger.
                // Measured on 6000.0.71f1 by tests/projects/componentlogs.
                if (Compat.ComponentFactoryEligibilityMeasured)
                    Log.Engine(LogType.Log, message, go);
                else
                    Debug.LogError(message, go);
                return null;
            }
            foreach (var required in RequiredComponents(type))
            {
                if ((Compat.ComponentFactoryEligibilityMeasured && typeof(Component).IsAssignableFrom(required) && required.IsAssignableFrom(type))
                    || go.FindComponent(required) != null) continue;
                if (Compat.ComponentFactoryEligibilityMeasured
                    && (required.IsAbstract || Compat.NativeComponentIsAbstract(required))) return null;
                if (required.IsAbstract)
                {
                    if (required == typeof(Collider)) Add(go, typeof(BoxCollider), beforeLifecycle);
                    continue;
                }
                var dependency = Add(go, required, beforeLifecycle);
                if (Compat.ComponentFactoryEligibilityMeasured && ReferenceEquals(dependency, null)) return null;
            }
            var c = Create(type, go);
            go.AddComponentToList(c);
            beforeLifecycle?.Invoke(c);
            var companionType = c.AddedCompanion;
            Component companion = null;
            if (companionType != null && go.FindComponent(companionType) == null)
            {
                companion = Create(companionType, go);
                go.AddComponentToList(companion);
                beforeLifecycle?.Invoke(companion);
            }
            if (Compat.AudioComponentActivationMeasured)
            {
                AudioFilterChain.ComponentAdded(go, c);
                if (companion != null) AudioFilterChain.ComponentAdded(go, companion);
            }
            Lifecycle.OnComponentAdded(c);
            if (companion != null) Lifecycle.OnComponentAdded(companion);
            if (!c.m_Destroyed) c.OnAddedByScript();
            ScriptMessages.Validate(c);
            return c;
        }

        static Component ReplaceTransform(GameObject go)
        {
            Transform.SyncJobs();
            var old = go.m_Transform;
            var rect = (RectTransform)Create(typeof(RectTransform), go);
            var savedPos = old.m_LocalPosition;
            var savedRot = old.m_LocalRotation;
            var savedScale = old.m_LocalScale;
            var parent = old.m_Parent;
            int index = parent != null ? parent.m_Children.IndexOf(old) : -1;
            if (parent != null) parent.m_Children[index] = rect;
            rect.m_Parent = parent;
            foreach (var child in old.m_Children)
            {
                child.m_Parent = rect;
                rect.m_Children.Add(child);
            }
            old.m_Children.Clear();
            go.m_Components[0] = rect;
            go.m_Transform = rect;
            rect.AdoptReplacedHierarchy(old);
            rect.m_LocalPosition = savedPos;
            rect.m_LocalRotation = savedRot;
            rect.m_LocalScale = savedScale;
            old.MarkDestroyed();
            TransformWorldNative.BumpTopologyVersion();
            rect.InitializePoseSnapshot();
            rect.MarkChanged(deferDirty: false);
            return rect;
        }

        /// <summary>Why the object cannot take another component of the type: none; one of a kind
        /// already there (Component, Behaviour and Transform bases, and the engine types an object
        /// holds one of, a second RectTransform: measured family); a 2D effector; a DisallowMultipleComponent class; another
        /// engine limit (ConstantForce, audio filters).</summary>
        internal enum DuplicateKind { None, AlreadyAdded, Effector, BodyTerrainConflict, DisallowMultiple, OtherLimit }

        /// <summary>Shared uniqueness check used by <see cref="Duplicate"/> (AddComponent /
        /// ObjectFactory) and <see cref="Conflicts"/> (PrefabInstance m_AddedComponents conflict
        /// resolution): unique engine types, ConstantForce, audio filters, Effector2D,
        /// TerrainCollider vs Rigidbody/ArticulationBody, and every ancestor declaring
        /// <see cref="DisallowMultipleComponent"/>.</summary>
        static DuplicateKind ConflictKind(Type existing, Type candidate)
        {
            if (existing == null || candidate == null) return DuplicateKind.None;
            if (Compat.ArticulationPhysicsMeasured && IsTerrainBodyConflict(existing, candidate))
                return DuplicateKind.BodyTerrainConflict;
            if (Compat.ComponentFactoryEligibilityMeasured
                && (candidate == typeof(Component) || candidate == typeof(Behaviour) || candidate == typeof(Transform) || candidate == typeof(RectTransform)
                    || Compat.NativeComponentIsUnique(candidate))
                && candidate.IsAssignableFrom(existing))
                return DuplicateKind.AlreadyAdded;
            // ConstantForce's native limit is independent of DisallowMultipleComponent metadata.
            if (typeof(ConstantForce).IsAssignableFrom(candidate) && typeof(ConstantForce).IsAssignableFrom(existing))
                return DuplicateKind.OtherLimit;
            // Unity 6000.0.71f1, audiopitch: AddComponent permits one of each audio filter type per object,
            // including a disabled instance. Removing it permits a replacement.
            if ((candidate == typeof(AudioDistortionFilter)
                    || Compat.ComponentFactoryEligibilityMeasured && AudioFilterChain.IsFilterType(candidate))
                && candidate.IsAssignableFrom(existing))
                return DuplicateKind.OtherLimit;
            if (typeof(Effector2D).IsAssignableFrom(candidate) && typeof(Effector2D).IsAssignableFrom(existing))
                return DuplicateKind.Effector;
            var disallowAncestors = DisallowMultipleAncestors(candidate);
            for (int i = 0; i < disallowAncestors.Length; i++)
                if (disallowAncestors[i].IsAssignableFrom(existing))
                    return DuplicateKind.DisallowMultiple;
            return DuplicateKind.None;
        }

        static readonly ConditionalWeakTable<Type, Type[]> s_DisallowMultipleAncestors = new ConditionalWeakTable<Type, Type[]>();
        static readonly ConditionalWeakTable<Type, Type[]> s_RequiredComponents = new ConditionalWeakTable<Type, Type[]>();

        static Type[] DisallowMultipleAncestors(Type type)
        {
            if (s_DisallowMultipleAncestors.TryGetValue(type, out var cached)) return cached;
            List<Type> list = null;
            for (var t = type; t != null && t != typeof(MonoBehaviour) && t != typeof(Component); t = t.BaseType)
                if (t.IsDefined(typeof(DisallowMultipleComponent), inherit: false))
                    (list ??= new List<Type>(2)).Add(t);
            var result = list == null ? Array.Empty<Type>() : list.ToArray();
            s_DisallowMultipleAncestors.AddOrUpdate(type, result);
            return result;
        }

        static bool IsTerrainBodyConflict(Type a, Type b)
        {
            bool aTerrain = typeof(TerrainCollider).IsAssignableFrom(a);
            bool bTerrain = typeof(TerrainCollider).IsAssignableFrom(b);
            if (aTerrain == bTerrain) return false;
            var other = aTerrain ? b : a;
            return typeof(ArticulationBody).IsAssignableFrom(other) || typeof(Rigidbody).IsAssignableFrom(other);
        }

        /// <summary>Whether <paramref name="candidate"/> conflicts with an <paramref name="existing"/>
        /// component on the same GameObject (same uniqueness rules as <see cref="Duplicate"/>,
        /// excluding Transform which a GameObject always keeps).</summary>
        internal static bool Conflicts(Type existing, Type candidate)
        {
            if (existing == null || candidate == null) return false;
            if (typeof(Transform).IsAssignableFrom(candidate) || typeof(Transform).IsAssignableFrom(existing))
                return false;
            return ConflictKind(existing, candidate) != DuplicateKind.None;
        }

        /// <summary>The one refusal rule GameObject.AddComponent and ObjectFactory share.</summary>
        internal static DuplicateKind Duplicate(GameObject go, Type type, out Component existing)
        {
            existing = null;
            if (type == null) return DuplicateKind.None;
            foreach (var c in go.m_Components)
            {
                if (c == null || c.m_Destroyed) continue;
                var kind = ConflictKind(c.GetType(), type);
                if (kind != DuplicateKind.None)
                {
                    existing = c;
                    return kind;
                }
            }
            return DuplicateKind.None;
        }

        /// <summary>What GameObject.AddComponent logs for a refused duplicate.</summary>
        internal static string DuplicateMessage(GameObject go, Type type, DuplicateKind kind, Component existing) => kind switch
        {
            DuplicateKind.AlreadyAdded => $"Can't add component '{type.Name}' to {go.name} because such a component is already added to the game object!",
            // A second 2D effector or a TerrainCollider + Rigidbody/ArticulationBody pair conflicts (tests/projects/uniquecomponents, jointprojection articulation-nonconvex).
            DuplicateKind.Effector when Compat.ComponentFactoryEligibilityMeasured =>
                $"Can't add component '{type.Name}' to {go.name} because it conflicts with the existing '{existing.GetType().Name}' derived component!",
            DuplicateKind.BodyTerrainConflict =>
                $"Can't add component '{type.Name}' to {go.name} because it conflicts with the existing '{existing.GetType().Name}' derived component!",
            _ => $"The component '{type.Name}' can't be added to '{go.name}' because it already contains the same component ({existing.GetType().Name}).",
        };

        internal static Type[] RequiredComponents(Type type)
        {
            if (s_RequiredComponents.TryGetValue(type, out var cached)) return cached;
            var attrs = type.GetCustomAttributes(typeof(RequireComponent), inherit: true);
            Type[] result;
            if (attrs.Length == 0)
            {
                result = Array.Empty<Type>();
            }
            else
            {
                var list = new List<Type>(attrs.Length * 3);
                for (int i = 0; i < attrs.Length; i++)
                {
                    var attribute = (RequireComponent)attrs[i];
                    if (attribute.m_Type0 != null) list.Add(attribute.m_Type0);
                    if (attribute.m_Type1 != null) list.Add(attribute.m_Type1);
                    if (attribute.m_Type2 != null) list.Add(attribute.m_Type2);
                }
                result = list.Count == 0 ? Array.Empty<Type>() : list.ToArray();
            }
            s_RequiredComponents.AddOrUpdate(type, result);
            return result;
        }
    }

    internal static class ComponentQueries
    {
        /// <summary>Whether queries that skip inactive objects see this one: active in the hierarchy,
        /// or, for a prefab asset's objects (never in a scene), active by their own flags up the
        /// chain, as they would be once instantiated.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool Counts(GameObject go)
        {
            if (!go.m_IsPrefabAsset) return go.ActiveInHierarchyNoThrow;
            if (go.m_Destroyed) return false;
            for (var t = go.m_Transform; t != null; t = t.m_Parent)
                if (!t.m_GameObject.m_IsActive) return false;
            return true;
        }

        internal static void OnSelf(GameObject go, Type type, List<Component> results)
        {
            var comps = go.m_Components;
            for (int i = 0; i < comps.Count; i++)
            {
                var c = comps[i];
                if (!c.m_Destroyed && type.IsInstanceOfType(c))
                    results.Add(c);
            }
        }

        internal static void OnSelf<T>(GameObject go, List<T> results)
        {
            var comps = go.m_Components;
            for (int i = 0; i < comps.Count; i++)
            {
                var c = comps[i];
                if (!c.m_Destroyed && c is T typed)
                    results.Add(typed);
            }
        }

        /// <summary>The first match on the object or below it. As Unity's, the object itself is always
        /// searched; below it an inactive object (by its own flag) hides its subtree unless
        /// inactive ones are included. So a deactivated root still finds what its active children have.</summary>
        internal static Component InChildren(GameObject go, Type type, bool includeInactive)
        {
            var comps = go.m_Components;
            for (int i = 0; i < comps.Count; i++)
            {
                var c = comps[i];
                if (!c.m_Destroyed && type.IsInstanceOfType(c))
                    return c;
            }
            var children = go.m_Transform.m_Children;
            for (int i = 0; i < children.Count; i++)
            {
                var g = children[i].m_GameObject;
                if (g.m_Destroyed || (!includeInactive && !g.m_IsActive)) continue;
                var found = InChildren(g, type, includeInactive);
                if (found != null) return found;
            }
            return null;
        }

        internal static T InChildren<T>(GameObject go, bool includeInactive)
        {
            var comps = go.m_Components;
            for (int i = 0; i < comps.Count; i++)
            {
                var c = comps[i];
                if (!c.m_Destroyed && c is T typed)
                    return typed;
            }
            var children = go.m_Transform.m_Children;
            for (int i = 0; i < children.Count; i++)
            {
                var g = children[i].m_GameObject;
                if (g.m_Destroyed || (!includeInactive && !g.m_IsActive)) continue;
                var found = InChildren<T>(g, includeInactive);
                if (found != null) return found;
            }
            return default;
        }

        internal static void AllInChildren(GameObject go, Type type, bool includeInactive, List<Component> results)
        {
            OnSelf(go, type, results);
            var children = go.m_Transform.m_Children;
            for (int i = 0; i < children.Count; i++)
            {
                var g = children[i].m_GameObject;
                if (g.m_Destroyed || (!includeInactive && !g.m_IsActive)) continue;
                AllInChildren(g, type, includeInactive, results);
            }
        }

        internal static void AllInChildren<T>(GameObject go, bool includeInactive, List<T> results)
        {
            OnSelf(go, results);
            var children = go.m_Transform.m_Children;
            for (int i = 0; i < children.Count; i++)
            {
                var g = children[i].m_GameObject;
                if (g.m_Destroyed || (!includeInactive && !g.m_IsActive)) continue;
                AllInChildren(g, includeInactive, results);
            }
        }

        internal static Component InParent(GameObject go, Type type, bool includeInactive)
        {
            for (var t = go.m_Transform; t != null; t = t.m_Parent)
            {
                var g = t.m_GameObject;
                if (!includeInactive && !Counts(g)) continue;
                var comps = g.m_Components;
                for (int i = 0; i < comps.Count; i++)
                {
                    var c = comps[i];
                    if (!c.m_Destroyed && type.IsInstanceOfType(c))
                        return c;
                }
            }
            return null;
        }

        internal static T InParent<T>(GameObject go, bool includeInactive)
        {
            for (var t = go.m_Transform; t != null; t = t.m_Parent)
            {
                var g = t.m_GameObject;
                if (!includeInactive && !Counts(g)) continue;
                var comps = g.m_Components;
                for (int i = 0; i < comps.Count; i++)
                {
                    var c = comps[i];
                    if (!c.m_Destroyed && c is T typed)
                        return typed;
                }
            }
            return default;
        }

        internal static void AllInParent(GameObject go, Type type, bool includeInactive, List<Component> results)
        {
            for (var t = go.m_Transform; t != null; t = t.m_Parent)
            {
                var g = t.m_GameObject;
                if (!includeInactive && !Counts(g)) continue;
                OnSelf(g, type, results);
            }
        }

        internal static void AllInParent<T>(GameObject go, bool includeInactive, List<T> results)
        {
            for (var t = go.m_Transform; t != null; t = t.m_Parent)
            {
                var g = t.m_GameObject;
                if (!includeInactive && !Counts(g)) continue;
                OnSelf(g, results);
            }
        }
    }

    internal static class Hierarchy
    {
        internal const string AssetParentingRefused = "Setting the parent of a transform which resides in a Prefab Asset is disabled to prevent data corruption";
        const string AssetTransformRefused = "Transform resides in a Prefab asset and cannot be set to prevent data corruption";

        /// <summary>A transform of a prefab asset as loaded (not one an importer is building).</summary>
        internal static bool IsLoadedPrefabAsset(Transform t) =>
            t.m_GameObject.m_IsPrefabAsset && !EditorHooks.Current.IsScriptedImporting && !EditorHooks.Current.IsAnyAssetImporting;

        /// <summary>Scripts cannot change the hierarchy of a loaded prefab asset: a parent inside an
        /// asset is refused with one error, an asset's transform moved out of it (to the scene or to
        /// no parent) with another, and nothing changes (Unity 6000.0.71f1,
        /// tests/projects/gameinterop hier.*).</summary>
        internal static bool RefusesAssetParenting(Transform t, Transform parent)
        {
            if (parent != null && IsLoadedPrefabAsset(parent))
            {
                Debug.LogError(AssetParentingRefused, t);
                return true;
            }
            if (IsLoadedPrefabAsset(t))
            {
                Debug.LogError(AssetTransformRefused, t);
                return true;
            }
            return false;
        }

        internal static void SetParent(Transform t, Transform parent, bool worldPositionStays, int siblingIndex)
        {
            Transform.SyncJobs();
            var go = t.m_GameObject;
            Vector3 worldPosition = default, worldScale = default;
            Quaternion worldRotation = default;
            if (worldPositionStays)
            {
                worldPosition = t.position;
                worldRotation = t.rotation;
                worldScale = t.lossyScale;
            }
            bool sceneChanged = false;
            // The whole subtree (inactive objects too) hears of it before the relinking (measured:
            // tests/projects/messages).
            Messaging.SendToHierarchy(t, "OnBeforeTransformParentChanged");
            if (t.m_Destroyed || (parent != null && parent.m_Destroyed)) return;
            // A script that hears it may have moved the transform already: it leaves its parent (and
            // activity) of now, and the request still decides where it ends up (Unity 6000.0.71f1,
            // tests/projects/gameinterop reentrant.before).
            var oldParent = t.m_Parent;
            bool wasActive = go.activeInHierarchy;
            if (oldParent == null) SceneRegistry.RemoveRoot(go);
            else oldParent.m_Children.Remove(t);

            t.m_Parent = parent;
            if (parent == null)
            {
                var scene = SceneRegistry.Get(go.m_Scene) ?? SceneRegistry.EnsureActive();
                if (siblingIndex >= 0 && siblingIndex < scene.Roots.Count) scene.Roots.Insert(siblingIndex, go);
                else scene.Roots.Add(go);
            }
            else
            {
                if (siblingIndex >= 0 && siblingIndex < parent.m_Children.Count) parent.m_Children.Insert(siblingIndex, t);
                else parent.m_Children.Add(t);
                if (parent.m_GameObject.m_Scene != go.m_Scene)
                {
                    SceneRegistry.SetSceneRecursive(t, parent.m_GameObject.m_Scene);
                    sceneChanged = true;
                }
            }

            t.RecordHierarchyParentChange(oldParent, parent);
            if (worldPositionStays) t.KeepWorldPose(worldPosition, worldRotation, worldScale, parent);
            else t.MarkChanged();
            if (!ReferenceEquals(oldParent, parent))
            {
                PhysicsWorld.NotifyContactTopologyChanged();
                PhysicsWorld.NotifyWheelTopologyChanged();
                EditorHooks.Current.MarkObjectDirty(t);
                if (oldParent != null) EditorHooks.Current.MarkObjectDirty(oldParent);
                if (parent != null) EditorHooks.Current.MarkObjectDirty(parent);
            }
            // At its kept world pose, before its messages, its 2D bodies and colliders go to the new
            // scene's physics scene (the 3D ones move at the next physics access).
            if (sceneChanged) Unbound.Runtime.Physics2DWorld.SceneMembershipChanged();
            PhysicsWorld.ArticulationHierarchyChanged(t, oldParent);

            // Renderers that changed canvas lose their depth at once (tests/projects/uidepth).
            Unbound.Runtime.CanvasSystem.ReleaseDepths(t);
            UnityEngine.Rendering.SortingGroup.ParentChanged(t, parent);
            // The subtree's activity follows its new parent before the parent messages: OnDisable
            // comes before OnTransformParentChanged under an inactive parent, in the new scene
            // (matches the Unity 6000.0.71f1 Editor, tests/projects/localphysics reparent.*).
            bool isActive = go.ActiveInHierarchyNoThrow;
            if (wasActive != isActive)
                Lifecycle.OnHierarchyActiveChanged(go, isActive);
            // A script there may have destroyed the subtree: its parents still hear of it.
            if (!t.m_Destroyed) Messaging.SendToHierarchy(t, "OnTransformParentChanged");
            if (oldParent != null && !oldParent.m_Destroyed) Messaging.SendFast(oldParent.m_GameObject, "OnTransformChildrenChanged");
            if (parent != null && !parent.m_Destroyed) Messaging.SendFast(parent.m_GameObject, "OnTransformChildrenChanged");
            if (!t.m_Destroyed) t.OnHierarchyChanged();
        }

        internal static List<Transform> Siblings(Transform t)
        {
            if (t.m_Parent != null) return t.m_Parent.m_Children;
            var scene = SceneRegistry.Get(t.m_GameObject.m_Scene);
            var list = new List<Transform>();
            if (scene != null)
                foreach (var go in scene.Roots) list.Add(go.m_Transform);
            return list;
        }

        internal static int GetSiblingIndex(Transform t)
        {
            if (t.m_Parent != null) return t.m_Parent.m_Children.IndexOf(t);
            var scene = SceneRegistry.Get(t.m_GameObject.m_Scene);
            return scene != null ? scene.Roots.IndexOf(t.m_GameObject) : 0;
        }

        internal static void SetSiblingIndex(Transform t, int index)
        {
            if (t.m_Parent != null)
            {
                var list = t.m_Parent.m_Children;
                list.Remove(t);
                index = index < 0 || index > list.Count ? list.Count : index;
                list.Insert(index, t);
                PhysicsWorld.NotifyWheelTopologyChanged();
                Messaging.SendFast(t.m_Parent.m_GameObject, "OnTransformChildrenChanged");
            }
            else
            {
                var scene = SceneRegistry.Get(t.m_GameObject.m_Scene);
                if (scene == null) return;
                scene.Roots.Remove(t.m_GameObject);
                index = Math.Clamp(index, 0, scene.Roots.Count);
                scene.Roots.Insert(index, t.m_GameObject);
            }
            EditorHooks.Current.MarkHierarchyDirty(t.m_GameObject);
            SceneRegistry.BumpHierarchyRevisionFor(t.m_GameObject);
            t.OnHierarchyChanged();
        }
    }

    /// <summary>The project's tags (ProjectSettings/TagManager.asset) and the built-in ones,
    /// indexed as in Unity 6000.0.71f1 (built-ins at 0, 1, 2, 3, 5, 6, 7; custom tags from 20000;
    /// tests/projects/editordialogstags).</summary>
    internal static class TagManager
    {
        internal const uint CustomTagStart = 20000;
        internal const uint UndefinedTagIndex = uint.MaxValue;
        internal const uint MainCameraIndex = 5;

        static readonly (uint Index, string Name)[] s_BuiltinEntries =
        {
            (0, "Untagged"),
            (1, "Respawn"),
            (2, "Finish"),
            (3, "EditorOnly"),
            (5, "MainCamera"),
            (6, "Player"),
            (7, "GameController"),
        };

        static readonly Dictionary<string, uint> s_TagToIndex = InitTagToIndex();
        static readonly Dictionary<uint, string> s_IndexToTag = InitIndexToTag();
        static readonly List<string> s_Ordered = InitOrdered();

        static Dictionary<string, uint> InitTagToIndex()
        {
            var map = new Dictionary<string, uint>(s_BuiltinEntries.Length);
            foreach (var (idx, name) in s_BuiltinEntries) map[name] = idx;
            return map;
        }

        static Dictionary<uint, string> InitIndexToTag()
        {
            var map = new Dictionary<uint, string>(s_BuiltinEntries.Length);
            foreach (var (idx, name) in s_BuiltinEntries) map[idx] = name;
            return map;
        }

        static List<string> InitOrdered()
        {
            var list = new List<string>(s_BuiltinEntries.Length);
            foreach (var (_, name) in s_BuiltinEntries) list.Add(name);
            return list;
        }

        static bool IsBuiltinName(string tag)
        {
            for (int i = 0; i < s_BuiltinEntries.Length; i++)
                if (s_BuiltinEntries[i].Name == tag) return true;
            return false;
        }

        static uint NextCustomIndex()
        {
            uint max = 0;
            bool anyCustom = false;
            foreach (uint idx in s_IndexToTag.Keys)
            {
                if (idx >= CustomTagStart && (!anyCustom || idx > max))
                {
                    max = idx;
                    anyCustom = true;
                }
            }
            return anyCustom ? max + 1 : CustomTagStart;
        }

        internal static string[] Layers = DefaultLayers();

        internal static string[] DefaultLayers() => new[] { "Default", "TransparentFX", "Ignore Raycast", "", "Water", "UI", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "" };

        internal static string[] NormalizeLayerNames(IEnumerable<string> authored)
        {
            var names = DefaultLayers();
            int index = 0;
            foreach (var name in authored)
            {
                if (index >= names.Length) break;
                if (names[index].Length == 0) names[index] = name;
                index++;
            }
            return names;
        }

        internal static void SetProjectLayers(IEnumerable<string> authored)
        {
            if (Compat.TagManagerScalarLayoutMeasured)
            {
                NormalizeLayerNames(authored).CopyTo(Layers, 0);
                return;
            }
            int index = 0;
            foreach (var name in authored)
            {
                if (index >= Layers.Length) break;
                Layers[index++] = name;
            }
        }

        /// <summary>The tags in the Editor's order: the built-in ones, then the project's.</summary>
        internal static string[] All => s_Ordered.ToArray();

        /// <summary>The project's tags (<paramref name="replace"/>: instead of the ones it had).</summary>
        internal static void SetProjectTags(IEnumerable<string> tags, bool replace = false)
        {
            if (replace)
            {
                s_TagToIndex.Clear();
                s_IndexToTag.Clear();
                s_Ordered.Clear();
                foreach (var (idx, name) in s_BuiltinEntries)
                {
                    s_TagToIndex[name] = idx;
                    s_IndexToTag[idx] = name;
                    s_Ordered.Add(name);
                }
            }
            uint nextCustom = NextCustomIndex();
            foreach (var tag in tags)
            {
                if (string.IsNullOrEmpty(tag) || s_TagToIndex.ContainsKey(tag)) continue;
                uint idx = nextCustom++;
                s_TagToIndex[tag] = idx;
                s_IndexToTag[idx] = tag;
                s_Ordered.Add(tag);
            }
        }

        internal static bool RemoveTag(string tag)
        {
            if (string.IsNullOrEmpty(tag) || !s_TagToIndex.TryGetValue(tag, out uint idx)) return false;
            s_TagToIndex.Remove(tag);
            s_IndexToTag.Remove(idx);
            s_Ordered.Remove(tag);
            return true;
        }

        /// <summary>Restores canonical built-in tags and compacts custom tag indices densely from
        /// <see cref="CustomTagStart"/> in their current order (matches TagManager save behaviour
        /// in Unity 6000.0.71f1, tests/projects/editordialogstags removetag.afterSpecialSave and
        /// readd.saveCompact).</summary>
        internal static void RebuildOnSave()
        {
            var custom = new List<string>(s_Ordered.Count);
            for (int i = 0; i < s_Ordered.Count; i++)
                if (!IsBuiltinName(s_Ordered[i])) custom.Add(s_Ordered[i]);
            SetProjectTags(custom, replace: true);
        }

        internal static (uint Index, string Name)[] Snapshot()
        {
            var entries = new (uint Index, string Name)[s_Ordered.Count];
            for (int i = 0; i < s_Ordered.Count; i++)
                entries[i] = (s_TagToIndex[s_Ordered[i]], s_Ordered[i]);
            return entries;
        }

        internal static void RestoreSnapshot((uint Index, string Name)[] entries)
        {
            s_TagToIndex.Clear();
            s_IndexToTag.Clear();
            s_Ordered.Clear();
            foreach (var (idx, name) in entries)
            {
                s_TagToIndex[name] = idx;
                s_IndexToTag[idx] = name;
                s_Ordered.Add(name);
            }
        }

        internal static bool IsDefined(string tag) => tag != null && s_TagToIndex.ContainsKey(tag);

        internal static bool TryGetTagIndex(string tag, out uint index)
        {
            if (tag != null && s_TagToIndex.TryGetValue(tag, out index)) return true;
            index = UndefinedTagIndex;
            return false;
        }

        internal static string TagToString(uint index) =>
            s_IndexToTag.TryGetValue(index, out var name) ? name : "";
    }
}
