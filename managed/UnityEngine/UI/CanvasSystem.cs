using System;
using System.Collections.Generic;
using UnityEngine;

namespace Unbound.Runtime
{
    /// <summary>
    /// Canvases: drives root canvas rects from the screen or their camera, sends willRenderCanvases
    /// (when uGUI rebuilds layouts and meshes), and turns CanvasRenderers into draws: overlay
    /// canvases on top of everything by sorting order, camera and world canvases inside their
    /// cameras' transparent queue; within a canvas, hierarchy order.
    /// </summary>
    internal sealed partial class CanvasSystem : FrameBuilder.IDrawSource
    {
        static readonly CanvasSystem s_Instance = new CanvasSystem();
        internal static CanvasSystem Instance => s_Instance;
        static readonly List<Canvas> s_Canvases = new List<Canvas>();
        internal static IReadOnlyList<Canvas> AllCanvases => s_Canvases;
        static Material s_DefaultMaterial;
        static readonly Vector3[] s_Corners = new Vector3[4];
        static long s_RegistrationOrder;
        static readonly Dictionary<Canvas, long> s_Order = new Dictionary<Canvas, long>();
        static readonly List<Canvas> s_SortedCanvases = new List<Canvas>();
        static readonly List<Canvas> s_OverlayBuffer = new List<Canvas>();
        static readonly Comparison<Canvas> s_MeasuredOrder = CompareMeasuredOrder;
        static bool s_RenderOrderDirty = true;
        static int s_ActiveSortingCount;
        static readonly int s_AlphaTexProperty = Shader.PropertyToID("_AlphaTex");

        internal static void MarkRenderOrderDirty() => s_RenderOrderDirty = true;

        static CanvasSystem()
        {
            FrameBuilder.Sources.Add(s_Instance);
            PlayerLoopDriver.Register(typeof(UnityEngine.PlayerLoop.EarlyUpdate.UpdateCanvasRectTransform), DriveRootRects);
            PlayerLoopDriver.Register(typeof(UnityEngine.PlayerLoop.PostLateUpdate.PlayerUpdateCanvases), UpdateCanvases);
        }

        static Material s_Etc1Material;

        /// <summary>Forgets the cached default and ETC1 canvas materials (tests that stand in for
        /// the built-in UI shaders).</summary>
        internal static void ForgetCanvasMaterialsForTests()
        {
            s_Etc1Material = null;
            s_DefaultMaterial = null;
        }

        /// <summary>Canvas.GetETC1SupportedCanvasMaterial: a material of its own, "ETC1 Supported UI
        /// Material" with UI/DefaultETC1, the same object on every call (matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/uialphaborders etc1Material*).</summary>
        internal static Material Etc1Material
        {
            get
            {
                if (s_Etc1Material == null)
                {
                    using (ObjectRegistry.AsAssets())
                        s_Etc1Material = new Material(Shader.Find("UI/DefaultETC1")) { name = "ETC1 Supported UI Material" };
                    s_Etc1Material.IsPersistentAsset = true;
                }
                return s_Etc1Material;
            }
        }

        internal static Material DefaultMaterial
        {
            get
            {
                if (s_DefaultMaterial == null)
                {
                    using (ObjectRegistry.AsAssets())
                        s_DefaultMaterial = new Material(Shader.Find("UI/Default")) { name = "Default UI Material" };
                    s_DefaultMaterial.IsPersistentAsset = true;
                }
                return s_DefaultMaterial;
            }
        }

        internal static void Register(Canvas canvas)
        {
            if (!s_Canvases.Contains(canvas))
            {
                s_Canvases.Add(canvas);
                s_Order[canvas] = s_RegistrationOrder++;
            }
            s_RenderOrderDirty = true;
        }

        internal static void Unregister(Canvas canvas)
        {
            s_Canvases.Remove(canvas);
            s_Order.Remove(canvas);
            s_RenderOrder.Remove(canvas);
            s_SortedCanvases.Remove(canvas);
            s_OverlayBuffer.Remove(canvas);
            s_RenderOrderDirty = true;
        }

        internal static void MarkLayoutDirty(Canvas canvas) => DriveRootRect(canvas);

        static float CameraDepth(Canvas canvas)
        {
            var cam = canvas.rootCanvas.m_Camera;
            return cam != null ? cam.transform.InverseTransformPoint(canvas.transform.position).z : 0f;
        }

        static int CompareMeasuredOrder(Canvas a, Canvas b)
        {
            var modeA = a.renderMode;
            var modeB = b.renderMode;
            int c = ((int)modeA).CompareTo((int)modeB);
            if (c != 0) return c;
            if (modeA == RenderMode.ScreenSpaceOverlay)
            {
                c = a.sortingOrder.CompareTo(b.sortingOrder);
                if (c != 0) return c;
            }
            else if (modeA == RenderMode.ScreenSpaceCamera)
            {
                c = b.rootCanvas.m_PlaneDistance.CompareTo(a.rootCanvas.m_PlaneDistance);
                if (c != 0) return c;
                c = CameraDepth(b).CompareTo(CameraDepth(a));
                if (c != 0) return c;
            }
            return a.m_InstanceID.CompareTo(b.m_InstanceID);
        }

