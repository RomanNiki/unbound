using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using DefaultFormat = UnityEngine.Experimental.Rendering.DefaultFormat;

namespace UnityEditor
{
    /// <summary>Inspector and preview renderer for <see cref="TerrainLayer"/> assets, matching
    /// Unity 6000.0.71f1 (<c>tests/projects/terrainwizardslayers</c>).</summary>
    [CustomEditor(typeof(TerrainLayer))]
    [CanEditMultipleObjects]
    public sealed partial class TerrainLayerInspector : Editor
    {
        sealed class Styles
        {
            public readonly GUIContent diffuseTexture = EditorGUIUtility.TrTextContent("Diffuse", "Depending on your terrain material type, the Alpha channel can be:\n\n  Built-in diffuse: Unused\n  Built-in specular: Gloss\n  Built-in standard or HDRP TerrainLit: Smoothness");
            public readonly GUIContent diffuseTextureMaskMapEnabled = EditorGUIUtility.TrTextContent("Diffuse", "Depending on your terrain material type, the Alpha channel can be:\n\n  Built-in diffuse: Unused\n  Built-in specular: Gloss\n  Built-in standard: Smoothness\n  HDRP TerrainLit: Density");
            public readonly GUIContent normalMapTexture = EditorGUIUtility.TrTextContent("Normal Map");
            public readonly GUIContent maskMapTexture = EditorGUIUtility.TrTextContent("Mask Map", "HDRP TerrainLit shader uses this texture for:\n\n  R: Metallic\n  G: AO\n  B: Height\n  A: Smoothness (Diffuse Alpha becomes Density)\n\nCustom shaders can use this texture for whatever purpose.");
            public readonly GUIContent channelRemapping = EditorGUIUtility.TrTextContent("Channel Remapping");
            public readonly GUIContent red = EditorGUIUtility.TrTextContent("Red");
            public readonly GUIContent green = EditorGUIUtility.TrTextContent("Green");
            public readonly GUIContent blue = EditorGUIUtility.TrTextContent("Blue");
            public readonly GUIContent alpha = EditorGUIUtility.TrTextContent("Alpha");
            public readonly GUIContent min = EditorGUIUtility.TrTextContent("Min", "The value when the texture channel is 0");
            public readonly GUIContent max = EditorGUIUtility.TrTextContent("Max", "The value when the texture channel is 1");
        }

        static Styles s_Styles;
        static Styles styles => s_Styles ??= new Styles();

        internal static void ClearDomainState() => s_Styles = null;

        [SerializeField]
        Vector2 m_Pos;

        SerializedProperty m_DiffuseTexture;
        SerializedProperty m_NormalMapTexture;
        SerializedProperty m_MaskMapTexture;
        SerializedProperty m_TileSize;
        SerializedProperty m_TileOffset;
        SerializedProperty m_Specular;
        SerializedProperty m_Metallic;
        SerializedProperty m_Smoothness;
        SerializedProperty m_NormalScale;
        SerializedProperty m_MaskRemapMinR;
        SerializedProperty m_MaskRemapMinG;
        SerializedProperty m_MaskRemapMinB;
        SerializedProperty m_MaskRemapMinA;
        SerializedProperty m_MaskRemapMaxR;
        SerializedProperty m_MaskRemapMaxG;
        SerializedProperty m_MaskRemapMaxB;
        SerializedProperty m_MaskRemapMaxA;

        bool m_NormalMapHasCorrectTextureType;
        bool m_ShowMaskRemap;

        ITerrainLayerCustomUI m_CustomUI;
        Terrain m_CustomUITerrain;

        bool m_ShowMaskMap = true;
        bool m_MaskMapUsed;
        GUIContent m_MaskMapText;
        GUIContent m_DiffuseMapText;
        GUIContent m_DiffuseMapMaskMapEnabledText;
        GUIContent m_MaskRemapRText;
        GUIContent m_MaskRemapGText;
        GUIContent m_MaskRemapBText;
        GUIContent m_MaskRemapAText;

