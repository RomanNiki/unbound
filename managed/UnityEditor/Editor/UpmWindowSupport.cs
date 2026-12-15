using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEditor.Overlays;
using UnityEditor.ShortcutManagement;
using UnityEditor.StyleSheets;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityEditor
{
    public partial class EditorWindow
    {
        public bool TryGetOverlay(string id, out Overlay match)
        {
            match = null;
            return false;
        }
    }

    internal partial interface IMonoCecilHelper
    {
        IFileOpenInfo TryGetCecilFileOpenInfo(Type type, MethodInfo methodInfo);
    }

    internal partial class MonoCecilHelper : IMonoCecilHelper
    {
        public MonoCecilHelper() { }

        [Unbound.EditorFaithful("Unbound does not open external IDE source locations via Mono.Cecil")]
        public IFileOpenInfo TryGetCecilFileOpenInfo(Type type, MethodInfo methodInfo) => null;
    }

    [Serializable]
    internal partial class PreviewResizer
    {
        static float s_CachedPreviewSizeWhileDragging;

        [SerializeField] float m_CachedPref;
        [SerializeField] int m_ControlHash;
        [SerializeField] string m_PrefName = "";
        int m_Id;
        internal float containerMinimumHeightExpanded;

        public bool localFrame { get; set; }

        public PreviewResizer() { }

        public void Init(string prefName)
        {
            if (m_ControlHash != 0 && !string.IsNullOrEmpty(m_PrefName))
                return;
            m_PrefName = prefName ?? "";
            m_ControlHash = m_PrefName.GetHashCode();
            m_CachedPref = EditorPrefs.GetFloat(m_PrefName, -1f);
        }

        int id
        {
            get
            {
                if (m_Id == 0)
                    m_Id = GUIUtility.GetControlID(m_ControlHash, FocusType.Passive, new Rect());
                return m_Id;
            }
        }

        public float ResizeHandle(Rect windowPosition, float minSize, float minRemainingSize, float resizerHeight) =>
            ResizeHandle(windowPosition, minSize, minRemainingSize, resizerHeight, new Rect());

        public float ResizeHandle(Rect windowPosition, float minSize, float minRemainingSize, float resizerHeight, Rect dragRect)
        {
            if (Mathf.Abs(m_CachedPref) < minSize)
                m_CachedPref = minSize * Mathf.Sign(m_CachedPref == 0f ? -1f : m_CachedPref);

            float maxSize = Mathf.Max(minSize, windowPosition.height - minRemainingSize);
            bool expanded = GetExpanded();
            float previewSize = expanded ? Mathf.Clamp(m_CachedPref, minSize, maxSize) : 0f;
            if (Event.current != null && Event.current.type == EventType.Repaint && !expanded)
                previewSize = 0f;
            return previewSize;
        }

        public float SetExpanded(Rect windowPosition, float minSize, float minRemainingSize, float resizerHeight, Rect dragRect, bool isExpanded)
        {
            SetExpanded(isExpanded);
            return ResizeHandle(windowPosition, minSize, minRemainingSize, resizerHeight, dragRect);
        }

        public bool GetExpanded() => m_CachedPref > 0f;

        public float GetPreviewSize() => GetExpanded() ? m_CachedPref : 0f;

        public bool GetExpandedBeforeDragging() => s_CachedPreviewSizeWhileDragging > 0f;

        public void SetExpanded(bool expanded)
        {
            if (GetExpanded() == expanded) return;
            float mag = Mathf.Abs(m_CachedPref);
            if (mag < 1f) mag = 100f;
            m_CachedPref = expanded ? mag : -mag;
            if (!string.IsNullOrEmpty(m_PrefName))
                EditorPrefs.SetFloat(m_PrefName, m_CachedPref);
        }

        public void ToggleExpanded() => SetExpanded(!GetExpanded());

        public static float PixelPreciseCollapsibleSlider(int id, Rect position, float value, float min, float max, ref bool expanded) =>
            PixelPreciseCollapsibleSlider(id, position, value, min, max, ref expanded, false);

        public static float PixelPreciseCollapsibleSlider(int id, Rect position, float value, float min, float max, ref bool expanded, bool localFrame) =>
            expanded ? Mathf.Clamp(value, min, max) : 0f;

        internal void SetContainer(IMGUIContainer container, float minimumHeightCollapsed) { }
    }

    public sealed partial class EditorStyles
    {
        public static GUIStyle FromUSS(string ussStyleRuleName, string ussInPlaceStyleOverride = null) =>
            GUIStyleExtensions.FromUSS(ussStyleRuleName, ussInPlaceStyleOverride);

        public static GUIStyle FromUSS(GUIStyle baseStyle, string ussStyleRuleName, string ussInPlaceStyleOverride = null) =>
            GUIStyleExtensions.FromUSS(baseStyle, ussStyleRuleName, ussInPlaceStyleOverride);
    }

    [Serializable]
    internal partial class TickHandler
    {
        [SerializeField] float[] m_TickModulos = Array.Empty<float>();
        [SerializeField] float[] m_TickStrengths = Array.Empty<float>();
        [SerializeField] int m_SmallestTick;
        [SerializeField] int m_BiggestTick = -1;
        [SerializeField] float m_MinValue;
        [SerializeField] float m_MaxValue = 1f;
        [SerializeField] float m_PixelRange = 1f;

        public TickHandler() { }

        public int tickLevels => Math.Max(0, m_BiggestTick - m_SmallestTick + 1);

        public void SetTickModulos(float[] tickModulos)
        {
            m_TickModulos = tickModulos ?? Array.Empty<float>();
            m_TickStrengths = new float[m_TickModulos.Length];
        }

        public List<float> GetTickModulosForFrameRate(float frameRate)
        {
            if (frameRate <= 0f) frameRate = 60f;
            float frame = 1f / frameRate;
            var list = new List<float>
            {
                frame,
                frame * 5f,
                frame * 10f,
                0.5f,
                1f,
                5f,
                10f,
                30f,
                60f,
                300f,
                600f,
                1800f,
                3600f,
            };
            list.Sort();
            return list;
        }

        public void SetTickModulosForFrameRate(float frameRate) =>
            SetTickModulos(GetTickModulosForFrameRate(frameRate).ToArray());

        public void SetRanges(float minValue, float maxValue, float minPixel, float maxPixel)
        {
            m_MinValue = minValue;
            m_MaxValue = maxValue;
            m_PixelRange = Math.Max(1f, Math.Abs(maxPixel - minPixel));
        }

        public void SetTickStrengths(float tickMinSpacing, float tickMaxSpacing, bool sqrt)
        {
            if (m_TickModulos == null || m_TickModulos.Length == 0)
            {
                m_SmallestTick = 0;
                m_BiggestTick = -1;
                return;
            }
            if (m_TickStrengths == null || m_TickStrengths.Length != m_TickModulos.Length)
                m_TickStrengths = new float[m_TickModulos.Length];

            float range = Math.Max(1e-5f, m_MaxValue - m_MinValue);
            m_SmallestTick = 0;
            m_BiggestTick = m_TickModulos.Length - 1;
            for (int i = m_TickModulos.Length - 1; i >= 0; i--)
            {
                float pxPerTick = m_TickModulos[i] * m_PixelRange / range;
                float s = (pxPerTick - tickMinSpacing) / Math.Max(1e-4f, tickMaxSpacing - tickMinSpacing);
                s = Mathf.Clamp01(s);
                if (sqrt) s = Mathf.Sqrt(s);
                m_TickStrengths[i] = s;
                if (pxPerTick <= tickMinSpacing)
                    m_SmallestTick = Math.Min(i + 1, m_TickModulos.Length - 1);
            }
        }

        public float GetStrengthOfLevel(int level)
        {
            int idx = m_SmallestTick + level;
            if (idx < 0 || idx >= m_TickStrengths.Length) return 0f;
            return m_TickStrengths[idx];
        }

        public float GetPeriodOfLevel(int level)
        {
            int idx = m_SmallestTick + level;
            if (idx < 0 || idx >= m_TickModulos.Length) return 1f;
            return m_TickModulos[idx];
        }

        public int GetLevelWithMinSeparation(float pixelSeparation)
        {
            float range = Math.Max(1e-5f, m_MaxValue - m_MinValue);
            for (int i = 0; i < tickLevels; i++)
            {
                float px = GetPeriodOfLevel(i) * m_PixelRange / range;
                if (px >= pixelSeparation) return i;
            }
            return Math.Max(0, tickLevels - 1);
        }

        public float[] GetTicksAtLevel(int level, bool excludeTicksFromHigherlevels)
        {
            var list = new List<float>();
            GetTicksAtLevel(level, excludeTicksFromHigherlevels, list);
            return list.ToArray();
        }

        public void GetTicksAtLevel(int level, bool excludeTicksFromHigherlevels, List<float> list)
        {
            if (list == null) return;
            list.Clear();
            int idx = m_SmallestTick + level;
            if (idx < 0 || idx >= m_TickModulos.Length) return;
            float period = m_TickModulos[idx];
            if (period <= 0f || !float.IsFinite(period)) return;
            if (!float.IsFinite(m_MinValue) || !float.IsFinite(m_MaxValue) || m_MaxValue < m_MinValue) return;

            double rawStart = Math.Floor((double)m_MinValue / period);
            double rawEnd = Math.Ceiling((double)m_MaxValue / period);
            if (!double.IsFinite(rawStart) || !double.IsFinite(rawEnd)) return;
            const long maxIndex = 1_000_000_000L;
            long start = (long)Math.Clamp(rawStart, -maxIndex, maxIndex);
            long end = (long)Math.Clamp(rawEnd, -maxIndex, maxIndex);
            const long maxTicks = 256;
            if (end - start > maxTicks) end = start + maxTicks;
            for (long i = start; i <= end; i++)
            {
                if (excludeTicksFromHigherlevels && idx + 1 < m_TickModulos.Length)
                {
                    float nextPeriod = m_TickModulos[idx + 1];
                    if (nextPeriod > 0f && float.IsFinite(nextPeriod))
                    {
                        float ratio = nextPeriod / period;
                        int step = Mathf.RoundToInt(ratio);
                        if (step > 1 && Math.Abs(ratio - step) < 0.01f && (i % step) == 0)
                            continue;
                    }
                }
                list.Add((float)(i * (double)period));
            }
        }
    }

    [Serializable]
    internal partial class TickStyle
    {
        public EditorGUIUtility.SkinnedColor tickColor = new EditorGUIUtility.SkinnedColor(new Color(0.5f, 0.5f, 0.5f, 0.35f), new Color(0.2f, 0.2f, 0.2f, 0.35f));
        public EditorGUIUtility.SkinnedColor labelColor = new EditorGUIUtility.SkinnedColor(new Color(0.75f, 0.75f, 0.75f, 1f), new Color(0.25f, 0.25f, 0.25f, 1f));
        public int distMin = 10;
        public int distFull = 80;
        public int distLabel = 50;
        public bool stubs;
        public bool centerLabel;
        public string unit = "";

        public TickStyle() { }
    }

    internal partial class ZoomableArea
    {
        public void SetShownHRangeInsideMargins(float min, float max)
        {
            var r = shownAreaInsideMargins;
            r.xMin = min;
            r.xMax = max;
            shownAreaInsideMargins = r;
        }

        public void SetShownHRange(float min, float max)
        {
            var r = shownArea;
            r.xMin = min;
            r.xMax = max;
            shownArea = r;
        }

        [Unbound.EditorFaithful("host Editor viewport handles pan/zoom input outside IMGUI repaint")]
        public void BeginViewGUI() { }
        [Unbound.EditorFaithful("host Editor viewport handles pan/zoom input outside IMGUI repaint")]
        public void EndViewGUI() { }

        public float TimeToPixel(float time, Rect rect)
        {
            var area = shownArea;
            float w = area.width;
            if (Mathf.Approximately(w, 0f)) return rect.x;
            return (time - area.x) / w * rect.width + rect.x;
        }

        public float PixelToTime(float pixelX, Rect rect)
        {
            var area = shownArea;
            float rw = rect.width;
            if (Mathf.Approximately(rw, 0f)) return area.x;
            return (pixelX - rect.x) * area.width / rw + area.x;
        }
    }

    internal partial class PreviewScene : IDisposable
    {
        UnityEngine.SceneManagement.Scene m_Scene;
        readonly List<GameObject> m_GameObjects = new List<GameObject>();
        Camera m_Camera;

        public Camera camera => m_Camera;
        public UnityEngine.SceneManagement.Scene scene => m_Scene;

        public PreviewScene(string sceneName)
        {
            m_Scene = SceneManagement.EditorSceneManager.NewPreviewScene();
            var camGo = new GameObject(string.IsNullOrEmpty(sceneName) ? "Preview Camera" : sceneName + " Camera")
            {
                hideFlags = HideFlags.HideAndDontSave,
            };
            AddGameObject(camGo);
            m_Camera = camGo.AddComponent<Camera>();
            m_Camera.cameraType = CameraType.Preview;
            m_Camera.enabled = false;
            m_Camera.clearFlags = CameraClearFlags.Depth;
            m_Camera.fieldOfView = 15f;
            m_Camera.farClipPlane = 10f;
            m_Camera.nearClipPlane = 2f;
            m_Camera.scene = m_Scene;
        }

        public void AddGameObject(GameObject go)
        {
            if (go == null) return;
            if (!m_GameObjects.Contains(go))
            {
                if (m_Scene.IsValid())
                    UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(go, m_Scene);
                m_GameObjects.Add(go);
            }
        }

        public void AddManagedGO(GameObject go) => AddGameObject(go);

        public void Dispose()
        {
            for (int i = 0; i < m_GameObjects.Count; i++)
            {
                var go = m_GameObjects[i];
                if (go != null) UnityEngine.Object.DestroyImmediate(go);
            }
            m_GameObjects.Clear();
            m_Camera = null;
            if (m_Scene.IsValid())
            {
                SceneManagement.EditorSceneManager.ClosePreviewScene(m_Scene);
                m_Scene = default;
            }
        }
    }

    public partial class PreviewRenderUtility
    {
        PreviewScene m_PreviewScene;
        RenderTexture m_RenderTexture;
        Rect m_TargetRect;
        RenderTexture m_SavedActive;
        Color m_AmbientColor;
        Light[] m_Lights;
        bool m_CleanedUp;

        public Camera camera => m_PreviewScene?.camera;
        public float cameraFieldOfView
        {
            get => camera != null ? camera.fieldOfView : 15f;
            set { if (camera != null) camera.fieldOfView = value; }
        }
        public Color ambientColor { get => m_AmbientColor; set => m_AmbientColor = value; }
        public Light[] lights => m_Lights ?? Array.Empty<Light>();
        internal RenderTexture renderTexture => m_RenderTexture;
        internal PreviewScene previewScene => m_PreviewScene;

        public PreviewRenderUtility() : this(false, false) { }
        public PreviewRenderUtility(bool renderFullScene) : this(renderFullScene, false) { }

        public PreviewRenderUtility(bool renderFullScene, bool pixelPerfect)
        {
            m_PreviewScene = new PreviewScene("Preview Scene");
            var l0Go = CreateLight();
            var l1Go = CreateLight();
            m_PreviewScene.AddGameObject(l0Go);
            m_PreviewScene.AddGameObject(l1Go);
            var l0 = l0Go.GetComponent<Light>();
            var l1 = l1Go.GetComponent<Light>();
            l0.intensity = 1f;
            l1.intensity = 0.5f;
            m_Lights = new[] { l0, l1 };
        }

        protected static GameObject CreateLight()
        {
            var go = new GameObject("PreRenderLight") { hideFlags = HideFlags.HideAndDontSave };
            var l = go.AddComponent<Light>();
            l.type = LightType.Directional;
            l.intensity = 1f;
            l.enabled = false;
            return go;
        }

        public void AddSingleGO(GameObject go) => m_PreviewScene?.AddGameObject(go);
        [Obsolete("AddSingleGO(GameObject go, bool instantiateAtZero) has been deprecated, use AddSingleGo(GameObject go) instead. instantiateAtZero has no effect and is not supported.")]
        public void AddSingleGO(GameObject go, bool instantiateAtZero) => m_PreviewScene?.AddGameObject(go);
        internal void AddManagedGO(GameObject go) => m_PreviewScene?.AddManagedGO(go);

        public GameObject InstantiatePrefabInScene(GameObject prefab)
        {
            if (prefab == null) return null;
            var inst = UnityEngine.Object.Instantiate(prefab);
            AddSingleGO(inst);
            return inst;
        }

        public float GetScaleFactor(float width, float height)
        {
            float scaleX = Mathf.Max(Mathf.Min(width * 2f, 1024f), width) / Mathf.Max(1f, width);
            float scaleY = Mathf.Max(Mathf.Min(height * 2f, 1024f), height) / Mathf.Max(1f, height);
            return Mathf.Min(scaleX, scaleY) * EditorGUIUtility.pixelsPerPoint;
        }

        void EnsureRenderTexture(Rect r)
        {
            int w = Mathf.Clamp(Mathf.RoundToInt(r.width), 1, 2048);
            int h = Mathf.Clamp(Mathf.RoundToInt(r.height), 1, 2048);
            if (m_RenderTexture != null && m_RenderTexture.width == w && m_RenderTexture.height == h)
                return;
            if (m_RenderTexture != null)
            {
                m_RenderTexture.Release();
                UnityEngine.Object.DestroyImmediate(m_RenderTexture);
            }
            m_RenderTexture = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32)
            {
                hideFlags = HideFlags.HideAndDontSave,
                name = "PreviewRenderUtility RT",
            };
            m_RenderTexture.Create();
            if (camera != null) camera.targetTexture = m_RenderTexture;
        }

        public void BeginPreview(Rect r, GUIStyle previewBackground)
        {
            m_TargetRect = r;
            EnsureRenderTexture(r);
            m_SavedActive = RenderTexture.active;
            RenderTexture.active = m_RenderTexture;
        }

        public void BeginStaticPreview(Rect r) => BeginPreview(r, null);

        public void Render(bool allowScriptableRenderPipeline = false, bool updatefov = true)
        {
            if (camera != null && m_RenderTexture != null)
            {
                camera.targetTexture = m_RenderTexture;
                camera.Render();
            }
        }

        public Texture EndPreview()
        {
            RenderTexture.active = m_SavedActive;
            return m_RenderTexture;
        }

        public void EndAndDrawPreview(Rect r)
        {
            var tex = EndPreview();
            if (tex != null) DrawPreview(r, tex);
        }

        internal static void DrawPreview(Rect r, Texture texture)
        {
            if (texture != null) GUI.DrawTexture(r, texture, ScaleMode.StretchToFill, false);
        }

        public Texture2D EndStaticPreview()
        {
            EndPreview();
            int w = m_RenderTexture != null ? m_RenderTexture.width : 1;
            int h = m_RenderTexture != null ? m_RenderTexture.height : 1;
            return new Texture2D(w, h, TextureFormat.RGBA32, false);
        }

        public void Cleanup()
        {
            if (m_CleanedUp) return;
            m_CleanedUp = true;
            if (m_RenderTexture != null)
            {
                m_RenderTexture.Release();
                UnityEngine.Object.DestroyImmediate(m_RenderTexture);
                m_RenderTexture = null;
            }
            m_PreviewScene?.Dispose();
            m_PreviewScene = null;
            m_Lights = null;
        }
    }

    [Serializable]
    internal partial class TimeArea : ZoomableArea
    {
        internal const int kTickRulerDistMin = 3;
        internal const int kTickRulerDistFull = 80;
        internal const int kTickRulerDistLabel = 40;
        internal const float kTickRulerHeightMax = 0.7f;
        internal const float kTickRulerFatThreshold = 0.5f;

        public enum TimeFormat
        {
            None = 0,
            TimeFrame = 1,
            Frame = 2,
        }

        public enum TimeRulerDragMode
        {
            None = 0,
            Start = 1,
            End = 2,
            Dragging = 3,
            Cancel = 4,
        }

        [SerializeField] TickHandler m_HTicks = new TickHandler();
        [SerializeField] TickHandler m_VTicks = new TickHandler();

        public TickHandler hTicks
        {
            get => m_HTicks ??= new TickHandler();
            set => m_HTicks = value;
        }

        public TickHandler vTicks
        {
            get => m_VTicks ??= new TickHandler();
            set => m_VTicks = value;
        }

        public TimeArea(bool minimalGUI) : this(minimalGUI, true, true) { }
        public TimeArea(bool minimalGUI, bool enableSliderZoom) : this(minimalGUI, enableSliderZoom, enableSliderZoom) { }

        public TimeArea(bool minimalGUI, bool enableSliderZoomHorizontal, bool enableSliderZoomVertical)
            : base(minimalGUI, enableSliderZoomHorizontal, enableSliderZoomVertical)
        {
            m_HTicks.SetTickModulosForFrameRate(60f);
            m_VTicks.SetTickModulos(new[] { 0.01f, 0.05f, 0.1f, 0.5f, 1f, 5f, 10f, 50f, 100f });
        }

        public void SetTickMarkerRanges()
        {
            var area = shownArea;
            var r = drawRect;
            hTicks.SetRanges(area.xMin, area.xMax, r.xMin, r.xMax);
            vTicks.SetRanges(area.yMin, area.yMax, r.yMin, r.yMax);
        }

        public void DrawMajorTicks(Rect position, float frameRate)
        {
            if (Event.current == null || Event.current.type != EventType.Repaint) return;
            SetTickMarkerRanges();
            hTicks.SetTickStrengths(kTickRulerDistMin, kTickRulerDistFull, true);
            int level = hTicks.GetLevelWithMinSeparation(kTickRulerDistLabel);
            var ticks = hTicks.GetTicksAtLevel(level, false);
            var col = new Color(1f, 1f, 1f, 0.08f);
            for (int i = 0; i < ticks.Length; i++)
            {
                float x = TimeToPixel(ticks[i], position);
                if (x >= position.xMin && x <= position.xMax)
                    DrawVerticalLine(x, position.yMin, position.yMax, col);
            }
        }

        public void TimeRuler(Rect position, float frameRate) =>
            TimeRuler(position, frameRate, true, false, 1f, TimeFormat.TimeFrame);

        public void TimeRuler(Rect position, float frameRate, bool labels, bool useEntireHeight, float alpha, TimeFormat timeFormat)
        {
            if (Event.current == null || Event.current.type != EventType.Repaint) return;
            SetTickMarkerRanges();
            hTicks.SetTickStrengths(kTickRulerDistMin, kTickRulerDistFull, true);
            int labelLevel = hTicks.GetLevelWithMinSeparation(kTickRulerDistLabel);
            var ticks = hTicks.GetTicksAtLevel(labelLevel, false);
            var tickCol = new Color(0.65f, 0.65f, 0.7f, 0.5f * alpha);
            for (int i = 0; i < ticks.Length; i++)
            {
                float x = TimeToPixel(ticks[i], position);
                if (x < position.xMin || x > position.xMax) continue;
                float topY = useEntireHeight ? position.yMin : position.yMax - position.height * 0.35f;
                DrawVerticalLine(x, topY, position.yMax, tickCol);
                if (labels)
                {
                    string lbl = FormatTickTime(ticks[i], frameRate, timeFormat);
                    GUI.Label(new Rect(x + 2f, position.yMin, 56f, position.height), lbl, EditorStyles.miniLabel);
                }
            }
        }

        public static void DrawPlayhead(float x, float yMin, float yMax, float thickness, float alpha)
        {
            DrawVerticalLine(x, yMin, yMax, new Color(1f, 1f, 1f, alpha));
        }

        public static void DrawVerticalLine(float x, float minY, float maxY, Color color)
        {
            if (Event.current == null || Event.current.type != EventType.Repaint) return;
            EditorGUI.DrawRect(new Rect(x, minY, 1f, Math.Max(0f, maxY - minY)), color);
        }

        public static void DrawVerticalLineFast(float x, float minY, float maxY, Color color) =>
            DrawVerticalLine(x, minY, maxY, color);

        [Unbound.EditorFaithful("ruler drag interaction returns None when no mouse drag event is active")]
        public TimeRulerDragMode BrowseRuler(Rect position, ref float time, float frameRate, bool pickAnywhere, GUIStyle thumbStyle) =>
            TimeRulerDragMode.None;

        [Unbound.EditorFaithful("ruler drag interaction returns None when no mouse drag event is active")]
        public TimeRulerDragMode BrowseRuler(Rect position, int id, ref float time, float frameRate, bool pickAnywhere, GUIStyle thumbStyle) =>
            TimeRulerDragMode.None;

        public float FrameToPixel(float i, float frameRate, Rect rect)
        {
            float fps = frameRate > 0f ? frameRate : 60f;
            return TimeToPixel(i / fps, rect);
        }

        public float TimeField(Rect rect, int id, float time, float frameRate, TimeFormat timeFormat) => time;
        public float ValueField(Rect rect, int id, float value) => value;

        public string FormatTime(float time, float frameRate, TimeFormat timeFormat)
        {
            if (timeFormat == TimeFormat.Frame)
            {
                float fps = frameRate > 0f ? frameRate : 60f;
                return Mathf.RoundToInt(time * fps).ToString(CultureInfo.InvariantCulture);
            }
            return time.ToString("0.##", CultureInfo.InvariantCulture) + "s";
        }

        public virtual string FormatTickTime(float time, float frameRate, TimeFormat timeFormat) =>
            FormatTime(time, frameRate, timeFormat);

        public string FormatValue(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);

        public float SnapTimeToWholeFPS(float time, float frameRate)
        {
            if (frameRate <= 0f) return time;
            return Mathf.Round(time * frameRate) / frameRate;
        }

        public void DrawTimeOnSlider(float time, Color c, float maxTime, float leftSidePadding = 0f, float rightSidePadding = 0f)
        {
            if (Event.current == null || Event.current.type != EventType.Repaint) return;
            var r = drawRect;
            float x = TimeToPixel(Mathf.Clamp(time, 0f, MathF.Max(0f, maxTime)), r);
            if (x >= r.xMin + leftSidePadding && x <= r.xMax - rightSidePadding)
                DrawVerticalLine(x, r.yMin, r.yMax, c);
        }
    }
}

