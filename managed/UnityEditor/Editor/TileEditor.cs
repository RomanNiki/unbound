using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Tilemaps;

namespace UnityEditor
{
    /// <summary>Base inspector and static-preview builder for <see cref="TileBase"/> subclasses,
    /// matching Unity 6000.0.71f1 (<c>tests/projects/tileeditor</c>).</summary>
    [CustomEditor(typeof(TileBase), true)]
    [CanEditMultipleObjects]
    public partial class TileBaseEditor : Editor
    {
        TileBase tile => target as TileBase;

        public TileBaseEditor()
        {
            if (!Compat.EditorSpriteUtilsMeasured)
                Stubs.NotImplemented("UnityEditor.TileBaseEditor.ctor");
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public override Texture2D RenderStaticPreview(string assetPath, Object[] subAssets, int width, int height)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TileBaseEditor.RenderStaticPreview");
                return default;
            }

            Texture2D preview = null;
            GameObject tilemapGameObject = null;
            try
            {
                TileData tileData = default;
                tilemapGameObject = new GameObject("Preview", typeof(Grid), typeof(Tilemap), typeof(TilemapRenderer));
                var tilemap = tilemapGameObject.GetComponent<Tilemap>();
                tile.GetTileData(Vector3Int.zero, tilemap, ref tileData);
                preview = SpriteUtility.RenderStaticPreview(tileData.sprite, tileData.color, width, height, tileData.transform);
            }
            finally
            {
                if (tilemapGameObject != null)
                    DestroyImmediate(tilemapGameObject);
            }
            return preview;
        }
    }

    /// <summary>Inspector and static-preview builder for <see cref="Tile"/>, matching Unity
    /// 6000.0.71f1 (<c>tests/projects/tileeditor</c>).</summary>
    [CustomEditor(typeof(Tile))]
    [CanEditMultipleObjects]
    public partial class TileEditor : TileBaseEditor
    {
        const float k_PreviewWidth = 32f;
        const float k_PreviewHeight = 32f;

        SerializedProperty m_Color;
        SerializedProperty m_ColliderType;
        SerializedProperty m_Sprite;
        SerializedProperty m_InstancedGameObject;
        SerializedProperty m_Flags;
        SerializedProperty m_Transform;

        Tile tile => target as Tile;

        static class Styles
        {
            public static readonly GUIContent invalidMatrixLabel = EditorGUIUtility.TrTextContent("Invalid Matrix", "No valid Position / Rotation / Scale components available for this matrix");
            public static readonly GUIContent resetMatrixLabel = EditorGUIUtility.TrTextContent("Reset Matrix");
            public static readonly GUIContent previewLabel = EditorGUIUtility.TrTextContent("Preview", "Preview of tile with attributes set");
            public static readonly GUIContent gameObjectToInstantiateLabel = EditorGUIUtility.TrTextContent("GameObject to Instantiate", "GameObject to instantiate when placed on Tilemap");
            public static readonly GUIContent spriteEditorLabel = EditorGUIUtility.TrTextContent("Sprite Editor");
            public static readonly GUIContent offsetLabel = EditorGUIUtility.TrTextContent("Offset");
            public static readonly GUIContent rotationLabel = EditorGUIUtility.TrTextContent("Rotation");
            public static readonly GUIContent scaleLabel = EditorGUIUtility.TrTextContent("Scale");
        }

        public TileEditor()
        {
            if (!Compat.EditorSpriteUtilsMeasured)
                Stubs.NotImplemented("UnityEditor.TileEditor.ctor");
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        internal void OnEnable()
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TileEditor.OnEnable");
                return;
            }
            if (targets == null || targets.Length == 0)
                return;
            var so = serializedObject;
            m_Color = so.FindProperty("m_Color");
            m_ColliderType = so.FindProperty("m_ColliderType");
            m_Sprite = so.FindProperty("m_Sprite");
            m_InstancedGameObject = so.FindProperty("m_InstancedGameObject");
            m_Flags = so.FindProperty("m_Flags");
            m_Transform = so.FindProperty("m_Transform");
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public override void OnInspectorGUI()
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TileEditor.OnInspectorGUI");
                return;
            }

            DoTilePreview(tile.sprite, tile.color, tile.transform);

            serializedObject.Update();

            EditorGUILayout.PropertyField(m_Sprite);

            using (new EditorGUI.DisabledGroupScope(m_Sprite.objectReferenceValue == null))
            {
                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                if (GUILayout.Button(Styles.spriteEditorLabel))
                {
                    Selection.activeObject = m_Sprite.objectReferenceValue;
                    SpriteUtilityWindow.ShowSpriteEditorWindow();
                }
                GUILayout.EndHorizontal();
            }

            EditorGUILayout.PropertyField(m_Color);
            EditorGUILayout.PropertyField(m_ColliderType);
            EditorGUILayout.PropertyField(m_InstancedGameObject, Styles.gameObjectToInstantiateLabel);
            EditorGUILayout.PropertyField(m_Flags);

            using (new EditorGUI.DisabledGroupScope(((int)TileFlags.LockTransform & m_Flags.enumValueFlag) == 0))
            {
                EditorGUI.BeginChangeCheck();
                tile.transform = TransformMatrixOnGUI(tile.transform);
                if (EditorGUI.EndChangeCheck())
                {
                    EditorUtility.SetDirty(tile);
                }
            }
            serializedObject.ApplyModifiedProperties();
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        internal static void DoTilePreview(Sprite sprite, Color color, Matrix4x4 transform)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TileEditor.DoTilePreview");
                return;
            }
            if (sprite == null)
                return;

            Rect guiRect = EditorGUILayout.GetControlRect(false, k_PreviewHeight);
            guiRect = EditorGUI.PrefixLabel(guiRect, Styles.previewLabel);
            Rect previewRect = new Rect(guiRect.xMin, guiRect.yMin, k_PreviewWidth, k_PreviewHeight);
            Rect borderRect = new Rect(guiRect.xMin - 1f, guiRect.yMin - 1f, k_PreviewWidth + 2f, k_PreviewHeight + 2f);

            if (Event.current.type == EventType.Repaint)
                EditorStyles.textField.Draw(borderRect, false, false, false, false);

            Texture2D texture = SpriteUtility.RenderStaticPreview(sprite, color, (int)k_PreviewWidth, (int)k_PreviewHeight, transform);
            EditorGUI.DrawTextureTransparent(previewRect, texture, ScaleMode.StretchToFill);
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        internal static Matrix4x4 TransformMatrixOnGUI(Matrix4x4 matrix)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TileEditor.TransformMatrixOnGUI");
                return default;
            }

            Matrix4x4 val = matrix;
            if (matrix.ValidTRS())
            {
                EditorGUI.BeginChangeCheck();

                Vector3 pos = Round(matrix.GetColumn(3), 3);
                Vector3 euler = Round(matrix.rotation.eulerAngles, 3);
                Vector3 scale = Round(matrix.lossyScale, 3);
                pos = EditorGUILayout.Vector3Field(Styles.offsetLabel, pos);
                euler = EditorGUILayout.Vector3Field(Styles.rotationLabel, euler);
                scale = EditorGUILayout.Vector3Field(Styles.scaleLabel, scale);

                if (EditorGUI.EndChangeCheck() && scale.x != 0f && scale.y != 0f && scale.z != 0f)
                {
                    val = Matrix4x4.TRS(pos, Quaternion.Euler(euler), scale);
                }
            }
            else
            {
                GUILayout.BeginVertical();
                GUILayout.Label(Styles.invalidMatrixLabel);
                if (GUILayout.Button(Styles.resetMatrixLabel))
                {
                    val = Matrix4x4.identity;
                }
                GUILayout.EndVertical();
            }
            return val;
        }

        static Vector3 Round(Vector3 value, int digits)
        {
            float mult = Mathf.Pow(10.0f, digits);
            return new Vector3(
                Mathf.Round(value.x * mult) / mult,
                Mathf.Round(value.y * mult) / mult,
                Mathf.Round(value.z * mult) / mult
            );
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public override Texture2D RenderStaticPreview(string assetPath, Object[] subAssets, int width, int height)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TileEditor.RenderStaticPreview");
                return default;
            }
            return SpriteUtility.RenderStaticPreview(tile.sprite, tile.color, width, height, tile.transform);
        }
    }
}
