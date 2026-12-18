using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine.Rendering;

namespace UnityEngine.Rendering
{
    /// <summary>One attribute of a mesh's vertex layout: what it is, its format and dimension, and
    /// the vertex stream it lies in.</summary>
    public partial struct VertexAttributeDescriptor : IEquatable<VertexAttributeDescriptor>
    {
        public VertexAttributeDescriptor(VertexAttribute attribute = VertexAttribute.Position, VertexAttributeFormat format = VertexAttributeFormat.Float32, int dimension = 3, int stream = 0)
        {
            this.attribute = attribute;
            this.format = format;
            this.dimension = dimension;
            this.stream = stream;
        }

        public VertexAttribute attribute { get; set; }
        public VertexAttributeFormat format { get; set; }
        public int dimension { get; set; }
        public int stream { get; set; }

        public override string ToString() => $"(attr={attribute} fmt={format} dim={dimension} stream={stream})";
        public override int GetHashCode() => ((int)attribute * 397 ^ (int)format) * 397 ^ dimension * 31 ^ stream;
        public override bool Equals(object other) => other is VertexAttributeDescriptor d && Equals(d);
        public bool Equals(VertexAttributeDescriptor other) =>
            attribute == other.attribute && format == other.format && dimension == other.dimension && stream == other.stream;
        public static bool operator ==(VertexAttributeDescriptor lhs, VertexAttributeDescriptor rhs) => lhs.Equals(rhs);
        public static bool operator !=(VertexAttributeDescriptor lhs, VertexAttributeDescriptor rhs) => !lhs.Equals(rhs);
    }
}

namespace UnityEngine
{
    /// <summary>
    /// The mesh's vertex and index buffers as Unity describes them: a layout of attributes in
    /// streams (attributes in VertexAttribute order, packed), raw vertex data written into it
    /// (decoded into the mesh's channels), one index buffer and submeshes as ranges of it.
    /// </summary>
    public sealed partial class Mesh
    {
        /// <summary>The layout SetVertexBufferParams gave; null: the channels' default layout.</summary>
        VertexAttributeDescriptor[] m_Layout;
        bool m_HasPositionChannel;
        /// <summary>The index buffer SetIndexBufferParams made; null: the submeshes' indices in turn.</summary>
        int[] m_IndexBuffer;

        internal static int FormatSize(VertexAttributeFormat format) => format switch
        {
            VertexAttributeFormat.Float32 or VertexAttributeFormat.UInt32 or VertexAttributeFormat.SInt32 => 4,
            VertexAttributeFormat.Float16 or VertexAttributeFormat.UNorm16 or VertexAttributeFormat.SNorm16
                or VertexAttributeFormat.UInt16 or VertexAttributeFormat.SInt16 => 2,
            _ => 1,
        };

        bool ChannelPresent(VertexAttribute attr)
        {
            if (m_DeferredModel)
            {
                switch (attr)
                {
                    case VertexAttribute.Position: return m_HasPositionChannel || m_DeferredVertexCount > 0;
                    case VertexAttribute.Normal: return (m_DeferredChannels & DeferredNormalBit) != 0;
                    case VertexAttribute.Tangent: return (m_DeferredChannels & DeferredTangentBit) != 0;
                    case VertexAttribute.Color: return (m_DeferredChannels & DeferredColorBit) != 0;
                    case VertexAttribute.BlendWeight:
                    case VertexAttribute.BlendIndices: return false;
                    default:
                        int ch = (int)attr - (int)VertexAttribute.TexCoord0;
                        return ch >= 0 && ch < 8 && (m_DeferredChannels & (1 << (DeferredUv0Shift + ch))) != 0;
                }
            }
            switch (attr)
            {
                case VertexAttribute.Position:
                    return m_Layout != null
                        ? LayoutHas(attr)
                        : m_HasPositionChannel || m_Vertices.Length > 0 || (m_NativeSkinReadbackPending && m_NativeSkinVertexCount > 0);
                case VertexAttribute.Normal:
                    return m_NativeSkinReadbackPending ? m_NativeSkinHasNormals : m_Normals != null;
                case VertexAttribute.Tangent:
                    return m_NativeSkinReadbackPending ? m_NativeSkinHasTangents : m_Tangents != null;
                case VertexAttribute.Color: return m_Colors != null;
                case VertexAttribute.BlendWeight:
                    if (m_Layout == null && m_RuntimeSkinLayout == SkinWeights.OneBone) return false;
                    goto case VertexAttribute.BlendIndices;
                case VertexAttribute.BlendIndices: return m_BoneWeights != null && (m_Layout == null || LayoutHas(attr));
                default:
                    int channel = (int)attr - (int)VertexAttribute.TexCoord0;
                    return channel >= 0 && channel < 8 && m_UVs[channel] != null;
            }
        }

        bool LayoutHas(VertexAttribute attr)
        {
            if (m_Layout == null) return false;
            foreach (var d in m_Layout) if (d.attribute == attr) return true;
            return false;
        }

        internal const int MaxVertexAttributes = (int)VertexAttribute.BlendIndices + 1;

        /// <summary>The current layout: the attributes the mesh has, in VertexAttribute order, as
        /// SetVertexBufferParams described them or, set through the channel setters, in Unity's
        /// default formats (Float32 positions, normals, tangents and uvs, UNorm8 colors).</summary>
        internal VertexAttributeDescriptor[] Layout()
        {
            Span<VertexAttributeDescriptor> attributes = stackalloc VertexAttributeDescriptor[MaxVertexAttributes];
            int count = FillLayout(attributes);
            return attributes.Slice(0, count).ToArray();
        }

        internal int FillLayout(Span<VertexAttributeDescriptor> attributes)
        {
            int count = 0;
            for (var attr = VertexAttribute.Position; attr <= VertexAttribute.BlendIndices; attr++)
            {
                if (!ChannelPresent(attr)) continue;
                VertexAttributeDescriptor? custom = null;
                if (m_Layout != null)
                    foreach (var d in m_Layout)
                        if (d.attribute == attr) custom = d;
                if (custom.HasValue)
                {
                    attributes[count++] = custom.Value;
                    continue;
                }
                attributes[count++] = attr switch
                {
                    VertexAttribute.Position or VertexAttribute.Normal => new VertexAttributeDescriptor(attr, VertexAttributeFormat.Float32, 3),
                    VertexAttribute.Tangent => new VertexAttributeDescriptor(attr, VertexAttributeFormat.Float32, 4),
                    VertexAttribute.Color => new VertexAttributeDescriptor(attr, m_PackedChannels?[(int)attr]?.Descriptor.format ?? VertexAttributeFormat.UNorm8, 4),
                    VertexAttribute.BlendWeight or VertexAttribute.BlendIndices => SkinWeightDescriptor(attr, CurrentSkinWeightLayout),
                    _ => new VertexAttributeDescriptor(attr, VertexAttributeFormat.Float32, Math.Max(1, m_UVDimensions[(int)attr - (int)VertexAttribute.TexCoord0])),
                };
            }
            return count;
        }

        public int vertexAttributeCount
        {
            get
            {
                Span<VertexAttributeDescriptor> attributes = stackalloc VertexAttributeDescriptor[MaxVertexAttributes];
                return FillLayout(attributes);
            }
        }