namespace UnityEditor.Experimental
{
    public partial class EditorResources
    {
        internal static StyleBlock GetStyle(string selectorName, params StyleState[] states) => default;
        internal static StyleBlock GetStyle(int selectorKey, params StyleState[] states) => default;
    }
}

namespace UnityEditor.StyleSheets
{
    [Flags]
    internal enum StyleState : long
    {
        none = 0L,
        all = 9223372036854775807L,
        normal = 1L,
        active = 2L,
        anyLink = 4L,
        @checked = 8L,
        @default = 16L,
        defined = 32L,
        disabled = 64L,
        empty = 128L,
        enabled = 256L,
        first = 512L,
        firstChild = 1024L,
        firstOfType = 2048L,
        fullscreen = 4096L,
        focus = 8192L,
        focusVisible = 16384L,
        host = 32768L,
        hover = 65536L,
        indeterminate = 131072L,
        inRange = 262144L,
        invalid = 524288L,
        lastChild = 1048576L,
        lastOfType = 2097152L,
        link = 4194304L,
        onlyChild = 8388608L,
        onlyOfType = 16777216L,
        optional = 33554432L,
        outOfRange = 67108864L,
        readOnly = 134217728L,
        readWrite = 268435456L,
        required = 536870912L,
        scope = 1073741824L,
        target = 2147483648L,
        valid = 4294967296L,
        visited = 8589934592L,
        root = 17179869184L,
        any = -9223372036854775808L,
    }

