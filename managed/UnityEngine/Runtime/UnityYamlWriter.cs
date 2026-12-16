using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>
    /// Unity's text serialization writer primitives and managed-reference id table.
    /// High-level asset document writing (<see cref="Write(Object[])"/> / <see cref="WritesNew"/>)
    /// is registered by <c>UnityEditor.CoreModule</c>.
    /// </summary>
    internal static class UnityYamlWriter
    {
        internal static Func<Object[], Dictionary<Object, long>, string> WriteObjectsDelegate;
        internal static Func<Object, bool> WritesNewDelegate;

        internal static string Write(Object[] objects)
        {
            var ids = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);
            long next = 1;
            foreach (var o in objects)
                if (o != null && !ids.ContainsKey(o)) ids[o] = next++;
            return Write(objects, ids);
        }

        internal static string Write(Object[] objects, Dictionary<Object, long> ids)
        {
            if (WriteObjectsDelegate == null)
                throw new NotSupportedException("UnityYamlWriter.Write requires UnityEditor.CoreModule.");
            return WriteObjectsDelegate(objects, ids);
        }

        internal static bool WritesNew(Object o) => WritesNewDelegate != null && WritesNewDelegate(o);

        /// <summary>Writes one document's fields. References to objects of the same file are by
        /// <c>ids</c>; to assets in <c>assets</c> (an import's own meshes and materials) by their GUID
        /// and file id; to other assets by where the asset database has them.</summary>
        internal sealed class Writer
        {
            internal StringBuilder m_Out;
            readonly Dictionary<Object, long> m_Ids;
            readonly Dictionary<Object, (string Guid, long FileId)> m_Assets;
            readonly Dictionary<Object, string> m_Located;

            /// <summary>Overrides how a reference is written (null: as usual).</summary>
            readonly Func<Object, string> m_References;
            /// <summary>Where assets are, for a save (null: looked up per reference).</summary>
            readonly AssetDatabaseRuntime.Locations m_Locations;

            /// <summary>What a reference to an asset Unbound cannot locate is written as when
            /// <see cref="m_Locations"/> is given: a save then keeps the file's reference
            /// (<see cref="SceneFiles.Overlay"/>).</summary>
            internal const string UnlocatedReference = "{fileID: unlocated}";

            /// <summary><paramref name="located"/>: references to other files' objects found
            /// before, kept for writers that write many documents.</summary>
            internal Writer(StringBuilder output, Dictionary<Object, long> ids, Dictionary<Object, (string Guid, long FileId)> assets = null,
                Dictionary<Object, string> located = null)
                : this(output, ids, assets, located, null, null) { }

            /// <summary>A save's writer: <paramref name="references"/> overrides how references are
            /// written, <paramref name="locations"/> names assets.</summary>
            internal Writer(StringBuilder output, Dictionary<Object, long> ids, Dictionary<Object, (string Guid, long FileId)> assets,
                Func<Object, string> references, AssetDatabaseRuntime.Locations locations)
                : this(output, ids, assets, null, references, locations) { }

            Writer(StringBuilder output, Dictionary<Object, long> ids, Dictionary<Object, (string Guid, long FileId)> assets,
                Dictionary<Object, string> located, Func<Object, string> references, AssetDatabaseRuntime.Locations locations)
            {
                m_Out = output;
                m_Ids = ids;
                m_Assets = assets;
                m_Located = located;
                m_References = references;
                m_Locations = locations;
            }

            internal void Indent(int level) => m_Out.Append(' ', level * 2);

            // Typed fields of native objects, at the document's top level unless a level is given.
            internal void Raw(string key, string raw, int level = 1) => Line(level, key, raw);
            internal void Float(string key, float value, int level = 1) => Line(level, key, F(value));
            internal void Int(string key, long value, int level = 1) => Line(level, key, value.ToString(CultureInfo.InvariantCulture));
            internal void Bool(string key, bool value, int level = 1) => Line(level, key, value ? "1" : "0");
            internal void Vector3(string key, Vector3 value, int level = 1) => Line(level, key, Flow(value, typeof(Vector3), Shape.Vector3));
            internal void Vector3Int(string key, Vector3Int value, int level = 1) => Line(level, key, Flow(value, typeof(Vector3Int), Shape.Vector3Int));
            internal void Quaternion(string key, Quaternion value, int level = 1) => Line(level, key, Flow(value, typeof(Quaternion), Shape.Quaternion));
            internal void Vector2(string key, Vector2 value, int level = 1) => Line(level, key, Flow(value, typeof(Vector2), Shape.Vector2));
            internal void Color(string key, Color value, int level = 1) => Line(level, key, Flow(value, typeof(Color), Shape.Color));
            internal void Vector4(string key, Vector4 value, int level = 1) => Line(level, key, Flow(value, typeof(Vector4), Shape.Vector4));
            internal void Matrix(string key, Matrix4x4 value, int level = 1)
            {
                Key(key, level);
                Block(value, Shape.Matrix4x4, level + 1);
            }
            internal void Rect(string key, Rect value, int level = 1)
            {
                Key(key, level);
                Block(value, Shape.Rect, level + 1);
            }
            internal void Ref(string key, Object value, int level = 1, Object missingOwner = null)
            {
                if (missingOwner != null && MissingReferences.HasAny(missingOwner))
                {
                    if (value != null)
                        MissingReferences.Clear(missingOwner, key);
                    else if (MissingReferences.TryGet(missingOwner, key, out var unresolved))
                    {
                        Line(level, key, ReferenceText(unresolved));
                        return;
                    }
                }
                Line(level, key, Reference(value));
            }
            internal void Mask(string key, int bits, int level = 1)
            {
                Indent(level);
                m_Out.Append(key).Append(":\n");
                Line(level + 1, "serializedVersion", "2");
                Line(level + 1, "m_Bits", ((uint)bits).ToString(CultureInfo.InvariantCulture));
            }

            /// <summary>A list of references (<c>m_Materials</c>, <c>m_Children</c>): flow items at
            /// the key's indentation.</summary>
            internal void RefList<T>(string key, IEnumerable<T> values, int level = 1, Object missingOwner = null) where T : Object
            {
                int start = m_Out.Length;
                Indent(level);
                m_Out.Append(key).Append(":\n");
                bool checkMissing = missingOwner != null && MissingReferences.HasAny(missingOwner);
                int items = 0;
                foreach (var value in values)
                {
                    Indent(level);
                    string text;
                    if (checkMissing)
                    {
                        string path = key + ".Array.data[" + items.ToString(CultureInfo.InvariantCulture) + "]";
                        if (value != null)
                        {
                            MissingReferences.Clear(missingOwner, path);
                            text = Reference(value);
                        }
                        else if (MissingReferences.TryGet(missingOwner, path, out var unresolved))
                        {
                            text = ReferenceText(unresolved);
                        }
                        else
                        {
                            text = Reference(value);
                        }
                    }
                    else
                    {
                        text = Reference(value);
                    }
                    m_Out.Append("- ").Append(text).Append('\n');
                    items++;
                }
                if (items == 0)
                {
                    m_Out.Length = start;
                    Line(level, key, "[]");
                }
            }

            /// <summary>A sequence item's first field, the dash at the key's indentation
            /// (<c>- key: value</c>); its further fields go at <c>level + 1</c>.</summary>
            /// <summary>A list of scalars written as they are given (numbers already formatted).</summary>
            internal void Scalars(string key, IEnumerable<string> values, int level = 1)
            {
                int start = m_Out.Length;
                Indent(level);
                m_Out.Append(key).Append(":\n");
                int items = 0;
                foreach (var value in values)
                {
                    Indent(level);
                    m_Out.Append("- ").Append(value).Append('\n');
                    items++;
                }
                if (items == 0)
                {
                    m_Out.Length = start;
                    Line(level, key, "[]");
                }
            }

            internal void Item(string key, string value, int level)
            {
                Indent(level);
                m_Out.Append("- ").Append(key).Append(':');
                m_Out.Append(value.Length > 0 ? " " + value : " ").Append('\n');
            }

            internal void Key(string key, int level)
            {
                Indent(level);
                m_Out.Append(key).Append(":\n");
            }

            internal static string Number(float value) => F(value);
            internal string ReferenceText(Object value) => Reference(value);

            /// <summary>A reference kept as read (an asset Unbound does not load).</summary>
            internal static string ReferenceText(ObjectRef value) =>
                value.IsNull ? "{fileID: 0}"
                : value.Guid == null ? $"{{fileID: {value.FileId}}}"
                : $"{{fileID: {value.FileId}, guid: {value.Guid}, type: {value.Type}}}";

            /// <summary>The fields every object's document starts with: its hide flags and no prefab links.</summary>
            internal void ObjectHeader(Object o)
            {
                Line(1, "m_ObjectHideFlags", ((uint)o.HideFlagsNoThrow).ToString(CultureInfo.InvariantCulture));
                Line(1, "m_CorrespondingSourceObject", "{fileID: 0}");
                Line(1, "m_PrefabInstance", "{fileID: 0}");
                Line(1, "m_PrefabAsset", "{fileID: 0}");
            }

            internal string MonoScriptReference(Type type)
            {
                var script = EditorHooks.Current.GetMonoScriptFromType(type);
                if (script != null) return Reference(script);
                if (GameDomain.ScriptOf(type) is { } project)
                    return $"{{fileID: {project.FileId}, guid: {project.Guid}, type: 3}}";
                if (EngineScripts.ScriptOf(type) is { } builtin)
                    return $"{{fileID: {builtin.FileId}, guid: {builtin.Guid}, type: 0}}";
                return "{fileID: 0}";
            }

            internal void Header(Object o)
            {
                ObjectHeader(o);
                Line(1, "m_GameObject", o is Component c ? Reference(c.gameObject) : "{fileID: 0}");
                Line(1, "m_Enabled", o is Behaviour b && !b.enabled ? "0" : "1");
                Line(1, "m_EditorHideFlags", "0");
                Line(1, "m_Script", MonoScriptReference(o.GetType()));
                // A component's document names nothing (its GameObject has the name).
                String("m_Name", o is Component ? "" : o.name);
                Line(1, "m_EditorClassIdentifier", "");
            }

            /// <summary>A physics material's whole body (matches the Unity 6000.0.71f1 Editor,
            /// tests/projects/scenesave create-assets Bouncy.physicMaterial).</summary>
            internal void PhysicsMaterialBody(PhysicsMaterial m)
            {
                ObjectHeader(m);
                String("m_Name", m.name);
                Int("serializedVersion", PhysicsMaterialSerializedVersion);
                Float("m_DynamicFriction", m.dynamicFriction);
                Float("m_StaticFriction", m.staticFriction);
                Float("m_Bounciness", m.bounciness);
                Int("m_FrictionCombine", (int)m.frictionCombine);
                Int("m_BounceCombine", (int)m.bounceCombine);
            }

            /// <summary>A readable texture's whole body: its size, format, mip count and sampler
            /// settings and its raw data, every mip (matches the Unity 6000.0.71f1 Editor,
            /// tests/projects/scenesave engine-assets Mipped, Linear, Alpha, create-assets Tex).</summary>
            internal void Texture2DBody(Texture2D t)
            {
                var data = t.GetRawTextureData();
                ObjectHeader(t);
                String("m_Name", t.name);
                Key("m_ImageContentsHash", 1);
                Int("serializedVersion", 2, 2);
                Line(2, "Hash", NoImageContentsHash);
                Bool("m_IsAlphaChannelOptional", false);
                Int("serializedVersion", Texture2DSerializedVersion);
                Int("m_Width", t.width);
                Int("m_Height", t.height);
                Int("m_CompleteImageSize", data.Length);
                Int("m_MipsStripped", 0);
                Int("m_TextureFormat", (int)t.format);
                Int("m_MipCount", t.mipmapCount);
                Bool("m_IsReadable", t.isReadable);
                Bool("m_IsPreProcessed", false);
                Bool("m_IgnoreMipmapLimit", t.ignoreMipmapLimit);
                t.EnsureImportedMipmapLimitGroup();
                String("m_MipmapLimitGroupName", t.m_MipmapLimitGroupName ?? "");
                Bool("m_StreamingMipmaps", false);
                Int("m_StreamingMipmapsPriority", 0);
                Bool("m_VTOnly", false);
                Bool("m_AlphaIsTransparency", t.alphaIsTransparency);
                Int("m_ImageCount", 1);
                Int("m_TextureDimension", (int)UnityEngine.Rendering.TextureDimension.Tex2D);
                Key("m_TextureSettings", 1);
                Int("serializedVersion", 2, 2);
                Int("m_FilterMode", (int)t.filterMode, 2);
                Int("m_Aniso", t.anisoLevel, 2);
                Float("m_MipBias", t.mipMapBias, 2);
                Int("m_WrapU", (int)t.wrapModeU, 2);
                Int("m_WrapV", (int)t.wrapModeV, 2);
                Int("m_WrapW", (int)t.wrapModeW, 2);
                Int("m_LightmapFormat", 0);
                // The color space the data is in: 1 for sRGB, 0 for a linear texture.
                Int("m_ColorSpace", t.m_Linear ? 0 : 1);
                Line(1, "m_PlatformBlob", "");
                Int("image data", data.Length);
                Line(1, "_typelessdata", Convert.ToHexString(data).ToLowerInvariant());
                StreamData();
            }

            /// <summary>A texture's or mesh's data kept in the file itself (no streaming file).</summary>
            internal void StreamData()
            {
                Key("m_StreamData", 1);
                Int("serializedVersion", 2, 2);
                Int("offset", 0, 2);
                Int("size", 0, 2);
                Line(2, "path", "");
            }

            /// <summary>The image contents hash of a texture made by script: none.</summary>
            const string NoImageContentsHash = "00000000000000000000000000000000";

            /// <summary>The texture's serialized version in the release's files.</summary>
            const int Texture2DSerializedVersion = 3;

            /// <summary>The physics material's serialized version in the release's files.</summary>
            const int PhysicsMaterialSerializedVersion = 2;

            /// <summary>A script object's whole body: the header, its serialized fields (after its
            /// OnBeforeSerialize) and the managed references they hold.</summary>
            internal void ScriptBody(Object o)
            {
                Header(o);
                BeforeSerialize(o);
                Fields(o, o.GetType(), 1);
                References(1);
            }

            static void BeforeSerialize(object o)
            {
                if (o is not ISerializationCallbackReceiver receiver) return;
                try { receiver.OnBeforeSerialize(); }
                catch (Exception e) { Debug.LogException(e); }
            }

            internal void SequenceValue(int level, string value)
            {
                Indent(level);
                m_Out.Append("- ").Append(value).Append('\n');
            }

            internal void Line(int level, string key, string value)
            {
                Indent(level);
                m_Out.Append(key).Append(':');
                if (value.Length > 0) m_Out.Append(' ').Append(value);
                else m_Out.Append(' ');
                m_Out.Append('\n');
            }

            // ------------------------------------------------------------ managed references

            /// <summary>The managed references of the document being written, by object, in the order
            /// they were first written; whether a null one was (the reserved id -2); whether the
            /// document has [SerializeReference] fields at all (it then gets a references block).</summary>
            readonly Dictionary<object, long> m_Rids = new Dictionary<object, long>(ReferenceEqualityComparer.Instance);
            readonly List<object> m_Referenced = new List<object>();
            bool m_NullReference, m_HasManagedReferences;

            string Rid(object value)
            {
                m_HasManagedReferences = true;
                if (value == null)
                {
                    m_NullReference = true;
                    return ManagedReferenceIds.Null.ToString(CultureInfo.InvariantCulture);
                }
                if (!m_Rids.TryGetValue(value, out var rid))
                {
                    rid = ManagedReferenceIds.For(value, m_Rids.Values);
                    m_Rids[value] = rid;
                    m_Referenced.Add(value);
                }
                return rid.ToString(CultureInfo.InvariantCulture);
            }

            /// <summary>Whether a field written so far is a managed reference, whose data
            /// <see cref="References"/> writes.</summary>
            internal bool HasManagedReferences => m_HasManagedReferences;

            /// <summary>The document's references block (Unity 2021.2+ version 2), when it has
            /// [SerializeReference] fields: the null entry, then each referenced object by
            /// ascending id with its type and data (written first, so references found inside the
            /// data are listed too).</summary>
            internal void References(int level)
            {
                if (!m_HasManagedReferences) return;
                var data = new Dictionary<object, string>(ReferenceEqualityComparer.Instance);
                var outer = m_Out;
                for (int i = 0; i < m_Referenced.Count; i++)
                {
                    var o = m_Referenced[i];
                    var sb = new StringBuilder();
                    m_Out = sb;
                    BeforeSerialize(o);
                    Fields(o, o.GetType(), level + 3);
                    data[o] = sb.ToString();
                }
                m_Out = outer;
                Key("references", level);
                Line(level + 1, "version", "2");
                if (!m_NullReference && m_Referenced.Count == 0)
                {
                    Line(level + 1, "RefIds", "[]");
                    return;
                }
                Key("RefIds", level + 1);
                if (m_NullReference)
                {
                    Item("rid", ManagedReferenceIds.Null.ToString(CultureInfo.InvariantCulture), level + 1);
                    Line(level + 2, "type", "{class: , ns: , asm: }");
                }
                var ordered = new List<object>(m_Referenced);
                ordered.Sort((a, b) => m_Rids[a].CompareTo(m_Rids[b]));
                foreach (var o in ordered)
                {
                    Item("rid", m_Rids[o].ToString(CultureInfo.InvariantCulture), level + 1);
                    Line(level + 2, "type", ManagedReferenceIds.TypeText(o.GetType()));
                    if (data[o].Length == 0) Line(level + 2, "data", "");
                    else
                    {
                        Key("data", level + 2);
                        m_Out.Append(data[o]);
                    }
                }
            }

            // ------------------------------------------------------------ fields

            /// <summary>When true, writes primitive/enum arrays as YAML sequences instead of packed
            /// hex strings (used by <c>PrefabValues</c> so array property paths
            /// <c>.Array.size</c>/<c>.Array.data[i]</c> flatten and apply cleanly).</summary>
            internal bool ExpandHexArrays;

            Object m_MissingOwner;
            bool m_TrackMissing;
            List<MissingPathSegment> m_MissingPath;
            int m_MissingPathStart;

            internal void Fields(object obj, Type type, int level, bool guiStatePayload = false)
            {
                bool isRoot = obj is Object;
                Object prevOwner = m_MissingOwner;
                bool prevTrack = m_TrackMissing;
                int prevPathStart = m_MissingPathStart;
                int prevPathCount = m_MissingPath?.Count ?? 0;
                if (isRoot)
                {
                    m_MissingOwner = (Object)obj;
                    m_TrackMissing = MissingReferences.HasAny(m_MissingOwner);
                    m_MissingPathStart = prevPathCount;
                }
                try
                {
                    foreach (var member in SerializationRules.Members(type, guiStatePayload))
                    {
                        var value = member.Field.GetValue(obj);
                        if (member.Shape == Shape.ManagedReference)
                        {
                            Key(member.Name, level);
                            Line(level + 1, "rid", Rid(value));
                            continue;
                        }
                        if (m_TrackMissing && member.Shape == Shape.UnityObject)
                        {
                            var path = MissingReferences.FormatPath(m_MissingPath, m_MissingPathStart, member.Name);
                            if (value is Object liveObj && liveObj != null)
                                MissingReferences.Clear(m_MissingOwner, path);
                            else if (MissingReferences.TryGet(m_MissingOwner, path, out var unresolved))
                            {
                                Line(level, member.Name, ReferenceText(unresolved));
                                continue;
                            }
                        }
                        Member(member.Name, value, member.Field.FieldType, member.Shape, member.ElementType, member.ElementShape, level);
                    }
                }
                finally
                {
                    if (isRoot)
                    {
                        if (m_MissingPath != null && m_MissingPath.Count > prevPathCount)
                            m_MissingPath.RemoveRange(prevPathCount, m_MissingPath.Count - prevPathCount);
                        m_MissingPathStart = prevPathStart;
                        m_MissingOwner = prevOwner;
                        m_TrackMissing = prevTrack;
                    }
                }
            }

            /// <summary>Arrays of these are written as one hex string of the elements' little-endian
            /// bytes; arrays of floats, doubles and everything else as sequences (measured:
            /// tests/projects/scenesave).</summary>
            internal static bool IsHexElement(Shape shape) =>
                shape is Shape.Bool or Shape.SByte or Shape.Byte or Shape.Short or Shape.UShort or Shape.Int
                    or Shape.UInt or Shape.Long or Shape.ULong or Shape.Char or Shape.Enum;

            internal static string FormatHexElement(object value, Shape shape) => shape switch
            {
                Shape.Bool => (bool)value ? "1" : "0",
                Shape.Char => ((int)(char)value).ToString(CultureInfo.InvariantCulture),
                Shape.Enum => Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
                _ => Convert.ToString(value, CultureInfo.InvariantCulture),
            };

            static string Hex(IList list, Type elementType)
            {
                var sb = new StringBuilder();
                if (list == null) return "";
                var stored = elementType.IsEnum ? Enum.GetUnderlyingType(elementType) : elementType;
                foreach (var item in list)
                {
                    ulong bits;
                    int size;
                    switch (item)
                    {
                        case bool b: bits = b ? 1UL : 0UL; size = 1; break;
                        case char ch: bits = ch; size = 2; break;
                        default:
                            var raw = elementType.IsEnum ? Convert.ChangeType(item, stored, CultureInfo.InvariantCulture) : item;
                            size = Type.GetTypeCode(stored) switch
                            {
                                TypeCode.Byte or TypeCode.SByte => 1,
                                TypeCode.Int16 or TypeCode.UInt16 => 2,
                                TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Single => 4,
                                TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Double => 8,
                                _ => System.Runtime.InteropServices.Marshal.SizeOf(stored),
                            };
                            bits = raw switch
                            {
                                sbyte v => (byte)v, byte v => v, short v => (ushort)v, ushort v => v,
                                int v => (uint)v, uint v => v, long v => (ulong)v, ulong v => v,
                                _ => throw new NotSupportedException($"Unbound does not write {elementType.Name} arrays."),
                            };
                            break;
                    }
                    for (int i = 0; i < size; i++) sb.Append(((byte)(bits >> (8 * i))).ToString("x2", CultureInfo.InvariantCulture));
                }
                return sb.ToString();
            }

            void Member(string name, object value, Type type, Shape shape, Type elementType, Shape elementShape, int level)
            {
                if (shape == Shape.Array || shape == Shape.List)
                {
                    var list = value as IList;
                    if (elementShape == Shape.ManagedReference) m_HasManagedReferences = true;
                    if (IsHexElement(elementShape) && !ExpandHexArrays)
                    {
                        Line(level, name, Hex(list, elementType));
                        return;
                    }
                    if (list == null || list.Count == 0)
                    {
                        Line(level, name, "[]");
                        return;
                    }
                    Indent(level);
                    m_Out.Append(name).Append(":\n");
                    bool trackList = m_TrackMissing && (elementShape == Shape.UnityObject || SerializationRules.IsComposite(elementShape));
                    if (trackList) (m_MissingPath ??= new List<MissingPathSegment>(4)).Add(new MissingPathSegment { Name = name, Index = -1 });
                    try
                    {
                        for (int i = 0; i < list.Count; i++)
                        {
                            if (trackList) m_MissingPath.Add(new MissingPathSegment { Name = null, Index = i });
                            try
                            {
                                if (trackList && elementShape == Shape.UnityObject)
                                {
                                    var path = MissingReferences.FormatPath(m_MissingPath, m_MissingPathStart, null);
                                    if (list[i] is Object liveEl && liveEl != null)
                                        MissingReferences.Clear(m_MissingOwner, path);
                                    else if (MissingReferences.TryGet(m_MissingOwner, path, out var unresolvedEl))
                                    {
                                        Indent(level);
                                        m_Out.Append("- ").Append(ReferenceText(unresolvedEl)).Append('\n');
                                        continue;
                                    }
                                }
                                Element(list[i], elementType, elementShape, level);
                            }
                            finally
                            {
                                if (trackList) m_MissingPath.RemoveAt(m_MissingPath.Count - 1);
                            }
                        }
                    }
                    finally
                    {
                        if (trackList) m_MissingPath.RemoveAt(m_MissingPath.Count - 1);
                    }
                    return;
                }
                if (SerializationRules.IsComposite(shape))
                {
                    var composite = value ?? SerializationRules.Create(type);
                    if (SerializationRules.Members(composite.GetType(), shape == Shape.GuiStyleState).Length == 0)
                    {
                        Line(level, name, "{}");
                        return;
                    }
                    Indent(level);
                    m_Out.Append(name).Append(":\n");
                    BeforeSerialize(composite);
                    if (m_TrackMissing) (m_MissingPath ??= new List<MissingPathSegment>(4)).Add(new MissingPathSegment { Name = name, Index = -1 });
                    try { Fields(composite, composite.GetType(), level + 1, shape == Shape.GuiStyleState); }
                    finally { if (m_TrackMissing) m_MissingPath.RemoveAt(m_MissingPath.Count - 1); }
                    return;
                }
                if (shape == Shape.String)
                {
                    String(name, (string)value, level);
                    return;
                }
                if (IsBlock(shape))
                {
                    Key(name, level);
                    Block(value, shape, level + 1);
                    return;
                }
                Line(level, name, Flow(value, type, shape));
            }

            /// <summary>A sequence item, at the parent key's indentation ("- value").</summary>
            void Element(object item, Type type, Shape shape, int level)
            {
                if (shape == Shape.ManagedReference)
                {
                    Item("rid", Rid(item), level);
                    return;
                }
                if (SerializationRules.IsComposite(shape))
                {
                    var composite = item ?? SerializationRules.Create(type);
                    var start = m_Out.Length;
                    BeforeSerialize(composite);
                    Fields(composite, composite.GetType(), level + 1, shape == Shape.GuiStyleState);
                    if (m_Out.Length == start)
                    {
                        Indent(level);
                        m_Out.Append("- {}\n");
                        return;
                    }
                    Dash(start, level);
                    return;
                }
                if (IsBlock(shape))
                {
                    var start = m_Out.Length;
                    Block(item, shape, level + 1);
                    Dash(start, level);
                    return;
                }
                Indent(level);
                m_Out.Append('-');
                var text = shape == Shape.String
                    ? Scalar((string)item, level * 2 + 2, (level + 1) * 2)
                    : Flow(item, type, shape);
                m_Out.Append(' ').Append(text).Append('\n');
            }

            /// <summary>A sequence item's first line, written one level deeper: its indentation becomes the dash.</summary>
            void Dash(int start, int level)
            {
                m_Out.Remove(start, level * 2 + 2);
                m_Out.Insert(start, new string(' ', level * 2) + "- ");
            }

            /// <summary>A string field: plain, quoted or over several lines as the Editor writes it at
            /// this place (<see cref="Scalar(string, int, int)"/>).</summary>
            internal void String(string key, string value, int level = 1) =>
                Line(level, key, Scalar(value, level * 2 + key.Length + 2, (level + 1) * 2));

            /// <summary>The spherical harmonics coefficient keys, quoted as Unity writes them.</summary>
            static readonly string[] s_ShKeys = Array.ConvertAll(UnityEngine.Rendering.SphericalHarmonicsL2.SerializedNames, n => "'" + n + "'");

            /// <summary>Values Unity writes as block maps of their own fields.</summary>
            static bool IsBlock(Shape shape) =>
                shape is Shape.Rect or Shape.LayerMask or Shape.RenderingLayerMask or Shape.SphericalHarmonicsL2
                    or Shape.Bounds or Shape.Hash128 or Shape.Color32 or Shape.Matrix4x4 or Shape.RectOffset
                    or Shape.AnimationCurve or Shape.Gradient;

            /// <summary>A block value's fields at <paramref name="level"/> (the layouts measured in
            /// tests/projects/scenesave and the native documents of the same types).</summary>
            void Block(object value, Shape shape, int level)
            {
                switch (shape)
                {
                    case Shape.Rect:
                    {
                        var r = (Rect)value;
                        Line(level, "serializedVersion", "2");
                        Line(level, "x", F(r.x));
                        Line(level, "y", F(r.y));
                        Line(level, "width", F(r.width));
                        Line(level, "height", F(r.height));
                        return;
                    }
                    case Shape.LayerMask:
                        Line(level, "serializedVersion", "2");
                        Line(level, "m_Bits", ((uint)((LayerMask)value).value).ToString(CultureInfo.InvariantCulture));
                        return;
                    case Shape.RenderingLayerMask:
                        Line(level, "serializedVersion", "0");
                        Line(level, "m_Bits", ((RenderingLayerMask)value).value.ToString(CultureInfo.InvariantCulture));
                        return;
                    case Shape.SphericalHarmonicsL2:
                    {
                        var sh = (UnityEngine.Rendering.SphericalHarmonicsL2)value;
                        for (int i = 0; i < s_ShKeys.Length; i++) Line(level, s_ShKeys[i], F(sh.Coefficient(i)));
                        return;
                    }
                    case Shape.Bounds:
                    {
                        var b = (Bounds)value;
                        Line(level, "m_Center", Flow(b.center, typeof(Vector3), Shape.Vector3));
                        Line(level, "m_Extent", Flow(b.extents, typeof(Vector3), Shape.Vector3));
                        return;
                    }
                    case Shape.Hash128:
                        Line(level, "serializedVersion", "2");
                        Line(level, "Hash", ((Hash128)value).ToString());
                        return;
                    case Shape.Color32:
                    {
                        var c = (Color32)value;
                        Line(level, "serializedVersion", "2");
                        Line(level, "rgba", ((uint)(c.r | c.g << 8 | c.b << 16 | c.a << 24)).ToString(CultureInfo.InvariantCulture));
                        return;
                    }
                    case Shape.Matrix4x4:
                    {
                        var m = (Matrix4x4)value;
                        for (int r = 0; r < 4; r++)
                            for (int c = 0; c < 4; c++)
                                Line(level, "e" + r + c, F(m[r, c]));
                        return;
                    }
                    case Shape.RectOffset:
                    {
                        var o = (RectOffset)value ?? new RectOffset();
                        Line(level, "m_Left", o.left.ToString(CultureInfo.InvariantCulture));
                        Line(level, "m_Right", o.right.ToString(CultureInfo.InvariantCulture));
                        Line(level, "m_Top", o.top.ToString(CultureInfo.InvariantCulture));
                        Line(level, "m_Bottom", o.bottom.ToString(CultureInfo.InvariantCulture));
                        return;
                    }
                    case Shape.AnimationCurve:
                        Curve((AnimationCurve)value ?? new AnimationCurve(), level);
                        return;
                    case Shape.Gradient:
                        GradientBlock((Gradient)value ?? new Gradient(), level);
                        return;
                }
            }

            internal void AnimationCurveField(string key, AnimationCurve curve, int level = 1)
            {
                Key(key, level);
                Curve(curve ?? new AnimationCurve(), level + 1);
            }

            internal void GradientField(string key, Gradient gradient, int level = 1)
            {
                Key(key, level);
                GradientBlock(gradient ?? new Gradient(), level + 1);
            }

            internal static int Infinity(WrapMode mode) => BuiltinLayout.Infinity(mode);

            internal void Curve(AnimationCurve curve, int level)
            {
                Line(level, "serializedVersion", "2");
                var keys = curve.keys;
                if (keys.Length == 0) Line(level, "m_Curve", "[]");
                else
                {
                    Key("m_Curve", level);
                    foreach (var k in keys)
                    {
                        Item("serializedVersion", "3", level);
                        Line(level + 1, "time", F(k.time));
                        Line(level + 1, "value", F(k.value));
                        Line(level + 1, "inSlope", F(k.inTangent));
                        Line(level + 1, "outSlope", F(k.outTangent));
#pragma warning disable CS0618
                        Line(level + 1, "tangentMode", k.tangentMode.ToString(CultureInfo.InvariantCulture));
#pragma warning restore CS0618
                        Line(level + 1, "weightedMode", ((int)k.weightedMode).ToString(CultureInfo.InvariantCulture));
                        Line(level + 1, "inWeight", F(k.inWeight));
                        Line(level + 1, "outWeight", F(k.outWeight));
                    }
                }
                Line(level, "m_PreInfinity", Infinity(curve.preWrapMode).ToString(CultureInfo.InvariantCulture));
                Line(level, "m_PostInfinity", Infinity(curve.postWrapMode).ToString(CultureInfo.InvariantCulture));
                Line(level, "m_RotationOrder", curve.m_RotationOrder.ToString(CultureInfo.InvariantCulture));
            }

            const int GradientSlots = BuiltinLayout.GradientSlots;

            void GradientBlock(Gradient g, int level)
            {
                var colors = g.colorKeys;
                var alphas = g.alphaKeys;
                Line(level, "serializedVersion", "2");
                for (int i = 0; i < GradientSlots; i++)
                {
                    var rgb = i < colors.Length ? colors[i].color : default;
                    float a = i < alphas.Length ? alphas[i].alpha : 0f;
                    Line(level, "key" + i, Flow(new Color(rgb.r, rgb.g, rgb.b, a), typeof(Color), Shape.Color));
                }
                for (int i = 0; i < GradientSlots; i++)
                    Line(level, "ctime" + i, (i < colors.Length ? KeyTime(colors[i].time) : 0).ToString(CultureInfo.InvariantCulture));
                for (int i = 0; i < GradientSlots; i++)
                    Line(level, "atime" + i, (i < alphas.Length ? KeyTime(alphas[i].time) : 0).ToString(CultureInfo.InvariantCulture));
                Line(level, "m_Mode", ((int)g.mode).ToString(CultureInfo.InvariantCulture));
                Line(level, "m_ColorSpace", ((int)g.colorSpace).ToString(CultureInfo.InvariantCulture));
                Line(level, "m_NumColorKeys", colors.Length.ToString(CultureInfo.InvariantCulture));
                Line(level, "m_NumAlphaKeys", alphas.Length.ToString(CultureInfo.InvariantCulture));
            }

            static int KeyTime(float time) => BuiltinLayout.KeyTime(time);

            string Flow(object value, Type type, Shape shape)
            {
                switch (shape)
                {
                    case Shape.Bool: return (bool)value ? "1" : "0";
                    case Shape.Float: return F((float)value);
                    case Shape.Double: return D((double)value);
                    case Shape.String: return Scalar((string)value);
                    case Shape.Char: return ((int)(char)value).ToString(CultureInfo.InvariantCulture);
                    case Shape.Enum: return Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
                    case Shape.SByte: case Shape.Byte: case Shape.Short: case Shape.UShort:
                    case Shape.Int: case Shape.UInt: case Shape.Long: case Shape.ULong:
                        return Convert.ToString(value, CultureInfo.InvariantCulture);
                    case Shape.UnityObject: return Reference(value as Object);
                    case Shape.LazyReference:
                    {
                        int id = LazyReferences.Id(value);
                        var target = id == 0 ? null : ObjectRegistry.FindById(id);
                        if (target != null)
                            return Reference(target);
                        if (id != 0 && AssetDatabaseRuntime.TryGetPersistentLocation(id, out var guid, out var fileId))
                            return FormatGuidReference(guid, fileId);
                        if (id != 0 && Compat.SceneFileInstanceIdsMeasured)
                        {
                            if (ObjectRegistry.TryGetMissingReference(id, out var missing)
                                && !string.IsNullOrEmpty(missing.Guid)
                                && !missing.Guid.StartsWith("bundle:", StringComparison.Ordinal))
                                return FormattableString.Invariant($"{{fileID: {missing.FileId}, guid: {missing.Guid}, type: {missing.Type}}}");
                            return "{fileID: 0}";
                        }
                        if (id != 0)
                            throw new NotSupportedException("Unbound cannot write an unresolved LazyLoadReference without losing its target reference.");
                        return "{fileID: 0}";
                    }
                    case Shape.Vector2: { var v = (Vector2)value; return $"{{x: {F(v.x)}, y: {F(v.y)}}}"; }
                    case Shape.Vector3: { var v = (Vector3)value; return $"{{x: {F(v.x)}, y: {F(v.y)}, z: {F(v.z)}}}"; }
                    case Shape.Vector4: { var v = (Vector4)value; return $"{{x: {F(v.x)}, y: {F(v.y)}, z: {F(v.z)}, w: {F(v.w)}}}"; }
                    case Shape.Quaternion: { var v = (Quaternion)value; return $"{{x: {F(v.x)}, y: {F(v.y)}, z: {F(v.z)}, w: {F(v.w)}}}"; }
                    case Shape.Vector2Int: { var v = (Vector2Int)value; return $"{{x: {v.x}, y: {v.y}}}"; }
                    case Shape.Vector3Int: { var v = (Vector3Int)value; return $"{{x: {v.x}, y: {v.y}, z: {v.z}}}"; }
                    case Shape.Color: { var c = (Color)value; return $"{{r: {F(c.r)}, g: {F(c.g)}, b: {F(c.b)}, a: {F(c.a)}}}"; }
                    case Shape.RectInt: { var r = (RectInt)value; return $"{{x: {r.x}, y: {r.y}, width: {r.width}, height: {r.height}}}"; }
                    case Shape.BoundsInt:
                    {
                        var b = (BoundsInt)value;
                        return $"{{m_Position: {Flow(b.position, typeof(Vector3Int), Shape.Vector3Int)}, m_Size: {Flow(b.size, typeof(Vector3Int), Shape.Vector3Int)}}}";
                    }
                    case Shape.PropertyName: return Scalar(value?.ToString() ?? "");
                    default:
                        throw new NotSupportedException($"Unbound does not write {type.Name} values in Unity's text serialization yet.");
                }
            }

            internal string Reference(Object o)
            {
                if ((object)o == null) return "{fileID: 0}";
                if (o.m_Destroyed && !o.m_MissingScriptPlaceholder) return "{fileID: 0}";
                if (m_References?.Invoke(o) is string overridden) return overridden;
                if (m_Ids.TryGetValue(o, out var local)) return $"{{fileID: {local}}}";
                if (m_Assets != null && m_Assets.TryGetValue(o, out var asset)) return $"{{fileID: {asset.FileId}, guid: {asset.Guid}, type: 3}}";
                if (EditorHooks.Current.TryGetMonoScriptRef(o, out var scriptGuid, out var scriptFileId) && !string.IsNullOrEmpty(scriptGuid))
                {
                    int scriptType = IsBuiltinGuid(scriptGuid) ? 0 : 3;
                    return $"{{fileID: {scriptFileId}, guid: {scriptGuid}, type: {scriptType}}}";
                }
                if (m_Locations != null)
                {
                    if (m_Locations.TryGet(o, out var at, out var atFileId, out var type))
                        return $"{{fileID: {atFileId}, guid: {at}, type: {type}}}";
                    // An object no file holds (made at runtime, another scene's) is written as none.
                    return o.IsPersistentAsset ? UnlocatedReference : "{fileID: 0}";
                }
                if (m_Located == null) return Located(o);
                if (!m_Located.TryGetValue(o, out var text)) m_Located[o] = text = Located(o);
                return text;
            }

            /// <summary>Whether a GUID is one of the Editor's built-in resource files, whose objects
            /// are referenced with type 0 (the Assets folder's GUID has the same form but is an asset).</summary>
            internal static bool IsBuiltinGuid(string guid) =>
                guid != null && guid.StartsWith("0000000000000000", StringComparison.Ordinal) && !EditorHooks.Current.AssetDatabaseLists(guid);

            static string FormatGuidReference(string guid, long fileId)
            {
                int kind;
                if (IsBuiltinGuid(guid)) kind = 0;
                else kind = AssetDatabaseRuntime.TryInfo(guid, out var info) ? (info?.Kind == "yaml" ? 2 : 3) : 2;
                return $"{{fileID: {fileId}, guid: {guid}, type: {kind}}}";
            }

            static string Located(Object o)
            {
                if (AssetDatabaseRuntime.TryGetLocation(o, out var guid, out var fileId))
                    return FormatGuidReference(guid, fileId);
                return "{fileID: 0}";
            }

            internal static string F(float v) => FloatText.Format(v);

            internal static string D(double v) => FloatText.Format(v);
        }

        /// <summary>A string as Unity's YAML writes it in a flow map or where it cannot span lines
        /// (<see cref="Scalar(string, int, int)"/>).</summary>
        internal static string Scalar(string s) => YamlScalars.Text(s, 0, 0, breaks: false);

        /// <summary>A string as Unity's YAML writes it as a block value starting at
        /// <paramref name="column"/>, continued lines at <paramref name="indent"/>.</summary>
        internal static string Scalar(string s, int column, int indent) => YamlScalars.Text(s, column, indent, breaks: true);
    }

    /// <summary>
    /// Numbers as the Unity 6000.0.71f1 Editor writes them (tests/projects/scenesave): the shortest
    /// digits that read back as the same value; plainly (<c>0.0000001</c>, <c>123456790</c>) unless
    /// the decimal exponent of the first digit is at least the type's round-trip precision (9 for a
    /// float, 17 for a double) or below its negation, then with an exponent (<c>1e+9</c>,
    /// <c>3.4028235e+38</c>, <c>1e-10</c>). The lower double bound (-17) is inferred: 1e-17 is
    /// written plainly and 1e-300 with an exponent, nothing between was measured.
    /// </summary>
    internal static class FloatText
    {
        const int FloatPrecision = 9;
        const int DoublePrecision = 17;

        internal static string Format(float v) =>
            float.IsNaN(v) ? "NaN" : float.IsInfinity(v) ? (v > 0 ? "Infinity" : "-Infinity")
            : Layout(v.ToString("R", CultureInfo.InvariantCulture), FloatPrecision);

        internal static string Format(double v) =>
            double.IsNaN(v) ? "NaN" : double.IsInfinity(v) ? (v > 0 ? "Infinity" : "-Infinity")
            : Layout(v.ToString("R", CultureInfo.InvariantCulture), DoublePrecision);

        /// <summary>Lays out the shortest round-trip text (<paramref name="shortest"/>, .NET's "R":
        /// plain or <c>d.dddE+xx</c>) by the exponent rule.</summary>
        static string Layout(string shortest, int precision)
        {
            bool negative = shortest[0] == '-';
            var body = negative ? shortest.Substring(1) : shortest;
            // Digits and the decimal exponent of the first one.
            int e = body.IndexOfAny(new[] { 'E', 'e' });
            var mantissa = e < 0 ? body : body.Substring(0, e);
            int exponent = e < 0 ? 0 : int.Parse(body.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            int dot = mantissa.IndexOf('.');
            var digits = dot < 0 ? mantissa : mantissa.Remove(dot, 1);
            int point = (dot < 0 ? mantissa.Length : dot) + exponent;
            int lead = 0;
            while (lead < digits.Length - 1 && digits[lead] == '0') { lead++; point--; }
            digits = digits.Substring(lead).TrimEnd('0');
            if (digits.Length == 0) return negative ? "-0" : "0";
            int first = point - 1;
            string text;
            if (first >= precision || first < -precision)
            {
                text = digits.Length == 1 ? digits : digits[0] + "." + digits.Substring(1);
                text += (first < 0 ? "e-" : "e+") + Math.Abs(first).ToString(CultureInfo.InvariantCulture);
            }
            else if (point <= 0) text = "0." + new string('0', -point) + digits;
            else if (point >= digits.Length) text = digits + new string('0', point - digits.Length);
            else text = digits.Substring(0, point) + "." + digits.Substring(point);
            return negative ? "-" + text : text;
        }
    }

    /// <summary>
    /// Strings as the Unity 6000.0.71f1 Editor's YAML writes them (tests/projects/scenesave
    /// texts): plainly when they read back as themselves; single-quoted when they start or end
    /// with a space, start with an indicator (<c># , [ ] { } &amp; * ! | &gt; ' " % @ `</c>, or
    /// <c>- </c>, <c>? </c>, <c>: </c> with a space after), hold <c>: </c> or end with a colon, or
    /// span lines (each line break written as an empty line, continued lines at the indentation,
    /// the closing quote right after a trailing break); double-quoted with escapes when they hold
    /// characters outside printable ASCII (tabs, carriage returns, control and non-ASCII
    /// characters: <c>\t \r \xE9 \u4E2D</c>) or a space next to a line break. Plain and
    /// single-quoted text past column 80 continues on the next line at a single space between
    /// words (libyaml's width, as the settings assets measured).
    /// </summary>
    internal static class YamlScalars
    {
        const int Width = UnityYamlText.Width;

        /// <summary>A scalar inside a flow mapping: one holding a flow indicator (<c>,[]{}</c>)
        /// single-quoted (a generic class name, matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/scenesave generic-refs).</summary>
        internal static string FlowText(string s)
        {
            if (!string.IsNullOrEmpty(s) && s.IndexOfAny(s_FlowIndicators) >= 0 && Text(s, 0, 0, false) is var text && text == s)
                return SingleQuoted(s, 0, 0, false);
            return Text(s, 0, 0, false);
        }

        static readonly char[] s_FlowIndicators = { ',', '[', ']', '{', '}' };

        internal static string Text(string s, int column, int indent, bool breaks)
        {
            if (string.IsNullOrEmpty(s)) return "";
            bool special = false, lineBreaks = false, spaceBreak = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\n')
                {
                    lineBreaks = true;
                    if ((i > 0 && s[i - 1] == ' ') || (i + 1 < s.Length && s[i + 1] == ' ')) spaceBreak = true;
                }
                else if (c < 0x20 || c > 0x7e) special = true;
            }
            if (special || spaceBreak || (lineBreaks && !breaks)) return DoubleQuoted(s);
            if (!lineBreaks && Plain(s)) return breaks ? UnityYamlText.WrapPlain(s, column, indent) : s;
            return SingleQuoted(s, column, indent, breaks);
        }

        static bool Plain(string s)
        {
            if (s[0] == ' ' || s[^1] == ' ') return false;
            if ("#,[]{}&*!|>'\"%@`".IndexOf(s[0]) >= 0) return false;
            if ((s[0] == '-' || s[0] == '?' || s[0] == ':') && (s.Length == 1 || s[1] == ' ')) return false;
            for (int i = 0; i < s.Length; i++)
                if (s[i] == ':' && (i + 1 == s.Length || s[i + 1] == ' ')) return false;
            return true;
        }

        static string SingleQuoted(string s, int column, int indent, bool breaks)
        {
            var sb = new StringBuilder("'");
            column++;
            bool spaces = false, inBreaks = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == ' ')
                {
                    if (breaks && !spaces && column > Width && i != 0 && i != s.Length - 1 && s[i + 1] != ' ')
                    {
                        sb.Append('\n').Append(' ', indent);
                        column = indent;
                    }
                    else
                    {
                        sb.Append(' ');
                        column++;
                    }
                    spaces = true;
                }
                else if (c == '\n')
                {
                    if (!inBreaks) sb.Append('\n');
                    sb.Append('\n');
                    column = 0;
                    inBreaks = true;
                }
                else
                {
                    if (inBreaks)
                    {
                        sb.Append(' ', indent);
                        column = indent;
                    }
                    if (c == '\'') { sb.Append("''"); column += 2; }
                    else { sb.Append(c); column++; }
                    spaces = inBreaks = false;
                }
            }
            return sb.Append('\'').ToString();
        }

        static string DoubleQuoted(string s)
        {
            var sb = new StringBuilder("\"");
            bool escapeSupplementary = Compat.EditorYamlExtendedEscapesMeasured;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (escapeSupplementary && char.IsSurrogatePair(s, i))
                {
                    sb.Append("\\U").Append(char.ConvertToUtf32(s, i).ToString("X8", CultureInfo.InvariantCulture));
                    i++;
                    continue;
                }
                switch (c)
                {
                    case '\0': sb.Append("\\0"); break;
                    case '\a': sb.Append("\\a"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\v': sb.Append("\\v"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\x1b': sb.Append("\\e"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\u0085': sb.Append("\\N"); break;
                    case '\u00a0': sb.Append("\\_"); break;
                    case '\u2028': sb.Append("\\L"); break;
                    case '\u2029': sb.Append("\\P"); break;
                    default:
                        if (c >= 0x20 && c <= 0x7e) sb.Append(c);
                        else if (c <= 0xff) sb.Append("\\x").Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
                        else sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                        break;
                }
            }
            return sb.Append('"').ToString();
        }
    }

    /// <summary>
    /// The ids of managed references ([SerializeReference]): an object read from a file keeps the
    /// id it had there, so a file saved again names it alike; a new object gets a new id. The
    /// Editor derives new ids from its clock (two captures of tests/projects/scenesave differ only
    /// there); Unbound's are a per-session random base plus a counter, unique in each document.
    /// </summary>
    internal static class ManagedReferenceIds
    {
        /// <summary>The id a null reference is written with.</summary>
        internal const long Null = -2;

        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, System.Runtime.CompilerServices.StrongBox<long>> s_Ids =
            new System.Runtime.CompilerServices.ConditionalWeakTable<object, System.Runtime.CompilerServices.StrongBox<long>>();
        static long s_Next = (long)((ulong)System.Random.Shared.NextInt64(1L << 46, 1L << 47) << 16);

        /// <summary>A read object's id.</summary>
        internal static void Remember(object value, long rid)
        {
            if (value == null || rid < 0) return;
            s_Ids.AddOrUpdate(value, new System.Runtime.CompilerServices.StrongBox<long>(rid));
        }

        /// <summary>The object's id in a document whose other references hold <paramref name="used"/>.</summary>
        internal static long For(object value, ICollection<long> used)
        {
            if (s_Ids.TryGetValue(value, out var known) && !used.Contains(known.Value)) return known.Value;
            long rid;
            do rid = s_Next++; while (used.Contains(rid));
            s_Ids.AddOrUpdate(value, new System.Runtime.CompilerServices.StrongBox<long>(rid));
            return rid;
        }

        /// <summary>The type entry: the class (nested classes as <c>Outer/Inner</c>), its
        /// namespace and its assembly's name.</summary>
        internal static string TypeText(Type type)
        {
            var (name, ns, asm) = TypeParts(type);
            return $"{{class: {YamlScalars.FlowText(name)}, ns: {YamlScalars.FlowText(ns)}, asm: {YamlScalars.FlowText(asm)}}}";
        }

        /// <summary>The <c>(class, namespace, assembly)</c> triple Unity writes for a
        /// <c>[SerializeReference]</c> type (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/scenesave generic-refs and generic-refs-ext).</summary>
        internal static (string Class, string Namespace, string Assembly) TypeParts(Type type)
        {
            if (type.ContainsGenericParameters || type.HasElementType)
                throw new NotSupportedException($"Unbound does not write [SerializeReference] objects of open generic or element types ({type.FullName ?? type.Name}).");
            var name = type.Name;
            for (var outer = type.DeclaringType; outer != null; outer = outer.DeclaringType) name = outer.Name + "/" + name;
            if (type.IsGenericType) name += Arguments(type);
            var ns = type.Namespace ?? "";
            var asm = AssemblyName(type);
            return (name, ns, asm);
        }

        internal static bool TryTypeParts(Type type, out string className, out string ns, out string asm)
        {
            try
            {
                (className, ns, asm) = TypeParts(type);
                return true;
            }
            catch (NotSupportedException)
            {
                className = ns = asm = null;
                return false;
            }
        }

        /// <summary>A generic type's arguments as Unity writes them: <c>[[Full.Name, Assembly],...]</c>,
        /// a generic argument with its own arguments.</summary>
        static string Arguments(Type type)
        {
            var sb = new StringBuilder("[");
            var arguments = type.GetGenericArguments();
            for (int i = 0; i < arguments.Length; i++)
            {
                if (i > 0) sb.Append(',');
                var argument = arguments[i];
                sb.Append('[').Append(FullName(argument)).Append(", ").Append(AssemblyName(argument)).Append(']');
            }
            return sb.Append(']').ToString();
        }

        /// <summary>A generic type argument's full name inside <c>[[...]]</c>: nested types use
        /// <c>/</c>, constructed generic types format their arguments with short assembly names, and
        /// arrays of generic types format their element's type arguments with full Mono assembly
        /// identities (matching Mono's <c>Type.FullName</c>, tests/projects/scenesave generic-refs-ext).</summary>
        static string FullName(Type type)
        {
            if (type.IsArray) return ArrayFullName(type);
            if (!type.IsGenericType) return type.FullName.Replace('+', '/');
            var definition = type.GetGenericTypeDefinition().FullName.Replace('+', '/');
            return definition + Arguments(type);
        }

        static string ArrayFullName(Type type)
        {
            var element = type.GetElementType();
            var suffix = type.Name.Substring(element.Name.Length);
            if (element.IsArray) return ArrayFullName(element) + suffix;
            if (!element.IsGenericType) return element.FullName.Replace('+', '/') + suffix;
            return FullQualifiedName(element) + suffix;
        }

        static string FullQualifiedName(Type type)
        {
            if (type.IsArray)
            {
                var element = type.GetElementType();
                return FullQualifiedName(element) + type.Name.Substring(element.Name.Length);
            }
            if (!type.IsGenericType) return type.FullName.Replace('+', '/');
            var sb = new StringBuilder(type.GetGenericTypeDefinition().FullName.Replace('+', '/')).Append('[');
            var arguments = type.GetGenericArguments();
            for (int i = 0; i < arguments.Length; i++)
            {
                if (i > 0) sb.Append(',');
                var argument = arguments[i];
                sb.Append('[').Append(FullQualifiedName(argument)).Append(", ").Append(FullAssemblyName(argument)).Append(']');
            }
            return sb.Append(']').ToString();
        }

        /// <summary>The class library types Mono keeps in mscorlib, as .NET's core library holds
        /// them too: fallback when the Editor's Mono class library directory is not configured
        /// (unit tests without an Editor installation).</summary>
        internal static readonly HashSet<string> s_MonoCoreLibrary = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.Object", "System.Boolean", "System.Byte", "System.SByte", "System.Int16", "System.UInt16", "System.Int32", "System.UInt32",
            "System.Int64", "System.UInt64", "System.Single", "System.Double", "System.Char", "System.String",
            "System.Collections.Generic.List`1",
        };

        /// <summary>The identity the Editor's Mono gives its mscorlib in an assembly-qualified type
        /// name (a Visual Effect Graph file's type names, tests/projects/vfxwrites).</summary>
        internal const string MonoCoreLibraryIdentity = "mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089";

        /// <summary>Fallback engine-module map when facade metadata is not configured (unit tests).</summary>
        static readonly Dictionary<Type, string> s_EngineModules = new Dictionary<Type, string>
        {
            [typeof(Vector3)] = "UnityEngine.CoreModule",
        };

        /// <summary>The short assembly name the Editor's Mono gives a type (unwrapping arrays and
        /// constructed generics); a class library or engine type whose assembly there is not known
        /// throws loudly.</summary>
        static string AssemblyName(Type type)
        {
            while (type.HasElementType) type = type.GetElementType();
            if (type.IsGenericType) type = type.GetGenericTypeDefinition();
            if (Unbound.MonoTypeNames.TryShortAssemblyName(type, out var mono)) return mono;
            var assembly = type.Assembly;
            if (EditorHooks.IsEngineOrEditorAssembly(assembly))
                return s_EngineModules.TryGetValue(type, out var module) ? module
                    : throw new NotSupportedException($"Unbound does not write [SerializeReference] type arguments of the engine's {type.FullName} yet (its Unity module is not known).");
            var name = assembly.GetName().Name;
            bool library = assembly == typeof(object).Assembly || name.StartsWith("System.", StringComparison.Ordinal) || name == "System" || name == "netstandard" || name == "mscorlib" || name.StartsWith("Microsoft.", StringComparison.Ordinal);
            if (!library) return name;
            var key = type.FullName;
            if (assembly == typeof(object).Assembly && s_MonoCoreLibrary.Contains(key)) return "mscorlib";
            throw new NotSupportedException($"Unbound does not write [SerializeReference] type arguments of the class library's {key} yet (its assembly under the Editor's Mono is not known).");
        }

        static string FullAssemblyName(Type type)
        {
            while (type.HasElementType) type = type.GetElementType();
            if (type.IsGenericType) type = type.GetGenericTypeDefinition();
            if (Unbound.MonoTypeNames.TryFullAssemblyName(type, out var mono)) return mono;
            var shortName = AssemblyName(type);
            if (shortName == "mscorlib") return MonoCoreLibraryIdentity;
            if (EditorHooks.IsEngineOrEditorAssembly(type.Assembly))
                return shortName + ", Version=0.0.0.0, Culture=neutral, PublicKeyToken=null";
            return type.Assembly.FullName;
        }
    }
}
