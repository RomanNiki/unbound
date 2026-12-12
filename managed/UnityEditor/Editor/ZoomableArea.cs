using System;
using UnityEngine;

namespace UnityEditor
{
    [Serializable]
    internal partial class ZoomableArea
    {
        public enum YDirection
        {
            Positive = 0,
            Negative = 1,
        }

        const float DefaultMinScale = 1e-5f;
        const float DefaultMaxScale = 100000f;
        const float DefaultMinWidth = 0.05f;
        const float DefaultMinHeight = 0.05f;
        const float DefaultSliderSize = 13f;

        [SerializeField] bool m_HRangeLocked;
        [SerializeField] bool m_VRangeLocked;
        public bool hZoomLockedByDefault;
        public bool vZoomLockedByDefault;

        [SerializeField] float m_HBaseRangeMin = 0f;
        [SerializeField] float m_HBaseRangeMax = 1f;
        [SerializeField] float m_VBaseRangeMin = 0f;
        [SerializeField] float m_VBaseRangeMax = 1f;

        [SerializeField] bool m_HAllowExceedBaseRangeMin = true;
        [SerializeField] bool m_HAllowExceedBaseRangeMax = true;
        [SerializeField] bool m_VAllowExceedBaseRangeMin = true;
        [SerializeField] bool m_VAllowExceedBaseRangeMax = true;

        float m_HScaleMin = DefaultMinScale;
        float m_HScaleMax = DefaultMaxScale;
        float m_VScaleMin = DefaultMinScale;
        float m_VScaleMax = DefaultMaxScale;
        float m_MinWidth = DefaultMinWidth;

        [SerializeField] bool m_ScaleWithWindow;
        [SerializeField] bool m_HSlider = true;
        [SerializeField] bool m_VSlider = true;
        [SerializeField] bool m_IgnoreScrollWheelUntilClicked;
        [SerializeField] bool m_EnableMouseInput = true;
        [SerializeField] bool m_EnableSliderZoomHorizontal = true;
        [SerializeField] bool m_EnableSliderZoomVertical = true;

        public bool m_UniformScale;
        [SerializeField] YDirection m_UpDirection = YDirection.Positive;
        [SerializeField] Rect m_DrawArea = new Rect(0f, 0f, 100f, 100f);
        [SerializeField] internal Vector2 m_Scale = new Vector2(1f, -1f);
        [SerializeField] internal Vector2 m_Translation = new Vector2(0f, 0f);
        [SerializeField] float m_MarginLeft;
        [SerializeField] float m_MarginRight;
        [SerializeField] float m_MarginTop;
        [SerializeField] float m_MarginBottom;
        [SerializeField] Rect m_LastShownAreaInsideMargins = new Rect(0f, 0f, 100f, 100f);
        internal int areaControlID;
        [SerializeField] bool m_MinimalGUI;

        public ZoomableArea()
            : this(false, true, true)
        {
        }

        public ZoomableArea(bool minimalGUI)
            : this(minimalGUI, true, true)
        {
        }

        public ZoomableArea(bool minimalGUI, bool enableSliderZoom)
            : this(minimalGUI, enableSliderZoom, enableSliderZoom)
        {
        }

        public ZoomableArea(bool minimalGUI, bool enableSliderZoomHorizontal, bool enableSliderZoomVertical)
        {
            m_MinimalGUI = minimalGUI;
            m_EnableSliderZoomHorizontal = enableSliderZoomHorizontal;
            m_EnableSliderZoomVertical = enableSliderZoomVertical;
        }

        public bool hRangeLocked { get => m_HRangeLocked; set => m_HRangeLocked = value; }
        public bool vRangeLocked { get => m_VRangeLocked; set => m_VRangeLocked = value; }
        public float hBaseRangeMin { get => m_HBaseRangeMin; set => m_HBaseRangeMin = value; }
        public float hBaseRangeMax { get => m_HBaseRangeMax; set => m_HBaseRangeMax = value; }
        public float vBaseRangeMin { get => m_VBaseRangeMin; set => m_VBaseRangeMin = value; }
        public float vBaseRangeMax { get => m_VBaseRangeMax; set => m_VBaseRangeMax = value; }
        public bool hAllowExceedBaseRangeMin { get => m_HAllowExceedBaseRangeMin; set => m_HAllowExceedBaseRangeMin = value; }
        public bool hAllowExceedBaseRangeMax { get => m_HAllowExceedBaseRangeMax; set => m_HAllowExceedBaseRangeMax = value; }
        public bool vAllowExceedBaseRangeMin { get => m_VAllowExceedBaseRangeMin; set => m_VAllowExceedBaseRangeMin = value; }
        public bool vAllowExceedBaseRangeMax { get => m_VAllowExceedBaseRangeMax; set => m_VAllowExceedBaseRangeMax = value; }

