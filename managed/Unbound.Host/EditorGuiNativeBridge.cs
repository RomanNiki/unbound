using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;
using EditorSession = Unbound.Editor.EditorSession;
using EditorGuiStream = Unbound.Editor.EditorGuiStream;

namespace Unbound.Host;

/// <summary>
/// Direct binary/native FFI bridge for the Rust Editor GUI (<c>unbound-editor-ui</c>).
/// Serves all live panel reads (Scene Hierarchy, Project Asset List, Inspector Transform,
/// Component SerializedProperties, Custom Editor/PropertyDrawer IMGUI/UITK streams, Custom
/// EditorWindows, and Runtime/Render Stats) directly over binary buffers and fixed C structs
/// with zero JSON serialization or <c>EditMcpBridge</c> dispatch.
/// </summary>
public static unsafe class EditorGuiNativeBridge
{
    const uint MagicHierarchy = 0x31484255; // "UBH1"
    const uint MagicAssets = 0x31414255;    // "UBA1"
    const uint MagicProps = 0x31504255;     // "UBP1"
    const uint MagicGuiStream = 0x31474255; // "UBG1"
    const uint MagicWindows = 0x31574255;   // "UBW1"
    const uint MagicEvents = 0x56454255;    // "UBEV"

    const int MaxHierarchyDepth = 256;
    const int MaxValueDepth = 60;

    const byte ValNull = 0;
    const byte ValBool = 1;
    const byte ValI64 = 2;
    const byte ValF64 = 3;
    const byte ValString = 4;
    const byte ValArray = 5;
    const byte ValObject = 6;

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeTransformSnapshot
    {
        public byte Valid;
        public byte _Pad0;
        public byte _Pad1;
        public byte _Pad2;
        public float LocalPosX, LocalPosY, LocalPosZ;
        public float LocalEulerX, LocalEulerY, LocalEulerZ;
        public float LocalScaleX, LocalScaleY, LocalScaleZ;
        public float WorldPosX, WorldPosY, WorldPosZ;
        public float WorldEulerX, WorldEulerY, WorldEulerZ;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeRuntimeStats
    {
        public uint DrawCalls;
        public uint Batches;
        public uint SetPassCalls;
        public uint FrameCount;
        public ulong Triangles;
        public ulong Vertices;
        public double ManagedHeapMb;
        public float Fps;
        public float FrameTimeMs;
        public float DeltaTimeMs;
        public uint GcGen0;
        public uint GcGen1;
        public uint GcGen2;
        public uint GameObjectCount;
        public uint ActiveCameraCount;
        public uint ActiveAudioSourceCount;
        public uint PlayingAudioSourceCount;
        public uint RigidbodyCount;
        public uint Rigidbody2DCount;
        public uint ScreenWidth;
        public uint ScreenHeight;
    }

    // Reusable pooled scratch streams to avoid per-read managed array churn on the main thread.
    static readonly MemoryStream s_Scratch = new(65536);
    static readonly MemoryStream s_BodyScratch = new(65536);

    sealed class CachedInspectorEditor
    {
        internal UnityEditor.Editor? Editor;
        internal Object? Target;
        internal Type? EditorType;
        internal VisualElement? UitkRoot;
        internal Panel? UitkPanel;
        internal bool CheckedUitk;
    }

    const int MaxCachedEditors = 64;
    static readonly Dictionary<int, CachedInspectorEditor> s_CustomEditors = new();
    static int s_CustomEditorsDomainGen = -1;
    static long s_CustomEditorsSessionGen = -1;

    sealed class StringTable
    {
        readonly Dictionary<string, uint> _map = new(StringComparer.Ordinal);
        readonly List<string> _list = new(64);

        public void Clear()
        {
            _map.Clear();
            _list.Clear();
        }

        public uint Intern(string? value)
        {
            value ??= "";
            if (_map.TryGetValue(value, out uint idx))
                return idx;
            idx = (uint)_list.Count;
            _list.Add(value);
            _map[value] = idx;
            return idx;
        }

        public void WriteTo(BinaryWriter w)
        {
            w.Write((uint)_list.Count);
            for (int i = 0; i < _list.Count; i++)
                WriteUtf8(w, _list[i]);
        }
    }

    static readonly StringTable s_Strings = new();

    static void WriteUtf8(BinaryWriter w, string? s)
    {
        if (string.IsNullOrEmpty(s))
        {
            w.Write((uint)0);
            return;
        }
        int byteCount = Encoding.UTF8.GetByteCount(s);
        w.Write((uint)byteCount);
        if (byteCount <= 512)
        {
            Span<byte> buf = stackalloc byte[byteCount];
            Encoding.UTF8.GetBytes(s, buf);
            w.Write(buf);
        }
        else
        {
            w.Write(Encoding.UTF8.GetBytes(s));
        }
    }

    static void ExportBuffer(MemoryStream stream, byte** outPtr, int* outLen)
    {
        int len = (int)stream.Length;
        if (len <= 0)
        {
            *outPtr = null;
            *outLen = 0;
            return;
        }
        byte* native = (byte*)NativeMemory.Alloc((nuint)len);
        stream.GetBuffer().AsSpan(0, len).CopyTo(new Span<byte>(native, len));
        *outPtr = native;
        *outLen = len;
    }

    [UnmanagedCallersOnly]
    public static void FreeBuffer(byte* ptr)
    {
        if (ptr != null)
            NativeMemory.Free(ptr);
    }

    // ── 1. Scene Hierarchy (binary "UBH1", string-interned, zero GlobalObjectId / JSON) ─────────

    [UnmanagedCallersOnly]
    public static int ReadHierarchy(byte** outPtr, int* outLen)
    {
        if (outPtr == null || outLen == null) return 1;
        *outPtr = null;
        *outLen = 0;
        try
        {
            s_Strings.Clear();
            s_BodyScratch.SetLength(0);
            using (var body = new BinaryWriter(s_BodyScratch, Encoding.UTF8, leaveOpen: true))
            {
                bool isPlaying = EditorSession.IsPlaying;
                var loaded = SceneRegistry.Loaded;
                int sceneCount = 0;
                for (int i = 0; i < loaded.Count; i++)
                {
                    var s = loaded[i];
                    if (s != null && !SceneRegistry.IsDontDestroyOnLoad(s))
                        sceneCount++;
                }
                body.Write((uint)sceneCount);
                for (int i = 0; i < loaded.Count; i++)
                {
                    var s = loaded[i];
                    if (s == null || SceneRegistry.IsDontDestroyOnLoad(s))
                        continue;
                    WriteUtf8(body, s.Name);
                    WriteUtf8(body, s.Path);
                    byte sFlags = 0;
                    if (s.IsLoaded) sFlags |= 1;
                    if (s.IsDirty) sFlags |= 2;
                    if (ReferenceEquals(s, SceneRegistry.Active)) sFlags |= 4;
                    body.Write(sFlags);
                    if (!s.IsLoaded)
                    {
                        body.Write((uint)0);
                        continue;
                    }
                    int validRoots = 0;
                    for (int r = 0; r < s.Roots.Count; r++)
                    {
                        var root = s.Roots[r];
                        if (root != null && !root.m_Destroyed)
                            validRoots++;
                    }
                    body.Write((uint)validRoots);
                    for (int r = 0; r < s.Roots.Count; r++)
                    {
                        var root = s.Roots[r];
                        if (root == null || root.m_Destroyed)
                            continue;
                        WriteGameObject(body, root, isPlaying, inheritedPrefabPathIdx: uint.MaxValue);
                    }
                }
                body.Flush();
            }

            s_Scratch.SetLength(0);
            using (var header = new BinaryWriter(s_Scratch, Encoding.UTF8, leaveOpen: true))
            {
                header.Write(MagicHierarchy);
                header.Write((ulong)EditorSession.SessionGeneration);
                s_Strings.WriteTo(header);
                header.Flush();
            }
            s_BodyScratch.WriteTo(s_Scratch);
            ExportBuffer(s_Scratch, outPtr, outLen);
            return 0;
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"EditorGuiNativeBridge.ReadHierarchy failed: {e}");
            return 1;
        }
    }

