using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using UnityEngine;

namespace Unbound.Runtime
{
    /// <summary>
    /// The rendering command stream (crates/unbound-render/src/commands.rs): everything that
    /// renders — cameras, command buffers, blits, global shader state — appends commands here in
    /// the order Unity runs them, and the renderer executes them in that order. Recorded commands
    /// are handed over at the end of a frame and before anything that must see their results
    /// (a resource change, a read back).
    /// </summary>
    internal static unsafe class GfxStream
    {
        const byte BeginFrameOp = 1, EndFrameOp = 2, SetTargetOp = 3, ClearOp = 4, ViewportOp = 5,
            CameraOp = 6, GlobalOp = 7, KeywordOp = 8, DrawOp = 9, CopyTextureOp = 10,
            CreateBufferOp = 11, BufferDataOp = 12, ReleaseBufferOp = 13, DispatchOp = 14,
            RenderPipelineOp = 15, PassTagsOp = 16, DepthBiasOp = 17, StateOverrideOp = 18, ColorSpaceOp = 19, AnisotropyOp = 20,
            SetTargetsOp = 21, DrawSetupOp = 22, GenerateMipsOp = 23,
            // Render protocol 7.
            CopyBufferOp = 24, SetCounterOp = 25, CopyCounterOp = 26, DispatchIndirectOp = 27,
            // Render protocol 8 (NativeApi 17).
            DrawIndicesOp = 28,
            // Render protocol 9 (NativeApi 19).
            CopyDepthOp = 29,
            // Render protocol 11 (NativeApi 22); its element meaning from protocol 12 (NativeApi 28).
            MeshInstanceOp = 30, MeshBuffersOp = 31, InstanceMultiplierOp = 32,
            // NativeApi 39.
            ResolveTextureOp = 33,
            // NativeApi 40.
            PluginOp = 34,
            // NativeApi 50.
            ScreenStandInOp = 35,
            // NativeApi 59.
            DotsDrawOp = 36,
            // NativeApi 85.
            DrawShapeOp = 37,
            // NativeApi 94.
            ResolveFramebufferOp = 38,
            // NativeApi 97.
            MipmapLimitOp = 39,
            // NativeApi 102.
            ShadowSamplingModeOp = 40,
            // NativeApi 104.
            DefaultRenderingLayerOp = 41,
            // NativeApi 109.
            SignalFenceOp = 42,
            // NativeApi 112.
            CopyTextureAlphaOp = 43,
            // Per-stream interned string definition: [u32 localId][u32 utf8Len][utf8Bytes].
            DefineStringOp = 44,
            // Hardware GPU instanced batch payload preceding DrawOp.
            InstancedBatchOp = 45,
            // Explicit index range (firstIndex, indexCount, baseVertex) for static-batch coalescing.
            DrawIndexRangeOp = 46,
            // Mirrors GraphicsSettings.useScriptableRenderPipelineBatching.
            SrpBatchingOp = 47,
            // Tags the current frame as Scene View (1) or Game View (0) for multi-viewport editors.
            ViewportTagOp = 48,
            // Desaturates and dims the color attachment of a render target without touching depth.
            DesaturateTargetOp = 49,
            // Publishes a Texture2D or RenderTexture handle into the Editor preview GPU slot.
            PublishEditorPreviewOp = 50,
            // Composites a crisp screen-space selection silhouette outline from a mask onto a target.
            SelectionOutlineOp = 51;

        internal const byte InstancedBatchHasLightmapST = 1;
        internal const byte InstancedBatchHasLodFade = 2;
        internal const byte InstancedBatchHasTerrainPatchData = 4;
        internal const byte InstancedBatchStillMotion = 8;
        const byte DrawFlagReuseProperties = 32;
        internal const int MaxGpuInstancesPerBatch = 64;

        /// <summary><see cref="DrawShape"/>'s topology byte for the drawn submesh's own.</summary>
        const byte DrawShapeMeshTopology = 0xFF;

        /// <summary>The kinds of <see cref="PluginOp"/> (render_commands.rs's PluginCall).</summary>
        const byte PluginEventKind = 0, PluginEventAndDataKind = 1, PluginTextureUpdateV1Kind = 2,
            PluginTextureUpdateV2Kind = 3, PluginCustomBlitKind = 4;

        /// <summary>The sizes of a DrawIndices index: 16-bit, and 32-bit from render protocol 10.</summary>
        internal const byte DrawIndexSize = 2, DrawIndex32Size = 4;

        internal const ulong NoTexture = ulong.MaxValue;

        /// <summary>How many draws, clears and copies have gone into the screen: whether anything
        /// was drawn on it since a given point (FrameBuilder's screen stack). Binding it alone does
        /// not count.</summary>
        internal static long ScreenWrites;

        static bool OnScreen => s_State.Color == 0 && s_State.Colors == null;
        internal const byte ClearColor = 1, ClearDepth = 2, ClearStencil = 4;
        internal const uint CameraOverlay = 1;
        /// <summary>The camera's draws cull the other faces (a view that mirrors, GL.invertCulling).</summary>
        internal const uint CameraInvertCulling = 2;
        /// <summary>A camera starts rendering (named GrabPass textures are grabbed again).</summary>
        internal const uint CameraBegin = 4;
        /// <summary>A camera's setup: the camera built-ins (_WorldSpaceCameraPos,
        /// _ProjectionParams, _ZBufferParams, unity_OrthoParams) follow these matrices until the
        /// next one; blits and command buffer matrices leave them, as in Unity.</summary>
        internal const uint CameraProperties = 8;
        /// <summary>Triangles draw as lines (GL.wireframe).</summary>
        internal const uint CameraWireframe = 16;
        /// <summary>sRGB targets take the colors as they are, not converted (GL.sRGBWrite off).</summary>
        internal const uint CameraNoSrgbWrite = 32;
        internal const uint CameraGizmoDraw = 64;
        /// <summary>An explicit sRGB write to the OpenGL Core window framebuffer.</summary>
        internal const uint CameraGammaFramebufferSrgb = 128;
        /// <summary>Triangles draw as points at their vertices (for GI material texture corners on Vulkan).</summary>
        internal const uint CameraPointMode = 256;
        /// <summary>Explicit camera [near, far] clip planes follow the flags (NativeApi 111).</summary>
        internal const uint CameraClipPlanes = 512;

        /// <summary>Camera flags that alter GPU pipeline raster/cull state in the executor.</summary>
        const uint CameraPipelineStateMask = CameraOverlay | CameraInvertCulling | CameraWireframe | CameraPointMode;
        static uint s_EmittedCameraPipelineFlags;

        /// <summary>GL's invertCulling, wireframe and sRGBWrite as camera flags: they apply to every
        /// camera setup and matrix change until changed.</summary>
        static uint s_GlFlags;

        /// <summary>Whether a GL camera flag is currently set.</summary>
        internal static bool HasGlFlag(uint flag) => (s_GlFlags & flag) != 0;

        /// <summary>Sets a GL flag; the draws that follow see it (the current matrices are sent again
        /// with it).</summary>
        internal static bool SetGlFlag(uint flag, bool on)
        {
            bool previous = (s_GlFlags & flag) != 0;
            if (previous != on)
            {
                s_GlFlags = on ? s_GlFlags | flag : s_GlFlags & ~flag;
                Camera(s_State.View, s_State.Projection, s_State.Flags, s_State.NearClip, s_State.FarClip, s_State.HasClipPlanes);
            }
            return previous;
        }

        /// <summary>Property kinds.</summary>
        internal const byte FloatKind = 0, VectorKind = 1, TextureKind = 2, IntKind = 3, MatrixKind = 4,
            BufferKind = 5, ArrayKind = 6, ImageKind = 7,
            // Render protocol 12: an array defined once per stream, then referenced by its id.
            SharedArrayKind = 8, ArrayRefKind = 9;

        /// <summary>A property array frozen for many draws (the draws of one instanced call): its
        /// floats go into the stream once per hand-over and the other draws reference them.</summary>
        internal sealed class SharedArray
        {
            internal readonly uint Components;
            internal readonly float[] Data;

            SharedArray(uint components, float[] data) { Components = components; Data = data; }

            /// <summary>A copy of a float, vector or matrix array; null for another value.</summary>
            internal static SharedArray Of(object value)
            {
                if (value is float[] fs) return new SharedArray(1, (float[])fs.Clone());
                return ArrayData(value, out var components, out var data) ? new SharedArray(components, data) : null;
            }
        }

        /// <summary>The shared arrays written since the last hand-over, by their stream id.</summary>
        static readonly Dictionary<SharedArray, uint> s_SharedArrays = new Dictionary<SharedArray, uint>(ReferenceEqualityComparer.Instance);

        /// <summary>Per-stream string table state: each unique non-empty string is emitted once per
        /// flush via <see cref="DefineStringOp"/> and referenced by its compact <see cref="uint"/> id
        /// in subsequent commands. Empty string is always id 0.</summary>
        const int MaxCachedStrings = 4096;
        static uint s_StreamEpoch = 1;
        static uint s_NextLocalStringId = 1;
        static int s_InternWatermark;
        static bool s_PendingDefines;
        static bool s_PendingSessionStringReset;
        internal static bool s_ForcePersistentStringsForTests;
        static uint[] s_PropEpoch = new uint[256];
        static uint[] s_PropLocalId = new uint[256];

        static bool UsePersistentStrings => Native.HasSubmitCommandsEx || s_ForcePersistentStringsForTests;

        /// <summary>Resets the session-scoped interned string table (called on native session
        /// initialization / teardown so the next flush resets Rust's matching table).</summary>
        internal static void ResetSessionStrings()
        {
            ResetStreamStrings();
            s_PendingDefines = false;
            s_PendingSessionStringReset = true;
        }

        sealed class CachedString
        {
            internal readonly byte[] FramedUtf8;
            internal uint Epoch;
            internal uint LocalId;
            internal CachedString(byte[] framedUtf8) { FramedUtf8 = framedUtf8; }
        }

        static readonly Dictionary<string, CachedString> s_StringCache = new Dictionary<string, CachedString>(256, StringComparer.Ordinal);
        static readonly Dictionary<string, uint> s_OverflowStrings = new Dictionary<string, uint>(StringComparer.Ordinal);
        static uint[] s_PassTagIds = Array.Empty<uint>();
        static readonly List<uint> s_DispatchKeywordIds = new List<uint>();
        static readonly List<uint> s_DispatchPropIds = new List<uint>();

        static void ResetStreamStrings()
        {
            s_NextLocalStringId = 1;
            s_InternWatermark = s_Length;
            if (s_OverflowStrings.Count > 0) s_OverflowStrings.Clear();
            s_LastDrawProps = null;
            s_StreamEpoch++;
            if (s_StreamEpoch == 0)
            {
                Array.Clear(s_PropEpoch, 0, s_PropEpoch.Length);
                foreach (var entry in s_StringCache.Values) entry.Epoch = 0;
                s_StreamEpoch = 1;
            }
        }

        static void EnsureStreamSync()
        {
            if (s_Length < s_InternWatermark)
            {
                if (UsePersistentStrings) ResetSessionStrings();
                else ResetStreamStrings();
            }
        }

        static void EmitDefineFramed(uint localId, byte[] framed)
        {
            int total = 1 + 4 + framed.Length;
            Reserve(total);
            int pos = s_Length;
            s_Buffer[pos] = DefineStringOp;
            fixed (byte* p = &s_Buffer[pos + 1]) *(uint*)p = localId;
            Buffer.BlockCopy(framed, 0, s_Buffer, pos + 5, framed.Length);
            s_Length = pos + total;
            s_InternWatermark = s_Length;
            s_PendingDefines = true;
        }

        static void EmitDefineDirect(uint localId, string s)
        {
            int byteCount = Encoding.UTF8.GetByteCount(s);
            int total = 1 + 4 + 4 + byteCount;
            Reserve(total);
            int pos = s_Length;
            s_Buffer[pos] = DefineStringOp;
            fixed (byte* p = &s_Buffer[pos + 1])
            {
                *(uint*)p = localId;
                *(uint*)(p + 4) = (uint)byteCount;
            }
            if (byteCount > 0)
                Encoding.UTF8.GetBytes(s, 0, s.Length, s_Buffer, pos + 9);
            s_Length = pos + total;
            s_InternWatermark = s_Length;
            s_PendingDefines = true;
        }

