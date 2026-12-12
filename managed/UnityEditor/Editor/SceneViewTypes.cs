using System;
using System.Globalization;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Serialization;

namespace UnityEditor
{
    /// <summary>The Scene view's draw modes (declared as the release's UnityEditor has them).</summary>
    public enum DrawCameraMode
    {
        UserDefined = -2147483648,
        Normal = -1,
        Textured = 0,
        Wireframe = 1,
        TexturedWire = 2,
        ShadowCascades = 3,
        RenderPaths = 4,
        AlphaChannel = 5,
        Overdraw = 6,
        Mipmaps = 7,
        DeferredDiffuse = 8,
        DeferredSpecular = 9,
        DeferredSmoothness = 10,
        DeferredNormal = 11,
        [global::System.Obsolete("Renamed to better distinguish this mode from new Progressive baked modes. Please use RealtimeCharting instead. (UnityUpgradable) -> RealtimeCharting", true)] Charting = -12,
        RealtimeCharting = 12,
        Systems = 13,
        [global::System.Obsolete("Renamed to better distinguish this mode from new Progressive baked modes. Please use RealtimeAlbedo instead. (UnityUpgradable) -> RealtimeAlbedo", true)] Albedo = -14,
        RealtimeAlbedo = 14,
        [global::System.Obsolete("Renamed to better distinguish this mode from new Progressive baked modes. Please use RealtimeEmissive instead. (UnityUpgradable) -> RealtimeEmissive", true)] Emissive = -15,
        RealtimeEmissive = 15,
        [global::System.Obsolete("Renamed to better distinguish this mode from new Progressive baked modes. Please use RealtimeIndirect instead. (UnityUpgradable) -> RealtimeIndirect", true)] Irradiance = -16,
        RealtimeIndirect = 16,
        [global::System.Obsolete("Renamed to better distinguish this mode from new Progressive baked modes. Please use RealtimeDirectionality instead. (UnityUpgradable) -> RealtimeDirectionality", true)] Directionality = -17,
        RealtimeDirectionality = 17,
        [global::System.Obsolete("Renamed to better distinguish this mode from new Progressive baked modes. Please use BakedLightmap instead. (UnityUpgradable) -> BakedLightmap", true)] Baked = -18,
        BakedLightmap = 18,
        Clustering = 19,
        LitClustering = 20,
        ValidateAlbedo = 21,
        ValidateMetalSpecular = 22,
        ShadowMasks = 23,
        LightOverlap = 24,
        BakedAlbedo = 25,
        BakedEmissive = 26,
        BakedDirectionality = 27,
        BakedTexelValidity = 28,
        BakedIndices = 29,
        BakedCharting = 30,
        SpriteMask = 31,
        BakedUVOverlap = 32,
        TextureStreaming = 33,
        BakedLightmapCulling = 34,
        GIContributorsReceivers = 35,
    }

    public partial class SceneView
    {
        /// <summary>
        /// A built-in Scene view mode: its draw mode, name and toolbar section. Two modes are equal
        /// when those three are (whether the mode is shown does not count); its text is the three
        /// joined by "||", and its hash that text's (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/sceneviewtypes mode.*).
        /// </summary>
        [Serializable]
        public partial struct CameraMode
        {
            public DrawCameraMode drawMode;
            public string name;
            public string section;
            internal bool show;

            internal CameraMode(DrawCameraMode drawMode, string name, string section, bool show = true)
            {
                this.drawMode = drawMode;
                this.name = name;
                this.section = section;
                this.show = show;
            }

            public static bool operator ==(CameraMode a, CameraMode z) =>
                a.drawMode == z.drawMode && a.name == z.name && a.section == z.section;

            public static bool operator !=(CameraMode a, CameraMode z) => !(a == z);

            public override bool Equals(object otherObject) => otherObject is CameraMode other && this == other;

            public override int GetHashCode() => ToString().GetHashCode();

            public override string ToString() => string.Format(CultureInfo.InvariantCulture, "{0}||{1}||{2}", drawMode, name, section);
        }

