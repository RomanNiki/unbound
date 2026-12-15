using System;
using Unbound.Runtime;

namespace UnityEngine
{
    /// <summary>
    /// A Transform with a rectangle placed relative to its parent's: the anchors pick a region of the
    /// parent rect, sizeDelta grows it, anchoredPosition places the pivot relative to the anchor
    /// reference point. These are the state; the local position follows from them and the parent.
    /// </summary>
    [NativeClass("RectTransform")]
    public sealed partial class RectTransform : Transform
    {
        public delegate void ReapplyDrivenProperties(RectTransform driven);

        public static event ReapplyDrivenProperties reapplyDrivenProperties;

        internal Vector2 m_AnchorMin = new Vector2(0.5f, 0.5f);
        internal Vector2 m_AnchorMax = new Vector2(0.5f, 0.5f);
        internal Vector2 m_AnchoredPosition;
        internal Vector2 m_SizeDelta = new Vector2(100f, 100f);
        internal Vector2 m_Pivot = new Vector2(0.5f, 0.5f);
        Rect m_LastRect;
        bool m_HasLastRect;
        bool m_SendChildDimensionsChange;

        /// <summary>Set by a component that controls this rect (a root Canvas, a layout group).</summary>
        internal Object m_DrivenBy;
        internal DrivenTransformProperties m_DrivenProperties;

        public RectTransform() { }

        public Rect rect
        {
            get
            {
                MainThreadCheck.Check("get_rect");
                var anchorSpan = m_AnchorMax - m_AnchorMin;
                var size = (anchorSpan.x == 0f && anchorSpan.y == 0f)
                    ? m_SizeDelta
                    : ParentSize() * anchorSpan + m_SizeDelta;
                return new Rect(-m_Pivot.x * size.x, -m_Pivot.y * size.y, size.x, size.y);
            }
        }

        public bool sendChildDimensionsChange
        {
            get { MainThreadCheck.Check("get_sendChildDimensionsChange"); return m_SendChildDimensionsChange; }
            set { MainThreadCheck.Check("set_sendChildDimensionsChange"); m_SendChildDimensionsChange = value; }
        }

        public Vector2 anchorMin
        {
            get { MainThreadCheck.Check("get_anchorMin"); SyncJobs(); return m_AnchorMin; }
            set { MainThreadCheck.Check("set_anchorMin"); SyncJobs(); if (m_AnchorMin != value) { m_AnchorMin = value; DimensionsChanged(); EditorHooks.Current.MarkObjectDirty(this); } }
        }

        public Vector2 anchorMax
        {
            get { MainThreadCheck.Check("get_anchorMax"); SyncJobs(); return m_AnchorMax; }
            set { MainThreadCheck.Check("set_anchorMax"); SyncJobs(); if (m_AnchorMax != value) { m_AnchorMax = value; DimensionsChanged(); EditorHooks.Current.MarkObjectDirty(this); } }
        }

        public Vector2 anchoredPosition
        {
            get { MainThreadCheck.Check("get_anchoredPosition"); SyncJobs(); return m_AnchoredPosition; }
            set
            {
                MainThreadCheck.Check("set_anchoredPosition");
                SyncJobs();
                if (m_AnchoredPosition != value)
                {
                    m_AnchoredPosition = value;
                    MarkChanged(layoutChanged: true, deferDirty: true);
                    // Unity 6000.0.71f1 records one immediate dirty and one coalesced deferred
                    // Transform dirty on anchoredPosition changes (measured:
                    // tests/projects/prefabdirtyapi rect.anchoredPosition=+2,
                    // rect.anchoredPosition.consecutive=3, rect.anchoredPosition3D.xyz=2,
                    // offsetMin=+3, offsetMax=+3, setInsetAndSizeFromParentEdge=+5).
                    EditorHooks.Current.MarkObjectDirty(this);
                }
            }
        }

        public Vector3 anchoredPosition3D
        {
            get
            {
                Vector2 pos2 = anchoredPosition;
                return new Vector3(pos2.x, pos2.y, localPosition.z);
            }
            set
            {
                anchoredPosition = new Vector2(value.x, value.y);
                Vector3 pos3 = localPosition;
                pos3.z = value.z;
                localPosition = pos3;
            }
        }

