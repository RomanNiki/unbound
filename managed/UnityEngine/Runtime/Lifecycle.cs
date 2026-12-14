using System;
using System.Collections.Generic;
using UnityEngine;

namespace Unbound.Runtime
{
    /// <summary>
    /// Awake, OnEnable, Start, OnDisable and OnDestroy, and the per-frame update lists.
    ///
    /// Unity's rules: Awake runs once, when the GameObject is first active in the hierarchy, even for a
    /// disabled script; OnEnable runs right after it for an enabled script and whenever the script
    /// becomes enabled and active again; Start runs once, before the first Update, for an enabled
    /// script; OnDisable mirrors OnEnable; OnDestroy runs for scripts that were awake.
    /// </summary>
    internal static class Lifecycle
    {
        /// <summary>An entry of an update list, ordered by execution order then by when it joined.</summary>
        sealed class UpdateList
        {
            readonly List<(int Order, long Seq, MonoBehaviour Behaviour, Action<MonoBehaviour> Call)> m_Items =
                new List<(int, long, MonoBehaviour, Action<MonoBehaviour>)>();
            readonly HashSet<MonoBehaviour> m_Members = new HashSet<MonoBehaviour>(ReferenceEqualityComparer.Instance);
            List<(int Order, long Seq, MonoBehaviour Behaviour, Action<MonoBehaviour> Call)> m_PendingAdds;
            HashSet<MonoBehaviour> m_PendingDedup;
            int m_Removed;
            int m_RunningDepth;

            internal void Add(MonoBehaviour b, int order, long seq, Action<MonoBehaviour> call)
            {
                if (m_Members.Contains(b)) return;
                if (m_RunningDepth == 0 && m_Removed > 0)
                {
                    CompactRemoved(null);
                    m_Removed = 0;
                }
                m_Members.Add(b);
                var item = (order, seq, b, call);
                if (m_RunningDepth > 0)
                {
                    (m_PendingAdds ??= new List<(int, long, MonoBehaviour, Action<MonoBehaviour>)>()).Add(item);
                    return;
                }
                InsertSorted(item);
            }

            void InsertSorted((int Order, long Seq, MonoBehaviour Behaviour, Action<MonoBehaviour> Call) item)
            {
                int count = m_Items.Count;
                if (count == 0 || Compare(m_Items[count - 1], item) <= 0)
                {
                    m_Items.Add(item);
                    return;
                }
                int lo = 0, hi = count;
                while (lo < hi)
                {
                    int mid = lo + ((hi - lo) >> 1);
                    if (Compare(m_Items[mid], item) <= 0) lo = mid + 1;
                    else hi = mid;
                }
                m_Items.Insert(lo, item);
            }

            static int Compare((int Order, long Seq, MonoBehaviour, Action<MonoBehaviour>) a, (int Order, long Seq, MonoBehaviour, Action<MonoBehaviour>) b)
            {
                int c = a.Order.CompareTo(b.Order);
                return c != 0 ? c : a.Seq.CompareTo(b.Seq);
            }

            internal void Remove(MonoBehaviour b)
            {
                if (m_Members.Remove(b)) m_Removed++;
            }

            internal void Run(string message, Action atDefaultOrder = null)
            {
                int count = m_Items.Count;
                if (count == 0)
                {
                    atDefaultOrder?.Invoke();
                    return;
                }
                // Iterate over the entries present when the pass starts; entries removed during the
                // pass are skipped, entries added join the next pass.
                bool ranDefaultOrder = false;
                m_RunningDepth++;
                try
                {
                    for (int i = 0; i < count && i < m_Items.Count; i++)
                    {
                        var item = m_Items[i];
                        // This hook sits between negative and nonnegative script orders. The forces
                        // reference measures orders -1000, 0 and 1000; the boundary for intermediate
                        // values is this implementation's choice, not a separate Native measurement.
                        if (!ranDefaultOrder && item.Order >= 0)
                        {
                            atDefaultOrder?.Invoke();
                            ranDefaultOrder = true;
                        }
                        var b = item.Behaviour;
                        if ((m_Removed > 0 && !m_Members.Contains(b)) || b.m_Destroyed) continue;
                        // A behaviour enabled since the last delayed-start point starts on its first
                        // visit, then gets the message (measured: tests/projects/lifecycle, enabled
                        // from a coroutine: Start, then LateUpdate, in the list's order).
                        if (!b.m_DidStart)
                        {
                            if (!b.isActiveAndEnabled) continue;
                            StartNow(b);
                            if ((m_Removed > 0 && !m_Members.Contains(b)) || b.m_Destroyed) continue;
                        }
                        long start = Trace.PerfOn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                        try
                        {
                            item.Call(b);
                        }
                        catch (Exception e)
                        {
                            Debug.LogException(e, b);
                        }
                        if (Trace.PerfOn) Trace.Perf(message + " " + b.GetType().FullName, start);
                    }
                    if (!ranDefaultOrder) atDefaultOrder?.Invoke();
                }
                finally
                {
                    m_RunningDepth--;
                    if (m_RunningDepth == 0)
                        FlushPendingAndCompact();
                }
            }

