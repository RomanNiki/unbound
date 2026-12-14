using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Unbound.Runtime;
using UnityEngine.Rendering;

namespace UnityEngine
{
    public sealed partial class ParticleSystemRenderer
    {
        internal struct PendingBatchJob
        {
            internal ParticleSystemRenderer Renderer;
            internal ParticleSystem System;
            internal ulong MeshHandle;
            internal int TransformVersion;
            internal ulong SourceMeshesStamp;
            internal long TrailTimeBits;
            internal Matrix4x4 ToWorld;
            internal Vector3 EmitterScale;
            internal Texture SpriteTexture;
            internal List<ParticleSystemVertexStream> TrailStreams;
            internal bool IsTrail;
        }

        internal struct BatchSourceMeshRef
        {
            internal int VertOffset, VertCount;
            internal int NormOffset, NormCount;
            internal int TanOffset, TanCount;
            internal int ColOffset, ColCount;
            internal int Uv0Offset, Uv0Count;
            internal int Uv1Offset, Uv1Count;
            internal int Uv2Offset, Uv2Count;
            internal int Uv3Offset, Uv3Count;
            internal int IdxOffset, IdxCount;
            internal Vector3 BoundsSize;
        }

        internal sealed class CameraBatchScratch
        {
            internal PendingBatchJob[] Pending = new PendingBatchJob[64];
            internal NativeParticleMeshBatchJob[] Jobs = new NativeParticleMeshBatchJob[64];
            internal NativeParticleMeshResult[] OutResults = new NativeParticleMeshResult[64];
            internal byte[] OutStatus = new byte[64];
            internal int JobCount;

            internal NativeParticleBuildConfig[] QuadCfgs = new NativeParticleBuildConfig[64];
            internal int QuadCfgCount;
            internal NativeTrailBuildConfig[] TrailCfgs = new NativeTrailBuildConfig[16];
            internal int TrailCfgCount;

            internal NativeParticleCurve[] Curves = new NativeParticleCurve[64 * ParticleMeshNative.MeshCurveSlots];
            internal int CurveCount;
            internal NativeParticleGradient[] Gradients = new NativeParticleGradient[64 * ParticleMeshNative.MeshGradientSlots];
            internal int GradientCount;
            internal Vector4[] SpriteRects = new Vector4[64];
            internal int SpriteRectCount;
            internal byte[] Streams = new byte[512];
            internal int StreamCount;

            internal BatchSourceMeshRef[] SourceMeshRefs = new BatchSourceMeshRef[16];
            internal NativeSourceMesh[] SourceMeshes = new NativeSourceMesh[16];
            internal int SourceMeshCount;
            internal Vector3[] MeshVerts = new Vector3[256];
            internal int MeshVertCount;
            internal Vector3[] MeshNorms = new Vector3[256];
            internal int MeshNormCount;
            internal Vector4[] MeshTans = new Vector4[64];
            internal int MeshTanCount;
            internal Color32[] MeshCols = new Color32[64];
            internal int MeshColCount;
            internal Vector4[] MeshUv0 = new Vector4[256];
            internal int MeshUv0Count;
            internal Vector4[] MeshUv1 = new Vector4[64];
            internal int MeshUv1Count;
            internal Vector4[] MeshUv2 = new Vector4[64];
            internal int MeshUv2Count;
            internal Vector4[] MeshUv3 = new Vector4[64];
            internal int MeshUv3Count;
            internal int[] MeshIndices = new int[512];
            internal int MeshIdxCount;

            internal NativeTrailInput[] TrailInputs = new NativeTrailInput[64];
            internal int TrailInputCount;
            internal Vector3[] TrailPoints = new Vector3[1024];
            internal float[] TrailTimes = new float[1024];
            internal int TrailPointCount;
            internal float[] RibbonWidths = new float[64];
            internal Color32[] RibbonColors = new Color32[64];
            internal int RibbonElemCount;

            internal readonly List<Mesh> TempLiveMeshes = new List<Mesh>(4);
            internal readonly List<ParticleSystem.Trail> TempDrawTrails = new List<ParticleSystem.Trail>(32);

            internal void Reset()
            {
                if (JobCount > 0)
                    Array.Clear(Pending, 0, JobCount);
                JobCount = 0;
                QuadCfgCount = 0;
                TrailCfgCount = 0;
                CurveCount = 0;
                GradientCount = 0;
                SpriteRectCount = 0;
                StreamCount = 0;
                SourceMeshCount = 0;
                MeshVertCount = 0;
                MeshNormCount = 0;
                MeshTanCount = 0;
                MeshColCount = 0;
                MeshUv0Count = 0;
                MeshUv1Count = 0;
                MeshUv2Count = 0;
                MeshUv3Count = 0;
                MeshIdxCount = 0;
                TrailInputCount = 0;
                TrailPointCount = 0;
                RibbonElemCount = 0;
            }

            internal static void Ensure<T>(ref T[] arr, int needed)
            {
                if (arr.Length >= needed) return;
                int next = Math.Max(needed, arr.Length * 2);
                Array.Resize(ref arr, next);
            }
        }

        [ThreadStatic] static CameraBatchScratch t_BatchScratch;

