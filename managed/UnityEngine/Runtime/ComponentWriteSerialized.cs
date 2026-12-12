using System.Globalization;

namespace UnityEngine
{
    public sealed partial class PolygonCollider2D
    {
        internal override void WriteSerialized(Unbound.Runtime.UnityYamlWriter.Writer w)
        {
            WriteColliderData(w);
            w.Bool("m_AutoTiling", m_AutoTiling);
            w.Key("m_Points", 1);
            if (m_Paths == null || m_Paths.Count == 0)
            {
                w.Line(2, "m_Paths", "[]");
            }
            else
            {
                w.Key("m_Paths", 2);
                for (int p = 0; p < m_Paths.Count; p++)
                {
                    var pts = m_Paths[p];
                    if (pts == null || pts.Length == 0)
                    {
                        w.SequenceValue(2, "[]");
                        continue;
                    }
                    for (int i = 0; i < pts.Length; i++)
                    {
                        float px = pts[i].x == 0f ? 0f : pts[i].x;
                        float py = pts[i].y == 0f ? 0f : pts[i].y;
                        string ptText = "{x: " + px.ToString("G9", CultureInfo.InvariantCulture)
                            + ", y: " + py.ToString("G9", CultureInfo.InvariantCulture) + "}";
                        if (i == 0) w.SequenceValue(2, "- " + ptText);
                        else w.SequenceValue(3, ptText);
                    }
                }
            }
            w.Bool("m_UseDelaunayMesh", m_UseDelaunayMesh);
        }
    }

    public sealed partial class Terrain
    {
        internal override void WriteSerialized(Unbound.Runtime.UnityYamlWriter.Writer w)
        {
            w.Bool("m_Enabled", m_Enabled);
            w.Ref("m_TerrainData", m_TerrainData);
            w.Float("m_TreeDistance", m_TreeDistance);
            w.Float("m_TreeBillboardDistance", m_TreeBillboardDistance);
            w.Float("m_TreeCrossFadeLength", m_TreeCrossFadeLength);
            w.Int("m_TreeMaximumFullLODCount", m_TreeMaximumFullLODCount);
            w.Float("m_DetailObjectDistance", m_DetailObjectDistance);
            w.Float("m_DetailObjectDensity", m_DetailObjectDensity);
            w.Float("m_HeightmapPixelError", m_HeightmapPixelError);
            w.Float("m_SplatMapDistance", m_SplatMapDistance);
            w.Int("m_HeightmapMinimumLODSimplification", m_HeightmapMinimumLODSimplification);
            w.Int("m_HeightmapMaximumLOD", m_HeightmapMaximumLOD);
            w.Int("m_ShadowCastingMode", (int)m_ShadowCastingMode);
            w.Bool("m_DrawHeightmap", m_DrawHeightmap);
            w.Bool("m_DrawInstanced", m_DrawInstanced);
            w.Bool("m_DrawTreesAndFoliage", m_DrawTreesAndFoliage);
            w.Bool("m_IgnoreQualitySettings", m_IgnoreQualitySettings);
            w.Int("m_ReflectionProbeUsage", (int)m_ReflectionProbeUsage);
            w.Ref("m_MaterialTemplate", m_MaterialTemplate);
            w.Bool("m_BakeLightProbesForTrees", m_BakeLightProbesForTrees);
            w.Bool("m_PreserveTreePrototypeLayers", m_PreserveTreePrototypeLayers);
            w.Bool("m_DeringLightProbesForTrees", m_DeringLightProbesForTrees);
            w.Int("m_GroupingID", m_GroupingID);
            w.Int("m_RenderingLayerMask", m_RenderingLayerMask);
            w.Bool("m_AllowAutoConnect", m_AllowAutoConnect);
            w.Bool("m_EnableHeightmapRayTracing", m_EnableHeightmapRayTracing);
            w.Int("m_TreeMotionVectorModeOverride", (int)m_TreeMotionVectorModeOverride);
        }
    }

    public partial class TerrainCollider
    {
        internal override void WriteSerialized(Unbound.Runtime.UnityYamlWriter.Writer w)
        {
            w.Ref("m_Material", m_Material);
            WriteLayerMaskField(w, "m_IncludeLayers", m_IncludeLayers);
            WriteLayerMaskField(w, "m_ExcludeLayers", m_ExcludeLayers);
            w.Int("m_LayerOverridePriority", m_LayerOverridePriority);
            w.Bool("m_ProvidesContacts", m_ProvidesContacts);
            w.Bool("m_Enabled", m_Enabled);
            w.Ref("m_TerrainData", m_TerrainData);
            w.Bool("m_EnableTreeColliders", m_EnableTreeColliders);
        }

        static void WriteLayerMaskField(Unbound.Runtime.UnityYamlWriter.Writer w, string key, int bits)
        {
            w.Key(key, 1);
            w.Int("serializedVersion", 2, 2);
            w.Int("m_Bits", unchecked((uint)bits), 2);
        }
    }
}
