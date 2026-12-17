using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unbound.Runtime;

namespace UnityEngine.Rendering
{
    public partial class CommandBuffer
    {
        internal enum CmdKind : byte
        {
            WithoutEffect,
            Delegate,
            SetTarget,
            SetTargets,
            SetColorTargets,
            ClearRenderTarget,
            ClearRenderTargetMulti,
            SetViewport,
            EnableScissorRect,
            DisableScissorRect,
            SetViewProjectionMatrices,
            SetViewMatrix,
            SetProjectionMatrix,
            GetTemporaryRT,
            ReleaseTemporaryRT,
            DrawMesh,
            DrawRenderer,
            Blit,
            GenerateMips,
            ResolveAntiAliasedSurface,
            CopyTexture,
            ConvertTexture,
            SetRandomWriteTargetBuffer,
            SetRandomWriteTargetRT,
            ClearRandomWriteTargets,
            SetComputeFloatParam,
            SetComputeIntParam,
            SetComputeVectorParam,
            SetComputeMatrixParam,
            SetComputeFloatParams,
            SetComputeIntParams,
            SetComputeVectorArrayParam,
            SetComputeMatrixArrayParam,
            SetComputeTextureParam,
            SetComputeBufferParamCompute,
            SetComputeBufferParamGraphics,
            SetComputeBufferParamHandle,
            SetComputeConstantBufferCompute,
            SetComputeConstantBufferGraphics,
            DispatchCompute,
            DispatchComputeIndirect,
            SetGlobalBufferCompute,
            SetGlobalBufferGraphics,
            SetGlobalConstantBufferCompute,
            SetGlobalConstantBufferGraphics,
            SetBufferData,
            SetBufferCounterValueCompute,
            SetBufferCounterValueGraphics,
            CopyCounterValue,
            CopyBuffer,
            WaitAllAsyncReadbackRequests,
            SetGlobalFloat,
            SetGlobalInt,
            SetGlobalInteger,
            SetGlobalVector,
            SetGlobalColor,
            SetGlobalMatrix,
            SetGlobalFloatArray,
            SetGlobalVectorArray,
            SetGlobalMatrixArray,
            SetGlobalTexture,
            EnableGlobalKeyword,
            DisableGlobalKeyword,
            EnableMaterialKeyword,
            DisableMaterialKeyword,
            EnableComputeKeyword,
            DisableComputeKeyword,
            SetGlobalDepthBias,
            SetInvertCulling,
            SetWireframe,
            SetInstanceMultiplier,
            IssuePluginEvent,
            IssuePluginEventAndData,
            IssuePluginCustomBlit,
            IssuePluginTextureUpdate,
            IncrementUpdateCount,
            SetShadowSamplingMode,
            DrawRendererList,
            SetupCameraProperties,
            InvokeOnRenderObjectCallbacks,
            BeginRenderPass,
            NextSubPass,
            EndRenderPass,
            DrawProcedural,
            DrawProceduralIndirect,
            DrawMeshIndirect,
            DrawIndexedProcedural,
            DrawMeshInstanced,
            CreateGraphicsFence,
            WaitOnAsyncGraphicsFence,
        }

        internal struct Cmd
        {
            internal CmdKind Kind;
            internal byte Byte0;
            internal byte Byte1;
            internal int Int0;
            internal int Int1;
            internal int Int2;
            internal int Int3;
            internal Vector4 Vec;
            internal object Obj0;
            internal object Obj1;
            internal object Obj2;
        }

        struct CopyTextureArgs
        {
            internal int SrcElement, SrcMip, SrcX, SrcY, SrcWidth, SrcHeight;
            internal int DstElement, DstMip, DstX, DstY;
        }

        struct RenderPassMeta
        {
            internal int Width, Height, Samples, DepthIndex;
            internal int AttStart, AttCount, SubStart, SubCount;
        }

        internal readonly List<Cmd> m_Commands = new List<Cmd>();
        List<Matrix4x4> m_Matrices;
        List<RenderTargetIdentifier> m_Targets;
        List<RenderTextureDescriptor> m_Descriptors;
        List<RendererList> m_RendererLists;
        List<DrawSetup> m_DrawSetups;
        List<GraphicsFence> m_Fences;
        List<IntPtr> m_Ptrs;
        List<ulong> m_Ulongs;
        List<CopyTextureArgs> m_CopyArgs;
        List<Color> m_ClearColors;
        List<Dictionary<int, object>> m_PropDicts;
        internal int m_PropDictUsed;
        byte[] m_BufferDataBytes;
        int m_BufferDataLength;
        const int MaxRetainedBufferDataSlab = 2 * 1024 * 1024;

        static readonly ulong[][] s_MrtHandles = NewMrtHandles();
        static readonly Color[][] s_ClearColorBuffers = NewClearColorBuffers();

        static ulong[][] NewMrtHandles()
        {
            var buffers = new ulong[17][];
            for (int i = 0; i < buffers.Length; i++) buffers[i] = new ulong[i];
            return buffers;
        }

        static ulong[] RentMrtHandles(int count) => count < s_MrtHandles.Length ? s_MrtHandles[count] : new ulong[count];

        static Color[][] NewClearColorBuffers()
        {
            var buffers = new Color[9][];
            for (int i = 0; i < buffers.Length; i++) buffers[i] = new Color[i];
            return buffers;
        }

        internal void AddCmd(in Cmd cmd, int size = UnmeasuredCommandSize)
        {
            m_Commands.Add(cmd);
            Grow(size);
        }

        internal int AddMatrix(in Matrix4x4 m)
        {
            m_Matrices ??= new List<Matrix4x4>();
            int index = m_Matrices.Count;
            m_Matrices.Add(m);
            return index;
        }

