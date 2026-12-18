using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine.Rendering;

namespace UnityEngine
{
    public sealed partial class ParticleSystemRenderer
    {
        internal sealed partial class Geometry
        {
            static int CountActiveParticles(ParticleSystem ps)
            {
                int total = ps.m_Count;
                if (!ps.HasAliveTrails) return total;
                int count = 0;
                var arr = ps.m_Particles;
                for (int i = 0; i < total; i++)
                    if (!arr[i].IsTrailCarrier) count++;
                return count;
            }

            void PrepareStreamingMesh(Mesh mesh, int vertexCount, int indexCount, out Mesh.SubMesh sub)
            {
                int length = Mesh.StreamCapacity(mesh.m_Vertices.Length, vertexCount);
                if (mesh.m_Vertices.Length != length) mesh.m_Vertices = new Vector3[length];
                if (m_StreamNormals)
                {
                    if (mesh.m_Normals == null || mesh.m_Normals.Length != length)
                        mesh.m_Normals = new Vector3[length];
                }
                else mesh.m_Normals = null;

                if (m_StreamTangents)
                {
                    if (mesh.m_Tangents == null || mesh.m_Tangents.Length != length)
                        mesh.m_Tangents = new Vector4[length];
                }
                else mesh.m_Tangents = null;

                if (m_StreamColors)
                {
                    if (mesh.m_Colors == null || mesh.m_Colors.Length != length)
                        mesh.m_Colors = new Color32[length];
                }
                else mesh.m_Colors = null;

                for (int ch = 0; ch < 8; ch++)
                {
                    int dim = m_Streams == null ? (ch == 0 ? 2 : 0) : m_ChannelDimensions[ch];
                    if (dim == 0)
                    {
                        mesh.m_UVs[ch] = null;
                        mesh.m_UVDimensions[ch] = 0;
                        continue;
                    }
                    if (mesh.m_UVs[ch] == null || mesh.m_UVs[ch].Length != length)
                        mesh.m_UVs[ch] = new Vector4[length];
                    mesh.m_UVDimensions[ch] = dim;
                }

                if (mesh.m_SubMeshes.Count != 1)
                {
                    mesh.m_SubMeshes.Clear();
                    mesh.m_SubMeshes.Add(new Mesh.SubMesh());
                }
                sub = mesh.m_SubMeshes[0];
                int idxLen = Mesh.StreamCapacity(sub.Indices.Length, indexCount);
                if (sub.Indices.Length != idxLen) sub.Indices = new int[idxLen];
                sub.Topology = MeshTopology.Triangles;
                sub.BaseVertex = 0;
            }

            /// <summary>Updates <see cref="Mesh.indexFormat"/> to match the final emitted vertex count
            /// without discarding the triangle indices already written into <paramref name="writtenIndices"/>.</summary>
            static void SyncStreamingIndexFormat(Mesh mesh, int[] writtenIndices, bool index32)
            {
                var desired = index32 ? IndexFormat.UInt32 : IndexFormat.UInt16;
                if (mesh.indexFormat != desired)
                {
                    mesh.indexFormat = desired;
                    var sub = mesh.m_SubMeshes[0];
                    sub.Indices = writtenIndices;
                    sub.Topology = MeshTopology.Triangles;
                    sub.BaseVertex = 0;
                }
            }

            void PrepareGeometryUvBuffers(int channels, bool meshUv1)
            {
                int uvCount = meshUv1 ? Math.Max(channels, 2) : channels;
                for (int ch = 0; ch < uvCount; ch++)
                {
                    if (m_PackedUvs[ch] == null || m_PackedUvs[ch].Length < Positions.Length)
                        Array.Resize(ref m_PackedUvs[ch], Positions.Length);
                }
            }

            void ReserveBakeMetadata(int particles)
            {
                int minLen = Math.Min(
                    Math.Min(ParticleFirst.Length, m_ParticleFirstIndex.Length),
                    Math.Min(m_ParticleCentres.Length, m_ParticleTransforms.Length));
                if (minLen < particles)
                {
                    int cap = Math.Max(particles, Math.Max(ParticleFirst.Length, 16) * 2);
                    if (ParticleFirst.Length < cap) Array.Resize(ref ParticleFirst, cap);
                    if (m_ParticleFirstIndex.Length < cap) Array.Resize(ref m_ParticleFirstIndex, cap);
                    if (m_ParticleCentres.Length < cap) Array.Resize(ref m_ParticleCentres, cap);
                    if (m_ParticleTransforms.Length < cap) Array.Resize(ref m_ParticleTransforms, cap);
                }
            }

