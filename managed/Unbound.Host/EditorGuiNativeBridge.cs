using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;
using EditModeView = Unbound.Editor.EditModeView;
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
public static unsafe partial class EditorGuiNativeBridge
{
    const uint MagicHierarchy = 0x32484255; // "UBH2"
    const uint MagicAssets = 0x32414255;    // "UBA2"
    const uint MagicProps = 0x32504255;     // "UBP2"
    const uint MagicGuiStream = 0x32474255; // "UBG2"
    const uint MagicWindows = 0x31574255;   // "UBW1"
    const uint MagicEvents = 0x56454255;    // "UBEV"
    const uint MagicStatus = 0x31534255;    // "UBS1"
    const uint MagicOpReq = 0x31514255;     // "UBQ1"
    const uint MagicOpResp = 0x31524255;    // "UBR1"
    const uint MagicCameraPatch = 0x31434255; // "UBC1"
    const uint MagicMenuList = 0x314D4255;  // "UBM1"

    enum GuiOp
    {
        PlayEnter = 10,
        PlayStop = 11,
        PlayPause = 12,
        PlayResume = 13,
        PlayStep = 14,

        Undo = 20,
        Redo = 21,
        UndoBeginGroup = 22,
        UndoEndGroup = 23,

        EditorSelectionSet = 30,
        EditorToolSet = 31,
        EditorCameraSet = 32,
        EditorCameraFocus = 33,
        SceneDragPreview = 34,
        SceneDragCommit = 35,
        SceneMarqueeSelect = 36,

        SceneNew = 40,
        SceneOpen = 41,
        SceneClose = 42,
        SceneSetActive = 43,
        SceneSave = 44,
        SceneSaveAll = 45,

        GameObjectCreate = 50,
        GameObjectDuplicate = 51,
        GameObjectDelete = 52,
        GameObjectModify = 53,
        TransformSet = 54,
        ComponentAdd = 55,
        ComponentRemove = 56,
        ComponentSetEnabled = 57,
        ComponentReorder = 58,
        PropertySet = 59,
        UiCreate = 60,
        ComponentReset = 61,
        ComponentPasteAsNew = 62,
        ComponentCatalogGet = 63,
        MultiPropertySet = 64,
        ObjectIconSet = 65,
        FindReferencesInScene = 66,
        ColliderEditSet = 67,
        SceneVisibilitySet = 68,
        ScenePickingSet = 69,

        PrefabInstantiate = 70,
        PrefabCreate = 71,
        PrefabUnpack = 72,
        PrefabOverridesGet = 73,
        PrefabOverrideApply = 74,
        PrefabOverrideRevert = 75,
        PrefabEditOpen = 76,
        PrefabEditSave = 77,
        PrefabEditClose = 78,
        StageNavigateTo = 79,

        AssetFind = 80,
        AssetInfo = 81,
        AssetPropertyGet = 82,
        AssetPropertySet = 83,
        AssetCreate = 84,
        AssetCopy = 85,
        AssetMove = 86,
        AssetDelete = 87,
        AssetRefresh = 88,
        AssetReimport = 89,
        PrefabStageSetOptions = 90,
        ImporterGet = 91,
        ImporterApply = 92,
        ShaderListGet = 93,
        MaterialSetShader = 94,
        AssetPreviewUpdate = 95,
        AudioPreviewWaveform = 96,
        AudioPreviewPlayStop = 97,
        AssetSubAssetsGet = 98,
        AssetThumbnailRender = 99,

        MenuList = 100,
        MenuExecute = 101,
        CustomWindowClose = 102,
        OpenSpriteEditor = 103,

        TagsLayersGet = 110,
        TagsLayersSet = 111,
        RenderSettingsGet = 112,
        RenderSettingsSet = 113,
        PhysicsSettingsGet = 114,
        PhysicsSettingsSet = 115,
        BuildSettingsGet = 116,
        BuildSettingsSet = 117,
        QualitySettingsGet = 118,
        QualitySettingsSet = 119,
        PlayerSettingsGet = 120,
        PlayerSettingsSet = 121,
        ProjectSettingsGet = 122,
        ProjectSettingsSet = 123,
        PackagesList = 124,
        SceneValidate = 125,
        AsyncShaderCompilationSet = 126,

        AnimationClipGet = 130,
        AnimationClipSetCurve = 131,
        AnimatorControllerInspect = 132,
        AnimatorControllerEdit = 133,
        GameObjectCopyPaste = 135,

        // Built-in Core Windows (E017)
        NavMeshGet = 140,
        NavMeshBake = 141,
        NavMeshClear = 142,
        NavMeshSetArea = 143,
        LightingStateGet = 144,
        LightingSettingsSet = 145,
        LightingBake = 146,
        LightingClear = 147,
        LightExplorerGet = 148,
        AnimationPreviewSample = 149,
        AudioMixerStateGet = 150,
        AudioMixerSet = 151,
        PhysicsDebugStatsGet = 152,
        OcclusionStateGet = 153,
        OcclusionBake = 154,
        OcclusionClear = 155,
    }

    sealed class GuiOpError : Exception
    {
        public readonly string Code;
        public GuiOpError(string code, string message) : base(message) => Code = code;
    }

    const int MaxHierarchyDepth = 256;
    const int MaxValueDepth = 64;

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
    public struct NativeMultiTransformSnapshot
    {
        public byte Valid;
        public byte PosMixed;
        public byte RotMixed;
        public byte ScaleMixed;
        public float LocalPosX, LocalPosY, LocalPosZ;
        public float LocalEulerX, LocalEulerY, LocalEulerZ;
        public float LocalScaleX, LocalScaleY, LocalScaleZ;
        public uint StaticFlagsAnd;
        public uint StaticFlagsOr;
        public long PrimaryLocalFileId;
        public int PrimaryInstanceId;
        public int IconPresetId;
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
        public float CpuScriptsMs;
        public float CpuPhysicsMs;
        public float CpuRenderingMs;
        public float CpuAnimationMs;
        public float CpuAudioMs;
        public float CpuUiMs;
        public float CpuWaitMs;
        public uint _PadStats;
        public ulong GcAllocBytesFrame;
        public double NativeMemoryMb;
        public double GcReservedMb;
    }

    // Reusable pooled scratch streams to avoid per-read managed array churn on the main thread.
    static readonly MemoryStream s_Scratch = new(65536);
    static readonly MemoryStream s_BodyScratch = new(65536);

    sealed class CachedInspectorEditor
    {
        internal UnityEditor.Editor? Editor;
        internal Object[]? Targets;
        internal Type? EditorType;
        internal VisualElement? UitkRoot;
        internal Panel? UitkPanel;
        internal bool CheckedUitk;
    }

    static EditorGuiNativeBridge()
    {
        UnityEditor.EditStartupDomainReload.ClearHostDomainCaches = ClearDomainCaches;
    }

    internal static void ClearDomainCaches()
    {
        ClearCustomEditorCache();
        s_CustomEditorsDomainGen = -1;
        s_CustomEditorsSessionGen = -1;
        s_CustomDrawerCache.Clear();
        s_CustomDrawerCacheDomainGen = -1;
        DisposeAssetPreviewResources();
        s_AssetPreviewDomainGen = -1;
        s_AssetPreviewSessionGen = -1;
        DisposeAudioPreviewResources();
        s_AudioPreviewDomainGen = -1;
        s_AudioPreviewSessionGen = -1;
        DisposeClipboardResources();
        s_ClipboardDomainGen = -1;
        s_ClipboardSessionGen = -1;
        ClearSceneDragPreviewState();
        s_SceneDragIgnoreIds.Clear();
        s_AnimPreviewRootId = 0;
        s_AnimPreviewSavedPose.Clear();
        s_DiscoveredMixers.Clear();
        s_HierarchyTypeNameIdx.Clear();
        s_HierarchyPrefabCache.Clear();
        s_HierarchyPrefabPathIdx.Clear();
        s_Strings.Clear();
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
    static readonly PrefabUtility.PrefabHierarchyCache s_HierarchyPrefabCache = new();
    static readonly Dictionary<Type, uint> s_HierarchyTypeNameIdx = new();
    static readonly Dictionary<string, uint> s_HierarchyPrefabPathIdx = new(StringComparer.Ordinal);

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
    public static void FreeBuffer(byte* ptr) => FreeBufferCore(ptr);

    static void FreeBufferCore(byte* ptr)
    {
        if (ptr != null)
            NativeMemory.Free(ptr);
    }

    // ── 1. Scene Hierarchy (binary "UBH1", string-interned, zero GlobalObjectId / JSON) ─────────

    [UnmanagedCallersOnly]
    public static int ReadHierarchy(byte** outPtr, int* outLen) => ReadHierarchyCore(outPtr, outLen);

    static int ReadHierarchyCore(byte** outPtr, int* outLen)
    {
        if (outPtr == null || outLen == null) return 1;
        *outPtr = null;
        *outLen = 0;
        try
        {
            MainThreadCheck.EnsureRunningOnMainThread();
            s_Strings.Clear();
            s_HierarchyPrefabCache.Clear();
            s_HierarchyTypeNameIdx.Clear();
            s_HierarchyPrefabPathIdx.Clear();
            s_BodyScratch.SetLength(0);
            using (var body = new BinaryWriter(s_BodyScratch, Encoding.UTF8, leaveOpen: true))
            {
                bool isPlaying = EditorSession.IsPlaying;
                var activeStageRoot = !isPlaying ? ActiveStageRoot : null;
                if (activeStageRoot != null)
                {
                    body.Write((uint)1);
                    string stagePath = ActiveStageAssetPath ?? "";
                    string stageName = !string.IsNullOrEmpty(stagePath)
                        ? Path.GetFileNameWithoutExtension(stagePath)
                        : (activeStageRoot.m_Name ?? "Prefab");
                    WriteUtf8(body, stageName);
                    WriteUtf8(body, stagePath);
                    byte sFlags = 1 | 4; // IsLoaded | IsActive
                    if (ActiveStageIsDirty && !ActiveStageIsReadOnly) sFlags |= 2;
                    body.Write(sFlags);
                    body.Write((uint)1);
                    WriteGameObject(body, activeStageRoot, isPlaying: false, parentActiveInHierarchy: true,
                        parentHiddenInScene: false, parentPickingDisabled: false, out _, out _);
                }
                else
                {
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
                            WriteGameObject(body, root, isPlaying, parentActiveInHierarchy: true,
                                parentHiddenInScene: false, parentPickingDisabled: false, out _, out _);
                        }
                    }
                }
                body.Flush();
            }

            s_Scratch.SetLength(0);
            using (var header = new BinaryWriter(s_Scratch, Encoding.UTF8, leaveOpen: true))
            {
                header.Write(MagicHierarchy);
                header.Write((ulong)EditorSession.SessionGeneration);
                byte headerFlags = 0;
                if (SceneVisibilityManager.instance.IsCurrentStageIsolated()) headerFlags |= 1;
                if (SceneVisibilityManager.IsVisibilityEnabled) headerFlags |= 2;
                if (SceneVisibilityManager.IsPickingEnabled) headerFlags |= 4;
                header.Write(headerFlags);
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
        finally
        {
            // Release all Type and PrefabInstanceData references immediately so collectible
            // game AssemblyLoadContexts can unload cleanly across domain reloads.
            s_HierarchyTypeNameIdx.Clear();
            s_HierarchyPrefabCache.Clear();
            s_HierarchyPrefabPathIdx.Clear();
            s_Strings.Clear();
        }
    }

    static void WriteGameObject(
        BinaryWriter w,
        GameObject go,
        bool isPlaying,
        bool parentActiveInHierarchy,
        bool parentHiddenInScene,
        bool parentPickingDisabled,
        out bool subtreeHasHidden,
        out bool subtreeHasPickingDisabled,
        int depth = 0)
    {
        w.Write(go.m_InstanceID);
        WriteUtf8(w, go.m_Name);
        w.Write(s_Strings.Intern(go.m_Tag ?? "Untagged"));
        w.Write(go.m_Layer);

        bool isPrefabInst = false;
        bool isPrefabRoot = false;
        bool isPrefabVariant = false;
        bool isAddedGoOverride = false;
        bool isPrefabMissing = false;
        uint prefabPathIdx = uint.MaxValue;
        if (!isPlaying)
        {
            s_HierarchyPrefabCache.Resolve(go, out isPrefabInst, out isPrefabRoot, out string p);
            if (isPrefabInst)
            {
                if (!string.IsNullOrEmpty(p))
                {
                    if (!s_HierarchyPrefabPathIdx.TryGetValue(p, out prefabPathIdx))
                    {
                        prefabPathIdx = s_Strings.Intern(p);
                        s_HierarchyPrefabPathIdx[p] = prefabPathIdx;
                    }
                }
                isPrefabVariant = PrefabUtility.IsPartOfVariantPrefab(go);
                isPrefabMissing = PrefabUtility.IsPrefabAssetMissing(go);
            }
            else
            {
                isAddedGoOverride = PrefabUtility.IsAddedGameObjectOverride(go);
            }
        }

        bool activeSelf = go.m_IsActive;
        bool activeInHierarchy = parentActiveInHierarchy && !go.m_IsPrefabAsset && activeSelf && !go.m_AwaitingSceneAwake;
        byte flags = 0;
        if (activeSelf) flags |= 1;
        if (activeInHierarchy) flags |= 2;
        if (go.m_StaticEditorFlags != 0) flags |= 4;
        if (isPrefabInst) flags |= 8;
        if (isPrefabRoot) flags |= 16;
        if (isPrefabVariant) flags |= 32;
        if (isAddedGoOverride) flags |= 64;
        if (isPrefabMissing) flags |= 128;
        w.Write(flags);

        bool selfHidden = SceneVisibilityManager.IsHiddenObject(go);
        bool selfPickDisabled = SceneVisibilityManager.IsPickingDisabledObject(go);
        byte visFlags = 0;
        if (selfHidden) visFlags |= 1;
        if (parentHiddenInScene) visFlags |= 2;
        if (selfPickDisabled) visFlags |= 8;
        if (parentPickingDisabled) visFlags |= 16;
        long visFlagsPos = w.BaseStream.Position;
        w.Write(visFlags);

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
            w.Write(c.m_InstanceID);
            var ct = c.GetType();
            if (!s_HierarchyTypeNameIdx.TryGetValue(ct, out uint typeIdx))
            {
                typeIdx = s_Strings.Intern(ct.FullName ?? ct.Name);
                s_HierarchyTypeNameIdx[ct] = typeIdx;
            }
            w.Write(typeIdx);
            byte enabledState = c is Behaviour b ? (b.m_Enabled ? (byte)2 : (byte)1)
                : c is Renderer r ? (r.m_Enabled ? (byte)2 : (byte)1)
                : c is Collider col ? (col.m_Enabled ? (byte)2 : (byte)1)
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
        bool anyChildHidden = false;
        bool anyChildPickDisabled = false;
        bool nextParentHidden = parentHiddenInScene || selfHidden;
        bool nextParentPickDisabled = parentPickingDisabled || selfPickDisabled;
        if (tr != null && depth < MaxHierarchyDepth)
        {
            for (int i = 0; i < tr.m_Children.Count; i++)
            {
                var childGo = tr.m_Children[i]?.m_GameObject;
                if (childGo == null || childGo.m_Destroyed)
                    continue;
                WriteGameObject(w, childGo, isPlaying, activeInHierarchy,
                    nextParentHidden, nextParentPickDisabled,
                    out bool chHidden, out bool chPickDisabled, depth + 1);
                anyChildHidden |= chHidden;
                anyChildPickDisabled |= chPickDisabled;
            }
        }
        if (anyChildHidden || anyChildPickDisabled)
        {
            if (anyChildHidden) visFlags |= 4;
            if (anyChildPickDisabled) visFlags |= 32;
            w.Flush();
            s_BodyScratch.GetBuffer()[visFlagsPos] = visFlags;
        }
        subtreeHasHidden = selfHidden || anyChildHidden;
        subtreeHasPickingDisabled = selfPickDisabled || anyChildPickDisabled;
    }

    // ── 2. Project Asset List (binary "UBA1", string-interned, zero JSON) ───────────────────────

    [UnmanagedCallersOnly]
    public static int ReadAssetList(int limit, byte** outPtr, int* outLen)
        => ReadAssetListCore(limit, outPtr, outLen);

    static int ReadAssetListCore(int limit, byte** outPtr, int* outLen)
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
                    byte assetFlags = 0;
                    if (isFolder) assetFlags |= 1;
                    else if (AssetMayHaveSubAssets(p)) assetFlags |= 2;
                    body.Write(assetFlags);
                    var labels = AssetDatabase.GetLabelsByPathInternal(p);
                    int labelCount = Math.Min(labels.Length, 255);
                    body.Write((byte)labelCount);
                    for (int li = 0; li < labelCount; li++)
                        body.Write(s_Strings.Intern(labels[li] ?? string.Empty));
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

    static long GetLocalFileId(Object? obj)
    {
        if (obj == null || obj.m_Destroyed) return 0;
        if (SceneRegistry.TryGetFileId(obj, out _, out long sceneFileId) && sceneFileId != 0)
            return sceneFileId;
        if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(obj, out _, out long assetFileId) && assetFileId != 0)
            return assetFileId;
        return 0;
    }