            void FlushPendingAndCompact()
            {
                if (m_PendingAdds != null && m_PendingAdds.Count > 0)
                {
                    // Keep only the latest pending entry per still-active behaviour, and evict any
                    // stale entry for those behaviours from m_Items before reinserting them once.
                    var dedup = m_PendingDedup ??= new HashSet<MonoBehaviour>(ReferenceEqualityComparer.Instance);
                    dedup.Clear();
                    int kept = 0;
                    for (int i = m_PendingAdds.Count - 1; i >= 0; i--)
                    {
                        var pending = m_PendingAdds[i];
                        if (m_Members.Contains(pending.Behaviour) && dedup.Add(pending.Behaviour))
                            m_PendingAdds[m_PendingAdds.Count - 1 - kept++] = pending;
                    }
                    if (m_Removed > 0 || dedup.Count > 0)
                    {
                        CompactRemoved(dedup.Count > 0 ? dedup : null);
                        m_Removed = 0;
                    }
                    int start = m_PendingAdds.Count - kept;
                    for (int i = m_PendingAdds.Count - 1; i >= start; i--)
                        InsertSorted(m_PendingAdds[i]);
                    m_PendingAdds.Clear();
                    dedup.Clear();
                }
                else if (m_Removed > 0)
                {
                    CompactRemoved(null);
                    m_Removed = 0;
                }
            }

            void CompactRemoved(HashSet<MonoBehaviour> alsoEvict)
            {
                int write = 0;
                for (int i = 0; i < m_Items.Count; i++)
                {
                    var entry = m_Items[i];
                    if (m_Members.Contains(entry.Behaviour) && (alsoEvict == null || !alsoEvict.Contains(entry.Behaviour)))
                        m_Items[write++] = entry;
                }
                if (write < m_Items.Count) m_Items.RemoveRange(write, m_Items.Count - write);
            }

            internal void Clear()
            {
                m_Items.Clear();
                m_Members.Clear();
                m_PendingAdds?.Clear();
                m_PendingDedup?.Clear();
                m_Removed = 0;
            }

            internal void RemoveDomain(System.Runtime.Loader.AssemblyLoadContext oldContext)
            {
                if (oldContext == null) return;
                m_Members.RemoveWhere(b => b is not null && (b.m_Destroyed || GameDomain.BelongsTo(b.GetType(), oldContext)));
                CompactRemoved(null);
                m_Removed = 0;
                if (m_PendingAdds != null)
                {
                    int write = 0;
                    for (int i = 0; i < m_PendingAdds.Count; i++)
                        if (m_Members.Contains(m_PendingAdds[i].Behaviour)) m_PendingAdds[write++] = m_PendingAdds[i];
                    if (write < m_PendingAdds.Count) m_PendingAdds.RemoveRange(write, m_PendingAdds.Count - write);
                }
                m_Removed = 0;
            }
        }

        static readonly UpdateList s_Update = new UpdateList();
        static readonly UpdateList s_LateUpdate = new UpdateList();
        static readonly UpdateList s_FixedUpdate = new UpdateList();
        static readonly List<MonoBehaviour> s_PendingStart = new List<MonoBehaviour>();
        static readonly HashSet<MonoBehaviour> s_PendingStartSet = new HashSet<MonoBehaviour>(ReferenceEqualityComparer.Instance);
        static int s_PendingStartRemoved;
        static readonly List<MonoBehaviour> s_OnGUI = new List<MonoBehaviour>();
        static readonly HashSet<MonoBehaviour> s_OnGUISet = new HashSet<MonoBehaviour>(ReferenceEqualityComparer.Instance);
        static readonly List<MonoBehaviour> s_OnRenderObject = new List<MonoBehaviour>();
        static readonly HashSet<MonoBehaviour> s_OnRenderObjectSet = new HashSet<MonoBehaviour>(ReferenceEqualityComparer.Instance);
        static long s_Sequence;

