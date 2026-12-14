using System;
using System.Collections;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityEditor
{
    /// <summary>A window with a search field (Scene, Hierarchy, Project).</summary>
    public partial class SearchableEditorWindow : EditorWindow
    {
        [global::Unbound.Stub]
        public virtual void OnEnable() => Stubs.NotImplemented("UnityEditor.SearchableEditorWindow.OnEnable");

        [global::Unbound.Stub]
        public virtual void OnDisable() => Stubs.NotImplemented("UnityEditor.SearchableEditorWindow.OnDisable");
    }

    /// <summary>
    /// Scene views. Unbound's Editor layout has the game view only: no Scene view is open, so the
    /// lists are empty, nothing is the last active or drawing view, and the scene GUI events never
    /// fire (packages that draw handles or scene-view overlays find nothing to draw into).
    /// </summary>
    [Unbound.EditorFaithful("no Scene view is open, as in the batch-mode Editor (measured: tests/projects/editorui SceneView, tests/projects/editor sceneView.count)")]
    [global::UnityEditor.@EditorWindowTitleAttribute(title = "Scene", useTypeNameAsIconName = true)] public partial class SceneView : SearchableEditorWindow
    {
        static readonly ArrayList s_SceneViews = new ArrayList();
        static SceneView s_LastActiveSceneView;
        internal static SceneView s_CurrentDrawingSceneView;
        static readonly PrefColor s_SelectedOutlineColor = new PrefColor("Scene/Selected Outline", 255f / 255f, 102f / 255f, 0f, 0f);
        internal const float k_MaxSceneViewSize = 3.2E+34f;
        SceneViewMotion m_SceneViewMotion;
        [NonSerialized] static readonly Quaternion kDefaultRotation = Quaternion.LookRotation(new Vector3(-1f, -0.7f, -1f));
        const float kDefaultViewSize = 10f;
        const float kDefaultPerspectiveFov = 60f;
        const float kOrthoThresholdAngle = 3f;
        const string kCameraRectVisualElementName = "unity-scene-view-camera-rect";

        const string kShadingMode = "Shading Mode";
        const string kMiscellaneous = "Miscellaneous";
        const string kDeferred = "Deferred";
        const string kLighting = "Lighting";
        const string kRealtimeGI = "Realtime Global Illumination";
        const string kBakedGI = "Baked Global Illumination";

        static readonly CameraMode[] s_BuiltinCameraModes =
        {
            new CameraMode(DrawCameraMode.Textured, "Shaded", kShadingMode, false),
            new CameraMode(DrawCameraMode.Wireframe, "Wireframe", kShadingMode, false),
            new CameraMode(DrawCameraMode.TexturedWire, "Shaded Wireframe", kShadingMode, false),
            new CameraMode(DrawCameraMode.GIContributorsReceivers, "Contributors / Receivers", kLighting),
            new CameraMode(DrawCameraMode.ShadowCascades, "Shadow Cascades", kLighting),
            new CameraMode(DrawCameraMode.RealtimeIndirect, "Indirect", kRealtimeGI),
            new CameraMode(DrawCameraMode.RealtimeDirectionality, "Directionality", kRealtimeGI),
            new CameraMode(DrawCameraMode.RealtimeAlbedo, "Albedo", kRealtimeGI),
            new CameraMode(DrawCameraMode.RealtimeEmissive, "Emissive", kRealtimeGI),
            new CameraMode(DrawCameraMode.RealtimeCharting, "UV Charts", kRealtimeGI),
            new CameraMode(DrawCameraMode.Systems, "Systems", kRealtimeGI),
            new CameraMode(DrawCameraMode.Clustering, "Clustering", kRealtimeGI),
            new CameraMode(DrawCameraMode.LitClustering, "Lit Clustering", kRealtimeGI),
            new CameraMode(DrawCameraMode.BakedLightmap, "Baked Lightmap", kBakedGI),
            new CameraMode(DrawCameraMode.BakedDirectionality, "Directionality", kBakedGI),
            new CameraMode(DrawCameraMode.ShadowMasks, "Shadowmask", kBakedGI),
            new CameraMode(DrawCameraMode.BakedAlbedo, "Albedo", kBakedGI),
            new CameraMode(DrawCameraMode.BakedEmissive, "Emissive", kBakedGI),
            new CameraMode(DrawCameraMode.BakedCharting, "UV Charts", kBakedGI),
            new CameraMode(DrawCameraMode.BakedTexelValidity, "Texel Validity", kBakedGI),
            new CameraMode(DrawCameraMode.BakedUVOverlap, "UV Overlap", kBakedGI),
            new CameraMode(DrawCameraMode.BakedIndices, "Lightmap Indices", kBakedGI),
            new CameraMode(DrawCameraMode.LightOverlap, "Light Overlap", kBakedGI),
            new CameraMode(DrawCameraMode.DeferredDiffuse, "Albedo", kDeferred),
            new CameraMode(DrawCameraMode.DeferredSpecular, "Specular", kDeferred),
            new CameraMode(DrawCameraMode.DeferredSmoothness, "Smoothness", kDeferred),
            new CameraMode(DrawCameraMode.DeferredNormal, "Normal", kDeferred),
            new CameraMode(DrawCameraMode.RenderPaths, "Render Paths", kMiscellaneous),
            new CameraMode(DrawCameraMode.AlphaChannel, "Alpha Channel", kMiscellaneous),
            new CameraMode(DrawCameraMode.Overdraw, "Overdraw", kMiscellaneous),
            new CameraMode(DrawCameraMode.Mipmaps, "Mipmaps", kMiscellaneous),
            new CameraMode(DrawCameraMode.TextureStreaming, "Texture Mipmap Streaming", kMiscellaneous),
            new CameraMode(DrawCameraMode.SpriteMask, "Sprite Mask", kMiscellaneous),
            new CameraMode(DrawCameraMode.ValidateAlbedo, "Validate Albedo", kMiscellaneous),
            new CameraMode(DrawCameraMode.ValidateMetalSpecular, "Validate Metal Specular", kMiscellaneous),
        };

        static readonly List<CameraMode> s_UserDefinedModes = new List<CameraMode>();

        [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
        [global::System.Obsolete("m_SceneLighting has been deprecated. Use sceneLighting instead (UnityUpgradable) -> UnityEditor.SceneView.sceneLighting", true)]
        public bool m_SceneLighting = Compat.DefaultConstructorStateMeasured;

        [global::System.Obsolete("m_AudioPlay has been deprecated. Use audioPlay instead (UnityUpgradable) -> audioPlay")]
        public bool m_AudioPlay;

        [SerializeField] bool m_SceneIsLit;
        [SerializeField] bool m_Gizmos;
        [SerializeField] SceneViewGrid m_Grid;
        [SerializeField] bool m_2DMode;
        [SerializeField] internal AnimatedValues.AnimVector3 m_Position;
        [SerializeField] internal AnimatedValues.AnimQuaternion m_Rotation;
        [SerializeField] AnimatedValues.AnimFloat m_Size;
        [SerializeField] internal AnimatedValues.AnimBool m_Ortho;
        [SerializeField] Quaternion m_LastSceneViewRotation;
        [SerializeField] bool m_LastSceneViewOrtho;
        [SerializeField] CameraMode m_CameraMode;
        [SerializeField] SceneViewState m_SceneViewState;
        VisualElement m_CameraViewVisualElement;
        [NonSerialized] Camera m_Camera;
        [NonSerialized] bool m_OwnsCamera = true;
        [NonSerialized] bool m_IsUsingSceneFiltering;
        [ThreadStatic] static Camera s_PendingExternalCamera;

        Action<CameraMode> m_OnCameraModeChanged;
        Action<bool> m_GridVisibilityChanged;
        Action<bool> m_SceneLightingChanged;
        Action<bool> m_DrawGizmosChanged;
        Action<bool> m_ModeChanged2D;
        Func<CameraMode, bool> m_OnValidateCameraMode;

        public SceneView()
        {
            if (!Compat.DefaultConstructorStateMeasured)
                return;
            depthBufferBits = 32;
            m_SceneIsLit = true;
            m_Gizmos = true;
            m_Position = new AnimatedValues.AnimVector3(Vector3.zero);
            m_Rotation = new AnimatedValues.AnimQuaternion(kDefaultRotation);
            m_Size = new AnimatedValues.AnimFloat(kDefaultViewSize);
            m_Ortho = new AnimatedValues.AnimBool();
        }

        void EnsureAnimFields()
        {
            m_Position ??= new AnimatedValues.AnimVector3(Vector3.zero);
            m_Rotation ??= new AnimatedValues.AnimQuaternion(kDefaultRotation);
            m_Size ??= new AnimatedValues.AnimFloat(kDefaultViewSize);
            m_Ortho ??= new AnimatedValues.AnimBool();
        }

        internal void Awake()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.Awake");
                return;
            }
            EnsureAnimFields();
            m_SceneViewState ??= new SceneViewState();
            if (s_PendingExternalCamera == null && (m_2DMode || EditorSettings.defaultBehaviorMode == EditorBehaviorMode.Mode2D))
            {
                m_LastSceneViewRotation = kDefaultRotation;
                m_LastSceneViewOrtho = false;
                m_Rotation.value = Quaternion.identity;
                m_Ortho.value = true;
                if (!m_2DMode)
                {
                    m_2DMode = true;
                    m_ModeChanged2D?.Invoke(true);
                }
                if (Tools.current == Tool.Move)
                    Tools.current = Tool.Rect;
            }
        }

        internal static void ClearDomainState()
        {
            s_UserDefinedModes.Clear();
            PruneSceneViews();
            if (s_LastActiveSceneView == null)
                s_LastActiveSceneView = null;
            s_CurrentDrawingSceneView = null;
        }

        static void PruneSceneViews()
        {
            for (int i = s_SceneViews.Count - 1; i >= 0; i--)
            {
                if (s_SceneViews[i] is not SceneView sv || sv == null)
                    s_SceneViews.RemoveAt(i);
            }
        }

        void CreateCamera()
        {
            if (m_Camera != null) return;
            var go = EditorUtility.CreateGameObjectWithHideFlags("SceneCamera", HideFlags.HideAndDontSave, typeof(Camera));
            var cam = go.GetComponent<Camera>();
            cam.enabled = false;
            cam.cameraType = CameraType.SceneView;
            cam.hideFlags = HideFlags.HideAndDontSave;
            cam.fieldOfView = kDefaultPerspectiveFov;
            cam.nearClipPlane = 0.3f;
            cam.farClipPlane = 1000f;
            cam.cullingMask = -1;
            m_Camera = cam;
        }

        void DestroyCamera()
        {
            if (m_OwnsCamera)
            {
                if (m_Camera != null)
                    DestroyImmediate(m_Camera.gameObject, true);
            }
            else
            {
                m_Camera = null;
            }
        }

        internal static SceneView CreateBackingForCamera(Camera camera)
        {
            if (camera == null || camera.m_Destroyed) return null;
            if (!Compat.DefaultConstructorStateMeasured || !Compat.SceneViewHelpersMeasured)
                return null;
            s_PendingExternalCamera = camera;
            try
            {
                var sv = CreateInstance<SceneView>();
                sv.hideFlags = HideFlags.HideAndDontSave;
                if (sv.m_Camera == null)
                {
                    sv.m_Camera = camera;
                    sv.m_OwnsCamera = false;
                }
                sv.m_SceneViewState ??= new SceneViewState();
                if (!s_SceneViews.Contains(sv))
                    s_SceneViews.Add(sv);
                return sv;
            }
            finally
            {
                s_PendingExternalCamera = null;
            }
        }

        internal static SceneView SetCurrentDrawingSceneView(SceneView sv)
        {
            var prev = s_CurrentDrawingSceneView;
            s_CurrentDrawingSceneView = sv;
            return prev;
        }

        internal void SyncBackingCameraAndTransform(Camera camera, Vector3 pivot, Quaternion rotation, float size, bool ortho)
        {
            if (camera != null && !camera.m_Destroyed)
            {
                m_Camera = camera;
                m_OwnsCamera = false;
            }
            EnsureAnimFields();
            m_Position.value = pivot;
            m_Rotation.value = rotation;
            m_Size.value = ValidateSceneSize(Mathf.Abs(size));
            m_Ortho.value = ortho;
            if (Compat.SceneViewHelpersMeasured && !s_SceneViews.Contains(this))
                s_SceneViews.Add(this);
        }

        internal void ApplyEditModeSettings(bool showSkybox, bool showImageEffects, bool sceneLighting, bool is2DMode, DrawCameraMode drawMode, bool audioPlay = false)
        {
            m_SceneViewState ??= new SceneViewState();
            m_SceneViewState.showSkybox = showSkybox;
            m_SceneViewState.showImageEffects = showImageEffects;
            m_SceneIsLit = sceneLighting;
            m_2DMode = is2DMode;
#pragma warning disable CS0618
            m_AudioPlay = audioPlay;
#pragma warning restore CS0618
            if (m_CameraMode.drawMode != drawMode || string.IsNullOrEmpty(m_CameraMode.name))
                m_CameraMode = GetBuiltinCameraMode(drawMode);
        }

        internal void SetEditModeShowSkybox(bool showSkybox)
        {
            m_SceneViewState ??= new SceneViewState();
            m_SceneViewState.showSkybox = showSkybox;
        }

        internal void SetEditModeShowImageEffects(bool showImageEffects)
        {
            m_SceneViewState ??= new SceneViewState();
            m_SceneViewState.showImageEffects = showImageEffects;
        }

        internal void SetEditModeEffectsEnabled(bool fxEnabled)
        {
            m_SceneViewState ??= new SceneViewState();
            m_SceneViewState.fxEnabled = fxEnabled;
        }

        internal void SetEditModeShowFog(bool showFog)
        {
            m_SceneViewState ??= new SceneViewState();
            m_SceneViewState.showFog = showFog;
        }

        internal void SetEditModeShowFlares(bool showFlares)
        {
            m_SceneViewState ??= new SceneViewState();
            m_SceneViewState.showFlares = showFlares;
        }

        internal void SetEditModeShowParticles(bool showParticles)
        {
            m_SceneViewState ??= new SceneViewState();
            m_SceneViewState.showParticleSystems = showParticles;
        }

        internal void SetEditModeAlwaysRefresh(bool alwaysRefresh)
        {
            m_SceneViewState ??= new SceneViewState();
            m_SceneViewState.alwaysRefresh = alwaysRefresh;
        }

        internal void SetEditModeSceneLighting(bool sceneLighting)
        {
            m_SceneIsLit = sceneLighting;
        }

        internal void SetEditModeAudioPlay(bool audioPlay)
        {
#pragma warning disable CS0618
            m_AudioPlay = audioPlay;
#pragma warning restore CS0618
        }

        internal void SetEditModeIs2D(bool is2DMode)
        {
            m_2DMode = is2DMode;
        }

        internal void SetEditModeDrawMode(DrawCameraMode drawMode)
        {
            if (m_CameraMode.drawMode != drawMode || string.IsNullOrEmpty(m_CameraMode.name))
                m_CameraMode = GetBuiltinCameraMode(drawMode);
        }

        void UnregisterSceneView()
        {
            s_SceneViews.Remove(this);
            for (int i = s_SceneViews.Count - 1; i >= 0; i--)
            {
                if (s_SceneViews[i] is not SceneView sv || sv == null)
                    s_SceneViews.RemoveAt(i);
            }
            if (ReferenceEquals(s_LastActiveSceneView, this))
                lastActiveSceneView = s_SceneViews.Count > 0 ? (SceneView)s_SceneViews[0] : null;
        }

        public Camera camera
        {
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            get
            {
                if (!Compat.SceneViewHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.camera");
                    return default;
                }
                return m_Camera;
            }
        }

        public static Color selectedOutlineColor
        {
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            get
            {
                if (!Compat.SceneViewHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.selectedOutlineColor");
                    return default;
                }
                return s_SelectedOutlineColor.Color;
            }
        }

        public bool isUsingSceneFiltering
        {
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            get
            {
                if (!Compat.SceneViewHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.isUsingSceneFiltering");
                    return default;
                }
                return m_IsUsingSceneFiltering;
            }
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal void SetSceneViewFiltering(bool enable)
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.SetSceneViewFiltering");
                return;
            }
            m_IsUsingSceneFiltering = enable;
        }

        public event Func<CameraMode, bool> onValidateCameraMode
        {
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            add
            {
                if (!Compat.SceneViewHelpersMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.onValidateCameraMode"); return; }
                m_OnValidateCameraMode += value;
            }
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            remove
            {
                if (!Compat.SceneViewHelpersMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.onValidateCameraMode"); return; }
                m_OnValidateCameraMode -= value;
            }
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        public bool IsCameraDrawModeEnabled(CameraMode mode)
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.IsCameraDrawModeEnabled");
                return default;
            }
            if (!m_Camera)
                throw ObjectErrors.Argument(m_Camera, "camera");
            bool usingSrp = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline != null;
            if (usingSrp)
            {
                Stubs.Ignored("UnityEditor.SceneView.IsCameraDrawModeEnabled (SRP)",
                    $"SRP camera draw-mode support for DrawCameraMode.{mode.drawMode} is unmeasured");
            }
            switch (mode.drawMode)
            {
                case DrawCameraMode.Textured:
                case DrawCameraMode.Wireframe:
                case DrawCameraMode.TexturedWire:
                    break;
                case DrawCameraMode.DeferredDiffuse:
                case DrawCameraMode.DeferredSpecular:
                case DrawCameraMode.DeferredSmoothness:
                case DrawCameraMode.DeferredNormal:
                    if (usingSrp || m_Camera.actualRenderingPath != RenderingPath.DeferredShading)
                        return false;
                    Stubs.Ignored("UnityEditor.SceneView.IsCameraDrawModeEnabled (Deferred)",
                        $"Deferred DrawCameraMode.{mode.drawMode} is unmeasured under DeferredShading");
                    break;
                default:
                    Stubs.Ignored("UnityEditor.SceneView.IsCameraDrawModeEnabled (unmeasured DrawCameraMode)",
                        $"DrawCameraMode.{mode.drawMode} is unmeasured; consulting onValidateCameraMode only");
                    break;
            }
            if (m_OnValidateCameraMode == null) return true;
            foreach (Delegate del in m_OnValidateCameraMode.GetInvocationList())
            {
                if (del is Func<CameraMode, bool> validator && !validator(mode))
                    return false;
            }
            return true;
        }

        internal static List<CameraMode> userDefinedModes
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.userDefinedModes");
                    return new List<CameraMode>();
                }
                return s_UserDefinedModes;
            }
        }

        public static CameraMode AddCameraMode(string name, string section)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.AddCameraMode");
                return default;
            }
            if (string.IsNullOrEmpty(name))
                throw new ArgumentException("Cannot be null or empty", nameof(name));
            if (string.IsNullOrEmpty(section))
                throw new ArgumentException("Cannot be null or empty", nameof(section));
            var newMode = new CameraMode(DrawCameraMode.UserDefined, name, section);
            if (s_UserDefinedModes.Contains(newMode))
                throw new InvalidOperationException($"A mode named {name} already exists in section {section}");
            s_UserDefinedModes.Add(newMode);
            return newMode;
        }

        public static void ClearUserDefinedCameraModes()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.ClearUserDefinedCameraModes");
                return;
            }
            s_UserDefinedModes.Clear();
        }

        public static CameraMode GetBuiltinCameraMode(DrawCameraMode mode)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.GetBuiltinCameraMode");
                return default;
            }
            if (mode == DrawCameraMode.Normal)
                mode = DrawCameraMode.Textured;
            for (int i = 0; i < s_BuiltinCameraModes.Length; i++)
            {
                if (s_BuiltinCameraModes[i].drawMode == mode)
                    return s_BuiltinCameraModes[i];
            }
            throw new InvalidOperationException($"Sequence contains no matching element for {mode}");
        }

        static bool IsValidCameraMode(CameraMode mode)
        {
            for (int i = 0; i < s_BuiltinCameraModes.Length; i++)
            {
                if (s_BuiltinCameraModes[i] == mode)
                    return true;
            }
            return s_UserDefinedModes.Contains(mode);
        }

        public bool audioPlay
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.audioPlay");
                    return default;
                }
