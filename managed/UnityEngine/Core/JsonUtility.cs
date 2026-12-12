using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using Unbound.Runtime;

namespace UnityEngine
{
    /// <summary>
    /// Unity's JSON serialization: the fields the serializer writes (see SerializationRules), in
    /// Unity's format: floats written through double precision ("0.10000000149011612", "1.0"),
    /// object references as {"instanceID":N}, built-in structs by their serialized field names.
    /// </summary>
    public static partial class JsonUtility
    {
        public static string ToJson(object obj) => ToJson(obj, false);

        public static string ToJson(object obj, bool prettyPrint)
        {
            if (obj == null) return "";
            var type = obj.GetType();
            if (obj is Object unityObject && !(obj is MonoBehaviour) && !(obj is ScriptableObject))
            {
                // Engine objects write their native fields in Unity; Unbound keeps none of those.
                return "{}";
            }
            if (!IsObjectType(type)) return "{}";
            var writer = new JsonWriter(prettyPrint);
            writer.WriteObject(obj, type, 0);
            return writer.ToString();
        }

        public static T FromJson<T>(string json) => (T)FromJson(json, typeof(T));

        public static object FromJson(string json, Type type)
        {
            if (string.IsNullOrEmpty(json)) return null;
            if (type == null) throw new ArgumentNullException(nameof(type));
            if (type.IsAbstract || type.IsSubclassOf(typeof(Object)))
                throw new ArgumentException($"Cannot deserialize JSON to new instances of type '{type.Name}.'");
            var root = JsonParser.Parse(json);
            if (!IsObjectType(type) || root.Kind != JsonKind.Object)
                throw new ArgumentException("JSON must represent an object type.");
            var obj = SerializationRules.Create(type);
            var reader = new JsonReader();
            obj = reader.ReadFields(obj, type, root, 0);
            reader.Complete();
            return obj;
        }

        public static void FromJsonOverwrite(string json, object objectToOverwrite)
        {
            if (string.IsNullOrEmpty(json)) return;
            if (objectToOverwrite == null) throw new ArgumentNullException(nameof(objectToOverwrite));
            var type = objectToOverwrite.GetType();
            if (objectToOverwrite is Object && !(objectToOverwrite is MonoBehaviour) && !(objectToOverwrite is ScriptableObject))
                throw new ArgumentException("Engine types cannot be overwritten from JSON.");
            var root = JsonParser.Parse(json);
            if (root.Kind != JsonKind.Object) throw new ArgumentException("JSON must represent an object type.");
            var reader = new JsonReader();
            reader.ReadFields(objectToOverwrite, type, root, 0);
            reader.Complete();
        }

        /// <summary>The serialized fields of an object of any class, by the rules scripts are
        /// serialized with and with asset references kept (a saved copy of a scripted importer's
        /// settings: its class is no script's, so the public calls write none of its fields).</summary>
        internal static string FieldsToJson(object obj)
        {
            var writer = new JsonWriter(false, editor: true);
            writer.WriteObject(obj, obj.GetType(), 0);
            return writer.ToString();
        }

        /// <summary>The fields <see cref="FieldsToJson"/> wrote, put back.</summary>
        internal static void FieldsFromJson(string json, object objectToOverwrite)
        {
            var reader = new JsonReader { Editor = true };
            reader.ReadFields(objectToOverwrite, objectToOverwrite.GetType(), JsonParser.Parse(json), 0);
            reader.Complete();
        }

        // ------------------------------------------------------------------ EditorJsonUtility

        /// <summary>EditorJsonUtility.ToJson: any object; engine objects are wrapped in their
        /// class name with their native fields, scripts' fields after them; asset references by file
        /// id and GUID.</summary>
        internal static string EditorToJson(object obj, bool prettyPrint)
        {
            if (obj == null) return "";
            var writer = new JsonWriter(prettyPrint, editor: true);
            if (obj is Object unityObject)
            {
                writer.Wrapped(EditorClassName(unityObject), () => writer.WriteEngineObject(unityObject));
                return writer.ToString();
            }
            var type = obj.GetType();
            if (!IsObjectType(type)) return "{}";
            writer.WriteObject(obj, type, 0);
            return writer.ToString();
        }

        internal static void EditorFromJsonOverwrite(string json, object objectToOverwrite)
        {
            if (string.IsNullOrEmpty(json)) return;
            if (objectToOverwrite == null) throw new ArgumentNullException(nameof(objectToOverwrite));
            var root = JsonParser.Parse(json);
            if (root.Kind != JsonKind.Object) throw new ArgumentException("JSON must represent an object type.");
            var reader = new JsonReader { Editor = true };
            if (objectToOverwrite is Object unityObject)
            {
                // Engine objects read their named envelope. A missing envelope still completes
                // deserialization callbacks, with no fields changed (attributeinheritance).
                var body = root.Get(EditorClassName(unityObject));
                if (body == null || body.Kind != JsonKind.Object)
                    body = new JsonNode { Kind = JsonKind.Object, Members = new List<(string, JsonNode)>() };
                reader.ReadEngineObject(unityObject, body);
            }
            else
            {
                reader.ReadFields(objectToOverwrite, objectToOverwrite.GetType(), root, 0);
            }
            reader.Complete();
        }

        static string EditorClassName(Object obj) =>
            obj is MonoBehaviour || obj is ScriptableObject ? "MonoBehaviour" : obj.GetType().Name;

