using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine.Rendering;

namespace UnityEngine
{
    /// <summary>What every renderer has: materials, sorting, visibility, bounds.</summary>
    [global::UnityEngine.@RequireComponent(typeof(global::UnityEngine.Transform))] public partial class Renderer : Component
    {
        internal bool m_Enabled = true;
        Material[] m_MaterialSlots = new Material[1]; // one empty slot when added by script (measured)
        int m_ProfilerMaterialSlots, m_ProfilerIndexedBlockSlots;
        // The indexed storage can be empty while retaining its earlier reservation.
        bool m_IndexedBlockStorageActive;

        bool MeasuresMaterialReservations => this is MeshRenderer && Compat.MeshRendererMaterialMemoryMeasured
            && !m_Destroyed && !IsPersistentAsset
            && m_GameObject is { m_Destroyed: false, IsPersistentAsset: false, m_IsPrefabAsset: false };
        internal int ProfilerMaterialSlots => m_ProfilerMaterialSlots;
        internal int ProfilerIndexedBlockSlots => m_ProfilerIndexedBlockSlots;

        internal Material[] m_Materials
        {
            get => m_MaterialSlots;
            set
            {
                var previous = m_MaterialSlots;
                m_MaterialSlots = value;
                if (!MeasuresMaterialReservations) return;
                m_ProfilerMaterialSlots = Math.Max(m_ProfilerMaterialSlots, value.Length);
                if (value.Length == 0) m_IndexedBlockStorageActive = false;
                if (m_IndexedBlockStorageActive)
                    m_ProfilerIndexedBlockSlots = Math.Max(m_ProfilerIndexedBlockSlots, value.Length);
                if (value.Length < (previous?.Length ?? 0) && m_MaterialBlocks != null)
                {
                    // CoreCLR permits removal while iterating a Dictionary.
                    foreach (var pair in m_MaterialBlocks)
                        if (pair.Key >= value.Length) m_MaterialBlocks.Remove(pair.Key);
                }
            }
        }
        /// <summary>Instances `material`/`materials` made for this renderer.</summary>
        internal readonly HashSet<Material> m_OwnedMaterials = new HashSet<Material>();
        internal int m_SortingLayerID;
        internal short m_SortingOrder;
        internal MaterialPropertyBlock m_PropertyBlock;
        /// <summary>The LOD group whose levels list the renderer (drawn only in its camera's level).</summary>
        internal LODGroup m_LODGroup;
        internal ShadowCastingMode m_CastShadows = ShadowCastingMode.On;
        internal bool m_ReceiveShadows = true;
        uint m_RenderingLayerMask = 1;
        bool m_IsVisible;
        /// <summary>The frame a camera's culling or a light's shadow casters last took it in.</summary>
        internal int m_RenderedFrame = -1;
        internal bool m_Registered;
        internal int m_StreamingRendererIndex = -1;
        internal int m_NativeRenderSlot = -1;
        internal bool m_NativeDynamicBounds;
        internal int m_DynamicListIndex = -1;
        internal int m_MeshListIndex = -1;
        internal int m_GpuDrivenListIndex = -1;
        internal bool m_LastNativeNothingToDraw;
        internal bool m_LastNativeTrustsBounds;

        internal virtual Mesh StreamingMesh => null;

        public Renderer() { }

        internal override void OnAttached()
        {
            base.OnAttached();
            if (MeasuresMaterialReservations && !ComponentFactory.IsDeserializing)
                m_ProfilerMaterialSlots = m_MaterialSlots.Length;
        }

        public bool enabled
        {
            get { MainThreadCheck.Check("get_enabled"); return m_Enabled; }
            set
            { MainThreadCheck.Check("set_enabled");
                if (m_Enabled == value) return;
                m_Enabled = value;
                EditorHooks.Current.MarkObjectDirty(this);
                if (m_GameObject != null && m_GameObject.activeInHierarchy)
                {
                    if (value) OnEngineEnable();
                    else OnEngineDisable();
                }
            }
        }

        internal bool m_MotionPending;
        internal bool m_InMotionDynamic;

        internal override void OnEngineEnable()
        {
            if (!m_Enabled || m_Registered) return;
            m_Registered = true;
            if (m_GameObject != null) m_GameObject.m_HasRenderWorldComponent = true;
            RenderRegistry.Renderers.Add(this);
            FrameBuilder.RegisterMotionRenderer(this);
            TextureStreamingManager.AddRenderer(this);
            ObjectDispatch.ComponentAdded(this);
            Dirty();
        }

        /// <summary>The object-to-world matrix of the last frame a player-loop camera drew motion
        /// vectors; until then the one of its first motion vector draw (it has not moved), kept
        /// through the rest of that frame (<see cref="m_FirstDrawnFrame"/>).</summary>
        internal Matrix4x4 m_PreviousModel;
        internal bool m_HasPreviousModel;
        /// <summary>The transform and version <see cref="m_PreviousModel"/> was recorded at when
        /// <see cref="HasDynamicMotionMatrix"/> is false, so static renderers skip copying every frame.</summary>
        internal int? m_PreviousModelVersion;
        internal Transform m_PreviousModelTransform;
        /// <summary>The frame <see cref="m_PreviousModel"/> was taken from the renderer's first
        /// motion vector draw in, -1 once a frame's end has kept it.</summary>
        internal int m_FirstDrawnFrame = -1;

        /// <summary>True when <see cref="MotionMatrix"/> can change independently of this
        /// renderer's own transform (e.g. bone-skinned meshes following a separate root bone).</summary>
        internal virtual bool HasDynamicMotionMatrix => false;

        /// <summary>The object matrix the renderer's object motion follows (what
        /// <see cref="m_PreviousModel"/> keeps).</summary>
        internal virtual Matrix4x4 MotionMatrix => transform.localToWorldMatrix;

        /// <summary>A visible renderer turned off (disabled, or its object deactivated) becomes
        /// invisible at once (measured: tests/projects/messages, OnBecameInvisible during the
        /// Update that turned it off).</summary>
        internal override void OnEngineDisable()
        {
            if (!m_Registered) return;
            m_Registered = false;
            RenderRegistry.Renderers.Remove(this);
            FrameBuilder.UnregisterMotionRenderer(this);
            TextureStreamingManager.RemoveRenderer(this);
            SetVisible(false);
            Dirty();
        }

        internal override void OnEngineDestroy()
        {
            m_IsVisible = false;
            OnEngineDisable();
            // Unity Scripting API (Renderer.material / Renderer.materials, 6000.0):
            // instanced materials are NOT destroyed when the renderer is destroyed; callers
            // own their lifetime (or Resources.UnloadUnusedAssets collects unreferenced ones),
            // so another renderer referencing them via sharedMaterials keeps a live material.
            m_OwnedMaterials.Clear();
            if (m_BlockMaterials != null)
                foreach (var b in m_BlockMaterials) if (b.Drawn) Destroy(b.Drawn);
            m_BlockMaterials = null;
            if (this is MeshRenderer && !RenderWorldNative.HasDrawTable) s_AnyStateVersion++;
        }

        internal static int s_AnyStateVersion;

        public bool isVisible { get { MainThreadCheck.Check("get_isVisible"); return m_IsVisible; } }

        /// <summary>Records a change of the renderer's state for the ObjectDispatchers tracking
        /// its type.</summary>
        internal void Dirty()
        {
            ObjectDispatch.Changed(this);
            if (m_NativeRenderSlot >= 0) RenderWorldNative.UpdateRendererMeta(this);
            else if (this is MeshRenderer) s_AnyStateVersion++;
        }

        bool m_AllowGPUDrivenRendering = true;
        /// <summary>Whether GPU-driven rendering may take the renderer (the render pipelines'
        /// DisallowGPUDrivenRendering turns it off); on by default, as the Editor's GPU Resident
        /// Drawer takes new renderers (tests/projects/residentdrawer).</summary>
        internal bool allowGPUDrivenRendering
        {
            get => m_AllowGPUDrivenRendering;
            set
            {
                if (m_AllowGPUDrivenRendering == value) return;
                m_AllowGPUDrivenRendering = value;
                Dirty();
            }
        }

        bool m_SmallMeshCulling = true;
        internal bool smallMeshCulling
        {
            get => m_SmallMeshCulling;
            set
            {
                if (m_SmallMeshCulling == value) return;
                m_SmallMeshCulling = value;
                Dirty();
            }
        }

        /// <summary>Whether GPU-driven rendering draws all of the renderer's materials
        /// (GPUDrivenProcessor): the ordinary cullings then leave it out of what they draw.</summary>
        internal bool m_GpuDriven;
        bool m_ForceRenderingOff;
        public bool forceRenderingOff
        {
            get { MainThreadCheck.Check("get_forceRenderingOff"); return m_ForceRenderingOff; }
            set { MainThreadCheck.Check("set_forceRenderingOff"); m_ForceRenderingOff = value; Dirty(); }
        }
        public ShadowCastingMode shadowCastingMode
        { get { MainThreadCheck.Check("get_shadowCastingMode"); return m_CastShadows; } set { MainThreadCheck.Check("set_shadowCastingMode"); m_CastShadows = value; Dirty(); } }
        public bool receiveShadows
        { get { MainThreadCheck.Check("get_receiveShadows"); return m_ReceiveShadows; } set { MainThreadCheck.Check("set_receiveShadows"); m_ReceiveShadows = value; Dirty(); EditorHooks.Current.MarkObjectDirty(this); } }
        bool m_StaticShadowCaster;
        public bool staticShadowCaster
        {
            get { MainThreadCheck.Check("GetIsStaticShadowCaster"); return m_StaticShadowCaster; }
            set { MainThreadCheck.Check("SetIsStaticShadowCaster"); m_StaticShadowCaster = value; Dirty(); }
        }
        internal MotionVectorGenerationMode m_MotionVectorGenerationMode = MotionVectorGenerationMode.Object;
        public MotionVectorGenerationMode motionVectorGenerationMode
        {
            get { MainThreadCheck.Check("get_motionVectorGenerationMode"); return m_MotionVectorGenerationMode; }
            set { MainThreadCheck.Check("set_motionVectorGenerationMode"); m_MotionVectorGenerationMode = value; Dirty(); }
        }
        LightProbeUsage m_LightProbeUsage = LightProbeUsage.BlendProbes;
        public LightProbeUsage lightProbeUsage
        {
            get { MainThreadCheck.Check("get_lightProbeUsage"); return m_LightProbeUsage; }
            set { MainThreadCheck.Check("set_lightProbeUsage"); m_LightProbeUsage = value; Dirty(); }
        }
        ReflectionProbeUsage m_ReflectionProbeUsage = ReflectionProbeUsage.BlendProbes;
        public ReflectionProbeUsage reflectionProbeUsage
        {
            get { MainThreadCheck.Check("get_reflectionProbeUsage"); return m_ReflectionProbeUsage; }
            set { MainThreadCheck.Check("set_reflectionProbeUsage"); m_ReflectionProbeUsage = value; Dirty(); }
        }
        public uint renderingLayerMask
        { get { MainThreadCheck.Check("get_renderingLayerMask"); return m_RenderingLayerMask; } set { MainThreadCheck.Check("set_renderingLayerMask"); m_RenderingLayerMask = value; Dirty(); } }
        int m_RendererPriority;
        public int rendererPriority
        {
            get { MainThreadCheck.Check("get_rendererPriority"); return m_RendererPriority; }
            set { MainThreadCheck.Check("set_rendererPriority"); m_RendererPriority = value; Dirty(); }
        }
        bool m_AllowOcclusionWhenDynamic = true;
        public bool allowOcclusionWhenDynamic
        {
            get { MainThreadCheck.Check("get_allowOcclusionWhenDynamic"); return m_AllowOcclusionWhenDynamic; }
            set { MainThreadCheck.Check("set_allowOcclusionWhenDynamic"); m_AllowOcclusionWhenDynamic = value; Dirty(); }
        }
        /// <summary>Whether StaticBatchingUtility combined the renderer.</summary>
        public bool isPartOfStaticBatch
        { get { MainThreadCheck.Check("get_isPartOfStaticBatch"); return m_StaticBatched; } }

        /// <summary>Static batching: the renderer's matrix at the time it was combined, relative to
        /// the batch root (which may still move it; null: the world), along with the combined mesh
        /// submesh slice and original local bounds for per-renderer culling.</summary>
        internal bool m_StaticBatched;
        internal bool m_StaticBatchChecked;
        internal Transform m_StaticBatchRoot;
        internal Matrix4x4 m_StaticBatchLocal;
        internal Mesh m_StaticBatchCombinedMesh;
        internal int m_StaticBatchFirstSubMesh;
        internal int m_StaticBatchSubMeshCount;
        internal int[] m_StaticBatchSubMeshes;
        internal Bounds m_StaticBatchLocalBounds;
        internal bool m_StaticBatchBakedLightmapST;

        /// <summary>The matrix the local bounds go into the world with.</summary>
        internal virtual Matrix4x4 BoundsMatrix => RenderMatrix;

        /// <summary>The renderer's object-to-world matrix: a statically batched one stays where it
        /// was combined, relative to its root (measured: tests/projects/builtinfx static_batching_*).</summary>
        internal Matrix4x4 RenderMatrix
        {
            get
            {
                if (!m_StaticBatched) return transform.localToWorldMatrix;
                return m_StaticBatchRoot != null ? m_StaticBatchRoot.localToWorldMatrix * m_StaticBatchLocal : m_StaticBatchLocal;
            }
        }

        /// <summary>Main-thread render matrix after transform jobs have already been synced for the pass.</summary>
        internal Matrix4x4 RenderMatrixFast
        {
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            get
            {
                if (!m_StaticBatched) return transform.LocalToWorldFast;
                return m_StaticBatchRoot != null ? m_StaticBatchRoot.LocalToWorldFast * m_StaticBatchLocal : m_StaticBatchLocal;
            }
        }

        /// <summary>Resolves the effective draw model matrix and local submesh count for
        /// <paramref name="mesh"/>, honoring static batching (<see cref="m_StaticBatchCombinedMesh"/>,
        /// <see cref="m_StaticBatchRoot"/>, and the renderer's own submesh slice).</summary>
        internal void ResolveStaticBatchDraw(Mesh mesh, out Matrix4x4 model, out int localSubCount, out bool usesCombined)
        {
            usesCombined = m_StaticBatched && ReferenceEquals(mesh, m_StaticBatchCombinedMesh);
            if (usesCombined)
            {
                model = m_StaticBatchRoot != null ? m_StaticBatchRoot.localToWorldMatrix : Matrix4x4.identity;
                localSubCount = m_StaticBatchSubMeshCount > 0
                    ? m_StaticBatchSubMeshCount
                    : Math.Max(1, mesh.m_SubMeshes.Count);
            }
            else
            {
                model = m_StaticBatched ? RenderMatrix : transform.localToWorldMatrix;
                localSubCount = Math.Max(1, mesh.m_SubMeshes.Count);
            }
        }

        /// <summary>Maps a renderer's local submesh/material index to the underlying
        /// <see cref="Mesh.m_SubMeshes"/> index.</summary>
        internal int ResolveSubmeshIndex(Mesh mesh, int localSubIndex, bool usesCombined)
        {
            int maxSub = mesh.m_SubMeshes.Count;
            if (maxSub <= 0) return 0;
            if (!usesCombined) return Math.Min(localSubIndex, maxSub - 1);
            int mapped = m_StaticBatchSubMeshes != null && localSubIndex < m_StaticBatchSubMeshes.Length
                ? m_StaticBatchSubMeshes[localSubIndex]
                : m_StaticBatchFirstSubMesh + localSubIndex;
            return Math.Clamp(mapped, 0, maxSub - 1);
        }

        /// <summary>Computes a tight contiguous vertex slice <c>[firstVertex, firstVertex + sliceCount)</c>
        /// for a submesh of a multi-submesh (e.g. statically batched combined) mesh so uploaders only
        /// transfer vertices referenced by that submesh and Rust-side bounds remain tight.</summary>
        internal static void ComputeSubmeshVertexSlice(
            Mesh mesh,
            int subMeshIndex,
            int totalVerts,
            int indexCount,
            out int firstVertex,
            out int sliceVertCount,
            out int indexOffset)
        {
            firstVertex = 0;
            sliceVertCount = totalVerts;
            indexOffset = 0;
            if (mesh == null || (uint)subMeshIndex >= (uint)mesh.m_SubMeshes.Count)
                return;
            var sub = mesh.m_SubMeshes[subMeshIndex];
            if (sub == null)
                return;
            int baseV = sub.BaseVertex;
            indexOffset = baseV;
            if (mesh.m_SubMeshes.Count <= 1 || sub.Indices == null || indexCount <= 0)
                return;
            int minV = int.MaxValue;
            int maxV = -1;
            var tris = sub.Indices;
            int n = Math.Min(indexCount, tris.Length);
            for (int i = 0; i < n; i++)
            {
                int vi = tris[i] + baseV;
                if ((uint)vi >= (uint)totalVerts) return;
                if (vi < minV) minV = vi;
                if (vi > maxV) maxV = vi;
            }
            if (minV > maxV) return;
            int span = maxV - minV + 1;
            if (span < totalVerts)
            {
                firstVertex = minV;
                sliceVertCount = span;
                indexOffset = baseV - minV;
            }
        }
        int m_LightmapIndex = -1;
        public int lightmapIndex
        {
            get { MainThreadCheck.Check("GetLightmapIndex"); return m_LightmapIndex; }
            set { MainThreadCheck.Check("SetLightmapIndex"); m_LightmapIndex = value; Dirty(); }
        }
        int m_RealtimeLightmapIndex = -1;
        public int realtimeLightmapIndex
        {
            get { MainThreadCheck.Check("GetLightmapIndex"); return m_RealtimeLightmapIndex; }
            set
            {
                MainThreadCheck.Check("SetLightmapIndex");
                // Another index is a script's own: no realtime GI data stands behind it.
                if (value != m_RealtimeLightmapIndex) m_RealtimeLightmapFromData = false;
                m_RealtimeLightmapIndex = value;
                Dirty();
            }
        }
        Vector4 m_LightmapScaleOffset = new Vector4(1, 1, 0, 0);
        public Vector4 lightmapScaleOffset
        {
            get { MainThreadCheck.Check("GetLightmapST"); return m_LightmapScaleOffset; }
            set { MainThreadCheck.Check("SetStaticLightmapST"); m_LightmapScaleOffset = value; Dirty(); }
        }
        Vector4 m_RealtimeLightmapScaleOffset = new Vector4(1, 1, 0, 0);
        /// <summary>The realtime lightmap atlas precomputed realtime GI updates for this renderer
        /// (<see cref="RealtimeGI"/>), null without one.</summary>
        internal Texture2D m_RealtimeLightmap;
        /// <summary>That atlas's directionality, once a directional scene's update made it.</summary>
        internal Texture2D m_RealtimeDirectionality;
        /// <summary>The realtime lightmap index the atlas is this renderer's at: under another
        /// index (a script's) the renderer draws without it.</summary>
        internal int m_RealtimeLightmapMadeFor = -1;
        /// <summary>Its realtime lightmap index came from its scene's lighting data, so a realtime
        /// lightmap stands behind it even while Unbound has none for it; cleared when the index
        /// changes.</summary>
        internal bool m_RealtimeLightmapFromData;
        public Vector4 realtimeLightmapScaleOffset
        {
            get { MainThreadCheck.Check("GetLightmapST"); return m_RealtimeLightmapScaleOffset; }
            set { MainThreadCheck.Check("SetLightmapST"); m_RealtimeLightmapScaleOffset = value; Dirty(); }
        }
        internal Transform m_ProbeAnchor;
        public Transform probeAnchor
        {
            get { MainThreadCheck.Check("get_probeAnchor"); return m_ProbeAnchor; }
            set { MainThreadCheck.Check("set_probeAnchor"); m_ProbeAnchor = value; Dirty(); }
        }
        /// <summary>The light probe cell the renderer was last in (where the next lookup starts).</summary>
        internal int m_ProbeCell = -1;
        /// <summary>The probes' occlusion blended at the renderer with its spherical harmonics, and
        /// the frame and position it was blended for (the built-in pipeline's shadow mask mixing
        /// reads it).</summary>
        internal Vector4 m_ProbeOcclusion = Vector4.one;
        internal int m_ProbeOcclusionFrame = -1;
        internal Vector3 m_ProbeOcclusionAt;
        internal BoxedVectors m_OcclusionBox;
        /// <summary>The probe constants its draws were last given, boxed (see <see cref="BoxedVectors"/>).</summary>
        internal BoxedVectors m_ProbeBoxes;
        /// <summary>The reflection probe vectors its draws were last given, boxed.</summary>
        internal BoxedVectors m_ReflectionBoxes;
        internal ReflectionProbe.RendererProbeCache m_ReflectionCache;
        internal BakedLighting.RendererLightmapCache m_LightmapCache;
        internal BakedLighting.RendererProbeLightingCache m_ProbeLightingCache;
        GameObject m_LightProbeProxyVolumeOverride;
        public GameObject lightProbeProxyVolumeOverride
        {
            get { MainThreadCheck.Check("get_lightProbeProxyVolumeOverride"); return m_LightProbeProxyVolumeOverride; }
            set { MainThreadCheck.Check("set_lightProbeProxyVolumeOverride"); m_LightProbeProxyVolumeOverride = value; Dirty(); }
        }
        public Matrix4x4 localToWorldMatrix
        { get { MainThreadCheck.Check("get_localToWorldMatrix"); return transform.localToWorldMatrix; } }
        public Matrix4x4 worldToLocalMatrix
        { get { MainThreadCheck.Check("get_worldToLocalMatrix"); return transform.worldToLocalMatrix; } }

        public int sortingLayerID
        {
            get { MainThreadCheck.Check("get_sortingLayerID"); return m_SortingLayerID; }
            set { MainThreadCheck.Check("set_sortingLayerID"); m_SortingLayerID = value; Dirty(); }
        }

        public string sortingLayerName
        {
            get { MainThreadCheck.Check("get_sortingLayerName"); return SortingLayer.IDToName(m_SortingLayerID); }
            set { MainThreadCheck.Check("set_sortingLayerName"); m_SortingLayerID = SortingLayer.NameToID(value); Dirty(); }
        }

        public int sortingOrder
        {
            get { MainThreadCheck.Check("get_sortingOrder"); return m_SortingOrder; }
            set { MainThreadCheck.Check("set_sortingOrder"); m_SortingOrder = (short)Mathf.Clamp(value, short.MinValue, short.MaxValue); Dirty(); }
        }

        internal int sortingGroupID { get; set; } = SortingGroup.InvalidIndex;
        internal int sortingGroupOrder { get; set; }

        // ------------------------------------------------------------------ materials

        public Material sharedMaterial
        {
            get { MainThreadCheck.Check("GetSharedMaterial"); return GetSharedMaterial(); }
            set
            { MainThreadCheck.Check("SetMaterial");
                MissingReferences.Clear(this, "m_Materials.Array.data[0]");
                if (m_Materials.Length == 0) m_Materials = new Material[1];
                m_Materials[0] = value;
                Dirty();
            }
        }

        internal virtual Material GetSharedMaterial() => m_Materials.Length > 0 ? m_Materials[0] : null;

        public Material[] sharedMaterials
        {
            get { MainThreadCheck.Check("GetSharedMaterialArray"); return (Material[])m_Materials.Clone(); }
            set { MainThreadCheck.Check("SetMaterialArray"); MissingReferences.ClearPrefix(this, "m_Materials."); m_Materials = value != null ? (Material[])value.Clone() : Array.Empty<Material>(); Dirty(); }
        }

        /// <summary>Whether the renderer's instanced material array is empty whatever its shared
        /// materials (a BillboardRenderer's in Unity 6000.0.71f1): its materials are none.</summary>
        internal virtual bool NoMaterialInstances => false;

        /// <summary>The first material, instantiated for this renderer on first access.</summary>
        public Material material
        {
            get
            { MainThreadCheck.Check("IsPersistent");
                if (m_Materials.Length == 0) m_Materials = new Material[1];
                var owned = Own(m_Materials[0]);
                if (!ReferenceEquals(owned, m_Materials[0])) Dirty();
                m_Materials[0] = owned;
                return m_Materials[0];
            }
            set { MainThreadCheck.Check("SetMaterial"); sharedMaterial = value; }
        }

        public Material[] materials
        {
            get
            { MainThreadCheck.Check("IsPersistent");
                if (NoMaterialInstances) return Array.Empty<Material>();
                for (int i = 0; i < m_Materials.Length; i++)
                {
                    var owned = Own(m_Materials[i]);
                    if (!ReferenceEquals(owned, m_Materials[i])) Dirty();
                    m_Materials[i] = owned;
                }
                return (Material[])m_Materials.Clone();
            }
            set { MainThreadCheck.Check("SetMaterialArray"); sharedMaterials = value; }
        }

        Material Own(Material shared)
        {
            if (shared == null)
            {
                var pipeline = GraphicsSettings.currentRenderPipeline;
                shared = pipeline != null ? pipeline.defaultMaterial : null;
                shared ??= BuiltinShaders.Resolve(BuiltinShaders.ExtraGuid, BuiltinShaders.DefaultMaterialFileId) as Material;
            }
            if (shared == null || m_OwnedMaterials.Contains(shared)) return shared;
            var instance = new Material(shared, measureProfilerAllocation: false) { name = shared.name + " (Instance)" };
            m_OwnedMaterials.Add(instance);
            return instance;
        }

        public void GetMaterials(List<Material> m)
        {
            m.Clear();
            m.AddRange(materials);
        }

        public void GetSharedMaterials(List<Material> m)
        {
            m.Clear();
            m.AddRange(m_Materials);
        }

        public void SetMaterials(List<Material> materials) => sharedMaterials = materials.ToArray();

        public void SetSharedMaterials(List<Material> materials) => sharedMaterials = materials.ToArray();

        public bool HasPropertyBlock()
        {
            if (m_PropertyBlock != null && !m_PropertyBlock.isEmpty) return true;
            if (m_MaterialBlocks != null) foreach (var b in m_MaterialBlocks.Values) if (b != null && !b.isEmpty) return true;
            return false;
        }

        /// <summary>Property blocks of single material slots: a slot with one draws with it instead
        /// of the renderer's block (measured: tests/projects/builtinrp property_blocks, the two do
        /// not combine).</summary>
        // A null entry is an explicitly assigned empty indexed block in the measured storage model.
        Dictionary<int, MaterialPropertyBlock> m_MaterialBlocks;

        /// <summary>The block material slot <paramref name="index"/> draws under (null: none).</summary>
        internal MaterialPropertyBlock BlockFor(int index) =>
            m_MaterialBlocks != null && m_MaterialBlocks.TryGetValue(index, out var own) && own != null ? own : m_PropertyBlock;

        internal bool HasNoPropertyBlocks => m_PropertyBlock == null && (m_MaterialBlocks == null || m_MaterialBlocks.Count == 0);

        /// <summary>The renderer's own copy of the block last set with <see cref="SetPropertyBlock(MaterialPropertyBlock)"/>
        /// (kept for the next set while none is set).</summary>
        internal MaterialPropertyBlock m_OwnBlock;

        /// <summary>Per material slot: the material drawn under the property block, and what it was
        /// made from (source and block, with the versions of their values).</summary>
        (Material Drawn, Material Source, int Version, MaterialPropertyBlock Block, int BlockVersion)[] m_BlockMaterials;

        /// <summary>The block a material this renderer draws with was made under (null: none).</summary>
        internal MaterialPropertyBlock BlockOfDrawn(Material drawn)
        {
            if (m_BlockMaterials != null)
                foreach (var b in m_BlockMaterials)
                    if (b.Drawn != null && ReferenceEquals(b.Drawn, drawn)) return b.Block;
            return null;
        }

        /// <summary>The material slot <paramref name="index"/> draws with: the material itself, or,
        /// under a property block, a copy with the block's values (Unity applies them per draw).
        /// The copy is kept while the material and the block hold the same values, and made again
        /// in place when either changes, also when a block is edited where it is kept (a terrain's
        /// splat block, a tree's).</summary>
        internal virtual Material DrawnMaterial(int index, Material source)
        {
            if (source != null) source.ValidateDeferredEditorForDraw();
            var block = BlockFor(index);
            if (block == null || block.isEmpty || source == null) return source;
            if (m_BlockMaterials == null || m_BlockMaterials.Length <= index)
                Array.Resize(ref m_BlockMaterials, Math.Max(index + 1, m_Materials.Length));
            var cached = m_BlockMaterials[index];
            var drawn = cached.Drawn;
            if (drawn != null && ReferenceEquals(cached.Source, source) && cached.Version == source.m_Version
                && ReferenceEquals(cached.Block, block) && cached.BlockVersion == block.m_Version)
                return drawn;
            if (drawn != null)
                drawn.ResetToCopyOf(source);
            else
                using (ObjectRegistry.AsAssets())
                    drawn = new Material(source, measureProfilerAllocation: false) { hideFlags = HideFlags.HideAndDontSave, parent = null };
            foreach (var p in block.m_Values)
            {
                switch (p.Value)
                {
                    case float f: drawn.SetFloat(p.Key, f); drawn.m_RawBindings.Add(p.Key); break;
                    case int i: drawn.SetInteger(p.Key, i); break;
                    case Vector4 v: drawn.SetVector(p.Key, v); drawn.m_RawBindings.Add(p.Key); break;
                    case Color c: drawn.SetVector(p.Key, c); drawn.m_RawBindings.Add(p.Key); break;
                    case Matrix4x4 m: drawn.SetMatrix(p.Key, m); break;
                    case Texture t: drawn.SetTexture(p.Key, t); break;
                    case TextureElement e: drawn.SetTexture(p.Key, e.Texture, e.Element); break;
                    case ComputeBuffer c: drawn.SetBuffer(p.Key, c); break;
                    case GraphicsBuffer g: drawn.SetBuffer(p.Key, g); break;
                    case float[] fs: drawn.SetFloatArray(p.Key, fs); break;
                    case Vector4[] vs: drawn.SetVectorArray(p.Key, vs); break;
                    case Matrix4x4[] ms: drawn.SetMatrixArray(p.Key, ms); break;
                }
            }
            drawn.TrackProfilerBlockSource(source);
            m_BlockMaterials[index] = (drawn, source, source.m_Version, block, block.m_Version);
            return drawn;
        }

        /// <summary>Copies the block's values: later edits of <paramref name="properties"/> draw only
        /// once it is set again (documented in the 6000.0 MaterialPropertyBlock page; measured:
        /// tests/projects/propertyblocks).</summary>
        public void SetPropertyBlock(MaterialPropertyBlock properties)
        {
            if (properties == null)
                m_PropertyBlock = null;
            else
            {
                (m_OwnBlock ??= new MaterialPropertyBlock()).Assign(properties);
                m_PropertyBlock = m_OwnBlock;
                GfxStream.InvalidateDrawPropertyReuse();
            }
            Dirty();
        }

        public void SetPropertyBlock(MaterialPropertyBlock properties, int materialIndex)
        {
            bool measured = MeasuresMaterialReservations;
            if (measured)
            {
                int materialCount = m_MaterialSlots.Length;
                if ((uint)materialIndex >= (uint)materialCount)
                {
                    Log.Engine(LogType.Error, FormattableString.Invariant($"MaterialPropertyBlock index {materialIndex} is out of range"),
                        this, respectStackTraceSetting: true);
                    return;
                }
                if (properties != null)
                {
                    m_IndexedBlockStorageActive = true;
                    m_ProfilerIndexedBlockSlots = Math.Max(m_ProfilerIndexedBlockSlots, materialCount);
                }
            }
            if (properties == null || (!measured && properties.isEmpty))
            {
                m_MaterialBlocks?.Remove(materialIndex);
                if (measured && (m_MaterialBlocks?.Count ?? 0) == 0) m_IndexedBlockStorageActive = false;
            }
            else if (properties.isEmpty)
                (m_MaterialBlocks ??= new Dictionary<int, MaterialPropertyBlock>())[materialIndex] = null;
            else if (m_MaterialBlocks != null && m_MaterialBlocks.TryGetValue(materialIndex, out var own) && own != null)
            {
                own.Assign(properties);
                GfxStream.InvalidateDrawPropertyReuse();
            }
            else
                (m_MaterialBlocks ??= new Dictionary<int, MaterialPropertyBlock>())[materialIndex] = properties.Copy();
            Dirty();
        }

        public void GetPropertyBlock(MaterialPropertyBlock properties)
        {
            properties.Clear();
            if (m_PropertyBlock != null) properties.CopyFrom(m_PropertyBlock);
        }

        public void GetPropertyBlock(MaterialPropertyBlock properties, int materialIndex)
        {
            properties.Clear();
            if (m_MaterialBlocks != null && m_MaterialBlocks.TryGetValue(materialIndex, out var own) && own != null) properties.CopyFrom(own);
        }

        public void GetClosestReflectionProbes(List<Rendering.ReflectionProbeBlendInfo> result) => ReflectionProbe.Closest(this, result);

        public void ResetBounds()
        {
            m_BoundsOverride = null;
            m_HasNativeWorldBounds = false;
            if (m_NativeRenderSlot >= 0) RenderWorldNative.UpdateRendererMeta(this);
        }
        public void ResetLocalBounds() => ResetLocalBoundsCore();
        internal virtual void ResetLocalBoundsCore()
        {
            m_LocalBoundsOverride = null;
            if (m_NativeRenderSlot >= 0)
            {
                if (RenderWorldNative.UsesStaticBakedWorldBounds(this))
                {
                    var wb = BoundsFast;
                    RenderWorldNative.UpdateRendererWorldBounds(this, in wb);
                }
                else if (!m_NativeDynamicBounds)
                {
                    var lb = GetLocalBounds();
                    RenderWorldNative.UpdateRendererLocalBounds(this, in lb);
                }
                else
                {
                    RenderWorldNative.InvalidateDynamicSync();
                }
            }
        }

        // Set through bounds / localBounds: used (for culling too) until reset, as in Unity.
        Bounds? m_BoundsOverride;
        Bounds? m_LocalBoundsOverride;
        internal bool HasWorldBoundsOverride => m_BoundsOverride.HasValue;
        internal Bounds WorldBoundsOverrideValue => m_BoundsOverride.GetValueOrDefault();

        // ------------------------------------------------------------------ bounds

        public Bounds bounds
        {
            get
            { MainThreadCheck.Check("get_bounds");
                if (m_BoundsOverride is { } overridden)
                    return overridden;
                return GetWorldBounds();
            }
            set
            {
                MainThreadCheck.Check("set_bounds");
                m_BoundsOverride = value;
                if (m_NativeRenderSlot >= 0)
                {
                    RenderWorldNative.UpdateRendererWorldBounds(this, in value);
                    RenderWorldNative.UpdateRendererMeta(this);
                }
            }
        }

        public Bounds localBounds
        {
            get { MainThreadCheck.Check("get_localBounds"); return m_LocalBoundsOverride ?? GetLocalBounds(); }
            set { MainThreadCheck.Check("set_localBounds"); SetLocalBounds(value); }
        }

        internal virtual void SetLocalBounds(Bounds value)
        {
            m_LocalBoundsOverride = value;
            if (m_NativeRenderSlot >= 0)
            {
                if (RenderWorldNative.UsesStaticBakedWorldBounds(this))
                {
                    var wb = BoundsFast;
                    RenderWorldNative.UpdateRendererWorldBounds(this, in wb);
                }
                else if (!m_NativeDynamicBounds)
                {
                    RenderWorldNative.UpdateRendererLocalBounds(this, in value);
                }
                else
                {
                    RenderWorldNative.InvalidateDynamicSync();
                }
            }
        }

        /// <summary>The local bounds set through bounds / localBounds, if any.</summary>
        internal Bounds? LocalBoundsOverride => m_LocalBoundsOverride;

        internal bool HasCustomBounds => m_BoundsOverride.HasValue || m_LocalBoundsOverride.HasValue;

        internal Bounds BoundsFast => m_BoundsOverride ?? GetWorldBounds();

        internal virtual Bounds GetWorldBounds()
        {
            var local = m_LocalBoundsOverride ?? GetLocalBounds();
            if (m_StaticBatched)
            {
                var root = m_StaticBatchRoot ? m_StaticBatchRoot : null;
                int rootVersion = root != null ? root.SyncedVersion : 0;
                if (!m_WorldBoundsStaticBatched || m_WorldBoundsVersion != rootVersion || !ReferenceEquals(m_WorldBoundsTransform, root)
                    || !(FloatBits.Same(m_WorldBoundsLocal.center, local.center) && FloatBits.Same(m_WorldBoundsLocal.extents, local.extents)))
                {
                    m_WorldBounds = TransformBoundsToWorld(local, BoundsMatrix);
                    m_WorldBoundsLocal = local;
                    m_WorldBoundsVersion = rootVersion;
                    m_WorldBoundsTransform = root;
                    m_WorldBoundsStaticBatched = true;
                }
                return m_WorldBounds;
            }
            // Cameras ask every frame: the box is made again only when the local bounds or the
            // transform (or a parent) changed.
            var transform = m_GameObject.m_Transform;
            int version = transform.SyncedVersion;
            if (m_WorldBoundsStaticBatched || m_WorldBoundsVersion != version || !ReferenceEquals(m_WorldBoundsTransform, transform)
                || !(FloatBits.Same(m_WorldBoundsLocal.center, local.center) && FloatBits.Same(m_WorldBoundsLocal.extents, local.extents)))
            {
                m_WorldBounds = TransformBoundsToWorld(local, BoundsMatrix);
                m_WorldBoundsLocal = local;
                m_WorldBoundsVersion = version;
                m_WorldBoundsTransform = transform;
                m_WorldBoundsStaticBatched = false;
            }
            return m_WorldBounds;
        }

        Bounds m_WorldBounds, m_WorldBoundsLocal;
        /// <summary>The transform's version <see cref="m_WorldBounds"/> were made at; none yet.</summary>
        int? m_WorldBoundsVersion;
        /// <summary>The transform those were made with (a RectTransform can replace it).</summary>
        Transform m_WorldBoundsTransform;
        bool m_WorldBoundsStaticBatched;
        internal Vector3 m_LastNativeWorldCenter, m_LastNativeWorldExtents;
        internal bool m_HasNativeWorldBounds;

        internal static Bounds TransformBounds(Bounds local, Matrix4x4 matrix) =>
            TransformBounds(local, matrix, forwardProducts: false);

        // Renderer world bounds and the Editor Transform binding use the forward products.
        internal static Bounds TransformBoundsToWorld(Bounds local, Matrix4x4 matrix) =>
            TransformBounds(local, matrix, forwardProducts: true);

        static Bounds TransformBounds(Bounds local, Matrix4x4 matrix, bool forwardProducts)
        {
            var c = matrix.MultiplyPoint3x4(local.center);
            var e = local.extents;
            bool measured = Compat.BoundsTransformMeasured;
            if (measured && forwardProducts)
            {
                // A scaled basis vector contributes one product per row. Multiplying a
                // sparse vector would also multiply unrelated infinite coefficients by zero.
                var transformedExtents = new Vector3(
                    Mathf.Abs(matrix.m00 * e.x) + Mathf.Abs(matrix.m01 * e.y) + Mathf.Abs(matrix.m02 * e.z),
                    Mathf.Abs(matrix.m10 * e.x) + Mathf.Abs(matrix.m11 * e.y) + Mathf.Abs(matrix.m12 * e.z),
                    Mathf.Abs(matrix.m20 * e.x) + Mathf.Abs(matrix.m21 * e.y) + Mathf.Abs(matrix.m22 * e.z));
                return new Bounds { center = c, extents = transformedExtents };
            }

            var x = matrix.MultiplyVector(new Vector3(e.x, 0, 0));
            var y = matrix.MultiplyVector(new Vector3(0, e.y, 0));
            var z = matrix.MultiplyVector(new Vector3(0, 0, e.z));
            var extents = new Vector3(
                Mathf.Abs(x.x) + Mathf.Abs(y.x) + Mathf.Abs(z.x),
                Mathf.Abs(x.y) + Mathf.Abs(y.y) + Mathf.Abs(z.y),
                Mathf.Abs(x.z) + Mathf.Abs(y.z) + Mathf.Abs(z.z));
            return measured ? new Bounds { center = c, extents = extents } : new Bounds(c, extents * 2f);
        }

        internal virtual void PrepareCullingBounds() { }

        /// <summary>The renderer has nothing to draw this frame: cameras neither draw it nor see
        /// it (no visibility, no OnWillRenderObject).</summary>
        internal virtual bool NothingToDraw => false;

        /// <summary>The world bounds cameras cull this renderer by (after
        /// <see cref="PrepareCullingBounds"/>): its bounds, unless the renderer keeps others.</summary>
        internal virtual Bounds CullingBounds => BoundsFast;

        internal virtual Bounds GetLocalBounds() => new Bounds(Vector3.zero, Vector3.zero);

        // ------------------------------------------------------------------ rendering

        /// <summary>Adds this renderer's draws for a camera. Overridden by each renderer kind.</summary>
        internal virtual void CollectDraws(FrameBuilder.CameraContext camera, List<FrameBuilder.DrawItem> into) { }

        /// <summary>The current mesh and its matrix, also used by command buffer draws.</summary>
        /// <summary>A renderer reflection already baked into its submitted geometry.</summary>
        internal virtual bool DrawFlipWinding(in Matrix4x4 model) => false;

        internal virtual Mesh DrawGeometry(out Matrix4x4 model)
        {
            model = RenderMatrix;
            return null;
        }

        /// <summary>Maps a renderer-local submesh index to the submesh index in the mesh returned
        /// by <see cref="DrawGeometry"/> (differs from identity for static-batched meshes).</summary>
        internal virtual int MapDrawSubmesh(int submeshIndex) => submeshIndex;

        /// <summary>How the renderer's draws interact with sprite masks (renderers that have a
        /// maskInteraction).</summary>
        internal virtual SpriteMaskInteraction MaskInteraction => SpriteMaskInteraction.None;

        /// <summary>The lists of the passes below in progress, kept for the next ones (a script
        /// may render a camera from OnWillRenderObject: each pass has its own).</summary>
        static readonly Stack<List<Renderer>> s_WillRenderLists = new Stack<List<Renderer>>();

        /// <summary>Live MonoBehaviours whose type declares OnWillRenderObject; when 0,
        /// <see cref="SendWillRenderObject"/> returns in O(1) without scanning scene renderers.</summary>
        internal static int s_WillRenderScriptCount;

        /// <summary>OnWillRenderObject to the enabled scripts on the objects of the renderers a camera
        /// sees (its culling mask lets them through and their bounds touch its frustum), before any
        /// of them is drawn (Unity sends it from the camera's culling, once per camera). Scripts may
        /// change the scene meanwhile.</summary>
        internal static void SendWillRenderObject(Matrix4x4 viewProjection, int cullingMask)
        {
            if (s_WillRenderScriptCount <= 0)
            {
                // No script takes the message: only the bounds the pass gives every renderer it
                // reaches (a particle system's first bounds come from a render,
                // tests/projects/particlerender), without looking for scripts.
                if (RenderRegistry.Renderers.EnsureNativeSynced())
                {
                    RenderWorldNative.PrepareDynamicRenderersForWillRender(cullingMask);
                    return;
                }
                foreach (var renderer in RenderRegistry.Renderers)
                    if (Reaches(renderer, cullingMask)) renderer.PrepareCullingBounds();
                return;
            }
            // Nothing changes the registry before the first script gets the message: walk it as it
            // is, and copy the rest from that renderer on, since scripts may change the scene.
            var list = s_WillRenderLists.Count > 0 ? s_WillRenderLists.Pop() : new List<Renderer>();
            try
            {
                foreach (var renderer in RenderRegistry.Renderers)
                    if (list.Count > 0 || WillRender(renderer, viewProjection, cullingMask)) list.Add(renderer);
                for (int r = 0; r < list.Count; r++)
                {
                    var renderer = list[r];
                    if (r > 0 && !WillRender(renderer, viewProjection, cullingMask)) continue;
                    var components = renderer.m_GameObject.m_Components;
                    for (int i = 0; i < components.Count; i++)
                    {
                        if (!(components[i] is MonoBehaviour script) || !script.IsActiveAndEnabledNoThrow) continue;
                        var call = ScriptMessages.For(script.GetType()).OnWillRenderObject;
                        if (call == null) continue;
                        try { call(script); }
                        catch (Exception e) { Debug.LogException(e, script); }
                    }
                }
            }
            finally
            {
                list.Clear();
                s_WillRenderLists.Push(list);
            }
        }

        /// <summary>Whether a camera with this mask sends the renderer's object OnWillRenderObject:
        /// the renderer draws on a layer the camera sees, has an enabled script with the message
        /// and bounds that touch the frustum (the bounds and frustum are left alone for objects
        /// without such a script).</summary>
        static bool WillRender(Renderer renderer, Matrix4x4 viewProjection, int cullingMask)
        {
            if (!Reaches(renderer, cullingMask)) return false;
            renderer.PrepareCullingBounds();
            return HasWillRenderScript(renderer.m_GameObject) && FrameBuilder.InFrustum(viewProjection, renderer.CullingBounds);
        }

        /// <summary>Whether the pass looks at a renderer: enabled, drawing, on a layer the camera
        /// sees, its object active.</summary>
        static bool Reaches(Renderer renderer, int cullingMask)
        {
            if (!renderer || renderer.forceRenderingOff || !renderer.m_Enabled) return false;
            var go = renderer.m_GameObject;
            return (cullingMask & (1 << go.m_Layer)) != 0 && go.activeInHierarchy && !renderer.NothingToDraw;
        }

        static bool HasWillRenderScript(GameObject go)
        {
            var components = go.m_Components;
            for (int i = 0; i < components.Count; i++)
                if (components[i] is MonoBehaviour script && script.IsActiveAndEnabledNoThrow
                    && ScriptMessages.For(script.GetType()).OnWillRenderObject != null)
                    return true;
            return false;
        }

        internal void SetVisible(bool visible)
        {
            if (m_IsVisible == visible) return;
            m_IsVisible = visible;
            if (m_NativeRenderSlot >= 0) RenderWorldNative.UpdateRendererVisibility(this);
            Messaging.SendFast(m_GameObject, visible ? "OnBecameVisible" : "OnBecameInvisible");
            if (visible) Animator.RendererBecameVisible(m_GameObject);
        }

        /// <summary>Applies a visibility transition already recorded in native <c>RenderWorld</c>,
        /// validating liveness before delivering managed callbacks.</summary>
        internal bool DeliverVisibleFromNative(int frameCount)
        {
            if (m_Destroyed) return false;
            m_RenderedFrame = frameCount;
            if (m_IsVisible) return false;
            m_IsVisible = true;
            Messaging.SendFast(m_GameObject, "OnBecameVisible");
            Animator.RendererBecameVisible(m_GameObject);
            return true;
        }

        internal void DeliverInvisibleFromNative()
        {
            if (m_Destroyed || !m_IsVisible) return;
            m_IsVisible = false;
            Messaging.SendFast(m_GameObject, "OnBecameInvisible");
        }

        /// <summary>A camera's culling (or a light's shadow casters) took it this frame: it becomes
        /// visible at once, OnBecameVisible inside the culling (measured: tests/projects/messages).
        /// Returns whether it became visible now (OnBecameVisible was sent, and its scripts ran).</summary>
        internal bool MarkRendered()
        {
            m_RenderedFrame = Time.frameCount;
            if (m_IsVisible)
            {
                if (m_NativeRenderSlot >= 0) RenderWorldNative.UpdateRendererVisibility(this);
                return false;
            }
            SetVisible(true);
            return true;
        }

        static readonly List<Renderer> s_NotifyScratch = new List<Renderer>();

        /// <summary>EarlyUpdate.RendererNotifyInvisible: the visible renderers no camera or light
        /// took in the last frame become invisible (measured: tests/projects/messages,
        /// OnBecameInvisible early in the frame after the first one that did not draw them).</summary>
        internal static void NotifyInvisible()
        {
            int last = Time.frameCount - 1;
            if (RenderRegistry.Renderers.EnsureNativeSynced())
            {
                int count = RenderWorldNative.CollectInvisible(last, out var slots);
                if (count <= 0) return;
                s_NotifyScratch.Clear();
                for (int i = 0; i < count; i++)
                {
                    var renderer = RenderRegistry.Renderers.SlotAt((int)slots[i]);
                    if (renderer && renderer.m_IsVisible) s_NotifyScratch.Add(renderer);
                }
                for (int i = 0; i < s_NotifyScratch.Count; i++)
                    s_NotifyScratch[i].DeliverInvisibleFromNative();
                s_NotifyScratch.Clear();
                return;
            }
            s_NotifyScratch.Clear();
            foreach (var renderer in RenderRegistry.Renderers)
                if (renderer && renderer.m_IsVisible && renderer.m_RenderedFrame != last) s_NotifyScratch.Add(renderer);
            foreach (var renderer in s_NotifyScratch) renderer.SetVisible(false);
            s_NotifyScratch.Clear();
        }

        internal void ReadRendererData(YNode body, IReferenceResolver resolver)
        {
            m_Enabled = body.Bool("m_Enabled", true);
            var materialSeq = body.Get("m_Materials")?.Seq();
            MissingReferences.ClearPrefix(this, "m_Materials.");
            if (materialSeq != null)
            {
                var list = new List<Material>();
                int index = 0;
                foreach (var item in materialSeq)
                {
                    var r = item.AsRef();
                    var resolved = r.IsNull ? null : resolver.Resolve(r, typeof(Material)) as Material;
                    MissingReferences.RecordOrClear(this, "m_Materials.Array.data[" + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + "]", r, resolved);
                    list.Add(resolved);
                    index++;
                }
                m_Materials = list.ToArray();
            }
            else
            {
                m_Materials = Array.Empty<Material>();
            }
            m_SortingLayerID = body.Int("m_SortingLayerID");
            m_SortingOrder = (short)body.Int("m_SortingOrder");
            m_CastShadows = (ShadowCastingMode)body.Int("m_CastShadows", (int)m_CastShadows);
            m_ReceiveShadows = body.Bool("m_ReceiveShadows", m_ReceiveShadows);
            m_AllowOcclusionWhenDynamic = body.Bool("m_DynamicOccludee", m_AllowOcclusionWhenDynamic);
            m_StaticShadowCaster = body.Bool("m_StaticShadowCaster", m_StaticShadowCaster);
            m_SmallMeshCulling = body.Bool("m_SmallMeshCulling", m_SmallMeshCulling);
            m_RenderingLayerMask = (uint)body.Long("m_RenderingLayerMask", 1);
            m_RendererPriority = body.Int("m_RendererPriority", m_RendererPriority);
            lightProbeUsage = (LightProbeUsage)body.Int("m_LightProbeUsage", (int)lightProbeUsage);
            reflectionProbeUsage = (ReflectionProbeUsage)body.Int("m_ReflectionProbeUsage", (int)reflectionProbeUsage);
            motionVectorGenerationMode = (MotionVectorGenerationMode)body.Int("m_MotionVectors", (int)motionVectorGenerationMode);
            rayTracingMode = (UnityEngine.Experimental.Rendering.RayTracingMode)body.Int("m_RayTracingMode", (int)rayTracingMode);
            rayTracingAccelerationStructureBuildFlags = (RayTracingAccelerationStructureBuildFlags)body.Int(
                "m_RayTracingAccelStructBuildFlags", (int)rayTracingAccelerationStructureBuildFlags);
            rayTracingAccelerationStructureBuildFlagsOverride = body.Bool("m_RayTracingAccelStructBuildFlagsOverride");
            var anchor = body.Ref("m_ProbeAnchor");
            if (!anchor.IsNull) probeAnchor = resolver.Resolve(anchor, typeof(Transform)) as Transform;
            var lppv = body.Ref("m_LightProbeVolumeOverride");
            if (!lppv.IsNull) lightProbeProxyVolumeOverride = resolver.Resolve(lppv, typeof(GameObject)) as GameObject;
            // Inline baked/realtime lightmap bindings present in built scenes (AssetBundle scenes).
            if (body.Get("m_LightmapIndex") != null)
            {
                int idx = body.Int("m_LightmapIndex", 0xFFFF);
                m_LightmapIndex = idx < 0xFFFE ? idx : idx == 0xFFFE ? idx : -1;
            }
            if (body.Get("m_LightmapTilingOffset") != null)
                m_LightmapScaleOffset = body.Vector4("m_LightmapTilingOffset");
            if (body.Get("m_LightmapIndexDynamic") != null)
            {
                int dyn = body.Int("m_LightmapIndexDynamic", 0xFFFF);
                m_RealtimeLightmapIndex = dyn >= 0xFFFE ? -1 : dyn;
                m_RealtimeLightmapFromData = BakedLighting.IsLightmapIndex(m_RealtimeLightmapIndex);
            }
            if (body.Get("m_LightmapTilingOffsetDynamic") != null)
                m_RealtimeLightmapScaleOffset = body.Vector4("m_LightmapTilingOffsetDynamic");
        }

        internal void WriteRendererData(UnityYamlWriter.Writer w, bool includeEnabled = true)
        {
            if (includeEnabled) w.Bool("m_Enabled", m_Enabled);
            w.Int("m_CastShadows", (int)m_CastShadows);
            w.Bool("m_ReceiveShadows", m_ReceiveShadows);
            w.Int("m_MotionVectors", (int)motionVectorGenerationMode);
            w.Int("m_LightProbeUsage", (int)lightProbeUsage);
            w.Int("m_ReflectionProbeUsage", (int)reflectionProbeUsage);
            w.Int("m_RayTracingMode", (int)rayTracingMode);
            w.Bool("m_RayTracingAccelStructBuildFlagsOverride", rayTracingAccelerationStructureBuildFlagsOverride);
            w.Int("m_RayTracingAccelStructBuildFlags", (int)rayTracingAccelerationStructureBuildFlags);
            w.Int("m_RenderingLayerMask", m_RenderingLayerMask);
            w.RefList("m_Materials", m_Materials, missingOwner: this);
            w.Ref("m_ProbeAnchor", probeAnchor);
            w.Int("m_SortingLayerID", m_SortingLayerID);
            w.Int("m_SortingOrder", m_SortingOrder);
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap) =>
            CopyRendererData((Renderer)source, remap);

        internal void CopyRendererData(Renderer source, Func<Object, Object> remap = null, bool copyMaterials = true)
        {
            m_Enabled = source.m_Enabled;
            if (copyMaterials)
            {
                m_Materials = source.m_Materials.Length == 0 ? Array.Empty<Material>() : (Material[])source.m_Materials.Clone();
                MissingReferences.CopyAll(source, this);
            }
            m_SortingLayerID = source.m_SortingLayerID;
            m_SortingOrder = source.m_SortingOrder;
            m_CastShadows = source.m_CastShadows;
            m_ReceiveShadows = source.m_ReceiveShadows;
            m_AllowOcclusionWhenDynamic = source.m_AllowOcclusionWhenDynamic;
            m_StaticShadowCaster = source.m_StaticShadowCaster;
            m_SmallMeshCulling = source.m_SmallMeshCulling;
            m_RenderingLayerMask = source.m_RenderingLayerMask;
            m_RendererPriority = source.m_RendererPriority;
            // Runtime clones start with empty blocks. Importer callbacks fall outside that
            // measurement, so their component snapshots retain the earlier behavior.
            bool copyBlocks = !MeasuresMaterialReservations || !source.MeasuresMaterialReservations || EditorHooks.Current.IsScriptedImporting;
            m_PropertyBlock = copyBlocks ? source.m_PropertyBlock?.Copy() : null;
            m_OwnBlock = m_PropertyBlock;
            m_MaterialBlocks = null;
            if (copyBlocks && source.m_MaterialBlocks != null)
                foreach (var pair in source.m_MaterialBlocks)
                    if (pair.Value != null) (m_MaterialBlocks ??= new Dictionary<int, MaterialPropertyBlock>())[pair.Key] = pair.Value.Copy();
            lightProbeUsage = source.lightProbeUsage;
            reflectionProbeUsage = source.reflectionProbeUsage;
            motionVectorGenerationMode = source.motionVectorGenerationMode;
            rayTracingMode = source.rayTracingMode;
            rayTracingAccelerationStructureBuildFlags = source.rayTracingAccelerationStructureBuildFlags;
            rayTracingAccelerationStructureBuildFlagsOverride = source.rayTracingAccelerationStructureBuildFlagsOverride;
            probeAnchor = remap != null ? remap(source.m_ProbeAnchor) as Transform : source.m_ProbeAnchor;
            lightProbeProxyVolumeOverride = remap != null ? remap(source.m_LightProbeProxyVolumeOverride) as GameObject : source.m_LightProbeProxyVolumeOverride;
            lightmapIndex = source.lightmapIndex;
            lightmapScaleOffset = source.lightmapScaleOffset;
            realtimeLightmapIndex = source.realtimeLightmapIndex;
            realtimeLightmapScaleOffset = source.realtimeLightmapScaleOffset;
            m_RealtimeLightmapFromData = source.m_RealtimeLightmapFromData;
        }
    }

