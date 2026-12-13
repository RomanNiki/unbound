using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace Unbound.Runtime
{
    /// <summary>Runtime state for a started coroutine, referenced by <see cref="Coroutine.m_Ptr"/>.</summary>
    internal sealed class CoroutineState
    {
        internal IntPtr Handle;
        internal MonoBehaviour Owner;
        internal string MethodName;
        // Most coroutines never yield a nested IEnumerator; keep the active top inline and
        // lazily allocate the nested stack only when pushed.
        internal IEnumerator Top;
        Stack<IEnumerator> m_Nested;
        internal IEnumerator Root;
        internal CoroutineState Prev;
        internal CoroutineState Next;
        internal bool InRunning;
        internal bool Done;
        internal bool NativeAlive;
        internal bool ManagedAlive;
        internal CoroutineState Waiter;
        object m_Waiting;
        FrameTimedWait m_Timed;
        int m_WaitFrame;

        internal void PushNested(IEnumerator nested)
        {
            (m_Nested ??= new Stack<IEnumerator>(2)).Push(Top);
            Top = nested;
        }

        internal bool PopTop()
        {
            if (m_Nested != null && m_Nested.Count > 0)
            {
                Top = m_Nested.Pop();
                return true;
            }
            Top = null;
            return false;
        }

        internal void Finish(bool resumeWaiter = false)
        {
            if (Done) return;
            Done = true;
            NativeAlive = false;
            Top = null;
            m_Nested?.Clear();
            m_Waiting = null;
            Root = null;
            Coroutines.Unlink(this);
            Coroutines.OnNativeFinished(this);
            var waiter = Waiter;
            Waiter = null;
            if (resumeWaiter && waiter != null && !waiter.Done)
                Coroutines.Resume(waiter, this);
        }

        internal void Wait(object instruction)
        {
            m_WaitFrame = Time.frameCount;
            switch (instruction)
            {
                case WaitForSeconds seconds:
                    m_Waiting = instruction;
                    m_Timed = FrameTimedWait.Start(seconds.m_Seconds);
                    break;
                case AsyncOperation operation when Compat.YieldWrapperMarshallingMeasured && operation.m_Ptr == IntPtr.Zero:
                    // A bare AsyncOperation with zero m_Ptr waits one frame without throwing
                    // (Unity 6000.0.71f1, tests/projects/yieldmarshalling).
                    m_Waiting = null;
                    break;
                case AsyncOperation operation:
                    m_Waiting = operation;
                    if (!operation.isDone && (operation.WaiterInternal == null || operation.WaiterInternal.Done))
                        operation.WaiterInternal = this;
                    break;
                case CoroutineState other:
                    m_Waiting = other;
                    if (Compat.YieldWrapperMarshallingMeasured && !other.Done && (other.Waiter == null || other.Waiter.Done))
                        other.Waiter = this;
                    break;
                default:
                    m_Waiting = instruction;
                    break;
            }
        }

        internal bool IsWaitingFor(object instruction) => ReferenceEquals(m_Waiting, instruction);

        internal bool ReadyIn(Coroutines.Phase phase)
        {
            switch (m_Waiting)
            {
                case WaitForFixedUpdate _:
                    return phase == Coroutines.Phase.FixedUpdate;
                case WaitForEndOfFrame _:
                    return phase == Coroutines.Phase.EndOfFrame;
                case WaitForSeconds _:
                    return phase == Coroutines.Phase.Update && m_Timed.IsOver;
                case CoroutineState other:
                    return phase == Coroutines.Phase.Update && other.Done;
                case Coroutine otherHandle:
                    return phase == Coroutines.Phase.Update && (Coroutines.Find(otherHandle.m_Ptr)?.Done ?? true);
                case CustomYieldInstruction custom:
                    if (phase != Coroutines.Phase.Update || Time.frameCount <= m_WaitFrame) return false;
                    try { return !custom.keepWaiting; }
                    catch (Exception e) { Debug.LogException(e, Owner); return true; }
                case AsyncOperation operation:
                    return phase == Coroutines.Phase.Update && operation.isDone;
                default:
                    // null and anything else: the next frame's Update phase.
                    return phase == Coroutines.Phase.Update && Time.frameCount > m_WaitFrame;
            }
        }
    }

    /// <summary>
    /// Coroutines with Unity's timing: a routine runs at once until its first yield; `null` and
    /// unknown values resume after the next Update; WaitForSeconds as <see cref="FrameTimedWait"/>
    /// says (checked after Update); WaitForFixedUpdate after the physics step; WaitForEndOfFrame after rendering; a
    /// Coroutine or nested IEnumerator when it finishes, in the next frame at the earliest when it
    /// ends without waiting; AsyncOperation when done (the first routine to yield a running one
    /// as it completes, the others after the next Update); a CustomYieldInstruction when keepWaiting
    /// turns false, checked when yielded and then each frame, in the next frame at the earliest. Routines stop when their behaviour is
    /// destroyed or its GameObject deactivated, not when the behaviour is disabled.
    /// </summary>
    internal static class Coroutines
    {
        // Runtime packing observed by tests/projects/yieldlayouts and tests/projects/yieldmarshalling;
        // the metadata exceptions retain the selected release's default-packing discrepancy.
        internal const int YieldWrapperPacking = 8;
        internal enum Phase
        {
            Update,
            FixedUpdate,
            EndOfFrame,
        }

        // Intrusive doubly-linked list of active coroutines: O(1) append, unlink, and move-to-tail
        // without O(N^2) List.Remove scans or RemoveAll passes. Implements IList so test fixtures
        // that save/clear/restore `s_Running` via reflection keep working unchanged.
        static readonly RunningList s_Running = new RunningList();
        // Reused by Run (the player loop's coroutine points, never nested).
        static readonly List<CoroutineState> s_Scan = new List<CoroutineState>();
        static readonly List<CoroutineState> s_Due = new List<CoroutineState>();

        sealed class RunningList : IList
        {
            internal CoroutineState Head;
            internal CoroutineState Tail;
            internal int CountValue;

            internal void AppendTail(CoroutineState state)
            {
                if (state.InRunning) return;
                state.Prev = Tail;
                state.Next = null;
                if (Tail != null) Tail.Next = state;
                else Head = state;
                Tail = state;
                state.InRunning = true;
                CountValue++;
            }

            internal void Unlink(CoroutineState state)
            {
                if (!state.InRunning) return;
                var prev = state.Prev;
                var next = state.Next;
                if (prev != null) prev.Next = next;
                else Head = next;
                if (next != null) next.Prev = prev;
                else Tail = prev;
                state.Prev = null;
                state.Next = null;
                state.InRunning = false;
                CountValue--;
            }

            internal void MoveToTail(CoroutineState state)
            {
                if (!state.InRunning)
                {
                    AppendTail(state);
                    return;
                }
                if (ReferenceEquals(Tail, state)) return;
                Unlink(state);
                AppendTail(state);
            }

            public void Clear()
            {
                for (var c = Head; c != null;)
                {
                    var next = c.Next;
                    c.Prev = null;
                    c.Next = null;
                    c.InRunning = false;
                    c = next;
                }
                Head = null;
                Tail = null;
                CountValue = 0;
            }

            public int Count => CountValue;
            public bool IsFixedSize => false;
            public bool IsReadOnly => false;
            public bool IsSynchronized => false;
            public object SyncRoot => this;

            public int Add(object value)
            {
                if (value is CoroutineState state) AppendTail(state);
                return CountValue - 1;
            }

            public bool Contains(object value) => value is CoroutineState state && state.InRunning;

            public int IndexOf(object value)
            {
                int i = 0;
                for (var c = Head; c != null; c = c.Next, i++)
                    if (ReferenceEquals(c, value)) return i;
                return -1;
            }

            public void Remove(object value)
            {
                if (value is CoroutineState state) Unlink(state);
            }

            public void RemoveAt(int index)
            {
                int i = 0;
                for (var c = Head; c != null; c = c.Next, i++)
                {
                    if (i == index) { Unlink(c); return; }
                }
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            public void Insert(int index, object value) => Add(value);

            public object this[int index]
            {
                get
                {
                    int i = 0;
                    for (var c = Head; c != null; c = c.Next, i++)
                        if (i == index) return c;
                    throw new ArgumentOutOfRangeException(nameof(index));
                }
                set => throw new NotSupportedException();
            }

            public void CopyTo(Array array, int index)
            {
                int i = index;
                for (var c = Head; c != null; c = c.Next)
                    array.SetValue(c, i++);
            }

            public IEnumerator GetEnumerator()
            {
                var snapshot = new CoroutineState[CountValue];
                CopyTo(snapshot, 0);
                return snapshot.GetEnumerator();
            }
        }

        internal static void Unlink(CoroutineState state) => s_Running.Unlink(state);

        static readonly object s_HandleLock = new object();
        static readonly Dictionary<IntPtr, CoroutineState> s_ByPtr = new Dictionary<IntPtr, CoroutineState>();
        static long s_NextHandle = 1;

        internal static CoroutineState Find(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return null;
            lock (s_HandleLock)
                return s_ByPtr.TryGetValue(ptr, out var state) ? state : null;
        }

        internal static void Release(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return;
            lock (s_HandleLock)
            {
                if (!s_ByPtr.TryGetValue(ptr, out var state)) return;
                state.ManagedAlive = false;
                if (!state.NativeAlive) s_ByPtr.Remove(ptr);
            }
        }

        internal static void OnNativeFinished(CoroutineState state)
        {
            if (state.Handle == IntPtr.Zero) return;
            lock (s_HandleLock)
            {
                if (!state.ManagedAlive) s_ByPtr.Remove(state.Handle);
            }
        }

        static bool BelongsToDomain(CoroutineState state, System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (state == null) return false;
            if (oldContext == null) return true;
            if (state.Owner is not null && GameDomain.BelongsTo(state.Owner.GetType(), oldContext)) return true;
            if (state.Root != null && GameDomain.BelongsTo(state.Root.GetType(), oldContext)) return true;
            if (state.Top != null && GameDomain.BelongsTo(state.Top.GetType(), oldContext)) return true;
            return false;
        }

        internal static void ClearDomainState(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            for (var c = s_Running.Head; c != null;)
            {
                var next = c.Next;
                if (BelongsToDomain(c, oldContext))
                {
                    c.Finish();
                    c.Owner = null;
                }
                c = next;
            }
            s_Scan.Clear();
            s_Due.Clear();
            lock (s_HandleLock)
            {
                if (s_ByPtr.Count == 0) return;
                List<(IntPtr Key, CoroutineState State)> remove = null;
                foreach (var pair in s_ByPtr)
                {
                    if (BelongsToDomain(pair.Value, oldContext))
                        (remove ??= new List<(IntPtr, CoroutineState)>()).Add((pair.Key, pair.Value));
                }
                if (remove != null)
                {
                    for (int i = 0; i < remove.Count; i++)
                    {
                        var (key, state) = remove[i];
                        state.Finish();
                        state.Owner = null;
                        s_ByPtr.Remove(key);
                    }
                }
            }
        }

        internal static Coroutine Start(MonoBehaviour owner, IEnumerator routine, string methodName)
        {
            var state = new CoroutineState { Owner = owner, MethodName = methodName, Root = routine, Top = routine, NativeAlive = true };
            s_Running.AppendTail(state);
            Step(state);
            if (state.Done)
                return null;
            lock (s_HandleLock)
            {
                state.Handle = new IntPtr(s_NextHandle++);
                state.ManagedAlive = true;
                s_ByPtr[state.Handle] = state;
            }
            return Coroutine.Create(state.Handle);
        }

        internal static void Stop(MonoBehaviour owner, IEnumerator routine)
        {
            for (var c = s_Running.Head; c != null;)
            {
                var next = c.Next;
                if (ReferenceEquals(c.Owner, owner) && c.Top != null && c.Root == routine)
                    c.Finish();
                c = next;
            }
        }

        internal static void Stop(MonoBehaviour owner, Coroutine routine)
        {
            var state = Find(routine.m_Ptr);
            if (state == null) return;
            if (Compat.YieldWrapperMarshallingMeasured || ReferenceEquals(state.Owner, owner))
                state.Finish();
        }

        internal static void StopByName(MonoBehaviour owner, string methodName)
        {
            for (var c = s_Running.Head; c != null;)
            {
                var next = c.Next;
                if (ReferenceEquals(c.Owner, owner) && c.MethodName == methodName)
                    c.Finish();
                c = next;
            }
        }

        internal static void StopAll(MonoBehaviour owner)
        {
            for (var c = s_Running.Head; c != null;)
            {
                var next = c.Next;
                if (ReferenceEquals(c.Owner, owner))
                    c.Finish();
                c = next;
            }
        }

        /// <summary>Advances the routine until it yields something to wait for, or ends.</summary>
        static void Step(CoroutineState c)
        {
            // Nested routines entered during this step: one that ends before ever waiting lets its
            // parent go on only in the next frame (measured: an IEnumerator that ends at once, a
            // finished WaitUntil).
            HashSet<IEnumerator> enteredNow = null;
            while (!c.Done)
            {
                if (c.Owner.m_Destroyed)
                {
                    c.Finish();
                    return;
                }
                var top = c.Top;
                bool moved = false;
                try
                {
                    unsafe { SetupCoroutine.InvokeMoveNext(top, (IntPtr)(&moved)); }
                }
                catch (Exception e)
                {
                    Debug.LogException(e, c.Owner);
                    c.Finish();
                    return;
                }
                // The routine may have stopped itself (StopCoroutine, StopAllCoroutines, Destroy).
                if (c.Done) return;
                if (!moved)
                {
                    if (!c.PopTop())
                    {
                        c.Finish(resumeWaiter: Compat.YieldWrapperMarshallingMeasured);
                        return;
                    }
                    if (enteredNow != null && enteredNow.Contains(top))
                    {
                        c.Wait(null);
                        return;
                    }
                    continue; // the parent routine resumes at once
                }
                var current = top.Current;
                if (current is CustomYieldInstruction custom)
                {
                    // Checked at once, as the nested routine it is; then each frame.
                    bool waiting;
                    try { waiting = custom.keepWaiting; }
                    catch (Exception e) { Debug.LogException(e, c.Owner); waiting = false; }
                    c.Wait(waiting ? custom : null);
                    return;
                }
                if (current is IEnumerator nested)
                {
                    (enteredNow ??= new HashSet<IEnumerator>(ReferenceEqualityComparer.Instance)).Add(nested);
                    c.PushNested(nested);
                    continue;
                }
                if (current is Coroutine yieldedCoroutine)
                {
                    var target = Find(yieldedCoroutine.m_Ptr);
                    if (Compat.YieldWrapperMarshallingMeasured)
                    {
                        if (yieldedCoroutine.m_Ptr == IntPtr.Zero)
                        {
                            c.Wait(null);
                            return;
                        }
                        if (target == null || target.Done)
                            continue;
                        c.Wait(target);
                        return;
                    }
                    c.Wait(target ?? (object)yieldedCoroutine);
                    return;
                }
                c.Wait(current);
                return;
            }
        }

        /// <summary>Resumes routines whose wait is over, for the phase of the frame that just ran.</summary>
        /// <summary>Routines resume in the order they last began to wait (measured: one that
        /// yielded during Update goes before one that yielded later, in the coroutine phase).</summary>
        internal static void Run(Phase phase)
        {
            if (s_Running.CountValue == 0) return;
            var due = s_Due;
            due.Clear();
            s_Scan.Clear();
            try
            {
                // A snapshot: a wait's check (keepWaiting) may complete an operation, whose waiting
                // routine then resumes and moves in the running list.
                for (var node = s_Running.Head; node != null; node = node.Next)
                    s_Scan.Add(node);
                for (int i = 0; i < s_Scan.Count; i++)
                {
                    var c = s_Scan[i];
                    if (!c.Done && c.ReadyIn(phase)) due.Add(c);
                }
                s_Scan.Clear();
                for (int i = 0; i < due.Count; i++)
                {
                    var c = due[i];
                    if (c.Done) continue;
                    Step(c);
                    // Waiting again: it goes behind the routines already waiting.
                    if (!c.Done) s_Running.MoveToTail(c);
                }
            }
            finally
            {
                s_Scan.Clear();
                due.Clear();
            }
        }

        /// <summary>A routine waiting for <paramref name="operation"/> resumes now, as it completes
        /// (wherever in the frame that is), and then waits behind the routines already waiting.</summary>
        internal static void Resume(CoroutineState c, object operation)
        {
            if (c.Done || !c.IsWaitingFor(operation)) return;
            Step(c);
            if (!c.Done) s_Running.MoveToTail(c);
        }

        internal static void Reset()
        {
            s_Running.Clear();
            lock (s_HandleLock)
                s_ByPtr.Clear();
        }

        internal static double WaitTimeoutClock(WaitTimeoutMode mode) =>
            mode == WaitTimeoutMode.InGameTime ? Time.timeAsDouble : Time.realtimeSinceStartupAsDouble;

        internal static double ComputeWaitTimeoutDeadline(TimeSpan timeout, Action onTimeout, WaitTimeoutMode timeoutMode)
        {
            if (Compat.YieldWrapperMarshallingMeasured)
            {
                if (timeoutMode == WaitTimeoutMode.InGameTime && !Application.isPlaying)
                    throw new ArgumentException("InGameTime mode is not supported in Editor in edit mode", nameof(timeoutMode));
                if (timeout <= TimeSpan.Zero)
                    throw new ArgumentException("Timeout must be greater than zero", nameof(timeout));
                if (onTimeout == null)
                    throw new ArgumentNullException(nameof(onTimeout), "Timeout callback must be specified");
                return WaitTimeoutClock(timeoutMode) + timeout.TotalSeconds;
            }
            double deadline = WaitTimeoutClock(timeoutMode) + timeout.TotalSeconds;
            return deadline == -1.0 ? Math.BitDecrement(-1.0) : deadline;
        }

        internal static bool WaitTimeoutExpired(double maxExecutionTime, WaitTimeoutMode mode, Action onTimeout)
        {
            double now = WaitTimeoutClock(mode);
            bool expired = Compat.YieldWrapperMarshallingMeasured ? now > maxExecutionTime : now >= maxExecutionTime;
            if (!expired) return false;
            onTimeout?.Invoke();
            return true;
        }
    }

    /// <summary>
    /// A wait of scaled seconds: a coroutine's WaitForSeconds and Awaitable.WaitForSecondsAsync. It
    /// counts from the time of the frame it starts in, also when it starts in a fixed step (where
    /// Time.time reads the fixed clock), and it is over at the first check in a later frame whose time
    /// has reached that start plus the delay. So no such wait ends in the frame that started it, not
    /// even a zero or negative one. Unity 6000.0 documents for WaitForSeconds that the coroutine
    /// continues "on the first frame after 't' seconds has passed"; the start point is measured
    /// (6000.0.71f1, tests/projects/waitforseconds: at 0.125 s per frame, 0 and -1 s resume one
    /// frame later and 0.3 s three frames later wherever in the frame they start; a 0.2 s wait
    /// started in a 250 ms frame resumes in the next frame, so a long frame does not move the start).
    /// </summary>
    internal readonly struct FrameTimedWait
    {
        readonly int m_Frame;
        readonly double m_Until;

        FrameTimedWait(int frame, double until)
        {
            m_Frame = frame;
            m_Until = until;
        }

        /// <summary>Starts now; safe off the main thread (an awaitable may be created there).</summary>
        internal static FrameTimedWait Start(float seconds) => new FrameTimedWait(Time.s_FrameCount, Time.s_Time + seconds);

        internal bool IsOver => Time.s_FrameCount > m_Frame && Time.s_Time >= m_Until;
    }

    /// <summary>Invoke and InvokeRepeating. The measured release schedules from the earlier of
    /// the fixed and frame clocks, checks the current clock after each fixed step, Update and
    /// LateUpdate, and retains the original cadence of late repeats
    /// (6000.0.71f1, tests/projects/invokesteps).</summary>
    internal static class Invokes
    {
        sealed class Entry
        {
            internal MonoBehaviour Target;
            internal string Method;
            internal double Time;
            internal float Repeat;
            internal bool Cancelled;
            internal long CreatedCheck;
            internal long Sequence;
        }

        static readonly List<Entry> s_Entries = new List<Entry>();
        static readonly PriorityQueue<Entry, (double Time, long Sequence)> s_Due = new PriorityQueue<Entry, (double, long)>();
        static long s_Check, s_Sequence;
        static bool s_QueueDirty;
        static Entry s_SyncedFirst;
        static Entry s_SyncedLast;

        static (double Time, long Sequence) Priority(Entry entry) => (entry.Time, entry.Sequence);

        internal static void Schedule(MonoBehaviour target, string method, float delay, float repeat)
        {
            MainThreadCheck.Check("InvokeDelayed");
            var entry = new Entry
            {
                Target = target,
                Method = method,
                Time = (Compat.InvokeTimingMeasured ? Math.Min(UnityEngine.Time.s_Time, UnityEngine.Time.s_FixedTime)
                    : UnityEngine.Time.TimeAsDoubleNoCheck) + Math.Max(0f, delay),
                Repeat = repeat,
                CreatedCheck = s_Check,
                Sequence = ++s_Sequence,
            };
            s_Entries.Add(entry);
            // Reserve when scheduling, so repeat delivery and rebuilding the queue do not allocate.
            s_Due.EnsureCapacity(s_Entries.Count);
            s_Due.Enqueue(entry, Priority(entry));
            if (s_Entries.Count == 1) s_SyncedFirst = entry;
            s_SyncedLast = entry;
        }

        internal static void Cancel(MonoBehaviour target, string method)
        {
            for (int i = 0; i < s_Entries.Count; i++)
            {
                var e = s_Entries[i];
                if (ReferenceEquals(e.Target, target) && (method == null || e.Method == method))
                {
                    e.Cancelled = true;
                    s_QueueDirty = true;
                }
            }
        }

        internal static bool IsInvoking(MonoBehaviour target, string method)
        {
            for (int i = 0; i < s_Entries.Count; i++)
            {
                var e = s_Entries[i];
                if (!e.Cancelled && ReferenceEquals(e.Target, target) && (method == null || e.Method == method))
                    return true;
            }
            return false;
        }

        static void DiscardCancelledHeads()
        {
            while (s_Due.TryPeek(out var entry, out _) && entry.Cancelled) s_Due.Dequeue();
        }

        internal static void Run()
        {
            if (s_Entries.Count == 0)
            {
                if (s_Due.Count > 0) s_Due.Clear();
                s_QueueDirty = false;
                s_SyncedFirst = null;
                s_SyncedLast = null;
                return;
            }
            if (s_Due.Count != s_Entries.Count
                || !ReferenceEquals(s_Entries[0], s_SyncedFirst)
                || !ReferenceEquals(s_Entries[s_Entries.Count - 1], s_SyncedLast))
            {
                s_Due.Clear();
                for (int i = 0; i < s_Entries.Count; i++)
                    s_Due.Enqueue(s_Entries[i], Priority(s_Entries[i]));
                s_SyncedFirst = s_Entries[0];
                s_SyncedLast = s_Entries[s_Entries.Count - 1];
            }
            double now = UnityEngine.Time.TimeAsDoubleNoCheck;
            bool measured = Compat.InvokeTimingMeasured;
            long check = ++s_Check;
            bool touched = false;
            while (s_Due.TryPeek(out var e, out var priority) && !(priority.Time > now))
            {
                touched = true;
                s_Due.Dequeue();
                if (e.Cancelled || e.CreatedCheck == check) continue;
                if (e.Target.m_Destroyed) { e.Cancelled = true; continue; }
                // Non-finite deadlines remain pending until cancelled; they must not enter a
                // repeat traversal that cannot advance to a later deadline.
                if (measured && !double.IsFinite(e.Time)) continue;
                // Delivery walks the due calls in deadline order. A repeat inserted behind the
                // next pending call can be visited again; one inserted before it waits for the
                // next check. With a single late repeat this gives one call per check.
                DiscardCancelledHeads();
                bool hasNext = s_Due.TryPeek(out _, out var next);
                if (measured)
                {
                    if (e.Repeat > 0f)
                    {
                        e.Time += e.Repeat;
                        e.Sequence = ++s_Sequence;
                        if (hasNext && Comparer<(double, long)>.Default.Compare(Priority(e), next) >= 0)
                            s_Due.Enqueue(e, Priority(e));
                    }
                    else e.Cancelled = true;
                }
                if (e.Target.m_GameObject.activeInHierarchy)
                {
                    if (!Messaging.TryCall(e.Target, e.Method, null, out _))
                        Debug.LogError($"Trying to Invoke method: {e.Target.GetType().Name}.{e.Method} couldn't be called.", e.Target);
                }
                if (!measured)
                {
                    if (e.Repeat > 0f) e.Time += e.Repeat;
                    else e.Cancelled = true;
                }
            }
            if (!touched && !s_QueueDirty) return;
            s_QueueDirty = false;
            // Include repeats skipped by the traversal and calls scheduled by callbacks; discard
            // cancelled calls immediately, including ones with far-future deadlines.
            int write = 0;
            for (int i = 0; i < s_Entries.Count; i++)
                if (!s_Entries[i].Cancelled) s_Entries[write++] = s_Entries[i];
            if (write < s_Entries.Count) s_Entries.RemoveRange(write, s_Entries.Count - write);
            s_Due.Clear();
            for (int i = 0; i < s_Entries.Count; i++)
                s_Due.Enqueue(s_Entries[i], Priority(s_Entries[i]));
            s_SyncedFirst = s_Entries.Count > 0 ? s_Entries[0] : null;
            s_SyncedLast = s_Entries.Count > 0 ? s_Entries[s_Entries.Count - 1] : null;
        }

        internal static void Reset()
        {
            s_Entries.Clear();
            s_Due.Clear();
            s_Check = s_Sequence = 0;
            s_QueueDirty = false;
            s_SyncedFirst = null;
            s_SyncedLast = null;
        }

    }
}

namespace UnityEngine
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = Unbound.Runtime.Coroutines.YieldWrapperPacking)]
    public sealed partial class Coroutine : YieldInstruction
    {
        internal IntPtr m_Ptr;

        Coroutine() { }

        internal static Coroutine Create(IntPtr ptr) => new Coroutine { m_Ptr = ptr };

        ~Coroutine()
        {
            ReleaseCoroutine(m_Ptr);
        }

        static void ReleaseCoroutine(IntPtr ptr) => Unbound.Runtime.Coroutines.Release(ptr);

        internal static partial class BindingsMarshaller
        {
            public static IntPtr ConvertToNative(Coroutine coroutine) => coroutine.m_Ptr;
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = Unbound.Runtime.Coroutines.YieldWrapperPacking)]
    public partial class YieldInstruction
    {
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = Unbound.Runtime.Coroutines.YieldWrapperPacking)]
    public sealed partial class WaitForSeconds : YieldInstruction
    {
        internal float m_Seconds;

        public WaitForSeconds(float seconds)
        {
            m_Seconds = seconds;
        }
    }

    public sealed partial class WaitForFixedUpdate : YieldInstruction
    {
    }

    public sealed partial class WaitForEndOfFrame : YieldInstruction
    {
    }

    public abstract partial class CustomYieldInstruction : IEnumerator
    {
        public abstract bool keepWaiting { get; }

        [Unbound.EditorFaithful("Unity's answer: a custom yield instruction has no current value")]
        public object Current => null;

        public bool MoveNext() => keepWaiting;

        [Unbound.EditorFaithful("Unity's base Reset does nothing too")]
        public virtual void Reset() { }
    }

    public partial class WaitForSecondsRealtime : CustomYieldInstruction
    {
        public float waitTime { get; set; }

        float m_WaitUntilTime = -1f;

        public override bool keepWaiting
        {
            get
            {
                if (m_WaitUntilTime < 0f)
                    m_WaitUntilTime = Time.realtimeSinceStartup + waitTime;
                bool wait = Time.realtimeSinceStartup < m_WaitUntilTime;
                if (!wait) Reset();
                return wait;
            }
        }

        public WaitForSecondsRealtime(float time)
        {
            waitTime = time;
        }

        public override void Reset()
        {
            m_WaitUntilTime = -1f;
        }
    }

    public sealed partial class WaitUntil : CustomYieldInstruction
    {
        readonly Func<bool> m_Predicate;
        readonly Action m_TimeoutCallback;
        readonly WaitTimeoutMode m_TimeoutMode;
        readonly double m_MaxExecutionTime = -1;

        public override bool keepWaiting
        {
            get
            {
                if (m_MaxExecutionTime == -1)
                    return !m_Predicate();
                if (Unbound.Runtime.Coroutines.WaitTimeoutExpired(m_MaxExecutionTime, m_TimeoutMode, m_TimeoutCallback))
                    return false;
                return !m_Predicate();
            }
        }

        public WaitUntil(Func<bool> predicate)
        {
            m_Predicate = predicate;
        }

        public WaitUntil(Func<bool> predicate, TimeSpan timeout, Action onTimeout, WaitTimeoutMode timeoutMode = WaitTimeoutMode.Realtime)
            : this(predicate)
        {
            m_MaxExecutionTime = Unbound.Runtime.Coroutines.ComputeWaitTimeoutDeadline(timeout, onTimeout, timeoutMode);
            m_TimeoutCallback = onTimeout;
            m_TimeoutMode = timeoutMode;
        }
    }

    public sealed partial class WaitWhile : CustomYieldInstruction
    {
        readonly Func<bool> m_Predicate;
        readonly Action m_TimeoutCallback;
        readonly WaitTimeoutMode m_TimeoutMode;
        readonly double m_MaxExecutionTime = -1;

        public override bool keepWaiting
        {
            get
            {
                if (m_MaxExecutionTime == -1)
                    return m_Predicate();
                if (Unbound.Runtime.Coroutines.WaitTimeoutExpired(m_MaxExecutionTime, m_TimeoutMode, m_TimeoutCallback))
                    return false;
                return m_Predicate();
            }
        }

        public WaitWhile(Func<bool> predicate)
        {
            m_Predicate = predicate;
        }

        public WaitWhile(Func<bool> predicate, TimeSpan timeout, Action onTimeout, WaitTimeoutMode timeoutMode = WaitTimeoutMode.Realtime)
            : this(predicate)
        {
            m_MaxExecutionTime = Unbound.Runtime.Coroutines.ComputeWaitTimeoutDeadline(timeout, onTimeout, timeoutMode);
            m_TimeoutCallback = onTimeout;
            m_TimeoutMode = timeoutMode;
        }
    }

}
