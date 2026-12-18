using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unbound.Runtime;
using UnityEngine.Rendering;

namespace UnityEngine
{
    /// <summary>Vertices, attributes and submesh indices. The data lives here; the renderer gets a copy
    /// when the mesh changed.</summary>
    [global::UnityEngine.@ExcludeFromPresetAttribute] [ClassId(43)]
    public sealed partial class Mesh : Object
    {
        internal Vector3[] m_Vertices = Array.Empty<Vector3>();
        internal Vector3[] m_Normals;
        internal Vector4[] m_Tangents;
        internal Color32[] m_Colors;
        /// <summary>Eight uv channels, stored with four components; dimension tracked per channel.</summary>
        internal readonly Vector4[][] m_UVs = new Vector4[8][];
        internal readonly int[] m_UVDimensions = new int[8];
        internal readonly List<SubMesh> m_SubMeshes = new List<SubMesh> { new SubMesh() };
        internal BoneWeight[] m_BoneWeights;
        Bounds m_Bounds;
        internal int m_BoundsVersion;
        internal bool m_UsedByMeshFilter;
        ulong m_NativeHandle;
        Unbound.Runtime.GpuHandleLease m_NativeLease;
        internal ulong m_Handle
        {
            get => m_NativeHandle;
            set
            {
                if (m_NativeHandle != value)
                {
                    m_NativeHandle = value;
                    m_NativeLease = Unbound.Runtime.GpuHandleLease.Update(
                        m_NativeLease, value, Unbound.Runtime.GpuHandleKind.Mesh);
                }
            }
        }
        internal static int s_AnyVersion;
        internal int m_ContentVersion;
        internal bool m_Dirty = true;
        int m_FullUploadedVertexCount = -1;
        bool m_DeformedOnlyDirty;

        // Retained native skinning source handle (owned by this Mesh, synced lazily on m_DeformVersion).
        internal ulong m_NativeSkinSourceId;
        int m_NativeSkinSourceDeformVersion = -1;
        long m_NativeSkinSourceResetEpoch = -1;

        // Non-owning reference to the active native deformed output buffer produced by SkinnedMeshRenderer.
        // While m_NativeSkinReadbackPending is true, Sync() uploads directly from Rust with zero C# copies;
        // any CPU readback lazily hydrates m_Vertices / m_Normals / m_Tangents via EnsureNativeSkinReadback().
        internal ulong m_NativeSkinOutputId;
        internal bool m_NativeSkinReadbackPending;
        int m_NativeSkinVertexCount;
        bool m_NativeSkinHasNormals;
        bool m_NativeSkinHasTangents;

        internal ulong SyncNativeSkinSource()
        {
            EnsureModelLoaded();
            if (!SkinningNative.HasRetained) return 0;
            long epoch = SkinningNative.RetainedResetEpoch;
            if (m_NativeSkinSourceId != 0
                && m_NativeSkinSourceDeformVersion == m_DeformVersion
                && m_NativeSkinSourceResetEpoch == epoch)
            {
                return m_NativeSkinSourceId;
            }
            ulong existing = m_NativeSkinSourceResetEpoch == epoch ? m_NativeSkinSourceId : 0;
            ulong updated = SkinningNative.UpsertSource(existing, this);
            if (updated != 0)
            {
                m_NativeSkinSourceId = updated;
                m_NativeSkinSourceDeformVersion = m_DeformVersion;
                m_NativeSkinSourceResetEpoch = epoch;
            }
            return updated;
        }

        internal void EnsureNativeSkinReadback()
        {
            if (!m_NativeSkinReadbackPending) return;
            m_NativeSkinReadbackPending = false;
            ulong outputId = m_NativeSkinOutputId;
            int vc = m_NativeSkinVertexCount;
            if (outputId == 0) return;
            if (vc <= 0)
            {
                m_Vertices = Array.Empty<Vector3>();
                m_Normals = m_NativeSkinHasNormals ? Array.Empty<Vector3>() : null;
                m_Tangents = m_NativeSkinHasTangents ? Array.Empty<Vector4>() : null;
                return;
            }
            if (m_Vertices == null || m_Vertices.Length != vc) m_Vertices = new Vector3[vc];
            if (m_NativeSkinHasNormals)
            {
                if (m_Normals == null || m_Normals.Length != vc) m_Normals = new Vector3[vc];
            }
            else m_Normals = null;
            if (m_NativeSkinHasTangents)
            {
                if (m_Tangents == null || m_Tangents.Length != vc) m_Tangents = new Vector4[vc];
            }
            else m_Tangents = null;
            SkinningNative.TryReadbackOutput(
                outputId, vc, m_NativeSkinHasNormals, m_NativeSkinHasTangents,
                m_Vertices, m_Normals, m_Tangents, out _);
        }

        /// <summary>Copies non-deformed vertex attributes (colors and UV0..UV7, plus any packed
        /// formats for them) from <paramref name="source"/> into this deformed skin mesh and
        /// forces a full GPU vertex upload on the next <see cref="Sync"/>.</summary>
        internal void SyncStaticAttributesFrom(Mesh source)
        {
            source.EnsureModelLoaded();
            m_Colors = CopyOf(source.m_Colors, m_Colors, reuse: true);
            for (int i = 0; i < 8; i++)
            {
                m_UVs[i] = CopyOf(source.m_UVs[i], m_UVs[i], reuse: true);
                m_UVDimensions[i] = source.m_UVDimensions[i];
            }
            Array.Copy(source.m_UVMetrics, m_UVMetrics, m_UVMetrics.Length);
            CopyStaticPackedChannelsFrom(source);
            SyncStaticLayoutFrom(source);
            m_StaticAttributesVersion++;
            m_ContentVersion++;
            m_Dirty = true;
            m_DeformedOnlyDirty = false;
            m_GraphicsBuffersDirty = true;
            m_GraphicsVerticesDirty = true;
        }

        void SyncStaticLayoutFrom(Mesh source)
        {
            if (m_Layout == null && source.m_Layout == null) return;
            Span<VertexAttributeDescriptor> own = stackalloc VertexAttributeDescriptor[MaxVertexAttributes];
            int ownCount = FillLayout(own);
            Span<VertexAttributeDescriptor> src = stackalloc VertexAttributeDescriptor[MaxVertexAttributes];
            int srcCount = source.FillLayout(src);
            Span<VertexAttributeDescriptor> merged = stackalloc VertexAttributeDescriptor[MaxVertexAttributes];
            int mergedCount = 0;
            for (var attr = VertexAttribute.Position; attr <= VertexAttribute.BlendIndices; attr++)
            {
                bool isStatic = attr >= VertexAttribute.Color && attr <= VertexAttribute.TexCoord7;
                if (isStatic)
                {
                    for (int i = 0; i < srcCount; i++)
                        if (src[i].attribute == attr) { merged[mergedCount++] = src[i]; break; }
                }
                else
                {
                    for (int i = 0; i < ownCount; i++)
                        if (own[i].attribute == attr) { merged[mergedCount++] = own[i]; break; }
                }
            }
            m_Layout = mergedCount > 0 ? merged.Slice(0, mergedCount).ToArray() : null;
        }

        void CopyStaticPackedChannelsFrom(Mesh source)
        {
            const int firstStatic = (int)VertexAttribute.Color;
            const int lastStatic = (int)VertexAttribute.TexCoord7;
            if (source.m_PackedChannels == null)
            {
                if (m_PackedChannels != null)
                {
                    for (int i = firstStatic; i <= lastStatic; i++)
                        m_PackedChannels[i] = null;
                }
                return;
            }
            for (int i = firstStatic; i <= lastStatic; i++)
                CopyPackedChannelFrom(source, (VertexAttribute)i);
        }

        internal void MarkIndicesDirtyForFullUpload()
        {
            m_ContentVersion++;
            m_Dirty = true;
            m_DeformedOnlyDirty = false;
        }
        /// <summary>How many times changes were sent: what a mesh made from this one checks.</summary>
        internal int m_SyncVersion;
        /// <summary>Where the last upload put each submesh's indices in the renderer's list:
        /// submesh i's are from entry i to entry i + 1 (see <see cref="UploadedIndexRange"/>).</summary>
        uint[] m_UploadedStarts;
        int m_UploadedStartsCount;
        /// <summary>Changes whenever the positions or normals are set, also into the arrays the
        /// mesh already has (<see cref="AdoptVertices"/>): caches of them compare it, not only
        /// the arrays.</summary>
        internal int m_PositionsVersion;
        /// <summary>Changes whenever submesh indices or topology change, including in-place writes
        /// into reused index arrays.</summary>
        internal int m_IndicesVersion;
        /// <summary>Changes whenever non-deformed vertex attributes (colors, UV0..UV7, or raw
        /// vertex buffer params/data) change so <see cref="SkinnedMeshRenderer"/> propagates
        /// runtime <c>sharedMesh.SetUVs</c> / <c>colors</c> updates into its deformed mesh.</summary>
        internal int m_StaticAttributesVersion;
        /// <summary>Changes whenever vertex data, bone weights, or blend shapes change so cached
        /// deformed meshes (e.g. SkinnedMeshRenderer) know when the source mesh was edited.</summary>
        internal int m_DeformVersion;
        /// <summary>Whether scripts may read the data (the renderer and the engine's own systems
        /// always can).</summary>
        bool m_IsReadable = true;
        /// <summary>Reads by the engine's own systems (<see cref="EngineReads"/>) in progress on
        /// this thread.</summary>
        [ThreadStatic] static int s_EngineReads;
        IndexFormat m_IndexFormat = IndexFormat.UInt16;

        internal sealed class SubMesh
        {
            internal int[] Indices = Array.Empty<int>();
            /// <summary>Stashed array from Clear() for exact-length reuse on rebuild.</summary>
            internal int[] CachedIndices;
            /// <summary>Index count while the mesh is deferred (Indices stays empty until loaded).</summary>
            internal int DeferredIndexCount;
            /// <summary>Active index count when written via multi-submesh streaming; -1 uses IndexCount.</summary>
            internal int StreamIndexCount = -1;
            internal int IndexCount => Indices.Length != 0 ? Indices.Length : DeferredIndexCount;
            internal MeshTopology Topology = MeshTopology.Triangles;
            internal int BaseVertex;
            /// <summary>Where the submesh's range starts in the index buffer (SetSubMesh); -1: after
            /// the submeshes before it.</summary>
            internal int IndexStart = -1;
            /// <summary>The bounds of the vertices the indices reach, and their range.</summary>
            internal Bounds Bounds;
            internal int FirstVertex, VertexCount;

            /// <summary>The submesh's vertex range and bounds; <paramref name="bounds"/> false: the
            /// bounds are none (positions in a format bounds are not computed from);
            /// <paramref name="keepBounds"/>: the bounds stay as they were, only the range is measured
            /// (SetTriangles and SetIndices without calculateBounds: tests/projects/scenesave
            /// mesh-bounds setTrianglesNoBounds, setIndicesNoBounds).</summary>
            internal void Measure(Vector3[] vertices, bool bounds = true, bool keepBounds = false)
            {
                var kept = Bounds;
                if (Indices.Length == 0)
                {
                    Bounds = default;
                    FirstVertex = VertexCount = 0;
                    return;
                }
                int min = int.MaxValue, max = int.MinValue;
                Vector3 lo = Vector3.positiveInfinity, hi = Vector3.negativeInfinity;
                foreach (var i in Indices)
                {
                    int v = i + BaseVertex;
                    if (v < 0 || v >= vertices.Length) continue;
                    min = Math.Min(min, v);
                    max = Math.Max(max, v);
                    lo = Vector3.Min(lo, vertices[v]);
                    hi = Vector3.Max(hi, vertices[v]);
                }
                if (min > max)
                {
                    Bounds = default;
                    FirstVertex = VertexCount = 0;
                    return;
                }
                Bounds = keepBounds ? kept : bounds ? BoundsOf(lo, hi) : default;
                FirstVertex = min;
                VertexCount = max - min + 1;
            }
        }

        internal int m_InstanceOwnerId;

        public Mesh()
        {
            CheckMainThreadCreation("Internal_Create");
            m_Name = "";
        }

        internal Object CloneObject()
        {
            var m = new Mesh();
            m.CopyGeometryFrom(this);
            m.m_IsReadable = m_IsReadable;
            return m;
        }

        /// <summary>Takes a copy of another mesh's data (what CanvasRenderer.SetMesh keeps).</summary>
        internal void CopyGeometryFrom(Mesh source) => CopyGeometryFrom(source, reuseArrays: false);

        /// <summary>The source's geometry as this mesh's own copy. With <paramref name="reuseArrays"/>
        /// (a mesh no one else holds arrays or submeshes of), an array or submesh list the size of
        /// the source's is copied into instead of made anew.</summary>
        internal void CopyGeometryFrom(Mesh source, bool reuseArrays)
        {
            if (ReferenceEquals(this, source)) return;
            source.EnsureModelLoaded();
            m_DeferredModel = false;
            m_ModelGuid = null;
            m_DeferredVertexCount = 0;
            m_DeferredChannels = 0;
            m_Vertices = CopyOf(source.m_Vertices, m_Vertices, reuseArrays);
            m_Normals = CopyOf(source.m_Normals, m_Normals, reuseArrays);
            m_Tangents = CopyOf(source.m_Tangents, m_Tangents, reuseArrays);
            m_Colors = CopyOf(source.m_Colors, m_Colors, reuseArrays);
            m_PositionsVersion++;
            m_IndicesVersion++;
            m_StaticAttributesVersion++;
            for (int i = 0; i < 8; i++)
            {
                m_UVs[i] = CopyOf(source.m_UVs[i], m_UVs[i], reuseArrays);
                m_UVDimensions[i] = source.m_UVDimensions[i];
            }
            Array.Copy(source.m_UVMetrics, m_UVMetrics, m_UVMetrics.Length);
            if (reuseArrays && m_SubMeshes.Count == source.m_SubMeshes.Count)
            {
                for (int i = 0; i < m_SubMeshes.Count; i++)
                {
                    var s = source.m_SubMeshes[i];
                    var d = m_SubMeshes[i];
                    d.Indices = CopyOf(s.Indices, d.Indices, reuse: true);
                    (d.Topology, d.BaseVertex, d.IndexStart, d.Bounds, d.FirstVertex, d.VertexCount) =
                        (s.Topology, s.BaseVertex, s.IndexStart, s.Bounds, s.FirstVertex, s.VertexCount);
                }
            }
            else
            {
                m_SubMeshes.Clear();
                foreach (var s in source.m_SubMeshes)
                    m_SubMeshes.Add(new SubMesh { Indices = (int[])s.Indices.Clone(), Topology = s.Topology, BaseVertex = s.BaseVertex, IndexStart = s.IndexStart, Bounds = s.Bounds, FirstVertex = s.FirstVertex, VertexCount = s.VertexCount });
            }
            m_UnmeasuredSkinBoundsMutation = source.m_UnmeasuredSkinBoundsMutation;
            m_Layout = (VertexAttributeDescriptor[])source.m_Layout?.Clone();
            m_HasPositionChannel = source.m_HasPositionChannel;
            m_IndexBuffer = (int[])source.m_IndexBuffer?.Clone();
            m_BoneWeights = (BoneWeight[])source.m_BoneWeights?.Clone();
            CopyRuntimeBoneWeights(source);
            CopyBindposesFrom(source);
            m_BoneNameHashes = (uint[])source.m_BoneNameHashes?.Clone();
            m_RootBoneNameHash = source.m_RootBoneNameHash;
            m_Bounds = source.m_Bounds;
            MarkBoundsChanged();
            m_IndexFormat = source.m_IndexFormat;
            CopyPackedChannels(source);
            CopyBlendShapesFrom(source);
            Changed();
        }

        static T[] CopyOf<T>(T[] source, T[] into, bool reuse)
        {
            if (source == null) return null;
            if (reuse && into != null && into.Length == source.Length && !ReferenceEquals(into, source))
            {
                Array.Copy(source, into, source.Length);
                return into;
            }
            return (T[])source.Clone();
        }

        /// <summary>Resources.UnloadAsset of a mesh asset (UnloadUnusedAssets keeps meshes: it
        /// cannot load one back lazily): it takes the
        /// data its file holds again (<paramref name="saved"/>, a copy read from it), readability
        /// included; its renderer handle stays, so the saved geometry is uploaded at its next use.
        /// The object stays the same one (as measured for materials; meshes are unmeasured).</summary>
        internal void RevertTo(Mesh saved)
        {
            if (saved.m_DeferredModel)
            {
                RevertToDeferred(saved);
                return;
            }
            CopyGeometryFrom(saved);
            m_IsReadable = saved.m_IsReadable;
        }

