using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine.Rendering;
using UnityEngine.Experimental.Rendering;

namespace Unbound.Runtime
{
    /// <summary>
    /// The immediate rendering state of the built-in pipeline: GL's matrices and the pass
    /// <c>Material.SetPass</c> activated, the meshes GL and blits draw, and the meshes
    /// <c>Graphics.DrawMesh</c> queued for this frame's cameras.
    /// </summary>
    internal static class Immediate
    {
        internal static UnityEngine.Matrix4x4 Projection = UnityEngine.Matrix4x4.identity;
        internal static UnityEngine.Matrix4x4 ModelView = UnityEngine.Matrix4x4.identity;
        internal static readonly Stack<(UnityEngine.Matrix4x4, UnityEngine.Matrix4x4)> MatrixStack = new Stack<(UnityEngine.Matrix4x4, UnityEngine.Matrix4x4)>();
        /// <summary>The material and pass of the last <c>Material.SetPass</c>.</summary>
        internal static UnityEngine.Material PassMaterial;
        internal static int PassIndex;

        /// <summary>Blit's projection: the unit square, as GL.LoadOrtho.</summary>
        internal static readonly UnityEngine.Matrix4x4 Ortho = UnityEngine.Matrix4x4.Ortho(0f, 1f, 0f, 1f, -1f, 100f);

        /// <summary>The Game view's GUI drawing as GL's matrices: the screen's pixels from its top
        /// left (near -1, far 100) and identity modelview (Unity 6000.0.71f1 windowed Editor,
        /// OpenGL Core and Vulkan: tests/projects/framestate matrices.ongui).
        /// A screen without pixels (none made yet) leaves identity rather than a matrix of
        /// infinities.</summary>
        internal static void LoadScreenPixels()
        {
            int width = UnityEngine.Screen.width, height = UnityEngine.Screen.height;
            if (width > 0 && height > 0) UnityEngine.GL.LoadPixelMatrix(0f, width, height, 0f);
            else (Projection, ModelView) = (UnityEngine.Matrix4x4.identity, UnityEngine.Matrix4x4.identity);
        }

        static UnityEngine.Mesh s_BlitQuad;
        static UnityEngine.Material s_BlitCopy;

        /// <summary>A unit quad (0..1) with uvs 0..1, as Unity's blits draw.</summary>
        internal static UnityEngine.Mesh BlitQuad
        {
            get
            {
                if (s_BlitQuad) return s_BlitQuad;
                using (ObjectRegistry.AsAssets())
                    s_BlitQuad = new UnityEngine.Mesh { name = "Blit quad", hideFlags = UnityEngine.HideFlags.HideAndDontSave };
                s_BlitQuad.vertices = new[] { new UnityEngine.Vector3(0, 0, 0.1f), new UnityEngine.Vector3(0, 1, 0.1f), new UnityEngine.Vector3(1, 1, 0.1f), new UnityEngine.Vector3(1, 0, 0.1f) };
                s_BlitQuad.uv = new[] { new UnityEngine.Vector2(0, 0), new UnityEngine.Vector2(0, 1), new UnityEngine.Vector2(1, 1), new UnityEngine.Vector2(1, 0) };
                s_BlitQuad.triangles = new[] { 0, 1, 2, 0, 2, 3 };
                s_BlitQuad.UpdateBounds();
                return s_BlitQuad;
            }
        }

        /// <summary>Unity's default blit material (Hidden/BlitCopy).</summary>
        internal static UnityEngine.Material BlitCopy
        {
            get
            {
                if (s_BlitCopy) return s_BlitCopy;
                using (ObjectRegistry.AsAssets())
                    s_BlitCopy = new UnityEngine.Material(UnityEngine.Shader.Find("Hidden/BlitCopy")) { hideFlags = UnityEngine.HideFlags.HideAndDontSave };
                return s_BlitCopy;
            }
        }

        /// <summary>The default blit of a slice of a texture array (measured, tests/projects/droppedparams
        /// slice.*.array.*: the source slice is read into the destination slice). The renderer binds
        /// a blit's source as a 2D texture, so the slice is copied texel for texel, which gives the
        /// Editor's result between targets of the same size and format without scale or offset;
        /// another such blit is refused (warns) rather than drawn wrong. So is a copy the renderer
        /// cannot make: a slice past the source's slices or the destination's layers, or a
        /// multisampled side. True when it was handled (the source is an array).</summary>
        internal static bool BlitArraySlice(UnityEngine.Texture source, UnityEngine.Texture destination, int sourceSlice, int destinationSlice,
            UnityEngine.Vector2 scale, UnityEngine.Vector2 offset)
        {
            if (ArraySlices(source) == 0) return false;
            if (!ValidateArrayBlit(source, destination != null,
                destination != null ? destination.width : 0,
                destination != null ? destination.height : 0,
                destination != null ? destination.graphicsFormat : GraphicsFormat.None,
                destination != null ? GpuLayers(destination) : 0,
                destination is UnityEngine.RenderTexture { antiAliasing: > 1 },
                sourceSlice, destinationSlice, scale, offset))
                return true;
            ulong from = source is UnityEngine.RenderTexture rs ? rs.EnsureCreated() : TextureHandles.Of(source);
            ulong to = destination is UnityEngine.RenderTexture rd ? rd.EnsureCreated() : TextureHandles.Of(destination);
            GfxStream.CopyTexture(from, sourceSlice, 0, new UnityEngine.RectInt(0, 0, -1, -1), to, destinationSlice, 0, 0, 0);
            return true;
        }

        internal static bool BlitArraySliceToHandle(UnityEngine.Texture source, ulong to, int destWidth, int destHeight,
            GraphicsFormat destFormat, int destLayers, bool destMsaa, int sourceSlice, int destinationSlice,
            UnityEngine.Vector2 scale, UnityEngine.Vector2 offset)
        {
            if (ArraySlices(source) == 0) return false;
            if (!ValidateArrayBlit(source, to != 0, destWidth, destHeight, destFormat, destLayers, destMsaa,
                sourceSlice, destinationSlice, scale, offset))
                return true;
            ulong from = source is UnityEngine.RenderTexture rs ? rs.EnsureCreated() : TextureHandles.Of(source);
            GfxStream.CopyTexture(from, sourceSlice, 0, new UnityEngine.RectInt(0, 0, -1, -1), to, destinationSlice, 0, 0, 0);
            return true;
        }

        static bool ValidateArrayBlit(UnityEngine.Texture source, bool hasDest, int destWidth, int destHeight,
            GraphicsFormat destFormat, int destLayers, bool destMsaa, int sourceSlice, int destinationSlice,
            UnityEngine.Vector2 scale, UnityEngine.Vector2 offset)
        {
            int slices = ArraySlices(source);
            if (!hasDest || destWidth != source.width || destHeight != source.height
                || destFormat != source.graphicsFormat || scale != UnityEngine.Vector2.one || offset != UnityEngine.Vector2.zero)
            {
                Stubs.Ignored("Blit from a texture array",
                    "is done only into a target of the array's size and format, without scale or offset: this blit is skipped");
                return false;
            }
            if (sourceSlice < 0 || sourceSlice >= slices)
            {
                Stubs.Ignored("Blit from a texture array slice past its slices",
                    "is not supported: this blit is skipped");
                return false;
            }
            if (destinationSlice < 0 || destinationSlice >= destLayers)
            {
                Stubs.Ignored("Blit from a texture array into a slice past the target's layers",
                    "is outside the destination: this blit is skipped");
                return false;
            }
            if (source is UnityEngine.RenderTexture { antiAliasing: > 1 } || destMsaa)
            {
                Stubs.Ignored("Blit from a texture array with multisampling",
                    "is not supported: this blit is skipped");
                return false;
            }
            return true;
        }

        /// <summary>The layers the renderer holds for a texture: an array's slices, a cube's six
        /// faces (six per cube of a cubemap array), or a volume's depth.</summary>
        internal static int GpuLayers(UnityEngine.Texture texture) => texture switch
        {
            UnityEngine.RenderTexture rt => rt.GpuLayers,
            UnityEngine.Texture2DArray array => array.depth,
            UnityEngine.CubemapArray cubes => 6 * cubes.cubemapCount,
            UnityEngine.Cubemap => 6,
            UnityEngine.Texture3D volume => volume.depth,
            _ => 1,
        };

        /// <summary>A texture array's slice count (0: not an array).</summary>
        internal static int ArraySlices(UnityEngine.Texture texture) => texture switch
        {
            UnityEngine.RenderTexture rt when rt.dimension == UnityEngine.Rendering.TextureDimension.Tex2DArray => Math.Max(1, rt.volumeDepth),
            UnityEngine.Texture2DArray array => array.depth,
            _ => 0,
        };

        static UnityEngine.Texture2D s_HalfGray;

        /// <summary>0.5 in every channel, alpha too: what a CommandBuffer blit of an array without
        /// slices reads (measured, slice.cmd.copy.array).</summary>
        internal static UnityEngine.Texture2D HalfGray
        {
            get
            {
                if (s_HalfGray) return s_HalfGray;
                using (ObjectRegistry.AsAssets())
                    s_HalfGray = new UnityEngine.Texture2D(1, 1, UnityEngine.TextureFormat.RGBA32, false, true) { hideFlags = UnityEngine.HideFlags.HideAndDontSave };
                s_HalfGray.SetPixel(0, 0, new UnityEngine.Color32(128, 128, 128, 128));
                s_HalfGray.Apply(false, false);
                return s_HalfGray;
            }
        }

        static readonly int s_MainTex = UnityEngine.Shader.PropertyToID("_MainTex");
        static readonly Dictionary<int, object> s_BlitProperties = new Dictionary<int, object>();

        /// <summary>Graphics.Blit: the source as <c>_MainTex</c>, a unit quad over the destination (the
        /// screen when null) with the material's passes (all when <paramref name="pass"/> is -1); the
        /// destination becomes the active render texture.
        /// <para>The slices: the array slice the default copy reads (<see cref="BlitArraySlice"/>),
        /// and the destination's slice drawn into (measured, tests/projects/droppedparams slice.*).</para></summary>
        internal static void Blit(UnityEngine.Texture source, UnityEngine.RenderTexture destination, UnityEngine.Material material, int pass,
            UnityEngine.Vector2 scale, UnityEngine.Vector2 offset, int sourceSlice = 0, int destinationSlice = 0)
        {
            // The screen, while a screen camera draws into its stand-in, is the stand-in: what is
            // drawn there is presented with the camera's image.
            destination ??= UnityEngine.RenderTexture.ScreenStandIn;
            if (material == null && BlitArraySlice(source, destination, sourceSlice, destinationSlice, scale, offset))
            {
                UnityEngine.RenderTexture.SetActiveQuietly(destination);
                return;
            }
            s_BlitProperties.Clear();
            material ??= BlitCopy;
            material.ObserveProfilerPass(pass, allPasses: pass == -1);
            if (source != null) material.SetBlitSource(s_MainTex, source);
            if (scale != UnityEngine.Vector2.one || offset != UnityEngine.Vector2.zero)
                s_BlitProperties[UnityEngine.Shader.PropertyToID("_MainTex_ST")] = new UnityEngine.Vector4(scale.x, scale.y, offset.x, offset.y);
            BlitWith(TargetHandle(destination), material, pass, s_BlitProperties, destinationSlice, profileDraw: false, layers: GfxStream.LayersOf(destination));
            UnityEngine.RenderTexture.SetActiveQuietly(destination);
        }

        /// <summary>A copy of <paramref name="source"/> stretched over <paramref name="viewport"/>
        /// (pixels) of the destination (the screen when null) instead of all of it; the
        /// destination becomes the active render texture.</summary>
        internal static void BlitInto(UnityEngine.Texture source, UnityEngine.RenderTexture destination, UnityEngine.Rect viewport)
        {
            destination ??= UnityEngine.RenderTexture.ScreenStandIn;
            var material = BlitCopy;
            material.SetTexture(s_MainTex, source);
            BlitWith(TargetHandle(destination), material, -1, null, 0, viewport, layers: GfxStream.LayersOf(destination));
            UnityEngine.RenderTexture.SetActiveQuietly(destination);
        }

        static ulong TargetHandle(UnityEngine.RenderTexture destination) =>
            destination != null
                ? destination.EnsureCreated()
                : (GuiRender.Painting && GuiRender.PassTarget == null ? GuiRender.PassGfxTarget : 0);

        /// <summary>Flushes pending buffered GUI draws before an immediate operation that targets
        /// the active GUI pass so <c>GUI.*</c>, <c>GL</c>, <c>Graphics.DrawTexture</c>,
        /// <c>Graphics.DrawMeshNow</c>, <c>Graphics.DrawProceduralNow</c>, <c>Graphics.Blit</c>,
        /// <c>Graphics.ExecuteCommandBuffer</c>, <c>GL.Clear</c> and <c>GL.IssuePluginEvent</c>
        /// interleave in strict call order (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/onguiimmediate).</summary>
        internal static void FlushGuiIfTargeting(ulong target)
        {
            if (GuiRender.Painting && GuiRender.HasBatches && target == GuiRender.PassGfxTarget)
                GuiRender.FlushPending();
        }