        /// <summary>Computes <c>Canvas.renderOrder</c> across all active sorting canvases (roots
        /// and enabled <c>overrideSorting</c> nested canvases) as Unity 6000.0.71f1 does
        /// (tests/projects/canvasrenderorder): grouped by render mode (Overlay, ScreenSpaceCamera,
        /// WorldSpace), then sortingOrder ascending for Overlay or planeDistance and camera-space
        /// depth descending for ScreenSpaceCamera, then instance ID ascending. Inactive, disabled,
        /// and non-overriding nested canvases receive <see cref="s_ActiveSortingCount"/>.</summary>
        static void EnsureRenderOrder()
        {
            if (!s_RenderOrderDirty) return;
            s_SortedCanvases.Clear();
            s_RenderOrder.Clear();
            for (int i = 0; i < s_Canvases.Count; i++)
            {
                var canvas = s_Canvases[i];
                if (canvas == null || canvas.m_Destroyed || !canvas.IsActiveAndEnabledNoThrow) continue;
                if (!canvas.m_OverrideSorting && !canvas.isRootCanvas) continue;
                s_SortedCanvases.Add(canvas);
            }
            s_SortedCanvases.Sort(s_MeasuredOrder);
            s_ActiveSortingCount = s_SortedCanvases.Count;
            for (int i = 0; i < s_ActiveSortingCount; i++)
                s_RenderOrder[s_SortedCanvases[i]] = i;
            s_RenderOrderDirty = false;
        }

        /// <summary><c>Canvas.renderOrder</c>: on Unity 6000.0, the canvas's place among all active
        /// sorting canvases (or their count when inactive, disabled, or non-overriding); on
        /// unmeasured releases, the overlay drawing order index.</summary>
        internal static int RenderOrderOf(Canvas canvas)
        {
            if (Compat.CanvasRenderOrderMeasured)
            {
                EnsureRenderOrder();
                return canvas != null && s_RenderOrder.TryGetValue(canvas, out var measured) ? measured : s_ActiveSortingCount;
            }
            return s_RenderOrder.TryGetValue(canvas, out var order) ? order : s_Canvases.IndexOf(canvas);
        }

        internal static void SendWillRenderCanvases()
        {
            Canvas.InvokePreWillRender();
            Canvas.InvokeWillRender();
        }

        /// <summary>The frame's canvas update: willRenderCanvases, then the renderers' depths
        /// (<c>Canvas.ForceUpdateCanvases</c> sends the events only and numbers nothing, as
        /// measured: tests/projects/uidepth <c>forced.now</c>).</summary>
        static void UpdateCanvases()
        {
            s_RenderOrderDirty = true;
            SendWillRenderCanvases();
            UpdateDepths();
        }

        static readonly List<Canvas> s_DriveScratch = new List<Canvas>();
        static readonly List<Canvas> s_CameraCanvasesScratch = new List<Canvas>();
        static readonly List<Canvas> s_OverlayFallbackScratch = new List<Canvas>();
        static readonly Comparison<Canvas> s_CompareCanvases = CompareCanvases;

        static int CompareCanvases(Canvas a, Canvas b)
        {
            int c = a.cachedSortingLayerValue.CompareTo(b.cachedSortingLayerValue);
            if (c != 0) return c;
            c = a.sortingOrder.CompareTo(b.sortingOrder);
            if (c != 0) return c;
            // Nested canvases draw after their root at equal order.
            c = Depth(a).CompareTo(Depth(b));
            if (c != 0) return c;
            // Then the farther canvas first (games order their overlay screens by z).
            c = b.transform.position.z.CompareTo(a.transform.position.z);
            return c != 0 ? c : s_Order[a].CompareTo(s_Order[b]);
        }

        internal static void DriveRootRects()
        {
            int count = s_Canvases.Count;
            if (count == 0) return;
            s_DriveScratch.Clear();
            s_DriveScratch.AddRange(s_Canvases);
            try
            {
                for (int i = 0; i < s_DriveScratch.Count; i++)
                {
                    var canvas = s_DriveScratch[i];
                    if (!canvas || !canvas.isActiveAndEnabled) continue;
                    DriveRootRect(canvas);
                    if (Compat.CanvasRenderOrderMeasured && canvas.renderMode == RenderMode.ScreenSpaceCamera)
                        s_RenderOrderDirty = true;
                }
            }
            finally
            {
                s_DriveScratch.Clear();
            }
        }