        public float hRangeMin
        {
            get => m_HAllowExceedBaseRangeMin ? float.NegativeInfinity : m_HBaseRangeMin;
            set => SetRangeBound(ref m_HBaseRangeMin, ref m_HAllowExceedBaseRangeMin, value, 0f);
        }

        public float hRangeMax
        {
            get => m_HAllowExceedBaseRangeMax ? float.PositiveInfinity : m_HBaseRangeMax;
            set => SetRangeBound(ref m_HBaseRangeMax, ref m_HAllowExceedBaseRangeMax, value, 1f);
        }

        public float vRangeMin
        {
            get => m_VAllowExceedBaseRangeMin ? float.NegativeInfinity : m_VBaseRangeMin;
            set => SetRangeBound(ref m_VBaseRangeMin, ref m_VAllowExceedBaseRangeMin, value, 0f);
        }

        public float vRangeMax
        {
            get => m_VAllowExceedBaseRangeMax ? float.PositiveInfinity : m_VBaseRangeMax;
            set => SetRangeBound(ref m_VBaseRangeMax, ref m_VAllowExceedBaseRangeMax, value, 1f);
        }

        static void SetRangeBound(ref float baseBound, ref bool allowExceed, float value, float defaultBound)
        {
            if (float.IsInfinity(value))
            {
                allowExceed = true;
                baseBound = defaultBound;
            }
            else if (!float.IsNaN(value))
            {
                allowExceed = false;
                baseBound = value;
            }
        }

        static float ClampScaleLimit(float value, float fallback)
        {
            if (float.IsNaN(value))
                return fallback;
            return Mathf.Clamp(value, DefaultMinScale, DefaultMaxScale);
        }

        public float minWidth
        {
            get => m_MinWidth;
            set
            {
                if (value > 0f)
                {
                    m_MinWidth = value;
                }
                else
                {
                    Debug.LogWarning("Zoomable area width cannot have a value of or below 0. Reverting back to a default value of 0.05f");
                    m_MinWidth = DefaultMinWidth;
                }
            }
        }

        public float hScaleMin
        {
            get => m_HScaleMin;
            set => m_HScaleMin = ClampScaleLimit(value, DefaultMinScale);
        }

        public float hScaleMax
        {
            get => m_HScaleMax;
            set => m_HScaleMax = ClampScaleLimit(value, DefaultMaxScale);
        }

        public float vScaleMin
        {
            get => m_VScaleMin;
            set => m_VScaleMin = ClampScaleLimit(value, DefaultMinScale);
        }

        public float vScaleMax
        {
            get => m_VScaleMax;
            set => m_VScaleMax = ClampScaleLimit(value, DefaultMaxScale);
        }

        public bool scaleWithWindow { get => m_ScaleWithWindow; set => m_ScaleWithWindow = value; }

        public bool hSlider
        {
            get => m_HSlider;
            set
            {
                Rect current = rect;
                m_HSlider = value;
                rect = current;
            }
        }

        public bool vSlider
        {
            get => m_VSlider;
            set
            {
                Rect current = rect;
                m_VSlider = value;
                rect = current;
            }
        }

        public bool ignoreScrollWheelUntilClicked { get => m_IgnoreScrollWheelUntilClicked; set => m_IgnoreScrollWheelUntilClicked = value; }
        public bool enableMouseInput { get => m_EnableMouseInput; set => m_EnableMouseInput = value; }
        protected bool allowSliderZoomHorizontal => m_EnableSliderZoomHorizontal;
        protected bool allowSliderZoomVertical => m_EnableSliderZoomVertical;
        public bool uniformScale { get => m_UniformScale; set => m_UniformScale = value; }

        public YDirection upDirection
        {
            get => m_UpDirection;
            set
            {
                if (m_UpDirection != value)
                {
                    m_UpDirection = value;
                    m_Scale.y = -m_Scale.y;
                }
            }
        }

