using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unbound.Runtime;

namespace UnityEngine.Rendering
{
    /// <summary>Renderers under a sorting group sort together, as one unit, by the group's sorting
    /// layer, order and distance; inside the group they sort among themselves.</summary>
    [global::UnityEngine.@RequireComponent(typeof(global::UnityEngine.Transform))] [ClassId(210)]
    public sealed partial class SortingGroup : Behaviour
    {
        // Reserved lookup index recorded by tests/projects/sortinglookup on Unity 6000.0.71f1.
        internal const int InvalidIndex = (1 << 20) - 1;
        static readonly List<SortingGroup> s_ActiveGroups = new List<SortingGroup>();
        static readonly Dictionary<GameObject, SortingGroup> s_ByGameObject = new Dictionary<GameObject, SortingGroup>();
        static int s_UnattachedCount;
        int m_Index = InvalidIndex;
        bool m_CountedUnattached;

        internal static bool HasAnyLive
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (s_ByGameObject.Count | s_UnattachedCount) != 0;
        }

        internal static int ActiveGroupCount => s_ActiveGroups.Count;
        internal static int IndexedGameObjectCount => s_ByGameObject.Count;
        internal static List<SortingGroup> ActiveGroups => s_ActiveGroups;
        internal static int s_StateVersion = 1;
        internal static void BumpStateVersion() => s_StateVersion++;

        internal static int invalidSortingGroupID
        {
            get { MainThreadCheck.Check("get_invalidSortingGroupID"); return InvalidIndex; }
        }

        internal int index
        {
            get { MainThreadCheck.Check("get_index"); return m_Index; }
        }

        internal static SortingGroup GetSortingGroupByIndex(int index)
        {
            MainThreadCheck.Check("GetSortingGroupByIndex");
            return (uint)index < (uint)s_ActiveGroups.Count ? s_ActiveGroups[index] : null;
        }

        internal override void OnAttached()
        {
            base.OnAttached();
            ClearUnattached();
            IndexOnGameObject();
            s_StateVersion++;
        }

        void IndexOnGameObject()
        {
            var go = m_GameObject;
            if (go is not null && !go.m_IsPrefabAsset && !s_ByGameObject.ContainsKey(go))
                s_ByGameObject[go] = FirstOn(go) ?? this;
        }

        static SortingGroup FirstOn(GameObject go, SortingGroup excluding = null)
        {
            var comps = go.m_Components;
            for (int i = 0; i < comps.Count; i++)
            {
                if (comps[i] is SortingGroup other && !ReferenceEquals(other, excluding) && !other.m_Destroyed)
                    return other;
            }
            return null;
        }

        void ClearUnattached()
        {
            if (m_CountedUnattached)
            {
                m_CountedUnattached = false;
                s_UnattachedCount--;
            }
        }

        internal override void OnEngineEnable()
        {
            ClearUnattached();
            IndexOnGameObject();
            if (m_Index != InvalidIndex) return;
            RegisterGroups();
            s_StateVersion++;
            // The renderers below a group that comes into force change: the GPU Resident Drawer
            // drops those it held (measured: tests/projects/residentdrawer controls HeldGroupAdded,
            // HeldGroupEnabled, HeldGroupOnParent). A group going away changes none of them: the
            // drawer does not take them back.
            RenderersChanged(m_GameObject.m_Transform);
        }

        /// <summary>Marks the renderers of <paramref name="root"/>'s subtree changed for object
        /// dispatchers (nothing when none tracks).</summary>
        static void RenderersChanged(Transform root)
        {
            if (ObjectDispatch.s_Tracking == 0 || root == null) return;
            using var lease = UnityEngine.Pool.ListPool<Transform>.Get(out var pending);
            pending.Add(root);
            while (pending.Count != 0)
            {
                var node = pending[pending.Count - 1];
                pending.RemoveAt(pending.Count - 1);
                // An inactive branch's renderers change when it activates.
                if (node.m_GameObject.m_Destroyed || !node.m_GameObject.m_IsActive) continue;
                foreach (var component in node.m_GameObject.m_Components)
                    if (component is Renderer renderer && !renderer.m_Destroyed) renderer.Dirty();
                pending.AddRange(node.m_Children);
            }
        }

        /// <summary>A subtree moved under a parent a sorting group encloses: its renderers change, as
        /// the drawer drops those it held (measured: tests/projects/residentdrawer controls
        /// HeldGroupReparented).</summary>
        internal static void ParentChanged(Transform moved, Transform parent)
        {
            if (HasAnyLive) s_StateVersion++;
            if (ObjectDispatch.s_Tracking == 0 || parent == null || NearestFrom(parent) == null) return;
            RenderersChanged(moved);
        }