        static void RemovePendingStart(MonoBehaviour mb)
        {
            if (!s_PendingStartSet.Remove(mb)) return;
            if (s_PendingStartSet.Count == 0)
            {
                s_PendingStart.Clear();
                s_PendingStartRemoved = 0;
                return;
            }
            s_PendingStartRemoved++;
            if (s_PendingStartRemoved >= 256 && s_PendingStartRemoved * 2 >= s_PendingStart.Count)
            {
                int write = 0;
                for (int i = 0; i < s_PendingStart.Count; i++)
                {
                    var item = s_PendingStart[i];
                    if (s_PendingStartSet.Contains(item)) s_PendingStart[write++] = item;
                }
                if (write < s_PendingStart.Count) s_PendingStart.RemoveRange(write, s_PendingStart.Count - write);
                s_PendingStartRemoved = 0;
            }
        }

        /// <summary>The enabled behaviours with OnGUI, in the order they were enabled.</summary>
        internal static IReadOnlyList<MonoBehaviour> GuiBehaviours => s_OnGUI;

        /// <summary>The enabled behaviours with OnRenderObject, in the order they were enabled.</summary>
        internal static IReadOnlyList<MonoBehaviour> RenderObjectBehaviours => s_OnRenderObject;

        // ------------------------------------------------------------------ entry points

        /// <summary>A component was just attached to a GameObject.</summary>
        internal static void OnComponentAdded(Component c)
        {
            if (c is MonoBehaviour gizmoScript) Gizmos.Track(gizmoScript);
            var go = c.m_GameObject;
            if (go.m_IsPrefabAsset || !go.ActiveInHierarchyNoThrow) return;
            using var lease = UnityEngine.Pool.ListPool<Component>.Get(out var list);
            list.Add(c);
            Activate(list);
        }

        /// <summary>A GameObject became active or inactive in the hierarchy (SetActive, a new parent,
        /// SetGameObjectsActive). Deactivation goes through the subtree in post-order (each child's
        /// subtree before the next child, children before their parent, a GameObject's components in
        /// their order) whatever the execution order; activation runs the scripts in execution order,
        /// then by descending instance id (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/activationcontrols; the Manual leaves the order within one execution order
        /// undefined). Objects read from a file have positive ids in the order they were read, so
        /// they come first, the last read first; then runtime objects (a Play-mode scene's prefab
        /// instance copies among them), oldest first.</summary>
        internal static void OnHierarchyActiveChanged(GameObject go, bool active)
        {
            using var lease = UnityEngine.Pool.ListPool<Component>.Get(out var components);
            if (active)
            {
                CollectActive(go.m_Transform, components, includeRoot: true);
                Activate(components, ScriptOrder.InstanceIdDescending);
            }
            else
            {
                if (Compat.ActivationOrderMeasured) CollectActivePostOrder(go.m_Transform, components, includeRoot: true);
                else CollectActive(go.m_Transform, components, includeRoot: true);
                Deactivate(components);
            }
        }

        internal static void OnSceneOwnershipDetached(GameObject go)
        {
            if (!go.ActiveInHierarchyNoThrow) return;
            using var lease = UnityEngine.Pool.ListPool<Component>.Get(out var components);
            CollectActive(go.m_Transform, components, includeRoot: true);
            if (Compat.DestroyPhasesMeasured) go.m_IsActive = false;
            Deactivate(components);
            if (!go.m_Destroyed)
            {
                if (Compat.DestroyPhasesMeasured) go.m_IsActive = true;
                if (go.ActiveInHierarchyNoThrow)
                {
                    components.Clear();
                    CollectActive(go.m_Transform, components, includeRoot: true);
                    Activate(components);
                }
            }
        }

        /// <summary>Components of the subtree whose GameObjects are active themselves (activeSelf), in
        /// hierarchy pre-order.</summary>
        static void CollectActive(Transform t, List<Component> into, bool includeRoot)
        {
            var go = t.m_GameObject;
            // The root is the object whose state changed; below it, inactive objects stay asleep.
            if (go.m_Destroyed || (!go.m_IsActive && !includeRoot)) return;
            foreach (var c in go.m_Components)
                if (!c.m_Destroyed) into.Add(c);
            foreach (var child in t.m_Children)
                CollectActive(child, into, includeRoot: false);
        }

        /// <summary>The components <see cref="CollectActive"/> finds, in hierarchy post-order (also the
        /// order a destroyed hierarchy's OnDisable runs in).</summary>
        internal static void CollectActivePostOrder(Transform t, List<Component> into, bool includeRoot)
        {
            var go = t.m_GameObject;
            if (go.m_Destroyed || (!go.m_IsActive && !includeRoot)) return;
            foreach (var child in t.m_Children)
                CollectActivePostOrder(child, into, includeRoot: false);
            foreach (var c in go.m_Components)
                if (!c.m_Destroyed) into.Add(c);
        }

