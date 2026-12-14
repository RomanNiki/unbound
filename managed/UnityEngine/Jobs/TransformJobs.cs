using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;
using Unbound.Runtime;
using Unbound.Runtime.Jobs;

namespace UnityEngine.Jobs
{
    [JobProducerType(typeof(IJobParallelForTransformExtensions.TransformParallelForLoopStruct<>))]
    public partial interface IJobParallelForTransform
    {
        void Execute(int index, TransformAccess transform);
    }

    public static partial class IJobParallelForTransformExtensions
    {
        [StructLayout(LayoutKind.Sequential, Size = 1)]
        internal partial struct TransformParallelForLoopStruct<T> where T : struct, IJobParallelForTransform
        {
            struct TransformJobData
            {
                public IntPtr TransformAccessArray;
                public int IsReadOnly;
            }

            public delegate void ExecuteJobFunction(ref T jobData, IntPtr additionalPtr, IntPtr bufferRangePatchData, ref JobRanges ranges, int jobIndex);

            internal static readonly BurstLike.SharedStatic<IntPtr> jobReflectionData = BurstLike.SharedStatic<IntPtr>.GetOrCreate<TransformParallelForLoopStruct<T>>();

            static unsafe void InvokeDirect(Delegate _, IntPtr data, IntPtr additional, IntPtr patch, IntPtr ranges, int jobIndex) =>
                Execute(ref UnsafeUtility.AsRef<T>((void*)data), additional, patch, ref UnsafeUtility.AsRef<JobRanges>((void*)ranges), jobIndex);

            [BurstDiscard]
            internal static void Initialize()
            {
                if (jobReflectionData.Data == IntPtr.Zero)
                    jobReflectionData.Data = JobSystem.CreateReflectionData<T>(typeof(T), new ExecuteJobFunction(Execute), InvokeDirect);
            }

            public static unsafe void Execute(ref T jobData, IntPtr jobData2, IntPtr bufferRangePatchData, ref JobRanges ranges, int jobIndex)
            {
                UnsafeUtility.CopyPtrToStructure<TransformJobData>((void*)jobData2, out var data);
                int* sortedToUser = (int*)TransformAccessArray.GetSortedToUserIndex(data.TransformAccessArray);
                var access = (TransformAccess*)TransformAccessArray.GetSortedTransformAccess(data.TransformAccessArray);
                if (data.IsReadOnly == 1)
                {
                    while (JobsUtility.GetWorkStealingRange(ref ranges, jobIndex, out int begin, out int end))
                    {
                        for (int i = begin; i < end; i++)
                        {
                            int userIndex = sortedToUser[i];
                            JobsUtility.PatchBufferMinMaxRanges(bufferRangePatchData, UnsafeUtility.AddressOf(ref jobData), userIndex, 1);
                            var transform = access[i];
                            transform.MarkReadOnly();
                            jobData.Execute(userIndex, transform);
                        }
                    }
                }
                else
                {
                    JobsUtility.GetJobRange(ref ranges, jobIndex, out int begin, out int end);
                    for (int i = begin; i < end; i++)
                    {
                        int userIndex = sortedToUser[i];
                        JobsUtility.PatchBufferMinMaxRanges(bufferRangePatchData, UnsafeUtility.AddressOf(ref jobData), userIndex, 1);
                        var transform = access[i];
                        transform.MarkReadWrite();
                        jobData.Execute(userIndex, transform);
                    }
                }
            }
        }

        public static void EarlyJobInit<T>() where T : struct, IJobParallelForTransform => TransformParallelForLoopStruct<T>.Initialize();

        static IntPtr GetReflectionData<T>() where T : struct, IJobParallelForTransform
        {
            TransformParallelForLoopStruct<T>.Initialize();
            var data = TransformParallelForLoopStruct<T>.jobReflectionData.Data;
            JobValidationInternal.CheckReflectionDataCorrect<T>(data);
            return data;
        }

        public static unsafe JobHandle Schedule<T>(this T jobData, TransformAccessArray transforms, JobHandle dependsOn = default) where T : struct, IJobParallelForTransform
        {
            var parameters = new JobsUtility.JobScheduleParameters(UnsafeUtility.AddressOf(ref jobData), GetReflectionData<T>(), dependsOn, ScheduleMode.Parallel);
            return JobsUtility.ScheduleParallelForTransform(ref parameters, transforms.GetTransformAccessArrayForSchedule());
        }

        public static unsafe JobHandle ScheduleReadOnly<T>(this T jobData, TransformAccessArray transforms, int batchSize, JobHandle dependsOn = default) where T : struct, IJobParallelForTransform
        {
            var parameters = new JobsUtility.JobScheduleParameters(UnsafeUtility.AddressOf(ref jobData), GetReflectionData<T>(), dependsOn, ScheduleMode.Parallel);
            return JobsUtility.ScheduleParallelForTransformReadOnly(ref parameters, transforms.GetTransformAccessArrayForSchedule(), batchSize);
        }

        public static unsafe void RunReadOnly<T>(this T jobData, TransformAccessArray transforms) where T : struct, IJobParallelForTransform
        {
            var parameters = new JobsUtility.JobScheduleParameters(UnsafeUtility.AddressOf(ref jobData), GetReflectionData<T>(), default, ScheduleMode.Run);
            JobsUtility.ScheduleParallelForTransformReadOnly(ref parameters, transforms.GetTransformAccessArrayForSchedule(), transforms.length);
        }