    [global::UnityEngine.@RequireComponent(typeof(global::UnityEngine.Transform))] [ClassId(33)]
    public sealed partial class MeshFilter : Component
    {
        internal Mesh m_Mesh;

        public MeshFilter() { }

        public Mesh sharedMesh
        {
            get => m_Mesh;
            set
            {
                MissingReferences.Clear(this, "m_Mesh");
                m_Mesh = value;
                RendererChanged();
            }
        }

        /// <summary>The renderer draws the filter's mesh: a change of the mesh is the renderer's.</summary>
        void RendererChanged()
        {
            if (m_Mesh != null) m_Mesh.m_UsedByMeshFilter = true;
            if (m_GameObject != null && m_GameObject.GetComponent<MeshRenderer>() is MeshRenderer renderer)
            {
                renderer.InvalidateCachedMeshFilter();
                if (renderer.m_NativeRenderSlot >= 0)
                {
                    if (RenderWorldNative.UsesStaticBakedWorldBounds(renderer))
                    {
                        var wb = renderer.BoundsFast;
                        RenderWorldNative.UpdateRendererWorldBounds(renderer, in wb);
                    }
                    else if (!renderer.m_NativeDynamicBounds && !renderer.LocalBoundsOverride.HasValue)
                    {
                        var lb = renderer.GetLocalBounds();
                        RenderWorldNative.UpdateRendererLocalBounds(renderer, in lb);
                    }
                }
                renderer.Dirty();
            }
        }

