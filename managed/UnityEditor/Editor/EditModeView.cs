using System;
using System.Collections.Generic;
using System.IO;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unbound.Editor
{
    /// <summary>
    /// Owns the interactive Edit-mode viewport camera, world-space grid, lightweight selection/scene
    /// gizmos, live Edit-mode rendering, and on-demand PNG screenshot capture for <c>unbound edit</c>.
    /// The camera object uses <see cref="HideFlags.HideAndDontSave"/> in
    /// <see cref="SceneRegistry.Detached"/> so it never appears in scene hierarchies, never gets
    /// saved into scene files, and never interferes with Play-mode cameras.
    /// </summary>
    internal static partial class EditModeView
    {
        static GameObject s_CameraObject;
        static Camera s_Camera;
        static SceneView s_SceneView;
        static bool s_ShowGrid = true;
        static bool s_ShowGizmos = true;
        static bool s_ShowSelectionOutline = true;
        static bool s_EffectsEnabled = true;
        static bool s_ShowSkybox = true;
        static bool s_ShowFog = true;
        static bool s_ShowFlares = true;
        static bool s_ShowParticles = true;
        static bool s_ShowAnimatedMaterials = true;
        static bool s_ShowPostProcessing = true;
        static bool s_SceneLighting = true;
        static bool s_SceneAudio;
        static bool s_Is2DMode;
        static bool s_SnapEnabled;
        static float s_MoveSnapStep = 0.25f;
        static float s_RotateSnapStep = 15f;
        static float s_ScaleSnapStep = 0.1f;
        static float s_FlySpeed = 6f;
        static bool s_LockToSelected;
        static int s_LockTargetId;
        static Vector3 s_LastLockTargetPos;
        static bool s_HasLockTargetPos;
        static int s_ShadingMode;
        static byte s_GridPlane; // 0 = Y (XZ), 1 = X (YZ), 2 = Z (XY)
        static Vector3 s_GridOffset = Vector3.zero;
        static bool s_ConsoleErrorPause;
        static int s_GameViewDisplay;
        static bool s_MuteAudio;
        static float s_SavedAudioVolume = 1f;
        static bool s_RenderingEditCamera;
        static RenderTexture s_OutlineMaskRt;
        static readonly HashSet<int> s_OutlinePrimaryIds = new HashSet<int>(16);
        static readonly List<GameObject> s_OutlineRootsScratch = new List<GameObject>(16);

        static bool s_HasSaved3DCam;
        static Vector3 s_Saved3DPos;
        static Quaternion s_Saved3DRot = Quaternion.identity;
        static Vector3 s_Saved3DPivot;
        static float s_Saved3DDist = 10f;
        static bool s_Saved3DOrtho;
        static float s_Saved3DOrthoSize = 5f;

        static Vector3 s_Pivot = Vector3.zero;
        static float s_PivotDistance = 11.18034f;
        static float s_Yaw;
        static float s_Pitch = 20f;

        static Mesh s_GridMinorInner;
        static Mesh s_GridMinorOuter;
        static Mesh s_GridMajorInner;
        static Mesh s_GridMajorOuter;
        static Mesh s_AxisX;
        static Mesh s_AxisY;
        static Mesh s_AxisZ;
        static Mesh s_UnitCircleXY;
        static Mesh s_UnitCircleXZ;
        static Mesh s_UnitCircleYZ;
        static Mesh s_FrustumMesh;

        static readonly Color s_DefaultBackground = new Color(0.19f, 0.22f, 0.27f, 1f);
        static readonly Color s_PrefabIsolationBackground = new Color(0.135f, 0.165f, 0.220f, 1f);
        static readonly Color s_GridMinorColor = new Color(0.45f, 0.48f, 0.54f, 0.14f);
        static readonly Color s_GridMajorColor = new Color(0.58f, 0.62f, 0.68f, 0.28f);
        static readonly Color s_AxisXColor = new Color(0.90f, 0.28f, 0.28f, 0.90f);
        static readonly Color s_AxisYColor = new Color(0.28f, 0.82f, 0.36f, 0.90f);
        static readonly Color s_AxisZColor = new Color(0.28f, 0.52f, 0.96f, 0.90f);
        static readonly Color s_SelectionColor = new Color(1.0f, 0.58f, 0.12f, 0.95f);
        static readonly Color s_SelectionWireColor = new Color(1.0f, 0.60f, 0.14f, 0.19f);
        static readonly Color s_SelectionOutlinePrimaryColor = new Color(1.0f, 0.42f, 0.0f, 0.96f);
        static readonly Color s_SelectionOutlineChildColor = new Color(0.37f, 0.61f, 1.0f, 0.85f);
        static readonly Color s_ShadedWireframeColor = new Color(0.18f, 0.21f, 0.26f, 0.62f);
        static readonly Color s_ColliderGizmoColor = new Color(0.57f, 0.96f, 0.54f, 0.58f);
        static readonly Color s_CameraGizmoColor = new Color(0.85f, 0.90f, 1.0f, 0.85f);
        static readonly Color s_LightGizmoColor = new Color(1.0f, 0.92f, 0.40f, 0.90f);

        // Cached single-element list avoids per-frame allocations during Edit-mode rendering.
        static readonly List<Camera> s_CaptureCameras = new List<Camera>(8);
        static readonly Vector3[] s_FrustumCornerScratch = new Vector3[8];

        internal static GameObject CameraObject => s_CameraObject;
        internal static bool ShowGrid { get => s_ShowGrid; set => s_ShowGrid = value; }
        internal static byte GridPlane { get => s_GridPlane; set => s_GridPlane = (byte)(value <= 2 ? value : 0); }
        internal static Vector3 GridOffset
        {
            get => s_GridOffset;
            set => s_GridOffset = IsFinite(value) ? value : Vector3.zero;
        }
        internal static void PushGridToSelected()
        {
            var sel = Selection.activeGameObject;
            if (sel != null && !sel.m_Destroyed && IsObjectInActiveStage(sel))
                GridOffset = sel.transform.position;
        }
        internal static bool ConsoleErrorPause
        {
            get => s_ConsoleErrorPause;
            set
            {
                if (s_ConsoleErrorPause == value) return;
                s_ConsoleErrorPause = value;
                if (value)
                    Application.logMessageReceived += OnConsoleErrorPauseLog;
                else
                    Application.logMessageReceived -= OnConsoleErrorPauseLog;
            }
        }
        static void OnConsoleErrorPauseLog(string condition, string stackTrace, LogType type)
        {
            if (!s_ConsoleErrorPause) return;
            if (type is not (LogType.Error or LogType.Exception or LogType.Assert)) return;
            if (EditorSession.IsPlaying && !EditorApplication.isPaused)
                EditorApplication.isPaused = true;
        }
        internal static bool ShowSelectionOutline { get => s_ShowSelectionOutline; set => s_ShowSelectionOutline = value; }
        internal static bool ShowSelectionWire { get; set; }
        internal static bool ShowColliders { get; set; }
        internal static bool ShowNavMesh { get; set; }
        /// <summary>Bitflags for Scene View Physics Debugger wireframe overlay:
        /// 1=Static, 2=Dynamic, 4=Kinematic, 8=Triggers, 16=Sleeping, 32=2D.</summary>
        internal static uint PhysicsDebugFlags { get; set; }
        internal static bool ShowOcclusionVisualization { get; set; }
        internal static readonly List<Bounds> BakedOcclusionCells = new List<Bounds>();
        static Mesh s_NavMeshOverlayMesh;
        static int s_NavMeshOverlayVersion = -1;
        static bool s_NavMeshOverlayBuilt;
        internal static void InvalidateNavMeshOverlay()
        {
            s_NavMeshOverlayVersion = -1;
            s_NavMeshOverlayBuilt = false;
            if (s_NavMeshOverlayMesh != null)
            {
                Object.DestroyImmediate(s_NavMeshOverlayMesh);
                s_NavMeshOverlayMesh = null;
            }
        }
        internal static bool ShowMarkers { get; set; }
        internal static bool ShowGizmos { get => s_ShowGizmos; set => s_ShowGizmos = value; }
        internal static bool EffectsEnabled
        {
            get => s_EffectsEnabled;
            set
            {
                s_EffectsEnabled = value;
                ApplyCameraClearFlags();
                if (s_SceneView != null && !s_SceneView.m_Destroyed)
                    s_SceneView.SetEditModeEffectsEnabled(value);
            }
        }
        internal static bool ShowSkybox
        {
            get => s_ShowSkybox;
            set
            {
                s_ShowSkybox = value;
                ApplyCameraClearFlags();
                if (s_SceneView != null && !s_SceneView.m_Destroyed)
                    s_SceneView.SetEditModeShowSkybox(value);
            }
        }
        internal static bool ShowFog
        {
            get => s_ShowFog;
            set
            {
                s_ShowFog = value;
                if (s_SceneView != null && !s_SceneView.m_Destroyed)
                    s_SceneView.SetEditModeShowFog(value);
            }
        }
        internal static bool ShowFlares
        {
            get => s_ShowFlares;
            set
            {
                s_ShowFlares = value;
                if (s_SceneView != null && !s_SceneView.m_Destroyed)
                    s_SceneView.SetEditModeShowFlares(value);
            }
        }
        internal static bool ShowParticles
        {
            get => s_ShowParticles;
            set
            {
                s_ShowParticles = value;
                if (s_SceneView != null && !s_SceneView.m_Destroyed)
                    s_SceneView.SetEditModeShowParticles(value);
            }
        }
        internal static bool ShowAnimatedMaterials
        {
            get => s_ShowAnimatedMaterials;
            set
            {
                s_ShowAnimatedMaterials = value;
                if (s_SceneView != null && !s_SceneView.m_Destroyed)
                    s_SceneView.SetEditModeAlwaysRefresh(value);
            }
        }
        internal static bool ShowPostProcessing
        {
            get => s_ShowPostProcessing;
            set
            {
                s_ShowPostProcessing = value;
                if (s_SceneView != null && !s_SceneView.m_Destroyed)
                    s_SceneView.SetEditModeShowImageEffects(value);
            }
        }
        internal static bool EffectiveShowSkybox => s_EffectsEnabled && s_ShowSkybox;
        internal static bool EffectiveShowFog => s_EffectsEnabled && s_ShowFog;
        internal static bool EffectiveShowFlares => s_EffectsEnabled && s_ShowFlares;
        internal static bool EffectiveShowParticles => s_EffectsEnabled && s_ShowParticles;
        internal static bool EffectiveShowAnimatedMaterials => s_EffectsEnabled && s_ShowAnimatedMaterials;
        internal static bool EffectiveShowPostProcessing => s_EffectsEnabled && s_ShowPostProcessing;
        internal static bool SceneLighting
        {
            get => s_SceneLighting;
            set
            {
                s_SceneLighting = value;
                if (s_SceneView != null && !s_SceneView.m_Destroyed)
                    s_SceneView.SetEditModeSceneLighting(value);
            }
        }
        static readonly List<AudioSource> s_SceneAudioPreviewSources = new List<AudioSource>(8);

        internal static bool SceneAudio
        {
            get => s_SceneAudio;
            set
            {
                bool changed = s_SceneAudio != value;
                s_SceneAudio = value;
                if (s_SceneView != null && !s_SceneView.m_Destroyed)
                    s_SceneView.SetEditModeAudioPlay(value);
                if (changed && !EditorSession.IsPlaying)
                {
                    if (value) StartSceneAudioPreview();
                    else StopSceneAudioPreview();
                }
            }
        }

        static void StartSceneAudioPreview()
        {
            StopSceneAudioPreview();
            var scenes = SceneRegistry.Loaded;
            for (int si = 0; si < scenes.Count; si++)
            {
                var sc = scenes[si];
                if (sc == null || !sc.IsLoaded || SceneRegistry.IsDontDestroyOnLoad(sc)) continue;
                var roots = sc.Roots;
                for (int ri = 0; ri < roots.Count; ri++)
                {
                    var root = roots[ri];
                    if (root != null && !root.m_Destroyed)
                        StartSceneAudioPreviewRecursive(root.m_Transform);
                }
            }
            if (s_SceneAudioPreviewSources.Count > 0)
                AudioSystem.Update();
        }

        static void StartSceneAudioPreviewRecursive(Transform t)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed || !go.m_IsActive) return;
            var comps = go.m_Components;
            for (int i = 0; i < comps.Count; i++)
            {
                if (comps[i] is AudioSource src && !src.m_Destroyed && src.enabled
                    && src.playOnAwake && src.clip != null && !src.isPlaying)
                {
                    src.Play();
                    s_SceneAudioPreviewSources.Add(src);
                }
            }
            var children = t.m_Children;
            for (int i = 0; i < children.Count; i++)
                StartSceneAudioPreviewRecursive(children[i]);
        }

        internal static void StopSceneAudioPreview()
        {
            if (s_SceneAudioPreviewSources.Count == 0) return;
            for (int i = 0; i < s_SceneAudioPreviewSources.Count; i++)
            {
                var src = s_SceneAudioPreviewSources[i];
                if (src != null && !src.m_Destroyed)
                    src.Stop();
            }
            s_SceneAudioPreviewSources.Clear();
            AudioSystem.Update();
        }
        internal static float FlySpeed
        {
            get => s_FlySpeed;
            set => s_FlySpeed = float.IsFinite(value) ? Mathf.Clamp(value, 0.25f, 100f) : 6f;
        }
        internal static bool LockToSelected
        {
            get => s_LockToSelected;
            set
            {
                if (s_LockToSelected == value) return;
                s_LockToSelected = value;
                s_HasLockTargetPos = false;
                s_LockTargetId = 0;
                if (value)
                {
                    var sel = Selection.activeGameObject;
                    if (sel != null && !sel.m_Destroyed && IsObjectInActiveStage(sel))
                    {
                        Focus(sel, null, null, null);
                        s_LockTargetId = sel.GetInstanceID();
                        s_LastLockTargetPos = TryComputeBounds(sel, out var b) ? b.center : sel.transform.position;
                        s_HasLockTargetPos = true;
                    }
                }
            }
        }
        internal static void UpdateLockToSelected()
        {
            if (!s_LockToSelected) return;
            var sel = Selection.activeGameObject;
            if (sel == null || sel.m_Destroyed || !IsObjectInActiveStage(sel))
            {
                s_HasLockTargetPos = false;
                s_LockTargetId = 0;
                return;
            }
            Vector3 curPos = TryComputeBounds(sel, out var b) ? b.center : sel.transform.position;
            int id = sel.GetInstanceID();
            if (s_HasLockTargetPos && id == s_LockTargetId)
            {
                Vector3 delta = curPos - s_LastLockTargetPos;
                if (delta.sqrMagnitude > 1e-10f && IsFinite(delta))
                {
                    var cam = EnsureCamera();
                    cam.transform.position += delta;
                    s_Pivot += delta;
                }
            }
            s_LockTargetId = id;
            s_LastLockTargetPos = curPos;
            s_HasLockTargetPos = true;
        }
        internal static bool Is2DMode { get => s_Is2DMode; set => Set2DMode(value); }
        internal static bool SnapEnabled { get => s_SnapEnabled; set => s_SnapEnabled = value; }
        internal static float MoveSnapStep { get => s_MoveSnapStep; set => s_MoveSnapStep = Mathf.Clamp(value, 0.001f, 1000f); }
        internal static float RotateSnapStep { get => s_RotateSnapStep; set => s_RotateSnapStep = Mathf.Clamp(value, 0.1f, 180f); }
        internal static float ScaleSnapStep { get => s_ScaleSnapStep; set => s_ScaleSnapStep = Mathf.Clamp(value, 0.01f, 100f); }
        internal static int ShadingMode
        {
            get => s_ShadingMode;
            set
            {
                s_ShadingMode = Mathf.Clamp(value, 0, 2);
                if (s_SceneView != null && !s_SceneView.m_Destroyed)
                    s_SceneView.SetEditModeDrawMode(CurrentDrawCameraMode());
            }
        }
        internal static SceneView BackingSceneView => s_SceneView;
        internal static int GameViewDisplay { get => s_GameViewDisplay; set => s_GameViewDisplay = Mathf.Clamp(value, 0, 7); }
        internal static bool MuteAudio
        {
            get => s_MuteAudio;
            set
            {
                if (s_MuteAudio == value) return;
                s_MuteAudio = value;
                if (value)
                {
                    s_SavedAudioVolume = AudioListener.volume > 0f ? AudioListener.volume : 1f;
                    AudioListener.volume = 0f;
                }
                else
                {
                    AudioListener.volume = s_SavedAudioVolume;
                }
            }
        }
        internal static bool RenderGameViewInEditMode { get; set; }
        internal static bool RenderBothViewports { get; set; }
        internal static bool RenderSceneInPlayMode { get; set; }
        internal static bool NativeOverlayOwnsShortcuts { get; set; }
        /// <summary>Target pixel size of the Editor Game View panel (0 = inherit Screen.width/height).</summary>
        internal static int GameViewportWidth { get; set; }
        internal static int GameViewportHeight { get; set; }
        /// <summary>Target pixel size of the Editor Scene View panel (0 = inherit Screen.width/height).</summary>
        internal static int SceneViewportWidth { get; set; }
        internal static int SceneViewportHeight { get; set; }
        internal static Vector3 Pivot { get => s_Pivot; set => s_Pivot = value; }
        internal static float PivotDistance { get => s_PivotDistance; set => s_PivotDistance = Mathf.Clamp(value, 0.25f, 50000f); }

        static void UpdateDynamicClipPlanes(Camera cam)
        {
            if (cam == null || cam.m_Destroyed) return;
            float dist = Mathf.Clamp(s_PivotDistance, 0.25f, 50000f);
            if (cam.orthographic)
            {
                cam.nearClipPlane = 0.01f;
                cam.farClipPlane = Mathf.Clamp(Mathf.Max(2000f, dist * 4f), 2000f, 100000f);
            }
            else
            {
                float far = Mathf.Clamp(Mathf.Max(1000f, dist * 10f), 1000f, 100000f);
                cam.farClipPlane = far;
                cam.nearClipPlane = Mathf.Clamp(far * 1e-4f, 0.03f, 2f);
            }
        }

        static void ApplyCameraClearFlags()
        {
            if (s_Camera == null || s_Camera.m_Destroyed) return;
            s_Camera.clearFlags = (s_Is2DMode || !EffectiveShowSkybox)
                ? CameraClearFlags.SolidColor
                : CameraClearFlags.Skybox;
        }

        internal static void Set2DMode(bool enable)
        {
            if (s_Is2DMode == enable) return;
            var cam = EnsureCamera();
            var t = cam.transform;
            if (enable)
            {
                s_Saved3DPos = t.position;
                s_Saved3DRot = t.rotation;
                s_Saved3DPivot = s_Pivot;
                s_Saved3DDist = s_PivotDistance;
                s_Saved3DOrtho = cam.orthographic;
                s_Saved3DOrthoSize = cam.orthographicSize;
                s_HasSaved3DCam = true;

                float halfFovRad = Mathf.Deg2Rad * Mathf.Clamp(cam.fieldOfView, 5f, 170f) * 0.5f;
                float orthoSize = cam.orthographic
                    ? cam.orthographicSize
                    : Mathf.Clamp(s_PivotDistance * Mathf.Tan(halfFovRad), 0.5f, 500f);

                s_Is2DMode = true;
                cam.orthographic = true;
                cam.orthographicSize = orthoSize;
                t.rotation = Quaternion.identity;
                t.position = new Vector3(s_Pivot.x, s_Pivot.y, s_Pivot.z - 100f);
                s_Yaw = 0f;
                s_Pitch = 0f;
                UpdateDynamicClipPlanes(cam);
            }
            else
            {
                s_Is2DMode = false;
                if (s_HasSaved3DCam)
                {
                    cam.orthographic = s_Saved3DOrtho;
                    cam.orthographicSize = s_Saved3DOrthoSize;
                    t.position = s_Saved3DPos;
                    t.rotation = s_Saved3DRot;
                    s_Pivot = s_Saved3DPivot;
                    s_PivotDistance = Mathf.Clamp(s_Saved3DDist, 0.25f, 50000f);
                    ExtractYawPitch(s_Saved3DRot, out s_Yaw, out s_Pitch);
                }
                else
                {
                    cam.orthographic = false;
                    t.rotation = Quaternion.Euler(20f, 0f, 0f);
                    t.position = s_Pivot - (t.rotation * Vector3.forward) * s_PivotDistance;
                    ExtractYawPitch(t.rotation, out s_Yaw, out s_Pitch);
                }
                UpdateDynamicClipPlanes(cam);
            }
            ApplyCameraClearFlags();
            if (s_SceneView != null && !s_SceneView.m_Destroyed)
                s_SceneView.SetEditModeIs2D(s_Is2DMode);
        }

        static DrawCameraMode CurrentDrawCameraMode() => s_ShadingMode switch
        {
            1 => DrawCameraMode.Wireframe,
            2 => DrawCameraMode.TexturedWire,
            _ => DrawCameraMode.Textured,
        };

        /// <summary>Ensures a backing <see cref="SceneView"/> registered in
        /// <see cref="SceneView.sceneViews"/> owns <paramref name="cam"/> so SRP/URP
        /// SceneView queries (such as <c>CoreUtils.ArePostProcessesEnabled</c>,
        /// <c>CoreUtils.IsSceneViewFogEnabled</c>, depth-priming wireframe checks, and
        /// <see cref="SceneView.currentDrawingSceneView"/>) match the Unity 6000.0.71f1 Editor.</summary>
        internal static SceneView SyncBackingSceneView(Camera cam)
        {
            if (cam == null || cam.m_Destroyed) return null;
            if (s_SceneView == null || s_SceneView.m_Destroyed)
            {
                s_SceneView = SceneView.CreateBackingForCamera(cam);
                if (s_SceneView == null) return null;
                s_SceneView.ApplyEditModeSettings(
                    s_ShowSkybox,
                    s_ShowPostProcessing,
                    s_SceneLighting,
                    s_Is2DMode,
                    CurrentDrawCameraMode(),
                    s_SceneAudio);
            }
            float halfFovRad = Mathf.Clamp(cam.fieldOfView, 5f, 170f) * 0.5f * Mathf.Deg2Rad;
            float viewSize = cam.orthographic ? cam.orthographicSize : Mathf.Max(0.25f, s_PivotDistance * Mathf.Sin(halfFovRad));
            s_SceneView.SyncBackingCameraAndTransform(cam, s_Pivot, cam.transform.rotation, viewSize, cam.orthographic);
            return s_SceneView;
        }

        internal static void DisposeBackingSceneView()
        {
            StopSceneAudioPreview();
            if (s_SceneView != null && !s_SceneView.m_Destroyed)
                Object.DestroyImmediate(s_SceneView, true);
            s_SceneView = null;
            if (s_OutlineMaskRt != null)
            {
                s_OutlineMaskRt.Release();
                Object.DestroyImmediate(s_OutlineMaskRt);
                s_OutlineMaskRt = null;
            }
        }

        internal static string CurrentPivotModeName() =>
            Tools.pivotMode == PivotMode.Center ? "center" : "pivot";

        internal static bool SetPivotModeByName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            switch (name.Trim().ToLowerInvariant())
            {
                case "center":
                    Tools.pivotMode = PivotMode.Center;
                    return true;
                case "pivot":
                    Tools.pivotMode = PivotMode.Pivot;
                    return true;
                default:
                    return false;
            }
        }

        internal static bool IsEditorCamera(Camera camera) =>
            camera != null && ReferenceEquals(camera, s_Camera);

        internal static bool IsRenderingEditorCamera(Camera camera) =>
            s_RenderingEditCamera && ReferenceEquals(camera, s_Camera);

        internal static string CurrentToolName() => Tools.current switch
        {
            Tool.View => "view",
            Tool.Move => "move",
            Tool.Rotate => "rotate",
            Tool.Scale => "scale",
            Tool.Rect => "rect",
            Tool.Transform => "transform",
            _ => "move",
        };

        internal static bool SetToolByName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            switch (name.Trim().ToLowerInvariant())
            {
                case "view":
                case "hand":
                    Tools.current = Tool.View;
                    return true;
                case "move":
                case "translate":
                    Tools.current = Tool.Move;
                    return true;
                case "rotate":
                    Tools.current = Tool.Rotate;
                    return true;
                case "scale":
                    Tools.current = Tool.Scale;
                    return true;
                case "rect":
                    Tools.current = Tool.Rect;
                    return true;
                case "transform":
                    Tools.current = Tool.Transform;
                    return true;
                default:
                    return false;
            }
        }

        internal static string CurrentPivotSpaceName() =>
            Tools.pivotRotation == PivotRotation.Global ? "global" : "local";

        internal static bool SetPivotSpaceByName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            switch (name.Trim().ToLowerInvariant())
            {
                case "local":
                    Tools.pivotRotation = PivotRotation.Local;
                    return true;
                case "global":
                case "world":
                    Tools.pivotRotation = PivotRotation.Global;
                    return true;
                default:
                    return false;
            }
        }

        internal static void SyncFromCameraTransform()
        {
            if (s_Camera == null || s_Camera.m_Destroyed) return;
            var t = s_Camera.transform;
            ExtractYawPitch(t.rotation, out s_Yaw, out s_Pitch);
            s_PivotDistance = Mathf.Clamp(s_PivotDistance, 0.25f, 50000f);
            s_Pivot = t.position + t.forward * s_PivotDistance;
        }

        internal static void ExtractYawPitch(Quaternion rot, out float yaw, out float pitch)
        {
            Vector3 fwd = rot * Vector3.forward;
            float horiz = Mathf.Sqrt(fwd.x * fwd.x + fwd.z * fwd.z);
            pitch = Mathf.Clamp(-Mathf.Atan2(fwd.y, Mathf.Max(1e-5f, horiz)) * Mathf.Rad2Deg, -89f, 89f);
            yaw = Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg;
        }

        internal static void UpdatePivotFromSelection()
        {
            var selected = Selection.activeGameObject;
            if (selected == null || selected.m_Destroyed) return;
            Vector3 center = TryComputeBounds(selected, out var b) ? b.center : selected.transform.position;
            s_Pivot = center;
            if (s_Camera != null && !s_Camera.m_Destroyed)
                s_PivotDistance = Mathf.Clamp(Vector3.Distance(s_Camera.transform.position, s_Pivot), 0.25f, 50000f);
        }

        internal static Camera EnsureCamera()
        {
            if (s_Camera != null && !s_Camera.m_Destroyed && s_CameraObject != null && !s_CameraObject.m_Destroyed)
                return s_Camera;

            s_CameraObject = new GameObject("__UnboundEditCamera");
            s_CameraObject.hideFlags = HideFlags.HideAndDontSave;
            SceneRegistry.MoveToScene(s_CameraObject, SceneRegistry.Detached);
            s_Camera = s_CameraObject.AddComponent<Camera>();
            s_Camera.hideFlags = HideFlags.HideAndDontSave;
            // Disabled so Camera.allCameras / Camera.main / Play-mode rendering never pick it up.
            s_Camera.enabled = false;
            s_Camera.cameraType = CameraType.SceneView;
            ApplyCameraClearFlags();
            s_Camera.backgroundColor = s_DefaultBackground;
            s_Camera.fieldOfView = 60f;
            s_Camera.orthographic = false;
            s_Camera.orthographicSize = 5f;
            s_Camera.nearClipPlane = 0.1f;
            s_Camera.farClipPlane = 1000f;
            s_CameraObject.transform.position = new Vector3(0f, 5f, -10f);
            s_CameraObject.transform.rotation = Quaternion.Euler(20f, 0f, 0f);
            s_Pivot = Vector3.zero;
            s_PivotDistance = Vector3.Distance(s_CameraObject.transform.position, s_Pivot);
            ExtractYawPitch(s_CameraObject.transform.rotation, out s_Yaw, out s_Pitch);
            return s_Camera;
        }

        internal static void RenderFrame()
        {
            if (s_SceneAudio && !EditorSession.IsPlaying && s_SceneAudioPreviewSources.Count > 0)
                AudioSystem.Update();
            if (!Native.IsReady) return;
            if (RenderBothViewports)
            {
                RenderSceneViewOnly();
                RenderGameViewOnly();
                return;
            }
            if (RenderGameViewInEditMode)
            {
                RenderGameViewOnly();
                return;
            }
            RenderSceneViewOnly();
        }

        internal static void RenderGameViewOnly()
        {
            if (!Native.IsReady) return;
            bool overrideSize = GameViewportWidth >= 64 && GameViewportHeight >= 64
                && (GameViewportWidth != Screen.width || GameViewportHeight != Screen.height);
            var prevSize = overrideSize ? Screen.PushTemporarySize(GameViewportWidth, GameViewportHeight) : default;
            try { FrameBuilder.RenderEditGameView(); }
            catch (Exception e) { Debug.LogException(e); }
            finally
            {
                if (overrideSize) Screen.PopTemporarySize(prevSize);
            }
        }

        internal static bool IsPrefabStageInContextGreyedOut(out ulong contextMask, out ulong stageMask)
        {
            contextMask = 0UL;
            stageMask = 0UL;
            var snm = UnityEditor.SceneManagement.StageNavigationManager.instance;
            if (snm.currentStage is UnityEditor.SceneManagement.PrefabStage ps
                && ps.isValid
                && ps.mode == UnityEditor.SceneManagement.PrefabStage.Mode.InContext
                && snm.contextRenderMode == UnityEditor.SceneManagement.StageUtility.ContextRenderMode.GreyedOut)
            {
                stageMask = ps.GetSceneCullingMask();
                ulong combined = ps.GetCombinedSceneCullingMaskForCamera();
                contextMask = combined & ~stageMask;
                return contextMask != 0UL && stageMask != 0UL;
            }
            return false;
        }

        internal static bool UsePrefabStageIsolationLighting
        {
            get
            {
                var snm = UnityEditor.SceneManagement.StageNavigationManager.instance;
                var stage = snm.currentStage;
                if (stage is UnityEditor.SceneManagement.PrefabStage ps && ps.isValid)
                {
                    return ps.mode == UnityEditor.SceneManagement.PrefabStage.Mode.InIsolation
                        || snm.contextRenderMode == UnityEditor.SceneManagement.StageUtility.ContextRenderMode.Hidden;
                }
                return stage is UnityEditor.SceneManagement.PreviewSceneStage;
            }
        }

        static void ConfigureCameraForCurrentStage(Camera cam)
        {
            var snm = UnityEditor.SceneManagement.StageNavigationManager.instance;
            var stage = snm.currentStage;
            if (stage is UnityEditor.SceneManagement.PrefabStage ps && ps.isValid)
            {
                bool isolated = ps.mode == UnityEditor.SceneManagement.PrefabStage.Mode.InIsolation
                    || snm.contextRenderMode == UnityEditor.SceneManagement.StageUtility.ContextRenderMode.Hidden;
                if (isolated)
                {
                    cam.overrideSceneCullingMask = ps.GetSceneCullingMask();
                    cam.clearFlags = CameraClearFlags.SolidColor;
                    cam.backgroundColor = s_PrefabIsolationBackground;
                }
                else
                {
                    cam.overrideSceneCullingMask = ps.GetCombinedSceneCullingMaskForCamera();
                    ApplyCameraClearFlags();
                    cam.backgroundColor = s_DefaultBackground;
                }
            }
            else if (stage is UnityEditor.SceneManagement.PreviewSceneStage pss && pss.isValid)
            {
                cam.overrideSceneCullingMask = pss.GetSceneCullingMask();
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = s_PrefabIsolationBackground;
            }
            else
            {
                cam.overrideSceneCullingMask = UnityEditor.SceneManagement.SceneCullingMasks.MainStageSceneViewObjects;
                ApplyCameraClearFlags();
                cam.backgroundColor = s_DefaultBackground;
            }
        }

        internal static void RenderSceneViewOnly()
        {
            if (!Native.IsReady) return;
            var cam = EnsureCamera();
            UpdateLockToSelected();
            ConfigureCameraForCurrentStage(cam);
            UpdateDynamicClipPlanes(cam);
            var backingSv = SyncBackingSceneView(cam);
            bool overrideSize = SceneViewportWidth >= 64 && SceneViewportHeight >= 64
                && (SceneViewportWidth != Screen.width || SceneViewportHeight != Screen.height);
            var prevSize = overrideSize ? Screen.PushTemporarySize(SceneViewportWidth, SceneViewportHeight) : default;
            bool prev = s_RenderingEditCamera;
            var prevDrawingSv = SceneView.SetCurrentDrawingSceneView(backingSv);
            s_RenderingEditCamera = true;
            try { FrameBuilder.RenderEditView(cam); }
            catch (Exception e) { Debug.LogException(e); }
            finally
            {
                SceneView.SetCurrentDrawingSceneView(prevDrawingSv);
                s_RenderingEditCamera = prev;
                if (overrideSize) Screen.PopTemporarySize(prevSize);
            }
        }

        internal static void DrawOverlay(Camera camera)
        {
            if (s_ShadingMode == 2)
                DrawShadedWireframeOverlay(camera);
            if (s_ShowGrid) DrawGrid(camera);
            if (ShowNavMesh) DrawNavMeshOverlay();
            if (PhysicsDebugFlags != 0u) DrawPhysicsDebugOverlay();
            if (ShowOcclusionVisualization) DrawOcclusionDebugOverlay();
            if (s_ShowGizmos)
            {
                if (s_ShowSelectionOutline)
                    DrawSelectionOutlineOverlay(camera);
                DrawGizmos(camera);
                DrawTransformGizmoOverlay(camera);
            }
        }

        static readonly UnityEngine.Rendering.RenderStateBlock s_ShadedWireframeState =
            new UnityEngine.Rendering.RenderStateBlock(
                UnityEngine.Rendering.RenderStateMask.Depth | UnityEngine.Rendering.RenderStateMask.Raster)
            {
                depthState = new UnityEngine.Rendering.DepthState(writeEnabled: false, compareFunction: UnityEngine.Rendering.CompareFunction.LessEqual),
                rasterState = new UnityEngine.Rendering.RasterState(cullingMode: UnityEngine.Rendering.CullMode.Back, offsetUnits: -2, offsetFactor: -2f),
            };

        static readonly UnityEngine.Rendering.RenderStateBlock s_OutlineMaskState =
            new UnityEngine.Rendering.RenderStateBlock(
                UnityEngine.Rendering.RenderStateMask.Blend | UnityEngine.Rendering.RenderStateMask.Depth | UnityEngine.Rendering.RenderStateMask.Raster)
            {
                blendState = UnityEngine.Rendering.BlendState.defaultValue,
                depthState = new UnityEngine.Rendering.DepthState(writeEnabled: false, compareFunction: UnityEngine.Rendering.CompareFunction.Always),
                rasterState = new UnityEngine.Rendering.RasterState(cullingMode: UnityEngine.Rendering.CullMode.Off),
            };

        static void DrawShadedWireframeOverlay(Camera camera)
        {
            if (camera == null || camera.m_Destroyed) return;
            ulong camSceneMask = camera.EffectiveSceneCullingMask;
            int layerMask = camera.cullingMask;
            bool prevWire = GL.wireframe;
            var prevOverride = GfxStream.CurrentOverride;
            GL.wireframe = true;
            GfxStream.DepthBias(-2.0f, -2.0f);
            GfxStream.StateOverride(s_ShadedWireframeState);
            try
            {
                foreach (var renderer in RenderRegistry.Renderers)
                {
                    if (renderer == null || renderer.m_Destroyed || !renderer.enabled || renderer.forceRenderingOff)
                        continue;
                    var go = renderer.m_GameObject;
                    if (go == null || go.m_Destroyed || !go.ActiveInHierarchyNoThrow)
                        continue;
                    if ((go.EffectiveSceneCullingMask & camSceneMask) == 0UL)
                        continue;
                    if ((layerMask & (1 << go.m_Layer)) == 0)
                        continue;

                    Mesh mesh = null;
                    if (renderer is MeshRenderer)
                    {
                        var mf = go.GetComponent<MeshFilter>();
                        if (mf != null && !mf.m_Destroyed) mesh = mf.sharedMesh;
                    }
                    else if (renderer is SkinnedMeshRenderer smr)
                    {
                        mesh = smr.sharedMesh;
                    }
                    if (mesh == null || mesh.m_Destroyed || mesh.vertexCount <= 0)
                        continue;

                    Gizmos.DrawEditorWireMesh(mesh, go.transform.localToWorldMatrix, s_ShadedWireframeColor, pass: 0);
                }
            }
            finally
            {
                GfxStream.StateOverride(prevOverride);
                GfxStream.DepthBias(0f, 0f);
                GL.wireframe = prevWire;
            }
        }

        static void DrawSelectionOutlineOverlay(Camera camera)
        {
            if (camera == null || camera.m_Destroyed) return;
            s_OutlinePrimaryIds.Clear();
            s_OutlineRootsScratch.Clear();

            var ids = Selection.CurrentIdsSpan;
            for (int i = 0; i < ids.Length; i++)
            {
                if (ObjectRegistry.FindById(ids[i]) is GameObject sel && !sel.m_Destroyed && IsObjectInActiveStage(sel))
                {
                    if (s_OutlinePrimaryIds.Add(sel.GetInstanceID()))
                        s_OutlineRootsScratch.Add(sel);
                }
            }
            if (s_OutlineRootsScratch.Count == 0)
            {
                var active = Selection.activeGameObject;
                if (active != null && !active.m_Destroyed && IsObjectInActiveStage(active))
                {
                    if (s_OutlinePrimaryIds.Add(active.GetInstanceID()))
                        s_OutlineRootsScratch.Add(active);
                }
            }
            if (s_OutlineRootsScratch.Count == 0) return;

            var saved = GfxStream.Current;
            int w = Mathf.Clamp(Mathf.RoundToInt(saved.Viewport.width > 1f ? saved.Viewport.width : Screen.width), 16, 4096);
            int h = Mathf.Clamp(Mathf.RoundToInt(saved.Viewport.height > 1f ? saved.Viewport.height : Screen.height), 16, 4096);
            if (s_OutlineMaskRt == null || s_OutlineMaskRt.m_Destroyed || s_OutlineMaskRt.width != w || s_OutlineMaskRt.height != h)
            {
                if (s_OutlineMaskRt != null && !s_OutlineMaskRt.m_Destroyed)
                {
                    s_OutlineMaskRt.Release();
                    Object.DestroyImmediate(s_OutlineMaskRt);
                }
                s_OutlineMaskRt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                {
                    name = "__UnboundSelectionOutlineMask",
                    hideFlags = HideFlags.HideAndDontSave,
                    antiAliasing = 1,
                    filterMode = FilterMode.Point,
                };
                s_OutlineMaskRt.Create();
            }

            ulong maskHandle = TextureHandles.Of(s_OutlineMaskRt);
            if (maskHandle == 0) return;

            bool drewAnyMesh = false;
            bool prevWire = GL.wireframe;
            var prevOverride = GfxStream.CurrentOverride;
            GL.wireframe = false;
            try
            {
                GfxStream.SetTarget(maskHandle);
                GfxStream.Viewport(new Rect(0f, 0f, w, h));
                GfxStream.Scissor(null);
                GfxStream.Clear(GfxStream.ClearColor, Color.clear);
                GfxStream.Camera(saved.View, saved.Projection, Camera.CubeFaceInvertFlag(camera, saved.View));
                GfxStream.StateOverride(s_OutlineMaskState);

                // Pass 1: Child descendants of selected roots in green channel.
                for (int i = 0; i < s_OutlineRootsScratch.Count; i++)
                {
                    var t = s_OutlineRootsScratch[i].m_Transform;
                    for (int c = 0; c < t.m_Children.Count; c++)
                        DrawOutlineMaskSubtree(t.m_Children[c], drawPrimary: false, ref drewAnyMesh);
                }
                // Pass 2: Primary selected GameObjects themselves in red channel (wins over child green).
                for (int i = 0; i < s_OutlineRootsScratch.Count; i++)
                    DrawOutlineMaskSingle(s_OutlineRootsScratch[i], new Color(1f, 0f, 0f, 1f), ref drewAnyMesh);
            }
            finally
            {
                GfxStream.StateOverride(prevOverride);
                GL.wireframe = prevWire;
                GfxStream.Restore(saved);
            }

            if (drewAnyMesh)
            {
                GfxStream.SelectionOutline(
                    saved.Color,
                    maskHandle,
                    s_SelectionOutlinePrimaryColor,
                    s_SelectionOutlineChildColor,
                    2.0f);
                GfxStream.Restore(saved);
            }
        }

        static void DrawOutlineMaskSubtree(Transform t, bool drawPrimary, ref bool drewAnyMesh)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed || !go.m_IsActive) return;
            bool isPrimary = s_OutlinePrimaryIds.Contains(go.GetInstanceID());
            if (isPrimary == drawPrimary)
                DrawOutlineMaskSingle(go, isPrimary ? new Color(1f, 0f, 0f, 1f) : new Color(0f, 1f, 0f, 1f), ref drewAnyMesh);
            var children = t.m_Children;
            for (int i = 0; i < children.Count; i++)
                DrawOutlineMaskSubtree(children[i], drawPrimary, ref drewAnyMesh);
        }

        static void DrawOutlineMaskSingle(GameObject go, Color maskColor, ref bool drewAnyMesh)
        {
            if (go == null || go.m_Destroyed || !go.ActiveInHierarchyNoThrow) return;
            var comps = go.m_Components;
            for (int i = 0; i < comps.Count; i++)
            {
                var c = comps[i];
                if (c == null || c.m_Destroyed) continue;
                Mesh mesh = null;
                if (c is MeshRenderer mr && mr.enabled && !mr.forceRenderingOff)
                {
                    var mf = go.GetComponent<MeshFilter>();
                    if (mf != null && !mf.m_Destroyed) mesh = mf.sharedMesh;
                }
                else if (c is SkinnedMeshRenderer smr && smr.enabled && !smr.forceRenderingOff)
                {
                    mesh = smr.sharedMesh;
                }
                if (mesh == null || mesh.m_Destroyed || mesh.vertexCount <= 0) continue;
                Gizmos.DrawEditorSolidMesh(mesh, go.transform.localToWorldMatrix, maskColor, lit: false, pass: 0);
                drewAnyMesh = true;
            }
        }

        static void DrawGrid(Camera camera)
        {
            EnsureGridMeshes();
            Vector3 camPos = camera != null && !camera.m_Destroyed ? camera.transform.position : Vector3.zero;
            float viewHeight;
            if (s_Is2DMode || (camera != null && camera.orthographic))
                viewHeight = Mathf.Max(0.5f, (camera != null ? camera.orthographicSize : 5f) * 2f);
            else
                viewHeight = Mathf.Max(0.5f, Mathf.Abs(camPos.y) + s_PivotDistance * 0.35f);

            // Smooth power-of-10 LOD grid scaling so minor subdivisions fade cleanly into major lines.
            float logScale = Mathf.Log10(Mathf.Max(0.25f, viewHeight * 0.16f));
            float floorLog = Mathf.Floor(logScale);
            float frac = Mathf.Clamp01(logScale - floorLog);
            float baseStep = Mathf.Clamp(Mathf.Pow(10f, floorLog), 0.1f, 1000f);
            float majorStep = baseStep * 10f;

            float minorAlpha = s_GridMinorColor.a * (1f - frac * 0.85f);
            Color minorInnerCol = new Color(s_GridMinorColor.r, s_GridMinorColor.g, s_GridMinorColor.b, minorAlpha);
            Color minorOuterCol = new Color(s_GridMinorColor.r, s_GridMinorColor.g, s_GridMinorColor.b, minorAlpha * 0.09f);
            Color majorInnerCol = s_GridMajorColor;
            Color majorOuterCol = new Color(s_GridMajorColor.r, s_GridMajorColor.g, s_GridMajorColor.b, s_GridMajorColor.a * 0.15f);

            if (s_Is2DMode || s_GridPlane == 2)
            {
                // XY grid plane at z = s_GridOffset.z, centered on camera XY snapped to majorStep.
                float snapX = Mathf.Floor((camPos.x - s_GridOffset.x) / majorStep) * majorStep + s_GridOffset.x;
                float snapY = Mathf.Floor((camPos.y - s_GridOffset.y) / majorStep) * majorStep + s_GridOffset.y;
                float gridZ = s_GridOffset.z;
                var gridRot = Quaternion.Euler(90f, 0f, 0f);
                var model = Matrix4x4.TRS(new Vector3(snapX, snapY, gridZ), gridRot, Vector3.one * baseStep);
                if (minorAlpha > 0.02f)
                {
                    Gizmos.DrawEditorWireMesh(s_GridMinorInner, model, minorInnerCol);
                    Gizmos.DrawEditorWireMesh(s_GridMinorOuter, model, minorOuterCol);
                }
                Gizmos.DrawEditorWireMesh(s_GridMajorInner, model, majorInnerCol);
                Gizmos.DrawEditorWireMesh(s_GridMajorOuter, model, majorOuterCol);

                float axisScale = majorStep * 40f;
                Gizmos.DrawEditorWireMesh(s_AxisX, Matrix4x4.TRS(new Vector3(snapX, s_GridOffset.y, gridZ), Quaternion.identity, new Vector3(axisScale, 1f, 1f)), s_AxisXColor);
                Gizmos.DrawEditorWireMesh(s_AxisY, Matrix4x4.TRS(new Vector3(s_GridOffset.x, snapY, gridZ), Quaternion.identity, new Vector3(1f, axisScale, 1f)), s_AxisYColor);
            }
            else if (s_GridPlane == 1)
            {
                // YZ grid plane at x = s_GridOffset.x, centered on camera YZ snapped to majorStep.
                float snapY = Mathf.Floor((camPos.y - s_GridOffset.y) / majorStep) * majorStep + s_GridOffset.y;
                float snapZ = Mathf.Floor((camPos.z - s_GridOffset.z) / majorStep) * majorStep + s_GridOffset.z;
                float gridX = s_GridOffset.x;
                var gridRot = Quaternion.Euler(0f, 0f, 90f);
                var model = Matrix4x4.TRS(new Vector3(gridX, snapY, snapZ), gridRot, Vector3.one * baseStep);
                if (minorAlpha > 0.02f)
                {
                    Gizmos.DrawEditorWireMesh(s_GridMinorInner, model, minorInnerCol);
                    Gizmos.DrawEditorWireMesh(s_GridMinorOuter, model, minorOuterCol);
                }
                Gizmos.DrawEditorWireMesh(s_GridMajorInner, model, majorInnerCol);
                Gizmos.DrawEditorWireMesh(s_GridMajorOuter, model, majorOuterCol);

                float axisScale = majorStep * 40f;
                Gizmos.DrawEditorWireMesh(s_AxisY, Matrix4x4.TRS(new Vector3(gridX, snapY, s_GridOffset.z), Quaternion.identity, new Vector3(1f, axisScale, 1f)), s_AxisYColor);
                Gizmos.DrawEditorWireMesh(s_AxisZ, Matrix4x4.TRS(new Vector3(gridX, s_GridOffset.y, snapZ), Quaternion.identity, new Vector3(1f, 1f, axisScale)), s_AxisZColor);
            }
            else
            {
                // 3D XZ ground grid at y = s_GridOffset.y, centered on camera XZ snapped to majorStep.
                float snapX = Mathf.Floor((camPos.x - s_GridOffset.x) / majorStep) * majorStep + s_GridOffset.x;
                float snapZ = Mathf.Floor((camPos.z - s_GridOffset.z) / majorStep) * majorStep + s_GridOffset.z;
                float gridY = s_GridOffset.y;
                var model = Matrix4x4.TRS(new Vector3(snapX, gridY, snapZ), Quaternion.identity, Vector3.one * baseStep);
                if (minorAlpha > 0.02f)
                {
                    Gizmos.DrawEditorWireMesh(s_GridMinorInner, model, minorInnerCol);
                    Gizmos.DrawEditorWireMesh(s_GridMinorOuter, model, minorOuterCol);
                }
                Gizmos.DrawEditorWireMesh(s_GridMajorInner, model, majorInnerCol);
                Gizmos.DrawEditorWireMesh(s_GridMajorOuter, model, majorOuterCol);

                float axisScale = majorStep * 40f;
                Gizmos.DrawEditorWireMesh(s_AxisX, Matrix4x4.TRS(new Vector3(snapX, gridY, s_GridOffset.z), Quaternion.identity, new Vector3(axisScale, 1f, 1f)), s_AxisXColor);
                Gizmos.DrawEditorWireMesh(s_AxisZ, Matrix4x4.TRS(new Vector3(s_GridOffset.x, gridY, snapZ), Quaternion.identity, new Vector3(1f, 1f, axisScale)), s_AxisZColor);
            }
        }

        static bool IsObjectInActiveStage(GameObject go)
        {
            if (go == null || go.m_Destroyed) return false;
            var stage = UnityEditor.SceneManagement.StageNavigationManager.instance.currentStage;
            if (stage is UnityEditor.SceneManagement.PreviewSceneStage pss)
                return pss.isValid && go.m_Scene.Value == pss.scene.m_Handle;
            var sd = SceneRegistry.Get(go.m_Scene);
            return sd != null && !sd.IsPreview;
        }

        static void DrawGizmos(Camera camera)
        {
            EnsureGizmoUnitMeshes();

            // Selection wireframe highlight + collider/light/camera gizmos for all selected GameObjects
            // belonging to the active stage.
            var ids = Selection.CurrentIdsSpan;
            bool drewAnySelected = false;
            for (int i = 0; i < ids.Length; i++)
            {
                if (ObjectRegistry.FindById(ids[i]) is GameObject sel && !sel.m_Destroyed && IsObjectInActiveStage(sel))
                {
                    DrawSelectionHighlight(sel);
                    drewAnySelected = true;
                }
            }
            if (!drewAnySelected)
            {
                var active = Selection.activeGameObject;
                if (active != null && !active.m_Destroyed && IsObjectInActiveStage(active))
                    DrawSelectionHighlight(active);
            }

            if (!ShowMarkers) return;
            // Stage-scoped camera frustum and light markers (isolated to active Prefab Stage when open).
            var facing = camera.transform.rotation;
            var stage = UnityEditor.SceneManagement.StageNavigationManager.instance.currentStage;
            if (stage is UnityEditor.SceneManagement.PreviewSceneStage pss)
            {
                if (!pss.isValid) return;
                var previewScene = pss.scene.Data;
                if (previewScene == null || !previewScene.IsLoaded) return;
                var pRoots = previewScene.Roots;
                for (int ri = 0; ri < pRoots.Count; ri++)
                {
                    var root = pRoots[ri];
                    if (root == null || root.m_Destroyed) continue;
                    DrawHierarchyGizmos(root.m_Transform, facing);
                }
                return;
            }
            var scenes = SceneRegistry.Loaded;
            for (int si = 0; si < scenes.Count; si++)
            {
                var scene = scenes[si];
                if (scene == null || !scene.IsLoaded || SceneRegistry.IsDontDestroyOnLoad(scene)) continue;
                var roots = scene.Roots;
                for (int ri = 0; ri < roots.Count; ri++)
                {
                    var root = roots[ri];
                    if (root == null || root.m_Destroyed) continue;
                    DrawHierarchyGizmos(root.m_Transform, facing);
                }
            }
        }

        static void DrawSelectionHighlight(GameObject selected)
        {
            if (ShowSelectionWire && TryComputeBounds(selected, out var bounds))
            {
                var size = bounds.size;
                if (size.sqrMagnitude < 1e-6f) size = new Vector3(0.5f, 0.5f, 0.5f);
                Gizmos.DrawEditorWireCube(bounds.center, size, s_SelectionColor);
            }
            else if (ShowSelectionWire)
            {
                Gizmos.DrawEditorWireCube(selected.transform.position, new Vector3(0.5f, 0.5f, 0.5f), s_SelectionColor);
            }

            // Selected lights and cameras retain their range guides even when other markers are hidden.
            DrawSelectedComponentGizmos(selected.m_Transform, remainingMeshBudget: 65536);
        }

        static void DrawSelectedComponentGizmos(Transform t, int remainingMeshBudget)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed || !go.m_IsActive) return;

            for (int i = 0; i < go.m_Components.Count; i++)
            {
                var c = go.m_Components[i];
                if (c == null || c.m_Destroyed) continue;

                if (ShowSelectionWire && c is MeshFilter mf && remainingMeshBudget > 0)
                {
                    var mesh = mf.sharedMesh;
                    if (mesh != null && !mesh.m_Destroyed && mesh.vertexCount > 0 && mesh.vertexCount <= remainingMeshBudget)
                    {
                        bool prevWire = GL.wireframe;
                        GL.wireframe = true;
                        try
                        {
                            Gizmos.DrawEditorWireMesh(mesh, t.localToWorldMatrix, s_SelectionWireColor);
                        }
                        finally { GL.wireframe = prevWire; }
                        remainingMeshBudget -= mesh.vertexCount;
                    }
                }
                else if (ShowColliders && c is BoxCollider box && box.enabled)
                {
                    var m = t.localToWorldMatrix * Matrix4x4.TRS(box.center, Quaternion.identity, box.size);
                    Gizmos.DrawEditorWireMesh(Gizmos.EdgeCube, m, s_ColliderGizmoColor);
                }
                else if (ShowColliders && c is SphereCollider sph && sph.enabled)
                {
                    Vector3 center = t.TransformPoint(sph.center);
                    Vector3 ls = t.lossyScale;
                    float maxS = Mathf.Max(Mathf.Abs(ls.x), Mathf.Max(Mathf.Abs(ls.y), Mathf.Abs(ls.z)));
                    float r = Mathf.Max(1e-4f, sph.radius * maxS);
                    DrawWireSphere(center, t.rotation, r, s_ColliderGizmoColor);
                }
                else if (ShowColliders && c is CapsuleCollider cap && cap.enabled)
                {
                    DrawWireCapsule(t, cap, s_ColliderGizmoColor);
                }
                else if (ShowColliders && c is BoxCollider2D box2d && box2d.enabled)
                {
                    var m = t.localToWorldMatrix * Matrix4x4.TRS(new Vector3(box2d.offset.x, box2d.offset.y, 0f), Quaternion.identity, new Vector3(box2d.size.x, box2d.size.y, 0.001f));
                    Gizmos.DrawEditorWireMesh(Gizmos.EdgeCube, m, s_ColliderGizmoColor);
                }
                else if (ShowColliders && c is CircleCollider2D circ2d && circ2d.enabled)
                {
                    Vector3 center = t.TransformPoint(new Vector3(circ2d.offset.x, circ2d.offset.y, 0f));
                    Vector3 ls = t.lossyScale;
                    float r = Mathf.Max(1e-4f, circ2d.radius * Mathf.Max(Mathf.Abs(ls.x), Mathf.Abs(ls.y)));
                    Gizmos.DrawEditorWireMesh(s_UnitCircleXY, Matrix4x4.TRS(center, t.rotation, new Vector3(r, r, r)), s_ColliderGizmoColor);
                }
                else if (c is Camera cam && !ReferenceEquals(cam, s_Camera))
                {
                    DrawCameraFrustum(cam, t, fullRange: true);
                }
                else if (c is Light light)
                {
                    DrawSelectedLightGizmo(light, t);
                }
            }

            for (int i = 0; i < t.m_Children.Count; i++)
                DrawSelectedComponentGizmos(t.m_Children[i], remainingMeshBudget);
        }

        static void DrawWireSphere(Vector3 center, Quaternion rot, float radius, Color color)
        {
            var m = Matrix4x4.TRS(center, rot, new Vector3(radius, radius, radius));
            Gizmos.DrawEditorWireMesh(s_UnitCircleXY, m, color);
            Gizmos.DrawEditorWireMesh(s_UnitCircleXZ, m, color);
            Gizmos.DrawEditorWireMesh(s_UnitCircleYZ, m, color);
        }

        static void DrawWireCapsule(Transform t, CapsuleCollider cap, Color color)
        {
            Vector3 ls = t.lossyScale;
            Quaternion axisRot = cap.direction switch
            {
                0 => Quaternion.Euler(0f, 0f, 90f),
                2 => Quaternion.Euler(90f, 0f, 0f),
                _ => Quaternion.identity,
            };
            float radiusScale = cap.direction switch
            {
                0 => Mathf.Max(Mathf.Abs(ls.y), Mathf.Abs(ls.z)),
                2 => Mathf.Max(Mathf.Abs(ls.x), Mathf.Abs(ls.y)),
                _ => Mathf.Max(Mathf.Abs(ls.x), Mathf.Abs(ls.z)),
            };
            float heightScale = cap.direction switch
            {
                0 => Mathf.Abs(ls.x),
                2 => Mathf.Abs(ls.z),
                _ => Mathf.Abs(ls.y),
            };
            float r = Mathf.Max(1e-4f, cap.radius * radiusScale);
            float h = Mathf.Max(r * 2f, cap.height * heightScale);
            float halfCyl = Mathf.Max(0f, h * 0.5f - r);

            Vector3 worldCenter = t.TransformPoint(cap.center);
            Quaternion worldRot = t.rotation * axisRot;
            Vector3 up = worldRot * Vector3.up;
            Vector3 right = worldRot * Vector3.right;
            Vector3 fwd = worldRot * Vector3.forward;
            Vector3 topC = worldCenter + up * halfCyl;
            Vector3 botC = worldCenter - up * halfCyl;

            DrawWireSphere(topC, worldRot, r, color);
            if (halfCyl > 1e-4f)
            {
                DrawWireSphere(botC, worldRot, r, color);
                Gizmos.DrawEditorLine(botC + right * r, topC + right * r, color);
                Gizmos.DrawEditorLine(botC - right * r, topC - right * r, color);
                Gizmos.DrawEditorLine(botC + fwd * r, topC + fwd * r, color);
                Gizmos.DrawEditorLine(botC - fwd * r, topC - fwd * r, color);
            }
        }

        static void DrawSelectedLightGizmo(Light light, Transform t)
        {
            Vector3 pos = t.position;
            if (light.type == LightType.Point)
            {
                float r = Mathf.Max(0.1f, light.range);
                DrawWireSphere(pos, Quaternion.identity, r, s_LightGizmoColor);
            }
            else if (light.type == LightType.Spot)
            {
                float range = Mathf.Max(0.1f, light.range);
                float halfAngleRad = Mathf.Deg2Rad * Mathf.Clamp(light.spotAngle, 1f, 179f) * 0.5f;
                float radius = range * Mathf.Tan(halfAngleRad);
                Vector3 fwd = t.forward;
                Vector3 right = t.right;
                Vector3 up = t.up;
                Vector3 farCenter = pos + fwd * range;
                Gizmos.DrawEditorWireMesh(s_UnitCircleXY, Matrix4x4.TRS(farCenter, t.rotation, new Vector3(radius, radius, 1f)), s_LightGizmoColor);
                Gizmos.DrawEditorLine(pos, farCenter + right * radius, s_LightGizmoColor);
                Gizmos.DrawEditorLine(pos, farCenter - right * radius, s_LightGizmoColor);
                Gizmos.DrawEditorLine(pos, farCenter + up * radius, s_LightGizmoColor);
                Gizmos.DrawEditorLine(pos, farCenter - up * radius, s_LightGizmoColor);
            }
            else if (light.type == LightType.Directional)
            {
                Gizmos.DrawEditorWireMesh(s_UnitCircleXY, Matrix4x4.TRS(pos, t.rotation, new Vector3(0.35f, 0.35f, 1f)), s_LightGizmoColor);
                Vector3 fwd = t.forward * 2.2f;
                Vector3 right = t.right * 0.35f;
                Vector3 up = t.up * 0.35f;
                Gizmos.DrawEditorLine(pos + right, pos + right + fwd, s_LightGizmoColor);
                Gizmos.DrawEditorLine(pos - right, pos - right + fwd, s_LightGizmoColor);
                Gizmos.DrawEditorLine(pos + up, pos + up + fwd, s_LightGizmoColor);
                Gizmos.DrawEditorLine(pos - up, pos - up + fwd, s_LightGizmoColor);
            }
        }

        static void DrawCameraFrustum(Camera cam, Transform t, bool fullRange)
        {
            float near = Mathf.Max(0.01f, cam.nearClipPlane);
            float far = fullRange ? Mathf.Clamp(cam.farClipPlane, near + 0.1f, 150f) : Mathf.Min(cam.farClipPlane, 1.5f);
            float aspect = cam.aspect > 0.01f ? cam.aspect : (16f / 9f);
            float hn, wn, hf, wf;
            if (cam.orthographic)
            {
                hn = hf = Mathf.Max(0.05f, cam.orthographicSize);
                wn = wf = hn * aspect;
            }
            else
            {
                float tanHalf = Mathf.Tan(Mathf.Deg2Rad * Mathf.Clamp(cam.fieldOfView, 1f, 179f) * 0.5f);
                hn = near * tanHalf;
                wn = hn * aspect;
                hf = far * tanHalf;
                wf = hf * aspect;
            }
            var m = Matrix4x4.TRS(t.position, t.rotation, Vector3.one);
            s_FrustumCornerScratch[0] = m.MultiplyPoint3x4(new Vector3(-wn, -hn, near));
            s_FrustumCornerScratch[1] = m.MultiplyPoint3x4(new Vector3(wn, -hn, near));
            s_FrustumCornerScratch[2] = m.MultiplyPoint3x4(new Vector3(wn, hn, near));
            s_FrustumCornerScratch[3] = m.MultiplyPoint3x4(new Vector3(-wn, hn, near));
            s_FrustumCornerScratch[4] = m.MultiplyPoint3x4(new Vector3(-wf, -hf, far));
            s_FrustumCornerScratch[5] = m.MultiplyPoint3x4(new Vector3(wf, -hf, far));
            s_FrustumCornerScratch[6] = m.MultiplyPoint3x4(new Vector3(wf, hf, far));
            s_FrustumCornerScratch[7] = m.MultiplyPoint3x4(new Vector3(-wf, hf, far));

            Color col = fullRange ? s_CameraGizmoColor : new Color(s_CameraGizmoColor.r, s_CameraGizmoColor.g, s_CameraGizmoColor.b, 0.45f);
            for (int i = 0; i < 4; i++)
            {
                int next = (i + 1) & 3;
                Gizmos.DrawEditorLine(s_FrustumCornerScratch[i], s_FrustumCornerScratch[next], col);
                Gizmos.DrawEditorLine(s_FrustumCornerScratch[i + 4], s_FrustumCornerScratch[next + 4], col);
                Gizmos.DrawEditorLine(s_FrustumCornerScratch[i], s_FrustumCornerScratch[i + 4], col);
            }
        }

        static readonly Color s_LightMarker = new Color(1f, 0.86f, 0.48f, 0.7f);

        static void DrawHierarchyGizmos(Transform t, Quaternion facing)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed || !go.m_IsActive) return;
            for (int i = 0; i < go.m_Components.Count; i++)
            {
                var c = go.m_Components[i];
                if (c == null || c.m_Destroyed) continue;
                if (c is Camera cam && !ReferenceEquals(cam, s_Camera))
                {
                    if (!Selection.Contains(go))
                        DrawCameraFrustum(cam, t, fullRange: false);
                }
                else if (c is Light && !Selection.Contains(go))
                {
                    // Keep the full range and direction guides for selected lights.
                    var marker = Matrix4x4.TRS(t.position, facing, Vector3.one * 0.09f);
                    Gizmos.DrawEditorWireMesh(s_UnitCircleXY, marker, s_LightMarker);
                }
            }
            for (int i = 0; i < t.m_Children.Count; i++)
                DrawHierarchyGizmos(t.m_Children[i], facing);
        }

        static void EnsureGridMeshes()
        {
            if (s_GridMinorInner != null && !s_GridMinorInner.m_Destroyed) return;
            const int innerHalf = 30;
            const int outerHalf = 80;
            var minorInner = new List<Vector3>(innerHalf * 16);
            var minorOuter = new List<Vector3>(outerHalf * 16);
            var majorInner = new List<Vector3>(innerHalf * 4);
            var majorOuter = new List<Vector3>(outerHalf * 4);

            for (int i = -outerHalf; i <= outerHalf; i++)
            {
                bool isMajor = (i % 10 == 0);
                if (Math.Abs(i) <= innerHalf)
                {
                    var innerList = isMajor ? majorInner : minorInner;
                    innerList.Add(new Vector3(i, 0f, -innerHalf));
                    innerList.Add(new Vector3(i, 0f, innerHalf));
                    innerList.Add(new Vector3(-innerHalf, 0f, i));
                    innerList.Add(new Vector3(innerHalf, 0f, i));

                    var outerList = isMajor ? majorOuter : minorOuter;
                    outerList.Add(new Vector3(i, 0f, -outerHalf));
                    outerList.Add(new Vector3(i, 0f, -innerHalf));
                    outerList.Add(new Vector3(i, 0f, innerHalf));
                    outerList.Add(new Vector3(i, 0f, outerHalf));

                    outerList.Add(new Vector3(-outerHalf, 0f, i));
                    outerList.Add(new Vector3(-innerHalf, 0f, i));
                    outerList.Add(new Vector3(innerHalf, 0f, i));
                    outerList.Add(new Vector3(outerHalf, 0f, i));
                }
                else
                {
                    var outerList = isMajor ? majorOuter : minorOuter;
                    outerList.Add(new Vector3(i, 0f, -outerHalf));
                    outerList.Add(new Vector3(i, 0f, outerHalf));
                    outerList.Add(new Vector3(-outerHalf, 0f, i));
                    outerList.Add(new Vector3(outerHalf, 0f, i));
                }
            }

            s_GridMinorInner = BuildLineMesh(minorInner);
            s_GridMinorOuter = BuildLineMesh(minorOuter);
            s_GridMajorInner = BuildLineMesh(majorInner);
            s_GridMajorOuter = BuildLineMesh(majorOuter);
            s_AxisX = BuildLineMesh(new List<Vector3> { new Vector3(-1f, 0f, 0f), new Vector3(1f, 0f, 0f) });
            s_AxisY = BuildLineMesh(new List<Vector3> { new Vector3(0f, -1f, 0f), new Vector3(0f, 1f, 0f) });
            s_AxisZ = BuildLineMesh(new List<Vector3> { new Vector3(0f, 0f, -1f), new Vector3(0f, 0f, 1f) });
        }

        static void EnsureGizmoUnitMeshes()
        {
            if (s_UnitCircleXY != null && !s_UnitCircleXY.m_Destroyed) return;
            const int segs = 40;
            var xy = new List<Vector3>(segs * 2);
            var xz = new List<Vector3>(segs * 2);
            var yz = new List<Vector3>(segs * 2);
            for (int i = 0; i < segs; i++)
            {
                float a0 = i * (Mathf.PI * 2f / segs);
                float a1 = (i + 1) * (Mathf.PI * 2f / segs);
                float c0 = Mathf.Cos(a0), s0 = Mathf.Sin(a0);
                float c1 = Mathf.Cos(a1), s1 = Mathf.Sin(a1);
                xy.Add(new Vector3(c0, s0, 0f)); xy.Add(new Vector3(c1, s1, 0f));
                xz.Add(new Vector3(c0, 0f, s0)); xz.Add(new Vector3(c1, 0f, s1));
                yz.Add(new Vector3(0f, c0, s0)); yz.Add(new Vector3(0f, c1, s1));
            }
            s_UnitCircleXY = BuildLineMesh(xy);
            s_UnitCircleXZ = BuildLineMesh(xz);
            s_UnitCircleYZ = BuildLineMesh(yz);
        }

        static Mesh BuildLineMesh(List<Vector3> verts)
        {
            var mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave };
            mesh.vertices = verts.ToArray();
            var indices = new int[verts.Count];
            for (int i = 0; i < indices.Length; i++) indices[i] = i;
            mesh.SetIndices(indices, MeshTopology.Lines, 0);
            mesh.UpdateBounds();
            return mesh;
        }

        internal static bool TryComputeBounds(GameObject root, out Bounds bounds) =>
            TryComputeBounds(root, includeChildren: true, includeRenderers: true, includeColliders: true,
                includeInactive: true, out bounds, out _);

        internal static bool TryComputeBounds(
            GameObject root,
            bool includeChildren,
            bool includeRenderers,
            bool includeColliders,
            bool includeInactive,
            out Bounds bounds,
            out int sourceCount)
        {
            bounds = default;
            sourceCount = 0;
            if (root == null || root.m_Destroyed) return false;
            if (!includeInactive && !root.activeInHierarchy) return false;
            bool hasBounds = false;
            AccumulateBounds(root.m_Transform, includeChildren, includeRenderers, includeColliders, includeInactive,
                ref bounds, ref hasBounds, ref sourceCount);
            return hasBounds;
        }

        internal static Bounds ComputeColliderBounds(Collider col)
        {
            if (col == null || col.m_Destroyed) return default;
            var local = col.LocalBounds();
            if (local.size.sqrMagnitude <= 1e-12f)
                return col.bounds;
            var m = col.transform.localToWorldMatrix;
            var center = m.MultiplyPoint3x4(local.center);
            var e = local.extents;
            var extents = new Vector3(
                Mathf.Abs(m.m00) * e.x + Mathf.Abs(m.m01) * e.y + Mathf.Abs(m.m02) * e.z,
                Mathf.Abs(m.m10) * e.x + Mathf.Abs(m.m11) * e.y + Mathf.Abs(m.m12) * e.z,
                Mathf.Abs(m.m20) * e.x + Mathf.Abs(m.m21) * e.y + Mathf.Abs(m.m22) * e.z);
            return new Bounds(center, extents * 2f);
        }

        static bool TryComputeRectTransformBounds(RectTransform rt, out Bounds bounds)
        {
            bounds = default;
            if (rt == null || rt.m_Destroyed) return false;
            var rect = rt.rect;
            if (!float.IsFinite(rect.x) || !float.IsFinite(rect.y)
                || !float.IsFinite(rect.width) || !float.IsFinite(rect.height))
                return false;
            float hx = Mathf.Abs(rect.width) * 0.5f;
            float hy = Mathf.Abs(rect.height) * 0.5f;
            if (hx <= 1e-6f && hy <= 1e-6f)
                return false;
            var m = rt.localToWorldMatrix;
            var localCenter = new Vector3(rect.x + rect.width * 0.5f, rect.y + rect.height * 0.5f, 0f);
            var center = m.MultiplyPoint3x4(localCenter);
            var extents = new Vector3(
                Mathf.Abs(m.m00) * hx + Mathf.Abs(m.m01) * hy,
                Mathf.Abs(m.m10) * hx + Mathf.Abs(m.m11) * hy,
                Mathf.Abs(m.m20) * hx + Mathf.Abs(m.m21) * hy);
            if (!IsFinite(center) || !IsFinite(extents)) return false;
            bounds = new Bounds(center, extents * 2f);
            return true;
        }

        static void AccumulateBounds(
            Transform t,
            bool includeChildren,
            bool includeRenderers,
            bool includeColliders,
            bool includeInactive,
            ref Bounds bounds,
            ref bool hasBounds,
            ref int sourceCount)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed) return;
            if (!includeInactive && !go.m_IsActive) return;

            bool addedFromComponent = false;
            for (int i = 0; i < go.m_Components.Count; i++)
            {
                var c = go.m_Components[i];
                if (c == null || c.m_Destroyed) continue;
                Bounds b;
                if (includeRenderers && c is Renderer r && (includeInactive || r.enabled))
                {
                    b = r.bounds;
                }
                else if (includeColliders && c is Collider col && (includeInactive || col.enabled))
                {
                    b = ComputeColliderBounds(col);
                }
                else if (includeColliders && c is Collider2D col2d && (includeInactive || col2d.enabled))
                {
                    b = col2d.bounds;
                }
                else
                {
                    continue;
                }
                if (!IsFinite(b.center) || !IsFinite(b.size)) continue;
                if (!hasBounds) { bounds = b; hasBounds = true; }
                else bounds.Encapsulate(b);
                sourceCount++;
                addedFromComponent = true;
            }

            if (includeRenderers && !addedFromComponent && t is RectTransform rt && TryComputeRectTransformBounds(rt, out var rectBounds))
            {
                if (!hasBounds) { bounds = rectBounds; hasBounds = true; }
                else bounds.Encapsulate(rectBounds);
                sourceCount++;
            }

            if (includeChildren)
            {
                for (int i = 0; i < t.m_Children.Count; i++)
                    AccumulateBounds(t.m_Children[i], includeChildren, includeRenderers, includeColliders, includeInactive,
                        ref bounds, ref hasBounds, ref sourceCount);
            }
        }

        internal static void Focus(GameObject target, Vector3? point, float? distance, Vector3? eulerAngles)
        {
            var cam = EnsureCamera();
            Vector3 center;
            float radius = 1f;
            if (target != null && !target.m_Destroyed)
            {
                if (TryComputeBounds(target, out var bounds))
                {
                    center = bounds.center;
                    radius = Mathf.Max(0.5f, bounds.extents.magnitude);
                }
                else
                {
                    center = target.transform.position;
                }
            }
            else if (point.HasValue)
            {
                center = point.Value;
            }
            else
            {
                center = Vector3.zero;
            }

            Quaternion rot = eulerAngles.HasValue
                ? Quaternion.Euler(eulerAngles.Value)
                : cam.transform.rotation;
            float dist;
            if (distance.HasValue && distance.Value > 0f)
            {
                dist = distance.Value;
            }
            else if (cam.orthographic)
            {
                cam.orthographicSize = Mathf.Max(0.5f, radius * 1.25f);
                dist = Mathf.Max(5f, radius * 3f);
            }
            else
            {
                float halfFovRad = Mathf.Deg2Rad * Mathf.Clamp(cam.fieldOfView, 5f, 170f) * 0.5f;
                dist = Mathf.Max(1.5f, (radius * 1.35f) / Mathf.Sin(halfFovRad));
            }
            cam.transform.rotation = rot;
            cam.transform.position = center - (rot * Vector3.forward) * dist;
            s_Pivot = center;
            s_PivotDistance = Mathf.Clamp(dist, 0.25f, 50000f);
            ExtractYawPitch(rot, out s_Yaw, out s_Pitch);
            UpdateDynamicClipPlanes(cam);
        }

        /// <summary>Captures a PNG screenshot from <c>editor_camera</c>, <c>game_view</c>, or a
        /// specific scene camera at the requested resolution.</summary>
        internal static byte[] CaptureScreenshotPng(
            string source,
            Camera explicitCamera,
            int width,
            int height,
            string savePath,
            out string resolvedSource,
            out string error)
        {
            error = null;
            resolvedSource = string.IsNullOrEmpty(source) ? "editor_camera" : source;
            if (!Native.IsReady)
            {
                error = "Graphics runtime is not ready.";
                return null;
            }
            width = Math.Clamp(width > 0 ? width : Math.Max(Screen.width, 640), 16, 4096);
            height = Math.Clamp(height > 0 ? height : Math.Max(Screen.height, 360), 16, 4096);

            s_CaptureCameras.Clear();
            bool drawOverlayCanvases = false;
            bool isEditorCam = false;
            switch (resolvedSource)
            {
                case "editor_camera":
                {
                    var editCam = EnsureCamera();
                    ConfigureCameraForCurrentStage(editCam);
                    s_CaptureCameras.Add(editCam);
                    isEditorCam = true;
                    break;
                }
                case "game_view":
                {
                    var active = Camera.CollectActive();
                    for (int i = 0; i < active.Count; i++)
                    {
                        var c = active[i];
                        if (c != null && !c.RendersOffscreen && c.targetDisplay == 0)
                            s_CaptureCameras.Add(c);
                    }
                    s_CaptureCameras.Sort((a, b) => a.depth.CompareTo(b.depth));
                    drawOverlayCanvases = true;
                    break;
                }
                case "camera":
                    if (explicitCamera == null || explicitCamera.m_Destroyed)
                    {
                        error = "Requested camera was not found or has been destroyed.";
                        return null;
                    }
                    s_CaptureCameras.Add(explicitCamera);
                    break;
                default:
                    error = $"Unknown screenshot source '{resolvedSource}'. Expected 'editor_camera', 'game_view', or 'camera'.";
                    return null;
            }

            var rt = RenderTexture.GetTemporary(width, height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            bool prevEdit = s_RenderingEditCamera;
            SceneView prevDrawingSv = null;
            bool pushedDrawingSv = false;
            try
            {
                if (isEditorCam)
                {
                    var backingSv = SyncBackingSceneView(s_CaptureCameras[0]);
                    prevDrawingSv = SceneView.SetCurrentDrawingSceneView(backingSv);
                    pushedDrawingSv = true;
                    s_RenderingEditCamera = true;
                }
                FrameBuilder.RenderCamerasToTarget(s_CaptureCameras, rt, drawOverlayCanvases);
                var rgba = Native.ReadPixels(rt.EnsureCreated(), 0, 0, width, height, false);
                if (rgba == null || rgba.Length != width * height * 4)
                {
                    error = "GPU readback returned no pixel data (is the GPU backend initialized?).";
                    return null;
                }
                var tex = new Texture2D(width, height, TextureFormat.RGBA32, mipChain: false, linear: true);
                try
                {
                    tex.LoadRawTextureData(rgba);
                    var png = tex.EncodeToPNG();
                    if (png == null || png.Length == 0)
                    {
                        error = "Failed to encode screenshot to PNG.";
                        return null;
                    }
                    if (!string.IsNullOrEmpty(savePath))
                    {
                        var full = Path.GetFullPath(savePath);
                        var dir = Path.GetDirectoryName(full);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        File.WriteAllBytes(full, png);
                    }
                    return png;
                }
                finally
                {
                    Object.DestroyImmediate(tex);
                }
            }
            finally
            {
                if (pushedDrawingSv) SceneView.SetCurrentDrawingSceneView(prevDrawingSv);
                s_RenderingEditCamera = prevEdit;
                s_CaptureCameras.Clear();
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        static readonly Color s_NavMeshFillColor = new Color(0.18f, 0.72f, 0.96f, 0.36f);
        static readonly Color s_NavMeshWireColor = new Color(0.08f, 0.42f, 0.68f, 0.85f);
        static readonly Color s_PhysStaticColor = new Color(0.30f, 0.65f, 1.00f, 0.78f);
        static readonly Color s_PhysDynamicColor = new Color(0.30f, 0.90f, 0.40f, 0.86f);
        static readonly Color s_PhysKinematicColor = new Color(0.20f, 0.85f, 0.90f, 0.86f);
        static readonly Color s_PhysSleepingColor = new Color(0.55f, 0.60f, 0.65f, 0.65f);
        static readonly Color s_PhysTriggerColor = new Color(1.00f, 0.60f, 0.15f, 0.82f);
        static readonly Color s_OcclusionCellColor = new Color(0.22f, 0.78f, 0.95f, 0.50f);
        static readonly Color s_OcclusionAreaColor = new Color(0.95f, 0.82f, 0.20f, 0.85f);
        static readonly Color s_OccluderColor = new Color(0.25f, 0.90f, 0.45f, 0.70f);

        static void DrawNavMeshOverlay()
        {
            int curVer = NavWorld.Data.Count;
            if (curVer <= 0) return;
            if (!s_NavMeshOverlayBuilt || s_NavMeshOverlayVersion != curVer)
            {
                s_NavMeshOverlayVersion = curVer;
                s_NavMeshOverlayBuilt = true;
                if (s_NavMeshOverlayMesh != null)
                {
                    Object.DestroyImmediate(s_NavMeshOverlayMesh);
                    s_NavMeshOverlayMesh = null;
                }
                var tri = UnityEngine.AI.NavMesh.CalculateTriangulation();
                if (tri.vertices == null || tri.indices == null || tri.vertices.Length == 0 || tri.indices.Length < 3)
                    return;
                var m = new Mesh { name = "UnboundNavMeshOverlay", hideFlags = HideFlags.HideAndDontSave };
                // Lift slightly along +Y to prevent Z-fighting against ground geometry.
                var verts = new Vector3[tri.vertices.Length];
                for (int i = 0; i < verts.Length; i++)
                    verts[i] = tri.vertices[i] + new Vector3(0f, 0.03f, 0f);
                m.vertices = verts;
                m.triangles = tri.indices;
                m.RecalculateNormals();
                s_NavMeshOverlayMesh = m;
            }
            if (s_NavMeshOverlayMesh == null) return;
            Gizmos.DrawEditorSolidMesh(s_NavMeshOverlayMesh, Matrix4x4.identity, s_NavMeshFillColor, lit: false);
            bool prevWire = GL.wireframe;
            GL.wireframe = true;
            try
            {
                Gizmos.DrawEditorWireMesh(s_NavMeshOverlayMesh, Matrix4x4.identity, s_NavMeshWireColor);
            }
            finally { GL.wireframe = prevWire; }
        }

        static void DrawPhysicsDebugOverlay()
        {
            uint flags = PhysicsDebugFlags;
            if (flags == 0u) return;
            bool showStatic = (flags & 1u) != 0;
            bool showDynamic = (flags & 2u) != 0;
            bool showKinematic = (flags & 4u) != 0;
            bool showTriggers = (flags & 8u) != 0;
            bool showSleeping = (flags & 16u) != 0;
            bool show2D = (flags & 32u) != 0;

            var scenes = SceneRegistry.Loaded;
            for (int si = 0; si < scenes.Count; si++)
            {
                var sc = scenes[si];
                if (sc == null || !sc.IsLoaded || SceneRegistry.IsDontDestroyOnLoad(sc)) continue;
                var roots = sc.Roots;
                for (int ri = 0; ri < roots.Count; ri++)
                {
                    var root = roots[ri];
                    if (root != null && !root.m_Destroyed)
                        DrawPhysicsDebugRecursive(root.m_Transform, showStatic, showDynamic, showKinematic, showTriggers, showSleeping, show2D);
                }
            }
        }

        static void DrawPhysicsDebugRecursive(
            Transform t, bool showStatic, bool showDynamic, bool showKinematic, bool showTriggers, bool showSleeping, bool show2D)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed || !go.m_IsActive) return;

            Rigidbody rb3d = null;
            Rigidbody2D rb2d = null;
            var comps = go.m_Components;
            for (int i = 0; i < comps.Count; i++)
            {
                var c = comps[i];
                if (c == null || c.m_Destroyed) continue;
                if (rb3d == null && c is Rigidbody r3) rb3d = r3;
                else if (rb2d == null && c is Rigidbody2D r2) rb2d = r2;
            }

            for (int i = 0; i < comps.Count; i++)
            {
                var c = comps[i];
                if (c == null || c.m_Destroyed) continue;
                if (c is Collider col && col.enabled)
                {
                    var body = rb3d ?? col.attachedRigidbody;
                    bool isTrig = col.isTrigger;
                    bool isKin = body != null && body.isKinematic;
                    bool isSleep = body != null && !isKin && body.IsSleeping();
                    bool isDyn = body != null && !isKin && !isSleep;
                    bool isStat = body == null;

                    Color color;
                    bool draw = false;
                    if (isTrig) { draw = showTriggers; color = s_PhysTriggerColor; }
                    else if (isKin) { draw = showKinematic; color = s_PhysKinematicColor; }
                    else if (isSleep) { draw = showSleeping; color = s_PhysSleepingColor; }
                    else if (isDyn) { draw = showDynamic; color = s_PhysDynamicColor; }
                    else { draw = showStatic && isStat; color = s_PhysStaticColor; }

                    if (draw)
                    {
                        if (col is BoxCollider box)
                        {
                            var m = t.localToWorldMatrix * Matrix4x4.TRS(box.center, Quaternion.identity, box.size);
                            Gizmos.DrawEditorWireMesh(Gizmos.EdgeCube, m, color);
                        }
                        else if (col is SphereCollider sph)
                        {
                            Vector3 center = t.TransformPoint(sph.center);
                            Vector3 ls = t.lossyScale;
                            float maxS = Mathf.Max(Mathf.Abs(ls.x), Mathf.Max(Mathf.Abs(ls.y), Mathf.Abs(ls.z)));
                            DrawWireSphere(center, t.rotation, Mathf.Max(1e-4f, sph.radius * maxS), color);
                        }
                        else if (col is CapsuleCollider cap)
                        {
                            DrawWireCapsule(t, cap, color);
                        }
                        else
                        {
                            var b = col.bounds;
                            if (b.size.sqrMagnitude > 1e-6f)
                                Gizmos.DrawEditorWireCube(b.center, b.size, color);
                        }
                    }
                }
                else if (show2D && c is Collider2D col2 && col2.enabled)
                {
                    var body2 = rb2d ?? col2.attachedRigidbody;
                    bool isTrig = col2.isTrigger;
                    bool isKin = body2 != null && body2.bodyType == RigidbodyType2D.Kinematic;
                    bool isSleep = body2 != null && body2.bodyType == RigidbodyType2D.Dynamic && body2.IsSleeping();
                    bool isDyn = body2 != null && body2.bodyType == RigidbodyType2D.Dynamic && !isSleep;
                    bool isStat = body2 == null || body2.bodyType == RigidbodyType2D.Static;

                    Color color;
                    bool draw = false;
                    if (isTrig) { draw = showTriggers; color = s_PhysTriggerColor; }
                    else if (isKin) { draw = showKinematic; color = s_PhysKinematicColor; }
                    else if (isSleep) { draw = showSleeping; color = s_PhysSleepingColor; }
                    else if (isDyn) { draw = showDynamic; color = s_PhysDynamicColor; }
                    else { draw = showStatic && isStat; color = s_PhysStaticColor; }

                    if (draw)
                    {
                        if (col2 is BoxCollider2D box2)
                        {
                            var m = t.localToWorldMatrix * Matrix4x4.TRS(new Vector3(box2.offset.x, box2.offset.y, 0f), Quaternion.identity, new Vector3(box2.size.x, box2.size.y, 0.001f));
                            Gizmos.DrawEditorWireMesh(Gizmos.EdgeCube, m, color);
                        }
                        else if (col2 is CircleCollider2D circ2)
                        {
                            Vector3 center = t.TransformPoint(new Vector3(circ2.offset.x, circ2.offset.y, 0f));
                            Vector3 ls = t.lossyScale;
                            float r = Mathf.Max(1e-4f, circ2.radius * Mathf.Max(Mathf.Abs(ls.x), Mathf.Abs(ls.y)));
                            Gizmos.DrawEditorWireMesh(s_UnitCircleXY, Matrix4x4.TRS(center, t.rotation, new Vector3(r, r, r)), color);
                        }
                        else
                        {
                            var b = col2.bounds;
                            if (b.size.sqrMagnitude > 1e-6f)
                                Gizmos.DrawEditorWireCube(b.center, new Vector3(b.size.x, b.size.y, Mathf.Max(b.size.z, 0.01f)), color);
                        }
                    }
                }
            }

            for (int i = 0; i < t.m_Children.Count; i++)
                DrawPhysicsDebugRecursive(t.m_Children[i], showStatic, showDynamic, showKinematic, showTriggers, showSleeping, show2D);
        }

        static void DrawOcclusionDebugOverlay()
        {
            // Baked occlusion cells
            for (int i = 0; i < BakedOcclusionCells.Count; i++)
            {
                var b = BakedOcclusionCells[i];
                if (b.size.sqrMagnitude > 1e-6f)
                    Gizmos.DrawEditorWireCube(b.center, b.size, s_OcclusionCellColor);
            }
            // Scene OcclusionArea volumes and OccluderStatic bounds
            var scenes = SceneRegistry.Loaded;
            for (int si = 0; si < scenes.Count; si++)
            {
                var sc = scenes[si];
                if (sc == null || !sc.IsLoaded || SceneRegistry.IsDontDestroyOnLoad(sc)) continue;
                var roots = sc.Roots;
                for (int ri = 0; ri < roots.Count; ri++)
                {
                    var root = roots[ri];
                    if (root != null && !root.m_Destroyed)
                        DrawOcclusionSceneRecursive(root.m_Transform);
                }
            }
        }

        static void DrawOcclusionSceneRecursive(Transform t)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed || !go.m_IsActive) return;
            bool isOccluder = ((uint)GameObjectUtility.GetStaticEditorFlags(go) & (uint)StaticEditorFlags.OccluderStatic) != 0u;
            var comps = go.m_Components;
            for (int i = 0; i < comps.Count; i++)
            {
                var c = comps[i];
                if (c == null || c.m_Destroyed) continue;
                if (c is OcclusionArea area)
                {
                    var m = t.localToWorldMatrix * Matrix4x4.TRS(area.center, Quaternion.identity, area.size);
                    Gizmos.DrawEditorWireMesh(Gizmos.EdgeCube, m, s_OcclusionAreaColor);
                }
                else if (isOccluder && c is Renderer r && r.enabled)
                {
                    var b = r.bounds;
                    if (b.size.sqrMagnitude > 1e-6f)
                        Gizmos.DrawEditorWireCube(b.center, b.size, s_OccluderColor);
                }
            }
            for (int i = 0; i < t.m_Children.Count; i++)
                DrawOcclusionSceneRecursive(t.m_Children[i]);
        }
    }
}