        internal static void OnBehaviourEnabledChanged(Behaviour b, bool enabled)
        {
            var go = b.m_GameObject;
            if (go == null || go.m_IsPrefabAsset || !go.activeInHierarchy)
            {
                if (b is MonoBehaviour inactiveMb) inactiveMb.m_ActiveAndEnabled = false;
                return;
            }
            if (b is MonoBehaviour mb)
            {
                if (!EditorSession.Runs(mb))
                {
                    mb.m_ActiveAndEnabled = enabled;
                    return;
                }
                if (enabled)
                {
                    mb.m_ActiveAndEnabled = true;
                    if (!mb.m_DidAwake) CallAwake(mb);
                    if (mb.m_Enabled && !mb.m_Destroyed && !mb.m_EnabledState && mb.m_GameObject.activeInHierarchy)
                    {
                        mb.m_ActiveAndEnabled = true;
                        Enable(mb);
                    }
                    else if (!mb.m_EnabledState)
                    {
                        mb.m_ActiveAndEnabled = false;
                    }
                }
                else
                {
                    mb.m_ActiveAndEnabled = false;
                    Disable(mb);
                }
            }
            else if (enabled)
            {
                b.OnEngineEnable();
            }
            else
            {
                b.OnEngineDisable();
            }
        }

        // ------------------------------------------------------------------ activation

        /// <summary>The order of scripts of one execution order when they wake or are enabled together.</summary>
        internal enum ScriptOrder
        {
            /// <summary>The order of the list (an instantiation's copies, object by object).</summary>
            Listed,
            /// <summary>Ascending instance id: a scene as it loads.</summary>
            InstanceIdAscending,
            /// <summary>Descending instance id: a hierarchy activated.</summary>
            InstanceIdDescending,
        }

        /// <summary>Awake and OnEnable for components that just became active in the hierarchy.
        /// Scripts go in script execution order, then <paramref name="order"/>, each one's Awake
        /// right before its OnEnable.</summary>
        internal static void Activate(List<Component> components, ScriptOrder order = ScriptOrder.Listed)
        {
            using var lease = UnityEngine.Pool.ListPool<MonoBehaviour>.Get(out var scripts);
            // Clear stale active-and-enabled flags on scripts about to activate (e.g. plain
            // MonoBehaviours transitioning from Edit mode to Play mode on a kept scene) before any
            // engine component's OnEngineEnable (such as Canvas.OnEngineEnable) broadcasts messages.
            for (int i = 0; i < components.Count; i++)
            {
                if (components[i] is MonoBehaviour mb && !mb.m_Destroyed && !mb.m_EnabledState && EditorSession.Runs(mb))
                    mb.m_ActiveAndEnabled = false;
            }
            bool physics = false;
            foreach (var c in components)
            {
                if (c.m_Destroyed) continue;
                if (c is MonoBehaviour mb) { Gizmos.Track(mb); scripts.Add(mb); }
                else
                {
                    c.OnEngineHierarchyActivated();
                    if (!(c is Behaviour b) || b.m_Enabled) SafeEngineEnable(c);
                }
                physics |= c is Rigidbody or Collider or ArticulationBody;
            }
            // Native Instantiate/activation realizes the physics components before script
            // Awake and before returning, including a clone destroyed before any simulation.
            if (physics) PhysicsWorld.Flush();
            SortByOrder(scripts, Compat.ActivationOrderMeasured ? order : ScriptOrder.Listed);
            foreach (var mb in scripts)
            {
                if (mb.m_Destroyed || !mb.m_GameObject.activeInHierarchy) continue;
                if (!EditorSession.Runs(mb))
                {
                    mb.m_ActiveAndEnabled = mb.m_Enabled;
                    continue;
                }
                bool wasAwake = mb.m_DidAwake;
                if (mb.m_Enabled) mb.m_ActiveAndEnabled = true;
                if (!wasAwake) CallAwake(mb);
                using var transition = new ActivationTransition(mb.m_GameObject, wasAwake);
                if (mb.m_Enabled && !mb.m_EnabledState && !mb.m_Destroyed && mb.m_GameObject.activeInHierarchy)
                {
                    mb.m_ActiveAndEnabled = true;
                    Enable(mb);
                }
                else if (!mb.m_EnabledState)
                {
                    mb.m_ActiveAndEnabled = false;
                }
            }
        }

        static void SafeEngineEnable(Component c)
        {
            try { c.OnEngineEnable(); }
            catch (Exception e) { Debug.LogException(e, c); }
        }