            bool TryPackParticleBuildParams(
                ParticleSystemRenderer r,
                ParticleSystem ps,
                in View view,
                in Matrix4x4 toWorld,
                out NativeParticleBuildConfig cfg,
                out NativeParticleCurve[] curves,
                out NativeParticleKeyframe[] keys,
                out int keyCount,
                out NativeParticleGradient[] gradients,
                out GradientColorKey[] colorKeys,
                out int colorKeyCount,
                out GradientAlphaKey[] alphaKeys,
                out int alphaKeyCount,
                out Vector4[] spriteRects,
                out int spriteRectCount,
                out byte[] streamIds,
                out bool fastDefaultUv)
            {
                cfg = default;
                curves = null;
                keys = null;
                keyCount = 0;
                gradients = null;
                colorKeys = null;
                colorKeyCount = 0;
                alphaKeys = null;
                alphaKeyCount = 0;
                spriteRects = null;
                spriteRectCount = 0;
                streamIds = null;
                fastDefaultUv = false;

                if (!ParticleMeshNative.TryPackParticleStreams(
                    m_Streams, m_MeshUv1,
                    out streamIds, out int streamCount,
                    out fastDefaultUv, out bool needNextUv, out bool needCustom1, out bool needCustom2))
                {
                    return false;
                }

                var sheet = ps.m_TextureSheet;
                if (sheet.enabled && sheet.mode == ParticleSystemAnimationMode.Sprites)
                {
                    int sc = sheet.sprites.Count;
                    spriteRects = ParticleMeshNative.EnsureSpriteRects(sc);
                    spriteRectCount = sc;
                    PackSheetSpriteRects(sheet, spriteRects, 0);
                }

                curves = ParticleNative.EnsureCurves(ParticleMeshNative.MeshCurveSlots);
                keys = ParticleNative.EnsureKeys(0);
                keyCount = 0;
                gradients = ParticleMeshNative.EnsureGradients(ParticleMeshNative.MeshGradientSlots);
                colorKeys = ParticleMeshNative.EnsureColorKeys(0);
                colorKeyCount = 0;
                alphaKeys = ParticleMeshNative.EnsureAlphaKeys(0);
                alphaKeyCount = 0;

                var scale = ps.EmitterScale();
                cfg = PackParticleBuildConfig(
                    r, ps, in view, in toWorld, in scale, Baking,
                    streamCount, fastDefaultUv, needNextUv, needCustom1, needCustom2,
                    curves, 0, ref keys, ref keyCount,
                    gradients, 0, ref colorKeys, ref colorKeyCount, ref alphaKeys, ref alphaKeyCount);
                return true;
            }

            internal static void PackSheetSpriteRects(ParticleSystem.TextureSheetData sheet, Vector4[] dst, int offset)
            {
                var sprites = sheet.sprites;
                int sc = sprites.Count;
                for (int i = 0; i < sc; i++)
                {
                    var sprite = sprites[i];
                    var tex = sprite != null ? sprite.texture : null;
                    if (tex == null || tex.width == 0 || tex.height == 0)
                    {
                        dst[offset + i] = new Vector4(0f, 0f, 1f, 1f);
                        continue;
                    }
                    if (!s_WarnedFlippedSheetSprite && sprite.packed && sprite.packingRotation != SpritePackingRotation.None)
                    {
                        s_WarnedFlippedSheetSprite = true;
                        Debug.LogWarning($"Unbound: Texture Sheet Animation sprite {sprite.name} is flipped in its sprite atlas; particles draw it unflipped (unmeasured)");
                    }
                    var tr = sprite.textureRect;
                    var space = sprite.RectSpace;
                    dst[offset + i] = new Vector4(tr.x / space.x, tr.y / space.y, tr.width / space.x, tr.height / space.y);
                }
            }

            internal NativeParticleBuildConfig PackParticleBuildConfig(
                ParticleSystemRenderer r,
                ParticleSystem ps,
                in View view,
                in Matrix4x4 toWorld,
                in Vector3 scale,
                bool baking,
                int streamCount,
                bool fastDefaultUv,
                bool needNextUv,
                bool needCustom1,
                bool needCustom2,
                NativeParticleCurve[] curves,
                int curveOffset,
                ref NativeParticleKeyframe[] keys,
                ref int keyCount,
                NativeParticleGradient[] gradients,
                int gradOffset,
                ref GradientColorKey[] colorKeys,
                ref int colorKeyCount,
                ref GradientAlphaKey[] alphaKeys,
                ref int alphaKeyCount)
            {
                var sheet = ps.m_TextureSheet;
                uint flags = 0;
                if (Compat.ParticleTrailsAndBakeMeasured) flags |= ParticleMeshNative.BuildFlagMeasured;
                if (r.m_ApplyActiveColorSpace && QualitySettings.activeColorSpace == ColorSpace.Linear) flags |= ParticleMeshNative.BuildFlagLinear;
                if (baking) flags |= ParticleMeshNative.BuildFlagBaking | ParticleMeshNative.BuildFlagWriteBakeMeta;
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

                var systemRotation = ps.transform.rotation;
                var localFrame = hierarchyLocal
                    ? LinearPart(toWorld) : Matrix4x4.TRS(Vector3.zero, systemRotation, scale);
                var outputRotation = r.m_RenderMode == ParticleSystemRenderMode.Stretch ? toWorld.rotation : Quaternion.identity;

                int uvChannels = (m_StreamFloats + 3) / 4;
                if (m_MeshUv1) uvChannels = Math.Max(uvChannels, 2);

                return new NativeParticleBuildConfig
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
                    SheetUvChannelMask = (byte)((int)sheet.uvChannelMask & 0x0F),
                    ToWorld = toWorld,
                    LocalFrame = localFrame,
                    EmitterScale = scale,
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
            }

