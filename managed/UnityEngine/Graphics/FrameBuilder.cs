using System;
using System.Buffers;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Experimental.Rendering;
using System.Runtime.InteropServices;
using System.Text;

namespace Unbound.Runtime
{
    /// <summary>
    /// Builds each frame's render packet with the built-in pipeline's rules: cameras by depth
    /// (render-texture cameras first); per camera the renderers its culling mask sees, opaque ones
    /// (queue up to 2500) by queue then front to back, transparent ones by sorting layer, sorting
    /// order, queue, then back to front; then screen-space overlay canvases on top.
    /// </summary>
    internal static partial class FrameBuilder
    {
        [System.Runtime.CompilerServices.InlineArray(32)]
        internal struct LayerCullDistances32
        {
            float m_Element0;
        }

        internal sealed class CameraContext
        {
            internal Camera Camera;
            internal Vector3 Position;
            internal Vector3 Forward;
            internal Matrix4x4 View;
            // Geometry generation has its own light frame; shader and sorting views stay unchanged.
            internal bool StripShadowPass;
            internal bool StripShadowSrp;
            internal Light StripShadowLight;
            internal Matrix4x4 m_StripShadowView;
            internal bool m_StripShadowViewValid;
            internal Matrix4x4 StripShadowView
            {
                get
                {
                    if (!m_StripShadowViewValid)
                    {
                        m_StripShadowView = StripShadowLight != null
                            ? Matrix4x4.TRS(StripShadowLight.transform.position, StripShadowLight.transform.rotation, Vector3.one).inverseDoublePrecision
                            : Matrix4x4.identity;
                        m_StripShadowViewValid = true;
                    }
                    return m_StripShadowView;
                }
                set
                {
                    m_StripShadowView = value;
                    m_StripShadowViewValid = true;
                }
            }
            internal Matrix4x4 Projection;
            internal Rect Viewport;
            internal bool Orthographic;
            /// <summary>Snapshotted camera clip planes and far-plane view rays captured with
            /// <see cref="Projection"/> before <c>OnPreRender</c> so later camera mutations cannot
            /// desynchronize shadow/deferred/motion passes from the rendered projection.</summary>
            internal bool HasClipPlanes;
            internal bool HasExactCullingClips;
            internal float NearClip, FarClip;
            internal float FieldOfView;
            internal Matrix4x4 CameraToWorld;
            internal int CullingMask;
            internal LayerCullDistances32 LayerCullDistances;
            internal int LayerCullDistanceCount;
            internal bool LayerCullSpherical;
            internal LODGroup.CameraLodParams LodParams;
            internal Vector3 FarRay0, FarRay1, FarRay2, FarRay3;

            internal ReadOnlySpan<float> LayerCullDistanceSpan =>
                ((ReadOnlySpan<float>)LayerCullDistances).Slice(0, LayerCullDistanceCount);

            /// <summary>Captures the camera's culling mask, per-layer cull distance values, and
            /// LOD parameters into the context (copying <see cref="Camera.layerCullDistances"/> by
            /// value so later in-place edits cannot desynchronize shadow casters).</summary>
            internal void SnapshotCulling(Camera camera)
            {
                CullingMask = camera.cullingMask;
                LayerCullSpherical = camera.layerCullSpherical;
                var distances = camera.layerCullDistances;
                LayerCullDistanceCount = distances != null ? Math.Min(distances.Length, 32) : 0;
                for (int i = 0; i < LayerCullDistanceCount; i++) LayerCullDistances[i] = distances[i];
                LodParams = LODGroup.CameraLodParams.For(camera, Position);
            }
            /// <summary>How draws sort by distance: from the camera, along its view, or along
            /// <see cref="Axis"/> (the camera's transparency sort mode, else the project's).</summary>
            internal DistanceMetric Metric;
            internal Vector3 Axis;
            /// <summary>How many times the canvases the camera sees are drawn: once, or a
            /// scriptable culling's count (see Unbound.Runtime.CullingData.CanvasCopies).</summary>
            internal int CanvasCopies = 1;

            /// <summary>The camera's transparency sort mode and axis, the project's where the
            /// camera's is Default (measured: tests/projects/builtinrp sort_*).</summary>
            internal void SortLike(Camera camera)
            {
                var mode = camera.transparencySortMode != TransparencySortMode.Default ? camera.transparencySortMode : GraphicsSettings.transparencySortMode;
                Axis = camera.transparencySortMode == TransparencySortMode.CustomAxis ? camera.transparencySortAxis : GraphicsSettings.transparencySortAxis;
                Metric = mode switch
                {
                    TransparencySortMode.Orthographic => DistanceMetric.Orthographic,
                    TransparencySortMode.Perspective => DistanceMetric.Perspective,
                    TransparencySortMode.CustomAxis => DistanceMetric.CustomAxis,
                    _ => camera.orthographic ? DistanceMetric.Orthographic : DistanceMetric.Perspective,
                };
            }

            internal struct MaterialListMatch
            {
                internal bool Outside;
                internal int Queue;
                internal int FirstPass;
                internal int PassCount;
                internal bool HasDisabledPasses;
            }

            /// <summary>A renderer list's pooled scratch buffers, rented per <see cref="DrawRendererList"/>
            /// call so nested/recursive renders never alias and steady-state draws allocate 0 bytes.</summary>
            internal sealed class RendererListScratch
            {
                internal readonly List<DrawItem> Items = new List<DrawItem>();
                internal readonly List<string> PassTags = new List<string>();
                internal readonly Dictionary<ShaderPassInfo, (bool HasAny, int FirstPass, int Count)> PassMatch =
                    new Dictionary<ShaderPassInfo, (bool, int, int)>(ReferenceEqualityComparer.Instance);
                internal readonly Dictionary<Material, MaterialListMatch> MaterialMatch =
                    new Dictionary<Material, MaterialListMatch>(ReferenceEqualityComparer.Instance);
                internal Material LastMatchMaterial;
                internal MaterialListMatch LastMatchResult;
                internal readonly List<int> TaggedScratch = new List<int>();
                internal int[] Order = new int[64];
                internal NativeSortKey[] NativeSortKeys = new NativeSortKey[64];
                internal NativeSortLevel[] NativeSortLevels = new NativeSortLevel[32];
                internal readonly List<SkinnedMeshRenderer> PendingShadowSkinBatch = new List<SkinnedMeshRenderer>();
                internal readonly Dictionary<SortingGroup, SortLevel[]> GroupLevels =
                    new Dictionary<SortingGroup, SortLevel[]>(ReferenceEqualityComparer.Instance);
                internal readonly List<SortLevel[]> GroupPool1 = new List<SortLevel[]>();
                internal readonly List<SortLevel[]> GroupPool2 = new List<SortLevel[]>();
                internal int GroupPool1Used;
                internal int GroupPool2Used;
                internal ulong[] MaterialHandles = new ulong[256];
                internal readonly Matrix4x4[] InstancedModels = new Matrix4x4[GfxStream.MaxGpuInstancesPerBatch];
                internal readonly Vector4[] InstancedLightmapSts = new Vector4[GfxStream.MaxGpuInstancesPerBatch];
                internal readonly Vector4[] InstancedTerrainPatchData = new Vector4[GfxStream.MaxGpuInstancesPerBatch];
                internal readonly Dictionary<Renderer, Dictionary<int, object>> RendererPlainLights =
                    new Dictionary<Renderer, Dictionary<int, object>>(ReferenceEqualityComparer.Instance);
                internal readonly Dictionary<(Renderer Renderer, MaterialPropertyBlock Block), Dictionary<int, object>> RendererBaseLights =
                    new Dictionary<(Renderer, MaterialPropertyBlock), Dictionary<int, object>>();
                internal readonly Dictionary<(Renderer Renderer, Dictionary<int, object> Own, MaterialPropertyBlock Block), Dictionary<int, object>> RendererLights =
                    new Dictionary<(Renderer, Dictionary<int, object>, MaterialPropertyBlock), Dictionary<int, object>>();
                internal readonly Dictionary<(Dictionary<int, object> Own, Bounds Bounds, int Layer, int Offset, int Count), Dictionary<int, object>> QueuedLights =
                    new Dictionary<(Dictionary<int, object>, Bounds, int, int, int), Dictionary<int, object>>();

                internal void ClearMaterialCache()
                {
                    LastMatchMaterial = null;
                    MaterialMatch.Clear();
                }

                internal void Reset()
                {
                    Items.Clear();
                    PendingShadowSkinBatch.Clear();
                    if (GroupLevels.Count > 0)
                    {
                        GroupLevels.Clear();
                        GroupPool1Used = 0;
                        GroupPool2Used = 0;
                    }
                    PassTags.Clear();
                    PassMatch.Clear();
                    LastMatchMaterial = null;
                    MaterialMatch.Clear();
                    TaggedScratch.Clear();
                    RendererPlainLights.Clear();
                    RendererBaseLights.Clear();
                    RendererLights.Clear();
                    QueuedLights.Clear();
                }
            }

            /// <summary>Native visible renderer slots captured by <see cref="CollectCameraItems"/> for
            /// direct Built-in forward native draw-table emission (<c>-1</c> when unavailable).</summary>
            internal uint[] BuiltinVisibleSlots;
            internal int BuiltinVisibleCount = -1;
            internal int BuiltinVisibleLayoutEpoch = -1;

            internal void ResetReferences()
            {
                Camera = null;
                StripShadowLight = null;
                StripShadowPass = false;
                StripShadowSrp = false;
                m_StripShadowViewValid = false;
                CanvasCopies = 1;
                BuiltinVisibleCount = -1;
                BuiltinVisibleLayoutEpoch = -1;
            }
        }

        static readonly Stack<CameraContext> s_ContextPool = new Stack<CameraContext>();
        static readonly Stack<List<DrawItem>> s_DrawItemListPool = new Stack<List<DrawItem>>();
        static readonly Stack<CameraContext.RendererListScratch> s_ListScratchPool = new Stack<CameraContext.RendererListScratch>();
        static CameraContext.RendererListScratch s_ActiveListScratch;

        internal readonly struct ContextScope : IDisposable
        {
            internal readonly CameraContext Context;
            internal ContextScope(CameraContext context) => Context = context;
            public void Dispose()
            {
                Context.ResetReferences();
                s_ContextPool.Push(Context);
            }
        }

        internal readonly struct DrawItemListScope : IDisposable
        {
            readonly List<DrawItem> m_List;
            internal DrawItemListScope(List<DrawItem> list) => m_List = list;
            public void Dispose()
            {
                m_List.Clear();
                s_DrawItemListPool.Push(m_List);
            }
        }

        internal static ContextScope RentContext()
        {
            var context = s_ContextPool.Count > 0 ? s_ContextPool.Pop() : new CameraContext();
            return new ContextScope(context);
        }

        internal static ContextScope RentContext(Camera camera)
        {
            var context = s_ContextPool.Count > 0 ? s_ContextPool.Pop() : new CameraContext();
            FillContext(context, camera);
            return new ContextScope(context);
        }

        internal readonly struct ListFilterSuspendScope : IDisposable
        {
            readonly RenderQueueRange? m_PrevRange;
            readonly CameraContext.RendererListScratch m_PrevScratch;
            readonly bool m_PrevShadows;

            internal ListFilterSuspendScope(bool _)
            {
                m_PrevRange = s_CollectingList;
                m_PrevScratch = s_ActiveListScratch;
                m_PrevShadows = s_CollectingShadows;
                s_CollectingList = null;
                s_ActiveListScratch = null;
                s_CollectingShadows = false;
            }

            public void Dispose()
            {
                m_PrevScratch?.ClearMaterialCache();
                s_CollectingList = m_PrevRange;
                s_ActiveListScratch = m_PrevScratch;
                s_CollectingShadows = m_PrevShadows;
            }
        }

        internal static ListFilterSuspendScope SuspendListFilter() => new ListFilterSuspendScope(true);

        internal static DrawItemListScope RentDrawItems(out List<DrawItem> items)
        {
            items = s_DrawItemListPool.Count > 0 ? s_DrawItemListPool.Pop() : new List<DrawItem>();
            return new DrawItemListScope(items);
        }

        internal readonly struct ActiveListScratchTestScope : IDisposable
        {
            readonly CameraContext.RendererListScratch m_Prev;
            internal readonly CameraContext.RendererListScratch Scratch;

            internal ActiveListScratchTestScope(CameraContext.RendererListScratch scratch)
            {
                m_Prev = s_ActiveListScratch;
                Scratch = scratch;
                s_ActiveListScratch = scratch;
            }

            internal void Reset() => Scratch.Reset();

            public void Dispose()
            {
                s_ActiveListScratch = m_Prev;
                ReturnListScratch(Scratch);
            }
        }

        internal static ActiveListScratchTestScope RentActiveListScratchForTests() =>
            new ActiveListScratchTestScope(RentListScratch());

        static CameraContext.RendererListScratch RentListScratch() =>
            s_ListScratchPool.Count > 0 ? s_ListScratchPool.Pop() : new CameraContext.RendererListScratch();

        static void ReturnListScratch(CameraContext.RendererListScratch scratch)
        {
            scratch.Reset();
            s_ListScratchPool.Push(scratch);
        }

        internal static ContextScope RentContextForRendererList(Camera camera, in SortingSettings sorting, int canvasCopies)
        {
            var context = s_ContextPool.Count > 0 ? s_ContextPool.Pop() : new CameraContext();
            context.Camera = camera;
            var view = sorting.worldToCameraMatrix;
            context.Position = sorting.cameraPosition;
            context.Forward = -new Vector3(view.m20, view.m21, view.m22);
            context.View = camera.worldToCameraMatrix;
            context.StripShadowPass = false;
            context.StripShadowSrp = false;
            context.StripShadowLight = null;
            context.m_StripShadowViewValid = false;
            context.Projection = camera.projectionMatrix;
            context.Viewport = camera.pixelRect;
            context.Orthographic = camera.orthographic;
            context.NearClip = camera.nearClipPlane;
            context.FarClip = camera.farClipPlane;
            context.FieldOfView = camera.fieldOfView;
            context.CanvasCopies = canvasCopies;
            context.Metric = sorting.distanceMetric;
            context.Axis = sorting.customAxis;
            return new ContextScope(context);
        }

        internal readonly struct StripShadowScope : IDisposable
        {
            readonly CameraContext m_Context;
            readonly bool m_PreviousPass;
            readonly bool m_PreviousSrp;
            readonly Light m_PreviousLight;
            readonly Matrix4x4 m_PreviousView;
            readonly bool m_PreviousViewValid;

            internal StripShadowScope(CameraContext context, bool shadows, Light light, bool srp = false)
            {
                m_Context = context;
                m_PreviousPass = context.StripShadowPass;
                m_PreviousSrp = context.StripShadowSrp;
                m_PreviousLight = context.StripShadowLight;
                m_PreviousView = context.m_StripShadowView;
                m_PreviousViewValid = context.m_StripShadowViewValid;
                context.StripShadowPass = shadows;
                context.StripShadowSrp = shadows && srp;
                context.StripShadowLight = light;
                // Strip casters face the light's unscaled axes, with positive forward z (computed
                // lazily on first access in CameraContext.StripShadowView).
                context.m_StripShadowViewValid = false;
            }

            public void Dispose()
            {
                m_Context.StripShadowPass = m_PreviousPass;
                m_Context.StripShadowSrp = m_PreviousSrp;
                m_Context.StripShadowLight = m_PreviousLight;
                m_Context.m_StripShadowView = m_PreviousView;
                m_Context.m_StripShadowViewValid = m_PreviousViewValid;
            }
        }

        internal struct DrawItem
        {
            internal ulong Mesh;
            internal int Submesh;
            /// <summary>Per-pass triangle and vertex counts for <see cref="Unbound.Runtime.Profiling.RenderStats"/>
            /// (per instance for <see cref="Dots"/> draws).</summary>
            internal long Triangles;
            internal long Vertices;
            internal Material Material;
            internal Matrix4x4 Model;
            internal Color Color;
            /// <summary>Whether <see cref="Color"/> is a renderer's own color, and where it goes (see
            /// <see cref="VertexColors"/>).</summary>
            internal DrawTint Tint;
            internal ulong MainTexture;
            internal Rect Clip;
            internal bool ClipEnabled;
            /// <summary>Canvas supplies its clip variant independently of the global keyword.</summary>
            internal bool CanvasDraw;
            /// <summary>An IMGUI draw in a linear project: stored unconverted into sRGB targets (as
            /// with GL.sRGBWrite off), so it blends in gamma space (GuiRender.GuiMaterial).</summary>
            internal bool GammaImgui;
            internal int Queue;
            internal int SortingLayer;
            internal int SortingOrder;
            internal float Distance;
            internal long Sequence;
            /// <summary>1-based index into <see cref="CullingData.QueuedVisible"/> for a queued draw
            /// emitted by <see cref="DrawRendererList"/> (0 otherwise).</summary>
            internal int QueuedVisibleSlot;
            /// <summary>The enclosing sorting groups, outermost first; null when there are none.</summary>
            internal SortLevel[] Groups;
            /// <summary>Per-draw properties (a Graphics.DrawMesh property block); null when none.</summary>
            internal Dictionary<int, object> Properties;
            /// <summary>Typed unboxed per-draw properties (terrain detail constants, etc.); null when none.</summary>
            internal DrawPropertyBuffer TypedProperties;
            /// <summary>The renderer the draw is of (null for engine-made draws).</summary>
            internal Renderer Renderer;
            /// <summary>The renderer whose sprite mask interaction the draw follows (renderers drawn
            /// without <see cref="Renderer"/> set name themselves here).</summary>
            internal Renderer Masked;
            /// <summary>Instances or GPU-read counts; null for one instance.</summary>
            internal DrawSetup? Setup;
            /// <summary>A Graphics.DrawMesh draw's lighting (null for renderers and engine draws),
            /// with its world bounds and layer.</summary>
            internal ImmediateLighting Lighting;
            internal Bounds Bounds;
            /// <summary>What a Graphics.DrawMesh draw is culled by: its set world bounds, else
            /// <see cref="Bounds"/>.</summary>
            internal Bounds CullBounds;
            internal int Layer;
            /// <summary>A Graphics.RenderMesh / DrawMesh draw's rendering layer mask (a renderer's
            /// draws read their renderer's; null for engine-made draws).</summary>
            internal uint? RenderingLayerMask;
            /// <summary>A RenderParams draw's rendererPriority (a renderer's draws read their
            /// renderer's).</summary>
            internal int RendererPriority;
            /// <summary>A RenderParams draw's motionVectorMode (Camera for legacy DrawMesh and
            /// engine-made draws).</summary>
            internal MotionVectorGenerationMode MotionVectorMode;
            /// <summary>A Graphics.RenderMesh draw's explicit prevObjectToWorld, if supplied.</summary>
            internal Matrix4x4? PrevObjectToWorld;
            /// <summary>True when this item already passed the active renderer list's queue, LOD,
            /// pass-tag, and disabled-pass checks during collection.</summary>
            internal bool PreFiltered;
            /// <summary>A BatchRendererGroup draw command's draw; null for others.</summary>
            internal BatchCulling.DrawRef? Dots;
            /// <summary>When non-zero, this draw is a static-batched submesh spanning
            /// <c>[StaticBatchIndexStart .. StaticBatchIndexStart + StaticBatchIndexCount)</c> in
            /// its combined mesh's index buffer.</summary>
            internal uint StaticBatchIndexStart;
            internal uint StaticBatchIndexCount;
        }

        /// <summary>Whether a draw is lit as a mesh: a mesh-like renderer's, or a Graphics.DrawMesh
        /// one.</summary>
        internal static bool IsLit(in DrawItem item) => item.Lighting != null || IsMeshLike(item.Renderer);

        static Bounds BoundsOf(in DrawItem item) => item.Renderer != null ? item.Renderer.bounds : item.Bounds;

        static int LayerOf(in DrawItem item) => item.Renderer != null ? item.Renderer.m_GameObject.m_Layer : item.Layer;

        static bool ReceivesShadows(in DrawItem item) => item.Renderer != null ? item.Renderer.receiveShadows : item.Lighting != null && item.Lighting.Receive;

        static ShadowCastingMode CastingOf(in DrawItem item) => item.Renderer != null ? item.Renderer.shadowCastingMode : item.Lighting?.Cast ?? ShadowCastingMode.Off;

        /// <summary>A sorting group's place in a draw's sort order.</summary>
        internal struct SortLevel
        {
            internal int Id;
            internal int SortingLayer;
            internal int SortingOrder;
            internal float Distance;
        }

        static readonly System.Collections.Generic.List<SortLevel> s_GroupScratch = new System.Collections.Generic.List<SortLevel>();

        /// <summary>The active sorting groups above a renderer, outermost first (a group sorting
        /// at the root cuts off those above it).</summary>
        internal static SortLevel[] GroupsOf(Renderer renderer, CameraContext camera)
        {
            if (!SortingGroup.HasAnyLive) return null;
            var enclosing = SortingGroup.Enclosing(renderer);
            if (enclosing == null) return null;
            var scratch = s_ActiveListScratch;
            if (scratch != null && scratch.GroupLevels.TryGetValue(enclosing, out var cached))
                return cached;
            s_GroupScratch.Clear();
            for (var group = enclosing; group != null; group = SortingGroup.NearestFrom(group.transform.m_Parent))
            {
                var t = group.transform;
                s_GroupScratch.Add(new SortLevel
                {
                    Id = group.GetInstanceID(),
                    SortingLayer = UnityEngine.SortingLayer.GetLayerValueFromID(group.m_SortingLayerID),
                    SortingOrder = group.m_SortingOrder,
                    Distance = Distance(camera, t.position),
                });
                if (group.m_SortAtRoot) break;
            }
            int count = s_GroupScratch.Count;
            if (count == 0) return null;
            SortLevel[] result;
            if (scratch != null && count == 1)
            {
                if (scratch.GroupPool1Used < scratch.GroupPool1.Count)
                    result = scratch.GroupPool1[scratch.GroupPool1Used++];
                else
                {
                    result = new SortLevel[1];
                    scratch.GroupPool1.Add(result);
                    scratch.GroupPool1Used++;
                }
                result[0] = s_GroupScratch[0];
            }
            else if (scratch != null && count == 2)
            {
                if (scratch.GroupPool2Used < scratch.GroupPool2.Count)
                    result = scratch.GroupPool2[scratch.GroupPool2Used++];
                else
                {
                    result = new SortLevel[2];
                    scratch.GroupPool2.Add(result);
                    scratch.GroupPool2Used++;
                }
                result[0] = s_GroupScratch[1];
                result[1] = s_GroupScratch[0];
            }
            else
            {
                s_GroupScratch.Reverse();
                result = s_GroupScratch.ToArray();
            }
            if (scratch != null) scratch.GroupLevels[enclosing] = result;
            return result;
        }

        /// <summary>The sorting layer a renderer list's layer range takes a renderer by: its
        /// outermost sorting group's (up to one sorting at the root, as <see cref="GroupsOf"/>
        /// orders them), else its own. A 2D renderer's layer batches thus draw a group's renderers
        /// with the group (Unity 6000.0.71f1, tests/projects/sortinggroup2d: nested groups too).</summary>
        internal static int FilteredLayerId(Renderer renderer)
        {
            int id = renderer.sortingLayerID;
            for (var group = SortingGroup.Enclosing(renderer); group != null; group = SortingGroup.NearestFrom(group.transform.m_Parent))
            {
                id = group.m_SortingLayerID;
                if (group.m_SortAtRoot) break;
            }
            return id;
        }

        /// <summary>Extra draw sources: canvases. They add draws per camera and overlay draws.</summary>
        internal interface IDrawSource
        {
            void CollectCameraDraws(CameraContext camera, List<DrawItem> into);
            /// <summary>Screen-space overlay draws, drawn after every camera, in order.</summary>
            void CollectOverlayDraws(List<DrawItem> into);
        }

        internal static readonly List<IDrawSource> Sources = new List<IDrawSource>();
        static long s_Sequence;
        static readonly List<DrawItem> s_Items = new List<DrawItem>();
        /// <summary>The renderers the camera being rendered sees.</summary>
        static readonly List<Renderer> s_Visible = new List<Renderer>();
        static readonly List<string> s_DrawDescriptions = new List<string>();

        static string MeshBounds(ulong handle)
        {
            foreach (var o in Resources.FindObjectsOfTypeAll<Mesh>())
                if (o.m_Handle == handle)
                {
                    var c = o.m_Colors != null && o.m_Colors.Length > 0 ? o.m_Colors[0].ToString() : o.m_DeferredModel ? "deferred" : "none";
                    var uv = o.m_UVs[0] != null && o.m_UVs[0].Length > 0 ? o.m_UVs[0][0].ToString() : o.m_DeferredModel ? "deferred" : "none";
                    var v = o.m_Vertices.Length > 0 ? o.m_Vertices[0].ToString() : o.m_DeferredModel ? "deferred" : "none";
                    var idx = o.m_SubMeshes.Count > 0 ? o.m_SubMeshes[0].IndexCount : -1;
                    return $"{o.bounds} ({o.vertexCount} verts, {idx} indices, v0 {v} c0 {c} uv0 {uv})";
                }
            return "?";
        }

        static void Describe(in DrawItem item)
        {
            if (!Trace.RenderDetailOn || Time.frameCount % 60 != 1) return;
            s_DrawDescriptions.Add($"  draw {s_DrawDescriptions.Count}: mesh {item.Mesh}/{item.Submesh} material '{item.Material?.name}' shader '{item.Material?.shader?.name}' queue {item.Queue} tex {item.MainTexture} color {item.Color} pos {item.Model.GetColumn(3)} scale {item.Model.lossyScale}{(item.ClipEnabled ? $" clip {item.Clip}" : "")} bounds {MeshBounds(item.Mesh)}");
        }

        static FrameBuilder()
        {
            PlayerLoopDriver.RegisterFrameRendering(Render);
            PlayerLoopDriver.Register(typeof(UnityEngine.PlayerLoop.PostLateUpdate.FinishFrameRendering), RenderLegacyFrame);
            // The frame's drawing ends after its end-of-frame callbacks. The next frame starts with
            // no active render texture, whether Update, LateUpdate or an end-of-frame callback left
            // one and whether a camera rendered, before EarlyUpdate (Unity 6000.0.71f1, windowed and
            // batchmode Editors on OpenGL Core and Vulkan: tests/projects/framestate active.*;
            // batchmode Metal: tests/projects/nativegfx metal.jsonl active.*). GL's matrices are
            // then those of the windowed Editor's last window drawing, a pixel matrix (framestate
            // matrices.early and outside.*; the windowed macOS Editor's nativegfx
            // metal-windowed.jsonl outside.* agree): the Game view's, Unbound's one window.
            // Batchmode Editors start from identity instead (matrices.early).
            PlayerLoopDriver.RegisterFrameCleanup(() =>
            {
                InDrawingFrame = false;
                if (RenderTexture.active != null || GraphicsTexture.ActiveStandalone != null) RenderTexture.active = null;
                Immediate.LoadScreenPixels();
            });
            UnityEngine.Rendering.OnDemandRendering.EnsureRegistered();
        }

        internal static void EnsureRegistered() { }

        static void RenderLegacyFrame()
        {
            if (!Compat.RenderingAfterPublicLoop) Render();
        }

        internal static long NextSequence() => s_Sequence++;

        internal static bool HasActiveListFilter => s_CollectingList.HasValue && s_ActiveListScratch != null;

        internal static bool TryMatchActiveListMaterial(Material material, out CameraContext.MaterialListMatch match)
        {
            var scratch = s_ActiveListScratch;
            if (!s_CollectingList.HasValue || scratch == null)
            {
                match = default;
                return false;
            }
            match = MatchMaterialForActiveList(material, s_CollectingList.Value, scratch);
            return true;
        }

        internal static CameraContext.MaterialListMatch MatchMaterialForActiveList(Material material, RenderQueueRange range, CameraContext.RendererListScratch scratch)
        {
            if (ReferenceEquals(material, scratch.LastMatchMaterial))
                return scratch.LastMatchResult;
            if (!scratch.MaterialMatch.TryGetValue(material, out var match))
            {
                int queue = material.QueueForDraw();
                bool outside = queue < range.lowerBound || queue > range.upperBound;
                int firstPass = -1;
                int passCount = 1;
                if (!outside)
                {
                    var shader = material.shader;
                    if (shader != null && shader.IsLodHidden)
                    {
                        outside = true;
                    }
                    else
                    {
                        var info = ShaderPassInfo.Of(shader);
                        if (info != null)
                        {
                            var passMatch = MatchListPasses(info, scratch);
                            outside = !passMatch.HasAny;
                            firstPass = passMatch.FirstPass;
                            passCount = passMatch.Count;
                        }
                    }
                }
                match = new CameraContext.MaterialListMatch
                {
                    Outside = outside,
                    Queue = queue,
                    FirstPass = firstPass,
                    PassCount = passCount,
                    HasDisabledPasses = HasDisabledTagPass(material, scratch.PassTags),
                };
                scratch.MaterialMatch[material] = match;
            }
            scratch.LastMatchMaterial = material;
            scratch.LastMatchResult = match;
            return match;
        }

        /// <summary>Reserves one zero-initialized slot at the end of <paramref name="into"/> so
        /// callers can populate <see cref="DrawItem"/> fields in place without a 350-byte stack copy.</summary>
        internal static ref DrawItem ReserveDrawItem(List<DrawItem> into)
        {
            int idx = into.Count;
            CollectionsMarshal.SetCount(into, idx + 1);
            return ref CollectionsMarshal.AsSpan(into)[idx];
        }

        /// <summary>Adds one draw per submesh/material pair of a mesh renderer.</summary>
        internal static void AddMeshDraws(Renderer renderer, Mesh mesh, Matrix4x4 model, Color color, CameraContext camera, List<DrawItem> into, Texture mainTexture = null,
            Dictionary<int, object> properties = null, int firstMaterial = 0, int materialCount = -1, DrawTint tint = DrawTint.None, bool fallbackSingleMaterial = false,
            DrawSetup? setup = null, int submeshOffset = 0, int submeshLimit = -1, bool staticBatched = false, int[] staticBatchSubmeshes = null,
            DrawPropertyBuffer typedProperties = null)
        {
            var materials = renderer.m_Materials;
            int end = materialCount < 0 ? materials.Length : Math.Min(materials.Length, firstMaterial + materialCount);
            if (end <= firstMaterial)
            {
                if (!fallbackSingleMaterial || firstMaterial != 0) return;
                end = 1;
            }
            int submeshes = Math.Max(1, mesh.subMeshCount);
            var activeScratch = s_ActiveListScratch;
            bool filterList = s_CollectingList.HasValue && activeScratch != null;
            var filterRange = filterList ? s_CollectingList.Value : default;
            bool checkWind = SpeedTreeWindSystem.HasWindTrees;
            bool windPrepared = !checkWind;
            bool plainMeshRenderer = renderer is MeshRenderer && renderer.HasNoPropertyBlocks;
            bool prepared = false;
            ulong meshHandle = 0;
            ulong texture = 0;
            float distance = 0f;
            SortLevel[] groups = null;
            int sortingLayer = 0;
            int sortingOrder = 0;
            for (int i = firstMaterial; i < end; i++)
            {
                var rawMaterial = i < materials.Length ? materials[i] : null;
                bool rawLive = rawMaterial is not null && !rawMaterial.m_Destroyed;
                CameraContext.MaterialListMatch rawMatch = default;
                if (filterList && rawLive)
                {
                    rawMatch = MatchMaterialForActiveList(rawMaterial, filterRange, activeScratch);
                    if (rawMatch.Outside) continue;
                }
                // PrepareSimpleWind updates the renderer's root property block before DrawnMaterial
                // builds or refreshes the per-block material copy for the first kept submesh.
                if (!windPrepared)
                {
                    windPrepared = true;
                    SpeedTreeWindSystem.PrepareSimpleWind(renderer);
                    if (plainMeshRenderer && renderer.m_PropertyBlock != null) plainMeshRenderer = false;
                }
                // A slot without a material, or whose material was destroyed, draws with the error
                // material, a slot beyond the sub-meshes too (measured for mesh, skinned mesh, sprite
                // and line renderers and a TextMesh's text: tests/projects/missingmaterial).
                Material material;
                int queue;
                bool preFiltered = false;
                if (plainMeshRenderer && rawLive)
                {
                    material = rawMaterial;
                    if (filterList)
                    {
                        queue = rawMatch.Queue;
                        preFiltered = !rawMatch.HasDisabledPasses;
                    }
                    else
                    {
                        material.ValidateDeferredEditorForDraw();
                        queue = material.renderQueue;
                    }
                }
                else
                {
                    material = renderer.DrawnMaterial(i, rawMaterial);
                    if (material == null) material = Material.Error;
                    if (filterList)
                    {
                        if (!rawLive)
                        {
                            var fallbackMatch = MatchMaterialForActiveList(material, filterRange, activeScratch);
                            if (fallbackMatch.Outside) continue;
                            queue = fallbackMatch.Queue;
                            preFiltered = !fallbackMatch.HasDisabledPasses;
                        }
                        else
                        {
                            queue = ReferenceEquals(material, rawMaterial) ? rawMatch.Queue : material.renderQueue;
                            preFiltered = ReferenceEquals(material, rawMaterial) && !rawMatch.HasDisabledPasses;
                        }
                    }
                    else
                    {
                        queue = material.renderQueue;
                    }
                }
                if (!prepared)
                {
                    prepared = true;
                    meshHandle = mesh.SyncFast();
                    texture = mainTexture != null ? TextureHandles.Of(mainTexture) : 0;
                    if (!s_CollectingShadows)
                    {
                        // A sprite sorts at its bounds' centre or, by its sort point, at its pivot (measured).
                        var center = renderer is SpriteRenderer sprite && sprite.m_SpriteSortPoint == SpriteSortPoint.Pivot
                            ? sprite.transform.position : renderer.BoundsFast.center;
                        distance = Distance(camera, center);
                    }
                    groups = GroupsOf(renderer, camera);
                    sortingLayer = renderer.m_SortingLayerID == 0 ? 0 : SortingLayer.GetLayerValueFromID(renderer.m_SortingLayerID);
                    sortingOrder = renderer.m_SortingOrder;
                }
                int localSubCount = submeshLimit > 0 ? submeshLimit : submeshes;
                int localSub = Math.Min(i - firstMaterial, localSubCount - 1);
                int submesh = staticBatchSubmeshes != null && localSub < staticBatchSubmeshes.Length
                    ? Math.Min(staticBatchSubmeshes[localSub], submeshes - 1)
                    : Math.Min(submeshOffset + localSub, submeshes - 1);
                Unbound.Runtime.Profiling.RenderStats.MeasureMesh(mesh, submesh, setup, out long tris, out long verts);
                uint sbIndexStart = 0;
                uint sbIndexCount = 0;
                if (staticBatched)
                {
                    var (idxStart, idxCount, baseV) = mesh.UploadedIndexRange(submesh);
                    if (baseV == 0 && idxCount > 0)
                    {
                        sbIndexStart = idxStart;
                        sbIndexCount = idxCount;
                    }
                }
                ref var dst = ref ReserveDrawItem(into);
                dst.Mesh = meshHandle;
                dst.Submesh = submesh;
                dst.StaticBatchIndexStart = sbIndexStart;
                dst.StaticBatchIndexCount = sbIndexCount;
                dst.Triangles = tris;
                dst.Vertices = verts;
                dst.Material = material;
                dst.Model = model;
                dst.Color = color;
                dst.Tint = tint;
                dst.MainTexture = texture;
                dst.Queue = queue;
                dst.SortingLayer = sortingLayer;
                dst.SortingOrder = sortingOrder;
                dst.Distance = distance;
                dst.Sequence = s_Sequence++;
                dst.Groups = groups;
                dst.Renderer = renderer;
                dst.Properties = properties;
                dst.TypedProperties = typedProperties;
                dst.Setup = setup;
                dst.PreFiltered = preFiltered;
            }
        }

        /// <summary>A renderer's draw without a mesh of its own: the stand-in vertices a vertex
        /// program tells apart by their id, counted and indexed by <paramref name="setup"/>,
        /// with one material and the draw's own values (an effect's output), as triangles, or
        /// points or lines.</summary>
        internal static void AddProceduralDraw(Renderer renderer, Material material, Matrix4x4 model, DrawSetup setup, Dictionary<int, object> properties,
            CameraContext camera, List<DrawItem> into, MeshTopology topology = MeshTopology.Triangles) =>
            AddRendererDraw(renderer, IndexedDraws.StandIn(topology), 0, material, model, setup, properties, camera, into);

        /// <summary>A renderer's draw of <paramref name="instances"/> instances of a submesh
        /// of a mesh that is not the renderer's own, with one material and the draw's own values:
        /// the vertex program tells the instances apart by their number (an effect's output of
        /// meshes).</summary>
        internal static void AddInstancedDraw(Renderer renderer, Mesh mesh, int subMesh, Material material, Matrix4x4 model, uint instances,
            Dictionary<int, object> properties, CameraContext camera, List<DrawItem> into) =>
            AddRendererDraw(renderer, mesh, subMesh, material, model, new DrawSetup { Instances = instances }, properties, camera, into);

        /// <summary>A renderer's draw of instances of a submesh of a mesh that is not the
        /// renderer's own, its counts read on the GPU from arguments at <paramref name="offset"/>
        /// bytes of buffer <paramref name="args"/> (DrawMeshInstancedIndirect's layout), with one
        /// material and the draw's own values (an effect's output of meshes through an indirect
        /// buffer).</summary>
        internal static void AddIndirectInstancedDraw(Renderer renderer, Mesh mesh, int subMesh, Material material, Matrix4x4 model, ulong args, int offset,
            Dictionary<int, object> properties, CameraContext camera, List<DrawItem> into) =>
            AddRendererDraw(renderer, mesh, subMesh, material, model, new DrawSetup { Instances = 1, Args = args, Offset = (uint)offset, Indexed = true }, properties, camera, into);

        static void AddRendererDraw(Renderer renderer, Mesh mesh, int subMesh, Material material, Matrix4x4 model, DrawSetup setup,
            Dictionary<int, object> properties, CameraContext camera, List<DrawItem> into)
        {
            Unbound.Runtime.Profiling.RenderStats.MeasureMesh(mesh, subMesh, setup, out long tris, out long verts);
            into.Add(new DrawItem
            {
                Mesh = mesh.Sync(),
                Submesh = subMesh,
                Triangles = tris,
                Vertices = verts,
                Material = material,
                Model = model,
                Color = Color.white,
                Queue = material.QueueForDraw(),
                SortingLayer = SortingLayer.GetLayerValueFromID(renderer.m_SortingLayerID),
                SortingOrder = renderer.m_SortingOrder,
                Distance = Distance(camera, renderer.bounds.center),
                Sequence = s_Sequence++,
                Groups = GroupsOf(renderer, camera),
                Renderer = renderer,
                Properties = properties,
                Setup = setup,
            });
        }

        /// <summary>Whether world bounds are at least partly inside the frustum of a view-projection
        /// matrix (OpenGL clip space). When <paramref name="allowEmpty"/> is true (the default for
        /// renderers that may not know their bounds), zero-extent bounds count as inside.</summary>
        internal static bool InFrustum(Matrix4x4 viewProjection, Bounds bounds, bool allowEmpty = true)
        {
            var e = bounds.extents;
            if (allowEmpty && e.x <= 0f && e.y <= 0f && e.z <= 0f) return true;
            var c = bounds.center;
            var m = viewProjection;
            for (int i = 0; i < 6; i++)
            {
                // Gribb-Hartmann planes: row 3 plus or minus rows 0, 1, 2.
                int row = i / 2;
                float sign = (i & 1) == 0 ? 1f : -1f;
                float a = m.m30 + sign * m[row, 0];
                float b = m.m31 + sign * m[row, 1];
                float d = m.m32 + sign * m[row, 2];
                float w = m.m33 + sign * m[row, 3];
                float distance = a * c.x + b * c.y + d * c.z + w;
                float radius = Mathf.Abs(a) * e.x + Mathf.Abs(b) * e.y + Mathf.Abs(d) * e.z;
                if (distance + radius < 0f) return false;
            }
            return true;
        }

        /// <summary>A camera's culling, as Unity's: a renderer is seen when its bounds touch the
        /// culling frustum (<c>Camera.cullingMatrix</c>) and lie within its layer's cull distance
        /// (<c>layerCullDistances</c>, along the view or, with <c>layerCullSpherical</c>, from the
        /// camera). Shadow casters are culled against the camera's frustum swept away from the light.</summary>
        internal readonly ref struct Culler
        {
            readonly Matrix4x4 m_Matrix;
            readonly Vector3 m_Position, m_Forward;
            readonly ReadOnlySpan<float> m_Distances;
            readonly bool m_Spherical;

            Culler(Matrix4x4 matrix, Vector3 position, Vector3 forward, ReadOnlySpan<float> distances, bool spherical)
            {
                m_Matrix = matrix;
                m_Position = position;
                m_Forward = forward;
                m_Distances = distances;
                m_Spherical = spherical;
            }

            /// <summary>The camera's culling: its view-projection (a culling matrix set from script
            /// does not cull the built-in pipeline's renders, measured: tests/projects/builtinfx
            /// culling_matrix).</summary>
            internal static Culler ForCamera(Camera camera, Vector3 position, Vector3 forward) =>
                new Culler(camera.projectionMatrix * camera.worldToCameraMatrix, position, forward, camera.layerCullDistances, camera.layerCullSpherical);

            internal static Culler ForContext(CameraContext context) =>
                new Culler(context.Projection * context.View, context.Position, context.Forward, context.LayerCullDistanceSpan, context.LayerCullSpherical);

            /// <summary>Renderers whose bounds are those Unity culls with (mesh, sprite and line
            /// renderers, tests/projects/animatorapi bounds.line.*, and an effect's renderer: its
            /// bounds are the ones its graph gives its systems, whatever its particles do) or cover
            /// everything they draw (particle renderers that can bound their draw); others are
            /// drawn whether culled or not (a trail's draw also expires its points and destroys it,
            /// so it is drawn even when culled). Animation culling reads the same visibility.</summary>
            internal static bool TrustsBounds(Renderer renderer) =>
                renderer.GetType() == typeof(MeshRenderer) || renderer is SpriteRenderer || renderer is UnityEngine.VFX.VFXRenderer ||
                renderer is LineRenderer ||
                renderer is SkinnedMeshRenderer skin && skin.HasMeasuredCullingBounds ||
                renderer is ParticleSystemRenderer particles && (particles.NothingToDraw || particles.CullingBoundsCoverDraw);

            /// <summary>Non-mutating variant of <see cref="TrustsBounds"/> used when registering
            /// renderers before any camera has reached them.</summary>
            internal static bool TrustsBoundsFast(Renderer renderer) =>
                renderer.GetType() == typeof(MeshRenderer) || renderer is SpriteRenderer || renderer is UnityEngine.VFX.VFXRenderer ||
                renderer is LineRenderer ||
                renderer is SkinnedMeshRenderer skin && skin.CachedHasMeasuredCullingBounds ||
                renderer is ParticleSystemRenderer particles && (particles.NothingToDraw || particles.CachedCullingBoundsCoverDraw);

            internal bool Sees(Renderer renderer)
            {
                if (renderer.NothingToDraw) return false;
                renderer.PrepareCullingBounds();
                var bounds = renderer.CullingBounds;
                return InFrustum(m_Matrix, bounds) && WithinLayerDistance(renderer, bounds);
            }

            bool WithinLayerDistance(Renderer renderer, Bounds bounds)
            {
                int layer = renderer.m_GameObject.m_Layer;
                float limit = layer < m_Distances.Length ? m_Distances[layer] : 0f;
                if (Compat.RenderingMeasured)
                {
                    if (limit == 0f) return true;
                    if (m_Spherical)
                    {
                        // Measured on Unity 6000.0.71f1 (tests/projects/lightlayershadowcull builtin.vis.*):
                        // spherical camera culling tests bounds.center against limit^2 when limit > 0
                        // and leaves casters/renderers unculled when limit <= 0 or NaN.
                        if (!(limit > 0f)) return true;
                        var diff = bounds.center - m_Position;
                        return !(diff.sqrMagnitude > limit * limit);
                    }
                    var e2 = bounds.extents;
                    var f2 = m_Forward;
                    float r2 = Mathf.Abs(f2.x) * e2.x + Mathf.Abs(f2.y) * e2.y + Mathf.Abs(f2.z) * e2.z;
                    return !(Vector3.Dot(bounds.center - m_Position, f2) - r2 > limit);
                }
                if (!(limit > 0f)) return true;
                var e = bounds.extents;
                if (m_Spherical) return (bounds.center - m_Position).magnitude - e.magnitude <= limit;
                var f = m_Forward;
                float radius = Mathf.Abs(f.x) * e.x + Mathf.Abs(f.y) * e.y + Mathf.Abs(f.z) * e.z;
                return Vector3.Dot(bounds.center - m_Position, f) - radius <= limit;
            }

            /// <summary>Whether a shadow caster can shade what the camera sees under a light: for a
            /// directional light, its bounds against the frustum planes the light does not cross
            /// inwards (the frustum swept towards the light); for a point or spot light, against
            /// the light's range. Per-layer shadow cull distances apply too.</summary>
            internal bool SeesCaster(Renderer renderer, Light light)
            {
                if (renderer.NothingToDraw) return false;
                renderer.PrepareCullingBounds();
                var bounds = renderer.CullingBounds;
                if (Compat.RenderingMeasured)
                {
                    if (!ShadowCasterCulling.WithinLayerDistance(m_Distances, m_Spherical, light, renderer.m_GameObject.m_Layer, bounds, m_Position, m_Forward))
                        return false;
                }
                else if (!WithinLayerDistance(renderer, bounds))
                {
                    return false;
                }
                var e = bounds.extents;
                if (e.x <= 0f && e.y <= 0f && e.z <= 0f) return true;
                if (light.type != LightType.Directional)
                {
                    float range = light.range;
                    return bounds.SqrDistanceUnchecked(light.transform.position) <= range * range;
                }
                var d = light.transform.forward;
                var c = bounds.center;
                var m = m_Matrix;
                for (int i = 0; i < 6; i++)
                {
                    int row = i / 2;
                    float sign = (i & 1) == 0 ? 1f : -1f;
                    var n = new Vector3(m.m30 + sign * m[row, 0], m.m31 + sign * m[row, 1], m.m32 + sign * m[row, 2]);
                    float w = m.m33 + sign * m[row, 3];
                    // The light carries a caster's shadow inwards across this plane: it cannot cull.
                    if (Vector3.Dot(n, d) > 0f) continue;
                    float radius = Mathf.Abs(n.x) * e.x + Mathf.Abs(n.y) * e.y + Mathf.Abs(n.z) * e.z;
                    if (Vector3.Dot(n, c) + w + radius < 0f) return false;
                }
                return true;
            }
        }

        /// <summary>A point's sort distance: squared from the camera, along its view, or along the
        /// custom axis (larger: drawn earlier among transparents).</summary>
        internal static float Distance(CameraContext camera, Vector3 point) => camera.Metric switch
        {
            DistanceMetric.Orthographic => Vector3.Dot(point - camera.Position, camera.Forward),
            DistanceMetric.CustomAxis => Vector3.Dot(point - camera.Position, camera.Axis),
            _ => (point - camera.Position).sqrMagnitude,
        };

        static readonly List<(string Name, Vector4 Value)> s_Lighting = new List<(string, Vector4)>();
        static readonly List<string> s_FrameKeywords = new List<string>();
        static readonly string[] s_FogKeywords = { "FOG_LINEAR", "FOG_EXP", "FOG_EXP2" };
        static int s_CameraCount;
        internal static int s_DrawCount;
        /// <summary>The render pipeline renders the player loop's cameras: their per-object motion
        /// vectors make the renderers' matrices the previous ones at the frame's end, as the
        /// built-in renderer's do (<see cref="EndFrameMotion"/>).</summary>
        static bool s_PlayerLoopPipeline;
        static ulong[] s_MaterialHandles = new ulong[256];

        /// <summary>From the frame's rendering until its end-of-frame callbacks and screenshot
        /// are done: reads of the screen outside it read another framebuffer in the Editor.</summary>
        [ThreadStatic]
        internal static bool InDrawingFrame;

        /// <summary>Cameras rendering now (built-in cameras, a pipeline's render loop and render
        /// requests): drawing outside them takes GL's matrices.</summary>
        static int s_CameraRenderings;
        internal static bool CameraRendering => s_CameraRenderings > 0;
        internal static void BeginCameraRendering()
        {
            s_CameraRenderings++;
            s_CameraRenderEpoch++;
        }
        internal static void EndCameraRendering() => s_CameraRenderings--;

        static readonly List<Camera> s_EditSingleCamera = new List<Camera>(1);
        static RenderTexture s_SrpSceneViewRT;

        static RenderTexture EnsureSrpSceneViewTarget(int width, int height)
        {
            width = Math.Max(1, width);
            height = Math.Max(1, height);
            if (s_SrpSceneViewRT != null && !s_SrpSceneViewRT.m_Destroyed
                && s_SrpSceneViewRT.width == width && s_SrpSceneViewRT.height == height)
                return s_SrpSceneViewRT;
            if (s_SrpSceneViewRT != null && !s_SrpSceneViewRT.m_Destroyed)
            {
                s_SrpSceneViewRT.Release();
                UnityEngine.Object.DestroyImmediate(s_SrpSceneViewRT);
            }
            s_SrpSceneViewRT = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
            {
                name = "__UnboundSceneViewRT",
                hideFlags = HideFlags.HideAndDontSave,
            };
            s_SrpSceneViewRT.Create();
            return s_SrpSceneViewRT;
        }

        internal static void ReleaseSrpSceneViewTarget()
        {
            if (s_SrpSceneViewRT != null && !s_SrpSceneViewRT.m_Destroyed)
            {
                s_SrpSceneViewRT.Release();
                UnityEngine.Object.DestroyImmediate(s_SrpSceneViewRT);
            }
            s_SrpSceneViewRT = null;
        }

        static bool s_LastScreenWasSceneView;

        internal static bool LastScreenWasSceneView
        {
            get => s_LastScreenWasSceneView;
            set => s_LastScreenWasSceneView = value;
        }

        /// <summary>Clears the screen target when transitioning from a Scene View screen frame to
        /// a Game View screen frame so the GPU's previous-screen seed never carries Scene View
        /// grid lines or skybox into Game cameras that keep color (Depth/Nothing clear flags),
        /// use partial viewport rects, or render only offscreen. Consecutive Game View frames and
        /// headless runs are completely unaffected.</summary>
        internal static bool ClearScreenIfLastWasSceneView()
        {
            if (!s_LastScreenWasSceneView) return false;
            s_LastScreenWasSceneView = false;
            var saved = GfxStream.Current;
            GfxStream.SetTarget(0);
            GfxStream.Viewport(new Rect(0f, 0f, Math.Max(1, Screen.width), Math.Max(1, Screen.height)));
            GfxStream.Scissor(null);
            GfxStream.Clear((byte)(GfxStream.ClearColor | GfxStream.ClearDepth | GfxStream.ClearStencil), Color.clear);
            GfxStream.Restore(saved);
            return true;
        }

        static bool s_SuppressEditOverlay;
        static bool s_PinLightingSceneMask;

        /// <summary>Renders a single Edit-mode frame to the live screen using the Editor Scene Camera
        /// (plus optional world-space grid and gizmos), without running Play-mode gameplay loops.</summary>
        internal static void RenderEditView(Camera editCamera)
        {
            if (editCamera == null) return;
            RenderWorldNative.InvalidateDynamicSync();
            InDrawingFrame = true;
            Camera.Internal_SetCurrent(null);
            s_DrawDescriptions.Clear();
            s_CameraCount = s_DrawCount = 0;
            Screen.BeginRendering();
            GfxStream.BeginFrame(Screen.width, Screen.height, QualitySettings.activeColorSpace, isSceneView: true);
            s_LastScreenWasSceneView = true;
            bool prevWireframe = GL.wireframe;
            RenderTexture prevTarget = editCamera.targetTexture;
            CameraClearFlags prevClearFlags = editCamera.clearFlags;
            ulong prevOverrideMask = editCamera.overrideSceneCullingMask;
            ulong prevLightSceneMask = LightingGlobals.ActiveSceneCullingMask;
            bool prevIsoLight = LightingGlobals.UsePrefabIsolationEnvironment;
            bool prevHeadlight = LightingGlobals.UseSceneHeadlight;
            Vector3 prevHeadlightDir = LightingGlobals.SceneHeadlightDirection;
            bool prevSuppressFog = LightingGlobals.SuppressFog;
            bool prevSuppressOverlay = s_SuppressEditOverlay;
            RenderTexture srpTarget = null;
            try
            {
                GfxStream.SyncDefaultRenderingLayer();
                DynamicGI.FlushPendingEnvironmentUpdate();
                RenderSettings.ResolvePendingAutoSkyboxProbe();
                ulong contextMask = 0UL, stageMask = 0UL;
                bool wantsGreyedInContext = EditorHooks.IsEditorLoaded
                    && EditorHooks.Current.IsPrefabStageInContextGreyedOut(out contextMask, out stageMask);
                // Two-pass depth-preserving greyed context runs on Built-in RP. Under SRP/URP,
                // base cameras clear internal attachments and overwrite targetTexture on FinalBlit,
                // so keep the combined InContext mask in a single pass instead of erasing context.
                bool greyedInContext = wantsGreyedInContext && GraphicsSettings.currentRenderPipeline == null;
                if (wantsGreyedInContext && !greyedInContext)
                    Unbound.Runtime.Stubs.Ignored("PrefabStage.InContext.GreyedOut.SRP", "SRP/URP renders In-Context Prefab Stage with combined scene mask instead of two-pass greyed desaturation");
                LightingGlobals.ActiveSceneCullingMask = greyedInContext ? contextMask : editCamera.EffectiveSceneCullingMask;
                LightingGlobals.UsePrefabIsolationEnvironment = !greyedInContext
                    && EditorHooks.IsEditorLoaded && EditorHooks.Current.UsePrefabStageIsolationLighting;
                LightingGlobals.UseSceneHeadlight = !EditModeView.SceneLighting;
                LightingGlobals.SceneHeadlightDirection = -editCamera.transform.forward;
                LightingGlobals.SuppressFog = !EditModeView.ShowFog;
                EmitLightingGlobals();
                EmitFrameGlobals();
                if (!EditModeView.ShowAnimatedMaterials)
                {
                    GfxStream.GlobalVector("_Time", Vector4.zero);
                    GfxStream.GlobalVector("_SinTime", Vector4.zero);
                    GfxStream.GlobalVector("_CosTime", Vector4.one);
                }
                ReflectionProbe.UpdateRealtime();

                if (EditModeView.ShadingMode == 1)
                    GL.wireframe = true;

                // In Edit mode, lay out root Canvas RectTransforms and uGUI meshes before Scene View
                // renders using the Game View's resolution when known (matching the Unity Editor so
                // Scene View shows Canvases at Game View proportions). In Play mode, the Play loop
                // already laid out Canvases at Game View resolution; never re-drive them at Scene
                // View's size.
                if (!Application.isPlaying)
                {
                    int gvW = EditModeView.GameViewportWidth;
                    int gvH = EditModeView.GameViewportHeight;
                    bool pushGameSize = gvW >= 64 && gvH >= 64 && (gvW != Screen.width || gvH != Screen.height);
                    var prevCanvasScreen = pushGameSize ? Screen.PushTemporarySize(gvW, gvH) : default;
                    try
                    {
                        CanvasSystem.DriveRootRects();
                        Canvas.ForceUpdateCanvases();
                        CanvasSystem.UpdateDepths();
                    }
                    finally
                    {
                        if (pushGameSize) Screen.PopTemporarySize(prevCanvasScreen);
                    }
                }

                if (greyedInContext)
                {
                    // Two-pass In-Context GreyedOut render:
                    // 1) Context pass -> color + depth into single-sample intermediate RT.
                    // 2) Native GPU desaturate/dim pass (color-only; depth preserved).
                    // 3) Active Prefab Stage pass (clearFlags = Nothing) + Scene View overlay -> blit to screen.
                    var ctxTarget = EnsureSrpSceneViewTarget(Screen.width, Screen.height);
                    RenderGreyedInContextIntoTarget(editCamera, ctxTarget, contextMask, stageMask, automatic: true);
                    editCamera.targetTexture = prevTarget;
                    GfxStream.SetGlFlag(GfxStream.CameraWireframe, false);
                    Graphics.Blit(ctxTarget, (RenderTexture)null);
                }
                else
                {
                    // URP/HDRP SceneView cameras (CameraType.SceneView) expect a non-null targetTexture
                    // (mirroring the Unity Editor's offscreen SceneView RenderTexture).
                    if (GraphicsSettings.currentRenderPipeline != null)
                    {
                        srpTarget = EnsureSrpSceneViewTarget(Screen.width, Screen.height);
                        editCamera.targetTexture = srpTarget;
                    }

                    s_EditSingleCamera.Clear();
                    s_EditSingleCamera.Add(editCamera);
                    bool srp = RenderPipelineCameras(s_EditSingleCamera);
                    if (srp)
                    {
                        s_CameraCount += 1;
                        GL.wireframe = prevWireframe;
                        // Draw Editor Scene View grid, selection highlights, collider wireframes, and
                        // interactive transform gizmos directly onto the SRP SceneView target so they
                        // depth-test cleanly against URP geometry before blitting to screen.
                        var savedGizmoState = GfxStream.Current;
                        GfxStream.SetTarget(srpTarget != null ? TextureHandles.Of(srpTarget) : 0);
                        GfxStream.Camera(editCamera.worldToCameraMatrix, editCamera.projectionMatrix, Camera.CubeFaceInvertFlag(editCamera, editCamera.worldToCameraMatrix));
                        GfxStream.Viewport(new Rect(0f, 0f, srpTarget != null ? srpTarget.width : Screen.width, srpTarget != null ? srpTarget.height : Screen.height));
                        EditModeView.DrawOverlay(editCamera);
                        GfxStream.Restore(savedGizmoState);
                        if (srpTarget != null)
                        {
                            editCamera.targetTexture = prevTarget;
                            GfxStream.SetGlFlag(GfxStream.CameraWireframe, false);
                            Graphics.Blit(srpTarget, (RenderTexture)null);
                        }
                    }
                    else
                    {
                        if (srpTarget != null)
                            editCamera.targetTexture = prevTarget;
                        PlanScreenStacks(s_EditSingleCamera);
                        RenderCamera(editCamera, true);
                        s_StackNeeds.Clear();
                        s_SingleSampleStacks.Clear();
                    }
                }
                s_EditSingleCamera.Clear();
                EndScreenStack();
                EndFrameMotion();
                GraphicsFences.MarkSubmitted(synchronous: false);
            }
            finally
            {
                s_SuppressEditOverlay = prevSuppressOverlay;
                LightingGlobals.ActiveSceneCullingMask = prevLightSceneMask;
                LightingGlobals.UsePrefabIsolationEnvironment = prevIsoLight;
                LightingGlobals.UseSceneHeadlight = prevHeadlight;
                LightingGlobals.SceneHeadlightDirection = prevHeadlightDir;
                LightingGlobals.SuppressFog = prevSuppressFog;
                editCamera.targetTexture = prevTarget;
                editCamera.clearFlags = prevClearFlags;
                editCamera.overrideSceneCullingMask = prevOverrideMask;
                GL.wireframe = prevWireframe;
                GfxStream.EndFrame();
                Immediate.Queued.Clear();
                Culling.EndFrame();
                RenderTexture.CollectTemporaries();
                GpuHandleLease.DrainPendingReleases();
                InDrawingFrame = false;
            }
        }

        static readonly Comparison<Camera> s_CompareGameCameras = (a, b) =>
        {
            int rt = b.RendersOffscreen.CompareTo(a.RendersOffscreen);
            return rt != 0 ? rt : a.depth.CompareTo(b.depth);
        };

        /// <summary>Renders the active scene Game camera(s) and Screen Space Overlay canvases
        /// directly to the live viewport while in Edit mode (when the Game tab is active).</summary>
        internal static void RenderEditGameView()
        {
            RenderWorldNative.InvalidateDynamicSync();
            InDrawingFrame = true;
            Camera.Internal_SetCurrent(null);
            s_DrawDescriptions.Clear();
            s_CameraCount = s_DrawCount = 0;
            Screen.BeginRendering();
            GfxStream.BeginFrame(Screen.width, Screen.height, QualitySettings.activeColorSpace);
            ClearScreenIfLastWasSceneView();
            try
            {
                GfxStream.SyncDefaultRenderingLayer();
                DynamicGI.FlushPendingEnvironmentUpdate();
                RenderSettings.ResolvePendingAutoSkyboxProbe();
                EmitLightingGlobals();
                EmitFrameGlobals();
                ReflectionProbe.UpdateRealtime();

                int targetDisplay = EditModeView.GameViewDisplay;
                var cameras = Camera.CollectActive();
                bool hasOnScreenCamera = false;
                for (int i = cameras.Count - 1; i >= 0; i--)
                {
                    var c = cameras[i];
                    if (c == null || (!c.RendersOffscreen && c.targetDisplay != targetDisplay))
                        cameras.RemoveAt(i);
                    else if (!c.RendersOffscreen)
                        hasOnScreenCamera = true;
                }
                cameras.Sort(s_CompareGameCameras);

                CanvasSystem.DriveRootRects();
                Canvas.ForceUpdateCanvases();
                CanvasSystem.UpdateDepths();
                OverlayPanels?.SyncScreenLayout();
                if (cameras.Count == 0)
                {
                    GL.Clear(true, true, new Color(0.14f, 0.16f, 0.20f, 1f));
                }
                else
                {
                    bool srp = RenderPipelineCameras(cameras);
                    if (srp) s_CameraCount += cameras.Count;
                    else
                    {
                        PlanScreenStacks(cameras);
                        for (int i = 0; i < cameras.Count; i++)
                            RenderCamera(cameras[i], true);
                        s_StackNeeds.Clear();
                        s_SingleSampleStacks.Clear();
                    }
                    EndScreenStack();
                    if (!hasOnScreenCamera)
                    {
                        var saved = GfxStream.Current;
                        GfxStream.SetTarget(0);
                        GfxStream.Viewport(new Rect(0f, 0f, Math.Max(1, Screen.width), Math.Max(1, Screen.height)));
                        GfxStream.Scissor(null);
                        GfxStream.Clear((byte)(GfxStream.ClearColor | GfxStream.ClearDepth | GfxStream.ClearStencil), new Color(0.14f, 0.16f, 0.20f, 1f));
                        GfxStream.Restore(saved);
                    }
                    if (!srp || !SupportedRenderingFeatures.active.rendersUIOverlay || s_CameraCount == 0)
                        DrawOverlayCanvases(null);
                }
                if (cameras.Count == 0)
                    DrawOverlayCanvases(null);

                EndFrameMotion();
                GraphicsFences.MarkSubmitted(synchronous: false);
            }
            finally
            {
                GfxStream.EndFrame();
                Immediate.Queued.Clear();
                Culling.EndFrame();
                RenderTexture.CollectTemporaries();
                GpuHandleLease.DrainPendingReleases();
                InDrawingFrame = false;
            }
        }

        /// <summary>Renders a list of cameras into an explicit offscreen <see cref="RenderTexture"/>
        /// for on-demand MCP screenshot captures (works in both windowed and headless GPU modes).</summary>
        static void RenderGreyedInContextIntoTarget(
            Camera editCamera,
            RenderTexture target,
            ulong contextMask,
            ulong stageMask,
            bool automatic)
        {
            bool prevAllowHdr = editCamera.allowHDR;
            bool prevAllowMsaa = editCamera.allowMSAA;
            bool prevPinLightMask = s_PinLightingSceneMask;
            try
            {
                // Render both context and stage passes directly into `target` (bypassing any
                // HDR/MSAA intermediate whose resolve blits color-only and clears depth on Pass 2)
                // so hardware depth occlusion from context geometry in front of the prefab stays intact.
                if (!GraphicsFormatUtility.IsHDRFormat(target.graphicsFormat))
                    editCamera.allowHDR = false;
                if (target.antiAliasing <= 1)
                    editCamera.allowMSAA = false;

                editCamera.targetTexture = target;
                editCamera.overrideSceneCullingMask = contextMask;
                s_SuppressEditOverlay = true;
                s_PinLightingSceneMask = true;
                RenderCamera(editCamera, automatic, restoreActive: !automatic);

                GfxStream.DesaturateTarget(TextureHandles.Of(target), 0.14f, 0.56f, new Color(0.16f, 0.19f, 0.24f, 0.22f));

                editCamera.overrideSceneCullingMask = stageMask;
                editCamera.clearFlags = CameraClearFlags.Nothing;
                LightingGlobals.ActiveSceneCullingMask = contextMask | stageMask;
                EmitLightingGlobals();
                s_SuppressEditOverlay = false;
                RenderCamera(editCamera, automatic, restoreActive: !automatic);
            }
            finally
            {
                editCamera.allowHDR = prevAllowHdr;
                editCamera.allowMSAA = prevAllowMsaa;
                s_PinLightingSceneMask = prevPinLightMask;
            }
        }

        internal static void RenderCamerasToTarget(List<Camera> cameras, RenderTexture target, bool drawOverlayCanvases)
        {
            if (target == null) return;
            RenderWorldNative.InvalidateDynamicSync();
            bool prevInDrawing = InDrawingFrame;
            var prevActive = RenderTexture.SaveActive();
            var prevCamera = Camera.current;
            var prevStream = GfxStream.Current;
            ulong prevLightSceneMask = LightingGlobals.ActiveSceneCullingMask;
            bool prevIsoLight = LightingGlobals.UsePrefabIsolationEnvironment;
            bool prevHeadlight = LightingGlobals.UseSceneHeadlight;
            Vector3 prevHeadlightDir = LightingGlobals.SceneHeadlightDirection;
            bool prevSuppressFog = LightingGlobals.SuppressFog;
            bool prevWireframe = GL.wireframe;
            bool prevSuppressOverlay = s_SuppressEditOverlay;
            InDrawingFrame = true;
            try
            {
                GfxStream.BeginOffscreenFrame(QualitySettings.activeColorSpace);
                GfxStream.SyncDefaultRenderingLayer();
                DynamicGI.FlushPendingEnvironmentUpdate();
                RenderSettings.ResolvePendingAutoSkyboxProbe();

                bool isSingleEditorCam = cameras.Count == 1 && EditModeView.IsRenderingEditorCamera(cameras[0]);
                ulong contextMask = 0UL, stageMask = 0UL;
                bool wantsGreyedInContext = isSingleEditorCam
                    && EditorHooks.IsEditorLoaded
                    && EditorHooks.Current.IsPrefabStageInContextGreyedOut(out contextMask, out stageMask);
                bool greyedInContext = wantsGreyedInContext && GraphicsSettings.currentRenderPipeline == null;
                if (wantsGreyedInContext && !greyedInContext)
                    Unbound.Runtime.Stubs.Ignored("PrefabStage.InContext.GreyedOut.SRP", "SRP/URP renders In-Context Prefab Stage with combined scene mask instead of two-pass greyed desaturation");
                if (isSingleEditorCam)
                {
                    LightingGlobals.ActiveSceneCullingMask = greyedInContext ? contextMask : cameras[0].EffectiveSceneCullingMask;
                    LightingGlobals.UsePrefabIsolationEnvironment = !greyedInContext
                        && EditorHooks.IsEditorLoaded && EditorHooks.Current.UsePrefabStageIsolationLighting;
                    LightingGlobals.UseSceneHeadlight = !EditModeView.SceneLighting;
                    LightingGlobals.SceneHeadlightDirection = -cameras[0].transform.forward;
                    LightingGlobals.SuppressFog = !EditModeView.ShowFog;
                    if (EditModeView.ShadingMode == 1)
                        GL.wireframe = true;
                }
                EmitLightingGlobals();
                EmitFrameGlobals();
                if (isSingleEditorCam && !EditModeView.ShowAnimatedMaterials)
                {
                    GfxStream.GlobalVector("_Time", Vector4.zero);
                    GfxStream.GlobalVector("_SinTime", Vector4.zero);
                    GfxStream.GlobalVector("_CosTime", Vector4.one);
                }

                var savedTargets = new RenderTexture[cameras.Count];
                for (int i = 0; i < cameras.Count; i++)
                {
                    savedTargets[i] = cameras[i].targetTexture;
                    cameras[i].targetTexture = target;
                }
                CameraClearFlags savedEditClear = isSingleEditorCam ? cameras[0].clearFlags : default;
                ulong savedEditMask = isSingleEditorCam ? cameras[0].overrideSceneCullingMask : 0UL;
                bool resizedScreen = drawOverlayCanvases && (target.width != Screen.width || target.height != Screen.height);
                var prevScreenSize = resizedScreen ? Screen.PushTemporarySize(target.width, target.height) : default;
                bool driveCanvases = drawOverlayCanvases || (isSingleEditorCam && !Application.isPlaying)
                    || (!isSingleEditorCam && cameras.Count > 0);
                try
                {
                    if (driveCanvases)
                    {
                        CanvasSystem.DriveRootRects();
                        Canvas.ForceUpdateCanvases();
                        CanvasSystem.UpdateDepths();
                    }
                    if (drawOverlayCanvases)
                        OverlayPanels?.SyncScreenLayout();
                    if (cameras.Count == 0)
                    {
                        RenderTexture.active = target;
                        GL.Clear(true, true, new Color(0.14f, 0.16f, 0.20f, 1f));
                    }
                    else if (greyedInContext)
                    {
                        RenderTexture.active = target;
                        GL.Clear(true, true, Color.clear);
                        RenderGreyedInContextIntoTarget(cameras[0], target, contextMask, stageMask, automatic: false);
                    }
                    else
                    {
                        // Clear pooled offscreen screenshot targets before camera rendering so a
                        // camera with Depth/Nothing clear flags or a partial rect never inherits
                        // stale pixels (e.g. from a prior Scene View capture).
                        RenderTexture.active = target;
                        GL.Clear(true, true, Color.clear);
                        bool srp = RenderPipelineCameras(cameras);
                        if (srp)
                        {
                            if (isSingleEditorCam)
                            {
                                GL.wireframe = prevWireframe;
                                var editCam = cameras[0];
                                var savedGizmoState = GfxStream.Current;
                                GfxStream.SetTarget(TextureHandles.Of(target));
                                GfxStream.Camera(editCam.worldToCameraMatrix, editCam.projectionMatrix, Camera.CubeFaceInvertFlag(editCam, editCam.worldToCameraMatrix));
                                GfxStream.Viewport(new Rect(0f, 0f, target.width, target.height));
                                EditModeView.DrawOverlay(editCam);
                                GfxStream.Restore(savedGizmoState);
                            }
                        }
                        else
                        {
                            for (int i = 0; i < cameras.Count; i++)
                                RenderCamera(cameras[i], automatic: false, restoreActive: true);
                        }
                    }
                    if (drawOverlayCanvases)
                    {
                        RenderTexture.active = target;
                        DrawOverlayCanvases(null, UISubset.All, target);
                    }
                }
                finally
                {
                    if (isSingleEditorCam)
                    {
                        cameras[0].clearFlags = savedEditClear;
                        cameras[0].overrideSceneCullingMask = savedEditMask;
                    }
                    s_SuppressEditOverlay = prevSuppressOverlay;
                    LightingGlobals.ActiveSceneCullingMask = prevLightSceneMask;
                    LightingGlobals.UsePrefabIsolationEnvironment = prevIsoLight;
                    LightingGlobals.UseSceneHeadlight = prevHeadlight;
                    LightingGlobals.SceneHeadlightDirection = prevHeadlightDir;
                    LightingGlobals.SuppressFog = prevSuppressFog;
                    GL.wireframe = prevWireframe;
                    for (int i = 0; i < cameras.Count; i++)
                        cameras[i].targetTexture = savedTargets[i];
                    if (resizedScreen)
                        Screen.PopTemporarySize(prevScreenSize);
                    if (driveCanvases && !isSingleEditorCam)
                    {
                        CanvasSystem.DriveRootRects();
                        Canvas.ForceUpdateCanvases();
                        CanvasSystem.UpdateDepths();
                    }
                    if (resizedScreen)
                        OverlayPanels?.SyncScreenLayout();
                }
                GfxStream.Flush();
                Native.SpriteBatchEndFrame();
                Immediate.Queued.Clear();
                Culling.EndFrame();
            }
            finally
            {
                Camera.Internal_SetCurrent(prevCamera);
                RenderTexture.RestoreActive(prevActive);
                GfxStream.Restore(prevStream);
                InDrawingFrame = prevInDrawing;
            }
        }

        static void Render()
        {
            RenderWorldNative.InvalidateDynamicSync();
            InDrawingFrame = true;
            Camera.Internal_SetCurrent(null);
            s_DrawDescriptions.Clear();
            s_CameraCount = s_DrawCount = 0;
            // A frame OnDemandRendering does not render (the interval latched when the frame
            // began) draws nothing on the screen and presents nothing: no screen camera, overlay
            // canvas or OnGUI. The cameras that render into textures still render, with their
            // callbacks (measured: tests/projects/coreapis).
            bool screen = UnityEngine.Rendering.OnDemandRendering.RendersThisFrame;
            Screen.BeginRendering();
            if (screen)
            {
                GfxStream.BeginFrame(Screen.width, Screen.height, QualitySettings.activeColorSpace);
                ClearScreenIfLastWasSceneView();
            }
            else GfxStream.BeginOffscreenFrame(QualitySettings.activeColorSpace);
            GfxStream.SyncDefaultRenderingLayer();
            DynamicGI.FlushPendingEnvironmentUpdate();
            RenderSettings.ResolvePendingAutoSkyboxProbe();
            if (GraphicsSettings.currentRenderPipeline == null) EmitLightingGlobals();
            EmitFrameGlobals();
            ReflectionProbe.UpdateRealtime();

            int gameDisplay = EditorSession.InteractiveEditMode ? EditModeView.GameViewDisplay : 0;
            var cameras = Camera.CollectActive();
            // The Editor's Game view shows Display 1 (or the selected Game View display): screen
            // cameras of other displays do not render at all (measured: tests/projects/display, no OnPreRender either).
            cameras.RemoveAll(c => !c.RendersOffscreen && c.targetDisplay != gameDisplay);
            if (!screen)
            {
                cameras.RemoveAll(c => !c.RendersOffscreen);
                if (GraphicsSettings.currentRenderPipeline != null) WarnOnDemandPipelineOnce();
            }
            cameras.Sort((a, b) =>
            {
                int rt = b.RendersOffscreen.CompareTo(a.RendersOffscreen);
                return rt != 0 ? rt : a.depth.CompareTo(b.depth);
            });
            // A scriptable pipeline renders the cameras itself; else the built-in one does.
            long tPipe = StageProfile.BeginTimestamp();
            bool srp = RenderPipelineCameras(cameras);
            if (srp) s_CameraCount += cameras.Count;
            else
            {
                PlanScreenStacks(cameras);
                foreach (var camera in cameras) RenderCamera(camera, true);
                s_StackNeeds.Clear();
                s_SingleSampleStacks.Clear();
            }
            if (tPipe != 0L) StageProfile.AddRenderPipelineTicks(System.Diagnostics.Stopwatch.GetTimestamp() - tPipe, srp);

            // Overlay canvases: a pixel-space camera over the whole screen, drawn last (unless the
            // pipeline draws them).
            EndScreenStack();
            if (screen && (!srp || !SupportedRenderingFeatures.active.rendersUIOverlay || s_CameraCount == 0))
                DrawOverlayCanvases(null);
            TraceFrame();
            EndFrameMotion();
            if (cameras.Count > 0) GraphicsFences.MarkSubmitted(synchronous: false);
            if (screen) GfxStream.EndFrame();
            else
            {
                GfxStream.Flush();
                Native.SpriteBatchEndFrame();
            }
            Immediate.Queued.Clear();
            Culling.EndFrame();
            RenderTexture.CollectTemporaries();
            GpuHandleLease.DrainPendingReleases();
        }

        /// <summary>The player loop's cameras (sorted, offscreen ones first) through the active
        /// render pipeline; false when there is none. As the engine does, the cameras that render
        /// into textures go to the pipeline in a call of their own before the ones on the screen
        /// (URP draws overlay UI in the last base camera of a call: in one list with an offscreen
        /// camera after it, the UI would be lost). Their renderer lists' per-object motion
        /// vectors keep the renderers' matrices at the frame's end (<see cref="s_PlayerLoopPipeline"/>).</summary>
        internal static bool RenderPipelineCameras(List<Camera> cameras)
        {
            GfxStream.SyncDefaultRenderingLayer();
            int offscreen = 0;
            foreach (var c in cameras) if (c.RendersOffscreen) offscreen++;
            s_PlayerLoopPipeline = true;
            try
            {
                if (offscreen > 0 && offscreen < cameras.Count)
                {
                    bool srp = RenderPipelineManager.Render(cameras.GetRange(0, offscreen));
                    if (srp) RenderPipelineManager.Render(cameras.GetRange(offscreen, cameras.Count - offscreen));
                    return srp;
                }
                return RenderPipelineManager.Render(cameras);
            }
            finally
            {
                s_PlayerLoopPipeline = false;
            }
        }

        internal static bool s_WarnedForcedMotionVectors;

        static void WarnForcedMotionVectorsOnce()
        {
            if (s_WarnedForcedMotionVectors) return;
            s_WarnedForcedMotionVectors = true;
            Debug.LogWarning("Unbound: FilteringSettings.forceAllMotionVectorObjects is not measured; such a renderer list draws every " +
                             "object it matches, without the engine's previous matrices (unity_MatrixPreviousM is the material's or global value).");
        }

        static bool s_WarnedOnDemandPipeline;

        /// <summary>The measurement covers the built-in pipeline only.</summary>
        static void WarnOnDemandPipelineOnce()
        {
            if (s_WarnedOnDemandPipeline) return;
            s_WarnedOnDemandPipeline = true;
            Debug.LogWarning("Unbound: OnDemandRendering with a scriptable render pipeline is not measured; on frames that do not render, " +
                             "only the cameras that render into textures go to the pipeline.");
        }

        /// <summary>What the frame sets once for its cameras (measured: tests/projects/builtinfx
        /// quality.globals.*, a change from script shows the next frame): unity_ShadowColor (the
        /// subtractive shadow color, linear in a linear project) and the billboard keyword of
        /// the quality level.</summary>
        static void EmitFrameGlobals()
        {
            var shadow = RenderSettings.subtractiveShadowColor;
            if (QualitySettings.activeColorSpace == ColorSpace.Linear) shadow = shadow.linear;
            Shader.SetGlobalVector("unity_ShadowColor", shadow);
            if (QualitySettings.billboardsFaceCameraPosition) Shader.EnableKeyword("BILLBOARD_FACE_CAMERA_POS");
            else Shader.DisableKeyword("BILLBOARD_FACE_CAMERA_POS");
        }

        static readonly Vector4 s_UnboundedMin = new Vector4(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity, 0f);
        static readonly Vector4 s_UnboundedMax = new Vector4(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity, 0f);

        /// <summary>The lighting environment's built-in variables (ambient probe, fog, main
        /// light) and fog keywords, for what renders next. <paramref name="srp"/>: for a render
        /// pipeline's draws, whose renderers without a reflection probe get the default reflection
        /// over an unbounded box in both slots (measured: tests/projects/urp
        /// per-object-constants.jsonl).</summary>
        internal static void EmitLightingGlobals(bool srp = false)
        {
            s_Lighting.Clear();
            s_FrameKeywords.Clear();
            LightingGlobals.Collect(s_Lighting, s_FrameKeywords);
            foreach (var (name, value) in s_Lighting) GfxStream.GlobalVector(name, value);
            foreach (var fog in s_FogKeywords) GfxStream.Keyword(fog, s_FrameKeywords.Contains(fog));
            // Renderers outside every reflection probe reflect the default reflection (a black
            // cube when the scene has none).
            ulong handle = TextureHandles.Of(ReflectionProbe.defaultTexture);
            // The lighting settings' reflection intensity scales what it gives.
            var decode = ReflectionProbe.defaultTextureHDRDecodeValues;
            GfxStream.GlobalTexture("unity_SpecCube0", handle);
            GfxStream.GlobalTexture("unity_SpecCube1", handle);
            GfxStream.GlobalVector("unity_SpecCube0_HDR", decode);
            GfxStream.GlobalVector("unity_SpecCube1_HDR", decode);
            if (srp)
            {
                GfxStream.GlobalVector("unity_SpecCube0_BoxMin", s_UnboundedMin);
                GfxStream.GlobalVector("unity_SpecCube0_BoxMax", s_UnboundedMax);
                GfxStream.GlobalVector("unity_SpecCube0_ProbePosition", Vector4.zero);
                GfxStream.GlobalVector("unity_SpecCube1_BoxMin", s_UnboundedMin);
                GfxStream.GlobalVector("unity_SpecCube1_BoxMax", s_UnboundedMax);
                GfxStream.GlobalVector("unity_SpecCube1_ProbePosition", Vector4.zero);
            }
            // Weight 1: the built-in shaders' probe blending keeps the first cubemap alone.
            else GfxStream.GlobalVector("unity_SpecCube0_BoxMin", new Vector4(0f, 0f, 0f, 1f));
            // A renderer without a lightmap keeps its lightmapScaleOffset's default.
            GfxStream.GlobalVector("unity_LightmapST", s_IdentityScaleOffset);
        }

        static readonly Vector4 s_IdentityScaleOffset = new Vector4(1f, 1f, 0f, 0f);

        /// <summary>Screen-space overlay canvases over the screen (with no camera at all, the
        /// screen keeps the previous frame or starts transparent black). A pipeline draws them into
        /// its own target (<paramref name="camera"/> set), one <see cref="UISubset"/> at a time:
        /// uGUI's canvases with UI Toolkit's panels, and IMGUI (Unity 6000.0 UISubset:
        /// UIToolkit_UGUI "includes UI Toolkit and uGUI", LowLevel "includes IMGUI"; URP 17 draws
        /// the two in separate passes, so a list draws only its subset). In the built-in pipeline
        /// (<paramref name="camera"/> null), canvases and UI Toolkit panels emit first, then the
        /// full-screen target and viewport are bound before <c>OnGUI</c> runs so immediate draws
        /// (<c>GL</c>, <c>Graphics.DrawTexture</c>, <c>Graphics.DrawMeshNow</c>) paint over overlay
        /// UI and interleave with <c>GUI.*</c> (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/onguiimmediate).</summary>
        internal static void DrawOverlayCanvases(Camera camera, UISubset subset = UISubset.All, RenderTexture target = null)
        {
            bool ui = (subset & UISubset.UIToolkit_UGUI) != 0, lowLevel = (subset & UISubset.LowLevel) != 0;
            bool resizedScreen = target != null && (target.width != Screen.width || target.height != Screen.height);
            var prevScreenSize = resizedScreen ? Screen.PushTemporarySize(target.width, target.height) : default;
            try
            {
                if (target != null && ui)
                {
                    if (resizedScreen)
                        CanvasSystem.DriveRootRects();
                    Canvas.ForceUpdateCanvases();
                    if (resizedScreen)
                        OverlayPanels?.SyncScreenLayout();
                }

                int rtW = target != null ? target.width : Screen.width;
                int rtH = target != null ? target.height : Screen.height;
                ulong rtHandle = target != null ? TextureHandles.Of(target) : 0;
                bool intoTarget = camera != null || target != null;
                var fullScreen = new Rect(0, 0, rtW, rtH);
                var ortho = Matrix4x4.Ortho(0, rtW, 0, rtH, -100000f, 100000f);

                if (ui)
                {
                    long tOv = StageProfile.BeginTimestamp();
                    s_Items.Clear();
                    foreach (var source in Sources)
                    {
                        if (source is not CanvasSystem) continue;
                        try { source.CollectOverlayDraws(s_Items); }
                        catch (Exception e) { Debug.LogException(e); }
                    }
                    if (tOv != 0L) StageProfile.AddOverlayCollectTicks(System.Diagnostics.Stopwatch.GetTimestamp() - tOv);
                    var panels = OverlayPanels;
                    if (Unbound.Runtime.Trace.RenderOn && Time.frameCount % 60 == 1)
                        Unbound.Runtime.Trace.Render($"overlay canvases for {(camera != null ? camera.name : "the screen")} ({subset}): {s_Items.Count} draws");
                    if (s_Items.Count > 0 || (panels != null && panels.Any))
                    {
                        if (camera != null)
                        {
                            var saved = GfxStream.Current;
                            GfxStream.Viewport(fullScreen);
                            if (SpriteMasking.HasStencilOnCurrentTarget())
                                GfxStream.Clear(GfxStream.ClearStencil, Color.black);
                            GfxStream.Camera(Matrix4x4.identity, ortho, GfxStream.CameraOverlay);
                            EmitOverlayItems(panels, true, in ortho);
                            GfxStream.Restore(saved);
                        }
                        else
                        {
                            SetupCamera(rtHandle, fullScreen, CameraClearFlags.Nothing, Color.clear,
                                Matrix4x4.identity, ortho, GfxStream.CameraOverlay);
                            if (SpriteMasking.HasStencilOnCurrentTarget())
                                GfxStream.Clear(GfxStream.ClearStencil, Color.black);
                            EmitOverlayItems(panels, intoTarget, in ortho);
                        }
                    }
                    if (tOv != 0L) StageProfile.AddOverlayTicks(System.Diagnostics.Stopwatch.GetTimestamp() - tOv);
                }

                if (lowLevel && GuiDispatch.HasBehaviours)
                {
                    long tGui = StageProfile.BeginTimestamp();
                    if (camera != null)
                    {
                        var saved = GfxStream.Current;
                        GfxStream.Viewport(fullScreen);
                        GfxStream.Camera(Matrix4x4.identity, ortho, GfxStream.CameraOverlay);
                        try { GuiDispatch.RunAndEmit(); }
                        catch (Exception e) { Debug.LogException(e); }
                        GfxStream.Restore(saved);
                    }
                    else
                    {
                        SetupCamera(rtHandle, fullScreen, CameraClearFlags.Nothing, Color.clear,
                            Matrix4x4.identity, ortho, GfxStream.CameraOverlay);
                        try { GuiDispatch.RunAndEmit(); }
                        catch (Exception e) { Debug.LogException(e); }
                    }
                    if (tGui != 0L) StageProfile.AddImguiTicks(System.Diagnostics.Stopwatch.GetTimestamp() - tGui);
                }
                else if (lowLevel)
                {
                    // When the last OnGUI behaviour is disabled or destroyed without changing
                    // GUIUtility.keyboardControl, clear GUIUtility.textFieldInput on Linux 6000.0.
                    Input.BeginImguiRepaint();
                    Input.EndImguiRepaint();
                }
            }
            finally
            {
                if (resizedScreen)
                {
                    Screen.PopTemporarySize(prevScreenSize);
                    if (ui)
                    {
                        CanvasSystem.DriveRootRects();
                        Canvas.ForceUpdateCanvases();
                        OverlayPanels?.SyncScreenLayout();
                    }
                }
            }
        }

        /// <summary>UI Toolkit's screen panels, drawn among the overlay canvases by sorting order (a
        /// panel before the first canvas of a higher order, after canvases of its order).</summary>
        internal interface IOverlayPanels
        {
            bool Any { get; }
            void Begin();
            /// <summary>Draws the panels not drawn yet whose sorting order is below
            /// <paramref name="maxPriority"/>, into the current target or the screen.</summary>
            void RenderBefore(float maxPriority, bool intoCurrentTarget);
            /// <summary>Re-applies PanelSettings and validates layout for screen-space runtime
            /// panels so their scale and root rect match the current <see cref="Screen.width"/>
            /// and <see cref="Screen.height"/>.</summary>
            void SyncScreenLayout();
        }

        internal static IOverlayPanels OverlayPanels;

        /// <summary>The collected overlay canvas draws with UI Toolkit panels (null: none) sorted
        /// among them.</summary>
        static void EmitOverlayItems(IOverlayPanels panels, bool intoCurrentTarget, in Matrix4x4 ortho)
        {
            if (panels == null)
            {
                EmitOverlaySlice(0, s_Items.Count, in ortho);
                return;
            }
            panels.Begin();
            int from = 0;
            for (int i = 0; i < s_Items.Count; i++)
            {
                if (i > 0 && s_Items[i].SortingOrder == s_Items[i - 1].SortingOrder) continue;
                EmitOverlaySlice(from, i, in ortho);
                from = i;
                panels.RenderBefore(s_Items[i].SortingOrder, intoCurrentTarget);
            }
            EmitOverlaySlice(from, s_Items.Count, in ortho);
            panels.RenderBefore(float.MaxValue, intoCurrentTarget);
        }

        /// <summary>Emits ScreenSpaceOverlay canvas draws in [<paramref name="from"/>..<paramref name="to"/>)
        /// with <c>unity_ObjectToWorld</c> set to identity and <c>UNITY_MATRIX_P</c> set to
        /// <c>ortho * rootCanvas.localToWorldMatrix</c> (matching Unity 6000.0.71f1), so shaders
        /// that transform canvas-local vertices by <c>unity_ObjectToWorld</c> and a canvas-to-world
        /// matrix (or derive pixel scale from <c>UNITY_MATRIX_P</c>) match Unity.</summary>
        static void EmitOverlaySlice(int from, int to, in Matrix4x4 ortho)
        {
            if (from >= to) return;
            var items = CollectionsMarshal.AsSpan(s_Items);
            int runStart = from;
            while (runStart < to)
            {
                var canvasToWorld = items[runStart].Model;
                int runEnd = runStart + 1;
                while (runEnd < to && items[runEnd].Model.Equals(canvasToWorld))
                    runEnd++;
                for (int j = runStart; j < runEnd; j++)
                    items[j].Model = Matrix4x4.identity;
                GfxStream.Camera(Matrix4x4.identity, ortho * canvasToWorld, GfxStream.CameraOverlay);
                EmitItems(runStart, runEnd);
                runStart = runEnd;
            }
        }

        /// <summary>OnRenderObject on every script with it.</summary>
        internal static void InvokeOnRenderObject() => SendToAll(m => m.OnRenderObject);

        /// <summary>What a camera shows on its far plane (after the sky: argument false) and on its
        /// near plane (after the transparent objects: true), VideoPlayers' camera modes (measured:
        /// tests/projects/video).</summary>
        internal static Action<Camera, bool> CameraPlanes;
        /// <summary>VideoPlayer's camera far and near planes collected into SRP renderer lists
        /// (set by VideoPlayer when configured under a render pipeline asset; null until then).</summary>
        internal static Action<CameraContext, uint, FilteringSettings, List<DrawItem>> SrpCameraPlanes;

        /// <summary>The skybox sphere mesh (single-pass / procedural / cubemap / panoramic skyboxes).</summary>
        static Mesh s_SkyboxMesh;
        /// <summary>The 6-submesh skybox cube mesh (6-pass background/skybox shaders such as Skybox/6 Sided).</summary>
        static Mesh s_SkyboxCubeMesh;

        /// <summary>Whether <paramref name="material"/> qualifies as a background/skybox material
        /// (renderQueue &lt;= Background, RenderType=Background, PreviewType=Skybox, or shader name
        /// containing "Skybox"), matching Unity 6000.0.71f1.</summary>
        internal static bool IsBackgroundSkyboxMaterial(Material material)
        {
            if (material == null) return false;
            if (material.SilentRenderQueue() <= 1000) return true;
            if (string.Equals(material.SilentSubShaderTag("RenderType"), "Background", StringComparison.Ordinal))
                return true;
            if (string.Equals(material.SilentSubShaderTag("PreviewType"), "Skybox", StringComparison.Ordinal))
                return true;
            var shader = material.shader;
            return shader != null && shader.name != null && shader.name.Contains("Skybox", StringComparison.Ordinal);
        }

        /// <summary>Returns the active pass count of <paramref name="material"/> without emitting
        /// stub warnings, and whether the skybox should be drawn as a 6-face cube (one pass per
        /// face) rather than the skybox sphere mesh.</summary>
        internal static bool UseSixFaceSkybox(Material material, out int passCount)
        {
            passCount = 0;
            if (material == null) return false;
            var shader = material.shader;
            if (shader == null) return false;
            var active = shader.ActiveSubShader(null, null);
            passCount = active != null
                ? active.Passes.Count
                : Unbound.Runtime.ShaderPassInfo.Of(shader)?.Passes.Count ?? 1;
            return passCount == 6 && IsBackgroundSkyboxMaterial(material);
        }

        /// <summary>Whether pass <paramref name="pass"/> of a non-6-face skybox shader is eligible
        /// to draw in the skybox pass (untagged, Always, Vertex, or ForwardBase LightMode).</summary>
        internal static bool IsSkyboxPassEligible(Shader shader, int pass)
        {
            if (shader == null) return false;
            return IsSkyboxPassEligible(shader.ActiveSubShader(null, null), Unbound.Runtime.ShaderPassInfo.Of(shader), pass);
        }

        static bool IsSkyboxPassEligible(Unbound.Runtime.ShaderDeclarations.SubShader active, Unbound.Runtime.ShaderPassInfo info, int pass)
        {
            string lightMode = null;
            if (active != null && (uint)pass < (uint)active.Passes.Count)
            {
                active.Passes[pass].TryGetValue("LightMode", out lightMode);
            }
            else if (info != null && (uint)pass < (uint)info.Passes.Count)
            {
                info.Passes[pass].Tags?.TryGetValue("LightMode", out lightMode);
            }
            return string.IsNullOrEmpty(lightMode)
                || string.Equals(lightMode, "Always", StringComparison.OrdinalIgnoreCase)
                || string.Equals(lightMode, "Vertex", StringComparison.OrdinalIgnoreCase)
                || string.Equals(lightMode, "ForwardBase", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Builds the skybox projection matrix with infinite-far depth mapping so perspective
        /// skies render at the far plane without clipping corners or occluding scene geometry.
        /// Orthographic cameras start from identity (keeping m00=1, m11=1, m33=1 regardless of
        /// aspect or custom projection), matching Unity 6000.0.71f1 (tests/projects/skybox6sided
        /// ortho.far1.*, ortho.wide.*, srp.customMatrices.orthoCam.*).</summary>
        internal static Matrix4x4 BuildSkyboxProjection(Camera camera, in Matrix4x4 currentProjection)
        {
            Matrix4x4 skyProj;
            if (camera.orthographic)
            {
                skyProj = Matrix4x4.identity;
            }
            else
            {
                skyProj = (currentProjection.m00 == 0f && currentProjection.m11 == 0f)
                    ? camera.projectionMatrix
                    : currentProjection;
            }
            float skyNear = MathF.Max(camera.nearClipPlane, 1e-4f) * 0.01f;
            skyProj.m20 = 0f;
            skyProj.m21 = 0f;
            skyProj.m22 = -1f;
            skyProj.m23 = -2f * skyNear;
            skyProj.m30 = 0f;
            skyProj.m31 = 0f;
            skyProj.m32 = -1f;
            if (!camera.orthographic) skyProj.m33 = 0f;
            return skyProj;
        }

        /// <summary>The sky the camera sees (its Skybox's, else RenderSettings.skybox). Background
        /// materials with 6 passes (such as Skybox/6 Sided) draw one face of a unit cube per pass
        /// (0=+Z, 1=-Z, 2=+X, 3=-X, 4=+Y, 5=-Y); other skybox materials draw on the subdivided sky
        /// sphere (<see cref="SkyboxTriangles"/>). Non-stereo skybox draws keep the active device
        /// view matrix and apply <paramref name="customProjection"/> when non-orthographic
        /// (tests/projects/skybox6sided srp.customMatrices.*).</summary>
        internal static void DrawSkybox(Camera camera, Matrix4x4? customView = null, Matrix4x4? customProjection = null)
        {
            var material = Skybox.Of(camera);
            if (material == null || camera == null) return;
            bool sixFace = UseSixFaceSkybox(material, out int passCount);
            var saved = GfxStream.Current;
            var skyView = saved.View;
            var skyProj = BuildSkyboxProjection(camera, customProjection ?? saved.Projection);
            float radius = MathF.Max(camera.farClipPlane, 1f) * 10f;
            var model = Matrix4x4.TRS(camera.transform.position, Quaternion.identity, new Vector3(radius, radius, radius));
            ulong materialHandle = material.Sync();
            var skyProps = SkyboxLightProperties(camera, material);
            GfxStream.Camera(skyView, skyProj, saved.Flags);
            try
            {
                if (sixFace)
                {
                    var cube = s_SkyboxCubeMesh ??= SkyboxCubeMesh();
                    ulong meshHandle = cube.Sync();
                    for (int face = 0; face < 6; face++)
                    {
                        Unbound.Runtime.Profiling.RenderStats.NextDrawMesh(cube, face);
                        GfxStream.Draw(meshHandle, face, materialHandle, face, model, Color.white,
                            properties: skyProps);
                    }
                }
                else
                {
                    var mesh = s_SkyboxMesh ??= SkyboxMesh();
                    ulong meshHandle = mesh.Sync();
                    if (passCount <= 1)
                    {
                        Unbound.Runtime.Profiling.RenderStats.NextDrawMesh(mesh, 0);
                        GfxStream.Draw(meshHandle, 0, materialHandle, 0, model, Color.white,
                            properties: skyProps);
                    }
                    else
                    {
                        var shader = material.shader;
                        var active = shader?.ActiveSubShader(null, null);
                        var info = active == null && shader != null ? Unbound.Runtime.ShaderPassInfo.Of(shader) : null;
                        for (int pass = 0; pass < passCount; pass++)
                        {
                            if (!IsSkyboxPassEligible(active, info, pass)) continue;
                            Unbound.Runtime.Profiling.RenderStats.NextDrawMesh(mesh, 0);
                            GfxStream.Draw(meshHandle, 0, materialHandle, pass, model, Color.white,
                                properties: skyProps);
                        }
                    }
                }
            }
            finally
            {
                GfxStream.Camera(saved.View, saved.Projection, saved.Flags, saved.NearClip, saved.FarClip, saved.HasClipPlanes);
            }
        }

        /// <summary>The sky draw's light vectors, refilled for each draw (the stream reads them when
        /// the draw is written).</summary>
        static readonly Dictionary<int, object> s_SkyLight = new Dictionary<int, object>();

        internal static Dictionary<int, object> SkyboxLightProperties(Camera camera, Material material)
        {
            // The sky's sun is RenderSettings.sun (SkySun), under the built-in pipeline and a
            // render pipeline alike, which need not be the main light the globals hold: without
            // one, the direction (0, 0, -1) and no colour (tests/projects/rendersettingssun,
            // tests/projects/urpsunscenes).
            var sun = LightingGlobals.SkySun();
            var toSun = sun != null ? -sun.transform.forward : LightingGlobals.SkyWithoutSun;
            // The ambient projection leaves out the light's colour, whatever the sky's shader
            // (Compat.SkyAmbientWithoutLightColor).
            var color = sun == null || (camera.m_EnvironmentCapture && Compat.SkyAmbientWithoutLightColor)
                ? Vector4.zero
                : (Vector4)sun.FinalColor(QualitySettings.activeColorSpace == ColorSpace.Linear);
            SetSkyVector(s_WorldSpaceLightPos0Id, new Vector4(toSun.x, toSun.y, toSun.z, 0f));
            SetSkyVector(s_LightColor0Id, color);
            return s_SkyLight;
        }

        /// <summary>Boxes a sky vector again only when it changed.</summary>
        static void SetSkyVector(int id, Vector4 value)
        {
            if (s_SkyLight.TryGetValue(id, out var held) && held is Vector4 old && old.Equals(value)) return;
            s_SkyLight[id] = value;
        }

        /// <summary>The sky mesh's first triangles: an octahedron's.</summary>
        static readonly Vector3[] s_SkyOctahedron =
        {
            new Vector3(0, 1, 0), new Vector3(0, 0, -1), new Vector3(1, 0, 0),
            new Vector3(0, 1, 0), new Vector3(1, 0, 0), new Vector3(0, 0, 1),
            new Vector3(0, 1, 0), new Vector3(0, 0, 1), new Vector3(-1, 0, 0),
            new Vector3(0, 1, 0), new Vector3(-1, 0, 0), new Vector3(0, 0, -1),
            new Vector3(0, -1, 0), new Vector3(1, 0, 0), new Vector3(0, 0, -1),
            new Vector3(0, -1, 0), new Vector3(0, 0, 1), new Vector3(1, 0, 0),
            new Vector3(0, -1, 0), new Vector3(-1, 0, 0), new Vector3(0, 0, 1),
            new Vector3(0, -1, 0), new Vector3(0, 0, -1), new Vector3(-1, 0, 0),
        };

        /// <summary>The middle of two points of the unit sphere, on the sphere.</summary>
        static Vector3 SkyMiddle(Vector3 a, Vector3 b)
        {
            float x = a.x * 0.5f + b.x * 0.5f, y = a.y * 0.5f + b.y * 0.5f, z = a.z * 0.5f + b.z * 0.5f;
            float length = Mathf.Sqrt(x * x + y * y + z * z);
            return new Vector3(x / length, y / length, z / length);
        }

        static float SkyDistance(Vector3 a, Vector3 b)
        {
            float x = a.x - b.x, y = a.y - b.y, z = a.z - b.z;
            return x * x + y * y + z * z;
        }

        /// <summary>The sky mesh's triangles, three points each: an octahedron whose triangles
        /// are split in four three times, edge midpoints pushed onto the unit sphere, then
        /// twice more near the horizon, where a triangle with no corner higher or lower than a
        /// limit (a half, then a quarter) is cut across the two edges that climb most into a
        /// triangle and a quadrilateral, the latter halved along its shorter diagonal. The
        /// procedural sky computes its colours per vertex: the mesh shows in what it draws
        /// (matches the Unity 6000.0.71f1 Editor: tests/projects/bakedbuffers sky, the faces a
        /// bake takes; every vertex a camera's sky shows in tests/projects/urp `sky-mesh.jsonl`
        /// is one of the mesh's).</summary>
        internal static List<Vector3> SkyboxTriangles()
        {
            var points = new List<Vector3>(s_SkyOctahedron);
            for (int pass = 0; pass < 3; pass++)
            {
                var old = points;
                points = new List<Vector3>(old.Count * 4);
                for (int t = 0; t < old.Count; t += 3)
                {
                    Vector3 a = old[t], b = old[t + 1], c = old[t + 2];
                    Vector3 ab = SkyMiddle(a, b), bc = SkyMiddle(b, c), ca = SkyMiddle(a, c);
                    points.AddRange(new[] { a, ab, ca, ab, b, bc, bc, ca, ab, c, ca, bc });
                }
            }
            for (int pass = 0; pass < 2; pass++)
            {
                float limit = pass == 0 ? 0.5f : 0.25f;
                var old = points;
                points = new List<Vector3>(old.Count * 2);
                for (int t = 0; t < old.Count; t += 3)
                {
                    Vector3 a = old[t], b = old[t + 1], c = old[t + 2];
                    if (Mathf.Max(Mathf.Max(Mathf.Abs(a.y), Mathf.Abs(b.y)), Mathf.Abs(c.y)) > limit)
                    {
                        points.Add(a); points.Add(b); points.Add(c);
                        continue;
                    }
                    // The corner opposite the edge that climbs least stays whole.
                    float ab = Mathf.Abs(b.y - a.y), bc = Mathf.Abs(b.y - c.y), ca = Mathf.Abs(c.y - a.y);
                    Vector3 apex, first, second;
                    if (bc > ab && ca > ab) (apex, first, second) = (c, a, b);
                    else if (ab > bc && ca > bc) (apex, first, second) = (a, b, c);
                    else (apex, first, second) = (b, c, a);
                    Vector3 m1 = SkyMiddle(apex, first), m2 = SkyMiddle(apex, second);
                    points.Add(apex); points.Add(m1); points.Add(m2);
                    if (SkyDistance(m2, first) <= SkyDistance(m1, second))
                        points.AddRange(new[] { m2, m1, first, m2, first, second });
                    else
                        points.AddRange(new[] { m1, first, second, m2, m1, second });
                }
            }
            return points;
        }

        static Mesh SkyboxMesh()
        {
            var vertices = new List<Vector3>();
            var index = new Dictionary<Vector3, int>();
            var triangles = new List<int>();
            foreach (var v in SkyboxTriangles())
            {
                if (!index.TryGetValue(v, out var i))
                {
                    index[v] = i = vertices.Count;
                    vertices.Add(v);
                }
                triangles.Add(i);
            }
            Mesh mesh;
            using (ObjectRegistry.AsAssets()) mesh = new Mesh { name = "Unbound Skybox", indexFormat = UnityEngine.Rendering.IndexFormat.UInt32 };
            mesh.SetVertices(vertices);
            mesh.SetTriangles(triangles, 0);
            return mesh;
        }

        /// <summary>Six-submesh inward-facing unit cube for 6-pass skybox shaders (such as
        /// Skybox/6 Sided), matching Unity 6000.0.71f1 face placement and UV orientation:
        /// submesh 0 = Front (+Z), 1 = Back (-Z), 2 = Left (+X), 3 = Right (-X), 4 = Up (+Y),
        /// 5 = Down (-Y).</summary>
        internal static Mesh SkyboxCubeMesh()
        {
            var vertices = new Vector3[24]
            {
                // Submesh / Pass 0: Front (+Z)
                new Vector3(-1f,  1f,  1f), new Vector3( 1f,  1f,  1f), new Vector3( 1f, -1f,  1f), new Vector3(-1f, -1f,  1f),
                // Submesh / Pass 1: Back (-Z)
                new Vector3( 1f,  1f, -1f), new Vector3(-1f,  1f, -1f), new Vector3(-1f, -1f, -1f), new Vector3( 1f, -1f, -1f),
                // Submesh / Pass 2: Left (+X)
                new Vector3( 1f,  1f,  1f), new Vector3( 1f,  1f, -1f), new Vector3( 1f, -1f, -1f), new Vector3( 1f, -1f,  1f),
                // Submesh / Pass 3: Right (-X)
                new Vector3(-1f,  1f, -1f), new Vector3(-1f,  1f,  1f), new Vector3(-1f, -1f,  1f), new Vector3(-1f, -1f, -1f),
                // Submesh / Pass 4: Up (+Y)
                new Vector3(-1f,  1f, -1f), new Vector3( 1f,  1f, -1f), new Vector3( 1f,  1f,  1f), new Vector3(-1f,  1f,  1f),
                // Submesh / Pass 5: Down (-Y)
                new Vector3(-1f, -1f,  1f), new Vector3( 1f, -1f,  1f), new Vector3( 1f, -1f, -1f), new Vector3(-1f, -1f, -1f),
            };
            var uvs = new Vector2[24];
            var colors = new Color32[24];
            var white = new Color32(255, 255, 255, 255);
            for (int face = 0; face < 6; face++)
            {
                int b = face * 4;
                uvs[b + 0] = new Vector2(0f, 1f);
                uvs[b + 1] = new Vector2(1f, 1f);
                uvs[b + 2] = new Vector2(1f, 0f);
                uvs[b + 3] = new Vector2(0f, 0f);
                colors[b + 0] = white;
                colors[b + 1] = white;
                colors[b + 2] = white;
                colors[b + 3] = white;
            }
            Mesh mesh;
            using (ObjectRegistry.AsAssets()) mesh = new Mesh { name = "Unbound Skybox Cube", subMeshCount = 6 };
            mesh.vertices = vertices;
            mesh.uv = uvs;
            mesh.colors32 = colors;
            for (int face = 0; face < 6; face++)
            {
                int b = face * 4;
                mesh.SetTriangles(new[] { b, b + 1, b + 2, b, b + 2, b + 3 }, face, false);
            }
            mesh.bounds = new Bounds(Vector3.zero, new Vector3(2f, 2f, 2f));
            return mesh;
        }

        static void FillContext(CameraContext context, Camera camera)
        {
            var t = camera.transform;
            context.Camera = camera;
            context.Position = t.position;
            context.Forward = t.forward;
            context.View = camera.worldToCameraMatrix;
            context.StripShadowPass = false;
            context.StripShadowSrp = false;
            context.StripShadowLight = null;
            context.StripShadowView = Matrix4x4.identity;
            context.Projection = camera.projectionMatrix;
            context.Viewport = camera.pixelRect;
            context.Orthographic = camera.orthographic;
            context.NearClip = camera.nearClipPlane;
            context.FarClip = camera.farClipPlane;
            context.FieldOfView = camera.fieldOfView;
            context.CameraToWorld = camera.cameraToWorldMatrix;
            context.HasClipPlanes = !camera.HasCustomProjection;
            context.HasExactCullingClips = !camera.HasCustomProjection && !camera.HasCustomWorldToCamera;
            context.CanvasCopies = 1;
            context.SnapshotCulling(camera);
            ComputeFarPlaneRays(camera, context.Projection, out context.FarRay0, out context.FarRay1, out context.FarRay2, out context.FarRay3);
            context.SortLike(camera);
        }

        internal static CameraContext ContextOf(Camera camera)
        {
            var context = new CameraContext();
            FillContext(context, camera);
            return context;
        }

        internal static readonly List<string> s_PassTagScratch = new List<string>();
        static readonly Dictionary<string, string[]> s_SinglePassTagArrays = new Dictionary<string, string[]>(StringComparer.Ordinal);
        static string[] s_MultiPassTagScratch = Array.Empty<string>();

        static string[] PassTagArrayFor(List<string> tags)
        {
            if (tags.Count == 1)
            {
                string key = tags[0] ?? "";
                if (!s_SinglePassTagArrays.TryGetValue(key, out var single))
                    s_SinglePassTagArrays[key] = single = new[] { key };
                return single;
            }
            if (s_MultiPassTagScratch.Length != tags.Count)
                s_MultiPassTagScratch = new string[tags.Count];
            for (int i = 0; i < tags.Count; i++) s_MultiPassTagScratch[i] = tags[i];
            return s_MultiPassTagScratch;
        }

        static (bool HasAny, int FirstPass, int Count) MatchListPasses(ShaderPassInfo info, CameraContext.RendererListScratch scratch)
        {
            if (scratch.PassMatch.TryGetValue(info, out var cached)) return cached;
            int first = -1;
            int count = 0;
            var taggedScratch = scratch.TaggedScratch;
            taggedScratch.Clear();
            var passTags = scratch.PassTags;
            for (int m = 0; m < passTags.Count; m++)
            {
                var mode = passTags[m];
                for (int p = 0; p < info.Passes.Count; p++)
                {
                    if (!info.CanDraw(p) || info.LightMode(p) != mode) continue;
                    if (!taggedScratch.Contains(p))
                    {
                        taggedScratch.Add(p);
                        if (first < 0) first = p;
                        count++;
                    }
                    break;
                }
            }
            var result = (count > 0, first, count);
            scratch.PassMatch[info] = result;
            return result;
        }

        /// <summary>The queue range of the renderer list collecting draws (with the LightModes in
        /// the active scratch's <see cref="CameraContext.RendererListScratch.PassTags"/>); null outside one.</summary>
        static RenderQueueRange? s_CollectingList;
        static bool s_CollectingShadows;

        /// <summary>Whether a renderer list leaves out a draw of this material and queue: the queue
        /// is outside its range, the shader is hidden by its LOD, or none of the shader's passes has
        /// one of the list's LightModes.</summary>
        internal static bool OutsideList(Material material, int queue, RenderQueueRange range, List<string> lightModes)
        {
            if (queue < range.lowerBound || queue > range.upperBound) return true;
            var shader = material.shader;
            if (shader != null && shader.IsLodHidden) return true;
            var info = ShaderPassInfo.Of(shader);
            if (info == null) return false;
            var active = s_ActiveListScratch;
            if (active != null && ReferenceEquals(lightModes, active.PassTags))
                return !MatchListPasses(info, active).HasAny;
            return !info.HasPassFor(lightModes);
        }

        /// <summary>Returns true when every material in <paramref name="materials"/> is live and
        /// excluded by the active renderer list's queue range, shader LOD, or LightMode pass tags,
        /// allowing plain <see cref="MeshRenderer"/>s to skip matrix/mesh setup before
        /// <see cref="AddMeshDraws"/>.</summary>
        internal static bool ActiveListDropsAll(Material[] materials)
        {
            var scratch = s_ActiveListScratch;
            if (!s_CollectingList.HasValue || scratch == null) return false;
            var range = s_CollectingList.Value;
            for (int i = 0; i < materials.Length; i++)
            {
                var mat = materials[i];
                if (mat is null || mat.m_Destroyed) return false;
                if (!MatchMaterialForActiveList(mat, range, scratch).Outside) return false;
            }
            return true;
        }

        /// <summary>While a renderer list collects draws: whether it leaves out a draw of this
        /// material at the material's queue, so a renderer can skip building its geometry for a
        /// draw the list discards.</summary>
        internal static bool CollectingListDrops(Material material) =>
            s_CollectingList is RenderQueueRange range && material != null && s_ActiveListScratch != null
            && OutsideList(material, material.QueueForDraw(), range, s_ActiveListScratch.PassTags);

        /// <summary>
        /// A renderer list: the culled renderers' draws whose queue, layer, rendering layer and
        /// sorting layer pass the filter, sorted by the criteria, each drawing its passes whose
        /// LightMode is one of the list's (or the override material's pass).
        /// </summary>
        /// <param name="shadows">A shadow caster list: renderers that cast shadows (with
        /// ShadowsOnly ones), else renderers drawn normally (without ShadowsOnly ones).</param>
        internal static void DrawRendererList(CullingData data, DrawingSettings drawing, FilteringSettings filtering, List<ShaderTagId> passNames, ShadowObjectsFilter? shadows = null,
            RendererLists.TaggedStates tagged = null, int shadowLight = -1, int shadowSplit = -1, ShadowSplitData shadowCulling = default)
        {
            if (data.Camera == null || (!data.Camera.m_EnvironmentCapture && data.Camera.cullingMask != 0))
                StaticBatchingUtility.CombineSceneStaticIfNeeded();
            // The draws' merged properties live until the list is written.
            using var pooled = DrawPropertyPool.Begin();
            var sorting = drawing.sortingSettings;
            using var contextScope = RentContextForRendererList(data.Camera, in sorting, data.CanvasCopies);
            var context = contextScope.Context;
            var stripLight = shadows.HasValue && shadowLight >= 0 && shadowLight < data.Lights.Length
                ? data.Lights[shadowLight].light : null;
            ShadowCasterCulling.SplitCullContext splitCull = default;
            if (shadows.HasValue)
            {
                splitCull = ShadowCasterCulling.SplitCullContext.Create(data, shadowLight, shadowSplit, in shadowCulling,
                    stripLight, data.LayerCullDistancesSnapshot, data.CameraLayerCullSpherical,
                    data.Parameters.origin, ShadowCasterCulling.CameraForward(data));
            }
            using var stripShadows = new StripShadowScope(context, shadows.HasValue, stripLight, srp: true);
            SpriteMasking.Begin(data.Camera, context);

            var scratch = RentListScratch();
            var prevScratch = s_ActiveListScratch;
            var prevCollecting = s_CollectingList;
            var prevShadows = s_CollectingShadows;
            s_ActiveListScratch = scratch;
            try
            {
                var listItems = scratch.Items;
                var passTags = scratch.PassTags;
                var range = filtering.renderQueueRange;
                var layers = filtering.sortingLayerRange;
                bool allLayers = layers == SortingLayerRange.all;
                // All non-BRG renderers (MeshRenderer, Terrain, SkinnedMeshRenderer, queued draws,
                // canvases) belong to default batch layer 0 (mask bit 1 << 0). Lists with bit 0
                // cleared (for example URP GPU occlusion culling's second pass using
                // BatchLayer.InstanceCullingIndirectMask) draw only matching BRG batches.
                bool includeDefaultBatchLayer = !Compat.RenderingMeasured || (filtering.batchLayerMask & 1u) != 0;
                // Only draws whose material has a pass with one of the list's LightModes (the override
                // material then draws them instead).
                for (int i = 0; i < passNames.Count; i++) passTags.Add(passNames[i].name);

                const PerObjectData UnsupportedNativePerObject = PerObjectData.MotionVectors;
                bool isShadowsFastCandidate = shadows.HasValue && data.UsedNativeCull
                    && RenderWorldNative.HasDrawTable && s_ShadowSlotCacheDepth == 0 && !GfxStream.HasActiveScissorOrPendingDrawState
                    && drawing.overrideMaterial == null && drawing.overrideShader == null && tagged == null
                    && !splitCull.Excluded && allLayers && includeDefaultBatchLayer
                    && !SortingGroup.HasAnyActive
                    && (sorting.criteria & (SortingCriteria.BackToFront | SortingCriteria.RendererPriority)) == 0
                    && (drawing.perObjectData & (PerObjectData.LightData | PerObjectData.LightIndices | PerObjectData.Lightmaps | PerObjectData.LightProbe | PerObjectData.LightProbeProxyVolume | PerObjectData.ReflectionProbes | PerObjectData.ReflectionProbeData | PerObjectData.MotionVectors)) == 0
                    && !Trace.RenderDetailOn
                    && passTags.Count > 0
                    && !(Compat.RenderingMeasured && filtering.excludeMotionVectorObjects)
                    && s_ShadowmaskLight == null;
                if (isShadowsFastCandidate
                    && RenderRegistry.Renderers.EnsureNativeSynced()
                    && TryDrawShadowListNative(data, in drawing, in filtering, in splitCull, passTags, shadows.Value, shadowLight, shadowSplit, context, scratch))
                    return;

                bool isVisibleFastCandidate = !shadows.HasValue && data.UsedNativeCull && data.VisibleSlotCount > 0
                    && data.VisibleSlotsLayoutEpoch == RenderRegistry.Renderers.SlotLayoutEpoch
                    && RenderWorldNative.HasDrawTable && s_ShadowSlotCacheDepth == 0 && !GfxStream.HasActiveScissorOrPendingDrawState
                    && drawing.overrideMaterial == null && drawing.overrideShader == null && tagged == null
                    && includeDefaultBatchLayer
                    && (drawing.perObjectData & UnsupportedNativePerObject) == 0
                    && !Trace.RenderDetailOn
                    && passTags.Count > 0
                    && !(Compat.RenderingMeasured && filtering.excludeMotionVectorObjects)
                    && s_ShadowmaskLight == null
                    && SrpCameraPlanes == null;
                if (isVisibleFastCandidate
                    && TryDrawVisibleListNative(data, in drawing, in filtering, passTags, context, scratch))
                    return;

                s_CollectingList = range;
                s_CollectingShadows = shadows.HasValue;
                try
                {
                    if (includeDefaultBatchLayer && (!shadows.HasValue || !splitCull.Excluded))
                    {
                        bool excludeMotionUnmeasured = !Compat.RenderingMeasured && filtering.excludeMotionVectorObjects;
                        int layerMask = filtering.layerMask;
                        uint renderingLayerMask = filtering.renderingLayerMask;
                        bool isShadows = shadows.HasValue;
                        if (isShadows && data.UsedNativeCull && RenderRegistry.Renderers.EnsureNativeSynced())
                        {
                            uint combinedMask = data.Parameters.cullingMask & (uint)layerMask;
                            if (combinedMask != 0 && renderingLayerMask != 0)
                            {
                                RenderWorldNative.SyncDynamicRenderers(combinedMask, useCullingBounds: true, prepare: true);
                                int frameCount = Time.frameCount;
                                var np = new NativeShadowSplitCullParams
                                {
                                    CameraCullingMask = data.Parameters.cullingMask,
                                    FilterLayerMask = (uint)layerMask,
                                    FilterRenderingLayerMask = renderingLayerMask,
                                    SortingLayerMin = layers.lowerBound,
                                    SortingLayerMax = layers.upperBound,
                                    // When sorting-layer filtering is active, filter in managed code
                                    // (to honour ancestor SortingGroups) and mark visibility only on
                                    // surviving casters so rejected renderers never desync native state.
                                    AllSortingLayers = 1,
                                    ExcludeMotionObject = excludeMotionUnmeasured ? 1 : 0,
                                    Lod = NativeLodParams.From(data.HasCamera, in data.LodParams),
                                    FrameCount = frameCount,
                                    MarkVisible = allLayers ? 1 : 0,
                                    TransformMeasured = Compat.TransformLocalPoseMatrixMeasured ? 1 : 0,
                                    BoundsMeasured = Compat.BoundsTransformMeasured ? 1 : 0,
                                    ForceBruteForce = 0,
                                    SceneCullingMask = data.Camera != null ? data.Camera.EffectiveSceneCullingMask : SceneConstants.GameViewObjects,
                                };
                                splitCull.FillNativeParams(ref np);
                                var counts = RenderWorldNative.CullShadowSplit(in np, out var visBuf, out var newVisBuf);
                                int visCount = (int)counts.VisibleCount;
                                int newCount = (int)counts.NewlyVisibleCount;
                                if (!allLayers)
                                {
                                    var snapVis = RenderWorldNative.RentRendererList();
                                    try
                                    {
                                        for (int i = 0; i < visCount; i++)
                                        {
                                            var r = RenderRegistry.Renderers.SlotAt((int)visBuf[i]);
                                            if (!r) continue;
                                            int value = SortingLayer.GetLayerValueFromID(FilteredLayerId(r));
                                            if (value < layers.lowerBound || value > layers.upperBound) continue;
                                            snapVis.Add(r);
                                        }
                                        using (SuspendListFilter())
                                        {
                                            for (int i = 0; i < snapVis.Count; i++)
                                            {
                                                var r = snapVis[i];
                                                if (r) r.MarkRendered();
                                            }
                                        }
                                        for (int i = 0; i < snapVis.Count; i++)
                                        {
                                            var r = snapVis[i];
                                            if (!r) continue;
                                            try { r.CollectDraws(context, listItems); }
                                            catch (Exception e) { Debug.LogException(e, r); }
                                        }
                                    }
                                    finally
                                    {
                                        RenderWorldNative.ReturnRendererList(snapVis);
                                    }
                                }
                                else if (newCount > 0)
                                {
                                    // Snapshot surviving slots into re-entrant pooled lists before
                                    // delivering OnBecameVisible, which may trigger nested rendering.
                                    var snapVis = RenderWorldNative.RentRendererList();
                                    var snapNew = RenderWorldNative.RentRendererList();
                                    try
                                    {
                                        for (int i = 0; i < visCount; i++)
                                        {
                                            var r = RenderRegistry.Renderers.SlotAt((int)visBuf[i]);
                                            if (r) snapVis.Add(r);
                                        }
                                        for (int i = 0; i < newCount; i++)
                                        {
                                            var r = RenderRegistry.Renderers.SlotAt((int)newVisBuf[i]);
                                            if (r) snapNew.Add(r);
                                        }
                                        using (SuspendListFilter())
                                        {
                                            RenderWorldNative.InvalidateDynamicSync();
                                            for (int i = 0; i < snapNew.Count; i++)
                                            {
                                                var r = snapNew[i];
                                                if (r) r.DeliverVisibleFromNative(frameCount);
                                            }
                                        }
                                        for (int i = 0; i < snapVis.Count; i++)
                                        {
                                            var r = snapVis[i];
                                            if (!r) continue;
                                            r.m_RenderedFrame = frameCount;
                                            try { r.CollectDraws(context, listItems); }
                                            catch (Exception e) { Debug.LogException(e, r); }
                                        }
                                    }
                                    finally
                                    {
                                        RenderWorldNative.ReturnRendererList(snapNew);
                                        RenderWorldNative.ReturnRendererList(snapVis);
                                    }
                                }
                                else
                                {
                                    for (int i = 0; i < visCount; i++)
                                    {
                                        var r = RenderRegistry.Renderers.SlotAt((int)visBuf[i]);
                                        if (r is null || r.m_Destroyed) continue;
                                        r.m_RenderedFrame = frameCount;
                                        try { r.CollectDraws(context, listItems); }
                                        catch (Exception e) { Debug.LogException(e, r); }
                                    }
                                }
                            }
                        }
                        else
                        {
                            var renderers = isShadows ? data.Renderers : data.Visible;
                            bool preFilterMotion = !isShadows
                                && (drawing.perObjectData & PerObjectData.MotionVectors) != 0
                                && !filtering.forceAllMotionVectorObjects;
                            bool fastSkipStillMotion = preFilterMotion
                                && drawing.overrideMaterial == null && drawing.overrideShader == null
                                && passTags.Count == 1;
                            string motionTag = fastSkipStillMotion ? passTags[0] : null;
                            int motionFrame = fastSkipStillMotion ? Time.frameCount : 0;
                            if (fastSkipStillMotion) Unbound.Runtime.Jobs.JobSystem.SyncTransformJobs();
                            for (int rIdx = 0; rIdx < renderers.Count; rIdx++)
                            {
                                var renderer = renderers[rIdx];
                                if (!renderer) continue;
                                var casting = renderer.shadowCastingMode;
                                if (isShadows ? casting == ShadowCastingMode.Off : casting == ShadowCastingMode.ShadowsOnly) continue;
                                if (preFilterMotion && (renderer.motionVectorGenerationMode == MotionVectorGenerationMode.Camera
                                    || (renderer is not MeshRenderer && renderer is not SkinnedMeshRenderer && renderer is not UnityEngine.VFX.VFXRenderer)))
                                    continue;
                                int goLayer = renderer.m_GameObject.m_Layer;
                                if ((layerMask & (1 << goLayer)) == 0) continue;
                                if ((renderingLayerMask & renderer.renderingLayerMask) == 0) continue;
                                if (excludeMotionUnmeasured && renderer.motionVectorGenerationMode == MotionVectorGenerationMode.Object) continue;
                                if (!allLayers)
                                {
                                    int value = SortingLayer.GetLayerValueFromID(FilteredLayerId(renderer));
                                    if (value < layers.lowerBound || value > layers.upperBound) continue;
                                }
                                if (fastSkipStillMotion && renderer is MeshRenderer motionMr
                                    && motionMr.motionVectorGenerationMode == MotionVectorGenerationMode.Object
                                    && motionMr.HasNoPropertyBlocks
                                    && motionMr.m_HasPreviousModel
                                    && motionMr.m_FirstDrawnFrame != motionFrame)
                                {
                                    bool still = !motionMr.m_StaticBatched
                                        ? (motionMr.m_GameObject.m_Transform is { } mt
                                            && motionMr.m_PreviousModelVersion == mt.m_Version
                                            && ReferenceEquals(motionMr.m_PreviousModelTransform, mt))
                                        : (motionMr.m_StaticBatchRoot == null
                                            && motionMr.UsesCombinedStaticMesh(out _)
                                            && motionMr.m_PreviousModel == s_IdentityMatrix);
                                    if (still)
                                    {
                                        var mats = motionMr.m_Materials;
                                        bool allSkipped = true;
                                        for (int mi = 0; mi < mats.Length; mi++)
                                        {
                                            var m = mats[mi];
                                            if (m is null || m.m_Destroyed) { allSkipped = false; break; }
                                            if (m.HasEnabledSingleTagPass(motionTag)) { allSkipped = false; break; }
                                        }
                                        if (allSkipped) continue;
                                    }
                                }
                                if (isShadows)
                                {
                                    renderer.PrepareCullingBounds();
                                    // Unknown coarse bounds cannot reject posed geometry. Retain split exclusions
                                    // while keeping measured strip face selection and trusted mesh bounds.
                                    bool trusted = Culler.TrustsBounds(renderer) || renderer is LineRenderer || renderer is TrailRenderer;
                                    var bounds = trusted ? renderer.CullingBounds : default;
                                    if (!splitCull.Sees(in bounds, goLayer, trusted)) continue;
                                    // Suspend outer list filtering across MarkRendered so OnBecameVisible
                                    // callbacks that trigger nested built-in Camera.Render or DrawRenderer
                                    // do not inherit this shadow list's queue range or pass tags.
                                    using (SuspendListFilter()) renderer.MarkRendered();
                                }
                                try { renderer.CollectDraws(context, listItems); }
                                catch (Exception e) { Debug.LogException(e, renderer); }
                            }
                        }
                    }
                }
                finally
                {
                    s_CollectingList = prevCollecting;
                    s_CollectingShadows = prevShadows;
                }
                // Graphics.DrawMesh draws (default sorting layer), filtered as renderers are.
                bool defaultSortingLayer = allLayers || (layers.lowerBound <= 0 && layers.upperBound >= 0);
                if (includeDefaultBatchLayer && defaultSortingLayer && (!shadows.HasValue || !splitCull.Excluded))
                {
                    var queuedList = shadows.HasValue ? data.Queued : data.QueuedVisible;
                    for (int qIdx = 0; qIdx < queuedList.Count; qIdx++)
                    {
                        var q = queuedList[qIdx];
                        var casting = q.Lighting.Cast;
                        if (shadows.HasValue ? casting == ShadowCastingMode.Off : casting == ShadowCastingMode.ShadowsOnly) continue;
                        if ((filtering.layerMask & (1 << q.Layer)) == 0) continue;
                        if (shadows.HasValue)
                        {
                            var qBounds = q.WorldBounds ?? WorldBounds(q.Mesh.bounds, q.Matrix);
                            if (!splitCull.Sees(in qBounds, q.Layer, true)) continue;
                        }
                        if ((filtering.renderingLayerMask & q.RenderingLayerMask) == 0) continue;
                        if (ProceduralMeshes.IsIndirectQuads(q))
                        {
                            // Refused (with the Editor's error) by a list that would draw it.
                            if (q.Material != null && !OutsideList(q.Material, q.Material.QueueForDraw(), range, passTags)) ProceduralMeshes.RefusesIndirect(MeshTopology.Quads);
                            continue;
                        }
                        var queuedItem = QueuedItem(context, q);
                        if (!shadows.HasValue) queuedItem.QueuedVisibleSlot = qIdx + 1;
                        listItems.Add(queuedItem);
                    }
                }
                // BatchRendererGroup draw commands (default sorting layer): a shadow caster list takes
                // its light culling's.
                // The list's LightModes pick the passes a command's material draws (none with an
                // override material or shader, which draws instead).
                var commandPasses = drawing.overrideMaterial == null && drawing.overrideShader == null ? passTags : null;
                bool motionOnlyBrg = !shadows.HasValue && (drawing.perObjectData & PerObjectData.MotionVectors) != 0 && !filtering.forceAllMotionVectorObjects;
                if (shadows.HasValue) BatchCulling.CollectShadows(data, filtering, shadowLight, shadowSplit, commandPasses, listItems, ref s_Sequence, shadows.Value);
                else if (defaultSortingLayer) BatchCulling.Collect(context, data, filtering, drawing.mainLightIndex, commandPasses, listItems, ref s_Sequence, motionOnly: motionOnlyBrg);
                if (includeDefaultBatchLayer)
                {
                    foreach (var source in Sources)
                    {
                        if (shadows.HasValue && source is CanvasSystem) continue;
                        try { source.CollectCameraDraws(context, listItems); }
                        catch (Exception e) { Debug.LogException(e); }
                    }
                    if (!shadows.HasValue && defaultSortingLayer)
                        SrpCameraPlanes?.Invoke(context, data.Parameters.cullingMask, filtering, listItems);
                }
                // Per-object motion vectors: the objects with object motion alone. A list that forces
                // every object's motion vectors is unmeasured: it draws what it matches, with a warning.
                bool motion = !shadows.HasValue && (drawing.perObjectData & PerObjectData.MotionVectors) != 0;
                if (motion && filtering.forceAllMotionVectorObjects)
                {
                    WarnForcedMotionVectorsOnce();
                    motion = false;
                }
                if (motion)
                {
                    KeepObjectMotion(listItems);
                    if (s_PlayerLoopPipeline) s_MotionRendered = true;
                }
                var srpDispatch = ComputeSrpDispatchContext(shadows.HasValue, motion, passTags, range);
                // The list's draws by their places in listItems (the draws stay where they were
                // collected): those it keeps, in collection order, then sorted.
                var items = CollectionsMarshal.AsSpan(listItems);
                if (scratch.Order.Length < items.Length) scratch.Order = new int[Math.Max(items.Length, scratch.Order.Length * 2)];
                int count = 0;
                bool excludeMotion = Compat.RenderingMeasured && filtering.excludeMotionVectorObjects;
                bool anyGroups = false;
                bool anyLayerOrder = false;
                bool seqMonotonic = true;
                long prevSeq = long.MinValue;
                for (int i = 0; i < items.Length; i++)
                {
                    ref readonly var it = ref items[i];
                    if (it.PreFiltered)
                    {
                        if (excludeMotion && ExcludedByMotion(in it)) continue;
                    }
                    else if (LeftOutCore(in it, range, in drawing, motion, excludeMotion, passTags, scratch))
                        continue;
                    scratch.Order[count++] = i;
                    if (it.Groups != null) anyGroups = true;
                    if (it.SortingLayer != 0 || it.SortingOrder != 0) anyLayerOrder = true;
                    if (it.Sequence <= prevSeq) seqMonotonic = false;
                    prevSeq = it.Sequence;
                }
                var overrideMaterial = drawing.overrideMaterial;
                if (overrideMaterial != null && drawing.overrideShader != null)
                    Debug.LogError("overrideMaterial and overrideShader can't both be used in the same DrawRenderers call.");
                if (overrideMaterial != null) ScriptableRenderContext.ObserveQueuedProfilerMaterial(overrideMaterial);
                if (count == 0) return;
                var order = scratch.Order.AsSpan(0, count);
                var overrideShader = overrideMaterial == null ? drawing.overrideShader : null;
                int pass = GfxStream.TaggedPasses;
                if (overrideMaterial != null) pass = drawing.overrideMaterialPassIndex;
                // Unlike an immediate DrawMesh, the Editor treats -1 as the first override pass.
                else if (overrideShader != null) pass = Math.Max(0, drawing.overrideShaderPassIndex);
                SortRendererListNative(listItems, order, sorting.criteria, scratch,
                    isShadows: shadows.HasValue, explicitPass: overrideMaterial != null ? pass : -1, overrideMaterial: overrideMaterial);
                if (overrideMaterial == null && overrideShader == null)
                    GfxStream.PassTags(PassTagArrayFor(passTags));
                // Per-object lights: the additional lights reaching each renderer, as the pipeline's
                // light index map numbers them.
                if ((drawing.perObjectData & (PerObjectData.LightData | PerObjectData.LightIndices)) != 0)
                    ApplyPerObjectLightsCore(data, listItems, order, drawing.mainLightIndex, (drawing.perObjectData & PerObjectData.Lightmaps) != 0,
                        scratch.RendererPlainLights, scratch.RendererBaseLights, scratch.RendererLights, scratch.QueuedLights);
                if (scratch.MaterialHandles.Length < count) Array.Resize(ref scratch.MaterialHandles, Math.Max(count, scratch.MaterialHandles.Length * 2));
                var materialHandles = scratch.MaterialHandles;
                ulong overrideHandle = overrideMaterial != null ? overrideMaterial.Sync(profileDraw: false) : 0;
                Material lastSyncedMat = null;
                ulong lastSyncedHandle = 0;
                var syncItems = CollectionsMarshal.AsSpan(listItems);
                for (int i = 0; i < count; i++)
                {
                    if (overrideMaterial != null)
                    {
                        materialHandles[i] = overrideHandle;
                        continue;
                    }
                    var mat = syncItems[order[i]].Material;
                    if (overrideShader != null)
                        materialHandles[i] = ReplacementMaterial(mat, overrideShader).Sync(profileDraw: false);
                    else if (ReferenceEquals(mat, lastSyncedMat))
                        materialHandles[i] = lastSyncedHandle;
                    else
                    {
                        lastSyncedMat = mat;
                        materialHandles[i] = lastSyncedHandle = mat.Sync(profileDraw: false);
                    }
                }
                bool lightmaps = (drawing.perObjectData & PerObjectData.Lightmaps) != 0;
                bool probes = (drawing.perObjectData & PerObjectData.LightProbe) != 0;
                bool proxyVolumes = (drawing.perObjectData & PerObjectData.LightProbeProxyVolume) != 0;
                bool reflectionProbes = (drawing.perObjectData & (PerObjectData.ReflectionProbes | PerObjectData.ReflectionProbeData)) != 0;
                // The probe state for the draws, taken after the collection: scripts run while it
                // collects (OnBecameVisible of the shadow casters), none while it draws.
                bool pinProbes = reflectionProbes && ReflectionProbe.HasEnabledProbes;
                var probeSnapshot = pinProbes ? ReflectionProbe.PinSnapshot() : default;
                var keywords = DrawKeywordTracker.Capture();
                // Per-tag state blocks: switched between draws as their materials' tags change.
                int block = -1;
                Material lastPassCountMat = null;
                int lastPassCount = 1;
                int lastSrpPassIndex = -1;
                bool lastHasDisabledTagPass = false;
                bool hasOverride = overrideMaterial != null || overrideShader != null;
                bool profileDraw = overrideMaterial == null;
                bool isTaggedPass = pass == GfxStream.TaggedPasses;
                bool hasTagged = tagged != null;
                bool checkReflectionProbes = pinProbes;
                bool checkWindTrees = SpeedTreeWindSystem.HasWindTrees;
                bool measureDotsCrossFade = Compat.RenderingMeasured;
                bool allowCoalescing = !motion && overrideShader == null;
                bool allowAutoInstancing = overrideShader == null && drawing.enableInstancing;
                bool hasBakedProbes = probes && LightProbes.CurrentRenderSet.Positions.Length > 0;
                bool srpBatcherSetPass = GraphicsSettings.useScriptableRenderPipelineBatching
                    && GraphicsSettings.currentRenderPipeline != null
                    && overrideShader == null;
                try
                {
                    var emitItems = CollectionsMarshal.AsSpan(listItems);
                    for (int i = 0; i < count; i++)
                    {
                        ref readonly var item = ref emitItems[order[i]];
                        var effectiveDrawMat = overrideMaterial ?? item.Material;
                        int drawnPasses;
                        int srpPassIndex;
                        bool hasDisabledTagPass;
                        if (isTaggedPass)
                        {
                            if (ReferenceEquals(item.Material, lastPassCountMat))
                            {
                                drawnPasses = lastPassCount;
                                srpPassIndex = lastSrpPassIndex;
                                hasDisabledTagPass = lastHasDisabledTagPass;
                            }
                            else
                            {
                                lastPassCountMat = item.Material;
                                hasDisabledTagPass = lastHasDisabledTagPass = !hasOverride && HasDisabledTagPass(item.Material, passTags);
                                if (item.Material.shader?.PassInfo is { Found: true } listed)
                                {
                                    var pm = MatchListPasses(listed, scratch);
                                    drawnPasses = lastPassCount = pm.Count;
                                    srpPassIndex = lastSrpPassIndex = pm.HasAny ? pm.FirstPass : -1;
                                }
                                else
                                {
                                    drawnPasses = lastPassCount = 1;
                                    srpPassIndex = lastSrpPassIndex = -1;
                                }
                            }
                        }
                        else
                        {
                            drawnPasses = 1;
                            srpPassIndex = pass >= 0 ? pass : -1;
                            hasDisabledTagPass = !hasOverride && HasDisabledTagPass(item.Material, passTags);
                        }
                        if (hasDisabledTagPass && ShaderPassInfo.Of(item.Material.shader) is ShaderPassInfo info)
                        {
                            bool moving = motion && MovingObject(item);
                            foreach (var p in TaggedPasses(item.Material, info, passTags, includeDisabled: moving))
                            {
                                if (hasTagged) SelectTaggedState(tagged, item.Material, p, ref block);
                                if (motion) NextDrawMotion(item);
                                EmitRendererListDraw(in item, effectiveDrawMat, materialHandles[i], p, lightmaps, probes, proxyVolumes, checkReflectionProbes, checkWindTrees,
                                    measureDotsCrossFade, 1, profileDraw: true, srpBatcherSetPass, srpPassIndex: p, ref keywords, srpDispatch);
                            }
                            continue;
                        }
                        if (hasTagged)
                        {
                            // A pass tag is the drawn pass's: the list's first LightMode the material has
                            // where the renderer picks it (several drawn passes share the first's block).
                            int drawnPass = pass;
                            if (tagged.PassTag && pass < 0)
                            {
                                // An override material's pass is its own (a negative index: no pass tag).
                                drawnPass = -1;
                                if (overrideMaterial == null && ShaderPassInfo.Of(item.Material.shader) is ShaderPassInfo tags)
                                {
                                    var match = MatchListPasses(tags, scratch);
                                    if (match.Count > 0) drawnPass = match.FirstPass;
                                    if (match.Count > 1) WarnSharedPassTagOnce();
                                }
                            }
                            var drawn = overrideMaterial ?? (overrideShader != null ? null : item.Material);
                            SelectTaggedState(tagged, drawn ?? ReplacementMaterial(item.Material, overrideShader), drawnPass, ref block);
                        }
                        // Path 1: Coalesce consecutive static-batched draws with contiguous index ranges
                        // in the combined mesh into a single DrawIndexRange + Draw call.
                        bool notDots = !item.Dots.HasValue;
                        if (notDots && allowCoalescing && item.StaticBatchIndexCount > 0 && i + 1 < count
                            && CanCoalesceStaticBatch(in item, lightmaps, probes, hasBakedProbes, checkWindTrees, hasOverride, passTags,
                                out var headSbMr, out bool headSbLm, out var headSbWind, out bool headSbWindDrawn, out bool headSbWindMotion))
                        {
                            ulong headMatHandle = materialHandles[i];
                            var headRoot = headSbMr.m_StaticBatchRoot;
                            uint headRlm = headSbMr.renderingLayerMask;
                            int headLmIdx = headSbLm ? headSbMr.lightmapIndex : -1;
                            uint batchIndexStart = item.StaticBatchIndexStart;
                            uint batchIndexCount = item.StaticBatchIndexCount;
                            int batchLen = 1;
                            for (int j = i + 1; j < count; j++)
                            {
                                if (materialHandles[j] != headMatHandle) break;
                                ref readonly var next = ref emitItems[order[j]];
                                if (next.Mesh != item.Mesh || next.StaticBatchIndexCount == 0) break;
                                if (next.StaticBatchIndexStart != batchIndexStart + batchIndexCount) break;
                                if (!CanCoalesceStaticBatch(in next, lightmaps, probes, hasBakedProbes, checkWindTrees, hasOverride, passTags,
                                    out var nextSbMr, out bool nextSbLm, out var nextSbWind, out bool nextSbWindDrawn, out bool nextSbWindMotion))
                                    break;
                                if (!ReferenceEquals(nextSbMr.m_StaticBatchRoot, headRoot)) break;
                                if (nextSbMr.renderingLayerMask != headRlm) break;
                                if (headSbLm != nextSbLm) break;
                                if (headSbLm && nextSbMr.lightmapIndex != headLmIdx) break;
                                if (probes && !headSbLm && nextSbMr.lightProbeUsage != headSbMr.lightProbeUsage) break;
                                if (checkWindTrees && (!ReferenceEquals(nextSbWind, headSbWind) || nextSbWindDrawn != headSbWindDrawn || nextSbWindMotion != headSbWindMotion)) break;
                                if (checkReflectionProbes && !ReflectionProbe.SameProbeBlend(headSbMr, nextSbMr, srp: true)) break;
                                if (!SameDrawProperties(item.Properties, next.Properties) || !ReferenceEquals(item.TypedProperties, next.TypedProperties)) break;
                                batchIndexCount += next.StaticBatchIndexCount;
                                batchLen++;
                            }
                            if (batchLen >= 2)
                            {
                                long totalTris = 0;
                                long totalVerts = 0;
                                bool markWind = headSbWind != null && SpeedTreeWindSystem.AnyWind;
                                for (int k = 0; k < batchLen; k++)
                                {
                                    ref readonly var member = ref emitItems[order[i + k]];
                                    if (markWind) SpeedTreeWindSystem.MarkDrawnWithWind(member.Renderer);
                                    totalTris += member.Triangles;
                                    totalVerts += member.Vertices;
                                }
                                EmitRendererListStaticBatch(in item, effectiveDrawMat, headMatHandle, pass, batchIndexStart, batchIndexCount,
                                    totalTris, totalVerts, lightmaps, probes, proxyVolumes, checkReflectionProbes, checkWindTrees,
                                    drawnPasses, profileDraw, srpBatcherSetPass, srpPassIndex, ref keywords);
                                i += batchLen - 1;
                                continue;
                            }
                        }
                        // Path 2: Coalesce consecutive instanced Terrain patches sharing the same
                        // edge-fold mesh, terrain renderer, and material into one GPU instanced batch.
                        if (notDots && allowCoalescing && item.Setup.HasValue && i + 1 < count
                            && IsInstancedTerrainPatch(in item, effectiveDrawMat, hasOverride, passTags, out var headTr, out var headTp))
                        {
                            ulong headMatHandle = materialHandles[i];
                            int maxEnd = Math.Min(count, i + GfxStream.MaxGpuInstancesPerBatch);
                            var models = scratch.InstancedModels;
                            var tpData = scratch.InstancedTerrainPatchData;
                            models[0] = item.Model;
                            tpData[0] = headTp;
                            long totalTris = item.Triangles;
                            long totalVerts = item.Vertices;
                            int batchLen = 1;
                            for (int j = i + 1; j < maxEnd; j++)
                            {
                                if (materialHandles[j] != headMatHandle) break;
                                ref readonly var next = ref emitItems[order[j]];
                                if (next.Mesh != item.Mesh || next.Submesh != item.Submesh) break;
                                if (!ReferenceEquals(next.Renderer, headTr)) break;
                                if (!IsInstancedTerrainPatch(in next, overrideMaterial ?? next.Material, hasOverride, passTags, out _, out var nextTp))
                                    break;
                                if (next.Model != item.Model) break;
                                models[batchLen] = next.Model;
                                tpData[batchLen] = nextTp;
                                totalTris += next.Triangles;
                                totalVerts += next.Vertices;
                                batchLen++;
                            }
                            if (batchLen >= 2)
                            {
                                EmitRendererListInstancedBatch(in item, effectiveDrawMat, headMatHandle, pass,
                                    models.AsSpan(0, batchLen), ReadOnlySpan<Vector4>.Empty, tpData.AsSpan(0, batchLen),
                                    totalTris, totalVerts, lightmaps, probes, proxyVolumes, checkReflectionProbes, checkWindTrees,
                                    drawnPasses, profileDraw, srpBatcherSetPass, srpPassIndex, ref keywords);
                                i += batchLen - 1;
                                continue;
                            }
                        }
                        // Path 3: Coalesce consecutive compatible MeshRenderer draws into one hardware GPU instanced batch.
                        // In per-object motion vector passes (`motion == true`), still MeshRenderers
                        // (m_PreviousModel == item.Model, or ForceNoMotion) can share one GPU-instanced
                        // batch because UNITY_PREV_MATRIX_M resolves to unity_PrevObjectToWorldArray
                        // (= each instance's current model matrix) under INSTANCING_ON.
                        if (notDots && allowAutoInstancing && i + 1 < count)
                        {
                            var effectiveMat = effectiveDrawMat;
                            if (CanAutoInstance(in item, effectiveMat, lightmaps, probes, hasBakedProbes, checkWindTrees, hasOverride, passTags,
                                out var headMr, out bool headLightmapped, out var headWind, out bool headWindDrawn, out bool headWindMotion))
                            {
                                var headMotionMode = headMr.motionVectorGenerationMode;
                                bool headMotionOk = !motion
                                    || headMotionMode == MotionVectorGenerationMode.ForceNoMotion
                                    || (headMotionMode == MotionVectorGenerationMode.Object
                                        && headMr.m_HasPreviousModel && headMr.m_PreviousModel == item.Model);
                                if (headMotionOk)
                                {
                                    bool headMirrored = IsMirrored(in item.Model);
                                    uint headRlm = headMr.renderingLayerMask;
                                    int headLmIdx = headLightmapped ? headMr.lightmapIndex : -1;
                                    ulong headMatHandle = materialHandles[i];
                                    int maxEnd = Math.Min(count, i + GfxStream.MaxGpuInstancesPerBatch);
                                    int batchLen = 1;
                                    for (int j = i + 1; j < maxEnd; j++)
                                    {
                                        if (materialHandles[j] != headMatHandle) break;
                                        ref readonly var next = ref emitItems[order[j]];
                                        if (next.Mesh != item.Mesh || next.Submesh != item.Submesh) break;
                                        if (!CanAutoInstance(in next, overrideMaterial ?? next.Material, lightmaps, probes, hasBakedProbes, checkWindTrees, hasOverride, passTags,
                                            out var nextMr, out bool nextLightmapped, out var nextWind, out bool nextWindDrawn, out bool nextWindMotion))
                                            break;
                                        if (motion)
                                        {
                                            var nextMotionMode = nextMr.motionVectorGenerationMode;
                                            if (nextMotionMode != headMotionMode) break;
                                            if (nextMotionMode == MotionVectorGenerationMode.Object
                                                && (!nextMr.m_HasPreviousModel || nextMr.m_PreviousModel != next.Model))
                                                break;
                                        }
                                        if (IsMirrored(in next.Model) != headMirrored) break;
                                        if (nextMr.renderingLayerMask != headRlm) break;
                                        if (headLightmapped != nextLightmapped) break;
                                        if (headLightmapped && nextMr.lightmapIndex != headLmIdx) break;
                                        if (probes && !headLightmapped && nextMr.lightProbeUsage != headMr.lightProbeUsage) break;
                                        if (checkWindTrees && (!ReferenceEquals(nextWind, headWind) || nextWindDrawn != headWindDrawn || nextWindMotion != headWindMotion)) break;
                                        if (checkReflectionProbes && !ReflectionProbe.SameProbeBlend(headMr, nextMr, srp: true)) break;
                                        if (!SameDrawProperties(item.Properties, next.Properties) || !ReferenceEquals(item.TypedProperties, next.TypedProperties)) break;
                                        batchLen++;
                                    }
                                    if (batchLen >= 2)
                                    {
                                        var models = scratch.InstancedModels;
                                        var lmSts = scratch.InstancedLightmapSts;
                                        long totalTris = 0;
                                        long totalVerts = 0;
                                        bool markWind = headWind != null && SpeedTreeWindSystem.AnyWind;
                                        bool seedForceNoMotion = motion && headMotionMode == MotionVectorGenerationMode.ForceNoMotion;
                                        int frameCount = seedForceNoMotion ? Time.frameCount : 0;
                                        for (int k = 0; k < batchLen; k++)
                                        {
                                            ref readonly var member = ref emitItems[order[i + k]];
                                            if (markWind) SpeedTreeWindSystem.MarkDrawnWithWind(member.Renderer);
                                            if (seedForceNoMotion)
                                            {
                                                var r = member.Renderer;
                                                if (!r.m_HasPreviousModel || r.m_FirstDrawnFrame == frameCount)
                                                {
                                                    r.m_PreviousModel = member.Model;
                                                    r.m_PreviousModelVersion = null;
                                                    r.m_HasPreviousModel = true;
                                                    r.m_FirstDrawnFrame = frameCount;
                                                    MarkMotionRendererPending(r);
                                                }
                                            }
                                            models[k] = member.Model;
                                            if (headLightmapped) lmSts[k] = member.Renderer.lightmapScaleOffset;
                                            totalTris += member.Triangles;
                                            totalVerts += member.Vertices;
                                        }
                                        if (motion)
                                            GfxStream.NextDrawMotion(item.Model, new Vector4(0f, headMotionMode == MotionVectorGenerationMode.ForceNoMotion ? 0f : 1f, 0f, 0f));
                                        EmitRendererListInstancedBatch(in item, effectiveMat, headMatHandle, pass,
                                            models.AsSpan(0, batchLen),
                                            headLightmapped ? lmSts.AsSpan(0, batchLen) : ReadOnlySpan<Vector4>.Empty,
                                            ReadOnlySpan<Vector4>.Empty,
                                            totalTris, totalVerts,
                                            lightmaps, probes, proxyVolumes, checkReflectionProbes, checkWindTrees,
                                            drawnPasses, profileDraw, srpBatcherSetPass, srpPassIndex, ref keywords,
                                            stillMotion: motion);
                                        i += batchLen - 1;
                                        continue;
                                    }
                                }
                            }
                        }
                        // Path 4: Coalesce consecutive compatible 2D SpriteRenderer / TilemapRenderer draws in native Rust.
                        if (notDots && allowCoalescing && drawnPasses == 1 && i + 1 < count
                            && TryEmitSrpSpriteBatch(emitItems, order, materialHandles, i, count, effectiveDrawMat, pass,
                                hasOverride, lightmaps, probes, proxyVolumes, checkReflectionProbes, checkWindTrees,
                                measureDotsCrossFade, drawnPasses, profileDraw, srpBatcherSetPass, srpPassIndex, ref keywords, srpDispatch, out int spriteConsumed))
                        {
                            i += spriteConsumed - 1;
                            continue;
                        }
                        if (motion) NextDrawMotion(item);
                        EmitRendererListDraw(in item, effectiveDrawMat, materialHandles[i], pass, lightmaps, probes, proxyVolumes, checkReflectionProbes, checkWindTrees,
                            measureDotsCrossFade, drawnPasses, profileDraw, srpBatcherSetPass, srpPassIndex, ref keywords, srpDispatch);
                    }
                }
                finally
                {
                    keywords.RestoreGlobals();
                    if (block >= 0) GfxStream.StateOverride(null);
                    if (pinProbes) probeSnapshot.Dispose();
                }
            }
            finally
            {
                s_ActiveListScratch = prevScratch;
                s_CollectingList = prevCollecting;
                s_CollectingShadows = prevShadows;
                ReturnListScratch(scratch);
            }
        }

        static readonly Matrix4x4 s_IdentityMatrix = Matrix4x4.identity;
        static readonly Matrix4x4 s_MirrorXMatrix = Matrix4x4.Scale(new Vector3(-1f, 1f, 1f));
        static Native.NativeSpriteBatchItem[] s_SpriteBatchItems = new Native.NativeSpriteBatchItem[256];
        static Native.NativeSpriteBatchChunk[] s_SpriteBatchChunks = new Native.NativeSpriteBatchChunk[64];

        static bool SameColorBits(in Color a, in Color b) =>
            BitConverter.SingleToInt32Bits(a.r) == BitConverter.SingleToInt32Bits(b.r)
            && BitConverter.SingleToInt32Bits(a.g) == BitConverter.SingleToInt32Bits(b.g)
            && BitConverter.SingleToInt32Bits(a.b) == BitConverter.SingleToInt32Bits(b.b)
            && BitConverter.SingleToInt32Bits(a.a) == BitConverter.SingleToInt32Bits(b.a);

        static bool SameMatrixBits(in Matrix4x4 a, in Matrix4x4 b) =>
            FloatBits.Same(a.m00, b.m00) && FloatBits.Same(a.m01, b.m01) && FloatBits.Same(a.m02, b.m02) && FloatBits.Same(a.m03, b.m03)
            && FloatBits.Same(a.m10, b.m10) && FloatBits.Same(a.m11, b.m11) && FloatBits.Same(a.m12, b.m12) && FloatBits.Same(a.m13, b.m13)
            && FloatBits.Same(a.m20, b.m20) && FloatBits.Same(a.m21, b.m21) && FloatBits.Same(a.m22, b.m22) && FloatBits.Same(a.m23, b.m23)
            && FloatBits.Same(a.m30, b.m30) && FloatBits.Same(a.m31, b.m31) && FloatBits.Same(a.m32, b.m32) && FloatBits.Same(a.m33, b.m33);

        static bool IsBatchableSpriteItem(in DrawItem item)
        {
            if (item.Dots.HasValue || item.Setup.HasValue || item.Submesh != 0 || item.StaticBatchIndexCount != 0 || item.Mesh == 0 || IsLit(in item))
                return false;
            if (item.CanvasDraw)
                return item.Tint == DrawTint.None && item.Renderer == null && item.Masked == null && SameColorBits(in item.Color, Color.white);
            return item.Tint == DrawTint.Vertices
                && (item.Renderer is SpriteRenderer || (item.Renderer == null && item.Masked is UnityEngine.Tilemaps.TilemapRenderer));
        }

        static int BuiltinActiveForwardPassCount(Material mat, ShaderPassInfo info)
        {
            if (info == null || !info.Found) return 1;
            var passes = info.ForwardPasses;
            if (!mat.HasDisabledPasses) return passes.Count;
            int active = 0;
            for (int k = 0; k < passes.Count; k++)
                if (!mat.PassDisabled(info.BuiltinLightMode(passes[k]))) active++;
            return active;
        }

        static bool CanStartSpriteBatch(in DrawItem head, Material effectiveMat, bool isSrp, bool hasOverride,
            out bool bakeColor, out bool mirrored, out Renderer masked, out SpriteMaskInteraction maskInteraction, out uint rlm)
        {
            bakeColor = false;
            mirrored = false;
            masked = null;
            maskInteraction = SpriteMaskInteraction.None;
            rlm = DefaultRenderingLayerMask;
            if (!Native.HasBuildAndUploadSpriteBatch || !IsBatchableSpriteItem(in head))
                return false;
            if (effectiveMat == null || effectiveMat.m_Destroyed) return false;
            var shader = effectiveMat.shader;
            if (shader == null || shader.IsLodHidden) return false;
            var info = ShaderPassInfo.Of(shader);
            if (info == null || info.DisablesBatching || info.HasGrabPass) return false;
            if (!isSrp && BuiltinActiveForwardPassCount(effectiveMat, info) != 1) return false;
            if (hasOverride && head.Renderer != null && !head.Renderer.HasNoPropertyBlocks)
                return false;
            if (head.CanvasDraw)
            {
                bakeColor = false;
                mirrored = false;
                masked = null;
                maskInteraction = SpriteMaskInteraction.None;
                rlm = head.RenderingLayerMask ?? DefaultRenderingLayerMask;
                return true;
            }
            bool usesSpriteColor = GraphicsSettings.currentRenderPipeline != null || (info != null && info.UsesSpriteColor);
            bakeColor = !usesSpriteColor;
            mirrored = IsMirrored(in head.Model);
            masked = head.Masked ?? head.Renderer;
            maskInteraction = masked != null ? masked.MaskInteraction : SpriteMaskInteraction.None;
            rlm = head.Renderer != null ? head.Renderer.renderingLayerMask : (head.RenderingLayerMask ?? DefaultRenderingLayerMask);
            return true;
        }

        static bool CanJoinSpriteBatch(in DrawItem head, ulong headMatHandle, bool headBakeColor, bool headMirrored,
            Renderer headMasked, SpriteMaskInteraction headMaskInteraction, uint headRlm,
            in DrawItem next, ulong nextMatHandle, bool hasOverride)
        {
            if (nextMatHandle != headMatHandle) return false;
            if (next.MainTexture != head.MainTexture) return false;
            if (next.CanvasDraw != head.CanvasDraw) return false;
            if (!IsBatchableSpriteItem(in next)) return false;
            if (next.GammaImgui != head.GammaImgui) return false;
            if (next.ClipEnabled != head.ClipEnabled || (head.ClipEnabled && next.Clip != head.Clip)) return false;
            if (head.CanvasDraw)
            {
                if (!SameMatrixBits(in head.Model, in next.Model)) return false;
            }
            else
            {
                if (IsMirrored(in next.Model) != headMirrored) return false;
                if (!headBakeColor && !SameColorBits(in head.Color, in next.Color)) return false;
                if (hasOverride && next.Renderer != null && !next.Renderer.HasNoPropertyBlocks) return false;
            }
            uint nextRlm = next.Renderer != null ? next.Renderer.renderingLayerMask : (next.RenderingLayerMask ?? DefaultRenderingLayerMask);
            if (nextRlm != headRlm) return false;
            var nextMasked = next.Masked ?? next.Renderer;
            var nextMaskInteraction = nextMasked != null ? nextMasked.MaskInteraction : SpriteMaskInteraction.None;
            if (nextMaskInteraction != headMaskInteraction) return false;
            if (!head.CanvasDraw
                && (headMaskInteraction != SpriteMaskInteraction.None || SpriteMasking.HasActiveMasks)
                && !SpriteMasking.HasSameCoveringMasks(in head, headMasked, in next, nextMasked))
                return false;
            if (!SameDrawProperties(head.Properties, next.Properties) || !ReferenceEquals(head.TypedProperties, next.TypedProperties))
                return false;
            return true;
        }

        static void EnsureSpriteBatchScratch(int runLen)
        {
            if (s_SpriteBatchItems.Length < runLen)
                s_SpriteBatchItems = new Native.NativeSpriteBatchItem[Math.Max(runLen, s_SpriteBatchItems.Length * 2)];
            if (s_SpriteBatchChunks.Length < runLen)
                s_SpriteBatchChunks = new Native.NativeSpriteBatchChunk[Math.Max(runLen, s_SpriteBatchChunks.Length * 2)];
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        static void FillSpriteBatchItem(int slot, in DrawItem src, bool isCanvas, byte bakeByte, byte mirrorByte)
        {
            s_SpriteBatchItems[slot] = new Native.NativeSpriteBatchItem
            {
                MeshHandle = src.Mesh,
                Model = isCanvas ? s_IdentityMatrix : src.Model,
                Color = src.Color,
                BakeColor = bakeByte,
                Mirrored = mirrorByte,
            };
        }

        static int UploadSpriteBatchScratch(int runLen)
        {
            long t0 = StageProfile.BeginTimestamp();
            int n = Native.BuildAndUploadSpriteBatch(
                s_SpriteBatchItems.AsSpan(0, runLen),
                s_SpriteBatchChunks.AsSpan(0, runLen));
            if (t0 != 0L) StageProfile.AddOverlaySpriteBatchTicks(System.Diagnostics.Stopwatch.GetTimestamp() - t0);
            return n;
        }

        static DrawItem MakeMergedSpriteDrawItem(in DrawItem head, in Native.NativeSpriteBatchChunk chunk, bool bakeColor, bool mirrored)
        {
            var merged = head;
            merged.Mesh = chunk.MeshHandle;
            merged.Submesh = 0;
            merged.Triangles = chunk.Triangles;
            merged.Vertices = chunk.Vertices;
            if (!head.CanvasDraw)
            {
                merged.Model = mirrored ? s_MirrorXMatrix : s_IdentityMatrix;
                if (bakeColor)
                {
                    merged.Color = Color.white;
                    merged.Tint = DrawTint.None;
                }
            }
            return merged;
        }

        static bool TryEmitBuiltinSpriteBatch(ReadOnlySpan<DrawItem> items, int start, int end,
            RenderDispatchContext dispatch, out int consumed)
        {
            consumed = 0;
            ref readonly var head = ref items[start];
            if (!CanStartSpriteBatch(in head, head.Material, isSrp: false, hasOverride: false,
                out bool bakeColor, out bool mirrored, out var headMasked, out var headMaskInteraction, out uint headRlm))
                return false;
            ulong headMatHandle = s_MaterialHandles[start];
            int runLen = 1;
            for (int j = start + 1; j < end; j++)
            {
                if (!CanJoinSpriteBatch(in head, headMatHandle, bakeColor, mirrored, headMasked, headMaskInteraction, headRlm,
                    in items[j], s_MaterialHandles[j], hasOverride: false))
                    break;
                runLen++;
            }
            if (runLen < 2) return false;

            EnsureSpriteBatchScratch(runLen);
            byte bakeByte = bakeColor ? (byte)1 : (byte)0;
            byte mirrorByte = mirrored ? (byte)1 : (byte)0;
            bool isCanvas = head.CanvasDraw;
            for (int k = 0; k < runLen; k++)
                FillSpriteBatchItem(k, in items[start + k], isCanvas, bakeByte, mirrorByte);
            int chunkCount = UploadSpriteBatchScratch(runLen);
            if (chunkCount <= 0) return false;

            for (int c = 0; c < chunkCount; c++)
            {
                ref readonly var chunk = ref s_SpriteBatchChunks[c];
                int first = start + (int)chunk.FirstItem;
                if (chunk.MeshHandle == 0)
                {
                    int chunkEnd = first + (int)chunk.ItemCount;
                    for (int k = first; k < chunkEnd; k++)
                        EmitItem(in items[k], k, dispatch);
                }
                else
                {
                    var merged = MakeMergedSpriteDrawItem(in items[first], in chunk, bakeColor, mirrored);
                    EmitItem(in merged, first, dispatch);
                }
            }
            consumed = runLen;
            return true;
        }

        static bool TryEmitSrpSpriteBatch(ReadOnlySpan<DrawItem> emitItems, ReadOnlySpan<int> order, ReadOnlySpan<ulong> materialHandles,
            int start, int end, Material effectiveDrawMat, int pass, bool hasOverride,
            bool lightmaps, bool probes, bool proxyVolumes, bool checkReflectionProbes, bool checkWindTrees,
            bool measureDotsCrossFade, int drawnPasses, bool profileDraw, bool srpBatcherSetPass, int srpPassIndex,
            ref DrawKeywordTracker keywords, RenderDispatchContext dispatch, out int consumed)
        {
            consumed = 0;
            ref readonly var head = ref emitItems[order[start]];
            if (!CanStartSpriteBatch(in head, effectiveDrawMat, isSrp: true, hasOverride: hasOverride,
                out bool bakeColor, out bool mirrored, out var headMasked, out var headMaskInteraction, out uint headRlm))
                return false;
            ulong headMatHandle = materialHandles[start];
            int runLen = 1;
            for (int j = start + 1; j < end; j++)
            {
                if (!CanJoinSpriteBatch(in head, headMatHandle, bakeColor, mirrored, headMasked, headMaskInteraction, headRlm,
                    in emitItems[order[j]], materialHandles[j], hasOverride: hasOverride))
                    break;
                runLen++;
            }
            if (runLen < 2) return false;

            EnsureSpriteBatchScratch(runLen);
            byte bakeByte = bakeColor ? (byte)1 : (byte)0;
            byte mirrorByte = mirrored ? (byte)1 : (byte)0;
            bool isCanvas = head.CanvasDraw;
            for (int k = 0; k < runLen; k++)
                FillSpriteBatchItem(k, in emitItems[order[start + k]], isCanvas, bakeByte, mirrorByte);
            int chunkCount = UploadSpriteBatchScratch(runLen);
            if (chunkCount <= 0) return false;

            for (int c = 0; c < chunkCount; c++)
            {
                ref readonly var chunk = ref s_SpriteBatchChunks[c];
                int first = start + (int)chunk.FirstItem;
                if (chunk.MeshHandle == 0)
                {
                    int chunkEnd = first + (int)chunk.ItemCount;
                    for (int k = first; k < chunkEnd; k++)
                    {
                        EmitRendererListDraw(in emitItems[order[k]], effectiveDrawMat, materialHandles[k], pass,
                            lightmaps, probes, proxyVolumes, checkReflectionProbes, checkWindTrees,
                            measureDotsCrossFade, drawnPasses, profileDraw, srpBatcherSetPass, srpPassIndex, ref keywords, dispatch);
                    }
                }
                else
                {
                    var merged = MakeMergedSpriteDrawItem(in emitItems[order[first]], in chunk, bakeColor, mirrored);
                    EmitRendererListDraw(in merged, effectiveDrawMat, materialHandles[first], pass,
                        lightmaps, probes, proxyVolumes, checkReflectionProbes, checkWindTrees,
                        measureDotsCrossFade, drawnPasses, profileDraw, srpBatcherSetPass, srpPassIndex, ref keywords, dispatch);
                }
            }
            consumed = runLen;
            return true;
        }

        static unsafe bool TryEmitMixedSpriteBatch(ReadOnlySpan<DrawItem> emitItems, NativeEmitSegment* segmentsPtr,
            ReadOnlySpan<ulong> materialHandles, int startSeg, int segCount,
            bool lightmaps, bool probes, bool proxyVolumes, bool checkReflectionProbes, bool checkWindTrees,
            bool measureDotsCrossFade, int drawnPasses, bool srpBatcherSetPass, int srpPassIndex,
            ref DrawKeywordTracker keywords, RenderDispatchContext dispatch, out int consumed)
        {
            consumed = 0;
            int headFi = segmentsPtr[startSeg].FallbackIndex;
            if (headFi < 0) return false;
            ref readonly var head = ref emitItems[headFi];
            if (!CanStartSpriteBatch(in head, head.Material, isSrp: true, hasOverride: false,
                out bool bakeColor, out bool mirrored, out var headMasked, out var headMaskInteraction, out uint headRlm))
                return false;
            ulong headMatHandle = materialHandles[headFi];
            int runLen = 1;
            for (int sj = startSeg + 1; sj < segCount; sj++)
            {
                int nextFi = segmentsPtr[sj].FallbackIndex;
                if (nextFi < 0) break;
                if (!CanJoinSpriteBatch(in head, headMatHandle, bakeColor, mirrored, headMasked, headMaskInteraction, headRlm,
                    in emitItems[nextFi], materialHandles[nextFi], hasOverride: false))
                    break;
                runLen++;
            }
            if (runLen < 2) return false;

            EnsureSpriteBatchScratch(runLen);
            byte bakeByte = bakeColor ? (byte)1 : (byte)0;
            byte mirrorByte = mirrored ? (byte)1 : (byte)0;
            bool isCanvas = head.CanvasDraw;
            for (int k = 0; k < runLen; k++)
                FillSpriteBatchItem(k, in emitItems[segmentsPtr[startSeg + k].FallbackIndex], isCanvas, bakeByte, mirrorByte);
            int chunkCount = UploadSpriteBatchScratch(runLen);
            if (chunkCount <= 0) return false;

            for (int c = 0; c < chunkCount; c++)
            {
                ref readonly var chunk = ref s_SpriteBatchChunks[c];
                int firstSeg = startSeg + (int)chunk.FirstItem;
                int firstFi = segmentsPtr[firstSeg].FallbackIndex;
                if (chunk.MeshHandle == 0)
                {
                    int endSeg = firstSeg + (int)chunk.ItemCount;
                    for (int k = firstSeg; k < endSeg; k++)
                    {
                        int fi = segmentsPtr[k].FallbackIndex;
                        EmitRendererListDraw(in emitItems[fi], emitItems[fi].Material, materialHandles[fi], GfxStream.TaggedPasses,
                            lightmaps, probes, proxyVolumes, checkReflectionProbes, checkWindTrees,
                            measureDotsCrossFade, drawnPasses, profileDraw: true, srpBatcherSetPass, srpPassIndex, ref keywords, dispatch);
                    }
                }
                else
                {
                    var merged = MakeMergedSpriteDrawItem(in emitItems[firstFi], in chunk, bakeColor, mirrored);
                    EmitRendererListDraw(in merged, merged.Material, materialHandles[firstFi], GfxStream.TaggedPasses,
                        lightmaps, probes, proxyVolumes, checkReflectionProbes, checkWindTrees,
                        measureDotsCrossFade, drawnPasses, profileDraw: true, srpBatcherSetPass, srpPassIndex, ref keywords, dispatch);
                }
            }
            consumed = runLen;
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        static ulong MixSrpSetPassKey(ulong variantKey, bool windingFlip, uint drawMode)
        {
            if (variantKey == 0UL) return 0UL;
            ulong h = (variantKey ^ ((drawMode << 1) | (windingFlip ? 1u : 0u))) * 1099511628211UL;
            return h == 0UL ? 1UL : h;
        }

        const int MaxRetainedShadowSlotDraws = 32768;
        static int s_ShadowSlotCacheDepth;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        static bool SameString(string a, string b) =>
            ReferenceEquals(a, b) || string.Equals(a, b, StringComparison.Ordinal);

        static bool SameTags(string[] a, List<string> b)
        {
            int aLen = a?.Length ?? 0;
            int bLen = b?.Count ?? 0;
            if (aLen != bLen) return false;
            for (int i = 0; i < bLen; i++)
                if (!SameString(a[i], b[i])) return false;
            return true;
        }

        struct CachedDrawTableMaterial
        {
            internal Material Material;
            internal int Version;
            internal int Queue;
            internal int PassCount;
            internal int ShaderId;
            internal int ForwardAddPass;
            internal ulong VariantKey;
            internal ulong Handle;
            internal bool HasPass;
            internal bool HasDisabled;
            internal bool IsVertexLit;
            internal bool HasGrabPass;
            internal bool EnableInstancing;
            internal bool SupportsInstancing;
        }

        const int MaxNativeDrawTables = 12;
        const uint ZeroDistKey = 0x80000000u;

        // Interned session string table sync state for native DrawTable emission.
        static uint s_SyncedStringIdsEpoch;
        static uint s_SyncedStringIdsMask;
        static NativeDrawStringIds s_NativeStringIds;
        const uint StrMaskBase = 1u << 0;
        const uint StrMaskPerObjLights = 1u << 1;
        const uint StrMaskLightmaps = 1u << 2;
        const uint StrMaskProbes = 1u << 3;
        const uint StrMaskReflections = 1u << 4;
        const uint StrMaskBuiltinForward = 1u << 5;

        static readonly int s_LightmapId = Shader.PropertyToID("unity_Lightmap");
        static readonly int s_LightmapIndId = Shader.PropertyToID("unity_LightmapInd");
        static readonly int s_ShadowMaskId = Shader.PropertyToID("unity_ShadowMask");
        static readonly int s_LightmapSTId = Shader.PropertyToID("unity_LightmapST");
        static readonly int s_LightmapHDRId = Shader.PropertyToID("unity_Lightmap_HDR");
        static readonly int s_ProbesOcclusionId = Shader.PropertyToID("unity_ProbesOcclusion");
        static readonly int s_SpecCube0Id = Shader.PropertyToID("unity_SpecCube0");
        static readonly int s_SpecCube1Id = Shader.PropertyToID("unity_SpecCube1");
        static readonly int s_SpecHdr0Id = Shader.PropertyToID("unity_SpecCube0_HDR");
        static readonly int s_SpecHdr1Id = Shader.PropertyToID("unity_SpecCube1_HDR");
        static readonly int s_SpecMin0Id = Shader.PropertyToID("unity_SpecCube0_BoxMin");
        static readonly int s_SpecMin1Id = Shader.PropertyToID("unity_SpecCube1_BoxMin");
        static readonly int s_SpecMax0Id = Shader.PropertyToID("unity_SpecCube0_BoxMax");
        static readonly int s_SpecMax1Id = Shader.PropertyToID("unity_SpecCube1_BoxMax");
        static readonly int s_SpecPos0Id = Shader.PropertyToID("unity_SpecCube0_ProbePosition");
        static readonly int s_SpecPos1Id = Shader.PropertyToID("unity_SpecCube1_ProbePosition");
        static readonly int s_WorldToLightId = Shader.PropertyToID("unity_WorldToLight");
        static readonly int s_LightTexture0Id = Shader.PropertyToID("_LightTexture0");
        static readonly int s_4LightPosX0Id = Shader.PropertyToID("unity_4LightPosX0");
        static readonly int s_4LightPosY0Id = Shader.PropertyToID("unity_4LightPosY0");
        static readonly int s_4LightPosZ0Id = Shader.PropertyToID("unity_4LightPosZ0");
        static readonly int s_4LightAtten0Id = Shader.PropertyToID("unity_4LightAtten0");
        static readonly int s_UnityLightColorId = Shader.PropertyToID("unity_LightColor");

        static void SyncNativeDrawStringIds(PerObjectData perObjectData, bool isBuiltinForward)
        {
            uint needed = StrMaskBase;
            if ((perObjectData & (PerObjectData.LightData | PerObjectData.LightIndices)) != 0) needed |= StrMaskPerObjLights;
            if ((perObjectData & PerObjectData.Lightmaps) != 0) needed |= StrMaskLightmaps | StrMaskProbes;
            if ((perObjectData & (PerObjectData.LightProbe | PerObjectData.OcclusionProbe)) != 0) needed |= StrMaskProbes;
            if ((perObjectData & (PerObjectData.ReflectionProbes | PerObjectData.ReflectionProbeData)) != 0) needed |= StrMaskReflections;
            if (isBuiltinForward) needed |= StrMaskBuiltinForward | StrMaskLightmaps | StrMaskProbes | StrMaskReflections;

            uint epoch = GfxStream.CurrentStreamEpoch;
            if (epoch == s_SyncedStringIdsEpoch && (s_SyncedStringIdsMask & needed) == needed)
            {
                SpeedTreeWindSystem.SyncNativeWindProfiles();
                return;
            }
            if (epoch != s_SyncedStringIdsEpoch)
            {
                s_NativeStringIds = default;
                s_SyncedStringIdsMask = 0;
                s_SyncedStringIdsEpoch = epoch;
            }
            uint missing = needed & ~s_SyncedStringIdsMask;
            if ((missing & StrMaskBase) != 0)
            {
                s_NativeStringIds.RenderingLayer = GfxStream.InternPropertyIdForNative(s_RenderingLayerId);
            }
            if ((missing & StrMaskPerObjLights) != 0)
            {
                s_NativeStringIds.LightData = GfxStream.InternPropertyIdForNative(s_LightDataId);
                s_NativeStringIds.LightIndices = GfxStream.InternPropertyIdForNative(s_LightIndicesId);
            }
            if ((missing & StrMaskLightmaps) != 0)
            {
                s_NativeStringIds.Lightmap = GfxStream.InternPropertyIdForNative(s_LightmapId);
                s_NativeStringIds.LightmapInd = GfxStream.InternPropertyIdForNative(s_LightmapIndId);
                s_NativeStringIds.ShadowMask = GfxStream.InternPropertyIdForNative(s_ShadowMaskId);
                s_NativeStringIds.LightmapST = GfxStream.InternPropertyIdForNative(s_LightmapSTId);
                s_NativeStringIds.LightmapHDR = GfxStream.InternPropertyIdForNative(s_LightmapHDRId);
                var kwNames = BakedLighting.DrawKeywordNames;
                for (int k = 0; k < BakedLighting.DrawKeywordCount; k++)
                    s_NativeStringIds.KwIds[k] = GfxStream.InternStringForNative(kwNames[k]);
            }
            if ((missing & StrMaskProbes) != 0)
            {
                s_NativeStringIds.SH[0] = GfxStream.InternPropertyIdForNative(s_SHArId);
                s_NativeStringIds.SH[1] = GfxStream.InternPropertyIdForNative(s_SHAgId);
                s_NativeStringIds.SH[2] = GfxStream.InternPropertyIdForNative(s_SHAbId);
                s_NativeStringIds.SH[3] = GfxStream.InternPropertyIdForNative(s_SHBrId);
                s_NativeStringIds.SH[4] = GfxStream.InternPropertyIdForNative(s_SHBgId);
                s_NativeStringIds.SH[5] = GfxStream.InternPropertyIdForNative(s_SHBbId);
                s_NativeStringIds.SH[6] = GfxStream.InternPropertyIdForNative(s_SHCId);
                s_NativeStringIds.ProbesOcclusion = GfxStream.InternPropertyIdForNative(s_ProbesOcclusionId);
            }
            if ((missing & StrMaskReflections) != 0)
            {
                s_NativeStringIds.SpecCube0 = GfxStream.InternPropertyIdForNative(s_SpecCube0Id);
                s_NativeStringIds.SpecCube1 = GfxStream.InternPropertyIdForNative(s_SpecCube1Id);
                s_NativeStringIds.SpecHdr0 = GfxStream.InternPropertyIdForNative(s_SpecHdr0Id);
                s_NativeStringIds.SpecHdr1 = GfxStream.InternPropertyIdForNative(s_SpecHdr1Id);
                s_NativeStringIds.SpecMin0 = GfxStream.InternPropertyIdForNative(s_SpecMin0Id);
                s_NativeStringIds.SpecMin1 = GfxStream.InternPropertyIdForNative(s_SpecMin1Id);
                s_NativeStringIds.SpecMax0 = GfxStream.InternPropertyIdForNative(s_SpecMax0Id);
                s_NativeStringIds.SpecMax1 = GfxStream.InternPropertyIdForNative(s_SpecMax1Id);
                s_NativeStringIds.SpecPos0 = GfxStream.InternPropertyIdForNative(s_SpecPos0Id);
                s_NativeStringIds.SpecPos1 = GfxStream.InternPropertyIdForNative(s_SpecPos1Id);
            }
            if ((missing & StrMaskBuiltinForward) != 0)
            {
                s_NativeStringIds.KwIds[7] = GfxStream.InternStringForNative("SHADOWS_SCREEN");
                s_NativeStringIds.KwIds[8] = GfxStream.InternStringForNative("VERTEXLIGHT_ON");
                s_NativeStringIds.WorldSpaceLightPos0 = GfxStream.InternPropertyIdForNative(s_WorldSpaceLightPos0Id);
                s_NativeStringIds.LightColor0 = GfxStream.InternPropertyIdForNative(s_LightColor0Id);
                s_NativeStringIds.WorldToLight = GfxStream.InternPropertyIdForNative(s_WorldToLightId);
                s_NativeStringIds.LightTexture0 = GfxStream.InternPropertyIdForNative(s_LightTexture0Id);
                s_NativeStringIds.LightTextureB0 = GfxStream.InternPropertyIdForNative(s_LightTextureB0Id);
                s_NativeStringIds.OcclusionMaskSelector = GfxStream.InternPropertyIdForNative(s_OcclusionMaskSelectorId);
                s_NativeStringIds.FourLightPosX0 = GfxStream.InternPropertyIdForNative(s_4LightPosX0Id);
                s_NativeStringIds.FourLightPosY0 = GfxStream.InternPropertyIdForNative(s_4LightPosY0Id);
                s_NativeStringIds.FourLightPosZ0 = GfxStream.InternPropertyIdForNative(s_4LightPosZ0Id);
                s_NativeStringIds.FourLightAtten0 = GfxStream.InternPropertyIdForNative(s_4LightAtten0Id);
                s_NativeStringIds.UnityLightColor = GfxStream.InternPropertyIdForNative(s_UnityLightColorId);
                var addKws = ForwardLights.AddKeywords;
                for (int k = 0; k < addKws.Length && k < 5; k++)
                    s_NativeStringIds.KwAddLight[k] = GfxStream.InternStringForNative(addKws[k]);
            }
            // Note: interning may have rolled `CurrentStreamEpoch` if stream buffer synced.
            s_SyncedStringIdsEpoch = GfxStream.CurrentStreamEpoch;
            s_SyncedStringIdsMask |= missing;
            RenderWorldNative.DrawTableSetStringIds(in s_NativeStringIds);
            SpeedTreeWindSystem.SyncNativeWindProfiles();
        }

        // Native SortingGroup sync state (zero work when no SortingGroups exist or unchanged).
        static int s_SyncedSortingGroupVersion = -1;
        static int s_SyncedSortingGroupLayoutEpoch = -1;
        static int s_SyncedSortingGroupRendererGen = -1;
        static int s_SyncedSortingGroupCount;
        static bool s_SyncedSortingGroupHasRect;
        static NativeSortingGroupDesc[] s_NativeSortingGroupScratch = new NativeSortingGroupDesc[16];
        static int[] s_RendererGroupSlotScratch = new int[64];
        static readonly Dictionary<SortingGroup, int> s_SortingGroupSlotMap =
            new Dictionary<SortingGroup, int>(ReferenceEqualityComparer.Instance);

        static unsafe void EnsureNativeSortingGroupsSynced()
        {
            bool anyLive = SortingGroup.HasAnyLive;
            int version = SortingGroup.s_StateVersion;
            int layoutEpoch = RenderRegistry.Renderers.SlotLayoutEpoch;
            int rendererGen = RenderRegistry.Renderers.Generation;
            if (!anyLive)
            {
                if (s_SyncedSortingGroupCount != 0)
                {
                    s_SyncedSortingGroupCount = 0;
                    s_SyncedSortingGroupHasRect = false;
                    s_SyncedSortingGroupVersion = version;
                    s_SyncedSortingGroupLayoutEpoch = layoutEpoch;
                    s_SyncedSortingGroupRendererGen = rendererGen;
                    RenderWorldNative.SyncSortingGroups(ReadOnlySpan<NativeSortingGroupDesc>.Empty, ReadOnlySpan<int>.Empty);
                }
                return;
            }
            if (!s_SyncedSortingGroupHasRect
                && version == s_SyncedSortingGroupVersion
                && layoutEpoch == s_SyncedSortingGroupLayoutEpoch
                && rendererGen == s_SyncedSortingGroupRendererGen)
                return;

            var active = SortingGroup.ActiveGroups;
            int groupCount = active.Count;
            if (s_NativeSortingGroupScratch.Length < groupCount)
                s_NativeSortingGroupScratch = new NativeSortingGroupDesc[Math.Max(groupCount, s_NativeSortingGroupScratch.Length * 2)];
            s_SortingGroupSlotMap.Clear();
            for (int i = 0; i < groupCount; i++)
                s_SortingGroupSlotMap[active[i]] = i;

            bool anyRect = false;
            for (int i = 0; i < groupCount; i++)
            {
                var g = active[i];
                var t = g.m_GameObject?.m_Transform;
                TransformHierarchyHeader* hdr = null;
                uint tslot = 0;
                Vector3 fallbackPos = default;
                if (t != null)
                {
                    if (!t.TryGetNativeTransformHandle(out hdr, out tslot, out _)
                        || (hdr->Flags & TransformHierarchyHeader.HierarchyFlagHasRect) != 0)
                    {
                        hdr = null;
                        fallbackPos = t.position;
                        anyRect = true;
                    }
                }
                int parentSlot = -1;
                if (!g.m_SortAtRoot && t != null && t.m_Parent != null)
                {
                    var parentGroup = SortingGroup.NearestFrom(t.m_Parent);
                    if (parentGroup != null && s_SortingGroupSlotMap.TryGetValue(parentGroup, out int pIdx))
                        parentSlot = pIdx;
                }
                s_NativeSortingGroupScratch[i] = new NativeSortingGroupDesc
                {
                    TransformHeader = hdr,
                    InstanceId = g.GetInstanceID(),
                    SortingLayerId = g.m_SortingLayerID,
                    SortingLayerValue = SortingLayer.GetLayerValueFromID(g.m_SortingLayerID),
                    SortingOrder = g.m_SortingOrder,
                    ParentGroupSlot = parentSlot,
                    TransformSlot = tslot,
                    FallbackPos = fallbackPos,
                    SortAtRoot = g.m_SortAtRoot ? (byte)1 : (byte)0,
                    Enabled = g.isActiveAndEnabled ? (byte)1 : (byte)0,
                };
            }

            int rCount = RenderRegistry.Renderers.SlotCapacity;
            if (s_RendererGroupSlotScratch.Length < rCount)
                s_RendererGroupSlotScratch = new int[Math.Max(rCount, s_RendererGroupSlotScratch.Length * 2)];
            for (int s = 0; s < rCount; s++)
            {
                var r = RenderRegistry.Renderers.SlotAt(s);
                if (r is null || r.m_Destroyed)
                {
                    s_RendererGroupSlotScratch[s] = -1;
                    continue;
                }
                var enc = SortingGroup.Enclosing(r);
                s_RendererGroupSlotScratch[s] = (enc != null && s_SortingGroupSlotMap.TryGetValue(enc, out int gs)) ? gs : -1;
            }
            s_SortingGroupSlotMap.Clear();

            RenderWorldNative.SyncSortingGroups(
                s_NativeSortingGroupScratch.AsSpan(0, groupCount),
                s_RendererGroupSlotScratch.AsSpan(0, rCount));
            s_SyncedSortingGroupCount = groupCount;
            s_SyncedSortingGroupHasRect = anyRect;
            s_SyncedSortingGroupVersion = version;
            s_SyncedSortingGroupLayoutEpoch = layoutEpoch;
            s_SyncedSortingGroupRendererGen = rendererGen;
        }

        // Reusable scratch buffers for zero-alloc per-object light syncing into native DrawTable.
        static NativePreparedLight[] s_NativeDrawLightsScratch = new NativePreparedLight[32];
        static NativeObjectIndexRange[] s_NativeDrawSlotRangesScratch = new NativeObjectIndexRange[64];

        static void SyncNativePerObjectLights(CullingData data, int mainLight, bool lightmaps)
        {
            bool measuredIndices = Compat.CullingIndexListsMeasured;
            int resolvedMain = Culling.ResolveMainLightIndex(data, mainLight);
            Light mainLightObj = resolvedMain >= 0 ? data.Lights[resolvedMain].light : null;
            int mainCullingMask = mainLightObj != null ? mainLightObj.cullingMask : 0;
            bool mainInLightmap = mainLightObj != null && InLightmap(mainLightObj);

            var prepared = Culling.EnsurePreparedLights(data, out bool hasSubtractive);
            int lightCount = 0;
            if (prepared.Length > 0)
            {
                if (s_NativeDrawLightsScratch.Length < prepared.Length)
                    s_NativeDrawLightsScratch = new NativePreparedLight[Math.Max(prepared.Length, s_NativeDrawLightsScratch.Length * 2)];
                for (int i = 0; i < prepared.Length; i++)
                {
                    ref readonly var p = ref prepared[i];
                    int mapped = data.MapLightIndex(p.Index);
                    if (mapped < 0) continue;
                    var nl = new NativePreparedLight
                    {
                        MappedIndex = mapped,
                        LightType = (int)p.Type,
                        CullingMask = p.CullingMask,
                        InLightmap = p.InLightmap ? 1u : 0u,
                        Position = p.Position,
                        RangeSq = p.RangeSq,
                        FalloffFactor = p.FalloffFactor,
                        Brightness = p.Brightness,
                        DirectionalImportance = p.DirectionalImportance,
                        RenderModeBias = p.RenderModeBiasValue,
                    };
                    if (p.Type == LightType.Spot)
                    {
                        nl.PlaneN[0] = p.P0N; nl.PlaneAbsN[0] = p.P0A; nl.PlaneD[0] = p.P0D;
                        nl.PlaneN[1] = p.P1N; nl.PlaneAbsN[1] = p.P1A; nl.PlaneD[1] = p.P1D;
                        nl.PlaneN[2] = p.P2N; nl.PlaneAbsN[2] = p.P2A; nl.PlaneD[2] = p.P2D;
                        nl.PlaneN[3] = p.P3N; nl.PlaneAbsN[3] = p.P3A; nl.PlaneD[3] = p.P3D;
                        nl.PlaneN[4] = p.P4N; nl.PlaneAbsN[4] = p.P4A; nl.PlaneD[4] = p.P4D;
                        nl.PlaneN[5] = p.P5N; nl.PlaneAbsN[5] = p.P5A; nl.PlaneD[5] = p.P5D;
                    }
                    s_NativeDrawLightsScratch[lightCount++] = nl;
                }
            }

            if (measuredIndices)
                Culling.EnsureLightIndices(data);
            if (measuredIndices && data.LightIndicesBuilt)
            {
                int rCount = RenderRegistry.Renderers.SlotCapacity;
                if (s_NativeDrawSlotRangesScratch.Length < rCount)
                    s_NativeDrawSlotRangesScratch = new NativeObjectIndexRange[Math.Max(rCount, s_NativeDrawSlotRangesScratch.Length * 2)];
                for (int s = 0; s < rCount; s++)
                {
                    var r = RenderRegistry.Renderers.SlotAt(s);
                    if (r != null && data.RendererLightRanges.TryGetValue(r, out var rg))
                        s_NativeDrawSlotRangesScratch[s] = new NativeObjectIndexRange { Offset = (uint)rg.Offset, Count = (uint)rg.Count };
                    else
                        s_NativeDrawSlotRangesScratch[s] = default;
                }
                RenderWorldNative.DrawTableSetPerObjectLights(
                    enabled: true,
                    lightmapsEnabled: lightmaps,
                    hasSubtractiveLight: data.HasSubtractiveLight,
                    mainLightCullingMask: mainCullingMask,
                    mainLightInLightmap: mainInLightmap,
                    lights: s_NativeDrawLightsScratch.AsSpan(0, lightCount),
                    cullingIndices: CollectionsMarshal.AsSpan(data.LightIndices),
                    cullingInLightmap: CollectionsMarshal.AsSpan(data.LightInLightmap),
                    slotRanges: s_NativeDrawSlotRangesScratch.AsSpan(0, rCount));
                return;
            }

            RenderWorldNative.DrawTableSetPerObjectLights(
                enabled: true,
                lightmapsEnabled: lightmaps,
                hasSubtractiveLight: hasSubtractive,
                mainLightCullingMask: mainCullingMask,
                mainLightInLightmap: mainInLightmap,
                lights: s_NativeDrawLightsScratch.AsSpan(0, lightCount),
                cullingIndices: ReadOnlySpan<int>.Empty,
                cullingInLightmap: ReadOnlySpan<byte>.Empty,
                slotRanges: ReadOnlySpan<NativeObjectIndexRange>.Empty);
        }

        sealed class NativeDrawTableState
        {
            internal readonly uint TableId;
            internal uint Stamp = 1;
            internal bool Populated;
            internal bool IsShadows;
            internal byte PassMode;
            internal int EntryCount;
            internal CachedDrawTableMaterial[] Materials = new CachedDrawTableMaterial[64];
            internal int MaterialCount;
            internal readonly Dictionary<Material, uint> MaterialMap = new Dictionary<Material, uint>(ReferenceEqualityComparer.Instance);
            internal int LodEpoch = -1;
            internal int PassGen = -1;
            internal int MeshVersion = -1;
            internal int RendererVersion = -1;
            internal int TexDestroyed = -1;
            internal int WindEpoch = -1;
            internal int LastAnyMatVersion = -1;
            internal int LastTexSync = -1;
            internal int LightmapVersion = -1;
            internal int ProbeSetVersion = -1;
            internal long ReflectionVersion = -1;
            internal LightProbeOutsideHullStrategy OutsideHullStrategy;
            internal int LppvCount = -1;
            internal uint LightingProfileMask;
            internal string Pipeline;
            internal string[] Tags;
            internal bool UseSortLayer;
            internal bool AnyTextMesh;
            internal float ScaleW = -1f;
            internal float ScaleH = -1f;
            internal int SkinPass = -1;
            internal readonly List<int> SkinnedSlots = new List<int>(16);
            internal long LastUseTick;

            internal NativeDrawTableState(uint tableId) { TableId = tableId; }

            internal void Clear()
            {
                if (MaterialCount > 0)
                {
                    Array.Clear(Materials, 0, MaterialCount);
                    MaterialCount = 0;
                }
                MaterialMap.Clear();
                EntryCount = 0;
                Populated = false;
                Stamp++;
                if (Stamp == 0) Stamp = 1;
                LodEpoch = -1;
                MeshVersion = -1;
                RendererVersion = -1;
                TexDestroyed = -1;
                WindEpoch = -1;
                LastAnyMatVersion = -1;
                LastTexSync = -1;
                LightmapVersion = -1;
                ProbeSetVersion = -1;
                ReflectionVersion = -1;
                LppvCount = -1;
                LightingProfileMask = 0;
                SkinPass = -1;
                SkinnedSlots.Clear();
                Tags = null;
                RenderWorldNative.DrawTableReset(TableId, 0);
            }
        }

        static readonly NativeDrawTableState[] s_NativeDrawTables = CreateNativeDrawTables();
        static long s_NativeDrawTableUseTick;
        static NativeDrawEntry[] s_PopulateEntriesScratch = new NativeDrawEntry[16];
        static NativeSortKey[] s_FallbackKeysScratch = new NativeSortKey[64];
        static NativeSortLevel[] s_FallbackGroupLevelsScratch = new NativeSortLevel[32];
        static uint[] s_UncachedSlotsScratch = new uint[64];
        static uint[] s_FallbackSlotsScratch = new uint[64];

        static NativeDrawTableState[] CreateNativeDrawTables()
        {
            var tables = new NativeDrawTableState[MaxNativeDrawTables];
            for (int i = 0; i < MaxNativeDrawTables; i++)
                tables[i] = new NativeDrawTableState((uint)i);
            return tables;
        }

        static NativeDrawTableState AcquireNativeDrawTable(bool isShadows, byte passMode, bool useSortLayer, uint lightingProfileMask, List<string> passTags)
        {
            long tick = ++s_NativeDrawTableUseTick;
            if (isShadows)
            {
                var t = s_NativeDrawTables[0];
                t.LastUseTick = tick;
                return t;
            }
            int emptyIdx = -1;
            int lruIdx = 1;
            long lruTick = long.MaxValue;
            for (int i = 1; i < MaxNativeDrawTables; i++)
            {
                var t = s_NativeDrawTables[i];
                if (t.Tags != null && !t.IsShadows && t.PassMode == passMode && t.UseSortLayer == useSortLayer
                    && t.LightingProfileMask == lightingProfileMask && SameTags(t.Tags, passTags))
                {
                    t.LastUseTick = tick;
                    return t;
                }
                if (t.Tags == null)
                {
                    if (emptyIdx < 0) emptyIdx = i;
                }
                else if (t.LastUseTick < lruTick)
                {
                    lruTick = t.LastUseTick;
                    lruIdx = i;
                }
            }
            var chosen = s_NativeDrawTables[emptyIdx >= 0 ? emptyIdx : lruIdx];
            chosen.LastUseTick = tick;
            return chosen;
        }

        /// <summary>Releases all cached native draw-table references immediately (called on domain reload,
        /// asset unload, or when a cached renderer/material/mesh was mutated or destroyed).</summary>
        internal static void ClearShadowSlotCache()
        {
            if (s_ShadowSlotCacheDepth != 0) return;
            ClearNativeDrawTableCache();
        }

        static void ClearNativeDrawTableCache()
        {
            for (int i = 0; i < MaxNativeDrawTables; i++)
                s_NativeDrawTables[i].Clear();
            s_SyncedSortingGroupVersion = -1;
            s_SyncedSortingGroupLayoutEpoch = -1;
            s_SyncedSortingGroupRendererGen = -1;
            s_SyncedSortingGroupCount = 0;
            s_SyncedSortingGroupHasRect = false;
            s_SyncedStringIdsEpoch = 0;
            s_SyncedStringIdsMask = 0;
        }

        /// <summary>End-of-frame hook: keeps valid static draw-table entries across frames, while
        /// immediately dropping references whenever any renderer, material, mesh, or texture was
        /// edited or destroyed so unloaded assets are never retained past the frame.</summary>
        internal static void EndFrameShadowSlotCache()
        {
            if (s_ShadowSlotCacheDepth != 0) return;
            for (int ti = 0; ti < MaxNativeDrawTables; ti++)
            {
                var table = s_NativeDrawTables[ti];
                if (!table.Populated) continue;
                bool drop = table.RendererVersion != Renderer.s_AnyStateVersion
                    || table.MeshVersion != Mesh.s_AnyVersion
                    || table.TexDestroyed != Texture.s_DestroyedEpoch
                    || table.WindEpoch != SpeedTreeWindSystem.TreeRegistryEpoch
                    || table.EntryCount > MaxRetainedShadowSlotDraws;
                if (!drop)
                {
                    for (int i = 0; i < table.MaterialCount; i++)
                    {
                        var m = table.Materials[i].Material;
                        if (m == null || m.m_Destroyed) { drop = true; break; }
                    }
                }
                if (drop) table.Clear();
            }
        }

        static unsafe uint BeginNativeDrawTablePass(NativeDrawTableState table, bool isShadows, byte passMode, bool useSortLayer, uint lightingProfileMask, bool anyTextMesh, List<string> passTags)
        {
            int lodEpoch = Shader.s_LodEpoch;
            int passGen = ShaderPassInfo.s_Generation;
            int meshVersion = Mesh.s_AnyVersion;
            int rendererVersion = Renderer.s_AnyStateVersion;
            int texDestroyed = Texture.s_DestroyedEpoch;
            int windEpoch = SpeedTreeWindSystem.TreeRegistryEpoch;
            int lmVersion = LightmapSettings.s_Version;
            int probeVersion = LightProbes.CurrentRenderSet.Version;
            long reflVersion = ReflectionProbe.SnapshotVersion;
            var outsideHull = GraphicsSettings.lightProbeOutsideHullStrategy;
            int lppvCount = LightProbeProxyVolume.s_StateVersion;
            string pipeline = Shader.s_GlobalRenderPipeline;
            float scaleW = ScalableBufferManager.widthScaleFactor;
            float scaleH = ScalableBufferManager.heightScaleFactor;

            bool reusable = lodEpoch == table.LodEpoch
                && passGen == table.PassGen
                && meshVersion == table.MeshVersion
                && rendererVersion == table.RendererVersion
                && texDestroyed == table.TexDestroyed
                && windEpoch == table.WindEpoch
                && table.IsShadows == isShadows
                && table.PassMode == passMode
                && table.LightingProfileMask == lightingProfileMask
                && (lightingProfileMask == 0 || (lmVersion == table.LightmapVersion && probeVersion == table.ProbeSetVersion && reflVersion == table.ReflectionVersion && outsideHull == table.OutsideHullStrategy && lppvCount == table.LppvCount))
                && SameString(pipeline, table.Pipeline)
                && SameTags(table.Tags, passTags)
                && useSortLayer == table.UseSortLayer
                && anyTextMesh == table.AnyTextMesh
                && scaleW == table.ScaleW
                && scaleH == table.ScaleH
                && table.EntryCount <= MaxRetainedShadowSlotDraws;

            int anyMatVersion = Material.s_AnyVersion;
            int texSync = Texture.s_SyncEpoch;
            if (reusable && (anyMatVersion != table.LastAnyMatVersion || texSync != table.LastTexSync))
            {
                bool texSyncChanged = texSync != table.LastTexSync;
                for (int i = 0; i < table.MaterialCount; i++)
                {
                    ref var cm = ref table.Materials[i];
                    var mat = cm.Material;
                    if (mat == null || mat.m_Destroyed) { reusable = false; break; }
                    mat.Inherit();
                    if (mat.m_Version != cm.Version || texSyncChanged)
                    {
                        if (passMode == RenderWorldNative.PassModeBuiltinForward)
                        {
                            int q = mat.QueueForDraw();
                            bool hd = mat.HasDisabledPasses;
                            var sh = mat.shader;
                            bool hp = sh == null || !sh.IsLodHidden;
                            var passInfo = sh?.PassInfo;
                            int pc = passInfo is { Found: true } ? passInfo.ForwardPasses.Count : 1;
                            bool hasGrab = passInfo is { HasGrabPass: true };
                            int sid = sh != null ? sh.GetInstanceID() : 0;
                            int addPass = mat.PassDisabled("ForwardAdd") ? -1 : ForwardAddPass(sh);
                            bool isVl = ClassifyVertexLit(sh) != VertexLitKind.None;
                            if (hp != cm.HasPass || hd != cm.HasDisabled || q != cm.Queue || pc != cm.PassCount
                                || sid != cm.ShaderId || addPass != cm.ForwardAddPass || isVl != cm.IsVertexLit
                                || hasGrab != cm.HasGrabPass)
                            {
                                reusable = false;
                                break;
                            }
                            if (hp && !hd)
                            {
                                ulong newHandle = mat.SyncFast();
                                if (newHandle != cm.Handle)
                                {
                                    cm.Handle = newHandle;
                                    RenderWorldNative.DrawTableUpdateMaterialHandle(table.TableId, (uint)i, newHandle);
                                }
                            }
                        }
                        else
                        {
                            mat.GetTagListDrawInfo(passTags, out int q, out _, out int pc, out ulong vk, out int sid, out bool hd, out bool hp);
                            bool enInst = mat.enableInstancing;
                            if (hp != cm.HasPass || hd != cm.HasDisabled || q != cm.Queue || pc != cm.PassCount
                                || vk != cm.VariantKey || sid != cm.ShaderId || enInst != cm.EnableInstancing)
                            {
                                reusable = false;
                                break;
                            }
                            if (hp && !hd)
                            {
                                ulong newHandle = mat.SyncFast();
                                if (newHandle != cm.Handle)
                                {
                                    cm.Handle = newHandle;
                                    RenderWorldNative.DrawTableUpdateMaterialHandle(table.TableId, (uint)i, newHandle);
                                }
                            }
                        }
                        cm.Version = mat.m_Version;
                    }
                }
                if (reusable)
                {
                    table.LastAnyMatVersion = anyMatVersion;
                    table.LastTexSync = texSync;
                }
            }

            if (!reusable)
            {
                if (table.MaterialCount > 0)
                {
                    Array.Clear(table.Materials, 0, table.MaterialCount);
                    table.MaterialCount = 0;
                }
                table.MaterialMap.Clear();
                table.EntryCount = 0;
                table.Stamp++;
                if (table.Stamp == 0)
                {
                    RenderWorldNative.DrawTableReset(table.TableId, 0);
                    table.Stamp = 1;
                }
                RenderWorldNative.DrawTableReset(table.TableId, table.Stamp);
                table.IsShadows = isShadows;
                table.PassMode = passMode;
                table.LightingProfileMask = lightingProfileMask;
                table.LodEpoch = lodEpoch;
                table.PassGen = passGen;
                table.MeshVersion = meshVersion;
                table.RendererVersion = rendererVersion;
                table.TexDestroyed = texDestroyed;
                table.WindEpoch = windEpoch;
                table.LightmapVersion = lmVersion;
                table.ProbeSetVersion = probeVersion;
                table.ReflectionVersion = reflVersion;
                table.OutsideHullStrategy = outsideHull;
                table.LppvCount = lppvCount;
                table.Pipeline = pipeline;
                table.Tags = passTags != null ? passTags.ToArray() : Array.Empty<string>();
                table.UseSortLayer = useSortLayer;
                table.AnyTextMesh = anyTextMesh;
                table.ScaleW = scaleW;
                table.ScaleH = scaleH;
                table.SkinPass = SkinnedMeshRenderer.SkinPass;
                table.SkinnedSlots.Clear();
                table.LastAnyMatVersion = anyMatVersion;
                table.LastTexSync = texSync;
            }
            else if (table.SkinnedSlots.Count > 0 && table.SkinPass != SkinnedMeshRenderer.SkinPass)
            {
                long seq = s_Sequence;
                for (int i = 0; i < table.SkinnedSlots.Count; i++)
                {
                    RenderWorldNative.DrawTableSetSlot(table.TableId, (uint)table.SkinnedSlots[i], 0u,
                        RenderWorldNative.DrawSlotFallback, null, 0, 0,
                        ReadOnlySpan<NativeDrawEntry>.Empty, false, 0, 0, false, ZeroDistKey, ref seq);
                }
                table.SkinnedSlots.Clear();
                table.SkinPass = SkinnedMeshRenderer.SkinPass;
            }
            return table.Stamp;
        }

        static uint GetOrRegisterDrawTableMaterial(NativeDrawTableState table, Material mat, byte passMode, List<string> passTags)
        {
            if (table.MaterialMap.TryGetValue(mat, out uint matSlot))
                return matSlot;
            mat.Inherit();
            int queue;
            int passCount;
            ulong variantKey = 0UL;
            int shaderId = 0;
            bool hasDisabled;
            bool hasPass;
            bool enableInst = mat.enableInstancing;
            bool supportsInst = false;
            int addPass = -1;
            bool isVertexLit = false;
            bool hasGrabPass = false;
            if (passMode == RenderWorldNative.PassModeBuiltinForward)
            {
                queue = mat.QueueForDraw();
                hasDisabled = mat.HasDisabledPasses;
                var sh = mat.shader;
                hasPass = sh == null || !sh.IsLodHidden;
                var passInfo = sh?.PassInfo;
                passCount = passInfo is { Found: true } ? passInfo.ForwardPasses.Count : 1;
                hasGrabPass = passInfo is { HasGrabPass: true };
                shaderId = sh != null ? sh.GetInstanceID() : 0;
                addPass = mat.PassDisabled("ForwardAdd") ? -1 : ForwardAddPass(sh);
                isVertexLit = ClassifyVertexLit(sh) != VertexLitKind.None;
            }
            else
            {
                mat.GetTagListDrawInfo(passTags, out queue, out _, out passCount, out variantKey, out shaderId, out hasDisabled, out hasPass);
                supportsInst = enableInst && mat.shader != null && mat.shader.SupportsInstancingFast();
            }
            ulong handle = hasPass && !hasDisabled ? mat.SyncFast() : 0UL;
            int idx = table.MaterialCount++;
            if (idx == table.Materials.Length)
                Array.Resize(ref table.Materials, table.Materials.Length * 2);
            table.Materials[idx] = new CachedDrawTableMaterial
            {
                Material = mat,
                Version = mat.m_Version,
                Queue = queue,
                PassCount = passCount,
                ShaderId = shaderId,
                ForwardAddPass = addPass,
                VariantKey = variantKey,
                Handle = handle,
                HasPass = hasPass,
                HasDisabled = hasDisabled,
                IsVertexLit = isVertexLit,
                HasGrabPass = hasGrabPass,
                EnableInstancing = enableInst,
                SupportsInstancing = supportsInst,
            };
            matSlot = (uint)idx;
            table.MaterialMap[mat] = matSlot;
            return matSlot;
        }

        static unsafe void EmitNativeDirectResult(NativeDrawTableState table, List<string> passTags, in NativeShadowEmitResult res, bool setPassTags = true)
        {
            if (res.StreamBytesLen == 0 || res.SegmentCount == 0) return;
            ref readonly var seg = ref res.SegmentsPtr[0];
            if (res.SubmittedDirect != 0)
            {
                // Already submitted directly from Rust (`unbound-world`) into `unbound-runtime`!
                GfxStream.RecordDirectNativeDraws((int)seg.DrawCommands);
            }
            else
            {
                if (setPassTags && passTags != null && passTags.Count > 0)
                    GfxStream.PassTags(PassTagArrayFor(passTags));
                if (GfxStream.CanDirectSubmitNative)
                {
                    GfxStream.Flush();
                    if (RenderWorldNative.DrawTableSubmitSegment(table.TableId, 0u))
                        GfxStream.RecordDirectNativeDraws((int)seg.DrawCommands);
                    else
                        GfxStream.AppendNativeDrawBytes(
                            res.StreamBytesPtr + seg.ByteOffset, (int)seg.ByteLen, (int)seg.DrawCommands,
                            res.UsedMaterialsPtr, (int)res.UsedMaterialsCount,
                            res.UsedMeshesPtr, (int)res.UsedMeshesCount);
                }
                else
                {
                    GfxStream.AppendNativeDrawBytes(
                        res.StreamBytesPtr + seg.ByteOffset, (int)seg.ByteLen, (int)seg.DrawCommands,
                        res.UsedMaterialsPtr, (int)res.UsedMaterialsCount,
                        res.UsedMeshesPtr, (int)res.UsedMeshesCount);
                }
            }
            Unbound.Runtime.Profiling.RenderStats.ApplyNativeSegment(
                seg.Draws, seg.InternalSetPasses, seg.Triangles, seg.Vertices,
                seg.FirstMaterial, seg.FirstPassCount, seg.FirstSrpKey,
                seg.LastMaterial, seg.LastPassCount, seg.LastSrpKey);
            s_DrawCount += (int)seg.DrawCommands;
            int usedSlots = (int)res.UsedMatSlotsCount;
            for (int u = 0; u < usedSlots; u++)
            {
                ref readonly var cm = ref table.Materials[res.UsedMatSlotsPtr[u]];
                if (cm.Material != null && cm.Material.m_Handle == cm.Handle)
                    cm.Material.MarkProfilerDrawEmitted();
            }
        }

        static unsafe void ReplayNativeMixedList(
            NativeDrawTableState table,
            CullingData data,
            in DrawingSettings drawing,
            RenderQueueRange range,
            List<string> passTags,
            List<DrawItem> listItems,
            CameraContext.RendererListScratch scratch,
            bool isShadows,
            SortingCriteria criteria,
            bool useSortLayer,
            bool useQueue,
            bool useFrontToBack,
            bool optimizeState,
            bool allowAutoInstancing,
            bool srpBatcherSetPass,
            PerObjectData perObjectData,
            uint globalKeywordBits)
        {
            int fbKeyCount = 0;
            int fbLevelCount = 0;
            var fallbackSpan = CollectionsMarshal.AsSpan(listItems);
            bool backToFront = (criteria & SortingCriteria.BackToFront) != 0;
            bool needPerObjLights = !isShadows && (perObjectData & (PerObjectData.LightData | PerObjectData.LightIndices)) != 0;
            bool lightmaps = !isShadows && (perObjectData & PerObjectData.Lightmaps) != 0;
            bool probes = !isShadows && (perObjectData & PerObjectData.LightProbe) != 0;
            bool proxyVolumes = !isShadows && (perObjectData & PerObjectData.LightProbeProxyVolume) != 0;
            bool reflectionProbes = !isShadows && (perObjectData & (PerObjectData.ReflectionProbes | PerObjectData.ReflectionProbeData)) != 0;
            bool pinProbes = reflectionProbes && ReflectionProbe.HasEnabledProbes;
            bool hasBakedProbes = probes && LightProbes.CurrentRenderSet.Positions.Length > 0;

            if (fallbackSpan.Length > 0)
            {
                if (s_FallbackKeysScratch.Length < fallbackSpan.Length)
                    s_FallbackKeysScratch = new NativeSortKey[Math.Max(fallbackSpan.Length, s_FallbackKeysScratch.Length * 2)];
                if (scratch.MaterialHandles.Length < fallbackSpan.Length)
                    Array.Resize(ref scratch.MaterialHandles, Math.Max(fallbackSpan.Length, scratch.MaterialHandles.Length * 2));
                if (needPerObjLights)
                {
                    if (scratch.Order.Length < fallbackSpan.Length)
                        scratch.Order = new int[Math.Max(fallbackSpan.Length, scratch.Order.Length * 2)];
                }
                int keptOrderCount = 0;
                Material lastMat = null;
                int lastShaderId = 0;
                ulong lastVariantKey = 0UL;
                ulong lastMatHandle = 0UL;
                for (int i = 0; i < fallbackSpan.Length; i++)
                {
                    ref readonly var it = ref fallbackSpan[i];
                    if (!it.PreFiltered && LeftOutCore(in it, range, in drawing, motion: false, excludeMotion: false, passTags, scratch))
                        continue;
                    if (needPerObjLights) scratch.Order[keptOrderCount++] = i;
                    uint modeBit = it.Dots.HasValue ? 2u : 0u;
                    bool mirrored = (it.Dots.HasValue || (it.StaticBatchIndexCount > 0 && it.Renderer is MeshRenderer sbMr && sbMr.m_StaticBatchRoot == null))
                        ? false : IsMirrored(in it.Model);
                    int rawLm = (!isShadows && it.Renderer != null) ? it.Renderer.lightmapIndex : -1;
                    int lm = (rawLm >= 0 && rawLm < 0xFFFE) ? rawLm : -1;
                    uint lmBits = isShadows ? 0u : ((uint)(ushort)(lm + 1) << 2);
                    uint stateBits = (mirrored ? 1u : 0u) | modeBit | lmBits;
                    var mat = it.Material;
                    int shaderId = 0;
                    ulong variantKey;
                    if (ReferenceEquals(mat, lastMat))
                    {
                        shaderId = lastShaderId;
                        variantKey = lastVariantKey;
                        scratch.MaterialHandles[i] = lastMatHandle;
                    }
                    else
                    {
                        lastMat = mat;
                        int passIdx = ResolveSrpPassIndex(mat, explicitPass: -1, isShadows: isShadows, scratch);
                        variantKey = lastVariantKey = mat != null ? mat.SrpVariantKeyForPass(passIdx, out shaderId) : 0UL;
                        lastShaderId = shaderId;
                        scratch.MaterialHandles[i] = lastMatHandle = mat != null ? mat.Sync(profileDraw: false) : 0UL;
                    }
                    ulong highKey = useSortLayer
                        ? (((ulong)((uint)it.SortingLayer ^ 0x80000000u) << 32) | ((uint)it.SortingOrder ^ 0x80000000u))
                        : 0UL;
                    uint distKey = (!isShadows && !backToFront && useFrontToBack)
                        ? ((uint)QuantizeOpaqueDistance(it.Distance) ^ 0x80000000u)
                        : ZeroDistKey;
                    ulong queueDist = ((ulong)((uint)(useQueue ? it.Queue : 0) ^ 0x80000000u) << 32) | distKey;
                    ulong stateMat = ((ulong)stateBits << 32) | ((uint)(mat != null ? mat.GetInstanceID() : 0) ^ 0x80000000u);
                    uint glStart = 0;
                    ushort glCount = 0;
                    if (it.Groups != null && it.Groups.Length > 0)
                    {
                        int gLen = it.Groups.Length;
                        if (fbLevelCount + gLen > s_FallbackGroupLevelsScratch.Length)
                            Array.Resize(ref s_FallbackGroupLevelsScratch, Math.Max(fbLevelCount + gLen, s_FallbackGroupLevelsScratch.Length * 2));
                        glStart = (uint)fbLevelCount;
                        glCount = (ushort)Math.Min(gLen, ushort.MaxValue);
                        for (int g = 0; g < glCount; g++)
                        {
                            ref readonly var lv = ref it.Groups[g];
                            s_FallbackGroupLevelsScratch[fbLevelCount++] = new NativeSortLevel
                            {
                                Id = lv.Id,
                                SortingLayer = lv.SortingLayer,
                                SortingOrder = lv.SortingOrder,
                                Distance = lv.Distance,
                            };
                        }
                    }
                    int priority = it.Renderer != null ? it.Renderer.rendererPriority : (Compat.RenderingMeasured ? it.RendererPriority : 0);
                    s_FallbackKeysScratch[fbKeyCount++] = new NativeSortKey
                    {
                        HighKey = highKey,
                        QueueDist = queueDist,
                        VariantKey = variantKey,
                        StateMat = stateMat,
                        Mesh = it.Mesh,
                        Sequence = it.Sequence,
                        ShaderId = (uint)shaderId ^ 0x80000000u,
                        SubmeshOrIndexStart = it.StaticBatchIndexCount > 0 ? it.StaticBatchIndexStart : (uint)it.Submesh,
                        Index = ~i,
                        RendererPriority = priority,
                        Distance = it.Distance,
                        GroupLevelStart = glStart,
                        Queue = it.Queue,
                        SortingLayer = it.SortingLayer,
                        SortingOrder = it.SortingOrder,
                        GroupLevelCount = glCount,
                        SortFlags = 0,
                    };
                }
                if (needPerObjLights && keptOrderCount > 0)
                {
                    ApplyPerObjectLightsCore(data, listItems, scratch.Order.AsSpan(0, keptOrderCount), drawing.mainLightIndex, lightmaps,
                        scratch.RendererPlainLights, scratch.RendererBaseLights, scratch.RendererLights, scratch.QueuedLights);
                }
            }

            SyncNativeDrawStringIds(isShadows ? PerObjectData.None : perObjectData, isBuiltinForward: false);
            bool anyFallback = fbKeyCount > 0;
            uint mixRlmStrId = GfxStream.TryGetInternedPropertyId(s_RenderingLayerId);
            uint mixStreamEpoch = GfxStream.CurrentStreamEpoch;
            var mixEp = new NativeShadowEmitParams
            {
                SequenceStart = s_Sequence,
                Stamp = table.Stamp,
                RangeLow = range.lowerBound,
                RangeHigh = range.upperBound,
                SortingCriteria = (uint)criteria,
                PerObjectData = (uint)perObjectData,
                GlobalKeywordBits = globalKeywordBits,
                DefaultRenderingLayerMask = DefaultRenderingLayerMask,
                RenderingLayerStrId = mixRlmStrId,
                UseQueue = useQueue ? (byte)1 : (byte)0,
                OptimizeState = (!backToFront && optimizeState) ? (byte)1 : (byte)0,
                AllowAutoInstancing = allowAutoInstancing ? (byte)1 : (byte)0,
                SrpBatcherSetPass = srpBatcherSetPass ? (byte)1 : (byte)0,
                CanDirectEmit = 1,
                PassMode = RenderWorldNative.PassModeSrpTagged,
                DirectSubmit = 0,
                AllSortingLayers = 1,
                IsShadows = isShadows ? (byte)1 : (byte)0,
            };

            RenderWorldNative.DrawTableSortAndEmitMixed(
                table.TableId,
                in mixEp,
                s_FallbackKeysScratch.AsSpan(0, fbKeyCount),
                out var mixRes,
                s_FallbackGroupLevelsScratch.AsSpan(0, fbLevelCount));
            if (mixRes.NeedsRlmStringId != 0)
            {
                GfxStream.PassTags(PassTagArrayFor(passTags));
                mixRlmStrId = GfxStream.InternPropertyIdForNative(s_RenderingLayerId);
                mixStreamEpoch = GfxStream.CurrentStreamEpoch;
                mixEp.RenderingLayerStrId = mixRlmStrId;
                RenderWorldNative.DrawTableSortAndEmitMixed(table.TableId, in mixEp, ReadOnlySpan<NativeSortKey>.Empty, out mixRes);
            }
            if (mixRes.SegmentCount == 0) return;

            GfxStream.PassTags(PassTagArrayFor(passTags));
            var mixedDispatch = ComputeSrpDispatchContext(isShadows, isMotion: false, passTags, range);
            bool checkWindTrees = SpeedTreeWindSystem.HasWindTrees;
            bool measureDotsCrossFade = Compat.RenderingMeasured;
            DrawKeywordTracker keywords = anyFallback ? DrawKeywordTracker.Capture() : default;
            var probeSnapshot = (anyFallback && pinProbes) ? ReflectionProbe.PinSnapshot() : default;
            Material lastPassCountMat = null;
            int lastPassCount = 1;
            int lastSrpPassIndex = -1;
            bool lastHasDisabledTagPass = false;
            var emitItems = CollectionsMarshal.AsSpan(listItems);
            bool attachedPendingHandles = false;
            bool canDirectSubmit = GfxStream.CanDirectSubmitNative;

            try
            {
                int segCount = (int)mixRes.SegmentCount;
                for (int si = 0; si < segCount; si++)
                {
                    ref readonly var seg = ref mixRes.SegmentsPtr[si];
                    if (seg.FallbackIndex < 0)
                    {
                        if (GfxStream.CurrentStreamEpoch != mixStreamEpoch)
                        {
                            mixStreamEpoch = GfxStream.CurrentStreamEpoch;
                            attachedPendingHandles = false;
                            SyncNativeDrawStringIds(perObjectData, isBuiltinForward: false);
                            mixRlmStrId = GfxStream.InternPropertyIdForNative(s_RenderingLayerId);
                            mixEp.RenderingLayerStrId = mixRlmStrId;
                            mixEp.SortingCriteria = (uint)criteria | RenderWorldNative.SortFlagSkipSort;
                            RenderWorldNative.DrawTableSortAndEmitMixed(table.TableId, in mixEp, ReadOnlySpan<NativeSortKey>.Empty, out mixRes);
                            seg = ref mixRes.SegmentsPtr[si];
                        }
                        if (anyFallback) keywords.Apply(keywords.GlobalBits);
                        if (canDirectSubmit)
                        {
                            GfxStream.Flush();
                            if (RenderWorldNative.DrawTableSubmitSegment(table.TableId, (uint)si))
                                GfxStream.RecordDirectNativeDraws((int)seg.DrawCommands);
                            else
                                GfxStream.AppendNativeDrawBytes(
                                    mixRes.StreamBytesPtr + seg.ByteOffset, (int)seg.ByteLen, (int)seg.DrawCommands,
                                    attachedPendingHandles ? null : mixRes.UsedMaterialsPtr, attachedPendingHandles ? 0 : (int)mixRes.UsedMaterialsCount,
                                    attachedPendingHandles ? null : mixRes.UsedMeshesPtr, attachedPendingHandles ? 0 : (int)mixRes.UsedMeshesCount);
                        }
                        else
                        {
                            GfxStream.AppendNativeDrawBytes(
                                mixRes.StreamBytesPtr + seg.ByteOffset, (int)seg.ByteLen, (int)seg.DrawCommands,
                                attachedPendingHandles ? null : mixRes.UsedMaterialsPtr, attachedPendingHandles ? 0 : (int)mixRes.UsedMaterialsCount,
                                attachedPendingHandles ? null : mixRes.UsedMeshesPtr, attachedPendingHandles ? 0 : (int)mixRes.UsedMeshesCount);
                            attachedPendingHandles = true;
                        }
                        Unbound.Runtime.Profiling.RenderStats.ApplyNativeSegment(
                            seg.Draws, seg.InternalSetPasses, seg.Triangles, seg.Vertices,
                            seg.FirstMaterial, seg.FirstPassCount, seg.FirstSrpKey,
                            seg.LastMaterial, seg.LastPassCount, seg.LastSrpKey);
                        s_DrawCount += (int)seg.DrawCommands;
                    }
                    else
                    {
                        int fi = seg.FallbackIndex;
                        ref readonly var item = ref emitItems[fi];
                        ulong matHandle = scratch.MaterialHandles[fi];
                        int drawnPasses;
                        int srpPassIndex;
                        bool hasDisabledTagPass;
                        if (ReferenceEquals(item.Material, lastPassCountMat))
                        {
                            drawnPasses = lastPassCount;
                            srpPassIndex = lastSrpPassIndex;
                            hasDisabledTagPass = lastHasDisabledTagPass;
                        }
                        else
                        {
                            lastPassCountMat = item.Material;
                            hasDisabledTagPass = lastHasDisabledTagPass = HasDisabledTagPass(item.Material, passTags);
                            if (!hasDisabledTagPass && item.Material.shader?.PassInfo is { Found: true } listed)
                            {
                                var pm = MatchListPasses(listed, scratch);
                                drawnPasses = lastPassCount = pm.Count;
                                srpPassIndex = lastSrpPassIndex = pm.HasAny ? pm.FirstPass : -1;
                            }
                            else
                            {
                                drawnPasses = lastPassCount = 1;
                                srpPassIndex = lastSrpPassIndex = -1;
                            }
                        }
                        if (hasDisabledTagPass && ShaderPassInfo.Of(item.Material.shader) is ShaderPassInfo info)
                        {
                            foreach (var p in TaggedPasses(item.Material, info, passTags, includeDisabled: false))
                                EmitRendererListDraw(in item, item.Material, matHandle, p, lightmaps: lightmaps, probes: probes, proxyVolumes: proxyVolumes,
                                    checkReflectionProbes: pinProbes, checkWindTrees: checkWindTrees, measureDotsCrossFade: measureDotsCrossFade,
                                    passes: 1, profileDraw: true, srpBatcherSetPass: srpBatcherSetPass, srpPassIndex: p, ref keywords, mixedDispatch);
                            continue;
                        }
                        // Coalesce consecutive fallback instanced Terrain patches (matches DrawRendererList Path 2).
                        if (item.Setup.HasValue && si + 1 < segCount
                            && IsInstancedTerrainPatch(in item, item.Material, hasOverride: false, passTags, out var headTr, out var headTp))
                        {
                            int maxEnd = Math.Min(segCount, si + GfxStream.MaxGpuInstancesPerBatch);
                            var models = scratch.InstancedModels;
                            var tpData = scratch.InstancedTerrainPatchData;
                            models[0] = item.Model;
                            tpData[0] = headTp;
                            long totalTris = item.Triangles;
                            long totalVerts = item.Vertices;
                            int batchLen = 1;
                            for (int sj = si + 1; sj < maxEnd; sj++)
                            {
                                int nextFi = mixRes.SegmentsPtr[sj].FallbackIndex;
                                if (nextFi < 0 || scratch.MaterialHandles[nextFi] != matHandle) break;
                                ref readonly var next = ref emitItems[nextFi];
                                if (next.Mesh != item.Mesh || next.Submesh != item.Submesh) break;
                                if (!ReferenceEquals(next.Renderer, headTr)) break;
                                if (!IsInstancedTerrainPatch(in next, next.Material, hasOverride: false, passTags, out _, out var nextTp))
                                    break;
                                if (next.Model != item.Model) break;
                                models[batchLen] = next.Model;
                                tpData[batchLen] = nextTp;
                                totalTris += next.Triangles;
                                totalVerts += next.Vertices;
                                batchLen++;
                            }
                            if (batchLen >= 2)
                            {
                                EmitRendererListInstancedBatch(in item, item.Material, matHandle, GfxStream.TaggedPasses,
                                    models.AsSpan(0, batchLen), ReadOnlySpan<Vector4>.Empty, tpData.AsSpan(0, batchLen),
                                    totalTris, totalVerts, lightmaps: lightmaps, probes: probes, proxyVolumes: proxyVolumes,
                                    checkReflectionProbes: pinProbes, checkWindTrees: checkWindTrees,
                                    passes: drawnPasses, profileDraw: true, srpBatcherSetPass: srpBatcherSetPass, srpPassIndex: srpPassIndex, ref keywords);
                                si += batchLen - 1;
                                continue;
                            }
                        }
                        // Coalesce consecutive compatible fallback MeshRenderers (e.g. SpeedTree wind trees).
                        if (allowAutoInstancing && si + 1 < segCount
                            && CanAutoInstance(in item, item.Material, lightmaps: lightmaps, probes: probes, hasBakedProbes: hasBakedProbes,
                                checkWindTrees: checkWindTrees, hasOverride: false, passTags,
                                out var headMr, out bool headLightmapped, out var headWind, out bool headWindDrawn, out bool headWindMotion))
                        {
                            bool headMirrored = IsMirrored(in item.Model);
                            uint headRlm = headMr.renderingLayerMask;
                            int headLmIdx = headLightmapped ? headMr.lightmapIndex : -1;
                            int maxEnd = Math.Min(segCount, si + GfxStream.MaxGpuInstancesPerBatch);
                            int batchLen = 1;
                            for (int sj = si + 1; sj < maxEnd; sj++)
                            {
                                int nextFi = mixRes.SegmentsPtr[sj].FallbackIndex;
                                if (nextFi < 0 || scratch.MaterialHandles[nextFi] != matHandle) break;
                                ref readonly var next = ref emitItems[nextFi];
                                if (next.Mesh != item.Mesh || next.Submesh != item.Submesh) break;
                                if (!CanAutoInstance(in next, next.Material, lightmaps: lightmaps, probes: probes, hasBakedProbes: hasBakedProbes,
                                    checkWindTrees: checkWindTrees, hasOverride: false, passTags,
                                    out var nextMr, out bool nextLightmapped, out var nextWind, out bool nextWindDrawn, out bool nextWindMotion))
                                    break;
                                if (IsMirrored(in next.Model) != headMirrored || nextMr.renderingLayerMask != headRlm) break;
                                if (headLightmapped != nextLightmapped) break;
                                if (headLightmapped && nextMr.lightmapIndex != headLmIdx) break;
                                if (probes && !headLightmapped && nextMr.lightProbeUsage != headMr.lightProbeUsage) break;
                                if (checkWindTrees && (!ReferenceEquals(nextWind, headWind) || nextWindDrawn != headWindDrawn || nextWindMotion != headWindMotion)) break;
                                if (pinProbes && !ReflectionProbe.SameProbeBlend(headMr, nextMr, srp: true)) break;
                                if (!SameDrawProperties(item.Properties, next.Properties) || !ReferenceEquals(item.TypedProperties, next.TypedProperties)) break;
                                batchLen++;
                            }
                            if (batchLen >= 2)
                            {
                                var models = scratch.InstancedModels;
                                var lmSts = scratch.InstancedLightmapSts;
                                long totalTris = 0;
                                long totalVerts = 0;
                                bool markWind = headWind != null && SpeedTreeWindSystem.AnyWind;
                                for (int k = 0; k < batchLen; k++)
                                {
                                    ref readonly var member = ref emitItems[mixRes.SegmentsPtr[si + k].FallbackIndex];
                                    if (markWind) SpeedTreeWindSystem.MarkDrawnWithWind(member.Renderer);
                                    models[k] = member.Model;
                                    if (headLightmapped) lmSts[k] = member.Renderer.lightmapScaleOffset;
                                    totalTris += member.Triangles;
                                    totalVerts += member.Vertices;
                                }
                                EmitRendererListInstancedBatch(in item, item.Material, matHandle, GfxStream.TaggedPasses,
                                    models.AsSpan(0, batchLen),
                                    headLightmapped ? lmSts.AsSpan(0, batchLen) : ReadOnlySpan<Vector4>.Empty,
                                    ReadOnlySpan<Vector4>.Empty,
                                    totalTris, totalVerts, lightmaps: lightmaps, probes: probes, proxyVolumes: proxyVolumes,
                                    checkReflectionProbes: pinProbes, checkWindTrees: checkWindTrees,
                                    passes: drawnPasses, profileDraw: true, srpBatcherSetPass: srpBatcherSetPass, srpPassIndex: srpPassIndex, ref keywords);
                                si += batchLen - 1;
                                continue;
                            }
                        }
                        // Coalesce consecutive compatible fallback 2D SpriteRenderer / TilemapRenderer draws in native Rust.
                        if (drawnPasses == 1 && si + 1 < segCount
                            && TryEmitMixedSpriteBatch(emitItems, mixRes.SegmentsPtr, scratch.MaterialHandles, si, segCount,
                                lightmaps, probes, proxyVolumes, pinProbes, checkWindTrees, measureDotsCrossFade,
                                drawnPasses, srpBatcherSetPass, srpPassIndex, ref keywords, mixedDispatch, out int mixedSpriteConsumed))
                        {
                            si += mixedSpriteConsumed - 1;
                            continue;
                        }
                        EmitRendererListDraw(in item, item.Material, matHandle, GfxStream.TaggedPasses, lightmaps: lightmaps, probes: probes, proxyVolumes: proxyVolumes,
                            checkReflectionProbes: pinProbes, checkWindTrees: checkWindTrees, measureDotsCrossFade: measureDotsCrossFade,
                            passes: drawnPasses, profileDraw: true, srpBatcherSetPass: srpBatcherSetPass, srpPassIndex: srpPassIndex, ref keywords, mixedDispatch);
                    }
                }
                int usedSlots = (int)mixRes.UsedMatSlotsCount;
                for (int u = 0; u < usedSlots; u++)
                {
                    ref readonly var cm = ref table.Materials[mixRes.UsedMatSlotsPtr[u]];
                    if (cm.Material != null && cm.Material.m_Handle == cm.Handle)
                        cm.Material.MarkProfilerDrawEmitted();
                }
            }
            finally
            {
                if (anyFallback) keywords.RestoreGlobals();
                if (anyFallback && pinProbes) probeSnapshot.Dispose();
            }
        }

        static unsafe bool TryDrawVisibleListNative(CullingData data, in DrawingSettings drawing, in FilteringSettings filtering,
            List<string> passTags, CameraContext context, CameraContext.RendererListScratch scratch)
        {
            if ((ComputeSrpDispatchContext(isShadows: false, isMotion: false, passTags, filtering.renderQueueRange) != RenderDispatchContext.NoSpriteMasking
                    && SpriteMasking.HasActiveMasks)
                || !RenderRegistry.Renderers.EnsureNativeSynced()) return false;
            int layerMask = filtering.layerMask;
            uint renderingLayerMask = filtering.renderingLayerMask;
            if ((data.Parameters.cullingMask & (uint)layerMask) == 0 || renderingLayerMask == 0) return true;

            var listItems = scratch.Items;
            var range = filtering.renderQueueRange;
            var layers = filtering.sortingLayerRange;
            bool allLayers = layers == SortingLayerRange.all;
            int rangeLow = range.lowerBound;
            int rangeHigh = range.upperBound;
            var sorting = drawing.sortingSettings;
            var criteria = sorting.criteria;
            bool useSortLayer = (criteria & SortingCriteria.SortingLayer) != 0;
            bool useQueue = (criteria & SortingCriteria.RenderQueue) != 0;
            bool backToFront = (criteria & SortingCriteria.BackToFront) != 0;
            bool useFrontToBack = !backToFront && (criteria & SortingCriteria.QuantizedFrontToBack) != 0;
            bool optimizeState = !backToFront && (criteria & SortingCriteria.OptimizeStateChanges) != 0;
            bool anyTextMesh = TextMesh.HasAnyLive;
            bool srpBatcherSetPass = GraphicsSettings.useScriptableRenderPipelineBatching
                && GraphicsSettings.currentRenderPipeline != null;
            bool allowAutoInstancing = drawing.enableInstancing;
            bool excludeMotionUnmeasured = !Compat.RenderingMeasured && filtering.excludeMotionVectorObjects;

            var perObj = drawing.perObjectData;
            bool lightmaps = (perObj & PerObjectData.Lightmaps) != 0;
            bool probes = (perObj & (PerObjectData.LightProbe | PerObjectData.OcclusionProbe)) != 0;
            bool proxyVolumes = (perObj & PerObjectData.LightProbeProxyVolume) != 0;
            bool reflections = (perObj & (PerObjectData.ReflectionProbes | PerObjectData.ReflectionProbeData)) != 0 && ReflectionProbe.HasEnabledProbes;
            bool needPerObjLights = (perObj & (PerObjectData.LightData | PerObjectData.LightIndices)) != 0;
            uint lightingProfileMask = (lightmaps ? 1u : 0u) | (probes ? 2u : 0u) | (proxyVolumes ? 4u : 0u) | (reflections ? 8u : 0u);

            bool hasActiveSources = false;
            for (int si = 0; si < Sources.Count; si++)
            {
                if (Sources[si] is CanvasSystem cs)
                {
                    if (cs.HasActiveCameraDraws(context)) { hasActiveSources = true; break; }
                }
                else
                {
                    hasActiveSources = true;
                    break;
                }
            }
            bool canDirectEmit = data.QueuedVisible.Count == 0 && !BatchCulling.HasOutputsFor(data, false, -1) && !hasActiveSources;
            var table = AcquireNativeDrawTable(isShadows: false, RenderWorldNative.PassModeSrpTagged, useSortLayer, lightingProfileMask, passTags);

            var prevCollecting = s_CollectingList;
            var prevShadows = s_CollectingShadows;
            s_CollectingList = range;
            s_CollectingShadows = false;
            s_ShadowSlotCacheDepth++;
            var probeSnapshot = reflections ? ReflectionProbe.PinSnapshot() : default;
            uint globalKwBits = (lightmaps || probes) ? DrawKeywordTracker.Capture().GlobalBits : 0u;
            try
            {
                Unbound.Runtime.Jobs.JobSystem.SyncTransformJobs();
                EnsureNativeSortingGroupsSynced();
                SyncNativeDrawStringIds(perObj, isBuiltinForward: false);
                if (needPerObjLights)
                    SyncNativePerObjectLights(data, drawing.mainLightIndex, lightmaps);

                uint stamp = BeginNativeDrawTablePass(table, isShadows: false, RenderWorldNative.PassModeSrpTagged, useSortLayer, lightingProfileMask, anyTextMesh, passTags);
                int frameCount = Time.frameCount;
                uint rlmStrId = GfxStream.TryGetInternedPropertyId(s_RenderingLayerId);
                byte axisMode = context.Metric == DistanceMetric.Perspective ? (byte)0 : (byte)1;
                Vector3 camAxis = context.Metric == DistanceMetric.CustomAxis ? context.Axis : context.Forward;
                bool inlineDirectSubmit = canDirectEmit && GfxStream.CanDirectSubmitNative
                    && GfxStream.HasSamePassTags(passTags) && !GfxStream.Pending;
                var vp = new NativeVisibleEmitParams
                {
                    SequenceStart = s_Sequence,
                    Stamp = stamp,
                    LayerMask = (uint)layerMask,
                    RenderingLayerMask = renderingLayerMask,
                    RangeLow = rangeLow,
                    RangeHigh = rangeHigh,
                    SortingCriteria = (uint)criteria,
                    PerObjectData = (uint)perObj,
                    GlobalKeywordBits = globalKwBits,
                    DefaultRenderingLayerMask = DefaultRenderingLayerMask,
                    RenderingLayerStrId = rlmStrId,
                    CamPos = context.Position,
                    CamAxis = camAxis,
                    SortingLayerMin = layers.lowerBound,
                    SortingLayerMax = layers.upperBound,
                    AllSortingLayers = allLayers ? (byte)1 : (byte)0,
                    ExcludeMotionObject = excludeMotionUnmeasured ? (byte)1 : (byte)0,
                    UseQueue = useQueue ? (byte)1 : (byte)0,
                    UseFrontToBack = useFrontToBack ? (byte)1 : (byte)0,
                    OptimizeState = optimizeState ? (byte)1 : (byte)0,
                    AllowAutoInstancing = allowAutoInstancing ? (byte)1 : (byte)0,
                    SrpBatcherSetPass = srpBatcherSetPass ? (byte)1 : (byte)0,
                    CanDirectEmit = canDirectEmit ? (byte)1 : (byte)0,
                    AxisMode = axisMode,
                    TransformMeasured = Compat.TransformLocalPoseMatrixMeasured ? (byte)1 : (byte)0,
                    BoundsMeasured = Compat.BoundsTransformMeasured ? (byte)1 : (byte)0,
                    PassMode = RenderWorldNative.PassModeSrpTagged,
                    DirectSubmit = inlineDirectSubmit ? (byte)1 : (byte)0,
                    StripSlotBits = 0,
                };

                long seqBase = s_Sequence;
                const long SlotSeqStride = 1L << 16;
                RenderWorldNative.DrawTableCollectAndEmitVisible(table.TableId, data.VisibleSlots, data.VisibleSlotCount, in vp, out var res);
                s_Sequence = res.NextSequence;

                if (res.EmittedDirect != 0)
                {
                    EmitNativeDirectResult(table, passTags, in res);
                    return true;
                }

                if (res.NeedsRlmStringId != 0)
                {
                    GfxStream.PassTags(PassTagArrayFor(passTags));
                    var retryEp = new NativeShadowEmitParams
                    {
                        SequenceStart = s_Sequence,
                        Stamp = stamp,
                        RangeLow = rangeLow,
                        RangeHigh = rangeHigh,
                        SortingCriteria = (uint)criteria,
                        PerObjectData = (uint)perObj,
                        GlobalKeywordBits = globalKwBits,
                        DefaultRenderingLayerMask = DefaultRenderingLayerMask,
                        RenderingLayerStrId = GfxStream.InternPropertyIdForNative(s_RenderingLayerId),
                        UseQueue = useQueue ? (byte)1 : (byte)0,
                        OptimizeState = optimizeState ? (byte)1 : (byte)0,
                        AllowAutoInstancing = allowAutoInstancing ? (byte)1 : (byte)0,
                        SrpBatcherSetPass = srpBatcherSetPass ? (byte)1 : (byte)0,
                        CanDirectEmit = 1,
                        PassMode = RenderWorldNative.PassModeSrpTagged,
                        DirectSubmit = 0,
                        AllSortingLayers = allLayers ? (byte)1 : (byte)0,
                        SortingLayerMin = layers.lowerBound,
                        SortingLayerMax = layers.upperBound,
                        IsShadows = 0,
                    };
                    RenderWorldNative.DrawTableSortAndEmitMixed(table.TableId, in retryEp, ReadOnlySpan<NativeSortKey>.Empty, out res);
                    EmitNativeDirectResult(table, passTags, in res);
                    return true;
                }

                if (res.VisCount == 0 && canDirectEmit)
                    return true;

                int uncachedCount = (int)res.UncachedCount;
                int fallbackCount = (int)res.FallbackCount;
                if (uncachedCount > s_UncachedSlotsScratch.Length)
                    s_UncachedSlotsScratch = new uint[Math.Max(uncachedCount, s_UncachedSlotsScratch.Length * 2)];
                if (fallbackCount > s_FallbackSlotsScratch.Length)
                    s_FallbackSlotsScratch = new uint[Math.Max(fallbackCount, s_FallbackSlotsScratch.Length * 2)];
                if (uncachedCount > 0)
                {
                    fixed (uint* dst = s_UncachedSlotsScratch)
                        Buffer.MemoryCopy(res.UncachedPtr, dst, (long)uncachedCount * sizeof(uint), (long)uncachedCount * sizeof(uint));
                }
                if (fallbackCount > 0)
                {
                    fixed (uint* dst = s_FallbackSlotsScratch)
                        Buffer.MemoryCopy(res.FallbackPtr, dst, (long)fallbackCount * sizeof(uint), (long)fallbackCount * sizeof(uint));
                }

                bool hasWindTrees = SpeedTreeWindSystem.HasWindTrees;
                int visScan = 0;
                for (int i = 0; i < uncachedCount; i++)
                {
                    uint rawSlot = s_UncachedSlotsScratch[i];
                    while (visScan < data.VisibleSlotCount && data.VisibleSlots[visScan] != rawSlot) visScan++;
                    if (visScan < data.VisibleSlotCount) s_Sequence = seqBase + (long)visScan * SlotSeqStride;
                    int slot = (int)rawSlot;
                    var r = RenderRegistry.Renderers.SlotAt(slot);
                    if (r is null || r.m_Destroyed)
                    {
                        RenderWorldNative.DrawTableSetSlot(table.TableId, (uint)slot, stamp, RenderWorldNative.DrawSlotSkip, null, 0, 0,
                            ReadOnlySpan<NativeDrawEntry>.Empty, false, rangeLow, rangeHigh, useQueue, ZeroDistKey, ref s_Sequence);
                        continue;
                    }
                    PopulateNativeDrawTableSlot(table, slot, r, stamp, frameCount, isShadows: false, RenderWorldNative.PassModeSrpTagged,
                        passTags, rangeLow, rangeHigh, useSortLayer, useQueue, useFrontToBack, backToFront, lightmaps, probes, proxyVolumes, reflections,
                        anyTextMesh, hasWindTrees, context, listItems);
                }

                visScan = 0;
                for (int i = 0; i < fallbackCount; i++)
                {
                    uint rawSlot = s_FallbackSlotsScratch[i];
                    while (visScan < data.VisibleSlotCount && data.VisibleSlots[visScan] != rawSlot) visScan++;
                    if (visScan < data.VisibleSlotCount) s_Sequence = seqBase + (long)visScan * SlotSeqStride;
                    var fb = RenderRegistry.Renderers.SlotAt((int)rawSlot);
                    if (fb is null || fb.m_Destroyed) continue;
                    try { fb.CollectDraws(context, listItems); }
                    catch (Exception e) { Debug.LogException(e, fb); }
                }
                s_Sequence = Math.Max(s_Sequence, res.NextSequence);
            }
            finally
            {
                if (reflections) probeSnapshot.Dispose();
                s_CollectingList = prevCollecting;
                s_CollectingShadows = prevShadows;
                s_ShadowSlotCacheDepth--;
            }

            bool defaultSortingLayer = allLayers || (layers.lowerBound <= 0 && layers.upperBound >= 0);
            if (defaultSortingLayer)
            {
                var queuedList = data.QueuedVisible;
                for (int qIdx = 0; qIdx < queuedList.Count; qIdx++)
                {
                    var q = queuedList[qIdx];
                    if (q.Lighting.Cast == ShadowCastingMode.ShadowsOnly) continue;
                    if ((layerMask & (1 << q.Layer)) == 0) continue;
                    if ((renderingLayerMask & q.RenderingLayerMask) == 0) continue;
                    if (ProceduralMeshes.IsIndirectQuads(q))
                    {
                        if (q.Material != null && !OutsideList(q.Material, q.Material.QueueForDraw(), range, passTags)) ProceduralMeshes.RefusesIndirect(MeshTopology.Quads);
                        continue;
                    }
                    var queuedItem = QueuedItem(context, q);
                    queuedItem.QueuedVisibleSlot = qIdx + 1;
                    listItems.Add(queuedItem);
                }
                BatchCulling.Collect(context, data, filtering, drawing.mainLightIndex, passTags, listItems, ref s_Sequence);
            }
            for (int sIdx = 0; sIdx < Sources.Count; sIdx++)
            {
                try { Sources[sIdx].CollectCameraDraws(context, listItems); }
                catch (Exception e) { Debug.LogException(e); }
            }

            ReplayNativeMixedList(table, data, in drawing, range, passTags, listItems, scratch,
                isShadows: false, criteria, useSortLayer, useQueue, useFrontToBack, optimizeState, allowAutoInstancing, srpBatcherSetPass,
                perObj, globalKwBits);
            return true;
        }

        static unsafe bool TryDrawShadowListNative(CullingData data, in DrawingSettings drawing, in FilteringSettings filtering,
            in ShadowCasterCulling.SplitCullContext splitCull, List<string> passTags, ShadowObjectsFilter shadowFilter,
            int shadowLight, int shadowSplit, CameraContext context, CameraContext.RendererListScratch scratch)
        {
            uint combinedMask = data.Parameters.cullingMask & (uint)filtering.layerMask;
            uint renderingLayerMask = filtering.renderingLayerMask;
            if (combinedMask == 0 || renderingLayerMask == 0) return true;

            var listItems = scratch.Items;
            var range = filtering.renderQueueRange;
            var layers = filtering.sortingLayerRange;
            bool allLayers = layers == SortingLayerRange.all;
            int rangeLow = range.lowerBound;
            int rangeHigh = range.upperBound;
            var sorting = drawing.sortingSettings;
            var criteria = sorting.criteria;
            bool useSortLayer = (criteria & SortingCriteria.SortingLayer) != 0;
            bool useQueue = (criteria & SortingCriteria.RenderQueue) != 0;
            bool backToFront = (criteria & SortingCriteria.BackToFront) != 0;
            bool optimizeState = !backToFront && (criteria & SortingCriteria.OptimizeStateChanges) != 0;
            bool anyTextMesh = TextMesh.HasAnyLive;
            bool srpBatcherSetPass = GraphicsSettings.useScriptableRenderPipelineBatching
                && GraphicsSettings.currentRenderPipeline != null;
            bool allowAutoInstancing = drawing.enableInstancing;

            bool hasNonCanvasSources = false;
            for (int si = 0; si < Sources.Count; si++)
            {
                if (Sources[si] is not CanvasSystem) { hasNonCanvasSources = true; break; }
            }
            bool canDirectEmit = data.Queued.Count == 0 && !BatchCulling.HasOutputsFor(data, true, shadowLight) && !hasNonCanvasSources;
            var table = AcquireNativeDrawTable(isShadows: true, RenderWorldNative.PassModeSrpTagged, useSortLayer, 0u, passTags);

            var prevCollecting = s_CollectingList;
            var prevShadows = s_CollectingShadows;
            s_CollectingList = range;
            s_CollectingShadows = true;
            s_ShadowSlotCacheDepth++;
            try
            {
                Unbound.Runtime.Jobs.JobSystem.SyncTransformJobs();
                EnsureNativeSortingGroupsSynced();
                SyncNativeDrawStringIds(PerObjectData.None, isBuiltinForward: false);
                RenderWorldNative.SyncDynamicRenderers(combinedMask, useCullingBounds: true, prepare: true);
                uint stamp = BeginNativeDrawTablePass(table, isShadows: true, RenderWorldNative.PassModeSrpTagged, useSortLayer, 0u, anyTextMesh, passTags);
                int frameCount = Time.frameCount;
                bool excludeMotionUnmeasured = !Compat.RenderingMeasured && filtering.excludeMotionVectorObjects;
                var np = new NativeShadowSplitCullParams
                {
                    CameraCullingMask = data.Parameters.cullingMask,
                    FilterLayerMask = (uint)filtering.layerMask,
                    FilterRenderingLayerMask = renderingLayerMask,
                    SortingLayerMin = layers.lowerBound,
                    SortingLayerMax = layers.upperBound,
                    AllSortingLayers = 1,
                    ExcludeMotionObject = excludeMotionUnmeasured ? 1 : 0,
                    Lod = NativeLodParams.From(data.HasCamera, in data.LodParams),
                    FrameCount = frameCount,
                    MarkVisible = allLayers ? 1 : 0,
                    TransformMeasured = Compat.TransformLocalPoseMatrixMeasured ? 1 : 0,
                    BoundsMeasured = Compat.BoundsTransformMeasured ? 1 : 0,
                    ForceBruteForce = 0,
                    SceneCullingMask = data.Camera != null ? data.Camera.EffectiveSceneCullingMask : SceneConstants.GameViewObjects,
                };
                splitCull.FillNativeParams(ref np);

                uint rlmStrId = GfxStream.TryGetInternedPropertyId(s_RenderingLayerId);
                bool inlineDirectSubmit = canDirectEmit && GfxStream.CanDirectSubmitNative
                    && GfxStream.HasSamePassTags(passTags) && !GfxStream.Pending;
                var ep = new NativeShadowEmitParams
                {
                    SequenceStart = s_Sequence,
                    Stamp = stamp,
                    RangeLow = rangeLow,
                    RangeHigh = rangeHigh,
                    SortingCriteria = (uint)criteria,
                    PerObjectData = 0u,
                    GlobalKeywordBits = 0u,
                    DefaultRenderingLayerMask = DefaultRenderingLayerMask,
                    RenderingLayerStrId = rlmStrId,
                    UseQueue = useQueue ? (byte)1 : (byte)0,
                    OptimizeState = optimizeState ? (byte)1 : (byte)0,
                    AllowAutoInstancing = allowAutoInstancing ? (byte)1 : (byte)0,
                    SrpBatcherSetPass = srpBatcherSetPass ? (byte)1 : (byte)0,
                    CanDirectEmit = canDirectEmit ? (byte)1 : (byte)0,
                    PassMode = RenderWorldNative.PassModeSrpTagged,
                    DirectSubmit = inlineDirectSubmit ? (byte)1 : (byte)0,
                    AllSortingLayers = allLayers ? (byte)1 : (byte)0,
                    SortingLayerMin = layers.lowerBound,
                    SortingLayerMax = layers.upperBound,
                    IsShadows = 1,
                };

                long seqBase = s_Sequence;
                const long SlotSeqStride = 1L << 16;
                RenderWorldNative.DrawTableCullAndEmitShadowSplit(table.TableId, in np, in ep, out var res);
                s_Sequence = res.NextSequence;

                if (res.NewlyVisibleCount == 0 && res.VisCount > 0)
                {
                    int visCountForStamp = (int)res.VisCount;
                    for (int i = 0; i < visCountForStamp; i++)
                    {
                        var r = RenderRegistry.Renderers.SlotAt((int)res.VisPtr[i]);
                        if (r != null) r.m_RenderedFrame = frameCount;
                    }
                }

                if (res.EmittedDirect != 0)
                {
                    EmitNativeDirectResult(table, passTags, in res);
                    return true;
                }

                if (res.NeedsRlmStringId != 0)
                {
                    GfxStream.PassTags(PassTagArrayFor(passTags));
                    ep.RenderingLayerStrId = GfxStream.InternPropertyIdForNative(s_RenderingLayerId);
                    ep.SequenceStart = s_Sequence;
                    ep.DirectSubmit = 0;
                    RenderWorldNative.DrawTableSortAndEmitMixed(table.TableId, in ep, ReadOnlySpan<NativeSortKey>.Empty, out res);
                    EmitNativeDirectResult(table, passTags, in res);
                    return true;
                }

                if (res.VisCount == 0 && canDirectEmit)
                    return true;

                if (res.NewlyVisibleCount > 0)
                {
                    int visCount = (int)res.VisCount;
                    int newCount = (int)res.NewlyVisibleCount;
                    var snapVis = RenderWorldNative.RentRendererList();
                    var snapNew = RenderWorldNative.RentRendererList();
                    try
                    {
                        for (int i = 0; i < visCount; i++)
                        {
                            var r = RenderRegistry.Renderers.SlotAt((int)res.VisPtr[i]);
                            if (r) snapVis.Add(r);
                        }
                        for (int i = 0; i < newCount; i++)
                        {
                            var r = RenderRegistry.Renderers.SlotAt((int)res.NewlyVisiblePtr[i]);
                            if (r) snapNew.Add(r);
                        }
                        using (SuspendListFilter())
                        {
                            RenderWorldNative.InvalidateDynamicSync();
                            for (int i = 0; i < snapNew.Count; i++)
                            {
                                var r = snapNew[i];
                                if (r) r.DeliverVisibleFromNative(frameCount);
                            }
                        }
                        Unbound.Runtime.Jobs.JobSystem.SyncTransformJobs();
                        for (int i = 0; i < snapVis.Count; i++)
                        {
                            var r = snapVis[i];
                            if (r is null || r.m_Destroyed) continue;
                            r.m_RenderedFrame = frameCount;
                            try { r.CollectDraws(context, listItems); }
                            catch (Exception e) { Debug.LogException(e, r); }
                        }
                    }
                    finally
                    {
                        RenderWorldNative.ReturnRendererList(snapNew);
                        RenderWorldNative.ReturnRendererList(snapVis);
                    }
                }
                else
                {
                    int uncachedCount = (int)res.UncachedCount;
                    int fallbackCount = (int)res.FallbackCount;
                    if (uncachedCount > s_UncachedSlotsScratch.Length)
                        s_UncachedSlotsScratch = new uint[Math.Max(uncachedCount, s_UncachedSlotsScratch.Length * 2)];
                    if (fallbackCount > s_FallbackSlotsScratch.Length)
                        s_FallbackSlotsScratch = new uint[Math.Max(fallbackCount, s_FallbackSlotsScratch.Length * 2)];
                    if (uncachedCount > 0)
                    {
                        fixed (uint* dst = s_UncachedSlotsScratch)
                            Buffer.MemoryCopy(res.UncachedPtr, dst, (long)uncachedCount * sizeof(uint), (long)uncachedCount * sizeof(uint));
                    }
                    if (fallbackCount > 0)
                    {
                        fixed (uint* dst = s_FallbackSlotsScratch)
                            Buffer.MemoryCopy(res.FallbackPtr, dst, (long)fallbackCount * sizeof(uint), (long)fallbackCount * sizeof(uint));
                    }

                    var skinBatch = scratch.PendingShadowSkinBatch;
                    bool canSkinBatch = SkinningNative.HasBatch;
                    bool hasWindTrees = SpeedTreeWindSystem.HasWindTrees;
                    int visCountShadow = (int)res.VisCount;
                    int visScan = 0;
                    for (int i = 0; i < uncachedCount; i++)
                    {
                        uint rawSlot = s_UncachedSlotsScratch[i];
                        while (visScan < visCountShadow && res.VisPtr[visScan] != rawSlot) visScan++;
                        if (visScan < visCountShadow) s_Sequence = seqBase + (long)visScan * SlotSeqStride;
                        int slot = (int)rawSlot;
                        var r = RenderRegistry.Renderers.SlotAt(slot);
                        if (r is null || r.m_Destroyed)
                        {
                            RenderWorldNative.DrawTableSetSlot(table.TableId, (uint)slot, stamp, RenderWorldNative.DrawSlotSkip, null, 0, 0,
                                ReadOnlySpan<NativeDrawEntry>.Empty, false, rangeLow, rangeHigh, useQueue, ZeroDistKey, ref s_Sequence);
                            continue;
                        }
                        if (canSkinBatch && r is SkinnedMeshRenderer smr && smr.NeedsSkinForCurrentPass)
                        {
                            r.m_RenderedFrame = frameCount;
                            skinBatch.Add(smr);
                            continue;
                        }
                        PopulateNativeDrawTableSlot(table, slot, r, stamp, frameCount, isShadows: true, RenderWorldNative.PassModeSrpTagged,
                            passTags, rangeLow, rangeHigh, useSortLayer, useQueue, useFrontToBack: false, backToFront: false,
                            lightmaps: false, probes: false, proxyVolumes: false, reflections: false,
                            anyTextMesh, hasWindTrees, context, listItems);
                    }

                    visScan = 0;
                    for (int i = 0; i < fallbackCount; i++)
                    {
                        uint rawSlot = s_FallbackSlotsScratch[i];
                        while (visScan < visCountShadow && res.VisPtr[visScan] != rawSlot) visScan++;
                        if (visScan < visCountShadow) s_Sequence = seqBase + (long)visScan * SlotSeqStride;
                        var fb = RenderRegistry.Renderers.SlotAt((int)rawSlot);
                        if (fb is null || fb.m_Destroyed) continue;
                        fb.m_RenderedFrame = frameCount;
                        if (canSkinBatch && fb is SkinnedMeshRenderer fbSmr && fbSmr.NeedsSkinForCurrentPass)
                        {
                            skinBatch.Add(fbSmr);
                            continue;
                        }
                        try { fb.CollectDraws(context, listItems); }
                        catch (Exception e) { Debug.LogException(e, fb); }
                    }
                    s_Sequence = Math.Max(s_Sequence, res.NextSequence);

                    if (skinBatch.Count > 0)
                    {
                        try
                        {
                            if (skinBatch.Count >= 2)
                                SkinnedMeshRenderer.SkinBatch(CollectionsMarshal.AsSpan(skinBatch));
                            else
                                skinBatch[0].DrawGeometry(out _);
                            for (int i = 0; i < skinBatch.Count; i++)
                            {
                                var smr = skinBatch[i];
                                int smrSlot = smr.m_NativeRenderSlot;
                                if (smrSlot >= 0)
                                {
                                    // Preserve original visible-slot Sequence order for batched skins.
                                    for (int vk = 0; vk < visCountShadow; vk++)
                                    {
                                        if (res.VisPtr[vk] == (uint)smrSlot)
                                        {
                                            s_Sequence = seqBase + (long)vk * SlotSeqStride;
                                            break;
                                        }
                                    }
                                }
                                if (smrSlot >= 0 && TryPopulateSkinnedNativeDrawTableSlot(table, smrSlot, smr, stamp,
                                    isShadows: true, RenderWorldNative.PassModeSrpTagged, passTags, rangeLow, rangeHigh,
                                    useSortLayer, useQueue, useFrontToBack: false, backToFront: false,
                                    lightmaps: false, probes: false, proxyVolumes: false, reflections: false, context))
                                    continue;
                                if (smrSlot >= 0)
                                {
                                    RenderWorldNative.DrawTableSetSlot(table.TableId, (uint)smrSlot, stamp, RenderWorldNative.DrawSlotFallback, null, 0, 0,
                                        ReadOnlySpan<NativeDrawEntry>.Empty, false, rangeLow, rangeHigh, useQueue, ZeroDistKey, ref s_Sequence);
                                    table.Populated = true;
                                }
                                try { smr.CollectDraws(context, listItems); }
                                catch (Exception e) { Debug.LogException(e, smr); }
                            }
                            s_Sequence = Math.Max(s_Sequence, res.NextSequence);
                        }
                        finally
                        {
                            skinBatch.Clear();
                        }
                    }
                }
            }
            finally
            {
                s_CollectingList = prevCollecting;
                s_CollectingShadows = prevShadows;
                s_ShadowSlotCacheDepth--;
            }

            bool defaultSortingLayer = allLayers || (layers.lowerBound <= 0 && layers.upperBound >= 0);
            if (defaultSortingLayer)
            {
                var queuedList = data.Queued;
                for (int qIdx = 0; qIdx < queuedList.Count; qIdx++)
                {
                    var q = queuedList[qIdx];
                    if (q.Lighting.Cast == ShadowCastingMode.Off) continue;
                    if ((filtering.layerMask & (1 << q.Layer)) == 0) continue;
                    var qBounds = q.WorldBounds ?? WorldBounds(q.Mesh.bounds, q.Matrix);
                    if (!splitCull.Sees(in qBounds, q.Layer, true)) continue;
                    if ((filtering.renderingLayerMask & q.RenderingLayerMask) == 0) continue;
                    if (ProceduralMeshes.IsIndirectQuads(q))
                    {
                        if (q.Material != null && !OutsideList(q.Material, q.Material.QueueForDraw(), range, passTags)) ProceduralMeshes.RefusesIndirect(MeshTopology.Quads);
                        continue;
                    }
                    listItems.Add(QueuedItem(context, q));
                }
            }
            BatchCulling.CollectShadows(data, filtering, shadowLight, shadowSplit, passTags, listItems, ref s_Sequence, shadowFilter);
            for (int sIdx = 0; sIdx < Sources.Count; sIdx++)
            {
                var source = Sources[sIdx];
                if (source is CanvasSystem) continue;
                try { source.CollectCameraDraws(context, listItems); }
                catch (Exception e) { Debug.LogException(e); }
            }

            ReplayNativeMixedList(table, data, in drawing, range, passTags, listItems, scratch,
                isShadows: true, criteria, useSortLayer, useQueue, useFrontToBack: false, optimizeState, allowAutoInstancing, srpBatcherSetPass,
                PerObjectData.None, 0u);
            return true;
        }

        static NativeBuiltinLight[] s_NativeBuiltinLightsScratch = new NativeBuiltinLight[16];
        static readonly Vector4[] s_AmbientShScratch = new Vector4[7];

        /// <summary>Attempts to emit a Built-in RP forward range (opaque `0..2500` or transparent
        /// `2501..5000`) directly through `unbound-world::draw_table` (ForwardBase + ForwardAdd +
        /// lightmaps/probes/reflections + direct Rust-to-Rust submission). Returns false if any
        /// unsupported Built-in feature (cookies with shadows, shadowmask mixing, vertex-lit
        /// shaders, projectors, replacement shader, or mixed C# sources/queued draws) requires the
        /// item-by-item path.</summary>
        static unsafe bool TryDrawBuiltinForwardRangeNative(
            Camera camera,
            CameraContext context,
            uint[] visibleSlots,
            int visibleCount,
            int rangeLow,
            int rangeHigh,
            bool screenShadows)
        {
            if (s_Queued.Count > 0 || Immediate.Queued.Count > 0 || Projector.s_Enabled.Count > 0) return false;
            if (visibleCount <= 0 || visibleSlots == null) return s_Items.Count == 0;
            if (!RenderWorldNative.HasDrawTable || s_ShadowSlotCacheDepth != 0 || GfxStream.HasActiveScissorOrPendingDrawState)
                return false;
            if (context.BuiltinVisibleLayoutEpoch != RenderRegistry.Renderers.SlotLayoutEpoch
                || !RenderRegistry.Renderers.EnsureNativeSynced())
                return false;
            if (camera.m_ReplacementShader != null || Trace.RenderDetailOn || s_ShadowmaskLight != null || SpriteMasking.HasActiveMasks)
                return false;
            for (int si = 0; si < Sources.Count; si++)
            {
                if (Sources[si] is CanvasSystem cs)
                {
                    if (cs.HasActiveCameraDraws(context)) return false;
                }
                else
                {
                    return false;
                }
            }

            // Check Built-in ForwardLights eligibility (non-shadowed additional lights, no shadowmask/subtractive mixing).
            var main = ForwardLights.Main;
            if (BakedLighting.MixesShadowmask(main) || BakedLighting.MixesSubtractive(main)) return false;
            bool synthHeadlight = LightingGlobals.UseSceneHeadlight;
            bool synthStudioMain = !synthHeadlight && main == null && LightingGlobals.UsePrefabIsolationEnvironment;
            var extraLights = ForwardLights.Lights;
            int totalLights = ((main != null || synthHeadlight || synthStudioMain) ? 1 : 0) + extraLights.Count;
            if (s_NativeBuiltinLightsScratch.Length < totalLights)
                s_NativeBuiltinLightsScratch = new NativeBuiltinLight[Math.Max(totalLights, s_NativeBuiltinLightsScratch.Length * 2)];
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            int builtCount = 0;
            if (synthHeadlight)
            {
                s_NativeBuiltinLightsScratch[builtCount++] = BuildSyntheticDirectionalLight(
                    LightingGlobals.SceneHeadlightLightPos,
                    LightingGlobals.SceneHeadlightColor(linear));
            }
            else if (main != null)
            {
                // If main light has a restricted culling mask or probe occlusion channel, fallback handles per-layer/per-object scaling.
                if (main.cullingMask != -1 || main.bakingOutput.occlusionMaskChannel >= 0) return false;
                s_NativeBuiltinLightsScratch[builtCount++] = BuildNativeBuiltinLight(main, isMain: true, linear);
            }
            else if (synthStudioMain)
            {
                s_NativeBuiltinLightsScratch[builtCount++] = BuildSyntheticDirectionalLight(
                    LightingGlobals.PrefabIsolationStudioLightPos,
                    LightingGlobals.PrefabIsolationStudioLightColor(linear));
            }
            for (int i = 0; i < extraLights.Count; i++)
            {
                var l = extraLights[i];
                if (l == null) continue;
                if (l.shadows != LightShadows.None || BakedLighting.MixesShadowmask(l) || BakedLighting.MixesSubtractive(l) || l.bakingOutput.occlusionMaskChannel >= 0) return false;
                s_NativeBuiltinLightsScratch[builtCount++] = BuildNativeBuiltinLight(l, isMain: false, linear);
            }
            if (s_GammaImgui) GammaImgui(false);

            bool reflections = ReflectionProbe.HasEnabledProbes;
            uint lightingProfileMask = 1u | 2u | 4u | (reflections ? 8u : 0u);
            var table = AcquireNativeDrawTable(isShadows: false, RenderWorldNative.PassModeBuiltinForward, useSortLayer: true, lightingProfileMask, null);

            s_ShadowSlotCacheDepth++;
            var probeSnapshot = reflections ? ReflectionProbe.PinSnapshot() : default;
            uint globalKwBits = DrawKeywordTracker.Capture().GlobalBits;
            var globalKws = Shader.s_GlobalKeywords;
            if (globalKws.Count > 0)
            {
                if (globalKws.Contains("POINT")) globalKwBits |= 1u << 16;
                if (globalKws.Contains("SPOT")) globalKwBits |= 1u << 17;
                if (globalKws.Contains("DIRECTIONAL")) globalKwBits |= 1u << 18;
                if (globalKws.Contains("POINT_COOKIE")) globalKwBits |= 1u << 19;
                if (globalKws.Contains("DIRECTIONAL_COOKIE")) globalKwBits |= 1u << 20;
            }
            try
            {
                Unbound.Runtime.Jobs.JobSystem.SyncTransformJobs();
                EnsureNativeSortingGroupsSynced();
                SyncNativeDrawStringIds(PerObjectData.Lightmaps | PerObjectData.LightProbe | PerObjectData.OcclusionProbe | PerObjectData.ReflectionProbes, isBuiltinForward: true);

                var ambientProbe = synthHeadlight
                    ? LightingGlobals.SceneHeadlightAmbientProbe
                    : LightingGlobals.UsePrefabIsolationEnvironment
                        ? LightingGlobals.PrefabIsolationAmbientProbe
                        : RenderSettings.ambientProbe;
                ambientProbe.ShaderConstants(
                    out s_AmbientShScratch[0], out s_AmbientShScratch[1], out s_AmbientShScratch[2],
                    out s_AmbientShScratch[3], out s_AmbientShScratch[4], out s_AmbientShScratch[5],
                    out s_AmbientShScratch[6]);
                RenderWorldNative.DrawTableSetBuiltinLights(
                    QualitySettings.pixelLightCount,
                    screenShadows,
                    s_AmbientShScratch,
                    s_NativeBuiltinLightsScratch.AsSpan(0, builtCount));

                bool anyTextMesh = TextMesh.HasAnyLive;
                uint stamp = BeginNativeDrawTablePass(table, isShadows: false, RenderWorldNative.PassModeBuiltinForward,
                    useSortLayer: true, lightingProfileMask, anyTextMesh, null);
                byte axisMode = context.Metric == DistanceMetric.Perspective ? (byte)0 : (byte)1;
                Vector3 camAxis = context.Metric == DistanceMetric.CustomAxis ? context.Axis : context.Forward;
                bool inlineDirectSubmit = GfxStream.CanDirectSubmitNative && !GfxStream.Pending;

                uint builtinSortCriteria = BuiltinCameraSortCriteria(camera.opaqueSortMode);
                var vp = new NativeVisibleEmitParams
                {
                    SequenceStart = s_Sequence,
                    Stamp = stamp,
                    LayerMask = (uint)context.CullingMask,
                    RenderingLayerMask = uint.MaxValue,
                    RangeLow = rangeLow,
                    RangeHigh = rangeHigh,
                    SortingCriteria = builtinSortCriteria,
                    PerObjectData = (uint)(PerObjectData.Lightmaps | PerObjectData.LightProbe | PerObjectData.OcclusionProbe | PerObjectData.ReflectionProbes),
                    GlobalKeywordBits = globalKwBits,
                    DefaultRenderingLayerMask = 0u,
                    RenderingLayerStrId = 0u,
                    CamPos = context.Position,
                    CamAxis = camAxis,
                    SortingLayerMin = short.MinValue,
                    SortingLayerMax = short.MaxValue,
                    AllSortingLayers = 1,
                    ExcludeMotionObject = 0,
                    UseQueue = 1,
                    UseFrontToBack = 0,
                    OptimizeState = 0,
                    AllowAutoInstancing = 0,
                    SrpBatcherSetPass = 0,
                    CanDirectEmit = 1,
                    AxisMode = axisMode,
                    TransformMeasured = Compat.TransformLocalPoseMatrixMeasured ? (byte)1 : (byte)0,
                    BoundsMeasured = Compat.BoundsTransformMeasured ? (byte)1 : (byte)0,
                    PassMode = RenderWorldNative.PassModeBuiltinForward,
                    DirectSubmit = inlineDirectSubmit ? (byte)1 : (byte)0,
                    StripSlotBits = 1,
                };

                long seqBase = s_Sequence;
                const long SlotSeqStride = 1L << 16;
                RenderWorldNative.DrawTableCollectAndEmitVisible(table.TableId, visibleSlots, visibleCount, in vp, out var res);
                s_Sequence = res.NextSequence;
                if (res.EmittedDirect != 0)
                {
                    EmitNativeDirectResult(table, null, in res, setPassTags: false);
                    return true;
                }
                if (res.FallbackCount > 0) return false;

                int uncachedCount = (int)res.UncachedCount;
                if (uncachedCount == 0) return true;
                if (uncachedCount > s_UncachedSlotsScratch.Length)
                    s_UncachedSlotsScratch = new uint[Math.Max(uncachedCount, s_UncachedSlotsScratch.Length * 2)];
                fixed (uint* dst = s_UncachedSlotsScratch)
                    Buffer.MemoryCopy(res.UncachedPtr, dst, (long)uncachedCount * sizeof(uint), (long)uncachedCount * sizeof(uint));

                bool hasWindTrees = SpeedTreeWindSystem.HasWindTrees;
                int frameCount = Time.frameCount;
                int visScan = 0;
                for (int i = 0; i < uncachedCount; i++)
                {
                    uint rawSlot = s_UncachedSlotsScratch[i];
                    while (visScan < visibleCount && (visibleSlots[visScan] & RenderWorldNative.SlotMask) != rawSlot) visScan++;
                    if (visScan < visibleCount) s_Sequence = seqBase + (long)visScan * SlotSeqStride;
                    int slot = (int)rawSlot;
                    var r = RenderRegistry.Renderers.SlotAt(slot);
                    if (r is null || r.m_Destroyed)
                    {
                        RenderWorldNative.DrawTableSetSlot(table.TableId, (uint)slot, stamp, RenderWorldNative.DrawSlotSkip, null, 0, 0,
                            ReadOnlySpan<NativeDrawEntry>.Empty, false, rangeLow, rangeHigh, true, ZeroDistKey, ref s_Sequence);
                        continue;
                    }
                    if (!TryPopulateBuiltinNativeSlot(table, slot, r, stamp, rangeLow, rangeHigh, reflections, anyTextMesh, hasWindTrees, context))
                    {
                        RenderWorldNative.DrawTableSetSlot(table.TableId, (uint)slot, stamp, RenderWorldNative.DrawSlotFallback, null, 0, 0,
                            ReadOnlySpan<NativeDrawEntry>.Empty, false, rangeLow, rangeHigh, true, ZeroDistKey, ref s_Sequence);
                        table.Populated = true;
                        return false;
                    }
                }
                s_Sequence = Math.Max(s_Sequence, res.NextSequence);
                SyncNativeDrawStringIds(PerObjectData.Lightmaps | PerObjectData.LightProbe | PerObjectData.OcclusionProbe | PerObjectData.ReflectionProbes, isBuiltinForward: true);

                var ep = new NativeShadowEmitParams
                {
                    SequenceStart = s_Sequence,
                    Stamp = stamp,
                    RangeLow = rangeLow,
                    RangeHigh = rangeHigh,
                    SortingCriteria = builtinSortCriteria,
                    PerObjectData = vp.PerObjectData,
                    GlobalKeywordBits = globalKwBits,
                    UseQueue = 1,
                    CanDirectEmit = 1,
                    PassMode = RenderWorldNative.PassModeBuiltinForward,
                    DirectSubmit = (GfxStream.CanDirectSubmitNative && !GfxStream.Pending) ? (byte)1 : (byte)0,
                    AllSortingLayers = 1,
                    IsShadows = 0,
                };
                RenderWorldNative.DrawTableSortAndEmitMixed(table.TableId, in ep, ReadOnlySpan<NativeSortKey>.Empty, out res);
                EmitNativeDirectResult(table, null, in res, setPassTags: false);
                return true;
            }
            finally
            {
                if (reflections) probeSnapshot.Dispose();
                s_ShadowSlotCacheDepth--;
            }
        }

        static NativeBuiltinLight BuildSyntheticDirectionalLight(Vector4 lightDir, Color color)
        {
            var fwd = new Vector3(-lightDir.x, -lightDir.y, -lightDir.z);
            return new NativeBuiltinLight
            {
                Tex0 = 0UL,
                TexB0 = 0UL,
                Prepared = new NativePreparedLight
                {
                    MappedIndex = 0,
                    LightType = (int)LightType.Directional,
                    CullingMask = -1,
                    InLightmap = 0u,
                    Position = Vector3.zero,
                    RangeSq = 0f,
                    FalloffFactor = 0f,
                    Brightness = 1f,
                    DirectionalImportance = 1f,
                    RenderModeBias = 0,
                },
                WorldToLight = Matrix4x4.identity,
                Color = (Vector4)color,
                OcclusionSelector = ForwardLights.OcclusionMaskSelectorVector(null),
                Forward = fwd,
                Range = 10f,
                RenderMode = (int)LightRenderMode.ForcePixel,
                KwKind = 2, // DIRECTIONAL
                IsMain = 1,
            };
        }

        static NativeBuiltinLight BuildNativeBuiltinLight(Light l, bool isMain, bool linear)
        {
            var t = l.transform;
            var pos = t.position;
            var fwd = t.forward;
            float range = Mathf.Max(l.range, 1e-4f);
            var finalCol = (Vector4)l.FinalColor(linear);
            var vl = new VisibleLight(l, default, linear, l.type != LightType.Directional, false);
            var prep = default(NativePreparedLight);
            if (LightImportance.Prepare(0, in vl, false, out var sp))
            {
                prep = new NativePreparedLight
                {
                    MappedIndex = 0,
                    LightType = (int)sp.Type,
                    CullingMask = sp.CullingMask,
                    InLightmap = 0u,
                    Position = sp.Position,
                    RangeSq = sp.RangeSq,
                    FalloffFactor = sp.FalloffFactor,
                    Brightness = sp.Brightness,
                    DirectionalImportance = sp.DirectionalImportance,
                    RenderModeBias = sp.RenderModeBiasValue,
                };
                if (sp.Type == LightType.Spot)
                {
                    prep.PlaneN[0] = sp.P0N; prep.PlaneAbsN[0] = sp.P0A; prep.PlaneD[0] = sp.P0D;
                    prep.PlaneN[1] = sp.P1N; prep.PlaneAbsN[1] = sp.P1A; prep.PlaneD[1] = sp.P1D;
                    prep.PlaneN[2] = sp.P2N; prep.PlaneAbsN[2] = sp.P2A; prep.PlaneD[2] = sp.P2D;
                    prep.PlaneN[3] = sp.P3N; prep.PlaneAbsN[3] = sp.P3A; prep.PlaneD[3] = sp.P3D;
                    prep.PlaneN[4] = sp.P4N; prep.PlaneAbsN[4] = sp.P4A; prep.PlaneD[4] = sp.P4D;
                    prep.PlaneN[5] = sp.P5N; prep.PlaneAbsN[5] = sp.P5A; prep.PlaneD[5] = sp.P5D;
                }
            }
            var cookie = l.cookie;
            Matrix4x4 w2l;
            ulong tex0 = 0UL, texB0 = 0UL;
            byte kwKind;
            if (l.type == LightType.Directional)
            {
                if (cookie != null)
                {
                    float size = Mathf.Max(l.cookieSize, 1e-4f);
                    w2l = Matrix4x4.TRS(new Vector3(0.5f, 0.5f, 0f), Quaternion.identity, new Vector3(1f / size, 1f / size, 1f)) * l.WorldToLocalNoScale;
                    tex0 = TextureHandles.Of(cookie);
                    kwKind = 4; // DIRECTIONAL_COOKIE
                }
                else
                {
                    w2l = l.WorldToLocalNoScale;
                    kwKind = 2; // DIRECTIONAL
                }
            }
            else if (l.type == LightType.Spot)
            {
                float spread = 2f * Mathf.Tan(l.spotAngle * 0.5f * Mathf.Deg2Rad) / range;
                var projection = new Matrix4x4(
                    new Vector4(1f / range, 0f, 0f, 0f),
                    new Vector4(0f, 1f / range, 0f, 0f),
                    new Vector4(0f, 0f, 1f / range, spread),
                    new Vector4(0f, 0f, 0f, 0f));
                w2l = projection * l.WorldToLocalNoScale;
                tex0 = TextureHandles.Of(cookie != null ? cookie : ForwardLights.SpotCookie);
                texB0 = TextureHandles.Of(ForwardLights.Attenuation);
                kwKind = 1; // SPOT
            }
            else
            {
                w2l = Matrix4x4.TRS(pos, t.rotation, new Vector3(range, range, range)).inverseDoublePrecision;
                if (cookie != null)
                {
                    tex0 = TextureHandles.Of(cookie);
                    texB0 = TextureHandles.Of(ForwardLights.Attenuation);
                    kwKind = 3; // POINT_COOKIE
                }
                else
                {
                    tex0 = TextureHandles.Of(ForwardLights.Attenuation);
                    kwKind = 0; // POINT
                }
            }
            return new NativeBuiltinLight
            {
                Tex0 = tex0,
                TexB0 = texB0,
                Prepared = prep,
                WorldToLight = w2l,
                Color = finalCol,
                OcclusionSelector = ForwardLights.OcclusionMaskSelectorVector(l),
                Forward = fwd,
                Range = range,
                RenderMode = (int)l.renderMode,
                KwKind = kwKind,
                IsMain = isMain ? (byte)1 : (byte)0,
            };
        }

        static unsafe bool TryPopulateBuiltinNativeSlot(NativeDrawTableState table, int slot, Renderer r, uint stamp,
            int rangeLow, int rangeHigh, bool reflections, bool anyTextMesh, bool hasWindTrees, CameraContext context)
        {
            if (r is not MeshRenderer mr
                || !mr.HasNoPropertyBlocks
                || !mr.HasNoVertexStreams
                || mr.MaskInteraction != SpriteMaskInteraction.None
                || (anyTextMesh && TextMesh.Of(mr.m_GameObject) != null))
                return false;

            uint windProfileId = 0u;
            Tree pendingWindMarkTree = null;
            if (hasWindTrees && !SpeedTreeWindSystem.TryGetNativeWindProfile(mr, out windProfileId, out pendingWindMarkTree))
                return false;

            var materials = mr.m_Materials;
            int matCount = materials.Length;
            if (matCount == 0)
            {
                RenderWorldNative.DrawTableSetSlot(table.TableId, (uint)slot, stamp, RenderWorldNative.DrawSlotSkip, null, 0, 0,
                    ReadOnlySpan<NativeDrawEntry>.Empty, false, rangeLow, rangeHigh, true, ZeroDistKey, ref s_Sequence);
                table.Populated = true;
                return true;
            }
            for (int mi = 0; mi < matCount; mi++)
            {
                var m = materials[mi];
                if (m is null || m.m_Destroyed || m.HasDisabledPasses) return false;
                if (ClassifyVertexLit(m.shader) != VertexLitKind.None) return false;
            }

            bool usesCombined = mr.UsesCombinedStaticMesh(out var combined);
            bool isStaticBatched = usesCombined && mr.m_StaticBatchSubMeshCount > 0;
            Mesh mesh = usesCombined ? combined : mr.CachedFilterMesh();
            if (mesh == null)
            {
                RenderWorldNative.DrawTableSetSlot(table.TableId, (uint)slot, stamp, RenderWorldNative.DrawSlotSkip, null, 0, 0,
                    ReadOnlySpan<NativeDrawEntry>.Empty, false, rangeLow, rangeHigh, true, ZeroDistKey, ref s_Sequence);
                table.Populated = true;
                return true;
            }
            if (mesh.HasGraphicsBufferSync) return false;

            NativeSlotLighting slotLighting = default;
            if (!BakedLighting.TryFillNativeSlotLighting(mr, lightmaps: true, probes: true, proxyVolumes: true, isSrp: false, ref slotLighting))
                return false;
            if (reflections && !ReflectionProbe.FillNativeSlotReflection(mr, srp: false, ref slotLighting))
                return false;
            slotLighting.WindProfileId = windProfileId;

            TransformHierarchyHeader* modelHeader = null;
            uint modelSlot = 0;
            int modelVersion = 0;
            bool rootlessStatic = false;
            bool hasModel = false;
            Matrix4x4 model = default;
            if (usesCombined)
            {
                var sbRoot = mr.m_StaticBatchRoot;
                if (sbRoot == null) { rootlessStatic = true; hasModel = false; }
                else
                {
                    hasModel = true;
                    if (!sbRoot.TryGetNativeTransformHandle(out modelHeader, out modelSlot, out modelVersion)) return false;
                    model = sbRoot.LocalToWorldFast;
                }
            }
            else
            {
                if (mr.m_StaticBatched && mr.m_StaticBatchRoot != null) return false;
                hasModel = true;
                var mt = mr.m_StaticBatched ? null : mr.transform;
                if (mt != null)
                {
                    if (!mt.TryGetNativeTransformHandle(out modelHeader, out modelSlot, out modelVersion)) return false;
                }
                model = mr.RenderMatrixFast;
            }

            if (s_PopulateEntriesScratch.Length < matCount)
                s_PopulateEntriesScratch = new NativeDrawEntry[Math.Max(matCount, s_PopulateEntriesScratch.Length * 2)];
            int submeshOffset = isStaticBatched ? mr.m_StaticBatchFirstSubMesh : 0;
            int submeshLimit = isStaticBatched ? mr.m_StaticBatchSubMeshCount : -1;
            int[] staticBatchSubmeshes = isStaticBatched ? mr.m_StaticBatchSubMeshes : null;
            int submeshes = Math.Max(1, mesh.subMeshCount);
            ulong meshHandle = mesh.SyncFast();
            int sortLayerVal = mr.m_SortingLayerID == 0 ? 0 : SortingLayer.GetLayerValueFromID(mr.m_SortingLayerID);
            int sortOrder = mr.m_SortingOrder;
            uint baseFlags = (hasModel ? RenderWorldNative.DrawEntryFlagHasModel : 0u)
                | (mr.m_StaticBatched ? RenderWorldNative.DrawEntryFlagIsStaticBatched : 0u)
                | (rootlessStatic ? RenderWorldNative.DrawEntryFlagRootlessStatic : 0u)
                | RenderWorldNative.DrawEntryFlagIsLit
                | (mr.receiveShadows ? RenderWorldNative.DrawEntryFlagReceivesShadows : 0u);
            int addedCount = 0;
            bool anyInRange = false;
            for (int mi = 0; mi < matCount; mi++)
            {
                var mat = materials[mi];
                if (mat.shader != null && mat.shader.IsLodHidden) continue;
                uint matSlot = GetOrRegisterDrawTableMaterial(table, mat, RenderWorldNative.PassModeBuiltinForward, null);
                ref readonly var cm = ref table.Materials[matSlot];
                if (!cm.HasPass || cm.HasDisabled) continue;
                if (cm.Queue >= rangeLow && cm.Queue <= rangeHigh) anyInRange = true;
                int localSubCount = submeshLimit > 0 ? submeshLimit : submeshes;
                int localSub = Math.Min(mi, localSubCount - 1);
                int submesh = staticBatchSubmeshes != null && localSub < staticBatchSubmeshes.Length
                    ? Math.Min(staticBatchSubmeshes[localSub], submeshes - 1)
                    : Math.Min(submeshOffset + localSub, submeshes - 1);
                Unbound.Runtime.Profiling.RenderStats.MeasureMesh(mesh, submesh, 1, out long tris, out long verts);
                int addPass = mat.PassDisabled("ForwardAdd") ? -1 : ForwardAddPass(mat.shader);
                s_PopulateEntriesScratch[addedCount++] = new NativeDrawEntry
                {
                    MeshHandle = meshHandle,
                    MaterialHandle = cm.Handle,
                    VariantKey = 0UL,
                    HighKey = ((ulong)((uint)sortLayerVal ^ 0x80000000u) << 32) | ((uint)sortOrder ^ 0x80000000u),
                    StateMat = (uint)mat.GetInstanceID() ^ 0x80000000u,
                    Triangles = tris,
                    Vertices = verts,
                    QueueKey = (uint)cm.Queue ^ 0x80000000u,
                    ShaderIdKey = (uint)cm.ShaderId ^ 0x80000000u,
                    SubmeshOrIndexStart = (uint)submesh,
                    Submesh = submesh,
                    SbIndexStart = 0,
                    SbIndexCount = 0,
                    StaticBatchRootId = 0,
                    RenderingLayerMask = 0u,
                    Queue = cm.Queue,
                    PassCount = cm.PassCount,
                    Flags = baseFlags | (cm.HasGrabPass ? RenderWorldNative.DrawEntryFlagHasGrabPass : 0u),
                    MaterialSlot = matSlot,
                    RendererSlot = (uint)slot,
                    ExplicitPass = -1,
                    ForwardAddPass = addPass,
                    SortingLayer = sortLayerVal,
                    SortingOrder = sortOrder,
                    RendererPriority = mr.rendererPriority,
                    Model = hasModel ? model : default,
                };
            }
            if (pendingWindMarkTree != null)
            {
                if (addedCount > 0 && !anyInRange)
                    return true;
                if (anyInRange)
                    pendingWindMarkTree.m_DrawnWithWind = true;
            }
            float exactDist = addedCount > 0 ? Distance(context, mr.BoundsFast.center) : 0f;
            byte kind = addedCount == 0 ? RenderWorldNative.DrawSlotSkip : RenderWorldNative.DrawSlotNative;
            RenderWorldNative.DrawTableSetSlot(table.TableId, (uint)slot, stamp, kind, modelHeader, modelSlot, modelVersion,
                s_PopulateEntriesScratch.AsSpan(0, addedCount), appendKeys: addedCount > 0,
                rangeLow, rangeHigh, true, ZeroDistKey, ref s_Sequence,
                lighting: (slotLighting.Flags != 0 || slotLighting.WindProfileId != 0) ? &slotLighting : null, exactDistance: exactDist);
            table.EntryCount += addedCount;
            table.Populated = true;
            return true;
        }

        static unsafe void PopulateNativeDrawTableSlot(NativeDrawTableState table, int slot, Renderer r, uint stamp, int frameCount,
            bool isShadows, byte passMode, List<string> passTags, int rangeLow, int rangeHigh, bool useSortLayer, bool useQueue,
            bool useFrontToBack, bool backToFront, bool lightmaps, bool probes, bool proxyVolumes, bool reflections,
            bool anyTextMesh, bool hasWindTrees, CameraContext context, List<DrawItem> listItems)
        {
            if (isShadows) r.m_RenderedFrame = frameCount;
            uint windProfileId = 0u;
            Tree pendingWindMarkTree = null;
            if (r is MeshRenderer mr
                && mr.HasNoPropertyBlocks
                && mr.HasNoVertexStreams
                && mr.MaskInteraction == SpriteMaskInteraction.None
                && (!anyTextMesh || TextMesh.Of(mr.m_GameObject) == null)
                && (!hasWindTrees || SpeedTreeWindSystem.TryGetNativeWindProfile(mr, out windProfileId, out pendingWindMarkTree)))
            {
                var materials = mr.m_Materials;
                int matCount = materials.Length;
                if (matCount == 0)
                {
                    RenderWorldNative.DrawTableSetSlot(table.TableId, (uint)slot, stamp, RenderWorldNative.DrawSlotSkip, null, 0, 0,
                        ReadOnlySpan<NativeDrawEntry>.Empty, false, rangeLow, rangeHigh, useQueue, ZeroDistKey, ref s_Sequence);
                    table.Populated = true;
                    return;
                }
                bool allValid = true;
                for (int mi = 0; mi < matCount; mi++)
                {
                    var m = materials[mi];
                    if (m is null || m.m_Destroyed) { allValid = false; break; }
                }
                if (allValid)
                {
                    NativeSlotLighting slotLighting = default;
                    bool lightingOk = isShadows || BakedLighting.TryFillNativeSlotLighting(mr, lightmaps, probes, proxyVolumes, isSrp: true, ref slotLighting);
                    if (lightingOk && !isShadows && reflections)
                        lightingOk = ReflectionProbe.FillNativeSlotReflection(mr, srp: true, ref slotLighting);
                    slotLighting.WindProfileId = windProfileId;

                    bool usesCombined = mr.UsesCombinedStaticMesh(out var combined);
                    bool isStaticBatched = usesCombined && mr.m_StaticBatchSubMeshCount > 0;
                    Mesh mesh = usesCombined ? combined : mr.CachedFilterMesh();
                    if (mesh == null)
                    {
                        RenderWorldNative.DrawTableSetSlot(table.TableId, (uint)slot, stamp, RenderWorldNative.DrawSlotSkip, null, 0, 0,
                            ReadOnlySpan<NativeDrawEntry>.Empty, false, rangeLow, rangeHigh, useQueue, ZeroDistKey, ref s_Sequence);
                        table.Populated = true;
                        return;
                    }
                    if (lightingOk && !mesh.HasGraphicsBufferSync)
                    {
                        TransformHierarchyHeader* modelHeader = null;
                        uint modelSlot = 0;
                        int modelVersion = 0;
                        bool rootlessStatic = false;
                        bool hasModel = false;
                        bool mirrored = false;
                        Matrix4x4 model = default;
                        bool nativeTransformOk = true;

                        if (usesCombined)
                        {
                            var sbRoot = mr.m_StaticBatchRoot;
                            if (sbRoot == null)
                            {
                                rootlessStatic = true;
                                hasModel = false;
                                mirrored = false;
                            }
                            else
                            {
                                hasModel = true;
                                nativeTransformOk = sbRoot.TryGetNativeTransformHandle(out modelHeader, out modelSlot, out modelVersion);
                                if (nativeTransformOk)
                                {
                                    model = sbRoot.LocalToWorldFast;
                                    mirrored = IsMirrored(in model);
                                }
                            }
                        }
                        else
                        {
                            hasModel = true;
                            if (mr.m_StaticBatched && mr.m_StaticBatchRoot != null)
                            {
                                nativeTransformOk = false;
                            }
                            else
                            {
                                var modelTransform = mr.m_StaticBatched ? null : mr.transform;
                                if (modelTransform != null)
                                {
                                    nativeTransformOk = modelTransform.TryGetNativeTransformHandle(out modelHeader, out modelSlot, out modelVersion);
                                    if (nativeTransformOk)
                                    {
                                        model = mr.RenderMatrixFast;
                                        mirrored = IsMirrored(in model);
                                    }
                                }
                                else
                                {
                                    model = mr.RenderMatrixFast;
                                    mirrored = IsMirrored(in model);
                                }
                            }
                        }

                        if (nativeTransformOk)
                        {
                            if (s_PopulateEntriesScratch.Length < matCount)
                                s_PopulateEntriesScratch = new NativeDrawEntry[Math.Max(matCount, s_PopulateEntriesScratch.Length * 2)];
                            int submeshOffset = isStaticBatched ? mr.m_StaticBatchFirstSubMesh : 0;
                            int submeshLimit = isStaticBatched ? mr.m_StaticBatchSubMeshCount : -1;
                            int[] staticBatchSubmeshes = isStaticBatched ? mr.m_StaticBatchSubMeshes : null;
                            int submeshes = Math.Max(1, mesh.subMeshCount);
                            ulong meshHandle = 0UL;
                            bool meshPrepared = false;
                            ulong highKey = 0UL;
                            int sortLayerVal = mr.m_SortingLayerID == 0 ? 0 : SortingLayer.GetLayerValueFromID(mr.m_SortingLayerID);
                            int sortOrder = mr.m_SortingOrder;
                            int priority = mr.rendererPriority;
                            int sbRootId = usesCombined && mr.m_StaticBatchRoot != null ? mr.m_StaticBatchRoot.GetInstanceID() : 0;
                            uint rlm = mr.renderingLayerMask;
                            int rawLm = isShadows ? -1 : mr.lightmapIndex;
                            int lm = (rawLm >= 0 && rawLm < 0xFFFE) ? rawLm : -1;
                            uint lmBits = isShadows ? 0u : ((uint)(ushort)(lm + 1) << 2);
                            uint baseFlags = (hasModel ? RenderWorldNative.DrawEntryFlagHasModel : 0u)
                                | (mr.m_StaticBatched ? RenderWorldNative.DrawEntryFlagIsStaticBatched : 0u)
                                | (rootlessStatic ? RenderWorldNative.DrawEntryFlagRootlessStatic : 0u);
                            int addedCount = 0;
                            bool anyInRange = false;

                            for (int mi = 0; mi < matCount; mi++)
                            {
                                var mat = materials[mi];
                                uint matSlot = GetOrRegisterDrawTableMaterial(table, mat, passMode, passTags);
                                ref readonly var cm = ref table.Materials[matSlot];
                                if (!cm.HasPass || cm.HasDisabled) continue;
                                if (cm.Queue >= rangeLow && cm.Queue <= rangeHigh) anyInRange = true;
                                if (!meshPrepared)
                                {
                                    meshPrepared = true;
                                    meshHandle = mesh.SyncFast();
                                    if (useSortLayer)
                                        highKey = ((ulong)((uint)sortLayerVal ^ 0x80000000u) << 32) | ((uint)sortOrder ^ 0x80000000u);
                                }
                                int localSubCount = submeshLimit > 0 ? submeshLimit : submeshes;
                                int localSub = Math.Min(mi, localSubCount - 1);
                                int submesh = staticBatchSubmeshes != null && localSub < staticBatchSubmeshes.Length
                                    ? Math.Min(staticBatchSubmeshes[localSub], submeshes - 1)
                                    : Math.Min(submeshOffset + localSub, submeshes - 1);
                                uint sbIndexStart = 0;
                                uint sbIndexCount = 0;
                                if (isStaticBatched)
                                {
                                    var (idxStart, idxCount, baseV) = mesh.UploadedIndexRange(submesh);
                                    if (baseV == 0 && idxCount > 0)
                                    {
                                        sbIndexStart = idxStart;
                                        sbIndexCount = idxCount;
                                    }
                                }
                                Unbound.Runtime.Profiling.RenderStats.MeasureMesh(mesh, submesh, 1, out long tris, out long verts);
                                bool keyMirrored = sbIndexCount > 0 && rootlessStatic ? false : mirrored;
                                uint stateBits = (keyMirrored ? 1u : 0u) | lmBits;
                                ulong stateMat = ((ulong)stateBits << 32) | ((uint)mat.GetInstanceID() ^ 0x80000000u);
                                uint submeshOrIndexStart = sbIndexCount > 0 ? sbIndexStart : (uint)submesh;
                                uint entryFlags = baseFlags | (cm.SupportsInstancing ? RenderWorldNative.DrawEntryFlagAutoInstancing : 0u);

                                s_PopulateEntriesScratch[addedCount++] = new NativeDrawEntry
                                {
                                    MeshHandle = meshHandle,
                                    MaterialHandle = cm.Handle,
                                    VariantKey = cm.VariantKey,
                                    HighKey = highKey,
                                    StateMat = stateMat,
                                    Triangles = tris,
                                    Vertices = verts,
                                    QueueKey = (uint)cm.Queue ^ 0x80000000u,
                                    ShaderIdKey = (uint)cm.ShaderId ^ 0x80000000u,
                                    SubmeshOrIndexStart = submeshOrIndexStart,
                                    Submesh = submesh,
                                    SbIndexStart = sbIndexStart,
                                    SbIndexCount = sbIndexCount,
                                    StaticBatchRootId = sbRootId,
                                    RenderingLayerMask = rlm,
                                    Queue = cm.Queue,
                                    PassCount = cm.PassCount,
                                    Flags = entryFlags,
                                    MaterialSlot = matSlot,
                                    RendererSlot = (uint)slot,
                                    ExplicitPass = GfxStream.TaggedPasses,
                                    ForwardAddPass = -1,
                                    SortingLayer = sortLayerVal,
                                    SortingOrder = sortOrder,
                                    RendererPriority = priority,
                                    Model = hasModel ? model : default,
                                };
                            }

                            if (pendingWindMarkTree != null)
                            {
                                if (addedCount > 0 && !anyInRange)
                                    return;
                                if (anyInRange)
                                    pendingWindMarkTree.m_DrawnWithWind = true;
                            }
                            float exactDist = (!isShadows && (useFrontToBack || backToFront) && addedCount > 0)
                                ? Distance(context, mr.BoundsFast.center)
                                : 0f;
                            uint distKey = (!isShadows && useFrontToBack && addedCount > 0)
                                ? ((uint)QuantizeOpaqueDistance(exactDist) ^ 0x80000000u)
                                : ZeroDistKey;
                            byte kind = addedCount == 0 ? RenderWorldNative.DrawSlotSkip : RenderWorldNative.DrawSlotNative;
                            RenderWorldNative.DrawTableSetSlot(table.TableId, (uint)slot, stamp, kind, modelHeader, modelSlot, modelVersion,
                                s_PopulateEntriesScratch.AsSpan(0, addedCount), appendKeys: addedCount > 0,
                                rangeLow, rangeHigh, useQueue, distKey, ref s_Sequence,
                                lighting: (slotLighting.Flags != 0 || slotLighting.WindProfileId != 0) ? &slotLighting : null, exactDistance: exactDist);
                            table.EntryCount += addedCount;
                            table.Populated = true;
                            return;
                        }
                    }
                }
            }

            if (r is SkinnedMeshRenderer skinned
                && TryPopulateSkinnedNativeDrawTableSlot(table, slot, skinned, stamp, isShadows, passMode, passTags, rangeLow, rangeHigh,
                    useSortLayer, useQueue, useFrontToBack, backToFront, lightmaps, probes, proxyVolumes, reflections, context))
                return;

            RenderWorldNative.DrawTableSetSlot(table.TableId, (uint)slot, stamp, RenderWorldNative.DrawSlotFallback, null, 0, 0,
                ReadOnlySpan<NativeDrawEntry>.Empty, false, rangeLow, rangeHigh, useQueue, ZeroDistKey, ref s_Sequence);
            table.Populated = true;
            try { r.CollectDraws(context, listItems); }
            catch (Exception e) { Debug.LogException(e, r); }
        }

        static unsafe bool TryPopulateSkinnedNativeDrawTableSlot(NativeDrawTableState table, int slot, SkinnedMeshRenderer smr, uint stamp,
            bool isShadows, byte passMode, List<string> passTags, int rangeLow, int rangeHigh, bool useSortLayer, bool useQueue,
            bool useFrontToBack, bool backToFront, bool lightmaps, bool probes, bool proxyVolumes, bool reflections, CameraContext context)
        {
            if (!smr.TryGetCurrentWorldSkinnedMesh(out var mesh))
                return false;
            var materials = smr.m_Materials;
            int matCount = materials.Length;
            if (matCount == 0)
            {
                RenderWorldNative.DrawTableSetSlot(table.TableId, (uint)slot, stamp, RenderWorldNative.DrawSlotSkip, null, 0, 0,
                    ReadOnlySpan<NativeDrawEntry>.Empty, false, rangeLow, rangeHigh, useQueue, ZeroDistKey, ref s_Sequence);
                if (!table.SkinnedSlots.Contains(slot)) table.SkinnedSlots.Add(slot);
                table.SkinPass = SkinnedMeshRenderer.SkinPass;
                table.Populated = true;
                return true;
            }
            for (int mi = 0; mi < matCount; mi++)
            {
                var m = materials[mi];
                if (m is null || m.m_Destroyed) return false;
            }
            NativeSlotLighting slotLighting = default;
            if (!isShadows)
            {
                if (!BakedLighting.TryFillNativeSlotLighting(smr, lightmaps, probes, proxyVolumes, isSrp: true, ref slotLighting))
                    return false;
                if (reflections && !ReflectionProbe.FillNativeSlotReflection(smr, srp: true, ref slotLighting))
                    return false;
            }
            if (s_PopulateEntriesScratch.Length < matCount)
                s_PopulateEntriesScratch = new NativeDrawEntry[Math.Max(matCount, s_PopulateEntriesScratch.Length * 2)];
            int submeshes = Math.Max(1, mesh.subMeshCount);
            ulong meshHandle = 0UL;
            bool meshPrepared = false;
            ulong highKey = 0UL;
            int sortLayerVal = smr.m_SortingLayerID == 0 ? 0 : SortingLayer.GetLayerValueFromID(smr.m_SortingLayerID);
            int sortOrder = smr.m_SortingOrder;
            int priority = smr.rendererPriority;
            uint rlm = smr.renderingLayerMask;
            int rawLm = isShadows ? -1 : smr.lightmapIndex;
            int lm = (rawLm >= 0 && rawLm < 0xFFFE) ? rawLm : -1;
            uint lmBits = isShadows ? 0u : ((uint)(ushort)(lm + 1) << 2);
            int addedCount = 0;
            for (int mi = 0; mi < matCount; mi++)
            {
                var mat = materials[mi];
                uint matSlot = GetOrRegisterDrawTableMaterial(table, mat, passMode, passTags);
                ref readonly var cm = ref table.Materials[matSlot];
                if (!cm.HasPass || cm.HasDisabled) continue;
                if (!meshPrepared)
                {
                    meshPrepared = true;
                    meshHandle = mesh.SyncFast();
                    if (useSortLayer)
                        highKey = ((ulong)((uint)sortLayerVal ^ 0x80000000u) << 32) | ((uint)sortOrder ^ 0x80000000u);
                }
                int submesh = Math.Min(mi, submeshes - 1);
                Unbound.Runtime.Profiling.RenderStats.MeasureMesh(mesh, submesh, 1, out long tris, out long verts);
                ulong stateMat = ((ulong)lmBits << 32) | ((uint)mat.GetInstanceID() ^ 0x80000000u);
                s_PopulateEntriesScratch[addedCount++] = new NativeDrawEntry
                {
                    MeshHandle = meshHandle,
                    MaterialHandle = cm.Handle,
                    VariantKey = cm.VariantKey,
                    HighKey = highKey,
                    StateMat = stateMat,
                    Triangles = tris,
                    Vertices = verts,
                    QueueKey = (uint)cm.Queue ^ 0x80000000u,
                    ShaderIdKey = (uint)cm.ShaderId ^ 0x80000000u,
                    SubmeshOrIndexStart = (uint)submesh,
                    Submesh = submesh,
                    SbIndexStart = 0,
                    SbIndexCount = 0,
                    StaticBatchRootId = 0,
                    RenderingLayerMask = rlm,
                    Queue = cm.Queue,
                    PassCount = cm.PassCount,
                    Flags = 0u,
                    MaterialSlot = matSlot,
                    RendererSlot = (uint)slot,
                    ExplicitPass = GfxStream.TaggedPasses,
                    ForwardAddPass = -1,
                    SortingLayer = sortLayerVal,
                    SortingOrder = sortOrder,
                    RendererPriority = priority,
                    Model = default,
                };
            }
            float exactDist = (!isShadows && (useFrontToBack || backToFront) && addedCount > 0)
                ? Distance(context, smr.BoundsFast.center)
                : 0f;
            uint distKey = (!isShadows && useFrontToBack && addedCount > 0)
                ? ((uint)QuantizeOpaqueDistance(exactDist) ^ 0x80000000u)
                : ZeroDistKey;
            byte kind = addedCount == 0 ? RenderWorldNative.DrawSlotSkip : RenderWorldNative.DrawSlotNative;
            RenderWorldNative.DrawTableSetSlot(table.TableId, (uint)slot, stamp, kind, null, 0, 0,
                s_PopulateEntriesScratch.AsSpan(0, addedCount), appendKeys: addedCount > 0,
                rangeLow, rangeHigh, useQueue, distKey, ref s_Sequence,
                lighting: slotLighting.Flags != 0 ? &slotLighting : null, exactDistance: exactDist);
            if (!table.SkinnedSlots.Contains(slot)) table.SkinnedSlots.Add(slot);
            table.SkinPass = SkinnedMeshRenderer.SkinPass;
            table.EntryCount += addedCount;
            table.Populated = true;
            return true;
        }

        static readonly List<int> s_TaggedScratch = new List<int>();

        static bool s_WarnedSharedPassTag;

        /// <summary>Several passes of one material drawn by a pass-tag list take its first pass's
        /// state block (they are drawn together).</summary>
        static void WarnSharedPassTagOnce()
        {
            if (s_WarnedSharedPassTag) return;
            s_WarnedSharedPassTag = true;
            Debug.LogWarning("Unbound: a renderer list with per-pass-tag state blocks draws several passes of a material: they all take the first pass's block.");
        }

        /// <summary>Switches a renderer list's per-tag state block when the next draw's differs.</summary>
        static void SelectTaggedState(RendererLists.TaggedStates tagged, Material material, int pass, ref int block)
        {
            int next = tagged.IndexFor(material, pass);
            if (next == block) return;
            GfxStream.StateOverride(tagged.Block(next));
            block = next;
        }

        /// <summary>Whether a renderer list leaves a collected draw out: outside its queues or
        /// LightModes, excluded by <see cref="FilteringSettings.excludeMotionVectorObjects"/>
        /// (for ordinary renderers, mode != Camera with an enabled MotionVectors pass, measured on
        /// Unity 6000.0.71f1, tests/projects/renderparams; for BatchRendererGroup commands on
        /// Unity 6000.0, a SubShader MotionVectors pass with either HasMotion or the pass enabled on
        /// the material, tests/projects/brgcrossfade), or with every matching pass disabled by the
        /// material (an override draws the eligible object even so, and so does an object that moved
        /// its motion vector pass).</summary>
        internal static bool LeftOut(in DrawItem item, RenderQueueRange range, in DrawingSettings drawing, bool motion, bool excludeMotion = false) =>
            LeftOutCore(in item, range, in drawing, motion, excludeMotion, s_PassTagScratch, null);

        static bool ExcludedByMotion(in DrawItem item)
        {
            if (item.Dots.HasValue && Compat.RenderingMeasured)
                return HasMotionVectorsPass(item.Material) && (item.Dots.Value.HasMotion || !item.Material.PassDisabled("MotionVectors"));
            var mode = item.Renderer != null ? item.Renderer.motionVectorGenerationMode : item.MotionVectorMode;
            return mode != MotionVectorGenerationMode.Camera && HasEnabledMotionVectorsPass(item.Material);
        }

        static bool LeftOutCore(in DrawItem item, RenderQueueRange range, in DrawingSettings drawing, bool motion, bool excludeMotion,
            List<string> passTags, CameraContext.RendererListScratch scratch)
        {
            if (excludeMotion && ExcludedByMotion(in item)) return true;
            if (item.Queue < range.lowerBound || item.Queue > range.upperBound) return true;
            var shader = item.Material.shader;
            if (shader != null && shader.IsLodHidden) return true;
            var info = ShaderPassInfo.Of(shader);
            if (info == null) return false;
            bool hasPass = scratch != null ? MatchListPasses(info, scratch).HasAny : info.HasPassFor(passTags);
            if (!hasPass) return true;
            return drawing.overrideMaterial == null && drawing.overrideShader == null && item.Material.HasDisabledPasses
                && TaggedPasses(item.Material, info, passTags).Count == 0 && !(motion && MovingObject(item));
        }

        /// <summary>Whether <paramref name="material"/> has an enabled MotionVectors pass in its
        /// active SubShader (measured on Unity 6000.0.71f1, tests/projects/renderparams
        /// <c>srp.exclMv.*</c>: both a disabled MotionVectors pass and a shader without a
        /// MotionVectors pass are not excluded by <see cref="FilteringSettings.excludeMotionVectorObjects"/>).</summary>
        static bool HasEnabledMotionVectorsPass(Material material)
        {
            if (material == null) return true;
            if (material.PassDisabled("MotionVectors")) return false;
            return HasMotionVectorsPass(material);
        }

        /// <summary>Whether <paramref name="material"/>'s active SubShader declares a drawable
        /// MotionVectors pass.</summary>
        static bool HasMotionVectorsPass(Material material)
        {
            if (material == null) return true;
            var info = ShaderPassInfo.Of(material.shader);
            if (info == null) return true;
            for (int p = 0; p < info.Passes.Count; p++)
                if (info.CanDraw(p) && info.LightMode(p) == "MotionVectors") return true;
            return false;
        }

        /// <summary>The passes a renderer list draws of a material: per LightMode of the list in
        /// order, the first pass with it, unless the material disables that LightMode (and
        /// <paramref name="includeDisabled"/> is false).</summary>
        internal static List<int> TaggedPasses(Material material, ShaderPassInfo info, List<string> lightModes, bool includeDisabled = false)
        {
            s_TaggedScratch.Clear();
            foreach (var mode in lightModes)
            {
                if (!includeDisabled && material.PassDisabled(mode)) continue;
                for (int p = 0; p < info.Passes.Count; p++)
                {
                    if (!info.CanDraw(p) || info.LightMode(p) != mode) continue;
                    if (!s_TaggedScratch.Contains(p)) s_TaggedScratch.Add(p);
                    break;
                }
            }
            return s_TaggedScratch;
        }

        /// <summary>A renderer's built-in forward passes: all of them at once, or one by one
        /// leaving out the LightModes its material disables.</summary>
        static void EmitForward(in DrawItem item, ulong material, bool lightmaps = true, bool probes = true,
            DrawPropertyBuffer extra = null, string extraKeyword = null, string extraKeyword2 = null,
            RenderDispatchContext dispatch = RenderDispatchContext.Unknown)
        {
            var info = item.Material.HasDisabledPasses ? ShaderPassInfo.Of(item.Material.shader) : null;
            if (info == null)
            {
                EmitDraw(item, material, GfxStream.ForwardPasses, lightmaps, probes, extra, extraKeyword, extraKeyword2, dispatch: dispatch,
                    passes: item.Material.shader?.PassInfo is { Found: true } drawn ? drawn.ForwardPasses.Count : 1);
                return;
            }
            foreach (var p in info.ForwardPasses)
                if (!item.Material.PassDisabled(info.BuiltinLightMode(p)))
                    EmitDraw(item, material, p, lightmaps, probes, extra, extraKeyword, extraKeyword2, dispatch: dispatch);
        }

        /// <summary>Renderers drawn as meshes are: lit by the forward lights, with baked lighting and
        /// shadows (mesh, skinned mesh and terrain renderers).</summary>
        internal static bool IsMeshLike(Renderer renderer) => renderer is MeshRenderer || renderer is SkinnedMeshRenderer || renderer is TerrainRenderer || renderer is TreeRenderer
            || renderer is BillboardRenderer;

        static readonly List<string> s_DrawKeywords = new List<string>();
        /// <summary>The light of the built-in forward pass being drawn (the base pass's light, a
        /// ForwardAdd pass's), whose shadow mask mixing picks the pass's keywords; null otherwise.</summary>
        static Light s_ShadowmaskLight;
        static bool s_ShadowmaskLightScreenShadows;
        static readonly int s_RenderingLayerId = Shader.PropertyToID("unity_RenderingLayer");
        /// <summary>The renderingLayerMask the renderer's draws get without one of their own: the
        /// native draw's unity_RenderingLayer default.</summary>
        const uint DefaultRenderingLayerMask = 1u;
        /// <summary>The boxed unity_RenderingLayer of each mask drawn (a box is never changed).</summary>
        static readonly Dictionary<uint, object> s_RenderingLayerValues = new Dictionary<uint, object>();
        static readonly Dictionary<uint, Dictionary<int, object>> s_RenderingLayerSingleProps = new Dictionary<uint, Dictionary<int, object>>();

        static Dictionary<int, object> SingleRenderingLayerProps(uint mask)
        {
            if (!s_RenderingLayerSingleProps.TryGetValue(mask, out var dict))
            {
                if (!s_RenderingLayerValues.TryGetValue(mask, out var value))
                    s_RenderingLayerValues[mask] = value = new Vector4(BitConverter.Int32BitsToSingle((int)mask), 0f, 0f, 0f);
                dict = new Dictionary<int, object>(1) { [s_RenderingLayerId] = value };
                s_RenderingLayerSingleProps[mask] = dict;
            }
            return dict;
        }

        /// <summary>A draw's properties with its rendering layer mask (a renderer's, or a
        /// Graphics.RenderMesh draw's RenderParams.renderingLayerMask) as unity_RenderingLayer.x,
        /// the mask's bits as a float, as URP's shaders read it with asuint: URP's light layers
        /// light a renderer by it (Unity 6000.0.71f1, tests/projects/urp paths-opengl
        /// light_layers). In Built-in RP (<paramref name="srp"/> == false) on measured releases,
        /// per-renderer masks are not attached; <see cref="GfxStream.SyncDefaultRenderingLayer"/>
        /// emits <c>DefaultRenderingLayer(0)</c> for the pipeline-level default
        /// <c>unity_RenderingLayer = 0</c> across all Built-in draw paths (measured:
        /// tests/projects/renderparams <c>builtin.rlm.*</c>). A mask equal to the native default, or
        /// no mask (an engine-made draw), keeps the properties as they are. The draw's own value of
        /// the constant wins (Unbound's choice, as for unity_LightData in a block; unmeasured for
        /// this constant).</summary>
        internal static Dictionary<int, object> WithRenderingLayer(uint? renderingLayerMask, Dictionary<int, object> properties, bool srp = true)
        {
            bool owned = false;
            return WithRenderingLayer(renderingLayerMask, properties, ref owned, srp);
        }

        internal static Dictionary<int, object> WithRenderingLayer(uint? renderingLayerMask, Dictionary<int, object> properties, ref bool owned, bool srp = true)
        {
            if ((!srp && Compat.RenderingMeasured) || renderingLayerMask is not uint mask) return properties;
            if (mask == DefaultRenderingLayerMask || (properties != null && properties.ContainsKey(s_RenderingLayerId))) return properties;
            if (!s_RenderingLayerValues.TryGetValue(mask, out var value))
                s_RenderingLayerValues[mask] = value = new Vector4(BitConverter.Int32BitsToSingle((int)mask), 0f, 0f, 0f);
            var merged = DrawPropertyPool.EnsureMutable(properties, ref owned);
            merged[s_RenderingLayerId] = value;
            return merged;
        }

        /// <summary>Applies per-renderer baked lighting, probes, and wind to a draw's properties
        /// (shared by mesh-like renderers and <see cref="UnityEngine.VFX.VFXRenderer"/>).</summary>
        internal static Dictionary<int, object> ApplyRendererLighting(Renderer renderer, Material material,
            Dictionary<int, object> properties, List<string> keywords, bool lightmaps, bool probes, bool proxyVolumes, bool srp,
            bool reflectionProbes = true)
        {
            bool owned = false;
            uint bits = 0;
            DrawPropertyBuffer typed = null;
            try
            {
                properties = ApplyRendererLightingCore(renderer, material, properties, ref typed, ref owned, ref bits, lightmaps, probes, proxyVolumes, srp,
                    reflectionProbes && ReflectionProbe.HasEnabledProbes, SpeedTreeWindSystem.HasWindTrees);
                if (typed != null && typed.Count > 0)
                {
                    properties = DrawPropertyPool.EnsureMutable(properties, ref owned);
                    typed.CopyTo(properties);
                }
                BakedLighting.AppendKeywordBits(bits, keywords);
                return properties;
            }
            finally
            {
                s_WindProperties.Clear();
            }
        }

        static readonly DrawPropertyBuffer s_WindProperties = new DrawPropertyBuffer(32);

        static Dictionary<int, object> ApplyRendererLightingCore(Renderer renderer, Material material,
            Dictionary<int, object> properties, ref DrawPropertyBuffer typedProperties, ref bool owned, ref uint keywordBits,
            bool lightmaps, bool probes, bool proxyVolumes, bool srp, bool checkReflectionProbes, bool checkWindTrees)
        {
            if (IsMeshLike(renderer))
            {
                if (lightmaps || probes)
                    properties = BakedLighting.Apply(renderer, properties, ref owned, ref keywordBits, lightmaps, probes, proxyVolumes);
                if (s_ShadowmaskLight != null)
                    properties = BakedLighting.ApplyShadowmask(renderer, s_ShadowmaskLight, lightmaps, properties, ref owned, ref keywordBits, s_ShadowmaskLightScreenShadows);
                if (checkReflectionProbes)
                    properties = ReflectionProbe.Apply(renderer, properties, ref owned, srp);
                if (checkWindTrees || renderer is TreeRenderer)
                    typedProperties = SpeedTreeWindSystem.ApplyToBuffer(renderer, material, typedProperties, s_WindProperties);
            }
            else if (probes && renderer is UnityEngine.VFX.VFXRenderer && Compat.RenderingMeasured)
            {
                properties = BakedLighting.Apply(renderer, properties, ref owned, ref keywordBits, lightmaps: false, probes, proxyVolumes);
            }
            return properties;
        }

        /// <summary>Tracks draw-scoped keyword overrides across consecutive draws in a renderer list
        /// so identical consecutive draws emit zero <see cref="GfxStream.Keyword"/> commands.</summary>
        internal struct DrawKeywordTracker
        {
            readonly uint m_GlobalBits;
            uint m_CurrentBits;

            DrawKeywordTracker(uint globalBits)
            {
                m_GlobalBits = globalBits;
                m_CurrentBits = globalBits;
            }

            internal static DrawKeywordTracker Capture()
            {
                uint bits = 0;
                var globals = Shader.s_GlobalKeywords;
                if (globals.Count > 0)
                {
                    var names = BakedLighting.DrawKeywordNames;
                    for (int i = 0; i < BakedLighting.DrawKeywordCount; i++)
                        if (globals.Contains(names[i])) bits |= 1u << i;
                }
                return new DrawKeywordTracker(bits);
            }

            internal uint GlobalBits => m_GlobalBits;

            internal void Apply(uint targetBits)
            {
                uint diff = m_CurrentBits ^ targetBits;
                if (diff == 0) return;
                EmitDiff(diff, targetBits);
                m_CurrentBits = targetBits;
            }

            internal void RestoreGlobals()
            {
                uint diff = m_CurrentBits ^ m_GlobalBits;
                if (diff == 0) return;
                EmitDiff(diff, m_GlobalBits);
                m_CurrentBits = m_GlobalBits;
            }

            static void EmitDiff(uint diff, uint target)
            {
                var names = BakedLighting.DrawKeywordNames;
                while (diff != 0)
                {
                    int bit = System.Numerics.BitOperations.TrailingZeroCount(diff);
                    GfxStream.Keyword(names[bit], (target & (1u << bit)) != 0);
                    diff &= diff - 1;
                }
            }
        }

        /// <summary>Computes the SRP Batcher SetPass grouping key for a draw when SRP Batcher is
        /// active: combines the material's pass-specific shader/keyword/render-state variant key
        /// with effective winding flip and instancing mode so materials sharing the exact same
        /// shader pipeline share one SetPass call.</summary>
        static ulong ComputeSrpSetPassKey(Material effectiveMat, int srpPassIndex, bool windingFlip, uint drawMode)
        {
            if (effectiveMat == null) return 0;
            ulong vk = effectiveMat.SrpVariantKeyForPass(srpPassIndex, out _);
            if (vk == 0) return 0;
            ulong h = (vk ^ ((drawMode << 1) | (windingFlip ? 1u : 0u))) * 1099511628211UL;
            return h == 0 ? 1UL : h;
        }

        static bool IsNonColorLightMode(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return false;
            return tag.Equals("ShadowCaster", StringComparison.OrdinalIgnoreCase)
                || tag.Equals("DepthOnly", StringComparison.OrdinalIgnoreCase)
                || tag.Equals("DepthNormals", StringComparison.OrdinalIgnoreCase)
                || tag.Equals("DepthNormalsOnly", StringComparison.OrdinalIgnoreCase)
                || tag.Equals("MotionVectors", StringComparison.OrdinalIgnoreCase)
                || tag.Equals("Meta", StringComparison.OrdinalIgnoreCase)
                || tag.Equals("UniversalGBuffer", StringComparison.OrdinalIgnoreCase)
                || tag.Equals("GBuffer", StringComparison.OrdinalIgnoreCase)
                || tag.Equals("Deferred", StringComparison.OrdinalIgnoreCase)
                || tag.Equals("SceneSelectionPass", StringComparison.OrdinalIgnoreCase)
                || tag.Equals("Picking", StringComparison.OrdinalIgnoreCase);
        }

        internal static RenderDispatchContext ComputeSrpDispatchContext(bool isShadows, bool isMotion, List<string> passTags, RenderQueueRange range)
        {
            if (isShadows || isMotion) return RenderDispatchContext.NoSpriteMasking;
            if (passTags != null && passTags.Count > 0)
            {
                bool allNonColor = true;
                for (int i = 0; i < passTags.Count; i++)
                {
                    if (!IsNonColorLightMode(passTags[i]))
                    {
                        allNonColor = false;
                        break;
                    }
                }
                if (allNonColor) return RenderDispatchContext.NoSpriteMasking;
            }
            return range.upperBound <= (int)RenderQueue.GeometryLast
                ? RenderDispatchContext.SrpOpaque
                : RenderDispatchContext.Unknown;
        }

        /// <summary>Emits a single draw inside <see cref="DrawRendererList"/> with single-copy
        /// property assembly and coalesced draw-scoped keywords.</summary>
        static void EmitRendererListDraw(in DrawItem item, Material effectiveMat, ulong material, int pass, bool lightmaps, bool probes,
            bool proxyVolumes, bool checkReflectionProbes, bool checkWindTrees, bool measureDotsCrossFade,
            int passes, bool profileDraw, bool srpBatcherSetPass, int srpPassIndex, ref DrawKeywordTracker keywords,
            RenderDispatchContext dispatch = RenderDispatchContext.Unknown)
        {
            bool needLighting = lightmaps || probes || checkReflectionProbes || checkWindTrees || s_ShadowmaskLight != null;
            var renderer = item.Renderer;
            uint rlm = renderer != null ? renderer.renderingLayerMask : (item.RenderingLayerMask ?? DefaultRenderingLayerMask);
            bool needPool;
            if (renderer != null)
            {
                needPool = needLighting || rlm != DefaultRenderingLayerMask || renderer is TreeRenderer;
            }
            else
            {
                var lighting = item.Lighting;
                needPool = rlm != DefaultRenderingLayerMask
                    || (lighting != null
                        && ((lightmaps && lighting.LightmapIndex >= 0)
                            || (probes && lighting.Probes == LightProbeUsage.BlendProbes)
                            || (checkReflectionProbes && lighting.Reflections != ReflectionProbeUsage.Off)));
            }
            var pooled = needPool ? DrawPropertyPool.Begin() : default;
            try
            {
                Describe(item);
                s_DrawCount++;
                var properties = item.Properties;
                var typedProperties = item.TypedProperties;
                bool owned = false;
                uint targetBits = keywords.GlobalBits;
                if (renderer != null)
                {
                    if (needLighting || renderer is TreeRenderer)
                        properties = ApplyRendererLightingCore(renderer, item.Material, properties, ref typedProperties, ref owned, ref targetBits,
                            lightmaps, probes, proxyVolumes, srp: true, checkReflectionProbes, checkWindTrees);
                    if (rlm != DefaultRenderingLayerMask)
                        properties = WithRenderingLayer(rlm, properties, ref owned, srp: true);
                }
                else
                {
                    if (item.Lighting != null)
                    {
                        var lighting = item.Lighting;
                        if (lightmaps && lighting.LightmapIndex >= 0)
                            properties = BakedLighting.ApplyLightmap(lighting.LightmapIndex, properties, ref owned, ref targetBits);
                        else if (probes && lighting.Probes == LightProbeUsage.BlendProbes)
                            properties = BakedLighting.ApplyProbes(lighting.Anchor != null ? lighting.Anchor.position : lighting.ProbePosition ?? item.Bounds.center, properties, ref owned);
                        if (checkReflectionProbes && lighting.Reflections != ReflectionProbeUsage.Off)
                            properties = ReflectionProbe.Apply(item.Bounds, lighting.Reflections, properties, ref owned, srp: true);
                    }
                    if (item.RenderingLayerMask is uint qRlm && qRlm != DefaultRenderingLayerMask)
                        properties = WithRenderingLayer(qRlm, properties, ref owned, srp: true);
                }
                if (item.CanvasDraw)
                    targetBits &= ~BakedLighting.KeywordUiClipRect;
                bool hasDots = item.Dots.HasValue;
                if (hasDots && measureDotsCrossFade)
                {
                    if (item.Dots.Value.LodCrossFadeKeyword) targetBits |= BakedLighting.KeywordLodFadeCrossFade;
                    else targetBits &= ~BakedLighting.KeywordLodFadeCrossFade;
                }
                var masked = item.Masked ?? renderer;
                bool allowSpriteMasks = dispatch != RenderDispatchContext.NoSpriteMasking;
                bool hasMaskInteraction = allowSpriteMasks && masked != null && masked.MaskInteraction != SpriteMaskInteraction.None;
                bool syncMasks = hasMaskInteraction || (allowSpriteMasks && !item.CanvasDraw && masked != null && SpriteMasking.NeedsSync(in item, masked, dispatch));
                RenderStateBlock? previousState = null;
                if (syncMasks)
                {
                    keywords.RestoreGlobals();
                    previousState = SpriteMasking.Before(item, masked, dispatch);
                }
                keywords.Apply(targetBits);
                if (item.Setup.HasValue) GfxStream.DrawSetup(item.Setup.Value);
                // (The pass count for the render counters, set just before each of the item's draws.)
                if (hasDots)
                {
                    if (typedProperties != null && typedProperties.Count > 0)
                    {
                        var merged = DrawPropertyPool.EnsureMutable(properties, ref owned);
                        typedProperties.CopyTo(merged);
                        properties = merged;
                    }
                    ulong dotsSrpKey = srpBatcherSetPass && !syncMasks
                        ? ComputeSrpSetPassKey(effectiveMat, srpPassIndex, (item.Dots.Value.Header.Flags & 1u) != 0, drawMode: 2u) : 0UL;
                    BatchCulling.Draw(item, item.Dots.Value, material, pass, properties, passes, manageCrossFadeKeyword: false, srpSetPassKey: dotsSrpKey);
                }
                else
                {
                    Unbound.Runtime.Profiling.RenderStats.NextDrawPasses(passes);
                    Unbound.Runtime.Profiling.RenderStats.NextDrawGeometry(item.Triangles, item.Vertices);
                    bool flipWinding = renderer is SkinnedMeshRenderer smr && smr.DrawFlipWinding(item.Model);
                    if (srpBatcherSetPass && !syncMasks && !item.Setup.HasValue)
                    {
                        bool mirrored = item.StaticBatchIndexCount > 0 && renderer is MeshRenderer sbMr && sbMr.m_StaticBatchRoot == null
                            ? false : IsMirrored(in item.Model);
                        bool effectiveFlip = mirrored != flipWinding;
                        Unbound.Runtime.Profiling.RenderStats.NextDrawSrpKey(ComputeSrpSetPassKey(effectiveMat, srpPassIndex, effectiveFlip, drawMode: 0u));
                    }
                    GfxStream.Draw(item.Mesh, item.Submesh, material, pass, item.Model, item.Color, item.MainTexture,
                        item.ClipEnabled ? item.Clip : (Rect?)null, properties, flipWinding: flipWinding, tint: item.Tint,
                        immutableProperties: !owned, typedProperties: typedProperties);
                }
                if (profileDraw && passes > 0 && item.Material != null && item.Material.m_Handle == material)
                    item.Material.MarkProfilerDrawEmitted();
                if (hasMaskInteraction)
                {
                    keywords.RestoreGlobals();
                    SpriteMasking.After(previousState);
                }
            }
            finally
            {
                if (needPool) pooled.Dispose();
            }
        }

        static bool IsMirrored(in Matrix4x4 m)
        {
            float det = m.m00 * (m.m11 * m.m22 - m.m12 * m.m21)
                      - m.m01 * (m.m10 * m.m22 - m.m12 * m.m20)
                      + m.m02 * (m.m10 * m.m21 - m.m11 * m.m20);
            return det < 0f;
        }

        static bool SameDrawProperties(Dictionary<int, object> a, Dictionary<int, object> b)
        {
            if (ReferenceEquals(a, b)) return true;
            int ac = a?.Count ?? 0;
            int bc = b?.Count ?? 0;
            if (ac != bc) return false;
            if (ac == 0) return true;
            if (ac > 8) return false;
            foreach (var kv in a)
            {
                if (!b.TryGetValue(kv.Key, out var bv)) return false;
                if (ReferenceEquals(kv.Value, bv)) continue;
                if (kv.Value is Vector4 va && bv is Vector4 vb)
                {
                    if (!FloatBits.Same(va, vb)) return false;
                    continue;
                }
                if (kv.Value is float fa && bv is float fb)
                {
                    if (BitConverter.SingleToInt32Bits(fa) != BitConverter.SingleToInt32Bits(fb)) return false;
                    continue;
                }
                if (!Equals(kv.Value, bv)) return false;
            }
            return true;
        }

        static bool IsBakedLightmapped(Renderer r)
        {
            int idx = r.lightmapIndex;
            if (idx < 0 || idx >= 0xFFFE) return false;
            var map = LightmapSettings.Of(idx);
            return map != null && map.m_Light != null;
        }

        static bool HasDisabledTagPass(Material mat, List<string> passTags)
        {
            if (mat == null || !mat.HasDisabledPasses) return false;
            for (int k = 0; k < passTags.Count; k++)
                if (mat.PassDisabled(passTags[k])) return true;
            return false;
        }

        static bool CanAutoInstance(in DrawItem item, Material effectiveMat, bool lightmaps, bool probes,
            bool hasBakedProbes, bool checkWindTrees, bool hasOverride, List<string> passTags,
            out MeshRenderer mr, out bool lightmapped, out SpeedTreeWindAsset windAsset, out bool windDrawn, out bool windMotion)
        {
            lightmapped = false;
            windAsset = null;
            windDrawn = false;
            windMotion = false;
            mr = item.Renderer as MeshRenderer;
            if (mr == null || mr.m_StaticBatched || !mr.HasNoPropertyBlocks || mr.MaskInteraction != SpriteMaskInteraction.None || SpriteMasking.HasActiveMasks)
                return false;
            if (item.Masked != null || item.Dots.HasValue || item.Setup.HasValue || item.CanvasDraw
                || item.ClipEnabled || item.MainTexture != 0 || item.Tint != DrawTint.None)
                return false;
            if (effectiveMat == null || !effectiveMat.enableInstancing) return false;
            if (!hasOverride && HasDisabledTagPass(effectiveMat, passTags)) return false;
            if (effectiveMat.shader == null || !effectiveMat.shader.SupportsInstancingFast()) return false;
            if (checkWindTrees && !SpeedTreeWindSystem.TryGetBatchWindKey(mr, out windAsset, out windDrawn, out windMotion))
                return false;
            if (s_ShadowmaskLight != null) return false;
            if (lightmaps && mr.realtimeLightmapIndex >= 0 && mr.realtimeLightmapIndex < 0xFFFE) return false;
            lightmapped = lightmaps && IsBakedLightmapped(mr);
            if (probes && !lightmapped)
            {
                var pu = mr.lightProbeUsage;
                if (pu == LightProbeUsage.CustomProvided || pu == LightProbeUsage.UseProxyVolume) return false;
                if (pu == LightProbeUsage.BlendProbes && hasBakedProbes) return false;
            }
            return true;
        }

        static readonly int s_TerrainPatchInstanceDataId = Shader.PropertyToID("_TerrainPatchInstanceData");

        static bool CanCoalesceStaticBatch(in DrawItem item, bool lightmaps, bool probes,
            bool hasBakedProbes, bool checkWindTrees, bool hasOverride, List<string> passTags,
            out MeshRenderer mr, out bool lightmapped, out SpeedTreeWindAsset windAsset, out bool windDrawn, out bool windMotion)
        {
            lightmapped = false;
            windAsset = null;
            windDrawn = false;
            windMotion = false;
            mr = item.Renderer as MeshRenderer;
            if (mr == null || !mr.m_StaticBatched || !mr.HasNoPropertyBlocks || mr.MaskInteraction != SpriteMaskInteraction.None || SpriteMasking.HasActiveMasks)
                return false;
            if (item.Masked != null || item.Dots.HasValue || item.Setup.HasValue || item.CanvasDraw
                || item.ClipEnabled || item.MainTexture != 0 || item.Tint != DrawTint.None)
                return false;
            if (!hasOverride && HasDisabledTagPass(item.Material, passTags)) return false;
            if (checkWindTrees && !SpeedTreeWindSystem.TryGetBatchWindKey(mr, out windAsset, out windDrawn, out windMotion))
                return false;
            if (s_ShadowmaskLight != null) return false;
            if (lightmaps && mr.realtimeLightmapIndex >= 0 && mr.realtimeLightmapIndex < 0xFFFE) return false;
            lightmapped = lightmaps && IsBakedLightmapped(mr);
            // If lightmapped without baked lightmap UVs (e.g. missing UV channel), each renderer
            // needs its own unity_LightmapST and cannot share one DrawIndexRange call.
            if (lightmapped && !mr.m_StaticBatchBakedLightmapST) return false;
            if (probes && !lightmapped)
            {
                var pu = mr.lightProbeUsage;
                if (pu == LightProbeUsage.CustomProvided || pu == LightProbeUsage.UseProxyVolume) return false;
                if (pu == LightProbeUsage.BlendProbes && hasBakedProbes) return false;
            }
            return true;
        }

        static bool IsInstancedTerrainPatch(in DrawItem item, Material effectiveMat, bool hasOverride, List<string> passTags,
            out TerrainRenderer tr, out Vector4 patchData)
        {
            patchData = default;
            tr = item.Renderer as TerrainRenderer;
            if (tr == null || !item.Setup.HasValue || item.Dots.HasValue || item.Masked != null
                || item.CanvasDraw || item.ClipEnabled || item.MainTexture != 0 || item.Tint != DrawTint.None
                || tr.MaskInteraction != SpriteMaskInteraction.None || SpriteMasking.HasActiveMasks)
                return false;
            var setup = item.Setup.Value;
            if (setup.Instances != 1 || setup.MeshInstance != 0 || setup.MeshInstanceCount != 1 || setup.Args != 0)
                return false;
            if (effectiveMat == null || effectiveMat.shader == null || !effectiveMat.shader.SupportsInstancingFast())
                return false;
            if (!hasOverride && HasDisabledTagPass(effectiveMat, passTags)) return false;
            if (item.Properties == null || !item.Properties.TryGetValue(s_TerrainPatchInstanceDataId, out var raw) || raw is not Vector4 tp)
                return false;
            patchData = tp;
            return true;
        }

        static void EmitRendererListStaticBatch(in DrawItem head, Material effectiveMat, ulong material, int pass,
            uint firstIndex, uint indexCount, long totalTris, long totalVerts,
            bool lightmaps, bool probes, bool proxyVolumes, bool checkReflectionProbes, bool checkWindTrees,
            int passes, bool profileDraw, bool srpBatcherSetPass, int srpPassIndex, ref DrawKeywordTracker keywords)
        {
            var renderer = head.Renderer;
            bool needLighting = lightmaps || probes || checkReflectionProbes || checkWindTrees || s_ShadowmaskLight != null;
            uint rlm = renderer.renderingLayerMask;
            bool needPool = needLighting || rlm != DefaultRenderingLayerMask;
            var pooled = needPool ? DrawPropertyPool.Begin() : default;
            try
            {
                Describe(head);
                s_DrawCount++;
                var properties = head.Properties;
                var typedProperties = head.TypedProperties;
                bool owned = false;
                uint targetBits = keywords.GlobalBits;
                if (needLighting)
                    properties = ApplyRendererLightingCore(renderer, head.Material, properties, ref typedProperties, ref owned, ref targetBits,
                        lightmaps, probes, proxyVolumes, srp: true, checkReflectionProbes, checkWindTrees);
                if (rlm != DefaultRenderingLayerMask)
                    properties = WithRenderingLayer(rlm, properties, ref owned, srp: true);
                keywords.Apply(targetBits);
                Unbound.Runtime.Profiling.RenderStats.NextDrawPasses(passes);
                Unbound.Runtime.Profiling.RenderStats.NextDrawGeometry(totalTris, totalVerts);
                if (srpBatcherSetPass)
                {
                    bool mirrored = renderer is MeshRenderer sbMr && sbMr.m_StaticBatchRoot == null ? false : IsMirrored(in head.Model);
                    Unbound.Runtime.Profiling.RenderStats.NextDrawSrpKey(ComputeSrpSetPassKey(effectiveMat, srpPassIndex, mirrored, drawMode: 0u));
                }
                GfxStream.DrawIndexRange(firstIndex, indexCount, 0);
                GfxStream.Draw(head.Mesh, head.Submesh, material, pass, head.Model, head.Color, head.MainTexture,
                    null, properties, flipWinding: false, tint: DrawTint.None, immutableProperties: !owned, typedProperties: typedProperties);
                if (profileDraw && passes > 0 && head.Material != null && head.Material.m_Handle == material)
                    head.Material.MarkProfilerDrawEmitted();
            }
            finally
            {
                if (needPool) pooled.Dispose();
            }
        }

        static void EmitRendererListInstancedBatch(in DrawItem head, Material effectiveMat, ulong material, int pass,
            ReadOnlySpan<Matrix4x4> models, ReadOnlySpan<Vector4> lightmapSts, ReadOnlySpan<Vector4> terrainPatchData,
            long totalTris, long totalVerts,
            bool lightmaps, bool probes, bool proxyVolumes, bool checkReflectionProbes, bool checkWindTrees,
            int passes, bool profileDraw, bool srpBatcherSetPass, int srpPassIndex, ref DrawKeywordTracker keywords,
            bool stillMotion = false)
        {
            using var pooled = DrawPropertyPool.Begin();
            Describe(head);
            s_DrawCount++;
            var properties = head.Properties;
            var typedProperties = head.TypedProperties;
            bool owned = false;
            uint targetBits = keywords.GlobalBits;
            var renderer = head.Renderer;
            if (lightmaps || probes || checkReflectionProbes || checkWindTrees || s_ShadowmaskLight != null)
                properties = ApplyRendererLightingCore(renderer, head.Material, properties, ref typedProperties, ref owned, ref targetBits,
                    lightmaps, probes, proxyVolumes, srp: true, checkReflectionProbes, checkWindTrees);
            uint rlm = renderer.renderingLayerMask;
            if (rlm != DefaultRenderingLayerMask)
                properties = WithRenderingLayer(rlm, properties, ref owned, srp: true);
            keywords.Apply(targetBits);
            Unbound.Runtime.Profiling.RenderStats.NextDrawPasses(passes);
            Unbound.Runtime.Profiling.RenderStats.NextDrawGeometry(totalTris, totalVerts);
            if (srpBatcherSetPass)
                Unbound.Runtime.Profiling.RenderStats.NextDrawSrpKey(ComputeSrpSetPassKey(effectiveMat, srpPassIndex, IsMirrored(in head.Model), drawMode: 1u));
            GfxStream.InstancedBatch(models, lightmapSts, ReadOnlySpan<Vector2>.Empty, terrainPatchData, stillMotion: stillMotion);
            GfxStream.Draw(head.Mesh, head.Submesh, material, pass, head.Model, head.Color, head.MainTexture,
                null, properties, flipWinding: false, tint: DrawTint.None, immutableProperties: !owned, typedProperties: typedProperties);
            if (profileDraw && passes > 0 && head.Material != null && head.Material.m_Handle == material)
                head.Material.MarkProfilerDrawEmitted();
        }

        /// <summary>A draw, with what the baked lighting gives its renderer (lightmap or light
        /// probes, <see cref="BakedLighting.Apply"/>): its keywords are on for the draw alone.</summary>
        static void EmitDraw(in DrawItem item, ulong material, int pass, bool lightmaps = true, bool probes = true,
            DrawPropertyBuffer extra = null, string extraKeyword = null, string extraKeyword2 = null, string extraKeyword3 = null,
            RenderDispatchContext dispatch = RenderDispatchContext.Unknown, bool srp = false, bool proxyVolumes = true,
            int passes = 1, bool profileDraw = true, bool reflectionProbes = true)
        {
            using var pooled = DrawPropertyPool.Begin();
            Describe(item);
            s_DrawCount++;
            s_DrawKeywords.Clear();
            var properties = item.Properties;
            var typedProperties = item.TypedProperties;
            bool owned = false;
            uint keywordBits = 0;
            var renderer = item.Renderer;
            bool checkProbes = reflectionProbes && ReflectionProbe.HasEnabledProbes;
            bool checkWindTrees = SpeedTreeWindSystem.HasWindTrees;
            if (renderer != null)
            {
                if (lightmaps || probes || checkProbes || checkWindTrees || renderer is TreeRenderer || s_ShadowmaskLight != null)
                    properties = ApplyRendererLightingCore(renderer, item.Material, properties, ref typedProperties, ref owned, ref keywordBits,
                        lightmaps, probes, proxyVolumes, srp, checkProbes, checkWindTrees);
            }
            else if (item.Lighting != null)
            {
                var lighting = item.Lighting;
                if (lightmaps && lighting.LightmapIndex >= 0)
                    properties = BakedLighting.ApplyLightmap(lighting.LightmapIndex, properties, ref owned, ref keywordBits);
                else if (probes && lighting.Probes == LightProbeUsage.BlendProbes)
                    properties = BakedLighting.ApplyProbes(lighting.Anchor != null ? lighting.Anchor.position : lighting.ProbePosition ?? item.Bounds.center, properties, ref owned);
                if (checkProbes && lighting.Reflections != ReflectionProbeUsage.Off)
                    properties = ReflectionProbe.Apply(item.Bounds, lighting.Reflections, properties, ref owned, srp);
            }
            var rlm = renderer != null ? renderer.renderingLayerMask : item.RenderingLayerMask;
            properties = WithRenderingLayer(rlm, properties, ref owned, srp);
            if (keywordBits != 0) BakedLighting.AppendKeywordBits(keywordBits, s_DrawKeywords);
            if (extraKeyword != null) s_DrawKeywords.Add(extraKeyword);
            if (extraKeyword2 != null) s_DrawKeywords.Add(extraKeyword2);
            if (extraKeyword3 != null) s_DrawKeywords.Add(extraKeyword3);
            for (int k = 0; k < s_DrawKeywords.Count; k++)
                if (!Shader.s_GlobalKeywords.Contains(s_DrawKeywords[k])) GfxStream.Keyword(s_DrawKeywords[k], true);
            var masked = item.Masked ?? renderer;
            bool allowSpriteMasks = dispatch != RenderDispatchContext.NoSpriteMasking;
            bool hasMaskInteraction = allowSpriteMasks && masked != null && masked.MaskInteraction != SpriteMaskInteraction.None;
            bool syncMasks = hasMaskInteraction || (allowSpriteMasks && !item.CanvasDraw && masked != null && SpriteMasking.NeedsSync(in item, masked, dispatch));
            var previousState = syncMasks ? SpriteMasking.Before(item, masked, dispatch) : null;
            if (item.Setup.HasValue) GfxStream.DrawSetup(item.Setup.Value);
            bool restoreCanvasClip = item.CanvasDraw && Shader.s_GlobalKeywords.Contains("UNITY_UI_CLIP_RECT");
            if (restoreCanvasClip) GfxStream.Keyword("UNITY_UI_CLIP_RECT", false);
            // (The pass count for the render counters, set just before each of the item's draws.)
            if (item.Dots.HasValue)
            {
                if ((typedProperties != null && typedProperties.Count > 0) || (extra != null && extra.Count > 0))
                {
                    var merged = DrawPropertyPool.EnsureMutable(properties, ref owned);
                    typedProperties?.CopyTo(merged);
                    extra?.CopyTo(merged);
                    properties = merged;
                }
                BatchCulling.Draw(item, item.Dots.Value, material, pass, properties, passes);
            }
            else
            {
                Unbound.Runtime.Profiling.RenderStats.NextDrawPasses(passes);
                Unbound.Runtime.Profiling.RenderStats.NextDrawGeometry(item.Triangles, item.Vertices);
                bool flipWinding = renderer is SkinnedMeshRenderer smr && smr.DrawFlipWinding(item.Model);
                GfxStream.Draw(item.Mesh, item.Submesh, material, pass, item.Model, item.Color, item.MainTexture,
                    item.ClipEnabled ? item.Clip : (Rect?)null, properties, flipWinding: flipWinding, tint: item.Tint,
                    typedProperties: typedProperties, extraProperties: extra);
            }
            if (profileDraw && passes > 0 && item.Material != null && item.Material.m_Handle == material) item.Material.MarkProfilerDrawEmitted();
            if (restoreCanvasClip) GfxStream.Keyword("UNITY_UI_CLIP_RECT", true);
            if (hasMaskInteraction) SpriteMasking.After(previousState);
            for (int k = 0; k < s_DrawKeywords.Count; k++)
                if (!Shader.s_GlobalKeywords.Contains(s_DrawKeywords[k])) GfxStream.Keyword(s_DrawKeywords[k], false);
        }

        static readonly int s_LightDataId = Shader.PropertyToID("unity_LightData");
        static readonly int s_LightIndicesId = Shader.PropertyToID("unity_LightIndices");
        /// <summary>The constants <see cref="PerObjectLights"/> sets.</summary>
        static readonly int[] s_PerObjectLightIds = { s_LightDataId, s_LightIndicesId };
        const int MaxPerObjectLights = 8;

        static readonly Dictionary<Renderer, Dictionary<int, object>> s_RendererPlainLights =
            new Dictionary<Renderer, Dictionary<int, object>>(ReferenceEqualityComparer.Instance);
        static readonly Dictionary<(Renderer Renderer, MaterialPropertyBlock Block), Dictionary<int, object>> s_RendererBaseLights =
            new Dictionary<(Renderer, MaterialPropertyBlock), Dictionary<int, object>>();
        static readonly Dictionary<(Renderer Renderer, Dictionary<int, object> Own, MaterialPropertyBlock Block), Dictionary<int, object>> s_RendererLights =
            new Dictionary<(Renderer, Dictionary<int, object>, MaterialPropertyBlock), Dictionary<int, object>>();
        static readonly Dictionary<(Dictionary<int, object> Own, Bounds Bounds, int Layer, int Offset, int Count), Dictionary<int, object>> s_QueuedLights =
            new Dictionary<(Dictionary<int, object>, Bounds, int, int, int), Dictionary<int, object>>();

        static readonly Dictionary<int, object> s_ZeroLightsUnlit = new Dictionary<int, object>(2)
        {
            [s_LightDataId] = new Vector4(0f, 0f, 0f, 0f),
            [s_LightIndicesId] = new[] { Vector4.zero, Vector4.zero },
        };
        static readonly Dictionary<int, object> s_ZeroLightsMainLit = new Dictionary<int, object>(2)
        {
            [s_LightDataId] = new Vector4(0f, 0f, 1f, 0f),
            [s_LightIndicesId] = new[] { Vector4.zero, Vector4.zero },
        };

        /// <summary>
        /// The per-object lights of a renderer list's draws, added to their properties: a
        /// renderer's at its bounds, a Graphics.DrawMesh draw's at the bounds it is culled by,
        /// never lightmapped. A draw's own block wins over them where it sets the same constants
        /// (unity_LightData zero in a block leaves a renderer and a Graphics.RenderMesh draw
        /// unlit: Unity 6000.0.71f1, tests/projects/urp light_data_block; URP's decals rely on it;
        /// unity_LightIndices, set with it, is taken to follow the same rule, unmeasured).
        /// The draws of one renderer or one call that share their block (and, queued, their
        /// bounds) share one answer.
        /// </summary>
        internal static void ApplyPerObjectLights(CullingData data, List<DrawItem> items, int mainLight, bool lightmaps)
        {
            var all = new int[items.Count];
            for (int i = 0; i < all.Length; i++) all[i] = i;
            ApplyPerObjectLights(data, items, all, mainLight, lightmaps);
        }

        /// <summary>The same for the draws at <paramref name="order"/>'s places, in that order.</summary>
        internal static void ApplyPerObjectLights(CullingData data, List<DrawItem> items, ReadOnlySpan<int> order, int mainLight, bool lightmaps) =>
            ApplyPerObjectLightsCore(data, items, order, mainLight, lightmaps, s_RendererPlainLights, s_RendererBaseLights, s_RendererLights, s_QueuedLights);

        static float MainLightWeightHoisted(int mainCullingMask, bool mainInLightmap, int layer, bool lightmapped) =>
            mainCullingMask != 0 && (mainCullingMask & (1 << layer)) != 0 && !(lightmapped && mainInLightmap) ? 1f : 0f;

        static void ApplyPerObjectLightsCore(CullingData data, List<DrawItem> items, ReadOnlySpan<int> order, int mainLight, bool lightmaps,
            Dictionary<Renderer, Dictionary<int, object>> rendererPlainLights,
            Dictionary<(Renderer Renderer, MaterialPropertyBlock Block), Dictionary<int, object>> rendererBaseLights,
            Dictionary<(Renderer Renderer, Dictionary<int, object> Own, MaterialPropertyBlock Block), Dictionary<int, object>> rendererLights,
            Dictionary<(Dictionary<int, object> Own, Bounds Bounds, int Layer, int Offset, int Count), Dictionary<int, object>> queuedLights)
        {
            if (order.Length == 0) return;
            rendererPlainLights.Clear();
            rendererBaseLights.Clear();
            rendererLights.Clear();
            queuedLights.Clear();
            try
            {
                bool measuredIndices = Compat.CullingIndexListsMeasured;
                int resolvedMain = Culling.ResolveMainLightIndex(data, mainLight);
                Light mainLightObj = resolvedMain >= 0 ? data.Lights[resolvedMain].light : null;
                int mainCullingMask = mainLightObj != null ? mainLightObj.cullingMask : 0;
                bool mainInLightmap = mainLightObj != null && InLightmap(mainLightObj);
                var span = CollectionsMarshal.AsSpan(items);
                for (int idx = 0; idx < order.Length; idx++)
                {
                    ref var item = ref span[order[idx]];
                    var r = item.Renderer;
                    if (r != null)
                    {
                        // The renderer's block is in the material it draws with (Renderer.DrawnMaterial).
                        var block = r.BlockOfDrawn(item.Material);
                        var own = item.Properties;
                        if (block == null && (own == null || own.Count == 0))
                        {
                            if (!rendererPlainLights.TryGetValue(r, out var plain))
                            {
                                bool lightmapped = lightmaps && r.lightmapIndex >= 0 && r.lightmapIndex < 0xFFFE;
                                int layer = r.m_GameObject.m_Layer;
                                float mainLit = MainLightWeightHoisted(mainCullingMask, mainInLightmap, layer, lightmapped);
                                if (measuredIndices && Culling.TryGetRendererLights(data, r, out int offset, out int count))
                                    plain = (lightmapped && data.HasSubtractiveLight)
                                        ? PerObjectLightsFromSliceFilteredFast(data, mainLit, offset, count, allowShared: true)
                                        : PerObjectLightsFromSliceFast(data, mainLit, offset, count, allowShared: true);
                                else
                                    plain = PerObjectLightsFast(data, r.BoundsFast, layer, lightmapped, mainLit,
                                        measuredIndices ? Culling.RendererLightOffset(data, r) : 0, allowShared: true);
                                rendererPlainLights[r] = plain;
                            }
                            item.Properties = plain;
                            continue;
                        }
                        var key = (r, own, block);
                        if (!rendererLights.TryGetValue(key, out var merged))
                        {
                            var baseKey = (r, block);
                            if (!rendererBaseLights.TryGetValue(baseKey, out var baseLights))
                            {
                                bool lightmapped = lightmaps && r.lightmapIndex >= 0 && r.lightmapIndex < 0xFFFE;
                                int layer = r.m_GameObject.m_Layer;
                                float mainLit = MainLightWeightHoisted(mainCullingMask, mainInLightmap, layer, lightmapped);
                                bool needMutable = block != null;
                                if (measuredIndices && Culling.TryGetRendererLights(data, r, out int offset, out int count))
                                    baseLights = (lightmapped && data.HasSubtractiveLight)
                                        ? PerObjectLightsFromSliceFilteredFast(data, mainLit, offset, count, allowShared: !needMutable)
                                        : PerObjectLightsFromSliceFast(data, mainLit, offset, count, allowShared: !needMutable);
                                else
                                    baseLights = PerObjectLightsFast(data, r.BoundsFast, layer, lightmapped, mainLit,
                                        measuredIndices ? Culling.RendererLightOffset(data, r) : 0, allowShared: !needMutable);
                                if (block != null)
                                    foreach (int id in s_PerObjectLightIds)
                                        if (block.m_Values.TryGetValue(id, out var value)) baseLights[id] = value;
                                rendererBaseLights[baseKey] = baseLights;
                            }
                            if (own == null || own.Count == 0)
                                merged = baseLights;
                            else
                            {
                                merged = DrawPropertyPool.Copy(baseLights);
                                foreach (var p in own) merged[p.Key] = p.Value;
                                if (block != null)
                                    foreach (int id in s_PerObjectLightIds)
                                        if (block.m_Values.TryGetValue(id, out var value)) merged[id] = value;
                            }
                            rendererLights[key] = merged;
                        }
                        item.Properties = merged;
                    }
                    else if (item.Lighting != null && !item.Dots.HasValue)
                    {
                        // (A BatchRendererGroup draw's lights are in its header.)
                        int qOffset = 0, qCount = 0;
                        bool hasSlice = measuredIndices && item.QueuedVisibleSlot > 0 && Culling.TryGetQueuedLights(data, item.QueuedVisibleSlot - 1, out qOffset, out qCount);
                        var key = (item.Properties, item.CullBounds, item.Layer, hasSlice ? qOffset : -1, hasSlice ? qCount : -1);
                        if (!queuedLights.TryGetValue(key, out var merged))
                        {
                            float mainLit = MainLightWeightHoisted(mainCullingMask, mainInLightmap, item.Layer, lightmapped: false);
                            bool hasOwn = item.Properties != null && item.Properties.Count > 0;
                            var perObject = hasSlice
                                ? PerObjectLightsFromSliceFast(data, mainLit, qOffset, qCount, allowShared: !hasOwn)
                                : PerObjectLightsFast(data, item.CullBounds, item.Layer, false, mainLit, 0, allowShared: !hasOwn);
                            merged = hasOwn ? OverOwnValues(perObject, item.Properties) : perObject;
                            queuedLights[key] = merged;
                        }
                        item.Properties = merged;
                    }
                }
            }
            finally
            {
                rendererPlainLights.Clear();
                rendererBaseLights.Clear();
                rendererLights.Clear();
                queuedLights.Clear();
            }
        }

        /// <summary>A draw's own (block) values written over its per-object lights.</summary>
        static Dictionary<int, object> OverOwnValues(Dictionary<int, object> perObject, Dictionary<int, object> own)
        {
            if (own != null)
                foreach (var p in own) perObject[p.Key] = p.Value;
            return perObject;
        }

        /// <summary>The per-object lights (unity_LightData, unity_LightIndices) of a renderer or a
        /// Graphics.DrawMesh draw with these world bounds on <paramref name="layer"/>: the visible
        /// lights whose culling mask has the layer, that reach the bounds and that the index map
        /// keeps, the most important first (<see cref="LightImportance"/>). unity_LightData.x holds
        /// the renderer's offset into the culling's per-object light index buffer when measured
        /// (tests/projects/cullindexlists), unity_LightData.y counts them all, unity_LightIndices
        /// holds the first 8 (measured: tests/projects/urp light-order.jsonl, ten lights give 10);
        /// unity_LightData.z: whether the main light lights it: there is one and its culling mask
        /// has the layer. A <paramref name="lightmapped"/> renderer (the list binds lightmaps) leaves
        /// out the lights <see cref="InLightmap"/> (the main light too).</summary>
        static readonly List<LightImportance.Candidate> s_LightCandidates = new List<LightImportance.Candidate>();

        internal static void CollectLightCandidates(CullingData data, Bounds bounds, int layer, bool lightmapped, List<LightImportance.Candidate> candidates)
        {
            var prepared = Culling.EnsurePreparedLights(data, out _);
            CollectLightCandidatesPrepared(prepared, in bounds, layer, lightmapped, candidates);
        }

        internal static void CollectLightCandidatesPrepared(ReadOnlySpan<LightImportance.PreparedLight> prepared, in Bounds bounds, int layer, bool lightmapped, List<LightImportance.Candidate> candidates)
        {
            candidates.Clear();
            int layerBit = 1 << layer;
            var center = bounds.center;
            for (int i = 0; i < prepared.Length; i++)
            {
                ref readonly var p = ref prepared[i];
                if ((p.CullingMask & layerBit) == 0) continue;
                if (lightmapped && p.InLightmap) continue;
                if (!LightImportance.ReachesPrepared(in p, in bounds)) continue;
                candidates.Add(new LightImportance.Candidate(p.Index, LightImportance.ImportancePrepared(in p, center), candidates.Count));
            }
            LightImportance.Sort(candidates);
        }

        static float MainLightWeight(CullingData data, int layer, bool lightmapped, int mainLight)
        {
            int resolvedMain = Culling.ResolveMainLightIndex(data, mainLight);
            if (resolvedMain >= 0)
            {
                var main = data.Lights[resolvedMain].light;
                if (main != null && (main.cullingMask & (1 << layer)) != 0 && !(lightmapped && InLightmap(main))) return 1f;
            }
            return 0f;
        }

        static Dictionary<int, object> PerObjectLightsFromSliceFilteredFast(CullingData data, float mainLit, int offset, int count, bool allowShared)
        {
            Span<float> indices = stackalloc float[MaxPerObjectLights];
            var list = data.LightIndices;
            var inLm = data.LightInLightmap;
            int kept = 0;
            for (int k = 0; k < count; k++)
            {
                int idx = offset + k;
                if (inLm[idx] != 0) continue;
                if (kept < MaxPerObjectLights) indices[kept] = list[idx];
                kept++;
            }
            if (allowShared && kept == 0 && offset == 0)
                return mainLit != 0f ? s_ZeroLightsMainLit : s_ZeroLightsUnlit;
            var lights = DrawPropertyPool.Copy(null);
            lights[s_LightDataId] = DrawPropertyPool.Vector4Box(new Vector4(offset, kept, mainLit, 0f));
            lights[s_LightIndicesId] = DrawPropertyPool.Vector4Pair(
                new Vector4(indices[0], indices[1], indices[2], indices[3]),
                new Vector4(indices[4], indices[5], indices[6], indices[7]));
            return lights;
        }

        static Dictionary<int, object> PerObjectLightsFromSliceFast(CullingData data, float mainLit, int offset, int count, bool allowShared)
        {
            if (allowShared && count == 0 && offset == 0)
                return mainLit != 0f ? s_ZeroLightsMainLit : s_ZeroLightsUnlit;
            Span<float> indices = stackalloc float[MaxPerObjectLights];
            int copy = Math.Min(count, MaxPerObjectLights);
            var list = data.LightIndices;
            for (int k = 0; k < copy; k++) indices[k] = list[offset + k];
            var lights = DrawPropertyPool.Copy(null);
            lights[s_LightDataId] = DrawPropertyPool.Vector4Box(new Vector4(offset, count, mainLit, 0f));
            lights[s_LightIndicesId] = DrawPropertyPool.Vector4Pair(
                new Vector4(indices[0], indices[1], indices[2], indices[3]),
                new Vector4(indices[4], indices[5], indices[6], indices[7]));
            return lights;
        }

        internal static Dictionary<int, object> PerObjectLights(CullingData data, Bounds bounds, int layer, bool lightmapped, int mainLight, int lightOffset = 0) =>
            PerObjectLightsFast(data, bounds, layer, lightmapped, MainLightWeight(data, layer, lightmapped, mainLight), lightOffset, allowShared: false);

        static Dictionary<int, object> PerObjectLightsFast(CullingData data, Bounds bounds, int layer, bool lightmapped, float mainLit, int lightOffset, bool allowShared)
        {
            var candidates = s_LightCandidates;
            CollectLightCandidates(data, bounds, layer, lightmapped, candidates);
            Span<float> indices = stackalloc float[MaxPerObjectLights];
            int count = 0;
            for (int c = 0; c < candidates.Count; c++)
            {
                // The index map (the pipeline's) drops lights after the choice.
                int index = data.MapLightIndex(candidates[c].Index);
                if (index < 0) continue;
                if (count < MaxPerObjectLights) indices[count] = index;
                count++;
            }
            if (allowShared && count == 0 && lightOffset == 0)
                return mainLit != 0f ? s_ZeroLightsMainLit : s_ZeroLightsUnlit;
            var lights = DrawPropertyPool.Copy(null);
            lights[s_LightDataId] = DrawPropertyPool.Vector4Box(new Vector4(lightOffset, count, mainLit, 0f));
            lights[s_LightIndicesId] = DrawPropertyPool.Vector4Pair(
                new Vector4(indices[0], indices[1], indices[2], indices[3]),
                new Vector4(indices[4], indices[5], indices[6], indices[7]));
            return lights;
        }

        /// <summary>
        /// Whether a light's direct light is in the lightmaps, so lightmapped renderers get none
        /// of it at run time (unity_LightData.z 0 for the main light, left out of the per-object
        /// lights): a baked or mixed light of a Subtractive bake. Measured: tests/projects/urp
        /// per-object-constants.jsonl (Subtractive: the lightmapped renderers get neither the
        /// mixed sun nor the baked point light, the dynamic ones both; Shadowmask: every renderer
        /// gets both).
        /// </summary>
        internal static bool InLightmap(Light light)
        {
            if (light == null) return false;
            var baking = light.bakingOutput;
            return baking.isBaked && baking.lightmapBakeType != LightmapBakeType.Realtime
                && baking.mixedLightingMode == MixedLightingMode.Subtractive;
        }

        static NativeSortKey[] s_FallbackNativeSortKeys = new NativeSortKey[64];
        static NativeSortLevel[] s_FallbackNativeSortLevels = new NativeSortLevel[32];
        static DrawItem[] s_SortForCameraScratch = new DrawItem[64];

        /// <summary>A renderer list's order, as places in <paramref name="items"/>: delegates sorting
        /// to <c>unbound-world::draw_table</c>'s unified Rust sorter.</summary>
        internal static void SortRendererList(List<DrawItem> items, Span<int> order, SortingCriteria criteria)
        {
            if (criteria == SortingCriteria.None || order.Length <= 1) return;
            SortRendererListNative(items, order, criteria, null, isShadows: false, explicitPass: -1, overrideMaterial: null);
        }

        /// <summary>Coarse power-of-two distance bucket for <see cref="SortingCriteria.QuantizedFrontToBack"/>
        /// when paired with <see cref="SortingCriteria.OptimizeStateChanges"/>: keeps near objects ahead of
        /// far objects for early-Z while allowing identical material/mesh draws within the same depth band
        /// to batch consecutively.</summary>
        static int QuantizeOpaqueDistance(float d) =>
            float.IsNaN(d) ? int.MinValue : d <= 0f ? 0 : (BitConverter.SingleToInt32Bits(d) >> 25);

        static int ResolveSrpPassIndex(Material mat, int explicitPass, bool isShadows, CameraContext.RendererListScratch scratch)
        {
            if (mat == null) return -1;
            if (explicitPass >= 0) return explicitPass;
            var info = mat.shader?.PassInfo;
            if (info == null || !info.Found) return -1;
            if (isShadows) return info.ShadowCasterPass;
            if (scratch != null)
            {
                var m = MatchListPasses(info, scratch);
                return m.HasAny ? m.FirstPass : -1;
            }
            return -1;
        }

        /// <summary>Thin zero-allocation bridge packing <see cref="DrawItem"/> sort keys into scratch
        /// arrays and invoking the unified Rust sorter in <c>unbound-world::draw_table</c>.</summary>
        static void SortRendererListNative(List<DrawItem> items, Span<int> order, SortingCriteria criteria,
            CameraContext.RendererListScratch scratch, bool isShadows = false, int explicitPass = -1,
            Material overrideMaterial = null)
        {
            if (criteria == SortingCriteria.None || order.Length <= 1) return;
            if (!RenderWorldNative.HasNativeSort)
            {
                SortRendererListManagedFallback(items, order, criteria);
                return;
            }
            int n = order.Length;
            ref var kbuf = ref (scratch != null ? ref scratch.NativeSortKeys : ref s_FallbackNativeSortKeys);
            if (kbuf.Length < n) kbuf = new NativeSortKey[Math.Max(n, kbuf.Length * 2)];
            ref var lbuf = ref (scratch != null ? ref scratch.NativeSortLevels : ref s_FallbackNativeSortLevels);

            bool layer = (criteria & SortingCriteria.SortingLayer) != 0;
            bool queue = (criteria & SortingCriteria.RenderQueue) != 0;
            bool backToFront = (criteria & SortingCriteria.BackToFront) != 0;
            bool optimizeState = !backToFront && (criteria & SortingCriteria.OptimizeStateChanges) != 0;
            bool frontToBack = !backToFront && (criteria & SortingCriteria.QuantizedFrontToBack) != 0;
            bool priority = (criteria & SortingCriteria.RendererPriority) != 0;
            bool renderingMeasured = Compat.RenderingMeasured;

            var span = CollectionsMarshal.AsSpan(items);
            int levelCount = 0;
            Material lastMat = null;
            int lastShaderId = 0;
            ulong lastVariantKey = 0UL;

            for (int i = 0; i < n; i++)
            {
                int idx = order[i];
                ref readonly var it = ref span[idx];
                uint groupStart = 0u, groupLen = 0u;
                var groups = it.Groups;
                if (groups != null && groups.Length > 0)
                {
                    int gl = groups.Length;
                    if (levelCount + gl > lbuf.Length)
                        Array.Resize(ref lbuf, Math.Max(levelCount + gl, lbuf.Length * 2));
                    groupStart = (uint)levelCount;
                    groupLen = (uint)gl;
                    for (int g = 0; g < gl; g++)
                    {
                        ref readonly var lv = ref groups[g];
                        lbuf[levelCount++] = new NativeSortLevel
                        {
                            Id = lv.Id,
                            SortingLayer = lv.SortingLayer,
                            SortingOrder = lv.SortingOrder,
                            Distance = lv.Distance,
                        };
                    }
                }

                uint shaderIdKey = 0u;
                ulong variantKey = 0UL;
                ulong stateMat = 0UL;
                ulong highKey = layer
                    ? (((ulong)((uint)it.SortingLayer ^ 0x80000000u) << 32) | ((uint)it.SortingOrder ^ 0x80000000u))
                    : 0UL;
                ulong queueDist = queue ? ((ulong)((uint)it.Queue ^ 0x80000000u) << 32) : 0UL;
                ulong meshHandle = 0UL;
                uint submeshOrStart = 0u;
                if (optimizeState)
                {
                    if (frontToBack && !isShadows)
                        queueDist |= (uint)QuantizeOpaqueDistance(it.Distance) ^ 0x80000000u;
                    var effMat = overrideMaterial ?? it.Material;
                    int shaderId = 0;
                    if (ReferenceEquals(effMat, lastMat))
                    {
                        shaderId = lastShaderId;
                        variantKey = lastVariantKey;
                    }
                    else
                    {
                        lastMat = effMat;
                        if (effMat != null)
                        {
                            variantKey = scratch != null
                                ? effMat.SrpVariantKeyForPass(ResolveSrpPassIndex(effMat, explicitPass, isShadows, scratch), out shaderId)
                                : effMat.SrpVariantKey(out shaderId);
                        }
                        else
                        {
                            variantKey = 0UL;
                        }
                        lastShaderId = shaderId;
                        lastVariantKey = variantKey;
                    }
                    shaderIdKey = (uint)shaderId ^ 0x80000000u;
                    int rawLm = (!isShadows && it.Renderer != null) ? it.Renderer.lightmapIndex : -1;
                    int lm = (rawLm >= 0 && rawLm < 0xFFFE) ? rawLm : -1;
                    uint modeBit = it.Dots.HasValue ? 2u : 0u;
                    bool mirrored = (scratch != null && (it.Dots.HasValue || (it.StaticBatchIndexCount > 0 && it.Renderer is MeshRenderer sbMr && sbMr.m_StaticBatchRoot == null)))
                        ? false : IsMirrored(in it.Model);
                    uint stateBits = (mirrored ? 1u : 0u) | modeBit | ((uint)(ushort)(lm + 1) << 2);
                    int matId = it.Material != null ? it.Material.GetInstanceID() : 0;
                    stateMat = ((ulong)stateBits << 32) | ((uint)matId ^ 0x80000000u);
                    meshHandle = it.Mesh;
                    submeshOrStart = it.StaticBatchIndexCount > 0 ? it.StaticBatchIndexStart : (uint)it.Submesh;
                }

                kbuf[i] = new NativeSortKey
                {
                    HighKey = highKey,
                    QueueDist = queueDist,
                    VariantKey = variantKey,
                    StateMat = stateMat,
                    Mesh = meshHandle,
                    Sequence = it.Sequence,
                    ShaderId = shaderIdKey,
                    SubmeshOrIndexStart = submeshOrStart,
                    Index = idx,
                    SortingLayer = it.SortingLayer,
                    SortingOrder = it.SortingOrder,
                    Queue = it.Queue,
                    RendererPriority = priority
                        ? (it.Renderer != null ? it.Renderer.rendererPriority : (renderingMeasured ? it.RendererPriority : 0))
                        : 0,
                    Distance = it.Distance,
                    GroupLevelStart = groupStart,
                    GroupLevelCount = (ushort)groupLen,
                };
            }

            RenderWorldNative.DrawTableSortKeys(kbuf.AsSpan(0, n), lbuf.AsSpan(0, levelCount), (uint)criteria);
            for (int i = 0; i < n; i++) order[i] = kbuf[i].Index;
        }

        static void SortRendererListManagedFallback(List<DrawItem> items, Span<int> order, SortingCriteria criteria)
        {
            var arr = order.ToArray();
            Array.Sort(arr, (a, b) => CompareForList(items[a], items[b], criteria));
            arr.CopyTo(order);
        }

        /// <summary>A renderer list's comparison of two draws for its sorting criteria.</summary>
        internal static int CompareForList(in DrawItem a, in DrawItem b, SortingCriteria criteria)
        {
            bool layer = (criteria & SortingCriteria.SortingLayer) != 0;
            bool queue = (criteria & SortingCriteria.RenderQueue) != 0;
            bool backToFront = (criteria & SortingCriteria.BackToFront) != 0;
            // Renderer priority (lower first) only where the list asks for it: the built-in
            // pipeline ignores it (measured: tests/projects/builtinrp sort_priority_*).
            bool priority = (criteria & SortingCriteria.RendererPriority) != 0;
            if (backToFront && layer && queue && !priority) return CompareTransparent(a, b);
            int c;
            if (layer)
            {
                c = a.SortingLayer.CompareTo(b.SortingLayer);
                if (c != 0) return c;
                c = a.SortingOrder.CompareTo(b.SortingOrder);
                if (c != 0) return c;
            }
            if (priority)
            {
                int pa = a.Renderer != null ? a.Renderer.rendererPriority : (Compat.RenderingMeasured ? a.RendererPriority : 0);
                int pb = b.Renderer != null ? b.Renderer.rendererPriority : (Compat.RenderingMeasured ? b.RendererPriority : 0);
                c = pa.CompareTo(pb);
                if (c != 0) return c;
            }
            if (queue)
            {
                c = a.Queue.CompareTo(b.Queue);
                if (c != 0) return c;
            }
            if (backToFront)
            {
                c = b.Distance.CompareTo(a.Distance);
                if (c != 0) return c;
            }
            else if ((criteria & SortingCriteria.OptimizeStateChanges) != 0)
            {
                if ((criteria & SortingCriteria.QuantizedFrontToBack) != 0)
                {
                    c = QuantizeOpaqueDistance(a.Distance).CompareTo(QuantizeOpaqueDistance(b.Distance));
                    if (c != 0) return c;
                }
                int shA = 0, shB = 0;
                ulong vkA = a.Material != null ? a.Material.SrpVariantKey(out shA) : 0UL;
                ulong vkB = b.Material != null ? b.Material.SrpVariantKey(out shB) : 0UL;
                c = shA.CompareTo(shB);
                if (c != 0) return c;
                c = vkA.CompareTo(vkB);
                if (c != 0) return c;
                int rawLmA = a.Renderer != null ? a.Renderer.lightmapIndex : -1;
                int rawLmB = b.Renderer != null ? b.Renderer.lightmapIndex : -1;
                int lmA = (rawLmA >= 0 && rawLmA < 0xFFFE) ? rawLmA : -1;
                int lmB = (rawLmB >= 0 && rawLmB < 0xFFFE) ? rawLmB : -1;
                uint sbA = (IsMirrored(in a.Model) ? 1u : 0u) | (a.Dots.HasValue ? 2u : 0u) | ((uint)(ushort)(lmA + 1) << 2);
                uint sbB = (IsMirrored(in b.Model) ? 1u : 0u) | (b.Dots.HasValue ? 2u : 0u) | ((uint)(ushort)(lmB + 1) << 2);
                c = sbA.CompareTo(sbB);
                if (c != 0) return c;
                int matA = a.Material != null ? a.Material.GetInstanceID() : 0;
                int matB = b.Material != null ? b.Material.GetInstanceID() : 0;
                c = matA.CompareTo(matB);
                if (c != 0) return c;
                c = a.Mesh.CompareTo(b.Mesh);
                if (c != 0) return c;
                uint subA = a.StaticBatchIndexCount > 0 ? a.StaticBatchIndexStart : (uint)a.Submesh;
                uint subB = b.StaticBatchIndexCount > 0 ? b.StaticBatchIndexStart : (uint)b.Submesh;
                c = subA.CompareTo(subB);
                if (c != 0) return c;
            }
            else if ((criteria & SortingCriteria.QuantizedFrontToBack) != 0)
            {
                c = a.Distance.CompareTo(b.Distance);
                if (c != 0) return c;
            }
            return a.Sequence.CompareTo(b.Sequence);
        }

        /// <summary>Culling-group callbacks can change renderer visibility. Read the camera and
        /// renderers afterwards, notify newly visible renderers, then send OnWillRenderObject
        /// before gathering draws (measured: tests/projects/cullinggroup).</summary>
        internal static CameraContext CullCamera(Camera camera, CameraContext reuse = null)
        {
            Destruction.ImmediateForbiddenDepth++;
            try { return CullCameraCore(camera, reuse); }
            finally { Destruction.ImmediateForbiddenDepth--; }
        }

        static NativeBuiltinCullParams BuildBuiltinCullParams(CameraContext context, int mask, int frameCount, bool markVisible, bool includeUntrusted)
        {
            var np = new NativeBuiltinCullParams
            {
                VpMatrix = context.Projection * context.View,
                CullingMask = (uint)mask,
                CamPos = context.Position,
                CamForward = context.Forward,
                LayerCullSpherical = context.LayerCullSpherical ? 1 : 0,
                RenderingMeasured = Compat.RenderingMeasured ? 1 : 0,
                Lod = NativeLodParams.From(context.Camera != null, in context.LodParams),
                FrameCount = frameCount,
                MarkVisible = markVisible ? 1 : 0,
                IncludeUntrusted = includeUntrusted ? 1 : 0,
                TransformMeasured = Compat.TransformLocalPoseMatrixMeasured ? 1 : 0,
                BoundsMeasured = Compat.BoundsTransformMeasured ? 1 : 0,
                ForceBruteForce = 0,
                SceneCullingMask = context.Camera != null ? context.Camera.EffectiveSceneCullingMask : SceneConstants.GameViewObjects,
            };
            var dists = context.LayerCullDistanceSpan;
            bool anyDist = false;
            int n = Math.Min(32, dists.Length);
            for (int i = 0; i < n; i++)
            {
                float d = dists[i];
                np.LayerDistances[i] = d;
                if (d != 0f) anyDist = true;
            }
            np.HasLayerDistances = anyDist ? 1 : 0;
            return np;
        }

        static CameraContext CullCameraCore(Camera camera, CameraContext reuse)
        {
            if (Compat.TerrainAutoConnectMeasured && !camera.m_EnvironmentCapture) Terrain.ConnectTiles();
            CullingGroup.EvaluateForCamera(camera);
            CameraContext context;
            if (reuse != null) { FillContext(reuse, camera); context = reuse; }
            else context = ContextOf(camera);
            SpriteMasking.Begin(camera, context);
            int mask = context.CullingMask;
            if (RenderRegistry.Renderers.EnsureNativeSynced())
            {
                int frameCount = Time.frameCount;
                RenderWorldNative.SyncDynamicRenderers((uint)mask, useCullingBounds: true, prepare: true);
                var np = BuildBuiltinCullParams(context, mask, frameCount, markVisible: true, includeUntrusted: false);
                var counts = RenderWorldNative.CullCameraBuiltin(in np, out var visBuf, out var newVisBuf);
                int visCount = (int)counts.VisibleCount;
                for (int i = 0; i < visCount; i++)
                {
                    var r = RenderRegistry.Renderers.SlotAt((int)(visBuf[i] & RenderWorldNative.SlotMask));
                    if (r) r.m_RenderedFrame = frameCount;
                }
                int newCount = (int)counts.NewlyVisibleCount;
                if (newCount > 0)
                {
                    var snap = RenderWorldNative.RentRendererList();
                    try
                    {
                        for (int i = 0; i < newCount; i++)
                        {
                            var r = RenderRegistry.Renderers.SlotAt((int)newVisBuf[i]);
                            if (r) snap.Add(r);
                        }
                        for (int i = 0; i < snap.Count; i++)
                        {
                            var r = snap[i];
                            if (r) r.DeliverVisibleFromNative(frameCount);
                        }
                    }
                    finally
                    {
                        RenderWorldNative.ReturnRendererList(snap);
                    }
                }
            }
            else
            {
                var culling = Culler.ForContext(context);
                ulong camSceneMask = camera != null ? camera.EffectiveSceneCullingMask : SceneConstants.GameViewObjects;
                foreach (var renderer in RenderRegistry.Renderers)
                {
                    if (!renderer || renderer.forceRenderingOff) continue;
                    if ((renderer.m_GameObject.EffectiveSceneCullingMask & camSceneMask) == 0UL) continue;
                    if ((mask & (1 << renderer.m_GameObject.m_Layer)) == 0) continue;
                    if (!LODGroup.Drawn(renderer, in context.LodParams)) continue;
                    if (renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly) continue;
                    if (culling.Sees(renderer)) renderer.MarkRendered();
                }
            }
            Renderer.SendWillRenderObject(context.Projection * context.View, mask);
            return context;
        }

        static readonly List<SkinnedMeshRenderer> s_BuiltinSkinBatch = new List<SkinnedMeshRenderer>();

        static void FlushBuiltinSkinBatch()
        {
            try
            {
                if (s_BuiltinSkinBatch.Count >= 2)
                    SkinnedMeshRenderer.SkinBatch(CollectionsMarshal.AsSpan(s_BuiltinSkinBatch));
            }
            finally
            {
                s_BuiltinSkinBatch.Clear();
            }
        }

        internal static void CollectCameraItems(CameraContext context)
        {
            using var suspendFilter = SuspendListFilter();
            s_Items.Clear();
            int mask = context.CullingMask;
            s_Visible.Clear();
            context.BuiltinVisibleCount = -1;
            bool skipParticles = EditModeView.IsRenderingEditorCamera(context.Camera) && !EditModeView.ShowParticles;
            if (RenderRegistry.Renderers.EnsureNativeSynced())
            {
                RenderWorldNative.SyncDynamicRenderers((uint)mask, useCullingBounds: true, prepare: true);
                var np = BuildBuiltinCullParams(context, mask, Time.frameCount, markVisible: false, includeUntrusted: true);
                var counts = RenderWorldNative.CullCameraBuiltin(in np, out var visBuf, out _);
                int visCount = (int)counts.VisibleCount;
                if (context.BuiltinVisibleSlots == null || context.BuiltinVisibleSlots.Length < visCount)
                    context.BuiltinVisibleSlots = new uint[Math.Max(visCount, 64)];
                if (visCount > 0)
                    visBuf.AsSpan(0, visCount).CopyTo(context.BuiltinVisibleSlots);
                context.BuiltinVisibleCount = visCount;
                context.BuiltinVisibleLayoutEpoch = RenderRegistry.Renderers.SlotLayoutEpoch;
                bool skippedAnyParticle = false;
                if (!skipParticles)
                    ParticleSystemRenderer.PrepareBatchNative(context, visBuf, visCount);
                if (SkinningNative.HasBatch && visCount >= 2)
                {
                    s_BuiltinSkinBatch.Clear();
                    for (int i = 0; i < visCount; i++)
                    {
                        var r = RenderRegistry.Renderers.SlotAt((int)(visBuf[i] & RenderWorldNative.SlotMask));
                        if (r is SkinnedMeshRenderer smr && !smr.m_Destroyed && smr.NeedsSkinForCurrentPass)
                            s_BuiltinSkinBatch.Add(smr);
                    }
                    FlushBuiltinSkinBatch();
                }
                for (int i = 0; i < visCount; i++)
                {
                    uint entry = visBuf[i];
                    var renderer = RenderRegistry.Renderers.SlotAt((int)(entry & RenderWorldNative.SlotMask));
                    if (!renderer) continue;
                    if (skipParticles && renderer is ParticleSystemRenderer)
                    {
                        skippedAnyParticle = true;
                        continue;
                    }
                    bool inView = (entry & RenderWorldNative.BuiltinInViewBit) != 0;
                    try
                    {
                        if (inView) Sprite.RetainVisibleGeometry(renderer);
                        renderer.CollectDraws(context, s_Items);
                        s_Visible.Add(renderer);
                    }
                    catch (Exception e)
                    {
                        Debug.LogException(e, renderer);
                    }
                }
                if (skippedAnyParticle)
                    context.BuiltinVisibleCount = -1;
                return;
            }
            var culling = Culler.ForContext(context);
            ulong camSceneMask = context.Camera != null ? context.Camera.EffectiveSceneCullingMask : SceneConstants.GameViewObjects;
            foreach (var renderer in RenderRegistry.Renderers)
            {
                if (!renderer || renderer.forceRenderingOff) continue;
                if (skipParticles && renderer is ParticleSystemRenderer) continue;
                var go = renderer.m_GameObject;
                if ((go.EffectiveSceneCullingMask & camSceneMask) == 0UL) continue;
                if ((mask & (1 << go.m_Layer)) == 0) continue;
                if (!LODGroup.Drawn(renderer, in context.LodParams)) continue;
                // Culled renderers are not visible (isVisible, OnBecameVisible during the
                // camera's culling: measured, tests/projects/messages); ShadowsOnly ones are
                // only shadow casters. Renderers whose bounds Unbound only approximates are
                // drawn anyway (the draw of an off-screen one shows nothing).
                bool inView = culling.Sees(renderer);
                if (renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly) continue;
                if (!inView && Culler.TrustsBounds(renderer)) continue;
                try
                {
                    if (inView) Sprite.RetainVisibleGeometry(renderer);
                    renderer.CollectDraws(context, s_Items);
                    s_Visible.Add(renderer);
                }
                catch (Exception e)
                {
                    Debug.LogException(e, renderer);
                }
            }
        }

        internal static List<DrawItem> CollectedItemsForTests => s_Items;

        /// <summary>
        /// Renders a camera with the built-in forward pipeline, as Unity orders it: OnPreCull, culling,
        /// OnPreRender, the clear, command buffers at each camera event around the opaque and the
        /// transparent draws, OnPostRender, OnRenderObject, then the image effects (OnRenderImage) and
        /// the last events. Used each frame and by Camera.Render.
        /// </summary>
        internal static void RenderCamera(Camera camera, bool automatic = false, bool restoreActive = true)
        {
            Destruction.ImmediateForbiddenDepth++;
            try { RenderCameraCore(camera, automatic, restoreActive); }
            finally { Destruction.ImmediateForbiddenDepth--; }
        }

        /// <summary>Monotonically increasing counter bumped on each <see cref="RenderCameraCore"/>
        /// invocation so per-camera render passes (e.g. shadow caster + main draw collection) can
        /// safely reuse immutable frame geometry without risking staleness across repeated
        /// <see cref="Camera.Render"/> calls in the same frame.</summary>
        internal static long s_CameraRenderEpoch;

        static void RenderCameraCore(Camera camera, bool automatic, bool restoreActive)
        {
            Unbound.Runtime.Profiling.RenderStats.BeginRender();
            using var temporaries = new CameraTemporaries();
            var previousCamera = Camera.current;
            var previousActive = RenderTexture.SaveActive();
            var previousStandIn = RenderTexture.ScreenStandIn;
            var previousProjection = Immediate.Projection;
            var previousModelView = Immediate.ModelView;
            Camera.Internal_SetCurrent(camera);
            camera.UpdateVelocity();
            RenderTexture screenStandIn = null;
            uint displayFlag = 0;
            bool previousDisplayFlag = false;
            bool scriptSrgbWrite = GL.sRGBWrite;
            ulong prevCamLightMask = LightingGlobals.ActiveSceneCullingMask;
            bool swappedCamLightMask = false;
            if (!s_PinLightingSceneMask && camera != null)
            {
                ulong camLightMask = camera.EffectiveSceneCullingMask;
                if (camLightMask != prevCamLightMask)
                {
                    LightingGlobals.ActiveSceneCullingMask = camLightMask;
                    EmitLightingGlobals();
                    swappedCamLightMask = true;
                }
            }
            // The engine's own capture of the sky is not a camera the game renders: scripts get
            // no messages or events for it.
            bool messages = !camera.m_EnvironmentCapture;
            try
            {
                // From the camera's first callback to its last.
                BeginCameraRendering();
                GfxStream.SyncDefaultRenderingLayer();
                // The camera's own message first, then the static event (measured:
                // tests/projects/cullinggroup; also before and after rendering).
                if (messages)
                {
                    SendToCamera(camera, m => m.OnPreCull);
                    Camera.onPreCull?.Invoke(camera);
                    // Visibility callbacks see this camera but keep the GL matrices set in pre-cull.
                    if (Compat.CameraSetupCurrentMeasured) Camera.Internal_SetCurrent(camera);
                }
                if (!camera.m_EnvironmentCapture && camera.cullingMask != 0)
                    StaticBatchingUtility.CombineSceneStaticIfNeeded();
                using var contextScope = RentContext();
                var context = CullCamera(camera, contextScope.Context);
                CollectCameraItems(context);
                CollectProjectorDraws(context, s_Visible, s_Items);
                foreach (var source in Sources)
                {
                    try { source.CollectCameraDraws(context, s_Items); }
                    catch (Exception e) { Debug.LogException(e); }
                }
                CollectQueued(context, s_Items);
                ReplaceShaders(camera, s_Items);
                var path = camera.actualRenderingPath;
                bool deferred = path == RenderingPath.DeferredShading;
                bool vertexLit = path == RenderingPath.VertexLit;
                if (vertexLit) VertexLitShaders(s_Items);
                SortForCamera(s_Items, camera.opaqueSortMode);
                ForwardLights.BeginCamera(camera);
                s_CameraView = context.View;
                if (messages)
                {
                    bool preRenderRan = SendToCamera(camera, m => m.OnPreRender);
                    var onPreRender = Camera.onPreRender;
                    if (onPreRender != null)
                    {
                        onPreRender.Invoke(camera);
                        preRenderRan = true;
                    }
                    if (preRenderRan) s_CameraRenderEpoch++;
                    // A camera's render, not the engine's own captures of the environment.
                    Unbound.Runtime.NativePlugins.QueryStereoOverride(3);
                }

                // Image effects render the scene into a temporary, then each effect into the next;
                // [ImageEffectOpaque] ones run on it after the opaque objects.
                bool allowImageEffects = !EditModeView.IsRenderingEditorCamera(camera)
                    || (EditModeView.ShowPostProcessing && EditModeView.ShadingMode != 1);
                var effects = allowImageEffects ? ImageEffects(camera, false) : s_EmptyImageEffects;
                var opaqueEffects = allowImageEffects ? ImageEffects(camera, true) : s_EmptyImageEffects;
                // Target buffers set from script stand for the target texture (several colors:
                // bound after the camera's setup).
                var buffers = camera.targetTexture == null ? camera.TargetBufferHandles() : null;
                var cameraTarget = camera.targetTexture ?? camera.BufferTarget;
                bool screenCamera = cameraTarget == null && buffers == null;
                // The built-in screen camera configures its display encoding while leaving the
                // script's GL.sRGBWrite value alone (tests/projects/textureformats).
                if (screenCamera && Compat.RenderingMeasured &&
                    SystemInfo.graphicsDeviceType == GraphicsDeviceType.OpenGLCore)
                {
                    displayFlag = QualitySettings.activeColorSpace == ColorSpace.Linear
                        ? GfxStream.CameraNoSrgbWrite : GfxStream.CameraGammaFramebufferSrgb;
                    scriptSrgbWrite = GL.sRGBWrite;
                    previousDisplayFlag = GfxStream.SetGlFlag(displayFlag, false);
                }
                var displayViewport = screenCamera ? ScreenDisplayViewport(camera) : context.Viewport;
                context.Viewport = displayViewport;
                int cameraPixelWidth = displayFlag != 0 ? (int)displayViewport.width : camera.scaledPixelWidth;
                int cameraPixelHeight = displayFlag != 0 ? (int)displayViewport.height : camera.scaledPixelHeight;
                if (screenCamera && ScalableBufferManager.Scaling && camera.allowDynamicResolution)
                    Unbound.Runtime.Stubs.Ignored("Camera.allowDynamicResolution", "a camera drawing to the screen renders at full size while ScalableBufferManager scales (unmeasured)");
                // Measured in cameramsaa: an explicit target supplies its samples, including HDR
                // float targets. Quality AA belongs to the screen or to the camera's HDR
                // intermediate when converting into an LDR target. Buffer bindings bypass that
                // intermediate. This also explains graphics' quality-AA single-sample LDR target.
                bool effectiveHdr = EffectiveAllowHDR(camera);
                bool hdrIntermediate = buffers == null && effectiveHdr &&
                    (cameraTarget == null || !GraphicsFormatUtility.IsHDRFormat(cameraTarget.graphicsFormat));
                bool qualitySamples = buffers == null && (cameraTarget == null || hdrIntermediate);
                int cameraSamples = qualitySamples
                    ? (camera.allowMSAA ? Math.Max(1, QualitySettings.antiAliasing) : 1)
                    : cameraTarget?.antiAliasing ?? 1;
                // A screen camera whose command buffers may read or draw into CameraTarget draws
                // into a texture that stands for the screen, copied onto the screen at the end: a
                // Blit from CameraTarget copies the camera's image (measured: tests/projects/rtdepth
                // target.screen.*). Only full-screen cameras that clear their color take it;
                // image effects keep their null destination.
                if (cameraTarget == null && buffers == null && !deferred && !camera.forceIntoRenderTexture && camera.commandBufferCount > 0
                    && effects.Count == 0 && opaqueEffects.Count == 0 && camera.rect == new Rect(0f, 0f, 1f, 1f)
                    && camera.clearFlags is CameraClearFlags.Skybox or CameraClearFlags.SolidColor)
                {
                    // Stored as the screen is, as native plugins drawing in its command buffers
                    // see it (tests/projects/nativegfx plugin.state.color0.screencamera).
                    screenStandIn = temporaries.Own(RenderTexture.GetTemporary(RenderTexture.TemporaryDescriptor(Math.Max(1, cameraPixelWidth),
                        Math.Max(1, cameraPixelHeight), 24, RenderTextureFormat.Default, RenderTextureReadWrite.Default, 1), screenOrder: true));
                    cameraTarget = screenStandIn;
                    RenderTexture.ScreenStandIn = screenStandIn;
                }
                RenderTexture sceneTarget = cameraTarget;
                var viewport = displayViewport;
                if (effects.Count > 0 || opaqueEffects.Count > 0)
                {
                    // Native keeps an explicit target's precision and encoding in the effect
                    // source. Only an HDR-to-LDR camera changes its format before the effects.
                    var format = hdrIntermediate ? RenderTextureFormat.DefaultHDR
                        : cameraTarget != null ? cameraTarget.format
                        : effectiveHdr ? RenderTextureFormat.DefaultHDR : RenderTextureFormat.Default;
                    var readWrite = hdrIntermediate ? RenderTextureReadWrite.Linear
                        : cameraTarget != null ? (cameraTarget.sRGB ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear)
                        : RenderTextureReadWrite.Default;
                    sceneTarget = temporaries.Own(RenderTexture.GetTemporary(Math.Max(1, cameraPixelWidth), Math.Max(1, cameraPixelHeight), 24,
                        format, readWrite, cameraSamples));
                    viewport = new Rect(0, 0, sceneTarget.width, sceneTarget.height);
                }
                // Resolve the selected camera samples before image effects. Their temporary
                // texture must not replace an explicit target's sample policy with quality AA.
                RenderTexture msaaTarget = null, resolveTarget = sceneTarget;
                // A screen camera keeps its intermediate for the full-screen cameras after it
                // that keep the color (Depth only, Don't Clear): they render into it, with its
                // depth and samples, HDR when either camera is (measured in the Editor:
                // tests/projects/camerastack *.full.*). Any other drawing on the screen ends it.
                bool onScreen = sceneTarget == null && buffers == null;
                bool fullScreen = camera.rect == new Rect(0f, 0f, 1f, 1f);
                bool keepsColor = camera.clearFlags is CameraClearFlags.Depth or CameraClearFlags.Nothing;
                // Only the frame's own rendering stacks; Camera.Render() from a script keeps its
                // intermediate to itself, as a nested render must not end the outer camera's.
                var stack = JoinableScreenStack(automatic);
                bool joins = onScreen && fullScreen && keepsColor && !deferred && stack != null;
                // Where a Don't Clear camera's intermediate takes its depth: the camera's before it.
                ulong depthSource = stack != null ? TextureHandles.Of(stack) : 0;
                // A deferred camera takes its depth into the G-buffer's (below) before it ends it.
                bool deferredSeed = deferred && onScreen && fullScreen && camera.clearFlags == CameraClearFlags.Nothing;
                if (automatic && screenCamera && !joins && !deferredSeed) EndScreenStack();
                // The stack's first camera takes what any camera of the stack asks for.
                var needs = (Hdr: hdrIntermediate, Samples: cameraSamples);
                if (automatic && onScreen && fullScreen && !joins && !deferred && s_StackNeeds.TryGetValue(camera, out var group))
                    needs = (hdrIntermediate || group.Hdr,
                        s_SingleSampleStacks.Contains(camera) ? 1 : Math.Max(cameraSamples, group.Samples));
                if (joins && (!hdrIntermediate || GraphicsFormatUtility.IsHDRFormat(stack.graphicsFormat)))
                {
                    msaaTarget = stack;
                    sceneTarget = msaaTarget;
                    viewport = new Rect(0, 0, stack.width, stack.height);
                }
                else if (joins)
                {
                    msaaTarget = RenderTexture.GetTemporary(stack.width, stack.height, 24, RenderTextureFormat.DefaultHDR,
                        RenderTextureReadWrite.Linear, stack.antiAliasing);
                    if (camera.clearFlags == CameraClearFlags.Nothing) GfxStream.CopyDepth(depthSource, TextureHandles.Of(msaaTarget));
                    // A fallback: the plan makes a stack HDR when any of its cameras is, so this runs
                    // only when allowHDR changed since. The stack's own colors, not the 8-bit screen's.
                    bool wireframe = GL.wireframe;
                    if (wireframe) GfxStream.SetGlFlag(GfxStream.CameraWireframe, false);
                    Graphics.Blit(stack, msaaTarget);
                    if (wireframe) GfxStream.SetGlFlag(GfxStream.CameraWireframe, true);
                    EndScreenStack();
                    KeepScreenStack(msaaTarget);
                    sceneTarget = msaaTarget;
                    viewport = new Rect(0, 0, stack.width, stack.height);
                }
                else if (deferred)
                {
                    // Deferred: the intermediate (no MSAA, half float for an HDR camera, the
                    // default format for an LDR one) is copied to the target where the MSAA one
                    // is resolved.
                    // A partial screen camera's light buffer has its pixel size, as a forward
                    // intermediate has (measured: tests/projects/camerastack *.part.*.def.persp).
                    bool pixelSize = onScreen && !fullScreen;
                    int w = pixelSize ? Math.Max(1, cameraPixelWidth) : sceneTarget != null ? sceneTarget.ScaledWidth : Math.Max(1, Screen.width);
                    int h = pixelSize ? Math.Max(1, cameraPixelHeight) : sceneTarget != null ? sceneTarget.ScaledHeight : Math.Max(1, Screen.height);
                    msaaTarget = temporaries.Own(effectiveHdr
                        ? RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                        : RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.Default, RenderTextureReadWrite.Default));
                    sceneTarget = msaaTarget;
                    viewport = new Rect(0, 0, w, h);
                }
                else if (buffers == null
                    && ((needs.Hdr && (sceneTarget == null || !GraphicsFormatUtility.IsHDRFormat(sceneTarget.graphicsFormat)))
                        || (needs.Samples > 1 && (fullScreen || onScreen)
                            && (sceneTarget == null || sceneTarget.antiAliasing != needs.Samples))
                        || (camera.forceIntoRenderTexture && sceneTarget == null)))
                {
                    // Native renders HDR at the camera's pixel size, even for a partial rect,
                    // then stretches the resolve across an explicit target. Buffer bindings
                    // bypass this path. The intermediate is needed at one sample too: LDR
                    // blending would clamp each HDR layer before it reaches the next layer.
                    // A partial screen camera's samples too (its edges are antialiased in the Editor).
                    bool pixelSize = needs.Hdr || (onScreen && !fullScreen);
                    int w = pixelSize ? Math.Max(1, cameraPixelWidth) : sceneTarget != null ? sceneTarget.ScaledWidth : Math.Max(1, Screen.width);
                    int h = pixelSize ? Math.Max(1, cameraPixelHeight) : sceneTarget != null ? sceneTarget.ScaledHeight : Math.Max(1, Screen.height);
                    // The HDR intermediate can also reduce explicit target samples to one when
                    // quality AA or allowMSAA is off. Resolve before LDR quantization, including
                    // alpha; quantizing each sample first loses a byte at partial coverage.
                    var format = needs.Hdr ? RenderTextureFormat.DefaultHDR : sceneTarget != null ? sceneTarget.format : RenderTextureFormat.Default;
                    var readWrite = !needs.Hdr && (sceneTarget == null || sceneTarget.sRGB) ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear;
                    msaaTarget = RenderTexture.GetTemporary(w, h, 24, format, readWrite, needs.Samples);
                    // A full-screen one is the screen's stack (above) until another camera draws.
                    if (automatic && onScreen && fullScreen) KeepScreenStack(msaaTarget);
                    else temporaries.Own(msaaTarget);
                    sceneTarget = msaaTarget;
                    viewport = new Rect(0, 0, w, h);
                    // Don't Clear: a full-screen screen intermediate starts with the depth of the
                    // screen or of the stack before it; every other one starts with cleared depth,
                    // never a pooled temporary's (measured: a partial screen camera, and explicit
                    // full-rect HDR-to-byte targets, tests/projects/cameraexplicitdepth, whose
                    // resolve keeps the owned target's depth). Explicit targets with image effects
                    // follow the same rule unmeasured (docs/COMPATIBILITY_GAPS.md).
                    if (camera.clearFlags == CameraClearFlags.Nothing && onScreen && fullScreen)
                        GfxStream.CopyDepth(depthSource, TextureHandles.Of(msaaTarget));
                    else if (camera.clearFlags == CameraClearFlags.Nothing)
                    {
                        GfxStream.SetTarget(TextureHandles.Of(msaaTarget));
                        GfxStream.Viewport(viewport);
                        GfxStream.Clear((byte)(GfxStream.ClearDepth | GfxStream.ClearStencil), Color.black);
                    }
                }
                // With no color clear, Native seeds the HDR intermediate from the existing
                // explicit target before blending. A pooled temporary's old color is unrelated.
                if (!deferred && hdrIntermediate && sceneTarget != cameraTarget && cameraTarget != null
                    && camera.clearFlags is CameraClearFlags.Depth or CameraClearFlags.Nothing)
                    SeedFromTarget(cameraTarget, sceneTarget);
                // On the screen the intermediate starts as the screen under the camera's rect:
                // Depth only and Don't Clear keep the color earlier cameras drew there.
                else if (!deferred && msaaTarget != null && !joins && resolveTarget == null && keepsColor)
                    SeedFromScreen(msaaTarget, displayViewport, !fullScreen);
                int width = (int)viewport.width, height = (int)viewport.height;
                // The camera's textures, as the camera asks and as directional shadows need
                // (measured: tests/projects/builtinrp events.*): depth, then depth and normals.
                var mode = camera.depthTextureMode;
                bool motion = (mode & DepthTextureMode.MotionVectors) != 0;
                // Deferred shading takes its depth texture from the G-buffer and draws the shadows
                // after it; the Vertex Lit path has no shadows.
                if (!deferred && ((mode & (DepthTextureMode.Depth | DepthTextureMode.MotionVectors)) != 0 || (!vertexLit && NeedsShadowDepth(context))))
                    CameraDepth(context, width, height, camera);
                if ((mode & DepthTextureMode.DepthNormals) != 0) RenderDepthNormals(camera, context, width, height);
                if (!deferred && !vertexLit) RenderShadows(camera, context, width, height);
                ulong target = sceneTarget != null ? TextureHandles.Of(sceneTarget) : 0;
                RenderTexture.SetActiveQuietly(sceneTarget);
                camera.m_Rendering = true;
                camera.m_RenderingInto = sceneTarget;
                Immediate.Projection = context.Projection;
                Immediate.ModelView = context.View;
                SetupCamera(target, viewport, deferred ? CameraClearFlags.Nothing : camera.clearFlags, camera.backgroundColor, context.View, context.Projection, Camera.CubeFaceInvertFlag(camera, context.View), clipContext: context);
                if (buffers is { } b && sceneTarget == cameraTarget && (b.Colors.Length > 1 || b.Depth != 0))
                {
                    GfxStream.SetTargets(b.Colors, b.Depth);
                    GfxStream.Viewport(viewport);
                    if (camera.clearFlags is CameraClearFlags.Skybox or CameraClearFlags.SolidColor)
                        GfxStream.Clear((byte)(GfxStream.ClearColor | GfxStream.ClearDepth | GfxStream.ClearStencil),
                            QualitySettings.activeColorSpace == ColorSpace.Linear ? camera.backgroundColor.linear : camera.backgroundColor);
                    else if (camera.clearFlags == CameraClearFlags.Depth)
                        GfxStream.Clear((byte)(GfxStream.ClearDepth | GfxStream.ClearStencil), Color.black);
                }
                int transparent = 0;
                while (transparent < s_Items.Count && s_Items[transparent].Queue <= 2500) transparent++;
                int forwardOpaque = 0;
                bool ownTargetDepth = false;
                ulong depthAttachment = 0;
                if (deferred)
                {
                    // An LDR camera drawing into a target with a depth buffer draws its G-buffer
                    // with the target's own depth and stencil, as Unity's does; the passes sample
                    // a copy (measured: tests/projects/builtinfx deferredDontClear.*: an LDR
                    // camera that clears nothing finds the marks of the target's last render,
                    // whatever another camera renders into another target between). Unmeasured, the
                    // G-buffer's own depth instead: image effects (an intermediate of their own),
                    // target buffers set from script, a target depth without stencil (16-bit) or
                    // with samples (the G-buffer has one).
                    ownTargetDepth = !onScreen && buffers == null && effects.Count == 0 && opaqueEffects.Count == 0
                        && DrawsWithTargetDepth(effectiveHdr, cameraTarget, width, height);
                    var gbufferDepth = Temporary(new RenderTextureDescriptor(width, height, GraphicsFormat.None, GraphicsFormat.D24_UNorm_S8_UInt));
                    depthAttachment = TextureHandles.Of(ownTargetDepth ? cameraTarget : gbufferDepth);
                    // Don't Clear on the screen: the G-buffer's depth as an intermediate's (above),
                    // over a cleared stencil (a pooled buffer may hold another camera's G-buffer
                    // marks, which the lights test).
                    if (deferredSeed)
                    {
                        GfxStream.SetTarget(TextureHandles.Of(gbufferDepth));
                        GfxStream.Viewport(viewport);
                        GfxStream.Clear((byte)(GfxStream.ClearDepth | GfxStream.ClearStencil), Color.black);
                        GfxStream.CopyDepth(depthSource, TextureHandles.Of(gbufferDepth));
                    }
                    // Don't Clear: an HDR camera's G-buffer depth starts without marks (measured:
                    // tests/projects/builtinfx deferredDontClear.hdr), as does one without a target
                    // depth of its own; an LDR one keeps its target's.
                    else if (!ownTargetDepth && camera.clearFlags == CameraClearFlags.Nothing)
                    {
                        GfxStream.SetTarget(TextureHandles.Of(gbufferDepth));
                        GfxStream.Viewport(viewport);
                        GfxStream.Clear((byte)(GfxStream.ClearDepth | GfxStream.ClearStencil), Color.black);
                    }
                    if (deferredSeed && automatic) EndScreenStack();
                    // Depth only and Don't Clear: the light buffer starts as what is under the
                    // camera, as a forward intermediate does (measured on the screen: a perspective
                    // deferred camera in a stack, tests/projects/camerastack *.def.persp).
                    if (keepsColor) SeedLightBuffer(camera, onScreen, cameraTarget, sceneTarget, !fullScreen);
                    forwardOpaque = RenderDeferredOpaque(camera, context, sceneTarget, gbufferDepth, depthAttachment, viewport, transparent);
                }
                // The forward opaque objects (in deferred, those without a Deferred pass; their
                // events only when there are some).
                if (!deferred || forwardOpaque < transparent)
                {
                    RunEvent(camera, CameraEvent.BeforeForwardOpaque, sceneTarget);
                    if (!(!deferred && !vertexLit && context.BuiltinVisibleCount >= 0
                        && TryDrawBuiltinForwardRangeNative(camera, context, context.BuiltinVisibleSlots, context.BuiltinVisibleCount, int.MinValue, 2500, s_ScreenShadows)))
                    {
                        EmitItems(forwardOpaque, transparent, !deferred && !vertexLit
                            ? RenderDispatchContext.BuiltinForwardOpaque : RenderDispatchContext.Unknown);
                    }
                    RunEvent(camera, CameraEvent.AfterForwardOpaque, sceneTarget);
                }
                // The sky's events come with the sky alone (measured: none with a solid color or
                // without a skybox material).
                bool sky = camera.clearFlags == CameraClearFlags.Skybox && Skybox.Of(camera) != null;
                if (sky) RunEvent(camera, CameraEvent.BeforeSkybox, sceneTarget);
                if (sky) DrawSkybox(camera);
                CameraPlanes?.Invoke(camera, false);
                if (sky) RunEvent(camera, CameraEvent.AfterSkybox, sceneTarget);
                // Motion vectors after the sky, before the opaque image effects (measured).
                if (motion) RenderMotionVectors(camera, context, width, height, transparent, automatic);
                RunEvent(camera, CameraEvent.BeforeImageEffectsOpaque, sceneTarget);
                if (opaqueEffects.Count > 0) RunOpaqueImageEffects(opaqueEffects, sceneTarget, temporaries);
                RunEvent(camera, CameraEvent.AfterImageEffectsOpaque, sceneTarget);
                bool unjitterTransparent = !camera.useJitteredProjectionMatrixForTransparentRendering && !camera.m_CubeFaceCamera;
                Matrix4x4 transparentProj = unjitterTransparent ? camera.nonJitteredProjectionMatrix : context.Projection;
                bool swapTransparentProj = unjitterTransparent && transparentProj != context.Projection;
                uint transparentCamFlags = swapTransparentProj ? Camera.CubeFaceInvertFlag(camera, context.View) : 0u;
                if (swapTransparentProj)
                {
                    Immediate.Projection = transparentProj;
                    GfxStream.Camera(context.View, transparentProj, transparentCamFlags | GfxStream.CameraProperties,
                        context.HasClipPlanes ? context.NearClip : 0f, context.HasClipPlanes ? context.FarClip : 0f, context.HasClipPlanes);
                }
                try
                {
                    RunEvent(camera, CameraEvent.BeforeForwardAlpha, sceneTarget);
                    if (!(!deferred && !vertexLit && context.BuiltinVisibleCount >= 0
                        && TryDrawBuiltinForwardRangeNative(camera, context, context.BuiltinVisibleSlots, context.BuiltinVisibleCount, 2501, int.MaxValue, s_ScreenShadows)))
                    {
                        EmitItems(transparent, s_Items.Count);
                    }
                    CameraPlanes?.Invoke(camera, true);
                    RunEvent(camera, CameraEvent.AfterForwardAlpha, sceneTarget);
                }
                finally
                {
                    if (swapTransparentProj)
                    {
                        Immediate.Projection = context.Projection;
                        GfxStream.Camera(context.View, context.Projection, transparentCamFlags | GfxStream.CameraProperties,
                            context.HasClipPlanes ? context.NearClip : 0f, context.HasClipPlanes ? context.FarClip : 0f, context.HasClipPlanes);
                    }
                }
                // OnPostRender (the message, then Camera.onPostRender), the halos and lens flares
                // between their events, then OnRenderObject (measured: tests/projects/builtinrp
                // events.*.orderWithMessages, tests/projects/flares o.*).
                if (messages)
                {
                    Unbound.Runtime.NativePlugins.QueryStereoOverride(1);
                    SendToCamera(camera, m => m.OnPostRender);
                    Camera.onPostRender?.Invoke(camera);
                    Unbound.Runtime.NativePlugins.QueryStereoOverride(1);
                }
                RunEvent(camera, CameraEvent.BeforeHaloAndLensFlares, sceneTarget);
                if (!EditModeView.IsRenderingEditorCamera(camera) || EditModeView.ShowFlares)
                {
                    ulong haloTarget = sceneTarget != null ? TextureHandles.Of(sceneTarget) : 0;
                    if (GfxStream.Current.Color != haloTarget)
                    {
                        GfxStream.SetTarget(haloTarget);
                        GfxStream.Viewport(viewport);
                    }
                    Halos.Render(camera, context.View, context.Projection, viewport);
                }
                RunEvent(camera, CameraEvent.AfterHaloAndLensFlares, sceneTarget);
                if (messages) SendToAll(m => m.OnRenderObject);
                void ResolveIntermediate()
                {
                    if (msaaTarget == null) return;
                    // The resolve is the device's, not a draw: GL.wireframe leaves it alone.
                    bool wireframe = GL.wireframe;
                    if (wireframe) GfxStream.SetGlFlag(GfxStream.CameraWireframe, false);
                    bool partial = camera.rect != new Rect(0f, 0f, 1f, 1f);
                    // A full-screen camera can become partial in OnPostRender. Draw to the
                    // display so the earlier color outside the new viewport is preserved.
                    if (partial && displayFlag != 0 && screenStandIn != null && resolveTarget == screenStandIn)
                    {
                        RenderTexture.ScreenStandIn = null;
                        cameraTarget = resolveTarget = null;
                    }
                    // An explicit target takes the stretched resolve (above); on the screen a
                    // partial camera only covers its presentation rect (tests/projects/textureformats).
                    if (resolveTarget == null && partial)
                    {
                        var presentation = displayFlag != 0 ? ScreenDisplayViewport(camera) : displayViewport;
                        if (presentation.width > 0f && presentation.height > 0f)
                            Immediate.BlitInto(msaaTarget, null, presentation);
                    }
                    else
                        Graphics.Blit(msaaTarget, resolveTarget);
                    if (resolveTarget == null && fullScreen && (displayFlag == 0 || !partial))
                    {
                        // The full-screen resolve leaves the screen without depth: a later camera
                        // that draws on the screen itself sees none (measured, the Editor).
                        GfxStream.SetTarget(0);
                        GfxStream.Viewport(new Rect(0, 0, Math.Max(1, Screen.width), Math.Max(1, Screen.height)));
                        GfxStream.Clear((byte)(GfxStream.ClearDepth | GfxStream.ClearStencil), Color.black);
                        // What draws on the screen after this ends the stack.
                        if (msaaTarget == s_ScreenStack) MarkScreenStackResolved();
                    }
                    if (wireframe) GfxStream.SetGlFlag(GfxStream.CameraWireframe, true);
                    if (msaaTarget != s_ScreenStack) RenderTexture.ReleaseTemporary(msaaTarget);
                    sceneTarget = resolveTarget;
                    msaaTarget = null;
                }
                // Without image effects the late events still draw into the scene's MSAA buffer,
                // with its depth intact. Resolve only after those draws (resources commands probe).
                if (deferred || effects.Count > 0 || opaqueEffects.Count > 0) ResolveIntermediate();
                RunEvent(camera, CameraEvent.BeforeImageEffects, sceneTarget);
                if (effects.Count > 0) RunImageEffects(effects, sceneTarget, cameraTarget, hdrIntermediate, temporaries);
                else if (opaqueEffects.Count > 0)
                {
                    // Only opaque effects: the scene goes to the camera's target as it is.
                    Graphics.Blit(sceneTarget, cameraTarget);
                    RenderTexture.ReleaseTemporary(sceneTarget);
                }
                // A single-sample HDR intermediate is resolved before the late events: they see
                // the camera's target (measured: tests/projects/rtdepth target.*.hdr.AfterEverything).
                if (hdrIntermediate && (cameraSamples == 1 || msaaTarget?.antiAliasing == 1)) ResolveIntermediate();
                var lateTarget = msaaTarget != null ? sceneTarget : cameraTarget;
                RunEvent(camera, CameraEvent.AfterImageEffects, lateTarget);
                RunEvent(camera, CameraEvent.AfterEverything, lateTarget);
                if ((automatic && onScreen && Gizmos.GameViewEnabled) || (EditModeView.IsRenderingEditorCamera(camera) && !s_SuppressEditOverlay))
                {
                    var savedGizmoState = GfxStream.Current;
                    GfxStream.SetTarget(lateTarget != null ? TextureHandles.Of(lateTarget) : 0);
                    GfxStream.Camera(context.View, context.Projection, Camera.CubeFaceInvertFlag(camera, context.View));
                    GfxStream.Viewport(viewport);
                    if (EditModeView.IsRenderingEditorCamera(camera))
                    {
                        bool prevOverlayWire = GL.wireframe;
                        GL.wireframe = false;
                        try { EditModeView.DrawOverlay(camera); }
                        finally { GL.wireframe = prevOverlayWire; }
                    }
                    else
                        Gizmos.Render(camera);
                    GfxStream.Restore(savedGizmoState);
                }
                ResolveIntermediate();
                if (screenStandIn != null && cameraTarget == screenStandIn)
                {
                    // Presenting the stand-in is a copy, not a draw: GL.wireframe leaves it alone.
                    RenderTexture.ScreenStandIn = previousStandIn;
                    bool wireframe = GL.wireframe;
                    if (wireframe) GfxStream.SetGlFlag(GfxStream.CameraWireframe, false);
                    // Stored as the screen is, it is presented row for row (sampled from its
                    // bottom up where both are stored top-down).
                    bool topDown = Unbound.Runtime.GraphicsDeviceProfile.Current.ScreenTopDown;
                    Graphics.Blit(screenStandIn, (RenderTexture)null, new Vector2(1f, topDown ? -1f : 1f), new Vector2(0f, topDown ? 1f : 0f));
                    if (wireframe) GfxStream.SetGlFlag(GfxStream.CameraWireframe, true);
                }
                // What the player loop rendered is the next render's previous view (measured:
                // Camera.Render leaves it).
                if (automatic)
                {
                    camera.KeepViewProjection();
                    if (motion) s_MotionRendered = true;
                }
            }
            finally
            {
                if (displayFlag != 0 && scriptSrgbWrite == GL.sRGBWrite)
                {
                    bool beforeRestore = GfxStream.SetGlFlag(displayFlag, previousDisplayFlag);
                    if (beforeRestore != previousDisplayFlag) GfxStream.RebindTarget();
                }
                if (swappedCamLightMask)
                {
                    LightingGlobals.ActiveSceneCullingMask = prevCamLightMask;
                    EmitLightingGlobals();
                }
                EndCameraRendering();
                camera.m_Rendering = false;
                camera.m_RenderingInto = null;
                RenderTexture.ScreenStandIn = previousStandIn;
                if (screenStandIn != null) RenderTexture.ReleaseTemporary(screenStandIn);
                ReleaseShadowTemporaries();
                CommandBuffer.ReleaseNamedTemporaries();
                Camera.Internal_SetCurrent(previousCamera);
                // RenderDontRestore leaves the camera's target active (measured).
                if (restoreActive) RenderTexture.RestoreActive(previousActive);
                else RenderTexture.SetActiveQuietly(camera.targetTexture ?? camera.BufferTarget);
                // Camera.Render gives GL's matrices back; the frame's own camera rendering leaves
                // its last camera's until the frame ends, so end-of-frame callbacks draw with them
                // (Unity 6000.0.71f1 windowed Editor, OpenGL Core and Vulkan:
                // tests/projects/framestate matrices.aftercamera, matrices.endofframe).
                if (!automatic)
                {
                    Immediate.Projection = previousProjection;
                    Immediate.ModelView = previousModelView;
                }
            }
        }

        static readonly List<(MonoBehaviour Script, ScriptMessages Messages)> s_EmptyImageEffects =
            new List<(MonoBehaviour Script, ScriptMessages Messages)>(0);

        /// <summary>The camera's OnRenderImage scripts, in component order: those marked
        /// [ImageEffectOpaque] (<paramref name="opaque"/>) or the others.</summary>
        static List<(MonoBehaviour Script, ScriptMessages Messages)> ImageEffects(Camera camera, bool opaque)
        {
            var effects = new List<(MonoBehaviour, ScriptMessages)>();
            foreach (var component in camera.m_GameObject.m_Components)
            {
                if (component is MonoBehaviour script && script.IsActiveAndEnabledNoThrow)
                {
                    var messages = ScriptMessages.For(script.GetType());
                    if (messages.OnRenderImage != null && messages.OpaqueImageEffect == opaque) effects.Add((script, messages));
                }
            }
            return effects;
        }

        /// <summary>[ImageEffectOpaque] effects: the opaque image is copied out, goes through the
        /// effects, and the last one writes it back into the scene's target, whose depth the
        /// transparent objects then test against (measured: tests/projects/builtinrp
        /// effect_opaque, the transparent sphere drawn over the inverted image).</summary>
        static void RunOpaqueImageEffects(List<(MonoBehaviour Script, ScriptMessages Messages)> effects, RenderTexture scene, CameraTemporaries temporaries)
        {
            var saved = GfxStream.Current;
            var descriptor = scene.descriptor;
            descriptor.depthBufferBits = 0;
            descriptor.msaaSamples = 1;
            var source = temporaries.Own(RenderTexture.GetTemporary(descriptor));
            Graphics.Blit(scene, source);
            for (int i = 0; i < effects.Count; i++)
            {
                bool last = i == effects.Count - 1;
                var destination = last ? scene : temporaries.Own(RenderTexture.GetTemporary(descriptor));
                RenderTexture.active = destination;
                try { effects[i].Messages.OnRenderImage(effects[i].Script, source, destination); }
                catch (Exception e) { Debug.LogException(e, effects[i].Script); }
                RenderTexture.ReleaseTemporary(source);
                source = destination;
            }
            GfxStream.Restore(saved);
            RenderTexture.SetActiveQuietly(scene);
        }

        static void RunImageEffects(List<(MonoBehaviour Script, ScriptMessages Messages)> effects, RenderTexture scene, RenderTexture cameraTarget, bool hdrIntermediate, CameraTemporaries temporaries)
        {
            var source = scene;
            for (int i = 0; i < effects.Count; i++)
            {
                bool last = i == effects.Count - 1;
                // Native's first effect uses a default-format temporary unless the camera
                // already converts HDR to LDR. Once an effect has supplied that temporary,
                // the last effect in a chain writes directly to the camera target.
                bool direct = last && (i > 0 || cameraTarget == null || hdrIntermediate);
                var destination = direct ? cameraTarget : temporaries.Own(RenderTexture.GetTemporary(source.width, source.height, 0,
                    GraphicsFormatUtility.IsHDRFormat(source.graphicsFormat)
                        ? RenderTextureFormat.DefaultHDR : RenderTextureFormat.Default));
                if (destination != null) destination.Create();
                RenderTexture.active = source;
                try { effects[i].Messages.OnRenderImage(effects[i].Script, source, destination); }
                catch (Exception e) { Debug.LogException(e, effects[i].Script); }
                RenderTexture.ReleaseTemporary(source);
                source = destination;
                if (last && !direct)
                {
                    Graphics.Blit(destination, cameraTarget);
                    RenderTexture.ReleaseTemporary(destination);
                }
            }
        }

        static bool SendToCamera(Camera camera, Func<ScriptMessages, Action<MonoBehaviour>> message)
        {
            // Rendering callbacks cannot remove components immediately. Additions participate
            // in this same message pass (destroyphases' manual-camera addition control).
            bool invoked = false;
            var components = camera.m_GameObject.m_Components;
            for (int i = 0; i < components.Count; i++)
                if (components[i] is MonoBehaviour script && SendMessage(script, message))
                    invoked = true;
            return invoked;
        }

        /// <summary>A message every active script with it receives (OnRenderObject).</summary>
        static void SendToAll(Func<ScriptMessages, Action<MonoBehaviour>> message)
        {
            var components = Lifecycle.RenderObjectBehaviours;
            int count = components.Count;
            if (count == 0) return;
            var scripts = ArrayPool<MonoBehaviour>.Shared.Rent(count);
            int length = 0;
            for (int i = 0; i < count; i++)
                if (components[i] is MonoBehaviour script && script.IsActiveAndEnabledNoThrow)
                    scripts[length++] = script;
            try
            {
                for (int i = 0; i < length; i++)
                {
                    var script = scripts[i];
                    SendMessage(script, message);
                }
            }
            finally
            {
                Array.Clear(scripts, 0, length);
                ArrayPool<MonoBehaviour>.Shared.Return(scripts);
            }
        }

        static bool SendMessage(MonoBehaviour script, Func<ScriptMessages, Action<MonoBehaviour>> message)
        {
            if (!script.IsActiveAndEnabledNoThrow) return false;
            var action = message(ScriptMessages.For(script.GetType()));
            if (action == null) return false;
            try { action(script); }
            catch (Exception e) { Debug.LogException(e, script); }
            return true;
        }

        /// <summary>The command buffers at a camera event; the camera's target and matrices are set
        /// again after them.</summary>
        static void RunEvent(Camera camera, CameraEvent evt, RenderTexture target)
        {
            var buffers = camera.CommandBuffersAt(evt);
            if (buffers == null || buffers.Count == 0) return;
            var saved = GfxStream.Current;
            // An earlier blit can leave another destination active. Event commands start on
            // this event's camera target.
            ulong handle = target != null ? TextureHandles.Of(target) : 0;
            if (saved.Color != handle) GfxStream.SetTarget(handle);
            foreach (var buffer in buffers.ToArray())
            {
                var context = CommandBuffer.Context.Rent(
                    camera, target,
                    screen: camera.targetTexture == null && camera.BufferTarget == null,
                    depth: s_CameraDepth,
                    depthNormals: s_CameraDepthNormals,
                    resolvedDepth: s_CameraResolvedDepth,
                    reflections: s_CameraReflections,
                    motionVectors: s_CameraMotionVectors,
                    gbuffer0: s_GBuffer0,
                    gbuffer1: s_GBuffer1,
                    gbuffer2: s_GBuffer2,
                    gbuffer3: s_GBuffer3,
                    gbuffer4: s_GBuffer4);
                try { buffer.ExecuteIn(context); }
                catch (Exception e) { Debug.LogException(e); }
                finally { CommandBuffer.Context.Return(context); }
            }
            GfxStream.Restore(saved);
            RenderTexture.SetActiveQuietly(target);
        }

        /// <summary>This camera's Graphics.DrawMesh draws (for its shadow casters too).</summary>
        static readonly List<DrawItem> s_Queued = new List<DrawItem>();

        /// <summary>Meshes queued with Graphics.DrawMesh that the camera draws: lit and shadowed as
        /// their settings say (ShadowsOnly ones only cast). A RenderParams draw with world bounds
        /// is culled by them, with the renderers' frustum test, and sorted by their centre; it
        /// still casts shadows as other queued draws do.</summary>
        static void CollectQueued(CameraContext camera, List<DrawItem> into)
        {
            int mask = camera.CullingMask;
            var culling = camera.Projection * camera.View;
            s_Queued.Clear();
            foreach (var q in Immediate.Queued)
            {
                if (q.Camera != null && q.Camera != camera.Camera) continue;
                if ((mask & (1 << q.Layer)) == 0) continue;
                bool seen = q.WorldBounds is not Bounds world || InFrustum(culling, world, allowEmpty: !q.StrictWorldBounds);
                if (ProceduralMeshes.IsIndirectQuads(q))
                {
                    if (seen && q.Lighting.Cast != ShadowCastingMode.ShadowsOnly) ProceduralMeshes.RefusesIndirect(MeshTopology.Quads);
                    continue;
                }
                var item = QueuedItem(camera, q);
                s_Queued.Add(item);
                if (seen && item.Lighting.Cast != ShadowCastingMode.ShadowsOnly) into.Add(item);
            }
            // A mesh queued for one camera is drawn by its next render only (measured:
            // tests/projects/graphics, a second Camera.Render the same frame draws none).
            Immediate.TakeCameraDraws(camera.Camera);
        }

        /// <summary>A Graphics.DrawMesh / RenderMesh draw as a camera draws it: sorted by the
        /// centre of its world bounds (set ones, else its mesh's through its matrix).</summary>
        internal static DrawItem QueuedItem(CameraContext camera, in Immediate.QueuedMesh q)
        {
            var bounds = WorldBounds(q.Mesh.bounds, q.Matrix);
            int submesh = Math.Min(q.Submesh, Math.Max(0, q.Mesh.subMeshCount - 1));
            Unbound.Runtime.Profiling.RenderStats.MeasureMesh(q.Mesh, submesh, q.Setup, out long tris, out long verts);
            return new DrawItem
            {
                Mesh = q.Mesh.Sync(),
                Submesh = submesh,
                Triangles = tris,
                Vertices = verts,
                Material = q.Material,
                Model = q.Matrix,
                Color = Color.white,
                Queue = q.Material.QueueForDraw(),
                Distance = Distance(camera, (q.WorldBounds ?? bounds).center),
                Sequence = s_Sequence++,
                Properties = q.Properties,
                Setup = q.Setup,
                Lighting = q.Lighting ?? ImmediateLighting.Default,
                Bounds = bounds,
                CullBounds = q.WorldBounds ?? bounds,
                Layer = q.Layer,
                RenderingLayerMask = q.RenderingLayerMask,
                RendererPriority = q.RendererPriority,
                MotionVectorMode = q.MotionVectorMode,
                PrevObjectToWorld = q.PrevObjectToWorld,
            };
        }

        /// <summary>Local bounds through a matrix, as world-aligned bounds.</summary>
        internal static Bounds WorldBounds(Bounds local, Matrix4x4 m)
        {
            var center = m.MultiplyPoint(local.center);
            var e = local.extents;
            var x = new Vector3(Mathf.Abs(m.m00), Mathf.Abs(m.m10), Mathf.Abs(m.m20)) * e.x;
            var y = new Vector3(Mathf.Abs(m.m01), Mathf.Abs(m.m11), Mathf.Abs(m.m21)) * e.y;
            var z = new Vector3(Mathf.Abs(m.m02), Mathf.Abs(m.m12), Mathf.Abs(m.m22)) * e.z;
            return new Bounds(center, 2f * (x + y + z));
        }

        /// <summary>The intermediate of the last full-screen camera on the screen this frame, kept
        /// for the full-screen cameras after it that keep the color (see RenderCamera).</summary>
        static RenderTexture s_ScreenStack;
        static long s_ScreenStackLease;
        /// <summary><see cref="GfxStream.ScreenWrites"/> after the stack's resolve: anything drawn on
        /// the screen since (late command buffers, blits, GL, scripts) ends it.</summary>
        static long s_StackScreenMark = -1;

        /// <summary>The stack a full-screen camera that keeps the color renders into: the kept one,
        /// for the frame's rendering (<paramref name="automatic"/>), when nothing drew on the screen
        /// since its resolve.</summary>
        internal static RenderTexture JoinableScreenStack(bool automatic) =>
            automatic && GfxStream.ScreenWrites == s_StackScreenMark ? s_ScreenStack : null;

        /// <summary>The kept stack was resolved onto the screen just now.</summary>
        internal static void MarkScreenStackResolved() => s_StackScreenMark = GfxStream.ScreenWrites;

        internal static void KeepScreenStack(RenderTexture texture)
        {
            s_ScreenStack = texture;
            s_ScreenStackLease = texture.m_PoolLease;
            s_StackScreenMark = -1;
        }

        /// <summary>What each full-screen camera that starts a stack this frame renders with: HDR
        /// when any camera of its stack does, the most samples one asks for (measured: a camera
        /// without MSAA is antialiased under a later one with it, tests/projects/camerastack
        /// q4.aLn.*, q4.aHn.*).</summary>
        internal static readonly Dictionary<Camera, (bool Hdr, int Samples)> s_StackNeeds = new Dictionary<Camera, (bool, int)>();
        /// <summary>The first cameras of stacks a deferred camera continues: those render with one
        /// sample whatever their cameras ask for.</summary>
        internal static readonly HashSet<Camera> s_SingleSampleStacks = new HashSet<Camera>();

        /// <summary>The screen's stacks: a full-screen camera, then the full-screen ones right after
        /// it that keep the color.</summary>
        internal static void PlanScreenStacks(List<Camera> cameras)
        {
            s_StackNeeds.Clear();
            s_SingleSampleStacks.Clear();
            Camera first = null;
            bool hdr = false;
            int samples = 1;
            foreach (var c in cameras)
            {
                // A full-screen deferred camera that keeps the color continues the stack, which
                // then renders without MSAA as the deferred path does (measured: camerastack
                // q4.*.full.*.def.persp, identical to q0).
                if (first != null && ContinuesStackDeferred(c))
                {
                    samples = 1;
                    s_SingleSampleStacks.Add(first);
                }
                bool member = StacksOnScreen(c);
                if (first == null || !member || c.clearFlags is not (CameraClearFlags.Depth or CameraClearFlags.Nothing))
                {
                    if (first != null) s_StackNeeds[first] = (hdr, samples);
                    first = member ? c : null;
                    hdr = false;
                    samples = 1;
                }
                if (first == null) continue;
                hdr |= EffectiveAllowHDR(c);
                samples = Math.Max(samples, c.allowMSAA ? Math.Max(1, QualitySettings.antiAliasing) : 1);
            }
            if (first != null) s_StackNeeds[first] = (hdr, samples);
        }

        /// <summary>Effective Built-in RP HDR state for <paramref name="camera"/>: requires both
        /// <see cref="Camera.allowHDR"/> and the active graphics tier's <c>useHDR</c> setting.</summary>
        internal static bool EffectiveAllowHDR(Camera camera) =>
            camera != null && camera.allowHDR && GraphicsSettings.ActiveTierUseHDR;

        static bool ContinuesStackDeferred(Camera c) =>
            c.targetTexture == null && c.BufferTarget == null && c.rect == new Rect(0f, 0f, 1f, 1f)
            && c.actualRenderingPath == RenderingPath.DeferredShading
            && c.clearFlags is CameraClearFlags.Depth or CameraClearFlags.Nothing;

        /// <summary>Whether a camera renders on the whole screen with nothing between it and the
        /// screen (RenderCamera's own intermediate aside): no target, image effects, deferred path
        /// or command-buffer stand-in.</summary>
        static bool StacksOnScreen(Camera c) =>
            c.targetTexture == null && c.BufferTarget == null && c.rect == new Rect(0f, 0f, 1f, 1f)
            && c.actualRenderingPath != RenderingPath.DeferredShading
            && ImageEffects(c, false).Count == 0 && ImageEffects(c, true).Count == 0
            && !(c.commandBufferCount > 0 && c.clearFlags is CameraClearFlags.Skybox or CameraClearFlags.SolidColor);

        internal static void EndScreenStack()
        {
            var texture = s_ScreenStack;
            if (texture != null && !texture.m_PooledFree && texture.m_PoolLease == s_ScreenStackLease)
                RenderTexture.ReleaseTemporary(texture);
            s_ScreenStack = null;
            s_StackScreenMark = -1;
        }

        /// <summary>A deferred camera's light buffer seeded with the color under the camera, as a
        /// forward intermediate is: the screen's under its rect, else its whole explicit target
        /// (the buffer goes back onto the whole target).</summary>
        static void SeedLightBuffer(Camera camera, bool onScreen, RenderTexture cameraTarget, RenderTexture light, bool partial)
        {
            if (onScreen) SeedFromScreen(light, ScreenDisplayViewport(camera), partial);
            else if (cameraTarget != null && cameraTarget != light) SeedFromTarget(cameraTarget, light);
        }

        /// <summary>An intermediate seeded with its explicit target's color (a copy, not a draw:
        /// GL.wireframe leaves it alone).</summary>
        static void SeedFromTarget(RenderTexture target, RenderTexture intermediate)
        {
            bool wireframe = GL.wireframe;
            if (wireframe) GfxStream.SetGlFlag(GfxStream.CameraWireframe, false);
            Graphics.Blit(target, intermediate);
            if (wireframe) GfxStream.SetGlFlag(GfxStream.CameraWireframe, true);
        }

        /// <summary>The displayed pixel rectangle of a built-in screen camera. Round each
        /// endpoint before deriving its extent (tests/projects/textureformats).</summary>
        internal static Rect ScreenDisplayViewport(Camera camera)
        {
            var rect = camera.pixelRect;
            if (!Compat.RenderingMeasured || SystemInfo.graphicsDeviceType != GraphicsDeviceType.OpenGLCore)
                return rect;
            return Rect.MinMaxRect(
                Mathf.FloorToInt(rect.xMin + .5f), Mathf.FloorToInt(rect.yMin + .5f),
                Mathf.FloorToInt(rect.xMax + .5f), Mathf.FloorToInt(rect.yMax + .5f));
        }

        /// <summary>The screen's pixels under <paramref name="pixelRect"/>, stretched over the
        /// whole of a screen camera's intermediate (its pixel size). The screen is copied as the
        /// bytes it stores into an 8-bit texture of the same encoding (sRGB in Linear color
        /// space), so sampling reads the colors the screen shows.</summary>
        static void SeedFromScreen(RenderTexture intermediate, Rect pixelRect, bool partial)
        {
            int width = Math.Max(1, Screen.width), height = Math.Max(1, Screen.height);
            // A device whose partial (camera rect not the whole screen) HDR intermediates read the
            // screen's bytes as linear values (GraphicsDeviceProfile.PartialScreenSeedUndecoded):
            // the copy is not sRGB there.
            bool undecoded = partial && Unbound.Runtime.GraphicsDeviceProfile.Current.PartialScreenSeedUndecoded
                && GraphicsFormatUtility.IsHDRFormat(intermediate.graphicsFormat);
            var screen = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32,
                undecoded ? RenderTextureReadWrite.Linear : RenderTextureReadWrite.Default);
            screen.filterMode = FilterMode.Point;
            GfxStream.CopyTexture(RenderTexture.ScreenStandIn?.EnsureCreated() ?? 0, 0, 0, new RectInt(0, 0, width, height),
                screen.EnsureCreated(), 0, 0, 0, 0);
            // A copy, not a draw: GL.wireframe leaves it alone.
            bool wireframe = GL.wireframe;
            if (wireframe) GfxStream.SetGlFlag(GfxStream.CameraWireframe, false);
            // The screen's own rows top-down (copied as stored; its stand-in's too) are read
            // upside down.
            bool topDown = Unbound.Runtime.GraphicsDeviceProfile.Current.ScreenTopDown;
            float scaleY = pixelRect.height / height, offsetY = pixelRect.y / height;
            Graphics.Blit(screen, intermediate, new Vector2(pixelRect.width / width, topDown ? -scaleY : scaleY),
                new Vector2(pixelRect.x / width, topDown ? 1f - offsetY : offsetY));
            if (wireframe) GfxStream.SetGlFlag(GfxStream.CameraWireframe, true);
            RenderTexture.ReleaseTemporary(screen);
        }

        /// <summary>A camera's target, viewport, clear and matrices.</summary>
        static void SetupCamera(ulong target, Rect viewport, CameraClearFlags clearFlags, Color background,
            in Matrix4x4 view, in Matrix4x4 projection, uint flags, int slice = 0, CameraContext clipContext = null)
        {
            s_CameraCount++;
            if (Trace.RenderDetailOn && Time.frameCount % 60 == 1)
                s_DrawDescriptions.Add($"  camera viewport {viewport} clear {clearFlags} {background} draws {s_Items.Count} target {target}\n    view {view.ToString().Replace("\n", " | ")}\n    proj {projection.ToString().Replace("\n", " | ")}");
            GfxStream.SetTarget(target, 0, 0, slice);
            GfxStream.Viewport(viewport);
            byte clear = clearFlags switch
            {
                CameraClearFlags.Skybox or CameraClearFlags.SolidColor => (byte)(GfxStream.ClearColor | GfxStream.ClearDepth | GfxStream.ClearStencil),
                CameraClearFlags.Depth => (byte)(GfxStream.ClearDepth | GfxStream.ClearStencil),
                _ => 0,
            };
            // The background is an sRGB color: a linear project clears with its linear value (a
            // scriptable pipeline converts it itself, CoreUtils.ConvertSRGBToActiveColorSpace).
            if (QualitySettings.activeColorSpace == ColorSpace.Linear) background = background.linear;
            if (clear != 0) GfxStream.Clear(clear, background);
            bool hasClip = clipContext != null && clipContext.HasClipPlanes;
            GfxStream.Camera(view, projection, flags | GfxStream.CameraBegin | GfxStream.CameraProperties,
                hasClip ? clipContext.NearClip : 0f, hasClip ? clipContext.FarClip : 0f, hasClip);
        }

        static readonly ForwardLights.ObjectLights s_ObjectLights = new ForwardLights.ObjectLights();
        static readonly int s_WorldSpaceLightPos0Id = Shader.PropertyToID("_WorldSpaceLightPos0");
        static readonly int s_LightColor0Id = Shader.PropertyToID("_LightColor0");
        static readonly int s_OcclusionMaskSelectorId = Shader.PropertyToID("unity_OcclusionMaskSelector");
        static readonly Dictionary<string, int> s_ForwardAddPass = new Dictionary<string, int>();

        internal enum VertexLitKind { None, OnlyVertexLit, MixedLitAlways }

        static readonly Dictionary<string, VertexLitKind> s_VertexLit = new Dictionary<string, VertexLitKind>();
        static Matrix4x4 s_CameraView = Matrix4x4.identity;

        static bool IsLitAlwaysPass(ShaderPassInfo info, int pass) =>
            string.Equals(info.BuiltinLightMode(pass), "Always", StringComparison.OrdinalIgnoreCase)
            && pass < info.Lighting.Count && info.Lighting[pass];

        /// <summary>Classifies whether a shader's built-in forward draw needs the 8-light fixed-function
        /// vertex-lit properties exclusively (<see cref="VertexLitKind.OnlyVertexLit"/>) or on
        /// <c>Always</c> passes with <c>Lighting On</c> alongside <c>ForwardBase</c>/<c>ForwardAdd</c>
        /// passes (<see cref="VertexLitKind.MixedLitAlways"/>).</summary>
        internal static VertexLitKind ClassifyVertexLit(Shader shader)
        {
            if (shader == null) return VertexLitKind.None;
            if (s_VertexLit.TryGetValue(shader.DrawnName, out var kind)) return kind;
            kind = ClassifyVertexLit(ShaderPassInfo.Of(shader));
            s_VertexLit[shader.DrawnName] = kind;
            return kind;
        }

        internal static VertexLitKind ClassifyVertexLit(ShaderPassInfo info)
        {
            if (info == null) return VertexLitKind.None;
            bool forward = false, vertex = false, litAlways = false;
            for (int i = 0; i < info.Passes.Count; i++)
            {
                var mode = info.BuiltinLightMode(i);
                forward |= string.Equals(mode, "ForwardBase", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(mode, "ForwardAdd", StringComparison.OrdinalIgnoreCase);
                bool alwaysLit = IsLitAlwaysPass(info, i);
                litAlways |= alwaysLit;
                // An Always pass (untagged) that turns lighting on gets the vertex lights too
                // (the Soft Occlusion tree shaders' mesh passes, tests/projects/treebillboards,
                // and tests/projects/lighting vertexlit_always).
                vertex |= string.Equals(mode, "Vertex", StringComparison.OrdinalIgnoreCase) || alwaysLit;
            }
            if (!forward) return vertex ? VertexLitKind.OnlyVertexLit : VertexLitKind.None;
            return litAlways ? VertexLitKind.MixedLitAlways : VertexLitKind.None;
        }

        /// <summary>Whether the built-in renderer draws only the shader's Vertex/Always-lit passes
        /// (it has no forward passes).</summary>
        static bool IsVertexLit(Shader shader) => ClassifyVertexLit(shader) == VertexLitKind.OnlyVertexLit;

        /// <summary>The shader's ForwardAdd pass (-1 when it has none).</summary>
        static int ForwardAddPass(Shader shader)
        {
            if (shader == null) return -1;
            if (s_ForwardAddPass.TryGetValue(shader.DrawnName, out int pass)) return pass;
            pass = -1;
            var info = ShaderPassInfo.Of(shader);
            if (info != null)
                for (int i = 0; i < info.Passes.Count; i++)
                    if (string.Equals(info.BuiltinLightMode(i), "ForwardAdd", StringComparison.OrdinalIgnoreCase)) { pass = i; break; }
            s_ForwardAddPass[shader.DrawnName] = pass;
            return pass;
        }

        internal static void ResetShaderPassCachesForTests()
        {
            s_VertexLit.Clear();
            s_ForwardAddPass.Clear();
        }

        internal static void EmitItemsForTests(DrawItem item, Matrix4x4 cameraView)
        {
            s_Items.Clear();
            s_Items.Add(item);
            s_CameraView = cameraView;
            EmitItems(0, s_Items.Count);
            s_Items.Clear();
        }

        static readonly DrawPropertyBuffer s_VertexLitProperties = new DrawPropertyBuffer(4);
        static readonly DrawPropertyBuffer s_ForwardBaseExtra = new DrawPropertyBuffer(16);
        static readonly DrawPropertyBuffer s_ForwardAddExtra = new DrawPropertyBuffer(16);
        static readonly DrawPropertyBuffer s_DeferredLightProperties = new DrawPropertyBuffer(16);
        static readonly int s_SHArId = Shader.PropertyToID("unity_SHAr");
        static readonly int s_SHAgId = Shader.PropertyToID("unity_SHAg");
        static readonly int s_SHAbId = Shader.PropertyToID("unity_SHAb");
        static readonly int s_SHBrId = Shader.PropertyToID("unity_SHBr");
        static readonly int s_SHBgId = Shader.PropertyToID("unity_SHBg");
        static readonly int s_SHBbId = Shader.PropertyToID("unity_SHBb");
        static readonly int s_SHCId = Shader.PropertyToID("unity_SHC");

        /// <summary><see cref="s_Items"/>[from..to] as draws (sorted). A lit renderer's draw is its
        /// base passes (with its vertex and SH lights), then its ForwardAdd pass once per pixel
        /// light (<see cref="ForwardLights"/>).</summary>
        static void EmitItems(int from, int to, RenderDispatchContext dispatch = RenderDispatchContext.Unknown)
        {
            // Materials upload their changes first: an upload hands over what was recorded before it.
            if (s_MaterialHandles.Length < s_Items.Count) Array.Resize(ref s_MaterialHandles, Math.Max(s_Items.Count, s_MaterialHandles.Length * 2));
            var items = CollectionsMarshal.AsSpan(s_Items);
            for (int i = from; i < to; i++) s_MaterialHandles[i] = items[i].Material.Sync(profileDraw: false);
            bool pinProbes = ReflectionProbe.HasEnabledProbes;
            var probeSnapshot = pinProbes ? ReflectionProbe.PinSnapshot() : default;
            try
            {
                for (int i = from; i < to; i++)
                {
                    if (i + 1 < to && TryEmitBuiltinSpriteBatch(items, i, to, dispatch, out int spriteConsumed))
                    {
                        i += spriteConsumed - 1;
                        continue;
                    }
                    EmitItem(in items[i], i, dispatch);
                }
            }
            finally
            {
                GammaImgui(false);
                if (pinProbes) probeSnapshot.Dispose();
            }
        }

        /// <summary>Emits a batch of IMGUI draws immediately during an active <c>OnGUI</c> pass,
        /// preserving the caller's <see cref="GammaImgui"/> state for subsequent immediate draws
        /// in the same pass.</summary>
        internal static void EmitGuiItems(List<DrawItem> items)
        {
            if (items.Count == 0) return;
            bool previousGamma = s_GammaImgui;
            if (s_MaterialHandles.Length < items.Count) Array.Resize(ref s_MaterialHandles, Math.Max(items.Count, s_MaterialHandles.Length * 2));
            for (int i = 0; i < items.Count; i++) s_MaterialHandles[i] = items[i].Material.Sync(profileDraw: false);
            try
            {
                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    GammaImgui(item.GammaImgui);
                    if (item.Material.shader != null && item.Material.shader.IsLodHidden) continue;
                    EmitForward(item, s_MaterialHandles[i], true, true, null, null, dispatch: RenderDispatchContext.Unknown);
                }
            }
            finally { GammaImgui(previousGamma); }
        }

        static bool s_GammaImgui;

        /// <summary>Turns the storing of IMGUI's draws unconverted on or off around them
        /// (<see cref="DrawItem.GammaImgui"/>): GL.sRGBWrite's flag, with the target bound again;
        /// off gives back the scripts' GL.sRGBWrite.</summary>
        internal static void GammaImgui(bool on)
        {
            if (on == s_GammaImgui) return;
            s_GammaImgui = on;
            GfxStream.SetGlFlag(GfxStream.CameraNoSrgbWrite, on || !GL.sRGBWrite);
            GfxStream.RebindTarget();
        }

        static void EmitItem(in DrawItem item, int i, RenderDispatchContext dispatch)
        {
            GammaImgui(item.GammaImgui);
            // A maximum LOD that leaves the shader no SubShader hides it (measured).
            if (item.Material.shader != null && item.Material.shader.IsLodHidden) return;
            bool meshLike = IsLit(item);
            int layer = meshLike ? LayerOf(item) : 0;
            // The object's base pass light: the main one, unless its culling mask leaves the
            // object out.
            var main = ForwardLights.Main;
            bool otherBase = meshLike && main != null && (main.cullingMask & (1 << layer)) == 0;
            var vertexKind = ClassifyVertexLit(item.Material.shader);
            bool lit = meshLike && (ForwardLights.Any || vertexKind != VertexLitKind.None || otherBase);
            // The main light's screen-space shadows reach the renderers that receive shadows.
            string shadowKeyword = s_ScreenShadows && !otherBase && meshLike && ReceivesShadows(item) ? "SHADOWS_SCREEN" : null;
            if (!lit)
            {
                bool mixedMain = meshLike && !otherBase && (BakedLighting.MixesShadowmask(main) || BakedLighting.MixesSubtractive(main));
                if (mixedMain)
                {
                    s_ShadowmaskLight = main;
                    s_ShadowmaskLightScreenShadows = shadowKeyword != null;
                }
                try { EmitForward(item, s_MaterialHandles[i], true, true, null, shadowKeyword, dispatch: dispatch); }
                finally
                {
                    if (mixedMain)
                    {
                        s_ShadowmaskLight = null;
                        s_ShadowmaskLightScreenShadows = false;
                    }
                }
                return;
            }
            var bounds = BoundsOf(item);
            if (vertexKind == VertexLitKind.OnlyVertexLit)
            {
                s_VertexLitProperties.Clear();
                ForwardLights.VertexLitProperties(bounds, layer, s_CameraView, s_VertexLitProperties);
                try { EmitForward(item, s_MaterialHandles[i], true, true, s_VertexLitProperties, dispatch: dispatch); }
                finally { s_VertexLitProperties.Clear(); }
                return;
            }
            var baseLight = otherBase ? ForwardLights.BaseLightFor(layer) : main;
            bool itemLightmapped = BakedLighting.IsLightmapped(item.Renderer);
            ForwardLights.Classify(bounds, layer, s_ObjectLights, baseLight, skipSubtractive: itemLightmapped);
            DrawPropertyBuffer extra = null;
            string keyword = null;
            if (otherBase)
            {
                extra = s_ForwardBaseExtra;
                extra.Clear();
                extra.SetVector(s_OcclusionMaskSelectorId, ForwardLights.OcclusionMaskSelectorVector(baseLight));
                if (baseLight != null)
                {
                    var forward = baseLight.transform.forward;
                    extra.SetVector(s_WorldSpaceLightPos0Id, new Vector4(-forward.x, -forward.y, -forward.z, 0f));
                    extra.SetVector(s_LightColor0Id,
                        itemLightmapped && BakedLighting.MixesSubtractive(baseLight)
                            ? Vector4.zero
                            : (Vector4)baseLight.FinalColor(QualitySettings.activeColorSpace == ColorSpace.Linear) * BakedLighting.ProbeOcclusion(item.Renderer, baseLight));
                }
                else
                {
                    extra.SetVector(s_WorldSpaceLightPos0Id, Vector4.zero);
                    extra.SetVector(s_LightColor0Id, Vector4.zero);
                }
            }
            if (s_ObjectLights.Vertex.Count > 0)
            {
                if (extra == null)
                {
                    extra = s_ForwardBaseExtra;
                    extra.Clear();
                }
                ForwardLights.VertexLightProperties(s_ObjectLights, extra);
                keyword = "VERTEXLIGHT_ON";
            }
            if (s_ObjectLights.Spherical.Count > 0)
            {
                if (extra == null)
                {
                    extra = s_ForwardBaseExtra;
                    extra.Clear();
                }
                var sh = ForwardLights.WithSphericalLights(RenderSettings.ambientProbe, s_ObjectLights, bounds.center);
                sh.ShaderConstants(out var ar, out var ag, out var ab, out var br, out var bg, out var bb, out var c);
                extra.SetVector(s_SHArId, ar);
                extra.SetVector(s_SHAgId, ag);
                extra.SetVector(s_SHAbId, ab);
                extra.SetVector(s_SHBrId, br);
                extra.SetVector(s_SHBgId, bg);
                extra.SetVector(s_SHBbId, bb);
                extra.SetVector(s_SHCId, c);
            }
            s_ShadowmaskLight = baseLight;
            s_ShadowmaskLightScreenShadows = shadowKeyword != null;
            try
            {
                if (vertexKind == VertexLitKind.MixedLitAlways && ShaderPassInfo.Of(item.Material.shader) is { } mixedInfo)
                {
                    s_VertexLitProperties.Clear();
                    ForwardLights.VertexLitProperties(bounds, layer, s_CameraView, s_VertexLitProperties);
                    try
                    {
                        foreach (var p in mixedInfo.ForwardPasses)
                        {
                            if (item.Material.PassDisabled(mixedInfo.BuiltinLightMode(p))) continue;
                            if (IsLitAlwaysPass(mixedInfo, p))
                                EmitDraw(item, s_MaterialHandles[i], p, true, true, s_VertexLitProperties, dispatch: dispatch);
                            else
                                EmitDraw(item, s_MaterialHandles[i], p, true, true, extra, keyword, shadowKeyword, dispatch: dispatch);
                        }
                    }
                    finally { s_VertexLitProperties.Clear(); }
                }
                else
                {
                    EmitForward(item, s_MaterialHandles[i], true, true, extra, keyword, shadowKeyword, dispatch);
                }
            }
            finally
            {
                s_ShadowmaskLight = null;
                s_ShadowmaskLightScreenShadows = false;
                extra?.Clear();
            }
            if (s_ObjectLights.Pixel.Count == 0) return;
            int addPass = ForwardAddPass(item.Material.shader);
            if (addPass < 0 || item.Material.PassDisabled("ForwardAdd")) return;
            bool receives = ReceivesShadows(item);
            var addProperties = s_ForwardAddExtra;
            for (int p = 0; p < s_ObjectLights.Pixel.Count; p++)
            {
                var light = s_ObjectLights.Pixel[p];
                addProperties.Clear();
                string lightKeyword = ForwardLights.AddPassProperties(light, s_ObjectLights.PixelScale(p), addProperties);
                AddPassShadow(light, receives, addProperties, out var shadowDepth, out var shadowSoft);
                float occlusion = BakedLighting.ProbeOcclusion(item.Renderer, light);
                if (occlusion != 1f) addProperties.ScaleVector(s_LightColor0Id, occlusion);
                Unbound.Runtime.Profiling.RenderStats.NextDrawLight(light);
                s_ShadowmaskLight = light;
                s_ShadowmaskLightScreenShadows = false;
                try { EmitDraw(item, s_MaterialHandles[i], addPass, false, false, addProperties, lightKeyword, shadowDepth, shadowSoft, dispatch); }
                finally
                {
                    s_ShadowmaskLight = null;
                    s_ShadowmaskLightScreenShadows = false;
                    addProperties.Clear();
                }
            }
        }

        /// <summary>Built-in RP sorting criteria for <paramref name="opaqueSortMode"/>:
        /// <see cref="OpaqueSortMode.FrontToBack"/> sorts opaque draws by quantized distance then
        /// shader/material state; <see cref="OpaqueSortMode.NoDistanceSort"/> skips distance
        /// sorting; <see cref="OpaqueSortMode.Default"/> skips distance sorting on mobile GPUs and
        /// uses quantized front-to-back on desktop (Unity Manual: <c>Camera.opaqueSortMode</c>).
        /// </summary>
        internal static uint BuiltinCameraSortCriteria(OpaqueSortMode opaqueSortMode)
        {
            bool noDist = opaqueSortMode switch
            {
                OpaqueSortMode.FrontToBack => false,
                OpaqueSortMode.NoDistanceSort => true,
                _ => Application.isMobilePlatform,
            };
            return noDist
                ? (RenderWorldNative.SortModeBuiltinCamera | RenderWorldNative.SortModeBuiltinNoDistanceSort)
                : RenderWorldNative.SortModeBuiltinCamera;
        }

        static bool HasGrabPassForSort(Material mat)
        {
            if (mat == null || mat.m_Destroyed) return false;
            var shader = mat.shader;
            return shader != null && ShaderPassInfo.Of(shader) is { HasGrabPass: true };
        }

        /// <summary>Unity's order within a camera: opaque before transparent; opaque by queue,
        /// non-grab before GrabPass within the same queue, optional quantized front-to-back
        /// distance (per <see cref="Camera.opaqueSortMode"/>), shader/material/mesh state, then
        /// sequence; transparent by sorting layer, order in layer, queue, then back to front.
        /// Delegates to <c>unbound-world::draw_table</c>'s unified Rust sorter.</summary>
        internal static void SortForCamera(List<DrawItem> items, OpaqueSortMode opaqueSortMode = OpaqueSortMode.Default)
        {
            int n = items.Count;
            if (n <= 1) return;
            uint criteria = BuiltinCameraSortCriteria(opaqueSortMode);
            bool noDist = (criteria & RenderWorldNative.SortModeBuiltinNoDistanceSort) != 0;
            if (!RenderWorldNative.HasNativeSort)
            {
                items.Sort((a, b) =>
                {
                    bool aTransparent = a.Queue > 2500, bTransparent = b.Queue > 2500;
                    if (aTransparent != bTransparent) return aTransparent ? 1 : -1;
                    int c;
                    if (!aTransparent)
                    {
                        c = a.Queue.CompareTo(b.Queue);
                        if (c != 0) return c;
                        bool aGrab = HasGrabPassForSort(a.Material);
                        bool bGrab = HasGrabPassForSort(b.Material);
                        if (aGrab != bGrab) return aGrab ? 1 : -1;
                        if (!noDist)
                        {
                            c = QuantizeOpaqueDistance(a.Distance).CompareTo(QuantizeOpaqueDistance(b.Distance));
                            if (c != 0) return c;
                        }
                        int aShader = a.Material?.shader != null ? a.Material.shader.GetInstanceID() : 0;
                        int bShader = b.Material?.shader != null ? b.Material.shader.GetInstanceID() : 0;
                        c = aShader.CompareTo(bShader);
                        if (c != 0) return c;
                        int aMat = a.Material != null ? a.Material.GetInstanceID() : 0;
                        int bMat = b.Material != null ? b.Material.GetInstanceID() : 0;
                        c = aMat.CompareTo(bMat);
                        if (c != 0) return c;
                        c = a.Mesh.CompareTo(b.Mesh);
                        if (c != 0) return c;
                        uint aSub = a.StaticBatchIndexCount > 0 ? a.StaticBatchIndexStart : (uint)a.Submesh;
                        uint bSub = b.StaticBatchIndexCount > 0 ? b.StaticBatchIndexStart : (uint)b.Submesh;
                        c = aSub.CompareTo(bSub);
                        if (c != 0) return c;
                        if (!noDist)
                        {
                            c = a.Distance.CompareTo(b.Distance);
                            if (c != 0) return c;
                        }
                        return a.Sequence.CompareTo(b.Sequence);
                    }
                    return CompareTransparent(a, b);
                });
                return;
            }
            if (s_FallbackNativeSortKeys.Length < n)
                s_FallbackNativeSortKeys = new NativeSortKey[Math.Max(n, s_FallbackNativeSortKeys.Length * 2)];
            if (s_SortForCameraScratch.Length < n)
                s_SortForCameraScratch = new DrawItem[Math.Max(n, s_SortForCameraScratch.Length * 2)];

            var span = CollectionsMarshal.AsSpan(items);
            int levelCount = 0;
            for (int i = 0; i < n; i++)
            {
                ref readonly var it = ref span[i];
                uint groupStart = 0u, groupLen = 0u;
                var groups = it.Groups;
                if (groups != null && groups.Length > 0)
                {
                    int gl = groups.Length;
                    if (levelCount + gl > s_FallbackNativeSortLevels.Length)
                        Array.Resize(ref s_FallbackNativeSortLevels, Math.Max(levelCount + gl, s_FallbackNativeSortLevels.Length * 2));
                    groupStart = (uint)levelCount;
                    groupLen = (uint)gl;
                    for (int g = 0; g < gl; g++)
                    {
                        ref readonly var lv = ref groups[g];
                        s_FallbackNativeSortLevels[levelCount++] = new NativeSortLevel
                        {
                            Id = lv.Id,
                            SortingLayer = lv.SortingLayer,
                            SortingOrder = lv.SortingOrder,
                            Distance = lv.Distance,
                        };
                    }
                }
                int shaderId = it.Material?.shader != null ? it.Material.shader.GetInstanceID() : 0;
                int matId = it.Material != null ? it.Material.GetInstanceID() : 0;
                ushort sortFlags = HasGrabPassForSort(it.Material) ? RenderWorldNative.SortKeyFlagGrabPass : (ushort)0;
                s_FallbackNativeSortKeys[i] = new NativeSortKey
                {
                    StateMat = (uint)matId ^ 0x80000000u,
                    Mesh = it.Mesh,
                    Sequence = it.Sequence,
                    ShaderId = (uint)shaderId ^ 0x80000000u,
                    SubmeshOrIndexStart = it.StaticBatchIndexCount > 0 ? it.StaticBatchIndexStart : (uint)it.Submesh,
                    Index = i,
                    SortingLayer = it.SortingLayer,
                    SortingOrder = it.SortingOrder,
                    Queue = it.Queue,
                    Distance = it.Distance,
                    GroupLevelStart = groupStart,
                    GroupLevelCount = (ushort)groupLen,
                    SortFlags = sortFlags,
                };
            }

            RenderWorldNative.DrawTableSortKeys(
                s_FallbackNativeSortKeys.AsSpan(0, n),
                s_FallbackNativeSortLevels.AsSpan(0, levelCount),
                criteria);
            span.CopyTo(s_SortForCameraScratch.AsSpan(0, n));
            for (int i = 0; i < n; i++)
                span[i] = s_SortForCameraScratch[s_FallbackNativeSortKeys[i].Index];
            Array.Clear(s_SortForCameraScratch, 0, n);
        }

        /// <summary>Transparent order: sorting layer, order in layer, queue, then back to front. A
        /// sorting group takes part as one unit with its own layer, order and distance; draws in
        /// the same group compare one level down.</summary>
        static int CompareTransparent(in DrawItem a, in DrawItem b)
        {
            int depthA = a.Groups?.Length ?? 0, depthB = b.Groups?.Length ?? 0;
            for (int level = 0; ; level++)
            {
                bool groupA = level < depthA, groupB = level < depthB;
                if (groupA && groupB && a.Groups[level].Id == b.Groups[level].Id) continue;
                int layerA = groupA ? a.Groups[level].SortingLayer : a.SortingLayer;
                int layerB = groupB ? b.Groups[level].SortingLayer : b.SortingLayer;
                int c = layerA.CompareTo(layerB);
                if (c != 0) return c;
                int orderA = groupA ? a.Groups[level].SortingOrder : a.SortingOrder;
                int orderB = groupB ? b.Groups[level].SortingOrder : b.SortingOrder;
                c = orderA.CompareTo(orderB);
                if (c != 0) return c;
                if (!groupA && !groupB)
                {
                    c = a.Queue.CompareTo(b.Queue);
                    if (c != 0) return c;
                }
                float distanceA = groupA ? a.Groups[level].Distance : a.Distance;
                float distanceB = groupB ? b.Groups[level].Distance : b.Distance;
                c = distanceB.CompareTo(distanceA);
                if (c != 0) return c;
                if (groupA && groupB) return a.Groups[level].Id.CompareTo(b.Groups[level].Id);
                return a.Sequence.CompareTo(b.Sequence);
            }
        }

        static void TraceFrame()
        {
            if (!Unbound.Runtime.Trace.RenderOn || Time.frameCount % 60 != 1) return;
            Unbound.Runtime.Trace.Render($"frame: {s_CameraCount} cameras, {s_DrawCount} draws, {Screen.width}x{Screen.height}, pipeline draws overlay UI: {UnityEngine.Rendering.SupportedRenderingFeatures.active.rendersUIOverlay}");
            if (Unbound.Runtime.Trace.RenderDetailOn)
                foreach (var line in s_DrawDescriptions) Unbound.Runtime.Trace.Render(line);
        }
    }
}

namespace UnityEngine
{
    public sealed partial class QualitySettings : Object
    {
        internal static ColorSpace s_ColorSpace = ColorSpace.Gamma;

        public static ColorSpace activeColorSpace => s_ColorSpace;
        public static ColorSpace desiredColorSpace => s_ColorSpace;
        public static int vSyncCount { get; set; } = 1;
        public static int antiAliasing { get; set; }
        public static int pixelLightCount { get; set; } = 4;
        public static float lodBias { get; set; } = 1f;
        public static int maximumLODLevel { get; set; }
        public static ShadowQuality shadows { get; set; } = ShadowQuality.All;
        public static float shadowDistance { get; set; } = 50f;
        public static ShadowProjection shadowProjection { get; set; } = ShadowProjection.StableFit;
        public static int shadowCascades { get; set; } = 4;
        public static ShadowResolution shadowResolution { get; set; } = ShadowResolution.High;
        public static ShadowmaskMode shadowmaskMode { get; set; } = ShadowmaskMode.DistanceShadowmask;
        // Mipmap streaming's settings of the active quality level (a script's value stays until
        // the next level is applied; tests/projects/mipstreaming).
        static bool s_StreamingMipmapsActive;
        static float s_StreamingMipmapsMemoryBudget = 512f;
        static int s_StreamingMipmapsMaxLevelReduction = 2;

        public static bool streamingMipmapsActive
        {
            get => s_StreamingMipmapsActive;
            set
            {
                s_StreamingMipmapsActive = value;
                TextureStreamingManager.SetFeatureEnabled(value);
            }
        }

        public static float streamingMipmapsMemoryBudget
        {
            get => s_StreamingMipmapsMemoryBudget;
            set
            {
                s_StreamingMipmapsMemoryBudget = value;
                TextureStreamingManager.SetMemoryBudget(value);
            }
        }

        public static int streamingMipmapsRenderersPerFrame { get; set; } = 512;

        public static int streamingMipmapsMaxLevelReduction
        {
            get => s_StreamingMipmapsMaxLevelReduction;
            set
            {
                s_StreamingMipmapsMaxLevelReduction = value;
                TextureStreamingManager.SetMaxLevelReduction(value);
            }
        }

        public static bool streamingMipmapsAddAllCameras { get; set; } = true;
        public static int streamingMipmapsMaxFileIORequests { get; set; } = 1024;
        public static float shadowNearPlaneOffset { get; set; } = 3f;
        public static float shadowCascade2Split { get; set; } = 1f / 3f;
        public static Vector3 shadowCascade4Split { get; set; } = new Vector3(0.06666667f, 0.2f, 0.46666667f);
        static int s_GlobalTextureMipmapLimit;

        /// <summary>How many top mips the textures that follow the limit drop (each at most its
        /// own <see cref="Texture2D.activeMipmapLimit"/>). A negative limit reads 0, and a limit a
        /// script sets is kept by the active level: selecting that level again gives it back
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/mipmaplimit limitNeg,
        /// afterSetLevel1; other settings' setters are not measured so).</summary>
        public static int globalTextureMipmapLimit
        {
            get => s_GlobalTextureMipmapLimit;
            set
            {
                s_GlobalTextureMipmapLimit = Math.Max(0, value);
                if (s_LevelSettings != null && s_Level >= 0 && s_Level < s_LevelSettings.Count && s_LevelSettings[s_Level] is { } level)
                    level["globalTextureMipmapLimit"] = System.Text.Json.JsonSerializer.SerializeToElement(s_GlobalTextureMipmapLimit);
                Texture.SetActiveMipmapLimit(s_GlobalTextureMipmapLimit);
            }
        }

        [global::System.@ObsoleteAttribute("masterTextureLimit has been deprecated. Use globalTextureMipmapLimit instead (UnityUpgradable) -> globalTextureMipmapLimit", false)]
        public static int masterTextureLimit { get => globalTextureMipmapLimit; set => globalTextureMipmapLimit = value; }
        public static AnisotropicFiltering anisotropicFiltering { get => Texture.anisotropicFiltering; set => Texture.anisotropicFiltering = value; }
        public static bool softParticles { get; set; }
        public static bool softVegetation { get; set; }
        public static bool realtimeReflectionProbes { get; set; }
        public static bool billboardsFaceCameraPosition { get; set; }
        /// <summary>Details at random points of their samples instead of the R2 sequence's.</summary>
        public static bool useLegacyDetailDistribution { get; set; }
        /// <summary>Which terrain settings the level overrides for terrains that do not ignore
        /// quality settings, and the values it gives them.</summary>
        public static TerrainQualityOverrides terrainQualityOverrides { get; set; }
        public static float terrainPixelError { get; set; } = 1f;
        public static float terrainDetailDensityScale { get; set; } = 1f;
        public static float terrainBasemapDistance { get; set; } = 1000f;
        public static float terrainDetailDistance { get; set; } = 80f;
        public static float terrainTreeDistance { get; set; } = 5000f;
        public static float terrainBillboardStart { get; set; } = 50f;
        public static float terrainFadeLength { get; set; } = 5f;
        public static float terrainMaxTrees { get; set; } = 50f;
        public static int particleRaycastBudget { get; set; } = 4096;
        public static int realtimeGICPUUsage { get; set; } = 25;
        public static SkinWeights skinWeights { get; set; } = SkinWeights.FourBones;
        public static int asyncUploadTimeSlice { get; set; } = 2;
        public static int asyncUploadBufferSize { get; set; } = 16;
        public static bool asyncUploadPersistentBuffer { get; set; } = true;
        public static float resolutionScalingFixedDPIFactor { get; set; } = 1f;
        static string[] s_Names = { "Default" };
        public static string[] names => s_Names;
        internal static void Internal_SetNames(string[] value) => s_Names = value;
        public static int count => names.Length;
        static int s_Level;

        /// <summary>Per level, its settings as the project's QualitySettings asset has them.</summary>
        internal static List<Dictionary<string, System.Text.Json.JsonElement>> s_LevelSettings;

        public static event Action<int, int> activeQualityLevelChanged;

        public static int GetQualityLevel() => s_Level;

        public static void SetQualityLevel(int index) => SetQualityLevel(index, true);

        /// <summary>Selects the project's initial quality level during host boot before game
        /// assemblies are loaded, without resolving render pipeline assets.</summary>
        internal static void Internal_SetInitialQualityLevel(int index)
        {
            s_Level = Mathf.Clamp(index, 0, names.Length - 1);
            ApplyLevel(s_Level);
        }

        /// <summary>Selects a level and takes its settings; the change is announced when the level
        /// differs.</summary>
        public static void SetQualityLevel(int index, [Internal.DefaultValue("true")] bool applyExpensiveChanges)
        {
            int previous = s_Level;
            s_Level = Mathf.Clamp(index, 0, names.Length - 1);
            ApplyLevel(s_Level);
            Unbound.Runtime.GfxStream.SyncDefaultRenderingLayer();
            if (previous != s_Level) activeQualityLevelChanged?.Invoke(previous, s_Level);
        }

        static void ApplyLevel(int level)
        {
            if (s_LevelSettings == null || level < 0 || level >= s_LevelSettings.Count || s_LevelSettings[level] == null) return;
            var d = s_LevelSettings[level];
            float F(string key, float fallback) =>
                d.TryGetValue(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetSingle() : fallback;
            int I(string key, int fallback) => (int)F(key, fallback);
            bool B(string key, bool fallback) => F(key, fallback ? 1 : 0) != 0;
            pixelLightCount = I("pixelLightCount", pixelLightCount);
            shadows = (ShadowQuality)I("shadows", (int)shadows);
            shadowResolution = (ShadowResolution)I("shadowResolution", (int)shadowResolution);
            shadowProjection = (ShadowProjection)I("shadowProjection", (int)shadowProjection);
            shadowCascades = I("shadowCascades", shadowCascades);
            shadowDistance = F("shadowDistance", shadowDistance);
            shadowNearPlaneOffset = F("shadowNearPlaneOffset", shadowNearPlaneOffset);
            shadowCascade2Split = F("shadowCascade2Split", shadowCascade2Split);
            if (d.TryGetValue("shadowCascade4Split", out var split) && split.ValueKind == System.Text.Json.JsonValueKind.Array && split.GetArrayLength() == 3)
                shadowCascade4Split = new Vector3(split[0].GetSingle(), split[1].GetSingle(), split[2].GetSingle());
            shadowmaskMode = (ShadowmaskMode)I("shadowmaskMode", (int)shadowmaskMode);
            streamingMipmapsActive = B("streamingMipmapsActive", streamingMipmapsActive);
            streamingMipmapsMemoryBudget = F("streamingMipmapsMemoryBudget", streamingMipmapsMemoryBudget);
            streamingMipmapsRenderersPerFrame = I("streamingMipmapsRenderersPerFrame", streamingMipmapsRenderersPerFrame);
            streamingMipmapsMaxLevelReduction = I("streamingMipmapsMaxLevelReduction", streamingMipmapsMaxLevelReduction);
            streamingMipmapsAddAllCameras = B("streamingMipmapsAddAllCameras", streamingMipmapsAddAllCameras);
            streamingMipmapsMaxFileIORequests = I("streamingMipmapsMaxFileIORequests", streamingMipmapsMaxFileIORequests);
            skinWeights = (SkinWeights)I("skinWeights", (int)skinWeights);
            globalTextureMipmapLimit = I("globalTextureMipmapLimit", globalTextureMipmapLimit);
            if (d.TryGetValue("textureMipmapLimitSettings", out var groups) && groups.ValueKind == System.Text.Json.JsonValueKind.Array && groups.GetArrayLength() > 0
                && !Unbound.Runtime.Compat.MipmapLimitGroupsMeasured)
            {
                Unbound.Runtime.Stubs.Ignored("QualitySettings texture mipmap limit groups", "are not modelled: a texture of a group follows the global texture mipmap limit");
            }
            anisotropicFiltering = (AnisotropicFiltering)I("anisotropicTextures", (int)anisotropicFiltering);
            antiAliasing = I("antiAliasing", antiAliasing);
            softParticles = B("softParticles", softParticles);
            softVegetation = B("softVegetation", softVegetation);
            realtimeReflectionProbes = B("realtimeReflectionProbes", realtimeReflectionProbes);
            billboardsFaceCameraPosition = B("billboardsFaceCameraPosition", billboardsFaceCameraPosition);
            useLegacyDetailDistribution = B("useLegacyDetailDistribution", useLegacyDetailDistribution);
            terrainQualityOverrides = (TerrainQualityOverrides)I("terrainQualityOverrides", (int)terrainQualityOverrides);
            terrainPixelError = F("terrainPixelError", terrainPixelError);
            terrainDetailDensityScale = F("terrainDetailDensityScale", terrainDetailDensityScale);
            terrainBasemapDistance = F("terrainBasemapDistance", terrainBasemapDistance);
            terrainDetailDistance = F("terrainDetailDistance", terrainDetailDistance);
            terrainTreeDistance = F("terrainTreeDistance", terrainTreeDistance);
            terrainBillboardStart = F("terrainBillboardStart", terrainBillboardStart);
            terrainFadeLength = F("terrainFadeLength", terrainFadeLength);
            terrainMaxTrees = F("terrainMaxTrees", terrainMaxTrees);
            vSyncCount = I("vSyncCount", vSyncCount);
            realtimeGICPUUsage = I("realtimeGICPUUsage", realtimeGICPUUsage);
            lodBias = F("lodBias", lodBias);
            maximumLODLevel = I("maximumLODLevel", maximumLODLevel);
            particleRaycastBudget = I("particleRaycastBudget", particleRaycastBudget);
            asyncUploadTimeSlice = I("asyncUploadTimeSlice", asyncUploadTimeSlice);
            asyncUploadBufferSize = I("asyncUploadBufferSize", asyncUploadBufferSize);
            asyncUploadPersistentBuffer = B("asyncUploadPersistentBuffer", asyncUploadPersistentBuffer);
            resolutionScalingFixedDPIFactor = F("resolutionScalingFixedDPIFactor", resolutionScalingFixedDPIFactor);
        }

        static readonly Dictionary<int, RenderPipelineAsset> s_Pipelines = new Dictionary<int, RenderPipelineAsset>();

        internal static void ClearPipelineCache() => s_Pipelines.Clear();

        /// <summary>The current level's pipeline asset (null: the default one).</summary>
        public static RenderPipelineAsset renderPipeline
        {
            get => s_Level < names.Length ? GetRenderPipelineAssetAt(s_Level) : null;
            set
            {
                s_Pipelines[s_Level] = value;
                Unbound.Runtime.GfxStream.SyncDefaultRenderingLayer();
            }
        }

        public static RenderPipelineAsset GetRenderPipelineAssetAt(int index)
        {
            if (index < 0 || index >= names.Length) throw new IndexOutOfRangeException($"{nameof(index)} is out of range [0..{names.Length}[");
            if (!s_Pipelines.TryGetValue(index, out var asset))
            {
                var levels = GraphicsSettings.Project.QualityLevels;
                asset = index < levels.Count ? GraphicsSettings.LoadRef<RenderPipelineAsset>(levels[index]) : null;
                s_Pipelines[index] = asset;
            }
            return asset;
        }

        public static void IncreaseLevel() => SetQualityLevel(s_Level + 1);
        public static void IncreaseLevel([Internal.DefaultValue("false")] bool applyExpensiveChanges) => IncreaseLevel();
        public static void DecreaseLevel() => SetQualityLevel(s_Level - 1);
        public static void DecreaseLevel([Internal.DefaultValue("false")] bool applyExpensiveChanges) => DecreaseLevel();

        /// <summary>Every quality level from ProjectSettings/QualitySettings.asset (including those
        /// excluded for the current platform), used by platform-wide queries.</summary>
        internal static List<(string Name, (string Guid, long FileId)? Pipeline, string[] ExcludedPlatforms)> s_AllLevels;

        internal static void Internal_SetAllLevels(List<(string Name, (string Guid, long FileId)? Pipeline, string[] ExcludedPlatforms)> levels) =>
            s_AllLevels = levels;

        static bool IsExcludedForPlatform(string[] excluded, string buildTargetGroupName)
        {
            if (excluded == null || excluded.Length == 0 || string.IsNullOrEmpty(buildTargetGroupName)) return false;
            for (int i = 0; i < excluded.Length; i++)
                if (string.Equals(excluded[i], buildTargetGroupName, StringComparison.Ordinal))
                    return true;
            return false;
        }

        static int AllLevelCount => s_AllLevels != null ? s_AllLevels.Count : names.Length;

        static bool LevelActiveForPlatform(int index, string buildTargetGroupName) =>
            s_AllLevels == null || !IsExcludedForPlatform(s_AllLevels[index].ExcludedPlatforms, buildTargetGroupName);

        /// <summary>Indices of all quality levels active for <paramref name="buildTargetGroupName"/>
        /// (those whose excludedTargetPlatforms do not contain that exact name).</summary>
        public static int[] GetActiveQualityLevelsForPlatform(string buildTargetGroupName)
        {
            int total = AllLevelCount;
            var active = new List<int>(total);
            for (int i = 0; i < total; i++)
                if (LevelActiveForPlatform(i, buildTargetGroupName)) active.Add(i);
            return active.ToArray();
        }

        /// <summary>Count of quality levels active for <paramref name="buildTargetGroupName"/>
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/graphicscore qs.count.*).</summary>
        public static int GetActiveQualityLevelsForPlatformCount(string buildTargetGroupName)
        {
            int total = AllLevelCount;
            int active = 0;
            for (int i = 0; i < total; i++)
                if (LevelActiveForPlatform(i, buildTargetGroupName)) active++;
            return active;
        }

        internal static ScriptableObject[] InternalGetRenderPipelineAssetsForPlatform(string buildTargetGroupName)
        {
            int total = AllLevelCount;
            var result = new List<ScriptableObject>(total);
            for (int i = 0; i < total; i++)
            {
                if (!LevelActiveForPlatform(i, buildTargetGroupName)) continue;
                RenderPipelineAsset asset;
                if (s_AllLevels != null)
                {
                    asset = GraphicsSettings.LoadRef<RenderPipelineAsset>(s_AllLevels[i].Pipeline);
                }
                else
                {
                    var levels = GraphicsSettings.Project.QualityLevels;
                    asset = i < levels.Count ? GraphicsSettings.LoadRef<RenderPipelineAsset>(levels[i]) : null;
                }
                result.Add(asset);
            }
            return result.ToArray();
        }

        public static void GetRenderPipelineAssetsForPlatform<T>(string buildTargetGroupName, out HashSet<T> uniqueRenderPipelineAssets) where T : RenderPipelineAsset =>
            GetRenderPipelineAssetsForPlatform(buildTargetGroupName, out uniqueRenderPipelineAssets, out _);

        /// <summary>Unique render pipeline assets of type <typeparamref name="T"/> across all quality
        /// levels active for <paramref name="buildTargetGroupName"/>, and whether every active level
        /// overrides with a non-null <typeparamref name="T"/> (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/graphicscore qs.rp*).</summary>
        public static void GetRenderPipelineAssetsForPlatform<T>(string buildTargetGroupName, out HashSet<T> uniqueRenderPipelineAssets, out bool allLevelsAreOverridden) where T : RenderPipelineAsset
        {
            allLevelsAreOverridden = true;
            uniqueRenderPipelineAssets = new HashSet<T>();
            foreach (var asset in InternalGetRenderPipelineAssetsForPlatform(buildTargetGroupName))
            {
                if (asset is T typed && typed != null) uniqueRenderPipelineAssets.Add(typed);
                else allLevelsAreOverridden = false;
            }
        }
    }

}