        static readonly Comparison<(int Order, long Key, MonoBehaviour B)> s_ByOrderThenKey =
            (a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) : a.Key.CompareTo(b.Key);

        /// <summary>Sorts by execution order, then by <paramref name="order"/>'s key (the list index
        /// keeps the sort stable where the list decides; instance ids are unique).</summary>
        static void SortByOrder(List<MonoBehaviour> scripts, ScriptOrder order)
        {
            if (scripts.Count < 2) return;
            using var lease = UnityEngine.Pool.ListPool<(int Order, long Key, MonoBehaviour B)>.Get(out var keyed);
            for (int i = 0; i < scripts.Count; i++)
            {
                var b = scripts[i];
                long key = order switch
                {
                    ScriptOrder.InstanceIdAscending => b.m_InstanceID,
                    ScriptOrder.InstanceIdDescending => -(long)b.m_InstanceID,
                    _ => i,
                };
                keyed.Add((ScriptMessages.For(b.GetType()).ExecutionOrder, key, b));
            }
            keyed.Sort(s_ByOrderThenKey);
            for (int i = 0; i < keyed.Count; i++) scripts[i] = keyed[i].B;
        }

        // A hierarchy transition protects only the owner whose callbacks are running.
        // Disabling a Behaviour directly does not enter this scope.
        readonly struct ActivationTransition : IDisposable
        {
            readonly GameObject m_Owner;
            internal ActivationTransition(GameObject owner, bool enabled)
            {
                m_Owner = enabled && Compat.DestroyPhasesMeasured ? owner : null;
                if (!ReferenceEquals(m_Owner, null)) m_Owner.m_ActivationTransitionDepth++;
            }
            public void Dispose()
            {
                if (!ReferenceEquals(m_Owner, null)) m_Owner.m_ActivationTransitionDepth--;
            }
        }

        internal static void Deactivate(List<Component> components, bool destroying = false)
        {
            foreach (var c in components)
            {
                if (c.m_Destroyed) continue;
                using var transition = new ActivationTransition(c.m_GameObject, true);
                if (c is MonoBehaviour mb)
                {
                    mb.m_ActiveAndEnabled = false;
                    if (mb.m_Enabled) Disable(mb, includeAwakened: destroying);
                    Coroutines.StopAll(mb);
                }
                else if (!(c is Behaviour b) || b.m_Enabled)
                {
                    try { c.OnEngineDisable(); }
                    catch (Exception e) { Debug.LogException(e, c); }
                }
                else if (c is Animator animator) animator.DisabledHierarchyDeactivated();
            }
        }

        static void CallAwake(MonoBehaviour mb)
        {
            mb.m_DidAwake = true;
            var call = ScriptMessages.For(mb.GetType()).Awake;
            if (call == null) return;
            Trace.Lifecycle("Awake", mb);
            try { call(mb); }
            catch (Exception e)
            {
                Debug.LogException(e, mb);
                // Unity 6000.0 MonoBehaviour.Awake: an exception disables the component. An enabled
                // one gets OnDisable at once, though it had no OnEnable; a disabled one only stays
                // disabled (matches the Unity 6000.0.71f1 Editor, tests/projects/awakerootmotion;
                // an object Awake deactivated is unmeasured and gets no OnDisable). The normal
                // setter removes any registrations from reentrant enabling (and sends OnDisable to
                // a script that OnEnable reached).
                if (mb.m_Destroyed || !mb.m_Enabled) return;
                bool notified = mb.m_EnabledState;
                mb.enabled = false;
                if (!notified && !mb.m_Destroyed && mb.m_GameObject.activeInHierarchy)
                    CallOnDisable(mb, ScriptMessages.For(mb.GetType()));
            }
        }

        /// <summary>The behaviour is enabled and active: OnEnable, and it joins the update lists.</summary>
        static void Enable(MonoBehaviour mb)
        {
            var m = ScriptMessages.For(mb.GetType());
            var seq = ++s_Sequence;
            if (!mb.m_DidStart && s_PendingStartSet.Add(mb)) s_PendingStart.Add(mb);
            if (m.Update != null) s_Update.Add(mb, m.ExecutionOrder, seq, m.Update);
            if (m.LateUpdate != null) s_LateUpdate.Add(mb, m.ExecutionOrder, seq, m.LateUpdate);
            if (m.FixedUpdate != null) s_FixedUpdate.Add(mb, m.ExecutionOrder, seq, m.FixedUpdate);
            if (m.OnGUI != null && s_OnGUISet.Add(mb)) s_OnGUI.Add(mb);
            if (m.OnRenderObject != null && s_OnRenderObjectSet.Add(mb)) s_OnRenderObject.Add(mb);
            mb.m_ActiveAndEnabled = true;
            mb.m_EnabledState = true;
            mb.m_DestroyDisableSent = false;
            if (m.OnEnable != null)
            {
                try { m.OnEnable(mb); }
                catch (Exception e) { Debug.LogException(e, mb); }
            }
        }