        /// <summary>Builds and uploads geometry for all visible dirty <see cref="ParticleSystemRenderer"/>s
        /// in a single parallel native Rust dispatch, populating each renderer's per-epoch mesh cache so
        /// the subsequent <see cref="CollectDraws"/> pass hits the cache with zero per-system FFI overhead.</summary>
        internal static unsafe void PrepareBatchNative(FrameBuilder.CameraContext context, uint[] visBuf, int visCount)
        {
            if (visBuf == null || visCount <= 0) return;
            if (!Native.HasBuildAndUploadParticleMeshesBatch || !ParticleMeshNative.Enabled) return;
            long epoch = FrameBuilder.s_CameraRenderEpoch;
            if (epoch <= 0) return;

            var scratch = t_BatchScratch ??= new CameraBatchScratch();
            scratch.Reset();

            var view = View.Of(context);
            var camera = context.Camera;

            var keys = ParticleNative.EnsureKeys(0);
            int keyCount = 0;
            var colorKeys = ParticleMeshNative.EnsureColorKeys(0);
            int colorKeyCount = 0;
            var alphaKeys = ParticleMeshNative.EnsureAlphaKeys(0);
            int alphaKeyCount = 0;

            for (int i = 0; i < visCount; i++)
            {
                var renderer = RenderRegistry.Renderers.SlotAt((int)(visBuf[i] & RenderWorldNative.SlotMask));
                if (renderer is not ParticleSystemRenderer psr || !psr) continue;
                var ps = psr.System;
                if (ps == null || ps.m_DrawPending) continue;

                // 1. Trails
                if (ps.m_Trails.enabled && (ps.m_Trails.mode != ParticleSystemTrailMode.PerParticle || ps.m_TrailList.Count > 0))
                {
                    var trailMat = psr.trailMaterial;
                    if (trailMat != null && !FrameBuilder.CollectingListDrops(trailMat))
                    {
                        TryEnqueueTrailsJob(
                            psr, ps, in view, camera, epoch, scratch,
                            ref keys, ref keyCount,
                            ref colorKeys, ref colorKeyCount,
                            ref alphaKeys, ref alphaKeyCount);
                    }
                }

                // 2. Main particles (quads / stretched / meshes)
                if (ps.m_Count > 0 && psr.m_RenderMode != ParticleSystemRenderMode.None)
                {
                    var mat = psr.m_Materials.Length > 0 ? psr.m_Materials[0] : null;
                    if (mat == null) mat = Material.Error;
                    if (mat != null && !FrameBuilder.CollectingListDrops(mat))
                    {
                        TryEnqueueMainJob(
                            psr, ps, in view, camera, epoch, scratch,
                            ref keys, ref keyCount,
                            ref colorKeys, ref colorKeyCount,
                            ref alphaKeys, ref alphaKeyCount);
                    }
                }
            }

            int jobCount = scratch.JobCount;
            if (jobCount == 0) return;

            try
            {
                // Flush any pending command stream referencing a mesh handle we are about to overwrite.
                for (int j = 0; j < jobCount; j++)
                    GfxStream.FlushForMesh(scratch.Jobs[j].MeshHandle);

                CameraBatchScratch.Ensure(ref scratch.OutResults, jobCount);
                CameraBatchScratch.Ensure(ref scratch.OutStatus, jobCount);
                CameraBatchScratch.Ensure(ref scratch.SourceMeshes, Math.Max(scratch.SourceMeshCount, 1));

                fixed (NativeParticleMeshBatchJob* jobsPtr = scratch.Jobs)
                fixed (NativeParticleBuildConfig* quadCfgsPtr = scratch.QuadCfgCount > 0 ? scratch.QuadCfgs : null)
                fixed (NativeTrailBuildConfig* trailCfgsPtr = scratch.TrailCfgCount > 0 ? scratch.TrailCfgs : null)
                fixed (NativeParticleCurve* curvesPtr = scratch.CurveCount > 0 ? scratch.Curves : null)
                fixed (NativeParticleKeyframe* keysPtr = keyCount > 0 ? keys : null)
                fixed (NativeParticleGradient* gradsPtr = scratch.GradientCount > 0 ? scratch.Gradients : null)
                fixed (GradientColorKey* ckPtr = colorKeyCount > 0 ? colorKeys : null)
                fixed (GradientAlphaKey* akPtr = alphaKeyCount > 0 ? alphaKeys : null)
                fixed (Vector4* spritesPtr = scratch.SpriteRectCount > 0 ? scratch.SpriteRects : null)
                fixed (byte* streamsPtr = scratch.StreamCount > 0 ? scratch.Streams : null)
                fixed (Vector3* mvPtr = scratch.MeshVertCount > 0 ? scratch.MeshVerts : null)
                fixed (Vector3* mnPtr = scratch.MeshNormCount > 0 ? scratch.MeshNorms : null)
                fixed (Vector4* mtPtr = scratch.MeshTanCount > 0 ? scratch.MeshTans : null)
                fixed (Color32* mcPtr = scratch.MeshColCount > 0 ? scratch.MeshCols : null)
                fixed (Vector4* mu0Ptr = scratch.MeshUv0Count > 0 ? scratch.MeshUv0 : null)
                fixed (Vector4* mu1Ptr = scratch.MeshUv1Count > 0 ? scratch.MeshUv1 : null)
                fixed (Vector4* mu2Ptr = scratch.MeshUv2Count > 0 ? scratch.MeshUv2 : null)
                fixed (Vector4* mu3Ptr = scratch.MeshUv3Count > 0 ? scratch.MeshUv3 : null)
                fixed (int* miPtr = scratch.MeshIdxCount > 0 ? scratch.MeshIndices : null)
                fixed (NativeSourceMesh* smPtr = scratch.SourceMeshCount > 0 ? scratch.SourceMeshes : null)
                fixed (NativeTrailInput* tiPtr = scratch.TrailInputCount > 0 ? scratch.TrailInputs : null)
                fixed (Vector3* tpPtr = scratch.TrailPointCount > 0 ? scratch.TrailPoints : null)
                fixed (float* ttPtr = scratch.TrailPointCount > 0 ? scratch.TrailTimes : null)
                fixed (float* rwPtr = scratch.RibbonElemCount > 0 ? scratch.RibbonWidths : null)
                fixed (Color32* rcPtr = scratch.RibbonElemCount > 0 ? scratch.RibbonColors : null)
                fixed (NativeParticleMeshResult* outResPtr = scratch.OutResults)
                fixed (byte* outStatPtr = scratch.OutStatus)
                {
                    int smCount = scratch.SourceMeshCount;
                    for (int s = 0; s < smCount; s++)
                    {
                        ref readonly var r = ref scratch.SourceMeshRefs[s];
                        smPtr[s] = new NativeSourceMesh
                        {
                            Vertices = r.VertCount > 0 ? mvPtr + r.VertOffset : null,
                            Normals = r.NormCount > 0 ? mnPtr + r.NormOffset : null,
                            Tangents = r.TanCount > 0 ? mtPtr + r.TanOffset : null,
                            Colors = r.ColCount > 0 ? mcPtr + r.ColOffset : null,
                            Uv0 = r.Uv0Count > 0 ? mu0Ptr + r.Uv0Offset : null,
                            Uv1 = r.Uv1Count > 0 ? mu1Ptr + r.Uv1Offset : null,
                            Uv2 = r.Uv2Count > 0 ? mu2Ptr + r.Uv2Offset : null,
                            Uv3 = r.Uv3Count > 0 ? mu3Ptr + r.Uv3Offset : null,
                            UvLen0 = (uint)r.Uv0Count,
                            UvLen1 = (uint)r.Uv1Count,
                            UvLen2 = (uint)r.Uv2Count,
                            UvLen3 = (uint)r.Uv3Count,
                            Indices = r.IdxCount > 0 ? miPtr + r.IdxOffset : null,
                            VertexCount = (uint)r.VertCount,
                            NormalCount = (uint)r.NormCount,
                            TangentCount = (uint)r.TanCount,
                            ColorCount = (uint)r.ColCount,
                            IndexCount = (uint)r.IdxCount,
                            BoundsSize = r.BoundsSize,
                        };
                    }

                    var req = new NativeParticleMeshBatchRequest
                    {
                        StructSize = (uint)Unsafe.SizeOf<NativeParticleMeshBatchRequest>(),
                        JobSize = (uint)Unsafe.SizeOf<NativeParticleMeshBatchJob>(),
                        Jobs = jobsPtr,
                        JobCount = (uint)jobCount,
                        QuadCfgCount = (uint)scratch.QuadCfgCount,
                        QuadCfgs = quadCfgsPtr,
                        TrailCfgs = trailCfgsPtr,
                        TrailCfgCount = (uint)scratch.TrailCfgCount,
                        CurveCount = (uint)scratch.CurveCount,
                        Curves = curvesPtr,
                        Keys = keysPtr,
                        KeyCount = (uint)keyCount,
                        GradientCount = (uint)scratch.GradientCount,
                        Gradients = gradsPtr,
                        ColorKeys = ckPtr,
                        ColorKeyCount = (uint)colorKeyCount,
                        AlphaKeyCount = (uint)alphaKeyCount,
                        AlphaKeys = akPtr,
                        SpriteRects = spritesPtr,
                        SpriteRectCount = (uint)scratch.SpriteRectCount,
                        StreamCount = (uint)scratch.StreamCount,
                        Streams = streamsPtr,
                        SourceMeshes = smPtr,
                        SourceMeshCount = (uint)smCount,
                        TrailInputCount = (uint)scratch.TrailInputCount,
                        TrailInputs = tiPtr,
                        TrailPoints = tpPtr,
                        TrailPointCount = (uint)scratch.TrailPointCount,
                        TrailTimeCount = (uint)scratch.TrailPointCount,
                        TrailTimes = ttPtr,
                        RibbonWidths = rwPtr,
                        RibbonColors = rcPtr,
                        RibbonElemCount = (uint)scratch.RibbonElemCount,
                        OutResults = outResPtr,
                        OutStatus = outStatPtr,
                    };

                    if (Native.BuildAndUploadParticleMeshesBatch(in req))
                    {
                        for (int j = 0; j < jobCount; j++)
                        {
                            if (scratch.OutStatus[j] == 0) continue;
                            ref readonly var p = ref scratch.Pending[j];
                            if (p.IsTrail)
                            {
                                p.Renderer.m_TrailGeometry.CommitNativeTrailBatchResult(
                                    p.Renderer, p.System, in view, p.TrailStreams, camera, epoch,
                                    p.MeshHandle, p.TransformVersion, p.TrailTimeBits,
                                    in p.ToWorld, in p.EmitterScale, in scratch.OutResults[j]);
                            }
                            else
                            {
                                p.Renderer.m_Geometry.CommitNativeMainBatchResult(
                                    p.Renderer, p.System, in view, camera, epoch,
                                    p.MeshHandle, p.TransformVersion, p.SourceMeshesStamp,
                                    in p.ToWorld, in p.EmitterScale, in scratch.OutResults[j], p.SpriteTexture);
                            }
                        }
                    }
                }
            }
            finally
            {
                scratch.Reset();
            }
        }

