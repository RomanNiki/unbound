using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine.Rendering;

namespace UnityEngine
{
    /// <summary>A view into the scene: its matrices, clearing and the space conversions games use.</summary>
    [global::UnityEngine.@RequireComponent(typeof(global::UnityEngine.Transform))] [ClassId(20)]
    public sealed partial class Camera : Behaviour
    {
        public delegate void CameraCallback(Camera cam);

        public static CameraCallback onPreCull;
        public static CameraCallback onPreRender;
        public static CameraCallback onPostRender;

        public enum MonoOrStereoscopicEye
        {
            Left = 0,
            Right = 1,
            Mono = 2,
        }

        public enum StereoscopicEye
        {
            Left = 0,
            Right = 1,
        }

        public enum GateFitMode
        {
            Vertical = 1,
            Horizontal = 2,
            Fill = 3,
            Overscan = 4,
            None = 0,
        }

        internal static readonly List<Camera> s_Enabled = new List<Camera>();

        CameraClearFlags m_ClearFlags = CameraClearFlags.Skybox;
        Color m_BackgroundColor = new Color(0.19215687f, 0.3019608f, 0.4745098f, 0f);
        Rect m_NormalizedViewPortRect = new Rect(0, 0, 1, 1);
        float m_NearClipPlane = 0.3f;
        float m_FarClipPlane = 1000f;
        float m_FieldOfView = 60f;
        bool m_UsePhysicalProperties;
        float m_FocalLength = 50f;
        Vector2 m_SensorSize = new Vector2(36f, 24f);
        Vector2 m_LensShift;
        GateFitMode m_GateFit = GateFitMode.Horizontal;
        bool m_Orthographic;
        float m_OrthographicSize = 5f;
        float m_Depth;
        int m_CullingMask = -1;
        RenderTexture m_TargetTexture;
        int m_TargetDisplay;
        bool m_AllowHDR = true;
        bool m_AllowMSAA = true;
        float m_Aspect = -1f;
        bool m_HasCustomProjection;
        internal bool HasCustomProjection => m_HasCustomProjection;
        Matrix4x4 m_CustomProjection;
        bool m_HasCustomWorldToCamera;
        Matrix4x4 m_CustomWorldToCamera;
        OpaqueSortMode m_OpaqueSortMode;
        TransparencySortMode m_TransparencySortMode;
        Vector3 m_TransparencySortAxis = new Vector3(0, 0, 1);
        DepthTextureMode m_DepthTextureMode;
        CameraType m_CameraType = CameraType.Game;
        /// <summary>How many times UI geometry was emitted for the camera's next culling
        /// (ScriptableRenderContext.EmitGeometryForCamera).</summary>
        internal int m_EmittedUI;
        int m_EventMask = -1;

        /// <summary>A new camera sorts transparent objects as the project's graphics settings say
        /// (measured: a camera made in a project with a custom axis reports it).</summary>
        public Camera()
        {
            m_TransparencySortMode = GraphicsSettings.transparencySortMode;
            m_TransparencySortAxis = GraphicsSettings.transparencySortAxis;
        }

        internal override void OnEngineEnable()
        {
            if (!s_Enabled.Contains(this)) s_Enabled.Add(this);
            if (!m_HasPreviousViewProjection) KeepViewProjection();
        }

        internal override void OnEngineDisable() => s_Enabled.Remove(this);

        internal override void OnEngineDestroy()
        {
            s_Enabled.Remove(this);
            if (Compat.CameraSetupCurrentMeasured && ReferenceEquals(s_Current, this)) s_Current = null;
            LineRenderMeshes.Release(this);
            CanvasSystem.MarkRenderOrderDirty();
        }

        // ------------------------------------------------------------------ statics

        /// <summary>The first enabled camera tagged "MainCamera".</summary>
        public static Camera main
        {
            get
            {
                MainThreadCheck.Check("get_main");
                Camera best = null;
                foreach (var c in s_Enabled)
                {
                    if (!c.isActiveAndEnabled) continue;
                    bool isMainCamera = Compat.EditorDialogsTagsMeasured
                        ? TagManager.TryGetTagIndex("MainCamera", out uint mainIdx) && c.m_GameObject.ResolveTagIndex() == mainIdx
                        : c.m_GameObject.m_Tag == "MainCamera";
                    if (!isMainCamera) continue;
                    if (best == null || c.m_Depth < best.m_Depth) best = c;
                }
                return best;
            }
        }

        static Camera s_Current;
        public static Camera current => s_Current;
        internal static void Internal_SetCurrent(Camera value) =>
            s_Current = Compat.CameraSetupCurrentMeasured && value == null ? null : value;

        internal static void ClearDomainState()
        {
            if (s_Current is not null && (s_Current.m_Destroyed || s_Current.m_GameObject is null || s_Current.m_GameObject.m_Destroyed))
                s_Current = null;
            for (int i = s_Enabled.Count - 1; i >= 0; i--)
            {
                var c = s_Enabled[i];
                if (c is null || c.m_Destroyed || c.m_GameObject is null || c.m_GameObject.m_Destroyed)
                    s_Enabled.RemoveAt(i);
            }
        }

        /// <summary>Restores <see cref="current"/> and immediate-mode matrices after an offscreen
        /// UI Toolkit panel finishes rendering, without overwriting the caller's render targets
        /// or viewport (which <see cref="GfxStream.Restore"/> puts back).</summary>
        internal static void RestoreCurrentAfterPanel(Camera cur)
        {
            Internal_SetCurrent(cur);
            if (cur == null) return;
            Immediate.ModelView = cur.worldToCameraMatrix;
            Immediate.Projection = cur.projectionMatrix;
        }

        public static void SetupCurrent(Camera cur)
        {
            if (!Compat.CameraSetupCurrentMeasured)
            {
                Stubs.NotImplemented("UnityEngine.Camera.SetupCurrent");
                return;
            }
            MainThreadCheck.Check(nameof(SetupCurrent));
            Internal_SetCurrent(cur);
            if (cur == null)
            {
                RenderTexture.active = null;
                return;
            }
            Immediate.ModelView = cur.worldToCameraMatrix;
            Immediate.Projection = cur.projectionMatrix;
            cur.BindSetupTargets();
            GfxStream.Viewport(cur.pixelRect);
        }

        static readonly List<Camera> s_ActiveScratch = new List<Camera>(8);