        /// <summary>How a reference names an asset: 2 for Unity's own serialized assets, 3 for
        /// imported ones (the `type` of a YAML reference).</summary>
        static int AssetReferenceType(string guid)
        {
            try
            {
                var kind = AssetDatabaseRuntime.Info(guid)?.Kind;
                return kind == "yaml" || kind == "prefab" ? 2 : 3;
            }
            catch (Exception)
            {
                return 2;
            }
        }

        static string TransferString(string value)
        {
            if (value == null || !Compat.JsonStringTransferMeasured) return value;
            var end = value.IndexOf('\0');
            return end < 0 ? value : value.Substring(0, end);
        }

        static bool IsObjectType(Type type) =>
            !type.IsPrimitive && type != typeof(string) && !type.IsEnum && !type.IsArray
            && !(type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>));

        // ------------------------------------------------------------------ writing

        sealed class JsonWriter
        {
            readonly StringBuilder m_Out = new StringBuilder();
            readonly bool m_Pretty;
            /// <summary>EditorJsonUtility's form: asset references by file id and GUID.</summary>
            readonly bool m_Editor;
            int m_Indent;

            internal JsonWriter(bool pretty, bool editor = false) { m_Pretty = pretty; m_Editor = editor; }

            /// <summary>Writes `{"key": ...}` around what <paramref name="body"/> writes.</summary>
            internal void Wrapped(string key, Action body)
            {
                m_Out.Append('{');
                m_Indent++;
                bool first = true;
                Key(key, ref first);
                body();
                m_Indent--;
                NewLine();
                m_Out.Append('}');
            }

            public override string ToString() => m_Out.ToString();

            void NewLine()
            {
                if (!m_Pretty) return;
                m_Out.Append('\n');
                m_Out.Append(' ', m_Indent * 4);
            }

            void Key(string name, ref bool first)
            {
                if (!first) m_Out.Append(',');
                first = false;
                NewLine();
                WriteString(name);
                m_Out.Append(m_Pretty ? ": " : ":");
            }

            internal void WriteObject(object obj, Type type, int depth, bool guiStatePayload = false)
            {
                if (depth == 0 && SerializationRules.IsGuiWrapper(type))
                {
                    m_Out.Append("{}");
                    return;
                }
                if (obj is ISerializationCallbackReceiver receiver)
                {
                    try { receiver.OnBeforeSerialize(); }
                    catch (Exception e) { Debug.LogException(e); }
                }
                m_Out.Append('{');
                m_Indent++;
                bool first = true;
                foreach (var member in SerializationRules.Members(type, guiStatePayload))
                {
                    if (member.Shape == Shape.ManagedReference) continue;
                    Key(member.Name, ref first);
                    var value = obj == null ? null : member.Field.GetValue(obj);
                    if (member.Shape == Shape.Array || member.Shape == Shape.List)
                        WriteList(value as IList, member.ElementType, member.ElementShape, depth + 1);
                    else
                        WriteValue(value, member.Field.FieldType, member.Shape, depth + 1);
                }
                m_Indent--;
                if (!first) NewLine();
                m_Out.Append('}');
            }

            /// <summary>An engine object's serialized form: its native fields (those Unbound models),
            /// then a script's own fields.</summary>
            internal void WriteEngineObject(Object obj)
            {
                if (obj is ISerializationCallbackReceiver receiver)
                {
                    try { receiver.OnBeforeSerialize(); }
                    catch (Exception e) { Debug.LogException(e); }
                }
                m_Out.Append('{');
                m_Indent++;
                bool first = true;
                void Field(string name, object value, Type type, Shape shape)
                {
                    Key(name, ref first);
                    WriteValue(value, type, shape, 1);
                }
                // The native fields Unity writes (measured), without the object's links to others
                // (owner, parent, components).
                switch (obj)
                {
                    case Transform t when !(obj is RectTransform):
                        Field("serializedVersion", "2", typeof(string), Shape.String);
                        Field("m_LocalRotation", t.localRotation, typeof(Quaternion), Shape.Quaternion);
                        Field("m_LocalPosition", t.localPosition, typeof(Vector3), Shape.Vector3);
                        Field("m_LocalScale", t.localScale, typeof(Vector3), Shape.Vector3);
                        Field("m_ConstrainProportionsScale", t.m_ConstrainProportionsScale, typeof(bool), Shape.Bool);
                        Field("m_LocalEulerAnglesHint", t.m_LocalEulerAnglesHint, typeof(Vector3), Shape.Vector3);
                        break;
                    case GameObject go:
                        Field("serializedVersion", "6", typeof(string), Shape.String);
                        Field("m_Layer", (uint)go.layer, typeof(uint), Shape.UInt);
                        Field("m_Name", go.name, typeof(string), Shape.String);
                        Field("m_TagString", go.tag, typeof(string), Shape.String);
                        Field("m_Icon", go.m_Icon, typeof(Texture2D), Shape.UnityObject);
                        Field("m_NavMeshLayer", go.m_NavMeshLayer, typeof(uint), Shape.UInt);
                        Field("m_StaticEditorFlags", go.m_StaticEditorFlags, typeof(uint), Shape.UInt);
                        Field("m_IsActive", go.activeSelf, typeof(bool), Shape.Bool);
                        break;
                    default:
                        foreach (var field in EditorHooks.Current.GetNativeFields(obj))
                        {
                            if (field.ElementType != null) continue;
                            if (field.Name == "m_Script" || field.Name == "m_ObjectHideFlags" || field.Name == "m_CorrespondingSourceObject"
                                || field.Name == "m_PrefabInstance" || field.Name == "m_PrefabAsset" || field.Name == "m_GameObject" || field.Name == "m_Father")
                                continue;
                            object value;
                            try { value = field.Get(obj); }
                            catch (Exception) { value = null; }
                            // A component's own name is empty in its data (it shows its GameObject's).
                            if (field.Name == "m_Name" && obj is Component) value = "";
                            Field(field.Name, value ?? (field.Type.IsValueType ? Activator.CreateInstance(field.Type) : null), field.Type, field.Shape);
                        }
                        break;
                }
                if (obj is MonoBehaviour || obj is ScriptableObject)
                {
                    foreach (var member in SerializationRules.Members(obj.GetType()))
                    {
                        if (member.Shape == Shape.ManagedReference) continue;
                        Key(member.Name, ref first);
                        var value = member.Field.GetValue(obj);
                        if (member.Shape == Shape.Array || member.Shape == Shape.List)
                            WriteList(value as IList, member.ElementType, member.ElementShape, 1);
                        else
                            WriteValue(value, member.Field.FieldType, member.Shape, 1);
                    }
                }
                m_Indent--;
                if (!first) NewLine();
                m_Out.Append('}');
            }