        public static unsafe JobHandle ScheduleByRef<T>(this ref T jobData, TransformAccessArray transforms, JobHandle dependsOn = default) where T : struct, IJobParallelForTransform
        {
            var parameters = new JobsUtility.JobScheduleParameters(UnsafeUtility.AddressOf(ref jobData), GetReflectionData<T>(), dependsOn, ScheduleMode.Parallel);
            return JobsUtility.ScheduleParallelForTransform(ref parameters, transforms.GetTransformAccessArrayForSchedule());
        }

        public static unsafe JobHandle ScheduleReadOnlyByRef<T>(this ref T jobData, TransformAccessArray transforms, int batchSize, JobHandle dependsOn = default) where T : struct, IJobParallelForTransform
        {
            var parameters = new JobsUtility.JobScheduleParameters(UnsafeUtility.AddressOf(ref jobData), GetReflectionData<T>(), dependsOn, ScheduleMode.Parallel);
            return JobsUtility.ScheduleParallelForTransformReadOnly(ref parameters, transforms.GetTransformAccessArrayForSchedule(), batchSize);
        }

        public static unsafe void RunReadOnlyByRef<T>(this ref T jobData, TransformAccessArray transforms) where T : struct, IJobParallelForTransform
        {
            var parameters = new JobsUtility.JobScheduleParameters(UnsafeUtility.AddressOf(ref jobData), GetReflectionData<T>(), default, ScheduleMode.Run);
            JobsUtility.ScheduleParallelForTransformReadOnly(ref parameters, transforms.GetTransformAccessArrayForSchedule(), transforms.length);
        }
    }

    /// <summary>A transform handle bound directly to a pinned native SoA <see cref="TransformHierarchyHeader"/>
    /// slab and slot index for zero-allocation, lock-free job execution.</summary>
    public unsafe partial struct TransformAccess
    {
        IntPtr hierarchy;
        int index;
        bool isReadOnly;

        internal TransformAccess(TransformHierarchyHeader* header, int slot)
        {
            hierarchy = (IntPtr)header;
            index = slot;
            isReadOnly = false;
        }

        internal TransformHierarchyHeader* Header
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (TransformHierarchyHeader*)hierarchy;
        }

        internal int Slot
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => index;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool IsFinite(Vector3 v) =>
            !(float.IsNaN(v.x) || float.IsNaN(v.y) || float.IsNaN(v.z) ||
              float.IsInfinity(v.x) || float.IsInfinity(v.y) || float.IsInfinity(v.z));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void MarkJobWritten(TransformHierarchyHeader* h, int slot)
        {
            if ((h->NodeFlags[slot] & TransformHierarchyHeader.NodeFlagHasChildren) == 0)
            {
                h->NodeFlags[slot] |= TransformHierarchyHeader.NodeFlagWorldDirty
                    | TransformHierarchyHeader.NodeFlagHasChanged
                    | TransformHierarchyHeader.NodeFlagJobWritten;
                h->Versions[slot]++;
                h->PoseVersions[slot]++;
                h->Flags = (h->Flags | TransformHierarchyHeader.HierarchyFlagDirty | TransformHierarchyHeader.HierarchyFlagJobWritten)
                    & ~TransformHierarchyHeader.HierarchyFlagPartialRead;
            }
            else
            {
                TransformWorldNative.MarkSubtreeDirty(h, (uint)slot, true);
                h->NodeFlags[slot] |= TransformHierarchyHeader.NodeFlagJobWritten;
                h->Flags |= TransformHierarchyHeader.HierarchyFlagJobWritten;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void EnsureClean(TransformHierarchyHeader* h, int slot)
        {
            if ((h->NodeFlags[slot] & TransformHierarchyHeader.NodeFlagWorldDirty) != 0)
                TransformWorldNative.EnsureWorld(h, (uint)slot, Compat.TransformLocalPoseMatrixMeasured);
        }

        public Vector3 position
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                CheckHierarchyValid();
                var h = Header;
                EnsureClean(h, index);
                return h->WorldPos[index];
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                CheckHierarchyValid();
                CheckWriteAccess();
                if (!IsFinite(value)) return;
                var h = Header;
                int p = h->ParentIdx[index];
                h->LocalPos[index] = p < 0 ? value : TransformWorldNative.InverseTransformPoint(h, (uint)p, value);
                MarkJobWritten(h, index);
            }
        }