        static unsafe void TryEnqueueMainJob(
            ParticleSystemRenderer r,
            ParticleSystem ps,
            in View view,
            Camera camera,
            long epoch,
            CameraBatchScratch scratch,
            ref NativeParticleKeyframe[] keys, ref int keyCount,
            ref GradientColorKey[] colorKeys, ref int colorKeyCount,
            ref GradientAlphaKey[] alphaKeys, ref int alphaKeyCount)
        {
            var geom = r.m_Geometry;
            ulong meshHandle = r.MeshHandleFor(camera);
            int transformVersion = ps.m_GameObject != null ? ps.m_GameObject.m_Transform.SyncedVersion : 0;
            ulong sourceMeshesStamp = Geometry.SourceMeshesStamp(r);
            var toWorld = ps.SimulationToWorld();
            var emitterScale = ps.EmitterScale();
            if (geom.IsNativeMainCacheHit(r, ps, in view, camera, epoch, meshHandle,
                r.m_NativeMeshBufferId, transformVersion, sourceMeshesStamp, in toWorld, in emitterScale))
            {
                return;
            }

            if (!geom.TryPackBatchMainJob(
                r, ps, in view, camera, epoch, meshHandle, transformVersion, sourceMeshesStamp,
                in toWorld, in emitterScale, scratch,
                ref keys, ref keyCount,
                ref colorKeys, ref colorKeyCount,
                ref alphaKeys, ref alphaKeyCount))
            {
                // Leave cache invalidated so CollectDraws falls back cleanly to single-system build.
            }
        }

        static unsafe void TryEnqueueTrailsJob(
            ParticleSystemRenderer r,
            ParticleSystem ps,
            in View view,
            Camera camera,
            long epoch,
            CameraBatchScratch scratch,
            ref NativeParticleKeyframe[] keys, ref int keyCount,
            ref GradientColorKey[] colorKeys, ref int colorKeyCount,
            ref GradientAlphaKey[] alphaKeys, ref int alphaKeyCount)
        {
            var geom = r.m_TrailGeometry;
            var streams = r.TrailStreams(ps);
            ulong meshHandle = r.TrailMeshHandleFor(camera);
            int transformVersion = ps.m_GameObject != null ? ps.m_GameObject.m_Transform.SyncedVersion : 0;
            long trailTimeBits = BitConverter.DoubleToInt64Bits(ps.m_TrailTime);
            var toWorld = ps.m_Trails.worldSpace ? Matrix4x4.identity : ps.SimulationToWorld();
            var emitterScale = ps.EmitterScale();
            if (geom.IsNativeTrailCacheHit(r, ps, in view, streams, camera, epoch, meshHandle,
                r.m_NativeTrailBufferId, transformVersion, trailTimeBits, in toWorld, in emitterScale))
            {
                return;
            }

            geom.TryPackBatchTrailsJob(
                r, ps, in view, streams, camera, epoch, meshHandle, transformVersion, trailTimeBits,
                in toWorld, in emitterScale, scratch,
                ref keys, ref keyCount,
                ref colorKeys, ref colorKeyCount,
                ref alphaKeys, ref alphaKeyCount);
        }

