using System;
using System.Collections.Generic;
using System.IO;
using Unbound.Runtime;
using UnityEditor.AssetImporters;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.VFX;
using Object = UnityEngine.Object;

namespace UnityEditor.VFX
{
    /// <summary>The importer of Visual Effect Graph files; its .meta keeps what the graph shows
    /// in the template window.</summary>
    internal sealed partial class VisualEffectImporter : AssetImporter
    {
        string m_TemplateName = "", m_TemplateCategory = "", m_TemplateDescription = "";
        ObjectRef m_TemplateIcon, m_TemplateThumbnail;
        Texture2D m_Icon, m_Thumbnail;
        bool m_TexturesResolved;
        bool m_TemplateEdited;

        public VisualEffectImporter() { }

        internal override bool HasPendingInMemoryEdits =>
            base.HasPendingInMemoryEdits || m_TemplateEdited;

        internal override void ClearModifiedState()
        {
            base.ClearModifiedState();
            m_TemplateEdited = false;
        }

        internal override void ReadSettings(YNode body)
        {
            m_TemplateEdited = false;
            var template = body.Get("template");
            if (template == null) return;
            m_TemplateName = template.Str("name");
            m_TemplateCategory = template.Str("category");
            m_TemplateDescription = template.Str("description");
            m_TemplateIcon = template.Ref("icon");
            m_TemplateThumbnail = template.Ref("thumbnail");
        }

        public VFXTemplate templateProperty
        {
            get
            {
                CheckImporterState("get_templateProperty");
                if (!m_TexturesResolved)
                {
                    // The .meta's textures load when first asked for, not with every importer.
                    m_TexturesResolved = true;
                    m_Icon = Load(m_TemplateIcon);
                    m_Thumbnail = Load(m_TemplateThumbnail);
                }
                return new VFXTemplate { name = m_TemplateName, category = m_TemplateCategory, description = m_TemplateDescription, icon = m_Icon, thumbnail = m_Thumbnail };
            }
            set
            {
                CheckImporterState("set_templateProperty");
                m_TemplateName = value.name ?? "";
                m_TemplateCategory = value.category ?? "";
                m_TemplateDescription = value.description ?? "";
                m_Icon = value.icon;
                m_Thumbnail = value.thumbnail;
                m_TexturesResolved = true;
                m_TemplateEdited = true;
                PromoteCached();
            }
        }

        static Texture2D Load(ObjectRef reference) =>
            reference.IsNull || string.IsNullOrEmpty(reference.Guid) ? null : AssetDatabaseRuntime.Load(reference.Guid, reference.FileId, typeof(Texture2D)) as Texture2D;
    }
}

namespace Unbound.Runtime
{
    using UnityEditor;
    using UnityEditor.VFX;

    /// <summary>
    /// Imports Visual Effect Graph files (<c>.vfx</c>, and the subgraphs <c>.vfxoperator</c> and
    /// <c>.vfxblock</c>) by running the graph package's own compiler, as the Editor does:
    /// <list type="number">
    /// <item>the file's objects load (the resource and the package's graph models) and the asset
    /// object is made: a <see cref="VisualEffectAsset"/>, or a subgraph object by extension, under
    /// the file id every graph's asset has; a subgraph's import ends here;</item>
    /// <item>the package compiles the graph into the resource
    /// (<see cref="VisualEffectResource.SetRuntimeData"/>);</item>
    /// <item>each compiled shader source becomes a <see cref="Shader"/> or a
    /// <see cref="ComputeShader"/>, compiled like any other from
    /// <c>Library/Unbound/GeneratedShaders</c>;</item>
    /// <item>the asset takes the resource's settings and systems, each task with its processor: the
    /// object of its shader source, else its own object;</item>
    /// <item>each output task's shader gets a material (one per shader, set up by the package from
    /// the task's model), which becomes the task's processor.</item>
    /// </list>
    /// A graph loaded from disk is not sanitized yet, and the package compiles nothing then: it
    /// sanitizes the graph when told the asset was imported and forces a second import, which
    /// compiles. Unbound runs no post-import pass for other assets; here it tells the postprocessors
    /// of the package that registered the compile hook, and only those.
    /// Matches the Unity 6000.0.71f1 Editor (tests/projects/vfx).
    /// </summary>
    internal static class VisualEffectImports
    {
        /// <summary>The file id of the asset object in every graph file.</summary>
        internal const long AssetFileId = 8926484042661614526;