        public Quaternion rotation
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                CheckHierarchyValid();
                var h = Header;
                EnsureClean(h, index);
                return h->WorldRot[index];
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                CheckHierarchyValid();
                CheckWriteAccess();
                var h = Header;
                int p = h->ParentIdx[index];
                var localRot = p < 0 ? value : TransformWorldNative.InverseHierarchyRotation(h, (uint)p, value);
                h->LocalRot[index] = Transform.NormalizeParentingRotation(localRot);
                MarkJobWritten(h, index);
            }
        }

        public Vector3 localPosition
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                CheckHierarchyValid();
                return Header->LocalPos[index];
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                CheckHierarchyValid();
                CheckWriteAccess();
                if (!IsFinite(value)) return;
                var h = Header;
                h->LocalPos[index] = value;
                MarkJobWritten(h, index);
            }
        }

        public Quaternion localRotation
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                CheckHierarchyValid();
                return Header->LocalRot[index];
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                CheckHierarchyValid();
                CheckWriteAccess();
                var h = Header;
                h->LocalRot[index] = Transform.NormalizeParentingRotation(value);
                MarkJobWritten(h, index);
            }
        }

        public Vector3 localScale
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                CheckHierarchyValid();
                return Header->LocalScale[index];
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                CheckHierarchyValid();
                CheckWriteAccess();
                if (!IsFinite(value)) return;
                var h = Header;
                h->LocalScale[index] = value;
                MarkJobWritten(h, index);
            }
        }

        public Matrix4x4 localToWorldMatrix
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                CheckHierarchyValid();
                var h = Header;
                EnsureClean(h, index);
                return h->LocalToWorld[index];
            }
        }

        public Matrix4x4 worldToLocalMatrix
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                CheckHierarchyValid();
                return TransformWorldNative.WorldToLocalMatrix(Header, (uint)index);
            }
        }

        public bool isValid
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                var h = Header;
                return h != null && (uint)index < h->Count
                    && (h->NodeFlags[index] & TransformHierarchyHeader.NodeFlagAlive) != 0;
            }
        }

        public void SetPositionAndRotation(Vector3 position, Quaternion rotation)
        {
            CheckHierarchyValid();
            CheckWriteAccess();
            var h = Header;
            int p = h->ParentIdx[index];
            var localRot = p < 0 ? rotation : TransformWorldNative.InverseHierarchyRotation(h, (uint)p, rotation);
            h->LocalRot[index] = Transform.NormalizeParentingRotation(localRot);
            if (IsFinite(position))
                h->LocalPos[index] = p < 0 ? position : TransformWorldNative.InverseTransformPoint(h, (uint)p, position);
            MarkJobWritten(h, index);
        }

        public void SetLocalPositionAndRotation(Vector3 localPosition, Quaternion localRotation)
        {
            CheckHierarchyValid();
            CheckWriteAccess();
            var h = Header;
            h->LocalRot[index] = Compat.TransformLocalPoseMatrixMeasured
                ? Transform.NormalizeParentingRotation(localRotation)
                : QuaternionMath.Normalize(localRotation);
            h->LocalPos[index] = localPosition;
            MarkJobWritten(h, index);
        }

        public void GetPositionAndRotation(out Vector3 position, out Quaternion rotation)
        {
            CheckHierarchyValid();
            var h = Header;
            EnsureClean(h, index);
            position = h->WorldPos[index];
            rotation = h->WorldRot[index];
        }

        public void GetLocalPositionAndRotation(out Vector3 localPosition, out Quaternion localRotation)
        {
            CheckHierarchyValid();
            var h = Header;
            localPosition = h->LocalPos[index];
            localRotation = h->LocalRot[index];
        }

        [global::System.Diagnostics.Conditional("ENABLE_UNITY_COLLECTIONS_CHECKS")]
        internal void CheckHierarchyValid()
        {
            if (!isValid) throw new NullReferenceException("The TransformAccess is not valid and points to an invalid hierarchy");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [Conditional("ENABLE_UNITY_COLLECTIONS_CHECKS")]
        internal void MarkReadWrite() => isReadOnly = false;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [Conditional("ENABLE_UNITY_COLLECTIONS_CHECKS")]
        internal void MarkReadOnly() => isReadOnly = true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        [Conditional("ENABLE_UNITY_COLLECTIONS_CHECKS")]
        void CheckWriteAccess()
        {
            if (isReadOnly) throw new InvalidOperationException("Cannot write to TransformAccess since the transform job was scheduled as read-only");
        }
    }

    /// <summary>The transforms a transform job runs over.</summary>
    public partial struct TransformAccessArray : IDisposable
    {
        IntPtr m_TransformArray;
        AtomicSafetyHandle m_Safety;

        public TransformAccessArray(Transform[] transforms, int desiredJobCount = -1)
        {
            Allocate(transforms.Length, desiredJobCount, out this);
            TransformAccessArrayData.From(m_TransformArray).SetTransforms(transforms);
        }

        public TransformAccessArray(int capacity, int desiredJobCount = -1)
        {
            Allocate(capacity, desiredJobCount, out this);
        }

        public static void Allocate(int capacity, int desiredJobCount, out TransformAccessArray array)
        {
            array.m_TransformArray = TransformAccessArrayData.Create(capacity, desiredJobCount);
            UnsafeUtility.LeakRecord(array.m_TransformArray, LeakCategory.TransformAccessArray, 0);
            AtomicSafetyHandle.CreateHandle(out array.m_Safety, Allocator.Persistent);
        }

        public bool isCreated => m_TransformArray != IntPtr.Zero;

        public void Dispose()
        {
            UnsafeUtility.LeakErase(m_TransformArray, LeakCategory.TransformAccessArray);
            AtomicSafetyHandle.DisposeHandle(ref m_Safety);
            TransformAccessArrayData.Destroy(m_TransformArray);
            m_TransformArray = IntPtr.Zero;
        }

        internal IntPtr GetTransformAccessArrayForSchedule()
        {
            AtomicSafetyHandle.CheckWriteAndThrow(m_Safety);
            return m_TransformArray;
        }

        public Transform this[int index]
        {
            get
            {
                AtomicSafetyHandle.CheckReadAndThrow(m_Safety);
                return GetTransform(m_TransformArray, index);
            }
            set
            {
                AtomicSafetyHandle.CheckWriteAndThrow(m_Safety);
                SetTransform(m_TransformArray, index, value);
            }
        }

        public int capacity
        {
            get
            {
                AtomicSafetyHandle.CheckReadAndThrow(m_Safety);
                return GetCapacity(m_TransformArray);
            }
            set
            {
                AtomicSafetyHandle.CheckWriteAndThrow(m_Safety);
                SetCapacity(m_TransformArray, value);
            }
        }

        public int length
        {
            get
            {
                AtomicSafetyHandle.CheckReadAndThrow(m_Safety);
                return GetLength(m_TransformArray);
            }
        }

        public void Add(Transform transform)
        {
            AtomicSafetyHandle.CheckWriteAndThrow(m_Safety);
            TransformAccessArrayData.From(m_TransformArray).Add(transform);
        }

        public void Add(int instanceId)
        {
            AtomicSafetyHandle.CheckWriteAndThrow(m_Safety);
            TransformAccessArrayData.From(m_TransformArray).Add(Unbound.Runtime.ObjectRegistry.FindById(instanceId) as Transform);
        }

        public void RemoveAtSwapBack(int index)
        {
            AtomicSafetyHandle.CheckWriteAndThrow(m_Safety);
            TransformAccessArrayData.From(m_TransformArray).RemoveAtSwapBack(index);
        }

        public void SetTransforms(Transform[] transforms)
        {
            AtomicSafetyHandle.CheckWriteAndThrow(m_Safety);
            TransformAccessArrayData.From(m_TransformArray).SetTransforms(transforms);
        }

        internal static unsafe IntPtr GetSortedTransformAccess(IntPtr transformArrayIntPtr) => TransformAccessArrayData.SnapshotAccess(transformArrayIntPtr);

        internal static unsafe IntPtr GetSortedToUserIndex(IntPtr transformArrayIntPtr) => TransformAccessArrayData.SnapshotSortedToUser(transformArrayIntPtr);

        internal static int GetLength(IntPtr transformArrayIntPtr) => TransformAccessArrayData.From(transformArrayIntPtr).Count;

        internal static int GetCapacity(IntPtr transformArrayIntPtr) => TransformAccessArrayData.From(transformArrayIntPtr).Capacity;

        internal static void SetCapacity(IntPtr transformArrayIntPtr, int capacity) => TransformAccessArrayData.From(transformArrayIntPtr).Capacity = capacity;

        internal static Transform GetTransform(IntPtr transformArrayIntPtr, int index) => TransformAccessArrayData.From(transformArrayIntPtr).Get(index);

        internal static void SetTransform(IntPtr transformArrayIntPtr, int index, Transform transform) => TransformAccessArrayData.From(transformArrayIntPtr).Set(index, transform);
    }
}

