using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace Unbound.Runtime
{
    // The built-in pipeline's camera textures besides the depth texture (FrameBuilder.Shadows.cs):
    // depth and normals with Unity's replacement shader, motion vectors with Unity's motion vector
    // shader, as Camera.depthTextureMode asks for them (measured: tests/projects/builtinrp).
    internal static partial class FrameBuilder
    {
        /// <summary>Whether a directional light's screen-space shadows need the camera's depth
        /// texture (they collect against it; measured: its events fire for a shadowed sun).</summary>
        internal static bool NeedsShadowDepth(CameraContext context)
        {
            if (!GraphicsSettings.UsesScreenSpaceShadows) return false;
            if (QualitySettings.shadows == ShadowQuality.Disable) return false;
            if (Mathf.Min(QualitySettings.shadowDistance, context.FarClip) <= context.NearClip) return false;
            var main = LightingGlobals.MainLightOf();
            if (main != null && main.shadows != LightShadows.None) return true;
            foreach (var light in ForwardLights.Lights)
                if (light.type == LightType.Directional && light.shadows != LightShadows.None
                    && light.renderMode != LightRenderMode.ForceVertex && light.shadowStrength > 0f)
                    return true;
            return false;
        }

        static bool s_DepthNormalsDrawn;
        static readonly Dictionary<(Material, Shader), (Material Copy, int Version)> s_ReplacementMaterials = new Dictionary<(Material, Shader), (Material, int)>();

        /// <summary>A material drawn with another shader: a copy of its properties under the
        /// replacement, kept until the material changes.</summary>
        static Material ReplacementMaterial(Material material, Shader replacement)
        {
            var key = (material, replacement);
            if (s_ReplacementMaterials.TryGetValue(key, out var cached) && cached.Copy && cached.Version == material.m_Version)
                return cached.Copy;
            if (cached.Copy) UnityEngine.Object.DestroyImmediate(cached.Copy);
            Material copy;
            using (ObjectRegistry.AsAssets())
                copy = new Material(material, measureProfilerAllocation: false) { hideFlags = HideFlags.HideAndDontSave, parent = null };
            // Preserve existing replacement sorting across the public shader queue reset.
            // Custom-queue replacement ordering has not been measured.
            int queue = copy.rawRenderQueue;
            copy.shader = replacement;
            copy.renderQueue = queue;
            s_ReplacementMaterials[key] = (copy, material.m_Version);
            if (s_ReplacementMaterials.Count > 4096) PurgeReplacementMaterials();
            return copy;
        }

        static void PurgeReplacementMaterials()
        {
            var dead = new List<(Material, Shader)>();
            foreach (var pair in s_ReplacementMaterials)
                if (!pair.Key.Item1) dead.Add(pair.Key);
            foreach (var key in dead)
            {
                if (s_ReplacementMaterials[key].Copy) UnityEngine.Object.DestroyImmediate(s_ReplacementMaterials[key].Copy);
                s_ReplacementMaterials.Remove(key);
            }
        }

        /// <summary>A camera's replacement shader (SetReplacementShader, RenderWithShader): each
        /// draw takes the replacement's SubShader whose tag has the value the draw's shader has
        /// (draws without one are dropped), or with no tag the replacement's own; its material's
        /// properties stay. With no custom queue it sorts at the replacement's queue (measured:
        /// tests/projects/builtinfx replace_*); custom-queue ordering is unmeasured and preserved.</summary>
        static void ReplaceShaders(Camera camera, List<DrawItem> items)
        {
            var shader = camera.m_ReplacementShader;
            if (shader == null) return;
            string tag = camera.m_ReplacementTag;
            for (int i = items.Count - 1; i >= 0; i--)
            {
                var item = items[i];
                if (item.Material == null) continue;
                var replacement = shader;
                if (!string.IsNullOrEmpty(tag))
                {
                    var info = ShaderPassInfo.Of(item.Material.shader);
                    if (info == null || !info.Tags.TryGetValue(tag, out var value) || string.IsNullOrEmpty(value))
                    {
                        items.RemoveAt(i);
                        continue;
                    }
                    replacement = Shader.Replacement(shader, tag, value);
                    var replaced = ShaderPassInfo.Of(replacement);
                    if (replaced == null || !replaced.Found)
                    {
                        items.RemoveAt(i);
                        continue;
                    }
                }
                var material = ReplacementMaterial(item.Material, replacement);
                item.Material = material;
                item.Queue = material.renderQueue;
                items[i] = item;
            }
        }

        /// <summary>_CameraDepthNormalsTexture: view-space normals and linear depth packed into
        /// ARGB32 by Unity's Hidden/Internal-DepthNormalsTexture, which replaces each object's
        /// shader by its SubShader of the same RenderType (objects of another RenderType, or none,
        /// are left out), cleared to the far plane facing the camera; or by the project's
        /// depth-normals shader, and not at all while that setting never had one
        /// (<see cref="GraphicsSettings.RendererShader"/>).</summary>
        static void RenderDepthNormals(Camera camera, CameraContext context, int width, int height)
        {
            var depthNormalsShader = GraphicsSettings.RendererShader(BuiltinShaderType.DepthNormals);
            if (depthNormalsShader == null) return;
            var texture = Temporary(new RenderTextureDescriptor(width, height, GraphicsFormat.R8G8B8A8_UNorm, GraphicsFormat.D24_UNorm_S8_UInt));
            texture.filterMode = FilterMode.Point;
            s_CameraDepthNormals = texture;
            SetupCamera(TextureHandles.Of(texture), new Rect(0, 0, width, height), CameraClearFlags.Nothing, Color.black, context.View, context.Projection, Camera.CubeFaceInvertFlag(camera, context.View), clipContext: context);
            GfxStream.Clear((byte)(GfxStream.ClearColor | GfxStream.ClearDepth | GfxStream.ClearStencil), new Color(0.5f, 0.5f, 1f, 1f));
            RunEvent(camera, CameraEvent.BeforeDepthNormalsTexture, texture);
            {
                var items = CollectionsMarshal.AsSpan(s_Items);
                for (int i = 0; i < items.Length; i++)
                {
                    ref readonly var item = ref items[i];
                    var info = ShaderPassInfo.Of(item.Material.shader);
                    if (info == null || !info.Tags.TryGetValue("RenderType", out var type) || string.IsNullOrEmpty(type)) continue;
                    var replacement = Shader.Replacement(depthNormalsShader, "RenderType", type);
                    var replaced = ShaderPassInfo.Of(replacement);
                    if (replaced == null || !replaced.Found) continue;
                    var material = ReplacementMaterial(item.Material, replacement);
                    var draw = item;
                    draw.Material = material;
                    EmitDraw(in draw, material.Sync(), GfxStream.AllPasses, false, false,
                        dispatch: RenderDispatchContext.NoSpriteMasking, passes: replaced.Passes.Count, reflectionProbes: false);
                }
            }
            GfxStream.GlobalTexture("_CameraDepthNormalsTexture", TextureHandles.Of(texture));
            s_DepthNormalsDrawn = true;
            RunEvent(camera, CameraEvent.AfterDepthNormalsTexture, texture);
        }

        static Material s_MotionVectors;
        static Mesh s_MotionQuad;
        /// <summary>Per camera, its motion vector texture: kept between renders, the global stays
        /// valid after the camera (measured: the texture of the frame before is still bound
        /// before the next render).</summary>
        static readonly Dictionary<Camera, RenderTexture> s_MotionTextures = new Dictionary<Camera, RenderTexture>();
        /// <summary>A camera the player loop rendered drew motion vectors this frame.</summary>
        internal static bool s_MotionRendered;

        /// <summary>_CameraMotionVectorsTexture (RG half): the camera's motion from the depth
        /// texture and its previous view-projection (Hidden/Internal-MotionVectors' camera pass,
        /// which also writes that depth), then the opaque objects that moved since the frame
        /// before, with their own MotionVectors pass or Unity's (measured: Camera.Render keeps
        /// neither the camera's nor the objects' previous matrices, the player loop's renders do;
        /// an object is taken to be still the first time it is drawn, where the Editor sometimes
        /// moves it from where it was made).</summary>
        static void RenderMotionVectors(Camera camera, CameraContext context, int width, int height, int opaqueCount, bool automatic)
        {
            // The project's motion vector shader; while that setting never had one there is no
            // motion vector texture (GraphicsSettings.RendererShader).
            var motionVectors = GraphicsSettings.RendererMaterial(BuiltinShaderType.MotionVectors, ref s_MotionVectors);
            if (motionVectors == null) return;
            var saved = GfxStream.Current;
            if (!s_MotionTextures.TryGetValue(camera, out var texture) || !texture || texture.width != width || texture.height != height)
            {
                if (texture) UnityEngine.Object.DestroyImmediate(texture);
                using (ObjectRegistry.AsAssets())
                    texture = new RenderTexture(new RenderTextureDescriptor(width, height, GraphicsFormat.R16G16_SFloat, GraphicsFormat.None))
                    {
                        name = "Camera motion vectors",
                        hideFlags = HideFlags.HideAndDontSave,
                        filterMode = FilterMode.Point,
                    };
                s_MotionTextures[camera] = texture;
                if (s_MotionTextures.Count > 64) PurgeMotionTextures();
            }
            s_CameraMotionVectors = texture;
            SetupCamera(TextureHandles.Of(texture), new Rect(0, 0, width, height), CameraClearFlags.Nothing, Color.black, context.View, context.Projection, Camera.CubeFaceInvertFlag(camera, context.View), clipContext: context);
            GfxStream.SetTarget(TextureHandles.Of(texture), GfxStream.NoTexture);
            GfxStream.Viewport(new Rect(0, 0, width, height));
            GfxStream.Clear(GfxStream.ClearColor, Color.clear);
            GfxStream.GlobalMatrix("_NonJitteredVP", camera.MotionViewProjection(context.View));
            GfxStream.GlobalMatrix("_PreviousVP", camera.previousViewProjectionMatrix);
            // The camera's motion over the whole view, from the depth texture.
            if (s_CameraDepth != null) GfxStream.GlobalTexture("_CameraDepthTexture", TextureHandles.Of(s_CameraDepth));
            var quad = MotionQuad(context);
            Unbound.Runtime.Profiling.RenderStats.NextDrawMesh(quad, 0);
            GfxStream.Draw(quad.Sync(), 0, motionVectors.Sync(), 1, (context.Projection * context.View).inverseDoublePrecision, Color.white);
            // The moving objects test against the camera's depth texture, bound as their depth
            // buffer (as Unity binds the camera's own).
            if (s_CameraDepth != null)
            {
                // Not sampled while it is the depth buffer.
                GfxStream.GlobalTexture("_CameraDepthTexture", 0);
                GfxStream.SetTarget(TextureHandles.Of(texture), s_CameraDepthBuffer != 0 ? s_CameraDepthBuffer : TextureHandles.Of(s_CameraDepth));
                GfxStream.Viewport(new Rect(0, 0, width, height));
            }
            ulong internalPass = motionVectors.Sync();
            var motionItems = CollectionsMarshal.AsSpan(s_Items);
            for (int i = 0; i < opaqueCount; i++)
            {
                ref readonly var item = ref motionItems[i];
                if (!ObjectMotion(in item, out var previous, out bool moving, out bool force) || !moving) continue;
                var info = ShaderPassInfo.Of(item.Material.shader);
                int own = -1;
                if (info != null && ((item.Renderer == null && Compat.RenderingMeasured) || !item.Material.PassDisabled("MotionVectors")))
                    for (int p = 0; p < info.Passes.Count; p++)
                        if (info.LightMode(p) == "MotionVectors") { own = p; break; }
                // Set right before the draw: no other draw may take them.
                if (own >= 0)
                {
                    ulong material = item.Material.Sync();
                    GfxStream.NextDrawBuiltinMotion(previous, force);
                    EmitDraw(in item, material, own, false, false, dispatch: RenderDispatchContext.NoSpriteMasking, reflectionProbes: false);
                }
                else
                {
                    var draw = item;
                    draw.Material = motionVectors;
                    GfxStream.NextDrawBuiltinMotion(previous, force);
                    EmitDraw(in draw, internalPass, 0, false, false, dispatch: RenderDispatchContext.NoSpriteMasking, reflectionProbes: false);
                }
            }
            GfxStream.GlobalTexture("_CameraMotionVectorsTexture", TextureHandles.Of(texture));
            if (s_CameraDepth != null) GfxStream.GlobalTexture("_CameraDepthTexture", TextureHandles.Of(s_CameraDepth));
            GfxStream.Restore(saved);
        }

        /// <summary>Whether a draw has object motion (a mesh renderer, an effect's renderer, or a
        /// skinned mesh renderer without active cloth, not a draw set up by a script, whose
        /// motion is not the camera's), with its previous matrix and whether it moved since the
        /// matrices were last kept (<see cref="EndFrameMotion"/>) or forces no motion; an
        /// effect's renderer always moves (its particles do). A renderer is taken to be still the
        /// first time it is drawn and through the rest of that frame. On the Editor's OpenGL Core device (the one Unbound reports) a
        /// bone-skinned mesh moves as its object matrix (<see cref="Renderer.MotionMatrix"/>, its
        /// root bone's) does and its bones' deformation adds no motion, with or without
        /// skinnedMotionVectors and with CPU or GPU mesh deformation (Unity 6000.0.71f1,
        /// tests/projects/urp motion_blur_skinned*). Unbound draws such a skin with another matrix
        /// than that one (the identity: in world space); its previous matrix places this frame's
        /// skin where the object matrix was (the kept matrix times the current inverse).</summary>
        internal static bool ObjectMotion(in DrawItem item, out Matrix4x4 previous, out bool moving, out bool forceNoMotion)
        {
            previous = default;
            moving = forceNoMotion = false;
            var renderer = item.Renderer;
            // Queued Graphics.Render* draws with RenderParams.motionVectorMode != Camera
            // (measured on Unity 6000.0.71f1 in both SRP and Built-in RP, tests/projects/renderparams):
            // - RenderMeshInstanced (MeshInstanceCount > 0) does not draw object motion vectors
            //   in either SRP or Built-in RP (plain Matrix4x4[] data).
            // - Other 7 methods: Object uses prevObjectToWorld (or identity when null) with
            //   moving = (!prev.HasValue || prev != Model); ForceNoMotion uses identity with
            //   forceNoMotion = true and moving = true.
            if (renderer == null)
            {
                if (!Compat.RenderingMeasured || item.Lighting == null) return false;
                if (item.Dots is BatchCulling.DrawRef dots)
                {
                    if (item.MotionVectorMode == MotionVectorGenerationMode.Camera || !dots.HasMotion) return false;
                    previous = Matrix4x4.identity;
                    forceNoMotion = item.MotionVectorMode == MotionVectorGenerationMode.ForceNoMotion;
                    moving = true;
                    return true;
                }
                if (item.Setup is { MeshInstanceCount: > 0 }) return false;
                var qMode = item.MotionVectorMode;
                if (qMode == MotionVectorGenerationMode.Camera) return false;
                if (qMode == MotionVectorGenerationMode.ForceNoMotion)
                {
                    previous = Matrix4x4.identity;
                    forceNoMotion = true;
                    moving = true;
                    return true;
                }
                previous = item.PrevObjectToWorld ?? Matrix4x4.identity;
                moving = !item.PrevObjectToWorld.HasValue || item.PrevObjectToWorld.Value != item.Model;
                return true;
            }
            // A draw a script set up has no object motion; an effect's draws are set up as its
            // outputs ask (instances, indirect arguments) and have.
            if (item.Setup.HasValue && renderer is not UnityEngine.VFX.VFXRenderer) return false;
            var skin = renderer as SkinnedMeshRenderer;
            if (skin != null)
            {
                var cloth = skin.GetComponent<Cloth>();
                if (cloth != null && cloth.enabled && cloth.m_Active) return false;
            }
            else if (renderer is not MeshRenderer && renderer is not UnityEngine.VFX.VFXRenderer) return false;
            var mode = renderer.motionVectorGenerationMode;
            if (mode == MotionVectorGenerationMode.Camera) return false;
            // A skin's object motion is drawn in this skinning pass: its buffers alternate (with
            // Camera motion only, unmeasured, they do not).
            if (skin != null) skin.m_MotionEpoch = SkinnedMeshRenderer.SkinPass;
            bool boned = skin != null && skin.IsBoneSkinned;
            var model = boned ? skin.MotionMatrix : item.Model;
            // The first draw's matrix, and the later ones' in the frame of that draw: an object
            // moved between two renders of that frame is still in the second (measured:
            // tests/projects/builtinfx settings_motionVectors_custom, two Camera.Render calls).
            if (!renderer.m_HasPreviousModel || renderer.m_FirstDrawnFrame == Time.frameCount)
            {
                renderer.m_PreviousModel = model;
                renderer.m_PreviousModelVersion = null;
                renderer.m_HasPreviousModel = true;
                renderer.m_FirstDrawnFrame = Time.frameCount;
                MarkMotionRendererPending(renderer);
            }
            forceNoMotion = mode == MotionVectorGenerationMode.ForceNoMotion;
            // An effect's particles move by themselves: its outputs' motion vector passes read
            // each particle's last frame, so an effect at rest still draws them (Unity
            // 6000.0.71f1, tests/projects/vfxoutputs `MovingVectors`).
            moving = forceNoMotion || renderer.m_PreviousModel != model || renderer is UnityEngine.VFX.VFXRenderer;
            previous = boned ? renderer.m_PreviousModel * model.inverseDoublePrecision * item.Model : renderer.m_PreviousModel;
            return true;
        }

        /// <summary>A draw of a renderer list with <see cref="PerObjectData.MotionVectors"/> that
        /// moved (or forces no motion): it draws its motion vector pass even when its material
        /// disables that pass (as URP's materials do by default); a still one only when the
        /// material enables it (URP 17's MaterialPostprocessor notes both).</summary>
        internal static bool MovingObject(in DrawItem item) => ObjectMotion(item, out _, out bool moving, out _) && moving;

        /// <summary>A renderer list with per-object motion vectors keeps the draws that have
        /// object motion (<see cref="ObjectMotion"/>), in place.</summary>
        internal static void KeepObjectMotion(List<DrawItem> items)
        {
            int kept = 0;
            for (int i = 0; i < items.Count; i++)
                if (ObjectMotion(items[i], out _, out _, out _)) items[kept++] = items[i];
            items.RemoveRange(kept, items.Count - kept);
        }

        /// <summary>Before a renderer list draw with per-object motion vectors: the engine's
        /// values for it (<see cref="GfxStream.NextDrawMotion"/>; depth bias and camera-only
        /// unmeasured, 0).</summary>
        static void NextDrawMotion(in DrawItem item)
        {
            ObjectMotion(item, out var previous, out _, out bool force);
            GfxStream.NextDrawMotion(previous, new Vector4(0f, force ? 0f : 1f, 0f, 0f));
        }

        static readonly Vector2[] s_QuadCorners = { new Vector2(-1f, -1f), new Vector2(-1f, 1f), new Vector2(1f, 1f), new Vector2(1f, -1f) };
        static readonly Vector3[] s_QuadPositions = { new Vector3(-1f, -1f, 0f), new Vector3(-1f, 1f, 0f), new Vector3(1f, 1f, 0f), new Vector3(1f, -1f, 0f) };
        static readonly int[] s_QuadTriangles = { 0, 1, 2, 2, 3, 0 };
        static readonly Vector3[] s_MotionQuadNormals = new Vector3[4];
        static bool s_MotionQuadHasRays;

        /// <summary>Computes the four view-space rays to the far plane (+z forward, Unity camera
        /// space) at <see cref="s_QuadCorners"/> without heap allocations. Uses exact camera
        /// parameters for non-custom projections to avoid float32 matrix-inversion cancellation at
        /// <c>z = 1</c>, and double-precision unprojection for custom matrices.</summary>
        internal static void ComputeFarPlaneRays(Camera camera, in Matrix4x4 projection,
            out Vector3 r0, out Vector3 r1, out Vector3 r2, out Vector3 r3)
        {
            if (camera != null && !camera.HasCustomProjection)
            {
                float far = camera.farClipPlane;
                if (camera.orthographic)
                {
                    float halfH = camera.orthographicSize;
                    float halfW = halfH * camera.aspect;
                    r0 = new Vector3(-halfW, -halfH, far);
                    r1 = new Vector3(-halfW, halfH, far);
                    r2 = new Vector3(halfW, halfH, far);
                    r3 = new Vector3(halfW, -halfH, far);
                    return;
                }
                if (!camera.usePhysicalProperties)
                {
                    float halfH = far * MathF.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad);
                    float halfW = halfH * camera.aspect;
                    r0 = new Vector3(-halfW, -halfH, far);
                    r1 = new Vector3(-halfW, halfH, far);
                    r2 = new Vector3(halfW, halfH, far);
                    r3 = new Vector3(halfW, -halfH, far);
                    return;
                }
                if (projection.m00 != 0f && projection.m11 != 0f)
                {
                    float invM00 = far / projection.m00;
                    float invM11 = far / projection.m11;
                    float lx = (-1f + projection.m02) * invM00;
                    float rx = (1f + projection.m02) * invM00;
                    float by = (-1f + projection.m12) * invM11;
                    float ty = (1f + projection.m12) * invM11;
                    r0 = new Vector3(lx, by, far);
                    r1 = new Vector3(lx, ty, far);
                    r2 = new Vector3(rx, ty, far);
                    r3 = new Vector3(rx, by, far);
                    return;
                }
            }
            Span<double> inv = stackalloc double[16];
            if (!Matrix4x4.TryInverseDoublePrecision(projection, inv))
            {
                r0 = r1 = r2 = r3 = Vector3.zero;
                return;
            }
            static Vector3 Unproject(ReadOnlySpan<double> inv, double cx, double cy)
            {
                double x = inv[0] * cx + inv[4] * cy + inv[8] + inv[12];
                double y = inv[1] * cx + inv[5] * cy + inv[9] + inv[13];
                double z = inv[2] * cx + inv[6] * cy + inv[10] + inv[14];
                double w = inv[3] * cx + inv[7] * cy + inv[11] + inv[15];
                return new Vector3((float)(x / w), (float)(y / w), (float)(-z / w));
            }
            r0 = Unproject(inv, -1.0, -1.0);
            r1 = Unproject(inv, -1.0, 1.0);
            r2 = Unproject(inv, 1.0, 1.0);
            r3 = Unproject(inv, 1.0, -1.0);
        }

        internal static void ComputeFarPlaneRays(Camera camera, in Matrix4x4 projection, Vector3[] destination)
        {
            ComputeFarPlaneRays(camera, projection, out destination[0], out destination[1], out destination[2], out destination[3]);
        }

        static bool SameRays(Vector3[] a, in Vector3 r0, in Vector3 r1, in Vector3 r2, in Vector3 r3) =>
            a[0].Equals(r0) && a[1].Equals(r1) && a[2].Equals(r2) && a[3].Equals(r3);

        /// <summary>A screen-covering quad in clip space whose normals are the view rays to the
        /// far plane (Unity's camera space, +z forward), as the camera motion pass reads them;
        /// rebuilt allocation-free only when the snapshotted rays change.</summary>
        static Mesh MotionQuad(CameraContext context)
        {
            if (s_MotionQuad != null && s_MotionQuadHasRays
                && SameRays(s_MotionQuadNormals, context.FarRay0, context.FarRay1, context.FarRay2, context.FarRay3))
                return s_MotionQuad;
            bool first = s_MotionQuad == null;
            s_MotionQuad ??= new Mesh { name = "Camera motion", hideFlags = HideFlags.HideAndDontSave };
            s_MotionQuadNormals[0] = context.FarRay0;
            s_MotionQuadNormals[1] = context.FarRay1;
            s_MotionQuadNormals[2] = context.FarRay2;
            s_MotionQuadNormals[3] = context.FarRay3;
            s_MotionQuadHasRays = true;
            if (first) s_MotionQuad.AdoptVertices(s_QuadPositions);
            s_MotionQuad.AdoptNormals(s_MotionQuadNormals);
            if (first) s_MotionQuad.SetTriangles(s_QuadTriangles, 0);
            return s_MotionQuad;
        }

        static bool s_MotionSeeded;
        static readonly object s_MotionDirtyLock = new object();
        static readonly List<Transform> s_MotionDirtyTransforms = new List<Transform>();
        static readonly List<Transform> s_MotionDirtyScratch = new List<Transform>();
        static readonly List<Renderer> s_MotionPendingRenderers = new List<Renderer>();
        static readonly List<Renderer> s_MotionDynamic = new List<Renderer>();

        internal static void RegisterMotionRenderer(Renderer renderer)
        {
            if (renderer.HasDynamicMotionMatrix && !renderer.m_InMotionDynamic)
            {
                renderer.m_InMotionDynamic = true;
                s_MotionDynamic.Add(renderer);
            }
            if (System.Threading.Volatile.Read(ref s_MotionSeeded))
                MarkMotionRendererPending(renderer);
        }

        internal static void UnregisterMotionRenderer(Renderer renderer)
        {
            if (renderer.m_InMotionDynamic)
            {
                renderer.m_InMotionDynamic = false;
                s_MotionDynamic.Remove(renderer);
            }
        }

        internal static void MarkMotionRendererPending(Renderer renderer)
        {
            if (renderer == null || renderer.m_MotionPending) return;
            renderer.m_MotionPending = true;
            s_MotionPendingRenderers.Add(renderer);
        }

        internal static bool IsMotionSeeded => System.Threading.Volatile.Read(ref s_MotionSeeded);

        internal static void MarkMotionTransformDirty(Transform transform)
        {
            if (!System.Threading.Volatile.Read(ref s_MotionSeeded) || transform == null) return;
            lock (s_MotionDirtyLock)
            {
                if (transform.m_MotionDirty) return;
                transform.m_MotionDirty = true;
                s_MotionDirtyTransforms.Add(transform);
            }
        }

        static void UpdateMotionRenderer(Renderer renderer)
        {
            renderer.m_FirstDrawnFrame = -1;
            if (!renderer.HasDynamicMotionMatrix)
            {
                var t = renderer.m_GameObject.m_Transform;
                int version = t.m_Version;
                if (renderer.m_HasPreviousModel && renderer.m_PreviousModelVersion == version
                    && ReferenceEquals(renderer.m_PreviousModelTransform, t))
                    return;
                renderer.m_PreviousModel = t.localToWorldMatrix;
                renderer.m_PreviousModelVersion = version;
                renderer.m_PreviousModelTransform = t;
                renderer.m_HasPreviousModel = true;
            }
            else
            {
                renderer.m_PreviousModel = renderer.MotionMatrix;
                renderer.m_HasPreviousModel = true;
            }
        }

        /// <summary>Clears transient render lists, light/stack caches, motion-tracking queues, and
        /// destroyed-camera motion textures during Edit-startup domain reload so destroyed transforms,
        /// renderers, lights, or cameras cannot pin the unloading collectible
        /// <see cref="System.Runtime.Loader.AssemblyLoadContext"/>.</summary>
        internal static void ClearDomainState()
        {
            s_MotionRendered = false;
            ForgetMotionChanges();
            PurgeMotionTextures();
            s_Items.Clear();
            s_Visible.Clear();
            s_EditSingleCamera.Clear();
            s_MotionDynamic.Clear();
            s_Casters.Clear();
            s_Queued.Clear();
            s_CubeCamera.Clear();
            s_StackNeeds.Clear();
            s_SingleSampleStacks.Clear();
            s_LightBuffers.Clear();
            s_ObjectLights.Clear();
            s_RendererPlainLights.Clear();
            s_RendererBaseLights.Clear();
            s_RendererLights.Clear();
            s_QueuedLights.Clear();
            s_ProjectorScratch.Clear();
            s_ContextPool.Clear();
            s_DrawItemListPool.Clear();
            s_ListScratchPool.Clear();
            s_ActiveListScratch = null;
            s_SinglePassTagArrays.Clear();
            s_MultiPassTagScratch = Array.Empty<string>();
            DrawPropertyPool.ClearDomainState();
            CommandBuffer.Context.ClearDomainState();
            Material.ClearSyncPool();
            Shader.ClearGlobalArrayPool();
            ForwardLights.ClearDomainState();
            SpriteMasking.ClearDomainState();
            Native.SpriteBatchEndFrame(releaseAll: true);
            ReflectionProbe.ClearDomainState();
            Halos.ClearDomainState();
            StaticBatchingUtility.ResetDomainState();
            ReleaseSrpSceneViewTarget();
            ClearShadowSlotCache();
            Immediate.Queued.Clear();
            GraphicsTexture.ClearActiveStandalone();
            Culling.ClearDomainState();
            Camera.Internal_SetCurrent(null);
        }

        static void ForgetMotionChanges()
        {
            System.Threading.Volatile.Write(ref s_MotionSeeded, false);
            ClearMotionChanges();
        }

        static void ClearMotionChanges()
        {
            for (int i = 0; i < s_MotionPendingRenderers.Count; i++)
                s_MotionPendingRenderers[i].m_MotionPending = false;
            s_MotionPendingRenderers.Clear();
            lock (s_MotionDirtyLock)
            {
                for (int i = 0; i < s_MotionDirtyTransforms.Count; i++)
                    s_MotionDirtyTransforms[i].m_MotionDirty = false;
                s_MotionDirtyTransforms.Clear();
            }
            s_MotionDirtyScratch.Clear();
        }

        /// <summary>After a frame whose player-loop cameras drew motion vectors, the renderers'
        /// matrices become the previous ones.</summary>
        internal static void EndFrameMotion()
        {
            if (!s_MotionRendered)
            {
                // Without motion vectors drawn nothing reads the changes: stop collecting them,
                // and the next frame that draws them updates every renderer again.
                if (System.Threading.Volatile.Read(ref s_MotionSeeded) || s_MotionPendingRenderers.Count > 0) ForgetMotionChanges();
                return;
            }
            s_MotionRendered = false;
            Transform.SyncJobs();
            if (!System.Threading.Volatile.Read(ref s_MotionSeeded))
            {
                foreach (var renderer in RenderRegistry.Renderers)
                {
                    if (!renderer) continue;
                    UpdateMotionRenderer(renderer);
                }
                ClearMotionChanges();
                System.Threading.Volatile.Write(ref s_MotionSeeded, true);
                return;
            }
            s_MotionDirtyScratch.Clear();
            lock (s_MotionDirtyLock)
            {
                for (int i = 0; i < s_MotionDirtyTransforms.Count; i++)
                {
                    var t = s_MotionDirtyTransforms[i];
                    t.m_MotionDirty = false;
                    s_MotionDirtyScratch.Add(t);
                }
                s_MotionDirtyTransforms.Clear();
            }
            for (int i = 0; i < s_MotionDirtyScratch.Count; i++)
            {
                var t = s_MotionDirtyScratch[i];
                if (!t) continue;
                var go = t.m_GameObject;
                if (go == null) continue;
                var comps = go.m_Components;
                for (int c = 0; c < comps.Count; c++)
                {
                    if (comps[c] is Renderer r && r.m_Registered && !r.HasDynamicMotionMatrix && r)
                        UpdateMotionRenderer(r);
                }
            }
            s_MotionDirtyScratch.Clear();
            for (int i = 0; i < s_MotionPendingRenderers.Count; i++)
            {
                var r = s_MotionPendingRenderers[i];
                r.m_MotionPending = false;
                if (r.m_Registered && r) UpdateMotionRenderer(r);
            }
            s_MotionPendingRenderers.Clear();
            for (int i = s_MotionDynamic.Count - 1; i >= 0; i--)
            {
                var r = s_MotionDynamic[i];
                if (!r.m_Registered || !r)
                {
                    r.m_InMotionDynamic = false;
                    s_MotionDynamic.RemoveAt(i);
                    continue;
                }
                UpdateMotionRenderer(r);
            }
        }

        static void PurgeMotionTextures()
        {
            var dead = new List<Camera>();
            foreach (var pair in s_MotionTextures) if (!pair.Key) dead.Add(pair.Key);
            foreach (var camera in dead)
            {
                if (s_MotionTextures[camera]) UnityEngine.Object.DestroyImmediate(s_MotionTextures[camera]);
                s_MotionTextures.Remove(camera);
            }
        }

        /// <summary>After a camera: its depth and depth-normals textures are released, their
        /// globals unbound (measured: the next camera's shaders read the default gray before its
        /// own are drawn).</summary>
        static void UnbindCameraTextures()
        {
            GfxStream.GlobalTexture("_CameraDepthTexture", 0);
            GfxStream.GlobalTexture("_CameraDepthNormalsTexture", 0);
        }
    }
}