        /// <summary>Overlay and camera canvases cover the screen: their rect is the screen size divided
        /// by the scale factor, placed in front of the camera (or in pixel space).</summary>
        static void DriveRootRect(Canvas canvas)
        {
            if (canvas == null || canvas.m_Destroyed || !canvas.isActiveAndEnabled) return;
            if (!(canvas.transform is RectTransform drivenRect)) return;
            if (!canvas.isRootCanvas) return;
            if (canvas.m_RenderMode == RenderMode.WorldSpace)
            {
                if (drivenRect.m_DrivenBy == canvas) { drivenRect.m_DrivenBy = null; drivenRect.m_DrivenProperties = DrivenTransformProperties.None; }
                return;
            }
            if (!(canvas.transform is RectTransform rect)) return;
            float scale = canvas.m_ScaleFactor;
            var camera = canvas.m_RenderMode == RenderMode.ScreenSpaceCamera ? canvas.m_Camera : null;
            var pixels = camera != null ? camera.pixelRect : new Rect(0, 0, Screen.width, Screen.height);
            var size = new Vector2(pixels.width / scale, pixels.height / scale);
            rect.m_DrivenBy = canvas;
            rect.m_DrivenProperties = DrivenTransformProperties.All;
            // The hierarchy below is marked changed only when a driven value changes: marking it
            // every frame re-ran every child rect's change test (most of an idle UI frame).
            // Driven root-canvas layout updates each backing field and notifies dimension listeners
            // without dirtying the RectTransform or running callbacks inside QuietScope
            // (matches Unity 6000.0.71f1: tests/projects/canvaslifecycle).
            var before = (rect.m_AnchorMin, rect.m_AnchorMax, rect.m_Pivot, rect.m_SizeDelta, rect.m_LocalRotation, rect.m_LocalScale, rect.m_LocalPosition, rect.m_AnchoredPosition);
            SetDriven(rect, ref rect.m_AnchorMin, Vector2.zero);
            SetDriven(rect, ref rect.m_AnchorMax, Vector2.zero);
            SetDriven(rect, ref rect.m_Pivot, new Vector2(0.5f, 0.5f));
            SetDriven(rect, ref rect.m_SizeDelta, size);
            if (camera == null)
            {
                SetWorldPose(rect, new Vector3(pixels.x + pixels.width / 2f, pixels.y + pixels.height / 2f, 0f),
                    Quaternion.identity, scale);
            }
            else
            {
                var ct = camera.transform;
                float distance = canvas.m_PlaneDistance;
                float height = camera.orthographic
                    ? camera.orthographicSize * 2f
                    : 2f * distance * Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad);
                float unit = height / size.y;
                SetWorldPose(rect, ct.position + ct.forward * distance, ct.rotation, unit);
            }
            var after = (rect.m_AnchorMin, rect.m_AnchorMax, rect.m_Pivot, rect.m_SizeDelta, rect.m_LocalRotation, rect.m_LocalScale, rect.m_LocalPosition, rect.m_AnchoredPosition);
            if (!before.Equals(after))
            {
                if (canvas.m_RenderMode == RenderMode.ScreenSpaceCamera) MarkRenderOrderDirty();
                rect.MarkChanged(layoutChanged: true, deferDirty: false);
            }
            // A root update also releases the driver of canvases which have become nested.
            if (s_Canvases.Count > 1)
            {
                for (int i = 0; i < s_Canvases.Count; i++)
                {
                    var nested = s_Canvases[i];
                    if (nested != canvas && nested.rootCanvas == canvas) ReleaseNestedDriver(nested);
                }
            }
        }

        static void SetDriven(RectTransform rect, ref Vector2 field, Vector2 value)
        {
            if (field == value) return;
            field = value;
            rect.DimensionsChanged();
        }

        static void ReleaseNestedDriver(Canvas canvas)
        {
            if (canvas.transform is RectTransform rect && rect.m_DrivenBy == canvas)
            {
                rect.m_DrivenBy = null;
                rect.m_DrivenProperties = DrivenTransformProperties.None;
            }
        }

        static void SetWorldPose(RectTransform rect, Vector3 world, Quaternion rotation, float scale)
        {
            var parent = rect.m_Parent;
            var local = parent == null ? world : parent.worldToLocalMatrix.MultiplyPoint3x4(world);
            var reference = rect.AnchorReference();
            rect.m_AnchoredPosition = new Vector2(local.x - reference.x, local.y - reference.y);
            rect.m_LocalPosition = local;
            if (parent == null)
            {
                rect.m_LocalRotation = rotation;
                rect.m_LocalScale = Vector3.one * scale;
            }
            else
            {
                var parentScale = parent.lossyScale;
                rect.m_LocalRotation = QuaternionMath.Normalize(Transform.ReflectRotation(Quaternion.Inverse(parent.rotation) * rotation, parentScale));
                // Unity projects the parent's basis onto the requested world rotation before
                // solving the scale. Dividing by parent.lossyScale fails under rotated,
                // non-uniform scale because that basis contains shear.
                var basis = Matrix4x4.Rotate(Quaternion.Inverse(rotation)) * parent.localToWorldMatrix * Matrix4x4.Rotate(rect.m_LocalRotation);
                rect.m_LocalScale = new Vector3(scale / basis.m00, scale / basis.m11, scale / basis.m22);
            }
        }