        /// <summary>
        /// The Scene view's graphics switches. Every switch starts on but "always refresh"; each
        /// "…Enabled" answer is its switch with the effects switch also on; allEnabled asks every
        /// switch but the effects one (the visual effect graphs only while visual effects are
        /// active). The clouds switch is not serialized (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/sceneviewtypes state.*).
        /// </summary>
        [Serializable]
        public partial class SceneViewState
        {
            [FormerlySerializedAs("showMaterialUpdate")] [SerializeField] bool m_AlwaysRefresh;
            public bool showFog = true;
            public bool showSkybox = true;
            public bool showFlares = true;
            public bool showImageEffects = true;
            public bool showParticleSystems = true;
            public bool showVisualEffectGraphs = true;
            bool m_ShowClouds = true;
            [SerializeField] bool m_FxEnabled = true;

            public SceneViewState() { }

            public SceneViewState(SceneViewState other)
            {
                fxEnabled = other.fxEnabled;
                showFog = other.showFog;
                alwaysRefresh = other.alwaysRefresh;
                showSkybox = other.showSkybox;
                showClouds = other.showClouds;
                showFlares = other.showFlares;
                showImageEffects = other.showImageEffects;
                showParticleSystems = other.showParticleSystems;
                showVisualEffectGraphs = other.showVisualEffectGraphs;
            }

            [Obsolete("Obsolete msg (UnityUpgradable) -> alwaysRefresh")]
            public bool showMaterialUpdate { get => m_AlwaysRefresh; set => m_AlwaysRefresh = value; }

            public bool alwaysRefresh { get => m_AlwaysRefresh; set => m_AlwaysRefresh = value; }
            public bool showClouds { get => m_ShowClouds; set => m_ShowClouds = value; }

            public bool fogEnabled => fxEnabled && showFog;

            [Obsolete("Obsolete msg (UnityUpgradable) -> alwaysRefreshEnabled")]
            public bool materialUpdateEnabled => alwaysRefreshEnabled;

            public bool alwaysRefreshEnabled => fxEnabled && alwaysRefresh;
            public bool skyboxEnabled => fxEnabled && showSkybox;
            public bool cloudsEnabled => fxEnabled && showClouds;
            public bool flaresEnabled => fxEnabled && showFlares;
            public bool imageEffectsEnabled => fxEnabled && showImageEffects;
            public bool particleSystemsEnabled => fxEnabled && showParticleSystems;
            public bool visualEffectGraphsEnabled => fxEnabled && showVisualEffectGraphs;

            public bool allEnabled =>
                showFog && alwaysRefresh && showSkybox && showClouds && showFlares && showImageEffects && showParticleSystems
                && (!UnityEngine.VFX.VFXManager.activateVFX || showVisualEffectGraphs);

            /// <summary>The effects switch; turning it raises fxEnableChanged.</summary>
            public bool fxEnabled
            {
                get => m_FxEnabled;
                set
                {
                    if (m_FxEnabled == value) return;
                    m_FxEnabled = value;
                    fxEnableChanged?.Invoke(value);
                }
            }

            internal event Action<bool> fxEnableChanged;

            [Obsolete("IsAllOn() has been deprecated. Use allEnabled instead (UnityUpgradable) -> allEnabled")]
            public bool IsAllOn() => allEnabled;

            [Obsolete("Toggle() has been deprecated. Use SetAllEnabled() instead (UnityUpgradable) -> SetAllEnabled(*)")]
            public void Toggle(bool value) => SetAllEnabled(value);

            /// <summary>Sets every switch but the effects one.</summary>
            public void SetAllEnabled(bool value)
            {
                showFog = value;
                alwaysRefresh = value;
                showSkybox = value;
                showClouds = value;
                showFlares = value;
                showImageEffects = value;
                showParticleSystems = value;
                showVisualEffectGraphs = value;
            }
        }

        internal const float k_MaxCameraFarClip = 1.844674E+19f;
        internal const float k_MinCameraNearClip = 1E-05f;

        /// <summary>Scene view camera movement and clipping settings (Unity 6000.0).</summary>
        [Serializable]
        public partial class CameraSettings
        {
            internal const float kAbsoluteSpeedMin = 0.0001f;
            internal const float kAbsoluteSpeedMax = 10000f;
            const float defaultEasingDuration = 0.4f;
            const float kDefaultPerspectiveFov = 60f;
            const float kAbsoluteEasingDurationMin = 0.1f;
            const float kAbsoluteEasingDurationMax = 2f;

