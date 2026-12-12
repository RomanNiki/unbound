using System;
using System.Collections.Generic;
using Xunit;

namespace UnityEngine.Tests
{
    public class RectDimensionMessageTests
    {
        sealed class Listener : MonoBehaviour
        {
            [ThreadStatic] internal static List<string> s_FallbackEvents;
            internal List<string> events;
            internal Action onRect;
            void OnRectTransformDimensionsChange() { (events ?? s_FallbackEvents)?.Add(name+".rect"); onRect?.Invoke(); }
            void OnChildRectTransformDimensionsChange() { (events ?? s_FallbackEvents)?.Add(name+".child"); }
        }
        static RectTransform Rect(string name, Transform parent, List<string> events, bool stretch = false)
        {
            var owner = new GameObject(name, typeof(RectTransform));
            var rect = (RectTransform)owner.transform;
            rect.SetParent(parent, false);
            rect.sizeDelta = new Vector2(100, 80);
            if (stretch) { rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one; rect.sizeDelta = Vector2.zero; }
            owner.AddComponent<Listener>().events = events;
            return rect;
        }

        [Fact]
        public void OnlyTheFlaggedDirectParentReceivesChildDimensionMessages()
        {
            var events = new List<string>();
            var grand = Rect("grand", null, events);
            var parent = Rect("parent", grand, events);
            var child = Rect("child", parent, events);
            GameObject clone = null;
            try
            {
                events.Clear();
                Assert.False(parent.sendChildDimensionsChange);
                grand.sendChildDimensionsChange = true;
                Assert.Empty(events);
                child.sizeDelta += Vector2.one;
                Assert.Equal(new[] { "child.rect" }, events);
                events.Clear();
                parent.sendChildDimensionsChange = true;
                parent.GetComponent<Listener>().enabled = false;
                child.sizeDelta += Vector2.one;
                Assert.Equal(new[] { "child.rect", "parent.child" }, events);
                parent.gameObject.SetActive(false);
                events.Clear();
                child.sizeDelta += Vector2.one;
                Assert.Equal(new[] { "child.rect", "parent.child" }, events);
                parent.gameObject.SetActive(true);
                child.sendChildDimensionsChange = true;
                clone = Object.Instantiate(child.gameObject);
                Assert.False(clone.GetComponent<RectTransform>().sendChildDimensionsChange);
            }
            finally { Object.DestroyImmediate(grand.gameObject); if (clone != null) Object.DestroyImmediate(clone); }
        }

        [Fact]
        public void DimensionListenersSeeUpdatedDescendantMatricesBeforeLaterSiblingTraversal()
        {
            var events = new List<string>();
            var parent = Rect("parent", null, events);
            var child = Rect("child", parent, events, true);
            var leaf = Rect("leaf", child, events);
            leaf.anchorMin = leaf.anchorMax = Vector2.one;
            var sibling = Rect("sibling", parent, events);
            sibling.anchorMin = sibling.anchorMax = Vector2.zero;
            Vector3 leafInCallback = default, siblingInCallback = default;
            bool called = false;
            try
            {
                Assert.Equal(new Vector3(50, 40, 0), leaf.localToWorldMatrix.MultiplyPoint3x4(Vector3.zero));
                Assert.Equal(new Vector3(-50, -40, 0), sibling.localToWorldMatrix.MultiplyPoint3x4(Vector3.zero));
                child.GetComponent<Listener>().onRect = () =>
                {
                    called = true;
                    leafInCallback = leaf.localToWorldMatrix.MultiplyPoint3x4(Vector3.zero);
                    siblingInCallback = sibling.localToWorldMatrix.MultiplyPoint3x4(Vector3.zero);
                };
                parent.sizeDelta += new Vector2(50, 20);
                Assert.True(called);
                Assert.Equal(new Vector3(75, 50, 0), leafInCallback);
                Assert.Equal(new Vector3(-50, -40, 0), siblingInCallback);
                Assert.Equal(new Vector3(-75, -50, 0), sibling.localToWorldMatrix.MultiplyPoint3x4(Vector3.zero));
            }
            finally { Object.DestroyImmediate(parent.gameObject); }
        }