        /// <summary>A unit quad over a target (its slice <paramref name="slice"/>; only
        /// <paramref name="viewport"/>, in pixels, when given) with a material. When
        /// <paramref name="setTarget"/> is true the destination is bound (staying active); when
        /// false (material-only <c>Graphics.Blit</c>) the currently bound subresource and viewport
        /// are preserved if <paramref name="target"/> is already bound. The current view and
        /// projection are restored after.</summary>
        internal static void BlitWith(ulong target, UnityEngine.Material material, int pass, Dictionary<int, object> properties, int slice = 0,
            UnityEngine.Rect? viewport = null, bool profileDraw = true, int layers = 1, bool setTarget = true)
        {
            FlushGuiIfTargeting(target);
            GfxStream.SyncDefaultRenderingLayer();
            ulong mesh = BlitQuad.Sync();
            ulong handle = material.Sync(profileDraw);
            var saved = GfxStream.Current;
            if (setTarget || saved.Color != target)
                GfxStream.SetTarget(target, 0, 0, slice, layers);
            if (viewport is { } pixels) GfxStream.Viewport(pixels);
            GfxStream.Camera(UnityEngine.Matrix4x4.identity, Ortho);
            if (pass < 0) Unbound.Runtime.Profiling.RenderStats.NextDrawAllPasses(material);
            Unbound.Runtime.Profiling.RenderStats.NextDrawQuad();
            GfxStream.Draw(mesh, 0, handle, pass < 0 ? (Compat.RenderingMeasured ? GfxStream.BlitPasses : GfxStream.AllPasses) : pass, UnityEngine.Matrix4x4.identity, UnityEngine.Color.white,
                properties: properties != null && properties.Count > 0 ? properties : null);
            GfxStream.RestoreCamera(saved);
        }

        /// <summary>Material-only <c>Graphics.Blit</c> into the already-active target (RenderTexture,
        /// standalone GraphicsTexture, or screen) without rebinding slice/mip/viewport when the
        /// active target is already bound on <see cref="GfxStream"/>.</summary>
        internal static void BlitActive(UnityEngine.Texture source, UnityEngine.Material material, int pass)
        {
            var activeRt = UnityEngine.RenderTexture.ActiveTarget;
            ulong target;
            int layers;
            if (activeRt != null)
            {
                target = activeRt.EnsureCreated();
                layers = GfxStream.LayersOf(activeRt);
            }
            else if (GraphicsTexture.ActiveStandalone is { } gt)
            {
                if (!gt.IsValidRenderTarget)
                    throw new ArgumentException("Graphics.Blit called with bad GraphicsTexture, not initialized as a render target.");
                target = gt.Handle;
                layers = gt.GpuLayers;
            }
            else
            {
                var standIn = UnityEngine.RenderTexture.ScreenStandIn;
                target = TargetHandle(standIn);
                layers = GfxStream.LayersOf(standIn);
            }
            s_BlitProperties.Clear();
            material ??= BlitCopy;
            material.ObserveProfilerPass(pass, allPasses: pass == -1);
            if (source != null) material.SetBlitSource(s_MainTex, source);
            BlitWith(target, material, pass, s_BlitProperties, 0, profileDraw: false, layers: layers, setTarget: false);
        }

        /// <summary>A mesh with the active pass (<c>Material.SetPass</c>) under GL's matrices.</summary>
        internal static void DrawNow(UnityEngine.Mesh mesh, int submesh, in UnityEngine.Matrix4x4 model, DrawSetup? setup = null)
        {
            if (PassMaterial == null)
            {
                UnityEngine.Debug.LogError("Graphics.DrawMeshNow and GL drawing need a pass set with Material.SetPass first.");
                return;
            }
            ulong drawTarget = ActiveTargetHandle();
            FlushGuiIfTargeting(drawTarget);
            GfxStream.SyncDefaultRenderingLayer();
            ulong meshHandle = mesh.Sync();
            ulong material = PassMaterial.Sync();
            if (GfxStream.Current.Color != drawTarget) GfxStream.SetTarget(drawTarget);
            var saved = GfxStream.Current;
            GfxStream.Camera(ModelView, Projection, saved.Flags);
            if (setup is { } drawSetup) GfxStream.DrawSetup(drawSetup);
            Unbound.Runtime.Profiling.RenderStats.NextDrawMesh(mesh, submesh, setup);
            GfxStream.Draw(meshHandle, submesh, material, PassIndex, model, UnityEngine.Color.white, rawWinding: Compat.ImmediateMeshKeepsWinding);
            GfxStream.RestoreCamera(saved);
        }

        /// <summary>Graphics.Blit into a GraphicsTexture (matches Unity 6000.0.71f1,
        /// tests/projects/graphicstexture).</summary>
        internal static void BlitGraphicsTexture(UnityEngine.Texture source, GraphicsTexture destination, UnityEngine.Material material, int pass,
            UnityEngine.Vector2 scale, UnityEngine.Vector2 offset, int sourceSlice = 0, int destinationSlice = 0)
        {
            if (destination == null)
            {
                Blit(source, null, material, pass, scale, offset, sourceSlice, destinationSlice);
                return;
            }
            if (!destination.IsValidRenderTarget)
                throw new ArgumentException("Graphics.Blit called with bad GraphicsTexture, not initialized as a render target.");
            if (destination.Owner is UnityEngine.RenderTexture ownerRt)
            {
                Blit(source, ownerRt, material, pass, scale, offset, sourceSlice, destinationSlice);
                return;
            }
            if (material == null && BlitArraySliceToHandle(source, destination.Handle, destination.Width, destination.Height,
                destination.Format, destination.GpuLayers, destination.NumSamples > 1, sourceSlice, destinationSlice, scale, offset))
            {
                UnityEngine.RenderTexture.SetActiveQuietly(null);
                GraphicsTexture.SetActiveStandaloneQuietly(destination);
                GfxStream.SetTarget(destination.Handle, 0, 0, destinationSlice, destination.GpuLayers);
                return;
            }
            s_BlitProperties.Clear();
            material ??= BlitCopy;
            material.ObserveProfilerPass(pass, allPasses: pass == -1);
            if (source != null) material.SetBlitSource(s_MainTex, source);
            if (scale != UnityEngine.Vector2.one || offset != UnityEngine.Vector2.zero)
                s_BlitProperties[UnityEngine.Shader.PropertyToID("_MainTex_ST")] = new UnityEngine.Vector4(scale.x, scale.y, offset.x, offset.y);
            BlitWith(destination.Handle, material, pass, s_BlitProperties, destinationSlice, profileDraw: false, layers: destination.GpuLayers);
            UnityEngine.RenderTexture.SetActiveQuietly(null);
            GraphicsTexture.SetActiveStandaloneQuietly(destination);
        }

        // A mesh per BlitMultiTap in a frame (matching s_GlMeshes): Mesh.Sync() uploads directly
        // to the render worker while GfxStream buffers draws, so reusing one mesh across calls
        // before GfxStream.Flush() would clobber earlier draws' UVs.
        struct MultiTapQuadEntry
        {
            public UnityEngine.Mesh Mesh;
            public UnityEngine.Vector4[][] Uvs;
            public int UsedChannels;
        }
        static readonly List<MultiTapQuadEntry> s_MultiTapQuads = new List<MultiTapQuadEntry>();
        static int s_MultiTapFrame = -1;
        static int s_MultiTapUsed;
        internal static UnityEngine.Mesh LastMultiTapQuadForTests =>
            s_MultiTapUsed > 0 && s_MultiTapUsed <= s_MultiTapQuads.Count ? s_MultiTapQuads[s_MultiTapUsed - 1].Mesh : null;
        static readonly UnityEngine.Vector4[] s_ZeroUvs = new UnityEngine.Vector4[4];

        static UnityEngine.Vector4[][] CreateMultiTapUvBuffers()
        {
            var buffers = new UnityEngine.Vector4[8][];
            for (int i = 0; i < 8; i++) buffers[i] = new UnityEngine.Vector4[4];
            return buffers;
        }

        static UnityEngine.Mesh CreateMultiTapQuadMesh()
        {
            UnityEngine.Mesh mesh;
            using (ObjectRegistry.AsAssets())
                mesh = new UnityEngine.Mesh { name = "BlitMultiTap quad", hideFlags = UnityEngine.HideFlags.HideAndDontSave };
            mesh.vertices = new[] { new UnityEngine.Vector3(0, 0, 0.1f), new UnityEngine.Vector3(0, 1, 0.1f), new UnityEngine.Vector3(1, 1, 0.1f), new UnityEngine.Vector3(1, 0, 0.1f) };
            mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
            for (int k = 0; k < 8; k++) mesh.SetUVsNoCopy(k, s_ZeroUvs, 2);
            mesh.UpdateBounds();
            return mesh;
        }

        static UnityEngine.Mesh PrepareMultiTapQuad(UnityEngine.Texture source, UnityEngine.Vector2[] offsets)
        {
            int frame = UnityEngine.Time.frameCount;
            if (s_MultiTapFrame != frame)
            {
                s_MultiTapFrame = frame;
                s_MultiTapUsed = 0;
            }
            int idx = s_MultiTapUsed++;
            if (idx == s_MultiTapQuads.Count)
                s_MultiTapQuads.Add(new MultiTapQuadEntry { Mesh = CreateMultiTapQuadMesh(), Uvs = CreateMultiTapUvBuffers(), UsedChannels = 0 });
            var entry = s_MultiTapQuads[idx];
            if (!entry.Mesh)
            {
                entry.Mesh = CreateMultiTapQuadMesh();
                entry.UsedChannels = 0;
            }
            float invW = source != null && source.width > 0 ? 1f / source.width : 1f;
            float invH = source != null && source.height > 0 ? 1f / source.height : 1f;
            int count = Math.Min(offsets.Length, 8);
            for (int k = 0; k < count; k++)
            {
                float ox = offsets[k].x * invW;
                float oy = offsets[k].y * invH;
                var ch = entry.Uvs[k];
                ch[0] = new UnityEngine.Vector4(ox, oy, 0f, 0f);
                ch[1] = new UnityEngine.Vector4(ox, 1f + oy, 0f, 0f);
                ch[2] = new UnityEngine.Vector4(1f + ox, 1f + oy, 0f, 0f);
                ch[3] = new UnityEngine.Vector4(1f + ox, oy, 0f, 0f);
                entry.Mesh.SetUVsNoCopy(k, ch, 2);
            }
            for (int k = count; k < entry.UsedChannels; k++)
                entry.Mesh.SetUVsNoCopy(k, s_ZeroUvs, 2);
            entry.UsedChannels = count;
            s_MultiTapQuads[idx] = entry;
            return entry.Mesh;
        }

        /// <summary>Graphics.BlitMultiTap: unit quad with TEXCOORD[k] = uv + offsets[k] / sourceSize
        /// across all passes of <paramref name="material"/> (measured on Unity 6000.0.71f1,
        /// tests/projects/graphicstexture).</summary>
        internal static void BlitMultiTapToHandle(UnityEngine.Texture source, ulong target, UnityEngine.Material material, int destDepthSlice, UnityEngine.Vector2[] offsets, int layers = 1)
        {
            if (material == null) throw new ArgumentNullException(nameof(material));
            material.ObserveProfilerPass(-1, allPasses: true);
            if (source != null) material.SetBlitSource(s_MainTex, source);
            FlushGuiIfTargeting(target);
            ulong mesh = PrepareMultiTapQuad(source, offsets).Sync();
            ulong handle = material.Sync(profileDraw: false);
            var saved = GfxStream.Current;
            GfxStream.SetTarget(target, 0, 0, destDepthSlice, layers);
            GfxStream.Camera(UnityEngine.Matrix4x4.identity, Ortho);
            Unbound.Runtime.Profiling.RenderStats.NextDrawAllPasses(material);
            Unbound.Runtime.Profiling.RenderStats.NextDrawQuad();
            GfxStream.Draw(mesh, 0, handle, Compat.RenderingMeasured ? GfxStream.BlitPasses : GfxStream.AllPasses, UnityEngine.Matrix4x4.identity, UnityEngine.Color.white);
            GfxStream.RestoreCamera(saved);
        }

        internal static ulong ActiveTargetHandle()
        {
            // An explicit non-null RenderTexture.active or standalone GraphicsTexture.active always
            // targets that texture; null resolves to the active GUI pass target.
            var active = UnityEngine.RenderTexture.ActiveTarget;
            if (active != null) return active.EnsureCreated();
            if (GraphicsTexture.ActiveStandalone is { } gt) return gt.Handle;
            return GuiRender.Painting && GuiRender.PassTarget == null ? GuiRender.PassGfxTarget : 0;
        }

