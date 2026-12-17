using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unbound.Box3D;
using Unbound.Runtime;

namespace UnityEngine
{
    public enum ArticulationDofLock
    {
        LockedMotion = 0,
        LimitedMotion = 1,
        FreeMotion = 2,
    }

    [ClassId(171741748)]
    [RequireComponent(typeof(Transform))]
    public partial class ArticulationBody : Behaviour
    {
        // Six DofLock.FreeMotion entries, two bits per axis in PhysX order.
        const uint FreeAxes = 0xAAA;
        static readonly Quaternion s_DefaultAnchorRotation = new Quaternion(0f, 0f, 0.7071068f, 0.7071068f);

        B3.ArticulationLinkDef m_Settings = new B3.ArticulationLinkDef
        {
            ChildAnchorRotation = s_DefaultAnchorRotation,
            ParentAnchorRotation = s_DefaultAnchorRotation,
            Mass = 1,
            LinearDamping = 0.05f,
            AngularDamping = 0.05f,
            JointFriction = 0.05f,
            UseGravity = 1,
            Motions = FreeAxes,
        };
        bool m_MatchAnchors = true;
        bool m_Immovable;
        internal int m_IncludeLayers;
        internal int m_ExcludeLayers;
        CollisionDetectionMode m_CollisionDetectionMode;
        int m_SolverIterations = Physics.defaultSolverIterations;
        int m_SolverVelocityIterations = Physics.defaultSolverVelocityIterations;

        internal PhysicsWorld.Space m_Space;
        internal PhysicsWorld.ArticulationTree m_Tree;
        internal bool m_MassDirty;
        internal ArticulationBody m_ParentBody;
        internal int m_Index = -1;
        internal ulong m_Link;
        internal ulong m_LinkOrder;
        internal ArticulationBody m_BuiltAnchorParent;
        Vector3 m_BuiltParentAnchorPosition;
        Quaternion m_BuiltParentAnchorRotation;
        internal Vector3 m_PreStepVelocity;
        internal ulong m_ContactRequestStamp;
        internal int m_CachedContactRequest;
        internal bool m_Changed, m_SimulationSettingsDirty;
        bool m_JointFramesDirty;
        bool m_JointConfigDirty;

        public ArticulationBody() { }

        ArticulationBody Parent => PhysicsWorld.FindArticulation(m_GameObject?.m_Transform.m_Parent,
            registeredOnly: m_Space != null);

        public bool isRoot => Parent == null;
        public int index
        {
            get
            {
                if (m_Space == null) return Compat.ArticulationPhysicsMeasured ? -1 : 0;
                PhysicsWorld.FlushArticulation(this);
                return m_Link != 0 ? m_Index : -1;
            }
        }
        public int dofCount
        {
            get
            {
                if (Compat.ArticulationPhysicsMeasured)
                {
                    if (m_Space == null) return 0;
                    PhysicsWorld.FlushArticulation(this);
                    if (m_Link == 0 || m_ParentBody == null) return 0;
                    return CountDofs();
                }
                return isRoot ? 0 : CountDofs();
            }
        }
        public ArticulationJointType jointType
        {
            get => (ArticulationJointType)m_Settings.JointType;
            set
            {
                if ((int)value == m_Settings.JointType) return;
                if (Compat.ArticulationPhysicsMeasured)
                {
                    m_Settings.JointType = (int)value;
                    JointConfigChanged();
                }
                else
                {
                    m_Settings.JointType = (int)value;
                    Changed();
                }
            }
        }
        public bool immovable
        {
            get => m_Immovable;
            set { if (value != m_Immovable) { m_Immovable = value; SimulationSettingsChanged(); } }
        }
        public bool useGravity
        {
            get => m_Settings.UseGravity != 0;
            set
            {
                if (value == useGravity) return;
                m_Settings.UseGravity = value ? 1 : 0;
                SimulationSettingsChanged();
            }
        }
        public float mass
        {
            get => m_Settings.Mass;
            set
            {
                float next = Mathf.Max(1e-7f, value);
                if (next.Equals(m_Settings.Mass)) return;
                m_Settings.Mass = next;
                m_MassScalarDirty = true;
                if (m_ImplicitTensor) m_MassDirty = true;
                PhysicsWorld.MarkArticulationMassDirty(this);
            }
        }
        public float linearDamping { get => m_Settings.LinearDamping; set => SetDamping(ref m_Settings.LinearDamping, value); }
        public float angularDamping { get => m_Settings.AngularDamping; set => SetDamping(ref m_Settings.AngularDamping, value); }
        public float jointFriction { get => m_Settings.JointFriction; set => SetDamping(ref m_Settings.JointFriction, value); }
        public LayerMask includeLayers
        {
            get
            {
                if (!Compat.ArticulationPhysicsMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.ArticulationBody.includeLayers");
                    return default;
                }
                return m_IncludeLayers;
            }
            set
            {
                if (!Compat.ArticulationPhysicsMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.ArticulationBody.includeLayers");
                    return;
                }
                if (m_IncludeLayers == value) return;
                m_IncludeLayers = value;
                RefilterAttachedColliders();
            }
        }