    internal unsafe partial class StyleCatalog { }

    internal unsafe partial struct StyleValue : IEquatable<StyleValue>
    {
        public int key;
        public Type type;
        public int index;
        public StyleState state;

        public enum Type
        {
            Undefined = -1,
            Keyword = 1,
            Number = 2,
            Color = 4,
            Text = 9,
            Rect = 10,
            Group = 11,
            Function = 12,
            Any = 2147483647,
        }

        public bool Equals(StyleValue other) =>
            key == other.key && type == other.type && index == other.index && state == other.state;
        public override bool Equals(object obj) => obj is StyleValue other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(key, (int)type, index, state);
    }

    internal readonly partial struct StyleBlock
    {
        public readonly int name;
        public readonly StyleState[] states;
        public readonly StyleValue[] values;
        public readonly StyleCatalog catalog;

        public bool IsValid() => name != 0 && values != null && values.Length > 0;

        public bool HasKeyword(int key)
        {
            if (values == null) return false;
            for (int i = 0; i < values.Length; i++)
                if (values[i].key == key && values[i].type == StyleValue.Type.Keyword)
                    return true;
            return false;
        }

        public bool HasKeyword(string key) => !string.IsNullOrEmpty(key) && HasKeyword(key.GetHashCode());
        public bool GetBool(int key, bool defaultValue = false) => defaultValue;
        public bool GetBool(string key, bool defaultValue = false) => defaultValue;
        public float GetFloat(int key, float defaultValue = 0f) => defaultValue;
        public float GetFloat(string key, float defaultValue = 0f) => defaultValue;
        public Color GetColor(int key, Color defaultValue = default) => defaultValue;
        public Color GetColor(string key, Color defaultValue = default) => defaultValue;
        public string GetText(int key, string defaultValue = "") => defaultValue;
        public string GetText(string key, string defaultValue = "") => defaultValue;
        public int GetInt(int key, int defaultValue = 0) => defaultValue;
        public int GetInt(string key, int defaultValue = 0) => defaultValue;
        [Unbound.EditorFaithful("StyleCatalog texture lookup returns null when no USS style catalog is loaded")]
        public Texture2D GetTexture(int key, bool autoScale = false) => null;
        [Unbound.EditorFaithful("StyleCatalog texture lookup returns null when no USS style catalog is loaded")]
        public Texture2D GetTexture(string key) => null;
    }

