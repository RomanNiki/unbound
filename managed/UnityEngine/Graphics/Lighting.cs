using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine.Rendering;

namespace UnityEngine
{
    /// <summary>
    /// A light. Forward rendering lights each object with the main directional light (the scene's
    /// sun, else the brightest enabled directional light) and the ambient of
    /// <see cref="RenderSettings"/>; see <see cref="LightingGlobals"/>.
    /// </summary>
    [global::UnityEngine.@RequireComponent(typeof(global::UnityEngine.Transform))] [global::UnityEngine.@RequireComponent(typeof(global::UnityEngine.Transform))] [ClassId(108)]
    public sealed partial class Light : Behaviour
    {
        internal static readonly List<Light> s_Enabled = new List<Light>();

        LightType m_Type = LightType.Point;
        Color m_Color = Color.white;
        float m_Intensity = 1f;
        float m_BounceIntensity = 1f;
        float m_Range = 10f;
        float m_SpotAngle = 30f;
        float m_InnerSpotAngle = 21.80208f;
        int m_CullingMask = -1;
        int m_RenderingLayerMask = 1;
        LightShadows m_Shadows = LightShadows.None;
        float m_ShadowStrength = 1f;
        float m_ShadowBias = 0.05f;
        float m_ShadowNormalBias = 0.4f;
        float m_ShadowNearPlane = 0.2f;
        LightRenderMode m_RenderMode = LightRenderMode.Auto;
        float m_ColorTemperature = 6570f;
        bool m_UseColorTemperature;
        Texture m_Cookie;
        float m_CookieSize = 10f;
        LightmapBakeType m_Lightmapping = LightmapBakeType.Realtime;
        LightShadowCasterMode m_LightShadowCasterMode;
        Vector2 m_AreaSize = Vector2.one;
        Vector4 m_BoundingSphereOverride;
        bool m_UseBoundingSphereOverride;
        bool m_UseViewFrustumForShadowCasterCull = true;
        bool m_ForceVisible;
        float m_ShadowRadius;
        float m_ShadowAngle;
        LightShadowResolution m_ShadowResolution = LightShadowResolution.FromQualitySettings;
        int m_ShadowCustomResolution = -1;
        Matrix4x4 m_ShadowMatrixOverride = Matrix4x4.identity;
        bool m_UseShadowMatrixOverride;
        Flare m_Flare;
        // What the Editor reports for a light no lighting data bakes (measured: CapsProbe).
        LightBakingOutput m_BakingOutput = new LightBakingOutput
        {
            probeOcclusionLightIndex = -1,
            occlusionMaskChannel = -1,
            lightmapBakeType = LightmapBakeType.Realtime,
            mixedLightingMode = MixedLightingMode.Shadowmask,
            isBaked = false,
        };

        public Light() { }

        internal override void OnEngineEnable()
        {
            if (!s_Enabled.Contains(this)) s_Enabled.Add(this);
        }

        internal override void OnEngineDisable() => s_Enabled.Remove(this);

        internal override void OnEngineDestroy()
        {
            s_Enabled.Remove(this);
            LineRenderMeshes.Release(this);
        }

        public LightType type { get => m_Type; set => m_Type = value; }
        public Color color { get => m_Color; set { m_Color = value; EditorHooks.Current.MarkObjectDirty(this); } }
        public float intensity { get => m_Intensity; set { m_Intensity = Mathf.Max(0f, value); EditorHooks.Current.MarkObjectDirty(this); } }
        public float bounceIntensity { get => m_BounceIntensity; set => m_BounceIntensity = value; }
        public float range { get => m_Range; set { m_Range = value; EditorHooks.Current.MarkObjectDirty(this); } }
        /// <summary>The range within which an area light lights a point (Light.dilatedRange): a
        /// rectangle light's range plus half its diagonal, a disc light's plus half its
        /// areaSize.x; any other light's range (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/realtimegi `lights-dilatedrange`).</summary>
        public float dilatedRange => m_Type switch
        {
            LightType.Rectangle => m_Range + 0.5f * Mathf.Sqrt(m_AreaSize.x * m_AreaSize.x + m_AreaSize.y * m_AreaSize.y),
            LightType.Disc => m_Range + 0.5f * m_AreaSize.x,
            _ => m_Range,
        };
        public float spotAngle { get => m_SpotAngle; set => m_SpotAngle = value; }
        public float innerSpotAngle { get => m_InnerSpotAngle; set => m_InnerSpotAngle = value; }
        public int cullingMask { get => m_CullingMask; set => m_CullingMask = value; }
        public int renderingLayerMask { get => m_RenderingLayerMask; set => m_RenderingLayerMask = value; }
        public LightShadows shadows { get => m_Shadows; set => m_Shadows = value; }
        public float shadowStrength { get => m_ShadowStrength; set => m_ShadowStrength = value; }
        public float shadowBias { get => m_ShadowBias; set => m_ShadowBias = value; }
        public float shadowNormalBias { get => m_ShadowNormalBias; set => m_ShadowNormalBias = value; }
        public float shadowNearPlane { get => m_ShadowNearPlane; set => m_ShadowNearPlane = value; }
        public LightRenderMode renderMode { get => m_RenderMode; set => m_RenderMode = value; }
        public float colorTemperature { get => m_ColorTemperature; set => m_ColorTemperature = value; }
        public bool useColorTemperature { get => m_UseColorTemperature; set => m_UseColorTemperature = value; }
        public Texture cookie { get => m_Cookie; set => m_Cookie = value; }
        public float cookieSize { get => m_CookieSize; set => m_CookieSize = value; }
        public LightmapBakeType lightmapBakeType { get => m_Lightmapping; set => m_Lightmapping = value; }
        public LightShadowCasterMode lightShadowCasterMode { get => m_LightShadowCasterMode; set => m_LightShadowCasterMode = value; }
        public Vector2 areaSize { get => m_AreaSize; set => m_AreaSize = value; }
        public Vector4 boundingSphereOverride { get => m_BoundingSphereOverride; set => m_BoundingSphereOverride = value; }
        public bool useBoundingSphereOverride { get => m_UseBoundingSphereOverride; set => m_UseBoundingSphereOverride = value; }
        public bool useViewFrustumForShadowCasterCull { get => m_UseViewFrustumForShadowCasterCull; set => m_UseViewFrustumForShadowCasterCull = value; }
        public bool forceVisible { get => m_ForceVisible; set => m_ForceVisible = value; }
        public float shadowRadius { get => m_ShadowRadius; set => m_ShadowRadius = value; }
        public float shadowAngle { get => m_ShadowAngle; set => m_ShadowAngle = value; }
        public LightShadowResolution shadowResolution { get => m_ShadowResolution; set => m_ShadowResolution = value; }
        public int shadowCustomResolution { get => m_ShadowCustomResolution; set => m_ShadowCustomResolution = value; }
        public Matrix4x4 shadowMatrixOverride { get => m_ShadowMatrixOverride; set => m_ShadowMatrixOverride = value; }
        public bool useShadowMatrixOverride { get => m_UseShadowMatrixOverride; set => m_UseShadowMatrixOverride = value; }
        public Flare flare { get => m_Flare; set => m_Flare = value; }

        /// <summary>The light's halo (serialized only: no API sets it), drawn by <see cref="Halos"/>.</summary>
        internal bool m_DrawHalo;
        public LightBakingOutput bakingOutput { get => m_BakingOutput; set => m_BakingOutput = value; }

        /// <summary>Baked into lightmaps and probes alone: such a light does not light at run time.</summary>
        internal bool IsFullyBaked => m_BakingOutput.isBaked && m_BakingOutput.lightmapBakeType == LightmapBakeType.Baked;

        /// <summary>The light's rigid local-to-world matrix (position and rotation with unit scale;
        /// matches the Unity 6000.0.71f1 Editor, tests/projects/scaledlightmatrix).</summary>
        internal Matrix4x4 LocalToWorldNoScale
        {
            get
            {
                var t = transform;
                return Matrix4x4.TRS(t.position, t.rotation, Vector3.one);
            }
        }