        [Fact]
        public void ReparentingInsideTheRectCallbackNotifiesTheCurrentParent()
        {
            var events = new List<string>();
            var oldParent = Rect("old", null, events);
            var newParent = Rect("new", null, events);
            var child = Rect("child", oldParent, events);
            try
            {
                oldParent.sendChildDimensionsChange = newParent.sendChildDimensionsChange = true;
                events.Clear();
                child.GetComponent<Listener>().onRect = () => child.SetParent(newParent, false);
                child.sizeDelta += Vector2.one;
                Assert.Contains("new.child", events);
                Assert.DoesNotContain("old.child", events);
                events.Clear();
                child.GetComponent<Listener>().onRect = null;
                child.sizeDelta = Vector2.zero;
                child.sizeDelta = new Vector2(-10, -20);
                Assert.Equal(new[] { "child.rect", "new.child", "child.rect", "new.child" }, events);
            }
            finally { Object.DestroyImmediate(oldParent.gameObject); Object.DestroyImmediate(newParent.gameObject); }
        }

        [Fact]
        public void PureRotationAndScaleSkipDimensionCallbacksWhileParentSizeDeltaStillPropagates()
        {
            var events = new List<string>();
            var canvas = Rect("canvas", null, events);
            canvas.sizeDelta = new Vector2(400, 300);
            var spinner = Rect("spinner", canvas, events);
            spinner.anchorMin = spinner.anchorMax = new Vector2(0.5f, 0.5f);
            spinner.sizeDelta = new Vector2(100, 60);
            spinner.anchoredPosition = new Vector2(20, 10);
            var stretched = Rect("stretched", spinner, events, stretch: true);
            var corner = Rect("corner", stretched, events);
            corner.anchorMin = corner.anchorMax = Vector2.one;
            corner.sizeDelta = new Vector2(10, 10);
            try
            {
                Assert.Equal(new Vector3(70, 40, 0), corner.position);
                events.Clear();

                // Fast path: Rotate and localScale update world transforms without firing dimension callbacks.
                spinner.Rotate(0f, 0f, 90f, Space.Self);
                Assert.Empty(events);
                var rotatedPos = corner.position;
                Assert.True(Mathf.Abs(rotatedPos.x - (20f - 30f)) < 1e-3f, $"expected x=-10, got {rotatedPos}");
                Assert.True(Mathf.Abs(rotatedPos.y - (10f + 50f)) < 1e-3f, $"expected y=60, got {rotatedPos}");

                spinner.localScale = new Vector3(2f, 2f, 1f);
                Assert.Empty(events);
                var scaledPos = corner.position;
                Assert.True(Mathf.Abs(scaledPos.x - (20f - 60f)) < 1e-3f, $"expected x=-40, got {scaledPos}");
                Assert.True(Mathf.Abs(scaledPos.y - (10f + 100f)) < 1e-3f, $"expected y=110, got {scaledPos}");

                // Control: changing parent sizeDelta still propagates through stretched descendants and fires callbacks.
                spinner.localRotation = Quaternion.identity;
                spinner.localScale = Vector3.one;
                events.Clear();
                spinner.sizeDelta = new Vector2(200, 120);
                Assert.Contains("spinner.rect", events);
                Assert.Contains("stretched.rect", events);
                Assert.Equal(new Vector3(120, 70, 0), corner.position);
            }
            finally { Object.DestroyImmediate(canvas.gameObject); }
        }

        [Fact]
        public void AttachedReadSerializedAndTransformToRectTransformSyncChildWorldPositions()
        {
            var events = new List<string>();
            var rootGo = new GameObject("plainRoot");
            var child = Rect("child", rootGo.transform, events);
            child.anchorMin = child.anchorMax = Vector2.one;
            try
            {
                // Promoting a plain Transform parent to RectTransform updates child world positions.
                var promoted = rootGo.AddComponent<RectTransform>();
                promoted.sizeDelta = new Vector2(100, 80);
                Assert.Equal(new Vector3(50, 40, 0), child.position);

                // Direct ReadSerialized on an attached RectTransform marks the header dirty so EnsureWorld syncs children.
                static Unbound.Runtime.YNode S(string v) => new Unbound.Runtime.YNode { Kind = Unbound.Runtime.YKind.Scalar, Scalar = v };
                static Unbound.Runtime.YNode M(params (string k, Unbound.Runtime.YNode v)[] entries)
                {
                    var ks = new string[entries.Length];
                    var vs = new Unbound.Runtime.YNode[entries.Length];
                    for (int i = 0; i < entries.Length; i++) { ks[i] = entries[i].k; vs[i] = entries[i].v; }
                    return new Unbound.Runtime.YNode { Kind = Unbound.Runtime.YKind.Map, Keys = ks, Values = vs };
                }
                var body = M(
                    ("m_LocalRotation", M(("x", S("0")), ("y", S("0")), ("z", S("0")), ("w", S("1")))),
                    ("m_LocalPosition", M(("x", S("0")), ("y", S("0")), ("z", S("0")))),
                    ("m_LocalScale", M(("x", S("1")), ("y", S("1")), ("z", S("1")))),
                    ("m_AnchorMin", M(("x", S("0.5")), ("y", S("0.5")))),
                    ("m_AnchorMax", M(("x", S("0.5")), ("y", S("0.5")))),
                    ("m_AnchoredPosition", M(("x", S("0")), ("y", S("0")))),
                    ("m_SizeDelta", M(("x", S("200")), ("y", S("100")))),
                    ("m_Pivot", M(("x", S("0.5")), ("y", S("0.5")))));
                promoted.ReadSerialized(body, null);
                promoted.MarkChanged();
                Assert.Equal(new Vector3(100, 50, 0), child.position);
            }
            finally { Object.DestroyImmediate(rootGo); }
        }