    internal static partial class GUIStyleExtensions
    {
        static readonly Dictionary<string, GUIStyle> s_Cache = new Dictionary<string, GUIStyle>(StringComparer.Ordinal);

        internal static GUIStyle FromUSS(string ussStyleRuleName, string ussInPlaceStyleOverride = null, GUISkin srcSkin = null)
        {
            string name = ussStyleRuleName ?? "";
            if (string.IsNullOrEmpty(ussInPlaceStyleOverride) && s_Cache.TryGetValue(name, out var cached))
                return cached;

            GUIStyle style = null;
            var skin = srcSkin ?? GUI.skin;
            if (skin != null && !string.IsNullOrEmpty(name))
                style = skin.FindStyle(name);

            if (style == null)
            {
                style = new GUIStyle(GUIStyle.none) { name = name };
                style.normal.textColor = EditorGUIUtility.isProSkin ? new Color(0.82f, 0.82f, 0.82f, 1f) : new Color(0.15f, 0.15f, 0.15f, 1f);
            }
            if (string.IsNullOrEmpty(ussInPlaceStyleOverride))
                s_Cache[name] = style;
            return style;
        }

        internal static GUIStyle FromUSS(GUIStyle baseStyle, string ussStyleRuleName, string ussInPlaceStyleOverride = null, GUISkin srcSkin = null)
        {
            var s = baseStyle != null ? new GUIStyle(baseStyle) : FromUSS(ussStyleRuleName, ussInPlaceStyleOverride, srcSkin);
            if (!string.IsNullOrEmpty(ussStyleRuleName)) s.name = ussStyleRuleName;
            return s;
        }

