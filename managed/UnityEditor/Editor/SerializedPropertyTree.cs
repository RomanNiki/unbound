using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    internal enum SerializedNodeKind
    {
        /// <summary>The iterator's start: the object itself ("Base", depth -1).</summary>
        Root,
        /// <summary>A value held whole: numbers, strings, references, math structs, curves.</summary>
        Leaf,
        /// <summary>A part of a leaf's value (`position.x`, `bounds.m_Center`), read and written
        /// through the leaf.</summary>
        Component,
        /// <summary>A [Serializable] class or struct, field by field.</summary>
        Composite,
        /// <summary>A [SerializeReference] field: the referenced object's fields.</summary>
        ManagedReference,
        /// <summary>An array or List field; its single child is the `Array` node.</summary>
        Array,
        /// <summary>`list.Array`: `size` then the elements `data[i]`.</summary>
        ArrayContainer,
        /// <summary>`list.Array.size`.</summary>
        ArraySize,
    }

    /// <summary>Reads and writes one serialized member on its container (an object, a boxed struct).</summary>
    internal interface ISerializedAccessor
    {
        object Get(object container);
        void Set(object container, object value);
    }

    internal sealed class FieldAccessor : ISerializedAccessor
    {
        readonly FieldInfo m_Field;
        internal FieldAccessor(FieldInfo field) { m_Field = field; }
        internal FieldInfo Field => m_Field;
        public object Get(object container) => m_Field.GetValue(container);
        public void Set(object container, object value) => m_Field.SetValue(container, value);
    }

    internal sealed class DelegateAccessor : ISerializedAccessor
    {
        readonly Func<Object, object> m_Get;
        readonly Action<Object, object> m_Set;
        internal DelegateAccessor(Func<Object, object> get, Action<Object, object> set) { m_Get = get; m_Set = set; }
        public object Get(object container) => m_Get((Object)container);
        public void Set(object container, object value) => m_Set?.Invoke((Object)container, value);
    }

    /// <summary>A part of a math struct (`x` of a Vector3): reads it from the whole value and
    /// returns the whole value with the part replaced.</summary>
    internal sealed class ComponentDef
    {
        internal string Name;
        internal Type Type;
        internal Shape Shape;
        internal Func<object, object> Get;
        internal Func<object, object, object> With;
        /// <summary>Whether the part is a hidden property (iterated, never shown).</summary>
        internal bool Hidden;
        /// <summary>The part's type name when it is not the one its shape gives.</summary>
        internal string TypeName;

        static ComponentDef C<TWhole, TPart>(string name, Shape shape, Func<TWhole, TPart> get, Func<TWhole, TPart, TWhole> with) =>
            new ComponentDef
            {
                Name = name, Type = typeof(TPart), Shape = shape,
                Get = w => get((TWhole)w),
                With = (w, p) => with((TWhole)w, (TPart)p),
            };

        static readonly Dictionary<Shape, ComponentDef[]> s_Defs = Build();

        internal static ComponentDef[] For(Shape shape) => s_Defs.TryGetValue(shape, out var defs) ? defs : System.Array.Empty<ComponentDef>();

        static Dictionary<Shape, ComponentDef[]> Build()
        {
            var matrix = new List<ComponentDef>();
            for (int r = 0; r < 4; r++)
                for (int c = 0; c < 4; c++)
                {
                    int row = r, column = c;
                    matrix.Add(C<Matrix4x4, float>($"e{r}{c}", Shape.Float, m => m[row, column], (m, v) => { m[row, column] = v; return m; }));
                }
            var harmonics = new ComponentDef[UnityEngine.Rendering.SphericalHarmonicsL2.CoefficientCount];
            for (int i = 0; i < harmonics.Length; i++)
            {
                int index = i;
                harmonics[i] = C<UnityEngine.Rendering.SphericalHarmonicsL2, float>(UnityEngine.Rendering.SphericalHarmonicsL2.SerializedNames[i], Shape.Float,
                    sh => sh.Coefficient(index), (sh, v) => { sh.SetCoefficient(index, v); return sh; });
            }
            var layerBits = C<LayerMask, uint>("m_Bits", Shape.UInt, v => (uint)v.value, (v, p) => (LayerMask)(int)p);
            layerBits.Hidden = true;
            var renderingLayerBits = C<RenderingLayerMask, uint>("m_Bits", Shape.UInt, v => v.value, (v, p) => { v.value = p; return v; });
            renderingLayerBits.Hidden = true;
            renderingLayerBits.TypeName = "uint";
            var hashBytes = new ComponentDef[16];
            for (int i = 0; i < 16; i++)
            {
                int idx = i;
                hashBytes[i] = C<Hash128, byte>($"bytes[{i}]", Shape.Byte,
                    v => idx < 8 ? (byte)(v.u64_0 >> (8 * idx)) : (byte)(v.u64_1 >> (8 * (idx - 8))),
                    (v, p) =>
                    {
                        if (idx < 8)
                        {
                            int shift = 8 * idx;
                            v.u64_0 = (v.u64_0 & ~(0xffUL << shift)) | ((ulong)p << shift);
                        }
                        else
                        {
                            int shift = 8 * (idx - 8);
                            v.u64_1 = (v.u64_1 & ~(0xffUL << shift)) | ((ulong)p << shift);
                        }
                        return v;
                    });
            }
            return new Dictionary<Shape, ComponentDef[]>
            {
                [Shape.Vector2] = new[]
                {
                    C<Vector2, float>("x", Shape.Float, v => v.x, (v, p) => { v.x = p; return v; }),
                    C<Vector2, float>("y", Shape.Float, v => v.y, (v, p) => { v.y = p; return v; }),
                },
                [Shape.Vector3] = new[]
                {
                    C<Vector3, float>("x", Shape.Float, v => v.x, (v, p) => { v.x = p; return v; }),
                    C<Vector3, float>("y", Shape.Float, v => v.y, (v, p) => { v.y = p; return v; }),
                    C<Vector3, float>("z", Shape.Float, v => v.z, (v, p) => { v.z = p; return v; }),
                },
                [Shape.Vector4] = new[]
                {
                    C<Vector4, float>("x", Shape.Float, v => v.x, (v, p) => { v.x = p; return v; }),
                    C<Vector4, float>("y", Shape.Float, v => v.y, (v, p) => { v.y = p; return v; }),
                    C<Vector4, float>("z", Shape.Float, v => v.z, (v, p) => { v.z = p; return v; }),
                    C<Vector4, float>("w", Shape.Float, v => v.w, (v, p) => { v.w = p; return v; }),
                },
                [Shape.Quaternion] = new[]
                {
                    C<Quaternion, float>("x", Shape.Float, v => v.x, (v, p) => { v.x = p; return v; }),
                    C<Quaternion, float>("y", Shape.Float, v => v.y, (v, p) => { v.y = p; return v; }),
                    C<Quaternion, float>("z", Shape.Float, v => v.z, (v, p) => { v.z = p; return v; }),
                    C<Quaternion, float>("w", Shape.Float, v => v.w, (v, p) => { v.w = p; return v; }),
                },
                [Shape.Color] = new[]
                {
                    C<Color, float>("r", Shape.Float, v => v.r, (v, p) => { v.r = p; return v; }),
                    C<Color, float>("g", Shape.Float, v => v.g, (v, p) => { v.g = p; return v; }),
                    C<Color, float>("b", Shape.Float, v => v.b, (v, p) => { v.b = p; return v; }),
                    C<Color, float>("a", Shape.Float, v => v.a, (v, p) => { v.a = p; return v; }),
                },
                [Shape.Color32] = new[]
                {
                    C<Color32, uint>("rgba", Shape.UInt, v => (uint)(v.r | (v.g << 8) | (v.b << 16) | (v.a << 24)),
                        (v, p) => new Color32((byte)(p & 0xff), (byte)((p >> 8) & 0xff), (byte)((p >> 16) & 0xff), (byte)(p >> 24))),
                },
                [Shape.Rect] = new[]
                {
                    C<Rect, float>("x", Shape.Float, v => v.x, (v, p) => { v.x = p; return v; }),
                    C<Rect, float>("y", Shape.Float, v => v.y, (v, p) => { v.y = p; return v; }),
                    C<Rect, float>("width", Shape.Float, v => v.width, (v, p) => { v.width = p; return v; }),
                    C<Rect, float>("height", Shape.Float, v => v.height, (v, p) => { v.height = p; return v; }),
                },
                [Shape.Vector2Int] = new[]
                {
                    C<Vector2Int, int>("x", Shape.Int, v => v.x, (v, p) => { v.x = p; return v; }),
                    C<Vector2Int, int>("y", Shape.Int, v => v.y, (v, p) => { v.y = p; return v; }),
                },
                [Shape.Vector3Int] = new[]
                {
                    C<Vector3Int, int>("x", Shape.Int, v => v.x, (v, p) => { v.x = p; return v; }),
                    C<Vector3Int, int>("y", Shape.Int, v => v.y, (v, p) => { v.y = p; return v; }),
                    C<Vector3Int, int>("z", Shape.Int, v => v.z, (v, p) => { v.z = p; return v; }),
                },
                [Shape.RectInt] = new[]
                {
                    C<RectInt, int>("x", Shape.Int, v => v.x, (v, p) => { v.x = p; return v; }),
                    C<RectInt, int>("y", Shape.Int, v => v.y, (v, p) => { v.y = p; return v; }),
                    C<RectInt, int>("width", Shape.Int, v => v.width, (v, p) => { v.width = p; return v; }),
                    C<RectInt, int>("height", Shape.Int, v => v.height, (v, p) => { v.height = p; return v; }),
                },
                [Shape.Bounds] = new[]
                {
                    C<Bounds, Vector3>("m_Center", Shape.Vector3, v => v.center, (v, p) => { v.center = p; return v; }),
                    C<Bounds, Vector3>("m_Extent", Shape.Vector3, v => v.extents, (v, p) => { v.extents = p; return v; }),
                },
                [Shape.BoundsInt] = new[]
                {
                    C<BoundsInt, Vector3Int>("m_Position", Shape.Vector3Int, v => v.position, (v, p) => { v.position = p; return v; }),
                    C<BoundsInt, Vector3Int>("m_Size", Shape.Vector3Int, v => v.size, (v, p) => { v.size = p; return v; }),
                },
                [Shape.LayerMask] = new[] { layerBits },
                [Shape.RectOffset] = new[]
                {
                    C<RectOffset, int>("m_Left", Shape.Int, v => v.left, (v, p) => new RectOffset(p, v.right, v.top, v.bottom)),
                    C<RectOffset, int>("m_Right", Shape.Int, v => v.right, (v, p) => new RectOffset(v.left, p, v.top, v.bottom)),
                    C<RectOffset, int>("m_Top", Shape.Int, v => v.top, (v, p) => new RectOffset(v.left, v.right, p, v.bottom)),
                    C<RectOffset, int>("m_Bottom", Shape.Int, v => v.bottom, (v, p) => new RectOffset(v.left, v.right, v.top, p)),
                },
                [Shape.Matrix4x4] = matrix.ToArray(),
                // Measured: tests/projects/builtinserial (the mask's bits are hidden, the coefficients visible).
                [Shape.RenderingLayerMask] = new[] { renderingLayerBits },
                [Shape.Hash128] = hashBytes,
                [Shape.SphericalHarmonicsL2] = harmonics,
            };
        }
    }

    /// <summary>One property of a SerializedObject's buffered copy of an object's serialized data.</summary>
    internal sealed class SerializedNode
    {
        internal SerializedNodeKind Kind;
        internal SerializedNode Parent;
        List<SerializedNode> m_Children = new List<SerializedNode>();
        internal bool PendingStringChars;
        internal bool PendingTypeTreeChildren;
        internal SerializedNode[] LazyTypeTreeSlots;
        internal List<SerializedNode> RawChildren => m_Children;
        internal List<SerializedNode> Children
        {
            get
            {
                if (PendingTypeTreeChildren)
                {
                    PendingTypeTreeChildren = false;
                    TypeTreeSerialized.PopulateLazyRoot(this);
                }
                if (PendingStringChars)
                {
                    PendingStringChars = false;
                    SerializedTree.PopulateStringChars(this, TypeTree);
                }
                return m_Children;
            }
            set
            {
                m_Children = value;
                PendingStringChars = false;
                PendingTypeTreeChildren = false;
                LazyTypeTreeSlots = null;
            }
        }
        internal void DeferStringChars()
        {
            m_Children.Clear();
            PendingStringChars = true;
        }
        internal int SiblingIndex;
        internal string Name;
        internal string Path;
        internal string TypeName;
        internal string Tooltip;
        string m_DisplayName;
        int m_Index = -1;
        internal int Depth;
        /// <summary>The index of an array element; -1 otherwise.</summary>
        internal int Index
        {
            get => m_Index;
            set
            {
                if (m_Index == value) return;
                m_Index = value;
                m_DisplayName = null;
            }
        }

        internal string DisplayName
        {
            get
            {
                if (Kind == SerializedNodeKind.Root) return Name;
                if (IsElement && (PropertyType == SerializedPropertyType.Generic
                    || (Compat.SerializedPropertyArrayMeasured && PropertyType == SerializedPropertyType.ManagedReference))
                    && Children.Count > 0 && Children[0].Shape == Shape.String
                    && Children[0].Value is string firstStr && firstStr.Length > 0)
                    return firstStr;
                return m_DisplayName ??= IsElement
                    ? "Element " + Index.ToString(CultureInfo.InvariantCulture)
                    : ObjectNames.NicifyVariableName(Name);
            }
        }

        internal Type ClrType;
        internal Shape Shape;
        internal Type ElementType;
        internal Shape ElementShape;
        internal string ElementTypeName;
        internal SerializedPropertyType PropertyType;
        internal bool Hidden;
        internal bool ReadOnly;
        internal bool FixedSize;
        internal bool FixedOrder;
        /// <summary>Changed since the last Update/Apply (this node or a descendant).</summary>
        internal bool Dirty;
        /// <summary>Replaced as a whole (array resized, value assigned): written back entirely.</summary>
        internal bool Replaced;
        /// <summary>An array an element edit replaced: the property the Editor names the edit by (its
        /// container for an insert or a delete, its size for a delete of the last element, the array
        /// for a move: tests/projects/serializedundo structural.*); null otherwise.</summary>
        internal string EditPath;
        /// <summary>Leaf: the buffered value. Composite class: the instance it was read from.
        /// ManagedReference: the referenced object.</summary>
        internal object Value;
        internal ISerializedAccessor Accessor;
        internal ComponentDef Component;
        /// <summary>A type tree root's object (<see cref="ITypeTreeTarget"/>).</summary>
        internal ITypeTreeTarget TreeTarget;
        /// <summary>A settings object's node: built from its class's type tree and its YAML
        /// (<see cref="TypeTreeSerialized"/>).</summary>
        internal bool TypeTree;
        internal TypeTreeNode Schema;
        /// <summary>A type tree node's YAML as read.</summary>
        internal object Extra;

        internal bool IsElement => Index >= 0;

        internal SerializedNode ArrayContainer => Kind == SerializedNodeKind.Array ? Children[0] : null;

        internal int ArrayCount => Kind == SerializedNodeKind.Array ? Children[0].Children.Count - 1 : 0;

        internal SerializedNode Element(int index) => Children[0].Children[index + 1];

        internal SerializedNode ShallowCopy() => (SerializedNode)MemberwiseClone();
    }

    /// <summary>
    /// Builds a SerializedObject's property tree from an object with Unity's serialization rules,
    /// navigates it as Unity's property iterator does, and writes buffered changes back.
    /// </summary>
    internal static class SerializedTree
    {
        const int MaxNesting = 10;

        sealed class BuildContext
        {
            internal bool Callbacks;
            /// <summary>New array elements: every value is its type's default (no constructors).</summary>
            internal bool Zero;
            internal readonly List<object> ReferencePath = new List<object>();
        }

        [Serializable]
        struct LightShadowSettings
        {
            public LightShadows m_Type;
        }

        internal sealed class NativeField
        {
            internal string Name;
            internal Type Type;
            internal Shape Shape;
            internal string TypeName;
            internal bool Hidden;
            internal bool ReadOnly;
            internal Type ElementType;
            internal Shape ElementShape;
            internal string ElementTypeName;
            internal bool FixedSize;
            internal bool FixedOrder;
            internal Func<Object, object> Get;
            internal Action<Object, object> Set;
        }

        // ---------------------------------------------------------------- building

        /// <summary>The script field a node was read from, if any.</summary>
        internal static FieldInfo FieldOf(SerializedNode node) => (node?.Accessor as FieldAccessor)?.Field;

        /// <summary>The script field that declares a node, as
        /// ScriptAttributeUtility.GetFieldInfoFromProperty finds it: an array or list element is
        /// declared by its collection's field, so that field's attributes apply to every element.</summary>
        internal static FieldInfo DeclaringFieldOf(SerializedNode node)
        {
            // An array's size has no field of its own.
            if (node == null || node.Kind == SerializedNodeKind.ArraySize) return null;
            if (node.Parent?.Kind == SerializedNodeKind.ArrayContainer) node = node.Parent.Parent;
            return FieldOf(node);
        }

        internal static bool IsScript(Object target) => target is MonoBehaviour || target is ScriptableObject;

        /// <summary>Whether the object's class declares serialized fields of its own: a script, or
        /// a scripted importer, whose settings are its fields (matches the Unity 6000.0.71f1
        /// Editor, tests/projects/importereditor settings.*).</summary>
        internal static bool HasScriptFields(Object target) => IsScript(target) || target is UnityEditor.AssetImporters.ScriptedImporter;

        internal static SerializedNode BuildRoot(Object target, bool callbacks)
        {
            var root = new SerializedNode
            {
                Kind = SerializedNodeKind.Root,
                Name = "Base",
                Path = "",
                Depth = -1,
                ClrType = target.GetType(),
                TypeName = IsScript(target) ? "MonoBehaviour" : target.GetType().Name,
                PropertyType = SerializedPropertyType.Generic,
            };
            var ctx = new BuildContext { Callbacks = callbacks };
            if (callbacks && target is ISerializationCallbackReceiver receiver)
            {
                try { receiver.OnBeforeSerialize(); }
                catch (Exception e) { Debug.LogException(e); }
            }
            foreach (var native in NativeFields(target))
            {
                object value;
                try { value = native.Get(target); }
                catch (Exception) { value = null; }
                var node = Make(root, native.Name, -1, native.Type, native.Shape, native.ElementType, native.ElementShape, value, ctx, 0);
                node.TypeName = native.TypeName;
                node.ElementTypeName = native.ElementTypeName;
                node.Hidden = native.Hidden;
                node.ReadOnly = native.ReadOnly;
                node.FixedSize = native.FixedSize;
                node.FixedOrder = native.FixedOrder;
                SetNativeReferenceTypeNames(node);
                if (Compat.SerializedPropertyArrayMeasured && node.Hidden) PropagateHidden(node);
                node.TypeName = native.TypeName;
                node.Accessor = new DelegateAccessor(native.Get, native.Set);
                AddChild(root, node);
            }
            if (HasScriptFields(target))
            {
                foreach (var member in SerializationRules.Members(target.GetType()))
                {
                    object value;
                    try { value = member.Field.GetValue(target); }
                    catch (Exception) { value = null; }
                    AddChild(root, MakeMember(root, member, value, ctx, 0));
                }
            }
            return root;
        }

        // Native references omit the script-field type prefix, including array elements.
        static void SetNativeReferenceTypeNames(SerializedNode node)
        {
            if (node.Shape == Shape.UnityObject) node.TypeName = "PPtr<" + node.ClrType.Name + ">";
            if (node.PendingStringChars) return;
            foreach (var child in node.Children) SetNativeReferenceTypeNames(child);
            if (Compat.SerializedPropertyArrayMeasured && node.Kind == SerializedNodeKind.Array && node.ElementShape == Shape.UnityObject)
            {
                node.ElementTypeName ??= "PPtr<" + node.ElementType.Name + ">";
                var container = node.ArrayContainer;
                if (container != null)
                    for (int i = 1; i < container.Children.Count; i++)
                        container.Children[i].TypeName = node.ElementTypeName;
            }
        }

        internal static void PropagateHidden(SerializedNode node)
        {
            node.Hidden = true;
            if (node.PendingStringChars) return;
            for (int i = 0; i < node.Children.Count; i++)
                PropagateHidden(node.Children[i]);
        }

        [Serializable]
        internal struct ComponentPair
        {
            public Component component;
        }

        static object ComponentPairs(Object obj)
        {
            var owner = (GameObject)obj;
            var pairs = new List<ComponentPair>(owner.m_Components.Count);
            foreach (var component in owner.m_Components) pairs.Add(new ComponentPair { component = component });
            return pairs;
        }

        static void SetComponentPairs(Object obj, object value)
        {
            var owner = (GameObject)obj;
            var pairs = (List<ComponentPair>)value;
            if (pairs.Count != owner.m_Components.Count || pairs.Count == 0 || pairs[0].component != owner.transform)
                throw new NotSupportedException("Serialized component slots require the existing size and first Transform.");
            foreach (var pair in pairs)
                if (pair.component == null || pair.component.gameObject != owner)
                    throw new NotSupportedException("Serialized component slots currently support live components of the same GameObject.");
            owner.m_Components.Clear();
            foreach (var pair in pairs) owner.m_Components.Add(pair.component);
        }

        static void SetChildrenOrder(Object obj, object value)
        {
            var transform = (Transform)obj;
            var children = (List<Transform>)value;
            var remaining = new HashSet<Transform>(transform.m_Children);
            if (children.Count != transform.m_Children.Count)
                throw new NotSupportedException("Serialized child edits currently support reordering existing children. Use Transform.SetParent to change ownership.");
            foreach (var child in children)
                if (child == null || !remaining.Remove(child))
                    throw new NotSupportedException("Serialized child edits require each existing child exactly once. Use Transform.SetParent to change ownership.");
            transform.m_Children.Clear();
            transform.m_Children.AddRange(children);
        }

        static SerializedNode MakeMember(SerializedNode parent, SerializedMember member, object value, BuildContext ctx, int nesting)
        {
            var node = Make(parent, member.Name, -1, member.Field.FieldType, member.Shape, member.ElementType, member.ElementShape, value, ctx, nesting);
            node.Accessor = new FieldAccessor(member.Field);
            node.Hidden = member.Field.IsDefined(typeof(HideInInspector), false);
            if (Compat.SerializedPropertyArrayMeasured && node.Hidden) PropagateHidden(node);
            node.Tooltip = member.Field.GetCustomAttribute<TooltipAttribute>(false)?.tooltip;
            return node;
        }

        static SerializedNode Make(SerializedNode parent, string name, int index, Type type, Shape shape, Type elementType, Shape elementShape,
                                   object value, BuildContext ctx, int nesting)
        {
            var node = new SerializedNode
            {
                Parent = parent,
                Name = name,
                Index = index,
                Depth = parent.Depth + 1,
                ClrType = type,
                Shape = shape,
                ElementType = elementType,
                ElementShape = elementShape,
            };
            node.Path = ChildPath(parent, node);
            switch (shape)
            {
                case Shape.GuiStyleState:
                case Shape.Composite:
                {
                    node.Kind = SerializedNodeKind.Composite;
                    node.PropertyType = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ExposedReference<>)
                        ? SerializedPropertyType.ExposedReference
                        : SerializedPropertyType.Generic;
                    node.TypeName = type.Name;
                    object source = value;
                    if (source == null)
                        source = type.IsValueType ? Activator.CreateInstance(type)
                            : ctx.Zero ? RuntimeHelpers.GetUninitializedObject(type) : SerializationRules.Create(type);
                    else if (ctx.Callbacks && source is ISerializationCallbackReceiver receiver)
                    {
                        try { receiver.OnBeforeSerialize(); }
                        catch (Exception e) { Debug.LogException(e); }
                    }
                    node.Value = type.IsValueType ? null : value;
                    if (nesting < MaxNesting)
                        foreach (var member in SerializationRules.Members(type, shape == Shape.GuiStyleState))
                            AddChild(node, MakeMember(node, member, member.Field.GetValue(source), ctx, nesting + 1));
                    break;
                }
                case Shape.Array:
                case Shape.List:
                {
                    bool measured = Compat.SerializedPropertyArrayMeasured;
                    node.Kind = SerializedNodeKind.Array;
                    node.PropertyType = SerializedPropertyType.Generic;
                    node.TypeName = measured && (elementShape == Shape.Composite || elementShape == Shape.ManagedReference)
                        ? elementType.Name
                        : "vector";
                    var container = new SerializedNode
                    {
                        Kind = SerializedNodeKind.ArrayContainer, Parent = node, Name = "Array",
                        Depth = measured ? node.Depth : node.Depth + 1,
                        ClrType = type, Shape = shape, TypeName = "Array", PropertyType = SerializedPropertyType.Generic,
                        Hidden = !measured,
                    };
                    container.Path = ChildPath(node, container);
                    AddChild(node, container);
                    var size = new SerializedNode
                    {
                        Kind = SerializedNodeKind.ArraySize, Parent = container, Name = "size", Depth = container.Depth + 1,
                        ClrType = typeof(int), Shape = Shape.Int,
                        TypeName = measured ? "ArraySize" : "int",
                        PropertyType = SerializedPropertyType.ArraySize,
                    };
                    size.Path = ChildPath(container, size);
                    AddChild(container, size);
                    if (value is IList items && nesting < MaxNesting)
                        for (int i = 0; i < items.Count; i++)
                            AddChild(container, Make(container, "data", i, elementType, elementShape, null, Shape.Unsupported, items[i], ctx, nesting + 1));
                    break;
                }
                case Shape.ManagedReference:
                {
                    node.Kind = SerializedNodeKind.ManagedReference;
                    node.PropertyType = SerializedPropertyType.ManagedReference;
                    node.Value = value;
                    node.TypeName = Compat.SerializedPropertyArrayMeasured && value == null
                        ? "managedReference<>"
                        : "managedReference<" + (value?.GetType() ?? type).Name + ">";
                    if (value != null && !ContainsReference(ctx.ReferencePath, value) && nesting < MaxNesting)
                    {
                        ctx.ReferencePath.Add(value);
                        if (ctx.Callbacks && value is ISerializationCallbackReceiver receiver)
                        {
                            try { receiver.OnBeforeSerialize(); }
                            catch (Exception e) { Debug.LogException(e); }
                        }
                        foreach (var member in SerializationRules.Members(value.GetType()))
                            AddChild(node, MakeMember(node, member, member.Field.GetValue(value), ctx, nesting + 1));
                        ctx.ReferencePath.RemoveAt(ctx.ReferencePath.Count - 1);
                    }
                    break;
                }
                default:
                    node.Kind = SerializedNodeKind.Leaf;
                    node.Value = NormalizeLeaf(value, type, shape);
                    node.PropertyType = PropertyTypeOf(shape);
                    node.TypeName = TypeNameOf(type, shape);
                    AddComponents(node);
                    if (Compat.SerializedPropertyArrayMeasured)
                    {
                        if (shape == Shape.String) node.DeferStringChars();
                        else if (shape == Shape.UnityObject) AddObjectReferenceParts(node);
                    }
                    break;
            }
            return node;
        }

        static readonly ComponentDef s_PPtrFileId = new ComponentDef
        {
            Name = "m_FileID", Type = typeof(int), Shape = Shape.Int, Hidden = true, TypeName = "int",
            Get = whole => whole is Object o && !(o.m_InstanceID == 0 && o.m_Destroyed) ? o.GetInstanceID() : 0,
            With = (whole, _) => whole,
        };

        static readonly ComponentDef s_PPtrPathId = new ComponentDef
        {
            Name = "m_PathID", Type = typeof(long), Shape = Shape.Long, Hidden = true, TypeName = "long",
            Get = _ => 0L,
            With = (whole, _) => whole,
        };

        /// <summary>Populates a string node's hidden UTF-8 char array children (`Array`, `Array.size`,
        /// `Array.data[i]`), matching Unity 6000.0.71f1 (tests/projects/serializedarray).</summary>
        internal static void PopulateStringChars(SerializedNode node, bool typeTree = false)
        {
            node.PendingStringChars = false;
            node.Children.Clear();
            var text = node.Value as string ?? "";
            var container = new SerializedNode
            {
                Parent = node, Kind = SerializedNodeKind.ArrayContainer, Name = "Array", TypeName = "Array", Depth = node.Depth,
                PropertyType = SerializedPropertyType.Generic, Hidden = true, TypeTree = typeTree, Path = node.Path + ".Array",
            };
            AddChild(node, container);
            bool hideElements = !typeTree || Compat.SerializedPropertyArrayMeasured || node.Hidden;
            var size = new SerializedNode
            {
                Parent = container, Kind = SerializedNodeKind.ArraySize, Name = "size", TypeName = "ArraySize", Depth = node.Depth + 1,
                PropertyType = SerializedPropertyType.ArraySize, Shape = Shape.Int, ClrType = typeof(int), TypeTree = typeTree, ReadOnly = true,
                Hidden = hideElements, Path = container.Path + ".size",
            };
            AddChild(container, size);
            if (text.Length == 0) return;
            var bytes = Encoding.UTF8.GetBytes(text);
            for (int i = 0; i < bytes.Length; i++)
            {
                AddChild(container, new SerializedNode
                {
                    Parent = container, Kind = SerializedNodeKind.Leaf, Name = "data", Index = i, TypeName = "char", Depth = node.Depth + 1,
                    PropertyType = SerializedPropertyType.Integer, Shape = Shape.SByte, ClrType = typeof(sbyte), Value = unchecked((sbyte)bytes[i]),
                    TypeTree = typeTree, ReadOnly = true, Hidden = hideElements, Path = container.Path + ".data[" + i.ToString(CultureInfo.InvariantCulture) + "]",
                });
            }
        }

        static void AddObjectReferenceParts(SerializedNode pptr)
        {
            AddObjectReferencePart(pptr, s_PPtrFileId);
            AddObjectReferencePart(pptr, s_PPtrPathId);
        }

        static void AddObjectReferencePart(SerializedNode pptr, ComponentDef def)
        {
            AddChild(pptr, new SerializedNode
            {
                Kind = SerializedNodeKind.Component,
                Parent = pptr,
                Name = def.Name,
                Depth = pptr.Depth + 1,
                ClrType = def.Type,
                Shape = def.Shape,
                Component = def,
                PropertyType = SerializedPropertyType.Integer,
                TypeName = def.TypeName,
                ReadOnly = true,
                Hidden = true,
                Path = pptr.Path + "." + def.Name,
            });
        }

        /// <summary>Whether a leaf's children are synthetic views of its value (a string's UTF-8
        /// chars or a PPtr's file/path IDs) rather than editable struct components.</summary>
        internal static bool IsAtomicLeaf(SerializedNode node) =>
            node.Kind == SerializedNodeKind.Leaf && (node.Shape == Shape.String || node.Shape == Shape.UnityObject);

        static bool ContainsReference(List<object> path, object value)
        {
            foreach (var o in path)
                if (ReferenceEquals(o, value)) return true;
            return false;
        }

        internal static void AddComponents(SerializedNode node)
        {
            foreach (var def in ComponentDef.For(node.Shape))
            {
                var child = new SerializedNode
                {
                    Kind = SerializedNodeKind.Component,
                    Parent = node,
                    Name = def.Name,
                    Depth = node.Depth + 1,
                    ClrType = def.Type,
                    Shape = def.Shape,
                    Component = def,
                    PropertyType = PropertyTypeOf(def.Shape),
                    TypeName = def.TypeName ?? TypeNameOf(def.Type, def.Shape),
                    ReadOnly = node.ReadOnly,
                    Hidden = def.Hidden,
                };
                child.Path = ChildPath(node, child);
                AddChild(node, child);
                AddComponents(child);
            }
        }

        static void AddChild(SerializedNode parent, SerializedNode child)
        {
            child.Parent = parent;
            child.SiblingIndex = parent.Children.Count;
            parent.Children.Add(child);
        }

        static string ChildPath(SerializedNode parent, SerializedNode child)
        {
            if (child.IsElement) return parent.Path + ".data[" + child.Index.ToString(CultureInfo.InvariantCulture) + "]";
            return parent.Kind == SerializedNodeKind.Root ? child.Name : parent.Path + "." + child.Name;
        }

        static object NormalizeLeaf(object value, Type type, Shape shape)
        {
            switch (shape)
            {
                case Shape.String: return value as string ?? "";
                case Shape.UnityObject: return value;
                case Shape.AnimationCurve: return value == null ? new AnimationCurve() : CopyLeaf(value, shape);
                case Shape.Gradient: return value == null ? new Gradient() : CopyLeaf(value, shape);
                case Shape.RectOffset: return value == null ? new RectOffset() : CopyLeaf(value, shape);
                case Shape.Enum: return value ?? Enum.ToObject(type, 0);
            }
            if (value == null && type.IsValueType) return Activator.CreateInstance(type);
            return value;
        }

        /// <summary>A copy of a leaf value, so the buffer and the object never share a mutable one.</summary>
        internal static object CopyLeaf(object value, Shape shape)
        {
            switch (value)
            {
                case AnimationCurve curve:
                    return new AnimationCurve(curve.keys) { preWrapMode = curve.preWrapMode, postWrapMode = curve.postWrapMode };
                case Gradient gradient:
                {
                    var copy = new Gradient { mode = gradient.mode, colorSpace = gradient.colorSpace };
                    copy.SetKeys(gradient.colorKeys, gradient.alphaKeys);
                    return copy;
                }
                case RectOffset offset:
                    return new RectOffset(offset.left, offset.right, offset.top, offset.bottom);
                default:
                    return value;
            }
        }

        internal static IEnumerable<NativeField> NativeFields(Object target)
        {
            yield return new NativeField
            {
                Name = "m_ObjectHideFlags", Type = typeof(uint), Shape = Shape.UInt, TypeName = "unsigned int", Hidden = true,
                Get = o => (uint)o.hideFlags, Set = (o, v) => o.hideFlags = (HideFlags)(uint)v,
            };
            yield return NullPointer("m_CorrespondingSourceObject", "PPtr<EditorExtension>");
            yield return NullPointer("m_PrefabInstance", "PPtr<PrefabInstance>");
            yield return NullPointer("m_PrefabAsset", "PPtr<Prefab>");
            bool script = IsScript(target);
            if (target is Component)
                yield return new NativeField
                {
                    Name = "m_GameObject", Type = typeof(GameObject), Shape = Shape.UnityObject, TypeName = "PPtr<GameObject>",
                    Hidden = true, ReadOnly = true, Get = o => ((Component)o).gameObject,
                };
            else if (script)
                yield return NullPointer("m_GameObject", "PPtr<GameObject>");
            if (target is Behaviour)
                yield return new NativeField
                {
                    Name = "m_Enabled", Type = typeof(bool), Shape = Shape.Bool, TypeName = "UInt8", Hidden = script,
                    Get = o => ((Behaviour)o).enabled, Set = (o, v) => ((Behaviour)o).enabled = (bool)v,
                };
            else if (script)
                yield return new NativeField
                {
                    Name = "m_Enabled", Type = typeof(bool), Shape = Shape.Bool, TypeName = "UInt8", Hidden = true, ReadOnly = true,
                    Get = o => true,
                };
            if (script)
            {
                yield return new NativeField
                {
                    Name = "m_EditorHideFlags", Type = typeof(uint), Shape = Shape.UInt, TypeName = "unsigned int", Hidden = true, ReadOnly = true,
                    Get = o => 0u,
                };
                yield return new NativeField
                {
                    Name = "m_Script", Type = typeof(MonoScript), Shape = Shape.UnityObject, TypeName = "PPtr<MonoScript>", ReadOnly = true,
                    Get = o => MonoScript.FromType(o.GetType()),
                };
                yield return NameField(hidden: true);
                yield return new NativeField
                {
                    Name = "m_EditorClassIdentifier", Type = typeof(string), Shape = Shape.String, TypeName = "string", Hidden = true, ReadOnly = true,
                    Get = o => "",
                };
            }
            else if (target is GameObject)
            {
                yield return new NativeField
                {
                    Name = "m_Component", Type = typeof(List<ComponentPair>), Shape = Shape.List, TypeName = "vector",
                    ElementType = typeof(ComponentPair), ElementShape = Shape.Composite,
                    Hidden = Compat.SerializedPropertyArrayMeasured, FixedSize = true, FixedOrder = true,
                    Get = ComponentPairs, Set = SetComponentPairs,
                };
                yield return new NativeField
                {
                    Name = "m_Layer", Type = typeof(uint), Shape = Shape.UInt, TypeName = "unsigned int",
                    Get = o => (uint)((GameObject)o).layer, Set = (o, v) => ((GameObject)o).layer = (int)(uint)v,
                };
                yield return NameField(hidden: false);
                yield return new NativeField
                {
                    Name = "m_TagString", Type = typeof(string), Shape = Shape.String, TypeName = "string",
                    Get = o => ((GameObject)o).tag, Set = (o, v) => ((GameObject)o).tag = (string)v,
                };
                yield return new NativeField
                {
                    Name = "m_Icon", Type = typeof(Texture2D), Shape = Shape.UnityObject, TypeName = "PPtr<Texture2D>",
                    Get = o => ((GameObject)o).m_Icon, Set = (o, v) => ((GameObject)o).m_Icon = (Texture2D)v,
                };
                yield return new NativeField
                {
                    Name = "m_NavMeshLayer", Type = typeof(uint), Shape = Shape.UInt, TypeName = "uint",
                    Get = o => ((GameObject)o).m_NavMeshLayer, Set = (o, v) => ((GameObject)o).m_NavMeshLayer = (uint)v,
                };
                yield return new NativeField
                {
                    Name = "m_StaticEditorFlags", Type = typeof(uint), Shape = Shape.UInt, TypeName = "uint",
                    Get = o => ((GameObject)o).m_StaticEditorFlags, Set = (o, v) => ((GameObject)o).m_StaticEditorFlags = (uint)v,
                };
                yield return new NativeField
                {
                    Name = "m_IsActive", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((GameObject)o).activeSelf, Set = (o, v) => ((GameObject)o).SetActive((bool)v),
                };
            }
            else if (target is Transform)
            {
                yield return new NativeField
                {
                    Name = "m_LocalRotation", Type = typeof(Quaternion), Shape = Shape.Quaternion, TypeName = "Quaternion",
                    Get = o => ((Transform)o).localRotation, Set = (o, v) => ((Transform)o).localRotation = (Quaternion)v,
                };
                yield return new NativeField
                {
                    Name = "m_LocalPosition", Type = typeof(Vector3), Shape = Shape.Vector3, TypeName = "Vector3f",
                    Get = o => ((Transform)o).localPosition, Set = (o, v) => ((Transform)o).localPosition = (Vector3)v,
                };
                yield return new NativeField
                {
                    Name = "m_LocalScale", Type = typeof(Vector3), Shape = Shape.Vector3, TypeName = "Vector3f",
                    Get = o => ((Transform)o).localScale, Set = (o, v) => ((Transform)o).localScale = (Vector3)v,
                };
                yield return new NativeField
                {
                    Name = "m_ConstrainProportionsScale", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((Transform)o).m_ConstrainProportionsScale, Set = (o, v) => ((Transform)o).m_ConstrainProportionsScale = (bool)v,
                };
                yield return new NativeField
                {
                    Name = "m_Children", Type = typeof(List<Transform>), Shape = Shape.List, TypeName = "vector",
                    ElementType = typeof(Transform), ElementShape = Shape.UnityObject, Hidden = true,
                    Get = o => new List<Transform>(((Transform)o).m_Children), Set = SetChildrenOrder,
                };
                yield return new NativeField
                {
                    Name = "m_Father", Type = typeof(Transform), Shape = Shape.UnityObject, TypeName = "PPtr<Transform>", Hidden = true, ReadOnly = true,
                    Get = o => ((Transform)o).parent,
                };
                yield return new NativeField
                {
                    Name = "m_LocalEulerAnglesHint", Type = typeof(Vector3), Shape = Shape.Vector3, TypeName = "Vector3",
                    Get = o => ((Transform)o).m_LocalEulerAnglesHint, Set = (o, v) => ((Transform)o).SetLocalEulerHint((Vector3)v),
                };
                if (target is RectTransform)
                {
                    yield return new NativeField
                    {
                        Name = "m_AnchorMin", Type = typeof(Vector2), Shape = Shape.Vector2, TypeName = "Vector2f",
                        Get = o => ((RectTransform)o).anchorMin, Set = (o, v) => ((RectTransform)o).anchorMin = (Vector2)v,
                    };
                    yield return new NativeField
                    {
                        Name = "m_AnchorMax", Type = typeof(Vector2), Shape = Shape.Vector2, TypeName = "Vector2f",
                        Get = o => ((RectTransform)o).anchorMax, Set = (o, v) => ((RectTransform)o).anchorMax = (Vector2)v,
                    };
                    yield return new NativeField
                    {
                        Name = "m_AnchoredPosition", Type = typeof(Vector2), Shape = Shape.Vector2, TypeName = "Vector2f",
                        Get = o => ((RectTransform)o).anchoredPosition, Set = (o, v) => ((RectTransform)o).anchoredPosition = (Vector2)v,
                    };
                    yield return new NativeField
                    {
                        Name = "m_SizeDelta", Type = typeof(Vector2), Shape = Shape.Vector2, TypeName = "Vector2f",
                        Get = o => ((RectTransform)o).sizeDelta, Set = (o, v) => ((RectTransform)o).sizeDelta = (Vector2)v,
                    };
                    yield return new NativeField
                    {
                        Name = "m_Pivot", Type = typeof(Vector2), Shape = Shape.Vector2, TypeName = "Vector2f",
                        Get = o => ((RectTransform)o).pivot, Set = (o, v) => ((RectTransform)o).pivot = (Vector2)v,
                    };
                }
            }
            else if (target is Collider)
            {
                yield return new NativeField
                {
                    Name = "m_Material", Type = typeof(PhysicsMaterial), Shape = Shape.UnityObject, TypeName = Compat.PhysicsMaterialPropertyTypeName,
                    Get = o => ((Collider)o).sharedMaterial, Set = (o, v) => ((Collider)o).sharedMaterial = (PhysicsMaterial)v,
                };
                yield return new NativeField
                {
                    Name = "m_IncludeLayers", Type = typeof(LayerMask), Shape = Shape.LayerMask, TypeName = "LayerMask",
                    Get = o => ((Collider)o).includeLayers, Set = (o, v) => ((Collider)o).includeLayers = (LayerMask)v,
                };
                yield return new NativeField
                {
                    Name = "m_ExcludeLayers", Type = typeof(LayerMask), Shape = Shape.LayerMask, TypeName = "LayerMask",
                    Get = o => ((Collider)o).excludeLayers, Set = (o, v) => ((Collider)o).excludeLayers = (LayerMask)v,
                };
                yield return new NativeField
                {
                    Name = "m_LayerOverridePriority", Type = typeof(int), Shape = Shape.Int, TypeName = "int",
                    Get = o => ((Collider)o).layerOverridePriority, Set = (o, v) => ((Collider)o).layerOverridePriority = (int)v,
                };
                yield return new NativeField
                {
                    Name = "m_IsTrigger", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((Collider)o).isTrigger, Set = (o, v) => ((Collider)o).isTrigger = (bool)v,
                };
                yield return new NativeField
                {
                    Name = "m_ProvidesContacts", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((Collider)o).providesContacts, Set = (o, v) => ((Collider)o).providesContacts = (bool)v,
                };
                yield return new NativeField
                {
                    Name = "m_Enabled", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((Collider)o).enabled, Set = (o, v) => ((Collider)o).enabled = (bool)v,
                };
                if (target is BoxCollider)
                {
                    yield return new NativeField
                    {
                        Name = "m_Size", Type = typeof(Vector3), Shape = Shape.Vector3, TypeName = "Vector3",
                        Get = o => ((BoxCollider)o).size, Set = (o, v) => ((BoxCollider)o).size = (Vector3)v,
                    };
                    yield return new NativeField
                    {
                        Name = "m_Center", Type = typeof(Vector3), Shape = Shape.Vector3, TypeName = "Vector3",
                        Get = o => ((BoxCollider)o).center, Set = (o, v) => ((BoxCollider)o).center = (Vector3)v,
                    };
                }
                else if (target is SphereCollider)
                {
                    yield return new NativeField
                    {
                        Name = "m_Radius", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                        Get = o => ((SphereCollider)o).radius, Set = (o, v) => ((SphereCollider)o).radius = (float)v,
                    };
                    yield return new NativeField
                    {
                        Name = "m_Center", Type = typeof(Vector3), Shape = Shape.Vector3, TypeName = "Vector3",
                        Get = o => ((SphereCollider)o).center, Set = (o, v) => ((SphereCollider)o).center = (Vector3)v,
                    };
                }
                else if (target is CapsuleCollider)
                {
                    yield return new NativeField
                    {
                        Name = "m_Radius", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                        Get = o => ((CapsuleCollider)o).radius, Set = (o, v) => ((CapsuleCollider)o).radius = (float)v,
                    };
                    yield return new NativeField
                    {
                        Name = "m_Height", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                        Get = o => ((CapsuleCollider)o).height, Set = (o, v) => ((CapsuleCollider)o).height = (float)v,
                    };
                    yield return new NativeField
                    {
                        Name = "m_Direction", Type = typeof(int), Shape = Shape.Int, TypeName = "int",
                        Get = o => ((CapsuleCollider)o).direction, Set = (o, v) => ((CapsuleCollider)o).direction = (int)v,
                    };
                    yield return new NativeField
                    {
                        Name = "m_Center", Type = typeof(Vector3), Shape = Shape.Vector3, TypeName = "Vector3",
                        Get = o => ((CapsuleCollider)o).center, Set = (o, v) => ((CapsuleCollider)o).center = (Vector3)v,
                    };
                }
                else if (target is MeshCollider)
                {
                    yield return new NativeField
                    {
                        Name = "m_Convex", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                        Get = o => ((MeshCollider)o).convex, Set = (o, v) => ((MeshCollider)o).convex = (bool)v,
                    };
                    yield return new NativeField
                    {
                        Name = "m_Mesh", Type = typeof(Mesh), Shape = Shape.UnityObject, TypeName = "PPtr<Mesh>",
                        Get = o => ((MeshCollider)o).sharedMesh, Set = (o, v) => ((MeshCollider)o).sharedMesh = (Mesh)v,
                    };
                }
            }
            else if (target is Rigidbody)
            {
                yield return new NativeField
                {
                    Name = "m_Mass", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((Rigidbody)o).mass, Set = (o, v) => ((Rigidbody)o).mass = (float)v,
                };
                yield return new NativeField
                {
                    Name = "m_Drag", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((Rigidbody)o).linearDamping, Set = (o, v) => ((Rigidbody)o).linearDamping = (float)v,
                };
                yield return new NativeField
                {
                    Name = "m_AngularDrag", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((Rigidbody)o).angularDamping, Set = (o, v) => ((Rigidbody)o).angularDamping = (float)v,
                };
                yield return new NativeField
                {
                    Name = "m_UseGravity", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((Rigidbody)o).useGravity, Set = (o, v) => ((Rigidbody)o).useGravity = (bool)v,
                };
                yield return new NativeField
                {
                    Name = "m_IsKinematic", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((Rigidbody)o).isKinematic, Set = (o, v) => ((Rigidbody)o).isKinematic = (bool)v,
                };
                yield return new NativeField
                {
                    Name = "m_Interpolate", Type = typeof(RigidbodyInterpolation), Shape = Shape.Enum, TypeName = "int",
                    Get = o => ((Rigidbody)o).interpolation,
                    Set = (o, v) => ((Rigidbody)o).interpolation = v is RigidbodyInterpolation e ? e : (RigidbodyInterpolation)Convert.ToInt32(v),
                };
                yield return new NativeField
                {
                    Name = "m_Constraints", Type = typeof(int), Shape = Shape.Int, TypeName = "int",
                    Get = o => (int)((Rigidbody)o).constraints, Set = (o, v) => ((Rigidbody)o).constraints = (RigidbodyConstraints)(int)v,
                };
                yield return new NativeField
                {
                    Name = "m_CollisionDetection", Type = typeof(CollisionDetectionMode), Shape = Shape.Enum, TypeName = "int",
                    Get = o => ((Rigidbody)o).collisionDetectionMode,
                    Set = (o, v) => ((Rigidbody)o).collisionDetectionMode = v is CollisionDetectionMode e ? e : (CollisionDetectionMode)Convert.ToInt32(v),
                };
            }
            else if (target is Camera)
            {
                yield return new NativeField
                {
                    Name = "m_ClearFlags", Type = typeof(CameraClearFlags), Shape = Shape.Enum, TypeName = "int",
                    Get = o => ((Camera)o).clearFlags,
                    Set = (o, v) => ((Camera)o).clearFlags = v is CameraClearFlags e ? e : (CameraClearFlags)Convert.ToInt32(v),
                };
                yield return new NativeField
                {
                    Name = "m_BackGroundColor", Type = typeof(Color), Shape = Shape.Color, TypeName = "ColorRGBA",
                    Get = o => ((Camera)o).backgroundColor, Set = (o, v) => ((Camera)o).backgroundColor = (Color)v,
                };
                yield return new NativeField
                {
                    Name = "m_projectionMatrixMode", Type = typeof(int), Shape = Shape.Int, TypeName = "int",
                    Get = o => ((Camera)o).SerializedProjectionMatrixMode,
                    Set = (o, v) => ((Camera)o).SerializedProjectionMatrixMode = Convert.ToInt32(v),
                };
                yield return new NativeField
                {
                    Name = "m_GateFitMode", Type = typeof(Camera.GateFitMode), Shape = Shape.Enum, TypeName = "int",
                    Get = o => ((Camera)o).gateFit,
                    Set = (o, v) => ((Camera)o).gateFit = v is Camera.GateFitMode e ? e : (Camera.GateFitMode)Convert.ToInt32(v),
                };
                yield return new NativeField
                {
                    Name = "m_FocalLength", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((Camera)o).focalLength, Set = (o, v) => ((Camera)o).focalLength = (float)v,
                };
                yield return new NativeField
                {
                    Name = "m_SensorSize", Type = typeof(Vector2), Shape = Shape.Vector2, TypeName = "Vector2f",
                    Get = o => ((Camera)o).sensorSize, Set = (o, v) => ((Camera)o).sensorSize = (Vector2)v,
                };
                yield return new NativeField
                {
                    Name = "m_LensShift", Type = typeof(Vector2), Shape = Shape.Vector2, TypeName = "Vector2f",
                    Get = o => ((Camera)o).lensShift, Set = (o, v) => ((Camera)o).lensShift = (Vector2)v,
                };
                yield return new NativeField
                {
                    Name = "m_NormalizedViewPortRect", Type = typeof(Rect), Shape = Shape.Rect, TypeName = "Rectf",
                    Get = o => ((Camera)o).rect, Set = (o, v) => ((Camera)o).rect = (Rect)v,
                };
                yield return new NativeField
                {
                    Name = "near clip plane", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((Camera)o).nearClipPlane, Set = (o, v) => ((Camera)o).nearClipPlane = (float)v,
                };
                yield return new NativeField
                {
                    Name = "far clip plane", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((Camera)o).farClipPlane, Set = (o, v) => ((Camera)o).farClipPlane = (float)v,
                };
                yield return new NativeField
                {
                    Name = "field of view", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((Camera)o).fieldOfView, Set = (o, v) => ((Camera)o).fieldOfView = (float)v,
                };
                yield return new NativeField
                {
                    Name = "orthographic", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((Camera)o).orthographic, Set = (o, v) => ((Camera)o).orthographic = (bool)v,
                };
                yield return new NativeField
                {
                    Name = "orthographic size", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((Camera)o).orthographicSize, Set = (o, v) => ((Camera)o).orthographicSize = (float)v,
                };
                yield return new NativeField
                {
                    Name = "m_Depth", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((Camera)o).depth, Set = (o, v) => ((Camera)o).depth = (float)v,
                };
                yield return new NativeField
                {
                    Name = "m_CullingMask", Type = typeof(LayerMask), Shape = Shape.LayerMask, TypeName = "BitField",
                    Get = o => (LayerMask)((Camera)o).cullingMask, Set = (o, v) => ((Camera)o).cullingMask = (LayerMask)v,
                };
                yield return new NativeField
                {
                    Name = "m_TargetTexture", Type = typeof(RenderTexture), Shape = Shape.UnityObject, TypeName = "PPtr<RenderTexture>",
                    Get = o => ((Camera)o).targetTexture, Set = (o, v) => ((Camera)o).targetTexture = (RenderTexture)v,
                };
                yield return new NativeField
                {
                    Name = "m_TargetDisplay", Type = typeof(int), Shape = Shape.Int, TypeName = "int",
                    Get = o => ((Camera)o).targetDisplay, Set = (o, v) => ((Camera)o).targetDisplay = (int)v,
                };
                yield return new NativeField
                {
                    Name = "m_HDR", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((Camera)o).allowHDR, Set = (o, v) => ((Camera)o).allowHDR = (bool)v,
                };
                yield return new NativeField
                {
                    Name = "m_AllowMSAA", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((Camera)o).allowMSAA, Set = (o, v) => ((Camera)o).allowMSAA = (bool)v,
                };
            }
            else if (target is Light)
            {
                yield return new NativeField
                {
                    Name = "m_Type", Type = typeof(LightType), Shape = Shape.Enum, TypeName = "int",
                    Get = o => ((Light)o).type,
                    Set = (o, v) => ((Light)o).type = v is LightType e ? e : (LightType)Convert.ToInt32(v),
                };
                yield return new NativeField
                {
                    Name = "m_Color", Type = typeof(Color), Shape = Shape.Color, TypeName = "ColorRGBA",
                    Get = o => ((Light)o).color, Set = (o, v) => ((Light)o).color = (Color)v,
                };
                yield return new NativeField
                {
                    Name = "m_Intensity", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((Light)o).intensity, Set = (o, v) => ((Light)o).intensity = (float)v,
                };
                yield return new NativeField
                {
                    Name = "m_Range", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((Light)o).range, Set = (o, v) => ((Light)o).range = (float)v,
                };
                yield return new NativeField
                {
                    Name = "m_SpotAngle", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((Light)o).spotAngle, Set = (o, v) => ((Light)o).spotAngle = (float)v,
                };
                yield return new NativeField
                {
                    Name = "m_InnerSpotAngle", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((Light)o).innerSpotAngle, Set = (o, v) => ((Light)o).innerSpotAngle = (float)v,
                };
                yield return new NativeField
                {
                    Name = "m_Lightmapping", Type = typeof(LightmapBakeType), Shape = Shape.Enum, TypeName = "int",
                    Get = o => ((Light)o).lightmapBakeType,
                    Set = (o, v) => ((Light)o).lightmapBakeType = v is LightmapBakeType e ? e : (LightmapBakeType)Convert.ToInt32(v),
                };
                yield return new NativeField
                {
                    Name = "m_Shadows", Type = typeof(LightShadowSettings), Shape = Shape.Composite, TypeName = "ShadowSettings",
                    Get = o => new LightShadowSettings { m_Type = ((Light)o).shadows },
                    Set = (o, v) => { if (v is LightShadowSettings s) ((Light)o).shadows = s.m_Type; },
                };
            }
            else if (target is Grid)
            {
                yield return new NativeField
                {
                    Name = "m_CellSize", Type = typeof(Vector3), Shape = Shape.Vector3, TypeName = "Vector3f",
                    Get = o => ((Grid)o).cellSize, Set = (o, v) => ((Grid)o).cellSize = (Vector3)v,
                };
                yield return new NativeField
                {
                    Name = "m_CellGap", Type = typeof(Vector3), Shape = Shape.Vector3, TypeName = "Vector3f",
                    Get = o => ((Grid)o).cellGap, Set = (o, v) => ((Grid)o).cellGap = (Vector3)v,
                };
                yield return new NativeField
                {
                    Name = "m_CellLayout", Type = typeof(GridLayout.CellLayout), Shape = Shape.Enum, TypeName = "int",
                    Get = o => ((Grid)o).cellLayout,
                    Set = (o, v) => ((Grid)o).cellLayout = v is GridLayout.CellLayout e ? e : (GridLayout.CellLayout)Convert.ToInt32(v),
                };
                yield return new NativeField
                {
                    Name = "m_CellSwizzle", Type = typeof(GridLayout.CellSwizzle), Shape = Shape.Enum, TypeName = "int",
                    Get = o => ((Grid)o).cellSwizzle,
                    Set = (o, v) => ((Grid)o).cellSwizzle = v is GridLayout.CellSwizzle e ? e : (GridLayout.CellSwizzle)Convert.ToInt32(v),
                };
            }
            else if (target is Canvas)
            {
                yield return new NativeField
                {
                    Name = "m_RenderMode", Type = typeof(RenderMode), Shape = Shape.Enum, TypeName = "int",
                    Get = o => ((Canvas)o).renderMode,
                    Set = (o, v) => ((Canvas)o).renderMode = v is RenderMode e ? e : (RenderMode)Convert.ToInt32(v),
                };
                yield return new NativeField
                {
                    Name = "m_Camera", Type = typeof(Camera), Shape = Shape.UnityObject, TypeName = "PPtr<Camera>",
                    Get = o => ((Canvas)o).worldCamera, Set = (o, v) => ((Canvas)o).worldCamera = (Camera)v,
                };
                yield return new NativeField
                {
                    Name = "m_PlaneDistance", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((Canvas)o).planeDistance, Set = (o, v) => ((Canvas)o).planeDistance = (float)v,
                };
                yield return new NativeField
                {
                    Name = "m_PixelPerfect", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((Canvas)o).pixelPerfect, Set = (o, v) => ((Canvas)o).pixelPerfect = (bool)v,
                };
                yield return new NativeField
                {
                    Name = "m_OverrideSorting", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((Canvas)o).overrideSorting, Set = (o, v) => ((Canvas)o).overrideSorting = (bool)v,
                };
                yield return new NativeField
                {
                    Name = "m_SortingLayerID", Type = typeof(int), Shape = Shape.Int, TypeName = "int",
                    Get = o => ((Canvas)o).sortingLayerID, Set = (o, v) => ((Canvas)o).sortingLayerID = (int)v,
                };
                yield return new NativeField
                {
                    Name = "m_SortingOrder", Type = typeof(int), Shape = Shape.Int, TypeName = "int",
                    Get = o => ((Canvas)o).sortingOrder, Set = (o, v) => ((Canvas)o).sortingOrder = (int)v,
                };
                yield return new NativeField
                {
                    Name = "m_TargetDisplay", Type = typeof(int), Shape = Shape.Int, TypeName = "int",
                    Get = o => ((Canvas)o).targetDisplay, Set = (o, v) => ((Canvas)o).targetDisplay = (int)v,
                };
            }
            else if (target is CanvasGroup)
            {
                yield return new NativeField
                {
                    Name = "m_Alpha", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((CanvasGroup)o).alpha, Set = (o, v) => ((CanvasGroup)o).alpha = (float)v,
                };
                yield return new NativeField
                {
                    Name = "m_Interactable", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((CanvasGroup)o).interactable, Set = (o, v) => ((CanvasGroup)o).interactable = (bool)v,
                };
                yield return new NativeField
                {
                    Name = "m_BlocksRaycasts", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((CanvasGroup)o).blocksRaycasts, Set = (o, v) => ((CanvasGroup)o).blocksRaycasts = (bool)v,
                };
                yield return new NativeField
                {
                    Name = "m_IgnoreParentGroups", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((CanvasGroup)o).ignoreParentGroups, Set = (o, v) => ((CanvasGroup)o).ignoreParentGroups = (bool)v,
                };
            }
            else if (target is CanvasRenderer)
            {
                yield return new NativeField
                {
                    Name = "m_CullTransparentMesh", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((CanvasRenderer)o).cullTransparentMesh, Set = (o, v) => ((CanvasRenderer)o).cullTransparentMesh = (bool)v,
                };
            }
            else if (target is MeshFilter)
            {
                yield return new NativeField
                {
                    Name = "m_Mesh", Type = typeof(Mesh), Shape = Shape.UnityObject, TypeName = "PPtr<Mesh>",
                    Get = o => ((MeshFilter)o).sharedMesh, Set = (o, v) => ((MeshFilter)o).sharedMesh = (Mesh)v,
                };
            }
            else if (target is Renderer)
            {
                yield return new NativeField
                {
                    Name = "m_Enabled", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((Renderer)o).enabled, Set = (o, v) => ((Renderer)o).enabled = (bool)v,
                };
                yield return new NativeField
                {
                    Name = "m_CastShadows", Type = typeof(UnityEngine.Rendering.ShadowCastingMode), Shape = Shape.Enum, TypeName = "int",
                    Get = o => ((Renderer)o).shadowCastingMode,
                    Set = (o, v) => ((Renderer)o).shadowCastingMode = v is UnityEngine.Rendering.ShadowCastingMode e ? e : (UnityEngine.Rendering.ShadowCastingMode)Convert.ToInt32(v),
                };
                yield return new NativeField
                {
                    Name = "m_ReceiveShadows", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((Renderer)o).receiveShadows, Set = (o, v) => ((Renderer)o).receiveShadows = (bool)v,
                };
                if (Compat.SerializedPropertyArrayMeasured)
                {
                    yield return new NativeField
                    {
                        Name = "m_Materials", Type = typeof(Material[]), Shape = Shape.Array, TypeName = "vector",
                        ElementType = typeof(Material), ElementShape = Shape.UnityObject, ElementTypeName = "PPtr<Material>",
                        Get = o => ((Renderer)o).sharedMaterials,
                        Set = (o, v) => ((Renderer)o).sharedMaterials = (Material[])v,
                    };
                }
                if (target is SpriteRenderer)
                {
                    yield return new NativeField
                    {
                        Name = "m_Sprite", Type = typeof(Sprite), Shape = Shape.UnityObject, TypeName = "PPtr<Sprite>",
                        Get = o => ((SpriteRenderer)o).sprite, Set = (o, v) => ((SpriteRenderer)o).sprite = (Sprite)v,
                    };
                    yield return new NativeField
                    {
                        Name = "m_Color", Type = typeof(Color), Shape = Shape.Color, TypeName = "ColorRGBA",
                        Get = o => ((SpriteRenderer)o).color, Set = (o, v) => ((SpriteRenderer)o).color = (Color)v,
                    };
                    yield return new NativeField
                    {
                        Name = "m_FlipX", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                        Get = o => ((SpriteRenderer)o).flipX, Set = (o, v) => ((SpriteRenderer)o).flipX = (bool)v,
                    };
                    yield return new NativeField
                    {
                        Name = "m_FlipY", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                        Get = o => ((SpriteRenderer)o).flipY, Set = (o, v) => ((SpriteRenderer)o).flipY = (bool)v,
                    };
                    yield return new NativeField
                    {
                        Name = "m_DrawMode", Type = typeof(SpriteDrawMode), Shape = Shape.Enum, TypeName = "int",
                        Get = o => ((SpriteRenderer)o).drawMode,
                        Set = (o, v) => ((SpriteRenderer)o).drawMode = v is SpriteDrawMode e ? e : (SpriteDrawMode)Convert.ToInt32(v),
                    };
                    yield return new NativeField
                    {
                        Name = "m_Size", Type = typeof(Vector2), Shape = Shape.Vector2, TypeName = "Vector2f",
                        Get = o => ((SpriteRenderer)o).size, Set = (o, v) => ((SpriteRenderer)o).size = (Vector2)v,
                    };
                    yield return new NativeField
                    {
                        Name = "m_SortingLayerID", Type = typeof(int), Shape = Shape.Int, TypeName = "int",
                        Get = o => ((SpriteRenderer)o).sortingLayerID, Set = (o, v) => ((SpriteRenderer)o).sortingLayerID = (int)v,
                    };
                    yield return new NativeField
                    {
                        Name = "m_SortingOrder", Type = typeof(int), Shape = Shape.Int, TypeName = "int",
                        Get = o => ((SpriteRenderer)o).sortingOrder, Set = (o, v) => ((SpriteRenderer)o).sortingOrder = (int)v,
                    };
                }
            }
            else if (target is Animator)
            {
                yield return new NativeField
                {
                    Name = "m_Avatar", Type = typeof(Avatar), Shape = Shape.UnityObject, TypeName = "PPtr<Avatar>",
                    Get = o => ((Animator)o).avatar, Set = (o, v) => ((Animator)o).avatar = (Avatar)v,
                };
                yield return new NativeField
                {
                    Name = "m_Controller", Type = typeof(RuntimeAnimatorController), Shape = Shape.UnityObject, TypeName = "PPtr<RuntimeAnimatorController>",
                    Get = o => ((Animator)o).runtimeAnimatorController,
                    Set = (o, v) => ((Animator)o).runtimeAnimatorController = (RuntimeAnimatorController)v,
                };
                yield return new NativeField
                {
                    Name = "m_CullingMode", Type = typeof(AnimatorCullingMode), Shape = Shape.Enum, TypeName = "int",
                    Get = o => ((Animator)o).cullingMode,
                    Set = (o, v) => ((Animator)o).cullingMode = v is AnimatorCullingMode e ? e : (AnimatorCullingMode)Convert.ToInt32(v),
                };
                yield return new NativeField
                {
                    Name = "m_UpdateMode", Type = typeof(AnimatorUpdateMode), Shape = Shape.Enum, TypeName = "int",
                    Get = o => ((Animator)o).updateMode,
                    Set = (o, v) => ((Animator)o).updateMode = v is AnimatorUpdateMode e ? e : (AnimatorUpdateMode)Convert.ToInt32(v),
                };
                yield return new NativeField
                {
                    Name = "m_ApplyRootMotion", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((Animator)o).applyRootMotion, Set = (o, v) => ((Animator)o).applyRootMotion = (bool)v,
                };
                yield return new NativeField
                {
                    Name = "m_AnimatePhysics", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((Animator)o).animatePhysics, Set = (o, v) => ((Animator)o).animatePhysics = (bool)v,
                };
                yield return new NativeField
                {
                    Name = "m_KeepAnimatorStateOnDisable", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((Animator)o).keepAnimatorStateOnDisable, Set = (o, v) => ((Animator)o).keepAnimatorStateOnDisable = (bool)v,
                };
                yield return new NativeField
                {
                    Name = "m_WriteDefaultValuesOnDisable", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((Animator)o).writeDefaultValuesOnDisable, Set = (o, v) => ((Animator)o).writeDefaultValuesOnDisable = (bool)v,
                };
            }
            else if (target is AudioSource)
            {
                yield return new NativeField
                {
                    Name = "m_audioClip", Type = typeof(AudioClip), Shape = Shape.UnityObject, TypeName = "PPtr<AudioClip>",
                    Get = o => ((AudioSource)o).clip, Set = (o, v) => ((AudioSource)o).clip = (AudioClip)v,
                };
                yield return new NativeField
                {
                    Name = "m_Resource", Type = typeof(UnityEngine.Audio.AudioResource), Shape = Shape.UnityObject, TypeName = "PPtr<AudioResource>",
                    Get = o => ((AudioSource)o).resource, Set = (o, v) => ((AudioSource)o).resource = (UnityEngine.Audio.AudioResource)v,
                };
                yield return new NativeField
                {
                    Name = "m_PlayOnAwake", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((AudioSource)o).playOnAwake, Set = (o, v) => ((AudioSource)o).playOnAwake = (bool)v,
                };
                yield return new NativeField
                {
                    Name = "m_Volume", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((AudioSource)o).volume, Set = (o, v) => ((AudioSource)o).volume = (float)v,
                };
                yield return new NativeField
                {
                    Name = "m_Pitch", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((AudioSource)o).pitch, Set = (o, v) => ((AudioSource)o).pitch = (float)v,
                };
                yield return new NativeField
                {
                    Name = "Loop", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((AudioSource)o).loop, Set = (o, v) => ((AudioSource)o).loop = (bool)v,
                };
                yield return new NativeField
                {
                    Name = "Mute", Type = typeof(bool), Shape = Shape.Bool, TypeName = "bool",
                    Get = o => ((AudioSource)o).mute, Set = (o, v) => ((AudioSource)o).mute = (bool)v,
                };
                yield return new NativeField
                {
                    Name = "Priority", Type = typeof(int), Shape = Shape.Int, TypeName = "int",
                    Get = o => ((AudioSource)o).priority, Set = (o, v) => ((AudioSource)o).priority = (int)v,
                };
                yield return new NativeField
                {
                    Name = "DopplerLevel", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((AudioSource)o).dopplerLevel, Set = (o, v) => ((AudioSource)o).dopplerLevel = (float)v,
                };
                yield return new NativeField
                {
                    Name = "MinDistance", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((AudioSource)o).minDistance, Set = (o, v) => ((AudioSource)o).minDistance = (float)v,
                };
                yield return new NativeField
                {
                    Name = "MaxDistance", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((AudioSource)o).maxDistance, Set = (o, v) => ((AudioSource)o).maxDistance = (float)v,
                };
                yield return new NativeField
                {
                    Name = "Pan2D", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((AudioSource)o).panStereo, Set = (o, v) => ((AudioSource)o).panStereo = (float)v,
                };
            }
            else if (target is PlayerSettings)
            {
                yield return NameField(hidden: false);
                // What editor code reads of ProjectSettings.asset (the Input System, the active
                // input handling).
                yield return new NativeField
                {
                    Name = "activeInputHandler", Type = typeof(int), Shape = Shape.Int, TypeName = "int",
                    Get = o => PlayerSettings.s_ActiveInputHandler,
                    Set = (o, v) =>
                    {
                        PlayerSettings.s_ActiveInputHandler = (int)v;
                        SettingsAssets.Edit("ProjectSettings", body => body.Set("activeInputHandler",
                            YText.Scalar(((int)v).ToString(System.Globalization.CultureInfo.InvariantCulture))));
                    },
                };
            }
            else if (target is UnityEditor.LightingDataAsset)
            {
                yield return NameField(hidden: false);
                // The scene it was baked for (Unity 6000.0.71f1 Editor, tests/projects/indirectspec
                // `lightingData properties`): its SceneAsset is not resolved, it reads null.
                yield return new NativeField
                {
                    Name = "m_Scene", Type = typeof(UnityEditor.SceneAsset), Shape = Shape.UnityObject, TypeName = "PPtr<SceneAsset>",
                    ReadOnly = true, Get = o => null,
                };
            }
            else if (target is Sprite)
            {
                yield return NameField(hidden: false);
                yield return new NativeField
                {
                    Name = "m_Pivot", Type = typeof(Vector2), Shape = Shape.Vector2, TypeName = "Vector2f",
                    Get = o =>
                    {
                        var sp = (Sprite)o;
                        return new Vector2(
                            sp.m_Rect.width > 0f ? sp.m_Pivot.x / sp.m_Rect.width : 0f,
                            sp.m_Rect.height > 0f ? sp.m_Pivot.y / sp.m_Rect.height : 0f);
                    },
                    Set = (o, v) =>
                    {
                        var sp = (Sprite)o;
                        var nv = (Vector2)v;
                        sp.m_Pivot = new Vector2(nv.x * sp.m_Rect.width, nv.y * sp.m_Rect.height);
                    },
                };
                yield return new NativeField
                {
                    Name = "m_ScriptableObjects", Type = typeof(List<ScriptableObject>), Shape = Shape.List, TypeName = "vector",
                    ElementType = typeof(ScriptableObject), ElementShape = Shape.UnityObject,
                    ElementTypeName = Compat.SerializedPropertyArrayMeasured ? "PPtr<MonoBehaviour>" : null,
                    Get = o => ((Sprite)o).m_ScriptableObjects != null
                        ? new List<ScriptableObject>(((Sprite)o).m_ScriptableObjects)
                        : new List<ScriptableObject>(),
                    Set = (o, v) =>
                    {
                        var sp = (Sprite)o;
                        var list = v as List<ScriptableObject>;
                        sp.m_ScriptableObjects = list != null && list.Count > 0 ? new List<ScriptableObject>(list) : null;
                    },
                };
            }
            else if (target is TerrainLayer && Compat.TerrainWizardsAndLayersMeasured)
            {
                yield return NameField(hidden: false);
                yield return new NativeField
                {
                    Name = "m_DiffuseTexture", Type = typeof(Texture2D), Shape = Shape.UnityObject, TypeName = "PPtr<Texture2D>",
                    Get = o => ((TerrainLayer)o).diffuseTexture, Set = (o, v) => ((TerrainLayer)o).diffuseTexture = (Texture2D)v,
                };
                yield return new NativeField
                {
                    Name = "m_NormalMapTexture", Type = typeof(Texture2D), Shape = Shape.UnityObject, TypeName = "PPtr<Texture2D>",
                    Get = o => ((TerrainLayer)o).normalMapTexture, Set = (o, v) => ((TerrainLayer)o).normalMapTexture = (Texture2D)v,
                };
                yield return new NativeField
                {
                    Name = "m_MaskMapTexture", Type = typeof(Texture2D), Shape = Shape.UnityObject, TypeName = "PPtr<Texture2D>",
                    Get = o => ((TerrainLayer)o).maskMapTexture, Set = (o, v) => ((TerrainLayer)o).maskMapTexture = (Texture2D)v,
                };
                yield return new NativeField
                {
                    Name = "m_TileSize", Type = typeof(Vector2), Shape = Shape.Vector2, TypeName = "Vector2",
                    Get = o => ((TerrainLayer)o).tileSize, Set = (o, v) => ((TerrainLayer)o).tileSize = (Vector2)v,
                };
                yield return new NativeField
                {
                    Name = "m_TileOffset", Type = typeof(Vector2), Shape = Shape.Vector2, TypeName = "Vector2",
                    Get = o => ((TerrainLayer)o).tileOffset, Set = (o, v) => ((TerrainLayer)o).tileOffset = (Vector2)v,
                };
                yield return new NativeField
                {
                    Name = "m_Specular", Type = typeof(Color), Shape = Shape.Color, TypeName = "Color",
                    Get = o => ((TerrainLayer)o).specular, Set = (o, v) => ((TerrainLayer)o).specular = (Color)v,
                };
                yield return new NativeField
                {
                    Name = "m_Metallic", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((TerrainLayer)o).metallic, Set = (o, v) => ((TerrainLayer)o).metallic = (float)v,
                };
                yield return new NativeField
                {
                    Name = "m_Smoothness", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((TerrainLayer)o).smoothness, Set = (o, v) => ((TerrainLayer)o).smoothness = (float)v,
                };
                yield return new NativeField
                {
                    Name = "m_NormalScale", Type = typeof(float), Shape = Shape.Float, TypeName = "float",
                    Get = o => ((TerrainLayer)o).normalScale, Set = (o, v) => ((TerrainLayer)o).normalScale = (float)v,
                };
                yield return new NativeField
                {
                    Name = "m_DiffuseRemapMin", Type = typeof(Vector4), Shape = Shape.Vector4, TypeName = "Vector4",
                    Get = o => ((TerrainLayer)o).diffuseRemapMin, Set = (o, v) => ((TerrainLayer)o).diffuseRemapMin = (Vector4)v,
                };
                yield return new NativeField
                {
                    Name = "m_DiffuseRemapMax", Type = typeof(Vector4), Shape = Shape.Vector4, TypeName = "Vector4",
                    Get = o => ((TerrainLayer)o).diffuseRemapMax, Set = (o, v) => ((TerrainLayer)o).diffuseRemapMax = (Vector4)v,
                };
                yield return new NativeField
                {
                    Name = "m_MaskMapRemapMin", Type = typeof(Vector4), Shape = Shape.Vector4, TypeName = "Vector4",
                    Get = o => ((TerrainLayer)o).maskMapRemapMin, Set = (o, v) => ((TerrainLayer)o).maskMapRemapMin = (Vector4)v,
                };
                yield return new NativeField
                {
                    Name = "m_MaskMapRemapMax", Type = typeof(Vector4), Shape = Shape.Vector4, TypeName = "Vector4",
                    Get = o => ((TerrainLayer)o).maskMapRemapMax, Set = (o, v) => ((TerrainLayer)o).maskMapRemapMax = (Vector4)v,
                };
                yield return new NativeField
                {
                    Name = "m_SmoothnessSource", Type = typeof(int), Shape = Shape.Int, TypeName = "int",
                    Get = o => (int)((TerrainLayer)o).smoothnessSource, Set = (o, v) => ((TerrainLayer)o).smoothnessSource = (TerrainLayerSmoothnessSource)(int)v,
                };
            }
            else if (!(target is Component))
            {
                yield return NameField(hidden: false);
            }
        }

        static NativeField NullPointer(string name, string typeName) => new NativeField
        {
            Name = name, Type = typeof(Object), Shape = Shape.UnityObject, TypeName = typeName, Hidden = true, ReadOnly = true, Get = o => null,
        };

        static NativeField NameField(bool hidden) => new NativeField
        {
            Name = "m_Name", Type = typeof(string), Shape = Shape.String, TypeName = "string", Hidden = hidden,
            Get = o => o.name, Set = (o, v) => o.name = (string)v,
        };

        // ---------------------------------------------------------------- type information

        internal static SerializedPropertyType PropertyTypeOf(Shape shape)
        {
            switch (shape)
            {
                case Shape.Bool: return SerializedPropertyType.Boolean;
                case Shape.SByte: case Shape.Byte: case Shape.Short: case Shape.UShort:
                case Shape.Int: case Shape.UInt: case Shape.Long: case Shape.ULong:
                    return SerializedPropertyType.Integer;
                case Shape.Float: case Shape.Double: return SerializedPropertyType.Float;
                case Shape.Char: return SerializedPropertyType.Character;
                case Shape.String:
                case Shape.PropertyName:
                    return SerializedPropertyType.String;
                case Shape.Enum: return SerializedPropertyType.Enum;
                case Shape.UnityObject: return SerializedPropertyType.ObjectReference;
                case Shape.Vector2: return SerializedPropertyType.Vector2;
                case Shape.Vector3: return SerializedPropertyType.Vector3;
                case Shape.Vector4: return SerializedPropertyType.Vector4;
                case Shape.Vector2Int: return SerializedPropertyType.Vector2Int;
                case Shape.Vector3Int: return SerializedPropertyType.Vector3Int;
                case Shape.Quaternion: return SerializedPropertyType.Quaternion;
                case Shape.Color: case Shape.Color32: return SerializedPropertyType.Color;
                case Shape.Rect: return SerializedPropertyType.Rect;
                case Shape.RectInt: return SerializedPropertyType.RectInt;
                case Shape.Bounds: return SerializedPropertyType.Bounds;
                case Shape.BoundsInt: return SerializedPropertyType.BoundsInt;
                case Shape.LayerMask: return SerializedPropertyType.LayerMask;
                case Shape.Hash128: return SerializedPropertyType.Hash128;
                case Shape.RenderingLayerMask: return SerializedPropertyType.RenderingLayerMask;
                case Shape.AnimationCurve: return SerializedPropertyType.AnimationCurve;
                case Shape.Gradient: return SerializedPropertyType.Gradient;
                case Shape.ManagedReference: return SerializedPropertyType.ManagedReference;
                default: return SerializedPropertyType.Generic;
            }
        }

        /// <summary>The type name Unity's serialization (the type tree) gives a value.</summary>
        internal static string TypeNameOf(Type type, Shape shape)
        {
            bool measured = Compat.SerializedPropertyArrayMeasured;
            switch (shape)
            {
                case Shape.Bool: return "bool";
                case Shape.SByte: return measured ? "sbyte" : "SInt8";
                case Shape.Byte: return measured ? "byte" : "UInt8";
                case Shape.Short: return measured ? "short" : "SInt16";
                case Shape.UShort: return measured ? "ushort" : "UInt16";
                case Shape.Int: return "int";
                case Shape.UInt: return measured ? "uint" : "unsigned int";
                case Shape.Long: return measured ? "long" : "SInt64";
                case Shape.ULong: return measured ? "ulong" : "UInt64";
                case Shape.Float: return "float";
                case Shape.Double: return "double";
                case Shape.Char: return "char";
                case Shape.String: return "string";
                case Shape.Enum: return "Enum";
                case Shape.UnityObject: return "PPtr<$" + type.Name + ">";
                case Shape.Vector2: return "Vector2";
                case Shape.Vector3: return "Vector3";
                case Shape.Vector4: return "Vector4";
                case Shape.Vector2Int: return "Vector2Int";
                case Shape.Vector3Int: return "Vector3Int";
                case Shape.Quaternion: return "Quaternion";
                case Shape.Color: case Shape.Color32: return "Color";
                case Shape.Rect: return "Rect";
                case Shape.RectInt: return "RectInt";
                case Shape.Bounds: return "Bounds";
                case Shape.BoundsInt: return "BoundsInt";
                case Shape.Matrix4x4: return "Matrix4x4f";
                case Shape.LayerMask: return "LayerMask";
                case Shape.Hash128: return "Hash128";
                case Shape.AnimationCurve: return "AnimationCurve";
                case Shape.Gradient: return "Gradient";
                case Shape.RectOffset: return "RectOffset";
                case Shape.Array: case Shape.List: return "vector";
                case Shape.ManagedReference: return "managedReference<" + type.Name + ">";
                default: return type?.Name ?? "";
            }
        }

        internal static SerializedPropertyNumericType NumericTypeOf(SerializedNode node)
        {
            if (node.Kind == SerializedNodeKind.ArraySize) return SerializedPropertyNumericType.Int32;
            if (Compat.SerializedPropertyArrayMeasured && node.TypeName == "char") return SerializedPropertyNumericType.Unknown;
            var shape = node.Shape;
            if (shape == Shape.Enum)
            {
                var underlying = Enum.GetUnderlyingType(node.ClrType);
                shape = SerializationRules.Classify(underlying, 0);
            }
            switch (shape)
            {
                case Shape.SByte: return SerializedPropertyNumericType.Int8;
                case Shape.Byte: return SerializedPropertyNumericType.UInt8;
                case Shape.Short: return SerializedPropertyNumericType.Int16;
                case Shape.UShort: return SerializedPropertyNumericType.UInt16;
                case Shape.Int: return SerializedPropertyNumericType.Int32;
                case Shape.UInt: return SerializedPropertyNumericType.UInt32;
                case Shape.Long: return SerializedPropertyNumericType.Int64;
                case Shape.ULong: return SerializedPropertyNumericType.UInt64;
                case Shape.Float: return SerializedPropertyNumericType.Float;
                case Shape.Double: return SerializedPropertyNumericType.Double;
                default: return SerializedPropertyNumericType.Unknown;
            }
        }

        // ---------------------------------------------------------------- navigation

        internal static SerializedNode Find(SerializedNode from, string path)
        {
            if (from == null || path == null) return null;
            if (path.Length == 0) return from;
            var node = from;
            foreach (var segment in path.Split('.'))
            {
                node = Child(node, segment);
                if (node == null) return null;
            }
            return node;
        }

        static SerializedNode Child(SerializedNode node, string segment)
        {
            if (node.PendingTypeTreeChildren && node.TreeTarget is ImporterTypeTree importerTree)
                return TypeTreeSerialized.FindOrBuildLazyRootChild(node, importerTree, segment);
            if (node.Kind == SerializedNodeKind.ArrayContainer && segment.StartsWith("data[", StringComparison.Ordinal) && segment.EndsWith("]", StringComparison.Ordinal))
            {
                if (!int.TryParse(segment.AsSpan(5, segment.Length - 6), NumberStyles.None, CultureInfo.InvariantCulture, out int index)) return null;
                return index >= 0 && index + 1 < node.Children.Count ? node.Children[index + 1] : null;
            }
            foreach (var child in node.Children)
                if (!child.IsElement && child.Name == segment) return child;
            return null;
        }

        /// <summary>The next property in Unity's iteration order (depth first), or null at the end.</summary>
        internal static SerializedNode Next(SerializedNode node, bool enterChildren)
        {
            if ((enterChildren || node.Kind == SerializedNodeKind.Root) && node.Children.Count > 0) return node.Children[0];
            for (var n = node; n.Parent != null; n = n.Parent)
            {
                var siblings = n.Parent.Children;
                if (n.SiblingIndex + 1 < siblings.Count) return siblings[n.SiblingIndex + 1];
            }
            return null;
        }

        /// <summary>The next visible property: hidden properties are skipped with their children,
        /// except the `Array` node of a visible array, whose size and elements are visible.</summary>
        internal static SerializedNode NextVisible(SerializedNode node, bool enterChildren)
        {
            if (Compat.SerializedPropertyArrayMeasured)
            {
                if (node.Hidden && node.Kind != SerializedNodeKind.Root) enterChildren = false;
                else if (node.Shape == Shape.String || node.Shape == Shape.UnityObject) enterChildren = false;
                var next = Next(node, enterChildren);
                while (next != null && (next.Hidden || next.Kind == SerializedNodeKind.ArrayContainer))
                    next = Next(next, !next.Hidden && next.Kind == SerializedNodeKind.ArrayContainer);
                return next;
            }
            // A native string's characters and a reference's IDs are never visible.
            if (node.TypeTree && (node.Shape == Shape.String || node.Shape == Shape.UnityObject)) enterChildren = false;
            var legacyNext = Next(node, enterChildren);
            while (legacyNext != null && legacyNext.Hidden)
                legacyNext = Next(legacyNext, legacyNext.Kind == SerializedNodeKind.ArrayContainer);
            return legacyNext;
        }

        internal static bool HasVisibleChildren(SerializedNode node)
        {
            if (node.Shape == Shape.Color || node.Shape == Shape.Color32) return false;
            if (node.PendingStringChars)
                return !Compat.SerializedPropertyArrayMeasured;
            if (Compat.SerializedPropertyArrayMeasured)
            {
                if (node.Hidden && node.Kind != SerializedNodeKind.Root) return false;
                foreach (var child in node.Children)
                    if (!child.Hidden) return true;
                return false;
            }
            foreach (var child in node.Children)
                if (!child.Hidden || child.Kind == SerializedNodeKind.ArrayContainer) return true;
            return false;
        }

        // ---------------------------------------------------------------- values

        internal static object GetValue(SerializedNode node)
        {
            switch (node.Kind)
            {
                case SerializedNodeKind.Component: return node.Component.Get(GetValue(node.Parent));
                case SerializedNodeKind.ArraySize: return node.Parent.Children.Count - 1;
                default: return node.Value;
            }
        }

        /// <summary>Writes a leaf (or a part of one) into the buffer; false when nothing changed.</summary>
        internal static bool SetValue(SerializedNode node, object value, bool force = false)
        {
            if (node.ReadOnly) return false;
            switch (node.Kind)
            {
                case SerializedNodeKind.Component:
                {
                    var whole = GetValue(node.Parent);
                    if (!force && ValueEquals(node.Component.Get(whole), value)) return false;
                    bool parentReplaced = node.Parent.Replaced;
                    bool changed = SetValue(node.Parent, node.Component.With(whole, value), force);
                    node.Parent.Replaced = parentReplaced;
                    if (changed) MarkReplaced(node);
                    return changed;
                }
                case SerializedNodeKind.ArraySize:
                    return Resize(node.Parent.Parent, Convert.ToInt32(value, CultureInfo.InvariantCulture));
                case SerializedNodeKind.Leaf:
                    if (!force && ValueEquals(node.Value, value)) return false;
                    node.Value = CopyLeaf(value, node.Shape);
                    if (node.Shape == Shape.String && (node.TypeTree || Compat.SerializedPropertyArrayMeasured))
                        node.DeferStringChars();
                    MarkReplaced(node);
                    return true;
                default:
                    return false;
            }
        }

        internal static bool ValueEquals(object a, object b)
        {
            if (a is Object left && b is Object right) return left == right;
            if (a is Object || b is Object) return ReferenceEquals(a, b);
            if (a is AnimationCurve || a is Gradient || a is RectOffset)
            {
                if (a is RectOffset ra && b is RectOffset rb)
                    return ra.left == rb.left && ra.right == rb.right && ra.top == rb.top && ra.bottom == rb.bottom;
                return a.Equals(b);
            }
            return Equals(a, b);
        }

        /// <summary>Replaces the subtree of a composite, array or managed reference with the data of
        /// <paramref name="value"/> (boxedValue, managedReferenceValue).</summary>
        internal static void Assign(SerializedNode node, object value, bool callbacks)
        {
            var ctx = new BuildContext { Callbacks = callbacks };
            var fresh = Make(node.Parent, node.Name, node.Index, node.ClrType, node.Shape, node.ElementType, node.ElementShape, value, ctx, Nesting(node));
            node.Children = fresh.Children;
            foreach (var child in node.Children) child.Parent = node;
            if (node.Kind == SerializedNodeKind.ManagedReference)
            {
                node.Value = fresh.Value;
                node.TypeName = fresh.TypeName;
            }
            if (node.Kind == SerializedNodeKind.Array && node.ElementTypeName != null)
            {
                var container = node.ArrayContainer;
                if (container != null)
                    for (int i = 1; i < container.Children.Count; i++)
                        container.Children[i].TypeName = node.ElementTypeName;
            }
            if (Compat.SerializedPropertyArrayMeasured && node.Hidden) PropagateHidden(node);
            MarkReplaced(node);
            node.EditPath = null;
        }

        static int Nesting(SerializedNode node)
        {
            int nesting = 0;
            for (var n = node.Parent; n != null && n.Kind != SerializedNodeKind.Root; n = n.Parent)
                if (n.Kind == SerializedNodeKind.Composite || n.Kind == SerializedNodeKind.ManagedReference || n.Kind == SerializedNodeKind.Array) nesting++;
            return nesting;
        }

        /// <summary>Copies the data of <paramref name="source"/> (another SerializedObject's
        /// property at the same path) into <paramref name="target"/>.</summary>
        internal static bool CopyData(SerializedNode target, SerializedNode source)
        {
            if (target.Kind != source.Kind || target.ReadOnly) return false;
            switch (target.Kind)
            {
                case SerializedNodeKind.Leaf:
                case SerializedNodeKind.Component:
                case SerializedNodeKind.ArraySize:
                    if (target.ClrType != source.ClrType) return false;
                    return SetValue(target, GetValue(source));
                case SerializedNodeKind.Root:
                    return false;
            }
            if (target.ClrType != source.ClrType) return false;
            var children = new List<SerializedNode>();
            foreach (var child in source.Children) children.Add(Clone(child, target));
            target.Children = children;
            if (target.Kind == SerializedNodeKind.ManagedReference)
            {
                target.Value = source.Value;
                target.TypeName = source.TypeName;
            }
            RePath(target, target.Path);
            MarkReplaced(target);
            target.EditPath = null;
            if (target.Kind == SerializedNodeKind.ArrayContainer && target.Parent?.Kind == SerializedNodeKind.Array)
            {
                MarkReplaced(target.Parent);
                target.Parent.EditPath = null;
            }
            return true;
        }

        /// <summary>A multi-object edit for another target: the values that changed in
        /// <paramref name="source"/> (the first target's tree) set at the same paths of
        /// <paramref name="target"/>, that target's own tree, which keeps the rest (Unity 6000.0.71f1,
        /// tests/projects/gameinterop mat.multi.*). A replaced subtree, or an array whose size the
        /// edit changed, is copied whole (not measured); otherwise an array's elements are matched
        /// by index, as far as both have them.</summary>
        internal static void CopyChanged(SerializedNode source, SerializedNode target)
        {
            if (!source.Dirty || target == null || target.Kind != source.Kind) return;
            switch (source.Kind)
            {
                case SerializedNodeKind.Leaf:
                case SerializedNodeKind.Component:
                    if (source.Replaced || IsAtomicLeaf(source) || source.Children.Count == 0)
                    {
                        if (target.ClrType == source.ClrType && !target.ReadOnly) SetValue(target, GetValue(source));
                        return;
                    }
                    break;
                case SerializedNodeKind.ArraySize:
                    if (target.ClrType == source.ClrType && !target.ReadOnly) SetValue(target, GetValue(source));
                    return;
            }
            if (source.Replaced)
            {
                CopyData(target, source);
                return;
            }
            if (source.Kind == SerializedNodeKind.Array && IsResized(source)) Resize(target, source.ArrayCount);
            for (int i = 0; i < source.Children.Count && i < target.Children.Count; i++)
                CopyChanged(source.Children[i], target.Children[i]);
        }

        static void MarkDirty(SerializedNode node)
        {
            for (var n = node; n != null; n = n.Parent) n.Dirty = true;
        }

        static void MarkReplaced(SerializedNode node)
        {
            node.Replaced = true;
            MarkDirty(node);
        }

        internal static void ClearDirty(SerializedNode node)
        {
            if (!node.Dirty && !node.Replaced) return;
            node.Dirty = false;
            node.Replaced = false;
            node.EditPath = null;
            if (node.PendingStringChars) return;
            if (node.PendingTypeTreeChildren)
            {
                var slots = node.LazyTypeTreeSlots;
                if (slots != null)
                {
                    for (int i = 0; i < slots.Length; i++)
                        if (slots[i] != null) ClearDirty(slots[i]);
                }
                return;
            }
            foreach (var child in node.Children) ClearDirty(child);
        }

        internal static bool DataEquals(SerializedNode a, SerializedNode b)
        {
            if (a == null || b == null) return a == b;
            if (a.Kind == SerializedNodeKind.Leaf || a.Kind == SerializedNodeKind.Component || a.Kind == SerializedNodeKind.ArraySize)
                return (b.Kind == SerializedNodeKind.Leaf || b.Kind == SerializedNodeKind.Component || b.Kind == SerializedNodeKind.ArraySize)
                       && a.ClrType == b.ClrType && ValueEquals(GetValue(a), GetValue(b));
            if (a.Kind != b.Kind || a.ClrType != b.ClrType || a.Children.Count != b.Children.Count) return false;
            if (a.Kind == SerializedNodeKind.ManagedReference && a.Value?.GetType() != b.Value?.GetType()) return false;
            for (int i = 0; i < a.Children.Count; i++)
                if (!DataEquals(a.Children[i], b.Children[i])) return false;
            return true;
        }

        internal static uint ContentHash(SerializedNode node)
        {
            var hash = new HashCode();
            AddHash(ref hash, node);
            return unchecked((uint)hash.ToHashCode());
        }

        static void AddHash(ref HashCode hash, SerializedNode node)
        {
            hash.Add((int)node.Kind);
            if (node.Kind == SerializedNodeKind.Leaf || node.Kind == SerializedNodeKind.Component || node.Kind == SerializedNodeKind.ArraySize)
            {
                // A value with parts (vectors, rects, bounds, colours, quaternions, Hash128...)
                // hashes part by part: their own hash codes combine fields with XOR, so swapped
                // or shifted values (a RectInt's width and height) would collide.
                var value = GetValue(node);
                if (HasParts(node))
                {
                    AddPartsHash(ref hash, node, value);
                    return;
                }
                if (value is Object o) hash.Add(o is null ? 0 : o.GetInstanceID());
                else if (value is AnimationCurve curve)
                {
                    hash.Add((int)curve.preWrapMode);
                    hash.Add((int)curve.postWrapMode);
                    int keyCount = curve.length;
                    hash.Add(keyCount);
                    for (int i = 0; i < keyCount; i++)
                    {
                        var k = curve[i];
                        hash.Add(k.time);
                        hash.Add(k.value);
                        hash.Add(k.inTangent);
                        hash.Add(k.outTangent);
                        hash.Add((int)k.weightedMode);
                        hash.Add(k.inWeight);
                        hash.Add(k.outWeight);
                        hash.Add(k.tangentModeInternal);
                    }
                }
                else if (value is Gradient gradient)
                {
                    hash.Add((int)gradient.mode);
                    hash.Add((int)gradient.colorSpace);
                    int colorCount = gradient.ColorKeyCount;
                    hash.Add(colorCount);
                    for (int i = 0; i < colorCount; i++)
                    {
                        var ck = gradient.ColorKeyAt(i);
                        hash.Add(ck.color.r);
                        hash.Add(ck.color.g);
                        hash.Add(ck.color.b);
                        hash.Add(ck.color.a);
                        hash.Add(ck.time);
                    }
                    int alphaCount = gradient.AlphaKeyCount;
                    hash.Add(alphaCount);
                    for (int i = 0; i < alphaCount; i++)
                    {
                        var ak = gradient.AlphaKeyAt(i);
                        hash.Add(ak.alpha);
                        hash.Add(ak.time);
                    }
                }
                else if (value != null) hash.Add(value);
                return;
            }
            foreach (var child in node.Children)
                if (child.Kind != SerializedNodeKind.Component) AddHash(ref hash, child);
        }

        static bool HasParts(SerializedNode node) =>
            !IsAtomicLeaf(node) && node.Children.Count > 0 && node.Children[0].Kind == SerializedNodeKind.Component;

        // The parts of a value, read from the value once, recursively for parts with parts.
        static void AddPartsHash(ref HashCode hash, SerializedNode node, object value)
        {
            foreach (var part in node.Children)
            {
                hash.Add((int)part.Kind);
                var partValue = part.Component.Get(value);
                if (HasParts(part)) AddPartsHash(ref hash, part, partValue);
                else if (partValue != null) hash.Add(partValue);
            }
        }

        // ---------------------------------------------------------------- arrays

        internal static bool InsertElement(SerializedNode array, int index)
        {
            if (array.FixedSize) return false;
            int count = array.ArrayCount;
            if (index < 0 || index > count)
            {
                Debug.LogError($"Index {index} is out of range of array '{array.Path}' (size {count}).");
                return false;
            }
            var container = array.ArrayContainer;
            SerializedNode element;
            var source = index < count ? array.Element(index) : count > 0 ? array.Element(count - 1) : null;
            if (source != null) element = Clone(source, container);
            else if (array.TypeTree) element = TypeTreeSerialized.NewElement(array, index);
            else
            {
                element = Make(container, "data", index, array.ElementType, array.ElementShape, null, Shape.Unsupported, null,
                               new BuildContext { Zero = true }, Nesting(array) + 1);
                if (array.ElementTypeName != null) element.TypeName = array.ElementTypeName;
            }
            if (Compat.SerializedPropertyArrayMeasured && array.Hidden) PropagateHidden(element);
            element.Index = index;
            container.Children.Insert(index + 1, element);
            Reindex(container);
            MarkReplaced(array);
            array.EditPath = array.Path + ".Array";
            return true;
        }

        internal static bool DeleteElement(SerializedNode array, int index)
        {
            if (array.FixedSize) return false;
            int count = array.ArrayCount;
            if (index < 0 || index >= count)
            {
                Debug.LogError($"Index {index} is out of range of array '{array.Path}' (size {count}).");
                return false;
            }
            var container = array.ArrayContainer;
            container.Children.RemoveAt(index + 1);
            Reindex(container);
            MarkReplaced(array);
            array.EditPath = array.Path + (index == count - 1 ? ".Array.size" : ".Array");
            return true;
        }

        internal static bool MoveElement(SerializedNode array, int src, int dst)
        {
            if (array.FixedOrder) return false;
            int count = array.ArrayCount;
            if (src < 0 || src >= count || dst < 0 || dst >= count) return false;
            if (src == dst) return true;
            var container = array.ArrayContainer;
            var element = container.Children[src + 1];
            container.Children.RemoveAt(src + 1);
            container.Children.Insert(dst + 1, element);
            Reindex(container);
            MarkReplaced(array);
            array.EditPath = array.Path;
            return true;
        }

        internal static bool Resize(SerializedNode array, int size)
        {
            if (array.FixedSize) return false;
            if (size < 0)
            {
                Debug.LogError($"Array size {size} of '{array.Path}' is negative.");
                return false;
            }
            int count = array.ArrayCount;
            if (size == count) return false;
            var container = array.ArrayContainer;
            bool wasReplaced = array.Replaced;
            if (size < count)
            {
                container.Children.RemoveRange(size + 1, count - size);
                Reindex(container);
            }
            else
            {
                string editPath = array.EditPath;
                while (array.ArrayCount < size) InsertElement(array, array.ArrayCount);
                array.Replaced = wasReplaced;
                array.EditPath = editPath;
            }
            MarkResized(array);
            return true;
        }

        /// <summary>Resizes an array of a multi-object edit. The first target's array changes now; each
        /// other target's array is resized when the edit is applied (<see cref="CopyChanged"/>),
        /// keeping its own elements, so the edit counts as a change when only another target's size
        /// differs.</summary>
        internal static bool Resize(SerializedNode array, int size, SerializedNode[] otherRoots)
        {
            if (Resize(array, size)) return true;
            if (array.FixedSize || size < 0 || otherRoots == null) return false;
            foreach (var root in otherRoots)
            {
                var other = root == null ? null : Find(root, array.Path);
                if (other != null && other.Kind == SerializedNodeKind.Array && other.ArrayCount != size)
                {
                    MarkResized(array);
                    return true;
                }
            }
            return false;
        }

        // An array's size node, the first child of its container, is dirty when an edit resized it.
        static void MarkResized(SerializedNode array) => MarkDirty(array.ArrayContainer.Children[0]);

        internal static bool IsResized(SerializedNode array)
        {
            var container = array.ArrayContainer;
            return container.Children.Count > 0 && container.Children[0].Kind == SerializedNodeKind.ArraySize
                && container.Children[0].Dirty;
        }

        static void Reindex(SerializedNode container)
        {
            for (int i = 0; i < container.Children.Count; i++)
            {
                var child = container.Children[i];
                child.SiblingIndex = i;
                if (i == 0) continue;
                child.Index = i - 1;
                var path = ChildPath(container, child);
                if (child.Path != path) RePath(child, path);
            }
        }

        static void RePath(SerializedNode node, string path)
        {
            node.Path = path;
            if (node.PendingStringChars) return;
            for (int i = 0; i < node.Children.Count; i++)
            {
                var child = node.Children[i];
                child.SiblingIndex = i;
                RePath(child, ChildPath(node, child));
            }
        }

        /// <summary>A copy of a subtree (duplicated array elements, copied properties): class
        /// instances are created afresh when written back; managed references stay shared, as when
        /// Unity duplicates them.</summary>
        static SerializedNode Clone(SerializedNode node, SerializedNode parent)
        {
            var copy = node.ShallowCopy();
            copy.Parent = parent;
            copy.Dirty = false;
            copy.Replaced = false;
            copy.EditPath = null;
            if (copy.Kind == SerializedNodeKind.Composite) copy.Value = null;
            else if (copy.Kind == SerializedNodeKind.Leaf) copy.Value = CopyLeaf(node.Value, node.Shape);
            if (node.PendingStringChars)
            {
                copy.Children = new List<SerializedNode>();
                copy.PendingStringChars = true;
            }
            else
            {
                copy.Children = new List<SerializedNode>(node.Children.Count);
                foreach (var child in node.Children) copy.Children.Add(Clone(child, copy));
            }
            return copy;
        }

        // ---------------------------------------------------------------- writing back

        /// <summary>Writes the buffered changes into an object. <paramref name="primary"/> is the
        /// object the buffer was read from (its class instances are reused).</summary>
        internal static void Apply(SerializedNode root, Object target, bool primary)
        {
            foreach (var child in root.Children)
            {
                if (!child.Dirty || child.ReadOnly || child.Accessor == null) continue;
                try
                {
                    child.Accessor.Set(target, ApplyNode(child, child.Accessor.Get(target), primary));
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                }
            }
        }

        static void ApplyChildren(SerializedNode node, object container, bool primary)
        {
            foreach (var child in node.Children)
            {
                if (!child.Dirty || child.ReadOnly || child.Accessor == null) continue;
                child.Accessor.Set(container, ApplyNode(child, child.Accessor.Get(container), primary));
            }
        }

        // A component edit changes that component on each target, retaining its other values.
        static object ApplyComponents(SerializedNode node, object live)
        {
            foreach (var child in node.Children)
            {
                if (!child.Dirty || child.Component == null) continue;
                object part = child.Replaced ? CopyLeaf(GetValue(child), child.Shape)
                    : ApplyComponents(child, child.Component.Get(live));
                live = child.Component.With(live, part);
            }
            return live;
        }

        static object ApplyNode(SerializedNode node, object live, bool primary)
        {
            if (node.Replaced) return Build(node, live, primary);
            switch (node.Kind)
            {
                case SerializedNodeKind.Leaf:
                    return IsAtomicLeaf(node) || node.Children.Count == 0 || live == null
                        ? CopyLeaf(node.Value, node.Shape) : ApplyComponents(node, live);
                case SerializedNodeKind.Composite:
                    if (live == null) return Build(node, null, primary);
                    ApplyChildren(node, live, primary);
                    AfterDeserialize(live);
                    return live;
                case SerializedNodeKind.ManagedReference:
                    if (live == null || live.GetType() != node.Value?.GetType()) return Build(node, null, primary);
                    ApplyChildren(node, live, primary);
                    AfterDeserialize(live);
                    return live;
                case SerializedNodeKind.Array:
                {
                    int count = node.ArrayCount;
                    if (!(live is IList list) || (primary && list.Count != count)) return Build(node, live, primary);
                    if (list.Count != count)
                    {
                        // Another target of a multi-object resize keeps its own elements; what is
                        // added duplicates its own last element. Either takes the values the edit
                        // set in it.
                        IList resized = NewList(node, count);
                        for (int i = 0; i < count; i++)
                        {
                            var element = node.Element(i);
                            object value = i < list.Count ? list[i] : DuplicateLastElement(node, list);
                            if (element.Dirty) value = ApplyNode(element, value, primary);
                            if (node.ClrType.IsArray) resized[i] = value;
                            else resized.Add(value);
                        }
                        return resized;
                    }
                    for (int i = 0; i < count; i++)
                    {
                        var element = node.Element(i);
                        if (element.Dirty) list[i] = ApplyNode(element, list[i], primary);
                    }
                    return list;
                }
                default:
                    return live;
            }
        }

        /// <summary>The value a subtree describes, written whole (into <paramref name="existing"/> when given).</summary>
        internal static object Build(SerializedNode node, object existing, bool primary)
        {
            switch (node.Kind)
            {
                case SerializedNodeKind.Leaf:
                    return CopyLeaf(node.Value, node.Shape);
                case SerializedNodeKind.Component:
                case SerializedNodeKind.ArraySize:
                    return GetValue(node);
                case SerializedNodeKind.Composite:
                {
                    var type = node.ClrType;
                    object instance = type.IsValueType
                        ? existing ?? Activator.CreateInstance(type)
                        : existing ?? (primary ? node.Value : null) ?? SerializationRules.Create(type);
                    WriteAll(node, instance, primary);
                    if (primary && !type.IsValueType) node.Value = instance;
                    AfterDeserialize(instance);
                    return instance;
                }
                case SerializedNodeKind.ManagedReference:
                {
                    if (node.Value == null) return null;
                    var instance = primary ? node.Value : SerializationRules.Create(node.Value.GetType());
                    WriteAll(node, instance, primary);
                    AfterDeserialize(instance);
                    return instance;
                }
                case SerializedNodeKind.Array:
                {
                    int count = node.ArrayCount;
                    IList result = NewList(node, count);
                    for (int i = 0; i < count; i++)
                    {
                        var value = Build(node.Element(i), null, primary);
                        if (node.ClrType.IsArray) result[i] = value;
                        else result.Add(value);
                    }
                    return result;
                }
                default:
                    return existing;
            }
        }

        /// <summary>An element added to another target's array: a copy of that target's last
        /// element made as <see cref="InsertElement"/> duplicates one (its own class instances, a
        /// managed reference shared), or a default element when the array was empty.</summary>
        static object DuplicateLastElement(SerializedNode array, IList list)
        {
            var last = list.Count > 0 ? list[list.Count - 1] : null;
            if (array.ElementShape == Shape.ManagedReference) return last;
            var element = Make(array.ArrayContainer, "data", list.Count, array.ElementType, array.ElementShape, null,
                               Shape.Unsupported, last, new BuildContext { Zero = last == null }, Nesting(array) + 1);
            return Build(element, null, primary: false);
        }

        static IList NewList(SerializedNode array, int count) => array.ClrType.IsArray
            ? System.Array.CreateInstance(array.ElementType, count)
            : (IList)Activator.CreateInstance(array.ClrType, count);

        static void WriteAll(SerializedNode node, object instance, bool primary)
        {
            foreach (var child in node.Children)
            {
                if (child.ReadOnly || child.Accessor == null) continue;
                child.Accessor.Set(instance, Build(child, child.Accessor.Get(instance), primary));
            }
        }

        static void AfterDeserialize(object instance)
        {
            if (!(instance is ISerializationCallbackReceiver receiver)) return;
            try { receiver.OnAfterDeserialize(); }
            catch (Exception e) { Debug.LogException(e); }
        }

        // ---------------------------------------------------------------- managed references

        static readonly ConditionalWeakTable<object, object> s_ReferenceIds = new ConditionalWeakTable<object, object>();
        static long s_NextReferenceId = 1000;

        /// <summary>Unity's "no reference" id.</summary>
        internal const long NullReferenceId = -2;

        internal static long ReferenceId(object value)
        {
            if (value == null) return NullReferenceId;
            lock (s_ReferenceIds)
                return (long)s_ReferenceIds.GetValue(value, _ => s_NextReferenceId++);
        }

        internal static object FindReference(SerializedNode root, long id)
        {
            if (root.Kind == SerializedNodeKind.ManagedReference && root.Value != null && ReferenceId(root.Value) == id) return root.Value;
            if (root.PendingStringChars) return null;
            foreach (var child in root.Children)
            {
                var found = FindReference(child, id);
                if (found != null) return found;
            }
            return null;
        }

        /// <summary>`Assembly Namespace.Class` (nested classes `Outer/Inner`, closed generic
        /// arguments formatted as in YAML RefIds), as Unity names a managed reference type
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/scenesave generic-refs-ext).</summary>
        internal static string ManagedTypeName(Type type, string propertyName = "SerializedProperty.managedReferenceFullTypename")
        {
            if (type == null) return "";
            if (!type.ContainsGenericParameters && !type.HasElementType)
            {
                if (ManagedReferenceIds.TryTypeParts(type, out var cls, out var ns, out var asm))
                    return asm + " " + (ns.Length == 0 ? cls : ns + "." + cls);
                Stubs.Ignored(propertyName,
                    $"falls back to .NET type name for '{type.FullName ?? type.Name}' because its Mono or Unity module assembly is not known");
            }
            else
            {
                Stubs.Ignored(propertyName,
                    $"falls back to .NET type name for element or open generic type '{type.FullName ?? type.Name}'");
            }
            return type.Assembly.GetName().Name + " " + (type.FullName ?? type.Name).Replace('+', '/');
        }
    }
}