        public LayerMask excludeLayers
        {
            get
            {
                if (!Compat.ArticulationPhysicsMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.ArticulationBody.excludeLayers");
                    return default;
                }
                return m_ExcludeLayers;
            }
            set
            {
                if (!Compat.ArticulationPhysicsMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.ArticulationBody.excludeLayers");
                    return;
                }
                if (m_ExcludeLayers == value) return;
                m_ExcludeLayers = value;
                RefilterAttachedColliders();
            }
        }

        public CollisionDetectionMode collisionDetectionMode
        {
            get
            {
                if (!Compat.ArticulationPhysicsMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.ArticulationBody.collisionDetectionMode");
                    return default;
                }
                MainThreadCheck.Check("get_collisionDetectionMode");
                return m_CollisionDetectionMode;
            }
            set
            {
                if (!Compat.ArticulationPhysicsMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.ArticulationBody.collisionDetectionMode");
                    return;
                }
                MainThreadCheck.Check("set_collisionDetectionMode");
                if (m_CollisionDetectionMode == value) return;
                m_CollisionDetectionMode = value;
                if (m_Link != 0)
                {
                    PhysicsWorld.CompleteQueryJobs();
                    B3.ua3_body_set_bullet(m_Link, (int)value);
                }
            }
        }

        void RefilterAttachedColliders()
        {
            if (m_Space is not { } space) return;
            foreach (var c in space.Colliders)
                if (ReferenceEquals(c.m_AttachedArticulation, this)) PhysicsWorld.Refilter(c);
        }

        public int solverIterations { get => SolverRoot.m_SolverIterations; set => SetIterations(value, velocity: false); }
        public int solverVelocityIterations { get => SolverRoot.m_SolverVelocityIterations; set => SetIterations(value, velocity: true); }

        ArticulationBody SolverRoot
        {
            get
            {
                var root = this;
                if (Compat.ArticulationPhysicsMeasured)
                    while (root.Parent is { } parent) root = parent;
                return root;
            }
        }

        public Vector3 anchorPosition
        {
            get => m_Settings.ChildAnchorPosition;
            set { if (!value.Equals(anchorPosition)) { m_Settings.ChildAnchorPosition = value; UpdateAnchors(); } }
        }
        public Quaternion anchorRotation
        {
            get => m_Settings.ChildAnchorRotation;
            set { value = value.normalized; if (!value.Equals(anchorRotation)) { m_Settings.ChildAnchorRotation = value; UpdateAnchors(); } }
        }
        public Vector3 parentAnchorPosition
        {
            get => m_Settings.ParentAnchorPosition;
            set { if (!m_MatchAnchors && !value.Equals(parentAnchorPosition)) { m_Settings.ParentAnchorPosition = value; m_BuiltAnchorParent = null; JointFramesChanged(); } }
        }
        public Quaternion parentAnchorRotation
        {
            get => m_Settings.ParentAnchorRotation;
            set { value = value.normalized; if (!m_MatchAnchors && !value.Equals(parentAnchorRotation)) { m_Settings.ParentAnchorRotation = value; m_BuiltAnchorParent = null; JointFramesChanged(); } }
        }
        public bool matchAnchors
        {
            get => m_MatchAnchors;
            set { if (m_MatchAnchors != value) { m_MatchAnchors = value; if (value) UpdateAnchors(); } }
        }