        internal static uint CurrentStreamEpoch => s_StreamEpoch;

        internal static bool HasActiveScissorOrPendingDrawState =>
            s_State.Scissor.HasValue || s_PendingCommand >= 0 || s_PendingMotion != PendingMotion.None;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal static uint TryGetInternedPropertyId(int propertyId)
        {
            EnsureStreamSync();
            uint[] epochs = s_PropEpoch;
            if ((uint)propertyId < (uint)epochs.Length && epochs[propertyId] == s_StreamEpoch)
                return s_PropLocalId[propertyId];
            return 0u;
        }

        internal static uint InternPropertyIdForNative(int propertyId)
        {
            EnsureStreamSync();
            return InternPropertyIdFast(propertyId);
        }

        internal static uint InternStringForNative(string s) => InternString(s);

        internal static bool CanDirectSubmitNative =>
            Native.HasSubmitCommandsEx && RenderWorldNative.HasDirectSink;

        internal static bool HasSamePassTags(List<string> tags)
        {
            var cur = s_PassTags;
            if (cur == null || tags == null || cur.Length != tags.Count) return false;
            for (int i = 0; i < cur.Length; i++)
                if (!string.Equals(cur[i], tags[i], StringComparison.Ordinal)) return false;
            return true;
        }

        /// <summary>Updates managed frame-write counters after native <c>DrawTable</c> submitted
        /// draws directly from Rust to <c>unbound-runtime</c> without buffering into <see cref="s_Buffer"/>.</summary>
        internal static void RecordDirectNativeDraws(int drawCommands)
        {
            s_LastDrawProps = null;
            if (OnScreen && drawCommands > 0) ScreenWrites += drawCommands;
        }