            [SerializeField] float m_Speed;
            [SerializeField] float m_SpeedNormalized;
            [SerializeField] float m_SpeedMin;
            [SerializeField] float m_SpeedMax;
            [SerializeField] bool m_EasingEnabled;
            [SerializeField] float m_EasingDuration;
            [SerializeField] bool m_AccelerationEnabled;
            [SerializeField] float m_FieldOfViewHorizontalOrVertical;
            [SerializeField] float m_NearClip;
            [SerializeField] float m_FarClip;
            [SerializeField] bool m_DynamicClip;
            [SerializeField] bool m_OcclusionCulling;

            public CameraSettings()
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.ctor");
                    return;
                }
                m_Speed = 1f;
                m_SpeedNormalized = 0.5f;
                m_SpeedMin = 0.01f;
                m_SpeedMax = 2f;
                m_EasingEnabled = true;
                m_EasingDuration = defaultEasingDuration;
                m_FieldOfViewHorizontalOrVertical = kDefaultPerspectiveFov;
                m_DynamicClip = true;
                m_OcclusionCulling = false;
                m_NearClip = 0.03f;
                m_FarClip = 10000f;
                m_AccelerationEnabled = true;
            }

            internal CameraSettings(CameraSettings other)
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.ctor");
                    return;
                }
                m_Speed = other.m_Speed;
                m_SpeedNormalized = other.m_SpeedNormalized;
                m_SpeedMin = other.m_SpeedMin;
                m_SpeedMax = other.m_SpeedMax;
                m_EasingEnabled = other.m_EasingEnabled;
                m_EasingDuration = other.m_EasingDuration;
                m_FieldOfViewHorizontalOrVertical = other.m_FieldOfViewHorizontalOrVertical;
                m_DynamicClip = other.m_DynamicClip;
                m_OcclusionCulling = other.m_OcclusionCulling;
                m_NearClip = other.m_NearClip;
                m_FarClip = other.m_FarClip;
                m_AccelerationEnabled = other.m_AccelerationEnabled;
            }

            public float speed
            {
                [Unbound.ImplementedIn("6000.0")]
                get
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.speed"); return default; }
                    return m_Speed;
                }
                [Unbound.ImplementedIn("6000.0")]
                set
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.speed"); return; }
                    speedNormalized = Mathf.InverseLerp(m_SpeedMin, m_SpeedMax, value);
                }
            }

            public float speedNormalized
            {
                [Unbound.ImplementedIn("6000.0")]
                get
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.speedNormalized"); return default; }
                    return m_SpeedNormalized;
                }
                [Unbound.ImplementedIn("6000.0")]
                set
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.speedNormalized"); return; }
                    m_SpeedNormalized = Mathf.Clamp01(value);
                    m_Speed = Mathf.Lerp(m_SpeedMin, m_SpeedMax, m_SpeedNormalized);
                }
            }

            public float speedMin
            {
                [Unbound.ImplementedIn("6000.0")]
                get
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.speedMin"); return default; }
                    return m_SpeedMin;
                }
                [Unbound.ImplementedIn("6000.0")]
                set
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.speedMin"); return; }
                    SetSpeedMinMax(value, m_SpeedMax);
                }
            }

            public float speedMax
            {
                [Unbound.ImplementedIn("6000.0")]
                get
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.speedMax"); return default; }
                    return m_SpeedMax;
                }
                [Unbound.ImplementedIn("6000.0")]
                set
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.speedMax"); return; }
                    SetSpeedMinMax(m_SpeedMin, value);
                }
            }

            public bool easingEnabled
            {
                [Unbound.ImplementedIn("6000.0")]
                get
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.easingEnabled"); return default; }
                    return m_EasingEnabled;
                }
                [Unbound.ImplementedIn("6000.0")]
                set
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.easingEnabled"); return; }
                    m_EasingEnabled = value;
                }
            }

            public float easingDuration
            {
                [Unbound.ImplementedIn("6000.0")]
                get
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.easingDuration"); return default; }
                    return m_EasingDuration;
                }
                [Unbound.ImplementedIn("6000.0")]
                set
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.easingDuration"); return; }
                    m_EasingDuration = (float)Math.Round(Mathf.Clamp(value, kAbsoluteEasingDurationMin, kAbsoluteEasingDurationMax), 1);
                }
            }

            public bool accelerationEnabled
            {
                [Unbound.ImplementedIn("6000.0")]
                get
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.accelerationEnabled"); return default; }
                    return m_AccelerationEnabled;
                }
                [Unbound.ImplementedIn("6000.0")]
                set
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.accelerationEnabled"); return; }
                    m_AccelerationEnabled = value;
                }
            }

            [Unbound.ImplementedIn("6000.0")]
            internal float RoundSpeedToNearestSignificantDecimal(float value)
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.RoundSpeedToNearestSignificantDecimal");
                    return default;
                }
                if (value <= speedMin) return speedMin;
                if (value >= speedMax) return speedMax;
                float rng = speedMax - speedMin;
                int minRnd = speedMin < 0.001f ? 4 : speedMin < 0.01f ? 3 : speedMin < 0.1f ? 2 : speedMin < 1f ? 1 : 0;
                int rngRnd = rng < 0.1f ? 3 : rng < 1f ? 2 : rng < 10f ? 1 : 0;
                return (float)Math.Round(value, Mathf.Max(minRnd, rngRnd));
            }

            [Unbound.ImplementedIn("6000.0")]
            internal void SetSpeedMinMax(float min, float max)
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.SetSpeedMinMax");
                    return;
                }
                float minRange = min < 0.001f ? 0.0001f : min < 0.01f ? 0.001f : min < 0.1f ? 0.01f : min < 1f ? 0.1f : 1f;
                min = Mathf.Clamp(min, kAbsoluteSpeedMin, kAbsoluteSpeedMax - minRange);
                max = Mathf.Clamp(max, min + minRange, kAbsoluteSpeedMax);
                m_SpeedMin = min;
                m_SpeedMax = max;
                speed = m_Speed;
            }

            [Unbound.ImplementedIn("6000.0")]
            internal void SetClipPlanes(float near, float far)
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.SetClipPlanes");
                    return;
                }
                farClip = Mathf.Clamp(far, float.Epsilon, k_MaxCameraFarClip);
                nearClip = Mathf.Max(k_MinCameraNearClip, near);
            }

            public float fieldOfView
            {
                [Unbound.ImplementedIn("6000.0")]
                get
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.fieldOfView"); return default; }
                    return m_FieldOfViewHorizontalOrVertical;
                }
                [Unbound.ImplementedIn("6000.0")]
                set
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.fieldOfView"); return; }
                    m_FieldOfViewHorizontalOrVertical = value;
                }
            }

            public float nearClip
            {
                [Unbound.ImplementedIn("6000.0")]
                get
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.nearClip"); return default; }
                    return m_NearClip;
                }
                [Unbound.ImplementedIn("6000.0")]
                set
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.nearClip"); return; }
                    m_NearClip = value;
                }
            }

            public float farClip
            {
                [Unbound.ImplementedIn("6000.0")]
                get
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.farClip"); return default; }
                    return m_FarClip;
                }
                [Unbound.ImplementedIn("6000.0")]
                set
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.farClip"); return; }
                    m_FarClip = value;
                }
            }

            public bool dynamicClip
            {
                [Unbound.ImplementedIn("6000.0")]
                get
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.dynamicClip"); return default; }
                    return m_DynamicClip;
                }
                [Unbound.ImplementedIn("6000.0")]
                set
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.dynamicClip"); return; }
                    m_DynamicClip = value;
                }
            }

            public bool occlusionCulling
            {
                [Unbound.ImplementedIn("6000.0")]
                get
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.occlusionCulling"); return default; }
                    return m_OcclusionCulling;
                }
                [Unbound.ImplementedIn("6000.0")]
                set
                {
                    if (!Compat.DefaultConstructorStateMeasured) { Stubs.NotImplemented("UnityEditor.SceneView.CameraSettings.occlusionCulling"); return; }
                    m_OcclusionCulling = value;
                }
            }
        }

        [SerializeField] CameraSettings m_CameraSettings;

        internal override void PrepareCreationCallbacks()
        {
            base.PrepareCreationCallbacks();
            if (Compat.DefaultConstructorStateMeasured)
                m_CameraSettings ??= new CameraSettings();
        }

        public CameraSettings cameraSettings
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.cameraSettings");
                    return default;
                }
                return m_CameraSettings;
            }
            [Unbound.ImplementedIn("6000.0")]
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SceneView.cameraSettings");
                    return;
                }
                m_CameraSettings = value;
            }
        }

        [Unbound.ImplementedIn("6000.0")]
        public void ResetCameraSettings()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SceneView.ResetCameraSettings");
                return;
            }
            m_CameraSettings = new CameraSettings();
        }
    }
}