        [Obsolete("computeParentAnchor has been renamed to matchAnchors (UnityUpgradable) -> matchAnchors")]
        public bool computeParentAnchor { get => matchAnchors; set => matchAnchors = value; }

        public ArticulationDofLock twistLock { get => GetMotion(0); set => SetMotion(0, value); }
        public ArticulationDofLock swingYLock { get => GetMotion(1); set => SetMotion(1, value); }
        public ArticulationDofLock swingZLock { get => GetMotion(2); set => SetMotion(2, value); }
        public ArticulationDofLock linearLockX { get => GetMotion(3); set => SetMotion(3, value); }
        public ArticulationDofLock linearLockY { get => GetMotion(4); set => SetMotion(4, value); }
        public ArticulationDofLock linearLockZ { get => GetMotion(5); set => SetMotion(5, value); }

        ArticulationDofLock GetMotion(int axis) =>
            (ArticulationDofLock)((m_Settings.Motions >> (axis * 2)) & 3u);

        void SetMotion(int axis, ArticulationDofLock motion)
        {
            if (GetMotion(axis) == motion) return;
            if (Compat.ArticulationPhysicsMeasured)
            {
                StoreMotion(axis, motion);
                JointConfigChanged();
                return;
            }
            StoreMotion(axis, motion);
            Changed();
        }

        void StoreMotion(int axis, ArticulationDofLock motion)
        {
            int shift = axis * 2;
            m_Settings.Motions = (m_Settings.Motions & ~(3u << shift)) | (((uint)motion & 3u) << shift);
        }

        internal uint ActiveAxes()
        {
            switch (jointType)
            {
                case ArticulationJointType.PrismaticJoint:
                    for (int axis = 3; axis <= 5; axis++)
                        if (GetMotion(axis) != ArticulationDofLock.LockedMotion)
                            return m_Settings.Motions & (3u << (axis * 2));
                    // Matches Unity 6000.0.71f1: a PrismaticJoint with all linear axes locked
                    // falls back to free motion on X (tests/projects/jointprojection articulation-topology alllocked/*).
                    return Compat.ArticulationPhysicsMeasured ? ((uint)ArticulationDofLock.FreeMotion << (3 * 2)) : 0u;
                case ArticulationJointType.RevoluteJoint:
                {
                    uint twist = m_Settings.Motions & 3u;
                    // Matches Unity 6000.0.71f1: a RevoluteJoint with twistLock == LockedMotion
                    // falls back to free twist motion (articulation-topology alllocked/*).
                    return twist != 0 ? twist : (Compat.ArticulationPhysicsMeasured ? (uint)ArticulationDofLock.FreeMotion : 0u);
                }
                case ArticulationJointType.SphericalJoint:
                {
                    uint rot = m_Settings.Motions & 63u;
                    // Matches Unity 6000.0.71f1: a SphericalJoint with all 3 rotational axes locked
                    // falls back to free motion on all 3 axes (articulation-topology alllocked/*).
                    return rot != 0 ? rot : (Compat.ArticulationPhysicsMeasured ? 0x2Au : 0u);
                }
                default: return 0;
            }
        }