        public Vector2 sizeDelta
        {
            get { MainThreadCheck.Check("get_sizeDelta"); SyncJobs(); return m_SizeDelta; }
            set { MainThreadCheck.Check("set_sizeDelta"); SyncJobs(); if (m_SizeDelta != value) { m_SizeDelta = value; DimensionsChanged(); EditorHooks.Current.MarkObjectDirty(this); } }
        }

        public Vector2 pivot
        {
            get { MainThreadCheck.Check("get_pivot"); SyncJobs(); return m_Pivot; }
            set { MainThreadCheck.Check("set_pivot"); SyncJobs(); if (m_Pivot != value) { m_Pivot = value; DimensionsChanged(); EditorHooks.Current.MarkObjectDirty(this); } }
        }

        public Vector2 offsetMin
        {
            get => anchoredPosition - Vector2.Scale(sizeDelta, pivot);
            set
            {
                Vector2 offset = value - (anchoredPosition - Vector2.Scale(sizeDelta, pivot));
                sizeDelta -= offset;
                anchoredPosition += Vector2.Scale(offset, Vector2.one - pivot);
            }
        }

        public Vector2 offsetMax
        {
            get => anchoredPosition + Vector2.Scale(sizeDelta, Vector2.one - pivot);
            set
            {
                Vector2 offset = value - (anchoredPosition + Vector2.Scale(sizeDelta, Vector2.one - pivot));
                sizeDelta += offset;
                anchoredPosition += Vector2.Scale(offset, pivot);
            }
        }

        public Object drivenByObject
        {
            get => m_DrivenBy;
            internal set => m_DrivenBy = value;
        }

        internal DrivenTransformProperties drivenProperties
        {
            get => m_DrivenProperties;
            set => m_DrivenProperties = value;
        }

        Vector2 ParentSize() => m_Parent is RectTransform parentRect ? parentRect.rect.size : Vector2.zero;

        /// <summary>Where anchoredPosition is measured from, in the parent's space.</summary>
        internal Vector2 AnchorReference()
        {
            if (!(m_Parent is RectTransform parentRect)) return Vector2.zero;
            var r = parentRect.rect;
            var anchor = new Vector2(
                Mathf.LerpUnclamped(m_AnchorMin.x, m_AnchorMax.x, m_Pivot.x),
                Mathf.LerpUnclamped(m_AnchorMin.y, m_AnchorMax.y, m_Pivot.y));
            return r.min + Vector2.Scale(r.size, anchor);
        }

        internal override Vector3 GetLocalPosition()
        {
            var reference = AnchorReference();
            return new Vector3(reference.x + m_AnchoredPosition.x, reference.y + m_AnchoredPosition.y, m_LocalPosition.z);
        }

        internal override unsafe void SyncRectLocalPositionToHeader()
        {
            var h = m_Header;
            if (h != null) h->LocalPos[m_Slot] = GetLocalPosition();
        }

        internal override void SetLocalPosition(Vector3 value)
        {
            bool rotOrScaleChanged = !m_LocalRotation.Equals(m_PoseAfterChange.Rotation)
                || !m_LocalScale.Equals(m_PoseAfterChange.Scale);
            if (value.Equals(GetLocalPosition()))
            {
                m_LocalPosition = value;
                MarkChanged(layoutChanged: false, deferDirty: rotOrScaleChanged, rectLayoutAffected: false);
                return;
            }
            var reference = AnchorReference();
            var position = new Vector2(value.x - reference.x, value.y - reference.y);
            bool layoutChanged = !position.Equals(m_AnchoredPosition);
            bool zChanged = m_LocalPosition.z != value.z;
            m_AnchoredPosition = position;
            m_LocalPosition = value;
            MarkChanged(layoutChanged, deferDirty: layoutChanged || zChanged || rotOrScaleChanged, rectLayoutAffected: layoutChanged);
        }

        public void ForceUpdateRectTransforms() => EnsureWorld();