        // Stashed channel arrays from Clear() so dynamic meshes that clear and refill with the same
        // vertex/index count reuse their backing arrays without allocating.
        Vector3[] m_CachedVertices;
        Vector3[] m_CachedNormals;
        Vector4[] m_CachedTangents;
        Color32[] m_CachedColors;
        Vector4[][] m_CachedUVs;
        List<SubMesh> m_SpareSubMeshes;
        bool m_HasStreamedSubMeshCounts;

        void Changed(bool vertices = true, bool indices = true)
        {
            // An edit through the API makes the arrays the mesh again (not a streamed prefix).
            m_StreamVertexCount = m_StreamIndexCount = -1;
            if (m_HasStreamedSubMeshCounts)
            {
                m_HasStreamedSubMeshCounts = false;
                for (int i = 0; i < m_SubMeshes.Count; i++) m_SubMeshes[i].StreamIndexCount = -1;
            }
            m_ContentVersion++;
            m_Dirty = true; m_DeformedOnlyDirty = false; m_GraphicsBuffersDirty = true;
            if (vertices) m_NativeSkinReadbackPending = false;
            if (m_UsedByMeshFilter) s_AnyVersion++;
            m_GraphicsVerticesDirty |= vertices; m_GraphicsDirtyIndices |= indices;
            if (vertices) m_DeformVersion++;
            if (!m_LoadingModel) ObjectDispatch.Changed(this);
            // An edit of an asset is an Editor change, saved by SaveAssets: of one made this session,
            // of one read from its file and of a model's mesh (matches the Unity 6000.0.71f1 Editor,
            // tests/projects/scenesave engine-assets richEdit, native-saves mesh.dirty,
            // model.dirtyVertices). Reading the mesh or loading a model's geometry is no edit.
            if (IsPersistentAsset && !m_Reading && !m_LoadingModel
                && (Compat.ReadAssetSavesMeasured || EditorHooks.Current.CreatedThisSession(this)))
                EditorHooks.Current.SetDirty(this);
        }

        public bool isReadable => m_IsReadable;

        /// <summary>The compression an asset saved from the mesh uses (MeshUtility.SetMeshCompression; 0 = Off).</summary>
        internal int m_MeshCompression;

        /// <summary>A script's read of a mesh that is not readable: an error naming
        /// <paramref name="what"/>, and nothing read (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/meshreadable; Mesh.isReadable: a mesh without Read/Write has no
        /// CPU-addressable data for scripts). The engine's own systems still read it.</summary>
        bool Readable(string what)
        {
            if (ScriptsCanRead) return true;
            Debug.LogError(NotReadable(what, name));
            return false;
        }

        /// <summary>Whether a script may read or combine the mesh's data now: a readable mesh, a
        /// read by the engine's own systems, or any mesh outside Play mode (Mesh.isReadable, 6000.0:
        /// "Access is always allowed in the Unity Editor outside of the game and rendering loop";
        /// the refusals are measured in Play mode only, tests/projects/meshreadable; Edit mode's
        /// [ExecuteAlways] updates are unmeasured and allowed).</summary>
        internal bool ScriptsCanRead => m_IsReadable || s_EngineReads > 0 || !Application.IsPlayingRuntime;

        /// <summary>A script's call of a method that computes from the data (RecalculateNormals,
        /// RecalculateBounds, RecalculateTangents) on a mesh it cannot read: the Editor's error, and
        /// the mesh left as it is (tests/projects/meshreadable `write.*.Recalculate*`).</summary>
        bool CanCall(string method)
        {
            if (ScriptsCanRead) return true;
            Debug.LogError($"Not allowed to call {method}() on mesh '{name}'");
            return false;
        }

        /// <summary>The Editor's text for a refused read of <paramref name="what"/>.</summary>
        internal static string NotReadable(string what, string meshName) =>
            $"Not allowed to access {what} on mesh '{meshName}' (isReadable is false; Read/Write must be enabled in import settings)";

        /// <summary>A scope in which the engine's own systems (collider cooking, navigation mesh
        /// building, cloth, baking) read meshes through Mesh's script API, readable or not, as
        /// Unity's do (a MeshCollider of a mesh without Read/Write collides:
        /// tests/projects/meshreadable `*.colliderHit`).</summary>
        internal static EngineReadScope EngineReads()
        {
            s_EngineReads++;
            return default;
        }

        internal readonly struct EngineReadScope : IDisposable
        {
            public void Dispose() => s_EngineReads--;
        }
        public int vertexCount => m_DeferredModel
            ? m_DeferredVertexCount
            : (m_NativeSkinReadbackPending ? m_NativeSkinVertexCount : m_Vertices.Length);
        /// <summary>Changing the format sets subMeshCount to one and clears the index buffer
        /// (documented, 6000.0 Mesh.indexFormat). Assigning the current format is not a change and
        /// keeps the indices (Unity's handling of it is unmeasured).</summary>
        public IndexFormat indexFormat
        {
            get => m_IndexFormat;
            set
            {
                if (value == m_IndexFormat) return;
                EnsureModelLoaded();
                m_IndexFormat = value;
                m_SubMeshes.Clear();
                m_SubMeshes.Add(new SubMesh());
                m_IndexBuffer = null;
                m_IndicesVersion++;
                Changed(false);
            }
        }
        public MeshTopology GetTopology(int submesh)
        {
            if (submesh >= 0 && submesh < m_SubMeshes.Count) return m_SubMeshes[submesh].Topology;
            Debug.LogError("Failed getting topology. Submesh index is out of bounds.", this);
            return MeshTopology.Triangles;
        }

        public int subMeshCount
        {
            get => m_SubMeshes.Count;
            set
            {
                if (value < 0)
                {
                    Debug.LogError("subMeshCount can't be set to negative value");
                    return;
                }
                EnsureModelLoaded();
                while (m_SubMeshes.Count < value) m_SubMeshes.Add(new SubMesh());
                while (m_SubMeshes.Count > value) m_SubMeshes.RemoveAt(m_SubMeshes.Count - 1);
                m_IndicesVersion++;
                Changed(false);
            }
        }

        internal static int s_BoundsRevision;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        void MarkBoundsChanged(bool invalidateDynamicSync = true)
        {
            m_BoundsVersion++;
            if (m_UsedByMeshFilter) s_BoundsRevision++;
            if (invalidateDynamicSync) Unbound.Runtime.RenderWorldNative.InvalidateDynamicSync();
        }

        public Bounds bounds
        {
            get => m_Bounds;
            set { m_Bounds = value; MarkBoundsChanged(); }
        }

        // ------------------------------------------------------------------ vertices

        /// <summary>Direct read-only access to the mesh's vertex positions for engine systems
        /// (e.g. scene picking and vertex snapping) without enforcing <see cref="isReadable"/>
        /// or cloning.</summary>
        internal Vector3[] EngineVertices()
        {
            EnsureModelLoaded();
            return m_Vertices;
        }

        static T[] ReuseOrAllocate<T>(T[] current, ref T[] cached, int length)
        {
            if (length == 0) return Array.Empty<T>();
            if (current != null && current.Length == length) return current;
            if (cached != null && cached.Length == length)
            {
                var reused = cached;
                cached = null;
                return reused;
            }
            return new T[length];
        }

        public Vector3[] vertices
        {
            get
            {
                if (!Readable("vertices")) return Array.Empty<Vector3>();
                EnsureModelLoaded();
                return (Vector3[])m_Vertices.Clone();
            }
            set => SetVerticesSpan(value == null ? ReadOnlySpan<Vector3>.Empty : value.AsSpan());
        }

        void SetVerticesSpan(ReadOnlySpan<Vector3> value)
        {
            MainThreadCheck.Check("get_canAccess");
            // Fewer vertices than the indices reference (null counts as none): an error, and the
            // mesh keeps everything it had (6000.0.71f1, tests/projects/blendshapes misuse
            // "vertices change"; the macOS Editor, outside a committed reference: the vertices
            // setter and SetVertices alike, whatever the submeshes' topology, their base vertex
            // added). Only a shorter array needs the indices read: indices set without
            // validation (MeshUpdateFlags.DontValidateIndices) past the current vertices are not
            // checked against a longer array (unmeasured).
            // Refused on a mesh scripts cannot read, with the read's error, as every channel and
            // index setter is (matches the Unity 6000.0.71f1 Editor, tests/projects/meshreadable
            // `set.lockedVertices`, `write.*`).
            if (!Readable("vertices")) return;
            EnsureModelLoaded();
            int length = value.Length;
            if (length < m_Vertices.Length && HighestIndexedVertex() >= length)
            {
                Debug.LogError("Mesh.vertices is too small. The supplied vertex array has less vertices than are referenced by the triangles array.");
                return;
            }
            var dst = ReuseOrAllocate(m_Vertices, ref m_CachedVertices, length);
            if (length > 0) value.CopyTo(dst);
            AdoptVertices(dst, scriptSet: true);
        }

        /// <summary>The highest vertex the submeshes' indices reach (their base vertex added), -1
        /// without indices.</summary>
        int HighestIndexedVertex()
        {
            int highest = -1;
            foreach (var s in m_SubMeshes)
                foreach (int i in s.Indices)
                    highest = Math.Max(highest, i + s.BaseVertex);
            return highest;
        }

        /// <summary>Mesh.vertices with an array the mesh keeps as it is (not a copy): the caller
        /// no longer changes it, or sets it again after every change.</summary>
        /// <param name="scriptSet">Set through Mesh.vertices or SetVertices: the mesh's bounds are made
        /// again only when the vertex count changes, else they stay as they were (matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/scenesave mesh-bounds verticesOnly, verticesSameCount,
        /// verticesMoreCount, boundsAssignedVertices; a smaller count is unmeasured and handled the same),
        /// the sub-meshes' with them; the engine's own
        /// writes always make the mesh's again.</param>
        internal void AdoptVertices(Vector3[] value, bool scriptSet = false)
        {
            EnsureModelLoaded();
            bool resized = m_Vertices.Length != value.Length;
            m_Vertices = value;
            if (resized) InvalidateBlendShapeBuffers();
            m_HasPositionChannel = true;
            m_PositionsVersion++;
            if (m_Layout != null && !LayoutHas(VertexAttribute.Position))
            {
                Array.Resize(ref m_Layout, m_Layout.Length + 1);
                m_Layout[m_Layout.Length - 1] = new VertexAttributeDescriptor(VertexAttribute.Position);
            }
            // Unity 6000.0 Mesh.vertices documents that existing vertex attributes resize
            // with the positions. Null channels stay absent; UV dimensions stay unchanged.
            int count = m_Vertices.Length;
            ResizeVertexChannel(ref m_Normals, count, ref m_CachedNormals);
            ResizeVertexChannel(ref m_Tangents, count, ref m_CachedTangents);
            ResizeVertexChannel(ref m_Colors, count, ref m_CachedColors);
            if (resized) ChangeBoneWeightVertexCount(count);
            ResizeVertexChannel(ref m_BoneWeights, count);
            for (int channel = 0; channel < m_UVs.Length; channel++)
            {
                if (m_CachedUVs != null) ResizeVertexChannel(ref m_UVs[channel], count, ref m_CachedUVs[channel]);
                else ResizeVertexChannel(ref m_UVs[channel], count);
            }
            if (!scriptSet || resized) UpdateBounds();
            // A script's new vertex count measures the sub-meshes again too (mesh-bounds verticesMoreCount).
            if (scriptSet && resized)
                foreach (var s in m_SubMeshes) s.Measure(m_Vertices, BoundsFromPositions);
            InvalidatePackedChannel(VertexAttribute.Position);
            ResizePackedChannels(count);
            Changed(indices: false);
        }

        /// <summary>Updates deformed positions, optional normals/tangents, and precomputed bounds in
        /// a single pass without repeating bounds computation or triggering multiple change notifications.</summary>
        internal void AdoptDeformedGeometry(Vector3[] positions, Vector3[] normals, Vector4[] tangents, Bounds bounds)
        {
            EnsureModelLoaded();
            bool resized = m_Vertices.Length != positions.Length;
            bool canPartial = !resized && !m_Dirty && m_FullUploadedVertexCount == positions.Length && positions.Length > 0;
            m_Vertices = positions;
            m_Normals = normals;
            m_Tangents = tangents;
            if (resized)
            {
                InvalidateBlendShapeBuffers();
                int count = positions.Length;
                ResizeVertexChannel(ref m_Colors, count, ref m_CachedColors);
                ChangeBoneWeightVertexCount(count);
                ResizeVertexChannel(ref m_BoneWeights, count);
                for (int channel = 0; channel < m_UVs.Length; channel++)
                {
                    if (m_CachedUVs != null) ResizeVertexChannel(ref m_UVs[channel], count, ref m_CachedUVs[channel]);
                    else ResizeVertexChannel(ref m_UVs[channel], count);
                }
                ResizePackedChannels(count);
            }
            m_HasPositionChannel = true;
            m_PositionsVersion++;
            if (m_Layout != null && !LayoutHas(VertexAttribute.Position))
            {
                Array.Resize(ref m_Layout, m_Layout.Length + 1);
                m_Layout[m_Layout.Length - 1] = new VertexAttributeDescriptor(VertexAttribute.Position);
            }
            m_Bounds = bounds;
            MarkBoundsChanged(invalidateDynamicSync: m_UsedByMeshFilter);
            InvalidatePackedChannel(VertexAttribute.Position);
            if (normals != null || m_PackedChannels?[(int)VertexAttribute.Normal] != null)
                InvalidatePackedChannel(VertexAttribute.Normal);
            if (tangents != null || m_PackedChannels?[(int)VertexAttribute.Tangent] != null)
                InvalidatePackedChannel(VertexAttribute.Tangent);
            Changed(indices: false);
            m_DeformedOnlyDirty = canPartial;
        }

        /// <summary>Records a natively deformed skinning output without copying vertices back into
        /// managed C# arrays. <see cref="Sync"/> uploads directly from native memory when the mesh
        /// already has its static channels uploaded; CPU reads lazily hydrate via
        /// <see cref="EnsureNativeSkinReadback"/>.</summary>
        internal void AdoptNativeDeformedGeometry(ulong outputId, int vertexCount, bool hasNormals, bool hasTangents, Bounds bounds)
        {
            if (m_DeferredModel) EnsureModelLoaded();
            int prevCount = m_NativeSkinReadbackPending ? m_NativeSkinVertexCount : m_Vertices.Length;
            bool resized = prevCount != vertexCount;
            bool canPartial = !resized && !m_Dirty && m_FullUploadedVertexCount == vertexCount && vertexCount > 0;
            if (resized)
            {
                InvalidateBlendShapeBuffers();
                ResizeVertexChannel(ref m_Colors, vertexCount, ref m_CachedColors);
                ChangeBoneWeightVertexCount(vertexCount);
                ResizeVertexChannel(ref m_BoneWeights, vertexCount);
                for (int channel = 0; channel < m_UVs.Length; channel++)
                {
                    if (m_CachedUVs != null) ResizeVertexChannel(ref m_UVs[channel], vertexCount, ref m_CachedUVs[channel]);
                    else ResizeVertexChannel(ref m_UVs[channel], vertexCount);
                }
                ResizePackedChannels(vertexCount);
            }
            m_HasPositionChannel = true;
            m_PositionsVersion++;
            if (m_Layout != null && !LayoutHas(VertexAttribute.Position))
            {
                Array.Resize(ref m_Layout, m_Layout.Length + 1);
                m_Layout[m_Layout.Length - 1] = new VertexAttributeDescriptor(VertexAttribute.Position);
            }
            m_Bounds = bounds;
            MarkBoundsChanged(invalidateDynamicSync: m_UsedByMeshFilter);
            InvalidatePackedChannel(VertexAttribute.Position);
            if (hasNormals || m_PackedChannels?[(int)VertexAttribute.Normal] != null)
                InvalidatePackedChannel(VertexAttribute.Normal);
            if (hasTangents || m_PackedChannels?[(int)VertexAttribute.Tangent] != null)
                InvalidatePackedChannel(VertexAttribute.Tangent);
            Changed(indices: false);
            m_NativeSkinOutputId = outputId;
            m_NativeSkinVertexCount = vertexCount;
            m_NativeSkinHasNormals = hasNormals;
            m_NativeSkinHasTangents = hasTangents;
            m_NativeSkinReadbackPending = true;
            m_DeformedOnlyDirty = canPartial;
        }

        /// <summary>Reuses or allocates this mesh's position, normal, or tangent backing arrays for
        /// <see cref="SkinnedMeshRenderer.BakeMesh(Mesh, bool)"/> without per-call clones.</summary>
        internal Vector3[] PrepareBakeVertices(int length) => ReuseOrAllocate(m_Vertices, ref m_CachedVertices, length);
        internal Vector3[] PrepareBakeNormals(int length) => ReuseOrAllocate(m_Normals, ref m_CachedNormals, length);
        internal Vector4[] PrepareBakeTangents(int length) => ReuseOrAllocate(m_Tangents, ref m_CachedTangents, length);