        /// <summary>Immediate drawing goes into the active render texture (the screen when none).</summary>
        internal static void EnsureActiveTarget()
        {
            var active = UnityEngine.RenderTexture.ActiveTarget;
            ulong handle;
            int layers = 1;
            if (active != null) { handle = active.EnsureCreated(); layers = GfxStream.LayersOf(active); }
            else if (GraphicsTexture.ActiveStandalone is { } gt) { handle = gt.Handle; layers = gt.GpuLayers; }
            else handle = GuiRender.Painting && GuiRender.PassTarget == null ? GuiRender.PassGfxTarget : 0;
            if (GfxStream.Current.Color != handle) GfxStream.SetTarget(handle, 0, 0, 0, layers);
        }

        // ------------------------------------------------------------ GL.Begin / End

        internal static int Mode = -1;
        static readonly List<UnityEngine.Vector3> s_Vertices = new List<UnityEngine.Vector3>();
        static readonly List<UnityEngine.Color> s_Colors = new List<UnityEngine.Color>();
        static readonly List<UnityEngine.Vector4>[] s_Uvs = { new List<UnityEngine.Vector4>(), new List<UnityEngine.Vector4>(), new List<UnityEngine.Vector4>(), new List<UnityEngine.Vector4>() };
        internal static UnityEngine.Color Color = UnityEngine.Color.white;
        internal static readonly UnityEngine.Vector4[] TexCoords = new UnityEngine.Vector4[4];
        static readonly List<UnityEngine.Mesh> s_GlMeshes = new List<UnityEngine.Mesh>();
        static int s_GlMeshesUsed, s_GlFrame = -1;

        internal static void Vertex(UnityEngine.Vector3 v)
        {
            if (Mode < 0) return;
            s_Vertices.Add(v);
            s_Colors.Add(Color);
            for (int i = 0; i < 4; i++) s_Uvs[i].Add(TexCoords[i]);
        }

        internal static void Begin(int mode)
        {
            Mode = mode;
            s_Vertices.Clear();
            s_Colors.Clear();
            foreach (var uv in s_Uvs) uv.Clear();
        }

        internal static void End()
        {
            int mode = Mode;
            Mode = -1;
            int n = s_Vertices.Count;
            if (n == 0) return;
            if (EditorGuiStream.IsRecording && UnityEngine.Camera.current == null && UnityEngine.RenderTexture.active == null
                && (mode == UnityEngine.GL.LINES || mode == UnityEngine.GL.LINE_STRIP) && n >= 2)
            {
                var xy = new float[n * 2];
                for (int i = 0; i < n; i++)
                {
                    var p = ModelView.MultiplyPoint3x4(s_Vertices[i]);
                    xy[i * 2] = p.x;
                    xy[i * 2 + 1] = p.y;
                }
                var col = s_Colors.Count > 0 ? s_Colors[0] : Color;
                EditorGuiStream.RecordLines(xy, col, 1.5f, mode == UnityEngine.GL.LINE_STRIP);
                return;
            }
            var indices = new List<int>();
            var topology = UnityEngine.MeshTopology.Triangles;
            switch (mode)
            {
                case UnityEngine.GL.TRIANGLES:
                    for (int i = 0; i + 2 < n; i += 3) { indices.Add(i); indices.Add(i + 1); indices.Add(i + 2); }
                    break;
                case UnityEngine.GL.TRIANGLE_STRIP:
                    for (int i = 0; i + 2 < n; i++)
                    {
                        if ((i & 1) == 0) { indices.Add(i); indices.Add(i + 1); indices.Add(i + 2); }
                        else { indices.Add(i + 1); indices.Add(i); indices.Add(i + 2); }
                    }
                    break;
                case UnityEngine.GL.QUADS:
                    for (int i = 0; i + 3 < n; i += 4) { indices.Add(i); indices.Add(i + 1); indices.Add(i + 2); indices.Add(i); indices.Add(i + 2); indices.Add(i + 3); }
                    break;
                case UnityEngine.GL.LINES:
                    topology = UnityEngine.MeshTopology.Lines;
                    for (int i = 0; i + 1 < n; i += 2) { indices.Add(i); indices.Add(i + 1); }
                    break;
                case UnityEngine.GL.LINE_STRIP:
                    topology = UnityEngine.MeshTopology.LineStrip;
                    for (int i = 0; i < n; i++) indices.Add(i);
                    break;
                default:
                    return;
            }
            if (indices.Count == 0) return;
            // A mesh per GL.End in a frame: an earlier one may not have executed yet.
            if (s_GlFrame != UnityEngine.Time.frameCount) { s_GlFrame = UnityEngine.Time.frameCount; s_GlMeshesUsed = 0; }
            if (s_GlMeshesUsed == s_GlMeshes.Count)
            {
                using (ObjectRegistry.AsAssets())
                    s_GlMeshes.Add(new UnityEngine.Mesh { name = "GL", hideFlags = UnityEngine.HideFlags.HideAndDontSave });
            }
            var mesh = s_GlMeshes[s_GlMeshesUsed++];
            mesh.Clear();
            mesh.SetVertices(s_Vertices);
            mesh.SetColors(s_Colors);
            for (int i = 0; i < 4; i++) mesh.SetUVs(i, s_Uvs[i]);
            mesh.SetIndices(indices.ToArray(), topology, 0);
            mesh.UpdateBounds();
            DrawNow(mesh, 0, UnityEngine.Matrix4x4.identity);
        }

        // ------------------------------------------------------------ Graphics.DrawMesh

        internal struct QueuedMesh
        {
            internal UnityEngine.Mesh Mesh;
            internal UnityEngine.Matrix4x4 Matrix;
            internal UnityEngine.Material Material;
            internal int Layer;
            internal UnityEngine.Camera Camera;
            internal int Submesh;
            internal Dictionary<int, object> Properties;
            /// <summary>Instances or GPU-read counts (DrawMeshInstancedIndirect, ...); null for one.</summary>
            internal DrawSetup? Setup;
            /// <summary>How the draw is lit and shadowed.</summary>
            internal ImmediateLighting Lighting;
            /// <summary>A RenderParams draw's worldBounds, a legacy draw's bounds argument, or an instanced call's group bounds; null when unset.</summary>
            internal UnityEngine.Bounds? WorldBounds;
            /// <summary>True when <see cref="WorldBounds"/> must be frustum-tested even with zero extents (matches Unity 6000.0.71f1 RenderMeshPrimitives/indirect draws).</summary>
            internal bool StrictWorldBounds;
            /// <summary>What a scriptable pipeline's renderer lists filter it by: a RenderParams
            /// draw's renderingLayerMask, else the default rendering layer.</summary>
            internal uint RenderingLayerMask;
            /// <summary>A RenderParams draw's rendererPriority (0 for legacy DrawMesh calls).</summary>
            internal int RendererPriority;
            /// <summary>A RenderParams draw's motionVectorMode (Camera for legacy DrawMesh calls).</summary>
            internal UnityEngine.MotionVectorGenerationMode MotionVectorMode;
            /// <summary>A Graphics.RenderMesh draw's explicit prevObjectToWorld matrix, if supplied.</summary>
            internal UnityEngine.Matrix4x4? PrevObjectToWorld;
        }

        /// <summary>Meshes queued with Graphics.DrawMesh, drawn by this frame's cameras.</summary>
        internal static readonly List<QueuedMesh> Queued = new List<QueuedMesh>();

        internal static void Queue(UnityEngine.Mesh mesh, UnityEngine.Matrix4x4 matrix, UnityEngine.Material material, int layer,
            UnityEngine.Camera camera, int submesh, UnityEngine.MaterialPropertyBlock properties) =>
            Queue(mesh, matrix, material, layer, camera, submesh, properties, (DrawSetup?)null);

        internal static void Queue(UnityEngine.Mesh mesh, UnityEngine.Matrix4x4 matrix, UnityEngine.Material material, int layer,
            UnityEngine.Camera camera, int submesh, UnityEngine.MaterialPropertyBlock properties, DrawSetup? setup) =>
            Queue(mesh, matrix, material, layer, camera, submesh, properties, setup, ImmediateLighting.Default);

        internal static void Queue(UnityEngine.Mesh mesh, UnityEngine.Matrix4x4 matrix, UnityEngine.Material material, int layer,
            UnityEngine.Camera camera, int submesh, UnityEngine.MaterialPropertyBlock properties, ImmediateLighting lighting) =>
            Queue(mesh, matrix, material, layer, camera, submesh, properties, null, lighting);

        internal static void Queue(UnityEngine.Mesh mesh, UnityEngine.Matrix4x4 matrix, UnityEngine.Material material, int layer,
            UnityEngine.Camera camera, int submesh, UnityEngine.MaterialPropertyBlock properties, DrawSetup? setup, ImmediateLighting lighting) =>
            Queue(mesh, matrix, material, layer, camera, submesh, Values(properties), setup, lighting);

        /// <summary>A block's values as a queued draw keeps them (null when it has none).</summary>
        internal static Dictionary<int, object> Values(UnityEngine.MaterialPropertyBlock properties) =>
            properties != null && !properties.isEmpty ? new Dictionary<int, object>(properties.m_Values) : null;

        /// <summary>A draw with these values, which it shares with the other draws of its call
        /// (the frame's draws copy before they add to them).</summary>
        internal static void Queue(UnityEngine.Mesh mesh, UnityEngine.Matrix4x4 matrix, UnityEngine.Material material, int layer,
            UnityEngine.Camera camera, int submesh, Dictionary<int, object> properties, DrawSetup? setup, ImmediateLighting lighting)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));
            if (material == null) return;
            Queued.Add(new QueuedMesh
            {
                Mesh = mesh,
                Matrix = matrix,
                Material = material,
                Layer = layer,
                Camera = camera,
                Submesh = submesh,
                Properties = properties,
                Setup = setup,
                Lighting = lighting ?? ImmediateLighting.Default,
                RenderingLayerMask = UnityEngine.Rendering.GraphicsSettings.defaultRenderingLayerMask,
            });
        }

        /// <summary>Removes the draws queued for <paramref name="camera"/> alone: its render took
        /// them (a draw queued for every camera stays until the frame ends).</summary>
        internal static void TakeCameraDraws(UnityEngine.Camera camera)
        {
            if (camera == null) return;
            int kept = 0;
            for (int i = 0; i < Queued.Count; i++)
            {
                var q = Queued[i];
                if (q.Camera != null && q.Camera == camera) continue;
                Queued[kept++] = q;
            }
            Queued.RemoveRange(kept, Queued.Count - kept);
        }
    }

    /// <summary>How a Graphics.DrawMesh / RenderMesh draw is lit, as a mesh renderer with these
    /// settings would be (measured: tests/projects/builtinrp draw_mesh): the forward lights, its
    /// shadows cast and received, light and reflection probes at its bounds (or anchor).</summary>
    internal sealed class ImmediateLighting
    {
        internal ShadowCastingMode Cast = ShadowCastingMode.On;
        internal bool Receive = true;
        internal LightProbeUsage Probes = LightProbeUsage.BlendProbes;
        internal UnityEngine.Transform Anchor;
        /// <summary>Where blended probes are taken when not at the draw's own bounds: an instanced
        /// batch's bounds centre.</summary>
        internal UnityEngine.Vector3? ProbePosition;
        internal ReflectionProbeUsage Reflections = ReflectionProbeUsage.BlendProbes;
        /// <summary>The scene lightmap a BatchRendererGroup draw samples (its command's index), or
        /// -1: none.</summary>
        internal int LightmapIndex = -1;

        /// <summary>Graphics.DrawMesh's defaults: casts and receives shadows, light probes.</summary>
        internal static readonly ImmediateLighting Default = new ImmediateLighting();

        internal static ImmediateLighting Of(ShadowCastingMode cast, bool receive, LightProbeUsage probes = LightProbeUsage.BlendProbes,
            UnityEngine.Transform anchor = null, ReflectionProbeUsage reflections = ReflectionProbeUsage.BlendProbes)
        {
            if (cast == ShadowCastingMode.On && receive && probes == LightProbeUsage.BlendProbes && anchor == null && reflections == ReflectionProbeUsage.BlendProbes)
                return Default;
            return new ImmediateLighting { Cast = cast, Receive = receive, Probes = probes, Anchor = anchor, Reflections = reflections };
        }

        internal static ImmediateLighting Of(bool cast, bool receive, bool probes = true) =>
            Of(cast ? ShadowCastingMode.On : ShadowCastingMode.Off, receive, probes ? LightProbeUsage.BlendProbes : LightProbeUsage.Off);
    }
}

