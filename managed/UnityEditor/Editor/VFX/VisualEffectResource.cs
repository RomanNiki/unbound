using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.VFX;
using Object = UnityEngine.Object;

namespace UnityEditor.VFX
{
    /// <summary>A subgraph asset: what a <c>.vfxoperator</c> or <c>.vfxblock</c> file imports to.</summary>
    [ClassId(994735392)]
    internal abstract partial class VisualEffectSubgraph : VisualEffectObject
    {
        protected VisualEffectSubgraph() { }
    }

    [ClassId(994735403)]
    internal partial class VisualEffectSubgraphOperator : VisualEffectSubgraph
    {
        public const string Extension = ".vfxoperator";

        public VisualEffectSubgraphOperator() { }
    }

    [ClassId(994735404)]
    internal partial class VisualEffectSubgraphBlock : VisualEffectSubgraph
    {
        public const string Extension = ".vfxblock";

        public VisualEffectSubgraphBlock() { }
    }

    /// <summary>
    /// The object of a graph file that owns the graph (the package's models) and the asset's
    /// settings. The package's compiler hands it the compiled graph
    /// (<see cref="SetRuntimeData"/>); the import copies that to the file's asset
    /// (<see cref="VisualEffectImports"/>). <see cref="WriteAsset"/> writes the file again from its
    /// objects; the settings' setters mark the resource dirty (tests/projects/vfxwrites).
    /// </summary>
    [ClassId(2058629511)]
    internal partial class VisualEffectResource : Object
    {
        public const string Extension = ".vfx";
        public const int CurrentVersion = 1;
        public const uint uncompiledVersion = 0U;
        public const uint defaultVersion = 1U;

        internal static Func<string, string[]> onAddResourceDependencies;
        internal static Action<VisualEffectResource> onCompileResource;
        internal static Action<VisualEffectResource, Material, Object> onSetupMaterial;

        ScriptableObject m_Graph;
        internal VisualEffectSettings m_Settings = VisualEffectSettings.Default;
        VFXShaderSourceDesc[] m_ShaderSources = Array.Empty<VFXShaderSourceDesc>();
        bool m_CompileInitialVariants;
        readonly List<string> m_SourceDependencies = new List<string>();
        readonly List<string> m_ImportDependencies = new List<string>();

        /// <summary>The graph as last compiled; <see cref="VisualEffectCompiledData.Empty"/>
        /// while there is none.</summary>
        internal VisualEffectCompiledData m_Data = VisualEffectCompiledData.Empty;

        /// <summary>The model each task of <see cref="m_Data"/> was compiled from, per system.</summary>
        internal Object[][] m_Models = Array.Empty<Object[]>();

        /// <summary>The asset object of this resource's file, set by the import.</summary>
        internal VisualEffectObject m_Object;

        /// <summary>Every object the file serializes besides the resource itself.</summary>
        internal Object[] m_Contents = Array.Empty<Object>();

        /// <summary>The asset GUID this resource was loaded from (kept after <see cref="DeleteAtPath"/>
        /// evicts it so <see cref="AssetDatabase.GetAssetPath(Object)"/> still reports the path).</summary>
        internal string m_AssetGuid;

        public VisualEffectResource() { }

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_Graph = resolver.Resolve(body.Ref("m_Graph"), typeof(ScriptableObject)) as ScriptableObject;
            var infos = body.Get("m_Infos");
            if (infos != null) m_Settings = VisualEffectSettings.Read(infos);
        }

        public ScriptableObject graph
        {
            get => m_Graph;
            set => m_Graph = value;
        }

        public VisualEffectObject visualEffectObject => m_Object;

        public VisualEffectAsset asset => m_Object as VisualEffectAsset;

        public VisualEffectSubgraph subgraph => m_Object as VisualEffectSubgraph;

        public bool isSubgraph => m_Object is VisualEffectSubgraph;

        public VFXRendererSettings rendererSettings
        {
            get => VfxDescConverters.ToEditor(in m_Settings.Renderer);
            set { m_Settings.Renderer = VfxDescConverters.ToRuntime(in value); EditorUtility.SetDirty(this); }
        }

        public VFXUpdateMode updateMode
        {
            get => m_Settings.UpdateMode;
            set { m_Settings.UpdateMode = value; EditorUtility.SetDirty(this); }
        }

        public float preWarmDeltaTime
        {
            get => m_Settings.PreWarmDeltaTime;
            set { m_Settings.PreWarmDeltaTime = value; EditorUtility.SetDirty(this); }
        }