        /// <summary>Copies UV0 from <paramref name="source"/> as 2D coordinates (matching <c>mesh.uv = source.uv</c>)
        /// without allocating a temporary <see cref="Vector2"/> array.</summary>
        internal void CopyUV0ForBake(Mesh source)
        {
            var src = source.m_UVs[0];
            if (src == null || src.Length == 0)
            {
                SetUVsSpan(0, ReadOnlySpan<Vector2>.Empty);
                return;
            }
            if (!PrepareUVChannel(0, src.Length, 2, out var dst)) return;
            for (int i = 0; i < src.Length; i++)
            {
                var v = src[i];
                dst[i] = new Vector4(v.x, v.y, 0f, 0f);
            }
            Changed(indices: false);
        }

        /// <summary>Copies colors from <paramref name="source"/> as float colors (matching <c>mesh.colors = source.colors</c>,
        /// including HDR values) without allocating a temporary <see cref="Color"/> array.</summary>
        internal void CopyColorsForBake(Mesh source)
        {
            if (source.m_Colors == null || source.m_Colors.Length == 0)
            {
                SetColorsFloatSpan(ReadOnlySpan<Color>.Empty);
                return;
            }
            var render = source.RenderColors();
            SetColorsFloatSpan(MemoryMarshal.Cast<Vector4, Color>(render.AsSpan(0, source.m_Colors.Length)));
        }

        /// <summary>Copies triangle submeshes from <paramref name="source"/> (applying each submesh's baseVertex,
        /// leaving non-triangle submeshes empty) without allocating temporary index arrays.</summary>
        internal void CopyTriangleSubMeshesForBake(Mesh source)
        {
            int count = source.m_SubMeshes.Count;
            subMeshCount = count;
            for (int s = 0; s < count; s++)
            {
                var srcSub = source.m_SubMeshes[s];
                if (srcSub.Topology != MeshTopology.Triangles || srcSub.Indices.Length == 0)
                {
                    SetIndicesSpan(s, ReadOnlySpan<int>.Empty, MeshTopology.Triangles, calculateBounds: true, baseVertex: 0);
                    continue;
                }
                if (srcSub.BaseVertex == 0)
                {
                    SetIndicesSpan(s, srcSub.Indices.AsSpan(), MeshTopology.Triangles, calculateBounds: true, baseVertex: 0);
                    continue;
                }
                SetIndicesWithOffset(s, srcSub.Indices.AsSpan(), srcSub.BaseVertex);
            }
        }

        void SetIndicesWithOffset(int submesh, ReadOnlySpan<int> indices, int sourceBaseVertex)
        {
            EnsureModelLoaded();
            if (!AcceptsIndices(indices, MeshTopology.Triangles, sourceBaseVertex)) return;
            var s = m_SubMeshes[submesh];
            s.DeferredIndexCount = 0;
            s.StreamIndexCount = -1;
            var dst = ReuseOrAllocate(s.Indices, ref s.CachedIndices, indices.Length);
            for (int i = 0; i < indices.Length; i++) dst[i] = indices[i] + sourceBaseVertex;
            FinishSetIndices(s, dst, MeshTopology.Triangles, calculateBounds: true, baseVertex: 0);
        }

        static void ResizeVertexChannel<T>(ref T[] channel, int count)
        {
            if (channel != null && channel.Length != count) Array.Resize(ref channel, count);
        }

        static void ResizeVertexChannel<T>(ref T[] channel, int count, ref T[] cached)
        {
            if (channel == null || channel.Length == count) return;
            if (channel.Length == 0 && cached != null && cached.Length == count)
            {
                var reused = cached;
                cached = null;
                Array.Clear(reused, 0, count);
                channel = reused;
                return;
            }
            Array.Resize(ref channel, count);
        }

        public Vector3[] normals
        {
            get
            {
                if (!Readable("normals")) return Array.Empty<Vector3>();
                EnsureModelLoaded();
                return m_Normals != null ? (Vector3[])m_Normals.Clone() : Array.Empty<Vector3>();
            }
            set => SetNormalsSpan(value == null ? ReadOnlySpan<Vector3>.Empty : value.AsSpan());
        }

        void SetNormalsSpan(ReadOnlySpan<Vector3> value)
        {
            if (!Readable("normals")) return;
            EnsureModelLoaded();
            if (value.Length == 0) { AdoptNormals(null); return; }
            if (value.Length != m_Vertices.Length)
            {
                Debug.LogError("Mesh.normals is out of bounds. The supplied array needs to be the same size as the Mesh.vertices array.");
                AdoptNormals(null);
                return;
            }
            var dst = ReuseOrAllocate(m_Normals, ref m_CachedNormals, value.Length);
            value.CopyTo(dst);
            AdoptNormals(dst);
        }

        /// <summary>Mesh.normals with a checked array the mesh keeps (see <see cref="AdoptVertices"/>).</summary>
        internal void AdoptNormals(Vector3[] value)
        {
            EnsureModelLoaded();
            m_Normals = value; m_PositionsVersion++; InvalidatePackedChannel(VertexAttribute.Normal); Changed(indices: false);
        }

        public Vector4[] tangents
        {
            get
            {
                if (!Readable("tangents")) return Array.Empty<Vector4>();
                EnsureModelLoaded();
                return m_Tangents != null ? (Vector4[])m_Tangents.Clone() : Array.Empty<Vector4>();
            }
            set => SetTangentsSpan(value == null ? ReadOnlySpan<Vector4>.Empty : value.AsSpan());
        }

        void SetTangentsSpan(ReadOnlySpan<Vector4> value)
        {
            if (!Readable("tangents")) return;
            EnsureModelLoaded();
            if (value.Length == 0) { AdoptTangents(null); return; }
            if (value.Length != m_Vertices.Length)
            {
                Debug.LogError("Mesh.tangents is out of bounds. The supplied array needs to be the same size as the Mesh.vertices array.");
                AdoptTangents(null);
                return;
            }
            var dst = ReuseOrAllocate(m_Tangents, ref m_CachedTangents, value.Length);
            value.CopyTo(dst);
            AdoptTangents(dst);
        }

        /// <summary>Mesh.tangents with a checked array the mesh keeps (see <see cref="AdoptVertices"/>).</summary>
        internal void AdoptTangents(Vector4[] value)
        {
            EnsureModelLoaded();
            m_Tangents = value; InvalidatePackedChannel(VertexAttribute.Tangent); Changed(indices: false);
        }

        public Color[] colors
        {
            get
            {
                if (!Readable("colors")) return Array.Empty<Color>();
                EnsureModelLoaded();
                if (m_Colors == null) return Array.Empty<Color>();
                var result = new Color[m_Colors.Length];
                var colors = RenderColors();
                for (int i = 0; i < result.Length; i++) result[i] = colors[i];
                return result;
            }
            set => SetColorsFloatSpan(value == null ? ReadOnlySpan<Color>.Empty : value.AsSpan());
        }

        void SetColorsFloatSpan(ReadOnlySpan<Color> value)
        {
            if (!Readable("colors")) return;
            EnsureModelLoaded();
            if (value.Length == 0)
            {
                m_Colors = null;
                InvalidatePackedChannel(VertexAttribute.Color);
                m_PositionsVersion++;
                m_StaticAttributesVersion++;
                Changed(indices: false);
                return;
            }
            if (value.Length != m_Vertices.Length)
            {
                Debug.LogError("Mesh.colors is out of bounds. The supplied array needs to be the same size as the Mesh.vertices array.");
                m_Colors = null;
                InvalidatePackedChannel(VertexAttribute.Color);
                m_PositionsVersion++;
                m_StaticAttributesVersion++;
                Changed(indices: false);
                return;
            }
            var dst = ReuseOrAllocate(m_Colors, ref m_CachedColors, value.Length);
            for (int i = 0; i < value.Length; i++) dst[i] = value[i];
            m_Colors = dst;
            KeepFloatColors(value);
            m_PositionsVersion++;
            m_StaticAttributesVersion++;
            Changed(indices: false);
        }

        public Color32[] colors32
        {
            get
            {
                if (!Readable("colors")) return Array.Empty<Color32>();
                EnsureModelLoaded();
                return m_Colors != null ? (Color32[])m_Colors.Clone() : Array.Empty<Color32>();
            }
            set => SetColors32Span(value == null ? ReadOnlySpan<Color32>.Empty : value.AsSpan());
        }

        void SetColors32Span(ReadOnlySpan<Color32> value)
        {
            if (!Readable("colors")) return;
            EnsureModelLoaded();
            if (value.Length == 0)
            {
                m_Colors = null;
                InvalidatePackedChannel(VertexAttribute.Color);
                SetColorFormat(VertexAttributeFormat.UNorm8);
                m_PositionsVersion++;
                m_StaticAttributesVersion++;
                Changed(indices: false);
                return;
            }
            if (value.Length != m_Vertices.Length)
            {
                Debug.LogError("Mesh.colors32 is out of bounds. The supplied array needs to be the same size as the Mesh.vertices array.");
                m_Colors = null;
                InvalidatePackedChannel(VertexAttribute.Color);
                SetColorFormat(VertexAttributeFormat.UNorm8);
                m_PositionsVersion++;
                m_StaticAttributesVersion++;
                Changed(indices: false);
                return;
            }
            var dst = ReuseOrAllocate(m_Colors, ref m_CachedColors, value.Length);
            value.CopyTo(dst);
            m_Colors = dst;
            InvalidatePackedChannel(VertexAttribute.Color);
            SetColorFormat(VertexAttributeFormat.UNorm8);
            m_PositionsVersion++;
            m_StaticAttributesVersion++;
            Changed(indices: false);
        }

        T[] Checked<T>(T[] value, string what)
        {
            if (value == null || value.Length == 0) return null;
            if (value.Length != m_Vertices.Length)
            {
                Debug.LogError($"Mesh.{what} is out of bounds. The supplied array needs to be the same size as the Mesh.vertices array.");
                return null;
            }
            return (T[])value.Clone();
        }

        public Vector2[] uv { get => GetUV2(0); set => SetUV2(0, value); }
        public Vector2[] uv2 { get => GetUV2(1); set => SetUV2(1, value); }
        public Vector2[] uv3 { get => GetUV2(2); set => SetUV2(2, value); }
        public Vector2[] uv4 { get => GetUV2(3); set => SetUV2(3, value); }
        public Vector2[] uv5 { get => GetUV2(4); set => SetUV2(4, value); }
        public Vector2[] uv6 { get => GetUV2(5); set => SetUV2(5, value); }
        public Vector2[] uv7 { get => GetUV2(6); set => SetUV2(6, value); }
        public Vector2[] uv8 { get => GetUV2(7); set => SetUV2(7, value); }

        /// <summary>A UV channel's name in the read errors (uv, uv2 ... uv8).</summary>
        static readonly string[] s_UVNames = { "uv", "uv2", "uv3", "uv4", "uv5", "uv6", "uv7", "uv8" };

        Vector2[] GetUV2(int channel)
        {
            if (!Readable(s_UVNames[channel])) return Array.Empty<Vector2>();
            EnsureModelLoaded();
            var src = m_UVs[channel];
            if (src == null) return Array.Empty<Vector2>();
            var r = new Vector2[src.Length];
            for (int i = 0; i < r.Length; i++) r[i] = src[i];
            return r;
        }

        void SetUV2(int channel, Vector2[] value) =>
            SetUVsSpan(channel, value == null ? ReadOnlySpan<Vector2>.Empty : value.AsSpan());

        static ReadOnlySpan<T> SliceSpan<T>(List<T> values, int start, int length)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            CheckRange(values.Count, start, length);
            return CollectionsMarshal.AsSpan(values).Slice(start, length);
        }