        /// <summary>Inverse of <see cref="LocalToWorldNoScale"/>.</summary>
        internal Matrix4x4 WorldToLocalNoScale => LocalToWorldNoScale.inverseDoublePrecision;

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var o = (Light)source;
            lightUnit = o.lightUnit; luxAtDistance = o.luxAtDistance; enableSpotReflector = o.enableSpotReflector;
            m_Type = o.m_Type;
            m_Color = o.m_Color;
            m_Intensity = o.m_Intensity;
            m_BounceIntensity = o.m_BounceIntensity;
            m_Range = o.m_Range;
            m_SpotAngle = o.m_SpotAngle;
            m_InnerSpotAngle = o.m_InnerSpotAngle;
            m_CullingMask = o.m_CullingMask;
            m_RenderingLayerMask = o.m_RenderingLayerMask;
            m_Shadows = o.m_Shadows;
            m_ShadowStrength = o.m_ShadowStrength;
            m_ShadowBias = o.m_ShadowBias;
            m_ShadowNormalBias = o.m_ShadowNormalBias;
            m_ShadowNearPlane = o.m_ShadowNearPlane;
            m_RenderMode = o.m_RenderMode;
            m_ColorTemperature = o.m_ColorTemperature;
            m_UseColorTemperature = o.m_UseColorTemperature;
            m_Cookie = remap(o.m_Cookie) as Texture;
            m_CookieSize = o.m_CookieSize;
            m_Lightmapping = o.m_Lightmapping;
            m_LightShadowCasterMode = o.m_LightShadowCasterMode;
            m_AreaSize = o.m_AreaSize;
            m_BoundingSphereOverride = o.m_BoundingSphereOverride;
            m_UseBoundingSphereOverride = o.m_UseBoundingSphereOverride;
            m_UseViewFrustumForShadowCasterCull = o.m_UseViewFrustumForShadowCasterCull;
            m_ForceVisible = o.m_ForceVisible;
            m_ShadowRadius = o.m_ShadowRadius;
            m_ShadowAngle = o.m_ShadowAngle;
            m_ShadowResolution = o.m_ShadowResolution;
            m_ShadowCustomResolution = o.m_ShadowCustomResolution;
            m_ShadowMatrixOverride = o.m_ShadowMatrixOverride;
            m_UseShadowMatrixOverride = o.m_UseShadowMatrixOverride;
            m_Flare = remap(o.m_Flare) as Flare;
            m_DrawHalo = o.m_DrawHalo;
            m_BakingOutput = o.m_BakingOutput;
        }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_Type = (LightType)body.Int("m_Type", (int)LightType.Point);
            m_Color = body.Color("m_Color", m_Color);
            m_Intensity = body.Float("m_Intensity", 1f);
            m_BounceIntensity = body.Float("m_BounceIntensity", 1f);
            m_Range = body.Float("m_Range", 10f);
            m_SpotAngle = body.Float("m_SpotAngle", 30f);
            m_InnerSpotAngle = body.Float("m_InnerSpotAngle", m_InnerSpotAngle);
            m_CullingMask = (int)(body.Get("m_CullingMask")?.Long("m_Bits", -1) ?? -1);
            m_RenderingLayerMask = body.Int("m_RenderingLayerMask", 1);
            var shadows = body.Get("m_Shadows");
            if (shadows != null)
            {
                m_Shadows = (LightShadows)shadows.Int("m_Type");
                m_ShadowStrength = shadows.Float("m_Strength", 1f);
                m_ShadowBias = shadows.Float("m_Bias", 0.05f);
                m_ShadowNormalBias = shadows.Float("m_NormalBias", 0.4f);
                m_ShadowNearPlane = shadows.Float("m_NearPlane", 0.2f);
                m_ShadowResolution = (LightShadowResolution)shadows.Int("m_Resolution", -1);
                m_ShadowCustomResolution = shadows.Int("m_CustomResolution", -1);
                m_UseShadowMatrixOverride = shadows.Bool("m_UseCullingMatrixOverride");
                var m = shadows.Get("m_CullingMatrixOverride");
                if (m != null)
                    for (int r = 0; r < 4; r++)
                        for (int c = 0; c < 4; c++)
                            m_ShadowMatrixOverride[r, c] = m.Float($"e{r}{c}", r == c ? 1f : 0f);
            }
            m_Lightmapping = (LightmapBakeType)body.Int("m_Lightmapping", (int)LightmapBakeType.Realtime);
            m_LightShadowCasterMode = (LightShadowCasterMode)body.Int("m_LightShadowCasterMode");
            if (body.Get("m_AreaSize") != null) m_AreaSize = body.Vector2("m_AreaSize");
            m_BoundingSphereOverride = body.Vector4("m_BoundingSphereOverride");
            m_UseBoundingSphereOverride = body.Bool("m_UseBoundingSphereOverride");
            m_UseViewFrustumForShadowCasterCull = body.Bool("m_UseViewFrustumForShadowCasterCull", true);
            m_ForceVisible = body.Bool("m_ForceVisible");
            m_ShadowRadius = body.Float("m_ShadowRadius");
            m_ShadowAngle = body.Float("m_ShadowAngle");
            var flare = body.Ref("m_Flare");
            m_Flare = flare.IsNull ? null : resolver.Resolve(flare, typeof(Flare)) as Flare;
            m_DrawHalo = body.Bool("m_DrawHalo");
            m_RenderMode = (LightRenderMode)body.Int("m_RenderMode");
            m_ColorTemperature = body.Float("m_ColorTemperature", 6570f);
            m_UseColorTemperature = body.Bool("m_UseColorTemperature");
            var cookie = body.Ref("m_Cookie");
            m_Cookie = cookie.IsNull ? null : resolver.Resolve(cookie, typeof(Texture)) as Texture;
            m_CookieSize = body.Float("m_CookieSize", 10f);
            lightUnit = (LightUnit)body.Int("m_LightUnit", (int)lightUnit);
            luxAtDistance = body.Float("m_LuxAtDistance", luxAtDistance);
            enableSpotReflector = body.Bool("m_EnableSpotReflector", enableSpotReflector);
        }

        /// <summary>The fields <see cref="ReadSerialized"/> reads, as a scene's Light document has them.</summary>
        internal override void WriteSerialized(UnityYamlWriter.Writer w)
        {
            w.Bool("m_Enabled", m_Enabled);
            w.Int("m_Type", (int)m_Type);
            w.Color("m_Color", m_Color);
            w.Float("m_Intensity", m_Intensity);
            w.Float("m_Range", m_Range);
            w.Float("m_SpotAngle", m_SpotAngle);
            w.Float("m_InnerSpotAngle", m_InnerSpotAngle);
            w.Float("m_CookieSize", m_CookieSize);
            w.Key("m_Shadows", 1);
            w.Int("m_Type", (int)m_Shadows, 2);
            w.Int("m_Resolution", (int)m_ShadowResolution, 2);
            w.Int("m_CustomResolution", m_ShadowCustomResolution, 2);
            w.Float("m_Strength", m_ShadowStrength, 2);
            w.Float("m_Bias", m_ShadowBias, 2);
            w.Float("m_NormalBias", m_ShadowNormalBias, 2);
            w.Float("m_NearPlane", m_ShadowNearPlane, 2);
            w.Matrix("m_CullingMatrixOverride", m_ShadowMatrixOverride, 2);
            w.Bool("m_UseCullingMatrixOverride", m_UseShadowMatrixOverride, 2);
            w.Ref("m_Cookie", m_Cookie);
            w.Bool("m_DrawHalo", m_DrawHalo);
            w.Ref("m_Flare", m_Flare);
            w.Int("m_RenderMode", (int)m_RenderMode);
            w.Mask("m_CullingMask", m_CullingMask);
            w.Int("m_RenderingLayerMask", m_RenderingLayerMask);
            w.Int("m_Lightmapping", (int)m_Lightmapping);
            w.Int("m_LightShadowCasterMode", (int)m_LightShadowCasterMode);
            w.Vector2("m_AreaSize", m_AreaSize);
            w.Float("m_BounceIntensity", m_BounceIntensity);
            w.Float("m_ColorTemperature", m_ColorTemperature);
            w.Bool("m_UseColorTemperature", m_UseColorTemperature);
            w.Vector4("m_BoundingSphereOverride", m_BoundingSphereOverride);
            w.Bool("m_UseBoundingSphereOverride", m_UseBoundingSphereOverride);
            w.Bool("m_UseViewFrustumForShadowCasterCull", m_UseViewFrustumForShadowCasterCull);
            w.Bool("m_ForceVisible", m_ForceVisible);
            w.Float("m_ShadowRadius", m_ShadowRadius);
            w.Float("m_ShadowAngle", m_ShadowAngle);
            w.Int("m_LightUnit", (int)lightUnit);
            w.Float("m_LuxAtDistance", luxAtDistance);
            w.Bool("m_EnableSpotReflector", enableSpotReflector);
        }

        /// <summary>A scriptable pipeline's light color (VisibleLight.finalColor): color times
        /// intensity, in the project's color space.</summary>
        internal Color SrpFinalColor(bool linear) => ScaledColor(m_Intensity, linear);

        /// <summary>
        /// The light's color times <paramref name="scale"/>, as Unity 6000.0.71f1 computes a light's
        /// final color (tests/projects/lightcolor, a linear project). With
        /// GraphicsSettings.lightsUseLinearIntensity, each linear color channel times the color
        /// temperature's tint (when the light uses one) times the scale; without it, the color
        /// times the scale, converted to linear, and the color temperature is not applied.
        /// GraphicsSettings.lightsUseColorTemperature does not enter. Alpha is the color's alpha
        /// times the scale. A gamma project gets the linear-intensity color converted back to gamma.
        /// </summary>
        internal Color ScaledColor(float scale, bool linear)
        {
            var c = m_Color;
            Color result;
            if (UnityEngine.Rendering.GraphicsSettings.lightsUseLinearIntensity)
            {
                var tint = m_UseColorTemperature ? Mathf.CorrelatedColorTemperatureToRGB(m_ColorTemperature) : Color.white;
                result = new Color(
                    Mathf.GammaToLinearSpace(c.r) * tint.r * scale,
                    Mathf.GammaToLinearSpace(c.g) * tint.g * scale,
                    Mathf.GammaToLinearSpace(c.b) * tint.b * scale,
                    c.a * tint.a * scale);
                if (!linear) result = result.gamma;
            }
            else
            {
                result = new Color(c.r * scale, c.g * scale, c.b * scale, c.a * scale);
                if (linear) result = result.linear;
            }
            return result;
        }

        /// <summary>The color a light gives shaders (in the project's color space): its intensity
        /// multiplies the linear color when GraphicsSettings.lightsUseLinearIntensity is set (URP
        /// sets it), else the gamma color, converted after (measured in the built-in pipeline: an
        /// intensity of 1.5 lights as 1.5^2.2 in a linear project).</summary>
        internal Color FinalColor(bool linear) => SrpFinalColor(linear);
    }

    /// <summary>The scene's lighting environment (its RenderSettings document): ambient, fog,
    /// skybox and sun.</summary>
    public sealed partial class RenderSettings : Object
    {
        static bool s_Fog;
        static FogMode s_FogMode = FogMode.ExponentialSquared;
        static Color s_FogColor = new Color(0.5f, 0.5f, 0.5f, 1f);
        static float s_FogDensity = 0.01f;
        static float s_FogStart;
        static float s_FogEnd = 300f;
        static AmbientMode s_AmbientMode = AmbientMode.Skybox;
        static Color s_AmbientSky = new Color(0.212f, 0.227f, 0.259f, 1f);
        static Color s_AmbientEquator = new Color(0.114f, 0.125f, 0.133f, 1f);
        static Color s_AmbientGround = new Color(0.047f, 0.043f, 0.035f, 1f);
        static float s_AmbientIntensity = 1f;
        static Color s_SubtractiveShadowColor = new Color(0.42f, 0.478f, 0.627f, 1f);
        static Color s_IndirectSpecular;
        /// <summary>Whether the scene's RenderSettings serialize <c>m_IndirectSpecularColor</c> (scenes
        /// before serializedVersion 10 do; later ones do not). Presence, not value: black is a valid
        /// serialized color.</summary>
        static bool s_IndirectSpecularSerialized;
        static float s_ReflectionIntensity = 1f;
        static int s_ReflectionBounces = 1;
        static float s_HaloStrength = 0.5f;
        static float s_FlareStrength = 1f;
        static float s_FlareFadeSpeed = 3f;
        static Texture s_HaloTexture;
        static Material s_Skybox;
        static Light s_Sun;
        // The sun is resolved on first use: the scene's objects are not all built when the settings
        // are read.
        static (ObjectRef Ref, IReferenceResolver Resolver)? s_PendingSun;

        RenderSettings() { }

        static RenderSettings s_SettingsObject;

        /// <summary>The active scene's RenderSettings object singleton (measured on Unity
        /// 6000.0.71f1, tests/projects/editorhelpunsupported unsup.renderSettings.*:
        /// name = "RenderSettings", hideFlags = HideFlags.None, not persistent).</summary>
        internal static Object GetRenderSettings()
        {
            if (!Unbound.Runtime.Compat.EditorUnsupportedMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEngine.RenderSettings.GetRenderSettings");
                return null;
            }
            if (s_SettingsObject == null)
            {
                s_SettingsObject = new RenderSettings();
                s_SettingsObject.m_Name = "RenderSettings";
            }
            return s_SettingsObject;
        }

        /// <summary>A scene's RenderSettings: its document, and the values in effect while
        /// another scene was active (scripts may have changed them).</summary>
        sealed class SceneSettings
        {
            internal YNode Body;
            internal IReferenceResolver Resolver;
            internal object[] Saved;
            /// <summary>The DC term (linear) of the ambient probe of this scene's own baked lighting
            /// data (<c>m_BakedAmbientProbeInLinear</c>, a project LightingData asset), or null.</summary>
            internal Color? BakedSkyboxDC;
            /// <summary>The ambient probe and skybox reflection of this scene's lighting data, read
            /// while another scene's settings were in effect: they are the ones in effect once
            /// this scene's settings are.</summary>
            internal SphericalHarmonicsL2? BakedProbe;
            internal Cubemap BakedReflection;
            /// <summary>Whether this scene requested automatic skybox ambient probe / reflection
            /// cubemap derivation when loaded without lighting data (deferred until it becomes
            /// active and renders).</summary>
            internal bool PendingAutoSkyboxProbe;
            internal bool PendingAutoSkyboxReflection;
            /// <summary>Edit-mode baselines captured on load/first-activation (and refreshed on
            /// save for <see cref="BaselineSerialized"/>) so unmarked Edit-mode RenderSettings
            /// mutations prevent discarding edits on Play-mode scene reload.</summary>
            internal byte[] BaselineSerialized;
            internal byte[] BaselineExtra;
        }

        /// <summary>The scene whose RenderSettings are the ones in effect (null when they were read
        /// without a scene): only its own baked lighting data is a source for them.</summary>
        static SceneSettings s_SettingsOwner;

        static readonly System.Collections.Generic.Dictionary<SceneData, SceneSettings> s_SceneSettings = new System.Collections.Generic.Dictionary<SceneData, SceneSettings>();
        static SceneData s_SettingsScene;

        /// <summary>What a scene's RenderSettings object holds (everything Read sets).</summary>
        static readonly System.Reflection.FieldInfo[] s_StateFields = Array.ConvertAll(new[]
        {
            nameof(s_Fog), nameof(s_FogColor), nameof(s_FogMode), nameof(s_FogDensity), nameof(s_FogStart), nameof(s_FogEnd),
            nameof(s_AmbientSky), nameof(s_AmbientEquator), nameof(s_AmbientGround), nameof(s_AmbientIntensity), nameof(s_AmbientMode),
            nameof(s_CustomProbe), nameof(s_AmbientSkybox), nameof(s_BakedProbe), nameof(s_EnvironmentProbe), nameof(s_BakedReflection), nameof(s_SubtractiveShadowColor), nameof(s_IndirectSpecular), nameof(s_IndirectSpecularSerialized), nameof(s_ReflectionIntensity),
            nameof(s_ReflectionBounces), nameof(s_DefaultReflectionMode), nameof(s_DefaultReflectionResolution), nameof(s_CustomReflection),
            nameof(s_SerializedProbe), nameof(s_SerializedReflection), nameof(s_PendingAutoSkyboxProbe), nameof(s_PendingAutoSkyboxReflection), nameof(s_HaloStrength), nameof(s_FlareStrength),
            nameof(s_FlareFadeSpeed), nameof(s_HaloTexture), nameof(s_Skybox), nameof(s_Sun), nameof(s_PendingSun), nameof(s_SettingsOwner),
        }, n => typeof(RenderSettings).GetField(n, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic));

        /// <summary>A scene's RenderSettings document was loaded. Each scene keeps its own; the
        /// active scene's are the ones in effect (an additive scene's do not replace them).</summary>
        internal static void SceneLoaded(SceneData scene, YNode body, IReferenceResolver resolver)
        {
            if (scene == null)
            {
                Read(body, resolver);
                return;
            }
            s_SceneSettings[scene] = new SceneSettings { Body = body, Resolver = resolver };
            if (scene == SceneRegistry.Active || s_SettingsScene == scene) Use(scene);
        }

        /// <summary>The active scene changed: its RenderSettings take effect, those in effect
        /// are kept for the scene they belong to.</summary>
        internal static void ActiveSceneChanged(SceneData active)
        {
            if (active == null || active == s_SettingsScene || !s_SceneSettings.ContainsKey(active)) return;
            Use(active);
        }

        static void Use(SceneData scene)
        {
            if (s_SettingsScene != null && s_SettingsScene != scene && s_SceneSettings.TryGetValue(s_SettingsScene, out var current))
            {
                if (s_SettingsScene.IsLoaded)
                    current.Saved = Array.ConvertAll(s_StateFields, f => f.GetValue(null));
                else
                    s_SceneSettings.Remove(s_SettingsScene);
            }
            s_SettingsScene = scene;
            var next = s_SceneSettings[scene];
            if (next.Saved != null)
            {
                for (int i = 0; i < s_StateFields.Length; i++) s_StateFields[i].SetValue(null, next.Saved[i]);
                next.Saved = null;
                Halos.UseHaloTexture(s_HaloTexture);
            }
            else
            {
                Read(next.Body, next.Resolver);
                // With them, the environment of the scene's own lighting data (read by now for
                // a scene loaded beside the one whose settings were in effect).
                s_BakedProbe = next.BakedProbe;
                s_BakedReflection = next.BakedReflection;
                s_EnvironmentProbe = null;
                s_PendingAutoSkyboxProbe = next.PendingAutoSkyboxProbe && CanAutoBakeSkyboxProbe();
                s_PendingAutoSkyboxReflection = next.PendingAutoSkyboxReflection && CanAutoBakeSkyboxReflection();
                (next.BaselineSerialized, next.BaselineExtra) = SnapshotDigests();
            }
            s_SettingsOwner = next;
            foreach (var stale in new System.Collections.Generic.List<SceneData>(s_SceneSettings.Keys))
                if (stale != scene && !stale.IsLoaded && stale.LoadingState != UnityEngine.SceneManagement.Scene.LoadingState.Loading)
                    s_SceneSettings.Remove(stale);
            PruneUnreferencedAutoSkyboxReflections();
        }

        internal static void ClearDomainState()
        {
            if (s_SceneSettings.Count > 0)
            {
                System.Collections.Generic.List<SceneData> stale = null;
                foreach (var scene in s_SceneSettings.Keys)
                {
                    if (scene == null || !scene.IsLoaded || !SceneRegistry.Loaded.Contains(scene))
                        (stale ??= new System.Collections.Generic.List<SceneData>()).Add(scene);
                }
                if (stale != null)
                {
                    for (int i = 0; i < stale.Count; i++)
                        s_SceneSettings.Remove(stale[i]);
                }
            }
            if (s_SettingsScene != null && (!s_SettingsScene.IsLoaded || !SceneRegistry.Loaded.Contains(s_SettingsScene)))
            {
                s_SettingsScene = null;
                s_SettingsOwner = null;
                s_PendingSun = null;
                s_BakedReflection = null;
                s_SerializedReflection = null;
                s_PendingAutoSkyboxProbe = false;
                s_PendingAutoSkyboxReflection = false;
                s_AutoSkyboxProbeKey = null;
                s_AutoSkyboxReflectionKey = null;
                s_AutoSkyboxReflectionCached = null;
            }
            if (s_AutoSkyboxReflectionCached is not null && s_AutoSkyboxReflectionCached.m_Destroyed)
            {
                s_AutoSkyboxReflectionCached = null;
                s_AutoSkyboxReflectionKey = null;
            }
            PruneUnreferencedAutoSkyboxReflections();
            if (s_Sun is not null && s_Sun.m_Destroyed) s_Sun = null;
            if (s_Skybox is not null && s_Skybox.m_Destroyed) s_Skybox = null;
        }

        static int StateIndex(string name) => Array.FindIndex(s_StateFields, f => f.Name == name);
        static readonly int s_IdxFog = StateIndex(nameof(s_Fog));
        static readonly int s_IdxFogColor = StateIndex(nameof(s_FogColor));
        static readonly int s_IdxFogMode = StateIndex(nameof(s_FogMode));
        static readonly int s_IdxFogDensity = StateIndex(nameof(s_FogDensity));
        static readonly int s_IdxFogStart = StateIndex(nameof(s_FogStart));
        static readonly int s_IdxFogEnd = StateIndex(nameof(s_FogEnd));
        static readonly int s_IdxAmbientSky = StateIndex(nameof(s_AmbientSky));
        static readonly int s_IdxAmbientEquator = StateIndex(nameof(s_AmbientEquator));
        static readonly int s_IdxAmbientGround = StateIndex(nameof(s_AmbientGround));
        static readonly int s_IdxAmbientIntensity = StateIndex(nameof(s_AmbientIntensity));
        static readonly int s_IdxAmbientMode = StateIndex(nameof(s_AmbientMode));
        static readonly int s_IdxCustomProbe = StateIndex(nameof(s_CustomProbe));
        static readonly int s_IdxAmbientSkybox = StateIndex(nameof(s_AmbientSkybox));
        static readonly int s_IdxBakedProbe = StateIndex(nameof(s_BakedProbe));
        static readonly int s_IdxEnvironmentProbe = StateIndex(nameof(s_EnvironmentProbe));
        static readonly int s_IdxBakedReflection = StateIndex(nameof(s_BakedReflection));
        static readonly int s_IdxPendingAutoSkyboxProbe = StateIndex(nameof(s_PendingAutoSkyboxProbe));
        static readonly int s_IdxPendingAutoSkyboxReflection = StateIndex(nameof(s_PendingAutoSkyboxReflection));
        static readonly int s_IdxSubtractiveShadowColor = StateIndex(nameof(s_SubtractiveShadowColor));
        static readonly int s_IdxReflectionIntensity = StateIndex(nameof(s_ReflectionIntensity));
        static readonly int s_IdxReflectionBounces = StateIndex(nameof(s_ReflectionBounces));
        static readonly int s_IdxDefaultReflectionMode = StateIndex(nameof(s_DefaultReflectionMode));
        static readonly int s_IdxDefaultReflectionResolution = StateIndex(nameof(s_DefaultReflectionResolution));
        static readonly int s_IdxCustomReflection = StateIndex(nameof(s_CustomReflection));
        static readonly int s_IdxHaloStrength = StateIndex(nameof(s_HaloStrength));
        static readonly int s_IdxFlareStrength = StateIndex(nameof(s_FlareStrength));
        static readonly int s_IdxFlareFadeSpeed = StateIndex(nameof(s_FlareFadeSpeed));
        static readonly int s_IdxHaloTexture = StateIndex(nameof(s_HaloTexture));
        static readonly int s_IdxSkybox = StateIndex(nameof(s_Skybox));
        static readonly int s_IdxSun = StateIndex(nameof(s_Sun));
        static readonly int s_IdxPendingSun = StateIndex(nameof(s_PendingSun));

        static Light PeekNamedSun(Light sun, (ObjectRef Ref, IReferenceResolver Resolver)? pending)
        {
            if (pending is { } p)
            {
                if (p.Ref.IsNull) return null;
                if (p.Resolver is LoadedFile lf && (p.Ref.IsLocal || string.Equals(p.Ref.Guid, lf.Guid, StringComparison.OrdinalIgnoreCase)))
                    return lf.Objects.TryGetValue(p.Ref.FileId, out var obj) && obj is Light l && !l.m_Destroyed ? l : null;
                return null;
            }
            return sun != null && !sun.m_Destroyed ? sun : null;
        }

        struct Digest128
        {
            ulong m_A;
            ulong m_B;

            internal static Digest128 Create() => new Digest128 { m_A = 14695981039346656037UL, m_B = 0x9e3779b97f4a7c15UL };

            internal void FeedInt(int v)
            {
                ulong u = unchecked((uint)v);
                m_A = (m_A ^ u) * 1099511628211UL;
                m_B = (m_B ^ (u + 0x9e3779b97f4a7c15UL + (m_A << 6) + (m_A >> 2))) * 0x100000001b3UL;
            }

            internal void FeedFloat(float v) => FeedInt(BitConverter.SingleToInt32Bits(v));

            internal void FeedColor(Color c)
            {
                FeedFloat(c.r); FeedFloat(c.g); FeedFloat(c.b); FeedFloat(c.a);
            }

            internal void FeedObj(Object o)
            {
                if (o is null) { FeedInt(0); return; }
                FeedInt(o.m_Destroyed ? 1 : 2);
                FeedInt(o.m_InstanceID);
            }

            internal byte[] Finish()
            {
                var bytes = new byte[16];
                BitConverter.TryWriteBytes(bytes.AsSpan(0, 8), m_A);
                BitConverter.TryWriteBytes(bytes.AsSpan(8, 8), m_B);
                return bytes;
            }
        }

        static bool DigestsEqual(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);

        static (byte[] Serialized, byte[] Extra) SnapshotDigests(object[] saved = null)
        {
            bool fog = saved != null ? (bool)saved[s_IdxFog] : s_Fog;
            Color fogColor = saved != null ? (Color)saved[s_IdxFogColor] : s_FogColor;
            FogMode fogMode = saved != null ? (FogMode)saved[s_IdxFogMode] : s_FogMode;
            float fogDensity = saved != null ? (float)saved[s_IdxFogDensity] : s_FogDensity;
            float fogStart = saved != null ? (float)saved[s_IdxFogStart] : s_FogStart;
            float fogEnd = saved != null ? (float)saved[s_IdxFogEnd] : s_FogEnd;
            Color ambientSky = saved != null ? (Color)saved[s_IdxAmbientSky] : s_AmbientSky;
            Color ambientEquator = saved != null ? (Color)saved[s_IdxAmbientEquator] : s_AmbientEquator;
            Color ambientGround = saved != null ? (Color)saved[s_IdxAmbientGround] : s_AmbientGround;
            float ambientIntensity = saved != null ? (float)saved[s_IdxAmbientIntensity] : s_AmbientIntensity;
            AmbientMode ambientMode = saved != null ? (AmbientMode)saved[s_IdxAmbientMode] : s_AmbientMode;
            Color subtractive = saved != null ? (Color)saved[s_IdxSubtractiveShadowColor] : s_SubtractiveShadowColor;
            Material skybox = saved != null ? (Material)saved[s_IdxSkybox] : s_Skybox;
            float haloStrength = saved != null ? (float)saved[s_IdxHaloStrength] : s_HaloStrength;
            float flareStrength = saved != null ? (float)saved[s_IdxFlareStrength] : s_FlareStrength;
            float flareFadeSpeed = saved != null ? (float)saved[s_IdxFlareFadeSpeed] : s_FlareFadeSpeed;
            Texture haloTexture = saved != null ? (Texture)saved[s_IdxHaloTexture] : s_HaloTexture;
            DefaultReflectionMode defReflMode = saved != null ? (DefaultReflectionMode)saved[s_IdxDefaultReflectionMode] : s_DefaultReflectionMode;
            int defReflRes = saved != null ? (int)saved[s_IdxDefaultReflectionResolution] : s_DefaultReflectionResolution;
            int reflBounces = saved != null ? (int)saved[s_IdxReflectionBounces] : s_ReflectionBounces;
            float reflIntensity = saved != null ? (float)saved[s_IdxReflectionIntensity] : s_ReflectionIntensity;
            Texture customRefl = saved != null ? (Texture)saved[s_IdxCustomReflection] : s_CustomReflection;

            var ser = Digest128.Create();
            ser.FeedInt(fog ? 1 : 0);
            ser.FeedColor(fogColor);
            ser.FeedInt((int)fogMode);
            ser.FeedFloat(fogDensity);
            ser.FeedFloat(fogStart);
            ser.FeedFloat(fogEnd);
            ser.FeedColor(ambientSky);
            ser.FeedColor(ambientEquator);
            ser.FeedColor(ambientGround);
            ser.FeedFloat(ambientIntensity);
            ser.FeedInt((int)ambientMode);
            ser.FeedColor(subtractive);
            ser.FeedObj(skybox);
            ser.FeedFloat(haloStrength);
            ser.FeedFloat(flareStrength);
            ser.FeedFloat(flareFadeSpeed);
            ser.FeedObj(haloTexture);
            ser.FeedInt((int)defReflMode);
            ser.FeedInt(defReflRes);
            ser.FeedInt(reflBounces);
            ser.FeedFloat(reflIntensity);
            ser.FeedObj(customRefl);

            var customProbe = saved != null ? (SphericalHarmonicsL2?)saved[s_IdxCustomProbe] : s_CustomProbe;
            var envProbe = saved != null ? (SphericalHarmonicsL2?)saved[s_IdxEnvironmentProbe] : s_EnvironmentProbe;
            bool ambientSkybox = saved != null ? (bool)saved[s_IdxAmbientSkybox] : s_AmbientSkybox;
            var sun = PeekNamedSun(
                saved != null ? (Light)saved[s_IdxSun] : s_Sun,
                saved != null ? ((ObjectRef, IReferenceResolver)?)saved[s_IdxPendingSun] : s_PendingSun);
            ser.FeedObj(sun);

            var extra = Digest128.Create();
            extra.FeedInt(customProbe.HasValue ? 1 : 0);
            if (customProbe is { } sh)
                for (int k = 0; k < SphericalHarmonicsL2.CoefficientCount; k++) extra.FeedFloat(sh[k / 9, k % 9]);
            extra.FeedInt(envProbe.HasValue ? 1 : 0);
            if (envProbe is { } esh)
                for (int k = 0; k < SphericalHarmonicsL2.CoefficientCount; k++) extra.FeedFloat(esh[k / 9, k % 9]);
            extra.FeedInt(ambientSkybox != (skybox != null) ? 1 : 0);

            return (ser.Finish(), extra.Finish());
        }

        /// <summary>The settings in effect when a scene without RenderSettings of its own (loaded
        /// from a file without the document, or made in Unbound) was loaded or last saved: a save
        /// writes a RenderSettings document for it, which a reload would put in effect.</summary>
        sealed class Baseline
        {
            internal byte[] Serialized, Extra;
        }

        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SceneData, Baseline> s_UnownedBaselines =
            new System.Runtime.CompilerServices.ConditionalWeakTable<SceneData, Baseline>();

        static void RecordUnowned(SceneData scene)
        {
            var (serialized, extra) = SnapshotDigests();
            s_UnownedBaselines.AddOrUpdate(scene, new Baseline { Serialized = serialized, Extra = extra });
        }

        internal static void RefreshBaseline(SceneData scene)
        {
            if (scene == null) return;
            if (!s_SceneSettings.TryGetValue(scene, out var entry)) { RecordUnowned(scene); return; }
            if (s_SettingsScene == scene) (entry.BaselineSerialized, entry.BaselineExtra) = SnapshotDigests();
            else if (entry.Saved != null) (entry.BaselineSerialized, entry.BaselineExtra) = SnapshotDigests(entry.Saved);
        }

        internal static void MarkSaved(SceneData scene)
        {
            if (scene == null) return;
            // Only a scene whose own RenderSettings are in effect has them overlaid onto the saved
            // file (SceneFiles.Settings); an unowned scene's baseline stays as captured at load/new
            // so pre-save RenderSettings edits are not discarded on reload.
            if (s_SceneSettings.TryGetValue(scene, out var entry) && s_SettingsScene == scene)
                entry.BaselineSerialized = SnapshotDigests().Serialized;
        }

        /// <summary>Whether the scene has no RenderSettings of its own and those in effect changed
        /// since it was loaded or saved (or it never was): a reload reading a RenderSettings
        /// document of its file would replace them, edits included.</summary>
        internal static bool UnownedChanged(SceneData scene)
        {
            if (scene == null || s_SceneSettings.ContainsKey(scene)) return false;
            if (!s_UnownedBaselines.TryGetValue(scene, out var baseline)) return true;
            var (serialized, extra) = SnapshotDigests();
            return !DigestsEqual(baseline.Serialized, serialized)
                || !DigestsEqual(baseline.Extra, extra);
        }

        static bool FloatBitEqual(float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

        static bool ColorBitEqual(Color a, Color b) =>
            FloatBitEqual(a.r, b.r) && FloatBitEqual(a.g, b.g) && FloatBitEqual(a.b, b.b) && FloatBitEqual(a.a, b.a);

        static bool ObjectMatchesDocRef(Object current, ObjectRef docRef, bool allowUnloadedBuiltinSkybox = false)
        {
            bool hasCurrent = current != null && !current.m_Destroyed;
            if (docRef.IsNull) return !hasCurrent;
            if (!hasCurrent)
                return allowUnloadedBuiltinSkybox && !Native.IsReady
                    && docRef.FileId == 10304
                    && string.Equals(docRef.Guid, "0000000000000000f000000000000000", StringComparison.OrdinalIgnoreCase);
            return EditorHooks.Current.TryGetGUIDAndLocalFileIdentifier(current, out var guid, out long fileId)
                && fileId == docRef.FileId
                && string.Equals(guid, docRef.Guid, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Whether reloading an unowned scene whose file now carries a RenderSettings
        /// document <paramref name="docBody"/> would overwrite the currently in-effect settings.
        /// Non-active scenes do not take effect on load, and owned scenes are tracked by
        /// <see cref="IsModified"/>.</summary>
        internal static bool WouldChangeInEffect(SceneData scene, YNode docBody)
        {
            if (scene == null || docBody == null || s_SceneSettings.ContainsKey(scene)) return false;
            if (scene != SceneRegistry.Active) return false;
            if (UnownedChanged(scene)) return true;
            if (s_CustomProbe.HasValue || s_EnvironmentProbe.HasValue || s_SerializedProbe.HasValue || s_BakedProbe.HasValue) return true;
            if ((s_SerializedReflection != null && !s_SerializedReflection.m_Destroyed)
                || (s_BakedReflection != null && !s_BakedReflection.m_Destroyed)) return true;
            if (s_IndirectSpecularSerialized != (docBody.Get("m_IndirectSpecularColor") != null)
                || !ColorBitEqual(s_IndirectSpecular, docBody.Color("m_IndirectSpecularColor", default))) return true;
            if (s_AmbientSkybox != (s_Skybox != null)) return true;
            if (PeekNamedSun(s_Sun, s_PendingSun) != null || !docBody.Ref("m_Sun").IsNull) return true;
            if (docBody.Get("m_AmbientProbe")?.Get("sh[ 0]") != null || !docBody.Ref("m_GeneratedSkyboxReflection").IsNull) return true;
            if (s_Fog != docBody.Bool("m_Fog")) return true;
            if (!ColorBitEqual(s_FogColor, docBody.Color("m_FogColor", s_FogColor))) return true;
            if (s_FogMode != (FogMode)docBody.Int("m_FogMode", 3)) return true;
            if (!FloatBitEqual(s_FogDensity, docBody.Float("m_FogDensity", 0.01f))) return true;
            if (!FloatBitEqual(s_FogStart, docBody.Float("m_LinearFogStart"))) return true;
            if (!FloatBitEqual(s_FogEnd, docBody.Float("m_LinearFogEnd", 300f))) return true;
            if (!ColorBitEqual(s_AmbientSky, docBody.Color("m_AmbientSkyColor", s_AmbientSky))) return true;
            if (!ColorBitEqual(s_AmbientEquator, docBody.Color("m_AmbientEquatorColor", s_AmbientEquator))) return true;
            if (!ColorBitEqual(s_AmbientGround, docBody.Color("m_AmbientGroundColor", s_AmbientGround))) return true;
            if (!FloatBitEqual(s_AmbientIntensity, docBody.Float("m_AmbientIntensity", 1f))) return true;
            if (s_AmbientMode != (AmbientMode)docBody.Int("m_AmbientMode")) return true;
            if (!ColorBitEqual(s_SubtractiveShadowColor, docBody.Color("m_SubtractiveShadowColor", s_SubtractiveShadowColor))) return true;
            if (!FloatBitEqual(s_ReflectionIntensity, docBody.Float("m_ReflectionIntensity", 1f))) return true;
            if (s_ReflectionBounces != docBody.Int("m_ReflectionBounces", 1)) return true;
            if (s_DefaultReflectionMode != (DefaultReflectionMode)docBody.Int("m_DefaultReflectionMode")) return true;
            if (s_DefaultReflectionResolution != docBody.Int("m_DefaultReflectionResolution", 128)) return true;
            if (!FloatBitEqual(s_HaloStrength, docBody.Float("m_HaloStrength", 0.5f))) return true;
            if (!FloatBitEqual(s_FlareStrength, docBody.Float("m_FlareStrength", 1f))) return true;
            if (!FloatBitEqual(s_FlareFadeSpeed, docBody.Float("m_FlareFadeSpeed", 3f))) return true;
            if (!ObjectMatchesDocRef(s_Skybox, docBody.Ref("m_SkyboxMaterial"), allowUnloadedBuiltinSkybox: true)) return true;
            if (!ObjectMatchesDocRef(s_HaloTexture, docBody.Ref("m_HaloTexture"))) return true;
            if (!ObjectMatchesDocRef(s_CustomReflection, docBody.Ref("m_CustomReflection"))) return true;
            return false;
        }

        internal static bool IsModified(SceneData scene)
        {
            if (scene == null || !s_SceneSettings.TryGetValue(scene, out var entry)) return false;
            if (entry.BaselineSerialized == null) return false;
            (byte[] ser, byte[] extra) current;
            if (s_SettingsScene == scene) current = SnapshotDigests();
            else if (entry.Saved != null) current = SnapshotDigests(entry.Saved);
            else return false;
            return !DigestsEqual(entry.BaselineSerialized, current.ser)
                || !DigestsEqual(entry.BaselineExtra, current.extra);
        }

        /// <summary>Whether the settings in effect are the scene's (its RenderSettings document then
        /// holds them as they are now).</summary>
        internal static bool InEffectFor(SceneData scene) => scene != null && s_SettingsScene == scene;

        /// <summary>Ensures the active scene owns the current RenderSettings state so edits made
        /// to a newly created scene (not loaded from disk) are written when the scene saves.</summary>
        internal static void BindToScene(SceneData scene)
        {
            if (scene == null) return;
            if (s_SettingsScene == scene && s_SceneSettings.ContainsKey(scene)) return;
            if (s_SceneSettings.ContainsKey(scene))
            {
                Use(scene);
                return;
            }
            bool switchingFromOther = s_SettingsScene != null && s_SettingsScene != scene;
            if (switchingFromOther && s_SceneSettings.TryGetValue(s_SettingsScene, out var prev))
            {
                if (s_SettingsScene.IsLoaded)
                    prev.Saved = Array.ConvertAll(s_StateFields, f => f.GetValue(null));
                else
                    s_SceneSettings.Remove(s_SettingsScene);
            }
            if (switchingFromOther)
            {
                // Avoid leaking scene-specific Light/baked environment references from a prior scene
                // into a newly created unowned scene.
                s_Sun = null;
                s_PendingSun = null;
                s_BakedProbe = null;
                s_BakedReflection = null;
                s_EnvironmentProbe = null;
                s_CustomProbe = null;
                s_SerializedProbe = null;
                s_SerializedReflection = null;
                s_PendingAutoSkyboxProbe = false;
                s_PendingAutoSkyboxReflection = false;
                PruneUnreferencedAutoSkyboxReflections();
            }
            var entry = new SceneSettings();
            if (!switchingFromOther && s_UnownedBaselines.TryGetValue(scene, out var baseline))
            {
                entry.BaselineSerialized = baseline.Serialized;
                entry.BaselineExtra = baseline.Extra;
            }
            else
            {
                (entry.BaselineSerialized, entry.BaselineExtra) = SnapshotDigests();
            }
            s_UnownedBaselines.Remove(scene);
            s_SceneSettings[scene] = entry;
            s_SettingsScene = scene;
            s_SettingsOwner = entry;
        }

        /// <summary>The fields of a scene's RenderSettings document <see cref="Read"/> reads back,
        /// from the settings in effect (the spot cookie, the indirect specular color and the baked
        /// environment keep the file's).</summary>
        internal static void WriteSerialized(UnityYamlWriter.Writer w)
        {
            w.Bool("m_Fog", s_Fog);
            w.Color("m_FogColor", s_FogColor);
            w.Int("m_FogMode", (int)s_FogMode);
            w.Float("m_FogDensity", s_FogDensity);
            w.Float("m_LinearFogStart", s_FogStart);
            w.Float("m_LinearFogEnd", s_FogEnd);
            w.Color("m_AmbientSkyColor", s_AmbientSky);
            w.Color("m_AmbientEquatorColor", s_AmbientEquator);
            w.Color("m_AmbientGroundColor", s_AmbientGround);
            w.Float("m_AmbientIntensity", s_AmbientIntensity);
            w.Int("m_AmbientMode", (int)s_AmbientMode);
            w.Color("m_SubtractiveShadowColor", s_SubtractiveShadowColor);
            w.Ref("m_SkyboxMaterial", s_Skybox);
            w.Float("m_HaloStrength", s_HaloStrength);
            w.Float("m_FlareStrength", s_FlareStrength);
            w.Float("m_FlareFadeSpeed", s_FlareFadeSpeed);
            w.Ref("m_HaloTexture", s_HaloTexture);
            w.Int("m_DefaultReflectionMode", (int)s_DefaultReflectionMode);
            w.Int("m_DefaultReflectionResolution", s_DefaultReflectionResolution);
            w.Int("m_ReflectionBounces", s_ReflectionBounces);
            w.Float("m_ReflectionIntensity", s_ReflectionIntensity);
            w.Ref("m_CustomReflection", s_CustomReflection);
            w.Ref("m_Sun", NamedSun);
        }

        /// <summary>Reads a scene's RenderSettings document.</summary>
        internal static void Read(YNode b, IReferenceResolver resolver)
        {
            s_Fog = b.Bool("m_Fog");
            s_FogColor = b.Color("m_FogColor", s_FogColor);
            s_FogMode = (FogMode)b.Int("m_FogMode", 3);
            s_FogDensity = b.Float("m_FogDensity", 0.01f);
            s_FogStart = b.Float("m_LinearFogStart");
            s_FogEnd = b.Float("m_LinearFogEnd", 300f);
            s_AmbientSky = b.Color("m_AmbientSkyColor", s_AmbientSky);
            s_AmbientEquator = b.Color("m_AmbientEquatorColor", s_AmbientEquator);
            s_AmbientGround = b.Color("m_AmbientGroundColor", s_AmbientGround);
            s_AmbientIntensity = b.Float("m_AmbientIntensity", 1f);
            s_AmbientMode = (AmbientMode)b.Int("m_AmbientMode");
            s_CustomProbe = null;
            s_PendingAutoSkyboxProbe = false;
            s_PendingAutoSkyboxReflection = false;
            s_SubtractiveShadowColor = b.Color("m_SubtractiveShadowColor", s_SubtractiveShadowColor);
            s_IndirectSpecular = b.Color("m_IndirectSpecularColor", default);
            s_IndirectSpecularSerialized = b.Get("m_IndirectSpecularColor") != null;
            s_SettingsOwner = null;
            s_ReflectionIntensity = b.Float("m_ReflectionIntensity", 1f);
            s_ReflectionBounces = b.Int("m_ReflectionBounces", 1);
            s_DefaultReflectionMode = (DefaultReflectionMode)b.Int("m_DefaultReflectionMode");
            s_DefaultReflectionResolution = b.Int("m_DefaultReflectionResolution", 128);
            var custom = b.Ref("m_CustomReflection");
            s_CustomReflection = custom.IsNull ? null : resolver.Resolve(custom, typeof(Texture)) as Texture;
            // A built scene's ambient probe and skybox reflection (player data: no lighting data asset).
            s_SerializedProbe = null;
            var probe = b.Get("m_AmbientProbe");
            // Literal key patterns (the names SphericalHarmonicsL2.SerializedNames holds): the field
            // coverage analysis derives a reader's fields only from literal or interpolated keys
            // (tests/projects/classids).
            if (probe != null && probe.Get("sh[ 0]") != null)
            {
                var sh = new SphericalHarmonicsL2();
                for (int k = 0; k < SphericalHarmonicsL2.CoefficientCount; k++) sh.SetCoefficient(k, probe.Float($"sh[{k,2}]"));
                s_SerializedProbe = sh;
            }
            var generated = b.Ref("m_GeneratedSkyboxReflection");
            s_SerializedReflection = generated.IsNull ? null : resolver.Resolve(generated, typeof(Cubemap)) as Cubemap;
            s_HaloStrength = b.Float("m_HaloStrength", 0.5f);
            s_FlareStrength = b.Float("m_FlareStrength", 1f);
            s_FlareFadeSpeed = b.Float("m_FlareFadeSpeed", 3f);
            var halo = b.Ref("m_HaloTexture");
            s_HaloTexture = halo.IsNull ? null : resolver.Resolve(halo, typeof(Texture)) as Texture;
            Halos.UseHaloTexture(s_HaloTexture);
            var skybox = b.Ref("m_SkyboxMaterial");
            s_Skybox = skybox.IsNull ? null : resolver.Resolve(skybox, typeof(Material)) as Material;
            s_AmbientSkybox = s_Skybox != null;
            s_Sun = null;
            var sun = b.Ref("m_Sun");
            s_PendingSun = sun.IsNull ? null : (sun, resolver);
        }

        public static bool fog { get => s_Fog; set => s_Fog = value; }
        public static float fogStartDistance { get => s_FogStart; set => s_FogStart = value; }
        public static float fogEndDistance { get => s_FogEnd; set => s_FogEnd = value; }
        public static FogMode fogMode { get => s_FogMode; set => s_FogMode = value; }
        public static Color fogColor { get => s_FogColor; set => s_FogColor = value; }
        public static float fogDensity { get => s_FogDensity; set => s_FogDensity = value; }
        public static AmbientMode ambientMode { get => s_AmbientMode; set { s_AmbientMode = value; AmbientChanged(); } }
        public static Color ambientSkyColor { get => s_AmbientSky; set { s_AmbientSky = value; AmbientChanged(); } }
        public static Color ambientEquatorColor { get => s_AmbientEquator; set { s_AmbientEquator = value; AmbientChanged(); } }
        public static Color ambientGroundColor { get => s_AmbientGround; set { s_AmbientGround = value; AmbientChanged(); } }
        public static float ambientIntensity { get => s_AmbientIntensity; set { s_AmbientIntensity = value; AmbientChanged(); } }
        public static Color ambientLight { get => s_AmbientSky; set { s_AmbientSky = value; AmbientChanged(); } }

        /// <summary>The probe a script gave (<see cref="ambientProbe"/>'s setter): the stored
        /// ambient probe until DynamicGI.UpdateEnvironment derives the sky's or a scene's
        /// RenderSettings take effect.</summary>
        internal static SphericalHarmonicsL2? s_CustomProbe;
        /// <summary>Whether a skybox material was assigned when an ambient input last changed:
        /// the Editor makes the ambient probe again then, not when RenderSettings.skybox alone
        /// is assigned (measured: tests/projects/realtimegi room-sky-none, end-skybox-material).</summary>
        static bool s_AmbientSkybox;

        /// <summary>An ambient input changed (a mode, color, the intensity, a probe given, the
        /// environment updated).</summary>
        internal static void AmbientChanged() => s_AmbientSkybox = s_Skybox != null;

        /// <summary>The sky's probe DynamicGI.UpdateEnvironment derived: the stored ambient probe
        /// from now on.</summary>
        internal static void SetEnvironmentProbe(SphericalHarmonicsL2 probe)
        {
            s_EnvironmentProbe = probe;
            s_CustomProbe = null;
            s_PendingAutoSkyboxProbe = false;
        }

        /// <summary>What the stored ambient probe, kept at ambient intensity 1, is scaled by in the
        /// skybox mode: the intensity taken as a gamma value (measured: in a linear project
        /// for the sky's probe, tests/projects/realtimegi room-sky-only-intensity, then 0.5 and 1
        /// without DynamicGI.UpdateEnvironment, and for a probe a script gave,
        /// end-skybox-intensity; in a gamma project for the lighting data's probe, 0.18, 0.36 and
        /// 2).</summary>
        static float SkyboxProbeScale => Mathf.GammaToLinearSpace(s_AmbientIntensity);

        internal static Cubemap s_BakedReflection;
        internal static readonly System.Collections.Generic.Dictionary<(string, long), Cubemap> s_Cubemaps = new System.Collections.Generic.Dictionary<(string, long), Cubemap>();
        static DefaultReflectionMode s_DefaultReflectionMode;
        static Texture s_CustomReflection;
        static int s_DefaultReflectionResolution = 128;

        public static DefaultReflectionMode defaultReflectionMode { get => s_DefaultReflectionMode; set => s_DefaultReflectionMode = value; }
        public static int defaultReflectionResolution { get => s_DefaultReflectionResolution; set => s_DefaultReflectionResolution = value; }
        public static Texture customReflectionTexture { get => s_CustomReflection; set => s_CustomReflection = value; }

        /// <summary>The skybox's reflection (from the scene's lighting data or automatic skybox
        /// reflection generation).</summary>
        internal static Cubemap defaultReflection
        {
            get
            {
                if (s_PendingAutoSkyboxReflection && !FrameBuilder.InDrawingFrame && !DynamicGI.InSkyRender)
                    ResolvePendingAutoSkyboxReflection();
                return s_BakedReflection != null && !s_BakedReflection.m_Destroyed ? s_BakedReflection : null;
            }
        }

        /// <summary>The reflection objects without a probe reflect: the custom cubemap, else the
        /// skybox's (the active scene's lighting data's or automatic skybox reflection), else
        /// (lighting data made without a sky, or no lighting data) a black cube, as in the Unity
        /// 6000.0.71f1 Editor (tests/projects/realtimegi end-reflection, nodata*-reflection).</summary>
        internal static Texture DefaultReflectionTexture
        {
            get
            {
                if (s_DefaultReflectionMode == DefaultReflectionMode.Custom)
                    return s_CustomReflection != null && !s_CustomReflection.m_Destroyed
                        ? s_CustomReflection
                        : (Texture)ReflectionProbe.Black;
                if (s_PendingAutoSkyboxReflection && !FrameBuilder.InDrawingFrame && !DynamicGI.InSkyRender)
                    ResolvePendingAutoSkyboxReflection();
                var baked = s_BakedReflection != null && !s_BakedReflection.m_Destroyed ? s_BakedReflection : null;
                var serialized = s_SerializedReflection != null && !s_SerializedReflection.m_Destroyed ? s_SerializedReflection : null;
                return baked ?? serialized ?? (Texture)ReflectionProbe.Black;
            }
        }
        /// <summary>The scene's lighting data's ambient probe (baked, or the built-in data's for
        /// the default skybox).</summary>
        internal static SphericalHarmonicsL2? s_BakedProbe;
        /// <summary>The ambient probe DynamicGI.UpdateEnvironment derived from the skybox, at
        /// ambient intensity 1 (until the next scene's lighting data).</summary>
        internal static SphericalHarmonicsL2? s_EnvironmentProbe;
        /// <summary>A built scene's own ambient probe and skybox reflection (an AssetBundle's scene).</summary>
        internal static SphericalHarmonicsL2? s_SerializedProbe;
        internal static Cubemap s_SerializedReflection;
        /// <summary>Whether the active scene requested automatic skybox ambient probe / reflection
        /// cubemap generation (deferred until the first render or read once the graphics device is
        /// ready).</summary>
        internal static bool s_PendingAutoSkyboxProbe;
        internal static bool s_PendingAutoSkyboxReflection;
        static (int SkyId, int SkyVersion, ColorSpace ColorSpace, bool HasSun, int SunX, int SunY, int SunZ, int SunR, int SunG, int SunB, int SunI)? s_AutoSkyboxProbeKey;
        static SphericalHarmonicsL2 s_AutoSkyboxProbeCached;
        static (int SkyId, int SkyVersion, int Resolution, ColorSpace ColorSpace, bool HasSun, int SunX, int SunY, int SunZ, int SunR, int SunG, int SunB, int SunI)? s_AutoSkyboxReflectionKey;
        static Cubemap s_AutoSkyboxReflectionCached;
        static readonly System.Collections.Generic.HashSet<Cubemap> s_OwnedAutoSkyboxReflections = new System.Collections.Generic.HashSet<Cubemap>();
        internal static Func<int, bool, Cubemap> s_BakeAutoSkyboxReflectionForTests;

        internal static bool HasPendingAutoSkyboxProbe => s_PendingAutoSkyboxProbe;
        internal static bool HasPendingAutoSkyboxReflection => s_PendingAutoSkyboxReflection;

        internal static void ScheduleAutoSkyboxProbe(LoadedFile file)
        {
            var owner = SettingsOf(file);
            if (owner == null || owner == s_SettingsOwner)
            {
                if (CanAutoBakeSkyboxProbe()) s_PendingAutoSkyboxProbe = true;
                if (CanAutoBakeSkyboxReflection()) s_PendingAutoSkyboxReflection = true;
            }
            else
            {
                owner.PendingAutoSkyboxProbe = true;
                owner.PendingAutoSkyboxReflection = true;
            }
        }

        static bool CanAutoBakeSkyboxProbe() =>
            s_AmbientMode == AmbientMode.Skybox
            && s_AmbientSkybox
            && s_Skybox != null
            && !s_Skybox.m_Destroyed
            && !s_BakedProbe.HasValue
            && !s_SerializedProbe.HasValue
            && !s_EnvironmentProbe.HasValue
            && !s_CustomProbe.HasValue
            && SupportedRenderingFeatures.active.ambientProbeBaking;

        static bool CanAutoBakeSkyboxReflection() =>
            s_DefaultReflectionMode == DefaultReflectionMode.Skybox
            && s_Skybox != null
            && !s_Skybox.m_Destroyed
            && (s_BakedReflection == null || s_BakedReflection.m_Destroyed)
            && (s_SerializedReflection == null || s_SerializedReflection.m_Destroyed)
            && SupportedRenderingFeatures.active.defaultReflectionProbeBaking;

        static int AutoSkyboxReflectionResolution()
        {
            int requested = s_DefaultReflectionResolution <= 0 ? 128 : s_DefaultReflectionResolution;
            return Mathf.ClosestPowerOfTwo(Mathf.Clamp(requested, 16, 2048));
        }

        static (bool HasSun, int SunX, int SunY, int SunZ, int SunR, int SunG, int SunB, int SunI) CurrentSunKey()
        {
            var sunLight = sun;
            bool hasSun = sunLight != null && !sunLight.m_Destroyed
                && sunLight.type == LightType.Directional && sunLight.enabled && sunLight.gameObject.activeInHierarchy;
            var dir = hasSun ? -sunLight.transform.forward : Vector3.zero;
            var col = hasSun ? sunLight.color : Color.black;
            float intensity = hasSun ? sunLight.intensity : 0f;
            return (
                hasSun,
                Mathf.RoundToInt(dir.x * 1000f),
                Mathf.RoundToInt(dir.y * 1000f),
                Mathf.RoundToInt(dir.z * 1000f),
                Mathf.RoundToInt(col.r * 1000f),
                Mathf.RoundToInt(col.g * 1000f),
                Mathf.RoundToInt(col.b * 1000f),
                Mathf.RoundToInt(intensity * 1000f)
            );
        }

        /// <summary>Derives and caches the skybox ambient probe and default reflection cubemap when
        /// a scene loaded without lighting data requested automatic environment lighting (e.g.
        /// legacy <c>m_GIWorkflowMode: 0</c> with a <c>LightingSettings</c> asset, or
        /// <c>m_BakeOnSceneLoad</c>). Mirrors Unity 6000.0.71f1 Editor scene open and BuildPlayer
        /// automatic environment baking.</summary>
        internal static void ResolvePendingAutoSkyboxProbe()
        {
            ResolvePendingAutoSkyboxAmbient();
            ResolvePendingAutoSkyboxReflection();
        }

        static void ResolvePendingAutoSkyboxAmbient()
        {
            if (!s_PendingAutoSkyboxProbe || DynamicGI.InSkyRender) return;
            if (!Native.IsReady) return;
            if (!CanAutoBakeSkyboxProbe())
            {
                s_PendingAutoSkyboxProbe = false;
                if (s_SettingsOwner != null) s_SettingsOwner.PendingAutoSkyboxProbe = false;
                return;
            }
            var sunKey = CurrentSunKey();
            var key = (
                s_Skybox.GetInstanceID(),
                s_Skybox.m_Version,
                QualitySettings.activeColorSpace,
                sunKey.HasSun,
                sunKey.SunX,
                sunKey.SunY,
                sunKey.SunZ,
                sunKey.SunR,
                sunKey.SunG,
                sunKey.SunB,
                sunKey.SunI
            );
            SphericalHarmonicsL2? probe;
            if (s_AutoSkyboxProbeKey.HasValue && s_AutoSkyboxProbeKey.Value == key)
            {
                s_PendingAutoSkyboxProbe = false;
                if (s_SettingsOwner != null) s_SettingsOwner.PendingAutoSkyboxProbe = false;
                probe = s_AutoSkyboxProbeCached;
            }
            else
            {
                if (!DynamicGI.SkyReadable()) return;
                s_PendingAutoSkyboxProbe = false;
                if (s_SettingsOwner != null) s_SettingsOwner.PendingAutoSkyboxProbe = false;
                probe = DynamicGI.SkyboxProbe();
                if (probe.HasValue)
                {
                    s_AutoSkyboxProbeKey = key;
                    s_AutoSkyboxProbeCached = probe.Value;
                }
            }
            if (probe.HasValue)
            {
                s_BakedProbe = probe;
                if (s_SettingsOwner != null) s_SettingsOwner.BakedProbe = probe;
            }
        }

        internal static void ResolvePendingAutoSkyboxReflection()
        {
            if (!s_PendingAutoSkyboxReflection || DynamicGI.InSkyRender) return;
            var testHook = s_BakeAutoSkyboxReflectionForTests;
            if (testHook == null && !Native.IsReady) return;
            if (!CanAutoBakeSkyboxReflection())
            {
                s_PendingAutoSkyboxReflection = false;
                if (s_SettingsOwner != null) s_SettingsOwner.PendingAutoSkyboxReflection = false;
                return;
            }
            int size = AutoSkyboxReflectionResolution();
            var colorSpace = QualitySettings.activeColorSpace;
            var sunKey = CurrentSunKey();
            var key = (
                s_Skybox.GetInstanceID(),
                s_Skybox.m_Version,
                size,
                colorSpace,
                sunKey.HasSun,
                sunKey.SunX,
                sunKey.SunY,
                sunKey.SunZ,
                sunKey.SunR,
                sunKey.SunG,
                sunKey.SunB,
                sunKey.SunI
            );
            Cubemap cube = null;
            if (s_AutoSkyboxReflectionKey.HasValue
                && s_AutoSkyboxReflectionKey.Value == key
                && s_AutoSkyboxReflectionCached != null
                && !s_AutoSkyboxReflectionCached.m_Destroyed)
            {
                s_PendingAutoSkyboxReflection = false;
                if (s_SettingsOwner != null) s_SettingsOwner.PendingAutoSkyboxReflection = false;
                cube = s_AutoSkyboxReflectionCached;
            }
            else
            {
                if (testHook == null && !DynamicGI.SkyReadable()) return;
                s_PendingAutoSkyboxReflection = false;
                if (s_SettingsOwner != null) s_SettingsOwner.PendingAutoSkyboxReflection = false;
                bool gamma = colorSpace == ColorSpace.Gamma;
                try
                {
                    cube = testHook != null
                        ? testHook(size, gamma)
                        : RealtimeGI.DefaultReflection(size, RealtimeGI.SkyboxFaces(size), gamma, persistent: true);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound: automatic skybox default reflection bake failed: {e.Message}");
                }
                if (cube != null && !cube.m_Destroyed)
                {
                    s_OwnedAutoSkyboxReflections.Add(cube);
                    s_AutoSkyboxReflectionKey = key;
                    s_AutoSkyboxReflectionCached = cube;
                }
            }
            if (cube != null && !cube.m_Destroyed)
            {
                s_BakedReflection = cube;
                if (s_SettingsOwner != null) s_SettingsOwner.BakedReflection = cube;
            }
            PruneUnreferencedAutoSkyboxReflections();
        }

        static void PruneUnreferencedAutoSkyboxReflections()
        {
            if (s_OwnedAutoSkyboxReflections.Count == 0) return;
            System.Collections.Generic.List<Cubemap> dead = null;
            foreach (var owned in s_OwnedAutoSkyboxReflections)
            {
                if (owned == null || owned.m_Destroyed)
                {
                    (dead ??= new System.Collections.Generic.List<Cubemap>()).Add(owned);
                    continue;
                }
                if (ReferenceEquals(owned, s_AutoSkyboxReflectionCached) || IsReflectionReferencedByAnyScene(owned))
                    continue;
                Object.DestroyImmediate(owned);
                (dead ??= new System.Collections.Generic.List<Cubemap>()).Add(owned);
            }
            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++)
                    s_OwnedAutoSkyboxReflections.Remove(dead[i]);
            }
        }

        static bool IsReflectionReferencedByAnyScene(Cubemap cube)
        {
            if (s_BakedReflection == cube) return true;
            foreach (var entry in s_SceneSettings.Values)
            {
                if (entry.BakedReflection == cube) return true;
                if (entry.Saved != null && ReferenceEquals(entry.Saved[s_IdxBakedReflection], cube)) return true;
            }
            return false;
        }

        /// <summary>Reads a scene's lighting data (LightmapSettings' m_LightingDataAsset): the
        /// ambient probe, the skybox's reflection and the baked lighting
        /// (<see cref="BakedLighting"/>) of the objects of <paramref name="file"/>. The probe and
        /// the reflection are the ones in effect when the scene's RenderSettings are (the active
        /// scene's: a scene loaded beside it keeps its own until it is the active one, as in the
        /// Unity 6000.0.71f1 Editor, tests/projects/realtimegi *-plus-*). Returns the resolved
        /// scene lighting data reference (<c>default</c> when <paramref name="reference"/> was
        /// null or could not be resolved to an asset object, unchanged otherwise).</summary>
        internal static ObjectRef ReadLightingData(ObjectRef reference, LoadedFile file = null, bool firstScene = true, int scene = 0)
        {
            var owner = SettingsOf(file);
            SphericalHarmonicsL2? ambient = null;
            Cubemap sky = null;
            if (firstScene) LightmapSettings.Reset();
            BindBakedSkybox(file, reference, null);
            bool loaded = false;
            bool attempted = false;
            bool canRead = Native.IsReady || s_ReadLightingDataForTests != null;
            if (!reference.IsNull && reference.Guid != null && canRead)
            {
                attempted = true;
                if (TryReadLightingData(reference, file, scene, out ambient, out sky, out bool missing, setMode: firstScene))
                    loaded = true;
                else if (missing)
                    reference = default;
            }
            var resolvedSceneRef = reference;
            if (reference.IsNull && owner != null)
            {
                if (!Compat.SceneWithoutLightingDataMeasured)
                    Unbound.Runtime.Stubs.Ignored("A scene without lighting data",
                        "has a zero ambient probe and a black default reflection, as measured in the Unity 6000.0.71f1 Editor; this project's release is not measured (releases before Unity 6 bake both by default, and Unity 6 gives an earlier release's default scene its built-in lighting data)");
                else if (EarlierDefaultEnvironment(owner.Body, file))
                {
                    reference = s_BuiltinLightingData;
                    attempted = false;
                }
            }
            if (!loaded && !attempted && !reference.IsNull && reference.Guid != null && canRead)
                TryReadLightingData(reference, file, scene, out ambient, out sky, out _, setMode: firstScene);
            SetBakedEnvironment(owner, ambient, sky);
            return resolvedSceneRef;
        }

        internal static Func<ObjectRef, string> s_ReadLightingDataForTests;

        static bool TryReadLightingData(ObjectRef reference, LoadedFile file, int scene,
            out SphericalHarmonicsL2? ambient, out Cubemap sky, out bool missing, bool setMode = true)
        {
            ambient = null;
            sky = null;
            missing = false;
            try
            {
                string lightingReq = reference.Guid != null
                    ? string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"{{\"guid\":\"{System.Text.Json.JsonEncodedText.Encode(reference.Guid)}\",\"fileId\":{reference.FileId}}}")
                    : string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"{{\"guid\":null,\"fileId\":{reference.FileId}}}");
                var json = s_ReadLightingDataForTests != null
                    ? s_ReadLightingDataForTests(reference)
                    : Native.Call("lighting-data", lightingReq);
                using var document = System.Text.Json.JsonDocument.Parse(json);
                var root = document.RootElement;
                if (root.ValueKind == System.Text.Json.JsonValueKind.Null)
                {
                    missing = true;
                    return false;
                }
                var sh = new SphericalHarmonicsL2();
                int k = 0;
                foreach (var v in root.GetProperty("ambientProbe").EnumerateArray())
                {
                    if (k >= 27) break;
                    sh[k / 9, k % 9] = LightingDataReply.Single(v);
                    k++;
                }
                ambient = sh;
                BindBakedSkybox(file, reference, sh);
                BakedLighting.Read(root, file, scene, reference, setMode);
                sky = DefaultReflectionOf(root);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: the scene's lighting data could not be read: {e.Message}");
                return false;
            }
        }

        /// <summary>Reloads baked lighting data across all loaded scenes after a live
        /// <c>Lightmapping.lightingDataAsset</c> or <c>Lightmapping.SetLightingDataAssetForScene</c>
        /// change (matches the Unity 6000.0.71f1 Editor, tests/projects/lightingdatasetter): clears
        /// runtime lightmaps, light probes, baked environment, renderer/terrain lightmap indices and
        /// scale-offsets, light baking outputs, and reflection probe baked textures, then re-applies
        /// every loaded scene's current lighting data asset sorted by Unity scene GUID.</summary>
        internal static void ReloadAllBakedLighting()
        {
            LightmapSettings.Reset();
            s_BakedProbe = null;
            s_BakedReflection = null;
            s_EnvironmentProbe = null;
            s_PendingAutoSkyboxProbe = false;
            s_PendingAutoSkyboxReflection = false;
            foreach (var entry in s_SceneSettings.Values)
            {
                entry.BakedProbe = null;
                entry.BakedReflection = null;
                entry.BakedSkyboxDC = null;
                entry.PendingAutoSkyboxProbe = false;
                entry.PendingAutoSkyboxReflection = false;
                if (entry.Saved != null)
                {
                    entry.Saved[s_IdxBakedProbe] = null;
                    entry.Saved[s_IdxBakedReflection] = null;
                    entry.Saved[s_IdxEnvironmentProbe] = null;
                    entry.Saved[s_IdxPendingAutoSkyboxProbe] = false;
                    entry.Saved[s_IdxPendingAutoSkyboxReflection] = false;
                }
            }

            var loaded = new System.Collections.Generic.List<(SceneData Scene, (uint, uint, uint, uint) GuidKey, int Order)>();
            int order = 0;
            foreach (var scene in SceneRegistry.Loaded)
            {
                if (!scene.IsLoaded || SceneRegistry.IsDontDestroyOnLoad(scene)) continue;
                ResetSceneBakedObjects(scene);
                string guid = scene.File?.Guid
                    ?? (Native.IsReady && !string.IsNullOrEmpty(scene.Path) ? EditorHooks.Current.AssetPathToGUID(scene.Path) : null);
                loaded.Add((scene, ParseGuidWords(guid), order++));
            }
            loaded.Sort((a, b) =>
            {
                int c = a.GuidKey.Item1.CompareTo(b.GuidKey.Item1);
                if (c != 0) return c;
                c = a.GuidKey.Item2.CompareTo(b.GuidKey.Item2);
                if (c != 0) return c;
                c = a.GuidKey.Item3.CompareTo(b.GuidKey.Item3);
                if (c != 0) return c;
                c = a.GuidKey.Item4.CompareTo(b.GuidKey.Item4);
                return c != 0 ? c : a.Order.CompareTo(b.Order);
            });

            bool canRead = Native.IsReady || s_ReadLightingDataForTests != null;
            bool firstData = true;
            LightProbes firstProbes = null;
            foreach (var (scene, _, _) in loaded)
            {
                var reference = scene.LightingDataRef;
                if (reference.IsNull || reference.Guid == null || !canRead) continue;
                var file = scene.File ?? (s_SceneSettings.TryGetValue(scene, out var entryForFile) ? entryForFile.Resolver as LoadedFile : null);
                if (!TryReadLightingData(reference, file, scene.Handle.Value, out var ambient, out var sky, out _, setMode: firstData))
                    continue;
                firstData = false;
                if (firstProbes == null && LightProbes.TryGetSharedForScene(scene.Handle.Value, out var sceneProbes) && sceneProbes != null)
                    firstProbes = sceneProbes;
                if (s_SceneSettings.TryGetValue(scene, out var owner))
                {
                    SetBakedEnvironment(owner, ambient, sky);
                    if (owner.Saved != null)
                    {
                        owner.Saved[s_IdxBakedProbe] = ambient;
                        owner.Saved[s_IdxBakedReflection] = sky;
                        owner.Saved[s_IdxEnvironmentProbe] = null;
                    }
                }
                else if (scene == SceneRegistry.Active)
                {
                    SetBakedEnvironment((SceneSettings)null, ambient, sky);
                }
            }

            if (SceneRegistry.Active is { IsLoaded: true } active)
            {
                LightmapSettings.SetLightProbes(firstProbes, ownedByRegisteredScene: false);
                LightProbes.SetActiveReloadProbes(active.Handle.Value, firstProbes);
            }
        }

        static (uint, uint, uint, uint) ParseGuidWords(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length != 32) return (0u, 0u, 0u, 0u);
            uint w0 = 0, w1 = 0, w2 = 0, w3 = 0;
            for (int k = 0; k < 32; k++)
            {
                char ch = text[k];
                uint d = ch >= '0' && ch <= '9' ? (uint)(ch - '0')
                    : ch >= 'a' && ch <= 'f' ? (uint)(ch - 'a' + 10)
                    : ch >= 'A' && ch <= 'F' ? (uint)(ch - 'A' + 10)
                    : 0u;
                uint shifted = d << (4 * (k & 7));
                switch (k >> 3)
                {
                    case 0: w0 |= shifted; break;
                    case 1: w1 |= shifted; break;
                    case 2: w2 |= shifted; break;
                    default: w3 |= shifted; break;
                }
            }
            return (w0, w1, w2, w3);
        }

        static readonly LightBakingOutput s_ClearedBakingOutput = new LightBakingOutput
        {
            isBaked = false,
            lightmapBakeType = LightmapBakeType.Realtime,
            mixedLightingMode = MixedLightingMode.Shadowmask,
            occlusionMaskChannel = -1,
            probeOcclusionLightIndex = -1,
        };

        static readonly Vector4 s_DefaultLightmapST = new Vector4(1f, 1f, 0f, 0f);

        static void ResetSceneBakedObjects(SceneData scene)
        {
            foreach (var root in scene.Roots)
                if (root != null && !root.m_Destroyed) ResetBakedHierarchy(root.transform);
        }

        static void ResetBakedHierarchy(Transform t)
        {
            var go = t.m_GameObject;
            if (go != null && !go.m_Destroyed)
            {
                foreach (var c in go.m_Components)
                {
                    if (c == null || c.m_Destroyed) continue;
                    if (c is Renderer renderer)
                    {
                        renderer.lightmapIndex = -1;
                        renderer.lightmapScaleOffset = s_DefaultLightmapST;
                        renderer.realtimeLightmapIndex = -1;
                        renderer.realtimeLightmapScaleOffset = s_DefaultLightmapST;
                        renderer.m_RealtimeLightmapFromData = false;
                    }
                    else if (c is Terrain terrain)
                    {
                        terrain.lightmapIndex = -1;
                        terrain.lightmapScaleOffset = s_DefaultLightmapST;
                        terrain.realtimeLightmapIndex = -1;
                        terrain.realtimeLightmapScaleOffset = s_DefaultLightmapST;
                        terrain.m_RealtimeLightmapFromData = false;
                    }
                    else if (c is Light light)
                    {
                        light.bakingOutput = s_ClearedBakingOutput;
                    }
                    else if (c is ReflectionProbe probe)
                    {
                        probe.bakedTexture = null;
                    }
                }
            }
            for (int i = 0; i < t.m_Children.Count; i++)
                ResetBakedHierarchy(t.m_Children[i]);
        }

        /// <summary>Gives the scene whose RenderSettings were read with <paramref name="file"/>
        /// the environment lighting a bake made of it (a script's bake in Edit mode): its stored
        /// ambient probe and default reflection.</summary>
        internal static void SetBakedEnvironment(IReferenceResolver file, SphericalHarmonicsL2? ambient, Cubemap reflection) =>
            SetBakedEnvironment(SettingsOf(file), ambient, reflection);

        /// <summary>The stored ambient probe and default reflection of the scene whose
        /// RenderSettings were read with <paramref name="file"/>.</summary>
        internal static (SphericalHarmonicsL2? Probe, Cubemap Reflection) BakedEnvironment(IReferenceResolver file)
        {
            var owner = SettingsOf(file);
            return owner == null || owner == s_SettingsOwner ? (s_BakedProbe, s_BakedReflection) : (owner.BakedProbe, owner.BakedReflection);
        }

        /// <summary>Whether the RenderSettings in effect are those read with
        /// <paramref name="file"/> (its scene's, or settings read without a scene).</summary>
        internal static bool InEffect(IReferenceResolver file)
        {
            var owner = SettingsOf(file);
            return owner == null || owner == s_SettingsOwner;
        }

        static void SetBakedEnvironment(SceneSettings owner, SphericalHarmonicsL2? ambient, Cubemap reflection)
        {
            if (owner == null || owner == s_SettingsOwner)
            {
                s_BakedProbe = ambient;
                s_BakedReflection = reflection;
                s_EnvironmentProbe = null;
                if (ambient.HasValue) s_PendingAutoSkyboxProbe = false;
                if (reflection != null) s_PendingAutoSkyboxReflection = false;
            }
            else
            {
                owner.BakedProbe = ambient;
                owner.BakedReflection = reflection;
                if (ambient.HasValue) owner.PendingAutoSkyboxProbe = false;
                if (reflection != null) owner.PendingAutoSkyboxReflection = false;
            }
        }

        /// <summary>Gives the scene whose RenderSettings were read with <paramref name="file"/> the
        /// DC term of its lighting data's ambient probe, or none. Only a project's baked
        /// LightingData counts: the built-in one of a scene without a bake is not measured as a
        /// source.</summary>
        internal static void BindBakedSkybox(IReferenceResolver file, ObjectRef reference, SphericalHarmonicsL2? probe)
        {
            if (SettingsOf(file) is not SceneSettings settings) return;
            bool project = !reference.IsNull && reference.Guid != null && !reference.Guid.StartsWith("0000000000000000", StringComparison.Ordinal);
            settings.BakedSkyboxDC = project && probe is { } sh ? new Color(sh[0, 0], sh[1, 0], sh[2, 0], 1f) : (Color?)null;
        }

        /// <summary>The settings of the scene whose RenderSettings were read with
        /// <paramref name="file"/> (its own file: one scene's settings and lighting data are read
        /// with the same resolver), or null (settings read without a scene).</summary>
        static SceneSettings SettingsOf(IReferenceResolver file)
        {
            if (file == null) return null;
            foreach (var settings in s_SceneSettings.Values)
                if (ReferenceEquals(settings.Resolver, file)) return settings;
            return null;
        }

        /// <summary>The built-in lighting data (the default sky's ambient probe and reflection)
        /// that scenes made in this release point at.</summary>
        static readonly ObjectRef s_BuiltinLightingData = SceneConstants.BuiltinLightingDataDefault;
        const string BuiltinExtra = "0000000000000000f000000000000000";
        /// <summary>The built-in default skybox material.</summary>
        const long DefaultSkyboxFileId = 10304;
        /// <summary>RenderSettings up to this serialized version were saved by releases that
        /// generated lighting automatically.</summary>
        const int AutomaticLightingSettingsVersion = 9;
        /// <summary>The Euler angles of a new scene's directional light, its own (not its
        /// parents').</summary>
        static readonly Vector3 s_DefaultSunAngles = new Vector3(50f, -30f, 0f);
        /// <summary>How far, in degrees, each of a sun's angles may be from them: what a rotation
        /// stored as a quaternion of floats loses, and no more.</summary>
        const float DefaultSunTolerance = 0.001f;

        /// <summary>Whether a scene without lighting data takes the built-in one: its
        /// RenderSettings were saved by an earlier release (whatever saved its LightmapSettings)
        /// and its environment is that of a new scene of then (the skybox ambient mode, the
        /// default skybox reflected at the default resolution, a sun whose own angles are the
        /// default light's, whatever its color and intensity), in a linear project, unless the
        /// rendering features in effect say that neither the ambient probe nor the default
        /// reflection is baked (a render pipeline's to declare; they are read at the scene's
        /// load). Matches the Unity 6000.0.71f1 Editor, tests/projects/realtimegi legacy* and
        /// `--color-space gamma`: with the sun turned or missing, with another sky, with this
        /// release's RenderSettings (currentdefault, legacylightmapsonly, nodata*), in a
        /// gamma-space project or with both features off (legacydefault-nobaking) the scene has
        /// no lighting data. Not measured, and without lighting data here: other ambient or
        /// reflection sources, another reflection resolution. Not measured either: features a
        /// pipeline declares itself, which Unbound's pipeline does when it first renders, after
        /// its first scene's load (that scene is read with the features of before), and
        /// features changed after a load.</summary>
        internal static bool EarlierDefaultEnvironment(YNode body, LoadedFile file)
        {
            if (body.Int("serializedVersion") > AutomaticLightingSettingsVersion || QualitySettings.activeColorSpace != ColorSpace.Linear) return false;
            var features = SupportedRenderingFeatures.active;
            if (!features.ambientProbeBaking && !features.defaultReflectionProbeBaking) return false;
            if ((AmbientMode)body.Int("m_AmbientMode") != AmbientMode.Skybox) return false;
            if ((DefaultReflectionMode)body.Int("m_DefaultReflectionMode") != DefaultReflectionMode.Skybox || body.Int("m_DefaultReflectionResolution", 128) != 128) return false;
            var skybox = body.Ref("m_SkyboxMaterial");
            if (skybox.FileId != DefaultSkyboxFileId || skybox.Guid != BuiltinExtra) return false;
            var sun = SceneSun(body, file);
            if (sun == null) return false;
            var angles = sun.transform.localEulerAngles;
            for (int axis = 0; axis < 3; axis++)
                if (Mathf.Abs(Mathf.DeltaAngle(angles[axis], s_DefaultSunAngles[axis])) > DefaultSunTolerance) return false;
            return true;
        }

        /// <summary>The sun of a scene being loaded (its objects are built, not yet active): the
        /// light its RenderSettings name, else its brightest enabled directional light, as
        /// <see cref="sun"/> chooses it (tests/projects/realtimegi legacynamedsun, a named light
        /// that is turned; legacytwosuns, legacytwosunsturned). Not measured: a named light at the
        /// default angles (the sun here, as any named light), a named object that is not a light
        /// of the scene (the brightest light here).</summary>
        static Light SceneSun(YNode body, LoadedFile file)
        {
            var named = body.Ref("m_Sun");
            if (!named.IsNull && file.Resolve(named, typeof(Light)) is Light given) return given;
            Light best = null;
            float bestValue = -1f;
            foreach (var candidate in file.Objects.Values)
                if (candidate is Light light && LightingGlobals.CanBeSun(light) && light.enabled && light.gameObject.activeSelf)
                    LightingGlobals.KeepBrighter(light, ref best, ref bestValue);
            return best;
        }

        /// <summary>The default reflection a lighting data's reply (the native `lighting-data`)
        /// names, or null.</summary>
        static Cubemap DefaultReflectionOf(System.Text.Json.JsonElement root) =>
            root.TryGetProperty("defaultReflection", out var reflection) && reflection.ValueKind == System.Text.Json.JsonValueKind.Object
                ? BakedReflection(reflection.GetProperty("guid").GetString(), reflection.GetProperty("fileId").GetInt64())
                : null;

        /// <summary>Whether <paramref name="cube"/> is a project's baked cubemap asset a lighting
        /// data names (not one of the built-in resources).</summary>
        internal static bool IsProjectReflection(Cubemap cube)
        {
            foreach (var pair in s_Cubemaps)
                if (pair.Value == cube) return !pair.Key.Item1.StartsWith("0000000000000000", StringComparison.Ordinal);
            return false;
        }

        /// <summary>A baked reflection a lighting data names (the skybox's, a probe's): a cubemap
        /// of the built-in resources, or a project's baked cubemap asset.</summary>
        internal static Cubemap BakedReflection(string guid, long fileId)
        {
            var key = (guid, fileId);
            bool builtin = guid.StartsWith("0000000000000000", StringComparison.Ordinal);
            // A project's cube only while it is the one its file loads to: imported again (a
            // bake's new image), it is read again.
            if (s_Cubemaps.TryGetValue(key, out var cube) && cube && (builtin || AssetDatabaseRuntime.TryGetLocation(cube, out _, out _)))
                return cube;
            try
            {
                cube = builtin
                    ? Cubemap.FromSerialized(guid, fileId)
                    : AssetDatabaseRuntime.Load(guid, fileId, typeof(Cubemap)) as Cubemap;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: the scene's baked reflection could not be read: {e.Message}");
                cube = null;
            }
            if (cube != null) s_Cubemaps[key] = cube;
            return cube;
        }

        /// <summary>
        /// The ambient lighting as spherical harmonics (linear color), from the ambient mode and
        /// one stored probe: the active scene's lighting data's (zero without lighting data),
        /// then the sky's that
        /// DynamicGI.UpdateEnvironment derives, then one given here, the latest of them. Matches
        /// the Unity 6000.0.71f1 Editor, tests/projects/realtimegi (the end-* and nodata* cases,
        /// read in the frame of each change): a flat color in its first coefficient and a
        /// gradient's sky, equator and ground projected with the Editor's weights, whatever probe
        /// is stored; the custom mode gives the stored probe as it is; the skybox mode the stored
        /// probe times the ambient intensity's scale, or without a skybox material the ambient
        /// color, which the intensity does not scale. Not measured: a probe given after a skybox
        /// was assigned alone, DynamicGI.UpdateEnvironment without a skybox after a probe was
        /// given (it stays), a probe given before another scene becomes the active one (it stays
        /// with the scene it was given in).
        /// </summary>
        public static SphericalHarmonicsL2 ambientProbe
        {
            get
            {
                if (s_PendingAutoSkyboxProbe && !FrameBuilder.InDrawingFrame && !DynamicGI.InSkyRender)
                    ResolvePendingAutoSkyboxAmbient();
                var sh = new SphericalHarmonicsL2();
                var sky = s_AmbientSky.linear;
                // The lighting data's probe, the sky's or a given one: the latest.
                var stored = s_CustomProbe ?? s_EnvironmentProbe ?? s_BakedProbe;
                switch (s_AmbientMode)
                {
                    case AmbientMode.Trilight:
                    {
                        var equator = s_AmbientEquator.linear;
                        var ground = s_AmbientGround.linear;
                        ProjectTrilightAmbient(sky, equator, ground, ref sh);
                        break;
                    }
                    case AmbientMode.Custom:
                        // A built scene's own probe is the one its player data was made with.
                        return stored ?? s_SerializedProbe ?? sh;
                    case AmbientMode.Skybox when !s_AmbientSkybox && !s_SerializedProbe.HasValue:
                        sh.AddAmbientLight(sky);
                        break;
                    case AmbientMode.Skybox when stored.HasValue:
                        return stored.Value * SkyboxProbeScale;
                    case AmbientMode.Skybox:
                        // No stored probe (a scene without lighting data): zero.
                        return s_SerializedProbe ?? sh;
                    default:
                        sh.AddAmbientLight(sky);
                        break;
                }
                return sh;
            }
            set
            {
                s_CustomProbe = value;
                s_PendingAutoSkyboxProbe = false;
                DynamicGI.s_PendingEnvironmentUpdate = false;
                AmbientChanged();
            }
        }
        static void ProjectTrilightAmbient(Color sky, Color equator, Color ground, ref SphericalHarmonicsL2 sh)
        {
            // Projects a 2x2-texel cubemap (sky on +Y, ground on -Y, equator on +/-X and +/-Z)
            // into L2 spherical harmonics with solid-angle texel weighting (matches the Unity
            // 6000.0.71f1 Editor, tests/projects/lightprobes).
            const float FourPi = 12.566370964050293f;
            ProjectTrilightFace(equator, new Vector3(1f, 0f, 0f), new Vector3(0f, 0f, -1f), new Vector3(0f, -1f, 0f), FourPi, ref sh);
            ProjectTrilightFace(equator, new Vector3(-1f, 0f, 0f), new Vector3(0f, 0f, 1f), new Vector3(0f, -1f, 0f), FourPi, ref sh);
            ProjectTrilightFace(sky, new Vector3(0f, 1f, 0f), new Vector3(1f, 0f, 0f), new Vector3(0f, 0f, 1f), FourPi, ref sh);
            ProjectTrilightFace(ground, new Vector3(0f, -1f, 0f), new Vector3(1f, 0f, 0f), new Vector3(0f, 0f, -1f), FourPi, ref sh);
            ProjectTrilightFace(equator, new Vector3(0f, 0f, 1f), new Vector3(1f, 0f, 0f), new Vector3(0f, -1f, 0f), FourPi, ref sh);
            ProjectTrilightFace(equator, new Vector3(0f, 0f, -1f), new Vector3(-1f, 0f, 0f), new Vector3(0f, -1f, 0f), FourPi, ref sh);
        }

        static void ProjectTrilightFace(Color color, Vector3 normal, Vector3 uAxis, Vector3 vAxis, float fourPi, ref SphericalHarmonicsL2 sh)
        {
            Span<float> basis = stackalloc float[9];
            Span<float> accR = stackalloc float[9];
            Span<float> accG = stackalloc float[9];
            Span<float> accB = stackalloc float[9];
            float weightSum = 0f;
            for (int iy = 0; iy < 2; iy++)
            {
                float v = iy - 0.5f;
                for (int ix = 0; ix < 2; ix++)
                {
                    float u = ix - 0.5f;
                    float tmp = (u * u + 1f) + v * v;
                    float w = 4f / (MathF.Sqrt(tmp) * tmp);
                    weightSum += w;
                    Vector3 d = (uAxis * u + normal) + vAxis * v;
                    float len = MathF.Sqrt((d.x * d.x + d.y * d.y) + d.z * d.z);
                    SphericalHarmonicsL2.EvaluateBasis(d.x / len, d.y / len, d.z / len, basis);
                    float wr = color.r * w;
                    float wg = color.g * w;
                    float wb = color.b * w;
                    for (int k = 0; k < 9; k++)
                    {
                        float bk = basis[k];
                        accR[k] += wr * bk;
                        accG[k] += wg * bk;
                        accB[k] += wb * bk;
                    }
                }
            }
            float faceScale = (fourPi / weightSum) / 6f;
            ReadOnlySpan<float> norm = SphericalHarmonicsL2.NormalizationConstants;
            for (int k = 0; k < 9; k++)
            {
                float nk = norm[k];
                sh[0, k] += (accR[k] * nk) * faceScale;
                sh[1, k] += (accG[k] * nk) * faceScale;
                sh[2, k] += (accB[k] * nk) * faceScale;
            }
        }

        public static Color subtractiveShadowColor { get => s_SubtractiveShadowColor; set => s_SubtractiveShadowColor = value; }
        public static Material skybox { get => s_Skybox; set => s_Skybox = value; }
        /// <summary>The light the lighting settings name as the sun (a script's or the scene's),
        /// whatever its type and state; null when none is named or it was destroyed.</summary>
        internal static Light NamedSun
        {
            get
            {
                if (s_PendingSun is { } pending)
                {
                    s_PendingSun = null;
                    s_Sun = pending.Resolver.Resolve(pending.Ref, typeof(Light)) as Light;
                }
                return s_Sun != null ? s_Sun : null;
            }
        }

        /// <summary>The named sun, else (none named, or destroyed) the brightest directional light
        /// at the time of the call (<see cref="LightingGlobals.BrightestDirectional"/>). Matches
        /// the Unity 6000.0.71f1 Editor, tests/projects/rendersettingssun: a named light is the
        /// sun when disabled, inactive or not directional; assigning null names none.</summary>
        public static Light sun
        {
            get
            {
                var named = NamedSun;
                return named != null ? named : LightingGlobals.BrightestDirectional();
            }
            set
            {
                s_PendingSun = null;
                s_Sun = value;
            }
        }
        public static float reflectionIntensity { get => s_ReflectionIntensity; set => s_ReflectionIntensity = value; }
        public static int reflectionBounces { get => s_ReflectionBounces; set => s_ReflectionBounces = value; }
        public static float haloStrength { get => s_HaloStrength; set => s_HaloStrength = value; }
        public static float flareStrength { get => s_FlareStrength; set => s_FlareStrength = value; }
        public static float flareFadeSpeed { get => s_FlareFadeSpeed; set => s_FlareFadeSpeed = value; }

        /// <summary>The scene's halo texture (Lighting window; no scripting API): halos draw with
        /// it instead of the built-in falloff.</summary>
        internal static Texture haloTexture => s_HaloTexture;

        /// <summary>
        /// <c>unity_IndirectSpecColor</c> in the project's color space. A serialized
        /// <c>m_IndirectSpecularColor</c> is a gamma color, converted for linear projects. Without
        /// one, with the default reflection the skybox's, Trilight ambient and the scene's own baked
        /// lighting data, the Editor gives the lighting data's ambient probe DC term (linear) times
        /// reflectionIntensity, sRGB-encoded per channel in gamma projects; ambientIntensity does not
        /// change it, alpha is reflectionIntensity (measured: tests/projects/indirectspec, both color
        /// spaces, ambientIntensity 1/0.5 x reflectionIntensity 1/0.25). Any other case (a Custom
        /// reflection, Skybox/Flat ambient, after DynamicGI.UpdateEnvironment, no project bake) is not
        /// measured and keeps the serialized value (black when absent).
        /// </summary>
        internal static Vector4 IndirectSpecularGlobal(bool linear)
        {
            if (!s_IndirectSpecularSerialized && s_SettingsOwner?.BakedSkyboxDC is { } dc
                && s_DefaultReflectionMode == DefaultReflectionMode.Skybox && s_AmbientMode == AmbientMode.Trilight && !s_EnvironmentProbe.HasValue)
            {
                float r = dc.r * s_ReflectionIntensity, g = dc.g * s_ReflectionIntensity, b = dc.b * s_ReflectionIntensity;
                if (!linear)
                {
                    r = Mathf.LinearToGammaSpace(r);
                    g = Mathf.LinearToGammaSpace(g);
                    b = Mathf.LinearToGammaSpace(b);
                }
                return new Vector4(r, g, b, s_ReflectionIntensity);
            }
            return (Vector4)(linear ? s_IndirectSpecular.linear : s_IndirectSpecular);
        }
    }

    /// <summary>What the lighting data says a light was baked into.</summary>
    public partial struct LightBakingOutput
    {
        public int probeOcclusionLightIndex;
        public int occlusionMaskChannel;
        public LightmapBakeType lightmapBakeType;
        public MixedLightingMode mixedLightingMode;
        public bool isBaked;
    }
}

