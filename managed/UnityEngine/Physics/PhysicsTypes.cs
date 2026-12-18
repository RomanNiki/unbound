using System;
using System.Collections;
using System.Collections.Generic;
using Unbound.Runtime;

namespace UnityEngine
{
    /// <summary>Friction and bounciness of 3D colliders.</summary>
    [ClassId(134)]
    public partial class PhysicsMaterial : Object
    {
        float m_DynamicFriction = 0.6f;
        float m_StaticFriction = 0.6f;
        float m_Bounciness;
        PhysicsMaterialCombine m_FrictionCombine = PhysicsMaterialCombine.Average;
        PhysicsMaterialCombine m_BounceCombine = PhysicsMaterialCombine.Average;
        /// <summary>Bumped on every change, so colliders using the material update their shapes.</summary>
        internal int m_ChangeVersion;
        /// <summary>The collider that owns this copy, or zero for a shared material.</summary>
        internal int m_InstanceOwnerId;

        public PhysicsMaterial() : this(Compat.DefaultConstructorStateMeasured ? "DynamicMaterial" : "") { }

        public PhysicsMaterial(string name)
        {
            m_Name = name ?? "";
        }

        public float bounciness
        {
            get => m_Bounciness;
            set { if (PhysicsMaterialValues.Set3D(this, nameof(bounciness), value, 1f, ref m_Bounciness)) Edited(); }
        }

        public float dynamicFriction
        {
            get => m_DynamicFriction;
            set { if (PhysicsMaterialValues.Set3D(this, nameof(dynamicFriction), value, PhysicsMaterialValues.MaxFriction3D, ref m_DynamicFriction)) Edited(); }
        }

        public float staticFriction
        {
            get => m_StaticFriction;
            set { if (PhysicsMaterialValues.Set3D(this, nameof(staticFriction), value, PhysicsMaterialValues.MaxFriction3D, ref m_StaticFriction)) Edited(); }
        }

        public PhysicsMaterialCombine frictionCombine
        {
            get => m_FrictionCombine;
            set { m_FrictionCombine = value; Edited(); }
        }

        public PhysicsMaterialCombine bounceCombine
        {
            get => m_BounceCombine;
            set { m_BounceCombine = value; Edited(); }
        }

        /// <summary>A value set through the API: the bodies using the material take it, and an
        /// asset's edit is an Editor change saved by SaveAssets (matches the Unity 6000.0.71f1
        /// Editor, tests/projects/scenesave native-saves physic.dirty: bounciness set on a material
        /// read from its file; the other setters unmeasured, the same).</summary>
        void Edited()
        {
            m_ChangeVersion++;
            PhysicsWorld.NotifyMaterialChanged();
            if (IsPersistentAsset && Compat.ReadAssetSavesMeasured) EditorHooks.Current.SetDirty(this);
        }

        internal void CopyValues(PhysicsMaterial s)
        {
            m_DynamicFriction = s.m_DynamicFriction;
            m_StaticFriction = s.m_StaticFriction;
            m_Bounciness = s.m_Bounciness;
            m_FrictionCombine = s.m_FrictionCombine;
            m_BounceCombine = s.m_BounceCombine;
            m_ChangeVersion++;
            PhysicsWorld.NotifyMaterialChanged();
        }

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_DynamicFriction = body.Float("dynamicFriction", body.Float("m_DynamicFriction", 0.6f));
            m_StaticFriction = body.Float("staticFriction", body.Float("m_StaticFriction", 0.6f));
            m_Bounciness = body.Float("bounciness", body.Float("m_Bounciness", 0f));
            m_FrictionCombine = (PhysicsMaterialCombine)body.Int("frictionCombine", body.Int("m_FrictionCombine", 0));
            m_BounceCombine = (PhysicsMaterialCombine)body.Int("bounceCombine", body.Int("m_BounceCombine", 0));
            m_ChangeVersion++;
            PhysicsWorld.NotifyMaterialChanged();
        }

