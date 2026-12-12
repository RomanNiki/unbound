using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.TextCore;
using UnityEngine.TextCore.LowLevel;
using UnityEngine.TextCore.Text;

namespace UnityEditor.TextCore.Text
{
    /// <summary>
    /// Value snapshot of a <see cref="Glyph"/> read from a <see cref="SerializedProperty"/>
    /// for TextCore inspector property drawers (measured on Unity 6000.0.71f1 in
    /// <c>tests/projects/textcorepropertydrawer</c>).
    /// </summary>
    internal partial struct GlyphProxy
    {
        public uint index;
        public GlyphRect glyphRect;
        public GlyphMetrics metrics;
        public int atlasIndex;
    }

    /// <summary>
    /// Internal TextCore property-drawer helpers for glyph proxy lookup caching, reading
    /// serialized glyph records, looking up atlas textures, and obtaining preview materials
    /// (measured on Unity 6000.0.71f1 in <c>tests/projects/textcorepropertydrawer</c>).
    /// </summary>
    internal static partial class TextCorePropertyDrawerUtilities
    {
        /// <summary>GlyphRasterModes.RASTER_MODE_BITMAP bit mask.</summary>
        const int k_RasterModeBitmap = 16;
        const string k_ColorShaderName = "Hidden/Internal-GUITextureClip";
        const string k_BitmapShaderName = "Hidden/Internal-GUITextureClipText";
        const string k_SdfShaderName = "Hidden/TextCore/Distance Field SSD";

        internal static bool s_RefreshGlyphProxyLookup;

        static readonly Dictionary<SerializedObject, Dictionary<uint, GlyphProxy>> s_GlyphProxyLookups =
            new Dictionary<SerializedObject, Dictionary<uint, GlyphProxy>>();

        static Material s_SdfMaterial;
        static Material s_BitmapMaterial;
        static Material s_ColorMaterial;

        internal static void ClearGlyphProxyLookups()
        {
            if (!Compat.TextCoreAndAnimationEventsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TextCore.Text.TextCorePropertyDrawerUtilities.ClearGlyphProxyLookups");
                return;
            }
            s_GlyphProxyLookups.Clear();
        }

        internal static void ClearDomainState()
        {
            s_GlyphProxyLookups.Clear();
            s_RefreshGlyphProxyLookup = false;
            s_SdfMaterial = null;
            s_BitmapMaterial = null;
            s_ColorMaterial = null;
        }

        internal static void RefreshGlyphProxyLookup(SerializedObject so)
        {
            if (!Compat.TextCoreAndAnimationEventsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TextCore.Text.TextCorePropertyDrawerUtilities.RefreshGlyphProxyLookup");
                return;
            }
            if (!s_GlyphProxyLookups.TryGetValue(so, out var lookup))
                return;
            PopulateGlyphProxyLookup(so, lookup);
            s_RefreshGlyphProxyLookup = false;
        }

        internal static Dictionary<uint, GlyphProxy> GetGlyphProxyLookupDictionary(SerializedObject so)
        {
            if (!Compat.TextCoreAndAnimationEventsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TextCore.Text.TextCorePropertyDrawerUtilities.GetGlyphProxyLookupDictionary");
                return new Dictionary<uint, GlyphProxy>();
            }
            if (s_GlyphProxyLookups.TryGetValue(so, out var lookup))
                return lookup;
            lookup = new Dictionary<uint, GlyphProxy>();
            PopulateGlyphProxyLookup(so, lookup);
            s_GlyphProxyLookups.Add(so, lookup);
            return lookup;
        }

        static void PopulateGlyphProxyLookup(SerializedObject so, Dictionary<uint, GlyphProxy> lookup)
        {
            var glyphTable = so.FindProperty("m_GlyphTable");
            int count = glyphTable.arraySize;
            lookup.Clear();
            for (int i = 0; i < count; i++)
            {
                var proxy = GetGlyphProxyFromSerializedProperty(glyphTable.GetArrayElementAtIndex(i));
                lookup.Add(proxy.index, proxy);
            }
        }

        internal static GlyphRect GetGlyphRectFromGlyphSerializedProperty(SerializedProperty property)
        {
            if (!Compat.TextCoreAndAnimationEventsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TextCore.Text.TextCorePropertyDrawerUtilities.GetGlyphRectFromGlyphSerializedProperty");
                return default;
            }
            var rectProp = property.FindPropertyRelative("m_GlyphRect");
            return new GlyphRect(
                rectProp.FindPropertyRelative("m_X").intValue,
                rectProp.FindPropertyRelative("m_Y").intValue,
                rectProp.FindPropertyRelative("m_Width").intValue,
                rectProp.FindPropertyRelative("m_Height").intValue);
        }