namespace Unbound.Runtime
{
    using UnityEngine;

    /// <summary>
    /// The built-in shader variables of forward lighting, sent with each frame as global shader
    /// properties: the main directional light (`_WorldSpaceLightPos0`, `_LightColor0`), the ambient
    /// as spherical harmonics (`unity_SH*`) and colors (`unity_Ambient*`,
    /// `glstate_lightmodel_ambient`), fog (`unity_FogColor`, `unity_FogParams` and the `FOG_*`
    /// keyword), `unity_IndirectSpecColor`. Values are in the project's color space.
    /// </summary>
    internal static class LightingGlobals
    {
        /// <summary>Active camera's scene culling mask for filtering lights (defaults to GameViewObjects).</summary>
        internal static ulong ActiveSceneCullingMask = SceneConstants.GameViewObjects;

        /// <summary>True when rendering an isolated Prefab Stage (suppresses main-scene fog and
        /// supplies clean neutral studio lighting if the Prefab Stage has no directional light).</summary>
        internal static bool UsePrefabIsolationEnvironment;

        /// <summary>True when Scene View Lighting is toggled OFF: replaces scene lights with a
        /// camera-attached directional headlight and neutral ambient.</summary>
        internal static bool UseSceneHeadlight;

        /// <summary>Normalized world-space direction toward the camera-attached headlight
        /// (<c>-editCamera.transform.forward</c>).</summary>
        internal static Vector3 SceneHeadlightDirection = new Vector3(0f, 0.35f, -0.9367f).normalized;

