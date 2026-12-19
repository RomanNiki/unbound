using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.UIElements;
using Unbound.Runtime;
using Object = UnityEngine.Object;

// How UXML attribute text becomes the values of custom controls, and how the builder finds those
// controls: [UxmlElement] types by their class name or custom name, UxmlFactory types by the name
// their factory reports, and UxmlAttributeConverter types for values of the game's own types.
//
// Documented (Unity 6000.0 Manual "Create a custom control", "Define UXML attributes for built-in
// types", "Define custom control attributes for complex data types", "Customize UXML attributes";
// Scripting API UxmlElementAttribute, UxmlAttributeAttribute, UxmlAttributeConverter<T>):
//   - an attribute's default name splits the member name at its uppercase characters into
//     lowercase words joined by hyphens (myIntValue -> my-int-value);
//   - [UxmlAttribute("name", "old-name")] gives a custom name and obsolete names still read;
//   - an attribute declared again under the same UXML name in a derived class takes precedence;
//   - [UxmlElement("Name")] elements are found under the custom name and under the class name, in
//     the class's namespace;
//   - built-in value types (bool, byte, sbyte, char, string, short, ushort, int, uint, long, ulong,
//     enums, float, double, Type with UxmlTypeReference, Color, Hash128, Length, Bounds, BoundsInt,
//     Rect, RectInt, Vector2/2Int/3/3Int/4, Gradient, AnimationCurve, ToggleButtonGroupState),
//     assets by url, List<T> with comma-separated items, and other types through a
//     UxmlAttributeConverter<T>; without one the documented error is reported.
// Measured in the Unity 6000.0.71f1 Editor (tests/projects/uxmlattributes): a [UxmlAttribute]
// value that does not convert silently takes its type's default (0, false, the enum's zero value,
// a zero vector, an empty item in a list) and an unreadable colour is white; colours take HTML
// forms (#RGB, #RRGGBB, #RRGGBBAA, names such as red, not rgb()); numbers allow surrounding spaces,
// exponents and a sign; enum names ignore case and numbers are read; the current name wins over an
// obsolete one. Asset references (absolute, relative or project://database urls) resolve to the
// referenced object when it is of the member's type, else to the first object of that type in the
// same file; an object of another type throws on assignment (logged, the member keeps its value);
// an empty or unresolved url logs the warnings ReportUrl writes, once per document element. A
// UxmlTypeReference type outside its base logs an error and an unknown type a TypeLoadException.
// Unbound's choices: the text forms of vectors, rects and bounds (comma-separated components),
// arrays read like lists, items not trimmed. Length, Gradient, AnimationCurve and
// ToggleButtonGroupState values are not read yet and fail loudly; a game converter's failure is
// reported. Measured: Background and List<Background> members (without a game converter) are
// not read from UXML at all, their urls not checked (Background arrays follow, unmeasured).

namespace Unbound.UIElements
{
    /// <summary>The attribute values of one UXML element, as a UxmlTraits class reads them.</summary>
    internal sealed class UxmlNodeAttributes : IUxmlAttributes
    {
        readonly UxmlNode m_Node;

        internal UxmlNodeAttributes(UxmlNode node) => m_Node = node;

        public bool TryGetAttributeValue(string attributeName, out string value)
        {
            value = attributeName == null ? null : m_Node.Attr(attributeName);
            return value != null;
        }
    }

    /// <summary>A [UxmlAttribute] field or property of a custom control.</summary>
    internal sealed class UxmlMember
    {
        internal MemberInfo Info;
        internal Type ValueType;
        internal string UxmlName;
        internal string[] ObsoleteNames;
        /// <summary>Why the member cannot be read from UXML, or null.</summary>
        internal string Problem;

        internal void Set(object target, object value)
        {
            if (Info is FieldInfo field) field.SetValue(target, value);
            else ((PropertyInfo)Info).SetValue(target, value);
        }
    }

    /// <summary>The [UxmlAttribute] members of a custom control type, by UXML name.</summary>
    internal sealed class UxmlMembers
    {
        internal readonly Dictionary<string, UxmlMember> ByName = new Dictionary<string, UxmlMember>(StringComparer.Ordinal);
        internal readonly Dictionary<string, UxmlMember> ByObsoleteName = new Dictionary<string, UxmlMember>(StringComparer.Ordinal);

        internal static UxmlMembers Build(Type type)
        {
            var members = new UxmlMembers();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            // Most derived first: a redeclared UXML name takes precedence over the base's.
            for (var t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                foreach (var member in t.GetMembers(flags))
                {
                    if (!(member is FieldInfo) && !(member is PropertyInfo)) continue;
                    var attribute = member.GetCustomAttribute<UxmlAttributeAttribute>(false);
                    if (attribute == null) continue;
                    var uxmlName = string.IsNullOrEmpty(attribute.name) ? UxmlAttributeValues.DefaultAttributeName(member.Name) : attribute.name;
                    if (members.ByName.ContainsKey(uxmlName)) continue;
                    var entry = new UxmlMember
                    {
                        Info = member,
                        ValueType = member is FieldInfo f ? f.FieldType : ((PropertyInfo)member).PropertyType,
                        UxmlName = uxmlName,
                        ObsoleteNames = attribute.obsoleteNames ?? Array.Empty<string>(),
                    };
                    if (member is PropertyInfo p && (p.GetSetMethod(true) == null || p.GetIndexParameters().Length > 0))
                        entry.Problem = $"[UxmlElement] '{type.Name}' has a [UxmlAttribute] '{member.Name}' without a set accessor; Unbound cannot apply it.";
                    else if (member is FieldInfo { IsInitOnly: true })
                        entry.Problem = $"[UxmlElement] '{type.Name}' has a [UxmlAttribute] '{member.Name}' that is readonly; Unbound cannot apply it.";
                    else
                        entry.Problem = UxmlAttributeValues.Problem(entry.ValueType, type.Name, member.Name);
                    if (entry.Problem != null) Debug.LogError(entry.Problem);
                    members.ByName[uxmlName] = entry;
                    members.ByObsoleteName.Remove(uxmlName);
                    foreach (var obsolete in entry.ObsoleteNames)
                        if (!string.IsNullOrEmpty(obsolete) && !members.ByName.ContainsKey(obsolete) && !members.ByObsoleteName.ContainsKey(obsolete))
                            members.ByObsoleteName[obsolete] = entry;
                }
            }
            return members;
        }
    }