#pragma warning disable CS0618
                return m_AudioPlay;
#pragma warning restore CS0618
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.audioPlay");
                    return;
                }
#pragma warning disable CS0618
                m_AudioPlay = value;
#pragma warning restore CS0618
            }
        }

        public bool sceneLighting
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.sceneLighting");
                    return default;
                }
                return m_SceneIsLit;
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.sceneLighting");
                    return;
                }
                if (m_SceneIsLit == value) return;
                m_SceneIsLit = value;
                m_SceneLightingChanged?.Invoke(value);
            }
        }

        public bool drawGizmos
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.drawGizmos");
                    return default;
                }
                return m_Gizmos;
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.drawGizmos");
                    return;
                }
                if (m_Gizmos == value) return;
                m_Gizmos = value;
                m_DrawGizmosChanged?.Invoke(value);
            }
        }

        internal SceneViewGrid sceneViewGrids
        {
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            get
            {
                if (!Compat.SceneViewHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.sceneViewGrids");
                    return default;
                }
                return m_Grid;
            }
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal void ResetGridPivot()
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.ResetGridPivot");
                return;
            }
            sceneViewGrids.SetAllGridsPivot(Vector3.zero);
        }

        void GridOnGridVisibilityChanged(bool visible)
        {
            m_GridVisibilityChanged?.Invoke(visible);
        }

        public bool showGrid
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.showGrid");
                    return default;
                }
                return sceneViewGrids.showGrid;
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.showGrid");
                    return;
                }
                sceneViewGrids.showGrid = value;
            }
        }

        internal bool showGlobalGrid
        {
            get => showGrid;
            set => showGrid = value;
        }

        public Quaternion lastSceneViewRotation
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.lastSceneViewRotation");
                    return default;
                }
                if (m_LastSceneViewRotation == new Quaternion(0f, 0f, 0f, 0f))
                    m_LastSceneViewRotation = Quaternion.identity;
                return m_LastSceneViewRotation;
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.lastSceneViewRotation");
                    return;
                }
                m_LastSceneViewRotation = value;
            }
        }

        public bool in2DMode
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.in2DMode");
                    return default;
                }
                return m_2DMode;
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.in2DMode");
                    return;
                }
                if (m_2DMode == value) return;
                m_2DMode = value;
                EnsureAnimFields();
                if (m_2DMode)
                {
                    m_LastSceneViewRotation = m_Rotation.target;
                    m_LastSceneViewOrtho = m_Ortho.value;
                    m_Rotation.value = Quaternion.identity;
                    m_Ortho.value = true;
                }
                else
                {
                    m_Rotation.value = m_LastSceneViewRotation;
                    m_Ortho.value = m_LastSceneViewOrtho;
                }
                Stubs.Ignored("UnityEditor.SceneView.On2DModeChange.tools", "SceneView 2D mode transition does not update Tools or animate LookAt");
                m_ModeChanged2D?.Invoke(value);
            }
        }

        public bool orthographic
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.orthographic");
                    return default;
                }
                EnsureAnimFields();
                return m_Ortho.value;
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.orthographic");
                    return;
                }
                EnsureAnimFields();
                m_Ortho.value = value;
            }
        }

        public Vector3 pivot
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.pivot");
                    return default;
                }
                EnsureAnimFields();
                return m_Position.value;
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.pivot");
                    return;
                }
                EnsureAnimFields();
                m_Position.value = value;
            }
        }

        public Quaternion rotation
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.rotation");
                    return default;
                }
                EnsureAnimFields();
                return m_2DMode ? Quaternion.identity : m_Rotation.value;
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.rotation");
                    return;
                }
                if (m_2DMode)
                {
                    Debug.LogWarning("SceneView rotation is fixed to identity when in 2D mode. This will be an error in future versions of Unity.");
                }
                else
                {
                    EnsureAnimFields();
                    m_Rotation.value = value;
                }
            }
        }

        static float ValidateSceneSize(float value)
        {
            if (value == 0f || float.IsNaN(value)) return float.Epsilon;
            if (value > k_MaxSceneViewSize) return k_MaxSceneViewSize;
            if (value < -k_MaxSceneViewSize) return -k_MaxSceneViewSize;
            return value;
        }

        public float size
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.size");
                    return default;
                }
                EnsureAnimFields();
                return m_Size.value;
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.size");
                    return;
                }
                EnsureAnimFields();
                m_Size.value = ValidateSceneSize(value);
            }
        }

        float perspectiveFov => Compat.SceneViewHelpersMeasured && cameraSettings != null
            ? cameraSettings.fieldOfView
            : kDefaultPerspectiveFov;

        static float GetPerspectiveCameraDistance(float objectSize, float fov) =>
            objectSize / Mathf.Sin(fov * 0.5f * Mathf.Deg2Rad);

        static Camera RequireLiveCamera(Camera cam)
        {
            if (ReferenceEquals(cam, null)) throw new NullReferenceException();
            if (!cam) throw ObjectErrors.Receiver(cam);
            return cam;
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal float CalcCameraDist()
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.CalcCameraDist");
                return default;
            }
            EnsureAnimFields();
            float fov = m_Ortho.Fade(perspectiveFov, 0f);
            if (fov > kOrthoThresholdAngle)
            {
                RequireLiveCamera(m_Camera).orthographic = false;
                return GetPerspectiveCameraDistance(size, fov);
            }
            return 0f;
        }

        /// <summary>
        /// Distance from the scene camera to the pivot (measured: tests/projects/sceneviewhelpers
        /// <c>sceneView.cameraDistance.*</c>).
        /// </summary>
        public float cameraDistance
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.cameraDistance");
                    return default;
                }
                EnsureAnimFields();
                float res;
                if (Compat.SceneViewHelpersMeasured)
                {
                    if (!RequireLiveCamera(m_Camera).orthographic)
                    {
                        float fov = m_Ortho.Fade(perspectiveFov, 0f);
                        res = GetPerspectiveCameraDistance(size, fov);
                    }
                    else
                    {
                        res = size * 2f;
                    }
                }
                else
                {
                    float fov = m_Ortho.Fade(kDefaultPerspectiveFov, 0f);
                    if (fov > kOrthoThresholdAngle)
                    {
                        res = size / Mathf.Sin(fov * 0.5f * Mathf.Deg2Rad);
                    }
                    else
                    {
                        Stubs.Ignored("UnityEditor.SceneView.cameraDistance.orthographic", "SceneView has no active camera; using orthographic size * 2f");
                        res = size * 2f;
                    }
                }
                return Mathf.Clamp(res, -k_MaxSceneViewSize, k_MaxSceneViewSize);
            }
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        public void FixNegativeSize()
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.FixNegativeSize");
                return;
            }
            EnsureAnimFields();
            if (size == 0f)
                size = float.Epsilon;
            float fov = perspectiveFov;
            if (size < 0f)
            {
                float distance = GetPerspectiveCameraDistance(size, fov);
                Vector3 p = m_Position.value + rotation * new Vector3(0f, 0f, -distance);
                size = -size;
                distance = GetPerspectiveCameraDistance(size, fov);
                m_Position.value = p + rotation * new Vector3(0f, 0f, distance);
            }
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        public void LookAt(Vector3 point)
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.LookAt");
                return;
            }
            EnsureAnimFields();
            FixNegativeSize();
            m_Position.target = point;
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        public void LookAt(Vector3 point, Quaternion direction)
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.LookAt");
                return;
            }
            EnsureAnimFields();
            FixNegativeSize();
            m_Position.target = point;
            m_Rotation.target = direction;
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        public void LookAt(Vector3 point, Quaternion direction, float newSize)
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.LookAt");
                return;
            }
            EnsureAnimFields();
            FixNegativeSize();
            m_Position.target = point;
            m_Rotation.target = direction;
            m_Size.target = ValidateSceneSize(Mathf.Abs(newSize));
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        public void LookAt(Vector3 point, Quaternion direction, float newSize, bool ortho)
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.LookAt");
                return;
            }
            LookAt(point, direction, newSize, ortho, false);
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        public void LookAt(Vector3 point, Quaternion direction, float newSize, bool ortho, bool instant)
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.LookAt");
                return;
            }
            EnsureAnimFields();
            FixNegativeSize();
            if (instant)
            {
                m_Position.value = point;
                m_Rotation.value = direction;
                size = Mathf.Abs(newSize);
                m_Ortho.value = ortho;
            }
            else
            {
                m_Position.target = point;
                m_Rotation.target = direction;
                m_Size.target = ValidateSceneSize(Mathf.Abs(newSize));
                m_Ortho.target = ortho;
            }
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        public void LookAtDirect(Vector3 point, Quaternion direction)
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.LookAtDirect");
                return;
            }
            EnsureAnimFields();
            FixNegativeSize();
            m_Position.value = point;
            m_Rotation.value = direction;
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        public void LookAtDirect(Vector3 point, Quaternion direction, float newSize)
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.LookAtDirect");
                return;
            }
            EnsureAnimFields();
            FixNegativeSize();
            m_Position.value = point;
            m_Rotation.value = direction;
            size = Mathf.Abs(newSize);
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        public bool Frame(Bounds bounds, bool instant = true)
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.Frame");
                return default;
            }
            float newSize = bounds.extents.magnitude;
            if (float.IsInfinity(newSize))
                return false;
            if (newSize < Mathf.Epsilon)
                newSize = kDefaultViewSize;
            EnsureAnimFields();
            LookAt(bounds.center, m_Rotation.target, newSize, m_Ortho.value, instant);
            return true;
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        public void MoveToView()
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.MoveToView");
                return;
            }
            FixNegativeSize();
            Vector3 dif = pivot - Tools.handlePosition;
            var transforms = Selection.transforms;
            Undo.RecordObjects(transforms, "Move to view");
            for (int i = 0; i < transforms.Length; i++)
            {
                if (transforms[i] != null)
                    transforms[i].position += dif;
            }
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        public void MoveToView(Transform target)
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.MoveToView");
                return;
            }
            target.position = pivot;
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        public void AlignViewToObject(Transform t)
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.AlignViewToObject");
                return;
            }
            FixNegativeSize();
            size = kDefaultViewSize;
            LookAt(t.position + t.forward * CalcCameraDist(), t.rotation);
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal static void AddCursorRect(Rect rect, MouseCursor cursor)
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.AddCursorRect");
                return;
            }
            var eventType = Event.current.type;
            if (eventType == EventType.Repaint || eventType == EventType.MouseMove)
                Stubs.Ignored("UnityEditor.SceneView.AddCursorRect", "SceneView cursor rects are not rendered");
        }

        internal float targetSize
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.targetSize");
                    return default;
                }
                EnsureAnimFields();
                return m_Size.target;
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.targetSize");
                    return;
                }
                EnsureAnimFields();
                m_Size.target = ValidateSceneSize(value);
            }
        }

        internal Quaternion cameraTargetRotation
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.cameraTargetRotation");
                    return default;
                }
                EnsureAnimFields();
                return m_Rotation.target;
            }
        }

        internal Vector3 cameraTargetPosition
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.cameraTargetPosition");
                    return default;
                }
                EnsureAnimFields();
                return m_Position.target + m_Rotation.target * new Vector3(0f, 0f, -cameraDistance);
            }
        }

        [global::System.Obsolete("Use cameraMode instead", false)]
        public DrawCameraMode renderMode
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.renderMode");
                    return default;
                }
                return m_CameraMode.drawMode;
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.renderMode");
                    return;
                }
                if (value == DrawCameraMode.UserDefined)
                    throw new ArgumentException("Use cameraMode to set user-defined modes");
                cameraMode = GetBuiltinCameraMode(value);
            }
        }

        public CameraMode cameraMode
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.cameraMode");
                    return default;
                }
                if (string.IsNullOrEmpty(m_CameraMode.name))
                    m_CameraMode = GetBuiltinCameraMode(m_CameraMode.drawMode);
                return m_CameraMode;
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.cameraMode");
                    return;
                }
                if (!IsValidCameraMode(value))
                    throw new ArgumentException($"The provided camera mode {value} is not registered!");
                m_CameraMode = value;
                m_OnCameraModeChanged?.Invoke(m_CameraMode);
            }
        }

        public SceneViewState sceneViewState
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.sceneViewState");
                    return default;
                }
                return m_SceneViewState;
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.sceneViewState");
                    return;
                }
                m_SceneViewState = value;
            }
        }

        static IMGUIContainer CreateCameraRectVisualElement()
        {
            var container = new IMGUIContainer
            {
                name = kCameraRectVisualElementName,
                pickingMode = PickingMode.Position,
                requireMeasureFunction = false,
            };
            container.style.overflow = Overflow.Hidden;
            container.style.flexGrow = 1f;
            return container;
        }

        internal VisualElement cameraViewVisualElement
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.cameraViewVisualElement");
                    return default;
                }
                return m_CameraViewVisualElement ??= CreateCameraRectVisualElement();
            }
        }

        public Rect cameraViewport
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.cameraViewport");
                    return default;
                }
                return cameraViewVisualElement.rect;
            }
        }

        public event Action<CameraMode> onCameraModeChanged
        {
            add
            {
                if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.onCameraModeChanged"); return; }
                m_OnCameraModeChanged += value;
            }
            remove
            {
                if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.onCameraModeChanged"); return; }
                m_OnCameraModeChanged -= value;
            }
        }

        public event Action<bool> gridVisibilityChanged
        {
            add
            {
                if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.gridVisibilityChanged"); return; }
                m_GridVisibilityChanged += value;
            }
            remove
            {
                if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.gridVisibilityChanged"); return; }
                m_GridVisibilityChanged -= value;
            }
        }

        internal event Action<bool> sceneLightingChanged
        {
            add
            {
                if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.sceneLightingChanged"); return; }
                m_SceneLightingChanged += value;
            }
            remove
            {
                if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.sceneLightingChanged"); return; }
                m_SceneLightingChanged -= value;
            }
        }

        internal event Action<bool> drawGizmosChanged
        {
            add
            {
                if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.drawGizmosChanged"); return; }
                m_DrawGizmosChanged += value;
            }
            remove
            {
                if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.drawGizmosChanged"); return; }
                m_DrawGizmosChanged -= value;
            }
        }

        internal event Action<bool> modeChanged2D
        {
            add
            {
                if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.modeChanged2D"); return; }
                m_ModeChanged2D += value;
            }
            remove
            {
                if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.modeChanged2D"); return; }
                m_ModeChanged2D -= value;
            }
        }

        [Unbound.ImplementedIn("6000.0")]
        public override void OnEnable()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.OnEnable");
                return;
            }
            titleContent = GetLocalizedTitleContent();
            autoRepaintOnSceneChange = true;
            wantsMouseMove = true;
            wantsLessLayoutEvents = true;
            wantsMouseEnterLeaveWindow = true;
            if (Compat.SceneViewHelpersMeasured)
            {
                if (m_Grid == null)
                    m_Grid = new SceneViewGrid();
                sceneViewGrids.OnEnable(this);
                ResetGridPivot();
                sceneViewGrids.gridVisibilityChanged += GridOnGridVisibilityChanged;
                if (s_PendingExternalCamera != null)
                {
                    m_Camera = s_PendingExternalCamera;
                    m_OwnsCamera = false;
                }
                else
                {
                    CreateCamera();
                }
                if (!s_SceneViews.Contains(this))
                    s_SceneViews.Add(this);
            }
            if (Compat.EditorHandlesManipulatorsMeasured)
                m_SceneViewMotion ??= new SceneViewMotion();
        }

        internal SceneViewMotion sceneViewMotion
        {
            [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
            get
            {
                if (!Compat.EditorHandlesManipulatorsMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.sceneViewMotion");
                    return default;
                }
                return m_SceneViewMotion;
            }
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        public override void OnDisable()
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.OnDisable");
                return;
            }
            if (m_Grid != null)
            {
                sceneViewGrids.gridVisibilityChanged -= GridOnGridVisibilityChanged;
                sceneViewGrids.OnDisable(this);
            }
            DestroyCamera();
            UnregisterSceneView();
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        public void OnDestroy()
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.OnDestroy");
                return;
            }
        }

        void OnFocus()
        {
            if (Compat.SceneViewHelpersMeasured)
                lastActiveSceneView = this;
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal void OnLostFocus()
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.OnLostFocus");
                return;
            }
        }

        public static Action<SceneView, SceneView> lastActiveSceneViewChanged;

        [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] [global::System.@ObsoleteAttribute("onSceneGUIDelegate has been deprecated. Use duringSceneGui instead.")]
        public static OnSceneFunc onSceneGUIDelegate;

        public static ArrayList sceneViews => s_SceneViews;

        public static SceneView lastActiveSceneView
        {
            get
            {
                if (Compat.SceneViewHelpersMeasured && s_LastActiveSceneView == null && s_SceneViews.Count > 0)
                    lastActiveSceneView = s_SceneViews[0] as SceneView;
                return s_LastActiveSceneView;
            }
            private set
            {
                if (ReferenceEquals(value, s_LastActiveSceneView))
                    return;
                var oldValue = s_LastActiveSceneView;
                s_LastActiveSceneView = value;
                if (Compat.SceneViewHelpersMeasured)
                    lastActiveSceneViewChanged?.Invoke(oldValue, value);
            }
        }

        public static SceneView currentDrawingSceneView => s_CurrentDrawingSceneView;

        public static Camera[] GetAllSceneCameras()
        {
            if (!Compat.SceneViewHelpersMeasured)
                return Array.Empty<Camera>();
            PruneSceneViews();
            if (s_SceneViews.Count == 0)
                return Array.Empty<Camera>();
            var cams = new List<Camera>(s_SceneViews.Count);
            for (int i = 0; i < s_SceneViews.Count; i++)
            {
                if (s_SceneViews[i] is SceneView sv && sv != null && sv.m_Camera != null)
                    cams.Add(sv.m_Camera);
            }
            return cams.Count == 0 ? Array.Empty<Camera>() : cams.ToArray();
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal static Camera GetLastActiveSceneViewCamera()
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.GetLastActiveSceneViewCamera");
                return default;
            }
            PruneSceneViews();
            return lastActiveSceneView != null ? lastActiveSceneView.camera : null;
        }

        public static void RepaintAll() { }

        public static bool FrameLastActiveSceneView() => false;

        public static bool FrameLastActiveSceneViewWithLock() => false;

        internal static Transform GetDefaultParentObjectIfSet()
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.GetDefaultParentObjectIfSet");
                return default;
            }
            return null;
        }