        static uint InternPropertyId(int propertyId)
        {
            EnsureStreamSync();
            return InternPropertyIdFast(propertyId);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        static uint InternPropertyIdFast(int propertyId)
        {
            uint[] epochs = s_PropEpoch;
            if ((uint)propertyId < (uint)epochs.Length && epochs[propertyId] == s_StreamEpoch)
                return s_PropLocalId[propertyId];
            return InternPropertyIdSlow(propertyId);
        }

        static uint InternPropertyIdSlow(int propertyId)
        {
            var framed = Shader.IdToFramedUtf8(propertyId);
            if (framed == null || framed.Length <= 4) return 0;
            if ((uint)propertyId >= (uint)s_PropEpoch.Length)
            {
                int newLen = s_PropEpoch.Length;
                while (newLen <= propertyId) newLen *= 2;
                Array.Resize(ref s_PropEpoch, newLen);
                Array.Resize(ref s_PropLocalId, newLen);
            }
            uint localId = s_NextLocalStringId++;
            s_PropEpoch[propertyId] = s_StreamEpoch;
            s_PropLocalId[propertyId] = localId;
            EmitDefineFramed(localId, framed);
            return localId;
        }

        static uint InternString(string s)
        {
            EnsureStreamSync();
            if (string.IsNullOrEmpty(s)) return 0;
            if (s_StringCache.TryGetValue(s, out var entry))
            {
                if (entry.Epoch == s_StreamEpoch)
                    return entry.LocalId;
                uint id = s_NextLocalStringId++;
                entry.Epoch = s_StreamEpoch;
                entry.LocalId = id;
                EmitDefineFramed(id, entry.FramedUtf8);
                return id;
            }
            if (s_StringCache.Count < MaxCachedStrings)
            {
                var created = new CachedString(Shader.FramedUtf8(s));
                uint id = s_NextLocalStringId++;
                created.Epoch = s_StreamEpoch;
                created.LocalId = id;
                s_StringCache.Add(s, created);
                EmitDefineFramed(id, created.FramedUtf8);
                return id;
            }
            if (s_OverflowStrings.TryGetValue(s, out uint overflowId))
                return overflowId;
            uint newId = s_NextLocalStringId++;
            s_OverflowStrings.Add(s, newId);
            EmitDefineDirect(newId, s);
            return newId;
        }

        /// <summary>Mask stripping reserved element flags (e.g. depth element) from a texture handle,
        /// matching <c>render_protocol::handle::RESERVED</c>.</summary>
        const ulong TextureHandleMask = ~(3UL << 62);

        /// <summary>Resource handles referenced by buffered commands since the last <see cref="Flush"/>,
        /// allowing out-of-band resource mutations on unrelated handles to skip splitting the stream.</summary>
        static readonly HashSet<ulong> s_PendingMaterials = new HashSet<ulong>();
        static readonly HashSet<ulong> s_PendingMeshes = new HashSet<ulong>();
        static ulong s_LastPendingMaterial;
        static ulong s_LastPendingMesh;
        static readonly HashSet<ulong> s_PendingTextures = new HashSet<ulong>();
        static bool s_PendingDrawOrDispatch;
        static bool s_PendingPipelineChange;
        static bool s_PendingPlugin;
        static int s_PendingEndFrames;
        static bool s_HasExternalTextures;
        static long s_FlushCount;

        internal static long FlushCount => s_FlushCount;
        internal static void MarkExternalTextureCreated() => s_HasExternalTextures = true;
        internal static void ResetExternalTexturesForTests() => s_HasExternalTextures = false;

        static void TrackTexture(ulong handle)
        {
            if (handle == 0 || handle == NoTexture) return;
            ulong plain = handle & TextureHandleMask;
            if (plain != 0) s_PendingTextures.Add(plain);
        }

        static void TrackActiveTargets()
        {
            if (s_State.Colors != null)
            {
                for (int i = 0; i < s_State.Colors.Length; i++) TrackTexture(s_State.Colors[i]);
            }
            else TrackTexture(s_State.Color);
            TrackTexture(s_State.Depth);
        }

        /// <summary>Flushes buffered commands only when they could observe a change to material
        /// <paramref name="handle"/> (a pending draw using it or a pending pipeline tag switch).</summary>
        internal static void FlushForMaterial(ulong handle)
        {
            if (s_Length > 0 && (s_PendingPipelineChange || s_PendingMaterials.Contains(handle)))
                Flush();
        }

        /// <summary>Flushes buffered commands only when they reference mesh <paramref name="handle"/>.</summary>
        internal static void FlushForMesh(ulong handle)
        {
            if (s_Length > 0 && s_PendingMeshes.Contains(handle))
                Flush();
        }

        /// <summary>Flushes buffered commands only when they could observe a change to texture
        /// <paramref name="handle"/> (any pending draw/dispatch, any pending texture reference
        /// once an external texture alias exists, or a direct target/copy/global reference).</summary>
        internal static void FlushForTexture(ulong handle)
        {
            if (s_Length == 0) return;
            if (s_PendingDrawOrDispatch || (s_HasExternalTextures && s_PendingTextures.Count > 0))
            {
                Flush();
                return;
            }
            ulong plain = handle & TextureHandleMask;
            if (plain != 0 && s_PendingTextures.Contains(plain))
                Flush();
        }

        const int DefaultBufferCapacity = 64 * 1024;
        const int BufferTrimThreshold = 4 * 1024 * 1024;
        const int BufferTrimTarget = 1 * 1024 * 1024;
        const int BufferTrimHysteresisFlushes = 4;

        static byte[] s_Buffer = new byte[DefaultBufferCapacity];
        static int s_Length;
        static int s_LastFlushedLength;
        static int s_SmallFlushStreak;
        internal static int RecordedLength => s_Length;
        internal static int BufferCapacityForTests => s_Buffer.Length;
        internal static byte[] CopyForTests(int start)
        {
            int count = Math.Max(0, s_Length - start);
            var copy = new byte[count];
            if (count > 0) Buffer.BlockCopy(s_Buffer, start, copy, 0, count);
            return copy;
        }

        /// <summary>The state the last commands set, to put back after a nested sequence (a blit or a
        /// command buffer inside a camera's rendering).</summary>
        internal struct State
        {
            internal ulong Color, Depth;
            internal ulong[] Colors;
            /// <summary>Slice: the target's layer, or -1 for all of them (<see cref="Layers"/>).</summary>
            internal int Mip, Slice, Layers;
            internal Rect Viewport;
            internal Rect? Scissor;
            internal Matrix4x4 View, Projection;
            internal uint Flags;
            internal bool HasClipPlanes;
            internal float NearClip, FarClip;
        }

        static State s_State = new State
        {
            Viewport = new Rect(0, 0, float.MaxValue, float.MaxValue),
            View = Matrix4x4.identity,
            Projection = Matrix4x4.identity,
        };
        internal static State Current => s_State;

        internal static void Restore(in State state)
        {
            if (state.Color != s_State.Color || state.Depth != s_State.Depth || state.Mip != s_State.Mip || state.Slice != s_State.Slice || state.Colors != s_State.Colors)
                BindTargets(state);
            s_State.Scissor = state.Scissor;
            Viewport(state.Viewport);
            RestoreCamera(state);
        }

        /// <summary>Restores a saved camera matrix/flag/clip-plane state (preserving exact clip
        /// planes across nested blits, halos, gizmos, and immediate draws).</summary>
        internal static void RestoreCamera(in State state, uint extraFlags = 0) =>
            Camera(state.View, state.Projection, state.Flags | extraFlags, state.NearClip, state.FarClip, state.HasClipPlanes);

        /// <summary>Binds the saved targets and their subresources. The viewport becomes the full target.</summary>
        internal static void BindTargets(in State state)
        {
            if (state.Colors != null) BindColorTargets(state.Colors, state.Depth, state.Mip, state.Slice, state.Layers);
            else SetTarget(state.Color, state.Depth, state.Mip, state.Slice, state.Layers);
        }

        /// <summary>Binds the current target again, keeping the viewport: the renderer reads
        /// GL.sRGBWrite's flag when a target is bound.</summary>
        internal static void RebindTarget()
        {
            var viewport = s_State.Viewport;
            BindTargets(s_State);
            Viewport(viewport);
        }

        internal static bool Pending => s_Length > 0;

        /// <summary>The commands recorded since the last hand-over (read by tests).</summary>
        internal static ReadOnlySpan<byte> Recorded => new ReadOnlySpan<byte>(s_Buffer, 0, s_Length);

        /// <summary>Hands the recorded commands to the renderer.</summary>
        internal static void Flush()
        {
            if (s_Length == 0) return;
            int flushed = s_Length;
            s_LastFlushedLength = flushed;
            s_FlushCount++;
            bool persistent = UsePersistentStrings;
            uint submitFlags = (s_PendingPipelineChange ? Native.SubmitFlagHasPipelineTag : 0u)
                | (s_PendingPlugin ? Native.SubmitFlagHasPlugin : 0u)
                | (persistent ? Native.SubmitFlagPersistentStrings : 0u)
                | (persistent && s_PendingDefines ? Native.SubmitFlagHasDefines : 0u)
                | (persistent && s_PendingSessionStringReset ? Native.SubmitFlagResetSessionStrings : 0u);
            int endFrames = s_PendingEndFrames;
            fixed (byte* p = s_Buffer) Native.SubmitCommandsEx(p, flushed, endFrames, submitFlags);
            s_Length = 0;
            s_PendingDefines = false;
            if (persistent)
            {
                s_PendingSessionStringReset = false;
                s_InternWatermark = 0;
            }
            else
            {
                ResetStreamStrings();
            }
            s_SharedArrays.Clear();
            s_PendingMaterials.Clear();
            s_PendingMeshes.Clear();
            s_LastPendingMaterial = 0;
            s_LastPendingMesh = 0;
            s_PendingTextures.Clear();
            s_PendingDrawOrDispatch = false;
            s_PendingPipelineChange = false;
            s_PendingPlugin = false;
            s_PendingEndFrames = 0;
            s_LastDrawProps = null;
            if (s_Buffer.Length > BufferTrimThreshold)
            {
                if (flushed <= BufferTrimTarget)
                {
                    if (++s_SmallFlushStreak >= BufferTrimHysteresisFlushes)
                    {
                        s_Buffer = new byte[BufferTrimTarget];
                        s_SmallFlushStreak = 0;
                    }
                }
                else
                {
                    s_SmallFlushStreak = 0;
                }
            }
            else
            {
                s_SmallFlushStreak = 0;
            }
        }

        /// <summary>Shrinks an oversized idle command buffer back down to at most
        /// <see cref="BufferTrimTarget"/> (reclaiming large LOH spikes left over from startup
        /// texture/mesh uploads). Returns true when the buffer was replaced.</summary>
        internal static bool TrimOversizedBuffer()
        {
            if (s_Length != 0 || s_Buffer.Length <= BufferTrimTarget) return false;
            int target = DefaultBufferCapacity;
            int desired = Math.Min(BufferTrimTarget, Math.Max(DefaultBufferCapacity, s_LastFlushedLength));
            while (target < desired && target < BufferTrimTarget) target <<= 1;
            if (target > BufferTrimTarget) target = BufferTrimTarget;
            s_Buffer = new byte[target];
            s_SmallFlushStreak = 0;
            return true;
        }

        static Dictionary<int, object> s_LastDrawProps;
        static int s_LastDrawPropsCount;

        static void Reserve(int bytes)
        {
            EnsureStreamSync();
            if (s_Length + bytes <= s_Buffer.Length) return;
            Array.Resize(ref s_Buffer, Math.Max(s_Buffer.Length * 2, s_Length + bytes));
        }

        static void U8(byte v)
        {
            Reserve(1);
            s_Buffer[s_Length++] = v;
        }

        static void U32(uint v)
        {
            Reserve(4);
            fixed (byte* p = &s_Buffer[s_Length]) *(uint*)p = v;
            s_Length += 4;
        }

        static void I32(int v) => U32((uint)v);

        static void U64(ulong v)
        {
            Reserve(8);
            fixed (byte* p = &s_Buffer[s_Length]) *(ulong*)p = v;
            s_Length += 8;
        }

        static void F32(float v) => U32(*(uint*)&v);

        static void Vec4(Vector4 v)
        {
            Reserve(16);
            fixed (byte* p = &s_Buffer[s_Length])
            {
                float* f = (float*)p;
                f[0] = v.x; f[1] = v.y; f[2] = v.z; f[3] = v.w;
            }
            s_Length += 16;
        }

        static void Color(Color c)
        {
            Reserve(16);
            fixed (byte* p = &s_Buffer[s_Length])
            {
                float* f = (float*)p;
                f[0] = c.r; f[1] = c.g; f[2] = c.b; f[3] = c.a;
            }
            s_Length += 16;
        }

        static void Rect(Rect r)
        {
            Reserve(16);
            fixed (byte* p = &s_Buffer[s_Length])
            {
                float* f = (float*)p;
                f[0] = r.x; f[1] = r.y; f[2] = r.width; f[3] = r.height;
            }
            s_Length += 16;
        }

        static void Matrix(in Matrix4x4 m)
        {
            Reserve(64);
            fixed (byte* p = &s_Buffer[s_Length])
                Unsafe.WriteUnaligned(p, m);
            s_Length += 64;
        }

        internal static void BeginFrame(int screenWidth, int screenHeight, ColorSpace colorSpace, bool isSceneView = false)
        {
            SpriteMasking.NewFrame();
            U8(BeginFrameOp);
            I32(screenWidth);
            I32(screenHeight);
            I32(colorSpace == ColorSpace.Linear ? 1 : 0);
            I32(Screen.FixedGameView ? 1 : 0);
            SrpBatching(UnityEngine.Rendering.GraphicsSettings.useScriptableRenderPipelineBatching);
            ViewportTag(isSceneView);
        }

        internal static void ViewportTag(bool isSceneView)
        {
            U8(ViewportTagOp);
            U8(isSceneView ? (byte)1 : (byte)0);
        }

        /// <summary>A frame that does not draw on the screen (OnDemandRendering): the frame's sprite
        /// mask bookkeeping and color space without starting a screen frame, so the screen keeps
        /// showing the last one. Its commands are handed over with <see cref="Flush"/>, as those of
        /// a camera rendered between frames.</summary>
        internal static void BeginOffscreenFrame(ColorSpace colorSpace)
        {
            SpriteMasking.NewFrame();
            SetColorSpace(colorSpace);
            // Keep the normal frame's raster-state defaults without advancing the screen ring.
            DepthBias(0f, 0f);
            StateOverride(null);
        }

        /// <summary>The project's color space for what follows, before the first frame begins (a
        /// camera rendered from Start).</summary>
        internal static void SetColorSpace(UnityEngine.ColorSpace colorSpace)
        {
            U8(ColorSpaceOp);
            I32(colorSpace == UnityEngine.ColorSpace.Linear ? 1 : 0);
        }

        /// <summary>The global anisotropic filtering (QualitySettings.anisotropicFiltering) and
        /// its limits.</summary>
        internal static void Anisotropy(int mode, int forcedMin, int globalMax)
        {
            U8(AnisotropyOp);
            I32(mode);
            I32(forcedMin);
            I32(globalMax);
        }

        /// <summary>The quality level's texture mipmap limit
        /// (QualitySettings.globalTextureMipmapLimit) for the textures drawn after it.</summary>
        internal static void MipmapLimit(int limit)
        {
            U8(MipmapLimitOp);
            I32(limit);
        }

        /// <summary>Toggles depth-comparison sampling (and optionally filter mode: -1 unchanged,
        /// 0..2 Point/Bilinear/Trilinear) on a created depth-only render texture
        /// (<see cref="UnityEngine.Rendering.CommandBuffer.SetShadowSamplingMode"/>).</summary>
        internal static void ShadowSamplingMode(ulong texture, bool compare, sbyte filter = -1)
        {
            TrackTexture(texture);
            U8(ShadowSamplingModeOp);
            U64(texture);
            U8(compare ? (byte)1 : (byte)0);
            U8(unchecked((byte)filter));
        }

        /// <summary>Ends the frame (the screen is shown) and hands it over.</summary>
        internal static void EndFrame()
        {
            s_PendingEndFrames++;
            U8(EndFrameOp);
            Flush();
            Native.SpriteBatchEndFrame();
            FrameTimings.MarkGpuFrameSubmitted();
        }

        /// <summary>Draws go into <paramref name="color"/> (0: the screen) and its depth buffer
        /// (<paramref name="depth"/> 0), another's or none (<see cref="NoTexture"/>); the viewport
        /// becomes the whole target.
        /// <para>A negative <paramref name="slice"/> binds every one of the target's
        /// <paramref name="layers"/>, as the Editor's GL device does (measured,
        /// tests/projects/droppedparams slice.*): a clear clears them all; a draw goes into the
        /// first, as on GL when the shader picks no layer.</para></summary>
        internal static void SetTarget(ulong color, ulong depth = 0, int mip = 0, int slice = 0, int layers = 1)
        {
            if (s_State.Color != color || s_State.Depth != depth || s_State.Mip != mip || s_State.Slice != slice || s_State.Colors != null)
                Unbound.Runtime.Profiling.RenderStats.BreakSrpBatch();
            s_State.Color = color;
            s_State.Colors = null;
            s_State.Depth = depth;
            s_State.Mip = mip;
            s_State.Slice = slice;
            s_State.Layers = layers;
            s_State.Viewport = new Rect(0, 0, float.MaxValue, float.MaxValue);
            TrackTexture(color);
            TrackTexture(depth);
            Reserve(25);
            int pos = s_Length;
            fixed (byte* p = &s_Buffer[pos])
            {
                p[0] = SetTargetOp;
                Unsafe.WriteUnaligned(p + 1, color);
                Unsafe.WriteUnaligned(p + 9, depth);
                Unsafe.WriteUnaligned(p + 17, mip);
                Unsafe.WriteUnaligned(p + 21, Math.Max(slice, 0));
            }
            s_Length = pos + 25;
        }

        /// <summary>The layers a render target binds at once with slice -1: an array's or a
        /// volume's depth, a cube's six faces, else one.</summary>
        internal static int LayersOf(Texture texture) => texture is RenderTexture rt
            ? rt.dimension switch
            {
                UnityEngine.Rendering.TextureDimension.Tex2DArray or UnityEngine.Rendering.TextureDimension.Tex3D => Math.Max(1, rt.volumeDepth),
                UnityEngine.Rendering.TextureDimension.Cube => 6,
                UnityEngine.Rendering.TextureDimension.CubeArray => 6 * Math.Max(1, rt.volumeDepth),
                _ => 1,
            }
            : 1;

        /// <summary>Draws go into several colors at once (multiple render targets: the fragment
        /// program's outputs in order) and one depth buffer.</summary>
        internal static void SetTargets(ulong[] colors, ulong depth = 0, int mip = 0, int slice = 0, int layers = 1)
        {
            if (colors.Length <= 1)
            {
                SetTarget(colors.Length == 0 ? 0 : colors[0], depth, mip, slice, layers);
                return;
            }
            BindColorTargets((ulong[])colors.Clone(), depth, mip, slice, layers);
        }

        internal const int MaxColorTargets = 8;

        // The array is immutable while saved stream states can still reference it.
        internal static void BindColorTargets(ulong[] colors, ulong depth, int mip, int slice, int layers)
        {
            Unbound.Runtime.Profiling.RenderStats.BreakSrpBatch();
            s_State.Color = colors[0];
            s_State.Colors = colors;
            s_State.Depth = depth;
            s_State.Mip = mip;
            s_State.Slice = slice;
            s_State.Layers = layers;
            s_State.Viewport = new Rect(0, 0, float.MaxValue, float.MaxValue);
            for (int i = 0; i < colors.Length && i < MaxColorTargets; i++) TrackTexture(colors[i]);
            TrackTexture(depth);
            U8(SetTargetsOp);
            U32((uint)Math.Min(colors.Length, MaxColorTargets));
            for (int i = 0; i < colors.Length && i < MaxColorTargets; i++) U64(colors[i]);
            U64(depth);
            I32(mip);
            I32(Math.Max(slice, 0));
        }

        /// <summary>The render texture standing for the screen (0: none): the renderer stores
        /// it as the screen is.</summary>
        internal static void ScreenStandIn(ulong texture)
        {
            TrackTexture(texture);
            U8(ScreenStandInOp);
            U64(texture);
        }

        internal static void InstanceMultiplier(uint multiplier)
        {
            U8(InstanceMultiplierOp);
            U32(multiplier);
        }

        /// <summary>The next draw is instance <paramref name="index"/> of a mesh-instancing call
        /// of <paramref name="count"/> instances: its first logical instance, and the element its
        /// scalar uniforms take from the draw's property arrays (render protocol 12). Under an
        /// instance multiplier the renderer adds the call's further instances after its last one
        /// (NativeApi 65).</summary>
        internal static void MeshInstance(uint index, uint count, uint call)
        {
            Unbound.Runtime.Profiling.RenderStats.MeshInstance(index, call);
            U8(MeshInstanceOp);
            U32(index);
            U32(count);
        }

        /// <summary>The next draw is a BatchRendererGroup draw command's: its material's DOTS
        /// instancing variant, one instance per index of <paramref name="visible"/> (at most
        /// <see cref="Unbound.Runtime.BatchCulling.MaxInstancesPerDraw"/>), the draw's header
        /// (<see cref="Unbound.Runtime.BatchCulling.Header"/>), and the window of the batch's
        /// buffer a constant buffer reads (size 0: all of it); an indirect command's packed visible
        /// offset (else 0), with no visible instances.</summary>
        internal static void DotsDraw(in Unbound.Runtime.BatchCulling.Header header, uint windowOffset, uint windowSize, uint indirect, int* visible, int count)
        {
            U8(DotsDrawOp);
            U32(header.RenderingLayer);
            U32(header.Flags);
            F32(header.Center.x);
            F32(header.Center.y);
            F32(header.Center.z);
            F32(header.Extent.x);
            F32(header.Extent.y);
            F32(header.Extent.z);
            U32(windowOffset);
            U32(windowSize);
            U32(indirect);
            U32((uint)count);
            if (count == 0) return;
            Reserve(count * 4);
            new ReadOnlySpan<byte>(visible, count * 4).CopyTo(new Span<byte>(s_Buffer, s_Length, count * 4));
            s_Length += count * 4;
        }

        /// <summary>How the next draw reads its indices: as <paramref name="topology"/> (Triangles,
        /// Lines or Points; null: its submesh's own topology), with <paramref name="baseVertex"/>
        /// added to the indices a <see cref="DrawSetup"/> gives it from a buffer, and at most the
        /// first <paramref name="count"/> of its submesh's indices (0: all of them).</summary>
        internal static void DrawShape(MeshTopology? topology, int baseVertex, uint count = 0)
        {
            U8(DrawShapeOp);
            U8(topology is MeshTopology t ? (byte)t : DrawShapeMeshTopology);
            I32(baseVertex);
            U32(count);
        }

        /// <summary>Precedes a <see cref="Draw"/> to turn it into a hardware GPU instanced draw of
        /// <paramref name="models"/>.<c>Length</c> instances (at most <see cref="MaxGpuInstancesPerBatch"/>).</summary>
        internal static void InstancedBatch(ReadOnlySpan<Matrix4x4> models, ReadOnlySpan<Vector4> lightmapSts = default,
            ReadOnlySpan<Vector2> lodFades = default, ReadOnlySpan<Vector4> terrainPatchData = default,
            bool stillMotion = false)
        {
            int count = models.Length;
            byte flags = stillMotion ? InstancedBatchStillMotion : (byte)0;
            int totalFloats = count * 16;
            if (!lightmapSts.IsEmpty)
            {
                flags |= InstancedBatchHasLightmapST;
                totalFloats += count * 4;
            }
            if (!lodFades.IsEmpty)
            {
                flags |= InstancedBatchHasLodFade;
                totalFloats += count * 2;
            }
            if (!terrainPatchData.IsEmpty)
            {
                flags |= InstancedBatchHasTerrainPatchData;
                totalFloats += count * 4;
            }
            Reserve(1 + 4 + 1 + totalFloats * 4);
            s_Buffer[s_Length++] = InstancedBatchOp;
            fixed (byte* dstBase = &s_Buffer[s_Length])
            {
                *(uint*)dstBase = (uint)count;
                dstBase[4] = flags;
                float* f = (float*)(dstBase + 5);
                for (int i = 0; i < count; i++)
                {
                    ref readonly var m = ref models[i];
                    f[0] = m.m00; f[1] = m.m10; f[2] = m.m20; f[3] = m.m30;
                    f[4] = m.m01; f[5] = m.m11; f[6] = m.m21; f[7] = m.m31;
                    f[8] = m.m02; f[9] = m.m12; f[10] = m.m22; f[11] = m.m32;
                    f[12] = m.m03; f[13] = m.m13; f[14] = m.m23; f[15] = m.m33;
                    f += 16;
                }
                if (!lightmapSts.IsEmpty)
                {
                    for (int i = 0; i < count; i++)
                    {
                        ref readonly var st = ref lightmapSts[i];
                        f[0] = st.x; f[1] = st.y; f[2] = st.z; f[3] = st.w;
                        f += 4;
                    }
                }
                if (!lodFades.IsEmpty)
                {
                    for (int i = 0; i < count; i++)
                    {
                        ref readonly var lf = ref lodFades[i];
                        f[0] = lf.x; f[1] = lf.y;
                        f += 2;
                    }
                }
                if (!terrainPatchData.IsEmpty)
                {
                    for (int i = 0; i < count; i++)
                    {
                        ref readonly var tp = ref terrainPatchData[i];
                        f[0] = tp.x; f[1] = tp.y; f[2] = tp.z; f[3] = tp.w;
                        f += 4;
                    }
                }
            }
            s_Length += 5 + totalFloats * 4;
        }

        /// <summary>Precedes a <see cref="Draw"/> to override its index range directly for coalesced
        /// contiguous static-batched submeshes.</summary>
        internal static void DrawIndexRange(uint firstIndex, uint indexCount, int baseVertex = 0)
        {
            Reserve(13);
            int pos = s_Length;
            fixed (byte* p = &s_Buffer[pos])
            {
                p[0] = DrawIndexRangeOp;
                Unsafe.WriteUnaligned(p + 1, firstIndex);
                Unsafe.WriteUnaligned(p + 5, indexCount);
                Unsafe.WriteUnaligned(p + 9, baseVertex);
            }
            s_Length = pos + 13;
        }

        /// <summary>Updates the renderer's SRP batching flag.</summary>
        internal static void SrpBatching(bool enabled)
        {
            if (!enabled) Unbound.Runtime.Profiling.RenderStats.BreakSrpBatch();
            U8(SrpBatchingOp);
            U8(enabled ? (byte)1 : (byte)0);
        }

        /// <summary>The next draw's <c>unity_BaseCommandID</c> (<see cref="Unbound.Runtime.DrawSetup.Command"/>).</summary>
        static int s_PendingCommand = -1;
        static readonly int s_BaseCommandId = Shader.PropertyToID("unity_BaseCommandID");

        /// <summary>Which per-object motion values the next draw takes (<see cref="NextDrawMotion"/>,
        /// <see cref="NextDrawBuiltinMotion"/>).</summary>
        enum PendingMotion : byte { None, RenderPipeline, BuiltIn }

        static PendingMotion s_PendingMotion;
        static Matrix4x4 s_MotionPrevious;
        static Vector4 s_MotionParams;
        static readonly int s_PreviousMId = Shader.PropertyToID("unity_MatrixPreviousM");
        static readonly int s_PreviousMIId = Shader.PropertyToID("unity_MatrixPreviousMI");
        static readonly int s_MotionParamsId = Shader.PropertyToID("unity_MotionVectorsParams");
        static readonly int s_BuiltinPreviousMId = Shader.PropertyToID("_PreviousM");
        static readonly int s_HasLastPositionDataId = Shader.PropertyToID("_HasLastPositionData");
        static readonly int s_ForceNoMotionId = Shader.PropertyToID("_ForceNoMotion");
        static readonly int s_MotionVectorDepthBiasId = Shader.PropertyToID("_MotionVectorDepthBias");

        /// <summary>The next draw's per-object motion vector values, which the engine sets for a
        /// renderer list with <see cref="UnityEngine.Rendering.PerObjectData.MotionVectors"/>:
        /// <c>unity_MatrixPreviousM</c> and its inverse <c>unity_MatrixPreviousMI</c>, and
        /// <c>unity_MotionVectorsParams</c> (x: last frame's vertex positions, y: 0 when the
        /// renderer forces no motion, z: depth bias, w: camera motion only). They win over a
        /// property block's values of those names.</summary>
        internal static void NextDrawMotion(in Matrix4x4 previous, Vector4 parameters)
        {
            s_PendingMotion = PendingMotion.RenderPipeline;
            s_MotionPrevious = previous;
            s_MotionParams = parameters;
        }

        /// <summary>The next draw's per-object motion vector values in the built-in renderer's
        /// motion vector pass (Hidden/Internal-MotionVectors' names): <c>_PreviousM</c>,
        /// <c>_HasLastPositionData</c> (0: no last-frame vertex positions), <c>_ForceNoMotion</c>
        /// and <c>_MotionVectorDepthBias</c> (0). They win over a property block's values of those
        /// names.</summary>
        internal static void NextDrawBuiltinMotion(in Matrix4x4 previous, bool forceNoMotion)
        {
            s_PendingMotion = PendingMotion.BuiltIn;
            s_MotionPrevious = previous;
            s_MotionParams = new Vector4(forceNoMotion ? 1f : 0f, 0f, 0f, 0f);
        }

        static bool IsMotionValue(PendingMotion motion, int id) => motion switch
        {
            PendingMotion.RenderPipeline => id == s_PreviousMId || id == s_PreviousMIId || id == s_MotionParamsId,
            PendingMotion.BuiltIn => id == s_BuiltinPreviousMId || id == s_HasLastPositionDataId || id == s_ForceNoMotionId || id == s_MotionVectorDepthBiasId,
            _ => false,
        };

        /// <summary>How the next draw runs: instances, or counts read on the GPU from an arguments
        /// buffer (indexed: DrawMeshInstancedIndirect's layout; not: DrawProceduralIndirect's);
        /// then, when it has them, the indices from a buffer it reads instead of its mesh's
        /// (DrawIndices: buffer, index size, first index, index count).</summary>
        internal static void DrawSetup(in Unbound.Runtime.DrawSetup setup)
        {
            if (setup.MeshInstance is uint index) MeshInstance(index, setup.MeshInstanceCount, setup.MeshInstanceCall);
            s_PendingCommand = setup.Command ?? -1;
            U8(DrawSetupOp);
            U32(setup.Instances);
            U64(setup.Args);
            U32(setup.Offset);
            U8(setup.Indexed ? (byte)1 : (byte)0);
            if (setup.Indices == 0) return;
            U8(DrawIndicesOp);
            U64(setup.Indices);
            U8(setup.IndexSize == DrawIndex32Size ? DrawIndex32Size : DrawIndexSize);
            U32(setup.FirstIndex);
            U32(setup.IndexCount);
        }

        internal static void Clear(byte flags, Color color, float depth = 1f, uint stencil = 0)
        {
            if (s_State.Slice < 0 && s_State.Layers > 1)
            {
                // Every layer of a target bound whole (slice -1) is cleared.
                var whole = s_State;
                for (int layer = 0; layer < whole.Layers; layer++)
                {
                    if (whole.Colors != null) SetTargets(whole.Colors, whole.Depth, whole.Mip, layer);
                    else SetTarget(whole.Color, whole.Depth, whole.Mip, layer);
                    Viewport(whole.Viewport);
                    s_State.Scissor = whole.Scissor;
                    Clear(flags, color, depth, stencil);
                }
                Restore(whole);
                return;
            }
            if ((flags & (ClearDepth | ClearStencil)) != 0) SpriteMasking.Cleared(s_State.Color, s_State.Depth);
            var viewport = s_State.Viewport;
            if (s_State.Scissor is Rect scissor) Viewport(Intersect(viewport, scissor));
            if (OnScreen) ScreenWrites++;
            TrackActiveTargets();
            Reserve(26);
            int pos = s_Length;
            fixed (byte* p = &s_Buffer[pos])
            {
                p[0] = ClearOp;
                p[1] = flags;
                Unsafe.WriteUnaligned(p + 2, color);
                Unsafe.WriteUnaligned(p + 18, depth);
                Unsafe.WriteUnaligned(p + 22, stencil);
            }
            s_Length = pos + 26;
            if (s_State.Scissor.HasValue) Viewport(viewport);
        }

        /// <summary>Clear every active color attachment, retaining the MRT binding for later draws.</summary>
        internal static void Clear(byte flags, Color[] colors, float depth, uint stencil)
        {
            var state = s_State;
            int count = state.Colors?.Length ?? 1;
            if ((flags & ClearColor) == 0) { Clear(flags, colors[0], depth, stencil); return; }
            for (int i = 0; i < count; i++)
            {
                ulong color = state.Colors != null ? state.Colors[i] : state.Color;
                SetTarget(color, state.Depth == 0 ? state.Color : state.Depth, state.Mip, state.Slice, state.Layers);
                Viewport(state.Viewport);
                Clear(i == 0 ? flags : ClearColor, colors[i], depth, stencil);
            }
            Restore(state);
        }

        internal static void Scissor(Rect? rect) => s_State.Scissor = rect;

        static Rect Intersect(Rect a, Rect b)
        {
            float x = Math.Max(a.xMin, b.xMin), y = Math.Max(a.yMin, b.yMin);
            return new Rect(x, y, Math.Max(0f, Math.Min(a.xMax, b.xMax) - x), Math.Max(0f, Math.Min(a.yMax, b.yMax) - y));
        }

        /// <summary>Pixels, origin bottom-left.</summary>
        internal static void Viewport(Rect pixels)
        {
            s_State.Viewport = pixels;
            Reserve(17);
            int pos = s_Length;
            fixed (byte* p = &s_Buffer[pos])
            {
                p[0] = ViewportOp;
                Unsafe.WriteUnaligned(p + 1, pixels);
            }
            s_Length = pos + 17;
        }

        /// <summary>The active GPU viewport rectangle in pixels, resolving the full-target
        /// sentinel written by <see cref="SetTarget"/> to the active render target (or screen)
        /// dimensions.</summary>
        internal static Rect EffectiveViewport()
        {
            var vp = s_State.Viewport;
            if (vp.width < float.MaxValue * 0.5f && vp.height < float.MaxValue * 0.5f)
                return vp;
            var active = RenderTexture.ActiveTarget;
            if (active != null)
            {
                int mip = Math.Max(0, s_State.Mip);
                return new Rect(0, 0, Math.Max(1, active.width >> mip), Math.Max(1, active.height >> mip));
            }
            if (UnityEngine.Rendering.GraphicsTexture.ActiveStandalone is { } gt)
            {
                int mip = Math.Max(0, s_State.Mip);
                return new Rect(0, 0, Math.Max(1, gt.Width >> mip), Math.Max(1, gt.Height >> mip));
            }
            return new Rect(0, 0, Screen.width, Screen.height);
        }

        internal static void SetViewportStateOnly(Rect pixels) => s_State.Viewport = pixels;

        internal static void Camera(in Matrix4x4 view, in Matrix4x4 projection, uint flags = 0,
            float nearClip = 0f, float farClip = 0f, bool hasClipPlanes = false)
        {
            s_State.View = view;
            s_State.Projection = projection;
            // Later camera commands (a command buffer's matrices) keep the flags, not the start.
            s_State.Flags = flags & ~(CameraBegin | CameraProperties | CameraClipPlanes);
            s_State.HasClipPlanes = hasClipPlanes;
            s_State.NearClip = nearClip;
            s_State.FarClip = farClip;
            uint wireFlags = (flags & ~CameraClipPlanes) | (hasClipPlanes ? CameraClipPlanes : 0u);
            // GL.invertCulling turns the camera's culling around (a camera that already inverts,
            // a cube face's, back again).
            uint emittedFlags = (wireFlags ^ (s_GlFlags & CameraInvertCulling)) | (s_GlFlags & ~CameraInvertCulling);
            uint pipelineFlags = emittedFlags & CameraPipelineStateMask;
            if (pipelineFlags != s_EmittedCameraPipelineFlags)
            {
                s_EmittedCameraPipelineFlags = pipelineFlags;
                Unbound.Runtime.Profiling.RenderStats.BreakSrpBatch();
            }
            int totalBytes = hasClipPlanes ? 141 : 133;
            Reserve(totalBytes);
            int pos = s_Length;
            fixed (byte* p = &s_Buffer[pos])
            {
                p[0] = CameraOp;
                Unsafe.WriteUnaligned(p + 1, view);
                Unsafe.WriteUnaligned(p + 65, projection);
                Unsafe.WriteUnaligned(p + 129, emittedFlags);
                if (hasClipPlanes)
                {
                    Unsafe.WriteUnaligned(p + 133, nearClip);
                    Unsafe.WriteUnaligned(p + 137, farClip);
                }
            }
            s_Length = pos + totalBytes;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void WriteGlobalFloat(uint nameId, float value)
        {
            Reserve(10);
            int pos = s_Length;
            fixed (byte* p = &s_Buffer[pos])
            {
                p[0] = GlobalOp;
                Unsafe.WriteUnaligned(p + 1, nameId);
                p[5] = FloatKind;
                Unsafe.WriteUnaligned(p + 6, value);
            }
            s_Length = pos + 10;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void WriteGlobalInt(uint nameId, int value)
        {
            Reserve(10);
            int pos = s_Length;
            fixed (byte* p = &s_Buffer[pos])
            {
                p[0] = GlobalOp;
                Unsafe.WriteUnaligned(p + 1, nameId);
                p[5] = IntKind;
                Unsafe.WriteUnaligned(p + 6, value);
            }
            s_Length = pos + 10;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void WriteGlobalVector(uint nameId, Vector4 value)
        {
            Reserve(22);
            int pos = s_Length;
            fixed (byte* p = &s_Buffer[pos])
            {
                p[0] = GlobalOp;
                Unsafe.WriteUnaligned(p + 1, nameId);
                p[5] = VectorKind;
                Unsafe.WriteUnaligned(p + 6, value);
            }
            s_Length = pos + 22;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void WriteGlobalMatrix(uint nameId, in Matrix4x4 value)
        {
            Reserve(70);
            int pos = s_Length;
            fixed (byte* p = &s_Buffer[pos])
            {
                p[0] = GlobalOp;
                Unsafe.WriteUnaligned(p + 1, nameId);
                p[5] = MatrixKind;
                Unsafe.WriteUnaligned(p + 6, value);
            }
            s_Length = pos + 70;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void WriteGlobalTexture(uint nameId, ulong texture)
        {
            Reserve(30);
            int pos = s_Length;
            fixed (byte* p = &s_Buffer[pos])
            {
                p[0] = GlobalOp;
                Unsafe.WriteUnaligned(p + 1, nameId);
                p[5] = TextureKind;
                Unsafe.WriteUnaligned(p + 6, texture);
                Unsafe.WriteUnaligned(p + 14, new Vector4(1f, 1f, 0f, 0f));
            }
            s_Length = pos + 30;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void WriteGlobalBuffer(uint nameId, ulong buffer)
        {
            Reserve(14);
            int pos = s_Length;
            fixed (byte* p = &s_Buffer[pos])
            {
                p[0] = GlobalOp;
                Unsafe.WriteUnaligned(p + 1, nameId);
                p[5] = BufferKind;
                Unsafe.WriteUnaligned(p + 6, buffer);
            }
            s_Length = pos + 14;
        }

        internal static void GlobalFloat(string name, float value) => WriteGlobalFloat(InternString(name), value);

        internal static void GlobalFloat(int propertyId, float value) => WriteGlobalFloat(InternPropertyId(propertyId), value);

        internal static void GlobalInt(string name, int value) => WriteGlobalInt(InternString(name), value);

        internal static void GlobalInt(int propertyId, int value) => WriteGlobalInt(InternPropertyId(propertyId), value);

        internal static void GlobalVector(string name, Vector4 value) => WriteGlobalVector(InternString(name), value);

        internal static void GlobalVector(int propertyId, Vector4 value) => WriteGlobalVector(InternPropertyId(propertyId), value);

        internal static void GlobalMatrix(string name, in Matrix4x4 value) => WriteGlobalMatrix(InternString(name), in value);

        internal static void GlobalMatrix(int propertyId, in Matrix4x4 value) => WriteGlobalMatrix(InternPropertyId(propertyId), in value);

        internal static void GlobalTexture(string name, ulong texture)
        {
            TrackTexture(texture);
            WriteGlobalTexture(InternString(name), texture);
        }

        internal static void GlobalTexture(int propertyId, ulong texture)
        {
            TrackTexture(texture);
            WriteGlobalTexture(InternPropertyId(propertyId), texture);
        }

        internal static void Keyword(string name, bool enabled)
        {
            Unbound.Runtime.Profiling.RenderStats.BreakSrpBatch();
            uint nameId = InternString(name);
            Reserve(6);
            int pos = s_Length;
            fixed (byte* p = &s_Buffer[pos])
            {
                p[0] = KeywordOp;
                Unsafe.WriteUnaligned(p + 1, nameId);
                p[5] = enabled ? (byte)1 : (byte)0;
            }
            s_Length = pos + 6;
        }

        /// <summary>Pass numbers of <see cref="Draw"/> besides a shader pass index: the built-in
        /// forward passes, every pass, or the passes whose LightMode is one of <see cref="PassTags"/>.</summary>
        internal const int ForwardPasses = -1, AllPasses = -2, TaggedPasses = -3, BlitPasses = -4;

        /// <summary>The active pipeline's tag (Shader.globalRenderPipeline): which SubShader draws.</summary>
        internal static void RenderPipeline(string tag)
        {
            Unbound.Runtime.Profiling.RenderStats.BreakSrpBatch();
            s_PendingPipelineChange = true;
            uint tagId = InternString(tag);
            U8(RenderPipelineOp);
            U32(tagId);
        }

        static string[] s_PassTags = Array.Empty<string>();

        /// <summary>The LightMode tags <see cref="TaggedPasses"/> draws pick passes by, in order
        /// (an untagged pass is <c>SRPDefaultUnlit</c>).</summary>
        internal static void PassTags(string[] tags)
        {
            s_LastDrawProps = null;
            if (SameTags(tags, s_PassTags)) return;
            Unbound.Runtime.Profiling.RenderStats.BreakSrpBatch();
            s_PassTags = (string[])tags.Clone();
            if (s_PassTagIds.Length < tags.Length)
                s_PassTagIds = new uint[tags.Length];
            for (int i = 0; i < tags.Length; i++)
                s_PassTagIds[i] = InternString(tags[i]);
            U8(PassTagsOp);
            U32((uint)tags.Length);
            for (int i = 0; i < tags.Length; i++) U32(s_PassTagIds[i]);
        }

        /// <summary>The global depth bias (units, slope factor) added to every draw's Offset.</summary>
        internal static void DepthBias(float bias, float slopeBias)
        {
            Unbound.Runtime.Profiling.RenderStats.BreakSrpBatch();
            Reserve(9);
            int pos = s_Length;
            fixed (byte* p = &s_Buffer[pos])
            {
                p[0] = DepthBiasOp;
                Unsafe.WriteUnaligned(p + 1, bias);
                Unsafe.WriteUnaligned(p + 5, slopeBias);
            }
            s_Length = pos + 9;
        }

        /// <summary>The culling of the draws that follow, overriding their passes' (and nothing
        /// else of their state), or none: a TwoSided shadow caster's.</summary>
        internal static void CullOverride(UnityEngine.Rendering.CullMode? cull)
        {
            if (!cull.HasValue)
            {
                StateOverride(null);
                return;
            }
            StateOverride(new UnityEngine.Rendering.RenderStateBlock((UnityEngine.Rendering.RenderStateMask)CullOnlyMask)
            {
                rasterState = new UnityEngine.Rendering.RasterState(cull.Value),
            });
        }

        /// <summary>The render state override the draws now get (the last <see cref="StateOverride"/>).</summary>
        internal static UnityEngine.Rendering.RenderStateBlock? CurrentOverride { get; private set; }

        /// <summary>A state override mask bit of Unbound's own: the raster state's culling alone.</summary>
        const int CullOnlyMask = 16;

        /// <summary>A state override mask bit of Unbound's own: the engine's stencil bits (the
        /// block's reference) written on every pixel the draws that follow draw, with no stencil
        /// test, beside the bits of their passes' own stencil reference the block's read mask
        /// keeps (NativeApi 90).</summary>
        internal const int EngineStencilMask = 32;

        /// <summary>The render state overrides of the draws that follow (a renderer list's
        /// RenderStateBlock), or none.</summary>
        internal static void StateOverride(UnityEngine.Rendering.RenderStateBlock? block)
        {
            Unbound.Runtime.Profiling.RenderStats.BreakSrpBatch();
            CurrentOverride = block;
            U8(StateOverrideOp);
            if (!block.HasValue || block.Value.mask == UnityEngine.Rendering.RenderStateMask.Nothing)
            {
                U8(0);
                return;
            }
            var b = block.Value;
            U8(1);
            U32((uint)b.mask);
            var t = b.blendState.blendState0;
            U8((byte)t.writeMask);
            U8((byte)t.sourceColorBlendMode);
            U8((byte)t.destinationColorBlendMode);
            U8((byte)t.sourceAlphaBlendMode);
            U8((byte)t.destinationAlphaBlendMode);
            U8((byte)t.colorBlendOperation);
            U8((byte)t.alphaBlendOperation);
            var r = b.rasterState;
            U8((byte)r.cullingMode);
            I32(r.offsetUnits);
            F32(r.offsetFactor);
            U8(r.conservative ? (byte)1 : (byte)0);
            var d = b.depthState;
            U8(d.writeEnabled ? (byte)1 : (byte)0);
            U8((byte)d.compareFunction);
            var s = b.stencilState;
            U8(s.enabled ? (byte)1 : (byte)0);
            U8((byte)b.stencilReference);
            U8(s.readMask);
            U8(s.writeMask);
            U8((byte)s.compareFunctionFront);
            U8((byte)s.passOperationFront);
            U8((byte)s.failOperationFront);
            U8((byte)s.zFailOperationFront);
            U8((byte)s.compareFunctionBack);
            U8((byte)s.passOperationBack);
            U8((byte)s.failOperationBack);
            U8((byte)s.zFailOperationBack);
        }

        static bool SameTags(string[] a, string[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        /// <summary>A per-draw property with its texture handle resolved (resolving can upload, which
        /// must not happen in the middle of a command).</summary>
        struct PropertyValue
        {
            internal int PropertyId;
            internal uint StreamStringId;
            internal byte Kind;
            internal Vector4 Vector;
            /// <summary>An int's value, exact (a float holds 24 bits of it).</summary>
            internal int Int;
            internal Matrix4x4 Matrix;
            internal ulong Texture;
            internal uint Components;
            internal float[] Array;
            internal Vector4[] VectorArray;
            internal Matrix4x4[] MatrixArray;
            /// <summary>A shared array (<see cref="SharedArrayKind"/>): defined in the stream, or
            /// referenced when it is already (decided when written: resolving can hand over).</summary>
            internal SharedArray Shared;
        }

        static uint s_DefaultRenderingLayer = 1u;

        /// <summary>Updates the renderer's default <c>unity_RenderingLayer</c> (0 for Built-in RP
        /// on measured 6000.0, 1 for SRP / unmeasured releases) only when the active pipeline mode
        /// changes, keeping Built-in draws free of per-draw properties.</summary>
        internal static void SyncDefaultRenderingLayer()
        {
            uint desired = Compat.RenderingMeasured && UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline == null ? 0u : 1u;
            if (desired == s_DefaultRenderingLayer) return;
            s_DefaultRenderingLayer = desired;
            U8(DefaultRenderingLayerOp);
            U32(desired);
        }

        internal static void ResetDefaultRenderingLayerForTests() => s_DefaultRenderingLayer = 1u;

        /// <summary>Appends a <c>Command::SignalFence</c> marker to the render stream in strict
        /// submission order without allocating or flushing the stream.</summary>
        internal static void SignalFence(ulong sequence)
        {
            U8(SignalFenceOp);
            U64(sequence);
        }

        static readonly List<PropertyValue> s_Properties = new List<PropertyValue>();

        static void ResolveTypedBuffer(DrawPropertyBuffer buffer, int command, PendingMotion motion, uint propCount, bool deduplicate)
        {
            var entries = buffer.Entries;
            for (int i = 0; i < entries.Length; i++)
            {
                ref readonly var e = ref entries[i];
                if (command >= 0 && e.PropertyId == s_BaseCommandId) continue;
                if (IsMotionValue(motion, e.PropertyId)) continue;
                if ((uint)e.PropertyId >= propCount) continue;
                var value = new PropertyValue { PropertyId = e.PropertyId, Kind = e.Kind };
                switch (e.Kind)
                {
                    case FloatKind: value.Vector = new Vector4(e.Float, 0, 0, 0); break;
                    case IntKind: value.Int = e.Int; break;
                    case VectorKind: value.Vector = e.Vector; break;
                    case MatrixKind: value.Matrix = e.Matrix; break;
                    case TextureKind: value.Texture = TextureHandles.Of(e.Texture); break;
                    case ArrayKind:
                        if (e.VectorArray != null)
                        {
                            value.Components = 4;
                            value.VectorArray = e.VectorArray;
                        }
                        else if (e.MatrixArray != null)
                        {
                            value.Components = 16;
                            value.MatrixArray = e.MatrixArray;
                        }
                        else continue;
                        break;
                    default: continue;
                }
                if (deduplicate)
                {
                    bool replaced = false;
                    for (int j = 0; j < s_Properties.Count; j++)
                    {
                        if (s_Properties[j].PropertyId == value.PropertyId)
                        {
                            s_Properties[j] = value;
                            replaced = true;
                            break;
                        }
                    }
                    if (!replaced) s_Properties.Add(value);
                }
                else
                {
                    s_Properties.Add(value);
                }
            }
        }

        static void Resolve(Dictionary<int, object> properties, DrawPropertyBuffer typedProperties = null, DrawPropertyBuffer extraProperties = null)
        {
            s_Properties.Clear();
            // An indirect draw's command index wins over a block's value of the same name.
            int command = s_PendingCommand;
            s_PendingCommand = -1;
            if (command >= 0)
                s_Properties.Add(new PropertyValue { PropertyId = s_BaseCommandId, Kind = IntKind, Int = command });
            var motion = s_PendingMotion;
            s_PendingMotion = PendingMotion.None;
            if (motion == PendingMotion.RenderPipeline)
            {
                s_Properties.Add(new PropertyValue { PropertyId = s_PreviousMId, Kind = MatrixKind, Matrix = s_MotionPrevious });
                s_Properties.Add(new PropertyValue { PropertyId = s_PreviousMIId, Kind = MatrixKind, Matrix = s_MotionPrevious.inverseDoublePrecision });
                s_Properties.Add(new PropertyValue { PropertyId = s_MotionParamsId, Kind = VectorKind, Vector = s_MotionParams });
            }
            else if (motion == PendingMotion.BuiltIn)
            {
                s_Properties.Add(new PropertyValue { PropertyId = s_BuiltinPreviousMId, Kind = MatrixKind, Matrix = s_MotionPrevious });
                s_Properties.Add(new PropertyValue { PropertyId = s_HasLastPositionDataId, Kind = FloatKind });
                s_Properties.Add(new PropertyValue { PropertyId = s_ForceNoMotionId, Kind = FloatKind, Vector = s_MotionParams });
                s_Properties.Add(new PropertyValue { PropertyId = s_MotionVectorDepthBiasId, Kind = FloatKind });
            }
            uint propCount = (uint)Shader.PropertyCount;
            if (properties != null)
            {
                foreach (var p in properties)
                {
                    if (command >= 0 && p.Key == s_BaseCommandId) continue;
                    if (IsMotionValue(motion, p.Key)) continue;
                    if ((uint)p.Key >= propCount) continue;
                    var value = new PropertyValue { PropertyId = p.Key };
                    switch (p.Value)
                    {
                        case float f: value.Kind = FloatKind; value.Vector = new Vector4(f, 0, 0, 0); break;
                        case int i: value.Kind = IntKind; value.Int = i; break;
                        case Vector4 v: value.Kind = VectorKind; value.Vector = v; break;
                        case Color c: value.Kind = VectorKind; value.Vector = c; break;
                        case Matrix4x4 m: value.Kind = MatrixKind; value.Matrix = m; break;
                        case Texture t: value.Kind = TextureKind; value.Texture = TextureHandles.Of(t); break;
                        case TextureElement e: value.Kind = TextureKind; value.Texture = TextureElements.MaterialHandle(e.Texture, e.Element); break;
                        case ComputeBuffer or GraphicsBuffer: value.Kind = BufferKind; value.Texture = Material.BufferHandle(p.Value); break;
                        case GraphicsBufferHandle h: value.Kind = BufferKind; value.Texture = h.value; break;
                        case SharedArray shared: value.Kind = SharedArrayKind; value.Shared = shared; break;
                        case Vector4[] vs: value.Kind = ArrayKind; value.Components = 4; value.VectorArray = vs; break;
                        case Matrix4x4[] ms: value.Kind = ArrayKind; value.Components = 16; value.MatrixArray = ms; break;
                        default:
                            if (!ArrayData(p.Value, out value.Components, out value.Array)) continue;
                            value.Kind = ArrayKind;
                            break;
                    }
                    s_Properties.Add(value);
                }
            }
            if (typedProperties != null && typedProperties.Count > 0)
                ResolveTypedBuffer(typedProperties, command, motion, propCount, deduplicate: s_Properties.Count > 0);
            if (extraProperties != null && extraProperties.Count > 0)
                ResolveTypedBuffer(extraProperties, command, motion, propCount, deduplicate: s_Properties.Count > 0);
        }

        /// <summary>A mesh's submesh with a material: <paramref name="pass"/> <see cref="ForwardPasses"/>
        /// draws the passes the built-in forward renderer draws, <see cref="AllPasses"/> every pass,
        /// else that pass of the shader. <paramref name="properties"/> override the material's for
        /// this draw (a MaterialPropertyBlock's values).</summary>
        internal static void InvalidateDrawPropertyReuse() => s_LastDrawProps = null;

        internal static void Draw(ulong mesh, int submesh, ulong material, int pass, in Matrix4x4 model, Color color,
            ulong mainTexture = 0, Rect? clip = null, Dictionary<int, object> properties = null, bool rawWinding = false, bool flipWinding = false,
            DrawTint tint = DrawTint.None, bool immutableProperties = false,
            DrawPropertyBuffer typedProperties = null, DrawPropertyBuffer extraProperties = null)
        {
            if (s_State.Scissor is Rect scissor) clip = clip.HasValue ? Intersect(clip.Value, scissor) : scissor;
            bool hasTyped = typedProperties != null && typedProperties.Count > 0;
            bool hasExtra = extraProperties != null && extraProperties.Count > 0;
            bool hasInternalPending = s_PendingCommand >= 0 || s_PendingMotion != PendingMotion.None || hasTyped || hasExtra;
            bool reuseProps = immutableProperties && !hasInternalPending && properties != null && properties.Count > 0
                && ReferenceEquals(properties, s_LastDrawProps) && properties.Count == s_LastDrawPropsCount;
            Span<PropertyValue> props = default;
            if (!reuseProps)
            {
                if (!hasInternalPending && (properties == null || properties.Count == 0))
                {
                    s_LastDrawProps = null;
                }
                else
                {
                    Resolve(properties, typedProperties, extraProperties);
                    props = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(s_Properties);
                    // Emit any DefineStringOp records after Resolve (which may trigger a stream flush)
                    // and before DrawOp so all string ids referenced by DrawOp are already defined.
                    if (props.Length > 0)
                    {
                        EnsureStreamSync();
                        for (int i = 0; i < props.Length; i++)
                            props[i].StreamStringId = InternPropertyIdFast(props[i].PropertyId);
                    }
                    if (immutableProperties && !hasInternalPending && properties != null && properties.Count > 0)
                    {
                        s_LastDrawProps = properties;
                        s_LastDrawPropsCount = properties.Count;
                    }
                    else
                    {
                        s_LastDrawProps = null;
                    }
                }
            }
            if (OnScreen) ScreenWrites++;
            Unbound.Runtime.Profiling.RenderStats.Draw(material, pass);
            if (mesh != s_LastPendingMesh)
            {
                s_PendingMeshes.Add(mesh);
                s_LastPendingMesh = mesh;
            }
            if (material != s_LastPendingMaterial)
            {
                s_PendingMaterials.Add(material);
                s_LastPendingMaterial = material;
            }
            s_PendingDrawOrDispatch = true;
            byte flags = (byte)((clip.HasValue ? 1 : 0) | (rawWinding ? 2 : 0) | (flipWinding ? 4 : 0)
                | (tint == DrawTint.Vertices ? 8 : 0) | (tint == DrawTint.Constant ? 16 : 0)
                | (reuseProps ? DrawFlagReuseProperties : 0));
            var clipRect = clip ?? default;
            int headerBytes = reuseProps ? 130 : 134;
            int fixedPropBytes = 0;
            bool allFixedProps = !reuseProps && props.Length > 0;
            if (allFixedProps)
            {
                for (int i = 0; i < props.Length; i++)
                {
                    switch (props[i].Kind)
                    {
                        case FloatKind:
                        case IntKind: fixedPropBytes += 9; break;
                        case VectorKind: fixedPropBytes += 21; break;
                        case MatrixKind: fixedPropBytes += 69; break;
                        case TextureKind: fixedPropBytes += 29; break;
                        case BufferKind: fixedPropBytes += 13; break;
                        default: allFixedProps = false; i = props.Length; break;
                    }
                }
            }
            int reserveBytes = allFixedProps ? headerBytes + fixedPropBytes : headerBytes;
            Reserve(reserveBytes);
            int pos = s_Length;
            fixed (byte* dst = &s_Buffer[pos])
            {
                dst[0] = DrawOp;
                Unsafe.WriteUnaligned(dst + 1, mesh);
                Unsafe.WriteUnaligned(dst + 9, submesh);
                Unsafe.WriteUnaligned(dst + 13, material);
                Unsafe.WriteUnaligned(dst + 21, pass);
                Unsafe.WriteUnaligned(dst + 25, model);
                Unsafe.WriteUnaligned(dst + 89, color);
                Unsafe.WriteUnaligned(dst + 105, mainTexture);
                dst[113] = flags;
                Unsafe.WriteUnaligned(dst + 114, clipRect);
                if (!reuseProps) Unsafe.WriteUnaligned(dst + 130, (uint)props.Length);
                if (allFixedProps)
                {
                    byte* wp = dst + headerBytes;
                    for (int i = 0; i < props.Length; i++)
                    {
                        ref readonly var p = ref props[i];
                        Unsafe.WriteUnaligned(wp, p.StreamStringId);
                        wp[4] = p.Kind;
                        switch (p.Kind)
                        {
                            case FloatKind:
                                Unsafe.WriteUnaligned(wp + 5, p.Vector.x);
                                wp += 9;
                                break;
                            case IntKind:
                                Unsafe.WriteUnaligned(wp + 5, p.Int);
                                wp += 9;
                                break;
                            case VectorKind:
                                Unsafe.WriteUnaligned(wp + 5, p.Vector);
                                wp += 21;
                                break;
                            case MatrixKind:
                                Unsafe.WriteUnaligned(wp + 5, p.Matrix);
                                wp += 69;
                                break;
                            case TextureKind:
                                Unsafe.WriteUnaligned(wp + 5, p.Texture);
                                Unsafe.WriteUnaligned(wp + 13, new Vector4(1f, 1f, 0f, 0f));
                                wp += 29;
                                break;
                            case BufferKind:
                                Unsafe.WriteUnaligned(wp + 5, p.Texture);
                                wp += 13;
                                break;
                        }
                    }
                }
            }
            s_Length = pos + reserveBytes;
            if (reuseProps || props.Length == 0 || allFixedProps) return;
            for (int i = 0; i < props.Length; i++)
            {
                ref readonly var p = ref props[i];
                U32(p.StreamStringId);
                if (p.Kind == SharedArrayKind && s_SharedArrays.TryGetValue(p.Shared, out uint id))
                {
                    U8(ArrayRefKind);
                    U32(id);
                    continue;
                }
                U8(p.Kind);
                switch (p.Kind)
                {
                    case FloatKind: F32(p.Vector.x); break;
                    case IntKind: I32(p.Int); break;
                    case VectorKind: Vec4(p.Vector); break;
                    case MatrixKind: Matrix(p.Matrix); break;
                    case TextureKind: U64(p.Texture); Vec4(new Vector4(1, 1, 0, 0)); break;
                    case BufferKind: U64(p.Texture); break;
                    case ArrayKind:
                        if (p.VectorArray != null) Vector4s(p.VectorArray);
                        else if (p.MatrixArray != null) Matrix4x4s(p.MatrixArray);
                        else Floats(p.Components, p.Array);
                        break;
                    case SharedArrayKind:
                        uint next = (uint)s_SharedArrays.Count;
                        s_SharedArrays.Add(p.Shared, next);
                        U32(next);
                        Floats(p.Shared.Components, p.Shared.Data);
                        break;
                }
            }
        }

        /// <summary>A <see cref="Vector4"/> array written directly into the command stream without
        /// allocating an intermediate <see cref="float"/> array.</summary>
        static void Vector4s(Vector4[] data)
        {
            int count = data.Length * 4;
            U32(4);
            U32((uint)count);
            if (count == 0) return;
            int bytes = count * 4;
            Reserve(bytes);
            fixed (byte* dst = &s_Buffer[s_Length])
            {
                float* f = (float*)dst;
                for (int i = 0; i < data.Length; i++)
                {
                    f[0] = data[i].x;
                    f[1] = data[i].y;
                    f[2] = data[i].z;
                    f[3] = data[i].w;
                    f += 4;
                }
            }
            s_Length += bytes;
        }

        /// <summary>A <see cref="Matrix4x4"/> array written directly into the command stream without
        /// allocating an intermediate <see cref="float"/> array.</summary>
        static void Matrix4x4s(Matrix4x4[] data)
        {
            int count = data.Length * 16;
            U32(16);
            U32((uint)count);
            if (count == 0) return;
            int bytes = count * 4;
            Reserve(bytes);
            fixed (byte* dst = &s_Buffer[s_Length])
            {
                for (int i = 0; i < data.Length; i++)
                    Unsafe.WriteUnaligned(dst + i * 64, data[i]);
            }
            s_Length += bytes;
        }

        /// <summary>Fast single-reserve draw encoder for the common case of a white, unclipped,
        /// zero-property draw (with optional coalesced static-batch index range).</summary>
        internal static void DrawFastNoProps(ulong mesh, int submesh, ulong material, int pass, in Matrix4x4 model,
            bool flipWinding = false, uint indexStart = 0, uint indexCount = 0)
        {
            if (s_State.Scissor.HasValue || s_PendingCommand >= 0 || s_PendingMotion != PendingMotion.None)
            {
                if (indexCount > 0) DrawIndexRange(indexStart, indexCount, 0);
                Draw(mesh, submesh, material, pass, in model, UnityEngine.Color.white, flipWinding: flipWinding);
                return;
            }
            Unbound.Runtime.Profiling.RenderStats.Draw(material, pass);
            WriteDrawFastNoPropsBody(mesh, submesh, material, pass, in model, flipWinding, indexStart, indexCount);
        }

        /// <summary>Fast single-reserve draw encoder passing stats directly without staging static fields.</summary>
        internal static void DrawFastNoPropsWithStats(ulong mesh, int submesh, ulong material, int pass, in Matrix4x4 model,
            int passes, long triangles, long vertices, ulong srpKey,
            bool flipWinding = false, uint indexStart = 0, uint indexCount = 0)
        {
            if (s_State.Scissor.HasValue || s_PendingCommand >= 0 || s_PendingMotion != PendingMotion.None)
            {
                Unbound.Runtime.Profiling.RenderStats.NextDrawPasses(passes);
                Unbound.Runtime.Profiling.RenderStats.NextDrawGeometry(triangles, vertices);
                if (srpKey != 0UL) Unbound.Runtime.Profiling.RenderStats.NextDrawSrpKey(srpKey);
                if (indexCount > 0) DrawIndexRange(indexStart, indexCount, 0);
                Draw(mesh, submesh, material, pass, in model, UnityEngine.Color.white, flipWinding: flipWinding);
                return;
            }
            Unbound.Runtime.Profiling.RenderStats.DrawFast(material, pass, passes, triangles, vertices, srpKey);
            WriteDrawFastNoPropsBody(mesh, submesh, material, pass, in model, flipWinding, indexStart, indexCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void WriteDrawFastNoPropsBody(ulong mesh, int submesh, ulong material, int pass, in Matrix4x4 model,
            bool flipWinding, uint indexStart, uint indexCount)
        {
            s_LastDrawProps = null;
            if (OnScreen) ScreenWrites++;
            if (mesh != s_LastPendingMesh)
            {
                s_PendingMeshes.Add(mesh);
                s_LastPendingMesh = mesh;
            }
            if (material != s_LastPendingMaterial)
            {
                s_PendingMaterials.Add(material);
                s_LastPendingMaterial = material;
            }
            s_PendingDrawOrDispatch = true;
            bool hasRange = indexCount > 0;
            int totalBytes = hasRange ? 147 : 134;
            Reserve(totalBytes);
            int pos = s_Length;
            fixed (byte* basePtr = &s_Buffer[pos])
            {
                byte* dst = basePtr;
                if (hasRange)
                {
                    dst[0] = DrawIndexRangeOp;
                    Unsafe.WriteUnaligned(dst + 1, indexStart);
                    Unsafe.WriteUnaligned(dst + 5, indexCount);
                    Unsafe.WriteUnaligned(dst + 9, 0);
                    dst += 13;
                }
                dst[0] = DrawOp;
                Unsafe.WriteUnaligned(dst + 1, mesh);
                Unsafe.WriteUnaligned(dst + 9, submesh);
                Unsafe.WriteUnaligned(dst + 13, material);
                Unsafe.WriteUnaligned(dst + 21, pass);
                Unsafe.WriteUnaligned(dst + 25, model);
                Unsafe.WriteUnaligned(dst + 89, UnityEngine.Color.white);
                Unsafe.WriteUnaligned(dst + 105, 0UL);
                dst[113] = flipWinding ? (byte)4 : (byte)0;
                Unsafe.WriteUnaligned(dst + 114, 0UL);
                Unsafe.WriteUnaligned(dst + 122, 0UL);
                Unsafe.WriteUnaligned(dst + 130, 0u);
            }
            s_Length = pos + totalBytes;
        }

        /// <summary>Appends pre-encoded native draw commands (DrawOp / DrawIndexRangeOp /
        /// InstancedBatchOp) directly into the command buffer and updates pending handle tracking.</summary>
        internal static void AppendNativeDrawBytes(byte* bytes, int length, int drawCommands,
            ulong* usedMaterials, int usedMatCount, ulong* usedMeshes, int usedMeshCount)
        {
            if (length <= 0 || bytes == null) return;
            s_LastDrawProps = null;
            if (OnScreen && drawCommands > 0) ScreenWrites += drawCommands;
            for (int i = 0; i < usedMeshesCountSafe(usedMeshes, usedMeshCount); i++)
            {
                ulong mesh = usedMeshes[i];
                if (mesh != s_LastPendingMesh)
                {
                    s_PendingMeshes.Add(mesh);
                    s_LastPendingMesh = mesh;
                }
            }
            for (int i = 0; i < usedMaterialsCountSafe(usedMaterials, usedMatCount); i++)
            {
                ulong mat = usedMaterials[i];
                if (mat != s_LastPendingMaterial)
                {
                    s_PendingMaterials.Add(mat);
                    s_LastPendingMaterial = mat;
                }
            }
            s_PendingDrawOrDispatch = true;
            Reserve(length);
            int pos = s_Length;
            fixed (byte* dst = &s_Buffer[pos])
                Buffer.MemoryCopy(bytes, dst, length, length);
            s_Length = pos + length;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            static int usedMeshesCountSafe(ulong* ptr, int count) => ptr != null ? count : 0;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            static int usedMaterialsCountSafe(ulong* ptr, int count) => ptr != null ? count : 0;
        }

        /// <summary>An array's components per element, its length and its floats.</summary>
        static void Floats(uint components, ReadOnlySpan<float> data)
        {
            U32(components);
            U32((uint)data.Length);
            Reserve(data.Length * 4);
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(data).CopyTo(new Span<byte>(s_Buffer, s_Length, data.Length * 4));
            s_Length += data.Length * 4;
        }

        /// <summary>A global array: <paramref name="components"/> floats per element.</summary>
        internal static void GlobalArray(string name, uint components, ReadOnlySpan<float> data)
        {
            uint nameId = InternString(name);
            U8(GlobalOp);
            U32(nameId);
            U8(ArrayKind);
            Floats(components, data);
        }

        internal static void GlobalArray(int propertyId, uint components, ReadOnlySpan<float> data)
        {
            uint nameId = InternPropertyId(propertyId);
            U8(GlobalOp);
            U32(nameId);
            U8(ArrayKind);
            Floats(components, data);
        }

        /// <summary>An array value as floats: its components per element and its data.</summary>
        internal static bool ArrayData(object value, out uint components, out float[] data)
        {
            switch (value)
            {
                case float[] fs:
                    components = 1;
                    data = fs;
                    return true;
                case Vector4[] vs:
                    components = 4;
                    data = new float[vs.Length * 4];
                    for (int i = 0; i < vs.Length; i++) { data[i * 4] = vs[i].x; data[i * 4 + 1] = vs[i].y; data[i * 4 + 2] = vs[i].z; data[i * 4 + 3] = vs[i].w; }
                    return true;
                case Matrix4x4[] ms:
                    components = 16;
                    data = new float[ms.Length * 16];
                    for (int i = 0; i < ms.Length; i++) for (int k = 0; k < 16; k++) data[i * 16 + k] = ms[i][k];
                    return true;
                default:
                    components = 0;
                    data = null;
                    return false;
            }
        }

        internal static void GlobalBuffer(string name, ulong buffer) => WriteGlobalBuffer(InternString(name), buffer);

        internal static void GlobalBuffer(int propertyId, ulong buffer) => WriteGlobalBuffer(InternPropertyId(propertyId), buffer);

        /// <summary>A zeroed buffer of <paramref name="size"/> bytes (GraphicsBuffer.Target flags).</summary>
        internal static void CreateBuffer(ulong handle, long size, uint usage)
        {
            U8(CreateBufferOp);
            U64(handle);
            U64((ulong)size);
            U32(usage);
        }

        internal static void MeshBuffers(ulong mesh, GpuBufferStorage[] streams, GpuBufferStorage indices,
            UnityEngine.Rendering.VertexAttributeDescriptor[] layout, Mesh.MeshDataStore data, byte sourceSlot = 0, uint vertexMask = uint.MaxValue)
        {
            s_PendingMeshes.Add(mesh);
            U8(MeshBuffersOp); U64(mesh); U8(sourceSlot); U32(vertexMask); U32((uint)(data?.VertexCount ?? 0));
            for (int i=0;i<4;i++) { U64(streams?[i]?.Handle ?? 0); U32((uint)(data?.Stride(i) ?? 0)); }
            U32((uint)layout.Length);
            foreach (var d in layout) { U32((uint)d.attribute); U32((uint)d.format); U32((uint)d.dimension); U32((uint)d.stream); }
            U64(indices?.Handle ?? 0); U32(data?.IndexFormat == UnityEngine.Rendering.IndexFormat.UInt32 ? 4u : 2u); U32((uint)(data?.IndexCount ?? 0));
            U32((uint)(data?.SubMeshes.Count ?? 0));
            if (data != null)
                foreach (var sub in data.SubMeshes) { U32((uint)sub.indexStart); U32((uint)sub.indexCount); U32((uint)sub.topology); }
        }

        internal static void BufferData(ulong handle, long offset, ReadOnlySpan<byte> data)
        {
            U8(BufferDataOp);
            U64(handle);
            U64((ulong)offset);
            U32((uint)data.Length);
            Reserve(data.Length);
            data.CopyTo(new Span<byte>(s_Buffer, s_Length, data.Length));
            s_Length += data.Length;
        }

        internal static void ReleaseBuffer(ulong handle)
        {
            U8(ReleaseBufferOp);
            U64(handle);
        }

        /// <summary>A compute dispatch's property, resolved before the command is written.</summary>
        internal struct DispatchProperty
        {
            internal string Name;
            /// <summary><c>Shader.PropertyToID + 1</c> when known (0 falls back to <see cref="Name"/>).</summary>
            internal int PropertyIdPlusOne;
            internal byte Kind;
            internal Vector4 Vector;
            internal Matrix4x4 Matrix;
            internal int Int;
            internal float[] Array;
            internal uint Components;
            internal ulong Handle;
        }

        /// <summary>Copies <paramref name="size"/> bytes between buffers.</summary>
        internal static void CopyBuffer(ulong source, long sourceOffset, ulong destination, long destinationOffset, long size)
        {
            U8(CopyBufferOp);
            U64(source);
            U64((ulong)sourceOffset);
            U64(destination);
            U64((ulong)destinationOffset);
            U64((ulong)size);
        }

        /// <summary>Sets the hidden counter of an Append or Counter buffer.</summary>
        internal static void SetCounter(ulong buffer, uint value)
        {
            U8(SetCounterOp);
            U64(buffer);
            U32(value);
        }

        /// <summary>Writes the hidden counter of an Append or Counter buffer into another buffer.</summary>
        internal static void CopyCounter(ulong source, ulong destination, uint offset)
        {
            U8(CopyCounterOp);
            U64(source);
            U64(destination);
            U32(offset);
        }

        /// <summary>Runs a kernel of a <c>.compute</c> file over thread groups; with an
        /// <paramref name="args"/> buffer (not 0) the group counts are its three <c>uint</c>s at
        /// <paramref name="argsOffset"/>, read on the GPU.</summary>
        internal static void Dispatch(string file, string kernel, HashSet<string> keywords, int x, int y, int z, List<DispatchProperty> properties,
            ulong args = 0, uint argsOffset = 0)
        {
            s_DispatchKeywordIds.Clear();
            if (keywords != null && keywords.Count > 0)
            {
                foreach (var kw in keywords)
                    if (!string.IsNullOrEmpty(kw))
                        s_DispatchKeywordIds.Add(InternString(kw));
            }
            uint fileId = InternString(file);
            uint kernelId = InternString(kernel);
            s_DispatchPropIds.Clear();
            for (int i = 0; i < properties.Count; i++)
            {
                var p = properties[i];
                s_DispatchPropIds.Add(p.PropertyIdPlusOne > 0
                    ? InternPropertyId(p.PropertyIdPlusOne - 1)
                    : InternString(p.Name));
            }
            s_PendingDrawOrDispatch = true;
            if (args != 0)
            {
                U8(DispatchIndirectOp);
                U64(args);
                U32(argsOffset);
            }
            else U8(DispatchOp);
            U32(fileId);
            U32(kernelId);
            U32((uint)s_DispatchKeywordIds.Count);
            for (int i = 0; i < s_DispatchKeywordIds.Count; i++)
                U32(s_DispatchKeywordIds[i]);
            U32((uint)x);
            U32((uint)y);
            U32((uint)z);
            U32((uint)properties.Count);
            for (int i = 0; i < properties.Count; i++)
            {
                var p = properties[i];
                U32(s_DispatchPropIds[i]);
                U8(p.Kind);
                switch (p.Kind)
                {
                    case FloatKind: F32(p.Vector.x); break;
                    case IntKind: I32(p.Int); break;
                    case VectorKind: Vec4(p.Vector); break;
                    case MatrixKind: Matrix(p.Matrix); break;
                    case TextureKind: U64(p.Handle); Vec4(new Vector4(1, 1, 0, 0)); break;
                    case ImageKind: U64(p.Handle); I32(p.Int); break;
                    case BufferKind: U64(p.Handle); break;
                    case ArrayKind:
                        Floats(p.Components, p.Array);
                        break;
                }
            }
        }

        internal static void ResolveTexture(ulong texture, ulong destination)
        {
            TrackTexture(texture);
            TrackTexture(destination);
            U8(ResolveTextureOp);
            U64(texture);
            U64(destination);
        }

        internal static void ResolveFramebuffer(ulong source, ulong destination, bool retained,
            bool screenCamera, RectInt? screenRect)
        {
            TrackTexture(source);
            TrackTexture(destination);
            U8(ResolveFramebufferOp);
            U64(source);
            U64(destination);
            U8((byte)((retained ? 1 : 0) | (screenCamera ? 2 : 0) | (screenRect.HasValue ? 4 : 0)));
            if (screenRect is RectInt rect)
            {
                I32(rect.x);
                I32(rect.y);
                I32(rect.width);
                I32(rect.height);
            }
        }

        /// <summary>A native plugin's rendering callback, run in stream order. The stream is handed
        /// over at once: the callback has run when the call that issued it returns, as in the
        /// Editor, whose callbacks run on the main thread (tests/projects/nativegfx).</summary>
        /// <remarks>Without the native side (tests) the commands stay recorded.</remarks>
        internal static void PluginEvent(IntPtr callback, int eventId)
        {
            if (ProjectInfo.IsAndroidPlayer)
            {
                AndroidBridge.IssuePluginEvent(callback, eventId);
                return;
            }
            s_PendingPlugin = true;
            U8(PluginOp);
            U8(PluginEventKind);
            U64((ulong)callback);
            I32(eventId);
            HandOver();
        }

        /// <inheritdoc cref="PluginEvent"/>
        internal static void PluginEventAndData(IntPtr callback, int eventId, IntPtr data)
        {
            if (ProjectInfo.IsAndroidPlayer)
            {
                AndroidBridge.IssuePluginEventAndData(callback, eventId, data);
                return;
            }
            s_PendingPlugin = true;
            U8(PluginOp);
            U8(PluginEventAndDataKind);
            U64((ulong)callback);
            I32(eventId);
            U64((ulong)data);
            HandOver();
        }

        /// <summary>A plugin's texture update: begin and end events around the upload of the
        /// plugin's data into the texture's first level.</summary>
        internal static void PluginTextureUpdate(IntPtr callback, ulong texture, uint userData, bool v2, uint format, uint bytesPerPixel)
        {
            s_PendingPlugin = true;
            U8(PluginOp);
            U8(v2 ? PluginTextureUpdateV2Kind : PluginTextureUpdateV1Kind);
            U64((ulong)callback);
            U64(texture);
            U32(userData);
            U32(format);
            U32(bytesPerPixel);
            HandOver();
        }

        /// <summary>A plugin's custom blit into the current target.</summary>
        internal static void PluginCustomBlit(IntPtr callback, uint command, uint source, IntPtr destination, uint param, uint flags)
        {
            s_PendingPlugin = true;
            U8(PluginOp);
            U8(PluginCustomBlitKind);
            U64((ulong)callback);
            U32(command);
            U32(source);
            U64((ulong)destination);
            U32(param);
            U32(flags);
            HandOver();
        }

        /// <summary>Hands the commands to the renderer now, when there is one.</summary>
        static void HandOver()
        {
            if (Native.IsReady) Flush();
        }

        internal static void GenerateMips(ulong texture)
        {
            TrackTexture(texture);
            U8(GenerateMipsOp);
            U64(texture);
        }

        /// <summary>Copies texels between textures (a negative width copies the whole level).</summary>
        internal static void CopyTexture(ulong source, int sourceSlice, int sourceMip, RectInt sourceRect,
            ulong destination, int destinationSlice, int destinationMip, int destinationX, int destinationY)
        {
            if (destination == 0) ScreenWrites++;
            TrackTexture(source);
            TrackTexture(destination);
            U8(CopyTextureOp);
            U64(source);
            I32(sourceSlice);
            I32(sourceMip);
            I32(sourceRect.x); I32(sourceRect.y); I32(sourceRect.width); I32(sourceRect.height);
            U64(destination);
            I32(destinationSlice);
            I32(destinationMip);
            I32(destinationX);
            I32(destinationY);
        }

        /// <summary>Copies the whole depth buffer of a render texture (0: the screen) into another
        /// of its size (0: the screen's); the destination's stencil is cleared.</summary>
        internal static void CopyDepth(ulong source, ulong destination)
        {
            if (destination == 0) ScreenWrites++;
            TrackTexture(source);
            TrackTexture(destination);
            U8(CopyDepthOp);
            U64(source);
            U64(destination);
        }

        /// <summary>Copies the alpha channel of an RGBA8 source (slice 0, mip 0) into an Alpha8
        /// destination slice at mip 0 for <c>Graphics.ConvertTexture</c> on Metal.</summary>
        internal static void CopyTextureAlpha(ulong source, ulong destination, int destinationSlice)
        {
            if (destination == 0) ScreenWrites++;
            TrackTexture(source);
            TrackTexture(destination);
            U8(CopyTextureAlphaOp);
            U64(source);
            U64(destination);
            I32(destinationSlice);
        }

        /// <summary>Desaturates and dims the color attachment of <paramref name="target"/> (0: current
        /// screen) in place without altering its depth buffer.</summary>
        internal static void DesaturateTarget(ulong target, float saturation, float brightness, Color tint)
        {
            if (target == 0) ScreenWrites++;
            TrackTexture(target);
            U8(DesaturateTargetOp);
            U64(target);
            F32(saturation);
            F32(brightness);
            F32(tint.r);
            F32(tint.g);
            F32(tint.b);
            F32(tint.a);
        }

        /// <summary>Publishes <paramref name="textureHandle"/> (0 to clear) into the native Editor
        /// Asset Preview (<paramref name="isThumbnail"/> = false) or Project Browser Thumbnail
        /// (<paramref name="isThumbnail"/> = true) GPU slot with zero CPU pixel readback.</summary>
        internal static void PublishEditorPreview(ulong textureHandle, bool isRenderTarget, bool isThumbnail = false)
        {
            if (textureHandle != 0) TrackTexture(textureHandle);
            U8(PublishEditorPreviewOp);
            U64(textureHandle);
            byte flags = (byte)((isRenderTarget ? 1 : 0) | (isThumbnail ? 2 : 0));
            U8(flags);
        }

        /// <summary>Composites a screen-space selection silhouette outline from <paramref name="mask"/>
        /// (R = primary selected, G = child of selected) onto <paramref name="target"/> (0: current screen)
        /// without modifying depth.</summary>
        internal static void SelectionOutline(ulong target, ulong mask, Color primaryColor, Color childColor, float thickness)
        {
            if (mask == 0) return;
            if (target == 0) ScreenWrites++;
            TrackTexture(target);
            TrackTexture(mask);
            U8(SelectionOutlineOp);
            U64(target);
            U64(mask);
            F32(primaryColor.r);
            F32(primaryColor.g);
            F32(primaryColor.b);
            F32(primaryColor.a);
            F32(childColor.r);
            F32(childColor.g);
            F32(childColor.b);
            F32(childColor.a);
            F32(thickness);
        }
    }
}
