using System;
using System.Collections.Generic;
using Unbound.Runtime;

namespace UnityEngine
{
    /// <summary>A force field for the external forces module: particles inside its shape (between
    /// the start and end range) are pushed along its direction and pulled to its center.</summary>
    [ClassId(330)]
    [RequireComponent(typeof(Transform))]
    public partial class ParticleSystemForceField : Behaviour
    {
        static readonly List<ParticleSystemForceField> s_All = new List<ParticleSystemForceField>();

        public ParticleSystemForceField() { if (Unbound.Runtime.Compat.DefaultConstructorStateMeasured) length = 1f; }

        public ParticleSystemForceFieldShape shape { get; set; }
        public float startRange { get; set; }
        public float endRange { get; set; } = 1f;
        public float length { get; set; }
        public float gravityFocus { get; set; }
        public Vector2 rotationRandomness { get; set; }
        public bool multiplyDragByParticleSize { get; set; } = true;
        public bool multiplyDragByParticleVelocity { get; set; } = true;
        // Stored like particle module properties (one scalar per curve, see ParticleSystem.ModuleCurve);
        // a new field's gravity and vector-field speed are 1, the rest 0 (6000.0.71f1, particlecurves).
        internal ParticleSystem.ModuleCurve m_DirectionX, m_DirectionY, m_DirectionZ, m_RotationSpeed,
            m_RotationAttraction, m_Drag, m_VectorFieldAttraction;
        internal ParticleSystem.ModuleCurve m_Gravity = ParticleSystem.ModuleCurve.Constant(1f);
        internal ParticleSystem.ModuleCurve m_VectorFieldSpeed = ParticleSystem.ModuleCurve.Constant(1f);
        public ParticleSystem.MinMaxCurve directionX { get => m_DirectionX.Get(); set => m_DirectionX.Set(value); }
        public ParticleSystem.MinMaxCurve directionY { get => m_DirectionY.Get(); set => m_DirectionY.Set(value); }
        public ParticleSystem.MinMaxCurve directionZ { get => m_DirectionZ.Get(); set => m_DirectionZ.Set(value); }
        public ParticleSystem.MinMaxCurve gravity { get => m_Gravity.Get(); set => m_Gravity.Set(value); }
        public ParticleSystem.MinMaxCurve rotationSpeed { get => m_RotationSpeed.Get(); set => m_RotationSpeed.Set(value); }
        public ParticleSystem.MinMaxCurve rotationAttraction { get => m_RotationAttraction.Get(); set => m_RotationAttraction.Set(value); }
        public ParticleSystem.MinMaxCurve drag { get => m_Drag.Get(); set => m_Drag.Set(value); }
        public ParticleSystem.MinMaxCurve vectorFieldSpeed { get => m_VectorFieldSpeed.Get(); set => m_VectorFieldSpeed.Set(value); }
        public ParticleSystem.MinMaxCurve vectorFieldAttraction { get => m_VectorFieldAttraction.Get(); set => m_VectorFieldAttraction.Set(value); }
        public Texture3D vectorField { get; set; }

        Texture3D m_TexelSource;
        uint m_TexelVersion;
        bool m_TexelsRead;
        Color[] m_Texels;

        /// <summary>The vector field's texels (x fastest, then y, then z), read again only when the
        /// texture is another or has been applied since; null (reported) for one that cannot be read.</summary>
        internal Color[] VectorFieldTexels(Texture3D texture, out int width, out int height, out int depth)
        {
            width = texture.width; height = texture.height; depth = texture.depth;
            if (!ReferenceEquals(texture, m_TexelSource) || texture.updateCount != m_TexelVersion || !m_TexelsRead)
            {
                m_TexelsRead = true;
                m_TexelSource = texture;
                m_TexelVersion = texture.updateCount;
                try { m_Texels = texture.GetPixels(0); }
                catch (Exception e)
                {
                    m_Texels = null;
                    Debug.LogWarning($"Unbound: the force field '{name}' cannot read its vector field '{texture.name}' ({e.Message}); it does not act.");
                }
                if (m_Texels != null && m_Texels.Length < width * height * depth) m_Texels = null;
            }
            return m_Texels;
        }

        /// <summary>Whether a point in the field's local space is inside its shape.</summary>
        internal bool Contains(Vector3 local)
        {
            float start = Mathf.Max(0f, startRange), end = Mathf.Max(start, endRange);
            switch (shape)
            {
                case ParticleSystemForceFieldShape.Hemisphere:
                    if (local.y < 0f) return false;
                    goto default;
                case ParticleSystemForceFieldShape.Cylinder:
                {
                    float radial = new Vector2(local.x, local.z).magnitude;
                    return Mathf.Abs(local.y) <= length * 0.5f && radial >= start && radial <= end;
                }
                case ParticleSystemForceFieldShape.Box:
                {
                    float extent = Mathf.Max(Mathf.Abs(local.x), Mathf.Max(Mathf.Abs(local.y), Mathf.Abs(local.z)));
                    return extent >= start && extent <= end;
                }
                default:
                {
                    float d = local.magnitude;
                    return d >= start && d <= end;
                }
            }
        }