namespace Unbound.Runtime.Jobs
{
    /// <summary>
    /// The native-backed storage of a <see cref="UnityEngine.Jobs.TransformAccessArray"/>: caches
    /// a refcounted unmanaged snapshot sorted by pinned <see cref="TransformHierarchyHeader"/>
    /// pointer so repeated job schedules perform zero managed allocations and zero GCHandle
    /// dereferences.
    /// </summary>
    internal sealed unsafe class TransformAccessArrayData
    {
        // Unmanaged snapshot layout:
        //   [0..16)   TransformJobData for ReadWrite: { IntPtr SnapshotHeader, int IsReadOnly = 0 }
        //   [16..32)  TransformJobData for ReadOnly:  { IntPtr SnapshotHeader, int IsReadOnly = 1 }
        //   [32..64)  SnapshotHeader: { int Magic, int Count, int RefCount, int Flags, IntPtr OwnerGCHandle }
        //   [64..)    int sortedToUser[Count], aligned to 16, then TransformAccess sortedAccess[Count]
        const int Magic = 0x7a5f0b5;
        const int JobDataPairSize = 32;

        [StructLayout(LayoutKind.Sequential)]
        struct SnapshotHeader
        {
            public int Magic;
            public int Count;
            public int RefCount;
            public int UniqueHeaderCount;
            public IntPtr TransformsHandle; // GCHandle of snapshotted Transform[] kept alive until RefCount == 0
            public int SortedToUserOffset;
            public int AccessOffset;
            public int UniqueHeadersOffset;
        }

        readonly List<UnityEngine.Transform> m_Transforms = new List<UnityEngine.Transform>();
        int m_Capacity;
        GCHandle m_Self;
        int m_DomainGeneration;

        static readonly object s_LiveLock = new object();
        static readonly HashSet<TransformAccessArrayData> s_Live =
            new HashSet<TransformAccessArrayData>(ReferenceEqualityComparer.Instance);

        // Persistent reusable scratch & cached snapshot (0 managed allocs on steady-state schedule).
        byte* m_CachedSnapshot;
        int m_CachedCount;
        bool m_Dirty = true;
        int[] m_Keys = Array.Empty<int>();
        int[] m_Order = Array.Empty<int>();
        readonly Dictionary<nint, int> m_HeaderToGroup = new Dictionary<nint, int>();
        readonly List<nint> m_UniqueHeaders = new List<nint>();
        readonly List<UnityEngine.Transform> m_UniqueRectRoots = new List<UnityEngine.Transform>();
        readonly List<(int Begin, int End)> m_LastGroups = new List<(int, int)>();
        readonly List<(int Begin, int End)> m_LastChunks = new List<(int, int)>();
        readonly Comparison<int> m_OrderComparison;
        long m_CachedTopologyVersion = -1;