        [Fact]
        public void ReparentingAndInstantiatingStretchedSubtreeNotifyDimensionsAndSyncDescendantPositions()
        {
            var events = new List<string>();
            var smallParent = Rect("smallParent", null, events);
            smallParent.sizeDelta = new Vector2(100, 80);
            var bigParent = Rect("bigParent", null, events);
            bigParent.sizeDelta = new Vector2(300, 200);
            var innerSmall = Rect("innerSmall", bigParent, events);
            innerSmall.sizeDelta = new Vector2(60, 40);
            var sibling = Rect("sibling", bigParent, events);
            sibling.anchoredPosition = new Vector2(12, 34);

            var panel = Rect("panel", smallParent, events, stretch: true);
            var child = Rect("child", panel, events, stretch: true);
            var corner = Rect("corner", child, events);
            corner.anchorMin = corner.anchorMax = Vector2.one;
            GameObject clone = null;
            try
            {
                Assert.Equal(new Vector3(50, 40, 0), corner.position);

                // 1) Reparenting under a differently sized parent notifies stretched descendants and updates LocalPos.
                events.Clear();
                panel.SetParent(bigParent, worldPositionStays: false);
                Assert.Contains("panel.rect", events);
                Assert.Contains("child.rect", events);
                Assert.Equal(new Vector2(300, 200), child.rect.size);
                Assert.Equal(new Vector3(150, 100, 0), corner.position);

                // 2) Same-hierarchy in-place reparenting (innerSmall.m_Slot < panel.m_Slot) also syncs descendants,
                // even when a dirty sibling's world position is queried first (triggering propagate_hierarchy for live_count <= 512).
                Assert.True(innerSmall.m_Slot < panel.m_Slot);
                events.Clear();
                panel.SetParent(innerSmall, worldPositionStays: false);
                sibling.anchoredPosition = new Vector2(14, 34);
                Assert.Equal(new Vector3(14, 34, 0), sibling.position);
                Assert.Contains("panel.rect", events);
                Assert.Contains("child.rect", events);
                Assert.Equal(new Vector2(60, 40), child.rect.size);
                Assert.Equal(new Vector3(30, 20, 0), corner.position);

                // 3) Instantiating a stretched subtree under a differently sized parent fires dimension callbacks
                // and updates m_LastRect + descendant world positions.
                events.Clear();
                Listener.s_FallbackEvents = events;
                try
                {
                    clone = Object.Instantiate(panel.gameObject, bigParent);
                }
                finally
                {
                    Listener.s_FallbackEvents = null;
                }
                var clonePanel = (RectTransform)clone.transform;
                var cloneChild = (RectTransform)clonePanel.GetChild(0);
                var cloneCorner = (RectTransform)cloneChild.GetChild(0);
                Assert.Equal(new Vector2(300, 200), clonePanel.rect.size);
                Assert.Equal(new Vector2(300, 200), cloneChild.rect.size);
                Assert.Equal(new Vector3(150, 100, 0), cloneCorner.position);
                Assert.Contains("panel(Clone).rect", events);
                Assert.Contains("child.rect", events);
            }
            finally
            {
                if (clone != null) Object.DestroyImmediate(clone);
                Object.DestroyImmediate(smallParent.gameObject);
                Object.DestroyImmediate(bigParent.gameObject);
            }
        }
    }
}