        // Rotation curves sample distance through the active range, independent of particle age.
        internal float RotationCurveTime(Vector3 local)
        {
            float distance;
            switch (shape)
            {
                case ParticleSystemForceFieldShape.Cylinder:
                    distance = new Vector2(local.x, local.z).magnitude;
                    break;
                case ParticleSystemForceFieldShape.Box:
                    distance = Mathf.Max(Mathf.Abs(local.x), Mathf.Max(Mathf.Abs(local.y), Mathf.Abs(local.z)));
                    break;
                default: distance = local.magnitude; break;
            }
            return Mathf.InverseLerp(startRange, endRange, distance);
        }

        public static ParticleSystemForceField[] FindAll() => s_All.ToArray();

        internal override void OnEngineEnable()
        {
            if (!s_All.Contains(this)) s_All.Add(this);
        }

        internal override void OnEngineDisable() => s_All.Remove(this);

        // Serialized range clamping for consistency on load (matches Unity 6000.0.71f1,
        // tests/projects/particleforcefieldscene yaml/outofrange_*); runtime setters stay unclamped.
        static ParticleSystem.ModuleCurve ClampCurve(ParticleSystem.ModuleCurve curve, float min, float max)
        {
            curve.scalar = Mathf.Clamp(curve.scalar, min, max);
            curve.minScalar = Mathf.Clamp(curve.minScalar, min, max);
            return curve;
        }

        static ParticleSystem.ModuleCurve ClampCurveMin(ParticleSystem.ModuleCurve curve, float min)
        {
            curve.scalar = Mathf.Max(min, curve.scalar);
            curve.minScalar = Mathf.Max(min, curve.minScalar);
            return curve;
        }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            if (body.Get("m_Parameters") is not YNode p) return;
            shape = (ParticleSystemForceFieldShape)p.Int("m_Shape");
            endRange = Mathf.Max(0f, p.Float("m_EndRange", 1f));
            startRange = Mathf.Clamp(p.Float("m_StartRange"), 0f, endRange);
            length = Mathf.Max(0f, p.Float("m_Length", length));
            gravityFocus = Mathf.Clamp01(p.Float("m_GravityFocus"));
            var randomness = p.Vector2("m_RotationRandomness");
            rotationRandomness = new Vector2(Mathf.Clamp01(randomness.x), Mathf.Clamp01(randomness.y));
            m_DirectionX = ParticleSystem.Curve(p, "m_DirectionCurveX", m_DirectionX, 0f);
            m_DirectionY = ParticleSystem.Curve(p, "m_DirectionCurveY", m_DirectionY, 0f);
            m_DirectionZ = ParticleSystem.Curve(p, "m_DirectionCurveZ", m_DirectionZ, 0f);
            m_Gravity = ParticleSystem.Curve(p, "m_GravityCurve", m_Gravity, 1f);
            m_RotationSpeed = ParticleSystem.Curve(p, "m_RotationSpeedCurve", m_RotationSpeed, 0f);
            m_RotationAttraction = ClampCurve(ParticleSystem.Curve(p, "m_RotationAttractionCurve", m_RotationAttraction, 0f), 0f, 1f);
            m_Drag = ClampCurveMin(ParticleSystem.Curve(p, "m_DragCurve", m_Drag, 0f), 0f);
            var vfRef = p.Ref("m_VectorField");
            vectorField = resolver != null && !vfRef.IsNull ? resolver.Resolve(vfRef, typeof(Texture3D)) as Texture3D : null;
            m_VectorFieldSpeed = ParticleSystem.Curve(p, "m_VectorFieldSpeedCurve", m_VectorFieldSpeed, 1f);
            m_VectorFieldAttraction = ClampCurve(ParticleSystem.Curve(p, "m_VectorFieldAttractionCurve", m_VectorFieldAttraction, 0f), 0f, 1f);
            multiplyDragByParticleSize = p.Bool("m_MultiplyDragByParticleSize", true);
            multiplyDragByParticleVelocity = p.Bool("m_MultiplyDragByParticleVelocity", true);
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var s = (ParticleSystemForceField)source;
            m_Enabled = s.m_Enabled;
            shape = s.shape;
            startRange = s.startRange;
            endRange = s.endRange;
            length = s.length;
            gravityFocus = s.gravityFocus;
            rotationRandomness = s.rotationRandomness;
            multiplyDragByParticleSize = s.multiplyDragByParticleSize;
            multiplyDragByParticleVelocity = s.multiplyDragByParticleVelocity;
            m_DirectionX = s.m_DirectionX;
            m_DirectionY = s.m_DirectionY;
            m_DirectionZ = s.m_DirectionZ;
            m_Gravity = s.m_Gravity;
            m_RotationSpeed = s.m_RotationSpeed;
            m_RotationAttraction = s.m_RotationAttraction;
            m_Drag = s.m_Drag;
            m_VectorFieldSpeed = s.m_VectorFieldSpeed;
            m_VectorFieldAttraction = s.m_VectorFieldAttraction;
            vectorField = s.vectorField == null ? null : (remap?.Invoke(s.vectorField) as Texture3D) ?? s.vectorField;
            m_TexelSource = null;
            m_TexelVersion = 0;
            m_TexelsRead = false;
            m_Texels = null;
        }
    }
}
