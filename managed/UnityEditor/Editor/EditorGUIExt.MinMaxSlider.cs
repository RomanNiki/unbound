using UnityEngine;

namespace UnityEditor
{
    /// <summary>
    /// Extended IMGUI range-slider and rectangle helpers matching Unity 6000.0.71f1
    /// (<c>tests/projects/editorfoldoutfields</c>, <c>tests/projects/editorguihelpers</c>).
    /// </summary>
    internal partial class EditorGUIExt
    {
        enum ActivePart
        {
            None = -1,
            ThumbBody = 0,
            MinEdge = 1,
            MaxEdge = 2,
        }

        sealed class SliderDragContext
        {
            public float StartMouseAxis;
            public float StartValue;
            public float StartSize;
            public float Scale;
            public float CapturedStartLimit;
            public float CapturedEndLimit;
            public ActivePart Part = ActivePart.None;
        }

        readonly struct SliderLayout
        {
            public readonly float Scale;
            public readonly float PointerAxis;
            public readonly Rect ThumbRect;
            public readonly Rect MinHandleRect;
            public readonly Rect MaxHandleRect;

            public SliderLayout(
                float scale,
                float pointerAxis,
                Rect thumbRect,
                Rect minHandleRect,
                Rect maxHandleRect)
            {
                Scale = scale;
                PointerAxis = pointerAxis;
                ThumbRect = thumbRect;
                MinHandleRect = minHandleRect;
                MaxHandleRect = maxHandleRect;
            }
        }

        static SliderDragContext s_ActiveDrag;
        internal static int s_MinMaxSliderHash = "MinMaxSlider".GetHashCode();

        public static void MinMaxSlider(
            Rect position,
            ref float value,
            ref float size,
            float visualStart,
            float visualEnd,
            float startLimit,
            float endLimit,
            GUIStyle slider,
            GUIStyle thumb,
            bool horiz)
        {
            int controlId = GUIUtility.GetControlID(s_MinMaxSliderHash, FocusType.Passive);
            DoMinMaxSlider(position, controlId, ref value, ref size, visualStart, visualEnd, startLimit, endLimit, slider, thumb, horiz);
        }