        internal int AddMatrices(in Matrix4x4 a, in Matrix4x4 b)
        {
            m_Matrices ??= new List<Matrix4x4>();
            int index = m_Matrices.Count;
            m_Matrices.Add(a);
            m_Matrices.Add(b);
            return index;
        }

        internal int AddTarget(in RenderTargetIdentifier rt)
        {
            m_Targets ??= new List<RenderTargetIdentifier>();
            int index = m_Targets.Count;
            m_Targets.Add(rt);
            return index;
        }

        internal int AddTargets(in RenderTargetIdentifier a, in RenderTargetIdentifier b)
        {
            m_Targets ??= new List<RenderTargetIdentifier>();
            int index = m_Targets.Count;
            m_Targets.Add(a);
            m_Targets.Add(b);
            return index;
        }

        internal int AddDescriptor(in RenderTextureDescriptor desc)
        {
            m_Descriptors ??= new List<RenderTextureDescriptor>();
            int index = m_Descriptors.Count;
            m_Descriptors.Add(desc);
            return index;
        }

        internal int AddRendererList(RendererList list)
        {
            m_RendererLists ??= new List<RendererList>();
            int index = m_RendererLists.Count;
            m_RendererLists.Add(list);
            return index;
        }

        internal int AddDrawSetup(in DrawSetup setup)
        {
            m_DrawSetups ??= new List<DrawSetup>();
            int index = m_DrawSetups.Count;
            m_DrawSetups.Add(setup);
            return index;
        }

        internal int AddFence(GraphicsFence fence)
        {
            m_Fences ??= new List<GraphicsFence>();
            int index = m_Fences.Count;
            m_Fences.Add(fence);
            return index;
        }

        internal int AddPtr(IntPtr ptr)
        {
            m_Ptrs ??= new List<IntPtr>();
            int index = m_Ptrs.Count;
            m_Ptrs.Add(ptr);
            return index;
        }

        internal int AddPtrs(IntPtr a, IntPtr b)
        {
            m_Ptrs ??= new List<IntPtr>();
            int index = m_Ptrs.Count;
            m_Ptrs.Add(a);
            m_Ptrs.Add(b);
            return index;
        }

        internal int AddUlong(ulong value)
        {
            m_Ulongs ??= new List<ulong>();
            int index = m_Ulongs.Count;
            m_Ulongs.Add(value);
            return index;
        }

        internal Dictionary<int, object> SnapshotProperties(MaterialPropertyBlock properties)
        {
            if (properties == null || properties.isEmpty) return null;
            m_PropDicts ??= new List<Dictionary<int, object>>();
            Dictionary<int, object> dict;
            if (m_PropDictUsed < m_PropDicts.Count)
                dict = m_PropDicts[m_PropDictUsed];
            else
                m_PropDicts.Add(dict = new Dictionary<int, object>(properties.m_Values.Count));
            m_PropDictUsed++;
            foreach (var pair in properties.m_Values) dict[pair.Key] = pair.Value;
            return dict;
        }

        void ClearStorage()
        {
            m_Matrices?.Clear();
            m_Targets?.Clear();
            m_Descriptors?.Clear();
            m_RendererLists?.Clear();
            m_DrawSetups?.Clear();
            m_Fences?.Clear();
            m_Ptrs?.Clear();
            m_Ulongs?.Clear();
            m_CopyArgs?.Clear();
            m_ClearColors?.Clear();
            if (m_PropDicts != null)
            {
                for (int i = 0; i < m_PropDictUsed; i++) m_PropDicts[i].Clear();
                m_PropDictUsed = 0;
            }
            m_BufferDataLength = 0;
            if (m_BufferDataBytes != null && m_BufferDataBytes.Length > MaxRetainedBufferDataSlab)
                m_BufferDataBytes = null;
        }