        /// <summary>The compiled-graph version from which output tasks draw with materials
        /// instead of their shaders.</summary>
        const uint MaterialsSinceVersion = 3;

        static bool s_WarnedNoPackage, s_WarnedVariantLock;
        static readonly HashSet<string> s_EvictedResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, HashSet<string>> s_SubgraphObservedDeps = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        internal static void CollectTransitiveSubgraphDeps(HashSet<string> seedGuids, HashSet<string> destination)
        {
            if (seedGuids == null || destination == null) return;
            var queue = new Queue<string>();
            foreach (var g in seedGuids)
            {
                if (!string.IsNullOrEmpty(g) && destination.Add(g))
                    queue.Enqueue(g);
            }
            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                if (!s_SubgraphObservedDeps.TryGetValue(cur, out var children) || children == null) continue;
                foreach (var child in children)
                {
                    if (!string.IsNullOrEmpty(child) && destination.Add(child))
                        queue.Enqueue(child);
                }
            }
        }

        internal static LoadedFile Import(AssetDatabaseRuntime.AssetInfo info, Action<LoadedFile> publish)
        {
            s_EvictedResources.Remove(info.Guid);
            if (VisualEffectCompiledCache.TryLoad(info, out var cached))
            {
                s_EvictedResources.Add(info.Guid);
                publish(cached);
                return cached;
            }
            ScriptedImporterArtifactCache.DependencyRecorder recorded;
            LoadedFile file;
            VisualEffectObject main = null;
            VisualEffectResource resource;
            using (var recordScope = ScriptedImporterArtifactCache.BeginRecording(info.Guid, info.Path))
            {
                recorded = recordScope.Recorder;
                var documents = Native.LoadDocuments(info.Guid);
                file = ObjectGraphBuilder.Build(documents, info.Path, info.Guid, ObjectGraphBuilder.Kind.Asset, null, created =>
                {
                    using (ObjectRegistry.AsAssets()) main = CreateObject(info.Path);
                    created.Objects[AssetFileId] = main;
                    created.MainObject = main;
                    // The file's objects exist: the graph's models find their asset while they load.
                    publish(created);
                });
                file.MainObject = main;
                resource = FindResource(file);
                if (resource == null)
                {
                    Debug.LogWarning($"Unbound: {info.Path} holds no VisualEffectResource; its asset has no compiled graph.");
                    return file;
                }
                var contents = new List<Object>();
                foreach (var o in file.Objects.Values)
                    if (!ReferenceEquals(o, resource) && !ReferenceEquals(o, main)) contents.Add(o);
                resource.m_Contents = contents.ToArray();
                resource.m_Object = main;
                resource.m_AssetGuid = info.Guid;
                // The asset is what the import makes: the file's own objects are its source.
                file.SourceObjects = new HashSet<Object>(contents, ReferenceEqualityComparer.Instance) { resource };
                if (main is VisualEffectAsset asset) Build(resource, asset, file, null);
                // Compiling an unloaded graph on first load replays the package's sanitize/reimport
                // hook; silence SessionImports so an on-demand Play-mode load does not report a
                // session import to unrelated OnPostprocessAllAssets listeners.
                using (SessionImports.Muted()) NotifyImported(info.Path);
            }
            if (main is VisualEffectAsset compiledAsset && !s_EvictedResources.Contains(info.Guid))
                VisualEffectCompiledCache.TrySave(info, resource, compiledAsset, file, recorded);
            else if (main != null && !(main is VisualEffectAsset))
                s_SubgraphObservedDeps[info.Guid] = new HashSet<string>(recorded.ArtifactGuids, StringComparer.OrdinalIgnoreCase);
            return file;
        }

        /// <summary>The asset object of a graph file, by its extension.</summary>
        static VisualEffectObject CreateObject(string path)
        {
            VisualEffectObject main;
            if (path.EndsWith(VisualEffectSubgraphOperator.Extension, StringComparison.OrdinalIgnoreCase)) main = new VisualEffectSubgraphOperator();
            else if (path.EndsWith(VisualEffectSubgraphBlock.Extension, StringComparison.OrdinalIgnoreCase)) main = new VisualEffectSubgraphBlock();
            else main = VisualEffectAsset.Create();
            main.m_Name = Path.GetFileNameWithoutExtension(path);
            main.IsPersistentAsset = true;
            return main;
        }