            void WriteList(IList list, Type elementType, Shape shape, int depth)
            {
                m_Out.Append('[');
                m_Indent++;
                bool first = true;
                if (list != null)
                {
                    foreach (var item in list)
                    {
                        if (!first) m_Out.Append(',');
                        first = false;
                        NewLine();
                        WriteValue(item, elementType, shape, depth);
                    }
                }
                m_Indent--;
                if (!first) NewLine();
                m_Out.Append(']');
            }

            /// <summary>JsonUtility works on any thread (documented), so references are read
            /// without the main-thread checks of Object's comparison and GetInstanceID.</summary>
            static bool Alive(Object o) => (object)o != null && !o.m_Destroyed;

            void WriteReference(Object o, int id)
            {
                if (m_Editor)
                {
                    if (Alive(o) && o.IsPersistentAsset && AssetDatabaseRuntime.TryGetLocation(o, out var guid, out var fileId))
                    {
                        Fields(("fileID", fileId), ("guid", guid), ("type", AssetReferenceType(guid)));
                        return;
                    }
                    if ((object)o == null && id != 0 && AssetDatabaseRuntime.TryGetPersistentLocation(id, out var unloadedGuid, out var unloadedFileId))
                    {
                        Fields(("fileID", unloadedFileId), ("guid", unloadedGuid), ("type", AssetReferenceType(unloadedGuid)));
                        return;
                    }
                }
                m_Out.Append(m_Pretty ? "{\n" : "{");
                if (m_Pretty) m_Out.Append(' ', (m_Indent + 1) * 4);
                m_Out.Append(m_Pretty ? "\"instanceID\": " : "\"instanceID\":");
                m_Out.Append(id);
                if (m_Pretty) { m_Out.Append('\n'); m_Out.Append(' ', m_Indent * 4); }
                m_Out.Append('}');
            }
            void WriteValue(object value, Type type, Shape shape, int depth)
            {
                switch (shape)
                {
                    case Shape.Bool: m_Out.Append((bool)value ? "true" : "false"); break;
                    case Shape.SByte: m_Out.Append(((sbyte)value).ToString(CultureInfo.InvariantCulture)); break;
                    case Shape.Byte: m_Out.Append(((byte)value).ToString(CultureInfo.InvariantCulture)); break;
                    case Shape.Short: m_Out.Append(((short)value).ToString(CultureInfo.InvariantCulture)); break;
                    case Shape.UShort: m_Out.Append(((ushort)value).ToString(CultureInfo.InvariantCulture)); break;
                    case Shape.Int: m_Out.Append(((int)value).ToString(CultureInfo.InvariantCulture)); break;
                    case Shape.UInt: m_Out.Append(((uint)value).ToString(CultureInfo.InvariantCulture)); break;
                    case Shape.Long: m_Out.Append(((long)value).ToString(CultureInfo.InvariantCulture)); break;
                    case Shape.ULong: m_Out.Append(((ulong)value).ToString(CultureInfo.InvariantCulture)); break;
                    case Shape.Char: m_Out.Append(((int)(char)value).ToString(CultureInfo.InvariantCulture)); break;
                    case Shape.Float: WriteNumber((float)value); break;
                    case Shape.Double: WriteNumber((double)value); break;
                    case Shape.String: WriteString((string)value ?? ""); break;
                    case Shape.Enum: m_Out.Append(Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)); break;
                    case Shape.UnityObject:
                    {
                        var o = value as Object;
                        WriteReference(o, Alive(o) ? o.m_InstanceID : 0);
                        break;
                    }
                    case Shape.LazyReference:
                    {
                        // Written as an object reference (measured): {"instanceID": id}.
                        int id = LazyReferences.Id(value);
                        WriteReference(id == 0 ? null : ObjectRegistry.FindById(id), id);
                        break;
                    }
                    case Shape.Vector2: { var v = (Vector2)value; Fields(("x", v.x), ("y", v.y)); break; }
                    case Shape.Vector3: { var v = (Vector3)value; Fields(("x", v.x), ("y", v.y), ("z", v.z)); break; }
                    case Shape.Vector4: { var v = (Vector4)value; Fields(("x", v.x), ("y", v.y), ("z", v.z), ("w", v.w)); break; }
                    case Shape.Quaternion: { var v = (Quaternion)value; Fields(("x", v.x), ("y", v.y), ("z", v.z), ("w", v.w)); break; }
                    case Shape.Color: { var v = (Color)value; Fields(("r", v.r), ("g", v.g), ("b", v.b), ("a", v.a)); break; }
                    case Shape.Color32: { var v = (Color32)value; Fields(("r", v.r), ("g", v.g), ("b", v.b), ("a", v.a)); break; }
                    case Shape.Vector2Int: { var v = (Vector2Int)value; Fields(("x", v.x), ("y", v.y)); break; }
                    case Shape.Vector3Int: { var v = (Vector3Int)value; Fields(("x", v.x), ("y", v.y), ("z", v.z)); break; }
                    case Shape.Rect: { var v = (Rect)value; Fields(("serializedVersion", "2"), ("x", v.x), ("y", v.y), ("width", v.width), ("height", v.height)); break; }
                    case Shape.RectInt: { var v = (RectInt)value; Fields(("x", v.x), ("y", v.y), ("width", v.width), ("height", v.height)); break; }
                    case Shape.LayerMask: { var v = (LayerMask)value; Fields(("serializedVersion", "2"), ("m_Bits", (uint)v.value)); break; }
                    case Shape.RectOffset: { var v = (RectOffset)value ?? new RectOffset(); Fields(("m_Left", v.left), ("m_Right", v.right), ("m_Top", v.top), ("m_Bottom", v.bottom)); break; }
                    case Shape.Bounds:
                    {
                        var v = (Bounds)value;
                        Fields(("m_Center", v.center), ("m_Extent", v.extents));
                        break;
                    }
                    case Shape.BoundsInt:
                    {
                        var v = (BoundsInt)value;
                        Fields(("m_Position", v.position), ("m_Size", v.size));
                        break;
                    }
                    case Shape.Matrix4x4:
                    {
                        var m = (Matrix4x4)value;
                        var fields = new (string, object)[16];
                        for (int r = 0; r < 4; r++)
                            for (int c = 0; c < 4; c++)
                                fields[r * 4 + c] = ($"e{r}{c}", m[r, c]);
                        Fields(fields);
                        break;
                    }
                    case Shape.Hash128: { var v = (Hash128)value; Fields(("serializedVersion", "2"), ("Hash", v.ToString())); break; }
                    case Shape.RenderingLayerMask: { var v = (RenderingLayerMask)value; Fields(("serializedVersion", "0"), ("m_Bits", v.value)); break; }
                    case Shape.SphericalHarmonicsL2:
                    {
                        var v = (UnityEngine.Rendering.SphericalHarmonicsL2)value;
                        var names = UnityEngine.Rendering.SphericalHarmonicsL2.SerializedNames;
                        var fields = new (string, object)[names.Length];
                        for (int i = 0; i < names.Length; i++) fields[i] = (names[i], v.Coefficient(i));
                        Fields(fields);
                        break;
                    }
                    case Shape.GuiStyleState:
                    case Shape.Composite:
                        if (depth > 10) { m_Out.Append("{}"); break; }
                        WriteObject(value ?? SerializationRules.Create(type), value?.GetType() ?? type, depth, shape == Shape.GuiStyleState);
                        break;
                    case Shape.Gradient: WriteGradient((Gradient)value ?? new Gradient()); break;
                    case Shape.AnimationCurve: WriteCurve((AnimationCurve)value ?? new AnimationCurve()); break;
                    default:
                        m_Out.Append("{}");
                        break;
                }
            }

