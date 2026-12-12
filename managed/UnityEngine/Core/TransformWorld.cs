using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;

namespace Unbound.Runtime
{
    /// <summary>
    /// Pinned native SoA header for one root transform hierarchy.
    /// Layout matches <c>TransformHierarchyHeader</c> in <c>crates/unbound-world/src/hierarchy.rs</c>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct TransformHierarchyHeader
    {
        internal const uint NodeFlagWorldDirty = 1u << 0;
        internal const uint NodeFlagHasChanged = 1u << 1;
        internal const uint NodeFlagIsRect = 1u << 2;
        internal const uint NodeFlagAlive = 1u << 3;
        internal const uint NodeFlagHasChildren = 1u << 4;
        internal const uint NodeFlagJobWritten = 1u << 5;

        internal const uint HierarchyFlagDirty = 1u << 0;
        internal const uint HierarchyFlagHasRect = 1u << 1;
        internal const uint HierarchyFlagReleased = 1u << 2;
        internal const uint HierarchyFlagManagedFallback = 1u << 3;
        internal const uint HierarchyFlagPartialRead = 1u << 4;
        internal const uint HierarchyFlagJobWritten = 1u << 5;
        internal const uint HierarchyFlagPropagating = 1u << 6;

        internal uint Count;
        internal uint Capacity;
        internal uint LiveCount;
        internal uint Flags;
        internal uint HierarchyVersion;
        internal uint WorldIndex;

        internal Vector3* LocalPos;
        internal Quaternion* LocalRot;
        internal Vector3* LocalScale;
        internal int* ParentIdx;
        internal Vector3* WorldPos;
        internal Quaternion* WorldRot;
        internal Vector3* WorldLossyScale;
        internal Matrix4x4* LocalToWorld;
        internal int* Versions;
        internal int* PoseVersions;
        internal uint* NodeFlags;
        internal int* InstanceIds;
    }

    /// <summary>
    /// The native world's C function table (<c>crates/unbound-world/src/ffi.rs</c>, identical layout).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct WorldApi
    {
        internal const uint CurrentVersion = 4;

        internal uint Version;
        internal delegate* unmanaged[Cdecl]<int, int, uint, TransformHierarchyHeader*> CreateRoot;
        internal delegate* unmanaged[Cdecl]<TransformHierarchyHeader*, void> DestroyHierarchy;
        internal delegate* unmanaged[Cdecl]<TransformHierarchyHeader*, uint, void> Reserve;
        internal delegate* unmanaged[Cdecl]<TransformHierarchyHeader*, int, float*, float*, float*, int, int, uint, int, int> AppendNode;
        internal delegate* unmanaged[Cdecl]<TransformHierarchyHeader*, uint, uint> TombstoneSubtree;
        internal delegate* unmanaged[Cdecl]<TransformHierarchyHeader*, uint, int*, void> CompactAndReserve;
        internal delegate* unmanaged[Cdecl]<TransformHierarchyHeader*, uint, void> ResetForRebuild;
        internal delegate* unmanaged[Cdecl]<TransformHierarchyHeader*, uint, int, void> MarkSubtreeDirty;
        internal delegate* unmanaged[Cdecl]<TransformHierarchyHeader*, uint, int, void> EnsureWorld;
        internal delegate* unmanaged[Cdecl]<TransformHierarchyHeader*, int, void> PropagateHierarchy;
        internal delegate* unmanaged[Cdecl]<int, int, uint> PropagateAll;
        internal delegate* unmanaged[Cdecl]<TransformHierarchyHeader*, uint, float*, void> WorldToLocalMatrix;
        internal delegate* unmanaged[Cdecl]<TransformHierarchyHeader*, uint, float*, float*, void> TransformPoint;
        internal delegate* unmanaged[Cdecl]<TransformHierarchyHeader*, uint, float*, float*, void> InverseTransformPoint;
        internal delegate* unmanaged[Cdecl]<TransformHierarchyHeader*, uint, float*, float*, void> InverseHierarchyRotation;
        internal delegate* unmanaged[Cdecl]<void> ResetAll;
        internal delegate* unmanaged[Cdecl]<void*> ParticleApi;
        internal delegate* unmanaged[Cdecl]<void*> RenderWorldApi;
        internal delegate* unmanaged[Cdecl]<void*> SkinningApi;
    }

    /// <summary>
    /// Managed bridge to <c>crates/unbound-world</c> with a layout-identical unmanaged slab fallback
    /// for standalone processes where no native <see cref="WorldApi"/> is installed.
    /// </summary>
    internal static unsafe class TransformWorldNative
    {
        static WorldApi* s_Api;
        static long s_TopologyVersion;

        // Tracked fallback headers for standalone disconnected processes (`!HasNative`).
        static readonly object s_FallbackLock = new object();
        static readonly List<nint> s_FallbackHeaders = new List<nint>();
        static volatile bool s_HasFallbackHeaders;
        // Root headers enqueued by GC finalizers of abandoned Transforms, drained safely on the main thread.
        static readonly ConcurrentQueue<nint> s_LeakedHeaders = new ConcurrentQueue<nint>();
        static int s_HasLeakedHeaders;
        [ThreadStatic] static byte[] t_SubtreeMarks;
        [ThreadStatic] static Matrix4x4[] t_LocalTrs;