        internal int CountDofs()
        {
            int count = 0;
            for (uint motions = ActiveAxes(); motions != 0; motions >>= 2)
                if ((motions & 3) != 0) count++;
            // PhysX reduced-coordinate spherical joints with 2 unlocked axes occupy 3 DOFs in the cache
            // (with the remaining axis constrained by an internal lock), matching Unity 6000.0.71f1.
            return m_Settings.JointType == (int)ArticulationJointType.SphericalJoint && count == 2 ? 3 : count;
        }

        public int GetDofStartIndices(List<int> dofStartIndices)
        {
            ArgumentNullException.ThrowIfNull(dofStartIndices);
            if (Compat.ArticulationPhysicsMeasured)
            {
                if (m_Space == null)
                {
                    dofStartIndices.Clear();
                    return 0;
                }
                PhysicsWorld.FlushArticulation(this);
            }
            else
            {
                PhysicsWorld.Flush();
            }
            dofStartIndices.Clear();
            return PhysicsWorld.ArticulationDofStarts(this, dofStartIndices);
        }

        void UpdateAnchors()
        {
            m_BuiltAnchorParent = null;
            if (m_Space == null) return;
            if (m_MatchAnchors && Parent is { } parent)
            {
                MatchParentAnchors(ref m_Settings, parent);
                RecordBuiltParentAnchor(parent, m_Settings.ParentAnchorPosition, m_Settings.ParentAnchorRotation);
            }
            JointFramesChanged();
        }

        internal void MatchAnchorsTo(ArticulationBody parent)
        {
            if (!m_MatchAnchors || parent == null) return;
            MatchParentAnchors(ref m_Settings, parent);
            RecordBuiltParentAnchor(parent, m_Settings.ParentAnchorPosition, m_Settings.ParentAnchorRotation);
            JointFramesChanged();
        }

        void RecordBuiltParentAnchor(ArticulationBody parent, Vector3 position, Quaternion rotation)
        {
            m_BuiltAnchorParent = parent;
            m_BuiltParentAnchorPosition = position;
            m_BuiltParentAnchorRotation = rotation;
        }

        void MatchParentAnchors(ref B3.ArticulationLinkDef settings, ArticulationBody parent)
        {
            settings.ParentAnchorPosition = parent.transform.InverseTransformPoint(transform.TransformPoint(settings.ChildAnchorPosition));
            settings.ParentAnchorRotation = Quaternion.Inverse(parent.transform.rotation) * transform.rotation * settings.ChildAnchorRotation;
        }

        internal B3.ArticulationLinkDef Definition(ArticulationBody parent)
        {
            var def = m_Settings;
            def.Position = transform.position;
            def.Rotation = transform.rotation;
            def.Parent = parent != null ? parent.m_Index : -1;
            def.Motions = parent != null ? ActiveAxes() : 0;
            if (def.Motions == 0) def.JointType = (int)ArticulationJointType.FixedJoint;
            if (parent != null)
            {
                // Initial construction aligns the physics frames without overwriting the public
                // anchor fields. An explicit match or anchor edit also updates those fields.
                // When a sibling topology edit rebuilds the tree, links whose parent did not
                // change retain their previously built parent anchor frame (matches Unity 6000.0.71f1,
                // articulation-topology reparent/same-tree-*).
                if (m_MatchAnchors)
                {
                    if (Compat.ArticulationPhysicsMeasured && ReferenceEquals(m_BuiltAnchorParent, parent))
                    {
                        def.ParentAnchorPosition = m_BuiltParentAnchorPosition;
                        def.ParentAnchorRotation = m_BuiltParentAnchorRotation;
                    }
                    else
                    {
                        MatchParentAnchors(ref def, parent);
                        RecordBuiltParentAnchor(parent, def.ParentAnchorPosition, def.ParentAnchorRotation);
                    }
                }
                else
                {
                    m_BuiltAnchorParent = null;
                }
                ScaleJointOffsets(ref def, parent);
            }
            else
            {
                m_BuiltAnchorParent = null;
            }
            PopulateLinkDrives(ref def);
            PopulateLinkLimits(ref def);
            def.CollisionDetectionMode = Compat.ArticulationPhysicsMeasured ? (int)m_CollisionDetectionMode : 0;
            return def;
        }

