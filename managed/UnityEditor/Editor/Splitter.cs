using System;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Serialization;

namespace UnityEditor
{
    /// <summary>
    /// Resizable pane split state and layout group for Editor IMGUI views, matching Unity 6000.0.71f1
    /// (tests/projects/editorguihelpers splitter/*).
    /// </summary>
    [Serializable]
    internal partial class SplitterState : ISerializationCallbackReceiver
    {
        const int defaultSplitSize = 6;
        const float kDefaultMinSize = 16f;

        public int ID;
        public float splitterInitialOffset;
        public int currentActiveSplitter = -1;

        public float[] realSizes;
        public float[] relativeSizes;

        public float[] minSizes;
        public float[] maxSizes;

        public float lastTotalSize;
        public float splitSize;
        public float xOffset;

        [SerializeField]
        int m_Version;

#pragma warning disable CS0649
        [SerializeField, FormerlySerializedAs("realSizes")]
        int[] oldRealSizes;

        [SerializeField, FormerlySerializedAs("minSizes")]
        int[] oldMinSizes;

        [SerializeField, FormerlySerializedAs("maxSizes")]
        int[] oldMaxSizes;

        [SerializeField, FormerlySerializedAs("splitSize")]
        int oldSplitSize;
#pragma warning restore CS0649

        static bool Measured(string member)
        {
            if (Compat.EditorGuiHelpersMeasured) return true;
            Stubs.NotImplemented("UnityEditor.SplitterState." + member);
            return false;
        }

        static readonly Converter<int, float> s_ConverterDelegate = CastIntToFloat;
        static float CastIntToFloat(int input) => input;

        public SplitterState(params float[] relativeSizes)
        {
            if (!Measured("ctor")) return;
            InitFromRelative(relativeSizes, null, null, 0);
        }

        public SplitterState(int[] realSizes, int[] minSizes, int[] maxSizes)
        {
            if (!Measured("ctor")) return;
            InitFromAbsolute(
                Array.ConvertAll(realSizes, s_ConverterDelegate),
                minSizes == null ? null : Array.ConvertAll(minSizes, s_ConverterDelegate),
                maxSizes == null ? null : Array.ConvertAll(maxSizes, s_ConverterDelegate));
        }

        public SplitterState(float[] relativeSizes, int[] minSizes, int[] maxSizes)
        {
            if (!Measured("ctor")) return;
            InitFromRelative(
                relativeSizes,
                minSizes == null ? null : Array.ConvertAll(minSizes, s_ConverterDelegate),
                maxSizes == null ? null : Array.ConvertAll(maxSizes, s_ConverterDelegate),
                0);
        }

        public SplitterState(float[] relativeSizes, int[] minSizes, int[] maxSizes, int splitSize)
        {
            if (!Measured("ctor")) return;
            InitFromRelative(
                relativeSizes,
                minSizes == null ? null : Array.ConvertAll(minSizes, s_ConverterDelegate),
                maxSizes == null ? null : Array.ConvertAll(maxSizes, s_ConverterDelegate),
                splitSize);
        }