        static void Disable(MonoBehaviour mb, bool includeAwakened = false)
        {
            mb.m_ActiveAndEnabled = false;
            RemoveFromLists(mb);
            // Ordinary deactivation requires OnEnable. Destruction also notifies an awakened
            // script before OnEnable, exactly once even under callback reentrancy.
            if (!mb.m_EnabledState && (!(includeAwakened && mb.m_DidAwake) || mb.m_DestroyDisableSent)) return;
            if (includeAwakened) mb.m_DestroyDisableSent = true;
            mb.m_EnabledState = false;
            CallOnDisable(mb, ScriptMessages.For(mb.GetType()));
        }

        static void CallOnDisable(MonoBehaviour mb, ScriptMessages m)
        {
            if (m.OnDisable == null) return;
            try { m.OnDisable(mb); }
            catch (Exception e) { Debug.LogException(e, mb); }
        }

        static void RemoveFromLists(MonoBehaviour mb)
        {
            s_Update.Remove(mb);
            s_LateUpdate.Remove(mb);
            s_FixedUpdate.Remove(mb);
            if (s_OnGUISet.Remove(mb)) IdentityLists.Remove(s_OnGUI, mb);
            if (s_OnRenderObjectSet.Remove(mb)) IdentityLists.Remove(s_OnRenderObject, mb);
        }

        // ------------------------------------------------------------------ destruction

        static readonly Stack<List<Behaviour>> s_DestroySnapshots = new Stack<List<Behaviour>>(4);

        /// <summary>A zero-delay request disables Behaviours synchronously without changing the
        /// GameObject's active state or object identity. In 6000.0.71f1 this visits the target and
        /// direct children; deeper descendants remain enabled until delivery. Awake counts even
        /// before OnEnable. Coroutines survive until actual destruction (destroyphases controls).
        /// Component order within a GameObject is an implementation choice, not an API promise.</summary>
        internal static void DisableForDestroyRequest(UnityEngine.Object target)
        {
            var scripts = s_DestroySnapshots.Count == 0 ? new List<Behaviour>() : s_DestroySnapshots.Pop();
            try
            {
                if (target is GameObject go)
                {
                    if (Compat.DestroyPhasesMeasured)
                    {
                        CollectOwnBehaviours(go, scripts);
                        if (go.m_Transform != null)
                            foreach (var child in go.m_Transform.m_Children) CollectOwnBehaviours(child.m_GameObject, scripts);
                    }
                    else if (go.m_Transform != null) CollectScripts(go.m_Transform, scripts);
                    else CollectOwnBehaviours(go, scripts);
                }
                else if (target is Behaviour single && (Compat.DestroyPhasesMeasured || single is MonoBehaviour)) scripts.Add(single);
                foreach (var behaviour in scripts)
                {
                    // An earlier OnDisable may have disabled or destroyed a later script already.
                    if (behaviour.m_Destroyed || !behaviour.m_Enabled) continue;
                    behaviour.m_Enabled = false;
                    if (Compat.DestroyPhasesMeasured && behaviour is MonoBehaviour mb && mb.m_DidAwake && mb.m_GameObject.activeInHierarchy)
                    {
                        mb.m_ActiveAndEnabled = false;
                        Disable(mb, includeAwakened: true);
                    }
                    else OnBehaviourEnabledChanged(behaviour, false);
                }
            }
            finally
            {
                scripts.Clear();
                s_DestroySnapshots.Push(scripts);
            }
        }

        static void CollectOwnBehaviours(GameObject go, List<Behaviour> into)
        {
            foreach (var c in go.m_Components)
                if (c is Behaviour b && !b.m_Destroyed && (Compat.DestroyPhasesMeasured || b is MonoBehaviour)) into.Add(b);
        }

        static void CollectScripts(Transform t, List<Behaviour> into)
        {
            var go = t.m_GameObject;
            if (go.m_Destroyed) return;
            CollectOwnBehaviours(go, into);
            foreach (var child in t.m_Children)
                CollectScripts(child, into);
        }