        TransformAccessArrayData()
        {
            m_OrderComparison = CompareOrder;
        }

        int CompareOrder(int a, int b)
        {
            int ka = m_Keys[a], kb = m_Keys[b];
            return ka != kb ? ka.CompareTo(kb) : a.CompareTo(b);
        }

        internal static IntPtr Create(int capacity, int desiredJobCount)
        {
            // A negative capacity given here is unmeasured (the setter's is kept as it is).
            var data = new TransformAccessArrayData
            {
                m_Capacity = Math.Max(0, capacity),
                m_DomainGeneration = GameDomain.CurrentCollectibleGeneration,
            };
            data.m_Self = GCHandle.Alloc(data);
            lock (s_LiveLock) s_Live.Add(data);
            return GCHandle.ToIntPtr(data.m_Self);
        }

        internal static TransformAccessArrayData From(IntPtr array)
        {
            if (array == IntPtr.Zero) throw new NullReferenceException("The TransformAccessArray is not created");
            return (TransformAccessArrayData)GCHandle.FromIntPtr(array).Target;
        }

        internal static void Destroy(IntPtr array)
        {
            if (array == IntPtr.Zero) return;
            lock (s_LiveLock)
            {
                var handle = GCHandle.FromIntPtr(array);
                if (!handle.IsAllocated) return;
                var data = handle.Target as TransformAccessArrayData;
                if (data != null)
                {
                    s_Live.Remove(data);
                    data.ReleaseCachedSnapshot();
                    data.m_Transforms.Clear();
                    data.m_UniqueRectRoots.Clear();
                }
                handle.Free();
            }
        }

        /// <summary>Drops all managed Transform references and cached snapshots held by
        /// <see cref="TransformAccessArrayData"/> instances created during <paramref name="generation"/>,
        /// and releases cached snapshots / destroyed transforms on surviving arrays before GC verifies
        /// collectible domain unload.</summary>
        internal static void ClearDomainState(int generation)
        {
            lock (s_LiveLock)
            {
                if (s_Live.Count == 0) return;
                foreach (var data in s_Live)
                {
                    if (generation == 0 || data.m_DomainGeneration == generation)
                    {
                        data.ReleaseCachedSnapshot();
                        data.m_Transforms.Clear();
                        data.m_UniqueRectRoots.Clear();
                        data.m_Dirty = true;
                        continue;
                    }
                    // Always drop the lazy snapshot cache and rect-root scratch on surviving arrays:
                    // RemoveAtSwapBack/Set/SetTransforms only set m_Dirty without releasing the
                    // previous snapshot's TransformsHandle, which could still pin a domain Transform.
                    data.ReleaseCachedSnapshot();
                    data.m_UniqueRectRoots.Clear();
                    data.m_Dirty = true;
                    for (int j = data.m_Transforms.Count - 1; j >= 0; j--)
                    {
                        var t = data.m_Transforms[j];
                        if (t is null || t.m_Destroyed)
                            data.m_Transforms.RemoveAt(j);
                    }
                }
            }
        }

        /// <summary>Frees tracked <see cref="GCHandle"/>s for <paramref name="generation"/> after
        /// domain unload finishes when <paramref name="freeHandles"/> confirms no old-domain
        /// finalizer can still call <see cref="Destroy"/> on them.</summary>
        internal static void FinishDomainUnload(int generation, bool freeHandles)
        {
            if (generation == 0) return;
            lock (s_LiveLock)
            {
                if (s_Live.Count == 0) return;
                List<TransformAccessArrayData> remaining = null;
                foreach (var data in s_Live)
                    if (data.m_DomainGeneration == generation)
                        (remaining ??= new List<TransformAccessArrayData>()).Add(data);
                if (remaining == null) return;
                for (int i = 0; i < remaining.Count; i++)
                {
                    var data = remaining[i];
                    s_Live.Remove(data);
                    if (freeHandles)
                    {
                        data.ReleaseCachedSnapshot();
                        if (data.m_Self.IsAllocated) data.m_Self.Free();
                    }
                }
            }
        }

        static void FreeSnapshot(SnapshotHeader* header)
        {
            header->Magic = 0;
            if (header->TransformsHandle != IntPtr.Zero)
            {
                var handle = GCHandle.FromIntPtr(header->TransformsHandle);
                header->TransformsHandle = IntPtr.Zero;
                if (handle.IsAllocated) handle.Free();
            }
            NativeMemory.AlignedFree((byte*)header - JobDataPairSize);
        }

        void ReleaseCachedSnapshot()
        {
            byte* snap;
            lock (s_LiveLock)
            {
                snap = m_CachedSnapshot;
                if (snap == null) return;
                m_CachedSnapshot = null;
                m_CachedCount = 0;
                m_CachedTopologyVersion = -1;
                m_Dirty = true;
            }
            var header = (SnapshotHeader*)(snap + JobDataPairSize);
            if (Interlocked.Decrement(ref header->RefCount) == 0)
                FreeSnapshot(header);
        }