        internal sealed partial class Geometry
        {
            internal unsafe bool TryPackBatchMainJob(
                ParticleSystemRenderer r,
                ParticleSystem ps,
                in View view,
                Camera camera,
                long epoch,
                ulong meshHandle,
                int transformVersion,
                ulong sourceMeshesStamp,
                in Matrix4x4 toWorld,
                in Vector3 emitterScale,
                CameraBatchScratch scratch,
                ref NativeParticleKeyframe[] keys, ref int keyCount,
                ref GradientColorKey[] colorKeys, ref int colorKeyCount,
                ref GradientAlphaKey[] alphaKeys, ref int alphaKeyCount)
            {
                ConfigureStreams(r.m_VertexStreams);
                if (r.m_RenderMode == ParticleSystemRenderMode.Mesh && !r.m_CustomVertexStreams)
                    ConfigureMeshLayout(r.m_Meshes);
                r.RequestStreams(ps);

                int total = ps.m_Count;
                if (total <= 0 || ps.m_Particles.Length < total)
                {
                    CommitNativeMainBatchResult(r, ps, in view, camera, epoch, meshHandle,
                        transformVersion, sourceMeshesStamp, in toWorld, in emitterScale, default, null);
                    return true;
                }

                Texture spriteTex = null;
                var sheet = ps.m_TextureSheet;
                if (sheet.enabled && sheet.mode == ParticleSystemAnimationMode.Sprites)
                {
                    var sprites = sheet.sprites;
                    for (int i = 0; i < sprites.Count; i++)
                    {
                        var sp = sprites[i];
                        if (sp != null) { spriteTex = sp.texture; break; }
                    }
                }

                int activeCount = CountActiveParticles(ps);
                if (activeCount == 0)
                {
                    CommitNativeMainBatchResult(r, ps, in view, camera, epoch, meshHandle,
                        transformVersion, sourceMeshesStamp, in toWorld, in emitterScale, default, spriteTex);
                    return true;
                }

                bool isMesh = r.m_RenderMode == ParticleSystemRenderMode.Mesh;
                List<Mesh> liveMeshes = null;
                long neededVertsLong, neededIndicesLong;
                if (isMesh)
                {
                    liveMeshes = scratch.TempLiveMeshes;
                    liveMeshes.Clear();
                    var srcMeshes = r.m_Meshes;
                    for (int i = 0; i < srcMeshes.Count; i++)
                    {
                        var m = srcMeshes[i];
                        if (m != null) liveMeshes.Add(m);
                    }
                    if (liveMeshes.Count == 0)
                    {
                        CommitNativeMainBatchResult(r, ps, in view, camera, epoch, meshHandle,
                            transformVersion, sourceMeshesStamp, in toWorld, in emitterScale, default, spriteTex);
                        return true;
                    }
                    if (liveMeshes.Count == 1)
                    {
                        var m0 = liveMeshes[0];
                        m0.EnsureModelLoaded();
                        int vc = m0.m_Vertices.Length;
                        neededVertsLong = (long)activeCount * vc;
                        neededIndicesLong = vc > 0 ? (long)activeCount * ParticleMeshNative.CountTriangleIndices(m0, out _) : 0L;
                    }
                    else
                    {
                        int rendererMeshCount = ps.RendererMeshCount;
                        int mc = liveMeshes.Count;
                        neededVertsLong = 0;
                        neededIndicesLong = 0;
                        for (int mi = 0; mi < mc; mi++) liveMeshes[mi].EnsureModelLoaded();
                        var pArr = ps.m_Particles;
                        for (int i = 0; i < total; i++)
                        {
                            if (pArr[i].IsTrailCarrier) continue;
                            int idx = Math.Min(ParticleSystem.MeshIndexOf(ref pArr[i], rendererMeshCount), mc - 1) % mc;
                            if (idx < 0) idx += mc;
                            var m = liveMeshes[idx];
                            int vc = m.m_Vertices.Length;
                            neededVertsLong += vc;
                            if (vc > 0) neededIndicesLong += ParticleMeshNative.CountTriangleIndices(m, out _);
                        }
                    }
                }
                else
                {
                    neededVertsLong = (long)activeCount * 4;
                    neededIndicesLong = (long)activeCount * 6;
                }
                if (neededVertsLong == 0)
                {
                    CommitNativeMainBatchResult(r, ps, in view, camera, epoch, meshHandle,
                        transformVersion, sourceMeshesStamp, in toWorld, in emitterScale, default, spriteTex);
                    return true;
                }
                if (neededVertsLong > Array.MaxLength || neededIndicesLong > Array.MaxLength)
                    return false;

                if (!ParticleMeshNative.TryPackParticleStreams(
                    m_Streams, m_MeshUv1,
                    out var streamIdsTmp, out int streamCount,
                    out bool fastDefaultUv, out bool needNextUv, out bool needCustom1, out bool needCustom2))
                {
                    return false;
                }

                // Append streams to batch
                int streamOffset = scratch.StreamCount;
                CameraBatchScratch.Ensure(ref scratch.Streams, streamOffset + streamCount);
                if (streamCount > 0)
                    Array.Copy(streamIdsTmp, 0, scratch.Streams, streamOffset, streamCount);
                scratch.StreamCount += streamCount;

                // Append sprite rects if needed
                int spriteOffset = scratch.SpriteRectCount;
                int spriteCount = 0;
                if (sheet.enabled && sheet.mode == ParticleSystemAnimationMode.Sprites)
                {
                    var sprites = sheet.sprites;
                    spriteCount = sprites.Count;
                    if (spriteCount > 0)
                    {
                        CameraBatchScratch.Ensure(ref scratch.SpriteRects, spriteOffset + spriteCount);
                        for (int i = 0; i < spriteCount; i++)
                        {
                            var sprite = sprites[i];
                            var tex = sprite != null ? sprite.texture : null;
                            if (tex == null || tex.width == 0 || tex.height == 0)
                            {
                                scratch.SpriteRects[spriteOffset + i] = new Vector4(0f, 0f, 1f, 1f);
                                continue;
                            }
                            if (!s_WarnedFlippedSheetSprite && sprite.packed && sprite.packingRotation != SpritePackingRotation.None)
                            {
                                s_WarnedFlippedSheetSprite = true;
                                Debug.LogWarning($"Unbound: Texture Sheet Animation sprite {sprite.name} is flipped in its sprite atlas; particles draw it unflipped (unmeasured)");
                            }
                            var tr = sprite.textureRect;
                            var space = sprite.RectSpace;
                            scratch.SpriteRects[spriteOffset + i] = new Vector4(tr.x / space.x, tr.y / space.y, tr.width / space.x, tr.height / space.y);
                        }
                        scratch.SpriteRectCount += spriteCount;
                    }
                }

                // Append curves & gradients
                int curveOffset = scratch.CurveCount;
                CameraBatchScratch.Ensure(ref scratch.Curves, curveOffset + ParticleMeshNative.MeshCurveSlots);
                var curves = scratch.Curves;
                scratch.CurveCount += ParticleMeshNative.MeshCurveSlots;

                int gradOffset = scratch.GradientCount;
                CameraBatchScratch.Ensure(ref scratch.Gradients, gradOffset + ParticleMeshNative.MeshGradientSlots);
                var gradients = scratch.Gradients;
                scratch.GradientCount += ParticleMeshNative.MeshGradientSlots;

                uint flags = 0;
                if (Compat.ParticleTrailsAndBakeMeasured) flags |= ParticleMeshNative.BuildFlagMeasured;
                if (QualitySettings.activeColorSpace == ColorSpace.Linear) flags |= ParticleMeshNative.BuildFlagLinear;
                bool hierarchyLocal = ps.m_Main.scalingMode == ParticleSystemScalingMode.Hierarchy
                    && ps.m_Main.simulationSpace == ParticleSystemSimulationSpace.Local;
                if (hierarchyLocal) flags |= ParticleMeshNative.BuildFlagHierarchyLocal;
                if (r.m_FreeformStretching) flags |= ParticleMeshNative.BuildFlagFreeformStretch;
                if (r.m_RotateWithStretchDirection) flags |= ParticleMeshNative.BuildFlagRotateWithStretch;
                if (ps.m_Storage3DSize) flags |= ParticleMeshNative.BuildFlagStorage3DSize | ParticleMeshNative.BuildFlagHasNonUniformSizes;
                if (ps.m_Storage3DRotation) flags |= ParticleMeshNative.BuildFlagHas3DRotations;
                if (m_StreamNormals) flags |= ParticleMeshNative.BuildFlagStreamNormals;
                if (m_StreamTangents) flags |= ParticleMeshNative.BuildFlagStreamTangents;
                if (m_StreamColors) flags |= ParticleMeshNative.BuildFlagStreamColors;
                if (fastDefaultUv) flags |= ParticleMeshNative.BuildFlagFastDefaultUv;
                if (needNextUv) flags |= ParticleMeshNative.BuildFlagNeedNextUv;
                if (needCustom1) flags |= ParticleMeshNative.BuildFlagNeedCustom1;
                if (needCustom2) flags |= ParticleMeshNative.BuildFlagNeedCustom2;
                if (m_MeshUv1) flags |= ParticleMeshNative.BuildFlagMeshUv1;
                if (ps.m_CustomStartRun) flags |= ParticleMeshNative.BuildFlagCustomStartRun;

                if (ps.m_Size.enabled)
                {
                    flags |= ParticleMeshNative.BuildFlagSizeEnabled;
                    ParticleNative.PackModuleCurve(in ps.m_Size.x, ps.m_Size.x.mode, ref curves[curveOffset + ParticleMeshNative.CurveSizeX], ref keys, ref keyCount);
                    if (ps.m_Size.separateAxes)
                    {
                        flags |= ParticleMeshNative.BuildFlagSizeSeparateAxes;
                        ParticleNative.PackModuleCurve(in ps.m_Size.y, ps.m_Size.y.mode, ref curves[curveOffset + ParticleMeshNative.CurveSizeY], ref keys, ref keyCount);
                        ParticleNative.PackModuleCurve(in ps.m_Size.z, ps.m_Size.z.mode, ref curves[curveOffset + ParticleMeshNative.CurveSizeZ], ref keys, ref keyCount);
                    }
                }
                if (ps.m_SizeBySpeed.enabled)
                {
                    flags |= ParticleMeshNative.BuildFlagSizeBySpeedEnabled;
                    ParticleNative.PackModuleCurve(in ps.m_SizeBySpeed.x, ps.m_SizeBySpeed.x.mode, ref curves[curveOffset + ParticleMeshNative.CurveSizeBySpeedX], ref keys, ref keyCount);
                    if (ps.m_SizeBySpeed.separateAxes)
                    {
                        flags |= ParticleMeshNative.BuildFlagSizeBySpeedSeparateAxes;
                        ParticleNative.PackModuleCurve(in ps.m_SizeBySpeed.y, ps.m_SizeBySpeed.y.mode, ref curves[curveOffset + ParticleMeshNative.CurveSizeBySpeedY], ref keys, ref keyCount);
                        ParticleNative.PackModuleCurve(in ps.m_SizeBySpeed.z, ps.m_SizeBySpeed.z.mode, ref curves[curveOffset + ParticleMeshNative.CurveSizeBySpeedZ], ref keys, ref keyCount);
                    }
                }
                if (ps.m_Noise.enabled)
                {
                    flags |= ParticleMeshNative.BuildFlagNoiseEnabled;
                    ParticleNative.PackModuleCurve(in ps.m_Noise.sizeAmount, ps.m_Noise.sizeAmount.mode, ref curves[curveOffset + ParticleMeshNative.CurveNoiseSizeAmount], ref keys, ref keyCount);
                }
                if (ps.m_Color.enabled)
                {
                    flags |= ParticleMeshNative.BuildFlagColorEnabled;
                    ParticleMeshNative.PackMinMaxGradient(in ps.m_Color.color, ref gradients[gradOffset + ParticleMeshNative.GradColorOverLifetime],
                        ref colorKeys, ref colorKeyCount, ref alphaKeys, ref alphaKeyCount);
                }
                if (ps.m_ColorBySpeed.enabled)
                {
                    flags |= ParticleMeshNative.BuildFlagColorBySpeedEnabled;
                    ParticleMeshNative.PackMinMaxGradient(in ps.m_ColorBySpeed.color, ref gradients[gradOffset + ParticleMeshNative.GradColorBySpeed],
                        ref colorKeys, ref colorKeyCount, ref alphaKeys, ref alphaKeyCount);
                }
                if (sheet.enabled)
                {
                    flags |= ParticleMeshNative.BuildFlagSheetEnabled;
                    ParticleNative.PackModuleCurve(in sheet.frameOverTime, sheet.frameOverTime.mode, ref curves[curveOffset + ParticleMeshNative.CurveSheetFrame], ref keys, ref keyCount);
                    ParticleNative.PackModuleCurve(in sheet.startFrame, sheet.startFrame.mode, ref curves[curveOffset + ParticleMeshNative.CurveSheetStartFrame], ref keys, ref keyCount);
                }

                byte custom1Mode = 0, custom2Mode = 0, custom1Comp = 0, custom2Comp = 0;
                if (needCustom1)
                {
                    var m1 = ps.CustomModeOf(0);
                    custom1Mode = (byte)m1;
                    if (m1 == ParticleSystemCustomDataMode.Color)
                    {
                        ParticleMeshNative.PackMinMaxGradient(in ps.m_CustomData.colors[0], ref gradients[gradOffset + ParticleMeshNative.GradCustom1Color],
                            ref colorKeys, ref colorKeyCount, ref alphaKeys, ref alphaKeyCount);
                    }
                    else if (m1 == ParticleSystemCustomDataMode.Vector)
                    {
                        int cnt = Mathf.Clamp(ps.m_CustomData.componentCounts[0], 0, 4);
                        custom1Comp = (byte)cnt;
                        for (int k = 0; k < cnt; k++)
                            ParticleNative.PackModuleCurve(in ps.m_CustomData.vectors[0, k], ps.m_CustomData.vectors[0, k].mode,
                                ref curves[curveOffset + ParticleMeshNative.CurveCustom1Base + k], ref keys, ref keyCount);
                    }
                }
                if (needCustom2)
                {
                    var m2 = ps.CustomModeOf(1);
                    custom2Mode = (byte)m2;
                    if (m2 == ParticleSystemCustomDataMode.Color)
                    {
                        ParticleMeshNative.PackMinMaxGradient(in ps.m_CustomData.colors[1], ref gradients[gradOffset + ParticleMeshNative.GradCustom2Color],
                            ref colorKeys, ref colorKeyCount, ref alphaKeys, ref alphaKeyCount);
                    }
                    else if (m2 == ParticleSystemCustomDataMode.Vector)
                    {
                        int cnt = Mathf.Clamp(ps.m_CustomData.componentCounts[1], 0, 4);
                        custom2Comp = (byte)cnt;
                        for (int k = 0; k < cnt; k++)
                            ParticleNative.PackModuleCurve(in ps.m_CustomData.vectors[1, k], ps.m_CustomData.vectors[1, k].mode,
                                ref curves[curveOffset + ParticleMeshNative.CurveCustom2Base + k], ref keys, ref keyCount);
                    }
                }

                // Pack source meshes into batch arrays for Mesh mode
                int smOffset = scratch.SourceMeshCount;
                int smCount = 0;
                if (isMesh)
                {
                    smCount = liveMeshes.Count;
                    CameraBatchScratch.Ensure(ref scratch.SourceMeshRefs, smOffset + smCount);
                    for (int mi = 0; mi < smCount; mi++)
                    {
                        var m = liveMeshes[mi];
                        int vl = m.m_Vertices.Length;
                        int nl = m.m_Normals != null ? m.m_Normals.Length : 0;
                        int tl = m.m_Tangents != null ? m.m_Tangents.Length : 0;
                        int cl = m.m_Colors != null ? m.m_Colors.Length : 0;
                        int u0l = m.m_UVs[0] != null ? m.m_UVs[0].Length : 0;
                        int u1l = m.m_UVs[1] != null ? m.m_UVs[1].Length : 0;
                        int u2l = m.m_UVs[2] != null ? m.m_UVs[2].Length : 0;
                        int u3l = m.m_UVs[3] != null ? m.m_UVs[3].Length : 0;
                        int ilEst = vl > 0 ? ParticleMeshNative.CountTriangleIndices(m, out _) : 0;

                        int ov = scratch.MeshVertCount;
                        if (vl > 0) { CameraBatchScratch.Ensure(ref scratch.MeshVerts, ov + vl); Array.Copy(m.m_Vertices, 0, scratch.MeshVerts, ov, vl); scratch.MeshVertCount += vl; }
                        int on = scratch.MeshNormCount;
                        if (nl > 0) { CameraBatchScratch.Ensure(ref scratch.MeshNorms, on + nl); Array.Copy(m.m_Normals, 0, scratch.MeshNorms, on, nl); scratch.MeshNormCount += nl; }
                        int ot = scratch.MeshTanCount;
                        if (tl > 0) { CameraBatchScratch.Ensure(ref scratch.MeshTans, ot + tl); Array.Copy(m.m_Tangents, 0, scratch.MeshTans, ot, tl); scratch.MeshTanCount += tl; }
                        int oc = scratch.MeshColCount;
                        if (cl > 0) { CameraBatchScratch.Ensure(ref scratch.MeshCols, oc + cl); Array.Copy(m.m_Colors, 0, scratch.MeshCols, oc, cl); scratch.MeshColCount += cl; }
                        int ou0 = scratch.MeshUv0Count;
                        if (u0l > 0) { CameraBatchScratch.Ensure(ref scratch.MeshUv0, ou0 + u0l); Array.Copy(m.m_UVs[0], 0, scratch.MeshUv0, ou0, u0l); scratch.MeshUv0Count += u0l; }
                        int ou1 = scratch.MeshUv1Count;
                        if (u1l > 0) { CameraBatchScratch.Ensure(ref scratch.MeshUv1, ou1 + u1l); Array.Copy(m.m_UVs[1], 0, scratch.MeshUv1, ou1, u1l); scratch.MeshUv1Count += u1l; }
                        int ou2 = scratch.MeshUv2Count;
                        if (u2l > 0) { CameraBatchScratch.Ensure(ref scratch.MeshUv2, ou2 + u2l); Array.Copy(m.m_UVs[2], 0, scratch.MeshUv2, ou2, u2l); scratch.MeshUv2Count += u2l; }
                        int ou3 = scratch.MeshUv3Count;
                        if (u3l > 0) { CameraBatchScratch.Ensure(ref scratch.MeshUv3, ou3 + u3l); Array.Copy(m.m_UVs[3], 0, scratch.MeshUv3, ou3, u3l); scratch.MeshUv3Count += u3l; }
                        int oiStart = scratch.MeshIdxCount;
                        int oi = oiStart;
                        if (vl > 0 && ilEst > 0)
                        {
                            CameraBatchScratch.Ensure(ref scratch.MeshIndices, oiStart + ilEst);
                            ParticleMeshNative.FlattenTriangleIndices(m, scratch.MeshIndices, ref oi);
                            scratch.MeshIdxCount = oi;
                        }
                        scratch.SourceMeshRefs[smOffset + mi] = new BatchSourceMeshRef
                        {
                            VertOffset = ov, VertCount = vl,
                            NormOffset = on, NormCount = nl,
                            TanOffset = ot, TanCount = tl,
                            ColOffset = oc, ColCount = cl,
                            Uv0Offset = ou0, Uv0Count = u0l,
                            Uv1Offset = ou1, Uv1Count = u1l,
                            Uv2Offset = ou2, Uv2Count = u2l,
                            Uv3Offset = ou3, Uv3Count = u3l,
                            IdxOffset = oiStart, IdxCount = oi - oiStart,
                            BoundsSize = m.bounds.size,
                        };
                    }
                    scratch.SourceMeshCount += smCount;
                }

                var systemRotation = ps.transform.rotation;
                var localFrame = hierarchyLocal
                    ? LinearPart(toWorld) : Matrix4x4.TRS(Vector3.zero, systemRotation, emitterScale);
                var outputRotation = r.m_RenderMode == ParticleSystemRenderMode.Stretch ? toWorld.rotation : Quaternion.identity;
                int uvChannels = (m_StreamFloats + 3) / 4;
                if (m_MeshUv1) uvChannels = Math.Max(uvChannels, 2);

                int cfgIdx = scratch.QuadCfgCount++;
                CameraBatchScratch.Ensure(ref scratch.QuadCfgs, scratch.QuadCfgCount);
                scratch.QuadCfgs[cfgIdx] = new NativeParticleBuildConfig
                {
                    Flags = flags,
                    RenderMode = (byte)r.m_RenderMode,
                    SortMode = (byte)r.m_SortMode,
                    Alignment = (byte)r.m_RenderAlignment,
                    SheetMode = (byte)sheet.mode,
                    SheetAnimType = (byte)sheet.animation,
                    SheetTimeMode = (byte)sheet.timeMode,
                    SheetRowMode = (byte)sheet.rowMode,
                    Custom1Mode = custom1Mode,
                    Custom2Mode = custom2Mode,
                    Custom1CompCount = custom1Comp,
                    Custom2CompCount = custom2Comp,
                    StreamCount = (byte)streamCount,
                    UvChannelCount = (byte)uvChannels,
                    ToWorld = toWorld,
                    LocalFrame = localFrame,
                    EmitterScale = emitterScale,
                    MinParticleSize = r.m_MinParticleSize,
                    SystemRotation = systemRotation,
                    OutputRotation = outputRotation,
                    Pivot = r.m_Pivot,
                    MaxParticleSize = r.m_MaxParticleSize,
                    Flip = r.m_Flip,
                    LengthScale = r.m_LengthScale,
                    VelocityScale = r.m_VelocityScale,
                    CameraVelocityScale = r.m_CameraVelocityScale,
                    NormalDirection = r.m_NormalDirection,
                    RendererMeshCount = ps.RendererMeshCount,
                    SizeBySpeedRange = ps.m_SizeBySpeed.range,
                    ColorBySpeedRange = ps.m_ColorBySpeed.range,
                    SheetSpeedRange = sheet.speedRange,
                    SheetTilesX = sheet.numTilesX,
                    SheetTilesY = sheet.numTilesY,
                    SheetCycleCount = sheet.cycleCount,
                    SheetRowIndex = sheet.rowIndex,
                    SheetFps = sheet.fps,
                    CustomRun = ps.m_CustomRun,
                    View = ParticleMeshNative.PackView(in view),
                };

                var c1 = ps.m_Custom[0];
                var c2 = ps.m_Custom[1];
                int jobIdx = scratch.JobCount++;
                CameraBatchScratch.Ensure(ref scratch.Jobs, scratch.JobCount);
                CameraBatchScratch.Ensure(ref scratch.Pending, scratch.JobCount);
                scratch.Jobs[jobIdx] = new NativeParticleMeshBatchJob
                {
                    MeshHandle = meshHandle,
                    Particles = (ParticleSystem.Particle*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(ps.m_Particles)),
                    Custom1 = c1 != null && c1.Length > 0 ? (Vector4*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(c1)) : null,
                    Custom2 = c2 != null && c2.Length > 0 ? (Vector4*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(c2)) : null,
                    ParticleCount = (uint)total,
                    Custom1Len = c1 != null ? (uint)c1.Length : 0u,
                    Custom2Len = c2 != null ? (uint)c2.Length : 0u,
                    NeededVerts = (uint)neededVertsLong,
                    NeededIndices = (uint)neededIndicesLong,
                    CfgIndex = (uint)cfgIdx,
                    CurveOffset = (uint)curveOffset,
                    CurveCount = ParticleMeshNative.MeshCurveSlots,
                    GradientOffset = (uint)gradOffset,
                    GradientCount = ParticleMeshNative.MeshGradientSlots,
                    SpriteRectOffset = (uint)spriteOffset,
                    SpriteRectCount = (uint)spriteCount,
                    StreamOffset = (uint)streamOffset,
                    SourceMeshOffset = (uint)smOffset,
                    SourceMeshCount = (uint)smCount,
                    Kind = isMesh ? NativeParticleMeshBatchJob.KindMeshes : NativeParticleMeshBatchJob.KindQuads,
                    UvChannelMask = ComputeUvChannelMask(),
                };
                scratch.Pending[jobIdx] = new PendingBatchJob
                {
                    Renderer = r,
                    System = ps,
                    MeshHandle = meshHandle,
                    TransformVersion = transformVersion,
                    SourceMeshesStamp = sourceMeshesStamp,
                    ToWorld = toWorld,
                    EmitterScale = emitterScale,
                    SpriteTexture = spriteTex,
                    IsTrail = false,
                };
                return true;
            }