            /// <summary>A gradient as the Editor writes it (tests/projects/builtinserial
            /// `json.curveGradient`): the colour keys' colours with the alpha keys' alphas in eight
            /// slots, their times in 1/65535, the mode, colour space and numbers of keys.</summary>
            void WriteGradient(Gradient g)
            {
                var colors = g.colorKeys;
                var alphas = g.alphaKeys;
                const int Slots = BuiltinLayout.GradientSlots;
                var fields = new (string, object)[1 + 3 * Slots + 4];
                fields[0] = ("serializedVersion", "2");
                for (int i = 0; i < Slots; i++)
                {
                    var rgb = i < colors.Length ? colors[i].color : default;
                    fields[1 + i] = ("key" + i, new Color(rgb.r, rgb.g, rgb.b, i < alphas.Length ? alphas[i].alpha : 0f));
                    fields[1 + Slots + i] = ("ctime" + i, i < colors.Length ? BuiltinLayout.KeyTime(colors[i].time) : 0);
                    fields[1 + 2 * Slots + i] = ("atime" + i, i < alphas.Length ? BuiltinLayout.KeyTime(alphas[i].time) : 0);
                }
                fields[1 + 3 * Slots] = ("m_Mode", (int)g.mode);
                fields[2 + 3 * Slots] = ("m_ColorSpace", (int)g.colorSpace);
                fields[3 + 3 * Slots] = ("m_NumColorKeys", colors.Length);
                fields[4 + 3 * Slots] = ("m_NumAlphaKeys", alphas.Length);
                Fields(fields);
            }