namespace UnityEngine
{
    public partial class Graphics
    {
        /// <summary>A copy; from a texture array, of each slice into the destination's slice of
        /// the same index (measured, tests/projects/droppedparams slice.graphics.copy.array: all
        /// three slices of an array into an array; into a 2D target that is the first).</summary>
        public static void Blit(Texture source, RenderTexture dest)
        {
            int slices = Immediate.ArraySlices(source);
            if (slices == 0)
            {
                Immediate.Blit(source, dest, null, -1, Vector2.one, Vector2.zero);
                return;
            }
            int count = Math.Min(slices, dest != null ? GfxStream.LayersOf(dest) : 1);
            for (int slice = 0; slice < count; slice++) Immediate.Blit(source, dest, null, -1, Vector2.one, Vector2.zero, slice, slice);
        }
        public static void Blit(Texture source, RenderTexture dest, int sourceDepthSlice, int destDepthSlice) =>
            Immediate.Blit(source, dest, null, -1, Vector2.one, Vector2.zero, sourceDepthSlice, destDepthSlice);
        public static void Blit(Texture source, RenderTexture dest, Vector2 scale, Vector2 offset) => Immediate.Blit(source, dest, null, -1, scale, offset);
        public static void Blit(Texture source, RenderTexture dest, Vector2 scale, Vector2 offset, int sourceDepthSlice, int destDepthSlice) =>
            Immediate.Blit(source, dest, null, -1, scale, offset, sourceDepthSlice, destDepthSlice);
        public static void Blit(Texture source, RenderTexture dest, Material mat, [Internal.DefaultValue("-1")] int pass) => Immediate.Blit(source, dest, mat, pass, Vector2.one, Vector2.zero);
        public static void Blit(Texture source, RenderTexture dest, Material mat, int pass, int destDepthSlice) =>
            Immediate.Blit(source, dest, mat, pass, Vector2.one, Vector2.zero, 0, destDepthSlice);
        public static void Blit(Texture source, RenderTexture dest, Material mat) => Blit(source, dest, mat, -1);
        public static void Blit(Texture source, Material mat, [Internal.DefaultValue("-1")] int pass) => Blit(source, mat, pass, 0);
        // Into the active render texture (or standalone GraphicsTexture, or screen when none),
        // keeping its currently bound subresource/viewport whatever destDepthSlice says (measured,
        // tests/projects/droppedparams slice.graphics.active.material.slice.1).
        public static void Blit(Texture source, Material mat, int pass, int destDepthSlice) =>
            Immediate.BlitActive(source, mat, pass);
        public static void Blit(Texture source, Material mat) => Blit(source, mat, -1, 0);

        public static void Blit(Texture source, GraphicsTexture dest)
        {
            int slices = Immediate.ArraySlices(source);
            if (slices == 0 || dest == null || !dest.IsValidRenderTarget)
            {
                Immediate.BlitGraphicsTexture(source, dest, null, -1, Vector2.one, Vector2.zero);
                return;
            }
            int count = Math.Min(slices, dest.GpuLayers);
            for (int slice = 0; slice < count; slice++)
                Immediate.BlitGraphicsTexture(source, dest, null, -1, Vector2.one, Vector2.zero, slice, slice);
        }
        public static void Blit(Texture source, GraphicsTexture dest, int sourceDepthSlice, int destDepthSlice) =>
            Immediate.BlitGraphicsTexture(source, dest, null, -1, Vector2.one, Vector2.zero, sourceDepthSlice, destDepthSlice);
        public static void Blit(Texture source, GraphicsTexture dest, Vector2 scale, Vector2 offset) =>
            Immediate.BlitGraphicsTexture(source, dest, null, -1, scale, offset);
        public static void Blit(Texture source, GraphicsTexture dest, Vector2 scale, Vector2 offset, int sourceDepthSlice, int destDepthSlice) =>
            Immediate.BlitGraphicsTexture(source, dest, null, -1, scale, offset, sourceDepthSlice, destDepthSlice);
        public static void Blit(Texture source, GraphicsTexture dest, Material mat, int pass) =>
            Immediate.BlitGraphicsTexture(source, dest, mat, pass, Vector2.one, Vector2.zero);
        public static void Blit(Texture source, GraphicsTexture dest, Material mat, int pass, int destDepthSlice) =>
            Immediate.BlitGraphicsTexture(source, dest, mat, pass, Vector2.one, Vector2.zero, 0, destDepthSlice);
        public static void Blit(Texture source, GraphicsTexture dest, Material mat) => Blit(source, dest, mat, -1);

        public static void BlitMultiTap(Texture source, RenderTexture dest, Material mat, params Vector2[] offsets) =>
            BlitMultiTap(source, dest, mat, 0, offsets);
        public static void BlitMultiTap(Texture source, RenderTexture dest, Material mat, int destDepthSlice, params Vector2[] offsets)
        {
            if (offsets == null) throw new NullReferenceException();
            if (offsets.Length == 0) throw new ArgumentException("empty offsets list passed.", nameof(offsets));
            dest ??= RenderTexture.ScreenStandIn;
            ulong handle = dest != null ? dest.EnsureCreated() : (GuiRender.Painting && GuiRender.PassTarget == null ? GuiRender.PassGfxTarget : 0);
            Immediate.BlitMultiTapToHandle(source, handle, mat, destDepthSlice, offsets, GfxStream.LayersOf(dest));
            RenderTexture.SetActiveQuietly(dest);
        }
        public static void BlitMultiTap(Texture source, GraphicsTexture dest, Material mat, params Vector2[] offsets) =>
            BlitMultiTap(source, dest, mat, 0, offsets);
        public static void BlitMultiTap(Texture source, GraphicsTexture dest, Material mat, int destDepthSlice, params Vector2[] offsets)
        {
            if (offsets == null) throw new NullReferenceException();
            if (offsets.Length == 0) throw new ArgumentException("empty offsets list passed.", nameof(offsets));
            if (dest == null)
            {
                BlitMultiTap(source, (RenderTexture)null, mat, destDepthSlice, offsets);
                return;
            }
            if (!dest.IsValidRenderTarget)
                throw new ArgumentException("Graphics.BlitMultiTap called with bad GraphicsTexture, not initialized as a render target.");
            if (dest.Owner is RenderTexture ownerRt)
            {
                BlitMultiTap(source, ownerRt, mat, destDepthSlice, offsets);
                return;
            }
            Immediate.BlitMultiTapToHandle(source, dest.Handle, mat, destDepthSlice, offsets, dest.GpuLayers);
            RenderTexture.SetActiveQuietly(null);
            GraphicsTexture.SetActiveStandaloneQuietly(dest);
        }

        /// <summary>Runs the buffer now; the active render texture is the one before it, whatever
        /// targets the buffer set, as in the Unity 6000.0.71f1 Editor (tests/projects/nativegfx
        /// order.active).</summary>
        public static void ExecuteCommandBuffer(CommandBuffer buffer)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            Immediate.FlushGuiIfTargeting(GuiRender.PassGfxTarget);
            GfxStream.SyncDefaultRenderingLayer();
            var active = RenderTexture.SaveActive();
            // Outside a camera's rendering the commands start from GL's matrices, as immediate
            // drawing does (GL.LoadOrtho's inside it; Camera.Render gives back the ones before
            // it), and their own matrices do not last past them (Unity 6000.0.71f1 Editors:
            // batchmode Metal, tests/projects/nativegfx metal.jsonl outside.*; windowed and
            // batchmode OpenGL Core and Vulkan, tests/projects/framestate outside.*, matrices.*).
            bool outside = !FrameBuilder.CameraRendering;
            var saved = GfxStream.Current;
            if (outside) GfxStream.Camera(Immediate.ModelView, Immediate.Projection, saved.Flags);
            var context = CommandBuffer.Context.Rent(
                measureImmediateMaterialDraws: outside && GraphicsSettings.currentRenderPipeline == null
                    && RenderPipelineManager.currentPipeline == null);
            try
            {
                buffer.Execute(context);
            }
            finally
            {
                bool boundTargets = context.BoundTargets;
                CommandBuffer.Context.Return(context);
                if (boundTargets && Compat.RenderingMeasured && GraphicsDeviceProfile.Current.RestoreCommandBufferTargets)
                    GfxStream.BindTargets(saved);
                if (outside) GfxStream.RestoreCamera(saved);
                RenderTexture.RestoreActive(active);
            }
        }

