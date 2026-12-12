using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.Serialization;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>How a serialized field's type is stored.</summary>
    internal enum Shape
    {
        Unsupported,
        Bool, SByte, Byte, Short, UShort, Int, UInt, Long, ULong, Float, Double, Char, String, Enum,
        UnityObject,
        Vector2, Vector3, Vector4, Vector2Int, Vector3Int, Quaternion, Color, Color32, Rect, RectInt,
        Bounds, BoundsInt, Matrix4x4, LayerMask, Hash128,
        /// <summary>Built-in structs that are not CLR serializable: written as Unity's own payload.</summary>
        RenderingLayerMask, SphericalHarmonicsL2,
        /// <summary>A PropertyName: written as its string.</summary>
        PropertyName,
        AnimationCurve, Gradient, RectOffset, GuiStyleState,
        /// <summary>A [Serializable] class or struct written field by field.</summary>
        Composite,
        Array,
        List,
        /// <summary>A [SerializeReference] field: polymorphic, by reference id.</summary>
        ManagedReference,
        /// <summary>A LazyLoadReference&lt;T&gt;: stored as an object reference, held as an instance id.</summary>
        LazyReference,
    }

    /// <summary>The instance id inside a boxed LazyLoadReference&lt;T&gt;.</summary>
    internal static class LazyReferences
    {
        static readonly ConcurrentDictionary<Type, FieldInfo> s_Fields = new ConcurrentDictionary<Type, FieldInfo>();

        internal static void ClearCache() => s_Fields.Clear();

        internal static bool Is(Type t) => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(LazyLoadReference<>);

        static FieldInfo Field(Type t) => s_Fields.GetOrAdd(t, type => type.GetField("m_InstanceID", BindingFlags.Instance | BindingFlags.NonPublic));

        internal static int Id(object boxed) => boxed == null ? 0 : (int)Field(boxed.GetType()).GetValue(boxed);

        internal static object Make(Type t, int id)
        {
            var boxed = Activator.CreateInstance(t);
            Field(t).SetValue(boxed, id);
            return boxed;
        }

        /// <summary>The id a serialized reference gives: 0 for none, the object's id, else an id no
        /// object has (one per missing target), so the reference is set but broken.</summary>
        internal static int IdOf(ObjectRef reference, Object resolved) =>
            reference.IsNull ? 0 : resolved != null ? resolved.GetInstanceID() : ObjectRegistry.MissingId(reference);
    }

    internal sealed class SerializedMember
    {
        internal FieldInfo Field;
        internal string Name;
        internal string[] FormerNames;
        /// <summary>The names in an importer's .meta settings (see <see cref="SerializationRules.MetaName"/>).</summary>
        internal string MetaName;
        internal string[] FormerMetaNames;
        /// <summary>The former names that are no other member's current name (in the type's whole
        /// member chain): only such a name beside the current one can be an override written before
        /// the rename (a type may give a renamed field's old name to a new field, as UGUI's
        /// ColorBlock m_SelectedColor does with m_HighlightedColor).</summary>
        internal string[] OverridingFormerNames;
        internal string[] OverridingFormerMetaNames;
        internal Shape Shape;
        internal Type ElementType;
        internal Shape ElementShape;
    }

    /// <summary>
    /// Unity's serialization rules: which fields are serialized and how each type is written. Used
    /// to read scene and asset data, to clone objects (Instantiate), and by JsonUtility.
    /// </summary>
    internal static class SerializationRules
    {
        const int MaxDepth = 10;
        static readonly ConcurrentDictionary<Type, SerializedMember[]> s_Members = new ConcurrentDictionary<Type, SerializedMember[]>();

        internal static void ClearCache()
        {
            s_Members.Clear();
            LazyReferences.ClearCache();
        }

        static readonly Lazy<SerializedMember[]> s_GuiStateMembers = new Lazy<SerializedMember[]>(() => Build(typeof(GUIStyleState), true));

        /// <summary>The serialized fields of a type, base class fields first, in declaration order.</summary>
        internal static SerializedMember[] Members(Type type, bool guiStatePayload = false) =>
            guiStatePayload ? s_GuiStateMembers.Value : s_Members.GetOrAdd(type, t => Build(t));

        internal static bool IsComposite(Shape shape) => shape == Shape.Composite || shape == Shape.GuiStyleState;

        // GUIStyle's managed fields cache views of its serialized payload. Keep that schema
        // shared by scene loading, JSON and cloning instead of relying on field annotations.
        static readonly string[] s_GuiStyleFields = {
            "m_Name", "m_Normal", "m_Hover", "m_Active", "m_Focused", "m_OnNormal", "m_OnHover", "m_OnActive", "m_OnFocused",
            "m_Border", "m_Margin", "m_Padding", "m_Overflow", "m_Font", "m_FontSize", "m_FontStyle", "m_Alignment",
            "m_WordWrap", "m_RichText", "m_TextClipping", "m_ImagePosition", "m_ContentOffset", "m_FixedWidth", "m_FixedHeight",
            "m_StretchWidth", "m_StretchHeight", "m_IsSDF",
        };

        internal static bool IsGuiWrapper(Type type) => type == typeof(GUIStyle) || type == typeof(GUIStyleState);

        /// <summary>A field's name in the settings an importer keeps in its asset's .meta file: a
        /// leading <c>m_</c> dropped and the next letter lower-cased (<c>m_SvgType</c> is written
        /// <c>svgType</c>, at every nesting level; other names unchanged), as the Unity 6000.0.71f1
        /// Editor writes a ScriptedImporter's fields (tests/projects/uitkvector).</summary>
        internal static string MetaName(string name) =>
            name.Length > 2 && name.StartsWith("m_", StringComparison.Ordinal)
                ? char.ToLowerInvariant(name[2]) + name.Substring(3)
                : name;

        static SerializedMember[] Build(Type type, bool guiStatePayload = false)
        {
            // A style state alone is an empty managed wrapper. Its payload belongs to GUIStyle.
            if (type == typeof(GUIStyleState) && !guiStatePayload) return Array.Empty<SerializedMember>();
            var chain = new List<Type>();
            for (var t = type; t != null && t != typeof(object) && t != typeof(MonoBehaviour) && t != typeof(ScriptableObject)
                 && t != typeof(Behaviour) && t != typeof(Component) && t != typeof(Object); t = t.BaseType)
                chain.Add(t);
            chain.Reverse();
            var members = new List<SerializedMember>();
            foreach (var t in chain)
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                bool guiStyle = t == typeof(GUIStyle);
                var fields = guiStyle
                    ? Array.ConvertAll(s_GuiStyleFields, name => t.GetField(name, flags) ?? throw new MissingFieldException(t.FullName, name))
                    : t.GetFields(flags);
                foreach (var field in fields)
                {
                    if (field.IsInitOnly || field.IsLiteral || (!guiStyle && field.IsDefined(typeof(NonSerializedAttribute), false)))
                        continue;
                    bool managedReference = field.IsDefined(typeof(SerializeReference), false);
                    bool marked = guiStyle || field.IsPublic || field.IsDefined(typeof(SerializeField), false) || managedReference;
                    if (!marked) continue;
                    var member = new SerializedMember { Field = field, Name = field.Name };
                    var former = field.GetCustomAttributes<FormerlySerializedAsAttribute>(false);
                    var names = new List<string>();
                    foreach (var f in former) names.Add(f.oldName);
                    // Unity's SRP global settings container stores editor settings under
                    // `m_SettingsList` and only copies them to `m_RuntimeSettings` during Editor
                    // player-build serialization; standalone players loading raw project YAML
                    // read `m_SettingsList` as a fallback when `m_RuntimeSettings` is absent.
                    if (field.Name == "m_RuntimeSettings"
                        && t.FullName == "UnityEngine.Rendering.RenderPipelineGraphicsSettingsContainer")
                    {
                        names.Add("m_SettingsList");
                    }
                    member.FormerNames = names.ToArray();
                    member.MetaName = MetaName(field.Name);
                    member.FormerMetaNames = Array.ConvertAll(member.FormerNames, MetaName);
                    if (managedReference)
                    {
                        member.Shape = ManagedReferenceShape(field.FieldType, out member.ElementType);
                        if (member.Shape == Shape.Unsupported) continue;
                        member.ElementShape = Shape.ManagedReference;
                    }
                    else
                    {
                        member.Shape = guiStyle && field.FieldType == typeof(GUIStyleState) ? Shape.GuiStyleState : Classify(field.FieldType, 0);
                        if (member.Shape == Shape.Unsupported) continue;
                        if (member.Shape == Shape.Array || member.Shape == Shape.List)
                        {
                            member.ElementType = ElementOf(field.FieldType);
                            member.ElementShape = Classify(member.ElementType, 1);
                            if (member.ElementShape == Shape.Unsupported || member.ElementShape == Shape.Array || member.ElementShape == Shape.List)
                                continue;
                        }
                    }
                    members.Add(member);
                }
            }
            var currentNames = new HashSet<string>(StringComparer.Ordinal);
            var currentMetaNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in members)
            {
                currentNames.Add(m.Name);
                currentMetaNames.Add(m.MetaName);
            }
            foreach (var m in members)
            {
                m.OverridingFormerNames = Array.FindAll(m.FormerNames, n => !currentNames.Contains(n));
                m.OverridingFormerMetaNames = Array.FindAll(m.FormerMetaNames, n => !currentMetaNames.Contains(n));
            }
            return members.ToArray();
        }

        static Shape ManagedReferenceShape(Type type, out Type element)
        {
            element = null;
            if (type.IsArray)
            {
                element = type.GetElementType();
                return element.IsValueType ? Shape.Unsupported : Shape.Array;
            }
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            {
                element = type.GetGenericArguments()[0];
                return element.IsValueType ? Shape.Unsupported : Shape.List;
            }
            return type.IsValueType || typeof(Object).IsAssignableFrom(type) ? Shape.Unsupported : Shape.ManagedReference;
        }

        internal static Type ElementOf(Type collection) =>
            collection.IsArray ? collection.GetElementType() : collection.GetGenericArguments()[0];

        internal static Shape Classify(Type t, int depth)
        {
            if (t == typeof(bool)) return Shape.Bool;
            if (t == typeof(sbyte)) return Shape.SByte;
            if (t == typeof(byte)) return Shape.Byte;
            if (t == typeof(short)) return Shape.Short;
            if (t == typeof(ushort)) return Shape.UShort;
            if (t == typeof(int)) return Shape.Int;
            if (t == typeof(uint)) return Shape.UInt;
            if (t == typeof(long)) return Shape.Long;
            if (t == typeof(ulong)) return Shape.ULong;
            if (t == typeof(float)) return Shape.Float;
            if (t == typeof(double)) return Shape.Double;
            if (t == typeof(char)) return Shape.Char;
            if (t == typeof(string)) return Shape.String;
            if (t.IsEnum) return Shape.Enum;
            if (typeof(Object).IsAssignableFrom(t)) return Shape.UnityObject;
            if (t == typeof(Vector2)) return Shape.Vector2;
            if (t == typeof(Vector3)) return Shape.Vector3;
            if (t == typeof(Vector4)) return Shape.Vector4;
            if (t == typeof(Vector2Int)) return Shape.Vector2Int;
            if (t == typeof(Vector3Int)) return Shape.Vector3Int;
            if (t == typeof(Quaternion)) return Shape.Quaternion;
            if (t == typeof(Color)) return Shape.Color;
            if (t == typeof(Color32)) return Shape.Color32;
            if (t == typeof(Rect)) return Shape.Rect;
            if (t == typeof(RectInt)) return Shape.RectInt;
            if (t == typeof(Bounds)) return Shape.Bounds;
            if (t == typeof(BoundsInt)) return Shape.BoundsInt;
            if (t == typeof(Matrix4x4)) return Shape.Matrix4x4;
            if (t == typeof(LayerMask)) return Shape.LayerMask;
            if (t == typeof(Hash128)) return Shape.Hash128;
            if (t == typeof(RenderingLayerMask)) return Shape.RenderingLayerMask;
            if (t == typeof(UnityEngine.Rendering.SphericalHarmonicsL2)) return Shape.SphericalHarmonicsL2;
            if (t == typeof(PropertyName)) return Shape.PropertyName;
            if (t == typeof(AnimationCurve)) return Shape.AnimationCurve;
            if (t == typeof(Gradient)) return Shape.Gradient;
            if (t == typeof(RectOffset)) return Shape.RectOffset;
            if (t.IsArray) return t.GetArrayRank() == 1 ? Shape.Array : Shape.Unsupported;
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>)) return Shape.List;
            if (LazyReferences.Is(t)) return Shape.LazyReference;
            if (depth > MaxDepth) return Shape.Unsupported;
            if (IsSerializableComposite(t)) return Shape.Composite;
            return Shape.Unsupported;
        }

        static bool IsSerializableComposite(Type t)
        {
            if (t.IsAbstract || t.IsInterface || t.IsPointer || t.ContainsGenericParameters) return false;
            if (t.IsPrimitive || t == typeof(decimal) || t == typeof(IntPtr)) return false;
            if (!t.IsSerializable && t.GetCustomAttribute<SerializableAttribute>() == null) return false;
            var ns = t.Namespace ?? "";
            // Framework collections and the like are not serialized by Unity.
            if (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal))
                return false;
            if (typeof(Delegate).IsAssignableFrom(t)) return false;
            return true;
        }

        /// <summary>The empty value Unity gives a null built-in serialized class (AnimationCurve,
        /// Gradient, RectOffset) when it loads or copies one; null for other shapes.</summary>
        internal static object EmptyBuiltin(Shape shape)
        {
            switch (shape)
            {
                case Shape.AnimationCurve: return new AnimationCurve();
                case Shape.Gradient: return new Gradient();
                case Shape.RectOffset: return new RectOffset();
                default: return null;
            }
        }

        /// <summary>A new instance for a serialized class or struct: its constructor runs, as in Unity.</summary>
        internal static object Create(Type type)
        {
            if (type.IsValueType) return Activator.CreateInstance(type);
            var ctor = type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (ctor != null)
            {
                try { return ctor.Invoke(null); }
                catch (TargetInvocationException e) { Debug.LogException(e.InnerException ?? e); }
            }
            return RuntimeHelpers.GetUninitializedObject(type);
        }
    }

    /// <summary>Resolves serialized object references of the data being read.</summary>
    internal interface IReferenceResolver
    {
        Object Resolve(ObjectRef reference, Type expected);
    }

    /// <summary>Reads Unity's YAML serialization into objects.</summary>
    internal sealed class YamlReader
    {
        readonly IReferenceResolver m_Resolver;
        Dictionary<long, object> m_ManagedReferences;
        YNode m_ReferenceTable;
        Dictionary<long, YNode> m_RefIdIndex;
        readonly List<ISerializationCallbackReceiver> m_Callbacks = new List<ISerializationCallbackReceiver>();

        /// <summary>Whether the data is an importer's .meta settings, whose field names are
        /// written in their meta form (<see cref="SerializationRules.MetaName"/>).</summary>
        readonly bool m_MetaNames;

        internal YamlReader(IReferenceResolver resolver, bool metaNames = false)
        {
            m_Resolver = resolver;
            m_MetaNames = metaNames;
        }

        /// <summary>Fills the serialized fields of a script object (MonoBehaviour, ScriptableObject)
        /// from its document body, then runs OnAfterDeserialize callbacks.</summary>
        internal void ReadScriptObject(object target, YNode body)
        {
            m_ReferenceTable = body.Get("references");
            m_RefIdIndex = null;
            m_ManagedReferences = null;
            m_Callbacks.Clear();
            m_Script = target.GetType().Name;
            try { ReadFields(target, target.GetType(), body, 0, modLayers: ModificationLayerFields(body)); }
            finally { m_Script = null; }
            if (target is ISerializationCallbackReceiver receiver) m_Callbacks.Add(receiver);
            foreach (var callback in m_Callbacks)
            {
                try { callback.OnAfterDeserialize(); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        static YNode ModificationLayerFields(YNode body) =>
            body.Get(PrefabLinks.ModificationLayers)?.Get("fields");

        /// <summary>
        /// The node of a member: its own name's, else a former name's ([FormerlySerializedAs]).
        /// When <paramref name="modLayers"/> is present (a flattened PrefabInstance), former-name
        /// overrides take precedence only when they come from a newer PrefabInstance layer than
        /// the current name's value, matching Unity 6000.0.71f1 (within the same PrefabInstance,
        /// current-name overrides take precedence over former-name overrides; between multiple
        /// former-name overrides, the later entry in <c>m_Modifications</c> wins). Without layer
        /// metadata, a former name that is no other member's current name overlays the current one.
        /// </summary>
        YNode MemberNode(YNode map, SerializedMember member, YNode modLayers, out YNode memberLayers)
        {
            string currentName = m_MetaNames ? member.MetaName : member.Name;
            var node = map.Get(currentName);
            var curLayers = modLayers?.Get(currentName);
            if (node == null)
            {
                var formers = m_MetaNames ? member.FormerMetaNames : member.FormerNames;
                if (modLayers == null)
                {
                    memberLayers = null;
                    foreach (var former in formers)
                    {
                        node = map.Get(former);
                        if (node != null) break;
                    }
                    return node;
                }
                YNode best = null;
                YNode bestLayers = null;
                foreach (var former in formers)
                {
                    var old = map.Get(former);
                    if (old == null) continue;
                    var oldLayers = modLayers.Get(former);
                    if (best == null)
                    {
                        best = old;
                        bestLayers = oldLayers;
                    }
                    else
                    {
                        best = OverlayWithStamps(best, bestLayers, old, oldLayers, compareFullStamp: true, out bestLayers);
                    }
                }
                memberLayers = bestLayers;
                return best;
            }
            var overriding = m_MetaNames ? member.OverridingFormerMetaNames : member.OverridingFormerNames;
            if (overriding.Length == 0)
            {
                memberLayers = curLayers;
                return node;
            }
            if (modLayers == null)
            {
                memberLayers = null;
                foreach (var former in overriding)
                {
                    var old = map.Get(former);
                    if (old == null) continue;
                    return Overlay(node, old);
                }
                return node;
            }
            YNode bestFormer = null;
            YNode bestFormerLayers = null;
            foreach (var former in overriding)
            {
                var old = map.Get(former);
                if (old == null) continue;
                var oldLayers = modLayers.Get(former);
                if (bestFormer == null)
                {
                    bestFormer = old;
                    bestFormerLayers = oldLayers;
                }
                else
                {
                    bestFormer = OverlayWithStamps(bestFormer, bestFormerLayers, old, oldLayers, compareFullStamp: true, out bestFormerLayers);
                }
            }
            if (bestFormer == null)
            {
                memberLayers = curLayers;
                return node;
            }
            return OverlayWithStamps(node, curLayers, bestFormer, bestFormerLayers, compareFullStamp: false, out memberLayers);
        }

        static ulong StampOf(YNode layerNode) =>
            layerNode != null && layerNode.Kind == YKind.Scalar
            && ulong.TryParse(layerNode.Scalar, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)
                ? s : 0UL;

        static uint StampLayer(ulong stamp) => (uint)(stamp >> 32);

        static YNode OverlayWithStamps(YNode under, YNode underLayers, YNode over, YNode overLayers, bool compareFullStamp, out YNode mergedLayers)
        {
            if (under.Kind == YKind.Seq && over.Kind == YKind.Seq)
            {
                int len = Math.Max(under.Items.Length, over.Items.Length);
                var items = new YNode[len];
                var layerItems = new YNode[len];
                for (int i = 0; i < len; i++)
                {
                    var top = i < over.Items.Length ? over.Items[i] : null;
                    var bottom = i < under.Items.Length ? under.Items[i] : null;
                    var topL = overLayers?.Kind == YKind.Seq && i < overLayers.Items.Length ? overLayers.Items[i] : null;
                    var bottomL = underLayers?.Kind == YKind.Seq && i < underLayers.Items.Length ? underLayers.Items[i] : null;
                    if (top == null || top.IsNull)
                    {
                        items[i] = bottom ?? top;
                        layerItems[i] = bottomL ?? topL;
                    }
                    else if (bottom == null || bottom.IsNull)
                    {
                        items[i] = top;
                        layerItems[i] = topL;
                    }
                    else
                    {
                        items[i] = OverlayWithStamps(bottom, bottomL, top, topL, compareFullStamp, out layerItems[i]);
                    }
                }
                mergedLayers = new YNode { Kind = YKind.Seq, Items = layerItems };
                return new YNode { Kind = YKind.Seq, Items = items, CoverageOn = under.CoverageOn || over.CoverageOn };
            }
            if (under.Kind != YKind.Map || over.Kind != YKind.Map || IsReference(over) || IsReference(under))
            {
                ulong underStamp = StampOf(underLayers);
                ulong overStamp = StampOf(overLayers);
                bool overWins = compareFullStamp
                    ? overStamp > underStamp
                    : StampLayer(overStamp) > StampLayer(underStamp);
                mergedLayers = overWins ? overLayers : underLayers;
                return overWins ? over : under;
            }
            var keys = new List<string>(under.Keys);
            var values = new List<YNode>(under.Values);
            var layerVals = new List<YNode>(under.Keys.Length);
            for (int i = 0; i < under.Keys.Length; i++)
                layerVals.Add(underLayers?.Get(under.Keys[i]));
            for (int i = 0; i < over.Keys.Length; i++)
            {
                string key = over.Keys[i];
                var overVal = over.Values[i];
                var overL = overLayers?.Get(key);
                int at = keys.IndexOf(key);
                if (at < 0)
                {
                    keys.Add(key);
                    values.Add(overVal);
                    layerVals.Add(overL);
                }
                else
                {
                    values[at] = OverlayWithStamps(values[at], layerVals[at], overVal, overL, compareFullStamp, out var mergedL);
                    layerVals[at] = mergedL;
                }
            }
            mergedLayers = new YNode { Kind = YKind.Map, Keys = keys.ToArray(), Values = layerVals.ToArray() };
            return new YNode { Kind = YKind.Map, Keys = keys.ToArray(), Values = values.ToArray(), CoverageOn = under.CoverageOn || over.CoverageOn };
        }

        static bool IsReference(YNode map) => map.Get("fileID") != null || map.Get("rid") != null;

        /// <summary>A node with <paramref name="over"/>'s values over <paramref name="under"/>'s:
        /// maps key by key; sequences element by element, an element the override left empty (an
        /// override of a later element only) keeping the base's, the longer length kept (an
        /// override that shrinks a renamed array is not told from one of its later elements; not
        /// measured); anything else whole.</summary>
        static YNode Overlay(YNode under, YNode over)
        {
            if (under.Kind == YKind.Seq && over.Kind == YKind.Seq)
            {
                var items = new YNode[Math.Max(under.Items.Length, over.Items.Length)];
                for (int i = 0; i < items.Length; i++)
                {
                    var top = i < over.Items.Length ? over.Items[i] : null;
                    var bottom = i < under.Items.Length ? under.Items[i] : null;
                    items[i] = top == null || top.IsNull ? bottom ?? top : bottom == null ? top : Overlay(bottom, top);
                }
                return new YNode { Kind = YKind.Seq, Items = items, CoverageOn = under.CoverageOn || over.CoverageOn };
            }
            // An object reference ({fileID, guid, type}) or a managed reference ({rid}) is replaced
            // whole, as the prefab flattening sets a modified reference.
            if (under.Kind != YKind.Map || over.Kind != YKind.Map || IsReference(over) || IsReference(under)) return over;
            var keys = new List<string>(under.Keys);
            var values = new List<YNode>(under.Values);
            for (int i = 0; i < over.Keys.Length; i++)
            {
                int at = keys.IndexOf(over.Keys[i]);
                if (at < 0)
                {
                    keys.Add(over.Keys[i]);
                    values.Add(over.Values[i]);
                }
                else values[at] = Overlay(values[at], over.Values[i]);
            }
            return new YNode { Kind = YKind.Map, Keys = keys.ToArray(), Values = values.ToArray(), CoverageOn = under.CoverageOn || over.CoverageOn };
        }

        /// <summary>Use the reader's member table and built-in value readers without constructing
        /// project objects or invoking serialization callbacks. Used by doctor.</summary>
        internal void ScanScriptObject(Type type, YNode body)
        {
            m_ReferenceTable = body.Get("references");
            m_RefIdIndex = null;
            var visited = new HashSet<long>();
            void Fields(Type owner, YNode map, YNode modLayers, int depth, bool guiStatePayload = false)
            {
                if (map == null || map.Kind != YKind.Map) return;
                foreach (var member in SerializationRules.Members(owner, guiStatePayload))
                {
                    var node = MemberNode(map, member, modLayers, out var memberLayers);
                    if (node != null) Value(node, memberLayers, member.Field.FieldType, member.Shape, member.ElementType, member.ElementShape, depth);
                }
            }
            void Value(YNode node, YNode modLayers, Type valueType, Shape shape, Type element, Shape elementShape, int depth)
            {
                if (SerializationRules.IsComposite(shape)) { if (depth < 10) Fields(valueType, node, modLayers, depth + 1, shape == Shape.GuiStyleState); }
                else if (shape == Shape.Array || shape == Shape.List)
                {
                    int idx = 0;
                    foreach (var item in node.Seq())
                    {
                        var itemLayers = modLayers?.Kind == YKind.Seq && idx < modLayers.Items.Length ? modLayers.Items[idx] : null;
                        Value(item, itemLayers, element, elementShape, null, Shape.Unsupported, depth + 1);
                        idx++;
                    }
                }
                else if (shape == Shape.ManagedReference)
                {
                    long rid = ManagedReferenceId(node);
                    if (rid < 0 || !visited.Add(rid)) return;
                    var entry = ManagedReferenceEntry(rid);
                    var target = ManagedReferenceType(entry);
                    if (target != null) Fields(target, entry.Get("data"), null, 1);
                }
                else ScanLeafValue(node, valueType, shape, element, elementShape, depth);
            }
            void ScanLeafValue(YNode node, Type valueType, Shape shape, Type element, Shape elementShape, int depth)
            {
                static void Mark(YNode parent, string key)
                {
                    if (parent.Get(key) is { CoverageOn: true } child) child.CoverageRead = true;
                }
                // Mark the exact same coverage flags as ReadValue without parsing scalars or boxing
                // structs on large arrays during field-coverage scans.
                switch (shape)
                {
                    case Shape.SByte:
                    case Shape.Byte:
                    case Shape.Short:
                    case Shape.UShort:
                    case Shape.Int:
                    case Shape.UInt:
                    case Shape.Long:
                    case Shape.Float:
                    case Shape.Double:
                    case Shape.Char:
                    case Shape.Enum:
                        if (node.CoverageOn) node.CoverageRead = true;
                        return;
                    case Shape.String:
                        return;
                    case Shape.UnityObject:
                    case Shape.LazyReference:
                        if (node.Kind == YKind.Map) { Mark(node, "fileID"); Mark(node, "guid"); Mark(node, "type"); }
                        return;
                    case Shape.Bool:
                        if (node.Kind == YKind.Scalar && node.Scalar is "0" or "1" or "false" or "False" or "true" or "True")
                            return;
                        node.AsBool();
                        return;
                    case Shape.Vector2:
                    case Shape.Vector2Int:
                        Mark(node, "x"); Mark(node, "y");
                        return;
                    case Shape.Vector3:
                    case Shape.Vector3Int:
                        if (node.Kind == YKind.Map) { Mark(node, "x"); Mark(node, "y"); Mark(node, "z"); }
                        return;
                    case Shape.Vector4:
                    case Shape.Quaternion:
                        if (node.Kind == YKind.Map) { Mark(node, "x"); Mark(node, "y"); Mark(node, "z"); Mark(node, "w"); }
                        return;
                    case Shape.Color:
                        if (node.Kind == YKind.Map) { Mark(node, "r"); Mark(node, "g"); Mark(node, "b"); Mark(node, "a"); }
                        return;
                    case Shape.Color32:
                        Mark(node, "rgba");
                        return;
                    case Shape.Rect:
                    case Shape.RectInt:
                        Mark(node, "x"); Mark(node, "y"); Mark(node, "width"); Mark(node, "height");
                        return;
                    case Shape.Bounds:
                        if (node.Get("m_Center") is YNode c && c.Kind == YKind.Map) { Mark(c, "x"); Mark(c, "y"); Mark(c, "z"); }
                        if (node.Get("m_Extent") is YNode e && e.Kind == YKind.Map) { Mark(e, "x"); Mark(e, "y"); Mark(e, "z"); }
                        return;
                    case Shape.BoundsInt:
                        if (node.Get("m_Position") is YNode p) { Mark(p, "x"); Mark(p, "y"); Mark(p, "z"); }
                        if (node.Get("m_Size") is YNode s) { Mark(s, "x"); Mark(s, "y"); Mark(s, "z"); }
                        return;
                    default:
                        ReadValue(node, valueType, shape, element, elementShape, null, depth);
                        return;
                }
            }
            Fields(type, body, ModificationLayerFields(body), 0);
        }

        /// <summary>The script object being read (its class name) and its top-level field, for the
        /// placeholders of unassigned references (<see cref="Placeholders"/>); a reference of a
        /// nested class gets one without a message. The engine's own classes (GUIStyle's state,
        /// a GUISkin, events) keep null references, as their data is the engine's in the Editor
        /// (tests/projects/objecterrors `unassigned.style_*`).</summary>
        string m_Script, m_Field;
        bool m_Nested, m_EngineOwned;

        /// <summary>The placeholder of an unassigned reference read now, or null.</summary>
        Object Unassigned(Type type) =>
            m_Script == null || m_EngineOwned ? null : Placeholders.Make(type, m_Nested ? "" : Placeholders.Unassigned(m_Field, m_Script));

        internal void ReadFields(object target, Type type, YNode map, int depth, bool guiStatePayload = false, YNode modLayers = null)
        {
            // Accept YKind.Null alongside YKind.Map so unoverridden composite elements created by
            // PrefabInstance Array.size growth still run FillMissing (empty strings/arrays/lists
            // rather than null reference fields).
            if (map == null || (map.Kind != YKind.Map && map.Kind != YKind.Null)) return;
            bool wasNested = m_Nested, wasEngineOwned = m_EngineOwned;
            m_Nested = depth > 0;
            m_EngineOwned |= type.Assembly == typeof(Object).Assembly || type.Assembly == EditorHooks.Current.EditorAssembly;
            try { ReadMembers(target, type, map, depth, guiStatePayload, modLayers); }
            finally
            {
                m_Nested = wasNested;
                m_EngineOwned = wasEngineOwned;
            }
        }

        void ReadMembers(object target, Type type, YNode map, int depth, bool guiStatePayload, YNode modLayers)
        {
            foreach (var member in SerializationRules.Members(type, guiStatePayload))
            {
                if (depth == 0) m_Field = member.Name;
                var node = MemberNode(map, member, modLayers, out var memberLayers);
                if (node == null)
                {
                    // A reference the data does not name is unassigned all the same
                    // (tests/projects/objecterrors `unassigned.keyless`).
                    if (member.Shape == Shape.UnityObject && Unassigned(member.Field.FieldType) is { } placeholder
                        && ReferenceEquals(member.Field.GetValue(target), null))
                        member.Field.SetValue(target, placeholder);
                    else FillMissing(target, member, depth);
                    continue;
                }
                try
                {
                    var existing = member.Field.GetValue(target);
                    var value = member.Shape == Shape.ManagedReference
                        ? ReadManagedReference(node)
                        : (member.Shape == Shape.Array || member.Shape == Shape.List) && member.ElementShape == Shape.ManagedReference
                            ? ReadCollection(node, member.Field.FieldType, member.ElementType, Shape.ManagedReference, depth, memberLayers)
                            : ReadValue(node, member.Field.FieldType, member.Shape, member.ElementType, member.ElementShape, existing, depth, memberLayers);
                    member.Field.SetValue(target, value);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound: could not read field {type.Name}.{member.Name}: {e.Message}");
                }
            }
        }

        /// <summary>A serialized field the data lacks (added to the script since the data was
        /// written). The Editor writes every field when it imports or reloads objects, so such a
        /// field is never null there: arrays and lists are empty, strings "", serializable classes
        /// constructed (their own fields filled alike), curves and gradients default ones.</summary>
        internal static void FillMissing(object target, SerializedMember member, int depth)
        {
            try
            {
                var value = member.Field.GetValue(target);
                var filled = Filled(value, member.Field.FieldType, member.Shape, member.ElementType, depth);
                if (!ReferenceEquals(filled, value) || member.Field.FieldType.IsValueType) member.Field.SetValue(target, filled);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: could not initialize field {member.Field.DeclaringType?.Name}.{member.Name}: {e.Message}");
            }
        }

        static object Filled(object value, Type type, Shape shape, Type elementType, int depth)
        {
            switch (shape)
            {
                case Shape.Array:
                    return value ?? Array.CreateInstance(elementType, 0);
                case Shape.List:
                    return value ?? Activator.CreateInstance(type);
                case Shape.String:
                    return value ?? "";
                case Shape.AnimationCurve:
                case Shape.Gradient:
                case Shape.RectOffset:
                    return value ?? SerializationRules.EmptyBuiltin(shape);
                case Shape.GuiStyleState:
                case Shape.Composite:
                    if (depth >= 10) return value;
                    value ??= SerializationRules.Create(type);
                    foreach (var nested in SerializationRules.Members(type, shape == Shape.GuiStyleState))
                        FillMissing(value, nested, depth + 1);
                    return value;
                default:
                    return value;
            }
        }

        internal object ReadValue(YNode node, Type type, Shape shape, Type elementType, Shape elementShape, object existing, int depth, YNode modLayers = null)
        {
            switch (shape)
            {
                case Shape.Bool: return node.AsBool();
                case Shape.SByte: return (sbyte)node.AsLong();
                case Shape.Byte: return (byte)node.AsLong();
                case Shape.Short: return (short)node.AsLong();
                case Shape.UShort: return (ushort)node.AsLong();
                case Shape.Int: return (int)node.AsLong();
                case Shape.UInt: return (uint)node.AsLong();
                case Shape.Long: return node.AsLong();
                case Shape.ULong: return node.AsULong();
                case Shape.Float: return node.AsFloat();
                case Shape.Double: return node.AsDouble();
                case Shape.Char: return (char)node.AsLong();
                case Shape.String: return node.Kind == YKind.Scalar ? node.Scalar : "";
                case Shape.Enum: return Enum.ToObject(type, node.AsLong());
                case Shape.UnityObject:
                {
                    var reference = node.AsRef();
                    if (reference.IsNull) return Unassigned(type);
                    var obj = m_Resolver.Resolve(reference, type);
                    // A reference keeps an object that compares equal to null (an asset object whose
                    // script is missing: tests/projects/gameinterop timeline.CutsceneMissing).
                    return (object)obj != null && type.IsInstanceOfType(obj) ? obj : null;
                }
                case Shape.LazyReference:
                {
                    // The target's type is not checked: a reference to another type is set and
                    // not broken, and reading its asset fails the cast (measured).
                    var reference = node.AsRef();
                    var obj = reference.IsNull ? null : m_Resolver.Resolve(reference, typeof(Object));
                    return LazyReferences.Make(type, LazyReferences.IdOf(reference, obj));
                }
                case Shape.Vector2: return new Vector2(node.Float("x"), node.Float("y"));
                case Shape.Vector3: return new Vector3(node.Float("x"), node.Float("y"), node.Float("z"));
                case Shape.Vector4: return new Vector4(node.Float("x"), node.Float("y"), node.Float("z"), node.Float("w"));
                case Shape.Vector2Int: return new Vector2Int(node.Int("x"), node.Int("y"));
                case Shape.Vector3Int: return new Vector3Int(node.Int("x"), node.Int("y"), node.Int("z"));
                case Shape.Quaternion: return new Quaternion(node.Float("x"), node.Float("y"), node.Float("z"), node.Float("w", 1f));
                case Shape.Color: return new Color(node.Float("r"), node.Float("g"), node.Float("b"), node.Float("a"));
                case Shape.Color32:
                {
                    uint rgba = (uint)node.Long("rgba");
                    return new Color32((byte)(rgba & 0xff), (byte)((rgba >> 8) & 0xff), (byte)((rgba >> 16) & 0xff), (byte)(rgba >> 24));
                }
                case Shape.Rect: return new Rect(node.Float("x"), node.Float("y"), node.Float("width"), node.Float("height"));
                case Shape.RectInt: return new RectInt(node.Int("x"), node.Int("y"), node.Int("width"), node.Int("height"));
                case Shape.Bounds: return new Bounds(node.Vector3("m_Center"), node.Vector3("m_Extent") * 2f);
                case Shape.BoundsInt:
                {
                    var p = node.Get("m_Position");
                    var s = node.Get("m_Size");
                    return new BoundsInt(p?.Int("x") ?? 0, p?.Int("y") ?? 0, p?.Int("z") ?? 0, s?.Int("x") ?? 0, s?.Int("y") ?? 0, s?.Int("z") ?? 0);
                }
                case Shape.Matrix4x4:
                {
                    var m = new Matrix4x4();
                    for (int r = 0; r < 4; r++)
                        for (int c = 0; c < 4; c++)
                            m[r, c] = node.Float($"e{r}{c}");
                    return m;
                }
                case Shape.LayerMask: return (LayerMask)(int)node.Long("m_Bits");
                case Shape.Hash128: return Hash128.Parse(node.Str("Hash", node.Kind == YKind.Scalar ? node.Scalar : ""));
                // Members the data does not name keep their value (as text read over an object).
                case Shape.RenderingLayerMask:
                {
                    var mask = existing is RenderingLayerMask current ? current : default;
                    if (node.Get("m_Bits") is YNode bits) mask.value = unchecked((uint)bits.AsLong());
                    return mask;
                }
                case Shape.SphericalHarmonicsL2:
                {
                    var sh = existing is UnityEngine.Rendering.SphericalHarmonicsL2 current ? current : default;
                    var names = UnityEngine.Rendering.SphericalHarmonicsL2.SerializedNames;
                    for (int i = 0; i < names.Length; i++)
                        if (node.Get(names[i]) is YNode coefficient) sh.SetCoefficient(i, coefficient.AsFloat());
                    return sh;
                }
                case Shape.PropertyName: return new PropertyName(node.Kind == YKind.Scalar ? node.Scalar : "");
                case Shape.AnimationCurve: return BuiltinReaders.AnimationCurve(node);
                case Shape.Gradient: return BuiltinReaders.Gradient(node);
                case Shape.RectOffset: return new RectOffset(node.Int("m_Left"), node.Int("m_Right"), node.Int("m_Top"), node.Int("m_Bottom"));
                case Shape.GuiStyleState:
                case Shape.Composite:
                {
                    var instance = existing ?? SerializationRules.Create(type);
                    ReadFields(instance, type, node, depth + 1, shape == Shape.GuiStyleState, modLayers);
                    if (instance is ISerializationCallbackReceiver receiver)
                    {
                        if (type.IsValueType)
                        {
                            // A struct is copied into its field when returned: its callback must
                            // run on this box first, or what it sets is lost.
                            try { receiver.OnAfterDeserialize(); }
                            catch (Exception e) { Debug.LogException(e); }
                        }
                        else
                        {
                            m_Callbacks.Add(receiver);
                        }
                    }
                    return instance;
                }
                case Shape.Array:
                case Shape.List:
                    return ReadCollection(node, type, elementType, elementShape, depth, modLayers);
                default:
                    return existing;
            }
        }

        internal static IList CreateListInstance(Type listType, int capacity)
        {
            try { return (IList)Activator.CreateInstance(listType, capacity); }
            catch (MissingMethodException) { return (IList)Activator.CreateInstance(listType); }
        }

        object ReadCollection(YNode node, Type collectionType, Type elementType, Shape elementShape, int depth, YNode modLayers = null)
        {
            IList items;
            int count;
            bool hexElement = (elementShape <= Shape.Double && elementShape >= Shape.Bool) || elementShape == Shape.Char || elementShape == Shape.Enum;
            if (node.Kind == YKind.Scalar && hexElement)
            {
                // Arrays of primitives and enums may be written as one hex string of their
                // little-endian bytes.
                var values = BuiltinReaders.HexArray(node.Scalar, elementType);
                count = values.Count;
                items = values;
            }
            else if (BuiltinReaders.IsHexOpLog(node) && hexElement)
            {
                var values = BuiltinReaders.HexArrayWithOps(node, elementType,
                    v => ReadValue(v, elementType, elementShape, null, Shape.Unsupported, null, depth + 1));
                count = values.Count;
                items = values;
            }
            else
            {
                count = node.Kind == YKind.Seq ? node.Items.Length : 0;
                items = null;
            }
            IList result;
            if (collectionType.IsArray) result = Array.CreateInstance(elementType, count);
            else result = CreateListInstance(collectionType, count);
            for (int i = 0; i < count; i++)
            {
                object value;
                if (items != null) value = items[i];
                else if (elementShape == Shape.ManagedReference) value = ReadManagedReference(node.Items[i]);
                else
                {
                    var itemLayers = modLayers?.Kind == YKind.Seq && i < modLayers.Items.Length ? modLayers.Items[i] : null;
                    value = ReadValue(node.Items[i], elementType, elementShape, null, Shape.Unsupported, null, depth + 1, itemLayers);
                }
                if (collectionType.IsArray) result[i] = value;
                else result.Add(value);
            }
            return result;
        }

        /// <summary>A managed reference against the object's `references` table: `{rid: N}` and a
        /// `RefIds` list (version 2, Unity 2021.2+), or `{id: N}` and entries keyed by the id as eight
        /// uppercase hex digits (version 1, Unity 2019.3 to 2021.1).</summary>
        static long ManagedReferenceId(YNode node) => node.Kind == YKind.Map ? node.Long("rid", node.Long("id", -2)) : node.AsLong(-2);

        static Type ManagedReferenceType(YNode entry)
        {
            var type = entry?.Get("type");
            return type == null ? null : TypeResolver.Find(type.Str("class"), type.Str("ns"), type.Str("asm"));
        }

        YNode ManagedReferenceEntry(long rid)
        {
            if (m_ReferenceTable == null) return null;
            var list = m_ReferenceTable.Get("RefIds");
            if (list != null)
            {
                if (m_RefIdIndex == null)
                {
                    m_RefIdIndex = new Dictionary<long, YNode>();
                    foreach (var entry in list.Seq())
                        m_RefIdIndex.TryAdd(entry.Long("rid", long.MinValue), entry);
                }
                return m_RefIdIndex.TryGetValue(rid, out var found) ? found : null;
            }
            return m_ReferenceTable.Get(rid.ToString("X8", CultureInfo.InvariantCulture));
        }

        object ReadManagedReference(YNode node)
        {
            long rid = ManagedReferenceId(node);
            if (rid < 0 || m_ReferenceTable == null) return null;
            m_ManagedReferences ??= new Dictionary<long, object>();
            if (m_ManagedReferences.TryGetValue(rid, out var existing)) return existing;
            var found = ManagedReferenceEntry(rid);
            var type = ManagedReferenceType(found);
            if (type == null) return null;
            var instance = SerializationRules.Create(type);
            m_ManagedReferences[rid] = instance;
            ManagedReferenceIds.Remember(instance, rid);
            ReadFields(instance, type, found.Get("data"), 1);
            if (instance is ISerializationCallbackReceiver receiver) m_Callbacks.Add(receiver);
            return instance;
        }
    }

    /// <summary>Copies serialized state from one object to another, as Instantiate does: serialized
    /// fields are copied (deeply), references into the cloned set are remapped, non-serialized
    /// fields keep the values the constructor gave them.</summary>
    internal sealed class SerializedCopier
    {
        readonly Func<Object, Object> m_Remap;
        readonly Dictionary<object, object> m_ManagedCopies = new Dictionary<object, object>(ReferenceEqualityComparer.Instance);

        internal SerializedCopier(Func<Object, Object> remap)
        {
            m_Remap = remap;
        }

        internal void CopyScriptObject(object source, object target)
        {
            if (source is ISerializationCallbackReceiver before)
            {
                try { before.OnBeforeSerialize(); }
                catch (Exception e) { Debug.LogException(e); }
            }
            CopyFields(source, target, source.GetType(), 0);
            if (target is ISerializationCallbackReceiver after)
            {
                try { after.OnAfterDeserialize(); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        void CopyFields(object source, object target, Type type, int depth, bool guiStatePayload = false)
        {
            foreach (var member in SerializationRules.Members(type, guiStatePayload))
            {
                var value = member.Field.GetValue(source);
                var current = member.Field.FieldType.IsValueType && SerializationRules.IsComposite(member.Shape) ? member.Field.GetValue(target) : null;
                member.Field.SetValue(target, Copy(value, member.Field.FieldType, member.Shape, member.ElementType, member.ElementShape, depth, current));
            }
        }

        /// <param name="current">The target's current value of a struct field: a copied struct starts
        /// from it, so its non-serialized members keep the copy's own values (an array element, with
        /// none, starts from the default; tests/projects/declarationextras clone.pair).</param>
        object Copy(object value, Type type, Shape shape, Type elementType, Shape elementShape, int depth, object current = null)
        {
            if (value == null)
            {
                // Unity never leaves a serialized class field or collection null.
                if (SerializationRules.IsComposite(shape) && !type.IsValueType) return SerializationRules.Create(type);
                if (shape == Shape.Array) return Array.CreateInstance(elementType, 0);
                if (shape == Shape.List) return Activator.CreateInstance(type);
                if (shape == Shape.String) return "";
                return SerializationRules.EmptyBuiltin(shape);
            }
            switch (shape)
            {
                case Shape.UnityObject:
                    return m_Remap((Object)value);
                case Shape.LazyReference:
                {
                    // References into the copied hierarchy point at the copies, as object references do.
                    int id = LazyReferences.Id(value);
                    var target = id == 0 ? null : ObjectRegistry.FindById(id);
                    var mapped = target != null ? m_Remap(target) : null;
                    return LazyReferences.Make(type, mapped != null ? mapped.GetInstanceID() : id);
                }
                case Shape.AnimationCurve:
                    return new AnimationCurve(((AnimationCurve)value).keys) { preWrapMode = ((AnimationCurve)value).preWrapMode, postWrapMode = ((AnimationCurve)value).postWrapMode };
                case Shape.Gradient:
                {
                    var g = (Gradient)value;
                    var copy = new Gradient { mode = g.mode };
                    copy.SetKeys(g.colorKeys, g.alphaKeys);
                    return copy;
                }
                case Shape.RectOffset:
                {
                    var r = (RectOffset)value;
                    return new RectOffset(r.left, r.right, r.top, r.bottom);
                }
                case Shape.GuiStyleState:
                case Shape.Composite:
                {
                    if (value is ISerializationCallbackReceiver before)
                    {
                        try { before.OnBeforeSerialize(); } catch (Exception e) { Debug.LogException(e); }
                    }
                    var copy = type.IsValueType && current != null ? current : SerializationRules.Create(type);
                    CopyFields(value, copy, type, depth + 1, shape == Shape.GuiStyleState);
                    if (copy is ISerializationCallbackReceiver after)
                    {
                        try { after.OnAfterDeserialize(); } catch (Exception e) { Debug.LogException(e); }
                    }
                    return copy;
                }
                case Shape.ManagedReference:
                {
                    if (m_ManagedCopies.TryGetValue(value, out var existing)) return existing;
                    var runtimeType = value.GetType();
                    var copy = SerializationRules.Create(runtimeType);
                    m_ManagedCopies[value] = copy;
                    CopyFields(value, copy, runtimeType, depth + 1);
                    return copy;
                }
                case Shape.Array:
                case Shape.List:
                {
                    var source = (IList)value;
                    IList result = type.IsArray ? Array.CreateInstance(elementType, source.Count) : YamlReader.CreateListInstance(type, source.Count);
                    for (int i = 0; i < source.Count; i++)
                    {
                        var item = source[i];
                        var element = elementShape == Shape.ManagedReference
                            ? (item == null ? null : Copy(item, item.GetType(), Shape.ManagedReference, null, Shape.Unsupported, depth + 1))
                            : Copy(item, elementType, elementShape, null, Shape.Unsupported, depth + 1);
                        if (type.IsArray) result[i] = element;
                        else result.Add(element);
                    }
                    return result;
                }
                default:
                    return value; // value types and strings are copied by assignment
            }
        }
    }

    /// <summary>How curves and gradients are laid out in serialized text (YAML and JSON alike).</summary>
    internal static class BuiltinLayout
    {
        /// <summary>The number of key slots a gradient stores, and the scale of its key times.</summary>
        internal const int GradientSlots = 8;
        internal const float GradientTimeScale = 65535f;

        internal static int KeyTime(float time) => (int)Math.Round(Mathf.Clamp01(time) * GradientTimeScale);

        /// <summary>A curve's infinity modes as stored (the reader's inverse): 0 ping-pong, 1 loop,
        /// 2 clamp.</summary>
        internal static int Infinity(WrapMode mode) => mode == WrapMode.PingPong ? 0 : mode == WrapMode.Loop ? 1 : 2;
    }

    internal static class BuiltinReaders
    {
        internal static AnimationCurve AnimationCurve(YNode node)
        {
            var keys = new List<Keyframe>();
            foreach (var k in node.Get("m_Curve")?.Seq() ?? Array.Empty<YNode>())
                keys.Add(Keyframe(k.Float));
            return AnimationCurve(keys, node.Int("m_PreInfinity", 2), node.Int("m_PostInfinity", 2));
        }

        /// <summary>A curve key from its stored members (the same in YAML and JSON text).</summary>
        internal static Keyframe Keyframe(Func<string, float, float> number)
        {
            var key = new Keyframe(number("time", 0f), number("value", 0f), number("inSlope", 0f), number("outSlope", 0f), number("inWeight", 1f / 3f), number("outWeight", 1f / 3f));
            key.weightedMode = (WeightedMode)(int)number("weightedMode", 0f);
#pragma warning disable CS0618
            key.tangentMode = (int)number("tangentMode", 0f);
#pragma warning restore CS0618
            return key;
        }

        /// <summary>A curve from its keys and its stored infinity modes.</summary>
        internal static AnimationCurve AnimationCurve(List<Keyframe> keys, int preInfinity, int postInfinity) =>
            new AnimationCurve(keys.ToArray()) { preWrapMode = WrapModeOf(preInfinity), postWrapMode = WrapModeOf(postInfinity) };

        /// <summary>Curves store their infinity modes as the engine's internal enum: 0 ping-pong,
        /// 1 loop, 2 clamp (the default).</summary>
        internal static WrapMode WrapModeOf(int infinity)
        {
            switch (infinity)
            {
                case 0: return WrapMode.PingPong;
                case 1: return WrapMode.Loop;
                default: return WrapMode.ClampForever;
            }
        }

        internal static Gradient Gradient(YNode node) => Gradient(node.Int, key => node.Color(key, UnityEngine.Color.white));

        /// <summary>A gradient from its stored members (the same in YAML and JSON text):
        /// `key0`..`key7`, whose colours are the colour keys' and whose alphas the alpha keys',
        /// their times `ctime*` and `atime*` in 1/65535 (<see cref="BuiltinLayout.GradientTimeScale"/>),
        /// `m_Mode`, `m_ColorSpace` and the numbers of keys.</summary>
        internal static Gradient Gradient(Func<string, int, int> integer, Func<string, Color> key)
        {
            // A gradient holds no more keys than it has slots, whatever the text says.
            int colorCount = Math.Clamp(integer("m_NumColorKeys", 2), 0, BuiltinLayout.GradientSlots);
            int alphaCount = Math.Clamp(integer("m_NumAlphaKeys", 2), 0, BuiltinLayout.GradientSlots);
            var colors = new GradientColorKey[colorCount];
            var alphas = new GradientAlphaKey[alphaCount];
            for (int i = 0; i < Math.Max(colorCount, alphaCount); i++)
            {
                var stored = key($"key{i}");
                if (i < colorCount) colors[i] = new GradientColorKey(new Color(stored.r, stored.g, stored.b, 1f), integer($"ctime{i}", 0) / BuiltinLayout.GradientTimeScale);
                if (i < alphaCount) alphas[i] = new GradientAlphaKey(stored.a, integer($"atime{i}", 0) / BuiltinLayout.GradientTimeScale);
            }
            var g = new Gradient { mode = (GradientMode)integer("m_Mode", 0), colorSpace = (ColorSpace)integer("m_ColorSpace", (int)ColorSpace.Uninitialized) };
            g.SetKeys(colors, alphas);
            return g;
        }

        internal static IList HexArray(string hex, Type elementType)
        {
            var stored = elementType.IsEnum ? Enum.GetUnderlyingType(elementType) : elementType;
            int size = Type.GetTypeCode(stored) switch
            {
                TypeCode.Boolean or TypeCode.Byte or TypeCode.SByte => 1,
                TypeCode.Char or TypeCode.Int16 or TypeCode.UInt16 => 2,
                TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Single => 4,
                TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Double => 8,
                _ => System.Runtime.InteropServices.Marshal.SizeOf(stored),
            };
            int count = hex.Length / 2 / size;
            var bytes = new byte[count * size];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = byte.Parse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var array = Array.CreateInstance(elementType, count);
            if (stored == typeof(bool))
            {
                for (int i = 0; i < count; i++) array.SetValue(bytes[i] != 0, i);
            }
            else if (elementType.IsEnum)
            {
                var raw = Array.CreateInstance(stored, count);
                Buffer.BlockCopy(bytes, 0, raw, 0, bytes.Length);
                for (int i = 0; i < count; i++) array.SetValue(Enum.ToObject(elementType, raw.GetValue(i)), i);
            }
            else
            {
                Buffer.BlockCopy(bytes, 0, array, 0, bytes.Length);
            }
            return array;
        }

        internal static bool IsHexOpLog(YNode node) =>
            node != null && node.Kind == YKind.Map && node.Get("__unbound_hex") != null;

        /// <summary>Decodes a packed-hex array node produced by <c>unbound_scene::path::set</c>
        /// when prefab modifications resize or edit a packed-hex scalar, replaying the recorded
        /// <c>size</c> and <c>index</c> operations in order using <paramref name="elementType"/>.</summary>
        internal static IList HexArrayWithOps(YNode node, Type elementType, Func<YNode, object> readElement)
        {
            var baseHex = node.Str("__unbound_hex");
            var baseArray = HexArray(baseHex, elementType);
            var list = new List<object>(baseArray.Count);
            for (int i = 0; i < baseArray.Count; i++) list.Add(baseArray[i]);
            object defaultValue = elementType.IsValueType ? Activator.CreateInstance(elementType) : null;
            var ops = node.Get("ops");
            if (ops != null)
            {
                foreach (var op in ops.Seq())
                {
                    if (op.Get("size") is YNode sizeNode)
                    {
                        int size = sizeNode.AsInt(-1);
                        if (size < 0) continue;
                        if (size < list.Count) list.RemoveRange(size, list.Count - size);
                        else
                        {
                            // Newly grown elements are default/zero-initialized (Unity 6000.0.71f1,
                            // tests/projects/prefabarrayoverride).
                            while (list.Count < size) list.Add(defaultValue);
                        }
                    }
                    else if (op.Get("index") is YNode indexNode)
                    {
                        int index = indexNode.AsInt(-1);
                        // Out-of-bounds element overrides are ignored and never grow the array
                        // (Unity 6000.0.71f1, tests/projects/prefabarrayoverride).
                        if (index >= 0 && index < list.Count)
                            list[index] = readElement(op.Get("value") ?? YNode.Null);
                    }
                }
            }
            return list;
        }
    }

    /// <summary>Finds game and engine types by the names serialized data uses.</summary>
    internal static class TypeResolver
    {
        static readonly ConcurrentDictionary<string, Type> s_Cache = new ConcurrentDictionary<string, Type>();

        /// <summary>`Namespace.Type, Assembly` as UnityEvents store it. Unity's own types resolve to
        /// Unbound's whatever module the name gives.</summary>
        internal static Type FindByAssemblyQualifiedName(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            int depth = 0, comma = -1;
            for (int i = 0; i < name.Length; i++)
            {
                if (name[i] == '[') depth++;
                else if (name[i] == ']') depth--;
                else if (name[i] == ',' && depth == 0) { comma = i; break; }
            }
            var typeName = (comma < 0 ? name : name.Substring(0, comma)).Trim();
            var assembly = comma < 0 ? null : name.Substring(comma + 1).Split(',')[0].Trim();
            if (assembly != null && (assembly == "UnityEngine" || assembly.StartsWith("UnityEngine.", StringComparison.Ordinal)))
                assembly = null;
            int dot = typeName.LastIndexOf('.');
            return Find(dot < 0 ? typeName : typeName.Substring(dot + 1), dot < 0 ? "" : typeName.Substring(0, dot), assembly)
                   ?? Find(dot < 0 ? typeName : typeName.Substring(dot + 1), dot < 0 ? "" : typeName.Substring(0, dot), null);
        }

        internal static void ClearCache() => s_Cache.Clear();

        internal static Type Find(string className, string ns, string assembly)
        {
            if (string.IsNullOrEmpty(className)) return null;
            var key = $"{assembly}|{ns}|{className}";
            return s_Cache.GetOrAdd(key, _ =>
            {
                // Nested types are written `Outer/Inner` (including inside generic arguments).
                var fullName = (string.IsNullOrEmpty(ns) ? "" : ns + ".") + className.Replace('/', '+');
                foreach (var asm in GameDomain.Assemblies())
                {
                    if (!string.IsNullOrEmpty(assembly) && asm.GetName().Name != assembly) continue;
                    var type = ResolveInAssembly(asm, fullName);
                    if (type != null) return type;
                }
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (GameDomain.IsStaleCollectible(asm)) continue;
                    var type = ResolveInAssembly(asm, fullName);
                    if (type != null) return type;
                }
                if (fullName.IndexOf('[') >= 0)
                {
                    var qualified = string.IsNullOrEmpty(assembly) ? fullName : $"{fullName}, {assembly}";
                    return Type.GetType(qualified, ResolveReferencedAssembly, ResolveNamedType, throwOnError: false);
                }
                return null;
            });
        }

        static Type ResolveInAssembly(Assembly asm, string fullName)
        {
            var type = asm.GetType(fullName, false);
            if (type != null) return type;
            int bracket = fullName.IndexOf('[');
            if (bracket < 0) return null;
            // Only invoke the full resolver on the assembly that actually defines the generic type.
            if (asm.GetType(fullName.Substring(0, bracket), false) == null) return null;
            return Type.GetType(
                $"{fullName}, {asm.GetName().Name}",
                an => string.Equals(an.Name, asm.GetName().Name, StringComparison.Ordinal) ? asm : ResolveReferencedAssembly(an),
                ResolveNamedType,
                throwOnError: false);
        }

        static Assembly ResolveReferencedAssembly(AssemblyName name)
        {
            var shortName = name?.Name;
            if (string.IsNullOrEmpty(shortName)) return null;
            if (shortName == "UnityEngine" || shortName.StartsWith("UnityEngine.", StringComparison.Ordinal))
                return typeof(UnityEngine.Object).Assembly;
            if (shortName == "UnityEditor" || shortName.StartsWith("UnityEditor.", StringComparison.Ordinal))
                return EditorHooks.Current.EditorAssembly ?? typeof(UnityEngine.Object).Assembly;
            foreach (var asm in GameDomain.Assemblies())
                if (string.Equals(asm.GetName().Name, shortName, StringComparison.Ordinal)) return asm;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                if (!GameDomain.IsStaleCollectible(asm) && string.Equals(asm.GetName().Name, shortName, StringComparison.Ordinal)) return asm;
            try { return Assembly.Load(name); }
            catch { return null; }
        }

        static Type ResolveNamedType(Assembly asm, string typeName, bool ignoreCase)
        {
            if (asm != null)
            {
                var direct = asm.GetType(typeName, false, ignoreCase);
                if (direct != null) return direct;
            }
            foreach (var a in GameDomain.Assemblies())
            {
                var found = a.GetType(typeName, false, ignoreCase);
                if (found != null) return found;
            }
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (GameDomain.IsStaleCollectible(a)) continue;
                var found = a.GetType(typeName, false, ignoreCase);
                if (found != null) return found;
            }
            return null;
        }
    }
}
