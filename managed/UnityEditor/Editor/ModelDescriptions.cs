using System;
using System.Collections.Generic;
using System.Text.Json;
using UnityEngine;

namespace UnityEditor.AssetImporters
{
    /// <summary>Shared property storage for <see cref="CameraDescription"/> and
    /// <see cref="LightDescription"/> (matches Unity 6000.0.71f1,
    /// <c>tests/projects/assetpostprocessors2</c>).</summary>
    internal sealed class NodeDescriptionStore
    {
        internal readonly Dictionary<string, float> Floats = new Dictionary<string, float>(StringComparer.Ordinal);
        internal readonly Dictionary<string, int> Ints = new Dictionary<string, int>(StringComparer.Ordinal);
        internal readonly Dictionary<string, Vector4> Vectors = new Dictionary<string, Vector4>(StringComparer.Ordinal);
        internal readonly Dictionary<string, string> Strings = new Dictionary<string, string>(StringComparer.Ordinal);

        internal bool TryGet(string name, out float value) => Floats.TryGetValue(name ?? "", out value);
        internal bool TryGet(string name, out int value) => Ints.TryGetValue(name ?? "", out value);
        internal bool TryGet(string name, out Vector4 value) => Vectors.TryGetValue(name ?? "", out value);
        internal bool TryGet(string name, out string value) => Strings.TryGetValue(name ?? "", out value);

        internal static void CopyNames(IEnumerable<string> keys, List<string> names)
        {
            if (names == null) throw new ArgumentNullException(nameof(names));
            names.Clear();
            names.AddRange(keys);
        }

        internal static NodeDescriptionStore FromJson(JsonElement element)
        {
            var store = new NodeDescriptionStore();
            if (element.ValueKind != JsonValueKind.Object) return store;
            if (element.TryGetProperty("floats", out var floats) && floats.ValueKind == JsonValueKind.Array)
                foreach (var item in floats.EnumerateArray())
                    store.Floats[item[0].GetString() ?? ""] = item[1].GetSingle();
            if (element.TryGetProperty("ints", out var ints) && ints.ValueKind == JsonValueKind.Array)
                foreach (var item in ints.EnumerateArray())
                    store.Ints[item[0].GetString() ?? ""] = item[1].GetInt32();
            if (element.TryGetProperty("vectors", out var vectors) && vectors.ValueKind == JsonValueKind.Array)
                foreach (var item in vectors.EnumerateArray())
                {
                    var v = item[1];
                    store.Vectors[item[0].GetString() ?? ""] = new Vector4(
                        v[0].GetSingle(), v[1].GetSingle(), v[2].GetSingle(), v[3].GetSingle());
                }
            if (element.TryGetProperty("strings", out var strings) && strings.ValueKind == JsonValueKind.Array)
                foreach (var item in strings.EnumerateArray())
                    store.Strings[item[0].GetString() ?? ""] = item[1].GetString() ?? "";
            return store;
        }
    }

    /// <summary>A camera of an imported model as its source file describes it: named float, int,
    /// vector, and string properties (matches the Unity 6000.0.71f1 Editor,
    /// <c>tests/projects/assetpostprocessors2</c>).</summary>
    public partial class CameraDescription : IDisposable
    {
        internal readonly NodeDescriptionStore m_Store;

        public CameraDescription() => m_Store = new NodeDescriptionStore();

        internal CameraDescription(NodeDescriptionStore store) => m_Store = store ?? new NodeDescriptionStore();

        [Unbound.EditorFaithful("the description holds no native memory")]
        public void Dispose() { }

        public bool TryGetProperty(string propertyName, out float value) => m_Store.TryGet(propertyName, out value);
        public bool TryGetProperty(string propertyName, out Vector4 value) => m_Store.TryGet(propertyName, out value);
        public bool TryGetProperty(string propertyName, out string value) => m_Store.TryGet(propertyName, out value);
        public bool TryGetProperty(string propertyName, out int value) => m_Store.TryGet(propertyName, out value);

        public void GetVector4PropertyNames(List<string> names) => NodeDescriptionStore.CopyNames(m_Store.Vectors.Keys, names);
        public void GetFloatPropertyNames(List<string> names) => NodeDescriptionStore.CopyNames(m_Store.Floats.Keys, names);
        public void GetStringPropertyNames(List<string> names) => NodeDescriptionStore.CopyNames(m_Store.Strings.Keys, names);
        public void GetIntPropertyNames(List<string> names) => NodeDescriptionStore.CopyNames(m_Store.Ints.Keys, names);

        [Unbound.EditorFaithful(NoCurves)]
        public bool TryGetAnimationCurve(string clipName, string propertyName, out AnimationCurve value)
        {
            value = null;
            return false;
        }

        [Unbound.EditorFaithful(NoCurves)]
        public bool HasAnimationCurveInClip(string clipName, string propertyName) => false;

        [Unbound.EditorFaithful(NoCurves)]
        public bool HasAnimationCurve(string propertyName) => false;

        const string NoCurves = "camera property animation is not imported; the model importer warns when the file has some";
    }

    /// <summary>A light of an imported model as its source file describes it: named float, int,
    /// vector, and string properties (matches the Unity 6000.0.71f1 Editor,
    /// <c>tests/projects/assetpostprocessors2</c>).</summary>
    public partial class LightDescription : IDisposable
    {
        internal readonly NodeDescriptionStore m_Store;

        public LightDescription() => m_Store = new NodeDescriptionStore();

        internal LightDescription(NodeDescriptionStore store) => m_Store = store ?? new NodeDescriptionStore();

        [Unbound.EditorFaithful("the description holds no native memory")]
        public void Dispose() { }

        public bool TryGetProperty(string propertyName, out float value) => m_Store.TryGet(propertyName, out value);
        public bool TryGetProperty(string propertyName, out Vector4 value) => m_Store.TryGet(propertyName, out value);
        public bool TryGetProperty(string propertyName, out string value) => m_Store.TryGet(propertyName, out value);
        public bool TryGetProperty(string propertyName, out int value) => m_Store.TryGet(propertyName, out value);

        public void GetVector4PropertyNames(List<string> names) => NodeDescriptionStore.CopyNames(m_Store.Vectors.Keys, names);
        public void GetFloatPropertyNames(List<string> names) => NodeDescriptionStore.CopyNames(m_Store.Floats.Keys, names);
        public void GetStringPropertyNames(List<string> names) => NodeDescriptionStore.CopyNames(m_Store.Strings.Keys, names);
        public void GetIntPropertyNames(List<string> names) => NodeDescriptionStore.CopyNames(m_Store.Ints.Keys, names);

        [Unbound.EditorFaithful(NoCurves)]
        public bool TryGetAnimationCurve(string clipName, string propertyName, out AnimationCurve value)
        {
            value = null;
            return false;
        }

        [Unbound.EditorFaithful(NoCurves)]
        public bool HasAnimationCurveInClip(string clipName, string propertyName) => false;

        [Unbound.EditorFaithful(NoCurves)]
        public bool HasAnimationCurve(string propertyName) => false;

        const string NoCurves = "light property animation is not imported; the model importer warns when the file has some";
    }
}