        internal override void OnAttached()
        {
            base.OnAttached();
            RendererChanged();
        }

        internal override void OnEngineDestroy()
        {
            base.OnEngineDestroy();
            m_Mesh = null;
            RendererChanged();
        }

        /// <summary>The mesh, instantiated for this filter on first access.</summary>
        public Mesh mesh
        {
            get
            {
                if (m_Mesh != null && m_Mesh.m_InstanceOwnerId == GetInstanceID()) return m_Mesh;
                var before = m_Mesh;
                if (m_Mesh != null && m_Mesh.vertexCount > 0)
                {
                    var source = m_Mesh;
                    m_Mesh = (Mesh)source.CloneObject();
                    m_Mesh.name = source.name + " Instance";
                }
                else
                {
                    m_Mesh ??= new Mesh();
                    m_Mesh.name = gameObject.name;
                }
                m_Mesh.m_InstanceOwnerId = GetInstanceID();
                // A new mesh drawn: the renderer's change.
                if (!ReferenceEquals(before, m_Mesh)) RendererChanged();
                return m_Mesh;
            }
            set => sharedMesh = value;
        }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            var r = body.Ref("m_Mesh");
            m_Mesh = r.IsNull ? null : resolver.Resolve(r, typeof(Mesh)) as Mesh;
            MissingReferences.RecordOrClear(this, "m_Mesh", r, m_Mesh);
            if (m_Mesh != null) m_Mesh.m_UsedByMeshFilter = true;
        }