        public void GetLocalCorners(Vector3[] fourCornersArray)
        {
            if (fourCornersArray == null || fourCornersArray.Length < 4)
            {
                Debug.LogError("Calling GetLocalCorners with an array that is null or has less than 4 elements.");
                return;
            }
            var r = rect;
            fourCornersArray[0] = new Vector3(r.xMin, r.yMin, 0f);
            fourCornersArray[1] = new Vector3(r.xMin, r.yMax, 0f);
            fourCornersArray[2] = new Vector3(r.xMax, r.yMax, 0f);
            fourCornersArray[3] = new Vector3(r.xMax, r.yMin, 0f);
        }

        public void GetWorldCorners(Vector3[] fourCornersArray)
        {
            if (fourCornersArray == null || fourCornersArray.Length < 4)
            {
                Debug.LogError("Calling GetWorldCorners with an array that is null or has less than 4 elements.");
                return;
            }
            GetLocalCorners(fourCornersArray);
            var m = localToWorldMatrix;
            for (int i = 0; i < 4; i++) fourCornersArray[i] = m.MultiplyPoint(fourCornersArray[i]);
        }

        public void SetInsetAndSizeFromParentEdge(Edge edge, float inset, float size)
        {
            int axis = edge == Edge.Top || edge == Edge.Bottom ? 1 : 0;
            bool end = edge == Edge.Top || edge == Edge.Right;
            float anchorValue = end ? 1f : 0f;
            Vector2 anchor = anchorMin;
            anchor[axis] = anchorValue;
            anchorMin = anchor;
            anchor = anchorMax;
            anchor[axis] = anchorValue;
            anchorMax = anchor;
            Vector2 sizeD = sizeDelta;
            sizeD[axis] = size;
            sizeDelta = sizeD;
            Vector2 positionCopy = anchoredPosition;
            positionCopy[axis] = end ? -inset - size * (1f - pivot[axis]) : inset + size * pivot[axis];
            anchoredPosition = positionCopy;
        }

        public void SetSizeWithCurrentAnchors(Axis axis, float size)
        {
            int i = (int)axis;
            var sd = m_SizeDelta;
            sd[i] = size - ParentSize()[i] * (m_AnchorMax[i] - m_AnchorMin[i]);
            sizeDelta = sd;
        }

        internal static void SendReapplyDrivenProperties(RectTransform driven) => reapplyDrivenProperties?.Invoke(driven);

        /// <summary>The rect may have changed: move dependents and tell the scripts whose rect did.</summary>
        internal void DimensionsChanged(bool layoutChanged = true)
        {
            SyncJobs();
            MarkChanged(layoutChanged, deferDirty: false);
        }

        bool m_SkipActivationReapply;

        internal override void OnAttached()
        {
            // Replacing an existing Transform is an API creation. Loaders and clones attach
            // their Transform to a bare object and publish it after copying its state.
            if (m_GameObject.m_Transform != null) SendReapplyDrivenProperties(this);
        }

        internal override void OnEngineEnable()
        {
            if (!m_SkipActivationReapply) SendReapplyDrivenProperties(this);
            m_SkipActivationReapply = false;
        }

        internal override void OnEngineDisable() => SendReapplyDrivenProperties(this);

        internal override void OnLocalChanged() => NotifyIfRectChanged();

        internal override void OnLocalChanged(bool layoutChanged)
        {
            if (layoutChanged || !m_HasLastRect) NotifyIfRectChanged();
        }

        internal override void OnParentChanged() => NotifyIfRectChanged();

        internal override void OnHierarchyChanged() => NotifyIfRectChanged();

        void NotifyIfRectChanged()
        {
            var r = rect;
            if (m_HasLastRect && r == m_LastRect) return;
            bool first = !m_HasLastRect;
            m_LastRect = r;
            m_HasLastRect = true;
            if (first || m_GameObject == null || m_GameObject.m_IsPrefabAsset) return;
            UiMessages.DimensionsChanged(this);
        }

