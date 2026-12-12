using System;
using System.Collections.Generic;
using Unbound.Runtime;

namespace UnityEngine
{
    /// <summary>Friction and bounciness of 2D colliders (Box2D fixture properties).</summary>
    [ClassId(62)]
    public sealed partial class PhysicsMaterial2D : Object
    {
        float m_Friction = 0.4f;
        float m_Bounciness;
        PhysicsMaterialCombine2D m_FrictionCombine = PhysicsMaterialCombine2D.Mean;
        PhysicsMaterialCombine2D m_BounceCombine = PhysicsMaterialCombine2D.Maximum;

        public PhysicsMaterial2D() { }

        public PhysicsMaterial2D(string name)
        {
            m_Name = name ?? "";
        }

        public float bounciness
        {
            get => m_Bounciness;
            set => PhysicsMaterialValues.Set2D(this, nameof(bounciness), value, ref m_Bounciness);
        }

        public float friction
        {
            get => m_Friction;
            set => PhysicsMaterialValues.Set2D(this, nameof(friction), value, ref m_Friction);
        }

        public PhysicsMaterialCombine2D frictionCombine
        {
            get => m_FrictionCombine;
            set => m_FrictionCombine = value;
        }

        public PhysicsMaterialCombine2D bounceCombine
        {
            get => m_BounceCombine;
            set => m_BounceCombine = value;
        }

        /// <summary>Combines two values as two materials ask: the mode with the higher value wins
        /// (Average &lt; Mean &lt; Multiply &lt; Minimum &lt; Maximum).</summary>
        public static float GetCombinedValues(float valueA, float valueB, PhysicsMaterialCombine2D materialCombineA, PhysicsMaterialCombine2D materialCombineB)
        {
            var mode = (PhysicsMaterialCombine2D)Math.Max((int)materialCombineA, (int)materialCombineB);
            switch (mode)
            {
                case PhysicsMaterialCombine2D.Average: return (valueA + valueB) * 0.5f;
                case PhysicsMaterialCombine2D.Mean: return Mathf.Sqrt(valueA * valueB);
                case PhysicsMaterialCombine2D.Multiply: return valueA * valueB;
                case PhysicsMaterialCombine2D.Minimum: return Mathf.Min(valueA, valueB);
                default: return Mathf.Max(valueA, valueB);
            }
        }

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_Friction = body.Float("friction", body.Float("m_Friction", 0.4f));
            m_Bounciness = body.Float("bounciness", body.Float("m_Bounciness", 0f));
            m_FrictionCombine = (PhysicsMaterialCombine2D)body.Int("frictionCombine", body.Int("m_FrictionCombine", (int)PhysicsMaterialCombine2D.Mean));
            m_BounceCombine = (PhysicsMaterialCombine2D)body.Int("bounceCombine", body.Int("m_BounceCombine", (int)PhysicsMaterialCombine2D.Maximum));
        }

