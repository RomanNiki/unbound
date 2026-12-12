using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unbound.Runtime;

namespace UnityEngine
{
    /// <summary>
    /// Position, rotation and scale, and the hierarchy. Local pose, cached world pose, matrices and
    /// change versions live in a pinned native SoA <see cref="TransformHierarchyHeader"/> slab;
    /// hot reads access the slab directly without crossing FFI.
    /// </summary>
    public unsafe partial class Transform : Component, IEnumerable
    {
        /// <summary>Pinned native SoA hierarchy header (null only after destruction or uninitialized allocation).</summary>
        internal TransformHierarchyHeader* m_Header;
        /// <summary>Topological slot index inside <see cref="m_Header"/>.</summary>
        internal int m_Slot;

        // Snapshot fields used only after this Transform is detached from its native hierarchy (destroyed).
        Vector3 m_DetachedLocalPosition;
        Quaternion m_DetachedLocalRotation = Quaternion.identity;
        Vector3 m_DetachedLocalScale = Vector3.one;
        int m_DetachedVersion;
        int m_DetachedPoseVersion;
        bool m_DetachedHasChanged = true;

        internal Vector3 m_LocalPosition
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (m_Header != null && this is not RectTransform) ? m_Header->LocalPos[m_Slot] : m_DetachedLocalPosition;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                if (this is RectTransform)
                {
                    m_DetachedLocalPosition = value;
                    if (m_Header != null) m_Header->LocalPos[m_Slot] = value;
                }
                else if (m_Header != null)
                {
                    m_Header->LocalPos[m_Slot] = value;
                }
                else
                {
                    m_DetachedLocalPosition = value;
                }
            }
        }

        internal Quaternion m_LocalRotation
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => m_Header != null ? m_Header->LocalRot[m_Slot] : m_DetachedLocalRotation;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                if (m_Header != null) m_Header->LocalRot[m_Slot] = value;
                else m_DetachedLocalRotation = value;
            }
        }

        internal Vector3 m_LocalScale
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => m_Header != null ? m_Header->LocalScale[m_Slot] : m_DetachedLocalScale;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                if (m_Header != null) m_Header->LocalScale[m_Slot] = value;
                else m_DetachedLocalScale = value;
            }
        }

        internal Transform m_Parent;
        internal readonly List<Transform> m_Children = new List<Transform>();
        internal bool m_ConstrainProportionsScale;
        internal Vector3 m_LocalEulerAnglesHint;

        bool m_HasChanged
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => m_Header != null
                ? (m_Header->NodeFlags[m_Slot] & TransformHierarchyHeader.NodeFlagHasChanged) != 0
                : m_DetachedHasChanged;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                if (m_Header != null)
                {
                    if (value) m_Header->NodeFlags[m_Slot] |= TransformHierarchyHeader.NodeFlagHasChanged;
                    else m_Header->NodeFlags[m_Slot] &= ~TransformHierarchyHeader.NodeFlagHasChanged;
                }
                else
                {
                    m_DetachedHasChanged = value;
                }
            }
        }

        /// <summary>Bumped on every change of this transform or a parent: lets consumers see changes.</summary>
        internal int m_Version
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => m_Header != null ? m_Header->Versions[m_Slot] : m_DetachedVersion;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                if (m_Header != null) m_Header->Versions[m_Slot] = value;
                else m_DetachedVersion = value;
            }
        }

        /// <summary>The number of effective local or inherited pose changes. Reassigning the
        /// current pose still marks the transform changed publicly, without advancing this count.</summary>
        internal int m_PoseVersion
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => m_Header != null ? m_Header->PoseVersions[m_Slot] : m_DetachedPoseVersion;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                if (m_Header != null) m_Header->PoseVersions[m_Slot] = value;
                else m_DetachedPoseVersion = value;
            }
        }

        Transform m_PoseParent;

        /// <summary>While an Animator with animatePhysics writes its pose: the stamp of that write
        /// (<see cref="Unbound.Runtime.AnimatedPhysicsWrites"/>); 0 otherwise.</summary>
        internal static long s_AnimatedPhysicsStamp;
        /// <summary>The stamp of the last such write that changed this transform.</summary>
        internal long m_AnimatedPhysicsStamp;

        protected Transform()
        {
            if (ComponentFactory.IsDeserializing)
            {
                m_Slot = -1;
                GC.SuppressFinalize(this);
                return;
            }
            m_Header = TransformWorldNative.CreateRoot(this is RectTransform, m_InstanceID, 1);
            m_Slot = 0;
            SyncRenderWorldLink();
        }

        ~Transform()
        {
            var h = m_Header;
            if (h != null && m_Slot == 0)
            {
                m_Header = null;
                TransformWorldNative.EnqueueLeakedHeader(h);
            }
        }

        internal override void OnHideFlagsChanged(HideFlags previous)
        {
            if (!Compat.HideFlagsRootOwnershipMeasured || previous == hideFlags) return;
            var go = m_GameObject;
            if (go == null || go.m_Transform != this || m_Parent != null) return;
            SceneRegistry.UpdateRootHideFlags(go, previous, hideFlags);
        }

        // ------------------------------------------------------------------ local state

        public Vector3 localPosition
        {
            get
            {
                MainThreadCheck.Check("get_localPosition");
                SyncJobs();
                return GetLocalPosition();
            }
            set
            {
                MainThreadCheck.Check("set_localPosition");
                if (!IsFinite(value)) { InvalidValue("localPosition", value); return; }
                SyncJobs();
                SetLocalPosition(value);
            }
        }

        /// <summary>The main thread waits for the transform jobs (IJobParallelForTransform) before it
        /// touches transforms, as in Unity.</summary>
        internal static void SyncJobs()
        {
            if (Unbound.Runtime.Jobs.JobSystem.TransformJobsPending) Unbound.Runtime.Jobs.JobSystem.SyncTransformJobs();
        }

        /// <summary><see cref="m_Version"/> once the jobs that write transforms are done: the same
        /// value means the same world placement.</summary>
        internal int SyncedVersion
        {
            get
            {
                SyncJobs();
                return m_Version;
            }
        }

        internal virtual Vector3 GetLocalPosition() => m_Header != null ? m_Header->LocalPos[m_Slot] : m_DetachedLocalPosition;

        internal virtual void SetLocalPosition(Vector3 value)
        {
            m_LocalPosition = value;
            MarkChanged(rectLayoutAffected: false);
        }

        public Quaternion localRotation
        {
            get
            {
                MainThreadCheck.Check("get_localRotation");
                SyncJobs();
                return m_LocalRotation;
            }
            set
            {
                MainThreadCheck.Check("set_localRotation");
                SyncJobs();
                m_LocalRotation = NormalizeParentingRotation(value);
                MarkChanged(rectLayoutAffected: false);
            }
        }

        public Vector3 localScale
        {
            get
            {
                MainThreadCheck.Check("get_localScale");
                SyncJobs();
                return m_LocalScale;
            }
            set
            {
                MainThreadCheck.Check("set_localScale");
                if (!IsFinite(value)) { InvalidValue("localScale", value); return; }
                SyncJobs();
                m_LocalScale = value;
                MarkChanged(rectLayoutAffected: false);
            }
        }

        public Vector3 localEulerAngles
        {
            get { SyncJobs(); return m_LocalRotation.eulerAngles; }
            set => localRotation = Quaternion.Euler(value);
        }

        /// <summary>The rotation order the Inspector shows Euler angles in; Unity's own order
        /// (Z, then X, then Y) by default. It changes no rotation (measured: tests/projects/runtimeapis
        /// transform.*).</summary>
        internal RotationOrder rotationOrder { get => m_RotationOrder; set => m_RotationOrder = value; }
        RotationOrder m_RotationOrder = RotationOrder.OrderZXY;

        internal int GetRotationOrderInternal() => (int)m_RotationOrder;
        internal void SetRotationOrderInternal(RotationOrder rotationOrder) => m_RotationOrder = rotationOrder;

        /// <summary>The axes (0 x, 1 y, 2 z) an order turns about, first applied first: XYZ is
        /// (0, 1, 2); ZXY, the Transform default, also answers an order outside the enum.</summary>
        internal static (int First, int Middle, int Last) RotationAxes(RotationOrder order) => order switch
        {
            RotationOrder.OrderXYZ => (0, 1, 2),
            RotationOrder.OrderXZY => (0, 2, 1),
            RotationOrder.OrderYZX => (1, 2, 0),
            RotationOrder.OrderYXZ => (1, 0, 2),
            RotationOrder.OrderZYX => (2, 1, 0),
            _ => (2, 0, 1),
        };

        /// <summary>The local rotation as angles about the axes applied in the order's sequence (the
        /// first letter first), in single precision from the normalized rotation: the middle angle
        /// from its sine; in gimbal lock (|sine| at least 0.999998) the last angle is zero and the
        /// first is twice the half-angle of the rotation's own component. Of the two sets of angles
        /// that make the rotation, each angle turned by whole turns to the one nearest the Euler
        /// hint's, the set nearer the hint, rounded to a thousandth of a degree (measured:
        /// tests/projects/runtimeapis transform.*euler_order*).</summary>
        internal Vector3 GetLocalEulerAngles(RotationOrder order)
        {
            SyncJobs();
            const float gimbalLock = 0.999998f;
            var (i, j, k) = RotationAxes(order);
            Quaternion r = m_LocalRotation;
            float length = MathF.Sqrt(r.x * r.x + r.y * r.y + r.z * r.z + r.w * r.w);
            Quaternion q = length < RotationMatrix.MinimumLength ? Quaternion.identity
                : new Quaternion(r.x / length, r.y / length, r.z / length, r.w / length);
            float x = q.x, y = q.y, z = q.z, w = q.w;
            // The rotation matrix, then the angles of R(k) * R(j) * R(i).
            float m00 = 1f - 2f * (y * y + z * z), m01 = 2f * (x * y - z * w), m02 = 2f * (x * z + y * w);
            float m10 = 2f * (x * y + z * w), m11 = 1f - 2f * (x * x + z * z), m12 = 2f * (y * z - x * w);
            float m20 = 2f * (x * z - y * w), m21 = 2f * (y * z + x * w), m22 = 1f - 2f * (x * x + y * y);
            float M(int row, int column) => row switch
            {
                0 => column == 0 ? m00 : column == 1 ? m01 : m02,
                1 => column == 0 ? m10 : column == 1 ? m11 : m12,
                _ => column == 0 ? m20 : column == 1 ? m21 : m22,
            };
            float parity = (j - i + 3) % 3 == 1 ? 1f : -1f;
            float sinMiddle = Math.Clamp(-parity * M(k, i), -1f, 1f);
            float first, middle = MathF.Asin(sinMiddle), last;
            if (MathF.Abs(sinMiddle) < gimbalLock)
            {
                first = MathF.Atan2(parity * M(k, j), M(k, k));
                last = MathF.Atan2(parity * M(j, i), M(i, i));
            }
            else
            {
                first = 2f * MathF.Atan2(q[i], w);
                last = 0f;
            }
            const double toDegrees = 180 / Math.PI;
            Span<double> angles = stackalloc double[3], other = stackalloc double[3];
            angles[i] = first * toDegrees;
            angles[j] = middle * toDegrees;
            angles[k] = last * toDegrees;
            // The other set: the first and last angles a half turn on, the middle one mirrored.
            other[i] = angles[i] + 180;
            other[j] = 180 - angles[j];
            other[k] = angles[k] + 180;
            var hint = m_LocalEulerAnglesHint;
            double distance = 0, otherDistance = 0;
            for (int axis = 0; axis < 3; axis++)
            {
                angles[axis] = Near(angles[axis], hint[axis]);
                other[axis] = Near(other[axis], hint[axis]);
                distance += (angles[axis] - hint[axis]) * (angles[axis] - hint[axis]);
                otherDistance += (other[axis] - hint[axis]) * (other[axis] - hint[axis]);
            }
            var nearest = otherDistance < distance ? other : angles;
            return new Vector3(Thousandths(nearest[0]), Thousandths(nearest[1]), Thousandths(nearest[2]));

            static double Near(double degrees, float hint) => degrees + 360 * Math.Round((hint - degrees) / 360);
            static float Thousandths(double degrees) => (float)(Math.Round(degrees * 1000) / 1000);
        }

        /// <summary>Sets the local rotation from Euler angles in the given rotation order and
        /// records them as the Inspector Euler hint (measured: tests/projects/editortoolsutils tu.rot.*).</summary>
        internal void SetLocalEulerAngles(Vector3 euler, RotationOrder order)
        {
            var (i, j, k) = RotationAxes(order);
            static Quaternion AxisRot(int axis, float degrees) => axis switch
            {
                0 => Quaternion.AngleAxis(degrees, Vector3.right),
                1 => Quaternion.AngleAxis(degrees, Vector3.up),
                _ => Quaternion.AngleAxis(degrees, Vector3.forward),
            };
            localRotation = AxisRot(k, euler[k]) * AxisRot(j, euler[j]) * AxisRot(i, euler[i]);
            SetLocalEulerHint(euler);
        }

        /// <summary>Keeps the Euler angles the Inspector shows: GetLocalEulerAngles answers the
        /// angles nearest them; the rotation and localEulerAngles stay (measured:
        /// tests/projects/runtimeapis transform.after_hint.*).</summary>
        internal void SetLocalEulerHint(Vector3 euler)
        {
            m_LocalEulerAnglesHint = euler;
            // The pose after the last change holds the hint too (prefab instances' taken pose).
            m_PoseAfterChange.EulerHint = euler;
        }

        // ------------------------------------------------------------------ world state

        public Vector3 position
        {
            get
            {
                MainThreadCheck.Check("get_position");
                SyncJobs();
                var h = m_Header;
                if (h != null)
                {
                    if ((h->NodeFlags[m_Slot] & TransformHierarchyHeader.NodeFlagWorldDirty) != 0)
                        EnsureWorld();
                    return m_Header->WorldPos[m_Slot];
                }
                var point = GetLocalPosition();
                for (var ancestor = m_Parent; ancestor != null; ancestor = ancestor.m_Parent)
                    point = ancestor.TransformLocalPoint(point);
                return point;
            }
            set
            {
                MainThreadCheck.Check("set_position");
                if (!IsFinite(value)) { InvalidValue("position", value); return; }
                SyncJobs();
                SetLocalPosition(m_Parent == null ? value : m_Parent.InverseHierarchyPoint(value));
            }
        }

        public Quaternion rotation
        {
            get
            {
                MainThreadCheck.Check("get_rotation");
                SyncJobs();
                var h = m_Header;
                if (h != null)
                {
                    if ((h->NodeFlags[m_Slot] & TransformHierarchyHeader.NodeFlagWorldDirty) != 0)
                        EnsureWorld();
                    return m_Header->WorldRot[m_Slot];
                }
                return ComputeDetachedWorldRotation();
            }
            set
            {
                MainThreadCheck.Check("set_rotation");
                SyncJobs();
                localRotation = m_Parent == null ? value : m_Parent.InverseHierarchyRotation(value);
            }
        }

        public Vector3 eulerAngles
        {
            get => rotation.eulerAngles;
            set => rotation = Quaternion.Euler(value);
        }

        public Vector3 lossyScale
        {
            get
            {
                SyncJobs();
                var h = m_Header;
                if (h != null)
                {
                    if ((h->NodeFlags[m_Slot] & TransformHierarchyHeader.NodeFlagWorldDirty) != 0)
                        EnsureWorld();
                    return m_Header->WorldLossyScale[m_Slot];
                }
                return LossyScaleFromWorld(ComputeDetachedWorldRotation(), ComputeDetachedLocalToWorld());
            }
        }

        public Matrix4x4 localToWorldMatrix
        {
            get
            {
                MainThreadCheck.Check("get_localToWorldMatrix");
                SyncJobs();
                return LocalToWorldFast;
            }
        }

        /// <summary>Returns true with the transform's current native hierarchy version when its
        /// cached world matrix is clean and valid (O(1) pointer read, no FFI).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetCleanWorldVersion(out int version)
        {
            var h = m_Header;
            if (h != null && (h->NodeFlags[m_Slot] & TransformHierarchyHeader.NodeFlagWorldDirty) == 0)
            {
                version = h->Versions[m_Slot];
                return true;
            }
            version = 0;
            return false;
        }

        /// <summary>Returns true with the transform's native hierarchy pointer, slot, and current
        /// world version when backed by a non-fallback native hierarchy.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetNativeTransformHandle(out TransformHierarchyHeader* header, out uint slot, out int version)
        {
            var h = m_Header;
            if (h != null && m_Slot >= 0
                && (h->Flags & (TransformHierarchyHeader.HierarchyFlagManagedFallback | TransformHierarchyHeader.HierarchyFlagReleased | TransformHierarchyHeader.HierarchyFlagHasRect)) == 0)
            {
                header = h;
                slot = (uint)m_Slot;
                version = (h->NodeFlags[m_Slot] & TransformHierarchyHeader.NodeFlagWorldDirty) == 0
                    ? h->Versions[m_Slot]
                    : int.MinValue;
                return true;
            }
            header = null;
            slot = 0;
            version = 0;
            return false;
        }

        /// <summary>Main-thread world matrix read without MainThreadCheck overhead; still drains
        /// pending transform jobs when any are in flight.</summary>
        internal Matrix4x4 LocalToWorldFast
        {
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            get
            {
                SyncJobs();
                var h = m_Header;
                if (h != null)
                {
                    if ((h->NodeFlags[m_Slot] & TransformHierarchyHeader.NodeFlagWorldDirty) != 0)
                        EnsureWorld();
                    return m_Header->LocalToWorld[m_Slot];
                }
                return ComputeDetachedLocalToWorld();
            }
        }

        public Matrix4x4 worldToLocalMatrix
        {
            get
            {
                MainThreadCheck.Check("get_worldToLocalMatrix");
                SyncJobs();
                var h = m_Header;
                if (h != null)
                {
                    if ((h->Flags & TransformHierarchyHeader.HierarchyFlagHasRect) != 0)
                        SyncRectLocalPositionsUpward();
                    return TransformWorldNative.WorldToLocalMatrix(h, (uint)m_Slot);
                }
                var inverse = InverseLocalMatrix();
                for (var ancestor = m_Parent; ancestor != null; ancestor = ancestor.m_Parent)
                    inverse = MultiplyAffine(inverse, ancestor.InverseLocalMatrix());
                return inverse;
            }
        }

        public Vector3 right
        {
            get => rotation * Vector3.right;
            set => rotation = Quaternion.FromToRotation(Vector3.right, value);
        }

        public Vector3 up
        {
            get => rotation * Vector3.up;
            set => rotation = Quaternion.FromToRotation(Vector3.up, value);
        }

        public Vector3 forward
        {
            get => rotation * Vector3.forward;
            set => rotation = Quaternion.LookRotation(value);
        }

        public bool hasChanged
        {
            get { SyncJobs(); return m_HasChanged; }
            set { SyncJobs(); m_HasChanged = value; }
        }

        public void SetPositionAndRotation(Vector3 position, Quaternion rotation)
        {
            MainThreadCheck.Check("SetPositionAndRotation");
            this.rotation = rotation;
            this.position = position;
        }

        public void SetLocalPositionAndRotation(Vector3 localPosition, Quaternion localRotation)
        {
            MainThreadCheck.Check("SetLocalPositionAndRotation");
            SyncJobs();
            m_LocalRotation = Compat.TransformLocalPoseMatrixMeasured
                ? NormalizeParentingRotation(localRotation)
                : QuaternionMath.Normalize(localRotation);
            SetLocalPosition(localPosition);
        }

        public void GetPositionAndRotation(out Vector3 position, out Quaternion rotation)
        {
            MainThreadCheck.Check("GetPositionAndRotation");
            position = this.position;
            rotation = this.rotation;
        }

        public void GetLocalPositionAndRotation(out Vector3 localPosition, out Quaternion localRotation)
        {
            MainThreadCheck.Check("GetLocalPositionAndRotation");
            localPosition = this.localPosition;
            localRotation = m_LocalRotation;
        }

        // Rotation is part of the decomposed TRS. A reflected parent reverses the child's
        // rotation about the other two axes; composition and its inverse use the same signs.
        internal static Quaternion ReflectRotation(Quaternion rotation, Vector3 scale)
        {
            float x = scale.x < 0 ? -1 : 1, y = scale.y < 0 ? -1 : 1, z = scale.z < 0 ? -1 : 1;
            return new Quaternion(rotation.x * y * z, rotation.y * x * z, rotation.z * x * y, rotation.w);
        }

        /// <summary>Set on the hierarchy root when a RectTransform layout field was written directly
        /// (e.g., deserialization/CopyFrom on an attached node) without syncing descendant `LocalPos`
        /// slots in the native hierarchy slab.</summary>
        internal bool m_RectHeaderPosDirty;

        internal void EnsureWorld()
        {
            SyncJobs();
            var h = m_Header;
            if (h == null) return;
            if ((h->NodeFlags[m_Slot] & TransformHierarchyHeader.NodeFlagWorldDirty) == 0) return;
            if ((h->Flags & TransformHierarchyHeader.HierarchyFlagHasRect) != 0)
            {
                var r = root;
                if (r.m_RectHeaderPosDirty)
                {
                    r.m_RectHeaderPosDirty = false;
                    r.SyncRectLocalPositionsSubtree();
                }
                else
                {
                    // Runtime RectTransform layout edits already sync affected subtrees on write
                    // (MarkChanged / MarkParentChangedRectSubtree / hierarchy rebuild), so an
                    // upward ancestor sync suffices instead of walking the entire Canvas subtree.
                    SyncRectLocalPositionsUpward();
                }
            }
            TransformWorldNative.EnsureWorld(h, (uint)m_Slot, Compat.TransformLocalPoseMatrixMeasured);
        }

        internal virtual void SyncRectLocalPositionToHeader() { }

        internal void SyncRectLocalPositionsSubtree()
        {
            SyncRectLocalPositionToHeader();
            for (int i = 0; i < m_Children.Count; i++)
                m_Children[i].SyncRectLocalPositionsSubtree();
        }

        void SyncRectLocalPositionsUpward()
        {
            for (var t = this; t != null; t = t.m_Parent)
                t.SyncRectLocalPositionToHeader();
        }

        Matrix4x4 ComputeDetachedLocalToWorld()
        {
            bool measured = Compat.TransformLocalPoseMatrixMeasured;
            var matrix = Matrix4x4.TRS(GetLocalPosition(), m_LocalRotation, m_LocalScale, measured);
            for (var ancestor = m_Parent; ancestor != null; ancestor = ancestor.m_Parent)
            {
                var parentMatrix = Matrix4x4.TRS(ancestor.GetLocalPosition(), ancestor.m_LocalRotation, ancestor.m_LocalScale, measured);
                matrix = MultiplyAffine(parentMatrix, matrix);
            }
            return matrix;
        }

        Quaternion ComputeDetachedWorldRotation()
        {
            var rot = m_LocalRotation;
            for (var ancestor = m_Parent; ancestor != null; ancestor = ancestor.m_Parent)
                rot = MultiplyHierarchyRotation(ancestor.m_LocalRotation, ReflectRotation(rot, ancestor.m_LocalScale));
            return rot;
        }

        internal bool m_MotionDirty;

        /// <summary>The stamp of the last change of the local values (prefab instances' modifications
        /// take it at the next record point: <see cref="Unbound.Runtime.PrefabRecordTiming"/>).</summary>
        internal long m_ChangeStamp;

        /// <summary>The local values a prefab instance's modifications use.</summary>
        internal struct LocalPose
        {
            internal Vector3 Position, Scale, EulerHint;
            internal Quaternion Rotation;
        }

        /// <summary>The pose after the last change, and the one the last Editor update took.</summary>
        internal LocalPose m_PoseAfterChange = new LocalPose { Rotation = Quaternion.identity, Scale = Vector3.one };
        internal LocalPose m_TakenPose;
        internal bool m_HasTakenPose;

        internal LocalPose CurrentPose() => new LocalPose
        {
            Position = m_LocalPosition, Rotation = m_LocalRotation, Scale = m_LocalScale, EulerHint = m_LocalEulerAnglesHint,
        };

        /// <summary>Sets the local values without any change notification (read back at once).</summary>
        internal void SetPoseQuietly(LocalPose pose)
        {
            m_LocalPosition = pose.Position;
            m_LocalRotation = pose.Rotation;
            m_LocalScale = pose.Scale;
            m_LocalEulerAnglesHint = pose.EulerHint;
        }

        /// <summary>Records the initial local pose and parent of a clone before activation.</summary>
        internal void InitializePoseSnapshot()
        {
            m_PoseParent = m_Parent;
            m_PoseAfterChange = CurrentPose();
        }

        /// <summary>Whether a pose setter queued deferred dirtying on this Transform (flushed by
        /// EditorUtility.GetDirtyCount on this Transform, AssetDatabase.ImportAsset, or a changed-file
        /// save; matches Unity 6000.0.71f1, tests/projects/prefabdirtyapi).</summary>
        internal volatile bool m_PendingDirty;
        static readonly object s_PendingDirtyLock = new object();
        static readonly List<int> s_PendingDirtyIds = new List<int>();
        static int s_PendingCleared;
        static volatile bool s_HasPendingDirty;

        internal static bool HasPendingDirty => s_HasPendingDirty;

        internal void QueuePendingDirty()
        {
            if (m_PendingDirty || m_Destroyed) return;
            if (ComponentFactory.IsDeserializing || PrefabRecordTiming.Quiet > 0 || UnityEditor.EditorUtility.SuppressSetterDirty > 0 || ScriptedImports.Importing) return;
            lock (s_PendingDirtyLock)
            {
                if (m_PendingDirty || m_Destroyed) return;
                m_PendingDirty = true;
                s_PendingDirtyIds.Add(m_InstanceID);
                s_HasPendingDirty = true;
            }
        }

        internal void ClearPendingDirty()
        {
            if (!m_PendingDirty) return;
            lock (s_PendingDirtyLock)
            {
                if (!m_PendingDirty) return;
                m_PendingDirty = false;
                if (++s_PendingCleared >= 1024 && s_PendingCleared * 2 >= s_PendingDirtyIds.Count)
                    CompactPendingDirtyLocked();
            }
        }

        static void CompactPendingDirtyLocked()
        {
            int write = 0;
            for (int i = 0; i < s_PendingDirtyIds.Count; i++)
            {
                int id = s_PendingDirtyIds[i];
                if (ObjectRegistry.FindById(id) is Transform tr && tr.m_PendingDirty && !tr.m_Destroyed)
                    s_PendingDirtyIds[write++] = id;
            }
            if (write < s_PendingDirtyIds.Count)
                s_PendingDirtyIds.RemoveRange(write, s_PendingDirtyIds.Count - write);
            s_PendingCleared = 0;
            s_HasPendingDirty = s_PendingDirtyIds.Count > 0;
        }

        internal void FlushPendingDirty()
        {
            if (!m_PendingDirty) return;
            bool flushed;
            lock (s_PendingDirtyLock)
            {
                flushed = m_PendingDirty;
                if (flushed)
                {
                    m_PendingDirty = false;
                    if (++s_PendingCleared >= 1024 && s_PendingCleared * 2 >= s_PendingDirtyIds.Count)
                        CompactPendingDirtyLocked();
                }
            }
            if (flushed && !m_Destroyed) UnityEditor.EditorUtility.MarkObjectDirtyDirect(this);
        }

        internal static void FlushAllPendingDirty()
        {
            if (!s_HasPendingDirty) return;
            List<Transform> pending = null;
            lock (s_PendingDirtyLock)
            {
                if (s_PendingDirtyIds.Count == 0)
                {
                    s_HasPendingDirty = false;
                    return;
                }
                for (int i = 0; i < s_PendingDirtyIds.Count; i++)
                {
                    if (ObjectRegistry.FindById(s_PendingDirtyIds[i]) is Transform tr && tr.m_PendingDirty)
                    {
                        tr.m_PendingDirty = false;
                        if (!tr.m_Destroyed)
                        {
                            pending ??= new List<Transform>();
                            pending.Add(tr);
                        }
                    }
                }
                s_PendingDirtyIds.Clear();
                s_PendingCleared = 0;
                s_HasPendingDirty = false;
            }
            if (pending != null)
                for (int i = 0; i < pending.Count; i++)
                    if (!pending[i].m_Destroyed)
                        UnityEditor.EditorUtility.MarkObjectDirtyDirect(pending[i]);
        }

        /// <summary>This transform changed: it and every descendant must recompute their world state.</summary>
        internal void SyncRenderWorldLink()
        {
            var go = m_GameObject;
            if (go == null || !go.m_HasRenderWorldComponent) return;
            var comps = go.m_Components;
            for (int i = 0; i < comps.Count; i++)
            {
                if (comps[i] is Renderer r && r.m_NativeRenderSlot >= 0)
                    RenderWorldNative.UpdateRendererTransform(r);
                else if (comps[i] is Terrain terrain && terrain.Renderer is { } tr && tr.m_NativeRenderSlot >= 0)
                    RenderWorldNative.UpdateRendererTransform(tr);
                else if (comps[i] is LODGroup lod && lod.m_NativeLodSlot >= 0)
                    RenderWorldNative.UpdateLodGroup(lod);
            }
        }

        internal void SyncRenderWorldLinkSubtree()
        {
            SyncRenderWorldLink();
            for (int i = 0; i < m_Children.Count; i++)
                m_Children[i].SyncRenderWorldLinkSubtree();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void NotifyLeafRenderWorldDirty()
        {
            var go = m_GameObject;
            if (go == null || !go.m_HasRenderWorldComponent) return;
            var comps = go.m_Components;
            for (int i = 0; i < comps.Count; i++)
            {
                if (comps[i] is Renderer r && r.m_NativeRenderSlot >= 0)
                    RenderWorldNative.MarkRendererBoundsDirty(r.m_NativeRenderSlot);
                else if (comps[i] is Terrain terrain && terrain.Renderer is { } tr && tr.m_NativeRenderSlot >= 0)
                    RenderWorldNative.MarkRendererBoundsDirty(tr.m_NativeRenderSlot);
            }
        }

        internal void MarkChanged(bool layoutChanged = false, bool deferDirty = true, bool rectLayoutAffected = true)
        {
            if (s_AnimatedPhysicsStamp != 0) m_AnimatedPhysicsStamp = s_AnimatedPhysicsStamp;
            if (Unbound.Runtime.PrefabRecordTiming.Quiet == 0)
            {
                // The pose the last update took: the one after the last change before it (none known
                // for the first change: the stored values stand for it).
                if (m_ChangeStamp == 0) m_HasTakenPose = false;
                else if (m_ChangeStamp < Unbound.Runtime.PrefabRecordTiming.TransformsTaken)
                {
                    m_TakenPose = m_PoseAfterChange;
                    m_HasTakenPose = true;
                }
                m_ChangeStamp = Unbound.Runtime.PrefabRecordTiming.Stamp;
            }
            var pose = CurrentPose();
            bool sameParent = ReferenceEquals(m_PoseParent, m_Parent);
            bool poseChanged = layoutChanged || !sameParent
                || !pose.Position.Equals(m_PoseAfterChange.Position)
                || !pose.Rotation.Equals(m_PoseAfterChange.Rotation)
                || !pose.Scale.Equals(m_PoseAfterChange.Scale);
            m_PoseParent = m_Parent;
            m_PoseAfterChange = pose;
            if (poseChanged && deferDirty && sameParent)
                QueuePendingDirty();
            var h = m_Header;
            bool rectLayoutChanged = layoutChanged || !sameParent || rectLayoutAffected;
            if (h != null)
            {
                bool hasRect = (h->Flags & TransformHierarchyHeader.HierarchyFlagHasRect) != 0;
                if (hasRect && !rectLayoutChanged && root.m_RectHeaderPosDirty)
                    rectLayoutChanged = true;
                if (this is RectTransform) SyncRectLocalPositionToHeader();
                if (m_Children.Count == 0)
                {
                    if (m_Parent == null && m_RectHeaderPosDirty) m_RectHeaderPosDirty = false;
                    h->NodeFlags[m_Slot] |= TransformHierarchyHeader.NodeFlagWorldDirty | TransformHierarchyHeader.NodeFlagHasChanged;
                    h->Versions[m_Slot]++;
                    if (poseChanged) h->PoseVersions[m_Slot]++;
                    h->Flags = (h->Flags | TransformHierarchyHeader.HierarchyFlagDirty)
                        & ~TransformHierarchyHeader.HierarchyFlagPartialRead;
                    NotifyLeafRenderWorldDirty();
                    if (ObjectDispatch.HasTransformTracking) ObjectDispatch.TransformChanged(this);
                    if (FrameBuilder.IsMotionSeeded) FrameBuilder.MarkMotionTransformDirty(this);
                }
                else if (hasRect && rectLayoutChanged)
                {
                    // RectTransform dimension listeners expect depth-first dirtying so a child's
                    // callback sees its own descendants updated while later siblings are not yet traversed.
                    if (m_Parent == null && m_RectHeaderPosDirty) m_RectHeaderPosDirty = false;
                    h->NodeFlags[m_Slot] |= TransformHierarchyHeader.NodeFlagWorldDirty | TransformHierarchyHeader.NodeFlagHasChanged;
                    h->Versions[m_Slot]++;
                    if (poseChanged) h->PoseVersions[m_Slot]++;
                    h->Flags = (h->Flags | TransformHierarchyHeader.HierarchyFlagDirty)
                        & ~TransformHierarchyHeader.HierarchyFlagPartialRead;
                    RenderWorldNative.BumpTransformEpoch();
                    if (ObjectDispatch.HasTransformTracking) ObjectDispatch.TransformChanged(this);
                    if (FrameBuilder.IsMotionSeeded) FrameBuilder.MarkMotionTransformDirty(this);
                    for (int i = 0; i < m_Children.Count; i++)
                        m_Children[i].MarkParentChangedRectSubtree(poseChanged);
                }
                else
                {
                    TransformWorldNative.MarkSubtreeDirty(h, (uint)m_Slot, poseChanged);
                    if (hasRect) RenderWorldNative.BumpTransformEpoch();
                    if (ObjectDispatch.HasTransformTracking)
                        NotifyObjectDispatchSubtree();
                    if (FrameBuilder.IsMotionSeeded)
                        NotifyMotionSubtree();
                }
            }
            else
            {
                if (poseChanged) m_DetachedPoseVersion++;
                m_DetachedHasChanged = true;
                m_DetachedVersion++;
                ObjectDispatch.TransformChanged(this);
                FrameBuilder.MarkMotionTransformDirty(this);
                for (int i = 0; i < m_Children.Count; i++)
                    m_Children[i].MarkParentChangedDetached(poseChanged);
            }
            OnLocalChanged(rectLayoutChanged);
        }

        internal void MarkParentChanged(bool poseChanged)
        {
            var h = m_Header;
            if (h != null)
            {
                bool hasRect = (h->Flags & TransformHierarchyHeader.HierarchyFlagHasRect) != 0;
                if (this is RectTransform) SyncRectLocalPositionToHeader();
                if (m_Children.Count == 0)
                {
                    h->NodeFlags[m_Slot] |= TransformHierarchyHeader.NodeFlagWorldDirty | TransformHierarchyHeader.NodeFlagHasChanged;
                    h->Versions[m_Slot]++;
                    if (poseChanged) h->PoseVersions[m_Slot]++;
                    h->Flags = (h->Flags | TransformHierarchyHeader.HierarchyFlagDirty)
                        & ~TransformHierarchyHeader.HierarchyFlagPartialRead;
                    NotifyLeafRenderWorldDirty();
                    if (ObjectDispatch.HasTransformTracking) ObjectDispatch.TransformChanged(this);
                    if (FrameBuilder.IsMotionSeeded) FrameBuilder.MarkMotionTransformDirty(this);
                    if (hasRect) OnParentChanged();
                }
                else if (hasRect)
                {
                    MarkParentChangedRectSubtree(poseChanged);
                }
                else
                {
                    TransformWorldNative.MarkSubtreeDirty(h, (uint)m_Slot, poseChanged);
                    if (ObjectDispatch.HasTransformTracking)
                        NotifyObjectDispatchSubtree();
                    if (FrameBuilder.IsMotionSeeded)
                        NotifyMotionSubtree();
                }
            }
            else
            {
                MarkParentChangedDetached(poseChanged);
            }
        }

        void MarkParentChangedRectSubtree(bool poseChanged)
        {
            var h = m_Header;
            if (h != null)
            {
                if (this is RectTransform) SyncRectLocalPositionToHeader();
                h->NodeFlags[m_Slot] |= TransformHierarchyHeader.NodeFlagWorldDirty | TransformHierarchyHeader.NodeFlagHasChanged;
                h->Versions[m_Slot]++;
                if (poseChanged) h->PoseVersions[m_Slot]++;
                h->Flags = (h->Flags | TransformHierarchyHeader.HierarchyFlagDirty)
                    & ~TransformHierarchyHeader.HierarchyFlagPartialRead;
                RenderWorldNative.BumpTransformEpoch();
            }
            else
            {
                if (poseChanged) m_DetachedPoseVersion++;
                m_DetachedHasChanged = true;
                m_DetachedVersion++;
            }
            if (ObjectDispatch.HasTransformTracking) ObjectDispatch.TransformChanged(this);
            if (FrameBuilder.IsMotionSeeded) FrameBuilder.MarkMotionTransformDirty(this);
            for (int i = 0; i < m_Children.Count; i++)
                m_Children[i].MarkParentChangedRectSubtree(poseChanged);
            // Dimension listeners can read world matrices on this branch's descendants.
            OnParentChanged();
        }

        void MarkParentChangedDetached(bool poseChanged)
        {
            if (poseChanged) m_DetachedPoseVersion++;
            m_DetachedHasChanged = true;
            m_DetachedVersion++;
            ObjectDispatch.TransformChanged(this);
            FrameBuilder.MarkMotionTransformDirty(this);
            for (int i = 0; i < m_Children.Count; i++)
                m_Children[i].MarkParentChangedDetached(poseChanged);
            // Dimension listeners can read world matrices on this branch's descendants.
            OnParentChanged();
        }

        internal void OnJobWriteComplete(bool dispatch, bool motion)
        {
            var h = m_Header;
            if (h == null) return;
            if (this is RectTransform rt)
            {
                var lp = h->LocalPos[m_Slot];
                var reference = rt.AnchorReference();
                rt.m_AnchoredPosition = new Vector2(lp.x - reference.x, lp.y - reference.y);
                rt.m_LocalPosition = lp;
            }
            if (Unbound.Runtime.PrefabRecordTiming.Quiet == 0)
            {
                if (m_ChangeStamp == 0) m_HasTakenPose = false;
                else if (m_ChangeStamp < Unbound.Runtime.PrefabRecordTiming.TransformsTaken)
                {
                    m_TakenPose = m_PoseAfterChange;
                    m_HasTakenPose = true;
                }
                m_ChangeStamp = Unbound.Runtime.PrefabRecordTiming.Stamp;
            }
            m_PoseParent = m_Parent;
            m_PoseAfterChange = CurrentPose();
            if (!m_PendingDirty) QueuePendingDirty();
            if (dispatch) ObjectDispatch.TransformChanged(this);
            if (motion) FrameBuilder.MarkMotionTransformDirty(this);
            bool hasRect = (h->Flags & TransformHierarchyHeader.HierarchyFlagHasRect) != 0;
            if (m_Children.Count > 0)
            {
                if (dispatch)
                    for (int i = 0; i < m_Children.Count; i++) m_Children[i].NotifyObjectDispatchSubtree();
                if (motion)
                    for (int i = 0; i < m_Children.Count; i++) m_Children[i].NotifyMotionSubtree();
                if (hasRect)
                    for (int i = 0; i < m_Children.Count; i++) m_Children[i].NotifyRectParentChangedSubtree();
            }
            OnLocalChanged();
        }

        void NotifyRectParentChangedSubtree()
        {
            for (int i = 0; i < m_Children.Count; i++)
                m_Children[i].NotifyRectParentChangedSubtree();
            OnParentChanged();
        }

        void NotifyObjectDispatchSubtree()
        {
            ObjectDispatch.TransformChanged(this);
            for (int i = 0; i < m_Children.Count; i++)
                m_Children[i].NotifyObjectDispatchSubtree();
        }

        void NotifyMotionSubtree()
        {
            FrameBuilder.MarkMotionTransformDirty(this);
            for (int i = 0; i < m_Children.Count; i++)
                m_Children[i].NotifyMotionSubtree();
        }

        /// <summary>RectTransforms recompute their rect when the parent's changes.</summary>
        internal virtual void OnParentChanged() { }

        internal virtual void OnLocalChanged() { }

        internal virtual void OnLocalChanged(bool layoutChanged) => OnLocalChanged();

        /// <summary>Children or the parent changed (layout and canvas bookkeeping listen).</summary>
        internal virtual void OnHierarchyChanged() { }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_LocalRotation = body.Quaternion("m_LocalRotation");
            m_LocalPosition = body.Vector3("m_LocalPosition");
            m_LocalScale = body.Vector3("m_LocalScale", Vector3.one);
            m_ConstrainProportionsScale = body.Bool("m_ConstrainProportionsScale");
            m_LocalEulerAnglesHint = body.Vector3("m_LocalEulerAnglesHint");
            InitializePoseSnapshot();
        }

        internal override void WriteSerialized(UnityYamlWriter.Writer w)
        {
            // A RectTransform's document has no version line (tests/projects/scenesave).
            if (!(this is RectTransform)) w.Int("serializedVersion", 2);
            w.Quaternion("m_LocalRotation", m_LocalRotation);
            w.Vector3("m_LocalPosition", m_LocalPosition);
            w.Vector3("m_LocalScale", m_LocalScale);
            w.Bool("m_ConstrainProportionsScale", m_ConstrainProportionsScale);
            w.RefList("m_Children", SavedChildren());
            w.Ref("m_Father", m_Parent);
            w.Vector3("m_LocalEulerAnglesHint", m_LocalEulerAnglesHint);
        }

        /// <summary>The children a saved file lists: not those of GameObjects that are not saved
        /// (HideFlags.DontSaveInEditor).</summary>
        IEnumerable<Transform> SavedChildren()
        {
            foreach (var child in m_Children)
                if ((child.gameObject.HideFlagsNoThrow & HideFlags.DontSaveInEditor) == 0) yield return child;
        }

        // ------------------------------------------------------------------ space conversion

        public Vector3 TransformPoint(Vector3 position)
        {
            MainThreadCheck.Check("TransformPoint");
            SyncJobs();
            var h = m_Header;
            if (h != null)
            {
                if ((h->Flags & TransformHierarchyHeader.HierarchyFlagHasRect) != 0)
                    SyncRectLocalPositionsUpward();
                return TransformWorldNative.TransformPoint(h, (uint)m_Slot, position);
            }
            for (var ancestor = this; ancestor != null; ancestor = ancestor.m_Parent)
                position = ancestor.TransformLocalPoint(position);
            return position;
        }

        public Vector3 TransformPoint(float x, float y, float z) => TransformPoint(new Vector3(x, y, z));

        public Vector3 InverseTransformPoint(Vector3 position)
        {
            MainThreadCheck.Check("InverseTransformPoint");
            SyncJobs();
            return InverseHierarchyPoint(position);
        }

        public Vector3 InverseTransformPoint(float x, float y, float z) => InverseTransformPoint(new Vector3(x, y, z));

        public Vector3 TransformDirection(Vector3 direction) => rotation * direction;

        public Vector3 TransformDirection(float x, float y, float z) => TransformDirection(new Vector3(x, y, z));

        public Vector3 InverseTransformDirection(Vector3 direction) => Quaternion.Inverse(rotation) * direction;

        public Vector3 InverseTransformDirection(float x, float y, float z) => InverseTransformDirection(new Vector3(x, y, z));

        public Vector3 TransformVector(Vector3 vector) => localToWorldMatrix.MultiplyVector(vector);

        public Vector3 TransformVector(float x, float y, float z) => TransformVector(new Vector3(x, y, z));

        public Vector3 InverseTransformVector(Vector3 vector) => worldToLocalMatrix.MultiplyVector(vector);

        public Vector3 InverseTransformVector(float x, float y, float z) => InverseTransformVector(new Vector3(x, y, z));

        public void TransformPoints(Span<Vector3> positions)
        {
            var m = localToWorldMatrix;
            for (int i = 0; i < positions.Length; i++) positions[i] = m.MultiplyPoint3x4(positions[i]);
        }

        public void TransformPoints(ReadOnlySpan<Vector3> positions, Span<Vector3> transformedPositions)
        {
            var m = localToWorldMatrix;
            for (int i = 0; i < positions.Length; i++) transformedPositions[i] = m.MultiplyPoint3x4(positions[i]);
        }

        public void InverseTransformPoints(Span<Vector3> positions)
        {
            var m = worldToLocalMatrix;
            for (int i = 0; i < positions.Length; i++) positions[i] = m.MultiplyPoint3x4(positions[i]);
        }

        public void InverseTransformPoints(ReadOnlySpan<Vector3> positions, Span<Vector3> transformedPositions)
        {
            var m = worldToLocalMatrix;
            for (int i = 0; i < positions.Length; i++) transformedPositions[i] = m.MultiplyPoint3x4(positions[i]);
        }

        public void TransformDirections(Span<Vector3> directions)
        {
            var r = rotation;
            for (int i = 0; i < directions.Length; i++) directions[i] = r * directions[i];
        }

        public void TransformDirections(ReadOnlySpan<Vector3> directions, Span<Vector3> transformedDirections)
        {
            var r = rotation;
            for (int i = 0; i < directions.Length; i++) transformedDirections[i] = r * directions[i];
        }

        public void InverseTransformDirections(Span<Vector3> directions)
        {
            var r = Quaternion.Inverse(rotation);
            for (int i = 0; i < directions.Length; i++) directions[i] = r * directions[i];
        }

        public void InverseTransformDirections(ReadOnlySpan<Vector3> directions, Span<Vector3> transformedDirections)
        {
            var r = Quaternion.Inverse(rotation);
            for (int i = 0; i < directions.Length; i++) transformedDirections[i] = r * directions[i];
        }

        public void TransformVectors(Span<Vector3> vectors)
        {
            var m = localToWorldMatrix;
            for (int i = 0; i < vectors.Length; i++) vectors[i] = m.MultiplyVector(vectors[i]);
        }

        public void TransformVectors(ReadOnlySpan<Vector3> vectors, Span<Vector3> transformedVectors)
        {
            var m = localToWorldMatrix;
            for (int i = 0; i < vectors.Length; i++) transformedVectors[i] = m.MultiplyVector(vectors[i]);
        }

        public void InverseTransformVectors(Span<Vector3> vectors)
        {
            var m = worldToLocalMatrix;
            for (int i = 0; i < vectors.Length; i++) vectors[i] = m.MultiplyVector(vectors[i]);
        }

        public void InverseTransformVectors(ReadOnlySpan<Vector3> vectors, Span<Vector3> transformedVectors)
        {
            var m = worldToLocalMatrix;
            for (int i = 0; i < vectors.Length; i++) transformedVectors[i] = m.MultiplyVector(vectors[i]);
        }

        // ------------------------------------------------------------------ movement

        public void Translate(Vector3 translation, [UnityEngine.Internal.DefaultValue("Space.Self")] Space relativeTo)
        {
            if (relativeTo == Space.World) position += translation;
            else position += TransformDirection(translation);
        }

        public void Translate(Vector3 translation) => Translate(translation, Space.Self);

        public void Translate(float x, float y, float z, [UnityEngine.Internal.DefaultValue("Space.Self")] Space relativeTo) =>
            Translate(new Vector3(x, y, z), relativeTo);

        public void Translate(float x, float y, float z) => Translate(new Vector3(x, y, z), Space.Self);

        public void Translate(Vector3 translation, Transform relativeTo)
        {
            if (relativeTo) position += relativeTo.TransformDirection(translation);
            else position += translation;
        }

        public void Translate(float x, float y, float z, Transform relativeTo) => Translate(new Vector3(x, y, z), relativeTo);

        public void Rotate(Vector3 eulers, [UnityEngine.Internal.DefaultValue("Space.Self")] Space relativeTo)
        {
            var eulerRotation = Quaternion.Euler(eulers.x, eulers.y, eulers.z);
            if (relativeTo == Space.Self)
                localRotation = localRotation * eulerRotation;
            else
                rotation = rotation * (Quaternion.Inverse(rotation) * eulerRotation * rotation);
        }

        public void Rotate(Vector3 eulers) => Rotate(eulers, Space.Self);

        public void Rotate(float xAngle, float yAngle, float zAngle, [UnityEngine.Internal.DefaultValue("Space.Self")] Space relativeTo) =>
            Rotate(new Vector3(xAngle, yAngle, zAngle), relativeTo);

        public void Rotate(float xAngle, float yAngle, float zAngle) => Rotate(new Vector3(xAngle, yAngle, zAngle), Space.Self);

        public void Rotate(Vector3 axis, float angle, [UnityEngine.Internal.DefaultValue("Space.Self")] Space relativeTo)
        {
            if (relativeTo == Space.Self)
                RotateAroundInternal(TransformDirection(axis), angle * Mathf.Deg2Rad);
            else
                RotateAroundInternal(axis, angle * Mathf.Deg2Rad);
        }

        public void Rotate(Vector3 axis, float angle) => Rotate(axis, angle, Space.Self);

        internal void RotateAroundInternal(Vector3 worldAxis, float radians)
        {
            var q = QuaternionMath.AngleAxis(radians * Mathf.Rad2Deg, worldAxis);
            rotation = q * rotation;
        }

        public void RotateAround(Vector3 point, Vector3 axis, float angle)
        {
            // C# in Unity too: the position turns through the scripting Quaternion.AngleAxis; only the
            // rotation goes through the native turn below.
            var worldPos = position;
            var q = Quaternion.AngleAxis(angle, axis);
            var dif = worldPos - point;
            dif = q * dif;
            worldPos = point + dif;
            position = worldPos;
            RotateAroundInternal(axis, angle * Mathf.Deg2Rad);
        }

        [Obsolete("warning use Transform.Rotate instead.")]
        public void RotateAround(Vector3 axis, float angle) => RotateAroundInternal(axis, angle * Mathf.Deg2Rad);

        [Obsolete("warning use Transform.Rotate instead.")]
        public void RotateAroundLocal(Vector3 axis, float angle) => RotateAroundInternal(TransformDirection(axis), angle * Mathf.Deg2Rad);

        public void LookAt(Transform target, [UnityEngine.Internal.DefaultValue("Vector3.up")] Vector3 worldUp)
        {
            if (target) LookAt(target.position, worldUp);
        }

        public void LookAt(Transform target)
        {
            if (target) LookAt(target.position, Vector3.up);
        }

        public void LookAt(Vector3 worldPosition, [UnityEngine.Internal.DefaultValue("Vector3.up")] Vector3 worldUp)
        {
            var forward = worldPosition - position;
            if (forward.sqrMagnitude < 1e-12f) return;
            rotation = Quaternion.LookRotationSilent(forward, worldUp);
        }

        public void LookAt(Vector3 worldPosition) => LookAt(worldPosition, Vector3.up);

        // ------------------------------------------------------------------ hierarchy

        public Transform parent
        {
            get
            {
                MainThreadCheck.Check("GetParent");
                return m_Parent;
            }
            set
            {
                if (this is RectTransform)
                    Debug.LogWarning("Parent of RectTransform is being set with parent property. Consider using the SetParent method instead, with the worldPositionStays argument set to false. This will retain local orientation and scale rather than world orientation and scale, which can prevent common UI scaling issues.", this);
                SetParent(value, true);
            }
        }

        internal Transform parentInternal
        {
            get => m_Parent;
            set => SetParent(value, true);
        }

        public Transform root
        {
            get
            {
                var t = this;
                while (t.m_Parent != null) t = t.m_Parent;
                return t;
            }
        }

        public int childCount
        {
            get
            {
                MainThreadCheck.Check("get_childCount");
                return m_Children.Count;
            }
        }

        public Transform GetChild(int index)
        {
            MainThreadCheck.Check("GetChild");
            if (index < 0 || index >= m_Children.Count)
                throw new UnityException("Transform child out of bounds");
            return m_Children[index];
        }

        [Obsolete("warning use Transform.childCount instead (UnityUpgradable) -> Transform.childCount", false)]
        public int GetChildCount() => m_Children.Count;

        public void SetParent(Transform p) => SetParent(p, true);

        public void SetParent(Transform parent, bool worldPositionStays)
        {
            MainThreadCheck.Check("SetParent");
            ThrowIfDestroyed();
            // Itself as its parent: nothing changes and nothing is logged (tests/projects/objecterrors).
            if (parent == this) return;
            if ((object)parent != null && parent.m_Destroyed) parent = null;
            if (parent == m_Parent) return;
            if (parent != null && parent.IsChildOf(this))
            {
                Debug.LogError("Cannot make a GameObject a child of itself or of one of its descendants.", this);
                return;
            }
            if (Hierarchy.RefusesAssetParenting(this, parent)) return;
            var previousParent = m_Parent;
            Hierarchy.SetParent(this, parent, worldPositionStays, -1);
            SceneRegistry.BumpHierarchyRevisionFor(m_GameObject);
            UnityEditor.EditorApplication.MarkHierarchyDirty(m_GameObject);
            if (previousParent != null)
            {
                SceneRegistry.BumpHierarchyRevisionFor(previousParent.m_GameObject);
                UnityEditor.EditorApplication.MarkHierarchyDirty(previousParent.m_GameObject);
            }
        }

        /// <summary>Re-parents without the checks and messages of SetParent (loaders and clones).</summary>
        internal void SetParentRaw(Transform parent)
        {
            SyncJobs();
            var previous = m_Parent;
            bool parentChanged = !ReferenceEquals(previous, parent);
            previous?.m_Children.Remove(this);
            m_Parent = m_PoseParent = parent;
            parent?.m_Children.Add(this);
            RecordHierarchyParentChange(previous, parent);
            MarkParentChanged(parentChanged);
        }

        /// <summary>Computes and applies local values that keep the world pose under a new parent.</summary>
        internal virtual void KeepWorldPose(Vector3 worldPosition, Quaternion worldRotation, Vector3 worldScale, Transform newParent)
        {
            Vector3 localPosition;
            if (newParent == null)
            {
                m_LocalRotation = NormalizeParentingRotation(worldRotation);
                m_LocalScale = worldScale;
                SetLocalPosition(worldPosition);
                return;
            }
            else
            {
                m_LocalRotation = NormalizeParentingRotation(newParent.InverseHierarchyRotation(worldRotation));
                localPosition = newParent.InverseHierarchyPoint(worldPosition);
            }
            // Measure the scale contributed by the new hierarchy with a unit local
            // scale, in the original world rotation's frame. Public parenting
            // controls: tests/projects/solverpairorder/Sources/TransformInputs.
            var rotationMatrix = Matrix4x4.Rotate(m_LocalRotation);
            rotationMatrix = MultiplyRotationScale(newParent.localToWorldMatrix, rotationMatrix);
            var inheritedScale = MultiplyRotationScale(Matrix4x4.Rotate(Quaternion.Inverse(worldRotation)), rotationMatrix);
            m_LocalScale = new Vector3(
                worldScale.x * ReciprocalScale(inheritedScale.m00),
                worldScale.y * ReciprocalScale(inheritedScale.m11),
                worldScale.z * ReciprocalScale(inheritedScale.m22));
            SetLocalPosition(localPosition);
        }

        // Keep the measured accumulation order when removing a rotation from scale.
        // TransformInputs covers every component with tilted and nested controls.
        internal static Matrix4x4 MultiplyRotationScale(in Matrix4x4 a, in Matrix4x4 b)
        {
            return new Matrix4x4
            {
                m00 = (a.m01 * b.m10 + a.m02 * b.m20) + a.m00 * b.m00,
                m01 = (a.m01 * b.m11 + a.m02 * b.m21) + a.m00 * b.m01,
                m02 = (a.m01 * b.m12 + a.m02 * b.m22) + a.m00 * b.m02,
                m03 = 0f,
                m10 = (a.m11 * b.m10 + a.m12 * b.m20) + a.m10 * b.m00,
                m11 = (a.m11 * b.m11 + a.m12 * b.m21) + a.m10 * b.m01,
                m12 = (a.m11 * b.m12 + a.m12 * b.m22) + a.m10 * b.m02,
                m13 = 0f,
                m20 = (a.m21 * b.m10 + a.m22 * b.m20) + a.m20 * b.m00,
                m21 = (a.m21 * b.m11 + a.m22 * b.m21) + a.m20 * b.m01,
                m22 = (a.m21 * b.m12 + a.m22 * b.m22) + a.m20 * b.m02,
                m23 = 0f,
                m33 = 1f,
            };
        }

        internal static Vector3 LossyScaleFromWorld(Quaternion worldRotation, in Matrix4x4 localToWorld)
        {
            var inverseRotation = Matrix4x4.Rotate(Quaternion.Inverse(worldRotation));
            var m = MultiplyRotationScale(inverseRotation, localToWorld);
            return new Vector3(m.m00, m.m11, m.m22);
        }

        internal static Matrix4x4 MultiplyAffine(in Matrix4x4 a, in Matrix4x4 b)
        {
            return new Matrix4x4
            {
                m00 = (a.m01 * b.m10 + a.m02 * b.m20) + a.m00 * b.m00,
                m01 = (a.m01 * b.m11 + a.m02 * b.m21) + a.m00 * b.m01,
                m02 = (a.m01 * b.m12 + a.m02 * b.m22) + a.m00 * b.m02,
                m03 = ((a.m01 * b.m13 + a.m02 * b.m23) + a.m00 * b.m03) + a.m03,
                m10 = (a.m11 * b.m10 + a.m12 * b.m20) + a.m10 * b.m00,
                m11 = (a.m11 * b.m11 + a.m12 * b.m21) + a.m10 * b.m01,
                m12 = (a.m11 * b.m12 + a.m12 * b.m22) + a.m10 * b.m02,
                m13 = ((a.m11 * b.m13 + a.m12 * b.m23) + a.m10 * b.m03) + a.m13,
                m20 = (a.m21 * b.m10 + a.m22 * b.m20) + a.m20 * b.m00,
                m21 = (a.m21 * b.m11 + a.m22 * b.m21) + a.m20 * b.m01,
                m22 = (a.m21 * b.m12 + a.m22 * b.m22) + a.m20 * b.m02,
                m23 = ((a.m21 * b.m13 + a.m22 * b.m23) + a.m20 * b.m03) + a.m23,
                m33 = 1f,
            };
        }

        internal static float ReciprocalScale(float scale)
        {
            if (MathF.Abs(scale) < 1e-9f) return 0f;
            float estimate = float.ReciprocalEstimate(scale);
            float first = estimate * (2.0000005f - scale * estimate);
            float refined = first * (2f - scale * first);
            return float.IsNaN(refined) ? estimate : refined;
        }

        Matrix4x4 InverseLocalMatrix() => InverseTRS(GetLocalPosition(), m_LocalRotation, m_LocalScale, true);

        /// <summary>The world to local matrix without scale: the inverse of the world rotation and
        /// position (a camera's view is built on it: Camera.worldToCameraMatrix).</summary>
        internal Matrix4x4 WorldToLocalMatrixNoScale() => InverseTRS(position, rotation, Vector3.one, false);

        /// <summary>
        /// The inverse of a translation, rotation and (optionally) scale as the Unity 6000.0.71f1
        /// Editor builds it: the inverse rotation's matrix with its exact off-diagonal zeros positive
        /// (the basis adds the identity), each row scaled by the reciprocal scale, then translated by
        /// the negated position, summed as x + (y + z) (tests/projects/cameramatrices
        /// <c>world to local/*</c>: the signs of zero at the origin follow the negated position).
        /// </summary>
        internal static Matrix4x4 InverseTRS(Vector3 position, Quaternion rotation, Vector3 scale, bool scaled)
        {
            var inverse = Matrix4x4.Rotate(Quaternion.Inverse(rotation));
            inverse.m10 += 0f;
            inverse.m20 += 0f;
            inverse.m01 += 0f;
            inverse.m21 += 0f;
            inverse.m02 += 0f;
            inverse.m12 += 0f;
            var negated = -position;
            for (int row = 0; row < 3; row++)
            {
                if (scaled)
                {
                    float reciprocal = ReciprocalScale(scale[row]);
                    for (int column = 0; column < 3; column++) inverse[row, column] *= reciprocal;
                }
                inverse[row, 3] = inverse[row, 0] * negated.x + (inverse[row, 1] * negated.y + inverse[row, 2] * negated.z);
            }
            return inverse;
        }

        // Position composition retains the original vector separately from the
        // rotation's diagonal correction. Its rounding differs from a matrix product.
        internal static Vector3 RotateHierarchyPoint(Quaternion q, Vector3 point)
        {
            var delta = Matrix4x4.Rotate(q);
            delta.m00 = -(q.y * (q.y * 2f) + q.z * (q.z * 2f));
            delta.m11 = -(q.x * (q.x * 2f) + q.z * (q.z * 2f));
            delta.m22 = -(q.x * (q.x * 2f) + q.y * (q.y * 2f));
            return new Vector3(
                (delta.m02 * point.z + delta.m01 * point.y) + (delta.m00 * point.x + point.x),
                (delta.m12 * point.z + delta.m11 * point.y) + (delta.m10 * point.x + point.y),
                (delta.m22 * point.z + delta.m21 * point.y) + (delta.m20 * point.x + point.z));
        }

        Vector3 TransformLocalPoint(Vector3 point) =>
            RotateHierarchyPoint(m_LocalRotation, Vector3.Scale(point, m_LocalScale)) + GetLocalPosition();

        Vector3 InverseHierarchyPoint(Vector3 point)
        {
            var h = m_Header;
            if (h != null)
            {
                if ((h->Flags & TransformHierarchyHeader.HierarchyFlagHasRect) != 0)
                    SyncRectLocalPositionsUpward();
                return TransformWorldNative.InverseTransformPoint(h, (uint)m_Slot, point);
            }
            if (m_Parent != null) point = m_Parent.InverseHierarchyPoint(point);
            point = RotateHierarchyPoint(Quaternion.Inverse(m_LocalRotation), point - GetLocalPosition());
            return new Vector3(point.x * ReciprocalScale(m_LocalScale.x), point.y * ReciprocalScale(m_LocalScale.y), point.z * ReciprocalScale(m_LocalScale.z));
        }

        Quaternion InverseHierarchyRotation(Quaternion rotation)
        {
            var h = m_Header;
            if (h != null)
                return TransformWorldNative.InverseHierarchyRotation(h, (uint)m_Slot, rotation);
            if (m_Parent != null) rotation = m_Parent.InverseHierarchyRotation(rotation);
            return ReflectRotation(MultiplyHierarchyRotation(Quaternion.Inverse(m_LocalRotation), rotation), m_LocalScale);
        }

        internal static Quaternion MultiplyHierarchyRotation(Quaternion a, Quaternion b) => new Quaternion(
            (a.w * b.x + (a.y * b.z - a.z * b.y)) + a.x * b.w,
            (a.w * b.y + (a.z * b.x - a.x * b.z)) + a.y * b.w,
            ((a.w * b.z - a.y * b.x) + a.z * b.w) + a.x * b.y,
            ((a.w * b.w - a.x * b.x) - a.z * b.z) - a.y * b.y);

        // A set rotation divided by its length. The Linux x86_64 Editor sums the squares as a horizontal add
        // does, (x² + y²) + (z² + w²) for x and z and (y² + z²) + (w² + x²) for y and w; every host takes
        // that order (the macOS arm64 Editor's own one is not reproduced).
        internal static Quaternion NormalizeParentingRotation(Quaternion q)
        {
            float x = q.x * q.x, y = q.y * q.y, z = q.z * q.z, w = q.w * q.w;
            float xz = (x + y) + (z + w), yw = (y + z) + (w + x);
            float sxz = MathF.Sqrt(xz), syw = MathF.Sqrt(yw);
            return new Quaternion(xz > 1e-30f ? q.x / sxz : 0f, yw > 1e-30f ? q.y / syw : 0f,
                xz > 1e-30f ? q.z / sxz : 0f, yw > 1e-30f ? q.w / syw : 1f);
        }

        public void DetachChildren()
        {
            // A prefab asset keeps its children: one error naming the first (Unity 6000.0.71f1,
            // tests/projects/gameinterop hier.detach_children).
            if (m_Children.Count > 0 && Hierarchy.IsLoadedPrefabAsset(this))
            {
                Debug.LogError($"{Hierarchy.AssetParentingRefused} (GameObject: '{m_Children[0].m_GameObject.m_Name}').", this);
                return;
            }
            for (int i = m_Children.Count - 1; i >= 0; i--)
                m_Children[i].SetParent(null, true);
        }

        public void SetAsFirstSibling() => SetSiblingIndex(0);

        public void SetAsLastSibling() => SetSiblingIndex(int.MaxValue);

        public void SetSiblingIndex(int index) => Hierarchy.SetSiblingIndex(this, index);

        public int GetSiblingIndex() => Hierarchy.GetSiblingIndex(this);

        public Transform Find(string n)
        {
            if (n == null) throw new ArgumentNullException("Name cannot be null");
            MainThreadCheck.Check("FindRelativeTransformWithPath");
            var current = this;
            foreach (var part in n.Split('/'))
            {
                if (part.Length == 0) continue;
                Transform next = null;
                foreach (var child in current.m_Children)
                {
                    if (child.m_GameObject.m_Name == part)
                    {
                        next = child;
                        break;
                    }
                }
                if (next == null) return null;
                current = next;
            }
            return current;
        }

        [Obsolete("FindChild has been deprecated. Use Find instead (UnityUpgradable) -> Find([mscorlib] System.String)", false)]
        public Transform FindChild(string n) => Find(n);

        public bool IsChildOf(Transform parent)
        {
            for (var t = this; t != null; t = t.m_Parent)
                if (t == parent) return true;
            return false;
        }

        public IEnumerator GetEnumerator() => new Enumerator(this);

        sealed class Enumerator : IEnumerator
        {
            readonly Transform outer;
            int currentIndex = -1;

            internal Enumerator(Transform outer) { this.outer = outer; }

            public object Current => outer.GetChild(currentIndex);

            public bool MoveNext()
            {
                int childCount = outer.childCount;
                return ++currentIndex < childCount;
            }

            public void Reset() { currentIndex = -1; }
        }

        static bool IsFinite(Vector3 v) =>
            !(float.IsNaN(v.x) || float.IsNaN(v.y) || float.IsNaN(v.z) ||
              float.IsInfinity(v.x) || float.IsInfinity(v.y) || float.IsInfinity(v.z));

        void InvalidValue(string property, Vector3 value) =>
            Debug.LogError($"transform.{property} assign attempt for '{name}' is not valid. Input {property} is {{ {value.x}, {value.y}, {value.z} }}.", this);
    }

    internal enum RotationOrder
    {
        OrderXYZ = 0,
        OrderXZY = 1,
        OrderYZX = 2,
        OrderYXZ = 3,
        OrderZXY = 4,
        OrderZYX = 5,
    }
}