        void ScaleJointOffsets(ref B3.ArticulationLinkDef def, ArticulationBody parent)
        {
            def.ChildAnchorPosition = Quaternion.Inverse(transform.rotation) * transform.TransformVector(def.ChildAnchorPosition);
            def.ParentAnchorPosition = Quaternion.Inverse(parent.transform.rotation) * parent.transform.TransformVector(def.ParentAnchorPosition);
        }

        void JointFramesChanged()
        {
            if (m_Link == 0) return;
            m_JointFramesDirty = true;
            SimulationSettingsChanged();
        }

        void JointConfigChanged()
        {
            if (m_Space == null) return;
            if (m_Link == 0) return;
            m_JointConfigDirty = true;
            SimulationSettingsChanged();
        }

        void SetIterations(int value, bool velocity)
        {
            var root = SolverRoot;
            ref int setting = ref (velocity ? ref root.m_SolverVelocityIterations : ref root.m_SolverIterations);
            value = Math.Clamp(value, 1, 255);
            if (value == setting) return;
            setting = value;
            root.SimulationSettingsChanged();
        }

        void SetDamping(ref float setting, float value)
        {
            value = Mathf.Max(0, value);
            if (value.Equals(setting)) return;
            setting = value;
            SimulationSettingsChanged();
        }

        void SimulationSettingsChanged()
        {
            if (m_Space is not { } space) return;
            m_SimulationSettingsDirty = true;
            space.ArticulationSettingsDirty = true;
            if (m_Tree != null) m_Tree.SettingsDirty = true;
        }

        internal void SetNativeLink(ulong link)
        {
            // A new link starts with the current definition. Pending updates were for its predecessor.
            m_Link = link;
            if (link == 0) m_Index = -1;
            m_InitialMassPending = link != 0;
            m_MassDirty = false;
            m_MassScalarDirty = false;
            m_JointFramesDirty = false;
            m_JointConfigDirty = false;
            m_DrivesDirty = false;
            m_SimulationSettingsDirty = false;
        }

        internal void ApplySimulationSettings()
        {
            m_SimulationSettingsDirty = false;
            bool updateFrames = m_JointFramesDirty;
            bool updateJointConfig = m_JointConfigDirty;
            bool updateDrives = m_DrivesDirty;
            m_JointFramesDirty = false;
            m_JointConfigDirty = false;
            m_DrivesDirty = false;
            if (m_Link == 0) return;
            B3.ua3_articulation_link_settings(m_Link, linearDamping, angularDamping, jointFriction, m_Settings.UseGravity,
                m_ParentBody == null ? m_SolverIterations : 0, m_SolverVelocityIterations, immovable ? 1 : 0);
            if (updateFrames && m_ParentBody != null)
            {
                var frames = m_Settings;
                ScaleJointOffsets(ref frames, m_ParentBody);
                B3.ua3_articulation_joint_frames(m_Link, frames.ParentAnchorPosition, frames.ParentAnchorRotation,
                    frames.ChildAnchorPosition, frames.ChildAnchorRotation);
            }
            if (updateJointConfig && m_ParentBody != null) ApplyJointConfig();
            else if (updateDrives && m_ParentBody != null) ApplyDriveSettings();
        }

        internal void Changed()
        {
            if (m_Space is not { } space) return;
            m_Changed = true;
            space.ArticulationsDirty = space.StructureDirty = true;
        }

        internal override void OnEngineEnable()
        {
            PhysicsWorld.Add(this);
            if (m_Space != null)
            {
                MatchAnchorsTo(Parent);
                PhysicsWorld.MatchArticulationChildren(transform, this);
            }
        }

