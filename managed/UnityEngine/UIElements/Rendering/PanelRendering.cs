using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.UIElements;

namespace Unbound.UIElements
{
    /// <summary>
    /// Draws runtime panels with Unity's UI shader (Hidden/Internal-UIRDefault, compiled from the
    /// install's UnityUIE.cginc): screen panels over the scene among the overlay canvases by
    /// sorting order, panels with a target texture into it (cleared as their settings say).
    /// </summary>
    internal static partial class PanelRendering
    {
        static bool s_Installed;
        static Material s_Material, s_GammaMaterial;
        static bool s_ShaderMissing;
        static readonly Dictionary<BaseVisualElementPanel, PanelGpu> s_Gpu = new Dictionary<BaseVisualElementPanel, PanelGpu>();
        static readonly UaPainter s_Painter = new UaPainter();
        static readonly Dictionary<int, object> s_Properties = new Dictionary<int, object>();
        static readonly int[] s_TextureIds = new int[UaPainter.TextureSlots];
        static readonly int s_TextureInfoId = Shader.PropertyToID("_TextureInfo");
        static readonly int s_ShaderInfoId = Shader.PropertyToID("_ShaderInfoTex");
        static readonly int s_GradientSettingsId = Shader.PropertyToID("_GradientSettingsTex");
        static bool s_IntoCurrentTarget;
        static (int Start, int Count)[] s_BatchRanges = Array.Empty<(int, int)>();

        internal static int s_PaintCount;
        internal static int s_MeshUploadCount;
        internal static int s_ShaderInfoUploadCount;

        internal struct TrackedTexture
        {
            internal Texture Texture;
            internal int Width, Height;
            internal bool IsAtlasEntry;
        }

        internal struct TrackedVectorImage
        {
            internal VectorImage Image;
            internal Texture2D Atlas;
            internal int SettingsCount;
            internal int Version;
        }

        internal sealed class PanelGpu
        {
            internal Mesh Mesh;
            internal Texture2D ShaderInfo;
            internal Color[] ShaderInfoPixels;
            internal int ShaderInfoOpacityCount;
            internal int ShaderInfoTextCount;
            /// <summary>UIR's gradient settings atlas (three texels per row), made on first use.</summary>
            internal Texture2D GradientSettings;
            internal Color32[] GradientPixels;

            internal bool HasCachedPaint;
            internal uint CachedVersion;
            internal int CachedWidth, CachedHeight;
            internal float CachedPixelsPerPoint;
            internal float CachedReferenceSpritePpu;
            internal ColorSpace CachedColorSpace;
            internal bool CachedDynamicAtlasEnabled;
            internal bool CachedRetainedStencil;
            internal UaDynamicAtlas CachedAtlas;
            internal int CachedAtlasGeneration;
            internal bool UsesStencil;
            internal readonly List<UaPainter.Batch> Batches = new List<UaPainter.Batch>();
            internal int BatchCount;
            internal readonly List<TrackedTexture> TrackedTextures = new List<TrackedTexture>();
            internal readonly List<TrackedVectorImage> TrackedVectorImages = new List<TrackedVectorImage>();

            internal void ClearTracked()
            {
                for (int i = 0; i < Batches.Count; i++) Batches[i].Reset();
                BatchCount = 0;
                TrackedTextures.Clear();
                TrackedVectorImages.Clear();
                HasCachedPaint = false;
                CachedAtlas = null;
            }
        }

        static PanelRendering()
        {
            for (int i = 0; i < UaPainter.TextureSlots; i++) s_TextureIds[i] = Shader.PropertyToID("_Texture" + i);
        }

        internal static void InstallFrameHook()
        {
            if (s_Installed) return;
            s_Installed = true;
            FrameBuilder.OverlayPanels = new OverlayPanels();
            // Unity repaints panels after the frame's scripts and renders those with a target
            // texture before the cameras (which may show the texture).
            PlayerLoopDriver.Register(typeof(UnityEngine.PlayerLoop.PostLateUpdate.PlayerEmitCanvasGeometry), () =>
            {
                UIElementsRuntimeUtility.RepaintPanels(false);
                UIElementsRuntimeUtility.RenderOffscreenPanels();
            });
        }