        /// <summary>True when Scene View Fog FX toggle is OFF (suppresses FOG_* keywords in Scene View).</summary>
        internal static bool SuppressFog;

        static bool PassesSceneMask(Light l)
        {
            var go = l.m_GameObject;
            return go == null || (go.EffectiveStageSceneCullingMask & ActiveSceneCullingMask) != 0UL;
        }

        static readonly Vector3 s_PrefabIsolationStudioLightDir = new Vector3(0.40f, 0.78f, -0.48f).normalized;
        static readonly UnityEngine.Rendering.SphericalHarmonicsL2 s_PrefabIsolationAmbientProbe = BuildPrefabIsolationAmbientProbe();
        static readonly UnityEngine.Rendering.SphericalHarmonicsL2 s_SceneHeadlightAmbientProbe = BuildSceneHeadlightAmbientProbe();

        static UnityEngine.Rendering.SphericalHarmonicsL2 BuildPrefabIsolationAmbientProbe()
        {
            var probe = new UnityEngine.Rendering.SphericalHarmonicsL2();
            probe.AddAmbientLight(new Color(0.32f, 0.34f, 0.38f, 1f));
            return probe;
        }

        static UnityEngine.Rendering.SphericalHarmonicsL2 BuildSceneHeadlightAmbientProbe()
        {
            var probe = new UnityEngine.Rendering.SphericalHarmonicsL2();
            probe.AddAmbientLight(new Color(0.24f, 0.24f, 0.24f, 1f));
            return probe;
        }