        /// <summary>Canvases drawn on their own: roots and nested canvases that override sorting.</summary>
        static List<Canvas> DrawnOverlayCanvasesFallback()
        {
            var list = s_OverlayFallbackScratch;
            list.Clear();
            bool measured = Compat.CanvasRenderOrderMeasured;
            for (int i = 0; i < s_Canvases.Count; i++)
            {
                var canvas = s_Canvases[i];
                if (!canvas || !canvas.isActiveAndEnabled) continue;
                var cgo = canvas.m_GameObject;
                if (cgo != null && (cgo.EffectiveSceneCullingMask & SceneConstants.GameViewObjects) == 0UL) continue;
                if ((!measured || !canvas.m_OverrideSorting) && UnderDisabledCanvas(canvas)) continue;
                var root = canvas.rootCanvas;
                if (canvas != root && !canvas.m_OverrideSorting) continue;
                if (root.m_RenderMode != RenderMode.ScreenSpaceOverlay &&
                    !(root.m_RenderMode == RenderMode.ScreenSpaceCamera && root.m_Camera == null)) continue;
                list.Add(canvas);
            }
            if (list.Count > 1) list.Sort(s_CompareCanvases);
            return list;
        }

        internal static List<Canvas> DrawnCameraCanvases(Camera targetCamera)
        {
            var list = s_CameraCanvasesScratch;
            list.Clear();
            bool measured = Compat.CanvasRenderOrderMeasured;
            bool isSceneView = targetCamera != null && targetCamera.cameraType == CameraType.SceneView;
            ulong camSceneMask = targetCamera != null ? targetCamera.EffectiveSceneCullingMask : SceneConstants.GameViewObjects;
            for (int i = 0; i < s_Canvases.Count; i++)
            {
                var canvas = s_Canvases[i];
                if (!canvas || !canvas.isActiveAndEnabled) continue;
                var cgo = canvas.m_GameObject;
                if (cgo != null && (cgo.EffectiveStageSceneCullingMask & camSceneMask) == 0UL) continue;
                if ((!measured || !canvas.m_OverrideSorting) && UnderDisabledCanvas(canvas)) continue;
                var root = canvas.rootCanvas;
                if (canvas != root && !canvas.m_OverrideSorting) continue;
                // Unity Editor's Scene View renders all active canvases (ScreenSpaceOverlay,
                // ScreenSpaceCamera, and WorldSpace) in 3D world space using their RectTransform
                // world matrix; Game and other cameras keep strictly WorldSpace and their own
                // ScreenSpaceCamera canvases.
                if (!isSceneView
                    && root.m_RenderMode != RenderMode.WorldSpace
                    && !(root.m_RenderMode == RenderMode.ScreenSpaceCamera && root.m_Camera == targetCamera)) continue;
                list.Add(canvas);
            }
            if (list.Count > 1) list.Sort(s_CompareCanvases);
            return list;
        }

        /// <summary>The overlay canvases drawn on their own, in drawing order (which is their
        /// <c>renderOrder</c>).</summary>
        internal static List<Canvas> OverlayCanvases()
        {
            if (Compat.CanvasRenderOrderMeasured)
            {
                EnsureRenderOrder();
                s_OverlayBuffer.Clear();
                for (int i = 0; i < s_SortedCanvases.Count; i++)
                {
                    var c = s_SortedCanvases[i];
                    if (c.renderMode != RenderMode.ScreenSpaceOverlay) break;
                    var cgo = c.m_GameObject;
                    if (cgo != null && (cgo.EffectiveSceneCullingMask & SceneConstants.GameViewObjects) == 0UL) continue;
                    s_OverlayBuffer.Add(c);
                }
                return s_OverlayBuffer;
            }
            var overlay = DrawnOverlayCanvasesFallback();
            for (int i = 0; i < overlay.Count; i++) s_RenderOrder[overlay[i]] = i;
            return overlay;
        }

        /// <summary>Each drawn canvas's place in the last frame's drawing order.</summary>
        static readonly Dictionary<Canvas, int> s_RenderOrder = new Dictionary<Canvas, int>();

        static int Depth(Canvas c)
        {
            int depth = 0;
            for (var t = c.transform.m_Parent; t != null; t = t.m_Parent) depth++;
            return depth;
        }

        /// <summary>The overlay canvases of Display 1, the one the Editor's Game view shows (measured:
        /// tests/projects/display, an overlay canvas on Display 2 is not drawn).</summary>
        public void CollectOverlayDraws(List<FrameBuilder.DrawItem> into)
        {
            foreach (var canvas in OverlayCanvases())
            {
                var root = canvas.rootCanvas;
                if ((root != null ? root : canvas).m_TargetDisplay != 0) continue;
                CollectCanvas(canvas, null, into);
            }
        }

        internal bool HasActiveCameraDraws(FrameBuilder.CameraContext camera)
        {
            if (camera.CanvasCopies <= 0 || camera.Camera == null) return false;
            var cameraCanvases = DrawnCameraCanvases(camera.Camera);
            int mask = camera.Camera.cullingMask;
            for (int ci = 0; ci < cameraCanvases.Count; ci++)
            {
                if ((mask & (1 << cameraCanvases[ci].m_GameObject.m_Layer)) != 0)
                    return true;
            }
            return false;
        }