        internal override void WriteSerialized(UnityYamlWriter.Writer w) => w.Ref("m_Mesh", m_Mesh, missingOwner: this);

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var s = (MeshFilter)source;
            m_Mesh = s.m_Mesh;
            MissingReferences.CopyAll(s, this);
            RendererChanged();
        }
    }

    [ClassId(23)]
    public partial class MeshRenderer : Renderer
    {
        public MeshRenderer()
        {
            if (Compat.DefaultConstructorStateMeasured) rayTracingMode = UnityEngine.Experimental.Rendering.RayTracingMode.DynamicTransform;
        }

        /// <summary>A mesh whose channels (colors, normals, tangents, uvs) replace the mesh's for
        /// this renderer (vertex painting; measured: tests/projects/builtinfx vertex_streams).</summary>
        Mesh m_AdditionalVertexStreams;
        public Mesh additionalVertexStreams
        {
            get => m_AdditionalVertexStreams;
            set
            {
                m_AdditionalVertexStreams = value;
                Dirty();
            }
        }
        Mesh m_EnlightenVertexStream;
        /// <summary>Realtime GI's own lightmap UVs for this renderer (GPU-driven rendering refuses
        /// a renderer that has them).</summary>
        public Mesh enlightenVertexStream
        {
            get => m_EnlightenVertexStream;
            set
            {
                m_EnlightenVertexStream = value;
                Dirty();
            }
        }
        /// <summary>Index of the first submesh in the static-batch combined mesh for this renderer,
        /// or 0 when not part of a static batch.</summary>
        public int subMeshStartIndex => m_StaticBatched ? m_StaticBatchFirstSubMesh : 0;
        Mesh m_StreamedMesh;
        (Mesh, int, Mesh, int, Mesh, int) m_StreamedKey;
        /// <summary>The UV channel realtime lightmap UVs are drawn from (TEXCOORD2).</summary>
        const int RealtimeUVChannel = 2;

        internal bool HasNoVertexStreams => m_AdditionalVertexStreams == null && m_EnlightenVertexStream == null && m_StreamedMesh == null;

        /// <summary>The mesh with the additional vertex streams' channels over its own, and the
        /// realtime lightmap UVs of <see cref="enlightenVertexStream"/> over those.</summary>
        Mesh Streamed(Mesh mesh)
        {
            var streams = additionalVertexStreams;
            var realtime = enlightenVertexStream;
            if (streams == null && realtime == null)
            {
                // The merged mesh of streams that are gone is freed.
                if (m_StreamedMesh != null)
                {
                    Object.DestroyImmediate(m_StreamedMesh);
                    m_StreamedMesh = null;
                    m_StreamedKey = default;
                }
                return mesh;
            }
            mesh.Sync();
            streams?.Sync();
            realtime?.Sync();
            var key = (mesh, mesh.m_SyncVersion, streams, streams?.m_SyncVersion ?? 0, realtime, realtime?.m_SyncVersion ?? 0);
            if (m_StreamedMesh != null && m_StreamedKey == key) return m_StreamedMesh;
            if (m_StreamedMesh == null)
                using (Unbound.Runtime.ObjectRegistry.AsAssets())
                    m_StreamedMesh = new Mesh { hideFlags = HideFlags.HideAndDontSave };
            m_StreamedMesh.CopyGeometryFrom(mesh);
            m_StreamedMesh.name = mesh.name;
            uint overridden = streams != null ? m_StreamedMesh.OverrideVertexChannels(streams) : 0;
            // The realtime lightmap UVs (TEXCOORD2) alone, from this mesh's own CPU channel.
            uint realtimeUVs = realtime != null ? m_StreamedMesh.OverrideUVChannel(realtime, RealtimeUVChannel) : 0;
            m_StreamedMesh.ShareDrawIndices(mesh);
            m_StreamedMesh.ShareVertexSources(mesh, streams, overridden & ~realtimeUVs, realtimeUVs);
            m_StreamedMesh.m_Dirty = true;
            m_StreamedKey = key;
            return m_StreamedMesh;
        }
        public float scaleInLightmap { get; set; } = 1f;
        public ReceiveGI receiveGI { get; set; } = ReceiveGI.Lightmaps;
        /// <summary>Lighting settings of the renderer that realtime lightmap UVs depend on
        /// (Preserve UVs, Min Chart Size, its own Lightmap Parameters; without Preserve UVs,
        /// the limits of the charts the precompute makes: Max Distance, Max Angle in degrees and
        /// Ignore Normals).</summary>
        internal bool m_PreserveUVs;
        internal int m_MinimumChartSize = 4;
        internal float m_AutoUVMaxDistance = 0.5f;
        internal float m_AutoUVMaxAngle = 89f;
        internal bool m_IgnoreNormalsForChartDetection;
        internal Unbound.Runtime.ObjectRef m_LightmapParameters;

        /// <summary>The mesh this renderer draws its realtime lightmap with: its mesh with the
        /// vertex streams over it (null without a mesh).</summary>
        internal Mesh RealtimeGIMesh() =>
            m_GameObject.GetComponent<MeshFilter>()?.m_Mesh is Mesh mesh ? Streamed(mesh) : null;
        public bool stitchLightmapSeams { get; set; } = Compat.DefaultConstructorStateMeasured;

        internal override Mesh StreamingMesh
        {
            get
            {
                if (m_GameObject == null) return null;
                if (TextMesh.Of(m_GameObject) is TextMesh text && text.RenderMesh() is Mesh generated) return generated;
                return CachedFilterMesh();
            }
        }

        internal MeshFilter m_CachedMeshFilter;
        bool m_MeshFilterCached;
        internal int m_NativeMeshBoundsVersion = -1;
        internal Mesh m_NativeMeshRef;

        internal void InvalidateCachedMeshFilter()
        {
            m_CachedMeshFilter = null;
            m_MeshFilterCached = false;
            m_NativeMeshRef = null;
            m_NativeMeshBoundsVersion = -1;
            if (m_NativeRenderSlot >= 0) RenderWorldNative.UpdateRendererMeta(this);
            else s_AnyStateVersion++;
        }

        internal Mesh CachedFilterMesh()
        {
            if (!m_MeshFilterCached)
            {
                m_CachedMeshFilter = m_GameObject?.GetComponent<MeshFilter>();
                m_MeshFilterCached = true;
            }
            var filter = m_CachedMeshFilter;
            if (filter != null && filter.m_Destroyed)
            {
                m_CachedMeshFilter = filter = m_GameObject?.GetComponent<MeshFilter>();
            }
            var mesh = filter != null ? filter.m_Mesh : null;
            if (mesh != null) mesh.m_UsedByMeshFilter = true;
            return mesh;
        }

        internal bool UsesCombinedStaticMesh(out Mesh combined)
        {
            combined = m_StaticBatchCombinedMesh;
            return m_StaticBatched && combined != null && ReferenceEquals(CachedFilterMesh(), combined);
        }

        internal override Bounds GetLocalBounds()
        {
            // A TextMesh's generated text replaces a MeshFilter's mesh (see TextMesh).
            if (TextMesh.HasAnyLive && TextMesh.Of(m_GameObject) is TextMesh text)
                return text.RenderMesh() is Mesh generated ? generated.bounds : default;
            if (UsesCombinedStaticMesh(out _))
                return m_StaticBatchLocalBounds;
            var mesh = CachedFilterMesh();
            return mesh != null ? mesh.bounds : default;
        }

        internal override void CollectDraws(FrameBuilder.CameraContext camera, List<FrameBuilder.DrawItem> into)
        {
            if (TextMesh.HasAnyLive && TextMesh.Of(m_GameObject) is TextMesh text)
            {
                var textMesh = text.RenderMesh();
                if (textMesh == null) return;
                FrameBuilder.AddMeshDraws(this, Streamed(textMesh), RenderMatrixFast, Color.white, camera, into);
                return;
            }
            if (FrameBuilder.HasActiveListFilter && HasNoPropertyBlocks && m_Materials.Length > 0
                && FrameBuilder.ActiveListDropsAll(m_Materials))
                return;
            if (UsesCombinedStaticMesh(out var combined))
            {
                var streamed = Streamed(combined);
                if (streamed == null) return;
                var model = m_StaticBatchRoot != null ? m_StaticBatchRoot.LocalToWorldFast : Matrix4x4.identity;
                if (ReferenceEquals(streamed, combined) && m_StaticBatchSubMeshCount > 0)
                {
                    FrameBuilder.AddMeshDraws(this, streamed, model, Color.white, camera, into,
                        submeshOffset: m_StaticBatchFirstSubMesh, submeshLimit: m_StaticBatchSubMeshCount,
                        staticBatched: true, staticBatchSubmeshes: m_StaticBatchSubMeshes);
                    return;
                }
                FrameBuilder.AddMeshDraws(this, streamed, model, Color.white, camera, into);
                return;
            }
            var mesh = CachedFilterMesh();
            if (mesh == null) return;
            var streamedMesh = Streamed(mesh);
            if (streamedMesh == null) return;
            FrameBuilder.AddMeshDraws(this, streamedMesh, RenderMatrixFast, Color.white, camera, into);
        }

        internal override int MapDrawSubmesh(int submeshIndex)
        {
            if (TextMesh.HasAnyLive && TextMesh.Of(m_GameObject) != null) return submeshIndex;
            if (!UsesCombinedStaticMesh(out var combined) || m_StaticBatchSubMeshCount <= 0)
                return submeshIndex;
            int local = Math.Clamp(submeshIndex, 0, m_StaticBatchSubMeshCount - 1);
            int maxSub = Math.Max(0, combined.subMeshCount - 1);
            if (m_StaticBatchSubMeshes != null && local < m_StaticBatchSubMeshes.Length)
                return Math.Min(m_StaticBatchSubMeshes[local], maxSub);
            return Math.Min(m_StaticBatchFirstSubMesh + local, maxSub);
        }

        internal override Mesh DrawGeometry(out Matrix4x4 model)
        {
            if (TextMesh.HasAnyLive && TextMesh.Of(m_GameObject) is TextMesh text)
            {
                model = RenderMatrix;
                var textMesh = text.RenderMesh();
                return textMesh != null ? Streamed(textMesh) : null;
            }
            if (UsesCombinedStaticMesh(out var combined))
            {
                model = m_StaticBatchRoot != null ? m_StaticBatchRoot.localToWorldMatrix : Matrix4x4.identity;
                return Streamed(combined);
            }
            model = RenderMatrix;
            var mesh = CachedFilterMesh();
            return mesh != null ? Streamed(mesh) : null;
        }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            ReadRendererData(body, resolver);
            scaleInLightmap = body.Float("m_ScaleInLightmap", 1f);
            receiveGI = (ReceiveGI)body.Int("m_ReceiveGI", (int)ReceiveGI.Lightmaps);
            m_PreserveUVs = body.Bool("m_PreserveUVs");
            m_MinimumChartSize = body.Int("m_MinimumChartSize", 4);
            m_AutoUVMaxDistance = body.Float("m_AutoUVMaxDistance", 0.5f);
            m_AutoUVMaxAngle = body.Float("m_AutoUVMaxAngle", 89f);
            m_IgnoreNormalsForChartDetection = body.Bool("m_IgnoreNormalsForChartDetection");
            // (A file without the key keeps the new renderer's setting.)
            stitchLightmapSeams = body.Bool("m_StitchLightmapSeams", stitchLightmapSeams);
            m_LightmapParameters = body.Ref("m_LightmapParameters");
        }

        internal override void WriteSerialized(UnityYamlWriter.Writer w)
        {
            WriteRendererData(w);
            w.Float("m_ScaleInLightmap", scaleInLightmap);
            w.Int("m_ReceiveGI", (int)receiveGI);
            w.Bool("m_PreserveUVs", m_PreserveUVs);
            w.Int("m_MinimumChartSize", m_MinimumChartSize);
            w.Float("m_AutoUVMaxDistance", m_AutoUVMaxDistance);
            w.Float("m_AutoUVMaxAngle", m_AutoUVMaxAngle);
            w.Bool("m_IgnoreNormalsForChartDetection", m_IgnoreNormalsForChartDetection);
            w.Bool("m_StitchLightmapSeams", stitchLightmapSeams);
            w.Line(1, "m_LightmapParameters", UnityYamlWriter.Writer.ReferenceText(m_LightmapParameters));
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            CopyRendererData((Renderer)source, remap);
            stitchLightmapSeams = ((MeshRenderer)source).stitchLightmapSeams;
            var s = (MeshRenderer)source;
            scaleInLightmap = s.scaleInLightmap;
            receiveGI = s.receiveGI;
            m_PreserveUVs = s.m_PreserveUVs;
            m_MinimumChartSize = s.m_MinimumChartSize;
            m_AutoUVMaxDistance = s.m_AutoUVMaxDistance;
            m_AutoUVMaxAngle = s.m_AutoUVMaxAngle;
            m_IgnoreNormalsForChartDetection = s.m_IgnoreNormalsForChartDetection;
            m_LightmapParameters = s.m_LightmapParameters;
        }
    }

    [global::UnityEngine.@RequireComponent(typeof(global::UnityEngine.Transform))] [ClassId(212)]
    public sealed partial class SpriteRenderer : Renderer
    {
        Sprite m_Sprite;
        Color m_Color = Color.white;
        bool m_FlipX;
        bool m_FlipY;
        SpriteDrawMode m_DrawMode;
        Vector2 m_Size = Vector2.one;
        SpriteMaskInteraction m_MaskInteraction;
        SpriteTileMode m_TileMode;
        float m_AdaptiveModeThreshold = 0.5f;
        internal SpriteSortPoint m_SpriteSortPoint;
        Mesh m_SlicedMesh;
        (Sprite, Vector2, SpriteDrawMode, SpriteTileMode, float) m_SlicedKey;
        bool m_WarnedTight;
        Mesh m_FlippedMesh;
        (Mesh, int, bool, bool) m_FlippedKey;

        public SpriteRenderer()
        {
            if (!Compat.DefaultConstructorStateMeasured) return;
            shadowCastingMode = ShadowCastingMode.Off;
            receiveShadows = false;
        }

        public Sprite sprite
        {
            get => m_Sprite;
            set
            {
                if (m_Sprite == value)
                    return;
                // A first sprite sets the size to its own (measured: tests/projects/resources size.*).
                if (m_Sprite == null && value != null) m_Size = SpriteSize(value);
                m_Sprite = value;
                SyncSpriteLocalBounds();
                InvokeSpriteChanged();
            }
        }

        internal void SyncSpriteLocalBounds()
        {
            if (m_NativeRenderSlot < 0 || LocalBoundsOverride.HasValue) return;
            if (!m_NativeDynamicBounds)
            {
                var lb = GetLocalBounds();
                RenderWorldNative.UpdateRendererLocalBounds(this, in lb);
            }
            else
            {
                RenderWorldNative.InvalidateDynamicSync();
            }
        }

        static Vector2 SpriteSize(Sprite sprite) => new Vector2(sprite.rect.width / sprite.pixelsPerUnit, sprite.rect.height / sprite.pixelsPerUnit);

        UnityEngine.Events.UnityEvent<SpriteRenderer> m_SpriteChangeEvent;

        void InvokeSpriteChanged()
        {
            if (m_SpriteChangeEvent == null)
                return;
            try { m_SpriteChangeEvent.Invoke(this); }
            catch (Exception e) { Debug.LogException(e, this); }
        }

        public Color color { get => m_Color; set => m_Color = value; }
        public bool flipX { get => m_FlipX; set { if (m_FlipX != value) { m_FlipX = value; SyncSpriteLocalBounds(); } } }
        public bool flipY { get => m_FlipY; set { if (m_FlipY != value) { m_FlipY = value; SyncSpriteLocalBounds(); } } }
        /// <summary>Leaving or entering Simple keeps the sprite's look: the transform's scale takes the
        /// ratio of the sprite's size to the renderer's size (measured: tests/projects/resources
        /// size.*).</summary>
        public SpriteDrawMode drawMode
        {
            get => m_DrawMode;
            set
            {
                if (value == m_DrawMode) return;
                bool wasSimple = m_DrawMode == SpriteDrawMode.Simple, isSimple = value == SpriteDrawMode.Simple;
                m_DrawMode = value;
                SyncSpriteLocalBounds();
                if (wasSimple == isSimple || m_Sprite == null || m_Size.x == 0f || m_Size.y == 0f) return;
                var sprite = SpriteSize(m_Sprite);
                var ratio = wasSimple ? new Vector2(sprite.x / m_Size.x, sprite.y / m_Size.y) : new Vector2(m_Size.x / sprite.x, m_Size.y / sprite.y);
                var scale = transform.localScale;
                transform.localScale = new Vector3(scale.x * ratio.x, scale.y * ratio.y, scale.z);
            }
        }
        public Vector2 size { get => m_Size; set { if (m_Size != value) { m_Size = value; SyncSpriteLocalBounds(); } } }
        public SpriteMaskInteraction maskInteraction { get => m_MaskInteraction; set => m_MaskInteraction = value; }
        internal override SpriteMaskInteraction MaskInteraction => m_MaskInteraction;
        public SpriteTileMode tileMode { get => m_TileMode; set => m_TileMode = value; }
        public float adaptiveModeThreshold { get => m_AdaptiveModeThreshold; set => m_AdaptiveModeThreshold = value; }
        public SpriteSortPoint spriteSortPoint { get => m_SpriteSortPoint; set => m_SpriteSortPoint = value; }

        public event Action<SpriteRenderer> spriteChangeEvent;

        /// <summary>A sprite renderer starts with the default 2D material (<see cref="BuiltinObjects.Default2D"/>;
        /// a scene's or prefab's own materials replace it when read).</summary>
        internal override void OnAttached()
        {
            base.OnAttached();
            var material = BuiltinObjects.Default2D;
            if (material != null) m_Materials = new[] { material };
        }

        /// <summary>The sprite's secondary textures into a property block (what the 2D renderers
        /// bind for the sprite).</summary>
        internal void GetSecondaryTextureProperties(MaterialPropertyBlock mbp)
        {
            var properties = m_Sprite != null ? m_Sprite.SecondaryProperties() : null;
            if (mbp == null || properties == null) return;
            foreach (var p in properties) mbp.SetTexture(p.Key, (Texture)p.Value);
        }

        public void RegisterSpriteChangeCallback(UnityEngine.Events.UnityAction<SpriteRenderer> callback) =>
            (m_SpriteChangeEvent ??= new UnityEngine.Events.UnityEvent<SpriteRenderer>()).AddListener(callback);

        public void UnregisterSpriteChangeCallback(UnityEngine.Events.UnityAction<SpriteRenderer> callback) => m_SpriteChangeEvent?.RemoveListener(callback);

        internal override Bounds GetLocalBounds()
        {
            // A deformed sprite's bounds are the ones its deformer set (2D Animation).
            if (m_HasLocalAABB) return m_LocalAABB;
            if (m_Sprite == null) return default;
            if (m_DrawMode != SpriteDrawMode.Simple)
            {
                // The size around the pivot, 0.2 deep as the sprite's own bounds.
                var r = m_Sprite.rect;
                var p = m_Sprite.pivot;
                var min = new Vector2(-p.x / r.width * m_Size.x, -p.y / r.height * m_Size.y);
                return Flipped(new Bounds(new Vector3(min.x + m_Size.x * 0.5f, min.y + m_Size.y * 0.5f, 0f), new Vector3(m_Size.x, m_Size.y, 0.2f)));
            }
            return Flipped(m_Sprite.bounds);
        }

        /// <summary>The sprite's bounds as Simple drawing has them, flipped, else the set local bounds
        /// (what a BoxCollider2D added to the object fits, whatever the draw mode); empty without a
        /// sprite (matches the Unity 6000.0.71f1 Editor, tests/projects/spriteoutlines).</summary>
        internal Bounds SimpleSpriteBounds() => LocalBoundsOverride ?? (m_Sprite == null ? default : Flipped(m_Sprite.bounds));

        /// <summary>Bounds mirrored through the pivot along each flipped axis, as the flipped vertices
        /// are (matches the Unity 6000.0.71f1 Editor's localBounds, tests/projects/spriteoutlines).</summary>
        Bounds Flipped(Bounds bounds)
        {
            if (!m_FlipX && !m_FlipY) return bounds;
            var c = bounds.center;
            bounds.center = new Vector3(m_FlipX ? -c.x : c.x, m_FlipY ? -c.y : c.y, c.z);
            return bounds;
        }

        internal override void CollectDraws(FrameBuilder.CameraContext camera, List<FrameBuilder.DrawItem> into)
        {
            if (!MaskShape(out var mesh, out var model, out var texture)) return;
            var secondary = m_Sprite.SecondaryProperties();
            // The renderer's color, in the project's color space (tests/projects/vertexcolors sprite.*).
            var tint = VertexColors.InColorSpace(m_Color);
            if (!AnyInstanced())
            {
                FrameBuilder.AddMeshDraws(this, mesh, model, tint, camera, into, texture, RendererProperties(secondary), tint: DrawTint.Vertices);
                return;
            }
            for (int i = 0; i < m_Materials.Length; i++)
            {
                if (Instanced(m_Materials[i]))
                    FrameBuilder.AddMeshDraws(this, mesh, model, Color.white, camera, into, texture, InstancedProperties(secondary), i, 1);
                else
                    FrameBuilder.AddMeshDraws(this, mesh, model, tint, camera, into, texture, RendererProperties(secondary), i, 1, DrawTint.Vertices);
            }
        }

        /// <summary>Whether a material draws the sprite through the built-in pipeline's GPU
        /// instancing: it enables instancing and its shader's keyword space declares
        /// INSTANCING_ON. The color is then the instance's `_RendererColor` as it is, neither
        /// converted to the color space nor clamped, and the vertices stay white (matches the
        /// Unity 6000.0.71f1 Editor, tests/projects/vertexcolors builtin.sprite.instanced; URP's
        /// sprites take `unity_SpriteColor` alike, instanced or not).</summary>
        static bool Instanced(Material material) =>
            material != null && material.enableInstancing && GraphicsSettings.currentRenderPipeline == null
            && material.shader != null && ShaderDeclarations.Of(material.shader).IndexOf(ShaderDeclarations.InstancingKeyword) >= 0;

        bool AnyInstanced()
        {
            foreach (var material in m_Materials) if (Instanced(material)) return true;
            return false;
        }

        static readonly int s_RendererColorId = Shader.PropertyToID("_RendererColor");
        /// <summary>The renderer constants of a sprite without properties of its own.</summary>
        static readonly Dictionary<int, object> s_WhiteRendererColor = new Dictionary<int, object>(1) { [s_RendererColorId] = Color.white };
        Dictionary<int, object> m_RendererProperties, m_RendererPropertiesOf;
        Dictionary<int, object> m_InstancedProperties, m_InstancedPropertiesOf;
        Color m_InstancedPropertiesFor;

        /// <summary>The sprite's own properties with its renderer constants: a sprite drawn
        /// without instancing sets `_RendererColor` white (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/vertexcolors sprite.renderercolor). A set is made when the sprite's
        /// properties change.</summary>
        Dictionary<int, object> RendererProperties(Dictionary<int, object> secondary)
        {
            if (secondary == null) return s_WhiteRendererColor;
            if (!ReferenceEquals(m_RendererPropertiesOf, secondary))
            {
                m_RendererProperties = new Dictionary<int, object>(secondary) { [s_RendererColorId] = Color.white };
                m_RendererPropertiesOf = secondary;
            }
            return m_RendererProperties;
        }

        /// <summary>The sprite's own properties with the renderer's color as `_RendererColor`: a
        /// new set when either changes, so draws already collected keep what they had.</summary>
        Dictionary<int, object> InstancedProperties(Dictionary<int, object> secondary)
        {
            if (m_InstancedProperties == null || !ReferenceEquals(m_InstancedPropertiesOf, secondary) || !m_InstancedPropertiesFor.Equals(m_Color))
            {
                m_InstancedProperties = secondary != null ? new Dictionary<int, object>(secondary) : new Dictionary<int, object>(1);
                m_InstancedProperties[s_RendererColorId] = m_Color;
                m_InstancedPropertiesOf = secondary;
                m_InstancedPropertiesFor = m_Color;
            }
            return m_InstancedProperties;
        }

        bool m_WarnedTexturelessLayout;

        /// <summary>The geometry the renderer draws (also what a mask beside it masks with).</summary>
        internal bool MaskShape(out Mesh mesh, out Matrix4x4 model, out Texture texture)
        {
            mesh = null;
            model = default;
            texture = null;
            if (m_Sprite == null || m_Sprite.texture == null && !m_Sprite.m_DrawnWithoutTexture) return false;
            // Sliced and tiled drawing lays the texture out; a sprite without one has none to lay out
            // (unmeasured): it is not drawn, with a warning.
            if (m_Sprite.texture == null && m_DrawMode != SpriteDrawMode.Simple)
            {
                if (!m_WarnedTexturelessLayout)
                {
                    m_WarnedTexturelessLayout = true;
                    Debug.LogWarning($"Unbound: the sprite renderer '{name}' draws '{m_Sprite.name}', a sprite without a texture, in {m_DrawMode} mode, which is not supported; it is not drawn.");
                }
                return false;
            }
            mesh = m_DrawMode == SpriteDrawMode.Simple ? DeformedMesh() ?? m_Sprite.RenderMesh() : SlicedMesh();
            model = UnityEngine.U2D.PixelPerfectRendering.Snap(transform.localToWorldMatrix);
            if (Unbound.Runtime.Compat.RenderingMeasured && (!float.IsFinite(model.m03) || !float.IsFinite(model.m13) || !float.IsFinite(model.m23))) return false;
            if (m_FlipX || m_FlipY) mesh = FlippedMesh(mesh);
            texture = m_Sprite.texture;
            return true;
        }

        /// <summary>Unity flips the vertex data, leaving the object's matrix alone. Tangents follow
        /// the flipped x axis and change handedness for an odd number of flips (resources probe,
        /// sprite.attributes). Each renderer keeps its own copy so a shared sprite stays intact.</summary>
        Mesh FlippedMesh(Mesh source)
        {
            source.Sync();
            var key = (source, source.m_SyncVersion, m_FlipX, m_FlipY);
            if (m_FlippedMesh != null && m_FlippedKey == key) return m_FlippedMesh;
            if (m_FlippedMesh == null)
                using (Unbound.Runtime.ObjectRegistry.AsAssets())
                    m_FlippedMesh = new Mesh { name = "Flipped sprite", hideFlags = HideFlags.HideAndDontSave };
            m_FlippedMesh.CopyGeometryFrom(source);
            float x = m_FlipX ? -1f : 1f, y = m_FlipY ? -1f : 1f;
            for (int i = 0; i < m_FlippedMesh.m_Vertices.Length; i++)
            {
                m_FlippedMesh.m_Vertices[i].x *= x;
                m_FlippedMesh.m_Vertices[i].y *= y;
            }
            if (m_FlippedMesh.m_Normals != null)
                for (int i = 0; i < m_FlippedMesh.m_Normals.Length; i++)
                {
                    m_FlippedMesh.m_Normals[i].x *= x;
                    m_FlippedMesh.m_Normals[i].y *= y;
                }
            if (m_FlippedMesh.m_Tangents != null)
                for (int i = 0; i < m_FlippedMesh.m_Tangents.Length; i++)
                {
                    m_FlippedMesh.m_Tangents[i].x *= x;
                    m_FlippedMesh.m_Tangents[i].y *= y;
                    m_FlippedMesh.m_Tangents[i].w *= x * y;
                }
            m_FlippedMesh.UpdateBounds();
            m_FlippedKey = key;
            return m_FlippedMesh;
        }

        /// <summary>A stretch of a sliced or tiled sprite along one axis: its local extent and the
        /// texture coordinates over it.</summary>
        struct Segment
        {
            internal float X0, X1, U0, U1;
            internal Segment(float x0, float x1, float u0, float u1) { X0 = x0; X1 = x1; U0 = u0; U1 = u1; }
        }

        static readonly List<Segment> s_SegmentsX = new List<Segment>(), s_SegmentsY = new List<Segment>();

        /// <summary>One axis of a Sliced or Tiled sprite, as Unity builds it (measured:
        /// tests/projects/resources tiled_*, sliced_*): borders keep their size unless the size is
        /// smaller than both together, then both shrink in proportion (Sliced squeezes their texels,
        /// Tiled cuts them, keeping the texels' size: a low border loses its inner end, a high one its
        /// outer end). The centre stretches (Sliced) or repeats from the low end, the last tile cut
        /// (Tiled Continuous); Adaptive stretches a whole number of tiles over it, adding one once the
        /// fraction of a tile left over reaches the threshold times the tile's size in units.</summary>
        static void AxisSegments(List<Segment> into, float size, float pivot01, float rectMin, float rectSize, float lo, float hi,
            float ppu, float textureSize, bool tiled, bool adaptive, float threshold)
        {
            into.Clear();
            float start = -pivot01 * size;
            float loU = lo / ppu, hiU = hi / ppu;
            if (loU + hiU > size && loU + hiU > 0f)
            {
                float k = size / (loU + hiU);
                loU *= k;
                hiU *= k;
            }
            float center = size - loU - hiU;
            if (loU > 0f) into.Add(new Segment(start, start + loU, rectMin / textureSize, (rectMin + (tiled ? loU * ppu : lo)) / textureSize));
            float c0 = rectMin + lo, c1 = rectMin + rectSize - hi;
            if (center > 0f)
            {
                float x = start + loU;
                float tile = (c1 - c0) / ppu;
                if (!tiled || tile <= 0f) into.Add(new Segment(x, x + center, c0 / textureSize, c1 / textureSize));
                else if (adaptive)
                {
                    float n = center / tile;
                    int count = (int)Math.Floor(n);
                    if (n - count >= threshold * tile) count++;
                    count = Math.Max(1, count);
                    float step = center / count;
                    for (int i = 0; i < count; i++)
                        into.Add(new Segment(x + i * step, i == count - 1 ? x + center : x + (i + 1) * step, c0 / textureSize, c1 / textureSize));
                }
                else
                {
                    int count = Math.Max(1, (int)Math.Ceiling(center / tile - 1e-4f));
                    for (int i = 0; i < count; i++)
                    {
                        float w = Math.Min(tile, center - i * tile);
                        into.Add(new Segment(x + i * tile, x + i * tile + w, c0 / textureSize, (c0 + w * ppu) / textureSize));
                    }
                }
            }
            if (hiU > 0f)
            {
                float u = rectMin + rectSize - hi;
                into.Add(new Segment(start + size - hiU, start + size, u / textureSize, (u + (tiled ? hiU * ppu : hi)) / textureSize));
            }
        }

        /// <summary>The Sliced or Tiled geometry: a quad per pair of segments of the two axes. A
        /// tight sprite mesh is drawn as its full rect (Unity warns about it, as here).</summary>
        Mesh SlicedMesh()
        {
            var key = (m_Sprite, m_Size, m_DrawMode, m_TileMode, m_AdaptiveModeThreshold);
            if (m_SlicedMesh != null && m_SlicedKey.Equals(key)) return m_SlicedMesh;
            m_SlicedKey = key;
            var s = m_Sprite;
            float ppu = s.pixelsPerUnit;
            // The rect where the sprite is drawn from: on a packed atlas's page, placed as its
            // texture rect is (in the page's rect space: a variant's master's).
            var rect = s.DrawnRect;
            var space = s.RectSpace;
            var border = s.border;
            bool tiled = m_DrawMode == SpriteDrawMode.Tiled, adaptive = m_TileMode == SpriteTileMode.Adaptive;
            AxisSegments(s_SegmentsX, m_Size.x, s.pivot.x / rect.width, rect.x, rect.width, border.x, border.z, ppu, space.x, tiled, adaptive, m_AdaptiveModeThreshold);
            AxisSegments(s_SegmentsY, m_Size.y, s.pivot.y / rect.height, rect.y, rect.height, border.y, border.w, ppu, space.y, tiled, adaptive, m_AdaptiveModeThreshold);
            int quads = s_SegmentsX.Count * s_SegmentsY.Count;
            var vertices = new Vector3[quads * 4];
            var uvs = new Vector2[quads * 4];
            var tris = new int[quads * 6];
            int q = 0;
            foreach (var sy in s_SegmentsY)
                foreach (var sx in s_SegmentsX)
                {
                    int v = q * 4;
                    vertices[v] = new Vector3(sx.X0, sy.X0);
                    vertices[v + 1] = new Vector3(sx.X0, sy.X1);
                    vertices[v + 2] = new Vector3(sx.X1, sy.X1);
                    vertices[v + 3] = new Vector3(sx.X1, sy.X0);
                    uvs[v] = new Vector2(sx.U0, sy.U0);
                    uvs[v + 1] = new Vector2(sx.U0, sy.U1);
                    uvs[v + 2] = new Vector2(sx.U1, sy.U1);
                    uvs[v + 3] = new Vector2(sx.U1, sy.U0);
                    int t = q * 6;
                    tris[t] = v; tris[t + 1] = v + 1; tris[t + 2] = v + 2;
                    tris[t + 3] = v + 2; tris[t + 4] = v + 3; tris[t + 5] = v;
                    q++;
                }
            s.MirrorPackedUVs(uvs);
            if (m_DrawMode == SpriteDrawMode.Tiled && s.m_MeshType == SpriteMeshType.Tight && !m_WarnedTight)
            {
                m_WarnedTight = true;
                Debug.LogWarning("Sprite Tiling might not appear correctly because the Sprite used is not generated with Full Rect. To fix this, change the Mesh Type in the Sprite's import setting to Full Rect");
            }
            m_SlicedMesh ??= new Mesh();
            m_SlicedMesh.Clear();
            m_SlicedMesh.vertices = vertices;
            m_SlicedMesh.uv = uvs;
            Sprite.SpriteVertexFrames(m_SlicedMesh, vertices.Length);
            m_SlicedMesh.triangles = tris;
            return m_SlicedMesh;
        }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            ReadRendererData(body, resolver);
            var r = body.Ref("m_Sprite");
            m_Sprite = r.IsNull ? null : resolver.Resolve(r, typeof(Sprite)) as Sprite;
            m_Color = body.Color("m_Color", Color.white);
            m_FlipX = body.Bool("m_FlipX");
            m_FlipY = body.Bool("m_FlipY");
            m_DrawMode = (SpriteDrawMode)body.Int("m_DrawMode");
            m_Size = body.Get("m_Size") != null ? body.Vector2("m_Size") : Vector2.one;
            m_AdaptiveModeThreshold = body.Float("m_AdaptiveModeThreshold", 0.5f);
            m_TileMode = (SpriteTileMode)body.Int("m_SpriteTileMode");
            m_MaskInteraction = (SpriteMaskInteraction)body.Int("m_MaskInteraction");
            m_SpriteSortPoint = (SpriteSortPoint)body.Int("m_SpriteSortPoint");
        }

        internal override void WriteSerialized(UnityYamlWriter.Writer w)
        {
            WriteRendererData(w);
            w.Ref("m_Sprite", m_Sprite);
            w.Color("m_Color", m_Color);
            w.Bool("m_FlipX", m_FlipX);
            w.Bool("m_FlipY", m_FlipY);
            w.Int("m_DrawMode", (int)m_DrawMode);
            w.Vector2("m_Size", m_Size);
            w.Float("m_AdaptiveModeThreshold", m_AdaptiveModeThreshold);
            w.Int("m_SpriteTileMode", (int)m_TileMode);
            w.Int("m_MaskInteraction", (int)m_MaskInteraction);
            w.Int("m_SpriteSortPoint", (int)m_SpriteSortPoint);
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var s = (SpriteRenderer)source;
            CopyRendererData(s, remap);
            m_Sprite = s.m_Sprite;
            m_Color = s.m_Color;
            m_FlipX = s.m_FlipX;
            m_FlipY = s.m_FlipY;
            m_DrawMode = s.m_DrawMode;
            m_Size = s.m_Size;
            m_MaskInteraction = s.m_MaskInteraction;
            m_TileMode = s.m_TileMode;
            m_SpriteSortPoint = s.m_SpriteSortPoint;
        }
    }

    /// <summary>Per-renderer overrides of material properties.</summary>
    public sealed partial class MaterialPropertyBlock
    {
        /// <summary>The values; written only through the block's methods, which count each change
        /// in <see cref="m_Version"/>.</summary>
        internal readonly Dictionary<int, object> m_Values = new Dictionary<int, object>();

        /// <summary>Counts changes of the values, so that what was made from them (a renderer's
        /// drawn material) is made again after the block is edited.</summary>
        internal int m_Version;

        /// <summary>True when this block holds a pre-boxed <see cref="Vector4"/> updated in place
        /// via <see cref="ReplaceWithBoxedVector"/>, so <see cref="CopyFrom"/> clones it.</summary>
        bool m_HasMutableBox;

        public bool isEmpty => m_Values.Count == 0;

        public void Clear()
        {
            m_Values.Clear();
            m_HasMutableBox = false;
            m_Version++;
        }

        void Put(int nameID, object value)
        {
            m_Values[nameID] = value;
            m_Version++;
        }

        internal void Remove(int nameID)
        {
            if (m_Values.Remove(nameID)) m_Version++;
        }

        internal MaterialPropertyBlock Copy()
        {
            var b = new MaterialPropertyBlock();
            b.CopyFrom(this);
            return b;
        }

        internal void CopyFrom(MaterialPropertyBlock other)
        {
            bool cloneVectors = other.m_HasMutableBox;
            foreach (var p in other.m_Values)
                m_Values[p.Key] = p.Value is Array a ? a.Clone() : cloneVectors && p.Value is Vector4 v ? (object)v : p.Value;
            m_Version++;
        }

        /// <summary>Replaces all properties in this block with a single pre-boxed <see cref="Vector4"/>
        /// updated in place (zero per-frame allocation). Returns true if the block contents changed.</summary>
        internal bool ReplaceWithBoxedVector(int nameID, object box, Vector4 value)
        {
            if (m_Values.Count == 1 && m_Values.TryGetValue(nameID, out var existing) && ReferenceEquals(existing, box))
            {
                ref var slot = ref System.Runtime.CompilerServices.Unsafe.Unbox<Vector4>(box);
                if (FloatBits.Same(slot, value)) return false;
                slot = value;
                m_Version++;
                return true;
            }
            System.Runtime.CompilerServices.Unsafe.Unbox<Vector4>(box) = value;
            m_Values.Clear();
            m_Values[nameID] = box;
            m_HasMutableBox = true;
            m_Version++;
            return true;
        }

        /// <summary>Makes this block hold <paramref name="other"/>'s values, as a copy (later edits
        /// of <paramref name="other"/> do not reach it). Unchanged values leave it and its version as
        /// they are, so setting the same values again remakes nothing.</summary>
        internal void Assign(MaterialPropertyBlock other)
        {
            if (SameValues(other)) return;
            m_Values.Clear();
            m_HasMutableBox = false;
            CopyFrom(other);
        }

        bool SameValues(MaterialPropertyBlock other)
        {
            if (other.m_Values.Count != m_Values.Count) return false;
            foreach (var p in other.m_Values)
                if (!m_Values.TryGetValue(p.Key, out var mine) || !SameValue(mine, p.Value)) return false;
            return true;
        }

        /// <summary>Whether two stored values are the same, bit for bit (0 and -0 differ; arrays by
        /// their elements).</summary>
        static bool SameValue(object a, object b)
        {
            if (ReferenceEquals(a, b)) return true;
            switch (a)
            {
                case float x when b is float y: return Bits(x) == Bits(y);
                case int x when b is int y: return x == y;
                case Vector4 x when b is Vector4 y: return Same(x, y);
                case Color x when b is Color y: return Same(x, y);
                case Matrix4x4 x when b is Matrix4x4 y: return Same(x, y);
                case TextureElement x when b is TextureElement y: return ReferenceEquals(x.Texture, y.Texture) && x.Element == y.Element;
                case float[] x when b is float[] y:
                    if (x.Length != y.Length) return false;
                    for (int i = 0; i < x.Length; i++) if (Bits(x[i]) != Bits(y[i])) return false;
                    return true;
                case Vector4[] x when b is Vector4[] y:
                    if (x.Length != y.Length) return false;
                    for (int i = 0; i < x.Length; i++) if (!Same(x[i], y[i])) return false;
                    return true;
                case Matrix4x4[] x when b is Matrix4x4[] y:
                    if (x.Length != y.Length) return false;
                    for (int i = 0; i < x.Length; i++) if (!Same(x[i], y[i])) return false;
                    return true;
            }
            // Textures and buffers: the same object (checked above).
            return false;
        }

        static int Bits(float f) => BitConverter.SingleToInt32Bits(f);
        static bool Same(Vector4 a, Vector4 b) => Bits(a.x) == Bits(b.x) && Bits(a.y) == Bits(b.y) && Bits(a.z) == Bits(b.z) && Bits(a.w) == Bits(b.w);
        static bool Same(Matrix4x4 a, Matrix4x4 b) =>
            Same(a.GetColumn(0), b.GetColumn(0)) && Same(a.GetColumn(1), b.GetColumn(1)) && Same(a.GetColumn(2), b.GetColumn(2)) && Same(a.GetColumn(3), b.GetColumn(3));
        static bool Same(Color a, Color b) => Bits(a.r) == Bits(b.r) && Bits(a.g) == Bits(b.g) && Bits(a.b) == Bits(b.b) && Bits(a.a) == Bits(b.a);

        public void SetFloat(string name, float value) => Put(Shader.PropertyToID(name), value);
        public void SetFloat(int nameID, float value) => Put(nameID, value);
        public void SetInt(string name, int value) => Put(Shader.PropertyToID(name), (float)value);
        public void SetInt(int nameID, int value) => Put(nameID, (float)value);
        public void SetInteger(string name, int value) => Put(Shader.PropertyToID(name), value);
        public void SetInteger(int nameID, int value) => Put(nameID, value);
        public void SetVector(string name, Vector4 value) => Put(Shader.PropertyToID(name), value);
        public void SetVector(int nameID, Vector4 value) => Put(nameID, value);
        public void SetColor(string name, Color value) => SetColor(Shader.PropertyToID(name), value);
        // SetColor converts when assigned, independently of the shader declaration. SetVector is raw.
        public void SetColor(int nameID, Color value) => Put(nameID,
            QualitySettings.activeColorSpace == ColorSpace.Linear ? value.linear : value);
        public void SetMatrix(string name, Matrix4x4 value) => Put(Shader.PropertyToID(name), value);
        public void SetMatrix(int nameID, Matrix4x4 value) => Put(nameID, value);
        public void SetTexture(string name, Texture value) => SetTexture(Shader.PropertyToID(name), value);
        /// <summary>The texture with its decode values under `&lt;name&gt;_HDR`, which a vector of
        /// that name set later replaces (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/lightmapencoding block/* and precedence/block*).</summary>
        public void SetTexture(int nameID, Texture value)
        {
            Put(nameID, value);
            Put(HdrDecode.IdOf(nameID), HdrDecode.Of(value));
        }

        public void SetTexture(string name, RenderTexture value, RenderTextureSubElement element) => SetTexture(Shader.PropertyToID(name), value, element);

        /// <summary>A render texture and the element of it the shader samples, as a material's
        /// (Unbound.Runtime.TextureElements); an element the texture lacks binds nothing and reads
        /// back as no texture (tests/projects/srpmembers element.*).</summary>
        public void SetTexture(int nameID, RenderTexture value, RenderTextureSubElement element)
        {
            if ((object)value == null) throw new ArgumentNullException("value");
            Put(nameID, new TextureElement(value, element));
            Put(HdrDecode.IdOf(nameID), HdrDecode.Of(value));
        }
        public void SetFloatArray(string name, float[] values) => SetFloatArray(Shader.PropertyToID(name), values);
        public void SetFloatArray(int nameID, float[] values) { PropertyArrays.Set(m_Values, nameID, values); m_Version++; }
        public void SetFloatArray(string name, List<float> values) => SetFloatArray(Shader.PropertyToID(name), values);
        public void SetFloatArray(int nameID, List<float> values) { PropertyArrays.Set(m_Values, nameID, values); m_Version++; }
        public void SetVectorArray(string name, Vector4[] values) => SetVectorArray(Shader.PropertyToID(name), values);
        public void SetVectorArray(int nameID, Vector4[] values) { PropertyArrays.Set(m_Values, nameID, values); m_Version++; }
        public void SetVectorArray(string name, List<Vector4> values) => SetVectorArray(Shader.PropertyToID(name), values);
        public void SetVectorArray(int nameID, List<Vector4> values) { PropertyArrays.Set(m_Values, nameID, values); m_Version++; }
        public void SetMatrixArray(string name, Matrix4x4[] values) => SetMatrixArray(Shader.PropertyToID(name), values);
        public void SetMatrixArray(int nameID, Matrix4x4[] values) { PropertyArrays.Set(m_Values, nameID, values); m_Version++; }
        public void SetMatrixArray(string name, List<Matrix4x4> values) => SetMatrixArray(Shader.PropertyToID(name), values);
        public void SetMatrixArray(int nameID, List<Matrix4x4> values) { PropertyArrays.Set(m_Values, nameID, values); m_Version++; }
        public float[] GetFloatArray(string name) => GetFloatArray(Shader.PropertyToID(name));
        public float[] GetFloatArray(int nameID) => PropertyArrays.Get<float>(m_Values, nameID);
        public Vector4[] GetVectorArray(string name) => GetVectorArray(Shader.PropertyToID(name));
        public Vector4[] GetVectorArray(int nameID) => PropertyArrays.Get<Vector4>(m_Values, nameID);
        public Matrix4x4[] GetMatrixArray(string name) => GetMatrixArray(Shader.PropertyToID(name));
        public Matrix4x4[] GetMatrixArray(int nameID) => PropertyArrays.Get<Matrix4x4>(m_Values, nameID);
        public void GetFloatArray(string name, List<float> values) => PropertyArrays.Get(m_Values, Shader.PropertyToID(name), values);
        public void GetFloatArray(int nameID, List<float> values) => PropertyArrays.Get(m_Values, nameID, values);
        public void GetVectorArray(string name, List<Vector4> values) => PropertyArrays.Get(m_Values, Shader.PropertyToID(name), values);
        public void GetVectorArray(int nameID, List<Vector4> values) => PropertyArrays.Get(m_Values, nameID, values);
        public void GetMatrixArray(string name, List<Matrix4x4> values) => PropertyArrays.Get(m_Values, Shader.PropertyToID(name), values);
        public void GetMatrixArray(int nameID, List<Matrix4x4> values) => PropertyArrays.Get(m_Values, nameID, values);
        public void SetBuffer(string name, ComputeBuffer value) => SetBuffer(Shader.PropertyToID(name), value);
        public void SetBuffer(int nameID, ComputeBuffer value) => SetBufferWithRange(nameID, value, 0, 0, clearRange: true);
        public void SetBuffer(string name, GraphicsBuffer value) => SetBuffer(Shader.PropertyToID(name), value);
        public void SetBuffer(int nameID, GraphicsBuffer value) => SetBufferWithRange(nameID, value, 0, 0, clearRange: true);
        /// <summary>A constant buffer for the cbuffer of that name, read from <paramref name="offset"/>
        /// for up to <paramref name="size"/> bytes.</summary>
        public void SetConstantBuffer(string name, ComputeBuffer value, int offset, int size) => SetConstantBuffer(Shader.PropertyToID(name), value, offset, size);
        public void SetConstantBuffer(int nameID, ComputeBuffer value, int offset, int size) => SetBufferWithRange(nameID, value, offset, size, clearRange: value == null);
        public void SetConstantBuffer(string name, GraphicsBuffer value, int offset, int size) => SetConstantBuffer(Shader.PropertyToID(name), value, offset, size);
        public void SetConstantBuffer(int nameID, GraphicsBuffer value, int offset, int size) => SetBufferWithRange(nameID, value, offset, size, clearRange: value == null);

        void SetBufferWithRange(int nameID, object value, int offset, int size, bool clearRange)
        {
            Put(nameID, value);
            if (Shader.TryGetConstantBufferRangeIds(nameID, out int offsetId, out int sizeId))
            {
                if (clearRange)
                {
                    m_Values.Remove(offsetId);
                    m_Values.Remove(sizeId);
                }
                else if (offset != 0 || size != 0)
                {
                    Put(offsetId, Math.Max(0, offset));
                    Put(sizeId, Math.Max(0, size));
                }
                else
                {
                    m_Values.Remove(offsetId);
                    m_Values.Remove(sizeId);
                }
            }
        }

        public bool HasProperty(string name) => m_Values.ContainsKey(Shader.PropertyToID(name));
        public bool HasProperty(int nameID) => m_Values.ContainsKey(nameID);
        public bool HasFloat(string name) => HasProperty(name);
        public bool HasFloat(int nameID) => HasProperty(nameID);
        public bool HasColor(string name) => HasProperty(name);
        public bool HasColor(int nameID) => HasProperty(nameID);
        public bool HasVector(string name) => HasProperty(name);
        public bool HasVector(int nameID) => HasProperty(nameID);
        public bool HasTexture(string name) => HasProperty(name);
        public bool HasTexture(int nameID) => HasProperty(nameID);

        public float GetFloat(string name) => GetFloat(Shader.PropertyToID(name));
        public float GetFloat(int nameID) => m_Values.TryGetValue(nameID, out var v) && v is float f ? f : 0f;
        public int GetInt(string name) => (int)GetFloat(name);
        public int GetInt(int nameID) => (int)GetFloat(nameID);
        public Vector4 GetVector(string name) => GetVector(Shader.PropertyToID(name));
        public Vector4 GetVector(int nameID) => m_Values.TryGetValue(nameID, out var v)
            ? v is Vector4 x ? x : v is Color c ? (Vector4)c : Vector4.zero : Vector4.zero;
        public Color GetColor(string name) => GetColor(Shader.PropertyToID(name));
        public Color GetColor(int nameID) => m_Values.TryGetValue(nameID, out var v) && v is Color c
            ? QualitySettings.activeColorSpace == ColorSpace.Linear ? c.gamma : c : (Color)GetVector(nameID);
        public Matrix4x4 GetMatrix(string name) => GetMatrix(Shader.PropertyToID(name));
        public Matrix4x4 GetMatrix(int nameID) => m_Values.TryGetValue(nameID, out var v) && v is Matrix4x4 m ? m : Matrix4x4.identity;
        public Texture GetTexture(string name) => GetTexture(Shader.PropertyToID(name));
        public Texture GetTexture(int nameID) => m_Values.TryGetValue(nameID, out var v)
            ? v is TextureElement element ? (TextureElements.Of(element.Texture, element.Element) == TextureElements.Binding.Nothing ? null : element.Texture) : v as Texture
            : null;

        static readonly int[] s_ShArrayIds =
        {
            Shader.PropertyToID("unity_SHAr"), Shader.PropertyToID("unity_SHAg"), Shader.PropertyToID("unity_SHAb"),
            Shader.PropertyToID("unity_SHBr"), Shader.PropertyToID("unity_SHBg"), Shader.PropertyToID("unity_SHBb"),
            Shader.PropertyToID("unity_SHC"),
        };
        static readonly int s_ProbesOcclusionId = Shader.PropertyToID("unity_ProbesOcclusion");

        /// <summary>The checks of the probe array copies, with the Editor's messages (measured:
        /// tests/projects/lightprobes mpb errors).</summary>
        static void CheckProbeCopy(int length, int sourceStart, int destStart, int count)
        {
            if (sourceStart < 0) throw new ArgumentOutOfRangeException(nameof(sourceStart), "Argument sourceStart must not be negative.");
            if (destStart < 0) throw new ArgumentOutOfRangeException(nameof(sourceStart), "Argument destStart must not be negative.");
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count), "Argument count must not be negative.");
            if (length < sourceStart + count) throw new ArgumentOutOfRangeException("The specified source start index or count is out of the range.");
        }

        /// <summary>The Vector4 array property <paramref name="nameID"/>, made of
        /// <paramref name="count"/> zeros when the block has none; one it has keeps its length.</summary>
        Vector4[] ProbeArray(int nameID, int count)
        {
            if (m_Values.TryGetValue(nameID, out var v) && v is Vector4[] existing) return existing;
            var array = new Vector4[count];
            Put(nameID, array);
            return array;
        }

        /// <summary>
        /// Writes probes as the seven ShadeSH9 constant arrays (unity_SHAr .. unity_SHC) instanced
        /// draws and renderers with LightProbeUsage.CustomProvided take theirs from. A block without
        /// them gets arrays of <paramref name="count"/> elements; arrays it has keep their length,
        /// and elements past it are not written.
        /// </summary>
        void CopySH(IReadOnlyList<SphericalHarmonicsL2> lightProbes, int sourceStart, int destStart, int count)
        {
            if (count == 0) return;
            m_Version++;
            var a0 = ProbeArray(s_ShArrayIds[0], count);
            var a1 = ProbeArray(s_ShArrayIds[1], count);
            var a2 = ProbeArray(s_ShArrayIds[2], count);
            var a3 = ProbeArray(s_ShArrayIds[3], count);
            var a4 = ProbeArray(s_ShArrayIds[4], count);
            var a5 = ProbeArray(s_ShArrayIds[5], count);
            var a6 = ProbeArray(s_ShArrayIds[6], count);
            for (int i = 0; i < count; i++)
            {
                lightProbes[sourceStart + i].ShaderConstants(out var ar, out var ag, out var ab, out var br, out var bg, out var bb, out var c);
                int dst = destStart + i;
                if (dst < a0.Length) a0[dst] = ar;
                if (dst < a1.Length) a1[dst] = ag;
                if (dst < a2.Length) a2[dst] = ab;
                if (dst < a3.Length) a3[dst] = br;
                if (dst < a4.Length) a4[dst] = bg;
                if (dst < a5.Length) a5[dst] = bb;
                if (dst < a6.Length) a6[dst] = c;
            }
        }

        void CopyOcclusion(IReadOnlyList<Vector4> occlusionProbes, int sourceStart, int destStart, int count)
        {
            if (count == 0) return;
            m_Version++;
            var array = ProbeArray(s_ProbesOcclusionId, count);
            for (int i = 0; i < count && destStart + i < array.Length; i++) array[destStart + i] = occlusionProbes[sourceStart + i];
        }

        public void CopySHCoefficientArraysFrom(List<SphericalHarmonicsL2> lightProbes)
        {
            if (lightProbes == null) throw new ArgumentNullException(nameof(lightProbes));
            CopySHCoefficientArraysFrom(lightProbes, 0, 0, lightProbes.Count);
        }

        public void CopySHCoefficientArraysFrom(SphericalHarmonicsL2[] lightProbes)
        {
            if (lightProbes == null) throw new ArgumentNullException(nameof(lightProbes));
            CopySHCoefficientArraysFrom(lightProbes, 0, 0, lightProbes.Length);
        }

        public void CopySHCoefficientArraysFrom(List<SphericalHarmonicsL2> lightProbes, int sourceStart, int destStart, int count)
        {
            if (lightProbes == null) throw new ArgumentNullException(nameof(lightProbes));
            CheckProbeCopy(lightProbes.Count, sourceStart, destStart, count);
            CopySH(lightProbes, sourceStart, destStart, count);
        }

        public void CopySHCoefficientArraysFrom(SphericalHarmonicsL2[] lightProbes, int sourceStart, int destStart, int count)
        {
            if (lightProbes == null) throw new ArgumentNullException(nameof(lightProbes));
            CheckProbeCopy(lightProbes.Length, sourceStart, destStart, count);
            CopySH(lightProbes, sourceStart, destStart, count);
        }

        public void CopyProbeOcclusionArrayFrom(List<Vector4> occlusionProbes)
        {
            if (occlusionProbes == null) throw new ArgumentNullException(nameof(occlusionProbes));
            CopyProbeOcclusionArrayFrom(occlusionProbes, 0, 0, occlusionProbes.Count);
        }

        public void CopyProbeOcclusionArrayFrom(Vector4[] occlusionProbes)
        {
            if (occlusionProbes == null) throw new ArgumentNullException(nameof(occlusionProbes));
            CopyProbeOcclusionArrayFrom(occlusionProbes, 0, 0, occlusionProbes.Length);
        }

        public void CopyProbeOcclusionArrayFrom(List<Vector4> occlusionProbes, int sourceStart, int destStart, int count)
        {
            if (occlusionProbes == null) throw new ArgumentNullException(nameof(occlusionProbes));
            CheckProbeCopy(occlusionProbes.Count, sourceStart, destStart, count);
            CopyOcclusion(occlusionProbes, sourceStart, destStart, count);
        }

        public void CopyProbeOcclusionArrayFrom(Vector4[] occlusionProbes, int sourceStart, int destStart, int count)
        {
            if (occlusionProbes == null) throw new ArgumentNullException(nameof(occlusionProbes));
            CheckProbeCopy(occlusionProbes.Length, sourceStart, destStart, count);
            CopyOcclusion(occlusionProbes, sourceStart, destStart, count);
        }
    }

    /// <summary>The project's sorting layers (ProjectSettings/TagManager.asset `m_SortingLayers`).</summary>
    public partial struct SortingLayer
    {
        int m_Id;

        public delegate void LayerCallback(SortingLayer layer);
        public static LayerCallback onLayerAdded;
        public static LayerCallback onLayerRemoved;
        /// <summary>Called when the project's sorting layers change in the Editor's settings; nothing
        /// sets it at run time (measured: tests/projects/runtimeapis sorting_layer.on_layer_changed).</summary>
        internal static LayerChangedCallback onLayerChanged;
        internal delegate void LayerChangedCallback();

        internal static readonly List<(string Name, int Id, bool Locked)> s_Layers = new List<(string, int, bool)> { ("Default", 0, false) };

        internal static void AddProjectLayer(string name, int id, bool locked = false) =>
            s_Layers.Add((id == 0 && Compat.TagManagerScalarLayoutMeasured ? "Default" : name, id, locked));

        public int id => m_Id;
        public string name => IDToName(m_Id);
        public int value => GetLayerValueFromID(m_Id);

        public static SortingLayer[] layers
        {
            get
            {
                var result = new SortingLayer[s_Layers.Count];
                for (int i = 0; i < result.Length; i++) result[i].m_Id = s_Layers[i].Id;
                return result;
            }
        }

        public static int GetLayerValueFromID(int id)
        {
            if (id == 0) return 0;
            // Asked for every draw: no delegates.
            int defaultIndex = -1, index = -1;
            for (int i = 0; i < s_Layers.Count; i++)
            {
                int layer = s_Layers[i].Id;
                if (layer == 0 && defaultIndex < 0) defaultIndex = i;
                if (layer == id && index < 0) index = i;
            }
            return index < 0 ? 0 : index - defaultIndex;
        }

        public static int GetLayerValueFromName(string name) => GetLayerValueFromID(NameToID(name));

        public static int NameToID(string name)
        {
            foreach (var l in s_Layers) if (l.Name == name) return l.Id;
            return 0;
        }

        public static string IDToName(int id)
        {
            foreach (var l in s_Layers) if (l.Id == id) return l.Name;
            return "<unknown layer>";
        }

        public static bool IsValid(int id) => s_Layers.Exists(l => l.Id == id);
    }

    public enum ReceiveGI
    {
        Lightmaps = 1,
        LightProbes = 2,
    }
}