#pragma warning disable CS0067 // No scene view draws.
        public static event Action<SceneView> beforeSceneGui;
        public static event Action<SceneView> duringSceneGui;
#pragma warning restore CS0067

        [global::System.@ObsoleteAttribute("OnSceneFunc() has been deprecated. Use System.Action instead.")] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] public delegate void OnSceneFunc(SceneView sceneView);
    }

    public sealed partial class Handles
    {
        /// <summary>Whether the Game view has its Gizmos toggle enabled, initially false.</summary>
        [Unbound.EditorFaithful("measured: tests/projects/editor sceneView.gizmos")]
        public static bool ShouldRenderGizmos() => Gizmos.GameViewEnabled;
    }
}

namespace UnityEditor
{
    [Serializable]
    internal abstract partial class PlayModeView : EditorWindow
    {
        protected bool showGizmos { get => UnityEngine.Gizmos.GameViewEnabled; set { UnityEngine.Gizmos.GameViewEnabled = value; } }

        /// <summary>The main play-mode view's target size: <c>(640, 480)</c> when no PlayModeView
        /// window is open (measured: tests/projects/editorguirest <c>gameViewSize.*</c>); logs
        /// ignored if a <see cref="PlayModeView"/> window is open (unmeasured).</summary>
        [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
        internal static Vector2 GetMainPlayModeViewTargetSize()
        {
            if (!Compat.EditorGuiRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PlayModeView.GetMainPlayModeViewTargetSize");
                return default;
            }
            if (HasOpenInstances<PlayModeView>())
                Stubs.Ignored("UnityEditor.PlayModeView.GetMainPlayModeViewTargetSize (open window)",
                    "open PlayModeView target size is unmeasured; returning default (640, 480)");
            return new Vector2(640f, 480f);
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal static void RepaintAll()
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PlayModeView.RepaintAll");
                return;
            }
        }
    }