        internal static GUIStyle ApplyUSS(GUIStyle style, string ussStyleRuleName, string ussInPlaceStyleOverride = null) =>
            style ?? FromUSS(ussStyleRuleName, ussInPlaceStyleOverride);

        internal static string StyleNameToBlockName(string guiStyleName, bool appendImguiPrefix = true)
        {
            string raw = (guiStyleName ?? "").Replace(" ", "-").ToLowerInvariant();
            return appendImguiPrefix ? "imgui-" + raw : raw;
        }
    }
}

namespace UnityEditor.ShortcutManagement
{
    internal enum CanCreateProfileResult
    {
        Success = 0,
        InvalidProfileId = 1,
        DuplicateProfileId = 2,
        MissingParentProfile = 3,
    }

    internal enum CanDeleteProfileResult
    {
        Success = 0,
        ProfileNotFound = 1,
        ProfileHasDependencies = 2,
    }

    internal enum CanRenameProfileResult
    {
        Success = 0,
        ProfileNotFound = 1,
        InvalidProfileId = 2,
        DuplicateProfileId = 3,
    }

    internal partial interface IAvailableShortcutsChangedNotifier
    {
        event Action availableShortcutsChanged;
    }

    internal partial interface IBindingValidator
    {
        bool IsKeyValid(KeyCode key, out string invalidKeyMessage);
        bool IsCombinationValid(IEnumerable<KeyCombination> keyCombinations, out string invalidBindingMessage);
        bool IsBindingValid(ShortcutEntry shortcut, out string invalidBindingMessage);
    }