        static VisualEffectResource FindResource(LoadedFile file)
        {
            foreach (var o in file.Objects.Values)
                if (o is VisualEffectResource resource) return resource;
            return null;
        }

        /// <summary>Detaches a loaded graph file's cached resource and source objects from
        /// <see cref="LoadedFile.Objects"/> and <see cref="AssetDatabaseRuntime"/> immediately and
        /// marks it for reload on the next <see cref="ResourceAtPath"/> or <see cref="Reimport"/>,
        /// while preserving the imported <see cref="VisualEffectAsset"/> and its compiled
        /// shaders/materials (measured: tests/projects/vfxresourcerest resource.deleteAtPath.{existing,compiled}).</summary>
        internal static void EvictResource(string guid)
        {
            if (string.IsNullOrEmpty(guid) || !AssetDatabaseRuntime.IsMainLoaded(guid)) return;
            var file = AssetDatabaseRuntime.LoadFile(guid);
            if (file != null && file.SourceObjects != null)
            {
                var removed = new List<long>();
                foreach (var pair in file.Objects)
                    if (pair.Key != AssetFileId && file.SourceObjects.Contains(pair.Value))
                        removed.Add(pair.Key);
                foreach (long id in removed) file.Objects.Remove(id);
                file.SourceObjects = null;
                if (removed.Count > 0) AssetDatabaseRuntime.RefreshObjects(file, removed);
            }
            s_EvictedResources.Add(guid);
        }

        static VisualEffectResource ReloadResource(string guid, string path, LoadedFile file)
        {
            LoadedFile fresh;
            ScriptedImporterArtifactCache.DependencyRecorder recorded;
            using (var recordScope = ScriptedImporterArtifactCache.BeginRecording(guid, path))
            {
                recorded = recordScope.Recorder;
                var documents = Native.LoadDocuments(guid);
                fresh = ObjectGraphBuilder.Build(documents, path, guid, ObjectGraphBuilder.Kind.Asset, null, null);
            }
            var resource = FindResource(fresh);
            if (resource == null) return FindResource(file);

            var main = file.MainObject as VisualEffectObject;
            var contents = new List<Object>();
            foreach (var o in fresh.Objects.Values)
                if (!ReferenceEquals(o, resource) && !ReferenceEquals(o, main)) contents.Add(o);
            resource.m_Contents = contents.ToArray();
            resource.m_Object = main;
            resource.m_AssetGuid = guid;

            foreach (var pair in fresh.Objects)
                if (pair.Key != AssetFileId)
                    file.Objects[pair.Key] = pair.Value;
            file.SourceObjects = new HashSet<Object>(contents, ReferenceEqualityComparer.Instance) { resource };
            AssetDatabaseRuntime.RefreshObjects(file, s_NoRemoved);
            if (main != null && !(main is VisualEffectAsset))
                s_SubgraphObservedDeps[guid] = new HashSet<string>(recorded.ArtifactGuids, StringComparer.OrdinalIgnoreCase);
            return resource;
        }

        static readonly List<long> s_NoRemoved = new List<long>();