        SplitterState(bool _) { }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static SplitterState FromAbsolute(float[] realSizes, float[] minSizes, float[] maxSizes)
        {
            if (!Measured(nameof(FromAbsolute))) return default;
            var state = new SplitterState(false);
            state.InitFromAbsolute(realSizes, minSizes, maxSizes);
            return state;
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static SplitterState FromRelative(params float[] relativeSizes)
        {
            if (!Measured(nameof(FromRelative))) return default;
            var state = new SplitterState(false);
            state.InitFromRelative(relativeSizes, null, null, 0);
            return state;
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static SplitterState FromRelative(float[] relativeSizes, float[] minSizes, float[] maxSizes)
        {
            if (!Measured(nameof(FromRelative))) return default;
            var state = new SplitterState(false);
            state.InitFromRelative(relativeSizes, minSizes, maxSizes, 0);
            return state;
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static SplitterState FromRelative(float[] relativeSizes, float[] minSizes, float[] maxSizes, int splitSize)
        {
            if (!Measured(nameof(FromRelative))) return default;
            var state = new SplitterState(false);
            state.InitFromRelative(relativeSizes, minSizes, maxSizes, splitSize);
            return state;
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public bool IsValid()
        {
            if (!Measured(nameof(IsValid))) return default;
            return realSizes != null && minSizes != null && maxSizes != null && relativeSizes != null &&
                realSizes.Length > 0 && minSizes.Length > 0 && maxSizes.Length > 0 && relativeSizes.Length > 0 &&
                realSizes.Length == minSizes.Length && minSizes.Length == maxSizes.Length && maxSizes.Length == relativeSizes.Length;
        }

        void InitFromAbsolute(float[] realSizes, float[] minSizes, float[] maxSizes)
        {
            this.realSizes = realSizes;
            this.minSizes = minSizes ?? new float[realSizes.Length];
            this.maxSizes = maxSizes ?? new float[realSizes.Length];
            relativeSizes = new float[realSizes.Length];
            splitSize = splitSize == 0 ? defaultSplitSize : splitSize;
            RealToRelativeSizesCore();
        }

        void InitFromRelative(float[] relativeSizes, float[] minSizes, float[] maxSizes, int splitSize)
        {
            this.relativeSizes = relativeSizes;
            this.minSizes = minSizes ?? new float[relativeSizes.Length];
            this.maxSizes = maxSizes ?? new float[relativeSizes.Length];
            realSizes = new float[relativeSizes.Length];
            this.splitSize = splitSize == 0 ? defaultSplitSize : splitSize;
            NormalizeRelativeSizesCore();
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public void NormalizeRelativeSizes()
        {
            if (!Measured(nameof(NormalizeRelativeSizes))) return;
            NormalizeRelativeSizesCore();
        }

        void NormalizeRelativeSizesCore()
        {
            float check = 1.0f;
            float total = 0f;
            for (int k = 0; k < relativeSizes.Length; k++)
                total += relativeSizes[k];

            for (int k = 0; k < relativeSizes.Length; k++)
            {
                relativeSizes[k] /= total;
                check -= relativeSizes[k];
            }

            relativeSizes[relativeSizes.Length - 1] += check;
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public void RealToRelativeSizes()
        {
            if (!Measured(nameof(RealToRelativeSizes))) return;
            RealToRelativeSizesCore();
        }

        void RealToRelativeSizesCore()
        {
            if (relativeSizes.Length == 0)
                return;

            float check = 1.0f;
            float total = 0f;
            for (int k = 0; k < realSizes.Length; k++)
                total += realSizes[k];

            if (total > 0.001f)
            {
                for (int k = 0; k < realSizes.Length; k++)
                {
                    relativeSizes[k] = realSizes[k] / total;
                    check -= relativeSizes[k];
                }
                relativeSizes[relativeSizes.Length - 1] += check;
            }
            else
            {
                float relativeSize = 1f / relativeSizes.Length;
                for (int k = 0; k < relativeSizes.Length; k++)
                    relativeSizes[k] = relativeSize;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public void RelativeToRealSizes(float totalSpace)
        {
            if (!Measured(nameof(RelativeToRealSizes))) return;
            float spaceToShare = totalSpace;

            for (int k = 0; k < relativeSizes.Length; k++)
            {
                realSizes[k] = GUIUtility.RoundToPixelGrid(relativeSizes[k] * totalSpace);
                if (realSizes[k] < minSizes[k])
                    realSizes[k] = minSizes[k];
                spaceToShare -= realSizes[k];
            }

            if (spaceToShare < 0)
            {
                for (int k = 0; k < relativeSizes.Length; k++)
                {
                    if (realSizes[k] > minSizes[k])
                    {
                        float spaceInThisOne = realSizes[k] - minSizes[k];
                        float spaceToTake = -spaceToShare < spaceInThisOne ? -spaceToShare : spaceInThisOne;
                        spaceToShare += spaceToTake;
                        realSizes[k] -= spaceToTake;
                        if (spaceToShare >= 0)
                            break;
                    }
                }
            }

            int last = realSizes.Length - 1;
            if (last >= 0)
            {
                realSizes[last] += spaceToShare;
                if (realSizes[last] < minSizes[last])
                    realSizes[last] = minSizes[last];
            }
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public void DoSplitter(int i1, int i2, float diff)
        {
            if (!Measured(nameof(DoSplitter))) return;
            DoSplitterCore(i1, i2, diff);
        }

        void DoSplitterCore(int i1, int i2, float diff)
        {
            float h1 = realSizes[i1];
            float h2 = realSizes[i2];
            float m1 = minSizes[i1];
            float m2 = minSizes[i2];
            float x1 = maxSizes[i1];
            float x2 = maxSizes[i2];

            bool diffed = false;
            if (m1 == 0) m1 = kDefaultMinSize;
            if (m2 == 0) m2 = kDefaultMinSize;

            if (h1 + diff < m1)
            {
                diff -= m1 - h1;
                realSizes[i2] += realSizes[i1] - m1;
                realSizes[i1] = m1;

                if (realSizes[i2] < m2)
                {
                    if (i2 != realSizes.Length - 1)
                        DoSplitterCore(i2, i2 + 1, diff);
                    else
                        realSizes[i2] = m2;
                }

                if (i1 != 0)
                    DoSplitterCore(i1 - 1, i2, diff);
                else
                    splitterInitialOffset -= diff;

                diffed = true;
            }
            else if (h2 - diff < m2)
            {
                diff -= h2 - m2;
                realSizes[i1] += realSizes[i2] - m2;
                realSizes[i2] = m2;

                if (realSizes[i1] < m1)
                {
                    if (i1 != 0)
                        DoSplitterCore(i1 - 1, i2, diff);
                    else
                        realSizes[i1] = m1;
                }

                if (i2 != realSizes.Length - 1)
                    DoSplitterCore(i1, i2 + 1, diff);
                else
                    splitterInitialOffset -= diff;

                diffed = true;
            }

            if (!diffed)
            {
                if (x1 != 0 && h1 + diff > x1)
                {
                    diff -= realSizes[i1] - x1;
                    realSizes[i2] += realSizes[i1] - x1;
                    realSizes[i1] = x1;

                    if (i1 != 0)
                        DoSplitterCore(i1 - 1, i2, diff);
                    else
                        splitterInitialOffset -= diff;

                    diffed = true;
                }
                else if (x2 != 0 && h2 - diff > x2)
                {
                    diff -= h2 - x2;
                    realSizes[i1] += realSizes[i2] - x2;
                    realSizes[i2] = x2;

                    if (i2 != realSizes.Length - 1)
                        DoSplitterCore(i1, i2 + 1, diff);
                    else
                        splitterInitialOffset -= diff;

                    diffed = true;
                }
            }

            if (!diffed)
            {
                realSizes[i1] += diff;
                realSizes[i2] -= diff;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public void OnBeforeSerialize()
        {
            if (!Measured(nameof(OnBeforeSerialize))) return;
            m_Version = 1;
        }

        static void ConvertOldArray(int[] oldArray, ref float[] newArray)
        {
            if ((newArray == null || newArray.Length == 0) && oldArray != null && oldArray.Length > 0)
                newArray = Array.ConvertAll(oldArray, s_ConverterDelegate);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public void OnAfterDeserialize()
        {
            if (!Measured(nameof(OnAfterDeserialize))) return;
            if (m_Version == 0)
            {
                ConvertOldArray(oldMaxSizes, ref maxSizes);
                ConvertOldArray(oldMinSizes, ref minSizes);
                ConvertOldArray(oldRealSizes, ref realSizes);
                splitSize = oldSplitSize;
            }
            m_Version = 1;
        }
    }

    internal partial class SplitterGUILayout
    {
        static readonly int s_SplitterHash = "Splitter".GetHashCode();

        static bool Measured(string member)
        {
            if (Compat.EditorGuiHelpersMeasured) return true;
            Stubs.NotImplemented("UnityEditor.SplitterGUILayout." + member);
            return false;
        }

        public SplitterGUILayout() { }

        internal partial class GUISplitterGroup : GUILayoutGroup
        {
            public SplitterState state;

            public GUISplitterGroup() { }

            [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
            public override void SetHorizontal(float x, float width)
            {
                if (!Compat.EditorGuiHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SplitterGUILayout.GUISplitterGroup.SetHorizontal");
                    return;
                }
                if (!isVertical)
                {
                    state.xOffset = x;
                    float alignedWidth = GUIUtility.RoundToPixelGrid(width);
                    if (alignedWidth != state.lastTotalSize)
                    {
                        state.RelativeToRealSizes(alignedWidth);
                        state.lastTotalSize = alignedWidth;
                        for (int k = 0; k < state.realSizes.Length - 1; k++)
                            state.DoSplitter(k, k + 1, 0);
                    }

                    int idx = 0;
                    foreach (GUILayoutEntry i in entries)
                    {
                        float thisSize = state.realSizes[idx++];
                        i.SetHorizontal(GUIUtility.RoundToPixelGrid(x), GUIUtility.RoundToPixelGrid(thisSize));
                        x += thisSize + spacing;
                    }
                }
                else
                {
                    base.SetHorizontal(x, width);
                }
            }

            [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
            public override void SetVertical(float y, float height)
            {
                if (!Compat.EditorGuiHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.SplitterGUILayout.GUISplitterGroup.SetVertical");
                    return;
                }
                rect.y = y;
                rect.height = height;
                RectOffset padding = style.padding;

                if (isVertical)
                {
                    if (style != GUIStyle.none)
                    {
                        float topMar = padding.top, bottomMar = padding.bottom;
                        if (entries.Count != 0)
                        {
                            topMar = Mathf.Max(topMar, entries[0].marginTop);
                            bottomMar = Mathf.Max(bottomMar, entries[entries.Count - 1].marginBottom);
                        }
                        y += topMar;
                        height -= bottomMar + topMar;
                    }

                    float alignedHeight = GUIUtility.RoundToPixelGrid(height);
                    if (alignedHeight != state.lastTotalSize)
                    {
                        state.RelativeToRealSizes(alignedHeight);
                        state.lastTotalSize = alignedHeight;
                        for (int k = 0; k < state.realSizes.Length - 1; k++)
                            state.DoSplitter(k, k + 1, 0);
                    }

                    int idx = 0;
                    foreach (GUILayoutEntry i in entries)
                    {
                        float thisSize = state.realSizes[idx++];
                        i.SetVertical(GUIUtility.RoundToPixelGrid(y), GUIUtility.RoundToPixelGrid(thisSize));
                        y += thisSize + spacing;
                    }
                }
                else
                {
                    if (style != GUIStyle.none)
                    {
                        foreach (GUILayoutEntry i in entries)
                        {
                            float topMar = Mathf.Max(i.marginTop, padding.top);
                            float thisY = y + topMar;
                            float thisHeight = height - Mathf.Max(i.marginBottom, padding.bottom) - topMar;
                            i.SetVertical(thisY, i.stretchHeight != 0 ? thisHeight : Mathf.Clamp(thisHeight, i.minHeight, i.maxHeight));
                        }
                    }
                    else
                    {
                        float thisY = y - marginTop;
                        float thisHeight = height + marginVertical;
                        foreach (GUILayoutEntry i in entries)
                        {
                            i.SetVertical(thisY + i.marginTop,
                                i.stretchHeight != 0
                                    ? thisHeight - i.marginVertical
                                    : Mathf.Clamp(thisHeight - i.marginVertical, i.minHeight, i.maxHeight));
                        }
                    }
                }
            }
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static void BeginSplit(SplitterState state, GUIStyle style, bool vertical, params GUILayoutOption[] options)
        {
            if (!Measured(nameof(BeginSplit))) return;
            var g = (GUISplitterGroup)GUILayoutUtility.BeginLayoutGroup(style, null, typeof(GUISplitterGroup));
            state.ID = GUIUtility.GetControlID(s_SplitterHash, FocusType.Passive);

            switch (Event.current.GetTypeForControl(state.ID))
            {
                case EventType.Layout:
                    g.state = state;
                    g.resetCoords = false;
                    g.isVertical = vertical;
                    g.ApplyOptions(options);
                    break;
                case EventType.MouseDown:
                    if (Event.current.button == 0 && Event.current.clickCount == 1)
                    {
                        float cursor = GUIUtility.RoundToPixelGrid(g.isVertical ? g.rect.y : g.rect.x);
                        float pos = GUIUtility.RoundToPixelGrid(g.isVertical ? Event.current.mousePosition.y : Event.current.mousePosition.x);

                        for (int i = 0; i < state.relativeSizes.Length - 1; i++)
                        {
                            Rect splitterRect = g.isVertical
                                ? new Rect(state.xOffset + g.rect.x, cursor + state.realSizes[i] - state.splitSize / 2, g.rect.width, state.splitSize)
                                : new Rect(state.xOffset + cursor + state.realSizes[i] - state.splitSize / 2, g.rect.y, state.splitSize, g.rect.height);

                            if (GUIUtility.HitTest(splitterRect, Event.current))
                            {
                                state.splitterInitialOffset = pos;
                                state.currentActiveSplitter = i;
                                GUIUtility.hotControl = state.ID;
                                Event.current.Use();
                                break;
                            }

                            cursor = GUIUtility.RoundToPixelGrid(cursor + state.realSizes[i]);
                        }
                    }
                    break;
                case EventType.MouseDrag:
                    if (GUIUtility.hotControl == state.ID && state.currentActiveSplitter >= 0)
                    {
                        float pos = g.isVertical ? Event.current.mousePosition.y : Event.current.mousePosition.x;
                        float diff = pos - state.splitterInitialOffset;
                        if (diff != 0)
                        {
                            state.splitterInitialOffset = pos;
                            state.DoSplitter(state.currentActiveSplitter, state.currentActiveSplitter + 1, diff);
                        }
                        Event.current.Use();
                    }
                    break;
                case EventType.MouseUp:
                    if (GUIUtility.hotControl == state.ID)
                    {
                        GUIUtility.hotControl = 0;
                        state.currentActiveSplitter = -1;
                        state.RealToRelativeSizes();
                        Event.current.Use();
                    }
                    break;
                case EventType.Repaint:
                    {
                        float cursor = GUIUtility.RoundToPixelGrid(g.isVertical ? g.rect.y : g.rect.x);
                        for (int i = 0; i < state.relativeSizes.Length - 1; i++)
                        {
                            Rect splitterRect = g.isVertical
                                ? new Rect(state.xOffset + g.rect.x, cursor + state.realSizes[i] - state.splitSize / 2, g.rect.width, state.splitSize)
                                : new Rect(state.xOffset + cursor + state.realSizes[i] - state.splitSize / 2, g.rect.y, state.splitSize, g.rect.height);

                            EditorGUIUtility.AddCursorRect(splitterRect, g.isVertical ? MouseCursor.ResizeVertical : MouseCursor.SplitResizeLeftRight, state.ID);
                            cursor += state.realSizes[i];
                        }
                    }
                    break;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static void BeginHorizontalSplit(SplitterState state, params GUILayoutOption[] options)
        {
            if (!Measured(nameof(BeginHorizontalSplit))) return;
            BeginSplit(state, GUIStyle.none, false, options);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static void BeginVerticalSplit(SplitterState state, params GUILayoutOption[] options)
        {
            if (!Measured(nameof(BeginVerticalSplit))) return;
            BeginSplit(state, GUIStyle.none, true, options);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static void BeginHorizontalSplit(SplitterState state, GUIStyle style, params GUILayoutOption[] options)
        {
            if (!Measured(nameof(BeginHorizontalSplit))) return;
            BeginSplit(state, style, false, options);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static void BeginVerticalSplit(SplitterState state, GUIStyle style, params GUILayoutOption[] options)
        {
            if (!Measured(nameof(BeginVerticalSplit))) return;
            BeginSplit(state, style, true, options);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static void EndVerticalSplit()
        {
            if (!Measured(nameof(EndVerticalSplit))) return;
            GUILayoutUtility.EndLayoutGroup();
        }

        [Unbound.ImplementedIn(Compat.EditorGuiHelpersFamily)]
        public static void EndHorizontalSplit()
        {
            if (!Measured(nameof(EndHorizontalSplit))) return;
            GUILayoutUtility.EndLayoutGroup();
        }
    }
}