    internal partial interface IDiscovery
    {
        IEnumerable<ShortcutEntry> GetAllShortcuts();
    }

    internal partial interface ILastUsedProfileIdProvider
    {
        string lastUsedProfileId { get; set; }
    }

    internal partial interface IShortcutProfileStore
    {
        bool ValidateProfileId(string id);
        bool ProfileExists(string id);
        void SaveShortcutProfileJson(string id, string json);
        string LoadShortcutProfileJson(string id);
        void DeleteShortcutProfile(string id);
        IEnumerable<string> GetAllProfileIds();
    }

    [Serializable]
    internal partial class ShortcutProfile
    {
        internal ShortcutProfile() { }
    }

    internal partial interface IShortcutProfileManager
    {
        void UpdateBaseProfile(IEnumerable<ShortcutEntry> baseProfile);
        void ReloadProfiles();
        IEnumerable<ShortcutProfile> GetProfiles();
        ShortcutProfile GetProfileById(string profileId);
        CanCreateProfileResult CanCreateProfile(string profileId, ShortcutProfile parentProfile = null);
        ShortcutProfile CreateProfile(string profileId, ShortcutProfile parentProfile = null);
        CanDeleteProfileResult CanDeleteProfile(ShortcutProfile profile);
        void DeleteProfile(ShortcutProfile profile);
        CanRenameProfileResult CanRenameProfile(ShortcutProfile profile, string newProfileId);
        void RenameProfile(ShortcutProfile profile, string newProfileId);
        IEnumerable<ShortcutEntry> GetAllShortcuts();
        void ModifyShortcutEntry(Identifier identifier, IEnumerable<KeyCombination> combinationSequence);
        void ClearShortcutOverride(Identifier identifier);
        void ResetToDefault();
        void ResetToDefault(ShortcutEntry entry);
        string GetProfileId(string path);
        void ImportProfile(string path);
        void ExportProfile(string path);
        ShortcutProfile activeProfile { get; set; }
        event Action<IShortcutProfileManager, Identifier, ShortcutBinding, ShortcutBinding> shortcutBindingChanged;
        event Action<IShortcutProfileManager, ShortcutProfile, ShortcutProfile> activeProfileChanged;
        event Action<IShortcutProfileManager> loadedProfilesChanged;
    }

    internal sealed class DefaultShortcutProfileManager : IShortcutProfileManager
    {
        ShortcutProfile m_ActiveProfile;
        public ShortcutProfile activeProfile { get => m_ActiveProfile; set => m_ActiveProfile = value; }
        public event Action<IShortcutProfileManager, Identifier, ShortcutBinding, ShortcutBinding> shortcutBindingChanged;
        public event Action<IShortcutProfileManager, ShortcutProfile, ShortcutProfile> activeProfileChanged;
        public event Action<IShortcutProfileManager> loadedProfilesChanged;

        public void UpdateBaseProfile(IEnumerable<ShortcutEntry> baseProfile) { }
        public void ReloadProfiles() { }
        public IEnumerable<ShortcutProfile> GetProfiles() => Array.Empty<ShortcutProfile>();
        public ShortcutProfile GetProfileById(string profileId) => null;
        public CanCreateProfileResult CanCreateProfile(string profileId, ShortcutProfile parentProfile = null) => default;
        public ShortcutProfile CreateProfile(string profileId, ShortcutProfile parentProfile = null) => null;
        public CanDeleteProfileResult CanDeleteProfile(ShortcutProfile profile) => default;
        public void DeleteProfile(ShortcutProfile profile) { }
        public CanRenameProfileResult CanRenameProfile(ShortcutProfile profile, string newProfileId) => default;
        public void RenameProfile(ShortcutProfile profile, string newProfileId) { }
        public IEnumerable<ShortcutEntry> GetAllShortcuts() => Array.Empty<ShortcutEntry>();
        public void ModifyShortcutEntry(Identifier identifier, IEnumerable<KeyCombination> combinationSequence) { }
        public void ClearShortcutOverride(Identifier identifier) { }
        public void ResetToDefault() { }
        public void ResetToDefault(ShortcutEntry entry) { }
        public string GetProfileId(string path) => "";
        public void ImportProfile(string path) { }
        public void ExportProfile(string path) { }

        internal void TouchEvents()
        {
            shortcutBindingChanged?.Invoke(this, default, default, default);
            activeProfileChanged?.Invoke(this, null, null);
            loadedProfilesChanged?.Invoke(this);
        }
    }