namespace Unbound.Runtime
{
    internal static class RenderRegistry
    {
        /// <summary>The enabled renderers in the order they were turned on (draws that tie on every
        /// sort key keep it: measured, tests/projects/builtinrp sort_priority_none, the sprite
        /// made later is drawn over the earlier one).</summary>
        internal static readonly OrderedRenderers Renderers = new OrderedRenderers();
    }

    /// <summary>A set that enumerates in insertion order.</summary>
    internal sealed class OrderedRenderers : IEnumerable<UnityEngine.Renderer>
    {
        readonly List<UnityEngine.Renderer> m_Items = new List<UnityEngine.Renderer>();
        readonly Dictionary<UnityEngine.Renderer, int> m_Index = new Dictionary<UnityEngine.Renderer, int>();
        readonly List<UnityEngine.SpriteMask> m_SpriteMasks = new List<UnityEngine.SpriteMask>();
        int m_Holes;
        int m_Generation;
        int m_SlotLayoutEpoch;
        int m_NativeSlotCount;
        bool m_NativeDesynced;

        internal int Count => m_Index.Count;
        internal int Generation => m_Generation;
        internal int SlotLayoutEpoch => m_SlotLayoutEpoch;
        internal int SlotCapacity => m_Items.Count;
        internal List<UnityEngine.SpriteMask> SpriteMasks => m_SpriteMasks;
        internal int SpriteMaskCount => m_SpriteMasks.Count;