        public Vector2 scale => m_Scale;
        public Vector2 translation => m_Translation;

        public float margin
        {
            set => m_MarginLeft = m_MarginRight = m_MarginTop = m_MarginBottom = value;
        }

        public float leftmargin { get => m_MarginLeft; set => m_MarginLeft = value; }
        public float rightmargin { get => m_MarginRight; set => m_MarginRight = value; }
        public float topmargin { get => m_MarginTop; set => m_MarginTop = value; }
        public float bottommargin { get => m_MarginBottom; set => m_MarginBottom = value; }

        // Matches Unity 6000.0.71f1: vSliderWidth/hSliderHeight report sliderWidth (13 when enabled),
        // while minimalGUI collapses only the visual slider thickness reserved inside rect.
        public float vSliderWidth => m_VSlider ? DefaultSliderSize : 0f;
        public float hSliderHeight => m_HSlider ? DefaultSliderSize : 0f;
        float visualVSliderWidth => m_VSlider && !m_MinimalGUI ? DefaultSliderSize : 0f;
        float visualHSliderHeight => m_HSlider && !m_MinimalGUI ? DefaultSliderSize : 0f;

        public Rect drawRect => m_DrawArea;

        internal void SetDrawRectHack(Rect r)
        {
            m_DrawArea = r;
        }

        public Rect rect
        {
            get => new Rect(m_DrawArea.x, m_DrawArea.y, m_DrawArea.width + visualVSliderWidth, m_DrawArea.height + visualHSliderHeight);
            set
            {
                Rect newDrawArea = new Rect(value.x, value.y, value.width - visualVSliderWidth, value.height - visualHSliderHeight);
                if (newDrawArea != m_DrawArea)
                {
                    if (m_ScaleWithWindow)
                    {
                        m_DrawArea = newDrawArea;
                        shownAreaInsideMargins = m_LastShownAreaInsideMargins;
                    }
                    else
                    {
                        m_Translation += new Vector2(
                            (newDrawArea.width - m_DrawArea.width) * 0.5f,
                            (newDrawArea.height - m_DrawArea.height) * 0.5f);
                        m_DrawArea = newDrawArea;
                    }
                }
                EnforceScaleAndRange();
            }
        }

        public Rect shownArea
        {
            get
            {
                if (m_UpDirection == YDirection.Positive)
                {
                    return new Rect(
                        -m_Translation.x / m_Scale.x,
                        -(m_Translation.y - m_DrawArea.height) / m_Scale.y,
                        m_DrawArea.width / m_Scale.x,
                        m_DrawArea.height / -m_Scale.y);
                }
                return new Rect(
                    -m_Translation.x / m_Scale.x,
                    -m_Translation.y / m_Scale.y,
                    m_DrawArea.width / m_Scale.x,
                    m_DrawArea.height / m_Scale.y);
            }
            set
            {
                float clampedWidth = Mathf.Max(value.width, m_MinWidth);
                float clampedHeight = Mathf.Max(value.height, DefaultMinHeight);
                if (m_UpDirection == YDirection.Positive)
                {
                    m_Scale.x = m_DrawArea.width / clampedWidth;
                    m_Scale.y = -m_DrawArea.height / clampedHeight;
                    m_Translation.x = -value.x * m_Scale.x;
                    m_Translation.y = m_DrawArea.height - value.y * m_Scale.y;
                }
                else
                {
                    m_Scale.x = m_DrawArea.width / clampedWidth;
                    m_Scale.y = m_DrawArea.height / clampedHeight;
                    m_Translation.x = -value.x * m_Scale.x;
                    m_Translation.y = -value.y * m_Scale.y;
                }
                EnforceScaleAndRange();
            }
        }

        public Rect shownAreaInsideMargins
        {
            get => GetShownAreaInsideMargins();
            set
            {
                ApplyShownAreaInsideMargins(value, applyHorizontal: true, applyVertical: true);
                EnforceScaleAndRange();
            }
        }

        Rect GetShownAreaInsideMargins()
        {
            float left = m_MarginLeft / m_Scale.x;
            float right = m_MarginRight / m_Scale.x;
            float top = m_MarginTop / m_Scale.y;
            float bottom = m_MarginBottom / m_Scale.y;

            Rect area = shownArea;
            area.x += left;
            area.width -= left + right;
            area.y -= top;
            area.height += top + bottom;
            return area;
        }