        internal override void KeepWorldPose(Vector3 worldPosition, Quaternion worldRotation, Vector3 worldScale, Transform newParent)
        {
            if (m_HasLastRect)
            {
                var nextSizeDelta = m_LastRect.size - ParentSize() * (m_AnchorMax - m_AnchorMin);
                if (nextSizeDelta != m_SizeDelta)
                {
                    m_SizeDelta = nextSizeDelta;
                    MarkAttachedRectHeaderDirty();
                }
            }
            base.KeepWorldPose(worldPosition, worldRotation, worldScale, newParent);
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var s = (RectTransform)source;
            m_LastRect = s.rect;
            m_HasLastRect = true;
            m_SkipActivationReapply = true;
            m_AnchorMin = s.m_AnchorMin;
            m_AnchorMax = s.m_AnchorMax;
            m_AnchoredPosition = s.m_AnchoredPosition;
            m_SizeDelta = s.m_SizeDelta;
            m_Pivot = s.m_Pivot;
            m_LocalPosition = s.m_LocalPosition;
            MarkAttachedRectHeaderDirty();
        }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            base.ReadSerialized(body, resolver);
            m_AnchorMin = body.Vector2("m_AnchorMin");
            m_AnchorMax = body.Vector2("m_AnchorMax");
            m_AnchoredPosition = body.Vector2("m_AnchoredPosition");
            m_SizeDelta = body.Vector2("m_SizeDelta");
            m_Pivot = body.Get("m_Pivot") != null ? body.Vector2("m_Pivot") : new Vector2(0.5f, 0.5f);
            InitializePoseSnapshot();
            MarkAttachedRectHeaderDirty();
        }

        unsafe void MarkAttachedRectHeaderDirty()
        {
            if (m_Header != null)
            {
                SyncRectLocalPositionToHeader();
                root.m_RectHeaderPosDirty = true;
            }
        }

        /// <summary>Serializes RectTransform fields matching Unity 6000.0.71f1 YAML saves:
        /// m_LocalPosition always zeroes X/Y (preserving only Z, which is also zeroed when
        /// AnchoredPositionZ is driven), and every property driven by an active driver
        /// (<see cref="m_DrivenBy"/> + <see cref="m_DrivenProperties"/>) serializes its neutral
        /// default (identity rotation, zero vector components) instead of live layout state.</summary>
        internal override void WriteSerialized(Unbound.Runtime.UnityYamlWriter.Writer w)
        {
            var driven = (m_DrivenBy != null && !m_DrivenBy.m_Destroyed)
                ? m_DrivenProperties
                : DrivenTransformProperties.None;
            var rot = (driven & DrivenTransformProperties.Rotation) != 0 ? Quaternion.identity : m_LocalRotation;
            var pos = new Vector3(0f, 0f, (driven & DrivenTransformProperties.AnchoredPositionZ) != 0 ? 0f : m_LocalPosition.z);
            var scale = new Vector3(
                (driven & DrivenTransformProperties.ScaleX) != 0 ? 0f : m_LocalScale.x,
                (driven & DrivenTransformProperties.ScaleY) != 0 ? 0f : m_LocalScale.y,
                (driven & DrivenTransformProperties.ScaleZ) != 0 ? 0f : m_LocalScale.z);
            w.Quaternion("m_LocalRotation", rot);
            w.Vector3("m_LocalPosition", pos);
            w.Vector3("m_LocalScale", scale);
            w.Bool("m_ConstrainProportionsScale", m_ConstrainProportionsScale);
            w.RefList("m_Children", SavedChildren());
            w.Ref("m_Father", m_Parent);
            w.Vector3("m_LocalEulerAnglesHint", m_LocalEulerAnglesHint);
            w.Vector2("m_AnchorMin", new Vector2(
                (driven & DrivenTransformProperties.AnchorMinX) != 0 ? 0f : m_AnchorMin.x,
                (driven & DrivenTransformProperties.AnchorMinY) != 0 ? 0f : m_AnchorMin.y));
            w.Vector2("m_AnchorMax", new Vector2(
                (driven & DrivenTransformProperties.AnchorMaxX) != 0 ? 0f : m_AnchorMax.x,
                (driven & DrivenTransformProperties.AnchorMaxY) != 0 ? 0f : m_AnchorMax.y));
            w.Vector2("m_AnchoredPosition", new Vector2(
                (driven & DrivenTransformProperties.AnchoredPositionX) != 0 ? 0f : m_AnchoredPosition.x,
                (driven & DrivenTransformProperties.AnchoredPositionY) != 0 ? 0f : m_AnchoredPosition.y));
            w.Vector2("m_SizeDelta", new Vector2(
                (driven & DrivenTransformProperties.SizeDeltaX) != 0 ? 0f : m_SizeDelta.x,
                (driven & DrivenTransformProperties.SizeDeltaY) != 0 ? 0f : m_SizeDelta.y));
            w.Vector2("m_Pivot", new Vector2(
                (driven & DrivenTransformProperties.PivotX) != 0 ? 0f : m_Pivot.x,
                (driven & DrivenTransformProperties.PivotY) != 0 ? 0f : m_Pivot.y));
        }