        internal int Count => m_Transforms.Count;

        /// <summary>The capacity as set (Unity 6000.0.71f1, tests/projects/transformaccess): one
        /// below the length is ignored, compared unsigned, so a negative one is kept as it is and
        /// reads back negative.</summary>
        internal int Capacity
        {
            get => m_Capacity;
            set
            {
                if ((uint)value < (uint)m_Transforms.Count) return;
                m_Capacity = value;
            }
        }

        internal const string NoJobCount = "Assertion failed on expression: 'desiredJobCount != 0'";

        /// <summary>Room for <paramref name="count"/> transforms: past the capacity (compared
        /// unsigned) it becomes twice that count, for Add and SetTransforms alike.</summary>
        void Reserve(int count)
        {
            if ((uint)count > (uint)m_Capacity) m_Capacity = count * 2;
        }

        internal void SetTransforms(UnityEngine.Transform[] transforms)
        {
            Reserve(transforms.Length);
            m_Transforms.Clear();
            m_Transforms.AddRange(transforms);
            m_Dirty = true;
        }

        internal void Add(UnityEngine.Transform transform)
        {
            Reserve(m_Transforms.Count + 1);
            m_Transforms.Add(transform);
            m_Dirty = true;
        }

        internal void RemoveAtSwapBack(int index)
        {
            if ((uint)index >= (uint)m_Transforms.Count) throw new IndexOutOfRangeException($"Index {index} is out of range of '{m_Transforms.Count}' Length.");
            int last = m_Transforms.Count - 1;
            m_Transforms[index] = m_Transforms[last];
            m_Transforms.RemoveAt(last);
            m_Dirty = true;
        }

        internal UnityEngine.Transform Get(int index)
        {
            if ((uint)index >= (uint)m_Transforms.Count) throw new IndexOutOfRangeException($"Index {index} is out of range of '{m_Transforms.Count}' Length.");
            var transform = m_Transforms[index];
            return transform == null ? null : transform;
        }

        internal void Set(int index, UnityEngine.Transform transform)
        {
            if ((uint)index >= (uint)m_Transforms.Count) throw new IndexOutOfRangeException($"Index {index} is out of range of '{m_Transforms.Count}' Length.");
            m_Transforms[index] = transform;
            m_Dirty = true;
        }

        bool IsCacheValid(int count)
        {
            return !m_Dirty
                && m_CachedSnapshot != null
                && m_CachedCount == count
                && m_CachedTopologyVersion == TransformWorldNative.TopologyVersion;
        }

        void RebuildSnapshot(int count)
        {
            ReleaseCachedSnapshot();

            if (m_Keys.Length < count)
            {
                int size = Math.Max(count, 16);
                m_Keys = new int[size];
                m_Order = new int[size];
            }
            m_HeaderToGroup.Clear();
            m_UniqueHeaders.Clear();
            m_UniqueRectRoots.Clear();

            for (int i = 0; i < count; i++)
            {
                var t = m_Transforms[i];
                if ((object)t == null || t.m_Destroyed || t.m_Header == null)
                {
                    m_Keys[i] = int.MaxValue;
                    continue;
                }
                var h = t.m_Header;
                nint ptr = (nint)h;
                if (!m_HeaderToGroup.TryGetValue(ptr, out int key))
                {
                    key = m_UniqueHeaders.Count;
                    m_HeaderToGroup[ptr] = key;
                    m_UniqueHeaders.Add(ptr);
                    if ((Volatile.Read(ref h->Flags) & TransformHierarchyHeader.HierarchyFlagHasRect) != 0)
                        m_UniqueRectRoots.Add(t.root);
                }
                m_Keys[i] = key;
            }

            for (int i = 0; i < count; i++) m_Order[i] = i;
            if (count > 1)
                m_Order.AsSpan(0, count).Sort(m_OrderComparison);

            m_LastGroups.Clear();
            for (int i = 0; i < count;)
            {
                int j = i;
                int g = m_Keys[m_Order[i]];
                while (j < count && m_Keys[m_Order[j]] == g) j++;
                m_LastGroups.Add((i, j));
                i = j;
            }

            int sortedToUserOffset = (JobDataPairSize + sizeof(SnapshotHeader) + 15) & ~15;
            int accessOffset = (sortedToUserOffset + count * sizeof(int) + 15) & ~15;
            int uniqueHeadersOffset = (accessOffset + count * sizeof(UnityEngine.Jobs.TransformAccess) + 15) & ~15;
            int uniqueCount = m_UniqueHeaders.Count;
            int totalBytes = uniqueHeadersOffset + uniqueCount * sizeof(nint) + 16;

            var memory = (byte*)NativeMemory.AlignedAlloc((nuint)totalBytes, 16);
            NativeMemory.Clear(memory, (nuint)totalBytes);

            var header = (SnapshotHeader*)(memory + JobDataPairSize);
            header->Magic = Magic;
            header->Count = count;
            header->RefCount = 1; // owned by TransformAccessArrayData
            header->UniqueHeaderCount = uniqueCount;
            var snapTransforms = count > 0 ? m_Transforms.ToArray() : Array.Empty<UnityEngine.Transform>();
            header->TransformsHandle = count > 0 ? GCHandle.ToIntPtr(GCHandle.Alloc(snapTransforms)) : IntPtr.Zero;
            header->SortedToUserOffset = sortedToUserOffset;
            header->AccessOffset = accessOffset;
            header->UniqueHeadersOffset = uniqueHeadersOffset;

            int* sortedToUser = (int*)(memory + sortedToUserOffset);
            var access = (UnityEngine.Jobs.TransformAccess*)(memory + accessOffset);
            for (int i = 0; i < count; i++)
            {
                int userIdx = m_Order[i];
                sortedToUser[i] = userIdx;
                var t = m_Transforms[userIdx];
                if ((object)t != null && !t.m_Destroyed && t.m_Header != null)
                    access[i] = new UnityEngine.Jobs.TransformAccess(t.m_Header, t.m_Slot);
                else
                    access[i] = new UnityEngine.Jobs.TransformAccess(null, -1);
            }
            var uniqueHeaders = (nint*)(memory + uniqueHeadersOffset);
            for (int i = 0; i < uniqueCount; i++)
                uniqueHeaders[i] = m_UniqueHeaders[i];

            // ReadWrite TransformJobData at offset 0.
            *(IntPtr*)(memory + 0) = (IntPtr)header;
            *(int*)(memory + IntPtr.Size) = 0;
            // ReadOnly TransformJobData at offset 16.
            *(IntPtr*)(memory + 16) = (IntPtr)header;
            *(int*)(memory + 16 + IntPtr.Size) = 1;

            m_CachedSnapshot = memory;
            m_CachedCount = count;
            m_CachedTopologyVersion = TransformWorldNative.TopologyVersion;
            m_Dirty = false;
        }