        internal static Vector4 SceneHeadlightLightPos
        {
            get
            {
                var d = SceneHeadlightDirection;
                float sq = d.sqrMagnitude;
                if (!float.IsFinite(sq) || sq <= 1e-8f) d = new Vector3(0f, 0.35f, -0.9367f).normalized;
                else d /= Mathf.Sqrt(sq);
                return new Vector4(d.x, d.y, d.z, 0f);
            }
        }

        internal static Color SceneHeadlightColor(bool linear)
        {
            var c = new Color(0.78f, 0.78f, 0.78f, 1f);
            return linear ? c.linear : c;
        }

        /// <summary>Normalized studio key-light direction used when an isolated Prefab Stage has no directional light.</summary>
        internal static Vector4 PrefabIsolationStudioLightPos =>
            new Vector4(s_PrefabIsolationStudioLightDir.x, s_PrefabIsolationStudioLightDir.y, s_PrefabIsolationStudioLightDir.z, 0f);

        /// <summary>Studio key-light color used when an isolated Prefab Stage has no directional light.</summary>
        internal static Color PrefabIsolationStudioLightColor(bool linear)
        {
            var c = new Color(1.15f, 1.14f, 1.12f, 1f);
            return linear ? c.linear : c;
        }

        /// <summary>Cached neutral studio ambient SH probe for isolated Prefab Stage rendering.</summary>
        internal static UnityEngine.Rendering.SphericalHarmonicsL2 PrefabIsolationAmbientProbe => s_PrefabIsolationAmbientProbe;