        public TerrainLayerInspector()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainLayerInspector.ctor");
                return;
            }
            var st = styles;
            m_MaskMapText = st.maskMapTexture;
            m_DiffuseMapText = st.diffuseTexture;
            m_DiffuseMapMaskMapEnabledText = st.diffuseTextureMaskMapEnabled;
            m_MaskRemapRText = st.red;
            m_MaskRemapGText = st.green;
            m_MaskRemapBText = st.blue;
            m_MaskRemapAText = st.alpha;
        }

        void OnEnable()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
                return;
            if (!target)
                return;

            m_DiffuseTexture = serializedObject.FindProperty("m_DiffuseTexture");
            m_NormalMapTexture = serializedObject.FindProperty("m_NormalMapTexture");
            m_MaskMapTexture = serializedObject.FindProperty("m_MaskMapTexture");
            m_TileSize = serializedObject.FindProperty("m_TileSize");
            m_TileOffset = serializedObject.FindProperty("m_TileOffset");
            m_Specular = serializedObject.FindProperty("m_Specular");
            m_Metallic = serializedObject.FindProperty("m_Metallic");
            m_Smoothness = serializedObject.FindProperty("m_Smoothness");
            m_NormalScale = serializedObject.FindProperty("m_NormalScale");
            m_MaskRemapMinR = serializedObject.FindProperty("m_MaskMapRemapMin.x");
            m_MaskRemapMinG = serializedObject.FindProperty("m_MaskMapRemapMin.y");
            m_MaskRemapMinB = serializedObject.FindProperty("m_MaskMapRemapMin.z");
            m_MaskRemapMinA = serializedObject.FindProperty("m_MaskMapRemapMin.w");
            m_MaskRemapMaxR = serializedObject.FindProperty("m_MaskMapRemapMax.x");
            m_MaskRemapMaxG = serializedObject.FindProperty("m_MaskMapRemapMax.y");
            m_MaskRemapMaxB = serializedObject.FindProperty("m_MaskMapRemapMax.z");
            m_MaskRemapMaxA = serializedObject.FindProperty("m_MaskMapRemapMax.w");

            m_NormalMapHasCorrectTextureType = TerrainLayerUtility.CheckNormalMapTextureType(m_NormalMapTexture.objectReferenceValue as Texture2D);
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public void ApplyCustomUI(ITerrainLayerCustomUI customUI, Terrain terrain)
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainLayerInspector.ApplyCustomUI");
                return;
            }
            m_CustomUI = customUI;
            m_CustomUITerrain = terrain;
        }

        static void DoMinMaxLabels(GUIContent minLabel, GUIContent maxLabel, GUIStyle style)
        {
            var r = EditorGUILayout.GetControlRect();
            r.x += EditorGUIUtility.labelWidth;
            r.width -= EditorGUIUtility.labelWidth;
            var halfWidth = (r.width - EditorGUI.kSpacing) / 2;
            var r1 = new Rect(r.x, r.y, halfWidth, r.height);
            var r2 = new Rect(r.x + halfWidth + EditorGUI.kSpacing, r.y, halfWidth, r.height);

            var indent = EditorGUI.indentLevel;
            EditorGUI.indentLevel = 0;
            EditorGUI.LabelField(r1, minLabel, style);
            EditorGUI.LabelField(r2, maxLabel, style);
            EditorGUI.indentLevel = indent;
        }

        static void DoMinMaxFloatFields(GUIContent label, GUIStyle labelStyle, SerializedProperty minField, SerializedProperty maxField, GUIStyle fieldStyle)
        {
            if (label == null)
                return;

            var r = EditorGUILayout.GetControlRect();
            r = EditorGUI.PrefixLabel(r, label, labelStyle);
            var halfWidth = (r.width - EditorGUI.kSpacing) / 2;
            var r1 = new Rect(r.x, r.y, halfWidth, r.height);
            var r2 = new Rect(r.x + halfWidth + EditorGUI.kSpacing, r.y, halfWidth, r.height);

            var indent = EditorGUI.indentLevel;
            EditorGUI.indentLevel = 0;

            EditorGUI.BeginProperty(r1, null, minField);
            EditorGUI.BeginChangeCheck();
            float minValue = EditorGUI.FloatField(r1, minField.floatValue, fieldStyle);
            if (EditorGUI.EndChangeCheck())
                minField.floatValue = minValue;
            EditorGUI.EndProperty();

            EditorGUI.BeginProperty(r2, null, maxField);
            EditorGUI.BeginChangeCheck();
            float maxValue = EditorGUI.FloatField(r2, maxField.floatValue, fieldStyle);
            if (EditorGUI.EndChangeCheck())
                maxField.floatValue = maxValue;
            EditorGUI.EndProperty();

            EditorGUI.indentLevel = indent;
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public override void OnInspectorGUI()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainLayerInspector.OnInspectorGUI");
                return;
            }
            if (!target)
                return;

            if (m_CustomUI != null && m_CustomUITerrain != null
                && m_CustomUI.OnTerrainLayerGUI(target as TerrainLayer, m_CustomUITerrain))
                return;

            var st = styles;

            serializedObject.Update();

            var curMaskMap = m_MaskMapTexture.objectReferenceValue as Texture2D;
            bool maskMapUsed = m_MaskMapUsed || curMaskMap != null;

            var r = EditorGUILayout.GetControlRect(true, EditorGUI.kObjectFieldThumbnailHeight);
            var diffuseLabel = m_ShowMaskMap ? (maskMapUsed ? m_DiffuseMapMaskMapEnabledText : m_DiffuseMapText) : st.diffuseTexture;
            EditorGUI.BeginProperty(r, diffuseLabel, m_DiffuseTexture);
            EditorGUI.BeginChangeCheck();
            var diffuseTexture = EditorGUI.ObjectField(r, diffuseLabel, m_DiffuseTexture.objectReferenceValue as Texture2D, typeof(Texture2D), false) as Texture2D;
            if (EditorGUI.EndChangeCheck())
                m_DiffuseTexture.objectReferenceValue = diffuseTexture;
            EditorGUI.EndProperty();

            TerrainLayerUtility.ValidateDiffuseTextureUI(diffuseTexture);

            r = EditorGUILayout.GetControlRect(true, EditorGUI.kObjectFieldThumbnailHeight);
            EditorGUI.BeginProperty(r, st.normalMapTexture, m_NormalMapTexture);
            EditorGUI.BeginChangeCheck();
            var normalMapTexture = EditorGUI.ObjectField(r, st.normalMapTexture, m_NormalMapTexture.objectReferenceValue as Texture2D, typeof(Texture2D), false) as Texture2D;
            if (EditorGUI.EndChangeCheck())
            {
                m_NormalMapTexture.objectReferenceValue = normalMapTexture;
                m_NormalMapHasCorrectTextureType = TerrainLayerUtility.CheckNormalMapTextureType(normalMapTexture);
            }
            EditorGUI.EndProperty();

            TerrainLayerUtility.ValidateNormalMapTextureUI(normalMapTexture, m_NormalMapHasCorrectTextureType);

            if (normalMapTexture != null)
            {
                ++EditorGUI.indentLevel;
                EditorGUILayout.PropertyField(m_NormalScale);
                --EditorGUI.indentLevel;
                EditorGUILayout.Space();
            }

            if (m_ShowMaskMap)
            {
                r = EditorGUILayout.GetControlRect(true, EditorGUI.kObjectFieldThumbnailHeight);
                EditorGUI.BeginProperty(r, m_MaskMapText, m_MaskMapTexture);
                EditorGUI.BeginChangeCheck();
                var maskMapTexture = EditorGUI.ObjectField(r, m_MaskMapText, curMaskMap, typeof(Texture2D), false) as Texture2D;
                if (EditorGUI.EndChangeCheck())
                    m_MaskMapTexture.objectReferenceValue = maskMapTexture;
                EditorGUI.EndProperty();

                TerrainLayerUtility.ValidateMaskMapTextureUI(maskMapTexture);

                if (maskMapUsed)
                {
                    ++EditorGUI.indentLevel;
                    m_ShowMaskRemap = EditorGUILayout.Foldout(m_ShowMaskRemap, st.channelRemapping);
                    if (m_ShowMaskRemap)
                    {
                        DoMinMaxLabels(st.min, st.max, EditorStyles.miniLabel);
                        DoMinMaxFloatFields(m_MaskRemapRText, EditorStyles.miniLabel, m_MaskRemapMinR, m_MaskRemapMaxR, EditorStyles.miniTextField);
                        DoMinMaxFloatFields(m_MaskRemapGText, EditorStyles.miniLabel, m_MaskRemapMinG, m_MaskRemapMaxG, EditorStyles.miniTextField);
                        DoMinMaxFloatFields(m_MaskRemapBText, EditorStyles.miniLabel, m_MaskRemapMinB, m_MaskRemapMaxB, EditorStyles.miniTextField);
                        DoMinMaxFloatFields(m_MaskRemapAText, EditorStyles.miniLabel, m_MaskRemapMinA, m_MaskRemapMaxA, EditorStyles.miniTextField);
                    }
                    --EditorGUI.indentLevel;
                }
            }

            EditorGUILayout.Space();

            EditorGUILayout.PropertyField(m_Specular);
            EditorGUILayout.Slider(m_Metallic, 0.0f, 1.0f);

            var terrainLayer = target as TerrainLayer;
            if (diffuseTexture != null && TextureHasAlpha(ref diffuseTexture))
            {
                terrainLayer.smoothnessSource = (TerrainLayerSmoothnessSource)EditorGUILayout.EnumPopup(EditorGUIUtility.TrTextContent("Smoothness Source"), terrainLayer.smoothnessSource);
                if (terrainLayer.smoothnessSource == TerrainLayerSmoothnessSource.DiffuseAlphaChannel)
                {
                    GUIStyle warnStyle = new GUIStyle(GUI.skin.label);
                    warnStyle.wordWrap = true;
                    GUILayout.Label("Smoothness is controlled by diffuse alpha channel", warnStyle);
                }
                else
                {
                    EditorGUILayout.Slider(m_Smoothness, 0.0f, 1.0f);
                }
            }
            else
            {
                EditorGUILayout.Slider(m_Smoothness, 0.0f, 1.0f);
            }

            EditorGUILayout.Space();
            TerrainLayerUtility.TilingSettingsUI(m_TileSize, m_TileOffset);

            serializedObject.ApplyModifiedProperties();
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public override bool HasPreviewGUI()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainLayerInspector.HasPreviewGUI");
                return default;
            }
            return target != null;
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public override void OnPreviewGUI(Rect r, GUIStyle background)
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainLayerInspector.OnPreviewGUI");
                return;
            }
            if (Event.current.type == EventType.Repaint)
                background.Draw(r, false, false, false, false);

            TerrainLayer terrainLayer = (TerrainLayer)target;

            Texture2D mask = terrainLayer.diffuseTexture;
            if (mask != null)
            {
                int texWidth = Mathf.Min(mask.width, 256);
                int texHeight = Mathf.Min(mask.height, 256);

                float zoomLevel = Mathf.Min(Mathf.Min(r.width / texWidth, r.height / texHeight), 1);
                Rect wantedRect = new Rect(r.x, r.y, texWidth * zoomLevel, texHeight * zoomLevel);
                PreviewGUI.BeginScrollView(r, m_Pos, wantedRect, "PreHorizontalScrollbar", "PreHorizontalScrollbarThumb");

                EditorGUI.DrawPreviewTexture(wantedRect, mask);

                m_Pos = PreviewGUI.EndScrollView();
            }
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public override Texture2D RenderStaticPreview(string assetPath, Object[] subAssets, int width, int height)
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainLayerInspector.RenderStaticPreview");
                return default;
            }
            TerrainLayer t = AssetDatabase.LoadMainAssetAtPath(assetPath) as TerrainLayer;

            if (t == null || t.diffuseTexture == null)
                return null;

            int texwidth = t.diffuseTexture.width;
            int texheight = t.diffuseTexture.height;
            PreviewHelpers.AdjustWidthAndHeightForStaticPreview(texwidth, texheight, ref width, ref height);

            RenderTexture oldRT = RenderTexture.active;
            RenderTexture tempRT = RenderTexture.GetTemporary(width, height, 0, SystemInfo.GetGraphicsFormat(DefaultFormat.LDR));
            try
            {
                Graphics.Blit(t.diffuseTexture, tempRT);
                Texture2D previewTexture = new Texture2D(width, height, TextureFormat.ARGB32, false);
                RenderTexture.active = tempRT;
                previewTexture.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                previewTexture.Apply();
                return previewTexture;
            }
            finally
            {
                RenderTexture.active = oldRT;
                RenderTexture.ReleaseTemporary(tempRT);
            }
        }

        static bool TextureHasAlpha(ref Texture2D inTex)
        {
            return GraphicsFormatUtility.HasAlphaChannel(GraphicsFormatUtility.GetGraphicsFormat(inTex.format, true));
        }
    }
}