    [global::UnityEditor.@EditorWindowTitleAttribute(title = "Game", useTypeNameAsIconName = true)] internal partial class GameView : PlayModeView
    {
        const int kSizeGroupCount = 10;
        const float kDefaultToolbarHeight = 21f;
        const float kDefaultMinScale = 1f;
        const float kDefaultMaxScale = 5f;

        enum SizeGroupKey
        {
            Standalone = 0,
            iOS = 2,
            Android = 3,
            HMD = 9,
        }

        [SerializeField] ZoomableArea m_ZoomArea;
        [SerializeField] float m_defaultScale = -1f;
        [SerializeField] bool m_showToolbar = true;

        public GameView()
        {
            if (Compat.DefaultConstructorStateMeasured)
                autoRepaintOnSceneChange = true;
            InitializeZoomArea();
        }

        [Unbound.ImplementedIn("6000.0")]
        public void OnEnable()
        {
            EnsureZoomArea();
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.GameView.OnEnable");
                return;
            }
            wantsLessLayoutEvents = true;
            titleContent = GetLocalizedTitleContent();
            UpdateZoomAreaAndParent();
        }

        float minScale => Mathf.Min(kDefaultMinScale, m_defaultScale > 0f ? m_defaultScale : kDefaultMinScale);
        float maxScale => Mathf.Max(kDefaultMaxScale, minScale);
        bool showToolbar { get => m_showToolbar; set => m_showToolbar = value; }
        Rect viewInWindow
        {
            get
            {
                float top = m_showToolbar ? kDefaultToolbarHeight : 0f;
                return new Rect(0f, top, Mathf.Max(position.width, 0f), Mathf.Max(position.height - top, 0f));
            }
        }
        internal Vector2 zoomAreaScale => m_ZoomArea != null ? m_ZoomArea.scale : Vector2.zero;