        internal override void OnAddedByScript()
        {
            // AddComponent leaves public parent anchors at their default values until an explicit edit
            // or later activation, while the initial link definition aligns the physics frames
            // (matches Unity 6000.0.71f1, tests/projects/jointprojection).
            m_Settings.ParentAnchorPosition = Vector3.zero;
            m_Settings.ParentAnchorRotation = s_DefaultAnchorRotation;
        }

        internal override void OnEngineDisable()
        {
            ResetTransientLimits();
            PhysicsWorld.Remove(this);
        }

        internal override void OnEngineDestroy()
        {
            ResetTransientLimits();
            PhysicsWorld.Remove(this);
        }

        internal string UnsupportedSettings =>
            !Compat.ArticulationPhysicsMeasured && (m_IncludeLayers != 0 || m_ExcludeLayers != 0 || m_CollisionDetectionMode != 0)
                ? "layer overrides or collision detection"
                : null;

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            base.ReadSerialized(body, resolver);
            m_Settings.Mass = body.Float("m_Mass", 1f);
            m_Settings.LinearDamping = body.Float("m_LinearDamping", 0.05f);
            m_Settings.AngularDamping = body.Float("m_AngularDamping", 0.05f);
            m_Settings.JointFriction = body.Float("m_JointFriction", 0.05f);
            m_Settings.UseGravity = body.Bool("m_UseGravity", true) ? 1 : 0;
            m_Settings.JointType = body.Int("m_ArticulationJointType");
            m_Settings.ChildAnchorPosition = body.Vector3("m_AnchorPosition");
            m_Settings.ChildAnchorRotation = ReadAnchorRotation("m_AnchorRotation");
            m_Settings.ParentAnchorPosition = body.Vector3("m_ParentAnchorPosition");
            m_Settings.ParentAnchorRotation = ReadAnchorRotation("m_ParentAnchorRotation");
            m_MatchAnchors = body.Bool("m_MatchAnchors", true);
            m_Immovable = body.Bool("m_Immovable");

            StoreMotion(0, (ArticulationDofLock)body.Int("m_Twist", (int)ArticulationDofLock.FreeMotion));
            StoreMotion(1, (ArticulationDofLock)body.Int("m_SwingY", (int)ArticulationDofLock.FreeMotion));
            StoreMotion(2, (ArticulationDofLock)body.Int("m_SwingZ", (int)ArticulationDofLock.FreeMotion));
            StoreMotion(3, (ArticulationDofLock)body.Int("m_LinearX", (int)ArticulationDofLock.FreeMotion));
            StoreMotion(4, (ArticulationDofLock)body.Int("m_LinearY", (int)ArticulationDofLock.FreeMotion));
            StoreMotion(5, (ArticulationDofLock)body.Int("m_LinearZ", (int)ArticulationDofLock.FreeMotion));
            ReadSerializedDrives(body);
            ReadSerializedMassProperties(body);
            m_IncludeLayers = Collider.ReadMask(body, "m_IncludeLayers", 0);
            m_ExcludeLayers = Collider.ReadMask(body, "m_ExcludeLayers", 0);
            m_CollisionDetectionMode = (CollisionDetectionMode)body.Int("m_CollisionDetectionMode");

            Quaternion ReadAnchorRotation(string key) =>
                body.Get(key) == null ? s_DefaultAnchorRotation : body.Quaternion(key).normalized;
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            base.CopyFrom(source, remap);
            var original = (ArticulationBody)source;
            m_Settings = original.m_Settings;
            m_MatchAnchors = original.m_MatchAnchors;
            CopyDrivesFrom(original);
            CopyMassPropertiesFrom(original);
            m_IncludeLayers = original.m_IncludeLayers;
            m_ExcludeLayers = original.m_ExcludeLayers;
            m_CollisionDetectionMode = original.m_CollisionDetectionMode;
            m_Immovable = original.m_Immovable;
            m_SolverIterations = original.m_SolverIterations;
            m_SolverVelocityIterations = original.m_SolverVelocityIterations;
        }
    }
}
