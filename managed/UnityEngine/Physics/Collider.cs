using System;
using System.Collections.Generic;
using Unbound.Box3D;
using Unbound.Runtime;
using W = Unbound.Runtime.PhysicsWorld;

namespace UnityEngine
{
    /// <summary>
    /// Base of the 3D colliders. While its GameObject is active and it is enabled, a collider adds
    /// one Box3D shape to the body of the Rigidbody it is attached to, or to a static body of its own.
    /// Unlike Behaviours, colliders are Components with their own enabled flag.
    /// </summary>
    [ClassId(56)]
    public partial class Collider : Component
    {
        // Serialized state.
        internal bool m_Enabled = true;
        internal bool m_IsTrigger;
        internal PhysicsMaterial m_Material;
        internal int m_IncludeLayers;
        internal int m_ExcludeLayers;
        internal int m_LayerOverridePriority;
        internal bool m_ProvidesContacts;
        internal int m_ContactReportFlags;
        internal bool m_HasModifiableContacts;

        // Runtime tuning is not serialized or copied into clones. Keep the creation-time
        // project default even while disabled or before the native shape is allocated.
        float m_ContactOffset;

        // Runtime state.
        /// <summary>Its GameObject is active in the hierarchy (the engine enabled it).</summary>
        internal bool m_Active;
        internal bool m_Registered;
        /// <summary>The physics scene it was last registered in, and its GameObject's scene then.</summary>
        internal PhysicsWorld.Space m_Space;
        internal int m_SceneHandle;
        internal bool m_ShapeDirty;
        internal bool m_GeometryDirty;
        internal bool m_StaticActorDirty;
        internal Rigidbody m_AttachedBody;
        internal ArticulationBody m_AttachedArticulation;
        internal W.ArticulationTree m_ShapeArticulationTree;
        internal Component AttachedBody => (Component)m_AttachedBody ?? m_AttachedArticulation;
        internal ulong m_StaticBody;
        internal ulong m_Shape;
        internal IntPtr m_MeshData;
        /// <summary>A TerrainCollider's height field (Box3D data its shape uses).</summary>
        internal IntPtr m_HeightFieldData;
        /// <summary>More shapes of the collider on its body (a terrain's tree colliders).</summary>
        internal readonly System.Collections.Generic.List<ulong> m_ExtraShapes = new System.Collections.Generic.List<ulong>();
        internal int m_TransformVersion = -1;
        /// <summary>The pose the collider was added to the physics scene with: its shape is built
        /// there, and only a transform sync moves it to where its transform has gone since (Unity
        /// creates the shape at once; queries see the move once synced).</summary>
        internal bool m_UseAddedPose;
        internal Vector3 m_AddedPosition;
        internal Quaternion m_AddedRotation;
        internal Matrix4x4 m_AddedMatrix;
        internal int m_AddedVersion;
        internal Matrix4x4 m_ShapeMatrix;
        // Authored rotation in the same cached body frame as m_ShapeMatrix.
        internal Quaternion m_ShapeRotation;
        internal int m_Layer;
        internal PhysicsMaterial m_UsedMaterial;
        internal int m_MaterialVersion;

        public Collider() => m_ContactOffset = Physics.defaultContactOffset;

        internal override void OnEngineEnable()
        {
            m_Active = true;
            if (m_Enabled) W.Add(this);
        }

        internal override void OnEngineDisable()
        {
            m_Active = false;
            W.Remove(this);
        }

        internal override void OnEngineDestroy()
        {
            m_Active = false;
            W.Remove(this);
            W.ForgetIgnoredPairs(this);
        }

        public bool enabled
        {
            get { MainThreadCheck.Check("get_enabled"); return m_Enabled; }
            set
            { MainThreadCheck.Check("set_enabled");
                if (m_Enabled == value) return;
                m_Enabled = value;
                EditorHooks.Current.MarkObjectDirty(this);
                if (!m_Active) return;
                if (value) W.Add(this);
                else W.Remove(this);
            }
        }

        /// <summary>The collider's shape on a body, from <paramref name="toBody"/> (its transform space
        /// to the body frame); 0 when it has none.</summary>
        internal virtual ulong CreateShape(ulong body, in B3.ShapeDef def, Matrix4x4 toBody, Rigidbody rigidbody) => 0;

        /// <summary>The frame of the static body a collider without a Rigidbody gets (its
        /// transform's position and rotation unless the shape needs another).</summary>
        internal virtual void StaticFrame(ref Vector3 position, ref Quaternion rotation) { }

        /// <summary>The bounds of the collider in its transform's space (before scale), for the
        /// bounds of a collider that is not in the world.</summary>
        internal virtual Bounds LocalBounds() => new Bounds(Vector3.zero, Vector3.zero);

        /// <summary>World-scaled low-level geometry of an active, enabled collider; Invalid when
        /// the collider has no active shape (disabled, inactive, WheelCollider, unset asset, or
        /// failed shape creation). Measured in Unity 6000.0.71f1 (<c>tests/projects/defaultcontrols</c>
        /// <c>geom.*</c>).</summary>
        public LowLevelPhysics.GeometryHolder GeometryHolder
        {
            get
            {
                MainThreadCheck.Check("get_GeometryHolder");
                ThrowIfDestroyed();
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Collider.GeometryHolder");
                    return default;
                }
                if (!m_Active || !m_Enabled)
                    return LowLevelPhysics.GeometryHolder.Invalid;
                if (m_Registered)
                {
                    W.PrepareQuery();
                    if (m_Shape == 0)
                        return LowLevelPhysics.GeometryHolder.Invalid;
                }
                return BuildGeometryHolder();
            }
        }