    static void WriteGameObject(BinaryWriter w, GameObject go, bool isPlaying, uint inheritedPrefabPathIdx, int depth = 0)
    {
        w.Write(go.GetInstanceID());
        WriteUtf8(w, go.m_Name);
        w.Write(s_Strings.Intern(go.m_Tag ?? "Untagged"));
        w.Write(go.m_Layer);

        bool isPrefabInst = !isPlaying && PrefabUtility.IsPartOfPrefabInstance(go);
        uint prefabPathIdx = uint.MaxValue;
        if (isPrefabInst)
        {
            if (inheritedPrefabPathIdx != uint.MaxValue && !PrefabUtility.IsAnyPrefabInstanceRoot(go))
            {
                prefabPathIdx = inheritedPrefabPathIdx;
            }
            else
            {
                string? p = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go);
                if (!string.IsNullOrEmpty(p))
                    prefabPathIdx = s_Strings.Intern(p);
            }
        }

        byte flags = 0;
        if (go.activeSelf) flags |= 1;
        if (go.activeInHierarchy) flags |= 2;
        if (go.isStatic) flags |= 4;
        if (isPrefabInst) flags |= 8;
        w.Write(flags);
        w.Write(prefabPathIdx);

        int compCount = 0;
        var comps = go.m_Components;
        for (int i = 0; i < comps.Count; i++)
        {
            var c = comps[i];
            if (c != null && !c.m_Destroyed)
                compCount++;
        }
        w.Write((uint)compCount);
        for (int i = 0; i < comps.Count; i++)
        {
            var c = comps[i];
            if (c == null || c.m_Destroyed)
                continue;
            w.Write(c.GetInstanceID());
            var ct = c.GetType();
            w.Write(s_Strings.Intern(ct.FullName ?? ct.Name));
            byte enabledState = c is Behaviour b ? (b.enabled ? (byte)2 : (byte)1)
                : c is Renderer r ? (r.enabled ? (byte)2 : (byte)1)
                : c is Collider col ? (col.enabled ? (byte)2 : (byte)1)
                : (byte)0;
            w.Write(enabledState);
        }