        internal UnityEngine.Renderer SlotAt(int slot) =>
            (uint)slot < (uint)m_Items.Count ? m_Items[slot] : null;

        internal void MarkNativeDesynced()
        {
            m_SlotLayoutEpoch++;
            m_NativeSlotCount = 0;
            if (m_Items.Count > 0) m_NativeDesynced = true;
            for (int i = 0; i < m_Items.Count; i++)
                if (m_Items[i] is { } r) { r.m_NativeRenderSlot = -1; r.m_DynamicListIndex = -1; r.m_MeshListIndex = -1; r.m_GpuDrivenListIndex = -1; }
        }

        internal bool EnsureNativeSynced()
        {
            if (!RenderWorldNative.HasNative) return false;
            if (!m_NativeDesynced)
            {
                if (m_NativeSlotCount != m_Items.Count
                    || (m_Items.Count > 0 && m_Items[m_Items.Count - 1] is { } tail && tail.m_NativeRenderSlot != m_Items.Count - 1))
                {
                    m_NativeDesynced = true;
                }
                else
                {
                    return true;
                }
            }
            // Rebuild native table once if any renderers were added before native installation
            // or if a test fixture mutated m_Items directly via reflection.
            if (m_Enumerating == 0 && m_Holes > 0) CompactManagedOnly();
            RenderWorldNative.ResetAll();
            for (int i = 0; i < m_Items.Count; i++)
            {
                var r = m_Items[i];
                if (r != null) RenderWorldNative.RegisterRenderer(r, i);
                else
                {
                    // Preserve tombstone alignment if enumerating.
                    uint slot = RenderWorldNative.RegisterTombstone();
                    _ = slot;
                }
            }
            m_NativeSlotCount = m_Items.Count;
            m_NativeDesynced = false;
            m_SlotLayoutEpoch++;
            UnityEngine.Renderer.s_AnyStateVersion++;
            return true;
        }