    /// <summary>The custom controls, factories and converters of the loaded game assemblies (those
    /// other than Unbound's own), indexed on first use and again after another assembly loads.</summary>
    internal static class UxmlTypeIndex
    {
        static int s_Loads;
        static int s_IndexedLoads = -1;
        static Dictionary<string, List<Type>> s_ElementNames;
        static Dictionary<string, List<IUxmlFactory>> s_Factories;
        static Dictionary<Type, Type> s_Converters;
        static Dictionary<Type, Type> s_GenericConverters;
        static readonly Dictionary<Type, UxmlMembers> s_Members = new Dictionary<Type, UxmlMembers>();
        static readonly Dictionary<Type, object> s_ConverterInstances = new Dictionary<Type, object>();

        internal static void ClearDomainCaches()
        {
            s_IndexedLoads = -1;
            s_ElementNames = null;
            s_Factories = null;
            s_Converters = null;
            s_GenericConverters = null;
            s_Members.Clear();
            s_ConverterInstances.Clear();
        }

        static UxmlTypeIndex()
        {
            // Only assemblies the index scans make it stale.
            AppDomain.CurrentDomain.AssemblyLoad += (_, e) =>
            {
                if (IsGameAssembly(e.LoadedAssembly)) Interlocked.Increment(ref s_Loads);
            };
        }

        internal static bool IsEngineType(Type type) => Unbound.Runtime.EditorHooks.IsEngineOrEditorAssembly(type.Assembly);

        static void Refresh()
        {
            int loads = Volatile.Read(ref s_Loads);
            if (loads == s_IndexedLoads) return;
            s_IndexedLoads = loads;
            s_ElementNames = new Dictionary<string, List<Type>>(StringComparer.Ordinal);
            s_Factories = new Dictionary<string, List<IUxmlFactory>>(StringComparer.Ordinal);
            s_Converters = new Dictionary<Type, Type>();
            s_GenericConverters = new Dictionary<Type, Type>();
            s_Members.Clear();
            s_ConverterInstances.Clear();
            var factoryTypes = new List<Type>();
            foreach (var type in GameTypes())
            {
                // A type that cannot be inspected (an attribute or base type that does not load) is
                // reported and skipped; the rest of the index is still built.
                try
                {
                    IndexType(type, factoryTypes);
                }
                catch (Exception e)
                {
                    Debug.LogError($"UXML: Unbound skips the game type '{type.FullName}' when indexing custom controls: {e.Message}");
                }
            }
            // Factories are constructed only after the scan: their constructors run game code.
            foreach (var type in factoryTypes)
            {
                if (type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) == null) continue;
                try
                {
                    var factory = (IUxmlFactory)Activator.CreateInstance(type, true);
                    var name = factory.uxmlQualifiedName;
                    if (!string.IsNullOrEmpty(name)) Add(s_Factories, name, factory);
                }
                catch (Exception e)
                {
                    Debug.LogException(e is TargetInvocationException { InnerException: { } inner } ? inner : e);
                }
            }
        }

        static void IndexType(Type type, List<Type> factoryTypes)
        {
            if (!type.IsClass) return;
            if (typeof(VisualElement).IsAssignableFrom(type))
            {
                var element = type.GetCustomAttribute<UxmlElementAttribute>(false);
                if (element != null && !string.IsNullOrEmpty(element.name))
                    Add(s_ElementNames, Qualified(type.Namespace, element.name), type);
            }
            if (type.IsAbstract || type.ContainsGenericParameters && !type.IsGenericTypeDefinition) return;
            if (!type.IsGenericTypeDefinition && typeof(IUxmlFactory).IsAssignableFrom(type)) factoryTypes.Add(type);
            var converterBase = ConverterBase(type);
            if (converterBase != null) AddConverter(type, converterBase.GetGenericArguments()[0]);
        }

        static void Add<T>(Dictionary<string, List<T>> map, string key, T value)
        {
            if (!map.TryGetValue(key, out var list)) map[key] = list = new List<T>();
            list.Add(value);
        }

        internal static string Qualified(string ns, string name) => string.IsNullOrEmpty(ns) ? name : ns + "." + name;

        /// <summary>The assemblies the index scans: those other than Unbound's own, the framework's and
        /// dynamic ones.</summary>
        static bool IsGameAssembly(Assembly assembly)
        {
            if (assembly == null || EditorHooks.IsEngineOrEditorAssembly(assembly) || assembly.IsDynamic) return false;
            var name = assembly.GetName().Name ?? "";
            return !(name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("Microsoft.", StringComparison.Ordinal)
                || name == "System" || name == "mscorlib" || name == "netstandard");
        }