        /// <summary>OnDisable (when active and enabled) then OnDestroy (when awake) for one component.</summary>
        internal static void OnComponentDestroyed(Component c)
        {
            if (c is MonoBehaviour mb)
            {
                bool wasActiveAndEnabled = mb.m_ActiveAndEnabled;
                mb.m_ActiveAndEnabled = false;
                if (wasActiveAndEnabled || (Compat.DestroyPhasesMeasured && mb.m_Enabled && mb.m_DidAwake && mb.m_GameObject != null && mb.m_GameObject.ActiveInHierarchyNoThrow))
                    Disable(mb, includeAwakened: Compat.DestroyPhasesMeasured);
                else RemoveFromLists(mb);
                RemovePendingStart(mb);
                Coroutines.StopAll(mb);
                Invokes.Cancel(mb, null);
                mb.CancelDestroyToken();
                if (mb.m_DidAwake)
                {
                    var m = ScriptMessages.For(mb.GetType());
                    if (m.OnDestroy != null)
                    {
                        try { m.OnDestroy(mb); }
                        catch (Exception e) { Debug.LogException(e, mb); }
                    }
                }
            }
            else if (c.m_GameObject != null && c.m_GameObject.activeInHierarchy && (!(c is Behaviour b) || b.m_Enabled))
            {
                try { c.OnEngineDisable(); }
                catch (Exception e) { Debug.LogException(e, c); }
            }
        }

        // ------------------------------------------------------------------ the frame

        /// <summary>Start for every behaviour enabled since the last pass, in execution order.</summary>
        internal static void RunPendingStarts()
        {
            while (s_PendingStart.Count > 0)
            {
                using var lease = UnityEngine.Pool.ListPool<MonoBehaviour>.Get(out var batch);
                for (int i = 0; i < s_PendingStart.Count; i++)
                {
                    var mb = s_PendingStart[i];
                    if (s_PendingStartSet.Remove(mb))
                        batch.Add(mb);
                }
                s_PendingStart.Clear();
                s_PendingStartRemoved = 0;
                SortByOrder(batch, ScriptOrder.Listed);
                for (int i = 0; i < batch.Count; i++)
                {
                    var mb = batch[i];
                    if (mb.m_DidStart || mb.m_Destroyed) continue;
                    if (!mb.isActiveAndEnabled)
                        continue; // Start waits until it is enabled again
                    StartNow(mb);
                }
            }
        }

        static void StartNow(MonoBehaviour mb)
        {
            mb.m_DidStart = true;
            RemovePendingStart(mb);
            var m = ScriptMessages.For(mb.GetType());
            if (m.Start != null || m.StartCoroutine != null) Trace.Lifecycle("Start", mb);
            try
            {
                if (m.Start != null) m.Start(mb);
                else if (m.StartCoroutine != null)
                {
                    var routine = m.StartCoroutine(mb);
                    if (routine != null) Coroutines.Start(mb, routine, "Start");
                }
            }
            catch (Exception e)
            {
                Debug.LogException(e, mb);
            }
        }

        internal static void RunFixedUpdate() => s_FixedUpdate.Run("FixedUpdate", ConstantForces.Update);

        /// <summary>Update for the behaviours present when the pass begins. Behaviours enabled
        /// during it start at the following delayed-update node, before coroutines resume.</summary>
        internal static void RunUpdate() => s_Update.Run("Update");

        /// <summary>LateUpdate visits can start a behaviour before its callback. Remaining
        /// Starts use the PostLateUpdate scripting point in the measured release.</summary>
        internal static void RunLateUpdate()
        {
            s_LateUpdate.Run("LateUpdate");
            if (!Compat.PendingStartsAfterLateUpdate) RunPendingStarts();
        }

        /// <summary>Rebuilds the update lists from the active and enabled behaviours with their current
        /// methods, without calling OnEnable (after code changed in place).</summary>
        internal static void RefreshRegistrations()
        {
            Gizmos.Refresh();
            s_Update.Clear();
            s_LateUpdate.Clear();
            s_FixedUpdate.Clear();
            s_OnGUI.Clear();
            s_OnGUISet.Clear();
            s_OnRenderObject.Clear();
            s_OnRenderObjectSet.Clear();
            foreach (var go in SceneRegistry.AllGameObjects(includeInactive: false))
            {
                foreach (var c in go.m_Components)
                {
                    if (!(c is MonoBehaviour mb) || !mb.isActiveAndEnabled || !mb.m_EnabledState || !EditorSession.Runs(mb)) continue;
                    var m = ScriptMessages.For(mb.GetType());
                    var seq = ++s_Sequence;
                    if (m.Update != null) s_Update.Add(mb, m.ExecutionOrder, seq, m.Update);
                    if (m.LateUpdate != null) s_LateUpdate.Add(mb, m.ExecutionOrder, seq, m.LateUpdate);
                    if (m.FixedUpdate != null) s_FixedUpdate.Add(mb, m.ExecutionOrder, seq, m.FixedUpdate);
                    if (m.OnGUI != null && s_OnGUISet.Add(mb)) s_OnGUI.Add(mb);
                    if (m.OnRenderObject != null && s_OnRenderObjectSet.Add(mb)) s_OnRenderObject.Add(mb);
                }
            }
        }