        internal bool Contains(UnityEngine.Renderer renderer) => m_Index.ContainsKey(renderer);

        /// <summary>A renderer's place in the order (larger: turned on later); -1 when absent.</summary>
        internal int IndexOf(UnityEngine.Renderer renderer) => m_Index.TryGetValue(renderer, out int i) ? i : -1;

        internal bool Add(UnityEngine.Renderer renderer)
        {
            if (m_Index.ContainsKey(renderer)) return false;
            m_Generation++;
            int slot = m_Items.Count;
            m_Index[renderer] = slot;
            m_Items.Add(renderer);
            if (renderer is UnityEngine.SpriteMask spriteMask) m_SpriteMasks.Add(spriteMask);
            if (RenderWorldNative.HasNative && !m_NativeDesynced && m_NativeSlotCount == slot)
            {
                if (RenderWorldNative.RegisterRenderer(renderer, slot) == slot)
                    m_NativeSlotCount = slot + 1;
                else
                    m_NativeDesynced = true;
            }
            else
            {
                m_NativeDesynced = true;
            }
            return true;
        }

        internal bool Remove(UnityEngine.Renderer renderer)
        {
            if (!m_Index.Remove(renderer, out int at)) return false;
            m_Generation++;
            m_Items[at] = null;
            if (renderer is UnityEngine.SpriteMask spriteMask) m_SpriteMasks.Remove(spriteMask);
            if (RenderWorldNative.HasNative && !m_NativeDesynced && m_NativeSlotCount == m_Items.Count && renderer.m_NativeRenderSlot == at)
            {
                RenderWorldNative.UnregisterRenderer(renderer);
            }
            else
            {
                renderer.m_NativeRenderSlot = -1;
                m_NativeDesynced = true;
            }
            if (++m_Holes > 64 && m_Holes > m_Items.Count / 2 && m_Enumerating == 0) Compact();
            return true;
        }