        void ApplyShownAreaInsideMargins(Rect value, bool applyHorizontal, bool applyVertical)
        {
            if (applyHorizontal)
            {
                float drawWidth = Mathf.Max(m_DrawArea.width - m_MarginLeft - m_MarginRight, m_MinWidth);
                float clampedWidth = Mathf.Max(value.width, m_MinWidth);
                m_Scale.x = drawWidth / clampedWidth;
                m_Translation.x = m_MarginLeft - value.x * m_Scale.x;
            }
            if (applyVertical)
            {
                float drawHeight = Mathf.Max(m_DrawArea.height - m_MarginTop - m_MarginBottom, DefaultMinHeight);
                float clampedHeight = Mathf.Max(value.height, DefaultMinHeight);
                if (m_UpDirection == YDirection.Positive)
                {
                    m_Scale.y = -drawHeight / clampedHeight;
                    m_Translation.y = m_DrawArea.height - m_MarginTop - value.y * m_Scale.y;
                }
                else
                {
                    m_Scale.y = drawHeight / clampedHeight;
                    m_Translation.y = m_MarginTop - value.y * m_Scale.y;
                }
            }
        }

        public void SetTransform(Vector2 newTranslation, Vector2 newScale)
        {
            m_Scale = newScale;
            m_Translation = newTranslation;
            EnforceScaleAndRange();
        }

        public void SetScaleFocused(Vector2 focalPoint, Vector2 newScale)
        {
            SetScaleFocused(focalPoint, newScale, false, false);
        }

        public void SetScaleFocused(Vector2 focalPoint, Vector2 newScale, bool lockHorizontal, bool lockVertical)
        {
            if (m_UniformScale)
                lockHorizontal = lockVertical = lockHorizontal || lockVertical;

            float minH = Mathf.Max(m_HScaleMin, DefaultMinScale);
            float maxH = Mathf.Max(m_HScaleMax, minH);
            float minV = Mathf.Max(m_VScaleMin, DefaultMinScale);
            float maxV = Mathf.Max(m_VScaleMax, minV);

            Vector2 targetScale = m_Scale;
            if (!lockHorizontal && !float.IsNaN(newScale.x))
                targetScale.x = Mathf.Clamp(newScale.x, minH, maxH);
            if (!lockVertical && !float.IsNaN(newScale.y))
            {
                float absY = Mathf.Clamp(Mathf.Abs(newScale.y), minV, maxV);
                targetScale.y = m_UpDirection == YDirection.Positive ? -absY : absY;
            }

            if (!float.IsNaN(focalPoint.x) && !float.IsNaN(focalPoint.y))
            {
                m_Translation.x += focalPoint.x * (m_Scale.x - targetScale.x);
                m_Translation.y += focalPoint.y * (m_Scale.y - targetScale.y);
            }
            m_Scale = targetScale;
            EnforceScaleAndRange();
        }

        static float FocalPivot(float oldMin, float oldSize, float newMin, float newSize)
        {
            float denom = oldSize - newSize;
            if (Mathf.Abs(denom) > 1e-6f)
            {
                float t = (newMin - oldMin) / denom;
                if (!float.IsNaN(t) && !float.IsInfinity(t))
                    return Mathf.Clamp01(t);
            }
            return 0.5f;
        }