        /// <summary>Builds a normalized non-negative rectangle from two corner points,
        /// matching Unity 6000.0.71f1 (<c>tests/projects/editorguihelpers</c>).</summary>
        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorGuiHelpersFamily)]
        internal static Rect FromToRect(Vector2 start, Vector2 end)
        {
            if (!Unbound.Runtime.Compat.EditorGuiHelpersMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.EditorGUIExt.FromToRect");
                return default;
            }

            float xMin = Mathf.Min(start.x, end.x);
            float yMin = Mathf.Min(start.y, end.y);
            float xMax = Mathf.Max(start.x, end.x);
            float yMax = Mathf.Max(start.y, end.y);
            return new Rect(xMin, yMin, xMax - xMin, yMax - yMin);
        }

        static float ComputeMinimumThumbSpan(bool horizontal, GUIStyle thumbStyle)
        {
            if (horizontal)
                return thumbStyle.fixedWidth != 0f ? thumbStyle.fixedWidth : thumbStyle.padding.horizontal;
            return thumbStyle.fixedHeight != 0f ? thumbStyle.fixedHeight : thumbStyle.padding.vertical;
        }

        static SliderLayout BuildLayout(
            Rect trackRect,
            GUIStyle trackStyle,
            GUIStyle thumbStyle,
            bool horizontal,
            float clampedStart,
            float clampedSpan,
            float visualMin,
            float visualMax,
            Vector2 pointer)
        {
            Rect innerRect = thumbStyle.margin.Remove(trackStyle.padding.Remove(trackRect));
            float baseThumbSpan = ComputeMinimumThumbSpan(horizontal, thumbStyle);
            float range = visualMax - visualMin;

            if (horizontal)
            {
                float scale = (trackRect.width - trackStyle.padding.horizontal - baseThumbSpan) / range;
                float thumbHeight = thumbStyle.fixedHeight != 0f ? thumbStyle.fixedHeight : innerRect.height;
                Rect thumbRect = new Rect(
                    (clampedStart - visualMin) * scale + innerRect.x,
                    innerRect.y,
                    clampedSpan * scale + baseThumbSpan,
                    thumbHeight);
                Rect leftHandle = new Rect(thumbRect.x, thumbRect.y, thumbStyle.padding.left, thumbRect.height);
                Rect rightHandle = new Rect(thumbRect.xMax - thumbStyle.padding.right, thumbRect.y, thumbStyle.padding.right, thumbRect.height);
                return new SliderLayout(scale, pointer.x - trackRect.x, thumbRect, leftHandle, rightHandle);
            }
            else
            {
                float scale = (trackRect.height - trackStyle.padding.vertical - baseThumbSpan) / range;
                float thumbWidth = thumbStyle.fixedWidth != 0f ? thumbStyle.fixedWidth : innerRect.width;
                Rect thumbRect = new Rect(
                    innerRect.x,
                    (clampedStart - visualMin) * scale + innerRect.y,
                    thumbWidth,
                    clampedSpan * scale + baseThumbSpan);
                Rect topHandle = new Rect(thumbRect.x, thumbRect.y, thumbRect.width, thumbStyle.padding.top);
                Rect bottomHandle = new Rect(thumbRect.x, thumbRect.yMax - thumbStyle.padding.bottom, thumbRect.width, thumbStyle.padding.bottom);
                return new SliderLayout(scale, pointer.y - trackRect.y, thumbRect, topHandle, bottomHandle);
            }
        }

        static void ApplyDragDelta(
            SliderDragContext drag,
            float pointerAxis,
            float boundMin,
            float boundMax,
            ref float value,
            ref float size)
        {
            float delta = (pointerAxis - drag.StartMouseAxis) / drag.Scale;
            switch (drag.Part)
            {
                case ActivePart.ThumbBody:
                    value = Mathf.Clamp(drag.StartValue + delta, boundMin, boundMax - size);
                    break;
                case ActivePart.MinEdge:
                    value = drag.StartValue + delta;
                    size = drag.StartSize - delta;
                    if (value < boundMin)
                    {
                        size -= boundMin - value;
                        value = boundMin;
                    }
                    if (size < 0f)
                    {
                        value += size;
                        size = 0f;
                    }
                    break;
                case ActivePart.MaxEdge:
                    size = drag.StartSize + delta;
                    if (value + size > boundMax)
                        size = boundMax - value;
                    if (size < 0f)
                        size = 0f;
                    break;
            }
        }

        internal static void DoMinMaxSlider(
            Rect position,
            int id,
            ref float value,
            ref float size,
            float visualStart,
            float visualEnd,
            float startLimit,
            float endLimit,
            GUIStyle slider,
            GUIStyle thumb,
            bool horiz)
        {
            Event evt = Event.current;
            if (slider == null || thumb == null)
                return;

            float visualMin = Mathf.Min(visualStart, visualEnd);
            float visualMax = Mathf.Max(visualStart, visualEnd);
            float boundMin = Mathf.Min(startLimit, endLimit);
            float boundMax = Mathf.Max(startLimit, endLimit);

            SliderDragContext drag = s_ActiveDrag;
            if (GUIUtility.hotControl == id && drag != null)
            {
                visualMin = boundMin = drag.CapturedStartLimit;
                visualMax = boundMax = drag.CapturedEndLimit;
            }

            float clampedStart = Mathf.Clamp(value, visualMin, visualMax);
            float clampedSpan = Mathf.Clamp(value + size, visualMin, visualMax) - clampedStart;

            SliderLayout layout = BuildLayout(
                position,
                slider,
                thumb,
                horiz,
                clampedStart,
                clampedSpan,
                visualMin,
                visualMax,
                evt.mousePosition);

            switch (evt.GetTypeForControl(id))
            {
                case EventType.MouseDown:
                    if (evt.button != 0 || !position.Contains(evt.mousePosition) || visualMin == visualMax)
                        return;

                    drag ??= s_ActiveDrag = new SliderDragContext();
                    // Snapshot limits on hot-control capture so mid-drag range changes stay stable.
                    drag.CapturedStartLimit = startLimit;
                    drag.CapturedEndLimit = endLimit;

                    if (layout.ThumbRect.Contains(evt.mousePosition))
                    {
                        drag.StartMouseAxis = layout.PointerAxis;
                        drag.StartValue = value;
                        drag.StartSize = size;
                        drag.Scale = layout.Scale;
                        if (layout.MinHandleRect.Contains(evt.mousePosition))
                            drag.Part = ActivePart.MinEdge;
                        else if (layout.MaxHandleRect.Contains(evt.mousePosition))
                            drag.Part = ActivePart.MaxEdge;
                        else
                            drag.Part = ActivePart.ThumbBody;

                        GUIUtility.hotControl = id;
                        evt.Use();
                        return;
                    }

                    if (slider == GUIStyle.none)
                        return;

                    float thumbAxisLength = horiz ? layout.ThumbRect.width : layout.ThumbRect.height;
                    value = (layout.PointerAxis - thumbAxisLength * 0.5f) / layout.Scale + visualMin - size * 0.5f;
                    drag.StartMouseAxis = layout.PointerAxis;
                    drag.StartValue = value;
                    drag.StartSize = size;
                    drag.Scale = layout.Scale;
                    drag.Part = ActivePart.ThumbBody;

                    GUI.changed = true;
                    GUIUtility.hotControl = id;
                    value = Mathf.Clamp(value, boundMin, boundMax - size);
                    evt.Use();
                    return;

                case EventType.MouseDrag:
                    if (GUIUtility.hotControl != id || drag == null)
                        return;

                    ApplyDragDelta(drag, layout.PointerAxis, boundMin, boundMax, ref value, ref size);
                    GUI.changed = true;
                    evt.Use();
                    break;

                case EventType.MouseUp:
                    if (GUIUtility.hotControl == id)
                    {
                        evt.Use();
                        GUIUtility.hotControl = 0;
                    }
                    break;

                case EventType.Repaint:
                    slider.Draw(position, GUIContent.none, id);
                    thumb.Draw(layout.ThumbRect, GUIContent.none, id);

                    MouseCursor resizeCursor = horiz ? MouseCursor.ResizeHorizontal : MouseCursor.ResizeVertical;
                    int minCursorId = drag != null && drag.Part == ActivePart.MinEdge ? id : -1;
                    int maxCursorId = drag != null && drag.Part == ActivePart.MaxEdge ? id : -1;
                    EditorGUIUtility.AddCursorRect(layout.MinHandleRect, resizeCursor, minCursorId);
                    EditorGUIUtility.AddCursorRect(layout.MaxHandleRect, resizeCursor, maxCursorId);
                    break;
            }
        }
    }
}