        /// <summary>Cached neutral ambient SH probe for Scene View camera-headlight rendering.</summary>
        internal static UnityEngine.Rendering.SphericalHarmonicsL2 SceneHeadlightAmbientProbe => s_SceneHeadlightAmbientProbe;

        internal static void Collect(List<(string Name, Vector4 Value)> into, List<string> keywords)
        {
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            Color Space(Color c) => linear ? c.linear : c;

            // The main light.
            if (UseSceneHeadlight)
            {
                // Unlit Scene View headlight: unshadowed camera-attached directional light.
                into.Add(("_WorldSpaceLightPos0", SceneHeadlightLightPos));
                into.Add(("_LightColor0", (Vector4)SceneHeadlightColor(linear)));
                into.Add(("unity_OcclusionMaskSelector", (Vector4)ForwardLights.OcclusionMaskSelector(null)));
            }
            else
            {
                var main = MainLight();
                bool synthStudio = UsePrefabIsolationEnvironment && main == null;
                if (synthStudio)
                {
                    // Clean neutral studio key light matching Unity's isolated Prefab Mode environment.
                    var studioColor = PrefabIsolationStudioLightColor(linear);
                    into.Add(("_WorldSpaceLightPos0", PrefabIsolationStudioLightPos));
                    into.Add(("_LightColor0", (Vector4)studioColor));
                    into.Add(("unity_OcclusionMaskSelector", (Vector4)ForwardLights.OcclusionMaskSelector(null)));
                }
                else
                {
                    into.Add(("_WorldSpaceLightPos0", MainLightPosition(main)));
                    into.Add(("_LightColor0", main != null ? (Vector4)main.FinalColor(linear) : Vector4.zero));
                    into.Add(("unity_OcclusionMaskSelector", (Vector4)ForwardLights.OcclusionMaskSelector(main)));
                }
            }

            // Ambient: ShadeSH9's constants from the ambient probe (linear; gamma projects convert
            // the result back). The ambient colors go as the lighting settings hold them: the
            // ambient intensity scales only the probe (measured: tests/projects/indirectspec,
            // Trilight ambient at intensity 0.5, both color spaces).
            Color sky, equator, ground;
            Vector4 shAr, shAg, shAb, shBr, shBg, shBb, shC;
            if (UseSceneHeadlight)
            {
                sky = Space(new Color(0.35f, 0.35f, 0.35f, 1f));
                equator = Space(new Color(0.30f, 0.30f, 0.30f, 1f));
                ground = Space(new Color(0.22f, 0.22f, 0.22f, 1f));
                s_SceneHeadlightAmbientProbe.ShaderConstants(out shAr, out shAg, out shAb, out shBr, out shBg, out shBb, out shC);
            }
            else if (UsePrefabIsolationEnvironment)
            {
                sky = Space(new Color(0.38f, 0.42f, 0.48f, 1f));
                equator = Space(new Color(0.28f, 0.30f, 0.34f, 1f));
                ground = Space(new Color(0.18f, 0.20f, 0.23f, 1f));
                s_PrefabIsolationAmbientProbe.ShaderConstants(out shAr, out shAg, out shAb, out shBr, out shBg, out shBb, out shC);
            }
            else
            {
                sky = Space(UnityEngine.RenderSettings.ambientSkyColor);
                equator = Space(UnityEngine.RenderSettings.ambientEquatorColor);
                ground = Space(UnityEngine.RenderSettings.ambientGroundColor);
                UnityEngine.RenderSettings.ambientProbe.ShaderConstants(out shAr, out shAg, out shAb, out shBr, out shBg, out shBb, out shC);
            }
            into.Add(("unity_SHAr", shAr));
            into.Add(("unity_SHAg", shAg));
            into.Add(("unity_SHAb", shAb));
            into.Add(("unity_SHBr", shBr));
            into.Add(("unity_SHBg", shBg));
            into.Add(("unity_SHBb", shBb));
            into.Add(("unity_SHC", shC));
            // The defaults of BatchRendererGroup draws (the unity_DOTSInstanceGlobalValues cbuffer
            // of DOTS instancing shaders), which Unity sets itself: the ambient probe, unoccluded,
            // the default reflection's decode values (com.unity.render-pipelines.core's
            // obsolete BatchRendererGroupGlobals.Default gives the same values).
            into.Add(("unity_DOTS_SHAr", shAr));
            into.Add(("unity_DOTS_SHAg", shAg));
            into.Add(("unity_DOTS_SHAb", shAb));
            into.Add(("unity_DOTS_SHBr", shBr));
            into.Add(("unity_DOTS_SHBg", shBg));
            into.Add(("unity_DOTS_SHBb", shBb));
            into.Add(("unity_DOTS_SHC", shC));
            into.Add(("unity_DOTS_ProbesOcclusion", Vector4.one));
            var reflectionDecode = UnityEngine.ReflectionProbe.defaultTextureHDRDecodeValues;
            into.Add(("unity_DOTS_SpecCube0_HDR", reflectionDecode));
            into.Add(("unity_DOTS_SpecCube1_HDR", reflectionDecode));
            into.Add(("unity_AmbientSky", (Vector4)sky));
            into.Add(("unity_AmbientEquator", (Vector4)equator));
            into.Add(("unity_AmbientGround", (Vector4)ground));
            // UNITY_LIGHTMODEL_AMBIENT is twice this.
            into.Add(("glstate_lightmodel_ambient", (Vector4)(sky * 0.5f)));
            into.Add(("unity_IndirectSpecColor", UnityEngine.RenderSettings.IndirectSpecularGlobal(linear)));

            // Fog (suppressed in isolated Prefab Stage so main-scene fog never leaks through).
            into.Add(("unity_FogColor", (Vector4)Space(UnityEngine.RenderSettings.fogColor)));
            float density = UnityEngine.RenderSettings.fogDensity;
            float start = UnityEngine.RenderSettings.fogStartDistance, end = UnityEngine.RenderSettings.fogEndDistance;
            float range = Mathf.Max(end - start, 1e-4f);
            into.Add(("unity_FogParams", new Vector4(density / Mathf.Sqrt(Mathf.Log(2f)), density / Mathf.Log(2f), -1f / range, end / range)));
            if (!UsePrefabIsolationEnvironment && !SuppressFog && UnityEngine.RenderSettings.fog)
            {
                keywords.Add(UnityEngine.RenderSettings.fogMode switch
                {
                    FogMode.Linear => "FOG_LINEAR",
                    FogMode.Exponential => "FOG_EXP",
                    _ => "FOG_EXP2",
                });
            }
        }