        void ExecuteCommand(in Cmd cmd, Context c)
        {
            switch (cmd.Kind)
            {
                case CmdKind.WithoutEffect:
                    return;
                case CmdKind.Delegate:
                    ((Action<Context>)cmd.Obj0)(c);
                    return;
                case CmdKind.SetTarget:
                {
                    var rtId = m_Targets[cmd.Int0];
                    if (WarnMissingBuiltin(rtId, c, "SetRenderTarget")) return;
                    BindTarget(Resolve(rtId, c), cmd.Int1, cmd.Int2);
                    c.BoundTargets = true;
                    return;
                }
                case CmdKind.SetTargets:
                {
                    var color = m_Targets[cmd.Int0];
                    var depth = m_Targets[cmd.Int0 + 1];
                    if (color.Type == BuiltinRenderTextureType.None || depth.Type == BuiltinRenderTextureType.None)
                    {
                        c.BoundTargets = true;
                        BindNothing();
                        return;
                    }
                    if (WarnMissingBuiltin(color, c, "SetRenderTarget") || WarnMissingBuiltin(depth, c, "SetRenderTarget"))
                        return;
                    c.BoundTargets = true;
                    var colorTexture = Resolve(color, c);
                    ulong colorHandle = TextureHandles.Of(colorTexture);
                    ulong depthHandle = depth == color ? 0 : TextureHandles.Of(Resolve(depth, c));
                    RenderTexture.SetActiveQuietly(colorTexture as RenderTexture);
                    GfxStream.SetTarget(colorHandle, depthHandle, cmd.Int1, cmd.Int2, GfxStream.LayersOf(colorTexture));
                    return;
                }
                case CmdKind.SetColorTargets:
                {
                    if (cmd.Byte0 != 0)
                    {
                        c.BoundTargets = true;
                        BindNothing();
                        return;
                    }
                    int start = cmd.Int0, count = cmd.Int1;
                    var targets = m_Targets;
                    for (int i = 0; i < count; i++)
                        if (WarnMissingBuiltin(targets[start + i], c, "SetRenderTarget")) return;
                    var depth = targets[start + count];
                    if (WarnMissingBuiltin(depth, c, "SetRenderTarget")) return;
                    c.BoundTargets = true;
                    var first = Resolve(targets[start], c);
                    var handles = RentMrtHandles(count);
                    for (int i = 0; i < count; i++) handles[i] = TextureHandles.Of(Resolve(targets[start + i], c));
                    ulong depthHandle = depth == targets[start] ? 0 : TextureHandles.Of(Resolve(depth, c));
                    RenderTexture.SetActiveQuietly(first as RenderTexture);
                    GfxStream.SetTargets(handles, depthHandle, cmd.Int2, cmd.Int3, GfxStream.LayersOf(first));
                    return;
                }
                case CmdKind.ClearRenderTarget:
                {
                    var clearFlags = (RTClearFlags)cmd.Int0;
                    byte flags = (byte)(((clearFlags & RTClearFlags.Color) != 0 ? GfxStream.ClearColor : 0)
                        | ((clearFlags & RTClearFlags.Depth) != 0 ? GfxStream.ClearDepth : 0)
                        | ((clearFlags & RTClearFlags.Stencil) != 0 ? GfxStream.ClearStencil : 0));
                    if (flags != 0)
                        GfxStream.Clear(flags, new Color(cmd.Vec.x, cmd.Vec.y, cmd.Vec.z, cmd.Vec.w),
                            BitConverter.Int32BitsToSingle(cmd.Int2), (uint)cmd.Int1);
                    return;
                }
                case CmdKind.ClearRenderTargetMulti:
                {
                    int count = cmd.Byte0;
                    if (count < (GfxStream.Current.Colors?.Length ?? 1))
                    {
                        Debug.LogError("ClearRenderTarget: not enough background colors for the active render targets.");
                        return;
                    }
                    var clearFlags = (RTClearFlags)cmd.Int0;
                    byte flags = (byte)(((clearFlags & RTClearFlags.Color) != 0 ? GfxStream.ClearColor : 0)
                        | ((clearFlags & RTClearFlags.Depth) != 0 ? GfxStream.ClearDepth : 0)
                        | ((clearFlags & RTClearFlags.Stencil) != 0 ? GfxStream.ClearStencil : 0));
                    if (flags != 0)
                    {
                        var colors = s_ClearColorBuffers[count];
                        int start = cmd.Int3;
                        for (int i = 0; i < count; i++) colors[i] = m_ClearColors[start + i];
                        GfxStream.Clear(flags, colors, BitConverter.Int32BitsToSingle(cmd.Int2), (uint)cmd.Int1);
                    }
                    return;
                }
                case CmdKind.SetViewport:
                    GfxStream.Viewport(new Rect(cmd.Vec.x, cmd.Vec.y, cmd.Vec.z, cmd.Vec.w));
                    return;
                case CmdKind.EnableScissorRect:
                    GfxStream.Scissor(new Rect(cmd.Vec.x, cmd.Vec.y, cmd.Vec.z, cmd.Vec.w));
                    return;
                case CmdKind.DisableScissorRect:
                    GfxStream.Scissor(null);
                    return;
                case CmdKind.SetViewProjectionMatrices:
                {
                    var view = m_Matrices[cmd.Int0];
                    GfxStream.Camera(view, m_Matrices[cmd.Int0 + 1], CameraMatrixFlags(c, view));
                    return;
                }
                case CmdKind.SetViewMatrix:
                {
                    var view = m_Matrices[cmd.Int0];
                    GfxStream.Camera(view, GfxStream.Current.Projection, CameraMatrixFlags(c, view),
                        GfxStream.Current.NearClip, GfxStream.Current.FarClip, GfxStream.Current.HasClipPlanes);
                    return;
                }
                case CmdKind.SetProjectionMatrix:
                    GfxStream.Camera(GfxStream.Current.View, m_Matrices[cmd.Int0], CameraMatrixFlags(c, GfxStream.Current.View));
                    return;
                case CmdKind.GetTemporaryRT:
                {
                    var d = m_Descriptors[cmd.Int1];
                    if (d.width < 0) d.width = Math.Max(1, (c.Camera != null ? c.Camera.pixelWidth : Screen.width) / -d.width);
                    if (d.height < 0) d.height = Math.Max(1, (c.Camera != null ? c.Camera.pixelHeight : Screen.height) / -d.height);
                    int nameID = cmd.Int0;
                    if (NamedTemporaries.TryGetValue(nameID, out var previous)) ReleaseTemporaryForContext(c, previous);
                    var rt = RenderTexture.GetTemporary(d);
                    rt.filterMode = (FilterMode)cmd.Int2;
                    NamedTemporaries[nameID] = rt;
                    Shader.SetGlobalTexture(nameID, rt);
                    return;
                }
                case CmdKind.ReleaseTemporaryRT:
                {
                    int nameID = cmd.Int0;
                    if (NamedTemporaries.TryGetValue(nameID, out var rt))
                    {
                        ReleaseTemporaryForContext(c, rt);
                        NamedTemporaries.Remove(nameID);
                    }
                    return;
                }
                case CmdKind.DrawMesh:
                {
                    var mesh = (Mesh)cmd.Obj0;
                    var material = (Material)cmd.Obj1;
                    var values = (Dictionary<int, object>)cmd.Obj2;
                    int submeshIndex = cmd.Int0;
                    int shaderPass = cmd.Int1;
                    ulong meshHandle = mesh.Sync();
                    ulong materialHandle = material.Sync(profileDraw: false);
                    c.ObserveMaterialDraw(material);
                    if (shaderPass < 0) Unbound.Runtime.Profiling.RenderStats.NextDrawAllPasses(material);
                    Unbound.Runtime.Profiling.RenderStats.NextDrawMesh(mesh, submeshIndex);
                    GfxStream.Draw(meshHandle, submeshIndex, materialHandle,
                        shaderPass < 0 ? GfxStream.AllPasses : shaderPass,
                        m_Matrices[cmd.Int2], Color.white, properties: values,
                        rawWinding: Unbound.Runtime.Compat.ImmediateMeshKeepsWinding);
                    return;
                }
                case CmdKind.DrawRenderer:
                {
                    var renderer = (Renderer)cmd.Obj0;
                    var material = (Material)cmd.Obj1;
                    int submeshIndex = cmd.Int0;
                    int shaderPass = cmd.Int1;
                    using var pooled = Unbound.Runtime.DrawPropertyPool.Begin();
                    int pass = shaderPass < 0 ? GfxStream.AllPasses : shaderPass;
                    bool srp = GraphicsSettings.currentRenderPipeline != null;
                    var mesh = renderer.DrawGeometry(out var model);
                    if (mesh != null)
                    {
                        int drawSubmesh = renderer.MapDrawSubmesh(submeshIndex);
                        ulong meshHandle = mesh.Sync();
                        ulong materialHandle = material.Sync(profileDraw: false);
                        c.ObserveMaterialDraw(material);
                        if (shaderPass < 0) Unbound.Runtime.Profiling.RenderStats.NextDrawAllPasses(material);
                        Unbound.Runtime.Profiling.RenderStats.NextDrawMesh(mesh, drawSubmesh);
                        GfxStream.Draw(meshHandle, drawSubmesh, materialHandle, pass, model, Color.white,
                            properties: Unbound.Runtime.FrameBuilder.WithRenderingLayer(renderer.renderingLayerMask, renderer.BlockFor(submeshIndex)?.m_Values, srp),
                            flipWinding: renderer.DrawFlipWinding(model));
                        return;
                    }
                    var camera = Camera.current ?? Camera.main;
                    if (camera == null) return;
                    using var ctxScope = Unbound.Runtime.FrameBuilder.RentContext(camera);
                    using var itemsScope = Unbound.Runtime.FrameBuilder.RentDrawItems(out var items);
                    Unbound.Runtime.FrameBuilder.s_CameraRenderEpoch++;
                    using (Unbound.Runtime.FrameBuilder.SuspendListFilter())
                        renderer.CollectDraws(ctxScope.Context, items);
                    ulong handle = material.Sync(profileDraw: false);
                    for (int i = 0; i < items.Count; i++)
                    {
                        var item = items[i];
                        if (items.Count > 1 && i != submeshIndex) continue;
                        material.MarkProfilerDrawEmitted();
                        if (shaderPass < 0) Unbound.Runtime.Profiling.RenderStats.NextDrawAllPasses(material);
                        Unbound.Runtime.Profiling.RenderStats.NextDrawGeometry(item.Triangles, item.Vertices);
                        GfxStream.Draw(item.Mesh, item.Submesh, handle, pass, item.Model, item.Color, item.MainTexture,
                            item.ClipEnabled ? item.Clip : (Rect?)null,
                            Unbound.Runtime.FrameBuilder.WithRenderingLayer(renderer.renderingLayerMask, item.Properties, srp),
                            tint: item.Tint);
                    }
                    return;
                }
                case CmdKind.Blit:
                {
                    var texture = cmd.Obj0 as Texture ?? (cmd.Byte0 != 0 ? Resolve(m_Targets[cmd.Int0], c) : null);
                    var mat = (Material)cmd.Obj1;
                    var dest = m_Targets[cmd.Int0 + (cmd.Byte0 != 0 ? 1 : 0)];
                    if (WarnMissingBuiltin(dest, c, "Blit")) return;
                    int pass = cmd.Int1, sourceSlice = cmd.Int2, destSlice = cmd.Int3;
                    var scale = new Vector2(cmd.Vec.x, cmd.Vec.y);
                    var offset = new Vector2(cmd.Vec.z, cmd.Vec.w);
                    if (mat == null && sourceSlice < 0 && Immediate.ArraySlices(texture) > 0) texture = Immediate.HalfGray;
                    var target = Resolve(dest, c);
                    c.BoundTargets = true;
                    if (mat == null && Immediate.BlitArraySlice(texture, target, Math.Max(0, sourceSlice), destSlice, scale, offset))
                    {
                        RenderTexture.SetActiveQuietly(target as RenderTexture);
                        return;
                    }
                    using var pooled = DrawPropertyPool.Begin();
                    Dictionary<int, object> properties = null;
                    bool hasST = scale != Vector2.one || offset != Vector2.zero;
                    if (texture != null || hasST)
                    {
                        properties = DrawPropertyPool.Copy(null);
                        if (texture != null) properties[s_MainTex] = texture;
                        if (hasST) properties[s_MainTexST] = DrawPropertyPool.Vector4Box(cmd.Vec);
                    }
                    Immediate.BlitWith(TextureHandles.Of(target), mat ?? Immediate.BlitCopy, pass, properties, destSlice, layers: GfxStream.LayersOf(target));
                    RenderTexture.SetActiveQuietly(target as RenderTexture);
                    return;
                }
                case CmdKind.GenerateMips:
                    if (Resolve(m_Targets[cmd.Int0], c) is RenderTexture mipRt) mipRt.GenerateMips();
                    else Debug.LogError("CommandBuffer.GenerateMips: the target is not a render texture.");
                    return;
                case CmdKind.ResolveAntiAliasedSurface:
                {
                    var rt = (RenderTexture)cmd.Obj0;
                    if (rt != null) rt.WriteCommandResolve((RenderTexture)cmd.Obj1, c);
                    return;
                }
                case CmdKind.CopyTexture:
                {
                    var src = m_Targets[cmd.Int0];
                    var dst = m_Targets[cmd.Int0 + 1];
                    var a = m_CopyArgs[cmd.Int1];
                    var sourceTexture = Resolve(src, c);
                    var destinationTexture = Resolve(dst, c);
                    Texture.WarnCopyUnderMipmapLimit("CommandBuffer.CopyTexture", sourceTexture);
                    Texture.WarnCopyUnderMipmapLimit("CommandBuffer.CopyTexture", destinationTexture);
                    if (sourceTexture == null || sourceTexture == RenderTexture.ScreenStandIn)
                    {
                        Debug.LogError("Graphics.CopyTexture called with null source texture");
                        return;
                    }
                    if (destinationTexture == null || destinationTexture == RenderTexture.ScreenStandIn)
                    {
                        Debug.LogError("Graphics.CopyTexture called with null destination texture");
                        return;
                    }
                    if (sourceTexture is Texture2D source2D && destinationTexture is Texture2D destination2D)
                    {
                        if (!Texture2D.ValidateBlockCopy(source2D, a.SrcMip, a.SrcX, a.SrcY, a.SrcWidth, a.SrcHeight, destination2D, a.DstMip, a.DstX, a.DstY)) return;
                        bool blocks = BlockFormats.BlockBytes(source2D.format) > 0 || BlockFormats.BlockBytes(destination2D.format) > 0;
                        if (blocks && a.SrcWidth < 0 && a.SrcElement == 0 && a.DstElement == 0)
                            Texture2D.CopyBlockData(source2D, a.SrcMip, destination2D, a.DstMip);
                        else if (!blocks && a.SrcElement == 0 && a.DstElement == 0 && source2D.isReadable && destination2D.isReadable)
                            Texture2D.CopyRetained(source2D, a.SrcMip, a.SrcX, a.SrcY, a.SrcWidth, a.SrcHeight, destination2D, a.DstMip, a.DstX, a.DstY);
                    }
                    if (!Graphics.ValidateDepthCopy(sourceTexture, a.SrcMip, a.SrcX, a.SrcY, a.SrcWidth, a.SrcHeight, destinationTexture, a.DstMip, a.DstX, a.DstY))
                        return;
                    ulong source = TextureHandles.Of(sourceTexture), destination = TextureHandles.Of(destinationTexture);
                    GfxStream.CopyTexture(source, a.SrcElement, a.SrcMip, new RectInt(a.SrcX, a.SrcY, a.SrcWidth, a.SrcHeight), destination, a.DstElement, a.DstMip, a.DstX, a.DstY);
                    return;
                }
                case CmdKind.ConvertTexture:
                    Graphics.ConvertTexture(Resolve(m_Targets[cmd.Int0], c), cmd.Int1, Resolve(m_Targets[cmd.Int0 + 1], c), cmd.Int2);
                    return;
                case CmdKind.SetRandomWriteTargetBuffer:
                {
                    var storage = (GpuBufferStorage)cmd.Obj0;
                    if (storage.Released) return;
                    if (cmd.Byte0 == 0) GpuBufferOps.SetCounter(storage, 0);
                    RandomWriteTargets.Set(cmd.Int0, storage.Handle);
                    return;
                }
                case CmdKind.SetRandomWriteTargetRT:
                {
                    if (Resolve(m_Targets[cmd.Int0], c) is RenderTexture texture)
                    {
                        if (!texture.enableRandomWrite)
                            Debug.LogError($"CommandBuffer: RenderTexture '{texture.name}' cannot be used with SetRandomWriteTarget because it does not have random write enabled");
                        else
                            RandomWriteTargets.SetTexture(cmd.Int1, texture.IsCreated() ? texture.m_NativeHandle : 0);
                    }
                    else RandomWriteTargets.Set(cmd.Int1, 0);
                    return;
                }
                case CmdKind.ClearRandomWriteTargets:
                    RandomWriteTargets.Clear();
                    return;
                case CmdKind.SetComputeFloatParam:
                    ((ComputeShader)cmd.Obj0).SetFloat(cmd.Int0, cmd.Vec.x);
                    return;
                case CmdKind.SetComputeIntParam:
                    ((ComputeShader)cmd.Obj0).SetInt(cmd.Int0, cmd.Int1);
                    return;
                case CmdKind.SetComputeVectorParam:
                    ((ComputeShader)cmd.Obj0).SetVector(cmd.Int0, cmd.Vec);
                    return;
                case CmdKind.SetComputeMatrixParam:
                    ((ComputeShader)cmd.Obj0).SetMatrix(cmd.Int0, m_Matrices[cmd.Int1]);
                    return;
                case CmdKind.SetComputeFloatParams:
                    ((ComputeShader)cmd.Obj0).SetFloats(cmd.Int0, (float[])cmd.Obj1);
                    return;
                case CmdKind.SetComputeIntParams:
                    ((ComputeShader)cmd.Obj0).SetInts(cmd.Int0, (int[])cmd.Obj1);
                    return;
                case CmdKind.SetComputeVectorArrayParam:
                    ((ComputeShader)cmd.Obj0).SetVectorArray(cmd.Int0, (Vector4[])cmd.Obj1);
                    return;
                case CmdKind.SetComputeMatrixArrayParam:
                    ((ComputeShader)cmd.Obj0).SetMatrixArray(cmd.Int0, (Matrix4x4[])cmd.Obj1);
                    return;
                case CmdKind.SetComputeTextureParam:
                {
                    var cs = (ComputeShader)cmd.Obj0;
                    var tex = Resolve(m_Targets[cmd.Int2], c);
                    if (cmd.Byte0 != 0 && tex is RenderTexture rtTarget)
                        cs.SetTexture(cmd.Int0, cmd.Int1, rtTarget, cmd.Int3, (RenderTextureSubElement)cmd.Byte1);
                    else
                        cs.SetTexture(cmd.Int0, cmd.Int1, tex, cmd.Int3);
                    return;
                }
                case CmdKind.SetComputeBufferParamCompute:
                    ((ComputeShader)cmd.Obj0).SetBuffer(cmd.Int0, cmd.Int1, (ComputeBuffer)cmd.Obj1);
                    return;
                case CmdKind.SetComputeBufferParamGraphics:
                    ((ComputeShader)cmd.Obj0).SetBuffer(cmd.Int0, cmd.Int1, (GraphicsBuffer)cmd.Obj1);
                    return;
                case CmdKind.SetComputeBufferParamHandle:
                    ((ComputeShader)cmd.Obj0).SetBuffer(cmd.Int0, cmd.Int1, new GraphicsBufferHandle((uint)cmd.Int2));
                    return;
                case CmdKind.SetComputeConstantBufferCompute:
                    ((ComputeShader)cmd.Obj0).SetConstantBuffer(cmd.Int0, (ComputeBuffer)cmd.Obj1, cmd.Int1, cmd.Int2);
                    return;
                case CmdKind.SetComputeConstantBufferGraphics:
                    ((ComputeShader)cmd.Obj0).SetConstantBuffer(cmd.Int0, (GraphicsBuffer)cmd.Obj1, cmd.Int1, cmd.Int2);
                    return;
                case CmdKind.DispatchCompute:
                    ((ComputeShader)cmd.Obj0).Dispatch(cmd.Int0, cmd.Int1, cmd.Int2, cmd.Int3);
                    return;
                case CmdKind.DispatchComputeIndirect:
                    ((ComputeShader)cmd.Obj0).DispatchIndirect(cmd.Int0, (GpuBufferStorage)cmd.Obj1, (uint)cmd.Int1, null);
                    return;
                case CmdKind.SetGlobalBufferCompute:
                    Shader.SetGlobalBuffer(cmd.Int0, (ComputeBuffer)cmd.Obj0);
                    return;
                case CmdKind.SetGlobalBufferGraphics:
                    Shader.SetGlobalBuffer(cmd.Int0, (GraphicsBuffer)cmd.Obj0);
                    return;
                case CmdKind.SetGlobalConstantBufferCompute:
                    Shader.SetGlobalConstantBuffer(cmd.Int0, (ComputeBuffer)cmd.Obj0, cmd.Int1, cmd.Int2);
                    return;
                case CmdKind.SetGlobalConstantBufferGraphics:
                    Shader.SetGlobalConstantBuffer(cmd.Int0, (GraphicsBuffer)cmd.Obj0, cmd.Int1, cmd.Int2);
                    return;
                case CmdKind.SetBufferData:
                    ((GpuBufferStorage)cmd.Obj0).Write((long)m_Ulongs[cmd.Int0],
                        cmd.Int2 == 0 ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>(m_BufferDataBytes, cmd.Int1, cmd.Int2));
                    return;
                case CmdKind.SetBufferCounterValueCompute:
                    ((ComputeBuffer)cmd.Obj0).SetCounterValue((uint)cmd.Int0);
                    return;
                case CmdKind.SetBufferCounterValueGraphics:
                    ((GraphicsBuffer)cmd.Obj0).SetCounterValue((uint)cmd.Int0);
                    return;
                case CmdKind.CopyCounterValue:
                    GpuBufferOps.CopyCount((GpuBufferStorage)cmd.Obj0, (GpuBufferStorage)cmd.Obj1, (uint)cmd.Int0);
                    return;
                case CmdKind.CopyBuffer:
                    GpuBufferOps.CopyChecked((GpuBufferStorage)cmd.Obj0, (GpuBufferStorage)cmd.Obj1);
                    return;
                case CmdKind.WaitAllAsyncReadbackRequests:
                    AsyncGPUReadback.WaitAllRequests();
                    return;
                case CmdKind.SetGlobalFloat:
                    Shader.SetGlobalFloat(cmd.Int0, cmd.Vec.x);
                    return;
                case CmdKind.SetGlobalInt:
                    Shader.SetGlobalInt(cmd.Int0, cmd.Int1);
                    return;
                case CmdKind.SetGlobalInteger:
                    Shader.SetGlobalInteger(cmd.Int0, cmd.Int1);
                    return;
                case CmdKind.SetGlobalVector:
                    Shader.SetGlobalVector(cmd.Int0, cmd.Vec);
                    return;
                case CmdKind.SetGlobalColor:
                    Shader.SetGlobalColor(cmd.Int0, new Color(cmd.Vec.x, cmd.Vec.y, cmd.Vec.z, cmd.Vec.w));
                    return;
                case CmdKind.SetGlobalMatrix:
                    Shader.SetGlobalMatrix(cmd.Int0, m_Matrices[cmd.Int1]);
                    return;
                case CmdKind.SetGlobalFloatArray:
                    Shader.SetGlobalFloatArray(cmd.Int0, (float[])cmd.Obj0);
                    return;
                case CmdKind.SetGlobalVectorArray:
                    Shader.SetGlobalVectorArray(cmd.Int0, (Vector4[])cmd.Obj0);
                    return;
                case CmdKind.SetGlobalMatrixArray:
                    Shader.SetGlobalMatrixArray(cmd.Int0, (Matrix4x4[])cmd.Obj0);
                    return;
                case CmdKind.SetGlobalTexture:
                    GlobalTexture(cmd.Int0, m_Targets[cmd.Int1], (RenderTextureSubElement)cmd.Int2, c);
                    return;
                case CmdKind.EnableGlobalKeyword:
                    Shader.EnableKeyword((string)cmd.Obj0);
                    return;
                case CmdKind.DisableGlobalKeyword:
                    Shader.DisableKeyword((string)cmd.Obj0);
                    return;
                case CmdKind.EnableMaterialKeyword:
                    ((Material)cmd.Obj0).EnableKeyword((string)cmd.Obj1);
                    return;
                case CmdKind.DisableMaterialKeyword:
                    ((Material)cmd.Obj0).DisableKeyword((string)cmd.Obj1);
                    return;
                case CmdKind.EnableComputeKeyword:
                    ((ComputeShader)cmd.Obj0).EnableKeyword((string)cmd.Obj1);
                    return;
                case CmdKind.DisableComputeKeyword:
                    ((ComputeShader)cmd.Obj0).DisableKeyword((string)cmd.Obj1);
                    return;
                case CmdKind.SetGlobalDepthBias:
                    GfxStream.DepthBias(cmd.Vec.x, cmd.Vec.y);
                    return;
                case CmdKind.SetInvertCulling:
                    GL.invertCulling = cmd.Byte0 != 0;
                    return;
                case CmdKind.SetWireframe:
                    GL.wireframe = cmd.Byte0 != 0;
                    return;
                case CmdKind.SetInstanceMultiplier:
                    GfxStream.InstanceMultiplier((uint)cmd.Int0);
                    return;
                case CmdKind.IssuePluginEvent:
                    BindActiveOutsideCamera(c);
                    GfxStream.PluginEvent(m_Ptrs[cmd.Int0], cmd.Int1);
                    return;
                case CmdKind.IssuePluginEventAndData:
                    BindActiveOutsideCamera(c);
                    GfxStream.PluginEventAndData(m_Ptrs[cmd.Int0], cmd.Int1, m_Ptrs[cmd.Int0 + 1]);
                    return;
                case CmdKind.IssuePluginCustomBlit:
                {
                    var callback = m_Ptrs[cmd.Int0];
                    var sourceTexture = Resolve(m_Targets[cmd.Int1], c);
                    var destination = Resolve(m_Targets[cmd.Int1 + 1], c) as RenderTexture;
                    ulong packed = m_Ulongs[cmd.Int3];
                    uint command = (uint)cmd.Int2, commandParam = (uint)packed, commandFlags = (uint)(packed >> 32);
                    var buffer = NativePlugins.RenderBufferPointer(destination, false);
                    if (sourceTexture != null && sourceTexture is not RenderTexture)
                    {
                        BindActiveOutsideCamera(c);
                        Debug.LogError($"PPtr cast failed when dereferencing! Casting from {sourceTexture.GetType().Name} to RenderTexture!");
                        GfxStream.PluginCustomBlit(callback, command, 0, buffer, commandParam, commandFlags);
                        return;
                    }
                    var previous = GfxStream.Current;
                    var previousActive = RenderTexture.SaveActive();
                    ulong handle = TextureHandles.Of(destination);
                    RenderTexture.SetActiveQuietly(destination);
                    GfxStream.SetTarget(handle, 0, 0, 0, GfxStream.LayersOf(destination));
                    GfxStream.PluginCustomBlit(callback, command, NativePlugins.TextureId(TextureHandles.Of(sourceTexture)), buffer, commandParam, commandFlags);
                    RenderTexture.RestoreActive(previousActive);
                    GfxStream.Restore(previous);
                    return;
                }
                case CmdKind.IssuePluginTextureUpdate:
                    BindActiveOutsideCamera(c);
                    GfxStream.PluginTextureUpdate(m_Ptrs[cmd.Int0], TextureHandles.Of((Texture2D)cmd.Obj0), (uint)cmd.Int1, cmd.Byte0 != 0, (uint)cmd.Int2, (uint)cmd.Int3);
                    return;
                case CmdKind.IncrementUpdateCount:
                {
                    var dest = m_Targets[cmd.Int0];
                    if (dest.InstanceID != 0 && ObjectRegistry.FindById(dest.InstanceID) is Texture texture)
                        texture.IncrementUpdateCount();
                    return;
                }
                case CmdKind.SetShadowSamplingMode:
                {
                    var shadowmap = m_Targets[cmd.Int0];
                    var mode = (ShadowSamplingMode)cmd.Int1;
                    if (!RenderTexture.ShadowSamplingMeasured)
                    {
                        Stubs.Ignored("CommandBuffer.SetShadowSamplingMode", "is not honoured yet: the shadow map keeps its sampling mode");
                        return;
                    }
                    var resolved = Resolve(shadowmap, c);
                    if (resolved == null) return;
                    if (resolved is not RenderTexture rt)
                    {
                        Debug.LogError($"PPtr cast failed when dereferencing! Casting from {resolved.GetType().Name} to RenderTexture!");
                        return;
                    }
                    if (!rt.IsDepthOnly)
                    {
                        Debug.LogWarning("CommandBuffer.SetShadowSamplingMode should be used on a depth-only texture.", rt);
                        return;
                    }
                    if (!c.KeepShadowSamplingMode && c.ModifiedShadowMap != null && c.ModifiedShadowMap != rt)
                    {
                        Stubs.Ignored(
                            "CommandBuffer.SetShadowSamplingMode (multiple shadow maps)",
                            "changing more than one shadow map in a single CommandBuffer is unmeasured; only the last modified shadow map is restored");
                    }
                    c.ModifiedShadowMap = rt;
                    c.SavedShadowFilterMode = rt.filterMode;
                    rt.ApplyShadowSamplingState(mode, mode == ShadowSamplingMode.RawDepth ? FilterMode.Point : (FilterMode?)null);
                    return;
                }
                case CmdKind.DrawRendererList:
                    RendererLists.Draw(m_RendererLists[cmd.Int0]);
                    return;
                case CmdKind.SetupCameraProperties:
                    ScriptableRenderContext.SetupCamera((Camera)cmd.Obj0, bindTarget: false);
                    return;
                case CmdKind.InvokeOnRenderObjectCallbacks:
                    FrameBuilder.InvokeOnRenderObject();
                    return;
                case CmdKind.BeginRenderPass:
                {
                    var meta = m_PassMetas[cmd.Int0];
                    m_ActiveSubPassStart = meta.SubStart;
                    m_ActiveSubPassCount = meta.SubCount;
                    m_SubPass = 0;
                    var atts = meta.AttCount > 0 ? CollectionsMarshal.AsSpan(m_PassAttachments).Slice(meta.AttStart, meta.AttCount) : ReadOnlySpan<AttachmentDescriptor>.Empty;
                    var subs = meta.SubCount > 0 ? CollectionsMarshal.AsSpan(m_PassSubPasses).Slice(meta.SubStart, meta.SubCount) : ReadOnlySpan<SubPassDescriptor>.Empty;
                    RenderPasses.Begin(atts, meta.DepthIndex, subs, meta.Width, meta.Height, meta.Samples);
                    return;
                }
                case CmdKind.NextSubPass:
                {
                    var subs = m_ActiveSubPassCount > 0 && m_PassSubPasses != null
                        ? CollectionsMarshal.AsSpan(m_PassSubPasses).Slice(m_ActiveSubPassStart, m_ActiveSubPassCount)
                        : ReadOnlySpan<SubPassDescriptor>.Empty;
                    RenderPasses.Next(subs, ref m_SubPass);
                    return;
                }
                case CmdKind.EndRenderPass:
                    RenderPasses.End();
                    return;
                case CmdKind.DrawProcedural:
                    ProceduralMeshes.Draw(m_Matrices[cmd.Int0], (Material)cmd.Obj0, cmd.Int1, (MeshTopology)cmd.Byte0, cmd.Int2, cmd.Int3, (Dictionary<int, object>)cmd.Obj1);
                    return;
                case CmdKind.DrawProceduralIndirect:
                    ProceduralMeshes.DrawIndirect(m_Matrices[cmd.Int0], (Material)cmd.Obj0, cmd.Int1, (MeshTopology)cmd.Byte0, m_Ulongs[cmd.Int3], cmd.Int2, (Dictionary<int, object>)cmd.Obj1);
                    return;
                case CmdKind.DrawMeshIndirect:
                    IndirectArgs.Mesh((Mesh)cmd.Obj0, cmd.Int0, (Material)cmd.Obj1, cmd.Int1, m_DrawSetups[cmd.Int2], (Dictionary<int, object>)cmd.Obj2);
                    return;
                case CmdKind.DrawIndexedProcedural:
                    IndexedDraws.Draw(m_Matrices[cmd.Int0], (Material)cmd.Obj0, cmd.Int1, (MeshTopology)cmd.Byte0, m_DrawSetups[cmd.Int2], (Dictionary<int, object>)cmd.Obj1);
                    return;
                case CmdKind.DrawMeshInstanced:
                {
                    var mesh = (Mesh)cmd.Obj0;
                    var material = (Material)cmd.Obj1;
                    var values = (Dictionary<int, object>)cmd.Obj2;
                    int submeshIndex = cmd.Int0;
                    int shaderPass = cmd.Int1;
                    int start = cmd.Int2;
                    int count = cmd.Int3;
                    if (shaderPass >= material.passCount)
                    {
                        Debug.LogError($"RenderingCommandBuffer: shader {material.shader?.name}: invalid pass index {shaderPass} in DrawMeshInstanced");
                        return;
                    }
                    ulong meshHandle = mesh.Sync(), materialHandle = material.Sync();
                    int pass = shaderPass < 0 ? GfxStream.AllPasses : shaderPass;
                    uint call = Unbound.Runtime.Profiling.RenderStats.NewInstancingCall();
                    Unbound.Runtime.Profiling.RenderStats.MeasureMesh(mesh, submeshIndex, 1, out long tris, out long verts);
                    var matrices = CollectionsMarshal.AsSpan(m_Matrices).Slice(start, count);
                    for (int i = 0; i < count; i++)
                    {
                        GfxStream.MeshInstance((uint)i, (uint)count, call);
                        if (shaderPass < 0) Unbound.Runtime.Profiling.RenderStats.NextDrawAllPasses(material);
                        Unbound.Runtime.Profiling.RenderStats.NextDrawGeometry(tris, verts);
                        GfxStream.Draw(meshHandle, submeshIndex, materialHandle, pass, matrices[i], Color.white, properties: values);
                    }
                    return;
                }
                case CmdKind.CreateGraphicsFence:
                    GraphicsFences.Ran(m_Fences[cmd.Int0]);
                    return;
                case CmdKind.WaitOnAsyncGraphicsFence:
                    GraphicsFences.WaitExecuted(m_Fences[cmd.Int0]);
                    return;
            }
        }
    }
}
