using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;
using UnityEngine;

namespace Unbound.Runtime.Jobs
{
    /// <summary>What CreateJobReflectionData returns a pointer to: the job type and its function.</summary>
    internal sealed class JobReflection
    {
        public Type Wrapper;
        public Type User;
        public Delegate Execute;
        public JobSystem.Invoker Invoke;
        public JobLayout Layout;
        /// <summary>The name in Unity's messages: <c>Namespace.Outer:Inner</c>.</summary>
        public string Name;
        public int Size;
    }

    /// <summary>A scheduled job, a combination of dependencies, until it is synced. Its native side
    /// (<see cref="Id"/>, crates/unbound-jobs) runs it; its callbacks get <see cref="Self"/>.</summary>
    internal sealed unsafe class JobRecord
    {
        /// <summary>The native job's handle (<c>JobHandle.jobGroup</c>), 0 until it is scheduled.</summary>
        public ulong Id;
        public GCHandle Self;
        public string Name;
        public JobReflection Reflection;
        public byte* Data;
        public IntPtr AdditionalData;
        public IntPtr BufferRangePatchData;
        public readonly List<JobRecord> Dependencies = new List<JobRecord>(2);
        internal int RefCount;
        /// <summary>The job's ranges (parallel jobs): a JobRanges, then per job index its element
        /// range, then per job index the next batch it will take.</summary>
        public JobRanges* Ranges;
        public int Participants = 1;
        bool m_Held;
        /// <summary>Kept batched over flushes (an engine job preparing its native inputs).</summary>
        public bool Held
        {
            get => m_Held;
            set
            {
                m_Held = value;
                JobSystem.UpdateHold(this);
            }
        }
        public bool Parallel;
        public bool Transform;
        public bool TransformReadOnly;
        public bool Done => JobSystem.IsDone(this);
        internal int m_SyncState;
        public bool Synced => Volatile.Read(ref m_SyncState) == 2;
        internal bool InBeforeStart;
        /// <summary>Preparing it threw: its participants do nothing.</summary>
        public bool PrepareFailed;
        public readonly List<Safety.Node> Nodes = new List<Safety.Node>();
        public readonly List<Safety.Shadow> Shadows = new List<Safety.Shadow>();
        /// <summary>Containers to deallocate after the job ([DeallocateOnJobCompletion]).</summary>
        public readonly List<(IntPtr Buffer, Allocator Allocator, AtomicSafetyHandle Safety)> Deallocations = new List<(IntPtr, Allocator, AtomicSafetyHandle)>();
        public Action OnFinished;
        /// <summary>Main-thread work due before the job starts, run once when it is flushed or run
        /// (a particle job's copy of its system's particles, see <see cref="JobSystem.SetBeforeStart"/>).</summary>
        public Action BeforeStart;
        /// <summary>Set once the job's data and ranges are final (deferred arrays and lengths read).</summary>
        public int Prepared;
        /// <summary>The list whose length a deferred parallel-for job iterates (its UnsafeList).</summary>
        public void* DeferredList;
        public int DeferredBatchSize;

        public JobHandle Handle => new JobHandle { jobGroup = Id, version = 1 };
    }

    /// <summary>
    /// Unity's job system: jobs scheduled from the main thread wait in a batch until
    /// ScheduleBatchedJobs (or Complete/IsCompleted) flushes it, then run on the job workers in
    /// dependency order; Complete runs what it waits for on the calling thread when no worker has
    /// started it. The scheduling and the workers are native (crates/unbound-jobs, through
    /// <see cref="JobsApi"/>); this side holds the jobs' data, ranges and safety state. Parallel-for
    /// jobs split into batches the participants take and steal. The safety system's state of a job
    /// is released when it is synced (Complete).
    /// </summary>
    internal static unsafe partial class JobSystem
    {
        internal delegate void Invoker(Delegate function, IntPtr data, IntPtr additional, IntPtr bufferRangePatchData, IntPtr ranges, int jobIndex);

        static readonly object s_RecordsLock = new object();
        static readonly Dictionary<ulong, JobRecord> s_Records = new Dictionary<ulong, JobRecord>(64);
        static readonly object s_RecordPoolLock = new object();
        static readonly Stack<JobRecord> s_RecordPool = new Stack<JobRecord>(32);
        const int MaxPooledRecords = 1024;
        static readonly List<JobRecord> s_ReclaimScratch = new List<JobRecord>();
        static int s_PendingTransformJobs;
        [ThreadStatic] static List<JobRecord> t_CombineScratch;
        [ThreadStatic] static List<JobHandle> t_PendingTransforms;
        [ThreadStatic] static bool t_SyncingTransforms;
        [ThreadStatic] static bool t_RunningBeforeStart;

        /// <summary>The logical processors (SystemInfo.processorCount), as the workers count them.</summary>
        internal static int ProcessorCount => s_Api != null ? Api->ProcessorCount() : Math.Max(1, Environment.ProcessorCount);

        /// <summary>Unity's worker count: one per core but the main thread's.</summary>
        internal static int MaximumWorkers => s_Api != null ? Api->MaxWorkers() : Math.Max(1, Environment.ProcessorCount - 1);

        /// <summary>Thread indices: the main thread (0), the workers, and Unity's four background workers.</summary>
        internal static int ThreadIndexCount => MaximumWorkers + 5;

        internal static int ActiveWorkers
        {
            get => s_Api != null ? Api->WorkerCount() : 0;
            set
            {
                if (s_Api != null) Api->SetWorkerCount(value);
            }
        }

        [ThreadStatic] static JobRecord t_Executing;
        [ThreadStatic] static int t_ThreadIndex;
        [ThreadStatic] static Safety.TempScope t_JobScope;
        [ThreadStatic] static Stack<Safety.TempScope> t_FreeJobScopes;

        internal static bool IsExecutingJob
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => MainThreadCheck.t_JobDepth > 0;
        }

        internal static AnimationJobScope AnimationJob() => new AnimationJobScope(Compat.MainThreadContextsMeasured);