        public int vertexBufferCount
        {
            get
            {
                if (vertexCount == 0) return 0;
                Span<VertexAttributeDescriptor> attributes = stackalloc VertexAttributeDescriptor[MaxVertexAttributes];
                int length = FillLayout(attributes), count = 0;
                for (int i = 0; i < length; i++) count = Math.Max(count, attributes[i].stream + 1);
                return count;
            }
        }

        public VertexAttributeDescriptor[] GetVertexAttributes() => Layout();

        public int GetVertexAttributes(VertexAttributeDescriptor[] attributes)
        {
            if (attributes == null) throw new ArgumentNullException(nameof(attributes));
            Span<VertexAttributeDescriptor> layout = stackalloc VertexAttributeDescriptor[MaxVertexAttributes];
            int length = FillLayout(layout);
            int n = Math.Min(length, attributes.Length);
            layout.Slice(0, n).CopyTo(attributes);
            return n;
        }

        public int GetVertexAttributes(List<VertexAttributeDescriptor> attributes)
        {
            if (attributes == null) throw new ArgumentNullException(nameof(attributes));
            Span<VertexAttributeDescriptor> layout = stackalloc VertexAttributeDescriptor[MaxVertexAttributes];
            int length = FillLayout(layout);
            attributes.Clear();
            if (attributes.Capacity < length) attributes.Capacity = length;
            for (int i = 0; i < length; i++) attributes.Add(layout[i]);
            return length;
        }

        public VertexAttributeDescriptor GetVertexAttribute(int index)
        {
            Span<VertexAttributeDescriptor> layout = stackalloc VertexAttributeDescriptor[MaxVertexAttributes];
            int length = FillLayout(layout);
            if (index < 0 || index >= length)
                throw new IndexOutOfRangeException($"Invalid vertex attribute index {index}, valid range is 0 to {length - 1}");
            return layout[index];
        }

        public bool HasVertexAttribute(VertexAttribute attr) => ChannelPresent(attr);

        public int GetVertexAttributeDimension(VertexAttribute attr)
        {
            Span<VertexAttributeDescriptor> layout = stackalloc VertexAttributeDescriptor[MaxVertexAttributes];
            int length = FillLayout(layout);
            for (int i = 0; i < length; i++) if (layout[i].attribute == attr) return layout[i].dimension;
            return 0;
        }

        public VertexAttributeFormat GetVertexAttributeFormat(VertexAttribute attr)
        {
            Span<VertexAttributeDescriptor> layout = stackalloc VertexAttributeDescriptor[MaxVertexAttributes];
            int length = FillLayout(layout);
            for (int i = 0; i < length; i++) if (layout[i].attribute == attr) return layout[i].format;
            return VertexAttributeFormat.Float32;
        }

        public int GetVertexAttributeStream(VertexAttribute attr)
        {
            Span<VertexAttributeDescriptor> layout = stackalloc VertexAttributeDescriptor[MaxVertexAttributes];
            int length = FillLayout(layout);
            for (int i = 0; i < length; i++) if (layout[i].attribute == attr) return layout[i].stream;
            return -1;
        }

        /// <summary>The attribute's byte offset in its stream's vertices; -1 when the mesh has none.</summary>
        public int GetVertexAttributeOffset(VertexAttribute attr)
        {
            Span<VertexAttributeDescriptor> layout = stackalloc VertexAttributeDescriptor[MaxVertexAttributes];
            int length = FillLayout(layout);
            for (int i = 0; i < length; i++)
            {
                if (layout[i].attribute != attr) continue;
                int stream = layout[i].stream;
                int offset = 0;
                for (int j = 0; j < i; j++)
                    if (layout[j].stream == stream) offset += FormatSize(layout[j].format) * layout[j].dimension;
                return offset;
            }
            return -1;
        }

        public int GetVertexBufferStride(int stream)
        {
            Span<VertexAttributeDescriptor> layout = stackalloc VertexAttributeDescriptor[MaxVertexAttributes];
            int length = FillLayout(layout);
            int stride = 0;
            for (int i = 0; i < length; i++) if (layout[i].stream == stream) stride += FormatSize(layout[i].format) * layout[i].dimension;
            return stride;
        }

        // ------------------------------------------------------------------ vertex buffer

        public void SetVertexBufferParams(int vertexCount, params VertexAttributeDescriptor[] attributes)
        {
            if (attributes == null) throw new ArgumentNullException(nameof(attributes));
            SetVertexBufferParamsInternal(vertexCount, attributes.AsSpan());
        }

        public void SetVertexBufferParams(int vertexCount, NativeArray<VertexAttributeDescriptor> attributes) =>
            SetVertexBufferParamsInternal(vertexCount, attributes.AsReadOnlySpan());

        static bool SpanHasAttribute(ReadOnlySpan<VertexAttributeDescriptor> layout, VertexAttribute attr)
        {
            for (int i = 0; i < layout.Length; i++)
                if (layout[i].attribute == attr) return true;
            return false;
        }

        static int SpanAttributeDimension(ReadOnlySpan<VertexAttributeDescriptor> layout, VertexAttribute attr)
        {
            for (int i = 0; i < layout.Length; i++)
                if (layout[i].attribute == attr) return layout[i].dimension;
            return 0;
        }

        static T[] ResizeOrReuseChannel<T>(T[] old, ref T[] cached, bool present, int vertexCount) where T : struct
        {
            if (!present) return null;
            if (old != null && old.Length == vertexCount) return old;
            if (vertexCount == 0) return Array.Empty<T>();
            if ((old == null || old.Length == 0) && cached != null && cached.Length == vertexCount)
            {
                var reused = cached;
                cached = null;
                Array.Clear(reused, 0, vertexCount);
                return reused;
            }
            var fresh = new T[vertexCount];
            if (old != null) Array.Copy(old, fresh, Math.Min(old.Length, vertexCount));
            return fresh;
        }

        static T[] ResizeOrReuseChannel<T>(T[] old, bool present, int vertexCount) where T : struct
        {
            if (!present) return null;
            if (old != null && old.Length == vertexCount) return old;
            if (vertexCount == 0) return Array.Empty<T>();
            var fresh = new T[vertexCount];
            if (old != null) Array.Copy(old, fresh, Math.Min(old.Length, vertexCount));
            return fresh;
        }

        internal void SetVertexBufferParamsInternal(int vertexCount, ReadOnlySpan<VertexAttributeDescriptor> attributes, bool keepBoneWeightBuffers = false)
        {
            if (vertexCount < 0) throw new ArgumentException("Vertex count can not be negative", nameof(vertexCount));
            EnsureModelLoaded();
            if (attributes.Length <= MaxVertexAttributes)
            {
                Span<VertexAttributeDescriptor> stackLayout = stackalloc VertexAttributeDescriptor[MaxVertexAttributes];
                var slice = stackLayout.Slice(0, attributes.Length);
                attributes.CopyTo(slice);
                ValidateAndSortLayout(slice);
                ApplyValidatedVertexBufferParams(vertexCount, slice, null, keepBoneWeightBuffers);
            }
            else
            {
                var allocated = CheckLayout(attributes.ToArray());
                ApplyValidatedVertexBufferParams(vertexCount, allocated, allocated, keepBoneWeightBuffers);
            }
        }

