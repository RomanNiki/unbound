using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace Unbound.Runtime
{
    /// <summary>Packed <see cref="ParticleSystem.MinMaxGradient"/> mirroring <c>NativeGradient</c> in <c>crates/unbound-world/src/particle_mesh.rs</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeParticleGradient
    {
        internal Color ColorMin;
        internal Color ColorMax;
        internal uint MaxColorOffset;
        internal uint MaxColorCount;
        internal uint MaxAlphaOffset;
        internal uint MaxAlphaCount;
        internal uint MinColorOffset;
        internal uint MinColorCount;
        internal uint MinAlphaOffset;
        internal uint MinAlphaCount;
        internal byte Mode;
        internal byte MaxGradMode;
        internal byte MinGradMode;
        internal byte MaxLinear;
        internal byte MinLinear;
        internal byte Pad0;
        internal byte Pad1;
        internal byte Pad2;
    }

    /// <summary>Camera view parameters mirroring <c>NativeParticleView</c> in <c>crates/unbound-world/src/particle_mesh.rs</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeParticleView
    {
        internal Vector3 Position;
        internal uint Orthographic;
        internal Vector3 Right;
        internal float OrthographicSize;
        internal Vector3 Up;
        internal float TanHalfFov;
        internal Vector3 Forward;
        internal float Aspect;
        internal Vector3 Velocity;
        internal uint Pad;
    }

    /// <summary>Full particle mesh build config mirroring <c>NativeParticleBuildConfig</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeParticleBuildConfig
    {
        internal uint Flags;
        internal byte RenderMode;
        internal byte SortMode;
        internal byte Alignment;
        internal byte SheetMode;
        internal byte SheetAnimType;
        internal byte SheetTimeMode;
        internal byte SheetRowMode;
        internal byte Custom1Mode;
        internal byte Custom2Mode;
        internal byte Custom1CompCount;
        internal byte Custom2CompCount;
        internal byte StreamCount;
        internal byte UvChannelCount;
        internal byte SheetUvChannelMask;
        internal byte Pad1;
        internal byte Pad2;
        internal Matrix4x4 ToWorld;
        internal Matrix4x4 LocalFrame;
        internal Vector3 EmitterScale;
        internal float MinParticleSize;
        internal Quaternion SystemRotation;
        internal Quaternion OutputRotation;
        internal Vector3 Pivot;
        internal float MaxParticleSize;
        internal Vector3 Flip;
        internal float LengthScale;
        internal float VelocityScale;
        internal float CameraVelocityScale;
        internal float NormalDirection;
        internal int RendererMeshCount;
        internal Vector2 SizeBySpeedRange;
        internal Vector2 ColorBySpeedRange;
        internal Vector2 SheetSpeedRange;
        internal int SheetTilesX;
        internal int SheetTilesY;
        internal int SheetCycleCount;
        internal int SheetRowIndex;
        internal float SheetFps;
        internal uint CustomRun;
        internal NativeParticleView View;
    }

    /// <summary>Pinned output buffers mirroring <c>NativeParticleMeshOutputs</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct NativeParticleMeshOutputs
    {
        internal Vector3* Positions;
        internal Vector3* Normals;
        internal Vector4* Tangents;
        internal Color32* Colors;
        internal Vector4* Uv0;
        internal Vector4* Uv1;
        internal Vector4* Uv2;
        internal Vector4* Uv3;
        internal Vector4* Uv4;
        internal Vector4* Uv5;
        internal Vector4* Uv6;
        internal Vector4* Uv7;
        internal int* Indices;
        internal uint VertexCapacity;
        internal uint IndexCapacity;
        internal int* ParticleFirst;
        internal int* ParticleFirstIndex;
        internal Vector3* ParticleCentres;
        internal Matrix4x4* ParticleTransforms;
        internal uint ParticleCapacity;
        internal uint Pad;
    }

    /// <summary>Summary returned by native particle/trail mesh builds (<c>NativeParticleMeshResult</c>).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeParticleMeshResult
    {
        internal uint VertexCount;
        internal uint IndexCount;
        internal uint ParticleCount;
        internal uint LastVertexFinite;
        internal Vector3 Center;
        internal uint Pad;
    }

    /// <summary>Source mesh descriptor mirroring <c>NativeSourceMesh</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct NativeSourceMesh
    {
        internal Vector3* Vertices;
        internal Vector3* Normals;
        internal Vector4* Tangents;
        internal Color32* Colors;
        internal Vector4* Uv0;
        internal Vector4* Uv1;
        internal Vector4* Uv2;
        internal Vector4* Uv3;
        internal uint UvLen0;
        internal uint UvLen1;
        internal uint UvLen2;
        internal uint UvLen3;
        internal int* Indices;
        internal uint VertexCount;
        internal uint NormalCount;
        internal uint TangentCount;
        internal uint ColorCount;
        internal uint IndexCount;
        internal Vector3 BoundsSize;
    }

    /// <summary>Per-trail input descriptor mirroring <c>NativeTrailInput</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeTrailInput
    {
        internal Vector3 Head;
        internal float Width;
        internal Color32 Color;
        internal float Lifetime;
        internal float HeadTime;
        internal float WidthRandom;
        internal float ColorRandom;
        internal uint PointOffset;
        internal uint PointCount;
        internal uint RibbonOffset;
        internal uint Flags;
    }

    /// <summary>Trail build configuration mirroring <c>NativeTrailBuildConfig</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeTrailBuildConfig
    {
        internal uint Flags;
        internal byte TextureMode;
        internal byte StreamCount;
        internal byte UvChannelCount;
        internal byte Pad0;
        internal Matrix4x4 ToWorld;
        internal double TrailTime;
        internal float UniformScale;
        internal float MaximumSize;
        internal float TextureScaleX;
        internal float Pad1;
        internal NativeParticleView View;
        internal NativeParticleCurve WidthOverTrail;
        internal NativeParticleGradient ColorOverTrail;
    }

    /// <summary>Per-system job descriptor mirroring <c>NativeParticleMeshBatchJob</c> in
    /// <c>crates/unbound-world/src/particle_mesh.rs</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct NativeParticleMeshBatchJob
    {
        internal const byte KindQuads = 0;
        internal const byte KindMeshes = 1;
        internal const byte KindTrails = 2;

        internal ulong MeshHandle;
        internal ParticleSystem.Particle* Particles;
        internal Vector4* Custom1;
        internal Vector4* Custom2;
        internal uint ParticleCount;
        internal uint Custom1Len;
        internal uint Custom2Len;
        internal uint NeededVerts;
        internal uint NeededIndices;
        internal uint CfgIndex;
        internal uint CurveOffset;
        internal uint CurveCount;
        internal uint GradientOffset;
        internal uint GradientCount;
        internal uint SpriteRectOffset;
        internal uint SpriteRectCount;
        internal uint StreamOffset;
        internal uint SourceMeshOffset;
        internal uint SourceMeshCount;
        internal uint TrailInputOffset;
        internal uint TrailInputCount;
        internal byte Kind;
        internal byte UvChannelMask;
        internal byte Pad0;
        internal byte Pad1;
    }

    /// <summary>Parallel camera batch request mirroring <c>NativeParticleMeshBatchRequest</c> in
    /// <c>crates/unbound-world/src/particle_mesh.rs</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct NativeParticleMeshBatchRequest
    {
        internal uint StructSize;
        internal uint JobSize;
        internal NativeParticleMeshBatchJob* Jobs;
        internal uint JobCount;
        internal uint QuadCfgCount;
        internal NativeParticleBuildConfig* QuadCfgs;
        internal NativeTrailBuildConfig* TrailCfgs;
        internal uint TrailCfgCount;
        internal uint CurveCount;
        internal NativeParticleCurve* Curves;
        internal NativeParticleKeyframe* Keys;
        internal uint KeyCount;
        internal uint GradientCount;
        internal NativeParticleGradient* Gradients;
        internal GradientColorKey* ColorKeys;
        internal uint ColorKeyCount;
        internal uint AlphaKeyCount;
        internal GradientAlphaKey* AlphaKeys;
        internal Vector4* SpriteRects;
        internal uint SpriteRectCount;
        internal uint StreamCount;
        internal byte* Streams;
        internal NativeSourceMesh* SourceMeshes;
        internal uint SourceMeshCount;
        internal uint TrailInputCount;
        internal NativeTrailInput* TrailInputs;
        internal Vector3* TrailPoints;
        internal uint TrailPointCount;
        internal uint TrailTimeCount;
        internal float* TrailTimes;
        internal float* RibbonWidths;
        internal Color32* RibbonColors;
        internal uint RibbonElemCount;
        internal uint Pad;
        internal NativeParticleMeshResult* OutResults;
        internal byte* OutStatus;
    }

    /// <summary>Native particle mesh/sort/trail C function table (<c>crates/unbound-world/src/particle_mesh.rs</c>).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct ParticleMeshApi
    {
        internal const uint CurrentVersion = 2;

        internal uint Version;
        internal uint BuildConfigSize;
        internal uint OutputsSize;
        internal uint ResultSize;
        internal uint GradientSize;
        internal uint SourceMeshSize;
        internal uint TrailConfigSize;
        internal uint TrailInputSize;
        internal delegate* unmanaged[Cdecl]<
            ParticleSystem.Particle*, uint, byte, float*, NativeParticleView*, int*, uint, uint> SortParticles;
        internal delegate* unmanaged[Cdecl]<
            ParticleSystem.Particle*, uint, NativeParticleBuildConfig*,
            NativeParticleCurve*, uint, NativeParticleKeyframe*, uint,
            NativeParticleGradient*, uint, GradientColorKey*, uint, GradientAlphaKey*, uint,
            Vector4*, uint, byte*,
            Vector4*, uint, Vector4*, uint,
            NativeParticleMeshOutputs*, NativeParticleMeshResult*, uint> BuildQuads;
        internal delegate* unmanaged[Cdecl]<
            ParticleSystem.Particle*, uint, NativeParticleBuildConfig*,
            NativeParticleCurve*, uint, NativeParticleKeyframe*, uint,
            NativeParticleGradient*, uint, GradientColorKey*, uint, GradientAlphaKey*, uint,
            Vector4*, uint, byte*,
            Vector4*, uint, Vector4*, uint,
            NativeSourceMesh*, uint,
            NativeParticleMeshOutputs*, NativeParticleMeshResult*, uint> BuildMeshes;
        internal delegate* unmanaged[Cdecl]<
            NativeTrailInput*, uint,
            Vector3*, uint, float*, uint,
            float*, Color32*, uint,
            NativeTrailBuildConfig*,
            NativeParticleKeyframe*, uint,
            GradientColorKey*, uint, GradientAlphaKey*, uint,
            byte*,
            NativeParticleMeshOutputs*, NativeParticleMeshResult*, uint> BuildTrails;
        internal delegate* unmanaged[Cdecl]<ulong> BufferCreate;
        internal delegate* unmanaged[Cdecl]<ulong, void> BufferDestroy;
        internal delegate* unmanaged[Cdecl]<
            ulong, uint, uint, byte,
            ParticleSystem.Particle*, uint, NativeParticleBuildConfig*,
            NativeParticleCurve*, uint, NativeParticleKeyframe*, uint,
            NativeParticleGradient*, uint, GradientColorKey*, uint, GradientAlphaKey*, uint,
            Vector4*, uint, byte*,
            Vector4*, uint, Vector4*, uint,
            NativeParticleMeshResult*, uint> BuildQuadsNative;
        internal delegate* unmanaged[Cdecl]<
            ulong, uint, uint, byte,
            ParticleSystem.Particle*, uint, NativeParticleBuildConfig*,
            NativeParticleCurve*, uint, NativeParticleKeyframe*, uint,
            NativeParticleGradient*, uint, GradientColorKey*, uint, GradientAlphaKey*, uint,
            Vector4*, uint, byte*,
            Vector4*, uint, Vector4*, uint,
            NativeSourceMesh*, uint,
            NativeParticleMeshResult*, uint> BuildMeshesNative;
        internal delegate* unmanaged[Cdecl]<
            ulong, uint, uint, byte,
            NativeTrailInput*, uint,
            Vector3*, uint, float*, uint,
            float*, Color32*, uint,
            NativeTrailBuildConfig*,
            NativeParticleKeyframe*, uint,
            GradientColorKey*, uint, GradientAlphaKey*, uint,
            byte*,
            NativeParticleMeshResult*, uint> BuildTrailsNative;
        internal delegate* unmanaged[Cdecl]<void> ResetBuffers;
    }

    /// <summary>
    /// Managed bridge to native particle sorting, quad/mesh builders, and trail/ribbon builders
    /// in <c>crates/unbound-world/src/particle_mesh.rs</c>. All packing buffers are thread-local
    /// and reused across frames so steady-state builds allocate zero managed bytes.
    /// </summary>
    internal static unsafe class ParticleMeshNative
    {
        internal const uint BuildFlagMeasured = 1u << 0;
        internal const uint BuildFlagLinear = 1u << 1;
        internal const uint BuildFlagBaking = 1u << 2;
        internal const uint BuildFlagHierarchyLocal = 1u << 3;
        internal const uint BuildFlagFreeformStretch = 1u << 4;
        internal const uint BuildFlagRotateWithStretch = 1u << 5;
        internal const uint BuildFlagStorage3DSize = 1u << 6;
        internal const uint BuildFlagHasNonUniformSizes = 1u << 7;
        internal const uint BuildFlagHas3DRotations = 1u << 8;
        internal const uint BuildFlagSizeEnabled = 1u << 9;
        internal const uint BuildFlagSizeSeparateAxes = 1u << 10;
        internal const uint BuildFlagSizeBySpeedEnabled = 1u << 11;
        internal const uint BuildFlagSizeBySpeedSeparateAxes = 1u << 12;
        internal const uint BuildFlagNoiseEnabled = 1u << 13;
        internal const uint BuildFlagColorEnabled = 1u << 14;
        internal const uint BuildFlagColorBySpeedEnabled = 1u << 15;
        internal const uint BuildFlagSheetEnabled = 1u << 16;
        internal const uint BuildFlagCustomStartRun = 1u << 17;
        internal const uint BuildFlagStreamNormals = 1u << 18;
        internal const uint BuildFlagStreamTangents = 1u << 19;
        internal const uint BuildFlagStreamColors = 1u << 20;
        internal const uint BuildFlagFastDefaultUv = 1u << 21;
        internal const uint BuildFlagNeedNextUv = 1u << 22;
        internal const uint BuildFlagNeedCustom1 = 1u << 23;
        internal const uint BuildFlagNeedCustom2 = 1u << 24;
        internal const uint BuildFlagMeshUv1 = 1u << 25;
        internal const uint BuildFlagWriteBakeMeta = 1u << 26;

        internal const uint TrailFlagMeasured = 1u << 0;
        internal const uint TrailFlagLinear = 1u << 1;
        internal const uint TrailFlagWorldSpace = 1u << 2;
        internal const uint TrailFlagSimWorld = 1u << 3;
        internal const uint TrailFlagSizeAffectsWidth = 1u << 4;
        internal const uint TrailFlagStreamNormals = 1u << 5;
        internal const uint TrailFlagStreamTangents = 1u << 6;
        internal const uint TrailFlagStreamColors = 1u << 7;
        internal const uint TrailFlagFastDefaultUv = 1u << 8;

        internal const uint TrailInputRibbon = 1u << 0;
        internal const uint TrailInputOrphan = 1u << 1;

        internal const int CurveSizeX = 0;
        internal const int CurveSizeY = 1;
        internal const int CurveSizeZ = 2;
        internal const int CurveSizeBySpeedX = 3;
        internal const int CurveSizeBySpeedY = 4;
        internal const int CurveSizeBySpeedZ = 5;
        internal const int CurveNoiseSizeAmount = 6;
        internal const int CurveSheetFrame = 7;
        internal const int CurveSheetStartFrame = 8;
        internal const int CurveCustom1Base = 9;
        internal const int CurveCustom2Base = 13;
        internal const int MeshCurveSlots = 17;

        internal const int GradColorOverLifetime = 0;
        internal const int GradColorBySpeed = 1;
        internal const int GradCustom1Color = 2;
        internal const int GradCustom2Color = 3;
        internal const int MeshGradientSlots = 4;

        static ParticleMeshApi* s_Api;
        static long s_BufferResetEpoch;

        // Reusable thread-local packing scratch buffers (zero steady-state GC alloc).
        [ThreadStatic] static NativeParticleGradient[] t_Gradients;
        [ThreadStatic] static GradientColorKey[] t_ColorKeys;
        [ThreadStatic] static GradientAlphaKey[] t_AlphaKeys;
        [ThreadStatic] static Vector4[] t_SpriteRects;
        [ThreadStatic] static byte[] t_StreamIds;
        [ThreadStatic] static int[] t_FlatMeshIndices;
        [ThreadStatic] static Vector3[] t_PackMeshVerts;
        [ThreadStatic] static Vector3[] t_PackMeshNormals;
        [ThreadStatic] static Vector4[] t_PackMeshTangents;
        [ThreadStatic] static Color32[] t_PackMeshColors;
        [ThreadStatic] static Vector4[] t_PackMeshUv0;
        [ThreadStatic] static Vector4[] t_PackMeshUv1;
        [ThreadStatic] static Vector4[] t_PackMeshUv2;
        [ThreadStatic] static Vector4[] t_PackMeshUv3;
        [ThreadStatic] static NativeSourceMesh[] t_SourceMeshes;
        [ThreadStatic] static NativeTrailInput[] t_TrailInputs;
        [ThreadStatic] static Vector3[] t_TrailPoints;
        [ThreadStatic] static float[] t_TrailTimes;
        [ThreadStatic] static float[] t_RibbonWidths;
        [ThreadStatic] static Color32[] t_RibbonColors;

        internal static long BufferResetEpoch => System.Threading.Volatile.Read(ref s_BufferResetEpoch);
        internal static bool HasNative => s_Api != null;
        internal static bool Enabled => s_Api != null;
        internal static bool HasNativeBuffers =>
            Enabled
            && s_Api->BufferCreate != null
            && s_Api->BuildQuadsNative != null
            && s_Api->BuildMeshesNative != null
            && s_Api->BuildTrailsNative != null;

        internal static ulong CreateBuffer()
        {
            var api = s_Api;
            if (!HasNativeBuffers || api == null || api->BufferCreate == null) return 0;
            return api->BufferCreate();
        }

        internal static void DestroyBuffer(ulong id)
        {
            var api = s_Api;
            if (id == 0 || api == null || api->BufferDestroy == null) return;
            api->BufferDestroy(id);
        }

        internal static void ResetBuffers()
        {
            System.Threading.Interlocked.Increment(ref s_BufferResetEpoch);
            var api = s_Api;
            if (api == null || api->ResetBuffers == null) return;
            api->ResetBuffers();
        }

        internal static void Install(void* table)
        {
            if (table == null) return;
            var api = (ParticleMeshApi*)table;
            if (api->Version != ParticleMeshApi.CurrentVersion)
                throw new InvalidOperationException($"native particle mesh API version {api->Version}, managed expects {ParticleMeshApi.CurrentVersion}");
            CheckSize("build config", api->BuildConfigSize, Unsafe.SizeOf<NativeParticleBuildConfig>());
            CheckSize("outputs", api->OutputsSize, Unsafe.SizeOf<NativeParticleMeshOutputs>());
            CheckSize("result", api->ResultSize, Unsafe.SizeOf<NativeParticleMeshResult>());
            CheckSize("gradient", api->GradientSize, Unsafe.SizeOf<NativeParticleGradient>());
            CheckSize("source mesh", api->SourceMeshSize, Unsafe.SizeOf<NativeSourceMesh>());
            CheckSize("trail config", api->TrailConfigSize, Unsafe.SizeOf<NativeTrailBuildConfig>());
            CheckSize("trail input", api->TrailInputSize, Unsafe.SizeOf<NativeTrailInput>());
            s_Api = api;
        }

        static void CheckSize(string label, uint nativeSize, int managedSize)
        {
            if (nativeSize != (uint)managedSize)
                throw new InvalidOperationException($"native particle mesh {label} size {nativeSize}, managed size is {managedSize}");
        }

        static T[] Ensure<T>(ref T[] buf, int required, int minCap = 16)
        {
            if (buf == null)
                buf = new T[Math.Max(required, minCap)];
            else if (buf.Length < required)
                Array.Resize(ref buf, Math.Max(required, buf.Length * 2));
            return buf;
        }

        internal static NativeParticleGradient[] EnsureGradients(int required) =>
            Ensure(ref t_Gradients, required, MeshGradientSlots);

        internal static GradientColorKey[] EnsureColorKeys(int required) =>
            Ensure(ref t_ColorKeys, required, 32);

        internal static GradientAlphaKey[] EnsureAlphaKeys(int required) =>
            Ensure(ref t_AlphaKeys, required, 32);

        internal static Vector4[] EnsureSpriteRects(int required) =>
            Ensure(ref t_SpriteRects, required, 16);

        internal static byte[] EnsureStreamIds(int required) =>
            Ensure(ref t_StreamIds, required, 32);

        internal static void PackSingleGradient(
            Gradient g,
            ref GradientColorKey[] colorKeys, ref int ckCount,
            ref GradientAlphaKey[] alphaKeys, ref int akCount,
            out uint colorOffset, out uint colorCount,
            out uint alphaOffset, out uint alphaCount,
            out byte gradMode, out byte linear)
        {
            if (g == null)
            {
                colorOffset = 0; colorCount = 0;
                alphaOffset = 0; alphaCount = 0;
                gradMode = 0; linear = 0;
                return;
            }
            gradMode = (byte)g.mode;
            linear = g.colorSpace == ColorSpace.Linear ? (byte)1 : (byte)0;
            int cc = g.ColorKeyCount;
            colorOffset = (uint)ckCount;
            colorCount = (uint)cc;
            if (cc > 0)
            {
                colorKeys = Ensure(ref t_ColorKeys, ckCount + cc, 32);
                for (int i = 0; i < cc; i++)
                    colorKeys[ckCount++] = g.ColorKeyAt(i);
            }
            int ac = g.AlphaKeyCount;
            alphaOffset = (uint)akCount;
            alphaCount = (uint)ac;
            if (ac > 0)
            {
                alphaKeys = Ensure(ref t_AlphaKeys, akCount + ac, 32);
                for (int i = 0; i < ac; i++)
                    alphaKeys[akCount++] = g.AlphaKeyAt(i);
            }
        }

        internal static void PackMinMaxGradient(
            in ParticleSystem.MinMaxGradient src,
            ref NativeParticleGradient dst,
            ref GradientColorKey[] colorKeys, ref int ckCount,
            ref GradientAlphaKey[] alphaKeys, ref int akCount)
        {
            dst.Mode = (byte)src.m_Mode;
            dst.ColorMin = src.m_ColorMin;
            dst.ColorMax = src.m_ColorMax;
            dst.MaxColorOffset = 0; dst.MaxColorCount = 0;
            dst.MaxAlphaOffset = 0; dst.MaxAlphaCount = 0;
            dst.MinColorOffset = 0; dst.MinColorCount = 0;
            dst.MinAlphaOffset = 0; dst.MinAlphaCount = 0;
            dst.MaxGradMode = 0; dst.MinGradMode = 0;
            dst.MaxLinear = 0; dst.MinLinear = 0;
            if (src.m_Mode == ParticleSystemGradientMode.Gradient || src.m_Mode == ParticleSystemGradientMode.TwoGradients || src.m_Mode == ParticleSystemGradientMode.RandomColor)
            {
                PackSingleGradient(src.m_GradientMax, ref colorKeys, ref ckCount, ref alphaKeys, ref akCount,
                    out dst.MaxColorOffset, out dst.MaxColorCount, out dst.MaxAlphaOffset, out dst.MaxAlphaCount,
                    out dst.MaxGradMode, out dst.MaxLinear);
            }
            if (src.m_Mode == ParticleSystemGradientMode.TwoGradients)
            {
                PackSingleGradient(src.m_GradientMin, ref colorKeys, ref ckCount, ref alphaKeys, ref akCount,
                    out dst.MinColorOffset, out dst.MinColorCount, out dst.MinAlphaOffset, out dst.MinAlphaCount,
                    out dst.MinGradMode, out dst.MinLinear);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static NativeParticleView PackView(in ParticleSystemRenderer.View view) => new NativeParticleView
        {
            Position = view.Position,
            Orthographic = view.Orthographic ? 1u : 0u,
            Right = view.Right,
            OrthographicSize = view.OrthographicSize,
            Up = view.Up,
            TanHalfFov = view.TanHalfFov,
            Forward = view.Forward,
            Aspect = view.Aspect,
            Velocity = view.Velocity,
        };

        internal static bool TryPackParticleStreams(
            List<ParticleSystemVertexStream> streams,
            bool meshUv1,
            out byte[] streamIds,
            out int streamCount,
            out bool fastDefaultUv,
            out bool needNextUv,
            out bool needCustom1,
            out bool needCustom2)
        {
            streamIds = null;
            streamCount = 0;
            fastDefaultUv = false;
            needNextUv = false;
            needCustom1 = false;
            needCustom2 = false;
            if (streams == null || streams.Count > byte.MaxValue) return false;
            streamCount = streams.Count;
            streamIds = EnsureStreamIds(streamCount);
            int floatStreamCount = 0;
            bool onlySingleUv = true;
            for (int i = 0; i < streamCount; i++)
            {
                var s = streams[i];
                int si = (int)s;
                if (si < 0 || si > (int)ParticleSystemVertexStream.MeshAxisOfRotation)
                    throw new NotSupportedException($"Unbound: {s} is not supported in particle vertex streams.");
                streamIds[i] = (byte)si;
                if (s == ParticleSystemVertexStream.Position || s == ParticleSystemVertexStream.Normal
                    || s == ParticleSystemVertexStream.Tangent || s == ParticleSystemVertexStream.Color)
                    continue;
                floatStreamCount++;
                if (s != ParticleSystemVertexStream.UV || floatStreamCount > 1)
                    onlySingleUv = false;
                if (s == ParticleSystemVertexStream.UV2) needNextUv = true;
                else if (s >= ParticleSystemVertexStream.Custom1X && s <= ParticleSystemVertexStream.Custom1XYZW) needCustom1 = true;
                else if (s >= ParticleSystemVertexStream.Custom2X && s <= ParticleSystemVertexStream.Custom2XYZW) needCustom2 = true;
            }
            fastDefaultUv = onlySingleUv && !meshUv1;
            return true;
        }

        internal static bool TryPackTrailStreams(
            List<ParticleSystemVertexStream> streams,
            out byte[] streamIds,
            out int streamCount,
            out bool fastDefaultUv)
        {
            streamIds = null;
            streamCount = 0;
            fastDefaultUv = false;
            if (streams == null || streams.Count > byte.MaxValue) return false;
            streamCount = streams.Count;
            streamIds = EnsureStreamIds(streamCount);
            int floatStreamCount = 0;
            bool onlySingleUv = true;
            for (int i = 0; i < streamCount; i++)
            {
                var s = streams[i];
                switch (s)
                {
                    case ParticleSystemVertexStream.Position:
                    case ParticleSystemVertexStream.Normal:
                    case ParticleSystemVertexStream.Tangent:
                    case ParticleSystemVertexStream.Color:
                        streamIds[i] = (byte)s;
                        break;
                    case ParticleSystemVertexStream.UV:
                        streamIds[i] = (byte)s;
                        floatStreamCount++;
                        if (floatStreamCount > 1) onlySingleUv = false;
                        break;
                    case ParticleSystemVertexStream.NextTrailCenter:
                    case ParticleSystemVertexStream.PreviousTrailCenter:
                    case ParticleSystemVertexStream.PercentageAlongTrail:
                    case ParticleSystemVertexStream.TrailWidth:
                    case ParticleSystemVertexStream.ColorPackedAsTwoFloats:
                        streamIds[i] = (byte)s;
                        floatStreamCount++;
                        onlySingleUv = false;
                        break;
                    default:
                        throw new NotSupportedException($"Unbound: {s} is not supported in trail vertex streams.");
                }
            }
            fastDefaultUv = onlySingleUv;
            return true;
        }

        static uint ComputeVertexCapacity(
            Vector3[] positions, Vector3[] normals, Vector4[] tangents, Color32[] colors,
            Vector4[] uv0, Vector4[] uv1, Vector4[] uv2, Vector4[] uv3,
            Vector4[] uv4, Vector4[] uv5, Vector4[] uv6, Vector4[] uv7)
        {
            if (positions == null) return 0u;
            int cap = positions.Length;
            if (normals != null && normals.Length < cap) cap = normals.Length;
            if (tangents != null && tangents.Length < cap) cap = tangents.Length;
            if (colors != null && colors.Length < cap) cap = colors.Length;
            if (uv0 != null && uv0.Length < cap) cap = uv0.Length;
            if (uv1 != null && uv1.Length < cap) cap = uv1.Length;
            if (uv2 != null && uv2.Length < cap) cap = uv2.Length;
            if (uv3 != null && uv3.Length < cap) cap = uv3.Length;
            if (uv4 != null && uv4.Length < cap) cap = uv4.Length;
            if (uv5 != null && uv5.Length < cap) cap = uv5.Length;
            if (uv6 != null && uv6.Length < cap) cap = uv6.Length;
            if (uv7 != null && uv7.Length < cap) cap = uv7.Length;
            return (uint)cap;
        }

        static uint ComputeParticleCapacity(
            int[] particleFirst, int[] particleFirstIndex, Vector3[] particleCentres, Matrix4x4[] particleTransforms)
        {
            int cap = int.MaxValue;
            if (particleFirst != null && particleFirst.Length < cap) cap = particleFirst.Length;
            if (particleFirstIndex != null && particleFirstIndex.Length < cap) cap = particleFirstIndex.Length;
            if (particleCentres != null && particleCentres.Length < cap) cap = particleCentres.Length;
            if (particleTransforms != null && particleTransforms.Length < cap) cap = particleTransforms.Length;
            return cap == int.MaxValue ? 0u : (uint)cap;
        }

        static bool ValidateParticleBuildInputs(
            ParticleSystem.Particle[] particles,
            int count,
            in NativeParticleBuildConfig config,
            NativeParticleCurve[] curves,
            NativeParticleKeyframe[] keys,
            int keyCount,
            NativeParticleGradient[] gradients,
            GradientColorKey[] colorKeys,
            int colorKeyCount,
            GradientAlphaKey[] alphaKeys,
            int alphaKeyCount,
            Vector4[] spriteRects,
            int spriteRectCount,
            byte[] streamIds)
        {
            if (particles == null || count <= 0 || count > particles.Length) return false;
            if (curves == null || curves.Length < MeshCurveSlots) return false;
            if (gradients == null || gradients.Length < MeshGradientSlots) return false;
            if (keyCount < 0 || (keyCount > 0 && (keys == null || keyCount > keys.Length))) return false;
            if (colorKeyCount < 0 || (colorKeyCount > 0 && (colorKeys == null || colorKeyCount > colorKeys.Length))) return false;
            if (alphaKeyCount < 0 || (alphaKeyCount > 0 && (alphaKeys == null || alphaKeyCount > alphaKeys.Length))) return false;
            if (spriteRectCount < 0 || (spriteRectCount > 0 && (spriteRects == null || spriteRectCount > spriteRects.Length))) return false;
            if (config.StreamCount > 0 && (streamIds == null || streamIds.Length < config.StreamCount)) return false;
            return true;
        }

        internal static bool TrySortParticles(
            ParticleSystem.Particle[] particles,
            int count,
            ParticleSystemSortMode sortMode,
            in Matrix4x4 toWorld,
            in ParticleSystemRenderer.View view,
            int[] outOrder,
            out int drawnCount)
        {
            drawnCount = 0;
            if (!Enabled || s_Api->SortParticles == null) return false;
            if (count == 0) return true;
            if (count < 0 || particles == null || count > particles.Length || outOrder == null || outOrder.Length < count)
                return false;
            var m = toWorld;
            var nv = PackView(in view);
            fixed (ParticleSystem.Particle* pPtr = particles)
            fixed (int* oPtr = outOrder)
            {
                drawnCount = (int)s_Api->SortParticles(pPtr, (uint)count, (byte)sortMode, (float*)&m, &nv, oPtr, (uint)outOrder.Length);
            }
            return true;
        }

        internal static bool TryBuildQuads(
            ParticleSystem.Particle[] particles,
            int count,
            in NativeParticleBuildConfig config,
            NativeParticleCurve[] curves,
            NativeParticleKeyframe[] keys,
            int keyCount,
            NativeParticleGradient[] gradients,
            GradientColorKey[] colorKeys,
            int colorKeyCount,
            GradientAlphaKey[] alphaKeys,
            int alphaKeyCount,
            Vector4[] spriteRects,
            int spriteRectCount,
            byte[] streamIds,
            Vector4[] custom1,
            Vector4[] custom2,
            Vector3[] positions,
            Vector3[] normals,
            Vector4[] tangents,
            Color32[] colors,
            Vector4[] uv0, Vector4[] uv1, Vector4[] uv2, Vector4[] uv3,
            Vector4[] uv4, Vector4[] uv5, Vector4[] uv6, Vector4[] uv7,
            int[] indices,
            int[] particleFirst,
            int[] particleFirstIndex,
            Vector3[] particleCentres,
            out NativeParticleMeshResult result)
        {
            result = default;
            if (!Enabled || s_Api->BuildQuads == null) return false;
            if (!ValidateParticleBuildInputs(particles, count, in config, curves, keys, keyCount,
                gradients, colorKeys, colorKeyCount, alphaKeys, alphaKeyCount, spriteRects, spriteRectCount, streamIds))
                return false;
            var cfg = config;
            fixed (ParticleSystem.Particle* pPtr = particles)
            fixed (NativeParticleCurve* cPtr = curves)
            fixed (NativeParticleKeyframe* kPtr = keyCount > 0 ? keys : null)
            fixed (NativeParticleGradient* gPtr = gradients)
            fixed (GradientColorKey* ckPtr = colorKeyCount > 0 ? colorKeys : null)
            fixed (GradientAlphaKey* akPtr = alphaKeyCount > 0 ? alphaKeys : null)
            fixed (Vector4* srPtr = spriteRectCount > 0 ? spriteRects : null)
            fixed (byte* stPtr = streamIds)
            fixed (Vector4* c1Ptr = custom1)
            fixed (Vector4* c2Ptr = custom2)
            fixed (Vector3* posPtr = positions)
            fixed (Vector3* nrmPtr = normals)
            fixed (Vector4* tanPtr = tangents)
            fixed (Color32* colPtr = colors)
            fixed (Vector4* u0Ptr = uv0)
            fixed (Vector4* u1Ptr = uv1)
            fixed (Vector4* u2Ptr = uv2)
            fixed (Vector4* u3Ptr = uv3)
            fixed (Vector4* u4Ptr = uv4)
            fixed (Vector4* u5Ptr = uv5)
            fixed (Vector4* u6Ptr = uv6)
            fixed (Vector4* u7Ptr = uv7)
            fixed (int* idxPtr = indices)
            fixed (int* pfPtr = particleFirst)
            fixed (int* pfiPtr = particleFirstIndex)
            fixed (Vector3* pcPtr = particleCentres)
            {
                var outs = new NativeParticleMeshOutputs
                {
                    Positions = posPtr,
                    Normals = nrmPtr,
                    Tangents = tanPtr,
                    Colors = colPtr,
                    Uv0 = u0Ptr,
                    Uv1 = u1Ptr,
                    Uv2 = u2Ptr,
                    Uv3 = u3Ptr,
                    Uv4 = u4Ptr,
                    Uv5 = u5Ptr,
                    Uv6 = u6Ptr,
                    Uv7 = u7Ptr,
                    Indices = idxPtr,
                    VertexCapacity = ComputeVertexCapacity(positions, normals, tangents, colors,
                        uv0, uv1, uv2, uv3, uv4, uv5, uv6, uv7),
                    IndexCapacity = indices != null ? (uint)indices.Length : 0u,
                    ParticleFirst = pfPtr,
                    ParticleFirstIndex = pfiPtr,
                    ParticleCentres = pcPtr,
                    ParticleTransforms = null,
                    ParticleCapacity = ComputeParticleCapacity(particleFirst, particleFirstIndex, particleCentres, null),
                };
                NativeParticleMeshResult res = default;
                uint ok = s_Api->BuildQuads(
                    pPtr, (uint)count, &cfg,
                    cPtr, MeshCurveSlots, kPtr, (uint)keyCount,
                    gPtr, MeshGradientSlots, ckPtr, (uint)colorKeyCount, akPtr, (uint)alphaKeyCount,
                    srPtr, (uint)spriteRectCount, stPtr,
                    c1Ptr, custom1 != null ? (uint)custom1.Length : 0u,
                    c2Ptr, custom2 != null ? (uint)custom2.Length : 0u,
                    &outs, &res);
                result = res;
                return ok != 0;
            }
        }

        /// <summary>Counts total triangle indices across a mesh's submeshes and detects non-zero baseVertex.</summary>
        internal static int CountTriangleIndices(Mesh mesh, out bool singleFlatSubmesh)
        {
            var subs = mesh.m_SubMeshes;
            int subCount = subs.Count;
            if (subCount == 1 && subs[0].Topology == MeshTopology.Triangles && subs[0].BaseVertex == 0)
            {
                singleFlatSubmesh = true;
                return subs[0].Indices.Length;
            }
            singleFlatSubmesh = false;
            int total = 0;
            for (int i = 0; i < subCount; i++)
            {
                var s = subs[i];
                if (s.Topology == MeshTopology.Triangles) total += s.Indices.Length;
            }
            return total;
        }

        internal static void FlattenTriangleIndices(Mesh mesh, int[] dst, ref int dstOffset)
        {
            var subs = mesh.m_SubMeshes;
            for (int i = 0; i < subs.Count; i++)
            {
                var s = subs[i];
                if (s.Topology != MeshTopology.Triangles) continue;
                var src = s.Indices;
                int bv = s.BaseVertex;
                if (bv == 0)
                {
                    Array.Copy(src, 0, dst, dstOffset, src.Length);
                    dstOffset += src.Length;
                }
                else
                {
                    for (int k = 0; k < src.Length; k++)
                        dst[dstOffset++] = bv + src[k];
                }
            }
        }

        internal static bool TryBuildMeshes(
            ParticleSystem.Particle[] particles,
            int count,
            in NativeParticleBuildConfig config,
            NativeParticleCurve[] curves,
            NativeParticleKeyframe[] keys,
            int keyCount,
            NativeParticleGradient[] gradients,
            GradientColorKey[] colorKeys,
            int colorKeyCount,
            GradientAlphaKey[] alphaKeys,
            int alphaKeyCount,
            Vector4[] spriteRects,
            int spriteRectCount,
            byte[] streamIds,
            Vector4[] custom1,
            Vector4[] custom2,
            List<Mesh> liveMeshes,
            Vector3[] positions,
            Vector3[] normals,
            Vector4[] tangents,
            Color32[] colors,
            Vector4[] uv0, Vector4[] uv1, Vector4[] uv2, Vector4[] uv3,
            Vector4[] uv4, Vector4[] uv5, Vector4[] uv6, Vector4[] uv7,
            int[] indices,
            int[] particleFirst,
            int[] particleFirstIndex,
            Vector3[] particleCentres,
            Matrix4x4[] particleTransforms,
            out NativeParticleMeshResult result) =>
            TryBuildMeshesCore(
                0UL, 0, 0, 0,
                particles, count, in config, curves, keys, keyCount, gradients, colorKeys, colorKeyCount,
                alphaKeys, alphaKeyCount, spriteRects, spriteRectCount, streamIds, custom1, custom2,
                liveMeshes, positions, normals, tangents, colors,
                uv0, uv1, uv2, uv3, uv4, uv5, uv6, uv7,
                indices, particleFirst, particleFirstIndex, particleCentres, particleTransforms,
                out result);

        internal static bool TryBuildMeshesNative(
            ulong bufferId,
            int neededVerts,
            int neededIndices,
            byte uvChannelMask,
            ParticleSystem.Particle[] particles,
            int count,
            in NativeParticleBuildConfig config,
            NativeParticleCurve[] curves,
            NativeParticleKeyframe[] keys,
            int keyCount,
            NativeParticleGradient[] gradients,
            GradientColorKey[] colorKeys,
            int colorKeyCount,
            GradientAlphaKey[] alphaKeys,
            int alphaKeyCount,
            Vector4[] spriteRects,
            int spriteRectCount,
            byte[] streamIds,
            Vector4[] custom1,
            Vector4[] custom2,
            List<Mesh> liveMeshes,
            out NativeParticleMeshResult result)
        {
            if (bufferId == 0 || neededVerts < 0 || neededIndices < 0)
            {
                result = default;
                return false;
            }
            return TryBuildMeshesCore(
                bufferId, neededVerts, neededIndices, uvChannelMask,
                particles, count, in config, curves, keys, keyCount, gradients, colorKeys, colorKeyCount,
                alphaKeys, alphaKeyCount, spriteRects, spriteRectCount, streamIds, custom1, custom2,
                liveMeshes, null, null, null, null,
                null, null, null, null, null, null, null, null,
                null, null, null, null, null,
                out result);
        }

        static bool TryBuildMeshesCore(
            ulong bufferId,
            int neededVerts,
            int neededIndices,
            byte uvChannelMask,
            ParticleSystem.Particle[] particles,
            int count,
            in NativeParticleBuildConfig config,
            NativeParticleCurve[] curves,
            NativeParticleKeyframe[] keys,
            int keyCount,
            NativeParticleGradient[] gradients,
            GradientColorKey[] colorKeys,
            int colorKeyCount,
            GradientAlphaKey[] alphaKeys,
            int alphaKeyCount,
            Vector4[] spriteRects,
            int spriteRectCount,
            byte[] streamIds,
            Vector4[] custom1,
            Vector4[] custom2,
            List<Mesh> liveMeshes,
            Vector3[] positions,
            Vector3[] normals,
            Vector4[] tangents,
            Color32[] colors,
            Vector4[] uv0, Vector4[] uv1, Vector4[] uv2, Vector4[] uv3,
            Vector4[] uv4, Vector4[] uv5, Vector4[] uv6, Vector4[] uv7,
            int[] indices,
            int[] particleFirst,
            int[] particleFirstIndex,
            Vector3[] particleCentres,
            Matrix4x4[] particleTransforms,
            out NativeParticleMeshResult result)
        {
            result = default;
            if (bufferId != 0)
            {
                if (!HasNativeBuffers || s_Api->BuildMeshesNative == null) return false;
            }
            else if (!Enabled || s_Api->BuildMeshes == null)
            {
                return false;
            }
            if (liveMeshes == null || liveMeshes.Count == 0) return false;
            if (!ValidateParticleBuildInputs(particles, count, in config, curves, keys, keyCount,
                gradients, colorKeys, colorKeyCount, alphaKeys, alphaKeyCount, spriteRects, spriteRectCount, streamIds))
                return false;

            var cfg = config;
            int meshCount = liveMeshes.Count;

            if (meshCount == 1)
            {
                // Fast zero-copy path for the common 1-mesh case: pin the source mesh arrays directly.
                var m = liveMeshes[0];
                m.EnsureModelLoaded();
                int idxCount = CountTriangleIndices(m, out bool singleFlat);
                int[] srcIndices;
                if (singleFlat)
                    srcIndices = m.m_SubMeshes[0].Indices;
                else
                {
                    srcIndices = Ensure(ref t_FlatMeshIndices, idxCount, 64);
                    int off = 0;
                    FlattenTriangleIndices(m, srcIndices, ref off);
                }
                var smVerts = m.m_Vertices;
                var smNorms = m.m_Normals;
                var smTans = m.m_Tangents;
                var smCols = m.m_Colors;
                var smUv0 = m.m_UVs[0];
                var smUv1 = m.m_UVs[1];
                var smUv2 = m.m_UVs[2];
                var smUv3 = m.m_UVs[3];
                var bsize = m.bounds.size;

                fixed (Vector3* svPtr = smVerts)
                fixed (Vector3* snPtr = smNorms)
                fixed (Vector4* stnPtr = smTans)
                fixed (Color32* scPtr = smCols)
                fixed (Vector4* su0Ptr = smUv0)
                fixed (Vector4* su1Ptr = smUv1)
                fixed (Vector4* su2Ptr = smUv2)
                fixed (Vector4* su3Ptr = smUv3)
                fixed (int* siPtr = srcIndices)
                {
                    var sm = new NativeSourceMesh
                    {
                        Vertices = svPtr,
                        Normals = snPtr,
                        Tangents = stnPtr,
                        Colors = scPtr,
                        Uv0 = su0Ptr,
                        Uv1 = su1Ptr,
                        Uv2 = su2Ptr,
                        Uv3 = su3Ptr,
                        UvLen0 = smUv0 != null ? (uint)smUv0.Length : 0u,
                        UvLen1 = smUv1 != null ? (uint)smUv1.Length : 0u,
                        UvLen2 = smUv2 != null ? (uint)smUv2.Length : 0u,
                        UvLen3 = smUv3 != null ? (uint)smUv3.Length : 0u,
                        Indices = siPtr,
                        VertexCount = smVerts != null ? (uint)smVerts.Length : 0u,
                        NormalCount = smNorms != null ? (uint)smNorms.Length : 0u,
                        TangentCount = smTans != null ? (uint)smTans.Length : 0u,
                        ColorCount = smCols != null ? (uint)smCols.Length : 0u,
                        IndexCount = (uint)idxCount,
                        BoundsSize = bsize,
                    };
                    if (bufferId != 0)
                    {
                        return InvokeBuildMeshesNative(
                            bufferId, neededVerts, neededIndices, uvChannelMask,
                            particles, count, in cfg, curves, keys, keyCount, gradients, colorKeys, colorKeyCount,
                            alphaKeys, alphaKeyCount, spriteRects, spriteRectCount, streamIds, custom1, custom2,
                            &sm, 1u, out result);
                    }
                    return InvokeBuildMeshes(
                        particles, count, in cfg, curves, keys, keyCount, gradients, colorKeys, colorKeyCount,
                        alphaKeys, alphaKeyCount, spriteRects, spriteRectCount, streamIds, custom1, custom2,
                        &sm, 1u,
                        positions, normals, tangents, colors,
                        uv0, uv1, uv2, uv3, uv4, uv5, uv6, uv7,
                        indices, particleFirst, particleFirstIndex, particleCentres, particleTransforms,
                        out result);
                }
            }

            // Multi-mesh path: pack the N small source meshes into flat reusable thread-local arrays once.
            long totalV = 0, totalN = 0, totalT = 0, totalC = 0, totalU0 = 0, totalU1 = 0, totalU2 = 0, totalU3 = 0, totalI = 0;
            for (int mi = 0; mi < meshCount; mi++)
            {
                var m = liveMeshes[mi];
                m.EnsureModelLoaded();
                totalV += m.m_Vertices.Length;
                if (m.m_Normals != null) totalN += m.m_Normals.Length;
                if (m.m_Tangents != null) totalT += m.m_Tangents.Length;
                if (m.m_Colors != null) totalC += m.m_Colors.Length;
                if (m.m_UVs[0] != null) totalU0 += m.m_UVs[0].Length;
                if (m.m_UVs[1] != null) totalU1 += m.m_UVs[1].Length;
                if (m.m_UVs[2] != null) totalU2 += m.m_UVs[2].Length;
                if (m.m_UVs[3] != null) totalU3 += m.m_UVs[3].Length;
                if (m.m_Vertices.Length > 0) totalI += CountTriangleIndices(m, out _);
            }
            if (totalV > Array.MaxLength || totalN > Array.MaxLength || totalT > Array.MaxLength
                || totalC > Array.MaxLength || totalU0 > Array.MaxLength || totalU1 > Array.MaxLength
                || totalU2 > Array.MaxLength || totalU3 > Array.MaxLength || totalI > Array.MaxLength)
                return false;
            var pv = Ensure(ref t_PackMeshVerts, Math.Max((int)totalV, 1), 64);
            var pn = totalN > 0 ? Ensure(ref t_PackMeshNormals, (int)totalN, 64) : null;
            var pt = totalT > 0 ? Ensure(ref t_PackMeshTangents, (int)totalT, 64) : null;
            var pc = totalC > 0 ? Ensure(ref t_PackMeshColors, (int)totalC, 64) : null;
            var pu0 = totalU0 > 0 ? Ensure(ref t_PackMeshUv0, (int)totalU0, 64) : null;
            var pu1 = totalU1 > 0 ? Ensure(ref t_PackMeshUv1, (int)totalU1, 64) : null;
            var pu2 = totalU2 > 0 ? Ensure(ref t_PackMeshUv2, (int)totalU2, 64) : null;
            var pu3 = totalU3 > 0 ? Ensure(ref t_PackMeshUv3, (int)totalU3, 64) : null;
            var pi = Ensure(ref t_FlatMeshIndices, Math.Max((int)totalI, 1), 64);
            var descs = Ensure(ref t_SourceMeshes, meshCount, 8);

            fixed (Vector3* svBase = pv)
            fixed (Vector3* snBase = pn)
            fixed (Vector4* stBase = pt)
            fixed (Color32* scBase = pc)
            fixed (Vector4* su0Base = pu0)
            fixed (Vector4* su1Base = pu1)
            fixed (Vector4* su2Base = pu2)
            fixed (Vector4* su3Base = pu3)
            fixed (int* siBase = pi)
            fixed (NativeSourceMesh* descPtr = descs)
            {
                int ov = 0, on = 0, ot = 0, oc = 0, ou0 = 0, ou1 = 0, ou2 = 0, ou3 = 0, oi = 0;
                for (int mi = 0; mi < meshCount; mi++)
                {
                    var m = liveMeshes[mi];
                    int vl = m.m_Vertices.Length;
                    Array.Copy(m.m_Vertices, 0, pv, ov, vl);
                    int nl = m.m_Normals != null ? m.m_Normals.Length : 0;
                    if (nl > 0) Array.Copy(m.m_Normals, 0, pn, on, nl);
                    int tl = m.m_Tangents != null ? m.m_Tangents.Length : 0;
                    if (tl > 0) Array.Copy(m.m_Tangents, 0, pt, ot, tl);
                    int cl = m.m_Colors != null ? m.m_Colors.Length : 0;
                    if (cl > 0) Array.Copy(m.m_Colors, 0, pc, oc, cl);
                    int u0l = m.m_UVs[0] != null ? m.m_UVs[0].Length : 0;
                    if (u0l > 0) Array.Copy(m.m_UVs[0], 0, pu0, ou0, u0l);
                    int u1l = m.m_UVs[1] != null ? m.m_UVs[1].Length : 0;
                    if (u1l > 0) Array.Copy(m.m_UVs[1], 0, pu1, ou1, u1l);
                    int u2l = m.m_UVs[2] != null ? m.m_UVs[2].Length : 0;
                    if (u2l > 0) Array.Copy(m.m_UVs[2], 0, pu2, ou2, u2l);
                    int u3l = m.m_UVs[3] != null ? m.m_UVs[3].Length : 0;
                    if (u3l > 0) Array.Copy(m.m_UVs[3], 0, pu3, ou3, u3l);
                    int idxStart = oi;
                    if (vl > 0) FlattenTriangleIndices(m, pi, ref oi);
                    int il = oi - idxStart;

                    descPtr[mi] = new NativeSourceMesh
                    {
                        Vertices = vl > 0 ? svBase + ov : null,
                        Normals = nl > 0 ? snBase + on : null,
                        Tangents = tl > 0 ? stBase + ot : null,
                        Colors = cl > 0 ? scBase + oc : null,
                        Uv0 = u0l > 0 ? su0Base + ou0 : null,
                        Uv1 = u1l > 0 ? su1Base + ou1 : null,
                        Uv2 = u2l > 0 ? su2Base + ou2 : null,
                        Uv3 = u3l > 0 ? su3Base + ou3 : null,
                        UvLen0 = (uint)u0l,
                        UvLen1 = (uint)u1l,
                        UvLen2 = (uint)u2l,
                        UvLen3 = (uint)u3l,
                        Indices = il > 0 ? siBase + idxStart : null,
                        VertexCount = (uint)vl,
                        NormalCount = (uint)nl,
                        TangentCount = (uint)tl,
                        ColorCount = (uint)cl,
                        IndexCount = (uint)il,
                        BoundsSize = m.bounds.size,
                    };
                    ov += vl; on += nl; ot += tl; oc += cl;
                    ou0 += u0l; ou1 += u1l; ou2 += u2l; ou3 += u3l;
                }

                if (bufferId != 0)
                {
                    return InvokeBuildMeshesNative(
                        bufferId, neededVerts, neededIndices, uvChannelMask,
                        particles, count, in cfg, curves, keys, keyCount, gradients, colorKeys, colorKeyCount,
                        alphaKeys, alphaKeyCount, spriteRects, spriteRectCount, streamIds, custom1, custom2,
                        descPtr, (uint)meshCount, out result);
                }
                return InvokeBuildMeshes(
                    particles, count, in cfg, curves, keys, keyCount, gradients, colorKeys, colorKeyCount,
                    alphaKeys, alphaKeyCount, spriteRects, spriteRectCount, streamIds, custom1, custom2,
                    descPtr, (uint)meshCount,
                    positions, normals, tangents, colors,
                    uv0, uv1, uv2, uv3, uv4, uv5, uv6, uv7,
                    indices, particleFirst, particleFirstIndex, particleCentres, particleTransforms,
                    out result);
            }
        }

        static bool InvokeBuildMeshes(
            ParticleSystem.Particle[] particles,
            int count,
            in NativeParticleBuildConfig config,
            NativeParticleCurve[] curves,
            NativeParticleKeyframe[] keys,
            int keyCount,
            NativeParticleGradient[] gradients,
            GradientColorKey[] colorKeys,
            int colorKeyCount,
            GradientAlphaKey[] alphaKeys,
            int alphaKeyCount,
            Vector4[] spriteRects,
            int spriteRectCount,
            byte[] streamIds,
            Vector4[] custom1,
            Vector4[] custom2,
            NativeSourceMesh* sourceMeshes,
            uint sourceMeshCount,
            Vector3[] positions,
            Vector3[] normals,
            Vector4[] tangents,
            Color32[] colors,
            Vector4[] uv0, Vector4[] uv1, Vector4[] uv2, Vector4[] uv3,
            Vector4[] uv4, Vector4[] uv5, Vector4[] uv6, Vector4[] uv7,
            int[] indices,
            int[] particleFirst,
            int[] particleFirstIndex,
            Vector3[] particleCentres,
            Matrix4x4[] particleTransforms,
            out NativeParticleMeshResult result)
        {
            var cfg = config;
            fixed (ParticleSystem.Particle* pPtr = particles)
            fixed (NativeParticleCurve* cPtr = curves)
            fixed (NativeParticleKeyframe* kPtr = keyCount > 0 ? keys : null)
            fixed (NativeParticleGradient* gPtr = gradients)
            fixed (GradientColorKey* ckPtr = colorKeyCount > 0 ? colorKeys : null)
            fixed (GradientAlphaKey* akPtr = alphaKeyCount > 0 ? alphaKeys : null)
            fixed (Vector4* srPtr = spriteRectCount > 0 ? spriteRects : null)
            fixed (byte* stPtr = streamIds)
            fixed (Vector4* c1Ptr = custom1)
            fixed (Vector4* c2Ptr = custom2)
            fixed (Vector3* posPtr = positions)
            fixed (Vector3* nrmPtr = normals)
            fixed (Vector4* tanPtr = tangents)
            fixed (Color32* colPtr = colors)
            fixed (Vector4* u0Ptr = uv0)
            fixed (Vector4* u1Ptr = uv1)
            fixed (Vector4* u2Ptr = uv2)
            fixed (Vector4* u3Ptr = uv3)
            fixed (Vector4* u4Ptr = uv4)
            fixed (Vector4* u5Ptr = uv5)
            fixed (Vector4* u6Ptr = uv6)
            fixed (Vector4* u7Ptr = uv7)
            fixed (int* idxPtr = indices)
            fixed (int* pfPtr = particleFirst)
            fixed (int* pfiPtr = particleFirstIndex)
            fixed (Vector3* pcPtr = particleCentres)
            fixed (Matrix4x4* ptPtr = particleTransforms)
            {
                var outs = new NativeParticleMeshOutputs
                {
                    Positions = posPtr,
                    Normals = nrmPtr,
                    Tangents = tanPtr,
                    Colors = colPtr,
                    Uv0 = u0Ptr,
                    Uv1 = u1Ptr,
                    Uv2 = u2Ptr,
                    Uv3 = u3Ptr,
                    Uv4 = u4Ptr,
                    Uv5 = u5Ptr,
                    Uv6 = u6Ptr,
                    Uv7 = u7Ptr,
                    Indices = idxPtr,
                    VertexCapacity = ComputeVertexCapacity(positions, normals, tangents, colors,
                        uv0, uv1, uv2, uv3, uv4, uv5, uv6, uv7),
                    IndexCapacity = indices != null ? (uint)indices.Length : 0u,
                    ParticleFirst = pfPtr,
                    ParticleFirstIndex = pfiPtr,
                    ParticleCentres = pcPtr,
                    ParticleTransforms = ptPtr,
                    ParticleCapacity = ComputeParticleCapacity(particleFirst, particleFirstIndex, particleCentres, particleTransforms),
                };
                NativeParticleMeshResult res = default;
                uint ok = s_Api->BuildMeshes(
                    pPtr, (uint)count, &cfg,
                    cPtr, MeshCurveSlots, kPtr, (uint)keyCount,
                    gPtr, MeshGradientSlots, ckPtr, (uint)colorKeyCount, akPtr, (uint)alphaKeyCount,
                    srPtr, (uint)spriteRectCount, stPtr,
                    c1Ptr, custom1 != null ? (uint)custom1.Length : 0u,
                    c2Ptr, custom2 != null ? (uint)custom2.Length : 0u,
                    sourceMeshes, sourceMeshCount,
                    &outs, &res);
                result = res;
                return ok != 0;
            }
        }

        internal static bool TryBuildTrails(
            List<ParticleSystem.Trail> drawTrails,
            in NativeTrailBuildConfig config,
            NativeParticleKeyframe[] keys,
            int keyCount,
            GradientColorKey[] colorKeys,
            int colorKeyCount,
            GradientAlphaKey[] alphaKeys,
            int alphaKeyCount,
            byte[] streamIds,
            Vector3[] positions,
            Vector3[] normals,
            Vector4[] tangents,
            Color32[] colors,
            Vector4[] uv0, Vector4[] uv1, Vector4[] uv2, Vector4[] uv3,
            Vector4[] uv4, Vector4[] uv5, Vector4[] uv6, Vector4[] uv7,
            int[] indices,
            out NativeParticleMeshResult result) =>
            TryBuildTrailsCore(
                0UL, 0, 0, 0,
                drawTrails, in config, keys, keyCount, colorKeys, colorKeyCount, alphaKeys, alphaKeyCount,
                streamIds, positions, normals, tangents, colors,
                uv0, uv1, uv2, uv3, uv4, uv5, uv6, uv7, indices, out result);

        internal static bool TryBuildTrailsNative(
            ulong bufferId,
            int neededVerts,
            int neededIndices,
            byte uvChannelMask,
            List<ParticleSystem.Trail> drawTrails,
            in NativeTrailBuildConfig config,
            NativeParticleKeyframe[] keys,
            int keyCount,
            GradientColorKey[] colorKeys,
            int colorKeyCount,
            GradientAlphaKey[] alphaKeys,
            int alphaKeyCount,
            byte[] streamIds,
            out NativeParticleMeshResult result)
        {
            if (bufferId == 0 || neededVerts < 0 || neededIndices < 0)
            {
                result = default;
                return false;
            }
            return TryBuildTrailsCore(
                bufferId, neededVerts, neededIndices, uvChannelMask,
                drawTrails, in config, keys, keyCount, colorKeys, colorKeyCount, alphaKeys, alphaKeyCount,
                streamIds, null, null, null, null,
                null, null, null, null, null, null, null, null, null, out result);
        }

        static bool TryBuildTrailsCore(
            ulong bufferId,
            int neededVerts,
            int neededIndices,
            byte uvChannelMask,
            List<ParticleSystem.Trail> drawTrails,
            in NativeTrailBuildConfig config,
            NativeParticleKeyframe[] keys,
            int keyCount,
            GradientColorKey[] colorKeys,
            int colorKeyCount,
            GradientAlphaKey[] alphaKeys,
            int alphaKeyCount,
            byte[] streamIds,
            Vector3[] positions,
            Vector3[] normals,
            Vector4[] tangents,
            Color32[] colors,
            Vector4[] uv0, Vector4[] uv1, Vector4[] uv2, Vector4[] uv3,
            Vector4[] uv4, Vector4[] uv5, Vector4[] uv6, Vector4[] uv7,
            int[] indices,
            out NativeParticleMeshResult result)
        {
            result = default;
            if (bufferId != 0)
            {
                if (!HasNativeBuffers || s_Api->BuildTrailsNative == null) return false;
            }
            else if (!Enabled || s_Api->BuildTrails == null)
            {
                return false;
            }
            if (drawTrails == null) return false;
            if (keyCount < 0 || (keyCount > 0 && (keys == null || keyCount > keys.Length))) return false;
            if (colorKeyCount < 0 || (colorKeyCount > 0 && (colorKeys == null || colorKeyCount > colorKeys.Length))) return false;
            if (alphaKeyCount < 0 || (alphaKeyCount > 0 && (alphaKeys == null || alphaKeyCount > alphaKeys.Length))) return false;
            if (config.StreamCount > 0 && (streamIds == null || streamIds.Length < config.StreamCount)) return false;
            int trailCount = drawTrails.Count;
            if (trailCount == 0) return true;

            long totalPoints = 0;
            long totalRibbon = 0;
            for (int i = 0; i < trailCount; i++)
            {
                var tr = drawTrails[i];
                int pc = tr.Points.Count;
                totalPoints += pc;
                if (tr.Ribbon) totalRibbon += pc;
            }
            if (totalPoints == 0) return true;
            if (totalPoints > Array.MaxLength || totalRibbon > Array.MaxLength) return false;

            var inputs = Ensure(ref t_TrailInputs, trailCount, 16);
            var pts = Ensure(ref t_TrailPoints, (int)totalPoints, 64);
            var times = Ensure(ref t_TrailTimes, (int)totalPoints, 64);
            var rw = totalRibbon > 0 ? Ensure(ref t_RibbonWidths, (int)totalRibbon, 64) : null;
            var rc = totalRibbon > 0 ? Ensure(ref t_RibbonColors, (int)totalRibbon, 64) : null;

            int ptOff = 0;
            int ribOff = 0;
            for (int i = 0; i < trailCount; i++)
            {
                var tr = drawTrails[i];
                int pc = tr.Points.Count;
                uint flags = 0;
                if (tr.Ribbon) flags |= TrailInputRibbon;
                if (tr.Orphan) flags |= TrailInputOrphan;
                inputs[i] = new NativeTrailInput
                {
                    Head = tr.Head,
                    Width = tr.Width,
                    Color = tr.Color,
                    Lifetime = tr.Lifetime,
                    HeadTime = tr.HeadTime,
                    WidthRandom = tr.WidthRandom,
                    ColorRandom = tr.ColorRandom,
                    PointOffset = (uint)ptOff,
                    PointCount = (uint)pc,
                    RibbonOffset = (uint)ribOff,
                    Flags = flags,
                };
                if (pc > 0)
                {
                    CollectionsMarshal.AsSpan(tr.Points).CopyTo(pts.AsSpan(ptOff, pc));
                    CollectionsMarshal.AsSpan(tr.Times).CopyTo(times.AsSpan(ptOff, pc));
                    ptOff += pc;
                    if (tr.Ribbon)
                    {
                        CollectionsMarshal.AsSpan(tr.Widths).CopyTo(rw.AsSpan(ribOff, pc));
                        CollectionsMarshal.AsSpan(tr.Colors).CopyTo(rc.AsSpan(ribOff, pc));
                        ribOff += pc;
                    }
                }
            }

            var cfg = config;
            fixed (NativeTrailInput* inPtr = inputs)
            fixed (Vector3* ptPtr = pts)
            fixed (float* tmPtr = times)
            fixed (float* rwPtr = rw)
            fixed (Color32* rcPtr = rc)
            fixed (NativeParticleKeyframe* kPtr = keyCount > 0 ? keys : null)
            fixed (GradientColorKey* ckPtr = colorKeyCount > 0 ? colorKeys : null)
            fixed (GradientAlphaKey* akPtr = alphaKeyCount > 0 ? alphaKeys : null)
            fixed (byte* stPtr = streamIds)
            {
                if (bufferId != 0)
                {
                    NativeParticleMeshResult res = default;
                    uint ok = s_Api->BuildTrailsNative(
                        bufferId, (uint)neededVerts, (uint)neededIndices, uvChannelMask,
                        inPtr, (uint)trailCount,
                        ptPtr, (uint)ptOff,
                        tmPtr, (uint)ptOff,
                        rwPtr, rcPtr, (uint)ribOff,
                        &cfg,
                        kPtr, (uint)keyCount,
                        ckPtr, (uint)colorKeyCount,
                        akPtr, (uint)alphaKeyCount,
                        stPtr,
                        &res);
                    result = res;
                    return ok != 0;
                }
                fixed (Vector3* posPtr = positions)
                fixed (Vector3* nrmPtr = normals)
                fixed (Vector4* tanPtr = tangents)
                fixed (Color32* colPtr = colors)
                fixed (Vector4* u0Ptr = uv0)
                fixed (Vector4* u1Ptr = uv1)
                fixed (Vector4* u2Ptr = uv2)
                fixed (Vector4* u3Ptr = uv3)
                fixed (Vector4* u4Ptr = uv4)
                fixed (Vector4* u5Ptr = uv5)
                fixed (Vector4* u6Ptr = uv6)
                fixed (Vector4* u7Ptr = uv7)
                fixed (int* idxPtr = indices)
                {
                    var outs = new NativeParticleMeshOutputs
                    {
                        Positions = posPtr,
                        Normals = nrmPtr,
                        Tangents = tanPtr,
                        Colors = colPtr,
                        Uv0 = u0Ptr,
                        Uv1 = u1Ptr,
                        Uv2 = u2Ptr,
                        Uv3 = u3Ptr,
                        Uv4 = u4Ptr,
                        Uv5 = u5Ptr,
                        Uv6 = u6Ptr,
                        Uv7 = u7Ptr,
                        Indices = idxPtr,
                        VertexCapacity = ComputeVertexCapacity(positions, normals, tangents, colors,
                            uv0, uv1, uv2, uv3, uv4, uv5, uv6, uv7),
                        IndexCapacity = indices != null ? (uint)indices.Length : 0u,
                    };
                    NativeParticleMeshResult res = default;
                    uint ok = s_Api->BuildTrails(
                        inPtr, (uint)trailCount,
                        ptPtr, (uint)ptOff,
                        tmPtr, (uint)ptOff,
                        rwPtr, rcPtr, (uint)ribOff,
                        &cfg,
                        kPtr, (uint)keyCount,
                        ckPtr, (uint)colorKeyCount,
                        akPtr, (uint)alphaKeyCount,
                        stPtr,
                        &outs, &res);
                    result = res;
                    return ok != 0;
                }
            }
        }

        internal static bool TryBuildQuadsNative(
            ulong bufferId,
            int neededVerts,
            int neededIndices,
            byte uvChannelMask,
            ParticleSystem.Particle[] particles,
            int count,
            in NativeParticleBuildConfig config,
            NativeParticleCurve[] curves,
            NativeParticleKeyframe[] keys,
            int keyCount,
            NativeParticleGradient[] gradients,
            GradientColorKey[] colorKeys,
            int colorKeyCount,
            GradientAlphaKey[] alphaKeys,
            int alphaKeyCount,
            Vector4[] spriteRects,
            int spriteRectCount,
            byte[] streamIds,
            Vector4[] custom1,
            Vector4[] custom2,
            out NativeParticleMeshResult result)
        {
            result = default;
            if (!HasNativeBuffers || bufferId == 0 || neededVerts < 0 || neededIndices < 0 || s_Api->BuildQuadsNative == null) return false;
            if (!ValidateParticleBuildInputs(particles, count, in config, curves, keys, keyCount,
                gradients, colorKeys, colorKeyCount, alphaKeys, alphaKeyCount, spriteRects, spriteRectCount, streamIds))
                return false;

            var cfg = config;
            fixed (ParticleSystem.Particle* pPtr = particles)
            fixed (NativeParticleCurve* cPtr = curves)
            fixed (NativeParticleKeyframe* kPtr = keyCount > 0 ? keys : null)
            fixed (NativeParticleGradient* gPtr = gradients)
            fixed (GradientColorKey* ckPtr = colorKeyCount > 0 ? colorKeys : null)
            fixed (GradientAlphaKey* akPtr = alphaKeyCount > 0 ? alphaKeys : null)
            fixed (Vector4* srPtr = spriteRectCount > 0 ? spriteRects : null)
            fixed (byte* stPtr = streamIds)
            fixed (Vector4* c1Ptr = custom1)
            fixed (Vector4* c2Ptr = custom2)
            {
                NativeParticleMeshResult res = default;
                uint ok = s_Api->BuildQuadsNative(
                    bufferId, (uint)neededVerts, (uint)neededIndices, uvChannelMask,
                    pPtr, (uint)count, &cfg,
                    cPtr, MeshCurveSlots, kPtr, (uint)keyCount,
                    gPtr, MeshGradientSlots, ckPtr, (uint)colorKeyCount, akPtr, (uint)alphaKeyCount,
                    srPtr, (uint)spriteRectCount, stPtr,
                    c1Ptr, custom1 != null ? (uint)custom1.Length : 0u,
                    c2Ptr, custom2 != null ? (uint)custom2.Length : 0u,
                    &res);
                result = res;
                return ok != 0;
            }
        }

        static bool InvokeBuildMeshesNative(
            ulong bufferId,
            int neededVerts,
            int neededIndices,
            byte uvChannelMask,
            ParticleSystem.Particle[] particles,
            int count,
            in NativeParticleBuildConfig config,
            NativeParticleCurve[] curves,
            NativeParticleKeyframe[] keys,
            int keyCount,
            NativeParticleGradient[] gradients,
            GradientColorKey[] colorKeys,
            int colorKeyCount,
            GradientAlphaKey[] alphaKeys,
            int alphaKeyCount,
            Vector4[] spriteRects,
            int spriteRectCount,
            byte[] streamIds,
            Vector4[] custom1,
            Vector4[] custom2,
            NativeSourceMesh* sourceMeshes,
            uint sourceMeshCount,
            out NativeParticleMeshResult result)
        {
            var cfg = config;
            fixed (ParticleSystem.Particle* pPtr = particles)
            fixed (NativeParticleCurve* cPtr = curves)
            fixed (NativeParticleKeyframe* kPtr = keyCount > 0 ? keys : null)
            fixed (NativeParticleGradient* gPtr = gradients)
            fixed (GradientColorKey* ckPtr = colorKeyCount > 0 ? colorKeys : null)
            fixed (GradientAlphaKey* akPtr = alphaKeyCount > 0 ? alphaKeys : null)
            fixed (Vector4* srPtr = spriteRectCount > 0 ? spriteRects : null)
            fixed (byte* stPtr = streamIds)
            fixed (Vector4* c1Ptr = custom1)
            fixed (Vector4* c2Ptr = custom2)
            {
                NativeParticleMeshResult res = default;
                uint ok = s_Api->BuildMeshesNative(
                    bufferId, (uint)neededVerts, (uint)neededIndices, uvChannelMask,
                    pPtr, (uint)count, &cfg,
                    cPtr, MeshCurveSlots, kPtr, (uint)keyCount,
                    gPtr, MeshGradientSlots, ckPtr, (uint)colorKeyCount, akPtr, (uint)alphaKeyCount,
                    srPtr, (uint)spriteRectCount, stPtr,
                    c1Ptr, custom1 != null ? (uint)custom1.Length : 0u,
                    c2Ptr, custom2 != null ? (uint)custom2.Length : 0u,
                    sourceMeshes, sourceMeshCount,
                    &res);
                result = res;
                return ok != 0;
            }
        }
    }
}