        var tr = go.m_Transform;
        int childCount = 0;
        if (tr != null && depth < MaxHierarchyDepth)
        {
            for (int i = 0; i < tr.m_Children.Count; i++)
            {
                var childGo = tr.m_Children[i]?.m_GameObject;
                if (childGo != null && !childGo.m_Destroyed)
                    childCount++;
            }
        }
        w.Write((uint)childCount);
        if (tr != null && depth < MaxHierarchyDepth)
        {
            for (int i = 0; i < tr.m_Children.Count; i++)
            {
                var childGo = tr.m_Children[i]?.m_GameObject;
                if (childGo == null || childGo.m_Destroyed)
                    continue;
                WriteGameObject(w, childGo, isPlaying, prefabPathIdx, depth + 1);
            }
        }
    }

    // ── 2. Project Asset List (binary "UBA1", string-interned, zero JSON) ───────────────────────

    [UnmanagedCallersOnly]
    public static int ReadAssetList(int limit, byte** outPtr, int* outLen)
    {
        if (outPtr == null || outLen == null) return 1;
        *outPtr = null;
        *outLen = 0;
        try
        {
            int clampedLimit = Math.Clamp(limit > 0 ? limit : 5000, 1, 50000);
            var allPaths = AssetDatabase.GetAllAssetPaths();
            var filtered = new List<string>(allPaths.Length);
            for (int i = 0; i < allPaths.Length; i++)
            {
                var p = allPaths[i];
                if (!string.IsNullOrEmpty(p))
                    filtered.Add(p);
            }
            filtered.Sort(StringComparer.OrdinalIgnoreCase);
            int count = Math.Min(filtered.Count, clampedLimit);

            s_Strings.Clear();
            s_BodyScratch.SetLength(0);
            using (var body = new BinaryWriter(s_BodyScratch, Encoding.UTF8, leaveOpen: true))
            {
                body.Write((uint)count);
                for (int i = 0; i < count; i++)
                {
                    var p = filtered[i];
                    bool isFolder = AssetDatabase.IsValidFolder(p);
                    var mainType = AssetDatabase.GetMainAssetTypeAtPath(p);
                    string typeName = mainType?.Name ?? (isFolder ? "DefaultAsset" : "Object");
                    WriteUtf8(body, p);
                    WriteUtf8(body, AssetDatabase.AssetPathToGUID(p));
                    body.Write(s_Strings.Intern(typeName));
                    body.Write(isFolder ? (byte)1 : (byte)0);
                }
                body.Flush();
            }

            s_Scratch.SetLength(0);
            using (var header = new BinaryWriter(s_Scratch, Encoding.UTF8, leaveOpen: true))
            {
                header.Write(MagicAssets);
                s_Strings.WriteTo(header);
                header.Flush();
            }
            s_BodyScratch.WriteTo(s_Scratch);
            ExportBuffer(s_Scratch, outPtr, outLen);
            return 0;
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"EditorGuiNativeBridge.ReadAssetList failed: {e}");
            return 1;
        }
    }

    // ── 3. Inspector Transform (fixed #[repr(C)] struct, zero heap allocs, zero JSON) ───────────

    [UnmanagedCallersOnly]
    public static int ReadTransform(int instanceId, NativeTransformSnapshot* outSnap)
    {
        if (outSnap == null) return 1;
        *outSnap = default;
        try
        {
            var obj = ObjectRegistry.FindById(instanceId);
            Transform? tr = obj switch
            {
                GameObject go when !go.m_Destroyed => go.m_Transform,
                Transform t when !t.m_Destroyed => t,
                Component c when !c.m_Destroyed => c.m_GameObject?.m_Transform,
                _ => null,
            };
            if (tr == null || tr.m_Destroyed)
                return 0;

            Vector3 lp = tr.localPosition;
            Vector3 le = tr.localEulerAngles;
            Vector3 ls = tr.localScale;
            Vector3 wp = tr.position;
            Vector3 we = tr.eulerAngles;
            outSnap->Valid = 1;
            outSnap->LocalPosX = lp.x; outSnap->LocalPosY = lp.y; outSnap->LocalPosZ = lp.z;
            outSnap->LocalEulerX = le.x; outSnap->LocalEulerY = le.y; outSnap->LocalEulerZ = le.z;
            outSnap->LocalScaleX = ls.x; outSnap->LocalScaleY = ls.y; outSnap->LocalScaleZ = ls.z;
            outSnap->WorldPosX = wp.x; outSnap->WorldPosY = wp.y; outSnap->WorldPosZ = wp.z;
            outSnap->WorldEulerX = we.x; outSnap->WorldEulerY = we.y; outSnap->WorldEulerZ = we.z;
            return 0;
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"EditorGuiNativeBridge.ReadTransform failed: {e}");
            return 1;
        }
    }

    // ── 4. Component SerializedProperties (binary "UBP1", tagged values, zero JSON) ─────────────

    [UnmanagedCallersOnly]
    public static int ReadComponentProperties(int instanceId, byte** outPtr, int* outLen)
    {
        if (outPtr == null || outLen == null) return 1;
        *outPtr = null;
        *outLen = 0;
        try
        {
            var target = ObjectRegistry.FindById(instanceId);
            if (target == null || target.m_Destroyed)
                return 0;

            using var so = new SerializedObject(target);
            so.Update();
            var props = new List<(string path, string name, string propType, string typeName, bool isArray, SerializedProperty prop)>();
            var it = so.GetIterator();
            bool enterChildren = true;
            while (it.NextVisible(enterChildren))
            {
                enterChildren = false;
                props.Add((
                    it.propertyPath ?? "",
                    it.name ?? "",
                    it.propertyType.ToString(),
                    it.type ?? "",
                    it.isArray && it.propertyType != SerializedPropertyType.String,
                    it.Copy()));
            }

            s_Scratch.SetLength(0);
            using (var w = new BinaryWriter(s_Scratch, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicProps);
                w.Write((uint)props.Count);
                for (int i = 0; i < props.Count; i++)
                {
                    var p = props[i];
                    WriteUtf8(w, p.path);
                    WriteUtf8(w, p.name);
                    WriteUtf8(w, p.propType);
                    WriteUtf8(w, p.typeName);
                    w.Write(p.isArray ? (byte)1 : (byte)0);
                    WriteSerializedPropertyValue(w, p.prop);
                }
                w.Flush();
            }
            ExportBuffer(s_Scratch, outPtr, outLen);
            return 0;
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"EditorGuiNativeBridge.ReadComponentProperties failed: {e}");
            return 1;
        }
    }

    static void WriteSerializedPropertyValue(BinaryWriter w, SerializedProperty? prop, int depth = 0)
    {
        if (prop == null || depth >= MaxValueDepth)
        {
            w.Write(ValNull);
            return;
        }
        if (prop.isArray && prop.propertyType != SerializedPropertyType.String)
        {
            w.Write(ValArray);
            int count = prop.arraySize;
            w.Write((uint)count);
            for (int i = 0; i < count; i++)
                WriteSerializedPropertyValue(w, prop.GetArrayElementAtIndex(i), depth + 1);
            return;
        }

        switch (prop.propertyType)
        {
            case SerializedPropertyType.Integer:
                w.Write(ValI64);
                w.Write(prop.type == "long" || prop.type == "int64" ? prop.longValue : (long)prop.intValue);
                break;
            case SerializedPropertyType.Boolean:
                w.Write(ValBool);
                w.Write(prop.boolValue ? (byte)1 : (byte)0);
                break;
            case SerializedPropertyType.Float:
                w.Write(ValF64);
                w.Write(prop.type == "double" ? prop.doubleValue : (double)prop.floatValue);
                break;
            case SerializedPropertyType.String:
                w.Write(ValString);
                WriteUtf8(w, prop.stringValue ?? "");
                break;
            case SerializedPropertyType.Color:
            {
                var c = prop.colorValue;
                w.Write(ValObject);
                w.Write((uint)4);
                WriteKVFloat(w, "r", c.r);
                WriteKVFloat(w, "g", c.g);
                WriteKVFloat(w, "b", c.b);
                WriteKVFloat(w, "a", c.a);
                break;
            }
            case SerializedPropertyType.ObjectReference:
                WriteObjectReferenceValue(w, prop.objectReferenceValue);
                break;
            case SerializedPropertyType.LayerMask:
            case SerializedPropertyType.ArraySize:
                w.Write(ValI64);
                w.Write((long)prop.intValue);
                break;
            case SerializedPropertyType.Enum:
            {
                var names = prop.enumNames;
                int idx = prop.enumValueIndex;
                string? name = (names != null && idx >= 0 && idx < names.Length) ? names[idx] : null;
                w.Write(ValObject);
                w.Write((uint)3);
                WriteKVI64(w, "index", idx);
                WriteKVI64(w, "value", prop.intValue);
                WriteUtf8(w, "name");
                if (name == null) w.Write(ValNull);
                else { w.Write(ValString); WriteUtf8(w, name); }
                break;
            }
            case SerializedPropertyType.Vector2:
            {
                var v = prop.vector2Value;
                w.Write(ValObject);
                w.Write((uint)2);
                WriteKVFloat(w, "x", v.x);
                WriteKVFloat(w, "y", v.y);
                break;
            }
            case SerializedPropertyType.Vector3:
            {
                var v = prop.vector3Value;
                w.Write(ValObject);
                w.Write((uint)3);
                WriteKVFloat(w, "x", v.x);
                WriteKVFloat(w, "y", v.y);
                WriteKVFloat(w, "z", v.z);
                break;
            }
            case SerializedPropertyType.Vector4:
            {
                var v = prop.vector4Value;
                w.Write(ValObject);
                w.Write((uint)4);
                WriteKVFloat(w, "x", v.x);
                WriteKVFloat(w, "y", v.y);
                WriteKVFloat(w, "z", v.z);
                WriteKVFloat(w, "w", v.w);
                break;
            }
            case SerializedPropertyType.Quaternion:
            {
                var q = prop.quaternionValue;
                w.Write(ValObject);
                w.Write((uint)4);
                WriteKVFloat(w, "x", q.x);
                WriteKVFloat(w, "y", q.y);
                WriteKVFloat(w, "z", q.z);
                WriteKVFloat(w, "w", q.w);
                break;
            }
            case SerializedPropertyType.Rect:
            {
                var r = prop.rectValue;
                w.Write(ValObject);
                w.Write((uint)4);
                WriteKVFloat(w, "x", r.x);
                WriteKVFloat(w, "y", r.y);
                WriteKVFloat(w, "width", r.width);
                WriteKVFloat(w, "height", r.height);
                break;
            }
            case SerializedPropertyType.Vector2Int:
            {
                var v = prop.vector2IntValue;
                w.Write(ValObject);
                w.Write((uint)2);
                WriteKVI64(w, "x", v.x);
                WriteKVI64(w, "y", v.y);
                break;
            }
            case SerializedPropertyType.Vector3Int:
            {
                var v = prop.vector3IntValue;
                w.Write(ValObject);
                w.Write((uint)3);
                WriteKVI64(w, "x", v.x);
                WriteKVI64(w, "y", v.y);
                WriteKVI64(w, "z", v.z);
                break;
            }
            case SerializedPropertyType.RectInt:
            {
                var r = prop.rectIntValue;
                w.Write(ValObject);
                w.Write((uint)4);
                WriteKVI64(w, "x", r.x);
                WriteKVI64(w, "y", r.y);
                WriteKVI64(w, "width", r.width);
                WriteKVI64(w, "height", r.height);
                break;
            }
            case SerializedPropertyType.Bounds:
            {
                var b = prop.boundsValue;
                w.Write(ValObject);
                w.Write((uint)2);
                WriteUtf8(w, "center");
                w.Write(ValObject); w.Write((uint)3);
                WriteKVFloat(w, "x", b.center.x); WriteKVFloat(w, "y", b.center.y); WriteKVFloat(w, "z", b.center.z);
                WriteUtf8(w, "size");
                w.Write(ValObject); w.Write((uint)3);
                WriteKVFloat(w, "x", b.size.x); WriteKVFloat(w, "y", b.size.y); WriteKVFloat(w, "z", b.size.z);
                break;
            }
            case SerializedPropertyType.BoundsInt:
            {
                var b = prop.boundsIntValue;
                w.Write(ValObject);
                w.Write((uint)2);
                WriteUtf8(w, "position");
                w.Write(ValObject); w.Write((uint)3);
                WriteKVI64(w, "x", b.position.x); WriteKVI64(w, "y", b.position.y); WriteKVI64(w, "z", b.position.z);
                WriteUtf8(w, "size");
                w.Write(ValObject); w.Write((uint)3);
                WriteKVI64(w, "x", b.size.x); WriteKVI64(w, "y", b.size.y); WriteKVI64(w, "z", b.size.z);
                break;
            }
            case SerializedPropertyType.Character:
                w.Write(ValString);
                WriteUtf8(w, ((char)prop.intValue).ToString());
                break;
            case SerializedPropertyType.Hash128:
                w.Write(ValString);
                WriteUtf8(w, prop.hash128Value.ToString());
                break;
            case SerializedPropertyType.AnimationCurve:
                WriteAnimationCurveValue(w, prop.animationCurveValue);
                break;
            case SerializedPropertyType.Gradient:
                WriteGradientValue(w, prop.gradientValue);
                break;
            case SerializedPropertyType.Generic:
            case SerializedPropertyType.ManagedReference:
            {
                var children = new List<(string name, SerializedProperty prop)>();
                var child = prop.Copy();
                var end = prop.GetEndProperty();
                if (child.Next(true))
                {
                    int childDepth = prop.depth + 1;
                    while (!SerializedProperty.EqualContents(child, end))
                    {
                        if (child.depth == childDepth)
                            children.Add((child.name ?? "", child.Copy()));
                        if (!child.Next(false)) break;
                    }
                }
                w.Write(ValObject);
                w.Write((uint)children.Count);
                for (int i = 0; i < children.Count; i++)
                {
                    WriteUtf8(w, children[i].name);
                    WriteSerializedPropertyValue(w, children[i].prop, depth + 1);
                }
                break;
            }
            default:
                w.Write(ValString);
                WriteUtf8(w, prop.propertyType.ToString());
                break;
        }
    }

    static void WriteKVFloat(BinaryWriter w, string key, double v)
    {
        WriteUtf8(w, key);
        w.Write(ValF64);
        w.Write(v);
    }

    static void WriteKVI64(BinaryWriter w, string key, long v)
    {
        WriteUtf8(w, key);
        w.Write(ValI64);
        w.Write(v);
    }

    static void WriteKVStr(BinaryWriter w, string key, string? v)
    {
        WriteUtf8(w, key);
        if (v == null)
        {
            w.Write(ValNull);
        }
        else
        {
            w.Write(ValString);
            WriteUtf8(w, v);
        }
    }

    static void WriteObjectReferenceValue(BinaryWriter w, Object? obj)
    {
        if (obj == null || obj.m_Destroyed)
        {
            w.Write(ValNull);
            return;
        }
        string? assetPath = null;
        string? guid = null;
        if (AssetDatabaseRuntime.TryGetLocation(obj, out var locGuid, out _))
        {
            guid = locGuid;
            try { assetPath = AssetDatabase.GetAssetPath(obj); } catch { }
        }
        else if (!string.IsNullOrEmpty(ProjectInfo.ProjectPath))
        {
            try
            {
                assetPath = AssetDatabase.GetAssetPath(obj);
                if (!string.IsNullOrEmpty(assetPath))
                    guid = AssetDatabase.AssetPathToGUID(assetPath);
            }
            catch { }
        }
        w.Write(ValObject);
        w.Write((uint)6);
        WriteKVStr(w, "id", $"obj:{EditorSession.SessionGeneration}:{obj.GetInstanceID()}");
        WriteKVI64(w, "instanceId", obj.GetInstanceID());
        WriteKVStr(w, "name", obj.name ?? "");
        WriteKVStr(w, "type", obj.GetType().FullName ?? obj.GetType().Name);
        WriteKVStr(w, "assetPath", string.IsNullOrEmpty(assetPath) ? null : assetPath);
        WriteKVStr(w, "guid", string.IsNullOrEmpty(guid) ? null : guid);
    }

    static void WriteAnimationCurveValue(BinaryWriter w, AnimationCurve? curve)
    {
        if (curve == null)
        {
            w.Write(ValNull);
            return;
        }
        var keys = curve.keys;
        w.Write(ValObject);
        w.Write((uint)3);
        WriteKVStr(w, "preWrapMode", curve.preWrapMode.ToString());
        WriteKVStr(w, "postWrapMode", curve.postWrapMode.ToString());
        WriteUtf8(w, "keys");
        w.Write(ValArray);
        w.Write((uint)keys.Length);
        for (int i = 0; i < keys.Length; i++)
        {
            var k = keys[i];
            w.Write(ValObject);
            w.Write((uint)7);
            WriteKVFloat(w, "time", k.time);
            WriteKVFloat(w, "value", k.value);
            WriteKVFloat(w, "inTangent", k.inTangent);
            WriteKVFloat(w, "outTangent", k.outTangent);
            WriteKVFloat(w, "inWeight", k.inWeight);
            WriteKVFloat(w, "outWeight", k.outWeight);
            WriteKVStr(w, "weightedMode", k.weightedMode.ToString());
        }
    }

    static void WriteGradientValue(BinaryWriter w, Gradient? g)
    {
        if (g == null)
        {
            w.Write(ValNull);
            return;
        }
        var cks = g.colorKeys;
        var aks = g.alphaKeys;
        w.Write(ValObject);
        w.Write((uint)3);
        WriteKVStr(w, "mode", g.mode.ToString());
        WriteUtf8(w, "colorKeys");
        w.Write(ValArray);
        w.Write((uint)cks.Length);
        for (int i = 0; i < cks.Length; i++)
        {
            var ck = cks[i];
            w.Write(ValObject);
            w.Write((uint)2);
            WriteUtf8(w, "color");
            w.Write(ValObject); w.Write((uint)4);
            WriteKVFloat(w, "r", ck.color.r); WriteKVFloat(w, "g", ck.color.g);
            WriteKVFloat(w, "b", ck.color.b); WriteKVFloat(w, "a", ck.color.a);
            WriteKVFloat(w, "time", ck.time);
        }
        WriteUtf8(w, "alphaKeys");
        w.Write(ValArray);
        w.Write((uint)aks.Length);
        for (int i = 0; i < aks.Length; i++)
        {
            var ak = aks[i];
            w.Write(ValObject);
            w.Write((uint)2);
            WriteKVFloat(w, "alpha", ak.alpha);
            WriteKVFloat(w, "time", ak.time);
        }
    }

    // ── 5. Custom Editor / PropertyDrawer Inspector Stream (binary "UBG1", zero JSON) ──────────

    static void ClearCustomEditorCache()
    {
        foreach (var entry in s_CustomEditors.Values)
            DisposeCachedEditor(entry);
        s_CustomEditors.Clear();
        s_CustomEditorsDomainGen = GameDomain.Generation;
        s_CustomEditorsSessionGen = EditorSession.SessionGeneration;
    }

    static void DisposeCachedEditor(CachedInspectorEditor entry)
    {
        try { entry.UitkRoot?.RemoveFromHierarchy(); } catch { }
        try { entry.UitkPanel?.Dispose(); } catch { }
        entry.UitkRoot = null;
        entry.UitkPanel = null;
        if (entry.Editor != null && !entry.Editor.m_Destroyed)
        {
            try { Object.DestroyImmediate(entry.Editor); } catch { }
        }
        entry.Editor = null;
    }

    static bool IsBuiltInRenderPipelineEditor(Type? editorType)
    {
        for (var t = editorType; t != null && t != typeof(UnityEditor.Editor); t = t.BaseType)
        {
            string ns = t.Namespace ?? "";
            if (ns.StartsWith("UnityEditor.Rendering.", StringComparison.Ordinal)
                || ns.StartsWith("UnityEditor.Universal", StringComparison.Ordinal)
                || string.Equals(t.FullName, "UnityEditor.CameraEditor", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    static readonly Dictionary<Type, bool> s_CustomDrawerCache = new();
    static int s_CustomDrawerCacheDomainGen = -1;

    static bool HasCustomPropertyDrawer(Object target)
    {
        if (target == null || target.m_Destroyed) return false;
        if (target is not MonoBehaviour && target is not ScriptableObject) return false;
        int domainGen = GameDomain.Generation;
        if (s_CustomDrawerCacheDomainGen != domainGen)
        {
            s_CustomDrawerCache.Clear();
            s_CustomDrawerCacheDomainGen = domainGen;
        }
        var targetType = target.GetType();
        if (s_CustomDrawerCache.TryGetValue(targetType, out bool cached))
            return cached;

        bool found = false;
        using (var so = new SerializedObject(target))
        {
            if (so.isValid)
            {
                var it = so.GetIterator();
                int visited = 0;
                for (bool enter = true; it.NextVisible(enter) && visited < 256; enter = false, visited++)
                {
                    if (it.propertyPath == "m_Script") continue;
                    var drawers = DrawerDispatch.For(it);
                    if (drawers.PropertyDrawers != null)
                    {
                        for (int i = 0; i < drawers.PropertyDrawers.Count; i++)
                            if (DrawerNesting.IsGameDrawer(drawers.PropertyDrawers[i]))
                            {
                                found = true;
                                break;
                            }
                    }
                    if (!found && drawers.Decorators != null)
                    {
                        for (int i = 0; i < drawers.Decorators.Count; i++)
                            if (DrawerNesting.IsGameDrawer(drawers.Decorators[i]))
                            {
                                found = true;
                                break;
                            }
                    }
                    if (found) break;
                }
            }
        }
        s_CustomDrawerCache[targetType] = found;
        return found;
    }

    static CachedInspectorEditor? GetOrCreateCustomEditor(Object target, Type? explicitEditorType)
    {
        if (s_CustomEditorsDomainGen != GameDomain.Generation
            || s_CustomEditorsSessionGen != EditorSession.SessionGeneration)
        {
            ClearCustomEditorCache();
        }
        int id = target.GetInstanceID();
        if (s_CustomEditors.TryGetValue(id, out var cached))
        {
            if (cached.Editor != null && !cached.Editor.m_Destroyed
                && ReferenceEquals(cached.Target, target)
                && (explicitEditorType == null || cached.EditorType == explicitEditorType))
            {
                return cached;
            }
            DisposeCachedEditor(cached);
            s_CustomEditors.Remove(id);
        }
        if (s_CustomEditors.Count >= MaxCachedEditors)
            ClearCustomEditorCache();

        var editor = explicitEditorType != null
            ? UnityEditor.Editor.CreateEditor(target, explicitEditorType)
            : UnityEditor.Editor.CreateEditor(target);
        if (editor == null) return null;

        var entry = new CachedInspectorEditor
        {
            Editor = editor,
            Target = target,
            EditorType = editor.GetType(),
        };
        s_CustomEditors[id] = entry;
        return entry;
    }

    static readonly List<GuiStreamEvent> s_EmptyEvents = new(0);

    static void MarkObjectSceneDirty(Object target)
    {
        if (EditorSession.IsPlaying || target == null || target.m_Destroyed) return;
        GameObject? go = target as GameObject ?? (target as Component)?.m_GameObject;
        if (go != null)
        {
            var scene = SceneRegistry.Get(go.m_Scene);
            if (scene != null) scene.IsDirty = true;
        }
        EditorUtility.SetDirty(target);
    }

    static int EvaluateInspectorCustomGui(int instanceId, List<GuiStreamEvent> events, byte** outPtr, int* outLen)
    {
        var target = ObjectRegistry.FindById(instanceId);
        if (target == null || target.m_Destroyed)
            return 0;

        Type? customEditorType = CustomEditorAttributes.FindCustomEditorTypeByType(target.GetType(), multiEdit: false);
        bool isBuiltinRp = IsBuiltInRenderPipelineEditor(customEditorType);
        bool isUserCustomEditor = customEditorType != null
            && customEditorType.Assembly != typeof(UnityEditor.Editor).Assembly
            && !isBuiltinRp;
        bool hasCustomDrawer = !isUserCustomEditor && HasCustomPropertyDrawer(target);

        // Fast path: 0 bytes allocated for components without custom editors/drawers.
        if (!isUserCustomEditor && !hasCustomDrawer)
            return 0;

        var entry = GetOrCreateCustomEditor(target, isUserCustomEditor ? customEditorType : null);
        if (entry == null || entry.Editor == null)
            return 0;

        string editorTypeName = entry.EditorType?.FullName ?? entry.Editor.GetType().FullName ?? "";
        List<GuiStreamCommand> cmds;
        string? errorMsg = null;
        try
        {
            if (!entry.CheckedUitk)
            {
                entry.CheckedUitk = true;
                var uitk = entry.Editor.CreateInspectorGUI();
                if (uitk != null)
                {
                    entry.UitkRoot = uitk;
                    entry.UitkPanel = new Panel(entry.Editor, ContextType.Editor, EventDispatcher.CreateDefault());
                    entry.UitkPanel.visualTree.Add(uitk);
                    var so = entry.Editor.GetSerializedObjectInternal();
                    if (so != null) BindingExtensions.Bind(uitk, so);
                }
            }
            bool changed;
            if (entry.UitkRoot != null)
            {
                cmds = EditorGuiStream.RecordVisualElement(
                    entry.UitkRoot,
                    entry.Editor.GetSerializedObjectInternal(),
                    entry.Editor.GetInstanceID(),
                    events,
                    out changed);
            }
            else
            {
                cmds = EditorGuiStream.Record(
                    entry.Editor.GetInstanceID(),
                    events,
                    () => entry.Editor.OnInspectorGUI(),
                    out changed);
            }
            if (changed)
                MarkObjectSceneDirty(target);
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            cmds = new List<GuiStreamCommand>();
            errorMsg = tie.InnerException.Message;
        }
        catch (Exception ex)
        {
            cmds = new List<GuiStreamCommand>();
            errorMsg = ex.Message;
        }

        WriteGuiStreamSnapshot(hasCustomEditor: true, editorTypeName, title: "", errorMsg, cmds, outPtr, outLen);
        return 0;
    }

    [UnmanagedCallersOnly]
    public static int ReadInspectorCustomGui(int instanceId, byte** outPtr, int* outLen)
    {
        if (outPtr == null || outLen == null) return 1;
        *outPtr = null;
        *outLen = 0;
        try
        {
            return EvaluateInspectorCustomGui(instanceId, s_EmptyEvents, outPtr, outLen);
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"EditorGuiNativeBridge.ReadInspectorCustomGui failed: {e}");
            return 1;
        }
    }

    [UnmanagedCallersOnly]
    public static int DispatchInspectorCustomGuiEvents(int instanceId, byte* eventsPtr, int eventsLen, byte** outPtr, int* outLen)
    {
        if (outPtr == null || outLen == null) return 1;
        *outPtr = null;
        *outLen = 0;
        try
        {
            var events = DecodeGuiEvents(eventsPtr, eventsLen);
            return EvaluateInspectorCustomGui(instanceId, events, outPtr, outLen);
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"EditorGuiNativeBridge.DispatchInspectorCustomGuiEvents failed: {e}");
            return 1;
        }
    }

    // ── 6. Custom EditorWindows list & render stream (binary "UBW1" / "UBG1", zero JSON) ────────

    static string WindowTitle(EditorWindow window)
    {
        if (window.titleContent != null && !string.IsNullOrEmpty(window.titleContent.text))
            return window.titleContent.text;
        return window.GetType().Name;
    }

    [UnmanagedCallersOnly]
    public static int ReadCustomWindows(byte** outPtr, int* outLen)
    {
        if (outPtr == null || outLen == null) return 1;
        *outPtr = null;
        *outLen = 0;
        try
        {
            var open = EditorWindow.OpenWindows;
            if (open.Count == 0)
                return 0;

            int validCount = 0;
            for (int i = 0; i < open.Count; i++)
            {
                var w = open[i];
                if (w != null && !w.m_Destroyed) validCount++;
            }
            if (validCount == 0)
                return 0;

            s_Scratch.SetLength(0);
            using (var writer = new BinaryWriter(s_Scratch, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MagicWindows);
                writer.Write((ulong)EditorSession.SessionGeneration);
                writer.Write((uint)validCount);
                for (int i = 0; i < open.Count; i++)
                {
                    var w = open[i];
                    if (w == null || w.m_Destroyed) continue;
                    writer.Write(w.GetInstanceID());
                    WriteUtf8(writer, w.GetType().FullName ?? w.GetType().Name);
                    WriteUtf8(writer, WindowTitle(w));
                }
                writer.Flush();
            }
            ExportBuffer(s_Scratch, outPtr, outLen);
            return 0;
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"EditorGuiNativeBridge.ReadCustomWindows failed: {e}");
            return 1;
        }
    }

    static int EvaluateCustomWindow(int instanceId, List<GuiStreamEvent> events, byte** outPtr, int* outLen)
    {
        EditorWindow? win = null;
        var open = EditorWindow.OpenWindows;
        for (int i = 0; i < open.Count; i++)
        {
            var w = open[i];
            if (w != null && !w.m_Destroyed && w.GetInstanceID() == instanceId)
            {
                win = w;
                break;
            }
        }
        if (win == null)
            return 0;

        string title = WindowTitle(win);
        string typeName = win.GetType().FullName ?? win.GetType().Name;
        List<GuiStreamCommand> cmds;
        string? errorMsg = null;
        try
        {
            var onGui = ScriptMessages.Find(win.GetType(), "OnGUI", Type.EmptyTypes);
            if (onGui != null)
            {
                cmds = EditorGuiStream.Record(
                    win.GetInstanceID(),
                    events,
                    () => onGui.Invoke(win, null),
                    out _);
                if (cmds.Count == 0 && win.rootVisualElement != null && win.rootVisualElement.childCount > 0)
                {
                    cmds = EditorGuiStream.RecordVisualElement(
                        win.rootVisualElement,
                        null,
                        win.GetInstanceID(),
                        events,
                        out _);
                }
            }
            else
            {
                if (win.rootVisualElement != null && win.rootVisualElement.childCount == 0)
                {
                    var createGui = ScriptMessages.Find(win.GetType(), "CreateGUI", Type.EmptyTypes);
                    createGui?.Invoke(win, null);
                }
                cmds = win.rootVisualElement != null && win.rootVisualElement.childCount > 0
                    ? EditorGuiStream.RecordVisualElement(
                        win.rootVisualElement,
                        null,
                        win.GetInstanceID(),
                        events,
                        out _)
                    : new List<GuiStreamCommand>();
            }
            title = WindowTitle(win);
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            cmds = new List<GuiStreamCommand>();
            errorMsg = tie.InnerException.Message;
        }
        catch (Exception ex)
        {
            cmds = new List<GuiStreamCommand>();
            errorMsg = ex.Message;
        }

        WriteGuiStreamSnapshot(hasCustomEditor: true, typeName, title, errorMsg, cmds, outPtr, outLen);
        return 0;
    }

    [UnmanagedCallersOnly]
    public static int ReadCustomWindowRender(int instanceId, byte** outPtr, int* outLen)
    {
        if (outPtr == null || outLen == null) return 1;
        *outPtr = null;
        *outLen = 0;
        try
        {
            return EvaluateCustomWindow(instanceId, s_EmptyEvents, outPtr, outLen);
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"EditorGuiNativeBridge.ReadCustomWindowRender failed: {e}");
            return 1;
        }
    }

    [UnmanagedCallersOnly]
    public static int DispatchCustomWindowEvents(int instanceId, byte* eventsPtr, int eventsLen, byte** outPtr, int* outLen)
    {
        if (outPtr == null || outLen == null) return 1;
        *outPtr = null;
        *outLen = 0;
        try
        {
            var events = DecodeGuiEvents(eventsPtr, eventsLen);
            return EvaluateCustomWindow(instanceId, events, outPtr, outLen);
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"EditorGuiNativeBridge.DispatchCustomWindowEvents failed: {e}");
            return 1;
        }
    }

    static List<GuiStreamEvent> DecodeGuiEvents(byte* ptr, int len)
    {
        if (ptr == null || len <= 0)
            return s_EmptyEvents;
        var span = new ReadOnlySpan<byte>(ptr, len);
        int pos = 0;
        uint magic = ReadU32(span, ref pos);
        if (magic != MagicEvents)
            throw new InvalidOperationException($"invalid GUI events binary magic 0x{magic:x8}");
        int count = (int)ReadU32(span, ref pos);
        var list = new List<GuiStreamEvent>(Math.Min(count, 64));
        for (int i = 0; i < count; i++)
        {
            string controlId = ReadUtf8(span, ref pos);
            string kind = ReadUtf8(span, ref pos);
            JsonNode? val = ReadBinaryValueAsJsonNode(span, ref pos, 0);
            list.Add(new GuiStreamEvent
            {
                ControlId = controlId,
                Kind = kind,
                Value = val,
            });
        }
        return list;
    }

    static byte ReadU8(ReadOnlySpan<byte> s, ref int pos)
    {
        if (pos + 1 > s.Length) throw new EndOfStreamException();
        return s[pos++];
    }

    static uint ReadU32(ReadOnlySpan<byte> s, ref int pos)
    {
        if (pos + 4 > s.Length) throw new EndOfStreamException();
        uint v = BitConverter.ToUInt32(s.Slice(pos, 4));
        pos += 4;
        return v;
    }

    static long ReadI64(ReadOnlySpan<byte> s, ref int pos)
    {
        if (pos + 8 > s.Length) throw new EndOfStreamException();
        long v = BitConverter.ToInt64(s.Slice(pos, 8));
        pos += 8;
        return v;
    }

    static double ReadF64(ReadOnlySpan<byte> s, ref int pos)
    {
        if (pos + 8 > s.Length) throw new EndOfStreamException();
        double v = BitConverter.ToDouble(s.Slice(pos, 8));
        pos += 8;
        return v;
    }

    static string ReadUtf8(ReadOnlySpan<byte> s, ref int pos)
    {
        int len = (int)ReadU32(s, ref pos);
        if (len == 0) return "";
        if (len < 0 || pos + len > s.Length) throw new EndOfStreamException();
        string str = Encoding.UTF8.GetString(s.Slice(pos, len));
        pos += len;
        return str;
    }

    static JsonNode? ReadBinaryValueAsJsonNode(ReadOnlySpan<byte> s, ref int pos, int depth)
    {
        if (depth >= MaxValueDepth) return null;
        byte tag = ReadU8(s, ref pos);
        switch (tag)
        {
            case ValNull: return null;
            case ValBool: return JsonValue.Create(ReadU8(s, ref pos) != 0);
            case ValI64: return JsonValue.Create(ReadI64(s, ref pos));
            case ValF64: return JsonValue.Create(ReadF64(s, ref pos));
            case ValString: return JsonValue.Create(ReadUtf8(s, ref pos));
            case ValArray:
            {
                int count = (int)ReadU32(s, ref pos);
                var arr = new JsonArray();
                for (int i = 0; i < count; i++)
                    arr.Add(ReadBinaryValueAsJsonNode(s, ref pos, depth + 1));
                return arr;
            }
            case ValObject:
            {
                int count = (int)ReadU32(s, ref pos);
                var obj = new JsonObject();
                for (int i = 0; i < count; i++)
                {
                    string k = ReadUtf8(s, ref pos);
                    obj[k] = ReadBinaryValueAsJsonNode(s, ref pos, depth + 1);
                }
                return obj;
            }
            default:
                throw new InvalidOperationException($"unknown binary value tag {tag}");
        }
    }

    static void WriteGuiStreamSnapshot(
        bool hasCustomEditor,
        string? editorType,
        string? title,
        string? error,
        List<GuiStreamCommand> cmds,
        byte** outPtr,
        int* outLen)
    {
        s_Scratch.SetLength(0);
        using (var w = new BinaryWriter(s_Scratch, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(MagicGuiStream);
            w.Write(hasCustomEditor ? (byte)1 : (byte)0);
            WriteUtf8(w, editorType);
            WriteUtf8(w, title);
            WriteUtf8(w, error);
            w.Write((uint)cmds.Count);
            for (int i = 0; i < cmds.Count; i++)
            {
                var c = cmds[i];
                WriteUtf8(w, c.Id);
                WriteUtf8(w, c.Kind);
                WriteUtf8(w, c.Label);
                WriteUtf8(w, c.Text);
                WriteUtf8(w, c.Tooltip);
                WriteJsonNodeBinary(w, c.Value);
                byte optFlags = 0;
                if (c.Min.HasValue) optFlags |= 1;
                if (c.Max.HasValue) optFlags |= 2;
                if (c.Enabled) optFlags |= 4;
                if (c.Bold) optFlags |= 8;
                w.Write(optFlags);
                if (c.Min.HasValue) w.Write(c.Min.Value);
                if (c.Max.HasValue) w.Write(c.Max.Value);
                w.Write(c.Indent);
                WriteUtf8(w, c.MessageType);
                WriteUtf8(w, c.ObjectType);
                int optCount = c.Options?.Length ?? 0;
                w.Write((uint)optCount);
                for (int j = 0; j < optCount; j++)
                    WriteUtf8(w, c.Options![j]);
            }
            w.Flush();
        }
        ExportBuffer(s_Scratch, outPtr, outLen);
    }

    static void WriteJsonNodeBinary(BinaryWriter w, JsonNode? node, int depth = 0)
    {
        if (node == null || depth >= MaxValueDepth)
        {
            w.Write(ValNull);
            return;
        }
        switch (node)
        {
            case JsonValue jv:
                if (jv.TryGetValue<bool>(out bool b))
                {
                    w.Write(ValBool);
                    w.Write(b ? (byte)1 : (byte)0);
                }
                else if (jv.TryGetValue<long>(out long l))
                {
                    w.Write(ValI64);
                    w.Write(l);
                }
                else if (jv.TryGetValue<int>(out int iv))
                {
                    w.Write(ValI64);
                    w.Write((long)iv);
                }
                else if (jv.TryGetValue<double>(out double d))
                {
                    w.Write(ValF64);
                    w.Write(d);
                }
                else if (jv.TryGetValue<float>(out float f))
                {
                    w.Write(ValF64);
                    w.Write((double)f);
                }
                else if (jv.TryGetValue<string>(out string? s))
                {
                    w.Write(ValString);
                    WriteUtf8(w, s);
                }
                else if (jv.TryGetValue<uint>(out uint uiv))
                {
                    w.Write(ValI64);
                    w.Write((long)uiv);
                }
                else if (jv.TryGetValue<ulong>(out ulong ulv))
                {
                    w.Write(ValF64);
                    w.Write((double)ulv);
                }
                else if (jv.TryGetValue<short>(out short sh))
                {
                    w.Write(ValI64);
                    w.Write((long)sh);
                }
                else if (jv.TryGetValue<byte>(out byte by))
                {
                    w.Write(ValI64);
                    w.Write((long)by);
                }
                else if (jv.TryGetValue<decimal>(out decimal dec))
                {
                    w.Write(ValF64);
                    w.Write((double)dec);
                }
                else if (jv.TryGetValue<JsonElement>(out var el))
                {
                    switch (el.ValueKind)
                    {
                        case JsonValueKind.True:
                            w.Write(ValBool); w.Write((byte)1); break;
                        case JsonValueKind.False:
                            w.Write(ValBool); w.Write((byte)0); break;
                        case JsonValueKind.Number:
                            if (el.TryGetInt64(out long nl)) { w.Write(ValI64); w.Write(nl); }
                            else { w.Write(ValF64); w.Write(el.GetDouble()); }
                            break;
                        case JsonValueKind.String:
                            w.Write(ValString); WriteUtf8(w, el.GetString()); break;
                        default:
                            w.Write(ValNull); break;
                    }
                }
                else
                {
                    string? raw = jv.ToString();
                    if (string.IsNullOrEmpty(raw))
                        w.Write(ValNull);
                    else
                    {
                        w.Write(ValString);
                        WriteUtf8(w, raw);
                    }
                }
                break;
            case JsonArray arr:
                w.Write(ValArray);
                w.Write((uint)arr.Count);
                for (int i = 0; i < arr.Count; i++)
                    WriteJsonNodeBinary(w, arr[i], depth + 1);
                break;
            case JsonObject obj:
                w.Write(ValObject);
                w.Write((uint)obj.Count);
                foreach (var kv in obj)
                {
                    WriteUtf8(w, kv.Key);
                    WriteJsonNodeBinary(w, kv.Value, depth + 1);
                }
                break;
            default:
                w.Write(ValNull);
                break;
        }
    }

    // ── 7. Runtime & Render Stats (fixed #[repr(C)] struct, zero heap allocs, zero JSON) ────────

    [UnmanagedCallersOnly]
    public static int ReadRuntimeStats(NativeRuntimeStats* outStats)
    {
        if (outStats == null) return 1;
        *outStats = default;
        try
        {
            int activeCameraCount = 0;
            int activeAudioSourceCount = 0;
            int playingAudioSourceCount = 0;
            int rigidbodyCount = 0;
            int rigidbody2DCount = 0;
            int gameObjectCount = 0;

            var scenes = SceneRegistry.Loaded;
            for (int si = 0; si < scenes.Count; si++)
            {
                var scene = scenes[si];
                if (scene == null || !scene.IsLoaded) continue;
                AccumulateSceneStats(scene, ref gameObjectCount, ref activeCameraCount,
                    ref activeAudioSourceCount, ref playingAudioSourceCount, ref rigidbodyCount, ref rigidbody2DCount);
            }
            var ddol = SceneRegistry.ExistingDontDestroyOnLoad;
            if (ddol != null && ddol.IsLoaded && !scenes.Contains(ddol))
            {
                AccumulateSceneStats(ddol, ref gameObjectCount, ref activeCameraCount,
                    ref activeAudioSourceCount, ref playingAudioSourceCount, ref rigidbodyCount, ref rigidbody2DCount);
            }

            float unscaledDt = Time.unscaledDeltaTime;
            float dt = Time.deltaTime;
            outStats->DrawCalls = (uint)Math.Max(0, Unbound.Runtime.Profiling.RenderStats.LastDraws);
            outStats->Batches = outStats->DrawCalls;
            outStats->SetPassCalls = (uint)Math.Max(0, Unbound.Runtime.Profiling.RenderStats.LastSetPasses);
            outStats->Triangles = (ulong)Math.Max(0, Unbound.Runtime.Profiling.RenderStats.LastTriangles);
            outStats->Vertices = (ulong)Math.Max(0, Unbound.Runtime.Profiling.RenderStats.LastVertices);
            outStats->ManagedHeapMb = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);
            outStats->FrameTimeMs = float.IsFinite(unscaledDt) && unscaledDt > 0f ? unscaledDt * 1000f : 0f;
            outStats->Fps = float.IsFinite(unscaledDt) && unscaledDt > 1e-6f ? 1f / unscaledDt : 0f;
            outStats->DeltaTimeMs = float.IsFinite(dt) && dt > 0f ? dt * 1000f : 0f;
            outStats->FrameCount = (uint)Math.Max(0, Time.frameCount);
            outStats->GcGen0 = (uint)Math.Max(0, GC.CollectionCount(0));
            outStats->GcGen1 = (uint)Math.Max(0, GC.CollectionCount(1));
            outStats->GcGen2 = (uint)Math.Max(0, GC.CollectionCount(2));
            outStats->GameObjectCount = (uint)gameObjectCount;
            outStats->ActiveCameraCount = (uint)activeCameraCount;
            outStats->ActiveAudioSourceCount = (uint)activeAudioSourceCount;
            outStats->PlayingAudioSourceCount = (uint)playingAudioSourceCount;
            outStats->RigidbodyCount = (uint)rigidbodyCount;
            outStats->Rigidbody2DCount = (uint)rigidbody2DCount;
            outStats->ScreenWidth = (uint)Math.Max(0, Screen.width);
            outStats->ScreenHeight = (uint)Math.Max(0, Screen.height);
            return 0;
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"EditorGuiNativeBridge.ReadRuntimeStats failed: {e}");
            return 1;
        }
    }

    static void AccumulateSceneStats(
        SceneData scene,
        ref int gameObjectCount,
        ref int activeCameraCount,
        ref int activeAudioSourceCount,
        ref int playingAudioSourceCount,
        ref int rigidbodyCount,
        ref int rigidbody2DCount)
    {
        for (int i = 0; i < scene.Roots.Count; i++)
        {
            var root = scene.Roots[i];
            if (root != null && !root.m_Destroyed)
                AccumulateSubtreeStats(root, ref gameObjectCount, ref activeCameraCount,
                    ref activeAudioSourceCount, ref playingAudioSourceCount, ref rigidbodyCount, ref rigidbody2DCount);
        }
    }

    static void AccumulateSubtreeStats(
        GameObject go,
        ref int gameObjectCount,
        ref int activeCameraCount,
        ref int activeAudioSourceCount,
        ref int playingAudioSourceCount,
        ref int rigidbodyCount,
        ref int rigidbody2DCount)
    {
        gameObjectCount++;
        bool active = go.activeInHierarchy;
        for (int i = 0; i < go.m_Components.Count; i++)
        {
            var c = go.m_Components[i];
            if (c == null || c.m_Destroyed) continue;
            if (c is Camera cam)
            {
                if (active && cam.enabled) activeCameraCount++;
            }
            else if (c is AudioSource audio)
            {
                if (active && audio.enabled) activeAudioSourceCount++;
                if (audio.isPlaying) playingAudioSourceCount++;
            }
            else if (c is Rigidbody)
            {
                rigidbodyCount++;
            }
            else if (c is Rigidbody2D)
            {
                rigidbody2DCount++;
            }
        }
        var tr = go.m_Transform;
        if (tr != null)
        {
            for (int i = 0; i < tr.m_Children.Count; i++)
            {
                var childGo = tr.m_Children[i]?.m_GameObject;
                if (childGo != null && !childGo.m_Destroyed)
                    AccumulateSubtreeStats(childGo, ref gameObjectCount, ref activeCameraCount,
                        ref activeAudioSourceCount, ref playingAudioSourceCount, ref rigidbodyCount, ref rigidbody2DCount);
            }
        }
    }
}