    internal partial class ShortcutController : IAvailableShortcutsChangedNotifier
    {
        readonly IContextManager m_ContextManager;
        readonly IShortcutProfileManager m_ProfileManager;

        internal ShortcutController()
        {
            m_ContextManager = new ContextManager();
            m_ProfileManager = new DefaultShortcutProfileManager();
        }

        public ShortcutController(IDiscovery discovery, IContextManager contextManager, IBindingValidator bindingValidator, IShortcutProfileStore profileStore, ILastUsedProfileIdProvider lastUsedProfileIdProvider)
        {
            m_ContextManager = contextManager ?? new ContextManager();
            m_ProfileManager = new DefaultShortcutProfileManager();
        }

        public IShortcutProfileManager profileManager => m_ProfileManager;
        public IContextManager contextManager => m_ContextManager;
        public event Action availableShortcutsChanged;

        internal void RebuildShortcuts() { availableShortcutsChanged?.Invoke(); }
        internal bool HasAnyEntries(Event evt) => false;
        internal void HandleKeyEvent(Event evt) { }
        internal void ResetShortcutState(EventType type, KeyCode keyCode) { }
        internal string GetKeyCombinationFor(string shortcutId) => "";
    }

    [InitializeOnLoad]
    internal static partial class ShortcutIntegration
    {
        static ShortcutController s_Instance;
        static bool s_Enabled = true;
        internal static bool s_IgnoreWhenPlayModeFocused;

        public static ShortcutController instance => s_Instance ??= new ShortcutController();
        internal static bool enabled { get => s_Enabled; set => s_Enabled = value; }
        public static bool ignoreWhenPlayModeFocused { get => s_IgnoreWhenPlayModeFocused; set => s_IgnoreWhenPlayModeFocused = value; }
    }
}

namespace UnityEditor.Overlays
{
    public partial class OverlayToolbar : VisualElement
    {
        public OverlayToolbar()
        {
            AddToClassList("unity-overlay-toolbar");
            if (Unbound.UIElements.UiResources.EditorLoad("StyleSheets/Overlays/OverlayCommon.uss") is StyleSheet common)
                styleSheets.Add(common);
            var themePath = "StyleSheets/Overlays/Overlay" + (EditorGUIUtility.isProSkin ? "Dark" : "Light") + ".uss";
            if (Unbound.UIElements.UiResources.EditorLoad(themePath) is StyleSheet theme)
                styleSheets.Add(theme);
        }

        public void SetupChildrenAsButtonStrip()
        {
            UnityEditor.Toolbars.EditorToolbarUtility.SetupChildrenAsButtonStrip(this);
        }
    }
}

namespace UnityEditor.Toolbars
{
    public partial interface IAccessContainerWindow
    {
        EditorWindow containerWindow { get; set; }
    }

    internal sealed partial class EditorToolbar
    {
        public const string elementClassName = "unity-editor-toolbar-element";
        public const string elementIconClassName = "unity-editor-toolbar-element__icon";
        public const string elementLabelClassName = "unity-editor-toolbar-element__label";
        public const string elementTextIconClassName = "unity-editor-toolbar-element__text-icon";

        readonly List<string> m_Ids = new List<string>();
        readonly EditorWindow m_Context;
        readonly VisualElement m_Root;

        public EditorToolbar(IEnumerable<string> toolbarElementIds, EditorWindow context = null)
        {
            m_Context = context;
            if (toolbarElementIds != null)
                m_Ids.AddRange(toolbarElementIds);
            m_Root = new VisualElement();
            m_Root.style.flexDirection = FlexDirection.Row;
            LoadToolbarElements(m_Root);
        }

        public VisualElement rootVisualElement => m_Root;

        public static OverlayToolbar CreateOverlay(IEnumerable<string> toolbarElementIds, EditorWindow context = null)
        {
            var toolbar = new OverlayToolbar();
            if (toolbarElementIds != null)
            {
                var mgr = EditorToolbarManager.instance;
                foreach (var id in toolbarElementIds)
                {
                    if (string.IsNullOrEmpty(id)) continue;
                    if (mgr != null && mgr.TryCreateElementFromId(context, id, out var el) && el != null)
                        toolbar.Add(el);
                }
            }
            return toolbar;
        }

        internal void LoadToolbarElements(VisualElement root)
        {
            if (root == null) return;
            var mgr = EditorToolbarManager.instance;
            foreach (var id in m_Ids)
            {
                if (string.IsNullOrEmpty(id)) continue;
                if (mgr != null && mgr.TryCreateElementFromId(m_Context, id, out var el) && el != null)
                    root.Add(el);
            }
        }
    }

    internal sealed partial class EditorToolbarManager : ScriptableSingleton<EditorToolbarManager>
    {
        Dictionary<string, Type> m_ElementsById;

        void EnsureIndex()
        {
            if (m_ElementsById != null) return;
            m_ElementsById = new Dictionary<string, Type>(StringComparer.Ordinal);
            var types = TypeCache.GetTypesWithAttribute<EditorToolbarElementAttribute>();
            foreach (var t in types)
            {
                if (t == null || t.IsAbstract || !typeof(VisualElement).IsAssignableFrom(t)) continue;
                var attr = Attribute.GetCustomAttribute(t, typeof(EditorToolbarElementAttribute)) as EditorToolbarElementAttribute;
                if (attr != null && !string.IsNullOrEmpty(attr.id))
                    m_ElementsById[attr.id] = t;
            }
        }

        public bool Exists(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            EnsureIndex();
            return m_ElementsById.ContainsKey(id);
        }