            internal NativeTrailBuildConfig PackTrailBuildConfig(
                ParticleSystemRenderer r,
                ParticleSystem ps,
                in View view,
                in Matrix4x4 toWorld,
                in Vector3 scale,
                int streamCount,
                bool fastDefaultUv,
                ref NativeParticleKeyframe[] keys,
                ref int keyCount,
                ref GradientColorKey[] colorKeys,
                ref int colorKeyCount,
                ref GradientAlphaKey[] alphaKeys,
                ref int alphaKeyCount)
            {
                var T = ps.m_Trails;
                float uniformScale = Mathf.Pow(Mathf.Abs(scale.x * scale.y * scale.z), 1f / 3f);
                bool meshMode = r != null && r.m_RenderMode == ParticleSystemRenderMode.Mesh;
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
                if ((r == null || r.m_ApplyActiveColorSpace) && QualitySettings.activeColorSpace == ColorSpace.Linear) flags |= ParticleMeshNative.TrailFlagLinear;
                if (T.worldSpace) flags |= ParticleMeshNative.TrailFlagWorldSpace;
                if (ps.m_Main.simulationSpace == ParticleSystemSimulationSpace.World) flags |= ParticleMeshNative.TrailFlagSimWorld;
                if (T.sizeAffectsWidth) flags |= ParticleMeshNative.TrailFlagSizeAffectsWidth;
                if (m_StreamNormals) flags |= ParticleMeshNative.TrailFlagStreamNormals;
                if (m_StreamTangents) flags |= ParticleMeshNative.TrailFlagStreamTangents;
                if (m_StreamColors) flags |= ParticleMeshNative.TrailFlagStreamColors;
                if (fastDefaultUv) flags |= ParticleMeshNative.TrailFlagFastDefaultUv;

                int uvChannels = (m_StreamFloats + 3) / 4;
                return new NativeTrailBuildConfig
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
            }

            byte ComputeUvChannelMask()
            {
                byte mask = 0;
                for (int ch = 0; ch < 8; ch++)
                {
                    int dim = m_Streams == null ? (ch == 0 ? 2 : 0) : m_ChannelDimensions[ch];
                    if (dim > 0) mask |= (byte)(1 << ch);
                }
                return mask;
            }

            long m_LastNativeRenderEpoch;
            Camera m_LastNativeCamera;
            ulong m_LastNativeBufferId;
            ulong m_LastNativeMeshHandle;
            int m_LastNativeStateVersion;
            int m_LastNativeSettingsVersion;
            int m_LastNativeTransformVersion;
            ulong m_LastNativeSourceMeshesHash;
            int m_LastNativeParticleCount;
            ParticleSystemRenderMode m_LastNativeRenderMode;
            ParticleSystemSortMode m_LastNativeSortMode;
            Matrix4x4 m_LastNativeToWorld;
            View m_LastNativeView;
            int m_LastNativeStreamsCount;
            int m_LastNativeTrailCount;
            long m_LastNativeTrailTimeBits;
            Vector3 m_LastNativeEmitterScale;
            bool m_LastNativeBuilt;
            bool m_LastNativeBuiltViaBatch;

            internal static ulong SourceMeshesStamp(ParticleSystemRenderer r)
            {
                if (r.m_RenderMode != ParticleSystemRenderMode.Mesh) return 0;
                ulong h = 14695981039346656037UL;
                var meshes = r.m_Meshes;
                for (int i = 0; i < meshes.Count; i++)
                {
                    var m = meshes[i];
                    ulong v = m != null ? ((ulong)(uint)m.GetInstanceID() << 32) | (uint)m.m_ContentVersion : 0UL;
                    h = (h ^ v) * 1099511628211UL;
                }
                return h;
            }

            internal bool IsNativeMainCacheHit(
                ParticleSystemRenderer r,
                ParticleSystem ps,
                in View view,
                Camera camera,
                long epoch,
                ulong candidateHandle,
                ulong bufferId,
                int transformVersion,
                ulong sourceMeshesStamp,
                in Matrix4x4 toWorld,
                in Vector3 emitterScale)
            {
                return epoch > 0
                    && m_LastNativeRenderEpoch == epoch
                    && ReferenceEquals(m_LastNativeCamera, camera)
                    && (m_LastNativeBuiltViaBatch || (bufferId != 0 && m_LastNativeBufferId == bufferId))
                    && m_LastNativeMeshHandle == candidateHandle
                    && m_LastNativeStateVersion == ps.m_ParticleStateVersion
                    && m_LastNativeSettingsVersion == r.m_SettingsVersion
                    && m_LastNativeTransformVersion == transformVersion
                    && m_LastNativeSourceMeshesHash == sourceMeshesStamp
                    && m_LastNativeParticleCount == ps.m_Count
                    && m_LastNativeRenderMode == r.m_RenderMode
                    && m_LastNativeSortMode == r.m_SortMode
                    && m_LastNativeStreamsCount == r.m_VertexStreams.Count
                    && View.SameMatrixBits(in m_LastNativeToWorld, in toWorld)
                    && View.SameVector3Bits(in m_LastNativeEmitterScale, in emitterScale)
                    && m_LastNativeView.ExactEquals(in view);
            }