        public enum Edge
        {
            Left = 0,
            Right = 1,
            Top = 2,
            Bottom = 3,
        }

        public enum Axis
        {
            Horizontal = 0,
            Vertical = 1,
        }
    }

    [Flags]
    public enum DrivenTransformProperties
    {
        None = 0,
        All = -1,
        AnchoredPositionX = 2,
        AnchoredPositionY = 4,
        AnchoredPositionZ = 8,
        Rotation = 16,
        ScaleX = 32,
        ScaleY = 64,
        ScaleZ = 128,
        AnchorMinX = 256,
        AnchorMinY = 512,
        AnchorMaxX = 1024,
        AnchorMaxY = 2048,
        SizeDeltaX = 4096,
        SizeDeltaY = 8192,
        PivotX = 16384,
        PivotY = 32768,
        AnchoredPosition = 6,
        AnchoredPosition3D = 14,
        Scale = 224,
        AnchorMin = 768,
        AnchorMax = 3072,
        Anchors = 3840,
        SizeDelta = 12288,
        Pivot = 49152,
    }

    /// <summary>Records which RectTransform properties a component drives (an Editor concept; at
    /// runtime it only marks the driver).</summary>
    public partial struct DrivenRectTransformTracker
    {
        System.Collections.Generic.List<RectTransform> m_Tracked;

        public void Add(Object driver, RectTransform rectTransform, DrivenTransformProperties drivenProperties)
        {
            if (rectTransform == null) return;
            m_Tracked ??= new System.Collections.Generic.List<RectTransform>();
            if (rectTransform.m_DrivenBy != driver)
                rectTransform.m_DrivenProperties = DrivenTransformProperties.None;
            rectTransform.m_DrivenBy = driver;
            rectTransform.m_DrivenProperties |= drivenProperties;
            m_Tracked.Add(rectTransform);
        }

        /// <summary>As Unity's: the tracked RectTransforms are no longer driven.</summary>
        public void Clear()
        {
            if (m_Tracked == null) return;
            foreach (var rt in m_Tracked)
            {
                if (rt == null) continue;
                rt.m_DrivenBy = null;
                rt.m_DrivenProperties = DrivenTransformProperties.None;
            }
            m_Tracked.Clear();
        }

        [Obsolete("revertValues parameter is ignored. Please use Clear() instead.")]
        public void Clear(bool revertValues) => Clear();

        [Unbound.EditorFaithful("undo recording of driven values happens outside Play mode only")]
        public static void StopRecordingUndo() { }

        [Unbound.EditorFaithful("undo recording of driven values happens outside Play mode only")]
        public static void StartRecordingUndo() { }
    }

    /// <summary>Marks a class as the managed side of a native engine class (Unity's binding attribute).</summary>
    [global::System.@AttributeUsageAttribute(global::System.AttributeTargets.Class | global::System.AttributeTargets.Struct, Inherited = false)]
    internal sealed partial class NativeClassAttribute : Attribute
    {
        public NativeClassAttribute(string name) { }
    }
}

namespace Unbound.Runtime
{
    /// <summary>UI dimension messages on a rect and its flagged direct parent.</summary>
    internal static class UiMessages
    {
        internal static void DimensionsChanged(UnityEngine.RectTransform t)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed) return;
            Messaging.SendFast(go, "OnRectTransformDimensionsChange");
            // A self callback can reparent the rect, so resolve the receiver afterward.
            if (t.m_Parent is UnityEngine.RectTransform parent && parent.sendChildDimensionsChange)
                Messaging.SendFast(parent.m_GameObject, "OnChildRectTransformDimensionsChange");
        }
    }
}
