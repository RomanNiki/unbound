using System.Collections.Generic;
using Unbound.Runtime;

namespace UnityEngine
{
    public sealed partial class CanvasRenderer
    {
        const string ClipKeyword = "UNITY_UI_CLIP_RECT";
        static readonly int s_ClipRectProperty = Shader.PropertyToID("_ClipRect");
        static readonly int s_SoftnessXProperty = Shader.PropertyToID("_UIMaskSoftnessX");
        static readonly int s_SoftnessYProperty = Shader.PropertyToID("_UIMaskSoftnessY");
        readonly Dictionary<int, object> m_CanvasProperties = new Dictionary<int, object>();
        List<Dictionary<int, object>> m_ExtraCanvasProperties;

        // Renderer data wins over material properties, including when clipping is disabled.
        // Slot 0 uses m_CanvasProperties; extra slots (multi-material or pop draws on the same
        // CanvasRenderer) get their own cached dictionaries so per-draw _AlphaTex / _TextureSampleAdd
        // overrides never clobber an earlier draw's properties in the same frame's draw list.
        internal Dictionary<int, object> CanvasProperties(bool alwaysGamma, int drawSlot = 0)
        {
            if (drawSlot <= 0 && m_CanvasPropertiesSet && !m_HasRectClipping && !m_CanvasHasClip && m_CanvasGamma == alwaysGamma)
                return m_CanvasProperties;
            var rect = m_ClipRect;
            var clip = m_HasRectClipping
                ? new Vector4(rect.xMin, rect.yMin, rect.xMax, rect.yMax)
                : new Vector4(float.NegativeInfinity, float.NegativeInfinity, float.PositiveInfinity, float.PositiveInfinity);
            var softness = m_HasRectClipping ? m_ClippingSoftness : Vector2.zero;
            // Boxed anew only when a value changed (the draws read them every frame).
            bool unchanged = m_CanvasPropertiesSet && m_CanvasGamma == alwaysGamma && m_CanvasHasClip == m_HasRectClipping && FloatBits.Same(m_CanvasClip, clip) && FloatBits.Same(m_CanvasSoftness, softness);
            if (!unchanged)
            {
                m_CanvasPropertiesSet = true;
                m_CanvasHasClip = m_HasRectClipping;
                (m_CanvasGamma, m_CanvasClip, m_CanvasSoftness) = (alwaysGamma, clip, softness);
                m_BoxedGamma = alwaysGamma ? 1 : 0;
                m_BoxedClip = clip;
                m_BoxedSoftnessX = softness.x;
                m_BoxedSoftnessY = softness.y;
                WriteBaseCanvasProperties(m_CanvasProperties);
                if (m_ExtraCanvasProperties != null)
                {
                    for (int i = 0; i < m_ExtraCanvasProperties.Count; i++)
                        WriteBaseCanvasProperties(m_ExtraCanvasProperties[i]);
                }
            }
            if (drawSlot <= 0) return m_CanvasProperties;
            if (m_ExtraCanvasProperties == null) m_ExtraCanvasProperties = new List<Dictionary<int, object>>();
            int extra = drawSlot - 1;
            while (m_ExtraCanvasProperties.Count <= extra)
            {
                var dict = new Dictionary<int, object>(m_CanvasProperties.Count);
                WriteBaseCanvasProperties(dict);
                m_ExtraCanvasProperties.Add(dict);
            }
            return m_ExtraCanvasProperties[extra];
        }

        void WriteBaseCanvasProperties(Dictionary<int, object> properties)
        {
            properties[s_GammaProperty] = m_BoxedGamma;
            properties[s_ClipRectProperty] = m_BoxedClip;
            properties[s_SoftnessXProperty] = m_BoxedSoftnessX;
            properties[s_SoftnessYProperty] = m_BoxedSoftnessY;
        }

        // The values m_CanvasProperties hold (cached boxed values reused across extra draw slots).
        bool m_CanvasPropertiesSet, m_CanvasGamma, m_CanvasHasClip;
        internal bool m_Slot0HasAlphaTex, m_Slot0HasSampleAdd;
        Vector4 m_CanvasClip;
        Vector2 m_CanvasSoftness;
        object m_BoxedGamma, m_BoxedClip, m_BoxedSoftnessX, m_BoxedSoftnessY;

        // A shared per-source draw material overrides the local clip keyword without changing
        // the assigned material, its users outside Canvas, or Material.Get*/shaderKeywords readback.
        // Sharing the clip variant across CanvasRenderers referencing the same source material
        // avoids duplicate GPU material handles and allows adjacent clipped UI items to batch.
        // When the assigned material already has the required clip-keyword state, draw it directly.
        internal Material CanvasMaterial(Material source)
        {
            source.Inherit();
            bool sourceHasClip = source.m_Keywords.Count > 0 && source.m_Keywords.Contains(ClipKeyword);
            if (sourceHasClip == m_HasRectClipping) return source;
            return source.GetOrUpdateCanvasClipVariant(ClipKeyword, m_HasRectClipping);
        }
    }
}
