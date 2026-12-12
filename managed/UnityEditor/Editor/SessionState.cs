using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor
{
    /// <summary>Values kept for the editor session across assembly/domain reloads (cleared when the
    /// Editor exits). On Unity 6000.0 (tests/projects/editordialogstags rest sessionstate.* and
    /// tests/projects/sessionstatereload), null keys alias the empty-string key, bool and int share
    /// the integer store while float, string, Vector3 and int[] each have their own store, null
    /// strings coerce to empty strings, and null int arrays store an empty array.</summary>
    public partial class SessionState
    {
        static readonly Dictionary<string, object> s_Values = new Dictionary<string, object>();
        static readonly Dictionary<string, float> s_Floats = new Dictionary<string, float>();
        static readonly Dictionary<string, int> s_Ints = new Dictionary<string, int>();
        static readonly Dictionary<string, string> s_Strings = new Dictionary<string, string>();
        static readonly Dictionary<string, Vector3> s_Vector3s = new Dictionary<string, Vector3>();
        static readonly Dictionary<string, int[]> s_IntArrays = new Dictionary<string, int[]>();

        static readonly JsonSerializerOptions s_SnapshotJson = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        static T GetLegacy<T>(string key, T defaultValue) => key != null && s_Values.TryGetValue(key, out var v) && v is T t ? t : defaultValue;
        static void SetLegacy(string key, object value) { if (key != null) s_Values[key] = value; }
        static void EraseLegacy(string key) { if (key != null) s_Values.Remove(key); }

        static T GetTyped<T>(Dictionary<string, T> store, string key, T defaultValue) =>
            store.TryGetValue(key ?? "", out var v) ? v : defaultValue;
        static void SetTyped<T>(Dictionary<string, T> store, string key, T value) =>
            store[key ?? ""] = value;
        static void EraseTyped<T>(Dictionary<string, T> store, string key) =>
            store.Remove(key ?? "");

        public static void SetBool(string key, bool value) { if (Compat.EditorDialogsTagsMeasured) SetTyped(s_Ints, key, value ? 1 : 0); else SetLegacy(key, value); }
        public static bool GetBool(string key, bool defaultValue) => Compat.EditorDialogsTagsMeasured ? (s_Ints.TryGetValue(key ?? "", out var v) ? v != 0 : defaultValue) : GetLegacy(key, defaultValue);
        public static void EraseBool(string key) { if (Compat.EditorDialogsTagsMeasured) EraseTyped(s_Ints, key); else EraseLegacy(key); }
        public static void SetFloat(string key, float value) { if (Compat.EditorDialogsTagsMeasured) SetTyped(s_Floats, key, value); else SetLegacy(key, value); }
        public static float GetFloat(string key, float defaultValue) => Compat.EditorDialogsTagsMeasured ? GetTyped(s_Floats, key, defaultValue) : GetLegacy(key, defaultValue);
        public static void EraseFloat(string key) { if (Compat.EditorDialogsTagsMeasured) EraseTyped(s_Floats, key); else EraseLegacy(key); }
        public static void SetInt(string key, int value) { if (Compat.EditorDialogsTagsMeasured) SetTyped(s_Ints, key, value); else SetLegacy(key, value); }
        public static int GetInt(string key, int defaultValue) => Compat.EditorDialogsTagsMeasured ? GetTyped(s_Ints, key, defaultValue) : GetLegacy(key, defaultValue);
        public static void EraseInt(string key) { if (Compat.EditorDialogsTagsMeasured) EraseTyped(s_Ints, key); else EraseLegacy(key); }
        public static void SetString(string key, string value) { if (Compat.EditorDialogsTagsMeasured) SetTyped(s_Strings, key, value ?? ""); else SetLegacy(key, value); }
        public static string GetString(string key, string defaultValue) => Compat.EditorDialogsTagsMeasured ? GetTyped(s_Strings, key, defaultValue ?? "") : GetLegacy(key, defaultValue);
        public static void EraseString(string key) { if (Compat.EditorDialogsTagsMeasured) EraseTyped(s_Strings, key); else EraseLegacy(key); }
        public static void SetVector3(string key, Vector3 value) { if (Compat.EditorDialogsTagsMeasured) SetTyped(s_Vector3s, key, value); else SetLegacy(key, value); }
        public static Vector3 GetVector3(string key, Vector3 defaultValue) => Compat.EditorDialogsTagsMeasured ? GetTyped(s_Vector3s, key, defaultValue) : GetLegacy(key, defaultValue);
        public static void EraseVector3(string key) { if (Compat.EditorDialogsTagsMeasured) EraseTyped(s_Vector3s, key); else EraseLegacy(key); }
        public static void EraseIntArray(string key) { if (Compat.EditorDialogsTagsMeasured) EraseTyped(s_IntArrays, key); else EraseLegacy(key); }
        public static void SetIntArray(string key, int[] value)
        {
            if (Compat.EditorDialogsTagsMeasured)
                SetTyped(s_IntArrays, key, value == null ? Array.Empty<int>() : (int[])value.Clone());
            else
                SetLegacy(key, value);
        }
        public static int[] GetIntArray(string key, int[] defaultValue)
        {
            if (Compat.EditorDialogsTagsMeasured)
                return s_IntArrays.TryGetValue(key ?? "", out var v) ? (int[])v.Clone() : defaultValue;
            return GetLegacy(key, defaultValue);
        }

        sealed class Snapshot
        {
            public int Version { get; set; } = 1;
            public bool Typed { get; set; }
            public Dictionary<string, int> Ints { get; set; }
            public Dictionary<string, int> FloatBits { get; set; }
            public Dictionary<string, string> Strings { get; set; }
            public Dictionary<string, int[]> Vector3Bits { get; set; }
            public Dictionary<string, int[]> IntArrays { get; set; }
            public Dictionary<string, LegacyEntry> Legacy { get; set; }
        }

        sealed class LegacyEntry
        {
            public string Kind { get; set; }
            public bool? BoolVal { get; set; }
            public int? IntVal { get; set; }
            public int? FloatBits { get; set; }
            public string StringVal { get; set; }
            public int[] Vector3Bits { get; set; }
            public int[] IntArrayVal { get; set; }
        }

        internal static void ClearAll()
        {
            s_Values.Clear();
            s_Floats.Clear();
            s_Ints.Clear();
            s_Strings.Clear();
            s_Vector3s.Clear();
            s_IntArrays.Clear();
        }

        /// <summary>Serializes all live <see cref="SessionState"/> entries so a relaunched session
        /// (after <see cref="EditorUtility.RequestScriptReload"/> or script recompilation) restores
        /// them before <c>[InitializeOnLoad]</c>. Returns null when empty.</summary>
        internal static string ExportSnapshot()
        {
            if (Compat.EditorDialogsTagsMeasured)
            {
                if (s_Ints.Count == 0 && s_Floats.Count == 0 && s_Strings.Count == 0
                    && s_Vector3s.Count == 0 && s_IntArrays.Count == 0)
                    return null;

                var snap = new Snapshot { Version = 1, Typed = true };
                if (s_Ints.Count > 0) snap.Ints = new Dictionary<string, int>(s_Ints);
                if (s_Floats.Count > 0)
                {
                    snap.FloatBits = new Dictionary<string, int>(s_Floats.Count);
                    foreach (var kv in s_Floats)
                        snap.FloatBits[kv.Key] = BitConverter.SingleToInt32Bits(kv.Value);
                }
                if (s_Strings.Count > 0) snap.Strings = new Dictionary<string, string>(s_Strings);
                if (s_Vector3s.Count > 0)
                {
                    snap.Vector3Bits = new Dictionary<string, int[]>(s_Vector3s.Count);
                    foreach (var kv in s_Vector3s)
                        snap.Vector3Bits[kv.Key] = new[]
                        {
                            BitConverter.SingleToInt32Bits(kv.Value.x),
                            BitConverter.SingleToInt32Bits(kv.Value.y),
                            BitConverter.SingleToInt32Bits(kv.Value.z),
                        };
                }
                if (s_IntArrays.Count > 0)
                {
                    snap.IntArrays = new Dictionary<string, int[]>(s_IntArrays.Count);
                    foreach (var kv in s_IntArrays)
                        snap.IntArrays[kv.Key] = kv.Value == null ? Array.Empty<int>() : (int[])kv.Value.Clone();
                }
                return JsonSerializer.Serialize(snap, s_SnapshotJson);
            }

            if (s_Values.Count == 0) return null;
            var legacy = new Dictionary<string, LegacyEntry>(s_Values.Count);
            foreach (var kv in s_Values)
            {
                switch (kv.Value)
                {
                    case bool b:
                        legacy[kv.Key] = new LegacyEntry { Kind = "bool", BoolVal = b };
                        break;
                    case int i:
                        legacy[kv.Key] = new LegacyEntry { Kind = "int", IntVal = i };
                        break;
                    case float f:
                        legacy[kv.Key] = new LegacyEntry { Kind = "float", FloatBits = BitConverter.SingleToInt32Bits(f) };
                        break;
                    case string s:
                        legacy[kv.Key] = new LegacyEntry { Kind = "string", StringVal = s };
                        break;
                    case Vector3 v:
                        legacy[kv.Key] = new LegacyEntry
                        {
                            Kind = "vector3",
                            Vector3Bits = new[]
                            {
                                BitConverter.SingleToInt32Bits(v.x),
                                BitConverter.SingleToInt32Bits(v.y),
                                BitConverter.SingleToInt32Bits(v.z),
                            },
                        };
                        break;
                    case int[] a:
                        legacy[kv.Key] = new LegacyEntry { Kind = "intArray", IntArrayVal = (int[])a.Clone() };
                        break;
                    case null:
                        legacy[kv.Key] = new LegacyEntry { Kind = "null" };
                        break;
                }
            }
            if (legacy.Count == 0) return null;
            return JsonSerializer.Serialize(new Snapshot { Version = 1, Typed = false, Legacy = legacy }, s_SnapshotJson);
        }

        /// <summary>Restores entries produced by <see cref="ExportSnapshot"/> at the start of a
        /// relaunched session, replacing any prior in-memory entries.</summary>
        internal static void RestoreSnapshot(string json)
        {
            ClearAll();
            if (string.IsNullOrEmpty(json)) return;
            Snapshot snap;
            try
            {
                snap = JsonSerializer.Deserialize<Snapshot>(json, s_SnapshotJson);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: ignoring invalid SessionState snapshot: {e.Message}");
                return;
            }
            if (snap == null || snap.Version != 1) return;

            if (snap.Typed)
            {
                if (snap.Ints != null)
                    foreach (var kv in snap.Ints) s_Ints[kv.Key] = kv.Value;
                if (snap.FloatBits != null)
                    foreach (var kv in snap.FloatBits) s_Floats[kv.Key] = BitConverter.Int32BitsToSingle(kv.Value);
                if (snap.Strings != null)
                    foreach (var kv in snap.Strings) s_Strings[kv.Key] = kv.Value ?? "";
                if (snap.Vector3Bits != null)
                    foreach (var kv in snap.Vector3Bits)
                        if (kv.Value is { Length: 3 } b)
                            s_Vector3s[kv.Key] = new Vector3(
                                BitConverter.Int32BitsToSingle(b[0]),
                                BitConverter.Int32BitsToSingle(b[1]),
                                BitConverter.Int32BitsToSingle(b[2]));
                if (snap.IntArrays != null)
                    foreach (var kv in snap.IntArrays)
                        s_IntArrays[kv.Key] = kv.Value == null ? Array.Empty<int>() : (int[])kv.Value.Clone();
                return;
            }

            if (snap.Legacy == null) return;
            foreach (var kv in snap.Legacy)
            {
                var entry = kv.Value;
                if (entry == null) continue;
                switch (entry.Kind)
                {
                    case "bool":
                        if (entry.BoolVal.HasValue) s_Values[kv.Key] = entry.BoolVal.Value;
                        break;
                    case "int":
                        if (entry.IntVal.HasValue) s_Values[kv.Key] = entry.IntVal.Value;
                        break;
                    case "float":
                        if (entry.FloatBits.HasValue) s_Values[kv.Key] = BitConverter.Int32BitsToSingle(entry.FloatBits.Value);
                        break;
                    case "string":
                        s_Values[kv.Key] = entry.StringVal;
                        break;
                    case "vector3":
                        if (entry.Vector3Bits is { Length: 3 } vb)
                            s_Values[kv.Key] = new Vector3(
                                BitConverter.Int32BitsToSingle(vb[0]),
                                BitConverter.Int32BitsToSingle(vb[1]),
                                BitConverter.Int32BitsToSingle(vb[2]));
                        break;
                    case "intArray":
                        s_Values[kv.Key] = entry.IntArrayVal == null ? null : (int[])entry.IntArrayVal.Clone();
                        break;
                    case "null":
                        s_Values[kv.Key] = null;
                        break;
                }
            }
        }
    }
}
