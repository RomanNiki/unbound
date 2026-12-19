using System;
using System.Collections.Generic;
using System.Text.Json;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>Marker for an asset's shared backing state container so reload wrappers alias the
    /// same state and <see cref="AssetDatabaseRuntime.SwapContent"/> /
    /// <see cref="AssetDatabaseRuntime.RemapReferences"/> operate on its fields in place.</summary>
    internal interface ISharedAssetState { }

    /// <summary>The objects of one loaded file (scene, prefab or asset), by file id. References inside
    /// the file resolve here, others go to the asset database.</summary>
    internal sealed class LoadedFile : IReferenceResolver
    {
        internal string Path;
        internal string Guid;
        internal readonly Dictionary<long, Object> Objects = new Dictionary<long, Object>();
        /// <summary>Fallback lookup `(prefabInstanceFileId, sourceObjectFileId) -> Object` for
        /// flattened prefab objects whose assigned `doc.FileId` differs from
        /// `(source ^ prefab) &amp; long.MaxValue` (stripped scene documents or collision-remapped IDs),
        /// so `LightingDataAsset` bindings still resolve them.</summary>
        internal Dictionary<(long Prefab, long Source), Object> PrefabSourceObjects;
        /// <summary>File IDs and runtime types of individual ScriptableObjects unloaded from this
        /// shared file via Resources.UnloadAsset, reloaded on demand without disturbing live siblings.</summary>
        internal Dictionary<long, Type> UnloadedObjects;
        /// <summary>File IDs of domain-assembly sub-assets evicted across a domain reload while
        /// keeping this file's pure-engine main object and pure-engine siblings resident. Stores
        /// only numeric file IDs (never old-domain types or instances); reloaded lazily on demand
        /// if a caller later requests one of these sub-assets or loads all assets at path.</summary>
        internal HashSet<long> DomainEvictedSubAssets;
        /// <summary>File ID of <see cref="MainObject"/>, kept when a shared-file main ScriptableObject
        /// is unloaded individually so later loads restore <see cref="MainObject"/>.</summary>
        internal long MainFileId;
        /// <summary>Objects of the source file that are no part of what it imports to (a Visual
        /// Effect Graph's resource and models): references find them, asset listings do not.</summary>
        internal HashSet<Object> SourceObjects;
        /// <summary>A managed plug-in the game domain did not load: which scripts it has is not known.</summary>
        internal bool ScriptsUnknown;
        internal readonly List<GameObject> Roots = new List<GameObject>();
        // Scene hierarchy queries use the serialized root list; activation orders the scripts itself
        // (SceneLoader.ActivateRoots).
        internal IReadOnlyList<GameObject> SceneRoots;
        internal Object MainObject;
        /// <summary>A ScriptedImporter's objects: their file ids are derived (ScriptedImports.Import),
        /// no document of the file holds them; a reference no object answers to is empty.</summary>
        internal bool UnknownFileIds;
        /// <summary>True when only standalone sub-assets (<c>Mesh</c>, <c>Material</c>, or
        /// self-contained <c>AnimationClip</c>) of an imported model were loaded selectively;
        /// accessing the model's hierarchy (<c>GameObject</c>/components, <c>Avatar</c>,
        /// <c>LoadMain</c>, <c>LoadAll</c>) upgrades this file in place while preserving existing
        /// sub-asset identities.</summary>
        internal bool HasDeferredModelHierarchy;
        /// <summary>Lightweight root <c>GameObject</c> stub for a standalone-player <c>.prefab</c>
        /// whose full hierarchy is deferred until first instantiation or component/hierarchy
        /// inspection (<see cref="GameObject.EnsurePrefabHydrated"/>).</summary>
        internal GameObject DeferredPrefabRoot;
        /// <summary>What the import's postprocessors changed, for the native expansion (a model or
        /// prefab whose import they change: UnityEditor.HierarchyPostprocessing).</summary>
        internal string PostprocessAnswer;

        public Object Resolve(ObjectRef reference, Type expected)
        {
            if (reference.IsNull) return null;
            if (reference.IsLocal || string.Equals(reference.Guid, Guid, StringComparison.OrdinalIgnoreCase))
            {
                if (!Objects.TryGetValue(reference.FileId, out var local))
                {
                    if (DeferredPrefabRoot != null)
                    {
                        DeferredPrefabRoot.EnsurePrefabHydrated();
                        if (Objects.TryGetValue(reference.FileId, out local))
                        {
                            if (local is { m_Destroyed: true }) MissingScripts.Reached(local);
                            return local;
                        }
                    }
                    if (HasDeferredModelHierarchy)
                        return AssetDatabaseRuntime.ResolveDeferredModelObject(this, reference.FileId, expected);
                    if (UnloadedObjects != null && UnloadedObjects.ContainsKey(reference.FileId))
                        return AssetDatabaseRuntime.ReloadUnloadedObject(this, reference.FileId);
                    if (DomainEvictedSubAssets != null && DomainEvictedSubAssets.Contains(reference.FileId))
                    {
                        AssetDatabaseRuntime.ReloadDomainEvictedSubAssets(this);
                        if (Objects.TryGetValue(reference.FileId, out local))
                        {
                            if (local is { m_Destroyed: true }) MissingScripts.Reached(local);
                            return local;
                        }
                    }
                    if (Guid != null && Guid.StartsWith("bundle:", StringComparison.Ordinal))
                    {
                        local = BundleFiles.Load(Guid, reference.FileId);
                        if (local != null) Objects[reference.FileId] = local;
                        return local;
                    }
                    return null;
                }
                // Reached through its own file's reference, a missing script's object counts as
                // loaded: a later load by itself does not say so (tests/projects/missingscripts
                // 08.linked). Such objects are placeholders that compare equal to null.
                if (local is { m_Destroyed: true }) MissingScripts.Reached(local);
                return local;
            }
            return AssetDatabaseRuntime.Load(reference.Guid, reference.FileId, expected);
        }
    }

    /// <summary>Engine classes by Unity class id, for the objects serialized data names.</summary>
    internal static partial class EngineTypes
    {
        static readonly Dictionary<int, Type> s_ByClassId = new Dictionary<int, Type>();
        static readonly HashSet<int> s_Warned = new HashSet<int>();

        internal const int GameObjectId = 1;
        internal const int TransformId = 4;
        internal const int RectTransformId = 224;
        internal const int MonoBehaviourId = 114;
        internal const int PrefabInstanceId = 1001;

        internal static void Register(int classId, Type type) => s_ByClassId[classId] = type;

        internal static void RegisterClassIdOf(Type type, int classId) => s_ClassIdOf[type] = classId;

        static void RegisterPair(int classId, Type type)
        {
            s_ByClassId[classId] = type;
            s_ClassIdOf.TryAdd(type, classId);
        }

        static partial void RegisterCoreAssemblyTypes(ref bool handled);

        internal static void RegisterAssembly(System.Reflection.Assembly assembly)
        {
            if (assembly == null) return;
            foreach (var type in assembly.GetTypes())
            {
                foreach (ClassIdAttribute attribute in type.GetCustomAttributes(typeof(ClassIdAttribute), false))
                {
                    s_ByClassId[attribute.Id] = type;
                    s_ClassIdOf.TryAdd(type, attribute.Id);
                }
            }
        }

        /// <summary>The class ids that have an engine class.</summary>
        internal static IEnumerable<int> RegisteredIds => s_ByClassId.Keys;

        /// <param name="warn">Warn once per class when it has no engine class (the loader warns
        /// through <see cref="ClassCoverage.Note"/> instead, naming the file).</param>
        internal static Type ForClassId(int classId, string typeName, bool warn = true)
        {
            if (s_ByClassId.TryGetValue(classId, out var type)) return type;
            if (!warn) return null;
            lock (s_Warned)
            {
                if (s_Warned.Add(classId))
                    Debug.LogWarning($"Unbound: {typeName} (class {classId}) is not supported yet; such objects are skipped.");
            }
            return null;
        }

        /// <summary>The Editor's MonoScript class: its engine class here derives from TextAsset
        /// without one of its own (MonoScript documents are not read as objects).</summary>
        internal const int MonoScriptId = 115;

        /// <summary>The engine class a managed type stands for, which an object's class must equal
        /// for a lookup by type and class (Resources.GetBuiltinResource): the type's own class id,
        /// MonoBehaviour (114) for MonoBehaviour and ScriptableObject and their script classes,
        /// MonoScript (115); -1 for a type without one (Object, abstract bases without a class).</summary>
        internal static int EngineClassIdOf(Type type)
        {
            if (typeof(MonoBehaviour).IsAssignableFrom(type) || typeof(ScriptableObject).IsAssignableFrom(type)) return MonoBehaviourId;
            return s_ClassIdOf.TryGetValue(type, out var id) ? id : -1;
        }

        /// <summary>Engine type → its class id (the first of several, as SpriteAtlas's).</summary>
        static readonly Dictionary<Type, int> s_ClassIdOf = new Dictionary<Type, int>();

        static EngineTypes()
        {
            Register(TransformId, typeof(Transform));
            Register(RectTransformId, typeof(RectTransform));
            s_ClassIdOf[typeof(GameObject)] = GameObjectId;
            s_ClassIdOf[typeof(Transform)] = TransformId;
            s_ClassIdOf[typeof(RectTransform)] = RectTransformId;
            bool handled = false;
            RegisterCoreAssemblyTypes(ref handled);
            if (!handled)
                RegisterAssembly(typeof(Object).Assembly);
        }
    }

    /// <summary>Marks an engine class with the Unity class id its serialized documents carry.</summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
    internal sealed class ClassIdAttribute : Attribute
    {
        internal readonly int Id;
        internal ClassIdAttribute(int id) { Id = id; }
    }

    /// <summary>Builds objects from the documents of a scene, prefab or asset file.</summary>
    internal static class ObjectGraphBuilder
    {
        internal enum Kind
        {
            Scene,
            PrefabAsset,
            Asset,
            /// <summary>A serialized file of an AssetBundle: its GameObjects are prefab assets, its
            /// scripts its MonoScripts, its shaders the project's of their names.</summary>
            Bundle,
        }

        /// <param name="created">Called once every object exists, before any data is read: assets
        /// referencing each other in a cycle resolve to these objects, filled in afterwards.</param>
        internal static LoadedFile Build(
            List<YDocument> documents,
            string path,
            string guid,
            Kind kind,
            SceneData scene,
            Action<LoadedFile> created = null,
            bool deferScriptableCallbacks = false,
            LoadedFile targetFile = null,
            Dictionary<long, Object> existingObjects = null)
        {
            var file = targetFile ?? new LoadedFile { Path = path, Guid = guid };
            file.Path = path;
            file.Guid = guid;
            int docCount = documents.Count;
            if (file.Objects.Count == 0 && docCount > 4) file.Objects.EnsureCapacity(docCount);
            var gameObjects = new Dictionary<long, (GameObject Go, YDocument Doc)>(docCount > 16 ? docCount / 4 : 0);
            var components = new List<(Component Component, YDocument Doc)>(docCount > 16 ? docCount / 2 : 0);
            var assets = new List<(Object Asset, YDocument Doc)>();
            bool isAsset = kind != Kind.Scene;
            YDocument sceneRoots = null;
            var deleted = new Dictionary<long, Type>();
            Dictionary<long, List<long>> orderedComponents = null;
            // A built bundle keeps no prefab instances; nor do the scenes Play mode loads, whose
            // objects are plain objects (measured: tests/projects/editorcallbacks).
            var instances = kind == Kind.Bundle || kind == Kind.Scene && Application.IsPlayingRuntime ? null : PrefabLinks.Instances(documents, isAsset);

            // Play mode copies a scene's prefab instances (runtime ids, made after the file's own
            // objects); the lists below keep document order whatever the order objects are made in.
            HashSet<YDocument> copies = null;
            var creation = kind == Kind.Scene && Application.IsPlayingRuntime && Compat.SceneFileInstanceIdsMeasured
                ? CreationOrder(documents, out copies) : documents;
            using (isAsset || Compat.SceneFileInstanceIdsMeasured ? ObjectRegistry.AsAssets() : default)
            {
                // GameObjects first: components attach to them.
                foreach (var doc in creation)
                {
                    if (doc.Stripped || doc.ClassId != EngineTypes.GameObjectId) continue;
                    var body = doc.Body;
                    using var ids = copies != null && copies.Contains(doc) ? ObjectRegistry.AsRuntime() : (ObjectRegistry.AssetIdScope?)null;
                    GameObject go;
                    if (existingObjects != null && existingObjects.TryGetValue(doc.FileId, out var existingObj) && existingObj is GameObject existingGo)
                    {
                        go = HydrateExistingGameObject(existingGo, body, kind, scene, instances);
                    }
                    else
                    {
                        go = ReadGameObject(body, kind, scene, instances);
                    }
                    gameObjects[doc.FileId] = (go, doc);
                    file.Objects[doc.FileId] = go;
                }

                HashSet<long> dropped = null;
                if (Compat.ComponentFactoryEligibilityMeasured)
                    (dropped, orderedComponents) = ResolveAddedComponentConflicts(documents, gameObjects, guid, kind);

                foreach (var doc in creation)
                {
                    if (doc.Stripped || doc.ClassId == EngineTypes.GameObjectId) continue;
                    ClassCoverage.Note(doc, path);
                    if (doc.ClassId == EngineTypes.PrefabInstanceId) continue;
                    if (doc.ClassId == 1660057539) { sceneRoots = doc; continue; } // SceneRoots
                    if (SceneSettings.IsSettingsClass(doc.ClassId)) continue;
                    // A bundle's own objects: its AssetBundle object, the scripts and preload data.
                    if (doc.ClassId == 142 || doc.ClassId == 115 || doc.ClassId == 150) continue;
                    var body = doc.Body;
                    if (doc.ClassId == 48 && kind == Kind.Bundle)
                    {
                        // A built shader: the project's (or Unity's) shader of its name.
                        var shader = Shader.Find(body.Str("m_Name"));
                        if (shader == null) Debug.LogWarning($"Unbound: the AssetBundle shader '{body.Str("m_Name")}' is not one Unbound has the source of; its materials draw with the error shader.");
                        file.Objects[doc.FileId] = shader != null ? shader : Shader.Find("Hidden/InternalErrorShader");
                        continue;
                    }
                    if (doc.ClassId == 1120 && kind == Kind.Asset && !string.IsNullOrEmpty(guid))
                    {
                        var lda = EditorHooks.Current.GetLightingDataAsset(new ObjectRef(doc.FileId, guid, 2));
                        if (lda != null)
                        {
                            file.Objects[doc.FileId] = lda;
                            assets.Add((lda, doc));
                        }
                        continue;
                    }
                    var header = ReadComponentHeader(body, instances);
                    var owner = header.Owner;
                    if (!owner.IsNull)
                    {
                        if (!gameObjects.TryGetValue(owner.FileId, out var entry)) continue;
                        if (dropped != null && dropped.Contains(doc.FileId))
                        {
                            if (header.Link?.Instance != null && header.Link.SourceFileId != 0)
                                (header.Link.Instance.ConflictDroppedSources ??= new HashSet<(GameObject, long)>())
                                    .Add((entry.Go, header.Link.SourceFileId));
                            continue;
                        }
                        var type = ComponentTypeOf(doc, guid, kind);
                        if (type == null)
                        {
                            if (doc.ClassId == EngineTypes.MonoBehaviourId)
                                entry.Go.m_MissingScriptCount++;
                            continue;
                        }
                        if (kind == Kind.Scene && Application.IsPlayingRuntime && DisabledModules.Contains(type))
                        {
                            deleted[doc.FileId] = type;
                            continue;
                        }
                        Component c;
                        try
                        {
                            using var ids = copies != null && copies.Contains(doc) ? ObjectRegistry.AsRuntime() : (ObjectRegistry.AssetIdScope?)null;
                            c = ComponentFactory.Create(type, entry.Go, deserializing: true);
                        }
                        catch (Exception e)
                        {
                            Debug.LogException(e);
                            continue;
                        }
                        c.IsPersistentAsset = isAsset;
                        if (header.Link != null) PrefabLinks.Set(c, header.Link);
                        if (c is Transform t) entry.Go.m_Transform = t;
                        file.Objects[doc.FileId] = c;
                        if (kind == Kind.Scene)
                        {
                            long prefabId = body.Ref("m_PrefabInstance").FileId;
                            if (prefabId != 0)
                            {
                                long sourceId = body.Ref("m_CorrespondingSourceObject").FileId;
                                if (sourceId != 0 && doc.FileId != ((sourceId ^ prefabId) & long.MaxValue))
                                    (file.PrefabSourceObjects ??= new Dictionary<(long, long), Object>())[(prefabId, sourceId)] = c;
                            }
                        }
                        components.Add((c, doc));
                        continue;
                    }
                    if (existingObjects != null && existingObjects.TryGetValue(doc.FileId, out var existingAsset) && existingAsset is not null)
                    {
                        file.Objects[doc.FileId] = existingAsset;
                        continue;
                    }
                    Object asset;
                    using (copies != null && copies.Contains(doc) ? ObjectRegistry.AsRuntime() : (ObjectRegistry.AssetIdScope?)null)
                        asset = CreateAsset(doc, guid, kind);
                    if ((object)asset == null) continue;
                    asset.IsPersistentAsset = isAsset;
                    file.Objects[doc.FileId] = asset;
                    assets.Add((asset, doc));
                }
            }
            if (!ReferenceEquals(creation, documents)) RestoreDocumentOrder(documents, gameObjects, components, assets);

            // Components of disabled modules, reported in the order each GameObject lists them.
            if (deleted.Count != 0)
            {
                foreach (var (_, doc) in gameObjects.Values)
                    foreach (var reference in ComponentReferences(doc.Body))
                        if (deleted.Remove(reference.FileId, out var type)) LogDeleted(type);
                foreach (var type in deleted.Values) LogDeleted(type);
            }

            // Component order as each GameObject lists it, the Transform first.
            var componentsByOwner = new Dictionary<GameObject, List<Component>>(
                gameObjects.Count, ReferenceEqualityComparer.Instance);
            foreach (var (c, _) in components)
            {
                var ownerGo = c.m_GameObject;
                if (ownerGo == null) continue;
                if (!componentsByOwner.TryGetValue(ownerGo, out var owned))
                    componentsByOwner[ownerGo] = owned = new List<Component>(4);
                owned.Add(c);
            }
            foreach (var (ownerId, (go, doc)) in gameObjects)
            {
                if (orderedComponents != null && orderedComponents.TryGetValue(ownerId, out var resolvedOrder))
                {
                    foreach (var cid in resolvedOrder)
                        if (file.Objects.TryGetValue(cid, out var o) && o is Component c && c.m_GameObject == go)
                            go.m_Components.Add(c);
                }
                else
                {
                    foreach (var reference in ComponentReferences(doc.Body))
                    {
                        if (file.Objects.TryGetValue(reference.FileId, out var o) && o is Component c && c.m_GameObject == go)
                            go.m_Components.Add(c);
                    }
                }
                // Components the list does not name (added by prefab overrides) keep document order.
                if (componentsByOwner.TryGetValue(go, out var owned)
                    && !(owned.Count == 1 && go.m_Components.Count == 1 && ReferenceEquals(go.m_Components[0], owned[0])))
                {
                    for (int i = 0; i < owned.Count; i++)
                    {
                        var c = owned[i];
                        if (!IdentityLists.Contains(go.m_Components, c))
                            go.m_Components.Add(c);
                    }
                }
                if (go.m_Transform == null)
                {
                    go.AddTransform(typeof(Transform));
                }
                else if (go.m_Components.Count == 0 || !ReferenceEquals(go.m_Components[0], go.m_Transform))
                {
                    go.m_Components.Remove(go.m_Transform);
                    go.m_Components.Insert(0, go.m_Transform);
                }
            }

            foreach (var (go, _) in gameObjects.Values) FlareLayer.RepairCamera(go, path, isAsset);

            BuildHierarchy(file, components, gameObjects, sceneRoots);
            if (created != null)
            {
                SetMainObject(file, kind, assets);
                created(file);
            }

            // Data.
            YamlReader reader = null;
            foreach (var (go, doc) in gameObjects.Values)
                go.m_Icon = file.Resolve(doc.Body.Ref("m_Icon"), typeof(Texture2D)) as Texture2D;
            foreach (var (c, doc) in components)
            {
                try
                {
                    if (c is MonoBehaviour) reader ??= new YamlReader(file);
                    ReadComponent(c, doc.Body, file, reader);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound: reading {doc.TypeName} of '{c.m_GameObject?.m_Name}' in {path}: {e}");
                }
            }
            foreach (var (asset, doc) in AssetsInReadOrder(assets))
            {
                try
                {
                    if (asset is ScriptableObject) reader ??= new YamlReader(file);
                    ReadAsset(asset, doc, file, reader);
                }
                catch (Exception e)
                {
                    if (asset is Sprite)
                    {
                        Debug.LogError($"Unbound: cannot load Sprite '{asset.m_Name}' (class 213, fileID {doc.FileId}) in {path}: {e.Message}");
                        file.Objects.Remove(doc.FileId);
                        Object.DestroyImmediate(asset, true);
                    }
                    else Debug.LogWarning($"Unbound: reading {doc.TypeName} {doc.FileId} in {path}: {e}");
                }
            }
            assets.RemoveAll(entry => entry.Asset is Sprite && entry.Asset == null);
            // A model imported with Optimize Game Objects: its hierarchy as the importer leaves it
            // (the objects it removes are not part of the file).
            bool optimized = false;
            using (PrefabRecordTiming.QuietScope.Begin())
            {
                foreach (var (c, _) in components)
                    if (c is Animator animator && animator.m_OptimizeOnLoad != null)
                    {
                        var exposed = animator.m_OptimizeOnLoad;
                        animator.m_OptimizeOnLoad = null;
                        HierarchyOptimizer.Optimize(animator.m_GameObject, exposed, imported: true);
                        optimized = true;
                    }
                if (optimized)
                {
                    var removed = new List<long>();
                    foreach (var (id, o) in file.Objects)
                        if (o == null) removed.Add(id);
                    foreach (var id in removed) file.Objects.Remove(id);
                    components.RemoveAll(entry => entry.Component == null);
                    foreach (var (go, _) in gameObjects.Values)
                        if (go != null && !go.m_Destroyed) go.m_Transform.InitializePoseSnapshot();
                }
                foreach (var (go, _) in gameObjects.Values)
                    if (go != null && go.m_Transform.m_Parent != null) go.m_Transform.InitializePoseSnapshot();
                foreach (var (go, _) in gameObjects.Values)
                    if (go != null && go.m_Transform.m_Parent == null) go.m_Transform.MarkChanged(layoutChanged: true, deferDirty: false);
            }

            // Attachment precedes serialized fields and may precede the Transform itself.
            // Snapshot only after every local pose and parent is final, including the
            // flattened prefab overrides. An inactive body must not capture later caller edits.
            foreach (var (c, _) in components)
                if (c is Rigidbody rb) rb.CaptureInactivePose();

            SetMainObject(file, kind, assets);
            if (!deferScriptableCallbacks)
            {
                void Created()
                {
                    foreach (var (asset, _) in assets)
                        if (asset is ScriptableObject so && !so.m_Destroyed) so.RunCreationCallbacks();
                }
                // An asset's own load: what its Awake and OnEnable mark dirty in it is no change.
                if (isAsset) EditorHooks.Current.RunAssetLoadCallbacks(file.Objects.Values, Created);
                else Created();
            }
            return file;
        }

        internal static GameObject ReadGameObject(YNode body, Kind kind, SceneData scene, Dictionary<long, PrefabInstanceData> instances)
        {
            var go = new GameObject(body.Str("m_Name"), bare: true);
            return HydrateExistingGameObject(go, body, kind, scene, instances);
        }

        internal static GameObject HydrateExistingGameObject(GameObject go, YNode body, Kind kind, SceneData scene, Dictionary<long, PrefabInstanceData> instances)
        {
            go.m_Name = body.Str("m_Name");
            go.m_IsActive = body.Bool("m_IsActive", true);
            go.m_Layer = body.Int("m_Layer");
            go.m_IsPrefabAsset = kind == Kind.PrefabAsset || kind == Kind.Bundle;
            go.IsPersistentAsset = kind != Kind.Scene;
            go.AssignSerializedTag(body.Str("m_TagString", "Untagged"));
            go.m_StaticEditorFlags = (uint)body.Long("m_StaticEditorFlags");
            go.m_NavMeshLayer = (uint)body.Long("m_NavMeshLayer");
            if (scene != null) go.m_Scene = scene.Handle;
            if (instances != null) PrefabLinks.Link(go, body, instances);
            return go;
        }

        /// <summary>Deterministic order of a scene's prefab instances when making Play-mode copies:
        /// PrefabInstance fileID ascending, then traversal order. Order among a scene's prefab
        /// instances is unmeasured (activationcontrols scene.load has one source prefab whose two
        /// instances wake in the other order; editorcallbacks Main's prefabs are confounded with
        /// dependency order).</summary>
        static int ComparePrefabInstance(long instanceA, int orderA, long instanceB, int orderB)
        {
            int c = instanceA.CompareTo(instanceB);
            return c != 0 ? c : orderA.CompareTo(orderB);
        }

        static List<YDocument> SortByFileId(List<YDocument> documents, HashSet<YDocument> exclude)
        {
            var items = new List<(long FileId, int Index, YDocument Doc)>(documents.Count);
            bool sorted = true;
            long previous = long.MinValue;
            for (int i = 0; i < documents.Count; i++)
            {
                var doc = documents[i];
                if (exclude != null && exclude.Contains(doc)) continue;
                if (doc.FileId < previous) sorted = false;
                previous = doc.FileId;
                items.Add((doc.FileId, i, doc));
            }
            if (exclude == null && sorted) return documents;
            if (!sorted)
                items.Sort((a, b) => { int c = a.FileId.CompareTo(b.FileId); return c != 0 ? c : a.Index.CompareTo(b.Index); });
            var result = new List<YDocument>(documents.Count);
            foreach (var item in items) result.Add(item.Doc);
            return result;
        }

        // The attachment header is shared with field coverage, including prefab links.
        /// <summary>The documents in the order a Play-mode scene load makes their objects: the file's
        /// own first, in ascending fileID order, then its prefab instances' objects (<paramref name="copies"/>,
        /// made with runtime ids) instance by instance, each in hierarchy pre-order: a GameObject,
        /// its components in their order, then its children (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/activationcontrols scene K and J, ids.txt; editorcallbacks' nested
        /// instance). Build makes every GameObject before any component, so the ids keep that order
        /// among GameObjects and among components, not between them as the Editor's do. Cross-prefab
        /// and same-prefab instance ordering uses <see cref="ComparePrefabInstance"/> (unmeasured/
        /// inferred; activationcontrols scene.load, editorcallbacks Main).</summary>
        static List<YDocument> CreationOrder(List<YDocument> documents, out HashSet<YDocument> copies)
        {
            copies = null;
            var sources = new Dictionary<long, string>();
            foreach (var doc in documents)
                if (!doc.Stripped && doc.ClassId == EngineTypes.PrefabInstanceId)
                    sources[doc.FileId] = doc.Body.Ref("m_SourcePrefab").Guid ?? "";
            if (sources.Count == 0) return SortByFileId(documents, null);

            var byId = new Dictionary<long, YDocument>();
            var instanceOf = new Dictionary<YDocument, long>(ReferenceEqualityComparer.Instance);
            foreach (var doc in documents)
            {
                if (doc.Stripped) continue;
                byId[doc.FileId] = doc;
                long instance = doc.Body.Ref("m_PrefabInstance").FileId;
                if (instance != 0 && sources.ContainsKey(instance)) instanceOf[doc] = instance;
            }
            if (instanceOf.Count == 0) return SortByFileId(documents, null);

            long InstanceOf(long fileId) => byId.TryGetValue(fileId, out var d) && instanceOf.TryGetValue(d, out long i) ? i : 0;
            YDocument TransformOf(YDocument go)
            {
                foreach (var reference in ComponentReferences(go.Body))
                    if (byId.TryGetValue(reference.FileId, out var c) && (c.ClassId == 4 || c.ClassId == 224)) return c;
                return null;
            }

            // Each instance's root GameObjects: a parent outside the instance (or none).
            var roots = new List<(long Instance, int Index, YDocument Go)>();
            for (int i = 0; i < documents.Count; i++)
            {
                var doc = documents[i];
                if (doc.Stripped || doc.ClassId != EngineTypes.GameObjectId || !instanceOf.TryGetValue(doc, out long instance)) continue;
                var transform = TransformOf(doc);
                long father = transform == null ? 0 : ParentOf(transform.Body).FileId;
                long fatherGo = father != 0 && byId.TryGetValue(father, out var f) ? OwnerOf(f.Body).FileId : 0;
                if (InstanceOf(fatherGo) != instance) roots.Add((instance, i, doc));
            }
            roots.Sort((a, b) => ComparePrefabInstance(a.Instance, a.Index, b.Instance, b.Index));

            var copied = new HashSet<YDocument>(ReferenceEqualityComparer.Instance);
            var made = new List<YDocument>(instanceOf.Count);
            void Visit(YDocument go, long instance)
            {
                if (!copied.Add(go)) return;
                made.Add(go);
                foreach (var reference in ComponentReferences(go.Body))
                    if (byId.TryGetValue(reference.FileId, out var c) && instanceOf.TryGetValue(c, out long i) && i == instance && copied.Add(c))
                        made.Add(c);
                var transform = TransformOf(go);
                if (transform == null) return;
                foreach (var child in ChildReferences(transform.Body))
                    if (byId.TryGetValue(child.FileId, out var ct) && byId.TryGetValue(OwnerOf(ct.Body).FileId, out var childGo)
                        && instanceOf.TryGetValue(childGo, out long i) && i == instance)
                        Visit(childGo, instance);
            }
            foreach (var root in roots) Visit(root.Go, root.Instance);
            // An instance's objects the walk did not reach keep document order after it.
            foreach (var doc in documents)
                if (instanceOf.ContainsKey(doc) && copied.Add(doc)) made.Add(doc);

            var order = SortByFileId(documents, copied);
            order.AddRange(made);
            copies = copied;
            return order;
        }

        /// <summary>Puts the GameObjects, components and embedded assets made in
        /// <see cref="CreationOrder"/> back in document order, which everything after their creation
        /// reads them in.</summary>
        static void RestoreDocumentOrder(List<YDocument> documents, Dictionary<long, (GameObject Go, YDocument Doc)> gameObjects,
            List<(Component Component, YDocument Doc)> components, List<(Object Asset, YDocument Doc)> assets)
        {
            var index = new Dictionary<YDocument, int>(documents.Count, ReferenceEqualityComparer.Instance);
            for (int i = 0; i < documents.Count; i++) index[documents[i]] = i;
            components.Sort((a, b) => index[a.Doc].CompareTo(index[b.Doc]));
            assets.Sort((a, b) => index[a.Doc].CompareTo(index[b.Doc]));
            var entries = new List<KeyValuePair<long, (GameObject Go, YDocument Doc)>>(gameObjects);
            entries.Sort((a, b) => index[a.Value.Doc].CompareTo(index[b.Value.Doc]));
            gameObjects.Clear();
            foreach (var entry in entries) gameObjects.Add(entry.Key, entry.Value);
        }

        internal static (ObjectRef Owner, PrefabLink Link) ReadComponentHeader(YNode body, Dictionary<long, PrefabInstanceData> instances)
        {
            var owner = OwnerOf(body);
            return (owner, owner.IsNull || instances == null ? null : PrefabLinks.ReadLink(body, instances));
        }

        internal static IEnumerable<YNode> RootRefs(YNode body) => body.Get("m_Roots")?.Seq() ?? Array.Empty<YNode>();
        internal static int RootOrder(YNode body) => body.Int("m_RootOrder");
        internal static void ReadBehaviour(Behaviour component, YNode body) => component.m_Enabled = body.Bool("m_Enabled", true);
        internal static void ReadName(Object target, YNode body) => target.m_Name = body.Str("m_Name");

        /// <summary>An asset file's object keeps the flags the file gives it (a controller's or a
        /// timeline's objects are hidden in the hierarchy, Unity 6000.0.71f1,
        /// tests/projects/animatorapi read.dump.*).</summary>
        static void ReadHideFlags(Object target, YNode body)
        {
            int flags = body.Int("m_ObjectHideFlags");
            if (flags != 0) target.SetHideFlagsQuietly((HideFlags)flags);
        }
        internal static IEnumerable<ObjectRef> ComponentReferences(YNode body)
        {
            foreach (var item in ComponentOrder(body)) yield return item.Ref("component");
        }
        internal static IEnumerable<ObjectRef> ChildReferences(YNode body)
        {
            foreach (var item in ChildrenOf(body)) yield return item.AsRef();
        }
        internal static IEnumerable<ObjectRef> RootReferences(YNode body)
        {
            foreach (var item in RootRefs(body)) yield return item.AsRef();
        }
        internal static ObjectRef OwnerOf(YNode body) => body.Ref("m_GameObject");
        internal static ObjectRef ParentOf(YNode body) => body.Ref("m_Father");
        internal static IEnumerable<YNode> ChildrenOf(YNode body) => body.Get("m_Children")?.Seq() ?? Array.Empty<YNode>();
        internal static IEnumerable<YNode> ComponentOrder(YNode body) => body.Get("m_Component")?.Seq() ?? Array.Empty<YNode>();

        /// <summary>Read a Sprite after the local texture documents it can reference.</summary>
        static IEnumerable<(Object Asset, YDocument Doc)> AssetsInReadOrder(List<(Object Asset, YDocument Doc)> assets)
        {
            // A Sprite's local texture may occur later in the document stream. Fill textures
            // before Sprites, keeping the original list intact for main-object selection.
            foreach (var entry in assets) if (!(entry.Asset is Sprite)) yield return entry;
            foreach (var entry in assets) if (entry.Asset is Sprite) yield return entry;
        }

        /// <summary>The main object: a prefab's root GameObject; an asset file's first object.</summary>
        static void SetMainObject(LoadedFile file, Kind kind, List<(Object Asset, YDocument Doc)> assets)
        {
            if (kind == Kind.PrefabAsset) file.MainObject = file.Roots.Count > 0 ? file.Roots[0] : null;
            else if (kind == Kind.Asset) file.MainObject = assets.Count > 0 ? assets[0].Asset : null;
        }

        /// <summary>The class a MonoBehaviour's `m_Script` names: a project script by GUID, or an
        /// AssetBundle's MonoScript by its class.</summary>
        internal static Type ScriptOf(ObjectRef script, string fileGuid, Dictionary<(string File, long Id), Type> scripts = null) =>
            BundleFiles.IsBundleScript(script, fileGuid) ? BundleFiles.Script(script, fileGuid, scripts) : GameDomain.ResolveScript(script.Guid, script.FileId);

        static void LogDeleted(Type type) =>
            Debug.Log($"{type.Name} component deleted: Component belongs to a disabled built-in package.");

        static Type ResolveComponentType(int classId, string typeName, ObjectRef script, string fileGuid)
        {
            if (classId == EngineTypes.MonoBehaviourId)
            {
                var type = ScriptOf(script, fileGuid);
                return type != null && typeof(Component).IsAssignableFrom(type) ? type : null;
            }
            var engine = EngineTypes.ForClassId(classId, typeName, warn: false);
            return engine != null && typeof(Component).IsAssignableFrom(engine) ? engine : null;
        }

        static Type ResolveComponentType(YDocument doc, string fileGuid) =>
            ResolveComponentType(doc.ClassId, doc.TypeName, doc.ClassId == EngineTypes.MonoBehaviourId ? doc.Body.Ref("m_Script") : default, fileGuid);

        readonly struct AddedLayerEntry
        {
            internal readonly long FileId;
            internal readonly int InsertIndex;
            internal readonly bool Removed;
            internal readonly int ClassId;
            internal readonly string TypeName;
            internal readonly ObjectRef Script;

            internal AddedLayerEntry(long fileId, int insertIndex)
            {
                FileId = fileId;
                InsertIndex = insertIndex;
                Removed = false;
                ClassId = 0;
                TypeName = null;
                Script = default;
            }

            internal AddedLayerEntry(int classId, string typeName, ObjectRef script)
            {
                FileId = 0;
                InsertIndex = -1;
                Removed = true;
                ClassId = classId;
                TypeName = typeName;
                Script = script;
            }
        }

        /// <summary>When a PrefabInstance adds components via <c>m_AddedComponents</c> onto a
        /// prefab GameObject, Unity 6000.0.71f1 drops conflicting unique or
        /// <c>[DisallowMultipleComponent]</c> components from lower layers before inserting the
        /// added component at <c>insertIndex</c>, keeps the first conflicting entry within the
        /// same <c>m_AddedComponents</c> layer, and preserves replaced-component drops when an
        /// outer instance removes an inner variant's replacing component — all without logging
        /// (tests/projects/prefabdupcomp).</summary>
        static (HashSet<long> Dropped, Dictionary<long, List<long>> OrderedComponents) ResolveAddedComponentConflicts(
            List<YDocument> documents,
            Dictionary<long, (GameObject Go, YDocument Doc)> gameObjects,
            string fileGuid,
            Kind kind)
        {
            Dictionary<long, YDocument> targets = null;
            foreach (var (id, entry) in gameObjects)
            {
                var layersNode = entry.Doc.Body.Get(PrefabLinks.AddedComponentLayers);
                if (layersNode?.Items is { Length: > 0 })
                    (targets ??= new Dictionary<long, YDocument>())[id] = entry.Doc;
            }
            if (targets == null) return (null, null);

            bool checkDisabled = kind == Kind.Scene && Application.IsPlayingRuntime;
            var typesByOwner = new Dictionary<long, Dictionary<long, Type>>();
            var docsByOwner = new Dictionary<long, List<long>>();
            foreach (var doc in documents)
            {
                if (doc.Stripped || doc.ClassId == EngineTypes.GameObjectId || doc.ClassId == EngineTypes.PrefabInstanceId) continue;
                if (doc.ClassId == 1660057539 || SceneSettings.IsSettingsClass(doc.ClassId)) continue;
                if (doc.ClassId == 142 || doc.ClassId == 115 || doc.ClassId == 150) continue;
                if (doc.ClassId == 48 && kind == Kind.Bundle) continue;
                var owner = OwnerOf(doc.Body);
                if (owner.IsNull || !targets.ContainsKey(owner.FileId)) continue;
                var type = ResolveComponentType(doc, fileGuid);
                if (type == null || (checkDisabled && DisabledModules.Contains(type))) continue;
                if (!typesByOwner.TryGetValue(owner.FileId, out var map))
                    typesByOwner[owner.FileId] = map = new Dictionary<long, Type>();
                map[doc.FileId] = type;
                if (!docsByOwner.TryGetValue(owner.FileId, out var list))
                    docsByOwner[owner.FileId] = list = new List<long>();
                list.Add(doc.FileId);
            }

            HashSet<long> dropped = null;
            Dictionary<long, List<long>> orderedComponents = null;
            foreach (var (ownerId, goDoc) in targets)
            {
                typesByOwner.TryGetValue(ownerId, out var typeMap);
                var rawLayers = goDoc.Body.Get(PrefabLinks.AddedComponentLayers)?.Seq();
                if (rawLayers == null) continue;

                var layers = new List<List<AddedLayerEntry>>();
                var inAnyLayer = new HashSet<long>();
                foreach (var layerNode in rawLayers)
                {
                    var layer = new List<AddedLayerEntry>();
                    foreach (var item in layerNode.Seq())
                    {
                        if (item.Int("removed") != 0)
                        {
                            int classId = item.Int("classId");
                            string typeName = item.Str("typeName");
                            var script = item.Ref("m_Script");
                            layer.Add(new AddedLayerEntry(classId, typeName, script));
                            continue;
                        }
                        var compNode = item.Get("component");
                        long cid = compNode != null ? compNode.AsRef().FileId : item.AsRef().FileId;
                        int at = item.Int("insertIndex", -1);
                        if (cid != 0 && inAnyLayer.Add(cid))
                            layer.Add(new AddedLayerEntry(cid, at));
                    }
                    if (layer.Count > 0) layers.Add(layer);
                }
                if (layers.Count == 0) continue;

                // Layer 0: base prefab components (not introduced by any m_AddedComponents layer),
                // preserving m_Component order (including Transform and non-typed entries) then doc order.
                var kept = new List<(long Id, Type Type)>();
                var seenBase = new HashSet<long>();
                foreach (var r in ComponentReferences(goDoc.Body))
                {
                    long cid = r.FileId;
                    if (cid != 0 && !inAnyLayer.Contains(cid) && seenBase.Add(cid))
                        kept.Add((cid, typeMap != null && typeMap.TryGetValue(cid, out var t) ? t : null));
                }
                if (docsByOwner.TryGetValue(ownerId, out var docList))
                {
                    foreach (var cid in docList)
                        if (!inAnyLayer.Contains(cid) && seenBase.Add(cid))
                            kept.Add((cid, typeMap != null && typeMap.TryGetValue(cid, out var t) ? t : null));
                }

                // Resolve each m_AddedComponents layer from innermost to outermost.
                // Conflicting lower-layer components are dropped before inserting at insertIndex.
                foreach (var layer in layers)
                {
                    var layerKept = new List<Type>();
                    foreach (var entry in layer)
                    {
                        Type candidate;
                        if (entry.Removed)
                        {
                            candidate = ResolveComponentType(entry.ClassId, entry.TypeName, entry.Script, fileGuid);
                            if (candidate == null || (checkDisabled && DisabledModules.Contains(candidate)))
                                continue;
                        }
                        else if (typeMap == null || !typeMap.TryGetValue(entry.FileId, out candidate))
                        {
                            // Unresolved / missing-script / disabled-module added component: keep its
                            // position without participating in uniqueness conflicts.
                            InsertOrdered(kept, (entry.FileId, null), entry.InsertIndex);
                            continue;
                        }

                        bool sameLayerConflict = false;
                        for (int i = 0; i < layerKept.Count; i++)
                        {
                            if (ComponentFactory.Conflicts(layerKept[i], candidate))
                            {
                                sameLayerConflict = true;
                                break;
                            }
                        }
                        if (sameLayerConflict)
                        {
                            if (!entry.Removed)
                                (dropped ??= new HashSet<long>()).Add(entry.FileId);
                            continue;
                        }
                        for (int i = kept.Count - 1; i >= 0; i--)
                        {
                            if (ComponentFactory.Conflicts(kept[i].Type, candidate))
                            {
                                (dropped ??= new HashSet<long>()).Add(kept[i].Id);
                                kept.RemoveAt(i);
                            }
                        }
                        layerKept.Add(candidate);
                        if (!entry.Removed)
                            InsertOrdered(kept, (entry.FileId, candidate), entry.InsertIndex);
                    }
                }

                var order = new List<long>(kept.Count);
                for (int i = 0; i < kept.Count; i++) order.Add(kept[i].Id);
                (orderedComponents ??= new Dictionary<long, List<long>>())[ownerId] = order;
            }
            return (dropped, orderedComponents);
        }

        static void InsertOrdered(List<(long Id, Type Type)> list, (long Id, Type Type) item, int at)
        {
            if (at >= 0 && at <= list.Count)
                list.Insert(at, item);
            else
                list.Add(item);
        }

        static Type ComponentTypeOf(YDocument doc, string fileGuid, Kind kind)
        {
            if (doc.ClassId == EngineTypes.MonoBehaviourId)
            {
                var script = doc.Body.Ref("m_Script");
                var type = ScriptOf(script, fileGuid);
                if (type == null)
                {
                    // A component whose script is missing: a prefab's load says so for each one;
                    // a scene Play mode loads says nothing (Unity 6000.0.71f1, tests/projects/
                    // missingscripts 03.prefab.load, 01.scene.loaded). Other loads (a scene opened
                    // in Edit mode, a bundle) are unmeasured: Unbound names the script once.
                    if (!MissingScripts.ReportEditorOnly(script, doc))
                    {
                        // The Editor's rule is measured for a script no asset of the project is:
                        // one Unbound does not resolve though it exists is named, loudly.
                        if (!MissingScripts.NamesNoAsset(script.Guid)) MissingScripts.Report(script, doc);
                        else if (kind == Kind.PrefabAsset) MissingScripts.WarnUnknown();
                        else if (!(kind == Kind.Scene && Application.IsPlayingRuntime)) MissingScripts.Report(script, doc);
                    }
                    return null;
                }
                return typeof(Component).IsAssignableFrom(type) ? type : null;
            }
            var engine = EngineTypes.ForClassId(doc.ClassId, doc.TypeName, warn: false);
            return engine != null && typeof(Component).IsAssignableFrom(engine) ? engine : null;
        }

        internal static Object CreateAsset(YDocument doc, string fileGuid, Kind kind)
        {
            if (doc.ClassId == EngineTypes.MonoBehaviourId)
            {
                var script = doc.Body.Ref("m_Script");
                var type = ScriptOf(script, fileGuid);
                if (type == null)
                {
                    // The Editor's own classes are named; a script no asset of the project is
                    // is said when the object is loaded by itself, not when its file is read
                    // (MissingScripts.Loaded); in an AssetBundle, or a script that exists but
                    // Unbound does not resolve, it is named when the file is read.
                    bool editorOnly = MissingScripts.ReportEditorOnly(script, doc);
                    // A reference that names no script at all ({fileID: 0}) takes the Editor's
                    // other message (tests/projects/missingscripts 10.empty).
                    bool empty = string.IsNullOrEmpty(script.Guid) && script.FileId == 0;
                    bool editorRule = !editorOnly && kind != Kind.Bundle && (empty || MissingScripts.NamesNoAsset(script.Guid));
                    if (!editorOnly && !editorRule) MissingScripts.Report(script, doc);
                    // As in Unity, the asset still exists: an object of the base class that
                    // serialized references keep (its data cannot be read). It compares equal to
                    // null, as a timeline's markers of a missing class are no markers and raise no
                    // "empty marker" warning (Unity 6000.0.71f1, tests/projects/gameinterop
                    // timeline.CutsceneMissing); listings that skip null objects skip it.
                    var placeholder = ScriptableObject.CreateInstanceWithoutCallbacks(typeof(ScriptableObject));
                    if (placeholder != null)
                    {
                        ReadName(placeholder, doc.Body);
                        placeholder.m_MissingScriptPlaceholder = true;
                        placeholder.m_Destroyed = true;
                        if (editorRule) MissingScripts.Mark(placeholder, empty ? MissingScripts.EmptyMessage : MissingScripts.UnknownMessage);
                    }
                    return placeholder;
                }
                if (!typeof(ScriptableObject).IsAssignableFrom(type)) return null;
                var so = ScriptableObject.CreateInstanceWithoutCallbacks(type);
                if (so != null)
                {
                    ReadName(so, doc.Body);
                    ReadHideFlags(so, doc.Body);
                }
                return so;
            }
            var engine = EngineTypes.ForClassId(doc.ClassId, doc.TypeName, warn: false);
            if (engine == null || typeof(Component).IsAssignableFrom(engine)) return null;
            Object asset;
            ObjectConstruction.Loading = true;
            try { asset = (Object)Activator.CreateInstance(engine, nonPublic: true); }
            finally { ObjectConstruction.Loading = false; }
            // A class whose wrappers made by scripts stay uncreated (a VisualEffectAsset made
            // with `new` equals null, as in the Editor) still loads live: the engine's own object.
            if (asset.IsUncreated) asset = ObjectConstruction.CreateWithBacking(engine);
            ReadName(asset, doc.Body);
            ReadHideFlags(asset, doc.Body);
            return asset;
        }

        internal static void ReadComponent(Component c, YNode body, IReferenceResolver file, YamlReader reader = null)
        {
            if (c is Behaviour b) ReadBehaviour(b, body);
            if (c is MonoBehaviour)
                (reader ?? new YamlReader(file)).ReadScriptObject(c, body);
            else
            {
                c.ReadSerialized(body, file);
                Trace.NoteUnread(c.GetType().Name, body);
            }
        }

        internal static void ReadAsset(Object asset, YDocument doc, LoadedFile file, YamlReader reader = null)
        {
            if (asset is ScriptableObject)
                (reader ?? new YamlReader(file)).ReadScriptObject(asset, doc.Body);
            else if (AssetAdapters.TryRead(asset, doc.Body, file))
            {
                Trace.NoteUnread(asset.GetType().Name, doc.Body);
            }
            // Otherwise a class Unbound knows but cannot read: it loads with default settings
            // (ClassCoverage.Note warned).
        }

        static void BuildHierarchy(LoadedFile file, List<(Component Component, YDocument Doc)> components,
            Dictionary<long, (GameObject Go, YDocument Doc)> gameObjects, YDocument sceneRoots)
        {
            int goCount = gameObjects.Count;
            var transforms = new List<(Transform T, YNode Body)>(goCount);
            foreach (var (c, doc) in components)
                if (c is Transform t) transforms.Add((t, doc.Body));
            foreach (var (t, body) in transforms)
            {
                var father = ParentOf(body);
                t.m_Parent = !father.IsNull && file.Objects.TryGetValue(father.FileId, out var p) ? p as Transform : null;
            }
            var attachedChildren = new HashSet<Transform>(transforms.Count, ReferenceEqualityComparer.Instance);
            foreach (var (t, body) in transforms)
            {
                foreach (var r in ChildReferences(body))
                {
                    if (file.Objects.TryGetValue(r.FileId, out var o) && o is Transform child && child.m_Parent == t && attachedChildren.Add(child))
                        t.m_Children.Add(child);
                }
            }
            // Children whose parent does not list them.
            foreach (var (t, _) in transforms)
                if (t.m_Parent != null && attachedChildren.Add(t))
                    t.m_Parent.m_Children.Add(t);

            int rootCap = Math.Min(goCount, 64);
            var roots = new List<Transform>(rootCap);
            var rootSet = new HashSet<Transform>(rootCap, ReferenceEqualityComparer.Instance);
            if (sceneRoots != null)
            {
                foreach (var reference in RootReferences(sceneRoots.Body))
                    if (file.Objects.TryGetValue(reference.FileId, out var o) && o is Transform root && root.m_Parent == null && rootSet.Add(root))
                        roots.Add(root);
            }
            var unlisted = new List<(Transform T, int Order)>();
            foreach (var (t, body) in transforms)
                if (t.m_Parent == null && !rootSet.Contains(t))
                    unlisted.Add((t, RootOrder(body)));
            unlisted.Sort((a, b) => a.Order.CompareTo(b.Order));
            foreach (var (t, _) in unlisted)
            {
                roots.Add(t);
                rootSet.Add(t);
            }
            // GameObjects without a Transform document got one; they are roots.
            foreach (var (go, _) in gameObjects.Values)
                if (go.m_Transform != null && go.m_Transform.m_Parent == null && rootSet.Add(go.m_Transform))
                    roots.Add(go.m_Transform);
            foreach (var root in roots)
            {
                root.InitializeHierarchyStorage(allocated: true);
                file.Roots.Add(root.m_GameObject);
            }
            if (sceneRoots != null)
            {
                // SceneRoots entries can name a Transform or a PrefabInstance. Expanded
                // objects retain the latter's reference; only its top-level Transform is a root.
                var instances = new Dictionary<long, GameObject>();
                foreach (var (transform, body) in transforms)
                {
                    long instance = body.Ref("m_PrefabInstance").FileId;
                    if (instance != 0 && transform.m_Parent == null)
                        instances[instance] = transform.m_GameObject;
                }
                var ordered = new List<GameObject>(roots.Count);
                var seen = new HashSet<GameObject>();
                foreach (var reference in RootReferences(sceneRoots.Body))
                {
                    GameObject root = null;
                    if (file.Objects.TryGetValue(reference.FileId, out var obj) && obj is Transform transform && transform.m_Parent == null)
                        root = transform.m_GameObject;
                    else instances.TryGetValue(reference.FileId, out root);
                    if (root != null && seen.Add(root)) ordered.Add(root);
                }
                foreach (var root in file.Roots)
                    if (seen.Add(root)) ordered.Add(root);
                file.SceneRoots = ordered;
            }
        }
    }

    /// <summary>Objects that are not components and read their own serialized data.</summary>
    internal interface ISerializedAsset
    {
        void ReadSerialized(YNode body, IReferenceResolver resolver);
    }

    /// <summary>
    /// Objects whose script cannot be found. The Unity 6000.0.71f1 Editor (tests/projects/
    /// missingscripts) says "The referenced script (Unknown) on this Behaviour is missing!" for
    /// each such component of a prefab it loads, and for an asset object of such a script the first
    /// time it is loaded by itself (AssetDatabase.LoadAssetAtPath, LoadAllAssetsAtPath,
    /// Resources.Load): that load gives null in its place. Reached only through a reference, or in
    /// a scene Play mode loads, it says nothing.
    /// </summary>
    internal static class MissingScripts
    {
        internal const string UnknownMessage = "The referenced script (Unknown) on this Behaviour is missing!";
        /// <summary>What a load says for an asset object whose script reference is empty.</summary>
        internal const string EmptyMessage = "The referenced script on this Behaviour (Game Object '<null>') is missing!";
        static readonly HashSet<string> s_Reported = new HashSet<string>();

        sealed class Pending
        {
            internal bool Said;
            internal string Message;
        }

        /// <summary>Asset objects of a missing script, what a load says for each, and whether one did yet.</summary>
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Object, Pending> s_Objects =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Object, Pending>();

        internal static void WarnUnknown() => Debug.LogWarning(UnknownMessage);

        /// <summary>Whether a script's GUID names no asset of the project (nor a built-in one): the
        /// case the Editor's messages are measured for. Unknown when the native side is not up.</summary>
        internal static bool NamesNoAsset(string guid)
        {
            if (string.IsNullOrEmpty(guid) || !Native.IsReady) return false;
            // Unity's built-in resources (0000000000000000?000000000000000): the script exists.
            if (guid.StartsWith("0000000000000000", StringComparison.Ordinal)) return false;
            return !AssetDatabaseRuntime.TryInfo(guid, out var info) || string.IsNullOrEmpty(info?.Path);
        }

        internal static void Mark(Object placeholder, string message = UnknownMessage) =>
            s_Objects.AddOrUpdate(placeholder, new Pending { Message = message });

        internal static bool IsMissing(Object o) => (object)o != null && s_Objects.TryGetValue(o, out _);

        /// <summary>Reached through a reference of its own file: said as loaded, silently.</summary>
        internal static void Reached(Object o)
        {
            if ((object)o != null && s_Objects.TryGetValue(o, out var pending)) pending.Said = true;
        }

        /// <summary>An object a load hands out by itself: an asset object of a missing script is
        /// said once and given as null.</summary>
        internal static Object Loaded(Object o)
        {
            if ((object)o == null || !s_Objects.TryGetValue(o, out var pending)) return o;
            if (!pending.Said)
            {
                pending.Said = true;
                Debug.LogWarning(pending.Message);
            }
            return null;
        }

        /// <summary>The Editor's own classes Unbound does not load: named once. False for any
        /// other script.</summary>
        internal static bool ReportEditorOnly(ObjectRef script, YDocument doc)
        {
            var editorClass = EngineScripts.EditorOnlyClass(script.Guid, script.FileId);
            if (editorClass == null) return false;
            lock (s_Reported)
            {
                if (!s_Reported.Add($"{script.Guid}:{script.FileId}")) return true;
            }
            Debug.LogWarning($"Unbound does not load the Editor's {editorClass} ({doc.TypeName} {doc.FileId}{AssetDatabaseRuntime.DescribeGuid(script.Guid)}): " +
                             "its data is not read.");
            return true;
        }

        /// <summary>Loads whose message is unmeasured: the script named once.</summary>
        internal static void Report(ObjectRef script, YDocument doc)
        {
            var key = $"{script.Guid}:{script.FileId}";
            lock (s_Reported)
            {
                if (!s_Reported.Add(key)) return;
            }
            Debug.LogWarning($"The referenced script (guid {script.Guid}, fileID {script.FileId}) on this Behaviour is missing! " +
                             $"({doc.TypeName} {doc.FileId}{AssetDatabaseRuntime.DescribeGuid(script.Guid)})");
        }
    }

    /// <summary>Scenes: builds the scene's objects into the scene and wakes them.</summary>
    internal static class SceneLoader
    {
        internal static Func<string, List<YDocument>> DocumentReader = Native.LoadDocuments;

        internal static bool TryReadDocuments(string path, out List<YDocument> documents, out string error)
        {
            try
            {
                documents = DocumentReader(path);
                error = null;
                return documents != null;
            }
            catch (Exception e)
            {
                documents = null;
                error = e.Message;
                return false;
            }
        }

        internal static List<YDocument> ReadDocuments(SceneData scene)
        {
            try { return DocumentReader(scene.LoadKey ?? scene.Path); }
            catch (Exception e)
            {
                Debug.LogError($"Unbound: could not load scene {scene.Path}: {e.Message}" + ClassCoverage.DoctorHint);
                return null;
            }
        }

        internal static Func<SceneData, List<YDocument>> ReloadDocuments =
            scene => Native.IsReady ? ReadDocuments(scene) : null;

        internal static List<YDocument> ReadDocumentsForReload(SceneData scene) => ReloadDocuments(scene);

        internal static LoadedFile BuildPrepared(
            SceneData scene,
            List<YDocument> documents,
            bool? firstOverride = null,
            bool capturePrefabBaselines = true)
        {
            var file = ObjectGraphBuilder.Build(documents, scene.Path, null, ObjectGraphBuilder.Kind.Scene, scene);
            scene.File = file;
            foreach (var doc in documents)
                if (!doc.Stripped) SceneSettings.Apply(doc, file, scene, firstOverride);
            foreach (var root in file.SceneRoots ?? file.Roots) scene.Roots.Add(root);
            SceneRegistry.BumpHierarchyRevision();
            foreach (var pair in file.Objects) scene.FileIds[pair.Value] = pair.Key;
            scene.MissingPrefabErrors = MissingPrefabErrors(documents, file);
            if (!Application.IsPlayingRuntime
                && capturePrefabBaselines
                && (scene.LoadKey == null || string.Equals(scene.LoadKey, scene.Path, StringComparison.Ordinal)))
            {
                EditorHooks.Current.CaptureScenePrefabBaselines(scene);
            }
            return file;
        }

        internal static void LoadInto(SceneData scene, Action beforeAwake = null)
        {
            ulong prefetchGen = 0;
            string key = scene.LoadKey ?? scene.Path;
            if (Native.IsReady
                && DocumentReader == Native.LoadDocuments
                && !string.IsNullOrEmpty(key)
                && !key.StartsWith("bundle:", StringComparison.Ordinal)
                && !key.StartsWith("meta:", StringComparison.Ordinal)
                && !key.StartsWith("raw:", StringComparison.Ordinal))
            {
                prefetchGen = Native.PrefetchSceneAssets(key, packAtlases: Application.isPlaying).Generation;
            }
            AssetDatabaseRuntime.EnterPrefetchScope();
            bool inScope = true;
            try
            {
                var documents = ReadDocuments(scene);
                if (EditorSession.InteractiveEditMode
                    && EditorSession.PlayModeRamCacheEnabled
                    && !string.IsNullOrEmpty(key)
                    && !key.StartsWith("bundle:", StringComparison.Ordinal)
                    && !key.StartsWith("meta:", StringComparison.Ordinal)
                    && !key.StartsWith("raw:", StringComparison.Ordinal))
                {
                    EditorSession.SeedPlayModeRamCache(key, documents);
                }
                LoadPrepared(scene, documents, beforeAwake, onBuilt: () =>
                {
                    if (inScope)
                    {
                        AssetDatabaseRuntime.ExitPrefetchScope(prefetchGen);
                        prefetchGen = 0;
                        inScope = false;
                    }
                });
            }
            finally
            {
                if (inScope) AssetDatabaseRuntime.ExitPrefetchScope(prefetchGen);
            }
        }

        internal static void LoadPrepared(SceneData scene, List<YDocument> documents, Action beforeAwake = null, Action onBuilt = null)
        {
            if (documents == null) return;
            LoadedFile file;
            AssetDatabaseRuntime.EnterPrefetchScope();
            try
            {
                file = BuildPrepared(scene, documents);
            }
            finally
            {
                AssetDatabaseRuntime.ExitPrefetchScope(0);
            }
            onBuilt?.Invoke();

            // 6000.0 RuntimeInitializeOnLoadMethod: the initial scene is loaded before
            // BeforeSceneLoad, but its scripts have not awakened. Runtime-created objects
            // now belong to that scene rather than an outgoing bootstrap scene.
            ActivateRoots(file.Roots, beforeAwake);
            // Capture the post-activation Edit-mode state so [ExecuteAlways]/[ExecuteInEditMode]
            // scripts that initialize fields in Awake/OnEnable on open do not look like user edits.
            // Interactive Edit sessions track dirty state via Undo/Scene.IsDirty and snapshot via
            // EditorSession.CaptureOpenScenesSnapshot instead of CanReloadFromFile, so skip the
            // full-scene reflection/SHA-256 hash there.
            if (!Application.IsPlayingRuntime && !EditorSession.InteractiveEditMode && Compat.SceneFileInstanceIdsMeasured)
            {
                RenderSettings.RefreshBaseline(scene);
                scene.EditModeSnapshot = EditorSession.CaptureEditModeSnapshot(scene);
            }
            else
            {
                scene.EditModeSnapshot = null;
            }
            // The Editor reports the scene's missing prefabs once its objects have awoken.
            LogMissingPrefabs(scene);
        }

        /// <summary>The Editor's errors for a scene's instances of missing prefabs: one per missing
        /// prefab, in GUID order, naming its first instance in hierarchy order (Unity 6000.0.71f1,
        /// tests/projects/missingprefab).</summary>
        static List<string> MissingPrefabErrors(List<YDocument> documents, LoadedFile file)
        {
            List<(string Guid, string Name, Object Root)> instances = null;
            foreach (var doc in documents)
            {
                if (doc.Stripped || doc.ClassId != EngineTypes.PrefabInstanceId || !doc.Body.TryGet(PrefabLinks.MissingPrefabName, out var name)) continue;
                file.Objects.TryGetValue(doc.Body.Ref(PrefabLinks.MissingPrefabRoot).FileId, out var root);
                (instances ??= new List<(string, string, Object)>()).Add((doc.Body.Ref("m_SourcePrefab").Guid ?? "", name.Scalar, root));
            }
            if (instances == null) return null;
            var order = new Dictionary<Object, int>(ReferenceEqualityComparer.Instance);
            void Walk(Transform t)
            {
                order[t.m_GameObject] = order.Count;
                foreach (var child in t.m_Children) Walk(child);
            }
            foreach (var root in file.SceneRoots ?? file.Roots) Walk(root.m_Transform);
            var missing = new SortedDictionary<string, (string Name, int Count, int Order)>(StringComparer.Ordinal);
            foreach (var (guid, name, root) in instances)
            {
                int at = root is not null && order.TryGetValue(root, out var o) ? o : int.MaxValue;
                missing[guid] = missing.TryGetValue(guid, out var seen)
                    ? (at < seen.Order ? name : seen.Name, seen.Count + 1, Math.Min(at, seen.Order))
                    : (name, 1, at);
            }
            var errors = new List<string>(missing.Count);
            foreach (var pair in missing)
                errors.Add(pair.Value.Count == 1
                    ? $"Prefab instance problem. Missing Prefab Asset: '{pair.Value.Name}'"
                    : $"Prefab instance problem: '{pair.Value.Name}'. {pair.Value.Count} instances are missing the same Prefab Asset with guid {pair.Key}.");
            return errors;
        }

        /// <summary>Logs a scene's missing-prefab errors, as the Editor does each time it loads it.</summary>
        internal static void LogMissingPrefabs(SceneData scene)
        {
            if (scene.MissingPrefabErrors == null) return;
            foreach (var error in scene.MissingPrefabErrors) Debug.LogError(error);
        }

        /// <summary>A loaded scene wakes in execution order, then by ascending instance id: its prefab
        /// instances' copies (runtime ids) last made first, then its own objects in the order they
        /// were read (fileID order in the files Unity writes) (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/activationcontrols scene.load and initial.load,
        /// tests/projects/editorcallbacks).</summary>
        internal static void ActivateRoots(IReadOnlyList<GameObject> roots, Action beforeAwake = null)
        {
            if (beforeAwake != null)
            {
                foreach (var root in roots) root.m_AwaitingSceneAwake = true;
                try { beforeAwake(); }
                finally { foreach (var root in roots) root.m_AwaitingSceneAwake = false; }
            }
            var active = new List<Component>();
            foreach (var root in roots) CollectActive(root.m_Transform, active);
            // Measured for Play-mode loads, whose prefab instances are copies (CreationOrder); an
            // Edit-mode open keeps its instances linked, with ids after the file's own, and keeps
            // the hierarchy order (unmeasured).
            Lifecycle.Activate(active, Application.IsPlayingRuntime ? Lifecycle.ScriptOrder.InstanceIdAscending : Lifecycle.ScriptOrder.Listed);
        }

        static void CollectActive(Transform t, List<Component> into)
        {
            var go = t.m_GameObject;
            if (!go.m_IsActive) return;
            foreach (var c in go.m_Components)
                if (!c.m_Destroyed) into.Add(c);
            foreach (var child in t.m_Children) CollectActive(child, into);
        }
    }

    /// <summary>Scene-level settings documents (RenderSettings, LightmapSettings, ...).</summary>
    internal static class SceneSettings
    {
        internal static event Action<YDocument> Loaded;

        /// <summary>OcclusionCullingSettings, RenderSettings, LightmapSettings, NavMeshSettings.</summary>
        internal static bool IsSettingsClass(int classId) => classId == 29 || classId == 104 || classId == 157 || classId == 196;

        internal static (ObjectRef Data, ObjectRef Settings) LightingReferences(YNode body) =>
            (body.Ref("m_LightingDataAsset"), body.Ref("m_LightingSettings"));

        /// <summary>Whether a scene asks the Editor to bake it when it opens
        /// (Lightmapping.bakeOnSceneLoad IfMissingLightingData) and has no lighting data: the
        /// Editor then bakes it (tests/projects/realtimegi, the bake cases; a scene loaded at
        /// runtime is not baked).</summary>
        internal static bool AsksForBake(YNode lightmapSettings, ObjectRef data) =>
            data.IsNull && lightmapSettings.Int("m_BakeOnSceneLoad") != 0;

        /// <summary>Whether a scene without a LightingDataAsset asks for automatic environment
        /// baking (matches Unity 6000.0.71f1, tests/projects/autodefaultreflection):
        /// <c>serializedVersion &gt;= 13</c> reads <c>m_BakeOnSceneLoad != 0</c>;
        /// <c>serializedVersion == 12</c> migrates from <see cref="LightingSettings.LegacyAutoGenerate"/>;
        /// <c>serializedVersion &lt;= 11</c> migrates directly from <c>m_GIWorkflowMode == 0</c>.</summary>
        internal static bool AsksAutoEnvironment(YNode lightmapSettings, ObjectRef data, LightingSettings lightingSettings)
        {
            if (!data.IsNull) return false;
            if (lightmapSettings.Int("m_BakeOnSceneLoad") != 0) return true;
            int version = lightmapSettings.Int("serializedVersion", 13);
            if (version <= 11)
                return lightmapSettings.Get("m_GIWorkflowMode") != null
                    && lightmapSettings.Int("m_GIWorkflowMode", 1) == 0;
            if (version == 12)
                return lightingSettings != null && lightingSettings.LegacyAutoGenerate;
            return false;
        }

        internal static void Apply(YDocument doc, IReferenceResolver resolver, SceneData scene = null, bool? firstOverride = null)
        {
            if (!IsSettingsClass(doc.ClassId)) return;
            if (doc.ClassId == 104) RenderSettings.SceneLoaded(scene, doc.Body, resolver);
            if (doc.ClassId == 196) SceneNavMesh.SceneLoaded(scene, doc.Body, resolver);
            if (doc.ClassId == 157)
            {
                // The first scene loaded (the others unloaded) replaces the baked lighting; an
                // additive one adds to it. A full Edit-to-Play open-scene reload batch passes
                // firstOverride = (index == 0) because every scene's SceneData stays in
                // SceneRegistry.Loaded across the reload.
                bool first = firstOverride ?? (scene == null || SceneRegistry.Loaded.TrueForAll(s => s == scene || SceneRegistry.IsDontDestroyOnLoad(s) || !s.IsLoaded));
                var references = LightingReferences(doc.Body);
                // The Editor bakes a scene it opens; its bake then stays the scene's for the
                // session, also when the scene is loaded again at runtime. So does a script's
                // bake in Edit mode (Lightmapping.Bake), whose lighting data the scene then names
                // in place of what its file names.
                bool scriptBaked = scene != null && RealtimeGI.ScriptBakedThisSession(scene.Path);
                ObjectRef? writtenBake = scriptBaked ? RealtimeGI.WrittenLightingData(scene.Path) : null;
                if (writtenBake is ObjectRef written) references.Data = written;
                else if (scriptBaked) references.Data = default;
                var resolvedData = RenderSettings.ReadLightingData(references.Data, resolver as LoadedFile, first, scene?.Handle.Value ?? 0);
                // Unresolved m_LightingDataAsset references (missing GUID or stale sub-asset fileID)
                // behave as null lighting data in Unity 6000.0.71f1.
                if (!scriptBaked || writtenBake.HasValue) references.Data = resolvedData;
                if (references.Data.IsNull)
                    BakedLighting.ReadBuiltScene(doc.Body, resolver as LoadedFile, scene?.Handle.Value ?? 0, setMode: first);
                var settingsRef = references.Settings;
                var lightingSettings = settingsRef.IsNull || resolver == null
                    ? null
                    : resolver.Resolve(settingsRef, typeof(LightingSettings)) as LightingSettings;
                bool loadedWritten = writtenBake.HasValue && !references.Data.IsNull;
                bool bake = scene != null && ((scriptBaked && !loadedWritten) || (AsksForBake(doc.Body, references.Data)
                    && (scene.OpenedInEditor || RealtimeGI.BakedThisSession(scene.Path))));
                // Scenes with auto-bake requested (m_BakeOnSceneLoad != 0) or legacy pre-Unity 6
                // auto-generate settings (v11 m_GIWorkflowMode == 0, or v12 with a LightingSettings
                // asset whose m_GIWorkflowMode == 0) auto-bake their skybox ambient probe and
                // default reflection on Editor scene open and in standalone players (matches Unity
                // 6000.0.71f1, tests/projects/autodefaultreflection).
                bool asksAutoEnvironment = AsksAutoEnvironment(doc.Body, references.Data, lightingSettings);
                if (asksAutoEnvironment && (!Application.isEditor || (scene != null && (scene.OpenedInEditor || RealtimeGI.BakedThisSession(scene.Path)))))
                    RenderSettings.ScheduleAutoSkyboxProbe(resolver as LoadedFile);
                // With the environment lighting that bake made of it (when not loaded from the written asset).
                if (scriptBaked && !loadedWritten) RealtimeGI.ReapplyEnvironment(scene.Path, resolver);
                if (scene != null)
                {
                    scene.LightingDataRef = references.Data;
                    if (loadedWritten) scene.LightingDataWritten = true;
                    scene.BakedOnOpen = bake;
                    scene.LightingSettings = lightingSettings;
                    var lmEditor = doc.Body.Get("m_LightmapEditorSettings");
                    scene.ReflectionCubemapCompression = lmEditor != null
                        ? (UnityEngine.Rendering.ReflectionCubemapCompression)lmEditor.Int("m_ReflectionCompression", (int)UnityEngine.Rendering.ReflectionCubemapCompression.Auto)
                        : UnityEngine.Rendering.ReflectionCubemapCompression.Auto;
                    if (first) DynamicGI.SceneLoaded(scene.LightingSettings);
                }
                RealtimeGI.SceneLoaded(scene?.Handle.Value ?? 0, references.Data, resolver as LoadedFile, scene?.LightingSettings, first, bake);
            }
            Loaded?.Invoke(doc);
        }
    }

    /// <summary>Assets by GUID: YAML assets and prefabs are built from their documents, imported
    /// assets (textures, audio, models, text) through their importers. Each object is created once.</summary>
    internal static class AssetDatabaseRuntime
    {
        static readonly Dictionary<string, LoadedFile> s_Files = new Dictionary<string, LoadedFile>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<(string, long), Object> s_Objects = new Dictionary<(string, long), Object>();
        // O(1) reverse index of s_Objects keyed by Object.m_InstanceID (matching Object.CompareBaseObjects
        // semantics, including reload wrappers that share an instance ID). Rare multi-key aliases sharing an
        // instance ID (e.g. secondary fileID aliases) spill into s_LocationIdCollisions.
        static readonly Dictionary<int, (string Guid, long FileId)> s_LocationsById = new Dictionary<int, (string, long)>();
        static readonly Dictionary<int, List<(string Guid, long FileId)>> s_LocationIdCollisions = new Dictionary<int, List<(string, long)>>();

        static void LinkObjectLocationId(int id, (string Guid, long FileId) key)
        {
            if (!s_LocationsById.TryGetValue(id, out var existing))
            {
                s_LocationsById[id] = key;
                return;
            }
            if (existing.FileId == key.FileId && string.Equals(existing.Guid, key.Guid, StringComparison.Ordinal))
                return;
            if (!s_LocationIdCollisions.TryGetValue(id, out var list))
                s_LocationIdCollisions[id] = list = new List<(string, long)>(2);
            for (int i = 0; i < list.Count; i++)
                if (list[i].FileId == key.FileId && string.Equals(list[i].Guid, key.Guid, StringComparison.Ordinal))
                    return;
            list.Add(key);
        }

        static void UnlinkObjectLocationId(int id, (string Guid, long FileId) key)
        {
            if (s_LocationsById.TryGetValue(id, out var existing)
                && existing.FileId == key.FileId
                && string.Equals(existing.Guid, key.Guid, StringComparison.Ordinal))
            {
                if (s_LocationIdCollisions.TryGetValue(id, out var list) && list.Count > 0)
                {
                    s_LocationsById[id] = list[0];
                    list.RemoveAt(0);
                    if (list.Count == 0) s_LocationIdCollisions.Remove(id);
                }
                else
                {
                    s_LocationsById.Remove(id);
                }
                return;
            }
            if (s_LocationIdCollisions.TryGetValue(id, out var collisions))
            {
                for (int i = 0; i < collisions.Count; i++)
                {
                    if (collisions[i].FileId == key.FileId && string.Equals(collisions[i].Guid, key.Guid, StringComparison.Ordinal))
                    {
                        collisions.RemoveAt(i);
                        if (collisions.Count == 0) s_LocationIdCollisions.Remove(id);
                        return;
                    }
                }
            }
        }

        static void SetCachedObject((string Guid, long FileId) key, Object obj)
        {
            if (s_Objects.TryGetValue(key, out var prev) && (object)prev != null)
            {
                if ((object)obj != null && prev.m_InstanceID == obj.m_InstanceID)
                {
                    s_Objects[key] = obj;
                    return;
                }
                UnlinkObjectLocationId(prev.m_InstanceID, key);
            }
            if ((object)obj == null)
            {
                s_Objects.Remove(key);
                return;
            }
            s_Objects[key] = obj;
            LinkObjectLocationId(obj.m_InstanceID, key);
        }

        static void RemoveCachedObject((string Guid, long FileId) key)
        {
            if (s_Objects.Remove(key, out var prev) && (object)prev != null)
                UnlinkObjectLocationId(prev.m_InstanceID, key);
        }

        static void ClearCachedObjects()
        {
            s_Objects.Clear();
            s_LocationsById.Clear();
            s_LocationIdCollisions.Clear();
            s_PrefabAssetRevision++;
        }

        static long s_PrefabAssetRevision = 1;
        internal static long PrefabAssetRevision => s_PrefabAssetRevision;
        internal static void BumpPrefabAssetRevision() => s_PrefabAssetRevision++;

        internal static void OnObjectIdReassigned(Object obj, int oldId, int newId)
        {
            if ((object)obj == null || oldId == newId) return;
            if (!s_LocationsById.TryGetValue(oldId, out var primary)) return;
            List<(string Guid, long FileId)> toMove = null;
            if (s_Objects.TryGetValue(primary, out var pObj) && ReferenceEquals(pObj, obj))
                (toMove ??= new List<(string, long)>(1)).Add(primary);
            if (s_LocationIdCollisions.TryGetValue(oldId, out var collisions))
            {
                for (int i = 0; i < collisions.Count; i++)
                {
                    var k = collisions[i];
                    if (s_Objects.TryGetValue(k, out var cObj) && ReferenceEquals(cObj, obj))
                        (toMove ??= new List<(string, long)>(2)).Add(k);
                }
            }
            if (toMove == null) return;
            for (int i = 0; i < toMove.Count; i++)
            {
                var k = toMove[i];
                UnlinkObjectLocationId(oldId, k);
                LinkObjectLocationId(newId, k);
            }
        }

        internal static void SetCachedObjectForTests(string guid, long fileId, Object obj)
        {
            if (obj == null) RemoveCachedObject((guid, fileId));
            else SetCachedObject((guid, fileId), obj);
        }

        internal static void RegisterFileForTests(string guid, LoadedFile file)
        {
            if (string.IsNullOrEmpty(guid) || file == null) return;
            file.Guid = guid;
            s_Files[guid] = file;
            foreach (var pair in file.Objects) RegisterObject(guid, pair.Key, pair.Value);
        }
        /// <summary>Stable instance IDs remembered per persistent `(guid, fileId)` so an asset
        /// unloaded via `Resources.UnloadAsset` keeps its ID and can be reloaded by
        /// `Resources.InstanceIDToObject` / `EditorUtility.InstanceIDToObject` (measured in
        /// Unity 6000.0.71f1, tests/projects/assetloaded).</summary>
        static readonly Dictionary<(string, long), int> s_AssetIds = new Dictionary<(string, long), int>();
        static readonly Dictionary<int, (string Guid, long FileId)> s_IdLocations = new Dictionary<int, (string, long)>();
        static readonly HashSet<int> s_MainAssetIds = new HashSet<int>();
        static readonly HashSet<int> s_NonSubAssetIds = new HashSet<int>();
        static readonly HashSet<string> s_Loading = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Assets whose import is calling its postprocessors (<see cref="ImportCallbacks"/>).</summary>
        static readonly HashSet<string> s_InImportCallbacks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>While the returned scope lasts, the asset's import calls its postprocessors:
        /// loading the asset meanwhile gives what it has published, else nothing.</summary>
        internal static ImportCallbackScope ImportCallbacks(string guid) => new ImportCallbackScope(guid);

        /// <summary>Whether the asset is being imported (its file read, or its import's callbacks running).</summary>
        internal static bool Importing(string guid) =>
            !string.IsNullOrEmpty(guid) && (s_Loading.Contains(guid) || s_InImportCallbacks.Contains(guid));

        internal readonly struct ImportCallbackScope : IDisposable
        {
            readonly string m_Guid;
            readonly bool m_Added;

            internal ImportCallbackScope(string guid)
            {
                m_Guid = guid;
                m_Added = !string.IsNullOrEmpty(guid) && s_InImportCallbacks.Add(guid);
            }

            public void Dispose()
            {
                if (m_Added) s_InImportCallbacks.Remove(m_Guid);
            }
        }

        /// <summary>Models and prefabs whose documents are being read for their postprocessors.</summary>
        static readonly HashSet<string> s_ReadingForPostprocessors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Loaders of imported asset kinds (textures, audio, ...), by kind name.</summary>
        internal static readonly Dictionary<string, Func<AssetInfo, LoadedFile>> Importers = new Dictionary<string, Func<AssetInfo, LoadedFile>>();

        internal sealed class AssetInfo
        {
            public string Guid { get; set; }
            public string Path { get; set; }
            /// <summary>The file on disk.</summary>
            public string File { get; set; }
            public string Kind { get; set; }
            public long MainFileId { get; set; }
            public string MainName { get; set; }
            /// <summary>The script GUID of the asset's ScriptedImporter, for kind "scripted".</summary>
            public string Importer { get; set; }
            /// <summary>The file id of that script (11500000 for a project's script; the Editor's
            /// own importers have theirs).</summary>
            public long ImporterFileId { get; set; }
            /// <summary>For a plug-in: whether it is a managed assembly.</summary>
            public bool Managed { get; set; }
            /// <summary>The asset's kind without its ScriptedImporter (for kind "scripted").</summary>
            public string ListedKind { get; set; }
            /// <summary>Whether the .meta sets an importer override (<c>importerOverride:</c>).</summary>
            public bool ImporterOverride { get; set; }

            internal AssetInfo WithKind(string kind) => new AssetInfo
            {
                Guid = Guid,
                Path = Path,
                File = File,
                Kind = kind,
                MainFileId = MainFileId,
                MainName = MainName,
                Importer = Importer,
                ImporterFileId = ImporterFileId,
                Managed = Managed,
                ListedKind = ListedKind,
                ImporterOverride = ImporterOverride,
            };
        }

        static readonly JsonSerializerOptions s_Json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        internal static Func<string, AssetInfo> InfoOverride;

        const int MaxNegativeInfoEntries = 65536;
        static readonly Dictionary<string, AssetInfo> s_InfoByGuid = new Dictionary<string, AssetInfo>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, AssetInfo> s_InfoByPath = new Dictionary<string, AssetInfo>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, string> s_MissingInfoByGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, string> s_MissingInfoByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> s_LazyListGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static bool s_HasCompleteGuidSet;
        static Func<string, string, string> s_InfoCacheOverride;
        static long s_InfoCacheGeneration = 1;

        internal static long InfoCacheGeneration => System.Threading.Volatile.Read(ref s_InfoCacheGeneration);

        static void SyncInfoCacheOverride()
        {
            var current = Native.CallOverride;
            if (!ReferenceEquals(s_InfoCacheOverride, current))
            {
                ClearInfoCache();
                s_InfoCacheOverride = current;
            }
        }

        internal static void ClearInfoCache()
        {
            s_InfoByGuid.Clear();
            s_InfoByPath.Clear();
            s_MissingInfoByGuid.Clear();
            s_MissingInfoByPath.Clear();
            s_LazyListGuids.Clear();
            s_HasCompleteGuidSet = false;
            System.Threading.Interlocked.Increment(ref s_InfoCacheGeneration);
        }

        internal static void InvalidateMissingInfo()
        {
            s_MissingInfoByGuid.Clear();
            s_MissingInfoByPath.Clear();
            s_HasCompleteGuidSet = false;
        }

        internal static void InvalidateInfo(string guid, string path = null)
        {
            if (!string.IsNullOrEmpty(guid))
            {
                if (s_InfoByGuid.Remove(guid, out var removed) && !string.IsNullOrEmpty(removed?.Path))
                    s_InfoByPath.Remove(removed.Path);
                s_MissingInfoByGuid.Remove(guid);
                if (s_HasCompleteGuidSet) s_LazyListGuids.Add(guid);
            }
            if (!string.IsNullOrEmpty(path))
            {
                if (s_InfoByPath.Remove(path, out var removed) && !string.IsNullOrEmpty(removed?.Guid))
                {
                    s_InfoByGuid.Remove(removed.Guid);
                    if (s_HasCompleteGuidSet) s_LazyListGuids.Add(removed.Guid);
                }
                s_MissingInfoByPath.Remove(path);
            }
        }

        /// <summary>Bulk-populates the <see cref="AssetInfo"/> cache from a full native
        /// <c>asset-list</c> snapshot so subsequent <see cref="Info"/>/<see cref="TryInfo"/>
        /// lookups across thousands of project assets avoid individual FFI round-trips.</summary>
        internal static void SeedFromAssetList(
            int capacity,
            Action<Action<string, AssetInfo, bool>> emit)
        {
            SyncInfoCacheOverride();
            s_InfoByGuid.Clear();
            s_InfoByPath.Clear();
            s_MissingInfoByGuid.Clear();
            s_MissingInfoByPath.Clear();
            s_LazyListGuids.Clear();
            s_InfoByGuid.EnsureCapacity(capacity);
            s_InfoByPath.EnsureCapacity(capacity);
            emit((guid, info, complete) =>
            {
                if (string.IsNullOrEmpty(guid)) return;
                if (complete && info != null)
                {
                    s_InfoByGuid[guid] = info;
                    if (!string.IsNullOrEmpty(info.Path))
                        s_InfoByPath[info.Path] = info;
                }
                else
                {
                    s_LazyListGuids.Add(guid);
                }
            });
            s_HasCompleteGuidSet = true;
        }

        static void CachePositiveInfo(string queryGuid, string queryPath, AssetInfo info)
        {
            if (info == null) return;
            if (!string.IsNullOrEmpty(queryGuid))
            {
                s_InfoByGuid[queryGuid] = info;
                s_MissingInfoByGuid.Remove(queryGuid);
            }
            if (!string.IsNullOrEmpty(info.Guid))
            {
                s_InfoByGuid[info.Guid] = info;
                s_MissingInfoByGuid.Remove(info.Guid);
            }
            if (!string.IsNullOrEmpty(queryPath))
            {
                s_InfoByPath[queryPath] = info;
                s_MissingInfoByPath.Remove(queryPath);
            }
            if (!string.IsNullOrEmpty(info.Path))
            {
                s_InfoByPath[info.Path] = info;
                s_MissingInfoByPath.Remove(info.Path);
            }
        }

        static bool TryInfoCore(string guid, out AssetInfo info, out string error)
        {
            if (InfoOverride != null)
            {
                info = InfoOverride(guid);
                error = null;
                return info != null;
            }
            SyncInfoCacheOverride();
            var key = guid ?? "";
            if (s_InfoByGuid.TryGetValue(key, out info))
            {
                error = null;
                return true;
            }
            if (s_MissingInfoByGuid.TryGetValue(key, out error))
            {
                info = null;
                return false;
            }
            if (s_HasCompleteGuidSet && key.Length == 32 && !s_LazyListGuids.Contains(key))
            {
                info = null;
                error = $"native `asset-info` failed: no asset {key}";
                return false;
            }
            var req = "{\"guid\":\"" + JsonEncodedText.Encode(key) + "\"}";
            bool connected = Native.IsReady || Native.CallOverride != null;
            try
            {
                info = ParseAssetInfo(Native.Call("asset-info", req));
                if (info != null)
                {
                    CachePositiveInfo(key, null, info);
                    error = null;
                    return true;
                }
                error = null;
                return false;
            }
            catch (InvalidOperationException ex)
            {
                if (connected)
                {
                    if (s_MissingInfoByGuid.Count >= MaxNegativeInfoEntries) s_MissingInfoByGuid.Clear();
                    s_MissingInfoByGuid[key] = ex.Message;
                }
                info = null;
                error = ex.Message;
                return false;
            }
        }

        static bool IsMissingAssetInfoError(string error) =>
            error.StartsWith("native `asset-info` failed: no asset ", StringComparison.Ordinal)
            || string.Equals(error, "native `asset-info` failed: no asset", StringComparison.Ordinal);

        static bool TryInfoByPathCore(string path, out AssetInfo info, out string error)
        {
            SyncInfoCacheOverride();
            var key = path ?? "";
            if (s_InfoByPath.TryGetValue(key, out info))
            {
                error = null;
                return true;
            }
            if (s_MissingInfoByPath.TryGetValue(key, out error))
            {
                info = null;
                return false;
            }
            var req = "{\"path\":\"" + JsonEncodedText.Encode(key) + "\"}";
            bool connected = Native.IsReady || Native.CallOverride != null;
            try
            {
                info = ParseAssetInfo(Native.Call("asset-info", req));
                if (info != null)
                {
                    CachePositiveInfo(null, key, info);
                    error = null;
                    return true;
                }
                error = null;
                return false;
            }
            catch (InvalidOperationException ex)
            {
                if (connected)
                {
                    if (s_MissingInfoByPath.Count >= MaxNegativeInfoEntries) s_MissingInfoByPath.Clear();
                    s_MissingInfoByPath[key] = ex.Message;
                }
                info = null;
                error = ex.Message;
                return false;
            }
        }

        internal static bool TryInfo(string guid, out AssetInfo info) => TryInfoCore(guid, out info, out _);

        internal static bool TryInfoByPath(string path, out AssetInfo info) => TryInfoByPathCore(path, out info, out _);

        internal static AssetInfo Info(string guid)
        {
            if (InfoOverride != null) return InfoOverride(guid);
            if (!TryInfoCore(guid, out var info, out var error) && error != null)
                throw new InvalidOperationException(error);
            return info;
        }

        internal static AssetInfo InfoByPath(string path)
        {
            if (!TryInfoByPathCore(path, out var info, out var error) && error != null)
                throw new InvalidOperationException(error);
            return info;
        }

        static AssetInfo ParseAssetInfo(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            return new AssetInfo
            {
                Guid = root.TryGetProperty("guid", out var g) && g.ValueKind == JsonValueKind.String ? g.GetString() : null,
                Path = root.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null,
                File = root.TryGetProperty("file", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null,
                Kind = root.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null,
                MainFileId = root.TryGetProperty("mainFileId", out var m) && m.TryGetInt64(out var mv) ? mv : 0,
                MainName = root.TryGetProperty("mainName", out var mn) && mn.ValueKind == JsonValueKind.String ? mn.GetString() : null,
                Importer = root.TryGetProperty("importer", out var imp) && imp.ValueKind == JsonValueKind.String ? imp.GetString() : null,
                ImporterFileId = root.TryGetProperty("importerFileId", out var ifid) && ifid.TryGetInt64(out var ifv) ? ifv : 0,
                Managed = root.TryGetProperty("managed", out var mg) && mg.ValueKind == JsonValueKind.True,
                ListedKind = root.TryGetProperty("listedKind", out var lk) && lk.ValueKind == JsonValueKind.String ? lk.GetString() : null,
                ImporterOverride = root.TryGetProperty("importerOverride", out var io) && io.ValueKind == JsonValueKind.True,
            };
        }

        internal static string DescribeGuid(string guid)
        {
            if (guid == null || !Native.IsReady) return "";
            return TryInfo(guid, out var info) ? ", script " + info?.Path : "";
        }

        /// <summary>The object `{fileID, guid}` names; null when it does not exist.</summary>
        internal static Object Load(string guid, long fileId, Type expected)
        {
            if (guid == null) return null;
            if (guid.StartsWith("bundle:", StringComparison.Ordinal)) return BundleFiles.Load(guid, fileId);
            if (string.Equals(guid, "0000000000000000d000000000000000", StringComparison.OrdinalIgnoreCase))
                return Builtin(Unbound.UIElements.UiResources.LoadObject(fileId), guid, fileId);
            // The built-in resources' GUIDs; the Assets folder's GUID has the same form but is an asset.
            if (guid.StartsWith("0000000000000000", StringComparison.Ordinal))
            {
                var builtin = BuiltinShaders.Resolve(guid, fileId);
                if (builtin != null || !EditorHooks.Current.AssetDatabaseLists(guid)) return Builtin(builtin, guid, fileId);
            }
            if (s_Objects.TryGetValue((guid, fileId), out var cached) && !cached.m_Destroyed) return Reloaded(cached);
            if (s_Files.TryGetValue(guid, out var existingFile))
            {
                if (existingFile == null) return null;
                if (existingFile.Objects.TryGetValue(fileId, out var existingObj)) return Reloaded(existingObj);
                if (existingFile.UnloadedObjects != null && existingFile.UnloadedObjects.ContainsKey(fileId))
                    return Reloaded(ReloadUnloadedObject(existingFile, fileId));
                if (existingFile.DeferredPrefabRoot != null)
                {
                    existingFile.DeferredPrefabRoot.EnsurePrefabHydrated();
                    if (existingFile.Objects.TryGetValue(fileId, out existingObj)) return Reloaded(existingObj);
                }
                if (existingFile.HasDeferredModelHierarchy)
                {
                    var resolved = ResolveDeferredModelObject(existingFile, fileId, expected);
                    if (resolved != null) return Reloaded(resolved);
                    if (existingFile.Objects.TryGetValue(fileId, out existingObj)) return Reloaded(existingObj);
                }
            }
            else if (fileId != 0)
            {
                if (TryCreateDeferredPrefabRoot(guid, fileId, expected, out var deferredPrefab))
                    return Reloaded(deferredPrefab);
                if (TryLoadSelectiveModelSubAsset(guid, fileId, expected, out var selectiveObj))
                    return Reloaded(selectiveObj);
            }
            var file = LoadFile(guid);
            if (file == null) return null;
            if (file.Objects.TryGetValue(fileId, out var obj)) return Reloaded(obj);
            if (file.UnloadedObjects != null && file.UnloadedObjects.ContainsKey(fileId))
                return Reloaded(ReloadUnloadedObject(file, fileId));
            if (file.DomainEvictedSubAssets != null && file.DomainEvictedSubAssets.Contains(fileId))
            {
                ReloadDomainEvictedSubAssets(file);
                if (file.Objects.TryGetValue(fileId, out obj)) return Reloaded(obj);
            }
            // On standalone Android player, ScriptedImporter assets (e.g. custom text/cert
            // extensions) are packed without Editor ScriptedImporter fileIDs.
            if (ProjectInfo.IsAndroidPlayer && file.MainObject != null
                && (expected == null || expected.IsInstanceOfType(file.MainObject)))
                return Reloaded(file.MainObject);
            return null;
        }

        /// <summary>The main object of an asset (Resources.Load, AssetDatabase.LoadAssetAtPath).</summary>
        internal static Object LoadMain(string guid, Type expected) => Reloaded(LoadMainObject(guid, expected));

        static Object LoadMainObject(string guid, Type expected)
        {
            if (!s_Files.ContainsKey(guid)
                && (expected == null || expected == typeof(GameObject) || expected == typeof(Object))
                && TryInfoCore(guid, out var info, out _)
                && info != null && info.MainFileId != 0
                && TryCreateDeferredPrefabRoot(guid, info.MainFileId, expected, out var deferredRoot))
            {
                return deferredRoot;
            }
            var file = LoadFile(guid);
            if (file == null) return null;
            if (file.HasDeferredModelHierarchy) UpgradePartialModel(file, guid);
            if (file.DeferredPrefabRoot != null
                && expected != null && expected != typeof(GameObject) && expected != typeof(Object))
            {
                file.DeferredPrefabRoot.EnsurePrefabHydrated();
            }
            if (file.MainObject == null && file.MainFileId != 0
                && file.UnloadedObjects != null
                && file.UnloadedObjects.TryGetValue(file.MainFileId, out var mainType)
                && (expected == null || expected.IsAssignableFrom(mainType)))
                ReloadUnloadedObject(file, file.MainFileId);
            if (file.MainObject != null && (expected == null || expected.IsInstanceOfType(file.MainObject)))
                return file.MainObject;
            if (expected != null)
            {
                if (expected == typeof(GameObject) || typeof(Component).IsAssignableFrom(expected))
                {
                    if (file.MainObject is GameObject root)
                        return expected == typeof(GameObject) ? root : root.GetComponent(expected);
                }
                foreach (var o in file.Objects.Values)
                    if (expected.IsInstanceOfType(o)) return o;
                if (file.DomainEvictedSubAssets is { Count: > 0 })
                {
                    ReloadDomainEvictedSubAssets(file);
                    foreach (var o in file.Objects.Values)
                        if (expected.IsInstanceOfType(o)) return o;
                }
                if (file.UnloadedObjects is { Count: > 0 })
                {
                    List<long> matching = null;
                    foreach (var pair in file.UnloadedObjects)
                        if (expected.IsAssignableFrom(pair.Value))
                            (matching ??= new List<long>()).Add(pair.Key);
                    if (matching != null)
                    {
                        foreach (var unloadedId in matching)
                        {
                            var reloaded = ReloadUnloadedObject(file, unloadedId);
                            if (reloaded != null && expected.IsInstanceOfType(reloaded)) return reloaded;
                        }
                    }
                }
            }
            return null;
        }

        /// <summary>The objects of an asset file as Resources.LoadAll lists them: the main object and
        /// its sub-assets; for a prefab, its root only. <paramref name="hierarchy"/> adds every
        /// GameObject and component of a prefab or model, as AssetDatabase.LoadAllAssetsAtPath
        /// lists them (measured for models: tests/projects/modelfileids; prefabs and the order
        /// of the list are not measured).</summary>
        internal static IEnumerable<Object> LoadAll(string guid, bool hierarchy = false)
        {
            var file = LoadFile(guid);
            if (file == null) return Array.Empty<Object>();
            if (file.HasDeferredModelHierarchy) UpgradePartialModel(file, guid);
            if (file.DeferredPrefabRoot != null) file.DeferredPrefabRoot.EnsurePrefabHydrated();
            if (file.UnloadedObjects is { Count: > 0 })
                foreach (var unloadedId in new List<long>(file.UnloadedObjects.Keys))
                    ReloadUnloadedObject(file, unloadedId);
            if (file.DomainEvictedSubAssets is { Count: > 0 })
                ReloadDomainEvictedSubAssets(file);
            var list = new List<Object>();
            if (file.MainObject != null) list.Add(Reloaded(file.MainObject));
            foreach (var o in file.Objects.Values)
                if (o != file.MainObject && (hierarchy || !(o is Component) && !(o is GameObject))
                    && (file.SourceObjects == null || !file.SourceObjects.Contains(o))) list.Add(Reloaded(o));
            return list;
        }

        /// <summary>A model's hidden `__preview__&lt;take&gt;` clip: listed by
        /// AssetDatabase.LoadAllAssetsAtPath, not by Resources or LoadAllAssetRepresentationsAtPath
        /// (measured, tests/projects/modelclips).</summary>
        internal static bool IsTakePreview(Object o) =>
            o is AnimationClip && (o.HideFlagsNoThrow & HideFlags.HideInHierarchy) != 0;

        /// <summary>Built-in resources by the references that named them (a saved file names them alike).</summary>
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Object, Tuple<string, long>> s_Builtins =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Object, Tuple<string, long>>();

        internal static Object Builtin(Object o, string guid, long fileId)
        {
            if (o is not null) s_Builtins.AddOrUpdate(o, Tuple.Create(guid.ToLowerInvariant(), fileId));
            return o;
        }

        internal static bool IsBuiltin(Object o) => o is not null && s_Builtins.TryGetValue(o, out _);

        /// <summary>Where each loaded asset object is, for writing many references at once (a
        /// save): backed directly by <c>s_LocationsById</c> so construction is O(1) and assets
        /// loaded mid-save are immediately visible, with per-GUID reference types cached.</summary>
        internal sealed class Locations
        {
            readonly Dictionary<string, int> m_Types = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            internal Locations() { }

            /// <summary>The object's reference: its file id, GUID and reference type (0 a built-in
            /// resource, 2 a YAML native asset, 3 a prefab or imported asset).</summary>
            internal bool TryGet(Object o, out string guid, out long fileId, out int type)
            {
                if ((object)o == null)
                {
                    (guid, fileId, type) = (null, 0, 0);
                    return false;
                }
                if (s_Builtins.TryGetValue(o, out var builtin))
                {
                    (guid, fileId, type) = (builtin.Item1, builtin.Item2, 0);
                    return true;
                }
                bool found = false;
                (string Guid, long FileId) at = default;
                if (s_LocationsById.TryGetValue(o.m_InstanceID, out var primary)
                    && s_Objects.TryGetValue(primary, out var registered)
                    && ReferenceEquals(registered, o))
                {
                    at = primary;
                    found = true;
                }
                else if (s_LocationIdCollisions.TryGetValue(o.m_InstanceID, out var collisions))
                {
                    for (int i = 0; i < collisions.Count; i++)
                    {
                        var candidate = collisions[i];
                        if (s_Objects.TryGetValue(candidate, out var cObj) && ReferenceEquals(cObj, o))
                        {
                            at = candidate;
                            found = true;
                            break;
                        }
                    }
                }
                if (!found)
                {
                    (guid, fileId, type) = (null, 0, 0);
                    return false;
                }
                (guid, fileId) = at;
                if (!m_Types.TryGetValue(guid, out type))
                {
                    type = TryInfo(guid, out var info) ? (info?.Kind == "yaml" ? 2 : 3) : 2;
                    m_Types[guid] = type;
                }
                return true;
            }
        }

        /// <summary>Where a loaded asset object comes from.</summary>
        internal static bool TryGetLocation(Object obj, out string guid, out long fileId)
        {
            if ((object)obj == null)
            {
                guid = null;
                fileId = 0;
                return false;
            }
            if (s_Builtins.TryGetValue(obj, out var builtin))
            {
                (guid, fileId) = (builtin.Item1, builtin.Item2);
                return true;
            }
            if (s_LocationsById.TryGetValue(obj.m_InstanceID, out var loc))
            {
                (guid, fileId) = loc;
                return true;
            }
            guid = null;
            fileId = 0;
            return false;
        }

        /// <summary>Whether the asset's file was loaded (imported) already.</summary>
        internal static bool IsLoaded(string guid) => s_Files.ContainsKey(guid);

        /// <summary>The GUID of a loaded file by its project path (null: none loaded there).</summary>
        internal static string LoadedGuidAt(string path)
        {
            foreach (var pair in s_Files)
                if (pair.Value != null && string.Equals(pair.Value.Path, path, StringComparison.Ordinal)) return pair.Key;
            return null;
        }

        internal static string PathOf(string guid) => s_Files.TryGetValue(guid, out var f) && f != null ? f.Path : null;

        /// <summary>The cached main object of a loaded file, without clearing lazy unload state.</summary>
        internal static Object LoadedMainObject(string guid) =>
            !string.IsNullOrEmpty(guid) && s_Files.TryGetValue(guid, out var f) && f != null && f.MainObject != null ? f.MainObject : null;

        /// <summary>Whether the asset's file has been read and its main object is still alive (not
        /// unloaded or destroyed).</summary>
        internal static bool IsMainLoaded(string guid) =>
            s_Files.TryGetValue(guid, out var f)
            && f != null
            && f.MainObject != null
            && !(Compat.AssetDbHelpersMeasured && f.MainObject is TextAsset { Unloaded: true })
            && !(Compat.UnloadAssetKindsMeasured && f.MainObject.IsAssetUnloaded);

        /// <summary>The assets imported (or imported again) since Unbound started: an import of
        /// one of them is Play mode's, its messages Play mode's too; any other asset the Editor
        /// imported before Play mode (see Log.EarlierImport).</summary>
        static readonly HashSet<string> s_ImportedInSession = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal static void ImportedInSession(string guid)
        {
            if (!string.IsNullOrEmpty(guid)) s_ImportedInSession.Add(guid);
        }

        static IDisposable ImportMessages(string guid) => Unbound.Runtime.Log.EarlierImport(!s_ImportedInSession.Contains(guid));

        /// <summary>The errors the import of the model <paramref name="guid"/> logs, between its
        /// preprocessors and its postprocessors: a file whose content does not read logs the
        /// Editor's error, naming the file under the directory the project is seen in, and imports
        /// as an empty root (matches the Unity 6000.0.71f1 Editor, tests/projects/brokenmodel).</summary>
        static void LogModelImportErrors(string guid)
        {
            var root = System.IO.Path.GetDirectoryName(Application.dataPath);
            using var answer = JsonDocument.Parse(Native.Call("model-messages",
                "{\"guid\":\"" + System.Text.Json.JsonEncodedText.Encode(guid ?? "") + "\",\"root\":\"" + System.Text.Json.JsonEncodedText.Encode(root ?? "") + "\"}"));
            // An importer's message: the engine's, not Debug.unityLogger's (the route componentlogs
            // measured for the engine's diagnostics; an import message's stack is not measured).
            foreach (var error in answer.RootElement.GetProperty("errors").EnumerateArray())
                Unbound.Runtime.Log.Engine(LogType.Error, error.GetString(), null);
        }

        /// <summary>The files loaded now.</summary>
        internal static List<LoadedFile> LoadedFiles() => new List<LoadedFile>(s_Files.Values);

        /// <summary>The loaded file of a GUID, without loading it (null: not loaded).</summary>
        internal static LoadedFile LoadedOrNull(string guid) => guid != null && s_Files.TryGetValue(guid, out var f) ? f : null;

        internal static bool IsFileLoaded(string guid) => !string.IsNullOrEmpty(guid) && s_Files.ContainsKey(guid);

        static int s_PrefetchDepth;

        internal static int PrefetchDepth => s_PrefetchDepth;

        internal static void EnterPrefetchScope() => s_PrefetchDepth++;

        internal static void ExitPrefetchScope(ulong generation)
        {
            if (s_PrefetchDepth > 0) s_PrefetchDepth--;
            if (generation != 0 && Native.IsReady) Native.ClearScenePrefetch(generation);
        }

        internal static bool s_AllowDeferredPrefabsForTests;

        static bool DeferredPrefabHydrationActive =>
            s_AllowDeferredPrefabsForTests
            || (Application.IsPlayingRuntime && !Application.isEditor);

        static bool TryCreateDeferredPrefabRoot(string guid, long fileId, Type expected, out GameObject stub)
        {
            stub = null;
            if (!DeferredPrefabHydrationActive) return false;
            if (expected != null && expected != typeof(GameObject) && expected != typeof(Object))
                return false;
            if (EditorHooks.Current.HasHierarchyPostprocessors(false))
                return false;
            if (s_InImportCallbacks.Contains(guid) || s_Loading.Contains(guid))
                return false;
            if (!TryInfoCore(guid, out var info, out _) || info == null)
                return false;
            if (info.Kind == "scripted" && !EditorHooks.Current.ImportsScriptedAsset(info.Importer, info.ImporterFileId, info.Path, info.ImporterOverride))
                info = info.WithKind(info.ListedKind);
            if (info.Kind != "prefab" || info.MainFileId == 0 || fileId != info.MainFileId)
                return false;
            if (EditorHooks.Current.IsRecordingScriptedArtifacts && !string.IsNullOrEmpty(guid))
                EditorHooks.Current.RecordObservedScriptedAsset(guid);

            string rootName = !string.IsNullOrEmpty(info.MainName)
                ? info.MainName
                : (!string.IsNullOrEmpty(info.Path) ? System.IO.Path.GetFileNameWithoutExtension(info.Path) : "");
            using (ObjectRegistry.AsAssets())
            {
                stub = new GameObject(rootName, bare: true)
                {
                    m_IsPrefabAsset = true,
                    IsPersistentAsset = true,
                };
            }
            stub.MarkDeferredPrefab(guid);
            var file = new LoadedFile
            {
                Path = info.Path,
                Guid = guid,
                MainFileId = fileId,
                MainObject = stub,
                DeferredPrefabRoot = stub,
            };
            file.Objects[fileId] = stub;
            RegisterObject(guid, fileId, stub);
            s_Files[guid] = file;
            return true;
        }

        internal static void HydrateDeferredPrefab(string guid, GameObject stub)
        {
            if (string.IsNullOrEmpty(guid) || stub == null) return;
            if (!s_Files.TryGetValue(guid, out var file) || file == null) return;
            if (!ReferenceEquals(file.DeferredPrefabRoot, stub)) return;
            if (!s_Loading.Add(guid)) return;
            file.DeferredPrefabRoot = null;
            stub.ClearDeferredPrefabMarker();
            bool read = false;
            try
            {
                var existing = new Dictionary<long, Object>(1) { [file.MainFileId] = stub };
                var documents = Native.LoadDocuments(guid);
                void PublishHydrated(LoadedFile f)
                {
                    f.Guid = guid;
                    f.Path = file.Path;
                    foreach (var pair in f.Objects)
                        if (!existing.ContainsKey(pair.Key))
                            RegisterObject(guid, pair.Key, pair.Value);
                    RecordFileRoles(f);
                }
                ObjectGraphBuilder.Build(
                    documents,
                    file.Path,
                    guid,
                    ObjectGraphBuilder.Kind.PrefabAsset,
                    null,
                    PublishHydrated,
                    deferScriptableCallbacks: true,
                    targetFile: file,
                    existingObjects: existing);
                foreach (var pair in file.Objects)
                {
                    if (!existing.ContainsKey(pair.Key))
                        RegisterObject(guid, pair.Key, pair.Value);
                    pair.Value.m_InNativeFile = false;
                    if (string.IsNullOrEmpty(pair.Value.m_Name) && pair.Value == file.MainObject && !EditorHooks.Current.IsDefaultAsset(pair.Value))
                        pair.Value.m_Name = System.IO.Path.GetFileNameWithoutExtension(file.Path);
                }
                RecordFileRoles(file);
                RunPostLoadCallbacks(file, "prefab", runDeferredScriptableCallbacks: true);
                read = true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: hydrating deferred prefab '{file.Path}': {e.Message}");
            }
            finally
            {
                if (stub.m_Transform == null && !stub.m_Destroyed)
                    stub.AddTransform(typeof(Transform));
                s_Loading.Remove(guid);
                if (s_WhenLoaded.Remove(guid, out var pending) && read)
                    foreach (var action in pending)
                    {
                        try { action(); }
                        catch (Exception e) { Debug.LogException(e); }
                    }
                if (read) NotifyFileRead(file);
            }
        }

        static bool IsStandaloneModelClass(int classId) =>
            classId == 21 || classId == 43 || classId == 74;

        static bool IsStandaloneModelSubAssetRequest(Type expected, long fileId, long mainFileId)
        {
            if (fileId == 0 || (mainFileId != 0 && fileId == mainFileId)) return false;
            if (expected == null || expected == typeof(Object)) return true;
            return expected == typeof(Mesh)
                || expected == typeof(AnimationClip)
                || expected == typeof(Motion)
                || expected == typeof(Material);
        }

        static bool IsLocalNonNullRef(ObjectRef reference, string fileGuid) =>
            !reference.IsNull && (reference.IsLocal || string.Equals(reference.Guid, fileGuid, StringComparison.OrdinalIgnoreCase));

        static bool IsStandaloneModelDoc(YDocument doc, string fileGuid)
        {
            if (doc == null || doc.Stripped || !IsStandaloneModelClass(doc.ClassId))
                return false;
            if (doc.ClassId == 74)
            {
                // Humanoid clips with an inline clip avatar or a local avatar reference require
                // the model's GameObject/Transform hierarchy to build their AvatarConstant.
                if (doc.Body.Get("m_UnboundClipAvatar") != null)
                    return false;
                if (IsLocalNonNullRef(doc.Body.Ref("m_UnboundHumanAvatar"), fileGuid))
                    return false;
                if (doc.Body.Get("m_AnimationClipSettings") is YNode settings)
                {
                    var additiveRef = settings.Ref("m_AdditiveReferencePoseClip");
                    if (IsLocalNonNullRef(additiveRef, fileGuid) && additiveRef.FileId != doc.FileId)
                        return false;
                }
            }
            return true;
        }

        static bool TryLoadSelectiveModelSubAsset(string guid, long fileId, Type expected, out Object asset)
        {
            asset = null;
            if (Importers.ContainsKey("model") || EditorHooks.Current.HasHierarchyPostprocessors(true))
                return false;
            if (s_InImportCallbacks.Contains(guid) || s_Loading.Contains(guid))
                return false;
            if (!TryInfoCore(guid, out var info, out _) || info == null)
                return false;
            if (info.Kind == "scripted" && !EditorHooks.Current.ImportsScriptedAsset(info.Importer, info.ImporterFileId, info.Path, info.ImporterOverride))
                info = info.WithKind(info.ListedKind);
            if (info.Kind != "model" || !IsStandaloneModelSubAssetRequest(expected, fileId, info.MainFileId))
                return false;
            if (EditorHooks.Current.IsRecordingScriptedArtifacts && !string.IsNullOrEmpty(guid))
                EditorHooks.Current.RecordObservedScriptedAsset(guid);

            if (!s_Loading.Add(guid)) return false;
            bool holdingLoading = true;
            try
            {
                using (ImportMessages(guid))
                {
                    EditorHooks.Current.EnsureAssetPreprocessed(info.Path, "model", guid);
                    var doc = Native.TryLoadSingleDocument(guid, fileId);
                    if (!IsStandaloneModelDoc(doc, guid))
                        return false;
                    LogModelImportErrors(guid);
                    var file = new LoadedFile
                    {
                        Path = info.Path,
                        Guid = guid,
                        MainFileId = info.MainFileId,
                        HasDeferredModelHierarchy = true,
                    };
                    asset = CreateStandaloneModelAsset(file, guid, doc);
                    if ((object)asset == null)
                        return false;
                    s_Files[guid] = file;
                    // Release s_Loading before ReadAsset so any local reference that requires
                    // UpgradePartialModel can hydrate the model hierarchy instead of bailing out.
                    s_Loading.Remove(guid);
                    holdingLoading = false;
                    ReadStandaloneModelAsset(file, asset, doc);
                    if (file.HasDeferredModelHierarchy)
                    {
                        EditorHooks.Current.EndAssetPostprocessSession(info.Path);
                        if (s_WhenLoaded.Remove(guid, out var pending))
                            foreach (var action in pending)
                            {
                                try { action(); }
                                catch (Exception e) { Debug.LogException(e); }
                            }
                    }
                    NotifyFileRead(file);
                    return true;
                }
            }
            finally
            {
                if (holdingLoading) s_Loading.Remove(guid);
            }
        }

        static Object CreateStandaloneModelAsset(LoadedFile file, string guid, YDocument doc)
        {
            Object asset;
            using (ObjectRegistry.AsAssets())
                asset = ObjectGraphBuilder.CreateAsset(doc, guid, ObjectGraphBuilder.Kind.PrefabAsset);
            if ((object)asset == null) return null;
            asset.IsPersistentAsset = true;
            file.Objects[doc.FileId] = asset;
            RegisterObject(guid, doc.FileId, asset);
            return asset;
        }

        static void ReadStandaloneModelAsset(LoadedFile file, Object asset, YDocument doc)
        {
            try
            {
                ObjectGraphBuilder.ReadAsset(asset, doc, file);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: reading {doc.TypeName} {doc.FileId} in {file.Path}: {e}");
            }
            if (asset is Material)
                EditorHooks.Current.UsePipelineDefaultModelMaterial(file);
            RecordFileRoles(file);
        }

        internal static Object ResolveDeferredModelObject(LoadedFile file, long fileId, Type expected)
        {
            if (file == null || !file.HasDeferredModelHierarchy || string.IsNullOrEmpty(file.Guid))
                return null;
            if (file.Objects.TryGetValue(fileId, out var already))
                return already;
            if (IsStandaloneModelSubAssetRequest(expected, fileId, file.MainFileId))
            {
                var doc = Native.TryLoadSingleDocument(file.Guid, fileId);
                if (IsStandaloneModelDoc(doc, file.Guid))
                {
                    Object created;
                    using (ImportMessages(file.Guid))
                    {
                        created = CreateStandaloneModelAsset(file, file.Guid, doc);
                        if ((object)created != null)
                            ReadStandaloneModelAsset(file, created, doc);
                    }
                    if ((object)created != null)
                    {
                        NotifyFileRead(file);
                        return created;
                    }
                }
            }
            UpgradePartialModel(file, file.Guid);
            return file.Objects.TryGetValue(fileId, out var obj) ? obj : null;
        }

        internal static void UpgradePartialModel(LoadedFile file, string guid)
        {
            if (file == null || !file.HasDeferredModelHierarchy || string.IsNullOrEmpty(guid)) return;
            if (!s_Loading.Add(guid)) return;
            file.HasDeferredModelHierarchy = false;
            bool read = false;
            try
            {
                var existing = new Dictionary<long, Object>(file.Objects);
                using (ImportMessages(guid))
                {
                    var documents = Native.LoadDocuments(guid);
                    void PublishUpgraded(LoadedFile f)
                    {
                        f.Guid = guid;
                        foreach (var pair in f.Objects)
                            if (!existing.ContainsKey(pair.Key))
                                RegisterObject(guid, pair.Key, pair.Value);
                        RecordFileRoles(f);
                    }
                    ObjectGraphBuilder.Build(
                        documents,
                        file.Path,
                        guid,
                        ObjectGraphBuilder.Kind.PrefabAsset,
                        null,
                        PublishUpgraded,
                        deferScriptableCallbacks: false,
                        targetFile: file,
                        existingObjects: existing);
                    EditorHooks.Current.UsePipelineDefaultModelMaterial(file);
                    EditorHooks.Current.EndAssetPostprocessSession(file.Path);
                }
                foreach (var pair in file.Objects)
                {
                    if (!existing.ContainsKey(pair.Key))
                        RegisterObject(guid, pair.Key, pair.Value);
                    pair.Value.m_InNativeFile = false;
                    if (string.IsNullOrEmpty(pair.Value.m_Name) && pair.Value == file.MainObject && !EditorHooks.Current.IsDefaultAsset(pair.Value))
                        pair.Value.m_Name = System.IO.Path.GetFileNameWithoutExtension(file.Path);
                }
                RecordFileRoles(file);
                read = true;
            }
            finally
            {
                s_Loading.Remove(guid);
                if (s_WhenLoaded.Remove(guid, out var pending) && read)
                    foreach (var action in pending)
                    {
                        try { action(); }
                        catch (Exception e) { Debug.LogException(e); }
                    }
                if (read) NotifyFileRead(file);
            }
        }

        internal static LoadedFile LoadFile(string guid)
        {
            if (EditorHooks.Current.IsRecordingScriptedArtifacts && !string.IsNullOrEmpty(guid))
                EditorHooks.Current.RecordObservedScriptedAsset(guid);
            if (s_Files.TryGetValue(guid, out var loaded)) return loaded;
            // An import's own postprocessors loading the asset: the Editor's first import has no
            // artifact to give yet (ShaderGraph's OnPreprocessAsset asks, expecting null), and the
            // asset is not imported from inside its own callbacks.
            if (s_InImportCallbacks.Contains(guid)) return null;
            if (!s_Loading.Add(guid))
            {
                if (s_ReadingForPostprocessors.Contains(guid))
                    Debug.LogError($"Unbound: asset {guid} is referenced by a prefab it nests while its postprocessors' import reads it; the reference is empty (not supported yet).");
                else
                    Debug.LogError($"Unbound: asset {guid} references itself while loading.");
                return null;
            }
            bool read = false;
            ulong assetPrefetchGen = 0;
            bool enteredAssetPrefetch = false;
            try
            {
                AssetInfo info;
                if (!TryInfoCore(guid, out info, out var infoError))
                {
                    if (infoError != null && !IsMissingAssetInfoError(infoError))
                        Debug.LogWarning($"Unbound: asset {guid}: {infoError}");
                    s_Files[guid] = null;
                    return null;
                }
                if (info == null)
                {
                    s_Files[guid] = null;
                    return null;
                }
                // A .meta naming a ScriptedImporter that does not import the file: the
                // extension's own importer imports it (ScriptedImports.ImportsAsset).
                // Clone before overriding Kind so the cached AssetInfo stays immutable.
                if (info.Kind == "scripted" && !EditorHooks.Current.ImportsScriptedAsset(info.Importer, info.ImporterFileId, info.Path, info.ImporterOverride))
                    info = info.WithKind(info.ListedKind);
                if (Application.isPlaying
                    && Native.IsReady
                    && s_PrefetchDepth == 0
                    && (info.Kind == "prefab" || info.Kind == "yaml"))
                {
                    assetPrefetchGen = Native.PrefetchAsset(guid);
                    EnterPrefetchScope();
                    enteredAssetPrefetch = true;
                }
                LoadedFile file = null;
                // Published as soon as its objects exist, so cyclic references between assets
                // resolve (to objects whose data is read right after).
                void Publish(LoadedFile f)
                {
                    if (info.Kind == "yaml" && info.MainFileId != 0 && f.Objects.TryGetValue(info.MainFileId, out var main)) f.MainObject = main;
                    f.Guid = guid;
                    f.Path = info.Path;
                    foreach (var pair in f.Objects) RegisterObject(guid, pair.Key, pair.Value);
                    RecordFileRoles(f);
                    s_Files[guid] = f;
                }
                switch (info.Kind)
                {
                    case "prefab":
                    case "model":
                    if (info.Kind == "model" && Importers.TryGetValue("model", out var modelImporter))
                    {
                        try
                        {
                            using (ImportMessages(guid))
                                file = modelImporter(info);
                        }
                        catch (Exception e)
                        {
                            Debug.LogWarning($"Unbound: importing {info.Path}: {e.Message}");
                        }
                        break;
                    }
                    using (info.Kind == "model" ? ImportMessages(guid) : null)
                    {
                        bool model = info.Kind == "model";
                        if (model) EditorHooks.Current.EnsureAssetPreprocessed(info.Path, "model", guid);
                        // A model is the prefab it imports to (the native side makes its documents).
                        // When postprocessors change this kind of import, they get the documents
                        // without their changes and run on the objects.
                        bool postprocessed = EditorHooks.Current.HasHierarchyPostprocessors(model);
                        List<YDocument> documents;
                        // While its documents are read (the prefabs it nests imported on the way),
                        // the asset has no objects a reference could take.
                        if (postprocessed) s_ReadingForPostprocessors.Add(guid);
                        try { documents = Native.LoadDocuments(postprocessed ? "raw:" + guid : guid); }
                        finally { s_ReadingForPostprocessors.Remove(guid); }
                        if (model) LogModelImportErrors(guid);
                        using (postprocessed && model ? EditorHooks.Current.DeferModelMaterialImport(info.Path) : null)
                            file = ObjectGraphBuilder.Build(documents, info.Path, guid, ObjectGraphBuilder.Kind.PrefabAsset, null, Publish, deferScriptableCallbacks: !model);
                        if (model) EditorHooks.Current.UsePipelineDefaultModelMaterial(file);
                        // A prefab's postprocessors are its import's too (a model's whole load is).
                        using (model ? null : ImportMessages(guid))
                        {
                            if (postprocessed) EditorHooks.Current.RunHierarchyPostprocessors(file, model);
                            else
                            {
                                if (!model) EditorHooks.Current.EnsureAssetPreprocessed(info.Path, "prefab", guid);
                                EditorHooks.Current.EndAssetPostprocessSession(info.Path);
                            }
                        }
                        break;
                    }
                    case "yaml":
                        file = ObjectGraphBuilder.Build(Native.LoadDocuments(guid), info.Path, guid, ObjectGraphBuilder.Kind.Asset, null, Publish, deferScriptableCallbacks: true);
                        if (info.MainFileId != 0 && file.Objects.TryGetValue(info.MainFileId, out var main)) file.MainObject = main;
                        // A sprite atlas v2 is referenced by the object its importer makes, named
                        // after the asset file even when SpriteAtlasAsset.m_Name differs.
                        if (file.MainObject is UnityEngine.U2D.SpriteAtlas atlas)
                        {
                            if (atlas.IsFromImporter)
                            {
                                atlas.m_Name = System.IO.Path.GetFileNameWithoutExtension(info.Path);
                                atlas.Import(guid);
                            }
                            file.Objects[UnityEngine.U2D.SpriteAtlas.ImportedFileId] = atlas;
                        }
                        break;
                    case "sico":
                        try
                        {
                            var sicoBytes = !string.IsNullOrEmpty(info.File) && System.IO.File.Exists(info.File)
                                ? System.IO.File.ReadAllBytes(info.File)
                                : null;
                            if (sicoBytes == null)
                            {
                                Debug.LogWarning($"Unbound: baked scripted artifact '{info.Path}' is missing at '{info.File}'.");
                            }
                            else if (!ScriptedArtifactReader.TryDeserialize(sicoBytes, info.Path, guid, out file, out var sicoErr, Publish))
                            {
                                Debug.LogWarning($"Unbound: loading baked scripted artifact '{info.Path}': {sicoErr}");
                            }
                        }
                        catch (Exception e)
                        {
                            Debug.LogWarning($"Unbound: loading baked scripted artifact '{info.Path}': {e.Message}");
                        }
                        break;
                    case "vfx":
                        // A graph's models look their asset up while they load and compile.
                        try
                        {
                            file = EditorHooks.Current.ImportVisualEffect(info, Publish);
                        }
                        catch (Exception e)
                        {
                            Debug.LogWarning($"Unbound: importing {info.Path}: {e.Message}");
                        }
                        break;
                    default:
                        if (Importers.TryGetValue(info.Kind ?? "", out var importer))
                        {
                            try
                            {
                                using (ImportMessages(guid))
                                    file = importer(info);
                            }
                            catch (Exception e)
                            {
                                Debug.LogWarning($"Unbound: importing {info.Path}: {e.Message}");
                            }
                        }
                        else
                        {
                            Debug.LogWarning($"Unbound: assets of kind '{info.Kind}' are not supported yet ({info.Path}).");
                        }
                        break;
                }
                if (file != null)
                {
                    file.Guid = guid;
                    file.Path = info.Path;
                    bool native = info.Kind == "yaml";
                    foreach (var pair in file.Objects)
                    {
                        RegisterObject(guid, pair.Key, pair.Value);
                        pair.Value.m_InNativeFile = native;
                        // A DefaultAsset is named by its importer (a managed plug-in's has no name).
                        if (string.IsNullOrEmpty(pair.Value.m_Name) && pair.Value == file.MainObject && !EditorHooks.Current.IsDefaultAsset(pair.Value))
                            pair.Value.m_Name = System.IO.Path.GetFileNameWithoutExtension(info.Path);
                    }
                    RecordFileRoles(file);
                }
                s_Files[guid] = file;
                RunPostLoadCallbacks(file, info.Kind, runDeferredScriptableCallbacks: info.Kind == "prefab" || info.Kind == "yaml");
                read = true;
                return file;
            }
            finally
            {
                if (enteredAssetPrefetch) ExitPrefetchScope(assetPrefetchGen);
                s_Loading.Remove(guid);
                // What waited for the file runs once it is read whole (not after a failed read);
                // one that fails does not keep the others from running.
                if (s_WhenLoaded.Remove(guid, out var pending) && read)
                    foreach (var action in pending)
                    {
                        try { action(); }
                        catch (Exception e) { Debug.LogException(e); }
                    }
                if (read && s_Files.TryGetValue(guid, out var done) && done != null) NotifyFileRead(done);
            }
        }

        internal static void RunPostLoadCallbacks(LoadedFile file, string kind, bool runDeferredScriptableCallbacks = false)
        {
            if (file != null && IsSuppressingLoadCallbacks(file.Guid)) return;
            // As the Editor: the materials of a loaded material or prefab file are validated by
            // their shaders' editors (a model's, as it imports: ModelMaterialImport).
            if (kind == "prefab" || kind == "yaml")
                EditorHooks.Current.ValidateLoadedMaterials(file);
            // As the Editor: a loaded asset's behaviours and scriptable objects get OnValidate
            // before each ScriptableObject's Awake/OnEnable (matches the Unity 6000.0.71f1 Editor,
            // tests/projects/scriptableloadorder); what they mark dirty in the file is no change
            // (tests/projects/urprendererwrites, also a prefab's behaviour).
            if (file != null && (kind == "prefab" || kind == "yaml"))
            {
                var objects = new List<Object>(file.Objects.Values);
                EditorHooks.Current.RunAssetLoadCallbacks(objects, () =>
                {
                    foreach (var o in objects)
                    {
                        if (o == null || o.m_Destroyed) continue;
                        ScriptMessages.Validate(o);
                        if (runDeferredScriptableCallbacks && o is ScriptableObject so && !so.m_Destroyed)
                            so.RunCreationCallbacks();
                    }
                });
            }
        }

        internal static void NotifyFileRead(LoadedFile done)
        {
            if (done != null && !IsSuppressingLoadCallbacks(done.Guid)) FileRead?.Invoke(done);
        }

        /// <summary>Told of each file once it is read whole, its load's own work done
        /// (UnityEditor.EditorInitialization: the dirtiness a load gives its objects is not a change).</summary>
        internal static Action<LoadedFile> FileRead;

        /// <summary>Actions waiting for a file being loaded to be read whole, by its GUID.</summary>
        static readonly Dictionary<string, List<Action>> s_WhenLoaded = new Dictionary<string, List<Action>>();

        /// <summary>When the file of <paramref name="asset"/> is still being read (an asset that
        /// references, through other assets, back into the file being loaded), runs
        /// <paramref name="action"/> once it is read whole and answers true; false, running
        /// nothing, for an asset already read (or not from a file).</summary>
        internal static bool WhenLoaded(Object asset, Action action)
        {
            if (!TryGetLocation(asset, out var guid, out _) || !s_Loading.Contains(guid)) return false;
            if (!s_WhenLoaded.TryGetValue(guid, out var pending)) s_WhenLoaded[guid] = pending = new List<Action>();
            pending.Add(action);
            return true;
        }

        /// <summary>
        /// Resources.UnloadAsset of a loaded asset. On 6000.0.71f1 (<see cref="Compat.UnloadAssetKindsMeasured"/>,
        /// tests/projects/unloadassetkinds, tests/projects/materialalias, tests/projects/droppedparams):
        /// ScriptableObjects (alone or sharing a file) are destroyed and removed from their file without
        /// disturbing siblings, keeping their stable instance ID so later loads recreate them from disk;
        /// non-ScriptableObject assets (Material alone or in a shared file, serialized or imported
        /// Texture2D, Cubemap, Texture2DArray, Texture3D, CubemapArray, Sprite, Font, Shader,
        /// ComputeShader, AnimationClip, AudioClip) revert their shared state from disk/import, hide
        /// from FindObjectsOfTypeAll until reloaded, and give later loads a new wrapper aliasing the
        /// same identity and state. Meshes and TextAssets retain their unmeasured reload/lazy-unload
        /// paths; other release families retain the earlier unmeasured fallbacks.
        /// </summary>
        internal static bool Unload(Object asset)
        {
            string guid = null;
            long fileId = 0;
            Object canonical = null;
            if ((object)asset != null
                && s_LocationsById.TryGetValue(asset.m_InstanceID, out var loc)
                && s_Objects.TryGetValue(loc, out var found)
                && found == asset)
            {
                (guid, fileId) = loc;
                canonical = found;
            }
            if (guid == null || canonical == null || !s_Files.TryGetValue(guid, out var file) || file == null) return false;
            bool aloneInFile = !file.HasDeferredModelHierarchy
                && file.Objects.Count == 1
                && (file.UnloadedObjects == null || file.UnloadedObjects.Count == 0);
            switch (canonical)
            {
                case ScriptableObject when aloneInFile:
                    Invalidate(guid, invalidateArtifactCache: false);
                    DestroyWhileUnloading(canonical);
                    return true;
                case ScriptableObject when Compat.UnloadAssetKindsMeasured:
                    if (ReferenceEquals(file.MainObject, canonical))
                    {
                        file.MainFileId = fileId;
                        file.MainObject = null;
                    }
                    file.Objects.Remove(fileId);
                    RemoveCachedObject((guid, fileId));
                    (file.UnloadedObjects ??= new Dictionary<long, Type>())[fileId] = canonical.GetType();
                    DestroyWhileUnloading(canonical);
                    return true;
                // Only a material alone in its file on unmeasured releases: reading a shared file
                // again would build and destroy fresh copies of its siblings. On 6000.0, shared-file
                // materials read only their own document against the live file resolver.
                case Material material when aloneInFile:
                    var saved = ReadAgain(guid, fileId) as Material;
                    if (saved == null) return false;
                    material.RevertTo(saved);
                    FinalizeUnloadWrapper(material, guid, fileId, file,
                        createWrapper: Compat.MaterialReloadWrappersMeasured,
                        hideUntilReload: Compat.UnloadAssetKindsMeasured);
                    return true;
                case Material material when Compat.UnloadAssetKindsMeasured:
                    if (!ReloadMaterialDocument(material, guid, fileId, file)) return false;
                    FinalizeUnloadWrapper(material, guid, fileId, file, createWrapper: true, hideUntilReload: true);
                    return true;
                case Texture2D texture:
                    if (texture.IsImported)
                    {
                        if (!texture.ReloadImported()) return false;
                        if (Compat.UnloadAssetKindsMeasured)
                        {
                            if (!string.IsNullOrEmpty(file.Path))
                                texture.m_Name = System.IO.Path.GetFileNameWithoutExtension(file.Path);
                            texture.SetHideFlagsQuietly(HideFlags.NotEditable);
                            FinalizeUnloadWrapper(texture, guid, fileId, file, createWrapper: true, hideUntilReload: true);
                        }
                        return true;
                    }
                    if (!Compat.UnloadAssetKindsMeasured) return false;
                    if (!TryFindDocument(guid, fileId, file, 28, out var texDoc)) return false;
                    texture.ReadSerialized(texDoc.Body, file);
                    RestoreDocumentMetadata(texture, texDoc.Body, file);
                    FinalizeUnloadWrapper(texture, guid, fileId, file, createWrapper: true, hideUntilReload: true);
                    return true;
                case Cubemap cubemap when Compat.UnloadAssetKindsMeasured:
                    if (cubemap.m_ImportedFrom != null)
                    {
                        if (!cubemap.ReloadImported()) return false;
                        if (!string.IsNullOrEmpty(file.Path))
                            cubemap.m_Name = System.IO.Path.GetFileNameWithoutExtension(file.Path);
                        cubemap.SetHideFlagsQuietly(Compat.AssetCloneResourcesMeasured ? HideFlags.NotEditable : HideFlags.None);
                        FinalizeUnloadWrapper(cubemap, guid, fileId, file, createWrapper: true, hideUntilReload: true);
                        return true;
                    }
                    if (!TryFindDocument(guid, fileId, file, 89, out var cubeDoc)) return false;
                    cubemap.ReadSerialized(cubeDoc.Body, file);
                    RestoreDocumentMetadata(cubemap, cubeDoc.Body, file);
                    FinalizeUnloadWrapper(cubemap, guid, fileId, file, createWrapper: true, hideUntilReload: true);
                    return true;
                case Texture2DArray array when Compat.UnloadAssetKindsMeasured:
                    if (array.m_ImportedFrom != null)
                    {
                        if (!array.ReloadImported()) return false;
                        if (!string.IsNullOrEmpty(file.Path))
                            array.m_Name = System.IO.Path.GetFileNameWithoutExtension(file.Path);
                        array.SetHideFlagsQuietly(HideFlags.None);
                        FinalizeUnloadWrapper(array, guid, fileId, file, createWrapper: true, hideUntilReload: true);
                        return true;
                    }
                    if (!TryFindDocument(guid, fileId, file, 187, out var arrDoc)) return false;
                    array.ReadSerialized(arrDoc.Body, file);
                    RestoreDocumentMetadata(array, arrDoc.Body, file);
                    FinalizeUnloadWrapper(array, guid, fileId, file, createWrapper: true, hideUntilReload: true);
                    return true;
                case Texture3D volume when Compat.UnloadAssetKindsMeasured:
                    if (volume.m_ImportedFrom != null)
                    {
                        if (!volume.ReloadImported()) return false;
                        if (!string.IsNullOrEmpty(file.Path))
                            volume.m_Name = System.IO.Path.GetFileNameWithoutExtension(file.Path);
                        volume.SetHideFlagsQuietly(HideFlags.None);
                        FinalizeUnloadWrapper(volume, guid, fileId, file, createWrapper: true, hideUntilReload: true);
                        return true;
                    }
                    if (!TryFindDocument(guid, fileId, file, 117, out var volDoc)) return false;
                    volume.ReadSerialized(volDoc.Body, file);
                    RestoreDocumentMetadata(volume, volDoc.Body, file);
                    FinalizeUnloadWrapper(volume, guid, fileId, file, createWrapper: true, hideUntilReload: true);
                    return true;
                case CubemapArray cubeArray when Compat.UnloadAssetKindsMeasured:
                    if (!TryFindDocument(guid, fileId, file, 188, out var cubeArrDoc)) return false;
                    cubeArray.ReadSerialized(cubeArrDoc.Body, file);
                    RestoreDocumentMetadata(cubeArray, cubeArrDoc.Body, file);
                    FinalizeUnloadWrapper(cubeArray, guid, fileId, file, createWrapper: true, hideUntilReload: true);
                    return true;
                case Sprite sprite when Compat.UnloadAssetKindsMeasured:
                    if (!ReloadSprite(sprite, guid, fileId, file)) return false;
                    FinalizeUnloadWrapper(sprite, guid, fileId, file, createWrapper: true, hideUntilReload: true);
                    return true;
                case Font font when Compat.UnloadAssetKindsMeasured:
                    if (!string.IsNullOrEmpty(font.m_ImportedGuid))
                    {
                        var fontName = !string.IsNullOrEmpty(file.Path)
                            ? System.IO.Path.GetFileNameWithoutExtension(file.Path) : font.m_Name;
                        if (!FontImporter.ReloadImported(font, fontName, file)) return false;
                        FinalizeUnloadWrapper(font, guid, fileId, file, createWrapper: true, hideUntilReload: true);
                        return true;
                    }
                    if (!TryFindDocument(guid, fileId, file, 128, out var fontDoc)) return false;
                    font.ReadSerialized(fontDoc.Body, file);
                    RestoreDocumentMetadata(font, fontDoc.Body, file);
                    FinalizeUnloadWrapper(font, guid, fileId, file, createWrapper: true, hideUntilReload: true);
                    return true;
                case Shader shader when Compat.UnloadAssetKindsMeasured:
                    if (!AssetImporters.ReloadShader(shader, guid)) return false;
                    FinalizeUnloadWrapper(shader, guid, fileId, file, createWrapper: true, hideUntilReload: true);
                    return true;
                case ComputeShader compute when Compat.UnloadAssetKindsMeasured:
                    var computeName = !string.IsNullOrEmpty(file.Path)
                        ? System.IO.Path.GetFileNameWithoutExtension(file.Path) : compute.m_Name;
                    if (!compute.ReloadImported(computeName)) return false;
                    FinalizeUnloadWrapper(compute, guid, fileId, file, createWrapper: true, hideUntilReload: true);
                    return true;
                case AnimationClip clip when Compat.UnloadAssetKindsMeasured:
                    if (!ReloadAnimationClip(clip, guid, fileId, file)) return false;
                    FinalizeUnloadWrapper(clip, guid, fileId, file, createWrapper: true, hideUntilReload: true);
                    return true;
                case Mesh mesh:
                    return ReloadMesh(mesh, guid, fileId, file);
                case AudioClip clip:
                    if (!clip.ReloadImported()) return false;
                    if (Compat.UnloadAssetKindsMeasured)
                    {
                        if (!string.IsNullOrEmpty(file.Path))
                            clip.m_Name = System.IO.Path.GetFileNameWithoutExtension(file.Path);
                        clip.SetHideFlagsQuietly(HideFlags.None);
                        FinalizeUnloadWrapper(clip, guid, fileId, file, createWrapper: true, hideUntilReload: true);
                    }
                    return true;
                case TextAsset text when UnloadsLazily(text):
                    if (!text.UnloadData()) return false;
                    if (Compat.AssetDbHelpersMeasured) text.Unloaded = true;
                    return true;
                default:
                    return false;
            }
        }

        static void DestroyWhileUnloading(Object asset)
        {
            var prevUnloading = s_UnloadingAsset;
            s_UnloadingAsset = asset;
            try { Object.DestroyImmediate(asset, true); }
            finally { s_UnloadingAsset = prevUnloading; }
        }

        static void FinalizeUnloadWrapper(Object target, string guid, long fileId, LoadedFile file, bool createWrapper, bool hideUntilReload)
        {
            Object current = target;
            if (createWrapper)
            {
                var wrapper = target.CreateReloadWrapper();
                SetCachedObject((guid, fileId), wrapper);
                file.Objects[fileId] = wrapper;
                if (file.MainObject == target) file.MainObject = wrapper;
                if (target is Shader oldShader && wrapper is Shader newShader)
                    Shader.ReplaceRegistered(oldShader, newShader);
                if (wrapper is Texture newTexture)
                    newTexture.OnReloadWrapperCreated();
                current = wrapper;
            }
            if (hideUntilReload) current.IsAssetUnloaded = true;
            target.NotifyEngineObjectUnloadedOrDestroyed(destroyed: false);
        }

        static bool TryFindDocument(string guid, long fileId, LoadedFile file, int expectedClassId, out YDocument document)
        {
            document = null;
            if (file.UnknownFileIds) return false;
            List<YDocument> docs;
            try { docs = ReloadDocuments(guid); }
            catch (Exception) { return false; }
            if (docs == null) return false;
            foreach (var doc in docs)
                if (!doc.Stripped && doc.FileId == fileId) { document = doc; break; }
            return document != null && (expectedClassId == 0 || document.ClassId == expectedClassId);
        }

        static void RestoreDocumentMetadata(Object target, YNode body, LoadedFile file)
        {
            string name = body.Str("m_Name");
            if (string.IsNullOrEmpty(name) && target == file.MainObject && !string.IsNullOrEmpty(file.Path))
                name = System.IO.Path.GetFileNameWithoutExtension(file.Path);
            target.m_Name = name;
            target.SetHideFlagsQuietly((HideFlags)body.Int("m_ObjectHideFlags"));
        }

        static bool ReloadMaterialDocument(Material material, string guid, long fileId, LoadedFile file)
        {
            if (!TryFindDocument(guid, fileId, file, 21, out var doc)) return false;
            var saved = (Material)Activator.CreateInstance(typeof(Material), nonPublic: true);
            RestoreDocumentMetadata(saved, doc.Body, file);
            try
            {
                saved.ReadSerialized(doc.Body, file);
                EditorHooks.Current.ValidateSingleMaterial(saved);
                material.RevertTo(saved);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: reading material '{material.m_Name}' again: {e.Message}");
                if (!saved.m_Destroyed) Object.DestroyImmediate(saved, true);
                return false;
            }
        }

        static bool ReloadSprite(Sprite sprite, string guid, long fileId, LoadedFile file)
        {
            if (file.Objects.TryGetValue(AssetImporters.Texture2DFileId, out var texObj)
                && texObj is Texture2D importedTex && importedTex.IsImported)
            {
                var texName = !string.IsNullOrEmpty(file.Path)
                    ? System.IO.Path.GetFileNameWithoutExtension(file.Path) : importedTex.m_Name;
                List<(long FileId, Sprite Sprite)> imported;
                try { imported = AssetImporters.ImportedSprites(importedTex, guid, texName); }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound: reading sprite '{sprite.m_Name}' again: {e.Message}");
                    return false;
                }
                Sprite matched = null;
                foreach (var (id, fresh) in imported)
                    if (id == fileId) { matched = fresh; break; }
                if (matched == null)
                {
                    foreach (var (_, fresh) in imported) Object.DestroyImmediate(fresh, true);
                    return false;
                }
                using (Unbound.Runtime.Log.PlayModeStep())
                    UnityEngine.U2D.SpriteAtlasPacking.Apply(matched, guid, fileId);
                string savedName = matched.m_Name;
                var savedFlags = matched.HideFlagsNoThrow;
                SwapContent(matched, sprite);
                sprite.m_Name = savedName;
                sprite.SetHideFlagsQuietly(savedFlags);
                foreach (var (_, fresh) in imported) Object.DestroyImmediate(fresh, true);
                return true;
            }
            if (!TryFindDocument(guid, fileId, file, 213, out var doc)) return false;
            Sprite saved;
            ObjectConstruction.Loading = true;
            try { saved = (Sprite)Activator.CreateInstance(typeof(Sprite), nonPublic: true); }
            finally { ObjectConstruction.Loading = false; }
            try
            {
                saved.ReadSerialized(doc.Body, file);
                SwapContent(saved, sprite);
                RestoreDocumentMetadata(sprite, doc.Body, file);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: reading sprite '{sprite.m_Name}' again: {e.Message}");
                return false;
            }
            finally
            {
                if (!saved.m_Destroyed) Object.DestroyImmediate(saved, true);
            }
        }

        static bool ReloadAnimationClip(AnimationClip clip, string guid, long fileId, LoadedFile file)
        {
            if (!TryFindDocument(guid, fileId, file, 74, out var doc)) return false;
            AnimationClip saved;
            ObjectConstruction.Loading = true;
            try { saved = (AnimationClip)Activator.CreateInstance(typeof(AnimationClip), nonPublic: true); }
            finally { ObjectConstruction.Loading = false; }
            int previousVersion = clip.m_Version;
            try
            {
                saved.ReadSerialized(doc.Body, file);
                SwapContent(saved, clip);
                clip.m_Version = Math.Max(previousVersion, clip.m_Version) + 1;
                RestoreDocumentMetadata(clip, doc.Body, file);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: reading animation clip '{clip.m_Name}' again: {e.Message}");
                return false;
            }
            finally
            {
                if (!saved.m_Destroyed) Object.DestroyImmediate(saved, true);
            }
        }

        /// <summary>Re-hydrates domain sub-assets that were surgically evicted from
        /// <paramref name="file"/> across a domain reload (for example a <c>.shadergraph</c>'s
        /// metadata sub-asset) without disturbing the surviving pure-engine main object or its
        /// siblings.</summary>
        internal static void ReloadDomainEvictedSubAssets(LoadedFile file)
        {
            if (file == null || file.DomainEvictedSubAssets == null || file.DomainEvictedSubAssets.Count == 0) return;
            if (string.IsNullOrEmpty(file.Guid) || !s_Files.TryGetValue(file.Guid, out var current) || !ReferenceEquals(current, file))
            {
                file.DomainEvictedSubAssets = null;
                return;
            }
            var missing = file.DomainEvictedSubAssets;
            file.DomainEvictedSubAssets = null;
            if (!Native.IsReady && InfoOverride == null) return;
            var (fresh, registered) = ReadFileAgain(file.Guid, suppressCallbacks: true);
            if (fresh == null) return;
            try
            {
                // Map fresh copies of surviving objects back to the live instances in `file` so
                // intra-file references from restored sub-assets never dangle into DestroyFresh.
                var kept = new Dictionary<Object, Object>(ReferenceEqualityComparer.Instance);
                foreach (var pair in fresh.Objects)
                {
                    if (missing.Contains(pair.Key) || pair.Value is null) continue;
                    if (file.Objects.TryGetValue(pair.Key, out var surviving) && surviving is not null && !surviving.m_Destroyed)
                        kept[pair.Value] = surviving;
                }
                Object RemapToSurviving(Object o) => o is not null && kept.TryGetValue(o, out var mine) ? mine : o;

                var restored = new List<Object>();
                foreach (var pair in fresh.Objects)
                {
                    if (!missing.Contains(pair.Key) || pair.Value is null) continue;
                    file.Objects[pair.Key] = pair.Value;
                    if (fresh.SourceObjects != null && fresh.SourceObjects.Contains(pair.Value))
                        (file.SourceObjects ??= new HashSet<Object>(ReferenceEqualityComparer.Instance)).Add(pair.Value);
                    RegisterObject(file.Guid, pair.Key, pair.Value);
                    registered[(file.Guid, pair.Key)] = pair.Value;
                    restored.Add(pair.Value);
                }
                if (kept.Count > 0)
                {
                    for (int i = 0; i < restored.Count; i++)
                        RemapReferences(restored[i], RemapToSurviving);
                }
                RecordFileRoles(file);
                if (restored.Count > 0)
                    EditorHooks.Current.RunAssetLoadCallbacks(restored, () =>
                    {
                        foreach (var obj in restored)
                            if (obj is ScriptableObject so && !so.m_Destroyed)
                            {
                                ScriptMessages.Validate(so);
                                if (!so.m_Destroyed) so.RunCreationCallbacks();
                            }
                    });
            }
            finally
            {
                foreach (var o in fresh.Objects.Values)
                    if (o is Shader s && !registered.ContainsValue(o)) Shader.Unregister(s);
                DestroyFresh(fresh, registered);
            }
        }

        /// <summary>Reloads a single individually-unloaded object (e.g. a ScriptableObject in a
        /// shared asset file) from its document without touching live siblings.</summary>
        internal static Object ReloadUnloadedObject(LoadedFile file, long fileId)
        {
            if (file == null || file.UnloadedObjects == null || !file.UnloadedObjects.ContainsKey(fileId))
                return file != null && file.Objects.TryGetValue(fileId, out var existing) ? existing : null;
            if (!TryFindDocument(file.Guid, fileId, file, 0, out var doc)) return null;
            Object obj;
            using (ObjectRegistry.AsAssets())
                obj = ObjectGraphBuilder.CreateAsset(doc, file.Guid, ObjectGraphBuilder.Kind.Asset);
            if ((object)obj == null) return null;
            obj.IsPersistentAsset = true;
            obj.m_InNativeFile = true;
            file.UnloadedObjects.Remove(fileId);
            file.Objects[fileId] = obj;
            if (file.MainFileId == fileId) file.MainObject = obj;
            if (string.IsNullOrEmpty(obj.m_Name) && ReferenceEquals(obj, file.MainObject)
                && !string.IsNullOrEmpty(file.Path) && !EditorHooks.Current.IsDefaultAsset(obj))
                obj.m_Name = System.IO.Path.GetFileNameWithoutExtension(file.Path);
            RegisterObject(file.Guid, fileId, obj);
            ObjectGraphBuilder.ReadAsset(obj, doc, file);
            RecordFileRoles(file);
            if (obj is ScriptableObject so)
            {
                EditorHooks.Current.RunAssetLoadCallbacks(new[] { obj }, () =>
                {
                    ScriptMessages.Validate(so);
                    if (!so.m_Destroyed) so.RunCreationCallbacks();
                });
            }
            return obj;
        }

        /// <summary>The documents of an asset file, read again (tests replace it).</summary>
        internal static Func<string, List<YDocument>> ReloadDocuments = guid => Native.LoadDocuments(guid);

        /// <summary>A mesh built from a document of its file (a model's mesh, a mesh asset) takes
        /// that document's data again. Its siblings are not read: a mesh references none.</summary>
        static bool ReloadMesh(Mesh mesh, string guid, long fileId, LoadedFile file)
        {
            if (file.UnknownFileIds) return false;
            YDocument document = null;
            try
            {
                foreach (var doc in ReloadDocuments(guid))
                    if (doc.FileId == fileId && !doc.Stripped) { document = doc; break; }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: reading mesh '{mesh.m_Name}' again: {e.Message}");
                return false;
            }
            if (document == null || !typeof(Mesh).IsAssignableFrom(EngineTypes.ForClassId(document.ClassId, document.TypeName, warn: false))) return false;
            var saved = new Mesh { m_Name = document.Body.Str("m_Name") };
            try
            {
                saved.ReadSerialized(document.Body, file);
                mesh.RevertTo(saved);
            }
            finally
            {
                Object.DestroyImmediate(saved);
            }
            return true;
        }

        /// <summary>
        /// Resources.UnloadUnusedAssets (Scripting API 6000.0): walks the live Unity object graph
        /// (active scenes, DontDestroyOnLoad objects, runtime objects, DontUnloadUnusedAsset objects,
        /// readable static fields, and <see cref="Reachability.EngineRoots"/>). Lazy text assets
        /// free their bytes in place so they reload on next access. All other unreached clean
        /// persistent assets (textures, meshes, materials, sprites, fonts, audio clips, animation
        /// clips, compute shaders, ScriptableObjects, etc.) are verified unreachable across the
        /// entire managed heap via a weak-reference GC probe before eviction, so assets held by
        /// initialized static caches, generic singletons, or live script frames are never broken
        /// while genuinely unreferenced assets have their native GPU/audio handles released and are
        /// removed from <see cref="Resources.FindObjectsOfTypeAll"/> until loaded again.
        /// Keeps built-in/system assets, shaders, in-flight imports, dirty Editor assets, and
        /// objects flagged <see cref="HideFlags.DontUnloadUnusedAsset"/>.
        /// </summary>
        internal static int UnloadUnused()
        {
            var detached = DetachUnreachedCandidates(out int unloaded);
            if (detached == null || detached.Count == 0)
                return unloaded;

            GC.Collect(2, GCCollectionMode.Forced, blocking: true);

            Dictionary<string, (LoadedFile File, List<(long FileId, Type Type, bool WasMain)> Dead)> affected = null;
            for (int i = 0; i < detached.Count; i++)
            {
                var entry = detached[i];
                if (entry.Weak.TryGetTarget(out var stillHeld))
                {
                    // Still referenced somewhere on the managed heap (for example a static
                    // field initializer, generic singleton, closure, or active stack frame):
                    // restore into the asset tables untouched so live references never break.
                    SetCachedObject((entry.Guid, entry.FileId), stillHeld);
                    entry.File.Objects[entry.FileId] = stillHeld;
                    if (entry.WasMain) entry.File.MainObject = stillHeld;
                    if (entry.WasInSourceObjects)
                        (entry.File.SourceObjects ??= new HashSet<Object>(ReferenceEqualityComparer.Instance)).Add(stillHeld);
                    continue;
                }

                try
                {
                    entry.ReleaseNative?.Invoke();
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound: Resources.UnloadUnusedAssets releasing native resources for '{entry.Name}' ({entry.Type.Name}): {e.Message}");
                }

                unloaded++;
                affected ??= new Dictionary<string, (LoadedFile, List<(long, Type, bool)>)>(StringComparer.OrdinalIgnoreCase);
                if (!affected.TryGetValue(entry.Guid, out var info))
                    affected[entry.Guid] = info = (entry.File, new List<(long, Type, bool)>());
                info.Dead.Add((entry.FileId, entry.Type, entry.WasMain));
            }

            if (affected != null)
            {
                foreach (var (guid, (file, dead)) in affected)
                {
                    if (file.Objects.Count == 0)
                    {
                        UnityEngine.U2D.SpriteAtlasPacking.ClearSpriteReferences(guid);
                        s_Files.Remove(guid);
                    }
                    else
                    {
                        for (int i = 0; i < dead.Count; i++)
                        {
                            var (fileId, type, wasMain) = dead[i];
                            if (wasMain)
                            {
                                file.MainFileId = fileId;
                                file.MainObject = null;
                            }
                            (file.UnloadedObjects ??= new Dictionary<long, Type>())[fileId] = type;
                        }
                    }
                }
                ObjectRegistry.Compact();
            }

            return unloaded;
        }

        sealed class DetachedUnusedEntry
        {
            internal string Guid;
            internal long FileId;
            internal LoadedFile File;
            internal Type Type;
            internal string Name;
            internal bool WasMain;
            internal bool WasInSourceObjects;
            internal WeakReference<Object> Weak;
            internal Action ReleaseNative;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static List<DetachedUnusedEntry> DetachUnreachedCandidates(out int lazyUnloaded)
        {
            lazyUnloaded = 0;
            List<(string Guid, long FileId, Object Asset)> candidates = null;
            HashSet<Object> candidateSet = null;
            foreach (var pair in s_Objects)
            {
                var obj = pair.Value;
                if (!IsUnloadUnusedCandidate(pair.Key.Item1, obj)) continue;
                candidateSet ??= new HashSet<Object>(ReferenceEqualityComparer.Instance);
                if (candidateSet.Add(obj))
                    (candidates ??= new List<(string, long, Object)>()).Add((pair.Key.Item1, pair.Key.Item2, obj));
            }
            if (candidates == null) return null;

            var reached = Reachability.Walk();
            Dictionary<string, List<(long FileId, Object Asset)>> byGuid = null;
            for (int i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (c.Asset.m_Destroyed || reached.Contains(c.Asset)) continue;
                byGuid ??= new Dictionary<string, List<(long, Object)>>(StringComparer.OrdinalIgnoreCase);
                if (!byGuid.TryGetValue(c.Guid, out var list))
                    byGuid[c.Guid] = list = new List<(long, Object)>();
                list.Add((c.FileId, c.Asset));
            }
            if (byGuid == null) return null;

            List<DetachedUnusedEntry> detached = null;
            foreach (var (guid, list) in byGuid)
            {
                if (list.Count == 1 && list[0].Asset is TextAsset singleText && UnloadsLazily(singleText))
                {
                    try
                    {
                        if (singleText.UnloadUnused()) lazyUnloaded++;
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"Unbound: Resources.UnloadUnusedAssets could not unload '{singleText.m_Name}' ({singleText.GetType().Name}): {e.Message}");
                    }
                    continue;
                }

                if (!s_Files.TryGetValue(guid, out var file) || file == null) continue;

                // O(1) per sibling check using candidateSet and reached.
                bool wholeFile = true;
                foreach (var entry in file.Objects)
                {
                    var sibling = entry.Value;
                    if (sibling is null || sibling.m_Destroyed) continue;
                    if (!candidateSet.Contains(sibling) || reached.Contains(sibling))
                    {
                        wholeFile = false;
                        break;
                    }
                }

                for (int i = 0; i < list.Count; i++)
                {
                    var (fileId, asset) = list[i];
                    if (asset.m_Destroyed) continue;
                    if (asset is TextAsset lazyText && UnloadsLazily(lazyText))
                    {
                        try
                        {
                            if (lazyText.UnloadUnused()) lazyUnloaded++;
                        }
                        catch (Exception e)
                        {
                            Debug.LogWarning($"Unbound: Resources.UnloadUnusedAssets could not unload '{lazyText.m_Name}' (TextAsset): {e.Message}");
                        }
                        continue;
                    }
                    if (!wholeFile && (!asset.m_InNativeFile || file.UnknownFileIds)) continue;

                    bool wasMain = ReferenceEquals(file.MainObject, asset);
                    bool wasInSource = file.SourceObjects != null && file.SourceObjects.Remove(asset);
                    if (wasMain)
                    {
                        file.MainFileId = fileId;
                        file.MainObject = null;
                    }
                    file.Objects.Remove(fileId);
                    RemoveCachedObject((guid, fileId));
                    (detached ??= new List<DetachedUnusedEntry>()).Add(new DetachedUnusedEntry
                    {
                        Guid = guid,
                        FileId = fileId,
                        File = file,
                        Type = asset.GetType(),
                        Name = asset.m_Name ?? "",
                        WasMain = wasMain,
                        WasInSourceObjects = wasInSource,
                        Weak = new WeakReference<Object>(asset),
                        ReleaseNative = asset.CreateDetachedNativeReleaser(),
                    });
                }
            }
            return detached;
        }

        static bool IsUnloadUnusedCandidate(string guid, Object obj)
        {
            if (obj is null || obj.m_Destroyed || !obj.IsPersistentAsset) return false;
            if (obj.IsAssetUnloaded || (obj is TextAsset ta && ta.Unloaded)) return false;
            if ((obj.HideFlagsNoThrow & HideFlags.DontUnloadUnusedAsset) != 0) return false;
            if (string.IsNullOrEmpty(guid) || guid.StartsWith("0000000000000000", StringComparison.Ordinal)) return false;
            if (Importing(guid)) return false;
            if (obj is GameObject || obj is Component || obj is AssetBundle || obj is Shader) return false;
            if (obj is UnityEngine.Rendering.GraphicsSettings || obj is UnityEngine.QualitySettings) return false;
            if (EditorHooks.Current.IsEditorSettingsOrPersistentSystemAsset(obj)) return false;
            if (obj is TextAsset text && !UnloadsLazily(text)) return false;
            if (EditorHooks.Current.IsDirty(obj)) return false;
            return true;
        }

        /// <summary>An imported text file's TextAsset (a package's PackageManifest too), whose
        /// bytes are read again at their next use; not a MonoScript or another TextAsset class
        /// (unloading those is not covered).</summary>
        static bool UnloadsLazily(TextAsset text) =>
            text.GetType() == typeof(TextAsset) || EditorHooks.Current.IsPackageManifest(text);

        /// <summary>An asset obtained again is loaded again (an unloaded asset is listed once more).</summary>
        internal static Object Reloaded(Object asset)
        {
            if (asset is TextAsset text) text.Unloaded = false;
            if (asset is not null && asset.IsAssetUnloaded) asset.IsAssetUnloaded = false;
            return asset;
        }

        /// <summary>
        /// The objects the engine can see in use, for UnloadUnusedAssets: everything reachable,
        /// through the fields of objects (any accessibility; arrays and collections through their
        /// storage), from every live object that is not an asset (the objects of loaded scenes,
        /// DontDestroyOnLoad ones, objects made at run time), from every object flagged
        /// DontUnloadUnusedAsset, from static fields of non-framework assemblies, and from the
        /// engine's own holders of scene state (<see cref="EngineRoots"/>).
        /// <para>Statics of a class with class initialization (static field initializers or a
        /// static constructor) are not read: reading one may run that initialization before the
        /// game first uses the class, capturing the wrong state or failing for good. The engine's
        /// scene-state holders are explicit roots instead.</para>
        /// Not seen: the stack and handles (as in Unity), statics of generic classes, and statics of
        /// classes with class initialization (Unbound's choice, unlike Unity's "Static variables
        /// are also examined"); assets held only there count as unused, which
        /// <see cref="UnloadUnused"/> makes safe by never reverting or destroying what it unloads.
        /// The asset database's own tables are not roots.
        /// </summary>
        internal static class Reachability
        {
            const System.Reflection.BindingFlags InstanceFields = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
            const System.Reflection.BindingFlags StaticFields = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
            static readonly Dictionary<Type, System.Reflection.FieldInfo[]> s_Fields = new Dictionary<Type, System.Reflection.FieldInfo[]>();
            static readonly Dictionary<Type, System.Reflection.FieldInfo[]> s_TextAssetFields = new Dictionary<Type, System.Reflection.FieldInfo[]>();
            static readonly Dictionary<Type, bool> s_MayHoldReferences = new Dictionary<Type, bool>();
            static readonly Dictionary<Type, bool> s_MayReachTextAsset = new Dictionary<Type, bool>();
            static readonly Dictionary<System.Reflection.Assembly, System.Reflection.FieldInfo[]> s_Statics = new Dictionary<System.Reflection.Assembly, System.Reflection.FieldInfo[]>();
            static readonly Dictionary<System.Reflection.Assembly, System.Reflection.FieldInfo[]> s_TextAssetStatics = new Dictionary<System.Reflection.Assembly, System.Reflection.FieldInfo[]>();
            static System.Reflection.FieldInfo[] s_EngineRootFields;

            internal static void ClearCaches()
            {
                s_Fields.Clear();
                s_TextAssetFields.Clear();
                s_MayHoldReferences.Clear();
                s_MayReachTextAsset.Clear();
                s_Statics.Clear();
                s_TextAssetStatics.Clear();
                s_EngineRootFields = null;
            }

            /// <summary>The engine classes whose statics hold active scene/graphics/settings state,
            /// all of it a root: RenderSettings, LightmapSettings, Shader, GraphicsSettings,
            /// QualitySettings, Cursor, GUIStyle, and VFXManager.</summary>
            internal static readonly Type[] EngineRoots =
            {
                typeof(RenderSettings),
                typeof(LightmapSettings),
                typeof(Shader),
                typeof(UnityEngine.Rendering.GraphicsSettings),
                typeof(UnityEngine.Rendering.RenderPipelineManager),
                typeof(QualitySettings),
                typeof(Cursor),
                typeof(GUIStyle),
                typeof(UnityEngine.VFX.VFXManager),
            };

            static System.Reflection.FieldInfo[] EngineRootFields()
            {
                if (s_EngineRootFields != null) return s_EngineRootFields;
                var fields = new List<System.Reflection.FieldInfo>();
                foreach (var type in EngineRoots)
                    foreach (var field in type.GetFields(StaticFields))
                        if (!field.IsLiteral && MayHoldReferences(field.FieldType)) fields.Add(field);
                return s_EngineRootFields = fields.ToArray();
            }

            internal static HashSet<object> Walk() => WalkCore(null);

            internal static HashSet<object> WalkTargets(HashSet<Object> targets) => WalkCore(targets);

            static HashSet<object> WalkCore(HashSet<Object> targets)
            {
                bool pruneForTextAssets = targets != null;
                int remaining = targets?.Count ?? 0;
                var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
                var pending = new Stack<object>();

                bool Push(object value)
                {
                    if (value == null || value is string || value is System.Reflection.MemberInfo || value is System.Reflection.Assembly || value is System.Reflection.Module || value is System.Reflection.Pointer)
                        return false;
                    var valueType = value.GetType();
                    if (valueType.IsArray)
                    {
                        var elemType = valueType.GetElementType();
                        if (pruneForTextAssets ? !MayReachTextAsset(elemType) : !MayHoldReferences(elemType))
                            return false;
                    }
                    else if (pruneForTextAssets)
                    {
                        if (value is Object obj && targets.Contains(obj))
                        {
                            if (seen.Add(obj) && --remaining == 0) return true;
                            return false;
                        }
                        if (FieldsOfForTextAsset(valueType).Length == 0)
                            return false;
                    }
                    else if (valueType.IsValueType && !MayHoldReferences(valueType))
                    {
                        return false;
                    }
                    if (seen.Add(value)) pending.Push(value);
                    return false;
                }

                foreach (var obj in ObjectRegistry.All(typeof(Object)))
                    if ((!obj.IsPersistentAsset || (obj.HideFlagsNoThrow & HideFlags.DontUnloadUnusedAsset) != 0) && Push(obj))
                        return seen;
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (GameDomain.IsStaleCollectible(assembly)) continue;
                    var statics = pruneForTextAssets ? TextAssetStaticsOf(assembly) : StaticsOf(assembly);
                    for (int i = 0; i < statics.Length; i++)
                    {
                        object value;
                        try { value = statics[i].GetValue(null); }
                        catch (Exception) { continue; }
                        if (Push(value)) return seen;
                    }
                }
                var engineFields = EngineRootFields();
                for (int i = 0; i < engineFields.Length; i++)
                {
                    if (pruneForTextAssets && !MayReachTextAsset(engineFields[i].FieldType)) continue;
                    object value;
                    try { value = engineFields[i].GetValue(null); }
                    catch (Exception) { continue; }
                    if (Push(value)) return seen;
                }
                while (pending.Count > 0)
                {
                    var value = pending.Pop();
                    if (value is object[] objArray)
                    {
                        for (int i = 0; i < objArray.Length; i++)
                            if (Push(objArray[i])) return seen;
                        continue;
                    }
                    if (value is Array array)
                    {
                        var elemType = array.GetType().GetElementType();
                        if (pruneForTextAssets ? MayReachTextAsset(elemType) : MayHoldReferences(elemType))
                            foreach (var item in array)
                                if (Push(item)) return seen;
                        continue;
                    }
                    var fields = pruneForTextAssets ? FieldsOfForTextAsset(value.GetType()) : FieldsOf(value.GetType());
                    for (int i = 0; i < fields.Length; i++)
                    {
                        object item;
                        try { item = fields[i].GetValue(value); }
                        catch (Exception) { continue; }
                        if (Push(item)) return seen;
                    }
                }
                return seen;
            }

            /// <summary>Whether any object in <paramref name="file"/> references any object in
            /// <paramref name="targets"/> (walking through non-<see cref="Object"/> containers such
            /// as arrays, lists, dictionaries, and helper structs, as well as unpersisted
            /// <see cref="Object"/> intermediates, and stopping at other persistent
            /// <see cref="Object"/> boundaries).</summary>
            internal static bool FileReferencesAny(LoadedFile file, HashSet<Object> targets)
            {
                if (file == null || targets == null || targets.Count == 0) return false;
                var roots = new List<Object>(file.Objects.Count + 1);
                foreach (var obj in file.Objects.Values)
                    if (obj is not null) roots.Add(obj);
                if (file.MainObject is not null) roots.Add(file.MainObject);
                return ObjectsReferenceAny(roots, targets);
            }

            /// <summary>Whether any object in <paramref name="roots"/> references any object in
            /// <paramref name="targets"/> (walking through non-<see cref="Object"/> containers such
            /// as arrays, lists, dictionaries, and helper structs, as well as unpersisted
            /// <see cref="Object"/> intermediates, and stopping at other persistent
            /// <see cref="Object"/> boundaries).</summary>
            internal static bool ObjectsReferenceAny(IReadOnlyList<Object> roots, HashSet<Object> targets)
            {
                if (roots == null || roots.Count == 0 || targets == null || targets.Count == 0) return false;
                var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
                var pending = new Stack<object>();
                for (int i = 0; i < roots.Count; i++)
                {
                    var obj = roots[i];
                    if (obj is not null && seen.Add(obj)) pending.Push(obj);
                }

                bool CheckOrPush(object value)
                {
                    if (value is null || value is string || value is System.Reflection.MemberInfo || value is System.Reflection.Assembly || value is System.Reflection.Module || value is System.Reflection.Pointer)
                        return false;
                    if (value is Object refObj)
                    {
                        if (targets.Contains(refObj)) return true;
                        if (!refObj.IsPersistentAsset && seen.Add(refObj)) pending.Push(refObj);
                        return false;
                    }
                    var valueType = value.GetType();
                    if (valueType.IsArray && !MayHoldReferences(valueType.GetElementType())) return false;
                    if (valueType.IsValueType && !MayHoldReferences(valueType)) return false;
                    if (seen.Add(value)) pending.Push(value);
                    return false;
                }

                while (pending.Count > 0)
                {
                    var value = pending.Pop();
                    if (value is object[] objArray)
                    {
                        for (int i = 0; i < objArray.Length; i++)
                            if (CheckOrPush(objArray[i])) return true;
                        continue;
                    }
                    if (value is Array array)
                    {
                        if (MayHoldReferences(array.GetType().GetElementType()))
                            foreach (var item in array)
                                if (CheckOrPush(item)) return true;
                        continue;
                    }
                    var fields = FieldsOf(value.GetType());
                    for (int i = 0; i < fields.Length; i++)
                    {
                        object item;
                        try { item = fields[i].GetValue(value); }
                        catch (Exception) { continue; }
                        if (CheckOrPush(item)) return true;
                    }
                }
                return false;
            }

            /// <summary>Whether any object in <paramref name="roots"/> transitively holds a direct
            /// reference to a type, member, assembly, delegate, or object belonging to
            /// <paramref name="oldContext"/> (stopping at other persistent pure-engine
            /// <see cref="Object"/> boundaries).</summary>
            internal static bool ObjectsHoldDomainReference(IReadOnlyList<Object> roots, System.Runtime.Loader.AssemblyLoadContext oldContext)
            {
                if (roots == null || roots.Count == 0 || oldContext == null) return false;
                var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
                var pending = new Stack<object>();
                for (int i = 0; i < roots.Count; i++)
                {
                    var obj = roots[i];
                    if (obj is null) continue;
                    if (GameDomain.BelongsTo(obj.GetType(), oldContext)) return true;
                    if (seen.Add(obj)) pending.Push(obj);
                }

                bool CheckOrPush(object value)
                {
                    if (value is null || value is string || value is System.Reflection.Pointer) return false;
                    if (value is Type t) return GameDomain.BelongsTo(t, oldContext);
                    if (value is System.Reflection.Assembly asm) return ReferenceEquals(System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(asm), oldContext);
                    if (value is System.Reflection.Module mod) return ReferenceEquals(System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(mod.Assembly), oldContext);
                    if (value is System.Reflection.MemberInfo member) return member.DeclaringType != null && GameDomain.BelongsTo(member.DeclaringType, oldContext);
                    if (value is Delegate del) return GameDomain.BelongsTo(del, oldContext);
                    var valueType = value.GetType();
                    if (GameDomain.BelongsTo(valueType, oldContext)) return true;
                    if (value is Object refObj)
                    {
                        if (!refObj.IsPersistentAsset && seen.Add(refObj)) pending.Push(refObj);
                        return false;
                    }
                    if (valueType.IsArray && !MayHoldReferences(valueType.GetElementType())) return false;
                    if (valueType.IsValueType && !MayHoldReferences(valueType)) return false;
                    if (seen.Add(value)) pending.Push(value);
                    return false;
                }

                while (pending.Count > 0)
                {
                    var value = pending.Pop();
                    if (value is object[] objArray)
                    {
                        for (int i = 0; i < objArray.Length; i++)
                            if (CheckOrPush(objArray[i])) return true;
                        continue;
                    }
                    if (value is Array array)
                    {
                        if (MayHoldReferences(array.GetType().GetElementType()))
                            foreach (var item in array)
                                if (CheckOrPush(item)) return true;
                        continue;
                    }
                    var fields = FieldsOf(value.GetType());
                    for (int i = 0; i < fields.Length; i++)
                    {
                        object item;
                        try { item = fields[i].GetValue(value); }
                        catch (Exception) { continue; }
                        if (CheckOrPush(item)) return true;
                    }
                }
                return false;
            }

            /// <summary>The instance fields of a type and its bases that may hold references.</summary>
            static System.Reflection.FieldInfo[] FieldsOf(Type type)
            {
                if (s_Fields.TryGetValue(type, out var cached)) return cached;
                var fields = new List<System.Reflection.FieldInfo>();
                for (var t = type; t != null; t = t.BaseType)
                    foreach (var field in t.GetFields(InstanceFields))
                        if (MayHoldReferences(field.FieldType)) fields.Add(field);
                return s_Fields[type] = fields.ToArray();
            }

            /// <summary>The instance fields of a concrete runtime type and its bases whose static type
            /// can transitively reach a <see cref="TextAsset"/>.</summary>
            static System.Reflection.FieldInfo[] FieldsOfForTextAsset(Type type)
            {
                if (s_TextAssetFields.TryGetValue(type, out var cached)) return cached;
                var fields = new List<System.Reflection.FieldInfo>();
                for (var t = type; t != null; t = t.BaseType)
                    foreach (var field in t.GetFields(InstanceFields))
                        if (MayReachTextAsset(field.FieldType)) fields.Add(field);
                return s_TextAssetFields[type] = fields.ToArray();
            }

            static bool MayHoldReferences(Type type)
            {
                if (type == null || type.IsPointer || type.IsFunctionPointer || type.IsByRef || type.IsPrimitive || type.IsEnum
                    || type == typeof(string) || type == typeof(System.Text.StringBuilder) || type == typeof(System.Reflection.Pointer)
                    || typeof(System.Reflection.MemberInfo).IsAssignableFrom(type)
                    || typeof(System.Reflection.Assembly).IsAssignableFrom(type)
                    || typeof(System.Reflection.Module).IsAssignableFrom(type))
                    return false;
                if (type.IsArray) return MayHoldReferences(type.GetElementType());
                if (!type.IsValueType) return true;
                if (s_MayHoldReferences.TryGetValue(type, out var known)) return known;
                // Mark true while recursing so cycles through struct-array fields stay conservative.
                s_MayHoldReferences[type] = true;
                bool result = false;
                foreach (var field in type.GetFields(InstanceFields))
                    if (MayHoldReferences(field.FieldType)) { result = true; break; }
                return s_MayHoldReferences[type] = result;
            }

            /// <summary>Conservative static reachability check: whether a value assignable to
            /// <paramref name="type"/> can be or transitively hold a <see cref="TextAsset"/>.
            /// Returns true for every interface, <see cref="object"/>, <see cref="Delegate"/>, and
            /// non-sealed reference type (since a subclass could add a <see cref="TextAsset"/> field),
            /// and checks the closed field set for structs and sealed classes (returning true on a
            /// recursive type cycle to remain strictly conservative).</summary>
            static bool MayReachTextAsset(Type type)
            {
                if (!MayHoldReferences(type)) return false;
                if (typeof(TextAsset).IsAssignableFrom(type)) return true;
                if (type.IsArray) return MayReachTextAsset(type.GetElementType());
                if (!type.IsValueType && !type.IsSealed) return true;
                if (s_MayReachTextAsset.TryGetValue(type, out var known)) return known;
                // Mark true while recursing so cycles among sealed types stay conservative.
                s_MayReachTextAsset[type] = true;
                bool result = false;
                for (var t = type; t != null && !result; t = t.BaseType)
                {
                    foreach (var field in t.GetFields(InstanceFields))
                    {
                        if (MayReachTextAsset(field.FieldType))
                        {
                            result = true;
                            break;
                        }
                    }
                }
                return s_MayReachTextAsset[type] = result;
            }

            static System.Reflection.FieldInfo[] TextAssetStaticsOf(System.Reflection.Assembly assembly)
            {
                if (s_TextAssetStatics.TryGetValue(assembly, out var cached)) return cached;
                var all = StaticsOf(assembly);
                var filtered = new List<System.Reflection.FieldInfo>(all.Length);
                for (int i = 0; i < all.Length; i++)
                    if (MayReachTextAsset(all[i].FieldType)) filtered.Add(all[i]);
                return s_TextAssetStatics[assembly] = filtered.ToArray();
            }

            static System.Reflection.FieldInfo[] StaticsOf(System.Reflection.Assembly assembly)
            {
                if (s_Statics.TryGetValue(assembly, out var cached)) return cached;
                var fields = new List<System.Reflection.FieldInfo>();
                var name = assembly.GetName().Name ?? "";
                bool framework = assembly.IsDynamic || name == "System" || name.StartsWith("System.", StringComparison.Ordinal)
                    || name.StartsWith("Microsoft.", StringComparison.Ordinal) || name == "mscorlib" || name == "netstandard";
                if (!framework)
                {
                    Type[] types;
                    try { types = assembly.GetTypes(); }
                    catch (System.Reflection.ReflectionTypeLoadException e) { types = e.Types; }
                    catch (Exception) { types = Array.Empty<Type>(); }
                    foreach (var type in types)
                    {
                        // Reading a static of a class with class initialization (field initializers
                        // or a static constructor) may run it, before the game first uses the class.
                        if (type == null || type.ContainsGenericParameters || type.TypeInitializer != null) continue;
                        if (type == typeof(AssetDatabaseRuntime) || type == typeof(ObjectRegistry)) continue;
                        foreach (var field in type.GetFields(StaticFields))
                            if (!field.IsLiteral && MayHoldReferences(field.FieldType)) fields.Add(field);
                    }
                }
                return s_Statics[assembly] = fields.ToArray();
            }
        }

        /// <summary>A new copy of one object of a file, read from it again; the loaded file and its
        /// objects stay what they are. The copy's other objects are destroyed.</summary>
        static Object ReadAgain(string guid, long fileId)
        {
            var (fresh, objects) = ReadFileAgain(guid);
            if (fresh == null) return null;
            fresh.Objects.TryGetValue(fileId, out var copy);
            foreach (var o in fresh.Objects.Values)
                if (!ReferenceEquals(o, copy) && !objects.ContainsValue(o)) Object.DestroyImmediate(o, true);
            return copy;
        }

        /// <summary>An asset whose file changed imported again with its loaded objects kept, as the
        /// Editor reimports it (matches the Unity 6000.0.71f1 Editor, tests/projects/scenesave
        /// refresh-changes: a text file, a YAML asset, an image and a material a scene object uses
        /// changed on disk, an image's importer setting changed in its .meta; each object loaded before is alive with the new
        /// content and the asset loads as it, of the same instance id). A game script's object
        /// takes the new serialized values (its references to the file's other objects pointing at
        /// the kept ones), a text asset the new bytes, a material its file's values (as when it is
        /// unloaded), an imported or generated 2D texture the new import under
        /// its renderer handle (so materials that bind it draw the new texels), a sprite the new
        /// import's geometry and settings, a UI Toolkit document (VisualTreeAsset) the new document
        /// tree (refresh-changes document.*: a clone made after shows the new content; elements
        /// cloned before keep theirs, unmeasured). An asset imported again unchanged by ImportAsset
        /// takes its new import so too (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/importselfload kept.*: a sprite, its texture and a ScriptedImporter's
        /// generated texture keep their instance ids, the generated one takes the new size). The
        /// import runs the asset's preprocessors again (Scripting API 6000.0,
        /// AssetPostprocessor.OnPreprocessTexture: called before the texture importer runs). An asset with
        /// objects of other kinds (a material variant among them), or whose new import has other
        /// objects, keeps its loaded objects
        /// as they are, with a warning: not measured. Nothing loaded: the next load reads the file.
        /// Returns true when the loaded objects took the new import in place, false when not loaded
        /// or refused.
        /// </summary>
        internal static bool ReimportInPlace(string guid, bool changed = true)
        {
            BumpPrefabAssetRevision();
            if (!s_Files.TryGetValue(guid, out var loaded) || loaded == null)
            {
                Invalidate(guid);
                return false;
            }
            ImportedInSession(guid);
            EditorHooks.Current.ForgetAssetPreprocessed(loaded.Path);
            // A loaded imported 2D (or layered) texture: the new import (its texels, what its
            // postprocessors set) is made under its renderer handle, which materials and sprites bind.
            var texture = ImportedTextureOf(loaded);
            var layeredTexture = texture == null ? ImportedLayeredTextureOf(loaded) : null;
            var sharedTexture = (Texture)texture ?? layeredTexture;
            if (sharedTexture != null) s_ReimportTextureHandles[guid] = sharedTexture.m_NativeHandle;
            LoadedFile fresh;
            Dictionary<(string, long), Object> registered;
            InvalidateInfo(guid, loaded.Path);
            UnityEngine.U2D.SpriteAtlasPacking.ClearSpriteReferences(guid);
            EditorHooks.Current.InvalidateCachesForReimport(guid, invalidateArtifactCache: true);
            try
            {
                (fresh, registered) = ReadFileAgain(guid);
            }
            finally { s_ReimportTextureHandles.Remove(guid); }
            var kept = new Dictionary<Object, Object>(ReferenceEqualityComparer.Instance);
            List<(long Key, Sprite Sprite)> addedSprites = null;
            List<(long Key, Sprite Sprite)> removedSprites = null;
            List<(long Key, Object Obj)> restoredEvicted = null;
            bool allowSpriteDiff = Compat.ImporterReimportMeasured && texture != null;
            var evictedSubAssets = loaded.DomainEvictedSubAssets;
            string refused = fresh == null ? "its file no longer imports" : null;
            // A failed import may have uploaded into the texture's handle: the texture takes what its
            // file imports to again, without postprocessors (said).
            if (fresh == null && sharedTexture != null)
            {
                sharedTexture.IncrementUpdateCount();
                bool reloaded = sharedTexture switch
                {
                    Texture2D t2d => t2d.ReloadImported(),
                    Texture2DArray arr => arr.ReloadImported(),
                    Texture3D vol => vol.ReloadImported(),
                    _ => false,
                };
                if (reloaded) refused += " (its texture takes the file's import again, without its postprocessors)";
            }
            if (fresh != null)
            {
                foreach (var pair in loaded.Objects)
                {
                    var old = pair.Value;
                    if (old == null || old.m_Destroyed) continue;
                    fresh.Objects.TryGetValue(pair.Key, out var copy);
                    if (copy == null && allowSpriteDiff && old is Sprite oldSprite && oldSprite.m_AtlasBinding == null)
                    {
                        (removedSprites ??= new List<(long, Sprite)>()).Add((pair.Key, oldSprite));
                        continue;
                    }
                    if (InPlaceRefusal(old, copy) is string why) refused ??= why;
                    else kept[copy] = old;
                }
                foreach (var pair in fresh.Objects)
                {
                    if (loaded.Objects.ContainsKey(pair.Key)) continue;
                    if (evictedSubAssets != null && evictedSubAssets.Contains(pair.Key) && pair.Value is not null)
                        (restoredEvicted ??= new List<(long, Object)>()).Add((pair.Key, pair.Value));
                    else if (allowSpriteDiff && pair.Value is Sprite newSprite && newSprite.m_AtlasBinding == null)
                        (addedSprites ??= new List<(long, Sprite)>()).Add((pair.Key, newSprite));
                    else
                        refused ??= "its new import has objects the loaded one has not";
                }
            }
            if (refused != null)
            {
                // The new import is in the texture's renderer handle already: the texture takes it.
                string shared = sharedTexture != null && fresh != null ? TakeSharedTexture(sharedTexture, fresh) : null;
                Debug.LogWarning($"Unbound: {loaded.Path} was imported again; its loaded objects keep their old content{shared}: {refused}");
                if (fresh != null) DestroyFresh(fresh, registered);
                return false;
            }
            TakeInPlace(kept, loaded.Path, changed);
            Object Kept(Object o) => o is not null && kept.TryGetValue(o, out var mine) ? mine : o;
            if (restoredEvicted != null)
            {
                foreach (var (key, freshObj) in restoredEvicted)
                {
                    RemapReferences(freshObj, Kept);
                    loaded.Objects[key] = freshObj;
                    if (fresh.SourceObjects != null && fresh.SourceObjects.Contains(freshObj))
                        (loaded.SourceObjects ??= new HashSet<Object>(ReferenceEqualityComparer.Instance)).Add(freshObj);
                    RegisterObject(guid, key, freshObj);
                    registered[(guid, key)] = freshObj;
                }
                RecordFileRoles(loaded);
            }
            loaded.DomainEvictedSubAssets = null;
            if (addedSprites != null || removedSprites != null)
            {
                var removedIds = new List<long>();
                if (removedSprites != null)
                {
                    foreach (var (key, _) in removedSprites)
                    {
                        loaded.Objects.Remove(key);
                        removedIds.Add(key);
                    }
                }
                if (addedSprites != null)
                {
                    foreach (var (key, freshSprite) in addedSprites)
                    {
                        RemapReferences(freshSprite, Kept);
                        loaded.Objects[key] = freshSprite;
                        registered[(guid, key)] = freshSprite;
                    }
                }
                RefreshObjects(loaded, removedIds);
                if (removedSprites != null)
                {
                    foreach (var (_, oldSprite) in removedSprites)
                        if (oldSprite != null && !oldSprite.m_Destroyed) Object.DestroyImmediate(oldSprite, true);
                }
            }
            DestroyFresh(fresh, registered);
            return true;
        }

        /// <summary>Reimports a loaded model asset in place, preserving surviving GameObject,
        /// Component, Mesh, Material, and sub-asset identities and instance IDs while updating
        /// geometry, hierarchy, and import settings (matches Unity 6000.0.71f1,
        /// tests/projects/importerreimport mdl.*).</summary>
        internal static void ReimportModelInPlace(string guid)
        {
            if (!s_Files.TryGetValue(guid, out var loaded) || loaded == null)
            {
                Invalidate(guid);
                if (Native.IsReady) LoadFile(guid);
                return;
            }
            loaded.DomainEvictedSubAssets = null;
            ImportedInSession(guid);
            EditorHooks.Current.ForgetAssetPreprocessed(loaded.Path);
            var (fresh, registered) = ReadFileAgain(guid);
            if (fresh == null
                || loaded.MainObject is not GameObject oldRoot || oldRoot == null || oldRoot.m_Destroyed
                || fresh.MainObject is not GameObject freshRoot || freshRoot == null || freshRoot.m_Destroyed
                || oldRoot.m_Transform == null || freshRoot.m_Transform == null
                || oldRoot.m_Transform.GetType() != freshRoot.m_Transform.GetType())
            {
                if (fresh != null) DestroyFresh(fresh, registered);
                Invalidate(guid);
                if (Native.IsReady) LoadFile(guid);
                return;
            }
            try
            {
                var map = new Dictionary<Object, Object>(ReferenceEqualityComparer.Instance);
                foreach (var pair in fresh.Objects)
                {
                    var freshObj = pair.Value;
                    if (freshObj == null || freshObj.m_Destroyed) continue;
                    if (loaded.Objects.TryGetValue(pair.Key, out var oldObj)
                        && oldObj != null && !oldObj.m_Destroyed
                        && oldObj.GetType() == freshObj.GetType())
                    {
                        if (freshObj is GameObject fgo && oldObj is GameObject ogo
                            && (fgo.m_Transform == null || ogo.m_Transform == null || fgo.m_Transform.GetType() != ogo.m_Transform.GetType()))
                            continue;
                        map[freshObj] = oldObj;
                    }
                }
                map[freshRoot] = oldRoot;
                map[freshRoot.m_Transform] = oldRoot.m_Transform;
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

                // Update mapped non-hierarchy sub-assets in place and adopt newly created sub-assets.
                List<Object> swappedSubAssets = null;
                foreach (var pair in fresh.Objects)
                {
                    var freshObj = pair.Value;
                    if (freshObj == null || freshObj.m_Destroyed || freshObj is GameObject || freshObj is Component) continue;
                    if (map.TryGetValue(freshObj, out var oldObj))
                    {
                        oldObj.m_Name = freshObj.m_Name;
                        if (oldObj is Mesh oldMesh && freshObj is Mesh freshMesh)
                        {
                            using (EditorHooks.BeginSuppressSetterDirty())
                                oldMesh.RevertTo(freshMesh);
                        }
                        else if (oldObj is Material oldMat && freshObj is Material freshMat)
                        {
                            oldMat.RevertTo(freshMat, destroySaved: false);
                        }
                        else
                        {
                            SwapContent(freshObj, oldObj);
                            (swappedSubAssets ??= new List<Object>()).Add(oldObj);
                        }
                        oldObj.SetHideFlagsQuietly(freshObj.HideFlagsNoThrow);
                    }
                    else
                    {
                        map[freshObj] = freshObj;
                        registered[(guid, pair.Key)] = freshObj;
                    }
                }

                // Sync the model's GameObject and Component hierarchy in place, remapping references to kept objects.
                using (PrefabRecordTiming.QuietScope.Begin())
                using (EditorHooks.BeginSuppressSetterDirty())
                    EditorHooks.Current.SyncPrefabContents(freshRoot, oldRoot, map);

                Object Kept(Object o) => o != null && map.TryGetValue(o, out var mine) ? mine : o;
                if (swappedSubAssets != null)
                    for (int i = 0; i < swappedSubAssets.Count; i++)
                        RemapReferences(swappedSubAssets[i], Kept);

                foreach (var pair in map)
                    if (pair.Key != null && pair.Value != null && !pair.Value.m_Destroyed)
                        pair.Value.SetHideFlagsQuietly(pair.Key.HideFlagsNoThrow);
                loaded.PostprocessAnswer = fresh.PostprocessAnswer;

                var oldSnapshot = new List<(long Id, Object Obj)>(loaded.Objects.Count);
                foreach (var pair in loaded.Objects) oldSnapshot.Add((pair.Key, pair.Value));

                loaded.Objects.Clear();
                foreach (var pair in fresh.Objects)
                {
                    if (pair.Value is not null && map.TryGetValue(pair.Value, out var target)
                        && target is not null && !target.m_Destroyed)
                    {
                        loaded.Objects[pair.Key] = target;
                    }
                }
                var removedIds = new List<long>();
                var removedSubAssets = new List<Object>();
                foreach (var (id, oldObj) in oldSnapshot)
                {
                    if (!loaded.Objects.ContainsKey(id))
                    {
                        removedIds.Add(id);
                        if (oldObj != null && !oldObj.m_Destroyed && oldObj is not GameObject && oldObj is not Component)
                            removedSubAssets.Add(oldObj);
                    }
                }
                RefreshObjects(loaded, removedIds);
                for (int i = 0; i < removedSubAssets.Count; i++)
                    if (!removedSubAssets[i].m_Destroyed) Object.DestroyImmediate(removedSubAssets[i], true);
                foreach (var o in loaded.Objects.Values)
                    if (o != null && !o.m_Destroyed) EditorHooks.Current.ClearDirty(o);
            }
            finally
            {
                DestroyFresh(fresh, registered);
            }
        }

        /// <summary>The renderer handle each asset read again in place makes its new 2D texture
        /// import under: its loaded texture's (<see cref="ReimportInPlace"/>).</summary>
        static readonly Dictionary<string, ulong> s_ReimportTextureHandles = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The renderer handle an import of the asset's texture file makes its texture
        /// under: the loaded texture's when the asset is read again in place, else a new one.</summary>
        internal static ulong TextureImportHandle(string guid) =>
            guid != null && s_ReimportTextureHandles.TryGetValue(guid, out var handle) ? handle : RenderHandles.Next();

        /// <summary>Whether <paramref name="handle"/> is a loaded texture's, lent to the asset's
        /// import (<see cref="TextureImportHandle"/>): an import that fails gives it back.</summary>
        internal static bool LentTextureHandle(string guid, ulong handle) =>
            guid != null && s_ReimportTextureHandles.TryGetValue(guid, out var lent) && lent == handle;

        /// <summary>The loaded 2D texture an asset's texture file made (its main texture object,
        /// alive, under a renderer handle), or null.</summary>
        static Texture2D ImportedTextureOf(LoadedFile loaded) =>
            loaded.Objects.TryGetValue(AssetImporters.Texture2DFileId, out var o) && o is Texture2D t && !t.m_Destroyed
                && t.m_NativeHandle != 0 && t.IsImported && !t.IsGenerated ? t : null;

        /// <summary>The loaded imported <see cref="Texture2DArray"/> or <see cref="Texture3D"/>
        /// of a texture file (alive, under a renderer handle), or null.</summary>
        static Texture ImportedLayeredTextureOf(LoadedFile loaded)
        {
            if (!Compat.AssetPostprocessorParityMeasured) return null;
            if (loaded.Objects.TryGetValue(AssetImporters.Texture2DArrayFileId, out var a) && a is Texture2DArray arr
                && !arr.m_Destroyed && arr.m_NativeHandle != 0 && arr.IsImported)
                return arr;
            if (loaded.Objects.TryGetValue(AssetImporters.Texture3DFileId, out var v) && v is Texture3D vol
                && !vol.m_Destroyed && vol.m_NativeHandle != 0 && vol.IsImported)
                return vol;
            return null;
        }

        /// <summary>Replaces a model's <see cref="AnimationClip"/> sub-assets from its current
        /// native import (after <c>OnPreprocessAnimation</c> changed its clip settings), and
        /// refreshes any Legacy <see cref="Animation"/> component on the root so its clip
        /// references point to the reloaded clips.</summary>
        internal static void ReloadModelClips(LoadedFile file)
        {
            if (file == null || string.IsNullOrEmpty(file.Guid) || !Native.IsReady) return;
            List<YDocument> documents;
            try { documents = Native.LoadDocuments("raw:" + file.Guid); }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: reloading clips of {file.Path}: {e.Message}");
                return;
            }
            var oldIds = new List<long>();
            var oldClips = new List<AnimationClip>();
            foreach (var pair in file.Objects)
                if (pair.Value is AnimationClip clip)
                {
                    oldIds.Add(pair.Key);
                    oldClips.Add(clip);
                }
            foreach (var id in oldIds)
            {
                file.Objects.Remove(id);
                RemoveCachedObject((file.Guid, id));
            }
            foreach (var clip in oldClips)
                if (!clip.m_Destroyed) Object.DestroyImmediate(clip, true);
            YDocument legacyAnimDoc = null;
            foreach (var doc in documents)
            {
                if (doc.ClassId == 111)
                {
                    legacyAnimDoc ??= doc;
                    continue;
                }
                if (doc.ClassId != 74) continue;
                AnimationClip clip;
                using (ObjectRegistry.AsAssets())
                {
                    ObjectConstruction.Loading = true;
                    try { clip = (AnimationClip)Activator.CreateInstance(typeof(AnimationClip), nonPublic: true); }
                    finally { ObjectConstruction.Loading = false; }
                    clip.IsPersistentAsset = true;
                    clip.ReadSerialized(doc.Body, file);
                    RestoreDocumentMetadata(clip, doc.Body, file);
                }
                file.Objects[doc.FileId] = clip;
                RegisterObject(file.Guid, doc.FileId, clip);
            }
            if (legacyAnimDoc != null && file.MainObject is GameObject root && root.GetComponent<Animation>() is Animation anim)
                anim.ReadSerialized(legacyAnimDoc.Body, file);
            RecordFileRoles(file);
        }

        /// <summary>A refused reimport whose new import was made under the loaded texture's handle:
        /// the texture takes it (its renderer data is the new import's already); an object of
        /// another type in its place leaves the handle to it. What to add to the warning.</summary>
        static string TakeSharedTexture(Texture texture, LoadedFile fresh)
        {
            if (texture is Texture2D t2d
                && fresh.Objects.TryGetValue(AssetImporters.Texture2DFileId, out var copy2d)
                && copy2d is Texture2D fresh2d && fresh2d.m_NativeHandle == t2d.m_NativeHandle)
            {
                t2d.IncrementUpdateCount();
                t2d.TakeImport(fresh2d);
                return " (its texture takes the new import)";
            }
            if (texture is Texture2DArray arr
                && fresh.Objects.TryGetValue(AssetImporters.Texture2DArrayFileId, out var copyArr)
                && copyArr is Texture2DArray freshArr && freshArr.m_NativeHandle == arr.m_NativeHandle)
            {
                arr.IncrementUpdateCount();
                arr.TakeImport(freshArr);
                return " (its texture takes the new import)";
            }
            if (texture is Texture3D vol
                && fresh.Objects.TryGetValue(AssetImporters.Texture3DFileId, out var copyVol)
                && copyVol is Texture3D freshVol && freshVol.m_NativeHandle == vol.m_NativeHandle)
            {
                vol.IncrementUpdateCount();
                vol.TakeImport(freshVol);
                return " (its texture takes the new import)";
            }
            foreach (var o in fresh.Objects.Values)
                if (o is Texture other && other.m_NativeHandle == texture.m_NativeHandle)
                {
                    other.m_NativeHandle = 0;
                    return $" (its texture's renderer data is the new import's {other.GetType().Name})";
                }
            return null;
        }

        /// <summary>Each loaded object takes its new import's copy (<paramref name="kept"/>: copy to
        /// loaded object); references to the copies become references to the loaded objects.
        /// <paramref name="changed"/>: the file changed on disk (an unchanged one imports to what its
        /// loaded objects hold, so nothing shown from them is stale).</summary>
        internal static void TakeInPlace(Dictionary<Object, Object> kept, string path, bool changed = true)
        {
            Object Kept(Object o) => o != null && kept.TryGetValue(o, out var mine) ? mine : o;
            var copier = new SerializedCopier(Kept);
            foreach (var pair in kept)
            {
                // A UI Toolkit document's tree is state its serialized values do not hold: the
                // loaded document takes the new import's (clones made after show the new content).
                if (pair.Value.GetType() == typeof(UnityEngine.UIElements.VisualTreeAsset))
                    Unbound.UIElements.UxmlImporter.Adopt((UnityEngine.UIElements.VisualTreeAsset)pair.Value, (UnityEngine.UIElements.VisualTreeAsset)pair.Key, path, changed);
                else if (Compat.UiToolkitScriptedImportersMeasured
                    && (pair.Value.GetType() == typeof(UnityEngine.UIElements.StyleSheet) || pair.Value.GetType() == typeof(UnityEngine.UIElements.ThemeStyleSheet)))
                    Unbound.UIElements.UssImporter.Adopt((UnityEngine.UIElements.StyleSheet)pair.Value, (UnityEngine.UIElements.StyleSheet)pair.Key, path, changed);
                else if (pair.Value is ScriptableObject) copier.CopyScriptObject(pair.Key, pair.Value);
                // As a material unloaded reads its file again (it draws the new values).
                else if (pair.Value is Material material) material.RevertTo((Material)pair.Key);
                else if (pair.Value is Texture2D texture)
                {
                    // Counted as updated once, then the import's count is the one it now has.
                    texture.IncrementUpdateCount();
                    if (texture.TakeImport((Texture2D)pair.Key) is string why)
                        Debug.LogWarning($"Unbound: {path} was imported again; its texture '{texture.name}' {why}");
                }
                else if (Compat.AssetPostprocessorParityMeasured && pair.Value is Texture2DArray array)
                {
                    array.IncrementUpdateCount();
                    if (array.TakeImport((Texture2DArray)pair.Key) is string why)
                        Debug.LogWarning($"Unbound: {path} was imported again; its texture '{array.name}' {why}");
                }
                else if (Compat.AssetPostprocessorParityMeasured && pair.Value is Texture3D volume)
                {
                    volume.IncrementUpdateCount();
                    if (volume.TakeImport((Texture3D)pair.Key) is string why)
                        Debug.LogWarning($"Unbound: {path} was imported again; its texture '{volume.name}' {why}");
                }
                else if (Compat.ImporterReimportMeasured && pair.Value is Shader shader)
                {
                    shader.TakeImport((Shader)pair.Key);
                }
                else if (Compat.ImporterReimportMeasured && pair.Value is ComputeShader compute)
                {
                    compute.TakeImport((ComputeShader)pair.Key);
                }
                else
                {
                    SwapContent(pair.Key, pair.Value);
                    // A sprite's texture is the kept one, not the new import's (destroyed next).
                    RemapReferences(pair.Value, Kept);
                }
            }
        }

        /// <summary>Why the asset's loaded objects cannot take a new import in place (a kind
        /// <see cref="TakesContentInPlace"/> does not take, a material variant or a sprite in an
        /// atlas), before it is read again; null when they can or nothing is loaded.</summary>
        internal static string LoadedRefusal(string guid)
        {
            if (!s_Files.TryGetValue(guid, out var loaded) || loaded == null) return null;
            foreach (var old in loaded.Objects.Values)
                if (old != null && !old.m_Destroyed && InPlaceRefusal(old, old) is string why) return why;
            return null;
        }

        /// <summary>The fields below Object of <paramref name="obj"/> (including any
        /// <see cref="ISharedAssetState"/> container) that hold an object <paramref name="map"/>
        /// replaces, given its replacement.</summary>
        static void RemapReferences(Object obj, Func<Object, Object> map) => RemapObjectFields(obj, map, typeof(Object));

        static void RemapObjectFields(object target, Func<Object, Object> map, Type stopAt)
        {
            for (var type = target.GetType(); type != null && type != stopAt; type = type.BaseType)
                foreach (var field in type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                {
                    if (typeof(ISharedAssetState).IsAssignableFrom(field.FieldType))
                    {
                        var state = field.GetValue(target);
                        if (state != null) RemapObjectFields(state, map, typeof(object));
                        continue;
                    }
                    if (field.IsInitOnly || !typeof(Object).IsAssignableFrom(field.FieldType)) continue;
                    var value = (Object)field.GetValue(target);
                    var mapped = map(value);
                    if (!ReferenceEquals(mapped, value)) field.SetValue(target, mapped);
                }
        }

        /// <summary>Why a loaded object cannot take its new import's copy in place, or null: not
        /// in the new import (or of another type), a kind not measured, or a material variant or a
        /// material with locked properties, whose variant state the file sets (unmeasured: the
        /// value copy would keep the old parent and overrides).</summary>
        internal static string InPlaceRefusal(Object old, Object copy)
        {
            if (copy == null || copy.GetType() != old.GetType()) return $"its {old.GetType().Name} '{old.name}' is not in its new import";
            if (!TakesContentInPlace(old))
                return $"Unbound takes a new import into loaded objects only for text assets, materials, imported 2D textures, their sprites, UI Toolkit documents and style sheets, and game scripts' objects, not a {old.GetType().Name}";
            if (old is Material a && copy is Material b && (a.isVariant || b.isVariant || a.HasLockedProperties || b.HasLockedProperties))
                return $"its material '{old.name}' is a material variant or has locked properties";
            // Bound to a packed atlas's page in Play mode: not measured.
            if ((old is Sprite s && s.m_AtlasBinding != null) || (copy is Sprite t && t.m_AtlasBinding != null))
                return $"its sprite '{old.name}' is packed in a sprite atlas";
            return null;
        }

        /// <summary>Whether a loaded object takes a new import's content in place (measured kinds:
        /// a game script's object as a YAML asset holds it, a text asset, a material, an imported or
        /// generated 2D texture and its sprites, a UI Toolkit document or style sheet, a
        /// DefaultAsset, which holds nothing).
        /// The engine's other script objects (panel settings, ...) build state the serialized
        /// values do not hold: not kept (unmeasured).</summary>
        internal static bool TakesContentInPlace(Object o) =>
            (o is ScriptableObject && o.GetType().Assembly != typeof(Object).Assembly && o.GetType().Assembly != EditorHooks.Current.EditorAssembly)
            || o.GetType() == typeof(UnityEngine.UIElements.VisualTreeAsset)
            || (Compat.UiToolkitScriptedImportersMeasured && (o.GetType() == typeof(UnityEngine.UIElements.StyleSheet) || o.GetType() == typeof(UnityEngine.UIElements.ThemeStyleSheet)))
            || (o is TextAsset && !EditorHooks.Current.IsMonoScript(o))
            || o.GetType() == typeof(Material)
            || o.GetType() == typeof(Texture2D) && ((Texture2D)o).IsImported
            || (Compat.AssetPostprocessorParityMeasured && ((o is Texture2DArray arr && arr.IsImported) || (o is Texture3D vol && vol.IsImported)))
            || o.GetType() == typeof(Sprite)
            || EditorHooks.Current.IsDefaultAsset(o)
            || (Compat.ImporterReimportMeasured && (o.GetType() == typeof(Shader) || o.GetType() == typeof(ComputeShader)));

        /// <summary>The fields below Object of <paramref name="kept"/> (and the fields of any
        /// <see cref="ISharedAssetState"/> containers, swapped in place so alias wrappers stay
        /// synchronized) traded between a new import's copy and the loaded object; the copy,
        /// destroyed next, takes the old one.</summary>
        internal static void SwapContent(Object copy, Object kept)
        {
            for (var type = kept.GetType(); type != null && type != typeof(Object); type = type.BaseType)
                foreach (var field in type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                {
                    var keptValue = field.GetValue(kept);
                    var copyValue = field.GetValue(copy);
                    if (keptValue is ISharedAssetState && copyValue is ISharedAssetState && keptValue.GetType() == copyValue.GetType())
                    {
                        SwapStateFields(copyValue, keptValue);
                        continue;
                    }
                    if (field.IsInitOnly) continue;
                    field.SetValue(kept, copyValue);
                    field.SetValue(copy, keptValue);
                }
        }

        static void SwapStateFields(object copy, object kept)
        {
            for (var type = kept.GetType(); type != null && type != typeof(object); type = type.BaseType)
                foreach (var field in type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                {
                    if (field.IsInitOnly) continue;
                    var value = field.GetValue(kept);
                    field.SetValue(kept, field.GetValue(copy));
                    field.SetValue(copy, value);
                }
        }

        /// <summary>The new import's own objects destroyed (not the asset's registered ones).</summary>
        internal static void DestroyFresh(LoadedFile fresh, Dictionary<(string, long), Object> registered)
        {
            foreach (var o in fresh.Objects.Values)
                if (o != null && !o.m_Destroyed && !registered.ContainsValue(o)) Object.DestroyImmediate(o, true);
        }

        /// <summary>The file read again as a new import whose objects are not the asset's (the
        /// loaded file and its registered objects, also returned, stay registered). When
        /// <paramref name="suppressCallbacks"/> is true, load-time validation, <c>OnValidate</c>,
        /// and <see cref="FileRead"/> are skipped on the temporary copy.</summary>
        internal static (LoadedFile Fresh, Dictionary<(string, long), Object> Registered) ReadFileAgain(string guid, bool suppressCallbacks = false)
        {
            var loaded = s_Files[guid];
            var objects = new Dictionary<(string, long), Object>();
            foreach (var pair in s_Objects) if (string.Equals(pair.Key.Item1, guid, StringComparison.OrdinalIgnoreCase)) objects[pair.Key] = pair.Value;
            s_Files.Remove(guid);
            bool addedReadingAgain = !string.IsNullOrEmpty(guid) && s_ReadingAgainGuids.Add(guid);
            using var _ = suppressCallbacks ? SuppressLoadCallbacksScope(guid) : null;
            try { return (LoadFile(guid), objects); }
            finally
            {
                if (addedReadingAgain) s_ReadingAgainGuids.Remove(guid);
                s_Files[guid] = loaded;
                var added = new List<(string, long)>();
                foreach (var key in s_Objects.Keys)
                    if (string.Equals(key.Item1, guid, StringComparison.OrdinalIgnoreCase) && !objects.ContainsKey(key))
                        added.Add(key);
                foreach (var key in added) RemoveCachedObject(key);
                foreach (var pair in objects) SetCachedObject(pair.Key, pair.Value);
            }
        }

        internal static IDisposable SuppressLoadCallbacksScope(string guid)
        {
            bool added = !string.IsNullOrEmpty(guid) && s_SuppressLoadCallbackGuids.Add(guid);
            return new CallbackScope(added ? guid : null);
        }

        sealed class CallbackScope : IDisposable
        {
            readonly string m_Guid;
            internal CallbackScope(string guid) => m_Guid = guid;
            public void Dispose() { if (m_Guid != null) s_SuppressLoadCallbackGuids.Remove(m_Guid); }
        }

        static bool IsReadingAgain(string guid) => !string.IsNullOrEmpty(guid) && s_ReadingAgainGuids.Contains(guid);
        static bool IsSuppressingLoadCallbacks(string guid) => !string.IsNullOrEmpty(guid) && s_SuppressLoadCallbackGuids.Contains(guid);

        static Object s_UnloadingAsset;

        internal static bool IsUnloading(Object obj) => ReferenceEquals(obj, s_UnloadingAsset);
        static readonly HashSet<string> s_ReadingAgainGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> s_SuppressLoadCallbackGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal static Func<string, bool> AssetExistsOverride;

        static void RegisterObject(string guid, long fileId, Object obj)
        {
            var key = (guid, fileId);
            SetCachedObject(key, obj);
            if (IsReadingAgain(guid) || obj.m_InstanceID == 0) return;
            if (Compat.PersistentAssetInstanceIdsMeasured && s_AssetIds.TryGetValue(key, out int stableId))
            {
                if (obj.m_InstanceID != stableId)
                {
                    if (ObjectRegistry.FindById(stableId) == null)
                    {
                        ObjectRegistry.ReassignId(obj, stableId);
                        s_IdLocations[stableId] = key;
                    }
                    else
                    {
                        s_IdLocations.Remove(stableId);
                        s_MainAssetIds.Remove(stableId);
                        s_NonSubAssetIds.Remove(stableId);
                        s_AssetIds[key] = obj.m_InstanceID;
                        s_IdLocations[obj.m_InstanceID] = key;
                    }
                }
            }
            else
            {
                if (s_AssetIds.TryGetValue(key, out int previousId) && previousId != obj.m_InstanceID)
                {
                    s_IdLocations.Remove(previousId);
                    s_MainAssetIds.Remove(previousId);
                    s_NonSubAssetIds.Remove(previousId);
                }
                s_AssetIds[key] = obj.m_InstanceID;
                s_IdLocations[obj.m_InstanceID] = key;
            }
        }

        internal static void OnAssetDestroyed(Object obj)
        {
            if (obj is null || IsUnloading(obj)) return;
            int id = obj.m_InstanceID;
            s_MainAssetIds.Remove(id);
            s_NonSubAssetIds.Remove(id);
            if (!s_IdLocations.Remove(id, out var loc)) return;
            if (s_AssetIds.TryGetValue(loc, out int mapped) && mapped == id)
                s_AssetIds.Remove(loc);
            // Also clear any secondary fileId alias pointing at the same instance ID (e.g. SpriteAtlas v2).
            List<(string Guid, long FileId)> aliases = null;
            foreach (var kv in s_AssetIds)
            {
                if (kv.Value == id)
                {
                    aliases ??= new List<(string, long)>();
                    aliases.Add(kv.Key);
                }
            }
            if (aliases != null)
            {
                foreach (var alias in aliases)
                    s_AssetIds.Remove(alias);
            }
        }

        static bool AssetExists(string guid, long fileId)
        {
            if (s_Files.TryGetValue(guid, out var file))
                return file != null
                    && ((file.Objects.TryGetValue(fileId, out var obj) && obj is not null && !obj.m_Destroyed)
                        || (file.UnloadedObjects != null && file.UnloadedObjects.ContainsKey(fileId))
                        || (file.DomainEvictedSubAssets != null && file.DomainEvictedSubAssets.Contains(fileId)));
            if (AssetExistsOverride != null) return AssetExistsOverride(guid);
            return Native.IsReady && EditorHooks.Current.AssetDatabaseLists(guid);
        }

        internal static bool TryGetPersistentLocation(int instanceId, out string guid, out long fileId)
        {
            if (Compat.PersistentAssetInstanceIdsMeasured
                && s_IdLocations.TryGetValue(instanceId, out var loc)
                && AssetExists(loc.Guid, loc.FileId))
            {
                guid = loc.Guid;
                fileId = loc.FileId;
                return true;
            }
            guid = null;
            fileId = 0;
            return false;
        }

        internal static bool HasPersistentId(int instanceId) =>
            TryGetPersistentLocation(instanceId, out _, out _);

        internal static bool IsKnownMainAssetId(int instanceId) => s_MainAssetIds.Contains(instanceId);

        internal static bool IsNonSubAssetId(int instanceId) => s_NonSubAssetIds.Contains(instanceId);

        internal static void RecordFileRoles(LoadedFile file)
        {
            if (file == null) return;
            foreach (var obj in file.Objects.Values)
            {
                if (obj == null || obj.m_InstanceID == 0) continue;
                if (ReferenceEquals(obj, file.MainObject))
                {
                    s_MainAssetIds.Add(obj.m_InstanceID);
                    s_NonSubAssetIds.Remove(obj.m_InstanceID);
                }
                else
                {
                    s_MainAssetIds.Remove(obj.m_InstanceID);
                    if (obj is Component || (obj is GameObject go && go.m_IsPrefabAsset) || (obj.hideFlags & HideFlags.HideInHierarchy) != 0)
                        s_NonSubAssetIds.Add(obj.m_InstanceID);
                    else
                        s_NonSubAssetIds.Remove(obj.m_InstanceID);
                }
            }
        }

        /// <summary>Returns the main asset's instance ID for <paramref name="guid"/>, reserving a
        /// stable asset ID without loading the file whenever the main object's fileID is known from
        /// metadata (matches Unity 6000.0.71f1, tests/projects/assetdbhelpers mainId.*).</summary>
        internal static int GetOrReserveMainInstanceId(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return 0;
            if (s_Files.TryGetValue(guid, out var loaded))
            {
                if (loaded?.MainObject != null && !loaded.MainObject.m_Destroyed)
                    return loaded.MainObject.GetInstanceID();
                if (loaded != null && loaded.MainFileId != 0
                    && s_AssetIds.TryGetValue((loaded.Guid ?? guid, loaded.MainFileId), out int unloadedMainId))
                    return unloadedMainId;
                return 0;
            }
            if (!TryInfo(guid, out var info) || info == null) return 0;
            long mainFileId = UnloadedMainFileId(info);
            if (Compat.PersistentAssetInstanceIdsMeasured && mainFileId != 0)
            {
                var key = (guid, mainFileId);
                if (!s_AssetIds.TryGetValue(key, out int id))
                {
                    id = ObjectRegistry.ReserveAssetId();
                    s_AssetIds[key] = id;
                    s_IdLocations[id] = key;
                }
                s_MainAssetIds.Add(id);
                s_NonSubAssetIds.Remove(id);
                return id;
            }
            if (Compat.PersistentAssetInstanceIdsMeasured)
                Stubs.Ignored($"UnityEditor.AssetDatabase.GetMainAssetInstanceID({info.Kind})", "loads the asset to discover its main fileID");
            return LoadMain(guid, null)?.GetInstanceID() ?? 0;
        }

        internal static long UnloadedMainFileId(AssetInfo info)
        {
            string kind = info.Kind;
            if (kind == "scripted" && !EditorHooks.Current.ImportsScriptedAsset(info.Importer, info.ImporterFileId, info.Path, info.ImporterOverride))
                kind = info.ListedKind;
            switch (kind)
            {
                case "yaml":
                    return info.MainFileId;
                case "texture":
                    return EditorHooks.Current.GetTextureImporterMainFileId(info.Path) ?? 0;
                case "text":
                    return EditorHooks.Current.ImporterOf(info.Path) == "PackageManifestImporter"
                        ? SceneConstants.PackageManifestFileId
                        : AssetImporters.TextAssetFileId;
                case "shader":
                    return AssetImporters.ShaderFileId;
                case "script":
                    return AssetImporters.MonoScriptFileId;
                case "folder":
                case "scene":
                case "unknown":
                case "plugin":
                    return SceneConstants.DefaultAssetFileId;
                case "audio":
                    return AudioClipImporter.AudioClipFileId;
                case "font":
                    return FontImporter.FontFileId;
                case "video":
                    return AssetImporters.VideoClipFileId;
                case "uxml":
                    return Unbound.UIElements.UxmlImporter.VisualTreeAssetFileId;
                case "uss":
                    return Unbound.UIElements.UiImporters.StyleSheetFileId;
                case "tss":
                    return Unbound.UIElements.UiImporters.ThemeStyleSheetFileId;
                case "compute":
                    return ComputeShaderImporter.FileId;
                case "raytrace":
                    return Compat.RayTracingShaderFileId;
                default:
                    return 0;
            }
        }

        internal static Object FindOrReloadById(int instanceId)
        {
            var live = ObjectRegistry.FindById(instanceId);
            if (live != null) return Reloaded(live);
            if (TryGetPersistentLocation(instanceId, out var guid, out var fileId))
                return Load(guid, fileId, null);
            return null;
        }

        internal static void ForgetPersistentIds(string guid)
        {
            var keys = new List<(string, long)>();
            foreach (var key in s_AssetIds.Keys)
                if (string.Equals(key.Item1, guid, StringComparison.OrdinalIgnoreCase)) keys.Add(key);
            foreach (var key in keys)
            {
                if (s_AssetIds.Remove(key, out int id))
                {
                    s_IdLocations.Remove(id);
                    s_MainAssetIds.Remove(id);
                    s_NonSubAssetIds.Remove(id);
                }
            }
        }

        /// <summary>Forgets every loaded asset (a domain reload or a content change).</summary>
        internal static void Clear()
        {
            foreach (var f in s_Files.Values)
            {
                if (f?.DeferredPrefabRoot != null)
                {
                    f.DeferredPrefabRoot.ClearDeferredPrefabMarker();
                    f.DeferredPrefabRoot = null;
                }
            }
            s_Files.Clear();
            ClearCachedObjects();
            s_AssetIds.Clear();
            s_IdLocations.Clear();
            s_MainAssetIds.Clear();
            s_NonSubAssetIds.Clear();
        }

        /// <summary>Makes an already built file and its objects loaded, as reading it would (tests).</summary>
        internal static void AddLoaded(LoadedFile file)
        {
            foreach (var pair in file.Objects) RegisterObject(file.Guid, pair.Key, pair.Value);
            RecordFileRoles(file);
            s_Files[file.Guid] = file;
        }

        /// <summary>Builds and registers a YAML asset from pre-parsed documents (used to restore
        /// dirty in-memory YAML assets across the Edit-to-Play startup reload handoff).</summary>
        internal static LoadedFile LoadYamlFromDocuments(string guid, string path, long mainFileId, List<YDocument> documents)
        {
            if (string.IsNullOrEmpty(guid) || documents == null) return null;
            EvictForDomainReload(guid);
            void Publish(LoadedFile f)
            {
                if (mainFileId != 0 && f.Objects.TryGetValue(mainFileId, out var main)) f.MainObject = main;
                f.Guid = guid;
                f.Path = path;
                foreach (var pair in f.Objects) RegisterObject(guid, pair.Key, pair.Value);
                RecordFileRoles(f);
                s_Files[guid] = f;
            }
            var file = ObjectGraphBuilder.Build(documents, path, guid, ObjectGraphBuilder.Kind.Asset, null, Publish);
            if (file == null) return null;
            if (mainFileId != 0 && file.Objects.TryGetValue(mainFileId, out var resolvedMain)) file.MainObject = resolvedMain;
            file.Guid = guid;
            file.Path = path;
            foreach (var pair in file.Objects)
            {
                RegisterObject(guid, pair.Key, pair.Value);
                pair.Value.m_InNativeFile = true;
                if (string.IsNullOrEmpty(pair.Value.m_Name) && pair.Value == file.MainObject && !EditorHooks.Current.IsDefaultAsset(pair.Value))
                    pair.Value.m_Name = System.IO.Path.GetFileNameWithoutExtension(path);
            }
            RecordFileRoles(file);
            s_Files[guid] = file;
            EditorHooks.Current.ValidateLoadedMaterials(file);
            return file;
        }

        /// <summary>Registers the objects of a loaded file again after an import changed them:
        /// the file ids it gave up are forgotten, its objects found by their file ids.</summary>
        internal static void RefreshObjects(LoadedFile file, List<long> removed)
        {
            foreach (long id in removed)
                if (!file.Objects.ContainsKey(id))
                {
                    var key = (file.Guid, id);
                    RemoveCachedObject(key);
                    if (!IsReadingAgain(file.Guid) && s_AssetIds.Remove(key, out int instanceId))
                    {
                        s_IdLocations.Remove(instanceId);
                        s_MainAssetIds.Remove(instanceId);
                        s_NonSubAssetIds.Remove(instanceId);
                    }
                }
            foreach (var pair in file.Objects) RegisterObject(file.Guid, pair.Key, pair.Value);
            RecordFileRoles(file);
        }

        /// <summary>An asset an editor API wrote from live objects (AssetDatabase.CreateAsset): its
        /// file is loaded as <paramref name="main"/>, which becomes the asset's main object.</summary>
        internal static LoadedFile Adopt(string guid, string path, Object main, long mainFileId)
        {
            Invalidate(guid);
            var file = new LoadedFile { Guid = guid, Path = path, MainObject = main };
            s_Files[guid] = file;
            AddObject(file, main, mainFileId);
            RecordFileRoles(file);
            return file;
        }

        /// <summary>A live object made part of a loaded asset file (AssetDatabase.AddObjectToAsset).</summary>
        internal static void AddObject(LoadedFile file, Object o, long fileId)
        {
            file.Objects[fileId] = o;
            RegisterObject(file.Guid, fileId, o);
            o.IsPersistentAsset = true;
            RecordFileRoles(file);
        }

        /// <summary>A live object taken out of a loaded asset file again
        /// (AssetDatabase.RemoveObjectFromAsset): it lives on as an object of no asset.</summary>
        internal static void RemoveObject(LoadedFile file, Object o, long fileId)
        {
            file.Objects.Remove(fileId);
            var key = (file.Guid, fileId);
            RemoveCachedObject(key);
            if (s_AssetIds.Remove(key, out int id))
            {
                s_IdLocations.Remove(id);
                s_MainAssetIds.Remove(id);
                s_NonSubAssetIds.Remove(id);
            }
            if (ReferenceEquals(file.MainObject, o)) file.MainObject = null;
            o.IsPersistentAsset = false;
        }

        static void EvictFileObjectsForDomainReload(LoadedFile file)
        {
            if (file == null) return;
            // Clear dirtiness and mark every evicted object destroyed before running
            // OnEngineDestroy/ObjectDispatch so component teardown (e.g. Canvas.OnEngineDestroy)
            // matches Object.MarkDestroyed's invariant and never sends callbacks into prefabs.
            foreach (var obj in file.Objects.Values)
            {
                if (obj is null) continue;
                EditorHooks.Current.ClearDirty(obj);
                obj.m_Destroyed = true;
            }
            bool separateMain = file.MainObject is not null && !file.Objects.ContainsValue(file.MainObject);
            if (separateMain)
            {
                EditorHooks.Current.ClearDirty(file.MainObject);
                file.MainObject.m_Destroyed = true;
            }
            foreach (var obj in file.Objects.Values)
            {
                if (obj is null) continue;
                if (obj is Shader evictedShader) Shader.Unregister(evictedShader);
                if (obj is GameObject evictedGo) SceneRegistry.RemoveRoot(evictedGo);
                ObjectDispatch.Destroyed(obj);
                if (obj is Component comp) comp.OnEngineDestroy();
                ObjectRegistry.Unregister(obj);
            }
            if (separateMain)
            {
                if (file.MainObject is Shader evictedMainShader) Shader.Unregister(evictedMainShader);
                if (file.MainObject is GameObject evictedMainGo) SceneRegistry.RemoveRoot(evictedMainGo);
                ObjectDispatch.Destroyed(file.MainObject);
                if (file.MainObject is Component mainComp) mainComp.OnEngineDestroy();
                ObjectRegistry.Unregister(file.MainObject);
            }
        }

        /// <summary>Surgically evicts only the listed domain-assembly sub-assets from
        /// <paramref name="file"/> across a domain reload while keeping the file's pure-engine main
        /// object and pure-engine siblings cached and live. Records the evicted numeric file IDs on
        /// <see cref="LoadedFile.DomainEvictedSubAssets"/> for lazy re-hydration on demand.</summary>
        internal static void EvictDomainSubAssetsForDomainReload(LoadedFile file, List<long> subAssetFileIds)
        {
            if (file == null || subAssetFileIds == null || subAssetFileIds.Count == 0) return;
            var evicted = new List<Object>(subAssetFileIds.Count);
            for (int i = 0; i < subAssetFileIds.Count; i++)
            {
                long id = subAssetFileIds[i];
                if (!file.Objects.Remove(id, out var obj)) continue;
                file.SourceObjects?.Remove(obj);
                if (!string.IsNullOrEmpty(file.Guid))
                    RemoveCachedObject((file.Guid, id));
                (file.DomainEvictedSubAssets ??= new HashSet<long>()).Add(id);
                if (obj is null) continue;
                EditorHooks.Current.ClearDirty(obj);
                obj.m_Destroyed = true;
                evicted.Add(obj);
            }
            for (int i = 0; i < evicted.Count; i++)
            {
                var obj = evicted[i];
                if (obj is Shader evictedShader) Shader.Unregister(evictedShader);
                if (obj is GameObject evictedGo) SceneRegistry.RemoveRoot(evictedGo);
                ObjectDispatch.Destroyed(obj);
                if (obj is Component comp) comp.OnEngineDestroy();
                ObjectRegistry.Unregister(obj);
            }
        }

        /// <summary>Forgets one file across a domain reload without marking it imported in this
        /// session, preserving stable asset instance IDs and unregistering its old-domain objects.</summary>
        internal static void EvictForDomainReload(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return;
            if (s_Files.TryGetValue(guid, out var file))
                EvictFileObjectsForDomainReload(file);
            UnityEngine.U2D.SpriteAtlasPacking.ClearSpriteReferences(guid);
            if (s_Files.Remove(guid))
            {
                var keys = new List<(string, long)>();
                foreach (var key in s_Objects.Keys) if (string.Equals(key.Item1, guid, StringComparison.OrdinalIgnoreCase)) keys.Add(key);
                foreach (var key in keys) RemoveCachedObject(key);
            }
        }

        /// <summary>Batch-evicts a set of GUIDs across a domain reload in a single O(N) pass over
        /// <c>s_Objects</c> instead of an O(M*N) scan per evicted file. Normalizes <paramref name="guids"/>
        /// to <see cref="StringComparer.OrdinalIgnoreCase"/> if needed to match <see cref="EvictForDomainReload"/>.</summary>
        internal static void EvictForDomainReloadBatch(HashSet<string> guids)
        {
            if (guids == null || guids.Count == 0) return;
            var lookup = ReferenceEquals(guids.Comparer, StringComparer.OrdinalIgnoreCase)
                ? guids
                : new HashSet<string>(guids, StringComparer.OrdinalIgnoreCase);
            bool removedAny = false;
            foreach (var guid in lookup)
            {
                if (string.IsNullOrEmpty(guid)) continue;
                if (s_Files.TryGetValue(guid, out var file))
                    EvictFileObjectsForDomainReload(file);
                if (s_Files.Remove(guid))
                    removedAny = true;
            }
            UnityEngine.U2D.SpriteAtlasPacking.ClearAllSpriteReferences();
            if (!removedAny || s_Objects.Count == 0) return;
            var keys = new List<(string, long)>();
            foreach (var key in s_Objects.Keys)
                if (lookup.Contains(key.Item1)) keys.Add(key);
            for (int i = 0; i < keys.Count; i++) RemoveCachedObject(keys[i]);
        }

        /// <summary>Evicts any remaining domain objects or plugin <c>MonoScript</c>s holding a
        /// type from <paramref name="oldContext"/> that were cached directly in <c>s_Objects</c>
        /// without an entry in <c>s_Files</c> (for example plugin-DLL script sub-assets loaded via
        /// <see cref="Load"/>), so they neither pin the collectible load context nor return stale
        /// old-domain types after reload.</summary>
        internal static void EvictStrayDomainObjectsForDomainReload(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null || s_Objects.Count == 0) return;
            List<(string Guid, long FileId)> keys = null;
            List<Object> objs = null;
            foreach (var pair in s_Objects)
            {
                var obj = pair.Value;
                if (obj is null) continue;
                if (GameDomain.BelongsTo(obj.GetType(), oldContext)
                    || EditorHooks.Current.MonoScriptHoldsDomainType(obj, oldContext))
                {
                    (keys ??= new List<(string, long)>()).Add(pair.Key);
                    (objs ??= new List<Object>()).Add(obj);
                }
            }
            if (keys == null) return;
            for (int i = 0; i < keys.Count; i++)
            {
                var key = keys[i];
                var obj = objs[i];
                RemoveCachedObject(key);
                if (s_Files.TryGetValue(key.Guid, out var file) && file != null)
                {
                    file.Objects.Remove(key.FileId);
                    file.SourceObjects?.Remove(obj);
                    if (ReferenceEquals(file.MainObject, obj)) file.MainObject = null;
                }
            }
            for (int i = 0; i < objs.Count; i++)
            {
                var obj = objs[i];
                EditorHooks.Current.ClearDirty(obj);
                obj.m_Destroyed = true;
                ObjectDispatch.Destroyed(obj);
                ObjectRegistry.Unregister(obj);
            }
        }

        /// <summary>Forgets one file so that the next load reads it again (hot reload of content);
        /// that load is an import of this session. When <paramref name="invalidateArtifactCache"/>
        /// is true (explicit reimports, overwrites, deletions), also clears any persisted scripted
        /// or compiled-VFX artifact cache entry so the next load re-executes the importer.</summary>
        internal static void Invalidate(string guid, bool invalidateArtifactCache = true)
        {
            BumpPrefabAssetRevision();
            InvalidateInfo(guid);
            UnityEngine.U2D.SpriteAtlasPacking.ClearSpriteReferences(guid);
            EditorHooks.Current.InvalidateCachesForReimport(guid, invalidateArtifactCache);
            ImportedInSession(guid);
            if (s_Files.Remove(guid, out var file))
            {
                if (file != null)
                {
                    file.DeferredPrefabRoot?.ClearDeferredPrefabMarker();
                    file.DeferredPrefabRoot = null;
                    if (file.MainObject is Shader mainShader) Shader.Unregister(mainShader);
                    foreach (var obj in file.Objects.Values)
                        if (obj is Shader shader) Shader.Unregister(shader);
                }
                var keys = new List<(string, long)>();
                foreach (var key in s_Objects.Keys) if (string.Equals(key.Item1, guid, StringComparison.OrdinalIgnoreCase)) keys.Add(key);
                foreach (var key in keys) RemoveCachedObject(key);
            }
        }
    }
}
