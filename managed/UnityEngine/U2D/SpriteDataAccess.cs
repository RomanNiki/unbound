using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine.Rendering;
using UnityEngine.U2D;

namespace UnityEngine.U2D
{
    /// <summary>A bone of a sprite (2D Animation): the root's position is in units from the
    /// sprite's pivot, a child's in its parent's space.</summary>
    [Serializable]
    public partial struct SpriteBone
    {
        [SerializeField] string m_Name;
        [SerializeField] string m_Guid;
        [SerializeField] Vector3 m_Position;
        [SerializeField] Quaternion m_Rotation;
        [SerializeField] float m_Length;
        [SerializeField] int m_ParentId;
        [SerializeField] Color32 m_Color;

        public string name { get => m_Name; set => m_Name = value; }
        public string guid { get => m_Guid; set => m_Guid = value; }
        public Vector3 position { get => m_Position; set => m_Position = value; }
        public Quaternion rotation { get => m_Rotation; set => m_Rotation = value; }
        public float length { get => m_Length; set => m_Length = value; }
        public int parentId { get => m_ParentId; set => m_ParentId = value; }
        public Color32 color { get => m_Color; set => m_Color = value; }
    }

    /// <summary>
    /// A sprite's mesh as the data access API gives it: a vertex count, one buffer per channel
    /// (Position, TexCoord0, and Tangent and BlendWeight for skinned sprites, or whatever was set),
    /// indices and bind poses, all in unmanaged memory under one safety handle. Built from the
    /// sprite's geometry the first time it is asked for; what is set through it becomes the
    /// sprite's geometry.
    /// </summary>
    internal sealed unsafe class SpriteMeshData
    {
        internal int VertexCount;
        internal readonly Dictionary<VertexAttribute, IntPtr> Channels = new Dictionary<VertexAttribute, IntPtr>();
        internal ushort* Indices;
        internal int IndexCount;
        internal Matrix4x4* BindPoses;
        internal int BindPoseCount;
        internal AtomicSafetyHandle Safety = AtomicSafetyHandle.Create();

        internal static int ElementSize(VertexAttribute channel)
        {
            switch (channel)
            {
                case VertexAttribute.Position:
                case VertexAttribute.Normal:
                    return 12;
                case VertexAttribute.Tangent:
                    return 16;
                case VertexAttribute.Color:
                    return 4;
                case VertexAttribute.BlendWeight:
                    return sizeof(BoneWeight);
                default:
                    return 8;
            }
        }

        internal byte* Channel(VertexAttribute channel) => Channels.TryGetValue(channel, out var p) ? (byte*)p : null;

        /// <summary>The channel's buffer, made (zeroed) when missing.</summary>
        internal byte* EnsureChannel(VertexAttribute channel)
        {
            if (Channels.TryGetValue(channel, out var p)) return (byte*)p;
            long bytes = Math.Max(1, VertexCount) * (long)ElementSize(channel);
            var data = (byte*)UnsafeUtility.Malloc(bytes, 16, Allocator.Persistent);
            UnsafeUtility.MemClear(data, bytes);
            Channels[channel] = (IntPtr)data;
            return data;
        }

        internal void Resize(int count)
        {
            foreach (var channel in new List<VertexAttribute>(Channels.Keys))
            {
                int size = ElementSize(channel);
                var old = (byte*)Channels[channel];
                var data = (byte*)UnsafeUtility.Malloc(Math.Max(1, count) * (long)size, 16, Allocator.Persistent);
                UnsafeUtility.MemClear(data, Math.Max(1, count) * (long)size);
                UnsafeUtility.MemCpy(data, old, Math.Min(count, VertexCount) * (long)size);
                UnsafeUtility.Free(old, Allocator.Persistent);
                Channels[channel] = (IntPtr)data;
            }
            VertexCount = count;
        }

        internal void SetIndices(ushort* source, int count)
        {
            if (Indices != null) UnsafeUtility.Free(Indices, Allocator.Persistent);
            Indices = (ushort*)UnsafeUtility.Malloc(Math.Max(1, count) * 2L, 16, Allocator.Persistent);
            if (count > 0) UnsafeUtility.MemCpy(Indices, source, count * 2L);
            IndexCount = count;
        }