        public static int allCamerasCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < s_Enabled.Count; i++)
                {
                    var c = s_Enabled[i];
                    if (c && c.isActiveAndEnabled) count++;
                }
                return count;
            }
        }

        public static Camera[] allCameras => CollectActive().ToArray();

        public static int GetAllCameras(Camera[] cameras)
        {
            if (cameras == null) throw new NullReferenceException();
            s_ActiveScratch.Clear();
            try
            {
                CollectActiveInto(s_ActiveScratch);
                int n = Math.Min(cameras.Length, s_ActiveScratch.Count);
                for (int i = 0; i < n; i++) cameras[i] = s_ActiveScratch[i];
                return n;
            }
            finally
            {
                s_ActiveScratch.Clear();
            }
        }

        /// <summary>The enabled cameras by depth, as Unity lists them (measured:
        /// tests/projects/messages, allCameras in depth order whatever the order they were made or
        /// enabled in); equal depths keep their enabling order.</summary>
        internal static List<Camera> CollectActive()
        {
            var list = new List<Camera>(s_Enabled.Count);
            CollectActiveInto(list);
            return list;
        }

        static void CollectActiveInto(List<Camera> list)
        {
            for (int i = 0; i < s_Enabled.Count; i++)
            {
                var c = s_Enabled[i];
                if (!c || !c.isActiveAndEnabled) continue;
                int at = list.Count;
                while (at > 0 && list[at - 1].m_Depth > c.m_Depth) at--;
                list.Insert(at, c);
            }
        }

        // ------------------------------------------------------------------ properties

        public CameraClearFlags clearFlags { get => m_ClearFlags; set => m_ClearFlags = value; }
        public Color backgroundColor { get => m_BackgroundColor; set => m_BackgroundColor = value; }
        public float nearClipPlane { get => m_NearClipPlane; set { bool changed = m_NearClipPlane != value; m_NearClipPlane = value; if (changed) EditorHooks.Current.MarkObjectDirty(this); } }
        public float farClipPlane { get => m_FarClipPlane; set { bool changed = m_FarClipPlane != value; m_FarClipPlane = value; if (changed) EditorHooks.Current.MarkObjectDirty(this); } }
        /// <summary>The vertical field of view. A physical camera keeps it from its focal length
        /// and sensor height (setting it sets the focal length); otherwise the two are independent
        /// (measured on the 6000.0 Editor).</summary>
        public float fieldOfView
        {
            get => m_FieldOfView;
            set
            {
                float clamped = Mathf.Clamp(value, 1e-5f, 179f);
                bool changed = m_FieldOfView != clamped;
                m_FieldOfView = clamped;
                if (m_UsePhysicalProperties) m_FocalLength = FieldOfViewToFocalLength(m_FieldOfView, m_SensorSize.y);
                if (changed) EditorHooks.Current.MarkObjectDirty(this);
            }
        }
        public bool orthographic { get => m_Orthographic; set => m_Orthographic = value; }

        Vector3 m_Velocity, m_VelocityPosition;
        int m_VelocityFrame = -1;

        /// <summary>Scripting API 6000.0: "the world-space speed of the camera". Measured in
        /// 6000.0.71f1 (tests/projects/particlerender camvel/*): updated when the camera renders,
        /// as its movement since it rendered in an earlier frame over the frame's delta time; zero
        /// before its second frame rendered.</summary>
        public Vector3 velocity => m_Velocity;

        /// <summary>Called when the camera renders (once per frame counts).</summary>
        internal void UpdateVelocity()
        {
            int frame = Time.frameCount;
            if (frame == m_VelocityFrame) return;
            var position = transform.position;
            float dt = Time.deltaTime;
            m_Velocity = m_VelocityFrame >= 0 && dt > 0f ? (position - m_VelocityPosition) / dt : Vector3.zero;
            m_VelocityPosition = position;
            m_VelocityFrame = frame;
        }
        public float orthographicSize { get => m_OrthographicSize; set { bool changed = m_OrthographicSize != value; m_OrthographicSize = value; if (changed) EditorHooks.Current.MarkObjectDirty(this); } }
        public float depth { get => m_Depth; set { bool changed = m_Depth != value; m_Depth = value; if (changed) EditorHooks.Current.MarkObjectDirty(this); } }
        public int cullingMask { get => m_CullingMask; set => m_CullingMask = value; }
        public int eventMask { get => m_EventMask; set => m_EventMask = value; }
        /// <summary>The camera's render texture; setting one drops target buffers set before.</summary>
        public RenderTexture targetTexture
        {
            get => m_TargetTexture;
            set
            {
                m_TargetTexture = value;
                m_TargetColorBuffers = null;
            }
        }
        /// <summary>The texture the camera draws into while it renders (an HDR intermediate; null
        /// for the screen or its stand-in: measured, tests/projects/rtdepth target.*.active), else
        /// its target texture.</summary>
        public RenderTexture activeTexture => m_Rendering ? (m_RenderingInto == RenderTexture.ScreenStandIn ? null : m_RenderingInto) : m_TargetTexture;

        /// <summary>Set by FrameBuilder while this camera renders.</summary>
        internal bool m_Rendering;
        // Only the temporary DynamicGI camera omits the procedural sun disk.
        internal bool m_EnvironmentCapture;
        internal RenderTexture m_RenderingInto;
        public int targetDisplay { get => m_TargetDisplay; set => m_TargetDisplay = value; }
        public bool allowHDR { get => m_AllowHDR; set => m_AllowHDR = value; }
        public bool allowMSAA { get => m_AllowMSAA; set => m_AllowMSAA = value; }
        /// <summary>The value set on a device whose Editor scales buffers (Metal and Vulkan:
        /// tests/projects/nativegfx, tests/projects/corecaps); false on OpenGL Core (measured:
        /// tests/projects/builtinfx, tests/projects/corecaps). A render texture target marked
        /// <c>useDynamicScale</c> scales whatever it says (tests/projects/nativegfx
        /// <c>dynres.*.plain</c>, corecaps); a camera drawing to the screen renders at full size
        /// (warned while scaling: unmeasured).</summary>
        [Unbound.EditorFaithful("keeps the value on Metal and Vulkan; false on OpenGL Core (tests/projects/corecaps, builtinfx)")]
        public bool allowDynamicResolution
        {
            get => m_AllowDynamicResolution && Unbound.Runtime.GraphicsDeviceProfile.Current.EditorDynamicResolution;
            set => m_AllowDynamicResolution = value;
        }
        bool m_AllowDynamicResolution;
        public bool forceIntoRenderTexture { get; set; }
        public bool useOcclusionCulling { get; set; } = true;
        public bool usePhysicalProperties
        {
            get => m_UsePhysicalProperties;
            set
            {
                m_UsePhysicalProperties = value;
                SyncPhysicalFieldOfView();
            }
        }
        public float focalLength
        {
            get => m_FocalLength;
            set
            {
                m_FocalLength = value;
                SyncPhysicalFieldOfView();
            }
        }
        public Vector2 sensorSize
        {
            get => m_SensorSize;
            set
            {
                m_SensorSize = value;
                SyncPhysicalFieldOfView();
            }
        }
        public Vector2 lensShift { get => m_LensShift; set => m_LensShift = value; }
        public GateFitMode gateFit { get => m_GateFit; set => m_GateFit = value; }

        void SyncPhysicalFieldOfView()
        {
            if (m_UsePhysicalProperties) m_FieldOfView = FocalLengthToFieldOfView(m_FocalLength, m_SensorSize.y);
        }
        public bool layerCullSpherical { get; set; }
        public float[] layerCullDistances { get; set; } = new float[32];
        public Matrix4x4 cullingMatrix
        {
            get => m_CullingMatrix ?? projectionMatrix * worldToCameraMatrix;
            set => m_CullingMatrix = value;
        }
        Matrix4x4? m_CullingMatrix;
        public RenderingPath renderingPath { get => m_RenderingPath; set => m_RenderingPath = value; }
        RenderingPath m_RenderingPath = RenderingPath.UsePlayerSettings;
        public DepthTextureMode depthTextureMode { get => m_DepthTextureMode; set => m_DepthTextureMode = value; }
        public bool clearStencilAfterLightingPass { get; set; }
        public OpaqueSortMode opaqueSortMode { get => m_OpaqueSortMode; set => m_OpaqueSortMode = value; }
        public TransparencySortMode transparencySortMode { get => m_TransparencySortMode; set => m_TransparencySortMode = value; }
        public Vector3 transparencySortAxis { get => m_TransparencySortAxis; set => m_TransparencySortAxis = value; }
        public CameraType cameraType { get => m_CameraType; set => m_CameraType = value; }
        public ulong overrideSceneCullingMask { get; set; }

        /// <summary>Effective 64-bit scene culling mask for rendering and culling this camera.</summary>
        internal ulong EffectiveSceneCullingMask
        {
            get
            {
                if (overrideSceneCullingMask != 0UL) return overrideSceneCullingMask;
                if (scene.IsValid())
                {
                    var sd = scene.Data;
                    if (sd != null && sd.IsPreview && sd.CullingMask != 0UL) return sd.CullingMask;
                }
                if (m_GameObject != null)
                {
                    var goScene = SceneRegistry.Get(m_GameObject.m_Scene);
                    if (goScene != null && goScene.IsPreview && goScene.CullingMask != 0UL)
                        return goScene.CullingMask;
                }
                return SceneConstants.GameViewObjects;
            }
        }
        public float stereoSeparation { get; set; } = 0.022f;
        public float stereoConvergence { get; set; } = 10f;
        [Unbound.EditorFaithful("no XR device in the Editor: stereo is never enabled (tests/projects/xr)")]
        public bool stereoEnabled => false;
        public SceneManagement.Scene scene { get; set; }

        public Rect rect
        {
            get => m_NormalizedViewPortRect;
            set => m_NormalizedViewPortRect = value;
        }

        /// <summary>The viewport in pixels of the target (the screen or the target texture).</summary>
        public Rect pixelRect
        {
            get
            {
                float w = TargetWidth, h = TargetHeight;
                var r = m_NormalizedViewPortRect;
                float x0 = Mathf.Clamp01(r.x), y0 = Mathf.Clamp01(r.y);
                float x1 = Mathf.Clamp01(r.xMax), y1 = Mathf.Clamp01(r.yMax);
                return new Rect(x0 * w, y0 * h, Math.Max(0f, x1 - x0) * w, Math.Max(0f, y1 - y0) * h);
            }
            set
            {
                float w = TargetWidth, h = TargetHeight;
                m_NormalizedViewPortRect = new Rect(value.x / w, value.y / h, value.width / w, value.height / h);
            }
        }

        /// <summary>The target's size as drawn: a dynamically scaled render texture's scaled size
        /// (the camera's pixelRect is scaled: tests/projects/nativegfx <c>dynres.*.camera</c>).</summary>
        float TargetWidth => m_TargetTexture != null ? m_TargetTexture.ScaledWidth : BufferTarget is RenderTexture b ? b.ScaledWidth : Screen.width;
        float TargetHeight => m_TargetTexture != null ? m_TargetTexture.ScaledHeight : BufferTarget is RenderTexture b ? b.ScaledHeight : Screen.height;

        /// <summary>The viewport's size in the target's own size, before dynamic scaling.</summary>
        public int pixelWidth
        {
            get
            {
                var target = m_TargetTexture != null ? m_TargetTexture : BufferTarget as RenderTexture;
                if (target == null || !target.DynamicallyScaled) return (int)pixelRect.width;
                var r = m_NormalizedViewPortRect;
                return (int)(Math.Max(0f, Mathf.Clamp01(r.xMax) - Mathf.Clamp01(r.x)) * target.width);
            }
        }

        public int pixelHeight
        {
            get
            {
                var target = m_TargetTexture != null ? m_TargetTexture : BufferTarget as RenderTexture;
                if (target == null || !target.DynamicallyScaled) return (int)pixelRect.height;
                var r = m_NormalizedViewPortRect;
                return (int)(Math.Max(0f, Mathf.Clamp01(r.yMax) - Mathf.Clamp01(r.y)) * target.height);
            }
        }

        /// <summary>The viewport's size as drawn (pixelRect's), dynamic scaling included.</summary>
        public int scaledPixelWidth => (int)pixelRect.width;
        public int scaledPixelHeight => (int)pixelRect.height;

        public float aspect
        {
            get
            {
                if (m_Aspect > 0f) return m_Aspect;
                var r = pixelRect;
                return r.height > 0f ? r.width / r.height : 1f;
            }
            set => m_Aspect = value;
        }

        public void ResetAspect() => m_Aspect = -1f;

        // ------------------------------------------------------------------ matrices

        /// <summary>World to camera space: right-handed, the camera looking down -Z (as OpenGL). The
        /// product of a z flip and the transform's world to local matrix without scale, in single
        /// precision (Unity 6000.0.71f1 Editor: tests/projects/cameramatrices <c>world to camera/*</c>,
        /// also under a scaled parent).</summary>
        public Matrix4x4 worldToCameraMatrix
        {
            get
            {
                if (m_HasCustomWorldToCamera) return m_CustomWorldToCamera;
                return Matrix4x4.Scale(new Vector3(1, 1, -1)) * transform.WorldToLocalMatrixNoScale();
            }
            set
            {
                m_CustomWorldToCamera = value;
                m_HasCustomWorldToCamera = true;
            }
        }

        /// <summary>The single-precision inverse of <see cref="worldToCameraMatrix"/> (Unity 6000.0.71f1
        /// Editor: tests/projects/cameramatrices <c>camera to world/*</c>).</summary>
        public Matrix4x4 cameraToWorldMatrix => worldToCameraMatrix.inverse;

        public void ResetWorldToCameraMatrix() => m_HasCustomWorldToCamera = false;

        public Matrix4x4 projectionMatrix
        {
            get
            {
                if (m_HasCustomProjection) return m_CustomProjection;
                if (m_Orthographic)
                {
                    float h = m_OrthographicSize, w = h * aspect;
                    return Matrix4x4.Ortho(-w, w, -h, h, m_NearClipPlane, m_FarClipPlane);
                }
                if (m_UsePhysicalProperties)
                {
                    CalculateProjectionMatrixFromPhysicalProperties(out var physical, m_FocalLength, m_SensorSize, m_LensShift,
                        m_NearClipPlane, m_FarClipPlane, new GateFitParameters(m_GateFit, aspect));
                    return physical;
                }
                // The single-precision Matrix4x4.Perspective (Unity 6000.0.71f1 Editor:
                // tests/projects/cameramatrices projection/fov, aspect, target, clip).
                return Matrix4x4.Perspective(m_FieldOfView, aspect, m_NearClipPlane, m_FarClipPlane);
            }
            set
            {
                m_CustomProjection = value;
                m_HasCustomProjection = true;
            }
        }

        /// <summary>The projection without jitter: the projection matrix until one is set here; a
        /// matrix set here stays when the projection is set or reset (measured:
        /// tests/projects/builtinrp matrices.*).</summary>
        public Matrix4x4 nonJitteredProjectionMatrix
        {
            get => m_NonJitteredProjection ?? projectionMatrix;
            set => m_NonJitteredProjection = value;
        }
        Matrix4x4? m_NonJitteredProjection;

        /// <summary>The view-projection (without jitter) of the camera's last render by the player
        /// loop; until then, the one it had when it was made (measured: tests/projects/builtinrp, a
        /// camera made in a 640x480 Editor reports a 4:3 field of view of 60 degrees;
        /// Camera.Render does not change it). Its projection is the device's for a render texture
        /// (<see cref="GL.GetGPUProjectionMatrix"/> with renderIntoTexture), as the motion vector
        /// texture is drawn: OpenGL clip space on OpenGL Core, y negated and depth reversed into
        /// [0, 1] on Metal (tests/projects/builtinrp, the OpenGL Core and the macOS Metal Editors;
        /// unmeasured on Vulkan, which takes its own GL.GetGPUProjectionMatrix the same way).</summary>
        public Matrix4x4 previousViewProjectionMatrix
        {
            get
            {
                if (!m_HasPreviousViewProjection) KeepViewProjection();
                return m_PreviousViewProjection;
            }
        }
        Matrix4x4 m_PreviousViewProjection;
        bool m_HasPreviousViewProjection;

        /// <summary>The non-jittered view-projection of <paramref name="view"/> as the motion vector
        /// texture is drawn with it (see <see cref="previousViewProjectionMatrix"/>): the built-in
        /// motion vector shader takes both its current and its previous view-projection so.</summary>
        internal Matrix4x4 MotionViewProjection(Matrix4x4 view) =>
            Unbound.Runtime.GraphicsDeviceProfile.Current.GpuProjection(nonJitteredProjectionMatrix, true) * view;

        /// <summary>Keeps the current view-projection as the previous one.</summary>
        internal void KeepViewProjection()
        {
            m_PreviousViewProjection = MotionViewProjection(worldToCameraMatrix);
            m_HasPreviousViewProjection = true;
        }

        public bool useJitteredProjectionMatrixForTransparentRendering { get; set; } = true;

        public void ResetProjectionMatrix() => m_HasCustomProjection = false;

        /// <summary>Exact near/far clip planes when the camera uses its own projection
        /// (perspective, orthographic, or physical), avoiding float32 matrix-inversion
        /// cancellation in <c>_ProjectionParams</c> and <c>_ZBufferParams</c>. Returns false when a
        /// custom <see cref="projectionMatrix"/> is active so the renderer derives them from the
        /// matrix.</summary>
        internal bool TryGetExactClipPlanes(out float near, out float far)
        {
            if (m_HasCustomProjection)
            {
                near = far = 0f;
                return false;
            }
            near = m_NearClipPlane;
            far = m_FarClipPlane;
            return true;
        }
        public void ResetCullingMatrix() => m_CullingMatrix = null;
        public void ResetTransparencySortSettings()
        {
            m_TransparencySortMode = GraphicsSettings.transparencySortMode;
            m_TransparencySortAxis = GraphicsSettings.transparencySortAxis;
        }

        // Stereo matrices of a camera without an XR device: each eye keeps the matrices game code
        // set, identity until then, apart from the camera's own matrices; the non-jittered
        // projection is the set projection, and the resets and the device copy change nothing
        // (measured: tests/projects/runtimeapis camera.*).
        EyeMatrices m_StereoProjection, m_StereoView;

        /// <summary>A matrix per eye, unset until game code sets it.</summary>
        struct EyeMatrices
        {
            Matrix4x4? m_Left, m_Right;

            public Matrix4x4? this[StereoscopicEye eye]
            {
                get => eye == StereoscopicEye.Left ? m_Left : m_Right;
                set
                {
                    if (eye == StereoscopicEye.Left) m_Left = value;
                    else m_Right = value;
                }
            }
        }

        public Matrix4x4 GetStereoViewMatrix(StereoscopicEye eye) => m_StereoView[eye] ?? Matrix4x4.identity;
        public void SetStereoViewMatrix(StereoscopicEye eye, Matrix4x4 matrix) => m_StereoView[eye] = matrix;

        /// <summary>The eye's projection; unset, identity with a warning.</summary>
        public Matrix4x4 GetStereoProjectionMatrix(StereoscopicEye eye)
        {
            if (m_StereoProjection[eye] is Matrix4x4 matrix) return matrix;
            Log.Engine(LogType.Warning, "Camera.GetStereoProjectionMatrix is returning an invalid valid value since the value has not been set.\n", this);
            return Matrix4x4.identity;
        }

        public void SetStereoProjectionMatrix(StereoscopicEye eye, Matrix4x4 matrix) => m_StereoProjection[eye] = matrix;
        public Matrix4x4 GetStereoNonJitteredProjectionMatrix(StereoscopicEye eye) => m_StereoProjection[eye] ?? Matrix4x4.identity;

        [Unbound.EditorFaithful("measured: tests/projects/runtimeapis camera.copy_device_to_nonjittered_* (no XR device)")]
        public void CopyStereoDeviceProjectionMatrixToNonJittered(StereoscopicEye eye) { }

        [Unbound.EditorFaithful("measured: tests/projects/runtimeapis camera.reset_stereo_projection (no XR device: the set matrices stay)")]
        public void ResetStereoProjectionMatrices() { }

        [Unbound.EditorFaithful("measured: tests/projects/runtimeapis camera.reset_stereo_view (no XR device: the set matrices stay)")]
        public void ResetStereoViewMatrices() { }

        /// <summary>Only the Scene view filters what a camera shows.</summary>
        [Unbound.EditorFaithful("measured: tests/projects/runtimeapis camera.scene_view_filter_mode")]
        public SceneViewFilterMode sceneViewFilterMode => SceneViewFilterMode.Off;

        public enum SceneViewFilterMode
        {
            Off = 0,
            ShowFiltered = 1,
        }

        /// <summary>A gate fit's parameters: the mode and the aspect of the image to fit.</summary>
        public partial struct GateFitParameters
        {
            public GateFitParameters(GateFitMode mode, float aspect)
            {
                this.mode = mode;
                this.aspect = aspect;
            }

            public GateFitMode mode { get; set; }
            public float aspect { get; set; }
        }

        /// <summary>The axis a gate fit keeps the sensor's size along: Fill fits the sensor's
        /// shorter side relative to the image, Overscan its longer one; None stretches both.</summary>
        static GateFitMode ResolveGateFit(GateFitMode mode, float aspect, Vector2 sensorSize)
        {
            bool wider = aspect > sensorSize.x / sensorSize.y;
            return mode switch
            {
                GateFitMode.Fill => wider ? GateFitMode.Horizontal : GateFitMode.Vertical,
                GateFitMode.Overscan => wider ? GateFitMode.Vertical : GateFitMode.Horizontal,
                _ => mode,
            };
        }

        /// <summary>The lens shift in units of the fitted image: the fitted axis keeps the shift,
        /// the other scales by how much of the sensor the image covers along it. None reports the
        /// vertical fit's shift (measured on the 6000.0 Editor).</summary>
        static Vector2 GateFittedLensShift(GateFitMode mode, float aspect, Vector2 sensorSize, Vector2 lensShift)
        {
            float sensorAspect = sensorSize.x / sensorSize.y;
            return ResolveGateFit(mode, aspect, sensorSize) == GateFitMode.Horizontal
                ? new Vector2(lensShift.x, lensShift.y * aspect / sensorAspect)
                : new Vector2(lensShift.x * sensorAspect / aspect, lensShift.y);
        }

        /// <summary>A physical camera's projection (measured on the 6000.0 Editor): the fitted
        /// axis spans the sensor at the focal length, the other follows the aspect; None maps the
        /// sensor onto the image as is. The lens shift moves the image by twice its fitted value
        /// in clip space (None: by twice the shift itself).</summary>
        public static void CalculateProjectionMatrixFromPhysicalProperties(out Matrix4x4 output, float focalLength, Vector2 sensorSize, Vector2 lensShift,
            float nearClip, float farClip, GateFitParameters gateFitParameters = default)
        {
            float aspect = gateFitParameters.aspect;
            var mode = ResolveGateFit(gateFitParameters.mode, aspect, sensorSize);
            float x, y;
            Vector2 shift;
            switch (mode)
            {
                case GateFitMode.Vertical:
                    y = 2f * focalLength / sensorSize.y;
                    x = y / aspect;
                    shift = GateFittedLensShift(mode, aspect, sensorSize, lensShift);
                    break;
                case GateFitMode.Horizontal:
                    x = 2f * focalLength / sensorSize.x;
                    y = x * aspect;
                    shift = GateFittedLensShift(mode, aspect, sensorSize, lensShift);
                    break;
                default:
                    x = 2f * focalLength / sensorSize.x;
                    y = 2f * focalLength / sensorSize.y;
                    shift = lensShift;
                    break;
            }
            output = Matrix4x4.zero;
            output.m00 = x;
            output.m11 = y;
            output.m02 = 2f * shift.x;
            output.m12 = 2f * shift.y;
            output.m22 = -(farClip + nearClip) / (farClip - nearClip);
            output.m23 = -2f * farClip * nearClip / (farClip - nearClip);
            output.m32 = -1f;
        }

        /// <summary>The vertical field of view after the gate fit (the set one when not physical).</summary>
        public float GetGateFittedFieldOfView()
        {
            if (!m_UsePhysicalProperties) return m_FieldOfView;
            CalculateProjectionMatrixFromPhysicalProperties(out var m, m_FocalLength, m_SensorSize, m_LensShift, m_NearClipPlane, m_FarClipPlane,
                new GateFitParameters(m_GateFit, aspect));
            return 2f * Mathf.Atan(1f / m.m11) * Mathf.Rad2Deg;
        }

        public Vector2 GetGateFittedLensShift() =>
            m_UsePhysicalProperties ? GateFittedLensShift(m_GateFit, aspect, m_SensorSize, m_LensShift) : m_LensShift;

        public static float FieldOfViewToFocalLength(float fieldOfView, float sensorSize) => sensorSize * 0.5f / Mathf.Tan(fieldOfView * 0.5f * Mathf.Deg2Rad);
        public static float FocalLengthToFieldOfView(float focalLength, float sensorSize) => 2f * Mathf.Atan(sensorSize * 0.5f / focalLength) * Mathf.Rad2Deg;
        public static float HorizontalToVerticalFieldOfView(float horizontalFieldOfView, float aspectRatio) =>
            2f * Mathf.Atan(Mathf.Tan(horizontalFieldOfView * 0.5f * Mathf.Deg2Rad) / aspectRatio) * Mathf.Rad2Deg;
        public static float VerticalToHorizontalFieldOfView(float verticalFieldOfView, float aspectRatio) =>
            2f * Mathf.Atan(Mathf.Tan(verticalFieldOfView * 0.5f * Mathf.Deg2Rad) * aspectRatio) * Mathf.Rad2Deg;

        // ------------------------------------------------------------------ space conversion

        public Vector3 WorldToScreenPoint(Vector3 position) => WorldToScreenPoint(position, MonoOrStereoscopicEye.Mono);

        public Vector3 WorldToScreenPoint(Vector3 position, MonoOrStereoscopicEye eye)
        {
            var viewport = WorldToViewportPoint(position);
            var r = pixelRect;
            return new Vector3(r.x + viewport.x * r.width, r.y + viewport.y * r.height, viewport.z);
        }

        public Vector3 WorldToViewportPoint(Vector3 position) => WorldToViewportPoint(position, MonoOrStereoscopicEye.Mono);

        public Vector3 WorldToViewportPoint(Vector3 position, MonoOrStereoscopicEye eye)
        {
            var view = worldToCameraMatrix.MultiplyPoint(position);
            var clip = projectionMatrix * new Vector4(view.x, view.y, view.z, 1f);
            if (Mathf.Approximately(clip.w, 0f)) return new Vector3(0.5f, 0.5f, -view.z);
            return new Vector3(clip.x / clip.w * 0.5f + 0.5f, clip.y / clip.w * 0.5f + 0.5f, -view.z);
        }

        public Vector3 ViewportToWorldPoint(Vector3 position) => ViewportToWorldPoint(position, MonoOrStereoscopicEye.Mono);

        public Vector3 ViewportToWorldPoint(Vector3 position, MonoOrStereoscopicEye eye)
        {
            // position.z is the distance from the camera along its forward axis.
            var invProjection = projectionMatrix.inverseDoublePrecision;
            var ndc = new Vector3(position.x * 2f - 1f, position.y * 2f - 1f, 0f);
            Vector3 viewPoint;
            if (m_Orthographic)
            {
                var p = invProjection.MultiplyPoint(ndc);
                viewPoint = new Vector3(p.x, p.y, -position.z);
            }
            else
            {
                var near = invProjection.MultiplyPoint(new Vector3(ndc.x, ndc.y, -1f));
                var dir = near / -near.z;
                viewPoint = dir * position.z;
            }
            return cameraToWorldMatrix.MultiplyPoint(viewPoint);
        }

        public Vector3 ScreenToWorldPoint(Vector3 position) => ScreenToWorldPoint(position, MonoOrStereoscopicEye.Mono);

        public Vector3 ScreenToWorldPoint(Vector3 position, MonoOrStereoscopicEye eye) => ViewportToWorldPoint(ScreenToViewportPoint(position), eye);

        public Vector3 ScreenToViewportPoint(Vector3 position)
        {
            var r = pixelRect;
            return new Vector3(r.width > 0 ? (position.x - r.x) / r.width : 0f, r.height > 0 ? (position.y - r.y) / r.height : 0f, position.z);
        }

        public Vector3 ViewportToScreenPoint(Vector3 position)
        {
            var r = pixelRect;
            return new Vector3(r.x + position.x * r.width, r.y + position.y * r.height, position.z);
        }

        public Ray ViewportPointToRay(Vector3 pos) => ViewportPointToRay(pos, MonoOrStereoscopicEye.Mono);

        public Ray ViewportPointToRay(Vector3 pos, MonoOrStereoscopicEye eye)
        {
            var near = ViewportToWorldPoint(new Vector3(pos.x, pos.y, m_NearClipPlane));
            if (m_Orthographic) return new Ray(near, transform.forward);
            var origin = transform.position;
            return new Ray(origin, near - origin);
        }

        public Ray ScreenPointToRay(Vector3 pos) => ViewportPointToRay(ScreenToViewportPoint(pos));

        public Ray ScreenPointToRay(Vector3 pos, MonoOrStereoscopicEye eye) => ViewportPointToRay(ScreenToViewportPoint(pos), eye);

        public void CalculateFrustumCorners(Rect viewport, float z, MonoOrStereoscopicEye eye, Vector3[] outCorners)
        {
            if (outCorners == null || outCorners.Length < 4) throw new ArgumentException("outCorners minimum size is 4", nameof(outCorners));
            var corners = new[] { new Vector2(viewport.xMin, viewport.yMin), new Vector2(viewport.xMin, viewport.yMax), new Vector2(viewport.xMax, viewport.yMax), new Vector2(viewport.xMax, viewport.yMin) };
            for (int i = 0; i < 4; i++)
            {
                var world = ViewportToWorldPoint(new Vector3(corners[i].x, corners[i].y, z));
                outCorners[i] = transform.InverseTransformPoint(world);
            }
        }

        // ------------------------------------------------------------------ rendering control

        /// <summary>Renders the camera now, into its target texture (the screen when none), as the
        /// frame's rendering does; it works on a disabled camera too. The render texture active
        /// before the call is active again after it, with a scriptable pipeline or the built-in
        /// one (matches the Unity 6000.0.71f1 Editor, tests/projects/camerarender2d *.activeAfter).</summary>
        public void Render()
        {
            var active = RenderTexture.SaveActive();
            try
            {
                // A scriptable pipeline renders it as one of its cameras.
                if (GraphicsSettings.currentRenderPipeline != null && RenderPipelineManager.Render(new List<Camera> { this })) return;
                // A render outside the frame's (from Start, say) sets up the lighting environment too.
                FrameBuilder.EmitLightingGlobals();
                FrameBuilder.RenderCamera(this);
            }
            finally
            {
                GraphicsFences.MarkSubmitted(synchronous: false);
                RenderTexture.RestoreActiveAndBind(active);
            }
        }

        public bool TryGetCullingParameters(out ScriptableCullingParameters cullingParameters) => TryGetCullingParameters(false, out cullingParameters);

        /// <summary>The camera's culling parameters: its view-projection, frustum planes, mask,
        /// layer distances and the shadow distance. False for an empty viewport.</summary>
        public bool TryGetCullingParameters(bool stereoAware, out ScriptableCullingParameters cullingParameters)
        {
            cullingParameters = default;
            if (pixelWidth <= 0 || pixelHeight <= 0) return false;
            var t = transform;
            var matrix = cullingMatrix;
            cullingParameters.m_CameraInstanceId = GetInstanceID();
            cullingParameters.cullingMask = (uint)cullingMask;
            cullingParameters.cullingMatrix = matrix;
            cullingParameters.origin = t.position;
            cullingParameters.lodParameters = new LODParameters
            {
                isOrthographic = orthographic,
                cameraPosition = t.position,
                fieldOfView = fieldOfView,
                orthoSize = orthographicSize,
                cameraPixelHeight = pixelHeight,
            };
            Span<Plane> planes = stackalloc Plane[6];
            FrustumPlanes(in matrix, planes);
            if (m_CullingMatrix == null) CorrectClipPlanes(planes);
            cullingParameters.cullingPlaneCount = planes.Length;
            for (int i = 0; i < planes.Length; i++) cullingParameters.SetCullingPlane(i, planes[i]);
            var distances = layerCullDistances;
            bool allowNegOrNan = Compat.RenderingMeasured;
            for (int i = 0; i < 32; i++)
            {
                float d = distances != null && i < distances.Length ? distances[i] : 0f;
                bool useLayer = allowNegOrNan ? d != 0f : d > 0f;
                cullingParameters.SetLayerCullingDistance(i, useLayer ? d : farClipPlane);
            }
            cullingParameters.shadowDistance = QualitySettings.shadowDistance;
            cullingParameters.cullingOptions = CullingOptions.NeedsLighting | CullingOptions.NeedsReflectionProbes | CullingOptions.ShadowCasters
                | (useOcclusionCulling ? CullingOptions.OcclusionCull : CullingOptions.None);
            // Measured: tests/projects/reflprobecull sort.defaultCriteria.
            cullingParameters.reflectionProbeSortingCriteria = ReflectionProbeSortingCriteria.None;
            cullingParameters.accurateOcclusionThreshold = -1f;
            cullingParameters.maximumPortalCullingJobs = 16;
            cullingParameters.maximumVisibleLights = -1;
            cullingParameters.numIterationsEnclosingSphere = 64;
            cullingParameters.stereoViewMatrix = worldToCameraMatrix;
            cullingParameters.stereoProjectionMatrix = projectionMatrix;
            return true;
        }

        /// <summary>The planes of a view-projection's frustum (left, right, bottom, top, near, far),
        /// normals inward.</summary>
        internal static Plane[] FrustumPlanes(in Matrix4x4 m)
        {
            var planes = new Plane[6];
            FrustumPlanes(m, planes);
            return planes;
        }

        internal bool HasCustomWorldToCamera => m_HasCustomWorldToCamera;

        internal void BuiltinCullingPlanes(Span<Plane> planes)
        {
            var t = transform;
            BuiltinCullingPlanes(projectionMatrix, worldToCameraMatrix, t.position, t.forward, nearClipPlane, farClipPlane, !m_HasCustomProjection && !m_HasCustomWorldToCamera, planes);
        }

        internal static void BuiltinCullingPlanes(in Matrix4x4 projection, in Matrix4x4 view, Vector3 position, Vector3 forward, float nearClip, float farClip, bool exactClips, Span<Plane> planes)
        {
            FrustumPlanes(projection * view, planes);
            if (!exactClips) return;
            // Keep the camera's exact clip distances rather than subtracting nearly equal
            // matrix rows (tests/projects/brg plane5).
            float along = Vector3.Dot(forward, position);
            planes[4] = new Plane(forward, -(along + nearClip));
            planes[5] = new Plane(-forward, along + farClip);
        }

        void CorrectClipPlanes(Span<Plane> planes)
        {
            if (m_HasCustomProjection || m_HasCustomWorldToCamera) return;
            // Keep the camera's exact clip distances rather than subtracting nearly equal
            // matrix rows (tests/projects/brg plane5).
            var t = transform;
            var forward = t.forward;
            float along = Vector3.Dot(forward, t.position);
            planes[4] = new Plane(forward, -(along + nearClipPlane));
            planes[5] = new Plane(-forward, along + farClipPlane);
        }

        internal static void FrustumPlanes(in Matrix4x4 m, Span<Plane> planes)
        {
            Vector4 row0 = m.GetRow(0), row1 = m.GetRow(1), row2 = m.GetRow(2), row3 = m.GetRow(3);
            Span<Vector4> coefficients = stackalloc Vector4[] { row3 + row0, row3 - row0, row3 + row1, row3 - row1, row3 + row2, row3 - row2 };
            for (int i = 0; i < 6; i++)
            {
                var c = coefficients[i];
                var normal = new Vector3(c.x, c.y, c.z);
                float length = normal.magnitude;
                planes[i] = length > 0 ? new Plane(normal / length, c.w / length) : new Plane(Vector3.up, 0);
            }
        }

        readonly Dictionary<CameraEvent, List<CommandBuffer>> m_CommandBuffers = new Dictionary<CameraEvent, List<CommandBuffer>>();

        internal List<CommandBuffer> CommandBuffersAt(CameraEvent evt) => m_CommandBuffers.TryGetValue(evt, out var list) ? list : null;

        // Each event owns its slots until the whole event is cleared.
        internal long ProfilerCommandBufferSlots
        {
            get
            {
                long slots = 0;
                foreach (var list in m_CommandBuffers.Values) slots += list.Capacity;
                return slots;
            }
        }

        public int commandBufferCount
        {
            get
            {
                int n = 0;
                foreach (var list in m_CommandBuffers.Values) n += list.Count;
                return n;
            }
        }

        public void AddCommandBuffer(CameraEvent evt, CommandBuffer buffer) =>
            RegisterCommandBuffer(evt, buffer, nameof(AddCommandBuffer));

        public void AddCommandBufferAsync(CameraEvent evt, CommandBuffer buffer, ComputeQueueType queueType) =>
            RegisterCommandBuffer(evt, buffer, nameof(AddCommandBufferAsync));

        void RegisterCommandBuffer(CameraEvent evt, CommandBuffer buffer, string method)
        {
            ValidateCommandBuffer(evt, buffer);
            if (WarnIfScriptablePipeline(method)) return;
            if (!m_CommandBuffers.TryGetValue(evt, out var list))
            {
                list = new List<CommandBuffer>(Compat.CameraCommandBuffersMeasured ? 1 : 0);
                m_CommandBuffers.Add(evt, list);
            }
            list.Add(buffer);
        }

        public void RemoveCommandBuffer(CameraEvent evt, CommandBuffer buffer)
        {
            if (!Compat.CameraCommandBuffersMeasured)
            {
                if (m_CommandBuffers.TryGetValue(evt, out var legacy)) legacy.Remove(buffer);
                return;
            }
            ValidateCommandBuffer(evt, buffer);
            if (WarnIfScriptablePipeline(nameof(RemoveCommandBuffer))) return;
            if (!m_CommandBuffers.TryGetValue(evt, out var list)) return;
            int remaining = 0;
            while (remaining < list.Count && !ReferenceEquals(list[remaining], buffer)) remaining++;
            if (remaining == list.Count) return;
            for (int index = remaining + 1; index < list.Count; index++)
            {
                var candidate = list[index];
                if (!ReferenceEquals(candidate, buffer)) list[remaining++] = candidate;
            }
            list.RemoveRange(remaining, list.Count - remaining);
        }

        public void RemoveCommandBuffers(CameraEvent evt)
        {
            if (!WarnIfScriptablePipeline(nameof(RemoveCommandBuffers))) m_CommandBuffers.Remove(evt);
        }

        public void RemoveAllCommandBuffers()
        {
            if (!WarnIfScriptablePipeline(nameof(RemoveAllCommandBuffers))) m_CommandBuffers.Clear();
        }

        public CommandBuffer[] GetCommandBuffers(CameraEvent evt)
        {
            WarnIfScriptablePipeline(nameof(GetCommandBuffers));
            return m_CommandBuffers.TryGetValue(evt, out var list) ? list.ToArray() : new CommandBuffer[0];
        }

        static void ValidateCommandBuffer(CameraEvent evt, CommandBuffer buffer)
        {
            if (Compat.CameraCommandBuffersMeasured
                && (evt < CameraEvent.BeforeDepthTexture || evt > CameraEvent.AfterHaloAndLensFlares))
                throw new ArgumentException($"Invalid CameraEvent value \"{(int)evt}\".", nameof(evt));
            if (buffer == null) throw new NullReferenceException("buffer is null");
        }

        static bool WarnIfScriptablePipeline(string method)
        {
            if (!Compat.CameraCommandBuffersMeasured || RenderPipelineManager.currentPipeline == null) return false;
            Debug.LogWarning($"Your project uses a scriptable render pipeline. You can use Camera.{method} only with the built-in renderer.");
            return true;
        }

        /// <summary>This camera takes the other's settings, and also its transform's world position
        /// and rotation, local scale and its GameObject's layer (measured on the 6000.0 Editor).</summary>
        public void CopyFrom(Camera other)
        {
            if (other == null) return;
            CopySettings(other);
            var from = other.transform;
            var to = transform;
            to.SetPositionAndRotation(from.position, from.rotation);
            to.localScale = from.localScale;
            gameObject.layer = other.gameObject.layer;
        }

        void CopySettings(Camera other)
        {
            CopyPhysicalSettings(other);
            m_ClearFlags = other.m_ClearFlags;
            m_BackgroundColor = other.m_BackgroundColor;
            m_NormalizedViewPortRect = other.m_NormalizedViewPortRect;
            m_NearClipPlane = other.m_NearClipPlane;
            m_FarClipPlane = other.m_FarClipPlane;
            m_FieldOfView = other.m_FieldOfView;
            m_SerializedProjectionMode = other.m_SerializedProjectionMode;
            m_UsePhysicalProperties = other.m_UsePhysicalProperties;
            m_FocalLength = other.m_FocalLength;
            m_SensorSize = other.m_SensorSize;
            m_LensShift = other.m_LensShift;
            m_GateFit = other.m_GateFit;
            m_Orthographic = other.m_Orthographic;
            m_OrthographicSize = other.m_OrthographicSize;
            m_Depth = other.m_Depth;
            m_CullingMask = other.m_CullingMask;
            m_TargetTexture = other.m_TargetTexture;
            m_TargetDisplay = other.m_TargetDisplay;
            m_AllowHDR = other.m_AllowHDR;
            m_AllowMSAA = other.m_AllowMSAA;
            m_DepthTextureMode = other.m_DepthTextureMode;
            m_EventMask = other.m_EventMask;
            m_OpaqueSortMode = other.m_OpaqueSortMode;
            m_TransparencySortMode = other.m_TransparencySortMode;
            m_TransparencySortAxis = other.m_TransparencySortAxis;
            useOcclusionCulling = other.useOcclusionCulling;
            m_AllowDynamicResolution = other.m_AllowDynamicResolution;
            forceIntoRenderTexture = other.forceIntoRenderTexture;
            m_RenderingPath = other.m_RenderingPath;
            clearStencilAfterLightingPass = other.clearStencilAfterLightingPass;
            layerCullSpherical = other.layerCullSpherical;
            layerCullDistances = (float[])other.layerCullDistances?.Clone();
            m_CullingMatrix = other.m_CullingMatrix;
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var other = (Camera)source;
            CopySettings(other);
            m_TargetTexture = remap(other.m_TargetTexture) as RenderTexture;
        }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_ClearFlags = (CameraClearFlags)body.Int("m_ClearFlags", 1);
            m_BackgroundColor = body.Color("m_BackGroundColor", m_BackgroundColor);
            var rect = body.Get("m_NormalizedViewPortRect");
            if (rect != null) m_NormalizedViewPortRect = new Rect(rect.Float("x"), rect.Float("y"), rect.Float("width", 1), rect.Float("height", 1));
            m_NearClipPlane = body.Float("near clip plane", 0.3f);
            m_FarClipPlane = body.Float("far clip plane", 1000f);
            m_FieldOfView = body.Float("field of view", 60f);
            // m_projectionMatrixMode 2 is "physical properties based".
            m_SerializedProjectionMode = body.Int("m_projectionMatrixMode", 1);
            m_UsePhysicalProperties = m_SerializedProjectionMode == 2;
            m_FocalLength = body.Float("m_FocalLength", 50f);
            aperture = body.Float("m_Aperture", m_Aperture);
            barrelClipping = body.Float("m_BarrelClipping", m_BarrelClipping);
            bladeCount = body.Int("m_BladeCount", m_BladeCount);
            anamorphism = body.Float("m_Anamorphism", m_Anamorphism);
            if (body.Get("m_Curvature") != null) curvature = body.Vector2("m_Curvature");
            focusDistance = body.Float("m_FocusDistance", m_FocusDistance);
            iso = body.Int("m_Iso", m_Iso);
            shutterSpeed = body.Float("m_ShutterSpeed", m_ShutterSpeed);
            stereoTargetEye = (StereoTargetEyeMask)body.Int("m_TargetEye", (int)m_StereoTargetEye);
            if (body.Get("m_SensorSize") != null) m_SensorSize = body.Vector2("m_SensorSize");
            m_LensShift = body.Vector2("m_LensShift");
            m_GateFit = (GateFitMode)body.Int("m_GateFitMode", (int)GateFitMode.Horizontal);
            SyncPhysicalFieldOfView();
            m_Orthographic = body.Bool("orthographic");
            m_OrthographicSize = body.Float("orthographic size", 5f);
            m_Depth = body.Float("m_Depth");
            m_CullingMask = (int)(body.Get("m_CullingMask")?.Long("m_Bits", -1) ?? -1);
            var target = body.Ref("m_TargetTexture");
            m_TargetTexture = target.IsNull ? null : resolver.Resolve(target, typeof(RenderTexture)) as RenderTexture;
            m_TargetDisplay = body.Int("m_TargetDisplay");
            m_AllowHDR = body.Bool("m_HDR", true);
            m_AllowMSAA = body.Bool("m_AllowMSAA", true);
            m_RenderingPath = (RenderingPath)body.Int("m_RenderingPath", (int)RenderingPath.UsePlayerSettings);
            useOcclusionCulling = body.Bool("m_OcclusionCulling", true);
            m_AllowDynamicResolution = body.Bool("m_AllowDynamicResolution");
            forceIntoRenderTexture = body.Bool("m_ForceIntoRT");
        }

        /// <summary>The projection mode the camera's document gave (0 explicit, 1 implicit, 2 from
        /// physical properties): written back as read unless physical properties were turned on or off.</summary>
        int m_SerializedProjectionMode = 1;

        internal int SerializedProjectionMatrixMode
        {
            get => m_UsePhysicalProperties ? 2 : m_SerializedProjectionMode == 2 ? 1 : m_SerializedProjectionMode;
            set
            {
                m_SerializedProjectionMode = value;
                m_UsePhysicalProperties = value == 2;
                SyncPhysicalFieldOfView();
            }
        }

        /// <summary>The fields <see cref="ReadSerialized"/> reads, as a scene's Camera document has them.</summary>
        internal override void WriteSerialized(UnityYamlWriter.Writer w)
        {
            w.Bool("m_Enabled", m_Enabled);
            w.Int("m_ClearFlags", (int)m_ClearFlags);
            w.Color("m_BackGroundColor", m_BackgroundColor);
            w.Int("m_projectionMatrixMode", SerializedProjectionMatrixMode);
            w.Int("m_GateFitMode", (int)m_GateFit);
            w.Int("m_Iso", iso);
            w.Float("m_ShutterSpeed", shutterSpeed);
            w.Float("m_Aperture", aperture);
            w.Float("m_FocusDistance", focusDistance);
            w.Float("m_FocalLength", m_FocalLength);
            w.Int("m_BladeCount", bladeCount);
            w.Vector2("m_Curvature", curvature);
            w.Float("m_BarrelClipping", barrelClipping);
            w.Vector2("m_SensorSize", m_SensorSize);
            w.Vector2("m_LensShift", m_LensShift);
            w.Rect("m_NormalizedViewPortRect", m_NormalizedViewPortRect);
            w.Float("near clip plane", m_NearClipPlane);
            w.Float("far clip plane", m_FarClipPlane);
            w.Float("field of view", m_FieldOfView);
            w.Bool("orthographic", m_Orthographic);
            w.Float("orthographic size", m_OrthographicSize);
            w.Float("m_Depth", m_Depth);
            w.Mask("m_CullingMask", m_CullingMask);
            w.Int("m_RenderingPath", (int)m_RenderingPath);
            w.Ref("m_TargetTexture", m_TargetTexture);
            w.Int("m_TargetDisplay", m_TargetDisplay);
            w.Int("m_TargetEye", (int)stereoTargetEye);
            w.Bool("m_HDR", m_AllowHDR);
            w.Bool("m_AllowMSAA", m_AllowMSAA);
            w.Bool("m_AllowDynamicResolution", m_AllowDynamicResolution);
            w.Bool("m_ForceIntoRT", forceIntoRenderTexture);
            w.Bool("m_OcclusionCulling", useOcclusionCulling);
        }
    }

}
