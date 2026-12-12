using System;
using Unbound.Runtime;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>
    /// MaterialEditor field GUI controls, obsolete property helpers, render-queue/instancing/GI
    /// controls, emissive flag fixup, and PropertiesGUI/PropertiesDefaultGUI (measured:
    /// tests/projects/materialeditorfields on Unity 6000.0.71f1).
    /// </summary>
    public partial class MaterialEditor
    {
        internal static class Styles
        {
            public static readonly GUIContent lightmapEmissiveLabelRealtimeGISupport = EditorGUIUtility.TrTextContent("Global Illumination", "Controls if the emission is Baked or Realtime.\n\nBaked only has effect in scenes where Baked Global Illumination is enabled.\n\nRealtime uses Realtime Global Illumination if enabled in the scene. Otherwise the emission won't light up other objects.");
            public static readonly GUIContent lightmapEmissiveLabel = EditorGUIUtility.TrTextContent("Global Illumination", "Controls if the emission is Baked or Realtime.\n\nBaked only has effect in scenes where Baked Global Illumination is enabled.\n\nRealtime won't light up other objects since Realtime Global Illumination is not supported.");
            public static GUIContent[] lightmapEmissiveStrings = { new GUIContent("Realtime"), EditorGUIUtility.TrTextContent("Baked"), EditorGUIUtility.TrTextContent("None") };
            public static int[] lightmapEmissiveValues = { (int)MaterialGlobalIlluminationFlags.RealtimeEmissive, (int)MaterialGlobalIlluminationFlags.BakedEmissive, (int)MaterialGlobalIlluminationFlags.None };
            public static string propBlockInfo = EditorGUIUtility.TrTextContent("MaterialPropertyBlock is used to modify these values").text;

            public const int kNewShaderQueueValue = -1;
            public const int kCustomQueueIndex = 4;
            public static readonly GUIContent queueLabel = EditorGUIUtility.TrTextContent("Render Queue");
            public static readonly GUIContent[] queueNames =
            {
                EditorGUIUtility.TrTextContent("From Shader"),
                EditorGUIUtility.TrTextContent("Geometry", "Queue 2000"),
                EditorGUIUtility.TrTextContent("AlphaTest", "Queue 2450"),
                EditorGUIUtility.TrTextContent("Transparent", "Queue 3000"),
            };
            public static readonly int[] queueValues =
            {
                kNewShaderQueueValue,
                (int)RenderQueue.Geometry,
                (int)RenderQueue.AlphaTest,
                (int)RenderQueue.Transparent,
            };
            public static GUIContent[] customQueueNames =
            {
                queueNames[0],
                queueNames[1],
                queueNames[2],
                queueNames[3],
                new GUIContent(""),
            };
            public static int[] customQueueValues =
            {
                queueValues[0],
                queueValues[1],
                queueValues[2],
                queueValues[3],
                0,
            };

            public static readonly GUIContent enableInstancingLabel = EditorGUIUtility.TrTextContent("Enable GPU Instancing");
            public static readonly GUIContent doubleSidedGILabel = EditorGUIUtility.TrTextContent("Double Sided Global Illumination", "When enabled, the lightmapper accounts for both sides of the geometry when calculating Global Illumination. Backfaces are not rendered or added to lightmaps, but get treated as valid when seen from other objects. When using the Progressive Lightmapper backfaces bounce light using the same emission and albedo as frontfaces.");
            public static readonly GUIContent emissionLabel = EditorGUIUtility.TrTextContent("Emission");
        }

        static readonly GUIContent s_TilingText = EditorGUIUtility.TrTextContent("Tiling");
        static readonly GUIContent s_OffsetText = EditorGUIUtility.TrTextContent("Offset");
        static readonly int s_ControlHash = "EditorTextField".GetHashCode();

        const float kLineHeight = 18f;
        const float kMiniWarningMessageHeight = 27f;
        const float kQueuePopupWidth = 100f;
        const float kCustomQueuePopupWidth = kQueuePopupWidth + 15f;

        bool m_InsidePropertiesGUI;
        string m_InfoMessage;
        TextureDimension m_DesiredTexdim;

        public bool isVisible
        {
            [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
            get
            {
                if (!Compat.EditorMaterialEditorMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.MaterialEditor.isVisible");
                    return default;
                }
                return firstInspectedEditor || InternalEditorUtility.GetIsInspectorExpanded(target);
            }
        }

        // -------- obsolete helper functions to get/set material values

        [Obsolete("Use GetMaterialProperty instead.")]
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public float GetFloat(string propertyName, out bool hasMixedValue)
        {
            hasMixedValue = false;
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.GetFloat");
                return default;
            }
            var allTargets = targets;
            float f = ((Material)allTargets[0]).GetFloat(propertyName);
            for (int i = 1; i < allTargets.Length; i++)
            {
                if (((Material)allTargets[i]).GetFloat(propertyName) != f)
                {
                    hasMixedValue = true;
                    break;
                }
            }
            return f;
        }

        [Obsolete("Use MaterialProperty instead.")]
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void SetFloat(string propertyName, float value)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.SetFloat");
                return;
            }
            foreach (Material material in targets)
                material.SetFloat(propertyName, value);
        }

        [Obsolete("Use GetMaterialProperty instead.")]
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Color GetColor(string propertyName, out bool hasMixedValue)
        {
            hasMixedValue = false;
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.GetColor");
                return default;
            }
            var allTargets = targets;
            Color c = ((Material)allTargets[0]).GetColor(propertyName);
            for (int i = 1; i < allTargets.Length; i++)
            {
                if (((Material)allTargets[i]).GetColor(propertyName) != c)
                {
                    hasMixedValue = true;
                    break;
                }
            }
            return c;
        }

        [Obsolete("Use MaterialProperty instead.")]
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void SetColor(string propertyName, Color value)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.SetColor");
                return;
            }
            foreach (Material material in targets)
                material.SetColor(propertyName, value);
        }

        [Obsolete("Use GetMaterialProperty instead.")]
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Vector4 GetVector(string propertyName, out bool hasMixedValue)
        {
            hasMixedValue = false;
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.GetVector");
                return default;
            }
            var allTargets = targets;
            Vector4 v = ((Material)allTargets[0]).GetVector(propertyName);
            for (int i = 1; i < allTargets.Length; i++)
            {
                if (((Material)allTargets[i]).GetVector(propertyName) != v)
                {
                    hasMixedValue = true;
                    break;
                }
            }
            return v;
        }

        [Obsolete("Use MaterialProperty instead.")]
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void SetVector(string propertyName, Vector4 value)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.SetVector");
                return;
            }
            foreach (Material material in targets)
                material.SetVector(propertyName, value);
        }

        [Obsolete("Use GetMaterialProperty instead.")]
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Texture GetTexture(string propertyName, out bool hasMixedValue)
        {
            hasMixedValue = false;
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.GetTexture");
                return default;
            }
            var allTargets = targets;
            Texture t = ((Material)allTargets[0]).GetTexture(propertyName);
            for (int i = 1; i < allTargets.Length; i++)
            {
                if (((Material)allTargets[i]).GetTexture(propertyName) != t)
                {
                    hasMixedValue = true;
                    break;
                }
            }
            return t;
        }

        [Obsolete("Use MaterialProperty instead.")]
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void SetTexture(string propertyName, Texture value)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.SetTexture");
                return;
            }
            foreach (Material material in targets)
                material.SetTexture(propertyName, value);
        }

        [Obsolete("Use MaterialProperty instead.")]
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Vector2 GetTextureScale(string propertyName, out bool hasMixedValueX, out bool hasMixedValueY)
        {
            hasMixedValueX = false;
            hasMixedValueY = false;
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.GetTextureScale");
                return default;
            }
            var allTargets = targets;
            Vector2 f = ((Material)allTargets[0]).GetTextureScale(propertyName);
            for (int i = 1; i < allTargets.Length; i++)
            {
                Vector2 f2 = ((Material)allTargets[i]).GetTextureScale(propertyName);
                if (f2.x != f.x) hasMixedValueX = true;
                if (f2.y != f.y) hasMixedValueY = true;
                if (hasMixedValueX && hasMixedValueY) break;
            }
            return f;
        }

        [Obsolete("Use MaterialProperty instead.")]
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Vector2 GetTextureOffset(string propertyName, out bool hasMixedValueX, out bool hasMixedValueY)
        {
            hasMixedValueX = false;
            hasMixedValueY = false;
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.GetTextureOffset");
                return default;
            }
            var allTargets = targets;
            Vector2 f = ((Material)allTargets[0]).GetTextureOffset(propertyName);
            for (int i = 1; i < allTargets.Length; i++)
            {
                Vector2 f2 = ((Material)allTargets[i]).GetTextureOffset(propertyName);
                if (f2.x != f.x) hasMixedValueX = true;
                if (f2.y != f.y) hasMixedValueY = true;
                if (hasMixedValueX && hasMixedValueY) break;
            }
            return f;
        }

        [Obsolete("Use MaterialProperty instead.")]
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void SetTextureScale(string propertyName, Vector2 value, int coord)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.SetTextureScale");
                return;
            }
            foreach (Material material in targets)
            {
                Vector2 f = material.GetTextureScale(propertyName);
                f[coord] = value[coord];
                material.SetTextureScale(propertyName, f);
            }
        }

        [Obsolete("Use MaterialProperty instead.")]
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void SetTextureOffset(string propertyName, Vector2 value, int coord)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.SetTextureOffset");
                return;
            }
            foreach (Material material in targets)
            {
                Vector2 f = material.GetTextureOffset(propertyName);
                f[coord] = value[coord];
                material.SetTextureOffset(propertyName, f);
            }
        }

        // -------- field GUI controls

        Rect GetPropertyRect(MaterialProperty prop, GUIContent label, bool ignoreDrawer) =>
            GetPropertyRect(prop, label.text, ignoreDrawer);

        Rect GetPropertyRect(MaterialProperty prop, string label, bool ignoreDrawer)
        {
            float height = ignoreDrawer ? GetDefaultPropertyHeight(prop) : GetPropertyHeight(prop, label);
            return EditorGUILayout.GetControlRect(true, height, EditorStyles.layerMaskField);
        }

        Rect GetControlRectForSingleLine()
        {
            const float extraSpacing = 2f;
            return EditorGUILayout.GetControlRect(true, EditorGUI.kSingleLineHeight + extraSpacing, EditorStyles.layerMaskField);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public float RangeProperty(MaterialProperty prop, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.RangeProperty");
                return default;
            }
            return RangePropertyInternal(prop, new GUIContent(label));
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal float RangePropertyInternal(MaterialProperty prop, GUIContent label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.RangePropertyInternal");
                return default;
            }
            Rect r = GetPropertyRect(prop, label, true);
            return RangePropertyInternal(r, prop, label);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public float RangeProperty(Rect position, MaterialProperty prop, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.RangeProperty");
                return default;
            }
            return RangePropertyInternal(position, prop, new GUIContent(label));
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static float RangePropertyInternal(Rect position, MaterialProperty prop, GUIContent label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.RangePropertyInternal");
                return default;
            }
            return DoPowerRangeProperty(position, prop, label, 1f);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static float DoPowerRangeProperty(Rect position, MaterialProperty prop, GUIContent label, float power)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.DoPowerRangeProperty");
                return default;
            }
            BeginProperty(position, prop);
            EditorGUI.BeginChangeCheck();
            float oldLabelWidth = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = 0f;
            bool invert = prop.rangeLimits.x > prop.rangeLimits.y;
            float value = Mathf.Clamp(prop.floatValue, invert ? prop.rangeLimits.y : prop.rangeLimits.x, invert ? prop.rangeLimits.x : prop.rangeLimits.y);
            float newValue = EditorGUI.PowerSlider(position, label, value, prop.rangeLimits.x, prop.rangeLimits.y, power);
            EditorGUIUtility.labelWidth = oldLabelWidth;
            if (EditorGUI.EndChangeCheck())
                prop.floatValue = newValue;
            EndProperty();
            return prop.floatValue;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static int DoIntRangeProperty(Rect position, MaterialProperty prop, GUIContent label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.DoIntRangeProperty");
                return default;
            }
            BeginProperty(position, prop);
            EditorGUI.BeginChangeCheck();
            float oldLabelWidth = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = 0f;
            int newValue = EditorGUI.IntSlider(position, label, (int)prop.floatValue, (int)prop.rangeLimits.x, (int)prop.rangeLimits.y);
            EditorGUIUtility.labelWidth = oldLabelWidth;
            if (EditorGUI.EndChangeCheck())
                prop.floatValue = newValue;
            EndProperty();
            return (int)prop.floatValue;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public int IntegerProperty(MaterialProperty prop, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.IntegerProperty");
                return default;
            }
            return IntegerPropertyInternal(prop, new GUIContent(label));
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal int IntegerPropertyInternal(MaterialProperty prop, GUIContent label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.IntegerPropertyInternal");
                return default;
            }
            Rect r = GetPropertyRect(prop, label, true);
            return IntegerPropertyInternal(r, prop, label);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public int IntegerProperty(Rect position, MaterialProperty prop, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.IntegerProperty");
                return default;
            }
            return IntegerPropertyInternal(position, prop, new GUIContent(label));
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal int IntegerPropertyInternal(Rect position, MaterialProperty prop, GUIContent label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.IntegerPropertyInternal");
                return default;
            }
            BeginProperty(position, prop);
            EditorGUI.BeginChangeCheck();
            int newValue = EditorGUI.IntField(position, label, prop.intValue);
            if (EditorGUI.EndChangeCheck())
                prop.intValue = newValue;
            EndProperty();
            return prop.intValue;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public float FloatProperty(MaterialProperty prop, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.FloatProperty");
                return default;
            }
            return FloatPropertyInternal(prop, new GUIContent(label));
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal float FloatPropertyInternal(MaterialProperty prop, GUIContent label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.FloatPropertyInternal");
                return default;
            }
            Rect r = GetPropertyRect(prop, label, true);
            return FloatPropertyInternal(r, prop, label);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public float FloatProperty(Rect position, MaterialProperty prop, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.FloatProperty");
                return default;
            }
            return FloatPropertyInternal(position, prop, new GUIContent(label));
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static float FloatPropertyInternal(Rect position, MaterialProperty prop, GUIContent label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.FloatPropertyInternal");
                return default;
            }
            BeginProperty(position, prop);
            EditorGUI.BeginChangeCheck();
            float newValue = EditorGUI.FloatField(position, label, prop.floatValue);
            if (EditorGUI.EndChangeCheck())
                prop.floatValue = newValue;
            EndProperty();
            return prop.floatValue;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Color ColorProperty(MaterialProperty prop, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.ColorProperty");
                return default;
            }
            return ColorPropertyInternal(prop, new GUIContent(label));
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal Color ColorPropertyInternal(MaterialProperty prop, GUIContent label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.ColorPropertyInternal");
                return default;
            }
            Rect r = GetPropertyRect(prop, label, true);
            return ColorPropertyInternal(r, prop, label);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Color ColorProperty(Rect position, MaterialProperty prop, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.ColorProperty");
                return default;
            }
            return ColorPropertyInternal(position, prop, new GUIContent(label));
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static Color ColorPropertyInternal(Rect position, MaterialProperty prop, GUIContent label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.ColorPropertyInternal");
                return default;
            }
            BeginProperty(position, prop);
            EditorGUI.BeginChangeCheck();
            bool isHDR = (prop.flags & MaterialProperty.PropFlags.HDR) != 0;
            Color newValue = EditorGUI.ColorField(position, label, prop.colorValue, true, true, isHDR);
            if (EditorGUI.EndChangeCheck())
                prop.colorValue = newValue;
            EndProperty();
            return prop.colorValue;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Vector4 VectorProperty(MaterialProperty prop, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.VectorProperty");
                return default;
            }
            return VectorProperty(prop, new GUIContent(label));
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Vector4 VectorProperty(MaterialProperty prop, GUIContent label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.VectorProperty");
                return default;
            }
            Rect r = GetPropertyRect(prop, label, true);
            return VectorProperty(r, prop, label);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Vector4 VectorProperty(Rect position, MaterialProperty prop, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.VectorProperty");
                return default;
            }
            return VectorPropertyInternal(position, prop, new GUIContent(label));
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Vector4 VectorProperty(Rect position, MaterialProperty prop, GUIContent label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.VectorProperty");
                return default;
            }
            return VectorPropertyInternal(position, prop, label);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static Vector4 VectorPropertyInternal(in Rect position, in MaterialProperty prop, in GUIContent label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.VectorPropertyInternal");
                return default;
            }
            BeginProperty(position, prop);
            EditorGUI.BeginChangeCheck();
            float oldLabelWidth = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = 0f;
            Vector4 newValue = EditorGUI.Vector4Field(position, label, prop.vectorValue);
            EditorGUIUtility.labelWidth = oldLabelWidth;
            if (EditorGUI.EndChangeCheck())
                prop.vectorValue = newValue;
            EndProperty();
            return prop.vectorValue;
        }

        // -------- texture & scale/offset controls

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void TextureScaleOffsetProperty(MaterialProperty property)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TextureScaleOffsetProperty");
                return;
            }
            Rect rect = EditorGUILayout.GetControlRect(true, 2f * (kLineHeight + PropertyHeights.Spacing), EditorStyles.layerMaskField);
            TextureScaleOffsetProperty(rect, property, false);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public float TextureScaleOffsetProperty(Rect position, MaterialProperty property)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TextureScaleOffsetProperty");
                return default;
            }
            return TextureScaleOffsetProperty(position, property, true);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public float TextureScaleOffsetProperty(Rect position, MaterialProperty property, bool partOfTexturePropertyControl)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TextureScaleOffsetProperty");
                return default;
            }
            BeginAnimatedCheck(position, property);
            BeginProperty(position, property);
            EditorGUI.BeginChangeCheck();
            int mixedValueMask = property.mixedValueMask >> 1;
            Vector4 scaleAndOffset = TextureScaleOffsetProperty(position, property.textureScaleAndOffset, mixedValueMask, partOfTexturePropertyControl);
            if (EditorGUI.EndChangeCheck())
                property.textureScaleAndOffset = scaleAndOffset;
            EndProperty();
            EndAnimatedCheck();
            return 2f * kLineHeight;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static Vector4 TextureScaleOffsetProperty(Rect position, Vector4 scaleOffset)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TextureScaleOffsetProperty");
                return default;
            }
            return TextureScaleOffsetProperty(position, scaleOffset, 0, false);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public static Vector4 TextureScaleOffsetProperty(Rect position, Vector4 scaleOffset, bool partOfTexturePropertyControl)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TextureScaleOffsetProperty");
                return default;
            }
            return TextureScaleOffsetProperty(position, scaleOffset, 0, partOfTexturePropertyControl);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal static Vector4 TextureScaleOffsetProperty(Rect position, Vector4 scaleOffset, int mixedValueMask, bool partOfTexturePropertyControl)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TextureScaleOffsetProperty");
                return default;
            }
            Vector2 tiling = new Vector2(scaleOffset.x, scaleOffset.y);
            Vector2 offset = new Vector2(scaleOffset.z, scaleOffset.w);

            float labelWidth = EditorGUIUtility.labelWidth;
            float controlStartX = position.x + labelWidth;
            float labelStartX = position.x + EditorGUI.indent;

            int oldIndentLevel = EditorGUI.indentLevel;
            EditorGUI.indentLevel = 0;

            if (partOfTexturePropertyControl)
            {
                labelWidth = 65f;
                controlStartX = position.x + labelWidth;
                labelStartX = position.x;
                position.y = position.yMax - 2f * kLineHeight;
            }

            Rect labelRect = new Rect(labelStartX, position.y, labelWidth, kLineHeight);
            Rect valueRect = new Rect(controlStartX, position.y, position.width - labelWidth, kLineHeight);
            EditorGUI.PrefixLabel(labelRect, s_TilingText);
            tiling = EditorGUI.Vector2Field(valueRect, GUIContent.none, tiling);

            labelRect.y += kLineHeight + PropertyHeights.Spacing;
            valueRect.y += kLineHeight + PropertyHeights.Spacing;
            EditorGUI.PrefixLabel(labelRect, s_OffsetText);
            offset = EditorGUI.Vector2Field(valueRect, GUIContent.none, offset);

            EditorGUI.indentLevel = oldIndentLevel;
            return new Vector4(tiling.x, tiling.y, offset.x, offset.y);
        }

        Object TextureValidator(Object[] references, Type objType, SerializedProperty property, EditorGUI.ObjectFieldValidatorOptions options)
        {
            foreach (Object i in references)
            {
                var t = i as Texture;
                if (t != null && (t.dimension == m_DesiredTexdim || m_DesiredTexdim == TextureDimension.Any))
                    return t;
            }
            return null;
        }

        Texture TexturePropertyBody(Rect position, MaterialProperty prop)
        {
            if (prop.type != MaterialProperty.PropType.Texture)
                throw new ArgumentException(string.Format("The MaterialProperty '{0}' should be of type 'Texture' (its type is '{1})'", prop.name, prop.type));

            m_DesiredTexdim = prop.textureDimension;
            Type t = GetTextureTypeFromDimension(m_DesiredTexdim);

            bool wasEnabled = GUI.enabled;
            EditorGUI.BeginChangeCheck();
            if ((prop.flags & MaterialProperty.PropFlags.NonModifiableTextureData) != 0)
                GUI.enabled = false;

            EditorGUI.showMixedValue = prop.hasMixedValue;
            int controlID = GUIUtility.GetControlID(12354, FocusType.Keyboard, position);
            var newValue = EditorGUI.DoObjectField(position, position, controlID, prop.textureValue, target, t, TextureValidator, false) as Texture;
            EditorGUI.showMixedValue = false;
            if (EditorGUI.EndChangeCheck())
                prop.textureValue = newValue;

            GUI.enabled = wasEnabled;
            return prop.textureValue;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Texture TextureProperty(MaterialProperty prop, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TextureProperty");
                return default;
            }
            bool scaleOffset = (prop.flags & MaterialProperty.PropFlags.NoScaleOffset) == 0;
            return TextureProperty(prop, label, scaleOffset);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Texture TextureProperty(MaterialProperty prop, string label, bool scaleOffset)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TextureProperty");
                return default;
            }
            Rect r = GetPropertyRect(prop, label, true);
            return TextureProperty(r, prop, label, scaleOffset);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Texture TextureProperty(Rect position, MaterialProperty prop, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TextureProperty");
                return default;
            }
            return TextureProperty(position, prop, new GUIContent(label, string.Empty));
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Texture TextureProperty(Rect position, MaterialProperty prop, GUIContent label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TextureProperty");
                return default;
            }
            bool scaleOffset = (prop.flags & MaterialProperty.PropFlags.NoScaleOffset) == 0;
            return TextureProperty(position, prop, label, scaleOffset);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Texture TextureProperty(Rect position, MaterialProperty prop, string label, bool scaleOffset)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TextureProperty");
                return default;
            }
            return TextureProperty(position, prop, label, string.Empty, scaleOffset);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Texture TextureProperty(Rect position, MaterialProperty prop, string label, string tooltip, bool scaleOffset)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TextureProperty");
                return default;
            }
            return TextureProperty(position, prop, new GUIContent(label, tooltip), scaleOffset);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Texture TextureProperty(Rect position, MaterialProperty prop, GUIContent label, bool scaleOffset)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TextureProperty");
                return default;
            }
            Rect scopeRect = new Rect(position.x, position.y, position.width, EditorGUI.lineHeight);
            BeginProperty(scopeRect, prop);
            EditorGUI.PrefixLabel(position, label);

            position.height = EditorGUI.kObjectFieldThumbnailHeight;
            Rect texPos = position;
            texPos.xMin = texPos.xMax - EditorGUIUtility.fieldWidth;
            Texture value = TexturePropertyBody(texPos, prop);
            EndProperty();

            if (scaleOffset)
                TextureScaleOffsetProperty(GetTexturePropertyCustomArea(position), prop);

            GUILayout.Space(-kSpacingUnderTexture);
            TextureCompatibilityWarning(prop);
            GUILayout.Space(kSpacingUnderTexture);
            return value;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public bool HelpBoxWithButton(GUIContent messageContent, GUIContent buttonContent)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.HelpBoxWithButton");
                return default;
            }
            const float kButtonWidth = 60f;
            const float kSpacing = 5f;
            const float kButtonHeight = 20f;

            Rect contentRect = GUILayoutUtility.GetRect(messageContent, EditorStyles.helpBox);
            GUILayoutUtility.GetRect(1f, kButtonHeight + kSpacing);

            contentRect.height += kButtonHeight + kSpacing;
            GUI.Label(contentRect, messageContent, EditorStyles.helpBox);

            Rect buttonRect = new Rect(contentRect.xMax - kButtonWidth - 4f, contentRect.yMax - kButtonHeight - 4f, kButtonWidth, kButtonHeight);
            return GUI.Button(buttonRect, buttonContent);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void TextureCompatibilityWarning(MaterialProperty prop)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TextureCompatibilityWarning");
                return;
            }
            if (InternalEditorUtility.BumpMapTextureNeedsFixing(prop))
            {
                if (HelpBoxWithButton(
                    EditorGUIUtility.TrTextContent("This texture is not marked as a normal map"),
                    EditorGUIUtility.TrTextContent("Fix Now")))
                {
                    InternalEditorUtility.FixNormalmapTexture(prop);
                }
            }
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Texture TexturePropertyMiniThumbnail(Rect position, MaterialProperty prop, string label, string tooltip)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TexturePropertyMiniThumbnail");
                return default;
            }
            BeginProperty(position, prop);
            BeginAnimatedCheck(position, prop);
            EditorGUI.GetRectsForMiniThumbnailField(position, out Rect thumbRect, out Rect labelRect);
            EditorGUI.HandlePrefixLabel(position, labelRect, new GUIContent(label, tooltip), 0, EditorStyles.label);
            EndAnimatedCheck();

            Texture retValue = TexturePropertyBody(thumbRect, prop);
            TextureCompatibilityWarning(prop);
            EndProperty();
            return retValue;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Rect TexturePropertySingleLine(GUIContent label, MaterialProperty textureProp)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TexturePropertySingleLine");
                return default;
            }
            return TexturePropertySingleLine(label, textureProp, null, null);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Rect TexturePropertySingleLine(GUIContent label, MaterialProperty textureProp, MaterialProperty extraProperty1)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TexturePropertySingleLine");
                return default;
            }
            return TexturePropertySingleLine(label, textureProp, extraProperty1, null);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Rect TexturePropertySingleLine(GUIContent label, MaterialProperty textureProp, MaterialProperty extraProperty1, MaterialProperty extraProperty2)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TexturePropertySingleLine");
                return default;
            }
            Rect r = GetControlRectForSingleLine();

            bool hasExtraProp = !(extraProperty1 == null && extraProperty2 == null);
            if (hasExtraProp) BeginProperty(r, textureProp);
            if (extraProperty1 != null) BeginProperty(r, extraProperty1);
            if (extraProperty2 != null) BeginProperty(r, extraProperty2);

            TexturePropertyMiniThumbnail(r, textureProp, label.text, label.tooltip);

            if (!hasExtraProp)
                return r;

            int oldIndentLevel = EditorGUI.indentLevel;
            EditorGUI.indentLevel = 0;

            if (extraProperty1 == null || extraProperty2 == null)
            {
                var prop = extraProperty1 ?? extraProperty2;
                ExtraPropertyAfterTexture(GetRectAfterLabelWidth(r), prop, false);
            }
            else
            {
                if (extraProperty1.type == MaterialProperty.PropType.Color)
                {
                    ExtraPropertyAfterTexture(GetFlexibleRectBetweenFieldAndRightEdge(r), extraProperty2);
                    ExtraPropertyAfterTexture(GetLeftAlignedFieldRect(r), extraProperty1);
                }
                else
                {
                    ExtraPropertyAfterTexture(GetRightAlignedFieldRect(r), extraProperty2);
                    ExtraPropertyAfterTexture(GetFlexibleRectBetweenLabelAndField(r), extraProperty1);
                }
            }

            EditorGUI.indentLevel = oldIndentLevel;

            if (extraProperty2 != null) EndProperty();
            if (extraProperty1 != null) EndProperty();
            if (hasExtraProp) EndProperty();
            return r;
        }

        [Unbound.ImplementedIn(Compat.HdrReadbackSrpFamily)]
        [Obsolete("Use TexturePropertyWithHDRColor(GUIContent label, MaterialProperty textureProp, MaterialProperty colorProperty, bool showAlpha)")]
        public Rect TexturePropertyWithHDRColor(GUIContent label, MaterialProperty textureProp, MaterialProperty colorProperty, ColorPickerHDRConfig hdrConfig, bool showAlpha)
        {
            if (!Compat.HdrReadbackSrpMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TexturePropertyWithHDRColor");
                return default;
            }
            return TexturePropertyWithHDRColor(label, textureProp, colorProperty, showAlpha);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Rect TexturePropertyWithHDRColor(GUIContent label, MaterialProperty textureProp, MaterialProperty colorProperty, bool showAlpha)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TexturePropertyWithHDRColor");
                return default;
            }
            Rect r = GetControlRectForSingleLine();

            bool isColorProperty = colorProperty.type == MaterialProperty.PropType.Color;
            if (isColorProperty)
            {
                BeginProperty(r, textureProp);
                BeginProperty(r, colorProperty);
            }

            TexturePropertyMiniThumbnail(r, textureProp, label.text, label.tooltip);

            if (!isColorProperty)
            {
                Debug.LogError("Assuming MaterialProperty.PropType.Color (was " + colorProperty.type + ")");
                return r;
            }

            int oldIndentLevel = EditorGUI.indentLevel;
            EditorGUI.indentLevel = 0;

            BeginAnimatedCheck(r, colorProperty);
            EditorGUI.BeginChangeCheck();
            EditorGUI.showMixedValue = colorProperty.hasMixedValue;
            Color newValue = EditorGUI.ColorField(GetRectAfterLabelWidth(r), GUIContent.none, colorProperty.colorValue, true, showAlpha, true);
            EditorGUI.showMixedValue = false;
            if (EditorGUI.EndChangeCheck())
                colorProperty.colorValue = newValue;
            EndAnimatedCheck();

            EditorGUI.indentLevel = oldIndentLevel;

            EndProperty();
            EndProperty();
            return r;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Rect TexturePropertyTwoLines(GUIContent label, MaterialProperty textureProp, MaterialProperty extraProperty1, GUIContent label2, MaterialProperty extraProperty2)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.TexturePropertyTwoLines");
                return default;
            }
            if (extraProperty2 == null)
                return TexturePropertySingleLine(label, textureProp, extraProperty1);

            Rect r = GetControlRectForSingleLine();
            BeginProperty(r, textureProp);
            BeginProperty(r, extraProperty1);

            TexturePropertyMiniThumbnail(r, textureProp, label.text, label.tooltip);

            int oldIndentLevel = EditorGUI.indentLevel;
            EditorGUI.indentLevel = 0;

            Rect r1 = GetRectAfterLabelWidth(r);
            if (extraProperty1.type == MaterialProperty.PropType.Color)
                r1 = GetLeftAlignedFieldRect(r);
            ExtraPropertyAfterTexture(r1, extraProperty1);

            EndProperty();
            EndProperty();

            Rect r2 = GetControlRectForSingleLine();
            ShaderProperty(r2, extraProperty2, label2.text, kMiniTextureFieldLabelIndentLevel + 1);

            EditorGUI.indentLevel = oldIndentLevel;

            r.height += r2.height;
            return r;
        }

        void ExtraPropertyAfterTexture(Rect r, MaterialProperty property, bool adjustLabelWidth = true)
        {
            if (adjustLabelWidth && (property.type == MaterialProperty.PropType.Float || property.type == MaterialProperty.PropType.Color) && r.width > EditorGUIUtility.fieldWidth)
            {
                float oldLabelWidth = EditorGUIUtility.labelWidth;
                EditorGUIUtility.labelWidth = r.width - EditorGUIUtility.fieldWidth;
                ShaderProperty(r, property, " ");
                EditorGUIUtility.labelWidth = oldLabelWidth;
                return;
            }
            ShaderProperty(r, property, string.Empty);
        }

        // -------- ShaderProperty & DefaultShaderProperty

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void ShaderProperty(MaterialProperty prop, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.ShaderProperty");
                return;
            }
            ShaderProperty(prop, new GUIContent(label));
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void ShaderProperty(MaterialProperty prop, GUIContent label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.ShaderProperty");
                return;
            }
            ShaderProperty(prop, label, 0);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void ShaderProperty(MaterialProperty prop, string label, int labelIndent)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.ShaderProperty");
                return;
            }
            ShaderProperty(prop, new GUIContent(label), labelIndent);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void ShaderProperty(MaterialProperty prop, GUIContent label, int labelIndent)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.ShaderProperty");
                return;
            }
            Rect r = GetPropertyRect(prop, label, false);
            ShaderProperty(r, prop, label, labelIndent);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void ShaderProperty(Rect position, MaterialProperty prop, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.ShaderProperty");
                return;
            }
            ShaderProperty(position, prop, new GUIContent(label));
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void ShaderProperty(Rect position, MaterialProperty prop, GUIContent label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.ShaderProperty");
                return;
            }
            ShaderProperty(position, prop, label, 0);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void ShaderProperty(Rect position, MaterialProperty prop, string label, int labelIndent)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.ShaderProperty");
                return;
            }
            ShaderProperty(position, prop, new GUIContent(label), labelIndent);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void ShaderProperty(Rect position, MaterialProperty prop, GUIContent label, int labelIndent)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.ShaderProperty");
                return;
            }
            BeginAnimatedCheck(position, prop);
            EditorGUI.indentLevel += labelIndent;

            using (new EditorGUI.DisabledScope((prop.flags & MaterialProperty.PropFlags.PerRendererData) != 0))
            {
                ShaderPropertyInternal(position, prop, label);
            }

            EditorGUI.indentLevel -= labelIndent;
            EndAnimatedCheck();
        }

        void ShaderPropertyInternal(Rect position, MaterialProperty prop, GUIContent label)
        {
            var shader = (target as Material)?.shader;
            if (shader != null && prop != null && prop.name != null)
            {
                int idx = shader.FindPropertyIndex(prop.name);
                if (idx >= 0 && shader.HasPropertyAttributes(idx))
                    Stubs.Ignored("UnityEditor.MaterialEditor.ShaderProperty.MaterialPropertyDrawer", "Custom MaterialPropertyDrawer OnGUI is not implemented yet");
            }
            DefaultShaderPropertyInternal(position, prop, label);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void DefaultShaderProperty(MaterialProperty prop, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.DefaultShaderProperty");
                return;
            }
            DefaultShaderPropertyInternal(prop, new GUIContent(label));
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal void DefaultShaderPropertyInternal(MaterialProperty prop, GUIContent label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.DefaultShaderPropertyInternal");
                return;
            }
            Rect r = GetPropertyRect(prop, label, true);
            DefaultShaderPropertyInternal(r, prop, label);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void DefaultShaderProperty(Rect position, MaterialProperty prop, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.DefaultShaderProperty");
                return;
            }
            DefaultShaderPropertyInternal(position, prop, new GUIContent(label));
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        internal void DefaultShaderPropertyInternal(Rect position, MaterialProperty prop, GUIContent label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.DefaultShaderPropertyInternal");
                return;
            }
            switch (prop.type)
            {
                case MaterialProperty.PropType.Range:
                    RangePropertyInternal(position, prop, label);
                    break;
                case MaterialProperty.PropType.Float:
                    FloatPropertyInternal(position, prop, label);
                    break;
                case MaterialProperty.PropType.Int:
                    IntegerPropertyInternal(position, prop, label);
                    break;
                case MaterialProperty.PropType.Color:
                    ColorPropertyInternal(position, prop, label);
                    break;
                case MaterialProperty.PropType.Texture:
                    TextureProperty(position, prop, label);
                    break;
                case MaterialProperty.PropType.Vector:
                    VectorProperty(position, prop, label);
                    break;
                default:
                    GUI.Label(position, "Unknown property type: " + prop.name + ": " + (int)prop.type);
                    break;
            }
        }

        // -------- obsolete field overloads

        [Obsolete("Use RangeProperty with MaterialProperty instead.")]
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public float RangeProperty(string propertyName, string label, float v2, float v3)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.RangeProperty");
                return default;
            }
            return RangeProperty(GetMaterialProperty(targets, propertyName), label);
        }

        [Obsolete("Use FloatProperty with MaterialProperty instead.")]
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public float FloatProperty(string propertyName, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.FloatProperty");
                return default;
            }
            return FloatProperty(GetMaterialProperty(targets, propertyName), label);
        }

        [Obsolete("Use ColorProperty with MaterialProperty instead.")]
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Color ColorProperty(string propertyName, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.ColorProperty");
                return default;
            }
            return ColorProperty(GetMaterialProperty(targets, propertyName), label);
        }

        [Obsolete("Use VectorProperty with MaterialProperty instead.")]
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public Vector4 VectorProperty(string propertyName, string label)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.VectorProperty");
                return default;
            }
            return VectorProperty(GetMaterialProperty(targets, propertyName), label);
        }

        [Obsolete("Use ShaderProperty that takes MaterialProperty parameter instead.")]
        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void ShaderProperty(Shader shader, int propertyIndex)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.ShaderProperty");
                return;
            }
            MaterialProperty prop = GetMaterialProperty(targets, propertyIndex);
            ShaderProperty(prop, prop.displayName);
        }

        // -------- render queue, instancing, GI, emission

        internal static int CalculateClosestQueueIndexToValue(int requestedValue)
        {
            int bestCloseByDiff = int.MaxValue;
            int result = 1;
            for (int i = 1; i < Styles.queueValues.Length; i++)
            {
                int queueValue = Styles.queueValues[i];
                int closeByDiff = Mathf.Abs(queueValue - requestedValue);
                if (closeByDiff < bestCloseByDiff)
                {
                    result = i;
                    bestCloseByDiff = closeByDiff;
                }
            }
            return result;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void RenderQueueField()
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.RenderQueueField");
                return;
            }
            Rect r = GetControlRectForSingleLine();
            RenderQueueField(r);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void RenderQueueField(Rect r)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.RenderQueueField");
                return;
            }
            BeginProperty(r, MaterialSerializedProperty.CustomRenderQueue, targets);

            var mat = targets[0] as Material;
            int curRawQueue = mat.rawRenderQueue;
            int curDisplayQueue = mat.renderQueue;

            GUIContent[] queueNames;
            int[] queueValues;
            float labelWidth;
            bool useCustomQueue = Array.IndexOf(Styles.queueValues, curRawQueue) < 0;
            if (useCustomQueue)
            {
                int targetQueueIndex = CalculateClosestQueueIndexToValue(curRawQueue);
                string targetQueueName = Styles.queueNames[targetQueueIndex].text;
                int targetQueueValueOverflow = curRawQueue - Styles.queueValues[targetQueueIndex];
                string newQueueName = string.Format(
                    targetQueueValueOverflow > 0 ? "{0}+{1}" : "{0}{1}",
                    targetQueueName,
                    targetQueueValueOverflow);
                Styles.customQueueNames[Styles.kCustomQueueIndex].text = newQueueName;
                Styles.customQueueValues[Styles.kCustomQueueIndex] = curRawQueue;

                queueNames = Styles.customQueueNames;
                queueValues = Styles.customQueueValues;
                labelWidth = kCustomQueuePopupWidth;
            }
            else
            {
                queueNames = Styles.queueNames;
                queueValues = Styles.queueValues;
                labelWidth = kQueuePopupWidth;
            }

            float oldLabelWidth = EditorGUIUtility.labelWidth;
            float oldFieldWidth = EditorGUIUtility.fieldWidth;
            SetDefaultGUIWidths();
            EditorGUIUtility.labelWidth -= labelWidth;
            Rect popupRect = r;
            popupRect.width -= EditorGUIUtility.fieldWidth + 2f;
            Rect numberRect = r;
            numberRect.xMin = numberRect.xMax - EditorGUIUtility.fieldWidth;
            numberRect.height = EditorGUI.kSingleLineHeight;

            int curPopupValue = curRawQueue;
            int newPopupValue = EditorGUI.IntPopup(popupRect, Styles.queueLabel, curRawQueue, queueNames, queueValues);
            int newDisplayQueue = EditorGUI.DelayedIntField(numberRect, curDisplayQueue);

            if (curPopupValue != newPopupValue || curDisplayQueue != newDisplayQueue)
            {
                RegisterPropertyChangeUndo("Render Queue");
                int newQueue = newPopupValue != curPopupValue ? newPopupValue : newDisplayQueue;
                newQueue = Mathf.Clamp(newQueue, -1, 5000);
                foreach (var m in targets)
                    ((Material)m).renderQueue = newQueue;
            }

            EditorGUIUtility.labelWidth = oldLabelWidth;
            EditorGUIUtility.fieldWidth = oldFieldWidth;
            EndProperty();
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public bool EnableInstancingField()
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.EnableInstancingField");
                return default;
            }
            if (!ShaderUtil.HasInstancing(m_Shader))
                return false;
            Rect r = GetControlRectForSingleLine();
            EnableInstancingField(r);
            return true;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void EnableInstancingField(Rect r)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.EnableInstancingField");
                return;
            }
            BeginProperty(r, MaterialSerializedProperty.EnableInstancingVariants, targets);
            using (var scope = new EditorGUI.ChangeCheckScope())
            {
                bool enableInstancing = EditorGUI.Toggle(r, Styles.enableInstancingLabel, ((Material)targets[0]).enableInstancing);
                if (scope.changed)
                {
                    foreach (Material material in targets)
                        material.enableInstancing = enableInstancing;
                }
            }
            EndProperty();
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public bool IsInstancingEnabled()
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.IsInstancingEnabled");
                return default;
            }
            return ShaderUtil.HasInstancing(m_Shader) && ((Material)targets[0]).enableInstancing;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public bool DoubleSidedGIField()
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.DoubleSidedGIField");
                return default;
            }
            Rect r = GetControlRectForSingleLine();
            BeginProperty(r, MaterialSerializedProperty.DoubleSidedGI, targets);
            EditorGUI.BeginChangeCheck();
            bool doubleSidedGI = EditorGUI.Toggle(r, Styles.doubleSidedGILabel, ((Material)targets[0]).doubleSidedGI);
            if (EditorGUI.EndChangeCheck())
            {
                foreach (Material material in targets)
                    material.doubleSidedGI = doubleSidedGI;
            }
            EndProperty();
            return true;
        }

        static MaterialGlobalIlluminationFlags GetGlobalIlluminationFlags(MaterialGlobalIlluminationFlags flags)
        {
            if ((flags & MaterialGlobalIlluminationFlags.RealtimeEmissive) != 0)
                return MaterialGlobalIlluminationFlags.RealtimeEmissive;
            if ((flags & MaterialGlobalIlluminationFlags.BakedEmissive) != 0)
                return MaterialGlobalIlluminationFlags.BakedEmissive;
            return MaterialGlobalIlluminationFlags.None;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void LightmapEmissionProperty()
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.LightmapEmissionProperty");
                return;
            }
            LightmapEmissionProperty(0);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void LightmapEmissionProperty(int labelIndent)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.LightmapEmissionProperty");
                return;
            }
            Rect r = EditorGUILayout.GetControlRect(true, EditorGUI.kSingleLineHeight, EditorStyles.layerMaskField);
            LightmapEmissionProperty(r, labelIndent);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void LightmapEmissionProperty(Rect position, int labelIndent)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.LightmapEmissionProperty");
                return;
            }
            EditorGUI.indentLevel += labelIndent;

            Object[] materials = targets;
            Material firstMaterial = (Material)target;

            MaterialGlobalIlluminationFlags giFlags = GetGlobalIlluminationFlags(firstMaterial.globalIlluminationFlags);
            bool isMixed = false;
            for (int i = 1; i < materials.Length; i++)
            {
                if (GetGlobalIlluminationFlags(((Material)materials[i]).globalIlluminationFlags) != giFlags)
                    isMixed = true;
            }

            BeginProperty(position, MaterialSerializedProperty.LightmapFlags, targets);
            EditorGUI.BeginChangeCheck();

            bool realtimeGISupported = SupportedRenderingFeatures.IsLightmapBakeTypeSupported(LightmapBakeType.Realtime);
            EditorGUI.showMixedValue = isMixed;
            giFlags = (MaterialGlobalIlluminationFlags)EditorGUI.IntPopup(
                position,
                realtimeGISupported ? Styles.lightmapEmissiveLabelRealtimeGISupport : Styles.lightmapEmissiveLabel,
                (int)giFlags,
                Styles.lightmapEmissiveStrings,
                Styles.lightmapEmissiveValues);
            EditorGUI.showMixedValue = false;

            if (EditorGUI.EndChangeCheck())
            {
                foreach (Material material in materials)
                {
                    MaterialGlobalIlluminationFlags flags = material.globalIlluminationFlags;
                    flags &= ~(MaterialGlobalIlluminationFlags.RealtimeEmissive | MaterialGlobalIlluminationFlags.BakedEmissive);
                    flags |= giFlags;
                    material.globalIlluminationFlags = flags;
                }
            }

            EndProperty();
            EditorGUI.indentLevel -= labelIndent;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public bool EmissionEnabledProperty()
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.EmissionEnabledProperty");
                return default;
            }
            Material[] materials = Array.ConvertAll(targets, o => (Material)o);
            var settings = Lightmapping.GetLightingSettingsOrDefaultsFallback();
            MaterialGlobalIlluminationFlags defaultEnabled = settings.realtimeGI
                ? MaterialGlobalIlluminationFlags.RealtimeEmissive
                : (settings.bakedGI ? MaterialGlobalIlluminationFlags.BakedEmissive : MaterialGlobalIlluminationFlags.None);

            bool enabled = materials[0].globalIlluminationFlags != MaterialGlobalIlluminationFlags.EmissiveIsBlack;
            bool isMixed = false;
            for (int i = 1; i < materials.Length; i++)
            {
                if ((materials[i].globalIlluminationFlags != MaterialGlobalIlluminationFlags.EmissiveIsBlack) != enabled)
                {
                    isMixed = true;
                    break;
                }
            }

            BeginProperty(MaterialSerializedProperty.LightmapFlags, targets);
            EditorGUI.BeginChangeCheck();
            EditorGUI.showMixedValue = isMixed;
            enabled = EditorGUILayout.Toggle(Styles.emissionLabel, enabled);
            EditorGUI.showMixedValue = false;
            if (EditorGUI.EndChangeCheck())
            {
                RegisterPropertyChangeUndo("Emission Flags");
                foreach (Material mat in materials)
                    mat.globalIlluminationFlags = enabled ? defaultEnabled : MaterialGlobalIlluminationFlags.EmissiveIsBlack;
                EndProperty();
                return enabled;
            }

            EndProperty();
            return !isMixed && enabled;
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void LightmapEmissionFlagsProperty(int indent, bool enabled)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.LightmapEmissionFlagsProperty");
                return;
            }
            LightmapEmissionFlagsProperty(indent, enabled, false);
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void LightmapEmissionFlagsProperty(int indent, bool enabled, bool ignoreEmissionColor)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.LightmapEmissionFlagsProperty");
                return;
            }
            Material[] materials = Array.ConvertAll(targets, o => (Material)o);

            MaterialGlobalIlluminationFlags anyEm = MaterialGlobalIlluminationFlags.AnyEmissive;
            MaterialGlobalIlluminationFlags giFlags = materials[0].globalIlluminationFlags & anyEm;
            bool isMixed = false;
            for (int i = 1; i < materials.Length; i++)
                isMixed |= (materials[i].globalIlluminationFlags & anyEm) != giFlags;

            BeginProperty(MaterialSerializedProperty.LightmapFlags, targets);
            EditorGUI.BeginChangeCheck();

            bool realtimeGISupported = SupportedRenderingFeatures.IsLightmapBakeTypeSupported(LightmapBakeType.Realtime);
            EditorGUI.showMixedValue = isMixed;
            EditorGUI.indentLevel += indent;
            giFlags = (MaterialGlobalIlluminationFlags)EditorGUILayout.IntPopup(
                realtimeGISupported ? Styles.lightmapEmissiveLabelRealtimeGISupport : Styles.lightmapEmissiveLabel,
                (int)giFlags,
                Styles.lightmapEmissiveStrings,
                Styles.lightmapEmissiveValues);
            EditorGUI.indentLevel -= indent;
            EditorGUI.showMixedValue = false;

            RegisterPropertyChangeUndo("Emission Flags");
            bool applyFlags = EditorGUI.EndChangeCheck();
            foreach (Material mat in materials)
            {
                if (applyFlags)
                    mat.globalIlluminationFlags = giFlags;
                if (!ignoreEmissionColor)
                    FixupEmissiveFlag(mat);
            }

            EndProperty();
        }

        // -------- PropertiesGUI & PropertiesDefaultGUI

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public bool PropertiesGUI()
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.PropertiesGUI");
                return default;
            }
            if (!firstInspectedEditor)
            {
                var style = GUILayoutUtility.topLevel.style;
                EditorGUILayout.EndVertical();

                bool wasGUIEnabled = GUI.enabled;
                GUI.enabled = true;
                if (VersionControlSettings.ChoosesProvider)
                    Stubs.Ignored("UnityEditor.PropertyEditor.VersionControlBar", "Version control status bar is not rendered");
                GUI.enabled = wasGUIEnabled;
                EditorGUILayout.BeginVertical(style);
            }

            var eventType = Event.current.type;
            bool isRunningCommand = eventType == EventType.ExecuteCommand || eventType == EventType.ValidateCommand;
            if (m_InsidePropertiesGUI && !isRunningCommand)
            {
                Debug.LogWarning("PropertiesGUI() is being called recursively. If you want to render the default gui for shader properties then call PropertiesDefaultGUI() instead");
                return false;
            }

            EditorGUI.BeginChangeCheck();
            MaterialProperty[] props = GetMaterialProperties(targets);

            if (AnimationMode.InAnimationMode())
                Stubs.Ignored("UnityEditor.MaterialEditor.PropertiesGUI.AnimationMode", "Material animation recording in PropertiesGUI is not implemented yet");

            bool wasEnabled = GUI.enabled;
            if (!isRunningCommand)
                m_InsidePropertiesGUI = true;

            try
            {
                if (m_CustomShaderGUI != null)
                    m_CustomShaderGUI.OnGUI(this, props);
                else
                    PropertiesDefaultGUI(props);
            }
            finally
            {
                GUI.enabled = wasEnabled;
                if (!isRunningCommand)
                    m_InsidePropertiesGUI = false;
                m_RenderersForAnimationMode = null;
            }

            return EditorGUI.EndChangeCheck();
        }

        [Unbound.ImplementedIn(Compat.EditorMaterialEditorFamily)]
        public void PropertiesDefaultGUI(MaterialProperty[] props)
        {
            if (!Compat.EditorMaterialEditorMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MaterialEditor.PropertiesDefaultGUI");
                return;
            }
            SetDefaultGUIWidths();

            if (m_InfoMessage != null)
                EditorGUILayout.HelpBox(m_InfoMessage, MessageType.Info);
            else
                GUIUtility.GetControlID(s_ControlHash, FocusType.Passive, new Rect(0, 0, 0, 0));

            for (int i = 0; i < props.Length; i++)
            {
                if ((props[i].flags & MaterialProperty.PropFlags.HideInInspector) != 0)
                    continue;

                float h = GetPropertyHeight(props[i], props[i].displayName);
                Rect r = EditorGUILayout.GetControlRect(true, h, EditorStyles.layerMaskField);
                ShaderProperty(r, props[i], props[i].displayName);
            }

            EditorGUILayout.Space();
            EditorGUILayout.Space();

            if (SupportedRenderingFeatures.active.editableMaterialRenderQueue)
                RenderQueueField();
            EnableInstancingField();
            DoubleSidedGIField();
        }
    }
}