        public void CollectCameraDraws(FrameBuilder.CameraContext camera, List<FrameBuilder.DrawItem> into)
        {
            // A Preview camera's scriptable culling draws no canvases unless UI geometry was
            // emitted for it; each emission draws them once more (Unbound.Runtime.Culling.EmitUI).
            if (camera.CanvasCopies <= 0) return;
            int first = into.Count;
            var cameraCanvases = DrawnCameraCanvases(camera.Camera);
            for (int ci = 0; ci < cameraCanvases.Count; ci++)
            {
                var canvas = cameraCanvases[ci];
                if ((camera.Camera.cullingMask & (1 << canvas.m_GameObject.m_Layer)) == 0)
                {
                    if (Trace.RenderDetailOn && Time.frameCount % 60 == 1)
                        Trace.Render($"  canvas '{canvas.name}' culled by camera '{camera.Camera.name}' (layer {canvas.m_GameObject.m_Layer})");
                    continue;
                }
                CollectCanvas(canvas, camera, into);
            }
            // The further copies draw the same geometry again, each copy after the one before where
            // the sort leaves them tied (the order between copies is unmeasured: one blended draw
            // over another of the same colour gives the same result either way).
            int count = into.Count - first;
            for (int copy = 1; copy < camera.CanvasCopies; copy++)
                for (int i = 0; i < count; i++)
                {
                    var item = into[first + i];
                    item.Sequence = FrameBuilder.NextSequence();
                    into.Add(item);
                }
        }

        void CollectCanvas(Canvas canvas, FrameBuilder.CameraContext camera, List<FrameBuilder.DrawItem> into)
        {
            int before = into.Count;
            CollectCanvasDraws(canvas, camera, into);
            if (Trace.RenderDetailOn && Time.frameCount % 60 == 1)
                Trace.Render($"  canvas '{canvas.name}' ({canvas.m_RenderMode}, camera '{camera?.Camera?.name ?? "overlay"}', layer {canvas.m_GameObject.m_Layer}, order {canvas.sortingOrder}): {into.Count - before} draws");
        }

        void CollectCanvasDraws(Canvas canvas, FrameBuilder.CameraContext camera, List<FrameBuilder.DrawItem> into)
        {
            var root = canvas.rootCanvas;
            int layer = canvas.cachedSortingLayerValue;
            int order = canvas.sortingOrder;
            int first = into.Count;
            s_HasDrawnBounds = false;
            // Nothing the walk does moves the root: its matrices once for the whole canvas.
            var placement = new RootPlacement(root.transform);
            if (m_Batches.HasEntries) m_Batches.Clear();
            float parentAlpha = InheritedAlphaAbove(canvas.transform.m_Parent);
            bool linearColorSpace = QualitySettings.activeColorSpace == ColorSpace.Linear;
            bool useAlphaBatches = CanvasRenderer.s_AlphaTextureCount > 0;
            bool isSceneView = camera != null && camera.Camera != null && camera.Camera.cameraType == CameraType.SceneView;
            ulong camSceneMask = isSceneView ? camera.Camera.EffectiveSceneCullingMask : SceneConstants.GameViewObjects;
            Walk(canvas.transform, canvas, placement, camera, into, layer, order, isCanvasRoot: true, parentAlpha, linearColorSpace, useAlphaBatches, isSceneView, camSceneMask);
            if (camera == null || first == into.Count) return;
            // Among the camera's draws a canvas sorts as one unit, at the centre of the bounds of
            // what it draws (not at its own transform): a canvas whose content lies behind its root
            // sorts behind (measured in Unity 6, tests/projects/sorting).
            float distance = FrameBuilder.Distance(camera, s_DrawnBounds.center);
            for (int i = first; i < into.Count; i++)
            {
                var item = into[i];
                item.Distance = distance;
                into[i] = item;
            }
        }

        /// <summary>The world bounds of the canvas being collected, so far.</summary>
        static Bounds s_DrawnBounds;
        static bool s_HasDrawnBounds;

        static void AddDrawnBounds(Bounds local, Matrix4x4 model)
        {
            var c = model.MultiplyPoint3x4(local.center);
            var e = local.extents;
            var x = model.MultiplyVector(new Vector3(e.x, 0f, 0f));
            var y = model.MultiplyVector(new Vector3(0f, e.y, 0f));
            var z = model.MultiplyVector(new Vector3(0f, 0f, e.z));
            var extents = new Vector3(
                Math.Abs(x.x) + Math.Abs(y.x) + Math.Abs(z.x),
                Math.Abs(x.y) + Math.Abs(y.y) + Math.Abs(z.y),
                Math.Abs(x.z) + Math.Abs(y.z) + Math.Abs(z.z));
            var world = new Bounds(c, extents * 2f);
            if (s_HasDrawnBounds) s_DrawnBounds.Encapsulate(world);
            else { s_DrawnBounds = world; s_HasDrawnBounds = true; }
        }

        /// <summary>Whether a canvas lies under a disabled one: nothing there is drawn, enabled
        /// canvases included (measured, 6000.0, tests/projects/sorting).</summary>
        static bool UnderDisabledCanvas(Canvas canvas)
        {
            for (var t = canvas.transform.m_Parent; t != null; t = t.m_Parent)
                foreach (var c in t.m_GameObject.m_Components)
                    if (c is Canvas parent && !parent.m_Destroyed && !parent.m_Enabled) return true;
            return false;
        }