        public static void DrawMeshNow(Mesh mesh, Vector3 position, Quaternion rotation, int materialIndex) =>
            DrawMeshNow(mesh, Matrix4x4.TRS(position, rotation, Vector3.one), materialIndex);
        public static void DrawMeshNow(Mesh mesh, Matrix4x4 matrix, int materialIndex)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));
            Immediate.DrawNow(mesh, materialIndex < 0 ? 0 : materialIndex, matrix);
        }
        public static void DrawMeshNow(Mesh mesh, Vector3 position, Quaternion rotation) => DrawMeshNow(mesh, position, rotation, -1);
        public static void DrawMeshNow(Mesh mesh, Matrix4x4 matrix) => DrawMeshNow(mesh, matrix, -1);

        [global::System.@ObsoleteAttribute("Method DrawMesh has been deprecated. Use Graphics.DrawMeshNow instead (UnityUpgradable) -> DrawMeshNow(*)", true)] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)]
        public static void DrawMesh(Mesh mesh, Vector3 position, Quaternion rotation) => DrawMeshNow(mesh, position, rotation);
        [global::System.@ObsoleteAttribute("Method DrawMesh has been deprecated. Use Graphics.DrawMeshNow instead (UnityUpgradable) -> DrawMeshNow(*)", true)] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)]
        public static void DrawMesh(Mesh mesh, Vector3 position, Quaternion rotation, int materialIndex) => DrawMeshNow(mesh, position, rotation, materialIndex);
        [global::System.@ObsoleteAttribute("Method DrawMesh has been deprecated. Use Graphics.DrawMeshNow instead (UnityUpgradable) -> DrawMeshNow(*)", true)] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)]
        public static void DrawMesh(Mesh mesh, Matrix4x4 matrix) => DrawMeshNow(mesh, matrix);
        [global::System.@ObsoleteAttribute("Method DrawMesh has been deprecated. Use Graphics.DrawMeshNow instead (UnityUpgradable) -> DrawMeshNow(*)", true)] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)]
        public static void DrawMesh(Mesh mesh, Matrix4x4 matrix, int materialIndex) => DrawMeshNow(mesh, matrix, materialIndex);
        public static void DrawMesh(Mesh mesh, Matrix4x4 matrix, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows, bool receiveShadows, Transform probeAnchor, LightProbeUsage lightProbeUsage) =>
            Immediate.Queue(mesh, matrix, material, layer, camera, submeshIndex, properties, ImmediateLighting.Of(castShadows, receiveShadows, lightProbeUsage, probeAnchor));
        public static void DrawMesh(Mesh mesh, Matrix4x4 matrix, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows, bool receiveShadows, Transform probeAnchor, bool useLightProbes) =>
            Immediate.Queue(mesh, matrix, material, layer, camera, submeshIndex, properties,
                ImmediateLighting.Of(castShadows, receiveShadows, useLightProbes ? LightProbeUsage.BlendProbes : LightProbeUsage.Off, probeAnchor));
        public static void DrawMesh(Mesh mesh, Matrix4x4 matrix, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows, bool receiveShadows, Transform probeAnchor) =>
            Immediate.Queue(mesh, matrix, material, layer, camera, submeshIndex, properties, ImmediateLighting.Of(castShadows, receiveShadows, LightProbeUsage.BlendProbes, probeAnchor));
        public static void DrawMesh(Mesh mesh, Matrix4x4 matrix, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows, bool receiveShadows) => Immediate.Queue(mesh, matrix, material, layer, camera, submeshIndex, properties, ImmediateLighting.Of(castShadows, receiveShadows));
        public static void DrawMesh(Mesh mesh, Matrix4x4 matrix, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows) => Immediate.Queue(mesh, matrix, material, layer, camera, submeshIndex, properties, ImmediateLighting.Of(castShadows, true));
        public static void DrawMesh(Mesh mesh, Matrix4x4 matrix, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties,
            bool castShadows, bool receiveShadows, bool useLightProbes) => Immediate.Queue(mesh, matrix, material, layer, camera, submeshIndex, properties, ImmediateLighting.Of(castShadows, receiveShadows, useLightProbes));
        public static void DrawMesh(Mesh mesh, Matrix4x4 matrix, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties,
            bool castShadows, bool receiveShadows) => Immediate.Queue(mesh, matrix, material, layer, camera, submeshIndex, properties, ImmediateLighting.Of(castShadows, receiveShadows));
        public static void DrawMesh(Mesh mesh, Matrix4x4 matrix, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties,
            bool castShadows) => Immediate.Queue(mesh, matrix, material, layer, camera, submeshIndex, properties, ImmediateLighting.Of(castShadows, true));
        public static void DrawMesh(Mesh mesh, Matrix4x4 matrix, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties) =>
            Immediate.Queue(mesh, matrix, material, layer, camera, submeshIndex, properties);
        public static void DrawMesh(Mesh mesh, Matrix4x4 matrix, Material material, int layer, Camera camera, int submeshIndex) =>
            Immediate.Queue(mesh, matrix, material, layer, camera, submeshIndex, null);
        public static void DrawMesh(Mesh mesh, Matrix4x4 matrix, Material material, int layer, Camera camera) =>
            Immediate.Queue(mesh, matrix, material, layer, camera, 0, null);
        public static void DrawMesh(Mesh mesh, Matrix4x4 matrix, Material material, int layer) =>
            Immediate.Queue(mesh, matrix, material, layer, null, 0, null);
        public static void DrawMesh(Mesh mesh, Vector3 position, Quaternion rotation, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows, bool receiveShadows, Transform probeAnchor, bool useLightProbes) =>
            Immediate.Queue(mesh, Matrix4x4.TRS(position, rotation, Vector3.one), material, layer, camera, submeshIndex, properties,
                ImmediateLighting.Of(castShadows, receiveShadows, useLightProbes ? LightProbeUsage.BlendProbes : LightProbeUsage.Off, probeAnchor));
        public static void DrawMesh(Mesh mesh, Vector3 position, Quaternion rotation, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows, bool receiveShadows, Transform probeAnchor) =>
            Immediate.Queue(mesh, Matrix4x4.TRS(position, rotation, Vector3.one), material, layer, camera, submeshIndex, properties, ImmediateLighting.Of(castShadows, receiveShadows, LightProbeUsage.BlendProbes, probeAnchor));
        public static void DrawMesh(Mesh mesh, Vector3 position, Quaternion rotation, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows, bool receiveShadows) =>
            Immediate.Queue(mesh, Matrix4x4.TRS(position, rotation, Vector3.one), material, layer, camera, submeshIndex, properties, ImmediateLighting.Of(castShadows, receiveShadows));
        public static void DrawMesh(Mesh mesh, Vector3 position, Quaternion rotation, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows) =>
            Immediate.Queue(mesh, Matrix4x4.TRS(position, rotation, Vector3.one), material, layer, camera, submeshIndex, properties, ImmediateLighting.Of(castShadows, true));
        public static void DrawMesh(Mesh mesh, Vector3 position, Quaternion rotation, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties,
            bool castShadows, bool receiveShadows, bool useLightProbes) =>
            Immediate.Queue(mesh, Matrix4x4.TRS(position, rotation, Vector3.one), material, layer, camera, submeshIndex, properties, ImmediateLighting.Of(castShadows, receiveShadows, useLightProbes));
        public static void DrawMesh(Mesh mesh, Vector3 position, Quaternion rotation, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties,
            bool castShadows, bool receiveShadows) =>
            Immediate.Queue(mesh, Matrix4x4.TRS(position, rotation, Vector3.one), material, layer, camera, submeshIndex, properties, ImmediateLighting.Of(castShadows, receiveShadows));
        public static void DrawMesh(Mesh mesh, Vector3 position, Quaternion rotation, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties,
            bool castShadows) =>
            Immediate.Queue(mesh, Matrix4x4.TRS(position, rotation, Vector3.one), material, layer, camera, submeshIndex, properties, ImmediateLighting.Of(castShadows, true));
        public static void DrawMesh(Mesh mesh, Vector3 position, Quaternion rotation, Material material, int layer, Camera camera, int submeshIndex, MaterialPropertyBlock properties) =>
            Immediate.Queue(mesh, Matrix4x4.TRS(position, rotation, Vector3.one), material, layer, camera, submeshIndex, properties);
        public static void DrawMesh(Mesh mesh, Vector3 position, Quaternion rotation, Material material, int layer, Camera camera, int submeshIndex) =>
            Immediate.Queue(mesh, Matrix4x4.TRS(position, rotation, Vector3.one), material, layer, camera, submeshIndex, null);
        public static void DrawMesh(Mesh mesh, Vector3 position, Quaternion rotation, Material material, int layer, Camera camera) =>
            Immediate.Queue(mesh, Matrix4x4.TRS(position, rotation, Vector3.one), material, layer, camera, 0, null);
        public static void DrawMesh(Mesh mesh, Vector3 position, Quaternion rotation, Material material, int layer) =>
            Immediate.Queue(mesh, Matrix4x4.TRS(position, rotation, Vector3.one), material, layer, null, 0, null);

        public static void SetRenderTarget(RenderTexture rt) => RenderTexture.active = rt;
        public static void SetRenderTarget(RenderTexture rt, int mipLevel) => SetRenderTarget(rt, mipLevel, CubemapFace.Unknown, 0);
        public static void SetRenderTarget(RenderTexture rt, int mipLevel, CubemapFace face) => SetRenderTarget(rt, mipLevel, face, 0);
        public static void SetRenderTarget(RenderTexture rt, [Internal.DefaultValue("0")] int mipLevel, [Internal.DefaultValue("CubemapFace.Unknown")] CubemapFace face, [Internal.DefaultValue("0")] int depthSlice)
        {
            RenderTexture.SetActiveQuietly(rt);
            GfxStream.SetTarget(rt != null ? rt.EnsureCreated() : 0, 0, mipLevel, face == CubemapFace.Unknown ? depthSlice : (int)face, GfxStream.LayersOf(rt));
        }

        internal static void SetRenderTargetImpl(GraphicsTexture rt, int mipLevel, CubemapFace face, int depthSlice) =>
            SetRenderTarget(rt, mipLevel, face, depthSlice);

        public static void SetRenderTarget(GraphicsTexture rt, int mipLevel, CubemapFace face, int depthSlice)
        {
            if (rt == null)
            {
                RenderTexture.SetActiveQuietly(null);
                GfxStream.SetTarget(0, 0, mipLevel, face == CubemapFace.Unknown ? depthSlice : (int)face, 1);
                return;
            }
            if (!rt.IsValidRenderTarget)
                throw new ArgumentException("Graphics.SetRenderTarget called with bad GraphicsTexture, not initialized as a render target.");
            if (rt.Owner is RenderTexture ownerRt)
            {
                SetRenderTarget(ownerRt, mipLevel, face, depthSlice);
                return;
            }
            RenderTexture.SetActiveQuietly(null);
            GraphicsTexture.SetActiveStandaloneQuietly(rt);
            GfxStream.SetTarget(rt.Handle, 0, mipLevel, face == CubemapFace.Unknown ? depthSlice : (int)face, rt.GpuLayers);
        }

        public static void CopyTexture(Texture src, Texture dst)
        {
            if (src == null) throw new ArgumentNullException(nameof(src));
            if (dst == null) throw new ArgumentNullException(nameof(dst));
            Texture.WarnCopyUnderMipmapLimit("Graphics.CopyTexture", src);
            Texture.WarnCopyUnderMipmapLimit("Graphics.CopyTexture", dst);
            // A whole copy between 2D textures of other sizes copies nothing (the Unity 6000.0.71f1
            // Editor, tests/projects/apierrors `texture.copy_whole_*`; other kinds unmeasured).
            if (src is Texture2D && dst is Texture2D && (src.width != dst.width || src.height != dst.height))
            {
                Debug.LogError($"Graphics.CopyTexture called with mismatching texture sizes (src {src.width}x{src.height}x1 (array length 0), dst {dst.width}x{dst.height}x1 (array length 0))");
                return;
            }
            if (src is Texture2D b1 && dst is Texture2D b2
                && (BlockFormats.BlockBytes(b1.format) > 0 || BlockFormats.BlockBytes(b2.format) > 0))
            {
                Texture2D.CopyBlocks(b1, 0, 0, 0, -1, -1, b2, 0, 0, 0,
                    () => GfxStream.CopyTexture(TextureHandles.Of(src), 0, 0, new RectInt(-1, -1, -1, -1), TextureHandles.Of(dst), 0, 0, 0, 0), allLevels: true);
                return;
            }
            if (src.dimension != TextureDimension.Tex3D && dst.dimension != TextureDimension.Tex3D)
            {
                if ((IsDepthOnly(src) || IsDepthOnly(dst)) && !ValidateDepthCopy(src, 0, -1, -1, -1, -1, dst, 0, 0, 0))
                    return;
                int mips = Math.Min(CopyMipCount(src), CopyMipCount(dst));
                if (src is Texture2D s2 && dst is Texture2D d2)
                {
                    s2.CopyRetainedAllLevels(d2, mips);
                    ulong source = TextureHandles.Of(src), destination = TextureHandles.Of(dst);
                    var whole = new RectInt(-1, -1, -1, -1);
                    for (int mip = 0; mip < mips; mip++)
                        GfxStream.CopyTexture(source, 0, mip, whole, destination, 0, mip, 0, 0);
                    return;
                }
                int layers = Math.Min(Immediate.GpuLayers(src), Immediate.GpuLayers(dst));
                for (int layer = 0; layer < layers; layer++)
                    for (int mip = 0; mip < mips; mip++)
                        CopyLevel(src, layer, mip, -1, -1, -1, -1, dst, layer, mip, 0, 0);
                return;
            }
            int depth = Immediate.GpuLayers(src);
            if (src.dimension != dst.dimension || src.width != dst.width || src.height != dst.height
                || depth != Immediate.GpuLayers(dst) || src.mipmapCount != dst.mipmapCount)
            {
                Debug.LogError("Graphics.CopyTexture: whole volume copies require matching dimensions, sizes and mip counts.");
                return;
            }
            for (int mip = 0; mip < src.mipmapCount; mip++)
                for (int slice = 0; slice < Math.Max(1, depth >> mip); slice++)
                    CopyLevel(src, slice, mip, -1, -1, -1, -1, dst, slice, mip, 0, 0);
        }
        public static void CopyTexture(Texture src, int srcElement, Texture dst, int dstElement) => CopyTexture(src, srcElement, 0, dst, dstElement, 0);

        /// <summary>A whole level copy checks its elements and levels, then, between uncompressed
        /// formats, that both levels hold as many bytes (their sizes may differ; tests/projects/
        /// apierrors `texture.copy_case.*`, `texture.copy_element_size_mismatch*`). Compressed levels
        /// of other sizes copy without that error (tests/projects/texturecompression `copy.mip`);
        /// an uncompressed and a compressed level are not checked either (unmeasured).</summary>
        public static void CopyTexture(Texture src, int srcElement, int srcMip, Texture dst, int dstElement, int dstMip)
        {
            if (src == null) throw new ArgumentNullException(nameof(src));
            if (dst == null) throw new ArgumentNullException(nameof(dst));
            Texture.WarnCopyUnderMipmapLimit("Graphics.CopyTexture", src);
            Texture.WarnCopyUnderMipmapLimit("Graphics.CopyTexture", dst);
            if (!CopyLevelsExist(src, srcElement, srcMip, dst, dstElement, dstMip)) return;
            int sw = Math.Max(1, src.width >> srcMip), sh = Math.Max(1, src.height >> srcMip);
            int dw = Math.Max(1, dst.width >> dstMip), dh = Math.Max(1, dst.height >> dstMip);
            GraphicsFormat sf = Compat.RenderingMeasured ? EffectiveCopyFormat(src) : src.graphicsFormat;
            GraphicsFormat df = Compat.RenderingMeasured ? EffectiveCopyFormat(dst) : dst.graphicsFormat;
            uint sb = GraphicsFormatUtility.ComputeMipmapSize(sw, sh, sf), db = GraphicsFormatUtility.ComputeMipmapSize(dw, dh, df);
            if (sb != db && !GraphicsFormatUtility.IsCompressedFormat(sf) && !GraphicsFormatUtility.IsCompressedFormat(df))
            {
                Debug.LogError($"Graphics.CopyTexture called with mismatching data size (src ({sw}x{sh} with format {(int)sf} -> {sb} bytes) dst ({dw}x{dh} with format {(int)df} -> {db} bytes))");
                return;
            }
            CopyLevel(src, srcElement, srcMip, -1, -1, -1, -1, dst, dstElement, dstMip, 0, 0);
        }

        /// <summary>The engine's own element copies (render textures and cubes it made alike).</summary>
        internal static void CopyElement(Texture src, int srcElement, int srcMip, Texture dst, int dstElement, int dstMip) =>
            CopyLevel(src, srcElement, srcMip, -1, -1, -1, -1, dst, dstElement, dstMip, 0, 0);

        internal static bool IsDepthOnly(Texture texture) =>
            texture is RenderTexture rt && rt.graphicsFormat == GraphicsFormat.None && rt.depthStencilFormat != GraphicsFormat.None;

        internal static GraphicsFormat EffectiveCopyFormat(Texture texture) =>
            texture is RenderTexture rt && rt.graphicsFormat == GraphicsFormat.None ? rt.depthStencilFormat : texture.graphicsFormat;

        /// <summary>Depth-only render textures allocate a single GPU mip level even when
        /// <c>useMipMap</c> is enabled (measured on Unity 6000.0.71f1 OpenGL Core and Vulkan,
        /// tests/projects/depthrt).</summary>
        static int CopyMipCount(Texture texture) =>
            Compat.RenderingMeasured && IsDepthOnly(texture) ? 1 : texture.mipmapCount;

        static bool TryGetOpenGlCopyFormat(GraphicsFormat format, out int glInternalFormat, out int blockSize)
        {
            switch (format)
            {
                case GraphicsFormat.D16_UNorm:
                    (glInternalFormat, blockSize) = (33189, 2); return true;
                case GraphicsFormat.D24_UNorm:
                    (glInternalFormat, blockSize) = (33190, 3); return true;
                case GraphicsFormat.D24_UNorm_S8_UInt:
                    (glInternalFormat, blockSize) = (35056, 4); return true;
                case GraphicsFormat.D32_SFloat:
                    (glInternalFormat, blockSize) = (36012, 4); return true;
                case GraphicsFormat.D32_SFloat_S8_UInt:
                    (glInternalFormat, blockSize) = (36013, 8); return true;
                case GraphicsFormat.R8G8B8A8_UNorm:
                    (glInternalFormat, blockSize) = (32856, 4); return true;
                case GraphicsFormat.R8G8B8A8_SRGB:
                    (glInternalFormat, blockSize) = (35907, 4); return true;
                case GraphicsFormat.R32_SFloat:
                    (glInternalFormat, blockSize) = (33326, 4); return true;
                case GraphicsFormat.R16G16B16A16_SFloat:
                    (glInternalFormat, blockSize) = (34842, 8); return true;
                case GraphicsFormat.R32G32B32A32_SFloat:
                    (glInternalFormat, blockSize) = (34836, 16); return true;
                case GraphicsFormat.R8_UNorm:
                    (glInternalFormat, blockSize) = (33321, 1); return true;
                case GraphicsFormat.R8G8_UNorm:
                    (glInternalFormat, blockSize) = (33323, 2); return true;
                case GraphicsFormat.R16_UNorm:
                    (glInternalFormat, blockSize) = (33322, 2); return true;
                case GraphicsFormat.R16_SFloat:
                    (glInternalFormat, blockSize) = (33325, 2); return true;
                default:
                    (glInternalFormat, blockSize) = (0, 0); return false;
            }
        }

        /// <summary>Validates depth-only render texture copy rules for Unity 6000.0.71f1
        /// (tests/projects/depthrt): whole-subresource region requirement, OpenGL Core format-group
        /// block-size check, and skipping cross-aspect or mismatched depth copies without emitting
        /// invalid GPU copies. Returns true when the copy should be emitted to <see cref="GfxStream"/>.</summary>
        internal static bool ValidateDepthCopy(Texture src, int srcMip, int srcX, int srcY, int srcWidth, int srcHeight,
            Texture dst, int dstMip, int dstX, int dstY)
        {
            bool srcDepth = IsDepthOnly(src), dstDepth = IsDepthOnly(dst);
            if (!srcDepth && !dstDepth) return true;
            if (!Compat.RenderingMeasured) return true;
            if (srcWidth >= 0)
            {
                int sw = Math.Max(1, src.width >> srcMip), sh = Math.Max(1, src.height >> srcMip);
                int dw = Math.Max(1, dst.width >> dstMip), dh = Math.Max(1, dst.height >> dstMip);
                if (srcX != 0 || srcY != 0 || dstX != 0 || dstY != 0 || srcWidth != sw || srcHeight != sh || sw != dw || sh != dh)
                {
                    Debug.LogError($"Graphics.CopyTexture called with depth resource with region not fitting whole subresource (dst offset on gpu = {dstX}, {dstY} ; src size {srcWidth} x {srcHeight} at mip {srcMip})");
                    return false;
                }
            }
            var sf = EffectiveCopyFormat(src);
            var df = EffectiveCopyFormat(dst);
            if (GraphicsDeviceProfile.Current.Type == GraphicsDeviceType.OpenGLCore
                && TryGetOpenGlCopyFormat(sf, out int glSrc, out int bsSrc)
                && TryGetOpenGlCopyFormat(df, out int glDst, out int bsDst)
                && bsSrc != bsDst)
            {
                Debug.LogError($"Graphics.CopyTexture can only copy between same texture format groups (OpenGL internal formats: src={glSrc}, blockSize={bsSrc} ; dst={glDst}, blockSize={bsDst})");
                return false;
            }
            if (srcDepth != dstDepth || sf != df)
                return false;
            return true;
        }

        /// <summary>The elements and levels a copy names exist (the Unity 6000.0.71f1 Editor's
        /// errors, tests/projects/apierrors `texture.copy_case.bad_*`); a copy naming another copies
        /// nothing.</summary>
        static bool CopyLevelsExist(Texture src, int srcElement, int srcMip, Texture dst, int dstElement, int dstMip) =>
            CopyLevelsExist(Immediate.GpuLayers(src), CopyMipCount(src), srcElement, srcMip, Immediate.GpuLayers(dst), CopyMipCount(dst), dstElement, dstMip);

        static bool CopyLevelsExist(int srcLayers, int srcMips, int srcElement, int srcMip, int dstLayers, int dstMips, int dstElement, int dstMip)
        {
            string error = srcElement < 0 || srcElement >= srcLayers
                    ? $"Graphics.CopyTexture called with invalid source element index (got {srcElement}, have {srcLayers} elements/layers)"
                : srcMip < 0 || srcMip >= srcMips
                    ? $"Graphics.CopyTexture called with invalid source mip level: got {srcMip}, have {srcMips} mips (after mipmap limits if applicable)"
                : dstElement < 0 || dstElement >= dstLayers ? InvalidDestinationElement(dstElement, dstLayers)
                : dstMip < 0 || dstMip >= dstMips
                    ? $"Graphics.CopyTexture called with invalid destination mip level: got {dstMip}, have {dstMips} mips (after mipmap limits if applicable)"
                : null;
            if (error == null) return true;
            Debug.LogError(error);
            return false;
        }

        static string InvalidDestinationElement(int element, int layers) =>
            $"Graphics.CopyTexture called with invalid destination element index (got {element}, have {layers} elements/layers)";

        /// <summary>A region copy whose region leaves the source or the destination level copies
        /// nothing and logs the engine's error (the Unity 6000.0.71f1 Editor, tests/projects/apierrors
        /// `texture.copy_region_*`).</summary>
        static bool CopyRegionFits(Texture src, int srcMip, int srcX, int srcY, int width, int height, Texture dst, int dstMip, int dstX, int dstY) =>
            CopyRegionFits(src.width, src.height, srcMip, srcX, srcY, width, height, dst.width, dst.height, dstMip, dstX, dstY);

        static bool CopyRegionFits(int srcW, int srcH, int srcMip, int srcX, int srcY, int width, int height, int dstW, int dstH, int dstMip, int dstX, int dstY)
        {
            static (int W, int H) Level(int w, int h, int mip) => (Math.Max(1, w >> mip), Math.Max(1, h >> mip));
            static bool Fits((int W, int H) level, int x, int y, int w, int h) =>
                x >= 0 && y >= 0 && w >= 0 && h >= 0 && (long)x + w <= level.W && (long)y + h <= level.H;
            var from = Level(srcW, srcH, srcMip);
            if (!Fits(from, srcX, srcY, width, height))
            {
                Debug.LogError($"Graphics.CopyTexture called with region not fitting in source element: trying to copy from region on GPU (x:{srcX}, y:{srcY}, width:{width}, height:{height}) of mip {srcMip} (size: {from.W}x{from.H})");
                return false;
            }
            var to = Level(dstW, dstH, dstMip);
            if (!Fits(to, dstX, dstY, width, height))
            {
                Debug.LogError($"Graphics.CopyTexture called with region not fitting in destination element: trying to copy to region on GPU (x:{dstX}, y:{dstY}, width:{width}, height:{height}) of mip {dstMip} (size: {to.W}x{to.H})");
                return false;
            }
            return true;
        }

        /// <summary>A region copy checks its elements and levels, that its size is not negative
        /// and that the region fits both levels (tests/projects/apierrors `texture.copy_*region*`).</summary>
        public static void CopyTexture(Texture src, int srcElement, int srcMip, int srcX, int srcY, int srcWidth, int srcHeight, Texture dst, int dstElement, int dstMip, int dstX, int dstY)
        {
            if (src == null) throw new ArgumentNullException(nameof(src));
            if (dst == null) throw new ArgumentNullException(nameof(dst));
            Texture.WarnCopyUnderMipmapLimit("Graphics.CopyTexture", src);
            Texture.WarnCopyUnderMipmapLimit("Graphics.CopyTexture", dst);
            if (!CopyLevelsExist(src, srcElement, srcMip, dst, dstElement, dstMip)) return;
            if (srcWidth < 0 || srcHeight < 0)
            {
                Debug.LogError($"Graphics.CopyTexture called with negative region size (width {srcWidth}, height {srcHeight}).");
                return;
            }
            if (!CopyRegionFits(src, srcMip, srcX, srcY, srcWidth, srcHeight, dst, dstMip, dstX, dstY)) return;
            if (Compat.RenderingMeasured && srcWidth > 0 && srcHeight > 0 && !IsDepthOnly(src) && !IsDepthOnly(dst))
            {
                GraphicsFormat sf = src.graphicsFormat, df = dst.graphicsFormat;
                if (!GraphicsFormatUtility.IsCompressedFormat(sf) && !GraphicsFormatUtility.IsCompressedFormat(df))
                {
                    uint sb = GraphicsFormatUtility.ComputeMipmapSize(srcWidth, srcHeight, sf);
                    uint db = GraphicsFormatUtility.ComputeMipmapSize(srcWidth, srcHeight, df);
                    if (sb != db)
                    {
                        Debug.LogError($"Graphics.CopyTexture can only copy memory with the same size (src={sb} bytes dst={db} bytes), maybe the size (src={srcWidth} * {srcHeight} dst={srcWidth} * {srcHeight}) or format (src={CopyFormatDisplayName(sf)} dst={CopyFormatDisplayName(df)}) are not compatible");
                        return;
                    }
                }
            }
            CopyLevel(src, srcElement, srcMip, srcX, srcY, srcWidth, srcHeight, dst, dstElement, dstMip, dstX, dstY);
        }

        static string CopyFormatDisplayName(GraphicsFormat format) => format switch
        {
            GraphicsFormatUtility.Texture2DAlpha8 => "Alpha8 UNorm",
            GraphicsFormat.R8G8B8A8_UNorm => "RGBA8 UNorm",
            GraphicsFormat.R8G8B8A8_SRGB => "RGBA8 SRGB",
            GraphicsFormat.B8G8R8A8_UNorm => "BGRA8 UNorm",
            GraphicsFormat.B8G8R8A8_SRGB => "BGRA8 SRGB",
            GraphicsFormat.R8_UNorm => "R8 UNorm",
            GraphicsFormat.R8_SRGB => "R8 SRGB",
            GraphicsFormat.R8G8_UNorm => "RG8 UNorm",
            GraphicsFormat.R8G8_SRGB => "RG8 SRGB",
            _ => format.ToString().Replace('_', ' '),
        };

        /// <summary>Copies on the GPU; between Texture2Ds the retained CPU pixels too, independent
        /// of readability. A width of -1 is the whole level.</summary>
        static void CopyLevel(Texture src, int srcElement, int srcMip, int srcX, int srcY, int srcWidth, int srcHeight, Texture dst, int dstElement, int dstMip, int dstX, int dstY)
        {
            if (!ValidateDepthCopy(src, srcMip, srcX, srcY, srcWidth, srcHeight, dst, dstMip, dstX, dstY))
                return;
            if (src is Texture2D b1 && dst is Texture2D b2
                && (BlockFormats.BlockBytes(b1.format) > 0 || BlockFormats.BlockBytes(b2.format) > 0))
            {
                Texture2D.CopyBlocks(b1, srcMip, srcX, srcY, srcWidth, srcHeight, b2, dstMip, dstX, dstY,
                    () => GfxStream.CopyTexture(TextureHandles.Of(src), srcElement, srcMip, new RectInt(srcX, srcY, srcWidth, srcHeight), TextureHandles.Of(dst), dstElement, dstMip, dstX, dstY));
                return;
            }
            if (src is Texture2D s2 && dst is Texture2D d2)
                Texture2D.CopyRetained(s2, srcMip, srcX, srcY, srcWidth, srcHeight, d2, dstMip, dstX, dstY);
            ulong source = TextureHandles.Of(src), destination = TextureHandles.Of(dst);
            GfxStream.CopyTexture(source, srcElement, srcMip, new RectInt(srcX, srcY, srcWidth, srcHeight), destination, dstElement, dstMip, dstX, dstY);
        }

        /// <summary>Graphics.ConvertTexture (measured, tests/projects/cmdbuffers convert.*): a 2D
        /// source (a render texture too) blitted into a temporary of the destination's size and
        /// format, which is copied into the destination's element (an array slice or cube face).
        /// A cubemap converts (its first face) into a cubemap's face only. A render texture or non-renderable
        /// destination is refused with the Editor's errors.</summary>
        public static bool ConvertTexture(Texture src, Texture dst) => ConvertTexture(src, 0, dst, 0);

        /// <summary>The format of the target ConvertTexture copies a cubemap's face into, and whether
        /// the face is drawn into it by sampling (<paramref name="drawn"/>) rather than copied. A
        /// compressed cubemap's blocks cannot be copied into a colour target, and a format the
        /// device cannot render into (RGB24 on Metal) cannot be the target: the face is then drawn
        /// into a target of the device's compatible render format (SystemInfo.GetCompatibleFormat),
        /// as the macOS Editor converts an RGB24 cubemap's face (tests/projects/cubecompression,
        /// its Metal reference).</summary>
        internal static GraphicsFormat ConvertFaceFormat(Texture src, out bool drawn)
        {
            var compressed = src is Cubemap { m_SourceFormat: not null } cube ? cube : null;
            var format = compressed != null ? compressed.PixelGraphicsFormat : src.graphicsFormat;
            drawn = compressed != null;
            if (SystemInfo.IsFormatSupported(format, GraphicsFormatUsage.Render)) return format;
            drawn = true;
            return SystemInfo.GetCompatibleFormat(format, GraphicsFormatUsage.Render);
        }

        public static bool ConvertTexture(Texture src, int srcElement, Texture dst, int dstElement)
        {
            if (src == null) { Debug.LogError("Graphics.ConvertTexture called with null source texture"); return false; }
            if (dst == null) { Debug.LogError("Graphics.ConvertTexture called with null destination texture"); return false; }
            Texture.WarnCopyUnderMipmapLimit("Graphics.ConvertTexture", src);
            Texture.WarnCopyUnderMipmapLimit("Graphics.ConvertTexture", dst);
            if (dst is RenderTexture)
            {
                Debug.LogError("Graphics.ConvertTexture called with a render target destination.  Please use Graphics.Blit instead.");
                return false;
            }
            // A cubemap face converts into a cubemap only (cube into 2D or array is refused).
            bool face = src.dimension == TextureDimension.Cube;
            if (!(face ? dst.dimension == TextureDimension.Cube
                    : src.dimension == TextureDimension.Tex2D && dst.dimension is TextureDimension.Tex2D or TextureDimension.Tex2DArray
                        or TextureDimension.Cube or TextureDimension.CubeArray))
            {
                Debug.LogError($"Graphics.ConvertTexture called with unsupported source and destination texture types (src={(int)src.dimension} dst={(int)dst.dimension})");
                return false;
            }
            var format = dst.graphicsFormat;
            if (!SystemInfo.IsFormatSupported(format, GraphicsFormatUsage.Render))
            {
                Debug.LogError($"Unsupported destination format in Graphics.ConvertTexture ({(int)format}). This is likely because the device does not support this format as a rendertarget format.");
                return false;
            }
            int layers = Immediate.GpuLayers(dst);
            if (dstElement < 0 || dstElement >= layers)
            {
                Debug.LogError(InvalidDestinationElement(dstElement, layers));
                return true;
            }
            var active = RenderTexture.SaveActive();
            var saved = GfxStream.Current;
            // The face is copied out first (blits read 2D sources): the first face, whatever
            // srcElement says (measured, convert.cubetocube*).
            RenderTexture faceCopy = null;
            RenderTexture temporary = null;
            try
            {
                if (face)
                {
                    var faceFormat = ConvertFaceFormat(src, out bool drawn);
                    if (faceFormat == GraphicsFormat.None)
                    {
                        Debug.LogError($"Unbound: Graphics.ConvertTexture cannot read the cubemap '{src.name}': the device renders into no format compatible with {src.graphicsFormat}.");
                        return false;
                    }
                    faceCopy = RenderTexture.GetTemporary(new RenderTextureDescriptor(src.width, src.height, faceFormat, 0));
                    faceCopy.filterMode = src.filterMode;
                    if (!drawn)
                        GfxStream.CopyTexture(TextureHandles.Of(src), 0, 0, new RectInt(0, 0, -1, -1), faceCopy.EnsureCreated(), 0, 0, 0, 0);
                    else if (!ReflectionProbe.DrawCubeFace(src, 0, faceCopy))
                    {
                        Debug.LogError($"Unbound: Graphics.ConvertTexture cannot read the cubemap '{src.name}' (Hidden/CubeCopy is missing).");
                        return false;
                    }
                }
                bool alphaChannel = format == GraphicsFormatUtility.Texture2DAlpha8
                    && Compat.DeviceTextureReadback
                    && GraphicsDeviceProfile.Current.Alpha8Readback == Alpha8ReadbackMode.Alpha;
                temporary = RenderTexture.GetTemporary(new RenderTextureDescriptor(
                    dst.width, dst.height, alphaChannel ? GraphicsFormat.R8G8B8A8_UNorm : format, 0));
                Immediate.Blit(faceCopy != null ? faceCopy : src, temporary, null, -1, Vector2.one, Vector2.zero);
                if (alphaChannel)
                    GfxStream.CopyTextureAlpha(temporary.EnsureCreated(), TextureHandles.Of(dst), dstElement);
                else
                    GfxStream.CopyTexture(temporary.EnsureCreated(), 0, 0, new RectInt(0, 0, -1, -1), TextureHandles.Of(dst), dstElement, 0, 0, 0);
                return true;
            }
            finally
            {
                GfxStream.Restore(saved);
                RenderTexture.RestoreActive(active);
                if (temporary != null) RenderTexture.ReleaseTemporary(temporary);
                if (faceCopy != null) RenderTexture.ReleaseTemporary(faceCopy);
            }
        }

        public static void CopyTexture(GraphicsTexture src, GraphicsTexture dst)
        {
            if (src == null) { Debug.LogError("Graphics.CopyTexture called with null source texture"); return; }
            if (dst == null) { Debug.LogError("Graphics.CopyTexture called with null destination texture"); return; }
            if (src.m_Ptr == IntPtr.Zero || dst.m_Ptr == IntPtr.Zero) return;
            if (src.Owner != null && dst.Owner != null) { CopyTexture(src.Owner, dst.Owner); return; }
            Texture.WarnCopyUnderMipmapLimit("Graphics.CopyTexture", src.Owner);
            Texture.WarnCopyUnderMipmapLimit("Graphics.CopyTexture", dst.Owner);
            if (src.Dimension == TextureDimension.Tex2D && dst.Dimension == TextureDimension.Tex2D && (src.Width != dst.Width || src.Height != dst.Height))
            {
                Debug.LogError($"Graphics.CopyTexture called with mismatching texture sizes (src {src.Width}x{src.Height}x1 (array length 0), dst {dst.Width}x{dst.Height}x1 (array length 0))");
                return;
            }
            if (src.Dimension != TextureDimension.Tex3D && dst.Dimension != TextureDimension.Tex3D)
            {
                if (src.Handle == 0 || dst.Handle == 0) return;
                GfxStream.CopyTexture(src.Handle, 0, 0, new RectInt(-1, -1, -1, -1), dst.Handle, 0, 0, 0, 0);
                return;
            }
            int depth = src.GpuLayers;
            if (src.Dimension != dst.Dimension || src.Width != dst.Width || src.Height != dst.Height
                || depth != dst.GpuLayers || src.MipCount != dst.MipCount)
            {
                Debug.LogError("Graphics.CopyTexture: whole volume copies require matching dimensions, sizes and mip counts.");
                return;
            }
            if (src.Handle == 0 || dst.Handle == 0) return;
            for (int mip = 0; mip < src.MipCount; mip++)
                for (int slice = 0; slice < Math.Max(1, depth >> mip); slice++)
                    GfxStream.CopyTexture(src.Handle, slice, mip, new RectInt(-1, -1, -1, -1), dst.Handle, slice, mip, 0, 0);
        }

        public static void CopyTexture(GraphicsTexture src, int srcElement, GraphicsTexture dst, int dstElement) =>
            CopyTexture(src, srcElement, 0, dst, dstElement, 0);

        public static void CopyTexture(GraphicsTexture src, int srcElement, int srcMip, GraphicsTexture dst, int dstElement, int dstMip)
        {
            if (src == null) { Debug.LogError("Graphics.CopyTexture called with null source texture"); return; }
            if (dst == null) { Debug.LogError("Graphics.CopyTexture called with null destination texture"); return; }
            if (src.m_Ptr == IntPtr.Zero || dst.m_Ptr == IntPtr.Zero) return;
            if (src.Owner != null && dst.Owner != null) { CopyTexture(src.Owner, srcElement, srcMip, dst.Owner, dstElement, dstMip); return; }
            Texture.WarnCopyUnderMipmapLimit("Graphics.CopyTexture", src.Owner);
            Texture.WarnCopyUnderMipmapLimit("Graphics.CopyTexture", dst.Owner);
            if (!CopyLevelsExist(src.GpuLayers, src.MipCount, srcElement, srcMip, dst.GpuLayers, dst.MipCount, dstElement, dstMip)) return;
            int sw = Math.Max(1, src.Width >> srcMip), sh = Math.Max(1, src.Height >> srcMip);
            int dw = Math.Max(1, dst.Width >> dstMip), dh = Math.Max(1, dst.Height >> dstMip);
            GraphicsFormat sf = src.Format, df = dst.Format;
            uint sb = GraphicsFormatUtility.ComputeMipmapSize(sw, sh, sf), db = GraphicsFormatUtility.ComputeMipmapSize(dw, dh, df);
            if (sb != db && !GraphicsFormatUtility.IsCompressedFormat(sf) && !GraphicsFormatUtility.IsCompressedFormat(df))
            {
                Debug.LogError($"Graphics.CopyTexture called with mismatching data size (src ({sw}x{sh} with format {(int)sf} -> {sb} bytes) dst ({dw}x{dh} with format {(int)df} -> {db} bytes))");
                return;
            }
            if (src.Handle == 0 || dst.Handle == 0) return;
            GfxStream.CopyTexture(src.Handle, srcElement, srcMip, new RectInt(-1, -1, -1, -1), dst.Handle, dstElement, dstMip, 0, 0);
        }

        public static void CopyTexture(GraphicsTexture src, int srcElement, int srcMip, int srcX, int srcY, int srcWidth, int srcHeight,
            GraphicsTexture dst, int dstElement, int dstMip, int dstX, int dstY)
        {
            if (src == null) { Debug.LogError("Graphics.CopyTexture called with null source texture"); return; }
            if (dst == null) { Debug.LogError("Graphics.CopyTexture called with null destination texture"); return; }
            if (src.m_Ptr == IntPtr.Zero || dst.m_Ptr == IntPtr.Zero) return;
            if (src.Owner != null && dst.Owner != null) { CopyTexture(src.Owner, srcElement, srcMip, srcX, srcY, srcWidth, srcHeight, dst.Owner, dstElement, dstMip, dstX, dstY); return; }
            Texture.WarnCopyUnderMipmapLimit("Graphics.CopyTexture", src.Owner);
            Texture.WarnCopyUnderMipmapLimit("Graphics.CopyTexture", dst.Owner);
            if (!CopyLevelsExist(src.GpuLayers, src.MipCount, srcElement, srcMip, dst.GpuLayers, dst.MipCount, dstElement, dstMip)) return;
            if (srcWidth < 0 || srcHeight < 0)
            {
                Debug.LogError($"Graphics.CopyTexture called with negative region size (width {srcWidth}, height {srcHeight}).");
                return;
            }
            if (!CopyRegionFits(src.Width, src.Height, srcMip, srcX, srcY, srcWidth, srcHeight, dst.Width, dst.Height, dstMip, dstX, dstY)) return;
            if (src.Handle == 0 || dst.Handle == 0) return;
            GfxStream.CopyTexture(src.Handle, srcElement, srcMip, new RectInt(srcX, srcY, srcWidth, srcHeight), dst.Handle, dstElement, dstMip, dstX, dstY);
        }

        public static bool ConvertTexture(GraphicsTexture src, GraphicsTexture dst) => ConvertTexture(src, 0, dst, 0);

        public static bool ConvertTexture(GraphicsTexture src, int srcElement, GraphicsTexture dst, int dstElement)
        {
            if (src == null) { Debug.LogError("Graphics.ConvertTexture called with null source texture"); return false; }
            if (dst == null) { Debug.LogError("Graphics.ConvertTexture called with null destination texture"); return false; }
            if (src.m_Ptr == IntPtr.Zero || dst.m_Ptr == IntPtr.Zero) return false;
            if (src.Owner != null && dst.Owner != null) return ConvertTexture(src.Owner, srcElement, dst.Owner, dstElement);
            Texture.WarnCopyUnderMipmapLimit("Graphics.ConvertTexture", src.Owner);
            Texture.WarnCopyUnderMipmapLimit("Graphics.ConvertTexture", dst.Owner);
            if (dst.IsRenderTarget)
            {
                Debug.LogError("Graphics.ConvertTexture called with a render target destination.  Please use Graphics.Blit instead.");
                return false;
            }
            bool face = src.Dimension == TextureDimension.Cube;
            if (!(face ? dst.Dimension == TextureDimension.Cube
                    : src.Dimension == TextureDimension.Tex2D && dst.Dimension is TextureDimension.Tex2D or TextureDimension.Tex2DArray
                        or TextureDimension.Cube or TextureDimension.CubeArray))
            {
                Debug.LogError($"Graphics.ConvertTexture called with unsupported source and destination texture types (src={(int)src.Dimension} dst={(int)dst.Dimension})");
                return false;
            }
            var format = dst.Format;
            if (!SystemInfo.IsFormatSupported(format, GraphicsFormatUsage.Render))
            {
                Debug.LogError($"Unsupported destination format in Graphics.ConvertTexture ({(int)format}). This is likely because the device does not support this format as a rendertarget format.");
                return false;
            }
            int layers = dst.GpuLayers;
            if (dstElement < 0 || dstElement >= layers)
            {
                Debug.LogError(InvalidDestinationElement(dstElement, layers));
                return true;
            }
            if (src.Handle == 0 || dst.Handle == 0) return false;
            var active = RenderTexture.SaveActive();
            var saved = GfxStream.Current;
            RenderTexture srcCopy = null;
            RenderTexture temporary = null;
            try
            {
                Texture blitSrc = src.Owner;
                if (face && blitSrc != null)
                {
                    var faceFormat = ConvertFaceFormat(blitSrc, out bool drawn);
                    if (faceFormat == GraphicsFormat.None)
                    {
                        Debug.LogError($"Unbound: Graphics.ConvertTexture cannot read the cubemap '{blitSrc.name}': the device renders into no format compatible with {blitSrc.graphicsFormat}.");
                        return false;
                    }
                    srcCopy = RenderTexture.GetTemporary(new RenderTextureDescriptor(src.Width, src.Height, faceFormat, 0));
                    srcCopy.filterMode = blitSrc.filterMode;
                    if (!drawn)
                        GfxStream.CopyTexture(src.Handle, 0, 0, new RectInt(0, 0, -1, -1), srcCopy.EnsureCreated(), 0, 0, 0, 0);
                    else if (!ReflectionProbe.DrawCubeFace(blitSrc, 0, srcCopy))
                    {
                        Debug.LogError($"Unbound: Graphics.ConvertTexture cannot read the cubemap '{blitSrc.name}' (Hidden/CubeCopy is missing).");
                        return false;
                    }
                    blitSrc = srcCopy;
                }
                else if (blitSrc == null)
                {
                    if (!SystemInfo.IsFormatSupported(src.Format, GraphicsFormatUsage.Render))
                    {
                        Stubs.Ignored("Graphics.ConvertTexture standalone non-renderable source",
                            $"converting from standalone GraphicsTexture format {src.Format} is not supported yet");
                        return false;
                    }
                    if (src.Width != dst.Width || src.Height != dst.Height)
                        Stubs.Ignored("Graphics.ConvertTexture standalone resize filtering",
                            "resizing a standalone GraphicsTexture in ConvertTexture uses Bilinear filtering; non-uniform resize filtering is unmeasured");
                    srcCopy = RenderTexture.GetTemporary(new RenderTextureDescriptor(src.Width, src.Height, src.Format, 0));
                    srcCopy.filterMode = FilterMode.Bilinear;
                    GfxStream.CopyTexture(src.Handle, 0, 0, new RectInt(0, 0, -1, -1), srcCopy.EnsureCreated(), 0, 0, 0, 0);
                    blitSrc = srcCopy;
                }
                bool alphaChannel = format == GraphicsFormatUtility.Texture2DAlpha8
                    && Compat.DeviceTextureReadback
                    && GraphicsDeviceProfile.Current.Alpha8Readback == Alpha8ReadbackMode.Alpha;
                temporary = RenderTexture.GetTemporary(new RenderTextureDescriptor(
                    dst.Width, dst.Height, alphaChannel ? GraphicsFormat.R8G8B8A8_UNorm : format, 0));
                Immediate.Blit(blitSrc, temporary, null, -1, Vector2.one, Vector2.zero);
                if (alphaChannel)
                    GfxStream.CopyTextureAlpha(temporary.EnsureCreated(), dst.Handle, dstElement);
                else
                    GfxStream.CopyTexture(temporary.EnsureCreated(), 0, 0, new RectInt(0, 0, -1, -1), dst.Handle, dstElement, 0, 0, 0);
                return true;
            }
            finally
            {
                GfxStream.Restore(saved);
                RenderTexture.RestoreActive(active);
                if (temporary != null) RenderTexture.ReleaseTemporary(temporary);
                if (srcCopy != null) RenderTexture.ReleaseTemporary(srcCopy);
            }
        }
    }

    public sealed partial class GL
    {
        public const int TRIANGLES = 4;
        public const int TRIANGLE_STRIP = 5;
        public const int QUADS = 7;
        public const int LINES = 1;
        public const int LINE_STRIP = 2;

        public static void Vertex3(float x, float y, float z) => Immediate.Vertex(new Vector3(x, y, z));
        public static void Vertex(Vector3 v) => Immediate.Vertex(v);
        public static void TexCoord3(float x, float y, float z) => Immediate.TexCoords[0] = new Vector4(x, y, z, 0f);
        public static void TexCoord(Vector3 v) => Immediate.TexCoords[0] = v;
        public static void TexCoord2(float x, float y) => Immediate.TexCoords[0] = new Vector4(x, y, 0f, 0f);
        public static void MultiTexCoord3(int unit, float x, float y, float z) { if (unit >= 0 && unit < 4) Immediate.TexCoords[unit] = new Vector4(x, y, z, 0f); }
        public static void MultiTexCoord(int unit, Vector3 v) { if (unit >= 0 && unit < 4) Immediate.TexCoords[unit] = v; }
        public static void MultiTexCoord2(int unit, float x, float y) { if (unit >= 0 && unit < 4) Immediate.TexCoords[unit] = new Vector4(x, y, 0f, 0f); }
        public static void Color(Color c) => Immediate.Color = c;
        public static void Begin(int mode) => Immediate.Begin(mode);
        public static void End() => Immediate.End();

        public static void Flush()
        {
            GfxStream.Flush();
            GraphicsFences.MarkSubmitted(synchronous: false);
        }
        [Unbound.EditorFaithful("a barrier for framebuffer fetch on tile GPUs: nothing to wait for on the Editor's OpenGLCore device")]
        public static void RenderTargetBarrier() { }
        [Unbound.EditorFaithful("no-op is equivalent: no native plugin shares the renderer's cached state")]
        public static void InvalidateState() { }
        /// <summary>A native plugin's rendering callback, in order with the rendering around it
        /// (<see cref="GfxStream.PluginEvent"/>).</summary>
        public static void IssuePluginEvent(IntPtr callback, int eventID)
        {
            if (callback == IntPtr.Zero) throw new ArgumentException("Null callback specified.", "callback");
            // Like every GL call, it finds the active render texture bound.
            Immediate.FlushGuiIfTargeting(Immediate.ActiveTargetHandle());
            Immediate.EnsureActiveTarget();
            GfxStream.PluginEvent(callback, eventID);
        }

        /// <summary>Every loaded plugin's <c>UnityRenderEvent</c> export.</summary>
        [global::System.@ObsoleteAttribute("IssuePluginEvent(eventID) is deprecated. Use IssuePluginEvent(callback, eventID) instead.", false)]
        public static void IssuePluginEvent(int eventID) => NativePlugins.IssueLegacyEvent(eventID);

        public static void PushMatrix() => Immediate.MatrixStack.Push((Immediate.Projection, Immediate.ModelView));
        public static void PopMatrix()
        {
            if (Immediate.MatrixStack.Count == 0) return;
            (Immediate.Projection, Immediate.ModelView) = Immediate.MatrixStack.Pop();
        }
        public static void LoadIdentity() => Immediate.ModelView = Matrix4x4.identity;
        public static void LoadOrtho()
        {
            Immediate.Projection = Immediate.Ortho;
            Immediate.ModelView = Matrix4x4.identity;
        }
        public static void LoadPixelMatrix()
        {
            var active = RenderTexture.ActiveTarget;
            if (active != null) LoadPixelMatrix(0f, active.width, 0f, active.height);
            else if (GraphicsTexture.ActiveStandalone is { } gt) LoadPixelMatrix(0f, gt.Width, 0f, gt.Height);
            else LoadPixelMatrix(0f, Screen.width, 0f, Screen.height);
        }
        public static void LoadPixelMatrix(float left, float right, float bottom, float top)
        {
            Immediate.Projection = Matrix4x4.Ortho(left, right, bottom, top, -1f, 100f);
            Immediate.ModelView = Matrix4x4.identity;
        }
        public static void LoadProjectionMatrix(Matrix4x4 mat) => Immediate.Projection = mat;
        public static void MultMatrix(Matrix4x4 m) => Immediate.ModelView = Immediate.ModelView * m;

        public static Matrix4x4 modelview
        {
            get => Immediate.ModelView;
            set => Immediate.ModelView = value;
        }

        /// <summary>The projection as the run's device draws with it (OpenGL Core: the projection;
        /// Vulkan: reversed depth from 0 to 1, y flipped into render textures). Unbound's renderer
        /// takes the API's projections and applies the same itself.</summary>
        public static Matrix4x4 GetGPUProjectionMatrix(Matrix4x4 proj, bool renderIntoTexture) =>
            Unbound.Runtime.GraphicsDeviceProfile.Current.GpuProjection(proj, renderIntoTexture);

        public static void Clear(bool clearDepth, bool clearColor, Color backgroundColor, [Internal.DefaultValue("1.0f")] float depth)
        {
            Immediate.FlushGuiIfTargeting(Immediate.ActiveTargetHandle());
            Immediate.EnsureActiveTarget();
            byte flags = (byte)((clearColor ? GfxStream.ClearColor : 0) | (clearDepth ? GfxStream.ClearDepth | GfxStream.ClearStencil : 0));
            if (flags != 0) GfxStream.Clear(flags, backgroundColor, depth);
        }

        public static void Clear(bool clearDepth, bool clearColor, Color backgroundColor) => Clear(clearDepth, clearColor, backgroundColor, 1f);

        public static void Viewport(Rect pixelRect)
        {
            Immediate.EnsureActiveTarget();
            GfxStream.Viewport(pixelRect);
        }

        public static void ClearWithSkybox(bool clearDepth, Camera camera) => Clear(clearDepth, true, camera != null ? camera.backgroundColor : UnityEngine.Color.black);

        /// <summary>Triangles drawn after it draw as their edges (measured:
        /// tests/projects/builtinfx wireframe).</summary>
        public static bool wireframe
        {
            get => s_Wireframe;
            set
            {
                s_Wireframe = value;
                GfxStream.SetGlFlag(GfxStream.CameraWireframe, value);
            }
        }

        /// <summary>Whether draws into sRGB render textures convert the colors (on, the default);
        /// off, the shader's output is stored as it is (measured: tests/projects/builtinfx).</summary>
        public static bool sRGBWrite
        {
            get => s_SrgbWrite;
            set
            {
                s_SrgbWrite = value;
                bool noSrgb = !value;
                bool previous = GfxStream.SetGlFlag(GfxStream.CameraNoSrgbWrite, noSrgb);
                bool rebind = previous != noSrgb &&
                    QualitySettings.activeColorSpace == ColorSpace.Linear;
                // The OpenGL Core window framebuffer also honors explicit sRGB writes in Gamma
                // projects (tests/projects/textureformats). Ordinary Gamma render textures do not.
                if (QualitySettings.activeColorSpace == ColorSpace.Gamma && Compat.RenderingMeasured &&
                    SystemInfo.graphicsDeviceType == GraphicsDeviceType.OpenGLCore)
                {
                    bool priorFramebuffer = GfxStream.SetGlFlag(GfxStream.CameraGammaFramebufferSrgb, value);
                    rebind |= priorFramebuffer != value && GfxStream.Current.Color == 0;
                }
                if (rebind) GfxStream.RebindTarget();
            }
        }

        /// <summary>Draws after it cull the other faces (mirror cameras); it stays set across
        /// cameras until set back (measured: tests/projects/builtinfx cmd_invert_*).</summary>
        public static bool invertCulling
        {
            get => s_InvertCulling;
            set
            {
                s_InvertCulling = value;
                GfxStream.SetGlFlag(GfxStream.CameraInvertCulling, value);
            }
        }

        static bool s_Wireframe, s_SrgbWrite = true, s_InvertCulling;
    }
}