        void RegisterGroups()
        {
            // Registration follows the hierarchy from descendants to parents. The guard above
            // keeps later enable hooks for the registered descendants from walking them again.
            using var lease = UnityEngine.Pool.ListPool<(Transform Node, bool Visited)>.Get(out var pending);
            pending.Add((m_GameObject.m_Transform, false));
            while (pending.Count != 0)
            {
                int last = pending.Count - 1;
                var entry = pending[last];
                pending.RemoveAt(last);
                var node = entry.Node;
                var owner = node.m_GameObject;
                if (owner.m_Destroyed || !owner.m_IsActive) continue;
                if (!entry.Visited)
                {
                    pending.Add((node, true));
                    for (int i = node.m_Children.Count - 1; i >= 0; i--) pending.Add((node.m_Children[i], false));
                    continue;
                }
                foreach (var component in owner.m_Components)
                {
                    if (!(component is SortingGroup group) || group.m_Destroyed || !group.m_Enabled || group.m_Index != InvalidIndex) continue;
                    if (s_ActiveGroups.Count == InvalidIndex)
                        throw new NotSupportedException("SortingGroup lookup has exhausted its active-group index range.");
                    group.m_Index = s_ActiveGroups.Count;
                    s_ActiveGroups.Add(group);
                }
            }
        }

        internal override void OnEngineDisable()
        {
            Unregister();
            s_StateVersion++;
        }
        internal override void OnEngineDestroy()
        {
            ClearUnattached();
            Unregister();
            s_StateVersion++;
            var go = m_GameObject;
            if (go is not null && s_ByGameObject.TryGetValue(go, out var current) && ReferenceEquals(current, this))
            {
                var next = FirstOn(go, excluding: this);
                if (next is not null) s_ByGameObject[go] = next;
                else s_ByGameObject.Remove(go);
            }
        }

        void Unregister()
        {
            if (m_Index == InvalidIndex) return;
            int last = s_ActiveGroups.Count - 1;
            var moved = s_ActiveGroups[last];
            s_ActiveGroups[m_Index] = moved;
            moved.m_Index = m_Index;
            s_ActiveGroups.RemoveAt(last);
            m_Index = InvalidIndex;
        }

        internal int m_SortingLayerID;
        internal int m_SortingOrder;
        internal bool m_SortAtRoot;

        public SortingGroup()
        {
            s_UnattachedCount++;
            m_CountedUnattached = true;
        }

        public string sortingLayerName
        {
            get => SortingLayer.IDToName(m_SortingLayerID);
            set { m_SortingLayerID = SortingLayer.NameToID(value); s_StateVersion++; }
        }

        public int sortingLayerID { get => m_SortingLayerID; set { m_SortingLayerID = value; s_StateVersion++; } }
        public int sortingOrder { get => m_SortingOrder; set { m_SortingOrder = value; s_StateVersion++; } }

        /// <summary>Sort with the renderers at the root, ignoring enclosing groups.</summary>
        public bool sortAtRoot { get => m_SortAtRoot; set { m_SortAtRoot = value; s_StateVersion++; } }

        /// <summary>True when at least one active or unattached SortingGroup exists.</summary>
        internal static bool HasAnyActive
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (s_ByGameObject.Count | s_UnattachedCount) != 0;
        }

        /// <summary>The nearest active and enabled sorting group on a renderer's GameObject or above
        /// it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static SortingGroup Enclosing(Renderer renderer) =>
            (s_ByGameObject.Count | s_UnattachedCount) == 0 ? null : NearestFromActive(renderer.m_GameObject?.m_Transform);

        /// <summary>The nearest active and enabled sorting group on <paramref name="start"/>'s
        /// GameObject or above it; none from a null transform.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static SortingGroup NearestFrom(Transform start) =>
            (s_ByGameObject.Count | s_UnattachedCount) == 0 || start == null ? null : NearestFromActive(start);

        static SortingGroup NearestFromActive(Transform start)
        {
            if (s_UnattachedCount == 0)
            {
                for (var t = start; t != null; t = t.m_Parent)
                {
                    if (s_ByGameObject.TryGetValue(t.m_GameObject, out var group) && group.isActiveAndEnabled)
                        return group;
                }
                return null;
            }
            for (var t = start; t != null; t = t.m_Parent)
            {
                var group = t.m_GameObject.GetComponent<SortingGroup>();
                if (group != null && group.isActiveAndEnabled) return group;
            }
            return null;
        }

        [Unbound.EditorFaithful("no-op is equivalent: Unbound reads sorting groups when it draws, so they are always up to date")]
        public static void UpdateAllSortingGroups() { }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_SortingLayerID = body.Int("m_SortingLayerID");
            m_SortingOrder = body.Int("m_SortingOrder");
            m_SortAtRoot = body.Bool("m_SortAtRoot");
            s_StateVersion++;
        }

        internal override void WriteSerialized(UnityYamlWriter.Writer w)
        {
            w.Bool("m_Enabled", m_Enabled);
            w.Int("m_SortingLayerID", m_SortingLayerID);
            w.Int("m_SortingOrder", m_SortingOrder);
            w.Bool("m_SortAtRoot", m_SortAtRoot);
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var s = (SortingGroup)source;
            m_SortingLayerID = s.m_SortingLayerID;
            m_SortingOrder = s.m_SortingOrder;
            m_SortAtRoot = s.m_SortAtRoot;
            s_StateVersion++;
        }
    }
}