        void ApplyValidatedVertexBufferParams(int vertexCount, ReadOnlySpan<VertexAttributeDescriptor> sorted, VertexAttributeDescriptor[] allocatedLayout, bool keepBoneWeightBuffers)
        {
            bool resized = m_Vertices.Length != vertexCount;
            m_Vertices = ResizeOrReuseChannel(m_Vertices, ref m_CachedVertices, true, vertexCount);
            if (resized) InvalidateBlendShapeBuffers();
            m_Normals = ResizeOrReuseChannel(m_Normals, ref m_CachedNormals, SpanHasAttribute(sorted, VertexAttribute.Normal), vertexCount);
            m_Tangents = ResizeOrReuseChannel(m_Tangents, ref m_CachedTangents, SpanHasAttribute(sorted, VertexAttribute.Tangent), vertexCount);
            m_Colors = ResizeOrReuseChannel(m_Colors, ref m_CachedColors, SpanHasAttribute(sorted, VertexAttribute.Color), vertexCount);
            for (int c = 0; c < 8; c++)
            {
                var attr = VertexAttribute.TexCoord0 + c;
                int dim = SpanAttributeDimension(sorted, attr);
                bool present = dim != 0;
                if (m_CachedUVs != null) m_UVs[c] = ResizeOrReuseChannel(m_UVs[c], ref m_CachedUVs[c], present, vertexCount);
                else m_UVs[c] = ResizeOrReuseChannel(m_UVs[c], present, vertexCount);
                m_UVDimensions[c] = dim;
            }
            bool hasSkin = AdoptRawSkinWeightLayout(sorted, vertexCount, keepBoneWeightBuffers);
            m_BoneWeights = ResizeOrReuseChannel(m_BoneWeights, hasSkin, vertexCount);
            if (m_Layout == null || !m_Layout.AsSpan().SequenceEqual(sorted))
                m_Layout = allocatedLayout ?? sorted.ToArray();
            m_HasPositionChannel = SpanHasAttribute(sorted, VertexAttribute.Position);
            m_PositionsVersion++;
            m_StaticAttributesVersion++;
            ResizePackedChannels(vertexCount, m_Layout);
            Changed();
        }

        /// <summary>A layout as Unity takes it: sorted by attribute, each once, 1 to 4 components of
        /// a multiple of 4 bytes, in streams 0 to 3.</summary>
        internal static VertexAttributeDescriptor[] CheckLayout(VertexAttributeDescriptor[] attributes)
        {
            var layout = (VertexAttributeDescriptor[])attributes.Clone();
            ValidateAndSortLayout(layout);
            return layout;
        }

        static void ValidateAndSortLayout(Span<VertexAttributeDescriptor> layout)
        {
            for (int i = 1; i < layout.Length; i++)
            {
                var key = layout[i];
                int j = i - 1;
                while (j >= 0 && layout[j].attribute > key.attribute)
                {
                    layout[j + 1] = layout[j];
                    j--;
                }
                layout[j + 1] = key;
            }
            int streamMask = 0;
            for (int i = 0; i < layout.Length; i++)
            {
                var d = layout[i];
                if (i > 0 && layout[i - 1].attribute == d.attribute)
                    throw new ArgumentException($"Vertex attribute {d.attribute} is specified more than once");
                if (d.dimension < 1 || d.dimension > 4)
                    throw new ArgumentException($"Vertex attribute {d.attribute} dimension must be 1 to 4 (was {d.dimension})");
                if (d.stream < 0 || d.stream > 3)
                    throw new ArgumentException($"Vertex attribute {d.attribute} stream must be 0 to 3 (was {d.stream})");
                if (FormatSize(d.format) * d.dimension % 4 != 0)
                    throw new ArgumentException($"Vertex attribute {d.attribute} with format {d.format} and dimension {d.dimension} is not a multiple of 4 bytes");
                streamMask |= 1 << d.stream;
            }
            // Each stream up to the highest stream must be present.
            if ((streamMask & (streamMask + 1)) != 0)
                throw new ArgumentException("Vertex streams must be contiguous, starting at stream 0", "attributes");
        }

        public void SetVertexBufferData<T>(NativeArray<T> data, int dataStart, int meshBufferStart, int count, int stream = 0, MeshUpdateFlags flags = MeshUpdateFlags.Default) where T : struct
        {
            CheckRange(data.Length, dataStart, count);
            unsafe
            {
                byte* p = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(data);
                int size = UnsafeUtility.SizeOf<T>();
                WriteVertices(new ReadOnlySpan<byte>(p + (long)dataStart * size, checked(count * size)), (long)meshBufferStart * size, stream);
            }
        }

        public void SetVertexBufferData<T>(T[] data, int dataStart, int meshBufferStart, int count, int stream = 0, MeshUpdateFlags flags = MeshUpdateFlags.Default) where T : struct
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            CheckRange(data.Length, dataStart, count);
            int size = UnsafeUtility.SizeOf<T>();
            WriteVertices(MemoryMarshal.AsBytes(new ReadOnlySpan<T>(data, dataStart, count)), (long)meshBufferStart * size, stream);
        }

