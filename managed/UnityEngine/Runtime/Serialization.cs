using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
        internal Delegate FastSetter;
        internal bool FastSetterInitialized;
        internal bool FastSetterIsInt32Enum;
    }

    /// <summary>
    /// Unity's serialization rules: which fields are serialized and how each type is written. Used
    /// to read scene and asset data, to clone objects (Instantiate), and by JsonUtility.
    /// </summary>
    internal static class SerializationRules
    {
        const int MaxDepth = 10;
        static readonly ConcurrentDictionary<Type, SerializedMember[]> s_Members = new ConcurrentDictionary<Type, SerializedMember[]>();
        // Ephemeron table so collectible game AssemblyLoadContexts unload cleanly without strong static roots.
        static readonly ConditionalWeakTable<Type, Func<object>> s_Factories = new ConditionalWeakTable<Type, Func<object>>();

        internal static void ClearCache()
        {
            s_Members.Clear();
            s_Factories.Clear();
            LazyReferences.ClearCache();
            SerializedCopier.ClearCache();
            ObjectConstruction.ClearCache();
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
        internal static object Create(Type type) => FactoryFor(type)();

        internal static Func<object> FactoryFor(Type type)
        {
            if (s_Factories.TryGetValue(type, out var factory)) return factory;
            factory = BuildFactory(type);
            s_Factories.AddOrUpdate(type, factory);
            return factory;
        }

        static Func<object> BuildFactory(Type type) =>
            BuildFactory(type, RuntimeFeature.IsDynamicCodeSupported);

        internal static Func<object> BuildFactory(Type type, bool useDynamicCode)
        {
            if (type.IsValueType)
            {
                var valueCtor = type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                if (useDynamicCode)
                {
                    try
                    {
                        var dm = new DynamicMethod("UnboundNewVal_" + type.Name, typeof(object), Type.EmptyTypes, restrictedSkipVisibility: true);
                        var il = dm.GetILGenerator();
                        if (valueCtor != null)
                        {
                            il.Emit(OpCodes.Newobj, valueCtor);
                        }
                        else
                        {
                            var loc = il.DeclareLocal(type);
                            il.Emit(OpCodes.Ldloca_S, loc);
                            il.Emit(OpCodes.Initobj, type);
                            il.Emit(OpCodes.Ldloc, loc);
                        }
                        il.Emit(OpCodes.Box, type);
                        il.Emit(OpCodes.Ret);
                        return (Func<object>)dm.CreateDelegate(typeof(Func<object>));
                    }
                    catch (PlatformNotSupportedException) { }
                }
                if (valueCtor != null)
                    return () => valueCtor.Invoke(BindingFlags.DoNotWrapExceptions, binder: null, parameters: null, culture: null);
                return () => RuntimeHelpers.GetUninitializedObject(type);
            }
            var ctor = type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (ctor != null)
            {
                Func<object> raw = null;
                if (useDynamicCode)
                {
                    try
                    {
                        var dm = new DynamicMethod("UnboundNewObj_" + type.Name, typeof(object), Type.EmptyTypes, restrictedSkipVisibility: true);
                        var il = dm.GetILGenerator();
                        il.Emit(OpCodes.Newobj, ctor);
                        il.Emit(OpCodes.Ret);
                        raw = (Func<object>)dm.CreateDelegate(typeof(Func<object>));
                    }
                    catch (PlatformNotSupportedException) { }
                }
                raw ??= () => ctor.Invoke(BindingFlags.DoNotWrapExceptions, binder: null, parameters: null, culture: null);
                return () =>
                {
                    try { return raw(); }
                    catch (Exception e)
                    {
                        Debug.LogException(e);
                        return RuntimeHelpers.GetUninitializedObject(type);
                    }
                };
            }
            return () => RuntimeHelpers.GetUninitializedObject(type);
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
        Object m_MissingOwner;
        List<MissingPathSegment> m_MissingPath;
        int m_MissingPathStart;

        /// <summary>The placeholder of an unassigned reference read now, or null.</summary>
        Object Unassigned(Type type) =>
            m_Script == null || m_EngineOwned ? null : Placeholders.Make(type, m_Nested ? "" : Placeholders.Unassigned(m_Field, m_Script));

        void TrackMissingReference(string leafName, YNode node, Object resolved)
        {
            var owner = m_MissingOwner;
            if (owner == null) return;
            var reference = node.AsRef();
            if (!reference.IsNull && (object)resolved == null && !string.IsNullOrEmpty(reference.Guid))
                MissingReferences.Record(owner, MissingReferences.FormatPath(m_MissingPath, m_MissingPathStart, leafName), reference);
            else if (MissingReferences.HasAny(owner))
                MissingReferences.Clear(owner, MissingReferences.FormatPath(m_MissingPath, m_MissingPathStart, leafName));
        }

        internal void ReadFields(object target, Type type, YNode map, int depth, bool guiStatePayload = false, YNode modLayers = null)
        {
            // Accept YKind.Null alongside YKind.Map so unoverridden composite elements created by
            // PrefabInstance Array.size growth still run FillMissing (empty strings/arrays/lists
            // rather than null reference fields).
            if (map == null || (map.Kind != YKind.Map && map.Kind != YKind.Null)) return;
            bool wasNested = m_Nested, wasEngineOwned = m_EngineOwned;
            Object prevOwner = m_MissingOwner;
            int prevPathStart = m_MissingPathStart;
            int prevPathCount = m_MissingPath?.Count ?? 0;
            if (depth == 0)
            {
                m_MissingOwner = target as Object;
                m_MissingPathStart = prevPathCount;
            }
            m_Nested = depth > 0;
            m_EngineOwned |= type.Assembly == typeof(Object).Assembly || type.Assembly == EditorHooks.Current.EditorAssembly;
            try { ReadMembers(target, type, map, depth, guiStatePayload, modLayers); }
            finally
            {
                m_Nested = wasNested;
                m_EngineOwned = wasEngineOwned;
                if (depth == 0)
                {
                    if (m_MissingPath != null && m_MissingPath.Count > prevPathCount)
                        m_MissingPath.RemoveRange(prevPathCount, m_MissingPath.Count - prevPathCount);
                    m_MissingPathStart = prevPathStart;
                    m_MissingOwner = prevOwner;
                }
            }
        }

        static bool NeedsFillMissing(Shape shape) => shape switch
        {
            Shape.Array or Shape.List or Shape.String or
            Shape.AnimationCurve or Shape.Gradient or Shape.RectOffset or
            Shape.GuiStyleState or Shape.Composite => true,
            _ => false,
        };

        static bool NeedsExistingValue(Shape shape) => shape switch
        {
            Shape.RenderingLayerMask or Shape.SphericalHarmonicsL2 or
            Shape.GuiStyleState or Shape.Composite or Shape.Unsupported => true,
            _ => false,
        };

        static Delegate GetFastSetter(SerializedMember member)
        {
            if (System.Threading.Volatile.Read(ref member.FastSetterInitialized)) return member.FastSetter;
            if (!RuntimeFeature.IsDynamicCodeSupported)
            {
                System.Threading.Volatile.Write(ref member.FastSetterInitialized, true);
                return null;
            }
            var field = member.Field;
            var declaring = field.DeclaringType;
            if (declaring == null || declaring.IsValueType || field.IsInitOnly || field.IsLiteral)
            {
                System.Threading.Volatile.Write(ref member.FastSetterInitialized, true);
                return null;
            }
            var fieldType = field.FieldType;
            Type valueParam = member.Shape switch
            {
                Shape.Bool => typeof(bool),
                Shape.Int => typeof(int),
                Shape.Long => typeof(long),
                Shape.Float => typeof(float),
                Shape.Double => typeof(double),
                Shape.String => typeof(string),
                Shape.Vector2 => typeof(Vector2),
                Shape.Vector3 => typeof(Vector3),
                Shape.Vector4 => typeof(Vector4),
                Shape.Quaternion => typeof(Quaternion),
                Shape.Color => typeof(Color),
                Shape.Color32 => typeof(Color32),
                Shape.Rect => typeof(Rect),
                Shape.Enum when Enum.GetUnderlyingType(fieldType) == typeof(int) => typeof(int),
                Shape.UnityObject or Shape.Array or Shape.List or Shape.AnimationCurve or Shape.Gradient or Shape.RectOffset or Shape.ManagedReference => typeof(object),
                Shape.Composite or Shape.GuiStyleState when !fieldType.IsValueType => typeof(object),
                _ => null,
            };
            if (valueParam == null)
            {
                System.Threading.Volatile.Write(ref member.FastSetterInitialized, true);
                return null;
            }
            try
            {
                var dm = new DynamicMethod(
                    "UnboundSet_" + declaring.Name + "_" + field.Name,
                    typeof(void),
                    new[] { typeof(object), valueParam },
                    restrictedSkipVisibility: true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, declaring);
                il.Emit(OpCodes.Ldarg_1);
                if (valueParam == typeof(object) && fieldType != typeof(object))
                    il.Emit(OpCodes.Castclass, fieldType);
                il.Emit(OpCodes.Stfld, field);
                il.Emit(OpCodes.Ret);
                var del = dm.CreateDelegate(typeof(Action<,>).MakeGenericType(typeof(object), valueParam));
                if (member.Shape == Shape.Enum) member.FastSetterIsInt32Enum = true;
                member.FastSetter = del;
                System.Threading.Volatile.Write(ref member.FastSetterInitialized, true);
                return del;
            }
            catch
            {
                System.Threading.Volatile.Write(ref member.FastSetterInitialized, true);
                return null;
            }
        }

        bool TryReadAndSetFast(object target, SerializedMember member, YNode node)
        {
            var del = GetFastSetter(member);
            if (del == null) return false;
            switch (member.Shape)
            {
                case Shape.Bool:
                    ((Action<object, bool>)del)(target, node.AsBool());
                    return true;
                case Shape.Int:
                    ((Action<object, int>)del)(target, (int)node.AsLong());
                    return true;
                case Shape.Long:
                    ((Action<object, long>)del)(target, node.AsLong());
                    return true;
                case Shape.Float:
                    ((Action<object, float>)del)(target, node.AsFloat());
                    return true;
                case Shape.Double:
                    ((Action<object, double>)del)(target, node.AsDouble());
                    return true;
                case Shape.String:
                    ((Action<object, string>)del)(target, node.Kind == YKind.Scalar ? node.Scalar : "");
                    return true;
                case Shape.Enum when member.FastSetterIsInt32Enum:
                    ((Action<object, int>)del)(target, (int)node.AsLong());
                    return true;
                case Shape.UnityObject:
                {
                    var fieldType = member.Field.FieldType;
                    var reference = node.AsRef();
                    Object resolved;
                    if (reference.IsNull)
                    {
                        resolved = Unassigned(fieldType);
                        if (m_MissingOwner != null && MissingReferences.HasAny(m_MissingOwner))
                            MissingReferences.Clear(m_MissingOwner, MissingReferences.FormatPath(m_MissingPath, m_MissingPathStart, member.Name));
                    }
                    else
                    {
                        var obj = m_Resolver.Resolve(reference, fieldType);
                        resolved = (object)obj != null && fieldType.IsInstanceOfType(obj) ? obj : null;
                        if (m_MissingOwner != null)
                        {
                            if ((object)resolved == null && !string.IsNullOrEmpty(reference.Guid))
                                MissingReferences.Record(m_MissingOwner, MissingReferences.FormatPath(m_MissingPath, m_MissingPathStart, member.Name), reference);
                            else if (MissingReferences.HasAny(m_MissingOwner))
                                MissingReferences.Clear(m_MissingOwner, MissingReferences.FormatPath(m_MissingPath, m_MissingPathStart, member.Name));
                        }
                    }
                    ((Action<object, object>)del)(target, resolved);
                    return true;
                }
                case Shape.Vector2:
                    ((Action<object, Vector2>)del)(target, new Vector2(node.Float("x"), node.Float("y")));
                    return true;
                case Shape.Vector3:
                    ((Action<object, Vector3>)del)(target, new Vector3(node.Float("x"), node.Float("y"), node.Float("z")));
                    return true;
                case Shape.Vector4:
                    ((Action<object, Vector4>)del)(target, new Vector4(node.Float("x"), node.Float("y"), node.Float("z"), node.Float("w")));
                    return true;
                case Shape.Quaternion:
                    ((Action<object, Quaternion>)del)(target, new Quaternion(node.Float("x"), node.Float("y"), node.Float("z"), node.Float("w", 1f)));
                    return true;
                case Shape.Color:
                    ((Action<object, Color>)del)(target, new Color(node.Float("r"), node.Float("g"), node.Float("b"), node.Float("a")));
                    return true;
                case Shape.Color32:
                {
                    uint rgba = (uint)node.Long("rgba");
                    ((Action<object, Color32>)del)(target, new Color32((byte)(rgba & 0xff), (byte)((rgba >> 8) & 0xff), (byte)((rgba >> 16) & 0xff), (byte)(rgba >> 24)));
                    return true;
                }
                case Shape.Rect:
                    ((Action<object, Rect>)del)(target, new Rect(node.Float("x"), node.Float("y"), node.Float("width"), node.Float("height")));
                    return true;
                default:
                    return false;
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
                    if (member.Shape == Shape.UnityObject)
                    {
                        if (Unassigned(member.Field.FieldType) is { } placeholder
                            && ReferenceEquals(member.Field.GetValue(target), null))
                            member.Field.SetValue(target, placeholder);
                    }
                    else if (NeedsFillMissing(member.Shape))
                    {
                        FillMissing(target, member, depth);
                    }
                    continue;
                }
                try
                {
                    if (TryReadAndSetFast(target, member, node))
                        continue;
                    var existing = NeedsExistingValue(member.Shape) ? member.Field.GetValue(target) : null;
                    bool pushPath = m_MissingOwner != null && (SerializationRules.IsComposite(member.Shape)
                        || ((member.Shape == Shape.Array || member.Shape == Shape.List)
                            && (member.ElementShape == Shape.UnityObject || SerializationRules.IsComposite(member.ElementShape))));
                    if (pushPath) (m_MissingPath ??= new List<MissingPathSegment>(4)).Add(new MissingPathSegment { Name = member.Name, Index = -1 });
                    object value;
                    try
                    {
                        value = member.Shape == Shape.ManagedReference
                            ? ReadManagedReference(node)
                            : (member.Shape == Shape.Array || member.Shape == Shape.List) && member.ElementShape == Shape.ManagedReference
                                ? ReadCollection(node, member.Field.FieldType, member.ElementType, Shape.ManagedReference, depth, memberLayers)
                                : ReadValue(node, member.Field.FieldType, member.Shape, member.ElementType, member.ElementShape, existing, depth, memberLayers);
                    }
                    finally
                    {
                        if (pushPath) m_MissingPath.RemoveAt(m_MissingPath.Count - 1);
                    }
                    if (member.Shape == Shape.UnityObject)
                        TrackMissingReference(member.Name, node, value as Object);
                    if (GetFastSetter(member) is Action<object, object> objSetter)
                        objSetter(target, value);
                    else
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
            if (!NeedsFillMissing(member.Shape)) return;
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
                // little-endian bytes (or pre-decoded directly into RawBytes by YBinary). Avoid
                // allocating `T[]` via `Array.CreateInstance` when deserializing `List<T>` so
                // NativeAOT builds without `TEnum[]` metadata succeed.
                var values = node.RawBytes != null
                    ? BuiltinReaders.HexArray(node.RawBytes, elementType, typedArray: collectionType.IsArray)
                    : BuiltinReaders.HexArray(node.AsString(), elementType, typedArray: collectionType.IsArray);
                if (collectionType.IsArray)
                    return values;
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
            bool trackElementPath = m_MissingOwner != null && items == null
                && (elementShape == Shape.UnityObject || SerializationRules.IsComposite(elementShape));
            for (int i = 0; i < count; i++)
            {
                object value;
                if (items != null) value = items[i];
                else if (elementShape == Shape.ManagedReference) value = ReadManagedReference(node.Items[i]);
                else
                {
                    var itemLayers = modLayers?.Kind == YKind.Seq && i < modLayers.Items.Length ? modLayers.Items[i] : null;
                    if (trackElementPath) (m_MissingPath ??= new List<MissingPathSegment>(4)).Add(new MissingPathSegment { Name = null, Index = i });
                    try
                    {
                        value = ReadValue(node.Items[i], elementType, elementShape, null, Shape.Unsupported, null, depth + 1, itemLayers);
                        if (trackElementPath && elementShape == Shape.UnityObject)
                            TrackMissingReference(null, node.Items[i], value as Object);
                    }
                    finally
                    {
                        if (trackElementPath) m_MissingPath.RemoveAt(m_MissingPath.Count - 1);
                    }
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
            // ManagedReference payloads are serialized under `references.RefIds`, not as inline
            // fields on the outer UnityEngine.Object; suspend outer missing-ref tracking so an
            // unresolved asset ref inside a [SerializeReference] object cannot alias a root field.
            Object prevOwner = m_MissingOwner;
            int prevStart = m_MissingPathStart;
            int prevCount = m_MissingPath?.Count ?? 0;
            m_MissingOwner = null;
            try
            {
                ReadFields(instance, type, found.Get("data"), 1);
            }
            finally
            {
                if (m_MissingPath != null && m_MissingPath.Count > prevCount)
                    m_MissingPath.RemoveRange(prevCount, m_MissingPath.Count - prevCount);
                m_MissingPathStart = prevStart;
                m_MissingOwner = prevOwner;
            }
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
        readonly Dictionary<Object, Object> m_Map;
        readonly Object m_SingleFrom;
        readonly Object m_SingleTo;
        Dictionary<object, object> m_ManagedCopies;

        // Ephemeron tables so collectible game AssemblyLoadContexts unload with zero strong static roots.
        static readonly ConditionalWeakTable<Type, Action<object, object, SerializedCopier>> s_Plans =
            new ConditionalWeakTable<Type, Action<object, object, SerializedCopier>>();
        static readonly ConditionalWeakTable<Type, Delegate> s_StructArrayCopiers =
            new ConditionalWeakTable<Type, Delegate>();
        static readonly ConditionalWeakTable<Type, Delegate> s_StructListCopiers =
            new ConditionalWeakTable<Type, Delegate>();
        static readonly Lazy<Action<object, object, SerializedCopier>> s_GuiStatePlan =
            new Lazy<Action<object, object, SerializedCopier>>(() => BuildPlan(typeof(GUIStyleState), guiStatePayload: true));
        static readonly Action<object, object, SerializedCopier> s_NoOp = static (_, _, _) => { };

        static readonly MethodInfo s_CopyStringMethod = typeof(SerializedCopier).GetMethod(nameof(CopyString), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo s_RemapObjectMethod = typeof(SerializedCopier).GetMethod(nameof(RemapObject), BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly MethodInfo s_CopyCurveMethod = typeof(SerializedCopier).GetMethod(nameof(CopyAnimationCurve), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo s_CopyGradientMethod = typeof(SerializedCopier).GetMethod(nameof(CopyGradient), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo s_CopyRectOffsetMethod = typeof(SerializedCopier).GetMethod(nameof(CopyRectOffset), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo s_CopyCompositeClassMethod = typeof(SerializedCopier).GetMethod(nameof(CopyCompositeClass), BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly MethodInfo s_CopyCompositeStructBoxedMethod = typeof(SerializedCopier).GetMethod(nameof(CopyCompositeStructBoxed), BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly MethodInfo s_CopyManagedReferenceMethod = typeof(SerializedCopier).GetMethod(nameof(CopyManagedReference), BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly MethodInfo s_CopyLazyReferenceMethod = typeof(SerializedCopier).GetMethod(nameof(CopyLazyReference), BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly MethodInfo s_CopyCollectionFallbackMethod = typeof(SerializedCopier).GetMethod(nameof(CopyCollectionFallback), BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly MethodInfo s_CopyPlainArrayDef = typeof(SerializedCopier).GetMethod(nameof(CopyPlainArray), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo s_CopyStringArrayMethod = typeof(SerializedCopier).GetMethod(nameof(CopyStringArray), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo s_CopyUnityObjectArrayDef = typeof(SerializedCopier).GetMethod(nameof(CopyUnityObjectArray), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo s_CopyCompositeClassArrayDef = typeof(SerializedCopier).GetMethod(nameof(CopyCompositeClassArray), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo s_CopyCompositeStructArrayDef = typeof(SerializedCopier).GetMethod(nameof(CopyCompositeStructArray), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo s_CopyPlainListDef = typeof(SerializedCopier).GetMethod(nameof(CopyPlainList), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo s_CopyStringListMethod = typeof(SerializedCopier).GetMethod(nameof(CopyStringList), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo s_CopyUnityObjectListDef = typeof(SerializedCopier).GetMethod(nameof(CopyUnityObjectList), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo s_CopyCompositeClassListDef = typeof(SerializedCopier).GetMethod(nameof(CopyCompositeClassList), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo s_CopyCompositeStructListDef = typeof(SerializedCopier).GetMethod(nameof(CopyCompositeStructList), BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo s_GetTypeFromHandleMethod = typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle), BindingFlags.Static | BindingFlags.Public);

        internal static void ClearCache()
        {
            s_Plans.Clear();
            s_StructArrayCopiers.Clear();
            s_StructListCopiers.Clear();
        }

        internal SerializedCopier(Func<Object, Object> remap)
        {
            m_Remap = remap;
        }

        internal SerializedCopier(Dictionary<Object, Object> map)
        {
            m_Map = map;
        }

        internal SerializedCopier(Object singleFrom, Object singleTo)
        {
            m_SingleFrom = singleFrom;
            m_SingleTo = singleTo;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Object RemapObject(Object o)
        {
            if ((object)o == null) return null;
            if (m_Map != null) return m_Map.TryGetValue(o, out var mapped) ? mapped : o;
            if ((object)m_SingleFrom != null) return ReferenceEquals(o, m_SingleFrom) ? m_SingleTo : o;
            return m_Remap != null ? m_Remap(o) : o;
        }

        internal void CopyScriptObject(object source, object target)
        {
            if (source is ISerializationCallbackReceiver before)
            {
                try { before.OnBeforeSerialize(); }
                catch (Exception e) { Debug.LogException(e); }
            }
            PlanFor(source.GetType())(source, target, this);
            if (target is ISerializationCallbackReceiver after)
            {
                try { after.OnAfterDeserialize(); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        static Action<object, object, SerializedCopier> PlanFor(Type type, bool guiStatePayload = false)
        {
            if (guiStatePayload) return s_GuiStatePlan.Value;
            if (s_Plans.TryGetValue(type, out var plan)) return plan;
            plan = BuildPlan(type, guiStatePayload: false);
            s_Plans.AddOrUpdate(type, plan);
            return plan;
        }

        static bool IsPlainScalarShape(Shape shape) => shape switch
        {
            Shape.Bool or Shape.SByte or Shape.Byte or Shape.Short or Shape.UShort or
            Shape.Int or Shape.UInt or Shape.Long or Shape.ULong or Shape.Float or
            Shape.Double or Shape.Char or Shape.Enum or
            Shape.Vector2 or Shape.Vector3 or Shape.Vector4 or Shape.Vector2Int or Shape.Vector3Int or
            Shape.Quaternion or Shape.Color or Shape.Color32 or Shape.Rect or Shape.RectInt or
            Shape.Bounds or Shape.BoundsInt or Shape.Matrix4x4 or Shape.LayerMask or Shape.Hash128 or
            Shape.RenderingLayerMask or Shape.SphericalHarmonicsL2 or Shape.PropertyName => true,
            _ => false,
        };

        /// <summary>True when a value of <paramref name="type"/> can be copied with a plain assignment
        /// without losing target non-serialized struct fields, skipping remapping, or sharing mutable
        /// references.</summary>
        static bool IsPlainValueCopyable(Type type, Shape shape, int depth = 0)
        {
            if (IsPlainScalarShape(shape)) return true;
            if (shape != Shape.Composite || !type.IsValueType || depth > 10) return false;
            if (typeof(ISerializationCallbackReceiver).IsAssignableFrom(type)) return false;
            var serialized = SerializationRules.Members(type);
            // A struct with any non-serialized instance field must copy field-by-field so target
            // non-serialized members keep their own values (declarationextras clone.pair).
            var allInstanceFields = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (allInstanceFields.Length != serialized.Length) return false;
            for (int i = 0; i < serialized.Length; i++)
                if (!IsPlainValueCopyable(serialized[i].Field.FieldType, serialized[i].Shape, depth + 1))
                    return false;
            return true;
        }

        static Action<object, object, SerializedCopier> BuildPlan(Type type, bool guiStatePayload) =>
            BuildPlan(type, guiStatePayload, RuntimeFeature.IsDynamicCodeSupported);

        internal static Action<object, object, SerializedCopier> BuildPlan(Type type, bool guiStatePayload, bool useDynamicCode)
        {
            var members = SerializationRules.Members(type, guiStatePayload);
            if (members.Length == 0) return s_NoOp;

            if (useDynamicCode)
            {
                try
                {
                    // Anonymous hosted DynamicMethod (no non-collectible owner Module) stays collectible.
                    var dm = new DynamicMethod(
                        "UnboundCopy_" + type.Name,
                        typeof(void),
                        new[] { typeof(object), typeof(object), typeof(SerializedCopier) },
                        restrictedSkipVisibility: true);
                    var il = dm.GetILGenerator();
                    Action<ILGenerator> loadSrc;
                    Action<ILGenerator> loadDst;
                    if (type.IsValueType)
                    {
                        loadSrc = g => { g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Unbox, type); };
                        loadDst = g => { g.Emit(OpCodes.Ldarg_1); g.Emit(OpCodes.Unbox, type); };
                    }
                    else
                    {
                        var srcLocal = il.DeclareLocal(type);
                        var dstLocal = il.DeclareLocal(type);
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Castclass, type);
                        il.Emit(OpCodes.Stloc, srcLocal);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Castclass, type);
                        il.Emit(OpCodes.Stloc, dstLocal);
                        loadSrc = g => g.Emit(OpCodes.Ldloc, srcLocal);
                        loadDst = g => g.Emit(OpCodes.Ldloc, dstLocal);
                    }
                    EmitCopyMembers(il, type, loadSrc, loadDst, guiStatePayload, inlineDepth: 0, copierArgIndex: 2);
                    il.Emit(OpCodes.Ret);
                    return (Action<object, object, SerializedCopier>)dm.CreateDelegate(typeof(Action<object, object, SerializedCopier>));
                }
                catch (PlatformNotSupportedException) { }
            }

            return BuildReflectionPlan(members);
        }

        static Action<object, object, SerializedCopier> BuildReflectionPlan(SerializedMember[] members)
        {
            var plain = new bool[members.Length];
            for (int i = 0; i < members.Length; i++)
                plain[i] = IsPlainValueCopyable(members[i].Field.FieldType, members[i].Shape);

            return (src, dst, copier) =>
            {
                for (int i = 0; i < members.Length; i++)
                {
                    var m = members[i];
                    var field = m.Field;
                    var value = field.GetValue(src);
                    if (plain[i])
                    {
                        field.SetValue(dst, value);
                        continue;
                    }
                    var fieldType = field.FieldType;
                    switch (m.Shape)
                    {
                        case Shape.String:
                            field.SetValue(dst, CopyString((string)value));
                            break;
                        case Shape.UnityObject:
                            field.SetValue(dst, copier.RemapObject((Object)value));
                            break;
                        case Shape.AnimationCurve:
                            field.SetValue(dst, CopyAnimationCurve((AnimationCurve)value));
                            break;
                        case Shape.Gradient:
                            field.SetValue(dst, CopyGradient((Gradient)value));
                            break;
                        case Shape.RectOffset:
                            field.SetValue(dst, CopyRectOffset((RectOffset)value));
                            break;
                        case Shape.GuiStyleState:
                        case Shape.Composite:
                            if (fieldType.IsValueType)
                                field.SetValue(dst, copier.CopyCompositeStructBoxed(value, field.GetValue(dst), fieldType));
                            else
                                field.SetValue(dst, copier.CopyCompositeClass(value, fieldType, m.Shape == Shape.GuiStyleState));
                            break;
                        case Shape.ManagedReference:
                            field.SetValue(dst, copier.CopyManagedReference(value));
                            break;
                        case Shape.LazyReference:
                            field.SetValue(dst, copier.CopyLazyReference(value, fieldType));
                            break;
                        case Shape.Array:
                            field.SetValue(dst, copier.CopyCollectionFallback(value, fieldType, Shape.Array, m.ElementType, m.ElementShape));
                            break;
                        case Shape.List:
                            field.SetValue(dst, copier.CopyCollectionFallback(value, fieldType, Shape.List, m.ElementType, m.ElementShape));
                            break;
                    }
                }
            };
        }

        static void EmitLoadCopier(ILGenerator il, int argIndex)
        {
            switch (argIndex)
            {
                case 0: il.Emit(OpCodes.Ldarg_0); break;
                case 1: il.Emit(OpCodes.Ldarg_1); break;
                case 2: il.Emit(OpCodes.Ldarg_2); break;
                case 3: il.Emit(OpCodes.Ldarg_3); break;
                default: il.Emit(OpCodes.Ldarg_S, (byte)argIndex); break;
            }
        }

        static void EmitCopyMembers(
            ILGenerator il,
            Type ownerType,
            Action<ILGenerator> loadSrc,
            Action<ILGenerator> loadDst,
            bool guiStatePayload,
            int inlineDepth,
            int copierArgIndex)
        {
            var members = SerializationRules.Members(ownerType, guiStatePayload);
            for (int i = 0; i < members.Length; i++)
            {
                var m = members[i];
                var field = m.Field;
                var fieldType = field.FieldType;
                var shape = m.Shape;

                if (IsPlainValueCopyable(fieldType, shape))
                {
                    loadDst(il);
                    loadSrc(il);
                    il.Emit(OpCodes.Ldfld, field);
                    il.Emit(OpCodes.Stfld, field);
                    continue;
                }

                switch (shape)
                {
                    case Shape.String:
                        loadDst(il);
                        loadSrc(il);
                        il.Emit(OpCodes.Ldfld, field);
                        il.Emit(OpCodes.Call, s_CopyStringMethod);
                        il.Emit(OpCodes.Stfld, field);
                        break;

                    case Shape.UnityObject:
                        loadDst(il);
                        EmitLoadCopier(il, copierArgIndex);
                        loadSrc(il);
                        il.Emit(OpCodes.Ldfld, field);
                        il.Emit(OpCodes.Call, s_RemapObjectMethod);
                        if (fieldType != typeof(Object))
                            il.Emit(OpCodes.Castclass, fieldType);
                        il.Emit(OpCodes.Stfld, field);
                        break;

                    case Shape.AnimationCurve:
                        loadDst(il);
                        loadSrc(il);
                        il.Emit(OpCodes.Ldfld, field);
                        il.Emit(OpCodes.Call, s_CopyCurveMethod);
                        il.Emit(OpCodes.Stfld, field);
                        break;

                    case Shape.Gradient:
                        loadDst(il);
                        loadSrc(il);
                        il.Emit(OpCodes.Ldfld, field);
                        il.Emit(OpCodes.Call, s_CopyGradientMethod);
                        il.Emit(OpCodes.Stfld, field);
                        break;

                    case Shape.RectOffset:
                        loadDst(il);
                        loadSrc(il);
                        il.Emit(OpCodes.Ldfld, field);
                        il.Emit(OpCodes.Call, s_CopyRectOffsetMethod);
                        il.Emit(OpCodes.Stfld, field);
                        break;

                    case Shape.GuiStyleState:
                    case Shape.Composite:
                        if (fieldType.IsValueType)
                        {
                            if (!typeof(ISerializationCallbackReceiver).IsAssignableFrom(fieldType) && inlineDepth < 10)
                            {
                                var f = field;
                                EmitCopyMembers(
                                    il,
                                    fieldType,
                                    g => { loadSrc(g); g.Emit(OpCodes.Ldflda, f); },
                                    g => { loadDst(g); g.Emit(OpCodes.Ldflda, f); },
                                    guiStatePayload: false,
                                    inlineDepth: inlineDepth + 1,
                                    copierArgIndex: copierArgIndex);
                            }
                            else
                            {
                                loadDst(il);
                                EmitLoadCopier(il, copierArgIndex);
                                loadSrc(il);
                                il.Emit(OpCodes.Ldfld, field);
                                il.Emit(OpCodes.Box, fieldType);
                                loadDst(il);
                                il.Emit(OpCodes.Ldfld, field);
                                il.Emit(OpCodes.Box, fieldType);
                                il.Emit(OpCodes.Ldtoken, fieldType);
                                il.Emit(OpCodes.Call, s_GetTypeFromHandleMethod);
                                il.Emit(OpCodes.Call, s_CopyCompositeStructBoxedMethod);
                                il.Emit(OpCodes.Unbox_Any, fieldType);
                                il.Emit(OpCodes.Stfld, field);
                            }
                        }
                        else
                        {
                            loadDst(il);
                            EmitLoadCopier(il, copierArgIndex);
                            loadSrc(il);
                            il.Emit(OpCodes.Ldfld, field);
                            il.Emit(OpCodes.Ldtoken, fieldType);
                            il.Emit(OpCodes.Call, s_GetTypeFromHandleMethod);
                            il.Emit(shape == Shape.GuiStyleState ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                            il.Emit(OpCodes.Call, s_CopyCompositeClassMethod);
                            if (fieldType != typeof(object))
                                il.Emit(OpCodes.Castclass, fieldType);
                            il.Emit(OpCodes.Stfld, field);
                        }
                        break;

                    case Shape.ManagedReference:
                        loadDst(il);
                        EmitLoadCopier(il, copierArgIndex);
                        loadSrc(il);
                        il.Emit(OpCodes.Ldfld, field);
                        il.Emit(OpCodes.Call, s_CopyManagedReferenceMethod);
                        if (fieldType != typeof(object))
                            il.Emit(OpCodes.Castclass, fieldType);
                        il.Emit(OpCodes.Stfld, field);
                        break;

                    case Shape.LazyReference:
                        loadDst(il);
                        EmitLoadCopier(il, copierArgIndex);
                        loadSrc(il);
                        il.Emit(OpCodes.Ldfld, field);
                        il.Emit(OpCodes.Box, fieldType);
                        il.Emit(OpCodes.Ldtoken, fieldType);
                        il.Emit(OpCodes.Call, s_GetTypeFromHandleMethod);
                        il.Emit(OpCodes.Call, s_CopyLazyReferenceMethod);
                        il.Emit(OpCodes.Unbox_Any, fieldType);
                        il.Emit(OpCodes.Stfld, field);
                        break;

                    case Shape.Array:
                        EmitCopyArrayField(il, field, fieldType, m.ElementType, m.ElementShape, loadSrc, loadDst, copierArgIndex);
                        break;

                    case Shape.List:
                        EmitCopyListField(il, field, fieldType, m.ElementType, m.ElementShape, loadSrc, loadDst, copierArgIndex);
                        break;
                }
            }
        }

        static bool CanFastCopyStructCollection(Type elemType, Shape elemShape) =>
            elemShape == Shape.Composite
            && elemType.IsValueType
            && !typeof(ISerializationCallbackReceiver).IsAssignableFrom(elemType)
            && elemType.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) == null;

        static void EmitCopyArrayField(
            ILGenerator il,
            FieldInfo field,
            Type fieldType,
            Type elemType,
            Shape elemShape,
            Action<ILGenerator> loadSrc,
            Action<ILGenerator> loadDst,
            int copierArgIndex)
        {
            loadDst(il);
            if (IsPlainValueCopyable(elemType, elemShape))
            {
                loadSrc(il);
                il.Emit(OpCodes.Ldfld, field);
                il.Emit(OpCodes.Call, s_CopyPlainArrayDef.MakeGenericMethod(elemType));
            }
            else if (elemShape == Shape.String)
            {
                loadSrc(il);
                il.Emit(OpCodes.Ldfld, field);
                il.Emit(OpCodes.Call, s_CopyStringArrayMethod);
            }
            else if (elemShape == Shape.UnityObject)
            {
                loadSrc(il);
                il.Emit(OpCodes.Ldfld, field);
                EmitLoadCopier(il, copierArgIndex);
                il.Emit(OpCodes.Call, s_CopyUnityObjectArrayDef.MakeGenericMethod(elemType));
            }
            else if (elemShape == Shape.Composite && !elemType.IsValueType)
            {
                loadSrc(il);
                il.Emit(OpCodes.Ldfld, field);
                EmitLoadCopier(il, copierArgIndex);
                il.Emit(OpCodes.Call, s_CopyCompositeClassArrayDef.MakeGenericMethod(elemType));
            }
            else if (CanFastCopyStructCollection(elemType, elemShape))
            {
                loadSrc(il);
                il.Emit(OpCodes.Ldfld, field);
                EmitLoadCopier(il, copierArgIndex);
                il.Emit(OpCodes.Call, s_CopyCompositeStructArrayDef.MakeGenericMethod(elemType));
            }
            else
            {
                EmitLoadCopier(il, copierArgIndex);
                loadSrc(il);
                il.Emit(OpCodes.Ldfld, field);
                il.Emit(OpCodes.Ldtoken, fieldType);
                il.Emit(OpCodes.Call, s_GetTypeFromHandleMethod);
                il.Emit(OpCodes.Ldc_I4, (int)Shape.Array);
                il.Emit(OpCodes.Ldtoken, elemType);
                il.Emit(OpCodes.Call, s_GetTypeFromHandleMethod);
                il.Emit(OpCodes.Ldc_I4, (int)elemShape);
                il.Emit(OpCodes.Call, s_CopyCollectionFallbackMethod);
                il.Emit(OpCodes.Castclass, fieldType);
            }
            il.Emit(OpCodes.Stfld, field);
        }

        static void EmitCopyListField(
            ILGenerator il,
            FieldInfo field,
            Type fieldType,
            Type elemType,
            Shape elemShape,
            Action<ILGenerator> loadSrc,
            Action<ILGenerator> loadDst,
            int copierArgIndex)
        {
            loadDst(il);
            if (IsPlainValueCopyable(elemType, elemShape))
            {
                loadSrc(il);
                il.Emit(OpCodes.Ldfld, field);
                il.Emit(OpCodes.Call, s_CopyPlainListDef.MakeGenericMethod(elemType));
            }
            else if (elemShape == Shape.String)
            {
                loadSrc(il);
                il.Emit(OpCodes.Ldfld, field);
                il.Emit(OpCodes.Call, s_CopyStringListMethod);
            }
            else if (elemShape == Shape.UnityObject)
            {
                loadSrc(il);
                il.Emit(OpCodes.Ldfld, field);
                EmitLoadCopier(il, copierArgIndex);
                il.Emit(OpCodes.Call, s_CopyUnityObjectListDef.MakeGenericMethod(elemType));
            }
            else if (elemShape == Shape.Composite && !elemType.IsValueType)
            {
                loadSrc(il);
                il.Emit(OpCodes.Ldfld, field);
                EmitLoadCopier(il, copierArgIndex);
                il.Emit(OpCodes.Call, s_CopyCompositeClassListDef.MakeGenericMethod(elemType));
            }
            else if (CanFastCopyStructCollection(elemType, elemShape))
            {
                loadSrc(il);
                il.Emit(OpCodes.Ldfld, field);
                EmitLoadCopier(il, copierArgIndex);
                il.Emit(OpCodes.Call, s_CopyCompositeStructListDef.MakeGenericMethod(elemType));
            }
            else
            {
                EmitLoadCopier(il, copierArgIndex);
                loadSrc(il);
                il.Emit(OpCodes.Ldfld, field);
                il.Emit(OpCodes.Ldtoken, fieldType);
                il.Emit(OpCodes.Call, s_GetTypeFromHandleMethod);
                il.Emit(OpCodes.Ldc_I4, (int)Shape.List);
                il.Emit(OpCodes.Ldtoken, elemType);
                il.Emit(OpCodes.Call, s_GetTypeFromHandleMethod);
                il.Emit(OpCodes.Ldc_I4, (int)elemShape);
                il.Emit(OpCodes.Call, s_CopyCollectionFallbackMethod);
                il.Emit(OpCodes.Castclass, fieldType);
            }
            il.Emit(OpCodes.Stfld, field);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static string CopyString(string value) => value ?? "";

        static AnimationCurve CopyAnimationCurve(AnimationCurve value) =>
            value == null
                ? new AnimationCurve()
                : new AnimationCurve(value.keys) { preWrapMode = value.preWrapMode, postWrapMode = value.postWrapMode };

        static Gradient CopyGradient(Gradient value)
        {
            if (value == null) return new Gradient();
            var copy = new Gradient { mode = value.mode };
            copy.SetKeys(value.colorKeys, value.alphaKeys);
            return copy;
        }

        static RectOffset CopyRectOffset(RectOffset value) =>
            value == null ? new RectOffset() : new RectOffset(value.left, value.right, value.top, value.bottom);

        object CopyCompositeClass(object value, Type type, bool guiStatePayload)
        {
            if (value == null) return SerializationRules.Create(type);
            if (value is ISerializationCallbackReceiver before)
            {
                try { before.OnBeforeSerialize(); }
                catch (Exception e) { Debug.LogException(e); }
            }
            var copy = SerializationRules.Create(type);
            PlanFor(type, guiStatePayload)(value, copy, this);
            if (copy is ISerializationCallbackReceiver after)
            {
                try { after.OnAfterDeserialize(); }
                catch (Exception e) { Debug.LogException(e); }
            }
            return copy;
        }

        object CopyCompositeStructBoxed(object value, object current, Type type)
        {
            if (value is ISerializationCallbackReceiver before)
            {
                try { before.OnBeforeSerialize(); }
                catch (Exception e) { Debug.LogException(e); }
            }
            var copy = current ?? SerializationRules.Create(type);
            PlanFor(type)(value, copy, this);
            if (copy is ISerializationCallbackReceiver after)
            {
                try { after.OnAfterDeserialize(); }
                catch (Exception e) { Debug.LogException(e); }
            }
            return copy;
        }

        object CopyManagedReference(object value)
        {
            if (value == null) return null;
            m_ManagedCopies ??= new Dictionary<object, object>(ReferenceEqualityComparer.Instance);
            if (m_ManagedCopies.TryGetValue(value, out var existing)) return existing;
            var runtimeType = value.GetType();
            var copy = SerializationRules.Create(runtimeType);
            m_ManagedCopies[value] = copy;
            PlanFor(runtimeType)(value, copy, this);
            return copy;
        }

        object CopyLazyReference(object value, Type type)
        {
            int id = LazyReferences.Id(value);
            var target = id == 0 ? null : ObjectRegistry.FindById(id);
            var mapped = target != null ? RemapObject(target) : null;
            return LazyReferences.Make(type, mapped != null ? mapped.GetInstanceID() : id);
        }

        static T[] CopyPlainArray<T>(T[] src)
        {
            if (src == null || src.Length == 0) return new T[0];
            var dst = new T[src.Length];
            Array.Copy(src, dst, src.Length);
            return dst;
        }

        static string[] CopyStringArray(string[] src)
        {
            if (src == null || src.Length == 0) return new string[0];
            var dst = new string[src.Length];
            for (int i = 0; i < src.Length; i++)
                dst[i] = src[i] ?? "";
            return dst;
        }

        static T[] CopyUnityObjectArray<T>(T[] src, SerializedCopier copier) where T : Object
        {
            if (src == null || src.Length == 0) return new T[0];
            var dst = new T[src.Length];
            for (int i = 0; i < src.Length; i++)
            {
                var v = src[i];
                dst[i] = (object)v != null ? (T)copier.RemapObject(v) : null;
            }
            return dst;
        }

        static T[] CopyCompositeClassArray<T>(T[] src, SerializedCopier copier) where T : class
        {
            if (src == null || src.Length == 0) return new T[0];
            var dst = new T[src.Length];
            var elemType = typeof(T);
            var factory = SerializationRules.FactoryFor(elemType);
            var plan = PlanFor(elemType);
            bool hasCallbacks = typeof(ISerializationCallbackReceiver).IsAssignableFrom(elemType);
            bool checkDerivedCallbacks = !hasCallbacks && !elemType.IsSealed;
            for (int i = 0; i < src.Length; i++)
            {
                var item = src[i];
                if (item == null) { dst[i] = (T)factory(); continue; }
                if (hasCallbacks || (checkDerivedCallbacks && item is ISerializationCallbackReceiver))
                {
                    try { ((ISerializationCallbackReceiver)item).OnBeforeSerialize(); }
                    catch (Exception e) { Debug.LogException(e); }
                }
                var copy = factory();
                plan(item, copy, copier);
                if (hasCallbacks)
                {
                    try { ((ISerializationCallbackReceiver)copy).OnAfterDeserialize(); }
                    catch (Exception e) { Debug.LogException(e); }
                }
                dst[i] = (T)copy;
            }
            return dst;
        }

        static T[] CopyCompositeStructArray<T>(T[] src, SerializedCopier copier) where T : struct
        {
            if (src == null || src.Length == 0) return new T[0];
            var fn = (Func<T[], SerializedCopier, T[]>)GetOrBuildStructArrayCopier<T>();
            return fn(src, copier);
        }

        static Delegate GetOrBuildStructArrayCopier<T>() where T : struct
        {
            var t = typeof(T);
            if (s_StructArrayCopiers.TryGetValue(t, out var cached)) return cached;
            var dm = new DynamicMethod(
                "UnboundCopyStructArr_" + t.Name,
                typeof(T[]),
                new[] { typeof(T[]), typeof(SerializedCopier) },
                restrictedSkipVisibility: true);
            var il = dm.GetILGenerator();
            var dstLocal = il.DeclareLocal(typeof(T[]));
            var lenLocal = il.DeclareLocal(typeof(int));
            var idxLocal = il.DeclareLocal(typeof(int));
            var loopHead = il.DefineLabel();
            var loopCond = il.DefineLabel();

            // int len = src.Length; T[] dst = new T[len];
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, lenLocal);
            il.Emit(OpCodes.Ldloc, lenLocal);
            il.Emit(OpCodes.Newarr, t);
            il.Emit(OpCodes.Stloc, dstLocal);

            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, idxLocal);
            il.Emit(OpCodes.Br, loopCond);

            il.MarkLabel(loopHead);
            EmitCopyMembers(
                il,
                t,
                g => { g.Emit(OpCodes.Ldarg_0); g.Emit(OpCodes.Ldloc, idxLocal); g.Emit(OpCodes.Ldelema, t); },
                g => { g.Emit(OpCodes.Ldloc, dstLocal); g.Emit(OpCodes.Ldloc, idxLocal); g.Emit(OpCodes.Ldelema, t); },
                guiStatePayload: false,
                inlineDepth: 1,
                copierArgIndex: 1);
            il.Emit(OpCodes.Ldloc, idxLocal);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, idxLocal);

            il.MarkLabel(loopCond);
            il.Emit(OpCodes.Ldloc, idxLocal);
            il.Emit(OpCodes.Ldloc, lenLocal);
            il.Emit(OpCodes.Blt, loopHead);

            il.Emit(OpCodes.Ldloc, dstLocal);
            il.Emit(OpCodes.Ret);

            var del = dm.CreateDelegate(typeof(Func<T[], SerializedCopier, T[]>));
            s_StructArrayCopiers.AddOrUpdate(t, del);
            return del;
        }

        static List<T> CopyPlainList<T>(List<T> src) =>
            src == null || src.Count == 0 ? new List<T>() : new List<T>(src);

        static List<string> CopyStringList(List<string> src)
        {
            if (src == null || src.Count == 0) return new List<string>();
            int count = src.Count;
            var dst = new List<string>(count);
            for (int i = 0; i < count; i++)
                dst.Add(src[i] ?? "");
            return dst;
        }

        static List<T> CopyUnityObjectList<T>(List<T> src, SerializedCopier copier) where T : Object
        {
            if (src == null || src.Count == 0) return new List<T>();
            int count = src.Count;
            var dst = new List<T>(count);
            for (int i = 0; i < count; i++)
            {
                var v = src[i];
                dst.Add((object)v != null ? (T)copier.RemapObject(v) : null);
            }
            return dst;
        }

        static List<T> CopyCompositeClassList<T>(List<T> src, SerializedCopier copier) where T : class
        {
            if (src == null || src.Count == 0) return new List<T>();
            int count = src.Count;
            var dst = new List<T>(count);
            var elemType = typeof(T);
            var factory = SerializationRules.FactoryFor(elemType);
            var plan = PlanFor(elemType);
            bool hasCallbacks = typeof(ISerializationCallbackReceiver).IsAssignableFrom(elemType);
            bool checkDerivedCallbacks = !hasCallbacks && !elemType.IsSealed;
            for (int i = 0; i < count; i++)
            {
                var item = src[i];
                if (item == null) { dst.Add((T)factory()); continue; }
                if (hasCallbacks || (checkDerivedCallbacks && item is ISerializationCallbackReceiver))
                {
                    try { ((ISerializationCallbackReceiver)item).OnBeforeSerialize(); }
                    catch (Exception e) { Debug.LogException(e); }
                }
                var copy = factory();
                plan(item, copy, copier);
                if (hasCallbacks)
                {
                    try { ((ISerializationCallbackReceiver)copy).OnAfterDeserialize(); }
                    catch (Exception e) { Debug.LogException(e); }
                }
                dst.Add((T)copy);
            }
            return dst;
        }

        static List<T> CopyCompositeStructList<T>(List<T> src, SerializedCopier copier) where T : struct
        {
            if (src == null || src.Count == 0) return new List<T>();
            var fn = (Func<List<T>, SerializedCopier, List<T>>)GetOrBuildStructListCopier<T>();
            return fn(src, copier);
        }

        static Delegate GetOrBuildStructListCopier<T>() where T : struct
        {
            var t = typeof(T);
            if (s_StructListCopiers.TryGetValue(t, out var cached)) return cached;
            var listType = typeof(List<T>);
            var spanType = typeof(Span<T>);
            var listCtor = listType.GetConstructor(new[] { typeof(int) });
            var getCount = listType.GetProperty(nameof(List<T>.Count)).GetGetMethod();
            var setCount = typeof(CollectionsMarshal).GetMethod(nameof(CollectionsMarshal.SetCount), BindingFlags.Static | BindingFlags.Public).MakeGenericMethod(t);
            var asSpan = typeof(CollectionsMarshal).GetMethod(nameof(CollectionsMarshal.AsSpan), BindingFlags.Static | BindingFlags.Public).MakeGenericMethod(t);
            var spanItem = spanType.GetMethod("get_Item", BindingFlags.Instance | BindingFlags.Public);

            var dm = new DynamicMethod(
                "UnboundCopyStructList_" + t.Name,
                listType,
                new[] { listType, typeof(SerializedCopier) },
                restrictedSkipVisibility: true);
            var il = dm.GetILGenerator();
            var countLocal = il.DeclareLocal(typeof(int));
            var dstLocal = il.DeclareLocal(listType);
            var srcSpanLocal = il.DeclareLocal(spanType);
            var dstSpanLocal = il.DeclareLocal(spanType);
            var idxLocal = il.DeclareLocal(typeof(int));
            var loopHead = il.DefineLabel();
            var loopCond = il.DefineLabel();

            // int count = src.Count; var dst = new List<T>(count); CollectionsMarshal.SetCount(dst, count);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, getCount);
            il.Emit(OpCodes.Stloc, countLocal);
            il.Emit(OpCodes.Ldloc, countLocal);
            il.Emit(OpCodes.Newobj, listCtor);
            il.Emit(OpCodes.Stloc, dstLocal);
            il.Emit(OpCodes.Ldloc, dstLocal);
            il.Emit(OpCodes.Ldloc, countLocal);
            il.Emit(OpCodes.Call, setCount);

            // var srcSpan = CollectionsMarshal.AsSpan(src); var dstSpan = CollectionsMarshal.AsSpan(dst);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, asSpan);
            il.Emit(OpCodes.Stloc, srcSpanLocal);
            il.Emit(OpCodes.Ldloc, dstLocal);
            il.Emit(OpCodes.Call, asSpan);
            il.Emit(OpCodes.Stloc, dstSpanLocal);

            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, idxLocal);
            il.Emit(OpCodes.Br, loopCond);

            il.MarkLabel(loopHead);
            EmitCopyMembers(
                il,
                t,
                g => { g.Emit(OpCodes.Ldloca, srcSpanLocal); g.Emit(OpCodes.Ldloc, idxLocal); g.Emit(OpCodes.Call, spanItem); },
                g => { g.Emit(OpCodes.Ldloca, dstSpanLocal); g.Emit(OpCodes.Ldloc, idxLocal); g.Emit(OpCodes.Call, spanItem); },
                guiStatePayload: false,
                inlineDepth: 1,
                copierArgIndex: 1);
            il.Emit(OpCodes.Ldloc, idxLocal);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, idxLocal);

            il.MarkLabel(loopCond);
            il.Emit(OpCodes.Ldloc, idxLocal);
            il.Emit(OpCodes.Ldloc, countLocal);
            il.Emit(OpCodes.Blt, loopHead);

            il.Emit(OpCodes.Ldloc, dstLocal);
            il.Emit(OpCodes.Ret);

            var del = dm.CreateDelegate(typeof(Func<List<T>, SerializedCopier, List<T>>));
            s_StructListCopiers.AddOrUpdate(t, del);
            return del;
        }

        object CopyCollectionFallback(object value, Type type, Shape shape, Type elementType, Shape elementShape)
        {
            if (value == null)
                return shape == Shape.Array ? Array.CreateInstance(elementType, 0) : SerializationRules.Create(type);
            var source = (IList)value;
            int count = source.Count;
            IList result = shape == Shape.Array
                ? Array.CreateInstance(elementType, count)
                : YamlReader.CreateListInstance(type, count);
            for (int i = 0; i < count; i++)
            {
                var item = source[i];
                var element = elementShape == Shape.ManagedReference
                    ? CopyManagedReference(item)
                    : CopyFallbackElement(item, elementType, elementShape);
                if (shape == Shape.Array) result[i] = element;
                else result.Add(element);
            }
            return result;
        }

        object CopyFallbackElement(object value, Type type, Shape shape)
        {
            if (value == null)
            {
                if (SerializationRules.IsComposite(shape) && !type.IsValueType) return SerializationRules.Create(type);
                if (shape == Shape.String) return "";
                return SerializationRules.EmptyBuiltin(shape);
            }
            return shape switch
            {
                Shape.UnityObject => RemapObject((Object)value),
                Shape.LazyReference => CopyLazyReference(value, type),
                Shape.AnimationCurve => CopyAnimationCurve((AnimationCurve)value),
                Shape.Gradient => CopyGradient((Gradient)value),
                Shape.RectOffset => CopyRectOffset((RectOffset)value),
                Shape.GuiStyleState => CopyCompositeClass(value, type, guiStatePayload: true),
                Shape.Composite => type.IsValueType
                    ? CopyCompositeStructBoxed(value, null, type)
                    : CopyCompositeClass(value, type, guiStatePayload: false),
                Shape.ManagedReference => CopyManagedReference(value),
                _ => value,
            };
        }
    }

    /// <summary>How curves and gradients are laid out in serialized text (YAML and JSON alike).</summary>
    internal static class BuiltinLayout
    {
        /// <summary>The number of key slots a gradient stores, and the scale of its key times.</summary>
        internal const int GradientSlots = 8;
        internal const float GradientTimeScale = 65535f;
        internal static readonly string[] GradientKeyNames = { "key0", "key1", "key2", "key3", "key4", "key5", "key6", "key7" };
        internal static readonly string[] GradientCTimeNames = { "ctime0", "ctime1", "ctime2", "ctime3", "ctime4", "ctime5", "ctime6", "ctime7" };
        internal static readonly string[] GradientATimeNames = { "atime0", "atime1", "atime2", "atime3", "atime4", "atime5", "atime6", "atime7" };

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
            var curve = AnimationCurve(keys, node.Int("m_PreInfinity", 2), node.Int("m_PostInfinity", 2));
            curve.m_RotationOrder = node.Int("m_RotationOrder", 4);
            return curve;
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

        internal static Gradient Gradient(YNode node) => Gradient(node.Int, node.Color);

        /// <summary>A gradient from its stored members (the same in YAML and JSON text):
        /// `key0`..`key7`, whose colours are the colour keys' and whose alphas the alpha keys',
        /// their times `ctime*` and `atime*` in 1/65535 (<see cref="BuiltinLayout.GradientTimeScale"/>),
        /// `m_Mode`, `m_ColorSpace` and the numbers of keys. Preserves all 8 fixed slots including
        /// unused tail entries beyond `m_NumColorKeys`/`m_NumAlphaKeys` (matches Unity 6000.0.71f1).</summary>
        internal static Gradient Gradient(Func<string, int, int> integer, Func<string, Color, Color> key)
        {
            // A gradient holds no more keys than it has slots, whatever the text says.
            int colorCount = Math.Clamp(integer("m_NumColorKeys", 2), 0, BuiltinLayout.GradientSlots);
            int alphaCount = Math.Clamp(integer("m_NumAlphaKeys", 2), 0, BuiltinLayout.GradientSlots);
            var g = new Gradient();
            for (int i = 0; i < BuiltinLayout.GradientSlots; i++)
            {
                Color defaultColor = i < 2 ? UnityEngine.Color.white : default;
                int defaultTime = i == 1 ? 65535 : 0;
                Color stored = key(BuiltinLayout.GradientKeyNames[i], defaultColor);
                ushort ctime = (ushort)Math.Clamp(integer(BuiltinLayout.GradientCTimeNames[i], defaultTime), 0, 65535);
                ushort atime = (ushort)Math.Clamp(integer(BuiltinLayout.GradientATimeNames[i], defaultTime), 0, 65535);
                g.SetRawSlot(i, stored, ctime, atime);
            }
            g.SetRawCountsAndMetadata(
                colorCount,
                alphaCount,
                (GradientMode)integer("m_Mode", 0),
                (ColorSpace)integer("m_ColorSpace", (int)ColorSpace.Uninitialized));
            return g;
        }

        internal static IList HexArray(string hex, Type elementType, bool typedArray = true)
        {
            var stored = elementType.IsEnum ? Enum.GetUnderlyingType(elementType) : elementType;
            var code = Type.GetTypeCode(stored);
            int size = code switch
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
            return HexArrayFromBytes(bytes, elementType, stored, code, size, typedArray);
        }

        internal static Array HexArray(byte[] rawBytes, Type elementType, bool typedArray = true)
        {
            var stored = elementType.IsEnum ? Enum.GetUnderlyingType(elementType) : elementType;
            var code = Type.GetTypeCode(stored);
            int size = code switch
            {
                TypeCode.Boolean or TypeCode.Byte or TypeCode.SByte => 1,
                TypeCode.Char or TypeCode.Int16 or TypeCode.UInt16 => 2,
                TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Single => 4,
                TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Double => 8,
                _ => System.Runtime.InteropServices.Marshal.SizeOf(stored),
            };
            return HexArrayFromBytes(rawBytes ?? Array.Empty<byte>(), elementType, stored, code, size, typedArray);
        }

        static Array HexArrayFromBytes(byte[] bytes, Type elementType, Type stored, TypeCode code, int size, bool typedArray)
        {
            int count = size > 0 ? bytes.Length / size : 0;
            int byteCount = count * size;
            if (!typedArray)
            {
                var boxed = new object[count];
                for (int i = 0; i < count; i++)
                {
                    var span = bytes.AsSpan(i * size, size);
                    object raw = code switch
                    {
                        TypeCode.Boolean => span[0] != 0,
                        TypeCode.Byte => span[0],
                        TypeCode.SByte => unchecked((sbyte)span[0]),
                        TypeCode.Char => (char)System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(span),
                        TypeCode.Int16 => System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(span),
                        TypeCode.UInt16 => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(span),
                        TypeCode.Int32 => System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(span),
                        TypeCode.UInt32 => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(span),
                        TypeCode.Single => System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(span),
                        TypeCode.Int64 => System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(span),
                        TypeCode.UInt64 => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(span),
                        TypeCode.Double => System.Buffers.Binary.BinaryPrimitives.ReadDoubleLittleEndian(span),
                        _ => throw new NotSupportedException($"Unsupported hex array element type {elementType}"),
                    };
                    boxed[i] = elementType.IsEnum ? Enum.ToObject(elementType, raw) : raw;
                }
                return boxed;
            }
            var array = Array.CreateInstance(elementType, count);
            if (stored == typeof(bool))
            {
                for (int i = 0; i < count; i++) array.SetValue(bytes[i] != 0, i);
            }
            else if (elementType.IsEnum)
            {
                var raw = Array.CreateInstance(stored, count);
                Buffer.BlockCopy(bytes, 0, raw, 0, byteCount);
                for (int i = 0; i < count; i++) array.SetValue(Enum.ToObject(elementType, raw.GetValue(i)), i);
            }
            else
            {
                Buffer.BlockCopy(bytes, 0, array, 0, byteCount);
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
            var baseArray = HexArray(baseHex, elementType, typedArray: false);
            var list = new List<object>(baseArray.Count);
            for (int i = 0; i < baseArray.Count; i++) list.Add(baseArray[i]);
            object defaultValue = elementType.IsValueType
                ? (elementType.IsEnum ? Enum.ToObject(elementType, 0) : Activator.CreateInstance(elementType))
                : null;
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

    internal struct MissingPathSegment
    {
        internal string Name;
        internal int Index;
    }

    /// <summary>Remembers unresolved external asset <see cref="ObjectRef"/>s read onto
    /// <see cref="UnityEngine.Object"/> fields (including nested serializable classes, structs,
    /// and collections) so saving an unmodified scene or asset preserves the original
    /// missing-asset GUID/fileID reference (matching Unity) instead of overwriting it with
    /// <c>{fileID: 0}</c>. Uses <see cref="System.Runtime.CompilerServices.ConditionalWeakTable{TKey, TValue}"/>
    /// so entries never retain domain objects or collectible load contexts.</summary>
    internal static class MissingReferences
    {
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Object, Dictionary<string, ObjectRef>> s_Unresolved =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Object, Dictionary<string, ObjectRef>>();

        internal static string FormatPath(List<MissingPathSegment> prefix, int startIndex, string leafName)
        {
            if (prefix == null || startIndex >= prefix.Count) return leafName ?? "";
            var sb = new System.Text.StringBuilder(32);
            for (int i = startIndex; i < prefix.Count; i++)
            {
                var seg = prefix[i];
                if (seg.Index >= 0)
                {
                    if (sb.Length > 0) sb.Append('.');
                    sb.Append("Array.data[").Append(seg.Index).Append(']');
                }
                else if (!string.IsNullOrEmpty(seg.Name))
                {
                    if (sb.Length > 0) sb.Append('.');
                    sb.Append(seg.Name);
                }
            }
            if (!string.IsNullOrEmpty(leafName))
            {
                if (sb.Length > 0) sb.Append('.');
                sb.Append(leafName);
            }
            return sb.ToString();
        }
        static volatile bool s_AnyRecorded;

        internal static void Record(Object owner, string fieldName, ObjectRef reference)
        {
            if (owner is null || string.IsNullOrEmpty(fieldName) || reference.IsNull || string.IsNullOrEmpty(reference.Guid))
                return;
            var map = s_Unresolved.GetOrCreateValue(owner);
            lock (map) map[fieldName] = reference;
            s_AnyRecorded = true;
        }

        internal static bool TryGet(Object owner, string fieldName, out ObjectRef reference)
        {
            if (s_AnyRecorded && !(owner is null) && !string.IsNullOrEmpty(fieldName) && s_Unresolved.TryGetValue(owner, out var map))
            {
                lock (map) return map.TryGetValue(fieldName, out reference);
            }
            reference = default;
            return false;
        }

        internal static bool HasAny(Object owner)
        {
            if (!s_AnyRecorded || owner is null || !s_Unresolved.TryGetValue(owner, out var map)) return false;
            lock (map) return map.Count > 0;
        }

        internal static bool Has(Object owner, string fieldName) => TryGet(owner, fieldName, out _);

        internal static void Clear(Object owner, string fieldName)
        {
            if (!s_AnyRecorded || owner is null || string.IsNullOrEmpty(fieldName) || !s_Unresolved.TryGetValue(owner, out var map))
                return;
            lock (map) map.Remove(fieldName);
        }

        internal static void RecordOrClear(Object owner, string fieldName, ObjectRef reference, Object resolved)
        {
            if (resolved == null && !reference.IsNull && !string.IsNullOrEmpty(reference.Guid))
                Record(owner, fieldName, reference);
            else if (HasAny(owner))
                Clear(owner, fieldName);
        }

        internal static void ClearPrefix(Object owner, string prefix)
        {
            if (!s_AnyRecorded || owner is null || string.IsNullOrEmpty(prefix) || !s_Unresolved.TryGetValue(owner, out var map))
                return;
            lock (map)
            {
                if (map.Count == 0) return;
                List<string> remove = null;
                foreach (var key in map.Keys)
                    if (key.StartsWith(prefix, StringComparison.Ordinal))
                        (remove ??= new List<string>()).Add(key);
                if (remove != null)
                    for (int i = 0; i < remove.Count; i++)
                        map.Remove(remove[i]);
            }
        }

        internal static void CopyAll(Object source, Object dest)
        {
            if (!s_AnyRecorded || source is null || dest is null || ReferenceEquals(source, dest))
                return;
            KeyValuePair<string, ObjectRef>[] snapshot = null;
            if (s_Unresolved.TryGetValue(source, out var srcMap))
            {
                lock (srcMap)
                {
                    if (srcMap.Count > 0)
                    {
                        snapshot = new KeyValuePair<string, ObjectRef>[srcMap.Count];
                        int idx = 0;
                        foreach (var kv in srcMap) snapshot[idx++] = kv;
                    }
                }
            }
            if (snapshot == null)
            {
                if (s_Unresolved.TryGetValue(dest, out var existing))
                    lock (existing) existing.Clear();
                return;
            }
            var dstMap = s_Unresolved.GetOrCreateValue(dest);
            lock (dstMap)
            {
                dstMap.Clear();
                for (int i = 0; i < snapshot.Length; i++)
                    dstMap[snapshot[i].Key] = snapshot[i].Value;
            }
            s_AnyRecorded = true;
        }
    }
}