        internal static bool HasNative => s_Api != null;
        internal static long TopologyVersion => System.Threading.Volatile.Read(ref s_TopologyVersion);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void BumpTopologyVersion() => System.Threading.Interlocked.Increment(ref s_TopologyVersion);

        internal static void Install(void* table)
        {
            if (table == null) return;
            var api = (WorldApi*)table;
            if (api->Version != WorldApi.CurrentVersion)
                throw new InvalidOperationException($"native world version {api->Version}, managed expects {WorldApi.CurrentVersion}");
            s_Api = api;
            if (api->ParticleApi != null)
                ParticleNative.Install(api->ParticleApi());
            if (api->RenderWorldApi != null)
                RenderWorldNative.Install(api->RenderWorldApi());
            if (api->SkinningApi != null)
                SkinningNative.Install(api->SkinningApi());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool IsNativeHeader(TransformHierarchyHeader* header) =>
            s_Api != null && (header->Flags & TransformHierarchyHeader.HierarchyFlagManagedFallback) == 0;

        internal static void EnqueueLeakedHeader(TransformHierarchyHeader* header)
        {
            if (header == null) return;
            s_LeakedHeaders.Enqueue((nint)header);
            Interlocked.Exchange(ref s_HasLeakedHeaders, 1);
        }

        /// <summary>Frees any leaked root headers queued by GC finalizers when no transform jobs are pending.</summary>
        internal static void DrainLeakedHeaders()
        {
            if (Volatile.Read(ref s_HasLeakedHeaders) == 0) return;
            if (Unbound.Runtime.Jobs.JobSystem.TransformJobsPending) return;
            if (Interlocked.Exchange(ref s_HasLeakedHeaders, 0) == 0) return;
            while (s_LeakedHeaders.TryDequeue(out nint ptr))
            {
                if (ptr != 0)
                    DestroyHierarchy((TransformHierarchyHeader*)ptr);
            }
        }

        /// <summary>Frees every registered native and fallback hierarchy. Caller must ensure no live
        /// managed <see cref="Transform"/> or in-flight job will dereference previously created headers.</summary>
        internal static void ResetAll()
        {
            Interlocked.Exchange(ref s_HasLeakedHeaders, 0);
            while (s_LeakedHeaders.TryDequeue(out _)) { }
            BumpTopologyVersion();
            SceneRegistry.BumpHierarchyRevision();
            RenderWorldNative.ResetAll();
            SkinningNative.ResetRetained();
            ParticleMeshNative.ResetBuffers();
            var api = s_Api;
            if (api != null)
                api->ResetAll();
            if (s_HasFallbackHeaders)
            {
                lock (s_FallbackLock)
                {
                    for (int i = 0; i < s_FallbackHeaders.Count; i++)
                    {
                        var h = (TransformHierarchyHeader*)s_FallbackHeaders[i];
                        FreeFallbackSlab(h);
                        NativeMemory.AlignedFree(h);
                    }
                    s_FallbackHeaders.Clear();
                    s_HasFallbackHeaders = false;
                }
            }
        }

        internal static TransformHierarchyHeader* CreateRoot(bool isRect, int instanceId, uint capacity = 1)
        {
            if (Volatile.Read(ref s_HasLeakedHeaders) != 0) DrainLeakedHeaders();
            BumpTopologyVersion();
            var api = s_Api;
            if (api != null)
                return api->CreateRoot(isRect ? 1 : 0, instanceId, capacity);
            return FallbackCreateRoot(isRect, instanceId, capacity);
        }

        internal static void DestroyHierarchy(TransformHierarchyHeader* header)
        {
            if (header == null) return;
            BumpTopologyVersion();
            if (IsNativeHeader(header))
                s_Api->DestroyHierarchy(header);
            else
                FallbackDestroyHierarchy(header);
        }

        internal static void Reserve(TransformHierarchyHeader* header, uint newCapacity)
        {
            if (header == null) return;
            if (IsNativeHeader(header))
                s_Api->Reserve(header, newCapacity);
            else
                FallbackReserve(header, newCapacity);
        }

        internal static int AppendNode(
            TransformHierarchyHeader* header,
            int parentSlot,
            in Vector3 localPos,
            in Quaternion localRot,
            in Vector3 localScale,
            int version,
            int poseVersion,
            uint nodeFlags,
            int instanceId)
        {
            if (header == null) return -1;
            BumpTopologyVersion();
            if (IsNativeHeader(header))
            {
                Vector3 lp = localPos;
                Quaternion lr = localRot;
                Vector3 ls = localScale;
                return s_Api->AppendNode(header, parentSlot, &lp.x, &lr.x, &ls.x, version, poseVersion, nodeFlags, instanceId);
            }
            return FallbackAppendNode(header, parentSlot, localPos, localRot, localScale, version, poseVersion, nodeFlags, instanceId);
        }

        internal static uint TombstoneSubtree(TransformHierarchyHeader* header, uint slot)
        {
            if (header == null) return 0;
            BumpTopologyVersion();
            if (IsNativeHeader(header))
                return s_Api->TombstoneSubtree(header, slot);
            return FallbackTombstoneSubtree(header, slot);
        }

        internal static void CompactAndReserve(TransformHierarchyHeader* header, uint newCapacity, int* outSlotMap)
        {
            if (header == null) return;
            BumpTopologyVersion();
            if (IsNativeHeader(header))
                s_Api->CompactAndReserve(header, newCapacity, outSlotMap);
            else
                FallbackCompactAndReserve(header, newCapacity, outSlotMap);
        }

        internal static void ResetForRebuild(TransformHierarchyHeader* header, uint capacity)
        {
            if (header == null) return;
            BumpTopologyVersion();
            if (IsNativeHeader(header))
                s_Api->ResetForRebuild(header, capacity);
            else
                FallbackResetForRebuild(header, capacity);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void MarkSubtreeDirty(TransformHierarchyHeader* header, uint slot, bool poseChanged)
        {
            if (header == null) return;
            if (IsNativeHeader(header))
                s_Api->MarkSubtreeDirty(header, slot, poseChanged ? 1 : 0);
            else
                FallbackMarkSubtreeDirty(header, slot, poseChanged);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void EnsureWorld(TransformHierarchyHeader* header, uint slot, bool measured)
        {
            if (header == null) return;
            if (IsNativeHeader(header))
                s_Api->EnsureWorld(header, slot, measured ? 1 : 0);
            else
                FallbackEnsureWorld(header, slot, measured);
        }

        internal static void PropagateHierarchy(TransformHierarchyHeader* header, bool measured)
        {
            if (header == null) return;
            if (IsNativeHeader(header))
                s_Api->PropagateHierarchy(header, measured ? 1 : 0);
            else
                FallbackPropagateHierarchy(header, measured);
        }

        internal static uint PropagateAll(bool measured, bool includeRect = false)
        {
            if (Volatile.Read(ref s_HasLeakedHeaders) != 0) DrainLeakedHeaders();
            uint total = 0;
            var api = s_Api;
            if (api != null)
                total += api->PropagateAll(measured ? 1 : 0, includeRect ? 1 : 0);
            if (s_HasFallbackHeaders)
            {
                lock (s_FallbackLock)
                {
                    for (int i = 0; i < s_FallbackHeaders.Count; i++)
                    {
                        var h = (TransformHierarchyHeader*)s_FallbackHeaders[i];
                        if ((Volatile.Read(ref h->Flags) & TransformHierarchyHeader.HierarchyFlagDirty) == 0) continue;
                        if (!includeRect && (Volatile.Read(ref h->Flags) & TransformHierarchyHeader.HierarchyFlagHasRect) != 0) continue;
                        FallbackPropagateHierarchy(h, measured);
                        total++;
                    }
                }
            }
            return total;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Matrix4x4 WorldToLocalMatrix(TransformHierarchyHeader* header, uint slot)
        {
            if (header == null) return Matrix4x4.identity;
            if (IsNativeHeader(header))
            {
                Matrix4x4 result = default;
                s_Api->WorldToLocalMatrix(header, slot, &result.m00);
                return result;
            }
            return FallbackWorldToLocalMatrix(header, slot);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector3 TransformPoint(TransformHierarchyHeader* header, uint slot, Vector3 point)
        {
            if (header == null) return point;
            if (IsNativeHeader(header))
            {
                Vector3 result = default;
                s_Api->TransformPoint(header, slot, &point.x, &result.x);
                return result;
            }
            return FallbackTransformPoint(header, slot, point);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector3 InverseTransformPoint(TransformHierarchyHeader* header, uint slot, Vector3 point)
        {
            if (header == null) return point;
            if (IsNativeHeader(header))
            {
                Vector3 result = default;
                s_Api->InverseTransformPoint(header, slot, &point.x, &result.x);
                return result;
            }
            return FallbackInverseTransformPoint(header, slot, point);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Quaternion InverseHierarchyRotation(TransformHierarchyHeader* header, uint slot, Quaternion rotation)
        {
            if (header == null) return rotation;
            if (IsNativeHeader(header))
            {
                Quaternion result = default;
                s_Api->InverseHierarchyRotation(header, slot, &rotation.x, &result.x);
                return result;
            }
            return FallbackInverseHierarchyRotation(header, slot, rotation);
        }

        // ------------------------------------------------------------------ unmanaged C# fallback

        const nuint SlabAlign = 16;

        static nuint AlignUp(nuint offset) => (offset + (SlabAlign - 1)) & ~(SlabAlign - 1);

        static void AllocFallbackSlab(TransformHierarchyHeader* header, uint capacity)
        {
            nuint cap = Math.Max(1u, capacity);
            nuint off = 0;
            nuint Next(nuint elemSize)
            {
                off = AlignUp(off);
                nuint start = off;
                off += checked(cap * elemSize);
                return start;
            }

            nuint oLocalPos = Next((nuint)sizeof(Vector3));
            nuint oLocalRot = Next((nuint)sizeof(Quaternion));
            nuint oLocalScale = Next((nuint)sizeof(Vector3));
            nuint oParentIdx = Next(sizeof(int));
            nuint oWorldPos = Next((nuint)sizeof(Vector3));
            nuint oWorldRot = Next((nuint)sizeof(Quaternion));
            nuint oWorldLossy = Next((nuint)sizeof(Vector3));
            nuint oLtw = Next((nuint)sizeof(Matrix4x4));
            nuint oVersions = Next(sizeof(int));
            nuint oPoseVersions = Next(sizeof(int));
            nuint oNodeFlags = Next(sizeof(uint));
            nuint oInstanceIds = Next(sizeof(int));
            nuint total = AlignUp(off);

            byte* mem = (byte*)NativeMemory.AlignedAlloc(total, SlabAlign);
            NativeMemory.Clear(mem, total);
            header->LocalPos = (Vector3*)(mem + oLocalPos);
            header->LocalRot = (Quaternion*)(mem + oLocalRot);
            header->LocalScale = (Vector3*)(mem + oLocalScale);
            header->ParentIdx = (int*)(mem + oParentIdx);
            header->WorldPos = (Vector3*)(mem + oWorldPos);
            header->WorldRot = (Quaternion*)(mem + oWorldRot);
            header->WorldLossyScale = (Vector3*)(mem + oWorldLossy);
            header->LocalToWorld = (Matrix4x4*)(mem + oLtw);
            header->Versions = (int*)(mem + oVersions);
            header->PoseVersions = (int*)(mem + oPoseVersions);
            header->NodeFlags = (uint*)(mem + oNodeFlags);
            header->InstanceIds = (int*)(mem + oInstanceIds);
            header->Capacity = (uint)cap;
        }

        static void FreeFallbackSlab(TransformHierarchyHeader* header)
        {
            if (header->LocalPos != null)
            {
                NativeMemory.AlignedFree(header->LocalPos);
                header->LocalPos = null;
                header->LocalRot = null;
                header->LocalScale = null;
                header->ParentIdx = null;
                header->WorldPos = null;
                header->WorldRot = null;
                header->WorldLossyScale = null;
                header->LocalToWorld = null;
                header->Versions = null;
                header->PoseVersions = null;
                header->NodeFlags = null;
                header->InstanceIds = null;
                header->Capacity = 0;
            }
        }

        static TransformHierarchyHeader* FallbackCreateRoot(bool isRect, int instanceId, uint capacity)
        {
            var h = (TransformHierarchyHeader*)NativeMemory.AlignedAlloc((nuint)sizeof(TransformHierarchyHeader), SlabAlign);
            NativeMemory.Clear(h, (nuint)sizeof(TransformHierarchyHeader));
            h->Count = 1;
            h->LiveCount = 1;
            h->Flags = TransformHierarchyHeader.HierarchyFlagDirty
                | TransformHierarchyHeader.HierarchyFlagManagedFallback
                | (isRect ? TransformHierarchyHeader.HierarchyFlagHasRect : 0u);
            h->HierarchyVersion = 1;
            h->WorldIndex = uint.MaxValue;
            AllocFallbackSlab(h, capacity);
            h->LocalPos[0] = Vector3.zero;
            h->LocalRot[0] = Quaternion.identity;
            h->LocalScale[0] = Vector3.one;
            h->ParentIdx[0] = -1;
            h->WorldPos[0] = Vector3.zero;
            h->WorldRot[0] = Quaternion.identity;
            h->WorldLossyScale[0] = Vector3.one;
            h->LocalToWorld[0] = Matrix4x4.identity;
            h->Versions[0] = 0;
            h->PoseVersions[0] = 0;
            h->NodeFlags[0] = TransformHierarchyHeader.NodeFlagAlive
                | TransformHierarchyHeader.NodeFlagWorldDirty
                | TransformHierarchyHeader.NodeFlagHasChanged
                | (isRect ? TransformHierarchyHeader.NodeFlagIsRect : 0u);
            h->InstanceIds[0] = instanceId;
            lock (s_FallbackLock)
            {
                h->WorldIndex = (uint)s_FallbackHeaders.Count;
                s_FallbackHeaders.Add((nint)h);
                s_HasFallbackHeaders = true;
            }
            return h;
        }

        static void FallbackDestroyHierarchy(TransformHierarchyHeader* header)
        {
            lock (s_FallbackLock)
            {
                int idx = (int)header->WorldIndex;
                if ((uint)idx < (uint)s_FallbackHeaders.Count && s_FallbackHeaders[idx] == (nint)header)
                {
                    int last = s_FallbackHeaders.Count - 1;
                    if (idx < last)
                    {
                        var moved = (TransformHierarchyHeader*)s_FallbackHeaders[last];
                        s_FallbackHeaders[idx] = (nint)moved;
                        moved->WorldIndex = (uint)idx;
                    }
                    s_FallbackHeaders.RemoveAt(last);
                    s_HasFallbackHeaders = s_FallbackHeaders.Count > 0;
                }
            }
            FreeFallbackSlab(header);
            NativeMemory.AlignedFree(header);
        }

        static void FallbackReserve(TransformHierarchyHeader* header, uint newCapacity)
        {
            uint target = Math.Max(1u, Math.Max(newCapacity, header->Count));
            if (target == header->Capacity) return;
            uint count = header->Count;
            var fresh = *header;
            fresh.HierarchyVersion++;
            AllocFallbackSlab(&fresh, target);
            if (count > 0 && header->LocalPos != null)
            {
                Buffer.MemoryCopy(header->LocalPos, fresh.LocalPos, target * (nuint)sizeof(Vector3), count * (nuint)sizeof(Vector3));
                Buffer.MemoryCopy(header->LocalRot, fresh.LocalRot, target * (nuint)sizeof(Quaternion), count * (nuint)sizeof(Quaternion));
                Buffer.MemoryCopy(header->LocalScale, fresh.LocalScale, target * (nuint)sizeof(Vector3), count * (nuint)sizeof(Vector3));
                Buffer.MemoryCopy(header->ParentIdx, fresh.ParentIdx, target * sizeof(int), count * sizeof(int));
                Buffer.MemoryCopy(header->WorldPos, fresh.WorldPos, target * (nuint)sizeof(Vector3), count * (nuint)sizeof(Vector3));
                Buffer.MemoryCopy(header->WorldRot, fresh.WorldRot, target * (nuint)sizeof(Quaternion), count * (nuint)sizeof(Quaternion));
                Buffer.MemoryCopy(header->WorldLossyScale, fresh.WorldLossyScale, target * (nuint)sizeof(Vector3), count * (nuint)sizeof(Vector3));
                Buffer.MemoryCopy(header->LocalToWorld, fresh.LocalToWorld, target * (nuint)sizeof(Matrix4x4), count * (nuint)sizeof(Matrix4x4));
                Buffer.MemoryCopy(header->Versions, fresh.Versions, target * sizeof(int), count * sizeof(int));
                Buffer.MemoryCopy(header->PoseVersions, fresh.PoseVersions, target * sizeof(int), count * sizeof(int));
                Buffer.MemoryCopy(header->NodeFlags, fresh.NodeFlags, target * sizeof(uint), count * sizeof(uint));
                Buffer.MemoryCopy(header->InstanceIds, fresh.InstanceIds, target * sizeof(int), count * sizeof(int));
            }
            FreeFallbackSlab(header);
            *header = fresh;
        }

        static int FallbackAppendNode(
            TransformHierarchyHeader* header,
            int parentSlot,
            in Vector3 localPos,
            in Quaternion localRot,
            in Vector3 localScale,
            int version,
            int poseVersion,
            uint nodeFlags,
            int instanceId)
        {
            if (header->Count == header->Capacity)
            {
                ulong livePlusOne = (ulong)header->LiveCount + 1UL;
                ulong doubled = Math.Min(livePlusOne * 2UL, (ulong)int.MaxValue);
                ulong minNeeded = (ulong)header->Count + 1UL;
                uint nextCap = (uint)Math.Min(Math.Max(minNeeded, doubled), (ulong)int.MaxValue);
                FallbackReserve(header, nextCap);
            }
            uint slot = header->Count;
            header->LocalPos[slot] = localPos;
            header->LocalRot[slot] = localRot;
            header->LocalScale[slot] = localScale;
            header->ParentIdx[slot] = parentSlot;
            header->WorldPos[slot] = localPos;
            header->WorldRot[slot] = localRot;
            header->WorldLossyScale[slot] = localScale;
            header->LocalToWorld[slot] = Matrix4x4.identity;
            header->Versions[slot] = version;
            header->PoseVersions[slot] = poseVersion;
            header->NodeFlags[slot] = nodeFlags | TransformHierarchyHeader.NodeFlagAlive | TransformHierarchyHeader.NodeFlagWorldDirty;
            header->InstanceIds[slot] = instanceId;
            if (parentSlot >= 0 && (uint)parentSlot < slot)
                header->NodeFlags[parentSlot] |= TransformHierarchyHeader.NodeFlagHasChildren;
            header->Count = slot + 1;
            header->LiveCount++;
            header->Flags |= TransformHierarchyHeader.HierarchyFlagDirty
                | ((nodeFlags & TransformHierarchyHeader.NodeFlagIsRect) != 0 ? TransformHierarchyHeader.HierarchyFlagHasRect : 0u);
            header->Flags &= ~TransformHierarchyHeader.HierarchyFlagPartialRead;
            header->HierarchyVersion++;
            return (int)slot;
        }

        static uint FallbackTombstoneSubtree(TransformHierarchyHeader* header, uint slot)
        {
            int count = (int)header->Count;
            int start = (int)slot;
            if ((uint)start >= (uint)count || (header->NodeFlags[start] & TransformHierarchyHeader.NodeFlagAlive) == 0)
                return 0;

            uint removed = 0;
            if (start == 0)
            {
                for (int i = 0; i < count; i++)
                {
                    if ((header->NodeFlags[i] & TransformHierarchyHeader.NodeFlagAlive) != 0)
                    {
                        header->NodeFlags[i] = 0;
                        header->ParentIdx[i] = -2;
                        removed++;
                    }
                }
                header->LiveCount = 0;
                header->Flags &= ~TransformHierarchyHeader.HierarchyFlagHasRect;
            }
            else
            {
                var marks = t_SubtreeMarks;
                if (marks == null || marks.Length < count)
                    t_SubtreeMarks = marks = new byte[Math.Max(count, 64)];
                Array.Clear(marks, start, count - start);
                marks[start] = 1;
                header->NodeFlags[start] = 0;
                header->ParentIdx[start] = -2;
                removed = 1;
                for (int i = start + 1; i < count; i++)
                {
                    if ((header->NodeFlags[i] & TransformHierarchyHeader.NodeFlagAlive) == 0) continue;
                    int p = header->ParentIdx[i];
                    if (p >= start && marks[p] != 0)
                    {
                        marks[i] = 1;
                        header->NodeFlags[i] = 0;
                        header->ParentIdx[i] = -2;
                        removed++;
                    }
                }
                header->LiveCount = header->LiveCount > removed ? header->LiveCount - removed : 0;
                if ((header->Flags & TransformHierarchyHeader.HierarchyFlagHasRect) != 0)
                {
                    bool hasRect = false;
                    for (int i = 0; i < count; i++)
                    {
                        if ((header->NodeFlags[i] & (TransformHierarchyHeader.NodeFlagAlive | TransformHierarchyHeader.NodeFlagIsRect))
                            == (TransformHierarchyHeader.NodeFlagAlive | TransformHierarchyHeader.NodeFlagIsRect))
                        { hasRect = true; break; }
                    }
                    if (!hasRect) header->Flags &= ~TransformHierarchyHeader.HierarchyFlagHasRect;
                }
            }
            header->HierarchyVersion++;
            return removed;
        }

        static void FallbackCompactAndReserve(TransformHierarchyHeader* header, uint newCapacity, int* outSlotMap)
        {
            int oldCount = (int)header->Count;
            int live = (int)header->LiveCount;
            uint target = Math.Max(1u, Math.Max(newCapacity, (uint)live));
            if (oldCount == live)
            {
                if (target != header->Capacity) FallbackReserve(header, target);
                if (outSlotMap != null)
                    for (int i = 0; i < oldCount; i++) outSlotMap[i] = i;
                return;
            }
            var map = new int[oldCount];
            Array.Fill(map, -1);
            var fresh = *header;
            fresh.Count = 0;
            fresh.LiveCount = 0;
            fresh.Flags = header->Flags & ~TransformHierarchyHeader.HierarchyFlagHasRect;
            fresh.HierarchyVersion++;
            AllocFallbackSlab(&fresh, target);
            int write = 0;
            for (int read = 0; read < oldCount; read++)
            {
                uint nf = header->NodeFlags[read];
                if ((nf & TransformHierarchyHeader.NodeFlagAlive) == 0) continue;
                int oldP = header->ParentIdx[read];
                int newP = oldP >= 0 && oldP < oldCount ? map[oldP] : -1;
                map[read] = write;
                fresh.LocalPos[write] = header->LocalPos[read];
                fresh.LocalRot[write] = header->LocalRot[read];
                fresh.LocalScale[write] = header->LocalScale[read];
                fresh.ParentIdx[write] = newP;
                fresh.WorldPos[write] = header->WorldPos[read];
                fresh.WorldRot[write] = header->WorldRot[read];
                fresh.WorldLossyScale[write] = header->WorldLossyScale[read];
                fresh.LocalToWorld[write] = header->LocalToWorld[read];
                fresh.Versions[write] = header->Versions[read];
                fresh.PoseVersions[write] = header->PoseVersions[read];
                uint cleaned = nf & ~TransformHierarchyHeader.NodeFlagHasChildren;
                fresh.NodeFlags[write] = cleaned;
                fresh.InstanceIds[write] = header->InstanceIds[read];
                if (newP >= 0) fresh.NodeFlags[newP] |= TransformHierarchyHeader.NodeFlagHasChildren;
                if ((cleaned & TransformHierarchyHeader.NodeFlagIsRect) != 0)
                    fresh.Flags |= TransformHierarchyHeader.HierarchyFlagHasRect;
                write++;
            }
            fresh.Count = (uint)write;
            fresh.LiveCount = (uint)write;
            if (outSlotMap != null)
                for (int i = 0; i < oldCount; i++) outSlotMap[i] = map[i];
            FreeFallbackSlab(header);
            *header = fresh;
        }

        static void FallbackResetForRebuild(TransformHierarchyHeader* header, uint capacity)
        {
            uint target = Math.Max(1u, capacity);
            header->Count = 0;
            header->LiveCount = 0;
            header->Flags = TransformHierarchyHeader.HierarchyFlagDirty | TransformHierarchyHeader.HierarchyFlagManagedFallback;
            header->HierarchyVersion++;
            if (target != header->Capacity)
            {
                FreeFallbackSlab(header);
                AllocFallbackSlab(header, target);
            }
        }

        static void FallbackMarkSubtreeDirty(TransformHierarchyHeader* header, uint slot, bool poseChanged)
        {
            int count = (int)header->Count;
            int start = (int)slot;
            if ((uint)start >= (uint)count || (header->NodeFlags[start] & TransformHierarchyHeader.NodeFlagAlive) == 0)
                return;
            int poseInc = poseChanged ? 1 : 0;
            if ((header->NodeFlags[start] & TransformHierarchyHeader.NodeFlagHasChildren) == 0)
            {
                header->NodeFlags[start] |= TransformHierarchyHeader.NodeFlagWorldDirty | TransformHierarchyHeader.NodeFlagHasChanged;
                header->Versions[start]++;
                header->PoseVersions[start] += poseInc;
            }
            else if (start == 0)
            {
                for (int i = 0; i < count; i++)
                {
                    if ((header->NodeFlags[i] & TransformHierarchyHeader.NodeFlagAlive) == 0) continue;
                    header->NodeFlags[i] |= TransformHierarchyHeader.NodeFlagWorldDirty | TransformHierarchyHeader.NodeFlagHasChanged;
                    header->Versions[i]++;
                    header->PoseVersions[i] += poseInc;
                }
            }
            else
            {
                var marks = t_SubtreeMarks;
                if (marks == null || marks.Length < count)
                    t_SubtreeMarks = marks = new byte[Math.Max(count, 64)];
                Array.Clear(marks, start, count - start);
                marks[start] = 1;
                header->NodeFlags[start] |= TransformHierarchyHeader.NodeFlagWorldDirty | TransformHierarchyHeader.NodeFlagHasChanged;
                header->Versions[start]++;
                header->PoseVersions[start] += poseInc;
                for (int i = start + 1; i < count; i++)
                {
                    if ((header->NodeFlags[i] & TransformHierarchyHeader.NodeFlagAlive) == 0) continue;
                    int p = header->ParentIdx[i];
                    if (p >= start && marks[p] != 0)
                    {
                        marks[i] = 1;
                        header->NodeFlags[i] |= TransformHierarchyHeader.NodeFlagWorldDirty | TransformHierarchyHeader.NodeFlagHasChanged;
                        header->Versions[i]++;
                        header->PoseVersions[i] += poseInc;
                    }
                }
            }
            header->Flags = (header->Flags | TransformHierarchyHeader.HierarchyFlagDirty)
                & ~TransformHierarchyHeader.HierarchyFlagPartialRead;
        }

        static void FallbackPropagateHierarchy(TransformHierarchyHeader* header, bool measured)
        {
            int count = (int)header->Count;
            if (count == 0) return;

            while (true)
            {
                uint cur = Volatile.Read(ref header->Flags);
                if ((cur & TransformHierarchyHeader.HierarchyFlagPropagating) != 0)
                {
                    Thread.SpinWait(1);
                    continue;
                }
                if ((cur & TransformHierarchyHeader.HierarchyFlagDirty) == 0)
                    return;
                if (Interlocked.CompareExchange(
                    ref header->Flags,
                    cur | TransformHierarchyHeader.HierarchyFlagPropagating,
                    cur) == cur)
                    break;
            }

            bool completed = false;
            try
            {
                var localTrs = t_LocalTrs;
                if (localTrs == null || localTrs.Length < count)
                    t_LocalTrs = localTrs = new Matrix4x4[Math.Max(count, 64)];

                for (int i = 0; i < count; i++)
                {
                    uint nf = header->NodeFlags[i];
                    if ((nf & TransformHierarchyHeader.NodeFlagAlive) == 0) continue;
                    int p = header->ParentIdx[i];
                    bool dirty = (nf & TransformHierarchyHeader.NodeFlagWorldDirty) != 0;

                    if (dirty || (nf & TransformHierarchyHeader.NodeFlagHasChildren) != 0)
                    {
                        localTrs[i] = !dirty && p < 0
                            ? header->LocalToWorld[i]
                            : Matrix4x4.TRS(header->LocalPos[i], header->LocalRot[i], header->LocalScale[i], measured);
                    }
                    if (!dirty) continue;

                    if (p < 0)
                    {
                        header->LocalToWorld[i] = localTrs[i];
                        header->WorldPos[i] = header->LocalPos[i];
                        header->WorldRot[i] = header->LocalRot[i];
                    }
                    else
                    {
                        Matrix4x4 mat = localTrs[i];
                        Quaternion rot = header->LocalRot[i];
                        Vector3 pos = header->LocalPos[i];
                        for (int anc = p; anc >= 0; anc = header->ParentIdx[anc])
                        {
                            mat = Transform.MultiplyAffine(localTrs[anc], mat);
                            rot = Transform.MultiplyHierarchyRotation(header->LocalRot[anc], Transform.ReflectRotation(rot, header->LocalScale[anc]));
                            pos = Transform.RotateHierarchyPoint(header->LocalRot[anc], Vector3.Scale(pos, header->LocalScale[anc])) + header->LocalPos[anc];
                        }
                        header->LocalToWorld[i] = mat;
                        header->WorldRot[i] = rot;
                        header->WorldPos[i] = pos;
                    }
                    header->WorldLossyScale[i] = Transform.LossyScaleFromWorld(header->WorldRot[i], header->LocalToWorld[i]);
                    header->NodeFlags[i] = nf & ~TransformHierarchyHeader.NodeFlagWorldDirty;
                }
                completed = true;
            }
            finally
            {
                uint clearMask = completed
                    ? ~(TransformHierarchyHeader.HierarchyFlagDirty | TransformHierarchyHeader.HierarchyFlagPartialRead | TransformHierarchyHeader.HierarchyFlagPropagating)
                    : ~TransformHierarchyHeader.HierarchyFlagPropagating;
                Interlocked.And(ref header->Flags, clearMask);
            }
        }

        static void FallbackEnsureWorld(TransformHierarchyHeader* header, uint slot, bool measured)
        {
            int idx = (int)slot;
            if ((uint)idx >= header->Count) return;
            uint nf = header->NodeFlags[idx];
            if ((nf & TransformHierarchyHeader.NodeFlagWorldDirty) == 0) return;

            if (idx == 0)
            {
                var lp = header->LocalPos[0];
                var lr = header->LocalRot[0];
                var mat = Matrix4x4.TRS(lp, lr, header->LocalScale[0], measured);
                header->LocalToWorld[0] = mat;
                header->WorldPos[0] = lp;
                header->WorldRot[0] = lr;
                header->WorldLossyScale[0] = Transform.LossyScaleFromWorld(lr, mat);
                header->NodeFlags[0] = nf & ~TransformHierarchyHeader.NodeFlagWorldDirty;
                if (header->LiveCount <= 1)
                    header->Flags &= ~(TransformHierarchyHeader.HierarchyFlagDirty | TransformHierarchyHeader.HierarchyFlagPartialRead);
                return;
            }

            FallbackPropagateHierarchy(header, measured);
        }

        static Matrix4x4 FallbackWorldToLocalMatrix(TransformHierarchyHeader* header, uint slot)
        {
            int idx = (int)slot;
            if ((uint)idx >= header->Count) return Matrix4x4.identity;
            var inv = Transform.InverseTRS(header->LocalPos[idx], header->LocalRot[idx], header->LocalScale[idx], true);
            for (int anc = header->ParentIdx[idx]; anc >= 0; anc = header->ParentIdx[anc])
                inv = Transform.MultiplyAffine(inv, Transform.InverseTRS(header->LocalPos[anc], header->LocalRot[anc], header->LocalScale[anc], true));
            return inv;
        }

        static Vector3 FallbackTransformPoint(TransformHierarchyHeader* header, uint slot, Vector3 point)
        {
            int idx = (int)slot;
            if ((uint)idx >= header->Count) return point;
            for (int anc = idx; anc >= 0; anc = header->ParentIdx[anc])
                point = Transform.RotateHierarchyPoint(header->LocalRot[anc], Vector3.Scale(point, header->LocalScale[anc])) + header->LocalPos[anc];
            return point;
        }

        static Vector3 FallbackInverseTransformPoint(TransformHierarchyHeader* header, uint slot, Vector3 point)
        {
            int idx = (int)slot;
            if ((uint)idx >= header->Count) return point;
            Span<int> chain = stackalloc int[64];
            int depth = 0;
            int cur = idx;
            while (cur >= 0 && depth < chain.Length)
            {
                chain[depth++] = cur;
                cur = header->ParentIdx[cur];
            }
            if (cur < 0)
            {
                for (int i = depth - 1; i >= 0; i--)
                {
                    int a = chain[i];
                    var rot = Transform.RotateHierarchyPoint(Quaternion.Inverse(header->LocalRot[a]), point - header->LocalPos[a]);
                    var ls = header->LocalScale[a];
                    point = new Vector3(rot.x * Transform.ReciprocalScale(ls.x), rot.y * Transform.ReciprocalScale(ls.y), rot.z * Transform.ReciprocalScale(ls.z));
                }
            }
            else
            {
                var list = new List<int>(depth + 32);
                for (int i = 0; i < depth; i++) list.Add(chain[i]);
                while (cur >= 0) { list.Add(cur); cur = header->ParentIdx[cur]; }
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    int a = list[i];
                    var rot = Transform.RotateHierarchyPoint(Quaternion.Inverse(header->LocalRot[a]), point - header->LocalPos[a]);
                    var ls = header->LocalScale[a];
                    point = new Vector3(rot.x * Transform.ReciprocalScale(ls.x), rot.y * Transform.ReciprocalScale(ls.y), rot.z * Transform.ReciprocalScale(ls.z));
                }
            }
            return point;
        }

        static Quaternion FallbackInverseHierarchyRotation(TransformHierarchyHeader* header, uint slot, Quaternion rotation)
        {
            int idx = (int)slot;
            if ((uint)idx >= header->Count) return rotation;
            Span<int> chain = stackalloc int[64];
            int depth = 0;
            int cur = idx;
            while (cur >= 0 && depth < chain.Length)
            {
                chain[depth++] = cur;
                cur = header->ParentIdx[cur];
            }
            if (cur < 0)
            {
                for (int i = depth - 1; i >= 0; i--)
                {
                    int a = chain[i];
                    rotation = Transform.ReflectRotation(Transform.MultiplyHierarchyRotation(Quaternion.Inverse(header->LocalRot[a]), rotation), header->LocalScale[a]);
                }
            }
            else
            {
                var list = new List<int>(depth + 32);
                for (int i = 0; i < depth; i++) list.Add(chain[i]);
                while (cur >= 0) { list.Add(cur); cur = header->ParentIdx[cur]; }
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    int a = list[i];
                    rotation = Transform.ReflectRotation(Transform.MultiplyHierarchyRotation(Quaternion.Inverse(header->LocalRot[a]), rotation), header->LocalScale[a]);
                }
            }
            return rotation;
        }
    }
}