        /// <summary>The job data a transform job reads (refcounted; released when the job is synced).</summary>
        internal IntPtr PrepareForJob(bool readOnly)
        {
            if (m_Capacity < 0) UnityEngine.Debug.LogAssertion(NoJobCount);
            int count = m_Transforms.Count;
            if (!IsCacheValid(count))
                RebuildSnapshot(count);

            // Sync RectTransform local positions only when no transform jobs are pending: while any
            // transform job is active, no main-thread RectTransform setter can run (they call
            // SyncJobs()), prior main-thread edits already synced h->LocalPos eagerly, and deferred
            // write-job SoA values are newer than managed m_AnchoredPosition.
            if (!JobSystem.TransformJobsPending)
            {
                for (int i = 0; i < m_UniqueRectRoots.Count; i++)
                    m_UniqueRectRoots[i].SyncRectLocalPositionsSubtree();
            }

            var header = (SnapshotHeader*)(m_CachedSnapshot + JobDataPairSize);
            Interlocked.Increment(ref header->RefCount);
            return (IntPtr)(m_CachedSnapshot + (readOnly ? 16 : 0));
        }

        /// <summary>Propagates every dirty hierarchy in the snapshot once all job dependencies have
        /// completed and before parallel read-only transform job workers start reading them.</summary>
        internal static void PrepareReadOnlyBeforeRun(IntPtr jobData)
        {
            if (jobData == IntPtr.Zero) return;
            var header = *(SnapshotHeader**)jobData;
            if (header == null || header->Magic != Magic || header->UniqueHeaderCount <= 0) return;
            bool measured = Compat.TransformLocalPoseMatrixMeasured;
            var basePtr = (byte*)header - JobDataPairSize;
            var uniqueHeaders = (nint*)(basePtr + header->UniqueHeadersOffset);
            int count = header->UniqueHeaderCount;
            for (int i = 0; i < count; i++)
            {
                var h = (TransformHierarchyHeader*)uniqueHeaders[i];
                if (h != null && (Volatile.Read(ref h->Flags) & (TransformHierarchyHeader.HierarchyFlagDirty | TransformHierarchyHeader.HierarchyFlagPropagating)) != 0)
                    TransformWorldNative.PropagateHierarchy(h, measured);
            }
        }

        static readonly object s_PendingListenerLock = new object();
        static readonly List<IntPtr> s_PendingListenerSnapshots = new List<IntPtr>();
        static int s_HasPendingListeners;

