using System;
using Unbound.Runtime;

namespace UnityEngine
{
    public unsafe partial class Transform
    {
        // Size of this subtree. Only the root owns the packed storage.
        int m_SubtreeCount = 1;
        int m_HierarchyCapacity = 1;
        int m_LegacyHierarchyCapacity = 1;
        bool m_AllocatedHierarchy;
        bool m_HierarchyStorageReleased;
        int m_ReservedChildSlots;

        static bool IsLiveTransform(Transform transform) =>
            !transform.m_Destroyed && !transform.IsPersistentAsset
            && transform.m_GameObject is { m_Destroyed: false, IsPersistentAsset: false, m_IsPrefabAsset: false };

        Transform HierarchyStorageOwner
        {
            get
            {
                if (!Compat.TransformHierarchyStorageMeasured || !IsLiveTransform(this)) return null;
                var owner = m_HierarchyStorageReleased ? this : root;
                return IsLiveTransform(owner) ? owner : null;
            }
        }

        internal bool MeasuresHierarchyStorage => HierarchyStorageOwner != null;

        public int hierarchyCapacity
        {
            get => HierarchyStorageOwner?.m_HierarchyCapacity ?? m_LegacyHierarchyCapacity;
            set
            {
                SyncJobs();
                var owner = HierarchyStorageOwner;
                if (owner == null)
                {
                    m_LegacyHierarchyCapacity = value;
                    if (!m_Destroyed && value > 0)
                    {
                        var r = root;
                        if (r.m_Header != null && value >= r.m_Header->LiveCount)
                            r.ResizeNativeHierarchy(value);
                    }
                    return;
                }
                if (owner.m_HierarchyStorageReleased)
                {
                    Stubs.Ignored("Transform.hierarchyCapacity", "cannot resize a released hierarchy");
                    return;
                }
                int count = owner.m_SubtreeCount;
                if (value < count)
                {
                    Log.Engine(LogType.Warning,
                        $"Changing desired transform hierarchy capacity ({value}) to the current transform count ({count})",
                        this, respectStackTraceSetting: true);
                    // The log callback can change the tree. Keep the original owner and use
                    // its current size so the reservation still holds every transform.
                    if (owner.m_HierarchyStorageReleased || !ReferenceEquals(owner, HierarchyStorageOwner)) return;
                    value = Math.Max(value, owner.m_SubtreeCount);
                }
                if (value != owner.m_HierarchyCapacity) owner.ResizeHierarchy(value);
            }
        }

        public int hierarchyCount
        {
            get
            {
                var owner = HierarchyStorageOwner;
                if (owner == null) return CountSubtree();
                return owner.m_HierarchyStorageReleased ? 0 : owner.m_SubtreeCount;
            }
        }

        int CountSubtree()
        {
            int count = 1;
            for (int i = 0; i < m_Children.Count; i++) count += m_Children[i].CountSubtree();
            return count;
        }

        internal override void OnAttached()
        {
            base.OnAttached();
            if (Compat.TransformHierarchyStorageMeasured && !ComponentFactory.IsDeserializing)
                m_AllocatedHierarchy = this is not RectTransform;
        }

        internal int ProfilerHierarchyCapacity => m_Parent == null && m_AllocatedHierarchy ? m_HierarchyCapacity : 0;
        internal int ProfilerReservedChildSlots => m_ReservedChildSlots;

        /// <summary>Initialize the finished scene or clone once. A clone reserves its current
        /// child slots immediately and defers its root allocation while its topology fits.</summary>
        internal void InitializeHierarchyStorage(bool allocated)
        {
            int total = InitializeHierarchyBranch();
            if (Compat.TransformHierarchyStorageMeasured)
            {
                m_HierarchyCapacity = total;
                m_AllocatedHierarchy = allocated;
            }
            RebuildNativeHierarchy(total);
        }

        /// <summary>Initializes subtree counts and reserved child slots without allocating a
        /// temporary standalone native hierarchy header when the clone is about to be attached
        /// directly into a parent's native hierarchy.</summary>
        internal void InitializeHierarchyCountsOnly(bool allocated)
        {
            int total = InitializeHierarchyBranch();
            if (Compat.TransformHierarchyStorageMeasured)
            {
                m_HierarchyCapacity = total;
                m_AllocatedHierarchy = allocated;
            }
        }