            internal unsafe bool TryPackBatchTrailsJob(
                ParticleSystemRenderer r,
                ParticleSystem ps,
                in View view,
                List<ParticleSystemVertexStream> streams,
                Camera camera,
                long epoch,
                ulong meshHandle,
                int transformVersion,
                long trailTimeBits,
                in Matrix4x4 toWorld,
                in Vector3 emitterScale,
                CameraBatchScratch scratch,
                ref NativeParticleKeyframe[] keys, ref int keyCount,
                ref GradientColorKey[] colorKeys, ref int colorKeyCount,
                ref GradientAlphaKey[] alphaKeys, ref int alphaKeyCount)
            {
                ConfigureStreams(streams);
                if (!ParticleMeshNative.TryPackTrailStreams(streams, out var streamIdsTmp, out int streamCount, out bool fastDefaultUv))
                    return false;

                var drawTrails = scratch.TempDrawTrails;
                ps.RenderTrails(drawTrails);
                int trailCount = drawTrails.Count;
                if (trailCount == 0)
                {
                    CommitNativeTrailBatchResult(r, ps, in view, streams, camera, epoch, meshHandle,
                        transformVersion, trailTimeBits, in toWorld, in emitterScale, default);
                    return true;
                }

                long maxVertsLong = 0, maxIndicesLong = 0;
                long totalPoints = 0, totalRibbon = 0;
                for (int i = 0; i < trailCount; i++)
                {
                    var tr = drawTrails[i];
                    int pc = tr.Points.Count;
                    if (pc == 0) continue;
                    totalPoints += pc;
                    if (tr.Ribbon) totalRibbon += pc;
                    long pts = (long)pc + 1;
                    maxVertsLong += pts * 2;
                    maxIndicesLong += (pts - 1) * 6;
                }
                if (maxVertsLong == 0 || totalPoints == 0)
                {
                    CommitNativeTrailBatchResult(r, ps, in view, streams, camera, epoch, meshHandle,
                        transformVersion, trailTimeBits, in toWorld, in emitterScale, default);
                    return true;
                }
                if (maxVertsLong > Array.MaxLength || maxIndicesLong > Array.MaxLength
                    || scratch.TrailPointCount + totalPoints > Array.MaxLength
                    || scratch.RibbonElemCount + totalRibbon > Array.MaxLength)
                {
                    return false;
                }

                int streamOffset = scratch.StreamCount;
                CameraBatchScratch.Ensure(ref scratch.Streams, streamOffset + streamCount);
                if (streamCount > 0)
                    Array.Copy(streamIdsTmp, 0, scratch.Streams, streamOffset, streamCount);
                scratch.StreamCount += streamCount;

                int tiOffset = scratch.TrailInputCount;
                CameraBatchScratch.Ensure(ref scratch.TrailInputs, tiOffset + trailCount);
                int ptOff = scratch.TrailPointCount;
                CameraBatchScratch.Ensure(ref scratch.TrailPoints, ptOff + (int)totalPoints);
                CameraBatchScratch.Ensure(ref scratch.TrailTimes, ptOff + (int)totalPoints);
                int ribOff = scratch.RibbonElemCount;
                if (totalRibbon > 0)
                {
                    CameraBatchScratch.Ensure(ref scratch.RibbonWidths, ribOff + (int)totalRibbon);
                    CameraBatchScratch.Ensure(ref scratch.RibbonColors, ribOff + (int)totalRibbon);
                }

                for (int i = 0; i < trailCount; i++)
                {
                    var tr = drawTrails[i];
                    int pc = tr.Points.Count;
                    uint tFlags = 0;
                    if (tr.Ribbon) tFlags |= ParticleMeshNative.TrailInputRibbon;
                    if (tr.Orphan) tFlags |= ParticleMeshNative.TrailInputOrphan;
                    scratch.TrailInputs[tiOffset + i] = new NativeTrailInput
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
                        Flags = tFlags,
                    };
                    if (pc > 0)
                    {
                        CollectionsMarshal.AsSpan(tr.Points).CopyTo(scratch.TrailPoints.AsSpan(ptOff, pc));
                        CollectionsMarshal.AsSpan(tr.Times).CopyTo(scratch.TrailTimes.AsSpan(ptOff, pc));
                        ptOff += pc;
                        if (tr.Ribbon)
                        {
                            CollectionsMarshal.AsSpan(tr.Widths).CopyTo(scratch.RibbonWidths.AsSpan(ribOff, pc));
                            CollectionsMarshal.AsSpan(tr.Colors).CopyTo(scratch.RibbonColors.AsSpan(ribOff, pc));
                            ribOff += pc;
                        }
                    }
                }
                scratch.TrailInputCount = tiOffset + trailCount;
                scratch.TrailPointCount = ptOff;
                scratch.RibbonElemCount = ribOff;