        internal static GlyphMetrics GetGlyphMetricsFromGlyphSerializedProperty(SerializedProperty property)
        {
            if (!Compat.TextCoreAndAnimationEventsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TextCore.Text.TextCorePropertyDrawerUtilities.GetGlyphMetricsFromGlyphSerializedProperty");
                return default;
            }
            var metricsProp = property.FindPropertyRelative("m_Metrics");
            return new GlyphMetrics(
                metricsProp.FindPropertyRelative("m_Width").floatValue,
                metricsProp.FindPropertyRelative("m_Height").floatValue,
                metricsProp.FindPropertyRelative("m_HorizontalBearingX").floatValue,
                metricsProp.FindPropertyRelative("m_HorizontalBearingY").floatValue,
                metricsProp.FindPropertyRelative("m_HorizontalAdvance").floatValue);
        }

        internal static GlyphProxy GetGlyphProxyFromSerializedProperty(SerializedProperty property)
        {
            if (!Compat.TextCoreAndAnimationEventsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TextCore.Text.TextCorePropertyDrawerUtilities.GetGlyphProxyFromSerializedProperty");
                return default;
            }
            return new GlyphProxy
            {
                index = property.FindPropertyRelative("m_Index").uintValue,
                glyphRect = GetGlyphRectFromGlyphSerializedProperty(property),
                metrics = GetGlyphMetricsFromGlyphSerializedProperty(property),
                atlasIndex = property.FindPropertyRelative("m_AtlasIndex").intValue,
            };
        }

        internal static bool TryGetAtlasTextureFromSerializedObject(SerializedObject serializedObject, int glyphIndex, out Texture2D texture)
        {
            if (!Compat.TextCoreAndAnimationEventsMeasured)
            {
                texture = default;
                Stubs.NotImplemented("UnityEditor.TextCore.Text.TextCorePropertyDrawerUtilities.TryGetAtlasTextureFromSerializedObject");
                return false;
            }
            var atlasTextures = serializedObject.FindProperty("m_AtlasTextures");
            var elem = atlasTextures.GetArrayElementAtIndex(glyphIndex);
            texture = elem.objectReferenceValue as Texture2D;
            return texture != null;
        }

        internal static bool TryGetMaterial(SerializedObject serializedObject, Texture2D texture, out Material mat)
        {
            if (!Compat.TextCoreAndAnimationEventsMeasured)
            {
                mat = default;
                Stubs.NotImplemented("UnityEditor.TextCore.Text.TextCorePropertyDrawerUtilities.TryGetMaterial");
                return false;
            }
            int renderMode = serializedObject.FindProperty("m_AtlasRenderMode").intValue;
            var atlasRenderMode = (GlyphRenderMode)renderMode;
            if ((renderMode & k_RasterModeBitmap) == k_RasterModeBitmap)
            {
                if (atlasRenderMode == GlyphRenderMode.COLOR || atlasRenderMode == GlyphRenderMode.COLOR_HINTED)
                {
                    if (s_ColorMaterial == null)
                    {
                        var shader = Shader.Find(k_ColorShaderName);
                        if (shader != null) s_ColorMaterial = new Material(shader);
                    }
                    mat = s_ColorMaterial;
                }
                else
                {
                    if (s_BitmapMaterial == null)
                    {
                        var shader = Shader.Find(k_BitmapShaderName);
                        if (shader != null) s_BitmapMaterial = new Material(shader);
                    }
                    mat = s_BitmapMaterial;
                }
                if (mat == null) return false;
                mat.mainTexture = texture;
                mat.color = Color.white;
                return true;
            }
            if (s_SdfMaterial == null)
            {
                var shader = Shader.Find(k_SdfShaderName);
                if (shader != null) s_SdfMaterial = new Material(shader);
            }
            mat = s_SdfMaterial;
            if (mat == null) return false;
            int padding = serializedObject.FindProperty("m_AtlasPadding").intValue;
            mat.SetFloat(TextShaderUtilities.ID_GradientScale, padding + 1);
            mat.mainTexture = texture;
            return true;
        }
    }
}