        internal Object CloneObject() => new PhysicsMaterial2D
        {
            m_Friction = m_Friction,
            m_Bounciness = m_Bounciness,
            m_FrictionCombine = m_FrictionCombine,
            m_BounceCombine = m_BounceCombine,
        };
    }

    /// <summary>The result of a 2D ray or shape cast.</summary>
    public partial struct RaycastHit2D
    {
        Vector2 m_Centroid;
        Vector2 m_Point;
        Vector2 m_Normal;
        float m_Distance;
        float m_Fraction;
        Collider2D m_Collider;

        internal RaycastHit2D(Collider2D collider, Vector2 point, Vector2 normal, float distance, float fraction, Vector2 centroid)
        {
            m_Collider = collider;
            m_Point = point;
            m_Normal = normal;
            m_Distance = distance;
            m_Fraction = fraction;
            m_Centroid = centroid;
        }

        public Vector2 centroid { get => m_Centroid; set => m_Centroid = value; }
        public Vector2 point { get => m_Point; set => m_Point = value; }
        public Vector2 normal { get => m_Normal; set => m_Normal = value; }
        public float distance { get => m_Distance; set => m_Distance = value; }
        public float fraction { get => m_Fraction; set => m_Fraction = value; }
        public Collider2D collider => m_Collider;
        public Rigidbody2D rigidbody => collider != null ? collider.attachedRigidbody : null;

        public Transform transform
        {
            get
            {
                var body = rigidbody;
                if (body != null) return body.transform;
                return collider != null ? collider.transform : null;
            }
        }

        public static implicit operator bool(RaycastHit2D hit) => hit.collider != null;

        public int CompareTo(RaycastHit2D other)
        {
            if (collider == null) return 1;
            if (other.collider == null) return -1;
            return fraction.CompareTo(other.fraction);
        }
    }

    /// <summary>A contact point between two 2D colliders, seen from <see cref="otherCollider"/>.</summary>
    public partial struct ContactPoint2D
    {
        Vector2 m_Point;
        Vector2 m_Normal;
        Vector2 m_RelativeVelocity;
        float m_Friction;
        float m_Bounciness;
        float m_Separation;
        float m_NormalImpulse;
        float m_TangentImpulse;
        Collider2D m_Collider;
        Collider2D m_OtherCollider;
        Rigidbody2D m_Rigidbody;
        Rigidbody2D m_OtherRigidbody;
        int m_Enabled;

        internal ContactPoint2D(Vector2 point, Vector2 normal, Vector2 relativeVelocity, float friction, float bounciness, float separation,
            float normalImpulse, float tangentImpulse, Collider2D collider, Collider2D otherCollider, bool enabled)
        {
            m_Point = point;
            m_Normal = normal;
            m_RelativeVelocity = relativeVelocity;
            m_Friction = friction;
            m_Bounciness = bounciness;
            m_Separation = separation;
            m_NormalImpulse = normalImpulse;
            m_TangentImpulse = tangentImpulse;
            m_Collider = collider;
            m_OtherCollider = otherCollider;
            m_Rigidbody = collider != null ? collider.m_AttachedBody : null;
            m_OtherRigidbody = otherCollider != null ? otherCollider.m_AttachedBody : null;
            m_Enabled = enabled ? 1 : 0;
        }

        public Vector2 point => m_Point;
        public Vector2 normal => m_Normal;
        public float separation => m_Separation;
        public float normalImpulse => m_NormalImpulse;
        public float tangentImpulse => m_TangentImpulse;
        public Vector2 relativeVelocity => m_RelativeVelocity;
        public float friction => m_Friction;
        public float bounciness => m_Bounciness;
        public Collider2D collider => m_Collider;
        public Collider2D otherCollider => m_OtherCollider;
        public Rigidbody2D rigidbody => m_Rigidbody;
        public Rigidbody2D otherRigidbody => m_OtherRigidbody;
        public bool enabled => m_Enabled != 0;
    }

    /// <summary>The details a collision message passes: <see cref="collider"/> is the other object's
    /// collider, <see cref="otherCollider"/> the receiving object's.</summary>
    public partial class Collision2D
    {
        internal Collider2D m_CollisionCollider;
        internal Collider2D m_CollisionOtherCollider;
        internal Rigidbody2D m_CollisionRigidbody;
        internal Rigidbody2D m_CollisionOtherRigidbody;
        internal Vector2 m_CollisionRelativeVelocity;
        internal bool m_CollisionEnabled = !Unbound.Runtime.Compat.Physics2DSimulationMeasured;
        internal ContactPoint2D[] m_CollisionContacts = Unbound.Runtime.Compat.Physics2DSimulationMeasured ? null : Array.Empty<ContactPoint2D>();
        ContactPoint2D[] m_CollisionContactCache;
        ContactPoint2D[] ReadableContacts => Unbound.Runtime.Compat.Physics2DSimulationMeasured && m_CollisionContactCache != null
            ? m_CollisionContactCache : m_CollisionContacts;
        internal int m_CollisionContactCount;

        public Collision2D() { }

        public Collider2D collider => m_CollisionCollider;
        public Collider2D otherCollider => m_CollisionOtherCollider;
        public Rigidbody2D rigidbody => m_CollisionRigidbody;
        public Rigidbody2D otherRigidbody => m_CollisionOtherRigidbody;
        public Transform transform => rigidbody != null ? rigidbody.transform : collider.transform;
        public GameObject gameObject => rigidbody != null ? rigidbody.gameObject : collider.gameObject;
        public Vector2 relativeVelocity => m_CollisionRelativeVelocity;
        public bool enabled => m_CollisionEnabled;
        public int contactCount => m_CollisionContactCount;

        public ContactPoint2D[] contacts
        {
            get
            {
                bool cached = Unbound.Runtime.Compat.Physics2DSimulationMeasured;
                if (cached && m_CollisionContactCache != null) return m_CollisionContactCache;
                var copy = new ContactPoint2D[m_CollisionContactCount];
                // Retain the allocation even if an uninitialized source makes the copy throw.
                if (cached) m_CollisionContactCache = copy;
                Array.Copy(m_CollisionContacts, copy, m_CollisionContactCount);
                return copy;
            }
        }

        public ContactPoint2D GetContact(int index)
        {
            if (index < 0 || index >= m_CollisionContactCount)
                throw new ArgumentOutOfRangeException($"Cannot get contact at index {index}. There are {m_CollisionContactCount} contact(s).");
            return ReadableContacts[index];
        }

        public int GetContacts(ContactPoint2D[] contacts)
        {
            if (contacts == null) throw new NullReferenceException("Cannot get contacts as the provided array is NULL.");
            int count = Math.Min(m_CollisionContactCount, contacts.Length);
            Array.Copy(ReadableContacts, contacts, count);
            return count;
        }

        public int GetContacts(List<ContactPoint2D> contacts)
        {
            if (contacts == null) throw new NullReferenceException("Cannot get contacts as the provided list is NULL.");
            contacts.Clear();
            for (int i = 0; i < m_CollisionContactCount; i++) contacts.Add(ReadableContacts[i]);
            return m_CollisionContactCount;
        }
    }

    /// <summary>The minimum separation (negative: penetration) of two colliders.</summary>
    public partial struct ColliderDistance2D
    {
        Vector2 m_PointA;
        Vector2 m_PointB;
        Vector2 m_Normal;
        float m_Distance;
        int m_IsValid;

        internal ColliderDistance2D(Vector2 pointA, Vector2 pointB, Vector2 normal, float distance)
        {
            m_PointA = pointA;
            m_PointB = pointB;
            m_Normal = normal;
            m_Distance = distance;
            m_IsValid = 1;
        }

        public Vector2 pointA { get => m_PointA; set => m_PointA = value; }
        public Vector2 pointB { get => m_PointB; set => m_PointB = value; }
        /// <summary>Points from pointB to pointA.</summary>
        public Vector2 normal => m_Normal;
        public float distance { get => m_Distance; set => m_Distance = value; }
        public bool isOverlapped => m_Distance < 0f;
        public bool isValid { get => m_IsValid != 0; set => m_IsValid = value ? 1 : 0; }
    }

    /// <summary>Which contacts and query results to keep.</summary>
    [Serializable]
    public partial struct ContactFilter2D
    {
        public bool useTriggers;
        public bool useLayerMask;
        public bool useDepth;
        public bool useOutsideDepth;
        public bool useNormalAngle;
        public bool useOutsideNormalAngle;
        public LayerMask layerMask;
        public float minDepth;
        public float maxDepth;
        public float minNormalAngle;
        public float maxNormalAngle;

        public const float NormalAngleUpperLimit = 359.9999f;

        public bool isFiltering => !useTriggers || useLayerMask || useDepth || useNormalAngle;

        public ContactFilter2D NoFilter()
        {
            useTriggers = true;
            useLayerMask = false;
            layerMask = -1;
            useDepth = false;
            useOutsideDepth = false;
            minDepth = float.NegativeInfinity;
            maxDepth = float.PositiveInfinity;
            useNormalAngle = false;
            useOutsideNormalAngle = false;
            minNormalAngle = 0f;
            maxNormalAngle = NormalAngleUpperLimit;
            return this;
        }

        public void ClearLayerMask() => useLayerMask = false;

        public void SetLayerMask(LayerMask layerMask)
        {
            this.layerMask = layerMask;
            useLayerMask = true;
        }

        public void ClearDepth() => useDepth = false;

        public void SetDepth(float minDepth, float maxDepth)
        {
            this.minDepth = float.IsNaN(minDepth) ? float.NegativeInfinity : minDepth;
            this.maxDepth = float.IsNaN(maxDepth) ? float.PositiveInfinity : maxDepth;
            useDepth = true;
            if (this.minDepth > this.maxDepth) (this.minDepth, this.maxDepth) = (this.maxDepth, this.minDepth);
        }

        public void ClearNormalAngle() => useNormalAngle = false;

        public void SetNormalAngle(float minNormalAngle, float maxNormalAngle)
        {
            this.minNormalAngle = float.IsNaN(minNormalAngle) ? 0f : Mathf.Clamp(minNormalAngle, -NormalAngleUpperLimit, NormalAngleUpperLimit);
            this.maxNormalAngle = float.IsNaN(maxNormalAngle) ? NormalAngleUpperLimit : Mathf.Clamp(maxNormalAngle, -NormalAngleUpperLimit, NormalAngleUpperLimit);
            useNormalAngle = true;
            if (this.minNormalAngle > this.maxNormalAngle) (this.minNormalAngle, this.maxNormalAngle) = (this.maxNormalAngle, this.minNormalAngle);
        }

        public bool IsFilteringTrigger(Collider2D collider) => !useTriggers && collider != null && collider.isTrigger;

        public bool IsFilteringLayerMask(GameObject obj) => useLayerMask && obj != null && (layerMask.value & (1 << obj.layer)) == 0;

        public bool IsFilteringDepth(GameObject obj)
        {
            if (!useDepth || obj == null) return false;
            float min = minDepth, max = maxDepth;
            if (min > max) (min, max) = (max, min);
            float z = obj.transform.position.z;
            bool outside = z < min || z > max;
            return useOutsideDepth ? !outside : outside;
        }

        public bool IsFilteringNormalAngle(Vector2 normal) => IsFilteringNormalAngle(Mathf.Atan2(normal.y, normal.x) * Mathf.Rad2Deg);

        public bool IsFilteringNormalAngle(float angle)
        {
            if (!useNormalAngle) return false;
            float min = Mathf.Clamp(minNormalAngle, -NormalAngleUpperLimit, NormalAngleUpperLimit);
            float max = Mathf.Clamp(maxNormalAngle, -NormalAngleUpperLimit, NormalAngleUpperLimit);
            if (min > max) (min, max) = (max, min);
            // The angle, wrapped into [min, min + 360).
            float a = angle - min;
            a -= Mathf.Floor(a / 360f) * 360f;
            bool inside = a <= max - min;
            return useOutsideNormalAngle ? inside : !inside;
        }

        /// <summary>The filter of the legacy query overloads (layer mask and depth range).</summary>
        internal static ContactFilter2D CreateLegacyFilter(int layerMask, float minDepth, float maxDepth)
        {
            var filter = new ContactFilter2D().NoFilter();
            filter.useTriggers = Physics2D.queriesHitTriggers;
            filter.SetLayerMask(layerMask);
            if (!(float.IsNegativeInfinity(minDepth) && float.IsPositiveInfinity(maxDepth)))
                filter.SetDepth(minDepth, maxDepth);
            return filter;
        }

        /// <summary>True when a collider (and its hit normal) passes the filter.</summary>
        internal bool Accepts(Collider2D collider)
        {
            if (IsFilteringTrigger(collider)) return false;
            var go = collider.m_GameObject;
            return !IsFilteringLayerMask(go) && !IsFilteringDepth(go);
        }
    }
}
