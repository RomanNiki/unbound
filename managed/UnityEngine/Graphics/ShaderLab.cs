using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Rendering;

namespace Unbound.Runtime
{
    internal enum MobileSkyboxKind : byte
    {
        None = 0,
        Procedural = 1,
        SixSided = 2,
        Panoramic = 3,
        Cubemap = 4,
    }

    /// <summary>Compact first-pass ShaderLab render state parsed once per imported shader
    /// (zero per-frame parsing on mobile/standalone renderers).</summary>
    internal struct ShaderPassState
    {
        internal bool Parsed;
        /// <summary>0=Alpha, 1=Opaque, 2=Premul, 3=Additive, 4=PremulAdditive, 5=Multiply, 6=Screen.</summary>
        internal byte BlendMode;
        internal bool HasBlend;
        internal bool BlendFromProps;
        internal bool HasZWrite;
        internal bool ZWrite;
        internal bool ZWriteFromProp;
        /// <summary>Unity CompareFunction (0=default LEqual, 1..8).</summary>
        internal byte ZTest;
        internal bool ZTestFromProp;
        internal bool ColorMaskZero;
        internal bool ColorMaskFromProp;
        internal bool LightingOff;
        internal bool HasSurfaceOrLit;
        internal bool HasStencil;
        internal byte StencilRef;
        internal bool StencilRefFromProp;
        internal byte StencilComp;
        internal bool StencilCompFromProp;
        internal byte StencilOp;
        internal bool StencilOpFromProp;
        internal bool UsesPackedUv;
    }

    /// <summary>The parts of ShaderLab source the engine needs: name, queue, property defaults.</summary>
    internal static class ShaderLab
    {
        static readonly Regex s_ProgramBlock = new Regex(
            @"\b(?:HLSL|CG|GLSL)(?:PROGRAM|INCLUDE)\b[\s\S]*?\bEND(?:HLSL|CG|GLSL)\b",
            RegexOptions.Compiled);
        static readonly Regex s_Comments = new Regex(
            @"/\*[\s\S]*?\*/|//[^\r\n]*",
            RegexOptions.Compiled);