                var T = ps.m_Trails;
                float uniformScale = Mathf.Pow(Mathf.Abs(emitterScale.x * emitterScale.y * emitterScale.z), 1f / 3f);
                bool meshMode = r.m_RenderMode == ParticleSystemRenderMode.Mesh;
                float maximumSize = ps.m_Main.startSizeX.MaxValue;
                if (ps.m_Main.startSize3D)
                    maximumSize = meshMode
                        ? Mathf.Pow(maximumSize * ps.m_Main.startSizeY.MaxValue * ps.m_Main.startSizeZ.MaxValue, 1f / 3f)
                        : Mathf.Sqrt(maximumSize * ps.m_Main.startSizeY.MaxValue);

                NativeParticleCurve widthCurve = default;
                ParticleNative.PackModuleCurve(in T.widthOverTrail, T.widthOverTrail.mode, ref widthCurve, ref keys, ref keyCount);
                NativeParticleGradient colorGrad = default;
                ParticleMeshNative.PackMinMaxGradient(in T.colorOverTrail, ref colorGrad,
                    ref colorKeys, ref colorKeyCount, ref alphaKeys, ref alphaKeyCount);

                uint flags = 0;
                if (Compat.ParticleTrailsAndBakeMeasured) flags |= ParticleMeshNative.TrailFlagMeasured;
                if (QualitySettings.activeColorSpace == ColorSpace.Linear) flags |= ParticleMeshNative.TrailFlagLinear;
                if (T.worldSpace) flags |= ParticleMeshNative.TrailFlagWorldSpace;
                if (ps.m_Main.simulationSpace == ParticleSystemSimulationSpace.World) flags |= ParticleMeshNative.TrailFlagSimWorld;
                if (T.sizeAffectsWidth) flags |= ParticleMeshNative.TrailFlagSizeAffectsWidth;
                if (m_StreamNormals) flags |= ParticleMeshNative.TrailFlagStreamNormals;
                if (m_StreamTangents) flags |= ParticleMeshNative.TrailFlagStreamTangents;
                if (m_StreamColors) flags |= ParticleMeshNative.TrailFlagStreamColors;
                if (fastDefaultUv) flags |= ParticleMeshNative.TrailFlagFastDefaultUv;