        /// <summary>Releases a transform job's reference to its snapshot and delivers any pending
        /// managed listeners on the main thread once all active transform jobs have drained.</summary>
        internal static void ReleaseJobData(IntPtr jobData)
        {
            if (jobData == IntPtr.Zero) return;
            var header = *(SnapshotHeader**)jobData;
            if (header == null || header->Magic != Magic) return;

            int isReadOnly = *(int*)((byte*)jobData + IntPtr.Size);
            bool hasWriteListeners = isReadOnly == 0 && header->TransformsHandle != IntPtr.Zero;

            if (JobSystem.TransformJobsPending)
            {
                // Keep this write job's snapshot alive until the last pending transform job drains
                // so we never mutate slab flags/LocalPos or clear HierarchyFlagJobWritten while
                // dependent transform jobs are still running on workers.
                if (hasWriteListeners)
                {
                    lock (s_PendingListenerLock)
                    {
                        s_PendingListenerSnapshots.Add(jobData);
                        Volatile.Write(ref s_HasPendingListeners, 1);
                    }
                    return;
                }
                if (Interlocked.Decrement(ref header->RefCount) == 0)
                    FreeSnapshot(header);
                return;
            }

            List<IntPtr> queued = null;
            if (Volatile.Read(ref s_HasPendingListeners) != 0)
            {
                lock (s_PendingListenerLock)
                {
                    if (s_PendingListenerSnapshots.Count > 0)
                    {
                        queued = new List<IntPtr>(s_PendingListenerSnapshots);
                        s_PendingListenerSnapshots.Clear();
                    }
                    Volatile.Write(ref s_HasPendingListeners, 0);
                }
            }

            try
            {
                if (queued != null || hasWriteListeners)
                {
                    bool dispatch = ObjectDispatch.HasTransformTracking;
                    bool motion = FrameBuilder.IsMotionSeeded;

                    // Pass 1: clear per-node NodeFlagJobWritten and deliver per-node managed listeners
                    // across all drained write snapshots (in completion order) before clearing
                    // HierarchyFlagJobWritten so chained write jobs sharing a hierarchy never drop each
                    // other's notifications.
                    if (queued != null)
                    {
                        for (int q = 0; q < queued.Count; q++)
                            DeliverWriteSnapshotPass1(queued[q], dispatch, motion);
                    }
                    if (hasWriteListeners)
                        DeliverWriteSnapshotPass1(jobData, dispatch, motion);

                    // Pass 2: clear HierarchyFlagJobWritten once all drained snapshots' nodes are synced.
                    if (queued != null)
                    {
                        for (int q = 0; q < queued.Count; q++)
                            ClearWriteSnapshotHierarchyFlags(queued[q]);
                    }
                    if (hasWriteListeners)
                        ClearWriteSnapshotHierarchyFlags(jobData);
                }
            }
            finally
            {
                if (queued != null)
                {
                    for (int q = 0; q < queued.Count; q++)
                    {
                        var qHeader = *(SnapshotHeader**)queued[q];
                        if (qHeader != null && qHeader->Magic == Magic
                            && Interlocked.Decrement(ref qHeader->RefCount) == 0)
                            FreeSnapshot(qHeader);
                    }
                }
                if (Interlocked.Decrement(ref header->RefCount) == 0)
                    FreeSnapshot(header);
            }
        }

        static UnityEngine.Transform[] SnapshotTransformsOf(IntPtr jobData)
        {
            var header = *(SnapshotHeader**)jobData;
            if (header == null || header->Magic != Magic || header->TransformsHandle == IntPtr.Zero)
                return null;
            var handle = GCHandle.FromIntPtr(header->TransformsHandle);
            return handle.IsAllocated ? handle.Target as UnityEngine.Transform[] : null;
        }

        static void DeliverWriteSnapshotPass1(IntPtr jobData, bool dispatch, bool motion)
        {
            var transforms = SnapshotTransformsOf(jobData);
            if (transforms == null) return;
            for (int i = 0; i < transforms.Length; i++)
            {
                var t = transforms[i];
                if ((object)t == null || t.m_Destroyed || t.m_Header == null) continue;
                var h = t.m_Header;
                int slot = t.m_Slot;
                if ((h->NodeFlags[slot] & TransformHierarchyHeader.NodeFlagJobWritten) == 0) continue;
                h->NodeFlags[slot] &= ~TransformHierarchyHeader.NodeFlagJobWritten;
                t.OnJobWriteComplete(dispatch, motion);
            }
        }

        static void ClearWriteSnapshotHierarchyFlags(IntPtr jobData)
        {
            var transforms = SnapshotTransformsOf(jobData);
            if (transforms == null) return;
            bool clearedAny = false;
            for (int i = 0; i < transforms.Length; i++)
            {
                var t = transforms[i];
                if ((object)t != null && !t.m_Destroyed && t.m_Header != null)
                {
                    t.m_Header->Flags &= ~TransformHierarchyHeader.HierarchyFlagJobWritten;
                    clearedAny = true;
                }
            }
            if (clearedAny)
                RenderWorldNative.BumpTransformEpoch();
        }

        /// <summary>Ranges of sorted indices, whole hierarchies each, at most <paramref name="maxChunks"/>.</summary>
        internal List<(int Begin, int End)> HierarchyRanges(int maxChunks)
        {
            var groups = m_LastGroups;
            var chunks = m_LastChunks;
            chunks.Clear();
            if (groups.Count == 0)
            {
                chunks.Add((0, 0));
                return chunks;
            }
            int n = Math.Max(1, Math.Min(maxChunks, groups.Count));
            for (int c = 0; c < n; c++)
            {
                int first = groups.Count * c / n, last = groups.Count * (c + 1) / n;
                chunks.Add((groups[first].Begin, groups[last - 1].End));
            }
            return chunks;
        }

        internal static IntPtr SnapshotSortedToUser(IntPtr snapshot)
        {
            var header = (SnapshotHeader*)snapshot;
            if (header->Magic != Magic) throw new InvalidOperationException("Not a transform job's TransformAccessArray");
            return (IntPtr)((byte*)header - JobDataPairSize + header->SortedToUserOffset);
        }

        internal static IntPtr SnapshotAccess(IntPtr snapshot)
        {
            var header = (SnapshotHeader*)snapshot;
            if (header->Magic != Magic) throw new InvalidOperationException("Not a transform job's TransformAccessArray");
            return (IntPtr)((byte*)header - JobDataPairSize + header->AccessOffset);
        }
    }
}