        internal static ShaderPassState ParsePassState(string source)
        {
            var st = new ShaderPassState();
            if (string.IsNullOrEmpty(source)) return st;
            st.Parsed = true;
            st.UsesPackedUv = source.IndexOf("UnpackToVec2", StringComparison.Ordinal) >= 0;
            // Strip comments BEFORE program blocks so a commented-out `// CGPROGRAM` cannot swallow
            // subsequent ShaderLab commands, then inspect only the first SubShader up to the end of
            // its first Pass (so secondary passes like ShadowCaster cannot overwrite Pass 0 state).
            string noComments = s_Comments.Replace(source, " ");
            string stripped = s_ProgramBlock.Replace(noComments, " ");
            st.HasSurfaceOrLit = noComments.IndexOf("#pragma surface", StringComparison.OrdinalIgnoreCase) >= 0
                || ContainsLightModeTag(stripped, "ForwardBase")
                || ContainsLightModeTag(stripped, "UniversalForward")
                || ContainsLightModeTag(stripped, "UniversalForwardOnly");
            int subIdx = stripped.IndexOf("SubShader", StringComparison.OrdinalIgnoreCase);
            if (subIdx < 0) return st;
            stripped = stripped.Substring(subIdx);
            int nextSub = stripped.Length > 9
                ? stripped.IndexOf("SubShader", 9, StringComparison.OrdinalIgnoreCase)
                : -1;
            if (nextSub > 0) stripped = stripped.Substring(0, nextSub);

            // Tokenize with braces isolated so single-line commands like
            // `SubShader { Blend Off Lighting Off Cull Off Pass {} }` parse accurately.
            var tokens = stripped
                .Replace("{", " { ")
                .Replace("}", " } ")
                .Replace(",", " ")
                .Replace(";", " ")
                .Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

            bool inStencil = false;
            int stencilDepth = 0;
            bool inFirstPass = false;
            int passBraceDepth = 0;
            bool passOpenSeen = false;
            int subBraceDepth = 0;
            bool subOpenSeen = false;
            for (int i = 0; i < tokens.Length; i++)
            {
                string tok = tokens[i];
                if (inStencil)
                {
                    if (tok == "{") { stencilDepth++; subBraceDepth++; if (inFirstPass) passBraceDepth++; continue; }
                    if (tok == "}")
                    {
                        stencilDepth--;
                        subBraceDepth--;
                        if (inFirstPass) passBraceDepth--;
                        if (stencilDepth <= 0) inStencil = false;
                        continue;
                    }
                    if (i + 1 < tokens.Length)
                    {
                        string val = tokens[i + 1];
                        if (tok.Equals("Ref", StringComparison.OrdinalIgnoreCase))
                        {
                            if (val.StartsWith("[", StringComparison.Ordinal)) st.StencilRefFromProp = true;
                            else if (byte.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte r)) st.StencilRef = r;
                            i++;
                        }
                        else if (tok.Equals("Comp", StringComparison.OrdinalIgnoreCase) || tok.Equals("CompFront", StringComparison.OrdinalIgnoreCase))
                        {
                            if (val.StartsWith("[", StringComparison.Ordinal)) st.StencilCompFromProp = true;
                            else st.StencilComp = ParseCompareFunction(val);
                            i++;
                        }
                        else if (tok.Equals("Pass", StringComparison.OrdinalIgnoreCase) || tok.Equals("PassFront", StringComparison.OrdinalIgnoreCase))
                        {
                            if (val.StartsWith("[", StringComparison.Ordinal)) st.StencilOpFromProp = true;
                            else st.StencilOp = ParseStencilOp(val);
                            i++;
                        }
                    }
                    continue;
                }

                if (tok == "{")
                {
                    subBraceDepth++;
                    subOpenSeen = true;
                    if (inFirstPass)
                    {
                        passBraceDepth++;
                        passOpenSeen = true;
                    }
                    continue;
                }
                if (tok == "}")
                {
                    subBraceDepth--;
                    if (inFirstPass)
                    {
                        passBraceDepth--;
                        if (passOpenSeen && passBraceDepth <= 0) break;
                    }
                    if (subOpenSeen && subBraceDepth <= 0) break;
                    continue;
                }

                if (!inFirstPass && subOpenSeen && subBraceDepth == 1 && tok.Equals("Pass", StringComparison.OrdinalIgnoreCase))
                {
                    inFirstPass = true;
                    passBraceDepth = 0;
                    passOpenSeen = false;
                    continue;
                }

                if (tok.Equals("Stencil", StringComparison.OrdinalIgnoreCase))
                {
                    st.HasStencil = true;
                    inStencil = true;
                    stencilDepth = 0;
                }
                else if (tok.Equals("ZWrite", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Length)
                {
                    string arg = tokens[++i];
                    st.HasZWrite = true;
                    if (arg.StartsWith("[", StringComparison.Ordinal)) st.ZWriteFromProp = true;
                    else st.ZWrite = arg.Equals("On", StringComparison.OrdinalIgnoreCase) || arg == "1";
                }
                else if (tok.Equals("ZTest", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Length)
                {
                    string arg = tokens[++i];
                    if (arg.StartsWith("[", StringComparison.Ordinal)) st.ZTestFromProp = true;
                    else st.ZTest = ParseCompareFunction(arg);
                }
                else if (tok.Equals("ColorMask", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Length)
                {
                    string arg = tokens[++i];
                    if (arg.StartsWith("[", StringComparison.Ordinal)) st.ColorMaskFromProp = true;
                    else st.ColorMaskZero = arg == "0";
                }
                else if (tok.Equals("Lighting", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Length)
                {
                    string arg = tokens[++i];
                    if (arg.Equals("Off", StringComparison.OrdinalIgnoreCase)) st.LightingOff = true;
                }
                else if (tok.Equals("Blend", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Length)
                {
                    st.HasBlend = true;
                    string src = tokens[++i];
                    if (src.Equals("Off", StringComparison.OrdinalIgnoreCase))
                    {
                        st.BlendMode = 1; // Opaque
                    }
                    else if (i + 1 < tokens.Length)
                    {
                        string dst = tokens[++i];
                        if (src.StartsWith("[", StringComparison.Ordinal) || dst.StartsWith("[", StringComparison.Ordinal))
                            st.BlendFromProps = true;
                        else if (src.Equals("One", StringComparison.OrdinalIgnoreCase) && dst.Equals("OneMinusSrcAlpha", StringComparison.OrdinalIgnoreCase))
                            st.BlendMode = 2; // PremulAlpha
                        else if (src.Equals("SrcAlpha", StringComparison.OrdinalIgnoreCase) && dst.Equals("One", StringComparison.OrdinalIgnoreCase))
                            st.BlendMode = 3; // Additive
                        else if (src.Equals("One", StringComparison.OrdinalIgnoreCase) && dst.Equals("One", StringComparison.OrdinalIgnoreCase))
                            st.BlendMode = 4; // PremulAdditive
                        else if (src.Equals("DstColor", StringComparison.OrdinalIgnoreCase) && dst.Equals("Zero", StringComparison.OrdinalIgnoreCase))
                            st.BlendMode = 5; // Multiply
                        else if (src.Equals("OneMinusDstColor", StringComparison.OrdinalIgnoreCase) && dst.Equals("One", StringComparison.OrdinalIgnoreCase))
                            st.BlendMode = 6; // Screen
                        else if (src.Equals("One", StringComparison.OrdinalIgnoreCase) && dst.Equals("Zero", StringComparison.OrdinalIgnoreCase))
                            st.BlendMode = 1; // Opaque
                        else
                            st.BlendMode = 0; // AlphaBlend
                    }
                }
            }
            return st;
        }

        static bool ContainsLightModeTag(string source, string mode)
        {
            int idx = 0;
            while ((idx = source.IndexOf("LightMode", idx, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                idx += "LightMode".Length;
                int eq = source.IndexOf('=', idx);
                if (eq < 0 || eq - idx > 8) continue;
                int valStart = eq + 1;
                while (valStart < source.Length && (source[valStart] == ' ' || source[valStart] == '\t' || source[valStart] == '"'))
                    valStart++;
                if (valStart + mode.Length <= source.Length
                    && string.Compare(source, valStart, mode, 0, mode.Length, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    int end = valStart + mode.Length;
                    if (end >= source.Length || source[end] == '"' || source[end] == ' ' || source[end] == '\t' || source[end] == '}')
                        return true;
                }
            }
            return false;
        }

        /// <summary>Classifies whether a shader should render through the mobile lit 3D PBR/Blinn-Phong
        /// pipeline or the fast unlit 2D/UI/Sprite/Spine pipeline.</summary>
        internal static bool IsLit3DShader(string shaderName, ShaderPassState ps, bool isCanvas)
        {
            if (isCanvas || ps.LightingOff) return false;
            if (string.IsNullOrEmpty(shaderName)) return false;

            // Explicit unlit / 2D / UI / VFX shader families always use the fast unlit path.
            if (shaderName.StartsWith("UI/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Sprites/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Unlit/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("GUI/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Skybox/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Hidden/", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("/Unlit", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("Particles", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("Spine", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("TextMeshPro", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("tk2d", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (ps.Parsed)
                return ps.HasSurfaceOrLit;

            // Built-in / URP / Mobile / Legacy lit 3D shaders (no project .shader source parsed).
            if (shaderName.Equals("Standard", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Standard (", StringComparison.OrdinalIgnoreCase)
                || shaderName.Equals("Autodesk Interactive", StringComparison.OrdinalIgnoreCase)
                || shaderName.Equals("Diffuse", StringComparison.OrdinalIgnoreCase)
                || shaderName.Equals("Specular", StringComparison.OrdinalIgnoreCase)
                || shaderName.Equals("VertexLit", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Bumped ", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Legacy Shaders/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Nature/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Mobile/Diffuse", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Mobile/Bumped", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Mobile/VertexLit", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("/Lit", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("Simple Lit", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("Complex Lit", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("Baked Lit", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        /// <summary>Returns true for Legacy/Mobile diffuse/specular shaders that use a Blinn-Phong
        /// shading response instead of PBR metallic-roughness.</summary>
        internal static bool IsLegacyBlinnPhongShader(string shaderName)
        {
            if (string.IsNullOrEmpty(shaderName)) return false;
            return shaderName.StartsWith("Mobile/", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Legacy Shaders/", StringComparison.OrdinalIgnoreCase)
                || shaderName.Equals("Diffuse", StringComparison.OrdinalIgnoreCase)
                || shaderName.Equals("Specular", StringComparison.OrdinalIgnoreCase)
                || shaderName.Equals("VertexLit", StringComparison.OrdinalIgnoreCase)
                || shaderName.StartsWith("Bumped ", StringComparison.OrdinalIgnoreCase)
                || shaderName.Contains("Simple Lit", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Maps Unity <c>BlendMode</c> src/dst enum integers to compact mobile blend codes
        /// (<c>0=Alpha, 1=Opaque, 2=Premul, 3=Additive, 4=PremulAdditive, 5=Multiply, 6=Screen</c>).</summary>
        internal static byte MapBlendFactors(int src, int dst)
        {
            if (src == 1 && dst == 0) return 1;  // Opaque
            if (src == 1 && dst == 10) return 2; // Premul
            if (src == 5 && dst == 1) return 3;  // Additive
            if (src == 1 && dst == 1) return 4;  // PremulAdditive
            if (src == 2 && dst == 0) return 5;  // Multiply
            if (src == 4 && dst == 1) return 6;  // Screen
            return 0;                            // Alpha
        }

        /// <summary>Resolves the mobile GPU blend mode for a draw from ShaderLab pass state,
        /// URP/Built-in material blend properties (<c>_SrcBlend</c>/<c>_DstBlend</c>/<c>_Blend</c>/<c>_Surface</c>),
        /// and shader family conventions.</summary>
        internal static byte ResolveMobileBlendMode(
            string shaderName,
            ShaderPassState ps,
            Material mat,
            int queue,
            bool isCanvas,
            bool isParticleOrTrail,
            bool forceAlphaFallback = false)
        {
            bool isOpaqueQueue = queue <= 2500;
            bool urpTransparent = mat != null
                && ((mat.HasProperty("_Surface") && mat.GetFloat("_Surface") >= 0.5f)
                    || mat.IsKeywordEnabled("_SURFACE_TYPE_TRANSPARENT"));

            if (ps.Parsed && ps.HasBlend
                && (!ps.BlendFromProps || (mat != null && mat.HasProperty("_SrcBlend") && mat.HasProperty("_DstBlend"))))
            {
                if (!ps.BlendFromProps)
                    return ps.BlendMode;
                int pSrc = (int)mat.GetFloat("_SrcBlend");
                int pDst = (int)mat.GetFloat("_DstBlend");
                // Ignore default opaque (1,0) on transparent URP/particle materials so _Blend or
                // shader-name blend hints still take effect when ShaderLab uses Blend [_SrcBlend] [_DstBlend].
                if (!(pSrc == 1 && pDst == 0 && (urpTransparent || (isParticleOrTrail && !isOpaqueQueue))))
                    return MapBlendFactors(pSrc, pDst);
            }

            bool isTransparentPass = !isOpaqueQueue || urpTransparent || forceAlphaFallback;
            if (isTransparentPass && mat != null && mat.HasProperty("_SrcBlend") && mat.HasProperty("_DstBlend"))
            {
                int src = (int)mat.GetFloat("_SrcBlend");
                int dst = (int)mat.GetFloat("_DstBlend");
                if (!(src == 1 && dst == 0 && (urpTransparent || isParticleOrTrail)))
                    return MapBlendFactors(src, dst);
            }

            if (isTransparentPass && mat != null && mat.HasProperty("_Blend"))
            {
                int urpBlend = (int)mat.GetFloat("_Blend");
                // URP Surface/Particles _Blend: 0=Alpha, 1=Premultiply, 2=Additive, 3=Multiply
                if (urpBlend == 1) return 2;
                if (urpBlend == 2) return 3;
                if (urpBlend == 3) return 5;
            }

            if (shaderName.IndexOf("PMA Additive", StringComparison.OrdinalIgnoreCase) >= 0
                || shaderName.IndexOf("SkeletonGraphic Additive", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 4; // PremulAdditive
            }
            if (shaderName.IndexOf("Additive", StringComparison.OrdinalIgnoreCase) >= 0)
                return 3; // Additive
            if (shaderName.IndexOf("Multiply", StringComparison.OrdinalIgnoreCase) >= 0)
                return 5; // Multiply
            if (shaderName.IndexOf("Screen", StringComparison.OrdinalIgnoreCase) >= 0
                && shaderName.IndexOf("Spine", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 6; // Screen
            }
            if (shaderName.StartsWith("Spine/", StringComparison.OrdinalIgnoreCase)
                || shaderName.IndexOf("Premultiply", StringComparison.OrdinalIgnoreCase) >= 0
                || shaderName.IndexOf("PMA", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                bool straight = shaderName.IndexOf("Straight", StringComparison.OrdinalIgnoreCase) >= 0
                    || (mat != null && mat.HasProperty("_StraightAlphaInput") && mat.GetFloat("_StraightAlphaInput") > 0.5f)
                    || (mat != null && mat.IsKeywordEnabled("_STRAIGHT_ALPHA_INPUT"));
                return straight ? (byte)0 : (byte)2;
            }
            if (isOpaqueQueue && !urpTransparent && !isCanvas && !forceAlphaFallback)
                return 1; // Opaque
            return 0; // Alpha
        }

        /// <summary>Resolves mobile depth-write and Unity <c>CompareFunction</c> depth-test state.
        /// Guarantees 3D transparent <c>ParticleSystem</c>, <c>TrailRenderer</c>, and <c>LineRenderer</c>
        /// draws depth-test against opaque 3D geometry (<c>LessEqual</c>) without writing depth.</summary>
        internal static (bool DepthWrite, byte DepthComp) ResolveMobileDepthState(
            ShaderPassState ps,
            Material mat,
            int queue,
            byte blendMode,
            bool isOverlay,
            bool isCanvas,
            bool isParticleOrTrail)
        {
            if (isOverlay)
                return (false, 8); // Always

            bool isOpaque = queue <= 2500 && blendMode == 1;
            bool depthWrite;
            if (isParticleOrTrail)
            {
                if (!isOpaque)
                {
                    depthWrite = false;
                }
                else if (ps.Parsed && ps.HasZWrite)
                {
                    depthWrite = ps.ZWriteFromProp && mat != null && mat.HasProperty("_ZWrite")
                        ? mat.GetFloat("_ZWrite") > 0.5f
                        : ps.ZWrite;
                }
                else if (mat != null && mat.HasProperty("_ZWrite"))
                {
                    depthWrite = mat.GetFloat("_ZWrite") > 0.5f;
                }
                else
                {
                    depthWrite = true;
                }
            }
            else if (ps.Parsed && ps.HasZWrite)
            {
                depthWrite = ps.ZWriteFromProp && mat != null && mat.HasProperty("_ZWrite")
                    ? mat.GetFloat("_ZWrite") > 0.5f
                    : ps.ZWrite;
            }
            else if (isCanvas)
            {
                depthWrite = false;
            }
            else if (mat != null && mat.HasProperty("_ZWrite") && !isOpaque)
            {
                depthWrite = mat.GetFloat("_ZWrite") > 0.5f;
            }
            else
            {
                depthWrite = isOpaque;
            }

            byte depthComp;
            if (ps.Parsed && (ps.ZTest != 0 || ps.ZTestFromProp))
            {
                depthComp = ps.ZTestFromProp && mat != null && mat.HasProperty("_ZTest")
                    ? (byte)Math.Clamp((int)mat.GetFloat("_ZTest"), 1, 8)
                    : (ps.ZTest != 0 ? ps.ZTest : (byte)4);
            }
            else
            {
                depthComp = 4; // LessEqual
            }

            return (depthWrite, depthComp);
        }

        /// <summary>Classifies a Unity skybox material for mobile skybox rendering.</summary>
        internal static MobileSkyboxKind ClassifySkyboxKind(Material skyMaterial)
        {
            if (skyMaterial == null) return MobileSkyboxKind.None;
            string name = skyMaterial.shader?.name ?? "";
            if (name.Equals("Skybox/Procedural", StringComparison.OrdinalIgnoreCase))
                return MobileSkyboxKind.Procedural;
            if (name.Equals("Skybox/6 Sided", StringComparison.OrdinalIgnoreCase))
                return MobileSkyboxKind.SixSided;
            if (name.Equals("Skybox/Panoramic", StringComparison.OrdinalIgnoreCase))
                return MobileSkyboxKind.Panoramic;
            if (name.Equals("Skybox/Cubemap", StringComparison.OrdinalIgnoreCase))
                return MobileSkyboxKind.Cubemap;
            if (name.IndexOf("Skybox", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (skyMaterial.HasProperty("_FrontTex") && skyMaterial.GetTexture("_FrontTex") != null)
                    return MobileSkyboxKind.SixSided;
                if (skyMaterial.HasProperty("_Tex") && skyMaterial.GetTexture("_Tex") != null)
                    return MobileSkyboxKind.Cubemap;
                if (skyMaterial.HasProperty("_MainTex") && skyMaterial.GetTexture("_MainTex") != null)
                    return MobileSkyboxKind.Panoramic;
                return MobileSkyboxKind.Procedural;
            }
            if (skyMaterial.HasProperty("_FrontTex") && skyMaterial.HasProperty("_BackTex"))
                return MobileSkyboxKind.SixSided;
            if (skyMaterial.HasProperty("_SkyTint") && skyMaterial.HasProperty("_GroundColor"))
                return MobileSkyboxKind.Procedural;
            if (skyMaterial.HasProperty("_Tex"))
                return MobileSkyboxKind.Cubemap;
            return MobileSkyboxKind.None;
        }

        internal struct MobileSkyboxParams
        {
            public Material Material;
            public MobileSkyboxKind Kind;
            public Vector3 CameraPos;
            public float CubeScale;
            public float RotationDeg;
            public Color SkyTint;
            public Color GroundColor;
            public float Exposure;
            public float AtmosphereThickness;
            public float SunDisk;
            public float SunSize;
            public float SunConvergence;
            public Vector3 ToSun;
            public float SunIntensity;
            public Color Tint;
            public Texture PanoramicTex;
        }

        static readonly int s_SkyPropSkyTint = Shader.PropertyToID("_SkyTint");
        static readonly int s_SkyPropGroundColor = Shader.PropertyToID("_GroundColor");
        static readonly int s_SkyPropAtmosphereThickness = Shader.PropertyToID("_AtmosphereThickness");
        static readonly int s_SkyPropExposure = Shader.PropertyToID("_Exposure");
        static readonly int s_SkyPropRotation = Shader.PropertyToID("_Rotation");
        static readonly int s_SkyPropSunDisk = Shader.PropertyToID("_SunDisk");
        static readonly int s_SkyPropSunSize = Shader.PropertyToID("_SunSize");
        static readonly int s_SkyPropSunSizeConvergence = Shader.PropertyToID("_SunSizeConvergence");
        static readonly int s_SkyPropTint = Shader.PropertyToID("_Tint");
        static readonly int s_SkyPropTex = Shader.PropertyToID("_Tex");
        static readonly int s_SkyPropMainTex = Shader.PropertyToID("_MainTex");
        static readonly int[] s_SkyFacePropIds =
        {
            Shader.PropertyToID("_FrontTex"),
            Shader.PropertyToID("_BackTex"),
            Shader.PropertyToID("_LeftTex"),
            Shader.PropertyToID("_RightTex"),
            Shader.PropertyToID("_UpTex"),
            Shader.PropertyToID("_DownTex"),
        };

        static bool TryReadFloat(Material mat, int id, out float value)
        {
            if (mat.m_Floats.TryGetValue(id, out value)) return true;
            if (mat.HasProperty(id)) { value = mat.GetFloat(id); return true; }
            value = 0f;
            return false;
        }

        static bool TryReadColor(Material mat, int id, out Color value)
        {
            if (mat.m_Vectors.TryGetValue(id, out var v))
            {
                value = new Color(v.x, v.y, v.z, v.w);
                return true;
            }
            if (mat.HasProperty(id)) { value = mat.GetColor(id); return true; }
            value = Color.white;
            return false;
        }

        /// <summary>Extracts shared mobile skybox draw parameters (including perspective and
        /// orthographic skybox cube scaling) so Android and iOS hosts share one rule.</summary>
        internal static bool TryResolveMobileSkybox(Camera cam, out MobileSkyboxParams p)
        {
            p = default;
            if (cam == null) return false;
            var sky = Skybox.Of(cam);
            if (sky == null) return false;
            var kind = ClassifySkyboxKind(sky);
            if (kind == MobileSkyboxKind.None) return false;

            float scale = MathF.Max(1f, cam.nearClipPlane * 2f);
            if (cam.orthographic)
            {
                // Keep the centered skybox cube inscribed sphere larger than the orthographic
                // viewport diagonal at any camera rotation so corners never clip outside the cube.
                float halfH = MathF.Max(cam.orthographicSize, 0.5f);
                float halfW = halfH * MathF.Max(cam.aspect, 1f);
                float diag = MathF.Sqrt(halfW * halfW + halfH * halfH) * 1.15f;
                scale = MathF.Max(scale, diag);
            }

            p.Material = sky;
            p.Kind = kind;
            p.CameraPos = cam.transform.position;
            p.CubeScale = scale;

            if (kind == MobileSkyboxKind.Procedural)
            {
                p.SkyTint = TryReadColor(sky, s_SkyPropSkyTint, out var st) ? st : new Color(0.5f, 0.5f, 0.5f, 1f);
                p.GroundColor = TryReadColor(sky, s_SkyPropGroundColor, out var gc) ? gc : new Color(0.369f, 0.349f, 0.341f, 1f);
                p.Exposure = TryReadFloat(sky, s_SkyPropExposure, out var exp) ? exp : 1.3f;
                p.AtmosphereThickness = TryReadFloat(sky, s_SkyPropAtmosphereThickness, out var atm) ? atm : 1f;
                float sunDisk = TryReadFloat(sky, s_SkyPropSunDisk, out var sd) ? sd : 2f;
                if (sky.IsKeywordEnabled("_SUNDISK_NONE")) sunDisk = 0f;
                p.SunDisk = sunDisk;
                p.SunSize = TryReadFloat(sky, s_SkyPropSunSize, out var ss) ? ss : 0.04f;
                p.SunConvergence = TryReadFloat(sky, s_SkyPropSunSizeConvergence, out var sc) ? sc : 5f;

                var sun = RenderSettings.sun;
                p.ToSun = new Vector3(0.32f, 0.76f, -0.56f).normalized;
                p.SunIntensity = 0f;
                if (sun != null && sun.isActiveAndEnabled && sun.type == LightType.Directional)
                {
                    p.ToSun = (-sun.transform.forward).normalized;
                    p.SunIntensity = Math.Max(sun.intensity, 0f);
                }
                return true;
            }

            p.RotationDeg = TryReadFloat(sky, s_SkyPropRotation, out var rd) ? rd : 0f;
            p.Tint = TryReadColor(sky, s_SkyPropTint, out var tc) ? tc : new Color(0.5f, 0.5f, 0.5f, 1f);
            p.Exposure = TryReadFloat(sky, s_SkyPropExposure, out var te) ? te : 1f;

            if (kind == MobileSkyboxKind.Cubemap || kind == MobileSkyboxKind.Panoramic)
            {
                // Follow-up: Skybox/Cubemap currently samples a 2D/equirectangular fallback via
                // direction-to-UV mode 8 until native mobile texture_cube bindings are wired.
                p.PanoramicTex = kind == MobileSkyboxKind.Cubemap
                    ? (sky.SlotTexture(s_SkyPropTex) ?? sky.SlotTexture(s_SkyPropMainTex))
                    : (sky.SlotTexture(s_SkyPropMainTex) ?? sky.SlotTexture(s_SkyPropTex));
            }
            return true;
        }

        internal static Texture GetSkyboxFaceTexture(Material sky, int faceIndex)
        {
            if (sky == null || (uint)faceIndex >= (uint)s_SkyFacePropIds.Length) return null;
            return sky.SlotTexture(s_SkyFacePropIds[faceIndex]);
        }

        static byte ParseCompareFunction(string name)
        {
            if (int.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
                return (byte)Math.Clamp(n, 0, 8);
            if (name.Equals("Never", StringComparison.OrdinalIgnoreCase)) return 1;
            if (name.Equals("Less", StringComparison.OrdinalIgnoreCase)) return 2;
            if (name.Equals("Equal", StringComparison.OrdinalIgnoreCase)) return 3;
            if (name.Equals("LEqual", StringComparison.OrdinalIgnoreCase)) return 4;
            if (name.Equals("Greater", StringComparison.OrdinalIgnoreCase)) return 5;
            if (name.Equals("NotEqual", StringComparison.OrdinalIgnoreCase)) return 6;
            if (name.Equals("GEqual", StringComparison.OrdinalIgnoreCase)) return 7;
            if (name.Equals("Always", StringComparison.OrdinalIgnoreCase)) return 8;
            return 0;
        }

        static byte ParseStencilOp(string name)
        {
            if (int.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
                return (byte)Math.Clamp(n, 0, 7);
            if (name.Equals("Zero", StringComparison.OrdinalIgnoreCase)) return 1;
            if (name.Equals("Replace", StringComparison.OrdinalIgnoreCase)) return 2;
            if (name.Equals("IncrSat", StringComparison.OrdinalIgnoreCase)) return 3;
            if (name.Equals("DecrSat", StringComparison.OrdinalIgnoreCase)) return 4;
            if (name.Equals("Invert", StringComparison.OrdinalIgnoreCase)) return 5;
            if (name.Equals("IncrWrap", StringComparison.OrdinalIgnoreCase)) return 6;
            if (name.Equals("DecrWrap", StringComparison.OrdinalIgnoreCase)) return 7;
            return 0;
        }
        // What the SubShader Queue scan reads: strings, comments and program blocks (skipped
        // whole), words, braces and `=`.
        static readonly Regex s_QueueScan = new Regex(
            @"""(?:\\.|[^""\\])*""|/\*[\s\S]*?\*/|//[^\r\n]*|\b(?:HLSL|CG|GLSL)(?:PROGRAM|INCLUDE)\b[\s\S]*?\bEND(?:HLSL|CG|GLSL)\b|[A-Za-z_]\w*|[{}=]");
        // A queue name with an optional signed offset right after it, and nothing but whitespace
        // after that.
        static readonly Regex s_Property = new Regex(
            @"(?<attributes>(?:\[[^\]]*\]\s*)*)(\w+)\s*\(\s*""([^""]*)""\s*,\s*(\w+)[^)]*?(?:\(([^)]*)\))?\s*\)\s*=\s*(""[^""]*""(?:\s*\{[^{}]*\})?|\([^()]*\)|[^\s{}()""]+)",
            RegexOptions.Multiline);
        // Strings are consumed first, so comment-like text inside a label/texture stays intact.
        static readonly Regex s_SourceTrivia = new Regex(@"""(?:\\.|[^""\\])*""|/\*[\s\S]*?\*/|//[^\r\n]*");
        static readonly Regex s_PropertiesBlock = new Regex(@"""(?:\\.|[^""\\])*""|\bProperties\s*\{", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static bool IsGapWhiteSpace(ReadOnlySpan<char> span)
        {
            for (int i = 0; i < span.Length; i++)
                if (!char.IsWhiteSpace(span[i]) && span[i] != '\uFEFF') return false;
            return true;
        }

        /// <summary>Finds the first top-level <c>Shader "Name"</c> declaration (ASCII
        /// case-insensitive, skipping comments and leading program blocks), returning the name's
        /// interior slice <c>(start, length)</c> and the index right after the closing quote.</summary>
        static bool TryFindShaderName(string source, out int nameStart, out int nameLength, out int afterQuote)
        {
            nameStart = nameLength = afterQuote = 0;
            if (string.IsNullOrEmpty(source)) return false;
            for (var m = s_QueueScan.Match(source); m.Success; m = m.NextMatch())
            {
                var token = m.Value;
                if (token.Length == 0 || token[0] == '/') continue;
                if (!token.Equals("Shader", StringComparison.OrdinalIgnoreCase)) continue;
                if (m.Index > 0 && (char.IsLetterOrDigit(source[m.Index - 1]) || source[m.Index - 1] == '_'))
                    continue;
                int prevEnd = m.Index + m.Length;
                for (var next = m.NextMatch(); next.Success; next = next.NextMatch())
                {
                    if (!IsGapWhiteSpace(source.AsSpan(prevEnd, next.Index - prevEnd))) break;
                    var nt = next.Value;
                    if (nt.Length > 0 && nt[0] == '/')
                    {
                        prevEnd = next.Index + next.Length;
                        continue;
                    }
                    if (nt.Length >= 3 && nt[0] == '"' && nt[^1] == '"')
                    {
                        nameStart = next.Index + 1;
                        nameLength = nt.Length - 2;
                        afterQuote = next.Index + next.Length;
                        return true;
                    }
                    break;
                }
            }
            return false;
        }

        internal static string Name(string source) =>
            TryFindShaderName(source, out int start, out int length, out _) ? source.Substring(start, length) : null;

        /// <summary>The source with its <c>Shader "Name"</c> declaration naming <paramref name="name"/>
        /// instead; the source itself without one.</summary>
        internal static string Renamed(string source, string name)
        {
            if (!TryFindShaderName(source, out int start, out int length, out _)) return source;
            return source.Substring(0, start) + name + source.Substring(start + length);
        }

        /// <summary>
        /// A SubShader `Queue` tag's value as a render queue, null when Unity does not take it: a
        /// queue name in any case, optionally followed at once by a `+`/`-` integer offset, then
        /// only whitespace (the Unity 6000.0 Manual's "[queue name]" and "[queue name] +
        /// [offset]"; the names' values from its render queues page). Matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/graphicsgaps queue.*: "transparent", "GEOMETRY",
        /// "Geometry-1", "Geometry+0", "Geometry+1 " and "Overlay+5000" are queues; a number
        /// ("2450", "-5", "2000.5"), leading whitespace, spaces around the sign, "Geometry+-3"
        /// and unknown names are not.
        /// </summary>
        internal static int? QueueValue(string value)
        {
            if (string.IsNullOrEmpty(value)) return null;
            int len = value.Length;
            int i = 0;
            while (i < len && ((uint)(value[i] - 'A') <= 'Z' - 'A' || (uint)(value[i] - 'a') <= 'z' - 'a')) i++;
            if (i == 0) return null;
            var name = value.AsSpan(0, i);
            int queue;
            if (name.Equals("background", StringComparison.OrdinalIgnoreCase)) queue = 1000;
            else if (name.Equals("geometry", StringComparison.OrdinalIgnoreCase)) queue = 2000;
            else if (name.Equals("alphatest", StringComparison.OrdinalIgnoreCase)) queue = 2450;
            else if (name.Equals("transparent", StringComparison.OrdinalIgnoreCase)) queue = 3000;
            else if (name.Equals("overlay", StringComparison.OrdinalIgnoreCase)) queue = 4000;
            else return null;

            if (i < len && (value[i] == '+' || value[i] == '-'))
            {
                bool neg = value[i++] == '-';
                int start = i;
                while (i < len && (uint)(value[i] - '0') <= 9u) i++;
                if (i == start) return null;
                if (!int.TryParse(value.AsSpan(start, i - start), NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
                    return null;
                long sum = (long)queue + (neg ? -offset : offset);
                if (sum < int.MinValue || sum > int.MaxValue) return null;
                queue = (int)sum;
            }
            while (i < len)
            {
                if (!char.IsWhiteSpace(value[i])) return null;
                i++;
            }
            return queue;
        }

        /// <summary>A `Queue` tag's value as a render queue ("AlphaTest+10": 2460); Geometry (2000)
        /// for a value Unity does not take, as the Unity 6000.0.71f1 Editor answers
        /// (tests/projects/graphicsgaps queue.*; the value is logged,
        /// <see cref="UndefinedQueueMessage"/>).</summary>
        internal static int QueueTag(string value) => QueueValue(value) ?? 2000;

        /// <summary>The error the Editor logs for a SubShader `Queue` value it does not take, naming
        /// the shader ("Unknown" when the selection is made again for a new pipeline tag; Unity
        /// 6000.0.71f1 Editor, tests/projects/graphicsgaps queue.errors).</summary>
        internal static string UndefinedQueueMessage(string shader, string value) =>
            "Shader " + shader + " uses undefined Queue: '" + value + "'";

        /// <summary>
        /// The first SubShader's `Queue` tag in a source (2000 without one), as a render queue: a
        /// `Tags` block directly in a SubShader, else in the `Category` around it (whose tags its
        /// SubShaders take), not one of a Pass (Queue is a SubShader tag; URP's Simple Lit tags its
        /// Universal2D pass "Transparent", and its materials are Geometry in the Unity
        /// 6000.0.71f1 Editor, tests/projects/urp ssao_lightmap). A SubShader without one reads on
        /// to the next. A fallback only: the SubShader may be another pipeline's or one a LOD
        /// limit skips. <see cref="UnityEngine.Shader.renderQueue"/> answers from the selected
        /// SubShader's declared tag whenever that is known.
        /// </summary>
        /// <summary>The block kinds the Queue scan follows, in their canonical case; other words as
        /// they are.</summary>
        static string QueueBlockKind(string word) =>
            word.Equals("SubShader", StringComparison.OrdinalIgnoreCase) ? "SubShader"
            : word.Equals("Category", StringComparison.OrdinalIgnoreCase) ? "Category"
            : word.Equals("Tags", StringComparison.OrdinalIgnoreCase) ? "Tags"
            : word;

        internal static int Queue(string source)
        {
            if (string.IsNullOrEmpty(source)) return 2000;
            // The kinds of the open blocks (the word before each `{`), and the queue of each
            // open Category's tags (null: none).
            var blocks = new List<string>();
            var categories = new List<string>();
            string word = null;
            bool key = false, equals = false, unbalanced = false;
            int? foundQueue = null;
            for (var m = s_QueueScan.Match(source); m.Success; m = m.NextMatch())
            {
                var token = m.Value;
                string owner = blocks.Count >= 2 && blocks[^1] == "Tags" ? blocks[^2] : null;
                bool tags = owner is "SubShader" or "Category";
                if (token[0] == '"')
                {
                    if (tags && key && equals)
                    {
                        var value = token.Substring(1, token.Length - 2);
                        if (owner == "SubShader") foundQueue ??= QueueTag(value);
                        else categories[^1] = value;
                    }
                    key = tags && !equals && token.Equals("\"Queue\"", StringComparison.OrdinalIgnoreCase);
                    equals = false;
                    word = null;
                    continue;
                }
                if (token == "=")
                {
                    equals = key;
                    continue;
                }
                key = equals = false;
                if (token == "{")
                {
                    // ShaderLab commands are case-insensitive (built-in shaders write Subshader).
                    var kind = word == null ? "" : QueueBlockKind(word);
                    blocks.Add(kind);
                    // A nested Category starts from the enclosing one's tags.
                    if (kind == "Category") categories.Add(categories.Count > 0 ? categories[^1] : null);
                    word = null;
                }
                else if (token == "}")
                {
                    word = null;
                    if (blocks.Count == 0) { unbalanced = true; continue; }
                    var closed = blocks[^1];
                    blocks.RemoveAt(blocks.Count - 1);
                    // A SubShader without a Queue of its own takes its Category's.
                    if (closed == "SubShader" && categories.Count > 0 && categories[^1] is string inherited)
                        foundQueue ??= QueueTag(inherited);
                    if (closed == "Category") categories.RemoveAt(categories.Count - 1);
                }
                else if (token[0] != '/')
                    word = token;
            }
            if (unbalanced || blocks.Count != 0) return 2000;
            return foundQueue ?? 2000;
        }

        static readonly Regex s_Attribute = new Regex("\\[\\s*([^\\]]*?)\\s*\\]");

        /// <summary>A property's attributes: the ones Unity knows as flags, the others (drawers and
        /// decorators) as written, in order.</summary>
        static void Attributes(string text, ShaderPropertyInfo info)
        {
            var others = new List<string>();
            foreach (Match a in s_Attribute.Matches(text))
            {
                var attribute = a.Groups[1].Value;
                switch (attribute)
                {
                    case "HideInInspector": info.Flags |= ShaderPropertyFlags.HideInInspector; break;
                    case "PerRendererData": info.Flags |= ShaderPropertyFlags.PerRendererData; break;
                    case "NoScaleOffset": info.Flags |= ShaderPropertyFlags.NoScaleOffset; break;
                    case "Normal": info.Flags |= ShaderPropertyFlags.Normal; break;
                    case "HDR": info.Flags |= ShaderPropertyFlags.HDR; break;
                    case "Gamma": info.Flags |= ShaderPropertyFlags.Gamma; break;
                    case "NonModifiableTextureData": info.Flags |= ShaderPropertyFlags.NonModifiableTextureData; break;
                    case "MainTexture": info.Flags |= ShaderPropertyFlags.MainTexture; break;
                    case "MainColor": info.Flags |= ShaderPropertyFlags.MainColor; break;
                    default: others.Add(attribute); break;
                }
            }
            info.Attributes = others.Count > 0 ? others.ToArray() : Array.Empty<string>();
        }

        static readonly Regex s_CustomEditor = new Regex(
            "^\\s*CustomEditor\\s+\"([^\"]+)\"\\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex s_PipelineEditor = new Regex(
            "^\\s*CustomEditorForRenderPipeline\\s+\"([^\"]+)\"\\s+\"([^\"]+)\"", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>The shader's `CustomEditor` and its `CustomEditorForRenderPipeline` entries
        /// (editor, pipeline asset type).</summary>
        internal static void Editors(string source, Shader shader)
        {
            var custom = s_CustomEditor.Match(source);
            shader.m_CustomEditor = custom.Success ? custom.Groups[1].Value : null;
            shader.m_PipelineEditors.Clear();
            foreach (Match m in s_PipelineEditor.Matches(source))
                shader.m_PipelineEditors.Add((m.Groups[1].Value, m.Groups[2].Value));
        }

        /// <summary>The shader's <c>Fallback "ShaderName"</c> target at top-level shader body or
        /// enclosing <c>Category</c> scope (null when absent or <c>Fallback Off</c>). Ignores
        /// comments, program blocks, and non-<c>Category</c> nested blocks.</summary>
        internal static string Fallback(string source)
        {
            if (string.IsNullOrEmpty(source)) return null;
            var scopes = new List<bool>();
            string prevWord = null;
            bool expectTarget = false;
            string result = null;
            for (var m = s_QueueScan.Match(source); m.Success; m = m.NextMatch())
            {
                var token = m.Value;
                if (token.Length == 0 || token[0] == '/' || token.StartsWith("HLSL", StringComparison.Ordinal)
                    || token.StartsWith("CG", StringComparison.Ordinal) || token.StartsWith("GLSL", StringComparison.Ordinal))
                    continue;
                if (token == "{")
                {
                    bool inScope = scopes.Count == 0
                        ? string.Equals(prevWord, "Shader", StringComparison.OrdinalIgnoreCase)
                        : scopes[^1] && string.Equals(prevWord, "Category", StringComparison.OrdinalIgnoreCase);
                    scopes.Add(inScope);
                    prevWord = null;
                    expectTarget = false;
                    continue;
                }
                if (token == "}")
                {
                    if (scopes.Count > 0) scopes.RemoveAt(scopes.Count - 1);
                    prevWord = null;
                    expectTarget = false;
                    continue;
                }
                bool active = scopes.Count > 0 && scopes[^1];
                if (!active)
                {
                    if (token[0] != '"' && token != "=") prevWord = token;
                    expectTarget = false;
                    continue;
                }
                if (expectTarget)
                {
                    expectTarget = false;
                    prevWord = null;
                    if (token[0] == '"' && token.Length >= 2)
                        result = token.Substring(1, token.Length - 2);
                    else if (token.Equals("Off", StringComparison.OrdinalIgnoreCase))
                        result = null;
                    continue;
                }
                if (token.Equals("Fallback", StringComparison.OrdinalIgnoreCase))
                {
                    expectTarget = true;
                    prevWord = null;
                }
                else if (token[0] != '"' && token != "=")
                {
                    prevWord = token;
                }
            }
            return result;
        }

        static readonly Regex s_NonNewline = new Regex(@"[^\r\n]", RegexOptions.Compiled);
        static readonly Regex s_SubShaderDecl = new Regex(@"\bSubShader\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex s_UsePassDecl = new Regex(@"\bUsePass\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex s_FallbackDecl = new Regex(@"\bFallback\s+""[^""]+""", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex s_RenderPipelineTag = new Regex(@"""RenderPipeline""\s*=", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex s_LodDecl = new Regex(@"\bLOD\s+\d+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex s_TangentSemantic = new Regex(@":\s*TANGENT0?\b|\bappdata_(?:tan|full)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex s_TangentFieldDecl = new Regex(@"\b(?<field>[A-Za-z_]\w*)\s*:\s*TANGENT0?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex s_ParamHasSemantic = new Regex(@":\s*(?<sem>[A-Za-z_]\w*)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex s_ParamTypeAndName = new Regex(@"\b(?<type>[A-Za-z_]\w*)\s+(?<name>[A-Za-z_]\w*)\s*(?:$|:)", RegexOptions.Compiled);
        static readonly Regex s_OutParam = new Regex(@"\bout\b", RegexOptions.Compiled);

        static string BlankComments(string source) =>
            s_SourceTrivia.Replace(source, m => m.Value[0] == '"' ? m.Value : s_NonNewline.Replace(m.Value, " "));

        static string BlankCommentsAndStrings(string source) =>
            s_SourceTrivia.Replace(source, m => s_NonNewline.Replace(m.Value, " "));

        static string ExtractBracedBlock(string text, int openBraceIndex)
        {
            if (openBraceIndex < 0 || openBraceIndex >= text.Length || text[openBraceIndex] != '{')
                return null;
            int depth = 1;
            for (int i = openBraceIndex + 1; i < text.Length; i++)
            {
                if (text[i] == '{') depth++;
                else if (text[i] == '}' && --depth == 0)
                    return text.Substring(openBraceIndex + 1, i - openBraceIndex - 1);
            }
            return null;
        }

        /// <summary>Whether shader program source has an active vertex-shader input using a
        /// <c>TANGENT</c>/<c>TANGENT0</c> semantic or <c>appdata_tan</c>/<c>appdata_full</c>
        /// <c>.tangent</c>. Returns null (so <see cref="UnityEngine.Shader.HasTangentChannelPass"/>
        /// emits <c>Stubs.Ignored</c>) whenever preprocessor conditionals/includes/variants
        /// (<c>#include</c>, <c>#include_with_pragmas</c>, <c>#if</c>/<c>#ifdef</c>/<c>#ifndef</c>,
        /// <c>#pragma surface</c>/<c>shader_feature*</c>/<c>multi_compile*</c>), multi-SubShader
        /// constructs, or unresolvable/unread vertex inputs make static analysis ambiguous.</summary>
        internal static bool? HasTangentChannel(string source, bool isPassProgram = false)
        {
            if (string.IsNullOrEmpty(source)) return false;
            string stripped = BlankComments(source);
            if (!isPassProgram)
            {
                if (s_SubShaderDecl.Matches(stripped).Count > 1
                    || s_UsePassDecl.IsMatch(stripped)
                    || s_FallbackDecl.IsMatch(stripped)
                    || s_RenderPipelineTag.IsMatch(stripped)
                    || s_LodDecl.IsMatch(stripped))
                    return null;
            }

            string vertexFunc = null;
            using var reader = new System.IO.StringReader(stripped);
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                var trimmed = line.TrimStart();
                if (trimmed.Length == 0 || trimmed[0] != '#') continue;
                var parts = trimmed.Substring(1).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;
                var dir = parts[0];
                if (dir == "include" || dir == "include_with_pragmas"
                    || dir == "if" || dir == "ifdef" || dir == "ifndef" || dir == "elif" || dir == "define")
                    return null;
                if (dir == "pragma" && parts.Length >= 2)
                {
                    var pragma = parts[1];
                    if (!isPassProgram && (pragma == "exclude_renderers" || pragma == "only_renderers"))
                        return null;
                    if (pragma == "surface"
                        || pragma.StartsWith("shader_feature", StringComparison.Ordinal)
                        || pragma.StartsWith("multi_compile", StringComparison.Ordinal))
                        return null;
                    if (pragma == "vertex" && parts.Length >= 3)
                    {
                        if (vertexFunc != null && vertexFunc != parts[2])
                            return null;
                        vertexFunc = parts[2];
                    }
                }
            }

            string code = BlankCommentsAndStrings(source);
            if (!s_TangentSemantic.IsMatch(code))
                return false;

            if (string.IsNullOrEmpty(vertexFunc))
                return null;

            var fnMatches = Regex.Matches(code, $@"\b{Regex.Escape(vertexFunc)}\s*\((?<params>[^)]*)\)\s*(?::\s*[A-Za-z_]\w*\s*)?\{{");
            if (fnMatches.Count != 1)
                return null;
            var fnMatch = fnMatches[0];
            string body = ExtractBracedBlock(code, fnMatch.Index + fnMatch.Length - 1);
            if (body == null)
                return null;

            string rawParams = fnMatch.Groups["params"].Value.Trim();
            if (rawParams.Length == 0 || rawParams == "void")
                return false;

            bool anyAmbiguous = false;
            foreach (var rawParam in rawParams.Split(','))
            {
                var p = rawParam.Trim();
                if (p.Length == 0 || s_OutParam.IsMatch(p)) continue;

                var semMatch = s_ParamHasSemantic.Match(p);
                if (semMatch.Success)
                {
                    var sem = semMatch.Groups["sem"].Value;
                    if (sem.Equals("TANGENT", StringComparison.OrdinalIgnoreCase)
                        || sem.Equals("TANGENT0", StringComparison.OrdinalIgnoreCase))
                    {
                        var tm = s_ParamTypeAndName.Match(p);
                        if (!tm.Success) { anyAmbiguous = true; continue; }
                        if (Regex.IsMatch(body, $@"\b{Regex.Escape(tm.Groups["name"].Value)}\b"))
                            return true;
                        anyAmbiguous = true;
                    }
                    continue;
                }

                var typeNameMatch = s_ParamTypeAndName.Match(p);
                if (!typeNameMatch.Success) { anyAmbiguous = true; continue; }
                string pType = typeNameMatch.Groups["type"].Value;
                string pName = typeNameMatch.Groups["name"].Value;

                if (pType == "appdata_tan" || pType == "appdata_full")
                {
                    if (Regex.IsMatch(body, $@"\b{Regex.Escape(pName)}\s*\.\s*tangent\b"))
                        return true;
                    anyAmbiguous = true;
                    continue;
                }

                var structMatch = Regex.Match(code, $@"\bstruct\s+{Regex.Escape(pType)}\s*\{{(?<fields>[^}}]*)\}}");
                if (!structMatch.Success) { anyAmbiguous = true; continue; }
                foreach (Match fieldMatch in s_TangentFieldDecl.Matches(structMatch.Groups["fields"].Value))
                {
                    string field = fieldMatch.Groups["field"].Value;
                    if (Regex.IsMatch(body, $@"\b{Regex.Escape(pName)}\s*\.\s*{Regex.Escape(field)}\b"))
                        return true;
                    anyAmbiguous = true;
                }
            }

            return anyAmbiguous ? null : false;
        }

        /// <summary>Whether simple single-SubShader in-memory ShaderLab source declares GPU instancing
        /// (<c>#pragma multi_compile_instancing</c> or <c>#pragma surface ...</c> without <c>noinstancing</c>).
        /// Returns null (so <see cref="UnityEngine.Shader.HasInstancingPass"/> emits <c>Stubs.Ignored</c>)
        /// when the source uses constructs requiring full SubShader/pass resolution (<c>UsePass</c>,
        /// <c>Fallback "..."</c>, multiple <c>SubShader</c> blocks, <c>RenderPipeline</c>, <c>LOD</c>,
        /// <c>#pragma exclude_renderers</c>/<c>only_renderers</c>, or <c>#include_with_pragmas</c>).</summary>
        internal static bool? HasInstancing(string source)
        {
            if (string.IsNullOrEmpty(source)) return false;
            string stripped = BlankComments(source);
            if (s_SubShaderDecl.Matches(stripped).Count > 1
                || s_UsePassDecl.IsMatch(stripped)
                || s_FallbackDecl.IsMatch(stripped)
                || s_RenderPipelineTag.IsMatch(stripped)
                || s_LodDecl.IsMatch(stripped))
                return null;

            bool sawIncludeWithPragmas = false;
            bool hasInstancing = false;
            using var reader = new System.IO.StringReader(stripped);
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                var trimmed = line.TrimStart();
                if (trimmed.Length == 0 || trimmed[0] != '#') continue;
                var parts = trimmed.Substring(1).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;
                if (parts[0] == "include_with_pragmas")
                {
                    sawIncludeWithPragmas = true;
                }
                else if (parts[0] == "pragma" && parts.Length >= 2)
                {
                    if (parts[1] == "exclude_renderers" || parts[1] == "only_renderers")
                        return null;
                    if (parts[1] == "multi_compile_instancing")
                    {
                        hasInstancing = true;
                    }
                    else if (parts[1] == "surface")
                    {
                        bool noInstancing = false;
                        for (int i = 4; i < parts.Length; i++)
                            if (parts[i] == "noinstancing") { noInstancing = true; break; }
                        if (!noInstancing) hasInstancing = true;
                    }
                }
            }
            if (hasInstancing) return true;
            return sawIncludeWithPragmas ? null : false;
        }

        /// <summary>A texture property's dimension by its type keyword, in any case (measured,
        /// tests/projects/droppedparams dims.*: `2d`, `cube`, `cubearray` and `any` declare textures
        /// as their capitalised forms do); null for a type that is not a texture.</summary>
        static TextureDimension? TextureDimensionOf(string type) => type.ToLowerInvariant() switch
        {
            "2d" => TextureDimension.Tex2D,
            "3d" => TextureDimension.Tex3D,
            "cube" => TextureDimension.Cube,
            "2darray" => TextureDimension.Tex2DArray,
            "cubearray" => TextureDimension.CubeArray,
            "any" => TextureDimension.Any,
            _ => null,
        };

        /// <summary>The body of the source's `Properties` block, comments blanked (null: the
        /// source has no `Properties` block, so it declares no properties).</summary>
        internal static string PropertiesBlock(string source) => PropertiesBlock(source, out _, out _);

        static string PropertiesBlock(string source, out int open, out bool closed)
        {
            open = -1;
            closed = false;
            source = BlankComments(source);
            foreach (Match m in s_PropertiesBlock.Matches(source))
                if (m.Value[0] != '"') { open = m.Index + m.Length - 1; break; }
            if (open < 0) return null;
            int depth = 1, end = open + 1;
            for (; end < source.Length; end++)
            {
                if (source[end] == '"')
                {
                    for (end++; end < source.Length; end++)
                        if (source[end] == '\\') end++;
                        else if (source[end] == '"') break;
                }
                else if (source[end] == '{') depth++;
                else if (source[end] == '}' && --depth == 0) break;
            }
            closed = depth == 0;
            return source.Substring(open + 1, Math.Max(0, end - open - 1));
        }

        // The existing property reader also sees Properties text inside embedded programs.
        // A profiler layout needs the actual block directly within the Shader declaration.
        static bool IsShaderPropertiesBlock(string source, int open)
        {
            if (!TryFindShaderName(source, out _, out _, out int prevEnd)) return false;
            var token = s_QueueScan.Match(source, prevEnd);
            while (token.Success && token.Value.Length > 0 && token.Value[0] == '/')
            {
                if (!IsGapWhiteSpace(source.AsSpan(prevEnd, token.Index - prevEnd))) return false;
                prevEnd = token.Index + token.Length;
                token = token.NextMatch();
            }
            if (!token.Success || !IsGapWhiteSpace(source.AsSpan(prevEnd, token.Index - prevEnd))
                || token.Length != 1 || source[token.Index] != '{')
                return false;
            int depth = 1;
            for (token = token.NextMatch(); token.Success && token.Index <= open; token = token.NextMatch())
            {
                if (token.Index == open) return depth == 1 && token.Length == 1;
                if (token.Length != 1) continue;
                if (source[token.Index] == '{') depth++;
                else if (source[token.Index] == '}' && --depth == 0) return false;
            }
            return false;
        }

        static bool HasShaderDeclaration(string source)
        {
            if (!TryFindShaderName(source, out _, out _, out int prevEnd)) return false;
            var token = s_QueueScan.Match(source, prevEnd);
            while (token.Success && token.Value.Length > 0 && token.Value[0] == '/')
            {
                if (!IsGapWhiteSpace(source.AsSpan(prevEnd, token.Index - prevEnd))) return false;
                prevEnd = token.Index + token.Length;
                token = token.NextMatch();
            }
            return token.Success && IsGapWhiteSpace(source.AsSpan(prevEnd, token.Index - prevEnd))
                && token.Length == 1 && source[token.Index] == '{';
        }

        internal static List<ShaderPropertyInfo> Properties(string source) => Properties(source, out _);

        internal static List<ShaderPropertyInfo> Properties(string source, out bool layoutKnown)
        {
            var list = new List<ShaderPropertyInfo>();
            var block = PropertiesBlock(source, out int opening, out layoutKnown);
            if (block == null)
            {
                layoutKnown = HasShaderDeclaration(source);
                return list;
            }
            layoutKnown &= IsShaderPropertiesBlock(source, opening);
            int parsedThrough = 0;
            foreach (Match m in s_Property.Matches(block))
            {
                layoutKnown &= block.AsSpan(parsedThrough, m.Index - parsedThrough).IsWhiteSpace();
                parsedThrough = m.Index + m.Length;
                var type = m.Groups[3].Value.ToLowerInvariant();
                var value = m.Groups[5].Value.Trim();
                var info = new ShaderPropertyInfo { Name = m.Groups[1].Value, Description = m.Groups[2].Value };
                Attributes(m.Groups["attributes"].Value, info);
                switch (type)
                {
                    case "color":
                    case "vector":
                    {
                        info.Type = type == "color" ? ShaderPropertyType.Color : ShaderPropertyType.Vector;
                        var parts = value.Trim('(', ')').Split(',');
                        // A colour written with three components is opaque (measured: Standard's
                        // `_EmissionColor = (0,0,0)` reads (0,0,0,1), tests/projects/modelimport).
                        var v = type == "color" && parts.Length == 3 ? new Vector4(0, 0, 0, 1) : new Vector4();
                        for (int i = 0; i < 4 && i < parts.Length; i++)
                            if (float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var f)) v[i] = f;
                        info.DefaultValue = v;
                        break;
                    }
                    default:
                        if (TextureDimensionOf(type) is TextureDimension dimension)
                        {
                            info.Type = ShaderPropertyType.Texture;
                            info.Dimension = dimension;
                            info.DefaultTexture = value.Split('"').Length > 1 ? value.Split('"')[1] : "";
                            break;
                        }
                        layoutKnown &= type is "float" or "range" or "int" or "integer";
                        // `Int` is the legacy type, a float (measured, 6000.0); `Integer` is an int.
                        info.Type = type == "range" ? ShaderPropertyType.Range : type == "integer" ? ShaderPropertyType.Int : ShaderPropertyType.Float;
                        if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) info.DefaultValue = new Vector4(number, 0, 0, 0);
                        // A Range's limits (Shader.GetPropertyRangeLimits; measured,
                        // tests/projects/graphicsgaps materialProperty._Rng.range).
                        if (info.Type == ShaderPropertyType.Range)
                        {
                            var limits = m.Groups[4].Value.Split(',');
                            if (limits.Length == 2
                                && float.TryParse(limits[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var min)
                                && float.TryParse(limits[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var max))
                                info.Range = new Vector2(min, max);
                        }
                        break;
                }
                // Names get their ids as the shader is read, as in Unity (ids order texture names).
                Shader.RegisterPropertyName(info);
                list.Add(info);
            }
            layoutKnown &= block.AsSpan(parsedThrough).IsWhiteSpace();
            return list;
        }

        static bool TryReadJsonIntField(string json, string key, out int value)
        {
            value = 0;
            int idx = 0;
            while (idx < json.Length)
            {
                int pos = json.IndexOf(key, idx, StringComparison.Ordinal);
                if (pos < 0) return false;
                int p = pos + key.Length;
                while (p < json.Length && char.IsWhiteSpace(json[p])) p++;
                if (p < json.Length && json[p] == ':')
                {
                    p++;
                    while (p < json.Length && char.IsWhiteSpace(json[p])) p++;
                    int start = p;
                    if (p < json.Length && json[p] == '-') p++;
                    while (p < json.Length && json[p] >= '0' && json[p] <= '9') p++;
                    if (p > start && int.TryParse(json.AsSpan(start, p - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                        return true;
                }
                idx = pos + key.Length;
            }
            return false;
        }

        /// <summary>Synthesizes a minimal ShaderLab header (Lit/Unlit, Queue, Blend, ZWrite) from a
        /// URP/HDRP <c>.shadergraph</c> JSON asset so mobile and standalone players infer surface
        /// type and lighting mode without running the Editor ShaderGraph compiler.</summary>
        internal static string SynthesizeFromShaderGraph(string name, string graphJson)
        {
            if (string.IsNullOrEmpty(graphJson))
                return $"Shader \"{name}\" {{ SubShader {{ Pass {{ Tags {{ \"LightMode\" = \"UniversalForward\" }} }} }} }}";
            bool isUnlit = graphJson.Contains("UniversalUnlitSubTarget", StringComparison.Ordinal)
                && !graphJson.Contains("UniversalLitSubTarget", StringComparison.Ordinal);
            bool isTransparent = TryReadJsonIntField(graphJson, "\"m_SurfaceType\"", out int surfaceType) && surfaceType == 1;
            string queue = isTransparent
                ? "Tags { \"Queue\" = \"Transparent\" \"RenderType\" = \"Transparent\" } "
                : "";
            string blend = "";
            if (isTransparent)
            {
                int blendMode = TryReadJsonIntField(graphJson, "\"m_BlendMode\"", out int bm) ? bm : 0;
                blend = blendMode switch
                {
                    1 => "Blend One OneMinusSrcAlpha ZWrite Off ",
                    2 => "Blend SrcAlpha One ZWrite Off ",
                    3 => "Blend DstColor Zero ZWrite Off ",
                    _ => "Blend SrcAlpha OneMinusSrcAlpha ZWrite Off ",
                };
            }
            return isUnlit
                ? $"Shader \"{name}\" {{ SubShader {{ {queue}Lighting Off Pass {{ {blend}}} }} }}"
                : $"Shader \"{name}\" {{ SubShader {{ {queue}Pass {{ Tags {{ \"LightMode\" = \"UniversalForward\" }} {blend}}} }} }}";
        }
    }
}