        internal int SubtreeNodeCount => m_SubtreeCount;

        internal void EnsureNativeHierarchyAllocated()
        {
            if (m_Header == null)
                InitializeHierarchyStorage(allocated: false);
        }

        int InitializeHierarchyBranch()
        {
            m_ReservedChildSlots = m_Children.Count;
            int count = 1;
            for (int i = 0; i < m_Children.Count; i++) count += m_Children[i].InitializeHierarchyBranch();
            return m_SubtreeCount = count;
        }

        void ResizeHierarchy(int capacity)
        {
            m_HierarchyCapacity = capacity;
            m_AllocatedHierarchy = true;
            ResizeNativeHierarchy(capacity);
        }

        void ResizeNativeHierarchy(int capacity)
        {
            var h = m_Header;
            if (h == null || capacity <= 0) return;
            uint target = (uint)Math.Max(capacity, (int)h->LiveCount);
            if (target < h->Count)
                CompactNativeHierarchy(target);
            else if (target != h->Capacity)
                TransformWorldNative.Reserve(h, target);
        }

        /// <summary>Compacts tombstones out of this root's native SoA slab and remaps every live
        /// descendant's <see cref="m_Slot"/> in place.</summary>
        void CompactNativeHierarchy(uint targetCapacity)
        {
            var h = m_Header;
            if (h == null) return;
            int oldCount = (int)h->Count;
            if (oldCount <= 0) return;
            int[] rented = null;
            try
            {
                Span<int> map = oldCount <= 256 ? stackalloc int[oldCount] : (rented = System.Buffers.ArrayPool<int>.Shared.Rent(oldCount)).AsSpan(0, oldCount);
                fixed (int* mapPtr = map)
                {
                    TransformWorldNative.CompactAndReserve(h, targetCapacity, mapPtr);
                }
                ApplySlotRemap(h, map);
            }
            finally
            {
                if (rented != null) System.Buffers.ArrayPool<int>.Shared.Return(rented);
            }
        }

        void ApplySlotRemap(TransformHierarchyHeader* expectedHeader, ReadOnlySpan<int> map)
        {
            if (m_Header == expectedHeader && (uint)m_Slot < (uint)map.Length)
            {
                int mapped = map[m_Slot];
                if (mapped >= 0) { m_Slot = mapped; SyncRenderWorldLink(); }
            }
            for (int i = 0; i < m_Children.Count; i++)
                m_Children[i].ApplySlotRemap(expectedHeader, map);
        }

        /// <summary>Rebuilds this root's native SoA hierarchy from its current managed tree in
        /// topological pre-order DFS (used by scene loading, cloning, and bulk editor edits).</summary>
        internal void RebuildNativeHierarchy(int explicitCapacity = -1) =>
            RebuildNativeHierarchyCore(explicitCapacity, unkeptCandidates: null, keptSet: null);

        /// <summary>Rebuilds this root's native SoA hierarchy while atomically detaching unkept
        /// GameObjects from a prefab structural sync before those unkept objects are destroyed.</summary>
        internal void RebuildNativeHierarchyWithUnkept(
            System.Collections.Generic.List<GameObject> unkeptCandidates,
            System.Collections.Generic.HashSet<GameObject> keptSet) =>
            RebuildNativeHierarchyCore(-1, unkeptCandidates, keptSet);