        public void SetVertexBufferData<T>(List<T> data, int dataStart, int meshBufferStart, int count, int stream = 0, MeshUpdateFlags flags = MeshUpdateFlags.Default) where T : struct
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            CheckRange(data.Count, dataStart, count);
            int size = UnsafeUtility.SizeOf<T>();
            WriteVertices(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(data).Slice(dataStart, count)), (long)meshBufferStart * size, stream);
        }

        static void CheckRange(int length, int start, int count)
        {
            if (start < 0 || count < 0 || (long)start + count > length)
                throw new ArgumentOutOfRangeException(nameof(start), $"Bad start/count arguments (start:{start} count:{count} length:{length})");
        }

        // Raw buffer writes can retain array identities and use bone-bounds notification flags.
        // Automatic skin bounds for that mutation path need their own Unity measurements.
        internal bool m_UnmeasuredSkinBoundsMutation;

        readonly struct StreamAttribute
        {
            internal readonly VertexAttributeDescriptor Descriptor;
            internal readonly int StreamOffset;
            internal readonly int FormatSize;
            internal readonly int Width;

            internal StreamAttribute(VertexAttributeDescriptor descriptor, int streamOffset, int formatSize, int width)
            {
                Descriptor = descriptor;
                StreamOffset = streamOffset;
                FormatSize = formatSize;
                Width = width;
            }
        }

        static bool IsLosslessDirectAttribute(VertexAttributeDescriptor d) => d.attribute switch
        {
            VertexAttribute.Position or VertexAttribute.Normal => d.format == VertexAttributeFormat.Float32 && d.dimension == 3,
            VertexAttribute.Tangent => d.format == VertexAttributeFormat.Float32 && d.dimension == 4,
            VertexAttribute.Color => d.format == VertexAttributeFormat.UNorm8 && d.dimension == 4,
            >= VertexAttribute.TexCoord0 and <= VertexAttribute.TexCoord7 => d.format == VertexAttributeFormat.Float32 && d.dimension is >= 1 and <= 4,
            _ => false,
        };

        /// <summary>Retains exact bytes written at a stream offset and updates the decoded
        /// channels for every touched attribute, including partial component writes.</summary>
        internal void WriteVertices(ReadOnlySpan<byte> bytes, long offset, int stream)
        {
            EnsureModelLoaded();
            Span<VertexAttributeDescriptor> descriptors = stackalloc VertexAttributeDescriptor[MaxVertexAttributes];
            var layout = descriptors.Slice(0, FillLayout(descriptors));
            Span<StreamAttribute> streamAttrs = stackalloc StreamAttribute[MaxVertexAttributes];
            int streamAttrCount = 0;
            int stride = 0;
            for (int i = 0; i < layout.Length; i++)
            {
                var d = layout[i];
                if (d.stream != stream) continue;
                int fSize = FormatSize(d.format);
                int width = fSize * d.dimension;
                streamAttrs[streamAttrCount++] = new StreamAttribute(d, stride, fSize, width);
                stride += width;
            }
            if (stride == 0) throw new ArgumentException($"The mesh has no vertex attributes in stream {stream}", nameof(stream));
            long bufferBytes = (long)m_Vertices.Length * stride;
            if (offset < 0 || offset + bytes.Length > bufferBytes)
                throw new ArgumentException($"Writing {bytes.Length} bytes at {offset} overflows the vertex buffer's {bufferBytes} bytes (stream {stream}); call SetVertexBufferParams first");
            // A borrowed bone array can be this write's source. Finish its readers while
            // retaining the pin through the last read of the input span.
            m_BoneCountsView?.CompleteReaders();
            m_BoneWeightsView?.CompleteReaders();
            if (bytes.Length > 0)
            {
                int first = (int)(offset / stride);
                int last = (int)((offset + bytes.Length + stride - 1) / stride);
                if (offset % stride == 0 && bytes.Length % stride == 0)
                    WriteAlignedVertices(bytes, first, last, stride, streamAttrs.Slice(0, streamAttrCount));
                else
                    WriteUnalignedVertices(bytes, offset, first, last, stride, streamAttrs.Slice(0, streamAttrCount));
            }
            ReleaseBoneWeightViews();
            m_StaticAttributesVersion++;
            Changed(indices: false);
        }

        unsafe void WriteAlignedVertices(ReadOnlySpan<byte> bytes, int first, int last, int stride, ReadOnlySpan<StreamAttribute> streamAttrs)
        {
            int count = last - first;
            bool fullOverwrite = first == 0 && last == m_Vertices.Length;
            bool positionsBumped = false;
            BoneWeight[] skinTarget = null;
            bool skinPrepared = false;
            bool implicitWeight = false;
            Span<float> f = stackalloc float[4];
            Span<int> n = stackalloc int[4];

            fixed (byte* srcBase = bytes)
            {
                for (int a = 0; a < streamAttrs.Length; a++)
                {
                    var sa = streamAttrs[a];
                    var d = sa.Descriptor;
                    var attr = d.attribute;
                    int attrOff = sa.StreamOffset;
                    int width = sa.Width;
                    bool contiguous = streamAttrs.Length == 1 && stride == width;

                    if (attr is VertexAttribute.Position or VertexAttribute.BlendWeight or VertexAttribute.BlendIndices)
                        m_UnmeasuredSkinBoundsMutation = true;
                    if (!positionsBumped && attr is VertexAttribute.Position or VertexAttribute.Normal or VertexAttribute.Color)
                    {
                        m_PositionsVersion++;
                        positionsBumped = true;
                    }

                    // Standard lossless formats decode straight into channel arrays without allocating a PackedChannel.
                    if (IsLosslessDirectAttribute(d))
                    {
                        var existingRaw = GetPackedChannel(attr);
                        if (existingRaw != null)
                        {
                            if (fullOverwrite
                                || existingRaw.Descriptor.format != d.format
                                || existingRaw.Descriptor.dimension != d.dimension
                                || existingRaw.Count != m_Vertices.Length
                                || existingRaw.Bytes == null
                                || existingRaw.Bytes.Length < (long)last * width)
                                InvalidatePackedChannel(attr);
                            else
                                CopyStridedToPacked(srcBase + attrOff, stride, existingRaw.Bytes, first, count, width, contiguous);
                        }

                        switch (attr)
                        {
                            case VertexAttribute.Position:
                                if (contiguous)
                                    MemoryMarshal.Cast<byte, Vector3>(bytes).CopyTo(m_Vertices.AsSpan(first, count));
                                else
                                    fixed (Vector3* dst = &m_Vertices[first])
                                    {
                                        byte* p = srcBase + attrOff;
                                        for (int i = 0; i < count; i++, p += stride) dst[i] = *(Vector3*)p;
                                    }
                                continue;
                            case VertexAttribute.Normal:
                                if (contiguous)
                                    MemoryMarshal.Cast<byte, Vector3>(bytes).CopyTo(m_Normals.AsSpan(first, count));
                                else
                                    fixed (Vector3* dst = &m_Normals[first])
                                    {
                                        byte* p = srcBase + attrOff;
                                        for (int i = 0; i < count; i++, p += stride) dst[i] = *(Vector3*)p;
                                    }
                                continue;
                            case VertexAttribute.Tangent:
                                if (contiguous)
                                    MemoryMarshal.Cast<byte, Vector4>(bytes).CopyTo(m_Tangents.AsSpan(first, count));
                                else
                                    fixed (Vector4* dst = &m_Tangents[first])
                                    {
                                        byte* p = srcBase + attrOff;
                                        for (int i = 0; i < count; i++, p += stride) dst[i] = *(Vector4*)p;
                                    }
                                continue;
                            case VertexAttribute.Color:
                                if (contiguous)
                                    MemoryMarshal.Cast<byte, Color32>(bytes).CopyTo(m_Colors.AsSpan(first, count));
                                else
                                    fixed (Color32* dst = &m_Colors[first])
                                    {
                                        byte* p = srcBase + attrOff;
                                        for (int i = 0; i < count; i++, p += stride) dst[i] = *(Color32*)p;
                                    }
                                continue;
                            default:
                            {
                                int uvCh = (int)attr - (int)VertexAttribute.TexCoord0;
                                var uvArr = m_UVs[uvCh];
                                if (d.dimension == 4 && contiguous)
                                {
                                    MemoryMarshal.Cast<byte, Vector4>(bytes).CopyTo(uvArr.AsSpan(first, count));
                                }
                                else
                                {
                                    fixed (Vector4* dst = &uvArr[first])
                                    {
                                        byte* p = srcBase + attrOff;
                                        switch (d.dimension)
                                        {
                                            case 2:
                                                for (int i = 0; i < count; i++, p += stride)
                                                {
                                                    var u = *(Vector2*)p;
                                                    dst[i] = new Vector4(u.x, u.y, 0f, 0f);
                                                }
                                                break;
                                            case 3:
                                                for (int i = 0; i < count; i++, p += stride)
                                                {
                                                    var u = *(Vector3*)p;
                                                    dst[i] = new Vector4(u.x, u.y, u.z, 0f);
                                                }
                                                break;
                                            case 4:
                                                for (int i = 0; i < count; i++, p += stride) dst[i] = *(Vector4*)p;
                                                break;
                                            default:
                                                for (int i = 0; i < count; i++, p += stride) dst[i] = new Vector4(*(float*)p, 0f, 0f, 0f);
                                                break;
                                        }
                                    }
                                }
                                continue;
                            }
                        }
                    }

                    // Non-standard formats (e.g. Float32 HDR Color, Float16, UInt32 UVs, BlendWeight/Indices)
                    // preserve exact raw bytes in a PackedChannel and update the decoded channel.
                    var channel = WritablePackedChannel(d, skipInitialPack: fullOverwrite);
                    CopyStridedToPacked(srcBase + attrOff, stride, channel.Bytes, first, count, width, contiguous);

                    if (attr == VertexAttribute.Color && d.format == VertexAttributeFormat.Float32 && d.dimension == 4)
                    {
                        fixed (Color32* dst = &m_Colors[first])
                        {
                            byte* p = srcBase + attrOff;
                            for (int i = 0; i < count; i++, p += stride) dst[i] = *(Color*)p;
                        }
                        continue;
                    }

                    if (!skinPrepared && attr is (VertexAttribute.BlendWeight or VertexAttribute.BlendIndices))
                    {
                        skinTarget = RawSkinWriteTarget();
                        implicitWeight = !ChannelPresent(VertexAttribute.BlendWeight);
                        skinPrepared = true;
                    }

                    int size = sa.FormatSize;
                    int dim = d.dimension;
                    var fmt = d.format;
                    fixed (byte* packedBase = channel.Bytes)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            int v = first + i;
                            var attribute = new ReadOnlySpan<byte>(packedBase + v * width, width);
                            f[0] = f[1] = f[2] = 0f; f[3] = 1f;
                            n[0] = n[1] = n[2] = n[3] = 0;
                            for (int c = 0; c < dim; c++)
                                (f[c], n[c]) = Read(attribute.Slice(c * size, size), fmt);
                            Store(d, v, f, n, attribute, skinTarget, implicitWeight);
                        }
                    }
                }
            }
        }

        static unsafe void CopyStridedToPacked(byte* src, int stride, byte[] packedBytes, int first, int count, int width, bool contiguous)
        {
            fixed (byte* dstBase = packedBytes)
            {
                byte* dst = dstBase + (long)first * width;
                if (contiguous)
                {
                    Buffer.MemoryCopy(src, dst, (long)count * width, (long)count * width);
                    return;
                }
                for (int i = 0; i < count; i++, src += stride, dst += width)
                    Buffer.MemoryCopy(src, dst, width, width);
            }
        }

        void WriteUnalignedVertices(ReadOnlySpan<byte> bytes, long offset, int first, int last, int stride, ReadOnlySpan<StreamAttribute> streamAttrs)
        {
            Span<float> f = stackalloc float[4];
            Span<int> n = stackalloc int[4];
            BoneWeight[] skinTarget = null;
            bool skinPrepared = false;
            bool implicitWeight = !ChannelPresent(VertexAttribute.BlendWeight);
            bool positionsBumped = false;
            for (int v = first; v < last; v++)
            {
                for (int a = 0; a < streamAttrs.Length; a++)
                {
                    var sa = streamAttrs[a];
                    var d = sa.Descriptor;
                    int size = sa.FormatSize;
                    int width = sa.Width;
                    long startLong = (long)v * stride + sa.StreamOffset - offset;
                    int begin = (int)Math.Max(startLong, 0L);
                    int end = (int)Math.Min(startLong + width, bytes.Length);
                    if (end <= begin) continue;
                    var channel = WritablePackedChannel(d);
                    var attribute = channel.Bytes.AsSpan(v * width, width);
                    bytes.Slice(begin, end - begin).CopyTo(attribute.Slice((int)(begin - startLong)));
                    if (d.attribute is VertexAttribute.Position or VertexAttribute.BlendWeight or VertexAttribute.BlendIndices)
                        m_UnmeasuredSkinBoundsMutation = true;
                    if (!positionsBumped && d.attribute is VertexAttribute.Position or VertexAttribute.Normal or VertexAttribute.Color)
                    {
                        m_PositionsVersion++;
                        positionsBumped = true;
                    }
                    if (!skinPrepared && d.attribute is (VertexAttribute.BlendWeight or VertexAttribute.BlendIndices))
                    {
                        skinTarget = RawSkinWriteTarget();
                        skinPrepared = true;
                    }
                    f[0] = f[1] = f[2] = 0f; f[3] = 1f;
                    n[0] = n[1] = n[2] = n[3] = 0;
                    for (int c = 0; c < d.dimension; c++)
                    {
                        var s = attribute.Slice(c * size, size);
                        (f[c], n[c]) = Read(s, d.format);
                    }
                    Store(d, v, f, n, attribute, skinTarget, implicitWeight);
                }
            }
        }

        /// <summary>A component as a float (normalized formats to their range) and as an integer.</summary>
        internal static (float, int) Read(ReadOnlySpan<byte> s, VertexAttributeFormat format)
        {
            switch (format)
            {
                case VertexAttributeFormat.Float32: { float x = MemoryMarshal.Read<float>(s); return (x, (int)x); }
                case VertexAttributeFormat.Float16: { float x = (float)MemoryMarshal.Read<Half>(s); return (x, (int)x); }
                case VertexAttributeFormat.UNorm8: return (s[0] / 255f, s[0]);
                case VertexAttributeFormat.SNorm8: return (Math.Max(-1f, (sbyte)s[0] / 127f), (sbyte)s[0]);
                case VertexAttributeFormat.UNorm16: { ushort x = MemoryMarshal.Read<ushort>(s); return (x / 65535f, x); }
                case VertexAttributeFormat.SNorm16: { short x = MemoryMarshal.Read<short>(s); return (Math.Max(-1f, x / 32767f), x); }
                case VertexAttributeFormat.UInt8: return (s[0], s[0]);
                case VertexAttributeFormat.SInt8: return ((sbyte)s[0], (sbyte)s[0]);
                case VertexAttributeFormat.UInt16: { ushort x = MemoryMarshal.Read<ushort>(s); return (x, x); }
                case VertexAttributeFormat.SInt16: { short x = MemoryMarshal.Read<short>(s); return (x, x); }
                case VertexAttributeFormat.UInt32: { uint x = MemoryMarshal.Read<uint>(s); return (x, (int)x); }
                default: { int x = MemoryMarshal.Read<int>(s); return (x, x); }
            }
        }

        void Store(VertexAttributeDescriptor d, int v, ReadOnlySpan<float> f, ReadOnlySpan<int> n,
            ReadOnlySpan<byte> raw, BoneWeight[] skinTarget, bool implicitWeight)
        {
            switch (d.attribute)
            {
                case VertexAttribute.Position: m_Vertices[v] = new Vector3(f[0], f[1], f[2]); break;
                case VertexAttribute.Normal: m_Normals[v] = new Vector3(f[0], f[1], f[2]); break;
                case VertexAttribute.Tangent: m_Tangents[v] = new Vector4(f[0], f[1], f[2], f[3]); break;
                case VertexAttribute.Color:
                    m_Colors[v] = d.format == VertexAttributeFormat.UNorm8 && d.dimension == 4
                        ? new Color32(raw[0], raw[1], raw[2], raw[3])
                        : (Color32)new Color(f[0], f[1], f[2], d.dimension == 4 ? f[3] : 1f);
                    break;
                case VertexAttribute.BlendWeight:
                {
                    if (skinTarget == null) break;
                    var b = skinTarget[v];
                    b.weight0 = f[0];
                    b.weight1 = d.dimension > 1 ? f[1] : 0f;
                    b.weight2 = d.dimension > 2 ? f[2] : 0f;
                    b.weight3 = d.dimension > 3 ? f[3] : 0f;
                    skinTarget[v] = b;
                    break;
                }
                case VertexAttribute.BlendIndices:
                {
                    if (skinTarget == null) break;
                    var b = skinTarget[v];
                    if (d.dimension == 1 && implicitWeight)
                    {
                        b.weight0 = 1f;
                        b.weight1 = b.weight2 = b.weight3 = 0f;
                    }
                    b.boneIndex0 = n[0];
                    b.boneIndex1 = n[1];
                    b.boneIndex2 = n[2];
                    b.boneIndex3 = n[3];
                    skinTarget[v] = b;
                    break;
                }
                default:
                {
                    int channel = (int)d.attribute - (int)VertexAttribute.TexCoord0;
                    m_UVs[channel][v] = new Vector4(f[0], d.dimension > 1 ? f[1] : 0f, d.dimension > 2 ? f[2] : 0f, d.dimension > 3 ? f[3] : 0f);
                    break;
                }
            }
        }

        // ------------------------------------------------------------------ index buffer

        public void SetIndexBufferParams(int indexCount, IndexFormat format)
        {
            if (indexCount < 0) throw new ArgumentException("Index count can not be negative", nameof(indexCount));
            var old = IndexBuffer();
            bool changed = indexCount != old.Length || format != m_IndexFormat;
            if (old.Length != indexCount)
            {
                var fresh = indexCount == 0 ? Array.Empty<int>() : new int[indexCount];
                if (indexCount > 0 && old.Length > 0)
                    Array.Copy(old, fresh, Math.Min(old.Length, indexCount));
                m_IndexBuffer = fresh;
            }
            m_IndexFormat = format;
            // A new size or format reverts subMeshCount to one and leaves the index data
            // uninitialized (documented, 6000.0 Mesh.SetIndexBufferParams); the caller sets ranges
            // with SetSubMesh. Sub-mesh 0's own values after the reset are not specified: it starts
            // empty here.
            if (changed)
            {
                m_SubMeshes.Clear();
                m_SubMeshes.Add(new SubMesh());
            }
            m_IndicesVersion++;
            Changed(false);
        }

        public void SetIndexBufferData<T>(NativeArray<T> data, int dataStart, int meshBufferStart, int count, MeshUpdateFlags flags = MeshUpdateFlags.Default) where T : struct
        {
            CheckRange(data.Length, dataStart, count);
            unsafe
            {
                byte* p = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(data);
                int size = UnsafeUtility.SizeOf<T>();
                WriteIndices(new ReadOnlySpan<byte>(p + (long)dataStart * size, checked(count * size)), (long)meshBufferStart * size, flags);
            }
        }

        public void SetIndexBufferData<T>(T[] data, int dataStart, int meshBufferStart, int count, MeshUpdateFlags flags = MeshUpdateFlags.Default) where T : struct
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            CheckRange(data.Length, dataStart, count);
            WriteIndices(MemoryMarshal.AsBytes(new ReadOnlySpan<T>(data, dataStart, count)), (long)meshBufferStart * UnsafeUtility.SizeOf<T>(), flags);
        }

        public void SetIndexBufferData<T>(List<T> data, int dataStart, int meshBufferStart, int count, MeshUpdateFlags flags = MeshUpdateFlags.Default) where T : struct
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            CheckRange(data.Count, dataStart, count);
            WriteIndices(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(data).Slice(dataStart, count)), (long)meshBufferStart * UnsafeUtility.SizeOf<T>(), flags);
        }

        /// <summary>Indices (of the buffer's format) written at byte <paramref name="offset"/>.</summary>
        internal void WriteIndices(ReadOnlySpan<byte> bytes, long offset, MeshUpdateFlags flags)
        {
            var buffer = IndexBuffer();
            int size = m_IndexFormat == IndexFormat.UInt32 ? 4 : 2;
            long firstLong = offset / size;
            int count = bytes.Length / size;
            if (offset < 0 || firstLong + count > buffer.Length || offset + bytes.Length > (long)buffer.Length * size)
                throw new ArgumentException($"Writing {count} indices at {firstLong} overflows the index buffer's {buffer.Length}; call SetIndexBufferParams first");
            int first = (int)firstLong;
            if (count > 0)
            {
                bool validate = (flags & MeshUpdateFlags.DontValidateIndices) == 0;
                uint vertCount = (uint)m_Vertices.Length;
                if (size == 4)
                {
                    var src = MemoryMarshal.Cast<byte, int>(bytes.Slice(0, count * 4));
                    if (validate)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            int index = src[i];
                            if ((uint)index >= vertCount)
                                throw new ArgumentException($"Index buffer element #{first + i} ({index}) is out of bounds; mesh vertex count is {m_Vertices.Length}");
                        }
                    }
                    src.CopyTo(buffer.AsSpan(first, count));
                }
                else
                {
                    var src = MemoryMarshal.Cast<byte, ushort>(bytes.Slice(0, count * 2));
                    if (validate)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            int index = src[i];
                            if ((uint)index >= vertCount)
                                throw new ArgumentException($"Index buffer element #{first + i} ({index}) is out of bounds; mesh vertex count is {m_Vertices.Length}");
                        }
                    }
                    for (int i = 0; i < count; i++) buffer[first + i] = src[i];
                }
                int writeEnd = first + count;
                for (int i = 0; i < m_SubMeshes.Count; i++)
                {
                    var s = m_SubMeshes[i];
                    int sStart = s.IndexStart;
                    int sLen = s.Indices.Length;
                    if (sStart >= 0 && sStart + sLen <= buffer.Length && sStart < writeEnd && sStart + sLen > first)
                        Array.Copy(buffer, sStart, s.Indices, 0, sLen);
                }
            }
            m_IndexBuffer = buffer;
            m_IndicesVersion++;
            Changed(false);
        }

        /// <summary>The number of indices in the index buffer (all submeshes').</summary>
        internal int IndexBufferLength => IndexBuffer().Length;

        /// <summary>The index buffer's index at <paramref name="i"/>.</summary>
        internal int IndexBufferAt(int i) => IndexBuffer()[i];

        /// <summary>The index buffer: the one set, else the submeshes' indices one after another.</summary>
        int[] IndexBuffer()
        {
            EnsureModelLoaded();
            if (m_IndexBuffer != null) return m_IndexBuffer;
            int total = 0;
            for (int i = 0; i < m_SubMeshes.Count; i++) total += m_SubMeshes[i].Indices.Length;
            var all = total == 0 ? Array.Empty<int>() : new int[total];
            int cursor = 0;
            for (int i = 0; i < m_SubMeshes.Count; i++)
            {
                var s = m_SubMeshes[i];
                s.IndexStart = cursor;
                int len = s.Indices.Length;
                if (len > 0)
                {
                    Array.Copy(s.Indices, 0, all, cursor, len);
                    cursor += len;
                }
            }
            return m_IndexBuffer = all;
        }

        // ------------------------------------------------------------------ submeshes

        public void SetSubMesh(int index, SubMeshDescriptor desc, MeshUpdateFlags flags = MeshUpdateFlags.Default)
        {
            CheckSubmesh(index);
            var buffer = IndexBuffer();
            if (desc.indexStart < 0 || desc.indexCount < 0 || desc.indexStart + desc.indexCount > buffer.Length)
                throw new ArgumentException($"Bad SubMesh index start/count (start:{desc.indexStart} count:{desc.indexCount} buffer:{buffer.Length})");
            var s = m_SubMeshes[index];
            var dst = ReuseOrAllocate(s.Indices, ref s.CachedIndices, desc.indexCount);
            if (desc.indexCount > 0) Array.Copy(buffer, desc.indexStart, dst, 0, desc.indexCount);
            s.Indices = dst;
            s.StreamIndexCount = -1;
            s.IndexStart = desc.indexStart;
            s.Topology = desc.topology;
            s.BaseVertex = desc.baseVertex;
            if ((flags & MeshUpdateFlags.DontValidateIndices) == 0)
            {
                uint vertCount = (uint)m_Vertices.Length;
                int baseVertex = desc.baseVertex;
                for (int k = 0; k < dst.Length; k++)
                    if ((uint)(dst[k] + baseVertex) >= vertCount)
                        throw new ArgumentException($"SubMesh {index} indices are out of bounds; mesh vertex count is {m_Vertices.Length}");
            }
            // The submesh's bounds and vertex range, unless the descriptor's are to be taken; the
            // mesh's bounds stay (measured: tests/projects/graphics meshLayout).
            if ((flags & MeshUpdateFlags.DontRecalculateBounds) == 0) s.Measure(m_Vertices, BoundsFromPositions);
            else
            {
                s.Bounds = desc.bounds;
                s.FirstVertex = desc.firstVertex;
                s.VertexCount = desc.vertexCount;
            }
            m_IndicesVersion++;
            Changed(false);
        }

        void SetSubMeshesSpan(ReadOnlySpan<SubMeshDescriptor> desc, MeshUpdateFlags flags)
        {
            subMeshCount = desc.Length;
            for (int i = 0; i < desc.Length; i++) SetSubMesh(i, desc[i], flags);
        }

        public void SetSubMeshes(SubMeshDescriptor[] desc, int start, int count, MeshUpdateFlags flags = MeshUpdateFlags.Default)
        {
            if (desc == null) throw new ArgumentNullException(nameof(desc));
            CheckRange(desc.Length, start, count);
            SetSubMeshesSpan(desc.AsSpan(start, count), flags);
        }

        public void SetSubMeshes(SubMeshDescriptor[] desc, MeshUpdateFlags flags = MeshUpdateFlags.Default) =>
            SetSubMeshes(desc, 0, desc?.Length ?? 0, flags);

        public void SetSubMeshes(List<SubMeshDescriptor> desc, int start, int count, MeshUpdateFlags flags = MeshUpdateFlags.Default)
        {
            if (desc == null) throw new ArgumentNullException(nameof(desc));
            CheckRange(desc.Count, start, count);
            SetSubMeshesSpan(CollectionsMarshal.AsSpan(desc).Slice(start, count), flags);
        }

        public void SetSubMeshes(List<SubMeshDescriptor> desc, MeshUpdateFlags flags = MeshUpdateFlags.Default)
        {
            if (desc == null) throw new ArgumentNullException(nameof(desc));
            SetSubMeshesSpan(CollectionsMarshal.AsSpan(desc), flags);
        }

        public void SetSubMeshes<T>(NativeArray<T> desc, int start, int count, MeshUpdateFlags flags = MeshUpdateFlags.Default) where T : struct
        {
            if (UnsafeUtility.SizeOf<T>() != UnsafeUtility.SizeOf<SubMeshDescriptor>())
                throw new ArgumentException($"{typeof(T)} is not the size of a SubMeshDescriptor");
            CheckRange(desc.Length, start, count);
            unsafe
            {
                var p = (SubMeshDescriptor*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(desc) + start;
                SetSubMeshesSpan(new ReadOnlySpan<SubMeshDescriptor>(p, count), flags);
            }
        }

        public void SetSubMeshes<T>(NativeArray<T> desc, MeshUpdateFlags flags = MeshUpdateFlags.Default) where T : struct =>
            SetSubMeshes(desc, 0, desc.Length, flags);

        // ------------------------------------------------------------------ indices from native data

        public void SetIndices<T>(NativeArray<T> indices, MeshTopology topology, int submesh, bool calculateBounds = true, int baseVertex = 0) where T : struct =>
            SetIndices(indices, 0, indices.Length, topology, submesh, calculateBounds, baseVertex);

        public void SetIndices<T>(NativeArray<T> indices, int indicesStart, int indicesLength, MeshTopology topology, int submesh, bool calculateBounds = true, int baseVertex = 0) where T : struct
        {
            CheckRange(indices.Length, indicesStart, indicesLength);
            int size = UnsafeUtility.SizeOf<T>();
            if (size != 2 && size != 4) throw new ArgumentException("SetIndices with NativeArray should use type is 2 or 4 bytes in size");
            if (!CanAccessSubmesh(submesh, triangles: false) || !Readable(TrianglesOrIndices)) return;
            unsafe
            {
                byte* p = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(indices) + (long)indicesStart * size;
                if (size == 4) SetIndicesSpan(submesh, new ReadOnlySpan<int>(p, indicesLength), topology, calculateBounds, baseVertex);
                else SetIndicesSpan(submesh, new ReadOnlySpan<ushort>(p, indicesLength), topology, calculateBounds, baseVertex);
            }
        }

        public void SetIndices(ushort[] indices, int indicesStart, int indicesLength, MeshTopology topology, int submesh, bool calculateBounds = true, int baseVertex = 0)
        {
            if (!CanAccessSubmesh(submesh, triangles: false) || !Readable(TrianglesOrIndices)) return;
            SetIndicesSpan(submesh, SliceSpan(indices, indicesStart, indicesLength), topology, calculateBounds, baseVertex);
        }

        public void SetIndices(List<int> indices, int indicesStart, int indicesLength, MeshTopology topology, int submesh, bool calculateBounds = true, int baseVertex = 0)
        {
            if (!CanAccessSubmesh(submesh, triangles: false) || !Readable(TrianglesOrIndices)) return;
            SetIndicesSpan(submesh, SliceSpan(indices, indicesStart, indicesLength), topology, calculateBounds, baseVertex);
        }

        public void SetIndices(List<ushort> indices, MeshTopology topology, int submesh, bool calculateBounds = true, int baseVertex = 0)
        {
            if (!CanAccessSubmesh(submesh, triangles: false) || !Readable(TrianglesOrIndices)) return;
            if (indices == null) throw new ArgumentNullException(nameof(indices), "indices can't be null");
            SetIndicesSpan(submesh, CollectionsMarshal.AsSpan(indices), topology, calculateBounds, baseVertex);
        }

        public void SetIndices(List<ushort> indices, int indicesStart, int indicesLength, MeshTopology topology, int submesh, bool calculateBounds = true, int baseVertex = 0)
        {
            if (!CanAccessSubmesh(submesh, triangles: false) || !Readable(TrianglesOrIndices)) return;
            SetIndicesSpan(submesh, SliceSpan(indices, indicesStart, indicesLength), topology, calculateBounds, baseVertex);
        }
    }
}

