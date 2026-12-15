using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Unbound.Runtime;

namespace UnityEngine
{
    /// <summary>A data object independent of GameObjects. Awake and OnEnable run when one is created
    /// or loaded; OnDisable and OnDestroy when it is destroyed.</summary>
    public partial class ScriptableObject : Object
    {
        bool m_Enabled;
        internal bool m_IsDestroying;

        public ScriptableObject()
        {
            // Direct `new` on ScriptableObject or a subclass warns and runs Awake/OnEnable inside
            // the base constructor after checking the main thread (Unity 6000.0.71f1,
            // tests/projects/objectnew). Engine creation paths (CreateInstance, deserialization,
            // cloning) pre-associate backing via ObjectConstruction so they skip this path.
            if (Compat.UncreatedObjectWrappersMeasured && !ObjectConstruction.Loading && !ObjectConstruction.TakeBacking(this))
            {
                CheckMainThreadCreation("ScriptableObject.ctor");
                var type = GetType();
                Debug.LogWarning($"{UnityTypeName(type)} must be instantiated using the ScriptableObject.CreateInstance method instead of new {type.Name}.");
                RunCreationCallbacks();
            }
        }

        [Obsolete("Use EditorUtility.SetDirty instead")]
        public void SetDirty()
        {
            if (this == null) throw new NullReferenceException();
            EditorHooks.Current.SetDirty(this);
        }

        public static ScriptableObject CreateInstance(string className)
        {
            MainThreadCheck.Check("CreateScriptableObjectInstanceFromName");
            var type = GameDomain.FindTypeByName(className);
            if (type != null && typeof(MonoBehaviour).IsAssignableFrom(type))
            {
                // A behaviour script by name (tests/projects/objecterrors).
                Log.Engine(LogType.Error, $"Instance of {className} couldn't be created. The script class needs to derive from ScriptableObject.", null);
                return null;
            }
            if (type == null || !typeof(ScriptableObject).IsAssignableFrom(type))
            {
                Debug.LogError($"Instance of {className} couldn't be created because there is no script with that name.");
                return null;
            }
            return CreateInstance(type);
        }

        /// <summary>No type gives none, quietly; a behaviour script type fails the cast to
        /// ScriptableObject; a type outside the engine's object classes and an abstract script
        /// class are refused with the engine's diagnostics (tests/projects/objecterrors).</summary>
        public static ScriptableObject CreateInstance(Type type)
        {
            MainThreadCheck.Check("CreateScriptableObjectInstanceFromType");
            if (type == null) return null;
            if (typeof(MonoBehaviour).IsAssignableFrom(type)) throw new InvalidCastException();
            if (!typeof(Object).IsAssignableFrom(type))
            {
                Log.Engine(LogType.Assert, $"'{type.FullName}' is missing the class attribute 'ExtensionOfNativeClass'!", null);
                Log.Engine(LogType.Warning, $"The class named '{type.FullName}' is not derived from MonoBehaviour or ScriptableObject!", null);
                return null;
            }
            if (type.IsAbstract && typeof(ScriptableObject).IsAssignableFrom(type))
            {
                // The engine reports it twice.
                for (int i = 0; i < 2; i++)
                    Log.Engine(LogType.Warning, $"The class named '{type.FullName}' is abstract. The script class can't be abstract!", null);
                return null;
            }
            var instance = CreateInstanceWithoutCallbacks(type);
            instance?.RunCreationCallbacks();
            return instance;
        }

        public static T CreateInstance<T>() where T : ScriptableObject => (T)CreateInstance(typeof(T));

        internal static ScriptableObject CreateInstanceWithoutCallbacks(Type type)
        {
            if (type == null || type.IsAbstract || !typeof(ScriptableObject).IsAssignableFrom(type))
            {
                Debug.LogError($"Instance of {type?.Name} couldn't be created because it is abstract or not a ScriptableObject.");
                return null;
            }
            try
            {
                using var construction = MainThreadCheck.Construct(type);
                return (ScriptableObject)Unbound.Runtime.ObjectConstruction.CreateScriptable(type);
            }
            catch (TargetInvocationException e)
            {
                throw e.InnerException ?? e;
            }
        }

        /// <summary>Awake then OnEnable, as for a new or loaded instance.</summary>
        internal void RunCreationCallbacks()
        {
            PrepareCreationCallbacks();
            Call("Awake");
            m_Enabled = true;
            Call("OnEnable");
        }

        internal virtual void PrepareCreationCallbacks() { }

        internal void RunDestroyCallbacks()
        {
            if (m_Enabled)
            {
                m_Enabled = false;
                Call("OnDisable");
            }
            Call("OnDestroy");
        }