        /// <summary>The root canvas's placement: the world matrix its draws carry and its inverse.</summary>
        readonly struct RootPlacement
        {
            internal readonly Matrix4x4 ToWorld, FromWorld;

            internal RootPlacement(Transform root)
            {
                ToWorld = root.localToWorldMatrix;
                FromWorld = root.worldToLocalMatrix;
            }
        }

        static float InheritedAlphaAbove(Transform parent)
        {
            float alpha = 1f;
            for (var t = parent; t != null; t = t.m_Parent)
            {
                var comps = t.m_GameObject.m_Components;
                for (int i = 0; i < comps.Count; i++)
                {
                    if (comps[i] is CanvasGroup g && g.m_Enabled && !g.m_Destroyed)
                    {
                        alpha *= g.m_Alpha;
                        if (g.m_IgnoreParentGroups) return alpha;
                    }
                }
            }
            return alpha;
        }

        void Walk(Transform t, Canvas canvas, in RootPlacement root, FrameBuilder.CameraContext camera, List<FrameBuilder.DrawItem> into,
            int layer, int order, bool isCanvasRoot, float parentAlpha, bool linearColorSpace, bool useAlphaBatches,
            bool isSceneView, ulong camSceneMask)
        {
            var go = t.m_GameObject;
            if (!go.m_IsActive) return;
            bool hiddenInSceneView = isSceneView && (go.EffectiveSceneCullingMask & camSceneMask) == 0UL;
            var comps = go.m_Components;
            int compCount = comps.Count;
            CanvasRenderer singleCr = null;
            bool multiCr = false;
            bool hasPop = false;
            float localGroupAlpha = 1f;
            bool ignoreParentGroups = false;
            bool stopGroups = false;
            for (int ci = 0; ci < compCount; ci++)
            {
                var c = comps[ci];
                if (!isCanvasRoot && c is Canvas nested && !nested.m_Destroyed)
                {
                    // A disabled nested canvas hides everything under it (measured, 6000.0).
                    if (!nested.m_Enabled) return;
                    // A nested canvas that sorts on its own is drawn separately.
                    if (nested.m_OverrideSorting) return;
                    // Color batching follows the nearest Canvas, independently of sorting.
                    canvas = nested;
                }
                else if (!stopGroups && c is CanvasGroup g && g.m_Enabled && !g.m_Destroyed)
                {
                    localGroupAlpha *= g.m_Alpha;
                    if (g.m_IgnoreParentGroups)
                    {
                        ignoreParentGroups = true;
                        stopGroups = true;
                    }
                }
                else if (!hiddenInSceneView && c is CanvasRenderer cr && !cr.m_Destroyed)
                {
                    if (singleCr == null) singleCr = cr;
                    else multiCr = true;
                    if (cr.m_PopMaterialCount != 0) hasPop = true;
                }
            }
            float groupAlpha = ignoreParentGroups ? localGroupAlpha : (localGroupAlpha == 1f ? parentAlpha : parentAlpha * localGroupAlpha);
            if (singleCr != null)
            {
                if (!multiCr)
                {
                    EmitRendererDraws(singleCr, t, canvas, in root, camera, into, layer, order, groupAlpha, linearColorSpace, useAlphaBatches);
                }
                else
                {
                    for (int ci = 0; ci < compCount; ci++)
                        if (comps[ci] is CanvasRenderer cr && !cr.m_Destroyed)
                            EmitRendererDraws(cr, t, canvas, in root, camera, into, layer, order, groupAlpha, linearColorSpace, useAlphaBatches);
                }
            }
            var children = t.m_Children;
            int childCount = children.Count;
            for (int i = 0; i < childCount; i++)
                Walk(children[i], canvas, in root, camera, into, layer, order, isCanvasRoot: false, groupAlpha, linearColorSpace, useAlphaBatches, isSceneView, camSceneMask);
            // A mask's pop instructions after its children: its mesh again with the materials that
            // undo its stencil (uGUI's Mask sets them; they write no colour). Without them a mask's
            // stencil stays for everything drawn after it.
            if (hasPop)
            {
                if (!multiCr)
                {
                    EmitRendererPopDraws(singleCr, t, canvas, in root, into, layer, order, groupAlpha, linearColorSpace);
                }
                else
                {
                    for (int ci = 0; ci < compCount; ci++)
                        if (comps[ci] is CanvasRenderer cr && !cr.m_Destroyed && cr.m_PopMaterialCount != 0)
                            EmitRendererPopDraws(cr, t, canvas, in root, into, layer, order, groupAlpha, linearColorSpace);
                }
            }
        }