        /// <summary>The direction to the main light as the base passes read it
        /// (<c>_WorldSpaceLightPos0</c>); without one zero (measured: tests/projects/video; the sky
        /// sees another value).</summary>
        internal static Vector4 MainLightPosition(Light main)
        {
            if (UseSceneHeadlight)
                return SceneHeadlightLightPos;
            if (main == null)
                return UsePrefabIsolationEnvironment ? PrefabIsolationStudioLightPos : Vector4.zero;
            var forward = main.transform.forward;
            return new Vector4(-forward.x, -forward.y, -forward.z, 0f);
        }

        /// <summary>The forward base pass's main light (<see cref="MainLight"/>).</summary>
        internal static Light MainLightOf() => MainLight();

        /// <summary>The sun a sky is drawn with: <see cref="UnityEngine.RenderSettings.sun"/>,
        /// which may be a light that lights nothing (disabled, fully baked, culled, with a cookie,
        /// not directional). Matches the Unity 6000.0.71f1 Editor, tests/projects/rendersettingssun
        /// (sky readbacks) and tests/projects/lightingdatanan (a baked sun draws the procedural
        /// sky's disk).</summary>
        internal static Light SkySun() => UnityEngine.RenderSettings.sun;

        /// <summary>The direction to the light a sky is drawn with when the scene has no sun, under
        /// any pipeline (tests/projects/rendersettingssun, tests/projects/urpsunscenes).</summary>
        internal static readonly Vector3 SkyWithoutSun = new Vector3(0f, 0f, -1f);