    [UnmanagedCallersOnly]
    public static int ReadMultiTransform(int* goIds, int count, NativeMultiTransformSnapshot* outSnap) =>
        ReadMultiTransformCore(goIds, count, outSnap);

    internal static int ReadMultiTransformCore(int* goIds, int count, NativeMultiTransformSnapshot* outSnap)
    {
        if (outSnap == null) return 1;
        *outSnap = default;
        outSnap->IconPresetId = -1;
        if (goIds == null || count <= 0) return 0;
        try
        {
            var gos = new List<GameObject>(Math.Min(count, 64));
            for (int i = 0; i < count; i++)
            {
                var obj = ObjectRegistry.FindById(goIds[i]);
                GameObject? go = obj switch
                {
                    GameObject g when !g.m_Destroyed => g,
                    Component c when !c.m_Destroyed && c.m_GameObject != null && !c.m_GameObject.m_Destroyed => c.m_GameObject,
                    _ => null,
                };
                if (go != null && go.m_Transform != null && !go.m_Transform.m_Destroyed)
                    gos.Add(go);
            }
            if (gos.Count == 0) return 0;

            var first = gos[0];
            var tr0 = first.m_Transform!;
            Vector3 lp0 = tr0.localPosition;
            Vector3 le0 = tr0.localEulerAngles;
            Vector3 ls0 = tr0.localScale;
            uint flagsAnd = first.m_StaticEditorFlags;
            uint flagsOr = first.m_StaticEditorFlags;
            int iconPreset = GetObjectIconPresetId(first);
            byte posMixed = 0, rotMixed = 0, scaleMixed = 0;

            for (int i = 1; i < gos.Count; i++)
            {
                var g = gos[i];
                var tr = g.m_Transform!;
                Vector3 lp = tr.localPosition;
                Vector3 le = tr.localEulerAngles;
                Vector3 ls = tr.localScale;
                if (MathF.Abs(lp.x - lp0.x) > 1e-4f) posMixed |= 1;
                if (MathF.Abs(lp.y - lp0.y) > 1e-4f) posMixed |= 2;
                if (MathF.Abs(lp.z - lp0.z) > 1e-4f) posMixed |= 4;
                if (MathF.Abs(Mathf.DeltaAngle(le.x, le0.x)) > 1e-3f) rotMixed |= 1;
                if (MathF.Abs(Mathf.DeltaAngle(le.y, le0.y)) > 1e-3f) rotMixed |= 2;
                if (MathF.Abs(Mathf.DeltaAngle(le.z, le0.z)) > 1e-3f) rotMixed |= 4;
                if (MathF.Abs(ls.x - ls0.x) > 1e-4f) scaleMixed |= 1;
                if (MathF.Abs(ls.y - ls0.y) > 1e-4f) scaleMixed |= 2;
                if (MathF.Abs(ls.z - ls0.z) > 1e-4f) scaleMixed |= 4;
                flagsAnd &= g.m_StaticEditorFlags;
                flagsOr |= g.m_StaticEditorFlags;
                int p = GetObjectIconPresetId(g);
                if (p != iconPreset) iconPreset = -2;
            }

            outSnap->Valid = 1;
            outSnap->PosMixed = posMixed;
            outSnap->RotMixed = rotMixed;
            outSnap->ScaleMixed = scaleMixed;
            outSnap->LocalPosX = lp0.x; outSnap->LocalPosY = lp0.y; outSnap->LocalPosZ = lp0.z;
            outSnap->LocalEulerX = le0.x; outSnap->LocalEulerY = le0.y; outSnap->LocalEulerZ = le0.z;
            outSnap->LocalScaleX = ls0.x; outSnap->LocalScaleY = ls0.y; outSnap->LocalScaleZ = ls0.z;
            outSnap->StaticFlagsAnd = flagsAnd;
            outSnap->StaticFlagsOr = flagsOr;
            outSnap->PrimaryLocalFileId = GetLocalFileId(first);
            outSnap->PrimaryInstanceId = first.GetInstanceID();
            outSnap->IconPresetId = iconPreset;
            return 0;
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"EditorGuiNativeBridge.ReadMultiTransform failed: {e}");
            return 1;
        }
    }

    // ── 4. Component SerializedProperties (binary "UBP2", attributes + multi-object, zero JSON) ─

    sealed class FieldAttrMeta
    {
        public string[]? Headers;
        public bool HasSpace;
        public float SpaceHeight;
        public string? Tooltip;
        public bool HasRange;
        public float RangeMin;
        public float RangeMax;
        public bool HasMin;
        public float MinValue;
        public bool HasTextArea;
        public int TextAreaMinLines;
        public int TextAreaMaxLines;
        public bool HasColorUsage;
        public bool ColorShowAlpha = true;
        public bool ColorHdr;
        public bool HideInInspector;
        public bool IsDelayed;
        public bool IsSerializeReference;
        public string? FormerlySerializedAs;
        public string? InspectorName;
        public string? SerializeRefBaseType;
    }

    sealed class EnumMetaEntry
    {
        public bool IsFlags;
        public long[] Values = Array.Empty<long>();
    }

    static readonly ConditionalWeakTable<FieldInfo, FieldAttrMeta> s_FieldAttrCache = new();
    static readonly ConditionalWeakTable<Type, EnumMetaEntry> s_EnumMetaCache = new();

    static FieldAttrMeta? GetFieldAttrMeta(FieldInfo? fi)
    {
        if (fi == null) return null;
        if (s_FieldAttrCache.TryGetValue(fi, out var cached))
            return cached;

        var meta = new FieldAttrMeta();
        List<string>? headers = null;
        object[] attrs;
        try { attrs = fi.GetCustomAttributes(inherit: true); }
        catch { attrs = Array.Empty<object>(); }

        for (int i = 0; i < attrs.Length; i++)
        {
            switch (attrs[i])
            {
                case HeaderAttribute h:
                    headers ??= new List<string>(2);
                    headers.Add(h.header ?? "");
                    break;
                case SpaceAttribute sp:
                    meta.HasSpace = true;
                    meta.SpaceHeight += MathF.Max(0f, sp.height);
                    break;
                case TooltipAttribute tt:
                    meta.Tooltip = tt.tooltip ?? "";
                    break;
                case RangeAttribute rng:
                    meta.HasRange = true;
                    meta.RangeMin = rng.min;
                    meta.RangeMax = rng.max;
                    break;
                case MinAttribute mn:
                    meta.HasMin = true;
                    meta.MinValue = mn.min;
                    break;
                case TextAreaAttribute ta:
                    meta.HasTextArea = true;
                    meta.TextAreaMinLines = Math.Clamp(ta.minLines, 1, 32);
                    meta.TextAreaMaxLines = Math.Clamp(Math.Max(ta.minLines, ta.maxLines), 1, 64);
                    break;
                case MultilineAttribute ml:
                    if (!meta.HasTextArea)
                    {
                        meta.HasTextArea = true;
                        int lines = Math.Clamp(ml.lines, 1, 32);
                        meta.TextAreaMinLines = lines;
                        meta.TextAreaMaxLines = lines;
                    }
                    break;
                case ColorUsageAttribute cu:
                    meta.HasColorUsage = true;
                    meta.ColorShowAlpha = cu.showAlpha;
                    meta.ColorHdr = cu.hdr;
                    break;
                case HideInInspector:
                    meta.HideInInspector = true;
                    break;
                case DelayedAttribute:
                    meta.IsDelayed = true;
                    break;
                case SerializeReference:
                    meta.IsSerializeReference = true;
                    meta.SerializeRefBaseType = fi.FieldType.FullName ?? fi.FieldType.Name;
                    break;
                case UnityEngine.Serialization.FormerlySerializedAsAttribute fsa:
                    meta.FormerlySerializedAs ??= fsa.oldName;
                    break;
                case InspectorNameAttribute ina:
                    meta.InspectorName = ina.displayName;
                    break;
            }
        }
        if (headers != null && headers.Count > 0)
            meta.Headers = headers.ToArray();
        s_FieldAttrCache.AddOrUpdate(fi, meta);
        return meta;
    }

    static (bool IsFlags, long[] Values) GetEnumMeta(Type? enumType)
    {
        if (enumType == null || !enumType.IsEnum)
            return (false, Array.Empty<long>());
        if (s_EnumMetaCache.TryGetValue(enumType, out var cached))
            return (cached.IsFlags, cached.Values);
        bool isFlags = enumType.IsDefined(typeof(FlagsAttribute), false);
        // Reuse SerializedProperty's exact EnumFieldsInSerializedOrder + unchecked ulong->long conversion
        // so enumValues aligns 1:1 with prop.enumNames for non-monotonic, negative, and ulong bit-63 enums.
        var vals = SerializedProperty.EnumValuesForType(enumType);
        var entry = new EnumMetaEntry { IsFlags = isFlags, Values = vals };
        s_EnumMetaCache.AddOrUpdate(enumType, entry);
        return (entry.IsFlags, entry.Values);
    }

    [UnmanagedCallersOnly]
    public static int ReadComponentProperties(int instanceId, byte** outPtr, int* outLen) =>
        ReadComponentPropertiesMultiCore(&instanceId, 1, 0, outPtr, outLen);

    [UnmanagedCallersOnly]
    public static int ReadComponentPropertiesMulti(int* instanceIds, int count, byte debugMode, byte** outPtr, int* outLen) =>
        ReadComponentPropertiesMultiCore(instanceIds, count, debugMode, outPtr, outLen);

    internal static byte[] ReadComponentPropertiesBytesForTests(int[] instanceIds, bool debugMode = false)
    {
        byte* outPtr = null;
        int outLen = 0;
        int rc;
        fixed (int* p = instanceIds)
            rc = ReadComponentPropertiesMultiCore(p, instanceIds.Length, debugMode ? (byte)1 : (byte)0, &outPtr, &outLen);
        if (rc != 0) throw new InvalidOperationException($"ReadComponentPropertiesMulti returned {rc}");
        try
        {
            if (outPtr == null || outLen <= 0) return Array.Empty<byte>();
            var copy = new byte[outLen];
            new ReadOnlySpan<byte>(outPtr, outLen).CopyTo(copy);
            return copy;
        }
        finally { FreeBufferCore(outPtr); }
    }

    static int ReadComponentPropertiesMultiCore(int* instanceIds, int count, byte debugMode, byte** outPtr, int* outLen)
    {
        if (outPtr == null || outLen == null) return 1;
        *outPtr = null;
        *outLen = 0;
        if (instanceIds == null || count <= 0) return 0;
        try
        {
            var targets = new List<Object>(Math.Min(count, 64));
            for (int i = 0; i < count; i++)
            {
                var obj = ObjectRegistry.FindById(instanceIds[i]);
                if (obj != null && !obj.m_Destroyed)
                    targets.Add(obj);
            }
            if (targets.Count == 0)
                return 0;

            bool isDebug = debugMode != 0;
            var targetArr = targets.ToArray();
            using var so = new SerializedObject(targetArr);
            so.Update();

            var props = new List<SerializedProperty>(32);
            var it = so.GetIterator();
            bool enterChildren = true;
            if (isDebug)
            {
                while (it.Next(enterChildren))
                {
                    enterChildren = false;
                    if (it.depth != 0) continue;
                    props.Add(it.Copy());
                }
            }
            else
            {
                while (it.NextVisible(enterChildren))
                {
                    enterChildren = false;
                    props.Add(it.Copy());
                }
            }

            var primary = targetArr[0];
            s_Scratch.SetLength(0);
            using (var w = new BinaryWriter(s_Scratch, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicProps);
                w.Write((uint)targetArr.Length);
                w.Write(primary.GetInstanceID());
                w.Write(GetLocalFileId(primary));
                w.Write(isDebug ? (byte)1 : (byte)0);
                w.Write((uint)props.Count);

                for (int i = 0; i < props.Count; i++)
                {
                    var p = props[i];
                    var node = p.UnboundNode;
                    var fi = SerializedTree.DeclaringFieldOf(node);
                    var meta = GetFieldAttrMeta(fi);
                    bool isArray = p.isArray && p.propertyType != SerializedPropertyType.String;
                    bool isMixed = targetArr.Length > 1 && p.hasMultipleDifferentValues;
                    bool isHidden = (node != null && node.Hidden) || (meta != null && meta.HideInInspector);
                    var enumClrType = node?.ClrType ?? fi?.FieldType;
                    var (isFlagsEnum, _) = p.propertyType == SerializedPropertyType.Enum
                        ? GetEnumMeta(enumClrType)
                        : (false, Array.Empty<long>());
                    bool isSerializeRef = p.propertyType == SerializedPropertyType.ManagedReference
                        || (meta != null && meta.IsSerializeReference);
                    bool isReadOnly = node != null && node.ReadOnly;
                    bool isDelayed = meta != null && meta.IsDelayed;

                    byte propFlags = 0;
                    if (isArray) propFlags |= 1 << 0;
                    if (isMixed) propFlags |= 1 << 1;
                    if (isHidden) propFlags |= 1 << 2;
                    if (isFlagsEnum) propFlags |= 1 << 3;
                    if (isSerializeRef) propFlags |= 1 << 4;
                    if (isReadOnly) propFlags |= 1 << 5;
                    if (isDelayed) propFlags |= 1 << 6;

                    ushort attrMask = 0;
                    if (meta?.Headers is { Length: > 0 }) attrMask |= 1 << 0;
                    if (meta is { HasSpace: true }) attrMask |= 1 << 1;
                    if (!string.IsNullOrEmpty(meta?.Tooltip)) attrMask |= 1 << 2;
                    if (meta is { HasRange: true }) attrMask |= 1 << 3;
                    if (meta is { HasMin: true }) attrMask |= 1 << 4;
                    if (meta is { HasTextArea: true }) attrMask |= 1 << 5;
                    if (meta is { HasColorUsage: true }) attrMask |= 1 << 6;
                    if (!string.IsNullOrEmpty(meta?.FormerlySerializedAs)) attrMask |= 1 << 7;
                    if (isSerializeRef) attrMask |= 1 << 8;
                    if (!string.IsNullOrEmpty(meta?.InspectorName)) attrMask |= 1 << 9;

                    WriteUtf8(w, p.propertyPath ?? "");
                    WriteUtf8(w, p.name ?? "");
                    WriteUtf8(w, p.propertyType.ToString());
                    WriteUtf8(w, p.type ?? "");
                    w.Write(propFlags);
                    w.Write(attrMask);

                    if ((attrMask & (1 << 0)) != 0)
                    {
                        var headers = meta!.Headers!;
                        w.Write((ushort)headers.Length);
                        for (int h = 0; h < headers.Length; h++)
                            WriteUtf8(w, headers[h]);
                    }
                    if ((attrMask & (1 << 1)) != 0)
                        w.Write(meta!.SpaceHeight);
                    if ((attrMask & (1 << 2)) != 0)
                        WriteUtf8(w, meta!.Tooltip);
                    if ((attrMask & (1 << 3)) != 0)
                    {
                        w.Write(meta!.RangeMin);
                        w.Write(meta.RangeMax);
                    }
                    if ((attrMask & (1 << 4)) != 0)
                        w.Write(meta!.MinValue);
                    if ((attrMask & (1 << 5)) != 0)
                    {
                        w.Write(meta!.TextAreaMinLines);
                        w.Write(meta.TextAreaMaxLines);
                    }
                    if ((attrMask & (1 << 6)) != 0)
                    {
                        byte cuFlags = 0;
                        if (meta!.ColorShowAlpha) cuFlags |= 1;
                        if (meta.ColorHdr) cuFlags |= 2;
                        w.Write(cuFlags);
                    }
                    if ((attrMask & (1 << 7)) != 0)
                        WriteUtf8(w, meta!.FormerlySerializedAs);
                    if ((attrMask & (1 << 8)) != 0)
                    {
                        string baseType = meta?.SerializeRefBaseType
                            ?? p.managedReferenceFieldTypename
                            ?? fi?.FieldType.FullName
                            ?? node?.ClrType?.FullName
                            ?? "";
                        string curType = p.managedReferenceFullTypename;
                        if (string.IsNullOrEmpty(curType) && node?.Value != null)
                            curType = node.Value.GetType().FullName ?? node.Value.GetType().Name;
                        WriteUtf8(w, baseType);
                        WriteUtf8(w, curType ?? "");
                    }
                    if ((attrMask & (1 << 9)) != 0)
                        WriteUtf8(w, meta!.InspectorName);

                    WriteSerializedPropertyValue(w, p);
                }
                w.Flush();
            }
            ExportBuffer(s_Scratch, outPtr, outLen);
            return 0;
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"EditorGuiNativeBridge.ReadComponentPropertiesMulti failed: {e}");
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
                bool hasNames = names != null && names.Length > 0;
                var enumType = prop.UnboundNode?.ClrType ?? SerializedTree.DeclaringFieldOf(prop.UnboundNode)?.FieldType;
                var (_, enumVals) = GetEnumMeta(enumType);
                bool hasVals = hasNames && enumVals.Length == names!.Length;
                uint fieldCount = 3u + (hasNames ? 1u : 0u) + (hasVals ? 1u : 0u);
                w.Write(ValObject);
                w.Write(fieldCount);
                WriteKVI64(w, "index", idx);
                WriteKVI64(w, "value", prop.intValue);
                WriteUtf8(w, "name");
                if (name == null) w.Write(ValNull);
                else { w.Write(ValString); WriteUtf8(w, name); }
                if (hasNames)
                {
                    WriteUtf8(w, "enumNames");
                    w.Write(ValArray);
                    w.Write((uint)names!.Length);
                    for (int i = 0; i < names.Length; i++)
                    {
                        w.Write(ValString);
                        WriteUtf8(w, names[i] ?? "");
                    }
                }
                if (hasVals)
                {
                    WriteUtf8(w, "enumValues");
                    w.Write(ValArray);
                    w.Write((uint)enumVals.Length);
                    for (int i = 0; i < enumVals.Length; i++)
                    {
                        w.Write(ValI64);
                        w.Write(enumVals[i]);
                    }
                }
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

    // ── 5. Custom Editor / PropertyDrawer Inspector Stream (binary "UBG2", zero JSON) ──────────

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

    static bool SameTargets(Object[]? a, Object[] b)
    {
        if (a == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (!ReferenceEquals(a[i], b[i])) return false;
        return true;
    }

    static CachedInspectorEditor? GetOrCreateCustomEditor(Object target, Type? explicitEditorType) =>
        target == null ? null : GetOrCreateCustomEditor(new[] { target }, explicitEditorType);

    static CachedInspectorEditor? GetOrCreateCustomEditor(Object[] targets, Type? explicitEditorType)
    {
        if (targets == null || targets.Length == 0 || targets[0] == null) return null;
        if (s_CustomEditorsDomainGen != GameDomain.Generation
            || s_CustomEditorsSessionGen != EditorSession.SessionGeneration)
        {
            ClearCustomEditorCache();
        }
        int id = targets[0].GetInstanceID();
        if (s_CustomEditors.TryGetValue(id, out var cached))
        {
            if (cached.Editor != null && !cached.Editor.m_Destroyed
                && SameTargets(cached.Targets, targets)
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
            ? UnityEditor.Editor.CreateEditor(targets, explicitEditorType)
            : UnityEditor.Editor.CreateEditor(targets);
        if (editor == null) return null;

        var entry = new CachedInspectorEditor
        {
            Editor = editor,
            Targets = targets,
            EditorType = editor.GetType(),
        };
        s_CustomEditors[id] = entry;
        return entry;
    }

    static readonly List<GuiStreamEvent> s_EmptyEvents = new(0);

    static void MarkObjectSceneDirty(Object target)
    {
        if (EditorSession.IsPlaying || target == null || target.m_Destroyed) return;
        EditorUtility.SetDirty(target);
        GameObject? go = target as GameObject ?? (target as Component)?.m_GameObject;
        if (go != null)
        {
            var scene = SceneRegistry.Get(go.m_Scene);
            if (scene != null && !scene.IsPreview)
                scene.IsDirty = true;
            if (ActivePreviewStage is PrefabStage ps && ps.scene.m_Handle == go.m_Scene.Value)
                ps.MarkStageDirty(triggerAutoSave: !s_GuiUndoGroup.HasValue);
        }
    }

    static int EvaluateInspectorCustomGui(int[] instanceIds, float viewWidth, List<GuiStreamEvent> events, byte** outPtr, int* outLen)
    {
        if (instanceIds == null || instanceIds.Length == 0)
            return 0;

        var resolved = new List<Object>(instanceIds.Length);
        for (int i = 0; i < instanceIds.Length; i++)
        {
            var o = ObjectRegistry.FindById(instanceIds[i]);
            if (o != null && !o.m_Destroyed)
                resolved.Add(o);
        }
        if (resolved.Count == 0)
            return 0;

        var targets = resolved.ToArray();
        var target = targets[0];
        bool multiEdit = targets.Length > 1;
        bool isMaterial = target is Material matTarget && matTarget.shader != null;

        Type? singleEditorType = isMaterial
            ? typeof(MaterialEditor)
            : CustomEditorAttributes.FindCustomEditorTypeByType(target.GetType(), multiEdit: false);
        Type? customEditorType = isMaterial
            ? typeof(MaterialEditor)
            : (multiEdit
                ? CustomEditorAttributes.FindCustomEditorTypeByType(target.GetType(), multiEdit: true)
                : singleEditorType);

        bool singleIsUserCustom = isMaterial
            || (singleEditorType != null
                && singleEditorType.Assembly != typeof(UnityEditor.Editor).Assembly
                && !IsBuiltInRenderPipelineEditor(singleEditorType));
        bool isBuiltinRp = !isMaterial && IsBuiltInRenderPipelineEditor(customEditorType);
        bool isUserCustomEditor = isMaterial
            || (customEditorType != null
                && customEditorType.Assembly != typeof(UnityEditor.Editor).Assembly
                && !isBuiltinRp);
        bool hasCustomDrawer = !isUserCustomEditor && !singleIsUserCustom && HasCustomPropertyDrawer(target);

        // If multi-selecting a type whose CustomEditor lacks [CanEditMultipleObjects], match Unity
        // by displaying the standard multi-object editing unsupported message.
        if (multiEdit && singleIsUserCustom && !isUserCustomEditor)
        {
            var unsupportedCmds = new List<GuiStreamCommand>(1)
            {
                new GuiStreamCommand
                {
                    Id = "ctrl_multi_unsupported",
                    Kind = "help_box",
                    Text = "Multi-object editing not supported.",
                    MessageType = "info",
                    Enabled = true,
                },
            };
            WriteGuiStreamSnapshot(
                hasCustomEditor: true,
                singleEditorType?.FullName ?? "",
                title: "",
                error: null,
                unsupportedCmds,
                outPtr,
                outLen);
            return 0;
        }

        // Fast path: 0 bytes allocated for components without custom editors/drawers.
        if (!isUserCustomEditor && !hasCustomDrawer)
            return 0;

        var entry = GetOrCreateCustomEditor(targets, isUserCustomEditor ? customEditorType : null);
        if (entry == null || entry.Editor == null)
            return 0;

        // Reject interactive writes against immutable package assets (read-only).
        if (events.Count > 0)
        {
            for (int i = 0; i < targets.Length; i++)
            {
                string targetAssetPath = AssetDatabase.GetAssetPath(targets[i]);
                if (!string.IsNullOrEmpty(targetAssetPath) && AssetDatabase.IsImmutablePackagePath(targetAssetPath))
                {
                    events = s_EmptyEvents;
                    break;
                }
            }
        }

        float effectiveW = float.IsFinite(viewWidth) && viewWidth >= 120f ? viewWidth : 360f;
        EditorGuiStream.SetCurrentWindowSize(effectiveW, 600f);

        string editorTypeName = entry.Editor is MaterialEditor matEd && matEd.customShaderGUI != null
            ? (matEd.customShaderGUI.GetType().FullName ?? entry.EditorType?.FullName ?? "")
            : (entry.EditorType?.FullName ?? entry.Editor.GetType().FullName ?? "");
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
                    entry.UitkPanel = new Panel(entry.Editor, ContextType.Editor, EventDispatcher.CreateDefault())
                    {
                        contextualMenuManager = new UnityEditor.UIElements.EditorContextualMenuManager(),
                    };
                    EditorWindow.EnsureDefaultEditorStyleSheet(entry.UitkPanel);
                    entry.UitkPanel.visualTree.AddToClassList("unity-inspector-main-container");
                    entry.UitkPanel.visualTree.AddToClassList(UnityEditor.UIElements.InspectorElement.ussClassName);
                    entry.UitkPanel.visualTree.style.width = effectiveW;
                    entry.UitkPanel.visualTree.style.height = StyleKeyword.Auto;
                    entry.UitkPanel.visualTree.Add(uitk);
                    var so = entry.Editor.GetSerializedObjectInternal();
                    if (so != null) BindingExtensions.Bind(uitk, so);
                    // Initial two-pass panel tick so AttachToPanel-scheduled updaters (e.g.
                    // PeriodicRun / deferred property tree builders) and their bindings settle
                    // before the first layout snapshot.
                    EditorWindow.TickPanel(entry.UitkPanel);
                    EditorWindow.TickPanel(entry.UitkPanel);
                }
            }
            bool changed;
            if (entry.UitkRoot != null)
            {
                cmds = Unbound.Editor.EditorUitkHost.RecordInspectorVisualElementCanvas(
                    entry.UitkRoot,
                    entry.UitkPanel,
                    effectiveW,
                    entry.Editor.GetSerializedObjectInternal(),
                    entry.Editor.GetInstanceID(),
                    events,
                    out changed);
            }
            else if (entry.Editor is MaterialEditor materialEditor)
            {
                materialEditor.firstInspectedEditor = true;
                bool useDefaultProps = materialEditor.customShaderGUI != null
                    && materialEditor.customShaderGUI.GetType().GetMethod(
                        "OnGUI",
                        new[] { typeof(MaterialEditor), typeof(MaterialProperty[]) }) is { } onGuiMethod
                    && onGuiMethod.IsDefined(typeof(Unbound.StubAttribute), inherit: false);
                cmds = EditorGuiStream.Record(
                    materialEditor.GetInstanceID(),
                    events,
                    () =>
                    {
                        if (useDefaultProps)
                            materialEditor.PropertiesDefaultGUI(MaterialEditor.GetMaterialProperties(materialEditor.targets));
                        else
                            materialEditor.PropertiesGUI();
                    },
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
            {
                for (int i = 0; i < targets.Length; i++)
                {
                    var t = targets[i];
                    if (t is Material changedMat)
                    {
                        EditorUtility.SetDirty(changedMat);
                        AssetDatabase.SaveAssetIfDirty(changedMat);
                    }
                    else if (t is ScriptableObject changedSo && AssetDatabase.Contains(changedSo))
                    {
                        EditorUtility.SetDirty(changedSo);
                        AssetDatabase.SaveAssetIfDirty(changedSo);
                    }
                    else
                    {
                        MarkObjectSceneDirty(t);
                    }
                }
            }
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            cmds = new List<GuiStreamCommand>();
            errorMsg = tie.InnerException.Message;
            Native.Log((int)LogType.Exception, $"CustomInspector {editorTypeName} failed: {tie.InnerException}");
        }
        catch (Exception ex)
        {
            cmds = new List<GuiStreamCommand>();
            errorMsg = ex.Message;
            Native.Log((int)LogType.Exception, $"CustomInspector {editorTypeName} failed: {ex}");
        }

        WriteGuiStreamSnapshot(hasCustomEditor: true, editorTypeName, title: "", errorMsg, cmds, outPtr, outLen);
        return 0;
    }

    static int[] CopyInstanceIds(int* ptr, int count)
    {
        if (ptr == null || count <= 0) return Array.Empty<int>();
        int n = Math.Min(count, 1024);
        var arr = new int[n];
        new ReadOnlySpan<int>(ptr, n).CopyTo(arr);
        return arr;
    }

    [UnmanagedCallersOnly]
    public static int ReadInspectorCustomGui(int* instanceIdsPtr, int instanceIdCount, float viewWidth, byte** outPtr, int* outLen)
    {
        if (outPtr == null || outLen == null) return 1;
        *outPtr = null;
        *outLen = 0;
        try
        {
            return EvaluateInspectorCustomGui(CopyInstanceIds(instanceIdsPtr, instanceIdCount), viewWidth, s_EmptyEvents, outPtr, outLen);
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"EditorGuiNativeBridge.ReadInspectorCustomGui failed: {e}");
            return 1;
        }
    }

    internal static byte[] ReadInspectorCustomGuiBytesForTests(int instanceId, float viewWidth = 360f) =>
        ReadInspectorCustomGuiBytesForTests(new[] { instanceId }, viewWidth);

    internal static byte[] ReadInspectorCustomGuiBytesForTests(int[] instanceIds, float viewWidth = 360f)
    {
        byte* outPtr = null;
        int outLen = 0;
        int rc = EvaluateInspectorCustomGui(instanceIds, viewWidth, s_EmptyEvents, &outPtr, &outLen);
        if (rc != 0) throw new InvalidOperationException($"ReadInspectorCustomGui returned {rc}");
        try
        {
            if (outPtr == null || outLen <= 0) return Array.Empty<byte>();
            var copy = new byte[outLen];
            new ReadOnlySpan<byte>(outPtr, outLen).CopyTo(copy);
            return copy;
        }
        finally { FreeBufferCore(outPtr); }
    }

    [UnmanagedCallersOnly]
    public static int DispatchInspectorCustomGuiEvents(int* instanceIdsPtr, int instanceIdCount, float viewWidth, byte* eventsPtr, int eventsLen, byte** outPtr, int* outLen)
    {
        if (outPtr == null || outLen == null) return 1;
        *outPtr = null;
        *outLen = 0;
        try
        {
            var events = DecodeGuiEvents(eventsPtr, eventsLen);
            return EvaluateInspectorCustomGui(CopyInstanceIds(instanceIdsPtr, instanceIdCount), viewWidth, events, outPtr, outLen);
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"EditorGuiNativeBridge.DispatchInspectorCustomGuiEvents failed: {e}");
            return 1;
        }
    }

    // ── 6. Custom EditorWindows list & render stream (binary "UBW1" / "UBG2", zero JSON) ────────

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

    static int EvaluateCustomWindow(int instanceId, float width, float height, List<GuiStreamEvent> events, byte** outPtr, int* outLen)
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

        float effectiveW = float.IsFinite(width) && width >= 64f ? width : (win.position.width >= 64f ? win.position.width : 840f);
        float effectiveH = float.IsFinite(height) && height >= 64f ? height : (win.position.height >= 64f ? win.position.height : 560f);
        if (MathF.Abs(win.position.width - effectiveW) >= 1f || MathF.Abs(win.position.height - effectiveH) >= 1f)
            win.position = new Rect(win.position.x, win.position.y, effectiveW, effectiveH);
        EditorGuiStream.SetCurrentWindowSize(effectiveW, effectiveH);

        string title = WindowTitle(win);
        string typeName = win.GetType().FullName ?? win.GetType().Name;
        List<GuiStreamCommand> cmds;
        string? errorMsg = null;
        try
        {
            var onGui = ScriptMessages.Find(win.GetType(), "OnGUI", Type.EmptyTypes);
            var vePanel = win.EnsureEditorPanelReady(effectiveW, effectiveH, pixelsPerPoint: 1f, tickPanel: false);
            bool hasRootVe = win.rootVisualElement != null
                && (win.rootVisualElement.childCount > 0 || win.rootVisualElement.generateVisualContent != null);
            if (hasRootVe)
            {
                cmds = Unbound.Editor.EditorUitkHost.RecordVisualElementCanvas(
                    win.rootVisualElement!,
                    vePanel,
                    effectiveW,
                    effectiveH,
                    null,
                    win.GetInstanceID(),
                    events,
                    out _);
                if (cmds.Count <= 2 && onGui != null)
                {
                    cmds = EditorGuiStream.Record(
                        win.GetInstanceID(),
                        events,
                        () => onGui.Invoke(win, null),
                        out _);
                }
            }
            else if (onGui != null)
            {
                cmds = EditorGuiStream.Record(
                    win.GetInstanceID(),
                    events,
                    () => onGui.Invoke(win, null),
                    out _);
                if (cmds.Count == 0 && win.rootVisualElement != null
                    && (win.rootVisualElement.childCount > 0 || win.rootVisualElement.generateVisualContent != null))
                {
                    EditorWindow.TickPanel(vePanel);
                    cmds = Unbound.Editor.EditorUitkHost.RecordVisualElementCanvas(
                        win.rootVisualElement,
                        vePanel,
                        effectiveW,
                        effectiveH,
                        null,
                        win.GetInstanceID(),
                        events,
                        out _);
                }
            }
            else
            {
                cmds = new List<GuiStreamCommand>();
            }
            title = WindowTitle(win);
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            cmds = new List<GuiStreamCommand>();
            errorMsg = tie.InnerException.Message;
            Native.Log((int)LogType.Exception, $"CustomWindow {typeName} failed: {tie.InnerException}");
        }
        catch (Exception ex)
        {
            cmds = new List<GuiStreamCommand>();
            errorMsg = ex.Message;
            Native.Log((int)LogType.Exception, $"CustomWindow {typeName} failed: {ex}");
        }

        WriteGuiStreamSnapshot(hasCustomEditor: true, typeName, title, errorMsg, cmds, outPtr, outLen);
        return 0;
    }

    [UnmanagedCallersOnly]
    public static int ReadCustomWindowRender(int instanceId, float width, float height, byte** outPtr, int* outLen)
    {
        if (outPtr == null || outLen == null) return 1;
        *outPtr = null;
        *outLen = 0;
        try
        {
            return EvaluateCustomWindow(instanceId, width, height, s_EmptyEvents, outPtr, outLen);
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"EditorGuiNativeBridge.ReadCustomWindowRender failed: {e}");
            return 1;
        }
    }

    [UnmanagedCallersOnly]
    public static int DispatchCustomWindowEvents(int instanceId, float width, float height, byte* eventsPtr, int eventsLen, byte** outPtr, int* outLen)
    {
        if (outPtr == null || outLen == null) return 1;
        *outPtr = null;
        *outLen = 0;
        try
        {
            var events = DecodeGuiEvents(eventsPtr, eventsLen);
            return EvaluateCustomWindow(instanceId, width, height, events, outPtr, outLen);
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
                if (c.Rect.HasValue) optFlags |= 16;
                if (c.Texture != null) optFlags |= 32;
                if (c.Color.HasValue || c.StrokeColor.HasValue) optFlags |= 64;
                if (c.Points != null && c.Points.Length >= 2) optFlags |= 128;
                w.Write(optFlags);

                byte extFlags = 0;
                bool hasRadii = c.CornerRadii.x > 0f || c.CornerRadii.y > 0f || c.CornerRadii.z > 0f || c.CornerRadii.w > 0f;
                bool hasTypo = c.FontSize > 0f || c.TextAlign != 3 || c.Italic || c.Wrap;
                bool hasMesh = c.Mesh != null && c.Mesh.Positions != null && c.Mesh.Positions.Length > 0 && c.Mesh.Indices != null && c.Mesh.Indices.Length >= 3;
                bool hasBorders = c.BorderWidths.HasValue && c.BorderColors != null && c.BorderColors.Length == 4;
                if (hasRadii) extFlags |= 1;
                if (hasTypo) extFlags |= 2;
                if (hasMesh) extFlags |= 4;
                if (hasBorders) extFlags |= 8;
                w.Write(extFlags);
                if (c.Min.HasValue) w.Write(c.Min.Value);
                if (c.Max.HasValue) w.Write(c.Max.Value);
                w.Write(c.Indent);
                WriteUtf8(w, c.MessageType);
                WriteUtf8(w, c.ObjectType);
                int optCount = c.Options?.Length ?? 0;
                w.Write((uint)optCount);
                for (int j = 0; j < optCount; j++)
                    WriteUtf8(w, c.Options![j]);
                if (c.Rect.HasValue)
                {
                    var r = c.Rect.Value;
                    w.Write(r.x);
                    w.Write(r.y);
                    w.Write(r.width);
                    w.Write(r.height);
                }
                if (c.Texture != null)
                {
                    var t = c.Texture;
                    w.Write(t.Handle);
                    w.Write(t.Width);
                    w.Write(t.Height);
                    w.Write(t.U0);
                    w.Write(t.V0);
                    w.Write(t.U1);
                    w.Write(t.V1);
                    w.Write(t.R);
                    w.Write(t.G);
                    w.Write(t.B);
                    w.Write(t.A);
                    w.Write(t.ChannelMask);
                    w.Write(t.MipLevel);
                }
                if (c.Color.HasValue || c.StrokeColor.HasValue)
                {
                    var col = c.Color ?? default;
                    var sc = c.StrokeColor ?? default;
                    w.Write(col.r);
                    w.Write(col.g);
                    w.Write(col.b);
                    w.Write(col.a);
                    w.Write(sc.r);
                    w.Write(sc.g);
                    w.Write(sc.b);
                    w.Write(sc.a);
                    w.Write(c.Thickness);
                }
                if (c.Points != null && c.Points.Length >= 2)
                {
                    int ptCount = Math.Min(c.Points.Length / 2, 16384);
                    w.Write((uint)ptCount);
                    for (int p = 0; p < ptCount; p++)
                    {
                        w.Write(c.Points[p * 2]);
                        w.Write(c.Points[p * 2 + 1]);
                    }
                }
                if (hasRadii)
                {
                    w.Write(c.CornerRadii.x);
                    w.Write(c.CornerRadii.y);
                    w.Write(c.CornerRadii.z);
                    w.Write(c.CornerRadii.w);
                }
                if (hasTypo)
                {
                    w.Write(c.FontSize);
                    w.Write(c.TextAlign);
                    byte tFlags = 0;
                    if (c.Italic) tFlags |= 1;
                    if (c.Wrap) tFlags |= 2;
                    w.Write(tFlags);
                }
                if (hasMesh)
                {
                    var m = c.Mesh!;
                    int vCount = Math.Min(m.Positions.Length, 65536);
                    w.Write((uint)vCount);
                    for (int v = 0; v < vCount; v++)
                    {
                        var pos = m.Positions[v];
                        var col = m.Colors != null && v < m.Colors.Length ? m.Colors[v] : new Color32(255, 255, 255, 255);
                        w.Write(pos.x);
                        w.Write(pos.y);
                        w.Write(col.r);
                        w.Write(col.g);
                        w.Write(col.b);
                        w.Write(col.a);
                    }
                    int iCount = Math.Min(m.Indices.Length, 196608);
                    w.Write((uint)iCount);
                    for (int idx = 0; idx < iCount; idx++)
                        w.Write((uint)Math.Max(0, m.Indices[idx]));
                }
                if (hasBorders)
                {
                    var bw = c.BorderWidths!.Value;
                    w.Write(bw.x);
                    w.Write(bw.y);
                    w.Write(bw.z);
                    w.Write(bw.w);
                    for (int side = 0; side < 4; side++)
                    {
                        var bc = c.BorderColors![side];
                        w.Write(bc.r);
                        w.Write(bc.g);
                        w.Write(bc.b);
                        w.Write(bc.a);
                    }
                }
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
            outStats->CpuScriptsMs = Unbound.Runtime.Profiling.ProfilerCore.LastScriptsMs;
            outStats->CpuPhysicsMs = Unbound.Runtime.Profiling.ProfilerCore.LastPhysicsMs;
            outStats->CpuRenderingMs = Unbound.Runtime.Profiling.ProfilerCore.LastRenderingMs;
            outStats->CpuAnimationMs = Unbound.Runtime.Profiling.ProfilerCore.LastAnimationMs;
            outStats->CpuAudioMs = Unbound.Runtime.Profiling.ProfilerCore.LastAudioMs;
            outStats->CpuUiMs = Unbound.Runtime.Profiling.ProfilerCore.LastUiMs;
            outStats->CpuWaitMs = Unbound.Runtime.Profiling.ProfilerCore.LastWaitMs;
            outStats->GcAllocBytesFrame = (ulong)Math.Max(0L, Unbound.Runtime.Profiling.ProfilerCore.LastGcAllocBytes);
            outStats->NativeMemoryMb = Environment.WorkingSet / (1024.0 * 1024.0);
            outStats->GcReservedMb = GC.GetGCMemoryInfo().TotalCommittedBytes / (1024.0 * 1024.0);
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

    // ── 8. Binary Editor Status Snapshot ("UBS1", zero JSON) ──────────────────────────────────

    static string CurrentPhaseString()
    {
        if (EditorSession.IsEnteringPlayMode) return "EnteringPlay";
        if (EditorSession.IsPlaying)
            return EditorApplication.isPaused ? "Paused" : "Play";
        return "Edit";
    }

    static string MakeObjectHandle(Object? obj)
    {
        if (obj == null || obj.m_Destroyed) return "";
        string prefix = obj is GameObject ? "go" : obj is Component ? "comp" : "obj";
        return $"{prefix}:{EditorSession.SessionGeneration}:{obj.GetInstanceID()}";
    }

    static float SafeFinite(float v) => float.IsFinite(v) ? v : 0f;

    [UnmanagedCallersOnly]
    public static int ReadStatus(byte** outPtr, int* outLen) => ReadStatusCore(outPtr, outLen);

    static int ReadStatusCore(byte** outPtr, int* outLen)
    {
        if (outPtr == null || outLen == null) return 1;
        *outPtr = null;
        *outLen = 0;
        try
        {
            var scenesList = new List<BinVal>();
            var activeScene = SceneRegistry.Active;
            foreach (var s in SceneRegistry.Loaded)
            {
                if (s == null || SceneRegistry.IsDontDestroyOnLoad(s)) continue;
                scenesList.Add(BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["handle"] = BinVal.I64(s.Handle.Value),
                    ["name"] = BinVal.Str(s.Name ?? ""),
                    ["path"] = BinVal.Str(s.Path ?? ""),
                    ["buildIndex"] = BinVal.I64(s.BuildIndex),
                    ["isLoaded"] = BinVal.Bool(s.IsLoaded),
                    ["isDirty"] = BinVal.Bool(s.IsDirty),
                    ["isActive"] = BinVal.Bool(ReferenceEquals(s, activeScene)),
                    ["rootCount"] = BinVal.I64(s.Roots.Count),
                }));
            }

            var undoNames = new List<string>();
            var redoNames = new List<string>();
            Undo.GetRecords(undoNames, redoNames);
            var undoVal = BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["canUndo"] = BinVal.Bool(Undo.HasUndo()),
                ["canRedo"] = BinVal.Bool(Undo.HasRedo()),
                ["currentGroup"] = BinVal.I64(Undo.GetCurrentGroup()),
                ["undoCount"] = BinVal.I64(undoNames.Count),
                ["redoCount"] = BinVal.I64(redoNames.Count),
                ["latestUndo"] = undoNames.Count > 0 ? BinVal.Str(undoNames[^1]) : BinVal.Null,
                ["latestRedo"] = redoNames.Count > 0 ? BinVal.Str(redoNames[^1]) : BinVal.Null,
            });

            var camVal = BuildEditorCameraBinVal();

            var selectedIds = new List<string>();
            var rawSel = Selection.CurrentIdsSpan;
            for (int i = 0; i < rawSel.Length; i++)
            {
                if (ObjectRegistry.FindById(rawSel[i]) is GameObject selGo && !selGo.m_Destroyed)
                    selectedIds.Add(MakeObjectHandle(selGo));
            }
            var activeSel = Selection.activeGameObject;
            string activeHandle = (activeSel != null && !activeSel.m_Destroyed) ? MakeObjectHandle(activeSel) : "";

            s_Scratch.SetLength(0);
            using (var w = new BinaryWriter(s_Scratch, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicStatus);
                WriteUtf8(w, CurrentPhaseString());
                byte flags = 0;
                if (EditorSession.IsPlaying) flags |= 1;
                if (EditorApplication.isPaused) flags |= 2;
                w.Write(flags);
                w.Write((ulong)EditorSession.SessionGeneration);
                WriteBinVal(w, BinVal.Arr(scenesList));
                WriteBinVal(w, undoVal);
                WriteBinVal(w, camVal);
                w.Write((uint)selectedIds.Count);
                for (int i = 0; i < selectedIds.Count; i++)
                    WriteUtf8(w, selectedIds[i]);
                WriteUtf8(w, activeHandle);
                WriteUtf8(w, EditModeView.CurrentToolName());
                WriteUtf8(w, EditModeView.CurrentPivotSpaceName());
                var snm = StageNavigationManager.instance;
                var activePreview = !EditorSession.IsPlaying ? ActivePreviewStage : null;
                if (activePreview != null && !string.IsNullOrEmpty(activePreview.assetPath))
                {
                    WriteUtf8(w, activePreview.assetPath);
                    byte prefabStageFlags = 0;
                    if (activePreview is ModelAssetPreviewStage) prefabStageFlags |= 1;
                    if (activePreview is PrefabStage ps)
                    {
                        if (ps.hasUnsavedChanges) prefabStageFlags |= 2;
                        if (ps.mode == PrefabStage.Mode.InContext) prefabStageFlags |= 4;
                    }
                    if (snm.autoSave) prefabStageFlags |= 8;
                    w.Write(prefabStageFlags);
                }
                else
                {
                    WriteUtf8(w, "");
                    byte prefabStageFlags = 0;
                    if (snm.autoSave) prefabStageFlags |= 8;
                    w.Write(prefabStageFlags);
                }
                w.Write((byte)snm.contextRenderMode);
                var history = snm.stageHistory;
                w.Write((uint)history.Count);
                for (int i = 0; i < history.Count; i++)
                {
                    var st = history[i];
                    string stPath = st?.assetPath ?? "";
                    string stName;
                    byte stFlags = 0;
                    if (st is PrefabStage pst)
                    {
                        stName = !string.IsNullOrEmpty(stPath) ? Path.GetFileNameWithoutExtension(stPath) : (pst.name ?? "Prefab");
                        stFlags |= 1;
                        if (pst.mode == PrefabStage.Mode.InContext) stFlags |= 4;
                        if (pst.hasUnsavedChanges) stFlags |= 8;
                    }
                    else if (st is ModelAssetPreviewStage mst)
                    {
                        stName = !string.IsNullOrEmpty(stPath) ? Path.GetFileNameWithoutExtension(stPath) : "Model";
                        stFlags |= 1 | 2;
                    }
                    else
                    {
                        var actScene = SceneRegistry.Active;
                        stName = !string.IsNullOrEmpty(actScene?.Name) ? actScene.Name : "Scene";
                        stPath = actScene?.Path ?? "";
                        if (actScene != null && actScene.IsDirty) stFlags |= 8;
                    }
                    WriteUtf8(w, stName);
                    WriteUtf8(w, stPath);
                    w.Write(stFlags);
                }
                w.Flush();
            }
            ExportBuffer(s_Scratch, outPtr, outLen);
            return 0;
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"EditorGuiNativeBridge.ReadStatus failed: {e}");
            return 1;
        }
    }

    // ── 9. Unified Typed Binary GUI Op Dispatcher ("UBQ1" -> "UBR1", zero JSON) ───────────────

    [UnmanagedCallersOnly]
    public static int ExecuteGuiOp(int opCode, byte* reqPtr, int reqLen, byte** outPtr, int* outLen) =>
        ExecuteGuiOpCore(opCode, reqPtr, reqLen, outPtr, outLen);

    static int ExecuteGuiOpCore(int opCode, byte* reqPtr, int reqLen, byte** outPtr, int* outLen)
    {
        if (outPtr == null || outLen == null) return 1;
        *outPtr = null;
        *outLen = 0;
        try
        {
            var span = (reqPtr != null && reqLen > 0) ? new ReadOnlySpan<byte>(reqPtr, reqLen) : ReadOnlySpan<byte>.Empty;
            var guiOp = (GuiOp)opCode;
            if (guiOp == GuiOp.ImporterApply)
            {
                ExecuteImporterApply(span, outPtr, outLen);
                return 0;
            }

            int pos = 0;
            if (span.Length > 0)
            {
                uint magic = ReadU32(span, ref pos);
                if (magic != MagicOpReq)
                    throw new GuiOpError("invalid_request", $"Invalid binary op request magic 0x{magic:x8}.");
            }

            if (guiOp == GuiOp.ImporterGet)
            {
                ExecuteImporterGet(span, ref pos, outPtr, outLen);
                return 0;
            }
            if (guiOp == GuiOp.MenuList)
            {
                ExecuteMenuList(span, ref pos, outPtr, outLen);
                return 0;
            }

            BinVal? result = DispatchGuiOp(guiOp, span, ref pos);
            WriteOpOk(result, outPtr, outLen);
            return 0;
        }
        catch (GuiOpError err)
        {
            WriteOpErr(err.Code, err.Message, outPtr, outLen);
            return 0;
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            WriteOpErr("exception", tie.InnerException.Message, outPtr, outLen);
            return 0;
        }
        catch (Exception e)
        {
            WriteOpErr("exception", e.Message, outPtr, outLen);
            return 0;
        }
    }

    static BinVal? DispatchGuiOp(GuiOp op, ReadOnlySpan<byte> req, ref int pos) => op switch
    {
        // Play Mode
        GuiOp.PlayEnter => OpPlayEnter(req, ref pos),
        GuiOp.PlayStop => OpPlayStop(),
        GuiOp.PlayPause => OpPlayPause(),
        GuiOp.PlayResume => OpPlayResume(),
        GuiOp.PlayStep => OpPlayStep(),

        // Undo / Redo
        GuiOp.Undo => OpUndo(req, ref pos),
        GuiOp.Redo => OpRedo(req, ref pos),
        GuiOp.UndoBeginGroup => OpUndoBeginGroup(req, ref pos),
        GuiOp.UndoEndGroup => OpUndoEndGroup(req, ref pos),

        // Editor Selection / Tool / Camera
        GuiOp.EditorSelectionSet => OpEditorSelectionSet(req, ref pos),
        GuiOp.EditorToolSet => OpEditorToolSet(req, ref pos),
        GuiOp.EditorCameraSet => OpEditorCameraSet(req, ref pos),
        GuiOp.EditorCameraFocus => OpEditorCameraFocus(req, ref pos),
        GuiOp.SceneDragPreview => OpSceneDragPreview(req, ref pos),
        GuiOp.SceneDragCommit => OpSceneDragCommit(req, ref pos),
        GuiOp.SceneMarqueeSelect => OpSceneMarqueeSelect(req, ref pos),

        // Scenes
        GuiOp.SceneNew => OpSceneNew(req, ref pos),
        GuiOp.SceneOpen => OpSceneOpen(req, ref pos),
        GuiOp.SceneClose => OpSceneClose(req, ref pos),
        GuiOp.SceneSetActive => OpSceneSetActive(req, ref pos),
        GuiOp.SceneSave => OpSceneSave(req, ref pos),
        GuiOp.SceneSaveAll => OpSceneSaveAll(),

        // GameObjects / Transform / Components / Properties / UI
        GuiOp.GameObjectCreate => OpGameObjectCreate(req, ref pos),
        GuiOp.GameObjectDuplicate => OpGameObjectDuplicate(req, ref pos),
        GuiOp.GameObjectDelete => OpGameObjectDelete(req, ref pos),
        GuiOp.GameObjectModify => OpGameObjectModify(req, ref pos),
        GuiOp.TransformSet => OpTransformSet(req, ref pos),
        GuiOp.ComponentAdd => OpComponentAdd(req, ref pos),
        GuiOp.ComponentRemove => OpComponentRemove(req, ref pos),
        GuiOp.ComponentSetEnabled => OpComponentSetEnabled(req, ref pos),
        GuiOp.ComponentReorder => OpComponentReorder(req, ref pos),
        GuiOp.PropertySet => OpPropertySet(req, ref pos),
        GuiOp.UiCreate => OpUiCreate(req, ref pos),
        GuiOp.ComponentReset => OpComponentReset(req, ref pos),
        GuiOp.ComponentPasteAsNew => OpComponentPasteAsNew(req, ref pos),
        GuiOp.ComponentCatalogGet => OpComponentCatalogGet(),
        GuiOp.MultiPropertySet => OpMultiPropertySet(req, ref pos),
        GuiOp.ObjectIconSet => OpObjectIconSet(req, ref pos),
        GuiOp.FindReferencesInScene => OpFindReferencesInScene(req, ref pos),
        GuiOp.ColliderEditSet => OpColliderEditSet(req, ref pos),
        GuiOp.SceneVisibilitySet => OpSceneVisibilitySet(req, ref pos),
        GuiOp.ScenePickingSet => OpScenePickingSet(req, ref pos),
        GuiOp.GameObjectCopyPaste => OpGameObjectCopyPaste(req, ref pos),

        // Prefabs
        GuiOp.PrefabInstantiate => OpPrefabInstantiate(req, ref pos),
        GuiOp.PrefabCreate => OpPrefabCreate(req, ref pos),
        GuiOp.PrefabUnpack => OpPrefabUnpack(req, ref pos),
        GuiOp.PrefabOverridesGet => OpPrefabOverridesGet(req, ref pos),
        GuiOp.PrefabOverrideApply => OpPrefabOverrideApply(req, ref pos),
        GuiOp.PrefabOverrideRevert => OpPrefabOverrideRevert(req, ref pos),
        GuiOp.PrefabEditOpen => OpPrefabEditOpen(req, ref pos),
        GuiOp.PrefabEditSave => OpPrefabEditSave(),
        GuiOp.PrefabEditClose => OpPrefabEditClose(req, ref pos),
        GuiOp.StageNavigateTo => OpStageNavigateTo(req, ref pos),
        GuiOp.PrefabStageSetOptions => OpPrefabStageSetOptions(req, ref pos),

        // Assets
        GuiOp.AssetFind => OpAssetFind(req, ref pos),
        GuiOp.AssetInfo => OpAssetInfo(req, ref pos),
        GuiOp.AssetPropertyGet => OpAssetPropertyGet(req, ref pos),
        GuiOp.AssetPropertySet => OpAssetPropertySet(req, ref pos),
        GuiOp.AssetCreate => OpAssetCreate(req, ref pos),
        GuiOp.AssetCopy => OpAssetCopy(req, ref pos),
        GuiOp.AssetMove => OpAssetMove(req, ref pos),
        GuiOp.AssetDelete => OpAssetDelete(req, ref pos),
        GuiOp.AssetRefresh => OpAssetRefresh(),
        GuiOp.AssetReimport => OpAssetReimport(req, ref pos),
        GuiOp.ShaderListGet => OpShaderListGet(),
        GuiOp.MaterialSetShader => OpMaterialSetShader(req, ref pos),
        GuiOp.AssetPreviewUpdate => OpAssetPreviewUpdate(req, ref pos),
        GuiOp.AudioPreviewWaveform => OpAudioPreviewWaveform(req, ref pos),
        GuiOp.AudioPreviewPlayStop => OpAudioPreviewPlayStop(req, ref pos),
        GuiOp.AssetSubAssetsGet => OpAssetSubAssetsGet(req, ref pos),
        GuiOp.AssetThumbnailRender => OpAssetThumbnailRender(req, ref pos),

        // Menus & Custom Windows
        GuiOp.MenuExecute => OpMenuExecute(req, ref pos),
        GuiOp.CustomWindowClose => OpCustomWindowClose(req, ref pos),
        GuiOp.OpenSpriteEditor => OpOpenSpriteEditor(req, ref pos),

        // Settings, Packages & Validation
        GuiOp.TagsLayersGet => OpTagsLayersGet(),
        GuiOp.TagsLayersSet => OpTagsLayersSet(req, ref pos),
        GuiOp.RenderSettingsGet => OpRenderSettingsGet(),
        GuiOp.RenderSettingsSet => OpRenderSettingsSet(req, ref pos),
        GuiOp.PhysicsSettingsGet => OpPhysicsSettingsGet(req, ref pos),
        GuiOp.PhysicsSettingsSet => OpPhysicsSettingsSet(req, ref pos),
        GuiOp.BuildSettingsGet => OpBuildSettingsGet(),
        GuiOp.BuildSettingsSet => OpBuildSettingsSet(req, ref pos),
        GuiOp.QualitySettingsGet => OpQualitySettingsGet(),
        GuiOp.QualitySettingsSet => OpQualitySettingsSet(req, ref pos),
        GuiOp.PlayerSettingsGet => OpPlayerSettingsGet(),
        GuiOp.PlayerSettingsSet => OpPlayerSettingsSet(req, ref pos),
        GuiOp.ProjectSettingsGet => OpProjectSettingsGet(req, ref pos),
        GuiOp.ProjectSettingsSet => OpProjectSettingsSet(req, ref pos),
        GuiOp.PackagesList => OpPackagesList(),
        GuiOp.SceneValidate => OpSceneValidate(),
        GuiOp.AsyncShaderCompilationSet => OpAsyncShaderCompilationSet(req, ref pos),

        // Animation & Animator
        GuiOp.AnimationClipGet => OpAnimationClipGet(req, ref pos),
        GuiOp.AnimationClipSetCurve => OpAnimationClipSetCurve(req, ref pos),
        GuiOp.AnimatorControllerInspect => OpAnimatorControllerInspect(req, ref pos),
        GuiOp.AnimatorControllerEdit => OpAnimatorControllerEdit(req, ref pos),

        // Built-in Core Windows (E017)
        GuiOp.NavMeshGet => OpNavMeshGet(),
        GuiOp.NavMeshBake => OpNavMeshBake(req, ref pos),
        GuiOp.NavMeshClear => OpNavMeshClear(),
        GuiOp.NavMeshSetArea => OpNavMeshSetArea(req, ref pos),
        GuiOp.LightingStateGet => OpLightingStateGet(),
        GuiOp.LightingSettingsSet => OpLightingSettingsSet(req, ref pos),
        GuiOp.LightingBake => OpLightingBake(),
        GuiOp.LightingClear => OpLightingClear(),
        GuiOp.LightExplorerGet => OpLightExplorerGet(),
        GuiOp.AnimationPreviewSample => OpAnimationPreviewSample(req, ref pos),
        GuiOp.AudioMixerStateGet => OpAudioMixerStateGet(),
        GuiOp.AudioMixerSet => OpAudioMixerSet(req, ref pos),
        GuiOp.PhysicsDebugStatsGet => OpPhysicsDebugStatsGet(),
        GuiOp.OcclusionStateGet => OpOcclusionStateGet(),
        GuiOp.OcclusionBake => OpOcclusionBake(req, ref pos),
        GuiOp.OcclusionClear => OpOcclusionClear(),

        _ => throw new GuiOpError("unknown_op", $"Unknown native GUI opcode {(int)op}."),
    };

    static void WriteOpOk(BinVal? value, byte** outPtr, int* outLen)
    {
        s_Scratch.SetLength(0);
        using (var w = new BinaryWriter(s_Scratch, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(MagicOpResp);
            w.Write((byte)0); // status = Ok
            if (value == null)
            {
                w.Write((byte)0);
            }
            else
            {
                w.Write((byte)1);
                WriteBinVal(w, value);
            }
            w.Flush();
        }
        ExportBuffer(s_Scratch, outPtr, outLen);
    }

    static void WriteOpErr(string code, string message, byte** outPtr, int* outLen)
    {
        s_Scratch.SetLength(0);
        using (var w = new BinaryWriter(s_Scratch, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(MagicOpResp);
            w.Write((byte)1); // status = Err
            WriteUtf8(w, code);
            WriteUtf8(w, message);
            w.Flush();
        }
        ExportBuffer(s_Scratch, outPtr, outLen);
    }

    // ── Shared Binary Value Tree & Primitive Readers (Zero JSON) ──────────────────────────────

    internal sealed class BinVal
    {
        public readonly byte Tag;
        public readonly bool BoolVal;
        public readonly long I64Val;
        public readonly double F64Val;
        public readonly string? StrVal;
        public readonly List<BinVal>? ArrVal;
        public readonly Dictionary<string, BinVal>? ObjVal;

        public static readonly BinVal Null = new(ValNull);

        BinVal(byte tag) => Tag = tag;
        BinVal(bool b) { Tag = ValBool; BoolVal = b; }
        BinVal(long l) { Tag = ValI64; I64Val = l; }
        BinVal(double d) { Tag = ValF64; F64Val = d; }
        BinVal(string s) { Tag = ValString; StrVal = s; }
        BinVal(List<BinVal> a) { Tag = ValArray; ArrVal = a; }
        BinVal(Dictionary<string, BinVal> o) { Tag = ValObject; ObjVal = o; }

        public static BinVal Bool(bool b) => new(b);
        public static BinVal I64(long l) => new(l);
        public static BinVal F64(double d) => double.IsFinite(d) ? new(d) : new(0.0);
        public static BinVal Str(string? s) => s == null ? Null : new(s);
        public static BinVal Arr(List<BinVal> a) => new(a);
        public static BinVal Obj(Dictionary<string, BinVal> o) => new(o);
        public static BinVal Obj() => new(new Dictionary<string, BinVal>(StringComparer.Ordinal));

        public bool IsNull => Tag == ValNull;
        public bool TryGet(string key, out BinVal val)
        {
            if (ObjVal != null && ObjVal.TryGetValue(key, out var found))
            {
                val = found;
                return true;
            }
            val = Null;
            return false;
        }
        public string? GetStr(string key, string? fallback = null) =>
            TryGet(key, out var v) && v.Tag == ValString ? v.StrVal : fallback;
        public bool? GetBool(string key) =>
            TryGet(key, out var v) && v.Tag == ValBool ? v.BoolVal : null;
        public int? GetInt(string key) =>
            TryGet(key, out var v) ? v.AsInt() : null;
        public long? GetLong(string key) =>
            TryGet(key, out var v) ? v.AsLong() : null;
        public float? GetFloat(string key) =>
            TryGet(key, out var v) ? v.AsFloat() : null;
        public double? GetDouble(string key) =>
            TryGet(key, out var v) ? v.AsDouble() : null;
        public List<BinVal>? GetArr(string key) =>
            TryGet(key, out var v) && v.Tag == ValArray ? v.ArrVal : null;
        public BinVal? GetObj(string key) =>
            TryGet(key, out var v) && v.Tag == ValObject ? v : null;

        public int? AsInt() => Tag switch
        {
            ValI64 => checked((int)I64Val),
            ValF64 when double.IsFinite(F64Val) && Math.Truncate(F64Val) == F64Val => checked((int)(long)F64Val),
            _ => null,
        };
        public long? AsLong() => Tag switch
        {
            ValI64 => I64Val,
            ValF64 when double.IsFinite(F64Val) && Math.Truncate(F64Val) == F64Val => (long)F64Val,
            _ => null,
        };
        public float? AsFloat() => Tag switch
        {
            ValI64 => (float)I64Val,
            ValF64 when double.IsFinite(F64Val) => (float)F64Val,
            _ => null,
        };
        public double? AsDouble() => Tag switch
        {
            ValI64 => (double)I64Val,
            ValF64 when double.IsFinite(F64Val) => F64Val,
            _ => null,
        };
    }

    static BinVal ToBinVal(Vector2 v) => BinVal.Obj(new Dictionary<string, BinVal>
    {
        ["x"] = BinVal.F64(SafeFinite(v.x)),
        ["y"] = BinVal.F64(SafeFinite(v.y)),
    });

    static BinVal ToBinVal(Vector3 v) => BinVal.Obj(new Dictionary<string, BinVal>
    {
        ["x"] = BinVal.F64(SafeFinite(v.x)),
        ["y"] = BinVal.F64(SafeFinite(v.y)),
        ["z"] = BinVal.F64(SafeFinite(v.z)),
    });

    static BinVal ToBinVal(Quaternion q) => BinVal.Obj(new Dictionary<string, BinVal>
    {
        ["x"] = BinVal.F64(SafeFinite(q.x)),
        ["y"] = BinVal.F64(SafeFinite(q.y)),
        ["z"] = BinVal.F64(SafeFinite(q.z)),
        ["w"] = BinVal.F64(SafeFinite(q.w)),
    });

    static BinVal ToBinVal(Color c) => BinVal.Obj(new Dictionary<string, BinVal>
    {
        ["r"] = BinVal.F64(SafeFinite(c.r)),
        ["g"] = BinVal.F64(SafeFinite(c.g)),
        ["b"] = BinVal.F64(SafeFinite(c.b)),
        ["a"] = BinVal.F64(SafeFinite(c.a)),
    });

    static void WriteBinVal(BinaryWriter w, BinVal? v, int depth = 0)
    {
        if (v == null || v.Tag == ValNull || depth >= MaxValueDepth)
        {
            w.Write(ValNull);
            return;
        }
        switch (v.Tag)
        {
            case ValBool:
                w.Write(ValBool);
                w.Write(v.BoolVal ? (byte)1 : (byte)0);
                break;
            case ValI64:
                w.Write(ValI64);
                w.Write(v.I64Val);
                break;
            case ValF64:
                w.Write(ValF64);
                w.Write(v.F64Val);
                break;
            case ValString:
                w.Write(ValString);
                WriteUtf8(w, v.StrVal);
                break;
            case ValArray:
                w.Write(ValArray);
                int arrLen = v.ArrVal?.Count ?? 0;
                w.Write((uint)arrLen);
                for (int i = 0; i < arrLen; i++)
                    WriteBinVal(w, v.ArrVal![i], depth + 1);
                break;
            case ValObject:
                w.Write(ValObject);
                int mapLen = v.ObjVal?.Count ?? 0;
                w.Write((uint)mapLen);
                if (v.ObjVal != null)
                {
                    foreach (var kv in v.ObjVal)
                    {
                        WriteUtf8(w, kv.Key);
                        WriteBinVal(w, kv.Value, depth + 1);
                    }
                }
                break;
            default:
                w.Write(ValNull);
                break;
        }
    }

    static BinVal ReadBinVal(ReadOnlySpan<byte> s, ref int pos, int depth = 0)
    {
        if (depth >= MaxValueDepth)
            throw new GuiOpError("invalid_request", $"Binary value nesting depth exceeded ({MaxValueDepth}).");
        byte tag = ReadU8(s, ref pos);
        switch (tag)
        {
            case ValNull: return BinVal.Null;
            case ValBool: return BinVal.Bool(ReadU8(s, ref pos) != 0);
            case ValI64: return BinVal.I64(ReadI64(s, ref pos));
            case ValF64: return BinVal.F64(ReadF64(s, ref pos));
            case ValString: return BinVal.Str(ReadUtf8(s, ref pos));
            case ValArray:
            {
                int count = (int)ReadU32(s, ref pos);
                var list = new List<BinVal>(Math.Min(count, 256));
                for (int i = 0; i < count; i++)
                    list.Add(ReadBinVal(s, ref pos, depth + 1));
                return BinVal.Arr(list);
            }
            case ValObject:
            {
                int count = (int)ReadU32(s, ref pos);
                var map = new Dictionary<string, BinVal>(Math.Min(count, 64), StringComparer.Ordinal);
                for (int i = 0; i < count; i++)
                {
                    string k = ReadUtf8(s, ref pos);
                    map[k] = ReadBinVal(s, ref pos, depth + 1);
                }
                return BinVal.Obj(map);
            }
            default:
                throw new GuiOpError("invalid_request", $"Unknown binary value tag {tag}.");
        }
    }

    static bool ReadBool(ReadOnlySpan<byte> s, ref int pos) => ReadU8(s, ref pos) != 0;

    static int ReadI32(ReadOnlySpan<byte> s, ref int pos)
    {
        if (pos + 4 > s.Length) throw new EndOfStreamException();
        int v = BitConverter.ToInt32(s.Slice(pos, 4));
        pos += 4;
        return v;
    }

    static ulong ReadU64(ReadOnlySpan<byte> s, ref int pos)
    {
        if (pos + 8 > s.Length) throw new EndOfStreamException();
        ulong v = BitConverter.ToUInt64(s.Slice(pos, 8));
        pos += 8;
        return v;
    }

    static float ReadF32(ReadOnlySpan<byte> s, ref int pos)
    {
        if (pos + 4 > s.Length) throw new EndOfStreamException();
        float v = BitConverter.ToSingle(s.Slice(pos, 4));
        pos += 4;
        return v;
    }

    static string? ReadOptStr(ReadOnlySpan<byte> s, ref int pos) =>
        ReadBool(s, ref pos) ? ReadUtf8(s, ref pos) : null;

    static bool? ReadOptBool(ReadOnlySpan<byte> s, ref int pos) =>
        ReadBool(s, ref pos) ? ReadBool(s, ref pos) : null;

    static int? ReadOptI32(ReadOnlySpan<byte> s, ref int pos) =>
        ReadBool(s, ref pos) ? ReadI32(s, ref pos) : null;

    static float? ReadOptF32(ReadOnlySpan<byte> s, ref int pos) =>
        ReadBool(s, ref pos) ? ReadF32(s, ref pos) : null;

    static Vector3? ReadOptVec3(ReadOnlySpan<byte> s, ref int pos)
    {
        if (!ReadBool(s, ref pos)) return null;
        float x = ReadF32(s, ref pos);
        float y = ReadF32(s, ref pos);
        float z = ReadF32(s, ref pos);
        return new Vector3(x, y, z);
    }

    static List<string> ReadStrList(ReadOnlySpan<byte> s, ref int pos)
    {
        int count = (int)ReadU32(s, ref pos);
        var list = new List<string>(Math.Min(count, 256));
        for (int i = 0; i < count; i++)
            list.Add(ReadUtf8(s, ref pos));
        return list;
    }

    static Vector2 ParseBinVec2(BinVal v, string label)
    {
        if (v.Tag == ValArray && v.ArrVal is { Count: 2 })
            return new Vector2(v.ArrVal[0].AsFloat() ?? 0f, v.ArrVal[1].AsFloat() ?? 0f);
        if (v.Tag == ValObject)
            return new Vector2(v.GetFloat("x") ?? 0f, v.GetFloat("y") ?? 0f);
        throw new GuiOpError("type_mismatch", $"'{label}' must be [x, y] or {{x, y}}.");
    }

    static Vector3 ParseBinVec3(BinVal v, string label)
    {
        if (v.Tag == ValArray && v.ArrVal is { Count: 3 })
            return new Vector3(v.ArrVal[0].AsFloat() ?? 0f, v.ArrVal[1].AsFloat() ?? 0f, v.ArrVal[2].AsFloat() ?? 0f);
        if (v.Tag == ValObject)
            return new Vector3(v.GetFloat("x") ?? 0f, v.GetFloat("y") ?? 0f, v.GetFloat("z") ?? 0f);
        throw new GuiOpError("type_mismatch", $"'{label}' must be [x, y, z] or {{x, y, z}}.");
    }

    static Vector4 ParseBinVec4(BinVal v, string label)
    {
        if (v.Tag == ValArray && v.ArrVal is { Count: 4 })
            return new Vector4(v.ArrVal[0].AsFloat() ?? 0f, v.ArrVal[1].AsFloat() ?? 0f, v.ArrVal[2].AsFloat() ?? 0f, v.ArrVal[3].AsFloat() ?? 0f);
        if (v.Tag == ValObject)
            return new Vector4(v.GetFloat("x") ?? 0f, v.GetFloat("y") ?? 0f, v.GetFloat("z") ?? 0f, v.GetFloat("w") ?? 0f);
        throw new GuiOpError("type_mismatch", $"'{label}' must be [x, y, z, w] or {{x, y, z, w}}.");
    }

    static Color ParseBinColor(BinVal v, string label)
    {
        if (v.Tag == ValArray && v.ArrVal is { Count: >= 3 and <= 4 })
            return new Color(
                v.ArrVal[0].AsFloat() ?? 0f,
                v.ArrVal[1].AsFloat() ?? 0f,
                v.ArrVal[2].AsFloat() ?? 0f,
                v.ArrVal.Count == 4 ? (v.ArrVal[3].AsFloat() ?? 1f) : 1f);
        if (v.Tag == ValObject)
            return new Color(
                v.GetFloat("r") ?? 0f,
                v.GetFloat("g") ?? 0f,
                v.GetFloat("b") ?? 0f,
                v.GetFloat("a") ?? 1f);
        throw new GuiOpError("type_mismatch", $"'{label}' must be [r,g,b(,a)] or {{r,g,b,a}}.");
    }

    static BinVal SerializePropertyBinVal(SerializedProperty? prop, int depth = 0)
    {
        if (prop == null || depth >= MaxValueDepth) return BinVal.Null;
        if (prop.isArray && prop.propertyType != SerializedPropertyType.String)
        {
            int count = prop.arraySize;
            var arr = new List<BinVal>(count);
            for (int i = 0; i < count; i++)
                arr.Add(SerializePropertyBinVal(prop.GetArrayElementAtIndex(i), depth + 1));
            return BinVal.Arr(arr);
        }
        switch (prop.propertyType)
        {
            case SerializedPropertyType.Integer:
                return BinVal.I64(prop.type == "long" || prop.type == "int64" ? prop.longValue : prop.intValue);
            case SerializedPropertyType.Boolean:
                return BinVal.Bool(prop.boolValue);
            case SerializedPropertyType.Float:
                return BinVal.F64(prop.type == "double" ? prop.doubleValue : prop.floatValue);
            case SerializedPropertyType.String:
                return BinVal.Str(prop.stringValue ?? "");
            case SerializedPropertyType.Color:
                return ToBinVal(prop.colorValue);
            case SerializedPropertyType.ObjectReference:
                return SerializeObjectRefBinVal(prop.objectReferenceValue);
            case SerializedPropertyType.LayerMask:
            case SerializedPropertyType.ArraySize:
                return BinVal.I64(prop.intValue);
            case SerializedPropertyType.Enum:
            {
                var names = prop.enumNames;
                int idx = prop.enumValueIndex;
                string? name = (names != null && idx >= 0 && idx < names.Length) ? names[idx] : null;
                return BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["index"] = BinVal.I64(idx),
                    ["value"] = BinVal.I64(prop.intValue),
                    ["name"] = BinVal.Str(name),
                });
            }
            case SerializedPropertyType.Vector2:
                return ToBinVal(prop.vector2Value);
            case SerializedPropertyType.Vector3:
                return ToBinVal(prop.vector3Value);
            case SerializedPropertyType.Vector4:
                return BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["x"] = BinVal.F64(SafeFinite(prop.vector4Value.x)),
                    ["y"] = BinVal.F64(SafeFinite(prop.vector4Value.y)),
                    ["z"] = BinVal.F64(SafeFinite(prop.vector4Value.z)),
                    ["w"] = BinVal.F64(SafeFinite(prop.vector4Value.w)),
                });
            case SerializedPropertyType.Quaternion:
                return ToBinVal(prop.quaternionValue);
            case SerializedPropertyType.Rect:
            {
                var r = prop.rectValue;
                return BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["x"] = BinVal.F64(SafeFinite(r.x)),
                    ["y"] = BinVal.F64(SafeFinite(r.y)),
                    ["width"] = BinVal.F64(SafeFinite(r.width)),
                    ["height"] = BinVal.F64(SafeFinite(r.height)),
                });
            }
            case SerializedPropertyType.Vector2Int:
            {
                var v = prop.vector2IntValue;
                return BinVal.Obj(new Dictionary<string, BinVal> { ["x"] = BinVal.I64(v.x), ["y"] = BinVal.I64(v.y) });
            }
            case SerializedPropertyType.Vector3Int:
            {
                var v = prop.vector3IntValue;
                return BinVal.Obj(new Dictionary<string, BinVal> { ["x"] = BinVal.I64(v.x), ["y"] = BinVal.I64(v.y), ["z"] = BinVal.I64(v.z) });
            }
            case SerializedPropertyType.RectInt:
            {
                var r = prop.rectIntValue;
                return BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["x"] = BinVal.I64(r.x), ["y"] = BinVal.I64(r.y),
                    ["width"] = BinVal.I64(r.width), ["height"] = BinVal.I64(r.height),
                });
            }
            case SerializedPropertyType.Bounds:
            {
                var b = prop.boundsValue;
                return BinVal.Obj(new Dictionary<string, BinVal> { ["center"] = ToBinVal(b.center), ["size"] = ToBinVal(b.size) });
            }
            case SerializedPropertyType.BoundsInt:
            {
                var b = prop.boundsIntValue;
                return BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["position"] = BinVal.Obj(new Dictionary<string, BinVal> { ["x"] = BinVal.I64(b.position.x), ["y"] = BinVal.I64(b.position.y), ["z"] = BinVal.I64(b.position.z) }),
                    ["size"] = BinVal.Obj(new Dictionary<string, BinVal> { ["x"] = BinVal.I64(b.size.x), ["y"] = BinVal.I64(b.size.y), ["z"] = BinVal.I64(b.size.z) }),
                });
            }
            case SerializedPropertyType.Character:
                return BinVal.Str(((char)prop.intValue).ToString());
            case SerializedPropertyType.Hash128:
                return BinVal.Str(prop.hash128Value.ToString());
            case SerializedPropertyType.AnimationCurve:
            {
                var c = prop.animationCurveValue;
                if (c == null) return BinVal.Null;
                var keys = new List<BinVal>(c.keys.Length);
                foreach (var k in c.keys)
                {
                    keys.Add(BinVal.Obj(new Dictionary<string, BinVal>
                    {
                        ["time"] = BinVal.F64(SafeFinite(k.time)),
                        ["value"] = BinVal.F64(SafeFinite(k.value)),
                        ["inTangent"] = BinVal.F64(SafeFinite(k.inTangent)),
                        ["outTangent"] = BinVal.F64(SafeFinite(k.outTangent)),
                        ["inWeight"] = BinVal.F64(SafeFinite(k.inWeight)),
                        ["outWeight"] = BinVal.F64(SafeFinite(k.outWeight)),
                        ["weightedMode"] = BinVal.Str(k.weightedMode.ToString()),
                    }));
                }
                return BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["preWrapMode"] = BinVal.Str(c.preWrapMode.ToString()),
                    ["postWrapMode"] = BinVal.Str(c.postWrapMode.ToString()),
                    ["keys"] = BinVal.Arr(keys),
                });
            }
            case SerializedPropertyType.Gradient:
            {
                var g = prop.gradientValue;
                if (g == null) return BinVal.Null;
                var cks = new List<BinVal>(g.colorKeys.Length);
                foreach (var ck in g.colorKeys)
                    cks.Add(BinVal.Obj(new Dictionary<string, BinVal> { ["color"] = ToBinVal(ck.color), ["time"] = BinVal.F64(SafeFinite(ck.time)) }));
                var aks = new List<BinVal>(g.alphaKeys.Length);
                foreach (var ak in g.alphaKeys)
                    aks.Add(BinVal.Obj(new Dictionary<string, BinVal> { ["alpha"] = BinVal.F64(SafeFinite(ak.alpha)), ["time"] = BinVal.F64(SafeFinite(ak.time)) }));
                return BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["mode"] = BinVal.Str(g.mode.ToString()),
                    ["colorKeys"] = BinVal.Arr(cks),
                    ["alphaKeys"] = BinVal.Arr(aks),
                });
            }
            case SerializedPropertyType.Generic:
            case SerializedPropertyType.ManagedReference:
            {
                var map = new Dictionary<string, BinVal>(StringComparer.Ordinal);
                var child = prop.Copy();
                var end = prop.GetEndProperty();
                if (child.Next(true))
                {
                    int childDepth = prop.depth + 1;
                    while (!SerializedProperty.EqualContents(child, end))
                    {
                        if (child.depth == childDepth)
                            map[child.name ?? ""] = SerializePropertyBinVal(child.Copy(), depth + 1);
                        if (!child.Next(false)) break;
                    }
                }
                return BinVal.Obj(map);
            }
            default:
                return BinVal.Str(prop.propertyType.ToString());
        }
    }

    static BinVal SerializeObjectRefBinVal(Object? obj)
    {
        if (obj == null || obj.m_Destroyed) return BinVal.Null;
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
        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["id"] = BinVal.Str(MakeObjectHandle(obj)),
            ["instanceId"] = BinVal.I64(obj.GetInstanceID()),
            ["name"] = BinVal.Str(obj.name ?? ""),
            ["type"] = BinVal.Str(obj.GetType().FullName ?? obj.GetType().Name),
            ["assetPath"] = BinVal.Str(string.IsNullOrEmpty(assetPath) ? null : assetPath),
            ["guid"] = BinVal.Str(string.IsNullOrEmpty(guid) ? null : guid),
        });
    }
}
