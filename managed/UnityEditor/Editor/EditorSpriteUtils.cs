using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Unbound.Runtime;
using Unity.Collections;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.U2D;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace UnityEditorInternal
{
    /// <summary>Grid and automatic sprite-rectangle generators matching Unity 6000.0.71f1
    /// (<c>tests/projects/spriteeditorutils</c> <c>isu.*</c>).</summary>
    public sealed partial class InternalSpriteUtility
    {
        public InternalSpriteUtility()
        {
            if (!Compat.EditorSpriteUtilsMeasured)
                Stubs.NotImplemented("UnityEditorInternal.InternalSpriteUtility.ctor");
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public static Rect[] GenerateGridSpriteRectangles(Texture2D texture, Vector2 offset, Vector2 size, Vector2 padding) =>
            GenerateGridSpriteRectangles(texture, offset, size, padding, false);

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public static Rect[] GenerateGridSpriteRectangles(Texture2D texture, Vector2 offset, Vector2 size, Vector2 padding, bool keepEmptyRects)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalSpriteUtility.GenerateGridSpriteRectangles");
                return Array.Empty<Rect>();
            }
            if (texture == null) throw new ArgumentNullException(nameof(texture));

            int width = texture.width;
            int height = texture.height;
            if (width <= 0 || height <= 0 || size.x <= 0f || size.y <= 0f)
                return Array.Empty<Rect>();

            Color32[] pixels = keepEmptyRects ? null : texture.EnginePixels32OrNull();
            if (!keepEmptyRects && (pixels == null || pixels.Length < width * height))
                return Array.Empty<Rect>();

            var result = new List<Rect>();
            int y = (int)offset.y;
            while (y + size.y <= height)
            {
                float rectY = height - y - size.y;
                int x = (int)offset.x;
                while (x + size.x <= width)
                {
                    if (keepEmptyRects || HasOpaquePixel(pixels, width, height, x, rectY, size.x, size.y))
                        result.Add(new Rect(x, rectY, size.x, size.y));

                    int nextX = (int)((int)(x + padding.x) + size.x);
                    if (nextX <= x) break;
                    x = nextX;
                }

                int nextY = (int)((int)(y + padding.y) + size.y);
                if (nextY <= y) break;
                y = nextY;
            }

            return result.ToArray();
        }

        static bool HasOpaquePixel(Color32[] pixels, int width, int height, float rx, float ry, float rw, float rh)
        {
            int x0 = Math.Max(0, (int)rx);
            int x1 = Math.Min(width, (int)(rx + rw));
            int y0 = Math.Max(0, (int)ry);
            int y1 = Math.Min(height, (int)(ry + rh));
            for (int py = y0; py < y1; py++)
            {
                int row = py * width;
                for (int px = x0; px < x1; px++)
                    if (pixels[row + px].a > 0)
                        return true;
            }
            return false;
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public static Rect[] GenerateAutomaticSpriteRectangles(Texture2D texture, int minRectSize, int extrudeSize)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditorInternal.InternalSpriteUtility.GenerateAutomaticSpriteRectangles");
                return Array.Empty<Rect>();
            }
            if (texture == null) throw new ArgumentNullException(nameof(texture));

            int width = texture.width;
            int height = texture.height;
            if (width <= 0 || height <= 0)
                return Array.Empty<Rect>();

            Color32[] pixels = texture.EnginePixels32OrNull();
            if (pixels == null || pixels.Length < width * height)
                return Array.Empty<Rect>();

            int count = width * height;
            var alpha = new bool[count];
            for (int i = 0; i < count; i++)
                alpha[i] = pixels[i].a > 0;

            var visited = new bool[count];
            var queue = new Queue<int>();
            var largeRects = new List<Rect>();
            var smallRects = new List<Rect>();

            for (int startIdx = 0; startIdx < count; startIdx++)
            {
                if (!alpha[startIdx] || visited[startIdx])
                    continue;

                Rect bounds = FloodFillBounds(alpha, visited, queue, width, height, startIdx);
                if (bounds.width < minRectSize || bounds.height < minRectSize)
                {
                    smallRects.Add(bounds);
                    continue;
                }

                bool subsumed = false;
                int replacedIdx = -1;
                for (int i = 0; i < largeRects.Count; i++)
                {
                    if (ContainsRect(bounds, largeRects[i]))
                    {
                        if (replacedIdx < 0)
                        {
                            largeRects[i] = bounds;
                            replacedIdx = i;
                        }
                        else
                        {
                            largeRects.RemoveAt(i);
                            i--;
                        }
                        continue;
                    }
                    if (replacedIdx < 0 && ContainsRect(largeRects[i], bounds))
                    {
                        subsumed = true;
                        break;
                    }
                }
                if (replacedIdx < 0 && !subsumed)
                    largeRects.Add(bounds);
            }

            for (int s = smallRects.Count - 1; s >= 0; s--)
            {
                if (largeRects.Count == 0) break;
                Rect small = smallRects[s];
                int bestIndex = 0;
                float bestDist = float.MaxValue;
                for (int i = 0; i < largeRects.Count; i++)
                {
                    float d = RectDistance(small, largeRects[i]);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        bestIndex = i;
                        if (d <= 1e-5f) break;
                    }
                }
                largeRects[bestIndex] = UnionRect(largeRects[bestIndex], small);
            }

            if (extrudeSize > 0)
            {
                for (int i = 0; i < largeRects.Count; i++)
                {
                    Rect r = largeRects[i];
                    float xMin = Mathf.Max(0f, r.xMin - extrudeSize);
                    float yMin = Mathf.Max(0f, r.yMin - extrudeSize);
                    float xMax = Mathf.Min(width, r.xMax + extrudeSize);
                    float yMax = Mathf.Min(height, r.yMax + extrudeSize);
                    largeRects[i] = Rect.MinMaxRect(xMin, yMin, xMax, yMax);
                }
            }

            return SortRectsByRow(largeRects);
        }

        static Rect FloodFillBounds(bool[] alpha, bool[] visited, Queue<int> queue, int width, int height, int startIdx)
        {
            queue.Clear();
            visited[startIdx] = true;
            queue.Enqueue(startIdx);

            int sx = startIdx % width;
            int sy = startIdx / width;
            int minX = sx, maxX = sx, minY = sy, maxY = sy;

            while (queue.Count > 0)
            {
                int idx = queue.Dequeue();
                int cx = idx % width;
                int cy = idx / width;
                if (cx < minX) minX = cx;
                if (cx > maxX) maxX = cx;
                if (cy < minY) minY = cy;
                if (cy > maxY) maxY = cy;

                for (int dy = -1; dy <= 1; dy++)
                {
                    int ny = cy + dy;
                    if ((uint)ny >= (uint)height) continue;
                    int row = ny * width;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        int nx = cx + dx;
                        if ((uint)nx >= (uint)width) continue;
                        int nIdx = row + nx;
                        if (alpha[nIdx] && !visited[nIdx])
                        {
                            visited[nIdx] = true;
                            queue.Enqueue(nIdx);
                        }
                    }
                }
            }

            return new Rect(minX, minY, maxX - minX + 1, maxY - minY + 1);
        }

        static bool ContainsRect(Rect outer, Rect inner) =>
            Mathf.RoundToInt(outer.xMin) <= Mathf.RoundToInt(inner.xMin)
            && Mathf.RoundToInt(outer.xMax) >= Mathf.RoundToInt(inner.xMax)
            && Mathf.RoundToInt(outer.yMin) <= Mathf.RoundToInt(inner.yMin)
            && Mathf.RoundToInt(outer.yMax) >= Mathf.RoundToInt(inner.yMax);

        static float RectDistance(Rect a, Rect b)
        {
            float dx = Mathf.Max(0f, Mathf.Max(a.xMin - b.xMax, b.xMin - a.xMax));
            float dy = Mathf.Max(0f, Mathf.Max(a.yMin - b.yMax, b.yMin - a.yMax));
            return Mathf.Sqrt(dx * dx + dy * dy);
        }

        static Rect UnionRect(Rect a, Rect b) =>
            Rect.MinMaxRect(
                Mathf.Min(a.xMin, b.xMin),
                Mathf.Min(a.yMin, b.yMin),
                Mathf.Max(a.xMax, b.xMax),
                Mathf.Max(a.yMax, b.yMax));

        static Rect[] SortRectsByRow(List<Rect> rects)
        {
            var output = new List<Rect>(rects.Count);
            var row = new List<Rect>();
            while (rects.Count > 0)
            {
                Rect pivot = rects[rects.Count - 1];
                row.Clear();
                for (int i = rects.Count - 1; i >= 0; i--)
                {
                    Rect c = rects[i];
                    if (c.yMin <= pivot.yMax && c.yMax >= pivot.yMin)
                    {
                        row.Add(c);
                        rects.RemoveAt(i);
                    }
                }
                row.Sort((a, b) =>
                {
                    if (Mathf.Abs(a.x - b.x) <= 1e-6f)
                        return b.yMax.CompareTo(a.yMax);
                    return a.x.CompareTo(b.x);
                });
                output.AddRange(row);
            }
            return output.ToArray();
        }
    }
}