        void RebuildNativeHierarchyCore(
            int explicitCapacity,
            System.Collections.Generic.List<GameObject> unkeptCandidates,
            System.Collections.Generic.HashSet<GameObject> keptSet)
        {
            SyncJobs();
            int total = CountSubtree();
            uint targetCap = (uint)Math.Max(1, explicitCapacity > 0 ? Math.Max(explicitCapacity, total) : total);

            // Snapshot root local fields BEFORE allocating a new header if this root was deferred/detached.
            var rootPos = m_LocalPosition;
            var rootRot = m_LocalRotation;
            var rootScale = m_LocalScale;
            int rootVer = m_Version;
            int rootPoseVer = m_PoseVersion;
            uint rootFlags = (m_HasChanged ? TransformHierarchyHeader.NodeFlagHasChanged : 0u)
                | (this is RectTransform ? TransformHierarchyHeader.NodeFlagIsRect : 0u);

            var rootHeader = m_Header;
            if (rootHeader == null)
            {
                rootHeader = TransformWorldNative.CreateRoot(this is RectTransform, m_InstanceID, targetCap);
                m_Header = rootHeader;
                m_Slot = 0;
                SyncRenderWorldLink();
                GC.ReRegisterForFinalize(this);
            }

            // Two-pass detachment: snapshot every child's local fields (and any unkept transforms from
            // structural edits) while all foreign headers are still live, then release foreign headers
            // once (preventing UAF, double-free, or stale-parent tombstoning).
            System.Collections.Generic.List<(nint Header, int Slot)> foreign = null;
            for (int i = 0; i < m_Children.Count; i++)
                m_Children[i].SnapshotAndCollectForeignHeaders(rootHeader, ref foreign);

            if (unkeptCandidates != null)
            {
                for (int i = 0; i < unkeptCandidates.Count; i++)
                {
                    var oldGo = unkeptCandidates[i];
                    if (oldGo == null || oldGo.m_Destroyed || (keptSet != null && keptSet.Contains(oldGo)))
                        continue;
                    var oldT = oldGo.m_Transform;
                    if (oldT == null) continue;
                    var oldH = oldT.m_Header;
                    if (oldH != null)
                    {
                        int oldSlot = oldT.m_Slot;
                        oldT.DetachNodeOnly();
                        if (oldH != rootHeader)
                        {
                            foreign ??= new System.Collections.Generic.List<(nint, int)>();
                            foreign.Add(((nint)oldH, oldSlot));
                        }
                    }
                }
            }

            if (foreign != null)
            {
                System.Collections.Generic.HashSet<nint> destroyHeaders = null;
                for (int i = 0; i < foreign.Count; i++)
                {
                    var (fhPtr, fSlot) = foreign[i];
                    if (fSlot == 0)
                    {
                        (destroyHeaders ??= new System.Collections.Generic.HashSet<nint>()).Add(fhPtr);
                    }
                }
                for (int i = 0; i < foreign.Count; i++)
                {
                    var (fhPtr, fSlot) = foreign[i];
                    if (destroyHeaders != null && destroyHeaders.Contains(fhPtr)) continue;
                    var fh = (TransformHierarchyHeader*)fhPtr;
                    TransformWorldNative.TombstoneSubtree(fh, (uint)fSlot);
                    if (fh->LiveCount == 0)
                        (destroyHeaders ??= new System.Collections.Generic.HashSet<nint>()).Add(fhPtr);
                }
                if (destroyHeaders != null)
                {
                    foreach (var fhPtr in destroyHeaders)
                        TransformWorldNative.DestroyHierarchy((TransformHierarchyHeader*)fhPtr);
                }
            }

            TransformWorldNative.ResetForRebuild(rootHeader, targetCap);
            int rootSlot = TransformWorldNative.AppendNode(
                rootHeader, -1, rootPos, rootRot, rootScale, rootVer, rootPoseVer, rootFlags, m_InstanceID);
            m_Header = rootHeader;
            m_Slot = rootSlot;
            SyncRenderWorldLink();

            for (int i = 0; i < m_Children.Count; i++)
                m_Children[i].AppendDetachedSubtreeTo(rootHeader, rootSlot);
            if ((rootHeader->Flags & TransformHierarchyHeader.HierarchyFlagHasRect) != 0)
            {
                m_RectHeaderPosDirty = false;
                SyncRectLocalPositionsSubtree();
            }
        }