        public uint preWarmStepCount
        {
            get => m_Settings.PreWarmStepCount;
            set { m_Settings.PreWarmStepCount = value; EditorUtility.SetDirty(this); }
        }

        public string initialEventName
        {
            get => m_Settings.InitialEventName;
            set { m_Settings.InitialEventName = value; EditorUtility.SetDirty(this); }
        }

        public VFXCullingFlags cullingFlags
        {
            get => m_Settings.CullingFlags;
            set { m_Settings.CullingFlags = value; EditorUtility.SetDirty(this); }
        }

        public VFXInstancingMode instancingMode
        {
            get => m_Settings.InstancingMode;
            set { m_Settings.InstancingMode = value; EditorUtility.SetDirty(this); }
        }

        public uint instancingCapacity
        {
            get => m_Settings.InstancingCapacity;
            set { m_Settings.InstancingCapacity = value; EditorUtility.SetDirty(this); }
        }

        public VFXShaderSourceDesc[] shaderSources
        {
            get => m_ShaderSources;
            set => m_ShaderSources = value ?? Array.Empty<VFXShaderSourceDesc>();
        }

        public bool compileInitialVariants
        {
            get => m_CompileInitialVariants;
            set => m_CompileInitialVariants = value;
        }

        public int GetShaderSourceCount() => m_ShaderSources.Length;

        public string GetShaderSourceName(int index) => m_ShaderSources[index].name;

        public string GetShaderSource(int index) => m_ShaderSources[index].source;

        public static VisualEffectResource GetResourceAtPath(string path) => VisualEffectImports.ResourceAtPath(path);

        /// <summary>The file's objects: the graph's and the resource itself (as the Unity 6000.0.71f1
        /// Editor lists them, tests/projects/vfxwrites import/contents).</summary>
        public Object[] GetContents()
        {
            var contents = new Object[m_Contents.Length + 1];
            Array.Copy(m_Contents, contents, m_Contents.Length);
            contents[m_Contents.Length] = this;
            return contents;
        }

        /// <summary>Writes the graph's file from its objects (<see cref="VisualEffectWrites"/>).</summary>
        public void WriteAsset()
        {
            // What Unbound cannot write yet is reported, and the file left as it is (the package
            // calls this from AssetDatabase.SaveAssets' OnWillSaveAssets, which must go on).
            try { VisualEffectWrites.Write(this); }
            catch (NotSupportedException e)
            {
                Debug.LogError($"Unbound: {AssetDatabase.GetAssetPath(this)} is not written: {e.Message}");
                VisualEffectWrites.RefusedInSave?.Add(this);
            }
        }

        /// <summary>Makes a set of objects the file's contents (the resource itself is not one of
        /// them here); <see cref="WriteAsset"/> writes them.</summary>
        public void SetContents(Object[] dependencies)
        {
            var contents = new List<Object>();
            if (dependencies != null)
                foreach (var o in dependencies)
                    if (o != null && !ReferenceEquals(o, this))
                    {
                        o.IsPersistentAsset = true;
                        contents.Add(o);
                    }
            m_Contents = contents.ToArray();
        }

        internal IReadOnlyList<string> SourceDependencies => m_SourceDependencies;

        public void ClearSourceDependencies() => m_SourceDependencies.Clear();

        public void AddSourceDependency(string dep) => m_SourceDependencies.Add(dep);

        public void ClearImportDependencies() => m_ImportDependencies.Clear();

        public void AddImportDependency(string dep) => m_ImportDependencies.Add(dep);

        internal static string[] AddResourceDependencies(string assetPath) =>
            onAddResourceDependencies?.Invoke(assetPath) ?? Array.Empty<string>();

        /// <summary>Asks the graph package to compile this resource's graph.</summary>
        internal void CompileResource() => onCompileResource?.Invoke(this);

        /// <summary>Asks the graph package to set up an output's material from its model.</summary>
        internal void SetupMaterial(Material material, Object model) => onSetupMaterial?.Invoke(this, material, model);

        public void ClearRuntimeData()
        {
            m_Data = VisualEffectCompiledData.Empty;
            m_Models = Array.Empty<Object[]>();
            m_ShaderSources = Array.Empty<VFXShaderSourceDesc>();
            m_RuntimeVersion = uncompiledVersion;
        }

        /// <summary>The runtime data version this resource's compiled graph is marked with: 0
        /// until <see cref="MarkRuntimeVersion"/> or a compile marks it current.</summary>
        internal uint m_RuntimeVersion;

        public void MarkRuntimeVersion() => m_RuntimeVersion = VisualEffectAsset.RuntimeDataVersion;