namespace UnityEngine
{
    /// <summary>The channel setters' range and native-array overloads: zero-allocation span views
    /// routed into the channel span setters.</summary>
    public sealed partial class Mesh
    {
        /// <summary>A native array slice viewed as <typeparamref name="U"/> without copying (Unity
        /// takes any struct of the channel's size).</summary>
        static unsafe ReadOnlySpan<U> NativeSpan<T, U>(NativeArray<T> values, int start, int length) where T : struct where U : unmanaged
        {
            CheckRange(values.Length, start, length);
            int size = UnsafeUtility.SizeOf<T>();
            if (size != sizeof(U)) throw new ArgumentException($"{typeof(T)} must be {sizeof(U)} bytes to set {typeof(U).Name} values (it is {size})");
            byte* p = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(values) + (long)start * size;
            return new ReadOnlySpan<U>(p, length);
        }

        public void SetVertices(List<Vector3> inVertices, int start, int length) => SetVerticesSpan(SliceSpan(inVertices, start, length));
        public void SetVertices(Vector3[] inVertices, int start, int length) => SetVerticesSpan(SliceSpan(inVertices, start, length));
        public void SetVertices<T>(NativeArray<T> inVertices) where T : struct => SetVerticesSpan(NativeSpan<T, Vector3>(inVertices, 0, inVertices.Length));
        public void SetVertices<T>(NativeArray<T> inVertices, int start, int length) where T : struct => SetVerticesSpan(NativeSpan<T, Vector3>(inVertices, start, length));
        public void SetVertices<T>(NativeArray<T> inVertices, int start, int length, MeshUpdateFlags flags) where T : struct => SetVerticesSpan(NativeSpan<T, Vector3>(inVertices, start, length));