            internal void CommitNativeMainBatchResult(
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
                in NativeParticleMeshResult nativeRes,
                Texture spriteTexture)
            {
                VertexCount = (int)nativeRes.VertexCount;
                IndexCount = (int)nativeRes.IndexCount;
                ParticleCount = (int)nativeRes.ParticleCount;
                Center = nativeRes.Center;
                Texture = spriteTexture;
                m_LastNativeRenderEpoch = epoch;
                m_LastNativeCamera = camera;
                m_LastNativeBufferId = 0;
                m_LastNativeMeshHandle = meshHandle;
                m_LastNativeStateVersion = ps.m_ParticleStateVersion;
                m_LastNativeSettingsVersion = r.m_SettingsVersion;
                m_LastNativeTransformVersion = transformVersion;
                m_LastNativeSourceMeshesHash = sourceMeshesStamp;
                m_LastNativeParticleCount = ps.m_Count;
                m_LastNativeRenderMode = r.m_RenderMode;
                m_LastNativeSortMode = r.m_SortMode;
                m_LastNativeStreamsCount = r.m_VertexStreams.Count;
                m_LastNativeToWorld = toWorld;
                m_LastNativeEmitterScale = emitterScale;
                m_LastNativeView = view;
                m_LastNativeBuilt = VertexCount > 0;
                m_LastNativeBuiltViaBatch = true;
            }

            /// <summary>Builds particle geometry straight into a reusable native Rust staging buffer
            /// and uploads it to a per-camera native mesh handle with zero managed <see cref="Mesh"/>
            /// or vertex/index array round-trips.</summary>
            internal bool BuildAndUploadNative(ParticleSystemRenderer r, ParticleSystem ps, View view, Camera camera, out ulong meshHandle)
            {
                meshHandle = 0;
                ulong candidateHandle = r.MeshHandleFor(camera);
                long epoch = FrameBuilder.s_CameraRenderEpoch;
                int transformVersion = ps.m_GameObject != null ? ps.m_GameObject.m_Transform.SyncedVersion : 0;
                ulong sourceMeshesStamp = SourceMeshesStamp(r);
                var toWorld = ps.SimulationToWorld();
                var emitterScale = ps.EmitterScale();
                if (IsNativeMainCacheHit(r, ps, in view, camera, epoch, candidateHandle,
                    m_LastNativeBuiltViaBatch ? 0UL : r.m_NativeMeshBufferId,
                    transformVersion, sourceMeshesStamp, in toWorld, in emitterScale))
                {
                    if (!m_LastNativeBuilt) return false;
                    meshHandle = candidateHandle;
                    return true;
                }
                ulong bufferId = r.EnsureNativeMeshBuffer();
                if (bufferId == 0) return false;
                if (!TryBuildNativeCore(r, ps, in view, toWorld, isStreaming: false, streamingCamera: null,
                    nativeBufferId: bufferId, out _, out bool built))
                    return false;
                m_LastNativeRenderEpoch = epoch;
                m_LastNativeCamera = camera;
                m_LastNativeBufferId = bufferId;
                m_LastNativeMeshHandle = candidateHandle;
                m_LastNativeStateVersion = ps.m_ParticleStateVersion;
                m_LastNativeSettingsVersion = r.m_SettingsVersion;
                m_LastNativeTransformVersion = transformVersion;
                m_LastNativeSourceMeshesHash = sourceMeshesStamp;
                m_LastNativeParticleCount = ps.m_Count;
                m_LastNativeRenderMode = r.m_RenderMode;
                m_LastNativeSortMode = r.m_SortMode;
                m_LastNativeStreamsCount = r.m_VertexStreams.Count;
                m_LastNativeToWorld = toWorld;
                m_LastNativeEmitterScale = emitterScale;
                m_LastNativeView = view;
                m_LastNativeBuilt = built;
                m_LastNativeBuiltViaBatch = false;
                if (!built) return false;
                meshHandle = candidateHandle;
                Native.UploadParticleMeshNative(meshHandle, bufferId);
                return true;
            }

            /// <summary>Builds particle geometry directly into a streaming camera mesh using the
            /// native particle mesh builder.</summary>
            internal bool BuildAndWriteStreaming(ParticleSystemRenderer r, ParticleSystem ps, View view, Camera camera, out Mesh mesh)
            {
                mesh = null;
                if (!TryBuildNativeCore(r, ps, in view, null, isStreaming: true, streamingCamera: camera,
                    nativeBufferId: 0, out mesh, out bool built))
                    throw new InvalidOperationException("Unbound: native particle mesh builder is not available.");
                return built;
            }

            /// <summary>Executes <see cref="Build"/> natively into <see cref="Geometry"/>'s own buffers.</summary>
            bool TryBuildNative(ParticleSystemRenderer r, ParticleSystem ps, in View view, Matrix4x4? simulationPose, out bool built) =>
                TryBuildNativeCore(r, ps, in view, simulationPose, isStreaming: false, streamingCamera: null,
                    nativeBufferId: 0, out _, out built);