        ZoomableArea EnsureZoomArea()
        {
            if (m_ZoomArea == null)
                InitializeZoomArea();
            return m_ZoomArea;
        }

        void InitializeZoomArea()
        {
            m_ZoomArea = new ZoomableArea(true, false)
            {
                uniformScale = true,
                upDirection = ZoomableArea.YDirection.Negative,
            };
        }

        void ConfigureZoomArea()
        {
            if (m_ZoomArea == null)
                return;
            Rect view = viewInWindow;
            if (m_defaultScale <= 0f)
                m_defaultScale = kDefaultMinScale;
            float min = minScale;
            float max = maxScale;
            m_ZoomArea.hScaleMin = min;
            m_ZoomArea.hScaleMax = max;
            m_ZoomArea.vScaleMin = min;
            m_ZoomArea.vScaleMax = max;
            m_ZoomArea.hBaseRangeMin = -view.width * 0.5f;
            m_ZoomArea.hBaseRangeMax = view.width * 0.5f;
            m_ZoomArea.vBaseRangeMin = -view.height * 0.5f;
            m_ZoomArea.vBaseRangeMax = view.height * 0.5f;
            m_ZoomArea.rect = view;
        }

        void UpdateZoomAreaAndParent()
        {
            EnsureZoomArea();
            ConfigureZoomArea();
        }