        internal readonly ref struct AnimationJobScope
        {
            readonly bool m_Entered;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal AnimationJobScope(bool entered)
            {
                m_Entered = entered;
                if (entered) MainThreadCheck.EnterJob();
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Dispose() { if (m_Entered) MainThreadCheck.ExitJob(); }
        }
        internal static int ThreadIndex => t_Executing != null ? t_ThreadIndex : 0;

        /// <summary>The temp memory scope of the job executing on this thread.</summary>
        internal static Safety.TempScope CurrentTempScope => t_Executing != null ? t_JobScope : null;

        // ------------------------------------------------------------------ reflection data

        internal static IntPtr CreateReflectionData(Type wrapperJobType, Type userJobType, object managedJobFunction0)
        {
            if (wrapperJobType == null) throw new ArgumentNullException("wrapperJobType");
            if (userJobType == null) throw new ArgumentNullException("userJobType");
            Delegate function = null;
            Invoker invoker = null;
            if (managedJobFunction0 != null)
            {
                if (managedJobFunction0 is not Delegate d)
                    throw new ArgumentException("managedJobFunction0 must be a delegate", nameof(managedJobFunction0));
                function = d;
                invoker = RuntimeFeature.IsDynamicCodeSupported ? InvokerFor(d.GetType()) : InvokerForNoDynamicCode(d);
            }
            return RegisterReflectionData(wrapperJobType, userJobType, UnsafeUtility.SizeOf(wrapperJobType), function, invoker);
        }

        /// <summary>Generic fast path for UnityEngine's built-in job producers: avoids reflection
        /// SizeOf(Type) and DynamicMethod codegen on both CoreCLR and NativeAOT.</summary>
        internal static IntPtr CreateReflectionData<T>(Type userJobType, Delegate managedJobFunction0, Invoker directInvoker) where T : struct
        {
            if (userJobType == null) throw new ArgumentNullException(nameof(userJobType));
            int size = UnsafeUtility.SizeOf<T>();
            UnsafeUtility.RegisterSize(typeof(T), size);
            return RegisterReflectionData(typeof(T), userJobType, size, managedJobFunction0, directInvoker);
        }

        static IntPtr RegisterReflectionData(Type wrapperJobType, Type userJobType, int size, Delegate execute, Invoker invoke)
        {
            var reflection = new JobReflection
            {
                Wrapper = wrapperJobType,
                User = userJobType,
                Name = JobName(userJobType),
                Size = size,
                Layout = JobLayout.For(wrapperJobType),
                Execute = execute,
                Invoke = invoke,
            };
            var handle = GCHandle.Alloc(reflection);
            lock (s_ReflectionLock) s_ReflectionHandles.Add(handle);
            return GCHandle.ToIntPtr(handle);
        }

        static readonly object s_ReflectionLock = new object();
        static readonly List<GCHandle> s_ReflectionHandles = new List<GCHandle>();

        internal static void ClearDomainState(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            HashSet<IntPtr> freed = null;
            List<GCHandle> toFree = null;
            lock (s_ReflectionLock)
            {
                for (int i = s_ReflectionHandles.Count - 1; i >= 0; i--)
                {
                    var handle = s_ReflectionHandles[i];
                    if (!handle.IsAllocated) { s_ReflectionHandles.RemoveAt(i); continue; }
                    if (handle.Target is JobReflection r
                        && (GameDomain.BelongsTo(r.Wrapper, oldContext)
                            || GameDomain.BelongsTo(r.User, oldContext)
                            || GameDomain.BelongsTo(r.Execute, oldContext)))
                    {
                        (freed ??= new HashSet<IntPtr>()).Add(GCHandle.ToIntPtr(handle));
                        (toFree ??= new List<GCHandle>()).Add(handle);
                        s_ReflectionHandles.RemoveAt(i);
                    }
                }
            }
            if (freed != null)
                Unity.Burst.LowLevel.BurstCompilerService.ZeroSharedPointers(freed);
            if (toFree != null)
                for (int i = 0; i < toFree.Count; i++)
                    if (toFree[i].IsAllocated) toFree[i].Free();
            foreach (var key in s_Invokers.Keys)
                if (GameDomain.BelongsTo(key, oldContext))
                    s_Invokers.TryRemove(key, out _);
            JobLayout.ClearDomainState(oldContext);
        }

        static JobReflection Reflection(IntPtr reflectionData)
        {
            if (reflectionData == IntPtr.Zero) throw new InvalidOperationException("Reflection data was not set up by an Initialize() call.");
            return (JobReflection)GCHandle.FromIntPtr(reflectionData).Target;
        }

        /// <summary>Unity's name for a job type in messages: its declaring types and its name
        /// separated by ':', without namespace or generic arity.</summary>
        static string JobName(Type type)
        {
            var name = type.Name;
            int tick = name.IndexOf('`');
            if (tick >= 0) name = name.Substring(0, tick);
            for (var outer = type.DeclaringType; outer != null; outer = outer.DeclaringType)
            {
                var outerName = outer.Name;
                tick = outerName.IndexOf('`');
                if (tick >= 0) outerName = outerName.Substring(0, tick);
                name = outerName + ":" + name;
            }
            return name;
        }

        static readonly ConcurrentDictionary<Type, Invoker> s_Invokers = new ConcurrentDictionary<Type, Invoker>();

        static MethodInfo ValidateJobDelegateSignature(Type delegateType)
        {
            var invoke = delegateType.GetMethod("Invoke");
            var parameters = invoke?.GetParameters();
            if (invoke == null || invoke.ReturnType != typeof(void) || parameters == null || parameters.Length != 5 || !parameters[0].ParameterType.IsByRef ||
                parameters[1].ParameterType != typeof(IntPtr) || parameters[2].ParameterType != typeof(IntPtr) ||
                parameters[3].ParameterType != typeof(JobRanges).MakeByRefType() || parameters[4].ParameterType != typeof(int))
                throw new InvalidOperationException($"Unbound: the job function {delegateType} does not have the signature void (ref T, IntPtr, IntPtr, ref JobRanges, int) the job system calls");
            return invoke;
        }

        /// <summary>Calls a job function delegate <c>(ref T data, IntPtr, IntPtr, ref JobRanges, int)</c>
        /// with pointers, as the native side does.</summary>
        static Invoker InvokerFor(Type delegateType) => s_Invokers.GetOrAdd(delegateType, type =>
        {
            var invoke = ValidateJobDelegateSignature(type);
            var method = new DynamicMethod("InvokeJob", typeof(void),
                new[] { typeof(Delegate), typeof(IntPtr), typeof(IntPtr), typeof(IntPtr), typeof(IntPtr), typeof(int) }, typeof(JobSystem).Module, true);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, type);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldarg_S, (byte)4);
            il.Emit(OpCodes.Ldarg_S, (byte)5);
            il.Emit(OpCodes.Callvirt, invoke);
            il.Emit(OpCodes.Ret);
            return (Invoker)method.CreateDelegate(typeof(Invoker));
        });

        /// <summary>NativeAOT-compatible job delegate invoker without DynamicMethod: invokes the static
        /// job function's managed entry point directly with byref arguments passed as pointers.</summary>
        internal static Invoker InvokerForNoDynamicCode(Delegate function)
        {
            if (function == null) throw new ArgumentNullException(nameof(function));
            ValidateJobDelegateSignature(function.GetType());
            if (function.Target != null || !function.Method.IsStatic || function.GetInvocationList().Length != 1)
                throw new NotSupportedException($"Unbound: job function {function.GetType()} must be a single static method under NativeAOT");
            IntPtr fnPtr = function.Method.MethodHandle.GetFunctionPointer();
            if (fnPtr == IntPtr.Zero || (fnPtr.ToInt64() & 0x3) != 0)
                throw new NotSupportedException($"Unbound: job function {function.GetType()} returned unsupported function pointer 0x{fnPtr.ToInt64():x} under NativeAOT");
            var rawPtr = (delegate*<IntPtr, IntPtr, IntPtr, IntPtr, int, void>)fnPtr;
            return (_, data, additional, patch, ranges, jobIndex) => rawPtr(data, additional, patch, ranges, jobIndex);
        }

        // ------------------------------------------------------------------ handles

        static JobRecord TryFindAndRetain(in JobHandle handle)
        {
            if (handle.jobGroup == 0) return null;
            lock (s_RecordsLock)
            {
                if (!s_Records.TryGetValue(handle.jobGroup, out var record)) return null;
                Interlocked.Increment(ref record.RefCount);
                return record;
            }
        }

        /// <summary>The unsynced job of a handle, or null. Only for engine internals that own
        /// the newly-scheduled handle before returning it.</summary>
        internal static JobRecord RecordOf(JobHandle handle)
        {
            if (handle.jobGroup == 0) return null;
            lock (s_RecordsLock)
                return s_Records.TryGetValue(handle.jobGroup, out var record) ? record : null;
        }

        internal static bool IsSynced(JobHandle handle)
        {
            var record = TryFindAndRetain(handle);
            if (record == null) return true;
            try { return record.Synced; }
            finally { ReleaseRecordRef(record); }
        }

        /// <summary>A caller's job is synced once completed; a combination of its jobs once the
        /// jobs it combines are (a caller need not complete the combined handle itself).</summary>
        internal static bool IsSyncedOrCombineOfSynced(JobHandle handle)
        {
            var record = TryFindAndRetain(handle);
            if (record == null) return true;
            try { return IsSyncedOrCombineOfSynced(record); }
            finally { ReleaseRecordRef(record); }
        }

        static bool IsSyncedOrCombineOfSynced(JobRecord record)
        {
            if (record == null || record.Synced) return true;
            if (record.Reflection != null || !record.Done) return false;
            var deps = record.Dependencies;
            for (int i = 0; i < deps.Count; i++)
                if (!IsSyncedOrCombineOfSynced(deps[i])) return false;
            return true;
        }

        /// <summary>Whether <paramref name="dependency"/> is <paramref name="of"/>'s job or one of
        /// its (transitive) dependencies, or <paramref name="dependency"/> is already synced.</summary>
        internal static bool IsDependencyOrSynced(JobHandle of, JobHandle dependency)
        {
            if (dependency.jobGroup == 0 || dependency.jobGroup == of.jobGroup) return true;
            var depRecord = TryFindAndRetain(dependency);
            if (depRecord == null) return true;
            try
            {
                if (depRecord.Synced) return true;
                var ofRecord = TryFindAndRetain(of);
                if (ofRecord == null) return false;
                try { return IsDependency(ofRecord, depRecord); }
                finally { ReleaseRecordRef(ofRecord); }
            }
            finally { ReleaseRecordRef(depRecord); }
        }

        internal static bool IsDependency(JobRecord of, JobRecord job)
        {
            if (of == null) return false;
            if (of == job) return true;
            var deps = of.Dependencies;
            for (int i = 0; i < deps.Count; i++)
                if (IsDependency(deps[i], job)) return true;
            return false;
        }

        internal static JobHandle Combine(JobHandle* handles, int count)
        {
            var dependencies = t_CombineScratch ??= new List<JobRecord>();
            dependencies.Clear();
            try
            {
                for (int i = 0; i < count; i++)
                {
                    var record = TryFindAndRetain(handles[i]);
                    if (record == null) continue;
                    if (!record.Synced && !dependencies.Contains(record))
                        dependencies.Add(record);
                    else
                        ReleaseRecordRef(record);
                }
                int depCount = dependencies.Count;
                if (depCount == 0) return default;
                if (depCount == 1) return dependencies[0].Handle;
                var combined = RentRecord("CombineDependencies", null);
                for (int i = 0; i < depCount; i++) combined.Dependencies.Add(dependencies[i]);
                dependencies.Clear();
                try
                {
                    if (depCount <= 64)
                    {
                        ulong* ids = stackalloc ulong[depCount];
                        for (int i = 0; i < depCount; i++) ids[i] = combined.Dependencies[i].Id;
                        combined.Id = Api->Combine(GCHandle.ToIntPtr(combined.Self), ids, depCount);
                    }
                    else
                    {
                        var ids = new ulong[depCount];
                        for (int i = 0; i < depCount; i++) ids[i] = combined.Dependencies[i].Id;
                        fixed (ulong* p = ids) combined.Id = Api->Combine(GCHandle.ToIntPtr(combined.Self), p, depCount);
                    }
                    var handle = combined.Handle;
                    lock (s_RecordsLock) s_Records[combined.Id] = combined;
                    return handle;
                }
                catch
                {
                    CleanupUnregisteredRecord(combined);
                    throw;
                }
            }
            finally
            {
                for (int i = 0; i < dependencies.Count; i++) ReleaseRecordRef(dependencies[i]);
                dependencies.Clear();
            }
        }

        static JobRecord RentRecord(string name, JobReflection reflection)
        {
            JobRecord record;
            lock (s_RecordPoolLock)
                record = s_RecordPool.Count > 0 ? s_RecordPool.Pop() : null;
            if (record == null)
            {
                record = new JobRecord();
                record.Self = GCHandle.Alloc(record);
            }
            record.Id = 0;
            record.Name = name;
            record.Reflection = reflection;
            record.Data = null;
            record.AdditionalData = IntPtr.Zero;
            record.BufferRangePatchData = IntPtr.Zero;
            record.Ranges = null;
            record.Participants = 1;
            record.Held = false;
            record.Parallel = false;
            record.Transform = false;
            record.TransformReadOnly = false;
            record.m_SyncState = 0;
            record.InBeforeStart = false;
            record.PrepareFailed = false;
            record.OnFinished = null;
            record.BeforeStart = null;
            record.Prepared = 0;
            record.DeferredList = null;
            record.DeferredBatchSize = 0;
            record.Dependencies.Clear();
            record.Nodes.Clear();
            record.Shadows.Clear();
            record.Deallocations.Clear();
            record.RefCount = 1;
            return record;
        }

        static void AddDependency(JobRecord parent, JobRecord dependency)
        {
            Interlocked.Increment(ref dependency.RefCount);
            parent.Dependencies.Add(dependency);
        }

        const int PooledRangesMaxJobs = 32;
        const int PooledRangesMaxCount = 64;
        static readonly object s_RangesPoolLock = new object();
        static readonly IntPtr[] s_RangesPool = new IntPtr[PooledRangesMaxCount];
        static int s_RangesPoolCount;

        static JobRanges* RentRanges(int n)
        {
            if (n <= PooledRangesMaxJobs)
            {
                IntPtr ptr = IntPtr.Zero;
                lock (s_RangesPoolLock)
                {
                    if (s_RangesPoolCount > 0)
                        ptr = s_RangesPool[--s_RangesPoolCount];
                }
                if (ptr != IntPtr.Zero)
                {
                    var ranges = (JobRanges*)ptr;
                    *ranges = default;
                    return ranges;
                }
            }
            int allocJobs = n <= PooledRangesMaxJobs ? PooledRangesMaxJobs : n;
            return (JobRanges*)NativeMemory.AllocZeroed((nuint)(sizeof(JobRanges) + 4 * 3 * allocJobs));
        }

        static void ReturnRanges(JobRanges* ranges)
        {
            if (ranges == null) return;
            if (ranges->NumJobs <= PooledRangesMaxJobs)
            {
                lock (s_RangesPoolLock)
                {
                    if (s_RangesPoolCount < PooledRangesMaxCount)
                    {
                        s_RangesPool[s_RangesPoolCount++] = (IntPtr)ranges;
                        return;
                    }
                }
            }
            NativeMemory.Free(ranges);
        }

        static void CleanupUnregisteredRecord(JobRecord record)
        {
            Safety.JobSynced(record);
            if (record.Data != null) NativeMemory.AlignedFree(record.Data);
            record.Data = null;
            ReturnRanges(record.Ranges);
            record.Ranges = null;
            if (record.BufferRangePatchData != IntPtr.Zero) NativeMemory.Free((void*)record.BufferRangePatchData);
            record.BufferRangePatchData = IntPtr.Zero;
            if (record.AdditionalData != IntPtr.Zero && record.Transform)
                TransformAccessArrayData.ReleaseJobData(record.AdditionalData);
            record.AdditionalData = IntPtr.Zero;
            ReleaseRecordRef(record);
        }

        static void ReleaseRecordRef(JobRecord record)
        {
            if (Interlocked.Decrement(ref record.RefCount) != 0) return;
            ulong id = record.Id;
            record.Id = 0;
            if (id != 0) Api->Release(id);
            for (int i = 0; i < record.Dependencies.Count; i++) ReleaseRecordRef(record.Dependencies[i]);
            record.Dependencies.Clear();
            record.Name = null;
            record.Reflection = null;
            record.OnFinished = null;
            record.BeforeStart = null;
            record.Nodes.Clear();
            record.Shadows.Clear();
            record.Deallocations.Clear();
            lock (s_RecordPoolLock)
            {
                if (s_RecordPool.Count < MaxPooledRecords)
                {
                    s_RecordPool.Push(record);
                    return;
                }
            }
            if (record.Self.IsAllocated) record.Self.Free();
        }

        /// <summary>Hands a checked and prepared job to the native batch and returns its handle.</summary>
        static JobHandle Register(JobRecord record)
        {
            ulong dependency = record.Dependencies.Count != 0 ? record.Dependencies[0].Id : 0;
            record.Id = Api->Schedule(GCHandle.ToIntPtr(record.Self), dependency);
            var handle = record.Handle;
            if (record.Transform) Interlocked.Increment(ref s_PendingTransformJobs);
            lock (s_RecordsLock) s_Records[record.Id] = record;
            return handle;
        }

        // ------------------------------------------------------------------ scheduling

        internal enum Kind
        {
            Single,
            ParallelFor,
            Transform,
            TransformReadOnly,
        }

        /// <summary>A parallel-for over the length a list has when the job starts.</summary>
        internal static JobHandle ScheduleDeferred(ref JobsUtility.JobScheduleParameters parameters, int innerloopBatchCount, void* listData, void* listSafety)
        {
            // The job reads the list's length when it starts: it is one of the list's readers.
            var safety = listSafety != null ? *(AtomicSafetyHandle*)listSafety : default;
            return Schedule(ref parameters, Kind.ParallelFor, 0, innerloopBatchCount, default, listData, safety);
        }

        /// <summary>Schedules a job. Its Execute gets as additional data the transforms' job data
        /// (transform jobs), the deferred list (deferred parallel-for jobs, as Unity passes it) or
        /// <paramref name="additionalData"/>, which the caller owns.</summary>
        /// <summary>The containers a Schedule checks, reused by the thread's next Schedule.</summary>
        [ThreadStatic] static List<(JobLayout.Container Container, int Offset, AtomicSafetyHandle Handle)> t_ScheduleHandles;

        internal static JobHandle Schedule(ref JobsUtility.JobScheduleParameters parameters, Kind kind, int arrayLength, int innerloopBatchCount, IntPtr transforms = default, void* deferredList = null, AtomicSafetyHandle deferredListSafety = default, void* additionalData = null)
        {
            var reflection = Reflection(parameters.ReflectionData);
            if (reflection.Invoke == null)
                throw new InvalidOperationException($"Unbound: {reflection.Name} is a job Unity runs in native engine code, which Unbound does not implement");
            var mode = (ScheduleMode)parameters.ScheduleMode;
            var layout = reflection.Layout;
            // Zero-length parallel-for and transform jobs without [DeallocateOnJobCompletion]
            // return their dependency immediately without validating containers or scheduling
            // work (matches the Unity 6000.0.71f1 Editor).
            if (!layout.HasDeallocateOnCompletion)
            {
                bool zeroLength = (kind == Kind.ParallelFor && deferredList == null && arrayLength == 0) ||
                    ((kind == Kind.Transform || kind == Kind.TransformReadOnly) && TransformAccessArrayData.From(transforms).Count == 0);
                if (zeroLength)
                {
                    if (mode == ScheduleMode.Run)
                    {
                        if (parameters.Dependency.jobGroup != 0) Complete(parameters.Dependency);
                        return default;
                    }
                    return parameters.Dependency;
                }
            }
            if (layout.Error != null) throw new InvalidOperationException(layout.Error);
            var dependency = TryFindAndRetain(parameters.Dependency);
            try
            {
                var activeDependency = dependency != null && !dependency.Synced ? dependency : null;
                bool parallel = mode != ScheduleMode.Single && kind != Kind.Single && mode != ScheduleMode.Run;
                var source = (byte*)parameters.JobDataPtr;

                // The containers: valid, not temp memory, not aliased, not used by a job this one does not depend on.
                // Schedule runs no user code: the thread's list is free.
                var handles = t_ScheduleHandles ??= new List<(JobLayout.Container Container, int Offset, AtomicSafetyHandle Handle)>();
                handles.Clear();
                foreach (var container in layout.Containers)
                {
                    foreach (int offset in container.Handles)
                    {
                        var handle = *(AtomicSafetyHandle*)(source + offset);
                        var type = Safety.TypeName(handle.staticSafetyId);
                        if (handle.versionNode == IntPtr.Zero)
                            throw new InvalidOperationException($"The {type} {container.Path} has not been assigned or constructed. All containers must be valid when scheduling a job.");
                        if (!Safety.IsAlive(handle))
                            throw new InvalidOperationException($"The {type} {container.Path} has been deallocated. All containers must be valid when scheduling a job.");
                        if (Safety.IsTemp(handle))
                            throw new InvalidOperationException($"The {type} {container.Path} is allocated with Temp memory. Temp memory containers cannot be used when scheduling a job, use TempJob instead.");
                        if (Safety.IsNested(handle))
                            throw new InvalidOperationException($"The {type} {container.Path} contains nested native containers. Nested native containers are illegal in jobs.");
                        // Matches the Unity 6000.0.71f1 Editor (tests/projects/meshdatajobs acquired.job).
                        if ((container.Access & ContainerAccess.Write) != 0 && Safety.IsReadOnlyView(handle))
                            throw new InvalidOperationException($"The {type} {container.Path} must be marked [ReadOnly] in the job {reflection.Name}, because the container itself is marked read only.");
                        if (parallel && (container.Access & ContainerAccess.Write) != 0 && !container.DisableParallelForRestriction &&
                            !container.AtomicWriteOnly && (!container.SupportsMinMax || container.MinOffset < 0))
                            throw new InvalidOperationException($"{container.Path} is not declared [ReadOnly] in a IJobParallelFor job. The container does not support parallel writing. Please use a more suitable container type.");
                        foreach (var other in handles)
                        {
                            if (other.Handle.versionNode != handle.versionNode) continue;
                            if ((other.Container.Access & ContainerAccess.Write) == 0 && (container.Access & ContainerAccess.Write) == 0) continue;
                            var (writer, second) = (other.Container.Access & ContainerAccess.Write) != 0 ? (other.Container, container) : (container, other.Container);
                            throw new InvalidOperationException($"The writeable {type} {writer.Path} is the same {type} as {second.Path}, two containers may not be the same (aliasing).");
                        }
                        handles.Add((container, offset, handle));
                    }
                }
                if (deferredListSafety.versionNode != IntPtr.Zero)
                {
                    if (!Safety.IsAlive(deferredListSafety))
                        throw new InvalidOperationException($"The {Safety.TypeName(deferredListSafety.staticSafetyId)} the job's length is deferred to has been deallocated. All containers must be valid when scheduling a job.");
                    handles.Add((new JobLayout.Container { Path = reflection.User.Name + ".<deferred list>", Access = ContainerAccess.Read }, -1, deferredListSafety));
                }
                var record = RentRecord(reflection.Name, reflection);
                JobHandle jobHandle;
                int participants;
                bool registered = false;
                try
                {
                    foreach (var (container, _, handle) in handles)
                    {
                        var error = Safety.CheckSchedule(handle, record, (container.Access & ContainerAccess.Write) != 0, reflection.Name,
                            Safety.TypeName(handle.staticSafetyId), container.Path, dependency);
                        if (error != null)
                            throw new InvalidOperationException(error);
                    }
                    if (activeDependency != null) AddDependency(record, activeDependency);

                    // The job's own copy of its data, its containers patched for it.
                    int size = Math.Max(reflection.Size, 1);
                    record.Data = (byte*)NativeMemory.AlignedAlloc((nuint)size, 16);
                    Buffer.MemoryCopy(source, record.Data, size, reflection.Size);
                    foreach (int offset in layout.NullOnSchedule) *(IntPtr*)(record.Data + offset) = IntPtr.Zero;
                    foreach (var container in layout.Unchecked)
                    {
                        AtomicSafetyHandle firstHandle = default;
                        foreach (int offset in container.Handles)
                        {
                            ref var handle = ref *(AtomicSafetyHandle*)(record.Data + offset);
                            if (firstHandle.versionNode == IntPtr.Zero) firstHandle = handle;
                            if (handle.versionNode != IntPtr.Zero && Safety.IsAlive(handle)) Safety.PatchForJob(ref handle, record, ContainerAccess.ReadWrite, 0);
                        }
                        if (container.DeallocateOnCompletion && container.BufferOffset >= 0 && container.AllocatorOffset >= 0)
                        {
                            var buffer = *(IntPtr*)(source + container.BufferOffset);
                            var allocator = *(Allocator*)(source + container.AllocatorOffset);
                            if (buffer != IntPtr.Zero && allocator > Allocator.None)
                                record.Deallocations.Add((buffer, allocator, firstHandle));
                        }
                    }
                    foreach (var (container, offset, handle) in handles)
                    {
                        bool writes = (container.Access & ContainerAccess.Write) != 0;
                        if (offset < 0)
                        {
                            Safety.AddJobUse(handle, record, writes, container.Path);
                            continue;
                        }
                        int deny = AtomicSafetyHandle.Dispose | (writes ? 0 : AtomicSafetyHandle.Write) | ((container.Access & ContainerAccess.Read) != 0 ? 0 : AtomicSafetyHandle.Read);
                        // The job's copy first: registering a writer may bump the secondary version (a
                        // list's views taken before the job are invalid on the main thread), which a view
                        // the job itself holds (NativeList.AsArray scheduled with the job) keeps.
                        Safety.PatchForJob(ref *(AtomicSafetyHandle*)(record.Data + offset), record, container.Access, deny);
                        Safety.AddJobUse(handle, record, writes, container.Path);
                    }
                    // Register [DeallocateOnJobCompletion] once per checked container (matching
                    // layout.Unchecked above), independent of whether the container exposes 0, 1,
                    // or multiple AtomicSafetyHandle fields.
                    foreach (var container in layout.Containers)
                    {
                        if (container.DeallocateOnCompletion && container.BufferOffset >= 0 && container.AllocatorOffset >= 0)
                        {
                            AtomicSafetyHandle firstHandle = container.Handles.Count > 0
                                ? *(AtomicSafetyHandle*)(source + container.Handles[0])
                                : default;
                            var buffer = *(IntPtr*)(source + container.BufferOffset);
                            var allocator = *(Allocator*)(source + container.AllocatorOffset);
                            if (buffer != IntPtr.Zero && allocator > Allocator.None)
                                record.Deallocations.Add((buffer, allocator, firstHandle));
                        }
                    }
                    record.BufferRangePatchData = RangePatchData(layout, parallel || kind == Kind.Transform || kind == Kind.TransformReadOnly);
                    if (deferredList != null)
                    {
                        // The length is the list's when the job starts (PrepareToRun).
                        record.DeferredList = deferredList;
                        record.DeferredBatchSize = innerloopBatchCount;
                        record.Parallel = true;
                        record.AdditionalData = (IntPtr)deferredList;
                    }
                    else
                    {
                        PrepareRanges(record, kind, mode, arrayLength, innerloopBatchCount, transforms);
                    }
                    if (additionalData != null) record.AdditionalData = (IntPtr)additionalData;

                    participants = record.Participants;
                    jobHandle = Register(record);
                    registered = true;
                }
                catch
                {
                    if (!registered) CleanupUnregisteredRecord(record);
                    throw;
                }
                if (mode == ScheduleMode.Run)
                {
                    // Run executes now on this thread (after its dependencies) and is synced at once.
                    Complete(jobHandle);
                    return default;
                }
                if (Trace.JobsOn) Trace.Jobs($"scheduled {reflection.Name} #{jobHandle.jobGroup:x} ({participants} participants)");
                return jobHandle;
            }
            finally
            {
                if (dependency != null) ReleaseRecordRef(dependency);
            }
        }

        /// <summary>What PatchBufferMinMaxRanges reads: the count of containers to restrict, then per
        /// container its m_MinIndex and m_MaxIndex offsets (null when there are none).</summary>
        static IntPtr RangePatchData(JobLayout layout, bool parallel)
        {
            if (!parallel) return IntPtr.Zero;
            int count = 0;
            var containers = layout.Containers;
            for (int i = 0; i < containers.Count; i++)
            {
                var container = containers[i];
                if (container.SupportsMinMax && container.MinOffset >= 0 && container.MaxOffset >= 0 && !container.DisableParallelForRestriction &&
                    (container.Access & ContainerAccess.Write) != 0)
                    count++;
            }
            if (count == 0) return IntPtr.Zero;
            var data = (int*)NativeMemory.Alloc((nuint)(4 * (1 + 2 * count)));
            data[0] = count;
            int slot = 0;
            for (int i = 0; i < containers.Count; i++)
            {
                var container = containers[i];
                if (container.SupportsMinMax && container.MinOffset >= 0 && container.MaxOffset >= 0 && !container.DisableParallelForRestriction &&
                    (container.Access & ContainerAccess.Write) != 0)
                {
                    data[1 + 2 * slot] = container.MinOffset;
                    data[2 + 2 * slot] = container.MaxOffset;
                    slot++;
                }
            }
            return (IntPtr)data;
        }

        internal static void PatchBufferMinMaxRanges(IntPtr bufferRangePatchData, void* jobdata, int startIndex, int rangeSize)
        {
            if (bufferRangePatchData == IntPtr.Zero) return;
            var data = (int*)bufferRangePatchData;
            for (int i = 0; i < data[0]; i++)
            {
                *(int*)((byte*)jobdata + data[1 + 2 * i]) = startIndex;
                *(int*)((byte*)jobdata + data[2 + 2 * i]) = startIndex + rangeSize - 1;
            }
        }

        /// <summary>The participants' ranges PrepareRanges computes, reused by the thread.</summary>
        [ThreadStatic] static List<(int Begin, int End)> t_Chunks;

        static void PrepareRanges(JobRecord record, Kind kind, ScheduleMode mode, int arrayLength, int batchSize, IntPtr transforms)
        {
            record.Transform = kind == Kind.Transform || kind == Kind.TransformReadOnly;
            record.TransformReadOnly = kind == Kind.TransformReadOnly;
            List<(int Begin, int End)> chunks;
            int total;
            if (kind == Kind.Single)
            {
                total = 1;
                batchSize = 1;
                chunks = t_Chunks ??= new List<(int, int)>();
                chunks.Clear();
                chunks.Add((0, 1));
            }
            else if (kind == Kind.Transform)
            {
                // Transforms of one hierarchy run on one thread: a range per root.
                var array = TransformAccessArrayData.From(transforms);
                record.AdditionalData = array.PrepareForJob(readOnly: false);
                total = array.Count;
                chunks = array.HierarchyRanges(mode == ScheduleMode.Run ? 1 : MaximumWorkers + 1);
                batchSize = Math.Max(1, total);
            }
            else
            {
                if (kind == Kind.TransformReadOnly)
                {
                    var array = TransformAccessArrayData.From(transforms);
                    record.AdditionalData = array.PrepareForJob(readOnly: true);
                    arrayLength = array.Count;
                }
                total = Math.Max(0, arrayLength);
                batchSize = Math.Max(1, batchSize);
                int batches = (total + batchSize - 1) / batchSize;
                int participants = mode == ScheduleMode.Parallel ? Math.Max(1, Math.Min(batches, MaximumWorkers + 1)) : 1;
                chunks = t_Chunks ??= new List<(int, int)>();
                chunks.Clear();
                // Contiguous batches per participant; a finished participant steals from the others.
                for (int j = 0; j < participants; j++)
                {
                    int firstBatch = (int)((long)batches * j / participants);
                    int endBatch = (int)((long)batches * (j + 1) / participants);
                    chunks.Add((Math.Min(total, firstBatch * batchSize), Math.Min(total, endBatch * batchSize)));
                }
            }
            int n = chunks.Count;
            record.Parallel = kind != Kind.Single;
            record.Participants = n;
            var ranges = RentRanges(n);
            int* startEnd = (int*)(ranges + 1);
            int* cursors = startEnd + 2 * n;
            for (int j = 0; j < n; j++)
            {
                startEnd[2 * j] = chunks[j].Begin;
                startEnd[2 * j + 1] = chunks[j].End;
                cursors[j] = chunks[j].Begin;
            }
            ranges->BatchSize = batchSize;
            ranges->NumJobs = n;
            ranges->TotalIterationCount = total;
            ranges->StartEndIndex = (IntPtr)startEnd;
            record.Ranges = ranges;
        }

        /// <summary>The next batch for <paramref name="jobIndex"/>: from its own range, else stolen from
        /// another participant's.</summary>
        internal static bool GetWorkStealingRange(ref JobRanges ranges, int jobIndex, out int beginIndex, out int endIndex)
        {
            int n = ranges.NumJobs;
            int* startEnd = (int*)ranges.StartEndIndex;
            int* cursors = startEnd + 2 * n;
            int batch = Math.Max(1, ranges.BatchSize);
            for (int k = 0; k < n; k++)
            {
                int j = (jobIndex + k) % n;
                int end = startEnd[2 * j + 1];
                if (Volatile.Read(ref cursors[j]) >= end) continue;
                int begin = Interlocked.Add(ref cursors[j], batch) - batch;
                if (begin >= end) continue;
                beginIndex = begin;
                endIndex = Math.Min(begin + batch, end);
                return true;
            }
            beginIndex = endIndex = 0;
            return false;
        }

        // ------------------------------------------------------------------ execution

        static readonly object s_BeforeStartLock = new object();
        /// <summary>Batched jobs with <see cref="JobRecord.BeforeStart"/> work due (held natively until it ran).</summary>
        static readonly List<JobRecord> s_BeforeStart = new List<JobRecord>();

        /// <summary>Makes the batched jobs available to the workers.</summary>
        internal static void Flush()
        {
            if (s_Api == null) return;
            RunBatchBeforeStart();
            Api->Flush();
        }

        [ThreadStatic] static List<JobRecord> t_BeforeStart;

        /// <summary>The batched jobs' <see cref="JobRecord.BeforeStart"/> work. It is main-thread
        /// work: a flush from another thread leaves such jobs batched (they are held). A Complete
        /// runs it on the completing thread (OnPrepare); particle jobs, the only users, are
        /// completed by the main thread.</summary>
        static void RunBatchBeforeStart()
        {
            if (!PlayerLoopDriver.IsMainThread) return;
            bool useScratch = !t_RunningBeforeStart;
            var due = useScratch ? (t_BeforeStart ??= new List<JobRecord>()) : new List<JobRecord>();
            List<JobRecord> stale = null;
            if (useScratch) t_RunningBeforeStart = true;
            try
            {
                due.Clear();
                lock (s_BeforeStartLock)
                {
                    if (s_BeforeStart.Count == 0) return;
                    for (int i = s_BeforeStart.Count - 1; i >= 0; i--)
                    {
                        var record = s_BeforeStart[i];
                        if (Volatile.Read(ref record.BeforeStart) == null)
                        {
                            s_BeforeStart.RemoveAt(i);
                            record.InBeforeStart = false;
                            (stale ??= new List<JobRecord>()).Add(record);
                        }
                        else if (!record.Held)
                        {
                            s_BeforeStart.RemoveAt(i);
                            record.InBeforeStart = false;
                            due.Add(record);
                        }
                    }
                }
                if (stale != null)
                    for (int i = 0; i < stale.Count; i++) ReleaseRecordRef(stale[i]);
                for (int i = due.Count - 1; i >= 0; i--)
                {
                    var record = due[i];
                    due[i] = null;
                    try { RunBeforeStart(record); }
                    finally { ReleaseRecordRef(record); }
                }
            }
            finally
            {
                for (int i = 0; i < due.Count; i++)
                    if (due[i] != null) ReleaseRecordRef(due[i]);
                due.Clear();
                if (useScratch) t_RunningBeforeStart = false;
            }
        }

        static void RunBeforeStart(JobRecord record)
        {
            var action = Interlocked.Exchange(ref record.BeforeStart, null);
            if (action == null) return;
            try { action(); }
            finally { UpdateHold(record); }
        }

        /// <summary>Holds the native job in the batch while it is held or its BeforeStart work is due.</summary>
        internal static void UpdateHold(JobRecord record)
        {
            if (record.Id != 0) Api->SetHeld(record.Id, record.Held || Volatile.Read(ref record.BeforeStart) != null ? 1 : 0);
        }

        /// <summary>Work the main thread does right before the scheduled job starts: when it is flushed
        /// to the workers or run by a Complete. Set on the main thread right after Schedule, before
        /// anything can flush it; a job already handed out runs the work at once.</summary>
        internal static void SetBeforeStart(JobHandle handle, Action action)
        {
            var record = TryFindAndRetain(handle);
            if (record != null)
            {
                try
                {
                    lock (s_BeforeStartLock)
                    {
                        if (!record.Synced)
                        {
                            record.BeforeStart = action;
                            if (Api->SetHeld(record.Id, 1) != 0)
                            {
                                if (!record.InBeforeStart)
                                {
                                    record.InBeforeStart = true;
                                    s_BeforeStart.Add(record);
                                    record = null; // transfer retained ref to s_BeforeStart
                                }
                                return;
                            }
                            record.BeforeStart = null;
                        }
                    }
                    UpdateHold(record);
                }
                finally
                {
                    if (record != null) ReleaseRecordRef(record);
                }
            }
            action();
        }

        /// <summary>Hands one engine job to the workers now, leaving the caller's batched jobs
        /// batched: engine work such as an asynchronous file read starts when it is requested.
        /// A job whose dependencies are pending starts when they finish.</summary>
        internal static void Start(JobHandle handle)
        {
            var record = TryFindAndRetain(handle);
            if (record == null) return;
            try
            {
                RunBeforeStart(record);
                Api->Start(record.Id);
            }
            finally { ReleaseRecordRef(record); }
        }

        /// <summary>Before the job's first participant runs (its dependencies done): deferred arrays
        /// take their lists' buffers and lengths, and a deferred job its iteration count.</summary>
        static void PrepareToRun(JobRecord record)
        {
            if (record.Reflection == null || Interlocked.Exchange(ref record.Prepared, 1) != 0) return;
            // Propagate any dirty hierarchies after dependencies finish and before read-only
            // transform job workers start reading the same hierarchy concurrently.
            if (record.TransformReadOnly && record.AdditionalData != IntPtr.Zero)
                TransformAccessArrayData.PrepareReadOnlyBeforeRun(record.AdditionalData);
            // Containers with safety checks and those without ([NativeDisableContainerSafetyRestriction]).
            foreach (var container in record.Reflection.Layout.Containers) PatchDeferred(record, container);
            foreach (var container in record.Reflection.Layout.Unchecked) PatchDeferred(record, container);
            if (record.DeferredList != null)
            {
                int length = *(int*)((byte*)record.DeferredList + IntPtr.Size);
                PrepareRanges(record, Kind.ParallelFor, ScheduleMode.Parallel, length, record.DeferredBatchSize, IntPtr.Zero);
            }
        }

        /// <summary>A deferred array takes its list's buffer and length.</summary>
        static void PatchDeferred(JobRecord record, JobLayout.Container container)
        {
            if (!container.DeferredConvert || container.BufferOffset < 0 || container.LengthOffset < 0) return;
            var buffer = *(IntPtr*)(record.Data + container.BufferOffset);
            if (((long)buffer & 1) == 0) return;
            // An UnsafeList: its element pointer, then its length.
            var list = (byte*)buffer - 1;
            int length = *(int*)(list + IntPtr.Size);
            *(IntPtr*)(record.Data + container.BufferOffset) = *(IntPtr*)list;
            *(int*)(record.Data + container.LengthOffset) = length;
            if (container.MinOffset >= 0) *(int*)(record.Data + container.MinOffset) = 0;
            if (container.MaxOffset >= 0) *(int*)(record.Data + container.MaxOffset) = length - 1;
        }

        /// <summary>Runs participant <paramref name="jobIndex"/> of a job on this thread, whose
        /// <c>JobsUtility.ThreadIndex</c> is <paramref name="threadIndex"/>.</summary>
        static void Execute(JobRecord record, int jobIndex, int threadIndex)
        {
            if (record.PrepareFailed) return;
            if (Trace.JobsOn) Trace.Jobs($"run {record.Name} #{record.Id:x} participant {jobIndex} on thread {threadIndex}");
            var previous = t_Executing;
            var previousScope = t_JobScope;
            int previousIndex = t_ThreadIndex;
            t_Executing = record;
            t_FreeJobScopes ??= new Stack<Safety.TempScope>();
            // A worker's or the main thread's job scope keeps a temp stack block; a thread that only
            // completes a job now and then (a pool thread) takes its temp memory from the heap, so
            // no block outlives it.
            t_JobScope = t_FreeJobScopes.TryPop(out var availableScope) ? availableScope
                : new Safety.TempScope(blockSize: threadIndex != 0 || PlayerLoopDriver.IsMainThread ? Safety.JobTempBlockSize : 0);
            // A thread that is neither a worker nor the main thread runs a job as a worker would.
            t_ThreadIndex = threadIndex != 0 || PlayerLoopDriver.IsMainThread ? threadIndex : 1;
            byte* data = record.Data;
            byte* copy = null;
            MainThreadCheck.EnterJob();
            try
            {
                if (record.Participants > 1 || record.Reflection.Layout.ThreadIndexOffsets.Count > 0)
                {
                    // Each participant of a parallel job works on its own copy of the job data.
                    int size = Math.Max(record.Reflection.Size, 1);
                    copy = (byte*)NativeMemory.AlignedAlloc((nuint)size, 16);
                    Buffer.MemoryCopy(record.Data, copy, size, size);
                    data = copy;
                }
                foreach (int offset in record.Reflection.Layout.ThreadIndexOffsets) *(int*)(data + offset) = ThreadIndex;
                record.Reflection.Invoke(record.Reflection.Execute, (IntPtr)data, record.AdditionalData, record.BufferRangePatchData, (IntPtr)record.Ranges, jobIndex);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
            finally
            {
                t_JobScope.End();
                t_FreeJobScopes.Push(t_JobScope);
                if (copy != null) NativeMemory.AlignedFree(copy);
                MainThreadCheck.ExitJob();
                t_Executing = previous;
                t_JobScope = previousScope;
                t_ThreadIndex = previousIndex;
            }
        }

        /// <summary>After the last participant: [DeallocateOnJobCompletion] containers and the
        /// engine's completion work. Each runs even when another throws.</summary>
        static void Finish(JobRecord record)
        {
            if (Trace.JobsOn) Trace.Jobs($"finished {record.Name} #{record.Id:x}");
            foreach (var (buffer, allocator, safety) in record.Deallocations)
            {
                try
                {
                    UnsafeUtility.FreeTracked((void*)buffer, allocator);
                    AtomicSafetyHandle.Release(safety);
                }
                catch (Exception e) { Debug.LogException(e); }
            }
            try { record.OnFinished?.Invoke(); }
            catch (Exception e) { Debug.LogException(e); }
        }

        // ------------------------------------------------------------------ completion

        // Physics mutations wait for outstanding query reads without releasing the user's
        // NativeArray ownership. Only JobHandle.Complete synchronizes those safety records.
        internal static void WaitForExecution(JobHandle handle)
        {
            var record = TryFindAndRetain(handle);
            if (record == null) return;
            try { Api->Wait(record.Id); }
            finally { ReleaseRecordRef(record); }
        }

        internal static void Complete(JobHandle handle)
        {
            var record = TryFindAndRetain(handle);
            if (record == null) return;
            try
            {
                if (Api->Wait(record.Id) != 0) Flush();
                Sync(record);
            }
            finally { ReleaseRecordRef(record); }
        }

        internal static bool IsDone(JobRecord record) => Api->IsDone(record.Id) != 0;

        /// <summary>Whether the job has run, without sending out the waiting batch (IsCompleted sends
        /// it): a job still in the batch has not.</summary>
        internal static bool HasRun(JobHandle handle)
        {
            var record = TryFindAndRetain(handle);
            if (record == null) return true;
            try { return record.Done; }
            finally { ReleaseRecordRef(record); }
        }

        internal static bool IsCompleted(JobHandle handle)
        {
            Flush();
            var record = TryFindAndRetain(handle);
            if (record == null) return true;
            try { return record.Done; }
            finally { ReleaseRecordRef(record); }
        }

        /// <summary>The job (finished) is synced: it and its dependencies release their containers.
        /// Callers must hold a live reference to <paramref name="record"/>.</summary>
        static void Sync(JobRecord record)
        {
            if (!record.Done)
            {
                if (Api->Wait(record.Id) != 0) Flush();
            }
            int prev = Interlocked.CompareExchange(ref record.m_SyncState, 1, 0);
            if (prev != 0)
            {
                if (prev == 1)
                {
                    var spin = default(SpinWait);
                    while (Volatile.Read(ref record.m_SyncState) == 1) spin.SpinOnce();
                }
                return;
            }
            bool removedFromBeforeStart = false;
            try
            {
                if (Trace.JobsOn) Trace.Jobs($"synced {record.Name} #{record.Id}");
                var deps = record.Dependencies;
                for (int i = 0; i < deps.Count; i++) Sync(deps[i]);
                Safety.JobSynced(record);
                if (Volatile.Read(ref record.InBeforeStart))
                {
                    lock (s_BeforeStartLock)
                    {
                        if (record.InBeforeStart)
                        {
                            s_BeforeStart.Remove(record);
                            record.InBeforeStart = false;
                            removedFromBeforeStart = true;
                        }
                    }
                }
                if (record.Transform) Interlocked.Decrement(ref s_PendingTransformJobs);
                lock (s_RecordsLock) s_Records.Remove(record.Id);
                if (record.Data != null) NativeMemory.AlignedFree(record.Data);
                record.Data = null;
                ReturnRanges(record.Ranges);
                record.Ranges = null;
                if (record.BufferRangePatchData != IntPtr.Zero) NativeMemory.Free((void*)record.BufferRangePatchData);
                record.BufferRangePatchData = IntPtr.Zero;
                // Only a transform job's additional data is refcounted; other jobs borrow theirs.
                if (record.AdditionalData != IntPtr.Zero && record.Transform)
                    TransformAccessArrayData.ReleaseJobData(record.AdditionalData);
                record.AdditionalData = IntPtr.Zero;
            }
            finally
            {
                Volatile.Write(ref record.m_SyncState, 2);
                if (removedFromBeforeStart) ReleaseRecordRef(record);
                ReleaseRecordRef(record);
            }
        }

        internal static void CompleteAll(JobHandle* jobs, int count)
        {
            for (int i = 0; i < count; i++) Complete(jobs[i]);
        }

        /// <summary>Main thread access to transforms waits for the transform jobs, as in Unity.</summary>
        internal static void SyncTransformJobs()
        {
            if (Volatile.Read(ref s_PendingTransformJobs) == 0 || t_Executing != null || !PlayerLoopDriver.IsMainThread) return;
            bool useScratch = !t_SyncingTransforms;
            var pending = useScratch ? (t_PendingTransforms ??= new List<JobHandle>()) : new List<JobHandle>();
            if (useScratch) t_SyncingTransforms = true;
            try
            {
                pending.Clear();
                lock (s_RecordsLock)
                {
                    foreach (var pair in s_Records)
                        if (pair.Value.Transform && !pair.Value.Synced) pending.Add(pair.Value.Handle);
                }
                for (int i = 0; i < pending.Count; i++) Complete(pending[i]);
            }
            finally
            {
                pending.Clear();
                if (useScratch) t_SyncingTransforms = false;
            }
        }

        internal static bool TransformJobsPending => Volatile.Read(ref s_PendingTransformJobs) != 0;

        /// <summary>Reclaims finished root job records that hold no live safety nodes (for example
        /// <c>CombineDependencies</c> handles whose inputs already synced, containerless jobs, or
        /// fire-and-forget <c>Dispose(JobHandle)</c> / <c>[DeallocateOnJobCompletion]</c> jobs).
        /// Records with any live container safety reference remain tracked until explicitly
        /// completed so missing <c>JobHandle.Complete()</c> checks continue to throw.</summary>
        internal static void ReclaimFinishedRecords()
        {
            if (!PlayerLoopDriver.IsMainThread) return;
            s_ReclaimScratch.Clear();
            lock (s_RecordsLock)
            {
                if (s_Records.Count == 0) return;
                foreach (var pair in s_Records)
                {
                    var record = pair.Value;
                    if (!record.Synced && !record.Transform && !record.InBeforeStart && Volatile.Read(ref record.RefCount) == 1)
                    {
                        Interlocked.Increment(ref record.RefCount);
                        s_ReclaimScratch.Add(record);
                    }
                }
            }
            for (int i = 0; i < s_ReclaimScratch.Count; i++)
            {
                var record = s_ReclaimScratch[i];
                s_ReclaimScratch[i] = null;
                try
                {
                    if (CanAutoReclaim(record, 0)) Sync(record);
                }
                finally
                {
                    ReleaseRecordRef(record);
                }
            }
            s_ReclaimScratch.Clear();
        }

        static bool CanAutoReclaim(JobRecord record, int depth)
        {
            if (record == null || record.Synced) return true;
            if (depth > 64 || record.Transform || record.InBeforeStart || Volatile.Read(ref record.BeforeStart) != null)
                return false;
            if (!record.Done || Safety.IsHoldingAnyNode(record)) return false;
            var deps = record.Dependencies;
            for (int i = 0; i < deps.Count; i++)
                if (!CanAutoReclaim(deps[i], depth + 1)) return false;
            return true;
        }

        internal static int ActiveRecordCountForTests
        {
            get { lock (s_RecordsLock) return s_Records.Count; }
        }
    }
}