        /// <summary>Whether a light is a candidate for the scene's sun or a camera's main light:
        /// a directional light that is not Not Important.</summary>
        internal static bool CanBeSun(Light light) =>
            light.type == LightType.Directional && light.renderMode != LightRenderMode.ForceVertex;

        /// <summary>The scene's sun when none is named: the brightest of the enabled
        /// <see cref="CanBeSun"/> lights (<see cref="KeepBrighter"/>), whether baked, culled or
        /// with a cookie, even at intensity 0; the first enabled of equals.</summary>
        internal static Light BrightestDirectional()
        {
            Light best = null;
            float bestValue = -1f;
            foreach (var l in Light.s_Enabled)
                if (l != null && l.isActiveAndEnabled && CanBeSun(l) && PassesSceneMask(l)) KeepBrighter(l, ref best, ref bestValue);
            return best;
        }

        /// <summary>The main light of the forward base pass: the brightest
        /// (<see cref="KeepBrighter"/>) <see cref="CanBeSun"/> light, whether or not it is the
        /// named sun. Not one that is fully baked, below the visible intensity, with an empty
        /// culling mask or (built-in pipeline) with a cookie: the base pass has no cookie variant,
        /// such a light draws in the ForwardAdd pass. Objects outside the main light's culling
        /// mask take another base light (<see cref="ForwardLights.BaseLightFor"/>). Matches the
        /// Unity 6000.0.71f1 Editor, tests/projects/rendersettingssun (forward readbacks) and
        /// tests/projects/builtinrp main_light_cookie. Of equal lights the first enabled is
        /// taken; the Editor's choice between equals varies between runs.</summary>
        static Light MainLight()
        {
            bool builtin = GraphicsSettings.currentRenderPipeline == null;
            Light best = null;
            float bestValue = -1f;
            foreach (var l in Light.s_Enabled)
            {
                if (l == null || !l.isActiveAndEnabled || !CanBeSun(l) || l.IsFullyBaked || !PassesSceneMask(l)) continue;
                if (l.intensity < LightImportance.MinimumVisibleIntensity || l.cullingMask == 0) continue;
                if (builtin && l.cookie != null) continue;
                KeepBrighter(l, ref best, ref bestValue);
            }
            return best;
        }

        /// <summary>Keeps the brighter of a directional light and the brightest so far by
        /// <see cref="LightImportance.SunRank"/> (the first of equals).</summary>
        internal static void KeepBrighter(Light candidate, ref Light best, ref float bestValue)
        {
            float value = LightImportance.SunRank(candidate);
            if (value <= bestValue) return;
            best = candidate;
            bestValue = value;
        }
    }
}
