using System;
using System.Collections.Generic;
using System.Text.Json;
using Unbound.Runtime;

namespace UnityEngine.TextCore.LowLevel
{
    [Serializable]
    internal partial struct LigatureSubstitutionRecord : IEquatable<LigatureSubstitutionRecord>
    {
        [SerializeField] uint[] m_ComponentGlyphIDs;
        [SerializeField] uint m_LigatureGlyphID;
        public uint[] componentGlyphIDs { get => m_ComponentGlyphIDs; set => m_ComponentGlyphIDs = value; }
        public uint ligatureGlyphID { get => m_LigatureGlyphID; set => m_LigatureGlyphID = value; }
        public bool Equals(LigatureSubstitutionRecord other)
        {
            if (m_LigatureGlyphID != other.m_LigatureGlyphID) return false;
            if (m_ComponentGlyphIDs == null || other.m_ComponentGlyphIDs == null) return m_ComponentGlyphIDs == other.m_ComponentGlyphIDs;
            if (m_ComponentGlyphIDs.Length != other.m_ComponentGlyphIDs.Length) return false;
            for (int i = 0; i < m_ComponentGlyphIDs.Length; i++)
                if (m_ComponentGlyphIDs[i] != other.m_ComponentGlyphIDs[i]) return false;
            return true;
        }
        public override bool Equals(object obj) => obj is LigatureSubstitutionRecord record && Equals(record);
        public override int GetHashCode() => m_ComponentGlyphIDs.GetHashCode();
        public static bool operator ==(LigatureSubstitutionRecord lhs, LigatureSubstitutionRecord rhs) => lhs.Equals(rhs);
        public static bool operator !=(LigatureSubstitutionRecord lhs, LigatureSubstitutionRecord rhs) => !lhs.Equals(rhs);
    }

    public sealed partial class FontEngine
    {
        sealed class LigatureJson
        {
            public uint[] Components { get; set; }
            public uint Glyph { get; set; }
        }
        static LigatureSubstitutionRecord[] s_LigatureRecords;

        static string WriteFeatureRequest(Action<Utf8JsonWriter> writeFields)
        {
            using var ms = new System.IO.MemoryStream(128);
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                writeFields(w);
                w.WriteEndObject();
            }
            return System.Text.Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }

        static void WriteGlyphList(Utf8JsonWriter w, string name, IEnumerable<uint> glyphs)
        {
            if (glyphs == null)
            {
                w.WriteNull(name);
                return;
            }
            w.WriteStartArray(name);
            foreach (uint g in glyphs) w.WriteNumberValue(g);
            w.WriteEndArray();
        }

        static int[] ReadIntArray(JsonElement el)
        {
            var arr = new int[el.GetArrayLength()];
            int i = 0;
            foreach (var v in el.EnumerateArray()) arr[i++] = v.GetInt32();
            return arr;
        }

        static uint[] ReadUIntArray(JsonElement el)
        {
            var arr = new uint[el.GetArrayLength()];
            int i = 0;
            foreach (var v in el.EnumerateArray()) arr[i++] = v.GetUInt32();
            return arr;
        }

        static LigatureSubstitutionRecord[] Ligatures(IEnumerable<uint> glyphs, int? lookup, bool all)
        {
            if (lookup.HasValue && lookup.Value != -1 && Compat.FontFeatureLookupIndexQueriesMeasured) return null;
            if (s_Face == null) return all ? Array.Empty<LigatureSubstitutionRecord>() : null;
            int? effLookup = lookup == -1 ? null : lookup;
            string req = WriteFeatureRequest(w =>
            {
                w.WriteNumber("handle", s_Face.Handle);
                WriteGlyphList(w, "glyphs", glyphs);
                if (effLookup.HasValue) w.WriteNumber("lookup", effLookup.Value);
                else w.WriteNull("lookup");
            });
            return FeatureRecords("font-ligatures", req, all, ref s_LigatureRecords, static el => new LigatureSubstitutionRecord
            {
                componentGlyphIDs = el.TryGetProperty("components", out var c) && c.ValueKind == JsonValueKind.Array ? ReadUIntArray(c) : Array.Empty<uint>(),
                ligatureGlyphID = el.TryGetProperty("glyph", out var g) && g.ValueKind == JsonValueKind.Number ? g.GetUInt32() : 0u,
            });
        }

