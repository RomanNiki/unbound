using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor
{
    public partial interface ITerrainLayerCustomUI
    {
        bool OnTerrainLayerGUI(TerrainLayer terrainLayer, Terrain terrain);
    }

    /// <summary>
    /// The terrain layer checks, tiling fields, and foldout inspector helper render pipelines'
    /// terrain shader GUIs draw, matching Unity 6000.0.71f1
    /// (<c>tests/projects/terrainwizardslayers</c>).
    /// </summary>
    public static partial class TerrainLayerUtility
    {
        sealed class Styles
        {
            internal readonly GUIContent textureAssign = EditorGUIUtility.TrTextContent("Assign a tiling texture", EditorGUIUtility.GetHelpIcon(MessageType.Warning));
            internal readonly GUIContent textureMustHaveRepeatWrapMode = EditorGUIUtility.TrTextContent("Texture wrap mode must be set to Repeat", EditorGUIUtility.GetHelpIcon(MessageType.Warning));
            internal readonly GUIContent textureMustHaveMips = EditorGUIUtility.TrTextContent("Texture must have mip maps", EditorGUIUtility.GetHelpIcon(MessageType.Warning));
            internal readonly GUIContent normalMapIncorrectTextureType = EditorGUIUtility.TrTextContent("Normal texture should be imported as Normal Map", EditorGUIUtility.GetHelpIcon(MessageType.Warning));
            internal readonly GUIContent tilingSettings = EditorGUIUtility.TrTextContent("Tiling Settings");
            internal readonly GUIContent tilingSize = EditorGUIUtility.TrTextContent("Size");
            internal readonly GUIContent tilingOffset = EditorGUIUtility.TrTextContent("Offset");
        }

        static Styles s_Styles;
        static Styles styles => s_Styles ??= new Styles();

        public static void ValidateDiffuseTextureUI(Texture2D texture) => DiffuseTextureWarnings(texture, s_ShowWarning);

        /// <summary>Whether the texture is imported as a normal map; a texture that is no asset
        /// counts as one.</summary>
        public static bool CheckNormalMapTextureType(Texture2D texture)
        {
            string assetPath = AssetDatabase.GetAssetPath(texture);
            if (string.IsNullOrEmpty(assetPath)) return true;
            return AssetImporter.GetAtPath(assetPath) is TextureImporter importer && importer.textureType == TextureImporterType.NormalMap;
        }

        public static void ValidateNormalMapTextureUI(Texture2D texture, bool normalMapTextureType) =>
            NormalMapTextureWarnings(texture, normalMapTextureType, s_ShowWarning);

        public static void ValidateMaskMapTextureUI(Texture2D texture) => MaskMapTextureWarnings(texture, s_ShowWarning);

        static readonly System.Action<GUIContent> s_ShowWarning = content => EditorGUILayout.HelpBox(content);

        /// <summary>The warnings a diffuse texture's check shows, in order.</summary>
        internal static void DiffuseTextureWarnings(Texture2D texture, System.Action<GUIContent> show)
        {
            if (texture == null) show(styles.textureAssign);
            TilingTextureWarnings(texture, show);
        }

        internal static void NormalMapTextureWarnings(Texture2D texture, bool normalMapTextureType, System.Action<GUIContent> show)
        {
            TilingTextureWarnings(texture, show);
            if (!normalMapTextureType) show(styles.normalMapIncorrectTextureType);
        }

        internal static void MaskMapTextureWarnings(Texture2D texture, System.Action<GUIContent> show) => TilingTextureWarnings(texture, show);

        /// <summary>A texture that does not repeat, then one without mip maps.</summary>
        static void TilingTextureWarnings(Texture2D texture, System.Action<GUIContent> show)
        {
            if (texture != null && texture.wrapMode != TextureWrapMode.Repeat) show(styles.textureMustHaveRepeatWrapMode);
            if (texture != null && texture.mipmapCount <= 1) show(styles.textureMustHaveMips);
        }

        public static void TilingSettingsUI(TerrainLayer terrainLayer)
        {
            GUILayout.Label(styles.tilingSettings, EditorStyles.boldLabel);
            terrainLayer.tileSize = EditorGUILayout.Vector2Field(styles.tilingSize, terrainLayer.tileSize);
            terrainLayer.tileOffset = EditorGUILayout.Vector2Field(styles.tilingOffset, terrainLayer.tileOffset);
        }

        public static void TilingSettingsUI(SerializedProperty tileSize, SerializedProperty tileOffset)
        {
            GUILayout.Label(styles.tilingSettings, EditorStyles.boldLabel);
            EditorGUILayout.PropertyField(tileSize, styles.tilingSize);
            EditorGUILayout.PropertyField(tileOffset, styles.tilingOffset);
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public static void ShowTerrainLayerGUI(Terrain terrain, TerrainLayer terrainLayer, ref Editor terrainLayerEditor, ITerrainLayerCustomUI customGUI)
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainLayerUtility.ShowTerrainLayerGUI");
                return;
            }
            Editor.DrawFoldoutInspector(terrainLayer, ref terrainLayerEditor);

            if (terrainLayerEditor != null)
            {
                var terrainLayerInspector = terrainLayerEditor as TerrainLayerInspector;
                if (customGUI != null)
                    terrainLayerInspector.ApplyCustomUI(customGUI, terrain);
                else
                    terrainLayerInspector.ApplyCustomUI(null, null);
            }
        }
    }
}