        public void EnforceScaleAndRange()
        {
            float minH = Mathf.Max(m_HScaleMin, DefaultMinScale);
            float maxH = Mathf.Max(m_HScaleMax, minH);
            float minV = Mathf.Max(m_VScaleMin, DefaultMinScale);
            float maxV = Mathf.Max(m_VScaleMax, minV);

            Rect oldArea = m_LastShownAreaInsideMargins;
            bool wasFiniteScale = !float.IsNaN(m_Scale.x) && !float.IsInfinity(m_Scale.x) && Mathf.Abs(m_Scale.x) > 0f
                && !float.IsNaN(m_Scale.y) && !float.IsInfinity(m_Scale.y) && Mathf.Abs(m_Scale.y) > 0f;
            Rect currentArea = wasFiniteScale ? GetShownAreaInsideMargins() : oldArea;

            float clampedX = float.IsNaN(m_Scale.x) || float.IsInfinity(m_Scale.x)
                ? minH
                : Mathf.Clamp(m_Scale.x, minH, maxH);
            float clampedY;
            if (float.IsNaN(m_Scale.y) || float.IsInfinity(m_Scale.y))
            {
                clampedY = m_UpDirection == YDirection.Positive ? -minV : minV;
            }
            else if (m_UpDirection == YDirection.Positive)
            {
                clampedY = Mathf.Clamp(m_Scale.y, -maxV, -minV);
            }
            else
            {
                clampedY = Mathf.Clamp(m_Scale.y, minV, maxV);
            }

            if (wasFiniteScale)
            {
                if (clampedX != m_Scale.x)
                {
                    float pivotX = FocalPivot(oldArea.x, oldArea.width, currentArea.x, currentArea.width);
                    float focalX = Mathf.Lerp(currentArea.xMin, currentArea.xMax, pivotX);
                    m_Translation.x += focalX * (m_Scale.x - clampedX);
                }
                if (clampedY != m_Scale.y)
                {
                    float pivotY = FocalPivot(oldArea.y, oldArea.height, currentArea.y, currentArea.height);
                    float focalY = Mathf.Lerp(currentArea.yMin, currentArea.yMax, pivotY);
                    m_Translation.y += focalY * (m_Scale.y - clampedY);
                }
            }
            m_Scale.x = clampedX;
            m_Scale.y = clampedY;

            if (float.IsNaN(m_Translation.x) || float.IsInfinity(m_Translation.x))
                m_Translation.x = 0f;
            if (float.IsNaN(m_Translation.y) || float.IsInfinity(m_Translation.y))
                m_Translation.y = 0f;

            Rect area = GetShownAreaInsideMargins();
            bool adjustH = false;
            bool adjustV = false;

            float hMinBound = m_HBaseRangeMin;
            float hMaxBound = m_HBaseRangeMax;
            if (!m_HAllowExceedBaseRangeMin && !m_HAllowExceedBaseRangeMax && hMaxBound < hMinBound)
                (hMinBound, hMaxBound) = (hMaxBound, hMinBound);

            if (!m_HAllowExceedBaseRangeMin && !m_HAllowExceedBaseRangeMax)
            {
                float span = Mathf.Max(hMaxBound - hMinBound, m_MinWidth);
                if (area.width > span)
                {
                    area.width = span;
                    adjustH = true;
                }
            }
            if (!m_HAllowExceedBaseRangeMin && area.xMin < hMinBound)
            {
                area.x = hMinBound;
                adjustH = true;
            }
            if (!m_HAllowExceedBaseRangeMax && area.xMax > hMaxBound)
            {
                area.x = hMaxBound - area.width;
                if (!m_HAllowExceedBaseRangeMin && area.x < hMinBound)
                    area.x = hMinBound;
                adjustH = true;
            }

            float vMinBound = m_VBaseRangeMin;
            float vMaxBound = m_VBaseRangeMax;
            if (!m_VAllowExceedBaseRangeMin && !m_VAllowExceedBaseRangeMax && vMaxBound < vMinBound)
                (vMinBound, vMaxBound) = (vMaxBound, vMinBound);

            if (!m_VAllowExceedBaseRangeMin && !m_VAllowExceedBaseRangeMax)
            {
                float span = Mathf.Max(vMaxBound - vMinBound, DefaultMinHeight);
                if (area.height > span)
                {
                    area.height = span;
                    adjustV = true;
                }
            }
            if (!m_VAllowExceedBaseRangeMin && area.yMin < vMinBound)
            {
                area.y = vMinBound;
                adjustV = true;
            }
            if (!m_VAllowExceedBaseRangeMax && area.yMax > vMaxBound)
            {
                area.y = vMaxBound - area.height;
                if (!m_VAllowExceedBaseRangeMin && area.y < vMinBound)
                    area.y = vMinBound;
                adjustV = true;
            }

            if (adjustH || adjustV)
            {
                ApplyShownAreaInsideMargins(area, adjustH, adjustV);
                if (adjustH)
                    m_Scale.x = Mathf.Clamp(m_Scale.x, minH, maxH);
                if (adjustV)
                    m_Scale.y = m_UpDirection == YDirection.Positive
                        ? Mathf.Clamp(m_Scale.y, -maxV, -minV)
                        : Mathf.Clamp(m_Scale.y, minV, maxV);
            }

            m_LastShownAreaInsideMargins = GetShownAreaInsideMargins();
        }
    }
}