        void Call(string message)
        {
            var method = FindMessage(GetType(), message);
            if (method == null) return;
            try
            {
                method.Invoke(this, null);
            }
            catch (TargetInvocationException e)
            {
                Debug.LogException(e.InnerException ?? e, this);
            }
        }

        static MethodInfo FindMessage(Type type, string name)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (var t = type; t != null && t != typeof(ScriptableObject); t = t.BaseType)
            {
                var m = t.GetMethod(name, flags, null, Type.EmptyTypes, null);
                if (m != null) return m;
            }
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = Unbound.Runtime.Coroutines.YieldWrapperPacking)]
    public partial class AsyncOperation : YieldInstruction
    {
        internal IntPtr m_Ptr;
        Action<AsyncOperation> m_completeCallback;

        static readonly ConditionalWeakTable<AsyncOperation, AsyncOperationState> s_UnmeasuredFallback =
            new ConditionalWeakTable<AsyncOperation, AsyncOperationState>();

        [Flags]
        internal enum OperationCapabilities { None = 0, Priority = 1, SceneActivation = 2 }

        public AsyncOperation() { }

        protected AsyncOperation(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return;
            InternalSetManagedObject(ptr, this);
            m_Ptr = ptr;
        }

        ~AsyncOperation()
        {
            InternalDestroy(m_Ptr);
        }

        static void InternalDestroy(IntPtr ptr) => AsyncOperationHandles.Release(ptr);

        static void InternalSetManagedObject(IntPtr ptr, AsyncOperation self) => AsyncOperationHandles.Attach(ptr);

        internal static partial class BindingsMarshaller
        {
            public static AsyncOperation ConvertToManaged(IntPtr ptr) => new AsyncOperation(ptr);
            public static IntPtr ConvertToNative(AsyncOperation asyncOperation) => asyncOperation.m_Ptr;
        }

        internal bool HasOperation => m_Ptr != IntPtr.Zero;

        internal AsyncOperationState TryGetState() => AsyncOperationHandles.Find(m_Ptr);

        internal TState TryGetState<TState>() where TState : AsyncOperationState => TryGetState() as TState;

        internal AsyncOperationState RequireState()
        {
            var state = AsyncOperationHandles.Find(m_Ptr);
            if (state != null) return state;
            if (Compat.UncreatedObjectWrappersMeasured) throw new NullReferenceException();
            return s_UnmeasuredFallback.GetOrCreateValue(this);
        }

        internal TState RequireState<TState>() where TState : AsyncOperationState => RequireState() as TState;

        internal void RequireOperation()
        {
            if (Compat.UncreatedObjectWrappersMeasured && m_Ptr == IntPtr.Zero) throw new NullReferenceException();
        }

        internal AsyncOperationState TryGetStateOrFallback() =>
            AsyncOperationHandles.Find(m_Ptr) ?? (!Compat.UncreatedObjectWrappersMeasured && s_UnmeasuredFallback.TryGetValue(this, out var s) ? s : null);

        internal bool IsDoneInternal
        {
            get => TryGetStateOrFallback()?.IsDone ?? false;
            set => RequireState().IsDone = value;
        }

        internal float ProgressInternal
        {
            get => TryGetStateOrFallback()?.Progress ?? 0f;
            set => RequireState().Progress = value;
        }

        internal Action OnAllowActivationInternal
        {
            get => TryGetStateOrFallback()?.OnAllowActivation;
            set => RequireState().OnAllowActivation = value;
        }

        internal CoroutineState WaiterInternal
        {
            get => TryGetStateOrFallback()?.Waiter;
            set => RequireState().Waiter = value;
        }

        internal static T Bind<T>(T operation, OperationCapabilities capabilities = OperationCapabilities.Priority,
            float completionProgress = 1f) where T : AsyncOperation =>
            BindState(operation, new AsyncOperationState(), capabilities, completionProgress);

        internal static T BindState<T>(T operation, AsyncOperationState state,
            OperationCapabilities capabilities = OperationCapabilities.Priority, float completionProgress = 1f) where T : AsyncOperation
        {
            var existing = AsyncOperationHandles.Find(operation.m_Ptr);
            if (existing != null)
            {
                existing.Capabilities = Compat.UncreatedObjectWrappersMeasured ? capabilities
                    : OperationCapabilities.Priority | OperationCapabilities.SceneActivation;
                existing.CompletionProgress = completionProgress;
                return operation;
            }
            if (s_UnmeasuredFallback.TryGetValue(operation, out var fallback))
            {
                state.IsDone = fallback.IsDone;
                state.Progress = fallback.Progress;
                state.AllowSceneActivation = fallback.AllowSceneActivation;
                state.OnAllowActivation = fallback.OnAllowActivation;
                state.Waiter = fallback.Waiter;
                state.Priority = fallback.Priority;
                s_UnmeasuredFallback.Remove(operation);
            }
            state.Capabilities = Compat.UncreatedObjectWrappersMeasured ? capabilities
                : OperationCapabilities.Priority | OperationCapabilities.SceneActivation;
            state.CompletionProgress = completionProgress;
            operation.m_Ptr = AsyncOperationHandles.Register(state);
            return operation;
        }

        public bool isDone
        {
            get
            {
                var state = RequireState();
                if (!state.IsDone && this is Networking.UnityWebRequestAsyncOperation uwr && uwr.webRequest != null)
                {
                    _ = uwr.webRequest.isDone;
                }
                return state.IsDone;
            }
        }

        public float progress
        {
            get
            {
                var state = RequireState();
                return Compat.UncreatedObjectWrappersMeasured ? state.Progress : state.IsDone ? 1f : state.Progress;
            }
        }

        public int priority
        {
            get
            {
                var state = RequireState();
                return (state.Capabilities & OperationCapabilities.Priority) != 0 ? state.Priority : 0;
            }
            set
            {
                var state = RequireState();
                if ((state.Capabilities & OperationCapabilities.Priority) != 0) state.Priority = value;
            }
        }

        public bool allowSceneActivation
        {
            get
            {
                var state = RequireState();
                return (state.Capabilities & OperationCapabilities.SceneActivation) == 0 || state.AllowSceneActivation;
            }
            set
            {
                var state = RequireState();
                if ((state.Capabilities & OperationCapabilities.SceneActivation) == 0) return;
                bool changed = !state.AllowSceneActivation && value;
                state.AllowSceneActivation = value;
                if (changed) state.OnAllowActivation?.Invoke();
            }
        }

        /// <summary>Raised when the operation completes; a handler added after completion runs at once.</summary>
        public event Action<AsyncOperation> completed
        {
            add
            {
                if (RequireState().IsDone) value(this);
                else m_completeCallback += value;
            }
            remove => m_completeCallback -= value;
        }

        internal void InvokeCompletionEvent()
        {
            if (m_completeCallback != null)
            {
                m_completeCallback(this);
                m_completeCallback = null;
            }
        }

        internal void Complete()
        {
            var state = RequireState();
            if (state.IsDone) return;
            state.IsDone = true;
            state.Progress = Compat.UncreatedObjectWrappersMeasured ? state.CompletionProgress : 1f;
            var waiter = state.Waiter;
            state.Waiter = null;
            if (waiter != null) Unbound.Runtime.Coroutines.Resume(waiter, this);
            var handlers = m_completeCallback;
            m_completeCallback = null;
            if (handlers != null)
            {
                try { handlers(this); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        internal static AsyncOperation Completed()
        {
            var op = Bind(new AsyncOperation());
            var state = op.RequireState();
            state.IsDone = true;
            state.Progress = 1f;
            return op;
        }
    }
}

namespace Unbound.Runtime
{
    using UnityEngine;

    /// <summary>Runtime state for a bound <see cref="AsyncOperation"/>, keyed by <see cref="AsyncOperation.m_Ptr"/>.</summary>
    internal class AsyncOperationState
    {
        internal bool IsDone;
        internal float Progress;
        internal bool AllowSceneActivation = true;
        internal Action OnAllowActivation;
        /// <summary>The first coroutine that yielded the operation while it ran: it resumes when the
        /// operation completes, before the completed handlers; others yielding it resume at their
        /// next coroutine point (measured: tests/projects/navbaked resume.*).</summary>
        internal CoroutineState Waiter;
        internal int Priority;
        internal float CompletionProgress = 1f;
        internal AsyncOperation.OperationCapabilities Capabilities =
            AsyncOperation.OperationCapabilities.Priority | AsyncOperation.OperationCapabilities.SceneActivation;
        internal int RefCount = 1;
    }

    internal static class AsyncOperationHandles
    {
        static readonly object s_Lock = new object();
        static readonly Dictionary<IntPtr, AsyncOperationState> s_ByPtr = new Dictionary<IntPtr, AsyncOperationState>();
        static long s_NextHandle = 1;

        internal static IntPtr Register(AsyncOperationState state)
        {
            lock (s_Lock)
            {
                var handle = new IntPtr(s_NextHandle++);
                state.RefCount = 1;
                s_ByPtr[handle] = state;
                return handle;
            }
        }

        internal static AsyncOperationState Find(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return null;
            lock (s_Lock)
                return s_ByPtr.TryGetValue(ptr, out var state) ? state : null;
        }

        internal static void Attach(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return;
            lock (s_Lock)
                if (s_ByPtr.TryGetValue(ptr, out var state)) state.RefCount++;
        }

        internal static void Release(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return;
            lock (s_Lock)
            {
                if (!s_ByPtr.TryGetValue(ptr, out var state)) return;
                if (--state.RefCount <= 0) s_ByPtr.Remove(ptr);
            }
        }
    }
}