        public void SetNormals(List<Vector3> inNormals, int start, int length) => SetNormalsSpan(SliceSpan(inNormals, start, length));
        public void SetNormals(Vector3[] inNormals, int start, int length) => SetNormalsSpan(SliceSpan(inNormals, start, length));
        public void SetNormals<T>(NativeArray<T> inNormals) where T : struct => SetNormalsSpan(NativeSpan<T, Vector3>(inNormals, 0, inNormals.Length));
        public void SetNormals<T>(NativeArray<T> inNormals, int start, int length) where T : struct => SetNormalsSpan(NativeSpan<T, Vector3>(inNormals, start, length));
        public void SetNormals<T>(NativeArray<T> inNormals, int start, int length, MeshUpdateFlags flags) where T : struct => SetNormalsSpan(NativeSpan<T, Vector3>(inNormals, start, length));

        public void SetTangents(List<Vector4> inTangents, int start, int length) => SetTangentsSpan(SliceSpan(inTangents, start, length));
        public void SetTangents(Vector4[] inTangents, int start, int length) => SetTangentsSpan(SliceSpan(inTangents, start, length));
        public void SetTangents<T>(NativeArray<T> inTangents) where T : struct => SetTangentsSpan(NativeSpan<T, Vector4>(inTangents, 0, inTangents.Length));
        public void SetTangents<T>(NativeArray<T> inTangents, int start, int length) where T : struct => SetTangentsSpan(NativeSpan<T, Vector4>(inTangents, start, length));
        public void SetTangents<T>(NativeArray<T> inTangents, int start, int length, MeshUpdateFlags flags) where T : struct => SetTangentsSpan(NativeSpan<T, Vector4>(inTangents, start, length));

