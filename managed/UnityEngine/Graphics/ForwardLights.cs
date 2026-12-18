using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Unbound.Runtime
{
    /// <summary>
    /// The built-in forward renderer's lights beyond the main directional one, per object, in
    /// their <see cref="LightImportance"/> order: the first ones (Important always, Auto ones up to
    /// the quality level's pixel light count) draw the shader's ForwardAdd pass once each; up to
    /// four other point and spot lights light the base pass per vertex (VERTEXLIGHT_ON); the rest
    /// add to the object's spherical harmonics. The Auto light that fills the pixel lights fades
    /// by how close its importance is to its neighbours' (<see cref="Fade"/>): its pixel pass
    /// takes that share, a first vertex light (a point or spot light) or the spherical harmonics
    /// (a directional one) the rest, and the first vertex light gives up that share whichever light
    /// it is; with four vertex lights the fourth is dropped. The last vertex light fades the same
    /// way. Matches the Unity 6000.0.71f1 Editor, tests/projects/builtinrp light_rank_* (a shadowed
    /// sun, a directional light filling the pixel slot, six point lights).
    /// The light textures are Unity's (measured, tests/projects/lighting): the 16-bit attenuation
    /// 1 / (1 + 25 d²) fading linearly to 0 from d² = 0.64 to 1 (d is the distance over the range),
    /// and the built-in `Soft.psd` default spot cookie from `unity default resources` (with a
    /// procedural fallback only when unavailable).
    /// </summary>
    internal static class ForwardLights
    {
        internal sealed class ObjectLights
        {
            internal readonly List<Light> Pixel = new List<Light>();
            internal readonly List<Light> Vertex = new List<Light>();
            internal readonly List<Light> Spherical = new List<Light>();
            /// <summary>How much of each <see cref="Spherical"/> light the harmonics take.</summary>
            internal readonly List<float> SphericalShare = new List<float>();
            /// <summary>The last pixel light's share of its light.</summary>
            internal float PixelFade = 1f;
            /// <summary>The last vertex light's share of its light.</summary>
            internal float VertexFade = 1f;

            internal void Clear()
            {
                Pixel.Clear();
                Vertex.Clear();
                Spherical.Clear();
                SphericalShare.Clear();
                PixelFade = 1f;
                VertexFade = 1f;
            }

            internal void AddSpherical(Light l, float share)
            {
                Spherical.Add(l);
                SphericalShare.Add(share);
            }

            /// <summary>The colour scale of a pixel light (the last one fades).</summary>
            internal float PixelScale(int index) => index == Pixel.Count - 1 ? PixelFade : 1f;

            /// <summary>The colour scale of a vertex light: the first one, when the last pixel light
            /// fades, takes the rest of it (whichever light it is); the last one fades.</summary>
            internal float VertexScale(int index, int count)
            {
                if (index == 0 && PixelFade != 1f) return 1f - PixelFade;
                return index == count - 1 ? VertexFade : 1f;
            }
        }

        /// <summary>Above this importance gap between a fading light's neighbours it does not fade
        /// (the gap of an Important or Not Important light's bias).</summary>
        const float FadeGapLimit = 1000f;
        /// <summary>Keeps the fade's division finite for equal neighbours.</summary>
        const float FadeGapEpsilon = 0.001f;

        static readonly List<Light> s_Lights = new List<Light>();
        static Light s_Main;
        static Texture2D s_Attenuation, s_SpotCookie;
        static bool s_SpotCookieFallback, s_SpotCookieNativeTried, s_SpotCookieFallbackWarned;
        /// <summary>An object's lights (their places in <see cref="s_Lights"/>, -1 the main light)
        /// with their importance.</summary>
        static readonly List<LightImportance.Candidate> s_Candidates = new List<LightImportance.Candidate>();

        internal static void ClearDomainState()
        {
            s_Main = null;
            s_Lights.Clear();
            s_Candidates.Clear();
        }

        /// <summary>Adds the light (one of <see cref="s_Lights"/>, -1 the main one) to the candidates when its
        /// culling mask has the layer and it reaches the bounds (<see cref="LightImportance"/>).</summary>
        static void AddCandidate(int index, Bounds bounds, int layer, bool skipSubtractive = false)
        {
            var l = index < 0 ? s_Main : s_Lights[index];
            if (skipSubtractive && index >= 0 && BakedLighting.MixesSubtractive(l)) return;
            if ((l.cullingMask & (1 << layer)) == 0) return;
            var t = l.transform;
            var position = t.position;
            if (!LightImportance.Reaches(l.type, position, l.range, bounds)) return;
            if (l.type == LightType.Spot && !LightImportance.SpotReaches(l.LocalToWorldNoScale, l.range, l.spotAngle, bounds)) return;
            s_Candidates.Add(new LightImportance.Candidate(index, LightImportance.Of(l, l.type, position, l.range, bounds.center), s_Candidates.Count));
        }

        static Light CandidateLight(in LightImportance.Candidate c) => c.Index < 0 ? s_Main : s_Lights[c.Index];

        /// <summary>The attenuation lookup, indexed by the squared distance over the range (1024x1,
        /// 16-bit normalized where supported, else half-float or 8-bit; matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/lighting `textures_point` / `point_range`).</summary>
        internal static Texture2D Attenuation
        {
            get
            {
                if (s_Attenuation != null) return s_Attenuation;
                const int size = 1024;
                const float fadeStart = 0.8f * 0.8f;
                const UnityEngine.Experimental.Rendering.GraphicsFormatUsage usage =
                    UnityEngine.Experimental.Rendering.GraphicsFormatUsage.Sample | UnityEngine.Experimental.Rendering.GraphicsFormatUsage.Linear;
                var format = SystemInfo.IsFormatSupported(UnityEngine.Experimental.Rendering.GraphicsFormat.R16_UNorm, usage)
                    ? TextureFormat.R16
                    : SystemInfo.IsFormatSupported(UnityEngine.Experimental.Rendering.GraphicsFormat.R16_SFloat, usage)
                        ? TextureFormat.RHalf
                        : TextureFormat.RGBA32;
                s_Attenuation = new Texture2D(size, 1, format, false, true) { name = "Attenuation", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear, hideFlags = HideFlags.HideAndDontSave };
                var pixels = new Color[size];
                for (int i = 0; i < size - 1; i++)
                {
                    float d2 = (float)i / size;
                    float a = 1f / (1f + 25f * d2);
                    if (d2 >= fadeStart) a *= 1f - (d2 - fadeStart) / (1f - fadeStart);
                    pixels[i] = new Color(a, a, a, a);
                }
                pixels[size - 1] = Color.clear;
                s_Attenuation.SetPixels(pixels);
                s_Attenuation.Apply();
                return s_Attenuation;
            }
        }

        const int Texture2DClassId = 28;

        internal delegate Texture2D SpotCookieLoader(out bool registered);

        internal static Texture2D LoadDefaultSpotCookie(out bool registered)
        {
            registered = BuiltinResources.DefaultPaths.TryGetValue(("Soft.psd", Texture2DClassId), out var fileId);
            return registered ? BuiltinShaders.Resolve(BuiltinShaders.DefaultGuid, fileId) as Texture2D : null;
        }

        internal static void ResetSpotCookieForTests()
        {
            if (s_SpotCookie != null && s_SpotCookieFallback) UnityEngine.Object.DestroyImmediate(s_SpotCookie);
            s_SpotCookie = null;
            s_SpotCookieFallback = false;
            s_SpotCookieNativeTried = false;
            s_SpotCookieFallbackWarned = false;
        }

        /// <summary>The spot lights' default cookie (its alpha): the install's `Soft.psd` of
        /// `unity default resources` (matches the Unity 6000.0.71f1 Editor, tests/projects/lighting
        /// `textures_spot`, `spot`, `shadow_spot`), with a procedural fallback when running without
        /// an installed host.</summary>
        internal static Texture2D SpotCookie => ResolveSpotCookie(Native.IsReady, LoadDefaultSpotCookie);

        internal static Texture2D ResolveSpotCookie(bool nativeReady, SpotCookieLoader loader)
        {
            if (s_SpotCookie != null && (!s_SpotCookieFallback || !nativeReady || s_SpotCookieNativeTried)) return s_SpotCookie;
            if (nativeReady)
            {
                s_SpotCookieNativeTried = true;
                var loaded = loader(out bool registered);
                if (loaded != null)
                {
                    if (s_SpotCookie != null && s_SpotCookieFallback) UnityEngine.Object.DestroyImmediate(s_SpotCookie);
                    s_SpotCookie = loaded;
                    s_SpotCookieFallback = false;
                    return s_SpotCookie;
                }
                if (!s_SpotCookieFallbackWarned)
                {
                    s_SpotCookieFallbackWarned = true;
                    Debug.LogWarning(registered
                        ? "Unbound: built-in default spot cookie 'Soft.psd' could not be loaded from unity default resources; using procedural fallback."
                        : "Unbound: built-in default spot cookie 'Soft.psd' is not registered in this release profile; using procedural fallback.");
                }
                if (s_SpotCookie != null) return s_SpotCookie;
            }
            s_SpotCookie = CreateProceduralSpotCookie(HideFlags.HideAndDontSave);
            s_SpotCookieFallback = true;
            return s_SpotCookie;
        }

        /// <summary>Procedural linear RGBA32 radial spot-light cookie matching Unity's built-in
        /// `Soft.psd` falloff (opaque center, smooth radial rolloff to 0 at every border texel,
        /// Clamp + Bilinear) for standalone players and headless runs without `unity default resources`.</summary>
        internal static Texture2D CreateProceduralSpotCookie(HideFlags hideFlags = HideFlags.HideAndDontSave)
        {
            const int size = 64;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false, true)
            {
                name = "Soft",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = hideFlags,
            };
            var pixels = new Color32[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float u = (x + 0.5f) / size - 0.5f, v = (y + 0.5f) / size - 0.5f;
                    float r = Mathf.Sqrt(u * u + v * v) * 2f;
                    float a = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.66f, 0.99f, r));
                    byte b = (byte)Mathf.Clamp(Mathf.RoundToInt(a * 255f), 0, 255);
                    pixels[y * size + x] = new Color32(b, b, b, b);
                }
            tex.SetPixels32(pixels);
            tex.Apply(false, false);
            return tex;
        }

        /// <summary>The lights a camera's objects can get.</summary>
        internal static void BeginCamera(Camera camera)
        {
            s_Lights.Clear();
            if (LightingGlobals.UseSceneHeadlight)
            {
                s_Main = null;
                return;
            }
            s_Main = LightingGlobals.MainLightOf();
            int mask = camera != null ? camera.cullingMask : -1;
            ulong sceneMask = camera != null ? camera.EffectiveSceneCullingMask : SceneConstants.GameViewObjects;
            foreach (var l in Light.s_Enabled)
            {
                if (l == null || l.m_Destroyed || !l.isActiveAndEnabled || l == s_Main || l.IsFullyBaked) continue;
                var lgo = l.m_GameObject;
                if (lgo != null && (lgo.EffectiveStageSceneCullingMask & sceneMask) == 0UL) continue;
                if (l.type != LightType.Point && l.type != LightType.Spot && l.type != LightType.Directional) continue;
                // As the scriptable pipelines' culling (Culling.CollectVisibleLights).
                if (l.intensity < LightImportance.MinimumVisibleIntensity || (l.cullingMask & mask) == 0) continue;
                s_Lights.Add(l);
            }
        }

        internal static bool Any => s_Lights.Count > 0;

        /// <summary>The camera's main directional light (null: none).</summary>
        internal static Light Main => s_Main;

        /// <summary>The directional light an object's base pass draws: the main one when its
        /// culling mask has the object's layer, else the most important other directional light
        /// (<see cref="LightImportance"/>) without a cookie that has it (measured:
        /// tests/projects/builtinrp main_light_mask*),
        /// else none.</summary>
        internal static Light BaseLightFor(int layer)
        {
            if (s_Main != null && (s_Main.cullingMask & (1 << layer)) != 0) return s_Main;
            Light best = null;
            float bestValue = float.NegativeInfinity;
            foreach (var l in s_Lights)
            {
                if (l.type != LightType.Directional || l.cookie != null || l.renderMode == LightRenderMode.ForceVertex) continue;
                if ((l.cullingMask & (1 << layer)) == 0) continue;
                float value = LightImportance.Of(l, LightType.Directional, Vector3.zero, 0f, Vector3.zero);
                if (value > bestValue)
                {
                    best = l;
                    bestValue = value;
                }
            }
            return best;
        }

        /// <summary>The camera's lights other than the main one.</summary>
        internal static List<Light> Lights => s_Lights;

        /// <summary>Sorts an object's lights into pixel, vertex and SH ones, with their fades.</summary>
        internal static void Classify(Bounds bounds, int layer, ObjectLights into, Light baseLight = null, bool skipSubtractive = false)
        {
            into.Clear();
            if (s_Lights.Count == 0) return;
            s_Candidates.Clear();
            // The main light ranks with the others (its importance places the fades).
            if (s_Main != null) AddCandidate(-1, bounds, layer);
            for (int i = 0; i < s_Lights.Count; i++) AddCandidate(i, bounds, layer, skipSubtractive);
            LightImportance.Sort(s_Candidates);
            int limit = Math.Max(0, QualitySettings.pixelLightCount);
            // The place of the Auto light that fills the pixel lights.
            int filling = -1;
            for (int k = 0; k < s_Candidates.Count; k++)
            {
                var l = CandidateLight(s_Candidates[k]);
                if (l == baseLight) continue;
                if (l.renderMode == LightRenderMode.ForcePixel || (l.renderMode != LightRenderMode.ForceVertex && into.Pixel.Count < limit))
                {
                    into.Pixel.Add(l);
                    if (l.renderMode != LightRenderMode.ForcePixel && into.Pixel.Count == limit) filling = k;
                }
                else if (l.type != LightType.Directional && into.Vertex.Count < 4) into.Vertex.Add(l);
                else into.AddSpherical(l, 1f);
            }
            // The place in the order whose importance fades the last vertex light: the pixel and
            // vertex lights' count less one, the main light (when it reaches the object) at the
            // order's start included (light_rank_vertex: neither the last vertex light's own place
            // nor no fade matches).
            int lastVertex = into.Vertex.Count + into.Pixel.Count - 1;
            if (filling > 0 && Fade(filling, out float fade))
            {
                into.PixelFade = fade;
                var l = CandidateLight(s_Candidates[filling]);
                if (l.type == LightType.Directional) into.AddSpherical(l, 1f - fade);
                else
                {
                    if (into.Vertex.Count >= 4)
                    {
                        into.Vertex.RemoveAt(3);
                        lastVertex--;
                    }
                    into.Vertex.Insert(0, l);
                }
            }
            if (lastVertex > 2 && Fade(lastVertex, out float vertexFade)) into.VertexFade = vertexFade;
        }

        /// <summary>The share a light at place <paramref name="k"/> of the order keeps (a light at
        /// the order's start, such as one outranking the main light, keeps all of it):
        /// (its importance − the next one's) / (the previous one's − the next one's), within 0..1;
        /// false at either end of the order or when the neighbours are 1000 or more apart.</summary>
        static bool Fade(int k, out float fade)
        {
            fade = 1f;
            if (k <= 0 || k >= s_Candidates.Count - 1) return false;
            float previous = s_Candidates[k - 1].Importance, next = s_Candidates[k + 1].Importance;
            float gap = previous - next;
            if (!(gap < FadeGapLimit)) return false;
            float f = (s_Candidates[k].Importance - next) / (gap + FadeGapEpsilon);
            // Infinite importances (an infinite intensity): no fade.
            if (!float.IsFinite(f)) return false;
            fade = f < 0f ? 0f : (f <= 1f ? f : 1f);
            return true;
        }

        static readonly int s_4LightPosX0 = Shader.PropertyToID("unity_4LightPosX0");
        static readonly int s_4LightPosY0 = Shader.PropertyToID("unity_4LightPosY0");
        static readonly int s_4LightPosZ0 = Shader.PropertyToID("unity_4LightPosZ0");
        static readonly int s_4LightAtten0 = Shader.PropertyToID("unity_4LightAtten0");
        static readonly int s_LightColor = Shader.PropertyToID("unity_LightColor");
        static readonly Vector4[] s_VertexLightColors = new Vector4[8];

        /// <summary>The base pass's vertex lights (unity_4Light*, unity_LightColor). Reuses a static
        /// color array (callers serialize synchronously into GfxStream).</summary>
        internal static void VertexLightProperties(ObjectLights lights, DrawPropertyBuffer into)
        {
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            Vector4 x = default, y = default, z = default, atten = default;
            var colors = s_VertexLightColors;
            Array.Clear(colors, 0, colors.Length);
            int count = Math.Min(lights.Vertex.Count, 4);
            for (int i = 0; i < count; i++)
            {
                var l = lights.Vertex[i];
                var p = l.transform.position;
                x[i] = p.x;
                y[i] = p.y;
                z[i] = p.z;
                atten[i] = 25f / Mathf.Max(l.range * l.range, 1e-8f);
                colors[i] = (Vector4)l.FinalColor(linear) * lights.VertexScale(i, count);
            }
            into.SetVector(s_4LightPosX0, x);
            into.SetVector(s_4LightPosY0, y);
            into.SetVector(s_4LightPosZ0, z);
            into.SetVector(s_4LightAtten0, atten);
            into.SetVectorArray(s_LightColor, colors);
        }

        static readonly int s_WorldSpaceLightPos0 = Shader.PropertyToID("_WorldSpaceLightPos0");
        static readonly int s_LightColor0 = Shader.PropertyToID("_LightColor0");
        static readonly int s_WorldToLight = Shader.PropertyToID("unity_WorldToLight");
        static readonly int s_LightTexture0 = Shader.PropertyToID("_LightTexture0");
        static readonly int s_LightTextureB0 = Shader.PropertyToID("_LightTextureB0");

        static readonly int s_OcclusionMaskSelector = Shader.PropertyToID("unity_OcclusionMaskSelector");
        static readonly Vector4[] s_SelectorVectors =
            { new Vector4(1f, 0f, 0f, 0f), new Vector4(0f, 1f, 0f, 0f), new Vector4(0f, 0f, 1f, 0f), new Vector4(0f, 0f, 0f, 1f) };
        static readonly object[] s_Selectors =
            { s_SelectorVectors[0], s_SelectorVectors[1], s_SelectorVectors[2], s_SelectorVectors[3] };

        /// <summary>unity_OcclusionMaskSelector of a light's passes: its baked occlusion channel,
        /// the first without one (a realtime light, no light; measured in ForwardBase: Unity
        /// 6000.0.71f1, tests/projects/lppv selector.*; the add and deferred light passes take
        /// the same rule, unmeasured). Boxed once.</summary>
        internal static object OcclusionMaskSelector(Light l)
        {
            int channel = l != null ? l.bakingOutput.occlusionMaskChannel : -1;
            return s_Selectors[channel >= 0 && channel < 4 ? channel : 0];
        }

        internal static Vector4 OcclusionMaskSelectorVector(Light l)
        {
            int channel = l != null ? l.bakingOutput.occlusionMaskChannel : -1;
            return s_SelectorVectors[channel >= 0 && channel < 4 ? channel : 0];
        }

        static readonly DrawPropertyBuffer s_AddPassScratch = new DrawPropertyBuffer(8);

        /// <summary>A pixel light's ForwardAdd variables (its colour times <paramref name="scale"/>) and its keyword.</summary>
        internal static string AddPassProperties(Light l, float scale, Dictionary<int, object> into)
        {
            s_AddPassScratch.Clear();
            string kw = AddPassProperties(l, scale, s_AddPassScratch);
            s_AddPassScratch.CopyTo(into);
            s_AddPassScratch.Clear();
            return kw;
        }

        /// <summary>A pixel light's ForwardAdd variables written unboxed into <paramref name="into"/>.</summary>
        internal static string AddPassProperties(Light l, float scale, DrawPropertyBuffer into)
        {
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            var t = l.transform;
            into.SetVector(s_LightColor0, (Vector4)l.FinalColor(linear) * scale);
            into.SetVector(s_OcclusionMaskSelector, OcclusionMaskSelectorVector(l));
            var cookie = l.cookie;
            switch (l.type)
            {
                case LightType.Directional:
                {
                    var forward = t.forward;
                    into.SetVector(s_WorldSpaceLightPos0, new Vector4(-forward.x, -forward.y, -forward.z, 0f));
                    if (cookie != null)
                    {
                        float size = Mathf.Max(l.cookieSize, 1e-4f);
                        into.SetMatrix(s_WorldToLight, Matrix4x4.TRS(new Vector3(0.5f, 0.5f, 0f), Quaternion.identity, new Vector3(1f / size, 1f / size, 1f)) * l.WorldToLocalNoScale);
                        into.SetTexture(s_LightTexture0, cookie);
                        return "DIRECTIONAL_COOKIE";
                    }
                    into.SetMatrix(s_WorldToLight, l.WorldToLocalNoScale);
                    return "DIRECTIONAL";
                }
                case LightType.Spot:
                {
                    var p = t.position;
                    into.SetVector(s_WorldSpaceLightPos0, new Vector4(p.x, p.y, p.z, 1f));
                    float range = Mathf.Max(l.range, 1e-4f);
                    float spread = 2f * Mathf.Tan(l.spotAngle * 0.5f * Mathf.Deg2Rad) / range;
                    var projection = new Matrix4x4(
                        new Vector4(1f / range, 0f, 0f, 0f),
                        new Vector4(0f, 1f / range, 0f, 0f),
                        new Vector4(0f, 0f, 1f / range, spread),
                        new Vector4(0f, 0f, 0f, 0f));
                    into.SetMatrix(s_WorldToLight, projection * l.WorldToLocalNoScale);
                    into.SetTexture(s_LightTexture0, cookie != null ? cookie : SpotCookie);
                    into.SetTexture(s_LightTextureB0, Attenuation);
                    return "SPOT";
                }
                default:
                {
                    var p = t.position;
                    into.SetVector(s_WorldSpaceLightPos0, new Vector4(p.x, p.y, p.z, 1f));
                    float range = Mathf.Max(l.range, 1e-4f);
                    into.SetMatrix(s_WorldToLight, Matrix4x4.TRS(p, t.rotation, new Vector3(range, range, range)).inverseDoublePrecision);
                    if (cookie != null)
                    {
                        into.SetTexture(s_LightTexture0, cookie);
                        into.SetTexture(s_LightTextureB0, Attenuation);
                        return "POINT_COOKIE";
                    }
                    into.SetTexture(s_LightTexture0, Attenuation);
                    return "POINT";
                }
            }
        }

        internal static readonly string[] AddKeywords = { "POINT", "SPOT", "DIRECTIONAL", "POINT_COOKIE", "DIRECTIONAL_COOKIE" };

        static readonly int s_LightPosition = Shader.PropertyToID("unity_LightPosition");
        static readonly int s_LightAtten = Shader.PropertyToID("unity_LightAtten");
        static readonly int s_SpotDirection = Shader.PropertyToID("unity_SpotDirection");
        static readonly Vector4[] s_VertexLitPositions = new Vector4[8];
        static readonly Vector4[] s_VertexLitColors = new Vector4[8];
        static readonly Vector4[] s_VertexLitAtten = new Vector4[8];
        static readonly Vector4[] s_VertexLitDirections = new Vector4[8];

        /// <summary>A vertex-lit (LightMode Vertex) pass's lights: the eight brightest, the main
        /// light first, in view space (unity_LightPosition, unity_LightColor, unity_LightAtten:
        /// spot cone cos and its inverse range, 25 / range², range²; unity_SpotDirection).
        /// Reuses static arrays (callers serialize synchronously into GfxStream).</summary>
        internal static void VertexLitProperties(Bounds bounds, int layer, Matrix4x4 view, DrawPropertyBuffer into)
        {
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            s_Candidates.Clear();
            if (s_Main != null && (s_Main.cullingMask & (1 << layer)) != 0) s_Candidates.Add(new LightImportance.Candidate(-1, float.MaxValue, 0));
            for (int i = 0; i < s_Lights.Count; i++) AddCandidate(i, bounds, layer);
            LightImportance.Sort(s_Candidates);
            var positions = s_VertexLitPositions;
            var colors = s_VertexLitColors;
            var atten = s_VertexLitAtten;
            var directions = s_VertexLitDirections;
            for (int i = 0; i < 8; i++)
            {
                positions[i] = default;
                colors[i] = default;
                atten[i] = new Vector4(-1f, 1f, 0f, 1f);
                directions[i] = new Vector4(0f, 0f, 1f, 0f);
            }
            for (int i = 0; i < s_Candidates.Count && i < 8; i++)
            {
                var l = CandidateLight(s_Candidates[i]);
                var t = l.transform;
                colors[i] = (Vector4)l.FinalColor(linear);
                if (l.type == LightType.Directional)
                {
                    var d = view.MultiplyVector(-t.forward).normalized;
                    positions[i] = new Vector4(d.x, d.y, d.z, 0f);
                    continue;
                }
                var p = view.MultiplyPoint3x4(t.position);
                positions[i] = new Vector4(p.x, p.y, p.z, 1f);
                float range = Mathf.Max(l.range, 1e-4f);
                if (l.type == LightType.Spot)
                {
                    float outer = Mathf.Cos(l.spotAngle * 0.25f * Mathf.Deg2Rad * 2f);
                    float inner = Mathf.Cos(l.spotAngle * 0.25f * Mathf.Deg2Rad);
                    atten[i] = new Vector4(outer, 1f / Mathf.Max(inner - outer, 1e-4f), 25f / (range * range), range * range);
                    var s = view.MultiplyVector(-t.forward).normalized;
                    directions[i] = new Vector4(s.x, s.y, s.z, 0f);
                }
                else atten[i] = new Vector4(-1f, 1f, 25f / (range * range), range * range);
            }
            into.SetVectorArray(s_LightPosition, positions);
            into.SetVectorArray(s_LightColor, colors);
            into.SetVectorArray(s_LightAtten, atten);
            into.SetVectorArray(s_SpotDirection, directions);
        }

        /// <summary>The ambient probe plus the SH lights, seen from the object's center.</summary>
        internal static SphericalHarmonicsL2 WithSphericalLights(SphericalHarmonicsL2 sh, ObjectLights lights, Vector3 center)
        {
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            for (int i = 0; i < lights.Spherical.Count; i++)
            {
                var l = lights.Spherical[i];
                var c = l.FinalColor(linear) * lights.SphericalShare[i];
                if (l.type == LightType.Directional)
                {
                    sh.AddDirectionalLight(-l.transform.forward, c, 0.5f);
                    continue;
                }
                var toLight = l.transform.position - center;
                float d = toLight.magnitude / Mathf.Max(l.range, 1e-4f);
                float atten = 1f / (1f + 25f * d * d);
                sh.AddDirectionalLight(toLight.sqrMagnitude > 1e-12f ? toLight.normalized : Vector3.up, c * atten, 0.5f);
            }
            return sh;
        }
    }
}