        internal Object CloneObject()
        {
            var copy = new PhysicsMaterial();
            copy.CopyValues(this);
            return copy;
        }
    }

    /// <summary>The result of a 3D ray or shape cast. It holds the hit collider's instance ID, not
    /// a reference, so it is unmanaged and can live in a NativeArray (RaycastCommand and the other
    /// cast commands write their results into one). Every collider-dependent property looks the
    /// collider up by that ID when read: the same Collider object while it lives, null once it is
    /// destroyed (Unbound's choice, unmeasured: the 6000.0 RaycastHit pages do not say what a hit
    /// on a since-destroyed collider reads).</summary>
    public partial struct RaycastHit
    {
        internal Vector3 m_Point;
        internal Vector3 m_Normal;
        internal uint m_FaceID;
        internal float m_Distance;
        internal Vector2 m_UV;
        internal int m_Collider;

        /// <summary>The live Collider with the hit's instance ID; null for no hit (ID 0) or a
        /// collider destroyed since.</summary>
        Collider HitCollider => m_Collider == 0 ? null : Object.FindObjectFromInstanceID(m_Collider) as Collider;

        public Collider collider => HitCollider;

        /// <summary>The ID the hit recorded, also once that collider is destroyed.</summary>
        public int colliderInstanceID => m_Collider;

        public Vector3 point
        {
            get => m_Point;
            set => m_Point = value;
        }

        public Vector3 normal
        {
            get => m_Normal;
            set => m_Normal = value;
        }

        public Vector3 barycentricCoordinate
        {
            get => new Vector3(1f - (m_UV.y + m_UV.x), m_UV.x, m_UV.y);
            // Unity stores the setter's first two components; the getter reconstructs the first weight.
            set => m_UV = new Vector2(value.x, value.y);
        }

        public float distance
        {
            get => m_Distance;
            set => m_Distance = value;
        }

        public int triangleIndex => unchecked((int)m_FaceID);

        public Vector2 textureCoord => TextureCoordinate(0);
        public Vector2 textureCoord2 => TextureCoordinate(1);

        [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] [global::System.@ObsoleteAttribute("Use textureCoord2 instead. (UnityUpgradable) -> textureCoord2")]
        public Vector2 textureCoord1 => textureCoord2;

        Vector2 TextureCoordinate(int channel)
        {
            if (!(HitCollider is MeshCollider meshCollider) || meshCollider == null || meshCollider.convex) return Vector2.zero;
            var mesh = meshCollider.sharedMesh;
            if (mesh == null || m_FaceID == uint.MaxValue) return Vector2.zero;
            mesh.EnsureModelLoaded();
            var uv = mesh.m_UVs[channel];
            if (channel == 1 && (uv == null || uv.Length == 0) && mesh.m_UVs[0] != null && mesh.m_UVs[0].Length > 0)
            {
                Debug.LogWarning($"Mesh \"{mesh.name}\" does not have a 2nd Texture coordinate channel. Defaulting to channel 1");
                uv = mesh.m_UVs[0];
            }
            if (uv == null || uv.Length == 0)
            {
                Debug.LogError($"Reading UV coordinates of mesh \"{mesh.name}\" failed. Texture coordinate channel \"{channel}\" not found.");
                return Vector2.zero;
            }
            uint triangle = m_FaceID;
            foreach (var sub in mesh.m_SubMeshes)
            {
                if (sub.Topology != MeshTopology.Triangles) continue;
                uint count = (uint)(sub.Indices.Length / 3);
                if (triangle >= count) { triangle -= count; continue; }
                int index = (int)triangle * 3;
                int a = sub.Indices[index] + sub.BaseVertex, b = sub.Indices[index + 1] + sub.BaseVertex, c = sub.Indices[index + 2] + sub.BaseVertex;
                if ((uint)a >= (uint)uv.Length || (uint)b >= (uint)uv.Length || (uint)c >= (uint)uv.Length) return Vector2.zero;
                var value = uv[a] * (1f - m_UV.x - m_UV.y) + uv[b] * m_UV.x + uv[c] * m_UV.y;
                return new Vector2(value.x, value.y);
            }
            return Vector2.zero;
        }

        public Vector2 lightmapCoord
        {
            get
            {
                var uv = TextureCoordinate(1);
                // The Editor applies the renderer's transform even with no baked lightmap index.
                // Its default hit throws when it attempts the collider's component lookup.
                var c = HitCollider;
                if (c == null) throw new NullReferenceException();
                var renderer = c.GetComponent<Renderer>();
                if (renderer == null) return uv;
                var st = renderer.lightmapScaleOffset;
                return new Vector2(uv.x * st.x + st.z, uv.y * st.y + st.w);
            }
        }

        public Transform transform
        {
            get
            {
                var c = HitCollider;
                if (c == null) return null;
                var rb = c.attachedRigidbody;
                return rb != null ? rb.transform : c.transform;
            }
        }

        public ArticulationBody articulationBody
        {
            get
            {
                var c = HitCollider;
                return c != null ? c.attachedArticulationBody : null;
            }
        }

        public Rigidbody rigidbody
        {
            get
            {
                var c = HitCollider;
                return c != null ? c.attachedRigidbody : null;
            }
        }

    }

    /// <summary>A contact point of a collision, seen from one of the colliders: the normal points
    /// from the other collider towards it.</summary>
    public partial struct ContactPoint
    {
        internal Vector3 m_Point;
        internal Vector3 m_Normal;
        internal Vector3 m_Impulse;
        internal int m_ThisColliderInstanceID;
        internal int m_OtherColliderInstanceID;
        internal float m_Separation;

        internal ContactPoint(Vector3 point, Vector3 normal, Vector3 impulse, float separation, int thisInstanceID, int otherInstenceID)
        {
            m_Point = point;
            m_Normal = normal;
            m_Impulse = impulse;
            m_Separation = separation;
            m_ThisColliderInstanceID = thisInstanceID;
            m_OtherColliderInstanceID = otherInstenceID;
        }

        public Vector3 point => m_Point;

        public Vector3 normal => m_Normal;

        public Vector3 impulse => m_Impulse;

        public Collider thisCollider => ObjectRegistry.FindById(m_ThisColliderInstanceID) as Collider;

        public Collider otherCollider => ObjectRegistry.FindById(m_OtherColliderInstanceID) as Collider;

        public float separation => m_Separation;
    }

    /// <summary>What OnCollisionEnter/Stay/Exit get: the other collider and the contact points.</summary>
    public partial class Collision
    {
        internal Collider m_Collider;
        internal Component m_Body;
        internal Collider m_Self;
        internal Vector3 m_RelativeVelocity;
        internal Vector3 m_Impulse;
        internal ContactPoint[] m_Contacts = Array.Empty<ContactPoint>();
        internal int m_ContactCount;

        public Collision() { }

        internal void CopyFrom(Collision source, bool copyContacts = false)
        {
            m_Collider = source.m_Collider;
            m_Body = source.m_Body;
            m_Self = source.m_Self;
            m_RelativeVelocity = source.m_RelativeVelocity;
            m_Impulse = source.m_Impulse;
            if (copyContacts)
            {
                if (m_Contacts.Length < source.m_ContactCount)
                    m_Contacts = new ContactPoint[Math.Max(4, source.m_ContactCount * 2)];
                Array.Copy(source.m_Contacts, m_Contacts, source.m_ContactCount);
            }
            else m_Contacts = source.m_Contacts;
            m_ContactCount = source.m_ContactCount;
        }

        public Vector3 impulse => m_Impulse;

        public Vector3 relativeVelocity => m_RelativeVelocity;

        public Rigidbody rigidbody => m_Body as Rigidbody;

        public ArticulationBody articulationBody => m_Body as ArticulationBody;


        public Component body => m_Body;

        public Collider collider => m_Collider;

        public Transform transform => rigidbody != null ? rigidbody.transform : (Compat.PhysicsCallbackPayloadsMeasured || m_Collider != null) ? m_Collider.transform : null;

        public GameObject gameObject => m_Body != null ? m_Body.gameObject : (Compat.PhysicsCallbackPayloadsMeasured || m_Collider != null) ? m_Collider.gameObject : null;

        public int contactCount => m_ContactCount;

        /// <summary>A new array on every call, as in Unity.</summary>
        public ContactPoint[] contacts
        {
            get
            {
                var copy = new ContactPoint[m_ContactCount];
                Array.Copy(m_Contacts, copy, m_ContactCount);
                return copy;
            }
        }

        public ContactPoint GetContact(int index)
        {
            if (index < 0 || index >= m_ContactCount)
                throw new ArgumentOutOfRangeException(nameof(index), $"Cannot get contact at index {index}. There are {m_ContactCount} contact(s).");
            return m_Contacts[index];
        }

        public int GetContacts(ContactPoint[] contacts)
        {
            if (contacts == null) throw new NullReferenceException("Cannot get contacts as the provided array is NULL.");
            int n = Math.Min(contacts.Length, m_ContactCount);
            Array.Copy(m_Contacts, contacts, n);
            return n;
        }

        public int GetContacts(List<ContactPoint> contacts)
        {
            if (contacts == null) throw new NullReferenceException("Cannot get contacts as the provided list is NULL.");
            contacts.Clear();
            for (int i = 0; i < m_ContactCount; i++) contacts.Add(m_Contacts[i]);
            return m_ContactCount;
        }

        [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] [global::System.@ObsoleteAttribute("Do not use Collision.GetEnumerator(), enumerate using non-allocating array returned by Collision.GetContacts() or enumerate using Collision.GetContact(index) instead.", false)]
        public virtual IEnumerator GetEnumerator() => contacts.GetEnumerator();

        [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] [global::System.@ObsoleteAttribute("Use Collision.relativeVelocity instead. (UnityUpgradable) -> relativeVelocity", false)]
        public Vector3 impactForceSum => m_RelativeVelocity;

        [global::System.@ObsoleteAttribute("Will always return zero.", true)] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] [Unbound.EditorFaithful("obsolete: Unity always returns zero")]
        public Vector3 frictionForceSum => Vector3.zero;

        [global::System.@ObsoleteAttribute("Please use Collision.rigidbody, Collision.transform or Collision.collider instead", false)] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)]
        public Component other => m_Body != null ? m_Body : m_Collider;
    }
}