        void SnapshotAndCollectForeignHeaders(
            TransformHierarchyHeader* keepHeader,
            ref System.Collections.Generic.List<(nint Header, int Slot)> foreign)
        {
            var oldH = m_Header;
            if (oldH != null)
            {
                if (this is not RectTransform)
                    m_DetachedLocalPosition = oldH->LocalPos[m_Slot];
                m_DetachedLocalRotation = oldH->LocalRot[m_Slot];
                m_DetachedLocalScale = oldH->LocalScale[m_Slot];
                m_DetachedVersion = oldH->Versions[m_Slot];
                m_DetachedPoseVersion = oldH->PoseVersions[m_Slot];
                m_DetachedHasChanged = (oldH->NodeFlags[m_Slot] & TransformHierarchyHeader.NodeFlagHasChanged) != 0;
                int oldSlot = m_Slot;
                m_Header = null;
                m_Slot = -1;
                SyncRenderWorldLink();
                if (oldSlot == 0) GC.SuppressFinalize(this);
                if (oldH != keepHeader)
                {
                    foreign ??= new System.Collections.Generic.List<(nint, int)>();
                    foreign.Add(((nint)oldH, oldSlot));
                }
            }
            for (int i = 0; i < m_Children.Count; i++)
                m_Children[i].SnapshotAndCollectForeignHeaders(keepHeader, ref foreign);
        }

        void AppendDetachedSubtreeTo(TransformHierarchyHeader* destHeader, int parentSlot)
        {
            uint flags = (m_DetachedHasChanged ? TransformHierarchyHeader.NodeFlagHasChanged : 0u)
                | (this is RectTransform ? TransformHierarchyHeader.NodeFlagIsRect : 0u);
            int mySlot = TransformWorldNative.AppendNode(
                destHeader,
                parentSlot,
                m_DetachedLocalPosition,
                m_DetachedLocalRotation,
                m_DetachedLocalScale,
                m_DetachedVersion,
                m_DetachedPoseVersion,
                flags,
                m_InstanceID);
            m_Header = destHeader;
            m_Slot = mySlot;
            SyncRenderWorldLink();
            for (int i = 0; i < m_Children.Count; i++)
                m_Children[i].AppendDetachedSubtreeTo(destHeader, mySlot);
        }

        void AppendLiveSubtreeTo(TransformHierarchyHeader* destHeader, int parentSlot)
        {
            var lp = GetLocalPosition();
            var lr = m_LocalRotation;
            var ls = m_LocalScale;
            int ver = m_Version;
            int pver = m_PoseVersion;
            uint flags = (m_HasChanged ? TransformHierarchyHeader.NodeFlagHasChanged : 0u)
                | (this is RectTransform ? TransformHierarchyHeader.NodeFlagIsRect : 0u);
            int mySlot = TransformWorldNative.AppendNode(
                destHeader, parentSlot, lp, lr, ls, ver, pver, flags, m_InstanceID);
            m_Header = destHeader;
            m_Slot = mySlot;
            SyncRenderWorldLink();
            for (int i = 0; i < m_Children.Count; i++)
                m_Children[i].AppendLiveSubtreeTo(destHeader, mySlot);
        }

        internal void ReleaseHierarchyStorage()
        {
            m_HierarchyStorageReleased = true;
            m_HierarchyCapacity = 0;
            m_AllocatedHierarchy = false;
            ReleaseNativeSlotOnDestroy();
        }

        void DetachNodeOnly(bool notifyRenderWorld = true)
        {
            var h = m_Header;
            if (h == null) return;
            if (this is not RectTransform)
                m_DetachedLocalPosition = h->LocalPos[m_Slot];
            m_DetachedLocalRotation = h->LocalRot[m_Slot];
            m_DetachedLocalScale = h->LocalScale[m_Slot];
            m_DetachedVersion = h->Versions[m_Slot];
            m_DetachedPoseVersion = h->PoseVersions[m_Slot];
            m_DetachedHasChanged = (h->NodeFlags[m_Slot] & TransformHierarchyHeader.NodeFlagHasChanged) != 0;
            bool wasRoot = m_Slot == 0;
            m_Header = null;
            m_Slot = -1;
            if (notifyRenderWorld) SyncRenderWorldLink();
            if (wasRoot) GC.SuppressFinalize(this);
        }

        void SnapshotAndClearSubtreePointers()
        {
            DetachNodeOnly();
            for (int i = 0; i < m_Children.Count; i++)
                m_Children[i].SnapshotAndClearSubtreePointers();
        }