            bool TryBuildNativeCore(
                ParticleSystemRenderer r,
                ParticleSystem ps,
                in View view,
                Matrix4x4? simulationPose,
                bool isStreaming,
                Camera streamingCamera,
                ulong nativeBufferId,
                out Mesh streamingMesh,
                out bool built)
            {
                m_LastNativeRenderEpoch = 0;
                streamingMesh = null;
                built = false;
                if (!ParticleMeshNative.Enabled) return false;
                ConfigureStreams(r.m_VertexStreams);
                if (r.m_RenderMode == ParticleSystemRenderMode.Mesh && !r.m_CustomVertexStreams)
                    ConfigureMeshLayout(r.m_Meshes);
                r.RequestStreams(ps);
                VertexCount = 0;
                IndexCount = 0;
                ParticleCount = 0;
                Texture = null;
                m_SourceIndex32 = false;

                int total = ps.m_Count;
                if (total == 0) { built = false; return true; }

                var sheet = ps.m_TextureSheet;
                if (sheet.enabled && sheet.mode == ParticleSystemAnimationMode.Sprites)
                {
                    var sprites = sheet.sprites;
                    for (int i = 0; i < sprites.Count; i++)
                    {
                        var sp = sprites[i];
                        if (sp != null) { Texture = sp.texture; break; }
                    }
                }

                int activeCount = CountActiveParticles(ps);
                if (activeCount == 0) { built = false; return true; }

                bool isMesh = r.m_RenderMode == ParticleSystemRenderMode.Mesh;
                List<Mesh> liveMeshes = null;
                long neededVertsLong, neededIndicesLong;
                if (isMesh)
                {
                    liveMeshes = m_LiveMeshes;
                    liveMeshes.Clear();
                    var srcMeshes = r.m_Meshes;
                    for (int i = 0; i < srcMeshes.Count; i++)
                    {
                        var m = srcMeshes[i];
                        if (m != null)
                        {
                            liveMeshes.Add(m);
                            m_SourceIndex32 |= m.indexFormat == IndexFormat.UInt32;
                        }
                    }
                    if (liveMeshes.Count == 0) { built = false; return true; }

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
                if (neededVertsLong > Array.MaxLength || neededIndicesLong > Array.MaxLength)
                    return false;
                int neededVerts = (int)neededVertsLong;
                int neededIndices = (int)neededIndicesLong;

                var toWorld = simulationPose ?? ps.SimulationToWorld();
                if (!TryPackParticleBuildParams(
                    r, ps, in view, in toWorld,
                    out var cfg, out var curves, out var keys, out int keyCount,
                    out var gradients, out var colorKeys, out int colorKeyCount,
                    out var alphaKeys, out int alphaKeyCount,
                    out var spriteRects, out int spriteRectCount,
                    out var streamIds, out bool fastDefaultUv))
                {
                    return false;
                }

                if (nativeBufferId != 0)
                {
                    if (neededVerts == 0) { built = false; return true; }
                    byte uvMask = ComputeUvChannelMask();
                    NativeParticleMeshResult nativeRes;
                    bool nativeOk = isMesh
                        ? ParticleMeshNative.TryBuildMeshesNative(
                            nativeBufferId, neededVerts, neededIndices, uvMask,
                            ps.m_Particles, total, in cfg,
                            curves, keys, keyCount,
                            gradients, colorKeys, colorKeyCount, alphaKeys, alphaKeyCount,
                            spriteRects, spriteRectCount, streamIds,
                            ps.m_Custom[0], ps.m_Custom[1],
                            liveMeshes, out nativeRes)
                        : ParticleMeshNative.TryBuildQuadsNative(
                            nativeBufferId, neededVerts, neededIndices, uvMask,
                            ps.m_Particles, total, in cfg,
                            curves, keys, keyCount,
                            gradients, colorKeys, colorKeyCount, alphaKeys, alphaKeyCount,
                            spriteRects, spriteRectCount, streamIds,
                            ps.m_Custom[0], ps.m_Custom[1], out nativeRes);
                    if (!nativeOk) return false;
                    VertexCount = (int)nativeRes.VertexCount;
                    IndexCount = (int)nativeRes.IndexCount;
                    ParticleCount = (int)nativeRes.ParticleCount;
                    Center = nativeRes.Center;
                    built = VertexCount > 0;
                    return true;
                }

                Vector3[] outPos, outNrm;
                Vector4[] outTan;
                Color32[] outCol;
                Vector4[] outUv0, outUv1, outUv2, outUv3, outUv4, outUv5, outUv6, outUv7;
                int[] outIdx;
                int[] outPF = null, outPFI = null;
                Vector3[] outPC = null;
                Matrix4x4[] outPT = null;

                if (isStreaming)
                {
                    if (neededVerts == 0) { built = false; return true; }
                    streamingMesh = r.MeshFor(streamingCamera);
                    PrepareStreamingMesh(streamingMesh, neededVerts, neededIndices, out var sub);
                    outPos = streamingMesh.m_Vertices;
                    outNrm = streamingMesh.m_Normals;
                    outTan = streamingMesh.m_Tangents;
                    outCol = streamingMesh.m_Colors;
                    outUv0 = streamingMesh.m_UVs[0];
                    outUv1 = streamingMesh.m_UVs[1];
                    outUv2 = streamingMesh.m_UVs[2];
                    outUv3 = streamingMesh.m_UVs[3];
                    outUv4 = streamingMesh.m_UVs[4];
                    outUv5 = streamingMesh.m_UVs[5];
                    outUv6 = streamingMesh.m_UVs[6];
                    outUv7 = streamingMesh.m_UVs[7];
                    outIdx = sub.Indices;
                }
                else
                {
                    Reserve(neededVerts, neededIndices);
                    int uvChannels = (m_StreamFloats + 3) / 4;
                    PrepareGeometryUvBuffers(uvChannels, m_MeshUv1);
                    if (Baking)
                    {
                        ReserveBakeMetadata(activeCount);
                        outPF = ParticleFirst;
                        outPFI = m_ParticleFirstIndex;
                        outPC = m_ParticleCentres;
                        outPT = isMesh ? m_ParticleTransforms : null;
                    }
                    outPos = Positions;
                    outNrm = Normals;
                    outTan = Tangents;
                    outCol = Colors;
                    cfg.Flags |= ParticleMeshNative.BuildFlagStreamNormals
                        | ParticleMeshNative.BuildFlagStreamTangents
                        | ParticleMeshNative.BuildFlagStreamColors;
                    outUv0 = uvChannels >= 1 ? m_PackedUvs[0] : null;
                    outUv1 = (uvChannels >= 2 || m_MeshUv1) ? m_PackedUvs[1] : null;
                    outUv2 = uvChannels >= 3 ? m_PackedUvs[2] : null;
                    outUv3 = uvChannels >= 4 ? m_PackedUvs[3] : null;
                    outUv4 = uvChannels >= 5 ? m_PackedUvs[4] : null;
                    outUv5 = uvChannels >= 6 ? m_PackedUvs[5] : null;
                    outUv6 = uvChannels >= 7 ? m_PackedUvs[6] : null;
                    outUv7 = uvChannels >= 8 ? m_PackedUvs[7] : null;
                    outIdx = Indices;
                }

                NativeParticleMeshResult res;
                bool ok = isMesh
                    ? ParticleMeshNative.TryBuildMeshes(
                        ps.m_Particles, total, in cfg,
                        curves, keys, keyCount,
                        gradients, colorKeys, colorKeyCount, alphaKeys, alphaKeyCount,
                        spriteRects, spriteRectCount, streamIds,
                        ps.m_Custom[0], ps.m_Custom[1],
                        liveMeshes,
                        outPos, outNrm, outTan, outCol,
                        outUv0, outUv1, outUv2, outUv3, outUv4, outUv5, outUv6, outUv7,
                        outIdx, outPF, outPFI, outPC, outPT, out res)
                    : ParticleMeshNative.TryBuildQuads(
                        ps.m_Particles, total, in cfg,
                        curves, keys, keyCount,
                        gradients, colorKeys, colorKeyCount, alphaKeys, alphaKeyCount,
                        spriteRects, spriteRectCount, streamIds,
                        ps.m_Custom[0], ps.m_Custom[1],
                        outPos, outNrm, outTan, outCol,
                        outUv0, outUv1, outUv2, outUv3, outUv4, outUv5, outUv6, outUv7,
                        outIdx, outPF, outPFI, outPC, out res);

                if (!ok) return false;

                VertexCount = (int)res.VertexCount;
                IndexCount = (int)res.IndexCount;
                ParticleCount = (int)res.ParticleCount;
                Center = res.Center;

                if (isStreaming)
                {
                    if (VertexCount == 0) { built = false; return true; }
                    SyncStreamingIndexFormat(streamingMesh, outIdx, Index32);
                    streamingMesh.m_IndicesVersion++;
                    streamingMesh.FinishStreamedWrite(VertexCount, IndexCount, streaming: true);
                }
                else if (fastDefaultUv && VertexCount > 0 && outUv0 != null)
                {
                    Array.Copy(outUv0, Uvs, VertexCount);
                }

                built = VertexCount > 0;
                return true;
            }

            internal bool IsNativeTrailCacheHit(
                ParticleSystemRenderer r,
                ParticleSystem ps,
                in View view,
                List<ParticleSystemVertexStream> streams,
                Camera camera,
                long epoch,
                ulong candidateHandle,
                ulong bufferId,
                int transformVersion,
                long trailTimeBits,
                in Matrix4x4 toWorld,
                in Vector3 emitterScale)
            {
                return epoch > 0
                    && m_LastNativeRenderEpoch == epoch
                    && ReferenceEquals(m_LastNativeCamera, camera)
                    && (m_LastNativeBuiltViaBatch || (bufferId != 0 && m_LastNativeBufferId == bufferId))
                    && m_LastNativeMeshHandle == candidateHandle
                    && m_LastNativeStateVersion == ps.m_ParticleStateVersion
                    && m_LastNativeSettingsVersion == r.m_SettingsVersion
                    && m_LastNativeTransformVersion == transformVersion
                    && m_LastNativeParticleCount == ps.m_Count
                    && m_LastNativeTrailCount == ps.m_TrailList.Count
                    && m_LastNativeTrailTimeBits == trailTimeBits
                    && m_LastNativeStreamsCount == (streams != null ? streams.Count : 0)
                    && View.SameMatrixBits(in m_LastNativeToWorld, in toWorld)
                    && View.SameVector3Bits(in m_LastNativeEmitterScale, in emitterScale)
                    && m_LastNativeView.ExactEquals(in view);
            }

            internal void CommitNativeTrailBatchResult(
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
                in NativeParticleMeshResult nativeRes)
            {
                VertexCount = (int)nativeRes.VertexCount;
                IndexCount = (int)nativeRes.IndexCount;
                Center = nativeRes.Center;
                Texture = null;
                m_LastNativeRenderEpoch = epoch;
                m_LastNativeCamera = camera;
                m_LastNativeBufferId = 0;
                m_LastNativeMeshHandle = meshHandle;
                m_LastNativeStateVersion = ps.m_ParticleStateVersion;
                m_LastNativeSettingsVersion = r.m_SettingsVersion;
                m_LastNativeTransformVersion = transformVersion;
                m_LastNativeParticleCount = ps.m_Count;
                m_LastNativeTrailCount = ps.m_TrailList.Count;
                m_LastNativeTrailTimeBits = trailTimeBits;
                m_LastNativeStreamsCount = streams != null ? streams.Count : 0;
                m_LastNativeToWorld = toWorld;
                m_LastNativeEmitterScale = emitterScale;
                m_LastNativeView = view;
                m_LastNativeBuilt = VertexCount > 0;
                m_LastNativeBuiltViaBatch = true;
            }

            /// <summary>Builds trail/ribbon geometry straight into a reusable native Rust staging
            /// buffer and uploads it to a per-camera native mesh handle with zero managed
            /// <see cref="Mesh"/> or vertex/index array round-trips.</summary>
            internal bool BuildTrailsAndUploadNative(
                ParticleSystemRenderer r,
                ParticleSystem ps,
                View view,
                List<ParticleSystemVertexStream> streams,
                Camera camera,
                out ulong meshHandle)
            {
                meshHandle = 0;
                ulong candidateHandle = r.TrailMeshHandleFor(camera);
                long epoch = FrameBuilder.s_CameraRenderEpoch;
                int transformVersion = ps.m_GameObject != null ? ps.m_GameObject.m_Transform.SyncedVersion : 0;
                long trailTimeBits = BitConverter.DoubleToInt64Bits(ps.m_TrailTime);
                var toWorld = ps.m_Trails.worldSpace ? Matrix4x4.identity : ps.SimulationToWorld();
                var emitterScale = ps.EmitterScale();
                if (IsNativeTrailCacheHit(r, ps, in view, streams, camera, epoch, candidateHandle,
                    m_LastNativeBuiltViaBatch ? 0UL : r.m_NativeTrailBufferId,
                    transformVersion, trailTimeBits, in toWorld, in emitterScale))
                {
                    if (!m_LastNativeBuilt) return false;
                    meshHandle = candidateHandle;
                    return true;
                }
                ulong bufferId = r.EnsureNativeTrailBuffer();
                if (bufferId == 0) return false;
                if (!TryBuildTrailsNativeCore(r, ps, in view, streams, null, isStreaming: false, streamingCamera: null,
                    nativeBufferId: bufferId, out _, out bool built))
                    return false;
                m_LastNativeRenderEpoch = epoch;
                m_LastNativeCamera = camera;
                m_LastNativeBufferId = bufferId;
                m_LastNativeMeshHandle = candidateHandle;
                m_LastNativeStateVersion = ps.m_ParticleStateVersion;
                m_LastNativeSettingsVersion = r.m_SettingsVersion;
                m_LastNativeTransformVersion = transformVersion;
                m_LastNativeParticleCount = ps.m_Count;
                m_LastNativeTrailCount = ps.m_TrailList.Count;
                m_LastNativeTrailTimeBits = trailTimeBits;
                m_LastNativeStreamsCount = streams != null ? streams.Count : 0;
                m_LastNativeToWorld = toWorld;
                m_LastNativeEmitterScale = emitterScale;
                m_LastNativeView = view;
                m_LastNativeBuilt = built;
                m_LastNativeBuiltViaBatch = false;
                if (!built) return false;
                meshHandle = candidateHandle;
                Native.UploadParticleMeshNative(meshHandle, bufferId);
                return true;
            }

            /// <summary>Builds trail/ribbon geometry directly into a streaming camera mesh using
            /// the native trail mesh builder.</summary>
            internal bool BuildTrailsAndWriteStreaming(
                ParticleSystemRenderer r,
                ParticleSystem ps,
                View view,
                List<ParticleSystemVertexStream> streams,
                Camera camera,
                out Mesh mesh)
            {
                mesh = null;
                if (!TryBuildTrailsNativeCore(r, ps, in view, streams, null, isStreaming: true, streamingCamera: camera,
                    nativeBufferId: 0, out mesh, out bool built))
                    throw new InvalidOperationException("Unbound: native particle trail builder is not available.");
                return built;
            }

            bool TryBuildTrailsNative(
                ParticleSystem ps,
                in View view,
                List<ParticleSystemVertexStream> streams,
                Matrix4x4? simulationPose,
                out bool built) =>
                TryBuildTrailsNativeCore(ps.CullingRenderer, ps, in view, streams, simulationPose, isStreaming: false, streamingCamera: null,
                    nativeBufferId: 0, out _, out built);

            bool TryBuildTrailsNativeCore(
                ParticleSystemRenderer r,
                ParticleSystem ps,
                in View view,
                List<ParticleSystemVertexStream> streams,
                Matrix4x4? simulationPose,
                bool isStreaming,
                Camera streamingCamera,
                ulong nativeBufferId,
                out Mesh streamingMesh,
                out bool built)
            {
                m_LastNativeRenderEpoch = 0;
                streamingMesh = null;
                built = false;
                if (!ParticleMeshNative.Enabled) return false;

                ConfigureStreams(streams);
                VertexCount = 0;
                IndexCount = 0;
                Texture = null;
                m_SourceIndex32 = false;

                if (!ParticleMeshNative.TryPackTrailStreams(streams, out var streamIds, out int streamCount, out bool fastDefaultUv))
                    return false;

                ps.RenderTrails(m_DrawTrails);
                int trailCount = m_DrawTrails.Count;
                if (trailCount == 0) { built = false; return true; }

                long maxVertsLong = 0, maxIndicesLong = 0;
                for (int i = 0; i < trailCount; i++)
                {
                    int pc = m_DrawTrails[i].Points.Count;
                    if (pc == 0) continue;
                    long pts = (long)pc + 1;
                    maxVertsLong += pts * 2;
                    maxIndicesLong += (pts - 1) * 6;
                }
                if (maxVertsLong == 0) { built = false; return true; }
                if (maxVertsLong > Array.MaxLength || maxIndicesLong > Array.MaxLength)
                    return false;
                int maxVerts = (int)maxVertsLong;
                int maxIndices = (int)maxIndicesLong;

                var toWorld = simulationPose ?? (ps.m_Trails.worldSpace ? Matrix4x4.identity : ps.SimulationToWorld());
                var scale = ps.EmitterScale();
                var keys = ParticleNative.EnsureKeys(0);
                int keyCount = 0;
                var colorKeys = ParticleMeshNative.EnsureColorKeys(0);
                int ckCount = 0;
                var alphaKeys = ParticleMeshNative.EnsureAlphaKeys(0);
                int akCount = 0;
                var cfg = PackTrailBuildConfig(
                    r, ps, in view, in toWorld, in scale, streamCount, fastDefaultUv,
                    ref keys, ref keyCount, ref colorKeys, ref ckCount, ref alphaKeys, ref akCount);

                if (nativeBufferId != 0)
                {
                    byte uvMask = ComputeUvChannelMask();
                    if (!ParticleMeshNative.TryBuildTrailsNative(
                        nativeBufferId, maxVerts, maxIndices, uvMask,
                        m_DrawTrails, in cfg,
                        keys, keyCount,
                        colorKeys, ckCount, alphaKeys, akCount,
                        streamIds, out var nativeRes))
                    {
                        return false;
                    }
                    VertexCount = (int)nativeRes.VertexCount;
                    IndexCount = (int)nativeRes.IndexCount;
                    Center = nativeRes.Center;
                    built = VertexCount > 0;
                    return true;
                }

                Vector3[] outPos, outNrm;
                Vector4[] outTan;
                Color32[] outCol;
                Vector4[] outUv0, outUv1, outUv2, outUv3, outUv4, outUv5, outUv6, outUv7;
                int[] outIdx;

                if (isStreaming)
                {
                    streamingMesh = r.TrailMeshFor(streamingCamera);
                    PrepareStreamingMesh(streamingMesh, maxVerts, maxIndices, out var sub);
                    outPos = streamingMesh.m_Vertices;
                    outNrm = streamingMesh.m_Normals;
                    outTan = streamingMesh.m_Tangents;
                    outCol = streamingMesh.m_Colors;
                    outUv0 = streamingMesh.m_UVs[0];
                    outUv1 = streamingMesh.m_UVs[1];
                    outUv2 = streamingMesh.m_UVs[2];
                    outUv3 = streamingMesh.m_UVs[3];
                    outUv4 = streamingMesh.m_UVs[4];
                    outUv5 = streamingMesh.m_UVs[5];
                    outUv6 = streamingMesh.m_UVs[6];
                    outUv7 = streamingMesh.m_UVs[7];
                    outIdx = sub.Indices;
                }
                else
                {
                    int uvChannels = cfg.UvChannelCount;
                    Reserve(maxVerts, maxIndices);
                    PrepareGeometryUvBuffers(uvChannels, meshUv1: false);
                    outPos = Positions;
                    outNrm = Normals;
                    outTan = Tangents;
                    outCol = Colors;
                    cfg.Flags |= ParticleMeshNative.TrailFlagStreamNormals
                        | ParticleMeshNative.TrailFlagStreamTangents
                        | ParticleMeshNative.TrailFlagStreamColors;
                    outUv0 = uvChannels >= 1 ? m_PackedUvs[0] : null;
                    outUv1 = uvChannels >= 2 ? m_PackedUvs[1] : null;
                    outUv2 = uvChannels >= 3 ? m_PackedUvs[2] : null;
                    outUv3 = uvChannels >= 4 ? m_PackedUvs[3] : null;
                    outUv4 = uvChannels >= 5 ? m_PackedUvs[4] : null;
                    outUv5 = uvChannels >= 6 ? m_PackedUvs[5] : null;
                    outUv6 = uvChannels >= 7 ? m_PackedUvs[6] : null;
                    outUv7 = uvChannels >= 8 ? m_PackedUvs[7] : null;
                    outIdx = Indices;
                }

                if (!ParticleMeshNative.TryBuildTrails(
                    m_DrawTrails, in cfg,
                    keys, keyCount,
                    colorKeys, ckCount, alphaKeys, akCount,
                    streamIds,
                    outPos, outNrm, outTan, outCol,
                    outUv0, outUv1, outUv2, outUv3, outUv4, outUv5, outUv6, outUv7,
                    outIdx, out var res))
                {
                    return false;
                }

                VertexCount = (int)res.VertexCount;
                IndexCount = (int)res.IndexCount;
                Center = res.Center;

                if (isStreaming)
                {
                    if (VertexCount == 0) { built = false; return true; }
                    SyncStreamingIndexFormat(streamingMesh, outIdx, Index32);
                    streamingMesh.m_IndicesVersion++;
                    streamingMesh.FinishStreamedWrite(VertexCount, IndexCount, streaming: true);
                }
                else if (fastDefaultUv && VertexCount > 0 && outUv0 != null)
                {
                    Array.Copy(outUv0, Uvs, VertexCount);
                }

                built = VertexCount > 0;
                return true;
            }
        }
    }
}