        void EmitRendererDraws(CanvasRenderer cr, Transform t, Canvas canvas, in RootPlacement root, FrameBuilder.CameraContext camera,
            List<FrameBuilder.DrawItem> into, int layer, int order, float groupAlpha, bool linearColorSpace, bool useAlphaBatches)
        {
            if (cr.m_Cull || cr.m_Mesh == null || cr.m_MaterialCount == 0) return;
            // A renderer whose alpha (its own times its groups') is zero or less is never drawn,
            // cullTransparentMesh or not; the flag adds the test for all-transparent vertices
            // (6000.0.71f1, tests/projects/uitransparentcull).
            float alpha = cr.m_Color.a * groupAlpha;
            if (alpha <= 0f) return;
            if (cr.m_CullTransparentMesh && cr.IsMeshAllTransparent()) return;
            var color = new Color(cr.m_Color.r, cr.m_Color.g, cr.m_Color.b, alpha);
            bool alwaysGamma = canvas.m_VertexColorAlwaysGammaSpace;
            var model = root.ToWorld;
            var localToWorld = t.localToWorldMatrix;
            var canvasFromRenderer = root.FromWorld * localToWorld;
            long tPrep = StageProfile.BeginTimestamp();
            var preparedMesh = cr.PrepareCanvasMesh(color, linearColorSpace && !alwaysGamma, in canvasFromRenderer);
            if (tPrep != 0L) StageProfile.AddCanvasPrepTicks(System.Diagnostics.Stopwatch.GetTimestamp() - tPrep);
            ulong mesh = preparedMesh.Sync();
            ulong texture = cr.m_Texture != null ? TextureHandles.Of(cr.m_Texture) : 0;
            int submeshes = Math.Max(1, cr.m_Mesh.subMeshCount);
            if (camera != null) AddDrawnBounds(cr.m_Mesh.bounds, localToWorld);
            // Each material slot of each renderer is a draw of its own. A renderer with the same
            // single material and texture as an earlier one of the canvas takes that one's alpha
            // texture (see AlphaBatches).
            int matCount = cr.m_MaterialCount;
            for (int i = 0; i < matCount; i++)
            {
                // A destroyed material, which a renderer keeps until its Graphic gives it
                // another, draws nothing (6000.0.71f1, tests/projects/uitransparentcull
                // destroyed.*, modifier.*: a StencilMaterial entry removed by its only user);
                // destroyed pop materials are skipped alike below (unmeasured). An unset slot
                // draws the default UI material (unmeasured).
                var held = i < cr.m_Materials.Length ? cr.m_Materials[i] : null;
                if (!ReferenceEquals(held, null) && held == null) continue;
                var material = held ?? DefaultMaterial;
                var drawMaterial = cr.CanvasMaterial(material);
                var alphaTexture = useAlphaBatches ? m_Batches.AlphaFor(canvas, material, cr, matCount) : null;
                int submesh = Math.Min(i, submeshes - 1);
                Unbound.Runtime.Profiling.RenderStats.MeasureMesh(preparedMesh, submesh, 1, out long tris, out long verts);
                var mainTex = cr.m_Texture != null ? cr.m_Texture : (material.m_Textures.Count > 0 ? material.mainTexture : null);
                into.Add(new FrameBuilder.DrawItem
                {
                    Mesh = mesh,
                    CanvasDraw = true,
                    Submesh = submesh,
                    Triangles = tris,
                    Vertices = verts,
                    Material = drawMaterial,
                    Model = model,
                    Color = Color.white,
                    Properties = DrawProperties(cr, alwaysGamma, alphaTexture, mainTex, i),
                    MainTexture = texture,
                    Queue = material.renderQueue,
                    SortingLayer = layer,
                    SortingOrder = order,
                    Sequence = FrameBuilder.NextSequence(),
                });
            }
        }

        void EmitRendererPopDraws(CanvasRenderer cr, Transform t, Canvas canvas, in RootPlacement root,
            List<FrameBuilder.DrawItem> into, int layer, int order, float groupAlpha, bool linearColorSpace)
        {
            if (cr.m_Cull || cr.m_Mesh == null || cr.m_MaterialCount == 0) return;
            bool alwaysGamma = canvas.m_VertexColorAlwaysGammaSpace;
            var color = new Color(cr.m_Color.r, cr.m_Color.g, cr.m_Color.b, cr.m_Color.a * groupAlpha);
            var model = root.ToWorld;
            var canvasFromRenderer = root.FromWorld * t.localToWorldMatrix;
            var popMesh = cr.PrepareCanvasMesh(color, linearColorSpace && !alwaysGamma, in canvasFromRenderer);
            ulong mesh = popMesh.Sync();
            Unbound.Runtime.Profiling.RenderStats.MeasureMesh(popMesh, 0, 1, out long popTris, out long popVerts);
            ulong texture = cr.m_Texture != null ? TextureHandles.Of(cr.m_Texture) : 0;
            for (int i = 0; i < cr.m_PopMaterialCount && i < cr.m_PopMaterials.Length; i++)
            {
                var material = cr.m_PopMaterials[i];
                if (material == null) continue;
                var drawMaterial = cr.CanvasMaterial(material);
                var mainTex = cr.m_Texture != null ? cr.m_Texture : (material.m_Textures.Count > 0 ? material.mainTexture : null);
                into.Add(new FrameBuilder.DrawItem
                {
                    Mesh = mesh,
                    CanvasDraw = true,
                    Submesh = 0,
                    Triangles = popTris,
                    Vertices = popVerts,
                    Material = drawMaterial,
                    Model = model,
                    Color = Color.white,
                    Properties = DrawProperties(cr, alwaysGamma, cr.m_AlphaTexture, mainTex, cr.m_MaterialCount + i),
                    MainTexture = texture,
                    Queue = material.renderQueue,
                    SortingLayer = layer,
                    SortingOrder = order,
                    Sequence = FrameBuilder.NextSequence(),
                });
            }
        }