        /// <summary>Forgets every behaviour: used when the game domain is torn down.</summary>
        internal static void Reset()
        {
            Gizmos.Reset();
            s_Update.Clear();
            s_LateUpdate.Clear();
            s_FixedUpdate.Clear();
            s_PendingStart.Clear();
            s_PendingStartSet.Clear();
            s_PendingStartRemoved = 0;
            s_OnGUI.Clear();
            s_OnGUISet.Clear();
            s_OnRenderObject.Clear();
            s_OnRenderObjectSet.Clear();
        }

        /// <summary>Drops every reference to behaviours from an unloading collectible game domain.</summary>
        internal static void RemoveDomainBehaviours(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            s_Update.RemoveDomain(oldContext);
            s_LateUpdate.RemoveDomain(oldContext);
            s_FixedUpdate.RemoveDomain(oldContext);
            s_PendingStart.RemoveAll(b => b is not null && (b.m_Destroyed || GameDomain.BelongsTo(b.GetType(), oldContext)));
            s_PendingStartSet.RemoveWhere(b => b is not null && (b.m_Destroyed || GameDomain.BelongsTo(b.GetType(), oldContext)));
            s_PendingStartRemoved = Math.Max(0, s_PendingStart.Count - s_PendingStartSet.Count);
            s_OnGUI.RemoveAll(b => b is not null && (b.m_Destroyed || GameDomain.BelongsTo(b.GetType(), oldContext)));
            s_OnGUISet.RemoveWhere(b => b is not null && (b.m_Destroyed || GameDomain.BelongsTo(b.GetType(), oldContext)));
            s_OnRenderObject.RemoveAll(b => b is not null && (b.m_Destroyed || GameDomain.BelongsTo(b.GetType(), oldContext)));
            s_OnRenderObjectSet.RemoveWhere(b => b is not null && (b.m_Destroyed || GameDomain.BelongsTo(b.GetType(), oldContext)));
        }

        /// <summary>A message to every behaviour of the active objects, disabled ones too, in the
        /// order measured for OnApplicationFocus/Pause in 6000.0.71f1 (tests/projects/messages):
        /// runtime objects first, newest first, then scene-loaded objects in load order. Unity
        /// documents no cross-object order here. Creation order preserves the existing traversal
        /// independently of public IDs, including objects surviving their source scene.</summary>
        internal static void BroadcastByObject(Func<ScriptMessages, Delegate> pick, object argument)
        {
            var objects = new List<(bool Loaded, long Key, GameObject Go)>();
            foreach (var go in SceneRegistry.AllGameObjects(includeInactive: false))
            {
                bool loaded = SceneRegistry.TryGetFileId(go, out _, out _);
                long order = go.m_CreationOrder;
                objects.Add((loaded, loaded ? order : -order, go));
            }
            objects.Sort((a, b) => a.Loaded != b.Loaded ? a.Loaded.CompareTo(b.Loaded) : a.Key.CompareTo(b.Key));
            foreach (var (_, _, go) in objects) Send(go, pick, argument, includeDisabled: true);
        }

        /// <summary>A message to every behaviour of the active objects, including disabled scripts.</summary>
        internal static void Broadcast(Func<ScriptMessages, Delegate> pick, object argument)
        {
            foreach (var go in SceneRegistry.AllGameObjects(includeInactive: false))
                Send(go, pick, argument, includeDisabled: true);
        }

        static void Send(GameObject go, Func<ScriptMessages, Delegate> pick, object argument, bool includeDisabled)
        {
            if (go.m_Destroyed || !go.activeInHierarchy) return;
            foreach (var c in go.m_Components.ToArray())
            {
                if (!(c is MonoBehaviour mb) || mb.m_Destroyed || !(includeDisabled || mb.isActiveAndEnabled)) continue;
                var call = pick(ScriptMessages.For(mb.GetType()));
                if (call == null) continue;
                try
                {
                    if (call is Action<MonoBehaviour> a) a(mb);
                    else if (call is Action<MonoBehaviour, bool> ab) ab(mb, (bool)argument);
                }
                catch (Exception e)
                {
                    Debug.LogException(e, mb);
                }
            }
        }
    }
}