        internal void SetBindPoses(Matrix4x4* source, int count)
        {
            if (BindPoses != null) UnsafeUtility.Free(BindPoses, Allocator.Persistent);
            BindPoses = (Matrix4x4*)UnsafeUtility.Malloc(Math.Max(1, count) * (long)sizeof(Matrix4x4), 16, Allocator.Persistent);
            if (count > 0) UnsafeUtility.MemCpy(BindPoses, source, count * (long)sizeof(Matrix4x4));
            BindPoseCount = count;
        }

        internal void Free()
        {
            foreach (var p in Channels.Values) UnsafeUtility.Free((void*)p, Allocator.Persistent);
            Channels.Clear();
            if (Indices != null) UnsafeUtility.Free(Indices, Allocator.Persistent);
            if (BindPoses != null) UnsafeUtility.Free(BindPoses, Allocator.Persistent);
            Indices = null;
            BindPoses = null;
            VertexCount = IndexCount = BindPoseCount = 0;
            AtomicSafetyHandle.Release(Safety);
        }
    }

    /// <summary>Reads and writes a sprite's mesh, bones and bind poses (2D Animation reads skinned
    /// sprites through it).</summary>
    public static unsafe partial class SpriteDataAccessExtensions
    {
        static void CheckAttributeTypeMatchesAndThrow<T>(VertexAttribute channel)
        {
            bool matches;
            switch (channel)
            {
                case VertexAttribute.Position:
                case VertexAttribute.Normal:
                    matches = typeof(T) == typeof(Vector3);
                    break;
                case VertexAttribute.Tangent:
                    matches = typeof(T) == typeof(Vector4);
                    break;
                case VertexAttribute.Color:
                    matches = typeof(T) == typeof(Color32);
                    break;
                case VertexAttribute.TexCoord0:
                case VertexAttribute.TexCoord1:
                case VertexAttribute.TexCoord2:
                case VertexAttribute.TexCoord3:
                case VertexAttribute.TexCoord4:
                case VertexAttribute.TexCoord5:
                case VertexAttribute.TexCoord6:
                case VertexAttribute.TexCoord7:
                    matches = typeof(T) == typeof(Vector2);
                    break;
                case VertexAttribute.BlendWeight:
                    matches = typeof(T) == typeof(BoneWeight);
                    break;
                default:
                    throw new InvalidOperationException($"The requested channel '{channel}' is unknown.");
            }
            if (!matches)
                throw new InvalidOperationException($"The requested channel '{channel}' does not match the return type {typeof(T).Name}.");
        }

        static void CheckSprite(Sprite sprite)
        {
            if ((object)sprite == null) throw new ArgumentNullException(nameof(sprite));
            if (!sprite) throw new ArgumentNullException(nameof(sprite));
        }

        /// <summary>The channel's values (an empty slice when the sprite has no such channel).</summary>
        public static NativeSlice<T> GetVertexAttribute<T>(this Sprite sprite, VertexAttribute channel) where T : struct
        {
            CheckAttributeTypeMatchesAndThrow<T>(channel);
            CheckSprite(sprite);
            var data = sprite.MeshData();
            var buffer = data.Channel(channel);
            int size = SpriteMeshData.ElementSize(channel);
            var slice = NativeSliceUnsafeUtility.ConvertExistingDataToNativeSlice<T>(buffer, size, buffer != null ? data.VertexCount : 0);
            NativeSliceUnsafeUtility.SetAtomicSafetyHandle(ref slice, data.Safety);
            return slice;
        }

        public static void SetVertexAttribute<T>(this Sprite sprite, VertexAttribute channel, NativeArray<T> src) where T : struct
        {
            CheckAttributeTypeMatchesAndThrow<T>(channel);
            CheckSprite(sprite);
            sprite.RetainSharedGeometry();
            var data = sprite.MeshData();
            var buffer = data.EnsureChannel(channel);
            int count = Math.Min(src.Length, data.VertexCount);
            UnsafeUtility.MemCpy(buffer, NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(src), count * (long)SpriteMeshData.ElementSize(channel));
            if (channel == VertexAttribute.TexCoord0) sprite.m_TexCoordsWritten = true;
            else if (channel == VertexAttribute.Position && !sprite.m_TexCoordsWritten) sprite.DeriveTexCoords(data);
            sprite.MeshDataChanged();
        }