        /// <summary>A renderer's per-draw properties, with an alpha texture as <c>_AlphaTex</c>
        /// (CanvasRenderer.SetAlphaTexture, 6000.0 Scripting API: "passed to the Shader under the
        /// _AlphaTex property"), over the material's as its texture is over <c>_MainTex</c>.
        /// Without one nothing is passed and the material's own value, else the shader's default,
        /// is sampled (matches the Unity 6000.0.71f1 Editor, tests/projects/uialphaborders canvas:
        /// UI/DefaultETC1 with and without a material _AlphaTex).</summary>
        static readonly int s_TextureSampleAddProperty = Shader.PropertyToID("_TextureSampleAdd");
        static readonly object s_AlphaSampleAdd = new Vector4(1f, 1f, 1f, 0f);

        static Dictionary<int, object> DrawProperties(CanvasRenderer cr, bool alwaysGamma, Texture alphaTexture, Texture mainTexture, int drawSlot)
        {
            var properties = cr.CanvasProperties(alwaysGamma, drawSlot);
            bool alpha8 = mainTexture is Texture2D t2 && t2.format == TextureFormat.Alpha8;
            if (drawSlot == 0)
            {
                if (alphaTexture != null)
                {
                    properties[s_AlphaTexProperty] = alphaTexture;
                    cr.m_Slot0HasAlphaTex = true;
                }
                else if (cr.m_Slot0HasAlphaTex)
                {
                    properties.Remove(s_AlphaTexProperty);
                    cr.m_Slot0HasAlphaTex = false;
                }
                if (alpha8)
                {
                    if (!cr.m_Slot0HasSampleAdd)
                    {
                        properties[s_TextureSampleAddProperty] = s_AlphaSampleAdd;
                        cr.m_Slot0HasSampleAdd = true;
                    }
                }
                else if (cr.m_Slot0HasSampleAdd)
                {
                    properties.Remove(s_TextureSampleAddProperty);
                    cr.m_Slot0HasSampleAdd = false;
                }
            }
            else
            {
                if (alphaTexture != null) properties[s_AlphaTexProperty] = alphaTexture;
                else properties.Remove(s_AlphaTexProperty);
                if (alpha8) properties[s_TextureSampleAddProperty] = s_AlphaSampleAdd;
                else properties.Remove(s_TextureSampleAddProperty);
            }
            return properties;
        }

        /// <summary>The alpha textures a canvas walk has given batches. Renderers under one canvas
        /// with the same single material, texture and rect clipping draw with the alpha texture of
        /// the first of them, whatever the others set and whatever is drawn between them, overlapping
        /// draws included, and clipped by one RectMask2D (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/uialphaborders canvas `shared*` and batches `apart.*`, `over.*`, `mask.*`).
        /// "First" is in drawing order; in every measured case it is also the shallowest, so the
        /// canvas's depth order is not told apart. Unmeasured: renderers with another clip rect or
        /// softness (they keep their own) and stencil Masks' pop draws between them.</summary>
        sealed class AlphaBatches
        {
            readonly struct Key : IEquatable<Key>
            {
                readonly Canvas m_Canvas;
                readonly Material m_Material;
                readonly Texture m_Texture;
                readonly bool m_Clipped;
                readonly Rect m_ClipRect;
                readonly Vector2 m_Softness;

                internal Key(Canvas canvas, Material material, CanvasRenderer cr)
                {
                    m_Canvas = canvas;
                    m_Material = material;
                    m_Texture = cr.m_Texture;
                    m_Clipped = cr.m_HasRectClipping;
                    m_ClipRect = m_Clipped ? cr.m_ClipRect : default;
                    m_Softness = m_Clipped ? cr.m_ClippingSoftness : default;
                }

                public bool Equals(Key other) => ReferenceEquals(m_Canvas, other.m_Canvas) && ReferenceEquals(m_Material, other.m_Material)
                    && ReferenceEquals(m_Texture, other.m_Texture) && m_Clipped == other.m_Clipped
                    && m_ClipRect == other.m_ClipRect && m_Softness == other.m_Softness;

                public override bool Equals(object obj) => obj is Key other && Equals(other);

                public override int GetHashCode() => HashCode.Combine(
                    System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(m_Canvas),
                    System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(m_Material),
                    m_Texture is null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(m_Texture),
                    m_Clipped, m_ClipRect, m_Softness);
            }

            readonly Dictionary<Key, Texture> m_First = new Dictionary<Key, Texture>();

            internal bool HasEntries => m_First.Count > 0;

            internal void Clear() => m_First.Clear();

            internal Texture AlphaFor(Canvas canvas, Material material, CanvasRenderer cr, int materials)
            {
                if (materials != 1 || material == null) return cr.m_AlphaTexture;
                var key = new Key(canvas, material, cr);
                if (m_First.TryGetValue(key, out var first)) return first;
                m_First.Add(key, cr.m_AlphaTexture);
                return cr.m_AlphaTexture;
            }
        }

        readonly AlphaBatches m_Batches = new AlphaBatches();

        internal static void EnsureRegistered() { }
    }
}
