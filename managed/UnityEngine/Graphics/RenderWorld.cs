using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;
using UnityEngine.Rendering;

namespace Unbound.Runtime
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePlane
    {
        internal float Nx, Ny, Nz, Distance;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static NativePlane From(in Plane p)
        {
            var n = p.normal;
            return new NativePlane { Nx = n.x, Ny = n.y, Nz = n.z, Distance = p.distance };
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeLodParams
    {
        internal Vector3 CamPos;
        internal float DistOrScaleSq;
        internal int MinLevel;
        internal int Orthographic;
        internal int HasCamera;
        internal int Pad;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static NativeLodParams From(bool hasCamera, in LODGroup.CameraLodParams p) =>
            new NativeLodParams
            {
                CamPos = p.CameraPosition,
                DistOrScaleSq = p.DistanceOrScaleSq,
                MinLevel = p.MinLevel,
                Orthographic = p.Orthographic ? 1 : 0,
                HasCamera = hasCamera ? 1 : 0,
                Pad = 0,
            };
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeCullCounts
    {
        internal uint VisibleCount;
        internal uint NewlyVisibleCount;
        internal uint GpuDrivenNewlyVisibleCount;
        internal uint ProbeAnchorCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeCullingGroupEvent
    {
        internal int Index;
        internal byte PrevState;
        internal byte ThisState;
        internal byte Pad0;
        internal byte Pad1;
    }

    [InlineArray(5)]
    internal struct NativePlane5 { NativePlane m_E0; }

    [InlineArray(6)]
    internal struct NativePlane6 { NativePlane m_E0; }

    [InlineArray(10)]
    internal struct NativePlane10 { NativePlane m_E0; }

    [InlineArray(18)]
    internal struct NativePlane18 { NativePlane m_E0; }

    [InlineArray(4)]
    internal struct NativeVec4_4 { Vector4 m_E0; }

    [InlineArray(4)]
    internal struct NativeVec3_4 { Vector3 m_E0; }

    [InlineArray(6)]
    internal struct NativeVec3_6 { Vector3 m_E0; }

    [InlineArray(4)]
    internal struct NativeFloat4 { float m_E0; }

    [InlineArray(6)]
    internal struct NativeFloat6 { float m_E0; }

    [InlineArray(8)]
    internal struct NativeFloat8 { float m_E0; }

    [InlineArray(32)]
    internal struct NativeFloat32 { float m_E0; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeSrpCullParams
    {
        internal uint CullingMask;
        internal uint PlaneCount;
        internal NativePlane10 Planes;
        internal NativeLodParams Lod;
        internal int FrameCount;
        internal int MarkVisible;
        internal int TransformMeasured;
        internal int BoundsMeasured;
        internal int ForceBruteForce;
        internal ulong SceneCullingMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeBuiltinCullParams
    {
        internal Matrix4x4 VpMatrix;
        internal uint CullingMask;
        internal Vector3 CamPos;
        internal Vector3 CamForward;
        internal NativeFloat32 LayerDistances;
        internal int HasLayerDistances;
        internal int LayerCullSpherical;
        internal int RenderingMeasured;
        internal NativeLodParams Lod;
        internal int FrameCount;
        internal int MarkVisible;
        internal int IncludeUntrusted;
        internal int TransformMeasured;
        internal int BoundsMeasured;
        internal int ForceBruteForce;
        internal ulong SceneCullingMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeShadowSplitCullParams
    {
        internal uint CameraCullingMask;
        internal uint FilterLayerMask;
        internal uint FilterRenderingLayerMask;
        internal short SortingLayerMin;
        internal short SortingLayerMax;
        internal int AllSortingLayers;
        internal int ExcludeMotionObject;

        internal NativeLodParams Lod;
        internal int RenderingMeasured;
        internal int SplitExcluded;

        internal uint PlaneCount;
        internal NativePlane10 Planes;

        internal int CheckCascade;
        internal int CascadeSplit;
        internal int CascadeExclusionMask;
        internal Vector3 CascadeRight;
        internal Vector3 CascadeUp;
        internal Vector3 CascadeAlong;
        internal NativePlane6 ShadowFrustum;
        internal NativeVec4_4 CascadeSpheres;
        internal NativeVec3_4 CascadeProjected;
        internal NativeFloat4 CascadeBlend;

        internal NativeFloat32 EffectiveLayerDistances;
        internal int HasLayerDistances;
        internal int LayerCullSpherical;
        internal Vector3 CamPos;
        internal Vector3 CamForward;

        internal int FrameCount;
        internal int MarkVisible;
        internal int TransformMeasured;
        internal int BoundsMeasured;
        internal int ForceBruteForce;

        internal uint HullPlaneCount;
        internal NativePlane18 HullPlanes;
        internal int IsPoint;
        internal int IsSpot;
        internal Vector3 LightPos;
        internal float RangeSq;
        internal int ExcludeLightmapped;
        internal ulong SceneCullingMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeShadowCasterBoundsParams
    {
        internal uint CameraCullingMask;
        internal uint LightCullingMask;
        internal NativeLodParams Lod;
        internal int IsPoint;
        internal Vector3 LightPos;
        internal float RangeSq;
        internal uint VolumePlaneCount;
        internal NativePlane5 VolumePlanes;
        internal uint HullPlaneCount;
        internal NativePlane18 HullPlanes;
        internal NativeFloat32 EffectiveLayerDistances;
        internal int CheckLayerDistance;
        internal int LayerCullSpherical;
        internal Vector3 CamPos;
        internal Vector3 CamForward;
        internal int TransformMeasured;
        internal int BoundsMeasured;
        internal int ExcludeLightmapped;
        internal ulong SceneCullingMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeBuiltinShadowCullParams
    {
        internal uint CameraCullingMask;
        internal uint LightCullingMask;
        internal NativeLodParams Lod;
        internal int IsDirectional;
        internal Vector3 LightPos;
        internal float RangeSq;
        internal uint PlaneCount;
        internal NativePlane6 SweptPlanes;
        internal NativeFloat32 EffectiveLayerDistances;
        internal int HasLayerDistances;
        internal int LayerCullSpherical;
        internal int RenderingMeasured;
        internal Vector3 CamPos;
        internal Vector3 CamForward;
        internal int FrameCount;
        internal int TransformMeasured;
        internal int BoundsMeasured;
        internal ulong SceneCullingMask;
    }

    [InlineArray(5)]
    internal struct NativeUInt5
    {
        uint m_Element0;
    }

    [InlineArray(7)]
    internal struct NativeUInt7
    {
        uint m_Element0;
    }

    [InlineArray(9)]
    internal struct NativeUInt9
    {
        uint m_Element0;
    }

    [InlineArray(7)]
    internal struct NativeVec4_7
    {
        Vector4 m_Element0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct NativeSortingGroupDesc
    {
        internal TransformHierarchyHeader* TransformHeader;
        internal int InstanceId;
        internal int SortingLayerId;
        internal int SortingLayerValue;
        internal int SortingOrder;
        internal int ParentGroupSlot;
        internal uint TransformSlot;
        internal Vector3 FallbackPos;
        internal byte SortAtRoot;
        internal byte Enabled;
        internal byte Pad0;
        internal byte Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeSortLevel
    {
        internal int Id;
        internal int SortingLayer;
        internal int SortingOrder;
        internal float Distance;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeDrawStringIds
    {
        internal uint RenderingLayer;
        internal uint LightData;
        internal uint LightIndices;
        internal uint Lightmap;
        internal uint LightmapInd;
        internal uint ShadowMask;
        internal uint LightmapST;
        internal uint LightmapHDR;
        internal NativeUInt7 SH;
        internal uint ProbesOcclusion;
        internal uint SpecCube0;
        internal uint SpecCube1;
        internal uint SpecHdr0;
        internal uint SpecHdr1;
        internal uint SpecMin0;
        internal uint SpecMin1;
        internal uint SpecMax0;
        internal uint SpecMax1;
        internal uint SpecPos0;
        internal uint SpecPos1;
        internal NativeUInt9 KwIds;
        internal uint WorldSpaceLightPos0;
        internal uint LightColor0;
        internal uint WorldToLight;
        internal uint LightTexture0;
        internal uint LightTextureB0;
        internal uint OcclusionMaskSelector;
        internal uint FourLightPosX0;
        internal uint FourLightPosY0;
        internal uint FourLightPosZ0;
        internal uint FourLightAtten0;
        internal uint UnityLightColor;
        internal NativeUInt5 KwAddLight;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeSlotLighting
    {
        internal ulong LightmapColor;
        internal ulong LightmapDir;
        internal ulong ShadowMask;
        internal ulong SpecCube0;
        internal ulong SpecCube1;
        internal uint Flags;
        internal int LightmapIndex;
        internal uint KeywordBits;
        internal uint WindProfileId;
        internal Vector4 LightmapST;
        internal Vector4 LightmapHDR;
        internal NativeVec4_7 SH;
        internal Vector4 ProbesOcclusion;
        internal Vector4 SpecHdr0;
        internal Vector4 SpecMin0;
        internal Vector4 SpecMax0;
        internal Vector4 SpecPos0;
        internal Vector4 SpecHdr1;
        internal Vector4 SpecMin1;
        internal Vector4 SpecMax1;
        internal Vector4 SpecPos1;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeWindProp
    {
        internal uint StrId;
        internal Vector4 Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeWindProfileRange
    {
        internal uint Offset;
        internal uint Len;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeBuiltinLight
    {
        internal ulong Tex0;
        internal ulong TexB0;
        internal NativePreparedLight Prepared;
        internal Matrix4x4 WorldToLight;
        internal Vector4 Color;
        internal Vector4 OcclusionSelector;
        internal Vector3 Forward;
        internal float Range;
        internal int RenderMode;
        internal byte KwKind;
        internal byte IsMain;
        internal byte Pad0;
        internal byte Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeDrawEntry
    {
        internal ulong MeshHandle;
        internal ulong MaterialHandle;
        internal ulong VariantKey;
        internal ulong HighKey;
        internal ulong StateMat;
        internal long Triangles;
        internal long Vertices;
        internal uint QueueKey;
        internal uint ShaderIdKey;
        internal uint SubmeshOrIndexStart;
        internal int Submesh;
        internal uint SbIndexStart;
        internal uint SbIndexCount;
        internal int StaticBatchRootId;
        internal uint RenderingLayerMask;
        internal int Queue;
        internal int PassCount;
        internal uint Flags;
        internal uint MaterialSlot;
        internal uint RendererSlot;
        internal int ExplicitPass;
        internal int ForwardAddPass;
        internal int SortingLayer;
        internal int SortingOrder;
        internal int RendererPriority;
        internal Matrix4x4 Model;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeSortKey
    {
        internal ulong HighKey;
        internal ulong QueueDist;
        internal ulong VariantKey;
        internal ulong StateMat;
        internal ulong Mesh;
        internal long Sequence;
        internal uint ShaderId;
        internal uint SubmeshOrIndexStart;
        internal int Index;
        internal int RendererPriority;
        internal float Distance;
        internal uint GroupLevelStart;
        internal int Queue;
        internal int SortingLayer;
        internal int SortingOrder;
        internal ushort GroupLevelCount;
        internal ushort SortFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeShadowEmitParams
    {
        internal long SequenceStart;
        internal uint Stamp;
        internal int RangeLow;
        internal int RangeHigh;
        internal uint SortingCriteria;
        internal uint PerObjectData;
        internal uint GlobalKeywordBits;
        internal uint DefaultRenderingLayerMask;
        internal uint RenderingLayerStrId;
        internal byte UseQueue;
        internal byte OptimizeState;
        internal byte AllowAutoInstancing;
        internal byte SrpBatcherSetPass;
        internal byte CanDirectEmit;
        internal byte PassMode;
        internal byte DirectSubmit;
        internal byte AllSortingLayers;
        internal short SortingLayerMin;
        internal short SortingLayerMax;
        internal byte IsShadows;
        internal byte Pad0;
        internal byte Pad1;
        internal byte Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeVisibleEmitParams
    {
        internal long SequenceStart;
        internal uint Stamp;
        internal uint LayerMask;
        internal uint RenderingLayerMask;
        internal int RangeLow;
        internal int RangeHigh;
        internal uint SortingCriteria;
        internal uint PerObjectData;
        internal uint GlobalKeywordBits;
        internal uint DefaultRenderingLayerMask;
        internal uint RenderingLayerStrId;
        internal Vector3 CamPos;
        internal Vector3 CamAxis;
        internal short SortingLayerMin;
        internal short SortingLayerMax;
        internal byte AllSortingLayers;
        internal byte ExcludeMotionObject;
        internal byte UseQueue;
        internal byte UseFrontToBack;
        internal byte OptimizeState;
        internal byte AllowAutoInstancing;
        internal byte SrpBatcherSetPass;
        internal byte CanDirectEmit;
        internal byte AxisMode;
        internal byte TransformMeasured;
        internal byte BoundsMeasured;
        internal byte PassMode;
        internal byte DirectSubmit;
        internal byte StripSlotBits;
        internal byte Pad0;
        internal byte Pad1;
        internal byte Pad2;
        internal byte Pad3;
        internal byte Pad4;
        internal byte Pad5;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeEmitSegment
    {
        internal uint ByteOffset;
        internal uint ByteLen;
        internal int FallbackIndex;
        internal uint DrawCommands;
        internal long Draws;
        internal long InternalSetPasses;
        internal long Triangles;
        internal long Vertices;
        internal ulong FirstMaterial;
        internal int FirstPassCount;
        internal int LastPassCount;
        internal ulong FirstSrpKey;
        internal ulong LastMaterial;
        internal ulong LastSrpKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct NativeShadowEmitResult
    {
        internal long NextSequence;
        internal byte* StreamBytesPtr;
        internal NativeEmitSegment* SegmentsPtr;
        internal ulong* UsedMaterialsPtr;
        internal ulong* UsedMeshesPtr;
        internal uint* UsedMatSlotsPtr;
        internal uint* VisPtr;
        internal uint* NewlyVisiblePtr;
        internal uint* UncachedPtr;
        internal uint* FallbackPtr;
        internal uint VisCount;
        internal uint NewlyVisibleCount;
        internal uint UncachedCount;
        internal uint FallbackCount;
        internal uint NativeKeyCount;
        internal uint EmittedDirect;
        internal uint SubmittedDirect;
        internal uint NeedsRlmStringId;
        internal uint StreamBytesLen;
        internal uint SegmentCount;
        internal uint UsedMaterialsCount;
        internal uint UsedMeshesCount;
        internal uint UsedMatSlotsCount;
        internal uint Pad0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeTerrainTreePartDesc
    {
        internal uint ProtoIndex;
        internal uint PartIndex;
        internal uint Flags;
        internal uint LodLevelsMask;
        internal uint LodCount;
        internal int LodForced;
        internal float LodSize;
        internal Vector3 LodLocalRef;
        internal Quaternion RootRot;
        internal Vector3 RootScale;
        internal Matrix4x4 PartToRoot;
        internal Vector3 MeshBoundsCenter;
        internal Vector3 MeshBoundsExtents;
        internal float BbWidth;
        internal float BbHeight;
        internal float BbBottom;
        internal NativeFloat8 LodThresholds;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeTerrainTreeInstance
    {
        internal Vector3 Position;
        internal float WidthScale;
        internal float HeightScale;
        internal float Rotation;
        internal int PrototypeIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeTerrainTreeCullParams
    {
        internal Vector3 CamPos;
        internal float TreeDistance;
        internal float MeshCutoffSq;
        internal int HasAtlas;
        internal NativeLodParams Lod;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeTerrainTreeVisibleDraw
    {
        internal uint TreeIndex;
        internal uint PartIndex;
        internal uint ProtoIndex;
        internal uint Flags;
        internal float AcrossDist;
        internal Matrix4x4 Model;
        internal Vector3 BoundsCenter;
        internal Vector3 BoundsExtents;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeTerrainLegacyBillboard
    {
        internal uint TreeIndex;
        internal uint PartIndex;
        internal float AcrossSq;
        internal Vector3 WorldPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeTerrainTreeCullCounts
    {
        internal uint DrawCount;
        internal uint BillboardCount;
        internal uint WrittenDraws;
        internal uint WrittenBillboards;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePreparedLight
    {
        internal int MappedIndex;
        internal int LightType;
        internal int CullingMask;
        internal uint InLightmap;
        internal Vector3 Position;
        internal float RangeSq;
        internal float FalloffFactor;
        internal float Brightness;
        internal float DirectionalImportance;
        internal float RenderModeBias;
        internal NativeVec3_6 PlaneN;
        internal NativeVec3_6 PlaneAbsN;
        internal NativeFloat6 PlaneD;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeLightObject
    {
        internal Vector3 BoundsCenter;
        internal Vector3 BoundsExtents;
        internal int LayerBit;
        internal uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeObjectIndexRange
    {
        internal uint Offset;
        internal uint Count;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePreparedProbe
    {
        internal int MappedIndex;
        internal Vector3 Min;
        internal Vector3 Max;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeProbeObject
    {
        internal Vector3 Min;
        internal Vector3 Max;
    }

    /// <summary>
    /// Native <c>RenderWorldApi</c> C function table (<c>crates/unbound-world/src/ffi.rs</c>).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct RenderWorldApi
    {
        internal const uint CurrentVersion = 9;

        internal uint Version;
        internal delegate* unmanaged[Cdecl]<ulong*> TransformEpochPtr;
        internal delegate* unmanaged[Cdecl]<uint, byte, byte, uint, short, int, uint, int, TransformHierarchyHeader*, uint, float*, float*, float*, float*, uint> RendererAdd;
        internal delegate* unmanaged[Cdecl]<uint, void> RendererRemove;
        internal delegate* unmanaged[Cdecl]<uint> RendererCompact;
        internal delegate* unmanaged[Cdecl]<uint, TransformHierarchyHeader*, uint, void> RendererSetTransform;
        internal delegate* unmanaged[Cdecl]<uint, void> RendererMarkBoundsDirty;
        internal delegate* unmanaged[Cdecl]<uint, float*, float*, void> RendererSetLocalBounds;
        internal delegate* unmanaged[Cdecl]<uint, float*, float*, void> RendererSetWorldBounds;
        internal delegate* unmanaged[Cdecl]<uint, uint, byte, byte, uint, short, int, uint, void> RendererSetMeta;
        internal delegate* unmanaged[Cdecl]<uint, int, int, void> RendererSetVisibility;
        internal delegate* unmanaged[Cdecl]<uint, int, int, float*, float*, int> RendererGetWorldBounds;
        internal delegate* unmanaged[Cdecl]<int, int, float*, float, float*, uint, TransformHierarchyHeader*, uint, uint> LodGroupCreate;
        internal delegate* unmanaged[Cdecl]<uint, void> LodGroupDestroy;
        internal delegate* unmanaged[Cdecl]<uint, int, int, float*, float, float*, uint, TransformHierarchyHeader*, uint, void> LodGroupUpdate;
        internal delegate* unmanaged[Cdecl]<NativeSrpCullParams*, uint*, uint, uint*, uint, uint*, uint, uint*, uint, NativeCullCounts*, void> CullCameraSrp;
        internal delegate* unmanaged[Cdecl]<NativeBuiltinCullParams*, uint*, uint, uint*, uint, NativeCullCounts*, void> CullCameraBuiltin;
        internal delegate* unmanaged[Cdecl]<NativeShadowSplitCullParams*, uint*, uint, uint*, uint, NativeCullCounts*, void> CullShadowSplit;
        internal delegate* unmanaged[Cdecl]<NativeShadowCasterBoundsParams*, float*, float*, int> ComputeShadowCasterBounds;
        internal delegate* unmanaged[Cdecl]<NativeBuiltinShadowCullParams*, uint*, uint, uint*, uint, NativeCullCounts*, void> CullBuiltinShadowCasters;
        internal delegate* unmanaged[Cdecl]<int, uint*, uint, uint> CollectInvisible;
        internal delegate* unmanaged[Cdecl]<BoundingSphere*, uint, byte*, byte*, NativePlane*, float*, uint, float*, int, NativeCullingGroupEvent*, uint, uint> EvaluateCullingGroup;
        internal delegate* unmanaged[Cdecl]<TransformHierarchyHeader**, uint*, uint, int, int, float*, float*, float*, float*, int*, void> GatherTransformDispatch;
        internal delegate* unmanaged[Cdecl]<float*, float*, float*, int, float*, float*, void> TransformBoundsToWorld;
        internal delegate* unmanaged[Cdecl]<void> ResetAll;
        internal delegate* unmanaged[Cdecl]<uint, uint, void> DrawTableReset;
        internal delegate* unmanaged[Cdecl]<uint, uint, ulong, void> DrawTableUpdateMaterialHandle;
        internal delegate* unmanaged[Cdecl]<uint, uint, uint, byte, TransformHierarchyHeader*, uint, int, NativeDrawEntry*, uint, NativeSlotLighting*, int, int, int, int, uint, float, long*, void> DrawTableSetSlot;
        internal delegate* unmanaged[Cdecl]<uint, NativeShadowSplitCullParams*, NativeShadowEmitParams*, NativeShadowEmitResult*, void> DrawTableCullAndEmitShadowSplit;
        internal delegate* unmanaged[Cdecl]<uint, uint*, uint, NativeVisibleEmitParams*, NativeShadowEmitResult*, void> DrawTableCollectAndEmitVisible;
        internal delegate* unmanaged[Cdecl]<uint, NativeShadowEmitParams*, NativeSortKey*, uint, NativeSortLevel*, uint, NativeShadowEmitResult*, void> DrawTableSortAndEmitMixed;
        internal delegate* unmanaged[Cdecl]<uint, float*, float*, NativeTerrainTreePartDesc*, uint, NativeTerrainTreeInstance*, uint, uint> TerrainTreesUpsert;
        internal delegate* unmanaged[Cdecl]<uint, void> TerrainTreesDestroy;
        internal delegate* unmanaged[Cdecl]<uint, NativeTerrainTreeCullParams*, NativeTerrainTreeVisibleDraw*, uint, NativeTerrainLegacyBillboard*, uint, NativeTerrainTreeCullCounts*, void> TerrainTreesCull;
        internal delegate* unmanaged[Cdecl]<NativePreparedLight*, uint, NativeLightObject*, uint, uint, int, NativeObjectIndexRange*, int*, byte*, uint, uint*, uint> AssignObjectLights;
        internal delegate* unmanaged[Cdecl]<NativePreparedProbe*, uint, NativeProbeObject*, uint, uint, NativeObjectIndexRange*, int*, uint, uint*, uint> AssignObjectProbes;
        internal delegate* unmanaged[Cdecl]<uint> DrawTableHasDirectSink;
        internal delegate* unmanaged[Cdecl]<uint, uint, uint> DrawTableSubmitSegment;
        internal delegate* unmanaged[Cdecl]<NativeDrawStringIds*, void> DrawTableSetStringIds;
        internal delegate* unmanaged[Cdecl]<int, int, int, int, int, NativePreparedLight*, uint, int*, uint, byte*, NativeObjectIndexRange*, uint, void> DrawTableSetPerObjectLights;
        internal delegate* unmanaged[Cdecl]<int, int, float*, NativeBuiltinLight*, uint, void> DrawTableSetBuiltinLights;
        internal delegate* unmanaged[Cdecl]<NativeSortKey*, uint, NativeSortLevel*, uint, uint, void> DrawTableSortKeys;
        internal delegate* unmanaged[Cdecl]<NativeSortingGroupDesc*, uint, int*, uint, void> SortingGroupsSync;
        internal delegate* unmanaged[Cdecl]<uint, int, int, int, void> RendererSetSorting;
        internal delegate* unmanaged[Cdecl]<uint, ulong, void> RendererSetSceneCullingMask;
        internal delegate* unmanaged[Cdecl]<NativeWindProfileRange*, uint, NativeWindProp*, uint, void> DrawTableSetWindProfiles;
    }

    /// <summary>
    /// Managed bridge to native <c>RenderWorld</c> SoA tables and SIMD/BVH culling in
    /// <c>crates/unbound-world</c>. Reuses pooled scratch spans so steady-state culling allocates
    /// 0 B/frame.
    /// </summary>
    internal static unsafe class RenderWorldNative
    {
        internal const uint FlagAlive = 1u << 0;
        internal const uint FlagForceOff = 1u << 1;
        internal const uint FlagGpuDriven = 1u << 2;
        internal const uint FlagTrustsBounds = 1u << 3;
        internal const uint FlagTrustsShadowBounds = 1u << 4;
        internal const uint FlagWorldBoundsOverride = 1u << 5;
        internal const uint FlagDynamicBounds = 1u << 6;
        internal const uint FlagNothingToDraw = 1u << 7;
        internal const uint FlagVisible = 1u << 8;
        internal const uint FlagHasProbeAnchor = 1u << 9;
        internal const uint FlagMotionObject = 1u << 10;
        internal const uint FlagBoundsDirty = 1u << 11;
        internal const uint FlagMeshLikeShadow = 1u << 12;
        internal const uint FlagActive = 1u << 13;
        internal const uint FlagLightmapped = 1u << 14;

        internal const uint BuiltinInViewBit = 1u << 31;
        internal const uint SlotMask = 0x7FFF_FFFFu;

        internal const int DispatchGlobalTrs = 0;
        internal const int DispatchLocalTrs = 1;
        internal const int DispatchParent = 2;

        internal const uint TreePartFlagLegacy = 1u << 0;
        internal const uint TreePartFlagBillboard = 1u << 1;
        internal const uint TreePartFlagHasLod = 1u << 2;

        static RenderWorldApi* s_Api;
        static ulong* s_TransformEpochPtr;
        static int s_ResetEpoch = 1;
        static int s_DynamicSyncEpoch = 1;
        static int s_SyncedDynamicEpoch = -1;
        static int s_SyncedDynamicFrame = int.MinValue;
        static ulong s_SyncedTransformEpoch;
        static uint s_SyncedPreparedMask;
        static uint s_SyncedAnyMask;
        static bool s_SyncedUseCullingBounds;
        static bool s_InSyncDynamicRenderers;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void InvalidateDynamicSync() => s_DynamicSyncEpoch++;
        internal static int ResetEpoch => s_ResetEpoch;
        internal static int DynamicSyncEpoch => s_DynamicSyncEpoch;
        internal static bool HasTransformEpoch => s_TransformEpochPtr != null;
        internal static ulong CurrentTransformEpoch => s_TransformEpochPtr != null ? *s_TransformEpochPtr : 0UL;

        // Reusable scratch buffers for zero-allocation steady-state culling.
        static uint[] s_VisibleScratch = new uint[1024];
        static uint[] s_NewlyVisibleScratch = new uint[256];
        static uint[] s_GpuDrivenNewScratch = new uint[64];
        static uint[] s_ProbeAnchorScratch = new uint[64];
        static uint[] s_InvisibleScratch = new uint[256];
        static NativeCullingGroupEvent[] s_CullingGroupEventScratch = new NativeCullingGroupEvent[256];
        static nint[] s_DispatchHeaders = new nint[256];
        static uint[] s_DispatchSlots = new uint[256];
        static NativeTerrainTreeVisibleDraw[] s_TerrainTreeDrawsScratch = new NativeTerrainTreeVisibleDraw[256];
        static NativeTerrainLegacyBillboard[] s_TerrainTreeBillboardsScratch = new NativeTerrainLegacyBillboard[128];
        static NativeObjectIndexRange[] s_LightIndexRangesScratch = new NativeObjectIndexRange[256];
        static int[] s_LightIndicesScratch = new int[1024];
        static byte[] s_LightInLightmapScratch = new byte[1024];
        static int[] s_ProbeIndicesScratch = new int[512];

        // Dynamic-bounds renderers (SkinnedMeshRenderer, ParticleSystemRenderer, TrailRenderer,
        // LineRenderer, BillboardRenderer, VFXRenderer, TilemapRenderer, SpriteShapeRenderer,
        // TerrainRenderer, StaticBatched, TextMesh) synced selectively before culling.
        static readonly List<Renderer> s_DynamicRenderers = new List<Renderer>();
        static readonly List<Renderer> s_MeshBoundRenderers = new List<Renderer>();
        static readonly List<Renderer> s_GpuDrivenRenderers = new List<Renderer>();
        static readonly Stack<List<Renderer>> s_RendererListPool = new Stack<List<Renderer>>();
        static readonly Stack<List<(Renderer Renderer, bool Seen)>> s_ShadowVisListPool = new Stack<List<(Renderer, bool)>>();
        static int s_LastMeshBoundsRevision = -1;

        internal static List<Renderer> RentRendererList()
        {
            if (s_RendererListPool.Count > 0)
            {
                var list = s_RendererListPool.Pop();
                list.Clear();
                return list;
            }
            return new List<Renderer>();
        }

        internal static void ReturnRendererList(List<Renderer> list)
        {
            if (list == null) return;
            list.Clear();
            s_RendererListPool.Push(list);
        }

        internal static List<(Renderer Renderer, bool Seen)> RentShadowVisList()
        {
            if (s_ShadowVisListPool.Count > 0)
            {
                var list = s_ShadowVisListPool.Pop();
                list.Clear();
                return list;
            }
            return new List<(Renderer, bool)>();
        }

        internal static void ReturnShadowVisList(List<(Renderer Renderer, bool Seen)> list)
        {
            if (list == null) return;
            list.Clear();
            s_ShadowVisListPool.Push(list);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool IsNativeHierarchyHeader(TransformHierarchyHeader* h) =>
            h != null && (h->Flags & TransformHierarchyHeader.HierarchyFlagManagedFallback) == 0;

        internal const byte DrawSlotUncached = 0;
        internal const byte DrawSlotSkip = 1;
        internal const byte DrawSlotNative = 2;
        internal const byte DrawSlotFallback = 3;

        internal const uint DrawEntryFlagHasModel = 1u << 0;
        internal const uint DrawEntryFlagIsStaticBatched = 1u << 1;
        internal const uint DrawEntryFlagRootlessStatic = 1u << 2;
        internal const uint DrawEntryFlagAutoInstancing = 1u << 3;
        internal const uint DrawEntryFlagReceivesShadows = 1u << 4;
        internal const uint DrawEntryFlagIsLit = 1u << 5;
        internal const uint DrawEntryFlagHasGrabPass = 1u << 6;
        internal const ushort SortKeyFlagGrabPass = 1;

        internal const uint SortModeBuiltinCamera = 1u << 16;
        internal const uint SortModeBuiltinNoDistanceSort = 1u << 17;
        internal const uint SortFlagSkipSort = 1u << 30;

        internal const byte PassModeSrpTagged = 0;
        internal const byte PassModeBuiltinForward = 1;
        internal const byte PassModeExplicit = 2;

        internal const uint SlotLightHasLightmap = 1u << 0;
        internal const uint SlotLightBakedStaticSt = 1u << 1;
        internal const uint SlotLightDirectional = 1u << 2;
        internal const uint SlotLightHasShadowmask = 1u << 3;
        internal const uint SlotLightZeroSh = 1u << 4;
        internal const uint SlotLightHasSh = 1u << 5;
        internal const uint SlotLightHasOcclusion = 1u << 6;
        internal const uint SlotLightHasReflection = 1u << 7;
        internal const uint SlotLightUsesProbeBlending = 1u << 8;

        internal static bool HasNative => s_Api != null;
        internal static bool HasDrawTable => s_Api != null && s_Api->DrawTableCullAndEmitShadowSplit != null;
        internal static bool HasDirectSink => s_Api != null && s_Api->DrawTableHasDirectSink != null && s_Api->DrawTableHasDirectSink() != 0;
        internal static bool HasNativeSort => s_Api != null && s_Api->DrawTableSortKeys != null;

        internal static void Install(void* table)
        {
            if (table == null) return;
            var api = (RenderWorldApi*)table;
            if (api->Version != RenderWorldApi.CurrentVersion)
                throw new InvalidOperationException($"native render world version {api->Version}, managed expects {RenderWorldApi.CurrentVersion}");
            s_Api = api;
            s_TransformEpochPtr = api->TransformEpochPtr != null ? api->TransformEpochPtr() : null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void BumpTransformEpoch()
        {
            var ptr = s_TransformEpochPtr;
            if (ptr != null)
                Interlocked.Increment(ref *(long*)ptr);
        }

        internal static void ResetAll()
        {
            s_ResetEpoch++;
            s_DynamicRenderers.Clear();
            s_MeshBoundRenderers.Clear();
            s_GpuDrivenRenderers.Clear();
            s_LastMeshBoundsRevision = -1;
            s_DynamicSyncEpoch++;
            s_SyncedDynamicEpoch = -1;
            s_SyncedPreparedMask = 0;
            s_SyncedAnyMask = 0;
            RenderRegistry.Renderers.MarkNativeDesynced();
            for (int i = 0; i < LODGroup.s_Live.Count; i++)
                LODGroup.s_Live[i].m_NativeLodSlot = -1;
            var api = s_Api;
            if (api != null && api->ResetAll != null)
                api->ResetAll();
            FrameBuilder.ClearShadowSlotCache();
        }

        internal static uint RegisterTombstone()
        {
            var api = s_Api;
            if (api == null || api->RendererAdd == null || api->RendererRemove == null) return 0;
            Vector3 z = default;
            uint slot = api->RendererAdd(0, 0, 0, 0, 0, -1, 0, -1, null, 0, &z.x, &z.x, &z.x, &z.x);
            api->RendererRemove(slot);
            return slot;
        }

        /// <summary>True for a static-batched renderer with no movable batch root: its world
        /// bounds are baked once in world space and stay fixed unless overridden.</summary>
        internal static bool UsesStaticBakedWorldBounds(Renderer renderer) =>
            renderer.m_StaticBatched && renderer.m_StaticBatchRoot == null;

        internal static uint ComputeFlags(Renderer renderer, bool dynamicBounds, bool trustsBounds, bool trustsShadowBounds, bool meshLikeShadow)
        {
            uint flags = FlagAlive | FlagActive;
            if (renderer.forceRenderingOff) flags |= FlagForceOff;
            if (renderer.m_GpuDriven) flags |= FlagGpuDriven;
            if (trustsBounds) flags |= FlagTrustsBounds;
            if (trustsShadowBounds) flags |= FlagTrustsShadowBounds;
            if (renderer.HasWorldBoundsOverride || UsesStaticBakedWorldBounds(renderer)) flags |= FlagWorldBoundsOverride;
            if (dynamicBounds) flags |= FlagDynamicBounds;
            if (renderer.NothingToDraw) flags |= FlagNothingToDraw;
            if (renderer.isVisible) flags |= FlagVisible;
            if (renderer.m_ProbeAnchor != null) flags |= FlagHasProbeAnchor;
            if (renderer.motionVectorGenerationMode == MotionVectorGenerationMode.Object) flags |= FlagMotionObject;
            if (meshLikeShadow) flags |= FlagMeshLikeShadow;
            if (BakedLighting.IsLightmapIndex(renderer.lightmapIndex)) flags |= FlagLightmapped;
            return flags;
        }

        internal static bool IsDynamicBoundsRenderer(Renderer renderer)
        {
            if (renderer.m_StaticBatched) return renderer.m_StaticBatchRoot != null;
            var go = renderer.m_GameObject;
            var t = go?.m_Transform;
            if (t != null && t.m_Header != null
                && (t.m_Header->Flags & (TransformHierarchyHeader.HierarchyFlagHasRect | TransformHierarchyHeader.HierarchyFlagManagedFallback)) != 0)
                return true;
            if (renderer.GetType() == typeof(MeshRenderer))
                return TextMesh.Of(go) != null;
            if (renderer is SpriteRenderer) return false;
            return true;
        }

        internal static bool IsMeshLikeShadow(Renderer renderer) =>
            FrameBuilder.IsMeshLike(renderer) || renderer is LineRenderer || renderer is TrailRenderer;

        internal static int RegisterRenderer(Renderer renderer, int slot)
        {
            var api = s_Api;
            if (api == null || api->RendererAdd == null) return -1;

            bool dynamicBounds = IsDynamicBoundsRenderer(renderer);
            bool trusts = FrameBuilder.Culler.TrustsBoundsFast(renderer);
            bool trustsShadow = trusts || renderer is LineRenderer || renderer is TrailRenderer;
            bool meshLike = IsMeshLikeShadow(renderer);
            uint flags = ComputeFlags(renderer, dynamicBounds, trusts, trustsShadow, meshLike);
            var go = renderer.m_GameObject;
            byte layer = (byte)(go != null ? (go.m_Layer & 31) : 0);
            byte shadow = (byte)((int)renderer.shadowCastingMode & 3);
            short sortingVal = (short)SortingLayer.GetLayerValueFromID(FrameBuilder.FilteredLayerId(renderer));

            int lodSlot = -1;
            uint lodMask = 0;
            if (renderer.m_LODGroup is { } lod && lod)
            {
                lodSlot = lod.EnsureNativeSlot();
                lodMask = lod.LevelMask32(renderer);
            }

            TransformHierarchyHeader* header = null;
            uint tslot = 0;
            var t = go?.m_Transform;
            if (t != null && IsNativeHierarchyHeader(t.m_Header) && t.m_Slot >= 0)
            {
                header = t.m_Header;
                tslot = (uint)t.m_Slot;
            }

            bool staticBaked = UsesStaticBakedWorldBounds(renderer);
            Bounds local = default;
            Bounds world = default;
            if (renderer.HasWorldBoundsOverride)
                world = renderer.WorldBoundsOverrideValue;
            else if (staticBaked)
                world = renderer.BoundsFast;
            else if (!dynamicBounds)
                local = renderer.localBounds;

            Vector3 lc = local.center, le = local.extents;
            Vector3 wc = world.center, we = world.extents;
            uint nativeSlot = api->RendererAdd(
                flags,
                layer,
                shadow,
                renderer.renderingLayerMask,
                sortingVal,
                lodSlot,
                lodMask,
                renderer.m_RenderedFrame,
                header,
                tslot,
                &lc.x,
                &le.x,
                &wc.x,
                &we.x);
            if (api->RendererSetSceneCullingMask != null && go != null)
                api->RendererSetSceneCullingMask(nativeSlot, go.EffectiveSceneCullingMask);
            renderer.m_NativeRenderSlot = (int)nativeSlot;
            renderer.m_NativeDynamicBounds = dynamicBounds;
            renderer.m_LastNativeNothingToDraw = renderer.NothingToDraw;
            renderer.m_LastNativeTrustsBounds = trusts;
            bool hasWorld = dynamicBounds || renderer.HasWorldBoundsOverride || staticBaked;
            renderer.m_HasNativeWorldBounds = hasWorld;
            if (hasWorld)
            {
                renderer.m_LastNativeWorldCenter = wc;
                renderer.m_LastNativeWorldExtents = we;
            }
            if (dynamicBounds)
            {
                renderer.m_DynamicListIndex = s_DynamicRenderers.Count;
                s_DynamicRenderers.Add(renderer);
                s_DynamicSyncEpoch++;
            }
            else if (!staticBaked && renderer is MeshRenderer mr)
            {
                var mesh = mr.CachedFilterMesh();
                mr.m_NativeMeshRef = mesh;
                mr.m_NativeMeshBoundsVersion = mesh != null ? mesh.m_BoundsVersion : -1;
                renderer.m_MeshListIndex = s_MeshBoundRenderers.Count;
                s_MeshBoundRenderers.Add(renderer);
            }
            if (renderer.m_GpuDriven && renderer.m_GpuDrivenListIndex < 0)
            {
                renderer.m_GpuDrivenListIndex = s_GpuDrivenRenderers.Count;
                s_GpuDrivenRenderers.Add(renderer);
            }
            return (int)nativeSlot;
        }

        internal static void UnregisterRenderer(Renderer renderer)
        {
            renderer.m_HasNativeWorldBounds = false;
            int dynIdx = renderer.m_DynamicListIndex;
            if (dynIdx >= 0)
            {
                int last = s_DynamicRenderers.Count - 1;
                if (dynIdx < last)
                {
                    var moved = s_DynamicRenderers[last];
                    s_DynamicRenderers[dynIdx] = moved;
                    moved.m_DynamicListIndex = dynIdx;
                }
                s_DynamicRenderers.RemoveAt(last);
                renderer.m_DynamicListIndex = -1;
                s_DynamicSyncEpoch++;
            }
            int meshIdx = renderer.m_MeshListIndex;
            if (meshIdx >= 0)
            {
                int last = s_MeshBoundRenderers.Count - 1;
                if (meshIdx < last)
                {
                    var moved = s_MeshBoundRenderers[last];
                    s_MeshBoundRenderers[meshIdx] = moved;
                    moved.m_MeshListIndex = meshIdx;
                }
                s_MeshBoundRenderers.RemoveAt(last);
                renderer.m_MeshListIndex = -1;
            }
            int gpuIdx = renderer.m_GpuDrivenListIndex;
            if (gpuIdx >= 0)
            {
                int last = s_GpuDrivenRenderers.Count - 1;
                if (gpuIdx < last)
                {
                    var moved = s_GpuDrivenRenderers[last];
                    s_GpuDrivenRenderers[gpuIdx] = moved;
                    moved.m_GpuDrivenListIndex = gpuIdx;
                }
                s_GpuDrivenRenderers.RemoveAt(last);
                renderer.m_GpuDrivenListIndex = -1;
            }
            int slot = renderer.m_NativeRenderSlot;
            renderer.m_NativeRenderSlot = -1;
            var api = s_Api;
            if (api != null && api->RendererRemove != null && slot >= 0)
                api->RendererRemove((uint)slot);
        }

        /// <summary>Keeps managed <see cref="Renderer.m_RenderedFrame"/> aligned with native
        /// <c>rendered_frames</c> for active GPU-driven renderers so a native table rebuild never
        /// copies a stale frame count back into Rust.</summary>
        internal static void StampGpuDrivenRenderedFrame(int frameCount)
        {
            for (int i = 0; i < s_GpuDrivenRenderers.Count; i++)
            {
                var r = s_GpuDrivenRenderers[i];
                if (r == null || r.m_Destroyed || !r.m_Enabled || r.forceRenderingOff) continue;
                var go = r.m_GameObject;
                if (go == null || !go.ActiveInHierarchyNoThrow) continue;
                r.m_RenderedFrame = frameCount;
            }
        }

        internal static void CompactRenderers(List<Renderer> compacted)
        {
            var api = s_Api;
            if (api == null || api->RendererCompact == null) return;
            api->RendererCompact();
            for (int i = 0; i < compacted.Count; i++)
                compacted[i].m_NativeRenderSlot = i;
        }

        internal static void UpdateRendererTransform(Renderer renderer)
        {
            int slot = renderer.m_NativeRenderSlot;
            var api = s_Api;
            if (slot < 0 || api == null || api->RendererSetTransform == null) return;
            var t = renderer.m_GameObject?.m_Transform;
            TransformHierarchyHeader* header = null;
            uint tslot = 0;
            if (t != null && IsNativeHierarchyHeader(t.m_Header) && t.m_Slot >= 0)
            {
                header = t.m_Header;
                tslot = (uint)t.m_Slot;
            }
            api->RendererSetTransform((uint)slot, header, tslot);
            if (IsDynamicBoundsRenderer(renderer) != renderer.m_NativeDynamicBounds)
                UpdateRendererMeta(renderer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void MarkRendererBoundsDirty(int slot)
        {
            var api = s_Api;
            if (slot >= 0 && api != null && api->RendererMarkBoundsDirty != null)
                api->RendererMarkBoundsDirty((uint)slot);
        }

        internal static void UpdateRendererLocalBounds(Renderer renderer, in Bounds local)
        {
            int slot = renderer.m_NativeRenderSlot;
            var api = s_Api;
            if (slot < 0 || api == null || api->RendererSetLocalBounds == null) return;
            Vector3 c = local.center, e = local.extents;
            api->RendererSetLocalBounds((uint)slot, &c.x, &e.x);
        }

        internal static void UpdateRendererWorldBounds(Renderer renderer, in Bounds world)
        {
            int slot = renderer.m_NativeRenderSlot;
            var api = s_Api;
            if (slot < 0 || api == null || api->RendererSetWorldBounds == null) return;
            Vector3 c = world.center, e = world.extents;
            if (renderer.m_HasNativeWorldBounds
                && FloatBits.Same(renderer.m_LastNativeWorldCenter, c)
                && FloatBits.Same(renderer.m_LastNativeWorldExtents, e))
                return;
            renderer.m_LastNativeWorldCenter = c;
            renderer.m_LastNativeWorldExtents = e;
            renderer.m_HasNativeWorldBounds = true;
            api->RendererSetWorldBounds((uint)slot, &c.x, &e.x);
        }

        internal static void UpdateRendererMeta(Renderer renderer)
        {
            int slot = renderer.m_NativeRenderSlot;
            var api = s_Api;
            if (slot < 0 || api == null || api->RendererSetMeta == null) return;

            bool dynamicBounds = IsDynamicBoundsRenderer(renderer);
            bool staticBaked = UsesStaticBakedWorldBounds(renderer);
            bool transitionedToStatic = false;
            if (!dynamicBounds && !renderer.HasWorldBoundsOverride && !staticBaked)
                renderer.m_HasNativeWorldBounds = false;
            if (staticBaked && renderer.m_MeshListIndex >= 0)
            {
                int last = s_MeshBoundRenderers.Count - 1;
                if (renderer.m_MeshListIndex < last)
                {
                    var moved = s_MeshBoundRenderers[last];
                    s_MeshBoundRenderers[renderer.m_MeshListIndex] = moved;
                    moved.m_MeshListIndex = renderer.m_MeshListIndex;
                }
                s_MeshBoundRenderers.RemoveAt(last);
                renderer.m_MeshListIndex = -1;
            }
            if (!s_InSyncDynamicRenderers && (dynamicBounds || renderer.m_NativeDynamicBounds))
                s_DynamicSyncEpoch++;
            if (dynamicBounds != renderer.m_NativeDynamicBounds)
            {
                renderer.m_NativeDynamicBounds = dynamicBounds;
                renderer.m_HasNativeWorldBounds = false;
                if (dynamicBounds)
                {
                    if (renderer.m_MeshListIndex >= 0)
                    {
                        int last = s_MeshBoundRenderers.Count - 1;
                        if (renderer.m_MeshListIndex < last)
                        {
                            var moved = s_MeshBoundRenderers[last];
                            s_MeshBoundRenderers[renderer.m_MeshListIndex] = moved;
                            moved.m_MeshListIndex = renderer.m_MeshListIndex;
                        }
                        s_MeshBoundRenderers.RemoveAt(last);
                        renderer.m_MeshListIndex = -1;
                    }
                    if (renderer.m_DynamicListIndex < 0)
                    {
                        renderer.m_DynamicListIndex = s_DynamicRenderers.Count;
                        s_DynamicRenderers.Add(renderer);
                    }
                }
                else
                {
                    transitionedToStatic = true;
                    if (renderer.m_DynamicListIndex >= 0)
                    {
                        int last = s_DynamicRenderers.Count - 1;
                        if (renderer.m_DynamicListIndex < last)
                        {
                            var moved = s_DynamicRenderers[last];
                            s_DynamicRenderers[renderer.m_DynamicListIndex] = moved;
                            moved.m_DynamicListIndex = renderer.m_DynamicListIndex;
                        }
                        s_DynamicRenderers.RemoveAt(last);
                        renderer.m_DynamicListIndex = -1;
                    }
                    if (!staticBaked && renderer is MeshRenderer mr)
                    {
                        var mesh = mr.CachedFilterMesh();
                        mr.m_NativeMeshRef = mesh;
                        mr.m_NativeMeshBoundsVersion = mesh != null ? mesh.m_BoundsVersion : -1;
                        if (renderer.m_MeshListIndex < 0)
                        {
                            renderer.m_MeshListIndex = s_MeshBoundRenderers.Count;
                            s_MeshBoundRenderers.Add(renderer);
                        }
                    }
                }
            }
            if (renderer.m_GpuDriven)
            {
                if (renderer.m_GpuDrivenListIndex < 0)
                {
                    renderer.m_GpuDrivenListIndex = s_GpuDrivenRenderers.Count;
                    s_GpuDrivenRenderers.Add(renderer);
                }
            }
            else if (renderer.m_GpuDrivenListIndex >= 0)
            {
                int gpuIdx = renderer.m_GpuDrivenListIndex;
                int last = s_GpuDrivenRenderers.Count - 1;
                if (gpuIdx < last)
                {
                    var moved = s_GpuDrivenRenderers[last];
                    s_GpuDrivenRenderers[gpuIdx] = moved;
                    moved.m_GpuDrivenListIndex = gpuIdx;
                }
                s_GpuDrivenRenderers.RemoveAt(last);
                renderer.m_GpuDrivenListIndex = -1;
            }

            bool trusts = FrameBuilder.Culler.TrustsBoundsFast(renderer);
            bool trustsShadow = trusts || renderer is LineRenderer || renderer is TrailRenderer;
            bool meshLike = IsMeshLikeShadow(renderer);
            uint flags = ComputeFlags(renderer, dynamicBounds, trusts, trustsShadow, meshLike);
            var go = renderer.m_GameObject;
            byte layer = (byte)(go != null ? (go.m_Layer & 31) : 0);
            byte shadow = (byte)((int)renderer.shadowCastingMode & 3);
            short sortingVal = (short)SortingLayer.GetLayerValueFromID(FrameBuilder.FilteredLayerId(renderer));

            int lodSlot = -1;
            uint lodMask = 0;
            if (renderer.m_LODGroup is { } lod && lod)
            {
                lodSlot = lod.EnsureNativeSlot();
                lodMask = lod.LevelMask32(renderer);
            }

            api->RendererSetMeta((uint)slot, flags, layer, shadow, renderer.renderingLayerMask, sortingVal, lodSlot, lodMask);
            if (api->RendererSetSceneCullingMask != null && go != null)
                api->RendererSetSceneCullingMask((uint)slot, go.EffectiveSceneCullingMask);
            if (staticBaked)
            {
                var wb = renderer.BoundsFast;
                UpdateRendererWorldBounds(renderer, in wb);
            }
            else if (transitionedToStatic && !renderer.HasWorldBoundsOverride)
            {
                var lb = renderer.localBounds;
                UpdateRendererLocalBounds(renderer, in lb);
            }
        }

        internal static void RefreshGameObjectSceneCullingMask(GameObject go)
        {
            if (go == null || go.m_Destroyed) return;
            var api = s_Api;
            if (api == null || api->RendererSetSceneCullingMask == null) return;
            var comps = go.m_Components;
            ulong mask = 0UL;
            bool computed = false;
            for (int i = 0; i < comps.Count; i++)
            {
                if (comps[i] is Renderer r && !r.m_Destroyed && r.m_NativeRenderSlot >= 0)
                {
                    if (!computed)
                    {
                        mask = go.EffectiveSceneCullingMask;
                        computed = true;
                    }
                    api->RendererSetSceneCullingMask((uint)r.m_NativeRenderSlot, mask);
                }
            }
        }

        internal static void RefreshSubtreeSceneCullingMask(GameObject root)
        {
            if (root == null || root.m_Destroyed) return;
            RefreshSubtreeSceneCullingMaskCore(root.m_Transform);
        }

        internal static void RefreshAllSceneCullingMasks()
        {
            var api = s_Api;
            if (api == null || api->RendererSetSceneCullingMask == null) return;
            foreach (var r in RenderRegistry.Renderers)
            {
                if (r == null || r.m_Destroyed || r.m_NativeRenderSlot < 0) continue;
                var go = r.m_GameObject;
                if (go == null || go.m_Destroyed) continue;
                api->RendererSetSceneCullingMask((uint)r.m_NativeRenderSlot, go.EffectiveSceneCullingMask);
            }
        }

        static void RefreshSubtreeSceneCullingMaskCore(Transform t)
        {
            if (t == null) return;
            var go = t.m_GameObject;
            if (go != null && !go.m_Destroyed)
                RefreshGameObjectSceneCullingMask(go);
            var children = t.m_Children;
            for (int i = 0; i < children.Count; i++)
                RefreshSubtreeSceneCullingMaskCore(children[i]);
        }

        internal static void UpdateRendererVisibility(Renderer renderer)
        {
            int slot = renderer.m_NativeRenderSlot;
            var api = s_Api;
            if (slot < 0 || api == null || api->RendererSetVisibility == null) return;
            api->RendererSetVisibility((uint)slot, renderer.isVisible ? 1 : 0, renderer.m_RenderedFrame);
        }

        internal static bool TryGetRendererWorldBounds(Renderer renderer, out Bounds world)
        {
            world = default;
            var api = s_Api;
            if (api == null || api->RendererGetWorldBounds == null) return false;
            int slot = renderer.m_NativeRenderSlot;
            if (slot < 0 && !renderer.m_Destroyed)
            {
                RenderRegistry.Renderers.EnsureNativeSynced();
                slot = renderer.m_NativeRenderSlot;
            }
            if (slot < 0) return false;
            Transform.SyncJobs();
            Vector3 c = default, e = default;
            if (api->RendererGetWorldBounds(
                    (uint)slot,
                    Compat.TransformLocalPoseMatrixMeasured ? 1 : 0,
                    Compat.BoundsTransformMeasured ? 1 : 0,
                    &c.x,
                    &e.x) == 0)
                return false;
            world = new Bounds { center = c, extents = e };
            return true;
        }

        internal static uint CreateLodGroup(LODGroup group)
        {
            var api = s_Api;
            if (api == null || api->LodGroupCreate == null) return uint.MaxValue;
            TransformHierarchyHeader* header = null;
            uint tslot = 0;
            var t = group.m_GameObject?.m_Transform;
            if (t != null && IsNativeHierarchyHeader(t.m_Header) && t.m_Slot >= 0)
            {
                header = t.m_Header;
                tslot = (uint)t.m_Slot;
            }
            bool active = group.enabled && group.m_GameObject != null && group.m_GameObject.ActiveInHierarchyNoThrow;
            Vector3 refPt = group.localReferencePoint;
            var lods = group.m_LODs;
            int n = lods?.Length ?? 0;
            Span<float> heights = n <= 16 ? stackalloc float[n] : new float[n];
            for (int i = 0; i < n; i++) heights[i] = lods[i].screenRelativeTransitionHeight;
            fixed (float* hPtr = heights)
            {
                return api->LodGroupCreate(active ? 1 : 0, group.m_Forced, &refPt.x, group.size, hPtr, (uint)n, header, tslot);
            }
        }

        internal static void DestroyLodGroup(int slot)
        {
            var api = s_Api;
            if (slot < 0 || api == null || api->LodGroupDestroy == null) return;
            api->LodGroupDestroy((uint)slot);
        }

        internal static void UpdateLodGroup(LODGroup group)
        {
            int slot = group.m_NativeLodSlot;
            var api = s_Api;
            if (slot < 0 || api == null || api->LodGroupUpdate == null) return;
            TransformHierarchyHeader* header = null;
            uint tslot = 0;
            var t = group.m_GameObject?.m_Transform;
            if (t != null && IsNativeHierarchyHeader(t.m_Header) && t.m_Slot >= 0)
            {
                header = t.m_Header;
                tslot = (uint)t.m_Slot;
            }
            bool active = group.enabled && group.m_GameObject != null && group.m_GameObject.ActiveInHierarchyNoThrow;
            Vector3 refPt = group.localReferencePoint;
            var lods = group.m_LODs;
            int n = lods?.Length ?? 0;
            Span<float> heights = n <= 16 ? stackalloc float[n] : new float[n];
            for (int i = 0; i < n; i++) heights[i] = lods[i].screenRelativeTransitionHeight;
            fixed (float* hPtr = heights)
            {
                api->LodGroupUpdate((uint)slot, active ? 1 : 0, group.m_Forced, &refPt.x, group.size, hPtr, (uint)n, header, tslot);
            }
        }

        /// <summary>Refreshes only mesh-backed renderers whose <see cref="Mesh.m_BoundsVersion"/>
        /// changed since last sync (O(1) no-op on steady-state frames).</summary>
        internal static void SyncDirtyMeshBoundsIfNeeded()
        {
            int rev = Mesh.s_BoundsRevision;
            if (rev == s_LastMeshBoundsRevision) return;
            s_LastMeshBoundsRevision = rev;
            s_DynamicSyncEpoch++;
            for (int i = 0; i < s_MeshBoundRenderers.Count; i++)
            {
                if (s_MeshBoundRenderers[i] is not MeshRenderer mr || mr.m_Destroyed || mr.HasWorldBoundsOverride || mr.LocalBoundsOverride.HasValue) continue;
                var mesh = mr.CachedFilterMesh();
                int ver = mesh != null ? mesh.m_BoundsVersion : -1;
                if (ReferenceEquals(mesh, mr.m_NativeMeshRef) && ver == mr.m_NativeMeshBoundsVersion) continue;
                mr.m_NativeMeshRef = mesh;
                mr.m_NativeMeshBoundsVersion = ver;
                var local = mesh != null ? mesh.bounds : default;
                UpdateRendererLocalBounds(mr, in local);
            }
        }

        /// <summary>Syncs the small list of dynamic-bounds renderers (skinned, particle, line,
        /// trail, billboard, VFX, static-batched, etc.) that match <paramref name="cullingMask"/>.</summary>
        internal static void SyncDynamicRenderers(uint cullingMask, bool useCullingBounds, bool prepare)
        {
            var api = s_Api;
            if (api == null) return;
            if (!RenderRegistry.Renderers.EnsureNativeSynced()) return;
            SyncDirtyMeshBoundsIfNeeded();
            if (s_DynamicRenderers.Count == 0 || cullingMask == 0) return;

            int frame = Time.frameCount;
            int epochBefore = s_DynamicSyncEpoch;
            ulong tEpoch = s_TransformEpochPtr != null ? *s_TransformEpochPtr : 0UL;
            bool sameSnapshot = s_TransformEpochPtr != null
                && s_SyncedDynamicEpoch == epochBefore
                && s_SyncedDynamicFrame == frame
                && s_SyncedTransformEpoch == tEpoch
                && s_SyncedUseCullingBounds == useCullingBounds;
            uint alreadySynced = sameSnapshot
                ? (prepare ? s_SyncedPreparedMask : s_SyncedAnyMask)
                : 0u;
            uint maskToSync = cullingMask & ~alreadySynced;
            if (sameSnapshot && maskToSync == 0) return;

            s_InSyncDynamicRenderers = true;
            try
            {
                for (int i = 0; i < s_DynamicRenderers.Count; i++)
                {
                    var r = s_DynamicRenderers[i];
                    if (r == null || r.m_Destroyed || r.m_NativeRenderSlot < 0) continue;
                    var go = r.m_GameObject;
                    if (go == null || !go.ActiveInHierarchyNoThrow || !r.m_Enabled || r.forceRenderingOff) continue;
                    if ((maskToSync & (1u << go.m_Layer)) == 0) continue;
                    bool nothingToDraw = r.NothingToDraw;
                    if (prepare && !nothingToDraw) r.PrepareCullingBounds();
                    var b = useCullingBounds ? r.CullingBounds : r.BoundsFast;
                    UpdateRendererWorldBounds(r, in b);
                    bool trusts = prepare ? FrameBuilder.Culler.TrustsBounds(r) : FrameBuilder.Culler.TrustsBoundsFast(r);
                    if (nothingToDraw != r.m_LastNativeNothingToDraw || trusts != r.m_LastNativeTrustsBounds)
                    {
                        r.m_LastNativeNothingToDraw = nothingToDraw;
                        r.m_LastNativeTrustsBounds = trusts;
                        UpdateRendererMeta(r);
                    }
                }
            }
            finally
            {
                s_InSyncDynamicRenderers = false;
            }
            if (s_TransformEpochPtr != null && s_DynamicSyncEpoch == epochBefore && *s_TransformEpochPtr == tEpoch)
            {
                if (sameSnapshot)
                {
                    s_SyncedAnyMask |= cullingMask;
                    if (prepare) s_SyncedPreparedMask |= cullingMask;
                }
                else
                {
                    s_SyncedDynamicEpoch = epochBefore;
                    s_SyncedDynamicFrame = frame;
                    s_SyncedTransformEpoch = tEpoch;
                    s_SyncedUseCullingBounds = useCullingBounds;
                    s_SyncedAnyMask = cullingMask;
                    s_SyncedPreparedMask = prepare ? cullingMask : 0u;
                }
            }
            else
            {
                s_SyncedDynamicEpoch = -1;
                s_SyncedPreparedMask = 0;
                s_SyncedAnyMask = 0;
            }
        }

        /// <summary>Prepares culling bounds only for dynamic-bounds renderers reachable by
        /// <paramref name="cullingMask"/> (used by <see cref="Renderer.SendWillRenderObject"/>
        /// when zero scripts declare OnWillRenderObject).</summary>
        internal static void PrepareDynamicRenderersForWillRender(int cullingMask)
        {
            if (HasNative) RenderRegistry.Renderers.EnsureNativeSynced();
            for (int i = 0; i < s_DynamicRenderers.Count; i++)
            {
                var r = s_DynamicRenderers[i];
                if (r == null || r.m_Destroyed || r.forceRenderingOff || !r.m_Enabled) continue;
                var go = r.m_GameObject;
                if (go == null || (cullingMask & (1 << go.m_Layer)) == 0 || !go.ActiveInHierarchyNoThrow || r.NothingToDraw) continue;
                r.PrepareCullingBounds();
            }
        }

        static void EnsureCapacity(ref uint[] buf, int needed)
        {
            if (buf.Length < needed)
                buf = new uint[Math.Max(needed, buf.Length * 2)];
        }

        internal static NativeCullCounts CullCameraSrp(
            in NativeSrpCullParams parameters,
            out uint[] visibleBuf,
            out uint[] newlyVisibleBuf,
            out uint[] gpuDrivenNewBuf,
            out uint[] probeAnchorBuf)
        {
            var api = s_Api;
            if (api == null || api->CullCameraSrp == null)
            {
                visibleBuf = s_VisibleScratch;
                newlyVisibleBuf = s_NewlyVisibleScratch;
                gpuDrivenNewBuf = s_GpuDrivenNewScratch;
                probeAnchorBuf = s_ProbeAnchorScratch;
                return default;
            }
            Transform.SyncJobs();
            int totalSlots = RenderRegistry.Renderers.SlotCapacity;
            EnsureCapacity(ref s_VisibleScratch, Math.Max(totalSlots, 64));
            EnsureCapacity(ref s_NewlyVisibleScratch, Math.Max(totalSlots, 64));
            EnsureCapacity(ref s_GpuDrivenNewScratch, Math.Max(totalSlots, 64));
            EnsureCapacity(ref s_ProbeAnchorScratch, Math.Max(totalSlots, 64));

            NativeCullCounts counts = default;
            fixed (NativeSrpCullParams* p = &parameters)
            fixed (uint* visPtr = s_VisibleScratch)
            fixed (uint* newPtr = s_NewlyVisibleScratch)
            fixed (uint* gpuPtr = s_GpuDrivenNewScratch)
            fixed (uint* ancPtr = s_ProbeAnchorScratch)
            {
                api->CullCameraSrp(
                    p,
                    visPtr, (uint)s_VisibleScratch.Length,
                    newPtr, (uint)s_NewlyVisibleScratch.Length,
                    gpuPtr, (uint)s_GpuDrivenNewScratch.Length,
                    ancPtr, (uint)s_ProbeAnchorScratch.Length,
                    &counts);
            }
            visibleBuf = s_VisibleScratch;
            newlyVisibleBuf = s_NewlyVisibleScratch;
            gpuDrivenNewBuf = s_GpuDrivenNewScratch;
            probeAnchorBuf = s_ProbeAnchorScratch;
            return counts;
        }

        internal static NativeCullCounts CullCameraBuiltin(
            in NativeBuiltinCullParams parameters,
            out uint[] visibleBuf,
            out uint[] newlyVisibleBuf)
        {
            var api = s_Api;
            if (api == null || api->CullCameraBuiltin == null)
            {
                visibleBuf = s_VisibleScratch;
                newlyVisibleBuf = s_NewlyVisibleScratch;
                return default;
            }
            Transform.SyncJobs();
            int totalSlots = RenderRegistry.Renderers.SlotCapacity;
            EnsureCapacity(ref s_VisibleScratch, Math.Max(totalSlots, 64));
            EnsureCapacity(ref s_NewlyVisibleScratch, Math.Max(totalSlots, 64));

            NativeCullCounts counts = default;
            fixed (NativeBuiltinCullParams* p = &parameters)
            fixed (uint* visPtr = s_VisibleScratch)
            fixed (uint* newPtr = s_NewlyVisibleScratch)
            {
                api->CullCameraBuiltin(
                    p,
                    visPtr, (uint)s_VisibleScratch.Length,
                    newPtr, (uint)s_NewlyVisibleScratch.Length,
                    &counts);
            }
            visibleBuf = s_VisibleScratch;
            newlyVisibleBuf = s_NewlyVisibleScratch;
            return counts;
        }

        internal static NativeCullCounts CullShadowSplit(
            in NativeShadowSplitCullParams parameters,
            out uint[] visibleBuf,
            out uint[] newlyVisibleBuf)
        {
            var api = s_Api;
            if (api == null || api->CullShadowSplit == null)
            {
                visibleBuf = s_VisibleScratch;
                newlyVisibleBuf = s_NewlyVisibleScratch;
                return default;
            }
            Transform.SyncJobs();
            int totalSlots = RenderRegistry.Renderers.SlotCapacity;
            EnsureCapacity(ref s_VisibleScratch, Math.Max(totalSlots, 64));
            EnsureCapacity(ref s_NewlyVisibleScratch, Math.Max(totalSlots, 64));

            NativeCullCounts counts = default;
            fixed (NativeShadowSplitCullParams* p = &parameters)
            fixed (uint* visPtr = s_VisibleScratch)
            fixed (uint* newPtr = s_NewlyVisibleScratch)
            {
                api->CullShadowSplit(
                    p,
                    visPtr, (uint)s_VisibleScratch.Length,
                    newPtr, (uint)s_NewlyVisibleScratch.Length,
                    &counts);
            }
            visibleBuf = s_VisibleScratch;
            newlyVisibleBuf = s_NewlyVisibleScratch;
            return counts;
        }

        internal static bool ComputeShadowCasterBounds(in NativeShadowCasterBoundsParams parameters, out Bounds bounds)
        {
            bounds = default;
            var api = s_Api;
            if (api == null || api->ComputeShadowCasterBounds == null) return false;
            Transform.SyncJobs();
            Vector3 c = default, e = default;
            fixed (NativeShadowCasterBoundsParams* p = &parameters)
                if (api->ComputeShadowCasterBounds(p, &c.x, &e.x) == 0) return false;
            bounds = new Bounds { center = c, extents = e };
            return true;
        }

        internal static NativeCullCounts CullBuiltinShadowCasters(
            in NativeBuiltinShadowCullParams parameters,
            out uint[] visibleBuf,
            out uint[] newlyVisibleBuf)
        {
            var api = s_Api;
            if (api == null || api->CullBuiltinShadowCasters == null)
            {
                visibleBuf = s_VisibleScratch;
                newlyVisibleBuf = s_NewlyVisibleScratch;
                return default;
            }
            Transform.SyncJobs();
            int totalSlots = RenderRegistry.Renderers.SlotCapacity;
            EnsureCapacity(ref s_VisibleScratch, Math.Max(totalSlots, 64));
            EnsureCapacity(ref s_NewlyVisibleScratch, Math.Max(totalSlots, 64));

            NativeBuiltinShadowCullParams p = parameters;
            NativeCullCounts counts = default;
            fixed (uint* visPtr = s_VisibleScratch)
            fixed (uint* newPtr = s_NewlyVisibleScratch)
            {
                api->CullBuiltinShadowCasters(
                    &p,
                    visPtr, (uint)s_VisibleScratch.Length,
                    newPtr, (uint)s_NewlyVisibleScratch.Length,
                    &counts);
            }
            visibleBuf = s_VisibleScratch;
            newlyVisibleBuf = s_NewlyVisibleScratch;
            return counts;
        }

        internal static int CollectInvisible(int lastFrame, out uint[] slotsBuf)
        {
            var api = s_Api;
            if (api == null || api->CollectInvisible == null)
            {
                slotsBuf = s_InvisibleScratch;
                return -1;
            }
            int totalSlots = RenderRegistry.Renderers.SlotCapacity;
            EnsureCapacity(ref s_InvisibleScratch, Math.Max(totalSlots, 64));
            fixed (uint* ptr = s_InvisibleScratch)
            {
                uint count = api->CollectInvisible(lastFrame, ptr, (uint)s_InvisibleScratch.Length);
                slotsBuf = s_InvisibleScratch;
                return (int)count;
            }
        }

        internal static int EvaluateCullingGroup(
            BoundingSphere[] spheres,
            int count,
            byte[] states,
            byte[] sentStates,
            Plane[] planes,
            float[] distances,
            Vector3 referencePoint,
            bool hasTargetCamera,
            out NativeCullingGroupEvent[] eventsBuf)
        {
            var api = s_Api;
            if (api == null || api->EvaluateCullingGroup == null)
            {
                eventsBuf = s_CullingGroupEventScratch;
                return -1;
            }
            if (hasTargetCamera && s_CullingGroupEventScratch.Length < count)
                s_CullingGroupEventScratch = new NativeCullingGroupEvent[Math.Max(count, s_CullingGroupEventScratch.Length * 2)];

            Span<NativePlane> nativePlanes = stackalloc NativePlane[6];
            for (int i = 0; i < 6; i++) nativePlanes[i] = NativePlane.From(in planes[i]);

            fixed (BoundingSphere* sPtr = spheres)
            fixed (byte* stPtr = states)
            fixed (byte* sentPtr = sentStates)
            fixed (NativePlane* pPtr = nativePlanes)
            fixed (float* dPtr = distances)
            fixed (NativeCullingGroupEvent* evPtr = s_CullingGroupEventScratch)
            {
                Vector3 rp = referencePoint;
                uint emitted = api->EvaluateCullingGroup(
                    sPtr, (uint)count, stPtr, sentPtr,
                    pPtr, dPtr, (uint)(distances?.Length ?? 0),
                    &rp.x, hasTargetCamera ? 1 : 0,
                    evPtr, (uint)s_CullingGroupEventScratch.Length);
                eventsBuf = s_CullingGroupEventScratch;
                return (int)emitted;
            }
        }

        internal static bool GatherTransformDispatch(
            List<Component> components,
            int trackingType,
            Matrix4x4* outMatrices,
            Vector3* outPositions,
            Quaternion* outRotations,
            Vector3* outScales,
            int* outParentIds)
        {
            var api = s_Api;
            if (api == null || api->GatherTransformDispatch == null) return false;
            int count = components.Count;
            if (count == 0) return true;
            if (s_DispatchHeaders.Length < count)
            {
                int next = Math.Max(count, s_DispatchHeaders.Length * 2);
                s_DispatchHeaders = new nint[next];
                s_DispatchSlots = new uint[next];
            }
            for (int i = 0; i < count; i++)
            {
                var t = components[i].transform;
                var h = t.m_Header;
                if (h == null || t.m_Slot < 0
                    || (h->Flags & (TransformHierarchyHeader.HierarchyFlagManagedFallback | TransformHierarchyHeader.HierarchyFlagHasRect)) != 0)
                    return false;
                s_DispatchHeaders[i] = (nint)h;
                s_DispatchSlots[i] = (uint)t.m_Slot;
            }
            fixed (nint* hPtr = s_DispatchHeaders)
            fixed (uint* sPtr = s_DispatchSlots)
            {
                api->GatherTransformDispatch(
                    (TransformHierarchyHeader**)hPtr,
                    sPtr,
                    (uint)count,
                    trackingType,
                    Compat.TransformLocalPoseMatrixMeasured ? 1 : 0,
                    (float*)outMatrices,
                    (float*)outPositions,
                    (float*)outRotations,
                    (float*)outScales,
                    outParentIds);
            }
            return true;
        }

        internal static bool TryTransformBoundsToWorld(in Bounds local, in Matrix4x4 matrix, bool boundsMeasured, out Bounds world)
        {
            world = default;
            var api = s_Api;
            if (api == null || api->TransformBoundsToWorld == null) return false;
            Vector3 lc = local.center, le = local.extents, wc = default, we = default;
            Matrix4x4 m = matrix;
            api->TransformBoundsToWorld(&lc.x, &le.x, &m.m00, boundsMeasured ? 1 : 0, &wc.x, &we.x);
            world = new Bounds { center = wc, extents = we };
            return true;
        }

        internal static void DrawTableReset(uint tableId, uint stamp)
        {
            var api = s_Api;
            if (api != null && api->DrawTableReset != null)
                api->DrawTableReset(tableId, stamp);
        }

        internal static void DrawTableUpdateMaterialHandle(uint tableId, uint materialSlot, ulong newHandle)
        {
            var api = s_Api;
            if (api != null && api->DrawTableUpdateMaterialHandle != null)
                api->DrawTableUpdateMaterialHandle(tableId, materialSlot, newHandle);
        }

        internal static void DrawTableSetSlot(uint tableId, uint slot, uint stamp, byte kind,
            TransformHierarchyHeader* modelHeader, uint modelSlot, int modelVersion,
            ReadOnlySpan<NativeDrawEntry> entries, bool appendKeys, int rangeLow, int rangeHigh, bool useQueue, uint distKey, ref long sequence,
            NativeSlotLighting* lighting = null, float exactDistance = 0f)
        {
            var api = s_Api;
            if (api == null || api->DrawTableSetSlot == null) return;
            long seq = sequence;
            fixed (NativeDrawEntry* ePtr = entries)
            {
                api->DrawTableSetSlot(tableId, slot, stamp, kind, modelHeader, modelSlot, modelVersion,
                    ePtr, (uint)entries.Length, lighting, appendKeys ? 1 : 0, rangeLow, rangeHigh, useQueue ? 1 : 0, distKey, exactDistance, &seq);
            }
            sequence = seq;
        }

        internal static void DrawTableCullAndEmitShadowSplit(
            uint tableId,
            in NativeShadowSplitCullParams cullParams,
            in NativeShadowEmitParams emitParams,
            out NativeShadowEmitResult result)
        {
            result = default;
            var api = s_Api;
            if (api == null || api->DrawTableCullAndEmitShadowSplit == null) return;
            Transform.SyncJobs();
            fixed (NativeShadowSplitCullParams* cp = &cullParams)
            fixed (NativeShadowEmitParams* ep = &emitParams)
            fixed (NativeShadowEmitResult* rp = &result)
            {
                api->DrawTableCullAndEmitShadowSplit(tableId, cp, ep, rp);
            }
        }

        internal static void DrawTableCollectAndEmitVisible(
            uint tableId,
            uint[] visibleSlots,
            int visibleCount,
            in NativeVisibleEmitParams emitParams,
            out NativeShadowEmitResult result)
        {
            result = default;
            var api = s_Api;
            if (api == null || api->DrawTableCollectAndEmitVisible == null || visibleCount <= 0 || visibleSlots == null) return;
            Transform.SyncJobs();
            fixed (uint* vsPtr = visibleSlots)
            fixed (NativeVisibleEmitParams* ep = &emitParams)
            fixed (NativeShadowEmitResult* rp = &result)
            {
                api->DrawTableCollectAndEmitVisible(tableId, vsPtr, (uint)visibleCount, ep, rp);
            }
        }

        internal static void DrawTableSortAndEmitMixed(
            uint tableId,
            in NativeShadowEmitParams emitParams,
            ReadOnlySpan<NativeSortKey> fallbackKeys,
            out NativeShadowEmitResult result,
            ReadOnlySpan<NativeSortLevel> fallbackGroupLevels = default)
        {
            result = default;
            var api = s_Api;
            if (api == null || api->DrawTableSortAndEmitMixed == null) return;
            fixed (NativeShadowEmitParams* ep = &emitParams)
            fixed (NativeSortKey* fbPtr = fallbackKeys)
            fixed (NativeSortLevel* glPtr = fallbackGroupLevels)
            fixed (NativeShadowEmitResult* rp = &result)
            {
                api->DrawTableSortAndEmitMixed(tableId, ep, fbPtr, (uint)fallbackKeys.Length, glPtr, (uint)fallbackGroupLevels.Length, rp);
            }
        }

        internal static bool DrawTableSubmitSegment(uint tableId, uint segmentIndex)
        {
            var api = s_Api;
            return api != null && api->DrawTableSubmitSegment != null && api->DrawTableSubmitSegment(tableId, segmentIndex) != 0;
        }

        internal static void DrawTableSetStringIds(in NativeDrawStringIds ids)
        {
            var api = s_Api;
            if (api == null || api->DrawTableSetStringIds == null) return;
            fixed (NativeDrawStringIds* ptr = &ids)
                api->DrawTableSetStringIds(ptr);
        }

        internal static void DrawTableSetWindProfiles(
            ReadOnlySpan<NativeWindProfileRange> ranges,
            ReadOnlySpan<NativeWindProp> props)
        {
            var api = s_Api;
            if (api == null || api->DrawTableSetWindProfiles == null) return;
            fixed (NativeWindProfileRange* rPtr = ranges)
            fixed (NativeWindProp* pPtr = props)
                api->DrawTableSetWindProfiles(rPtr, (uint)ranges.Length, pPtr, (uint)props.Length);
        }

        internal static void DrawTableSetPerObjectLights(
            bool enabled,
            bool lightmapsEnabled,
            bool hasSubtractiveLight,
            int mainLightCullingMask,
            bool mainLightInLightmap,
            ReadOnlySpan<NativePreparedLight> lights,
            ReadOnlySpan<int> cullingIndices,
            ReadOnlySpan<byte> cullingInLightmap,
            ReadOnlySpan<NativeObjectIndexRange> slotRanges)
        {
            var api = s_Api;
            if (api == null || api->DrawTableSetPerObjectLights == null) return;
            fixed (NativePreparedLight* lPtr = lights)
            fixed (int* idxPtr = cullingIndices)
            fixed (byte* lmPtr = cullingInLightmap)
            fixed (NativeObjectIndexRange* rgPtr = slotRanges)
            {
                api->DrawTableSetPerObjectLights(
                    enabled ? 1 : 0,
                    lightmapsEnabled ? 1 : 0,
                    hasSubtractiveLight ? 1 : 0,
                    mainLightCullingMask,
                    mainLightInLightmap ? 1 : 0,
                    lPtr,
                    (uint)lights.Length,
                    idxPtr,
                    (uint)cullingIndices.Length,
                    lmPtr,
                    rgPtr,
                    (uint)slotRanges.Length);
            }
        }

        internal static void DrawTableSetBuiltinLights(
            int pixelLightCount,
            bool screenShadows,
            ReadOnlySpan<Vector4> ambientSh,
            ReadOnlySpan<NativeBuiltinLight> lights)
        {
            var api = s_Api;
            if (api == null || api->DrawTableSetBuiltinLights == null) return;
            fixed (Vector4* shPtr = ambientSh)
            fixed (NativeBuiltinLight* lPtr = lights)
            {
                api->DrawTableSetBuiltinLights(
                    pixelLightCount,
                    screenShadows ? 1 : 0,
                    ambientSh.Length >= 7 ? (float*)shPtr : null,
                    lPtr,
                    (uint)lights.Length);
            }
        }

        internal static void DrawTableSortKeys(
            Span<NativeSortKey> keys,
            ReadOnlySpan<NativeSortLevel> groupLevels,
            uint criteria)
        {
            var api = s_Api;
            if (api == null || api->DrawTableSortKeys == null || keys.Length <= 1) return;
            fixed (NativeSortKey* kPtr = keys)
            fixed (NativeSortLevel* glPtr = groupLevels)
            {
                api->DrawTableSortKeys(kPtr, (uint)keys.Length, glPtr, (uint)groupLevels.Length, criteria);
            }
        }

        internal static void SyncSortingGroups(
            ReadOnlySpan<NativeSortingGroupDesc> groups,
            ReadOnlySpan<int> rendererGroupSlots)
        {
            var api = s_Api;
            if (api == null || api->SortingGroupsSync == null) return;
            fixed (NativeSortingGroupDesc* gPtr = groups)
            fixed (int* rPtr = rendererGroupSlots)
            {
                api->SortingGroupsSync(gPtr, (uint)groups.Length, rPtr, (uint)rendererGroupSlots.Length);
            }
        }

        internal static void RendererSetSorting(uint slot, int sortingOrder, int rendererPriority, int sortingGroupSlot)
        {
            var api = s_Api;
            if (api != null && api->RendererSetSorting != null)
                api->RendererSetSorting(slot, sortingOrder, rendererPriority, sortingGroupSlot);
        }

        internal static bool HasTerrainTrees =>
            s_Api != null && s_Api->TerrainTreesUpsert != null && s_Api->TerrainTreesCull != null;

        internal static uint UpsertTerrainTrees(
            uint handle,
            Vector3 origin,
            Vector3 terrainSize,
            ReadOnlySpan<NativeTerrainTreePartDesc> parts,
            ReadOnlySpan<NativeTerrainTreeInstance> instances)
        {
            var api = s_Api;
            if (api == null || api->TerrainTreesUpsert == null) return 0;
            fixed (NativeTerrainTreePartDesc* pPtr = parts)
            fixed (NativeTerrainTreeInstance* iPtr = instances)
            {
                return api->TerrainTreesUpsert(
                    handle,
                    &origin.x,
                    &terrainSize.x,
                    pPtr,
                    (uint)parts.Length,
                    iPtr,
                    (uint)instances.Length);
            }
        }

        internal static void DestroyTerrainTrees(uint handle)
        {
            if (handle == 0) return;
            var api = s_Api;
            if (api != null && api->TerrainTreesDestroy != null)
                api->TerrainTreesDestroy(handle);
        }

        internal static bool TryCullTerrainTrees(
            uint handle,
            in NativeTerrainTreeCullParams cullParams,
            out ReadOnlySpan<NativeTerrainTreeVisibleDraw> draws,
            out ReadOnlySpan<NativeTerrainLegacyBillboard> billboards)
        {
            draws = ReadOnlySpan<NativeTerrainTreeVisibleDraw>.Empty;
            billboards = ReadOnlySpan<NativeTerrainLegacyBillboard>.Empty;
            var api = s_Api;
            if (handle == 0 || api == null || api->TerrainTreesCull == null) return false;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                NativeTerrainTreeCullCounts counts = default;
                fixed (NativeTerrainTreeCullParams* pPtr = &cullParams)
                fixed (NativeTerrainTreeVisibleDraw* dPtr = s_TerrainTreeDrawsScratch)
                fixed (NativeTerrainLegacyBillboard* bPtr = s_TerrainTreeBillboardsScratch)
                {
                    api->TerrainTreesCull(
                        handle,
                        pPtr,
                        dPtr,
                        (uint)s_TerrainTreeDrawsScratch.Length,
                        bPtr,
                        (uint)s_TerrainTreeBillboardsScratch.Length,
                        &counts);
                }

                bool needGrow = false;
                if (counts.DrawCount > (uint)s_TerrainTreeDrawsScratch.Length)
                {
                    int newLen = Math.Max((int)counts.DrawCount, s_TerrainTreeDrawsScratch.Length * 2);
                    s_TerrainTreeDrawsScratch = new NativeTerrainTreeVisibleDraw[newLen];
                    needGrow = true;
                }
                if (counts.BillboardCount > (uint)s_TerrainTreeBillboardsScratch.Length)
                {
                    int newLen = Math.Max((int)counts.BillboardCount, s_TerrainTreeBillboardsScratch.Length * 2);
                    s_TerrainTreeBillboardsScratch = new NativeTerrainLegacyBillboard[newLen];
                    needGrow = true;
                }
                if (!needGrow)
                {
                    draws = s_TerrainTreeDrawsScratch.AsSpan(0, (int)counts.WrittenDraws);
                    billboards = s_TerrainTreeBillboardsScratch.AsSpan(0, (int)counts.WrittenBillboards);
                    return true;
                }
            }
            return false;
        }

        internal static bool HasLightIndexing =>
            s_Api != null && s_Api->AssignObjectLights != null && s_Api->AssignObjectProbes != null;

        internal static bool TryAssignObjectLights(
            ReadOnlySpan<NativePreparedLight> lights,
            ReadOnlySpan<NativeLightObject> objects,
            uint maxLightsPerObject,
            bool writeInLightmap,
            out ReadOnlySpan<NativeObjectIndexRange> ranges,
            out ReadOnlySpan<int> indices,
            out ReadOnlySpan<byte> inLightmap)
        {
            ranges = ReadOnlySpan<NativeObjectIndexRange>.Empty;
            indices = ReadOnlySpan<int>.Empty;
            inLightmap = ReadOnlySpan<byte>.Empty;
            var api = s_Api;
            if (api == null || api->AssignObjectLights == null) return false;
            int objCount = objects.Length;
            if (objCount == 0) return true;
            if (s_LightIndexRangesScratch.Length < objCount)
                s_LightIndexRangesScratch = new NativeObjectIndexRange[Math.Max(objCount, s_LightIndexRangesScratch.Length * 2)];

            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (writeInLightmap && s_LightInLightmapScratch.Length < s_LightIndicesScratch.Length)
                    s_LightInLightmapScratch = new byte[s_LightIndicesScratch.Length];
                uint total = 0;
                uint ok;
                fixed (NativePreparedLight* lPtr = lights)
                fixed (NativeLightObject* oPtr = objects)
                fixed (NativeObjectIndexRange* rPtr = s_LightIndexRangesScratch)
                fixed (int* iPtr = s_LightIndicesScratch)
                fixed (byte* lmPtr = writeInLightmap ? s_LightInLightmapScratch : null)
                {
                    ok = api->AssignObjectLights(
                        lPtr,
                        (uint)lights.Length,
                        oPtr,
                        (uint)objCount,
                        maxLightsPerObject,
                        writeInLightmap ? 1 : 0,
                        rPtr,
                        iPtr,
                        lmPtr,
                        (uint)s_LightIndicesScratch.Length,
                        &total);
                }
                if (ok != 0)
                {
                    ranges = s_LightIndexRangesScratch.AsSpan(0, objCount);
                    indices = s_LightIndicesScratch.AsSpan(0, (int)total);
                    inLightmap = writeInLightmap ? s_LightInLightmapScratch.AsSpan(0, (int)total) : ReadOnlySpan<byte>.Empty;
                    return true;
                }
                if (total > (uint)s_LightIndicesScratch.Length)
                {
                    int newLen = Math.Max((int)total, s_LightIndicesScratch.Length * 2);
                    s_LightIndicesScratch = new int[newLen];
                    if (writeInLightmap) s_LightInLightmapScratch = new byte[newLen];
                    continue;
                }
                return false;
            }
            return false;
        }

        internal static bool TryAssignObjectProbes(
            ReadOnlySpan<NativePreparedProbe> probes,
            ReadOnlySpan<NativeProbeObject> objects,
            uint maxProbesPerObject,
            out ReadOnlySpan<int> indices)
        {
            indices = ReadOnlySpan<int>.Empty;
            var api = s_Api;
            if (api == null || api->AssignObjectProbes == null) return false;
            int objCount = objects.Length;
            if (objCount == 0 || probes.Length == 0) return true;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                uint total = 0;
                uint ok;
                fixed (NativePreparedProbe* pPtr = probes)
                fixed (NativeProbeObject* oPtr = objects)
                fixed (int* iPtr = s_ProbeIndicesScratch)
                {
                    ok = api->AssignObjectProbes(
                        pPtr,
                        (uint)probes.Length,
                        oPtr,
                        (uint)objCount,
                        maxProbesPerObject,
                        null,
                        iPtr,
                        (uint)s_ProbeIndicesScratch.Length,
                        &total);
                }
                if (ok != 0)
                {
                    indices = s_ProbeIndicesScratch.AsSpan(0, (int)total);
                    return true;
                }
                if (total > (uint)s_ProbeIndicesScratch.Length)
                {
                    int newLen = Math.Max((int)total, s_ProbeIndicesScratch.Length * 2);
                    s_ProbeIndicesScratch = new int[newLen];
                    continue;
                }
                return false;
            }
            return false;
        }
    }
}