        public bool TryCreateElementFromId(EditorWindow context, string id, out VisualElement element)
        {
            element = null;
            if (string.IsNullOrEmpty(id)) return false;
            EnsureIndex();
            if (!m_ElementsById.TryGetValue(id, out var t)) return false;
            try
            {
                element = Activator.CreateInstance(t, nonPublic: true) as VisualElement;
                if (element is IAccessContainerWindow access)
                    access.containerWindow = context;
                if (element != null)
                    element.AddToClassList(EditorToolbar.elementClassName);
                return element != null;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"EditorToolbarManager: failed to create toolbar element '{id}' ({t.FullName}): {ex.Message}");
                return false;
            }
        }
    }

    public static partial class EditorToolbarUtility
    {
        internal const string buttonStripClassName = "unity-editor-toolbar__button-strip";
        internal const string stripElementClassName = "unity-editor-toolbar__button-strip-element";
        internal const string leftStripElementClassName = "unity-editor-toolbar__button-strip-element--left";
        internal const string middleStripElementClassName = "unity-editor-toolbar__button-strip-element--middle";
        internal const string rightStripElementClassName = "unity-editor-toolbar__button-strip-element--right";
        internal const string aloneStripElementClassName = "unity-editor-toolbar__button-strip-element--alone";

        public static void SetupChildrenAsButtonStrip(VisualElement root)
        {
            if (root == null) return;
            root.AddToClassList(buttonStripClassName);
            ApplyButtonStripStylesToChildren(root);
        }

        internal static void ApplyButtonStripStylesToChildren(VisualElement root)
        {
            if (root == null) return;
            int count = root.childCount;
            for (int i = 0; i < count; i++)
            {
                var child = root[i];
                child.AddToClassList(stripElementClassName);
                if (count == 1) child.AddToClassList(aloneStripElementClassName);
                else if (i == 0) child.AddToClassList(leftStripElementClassName);
                else if (i == count - 1) child.AddToClassList(rightStripElementClassName);
                else child.AddToClassList(middleStripElementClassName);
            }
        }

        internal static void LoadStyleSheets(string name, VisualElement target) { }
        internal static VisualTreeAsset LoadUxml(string name) => null;
    }

    public partial class EditorToolbarToggle : UnityEditor.UIElements.ToolbarToggle
    {
        public new const string ussClassName = "unity-editor-toolbar-toggle";
        string m_Text = "";
        string m_TextIcon;
        Texture2D m_OnIcon;
        Texture2D m_OffIcon;

        public EditorToolbarToggle() { AddToClassList(ussClassName); }
        public EditorToolbarToggle(string text) : this() { this.text = text; }
        public EditorToolbarToggle(Texture2D icon) : this() { this.icon = icon; }
        public EditorToolbarToggle(Texture2D onIcon, Texture2D offIcon) : this() { this.onIcon = onIcon; this.offIcon = offIcon; }
        public EditorToolbarToggle(string textIcon, string label) : this() { m_TextIcon = textIcon; text = label; }
        public EditorToolbarToggle(string text, Texture2D onIcon, Texture2D offIcon) : this() { this.text = text; this.onIcon = onIcon; this.offIcon = offIcon; }

        public new string text { get => m_Text; set { m_Text = value ?? ""; base.text = m_Text; } }
        public string textIcon { get => m_TextIcon; set => m_TextIcon = value; }
        public Texture2D icon { get => m_OnIcon; set { m_OnIcon = value; m_OffIcon = value; } }
        public Texture2D onIcon { get => m_OnIcon; set => m_OnIcon = value; }
        public Texture2D offIcon { get => m_OffIcon; set => m_OffIcon = value; }

        public override void SetValueWithoutNotify(bool newValue) => base.SetValueWithoutNotify(newValue);
    }

    public partial class EditorToolbarButton : UnityEditor.UIElements.ToolbarButton
    {
        readonly Image m_IconElement;
        readonly TextElement m_TextIconElement;
        readonly TextElement m_TextElement;
        string m_Text = "";
        string m_TextIcon = "";
        Texture2D m_Icon;

        public EditorToolbarButton() : this((Action)null) { }

        public EditorToolbarButton(Action clickEvent) : base(clickEvent)
        {
            AddToClassList(EditorToolbar.elementClassName);

            m_IconElement = new Image { scaleMode = ScaleMode.ScaleToFit };
            m_IconElement.AddToClassList(EditorToolbar.elementIconClassName);
            Add(m_IconElement);

            m_TextIconElement = new TextElement { name = "EditorToolbarButtonTextIcon" };
            m_TextIconElement.AddToClassList(EditorToolbar.elementTextIconClassName);
            Add(m_TextIconElement);

            m_TextElement = new TextElement { name = "EditorToolbarButtonText" };
            m_TextElement.AddToClassList(EditorToolbar.elementLabelClassName);
            Add(m_TextElement);
        }

        public EditorToolbarButton(string text, Action clickEvent) : this(clickEvent) { this.text = text; }
        public EditorToolbarButton(Texture2D icon, Action clickEvent) : this(clickEvent) { this.icon = icon; }
        public EditorToolbarButton(string text, Texture2D icon, Action clickEvent) : this(clickEvent) { this.text = text; this.icon = icon; }

        public new string text
        {
            get => m_Text;
            set
            {
                m_Text = value ?? "";
                m_TextElement.text = m_Text;
            }
        }
        internal string textIcon
        {
            get => m_TextIcon;
            set
            {
                m_TextIcon = value ?? "";
                m_TextIconElement.text = m_TextIcon;
            }
        }
        public Texture2D icon
        {
            get => m_Icon;
            set
            {
                m_Icon = value;
                m_IconElement.image = value;
            }
        }
    }
}

namespace UnityEditorInternal
{
    internal partial interface IAnimationContextualResponder
    {
        bool IsAnimatable(UnityEditor.PropertyModification[] modifications);
        bool IsEditable(UnityEngine.Object targetObject);
        bool KeyExists(UnityEditor.PropertyModification[] modifications);
        bool CandidateExists(UnityEditor.PropertyModification[] modifications);
        bool CurveExists(UnityEditor.PropertyModification[] modifications);
        bool HasAnyCandidates();
        bool HasAnyCurves();
        void AddKey(UnityEditor.PropertyModification[] modifications);
        void RemoveKey(UnityEditor.PropertyModification[] modifications);
        void RemoveCurve(UnityEditor.PropertyModification[] modifications);
        void AddCandidateKeys();
        void AddAnimatedKeys();
        void GoToNextKeyframe(UnityEditor.PropertyModification[] modifications);
        void GoToPreviousKeyframe(UnityEditor.PropertyModification[] modifications);
    }

    internal partial class AnimationPropertyContextualMenu
    {
        public static AnimationPropertyContextualMenu Instance = new AnimationPropertyContextualMenu();
        IAnimationContextualResponder m_Responder;

        public AnimationPropertyContextualMenu() { }
        public void SetResponder(IAnimationContextualResponder responder) => m_Responder = responder;
        public bool IsResponder(IAnimationContextualResponder responder) => ReferenceEquals(m_Responder, responder);
    }
}