        static T[] FeatureRecords<T>(string operation, string requestJson, bool exact, ref T[] cache, Func<JsonElement, T> convert)
        {
            string reply = Native.Call(operation, requestJson);
            using var doc = JsonDocument.Parse(reply);
            var root = doc.RootElement;
            int count = root.ValueKind == JsonValueKind.Array ? root.GetArrayLength() : 0;
            var result = FeatureBuffer(count, ref cache, exact);
            if (result == null) return null;
            int i = 0;
            if (root.ValueKind == JsonValueKind.Array)
                foreach (var el in root.EnumerateArray())
                    result[i++] = convert(el);
            return result;
        }

        internal static LigatureSubstitutionRecord[] GetAllLigatureSubstitutionRecords() => Ligatures(null, null, true);
        internal static LigatureSubstitutionRecord[] GetLigatureSubstitutionRecords(uint glyphIndex) => Ligatures(new[] { glyphIndex }, null, false);
        internal static LigatureSubstitutionRecord[] GetLigatureSubstitutionRecords(List<uint> glyphIndexes) => Ligatures(FeatureGlyphList(glyphIndexes), null, false);
        internal static LigatureSubstitutionRecord[] GetLigatureSubstitutionRecords(int lookupIndex, uint glyphIndex) => Ligatures(new[] { glyphIndex }, lookupIndex, false);
        internal static LigatureSubstitutionRecord[] GetLigatureSubstitutionRecords(int lookupIndex, List<uint> glyphIndexes) => Ligatures(FeatureGlyphList(glyphIndexes), lookupIndex, false);

        sealed class AdjustmentJson
        {
            public uint Glyph { get; set; }
            public int[] Values { get; set; }
        }
        static GlyphAdjustmentRecord[] s_SingleAdjustmentRecords;
        static GlyphAdjustmentRecord Adjustment(AdjustmentJson r) => new GlyphAdjustmentRecord(r.Glyph,
            new GlyphValueRecord(r.Values[0], r.Values[1], r.Values[2], r.Values[3]));
        static GlyphAdjustmentRecord[] SingleAdjustments(int lookup, IEnumerable<uint> glyphs)
        {
            if (s_Face == null) return null;
            string req = WriteFeatureRequest(w =>
            {
                w.WriteNumber("handle", s_Face.Handle);
                WriteGlyphList(w, "glyphs", glyphs);
                w.WriteNumber("lookup", lookup);
            });
            return FeatureRecords("font-single-adjustments", req, false, ref s_SingleAdjustmentRecords, static el =>
            {
                uint glyph = el.TryGetProperty("glyph", out var g) && g.ValueKind == JsonValueKind.Number ? g.GetUInt32() : 0u;
                int[] v = el.TryGetProperty("values", out var vals) && vals.ValueKind == JsonValueKind.Array ? ReadIntArray(vals) : new int[4];
                return new GlyphAdjustmentRecord(glyph, new GlyphValueRecord(v[0], v[1], v[2], v[3]));
            });
        }
        internal static GlyphAdjustmentRecord[] GetSingleAdjustmentRecords(int lookupIndex, uint glyphIndex) => SingleAdjustments(lookupIndex, new[] { glyphIndex });
        internal static GlyphAdjustmentRecord[] GetSingleAdjustmentRecords(int lookupIndex, List<uint> glyphIndexes) => SingleAdjustments(lookupIndex, FeatureGlyphList(glyphIndexes));

        static T[] FeatureBuffer<T>(int count, ref T[] cache, bool exact)
        {
            if (exact) return new T[count];
            if (count == 0) return null;
            if (cache == null || cache.Length <= count)
            {
                int capacity = 1;
                while (capacity <= count) capacity *= 2;
                cache = new T[capacity];
            }
            cache[count] = default;
            return cache;
        }

        static List<uint> FeatureGlyphList(List<uint> glyphs)
        {
            if (glyphs == null) throw new NullReferenceException();
            return glyphs;
        }
    }
}
