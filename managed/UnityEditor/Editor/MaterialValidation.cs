using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>
    /// The Editor's validation of the materials it loads: "When the user loads a Material using
    /// this ShaderGUI into memory or changes a value in the Inspector, the Editor calls this
    /// method" (Scripting API 6000.0, <see cref="ShaderGUI.ValidateMaterial"/>), with the shader's
    /// current editor: the one it names for the active render pipeline, else its
    /// <c>CustomEditor</c>, a <see cref="ShaderGUI"/> class whose full name is that name or
    /// <c>UnityEditor.</c> and that name (the Editor's own, which Unbound makes, and those of
    /// render pipelines and projects). The Unity 6000.0.71f1 Editor validates a loaded material
    /// asset when it is first used, not as it loads (<see cref="PendingValidation"/>); materials a
    /// model's import makes with a built-in shader editor wait for their first use too, and
    /// render pipelines' and projects' editors validate those as the model imports
    /// (<see cref="ModelMaterialImport"/>). Unsupported editors report on first use. Validation of
    /// newly scripted materials and of built-in resources is separate.
    /// </summary>
    internal static class MaterialValidation
    {
        internal const int CacheFormatVersion = 4;
        const string CacheFileName = "material-validation-cache.json";
        const int MaxVariantChainDepth = 16;
        const int MaxPipelineAssetDepth = 8;

        sealed class EditorEntry
        {
            internal readonly Type Type;
            internal readonly bool IsBuiltin;
            internal readonly bool HasValidation;
            internal readonly bool IsStub;
            internal readonly bool IsCacheablePure;
            internal readonly string AssemblyFingerprint;

            internal EditorEntry(Type type, bool isBuiltin, bool hasValidation, bool isStub, bool isCacheablePure, string assemblyFingerprint)
            {
                Type = type;
                IsBuiltin = isBuiltin;
                HasValidation = hasValidation;
                IsStub = isStub;
                IsCacheablePure = isCacheablePure;
                AssemblyFingerprint = assemblyFingerprint;
            }
        }

        sealed class LoadedStamp
        {
            internal readonly string AssetPath;
            internal readonly string Guid;
            internal readonly int Version;
            internal readonly string Name;
            internal readonly HideFlags HideFlags;
            internal readonly Shader Shader;
            internal readonly Material Parent;
            internal readonly bool AllowLocking;
            internal readonly KeyValuePair<string, string>[] Tags;
            internal readonly string[] DisabledPasses;

            internal LoadedStamp(Material material, LoadedFile file)
            {
                AssetPath = file?.Path;
                Guid = file?.Guid;
                Version = material.m_Version;
                Name = material.name;
                HideFlags = material.hideFlags;
                Shader = material.shader;
                Parent = material.parent;
                AllowLocking = material.m_AllowLockingValue;
                Tags = CopySortedTags(material.m_Tags);
                DisabledPasses = CopyDisabledPasses(material);
            }

            internal bool MatchesUnmodified(Material material)
            {
                if (material.m_Version != Version || material.m_ScriptSet.Count != 0) return false;
                if (!string.Equals(material.name, Name, StringComparison.Ordinal)
                    || material.hideFlags != HideFlags
                    || !ReferenceEquals(material.shader, Shader)
                    || !ReferenceEquals(material.parent, Parent)
                    || material.m_AllowLockingValue != AllowLocking)
                    return false;
                return SameTags(material.m_Tags, Tags) && SameDisabledPasses(material, DisabledPasses);
            }
        }

        sealed class CacheFile
        {
            public int Format { get; set; }
            public string Family { get; set; }
            public string UnityDataPath { get; set; }
            public Dictionary<string, string> Clean { get; set; }
        }

        static readonly HashSet<string> s_PureEditorAssemblies = new HashSet<string>(StringComparer.Ordinal)
        {
            "Unity.RenderPipelines.Universal.Editor",
            "Unity.RenderPipelines.HighDefinition.Editor",
            "Unity.RenderPipelines.Core.Editor",
            "Unity.ShaderGraph.Editor",
        };

        static readonly JsonSerializerOptions s_Json = new JsonSerializerOptions { WriteIndented = false };
        static readonly Dictionary<string, EditorEntry> s_Editors = new Dictionary<string, EditorEntry>(StringComparer.Ordinal);
        static readonly Dictionary<Assembly, string> s_AssemblyFingerprints = new Dictionary<Assembly, string>(ReferenceEqualityComparer.Instance);
        static readonly ConditionalWeakTable<Material, LoadedStamp> s_LoadedStamps = new ConditionalWeakTable<Material, LoadedStamp>();

        static Dictionary<string, string> s_CleanCache;
        static string s_CleanCachePath;
        static string s_CleanCacheFamily;
        static string s_CleanCacheUnityDataPath;
        static bool s_CleanCacheDirty;

        /// <summary>Stats from the most recent <see cref="ValidateDrawnBeforePlay"/> or cached validation (tests).</summary>
        internal static int LastCacheHits { get; private set; }
        internal static int LastCacheMisses { get; private set; }

        internal static void ClearCache()
        {
            s_Editors.Clear();
            s_AssemblyFingerprints.Clear();
        }

        internal static void ResetDiskCacheForTests()
        {
            s_CleanCache = null;
            s_CleanCachePath = null;
            s_CleanCacheFamily = null;
            s_CleanCacheUnityDataPath = null;
            s_CleanCacheDirty = false;
            LastCacheHits = 0;
            LastCacheMisses = 0;
        }

        internal static void DeferImportedEditor(Material material)
        {
            if (Compat.DeferredMaterialValidationMeasured && material != null)
                material.PendingEditorValidation = UsesBuiltinEditor(material.shader) ? PendingValidation.Imported : PendingValidation.None;
        }

        internal static bool UsesBuiltinEditor(Shader shader) =>
            SelectedEditor(shader)?.IsBuiltin == true;

        /// <summary>Schedules the first-use validation of the materials in a loaded project file.
        /// A release whose timing is unmeasured validates them as they load, leaving them clean.</summary>
        internal static void ValidateLoaded(LoadedFile file)
        {
            if (file == null) return;
            HashSet<Material> seen = null;
            foreach (var obj in file.Objects.Values)
            {
                if (obj is not Material material || !(seen ??= new HashSet<Material>()).Add(material)) continue;
                ValidateSingle(material, file);
            }
        }

        internal static void ValidateSingle(Material material) => ValidateSingle(material, null);

        static void ValidateSingle(Material material, LoadedFile file)
        {
            if (material == null) return;
            if (Compat.DeferredMaterialValidationMeasured)
            {
                material.PendingEditorValidation = PendingValidation.Loaded;
                s_LoadedStamps.AddOrUpdate(material, new LoadedStamp(material, file));
            }
            else
            {
                Validate(material, keepClean: true);
            }
        }

        /// <summary>
        /// Play mode starts as in an Editor that has drawn its views (as for the pipeline's shader
        /// tag, <see cref="UnityEngine.Rendering.RenderPipelineManager.ActivateConfiguredPipelineTag"/>):
        /// an Edit mode render validates the materials it draws, which a Play mode draw does not, so
        /// the materials the scenes Play mode starts with draw were validated before it (matches the
        /// Unity 6000.0.71f1 Editor, tests/projects/graphqueue scene.start;
        /// tests/projects/urpwrites played.LitStaleDrawn): those of their renderers, the skybox of
        /// the active scene and of enabled cameras' Skybox components, and terrains' templates, for
        /// every enabled component whose object and parents are saved active. Unbound draws no Edit mode
        /// frames of its own (a script's Edit mode render validates what it draws,
        /// <see cref="Material.ValidateDeferredEditorForDraw"/>). Which of them a real Editor's views
        /// reach is unmeasured; UI materials, terrains' tree and detail prototype materials and the
        /// pipeline's default terrain material (no template) are not validated here (a follow-up).
        /// </summary>
        internal static void ValidateDrawnBeforePlay(SceneData scene)
        {
            if (!Compat.DeferredMaterialValidationMeasured || scene == null) return;
            long perfStart = Trace.PerfOn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            LastCacheHits = 0;
            LastCacheMisses = 0;

            var pending = new List<Material>();
            var seen = new HashSet<Material>(ReferenceEqualityComparer.Instance);
            if (scene == SceneRegistry.Active) CollectPending(RenderSettings.skybox, seen, pending);

            var stack = new Stack<Transform>();
            var roots = scene.Roots;
            for (int r = 0; r < roots.Count; r++)
            {
                var root = roots[r];
                if (root == null || root.m_Destroyed || !root.m_IsActive) continue;
                var rootTransform = root.m_Transform;
                if (rootTransform == null) continue;
                stack.Push(rootTransform);
                while (stack.Count > 0)
                {
                    var current = stack.Pop();
                    var go = current.m_GameObject;
                    if (go == null || go.m_Destroyed || !go.m_IsActive) continue;
                    var components = go.m_Components;
                    for (int i = 0; i < components.Count; i++)
                    {
                        var component = components[i];
                        if (component == null || component.m_Destroyed) continue;
                        if (component is Renderer renderer)
                        {
                            if (!renderer.enabled) continue;
                            var mats = renderer.m_Materials;
                            if (mats == null) continue;
                            for (int m = 0; m < mats.Length; m++) CollectPending(mats[m], seen, pending);
                        }
                        else if (component is Skybox skybox)
                        {
                            // A Skybox draws for the camera on its object (Skybox.Of).
                            if (skybox.enabled && HasEnabledCamera(components)) CollectPending(skybox.material, seen, pending);
                        }
                        else if (component is Terrain terrain)
                        {
                            if (terrain.enabled) CollectPending(terrain.materialTemplate, seen, pending);
                        }
                    }
                    var children = current.m_Children;
                    for (int c = children.Count - 1; c >= 0; c--)
                    {
                        var child = children[c];
                        if (child != null && child.m_GameObject != null && !child.m_GameObject.m_Destroyed && child.m_GameObject.m_IsActive)
                            stack.Push(child);
                    }
                }
            }

            if (pending.Count > 0)
            {
                var batch = new ValidationBatch();
                try
                {
                    for (int i = 0; i < pending.Count; i++)
                    {
                        var material = pending[i];
                        if (material == null || material.PendingEditorValidation == PendingValidation.None) continue;
                        material.PendingEditorValidation = PendingValidation.None;
                        Validate(material, editorsOfTheEditor: true, keepClean: false, batch: batch);
                    }
                }
                finally
                {
                    batch.Flush();
                }
            }

            if (Trace.PerfOn) Trace.Perf("MaterialValidation.ValidateDrawnBeforePlay", perfStart);
        }

        static void CollectPending(Material material, HashSet<Material> seen, List<Material> pending)
        {
            if (material != null && material.PendingEditorValidation != PendingValidation.None && seen.Add(material))
                pending.Add(material);
        }

        static bool HasEnabledCamera(List<Component> components)
        {
            for (int i = 0; i < components.Count; i++)
                if (components[i] is Camera camera && !camera.m_Destroyed)
                    return camera.enabled;
            return false;
        }

        /// <param name="editorsOfTheEditor">Whether the Editor's own shader editors (Unbound's
        /// UnityEditor) validate too, or only those of render pipelines and projects.</param>
        /// <param name="keepClean">The validation of a material as it loads, for a release whose
        /// timing is unmeasured: its changes leave a clean asset clean. A validation on first use
        /// that changes the material dirties it (tests/projects/urpwrites access.StandardStale.dirty,
        /// read.LitStaleRead.dirty), as do the changes that cause one.</param>
        internal static void Validate(Material material, bool editorsOfTheEditor = true, bool keepClean = false) =>
            Validate(material, editorsOfTheEditor, keepClean, batch: null);

        static void Validate(Material material, bool editorsOfTheEditor, bool keepClean, ValidationBatch batch)
        {
            var entry = SelectedEditor(material.shader);
            if (entry == null || (!editorsOfTheEditor && entry.IsBuiltin)) return;
            // An editor without its own validation validates nothing (ShaderGUI's does nothing).
            if (!entry.HasValidation) return;
            if (entry.IsStub)
            {
                Stubs.Ignored(entry.Type.FullName + ".ValidateMaterial",
                    "is not implemented: materials of its shaders keep their saved keywords, render queue and tags when they load");
                return;
            }

            bool wasDirty = EditorUtility.IsDirty(material);
            int dirtyCount = EditorUtility.GetDirtyCount(material);

            string cacheKey = null;
            string inputHash = null;
            bool cacheEligible = batch != null && editorsOfTheEditor && !keepClean && !wasDirty && dirtyCount == 0
                && entry.IsCacheablePure && batch.TryBuildKey(material, entry, out cacheKey, out inputHash);
            if (cacheEligible)
            {
                if (batch.IsCleanHit(cacheKey, inputHash))
                {
                    LastCacheHits++;
                    return;
                }
                LastCacheMisses++;
            }

            // A validation that leaves the material's data as it was leaves a clean asset clean
            // (tests/projects/urpwrites read.LitCleanRead.dirty).
            MaterialStateSnapshot before = wasDirty || keepClean ? null : MaterialStateSnapshot.Capture(material);
            bool threw = false;
            bool unchanged = false;
            try
            {
                var editor = (ShaderGUI)Activator.CreateInstance(entry.Type, nonPublic: true);
                editor.ValidateMaterial(material);
            }
            catch (Exception e)
            {
                threw = true;
                Debug.LogException(e is TargetInvocationException t ? t.InnerException ?? e : e);
            }
            finally
            {
                bool dirtyAfter = EditorUtility.IsDirty(material) || EditorUtility.GetDirtyCount(material) != dirtyCount;
                if (!wasDirty)
                {
                    if (keepClean)
                    {
                        EditorUtility.RestoreClean(material, dirtyCount);
                    }
                    else if (before != null && before.Matches(material))
                    {
                        unchanged = true;
                        if (dirtyAfter) EditorUtility.RestoreClean(material, dirtyCount);
                    }
                }
                if (cacheEligible)
                {
                    if (!threw && unchanged && !EditorUtility.IsDirty(material))
                        batch.RecordClean(cacheKey, inputHash);
                    else
                        batch.Invalidate(cacheKey);
                }
            }
        }

        static EditorEntry SelectedEditor(Shader shader) => shader == null ? null : ResolveEditor(CurrentEditor(shader));

        /// <summary>The shader's editor for the active render pipeline, else its own.</summary>
        static string CurrentEditor(Shader shader)
        {
            if (Compat.EditorMaterialEditorMeasured)
                return ShaderUtil.GetCurrentCustomEditor(shader);
            var pipeline = GraphicsSettings.currentRenderPipeline;
            if (pipeline != null)
                foreach (var (editor, pipelineType) in shader.m_PipelineEditors)
                    if (pipeline.GetType().FullName == pipelineType || pipeline.GetType().Name == pipelineType)
                        return editor;
            return shader.m_CustomEditor;
        }

        static EditorEntry ResolveEditor(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (s_Editors.TryGetValue(name, out var cached)) return cached;
            var prefixed = "UnityEditor." + name;
            Type found = Find(typeof(ShaderGUI).Assembly, name, prefixed);
            if (found == null)
                foreach (var assembly in GameDomain.Assemblies())
                    if (assembly != typeof(ShaderGUI).Assembly && (found = Find(assembly, name, prefixed)) != null)
                        break;
            if (found == null)
                return s_Editors[name] = null;

            bool isBuiltin = found.Assembly == typeof(ShaderGUI).Assembly;
            var method = found.GetMethod(nameof(ShaderGUI.ValidateMaterial), BindingFlags.Instance | BindingFlags.Public,
                null, new[] { typeof(Material) }, null);
            bool hasValidation = method != null && method.DeclaringType != typeof(ShaderGUI);
            bool isStub = hasValidation && method.IsDefined(typeof(StubAttribute), false);
            bool isCacheablePure = hasValidation && !isStub
                && (isBuiltin || s_PureEditorAssemblies.Contains(found.Assembly.GetName().Name ?? ""));
            string assemblyFingerprint = isCacheablePure ? EditorAssemblyChainFingerprint(found) : null;
            return s_Editors[name] = new EditorEntry(found, isBuiltin, hasValidation, isStub, isCacheablePure, assemblyFingerprint);
        }

        static string EditorAssemblyChainFingerprint(Type editorType)
        {
            var assemblies = new HashSet<Assembly>(ReferenceEqualityComparer.Instance)
            {
                typeof(Material).Assembly,
                typeof(MaterialValidation).Assembly,
                editorType.Assembly,
            };
            for (var bt = editorType.BaseType; bt != null && bt != typeof(object); bt = bt.BaseType)
                assemblies.Add(bt.Assembly);

            var refNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in editorType.Assembly.GetReferencedAssemblies())
                if (!string.IsNullOrEmpty(r.Name)) refNames.Add(r.Name);
            foreach (var domainAsm in GameDomain.Assemblies())
                if (domainAsm != null && refNames.Contains(domainAsm.GetName().Name ?? ""))
                    assemblies.Add(domainAsm);

            var parts = new List<string>(assemblies.Count);
            foreach (var asm in assemblies) parts.Add(AssemblyFingerprint(asm));
            parts.Sort(StringComparer.Ordinal);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", parts))));
        }

        static KeyValuePair<string, string>[] CopySortedTags(Dictionary<string, string> tags)
        {
            if (tags == null || tags.Count == 0) return Array.Empty<KeyValuePair<string, string>>();
            var arr = new KeyValuePair<string, string>[tags.Count];
            int idx = 0;
            foreach (var kv in tags) arr[idx++] = kv;
            Array.Sort(arr, (a, b) => string.CompareOrdinal(a.Key, b.Key));
            return arr;
        }

        static bool SameTags(Dictionary<string, string> actual, KeyValuePair<string, string>[] expected)
        {
            if (actual.Count != expected.Length) return false;
            if (expected.Length == 0) return true;
            var current = CopySortedTags(actual);
            for (int i = 0; i < expected.Length; i++)
            {
                if (!string.Equals(current[i].Key, expected[i].Key, StringComparison.Ordinal)
                    || !string.Equals(current[i].Value ?? "", expected[i].Value ?? "", StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        static string[] CopyDisabledPasses(Material m)
        {
            var disabled = new List<string>();
            foreach (var pass in m.DisabledPassNames()) disabled.Add(pass ?? "");
            return disabled.Count == 0 ? Array.Empty<string>() : disabled.ToArray();
        }

        static bool SameDisabledPasses(Material m, string[] expected)
        {
            int idx = 0;
            foreach (var pass in m.DisabledPassNames())
            {
                if (idx >= expected.Length || !string.Equals(expected[idx], pass ?? "", StringComparison.Ordinal))
                    return false;
                idx++;
            }
            return idx == expected.Length;
        }

        static string AssemblyFingerprint(Assembly assembly)
        {
            if (assembly == null) return "";
            if (s_AssemblyFingerprints.TryGetValue(assembly, out var cached)) return cached;
            var sb = new StringBuilder(128);
            sb.Append(assembly.FullName).Append('|').Append(assembly.ManifestModule.ModuleVersionId.ToString("N"));
            try
            {
                var location = assembly.Location;
                if (!string.IsNullOrEmpty(location) && File.Exists(location))
                {
                    using var stream = new FileStream(location, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
                    sb.Append('|').Append(Convert.ToHexString(SHA256.HashData(stream)));
                }
            }
            catch (Exception) { }
            var result = sb.ToString();
            s_AssemblyFingerprints[assembly] = result;
            return result;
        }

        static Type Find(Assembly assembly, string name, string prefixed)
        {
            Type[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = Array.FindAll(e.Types, t => t != null); }
            foreach (var type in types)
                if (!type.IsAbstract && typeof(ShaderGUI).IsAssignableFrom(type) && (type.FullName == name || type.FullName == prefixed))
                    return type;
            return null;
        }

        // ------------------------------------------------------------------ lightweight material state comparison

        /// <summary>
        /// Captures the serialized state of a <see cref="Material"/> (matching
        /// <see cref="MaterialTypeTree.Snapshot"/>) without building a YAML tree or querying
        /// <see cref="ShaderDeclarations"/> unless keywords actually changed during validation.
        /// </summary>
        sealed class MaterialStateSnapshot
        {
            readonly struct TexEntry
            {
                internal readonly int Id;
                internal readonly ObjectRef? Unresolved;
                internal readonly int TextureId;
                internal readonly Vector2 Scale;
                internal readonly Vector2 Offset;

                internal TexEntry(int id, ObjectRef? unresolved, int textureId, Vector2 scale, Vector2 offset)
                {
                    Id = id;
                    Unresolved = unresolved;
                    TextureId = textureId;
                    Scale = scale;
                    Offset = offset;
                }
            }

            readonly uint m_HideFlags;
            readonly string m_Name;
            readonly ObjectRef? m_UnresolvedShader;
            readonly Shader m_Shader;
            readonly int m_ShaderId;
            readonly int m_ParentId;
            readonly MaterialSerializedProperty m_ModifiedProps;
            readonly int m_LightmapFlags;
            readonly bool m_EnableInstancing;
            readonly bool m_DoubleSidedGI;
            readonly int m_RenderQueue;
            readonly bool m_AllowLocking;
            readonly string[] m_Keywords;
            readonly string[] m_KeywordExtras;
            readonly KeyValuePair<string, string>[] m_Tags;
            readonly string[] m_DisabledPasses;
            readonly string[] m_LockedProperties;
            readonly TexEntry[] m_Textures;
            readonly (int Id, int Value)[] m_Ints;
            readonly (int Id, float Value)[] m_Floats;
            readonly (int Id, Vector4 Value)[] m_Colors;

            MaterialStateSnapshot(Material m)
            {
                m.Inherit();
                m_HideFlags = (uint)m.hideFlags;
                m_Name = m.name ?? "";
                m_UnresolvedShader = m.UnresolvedShaderReference;
                m_Shader = m.shader;
                m_ShaderId = m_Shader == null ? 0 : m_Shader.GetInstanceID();
                m_ParentId = m.parent == null ? 0 : m.parent.GetInstanceID();
                m_ModifiedProps = m.ModifiedSerializedProperties;
                m_LightmapFlags = (int)m.SerializedLightmapFlags;
                m_EnableInstancing = m.SerializedEnableInstancing;
                m_DoubleSidedGI = m.SerializedDoubleSidedGI;
                m_RenderQueue = m.SerializedRenderQueue;
                m_AllowLocking = m.m_AllowLockingValue;

                m_Keywords = CopyNonEmptySorted(m.m_Keywords);
                m_KeywordExtras = CopySorted(m.m_KeywordExtras);

                m_Tags = CopySortedTags(m.m_Tags);
                m_DisabledPasses = CopyDisabledPasses(m);

                var locked = new List<string>();
                foreach (var prop in m.LockedPropertyNames()) locked.Add(prop);
                locked.Sort(StringComparer.Ordinal);
                m_LockedProperties = locked.Count == 0 ? Array.Empty<string>() : locked.ToArray();

                var texIds = m.SheetNames(Material.SheetKind.Textures);
                if (texIds.Count == 0)
                {
                    m_Textures = Array.Empty<TexEntry>();
                }
                else
                {
                    m_Textures = new TexEntry[texIds.Count];
                    for (int i = 0; i < texIds.Count; i++)
                    {
                        int id = texIds[i];
                        var (tex, scale, offset) = m.SheetTexture(id);
                        m_Textures[i] = new TexEntry(id, m.UnresolvedTexture(id), tex == null ? 0 : tex.GetInstanceID(), scale, offset);
                    }
                }

                var intIds = m.SheetNames(Material.SheetKind.Ints);
                if (intIds.Count == 0)
                {
                    m_Ints = Array.Empty<(int, int)>();
                }
                else
                {
                    m_Ints = new (int, int)[intIds.Count];
                    for (int i = 0; i < intIds.Count; i++) m_Ints[i] = (intIds[i], m.SheetInt(intIds[i]));
                }

                var floatIds = m.SheetNames(Material.SheetKind.Floats);
                if (floatIds.Count == 0)
                {
                    m_Floats = Array.Empty<(int, float)>();
                }
                else
                {
                    m_Floats = new (int, float)[floatIds.Count];
                    for (int i = 0; i < floatIds.Count; i++) m_Floats[i] = (floatIds[i], m.SheetFloat(floatIds[i]));
                }

                var colorIds = m.SheetNames(Material.SheetKind.Colors);
                if (colorIds.Count == 0)
                {
                    m_Colors = Array.Empty<(int, Vector4)>();
                }
                else
                {
                    m_Colors = new (int, Vector4)[colorIds.Count];
                    for (int i = 0; i < colorIds.Count; i++) m_Colors[i] = (colorIds[i], m.SheetColor(colorIds[i]));
                }
            }

            internal static MaterialStateSnapshot Capture(Material m) => new MaterialStateSnapshot(m);

            internal bool Matches(Material m)
            {
                m.Inherit();
                if (m_HideFlags != (uint)m.hideFlags) return false;
                if (!string.Equals(m_Name, m.name ?? "", StringComparison.Ordinal)) return false;
                if (!SameObjectRef(m_UnresolvedShader, m.UnresolvedShaderReference)) return false;
                int shaderId = m.shader == null ? 0 : m.shader.GetInstanceID();
                if (!m_UnresolvedShader.HasValue && m_ShaderId != shaderId) return false;
                if (m_ParentId != (m.parent == null ? 0 : m.parent.GetInstanceID())) return false;
                if (m_ModifiedProps != m.ModifiedSerializedProperties) return false;
                if (m_LightmapFlags != (int)m.SerializedLightmapFlags) return false;
                if (m_EnableInstancing != m.SerializedEnableInstancing) return false;
                if (m_DoubleSidedGI != m.SerializedDoubleSidedGI) return false;
                if (m_RenderQueue != m.SerializedRenderQueue) return false;
                if (m_AllowLocking != m.m_AllowLockingValue) return false;

                if (!MatchesTags(m.m_Tags)) return false;
                if (!MatchesDisabledPasses(m)) return false;
                if (!MatchesLockedProperties(m)) return false;
                if (!MatchesTextures(m)) return false;
                if (!MatchesInts(m)) return false;
                if (!MatchesFloats(m)) return false;
                if (!MatchesColors(m)) return false;
                if (!MatchesKeywords(m)) return false;
                return true;
            }

            bool MatchesTags(Dictionary<string, string> tags) => SameTags(tags, m_Tags);

            bool MatchesDisabledPasses(Material m) => SameDisabledPasses(m, m_DisabledPasses);

            bool MatchesLockedProperties(Material m)
            {
                var current = new List<string>();
                foreach (var prop in m.LockedPropertyNames()) current.Add(prop);
                if (current.Count != m_LockedProperties.Length) return false;
                current.Sort(StringComparer.Ordinal);
                for (int i = 0; i < m_LockedProperties.Length; i++)
                    if (!string.Equals(m_LockedProperties[i], current[i], StringComparison.Ordinal)) return false;
                return true;
            }

            bool MatchesTextures(Material m)
            {
                var ids = m.SheetNames(Material.SheetKind.Textures);
                if (ids.Count != m_Textures.Length) return false;
                for (int i = 0; i < ids.Count; i++)
                {
                    var expected = m_Textures[i];
                    if (ids[i] != expected.Id) return false;
                    var unresolved = m.UnresolvedTexture(expected.Id);
                    if (!SameObjectRef(expected.Unresolved, unresolved)) return false;
                    var (tex, scale, offset) = m.SheetTexture(expected.Id);
                    if (!expected.Unresolved.HasValue && expected.TextureId != (tex == null ? 0 : tex.GetInstanceID())) return false;
                    if (!SameFloat(expected.Scale.x, scale.x) || !SameFloat(expected.Scale.y, scale.y)
                        || !SameFloat(expected.Offset.x, offset.x) || !SameFloat(expected.Offset.y, offset.y))
                        return false;
                }
                return true;
            }

            bool MatchesInts(Material m)
            {
                var ids = m.SheetNames(Material.SheetKind.Ints);
                if (ids.Count != m_Ints.Length) return false;
                for (int i = 0; i < ids.Count; i++)
                    if (ids[i] != m_Ints[i].Id || m.SheetInt(ids[i]) != m_Ints[i].Value) return false;
                return true;
            }

            bool MatchesFloats(Material m)
            {
                var ids = m.SheetNames(Material.SheetKind.Floats);
                if (ids.Count != m_Floats.Length) return false;
                for (int i = 0; i < ids.Count; i++)
                    if (ids[i] != m_Floats[i].Id || !SameFloat(m.SheetFloat(ids[i]), m_Floats[i].Value)) return false;
                return true;
            }

            bool MatchesColors(Material m)
            {
                var ids = m.SheetNames(Material.SheetKind.Colors);
                if (ids.Count != m_Colors.Length) return false;
                for (int i = 0; i < ids.Count; i++)
                {
                    if (ids[i] != m_Colors[i].Id) return false;
                    var actual = m.SheetColor(ids[i]);
                    var expected = m_Colors[i].Value;
                    if (!SameFloat(actual.x, expected.x) || !SameFloat(actual.y, expected.y)
                        || !SameFloat(actual.z, expected.z) || !SameFloat(actual.w, expected.w))
                        return false;
                }
                return true;
            }

            bool MatchesKeywords(Material m)
            {
                // Fast path: if shader, active keywords and extras are unchanged, SerializedKeywords()
                // is guaranteed identical without querying native ShaderDeclarations.
                if (ReferenceEquals(m.shader, m_Shader)
                    && SameNonEmptyKeywordSet(m.m_Keywords, m_Keywords)
                    && SameSortedStrings(m.m_KeywordExtras, m_KeywordExtras))
                    return true;

                // Slow fallback: compare exact SerializedKeywords() (handles extras filtered by declarations
                // or shader changes when unresolved shader reference kept).
                var beforeDecl = m_Shader != null ? ShaderDeclarations.Of(m_Shader) : null;
                if (beforeDecl != null && !beforeDecl.KeywordsKnown) beforeDecl = null;
                var beforeValid = new List<string>();
                var beforeInvalid = new List<string>();
                for (int i = 0; i < m_Keywords.Length; i++)
                {
                    var k = m_Keywords[i];
                    (beforeDecl == null || beforeDecl.IndexOf(k) >= 0 ? beforeValid : beforeInvalid).Add(k);
                }
                if (beforeDecl != null)
                {
                    for (int i = 0; i < m_KeywordExtras.Length; i++)
                        if (beforeDecl.IndexOf(m_KeywordExtras[i]) < 0) beforeInvalid.Add(m_KeywordExtras[i]);
                }
                beforeValid.Sort(StringComparer.Ordinal);
                beforeInvalid.Sort(StringComparer.Ordinal);

                var (afterValid, afterInvalid) = m.SerializedKeywords();
                return SameStringList(beforeValid, afterValid) && SameStringList(beforeInvalid, afterInvalid);
            }

            static string[] CopyNonEmptySorted(HashSet<string> set)
            {
                if (set.Count == 0) return Array.Empty<string>();
                int count = 0;
                foreach (var k in set) if (k.Length > 0) count++;
                if (count == 0) return Array.Empty<string>();
                var arr = new string[count];
                int i = 0;
                foreach (var k in set) if (k.Length > 0) arr[i++] = k;
                Array.Sort(arr, StringComparer.Ordinal);
                return arr;
            }

            static string[] CopySorted(List<string> list)
            {
                if (list.Count == 0) return Array.Empty<string>();
                var arr = list.ToArray();
                Array.Sort(arr, StringComparer.Ordinal);
                return arr;
            }

            static bool SameNonEmptyKeywordSet(HashSet<string> actual, string[] expectedSorted)
            {
                int nonEmpty = 0;
                foreach (var k in actual)
                {
                    if (k.Length == 0) continue;
                    nonEmpty++;
                    if (Array.BinarySearch(expectedSorted, k, StringComparer.Ordinal) < 0) return false;
                }
                return nonEmpty == expectedSorted.Length;
            }

            static bool SameSortedStrings(List<string> actual, string[] expectedSorted)
            {
                if (actual.Count != expectedSorted.Length) return false;
                if (actual.Count == 0) return true;
                var sorted = actual.ToArray();
                Array.Sort(sorted, StringComparer.Ordinal);
                for (int i = 0; i < sorted.Length; i++)
                    if (!string.Equals(sorted[i], expectedSorted[i], StringComparison.Ordinal)) return false;
                return true;
            }

            static bool SameStringList(List<string> a, List<string> b)
            {
                if (a.Count != b.Count) return false;
                for (int i = 0; i < a.Count; i++)
                    if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
                return true;
            }

            static bool SameObjectRef(ObjectRef? a, ObjectRef? b)
            {
                if (!a.HasValue && !b.HasValue) return true;
                if (!a.HasValue || !b.HasValue) return false;
                var av = a.Value;
                var bv = b.Value;
                return av.FileId == bv.FileId && av.Type == bv.Type && string.Equals(av.Guid, bv.Guid, StringComparison.Ordinal);
            }

            static bool SameFloat(float a, float b) =>
                BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b)
                || string.Equals(FloatText.Format(a), FloatText.Format(b), StringComparison.Ordinal);
        }

        // ------------------------------------------------------------------ persistent clean validation cache

        sealed class ValidationBatch
        {
            readonly Dictionary<Shader, string> m_ShaderFingerprints = new Dictionary<Shader, string>(ReferenceEqualityComparer.Instance);
            readonly Dictionary<string, string> m_FileHashes = new Dictionary<string, string>(StringComparer.Ordinal);
            readonly Dictionary<string, string> m_ResolvedIncludes = new Dictionary<string, string>(StringComparer.Ordinal);
            readonly Dictionary<string, AssetDatabaseRuntime.AssetInfo> m_AssetInfoByGuid = new Dictionary<string, AssetDatabaseRuntime.AssetInfo>(StringComparer.OrdinalIgnoreCase);
            readonly Dictionary<string, string> m_GeneratedShaderFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            readonly string m_PipelineFingerprint;
            readonly string m_GlobalRenderPipeline;
            readonly int m_GlobalMaxLod;
            readonly int m_ColorSpace;
            readonly string m_Family;
            readonly bool m_DiskEnabled;

            internal ValidationBatch()
            {
                m_GlobalRenderPipeline = Shader.globalRenderPipeline ?? "";
                m_GlobalMaxLod = Shader.globalMaximumLOD;
                m_ColorSpace = (int)QualitySettings.activeColorSpace;
                m_Family = Compat.Family.ToString();
                m_DiskEnabled = EnsureDiskCacheLoaded(m_Family);
                m_PipelineFingerprint = m_DiskEnabled ? ComputePipelineFingerprint(GraphicsSettings.currentRenderPipeline) : null;
            }

            internal bool IsCleanHit(string assetKey, string inputHash) =>
                m_DiskEnabled && s_CleanCache != null
                && s_CleanCache.TryGetValue(assetKey, out var cached)
                && string.Equals(cached, inputHash, StringComparison.Ordinal);

            internal void RecordClean(string assetKey, string inputHash)
            {
                if (!m_DiskEnabled || s_CleanCache == null) return;
                if (s_CleanCache.TryGetValue(assetKey, out var existing) && string.Equals(existing, inputHash, StringComparison.Ordinal))
                    return;
                s_CleanCache[assetKey] = inputHash;
                s_CleanCacheDirty = true;
            }

            internal void Invalidate(string assetKey)
            {
                if (!m_DiskEnabled || s_CleanCache == null) return;
                if (s_CleanCache.Remove(assetKey)) s_CleanCacheDirty = true;
            }

            internal void Flush()
            {
                if (!m_DiskEnabled || !s_CleanCacheDirty || s_CleanCache == null || string.IsNullOrEmpty(s_CleanCachePath)) return;
                var temp = s_CleanCachePath + "." + Environment.ProcessId + ".tmp";
                try
                {
                    var dir = Path.GetDirectoryName(s_CleanCachePath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    var payload = new CacheFile
                    {
                        Format = CacheFormatVersion,
                        Family = s_CleanCacheFamily,
                        UnityDataPath = s_CleanCacheUnityDataPath,
                        Clean = s_CleanCache,
                    };
                    File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(payload, s_Json));
                    File.Move(temp, s_CleanCachePath, overwrite: true);
                    s_CleanCacheDirty = false;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    try { if (File.Exists(temp)) File.Delete(temp); }
                    catch (Exception) { }
                }
            }

            internal bool TryBuildKey(Material material, EditorEntry entry, out string assetKey, out string inputHash)
            {
                assetKey = null;
                inputHash = null;
                if (!m_DiskEnabled || m_PipelineFingerprint == null || material == null || !material.IsPersistentAsset) return false;
                if (material.shader == null || material.UnresolvedShaderReference.HasValue) return false;
                if (!TryGetUnmodifiedMatFile(material, out var guid, out var fileId, out var matHash)) return false;

                var sb = new StringBuilder(512);
                sb.Append("v=").Append(CacheFormatVersion)
                  .Append("\nfamily=").Append(m_Family)
                  .Append("\npipeline=").Append(m_PipelineFingerprint)
                  .Append("\nglobalPipeline=").Append(m_GlobalRenderPipeline)
                  .Append("\nglobalLod=").Append(m_GlobalMaxLod)
                  .Append("\ncolorSpace=").Append(m_ColorSpace)
                  .Append("\neditor=").Append(entry.Type.FullName)
                  .Append("\nasm=").Append(entry.AssemblyFingerprint)
                  .Append("\nmat=").Append(guid).Append(':').Append(fileId).Append(':').Append(matHash);
                AppendMaterialTextures(material, sb);

                // Material variants inherit state from their parent chain: every ancestor must also be
                // a clean unmodified .mat asset, and all ancestor file hashes and resolved textures enter the key.
                if (material.parent != null)
                {
                    HashSet<Material> visited = null;
                    var parent = material.parent;
                    int depth = 0;
                    while (parent != null)
                    {
                        if (++depth > MaxVariantChainDepth) return false;
                        if (!(visited ??= new HashSet<Material>(ReferenceEqualityComparer.Instance)).Add(parent)) return false;
                        if (!parent.IsPersistentAsset || EditorUtility.IsDirty(parent) || EditorUtility.GetDirtyCount(parent) != 0)
                            return false;
                        if (!TryGetUnmodifiedMatFile(parent, out var pGuid, out var pFileId, out var pHash))
                            return false;
                        sb.Append("\nparent=").Append(pGuid).Append(':').Append(pFileId).Append(':').Append(pHash);
                        AppendMaterialTextures(parent, sb);
                        parent = parent.parent;
                    }
                }

                var shaderFp = ShaderFingerprint(material.shader, null);
                if (shaderFp == null) return false;
                sb.Append("\nshader=").Append(shaderFp);

                assetKey = guid + ":" + fileId.ToString(CultureInfo.InvariantCulture);
                inputHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
                return true;
            }

            string ComputePipelineFingerprint(RenderPipelineAsset pipeline)
            {
                if (pipeline == null) return "none";
                if (!pipeline.IsPersistentAsset || EditorUtility.IsDirty(pipeline) || EditorUtility.GetDirtyCount(pipeline) != 0)
                    return null;
                if (!AssetDatabaseRuntime.TryGetLocation(pipeline, out var guid, out var fileId)
                    || string.IsNullOrEmpty(guid)
                    || guid.StartsWith("0000000000000000", StringComparison.Ordinal))
                    return null;

                var dirtyGuids = CollectDirtyAssetGuids();
                if (dirtyGuids.Contains(guid)) return null;

                var info = GetAssetInfo(guid);
                string physical = info?.File;
                if (string.IsNullOrEmpty(physical) || !File.Exists(physical)) return null;

                var sb = new StringBuilder(256);
                sb.Append(pipeline.GetType().FullName ?? "")
                  .Append('|').Append(guid).Append(':').Append(fileId);
                var visitedGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!AppendPipelineAssetClosure(guid, physical, 0, dirtyGuids, visitedGuids, sb))
                    return null;
                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
            }

            bool AppendPipelineAssetClosure(string guid, string physicalPath, int depth,
                HashSet<string> dirtyGuids, HashSet<string> visitedGuids, StringBuilder sb)
            {
                if (!visitedGuids.Add(guid)) return true;
                if (depth > MaxPipelineAssetDepth || dirtyGuids.Contains(guid)) return false;
                var hash = HashFile(physicalPath);
                if (hash == null) return false;
                sb.Append('\n').Append(guid).Append('=').Append(hash);

                string text;
                try { text = File.ReadAllText(physicalPath); }
                catch (Exception) { return false; }

                int search = 0;
                while (search < text.Length)
                {
                    int idx = text.IndexOf("guid:", search, StringComparison.Ordinal);
                    if (idx < 0) break;
                    search = idx + 5;
                    while (search < text.Length && (text[search] == ' ' || text[search] == '\t')) search++;
                    if (search + 32 > text.Length) break;
                    bool isHex = true;
                    for (int k = 0; k < 32; k++)
                    {
                        char c = text[search + k];
                        if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                        {
                            isHex = false;
                            break;
                        }
                    }
                    if (!isHex) continue;
                    string refGuid = text.Substring(search, 32);
                    search += 32;
                    if (refGuid.StartsWith("0000000000000000", StringComparison.Ordinal) || visitedGuids.Contains(refGuid))
                        continue;
                    var refInfo = GetAssetInfo(refGuid);
                    if (refInfo == null || string.IsNullOrEmpty(refInfo.Path) || string.IsNullOrEmpty(refInfo.File))
                        continue;
                    if (!refInfo.Path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!AppendPipelineAssetClosure(refGuid, refInfo.File, depth + 1, dirtyGuids, visitedGuids, sb))
                        return false;
                }
                return true;
            }

            static HashSet<string> CollectDirtyAssetGuids()
            {
                var guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var id in EditorUtility.DirtyIds)
                {
                    var obj = ObjectRegistry.FindById(id);
                    if (obj != null && obj.IsPersistentAsset && AssetDatabaseRuntime.TryGetLocation(obj, out var g, out _) && !string.IsNullOrEmpty(g))
                        guids.Add(g);
                }
                return guids;
            }

            static void AppendMaterialTextures(Material m, StringBuilder sb)
            {
                if (m.m_Textures.Count == 0) return;
                var entries = new List<(string Name, Material.TextureSlot Slot)>(m.m_Textures.Count);
                foreach (var pair in m.m_Textures)
                    entries.Add((Shader.IdToName(pair.Key) ?? "", pair.Value));
                entries.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                for (int i = 0; i < entries.Count; i++)
                {
                    var (name, slot) = entries[i];
                    sb.Append("\ntex=").Append(name).Append(':');
                    if (slot.Texture != null)
                    {
                        sb.Append('1').Append(':').Append(slot.Texture.GetType().FullName);
                        if (AssetDatabaseRuntime.TryGetLocation(slot.Texture, out var tGuid, out var tFileId))
                            sb.Append(':').Append(tGuid).Append(':').Append(tFileId);
                        else
                            sb.Append(":mem:").Append(slot.Texture.GetInstanceID());
                    }
                    else
                    {
                        sb.Append('0');
                        if (slot.Unresolved is ObjectRef u)
                            sb.Append(":u:").Append(u.Guid ?? "").Append(':').Append(u.FileId).Append(':').Append(u.Type);
                    }
                }
            }

            bool TryGetUnmodifiedMatFile(Material material, out string guid, out long fileId, out string fileHash)
            {
                guid = null;
                fileId = 0;
                fileHash = null;
                if (!s_LoadedStamps.TryGetValue(material, out var stamp)) return false;
                if (!stamp.MatchesUnmodified(material)) return false;

                if (!AssetDatabaseRuntime.TryGetLocation(material, out guid, out fileId) || string.IsNullOrEmpty(guid))
                    return false;
                if (guid.StartsWith("0000000000000000", StringComparison.Ordinal) || guid.StartsWith("bundle:", StringComparison.Ordinal))
                    return false;

                string assetPath = stamp.AssetPath;
                string physicalPath = null;
                if (!string.IsNullOrEmpty(assetPath))
                {
                    if (!assetPath.EndsWith(".mat", StringComparison.OrdinalIgnoreCase)) return false;
                    if (assetPath.StartsWith("Assets/", StringComparison.Ordinal))
                        physicalPath = Path.Combine(ProjectInfo.ProjectPath, assetPath);
                }

                if (physicalPath == null)
                {
                    var info = GetAssetInfo(guid);
                    if (info == null || string.IsNullOrEmpty(info.Path) || !info.Path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
                        return false;
                    physicalPath = info.File;
                }

                if (string.IsNullOrEmpty(physicalPath)) return false;
                fileHash = HashFile(physicalPath);
                return fileHash != null;
            }

            string ShaderFingerprint(Shader shader, HashSet<Shader> visiting)
            {
                if (shader == null) return "";
                if (m_ShaderFingerprints.TryGetValue(shader, out var cached)) return cached;
                bool addedToVisiting = false;
                if (visiting != null)
                {
                    if (!visiting.Add(shader)) return "cycle:" + shader.name;
                    addedToVisiting = true;
                }
                else
                {
                    visiting = new HashSet<Shader>(ReferenceEqualityComparer.Instance) { shader };
                    addedToVisiting = true;
                }
                try
                {
                var sb = new StringBuilder(512);
                sb.Append("name=").Append(shader.name ?? "")
                  .Append("\nsourceKey=").Append(shader.m_SourceKey ?? "")
                  .Append("\nqueue=").Append(shader.m_RenderQueue)
                  .Append("\nlod=").Append(shader.maximumLOD)
                  .Append("\ncustomEditor=").Append(shader.m_CustomEditor ?? "")
                  .Append("\nfallback=").Append(shader.m_Fallback ?? "");

                for (int i = 0; i < shader.m_PipelineEditors.Count; i++)
                {
                    var (ed, pl) = shader.m_PipelineEditors[i];
                    sb.Append("\npe=").Append(pl ?? "").Append('=').Append(ed ?? "");
                }

                for (int i = 0; i < shader.m_Properties.Count; i++)
                {
                    var p = shader.m_Properties[i];
                    sb.Append("\nprop=").Append(p.Name ?? "")
                      .Append('|').Append((int)p.Type)
                      .Append('|').Append((int)p.Flags)
                      .Append('|').Append((int)p.Dimension)
                      .Append('|').Append(BitConverter.SingleToInt32Bits(p.DefaultValue.x))
                      .Append(',').Append(BitConverter.SingleToInt32Bits(p.DefaultValue.y))
                      .Append(',').Append(BitConverter.SingleToInt32Bits(p.DefaultValue.z))
                      .Append(',').Append(BitConverter.SingleToInt32Bits(p.DefaultValue.w));
                }

                AppendShaderTextures(shader, sb);

                string shaderAssetFile = shader.m_AssetFile;
                string assetPathFile = null;
                if (AssetDatabaseRuntime.TryGetLocation(shader, out var shaderGuid, out var shaderFileId)
                    && !string.IsNullOrEmpty(shaderGuid)
                    && !shaderGuid.StartsWith("0000000000000000", StringComparison.Ordinal))
                {
                    sb.Append("\nloc=").Append(shaderGuid).Append(':').Append(shaderFileId);
                    var info = GetAssetInfo(shaderGuid);
                    if (info != null)
                    {
                        sb.Append("\npath=").Append(info.Path ?? "");
                        assetPathFile = info.File;
                    }
                }

                if (!string.IsNullOrEmpty(shaderAssetFile))
                {
                    var fileHash = HashFile(shaderAssetFile);
                    if (fileHash == null) return null;
                    sb.Append("\nfile=").Append(fileHash);
                    var metaHash = HashOptionalFile(shaderAssetFile + ".meta");
                    if (metaHash != null) sb.Append("\nmeta=").Append(metaHash);
                    if (!AppendShaderSourceDependencies(shaderAssetFile, Path.GetDirectoryName(shaderAssetFile), sb, new HashSet<string>(StringComparer.Ordinal), visiting))
                        return null;
                }
                else if (TryExtractSourceKeyHashPrefix(shader.m_SourceKey, out var generatedPrefix))
                {
                    // Generated shaders (e.g. ShaderGraph) have m_AssetFile == null and live in UnboundDirectory/GeneratedShaders.
                    var generatedFile = ResolveGeneratedShaderFile(generatedPrefix);
                    if (generatedFile == null) return null;
                    var genHash = HashFile(generatedFile);
                    if (genHash == null) return null;
                    sb.Append("\ngen=").Append(genHash);
                    if (!AppendShaderSourceDependencies(generatedFile, Path.GetDirectoryName(generatedFile), sb, new HashSet<string>(StringComparer.Ordinal), visiting))
                        return null;
                }

                if (!string.IsNullOrEmpty(assetPathFile) && !string.Equals(assetPathFile, shaderAssetFile, StringComparison.Ordinal))
                {
                    var srcHash = HashFile(assetPathFile);
                    if (srcHash == null) return null;
                    sb.Append("\nsrc=").Append(srcHash);
                    var srcMetaHash = HashOptionalFile(assetPathFile + ".meta");
                    if (srcMetaHash != null) sb.Append("\nsrcMeta=").Append(srcMetaHash);
                }

                if (!string.IsNullOrEmpty(shader.m_Fallback)
                    && !string.Equals(shader.m_Fallback, "Off", StringComparison.OrdinalIgnoreCase))
                {
                    var fallback = Shader.Find(shader.m_Fallback);
                    if (fallback != null && !ReferenceEquals(fallback, shader))
                    {
                        var fbFp = ShaderFingerprint(fallback, visiting);
                        if (fbFp == null) return null;
                        sb.Append("\nfb=").Append(fbFp);
                    }
                    else
                    {
                        sb.Append("\nfb=missing:").Append(shader.m_Fallback);
                    }
                }

                var fp = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
                if (visiting.Count == 1) m_ShaderFingerprints[shader] = fp;
                return fp;
                }
                finally
                {
                    if (addedToVisiting) visiting.Remove(shader);
                }
            }

            void AppendShaderTextures(Shader shader, StringBuilder sb)
            {
                AppendNamedTextures("defTex", shader.m_DefaultTextures, sb);
                AppendNamedTextures("nonModTex", shader.m_NonModifiableTextures, sb);
                var importerTex = shader.m_ImporterTextures;
                if (importerTex == null || importerTex.Count == 0) return;
                var entries = new List<string>(importerTex.Count);
                for (int i = 0; i < importerTex.Count; i++)
                {
                    var (name, reference, nonModifiable) = importerTex[i];
                    bool resolved = !string.IsNullOrEmpty(reference.Guid)
                        && (reference.Guid.StartsWith("0000000000000000", StringComparison.Ordinal) || GetAssetInfo(reference.Guid) != null);
                    entries.Add($"{name}|{reference.Guid ?? ""}:{reference.FileId}|{(nonModifiable ? 1 : 0)}|{(resolved ? 1 : 0)}");
                }
                entries.Sort(StringComparer.Ordinal);
                for (int i = 0; i < entries.Count; i++) sb.Append("\nimpTex=").Append(entries[i]);
            }

            static void AppendNamedTextures(string prefix, Dictionary<string, Texture> dict, StringBuilder sb)
            {
                if (dict == null || dict.Count == 0) return;
                var keys = new string[dict.Count];
                int idx = 0;
                foreach (var k in dict.Keys) keys[idx++] = k;
                Array.Sort(keys, StringComparer.Ordinal);
                for (int i = 0; i < keys.Length; i++)
                {
                    var k = keys[i];
                    var tex = dict[k];
                    sb.Append('\n').Append(prefix).Append('=').Append(k).Append(':');
                    if (tex != null)
                    {
                        sb.Append('1').Append(':').Append(tex.GetType().FullName);
                        if (AssetDatabaseRuntime.TryGetLocation(tex, out var g, out var fid))
                            sb.Append(':').Append(g).Append(':').Append(fid);
                        else
                            sb.Append(":mem:").Append(tex.GetInstanceID());
                    }
                    else
                    {
                        sb.Append('0');
                    }
                }
            }

            static bool TryExtractSourceKeyHashPrefix(string sourceKey, out string prefix)
            {
                prefix = null;
                if (string.IsNullOrEmpty(sourceKey)) return false;
                int sep = sourceKey.LastIndexOf(Shader.SourceKeySeparator, StringComparison.Ordinal);
                if (sep < 0 || sep + Shader.SourceKeySeparator.Length >= sourceKey.Length) return false;
                var candidate = sourceKey.Substring(sep + Shader.SourceKeySeparator.Length);
                if (candidate.Length < 8) return false;
                for (int i = 0; i < candidate.Length; i++)
                {
                    char c = candidate[i];
                    if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                        return false;
                }
                prefix = candidate;
                return true;
            }

            string ResolveGeneratedShaderFile(string hashPrefix)
            {
                if (m_GeneratedShaderFiles.TryGetValue(hashPrefix, out var cached)) return cached;
                string found = null;
                try
                {
                    var genDir = ProjectInfo.UnboundPath("GeneratedShaders");
                    if (Directory.Exists(genDir))
                    {
                        var matches = Directory.GetFiles(genDir, hashPrefix + "*.shader");
                        if (matches.Length == 1) found = matches[0];
                    }
                }
                catch (Exception) { found = null; }
                m_GeneratedShaderFiles[hashPrefix] = found;
                return found;
            }

            bool AppendShaderSourceDependencies(string sourceFile, string rootDir, StringBuilder sb, HashSet<string> visitedFiles, HashSet<Shader> visitingShaders)
            {
                if (string.IsNullOrEmpty(sourceFile) || !visitedFiles.Add(sourceFile)) return true;
                string text;
                try { text = File.ReadAllText(sourceFile); }
                catch (Exception) { return false; }
                string dir = Path.GetDirectoryName(sourceFile);
                int ifDepth = 0;
                bool inBlockComment = false;
                int pos = 0;
                while (pos < text.Length)
                {
                    int lineEnd = text.IndexOf('\n', pos);
                    if (lineEnd < 0) lineEnd = text.Length;
                    var line = text.AsSpan(pos, lineEnd - pos);
                    pos = lineEnd + 1;

                    if (inBlockComment)
                    {
                        int endComment = line.IndexOf("*/".AsSpan());
                        if (endComment < 0) continue;
                        line = line.Slice(endComment + 2);
                        inBlockComment = false;
                    }

                    var span = line.TrimStart();
                    if (span.Length == 0) continue;
                    if (span.StartsWith("//".AsSpan())) continue;
                    if (span.StartsWith("/*".AsSpan()))
                    {
                        int endComment = span.Slice(2).IndexOf("*/".AsSpan());
                        if (endComment < 0) { inBlockComment = true; continue; }
                        span = span.Slice(endComment + 4).TrimStart();
                        if (span.Length == 0) continue;
                    }

                    if (span[0] == '#')
                    {
                        var rest = span.Slice(1).TrimStart();
                        if (rest.StartsWith("if", StringComparison.Ordinal))
                        {
                            ifDepth++;
                            continue;
                        }
                        if (rest.StartsWith("endif", StringComparison.Ordinal))
                        {
                            if (ifDepth > 0) ifDepth--;
                            continue;
                        }
                        if (!TryConsumeIncludeDirective(rest, out var includeArgs)) continue;
                        if (!TryParseIncludePath(includeArgs, out var includePath)) return false;
                        string resolved = ResolveIncludePath(dir, rootDir, includePath, out bool authoritativeAbsent);
                        if (resolved != null)
                        {
                            var incHash = HashFile(resolved);
                            if (incHash == null) return false;
                            sb.Append("\ninc=").Append(includePath).Append(':').Append(incHash);
                            if (!AppendShaderSourceDependencies(resolved, rootDir, sb, visitedFiles, visitingShaders))
                                return false;
                        }
                        else if (ifDepth > 0 && authoritativeAbsent)
                        {
                            // Optional/platform-gated include whose package/file is genuinely absent on disk:
                            // adding the file later flips this key from "absent" to its content hash.
                            sb.Append("\ninc=").Append(includePath).Append(":absent");
                        }
                        else
                        {
                            return false;
                        }
                    }
                    else if (span.Length >= 9 && span.Slice(0, 7).Equals("UsePass".AsSpan(), StringComparison.OrdinalIgnoreCase)
                        && (span[7] == ' ' || span[7] == '\t' || span[7] == '"'))
                    {
                        int openQuote = span.IndexOf('"');
                        if (openQuote < 0) return false;
                        int closeQuote = span.Slice(openQuote + 1).IndexOf('"');
                        if (closeQuote <= 0) return false;
                        string usePassTarget = span.Slice(openQuote + 1, closeQuote).ToString();
                        int slash = usePassTarget.LastIndexOf('/');
                        if (slash <= 0) return false;
                        string targetShaderName = usePassTarget.Substring(0, slash);
                        var targetShader = Shader.Find(targetShaderName);
                        if (targetShader == null) return false;
                        var targetFp = ShaderFingerprint(targetShader, visitingShaders);
                        if (targetFp == null) return false;
                        sb.Append("\nusePass=").Append(usePassTarget).Append(':').Append(targetFp);
                    }

                    // Track any block comment opened later on the same line (ignoring quotes for simplicity).
                    int blockOpen = span.LastIndexOf("/*".AsSpan());
                    if (blockOpen >= 0 && span.Slice(blockOpen + 2).IndexOf("*/".AsSpan()) < 0)
                    {
                        int lineComment = span.IndexOf("//".AsSpan());
                        if (lineComment < 0 || blockOpen < lineComment) inBlockComment = true;
                    }
                }
                return true;
            }

            static bool TryConsumeIncludeDirective(ReadOnlySpan<char> directive, out ReadOnlySpan<char> args)
            {
                args = default;
                int len;
                if (directive.StartsWith("include_with_pragmas", StringComparison.Ordinal)) len = "include_with_pragmas".Length;
                else if (directive.StartsWith("include", StringComparison.Ordinal)) len = "include".Length;
                else return false;
                if (directive.Length > len)
                {
                    char next = directive[len];
                    if (next != ' ' && next != '\t' && next != '"' && next != '<' && next != '\r') return false;
                }
                args = directive.Slice(len).TrimStart();
                return true;
            }

            static bool TryParseIncludePath(ReadOnlySpan<char> args, out string includePath)
            {
                includePath = null;
                if (args.Length < 3) return false;
                char close;
                if (args[0] == '"') close = '"';
                else if (args[0] == '<') close = '>';
                else return false;
                int end = args.Slice(1).IndexOf(close);
                if (end <= 0) return false;
                includePath = args.Slice(1, end).ToString();
                return true;
            }

            string ResolveIncludePath(string currentDir, string rootDir, string includePath, out bool authoritativeAbsent)
            {
                authoritativeAbsent = false;
                if (string.IsNullOrEmpty(includePath)) return null;
                string normalized = includePath.Replace('\\', '/');
                if (normalized.StartsWith("Assets/", StringComparison.Ordinal))
                {
                    authoritativeAbsent = true;
                    string candidate = Path.Combine(ProjectInfo.ProjectPath, normalized);
                    return File.Exists(candidate) ? Path.GetFullPath(candidate) : null;
                }
                if (normalized.StartsWith("Packages/", StringComparison.Ordinal))
                {
                    if (m_ResolvedIncludes.TryGetValue(normalized, out var cached))
                    {
                        authoritativeAbsent = Native.IsReady;
                        return cached;
                    }
                    string found = null;
                    if (Native.IsReady)
                    {
                        authoritativeAbsent = true;
                        try
                        {
                            var info = AssetDatabaseRuntime.InfoByPath(normalized);
                            if (info != null && !string.IsNullOrEmpty(info.File) && File.Exists(info.File))
                                found = Path.GetFullPath(info.File);
                        }
                        catch (Exception) { }
                    }
                    else
                    {
                        string localPkg = Path.Combine(ProjectInfo.ProjectPath, normalized);
                        if (File.Exists(localPkg)) found = Path.GetFullPath(localPkg);
                    }
                    m_ResolvedIncludes[normalized] = found;
                    return found;
                }
                if (!string.IsNullOrEmpty(currentDir))
                {
                    string relative = Path.Combine(currentDir, normalized);
                    if (File.Exists(relative)) return Path.GetFullPath(relative);
                }
                if (!string.IsNullOrEmpty(rootDir) && !string.Equals(rootDir, currentDir, StringComparison.Ordinal))
                {
                    string fromRoot = Path.Combine(rootDir, normalized);
                    if (File.Exists(fromRoot)) return Path.GetFullPath(fromRoot);
                }
                var dataPath = UnityInstallInfo.DataPath;
                if (!string.IsNullOrEmpty(dataPath))
                {
                    string builtinInclude = Path.Combine(dataPath, "CGIncludes", normalized);
                    if (File.Exists(builtinInclude)) return Path.GetFullPath(builtinInclude);
                }
                authoritativeAbsent = !string.IsNullOrEmpty(dataPath);
                return null;
            }

            AssetDatabaseRuntime.AssetInfo GetAssetInfo(string guid)
            {
                if (m_AssetInfoByGuid.TryGetValue(guid, out var cached)) return cached;
                AssetDatabaseRuntime.AssetInfo info = null;
                if (AssetDatabaseRuntime.InfoOverride != null || Native.IsReady)
                {
                    try { info = AssetDatabaseRuntime.Info(guid); }
                    catch (Exception) { }
                }
                m_AssetInfoByGuid[guid] = info;
                return info;
            }

            string HashFile(string path)
            {
                if (m_FileHashes.TryGetValue(path, out var cached)) return cached;
                string hash = null;
                try
                {
                    if (File.Exists(path))
                    {
                        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
                        hash = Convert.ToHexString(SHA256.HashData(stream));
                    }
                }
                catch (Exception) { hash = null; }
                m_FileHashes[path] = hash;
                return hash;
            }

            string HashOptionalFile(string path) => File.Exists(path) ? HashFile(path) : null;
        }

        static bool EnsureDiskCacheLoaded(string family)
        {
            if (string.IsNullOrEmpty(ProjectInfo.ProjectPath)) return false;
            var unboundDir = ProjectInfo.UnboundDirectory(ProjectInfo.ProjectPath);
            if (string.IsNullOrEmpty(unboundDir)) return false;
            var path = Path.Combine(unboundDir, CacheFileName);
            var unityDataPath = UnityInstallInfo.DataPath ?? "";
            if (s_CleanCache != null
                && string.Equals(s_CleanCachePath, path, StringComparison.Ordinal)
                && string.Equals(s_CleanCacheFamily, family, StringComparison.Ordinal)
                && string.Equals(s_CleanCacheUnityDataPath, unityDataPath, StringComparison.Ordinal))
                return true;

            s_CleanCachePath = path;
            s_CleanCacheFamily = family;
            s_CleanCacheUnityDataPath = unityDataPath;
            s_CleanCacheDirty = false;
            s_CleanCache = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                if (File.Exists(path))
                {
                    var loaded = JsonSerializer.Deserialize<CacheFile>(File.ReadAllBytes(path), s_Json);
                    if (loaded != null
                        && loaded.Format == CacheFormatVersion
                        && string.Equals(loaded.Family, family, StringComparison.Ordinal)
                        && string.Equals(loaded.UnityDataPath ?? "", unityDataPath, StringComparison.Ordinal)
                        && loaded.Clean != null)
                    {
                        s_CleanCache = new Dictionary<string, string>(loaded.Clean, StringComparer.Ordinal);
                    }
                }
            }
            catch (Exception e) when (e is JsonException || e is IOException || e is UnauthorizedAccessException)
            {
                s_CleanCache = new Dictionary<string, string>(StringComparer.Ordinal);
            }
            return true;
        }
    }
}