        /// <summary>The resource of the graph file at a path; null for another asset.</summary>
        internal static VisualEffectResource ResourceAtPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            var guid = AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
            if (string.IsNullOrEmpty(guid) || !IsGraphPath(path)) return null;
            var file = AssetDatabaseRuntime.LoadFile(guid);
            if (file == null) return null;
            if (s_EvictedResources.Remove(guid)) return ReloadResource(guid, path, file);
            return FindResource(file);
        }

        /// <summary>Whether the graph file of a GUID imports an object of a type (a shader, a
        /// compute shader, a material): what a type filter over assets asks. The graph is
        /// imported to know, as the Editor's database knows from its import.</summary>
        internal static bool Imports<T>(string guid) where T : Object
        {
            if (!(AssetDatabaseRuntime.LoadFile(guid)?.MainObject is VisualEffectAsset asset)) return false;
            foreach (var o in asset.m_Imported)
                if (o is T) return true;
            return false;
        }

        internal static bool IsGraphPath(string path) =>
            path.EndsWith(VisualEffectResource.Extension, StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(VisualEffectSubgraphOperator.Extension, StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(VisualEffectSubgraphBlock.Extension, StringComparison.OrdinalIgnoreCase);

        /// <summary>A forced re-import of a loaded graph file (<c>AssetDatabase.ImportAsset</c>
        /// with <c>ForceUpdate</c>): the graph compiles again into the same asset object. False
        /// for a path that is not a loaded graph (it compiles when it loads).
        /// While StartAssetEditing holds imports back it runs at the last StopAssetEditing
        /// (Scripting API 6000.0, AssetDatabase.StartAssetEditing: no imports until then); the
        /// effects playing the graph start over with the new compile, as when their asset is set.</summary>
        internal static bool Reimport(string path)
        {
            if (string.IsNullOrEmpty(path) || !IsGraphPath(path)) return false;
            var guid = AssetDatabase.AssetPathToGUID(path);
            if (string.IsNullOrEmpty(guid) || !AssetDatabaseRuntime.IsMainLoaded(guid)) return false;
            var file = AssetDatabaseRuntime.LoadFile(guid);
            var resource = file != null
                ? (s_EvictedResources.Remove(guid) ? ReloadResource(guid, path, file) : FindResource(file))
                : null;
            if (resource == null) return false;
            if (s_NoReimport > 0) return true;
            if (AssetDatabase.Editing)
            {
                if (!s_Pending.Contains(guid)) s_Pending.Add(guid);
                return true;
            }
            AssetDatabase.InvalidateDependencyHash(guid, path);
            if (resource.m_Object is VisualEffectAsset asset)
            {
                VisualEffectCompiledCache.InvalidateForReimport(guid);
                var removed = new List<long>();
                Build(resource, asset, file, removed);
                AssetDatabaseRuntime.RefreshObjects(file, removed);
                RestartEffects(asset);
            }
            return true;
        }

        /// <summary>Every live effect playing <paramref name="asset"/> (hidden or DontSave ones too,
        /// not components of assets) starts over on its new compile: none keeps the shaders and
        /// materials the import replaced.</summary>
        internal static void RestartEffects(VisualEffectAsset asset)
        {
            foreach (var o in ObjectRegistry.All(typeof(VisualEffect)))
                if (o is VisualEffect effect && !effect.IsPersistentAsset && effect.visualEffectAsset == asset) effect.AssetRebuilt();
        }

        /// <summary>The graphs (GUIDs: one moved meanwhile is found) whose re-import StartAssetEditing
        /// held back, in request order.</summary>
        static readonly List<string> s_Pending = new List<string>();
        static int s_NoReimport;

        /// <summary>At the last StopAssetEditing: the held-back re-imports run.</summary>
        internal static void ReimportPending()
        {
            var pending = new List<string>(s_Pending);
            s_Pending.Clear();
            foreach (var guid in pending)
            {
                // One graph's failure leaves the others' imports (and the rest of StopAssetEditing).
                try { Reimport(AssetDatabase.GUIDToAssetPath(guid)); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        /// <summary>A scope in which a written graph is not imported again: the Editor's exit save
        /// (whether the Editor imports what its exit writes is unmeasured; nothing is left to
        /// use the import).</summary>
        internal static IDisposable NoReimport()
        {
            s_NoReimport++;
            return new Scope();
        }

        sealed class Scope : IDisposable
        {
            bool m_Done;
            public void Dispose() { if (!m_Done) { m_Done = true; s_NoReimport--; } }
        }

        /// <summary>Compiles the resource's graph and gives the asset the result: steps 2 to 5 of
        /// the import.</summary>
        /// <param name="removed">Takes the file ids of the objects a previous import made, which this one replaces.</param>
        static void Build(VisualEffectResource resource, VisualEffectAsset asset, LoadedFile file, List<long> removed)
        {
            if (VisualEffectResource.onCompileResource == null)
            {
                if (!s_WarnedNoPackage)
                {
                    s_WarnedNoPackage = true;
                    Debug.LogWarning($"Unbound: the Visual Effect Graph package registered no compiler (com.unity.visualeffectgraph is not among the project's packages or its editor assembly did not load): {file.Path} and the project's other graphs have no compiled systems.");
                }
            }
            else
            {
                using (ScriptedImports.Scope())
                using (ObjectRegistry.AsAssets())
                {
                    try { resource.CompileResource(); }
                    catch (Exception e)
                    {
                        Debug.LogException(e);
                        resource.ClearRuntimeData();
                    }
                }
            }

            foreach (var previous in asset.m_Imported)
            {
                if (previous == null) continue;
                if (RemoveObject(file, previous, out long id)) removed?.Add(id);
                Object.DestroyImmediate(previous, true);
            }

            var sources = resource.shaderSources;
            var shaders = new Object[sources.Length];
            var imported = new List<Object>();
            using (ScriptedImports.Scope())
            using (ObjectRegistry.AsAssets())
            {
                var context = new AssetImportContext(file.Path);
                for (int i = 0; i < sources.Length; i++)
                {
                    try
                    {
                        if (sources[i].compute)
                        {
                            var generated = GeneratedShaders.Write(file.Path, sources[i].source ?? "", ".compute");
                            shaders[i] = ComputeShader.FromFile(generated, sources[i].name, File.ReadAllText(generated));
                        }
                        else
                        {
                            shaders[i] = ShaderUtil.CreateShaderAsset(context, sources[i].source ?? "", resource.compileInitialVariants);
                        }
                    }
                    catch (Exception e)
                    {
                        Debug.LogError($"Unbound: {file.Path}: the generated shader '{sources[i].name}' cannot be imported: {e.Message}");
                        continue;
                    }
                    shaders[i].IsPersistentAsset = true;
                    AddObject(file, sources[i].compute ? ComputeShaderClassId : ShaderClassId, shaders[i]);
                    imported.Add(shaders[i]);
                }

                var compiled = resource.m_Data;
                var data = new VisualEffectCompiledData
                {
                    Expressions = compiled.Expressions,
                    ExpressionsPerSpawnEventAttribute = compiled.ExpressionsPerSpawnEventAttribute,
                    Values = compiled.Values,
                    Exposed = compiled.Exposed,
                    Systems = compiled.Systems,
                    Events = compiled.Events,
                    GpuBuffers = compiled.GpuBuffers,
                    CpuBuffers = compiled.CpuBuffers,
                    CpuInitialWords = compiled.CpuInitialWords,
                    TemporaryBuffers = compiled.TemporaryBuffers,
                    ShadowCastingMode = compiled.ShadowCastingMode,
                    MotionVectorGenerationMode = compiled.MotionVectorGenerationMode,
                    InstancingDisabledReason = compiled.InstancingDisabledReason,
                    CompiledVersion = compiled.CompiledVersion,
                    Processors = new Object[compiled.Systems.Length][],
                    OutputRefusals = Unbound.Runtime.VFXOutput.SourceRefusals(compiled.Systems, Array.ConvertAll(sources, s => new Unbound.Runtime.Vfx.VFXShaderSourceDesc { compute = s.compute, name = s.name, source = s.source })),
                };
                var sourceIndices = new int[compiled.Systems.Length][];
                for (int s = 0; s < compiled.Systems.Length; s++)
                {
                    var tasks = compiled.Systems[s].tasks ?? Array.Empty<Unbound.Runtime.Vfx.VFXEditorTaskDesc>();
                    data.Processors[s] = new Object[tasks.Length];
                    sourceIndices[s] = new int[tasks.Length];
                    for (int t = 0; t < tasks.Length; t++)
                    {
                        int index = tasks[t].shaderSourceIndex;
                        sourceIndices[s][t] = index;
                        data.Processors[s][t] = index >= 0 ? (index < shaders.Length ? shaders[index] : null) : tasks[t].externalProcessor;
                    }
                }

                if (compiled.CompiledVersion >= MaterialsSinceVersion)
                {
                    bool instancingAllowed = resource.m_Settings.InstancingMode != VFXInstancingMode.Disabled;
                    var materials = new Dictionary<Shader, Material>();
                    for (int s = 0; s < compiled.Systems.Length; s++)
                    {
                        var tasks = compiled.Systems[s].tasks ?? Array.Empty<Unbound.Runtime.Vfx.VFXEditorTaskDesc>();
                        bool instanced = instancingAllowed && (compiled.Systems[s].flags & VFXSystemFlag.SystemUsesInstancedRendering) != 0;
                        for (int t = 0; t < tasks.Length; t++)
                        {
                            if (!(data.Processors[s][t] is Shader shader)) continue;
                            if (!materials.TryGetValue(shader, out var material))
                            {
                                material = new Material(shader) { m_Name = shader.m_Name, IsPersistentAsset = true };
                                if (tasks[t].usesMaterialVariant)
                                {
                                    // The shader's own state lives in a parent the variant inherits from.
                                    var parent = new Material(shader) { m_Name = shader.m_Name + "_Parent", IsPersistentAsset = true, enableInstancing = instanced };
                                    material.parent = parent;
                                    if (!s_WarnedVariantLock)
                                    {
                                        s_WarnedVariantLock = true;
                                        Debug.LogWarning($"Unbound: {file.Path}: the output '{shader.m_Name}' draws with a material variant; the Editor locks GPU instancing in the variant's parent, which Unbound does not do yet (a script changing the variant's enableInstancing takes effect here).");
                                    }
                                    AddObject(file, MaterialClassId, parent);
                                    imported.Add(parent);
                                }
                                else
                                {
                                    material.enableInstancing = instanced;
                                }
                                AddObject(file, MaterialClassId, material);
                                imported.Add(material);
                                try { resource.SetupMaterial(material, tasks[t].model); }
                                catch (Exception e) { Debug.LogException(e); }
                                materials[shader] = material;
                            }
                            data.Processors[s][t] = material;
                        }
                    }
                }

                data.Seal();
                asset.m_Settings = resource.m_Settings;
                asset.m_Data = data;
                asset.m_ShaderSourceIndices = sourceIndices;
                asset.m_Imported = imported.ToArray();
                // What an import makes is not dirty: the package sets its materials up through the
                // material API, which marks a material dirty (after a graph's write and re-import the
                // Editor's AssetDatabase.SaveAssets hands OnWillSaveAssets nothing: vfxwrites
                // compileInitialVariants save/will save).
                foreach (var o in imported)
                    if (o != null) EditorUtility.ClearDirty(o);
            }
        }

        /// <summary>The file id step between two objects of one class an import makes.</summary>
        const long ImportedIdStep = 2;

        /// <summary>Gives an object the import made its file id: its class id times
        /// <see cref="ScriptedImports.LegacyClassStride"/>, then every second id, in the order the
        /// import makes the objects of that class (7200000, 7200002, ... for compute shaders).</summary>
        static void AddObject(LoadedFile file, int classId, Object obj)
        {
            long id = classId * ScriptedImports.LegacyClassStride;
            while (file.Objects.ContainsKey(id)) id += ImportedIdStep;
            file.Objects[id] = obj;
        }

        const int MaterialClassId = 21, ShaderClassId = 48, ComputeShaderClassId = 72;

        static bool RemoveObject(LoadedFile file, Object obj, out long id)
        {
            id = 0;
            foreach (var pair in file.Objects)
                if (ReferenceEquals(pair.Value, obj))
                {
                    id = pair.Key;
                    return file.Objects.Remove(id);
                }
            return false;
        }

        /// <summary>The index of the shader source a task's processor in the asset was made from:
        /// that of the first task (systems, then tasks, in order) whose processor is the object,
        /// -1 when that task has an object of its own or no task has the object.</summary>
        internal static int ShaderIndex(VisualEffectResource resource, Object obj)
        {
            var asset = resource.asset;
            if (asset == null || obj == null) return -1;
            var processors = asset.m_Data.Processors;
            for (int s = 0; s < processors.Length; s++)
                for (int t = 0; t < processors[s].Length; t++)
                    if (ReferenceEquals(processors[s][t], obj)) return asset.m_ShaderSourceIndices[s][t];
            return -1;
        }

        /// <summary>Tells the postprocessors of the package that compiles graphs that the asset
        /// was imported (see the class summary).</summary>
        static void NotifyImported(string path)
        {
            var compile = VisualEffectResource.onCompileResource;
            if (compile == null) return;
            var assembly = compile.Method.DeclaringType?.Assembly;
            if (assembly != null) AssetPostprocessing.ImportedAssets(assembly, new[] { path });
        }
    }
}