        void SnapZoom(float newZoom)
        {
            var area = EnsureZoomArea();
            if (float.IsNaN(newZoom) || float.IsInfinity(newZoom))
                return;
            float snapped = Mathf.Clamp(newZoom, area.hScaleMin, area.hScaleMax);
            float rounded = Mathf.Round(snapped);
            if (rounded >= area.hScaleMin && rounded <= area.hScaleMax
                && Mathf.Abs(Mathf.Log(snapped, 2f) - Mathf.Log(rounded, 2f)) <= 0.05f)
            {
                snapped = rounded;
            }
            Vector2 focalPoint = area.shownAreaInsideMargins.center;
            area.SetScaleFocused(focalPoint, new Vector2(snapped, snapped));
        }
        internal bool m_Gizmos;
        [SerializeField] bool[] m_LowResolutionForAspectRatios = Array.Empty<bool>();
        internal bool drawGizmos { get => m_Gizmos; set { m_Gizmos = value; UnityEngine.Gizmos.GameViewEnabled = value; } }

        static SizeGroupKey CurrentSizeGroup()
        {
            if (UnityEngine.XR.XRSettings.enabled && UnityEngine.XR.XRSettings.showDeviceView)
                return SizeGroupKey.HMD;
            return EditorUserBuildSettings.activeBuildTargetGroup switch
            {
                BuildTargetGroup.iOS => SizeGroupKey.iOS,
                BuildTargetGroup.Android => SizeGroupKey.Android,
                _ => SizeGroupKey.Standalone,
            };
        }

        void EnsureLowResolutionForAspectRatios()
        {
            int oldLen = m_LowResolutionForAspectRatios?.Length ?? 0;
            if (oldLen >= kSizeGroupCount)
                return;
            Array.Resize(ref m_LowResolutionForAspectRatios, kSizeGroupCount);
            if (oldLen <= (int)SizeGroupKey.Standalone)
                m_LowResolutionForAspectRatios[(int)SizeGroupKey.Standalone] = GUIUtility.pixelsPerPoint <= 1f;
        }

        public bool forceLowResolutionAspectRatios
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GameView.forceLowResolutionAspectRatios");
                    return default;
                }
                return EditorGUIUtility.pixelsPerPoint == 1f;
            }
        }

        public bool lowResolutionForAspectRatios
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GameView.lowResolutionForAspectRatios");
                    return default;
                }
                EnsureLowResolutionForAspectRatios();
                return m_LowResolutionForAspectRatios[(int)CurrentSizeGroup()];
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GameView.lowResolutionForAspectRatios");
                    return;
                }
                EnsureLowResolutionForAspectRatios();
                m_LowResolutionForAspectRatios[(int)CurrentSizeGroup()] = value;
            }
        }
    }
}