        public static NativeArray<Matrix4x4> GetBindPoses(this Sprite sprite)
        {
            CheckSprite(sprite);
            var data = sprite.MeshData();
            var array = NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<Matrix4x4>(data.BindPoses, data.BindPoseCount, Allocator.None);
            NativeArrayUnsafeUtility.SetAtomicSafetyHandle(ref array, data.Safety);
            return array;
        }

        public static void SetBindPoses(this Sprite sprite, NativeArray<Matrix4x4> src)
        {
            CheckSprite(sprite);
            sprite.RetainSharedGeometry();
            sprite.MeshData().SetBindPoses((Matrix4x4*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(src), src.Length);
            sprite.MeshDataChanged();
        }

        public static NativeArray<ushort> GetIndices(this Sprite sprite)
        {
            CheckSprite(sprite);
            var data = sprite.MeshData();
            var array = NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<ushort>(data.Indices, data.IndexCount, Allocator.None);
            NativeArrayUnsafeUtility.SetAtomicSafetyHandle(ref array, data.Safety);
            return array;
        }

        public static void SetIndices(this Sprite sprite, NativeArray<ushort> src)
        {
            CheckSprite(sprite);
            sprite.RetainSharedGeometry();
            sprite.MeshData().SetIndices((ushort*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(src), src.Length);
            sprite.MeshDataChanged();
        }

        public static SpriteBone[] GetBones(this Sprite sprite)
        {
            CheckSprite(sprite);
            return (SpriteBone[])sprite.m_Bones.Clone();
        }

        public static void SetBones(this Sprite sprite, SpriteBone[] src)
        {
            CheckSprite(sprite);
            sprite.m_Bones = src != null ? (SpriteBone[])src.Clone() : Array.Empty<SpriteBone>();
            sprite.RecordProfilerBones(sprite.m_Bones.Length);
        }

        public static bool HasVertexAttribute(this Sprite sprite, VertexAttribute channel)
        {
            CheckSprite(sprite);
            var data = sprite.MeshData();
            if (channel == VertexAttribute.BlendIndices) return data.Channel(VertexAttribute.BlendWeight) != null;
            return data.Channel(channel) != null;
        }

        public static void SetVertexCount(this Sprite sprite, int count)
        {
            CheckSprite(sprite);
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            sprite.RetainSharedGeometry();
            var data = sprite.MeshData();
            data.Resize(count);
            data.EnsureChannel(VertexAttribute.Position);
            data.EnsureChannel(VertexAttribute.TexCoord0);
            sprite.MeshDataChanged();
        }

        public static int GetVertexCount(this Sprite sprite)
        {
            CheckSprite(sprite);
            return sprite.MeshData().VertexCount;
        }

        /// <summary>The bytes per vertex of the stream a deformed sprite is drawn from: position, then
        /// normal and tangent when the sprite has them.</summary>
        internal static int GetPrimaryVertexStreamSize(Sprite sprite)
        {
            CheckSprite(sprite);
            var data = sprite.MeshData();
            int size = 12;
            if (data.Channel(VertexAttribute.Normal) != null) size += 12;
            if (data.Channel(VertexAttribute.Tangent) != null) size += 16;
            return size;
        }

        internal static AtomicSafetyHandle GetSafetyHandle(this Sprite sprite)
        {
            CheckSprite(sprite);
            return sprite.MeshData().Safety;
        }
    }

    /// <summary>
    /// Lets 2D Animation draw a sprite renderer from deformed vertices: the deformable buffer holds
    /// each vertex's position (then normal and tangent when the sprite has them) in the renderer's
    /// space; the sprite's texture coordinates and triangles complete the mesh. Deformation runs on
    /// the CPU (GPU skinning is reported off).
    /// </summary>
    public static unsafe partial class SpriteRendererDataAccessExtensions
    {
        internal static void SetDeformableBuffer(this SpriteRenderer spriteRenderer, NativeArray<byte> src) =>
            spriteRenderer.SetDeformed((byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(src), src.Length);

        internal static void SetDeformableBuffer(this SpriteRenderer spriteRenderer, NativeArray<Vector3> src) =>
            spriteRenderer.SetDeformed((byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(src), src.Length * 12);

        internal static void SetBatchDeformableBufferAndLocalAABBArray(SpriteRenderer[] spriteRenderers, NativeArray<IntPtr> buffers, NativeArray<int> bufferSizes, NativeArray<Bounds> bounds)
        {
            for (int i = 0; i < spriteRenderers.Length; i++)
            {
                var renderer = spriteRenderers[i];
                if (renderer == null || i >= buffers.Length || buffers[i] == IntPtr.Zero || bufferSizes[i] <= 0) continue;
                renderer.SetDeformed((byte*)buffers[i], bufferSizes[i]);
                renderer.SetDeformedLocalAABB(bounds[i]);
            }
        }

        /// <summary>The GPU skinning path's bone matrices: GPU skinning is off, so nothing reads them.</summary>
        internal static void SetBoneTransformsArray(SpriteRenderer[] spriteRenderers, NativeArray<IntPtr> buffers, NativeArray<int> bufferSizes, NativeArray<Bounds> bounds)
        {
            for (int i = 0; i < spriteRenderers.Length && i < bounds.Length; i++)
                if (spriteRenderers[i] != null) spriteRenderers[i].SetDeformedLocalAABB(bounds[i]);
        }

        /// <summary>Whether the renderer's deformable buffer is <paramref name="buffer"/> (zero: it
        /// draws the sprite's own vertices).</summary>
        internal static bool IsUsingDeformableBuffer(this SpriteRenderer spriteRenderer, IntPtr buffer) =>
            spriteRenderer.m_DeformSource == buffer;

        internal static void SetBoneTransforms(this SpriteRenderer spriteRenderer, NativeArray<Matrix4x4> src) { }

        public static void DeactivateDeformableBuffer(this SpriteRenderer renderer) => renderer.Undeform();

        internal static void SetLocalAABB(this SpriteRenderer renderer, Bounds aabb) => renderer.SetDeformedLocalAABB(aabb);

        internal static void SetupMaterialProperties(SpriteRenderer spriteRenderer) { }

        internal static bool IsGPUSkinningEnabled() => false;

        internal static bool IsSRPBatchingEnabled(SpriteRenderer spriteRenderer) => false;
    }
}

namespace UnityEngine
{
    public sealed partial class Sprite
    {
        internal SpriteBone[] m_Bones { get => m_State.m_Bones; set => m_State.m_Bones = value; }
        /// <summary>Per vertex skin weights (null when the sprite is not skinned).</summary>
        internal BoneWeight[] m_BoneWeights { get => m_State.m_BoneWeights; set => m_State.m_BoneWeights = value; }
        internal Matrix4x4[] m_BindPoses { get => m_State.m_BindPoses; set => m_State.m_BindPoses = value; }
        /// <summary>Per vertex normals, tangents and colours (null when the sprite has no such channel).</summary>
        internal Vector3[] m_Normals { get => m_State.m_Normals; set => m_State.m_Normals = value; }
        internal Vector4[] m_Tangents { get => m_State.m_Tangents; set => m_State.m_Tangents = value; }
        internal Color32[] m_Colors { get => m_State.m_Colors; set => m_State.m_Colors = value; }
        /// <summary>Texture coordinate channels 1 to 7 by channel (null when none is set; channel 0
        /// is m_UV).</summary>
        internal Vector2[][] m_TexCoords { get => m_State.m_TexCoords; set => m_State.m_TexCoords = value; }
        /// <summary>The GUID of the sprite's Sprite Editor rect.</summary>
        internal Unbound.Runtime.AssetGuid m_SpriteID { get => m_State.m_SpriteID; set => m_State.m_SpriteID = value; }
        SpriteMeshData m_MeshData { get => m_State.m_MeshData; set => m_State.m_MeshData = value; }

        /// <summary>The authored mesh and skin of an imported sprite: vertices in pixels from the
        /// rect's bottom-left, bones in pixels (the root's from the rect's bottom-left).</summary>
        internal void SetImportedMesh(Vector2[] pixelVertices, ushort[] triangles, BoneWeight[] weights, SpriteBone[] pixelBones)
        {
            if (pixelVertices != null && pixelVertices.Length > 0 && triangles != null && triangles.Length > 0)
                OverrideGeometry(pixelVertices, triangles);
            if (weights != null && weights.Length == m_Vertices.Length) m_BoneWeights = (BoneWeight[])weights.Clone();
            // Imported skinned sprites carry tangents (1, 0, 0, -1).
            if (m_BoneWeights != null || pixelBones != null && pixelBones.Length > 0)
            {
                m_Tangents = new Vector4[m_Vertices.Length];
                Array.Fill(m_Tangents, new Vector4(1f, 0f, 0f, -1f));
            }
            if (pixelBones == null || pixelBones.Length == 0)
            {
                if (m_Tangents != null) m_ProfilerVertexChannels |= (ushort)(1 << (int)Rendering.VertexAttribute.Tangent);
                if (m_BoneWeights != null) m_ProfilerVertexChannels |= (ushort)(1 << (int)Rendering.VertexAttribute.BlendWeight);
                ResetImportedProfilerStorage();
                return;
            }
            var bones = new SpriteBone[pixelBones.Length];
            var world = new Matrix4x4[bones.Length];
            m_BindPoses = new Matrix4x4[bones.Length];
            for (int i = 0; i < bones.Length; i++)
            {
                var b = pixelBones[i];
                var p = b.position;
                b.position = b.parentId < 0
                    ? new Vector3((p.x - m_Pivot.x) / m_PixelsPerUnit, (p.y - m_Pivot.y) / m_PixelsPerUnit, p.z)
                    : new Vector3(p.x / m_PixelsPerUnit, p.y / m_PixelsPerUnit, p.z);
                b.length /= m_PixelsPerUnit;
                bones[i] = b;
            }
            // Bind poses: the inverse of each bone's pose in the sprite's space (parents come first).
            for (int i = 0; i < bones.Length; i++)
            {
                var local = Matrix4x4.TRS(bones[i].position, bones[i].rotation, Vector3.one);
                int parent = bones[i].parentId;
                world[i] = parent >= 0 && parent < i ? world[parent] * local : local;
                m_BindPoses[i] = world[i].inverseDoublePrecision;
            }
            m_Bones = bones;
            if (m_Tangents != null) m_ProfilerVertexChannels |= (ushort)(1 << (int)Rendering.VertexAttribute.Tangent);
            if (m_BoneWeights != null) m_ProfilerVertexChannels |= (ushort)(1 << (int)Rendering.VertexAttribute.BlendWeight);
            ResetImportedProfilerStorage();
        }

        /// <summary>The data access view of the mesh, made from the sprite's geometry and channels
        /// when first asked for.</summary>
        internal unsafe SpriteMeshData MeshData()
        {
            if (m_MeshData != null) return m_MeshData;
            var data = new SpriteMeshData { VertexCount = m_Vertices.Length };
            var positions = (Vector3*)data.EnsureChannel(Rendering.VertexAttribute.Position);
            var uvs = (Vector2*)data.EnsureChannel(Rendering.VertexAttribute.TexCoord0);
            for (int i = 0; i < m_Vertices.Length; i++)
            {
                positions[i] = m_Vertices[i];
                uvs[i] = i < m_UV.Length ? m_UV[i] : default;
            }
            CopyChannel(data, Rendering.VertexAttribute.Normal, m_Normals);
            CopyChannel(data, Rendering.VertexAttribute.Tangent, m_Tangents);
            CopyChannel(data, Rendering.VertexAttribute.Color, m_Colors);
            CopyChannel(data, Rendering.VertexAttribute.BlendWeight, m_BoneWeights);
            if (m_TexCoords != null)
                for (int channel = 1; channel < m_TexCoords.Length; channel++)
                    CopyChannel(data, Rendering.VertexAttribute.TexCoord0 + channel, m_TexCoords[channel]);
            fixed (ushort* t = m_Triangles) data.SetIndices(t, m_Triangles.Length);
            fixed (Matrix4x4* b = m_BindPoses) data.SetBindPoses(b, m_BindPoses.Length);
            m_MeshData = data;
            return data;
        }

        static unsafe void CopyChannel<T>(SpriteMeshData data, Rendering.VertexAttribute channel, T[] values) where T : unmanaged
        {
            if (values == null) return;
            var target = (T*)data.EnsureChannel(channel);
            for (int i = 0; i < data.VertexCount && i < values.Length; i++) target[i] = values[i];
        }

        static unsafe T[] ChannelValues<T>(SpriteMeshData data, Rendering.VertexAttribute channel) where T : unmanaged
        {
            var source = (T*)data.Channel(channel);
            if (source == null) return null;
            var values = new T[data.VertexCount];
            for (int i = 0; i < values.Length; i++) values[i] = source[i];
            return values;
        }

        /// <summary>Whether a script wrote the UVs through SetVertexAttribute: from then on they
        /// stay as written.</summary>
        internal bool m_TexCoordsWritten { get => m_State.m_TexCoordsWritten; set => m_State.m_TexCoordsWritten = value; }

        /// <summary>
        /// The UVs of the vertex positions: each position in pixels (times the pixels per unit,
        /// from the pivot) placed in the sprite's rect, over the texture's size. Writing positions
        /// re-derives them until the UVs are written themselves (matches the Unity 6000.0.71f1
        /// Editor, tests/projects/toolapis spriteMesh). A sprite drawn from a packed atlas keeps
        /// its UVs (unmeasured).
        /// </summary>
        internal unsafe void DeriveTexCoords(SpriteMeshData data)
        {
            var texture = m_Texture;
            if (texture == null || packed || texture.width <= 0 || texture.height <= 0) return;
            var positions = (Vector3*)data.Channel(Rendering.VertexAttribute.Position);
            var uvs = (Vector2*)data.EnsureChannel(Rendering.VertexAttribute.TexCoord0);
            if (positions == null) return;
            float ppu = m_PixelsPerUnit;
            for (int i = 0; i < data.VertexCount; i++)
                uvs[i] = new Vector2((m_Rect.x + m_Pivot.x + positions[i].x * ppu) / texture.width,
                    (m_Rect.y + m_Pivot.y + positions[i].y * ppu) / texture.height);
        }

        /// <summary>Takes what was set through the data access API as the sprite's geometry.</summary>
        internal unsafe void MeshDataChanged()
        {
            var data = m_MeshData;
            var positions = (Vector3*)data.Channel(Rendering.VertexAttribute.Position);
            var uvs = (Vector2*)data.Channel(Rendering.VertexAttribute.TexCoord0);
            m_Vertices = new Vector2[data.VertexCount];
            m_UV = new Vector2[data.VertexCount];
            for (int i = 0; i < data.VertexCount; i++)
            {
                if (positions != null) m_Vertices[i] = positions[i];
                if (uvs != null) m_UV[i] = uvs[i];
            }
            m_Triangles = new ushort[data.IndexCount];
            for (int i = 0; i < data.IndexCount; i++) m_Triangles[i] = data.Indices[i];
            m_BoneWeights = ChannelValues<BoneWeight>(data, Rendering.VertexAttribute.BlendWeight);
            m_Normals = ChannelValues<Vector3>(data, Rendering.VertexAttribute.Normal);
            m_Tangents = ChannelValues<Vector4>(data, Rendering.VertexAttribute.Tangent);
            m_Colors = ChannelValues<Color32>(data, Rendering.VertexAttribute.Color);
            Vector2[][] texCoords = null;
            for (int channel = 1; channel < 8; channel++)
            {
                var values = ChannelValues<Vector2>(data, Rendering.VertexAttribute.TexCoord0 + channel);
                if (values == null) continue;
                texCoords ??= new Vector2[8][];
                texCoords[channel] = values;
            }
            m_TexCoords = texCoords;
            m_BindPoses = new Matrix4x4[data.BindPoseCount];
            for (int i = 0; i < data.BindPoseCount; i++) m_BindPoses[i] = data.BindPoses[i];
            if (ProfilerGeometryStorage != GeometryStorage.Unmeasured)
            {
                ushort channels = 0;
                foreach (var ch in data.Channels.Keys)
                    if ((int)ch < 16) channels |= (ushort)(1 << (int)ch);
                m_ProfilerVertexChannels = channels;
                m_ProfilerIndexSlots = Math.Max(m_ProfilerIndexSlots, m_Triangles.Length);
                m_ProfilerBindPoseSlots = Math.Max(m_ProfilerBindPoseSlots, m_BindPoses.Length);
            }
            m_Mesh = null;
        }

        internal override void OnEngineDestroy()
        {
            base.OnEngineDestroy();
            m_MeshData?.Free();
            m_MeshData = null;
        }
    }

    public sealed partial class SpriteRenderer
    {
        /// <summary>The deformed vertices drawn instead of the sprite's (a copy of the last buffer
        /// set), and the buffer they were copied from.</summary>
        byte[] m_Deformed;
        int m_DeformedBytes;
        internal IntPtr m_DeformSource;
        bool m_HasLocalAABB;
        Bounds m_LocalAABB;
        Mesh m_DeformMesh;
        bool m_DeformMeshStale;
        Sprite m_DeformSprite;
        bool m_DeformHasNormals;
        bool m_DeformHasTangents;
        bool m_DeformNormalsAreDefault;
        bool m_DeformTangentsAreDefault;
        Vector2[] m_DeformSpriteUV;
        ushort[] m_DeformSpriteTriangles;
        Color32[] m_DeformSpriteColors;
        Vector2[][] m_DeformSpriteTexCoords;
        Vector3[] m_DeformPositions;
        Vector3[] m_DeformNormals;
        Vector4[] m_DeformTangents;

        internal unsafe void SetDeformed(byte* data, int bytes)
        {
            m_DeformSource = (IntPtr)data;
            bool hasNormals = m_Sprite != null && m_Sprite.m_Normals != null && m_Sprite.m_Normals.Length == m_Sprite.m_Vertices.Length;
            bool hasTangents = m_Sprite != null && m_Sprite.m_Tangents != null && m_Sprite.m_Tangents.Length == m_Sprite.m_Vertices.Length;
            if (m_Deformed != null && m_DeformedBytes == bytes && m_DeformMesh != null && !m_DeformMeshStale
                && ReferenceEquals(m_DeformSprite, m_Sprite)
                && m_DeformHasNormals == hasNormals
                && m_DeformHasTangents == hasTangents
                && new ReadOnlySpan<byte>(data, bytes).SequenceEqual(m_Deformed.AsSpan(0, bytes)))
            {
                return;
            }
            if (m_Deformed == null || m_Deformed.Length < bytes) m_Deformed = new byte[bytes];
            fixed (byte* d = m_Deformed) UnsafeUtility.MemCpy(d, data, bytes);
            m_DeformedBytes = bytes;
            m_DeformMeshStale = true;
        }

        internal void Undeform()
        {
            m_DeformSource = IntPtr.Zero;
            m_DeformedBytes = 0;
            m_HasLocalAABB = false;
            SyncSpriteLocalBounds();
        }

        internal void SetDeformedLocalAABB(Bounds aabb)
        {
            m_LocalAABB = aabb;
            m_HasLocalAABB = true;
            SyncSpriteLocalBounds();
        }

        /// <summary>The sprite's mesh with the deformed stream-0 attributes (positions, plus normals
        /// and tangents when the sprite has those channels, otherwise sprite defaults), when a
        /// deformable buffer is active and matches the sprite's vertices; null otherwise.</summary>
        internal unsafe Mesh DeformedMesh()
        {
            if (m_DeformSource == IntPtr.Zero || m_DeformedBytes == 0 || m_Sprite == null) return null;
            int count = m_Sprite.m_Vertices.Length;
            if (count == 0) return null;
            bool hasNormals = m_Sprite.m_Normals != null && m_Sprite.m_Normals.Length == count;
            bool hasTangents = m_Sprite.m_Tangents != null && m_Sprite.m_Tangents.Length == count;
            int stride = 12 + (hasNormals ? 12 : 0) + (hasTangents ? 16 : 0);
            if (m_DeformedBytes < count * stride) return null;
            bool sameSpriteStatic = m_DeformMesh != null
                && ReferenceEquals(m_DeformSprite, m_Sprite)
                && m_DeformHasNormals == hasNormals
                && m_DeformHasTangents == hasTangents
                && ReferenceEquals(m_DeformSpriteUV, m_Sprite.m_UV)
                && ReferenceEquals(m_DeformSpriteTriangles, m_Sprite.m_Triangles)
                && ReferenceEquals(m_DeformSpriteColors, m_Sprite.m_Colors)
                && ReferenceEquals(m_DeformSpriteTexCoords, m_Sprite.m_TexCoords)
                && m_DeformMesh.m_Vertices.Length == count;
            if (sameSpriteStatic && !m_DeformMeshStale) return m_DeformMesh;

            if (m_DeformPositions == null || m_DeformPositions.Length != count)
                m_DeformPositions = new Vector3[count];
            if (m_DeformNormals == null || m_DeformNormals.Length != count)
            {
                m_DeformNormals = new Vector3[count];
                m_DeformNormalsAreDefault = false;
            }
            if (m_DeformTangents == null || m_DeformTangents.Length != count)
            {
                m_DeformTangents = new Vector4[count];
                m_DeformTangentsAreDefault = false;
            }
            var positions = m_DeformPositions;
            var normals = m_DeformNormals;
            var tangents = m_DeformTangents;
            int tangentOffset = hasNormals ? 24 : 12;

            if (!hasNormals && !m_DeformNormalsAreDefault)
            {
                Array.Fill(normals, Sprite.DefaultVertexNormal);
                m_DeformNormalsAreDefault = true;
            }
            if (!hasTangents && !m_DeformTangentsAreDefault)
            {
                Array.Fill(tangents, Sprite.DefaultVertexTangent);
                m_DeformTangentsAreDefault = true;
            }

            Vector3 min, max;
            fixed (byte* d = m_Deformed)
            fixed (Vector3* dstPos = positions)
            fixed (Vector3* dstNorm = normals)
            fixed (Vector4* dstTan = tangents)
            {
                var p0 = *(Vector3*)d;
                dstPos[0] = p0;
                min = p0;
                max = p0;
                if (hasNormals) dstNorm[0] = *(Vector3*)(d + 12);
                if (hasTangents) dstTan[0] = *(Vector4*)(d + tangentOffset);
                byte* src = d + stride;
                for (int i = 1; i < count; i++, src += stride)
                {
                    var p = *(Vector3*)src;
                    dstPos[i] = p;
                    min = Vector3.Min(min, p);
                    max = Vector3.Max(max, p);
                    if (hasNormals) dstNorm[i] = *(Vector3*)(src + 12);
                    if (hasTangents) dstTan[i] = *(Vector4*)(src + tangentOffset);
                }
            }
            if (hasNormals) m_DeformNormalsAreDefault = false;
            if (hasTangents) m_DeformTangentsAreDefault = false;
            var bounds = Mesh.BoundsOf(min, max);

            if (sameSpriteStatic)
            {
                m_DeformMesh.AdoptDeformedGeometry(positions, normals, tangents, bounds);
                m_DeformMeshStale = false;
                return m_DeformMesh;
            }

            m_DeformMesh ??= new Mesh { name = "Deformed " + m_Sprite.name, hideFlags = HideFlags.HideAndDontSave };
            m_DeformMesh.Clear();
            m_DeformMesh.AdoptDeformedGeometry(positions, normals, tangents, bounds);
            m_DeformMesh.uv = m_Sprite.m_UV;
            // The sprite's colours, as its undeformed mesh draws them (unmeasured for deformed sprites).
            if (m_Sprite.m_Colors != null && m_Sprite.m_Colors.Length == count) m_DeformMesh.colors32 = m_Sprite.m_Colors;
            if (m_Sprite.m_TexCoords != null)
                for (int channel = 1; channel < m_Sprite.m_TexCoords.Length; channel++)
                    if (m_Sprite.m_TexCoords[channel] != null && m_Sprite.m_TexCoords[channel].Length == count)
                        m_DeformMesh.SetUVs(channel, m_Sprite.m_TexCoords[channel]);
            m_DeformMesh.subMeshCount = 1;
            m_DeformMesh.SetTriangles(m_Sprite.m_Triangles, 0);
            m_DeformSprite = m_Sprite;
            m_DeformHasNormals = hasNormals;
            m_DeformHasTangents = hasTangents;
            m_DeformSpriteUV = m_Sprite.m_UV;
            m_DeformSpriteTriangles = m_Sprite.m_Triangles;
            m_DeformSpriteColors = m_Sprite.m_Colors;
            m_DeformSpriteTexCoords = m_Sprite.m_TexCoords;
            m_DeformMeshStale = false;
            return m_DeformMesh;
        }
    }
}