            /// <summary>A curve as the Editor writes it (tests/projects/builtinserial
            /// `json.curveGradient`): its keys, then its stored infinity modes.</summary>
            void WriteCurve(AnimationCurve curve)
            {
                m_Out.Append('{');
                m_Indent++;
                bool first = true;
                Key("serializedVersion", ref first);
                WriteString("2");
                Key("m_Curve", ref first);
                var keys = curve.keys;
                m_Out.Append('[');
                m_Indent++;
                for (int i = 0; i < keys.Length; i++)
                {
                    if (i > 0) m_Out.Append(',');
                    NewLine();
                    var k = keys[i];
#pragma warning disable CS0618
                    int tangentMode = k.tangentMode;
#pragma warning restore CS0618
                    Fields(("serializedVersion", "3"), ("time", k.time), ("value", k.value), ("inSlope", k.inTangent), ("outSlope", k.outTangent),
                        ("tangentMode", tangentMode), ("weightedMode", (int)k.weightedMode), ("inWeight", k.inWeight), ("outWeight", k.outWeight));
                }
                m_Indent--;
                if (keys.Length > 0) NewLine();
                m_Out.Append(']');
                Key("m_PreInfinity", ref first);
                m_Out.Append(BuiltinLayout.Infinity(curve.preWrapMode).ToString(CultureInfo.InvariantCulture));
                Key("m_PostInfinity", ref first);
                m_Out.Append(BuiltinLayout.Infinity(curve.postWrapMode).ToString(CultureInfo.InvariantCulture));
                Key("m_RotationOrder", ref first);
                m_Out.Append('4');
                m_Indent--;
                NewLine();
                m_Out.Append('}');
            }

            void Fields(params (string Name, object Value)[] fields)
            {
                m_Out.Append('{');
                m_Indent++;
                bool first = true;
                foreach (var (name, value) in fields)
                {
                    Key(name, ref first);
                    switch (value)
                    {
                        case float f: WriteNumber(f); break;
                        case string s: WriteString(s); break;
                        case Vector3 v: Fields(("x", v.x), ("y", v.y), ("z", v.z)); break;
                        case Vector3Int v: Fields(("x", v.x), ("y", v.y), ("z", v.z)); break;
                        case Color c: Fields(("r", c.r), ("g", c.g), ("b", c.b), ("a", c.a)); break;
                        case IFormattable n: m_Out.Append(n.ToString(null, CultureInfo.InvariantCulture)); break;
                    }
                }
                m_Indent--;
                NewLine();
                m_Out.Append('}');
            }

            void WriteNumber(double value)
            {
                if (double.IsNaN(value)) { m_Out.Append("NaN"); return; }
                if (double.IsPositiveInfinity(value)) { m_Out.Append("Infinity"); return; }
                if (double.IsNegativeInfinity(value)) { m_Out.Append("-Infinity"); return; }
                if (Compat.JsonNumberTextMeasured) { JsonNumbers.Append(m_Out, value); return; }
                var text = value.ToString("R", CultureInfo.InvariantCulture);
                if (text.IndexOfAny(s_NotWhole) < 0) text += ".0";
                m_Out.Append(text);
            }

            static readonly char[] s_NotWhole = { '.', 'E', 'e' };

