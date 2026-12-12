using System;
using System.Collections;
using System.Collections.Generic;

namespace UnityEditor
{
    /// <summary>Array helpers matching the Unity 6000.0.71f1
    /// Editor (<c>tests/projects/editorutils</c> <c>array.*</c>).</summary>
    public static partial class ArrayUtility
    {
        public static void Add<T>(ref T[] array, T item)
        {
            Array.Resize(ref array, array.Length + 1);
            array[array.Length - 1] = item;
        }

        public static bool ArrayEquals<T>(T[] lhs, T[] rhs)
        {
            if (lhs == null || rhs == null)
                return lhs == rhs;
            if (lhs.Length != rhs.Length)
                return false;
            for (int i = 0; i < lhs.Length; i++)
            {
                if (!lhs[i].Equals(rhs[i]))
                    return false;
            }
            return true;
        }

        public static bool ArrayReferenceEquals<T>(T[] lhs, T[] rhs)
        {
            if (lhs == null || rhs == null)
                return lhs == rhs;
            if (lhs.Length != rhs.Length)
                return false;
            for (int i = 0; i < lhs.Length; i++)
            {
                if (!object.ReferenceEquals(lhs[i], rhs[i]))
                    return false;
            }
            return true;
        }

        public static void AddRange<T>(ref T[] array, T[] items)
        {
            int size = array.Length;
            Array.Resize(ref array, array.Length + items.Length);
            for (int i = 0; i < items.Length; i++)
                array[size + i] = items[i];
        }

        public static void Insert<T>(ref T[] array, int index, T item)
        {
            ArrayList a = new ArrayList();
            a.AddRange(array);
            a.Insert(index, item);
            array = a.ToArray(typeof(T)) as T[];
        }

        public static void Remove<T>(ref T[] array, T item)
        {
            List<T> newList = new List<T>(array);
            newList.Remove(item);
            array = newList.ToArray();
        }

        public static List<T> FindAll<T>(T[] array, Predicate<T> match)
        {
            List<T> list = new List<T>(array);
            return list.FindAll(match);
        }

        public static T Find<T>(T[] array, Predicate<T> match)
        {
            List<T> list = new List<T>(array);
            return list.Find(match);
        }

        public static int FindIndex<T>(T[] array, Predicate<T> match)
        {
            List<T> list = new List<T>(array);
            return list.FindIndex(match);
        }

        public static int IndexOf<T>(T[] array, T value)
        {
            List<T> list = new List<T>(array);
            return list.IndexOf(value);
        }

        public static int LastIndexOf<T>(T[] array, T value)
        {
            List<T> list = new List<T>(array);
            return list.LastIndexOf(value);
        }

        public static void RemoveAt<T>(ref T[] array, int index)
        {
            List<T> list = new List<T>(array);
            list.RemoveAt(index);
            array = list.ToArray();
        }

        public static bool Contains<T>(T[] array, T item)
        {
            List<T> list = new List<T>(array);
            return list.Contains(item);
        }

        public static void Clear<T>(ref T[] array)
        {
            Array.Clear(array, 0, array.Length);
            Array.Resize(ref array, 0);
        }
    }

    /// <summary>A font file's importer. Its settings are not read yet (they say so when used); an
    /// importer is made for every font the project imports.</summary>
    public sealed partial class TrueTypeFontImporter : AssetImporter
    {
        public TrueTypeFontImporter() { }
    }

    /// <summary>A compute shader's importer, made for every compute shader the project imports.</summary>
    public sealed partial class ComputeShaderImporter : AssetImporter
    {
        public ComputeShaderImporter() { }
    }
}

namespace UnityEditorInternal
{
    /// <summary>A package manifest's importer (<c>package.json</c>).</summary>
    [global::UnityEngine.@ExcludeFromPresetAttribute]
    public sealed partial class PackageManifestImporter : UnityEditor.AssetImporter
    {
        public PackageManifestImporter() { }
    }

    /// <summary>An assembly definition's importer (<c>.asmdef</c>).</summary>
    [global::UnityEngine.@ExcludeFromPresetAttribute]
    public sealed partial class AssemblyDefinitionImporter : UnityEditor.AssetImporter
    {
        public AssemblyDefinitionImporter() { }
    }

    /// <summary>An assembly definition reference's importer (<c>.asmref</c>).</summary>
    [global::UnityEngine.@ExcludeFromPresetAttribute]
    public sealed partial class AssemblyDefinitionReferenceImporter : UnityEditor.AssetImporter
    {
        public AssemblyDefinitionReferenceImporter() { }
    }
}