        int m_Enumerating;

        void CompactManagedOnly()
        {
            int to = 0;
            for (int i = 0; i < m_Items.Count; i++)
            {
                var r = m_Items[i];
                if (r is null) continue;
                m_Items[to] = r;
                m_Index[r] = to;
                to++;
            }
            m_Items.RemoveRange(to, m_Items.Count - to);
            m_Holes = 0;
            m_SlotLayoutEpoch++;
        }

        internal void CompactNowForTests()
        {
            if (m_Enumerating == 0) Compact();
        }

        void Compact()
        {
            CompactManagedOnly();
            UnityEngine.Renderer.s_AnyStateVersion++;
            if (RenderWorldNative.HasNative && !m_NativeDesynced)
            {
                RenderWorldNative.CompactRenderers(m_Items);
                m_NativeSlotCount = m_Items.Count;
            }
            else
            {
                m_NativeDesynced = true;
            }
        }

        public Enumerator GetEnumerator() => new Enumerator(this);

        IEnumerator<UnityEngine.Renderer> IEnumerable<UnityEngine.Renderer>.GetEnumerator() => GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        /// <summary>Enumerates a snapshot of the count when it starts; renderers added meanwhile
        /// are left for the next pass, removed ones are skipped (the set is not compacted while
        /// it is enumerated). A struct, so the per-frame loops over every renderer allocate
        /// nothing.</summary>
        internal struct Enumerator : IEnumerator<UnityEngine.Renderer>
        {
            readonly OrderedRenderers m_Set;
            int m_Count, m_Next;
            bool m_Started, m_Done;
            UnityEngine.Renderer m_Current;

            internal Enumerator(OrderedRenderers set)
            {
                m_Set = set;
                m_Count = m_Next = 0;
                m_Started = m_Done = false;
                m_Current = null;
            }

            public UnityEngine.Renderer Current => m_Current;

            object System.Collections.IEnumerator.Current => m_Current;

            public bool MoveNext()
            {
                if (m_Done) return false;
                var items = m_Set.m_Items;
                if (!m_Started)
                {
                    m_Started = true;
                    m_Count = items.Count;
                    m_Set.m_Enumerating++;
                }
                while (m_Next < m_Count && m_Next < items.Count)
                {
                    var r = items[m_Next++];
                    if (r is not null)
                    {
                        m_Current = r;
                        return true;
                    }
                }
                Dispose();
                return false;
            }

            public void Dispose()
            {
                if (m_Started && !m_Done) m_Set.m_Enumerating--;
                m_Done = true;
                m_Current = null;
            }

            public void Reset() => throw new NotSupportedException();
        }
    }
}

namespace UnityEngine.Rendering
{
    public partial struct ReflectionProbeBlendInfo
    {
        public ReflectionProbe probe;
        public float weight;
    }
}