        static IEnumerable<Type> GameTypes()
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (!IsGameAssembly(assembly) || GameDomain.IsStaleCollectible(assembly)) continue;
                Type[] types;
                try
                {
                    types = assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException e)
                {
                    Debug.LogWarning($"UXML: {e.LoaderExceptions?.Length ?? 0} type(s) of '{assembly.GetName().Name}' do not load; Unbound indexes its other custom controls only.");
                    types = e.Types;
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"UXML: Unbound cannot read the types of '{assembly.GetName().Name}' and indexes none of its custom controls: {e.Message}");
                    continue;
                }
                foreach (var type in types)
                    if (type != null) yield return type;
            }
        }

        static Type ConverterBase(Type type)
        {
            var def = EditorHooks.Current.UxmlAttributeConverterGenericDefinition;
            if (def == null) return null;
            for (var t = type.BaseType; t != null; t = t.BaseType)
                if (t.IsGenericType && t.GetGenericTypeDefinition() == def) return t;
            return null;
        }

        static void AddConverter(Type converter, Type target)
        {
            if (converter.IsGenericTypeDefinition)
            {
                // A generic converter serves the constructed types of its generic target when its
                // type parameters are the target's type arguments, in order.
                if (!target.IsGenericType) return;
                var parameters = converter.GetGenericArguments();
                var arguments = target.GetGenericArguments();
                if (parameters.Length != arguments.Length) return;
                for (int i = 0; i < parameters.Length; i++)
                    if (arguments[i] != parameters[i]) return;
                var definition = target.GetGenericTypeDefinition();
                if (!s_GenericConverters.TryAdd(definition, converter))
                    Debug.LogWarning($"UXML: both {s_GenericConverters[definition].FullName} and {converter.FullName} convert {definition.Name}; Unbound uses the first.");
                return;
            }
            if (target.ContainsGenericParameters) return;
            if (!s_Converters.TryAdd(target, converter))
                Debug.LogWarning($"UXML: both {s_Converters[target].FullName} and {converter.FullName} convert {target.Name}; Unbound uses the first.");
        }

        /// <summary>The game type whose [UxmlElement] custom name is <paramref name="qualifiedName"/>.</summary>
        internal static Type FindCustomName(string qualifiedName, out string error)
        {
            error = null;
            Refresh();
            if (!s_ElementNames.TryGetValue(qualifiedName, out var types)) return null;
            if (types.Count == 1) return types[0];
            var names = new List<string>();
            foreach (var t in types) names.Add(t.AssemblyQualifiedName);
            error = $"UXML element name '{qualifiedName}' is declared by more than one [UxmlElement] ({string.Join("; ", names)}); element names must be unique.";
            return null;
        }

        internal static List<IUxmlFactory> FindFactories(string qualifiedName)
        {
            Refresh();
            return s_Factories.TryGetValue(qualifiedName, out var list) ? list : null;
        }

        internal static UxmlMembers MembersOf(Type type)
        {
            Refresh();
            if (!s_Members.TryGetValue(type, out var members)) s_Members[type] = members = UxmlMembers.Build(type);
            return members;
        }

        /// <summary>The game's converter for values of <paramref name="target"/>, or null.</summary>
        internal static Type ConverterFor(Type target)
        {
            Refresh();
            if (s_Converters.TryGetValue(target, out var converter)) return converter;
            if (target.IsGenericType && !target.ContainsGenericParameters
                && s_GenericConverters.TryGetValue(target.GetGenericTypeDefinition(), out var generic))
            {
                try
                {
                    return generic.MakeGenericType(target.GetGenericArguments());
                }
                catch (ArgumentException)
                {
                    // The target's arguments break the converter's constraints.
                }
            }
            return null;
        }

        internal static bool TryConvert(Type converterType, string text, out object result, out string error)
        {
            result = null;
            error = null;
            bool constructing = true;
            try
            {
                if (!s_ConverterInstances.TryGetValue(converterType, out var instance))
                    s_ConverterInstances[converterType] = instance = Activator.CreateInstance(converterType, true);
                constructing = false;
                result = EditorHooks.Current.InvokeUxmlAttributeConverterFromString(instance, text, default);
                return true;
            }
            catch (Exception e)
            {
                var inner = constructing && e is TargetInvocationException { InnerException: { } x } ? x : e;
                error = $"{converterType.Name}.FromString threw {inner.GetType().Name}: {inner.Message}";
                return false;
            }
        }
    }

    /// <summary>Reading UXML attribute text as typed values.</summary>
    internal static class UxmlAttributeValues
    {
        /// <summary>The documented default: the member name split at its uppercase characters into
        /// lowercase words joined by hyphens. Other characters are kept as they are (Unbound's
        /// reading of names with digits, underscores or runs of capitals).</summary>
        internal static string DefaultAttributeName(string memberName)
        {
            var b = new StringBuilder(memberName.Length + 4);
            for (int i = 0; i < memberName.Length; i++)
            {
                char c = memberName[i];
                if (char.IsUpper(c))
                {
                    if (i > 0) b.Append('-');
                    b.Append(char.ToLowerInvariant(c));
                }
                else
                {
                    b.Append(c);
                }
            }
            return b.ToString();
        }

        /// <summary>Whether a [UxmlAttribute] member of <paramref name="type"/> is left unread: a
        /// Background, or a list of them, without a game converter (measured, Unity 6000.0.71f1,
        /// tests/projects/uxmlattributes).</summary>
        internal static bool IsUnreadBackground(Type type)
        {
            if (UxmlTypeIndex.ConverterFor(type) != null) return false;
            if (type == typeof(Background)) return true;
            return IsList(type, out var element) && element == typeof(Background) && UxmlTypeIndex.ConverterFor(element) == null;
        }

        static bool IsList(Type type, out Type element)
        {
            element = null;
            if (type.IsArray && type.GetArrayRank() == 1) element = type.GetElementType();
            else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)) element = type.GetGenericArguments()[0];
            return element != null;
        }

        static readonly HashSet<Type> s_Scalars = new HashSet<Type>
        {
            typeof(string), typeof(bool), typeof(char), typeof(byte), typeof(sbyte), typeof(short), typeof(ushort),
            typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(Type),
            typeof(Color), typeof(Hash128), typeof(Vector2), typeof(Vector3), typeof(Vector4), typeof(Vector2Int),
            typeof(Vector3Int), typeof(Rect), typeof(RectInt), typeof(Bounds), typeof(BoundsInt),
        };

        /// <summary>Documented built-in types whose UXML text Unbound does not read yet.</summary>
        static bool NotReadYet(Type type) =>
            type == typeof(Length) || type == typeof(Gradient) || type == typeof(AnimationCurve)
            || type.FullName == "UnityEngine.UIElements.ToggleButtonGroupState";

        /// <summary>In standalone players where Editor-only <c>UxmlAttributeConverter&lt;T&gt;</c>
        /// assemblies are not loaded, <c>com.unity.localization</c>'s <c>TableReference</c> and
        /// <c>TableEntryReference</c> UXML attributes (which Unity's Editor UXML importer bakes
        /// ahead of time) are still parsed from raw UXML text.</summary>
        static bool IsStandaloneLocalizationTableRef(Type type) =>
            EditorHooks.Current.UxmlAttributeConverterGenericDefinition == null
            && (type.FullName == "UnityEngine.Localization.Tables.TableReference"
                || type.FullName == "UnityEngine.Localization.Tables.TableEntryReference");

        static readonly Dictionary<Type, (MethodInfo FromString, MethodInfo FromLong)> s_LocalizationTableRefMethods =
            new Dictionary<Type, (MethodInfo, MethodInfo)>();

        static bool TryReadLocalizationTableRef(string text, Type type, out object result, out string error)
        {
            result = null;
            error = null;
            try
            {
                if (!s_LocalizationTableRefMethods.TryGetValue(type, out var methods))
                {
                    const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                    if (type.FullName == "UnityEngine.Localization.Tables.TableReference")
                    {
                        methods = (type.GetMethod("TableReferenceFromString", flags, null, new[] { typeof(string) }, null), null);
                    }
                    else
                    {
                        methods = (
                            type.GetMethod("op_Implicit", flags, null, new[] { typeof(string) }, null),
                            type.GetMethod("op_Implicit", flags, null, new[] { typeof(long) }, null));
                    }
                    s_LocalizationTableRefMethods[type] = methods;
                }

                if (type.FullName == "UnityEngine.Localization.Tables.TableReference")
                {
                    if (methods.FromString == null)
                        return Fail(out error, text, "a valid TableReference");
                    result = methods.FromString.Invoke(null, new object[] { text });
                    return true;
                }

                // TableEntryReference: "Id(<long>)" converts via implicit long operator, otherwise string key.
                if (methods.FromLong != null
                    && text.StartsWith("Id(", StringComparison.OrdinalIgnoreCase)
                    && text.EndsWith(")", StringComparison.Ordinal)
                    && long.TryParse(
                        text.Substring(3, text.Length - 4),
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var keyId))
                {
                    result = methods.FromLong.Invoke(null, new object[] { keyId });
                    return true;
                }
                if (methods.FromString == null)
                    return Fail(out error, text, "a valid TableEntryReference");
                result = methods.FromString.Invoke(null, new object[] { text });
                return true;
            }
            catch (Exception e)
            {
                var inner = e is TargetInvocationException { InnerException: { } x } ? x : e;
                error = $"converting '{text}' to {type.Name} failed ({inner.GetType().Name}: {inner.Message})";
                return false;
            }
        }

        /// <summary>Why values of <paramref name="type"/> cannot be read from UXML, or null.</summary>
        internal static string Problem(Type type, string elementName, string memberName)
        {
            if (UxmlTypeIndex.ConverterFor(type) != null) return null;
            if (IsStandaloneLocalizationTableRef(type)) return null;
            if (s_Scalars.Contains(type) || type.IsEnum || typeof(Object).IsAssignableFrom(type) || type == typeof(Background)) return null;
            if (NotReadYet(type))
                return $"[UxmlElement] '{elementName}' has a [UxmlAttribute] '{memberName}' of type '{type.Name}', which Unbound does not read from UXML yet.";
            if (IsList(type, out var element))
            {
                if (IsList(element, out _))
                    return $"[UxmlElement] '{elementName}' has a [UxmlAttribute] '{memberName}' of type '{type.Name}': Unbound does not read lists of lists from UXML.";
                return Problem(element, elementName, memberName);
            }
            return $"[UxmlElement] '{elementName}' has a [UxmlAttribute] '{memberName}' of an unknown type '{type.Name}'. To fix this error, define a custom UxmlAttributeConverter<{type.Name}>.";
        }

        /// <summary>Reads <paramref name="text"/> as a value of <paramref name="type"/>: through the
        /// game's converter if it has one, else as a built-in type, an asset url or a list.</summary>
        internal static bool TryRead(string text, Type type, MemberInfo member, VisualTreeAsset document, out object result, out string error)
        {
            result = null;
            error = null;
            text ??= "";
            var converter = UxmlTypeIndex.ConverterFor(type);
            if (converter != null) return UxmlTypeIndex.TryConvert(converter, text, out result, out error);
            if (IsStandaloneLocalizationTableRef(type)) return TryReadLocalizationTableRef(text, type, out result, out error);
            if (type == typeof(string))
            {
                result = text;
                return true;
            }
            if (type.IsEnum)
            {
                if (TryEnum(type, text, out result)) return true;
                return Fail(out error, text, $"a {type.Name} value");
            }
            switch (Type.GetTypeCode(type))
            {
                case TypeCode.Boolean:
                    if (bool.TryParse(text, out var b)) { result = b; return true; }
                    return Fail(out error, text, "true or false");
                case TypeCode.Char:
                    if (text.Length == 1) { result = text[0]; return true; }
                    return Fail(out error, text, "a single character");
                case TypeCode.Byte:
                    if (byte.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u8)) { result = u8; return true; }
                    return Fail(out error, text, "a byte");
                case TypeCode.SByte:
                    if (sbyte.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i8)) { result = i8; return true; }
                    return Fail(out error, text, "an sbyte");
                case TypeCode.Int16:
                    if (short.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i16)) { result = i16; return true; }
                    return Fail(out error, text, "a short");
                case TypeCode.UInt16:
                    if (ushort.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u16)) { result = u16; return true; }
                    return Fail(out error, text, "a ushort");
                case TypeCode.Int32:
                    if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i32)) { result = i32; return true; }
                    return Fail(out error, text, "an int");
                case TypeCode.UInt32:
                    if (uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u32)) { result = u32; return true; }
                    return Fail(out error, text, "a uint");
                case TypeCode.Int64:
                    if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i64)) { result = i64; return true; }
                    return Fail(out error, text, "a long");
                case TypeCode.UInt64:
                    if (ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u64)) { result = u64; return true; }
                    return Fail(out error, text, "a ulong");
                case TypeCode.Single:
                    if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var f32)) { result = f32; return true; }
                    return Fail(out error, text, "a float");
                case TypeCode.Double:
                    if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var f64)) { result = f64; return true; }
                    return Fail(out error, text, "a double");
            }
            if (type == typeof(Type))
            {
                var baseType = member?.GetCustomAttribute<UxmlTypeReferenceAttribute>(false)?.baseType;
                return TryReadTypeName(text, baseType, out result, out error);
            }
            if (type == typeof(Color))
            {
                if (ColorUtility.TryParseHtmlString(text.Trim(), out var color)) { result = color; return true; }
                return Fail(out error, text, "an HTML colour (#RGB, #RRGGBB, #RRGGBBAA or a colour name)");
            }
            if (type == typeof(Hash128))
            {
                var hex = text.Trim();
                if (hex.Length == 32 && IsHex(hex)) { result = Hash128.Parse(hex); return true; }
                return Fail(out error, text, "a Hash128 of 32 hexadecimal digits");
            }
            if (type == typeof(Vector2) || type == typeof(Vector3) || type == typeof(Vector4) || type == typeof(Rect) || type == typeof(Bounds))
            {
                int n = type == typeof(Vector2) ? 2 : type == typeof(Vector3) ? 3 : type == typeof(Bounds) ? 6 : 4;
                if (!TryFloats(text, n, out var v)) return Fail(out error, text, $"{n} comma-separated numbers");
                if (type == typeof(Vector2)) result = new Vector2(v[0], v[1]);
                else if (type == typeof(Vector3)) result = new Vector3(v[0], v[1], v[2]);
                else if (type == typeof(Vector4)) result = new Vector4(v[0], v[1], v[2], v[3]);
                else if (type == typeof(Rect)) result = new Rect(v[0], v[1], v[2], v[3]);
                else result = new Bounds(new Vector3(v[0], v[1], v[2]), new Vector3(v[3], v[4], v[5]));
                return true;
            }
            if (type == typeof(Vector2Int) || type == typeof(Vector3Int) || type == typeof(RectInt) || type == typeof(BoundsInt))
            {
                int n = type == typeof(Vector2Int) ? 2 : type == typeof(Vector3Int) ? 3 : type == typeof(RectInt) ? 4 : 6;
                if (!TryInts(text, n, out var v)) return Fail(out error, text, $"{n} comma-separated integers");
                if (type == typeof(Vector2Int)) result = new Vector2Int(v[0], v[1]);
                else if (type == typeof(Vector3Int)) result = new Vector3Int(v[0], v[1], v[2]);
                else if (type == typeof(RectInt)) result = new RectInt(v[0], v[1], v[2], v[3]);
                else result = new BoundsInt(v[0], v[1], v[2], v[3], v[4], v[5]);
                return true;
            }
            // (Background members are not read: IsUnreadBackground; `icon-image` is read by
            // VisualTreeAsset.ApplyImageAttribute.)
            if (typeof(Object).IsAssignableFrom(type))
                return TryReadAsset(text, type, document, out result, out error);
            if (IsList(type, out var element) && !IsList(element, out _))
            {
                var items = new List<object>();
                bool assets = typeof(Object).IsAssignableFrom(element) && UxmlTypeIndex.ConverterFor(element) == null;
                if (text.Length > 0)
                {
                    var parts = text.Split(',');
                    for (int i = 0; i < parts.Length; i++)
                    {
                        object item;
                        string itemError;
                        if (!(assets ? TryReadListAsset(parts[i], element, document, out item, out itemError) : TryRead(parts[i], element, member, document, out item, out itemError)))
                        {
                            error = $"item {i}: {itemError}";
                            return false;
                        }
                        items.Add(item);
                    }
                }
                if (type.IsArray)
                {
                    var array = Array.CreateInstance(element, items.Count);
                    for (int i = 0; i < items.Count; i++) array.SetValue(items[i], i);
                    result = array;
                }
                else
                {
                    var list = (IList)Activator.CreateInstance(type);
                    foreach (var item in items) list.Add(item);
                    result = list;
                }
                return true;
            }
            error = Problem(type, member?.DeclaringType?.Name ?? "?", member?.Name ?? "?") ?? $"Unbound cannot read values of type '{type.Name}' from UXML.";
            return false;
        }

        /// <summary>A [UxmlAttribute] value as Unity converts it: <see cref="TryRead"/>'s, else, for
        /// the measured types, the type's default (white for a colour), item by item for a list.
        /// False with an error for other types and game converters.</summary>
        internal static bool TryReadLenient(string text, Type type, MemberInfo member, VisualTreeAsset document, out object result, out string error)
        {
            error = null;
            // Game converters (unmeasured failures) report what they cannot read.
            if (UxmlTypeIndex.ConverterFor(type) != null) return TryRead(text, type, member, document, out result, out error);
            if (IsList(type, out var element) && !IsList(element, out _) && UxmlTypeIndex.ConverterFor(element) == null && DefaultsWhenUnreadable(element))
            {
                var items = new List<object>();
                if (!string.IsNullOrEmpty(text))
                    foreach (var part in text.Split(','))
                        items.Add(TryRead(part, element, member, document, out var item, out _) ? item : DefaultOf(element));
                result = MakeList(type, element, items);
                return true;
            }
            if (!DefaultsWhenUnreadable(type)) return TryRead(text, type, member, document, out result, out error);
            if (!TryRead(text, type, member, document, out result, out _)) result = DefaultOf(type);
            return true;
        }

        /// <summary>The types whose unreadable values were measured to take the default silently
        /// (bool, int, float, enums, Color, Vector2, Vector3, and lists of them); the others keep
        /// reporting what they cannot read.</summary>
        static bool DefaultsWhenUnreadable(Type type) =>
            type == typeof(bool) || type == typeof(int) || type == typeof(float) || type.IsEnum
            || type == typeof(Color) || type == typeof(Vector2) || type == typeof(Vector3);

        /// <summary>What a value that does not convert becomes (measured: default(T), white for a colour).</summary>
        static object DefaultOf(Type type) =>
            type == typeof(Color) ? Color.white : type.IsValueType ? Activator.CreateInstance(type) : null;

        static object MakeList(Type type, Type element, List<object> items)
        {
            if (type.IsArray)
            {
                var array = Array.CreateInstance(element, items.Count);
                for (int i = 0; i < items.Count; i++) array.SetValue(items[i], i);
                return array;
            }
            var list = (IList)Activator.CreateInstance(type);
            foreach (var item in items) list.Add(item);
            return list;
        }

        internal enum Reference { Empty, Missing, Found, OtherType, Unreadable }

        /// <summary>The object an asset url of <paramref name="document"/> names for a member of
        /// <paramref name="type"/> (measured): the referenced object when it is of the type, else
        /// the first object of the type in the same file; else the referenced object of another
        /// type (<see cref="Reference.OtherType"/>), or nothing.</summary>
        internal static Reference ResolveReference(string text, Type type, VisualTreeAsset document, out Object result) =>
            ResolveReference(text, type, document, out result, out _);

        /// <summary>As above; <see cref="Reference.Unreadable"/> with <paramref name="failure"/> when
        /// the asset database fails on the file (an import error, not a missing file).</summary>
        internal static Reference ResolveReference(string text, Type type, VisualTreeAsset document, out Object result, out string failure)
        {
            failure = null;
            try
            {
                return Resolve(text, type, document, out result);
            }
            catch (Exception e)
            {
                result = null;
                failure = $"the asset at '{text}' could not be loaded ({e.GetType().Name}: {e.Message})";
                return Reference.Unreadable;
            }
        }

        static Reference Resolve(string text, Type type, VisualTreeAsset document, out Object result)
        {
            result = null;
            if (string.IsNullOrWhiteSpace(text)) return Reference.Empty;
            var url = text.Trim();
            var path = AssetPaths.Resolve(document?.m_UaAssetPath, url, out var guid, out var fileId, out var subAsset);
            Object referenced = null;
            string fileGuid = null;
            IEnumerable<Object> all = null;
            // The guid names the file (the path is only its hint), else the path does.
            if (guid != null)
            {
                if (fileId != 0) referenced = AssetDatabaseRuntime.Load(guid, fileId, null);
                all = AssetDatabaseRuntime.LoadAll(guid);
                if (referenced != null || HasAny(all)) fileGuid = guid;
            }
            if (fileGuid == null && !string.IsNullOrEmpty(path))
            {
                // A path the asset database does not know (or no host to ask) names nothing.
                var info = NoAnswerAsNull(() => AssetDatabaseRuntime.InfoByPath(path));
                if (!string.IsNullOrEmpty(info?.Guid))
                {
                    fileGuid = info.Guid;
                    all = AssetDatabaseRuntime.LoadAll(fileGuid);
                    if (string.IsNullOrEmpty(subAsset)) referenced = AssetDatabaseRuntime.LoadMain(fileGuid, null);
                }
            }
            if (fileGuid == null) return Reference.Missing;
            all ??= Array.Empty<Object>();
            if (referenced == null)
                foreach (var o in all)
                    if (o != null && (string.IsNullOrEmpty(subAsset) || o.name == subAsset)) { referenced = o; break; }
            if (referenced != null && type.IsInstanceOfType(referenced))
            {
                result = referenced;
                return Reference.Found;
            }
            Object first = null;
            foreach (var o in all)
            {
                if (o == null || !type.IsInstanceOfType(o)) continue;
                if (string.IsNullOrEmpty(subAsset) || o.name == subAsset) { result = o; return Reference.Found; }
                first ??= o;
            }
            if (first != null)
            {
                result = first;
                return Reference.Found;
            }
            if (referenced == null) return Reference.Missing;
            result = referenced;
            return Reference.OtherType;
        }

        static bool HasAny(IEnumerable<Object> objects)
        {
            if (objects == null) return false;
            foreach (var o in objects)
                if (o != null) return true;
            return false;
        }

        /// <summary>The asset database's answer about a path, or null when it has none (no such
        /// path, no host).</summary>
        static T NoAnswerAsNull<T>(Func<T> query) where T : class
        {
            try
            {
                return query();
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>The warnings Unity's UXML importer logs for an empty or unresolved asset url
        /// (measured texts), once per document element and attribute.</summary>
        internal static void ReportUrl(UxmlNode node, string attribute, string text, VisualTreeAsset document)
        {
            if (node == null || !(node.ReportedUrls ??= new HashSet<string>()).Add(attribute)) return;
            var where = $" ({node.Line},{node.Column}): Semantic - ";
            if (string.IsNullOrWhiteSpace(text))
            {
                Debug.LogWarning($"{where}The specified URL is empty or invalid : '{text}'");
                return;
            }
            const string missing = "The specified URI does not exist in the current project : ";
            var path = AssetPaths.Resolve(document?.m_UaAssetPath, text.Trim(), out var guid, out _, out _);
            if (guid != null)
            {
                Debug.LogWarning($"{where}{missing}Invalid asset path hint \"{path}\" for referenced asset GUID \"{guid}\"");
                Debug.LogWarning($"{where}{missing}{text}");
            }
            else
            {
                Debug.LogWarning($"{where}{missing}{path}");
            }
        }

        /// <summary>A UxmlTypeReference value as Unity reads it (measured): a type outside the base
        /// logs an error and an unknown type a TypeLoadException, once per document element; both
        /// give null.</summary>
        internal static Type ReadTypeReference(UxmlNode node, string attribute, string text, Type baseType)
        {
            if (TryReadTypeName(text, null, out var value, out _))
            {
                var found = (Type)value;
                if (found == null || baseType == null || baseType.IsAssignableFrom(found)) return found;
                if (Once(node, attribute))
                    Debug.LogError($"Type: Invalid type \"{found.FullName}\". Type must derive from {baseType.FullName}.");
                return null;
            }
            if (Once(node, attribute))
            {
                var name = text.Trim();
                int comma = name.IndexOf(',');
                var message = comma >= 0
                    ? $"Could not load type '{name.Substring(0, comma).Trim()}' from assembly '{name.Substring(comma + 1).Trim()}'."
                    : $"Could not load type '{name}'.";
                Debug.LogException(new TypeLoadException(message));
            }
            return null;
        }

        static bool Once(UxmlNode node, string attribute) => node == null || (node.ReportedUrls ??= new HashSet<string>()).Add(attribute);

        static bool Fail(out string error, string text, string expected)
        {
            error = $"'{text}' is not {expected}";
            return false;
        }

        static bool IsHex(string s)
        {
            foreach (var c in s)
                if (!Uri.IsHexDigit(c)) return false;
            return true;
        }

        static bool TryFloats(string text, int count, out float[] values)
        {
            values = new float[count];
            var parts = text.Split(',');
            if (parts.Length != count) return false;
            for (int i = 0; i < count; i++)
                if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i])) return false;
            return true;
        }

        static bool TryInts(string text, int count, out int[] values)
        {
            values = new int[count];
            var parts = text.Split(',');
            if (parts.Length != count) return false;
            for (int i = 0; i < count; i++)
                if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out values[i])) return false;
            return true;
        }

        /// <summary>An enum value by name (case and hyphens ignored, as the builder reads built-in
        /// enum attributes), a combination of names, or a number.</summary>
        static bool TryEnum(Type type, string text, out object result)
        {
            result = null;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var compact = text.Trim().Replace("-", "");
            foreach (var name in Enum.GetNames(type))
            {
                if (string.Equals(name, compact, StringComparison.OrdinalIgnoreCase))
                {
                    result = Enum.Parse(type, name);
                    return true;
                }
            }
            if (Enum.TryParse(type, text, true, out var parsed))
            {
                result = parsed;
                return true;
            }
            return false;
        }

        /// <summary>A type by its assembly-qualified name ("Namespace.Type, Assembly"). Unbound's
        /// implementation lives in fewer assemblies than Unity's modules, so a type that is not in the
        /// named assembly is also looked for in the loaded ones.</summary>
        internal static bool TryReadTypeName(string text, Type baseType, out object result, out string error)
        {
            result = null;
            error = null;
            var name = text.Trim();
            if (name.Length == 0) return true;
            // Honor explicit assembly qualifiers and generic arguments via GameDomain.ResolveType
            // first (searches active GameDomain, facades, and default ALC), then fall back to
            // scanning active GameDomain and non-stale loaded assemblies for unqualified or
            // split-module Unity type names.
            Type found = null;
            try { found = GameDomain.ResolveType(name); }
            catch (Exception) { found = null; }
            if (found != null && GameDomain.IsStaleCollectible(found.Assembly)) found = null;
            if (found == null)
            {
                int comma = name.IndexOf(',');
                var typeName = (comma >= 0 ? name.Substring(0, comma) : name).Trim();
                foreach (var assembly in GameDomain.Assemblies())
                {
                    try { found = assembly.GetType(typeName, false); }
                    catch (Exception) { found = null; }
                    if (found != null) break;
                }
                if (found == null)
                {
                    foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        if (GameDomain.IsStaleCollectible(assembly)) continue;
                        try
                        {
                            found = assembly.GetType(typeName, false);
                        }
                        catch (Exception)
                        {
                            found = null;
                        }
                        if (found != null) break;
                    }
                }
            }
            if (found == null)
            {
                error = $"no type '{name}' is loaded";
                return false;
            }
            if (baseType != null && !baseType.IsAssignableFrom(found))
            {
                error = $"type '{found.FullName}' does not derive from '{baseType.FullName}'";
                return false;
            }
            result = found;
            return true;
        }

        /// <summary>An asset url as an item of an array or list of objects. Measured (Unity
        /// 6000.0.71f1, tests/projects/uxmlattributes icons document, Texture2D and Sprite arrays
        /// and a Texture2D list): the item is the object the url's guid and file id name when it
        /// is of the item type; a path, a project url without a guid or without a file id, an
        /// unknown guid, a missing file and an object of another type (also in a file that holds
        /// one of the type) give a null item without a message. Unbound's choices: a file the
        /// asset database cannot load is an error; where an importer's file ids are not known,
        /// the item type picks the object.</summary>
        static bool TryReadListAsset(string text, Type type, VisualTreeAsset document, out object result, out string error)
        {
            result = null;
            error = null;
            AssetPaths.Resolve(document?.m_UaAssetPath, text.Trim(), out var guid, out var fileId, out _);
            if (guid == null || fileId == 0) return true;
            try
            {
                // The item type picks the object where the importer's file ids are not known.
                var referenced = AssetDatabaseRuntime.Load(guid, fileId, type);
                if (referenced != null && type.IsInstanceOfType(referenced)) result = referenced;
                return true;
            }
            catch (Exception e)
            {
                error = $"the asset at '{text}' could not be loaded ({e.GetType().Name}: {e.Message})";
                return false;
            }
        }

        /// <summary>An asset by its UXML url, resolved as a [UxmlAttribute] object member's is
        /// (<see cref="ResolveReference(string, Type, VisualTreeAsset, out Object)"/>); a url that
        /// names no object of the type is an error here (single values, legacy descriptions).</summary>
        static bool TryReadAsset(string text, Type type, VisualTreeAsset document, out object result, out string error)
        {
            result = null;
            error = null;
            switch (ResolveReference(text, type, document, out var asset, out var failure))
            {
                case Reference.Empty:
                    return true;
                case Reference.Found:
                    result = asset;
                    return true;
                case Reference.OtherType:
                    error = $"the asset at '{text}' is a {asset.GetType().Name}, not a {type.Name}";
                    return false;
                case Reference.Unreadable:
                    error = failure;
                    return false;
                default:
                    error = $"no {type.Name} asset at '{text}'";
                    return false;
            }
        }

        // ------------------------------------------------------------------ typed descriptions

        static string Where(UxmlAttributeDescription description) => $"UXML attribute '{description?.name}'";

        /// <summary>A legacy attribute description's value: a value that does not convert gives the
        /// description's default, silently (measured, tests/projects/uxmlattributes).</summary>
        internal static T ReadTyped<T>(UxmlAttributeDescription description, string text, T fallback) =>
            TryRead(text, typeof(T), null, null, out var value, out _) ? (T)value : fallback;

        internal static Type ReadTypeName(UxmlAttributeDescription description, string text, Type baseType, Type fallback)
        {
            if (TryReadTypeName(text, baseType, out var value, out var error)) return (Type)value;
            Debug.LogWarning($"{Where(description)}: {error}; the default value is used.");
            return fallback;
        }

        internal static Object ReadAsset(UxmlAttributeDescription description, string text, VisualTreeAsset document, Type type)
        {
            if (TryReadAsset(text, type, document, out var value, out var error)) return (Object)value;
            Debug.LogError($"{Where(description)}: {error}.");
            return null;
        }

        /// <summary>The attribute descriptions held by a traits object's fields (the backing fields
        /// of auto-properties included), base classes first and each class's fields in declaration
        /// order, as the Unity 6000.0.71f1 Editor lists them (tests/projects/uxmllegacy).</summary>
        internal static IEnumerable<UxmlAttributeDescription> DescriptionsOf(object traits)
        {
            var hierarchy = new List<Type>();
            for (var t = traits.GetType(); t != null && t != typeof(object); t = t.BaseType) hierarchy.Add(t);
            var seen = new HashSet<UxmlAttributeDescription>();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (int i = hierarchy.Count - 1; i >= 0; i--)
            {
                foreach (var field in hierarchy[i].GetFields(flags))
                {
                    if (!typeof(UxmlAttributeDescription).IsAssignableFrom(field.FieldType)) continue;
                    if (field.GetValue(traits) is UxmlAttributeDescription d && seen.Add(d)) yield return d;
                }
            }
        }
    }
}