namespace UnityEditor
{
    /// <summary>Static-preview dimension adjustment matching Unity 6000.0.71f1
    /// (<c>tests/projects/spriteeditorutils</c> <c>ph.*</c>).</summary>
    internal partial class PreviewHelpers
    {
        public PreviewHelpers()
        {
            if (!Compat.EditorSpriteUtilsMeasured)
                Stubs.NotImplemented("UnityEditor.PreviewHelpers.ctor");
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        internal static void AdjustWidthAndHeightForStaticPreview(int textureWidth, int textureHeight, ref int width, ref int height)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PreviewHelpers.AdjustWidthAndHeightForStaticPreview");
                return;
            }

            int orgWidth = width;
            int orgHeight = height;

            if (textureWidth <= width && textureHeight <= height)
            {
                width = textureWidth;
                height = textureHeight;
            }
            else
            {
                float relWidth = width / (float)textureWidth;
                float relHeight = height / (float)textureHeight;
                float scale = Mathf.Min(relHeight, relWidth);
                width = Mathf.RoundToInt(textureWidth * scale);
                height = Mathf.RoundToInt(textureHeight * scale);
            }

            width = Mathf.Clamp(width, 2, orgWidth);
            height = Mathf.Clamp(height, 2, orgHeight);
        }
    }

    /// <summary>Saves and restores the GL matrix stack, active render texture, raw viewport rect,
    /// and raw scissor rect (Unity 6000.0.71f1, <c>tests/projects/spriteeditorutils</c> <c>savedRT.*</c>).</summary>
    internal partial class SavedRenderTargetState
    {
        readonly RenderTexture m_SavedRenderTexture;
        readonly Rect m_SavedViewport;
        readonly Rect m_SavedScissor;

        internal SavedRenderTargetState()
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SavedRenderTargetState.ctor");
                return;
            }
            GL.PushMatrix();
            if (ShaderUtil.hardwareSupportsRectRenderTexture)
                m_SavedRenderTexture = RenderTexture.active;
            m_SavedViewport = ShaderUtil.rawViewportRect;
            m_SavedScissor = ShaderUtil.rawScissorRect;
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        internal void Restore()
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SavedRenderTargetState.Restore");
                return;
            }
            if (ShaderUtil.hardwareSupportsRectRenderTexture)
                EditorGUIUtility.SetRenderTextureNoViewport(m_SavedRenderTexture);
            ShaderUtil.rawViewportRect = m_SavedViewport;
            ShaderUtil.rawScissorRect = m_SavedScissor;
            GL.PopMatrix();
        }
    }

    /// <summary>Sprite asset lookup, scene-drop creation, temporary texture duplication, and static
    /// preview helpers matching Unity 6000.0.71f1 (<c>tests/projects/spriteeditorutils</c> <c>su.*</c>).</summary>
    internal static partial class SpriteUtility
    {
        static Material s_PreviewSpriteDefaultMaterial;

        internal static Material previewSpriteDefaultMaterial
        {
            [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
            get
            {
                if (!Compat.EditorSpriteUtilsMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SpriteUtility.previewSpriteDefaultMaterial");
                    return default;
                }
                if (s_PreviewSpriteDefaultMaterial == null)
                {
                    Shader shader = Shader.Find("Sprites/Default");
                    if (shader == null) return null;
                    using (ObjectRegistry.AsAssets())
                        s_PreviewSpriteDefaultMaterial = new Material(shader);
                }
                return s_PreviewSpriteDefaultMaterial;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public static bool ExistingAssets(Object[] objects)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SpriteUtility.ExistingAssets");
                return default;
            }
            if (objects == null) throw new NullReferenceException("Object reference not set to an instance of an object");
            foreach (Object obj in objects)
            {
                if (obj == null) throw new NullReferenceException("Object reference not set to an instance of an object");
                if (AssetDatabase.Contains(obj))
                    return true;
            }
            return false;
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public static Sprite RemapObjectToSprite(Object obj)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SpriteUtility.RemapObjectToSprite");
                return default;
            }
            if (obj is Sprite sprite)
                return sprite;

            if (obj is Texture2D)
            {
                string assetPath = AssetDatabase.GetAssetPath(obj);
                if (string.IsNullOrEmpty(assetPath))
                    return null;
                Object[] assets = AssetDatabase.LoadAllAssetsAtPath(assetPath);
                for (int i = 0; i < assets.Length; i++)
                {
                    if (assets[i] != null && assets[i].GetType() == typeof(Sprite))
                        return assets[i] as Sprite;
                }
            }
            return null;
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public static List<Sprite> TextureToSprites(Texture2D tex)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SpriteUtility.TextureToSprites");
                return new List<Sprite>();
            }
            var result = new List<Sprite>();
            string assetPath = tex != null ? AssetDatabase.GetAssetPath(tex) : "";
            Object[] assets = string.IsNullOrEmpty(assetPath) ? Array.Empty<Object>() : AssetDatabase.LoadAllAssetsAtPath(assetPath);
            for (int i = 0; i < assets.Length; i++)
            {
                if (assets[i] != null && assets[i].GetType() == typeof(Sprite))
                    result.Add(assets[i] as Sprite);
            }
            if (result.Count > 0)
                return result;

            Sprite defaultSprite = GenerateDefaultSprite(tex);
            if (defaultSprite != null)
                result.Add(defaultSprite);
            return result;
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public static Sprite TextureToSprite(Texture2D tex)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SpriteUtility.TextureToSprite");
                return default;
            }
            List<Sprite> sprites = TextureToSprites(tex);
            return sprites.Count > 0 ? sprites[0] : null;
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public static List<Sprite> GetSpriteFromPathsOrObjects(Object[] objects, string[] paths, EventType currentEventType)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SpriteUtility.GetSpriteFromPathsOrObjects");
                return new List<Sprite>();
            }
            var result = new List<Sprite>();
            if (objects == null) throw new NullReferenceException("Object reference not set to an instance of an object");
            foreach (Object obj in objects)
            {
                if (obj == null) throw new NullReferenceException("Object reference not set to an instance of an object");
                if (AssetDatabase.Contains(obj))
                {
                    if (obj is Sprite sprite)
                        result.Add(sprite);
                    else if (obj is Texture2D tex)
                        result.AddRange(TextureToSprites(tex));
                }
            }
            if (!ExistingAssets(objects) && currentEventType == EventType.DragPerform
                && EditorSettings.defaultBehaviorMode == EditorBehaviorMode.Mode2D
                && paths != null && paths.Length > 0)
            {
                Stubs.Ignored("UnityEditor.SpriteUtility.GetSpriteFromPathsOrObjects",
                    "external drag-and-drop texture import on DragPerform in Mode2D is unmeasured");
            }
            return result;
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public static GameObject DropSpriteToSceneToCreateGO(Sprite sprite, Vector3 position)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SpriteUtility.DropSpriteToSceneToCreateGO");
                return default;
            }
            var go = new GameObject(string.IsNullOrEmpty(sprite.name) ? "Sprite" : sprite.name);
            var spriteRenderer = (SpriteRenderer)ObjectFactory.AddComponent(go, typeof(SpriteRenderer));
            spriteRenderer.sprite = sprite;
            go.transform.position = position;
            Selection.activeObject = go;
            return go;
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public static Texture2D RenderStaticPreview(Sprite sprite, Color color, int width, int height)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SpriteUtility.RenderStaticPreview");
                return default;
            }
            return RenderStaticPreview(sprite, color, width, height, Matrix4x4.identity);
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public static Texture2D RenderStaticPreview(Sprite sprite, Color color, int width, int height, Matrix4x4 transform)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SpriteUtility.RenderStaticPreview");
                return default;
            }
            if (sprite == null) return null;
            return SpriteInspector.BuildPreviewTexture(sprite, previewSpriteDefaultMaterial, false, width, height, color, transform);
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public static Texture2D CreateTemporaryDuplicate(Texture2D original, int width, int height)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SpriteUtility.CreateTemporaryDuplicate");
                return default;
            }
            if (!ShaderUtil.hardwareSupportsRectRenderTexture || !original)
                return null;

            RenderTexture save = RenderTexture.active;
            Rect savedViewport = ShaderUtil.rawViewportRect;

            RenderTexture tmp = RenderTexture.GetTemporary(
                width,
                height,
                0,
                SystemInfo.GetGraphicsFormat(DefaultFormat.LDR));

            Graphics.Blit(original, tmp);
            RenderTexture.active = tmp;

            bool forceUseMipMap = width >= SystemInfo.maxTextureSize || height >= SystemInfo.maxTextureSize;
            var copy = new Texture2D(width, height, TextureFormat.RGBA32, original.mipmapCount > 1 || forceUseMipMap);
            copy.ReadPixels(new Rect(0, 0, width, height), 0, 0);
            copy.Apply();
            RenderTexture.ReleaseTemporary(tmp);

            EditorGUIUtility.SetRenderTextureNoViewport(save);
            ShaderUtil.rawViewportRect = savedViewport;

            copy.alphaIsTransparency = original.alphaIsTransparency;
            return copy;
        }

        static Sprite GenerateDefaultSprite(Texture2D texture)
        {
            if (texture == null) return null;
            string assetPath = AssetDatabase.GetAssetPath(texture);
            if (string.IsNullOrEmpty(assetPath)) return null;
            var textureImporter = AssetImporter.GetAtPath(assetPath) as TextureImporter;
            if (textureImporter == null || textureImporter.textureType != TextureImporterType.Sprite)
                return null;

            if (textureImporter.spriteImportMode == SpriteImportMode.None)
            {
                textureImporter.spriteImportMode = SpriteImportMode.Single;
                textureImporter.SaveAndReimport();
            }

            return AssetDatabase.LoadAllAssetsAtPath(assetPath).FirstOrDefault(t => t is Sprite) as Sprite;
        }
    }

    /// <summary>Custom inspector and static-preview builder for <see cref="Sprite"/> matching Unity
    /// 6000.0.71f1 (<c>tests/projects/spriteeditorutils</c> <c>si.*</c>).</summary>
    [CustomEditor(typeof(Sprite))]
    [CanEditMultipleObjects]
    internal partial class SpriteInspector : Editor
    {
        static class Styles
        {
            public static readonly GUIContent nameLabel = EditorGUIUtility.TrTextContent("Name", "The name for the Sprite.");
            public static readonly GUIContent spriteAlignmentLabel = EditorGUIUtility.TrTextContent("Pivot", "The value is normalized to the Sprite's size where (0, 0) is the lower left and (1, 1) is the upper right. May be used for syncing animation frames of different sizes.");
            public static readonly GUIContent spriteAlignmentText = EditorGUIUtility.TrTextContent("X:{0:0.##}, Y:{1:0.##}");
            public static readonly GUIContent borderLabel = EditorGUIUtility.TrTextContent("Border", "Border values for the Sprite set in Sprite Editor window. May be useful for 9-Slicing Sprites. The values are in pixels units.");
            public static readonly GUIContent borderText = EditorGUIUtility.TrTextContent("L:{0:0.##} B:{1:0.##} R:{2:0.##} T:{3:0.##}");
            public static readonly GUIContent multiValueText = EditorGUIUtility.TrTextContent("-");
            public static readonly GUIContent elementText = EditorGUIUtility.TrTextContent("Element {0}");
        }

        SerializedProperty m_Name;
        SerializedProperty m_Pivot;
        SerializedProperty m_ScriptableObjects;
        Vector4 m_BorderValue;
        bool m_BorderHasSameValue = true;
        GUIContent m_SpriteNameContent;
        GUIContent m_SpriteAlignmentContent;
        GUIContent m_SpriteBorderContent;
        StringBuilder m_ElementStringBuilder;

        Sprite sprite => target as Sprite;

        public SpriteInspector()
        {
            if (!Compat.EditorSpriteUtilsMeasured)
                Stubs.NotImplemented("UnityEditor.SpriteInspector.ctor");
        }

        void OnEnable()
        {
            if (!Compat.EditorSpriteUtilsMeasured) return;
            m_ElementStringBuilder = new StringBuilder();
            if (targets == null || targets.Length == 0 || sprite == null) return;
            var so = serializedObject;
            m_Name = so?.FindProperty("m_Name");
            m_Pivot = so?.FindProperty("m_Pivot");
            m_ScriptableObjects = so?.FindProperty("m_ScriptableObjects");
            m_BorderValue = sprite.border;
            CheckBorderHasSameValue();
            m_SpriteNameContent = new GUIContent(sprite.name);
            Vector2 normalizedPivot = m_Pivot != null
                ? m_Pivot.vector2Value
                : new Vector2(
                    sprite.rect.width > 0f ? sprite.pivot.x / sprite.rect.width : 0f,
                    sprite.rect.height > 0f ? sprite.pivot.y / sprite.rect.height : 0f);
            m_SpriteAlignmentContent = new GUIContent(string.Format(CultureInfo.InvariantCulture, Styles.spriteAlignmentText.text, normalizedPivot.x, normalizedPivot.y));
            m_SpriteBorderContent = new GUIContent(string.Format(CultureInfo.InvariantCulture, Styles.borderText.text, m_BorderValue.x, m_BorderValue.y, m_BorderValue.z, m_BorderValue.w));
        }

        void CheckBorderHasSameValue()
        {
            m_BorderHasSameValue = true;
            if (serializedObject == null) return;
            foreach (var obj in serializedObject.targetObjects)
            {
                if (obj == target) continue;
                if (obj is Sprite spr && spr.border == m_BorderValue) continue;
                m_BorderHasSameValue = false;
                break;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public override VisualElement CreateInspectorGUI()
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SpriteInspector.CreateInspectorGUI");
                return default;
            }
            var rootVisualElement = new VisualElement();
            rootVisualElement.Add(new IMGUIContainer(OnSpriteFramePropertiesGUI));
            var listElement = new ListView
            {
                name = "SpriteScriptableObjectListView",
                style = { height = 300 },
                headerTitle = "ScriptableObjects",
                showBorder = true,
                showAddRemoveFooter = false,
                showBoundCollectionSize = false,
                showFoldoutHeader = true,
                virtualizationMethod = CollectionVirtualizationMethod.DynamicHeight,
                userData = m_ScriptableObjects,
                showAlternatingRowBackgrounds = AlternatingRowBackground.ContentOnly,
            };
            string propertyPath = m_ScriptableObjects != null ? m_ScriptableObjects.propertyPath : "m_ScriptableObjects";
            listElement.bindingPath = propertyPath;
            listElement.viewDataKey = propertyPath;
            listElement.name = "unity-list-" + propertyPath;
            if (m_ScriptableObjects != null)
                listElement.BindProperty(m_ScriptableObjects.serializedObject);
            listElement.makeItem = () =>
            {
                var propertyField = new ObjectField();
                propertyField.SetEnabled(false);
                var image = new Image
                {
                    image = EditorGUIUtility.GetHelpIcon(MessageType.Warning),
                    tooltip = EditorGUIUtility.TrTextContent("ScriptableObject that was previously assigned is no longer available.").text,
                    style =
                    {
                        maxHeight = EditorGUI.kSingleLineHeight,
                        flexShrink = 0,
                        alignSelf = Align.FlexEnd,
                    },
                    name = "WarningIcon",
                };
                propertyField.Add(image);
                return propertyField;
            };
            listElement.bindItem = (element, i) =>
            {
                if (m_ScriptableObjects == null) return;
                var pf = (ObjectField)element;
                m_ElementStringBuilder ??= new StringBuilder();
                m_ElementStringBuilder.Clear();
                m_ElementStringBuilder.AppendFormat(CultureInfo.InvariantCulture, Styles.elementText.text, i);
                pf.label = m_ElementStringBuilder.ToString();
                var objReference = m_ScriptableObjects.GetArrayElementAtIndex(i).objectReferenceValue;
                pf.SetValueWithoutNotify(objReference);
                var image = pf.Q<Image>("WarningIcon");
                if (image != null)
                {
                    image.style.visibility = objReference != null ? Visibility.Hidden : Visibility.Visible;
                    image.style.position = objReference != null ? Position.Absolute : Position.Relative;
                }
                element.MarkDirtyRepaint();
            };
            listElement.unbindItem = (element, i) => element.Unbind();
            listElement.destroyItem = element => element.Unbind();
            rootVisualElement.Add(listElement);
            return rootVisualElement;
        }

        void OnSpriteFramePropertiesGUI()
        {
            if (m_Name != null && !m_Name.hasMultipleDifferentValues)
                EditorGUILayout.LabelField(Styles.nameLabel, m_SpriteNameContent);
            else
                EditorGUILayout.LabelField(Styles.nameLabel, Styles.multiValueText);

            if (m_Pivot != null && !m_Pivot.hasMultipleDifferentValues)
                EditorGUILayout.LabelField(Styles.spriteAlignmentLabel, m_SpriteAlignmentContent);
            else
                EditorGUILayout.LabelField(Styles.spriteAlignmentLabel, Styles.multiValueText);

            if (m_BorderHasSameValue)
                EditorGUILayout.LabelField(Styles.borderLabel, m_SpriteBorderContent);
            else
                EditorGUILayout.LabelField(Styles.borderLabel, Styles.multiValueText);
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public static Texture2D BuildPreviewTexture(Sprite sprite, Material spriteRendererMaterial, bool isPolygon, int width, int height)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SpriteInspector.BuildPreviewTexture");
                return default;
            }
            return BuildPreviewTexture(sprite, spriteRendererMaterial, isPolygon, width, height, Color.white, Matrix4x4.identity);
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public static Texture2D BuildPreviewTexture(Sprite sprite, Material spriteRendererMaterial, bool isPolygon, int width, int height, Color color, Matrix4x4 transform)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SpriteInspector.BuildPreviewTexture");
                return default;
            }
            if (!ShaderUtil.hardwareSupportsRectRenderTexture || sprite == null)
                return null;

            float spriteWidth = sprite.rect.width;
            float spriteHeight = sprite.rect.height;
            Texture2D texture = UnityEditor.Sprites.SpriteUtility.GetSpriteTexture(sprite, false);

            if (!isPolygon)
            {
                float minWidth = Mathf.Min(64f, width);
                float minHeight = Mathf.Min(64f, height);

                PreviewHelpers.AdjustWidthAndHeightForStaticPreview((int)spriteWidth, (int)spriteHeight, ref width, ref height);

                if (width < minWidth && height < minHeight)
                {
                    float ratio = Mathf.Min(minWidth / width, minHeight / height);
                    ratio = Mathf.CeilToInt(ratio);
                    width = Mathf.FloorToInt(width * ratio);
                    height = Mathf.FloorToInt(height * ratio);
                }
            }

            var savedRTState = new SavedRenderTargetState();

            RenderTexture tmp = RenderTexture.GetTemporary(
                width,
                height,
                0,
                SystemInfo.GetGraphicsFormat(DefaultFormat.LDR));
            RenderTexture.active = tmp;
            GL.Clear(true, true, new Color(0f, 0f, 0f, 0f));

            Texture oldTexture = null;
            Vector4 oldTexelSize = Vector4.zero;
            bool matHasTexture = false;
            bool matHasTexelSize = false;
            if (spriteRendererMaterial != null)
            {
                matHasTexture = spriteRendererMaterial.HasProperty("_MainTex");
                matHasTexelSize = spriteRendererMaterial.HasProperty("_MainTex_TexelSize");
            }

            bool hasColors = sprite.HasVertexAttribute(VertexAttribute.Color);

            Material copyMaterial = null;
            if (spriteRendererMaterial != null)
            {
                if (matHasTexture)
                {
                    oldTexture = spriteRendererMaterial.GetTexture("_MainTex");
                    spriteRendererMaterial.SetTexture("_MainTex", texture);
                }
                if (matHasTexelSize)
                {
                    oldTexelSize = spriteRendererMaterial.GetVector("_MainTex_TexelSize");
                    if (texture != null)
                        spriteRendererMaterial.SetVector("_MainTex_TexelSize", TextureUtil.GetTexelSizeVector(texture));
                }
                spriteRendererMaterial.SetPass(0);
            }
            else
            {
                if (hasColors || texture == null)
                {
                    SpriteUtility.previewSpriteDefaultMaterial.SetPass(0);
                }
                else
                {
                    copyMaterial = new Material(Shader.Find("Hidden/BlitCopy"));
                    copyMaterial.mainTexture = texture;
                    copyMaterial.mainTextureScale = Vector2.one;
                    copyMaterial.mainTextureOffset = Vector2.zero;
                    copyMaterial.SetPass(0);
                }
            }

            float pixelsToUnits = sprite.bounds.size.x > 0f ? sprite.rect.width / sprite.bounds.size.x : sprite.pixelsPerUnit;
            Vector2[] vertices = sprite.vertices;
            Vector2[] uvs = UnityEditor.Sprites.SpriteUtility.GetSpriteUVs(sprite, false);
            ushort[] triangles = sprite.triangles;
            Vector2 pivot = sprite.pivot;

            NativeSlice<Color32>? colors = null;
            if (hasColors)
                colors = sprite.GetVertexAttribute<Color32>(VertexAttribute.Color);

            GL.PushMatrix();
            GL.LoadOrtho();
            GL.Begin(GL.TRIANGLES);
            for (int i = 0; i < triangles.Length; ++i)
            {
                ushort index = triangles[i];
                Vector3 vertex = vertices[index];
                vertex = transform.MultiplyPoint(vertex);
                Vector2 uv = uvs[index];
                GL.Color(colors != null ? (Color)colors.Value[index] * color : color);
                GL.TexCoord(new Vector3(uv.x, uv.y, 0f));
                GL.Vertex3((vertex.x * pixelsToUnits + pivot.x) / spriteWidth, (vertex.y * pixelsToUnits + pivot.y) / spriteHeight, 0f);
            }
            GL.End();
            GL.PopMatrix();

            if (spriteRendererMaterial != null)
            {
                if (matHasTexture)
                    spriteRendererMaterial.SetTexture("_MainTex", oldTexture);
                if (matHasTexelSize)
                    spriteRendererMaterial.SetVector("_MainTex_TexelSize", oldTexelSize);
            }

            RenderTexture tmp2 = RenderTexture.GetTemporary(width, height, 0, GraphicsFormat.R8G8B8A8_UNorm);
            Graphics.Blit(tmp, tmp2, EditorGUIUtility.GUITextureBlit2SRGBMaterial);
            RenderTexture.active = tmp2;

            var copy = new Texture2D(width, height, TextureFormat.RGBA32, false);
            copy.hideFlags = HideFlags.HideAndDontSave;
            copy.filterMode = texture != null ? texture.filterMode : FilterMode.Point;
            copy.anisoLevel = texture != null ? texture.anisoLevel : 0;
            copy.wrapMode = texture != null ? texture.wrapMode : TextureWrapMode.Clamp;
            copy.ReadPixels(new Rect(0, 0, width, height), 0, 0);
            copy.Apply();

            RenderTexture.ReleaseTemporary(tmp);
            RenderTexture.ReleaseTemporary(tmp2);
            savedRTState.Restore();

            if (copyMaterial != null)
                DestroyImmediate(copyMaterial);

            return copy;
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public override Texture2D RenderStaticPreview(string assetPath, Object[] subAssets, int width, int height)
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SpriteInspector.RenderStaticPreview");
                return default;
            }
            if (targets == null || targets.Length == 0) return null;
            bool isPolygonSpriteAsset = false;
            var textureImporter = AssetImporter.GetAtPath(assetPath) as TextureImporter;
            if (textureImporter != null)
                isPolygonSpriteAsset = textureImporter.spriteImportMode == SpriteImportMode.Polygon;
            return BuildPreviewTexture(sprite, null, isPolygonSpriteAsset, width, height);
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public override bool HasPreviewGUI()
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SpriteInspector.HasPreviewGUI");
                return default;
            }
            if (targets == null || targets.Length == 0) return false;
            var spr = target as Sprite;
            return spr != null && UnityEditor.Sprites.SpriteUtility.GetSpriteTexture(spr, false) != null;
        }

        [Unbound.ImplementedIn(Compat.EditorSpriteUtilsFamily)]
        public override string GetInfoString()
        {
            if (!Compat.EditorSpriteUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.SpriteInspector.GetInfoString");
                return "";
            }
            if (targets == null || targets.Length == 0 || target == null) return "";
            Sprite spr = target as Sprite;
            if (spr == null) return "";
            return string.Format(CultureInfo.InvariantCulture, "({0}x{1})", (int)spr.rect.width, (int)spr.rect.height);
        }
    }
}