        /// <summary>A copy with the same graph and settings and no compiled graph.</summary>
        internal Object CloneObject() => new VisualEffectResource { m_Name = m_Name, m_Graph = m_Graph, m_Settings = m_Settings };

        /// <summary>
        /// Takes a compiled graph from the package's compiler. As the Editor, it first drops the
        /// previous one and refuses (ArgumentException, nothing kept) systems whose layers
        /// decrease and an expression sheet with an invalid expression; events naming a name
        /// twice are dropped with an ArgumentException, the rest of the graph kept.
        /// </summary>
        public void SetRuntimeData(VFXExpressionSheet sheet, VFXEditorSystemDesc[] systemDesc, VFXEventDesc[] eventDesc, VFXGPUBufferDesc[] gpuBufferDesc,
            VFXCPUBufferDesc[] cpuBufferDesc, VFXTemporaryGPUBufferDesc[] temporaryBufferDesc, VFXShaderSourceDesc[] shaderSourceDesc,
            ShadowCastingMode shadowCastingMode, MotionVectorGenerationMode motionVectorGenerationMode, VFXInstancingDisabledReason instancingDisabledReason,
            uint version = defaultVersion)
        {
            ClearRuntimeData();
            systemDesc ??= Array.Empty<VFXEditorSystemDesc>();
            var data = CompiledData(sheet, systemDesc, eventDesc, gpuBufferDesc, cpuBufferDesc, temporaryBufferDesc,
                shadowCastingMode, motionVectorGenerationMode, instancingDisabledReason, version);
            var models = new Object[systemDesc.Length][];
            for (int s = 0; s < systemDesc.Length; s++)
            {
                var tasks = systemDesc[s].tasks ?? Array.Empty<VFXEditorTaskDesc>();
                models[s] = new Object[tasks.Length];
                for (int t = 0; t < tasks.Length; t++) models[s][t] = tasks[t].model;
            }
            m_ShaderSources = shaderSourceDesc ?? Array.Empty<VFXShaderSourceDesc>();
            // The compiled graph's shadow casting and motion vectors become the renderer settings'
            // (without marking the resource dirty): a write after the import holds them
            // (tests/projects/vfxwrites block edit write/file after rendererSettings save).
            m_Settings.Renderer.shadowCastingMode = shadowCastingMode;
            m_Settings.Renderer.motionVectorGenerationMode = motionVectorGenerationMode;
            m_Models = models;
            m_Data = data;
            MarkRuntimeVersion();

            string repeated = null;
            for (int i = 0; i < data.Events.Length && repeated == null; i++)
                for (int j = i + 1; j < data.Events.Length; j++)
                    if (Shader.PropertyToID(data.Events[i].name) == Shader.PropertyToID(data.Events[j].name))
                    {
                        repeated = data.Events[i].name;
                        break;
                    }
            if (repeated != null)
            {
                data.Events = Array.Empty<Unbound.Runtime.Vfx.VFXEventDesc>();
                throw new ArgumentException($"Event named '{repeated}' is referenced twice");
            }
        }

        /// <summary>A compiled graph from the descriptions a compiler hands over (or a build
        /// serializes), checked as Unity checks them: systems whose layers do not decrease and
        /// expressions the engine can evaluate (an ArgumentException otherwise).</summary>
        internal static VisualEffectCompiledData CompiledData(VFXExpressionSheet sheet, VFXEditorSystemDesc[] systemDesc, VFXEventDesc[] eventDesc,
            VFXGPUBufferDesc[] gpuBufferDesc, VFXCPUBufferDesc[] cpuBufferDesc, VFXTemporaryGPUBufferDesc[] temporaryBufferDesc,
            ShadowCastingMode shadowCastingMode, MotionVectorGenerationMode motionVectorGenerationMode, VFXInstancingDisabledReason instancingDisabledReason,
            uint version) =>
            Unbound.Runtime.Vfx.VFXExpressionHelper.CompiledData(
                VfxDescConverters.ToRuntime(in sheet),
                VfxDescConverters.ToRuntime(systemDesc),
                VfxDescConverters.ToRuntime(eventDesc),
                VfxDescConverters.ToRuntime(gpuBufferDesc),
                VfxDescConverters.ToRuntime(cpuBufferDesc),
                VfxDescConverters.ToRuntime(temporaryBufferDesc),
                shadowCastingMode, motionVectorGenerationMode, instancingDisabledReason, version);

        /// <summary>The index of the compiled shader source an object of the asset was made
        /// from (a compute shader, an output's shader or its material), -1 for another object.</summary>
        public int GetShaderIndex(Object shader) => VisualEffectImports.ShaderIndex(this, shader);