                int uvChannels = (m_StreamFloats + 3) / 4;
                int cfgIdx = scratch.TrailCfgCount++;
                CameraBatchScratch.Ensure(ref scratch.TrailCfgs, scratch.TrailCfgCount);
                scratch.TrailCfgs[cfgIdx] = new NativeTrailBuildConfig
                {
                    Flags = flags,
                    TextureMode = (byte)T.textureMode,
                    StreamCount = (byte)streamCount,
                    UvChannelCount = (byte)uvChannels,
                    ToWorld = toWorld,
                    TrailTime = ps.m_TrailTime,
                    UniformScale = uniformScale,
                    MaximumSize = maximumSize,
                    TextureScaleX = T.textureScale.x,
                    View = ParticleMeshNative.PackView(in view),
                    WidthOverTrail = widthCurve,
                    ColorOverTrail = colorGrad,
                };

                int jobIdx = scratch.JobCount++;
                CameraBatchScratch.Ensure(ref scratch.Jobs, scratch.JobCount);
                CameraBatchScratch.Ensure(ref scratch.Pending, scratch.JobCount);
                scratch.Jobs[jobIdx] = new NativeParticleMeshBatchJob
                {
                    MeshHandle = meshHandle,
                    NeededVerts = (uint)maxVertsLong,
                    NeededIndices = (uint)maxIndicesLong,
                    CfgIndex = (uint)cfgIdx,
                    StreamOffset = (uint)streamOffset,
                    TrailInputOffset = (uint)tiOffset,
                    TrailInputCount = (uint)trailCount,
                    Kind = NativeParticleMeshBatchJob.KindTrails,
                    UvChannelMask = ComputeUvChannelMask(),
                };
                scratch.Pending[jobIdx] = new PendingBatchJob
                {
                    Renderer = r,
                    System = ps,
                    MeshHandle = meshHandle,
                    TransformVersion = transformVersion,
                    TrailTimeBits = trailTimeBits,
                    ToWorld = toWorld,
                    EmitterScale = emitterScale,
                    TrailStreams = streams,
                    IsTrail = true,
                };
                return true;
            }
        }
    }
}