namespace UnityEditor.Presets
{
    /// <summary>The project's preset settings (ProjectSettings/PresetManager.asset): read as an
    /// object when the project loads. On the measured release family <c>serializedVersion &gt;= 2</c>
    /// reads <c>m_DefaultPresets</c> and legacy v1 (<c>serializedVersion &lt; 2</c>, default 1)
    /// reads <c>m_DefaultList</c> (<c>type</c> + <c>defaultPresets</c>); unrecognized v1 entries
    /// and unmeasured release families report loudly.</summary>
    internal partial class PresetManager : UnityEditorInternal.ProjectSettingsBase
    {
        public PresetManager() { }

        internal const string DefaultPresetsNotice = "PresetManager default presets";

        /// <summary>Whether a PresetManager YAML document uses the legacy v1 schema
        /// (<c>serializedVersion &lt; 2</c>, defaulting to 1 when omitted).</summary>
        internal static bool IsLegacyV1(Unbound.Runtime.YText body)
        {
            var ver = body?.Get("serializedVersion");
            if (ver == null || ver.Kind != Unbound.Runtime.YKind.Scalar) return true;
            return !int.TryParse(ver.Text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int v) || v < 2;
        }

        internal static bool IsLegacyV1(Unbound.Runtime.YNode body) =>
            body == null || body.Int("serializedVersion", 1) < 2;

        /// <summary>Whether <paramref name="body"/> has any entries in the list selected by its
        /// <c>serializedVersion</c> (<c>m_DefaultList</c> for v1, <c>m_DefaultPresets</c> for v2+).</summary>
        internal static bool HasConfiguredEntries(Unbound.Runtime.YText body)
        {
            if (body == null) return false;
            return IsLegacyV1(body) ? HasEntries(body.Get("m_DefaultList")) : HasEntries(body.Get("m_DefaultPresets"));
        }

        /// <summary>The settings file was read: on the measured release family v2+
        /// <c>m_DefaultPresets</c> and legacy v1 <c>m_DefaultList</c> (<c>type</c> +
        /// <c>defaultPresets</c> sequence) are applied to new imports and objects without rewriting
        /// the file on disk; unrecognized legacy v1 entries and any default presets on unmeasured
        /// release families keep the notice.</summary>
        internal static void Loaded(Unbound.Runtime.YText body)
        {
            if (!HasConfiguredEntries(body)) return;
            if (!Unbound.Runtime.Compat.EditorTitlebarMeasured || (IsLegacyV1(body) && HasUnrecognizedV1Entry(body.Get("m_DefaultList"))))
                Unbound.Runtime.Stubs.Ignored(DefaultPresetsNotice, "are not applied to new imports or objects yet");
        }

        internal static bool HasEntries(Unbound.Runtime.YText list) =>
            list != null && (list.Keys.Count > 0 || list.Items.Count > 0
                || (list.Kind == Unbound.Runtime.YKind.Scalar && !string.IsNullOrWhiteSpace(list.Raw)));

        internal static bool HasUnrecognizedV1Entry(Unbound.Runtime.YText list)
        {
            if (!HasEntries(list)) return false;
            if (list.Kind != Unbound.Runtime.YKind.Seq) return true;
            for (int i = 0; i < list.Items.Count; i++)
            {
                var item = list.Items[i];
                var presets = item?.Kind == Unbound.Runtime.YKind.Map ? item.Get("defaultPresets") : null;
                if (presets == null || presets.Kind != Unbound.Runtime.YKind.Seq)
                    return true;
            }
            return false;
        }

        /// <summary>Projects legacy v1 <c>m_DefaultList</c> entries into the v2 <c>m_DefaultPresets</c>
        /// (<c>first</c>/<c>second</c>) shape for read-only <see cref="SerializedObject"/> inspection
        /// without modifying the backing file on disk; duplicate <see cref="PresetType"/> entries keep
        /// the first occurrence, matching Unity 6000.0.71f1.</summary>
        internal static Unbound.Runtime.YText ProjectLegacyV1ToDefaultPresets(Unbound.Runtime.YText body)
        {
            var seq = Unbound.Runtime.YText.Seq();
            var list = body?.Get("m_DefaultList");
            if (list == null || list.Kind != Unbound.Runtime.YKind.Seq) return seq;
            var seen = new System.Collections.Generic.HashSet<PresetType>();
            var resolver = new Preset.AssetReferences();
            for (int i = 0; i < list.Items.Count; i++)
            {
                var item = list.Items[i];
                if (item == null || item.Kind != Unbound.Runtime.YKind.Map) continue;
                var presets = item.Get("defaultPresets");
                if (presets == null || presets.Kind != Unbound.Runtime.YKind.Seq) continue;
                var typeText = item.Get("type");
                var presetType = PresetType.Read(typeText?.ToNode(), resolver);
                if (!seen.Add(presetType)) continue;
                var pair = Unbound.Runtime.YText.Map();
                pair.Add("first", typeText ?? Unbound.Runtime.YText.Map());
                pair.Add("second", presets);
                seq.Items.Add(pair);
            }
            return seq;
        }
    }
}
