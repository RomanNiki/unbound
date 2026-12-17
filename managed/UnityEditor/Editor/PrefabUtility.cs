using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>
    /// Prefab queries, answered from the prefab instance links the loaded files keep
    /// (<see cref="PrefabLinks"/>): prefab assets, the nested instances and variants inside them, and
    /// the instances PrefabUtility.InstantiatePrefab makes. Clones made by Object.Instantiate are
    /// plain objects (measured: tests/projects/editorcallbacks).
    /// </summary>
    public sealed partial class PrefabUtility
    {
        internal static partial class GameObjectStyles
        {
            public static Texture2D gameObjectIcon = EditorGUIUtility.LoadIconRequired("UnityEngine/GameObject Icon");
            public static Texture2D prefabIcon = EditorGUIUtility.LoadIconRequired("Prefab Icon");
        }

        /// <summary>The Hierarchy/Inspector icon for <paramref name="gameObject"/>
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/prefabdebug pf.icon.*).</summary>
        public static Texture2D GetIconForGameObject(GameObject gameObject)
        {
            if (gameObject == null) throw new ArgumentNullException(nameof(gameObject));
            if (IsAnyPrefabInstanceRoot(gameObject))
            {
                if (IsPrefabAssetMissing(gameObject))
                    return GameObjectStyles.prefabIcon;
                // Resolve the nearest prefab asset root along the source chain so nested variants
                // inside regular prefabs (and regular prefabs inside variants), as well as variant
                // prefab asset roots themselves, get their own icon.
                GameObject assetRoot = InPrefabAsset(gameObject) && gameObject.transform.parent == null
                    ? gameObject
                    : null;
                if (assetRoot == null)
                {
                    Object cur = gameObject;
                    for (int depth = 0; depth < 64 && Source(cur) is GameObject next; depth++)
                    {
                        cur = next;
                        if (next.transform.parent == null) { assetRoot = next; break; }
                    }
                }
                var kind = assetRoot != null ? AssetKind(assetRoot) : GetPrefabAssetType(gameObject);
                return kind switch
                {
                    PrefabAssetType.Variant => EditorGUIUtility.LoadIconRequired("PrefabVariant Icon"),
                    PrefabAssetType.Model => EditorGUIUtility.LoadIconRequired("PrefabModel Icon"),
                    _ => GameObjectStyles.prefabIcon,
                };
            }
            return GameObjectStyles.gameObjectIcon;
        }

        /// <summary>True when adding <paramref name="prefabAssetThatWillBeAdded"/> inside
        /// <paramref name="prefabAssetThatIsAddedTo"/> would create a direct or transitive nesting or
        /// variant cycle (matches the Unity 6000.0.71f1 Editor, tests/projects/prefabdebug pf.cyclic.*).</summary>
        internal static bool CheckIfAddingPrefabWouldResultInCyclicNesting(Object prefabAssetThatIsAddedTo, Object prefabAssetThatWillBeAdded)
        {
            if (prefabAssetThatIsAddedTo == null || prefabAssetThatWillBeAdded == null) return false;
            if (!IsPartOfPrefabAsset(prefabAssetThatIsAddedTo) || !IsPartOfPrefabAsset(prefabAssetThatWillBeAdded)) return false;
            string targetGuid = GuidOf(prefabAssetThatIsAddedTo);
            string addedGuid = GuidOf(prefabAssetThatWillBeAdded);
            if (string.IsNullOrEmpty(targetGuid) || string.IsNullOrEmpty(addedGuid)) return false;
            return string.Equals(targetGuid, addedGuid, StringComparison.OrdinalIgnoreCase)
                || PrefabAssets.Chain(addedGuid).Contains(targetGuid);
        }

        static GameObject GameObjectOf(Object o) => o as GameObject ?? (o as Component)?.m_GameObject;

        static bool InPrefabAsset(Object o)
        {
            if (o == null) return false;
            var go = GameObjectOf(o);
            return go != null && go.m_IsPrefabAsset;
        }

        static bool InInstance(Object o) => o != null && PrefabLinks.Of(o) != null;

        static Object Source(Object o) => o == null ? null : PrefabLinks.Source(o);

        static string GuidOf(Object o) => o != null && AssetDatabaseRuntime.TryGetLocation(o, out var guid, out _) ? guid : null;

        static readonly Dictionary<string, PrefabAssetType> s_Kinds = new Dictionary<string, PrefabAssetType>(StringComparer.OrdinalIgnoreCase);

        internal static void InvalidateAssetKind(string guid)
        {
            if (!string.IsNullOrEmpty(guid)) s_Kinds.Remove(guid);
        }

        /// <summary>A prefab asset's kind: a model's, a variant (its root is an instance of another
        /// prefab), or a regular prefab.</summary>
        static PrefabAssetType AssetKind(Object assetObject)
        {
            var guid = GuidOf(assetObject);
            if (guid == null) return PrefabAssetType.NotAPrefab;
            if (s_Kinds.TryGetValue(guid, out var kind)) return kind;
            if (!AssetDatabaseRuntime.TryInfo(guid, out var info)) return PrefabAssetType.NotAPrefab;
            // A SpeedTree 8 tree is a model too (tests/projects/speedtree8 prefabType).
            if (info?.Kind == "model" || info?.Kind == Unbound.SpeedTree.SpeedTree8Imports.Kind) kind = PrefabAssetType.Model;
            else
            {
                var go = GameObjectOf(assetObject);
                var root = go != null ? go.transform.root.gameObject : null;
                kind = root != null && InInstance(root) ? PrefabAssetType.Variant : PrefabAssetType.Regular;
            }
            return s_Kinds[guid] = kind;
        }

        static bool Exists(string guid)
        {
            if (guid == null) return false;
            if (s_Kinds.ContainsKey(guid)) return true;
            if (AssetDatabaseRuntime.LoadedOrNull(guid) is LoadedFile loaded && loaded.MainObject != null && !loaded.MainObject.m_Destroyed) return true;
            if (AssetDatabaseRuntime.InfoOverride == null && AssetDatabase.Lists(guid)) return true;
            return AssetDatabaseRuntime.TryInfo(guid, out var info) && info?.Path is string path && path.Length > 0;
        }

        /// <summary>An instance whose prefab is gone.</summary>
        static bool Missing(Object o) => Missing(PrefabLinks.Of(o));

        static bool Missing(PrefabLink link)
        {
            if (link == null) return false;
            return link.Instance.SourceMissing || !Exists(link.Instance.SourceGuid ?? link.SourceGuid);
        }

        public static bool IsPartOfPrefabAsset(Object componentOrGameObject) => InPrefabAsset(componentOrGameObject);

        public static bool IsPartOfPrefabInstance(Object componentOrGameObject) => InInstance(componentOrGameObject);

        public static bool IsPartOfAnyPrefab(Object componentOrGameObject) =>
            InPrefabAsset(componentOrGameObject) || InInstance(componentOrGameObject);

        public static bool IsPartOfNonAssetPrefabInstance(Object componentOrGameObject) =>
            InInstance(componentOrGameObject) && !InPrefabAsset(componentOrGameObject);

        public static bool IsPartOfRegularPrefab(Object componentOrGameObject) => GetPrefabAssetType(componentOrGameObject) == PrefabAssetType.Regular;

        public static bool IsPartOfModelPrefab(Object componentOrGameObject) => GetPrefabAssetType(componentOrGameObject) == PrefabAssetType.Model;

        public static bool IsPartOfVariantPrefab(Object componentOrGameObject) => GetPrefabAssetType(componentOrGameObject) == PrefabAssetType.Variant;

        /// <summary>A model's prefab, or a prefab of a read-only package.</summary>
        public static bool IsPartOfImmutablePrefab(Object componentOrGameObject)
        {
            var type = GetPrefabAssetType(componentOrGameObject);
            if (type == PrefabAssetType.Model) return true;
            if (type == PrefabAssetType.NotAPrefab || type == PrefabAssetType.MissingAsset) return false;
            var asset = InPrefabAsset(componentOrGameObject) ? componentOrGameObject : Source(componentOrGameObject);
            var package = PackageManager.PackageInfo.FindForAssetPath(AssetDatabase.GetAssetPath(asset));
            return package != null && package.source != PackageManager.PackageSource.Embedded && package.source != PackageManager.PackageSource.Local;
        }

        /// <summary>The prefab of an asset object; of an instance's object, the prefab of its source.</summary>
        public static PrefabAssetType GetPrefabAssetType(Object componentOrGameObject)
        {
            if (InPrefabAsset(componentOrGameObject)) return AssetKind(componentOrGameObject);
            if (!InInstance(componentOrGameObject)) return PrefabAssetType.NotAPrefab;
            var source = Source(componentOrGameObject);
            return source == null ? PrefabAssetType.MissingAsset : AssetKind(source);
        }

        /// <summary>Connected for the objects of a scene's instance; prefab assets are not instances.</summary>
        public static PrefabInstanceStatus GetPrefabInstanceStatus(Object componentOrGameObject)
        {
            if (!IsPartOfNonAssetPrefabInstance(componentOrGameObject)) return PrefabInstanceStatus.NotAPrefab;
            return Missing(componentOrGameObject) ? PrefabInstanceStatus.MissingAsset : PrefabInstanceStatus.Connected;
        }

        public static bool IsPrefabAssetMissing(Object instanceComponentOrGameObject) =>
            InInstance(instanceComponentOrGameObject) && Missing(instanceComponentOrGameObject);

        public static Object GetPrefabInstanceHandle(Object instanceComponentOrGameObject) =>
            PrefabLinks.Of(instanceComponentOrGameObject)?.Instance.Handle;

        public static T GetCorrespondingObjectFromSource<T>(T componentOrGameObject) where T : Object =>
            Source(componentOrGameObject) as T;

        /// <summary>The end of the source chain: an asset object that is no instance answers itself.</summary>
        public static TObject GetCorrespondingObjectFromOriginalSource<TObject>(TObject componentOrGameObject) where TObject : Object
        {
            if (!IsPartOfAnyPrefab(componentOrGameObject)) return null;
            var current = componentOrGameObject;
            for (int depth = 0; depth < 64 && Source(current) is TObject next; depth++) current = next;
            return current;
        }

        /// <summary>The root of the object's own instance: the topmost object of its PrefabInstance.</summary>
        public static GameObject GetOutermostPrefabInstanceRoot(Object componentOrGameObject)
        {
            var link = PrefabLinks.Of(componentOrGameObject);
            var go = GameObjectOf(componentOrGameObject);
            if (link == null || go == null) return null;
            var root = go;
            for (var t = go.transform.parent; t != null; t = t.parent)
            {
                var parentLink = PrefabLinks.Of(t.m_GameObject);
                if (parentLink == null || parentLink.Instance != link.Instance) break;
                root = t.m_GameObject;
            }
            return root;
        }

        /// <summary>The nearest object up the hierarchy that is the root of an instance at any
        /// nesting level.</summary>
        public static GameObject GetNearestPrefabInstanceRoot(Object componentOrGameObject)
        {
            if (!InInstance(componentOrGameObject)) return null;
            for (var t = GameObjectOf(componentOrGameObject)?.transform; t != null; t = t.parent)
            {
                if (!InInstance(t.m_GameObject)) return null;
                if (IsAnyPrefabInstanceRoot(t.m_GameObject)) return t.m_GameObject;
            }
            return null;
        }

        /// <summary>An instance's object whose source chain reaches a prefab's root.</summary>
        public static bool IsAnyPrefabInstanceRoot(GameObject gameObject)
        {
            var link = PrefabLinks.Of(gameObject);
            if (link == null) return false;
            // A missing prefab's instance has no source chain: its root is its topmost object.
            if (Missing(link))
            {
                var parent = gameObject.m_Transform?.m_Parent;
                return parent == null || PrefabLinks.Of(parent.m_GameObject)?.Instance != link.Instance;
            }
            Object current = link.SourceGuid != null
                ? AssetDatabaseRuntime.Load(link.SourceGuid, link.SourceFileId, typeof(GameObject))
                : null;
            for (int depth = 0; depth < 64 && current is GameObject source; depth++)
            {
                if (source.m_Transform?.m_Parent == null) return true;
                current = Source(source);
            }
            return false;
        }

        /// <summary>
        /// Per-traversal lookup cache for hierarchy walks (<see cref="IsPartOfPrefabInstance"/>,
        /// <see cref="IsAnyPrefabInstanceRoot"/>, <see cref="GetPrefabAssetPathOfNearestInstanceRoot"/>).
        /// For non-asset, non-missing scene prefab instances, both root status and nearest asset path
        /// depend solely on <c>(link.SourceGuid, link.SourceFileId)</c>, reducing O(N * chainDepth)
        /// repeated prefab-asset walks to O(unique prefab nodes) with identical semantics across nested
        /// prefabs, prefab variants, added GameObject overrides, and missing prefabs.
        /// </summary>
        internal sealed class PrefabHierarchyCache
        {
            readonly Dictionary<(string SourceGuid, long SourceFileId), string> m_Paths = new();
            readonly Dictionary<(string SourceGuid, long SourceFileId), bool> m_Roots = new();
            readonly Dictionary<PrefabInstanceData, bool> m_MissingInstances = new(ReferenceEqualityComparer.Instance);

            internal void Clear()
            {
                m_Paths.Clear();
                m_Roots.Clear();
                m_MissingInstances.Clear();
            }

            bool IsMissingInstance(PrefabLink link)
            {
                // When the instance itself has no SourceGuid, Missing(link) falls back to link.SourceGuid
                // and therefore varies per link rather than per PrefabInstanceData.
                if (!link.Instance.SourceMissing && link.Instance.SourceGuid == null)
                    return Missing(link);
                if (m_MissingInstances.TryGetValue(link.Instance, out bool missing))
                    return missing;
                missing = Missing(link);
                m_MissingInstances[link.Instance] = missing;
                return missing;
            }

            internal string ResolvePath(GameObject go, out bool isPrefabInstance)
            {
                if (go == null)
                {
                    isPrefabInstance = false;
                    return "";
                }
                var link = PrefabLinks.Of(go);
                isPrefabInstance = link != null;
                if (go.m_IsPrefabAsset)
                    return GetPrefabAssetPathOfNearestInstanceRoot(go);
                if (link == null)
                    return "";
                if (IsMissingInstance(link) || link.SourceGuid == null)
                    return GetPrefabAssetPathOfNearestInstanceRoot(go);
                var key = (link.SourceGuid, link.SourceFileId);
                if (!m_Paths.TryGetValue(key, out string path))
                {
                    path = GetPrefabAssetPathOfNearestInstanceRoot(go);
                    m_Paths[key] = path;
                }
                return path;
            }

            internal void Resolve(GameObject go, out bool isPrefabInstance, out bool isPrefabRoot, out string prefabAssetPath)
            {
                if (go == null)
                {
                    isPrefabInstance = false;
                    isPrefabRoot = false;
                    prefabAssetPath = null;
                    return;
                }
                var link = PrefabLinks.Of(go);
                isPrefabInstance = link != null;
                if (!isPrefabInstance)
                {
                    isPrefabRoot = false;
                    prefabAssetPath = null;
                    return;
                }
                if (go.m_IsPrefabAsset)
                {
                    isPrefabRoot = IsAnyPrefabInstanceRoot(go);
                    prefabAssetPath = GetPrefabAssetPathOfNearestInstanceRoot(go);
                    return;
                }
                if (IsMissingInstance(link))
                {
                    var parent = go.m_Transform?.m_Parent;
                    isPrefabRoot = parent == null || PrefabLinks.Of(parent.m_GameObject)?.Instance != link.Instance;
                    prefabAssetPath = GetPrefabAssetPathOfNearestInstanceRoot(go);
                    return;
                }
                if (link.SourceGuid == null)
                {
                    isPrefabRoot = false;
                    prefabAssetPath = GetPrefabAssetPathOfNearestInstanceRoot(go);
                    return;
                }
                var key = (link.SourceGuid, link.SourceFileId);
                if (!m_Roots.TryGetValue(key, out isPrefabRoot))
                {
                    isPrefabRoot = IsAnyPrefabInstanceRoot(go);
                    m_Roots[key] = isPrefabRoot;
                }
                if (!m_Paths.TryGetValue(key, out prefabAssetPath))
                {
                    prefabAssetPath = GetPrefabAssetPathOfNearestInstanceRoot(go);
                    m_Paths[key] = prefabAssetPath;
                }
            }
        }

        public static bool IsOutermostPrefabInstanceRoot(GameObject gameObject) =>
            IsAnyPrefabInstanceRoot(gameObject) && GetOutermostPrefabInstanceRoot(gameObject) == gameObject;

        /// <summary>A GameObject an instance does not have from its prefab, under one of its objects.</summary>
        public static bool IsAddedGameObjectOverride(GameObject gameObject)
        {
            if (gameObject == null || InInstance(gameObject)) return false;
            var parent = gameObject.transform.parent;
            return parent != null && InInstance(parent.m_GameObject);
        }

        /// <summary>A component an instance's GameObject does not have from its prefab.</summary>
        public static bool IsAddedComponentOverride(Object component) =>
            component is Component c && !InInstance(c) && InInstance(c.m_GameObject);

        /// <summary>The path of the prefab the object comes from: along the source chain, the first
        /// object of a variant, else the original source (measured: tests/projects/editorcallbacks).</summary>
        public static string GetPrefabAssetPathOfNearestInstanceRoot(Object instanceComponentOrGameObject)
        {
            if (!IsPartOfAnyPrefab(instanceComponentOrGameObject)) return "";
            var current = instanceComponentOrGameObject;
            for (int depth = 0; depth < 64; depth++)
            {
                if (InPrefabAsset(current) && AssetKind(current) == PrefabAssetType.Variant) break;
                var next = Source(current);
                if (next == null) break;
                current = next;
            }
            return AssetDatabase.GetAssetPath(current);
        }

        /// <summary>The obsolete prefab type of an object.</summary>
        [global::System.@ObsoleteAttribute("Use GetPrefabAssetType and GetPrefabInstanceStatus to get the full picture about Prefab types.")]
        public static PrefabType GetPrefabType(Object target)
        {
            if (target == null)
            {
                if (Compat.EditorUtilsProgramMeasured)
                    throw new ArgumentNullException("componentOrGameObject");
                return PrefabType.None;
            }
            var type = GetPrefabAssetType(target);
            if (InPrefabAsset(target)) return type == PrefabAssetType.Model ? PrefabType.ModelPrefab : PrefabType.Prefab;
            if (!InInstance(target)) return PrefabType.None;
            if (type == PrefabAssetType.MissingAsset) return PrefabType.MissingPrefabInstance;
            return type == PrefabAssetType.Model ? PrefabType.ModelPrefabInstance : PrefabType.PrefabInstance;
        }

        [global::System.@ObsoleteAttribute("Use GetCorrespondingObjectFromSource.")]
        public static Object GetPrefabParent(Object obj) => GetCorrespondingObjectFromSource(obj);

        /// <summary>
        /// A connected instance of a prefab asset: a copy named as the prefab, each object linked to
        /// its source, with the root's name and pose recorded as its overrides (measured:
        /// tests/projects/editorcallbacks). Other objects are copied as Object.Instantiate copies them.
        /// </summary>
        public static Object InstantiatePrefab(Object assetComponentOrGameObject) => Instantiate(assetComponentOrGameObject, null, null);

        public static Object InstantiatePrefab(Object assetComponentOrGameObject, Transform parent) => Instantiate(assetComponentOrGameObject, parent, null);

        public static Object InstantiatePrefab(Object assetComponentOrGameObject, UnityEngine.SceneManagement.Scene destinationScene) =>
            Instantiate(assetComponentOrGameObject, null, destinationScene);

        static Object Instantiate(Object asset, Transform parent, UnityEngine.SceneManagement.Scene? scene)
        {
            var go = asset as GameObject;
            if (go == null || !go.m_IsPrefabAsset || go.transform.parent != null || GuidOf(go) == null)
                return scene.HasValue ? Object.Instantiate(asset, scene.Value) : Object.Instantiate(asset, parent);
            var guid = GuidOf(go);
            var instance = new PrefabInstanceData { SourceGuid = guid, InstantiatedStamp = PrefabRecordTiming.Stamp };
            void Link(Dictionary<Object, Object> clones)
            {
                foreach (var pair in clones)
                {
                    if (!AssetDatabaseRuntime.TryGetLocation(pair.Key, out var sourceGuid, out var fileId)) continue;
                    PrefabLinks.Set(pair.Value, new PrefabLink { SourceGuid = sourceGuid, SourceFileId = fileId, Instance = instance });
                }
                foreach (var (target, path) in DefaultOverrides(go))
                    if (AssetDatabaseRuntime.TryGetLocation(target, out var targetGuid, out var targetId))
                        instance.Stored.Add((new ObjectRef(targetId, targetGuid, 3), path, DefaultOverrideValue(target, path), default));
                instance.OrderByTarget();
            }
            var clone = Instantiation.CloneLinked(go, parent, scene, Link);
            return clone;
        }

        /// <summary>The overrides an instance always has: its root's local pose and name (stored in
        /// target order, <see cref="PrefabInstanceData.OrderByTarget"/>).</summary>
        internal static IEnumerable<(Object Target, string Path)> DefaultOverrides(GameObject root)
        {
            var t = root.transform;
            foreach (var path in t is RectTransform ? RectTransformDefaults : TransformDefaults)
                yield return (t, path);
            yield return (root, "m_Name");
        }

        /// <summary>A default override's value as text: the source's name or local pose component.</summary>
        internal static string DefaultOverrideValue(Object target, string path)
        {
            if (path == "m_Name") return target.name;
            var dot = path.IndexOf('.');
            var field = path.Substring(0, dot);
            var axis = path[dot + 1];
            Vector4 v;
            switch (field)
            {
                case "m_LocalPosition": v = ((Transform)target).m_LocalPosition; break;
                case "m_LocalRotation": { var q = ((Transform)target).m_LocalRotation; v = new Vector4(q.x, q.y, q.z, q.w); break; }
                case "m_LocalEulerAnglesHint": v = ((Transform)target).m_LocalEulerAnglesHint; break;
                case "m_Pivot": v = ((RectTransform)target).pivot; break;
                case "m_AnchorMax": v = ((RectTransform)target).anchorMax; break;
                case "m_AnchorMin": v = ((RectTransform)target).anchorMin; break;
                case "m_SizeDelta": v = ((RectTransform)target).sizeDelta; break;
                case "m_AnchoredPosition": v = ((RectTransform)target).anchoredPosition; break;
                default: return "";
            }
            float c = axis switch { 'x' => v.x, 'y' => v.y, 'z' => v.z, _ => v.w };
            return FloatText.Format(c);
        }

        static readonly string[] TransformDefaults =
        {
            "m_LocalPosition.x", "m_LocalPosition.y", "m_LocalPosition.z",
            "m_LocalRotation.w", "m_LocalRotation.x", "m_LocalRotation.y", "m_LocalRotation.z",
            "m_LocalEulerAnglesHint.x", "m_LocalEulerAnglesHint.y", "m_LocalEulerAnglesHint.z",
        };

        static readonly string[] RectTransformDefaults =
        {
            "m_Pivot.x", "m_Pivot.y", "m_AnchorMax.x", "m_AnchorMax.y", "m_AnchorMin.x", "m_AnchorMin.y",
            "m_SizeDelta.x", "m_SizeDelta.y",
            "m_LocalPosition.x", "m_LocalPosition.y", "m_LocalPosition.z",
            "m_LocalRotation.w", "m_LocalRotation.x", "m_LocalRotation.y", "m_LocalRotation.z",
            "m_AnchoredPosition.x", "m_AnchoredPosition.y",
            "m_LocalEulerAnglesHint.x", "m_LocalEulerAnglesHint.y", "m_LocalEulerAnglesHint.z",
        };

        /// <summary>The properties of an instance root an instance always overrides
        /// (<c>SerializedProperty.isDefaultOverride</c>): the name of each of its objects and the
        /// Transform's local pose (measured for Transform: tests/projects/editorcallbacks).</summary>
        internal static bool IsDefaultOverrideProperty(Object target, string path)
        {
            var go = GameObjectOf(target);
            if (go == null || !IsAnyPrefabInstanceRoot(go) || GetOutermostPrefabInstanceRoot(go) != go) return false;
            var top = path.IndexOf('.') is int dot && dot >= 0 ? path.Substring(0, dot) : path;
            if (top == "m_Name") return true;
            if (target is RectTransform)
                return top is "m_LocalPosition" or "m_LocalRotation" or "m_LocalEulerAnglesHint" or "m_RootOrder"
                    or "m_AnchoredPosition" or "m_SizeDelta" or "m_AnchorMin" or "m_AnchorMax" or "m_Pivot";
            if (target is Transform)
                return top is "m_LocalPosition" or "m_LocalRotation" or "m_LocalEulerAnglesHint" or "m_RootOrder";
            return false;
        }

        /// <summary>Whether an instance's object has the property (or a part of it) modified.</summary>
        internal static bool IsOverride(Object target, string path)
        {
            var link = PrefabLinks.Of(target);
            if (link == null) return false;
            if (link.Instance.Modifies(link.SourceGuid, link.SourceFileId, path)) return true;
            if (!PrefabRecords.IsRecorded(target)) return false;
            foreach (var m in PrefabInstances.Modifications(link.Instance))
            {
                if (m.Target.IsNull) continue;
                var guid = m.Target.Guid ?? link.Instance.SourceGuid;
                if (m.Target.FileId != link.SourceFileId || !string.Equals(guid, link.SourceGuid, StringComparison.OrdinalIgnoreCase)) continue;
                if (m.Path.Length == path.Length ? m.Path == path : m.Path.Length > path.Length && m.Path[path.Length] == '.' && m.Path.StartsWith(path, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        /// <summary>The object's script fields are overrides from now on: a scene save records
        /// those that differ from the prefab (<see cref="SceneFiles"/>; measured: without it a
        /// script's change to an instance is not saved). It does not dirty the scene (measured).</summary>
        public static void RecordPrefabInstancePropertyModifications(Object targetObject)
        {
            PrefabRecords.Record(targetObject);
            PrefabInstances.Record(PrefabLinks.Of(targetObject)?.Instance);
        }
    }
}