            void WriteString(string s)
            {
                m_Out.Append('"');
                var terminateAtNull = Compat.JsonStringTransferMeasured;
                foreach (var ch in s)
                {
                    if (terminateAtNull && ch == '\0') break;
                    switch (ch)
                    {
                        case '"': m_Out.Append("\\\""); break;
                        case '\\': m_Out.Append("\\\\"); break;
                        case '\n': m_Out.Append("\\n"); break;
                        case '\r': m_Out.Append("\\r"); break;
                        case '\t': m_Out.Append("\\t"); break;
                        case '\b': m_Out.Append("\\b"); break;
                        case '\f': m_Out.Append("\\f"); break;
                        default:
                            if (ch < 0x20) m_Out.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                            else m_Out.Append(ch);
                            break;
                    }
                }
                m_Out.Append('"');
            }
        }

        // ------------------------------------------------------------------ reading

        sealed class JsonReader
        {
            /// <summary>EditorJsonUtility's form: references may name assets by file id and GUID.</summary>
            internal bool Editor;
            readonly List<ISerializationCallbackReceiver> m_Callbacks = new List<ISerializationCallbackReceiver>();

            internal void Complete()
            {
                foreach (var receiver in m_Callbacks)
                {
                    try { receiver.OnAfterDeserialize(); }
                    catch (Exception e) { Debug.LogException(e); }
                }
            }

            /// <summary>Overwrites an engine object's native fields and a script's fields from its
            /// serialized form.</summary>
            internal void ReadEngineObject(Object target, JsonNode node)
            {
                using (EditorHooks.BeginSuppressSetterDirty())
                {
                    foreach (var field in EditorHooks.Current.GetNativeFields(target))
                    {
                        // Hierarchy-link arrays remain the object graph loader's responsibility.
                        if (field.ReadOnly || field.Set == null || field.ElementType != null) continue;
                        var value = node.Get(field.Name);
                        if (value == null) continue;
                        try { field.Set(target, ReadValue(value, field.Type, field.Shape, null, 1)); }
                        catch (InvalidCastException) { }
                        catch (FormatException) { }
                        catch (OverflowException) { }
                    }
                }
                if (target is MonoBehaviour || target is ScriptableObject) ReadFields(target, target.GetType(), node, 0);
                else if (target is ISerializationCallbackReceiver receiver) m_Callbacks.Add(receiver);
            }

            /// <summary>Fills the fields the JSON names; returns the (boxed, for structs) object.</summary>
            internal object ReadFields(object target, Type type, JsonNode node, int depth, bool guiStatePayload = false)
            {
                if (depth == 0 && SerializationRules.IsGuiWrapper(type)) return target;
                foreach (var member in SerializationRules.Members(type, guiStatePayload))
                {
                    if (member.Shape == Shape.ManagedReference) continue;
                    var value = node.Get(member.Name);
                    if (value == null) continue;
                    try
                    {
                        object result;
                        if (member.Shape == Shape.Array || member.Shape == Shape.List)
                            result = ReadList(value, member.Field.FieldType, member.ElementType, member.ElementShape, member.Field.GetValue(target), depth + 1);
                        else if (type == typeof(GUIStyleState) && member.Name == "m_TextColor")
                            result = new Color(F(value, "r"), F(value, "g"), F(value, "b"), value.Get("a") == null ? 1f : F(value, "a"));
                        else
                            result = ReadValue(value, member.Field.FieldType, member.Shape, member.Field.GetValue(target), depth + 1);
                        member.Field.SetValue(target, result);
                    }
                    catch (InvalidCastException) { }
                    catch (FormatException) { }
                    catch (OverflowException) { }
                }
                FillNulls(target, type, depth);
                if (target is ISerializationCallbackReceiver receiver)
                {
                    if (type.IsValueType && depth > 0)
                    {
                        // A struct is copied into its field when returned: its callback must run on
                        // this box first, or what it sets is lost.
                        try { receiver.OnAfterDeserialize(); }
                        catch (Exception e) { Debug.LogException(e); }
                    }
                    else
                    {
                        m_Callbacks.Add(receiver);
                    }
                }
                return target;
            }

            /// <summary>Fields the JSON does not name: JsonUtility gives null lists and serializable
            /// class fields new instances; arrays and strings stay null (measured).</summary>
            static void FillNulls(object target, Type type, int depth)
            {
                foreach (var member in SerializationRules.Members(type))
                {
                    if (member.Field.FieldType.IsValueType) continue;
                    object fill = null;
                    switch (member.Shape)
                    {
                        case Shape.List:
                            fill = Activator.CreateInstance(member.Field.FieldType);
                            break;
                        case Shape.Composite:
                            if (depth < 7) fill = SerializationRules.Create(member.Field.FieldType);
                            break;
                    }
                    if (fill == null || member.Field.GetValue(target) != null) continue;
                    member.Field.SetValue(target, fill);
                    if (member.Shape == Shape.Composite) FillNulls(fill, fill.GetType(), depth + 1);
                }
            }

            object ReadList(JsonNode node, Type fieldType, Type elementType, Shape shape, object existing, int depth)
            {
                if (node.Kind != JsonKind.Array) return existing;
                var items = node.Items;
                if (fieldType.IsArray)
                {
                    var array = Array.CreateInstance(elementType, items.Count);
                    for (int i = 0; i < items.Count; i++) array.SetValue(ReadValue(items[i], elementType, shape, null, depth), i);
                    return array;
                }
                var list = (IList)Activator.CreateInstance(fieldType);
                foreach (var item in items) list.Add(ReadValue(item, elementType, shape, null, depth));
                return list;
            }

            object ReadValue(JsonNode node, Type type, Shape shape, object existing, int depth)
            {
                switch (shape)
                {
                    case Shape.Bool: return node.Kind == JsonKind.Bool ? node.Bool : node.Number != 0;
                    case Shape.SByte: return (sbyte)node.Number;
                    case Shape.Byte: return (byte)node.Number;
                    case Shape.Short: return (short)node.Number;
                    case Shape.UShort: return (ushort)node.Number;
                    case Shape.Int: return (int)node.Number;
                    case Shape.UInt: return (uint)node.Number;
                    case Shape.Long: return node.Integer;
                    case Shape.ULong: return node.UnsignedInteger;
                    case Shape.Char: return (char)(int)node.Number;
                    case Shape.Float: return (float)node.Number;
                    case Shape.Double: return node.Number;
                    case Shape.String: return TransferString(node.Kind == JsonKind.String ? node.Text : node.Kind == JsonKind.Null ? "" : node.Text);
                    case Shape.Enum: return Enum.ToObject(type, node.Integer);
                    case Shape.LazyReference:
                    {
                        var guidNode = node.Get("guid");
                        if (Editor && guidNode != null && guidNode.Kind == JsonKind.String && guidNode.Text.Length > 0)
                        {
                            var asset = AssetDatabaseRuntime.Load(guidNode.Text, node.Get("fileID")?.Integer ?? 0, typeof(Object));
                            return LazyReferences.Make(type, asset != null ? asset.GetInstanceID() : 0);
                        }
                        return LazyReferences.Make(type, (int)(node.Get("instanceID")?.Number ?? 0));
                    }
                    case Shape.UnityObject:
                    {
                        var guidNode = node.Get("guid");
                        if (Editor && guidNode != null && guidNode.Kind == JsonKind.String && guidNode.Text.Length > 0)
                        {
                            var asset = AssetDatabaseRuntime.Load(guidNode.Text, node.Get("fileID")?.Integer ?? 0, type);
                            return asset != null && type.IsInstanceOfType(asset) ? asset : null;
                        }
                        // EditorJsonUtility does not bring references by instance back (measured).
                        if (Editor) return null;
                        var id = (int)(node.Get("instanceID")?.Number ?? 0);
                        var obj = id == 0 ? null : ObjectRegistry.FindById(id);
                        return (object)obj != null && type.IsInstanceOfType(obj) ? obj : null;
                    }
                    case Shape.Vector2: return new Vector2(F(node, "x"), F(node, "y"));
                    case Shape.Vector3: return new Vector3(F(node, "x"), F(node, "y"), F(node, "z"));
                    case Shape.Vector4: return new Vector4(F(node, "x"), F(node, "y"), F(node, "z"), F(node, "w"));
                    case Shape.Quaternion: return new Quaternion(F(node, "x"), F(node, "y"), F(node, "z"), F(node, "w"));
                    case Shape.Color: return new Color(F(node, "r"), F(node, "g"), F(node, "b"), F(node, "a"));
                    case Shape.Color32: return new Color32((byte)F(node, "r"), (byte)F(node, "g"), (byte)F(node, "b"), (byte)F(node, "a"));
                    case Shape.Vector2Int: return new Vector2Int((int)F(node, "x"), (int)F(node, "y"));
                    case Shape.Vector3Int: return new Vector3Int((int)F(node, "x"), (int)F(node, "y"), (int)F(node, "z"));
                    case Shape.Rect: return new Rect(F(node, "x"), F(node, "y"), F(node, "width"), F(node, "height"));
                    case Shape.RectInt: return new RectInt((int)F(node, "x"), (int)F(node, "y"), (int)F(node, "width"), (int)F(node, "height"));
                    case Shape.LayerMask: return (LayerMask)(int)(uint)(node.Get("m_Bits")?.UnsignedInteger ?? 0);
                    case Shape.RectOffset: return new RectOffset((int)F(node, "m_Left"), (int)F(node, "m_Right"), (int)F(node, "m_Top"), (int)F(node, "m_Bottom"));
                    case Shape.Bounds:
                    {
                        var c = node.Get("m_Center") ?? JsonNode.Empty;
                        var e = node.Get("m_Extent") ?? JsonNode.Empty;
                        return new Bounds(new Vector3(F(c, "x"), F(c, "y"), F(c, "z")), 2f * new Vector3(F(e, "x"), F(e, "y"), F(e, "z")));
                    }
                    case Shape.BoundsInt:
                    {
                        var p = node.Get("m_Position") ?? JsonNode.Empty;
                        var s = node.Get("m_Size") ?? JsonNode.Empty;
                        return new BoundsInt(new Vector3Int((int)F(p, "x"), (int)F(p, "y"), (int)F(p, "z")), new Vector3Int((int)F(s, "x"), (int)F(s, "y"), (int)F(s, "z")));
                    }
                    case Shape.Matrix4x4:
                    {
                        var m = new Matrix4x4();
                        for (int r = 0; r < 4; r++)
                            for (int c = 0; c < 4; c++)
                                m[r, c] = F(node, $"e{r}{c}");
                        return m;
                    }
                    case Shape.Hash128: return Hash128.Parse(node.Get("Hash")?.Text ?? "");
                    // Members the text does not name keep their value (measured, tests/projects/builtinserial).
                    case Shape.RenderingLayerMask:
                    {
                        var mask = existing is RenderingLayerMask current ? current : default;
                        if (node.Get("m_Bits") is JsonNode bits) mask.value = unchecked((uint)bits.UnsignedInteger);
                        return mask;
                    }
                    case Shape.SphericalHarmonicsL2:
                    {
                        var sh = existing is UnityEngine.Rendering.SphericalHarmonicsL2 current ? current : default;
                        var names = UnityEngine.Rendering.SphericalHarmonicsL2.SerializedNames;
                        for (int i = 0; i < names.Length; i++)
                            if (node.Get(names[i]) != null) sh.SetCoefficient(i, F(node, names[i]));
                        return sh;
                    }
                    case Shape.GuiStyleState:
                    case Shape.Composite:
                    {
                        if (node.Kind != JsonKind.Object || depth > 10) return existing;
                        var target = SerializationRules.IsGuiWrapper(type) ? SerializationRules.Create(type) : existing ?? SerializationRules.Create(type);
                        return ReadFields(target, target.GetType(), node, depth, shape == Shape.GuiStyleState);
                    }
                    // The whole value is read from the text (what text names only some members
                    // leaves is not repeatable in the Editor: not measured).
                    case Shape.Gradient:
                        if (node.Kind != JsonKind.Object) return existing;
                        return BuiltinReaders.Gradient((key, missing) => node.Get(key) is JsonNode n ? (int)n.Number : missing,
                            key => node.Get(key) is JsonNode c ? new Color(F(c, "r"), F(c, "g"), F(c, "b"), F(c, "a")) : Color.white);
                    case Shape.AnimationCurve:
                    {
                        if (node.Kind != JsonKind.Object) return existing;
                        var keys = new List<Keyframe>();
                        foreach (var k in node.Get("m_Curve")?.Items ?? new List<JsonNode>())
                            keys.Add(BuiltinReaders.Keyframe((key, missing) => k.Get(key) is JsonNode n ? (float)n.Number : missing));
                        return BuiltinReaders.AnimationCurve(keys, (int)(node.Get("m_PreInfinity")?.Number ?? 2), (int)(node.Get("m_PostInfinity")?.Number ?? 2));
                    }
                    default:
                        return existing;
                }
            }

            static float F(JsonNode node, string key) => (float)(node.Get(key)?.Number ?? 0);
        }

        // ------------------------------------------------------------------ parsing

        enum JsonKind { Null, Bool, Number, String, Array, Object }

        sealed class JsonNode
        {
            internal static readonly JsonNode Empty = new JsonNode { Kind = JsonKind.Object, Members = new List<(string, JsonNode)>() };

            internal JsonKind Kind;
            internal bool Bool;
            /// <summary>A number's or string's text.</summary>
            internal string Text = "";
            /// <summary>A number's value as read from its text (<see cref="JsonNumbers.TryRead"/>).</summary>
            internal double Value;
            internal List<JsonNode> Items;
            internal List<(string Key, JsonNode Value)> Members;

            internal JsonNode Get(string key)
            {
                if (Members == null) return null;
                // The last duplicate wins, as in Unity's reader.
                for (int i = Members.Count - 1; i >= 0; i--)
                    if (Members[i].Key == key) return Members[i].Value;
                return null;
            }

            internal double Number
            {
                get
                {
                    if (Kind == JsonKind.Bool) return Bool ? 1 : 0;
                    if (Kind != JsonKind.Number && Kind != JsonKind.String) return 0;
                    switch (Text)
                    {
                        case "NaN": return double.NaN;
                        case "Infinity": return double.PositiveInfinity;
                        case "-Infinity": return double.NegativeInfinity;
                    }
                    if (Kind == JsonKind.Number) return Value;
                    return double.TryParse(Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
                }
            }

            internal long Integer =>
                long.TryParse(Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : (long)Number;

            internal ulong UnsignedInteger =>
                ulong.TryParse(Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : (ulong)Math.Max(0, Number);
        }

        static class JsonParser
        {
            internal static JsonNode Parse(string text)
            {
                int i = 0;
                var node = ParseValue(text, ref i);
                SkipSpace(text, ref i);
                if (i < text.Length) throw Error("The document root must not be followed by other values.");
                return node;
            }

            static ArgumentException Error(string message) => new ArgumentException("JSON parse error: " + message);

            static void SkipSpace(string s, ref int i)
            {
                while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            }

            static JsonNode ParseValue(string s, ref int i)
            {
                SkipSpace(s, ref i);
                if (i >= s.Length) throw Error("The document is empty.");
                char c = s[i];
                switch (c)
                {
                    case '{': return ParseObject(s, ref i);
                    case '[': return ParseArray(s, ref i);
                    case '"': return new JsonNode { Kind = JsonKind.String, Text = ParseString(s, ref i) };
                    case 't': Expect(s, ref i, "true"); return new JsonNode { Kind = JsonKind.Bool, Bool = true };
                    case 'f': Expect(s, ref i, "false"); return new JsonNode { Kind = JsonKind.Bool, Bool = false };
                    case 'n': Expect(s, ref i, "null"); return new JsonNode { Kind = JsonKind.Null };
                    case 'N': Expect(s, ref i, "NaN"); return new JsonNode { Kind = JsonKind.Number, Text = "NaN" };
                    case 'I': Expect(s, ref i, "Infinity"); return new JsonNode { Kind = JsonKind.Number, Text = "Infinity" };
                }
                if (c == '-' || (c >= '0' && c <= '9'))
                {
                    int start = i;
                    if (c == '-' && i + 1 < s.Length && s[i + 1] == 'I')
                    {
                        i++;
                        Expect(s, ref i, "Infinity");
                        return new JsonNode { Kind = JsonKind.Number, Text = "-Infinity" };
                    }
                    i++;
                    while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.' || s[i] == 'e' || s[i] == 'E' || s[i] == '+' || s[i] == '-')) i++;
                    string text = s.Substring(start, i - start);
                    double number;
                    // Text that is not one number (a leading zero, two points) and releases whose
                    // reading is not measured keep the nearest double of what parses, else 0.
                    if (!Compat.JsonNumberTextMeasured) Nearest(text, out number);
                    else if (!JsonNumbers.TryRead(text, out number, out int read)) throw Error("Number too big to be stored in double.");
                    else if (read != text.Length) Nearest(text, out number);
                    return new JsonNode { Kind = JsonKind.Number, Text = text, Value = number };
                }
                throw Error("Invalid value.");
            }

            static void Nearest(string text, out double value)
            {
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) value = 0;
            }

            static void Expect(string s, ref int i, string word)
            {
                if (string.CompareOrdinal(s, i, word, 0, word.Length) != 0) throw Error("Invalid value.");
                i += word.Length;
            }

            static JsonNode ParseObject(string s, ref int i)
            {
                var node = new JsonNode { Kind = JsonKind.Object, Members = new List<(string, JsonNode)>() };
                i++;
                SkipSpace(s, ref i);
                if (i < s.Length && s[i] == '}') { i++; return node; }
                while (true)
                {
                    SkipSpace(s, ref i);
                    if (i >= s.Length || s[i] != '"') throw Error("Missing a name for object member.");
                    var key = ParseString(s, ref i);
                    SkipSpace(s, ref i);
                    if (i >= s.Length || s[i] != ':') throw Error("Missing a colon after a name of object member.");
                    i++;
                    node.Members.Add((key, ParseValue(s, ref i)));
                    SkipSpace(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == '}') { i++; return node; }
                    throw Error("Missing a comma or '}' after an object member.");
                }
            }

            static JsonNode ParseArray(string s, ref int i)
            {
                var node = new JsonNode { Kind = JsonKind.Array, Items = new List<JsonNode>() };
                i++;
                SkipSpace(s, ref i);
                if (i < s.Length && s[i] == ']') { i++; return node; }
                while (true)
                {
                    node.Items.Add(ParseValue(s, ref i));
                    SkipSpace(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == ']') { i++; return node; }
                    throw Error("Missing a comma or ']' after an array element.");
                }
            }

            static string ParseString(string s, ref int i)
            {
                var sb = new StringBuilder();
                i++;
                while (i < s.Length)
                {
                    char c = s[i++];
                    if (c == '"') return sb.ToString();
                    if (c != '\\') { sb.Append(c); continue; }
                    if (i >= s.Length) break;
                    char e = s[i++];
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (i + 4 > s.Length) throw Error("Incorrect hex digit after \\u escape in string.");
                            sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                            i += 4;
                            break;
                        default: throw Error("Invalid escape character in string.");
                    }
                }
                throw Error("Missing a closing quotation mark in string.");
            }
        }
    }
}
