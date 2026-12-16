using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Unbound.Runtime;
using UnityEditor.AssetImporters;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>
    /// The postprocessors of a model's and a prefab's import, as the Editor runs them (matches the
    /// Unity 6000.0.71f1 Editor, tests/projects/assetpostprocessors). Unbound imports such an asset
    /// as it first loads or a scene first expands it, when the project's postprocessors change that
    /// kind of import: the native side then gives the asset's documents without their changes
    /// (<c>raw:</c>), the managed engine builds its objects and runs the callbacks on them, and
    /// hands the native expansion what changed (<see cref="Answer"/>), so scene and prefab
    /// instances get the postprocessed hierarchy too.
    ///
    /// A model: per top-level node in the file's order, depth first, each node's renderer slots
    /// (a "Standard (Legacy)" material: OnPostprocessMaterial of the file's material, then
    /// OnAssignMaterialModel, and when that gave no material, OnPostprocessMaterial once more the
    /// first time the import makes that material; "Import via MaterialDescription": the
    /// description preprocessors around OnAssignMaterialModel the same way; a material the model
    /// does not make, such as the default one: OnAssignMaterialModel alone), then the node's
    /// OnPostprocessGameObjectWithUserProperties, then its children; OnPostprocessMeshHierarchy
    /// after each top-level node. The top-level nodes are roots meanwhile (a single top-level node
    /// is the root, under its name in the file), the children in the file's order. Then
    /// OnPostprocessAnimation per clip and OnPostprocessModel. The first material
    /// OnAssignMaterialModel returns ends that slot's calls; a material only such slots use is not
    /// made (unmeasured). Afterwards the hierarchy is sorted by name (with
    /// <c>sortHierarchyByName</c>) and its objects take the fileIDs of their final paths.
    /// OnPreprocessAnimation runs with the model's preprocessors, before Unbound's import (the
    /// Editor calls it before OnPostprocessAnimation; the settings it sets are needed earlier).
    ///
    /// A prefab: OnPreprocessAsset, then OnPostprocessPrefab with its root; the prefabs it nests
    /// (and a variant's base) are imported with their own changes first. An object a prefab's
    /// postprocessor adds gets a fileID derived from the asset and its place (the Editor's rule is
    /// unmeasured).
    /// </summary>
    internal static class HierarchyPostprocessing
    {
        static List<(int, Type, MethodInfo)> MeshHierarchyHooks => AssetPostprocessing.Hooks("OnPostprocessMeshHierarchy", typeof(GameObject));
        static List<(int, Type, MethodInfo)> AssignHooks => AssetPostprocessing.Hooks("OnAssignMaterialModel", typeof(Material), typeof(Renderer));
        static List<(int, Type, MethodInfo)> MaterialHooks => AssetPostprocessing.Hooks("OnPostprocessMaterial", typeof(Material));
        static List<(int, Type, MethodInfo)> UserPropertyHooks => AssetPostprocessing.Hooks("OnPostprocessGameObjectWithUserProperties", typeof(GameObject), typeof(string[]), typeof(object[]));
        static List<(int, Type, MethodInfo)> CameraDescriptionHooks => AssetPostprocessing.Hooks("OnPreprocessCameraDescription", typeof(CameraDescription), typeof(Camera), typeof(AnimationClip[]));
        static List<(int, Type, MethodInfo)> LightDescriptionHooks => AssetPostprocessing.Hooks("OnPreprocessLightDescription", typeof(LightDescription), typeof(Light), typeof(AnimationClip[]));
        static List<(int, Type, MethodInfo)> AnimatedUserPropertyHooks => AssetPostprocessing.Hooks("OnPostprocessGameObjectWithAnimatedUserProperties", typeof(GameObject), typeof(EditorCurveBinding[]));
        static List<(int, Type, MethodInfo)> PreprocessAnimationHooks => AssetPostprocessing.Hooks("OnPreprocessAnimation");
        static List<(int, Type, MethodInfo)> AnimationHooks => AssetPostprocessing.Hooks("OnPostprocessAnimation", typeof(GameObject), typeof(AnimationClip));
        static List<(int, Type, MethodInfo)> ModelHooks => AssetPostprocessing.Hooks("OnPostprocessModel", typeof(GameObject));
        static List<(int, Type, MethodInfo)> PrefabHooks => AssetPostprocessing.Hooks("OnPostprocessPrefab", typeof(GameObject));

        /// <summary>Whether the postprocessors change model imports.</summary>
        internal static bool Models =>
            MeshHierarchyHooks.Count > 0 || AssignHooks.Count > 0 || MaterialHooks.Count > 0 || UserPropertyHooks.Count > 0
            || AnimationHooks.Count > 0 || ModelHooks.Count > 0
            || (Compat.AssetPostprocessorParityMeasured && (
                CameraDescriptionHooks.Count > 0
                || LightDescriptionHooks.Count > 0
                || AnimatedUserPropertyHooks.Count > 0
                || PreprocessAnimationHooks.Count > 0));

        /// <summary>Whether the postprocessors change prefab imports.</summary>
        internal static bool Prefabs => PrefabHooks.Count > 0;

        /// <summary>Whether a prefab's import calls a user postprocessor (OnPreprocessAsset, which
        /// every asset's import starts with, or OnPostprocessPrefab).</summary>
        internal static bool PrefabImportsCalled => Prefabs || AssetPostprocessing.HasUserOnPreprocessAsset();

        /// <summary>Tells the native expansion which imports the postprocessors are called on.</summary>
        internal static void Announce()
        {
            try
            {
                string hash = GameDomain.AllAssembliesContentHash ?? "";
                bool preprocessPrefabs = !Prefabs && AssetPostprocessing.HasUserOnPreprocessAsset();
                Native.Call("postprocessors", "{\"models\":" + (Models ? "true" : "false")
                    + ",\"prefabs\":" + (Prefabs ? "true" : "false")
                    + ",\"preprocess_prefabs\":" + (preprocessPrefabs ? "true" : "false")
                    + ",\"assemblies_hash\":\"" + hash + "\"}");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: scenes expand models and prefabs without their postprocessors' changes ({e.Message})");
            }
        }

        /// <summary>What the postprocessors of the model or prefab <paramref name="guid"/> changed,
        /// for the native expansion (<c>imported_prefabs.rs</c>): header lines of the import's
        /// objects outside the hierarchy (instances reference the loaded ones), of the objects the
        /// postprocessors removed and of those whose fileIDs changed, then the documents of the
        /// changed and added objects.</summary>
        internal static string Answer(string guid)
        {
            // Importing makes objects, which only the main thread may.
            if (!PlayerLoopDriver.IsMainThread)
                throw new InvalidOperationException("a model's or prefab's postprocessors run on the main thread only");
            return Answer(guid, AssetDatabaseRuntime.Info(guid));
        }

        internal static string Answer(string guid, AssetDatabaseRuntime.AssetInfo info)
        {
            // A prefab whose import only OnPreprocessAsset is called on: nothing changes.
            if (info?.Kind == "prefab" && !Prefabs)
            {
                AssetPostprocessing.EnsurePreprocessed(info.Path, "prefab", guid);
                AssetPostprocessing.EndSession(info.Path);
                return "";
            }
            var file = AssetDatabaseRuntime.LoadFile(guid) ?? throw new InvalidOperationException("the asset did not import");
            return file.PostprocessAnswer ?? "";
        }

        /// <summary>The import's callbacks on the loaded <paramref name="file"/> (read from its
        /// documents without postprocessing), and what they changed.</summary>
        internal static void Run(LoadedFile file, bool model)
        {
            AssetPostprocessing.EnsurePreprocessedForPostprocess(file.Path, model ? "model" : "prefab", file.Guid);
            var session = AssetPostprocessing.Session(file.Path);
            using var callbacks = AssetDatabaseRuntime.ImportCallbacks(file.Guid);
            try
            {
                if (!(file.MainObject is GameObject root)) return;
                var (oldIds, assets) = ImportedPrefabDocuments.References(file, root);
                var before = new Dictionary<Object, string>(ReferenceEqualityComparer.Instance);
                // Other files' objects the documents reference, found once for the pass.
                var located = new Dictionary<Object, string>(ReferenceEqualityComparer.Instance);
                // Components Unbound cannot write: their fields, to tell whether a postprocessor
                // changed them.
                var unwritable = new Dictionary<Object, string>(ReferenceEqualityComparer.Instance);
                foreach (var o in HierarchyObjects(root))
                {
                    before[o] = ImportedPrefabDocuments.Document(o, oldIds[o], oldIds, assets, located);
                    if (before[o] == null) unwritable[o] = Fields(o);
                }
                List<Material> dropped;
                // What the callbacks mark dirty is the import's, not a change to save into the
                // asset's source: the file's objects keep the dirtiness they had (unmeasured).
                var dirtyBefore = new HashSet<int>(EditorUtility.DirtyIds);
                try
                {
                    using (ScriptedImports.Scope())
                        dropped = model ? RunModel(file, root, session) : RunPrefab(file, root, session);
                    // Undo's records make their objects dirty when flushed: the callbacks' too. The flush
                    // takes every pending record, those made before the load included, so their
                    // instances' modifications are recorded at the load (unmeasured).
                    Undo.FlushDirtiness();
                }
                finally
                {
                    foreach (var o in HierarchyObjects(root))
                        if (o != null && !dirtyBefore.Contains(o.GetInstanceID())) EditorUtility.ClearDirty(o);
                    foreach (var o in file.Objects.Values)
                        if (o is not null && !o.m_Destroyed && !dirtyBefore.Contains(o.GetInstanceID())) EditorUtility.ClearDirty(o);
                }
                // Refresh sub-asset fileID map after model postprocessing (OnPreprocessAnimation
                // may have reloaded clips with new fileIDs referenced by Legacy Animation).
                if (model && Compat.AssetPostprocessorParityMeasured)
                    (_, assets) = ImportedPrefabDocuments.References(file, root);
                file.PostprocessAnswer = Changes(file, root, model, oldIds, assets, before, dropped, located);
                foreach (var (o, fields) in unwritable)
                    if (o != null && Fields(o) != fields && s_Unkept.Add(o.GetType()))
                        Debug.LogWarning($"Unbound: {file.Path}: a postprocessor changed its {o.GetType().Name} '{o.name}', which cannot be written as a document yet: scene and prefab instances of the asset keep the import's (reported once per class)");
            }
            catch (Exception e)
            {
                // Scene and prefab instances then expand without the postprocessors' changes.
                Debug.LogError($"Unbound: {file.Path}: running its postprocessors failed; scenes expand it without their changes ({e.GetType().Name}: {e.Message})");
            }
            finally
            {
                // A material whose description waited for the pass is made even when it failed.
                foreach (var o in file.Objects.Values)
                    if (o is Material m && ModelMaterialImport.TakeDeferred(m) is MaterialDescription description)
                    {
                        ModelMaterialImport.Describe(session, description, m);
                        MaterialValidation.DeferImportedEditor(m);
                    }
                AssetPostprocessing.EndSession(file.Path);
            }
        }

        static readonly HashSet<Type> s_Unkept = new HashSet<Type>();

        internal static void ClearDomainCaches() => s_Unkept.Clear();

        /// <summary>The values of an object's fields (and of the arrays and lists they hold), to
        /// compare an object before and after the callbacks: references by identity.</summary>
        internal static string Fields(Object o)
        {
            var sb = new StringBuilder();
            AppendFields(sb, o, typeof(Object), new HashSet<object>(ReferenceEqualityComparer.Instance), 0);
            return sb.ToString();
        }

        /// <summary>How deep plain objects (of reference types) a component holds are followed: its
        /// modules, their curves and gradients. Values (structs) are always followed: they cannot
        /// form cycles, and a boxed copy has no identity to compare.</summary>
        const int FieldDepth = 6;

        static void AppendFields(StringBuilder sb, object o, Type stop, HashSet<object> seen, int depth)
        {
            for (var type = o.GetType(); type != null && type != stop && type != typeof(object); type = type.BaseType)
                foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    Append(sb, field.GetValue(o), seen, depth);
                    sb.Append(';');
                }
        }

        /// <summary>A value: engine objects by identity, plain objects by their fields, lists by
        /// their items.</summary>
        static void Append(StringBuilder sb, object value, HashSet<object> seen, int depth)
        {
            switch (value)
            {
                case null:
                    sb.Append("null,");
                    return;
                case string text:
                    sb.Append(text).Append(',');
                    return;
                case Object engine:
                    sb.Append('#').Append(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(engine)).Append(',');
                    return;
                case Delegate:
                    return;
            }
            var type = value.GetType();
            if (type.IsPrimitive || type.IsEnum)
            {
                sb.Append(value).Append(',');
                return;
            }
            if (!type.IsValueType && (depth >= FieldDepth || !seen.Add(value)))
            {
                sb.Append('#').Append(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value)).Append(',');
                return;
            }
            sb.Append('{');
            if (value is System.Collections.IEnumerable items)
                foreach (var item in items) Append(sb, item, seen, depth + 1);
            else
                AppendFields(sb, value, typeof(object), seen, depth + 1);
            sb.Append('}');
        }

        static List<Material> RunPrefab(LoadedFile file, GameObject root, ImportSession session)
        {
            AssetPostprocessing.EnsurePreprocessed(file.Path, "prefab", file.Guid);
            AssetPostprocessorHooks.Run(PrefabHooks, session, new object[] { root });
            // After all OnPostprocessPrefab hooks run, the prefab asset's root keeps the file stem
            // (matches the Unity 6000.0.71f1 Editor, tests/projects/prefabrootname post.*).
            if (!string.IsNullOrEmpty(file.Path))
                root.m_Name = System.IO.Path.GetFileNameWithoutExtension(file.Path);
            return new List<Material>();
        }

        // ------------------------------------------------------------------ models

        sealed class AnimatedUserPropEntry
        {
            internal GameObject GameObject;
            internal string Take;
            internal string Name;
            internal Keyframe[] Keys;
        }

        sealed class ModelPass
        {
            internal ImportSession Session;
            internal bool Legacy;
            internal readonly Dictionary<GameObject, (string[], object[])> UserProperties =
                new Dictionary<GameObject, (string[], object[])>(ReferenceEqualityComparer.Instance);
            internal readonly Dictionary<GameObject, NodeDescriptionStore> Cameras =
                new Dictionary<GameObject, NodeDescriptionStore>(ReferenceEqualityComparer.Instance);
            internal readonly Dictionary<GameObject, NodeDescriptionStore> Lights =
                new Dictionary<GameObject, NodeDescriptionStore>(ReferenceEqualityComparer.Instance);
            internal readonly List<AnimatedUserPropEntry> AnimatedUserProperties = new List<AnimatedUserPropEntry>();
            internal readonly Dictionary<string, float> TakeStartSeconds = new Dictionary<string, float>(StringComparer.Ordinal);
            internal readonly Dictionary<string, (float Start, float Length)> ClipRanges = new Dictionary<string, (float, float)>(StringComparer.Ordinal);
            internal readonly List<GameObject> FileOrder = new List<GameObject>();
            internal readonly Dictionary<Transform, List<Transform>> FileChildren =
                new Dictionary<Transform, List<Transform>>(ReferenceEqualityComparer.Instance);
            /// <summary>The model's own materials as read (copies), the slots' temporaries start
            /// from them; with their descriptions for "Import via MaterialDescription".</summary>
            internal readonly Dictionary<Material, (Material Source, MaterialDescription Description)> Own =
                new Dictionary<Material, (Material, MaterialDescription)>(ReferenceEqualityComparer.Instance);
            internal readonly HashSet<Material> Made = new HashSet<Material>(ReferenceEqualityComparer.Instance);
            internal readonly HashSet<Material> Used = new HashSet<Material>(ReferenceEqualityComparer.Instance);
        }

        static List<Material> RunModel(LoadedFile file, GameObject root, ImportSession session)
        {
            var pass = new ModelPass
            {
                Session = session,
                Legacy = session.Importer is ModelImporter importer && importer.materialImportMode == ModelImporterMaterialImportMode.ImportStandard,
            };
            using var info = JsonDocument.Parse(Native.Call("model-postprocess", "{\"guid\":" + JsonSerializer.Serialize(file.Guid) + "}"));
            var json = info.RootElement;
            GameObject ById(string id) =>
                long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out long fileId) && file.Objects.TryGetValue(fileId, out var o) ? o as GameObject : null;
            foreach (var node in json.GetProperty("nodes").EnumerateArray())
            {
                var go = ById(node.GetProperty("gameObject").GetString());
                if (go == null) continue;
                var names = new List<string>();
                var values = new List<object>();
                foreach (var p in node.GetProperty("properties").EnumerateArray())
                {
                    names.Add(p.GetProperty("name").GetString());
                    values.Add(UserValue(p.GetProperty("type").GetString(), p.GetProperty("value")));
                }
                pass.UserProperties[go] = (names.ToArray(), values.ToArray());
            }
            if (Compat.AssetPostprocessorParityMeasured)
            {
                if (json.TryGetProperty("cameras", out var cameras) && cameras.ValueKind == JsonValueKind.Array)
                    foreach (var c in cameras.EnumerateArray())
                        if (ById(c.GetProperty("gameObject").GetString()) is GameObject go)
                            pass.Cameras[go] = NodeDescriptionStore.FromJson(c.GetProperty("description"));
                if (json.TryGetProperty("lights", out var lights) && lights.ValueKind == JsonValueKind.Array)
                    foreach (var l in lights.EnumerateArray())
                        if (ById(l.GetProperty("gameObject").GetString()) is GameObject go)
                            pass.Lights[go] = NodeDescriptionStore.FromJson(l.GetProperty("description"));
                if (json.TryGetProperty("animatedUserProperties", out var animProps) && animProps.ValueKind == JsonValueKind.Array)
                    foreach (var ap in animProps.EnumerateArray())
                    {
                        var go = ById(ap.GetProperty("gameObject").GetString());
                        if (go == null) continue;
                        var keyArr = ap.GetProperty("keys");
                        var keys = new Keyframe[keyArr.GetArrayLength()];
                        int ki = 0;
                        foreach (var k in keyArr.EnumerateArray())
                            keys[ki++] = new Keyframe(k[0].GetSingle(), k[1].GetSingle(), k[2].GetSingle(), k[3].GetSingle());
                        pass.AnimatedUserProperties.Add(new AnimatedUserPropEntry
                        {
                            GameObject = go,
                            Take = ap.GetProperty("take").GetString() ?? "",
                            Name = ap.GetProperty("name").GetString() ?? "",
                            Keys = keys,
                        });
                    }
                ReadTakeAndClipRanges(json, pass);
            }
            // The file's order of the nodes: the children's order while the callbacks run.
            var rank = new Dictionary<Transform, int>(ReferenceEqualityComparer.Instance);
            foreach (var id in json.GetProperty("fileOrder").EnumerateArray())
                if (ById(id.GetString()) is GameObject go)
                {
                    rank[go.transform] = rank.Count;
                    pass.FileOrder.Add(go);
                }
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                var children = new List<Transform>(t.m_Children);
                children.Sort((a, b) => Rank(rank, a).CompareTo(Rank(rank, b)));
                pass.FileChildren[t] = children;
                Reorder(t, children);
            }
            foreach (var o in file.Objects.Values)
            {
                if (!(o is Material m)) continue;
                var description = ModelMaterialImport.TakeDeferred(m);
                // Copies with every value the import gave (new Material(source) drops script-set
                // names the shader lacks).
                pass.Own[m] = (new Material(m, measureProfilerAllocation: true), description);
            }

            string rootNodeName = json.TryGetProperty("rootNodeName", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            string fileName = root.name;
            var top = rootNodeName != null ? new List<Transform> { root.transform } : new List<Transform>(pass.FileChildren[root.transform]);
            if (rootNodeName != null) root.name = rootNodeName;
            else foreach (var t in top) t.SetParentRaw(null);
            try
            {
                foreach (var t in top)
                {
                    if (t == null) continue;
                    Visit(pass, t);
                    if (t != null) AssetPostprocessorHooks.Run(MeshHierarchyHooks, session, new object[] { t.gameObject });
                }
            }
            finally
            {
                if (rootNodeName != null) root.name = fileName;
                else
                {
                    var added = new List<Transform>(root.transform.m_Children);
                    foreach (var t in added) t.SetParentRaw(null);
                    foreach (var t in top) if (t != null) t.SetParentRaw(root.transform);
                    foreach (var t in added) t.SetParentRaw(root.transform);
                }
            }
            if (Compat.AssetPostprocessorParityMeasured)
            {
                bool importAnim = session.Importer is ModelImporter mi
                    && mi.importAnimation
                    && mi.animationType != ModelImporterAnimationType.None;
                if (importAnim)
                {
                    var resolvedBindings = RunAnimatedUserProperties(pass, session);
                    AssetPostprocessorHooks.Run(PreprocessAnimationHooks, session, Array.Empty<object>());
                    if (AssetPostprocessing.PersistImporterEdits(file.Path, file.Guid, session.Importer, warnIfLoaded: false))
                    {
                        AssetDatabaseRuntime.ReloadModelClips(file);
                        RefreshClipRanges(file.Guid, pass);
                    }
                    AttachAnimatedUserPropertyCurves(file, session, pass, resolvedBindings);
                    foreach (var o in new List<Object>(file.Objects.Values))
                        if (o is AnimationClip clip && !clip.name.StartsWith("__preview__", StringComparison.Ordinal))
                            AssetPostprocessorHooks.Run(AnimationHooks, session, new object[] { root, clip });
                }
            }
            else
            {
                foreach (var o in new List<Object>(file.Objects.Values))
                    if (o is AnimationClip clip && !clip.name.StartsWith("__preview__", StringComparison.Ordinal))
                        AssetPostprocessorHooks.Run(AnimationHooks, session, new object[] { root, clip });
            }
            AssetPostprocessorHooks.Run(ModelHooks, session, new object[] { root });

            // A model material no slot uses is made as reading it without postprocessors makes it.
            foreach (var (m, (source, description)) in pass.Own)
            {
                if (description != null)
                {
                    bool used = pass.Used.Contains(m);
                    if (!used) ModelMaterialImport.Describe(session, description, m);
                    if (!used || pass.Made.Contains(m)) MaterialValidation.DeferImportedEditor(m);
                }
                Object.DestroyImmediate(source, true);
            }
            if (json.TryGetProperty("sorted", out var sorted) && sorted.GetBoolean())
                foreach (var t in root.GetComponentsInChildren<Transform>(true)) SortByName(t);
            // A material only slots that took another one used is not made.
            var dropped = new List<Material>();
            foreach (var m in pass.Used) if (!pass.Made.Contains(m)) dropped.Add(m);
            return dropped;
        }

        static int Rank(Dictionary<Transform, int> rank, Transform t) => rank.TryGetValue(t, out int r) ? r : int.MaxValue;

        static void Reorder(Transform t, List<Transform> children)
        {
            t.m_Children.Clear();
            t.m_Children.AddRange(children);
        }

        static void Visit(ModelPass pass, Transform t)
        {
            var go = t.gameObject;
            if (go.GetComponent<Renderer>() is Renderer renderer && (renderer is MeshRenderer || renderer is SkinnedMeshRenderer))
            {
                var materials = renderer.sharedMaterials;
                for (int i = 0; i < materials.Length; i++) materials[i] = Slot(pass, materials[i], renderer);
                renderer.sharedMaterials = materials;
            }
            if (go != null && pass.UserProperties.TryGetValue(go, out var properties))
                AssetPostprocessorHooks.Run(UserPropertyHooks, pass.Session, new object[] { go, properties.Item1, properties.Item2 });
            if (Compat.AssetPostprocessorParityMeasured && go != null)
            {
                if (pass.Cameras.TryGetValue(go, out var camStore) && go.GetComponent<Camera>() is Camera cam)
                {
                    using var desc = new CameraDescription(camStore);
                    AssetPostprocessorHooks.Run(CameraDescriptionHooks, pass.Session, new object[] { desc, cam, Array.Empty<AnimationClip>() });
                }
                if (pass.Lights.TryGetValue(go, out var lightStore) && go.GetComponent<Light>() is Light light)
                {
                    using var desc = new LightDescription(lightStore);
                    AssetPostprocessorHooks.Run(LightDescriptionHooks, pass.Session, new object[] { desc, light, Array.Empty<AnimationClip>() });
                }
            }
            if (pass.FileChildren.TryGetValue(t, out var children))
                foreach (var child in children)
                    if (child != null) Visit(pass, child);
        }

        static Dictionary<(GameObject, string), EditorCurveBinding> RunAnimatedUserProperties(ModelPass pass, ImportSession session)
        {
            var resolved = new Dictionary<(GameObject, string), EditorCurveBinding>();
            if (pass.AnimatedUserProperties.Count == 0) return resolved;
            var byGo = new Dictionary<GameObject, List<string>>(ReferenceEqualityComparer.Instance);
            foreach (var entry in pass.AnimatedUserProperties)
            {
                if (entry.GameObject == null) continue;
                if (!byGo.TryGetValue(entry.GameObject, out var names))
                    byGo[entry.GameObject] = names = new List<string>();
                if (!names.Contains(entry.Name)) names.Add(entry.Name);
            }
            var hooks = AnimatedUserPropertyHooks;
            foreach (var go in pass.FileOrder)
            {
                if (go == null || !byGo.TryGetValue(go, out var names)) continue;
                var bindings = new EditorCurveBinding[names.Count];
                for (int i = 0; i < names.Count; i++)
                    bindings[i] = EditorCurveBinding.FloatCurve("", typeof(Animator), names[i]);
                if (hooks.Count > 0)
                    AssetPostprocessorHooks.Run(hooks, session, new object[] { go, bindings });
                for (int i = 0; i < names.Count; i++)
                    resolved[(go, names[i])] = bindings[i];
            }
            return resolved;
        }

        static void ReadTakeAndClipRanges(JsonElement json, ModelPass pass)
        {
            if (json.TryGetProperty("takes", out var takes) && takes.ValueKind == JsonValueKind.Array)
            {
                pass.TakeStartSeconds.Clear();
                foreach (var t in takes.EnumerateArray())
                {
                    string name = t.GetProperty("name").GetString() ?? "";
                    float fps = t.GetProperty("sampleRate").GetSingle();
                    float first = t.GetProperty("firstFrame").GetSingle();
                    pass.TakeStartSeconds[name] = fps > 0f ? first / fps : 0f;
                }
            }
            if (json.TryGetProperty("clips", out var clips) && clips.ValueKind == JsonValueKind.Array)
            {
                pass.ClipRanges.Clear();
                foreach (var c in clips.EnumerateArray())
                {
                    string name = c.GetProperty("name").GetString() ?? "";
                    pass.ClipRanges[name] = (c.GetProperty("takeStart").GetSingle(), c.GetProperty("length").GetSingle());
                }
            }
        }

        static void RefreshClipRanges(string guid, ModelPass pass)
        {
            if (!Native.IsReady || string.IsNullOrEmpty(guid)) return;
            try
            {
                using var doc = JsonDocument.Parse(Native.Call("model-takes", "{\"guid\":" + JsonSerializer.Serialize(guid) + "}"));
                ReadTakeAndClipRanges(doc.RootElement, pass);
            }
            catch (Exception) { }
        }

        internal static Keyframe[] SliceKeyframes(Keyframe[] keys, float clipStart, float clipEnd)
        {
            if (keys == null || keys.Length == 0 || clipEnd < clipStart) return Array.Empty<Keyframe>();
            const float eps = 1e-5f;
            static float Eval(Keyframe[] ks, float t)
            {
                if (t <= ks[0].time) return ks[0].value;
                if (t >= ks[^1].time) return ks[^1].value;
                for (int i = 0; i + 1 < ks.Length; i++)
                {
                    if (t <= ks[i + 1].time)
                    {
                        float dt = ks[i + 1].time - ks[i].time;
                        if (MathF.Abs(dt) <= 1e-6f) return ks[i + 1].value;
                        return ks[i].value + (ks[i + 1].value - ks[i].value) * ((t - ks[i].time) / dt);
                    }
                }
                return ks[^1].value;
            }
            var pts = new List<(float Time, float Value)>();
            bool hasStart = false;
            for (int i = 0; i < keys.Length; i++)
                if (MathF.Abs(keys[i].time - clipStart) <= eps) { hasStart = true; break; }
            if (!hasStart) pts.Add((0f, Eval(keys, clipStart)));
            for (int i = 0; i < keys.Length; i++)
            {
                float kt = keys[i].time;
                if (kt >= clipStart - eps && kt <= clipEnd + eps)
                {
                    float t = MathF.Max(0f, kt - clipStart);
                    if (pts.Count == 0 || MathF.Abs(t - pts[^1].Time) > eps)
                        pts.Add((t, keys[i].value));
                }
            }
            float duration = MathF.Max(0f, clipEnd - clipStart);
            if (duration > eps && (pts.Count == 0 || MathF.Abs(duration - pts[^1].Time) > eps))
                pts.Add((duration, Eval(keys, clipEnd)));
            var result = new Keyframe[pts.Count];
            for (int i = 0; i < pts.Count; i++)
            {
                float inSlope = i > 0 && MathF.Abs(pts[i].Time - pts[i - 1].Time) > 1e-6f
                    ? (pts[i].Value - pts[i - 1].Value) / (pts[i].Time - pts[i - 1].Time) : 0f;
                float outSlope = i + 1 < pts.Count && MathF.Abs(pts[i + 1].Time - pts[i].Time) > 1e-6f
                    ? (pts[i + 1].Value - pts[i].Value) / (pts[i + 1].Time - pts[i].Time) : 0f;
                result[i] = new Keyframe(pts[i].Time, pts[i].Value, inSlope, outSlope);
            }
            return result;
        }

        static void AttachAnimatedUserPropertyCurves(LoadedFile file, ImportSession session, ModelPass pass,
            Dictionary<(GameObject, string), EditorCurveBinding> resolvedBindings)
        {
            if (pass.AnimatedUserProperties.Count == 0 || resolvedBindings.Count == 0) return;
            var clipToTake = new Dictionary<string, string>(StringComparer.Ordinal);
            if (session.Importer is ModelImporter mi)
            {
                foreach (var c in mi.clipAnimations)
                    if (!string.IsNullOrEmpty(c.name) && !string.IsNullOrEmpty(c.takeName))
                        clipToTake[c.name] = c.takeName;
            }
            foreach (var o in file.Objects.Values)
            {
                if (o is not AnimationClip clip || clip.name.StartsWith("__preview__", StringComparison.Ordinal)) continue;
                string take = clipToTake.TryGetValue(clip.name, out var mapped) ? mapped : clip.name;
                float takeBegin = pass.TakeStartSeconds.TryGetValue(take, out var tb) ? tb : 0f;
                bool hasRange = pass.ClipRanges.TryGetValue(clip.name, out var range);
                float relStart = hasRange ? MathF.Max(0f, range.Start - takeBegin) : 0f;
                float relEnd = hasRange ? relStart + MathF.Max(0f, range.Length) : float.PositiveInfinity;
                foreach (var entry in pass.AnimatedUserProperties)
                {
                    if (entry.Take != take || entry.GameObject == null) continue;
                    if (!resolvedBindings.TryGetValue((entry.GameObject, entry.Name), out var binding)) continue;
                    bool isDefault = string.IsNullOrEmpty(binding.path)
                        && binding.type == typeof(Animator)
                        && binding.propertyName == entry.Name;
                    if (isDefault) continue;
                    AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Animator), entry.Name), null);
                    if (binding.type == null || string.IsNullOrEmpty(binding.propertyName)) continue;
                    var sliced = hasRange ? SliceKeyframes(entry.Keys, relStart, relEnd) : entry.Keys;
                    if (sliced.Length > 0)
                        AnimationUtility.SetEditorCurve(clip, binding, new AnimationCurve(sliced));
                }
            }
        }

        /// <summary>A renderer slot's material after the import's callbacks.</summary>
        static Material Slot(ModelPass pass, Material material, Renderer renderer)
        {
            if (material == null || !pass.Own.TryGetValue(material, out var own))
            {
                var given = AssetPostprocessorHooks.Run(AssignHooks, pass.Session, new object[] { material, renderer }, untilResult: true) as Material;
                return given != null ? given : material;
            }
            pass.Used.Add(material);
            var temporary = new Material(own.Source, measureProfilerAllocation: true);
            if (pass.Legacy || own.Description == null)
                RunMaterialHooks(pass, temporary);
            else
                ModelMaterialImport.Describe(pass.Session, own.Description, temporary);
            var assigned = AssetPostprocessorHooks.Run(AssignHooks, pass.Session, new object[] { temporary, renderer }, untilResult: true) as Material;
            bool keep = assigned != null && assigned != temporary;
            Object.DestroyImmediate(temporary, true);
            if (keep) return assigned;
            if (pass.Made.Add(material))
            {
                if (pass.Legacy || own.Description == null)
                    RunMaterialHooks(pass, material);
                else
                    ModelMaterialImport.Describe(pass.Session, own.Description, material);
            }
            return material;
        }

        /// <summary>OnPostprocessMaterial with the material, which a property access of the
        /// callbacks validates first (<see cref="Material.m_ValidateOnPropertyAccess"/>).</summary>
        static void RunMaterialHooks(ModelPass pass, Material material)
        {
            material.m_ValidateOnPropertyAccess = true;
            try { AssetPostprocessorHooks.Run(MaterialHooks, pass.Session, new object[] { material }); }
            finally { material.m_ValidateOnPropertyAccess = false; }
        }

        /// <summary>A user property's value as the callback gets it.</summary>
        static object UserValue(string type, JsonElement value)
        {
            float F(int i) => value[i].GetSingle();
            return type switch
            {
                "bool" => value.GetBoolean(),
                "int" => value.GetInt32(),
                "float" => value.GetSingle(),
                "string" => value.GetString(),
                "vector" => new Vector4(F(0), F(1), F(2), F(3)),
                "color" => new Color(F(0), F(1), F(2), F(3)),
                _ => null,
            };
        }

        /// <summary>A node's children sorted by name as the model importer sorts them (also an
        /// imported SpeedTree 8 tree's, SpeedTree8Import), without messages to its behaviours.</summary>
        internal static void SortByName(Transform t)
        {
            if (t.m_Children.Count < 2) return;
            var names = new string[t.m_Children.Count];
            for (int i = 0; i < names.Length; i++) names[i] = t.m_Children[i].name;
            using var answer = JsonDocument.Parse(Native.Call("model-child-order", "{\"names\":" + JsonSerializer.Serialize(names) + "}"));
            var children = new List<Transform>(names.Length);
            foreach (var index in answer.RootElement.GetProperty("order").EnumerateArray()) children.Add(t.m_Children[index.GetInt32()]);
            Reorder(t, children);
        }

        // ------------------------------------------------------------------ what changed

        /// <summary>The GameObjects and components of a hierarchy, each GameObject before its
        /// components, depth first.</summary>
        static List<Object> HierarchyObjects(GameObject root)
        {
            var objects = new List<Object>();
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                objects.Add(t.gameObject);
                foreach (var c in t.gameObject.GetComponents<Component>())
                    if (c != null) objects.Add(c);
            }
            return objects;
        }

        static string Changes(LoadedFile file, GameObject root, bool model, Dictionary<Object, long> oldIds,
            Dictionary<Object, (string, long)> assets, Dictionary<Object, string> before, List<Material> dropped,
            Dictionary<Object, string> located)
        {
            var objects = HierarchyObjects(root);
            var newIds = model ? ModelIds(file, root, objects) : PrefabIds(file, root, objects, oldIds);
            var present = new HashSet<Object>(objects, ReferenceEqualityComparer.Instance);
            var removed = new List<long>();
            foreach (var (o, id) in oldIds) if (!present.Contains(o)) removed.Add(id);
            foreach (var m in dropped)
                foreach (var (id, o) in file.Objects)
                    if (ReferenceEquals(o, m)) { removed.Add(id); assets.Remove(m); break; }
            var remap = new List<(long, long)>();
            var docs = new StringBuilder();
            var ids = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < objects.Count; i++) ids[objects[i]] = newIds[i];
            for (int i = 0; i < objects.Count; i++)
            {
                var o = objects[i];
                long id = newIds[i];
                if (oldIds.TryGetValue(o, out long old))
                {
                    if (old != id) remap.Add((old, id));
                    var now = ImportedPrefabDocuments.Document(o, old, oldIds, assets, located);
                    if (now == null || now == before[o]) continue;
                    docs.Append(WithoutPrefabLinks(ImportedPrefabDocuments.Document(o, id, ids, assets, located)));
                    continue;
                }
                var added = ImportedPrefabDocuments.Document(o, id, ids, assets, located);
                if (added == null)
                {
                    Debug.LogError($"Unbound: {file.Path}: the {o.GetType().Name} a postprocessor added to '{o.name}' cannot be written as a document yet, so scene and prefab instances of the asset do not get it");
                    continue;
                }
                docs.Append(added);
            }

            // The GameObjects and components OnPostprocessPrefab added are not saved back into the
            // prefab's source (the 6000.0 Scripting API, AssetPostprocessor.OnPostprocessPrefab:
            // "Added GameObjects and Components always get the DontSaveInEditor flag added").
            if (!model)
                foreach (var o in objects)
                    if (!oldIds.ContainsKey(o) && (o is GameObject || o is Component))
                        o.SetHideFlagsQuietly(o.HideFlagsNoThrow | HideFlags.DontSaveInEditor);

            // The loaded file holds its objects by their new fileIDs.
            foreach (var id in removed) file.Objects.Remove(id);
            foreach (var (old, _) in remap) file.Objects.Remove(old);
            for (int i = 0; i < objects.Count; i++) file.Objects[newIds[i]] = objects[i];
            foreach (var m in dropped) Object.DestroyImmediate(m, true);
            var forgotten = new List<long>(removed);
            foreach (var (old, _) in remap) forgotten.Add(old);
            AssetDatabaseRuntime.RefreshObjects(file, forgotten);

            // The import's other objects (meshes, materials, clips) are the loaded ones, which the
            // postprocessors may have changed: instances reference them rather than copies.
            var external = new List<long>();
            foreach (var (id, o) in file.Objects)
                if (!present.Contains(o) && !(o is GameObject) && !(o is Component)) external.Add(id);
            var answer = new StringBuilder();
            if (external.Count > 0) answer.Append("# external: ").Append(string.Join(" ", external)).Append('\n');
            if (removed.Count > 0) answer.Append("# removed: ").Append(string.Join(" ", removed)).Append('\n');
            if (remap.Count > 0)
            {
                answer.Append("# remap:");
                foreach (var (old, id) in remap) answer.Append(' ').Append(old).Append('=').Append(id);
                answer.Append('\n');
            }
            if (docs.Length > 0) answer.Append(ImportedPrefabDocuments.YamlHeader).Append(docs);
            return answer.ToString();
        }

        /// <summary>A changed document without its prefab links: the native side keeps those of the
        /// document it replaces (a nested prefab's object stays linked to its source).</summary>
        static string WithoutPrefabLinks(string document)
        {
            var sb = new StringBuilder(document.Length);
            foreach (var line in document.Split('\n'))
            {
                if (line.StartsWith("  m_CorrespondingSourceObject:", StringComparison.Ordinal)
                    || line.StartsWith("  m_PrefabInstance:", StringComparison.Ordinal)
                    || line.StartsWith("  m_PrefabAsset:", StringComparison.Ordinal))
                    continue;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(line);
            }
            return sb.ToString();
        }

        const int GameObjectClassId = 1;

        /// <summary>A model's hierarchy objects' fileIDs by their final paths (the native import's
        /// rule, with the .meta's table).</summary>
        static long[] ModelIds(LoadedFile file, GameObject root, List<Object> objects)
        {
            var request = new StringBuilder("{\"guid\":").Append(JsonSerializer.Serialize(file.Guid)).Append(",\"objects\":[");
            for (int i = 0; i < objects.Count; i++)
            {
                var o = objects[i];
                var go = o as GameObject ?? ((Component)o).gameObject;
                bool behaviour = o is MonoBehaviour;
                if (i > 0) request.Append(',');
                request.Append("{\"classId\":").Append(o is GameObject ? GameObjectClassId : EngineTypes.EngineClassIdOf(o.GetType()))
                    .Append(",\"className\":").Append(JsonSerializer.Serialize(behaviour ? "MonoBehaviour" : o.GetType().Name))
                    .Append(",\"path\":").Append(JsonSerializer.Serialize(PathBelow(root.transform, go.transform))).Append('}');
            }
            request.Append("]}");
            using var answer = JsonDocument.Parse(Native.Call("model-file-ids", request.ToString()));
            var ids = new long[objects.Count];
            int n = 0;
            foreach (var id in answer.RootElement.GetProperty("ids").EnumerateArray())
                ids[n++] = long.Parse(id.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture);
            return ids;
        }

        /// <summary>A prefab's objects keep their fileIDs; an added one gets a hash of the asset's
        /// GUID, its path, its class and an index, unused by the prefab's other objects.</summary>
        static long[] PrefabIds(LoadedFile file, GameObject root, List<Object> objects, Dictionary<Object, long> oldIds)
        {
            var used = new HashSet<long>(file.Objects.Keys);
            var ids = new long[objects.Count];
            for (int i = 0; i < objects.Count; i++)
            {
                var o = objects[i];
                if (oldIds.TryGetValue(o, out long old)) { ids[i] = old; continue; }
                var go = o as GameObject ?? ((Component)o).gameObject;
                string key = file.Guid + "/" + PathBelow(root.transform, go.transform) + "/" + o.GetType().Name;
                long id;
                for (int index = 0; ; index++)
                {
                    id = Fnv(key + "/" + index.ToString(CultureInfo.InvariantCulture));
                    if (id != 0 && used.Add(id)) break;
                }
                ids[i] = id;
            }
            return ids;
        }

        /// <summary>FNV-1a over the UTF-8 bytes, as a positive 63-bit number.</summary>
        static long Fnv(string text)
        {
            ulong h = 14695981039346656037UL;
            foreach (var b in Encoding.UTF8.GetBytes(text)) { h ^= b; h *= 1099511628211UL; }
            return (long)(h & 0x7FFFFFFFFFFFFFFFUL);
        }

        static string PathBelow(Transform root, Transform t)
        {
            if (t == root) return "";
            var names = new List<string>();
            for (var at = t; at != null && at != root; at = at.m_Parent) names.Add(at.name);
            names.Reverse();
            return string.Join("/", names);
        }
    }
}
