using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Unbound.Runtime
{
    /// <summary>
    /// Standalone runtime fallback for model-embedded materials (<c>m_UnboundMaterialImport</c>)
    /// and default model materials when <c>UnityEditor</c> is not loaded (e.g. Android / iOS
    /// player builds). Converts the native model importer's material description to the active
    /// render pipeline's default shader (or Built-in <c>Standard</c>) and swaps Built-in
    /// <c>Default-Material</c> slots on imported models to <see cref="RenderPipelineAsset.defaultMaterial"/>.
    /// </summary>
    internal static class ModelMaterialImportRuntime
    {
        static readonly int s_Color = Shader.PropertyToID("_Color");
        static readonly int s_BaseColor = Shader.PropertyToID("_BaseColor");
        static readonly int s_MainTex = Shader.PropertyToID("_MainTex");
        static readonly int s_BaseMap = Shader.PropertyToID("_BaseMap");
        static readonly int s_BumpMap = Shader.PropertyToID("_BumpMap");
        static readonly int s_EmissionMap = Shader.PropertyToID("_EmissionMap");

        readonly struct TextureSlotData
        {
            public readonly Texture Texture;
            public readonly Vector2 Offset;
            public readonly Vector2 Scale;

            public TextureSlotData(Texture texture, Vector2 offset, Vector2 scale)
            {
                Texture = texture;
                Offset = offset;
                Scale = scale;
            }
        }

        sealed class ParsedDescription
        {
            public bool IsLegacy;
            public readonly Dictionary<string, float> Floats = new Dictionary<string, float>(StringComparer.Ordinal);
            public readonly Dictionary<string, Vector4> Vectors = new Dictionary<string, Vector4>(StringComparer.Ordinal);
            public readonly Dictionary<string, TextureSlotData> Textures = new Dictionary<string, TextureSlotData>(StringComparer.Ordinal);
        }

        internal static void Apply(Material material, YNode import, IReferenceResolver resolver)
        {
            if (material == null || import == null) return;
            var parsed = Read(import, resolver);
            var pipeline = GraphicsSettings.currentRenderPipeline;
            if (pipeline != null && AssetDatabaseRuntime.WhenLoaded(pipeline, () =>
                {
                    using (ObjectRegistry.AsAssets()) ApplyResolved(material, parsed, pipeline);
                }))
                return;
            using (ObjectRegistry.AsAssets()) ApplyResolved(material, parsed, pipeline);
        }

        internal static void UsePipelineDefault(LoadedFile file)
        {
            if (file == null) return;
            var pipeline = GraphicsSettings.currentRenderPipeline;
            if (pipeline != null && AssetDatabaseRuntime.WhenLoaded(pipeline, () => ReplaceBuiltinDefault(file, pipeline)))
                return;
            ReplaceBuiltinDefault(file, pipeline);
        }

        static void ReplaceBuiltinDefault(LoadedFile file, RenderPipelineAsset pipeline)
        {
            var replacement = pipeline != null ? pipeline.defaultMaterial : null;
            if (replacement == null) return;
            var builtin = BuiltinShaders.Resolve(BuiltinShaders.ExtraGuid, BuiltinShaders.DefaultMaterialFileId) as Material;
            if (builtin == null) return;
            foreach (var obj in file.Objects.Values)
            {
                if (obj is not Renderer renderer || renderer.m_Materials == null) continue;
                for (int i = 0; i < renderer.m_Materials.Length; i++)
                {
                    if (ReferenceEquals(renderer.m_Materials[i], builtin))
                        renderer.m_Materials[i] = replacement;
                }
            }
        }

        static ParsedDescription Read(YNode import, IReferenceResolver resolver)
        {
            var d = new ParsedDescription
            {
                IsLegacy = string.Equals(import.Str("importer"), "legacy", StringComparison.Ordinal),
            };
            foreach (var (key, value) in Entries(import.Get("floats")))
                d.Floats[key] = value.AsFloat();
            foreach (var (key, value) in Entries(import.Get("vectors")))
                d.Vectors[key] = new Vector4(value.Float("x"), value.Float("y"), value.Float("z"), value.Float("w"));
            foreach (var (key, value) in Entries(import.Get("textures")))
            {
                var reference = value.Ref("texture");
                var tex = reference.IsNull || resolver == null ? null : resolver.Resolve(reference, typeof(Texture)) as Texture;
                d.Textures[key] = new TextureSlotData(tex, value.Vector2("offset"), value.Vector2("scale"));
            }
            return d;
        }

        static IEnumerable<(string, YNode)> Entries(YNode map)
        {
            if (map == null || map.Kind != YKind.Map) yield break;
            for (int i = 0; i < map.Keys.Length; i++)
                yield return (map.Keys[i], map.Values[i]);
        }

        static void ApplyResolved(Material material, ParsedDescription d, RenderPipelineAsset pipeline)
        {
            var shader = pipeline != null ? pipeline.defaultShader : null;
            if (shader == null) shader = Shader.Find("Standard");
            if (shader == null) return;

            if (material.shader != shader)
            {
                material.StartWith(shader);
                material.MarkDirty();
            }

            float opacity = 1f;
            if (!d.IsLegacy && d.Floats.TryGetValue("Opacity", out float explicitOpacity))
            {
                opacity = explicitOpacity;
            }
            else
            {
                if (d.Floats.TryGetValue("TransparencyFactor", out float transparencyFactor))
                    opacity = transparencyFactor == 1f ? 1f : 1f - transparencyFactor;
                if (opacity == 1f && d.Vectors.TryGetValue("TransparentColor", out Vector4 transparentColor))
                    opacity = transparentColor.x == 1f ? 1f : 1f - transparentColor.x;
            }

            bool isTransparent = opacity < 1f || d.Textures.ContainsKey("TransparentColor");
            bool isSrp = pipeline != null;
            ApplyBlendMode(material, isTransparent, isSrp);

            int mainColorId = shader.FlaggedProperty(ShaderPropertyFlags.MainColor, s_Color);
            int mainTexId = shader.FlaggedProperty(ShaderPropertyFlags.MainTexture, s_MainTex);
            bool textured = false;

            if (d.Textures.TryGetValue("DiffuseColor", out var diffuseTex) && diffuseTex.Texture != null)
            {
                Color color = Color.white;
                if (!d.IsLegacy && d.Floats.TryGetValue("DiffuseFactor", out float diffuseFactor))
                    color *= diffuseFactor;
                color.a = opacity;
                SetMainTexture(material, mainTexId, diffuseTex, isSrp);
                SetMainColor(material, mainColorId, color, isSrp);
                textured = true;
            }
            else if (d.Vectors.TryGetValue("DiffuseColor", out Vector4 diffuseVec))
            {
                Color color = new Color(diffuseVec.x, diffuseVec.y, diffuseVec.z, opacity);
                if (!d.IsLegacy)
                {
                    if (!isSrp && d.Floats.TryGetValue("DiffuseFactor", out float diffuseFactor))
                        color = new Color(color.r * diffuseFactor, color.g * diffuseFactor, color.b * diffuseFactor, opacity);
                    if (QualitySettings.activeColorSpace == ColorSpace.Linear)
                    {
                        color = color.gamma;
                        color.a = opacity;
                    }
                }
                SetMainColor(material, mainColorId, color, isSrp);
            }
            else if (opacity < 1f)
            {
                SetMainColor(material, mainColorId, new Color(1f, 1f, 1f, opacity), isSrp);
            }

            if ((d.Textures.TryGetValue("Bump", out var bumpTex) && bumpTex.Texture != null)
                || (d.Textures.TryGetValue("NormalMap", out bumpTex) && bumpTex.Texture != null))
            {
                SetTexture(material, s_BumpMap, bumpTex);
                material.EnableKeyword("_NORMALMAP");
                if (!d.IsLegacy && d.Floats.TryGetValue("BumpFactor", out float bumpFactor))
                    material.SetFloat("_BumpScale", bumpFactor);
                textured = true;
            }

            if (d.Textures.TryGetValue("EmissiveColor", out var emissiveTex) && emissiveTex.Texture != null)
            {
                material.SetColor("_EmissionColor", Color.white);
                SetTexture(material, s_EmissionMap, emissiveTex);
                bool enableEmission = d.IsLegacy
                    || (d.Floats.TryGetValue("EmissiveFactor", out float emissiveFactor) && emissiveFactor > 0f);
                if (enableEmission)
                {
                    material.EnableKeyword("_EMISSION");
                    material.globalIlluminationFlags |= d.IsLegacy
                        ? MaterialGlobalIlluminationFlags.BakedEmissive
                        : MaterialGlobalIlluminationFlags.RealtimeEmissive;
                }
                textured = true;
            }
            else if (!d.IsLegacy && d.Vectors.TryGetValue("EmissiveColor", out Vector4 emissiveVec) && emissiveVec.magnitude > emissiveVec.w)
            {
                float emissiveFactor = 0f;
                if (d.Floats.TryGetValue("EmissiveFactor", out emissiveFactor))
                    emissiveVec *= emissiveFactor;
                material.SetColor("_EmissionColor", emissiveVec);
                if (emissiveFactor > 0f)
                {
                    material.EnableKeyword("_EMISSION");
                    material.globalIlluminationFlags |= MaterialGlobalIlluminationFlags.RealtimeEmissive;
                }
            }

            float smoothness = !d.IsLegacy && d.Floats.TryGetValue("Shininess", out float shininess)
                ? Mathf.Sqrt(Mathf.Max(0f, shininess) * 0.01f)
                : 0f;
            if (isSrp || material.HasProperty("_Smoothness")) material.SetFloat("_Smoothness", smoothness);
            if (!isSrp || material.HasProperty("_Glossiness")) material.SetFloat("_Glossiness", smoothness);

            if (d.IsLegacy && textured && !isTransparent)
                material.SetOverrideTag("RenderType", "Opaque");
        }

        static void ApplyBlendMode(Material material, bool isTransparent, bool isSrp)
        {
            bool setSurface = isSrp || material.HasProperty("_Surface");
            bool setMode = !isSrp || material.HasProperty("_Mode");
            if (isTransparent)
            {
                if (setMode) material.SetFloat("_Mode", 3f);
                if (setSurface) material.SetFloat("_Surface", 1f);
                material.SetFloat("_SrcBlend", (float)BlendMode.One);
                material.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                material.SetFloat("_ZWrite", 0f);
                material.SetOverrideTag("RenderType", "Transparent");
                material.EnableKeyword("_ALPHAPREMULTIPLY_ON");
                if (setSurface) material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                material.renderQueue = (int)RenderQueue.Transparent;
            }
            else
            {
                if (setMode) material.SetFloat("_Mode", 0f);
                if (setSurface) material.SetFloat("_Surface", 0f);
                material.SetFloat("_SrcBlend", (float)BlendMode.One);
                material.SetFloat("_DstBlend", (float)BlendMode.Zero);
                material.SetFloat("_ZWrite", 1f);
                material.SetOverrideTag("RenderType", "");
                material.DisableKeyword("_ALPHATEST_ON");
                material.DisableKeyword("_ALPHABLEND_ON");
                material.DisableKeyword("_ALPHAPREMULTIPLY_ON");
                if (setSurface) material.DisableKeyword("_SURFACE_TYPE_TRANSPARENT");
                material.renderQueue = -1;
            }
        }

        static void SetMainTexture(Material material, int mainTexId, TextureSlotData slot, bool isSrp)
        {
            SetTexture(material, mainTexId, slot);
            if (mainTexId != s_MainTex)
                SetTexture(material, s_MainTex, slot);
            if (mainTexId != s_BaseMap && (isSrp || material.HasProperty(s_BaseMap)))
                SetTexture(material, s_BaseMap, slot);
        }

        static void SetMainColor(Material material, int mainColorId, Color color, bool isSrp)
        {
            material.SetColor(mainColorId, color);
            if (mainColorId != s_Color)
                material.SetColor(s_Color, color);
            if (mainColorId != s_BaseColor && (isSrp || material.HasProperty(s_BaseColor)))
                material.SetColor(s_BaseColor, color);
        }

        static void SetTexture(Material material, int propId, TextureSlotData slot)
        {
            material.SetTexture(propId, slot.Texture);
            material.SetTextureOffset(propId, slot.Offset);
            material.SetTextureScale(propId, slot.Scale);
        }
    }
}
