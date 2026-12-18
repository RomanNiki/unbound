using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Unbound.Runtime
{
    internal enum YKind : byte
    {
        Null = 0,
        Scalar = 1,
        Seq = 2,
        Map = 3,
    }

    /// <summary>
    /// A node of Unity's YAML serialization, as the native side parsed it (and resolved prefabs in).
    /// Scalars are text; readers convert them by the type of the field they fill.
    /// </summary>
    internal sealed class YNode
    {
        internal static readonly YNode Null = new YNode { Kind = YKind.Null };

        internal YKind Kind;
        internal string Scalar;
        /// <summary>Optional pre-decoded bytes for large hex-encoded scalar blobs (such as
        /// <c>_typelessdata</c> / <c>image data</c>), avoiding multi-megabyte UTF-16 LOH strings
        /// during binary document decoding. <see cref="AsString"/> reconstructs lowercase hex lazily
        /// if a generic caller ever asks for the string form.</summary>
        internal byte[] RawBytes;
        internal YNode[] Items;
        internal string[] Keys;
        internal YNode[] Values;

        // Enabled only on the doctor's private trees. Loading uses the same getters with no
        // tracking allocations, and the legacy trace keeps its existing representation.
        internal bool CoverageOn;
        internal bool CoverageRead;

        internal bool IsNull => Kind == YKind.Null;

        internal YNode this[string key] => Get(key);

        /// <summary>With the <c>unread</c> trace: which of the first 64 keys a reader asked for.</summary>
        internal ulong ReadKeys;

        internal YNode Get(string key)
        {
            if (Kind != YKind.Map) return null;
            var keys = Keys;
            if (!CoverageOn && !Trace.UnreadOn)
            {
                for (int i = 0; i < keys.Length; i++)
                {
                    var k = keys[i];
                    if (ReferenceEquals(k, key) || string.Equals(k, key, StringComparison.Ordinal))
                        return Values[i];
                }
                return null;
            }
            for (int i = 0; i < keys.Length; i++)
                if (keys[i] == key)
                {
                    if (CoverageOn) Values[i].CoverageRead = true;
                    if (Trace.UnreadOn && i < 64) ReadKeys |= 1UL << i;
                    return Values[i];
                }
            return null;
        }

        internal bool TryGet(string key, out YNode value)
        {
            value = Get(key);
            return value != null;
        }

        internal int Count => Kind == YKind.Seq ? Items.Length : Kind == YKind.Map ? Keys.Length : 0;

        internal string AsString()
        {
            if (CoverageOn) CoverageRead = true;
            if (Kind != YKind.Scalar) return "";
            if (Scalar != null) return Scalar;
            if (RawBytes != null) return Scalar = Convert.ToHexString(RawBytes).ToLowerInvariant();
            return "";
        }

        internal long AsLong(long fallback = 0)
        {
            if (CoverageOn) CoverageRead = true;
            if (Kind != YKind.Scalar) return fallback;
            var s = Scalar;
            if (s != null && s.Length > 0)
            {
                int len = s.Length;
                if (len == 1)
                {
                    int digit = s[0] - '0';
                    if ((uint)digit <= 9u) return digit;
                }
                else if (len <= 18)
                {
                    int i = 0;
                    bool neg = s[0] == '-';
                    if (neg) i = 1;
                    long acc = 0;
                    bool ok = true;
                    for (; i < len; i++)
                    {
                        uint digitVal = (uint)(s[i] - '0');
                        if (digitVal > 9u) { ok = false; break; }
                        acc = acc * 10 + digitVal;
                    }
                    if (ok) return neg ? -acc : acc;
                }
            }
            return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v :
                ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u) ? unchecked((long)u) :
                double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (long)d : fallback;
        }

        internal int AsInt(int fallback = 0) => unchecked((int)AsLong(fallback));

        internal ulong AsULong() =>
            Kind == YKind.Scalar && ulong.TryParse(Scalar, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : unchecked((ulong)AsLong());

        internal double AsDouble(double fallback = 0)
        {
            if (CoverageOn) CoverageRead = true;
            if (Kind != YKind.Scalar) return fallback;
            var s = Scalar;
            if (s != null && s.Length == 1)
            {
                int digit = s[0] - '0';
                if ((uint)digit <= 9u) return digit;
            }
            switch (s)
            {
                case "-1": return -1.0;
                case "0.0": return 0.0;
                case "1.0": return 1.0;
                case "-0": case "-0.0": return -0.0;
                case "0.5": return 0.5;
                case "-0.5": return -0.5;
                case "Infinity": case "inf": return double.PositiveInfinity;
                case "-Infinity": case "-inf": return double.NegativeInfinity;
                case "NaN": case "nan": return double.NaN;
            }
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
        }

        internal float AsFloat(float fallback = 0f) => (float)AsDouble(fallback);

        internal bool AsBool(bool fallback = false)
        {
            if (Kind != YKind.Scalar) return fallback;
            switch (Scalar)
            {
                case "0": case "false": case "False": return false;
                case "1": case "true": case "True": return true;
            }
            return AsLong(fallback ? 1 : 0) != 0;
        }

        /// <summary>A child scalar's value, or a default when missing.</summary>
        internal float Float(string key, float fallback = 0f) => Get(key)?.AsFloat(fallback) ?? fallback;
        internal int Int(string key, int fallback = 0) => Get(key)?.AsInt(fallback) ?? fallback;
        internal long Long(string key, long fallback = 0) => Get(key)?.AsLong(fallback) ?? fallback;
        internal bool Bool(string key, bool fallback = false) => Get(key)?.AsBool(fallback) ?? fallback;
        internal string Str(string key, string fallback = "") => Get(key) is YNode n && n.Kind == YKind.Scalar ? n.AsString() : fallback;

        /// <summary>Returns decoded bytes for a hex-encoded scalar child (or empty array when
        /// missing/empty). Uses <see cref="RawBytes"/> directly when <see cref="YBinary"/> decoded
        /// the UTF-8 hex bytes without allocating an intermediate UTF-16 string.</summary>
        internal byte[] HexBytes(string key)
        {
            var n = Get(key);
            if (n == null || n.Kind != YKind.Scalar) return Array.Empty<byte>();
            return n.AsHexBytes();
        }

        internal byte[] AsHexBytes()
        {
            if (CoverageOn) CoverageRead = true;
            if (Kind != YKind.Scalar) return Array.Empty<byte>();
            if (RawBytes != null) return RawBytes;
            if (string.IsNullOrEmpty(Scalar) || Scalar.Length < 2) return Array.Empty<byte>();
            return Convert.FromHexString(Scalar.Length % 2 == 0 ? Scalar : Scalar.Substring(0, Scalar.Length - 1));
        }

        internal UnityEngine.Vector2 Vector2(string key) =>
            Get(key) is YNode n ? new UnityEngine.Vector2(n.Float("x"), n.Float("y")) : default;

        internal UnityEngine.Vector3 Vector3(string key, UnityEngine.Vector3 fallback = default) =>
            Get(key) is YNode n && n.Kind == YKind.Map ? new UnityEngine.Vector3(n.Float("x"), n.Float("y"), n.Float("z")) : fallback;

        internal UnityEngine.Vector4 Vector4(string key) =>
            Get(key) is YNode n ? new UnityEngine.Vector4(n.Float("x"), n.Float("y"), n.Float("z"), n.Float("w")) : default;

        internal UnityEngine.Quaternion Quaternion(string key) =>
            Get(key) is YNode n && n.Kind == YKind.Map ? new UnityEngine.Quaternion(n.Float("x"), n.Float("y"), n.Float("z"), n.Float("w", 1f)) : UnityEngine.Quaternion.identity;

        internal UnityEngine.Color Color(string key, UnityEngine.Color fallback) =>
            Get(key) is YNode n && n.Kind == YKind.Map ? new UnityEngine.Color(n.Float("r"), n.Float("g"), n.Float("b"), n.Float("a", 1f)) : fallback;

        internal UnityEngine.Rect Rect(string key) =>
            Get(key) is YNode n ? new UnityEngine.Rect(n.Float("x"), n.Float("y"), n.Float("width"), n.Float("height")) : default;

        /// <summary>`{fileID, guid, type}`.</summary>
        internal ObjectRef Ref(string key) => Get(key) is YNode n ? n.AsRef() : default;

        internal ObjectRef AsRef()
        {
            if (Kind != YKind.Map) return default;
            return new ObjectRef(Long("fileID"), Str("guid"), Int("type"));
        }

        internal IEnumerable<YNode> Seq() => Kind == YKind.Seq ? Items : Array.Empty<YNode>();

        public override string ToString()
        {
            var sb = new StringBuilder();
            Write(sb, 0);
            return sb.ToString();
        }

        void Write(StringBuilder sb, int depth)
        {
            switch (Kind)
            {
                case YKind.Null: sb.Append("~"); break;
                case YKind.Scalar: sb.Append(AsString()); break;
                case YKind.Seq:
                    sb.Append('[');
                    for (int i = 0; i < Items.Length; i++) { if (i > 0) sb.Append(", "); Items[i].Write(sb, depth + 1); }
                    sb.Append(']');
                    break;
                case YKind.Map:
                    sb.Append('{');
                    for (int i = 0; i < Keys.Length; i++) { if (i > 0) sb.Append(", "); sb.Append(Keys[i]).Append(": "); Values[i].Write(sb, depth + 1); }
                    sb.Append('}');
                    break;
            }
        }

        // ------------------------------------------------------------------ construction

        internal static YNode MakeScalar(string s) => new YNode { Kind = YKind.Scalar, Scalar = s };

        /// <summary>A JSON tree as the native side writes serialized objects (scalars as text,
        /// references as {fileID, guid}) as a node of the same shape.</summary>
        internal static YNode FromJson(System.Text.Json.JsonElement value, bool track = false)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    var keys = new List<string>();
                    var values = new List<YNode>();
                    foreach (var p in value.EnumerateObject()) { keys.Add(p.Name); values.Add(FromJson(p.Value, track)); }
                    return new YNode { Kind = YKind.Map, Keys = keys.ToArray(), Values = values.ToArray(), CoverageOn = track };
                case JsonValueKind.Array:
                    int length = value.GetArrayLength();
                    var items = length == 0 ? Array.Empty<YNode>() : new YNode[length];
                    int i = 0;
                    foreach (var item in value.EnumerateArray()) items[i++] = FromJson(item, track);
                    return new YNode { Kind = YKind.Seq, Items = items, CoverageOn = track };
                case JsonValueKind.Null: return new YNode { Kind = YKind.Null, CoverageOn = track };
                default: return new YNode
                {
                    Kind = YKind.Scalar,
                    Scalar = value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString(),
                    CoverageOn = track,
                };
            }
        }

        internal static YNode MakeMap(params (string, YNode)[] entries)
        {
            var node = new YNode { Kind = YKind.Map, Keys = new string[entries.Length], Values = new YNode[entries.Length] };
            for (int i = 0; i < entries.Length; i++)
            {
                node.Keys[i] = entries[i].Item1;
                node.Values[i] = entries[i].Item2;
            }
            return node;
        }
    }

    /// <summary>A reference as the serialized data writes it.</summary>
    internal readonly struct ObjectRef
    {
        internal readonly long FileId;
        internal readonly string Guid;
        internal readonly int Type;

        internal ObjectRef(long fileId, string guid, int type)
        {
            FileId = fileId;
            Guid = string.IsNullOrEmpty(guid) || guid == "00000000000000000000000000000000" ? null : guid;
            Type = type;
        }

        internal bool IsNull => FileId == 0;
        internal bool IsLocal => Guid == null;

        public override string ToString() => $"{{fileID: {FileId}, guid: {Guid}, type: {Type}}}";
    }

    /// <summary>One object document of a resolved file (prefab instances already expanded).</summary>
    internal sealed class YDocument
    {
        internal int ClassId;
        internal long FileId;
        internal bool Stripped;
        internal string TypeName;
        internal YNode Body;
    }

    /// <summary>Decodes the native side's binary encoding of parsed Unity YAML files.</summary>
    internal static unsafe class YBinary
    {
        struct InternSlot
        {
            internal uint Hash;
            internal byte[] Utf8;
            internal string Value;
        }

        const int InternMask = 1023;
        const int MaxInternBytes = 40;
        static readonly InternSlot[] s_CommonStrings = BuildCommonStringTable();

        static InternSlot[] BuildCommonStringTable()
        {
            string[] common =
            {
                "0", "1", "-1", "2", "3", "4", "0.0", "1.0", "0.5", "-0.5",
                "fileID", "guid", "type", "rid", "references", "data", "first", "second",
                "x", "y", "z", "w", "r", "g", "b", "a", "rgba", "width", "height",
                "serializedVersion", "Untagged",
                "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset",
                "m_GameObject", "m_Name", "m_Enabled", "m_IsActive", "m_Layer", "m_TagString",
                "m_StaticEditorFlags", "m_NavMeshLayer", "m_Icon", "m_HideFlags", "m_Component", "component",
                "m_Father", "m_Children", "m_LocalPosition", "m_LocalRotation", "m_LocalScale",
                "m_ConstrainProportionsScale", "m_LocalEulerAnglesHint", "m_RootOrder",
                "m_AnchorMin", "m_AnchorMax", "m_AnchoredPosition", "m_SizeDelta", "m_Pivot",
                "m_Script", "m_EditorClassIdentifier", "m_EditorHideFlags",
                "m_Mesh", "m_Materials", "m_CastShadows", "m_ReceiveShadows", "m_DynamicOccludee",
                "m_StaticShadowCaster", "m_MotionVectors", "m_LightProbeUsage", "m_ReflectionProbeUsage",
                "m_RayTracingMode", "m_RayTraceProcedural", "m_RenderingLayerMask", "m_RendererPriority",
                "m_LightmapIndex", "m_LightmapIndexDynamic", "m_LightmapTilingOffset", "m_LightmapTilingOffsetDynamic",
                "m_ScaleInLightmap", "m_ReceiveGI", "m_PreserveUVs", "m_IgnoreNormalsForChartDetection",
                "m_ImportantGI", "m_StitchLightmapSeams", "m_SelectedEditorRenderState", "m_MinimumChartSize",
                "m_AutoUVMaxDistance", "m_AutoUVMaxAngle", "m_LightmapParameters",
                "m_SortingLayerID", "m_SortingLayer", "m_SortingOrder", "m_AdditionalVertexStreams",
                "m_ProbeAnchor", "m_LightProbeVolumeOverride", "m_StitchLightmapSeams",
                "m_Bones", "m_RootBone", "m_AABB", "m_Center", "m_Extent", "m_Quality",
                "m_UpdateWhenOffscreen", "m_SkinnedMotionVectors", "m_BlendShapeWeights",
                "m_Controller", "m_Avatar", "m_ApplyRootMotion", "m_LinearVelocityBlending",
                "m_AnimatePhysics", "m_UpdateMode", "m_CullingMode", "m_HasTransformHierarchy",
                "m_AllowConstantClipSamplingOptimization", "m_KeepAnimatorStateOnDisable",
                "m_Color", "m_Sprite", "m_Material", "m_RaycastTarget", "m_RaycastPadding", "m_Maskable",
                "m_OnCullStateChanged", "m_Type", "m_PreserveAspect", "m_FillCenter", "m_FillMethod",
                "m_FillAmount", "m_FillClockwise", "m_FillOrigin", "m_UseSpriteMesh", "m_PixelsPerUnitMultiplier",
                "m_Size", "m_IsTrigger", "m_ProvidesContacts", "m_IncludeLayers", "m_ExcludeLayers",
                "m_LayerOverridePriority", "m_Convex", "m_CookingOptions", "m_SkinWidth",
                "m_Mass", "m_Drag", "m_AngularDrag", "m_UseGravity", "m_IsKinematic", "m_Interpolate",
                "m_Constraints", "m_CollisionDetection", "m_Radius", "m_Height", "m_Direction",
                "GameObject", "Transform", "RectTransform", "MeshFilter", "MeshRenderer",
                "SkinnedMeshRenderer", "MonoBehaviour", "Material", "Mesh", "AnimationClip", "Animator",
                "BoxCollider", "SphereCollider", "CapsuleCollider", "MeshCollider", "Rigidbody",
                "ParticleSystem", "ParticleSystemRenderer", "CanvasRenderer", "Canvas", "Light", "Camera",
                "_typelessdata", "image data", "m_SourceTextureData", "m_IndexBuffer", "m_FontData",
                "inSlope", "outSlope", "tangentMode", "weightedMode", "inWeight", "outWeight", "time", "value",
                "m_Curve", "m_PreInfinity", "m_PostInfinity", "m_RotationOrder", "m_SerializedVersion",
            };
            var slots = new InternSlot[InternMask + 1];
            foreach (var s in common)
            {
                var bytes = Encoding.UTF8.GetBytes(s);
                if (bytes.Length == 0 || bytes.Length > MaxInternBytes) continue;
                uint h = HashBytes(bytes);
                int idx = (int)(h & InternMask);
                while (slots[idx].Value != null)
                {
                    if (slots[idx].Value == s) goto next;
                    idx = (idx + 1) & InternMask;
                }
                slots[idx] = new InternSlot { Hash = h, Utf8 = bytes, Value = s };
            next:;
            }
            return slots;
        }

        static uint HashBytes(byte[] bytes)
        {
            uint h = 2166136261u;
            for (int i = 0; i < bytes.Length; i++)
                h = (h ^ bytes[i]) * 16777619u;
            return h;
        }

        static string TryInternUtf8(byte* src, int length)
        {
            if ((uint)(length - 1) >= MaxInternBytes) return null;
            uint h = 2166136261u;
            for (int i = 0; i < length; i++)
                h = (h ^ src[i]) * 16777619u;
            var slots = s_CommonStrings;
            int idx = (int)(h & InternMask);
            while (true)
            {
                ref var slot = ref slots[idx];
                if (slot.Value == null) return null;
                if (slot.Hash == h && slot.Utf8.Length == length
                    && new ReadOnlySpan<byte>(src, length).SequenceEqual(slot.Utf8))
                    return slot.Value;
                idx = (idx + 1) & InternMask;
            }
        }

        internal static List<YDocument> DecodeDocuments(byte* data, long length)
        {
            var reader = new Reader(data, length);
            uint magic = reader.ReadU32();
            if (magic == 0x32425955) // "UYB2"
            {
                uint stringCount = reader.ReadU32();
                if (stringCount > (ulong)(length / 4))
                    throw new FormatException("bad string table size");
                var strings = stringCount == 0 ? Array.Empty<string>() : new string[stringCount];
                bool[] hexBlobKeys = null;
                for (uint i = 0; i < stringCount; i++)
                {
                    var s = reader.ReadString();
                    strings[i] = s;
                    if (Reader.IsHexBlobKey(s))
                        (hexBlobKeys ??= new bool[stringCount])[i] = true;
                }
                var scalarNodes = stringCount == 0 ? Array.Empty<YNode>() : new YNode[stringCount];
                uint count = reader.ReadU32();
                var docs = new List<YDocument>((int)count);
                for (uint i = 0; i < count; i++)
                {
                    var doc = new YDocument
                    {
                        ClassId = reader.ReadI32(),
                        FileId = reader.ReadI64(),
                        Stripped = reader.ReadU8() != 0,
                        TypeName = reader.ReadTableString(strings),
                    };
                    doc.Body = reader.ReadIndexedNode(strings, scalarNodes, hexBlobKeys);
                    docs.Add(doc);
                }
                return docs;
            }
            if (magic != 0x31425955) // "UYB1"
                throw new FormatException("not a Unbound YAML buffer");
            uint legacyCount = reader.ReadU32();
            var legacyDocs = new List<YDocument>((int)legacyCount);
            for (uint i = 0; i < legacyCount; i++)
            {
                var doc = new YDocument
                {
                    ClassId = reader.ReadI32(),
                    FileId = reader.ReadI64(),
                    Stripped = reader.ReadU8() != 0,
                    TypeName = reader.ReadString(),
                };
                doc.Body = reader.ReadNode();
                legacyDocs.Add(doc);
            }
            return legacyDocs;
        }

        internal static YNode DecodeValue(byte* data, long length)
        {
            var reader = new Reader(data, length);
            return reader.ReadNode();
        }

        ref struct Reader
        {
            readonly byte* m_Data;
            readonly long m_Length;
            long m_Position;

            internal Reader(byte* data, long length)
            {
                m_Data = data;
                m_Length = length;
                m_Position = 0;
            }

            void Need(long n)
            {
                if (m_Position + n > m_Length) throw new FormatException("truncated YAML buffer");
            }

            internal byte ReadU8()
            {
                Need(1);
                return m_Data[m_Position++];
            }

            internal uint ReadU32()
            {
                Need(4);
                uint v = *(uint*)(m_Data + m_Position);
                m_Position += 4;
                return v;
            }

            internal int ReadI32() => unchecked((int)ReadU32());

            internal long ReadI64()
            {
                Need(8);
                long v = *(long*)(m_Data + m_Position);
                m_Position += 8;
                return v;
            }

            internal string ReadString()
            {
                uint length = ReadU32();
                Need(length);
                if (length == 0) return "";
                byte* src = m_Data + m_Position;
                m_Position += length;
                return TryInternUtf8(src, (int)length) ?? Encoding.UTF8.GetString(src, (int)length);
            }

            internal string ReadTableString(string[] table)
            {
                uint idx = ReadU32();
                if (idx >= (uint)table.Length) throw new FormatException("bad string table index");
                return table[idx];
            }

            /// <summary>Keys whose large inline hex-string values (e.g. TMP SDF font atlases,
            /// serialized textures, mesh buffers) are decoded straight from UTF-8 bytes into
            /// <see cref="YNode.RawBytes"/> instead of allocating a 4x-larger UTF-16 string on the LOH.</summary>
            internal static bool IsHexBlobKey(string key) =>
                key == "_typelessdata"
                || key == "image data"
                || key == "m_SourceTextureData"
                || key == "m_IndexBuffer"
                || key == "m_FontData";

            static int HexNibble(byte b)
            {
                if ((uint)(b - '0') <= 9u) return b - '0';
                uint lower = (uint)(b | 0x20) - 'a';
                return lower <= 5u ? (int)lower + 10 : -1;
            }

            /// <summary>Attempts to decode an inline UTF-8 hex string directly into <c>byte[]</c>
            /// when it is large enough to matter (&gt;= 1024 hex chars) and contains pure hex digits.
            /// Falls back to a normal string (e.g., when <c>image data</c> is an integer length in
            /// YAML Texture2D rather than hex bytes).</summary>
            internal YNode ReadInlineScalar(bool preferHexBytes)
            {
                uint length = ReadU32();
                Need(length);
                byte* src = m_Data + m_Position;
                m_Position += length;
                if (length == 0)
                    return new YNode { Kind = YKind.Scalar, Scalar = "" };
                if (preferHexBytes && length >= 1024)
                {
                    int pairs = (int)(length >> 1);
                    // Validate all bytes are ASCII hex digits before committing to RawBytes
                    // (a trailing odd hex char is allowed and ignored by callers, matching
                    // Convert.FromHexString truncation behavior).
                    var decoded = new byte[pairs];
                    bool allHex = true;
                    for (int i = 0; i < pairs; i++)
                    {
                        int hi = HexNibble(src[i << 1]);
                        int lo = HexNibble(src[(i << 1) + 1]);
                        if ((hi | lo) < 0)
                        {
                            allHex = false;
                            break;
                        }
                        decoded[i] = (byte)((hi << 4) | lo);
                    }
                    if (allHex && ((length & 1) == 0 || HexNibble(src[length - 1]) >= 0))
                        return new YNode { Kind = YKind.Scalar, RawBytes = decoded };
                }
                return new YNode { Kind = YKind.Scalar, Scalar = Encoding.UTF8.GetString(src, (int)length) };
            }

            internal YNode ReadIndexedNode(string[] table, YNode[] scalarNodes, bool[] hexBlobKeys, bool preferHexBytes = false)
            {
                var kind = ReadU8();
                switch (kind)
                {
                    case (byte)YKind.Null:
                        return YNode.Null;
                    case (byte)YKind.Scalar:
                    {
                        uint idx = ReadU32();
                        if (idx >= (uint)table.Length) throw new FormatException("bad string table index");
                        return scalarNodes[idx] ??= new YNode { Kind = YKind.Scalar, Scalar = table[idx] };
                    }
                    case 4:
                        return ReadInlineScalar(preferHexBytes);
                    case 5:
                    {
                        uint n = ReadU32();
                        Need(n);
                        var bytes = n == 0 ? Array.Empty<byte>() : new byte[n];
                        if (n > 0)
                            new ReadOnlySpan<byte>(m_Data + m_Position, (int)n).CopyTo(bytes);
                        m_Position += n;
                        return new YNode { Kind = YKind.Scalar, RawBytes = bytes };
                    }
                    case (byte)YKind.Seq:
                    {
                        uint n = ReadU32();
                        var items = n == 0 ? Array.Empty<YNode>() : new YNode[n];
                        for (uint i = 0; i < n; i++) items[i] = ReadIndexedNode(table, scalarNodes, hexBlobKeys);
                        return new YNode { Kind = YKind.Seq, Items = items };
                    }
                    case (byte)YKind.Map:
                    {
                        uint n = ReadU32();
                        var keys = n == 0 ? Array.Empty<string>() : new string[n];
                        var values = n == 0 ? Array.Empty<YNode>() : new YNode[n];
                        for (uint i = 0; i < n; i++)
                        {
                            uint keyIdx = ReadU32();
                            if (keyIdx >= (uint)table.Length) throw new FormatException("bad string table index");
                            keys[i] = table[keyIdx];
                            values[i] = ReadIndexedNode(table, scalarNodes, hexBlobKeys, hexBlobKeys != null && hexBlobKeys[keyIdx]);
                        }
                        return new YNode { Kind = YKind.Map, Keys = keys, Values = values };
                    }
                    default:
                        throw new FormatException($"bad node tag {kind}");
                }
            }

            internal YNode ReadNode(bool preferHexBytes = false)
            {
                var kind = (YKind)ReadU8();
                switch (kind)
                {
                    case YKind.Null:
                        return YNode.Null;
                    case YKind.Scalar:
                        return ReadInlineScalar(preferHexBytes);
                    case YKind.Seq:
                    {
                        uint n = ReadU32();
                        var items = n == 0 ? Array.Empty<YNode>() : new YNode[n];
                        for (uint i = 0; i < n; i++) items[i] = ReadNode();
                        return new YNode { Kind = YKind.Seq, Items = items };
                    }
                    case YKind.Map:
                    {
                        uint n = ReadU32();
                        var keys = n == 0 ? Array.Empty<string>() : new string[n];
                        var values = n == 0 ? Array.Empty<YNode>() : new YNode[n];
                        for (uint i = 0; i < n; i++)
                        {
                            string key = ReadString();
                            keys[i] = key;
                            values[i] = ReadNode(IsHexBlobKey(key));
                        }
                        return new YNode { Kind = YKind.Map, Keys = keys, Values = values };
                    }
                    default:
                        throw new FormatException($"bad node tag {(byte)kind}");
                }
            }
        }
    }
}