        public void SetColors(List<Color> inColors, int start, int length) => SetColorsFloatSpan(SliceSpan(inColors, start, length));
        public void SetColors(Color[] inColors, int start, int length) => SetColorsFloatSpan(SliceSpan(inColors, start, length));
        public void SetColors(List<Color32> inColors, int start, int length) => SetColors32Span(SliceSpan(inColors, start, length));
        public void SetColors(Color32[] inColors, int start, int length) => SetColors32Span(SliceSpan(inColors, start, length));
        public void SetColors<T>(NativeArray<T> inColors) where T : struct => SetColors(inColors, 0, inColors.Length);
        public void SetColors<T>(NativeArray<T> inColors, int start, int length, MeshUpdateFlags flags) where T : struct => SetColors(inColors, start, length);

        /// <summary>Colors as Color32 (4 bytes) or Color (16 bytes) by the element's size.</summary>
        public void SetColors<T>(NativeArray<T> inColors, int start, int length) where T : struct
        {
            if (UnsafeUtility.SizeOf<T>() == 4) SetColors32Span(NativeSpan<T, Color32>(inColors, start, length));
            else SetColorsFloatSpan(NativeSpan<T, Color>(inColors, start, length));
        }

        public void SetUVs(int channel, List<Vector2> uvs, int start, int length) => SetUVsSpan(channel, SliceSpan(uvs, start, length));
        public void SetUVs(int channel, List<Vector3> uvs, int start, int length) => SetUVsSpan(channel, SliceSpan(uvs, start, length));
        public void SetUVs(int channel, List<Vector4> uvs, int start, int length) => SetUVsSpan(channel, SliceSpan(uvs, start, length));
        public void SetUVs(int channel, Vector2[] uvs, int start, int length) => SetUVsSpan(CheckedUVChannel(channel), SliceSpan(uvs, start, length));
        public void SetUVs(int channel, Vector3[] uvs, int start, int length) => SetUVsSpan(CheckedUVChannel(channel), SliceSpan(uvs, start, length));
        public void SetUVs(int channel, Vector4[] uvs, int start, int length) => SetUVsSpan(CheckedUVChannel(channel), SliceSpan(uvs, start, length));
        public void SetUVs<T>(int channel, NativeArray<T> uvs) where T : struct => SetUVs(channel, uvs, 0, uvs.Length);
        public void SetUVs<T>(int channel, NativeArray<T> uvs, int start, int length, MeshUpdateFlags flags) where T : struct => SetUVs(channel, uvs, start, length);

        /// <summary>UVs of 1 to 4 floats by the element's size.</summary>
        public void SetUVs<T>(int channel, NativeArray<T> uvs, int start, int length) where T : struct
        {
            CheckedUVChannel(channel);
            switch (UnsafeUtility.SizeOf<T>())
            {
                case 8: SetUVsSpan(channel, NativeSpan<T, Vector2>(uvs, start, length)); break;
                case 12: SetUVsSpan(channel, NativeSpan<T, Vector3>(uvs, start, length)); break;
                case 16: SetUVsSpan(channel, NativeSpan<T, Vector4>(uvs, start, length)); break;
                default: SetUVsSpan(channel, NativeSpan<T, float>(uvs, start, length)); break;
            }
        }
    }
}