        static ReadOnlySpan<T> SliceSpan<T>(T[] values, int start, int length)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            CheckRange(values.Length, start, length);
            return values.AsSpan(start, length);
        }

        public void SetVertices(List<Vector3> inVertices) => SetVerticesSpan(inVertices == null ? ReadOnlySpan<Vector3>.Empty : CollectionsMarshal.AsSpan(inVertices));
        public void SetVertices(Vector3[] inVertices) => SetVerticesSpan(inVertices == null ? ReadOnlySpan<Vector3>.Empty : inVertices.AsSpan());
        public void SetVertices(List<Vector3> inVertices, int start, int length, [Internal.DefaultValue("MeshUpdateFlags.Default")] MeshUpdateFlags flags) =>
            SetVerticesSpan(SliceSpan(inVertices, start, length));
        public void SetVertices(Vector3[] inVertices, int start, int length, [Internal.DefaultValue("MeshUpdateFlags.Default")] MeshUpdateFlags flags) =>
            SetVerticesSpan(SliceSpan(inVertices, start, length));

        public void GetVertices(List<Vector3> vertices)
        {
            vertices.Clear();
            if (!Readable("vertices")) return;
            EnsureModelLoaded();
            vertices.AddRange(m_Vertices);
        }

        public void SetNormals(List<Vector3> inNormals) => SetNormalsSpan(inNormals == null ? ReadOnlySpan<Vector3>.Empty : CollectionsMarshal.AsSpan(inNormals));
        public void SetNormals(Vector3[] inNormals) => SetNormalsSpan(inNormals == null ? ReadOnlySpan<Vector3>.Empty : inNormals.AsSpan());
        public void SetNormals(List<Vector3> inNormals, int start, int length, MeshUpdateFlags flags) => SetNormalsSpan(SliceSpan(inNormals, start, length));
        public void SetNormals(Vector3[] inNormals, int start, int length, MeshUpdateFlags flags) => SetNormalsSpan(SliceSpan(inNormals, start, length));

        public void GetNormals(List<Vector3> normals)
        {
            normals.Clear();
            if (!Readable("normals")) return;
            EnsureModelLoaded();
            if (m_Normals != null) normals.AddRange(m_Normals);
        }

        public void SetTangents(List<Vector4> inTangents) => SetTangentsSpan(inTangents == null ? ReadOnlySpan<Vector4>.Empty : CollectionsMarshal.AsSpan(inTangents));
        public void SetTangents(Vector4[] inTangents) => SetTangentsSpan(inTangents == null ? ReadOnlySpan<Vector4>.Empty : inTangents.AsSpan());
        public void SetTangents(List<Vector4> inTangents, int start, int length, MeshUpdateFlags flags) => SetTangentsSpan(SliceSpan(inTangents, start, length));
        public void SetTangents(Vector4[] inTangents, int start, int length, MeshUpdateFlags flags) => SetTangentsSpan(SliceSpan(inTangents, start, length));

        public void GetTangents(List<Vector4> tangents)
        {
            tangents.Clear();
            if (!Readable("tangents")) return;
            EnsureModelLoaded();
            if (m_Tangents != null) tangents.AddRange(m_Tangents);
        }

        // A null list or array is an empty one: the channel is cleared
        // (tests/projects/apierrors `mesh.set_colors_null`).
        public void SetColors(List<Color> inColors) => SetColorsFloatSpan(inColors == null ? ReadOnlySpan<Color>.Empty : CollectionsMarshal.AsSpan(inColors));
        public void SetColors(Color[] inColors) => SetColorsFloatSpan(inColors == null ? ReadOnlySpan<Color>.Empty : inColors.AsSpan());
        public void SetColors(List<Color32> inColors) => SetColors32Span(inColors == null ? ReadOnlySpan<Color32>.Empty : CollectionsMarshal.AsSpan(inColors));
        public void SetColors(Color32[] inColors) => SetColors32Span(inColors == null ? ReadOnlySpan<Color32>.Empty : inColors.AsSpan());
        public void SetColors(List<Color> inColors, int start, int length, MeshUpdateFlags flags) => SetColorsFloatSpan(SliceSpan(inColors, start, length));
        public void SetColors(Color[] inColors, int start, int length, MeshUpdateFlags flags) => SetColorsFloatSpan(SliceSpan(inColors, start, length));
        public void SetColors(List<Color32> inColors, int start, int length, MeshUpdateFlags flags) => SetColors32Span(SliceSpan(inColors, start, length));
        public void SetColors(Color32[] inColors, int start, int length, MeshUpdateFlags flags) => SetColors32Span(SliceSpan(inColors, start, length));

        public void GetColors(List<Color> colors)
        {
            colors.Clear();
            if (!Readable("colors")) return;
            EnsureModelLoaded();
            if (m_Colors == null) return;
            var render = RenderColors();
            if (colors.Capacity < m_Colors.Length) colors.Capacity = m_Colors.Length;
            for (int i = 0; i < m_Colors.Length; i++) colors.Add(render[i]);
        }

        public void GetColors(List<Color32> colors)
        {
            colors.Clear();
            if (!Readable("colors")) return;
            EnsureModelLoaded();
            if (m_Colors != null) colors.AddRange(m_Colors);
        }

        const string InvalidUVChannel = "The uv index is invalid. Must be in the range 0 to 7.";

        static bool IsUVChannel(int channel) => channel >= 0 && channel <= 7;

        /// <summary>The array setters' channel check (the release's reference assemblies throw
        /// where the list setters log).</summary>
        static int CheckedUVChannel(int channel) =>
            IsUVChannel(channel) ? channel : throw new ArgumentOutOfRangeException("uvIndex", channel, InvalidUVChannel);

        internal void SetUVsNoCopy(int channel, Vector4[] values, int dimension) => SetUVsInternal(channel, values, dimension);

        bool PrepareUVChannel(int channel, int length, int dimension, out Vector4[] dst)
        {
            dst = null;
            if (!IsUVChannel(channel))
            {
                Debug.LogError(InvalidUVChannel);
                return false;
            }
            if (!Readable(s_UVNames[channel])) return false;
            EnsureModelLoaded();
            if (length == 0)
            {
                InvalidatePackedChannel(VertexAttribute.TexCoord0 + channel);
                m_UVs[channel] = null;
                m_UVDimensions[channel] = 0;
                m_StaticAttributesVersion++;
                Changed(indices: false);
                return false;
            }
            if (length != m_Vertices.Length)
            {
                Debug.LogError("Mesh.uv is out of bounds. The supplied array needs to be the same size as the Mesh.vertices array.");
                return false;
            }
            var current = m_UVs[channel];
            if (current != null && current.Length == length)
            {
                dst = current;
            }
            else if (m_CachedUVs != null && m_CachedUVs[channel] != null && m_CachedUVs[channel].Length == length)
            {
                dst = m_CachedUVs[channel];
                m_CachedUVs[channel] = null;
            }
            else
            {
                dst = new Vector4[length];
            }
            InvalidatePackedChannel(VertexAttribute.TexCoord0 + channel);
            m_UVs[channel] = dst;
            m_UVDimensions[channel] = dimension;
            m_StaticAttributesVersion++;
            return true;
        }

        void SetUVsSpan(int channel, ReadOnlySpan<float> values)
        {
            if (!PrepareUVChannel(channel, values.Length, 2, out var dst)) return;
            for (int i = 0; i < values.Length; i++) dst[i] = new Vector4(values[i], 0f, 0f, 0f);
            Changed(indices: false);
        }

        void SetUVsSpan(int channel, ReadOnlySpan<Vector2> values)
        {
            if (!PrepareUVChannel(channel, values.Length, 2, out var dst)) return;
            for (int i = 0; i < values.Length; i++) dst[i] = values[i];
            Changed(indices: false);
        }

        void SetUVsSpan(int channel, ReadOnlySpan<Vector3> values)
        {
            if (!PrepareUVChannel(channel, values.Length, 3, out var dst)) return;
            for (int i = 0; i < values.Length; i++) dst[i] = values[i];
            Changed(indices: false);
        }

        void SetUVsSpan(int channel, ReadOnlySpan<Vector4> values)
        {
            if (!PrepareUVChannel(channel, values.Length, 4, out var dst)) return;
            values.CopyTo(dst);
            Changed(indices: false);
        }

        void SetUVsInternal(int channel, Vector4[] values, int dimension)
        {
            if (!IsUVChannel(channel))
            {
                Debug.LogError(InvalidUVChannel);
                return;
            }
            if (!Readable(s_UVNames[channel])) return;
            EnsureModelLoaded();
            if (values == null || values.Length == 0)
            {
                InvalidatePackedChannel(VertexAttribute.TexCoord0 + channel);
                m_UVs[channel] = null;
                m_UVDimensions[channel] = 0;
                m_StaticAttributesVersion++;
                Changed(indices: false);
                return;
            }
            if (values.Length != m_Vertices.Length)
            {
                Debug.LogError("Mesh.uv is out of bounds. The supplied array needs to be the same size as the Mesh.vertices array.");
                return;
            }
            InvalidatePackedChannel(VertexAttribute.TexCoord0 + channel);
            m_UVs[channel] = values;
            m_UVDimensions[channel] = dimension;
            m_StaticAttributesVersion++;
            Changed(indices: false);
        }

        public void SetUVs(int channel, List<Vector2> uvs) => SetUVsSpan(channel, uvs == null ? ReadOnlySpan<Vector2>.Empty : CollectionsMarshal.AsSpan(uvs));
        public void SetUVs(int channel, List<Vector3> uvs) => SetUVsSpan(channel, uvs == null ? ReadOnlySpan<Vector3>.Empty : CollectionsMarshal.AsSpan(uvs));
        public void SetUVs(int channel, List<Vector4> uvs) => SetUVsSpan(channel, uvs == null ? ReadOnlySpan<Vector4>.Empty : CollectionsMarshal.AsSpan(uvs));
        public void SetUVs(int channel, Vector2[] uvs) => SetUVsSpan(CheckedUVChannel(channel), uvs == null ? ReadOnlySpan<Vector2>.Empty : uvs.AsSpan());
        public void SetUVs(int channel, Vector3[] uvs) => SetUVsSpan(CheckedUVChannel(channel), uvs == null ? ReadOnlySpan<Vector3>.Empty : uvs.AsSpan());
        public void SetUVs(int channel, Vector4[] uvs) => SetUVsSpan(CheckedUVChannel(channel), uvs == null ? ReadOnlySpan<Vector4>.Empty : uvs.AsSpan());
        public void SetUVs(int channel, List<Vector2> uvs, int start, int length, MeshUpdateFlags flags) => SetUVsSpan(channel, SliceSpan(uvs, start, length));
        public void SetUVs(int channel, List<Vector3> uvs, int start, int length, MeshUpdateFlags flags) => SetUVsSpan(channel, SliceSpan(uvs, start, length));
        public void SetUVs(int channel, List<Vector4> uvs, int start, int length, MeshUpdateFlags flags) => SetUVsSpan(channel, SliceSpan(uvs, start, length));
        public void SetUVs(int channel, Vector2[] uvs, int start, int length, MeshUpdateFlags flags) => SetUVsSpan(CheckedUVChannel(channel), SliceSpan(uvs, start, length));
        public void SetUVs(int channel, Vector3[] uvs, int start, int length, MeshUpdateFlags flags) => SetUVsSpan(CheckedUVChannel(channel), SliceSpan(uvs, start, length));
        public void SetUVs(int channel, Vector4[] uvs, int start, int length, MeshUpdateFlags flags) => SetUVsSpan(CheckedUVChannel(channel), SliceSpan(uvs, start, length));

        /// <summary>The list getters' checks, as the release's reference assemblies make them.</summary>
        Vector4[] UVsFor(int channel, object uvs)
        {
            if (uvs == null) throw new ArgumentNullException(nameof(uvs), "The result uvs list cannot be null.");
            if (!IsUVChannel(channel)) throw new IndexOutOfRangeException(InvalidUVChannel);
            if (!Readable(s_UVNames[channel])) return null;
            EnsureModelLoaded();
            return m_UVs[channel];
        }

        public void GetUVs(int channel, List<Vector2> uvs)
        {
            var values = UVsFor(channel, uvs);
            uvs.Clear();
            if (values != null) foreach (var v in values) uvs.Add(v);
        }

        public void GetUVs(int channel, List<Vector3> uvs)
        {
            var values = UVsFor(channel, uvs);
            uvs.Clear();
            if (values != null) foreach (var v in values) uvs.Add(v);
        }

        public void GetUVs(int channel, List<Vector4> uvs)
        {
            var values = UVsFor(channel, uvs);
            uvs.Clear();
            if (values != null) uvs.AddRange(values);
        }

        // ------------------------------------------------------------------ indices

        public int[] triangles
        {
            get
            {
                if (!Readable(TrianglesOrIndices)) return Array.Empty<int>();
                EnsureModelLoaded();
                var all = new List<int>();
                foreach (var s in m_SubMeshes)
                    if (s.Topology == MeshTopology.Triangles)
                        foreach (var i in s.Indices) all.Add(i + s.BaseVertex);
                return all.ToArray();
            }
            set
            {
                // The mesh becomes one submesh even when the triangles are then refused
                // (tests/projects/apierrors `mesh.triangles_not_multiple_submeshes`), unless scripts
                // cannot write it at all (tests/projects/meshreadable `write.*.triangles`).
                if (!Readable(TrianglesOrIndices)) return;
                EnsureModelLoaded();
                subMeshCount = 1;
                SetTriangles(value, 0);
            }
        }

        public int[] GetTriangles(int submesh) => GetTriangles(submesh, true);

        /// <summary>The read errors' name of index reads.</summary>
        const string TrianglesOrIndices = "triangles/indices";

        public int[] GetTriangles(int submesh, [Internal.DefaultValue("true")] bool applyBaseVertex)
        {
            if (!CanAccessSubmesh(submesh, triangles: true) || !Readable(TrianglesOrIndices) || !TriangleTopology(submesh)) return Array.Empty<int>();
            return TrianglesOf(submesh, applyBaseVertex);
        }

        /// <summary>GetTriangles of a sub-mesh of lines or points: an error, and no triangles
        /// (matches the Unity 6000.0.71f1 Editor for the list getter, tests/projects/meshreadable
        /// `write.readableScripted.SetIndices`; the array getter takes the same rule, unmeasured).</summary>
        bool TriangleTopology(int submesh)
        {
            if (m_SubMeshes[submesh].Topology == MeshTopology.Triangles) return true;
            Debug.LogError("Failed getting triangles. Submesh topology is lines or points.", this);
            return false;
        }

        /// <summary>A sub-mesh's triangles, readable or not (the list getters read them so:
        /// tests/projects/meshreadable `*.GetTrianglesList`).</summary>
        int[] TrianglesOf(int submesh, bool applyBaseVertex)
        {
            EnsureModelLoaded();
            var s = m_SubMeshes[submesh];
            if (s.Topology != MeshTopology.Triangles) return Array.Empty<int>();
            var r = (int[])s.Indices.Clone();
            if (applyBaseVertex && s.BaseVertex != 0) for (int i = 0; i < r.Length; i++) r[i] += s.BaseVertex;
            return r;
        }

        public void GetTriangles(List<int> triangles, int submesh) => GetTriangles(triangles, submesh, true);

        public void GetTriangles(List<int> triangles, int submesh, [Internal.DefaultValue("true")] bool applyBaseVertex)
        {
            if (triangles == null) throw new ArgumentNullException(nameof(triangles), "The result triangles list cannot be null.");
            CheckSubmesh(submesh);
            triangles.Clear();
            if (!TriangleTopology(submesh)) return;
            EnsureModelLoaded();
            AppendSubMeshIndices(triangles, m_SubMeshes[submesh], applyBaseVertex);
        }

        public int[] GetIndices(int submesh) => GetIndices(submesh, true);

        public int[] GetIndices(int submesh, [Internal.DefaultValue("true")] bool applyBaseVertex)
        {
            if (!CanAccessSubmesh(submesh, triangles: false) || !Readable(TrianglesOrIndices)) return Array.Empty<int>();
            return IndicesOf(submesh, applyBaseVertex);
        }

        /// <summary>A sub-mesh's indices, readable or not (`*.GetIndicesList`).</summary>
        int[] IndicesOf(int submesh, bool applyBaseVertex)
        {
            EnsureModelLoaded();
            var s = m_SubMeshes[submesh];
            var r = (int[])s.Indices.Clone();
            if (applyBaseVertex && s.BaseVertex != 0) for (int i = 0; i < r.Length; i++) r[i] += s.BaseVertex;
            return r;
        }

        public void GetIndices(List<int> indices, int submesh) => GetIndices(indices, submesh, true);

        public void GetIndices(List<int> indices, int submesh, [Internal.DefaultValue("true")] bool applyBaseVertex)
        {
            if (indices == null) throw new ArgumentNullException(nameof(indices), "The result indices list cannot be null.");
            CheckSubmesh(submesh);
            indices.Clear();
            EnsureModelLoaded();
            AppendSubMeshIndices(indices, m_SubMeshes[submesh], applyBaseVertex);
        }

        static void AppendSubMeshIndices(List<int> target, SubMesh submesh, bool applyBaseVertex)
        {
            var src = submesh.Indices;
            if (src.Length == 0) return;
            int baseVertex = applyBaseVertex ? submesh.BaseVertex : 0;
            if (baseVertex == 0)
            {
                target.AddRange(src);
                return;
            }
            if (target.Capacity < src.Length) target.Capacity = src.Length;
            for (int i = 0; i < src.Length; i++) target.Add(src[i] + baseVertex);
        }

        public uint GetIndexStart(int submesh)
        {
            CheckSubmesh(submesh);
            if (m_SubMeshes[submesh].IndexStart >= 0) return (uint)m_SubMeshes[submesh].IndexStart;
            uint start = 0;
            for (int i = 0; i < submesh; i++) start += (uint)m_SubMeshes[i].IndexCount;
            return start;
        }

        public uint GetIndexCount(int submesh)
        {
            CheckSubmesh(submesh);
            return (uint)m_SubMeshes[submesh].IndexCount;
        }

        public uint GetBaseVertex(int submesh)
        {
            CheckSubmesh(submesh);
            return (uint)m_SubMeshes[submesh].BaseVertex;
        }

        // The submesh checks of the index accessors, as the release's reference assemblies make
        // them: the array getters and the setters log and do nothing, the others throw.
        const string SubmeshOutOfRange = "Specified sub mesh is out of range. Must be greater or equal to 0 and less than subMeshCount.";

        void CheckSubmesh(int submesh)
        {
            if (submesh < 0 || submesh >= m_SubMeshes.Count) throw new IndexOutOfRangeException(SubmeshOutOfRange);
        }

        bool CanAccessSubmesh(int submesh, bool triangles)
        {
            if (submesh >= 0 && submesh < m_SubMeshes.Count) return true;
            Debug.LogError(triangles ? "Failed getting triangles. Submesh index is out of bounds." : "Failed getting indices. Submesh index is out of bounds.", this);
            return false;
        }

        /// <summary>The engine's checks of indices being set: whole triangles, and vertices the
        /// mesh has (tests/projects/apierrors `mesh.triangles_*`, `mesh.set_indices_bad_count`).</summary>
        bool AcceptsIndices(ReadOnlySpan<int> indices, MeshTopology topology, int baseVertex)
        {
            if (topology == MeshTopology.Triangles && indices.Length % 3 != 0)
            {
                Debug.LogError("Failed setting triangles. The number of supplied triangle indices must be a multiple of 3.");
                return false;
            }
            for (int k = 0; k < indices.Length; k++)
            {
                int v = indices[k] + baseVertex;
                if (v < 0 || v >= m_Vertices.Length)
                {
                    Debug.LogError($"Failed setting triangles. Some indices are referencing out of bounds vertices. IndexCount: {indices.Length}, VertexCount: {m_Vertices.Length}");
                    return false;
                }
            }
            return true;
        }

        bool AcceptsIndices(ReadOnlySpan<ushort> indices, MeshTopology topology, int baseVertex)
        {
            if (topology == MeshTopology.Triangles && indices.Length % 3 != 0)
            {
                Debug.LogError("Failed setting triangles. The number of supplied triangle indices must be a multiple of 3.");
                return false;
            }
            for (int k = 0; k < indices.Length; k++)
            {
                int v = indices[k] + baseVertex;
                if (v < 0 || v >= m_Vertices.Length)
                {
                    Debug.LogError($"Failed setting triangles. Some indices are referencing out of bounds vertices. IndexCount: {indices.Length}, VertexCount: {m_Vertices.Length}");
                    return false;
                }
            }
            return true;
        }

        public void SetTriangles(int[] triangles, int submesh) => SetTriangles(triangles, submesh, true, 0);
        public void SetTriangles(int[] triangles, int submesh, [Internal.DefaultValue("true")] bool calculateBounds) => SetTriangles(triangles, submesh, calculateBounds, 0);

        public void SetTriangles(int[] triangles, int submesh, [Internal.DefaultValue("true")] bool calculateBounds, [Internal.DefaultValue("0")] int baseVertex)
        {
            if (!CanAccessSubmesh(submesh, triangles: true) || !Readable(TrianglesOrIndices)) return;
            if (triangles == null) throw new ArgumentNullException(nameof(triangles), "indices can't be null");
            SetIndicesSpan(submesh, triangles.AsSpan(), MeshTopology.Triangles, calculateBounds, baseVertex);
        }

        public void SetTriangles(int[] triangles, int trianglesStart, int trianglesLength, int submesh, bool calculateBounds = true, int baseVertex = 0)
        {
            if (!CanAccessSubmesh(submesh, triangles: true) || !Readable(TrianglesOrIndices)) return;
            SetIndicesSpan(submesh, SliceSpan(triangles, trianglesStart, trianglesLength), MeshTopology.Triangles, calculateBounds, baseVertex);
        }

        public void SetTriangles(List<int> triangles, int submesh) => SetTriangles(triangles, submesh, true, 0);
        public void SetTriangles(List<int> triangles, int submesh, [Internal.DefaultValue("true")] bool calculateBounds) => SetTriangles(triangles, submesh, calculateBounds, 0);
        public void SetTriangles(List<int> triangles, int submesh, [Internal.DefaultValue("true")] bool calculateBounds, [Internal.DefaultValue("0")] int baseVertex)
        {
            if (!CanAccessSubmesh(submesh, triangles: true) || !Readable(TrianglesOrIndices)) return;
            if (triangles == null) throw new ArgumentNullException(nameof(triangles), "indices can't be null");
            SetIndicesSpan(submesh, CollectionsMarshal.AsSpan(triangles), MeshTopology.Triangles, calculateBounds, baseVertex);
        }
        public void SetTriangles(List<int> triangles, int trianglesStart, int trianglesLength, int submesh, bool calculateBounds = true, int baseVertex = 0)
        {
            if (!CanAccessSubmesh(submesh, triangles: true) || !Readable(TrianglesOrIndices)) return;
            SetIndicesSpan(submesh, SliceSpan(triangles, trianglesStart, trianglesLength), MeshTopology.Triangles, calculateBounds, baseVertex);
        }

        public void SetTriangles(ushort[] triangles, int submesh, bool calculateBounds = true, int baseVertex = 0)
        {
            if (!CanAccessSubmesh(submesh, triangles: true) || !Readable(TrianglesOrIndices)) return;
            if (triangles == null) throw new ArgumentNullException(nameof(triangles), "indices can't be null");
            SetIndicesSpan(submesh, triangles.AsSpan(), MeshTopology.Triangles, calculateBounds, baseVertex);
        }

        public void SetTriangles(List<ushort> triangles, int submesh, bool calculateBounds = true, int baseVertex = 0)
        {
            if (!CanAccessSubmesh(submesh, triangles: true) || !Readable(TrianglesOrIndices)) return;
            if (triangles == null) throw new ArgumentNullException(nameof(triangles), "indices can't be null");
            SetIndicesSpan(submesh, CollectionsMarshal.AsSpan(triangles), MeshTopology.Triangles, calculateBounds, baseVertex);
        }

        public void SetIndices(int[] indices, MeshTopology topology, int submesh) => SetIndices(indices, topology, submesh, true, 0);
        public void SetIndices(int[] indices, MeshTopology topology, int submesh, [Internal.DefaultValue("true")] bool calculateBounds) => SetIndices(indices, topology, submesh, calculateBounds, 0);

        public void SetIndices(int[] indices, MeshTopology topology, int submesh, [Internal.DefaultValue("true")] bool calculateBounds, [Internal.DefaultValue("0")] int baseVertex)
        {
            if (!CanAccessSubmesh(submesh, triangles: false) || !Readable(TrianglesOrIndices)) return;
            if (indices == null) throw new ArgumentNullException(nameof(indices), "indices can't be null");
            SetIndicesSpan(submesh, indices.AsSpan(), topology, calculateBounds, baseVertex);
        }

        void SetIndicesSpan(int submesh, ReadOnlySpan<int> indices, MeshTopology topology, bool calculateBounds, int baseVertex)
        {
            EnsureModelLoaded();
            if (!AcceptsIndices(indices, topology, baseVertex)) return;
            var s = m_SubMeshes[submesh];
            s.DeferredIndexCount = 0;
            s.StreamIndexCount = -1;
            var dst = ReuseOrAllocate(s.Indices, ref s.CachedIndices, indices.Length);
            if (indices.Length > 0) indices.CopyTo(dst);
            FinishSetIndices(s, dst, topology, calculateBounds, baseVertex);
        }

        void SetIndicesSpan(int submesh, ReadOnlySpan<ushort> indices, MeshTopology topology, bool calculateBounds, int baseVertex)
        {
            EnsureModelLoaded();
            if (!AcceptsIndices(indices, topology, baseVertex)) return;
            var s = m_SubMeshes[submesh];
            s.DeferredIndexCount = 0;
            s.StreamIndexCount = -1;
            var dst = ReuseOrAllocate(s.Indices, ref s.CachedIndices, indices.Length);
            for (int i = 0; i < indices.Length; i++) dst[i] = indices[i];
            FinishSetIndices(s, dst, topology, calculateBounds, baseVertex);
        }

        void FinishSetIndices(SubMesh s, int[] dst, MeshTopology topology, bool calculateBounds, int baseVertex)
        {
            s.Indices = dst;
            s.Topology = topology;
            s.BaseVertex = baseVertex;
            // The sub-mesh's bounds are measured with calculateBounds, its range always; the mesh's
            // bounds stay as they are (matches the Unity 6000.0.71f1 Editor, tests/projects/scenesave
            // mesh-bounds setTriangles*, setIndices*, boundsAssignedTriangles), although the Scripting
            // API page of SetTriangles says calculateBounds calculates the mesh's bounding box.
            s.Measure(m_Vertices, BoundsFromPositions, keepBounds: !calculateBounds);
            // The index buffer is the submeshes' indices again.
            m_IndexBuffer = null;
            foreach (var other in m_SubMeshes) other.IndexStart = -1;
            m_IndicesVersion++;
            Changed(false);
        }

        public void SetIndices(int[] indices, int indicesStart, int indicesLength, MeshTopology topology, int submesh, bool calculateBounds = true, int baseVertex = 0)
        {
            if (!CanAccessSubmesh(submesh, triangles: false) || !Readable(TrianglesOrIndices)) return;
            SetIndicesSpan(submesh, SliceSpan(indices, indicesStart, indicesLength), topology, calculateBounds, baseVertex);
        }

        public void SetIndices(ushort[] indices, MeshTopology topology, int submesh, bool calculateBounds = true, int baseVertex = 0)
        {
            if (!CanAccessSubmesh(submesh, triangles: false) || !Readable(TrianglesOrIndices)) return;
            if (indices == null) throw new ArgumentNullException(nameof(indices), "indices can't be null");
            SetIndicesSpan(submesh, indices.AsSpan(), topology, calculateBounds, baseVertex);
        }

        public void SetIndices(List<int> indices, MeshTopology topology, int submesh, bool calculateBounds = true, int baseVertex = 0)
        {
            if (!CanAccessSubmesh(submesh, triangles: false) || !Readable(TrianglesOrIndices)) return;
            if (indices == null) throw new ArgumentNullException(nameof(indices), "indices can't be null");
            SetIndicesSpan(submesh, CollectionsMarshal.AsSpan(indices), topology, calculateBounds, baseVertex);
        }

        public SubMeshDescriptor GetSubMesh(int index)
        {
            if (index < 0 || index >= m_SubMeshes.Count)
                throw new ArgumentException($"Invalid submesh index - got {index}, should be [0,{m_SubMeshes.Count})");
            var s = m_SubMeshes[index];
            return new SubMeshDescriptor((int)GetIndexStart(index), s.IndexCount, s.Topology)
            {
                baseVertex = s.BaseVertex,
                bounds = s.Bounds,
                firstVertex = s.FirstVertex,
                vertexCount = s.VertexCount,
            };
        }

        // ------------------------------------------------------------------ skinning

        public BoneWeight[] boneWeights
        {
            get
            {
                MainThreadCheck.Check("GetBoneWeightsImpl");
                EnsureModelLoaded();
                var weights = ReadLegacyBoneWeights();
                return weights != null ? (BoneWeight[])weights.Clone() : Array.Empty<BoneWeight>();
            }
            set
            {
                MainThreadCheck.Check("SetBoneWeightsImpl");
                EnsureModelLoaded();
                SetLegacyBoneWeights(value);
            }
        }

        void SetLegacyBoneWeights(BoneWeight[] value)
        {
            var data = Checked(value, "boneWeights");
            bool hadVariableLayout = m_RuntimeSkinLayout != null;
            DropRuntimeBoneWeights();
            m_BoneWeights = data;
            if (hadVariableLayout || (m_BoneWeights != null && !LayoutHas(VertexAttribute.BlendWeight)))
                UpdateSkinWeightLayout(m_BoneWeights != null ? SkinWeights.FourBones : SkinWeights.None);
            InvalidatePackedChannel(VertexAttribute.BlendWeight);
            InvalidatePackedChannel(VertexAttribute.BlendIndices);
            Changed(indices: false);
        }

        public void GetBoneWeights(List<BoneWeight> boneWeights)
        {
            boneWeights.Clear();
            EnsureModelLoaded();
            var weights = ReadLegacyBoneWeights();
            if (weights != null) boneWeights.AddRange(weights);
        }

        // ------------------------------------------------------------------ operations

        public void Clear() => Clear(true);

        public void Clear([Internal.DefaultValue("true")] bool keepVertexLayout)
        {
            MainThreadCheck.Check("ClearImpl");
            bool Keep(VertexAttribute attribute) => keepVertexLayout && ChannelPresent(attribute);
            m_HasPositionChannel = Keep(VertexAttribute.Position);
            bool keepNormal = Keep(VertexAttribute.Normal);
            bool keepTangent = Keep(VertexAttribute.Tangent);
            bool keepColor = Keep(VertexAttribute.Color);
            bool keepWeights = Keep(VertexAttribute.BlendWeight) || Keep(VertexAttribute.BlendIndices);
            int keepUvMask = 0;
            for (int i = 0; i < 8; i++)
                if (Keep(VertexAttribute.TexCoord0 + i)) keepUvMask |= 1 << i;
            m_DeferredModel = false;
            m_ModelGuid = null;
            m_DeferredVertexCount = 0;
            m_DeferredChannels = 0;
            ClearPackedChannels(keepVertexLayout);
            if (m_Vertices.Length > 0) m_CachedVertices = m_Vertices;
            if (m_Normals != null && m_Normals.Length > 0) m_CachedNormals = m_Normals;
            if (m_Tangents != null && m_Tangents.Length > 0) m_CachedTangents = m_Tangents;
            if (m_Colors != null && m_Colors.Length > 0) m_CachedColors = m_Colors;
            m_Vertices = Array.Empty<Vector3>();
            m_Normals = keepNormal ? Array.Empty<Vector3>() : null;
            m_Tangents = keepTangent ? Array.Empty<Vector4>() : null;
            m_Colors = keepColor ? Array.Empty<Color32>() : null;
            for (int i = 0; i < 8; i++)
            {
                if (m_UVs[i] != null && m_UVs[i].Length > 0)
                {
                    m_CachedUVs ??= new Vector4[8][];
                    m_CachedUVs[i] = m_UVs[i];
                }
                m_UVs[i] = (keepUvMask & (1 << i)) != 0 ? Array.Empty<Vector4>() : null;
                if (!keepVertexLayout) m_UVDimensions[i] = 0;
            }
            m_BoneWeights = keepWeights ? Array.Empty<BoneWeight>() : null;
            DropRuntimeBoneWeights(keepWeights);
            m_BlendShapes.Clear();
            InvalidateBlendShapeBuffers();
            foreach (var s in m_SubMeshes)
            {
                if (s.Indices.Length > 0) s.CachedIndices = s.Indices;
                s.Indices = Array.Empty<int>();
                s.DeferredIndexCount = 0;
                s.StreamIndexCount = -1;
                s.IndexStart = -1;
                // A sub-mesh without indices has no bounds or vertex range (tests/projects/scenesave
                // mesh-bounds clear, clearKeepLayout).
                s.Measure(m_Vertices);
            }
            m_IndexBuffer = null;
            if (!keepVertexLayout) m_Layout = null;
            m_PositionsVersion++;
            m_IndicesVersion++;
            m_StaticAttributesVersion++;
            // The mesh's bounds stay (matches the Unity 6000.0.71f1 Editor, tests/projects/meshreadable
            // `write.*.Clear`, readable or not; tests/projects/scenesave mesh-bounds clear, Clear(false)).
            Changed();
        }

        public void RecalculateBounds() => RecalculateBounds(MeshUpdateFlags.Default);

        public void RecalculateBounds([Internal.DefaultValue("MeshUpdateFlags.Default")] MeshUpdateFlags flags)
        {
            if (!CanCall(nameof(RecalculateBounds))) return;
            EnsureModelLoaded();
            // Positions in another format than Float32 give no bounds: the mesh's are none, bounds
            // assigned before included (engine-assets BoundsHalfAssigned); the sub-meshes' are none
            // too (measured only where they already were) and keep their vertex ranges.
            if (!BoundsFromPositions)
            {
                m_Bounds = default;
                MarkBoundsChanged();
                foreach (var s in m_SubMeshes) s.Measure(m_Vertices, false);
                return;
            }
            UpdateBounds();
            if (m_Vertices.Length == 0) return;
            // The sub-meshes' bounds too (documented; engine-assets BoundsRecalculated, where they
            // were stale before), and the mesh's take each blend shape frame at its full weight
            // (matches the Unity 6000.0.71f1 Editor, tests/projects/scenesave engine-assets Shaped).
            foreach (var s in m_SubMeshes) s.Measure(m_Vertices);
            if (m_BlendShapes.Count == 0) return;
            var min = m_Bounds.min;
            var max = m_Bounds.max;
            foreach (var channel in m_BlendShapes)
                foreach (var frame in channel.Frames)
                    for (int v = 0; v < m_Vertices.Length && v < frame.Vertices.Length; v++)
                    {
                        var p = m_Vertices[v] + frame.Vertices[v];
                        min = Vector3.Min(min, p);
                        max = Vector3.Max(max, p);
                    }
            m_Bounds = BoundsOf(min, max);
            MarkBoundsChanged();
        }

        /// <summary>Whether bounds are computed from the positions: only from Float32 ones (Mesh.
        /// RecalculateBounds, 6000.0: "Unity can only recalculate the bounding volume for Meshes that
        /// use the default VertexAttributeFormat.Float32 vertex position format"; tests/projects/
        /// scenesave engine-assets Custom, BoundsHalfAssigned: half positions leave the mesh's and the
        /// sub-mesh's bounds zero, the sub-mesh's vertex range is still measured).</summary>
        internal bool BoundsFromPositions
        {
            get
            {
                if (m_Layout != null)
                    foreach (var d in m_Layout)
                        if (d.attribute == VertexAttribute.Position) return d.format == VertexAttributeFormat.Float32;
                return true;
            }
        }

        /// <summary>The mesh's bounds made again from the vertices alone: for the engine's own writes
        /// (the deformed copies of meshes scripts cannot read among them, meshes it builds each
        /// frame), without RecalculateBounds' check, sub-meshes and blend shapes.</summary>
        internal void UpdateBounds() => UpdateBounds(m_Vertices.Length);

        internal void UpdateBounds(int count)
        {
            if (count <= 0)
            {
                m_Bounds = default;
                MarkBoundsChanged();
                return;
            }
            var min = m_Vertices[0];
            var max = m_Vertices[0];
            for (int i = 1; i < count; i++)
            {
                var v = m_Vertices[i];
                min = Vector3.Min(min, v);
                max = Vector3.Max(max, v);
            }
            m_Bounds = BoundsOf(min, max);
            MarkBoundsChanged();
        }

        /// <summary>A mesh's (or sub-mesh's) box around the corners it spans: the centre is the
        /// corners' mean, (min + max) * 0.5, not Bounds.SetMinMax's min + extents, which can differ
        /// in the last bit (matches the Unity 6000.0.71f1 Editor, tests/projects/speedtree9).</summary>
        internal static Bounds BoundsOf(Vector3 min, Vector3 max) => new Bounds((min + max) * 0.5f, max - min);

        public void RecalculateNormals() => RecalculateNormals(MeshUpdateFlags.Default);

        public void RecalculateNormals([Internal.DefaultValue("MeshUpdateFlags.Default")] MeshUpdateFlags flags)
        {
            if (!CanCall(nameof(RecalculateNormals))) return;
            EnsureModelLoaded();
            var normals = new Vector3[m_Vertices.Length];
            foreach (var s in m_SubMeshes)
            {
                if (s.Topology != MeshTopology.Triangles) continue;
                for (int i = 0; i + 2 < s.Indices.Length; i += 3)
                {
                    int a = s.Indices[i] + s.BaseVertex, b = s.Indices[i + 1] + s.BaseVertex, c = s.Indices[i + 2] + s.BaseVertex;
                    var n = Vector3.Cross(m_Vertices[b] - m_Vertices[a], m_Vertices[c] - m_Vertices[a]);
                    normals[a] += n;
                    normals[b] += n;
                    normals[c] += n;
                }
            }
            for (int i = 0; i < normals.Length; i++) normals[i] = normals[i].normalized;
            m_Normals = normals;
            InvalidatePackedChannel(VertexAttribute.Normal);
            Changed(indices: false);
        }

        public void RecalculateTangents() => RecalculateTangents(MeshUpdateFlags.Default);

        public void RecalculateTangents([Internal.DefaultValue("MeshUpdateFlags.Default")] MeshUpdateFlags flags)
        {
            if (!CanCall(nameof(RecalculateTangents))) return;
            EnsureModelLoaded();
            var uv = m_UVs[0];
            if (uv == null || m_Normals == null) return;
            var tan1 = new Vector3[m_Vertices.Length];
            var tan2 = new Vector3[m_Vertices.Length];
            foreach (var s in m_SubMeshes)
            {
                if (s.Topology != MeshTopology.Triangles) continue;
                for (int i = 0; i + 2 < s.Indices.Length; i += 3)
                {
                    int a = s.Indices[i] + s.BaseVertex, b = s.Indices[i + 1] + s.BaseVertex, c = s.Indices[i + 2] + s.BaseVertex;
                    Vector3 e1 = m_Vertices[b] - m_Vertices[a], e2 = m_Vertices[c] - m_Vertices[a];
                    float s1 = uv[b].x - uv[a].x, s2 = uv[c].x - uv[a].x, t1 = uv[b].y - uv[a].y, t2 = uv[c].y - uv[a].y;
                    float r = s1 * t2 - s2 * t1;
                    r = Mathf.Approximately(r, 0f) ? 0f : 1f / r;
                    var sdir = (e1 * t2 - e2 * t1) * r;
                    var tdir = (e2 * s1 - e1 * s2) * r;
                    tan1[a] += sdir; tan1[b] += sdir; tan1[c] += sdir;
                    tan2[a] += tdir; tan2[b] += tdir; tan2[c] += tdir;
                }
            }
            var tangents = new Vector4[m_Vertices.Length];
            for (int i = 0; i < tangents.Length; i++)
            {
                var n = m_Normals[i];
                var t = (tan1[i] - n * Vector3.Dot(n, tan1[i])).normalized;
                float w;
                if (t == Vector3.zero)
                {
                    // No direction from the UVs (degenerate or zero) or one along the normal:
                    // the axis of the normal's smallest component made perpendicular to it, the
                    // handedness from cross(normal, tangent) (measured on the 6000.0 Editor).
                    float ax = Mathf.Abs(n.x), ay = Mathf.Abs(n.y), az = Mathf.Abs(n.z);
                    var axis = ax <= ay && ax <= az ? Vector3.right : ay <= az ? Vector3.up : Vector3.forward;
                    t = (axis - n * Vector3.Dot(n, axis)).normalized;
                    if (t == Vector3.zero) t = axis;
                    var c = Vector3.Cross(n, t);
                    w = c.x + c.y + c.z > 0f ? 1f : -1f;
                }
                else
                {
                    w = Vector3.Dot(Vector3.Cross(n, tan1[i]), tan2[i]) < 0f ? -1f : 1f;
                }
                tangents[i] = new Vector4(t.x, t.y, t.z, w);
            }
            m_Tangents = tangents;
            InvalidatePackedChannel(VertexAttribute.Tangent);
            Changed(indices: false);
        }

        /// <summary>The UV distribution metrics of the first two UV sets (a mesh asset's
        /// m_MeshMetrics); 1 until recalculated.</summary>
        internal readonly float[] m_UVMetrics = { 1f, 1f };

        public void RecalculateUVDistributionMetrics(float uvAreaThreshold = 1e-9f)
        {
            if (!CanCall(nameof(RecalculateUVDistributionMetrics))) return;
            if (!Compat.RenderingMeasured)
            {
                Unbound.Runtime.Stubs.Ignored("Mesh.RecalculateUVDistributionMetrics", "UV distribution metrics are measured for Unity 6000.0 only");
                return;
            }
            for (int set = 0; set < m_UVMetrics.Length; set++) RecalculateUVDistributionMetricCore(set, uvAreaThreshold);
        }

        /// <summary>A UV set's metric: the triangles' world-to-UV area ratio, as the Unity
        /// 6000.0.71f1 Editor gives it (tests/projects/uvmetrics). Small triangles are left out
        /// first: the world areas, largest first, of all but a tenth of the triangles give a mean
        /// and the deviation of those under it; a triangle under the mean less that deviation (when
        /// the deviation is at least 0.1; never under 0.001) is not counted. A triangle with an edge
        /// under 0.001, an angle under 5 degrees or a UV area under the threshold is not counted
        /// either. The metric is the counted ratios' mean plus the deviation of those over it; 1
        /// when it is not over 0.001. Only the first two sets are kept (another index does
        /// nothing).</summary>
        public void RecalculateUVDistributionMetric(int uvSetIndex, float uvAreaThreshold = 1e-9f)
        {
            if (!CanCall(nameof(RecalculateUVDistributionMetric))) return;
            if (!Compat.RenderingMeasured)
            {
                Unbound.Runtime.Stubs.Ignored("Mesh.RecalculateUVDistributionMetric", "UV distribution metrics are measured for Unity 6000.0 only");
                return;
            }
            RecalculateUVDistributionMetricCore(uvSetIndex, uvAreaThreshold);
        }

        void RecalculateUVDistributionMetricCore(int uvSetIndex, float uvAreaThreshold)
        {
            if (uvSetIndex < 0 || uvSetIndex >= m_UVMetrics.Length) return;
            EnsureModelLoaded();
            var uvs = m_UVs[uvSetIndex];
            if (uvs == null || uvs.Length == 0)
            {
                m_UVMetrics[uvSetIndex] = 1f;
                return;
            }
            int[] indices;
            if (m_SubMeshes.Count == 1 && m_SubMeshes[0].Topology == MeshTopology.Triangles && m_SubMeshes[0].BaseVertex == 0)
            {
                indices = m_SubMeshes[0].Indices;
            }
            else
            {
                var list = new List<int>();
                bool skippedQuads = false;
                foreach (var sub in m_SubMeshes)
                {
                    if (sub.Topology != MeshTopology.Triangles)
                    {
                        if (sub.Topology == MeshTopology.Quads && sub.Indices.Length > 0) skippedQuads = true;
                        continue;
                    }
                    int count = sub.Indices.Length - sub.Indices.Length % 3;
                    for (int k = 0; k < count; k++) list.Add(sub.Indices[k] + sub.BaseVertex);
                }
                if (skippedQuads)
                    Unbound.Runtime.Stubs.Ignored("Mesh.RecalculateUVDistributionMetric(Quads)", "non-triangle MeshTopology.Quads sub-meshes are unmeasured and skipped");
                indices = list.ToArray();
            }
            m_UVMetrics[uvSetIndex] = UVDistributionMetric(m_Vertices, indices, uvs, uvAreaThreshold);
        }

        public float GetUVDistributionMetric(int uvSetIndex)
        {
            if (!Compat.RenderingMeasured)
                Unbound.Runtime.Stubs.Ignored("Mesh.GetUVDistributionMetric", "UV distribution metrics are measured for Unity 6000.0 only");
            return uvSetIndex >= 0 && uvSetIndex < m_UVMetrics.Length ? m_UVMetrics[uvSetIndex] : 1f;
        }

        const float k_MetricMinimum = 0.001f;
        const double k_MetricDeviationFloor = 0.1;
        const float k_MetricMinimumAngle = 0.0872664675f; // 5 degrees

        internal static float UVDistributionMetric(Vector3[] vertices, int[] indices, Vector4[] uvs, float uvAreaThreshold)
        {
            int triangleCount = indices.Length / 3;
            if (triangleCount == 0 || vertices.Length == 0 || uvs == null || uvs.Length == 0) return 1f;
            Vector3 P(int i) => (uint)i < (uint)vertices.Length ? vertices[i] : default;
            Vector2 U(int i) => (uint)i < (uint)uvs.Length ? (Vector2)uvs[i] : default;

            // The area below which triangles are not counted.
            var areas = new float[triangleCount];
            for (int t = 0; t < triangleCount; t++)
            {
                Vector3 a = P(indices[3 * t]), b = P(indices[3 * t + 1]), c = P(indices[3 * t + 2]);
                float e1x = b.x - a.x, e1y = b.y - a.y, e1z = b.z - a.z;
                float e2x = c.x - a.x, e2y = c.y - a.y, e2z = c.z - a.z;
                float cx = e1y * e2z - e1z * e2y, cy = e1z * e2x - e1x * e2z, cz = e1x * e2y - e1y * e2x;
                areas[t] = MathF.Sqrt(cz * cz + cy * cy + cx * cx) * 0.5f;
            }
            Array.Sort(areas, (x, y) => y.CompareTo(x));
            int kept = triangleCount - indices.Length / 30;
            float cut = k_MetricMinimum;
            if (kept > 0)
            {
                var keptAreas = areas.AsSpan(0, kept);
                float mean = MeanOf(keptAreas);
                float deviation = DeviationOf(keptAreas, mean, below: true);
                if (deviation >= k_MetricDeviationFloor) cut = Math.Max(mean - deviation, k_MetricMinimum);
            }

            var ratios = new List<float>(triangleCount);
            for (int t = 0; t < triangleCount; t++)
            {
                int i0 = indices[3 * t], i1 = indices[3 * t + 1], i2 = indices[3 * t + 2];
                Vector3 a = P(i0), b = P(i1), c = P(i2);
                float ab = Length(b - a), ac = Length(c - a), bc = Length(b - c);
                if (ab < k_MetricMinimum || ac < k_MetricMinimum || bc < k_MetricMinimum) continue;
                float ab2 = ab * ab, ac2 = ac * ac, bc2 = bc * bc;
                if (MathF.Acos((ab2 + ac2 - bc2) / ((ab + ab) * ac)) < k_MetricMinimumAngle
                    || MathF.Acos((ac2 + bc2 - ab2) / ((ac + ac) * bc)) < k_MetricMinimumAngle
                    || MathF.Acos((ab2 + bc2 - ac2) / (ab * (bc + bc))) < k_MetricMinimumAngle) continue;
                float e1x = b.x - a.x, e1y = b.y - a.y, e1z = b.z - a.z;
                float e2x = c.x - a.x, e2y = c.y - a.y, e2z = c.z - a.z;
                float cx = e1y * e2z - e1z * e2y, cy = e1z * e2x - e1x * e2z, cz = e1x * e2y - e1y * e2x;
                float area = MathF.Sqrt(cx * cx + cy * cy + cz * cz) * 0.5f;
                if (!(cut <= area)) continue;
                Vector2 ua = U(i0), ub = U(i1), uc = U(i2);
                float uvArea = MathF.Abs((uc.y - ua.y) * (ub.x - ua.x) - (ub.y - ua.y) * (uc.x - ua.x)) * 0.5f;
                if (!(uvAreaThreshold <= uvArea)) continue;
                float ratio = area / uvArea;
                if (k_MetricMinimum < ratio) ratios.Add(ratio);
            }
            float metric = 0f;
            if (ratios.Count > 0)
            {
                var values = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ratios);
                float mean = MeanOf(values);
                metric = mean + DeviationOf(values, mean, below: false);
            }
            return k_MetricMinimum < metric ? metric : 1f;

            static float Length(Vector3 v) => MathF.Sqrt(v.z * v.z + v.y * v.y + v.x * v.x);
        }

        static float MeanOf(ReadOnlySpan<float> values)
        {
            float sum = 0f;
            for (int i = 0; i < values.Length; i++) sum += values[i];
            return sum / values.Length;
        }

        /// <summary>The deviation from <paramref name="mean"/> of the values on one side of it.</summary>
        static float DeviationOf(ReadOnlySpan<float> values, float mean, bool below)
        {
            float sum = 0f;
            int n = 0;
            for (int i = 0; i < values.Length; i++)
            {
                float v = values[i];
                if (below ? v < mean : mean < v)
                {
                    float d = v - mean;
                    sum += d * d;
                    n++;
                }
            }
            return n == 0 ? 0f : MathF.Sqrt(sum / n);
        }

        [Unbound.EditorFaithful("no-op is equivalent: a buffer usage hint for frequent updates; the mesh draws the same")]
        public void MarkDynamic() { }

        public void MarkModified() => Changed();

        [Unbound.EditorFaithful("no-op is equivalent for drawing: Unity only reorders indices/vertices for the GPU cache; the mesh draws the same")]
        public void Optimize() { }

        [Unbound.EditorFaithful("no-op is equivalent for drawing: Unity only reorders indices/vertices for the GPU cache; the mesh draws the same")]
        public void OptimizeIndexBuffers() { }

        [Unbound.EditorFaithful("no-op is equivalent for drawing: Unity only reorders indices/vertices for the GPU cache; the mesh draws the same")]
        public void OptimizeReorderVertexBuffer() { }

        public void UploadMeshData(bool markNoLongerReadable)
        {
            Sync();
            if (markNoLongerReadable)
            {
                m_IsReadable = false;
                ReleaseCachedScratchArrays();
            }
        }

        void ReleaseCachedScratchArrays()
        {
            m_CachedVertices = null;
            m_CachedNormals = null;
            m_CachedTangents = null;
            m_CachedColors = null;
            m_CachedUVs = null;
            m_SpareSubMeshes = null;
            m_CachedFloatColorBytes = null;
            m_CachedFloatColorChannel = null;
            for (int i = 0; i < m_SubMeshes.Count; i++)
                m_SubMeshes[i].CachedIndices = null;
        }

        public void CombineMeshes(CombineInstance[] combine) => CombineMeshes(combine, true, true, false);

        public void CombineMeshes(CombineInstance[] combine, [Internal.DefaultValue("true")] bool mergeSubMeshes) => CombineMeshes(combine, mergeSubMeshes, true, false);

        public void CombineMeshes(CombineInstance[] combine, [Internal.DefaultValue("true")] bool mergeSubMeshes, [Internal.DefaultValue("true")] bool useMatrices) =>
            CombineMeshes(combine, mergeSubMeshes, useMatrices, false);

        /// <summary>A mesh scripts cannot read is neither combined from (warned, left out) nor into
        /// (refused) (matches the Unity 6000.0.71f1 Editor, tests/projects/meshreadable
        /// `combine.*`).</summary>
        public void CombineMeshes(CombineInstance[] combine, [Internal.DefaultValue("true")] bool mergeSubMeshes, [Internal.DefaultValue("true")] bool useMatrices, [Internal.DefaultValue("false")] bool hasLightmapData)
        {
            if (!ScriptsCanRead)
            {
                Debug.LogError($"Cannot combine into mesh that does not allow access: {name}");
                return;
            }
            int totalVertices = 0;
            foreach (var c in combine)
            {
                if (c.mesh == null || !c.mesh.ScriptsCanRead) continue;
                c.mesh.EnsureModelLoaded();
                totalVertices += c.mesh.m_Vertices.Length;
            }
            var positions = new Vector3[totalVertices];
            var normals = new Vector3[totalVertices];
            var uvs = new Vector4[totalVertices];
            var colors = new Color32[totalVertices];
            var submeshes = new List<List<int>>();
            int offset = 0;
            foreach (var c in combine)
            {
                if (c.mesh == null) continue;
                if (!c.mesh.ScriptsCanRead)
                {
                    Debug.LogWarning($"Cannot combine mesh that does not allow access: {c.mesh.name}");
                    continue;
                }
                var m = useMatrices ? c.transform : Matrix4x4.identity;
                var src = c.mesh;
                src.EnsureModelLoaded();
                var srcVerts = src.m_Vertices;
                var srcNormals = src.m_Normals;
                var srcUv0 = src.m_UVs[0];
                var srcColors = src.m_Colors;
                for (int i = 0; i < srcVerts.Length; i++)
                {
                    int dst = offset + i;
                    positions[dst] = m.MultiplyPoint3x4(srcVerts[i]);
                    normals[dst] = srcNormals != null ? m.MultiplyVector(srcNormals[i]).normalized : Vector3.up;
                    uvs[dst] = srcUv0 != null ? srcUv0[i] : Vector4.zero;
                    colors[dst] = srcColors != null ? srcColors[i] : new Color32(255, 255, 255, 255);
                }
                int sub = Math.Max(0, c.subMeshIndex);
                int part = Math.Min(sub, src.subMeshCount - 1);
                var tris = src.CanAccessSubmesh(part, triangles: true) ? src.TrianglesOf(part, true) : Array.Empty<int>();
                if (mergeSubMeshes || submeshes.Count == 0)
                {
                    if (submeshes.Count == 0) submeshes.Add(new List<int>(tris.Length));
                }
                var target = mergeSubMeshes ? submeshes[0] : NewList(submeshes, tris.Length);
                foreach (var t in tris) target.Add(t + offset);
                offset += srcVerts.Length;
            }
            Clear(false);
            m_PackedChannels = null;
            m_Vertices = positions;
            m_Normals = normals;
            m_UVs[0] = uvs;
            m_UVDimensions[0] = 2;
            m_Colors = colors;
            m_StaticAttributesVersion++;
            subMeshCount = Math.Max(1, submeshes.Count);
            for (int i = 0; i < submeshes.Count; i++) SetTriangles(submeshes[i], i);
            UpdateBounds();
        }

        static List<int> NewList(List<List<int>> into, int capacity = 0)
        {
            var list = new List<int>(capacity);
            into.Add(list);
            return list;
        }

        // ------------------------------------------------------------------ renderer side

        /// <summary>Engine meshes rebuilt every frame (particle draws) keep their channel arrays
        /// at a capacity and upload only the first m_StreamVertexCount vertices and, of their
        /// single submesh, m_StreamIndexCount indices; -1 uploads whole arrays.</summary>
        internal int m_StreamVertexCount = -1, m_StreamIndexCount = -1;

        /// <summary>The array length a streamed mesh keeps for <paramref name="needed"/>
        /// elements: its current length while that suffices, else doubled.</summary>
        internal static int StreamCapacity(int current, int needed) => needed <= current ? current : Math.Max(needed, Math.Max(64, current * 2));

        /// <summary>The first <paramref name="count"/> of <paramref name="indices"/> as the
        /// mesh's only submesh, of triangles (a streamed mesh keeps the array at a capacity).
        /// The index format is set first: a format change resets the submeshes and clears the
        /// index buffer (Mesh.indexFormat, 6000.0).</summary>
        internal void WriteStreamedTriangles(int[] indices, int count, bool index32, bool streaming)
        {
            m_DeferredModel = false;
            m_ModelGuid = null;
            m_DeferredVertexCount = 0;
            m_DeferredChannels = 0;
            indexFormat = index32 ? IndexFormat.UInt32 : IndexFormat.UInt16;
            if (m_SubMeshes.Count != 1)
            {
                m_SubMeshes.Clear();
                m_SubMeshes.Add(new SubMesh());
            }
            var sub = m_SubMeshes[0];
            int length = streaming ? StreamCapacity(sub.Indices.Length, count) : count;
            if (sub.Indices.Length != length) sub.Indices = new int[length];
            Array.Copy(indices, sub.Indices, count);
            sub.Topology = MeshTopology.Triangles;
            sub.BaseVertex = 0;
            m_IndicesVersion++;
        }

        /// <summary>Ends a direct write of the channel arrays: a streamed mesh uploads only its
        /// first counts. Last, as the setters reset the streamed counts.</summary>
        internal void FinishStreamedWrite(int vertexCount, int indexCount, bool streaming)
        {
            m_StreamVertexCount = streaming ? vertexCount : -1;
            m_StreamIndexCount = streaming ? indexCount : -1;
            m_ContentVersion++;
            m_Dirty = true;
            m_DeformedOnlyDirty = false;
            if (m_UsedByMeshFilter) s_AnyVersion++;
        }

        /// <summary>Writes UI Toolkit panel geometry (positions, colors, 8 UV4 channels, and one
        /// triangle submesh per batch) into capacity-sized arrays, reusing backing storage and
        /// submesh entries across frames so dynamic panel rebuilds allocate nothing once grown.</summary>
        internal void WriteStreamedPanel(
            List<Vector3> positions,
            List<Color32> colors,
            List<Vector4>[] uvs,
            List<int> indices,
            int batchCount,
            ReadOnlySpan<(int Start, int Count)> batchRanges)
        {
            m_DeferredModel = false;
            m_ModelGuid = null;
            m_DeferredVertexCount = 0;
            m_DeferredChannels = 0;
            m_IndexFormat = IndexFormat.UInt32;
            m_IndexBuffer = null;
            m_Layout = null;
            m_HasPositionChannel = true;
            m_Normals = null;
            m_Tangents = null;
            m_BoneWeights = null;
            InvalidatePackedChannel(VertexAttribute.Position);
            InvalidatePackedChannel(VertexAttribute.Color);

            int vertexCount = positions.Count;
            int capacity = vertexCount == 0 ? m_Vertices.Length : StreamCapacity(m_Vertices.Length, vertexCount);
            if (capacity > 0)
            {
                if (m_Vertices.Length != capacity) m_Vertices = new Vector3[capacity];
                if (m_Colors == null || m_Colors.Length != capacity) m_Colors = new Color32[capacity];
                if (vertexCount > 0)
                {
                    CollectionsMarshal.AsSpan(positions).CopyTo(m_Vertices);
                    CollectionsMarshal.AsSpan(colors).CopyTo(m_Colors);
                }
                for (int ch = 0; ch < 8; ch++)
                {
                    if (m_UVs[ch] == null || m_UVs[ch].Length != capacity) m_UVs[ch] = new Vector4[capacity];
                    if (vertexCount > 0) CollectionsMarshal.AsSpan(uvs[ch]).CopyTo(m_UVs[ch]);
                    m_UVDimensions[ch] = 4;
                    InvalidatePackedChannel(VertexAttribute.TexCoord0 + ch);
                }
            }

            int subCount = Math.Max(1, batchCount);
            while (m_SubMeshes.Count < subCount)
            {
                if (m_SpareSubMeshes != null && m_SpareSubMeshes.Count > 0)
                {
                    int last = m_SpareSubMeshes.Count - 1;
                    m_SubMeshes.Add(m_SpareSubMeshes[last]);
                    m_SpareSubMeshes.RemoveAt(last);
                }
                else
                {
                    m_SubMeshes.Add(new SubMesh());
                }
            }
            while (m_SubMeshes.Count > subCount)
            {
                int last = m_SubMeshes.Count - 1;
                (m_SpareSubMeshes ??= new List<SubMesh>()).Add(m_SubMeshes[last]);
                m_SubMeshes.RemoveAt(last);
            }

            var indexSpan = CollectionsMarshal.AsSpan(indices);
            for (int i = 0; i < subCount; i++)
            {
                var s = m_SubMeshes[i];
                s.DeferredIndexCount = 0;
                s.IndexStart = -1;
                s.Topology = MeshTopology.Triangles;
                s.BaseVertex = 0;
                int count = i < batchCount ? batchRanges[i].Count : 0;
                if (count > 0)
                {
                    int idxCap = StreamCapacity(s.Indices.Length, count);
                    if (s.Indices.Length != idxCap) s.Indices = new int[idxCap];
                    indexSpan.Slice(batchRanges[i].Start, count).CopyTo(s.Indices);
                }
                s.StreamIndexCount = count;
            }

            UpdateBounds(vertexCount);
            m_StreamVertexCount = vertexCount;
            m_StreamIndexCount = -1;
            m_HasStreamedSubMeshCounts = true;
            m_PositionsVersion++;
            m_IndicesVersion++;
            m_ContentVersion++;
            m_Dirty = true;
            m_DeformedOnlyDirty = false;
            if (m_UsedByMeshFilter) s_AnyVersion++;
            m_GraphicsBuffersDirty = true;
            m_GraphicsVerticesDirty = true;
            m_GraphicsDirtyIndices = true;
        }

        // Index and submesh packets reused by every upload (main thread; ThreadStatic for safety).
        // Oversized one-off uploads (>256 KB) are released after Sync so they do not pin LOH memory.
        const int MaxRetainedUploadIndices = 65536;
        const int MaxRetainedUploadSubmeshes = 64;
        [ThreadStatic] internal static uint[] s_UploadIndices;
        [ThreadStatic] static SubMeshPacket[] s_UploadSubmeshes;

        internal bool HasGraphicsBufferSync
        {
            get
            {
                if (m_GraphicsVertexBuffers != null || m_GraphicsBindingDirty) return true;
                if (m_GraphicsSources == null) return false;
                for (int i = 0; i < m_GraphicsSources.Length; i++)
                {
                    ref readonly var link = ref m_GraphicsSources[i];
                    if (link.Active || (link.Mesh != null && link.Mesh.m_GraphicsVertexBuffers != null))
                        return true;
                }
                return false;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal ulong SyncFast() =>
            !m_Dirty && m_Handle != 0 && !HasGraphicsBufferSync
                ? m_Handle : Sync();

        /// <summary>Sends the mesh to the renderer when it changed; returns its handle.</summary>
        internal unsafe ulong Sync()
        {
            if (!m_Dirty && m_Handle != 0 && !HasGraphicsBufferSync)
                return m_Handle;
            if (m_DeferredModel)
            {
                if (m_Handle == 0) m_Handle = RenderHandles.Next();
                SyncGraphicsBuffers();
                ClearGraphicsSources();
                if (!m_Dirty) { SyncGraphicsBinding(); return m_Handle; }
                // SyncGraphicsBuffers() only materializes if GetVertexBuffer/GetIndexBuffer was
                // requested before; otherwise upload straight from the native imported model.
                if (m_DeferredModel)
                {
                    bool uploadedDirectly = false;
                    try
                    {
                        uploadedDirectly = UploadDeferredModelMesh(m_Handle, m_ModelGuid, m_ModelMeshIndex);
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"Unbound: uploading deferred mesh '{m_Name}': {e.Message}");
                    }
                    if (uploadedDirectly)
                    {
                        m_Dirty = false;
                        m_DeformedOnlyDirty = false;
                        m_FullUploadedVertexCount = -1;
                        m_SyncVersion++;
                        int deferredSubs = m_SubMeshes.Count;
                        if (m_UploadedStarts == null || m_UploadedStarts.Length < deferredSubs + 1)
                            m_UploadedStarts = new uint[deferredSubs + 1];
                        m_UploadedStartsCount = deferredSubs + 1;
                        m_UploadedStarts[0] = 0;
                        for (int i = 0; i < deferredSubs; i++)
                            m_UploadedStarts[i + 1] = m_UploadedStarts[i] + UploadedIndexCount(i);
                        SyncGraphicsBinding();
                        return m_Handle;
                    }
                    // Mobile standalone hosts without a native `upload-model-mesh` fast path hydrate
                    // from packed `.umesh` via `model-mesh` / `DeferredMeshHydrator` and upload via
                    // `Native.UploadMesh` below.
                    EnsureModelLoaded();
                }
            }
            bool streaming = m_StreamVertexCount >= 0;
            if (m_NativeSkinReadbackPending
                && m_DeformedOnlyDirty
                && !streaming
                && m_FullUploadedVertexCount == m_NativeSkinVertexCount
                && m_NativeSkinVertexCount > 0
                && !HasGraphicsBufferSync
                && Native.HasUploadMeshDeformedNative)
            {
                if (m_Handle == 0) m_Handle = RenderHandles.Next();
                m_Dirty = false;
                m_DeformedOnlyDirty = false;
                m_SyncVersion++;
                Native.UploadMeshDeformedNative(m_Handle, m_NativeSkinOutputId);
                SyncGraphicsBinding();
                return m_Handle;
            }
            if (m_NativeSkinReadbackPending)
                EnsureNativeSkinReadback();
            int count = streaming ? m_StreamVertexCount : m_Vertices.Length;
            if (m_Dirty)
            {
                // MeshPacket supplies one count for every non-null attribute pointer. Check
                // internal writers too, before consuming dirty state or passing pointers to Rust.
                CheckVertexChannelLength(m_Normals, count, "normals", streaming: streaming);
                CheckVertexChannelLength(m_Tangents, count, "tangents", streaming: streaming);
                CheckVertexChannelLength(m_Colors, count, "colors", streaming: streaming);
                CheckVertexChannelLength(m_BoneWeights, count, "boneWeights", streaming: streaming);
                for (int channel = 0; channel < m_UVs.Length; channel++)
                    CheckVertexChannelLength(m_UVs[channel], count, "uv", channel, streaming);
            }
            if (m_Handle == 0) m_Handle = RenderHandles.Next();
            SyncGraphicsBuffers();
            ClearGraphicsSources();
            if (!m_Dirty) { SyncGraphicsBinding(); return m_Handle; }
            bool deformedOnly = m_DeformedOnlyDirty && !streaming && m_FullUploadedVertexCount == count && count > 0;
            m_Dirty = false;
            m_DeformedOnlyDirty = false;
            m_SyncVersion++;
            if (deformedOnly)
            {
                fixed (Vector3* positions = m_Vertices)
                fixed (Vector3* normals = m_Normals)
                fixed (Vector4* tangents = m_Tangents)
                {
                    var packet = new MeshPacket
                    {
                        VertexCount = count,
                        Positions = positions,
                        Normals = normals,
                        Tangents = tangents,
                        SubmeshCount = -1,
                    };
                    Native.UploadMesh(m_Handle, &packet);
                }
                SyncGraphicsBinding();
                return m_Handle;
            }
            m_FullUploadedVertexCount = count;
            int submeshCount = m_SubMeshes.Count, indexTotal = 0;
            for (int i = 0; i < submeshCount; i++) indexTotal += SyncedIndexCount(i);
            if (s_UploadIndices == null || s_UploadIndices.Length < indexTotal) s_UploadIndices = new uint[Math.Max(indexTotal, (s_UploadIndices?.Length ?? 64) * 2)];
            if (s_UploadSubmeshes == null || s_UploadSubmeshes.Length < submeshCount) s_UploadSubmeshes = new SubMeshPacket[Math.Max(submeshCount, 4)];
            var indexArray = s_UploadIndices;
            var subs = s_UploadSubmeshes;
            int written = 0;
            if (m_UploadedStarts == null || m_UploadedStarts.Length < submeshCount + 1) m_UploadedStarts = new uint[Math.Max(submeshCount + 1, 4)];
            m_UploadedStartsCount = submeshCount + 1;
            m_UploadedStarts[0] = 0;
            for (int i = 0; i < submeshCount; i++)
            {
                var s = m_SubMeshes[i];
                int n = SyncedIndexCount(i);
                subs[i] = new SubMeshPacket { IndexStart = written, IndexCount = n, Topology = (int)s.Topology, BaseVertex = s.BaseVertex };
                for (int k = 0; k < n; k++) indexArray[written++] = (uint)s.Indices[k];
                m_UploadedStarts[i + 1] = m_UploadedStarts[i] + UploadedIndexCount(i);
            }
            fixed (Vector3* positions = m_Vertices)
            fixed (Vector3* normals = m_Normals)
            fixed (Vector4* tangents = m_Tangents)
            fixed (Vector4* colors = RenderColors())
            fixed (Vector4* uv0 = m_UVs[0])
            fixed (Vector4* uv1 = m_UVs[1])
            fixed (Vector4* uv2 = m_UVs[2])
            fixed (Vector4* uv3 = m_UVs[3])
            fixed (Vector4* uv4 = m_UVs[4])
            fixed (Vector4* uv5 = m_UVs[5])
            fixed (Vector4* uv6 = m_UVs[6])
            fixed (Vector4* uv7 = m_UVs[7])
            fixed (uint* idx = indexArray)
            fixed (SubMeshPacket* sub = subs)
            {
                var packet = new MeshPacket
                {
                    VertexCount = count,
                    Positions = positions,
                    Normals = normals,
                    Tangents = tangents,
                    Colors = colors,
                    Uv0 = uv0,
                    Uv1 = uv1,
                    Uv2 = uv2,
                    Uv3 = uv3,
                    Uv4 = uv4,
                    Uv5 = uv5,
                    Uv6 = uv6,
                    Uv7 = uv7,
                    IndexCount = indexTotal,
                    Indices = idx,
                    SubmeshCount = submeshCount,
                    Submeshes = sub,
                };
                Native.UploadMesh(m_Handle, &packet);
            }
            if (s_UploadIndices != null && s_UploadIndices.Length > MaxRetainedUploadIndices)
                s_UploadIndices = null;
            if (s_UploadSubmeshes != null && s_UploadSubmeshes.Length > MaxRetainedUploadSubmeshes)
                s_UploadSubmeshes = null;
            SyncGraphicsBinding();
            return m_Handle;
        }

        /// <summary>Where the renderer's index list holds a submesh's indices once uploaded:
        /// the submeshes' indices follow one another in submesh order, a quad's four as two
        /// triangles' six (the renderer's mesh build), whatever ranges <c>SetSubMesh</c> gave them.
        /// An indirect draw of a submesh reads its indices by these, with its base vertex. As the
        /// last upload placed them; for a mesh changed since (uploaded before it is drawn), as the
        /// next upload will.</summary>
        internal (uint Start, uint Count, int BaseVertex) UploadedIndexRange(int submesh)
        {
            int baseVertex = m_SubMeshes[submesh].BaseVertex;
            if (!m_Dirty && m_UploadedStarts != null && m_UploadedStartsCount == m_SubMeshes.Count + 1)
                return (m_UploadedStarts[submesh], m_UploadedStarts[submesh + 1] - m_UploadedStarts[submesh], baseVertex);
            uint start = 0;
            for (int i = 0; i < submesh; i++) start += UploadedIndexCount(i);
            return (start, UploadedIndexCount(submesh), baseVertex);
        }

        uint UploadedIndexCount(int submesh)
        {
            int count = SyncedIndexCount(submesh);
            return (uint)(m_SubMeshes[submesh].Topology == MeshTopology.Quads ? count / 4 * 6 : count);
        }

        int SyncedIndexCount(int submesh) =>
            m_StreamIndexCount >= 0 && submesh == 0 ? m_StreamIndexCount
            : m_StreamVertexCount >= 0 && m_SubMeshes[submesh].StreamIndexCount >= 0 ? m_SubMeshes[submesh].StreamIndexCount
            : m_SubMeshes[submesh].IndexCount;

        static void CheckVertexChannelLength(Array values, int count, string channel, int uvChannel = -1, bool streaming = false)
        {
            // Pinning an empty array yields a null pointer, the protocol's absent channel.
            if (values == null || values.Length == 0 || values.Length == count || streaming && values.Length >= count) return;
            if (uvChannel >= 0) channel += uvChannel;
            throw new InvalidOperationException($"Cannot upload Mesh: {channel} has {values.Length} values for {count} vertices.");
        }

        /// <summary>Applies per-triangle-corner UV2 coordinates (<see cref="UnityEditor.MeshUtility.SetPerTriangleUV2"/>),
        /// compacting unreferenced vertices and splitting shared vertices along UV2 seams while preserving
        /// all per-vertex attributes, packed channels (including HDR colors), fixed/variable bone weights,
        /// blend shapes, and submesh topology. Rejects <see cref="IndexFormat.UInt16"/> meshes whose output
        /// exceeds 65,536 vertices without modifying the mesh.</summary>
        internal bool ApplyPerTriangleUV2(Vector2[] triUV)
        {
            using (EngineReads())
            {
                EnsureModelLoaded();
                int triCount = 0;
                for (int s = 0; s < m_SubMeshes.Count; s++)
                {
                    var sub = m_SubMeshes[s];
                    if (sub.Topology == MeshTopology.Triangles)
                        triCount += sub.Indices.Length / 3;
                }
                if (triUV.Length != 3 * triCount)
                {
                    Debug.LogError("mesh contains " + triCount + " triangles but " + triUV.Length + " uvs are provided");
                    return false;
                }

                int oldCount = m_Vertices.Length;
                if (oldCount == 0 || triCount == 0)
                {
                    InvalidatePackedChannel(VertexAttribute.TexCoord1);
                    EnsureTexCoord1Layout();
                    m_UVs[1] = oldCount == 0 ? Array.Empty<Vector4>() : new Vector4[oldCount];
                    m_UVDimensions[1] = 2;
                    m_StaticAttributesVersion++;
                    Changed(vertices: true, indices: false);
                    return true;
                }

                // Collect referenced vertices across all submeshes (matches Unity 6000.0.71f1
                // SetPerTriangleUV2 dropping unreferenced vertices on both shared and split meshes).
                var used = new bool[oldCount];
                for (int s = 0; s < m_SubMeshes.Count; s++)
                {
                    var sub = m_SubMeshes[s];
                    int baseVertex = sub.BaseVertex;
                    int limit = sub.Topology == MeshTopology.Triangles ? (sub.Indices.Length / 3) * 3 : sub.Indices.Length;
                    for (int i = 0; i < limit; i++)
                    {
                        int orig = sub.Indices[i] + baseVertex;
                        if ((uint)orig >= (uint)oldCount)
                        {
                            Debug.LogError($"Triangle index {orig} is out of range for mesh '{name}' with {oldCount} vertices.");
                            return false;
                        }
                        used[orig] = true;
                    }
                }

                var baseOut = new int[oldCount];
                var srcVertex = new List<int>(oldCount);
                var uv2Out = new List<Vector4>(oldCount);
                for (int i = 0; i < oldCount; i++)
                {
                    if (used[i])
                    {
                        baseOut[i] = srcVertex.Count;
                        srcVertex.Add(i);
                        uv2Out.Add(default);
                    }
                    else
                    {
                        baseOut[i] = -1;
                    }
                }

                int keptCount = srcVertex.Count;
                var assigned = new bool[keptCount];
                var headDup = new int[keptCount];
                Array.Fill(headDup, -1);
                var nextDup = new List<int>();
                var newSubIndices = new int[m_SubMeshes.Count][];

                int cursor = 0;
                for (int s = 0; s < m_SubMeshes.Count; s++)
                {
                    var sub = m_SubMeshes[s];
                    int baseVertex = sub.BaseVertex;
                    if (sub.Topology != MeshTopology.Triangles)
                    {
                        var remappedNonTri = new int[sub.Indices.Length];
                        for (int i = 0; i < sub.Indices.Length; i++)
                            remappedNonTri[i] = baseOut[sub.Indices[i] + baseVertex];
                        newSubIndices[s] = remappedNonTri;
                        continue;
                    }
                    int usable = (sub.Indices.Length / 3) * 3;
                    var remapped = new int[sub.Indices.Length];
                    for (int i = 0; i < usable; i++)
                    {
                        int orig = sub.Indices[i] + baseVertex;
                        int b = baseOut[orig];
                        Vector2 uv = triUV[cursor++];
                        if (!assigned[b])
                        {
                            assigned[b] = true;
                            uv2Out[b] = new Vector4(uv.x, uv.y, 0f, 0f);
                            remapped[i] = b;
                        }
                        else if (uv2Out[b].x == uv.x && uv2Out[b].y == uv.y)
                        {
                            remapped[i] = b;
                        }
                        else
                        {
                            int match = -1;
                            for (int dup = headDup[b]; dup >= 0; dup = nextDup[dup - keptCount])
                            {
                                var existing = uv2Out[dup];
                                if (existing.x == uv.x && existing.y == uv.y)
                                {
                                    match = dup;
                                    break;
                                }
                            }
                            if (match < 0)
                            {
                                match = srcVertex.Count;
                                srcVertex.Add(orig);
                                uv2Out.Add(new Vector4(uv.x, uv.y, 0f, 0f));
                                nextDup.Add(headDup[b]);
                                headDup[b] = match;
                            }
                            remapped[i] = match;
                        }
                    }
                    for (int i = usable; i < sub.Indices.Length; i++)
                    {
                        int orig = sub.Indices[i] + baseVertex;
                        remapped[i] = (uint)orig < (uint)oldCount && baseOut[orig] >= 0 ? baseOut[orig] : 0;
                    }
                    newSubIndices[s] = remapped;
                }

                int newCount = srcVertex.Count;
                if (m_IndexFormat == IndexFormat.UInt16 && newCount > 65536)
                {
                    Debug.LogError("SetPerIndexUVs failed because the output has too many vertices");
                    return false;
                }

                bool topologyChanged = newCount != oldCount || keptCount != oldCount;
                if (topologyChanged)
                {
                    m_Vertices = RemapAttribute(m_Vertices, srcVertex);
                    if (m_Normals != null && m_Normals.Length == oldCount) m_Normals = RemapAttribute(m_Normals, srcVertex);
                    if (m_Tangents != null && m_Tangents.Length == oldCount) m_Tangents = RemapAttribute(m_Tangents, srcVertex);
                    if (m_Colors != null && m_Colors.Length == oldCount) m_Colors = RemapAttribute(m_Colors, srcVertex);
                    for (int ch = 0; ch < 8; ch++)
                    {
                        if (ch == 1) continue;
                        if (m_UVs[ch] != null && m_UVs[ch].Length == oldCount)
                            m_UVs[ch] = RemapAttribute(m_UVs[ch], srcVertex);
                    }
                    if (m_BoneWeights != null && m_BoneWeights.Length == oldCount)
                        m_BoneWeights = RemapAttribute(m_BoneWeights, srcVertex);
                    if (m_RawFixedBoneWeights != null && m_RawFixedBoneWeights.Length == oldCount)
                        m_RawFixedBoneWeights = RemapAttribute(m_RawFixedBoneWeights, srcVertex);
                    RemapRuntimeSkinWeights(srcVertex, oldCount);
                    InvalidateBoneWeightArrays();
                    InvalidateBoneWeightBuffers();

                    if (m_BlendShapes.Count > 0)
                    {
                        for (int b = 0; b < m_BlendShapes.Count; b++)
                        {
                            var frames = m_BlendShapes[b].Frames;
                            for (int f = 0; f < frames.Count; f++)
                            {
                                var frame = frames[f];
                                if (frame.Vertices != null && frame.Vertices.Length == oldCount)
                                    frame.Vertices = RemapAttribute(frame.Vertices, srcVertex);
                                if (frame.Normals != null && frame.Normals.Length == oldCount)
                                    frame.Normals = RemapAttribute(frame.Normals, srcVertex);
                                if (frame.Tangents != null && frame.Tangents.Length == oldCount)
                                    frame.Tangents = RemapAttribute(frame.Tangents, srcVertex);
                            }
                        }
                        InvalidateBlendShapeBuffers();
                    }

                    RemapPackedChannels(srcVertex, oldCount, VertexAttribute.TexCoord1);
                    m_IndexBuffer = null;
                    m_Layout = null;
                    for (int s = 0; s < m_SubMeshes.Count; s++)
                    {
                        var sub = m_SubMeshes[s];
                        sub.IndexStart = -1;
                        if (newSubIndices[s] == null) continue;
                        sub.Indices = newSubIndices[s];
                        sub.BaseVertex = 0;
                        sub.Measure(m_Vertices);
                    }
                    m_PositionsVersion++;
                    m_IndicesVersion++;
                }
                else
                {
                    InvalidatePackedChannel(VertexAttribute.TexCoord1);
                    EnsureTexCoord1Layout();
                }

                m_UVs[1] = uv2Out.ToArray();
                m_UVDimensions[1] = 2;
                m_StaticAttributesVersion++;
                Changed(vertices: true, indices: topologyChanged);
                return true;
            }
        }

        void EnsureTexCoord1Layout()
        {
            if (m_Layout == null) return;
            for (int i = 0; i < m_Layout.Length; i++)
            {
                if (m_Layout[i].attribute == VertexAttribute.TexCoord1)
                {
                    if (m_Layout[i].format != VertexAttributeFormat.Float32 || m_Layout[i].dimension != 2)
                        m_Layout[i] = new VertexAttributeDescriptor(VertexAttribute.TexCoord1, VertexAttributeFormat.Float32, 2, m_Layout[i].stream);
                    return;
                }
            }
            m_Layout = null;
        }

        static T[] RemapAttribute<T>(T[] source, List<int> srcVertex)
        {
            var dst = new T[srcVertex.Count];
            for (int i = 0; i < dst.Length; i++)
                dst[i] = source[srcVertex[i]];
            return dst;
        }

        internal override void OnEngineDestroy()
        {
            ReleaseCachedScratchArrays();
            m_Vertices = Array.Empty<Vector3>();
            m_Normals = null;
            m_Tangents = null;
            m_Colors = null;
            for (int i = 0; i < m_UVs.Length; i++) m_UVs[i] = null;
            m_SubMeshes.Clear();
            m_IndexBuffer = null;
            m_BoneWeights = null;
            m_BlendShapes.Clear();
            m_PackedChannels = null;
            EndBindposeViews();
            InvalidateBoneWeightArrays();
            ReleaseBoneWeightBuffers();
            ReleaseBlendShapeBuffers();
            ReleaseGraphicsBufferOwner();
            Native.ReleaseMesh(m_Handle);
            m_Handle = 0;
            if (m_NativeSkinSourceId != 0)
            {
                if (m_NativeSkinSourceResetEpoch == SkinningNative.RetainedResetEpoch)
                    SkinningNative.DestroySource(m_NativeSkinSourceId);
                m_NativeSkinSourceId = 0;
            }
            m_NativeSkinOutputId = 0;
            m_NativeSkinReadbackPending = false;
            m_FullUploadedVertexCount = -1;
            m_DeformedOnlyDirty = false;
        }

        internal override Action CreateDetachedNativeReleaser()
        {
            ulong handle = m_Handle;
            ulong skinId = m_NativeSkinSourceId;
            long skinEpoch = m_NativeSkinSourceResetEpoch;
            if (handle == 0 && skinId == 0) return null;
            return () =>
            {
                if (handle != 0) Native.ReleaseMesh(handle);
                if (skinId != 0 && skinEpoch == SkinningNative.RetainedResetEpoch)
                    SkinningNative.DestroySource(skinId);
            };
        }
    }

    public partial struct CombineInstance
    {
        Mesh m_Value_mesh;
        public Mesh mesh { get => m_Value_mesh; set => m_Value_mesh = value; }
        int m_Value_subMeshIndex;
        public int subMeshIndex { get => m_Value_subMeshIndex; set => m_Value_subMeshIndex = value; }
        Matrix4x4 m_Value_transform;
        public Matrix4x4 transform { get => m_Value_transform; set => m_Value_transform = value; }
        Vector4 m_Value_lightmapScaleOffset;
        public Vector4 lightmapScaleOffset { get => m_Value_lightmapScaleOffset; set => m_Value_lightmapScaleOffset = value; }
        Vector4 m_Value_realtimeLightmapScaleOffset;
        public Vector4 realtimeLightmapScaleOffset { get => m_Value_realtimeLightmapScaleOffset; set => m_Value_realtimeLightmapScaleOffset = value; }
    }

    [Serializable]
    public partial struct BoneWeight : IEquatable<BoneWeight>
    {
        [SerializeField] float m_Weight0;
        [SerializeField] float m_Weight1;
        [SerializeField] float m_Weight2;
        [SerializeField] float m_Weight3;
        [SerializeField] int m_BoneIndex0;
        [SerializeField] int m_BoneIndex1;
        [SerializeField] int m_BoneIndex2;
        [SerializeField] int m_BoneIndex3;

        public float weight0 { get => m_Weight0; set => m_Weight0 = value; }
        public float weight1 { get => m_Weight1; set => m_Weight1 = value; }
        public float weight2 { get => m_Weight2; set => m_Weight2 = value; }
        public float weight3 { get => m_Weight3; set => m_Weight3 = value; }
        public int boneIndex0 { get => m_BoneIndex0; set => m_BoneIndex0 = value; }
        public int boneIndex1 { get => m_BoneIndex1; set => m_BoneIndex1 = value; }
        public int boneIndex2 { get => m_BoneIndex2; set => m_BoneIndex2 = value; }
        public int boneIndex3 { get => m_BoneIndex3; set => m_BoneIndex3 = value; }

        public override int GetHashCode() => boneIndex0.GetHashCode() ^ (boneIndex1.GetHashCode() << 2) ^ (boneIndex2.GetHashCode() >> 2) ^ (boneIndex3.GetHashCode() >> 1) ^ (weight0.GetHashCode() << 5) ^ (weight1.GetHashCode() << 4) ^ (weight2.GetHashCode() >> 4) ^ (weight3.GetHashCode() >> 3);
        public override bool Equals(object other) => other is BoneWeight b && Equals(b);
        public bool Equals(BoneWeight other) => boneIndex0 == other.boneIndex0 && boneIndex1 == other.boneIndex1 && boneIndex2 == other.boneIndex2 && boneIndex3 == other.boneIndex3 && new Vector4(weight0, weight1, weight2, weight3).Equals(new Vector4(other.weight0, other.weight1, other.weight2, other.weight3));
        public static bool operator ==(BoneWeight lhs, BoneWeight rhs) => lhs.Equals(rhs);
        public static bool operator !=(BoneWeight lhs, BoneWeight rhs) => !lhs.Equals(rhs);
    }

    namespace Rendering
    {
        public partial struct SubMeshDescriptor
        {
            public SubMeshDescriptor(int indexStart, int indexCount, MeshTopology topology = MeshTopology.Triangles)
            {
                this.indexStart = indexStart;
                this.indexCount = indexCount;
                this.topology = topology;
                bounds = default;
                baseVertex = 0;
                firstVertex = 0;
                vertexCount = 0;
            }

            public Bounds bounds { get; set; }
            public MeshTopology topology { get; set; }
            public int indexStart { get; set; }
            public int indexCount { get; set; }
            public int baseVertex { get; set; }
            public int firstVertex { get; set; }
            public int vertexCount { get; set; }
        }
    }
}