        /// <summary>The material the import made for an output model, null without one.</summary>
        public Material FindMaterial(ScriptableObject model)
        {
            if (model == null) return null;
            for (int s = 0; s < m_Models.Length; s++)
                for (int t = 0; t < m_Models[s].Length; t++)
                    if (ReferenceEquals(m_Models[s][t], model) && asset != null && s < asset.m_Data.Processors.Length
                        && asset.m_Data.Processors[s][t] is Material material)
                        return material;
            return null;
        }

        static Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc[] SnapshotValueSheet(VFXExpressionValueContainerDesc[] values) =>
            VfxDescConverters.ToRuntimeValues(values, copyCurves: true);

        [Unbound.ImplementedIn(Compat.VfxResourceRestFamily)]
        public void SetValueSheet(VFXExpressionValueContainerDesc[] values)
        {
            if (!Compat.VfxResourceRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.VFX.VisualEffectResource.SetValueSheet");
                return;
            }
            if (values == null) throw new ArgumentNullException(nameof(values));
            var snapshot = SnapshotValueSheet(values);
            if (!ReferenceEquals(m_Data, VisualEffectCompiledData.Empty))
                m_Data.UpdateValues(snapshot);
            var targetAsset = asset;
            if (targetAsset != null && !ReferenceEquals(targetAsset.m_Data, VisualEffectCompiledData.Empty))
            {
                if (!ReferenceEquals(targetAsset.m_Data, m_Data))
                    targetAsset.m_Data.UpdateValues(snapshot);
                foreach (var o in ObjectRegistry.All(typeof(VisualEffect)))
                    if (o is VisualEffect effect && !effect.IsPersistentAsset && effect.visualEffectAsset == targetAsset)
                        effect.RefreshConstants();
            }
        }

        [Unbound.ImplementedIn(Compat.VfxResourceRestFamily)]
        [Unbound.EditorFaithful("Unbound already separates VisualEffectResource from its imported VisualEffectAsset (tests/projects/vfxresourcerest resource.validate)")]
        public void ValidateAsset()
        {
            if (!Compat.VfxResourceRestMeasured)
                Stubs.NotImplemented("UnityEditor.VFX.VisualEffectResource.ValidateAsset");
        }

        [Unbound.ImplementedIn(Compat.VfxResourceRestFamily)]
        public static void DeleteAtPath(string path)
        {
            if (!Compat.VfxResourceRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.VFX.VisualEffectResource.DeleteAtPath");
                return;
            }
            // Measured on Unity 6000.0.71f1 (tests/projects/vfxresourcerest resource.deleteAtPath.{existing,compiled}):
            // DeleteAtPath leaves the .vfx file on disk, preserves the imported VisualEffectAsset and its
            // compiled shaders/materials, and keeps existing managed references alive, while evicting the
            // cached VisualEffectResource so the next GetResourceAtPath reloads fresh from disk.
            if (string.IsNullOrEmpty(path) || !VisualEffectImports.IsGraphPath(path)) return;
            var guid = AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
            if (!string.IsNullOrEmpty(guid))
                VisualEffectImports.EvictResource(guid);
        }

        [Unbound.ImplementedIn(Compat.VfxResourceRestFamily)]
        public void SetAssetPath(string path)
        {
            if (!Compat.VfxResourceRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.VFX.VisualEffectResource.SetAssetPath");
                return;
            }
            var guid = string.IsNullOrEmpty(path) ? "" : AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
            if (string.IsNullOrEmpty(guid))
            {
                Debug.LogError($"Invalid path:{path}");
                return;
            }
            if (!AssetDatabaseRuntime.TryGetLocation(this, out var ownGuid, out _) || !string.Equals(ownGuid, guid, StringComparison.OrdinalIgnoreCase))
                Stubs.Ignored("UnityEditor.VFX.VisualEffectResource.SetAssetPath",
                    "rebinding a VisualEffectResource to another existing asset path is not implemented");
        }

        [Unbound.ImplementedIn(Compat.VfxResourceRestFamily)]
        public void ShowGeneratedShaderFile(int index, int line = 0)
        {
            if (!Compat.VfxResourceRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.VFX.VisualEffectResource.ShowGeneratedShaderFile");
                return;
            }
            if (index < 0 || index >= m_ShaderSources.Length)
            {
                Debug.LogError("Invalid shader source index");
                return;
            }
            Stubs.Ignored("UnityEditor.VFX.VisualEffectResource.ShowGeneratedShaderFile",
                "opening a generated shader file in an external code editor is not supported in Unbound");
        }
    }
}