        internal void ReleaseNativeSlotOnDestroy()
        {
            var h = m_Header;
            if (h == null) return;
            SyncJobs();
            h = m_Header;
            if (h == null) return;
            int slot = m_Slot;
            SnapshotAndClearSubtreePointers();
            if (slot == 0)
            {
                TransformWorldNative.DestroyHierarchy(h);
            }
            else
            {
                TransformWorldNative.TombstoneSubtree(h, (uint)slot);
                if (h->LiveCount == 0)
                    TransformWorldNative.DestroyHierarchy(h);
            }
        }

        internal void RecordHierarchyParentChange(Transform oldParent, Transform parent, bool destroying = false)
        {
            if (ReferenceEquals(oldParent, parent)) return;

            SyncNativeReparent(oldParent, parent, destroying);

            if (!Compat.TransformHierarchyStorageMeasured) return;
            for (var ancestor = oldParent; ancestor != null; ancestor = ancestor.m_Parent)
                ancestor.m_SubtreeCount -= m_SubtreeCount;

            if (parent == null)
            {
                if (!destroying && !m_HierarchyStorageReleased) ResizeHierarchy(m_SubtreeCount);
                return;
            }

            if (parent.m_Children.Count > parent.m_ReservedChildSlots)
                parent.m_ReservedChildSlots = Math.Max(parent.m_Children.Count, 2 * parent.m_ReservedChildSlots);
            Transform owner = parent;
            for (var ancestor = parent; ancestor != null; ancestor = ancestor.m_Parent)
            {
                ancestor.m_SubtreeCount += m_SubtreeCount;
                owner = ancestor;
            }
            if (!owner.m_HierarchyStorageReleased && owner.m_SubtreeCount > owner.m_HierarchyCapacity)
                owner.ResizeHierarchy(2 * owner.m_SubtreeCount);
        }

        void SyncNativeReparent(Transform oldParent, Transform parent, bool destroying)
        {
            SyncJobs();
            var oldH = m_Header;
            int oldSlot = m_Slot;

            if (parent == null)
            {
                if (destroying)
                {
                    if (oldH != null)
                    {
                        SnapshotAndClearSubtreePointers();
                        if (oldSlot == 0)
                            TransformWorldNative.DestroyHierarchy(oldH);
                        else
                        {
                            TransformWorldNative.TombstoneSubtree(oldH, (uint)oldSlot);
                            if (oldH->LiveCount == 0)
                                TransformWorldNative.DestroyHierarchy(oldH);
                        }
                    }
                    return;
                }

                // Detaching into a standalone root hierarchy.
                int subCount = CountSubtree();
                var newH = TransformWorldNative.CreateRoot(this is RectTransform, m_InstanceID, (uint)subCount);
                TransformWorldNative.ResetForRebuild(newH, (uint)subCount);
                AppendLiveSubtreeTo(newH, -1);
                GC.ReRegisterForFinalize(this);

                if (oldH != null)
                {
                    if (oldSlot == 0)
                        TransformWorldNative.DestroyHierarchy(oldH);
                    else
                    {
                        TransformWorldNative.TombstoneSubtree(oldH, (uint)oldSlot);
                        if (oldH->LiveCount == 0)
                            TransformWorldNative.DestroyHierarchy(oldH);
                    }
                }
                return;
            }

            // Moving under `parent`: locate destination header. Because `this` is already linked in
            // `parent.m_Children`, rebuilding `destRoot` attaches `this` and releases `oldH` cleanly.
            var destRoot = parent.root;
            if (destRoot.m_Header == null || parent.m_Header == null)
            {
                destRoot.RebuildNativeHierarchy();
                return;
            }
            var destH = parent.m_Header;

            // Case 1: Reparenting within the SAME native hierarchy.
            if (oldH == destH && oldSlot > 0)
            {
                int parentSlot = parent.m_Slot;
                if (parentSlot >= 0 && parentSlot < oldSlot)
                {
                    // Already satisfies topological invariant `parent_idx[slot] < slot`: update in place!
                    destH->ParentIdx[oldSlot] = parentSlot;
                    destH->NodeFlags[parentSlot] |= TransformHierarchyHeader.NodeFlagHasChildren;
                    destH->HierarchyVersion++;
                    TransformWorldNative.BumpTopologyVersion();
                    return;
                }
                // `parentSlot > oldSlot`: rebuild `destRoot` cleanly in pre-order preserving exact capacity.
                int keepCap = Math.Max((int)destH->Capacity, (int)destH->LiveCount);
                destRoot.RebuildNativeHierarchy(keepCap);
                return;
            }

            // Case 2: Merging from a different (or detached) hierarchy into `destH`.
            int incoming = CountSubtree();
            uint neededLive = destH->LiveCount + (uint)incoming;
            if (destH->Count + (uint)incoming > destH->Capacity)
            {
                if (neededLive <= destH->Capacity)
                {
                    // Tombstones occupy room that `destH`'s capacity already covers: compact without growing.
                    destRoot.CompactNativeHierarchy(destH->Capacity);
                    destH = destRoot.m_Header;
                }
                else
                {
                    ulong doubled = Math.Min((ulong)neededLive * 2UL, (ulong)int.MaxValue);
                    uint nextCap = (uint)Math.Max((ulong)neededLive, doubled);
                    if (destH->Count > destH->LiveCount)
                    {
                        destRoot.CompactNativeHierarchy(nextCap);
                        destH = destRoot.m_Header;
                    }
                    else
                    {
                        TransformWorldNative.Reserve(destH, nextCap);
                    }
                }
            }

            int destParentSlot = parent.m_Slot;
            AppendLiveSubtreeTo(destH, destParentSlot);

            if (oldH != null)
            {
                if (oldSlot == 0)
                {
                    GC.SuppressFinalize(this);
                    TransformWorldNative.DestroyHierarchy(oldH);
                }
                else
                {
                    TransformWorldNative.TombstoneSubtree(oldH, (uint)oldSlot);
                    if (oldH->LiveCount == 0)
                        TransformWorldNative.DestroyHierarchy(oldH);
                }
            }
        }