        public T GetGeometry<T>() where T : struct, LowLevelPhysics.IGeometry
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                MainThreadCheck.Check("get_GeometryHolder");
                ThrowIfDestroyed();
                Stubs.NotImplemented("UnityEngine.Collider.GetGeometry");
                return default;
            }
            return GeometryHolder.As<T>();
        }

        internal virtual LowLevelPhysics.GeometryHolder BuildGeometryHolder() => LowLevelPhysics.GeometryHolder.Invalid;

        /// <summary>The shape must be rebuilt (a geometry or contact property changed).</summary>
        internal void ShapeChanged(bool geometryChanged = true)
        {
            if (m_Registered) W.MarkShapeDirty(this, geometryChanged);
        }

        /// <summary>The scales a body-frame matrix applies along the collider's own axes.</summary>
        internal static Vector3 AxisScales(Matrix4x4 m) => new Vector3(
            new Vector3(m.m00, m.m10, m.m20).magnitude,
            new Vector3(m.m01, m.m11, m.m21).magnitude,
            new Vector3(m.m02, m.m12, m.m22).magnitude);

        /// <summary>The rotation of a body-frame matrix (its axes without scale).</summary>
        internal static Quaternion AxisRotation(Matrix4x4 m)
        {
            var forward = new Vector3(m.m02, m.m12, m.m22);
            var up = new Vector3(m.m01, m.m11, m.m21);
            if (forward.sqrMagnitude < 1e-20f || up.sqrMagnitude < 1e-20f) return Quaternion.identity;
            return QuaternionMath.LookRotation(forward, up);
        }

        internal static int ReadMask(YNode body, string key, int fallback)
        {
            var node = body.Get(key);
            if (node == null) return fallback;
            var bits = node.Get("m_Bits");
            return bits != null ? unchecked((int)(uint)bits.AsLong(fallback)) : unchecked((int)(uint)node.AsLong(fallback));
        }

        // ------------------------------------------------------------------ properties

        public bool isTrigger
        {
            get { MainThreadCheck.Check("get_isTrigger"); return m_IsTrigger; }
            set
            { MainThreadCheck.Check("set_isTrigger");
                if (Compat.ArticulationPhysicsMeasured && value && this is MeshCollider mc && !mc.m_Convex)
                {
                    Debug.LogError(MeshCollider.ConcaveTriggerError, this);
                    return;
                }
                if (m_IsTrigger == value) return;
                m_IsTrigger = value;
                ShapeChanged(geometryChanged: false);
                EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        public Rigidbody attachedRigidbody
        {
            get
            { MainThreadCheck.Check("get_attachedRigidbody");
                if (m_Registered)
                {
                    W.Flush();
                    return Compat.ArticulationPhysicsMeasured
                        ? ((m_Shape != 0 || this is WheelCollider) ? m_AttachedBody : null)
                        : m_AttachedBody;
                }
                return W.AuthoredColliderBody(this) as Rigidbody;
            }
        }


        public ArticulationBody attachedArticulationBody
        {
            get
            {
                MainThreadCheck.Check("get_attachedArticulationBody");
                if (!Compat.ArticulationPhysicsMeasured)
                {
                    if (this is CharacterController) return null;
                    if (m_Registered)
                    {
                        W.Flush();
                        if (m_AttachedBody != null) return null;
                    }
                    else if (W.FindRigidbody(this, registeredOnly: false) != null) return null;
                    return W.FindArticulation(transform);
                }
                if (m_Registered)
                {
                    W.Flush();
                    return m_Shape != 0 ? m_AttachedArticulation : null;
                }
                return W.AuthoredColliderBody(this) as ArticulationBody;
            }
        }

        public PhysicsMaterial sharedMaterial
        {
            get { MainThreadCheck.Check("get_sharedMaterial"); return m_Material; }
            set
            { MainThreadCheck.Check("SetMaterial");
                m_Material = value;
                W.MaterialChanged(this);
            }
        }

        /// <summary>The collider's own copy of its material, made on first use as in Unity.</summary>
        public PhysicsMaterial material
        {
            get
            {
                if (m_Material == null || (Compat.PhysicsMaterialInstancesMeasured
                    ? m_Material.m_InstanceOwnerId != m_InstanceID : m_Material.m_InstanceOwnerId == 0))
                {
                    var source = m_Material;
                    var instanceName = source != null ? source.name + " (Instance)"
                        : Compat.PhysicsMaterialInstancesMeasured ? "" : "Default (Instance)";
                    var copy = new PhysicsMaterial(instanceName);
                    if (source != null) copy.CopyValues(source);
                    copy.m_InstanceOwnerId = m_InstanceID;
                    m_Material = copy;
                    W.MaterialChanged(this);
                }
                return m_Material;
            }
            set => sharedMaterial = value;
        }

        public float contactOffset
        {
            get { MainThreadCheck.Check("get_contactOffset"); return m_ContactOffset; }
            set
            { MainThreadCheck.Check("set_contactOffset");
                // Unity ignores assignments without a shape, including disabled and
                // geometry-less colliders. Flush our lazy allocation before checking.
                if (value <= 0f || !m_Registered) return;
                W.Flush();
                if (m_Shape == 0) return;
                m_ContactOffset = value;
                B3.ua3_shape_set_contact_offset(m_Shape, value);
                foreach (var extra in m_ExtraShapes) B3.ua3_shape_set_contact_offset(extra, value);
            }
        }

        public bool hasModifiableContacts
        {
            get { MainThreadCheck.Check("get_hasModifiableContacts"); return m_HasModifiableContacts; }
            set
            { MainThreadCheck.Check("set_hasModifiableContacts");
                if (m_HasModifiableContacts == value) return;
                m_HasModifiableContacts = value;
                W.Refilter(this);
            }
        }

        public bool providesContacts
        {
            get => m_ProvidesContacts;
            set
            {
                if (m_ProvidesContacts == value) return;
                m_ProvidesContacts = value;
                W.NotifyContactTopologyChanged();
            }
        }

        public int layerOverridePriority
        {
            get => m_LayerOverridePriority;
            set
            {
                if (m_LayerOverridePriority == value) return;
                m_LayerOverridePriority = value;
                W.Refilter(this);
            }
        }

        public LayerMask includeLayers
        {
            get => m_IncludeLayers;
            set
            {
                m_IncludeLayers = value;
                W.Refilter(this);
            }
        }

        public LayerMask excludeLayers
        {
            get => m_ExcludeLayers;
            set
            {
                m_ExcludeLayers = value;
                W.Refilter(this);
            }
        }

        /// <summary>The world-space bounds of the collider's shape.</summary>
        public Bounds bounds
        {
            get
            { MainThreadCheck.Check("get_bounds");
                if (this is CharacterController controller)
                {
                    if (m_Registered) W.PrepareQuery();
                    return controller.ControllerBounds();
                }
                if (m_Registered)
                {
                    W.PrepareQuery();
                    if (m_Shape != 0)
                    {
                        B3.ua3_shape_aabb(m_Shape, out var box);
                        var b = new Bounds();
                        b.SetMinMax(box.Lower, box.Upper);
                        return b;
                    }
                    if (Compat.ArticulationPhysicsMeasured &&
                        ((this is MeshCollider mc && !mc.m_Convex && (m_AttachedArticulation != null || (m_AttachedBody != null && !m_AttachedBody.m_IsKinematic)))
                         || (this is TerrainCollider && (m_AttachedArticulation != null || m_AttachedBody != null))))
                        return new Bounds(Vector3.zero, Vector3.zero);
                }
                var local = LocalBounds();
                var m = transform.localToWorldMatrix;
                var center = m.MultiplyPoint3x4(local.center);
                var e = local.extents;
                var extents = new Vector3(
                    Mathf.Abs(m.m00) * e.x + Mathf.Abs(m.m01) * e.y + Mathf.Abs(m.m02) * e.z,
                    Mathf.Abs(m.m10) * e.x + Mathf.Abs(m.m11) * e.y + Mathf.Abs(m.m12) * e.z,
                    Mathf.Abs(m.m20) * e.x + Mathf.Abs(m.m21) * e.y + Mathf.Abs(m.m22) * e.z);
                return new Bounds(center, extents * 2f);
            }
        }

        /// <summary>The closest point of the collider to a position: the position itself when it is inside.</summary>
        public Vector3 ClosestPoint(Vector3 position)
        {
            MainThreadCheck.Check("ClosestPoint");
            return PhysicsQueries.ClosestPoint(this, position);
        }

        public Vector3 ClosestPointOnBounds(Vector3 position) => bounds.ClosestPointUnchecked(position);

        public bool Raycast(Ray ray, out RaycastHit hitInfo, float maxDistance)
        {
            MainThreadCheck.Check("Raycast");
            hitInfo = default;
            W.PrepareQuery();
            if (m_Shape == 0) return false;
            var direction = ray.direction;
            if (direction.sqrMagnitude < 1e-12f) return false;
            float length = PhysicsQueries.Length(maxDistance);
            if (B3.ua3_shape_raycast(m_Shape, ray.origin, direction.normalized * length,
                PhysicsQueries.CastFlags(QueryTriggerInteraction.UseGlobal), out var hit) == 0) return false;
            hitInfo = PhysicsQueries.ToHit(hit, this, length);
            return true;
        }

        // ------------------------------------------------------------------ serialization

        internal void ReadColliderData(YNode body, IReferenceResolver resolver)
        {
            var material = body.Ref("m_Material");
            m_Material = material.IsNull ? null : resolver.Resolve(material, typeof(PhysicsMaterial)) as PhysicsMaterial;
            m_IncludeLayers = ReadMask(body, "m_IncludeLayers", 0);
            m_ExcludeLayers = ReadMask(body, "m_ExcludeLayers", 0);
            m_LayerOverridePriority = body.Int("m_LayerOverridePriority");
            m_IsTrigger = body.Bool("m_IsTrigger");
            m_ProvidesContacts = body.Bool("m_ProvidesContacts");
            m_Enabled = body.Bool("m_Enabled", true);
        }

        internal void WriteColliderData(UnityYamlWriter.Writer w, bool includeEnabled = true)
        {
            w.Ref("m_Material", m_Material);
            w.Mask("m_IncludeLayers", m_IncludeLayers);
            w.Mask("m_ExcludeLayers", m_ExcludeLayers);
            w.Int("m_LayerOverridePriority", m_LayerOverridePriority);
            w.Bool("m_IsTrigger", m_IsTrigger);
            w.Bool("m_ProvidesContacts", m_ProvidesContacts);
            if (includeEnabled) w.Bool("m_Enabled", m_Enabled);
        }

        internal void CopyColliderData(Collider s)
        {
            m_Enabled = s.m_Enabled;
            m_IsTrigger = s.m_IsTrigger;
            m_Material = s.m_Material;
            m_IncludeLayers = s.m_IncludeLayers;
            m_ExcludeLayers = s.m_ExcludeLayers;
            m_LayerOverridePriority = s.m_LayerOverridePriority;
            m_ProvidesContacts = s.m_ProvidesContacts;
            // hasModifiableContacts is not copied: an Instantiate clone starts without it
            // (measured, 6000.0.71f1: tests/projects/contactmodify3d).
        }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver) => ReadColliderData(body, resolver);

        internal override void CopyFrom(Component source, Func<Object, Object> remap) => CopyColliderData((Collider)source);
    }

    [global::UnityEngine.@RequireComponent(typeof(global::UnityEngine.Transform))] [ClassId(65)]
    public partial class BoxCollider : Collider
    {
        internal Vector3 m_Center;
        internal Vector3 m_Size = Vector3.one;

        public BoxCollider() { }

        public Vector3 center
        {
            get => m_Center;
            set { bool changed = !m_Center.Equals(value); m_Center = value; ShapeChanged(); if (changed) EditorHooks.Current.MarkObjectDirty(this); }
        }

        public Vector3 size
        {
            get => m_Size;
            set { bool changed = !m_Size.Equals(value); m_Size = value; ShapeChanged(); if (changed) EditorHooks.Current.MarkObjectDirty(this); }
        }

        [global::System.@ObsoleteAttribute("Use BoxCollider.size instead. (UnityUpgradable) -> size")] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)]
        public Vector3 extents
        {
            get => m_Size * 0.5f;
            set => size = value * 2f;
        }

        internal override ulong CreateShape(ulong body, in B3.ShapeDef def, Matrix4x4 toBody, Rigidbody rigidbody)
        {
            var scales = AxisScales(toBody);
            var half = Vector3.Scale(new Vector3(Mathf.Abs(m_Size.x), Mathf.Abs(m_Size.y), Mathf.Abs(m_Size.z)) * 0.5f, scales);
            half = Vector3.Max(half, new Vector3(1e-4f, 1e-4f, 1e-4f));
            return B3.ua3_shape_box(body, def, toBody.MultiplyPoint3x4(m_Center), AxisRotation(toBody), half);
        }

        internal override Bounds LocalBounds() => new Bounds(m_Center, m_Size);

        internal override LowLevelPhysics.GeometryHolder BuildGeometryHolder()
        {
            var s = AxisScales(m_Registered ? m_ShapeMatrix : transform.localToWorldMatrix);
            var half = new Vector3(
                Mathf.Abs(m_Size.x) * s.x * 0.5f,
                Mathf.Abs(m_Size.y) * s.y * 0.5f,
                Mathf.Abs(m_Size.z) * s.z * 0.5f);
            if (half.x < 1e-4f || half.y < 1e-4f || half.z < 1e-4f)
            {
                Stubs.Ignored("UnityEngine.BoxCollider.GeometryHolder (dimension < 1e-4f)",
                    "Unity's tiny-dimension BoxCollider minimum half-extent is unmeasured; clamping to 1e-4f");
                half = Vector3.Max(half, new Vector3(1e-4f, 1e-4f, 1e-4f));
            }
            return LowLevelPhysics.GeometryHolder.Create(new LowLevelPhysics.BoxGeometry(half));
        }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            ReadColliderData(body, resolver);
            m_Size = body.Vector3("m_Size", Vector3.one);
            m_Center = body.Vector3("m_Center");
        }

        internal override void WriteSerialized(UnityYamlWriter.Writer w)
        {
            WriteColliderData(w);
            w.Vector3("m_Size", m_Size);
            w.Vector3("m_Center", m_Center);
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var s = (BoxCollider)source;
            CopyColliderData(s);
            m_Center = s.m_Center;
            m_Size = s.m_Size;
        }
    }

    [global::UnityEngine.@RequireComponent(typeof(global::UnityEngine.Transform))] [ClassId(135)]
    public partial class SphereCollider : Collider
    {
        internal Vector3 m_Center;
        internal float m_Radius = 0.5f;

        public SphereCollider() { }

        public Vector3 center
        {
            get => m_Center;
            set { bool changed = !m_Center.Equals(value); m_Center = value; ShapeChanged(); if (changed) EditorHooks.Current.MarkObjectDirty(this); }
        }

        public float radius
        {
            get => m_Radius;
            set { bool changed = m_Radius != value; m_Radius = value; ShapeChanged(); if (changed) EditorHooks.Current.MarkObjectDirty(this); }
        }

        internal override ulong CreateShape(ulong body, in B3.ShapeDef def, Matrix4x4 toBody, Rigidbody rigidbody)
        {
            var s = AxisScales(toBody);
            float r = Mathf.Max(1e-4f, Mathf.Abs(m_Radius) * Mathf.Max(s.x, Mathf.Max(s.y, s.z)));
            return B3.ua3_shape_sphere(body, def, toBody.MultiplyPoint3x4(m_Center), r);
        }

        internal override Bounds LocalBounds() => new Bounds(m_Center, Vector3.one * (2f * Mathf.Abs(m_Radius)));

        internal override LowLevelPhysics.GeometryHolder BuildGeometryHolder()
        {
            var s = AxisScales(m_Registered ? m_ShapeMatrix : transform.localToWorldMatrix);
            float r = Mathf.Abs(m_Radius) * Mathf.Max(s.x, Mathf.Max(s.y, s.z));
            if (r < 1e-4f)
            {
                Stubs.Ignored("UnityEngine.SphereCollider.GeometryHolder (radius < 1e-4f)",
                    "Unity's tiny-radius SphereCollider minimum radius is unmeasured; clamping to 1e-4f");
                r = 1e-4f;
            }
            return LowLevelPhysics.GeometryHolder.Create(new LowLevelPhysics.SphereGeometry(r));
        }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            ReadColliderData(body, resolver);
            m_Radius = body.Float("m_Radius", 0.5f);
            m_Center = body.Vector3("m_Center");
        }

        internal override void WriteSerialized(UnityYamlWriter.Writer w)
        {
            WriteColliderData(w);
            w.Float("m_Radius", m_Radius);
            w.Vector3("m_Center", m_Center);
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var s = (SphereCollider)source;
            CopyColliderData(s);
            m_Center = s.m_Center;
            m_Radius = s.m_Radius;
        }
    }

    [global::UnityEngine.@RequireComponent(typeof(global::UnityEngine.Transform))] [ClassId(136)]
    public partial class CapsuleCollider : Collider
    {
        internal Vector3 m_Center;
        internal float m_Radius = 0.5f;
        internal float m_Height = 1f;
        internal int m_Direction = 1;

        public CapsuleCollider() { }

        public Vector3 center
        {
            get => m_Center;
            set { bool changed = !m_Center.Equals(value); m_Center = value; ShapeChanged(); if (changed) EditorHooks.Current.MarkObjectDirty(this); }
        }

        public float radius
        {
            get => m_Radius;
            set { bool changed = m_Radius != value; m_Radius = value; ShapeChanged(); if (changed) EditorHooks.Current.MarkObjectDirty(this); }
        }

        public float height
        {
            get => m_Height;
            set { bool changed = m_Height != value; m_Height = value; ShapeChanged(); if (changed) EditorHooks.Current.MarkObjectDirty(this); }
        }

        /// <summary>The axis of the capsule: 0 X, 1 Y, 2 Z.</summary>
        public int direction
        {
            get => m_Direction;
            set { bool changed = m_Direction != value; m_Direction = value; ShapeChanged(); if (changed) EditorHooks.Current.MarkObjectDirty(this); }
        }

        /// <summary>The capsule's end centers and radius in a frame (see <see cref="Collider.CreateShape"/>).</summary>
        internal void Segment(Matrix4x4 toFrame, out Vector3 a, out Vector3 b, out float radius)
        {
            int axis = Mathf.Clamp(m_Direction, 0, 2);
            var s = AxisScales(toFrame);
            float axisScale = s[axis];
            float radial = axis == 0 ? Mathf.Max(s.y, s.z) : axis == 1 ? Mathf.Max(s.x, s.z) : Mathf.Max(s.x, s.y);
            radius = Mathf.Max(1e-4f, Mathf.Abs(m_Radius) * radial);
            float half = Mathf.Max(0f, Mathf.Abs(m_Height) * axisScale * 0.5f - radius);
            var center = toFrame.MultiplyPoint3x4(m_Center);
            var column = new Vector3(toFrame[0, axis], toFrame[1, axis], toFrame[2, axis]);
            var dir = column.sqrMagnitude > 1e-20f ? column.normalized : Vector3.up;
            a = center - dir * half;
            b = center + dir * half;
        }

        internal override ulong CreateShape(ulong body, in B3.ShapeDef def, Matrix4x4 toBody, Rigidbody rigidbody)
        {
            Segment(toBody, out var a, out var b, out float r);
            // Bounds, axial ray hits and ordered SDK contacts independently measure a
            // minimum half-segment of 5e-6 even when height <= diameter. Keep the
            // capsule geometry instead of replacing it with a sphere.
            float half = Mathf.Max(5e-6f, (b - a).magnitude * 0.5f);
            int axis = Mathf.Clamp(m_Direction, 0, 2);
            const float quarterTurn = 0.70710677f;
            // Unity's local capsule X axis is +X, -Y or -Z. Its sign is observable
            // in the SDK manifold order, even though the capsule volume is symmetric.
            var localRotation = axis == 0 ? Quaternion.identity : axis == 1
                ? new Quaternion(0, 0, -quarterTurn, quarterTurn)
                : new Quaternion(0, quarterTurn, 0, quarterTurn);
            return B3.ua3_shape_capsule_geometry(body, def, (a + b) * 0.5f,
                AxisRotation(toBody) * localRotation, r, half);
        }

        internal override Bounds LocalBounds()
        {
            int axis = Mathf.Clamp(m_Direction, 0, 2);
            var size = Vector3.one * (2f * Mathf.Abs(m_Radius));
            size[axis] = Mathf.Max(size[axis], Mathf.Abs(m_Height));
            return new Bounds(m_Center, size);
        }

        internal override LowLevelPhysics.GeometryHolder BuildGeometryHolder()
        {
            // Measured in Unity 6000.0.71f1 (tests/projects/defaultcontrols geom.capsule*):
            // radius uses max(sx, sz) and halfLength uses sy regardless of direction,
            // with minimum halfLength 5e-6.
            var s = AxisScales(m_Registered ? m_ShapeMatrix : transform.localToWorldMatrix);
            float r = Mathf.Abs(m_Radius) * Mathf.Max(s.x, s.z);
            if (r < 1e-4f)
            {
                Stubs.Ignored("UnityEngine.CapsuleCollider.GeometryHolder (radius < 1e-4f)",
                    "Unity's tiny-radius CapsuleCollider minimum radius is unmeasured; clamping to 1e-4f");
                r = 1e-4f;
            }
            float half = Mathf.Max(5e-6f, Mathf.Abs(m_Height) * s.y * 0.5f - r);
            return LowLevelPhysics.GeometryHolder.Create(new LowLevelPhysics.CapsuleGeometry(r, half));
        }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            ReadColliderData(body, resolver);
            m_Radius = body.Float("m_Radius", 0.5f);
            m_Height = body.Float("m_Height", 1f);
            m_Direction = body.Int("m_Direction", 1);
            m_Center = body.Vector3("m_Center");
        }

        internal override void WriteSerialized(UnityYamlWriter.Writer w)
        {
            WriteColliderData(w);
            w.Float("m_Radius", m_Radius);
            w.Float("m_Height", m_Height);
            w.Int("m_Direction", m_Direction);
            w.Vector3("m_Center", m_Center);
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var s = (CapsuleCollider)source;
            CopyColliderData(s);
            m_Center = s.m_Center;
            m_Radius = s.m_Radius;
            m_Height = s.m_Height;
            m_Direction = s.m_Direction;
        }
    }

    /// <summary>A collider from a mesh: its convex hull (convex), or its triangles, which Box3D (like
    /// Unity since 5) only collides on static and kinematic bodies.</summary>
    [global::UnityEngine.@RequireComponent(typeof(global::UnityEngine.Transform))] [ClassId(64)]
    public partial class MeshCollider : Collider
    {
        internal const string ConcaveTriggerError = "Triggers on concave MeshColliders are not supported";
        internal Mesh m_Mesh;
        internal bool m_Convex;
        internal MeshColliderCookingOptions m_CookingOptions = (MeshColliderCookingOptions)30;
        bool m_WarnedDynamic;
        bool m_WarnedArticulation;
        Mesh m_WarnedArticulationMesh;

        public MeshCollider() { }

        internal override LowLevelPhysics.GeometryHolder BuildGeometryHolder()
        {
            if (m_Mesh == null || m_Mesh.vertexCount == 0)
                return LowLevelPhysics.GeometryHolder.Invalid;
            if (!m_Registered && !m_Convex && (W.AuthoredColliderBody(this) is ArticulationBody || attachedRigidbody is { isKinematic: false }))
                return LowLevelPhysics.GeometryHolder.Invalid;
            var m = m_Registered ? m_ShapeMatrix : transform.localToWorldMatrix;
            var c0 = new Vector3(m.m00, m.m10, m.m20);
            var c1 = new Vector3(m.m01, m.m11, m.m21);
            var c2 = new Vector3(m.m02, m.m12, m.m22);
            var s = new Vector3(c0.magnitude, c1.magnitude, c2.magnitude);
            float det = Vector3.Dot(Vector3.Cross(c0, c1), c2);
            var signed = m_Registered
                ? new Vector3(
                    Vector3.Dot(m_ShapeRotation * Vector3.right, c0),
                    Vector3.Dot(m_ShapeRotation * Vector3.up, c1),
                    Vector3.Dot(m_ShapeRotation * Vector3.forward, c2))
                : transform.lossyScale;
            bool mirrored = det < 0f || signed.x < 0f || signed.y < 0f || signed.z < 0f;
            bool sheared = Mathf.Abs(Vector3.Dot(c0, c1)) > 1e-4f * s.x * s.y
                || Mathf.Abs(Vector3.Dot(c0, c2)) > 1e-4f * s.x * s.z
                || Mathf.Abs(Vector3.Dot(c1, c2)) > 1e-4f * s.y * s.z;
            if (mirrored || sheared)
            {
                Stubs.Ignored("UnityEngine.MeshCollider.GeometryHolder (mirrored or sheared scale)",
                    "Unity's Scale/ScaleAxisRotation decomposition for mirrored or sheared MeshColliders is unmeasured");
            }
            if (m_Convex)
            {
                return LowLevelPhysics.GeometryHolder.Create(new LowLevelPhysics.ConvexMeshGeometry
                {
                    Scale = s,
                    ScaleAxisRotation = Quaternion.identity,
                });
            }
            return LowLevelPhysics.GeometryHolder.Create(new LowLevelPhysics.TriangleMeshGeometry
            {
                Scale = s,
                ScaleAxisRotation = Quaternion.identity,
            });
        }

        public Mesh sharedMesh
        {
            get => m_Mesh;
            set { MissingReferences.Clear(this, "m_Mesh"); m_Mesh = value; ShapeChanged(); }
        }

        public bool convex
        {
            get => m_Convex;
            set
            {
                if (Compat.ArticulationPhysicsMeasured && !value && m_IsTrigger)
                {
                    Debug.LogError(ConcaveTriggerError, this);
                    return;
                }
                if (m_Convex != value && Compat.ColliderLifetimeMeasured) m_StaticActorDirty = true;
                m_Convex = value;
                ShapeChanged();
            }
        }

        /// <summary>A change cooks the mesh again (Unbound's choice, unmeasured: when Unity re-cooks
        /// is not documented).</summary>
        public MeshColliderCookingOptions cookingOptions
        {
            get => m_CookingOptions;
            set
            {
                if (m_CookingOptions == value) return;
                m_CookingOptions = value;
                ShapeChanged();
            }
        }

        /// <summary>The most triangles the native cooking takes: the count shares its argument with
        /// the cooking options (see ua3_mesh_create).</summary>
        const int MaxCookedTriangles = (1 << 27) - 1;

        /// <summary>The cooking options turned off, as ua3_mesh_create takes them in the triangle
        /// count's bits 27-30 (0: every option on, Unity's default). Documented (6000.0 Manual, Mesh
        /// Collider component reference, Cooking Options): Cook for Faster Simulation off cooks faster
        /// and retrieves the mesh data more slowly at runtime; Enable Mesh Cleaning off keeps
        /// degenerate triangles and other artifacts; Weld Colocated Vertices off keeps vertices with the
        /// same position apart; Use Fast Midphase off uses the slower legacy midphase. The PhysX
        /// parameters they map to are Unbound's choice (unmeasured), named on the native side.
        /// Welding without cleaning, which the native cooking does only while it cleans, is done
        /// before it (<see cref="Welded"/>). Welding off with cleaning on is reported, not
        /// approximated (cleaning merges vertices at the same position). InflateConvexMesh is
        /// obsolete in 6000.0 and is not read; convex hulls do not read the options (matches the
        /// Unity 6000.0.71f1 Editor, tests/projects/cookingforcesvideo cooking.*.convex: every
        /// option gives one hull).</summary>
        int CookingFlags()
        {
            var o = m_CookingOptions;
            bool fast = (o & MeshColliderCookingOptions.CookForFasterSimulation) != 0;
            bool clean = (o & MeshColliderCookingOptions.EnableMeshCleaning) != 0;
            bool weld = (o & MeshColliderCookingOptions.WeldColocatedVertices) != 0;
            bool midphase = (o & MeshColliderCookingOptions.UseFastMidphase) != 0;
            if (!weld && clean)
                Stubs.Ignored("MeshColliderCookingOptions.WeldColocatedVertices (off)",
                    "is not honoured yet: with EnableMeshCleaning on, cooking still merges vertices at the same position");
            return (fast ? 0 : 1) | (clean ? 0 : 2) | (weld ? 0 : 4) | (midphase ? 0 : 8);
        }

        internal override unsafe ulong CreateShape(ulong body, in B3.ShapeDef def, Matrix4x4 toBody, Rigidbody rigidbody)
        {
            using var engineReads = Mesh.EngineReads();
            var mesh = m_Mesh;
            if (mesh == null) return 0;
            mesh.EnsureModelLoaded();
            var source = mesh.m_Vertices;
            if (source == null || source.Length == 0) return 0;
            if (!m_Convex && m_AttachedArticulation != null)
            {
                if (!m_WarnedArticulation || (Compat.ArticulationPhysicsMeasured && !ReferenceEquals(m_WarnedArticulationMesh, mesh)))
                {
                    m_WarnedArticulation = true;
                    m_WarnedArticulationMesh = mesh;
                    Debug.LogError(ConcaveUnsupportedMessage(mesh,
                        "Concave Mesh Colliders are not supported when used with ArticulationBody GameObjects.\nEither make the Mesh Collider convex, or approximate its shape with a set of primitive Colliders."), this);
                }
                return 0;
            }
            if (!m_Convex && rigidbody != null && !rigidbody.m_IsKinematic)
            {
                if (!m_WarnedDynamic)
                {
                    m_WarnedDynamic = true;
                    Debug.LogError(ConcaveUnsupportedMessage(mesh,
                        "Concave Mesh Colliders are not supported when used with dynamic Rigidbody GameObjects.\nEither make the Mesh Collider convex, or make the Rigidbody kinematic."), this);
                }
                return 0;
            }
            bool localFrame = m_Convex && Compat.ConvexColliderFrameMeasured;
            Vector3 hullPosition = Vector3.zero;
            Quaternion hullRotation = Quaternion.identity;
            if (m_Convex)
            {
                // Convex colliders project scale onto the authored rotation, including
                // sheared hierarchies (physicsccdhinge, frames/4, Unity 6000.0.71f1).
                var rotation = m_ShapeRotation;
                var scale = new Vector3(
                    Vector3.Dot(rotation * Vector3.right, new Vector3(toBody.m00, toBody.m10, toBody.m20)),
                    Vector3.Dot(rotation * Vector3.up, new Vector3(toBody.m01, toBody.m11, toBody.m21)),
                    Vector3.Dot(rotation * Vector3.forward, new Vector3(toBody.m02, toBody.m12, toBody.m22)));
                if (localFrame)
                {
                    hullPosition = toBody.MultiplyPoint3x4(Vector3.zero);
                    hullRotation = rotation;
                    toBody = Matrix4x4.Scale(scale);
                }
                else toBody = Matrix4x4.TRS(toBody.MultiplyPoint3x4(Vector3.zero), rotation, scale);
            }
            var vertices = new Vector3[source.Length];
            for (int i = 0; i < source.Length; i++) vertices[i] = toBody.MultiplyPoint3x4(source[i]);
            if (m_Convex)
            {
                fixed (Vector3* points = vertices)
                    return B3.ua3_shape_hull(body, def, points, vertices.Length, hullPosition, hullRotation, localFrame ? 1 : 0);
            }
            var indices = new List<int>();
            for (int s = 0; s < mesh.subMeshCount; s++)
            {
                if (mesh.GetTopology(s) != MeshTopology.Triangles) continue;
                indices.AddRange(mesh.GetTriangles(s));
            }
            if (indices.Count < 3) return 0;
            var triangles = indices.ToArray();
            int triangleCount = triangles.Length / 3;
            if (triangleCount > MaxCookedTriangles)
            {
                Debug.LogError($"Unbound: the MeshCollider on '{name}' has {triangleCount} triangles; at most {MaxCookedTriangles} are cooked, so it has no collision.", this);
                return 0;
            }
            int flags = CookingFlags();
            if ((flags & 2) != 0)
            {
                // Without cleaning the cooking reads the indices as they are (Unity: "it's the user's
                // responsibility to provide valid data, otherwise the behaviour might be undefined");
                // one outside the vertices is reported instead of read (Unbound's choice).
                foreach (int index in triangles)
                {
                    if ((uint)index < (uint)vertices.Length) continue;
                    Debug.LogError($"Unbound: the MeshCollider on '{name}' has a triangle index {index} outside its {vertices.Length} vertices, with EnableMeshCleaning off; it has no collision.", this);
                    return 0;
                }
            }
            // Welding without cleaning: done here, as the native cooking welds only while it cleans.
            if ((flags & 2) != 0 && (flags & 4) == 0) (vertices, triangles) = Welded(vertices, triangles);
            fixed (Vector3* v = vertices)
            fixed (int* t = triangles)
                m_MeshData = B3.ua3_mesh_create(v, vertices.Length, t, triangleCount | (flags << 27));
            if (m_MeshData == IntPtr.Zero) return 0;
            return B3.ua3_shape_mesh(body, def, m_MeshData, Vector3.one);
        }

        string ConcaveUnsupportedMessage(Mesh mesh, string prefix)
        {
            string hierarchyPath = BakedAtlas.HierarchyPath(transform);
            string assetPath = EditorHooks.Current.GetAssetPath(mesh) ?? "";
            return $"{prefix} Scene hierarchy path \"{hierarchyPath}\", Mesh asset path \"{assetPath}\", Mesh name \"{mesh.name}\"";
        }

        /// <summary>Weld Colocated Vertices: vertices at one position become one; vertices no
        /// triangle uses are left out, as welding leaves them (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/cookingforcesvideo cooking.weldingOnly and cooking.noCleaning: the bounds
        /// leave out an unused vertex, the triangles keep their order).</summary>
        internal static (Vector3[] Vertices, int[] Triangles) Welded(Vector3[] vertices, int[] triangles)
        {
            var at = new Dictionary<Vector3, int>();
            var map = new int[vertices.Length];
            var kept = new List<Vector3>();
            var welded = new int[triangles.Length];
            for (int i = 0; i < triangles.Length; i++)
            {
                int index = triangles[i];
                if (map[index] == 0)
                {
                    var position = vertices[index];
                    if (!at.TryGetValue(position, out int n))
                    {
                        n = kept.Count;
                        kept.Add(position);
                        at[position] = n;
                    }
                    map[index] = n + 1;
                }
                welded[i] = map[index] - 1;
            }
            return (kept.ToArray(), welded);
        }

        internal override Bounds LocalBounds() => m_Mesh != null ? m_Mesh.bounds : new Bounds(Vector3.zero, Vector3.zero);

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            ReadColliderData(body, resolver);
            m_Convex = body.Bool("m_Convex");
            m_CookingOptions = (MeshColliderCookingOptions)body.Int("m_CookingOptions", 30);
            var mesh = body.Ref("m_Mesh");
            m_Mesh = mesh.IsNull ? null : resolver.Resolve(mesh, typeof(Mesh)) as Mesh;
            MissingReferences.RecordOrClear(this, "m_Mesh", mesh, m_Mesh);
        }

        internal override void WriteSerialized(UnityYamlWriter.Writer w)
        {
            WriteColliderData(w);
            w.Bool("m_Convex", m_Convex);
            w.Int("m_CookingOptions", (int)m_CookingOptions);
            w.Ref("m_Mesh", m_Mesh, missingOwner: this);
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var s = (MeshCollider)source;
            CopyColliderData(s);
            m_Mesh = s.m_Mesh;
            MissingReferences.CopyAll(s, this);
            m_Convex = s.m_Convex;
            m_CookingOptions = s.m_CookingOptions;
        }
    }
}