        internal static void Render(BaseRuntimePanel panel)
        {
            try
            {
                RenderPanel(panel);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        static Material MaterialFor(bool forceGamma)
        {
            if (s_Material == null && !s_ShaderMissing)
            {
                var shader = Shader.Find("Hidden/Internal-UIRDefault");
                if (shader == null)
                {
                    s_ShaderMissing = true;
                    Debug.LogError("UI Toolkit: Unity's UI shader Hidden/Internal-UIRDefault is not available; panels are not drawn.");
                    return null;
                }
                using (ObjectRegistry.AsAssets())
                {
                    s_Material = new Material(shader) { name = "UIR Default" };
                    s_GammaMaterial = new Material(shader) { name = "UIR Default (force gamma)" };
                }
                s_Material.IsPersistentAsset = true;
                s_GammaMaterial.IsPersistentAsset = true;
                s_GammaMaterial.EnableKeyword("UIE_FORCE_GAMMA");
            }
            return forceGamma ? s_GammaMaterial : s_Material;
        }

        static readonly Dictionary<(bool, UaPainter.StencilKind, int), Material> s_Masked = new Dictionary<(bool, UaPainter.StencilKind, int), Material>();
        static Shader s_MaskedShader;
        static bool s_MaskedMissing;

        /// <summary>The material drawing a batch of a panel with stencil masks: the stencil state
        /// Unity's renderer sets (test equal to the mask depth; masks increment it where they
        /// cover, and decrement it again after their content, drawing no color).</summary>
        static Material MaskedMaterial(bool forceGamma, UaPainter.StencilKind kind, int reference)
        {
            if (s_Masked.TryGetValue((forceGamma, kind, reference), out var m)) return m;
            if (s_MaskedShader == null && !s_MaskedMissing)
            {
                s_MaskedShader = BuiltinShaders.Internal("Hidden/Unbound/Masked/Hidden/Internal-UIRDefault");
                if (s_MaskedShader == null)
                {
                    s_MaskedMissing = true;
                    Debug.LogError("UI Toolkit: the stencil variant of Hidden/Internal-UIRDefault is not available; rounded clipping is not applied.");
                }
            }
            if (s_MaskedShader == null) return null;
            using (ObjectRegistry.AsAssets()) m = new Material(s_MaskedShader) { name = $"UIR Default ({kind} {reference})" };
            m.IsPersistentAsset = true;
            if (forceGamma) m.EnableKeyword("UIE_FORCE_GAMMA");
            m.SetFloat("_UIRStencilRef", reference);
            m.SetFloat("_UIRStencilComp", (float)UnityEngine.Rendering.CompareFunction.Equal);
            m.SetFloat("_UIRStencilPass", kind switch
            {
                UaPainter.StencilKind.PushMask => (float)UnityEngine.Rendering.StencilOp.IncrementSaturate,
                UaPainter.StencilKind.PopMask => (float)UnityEngine.Rendering.StencilOp.DecrementSaturate,
                _ => (float)UnityEngine.Rendering.StencilOp.Keep,
            });
            m.SetFloat("_UIRColorMask", kind == UaPainter.StencilKind.Draw ? 15f : 0f);
            s_Masked[(forceGamma, kind, reference)] = m;
            return m;
        }

        internal static PanelGpu PreparePanel(BaseRuntimePanel panel, int width, int height, out UaDynamicAtlas atlas)
        {
            if (!s_Gpu.TryGetValue(panel, out var gpu))
            {
                gpu = new PanelGpu();
                s_Gpu[panel] = gpu;
                ReleaseDisposed();
            }

            atlas = null;
            bool dynamicAtlasEnabled = Compat.DynamicPanelAtlasMeasured;
            if (dynamicAtlasEnabled)
            {
                atlas = panel.uaAtlas ??= new UaDynamicAtlas(panel);
                atlas.Configure((panel.ownerObject as PanelSettings)?.dynamicAtlasSettings ?? UaDynamicAtlas.DefaultSettings);
            }

            if (CanReusePainted(panel, gpu, width, height, dynamicAtlasEnabled, atlas))
            {
                atlas?.Commit();
                return gpu;
            }

            gpu.HasCachedPaint = false;
            s_PaintCount++;
            s_Painter.Paint(panel, height);
            atlas = s_Painter.Atlas;
            atlas?.Commit();
            UploadMesh(gpu);
            UploadShaderInfo(gpu);
            UploadGradientSettings(gpu);
            CachePaintedState(gpu, s_Painter, panel, width, height, dynamicAtlasEnabled, atlas);
            return gpu;
        }

        static bool CanReusePainted(BaseRuntimePanel panel, PanelGpu gpu, int width, int height, bool dynamicAtlasEnabled, UaDynamicAtlas atlas)
        {
            if (!gpu.HasCachedPaint) return false;
            if (gpu.CachedVersion != panel.uaVersion) return false;
            if (gpu.CachedWidth != width || gpu.CachedHeight != height) return false;
            if (gpu.CachedPixelsPerPoint != panel.scaledPixelsPerPoint) return false;
            if (gpu.CachedReferenceSpritePpu != panel.referenceSpritePixelsPerUnit) return false;
            if (gpu.CachedColorSpace != QualitySettings.activeColorSpace) return false;
            if (gpu.CachedDynamicAtlasEnabled != dynamicAtlasEnabled) return false;
            if (gpu.CachedRetainedStencil != Compat.RetainedStencilShapesMeasured) return false;
            if (!ReferenceEquals(gpu.CachedAtlas, atlas) || gpu.CachedAtlasGeneration != (atlas?.Generation ?? 0)) return false;

            var textures = gpu.TrackedTextures;
            for (int i = 0; i < textures.Count; i++)
            {
                var t = textures[i];
                if (t.Texture == null) return false;
                if (!t.IsAtlasEntry && (t.Texture.width != t.Width || t.Texture.height != t.Height)) return false;
            }
            var vectors = gpu.TrackedVectorImages;
            for (int i = 0; i < vectors.Count; i++)
            {
                var v = vectors[i];
                if (v.Image == null) return false;
                if (!ReferenceEquals(v.Image.atlas, v.Atlas) || (v.Image.settings?.Length ?? 0) != v.SettingsCount || v.Image.version != v.Version)
                    return false;
            }
            return true;
        }

        static void CachePaintedState(PanelGpu gpu, UaPainter painter, BaseRuntimePanel panel, int width, int height, bool dynamicAtlasEnabled, UaDynamicAtlas atlas)
        {
            int count = painter.Batches.Count;
            while (gpu.Batches.Count < count) gpu.Batches.Add(new UaPainter.Batch());
            for (int i = 0; i < count; i++) gpu.Batches[i].CopyFrom(painter.Batches[i]);
            for (int i = count; i < gpu.BatchCount; i++) gpu.Batches[i].Reset();
            gpu.BatchCount = count;
            gpu.UsesStencil = painter.UsesStencil;

            gpu.TrackedTextures.Clear();
            var sampled = painter.SampledTextures;
            for (int i = 0; i < sampled.Count; i++)
            {
                var s = sampled[i];
                if (s.Texture == null) continue;
                gpu.TrackedTextures.Add(new TrackedTexture
                {
                    Texture = s.Texture,
                    Width = s.Texture.width,
                    Height = s.Texture.height,
                    IsAtlasEntry = s.IsAtlasEntry,
                });
            }

            gpu.TrackedVectorImages.Clear();
            var gradients = painter.GradientImages;
            for (int i = 0; i < gradients.Count; i++)
            {
                var img = gradients[i];
                if (img == null) continue;
                gpu.TrackedVectorImages.Add(new TrackedVectorImage
                {
                    Image = img,
                    Atlas = img.atlas,
                    SettingsCount = img.settings?.Length ?? 0,
                    Version = img.version,
                });
            }

            gpu.CachedVersion = panel.uaVersion;
            gpu.CachedWidth = width;
            gpu.CachedHeight = height;
            gpu.CachedPixelsPerPoint = panel.scaledPixelsPerPoint;
            gpu.CachedReferenceSpritePpu = panel.referenceSpritePixelsPerUnit;
            gpu.CachedColorSpace = QualitySettings.activeColorSpace;
            gpu.CachedDynamicAtlasEnabled = dynamicAtlasEnabled;
            gpu.CachedRetainedStencil = Compat.RetainedStencilShapesMeasured;
            gpu.CachedAtlas = atlas;
            gpu.CachedAtlasGeneration = atlas?.Generation ?? 0;
            gpu.HasCachedPaint = true;
        }

        static void RenderPanel(BaseRuntimePanel panel)
        {
            if (panel.disposed || panel.drawsInCameras) return;
            var material = MaterialFor(panel.uaForceGamma);
            if (material == null) return;
            var rt = panel.targetTexture;
            int width = rt != null ? rt.width : Screen.width;
            int height = rt != null ? rt.height : Screen.height;

            var gpu = PreparePanel(panel, width, height, out var atlas);

            var saved = GfxStream.Current;
            ulong target = rt != null ? rt.EnsureCreated() : (s_IntoCurrentTarget ? saved.Color : 0);
            bool isolateCamera = Compat.CameraSetupCurrentMeasured && rt != null;
            var savedCamera = isolateCamera ? Camera.current : null;
            var savedActive = isolateCamera ? RenderTexture.SaveActive() : default;
            if (isolateCamera)
            {
                Camera.Internal_SetCurrent(null);
                RenderTexture.SetActiveQuietly(rt);
            }
            Exception immediateException = null;
            try
            {
                if (rt != null || !s_IntoCurrentTarget) GfxStream.SetTarget(target);
                GfxStream.Viewport(new Rect(0, 0, width, height));
                var clear = panel.uaClear;
                byte flags = 0;
                if (clear.clearColor) flags |= GfxStream.ClearColor;
                if (clear.clearDepthStencil) flags |= GfxStream.ClearDepth | GfxStream.ClearStencil;
                if (flags != 0) GfxStream.Clear(flags, clear.color);
                GfxStream.Camera(Matrix4x4.identity, Matrix4x4.Ortho(0f, width, height, 0f, -0.001f, 1.001f));
                if (gpu.BatchCount > 0)
                {
                    ulong mesh = gpu.Mesh != null ? gpu.Mesh.Sync() : 0;
                    ulong materialHandle = material.Sync();
                    bool forceGamma = panel.uaForceGamma;
                    float ppp = panel.scaledPixelsPerPoint;
                    var model = Matrix4x4.Scale(new Vector3(ppp, ppp, 1f));
                    for (int i = 0; i < gpu.BatchCount; i++)
                    {
                        var batch = gpu.Batches[i];
                        if (batch.Immediate != null)
                        {
                            if (immediateException == null) RunImmediate(batch, rt, width, height, ppp, ref immediateException);
                            continue;
                        }
                        if (batch.IndexCount == 0) continue;
                        BatchProperties(batch, gpu.ShaderInfo, gpu.GradientSettings, atlas);
                        Rect? scissor = batch.Scissor.HasValue
                            ? new Rect(batch.Scissor.Value.x, batch.Scissor.Value.y, batch.Scissor.Value.width, batch.Scissor.Value.height)
                            : (Rect?)null;
                        ulong handle = materialHandle;
                        if (gpu.UsesStencil)
                        {
                            var masked = MaskedMaterial(forceGamma, batch.Stencil, batch.StencilRef);
                            if (masked != null) handle = masked.Sync();
                        }
                        GfxStream.Draw(mesh, i, handle, 0, model, Color.white, 0, scissor, s_Properties);
                    }
                }
            }
            finally
            {
                if (isolateCamera)
                {
                    Camera.RestoreCurrentAfterPanel(savedCamera);
                    RenderTexture.RestoreActive(savedActive);
                }
                GfxStream.Restore(saved);
            }
            // The first exception of an ImmediateRepaint, once the panel is drawn.
            if (immediateException != null)
            {
                if (GUIUtility.IsExitGUIException(immediateException)) throw immediateException;
                throw new ImmediateModeException(immediateException);
            }
        }

        /// <summary>An ImmediateModeElement's callback among the panel's draws, as UIR runs it: not
        /// at all when culling and the element's bounds miss the target; else with GL's projection
        /// the panel's (in points), GL's modelview the element's world transform, the active render
        /// texture the panel's target and drawing scissored to the element's clip, which are all put
        /// back afterwards with the current camera. An exception is kept for after the panel.</summary>
        static void RunImmediate(UaPainter.Batch batch, RenderTexture target, int width, int height, float pixelsPerPoint, ref Exception exception)
        {
            var owner = batch.ImmediateOwner;
            if (batch.ImmediateCull && !UaPainter.PointsToPixels(owner.worldBound, pixelsPerPoint, height).Overlaps(new RectInt(0, 0, width, height))) return;
            var stream = GfxStream.Current;
            var projection = Immediate.Projection;
            var modelView = Immediate.ModelView;
            var camera = Camera.current;
            var active = RenderTexture.SaveActive();
            if (target != null) RenderTexture.active = target;
            Immediate.Projection = Matrix4x4.Ortho(0f, width, height, 0f, -0.001f, 1.001f) * Matrix4x4.Scale(new Vector3(pixelsPerPoint, pixelsPerPoint, 1f));
            Immediate.ModelView = owner.worldTransform;
            if (batch.ImmediateScissor is RectInt scissor) GfxStream.Scissor(new Rect(scissor.x, scissor.y, scissor.width, scissor.height));
            try
            {
                batch.Immediate();
            }
            catch (Exception e)
            {
                exception = e;
            }
            Camera.Internal_SetCurrent(camera);
            RenderTexture.RestoreActive(active);
            Immediate.ModelView = modelView;
            Immediate.Projection = projection;
            GfxStream.Restore(stream);
        }

        static readonly List<BaseVisualElementPanel> s_Disposed = new List<BaseVisualElementPanel>();

        /// <summary>Frees the cached GPU resources of a disposed panel immediately.</summary>
        internal static void Release(BaseVisualElementPanel panel)
        {
            if (panel == null) return;
            if (s_Gpu.TryGetValue(panel, out var gpu))
            {
                s_Gpu.Remove(panel);
                DisposeGpu(gpu);
            }
            if (s_Gpu.Count == 0 || (panel.uaAtlas != null && ReferenceEquals(s_Painter.Atlas, panel.uaAtlas)))
                s_Painter.ClearTransientReferences();
        }

        /// <summary>Releases disposed panels and transient painter references across a domain reload.</summary>
        internal static void ClearDomainState()
        {
            ReleaseDisposed();
            s_Disposed.Clear();
            s_Painter.ClearTransientReferences();
        }

        /// <summary>Frees the meshes and textures of panels disposed since.</summary>
        static void ReleaseDisposed()
        {
            s_Disposed.Clear();
            foreach (var p in s_Gpu.Keys)
                if (p.disposed) s_Disposed.Add(p);
            foreach (var p in s_Disposed)
            {
                var gpu = s_Gpu[p];
                s_Gpu.Remove(p);
                DisposeGpu(gpu);
            }
        }

        static void DisposeGpu(PanelGpu gpu)
        {
            gpu.ClearTracked();
            if (gpu.Mesh != null) UnityEngine.Object.Destroy(gpu.Mesh);
            if (gpu.ShaderInfo != null) UnityEngine.Object.Destroy(gpu.ShaderInfo);
            if (gpu.GradientSettings != null) UnityEngine.Object.Destroy(gpu.GradientSettings);
        }

        static void UploadMesh(PanelGpu gpu)
        {
            var p = s_Painter;
            int batchCount = p.Batches.Count;
            if (p.Positions.Count == 0 && batchCount == 0 && gpu.Mesh == null) return;
            if (gpu.Mesh == null)
            {
                using (ObjectRegistry.AsAssets()) gpu.Mesh = new Mesh { name = "UI Toolkit panel" };
                gpu.Mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
                gpu.Mesh.MarkDynamic();
            }
            if (s_BatchRanges.Length < batchCount) s_BatchRanges = new (int, int)[Math.Max(batchCount, Math.Max(8, s_BatchRanges.Length * 2))];
            for (int i = 0; i < batchCount; i++)
            {
                var b = p.Batches[i];
                s_BatchRanges[i] = (b.IndexStart, b.IndexCount);
            }
            s_MeshUploadCount++;
            gpu.Mesh.WriteStreamedPanel(p.Positions, p.Colors, p.Uvs, p.Indices, batchCount, s_BatchRanges.AsSpan(0, batchCount));
        }

        static void UploadShaderInfo(PanelGpu gpu)
        {
            var p = s_Painter;
            if (p.Positions.Count == 0 && gpu.ShaderInfo == null) return;
            int pages = Math.Max(UaShaderInfo.OpacityPage(Math.Max(0, p.Opacities.Count - 1)), UaShaderInfo.TextPage(Math.Max(0, p.TextSettings.Count - 1))) + 1;
            int width = pages * UaShaderInfo.PageWidth, height = UaShaderInfo.TextureHeight;
            bool changed = false;
            bool fullUpload = false;
            if (gpu.ShaderInfo == null || gpu.ShaderInfo.width != width)
            {
                if (gpu.ShaderInfo != null) UnityEngine.Object.Destroy(gpu.ShaderInfo);
                using (ObjectRegistry.AsAssets())
                    gpu.ShaderInfo = new Texture2D(width, height, TextureFormat.RGBAFloat, false) { name = "UIR shader info", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
                gpu.ShaderInfoPixels = new Color[width * height];
                gpu.ShaderInfoOpacityCount = 0;
                gpu.ShaderInfoTextCount = 0;
                changed = true;
                fullUpload = true;
            }
            var pixels = gpu.ShaderInfoPixels;
            var shaderInfo = gpu.ShaderInfo;
            void Set(int x, int y, Color c)
            {
                ref var texel = ref pixels[y * width + x];
                if (texel.r == c.r && texel.g == c.g && texel.b == c.b && texel.a == c.a) return;
                texel = c;
                if (!fullUpload) shaderInfo.SetPixel(x, y, c);
                changed = true;
            }
            // The one transform (identity: vertices are in panel space) and the infinite clip rect.
            Set(UaShaderInfo.TransformPage * UaShaderInfo.PageWidth, 0, new Color(1, 0, 0, 0));
            Set(UaShaderInfo.TransformPage * UaShaderInfo.PageWidth, 1, new Color(0, 1, 0, 0));
            Set(UaShaderInfo.TransformPage * UaShaderInfo.PageWidth, 2, new Color(0, 0, 1, 0));
            Set(UaShaderInfo.ClipPage * UaShaderInfo.PageWidth, 0, new Color(0, 0, 0, 0));
            for (int id = 0; id < p.Opacities.Count; id++)
            {
                var (x, y) = UaShaderInfo.Texel(UaShaderInfo.OpacityPage(id), UaShaderInfo.InPage(id), 1);
                Set(x, y, new Color(1, 1, 1, p.Opacities[id]));
            }
            for (int id = p.Opacities.Count; id < gpu.ShaderInfoOpacityCount; id++)
            {
                var (x, y) = UaShaderInfo.Texel(UaShaderInfo.OpacityPage(id), UaShaderInfo.InPage(id), 1);
                Set(x, y, default);
            }
            gpu.ShaderInfoOpacityCount = p.Opacities.Count;
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            for (int id = 0; id < p.TextSettings.Count; id++)
            {
                var s = p.TextSettings[id];
                var (x, y) = UaShaderInfo.Texel(UaShaderInfo.TextPage(id), UaShaderInfo.InPage(id), 4);
                Set(x, y, linear ? s.faceColor.linear : s.faceColor);
                Set(x, y + 1, linear ? s.outlineColor.linear : s.outlineColor);
                Set(x, y + 2, linear ? s.underlayColor.linear : s.underlayColor);
                Set(x, y + 3, new Color(-s.underlayOffset.x, s.underlayOffset.y, s.underlaySoftness, s.outlineWidth));
            }
            for (int id = p.TextSettings.Count; id < gpu.ShaderInfoTextCount; id++)
            {
                var (x, y) = UaShaderInfo.Texel(UaShaderInfo.TextPage(id), UaShaderInfo.InPage(id), 4);
                Set(x, y, default);
                Set(x, y + 1, default);
                Set(x, y + 2, default);
                Set(x, y + 3, default);
            }
            gpu.ShaderInfoTextCount = p.TextSettings.Count;
            if (!changed) return;
            s_ShaderInfoUploadCount++;
            if (fullUpload) shaderInfo.SetPixels(pixels);
            shaderInfo.Apply(false, false);
        }

        /// <summary>Writes the gradient settings rows of this frame's vector images (UIR's
        /// GradientSettingsAtlas.Write): texel 0 the type, address mode and radial focus, texels 1 and 2 the gradient's
        /// position and size less one in its atlas, as base-255 pairs.</summary>
        static void UploadGradientSettings(PanelGpu gpu)
        {
            var p = s_Painter;
            if (p.GradientRowCount == 0) return;
            const int width = 3, height = UaPainter.GradientSettingsRows;
            if (gpu.GradientSettings == null)
            {
                using (ObjectRegistry.AsAssets())
                    gpu.GradientSettings = new Texture2D(width, height, TextureFormat.ARGB32, false, true) { name = "GradientSettings", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
                gpu.GradientPixels = new Color32[width * height];
                for (int i = 0; i < gpu.GradientPixels.Length; i++) gpu.GradientPixels[i] = new Color32(0, 0, 0, 255);
            }
            var pixels = gpu.GradientPixels;
            bool changed = false;
            void Set(int x, int y, Color32 c)
            {
                ref var texel = ref pixels[y * width + x];
                if (texel.r == c.r && texel.g == c.g && texel.b == c.b && texel.a == c.a) return;
                texel = c;
                changed = true;
            }
            static byte Unit(float f) => (byte)(f * 255f + 0.5f);
            static Color32 Pair(int a, int b) => new Color32((byte)(a / 255), (byte)(a - a / 255 * 255), (byte)(b / 255), (byte)(b - b / 255 * 255));
            int row = 0;
            foreach (var image in p.GradientImages)
            {
                var atlasLocation = p.Atlas?.Location(image.atlas) ?? default;
                foreach (var setting in image.settings ?? Array.Empty<GradientSettings>())
                {
                    if (setting.gradientType == GradientType.Radial)
                    {
                        var focus = (setting.radialFocus + Vector2.one) / 2f;
                        Set(0, row, new Color32(1, Unit((float)setting.addressMode / 255f), Unit(focus.x), Unit(1f - focus.y)));
                    }
                    else
                    {
                        Set(0, row, new Color32(0, Unit((float)setting.addressMode / 255f), 0, 0));
                    }
                    var location = setting.location;
                    location.x += atlasLocation.x; location.y += atlasLocation.y;
                    Set(1, row, Pair(location.x, location.y));
                    Set(2, row, Pair(location.width - 1, location.height - 1));
                    row++;
                }
            }
            if (!changed) return;
            gpu.GradientSettings.SetPixels32(pixels);
            gpu.GradientSettings.Apply(false, false);
        }

        static readonly Vector4[] s_TextureInfo = new Vector4[UaPainter.TextureSlots * 2];

        static void BatchProperties(UaPainter.Batch batch, Texture2D shaderInfo, Texture2D gradientSettings, UaDynamicAtlas atlas)
        {
            s_Properties.Clear();
            for (int i = 0; i < UaPainter.TextureSlots; i++)
            {
                var t = i < batch.TextureCount ? batch.Textures[i] : null;
                if (atlas != null) t = atlas.Resolve(t);
                s_Properties[s_TextureIds[i]] = t != null ? t : Texture2D.whiteTexture;
                if (t != null)
                {
                    float w = t.width, h = t.height;
                    s_TextureInfo[i * 2] = new Vector4(batch.Ids[i], 1f / w, 1f / h, batch.SdfScales[i]);
                    s_TextureInfo[i * 2 + 1] = new Vector4(w, h, batch.Sharpness[i], 0f);
                }
                else
                {
                    s_TextureInfo[i * 2] = new Vector4(-1f, 0f, 0f, 0f);
                    s_TextureInfo[i * 2 + 1] = Vector4.zero;
                }
            }
            s_Properties[s_TextureInfoId] = s_TextureInfo;
            s_Properties[s_ShaderInfoId] = shaderInfo;
            s_Properties[s_GradientSettingsId] = gradientSettings != null ? gradientSettings : Texture2D.blackTexture;
        }

        static readonly List<Panel> s_SyncScratch = new List<Panel>();
        static bool s_SyncingScreenLayout;

        /// <summary>Re-applies <see cref="PanelSettings"/> and validates layout for screen-space
        /// runtime panels so their scale and root bounds match the current <see cref="Screen.width"/>
        /// and <see cref="Screen.height"/> (e.g. offscreen Game View captures or Edit Game View).</summary>
        internal static void SyncScreenPanelsLayout()
        {
            if (s_SyncingScreenLayout) return;
            s_SyncingScreenLayout = true;
            try
            {
                // Up to two passes: a GeometryChangedEvent listener may swap UIDocument.panelSettings
                // during pass 1, attaching another screen panel that also needs layout at the new size.
                for (int pass = 0; pass < 2; pass++)
                {
                    var sorted = UIElementsRuntimeUtility.GetSortedPlayerPanels();
                    if (sorted.Count == 0) break;
                    s_SyncScratch.Clear();
                    s_SyncScratch.AddRange(sorted);
                    int countBefore = sorted.Count;
                    for (int i = 0; i < s_SyncScratch.Count; i++)
                    {
                        if (s_SyncScratch[i] is not BaseRuntimePanel panel || panel.disposed || panel.drawsInCameras || panel.targetTexture != null)
                            continue;
                        if (panel.ownerObject is PanelSettings settings)
                            settings.ApplyPanelSettings();
                        panel.ValidateLayout();
                    }
                    var after = UIElementsRuntimeUtility.GetSortedPlayerPanels();
                    bool needsSecondPass = after.Count != countBefore;
                    if (!needsSecondPass)
                    {
                        for (int i = 0; i < after.Count; i++)
                        {
                            if (!ReferenceEquals(after[i], s_SyncScratch[i]))
                            {
                                needsSecondPass = true;
                                break;
                            }
                            if (after[i] is BaseRuntimePanel p && !p.disposed && !p.drawsInCameras
                                && p.targetTexture == null && p.visualTree.yogaNode.IsDirty)
                            {
                                needsSecondPass = true;
                                break;
                            }
                        }
                    }
                    if (!needsSecondPass) break;
                }
            }
            finally
            {
                s_SyncScratch.Clear();
                s_SyncingScreenLayout = false;
            }
        }

        /// <summary>Screen panels among the overlay canvases (Unity's Canvas.externRenderOverlaysBefore):
        /// before a canvas, the panels of a lower sorting order not drawn yet.</summary>
        sealed class OverlayPanels : FrameBuilder.IOverlayPanels
        {
            int m_Next = -1;

            public bool Any
            {
                get
                {
                    foreach (var p in UIElementsRuntimeUtility.GetSortedPlayerPanels())
                        if (p is BaseRuntimePanel r && r.targetTexture == null && !r.drawsInCameras && !r.disposed) return true;
                    return false;
                }
            }

            public void Begin() => m_Next = 0;

            public void SyncScreenLayout() => SyncScreenPanelsLayout();

            public void RenderBefore(float maxPriority, bool intoCurrentTarget)
            {
                if (m_Next < 0) return;
                var panels = UIElementsRuntimeUtility.GetSortedPlayerPanels();
                while (m_Next < panels.Count)
                {
                    if (panels[m_Next] is BaseRuntimePanel panel)
                    {
                        if (panel.sortingPriority >= maxPriority) break;
                        if (panel.targetDisplay == 0 && !panel.drawsInCameras && panel.targetTexture == null && !panel.disposed)
                        {
                            s_IntoCurrentTarget = intoCurrentTarget;
                            try
                            {
                                panel.Render();
                            }
                            finally
                            {
                                s_IntoCurrentTarget = false;
                            }
                        }
                    }
                    m_Next++;
                }
                if (maxPriority == float.MaxValue) m_Next = -1;
            }
        }
    }

    /// <summary>Where UIR's shader reads per-vertex data (UnityUIE.cginc): pages of 32×8 texels;
    /// the transform page, the clip rect page, then opacity and text settings pages in turn, 256
    /// entries each.</summary>
    internal static class UaShaderInfo
    {
        internal const int PageWidth = 32, PageHeight = 8, TextureHeight = 32;
        internal const int TransformPage = 0, ClipPage = 1;

        internal static int OpacityPage(int id) => 2 + 2 * (id / 256);
        internal static int TextPage(int id) => 3 + 2 * (id / 256);
        internal static int InPage(int id) => id % 256;

        /// <summary>The texel of entry <paramref name="id"/> of a page whose entries take
        /// <paramref name="stride"/> rows (uie_decode_shader_info_texel_pos).</summary>
        internal static (int X, int Y) Texel(int page, int id, int stride) =>
            (page * PageWidth + id % PageWidth, id / PageWidth * stride);
    }
}