        internal void SyncInstanceIdToNative(int id)
        {
            var h = m_Header;
            if (h != null) h->InstanceIds[m_Slot] = id;
        }

        internal void AdoptReplacedHierarchy(Transform previous)
        {
            // Transfer the live native slot directly from `previous` to `this` (e.g. Transform -> RectTransform).
            var newTempHeader = m_Header;
            var prevHeader = previous.m_Header;
            int prevSlot = previous.m_Slot;
            if (prevHeader != null)
            {
                previous.DetachNodeOnly(notifyRenderWorld: false);
                m_Header = prevHeader;
                m_Slot = prevSlot;
                if (prevSlot == 0) GC.ReRegisterForFinalize(this);
                else GC.SuppressFinalize(this);
                prevHeader->InstanceIds[prevSlot] = m_InstanceID;
                bool gainedRect = false;
                if (this is RectTransform)
                {
                    gainedRect = (prevHeader->Flags & TransformHierarchyHeader.HierarchyFlagHasRect) == 0;
                    prevHeader->NodeFlags[prevSlot] |= TransformHierarchyHeader.NodeFlagIsRect;
                    prevHeader->Flags |= TransformHierarchyHeader.HierarchyFlagHasRect;
                    root.m_RectHeaderPosDirty = true;
                }
                if (gainedRect) root.SyncRenderWorldLinkSubtree();
                else SyncRenderWorldLink();
                prevHeader->HierarchyVersion++;
                if (newTempHeader != null && newTempHeader != prevHeader)
                    TransformWorldNative.DestroyHierarchy(newTempHeader);
            }

            if (!Compat.TransformHierarchyStorageMeasured) return;
            m_HierarchyCapacity = previous.m_HierarchyCapacity;
            m_SubtreeCount = previous.m_SubtreeCount;
            m_ReservedChildSlots = previous.m_ReservedChildSlots;
            m_AllocatedHierarchy = false;
            m_HierarchyStorageReleased = previous.m_HierarchyStorageReleased;
        }
    }
}
