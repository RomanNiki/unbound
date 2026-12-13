using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Unbound.Runtime
{
    /// <summary>
    /// A scriptable pipeline's light culling and per-light shadow casters, as the Editor gives them
    /// (measured, tests/projects/droppedparams shadow.*).
    /// <list type="bullet">
    /// <item>A point light is visible when its range sphere touches the camera's frustum, a spot
    /// light when its cone does (a spot whose sphere reaches into the view but whose cone points
    /// away is not visible); directional lights always are.</item>
    /// <item>A light's shadow casters are the renderers the camera's mask lets through that cast
    /// shadows (ShadowsOnly too), are on a layer of the light's culling mask, touch the light's
    /// volume (a point light's sphere, a spot light's cone) and can shade what the camera sees
    /// within the shadow distance: they lie in that frustum swept toward the light (along its
    /// direction for a directional light, toward its position for a local one).</item>
    /// <item>A light without shadows, or a local light whose volume does not reach the shadow
    /// distance's frustum, has none. The bounds are the union of the casters' world bounds.</item>
    /// </list>
    /// A spot's cone is taken as the square pyramid of its shadow projection.
    /// </summary>
    internal static class ShadowCasterCulling
    {
        /// <summary>Retains the culling's split planes until its shadow lists have drawn.
        /// The supplied native arrays may be disposed after the culling call.</summary>
        internal static void StoreSplits(CullingData data, ShadowCastersCullingInfos infos)
        {
            if (data == null) return;
            data.ShadowSplits.Clear();
            data.ShadowLights.Clear();
            if (!infos.perLightInfos.IsCreated || !infos.splitBuffer.IsCreated) return;
            for (int i = 0; i < infos.splitBuffer.Length; i++) data.ShadowSplits.Add(infos.splitBuffer[i]);
            for (int i = 0; i < infos.perLightInfos.Length; i++) data.ShadowLights.Add(infos.perLightInfos[i]);
        }

        /// <summary>Effective per-layer shadow cull distance for <paramref name="light"/> and
        /// <paramref name="cameraDistances"/> (measured on Unity 6000.0.71f1,
        /// tests/projects/lightlayershadowcull): 0 means no per-layer limit; directional lights
        /// combine <see cref="Camera.layerCullDistances"/> and <see cref="Light.layerShadowCullDistances"/>
        /// by taking the smaller of any nonzero entries, while spot and point lights use only the
        /// camera's distances.</summary>
        internal static float EffectiveLayerDistance(ReadOnlySpan<float> cameraDistances, Light light, int layer)
        {
            if ((uint)layer >= 32u) return 0f;
            float camD = layer < cameraDistances.Length ? cameraDistances[layer] : 0f;
            float lightD = light != null && light.type == LightType.Directional && light.m_LayerShadowCullDistances != null
                ? light.m_LayerShadowCullDistances[layer]
                : 0f;
            if (camD == 0f) return lightD;
            if (lightD == 0f) return camD;
            return camD < lightD ? camD : lightD;
        }

        /// <summary>Whether a shadow caster with <paramref name="bounds"/> on <paramref name="layer"/>
        /// passes the effective per-layer shadow cull distance (measured on Unity 6000.0.71f1,
        /// tests/projects/lightlayershadowcull): spherical culling tests <c>bounds.center</c> against
        /// <c>d * d</c>, while planar culling tests the AABB extent against the camera forward plane
        /// at distance <c>d</c>. Uses negated greater-than so an effective <c>NaN</c> distance does
        /// not cull casters (measured: <c>nanLightDist</c> vs <c>nanCamDist</c>).</summary>
        internal static bool WithinLayerDistance(ReadOnlySpan<float> cameraDistances, bool spherical, Light light, int layer, in Bounds bounds, Vector3 camPos, Vector3 camForward)
        {
            float d = EffectiveLayerDistance(cameraDistances, light, layer);
            if (d == 0f) return true;
            if (spherical)
            {
                var diff = bounds.center - camPos;
                return !(diff.sqrMagnitude > d * d);
            }
            var e = bounds.extents;
            float radius = Mathf.Abs(camForward.x) * e.x + Mathf.Abs(camForward.y) * e.y + Mathf.Abs(camForward.z) * e.z;
            return !(Vector3.Dot(bounds.center - camPos, camForward) - radius > d);
        }

        internal static Vector3 CameraForward(CullingData data)
        {
            if (data.HasCachedCameraForward) return data.CachedCameraForward;
            Vector3 fwd;
            if (data.Parameters.cullingPlaneCount >= 6)
            {
                var n = -data.Parameters.GetCullingPlane(5).normal;
                if (n.sqrMagnitude > 1e-6f)
                {
                    fwd = n;
                    data.CachedCameraForward = fwd;
                    data.HasCachedCameraForward = true;
                    return fwd;
                }
            }
            fwd = data.Camera != null ? data.Camera.transform.forward : Vector3.forward;
            data.CachedCameraForward = fwd;
            data.HasCachedCameraForward = true;
            return fwd;
        }

        /// <summary>Tests ordinary shadow casters against their light's selected split and per-layer
        /// shadow cull distances. Matches Unity 6000.0.71f1, tests/projects/stripshadows and
        /// tests/projects/lightlayershadowcull.</summary>
        internal static bool SeesSplit(CullingData data, int light, int split, Bounds bounds, in ShadowSplitData fallback, int layer = -1, bool checkLayerDistance = false)
        {
            if (!Compat.RenderingMeasured) return true;
            bool checkDist = checkLayerDistance && (uint)layer < 32u && (uint)light < (uint)data.Lights.Length;
            var ctx = SplitCullContext.Create(data, light, split, in fallback,
                checkDist ? data.Lights[light].light : null,
                checkDist ? data.LayerCullDistancesSnapshot : null,
                checkDist && data.CameraLayerCullSpherical,
                data.Parameters.origin,
                checkDist ? CameraForward(data) : Vector3.forward);
            return ctx.Sees(in bounds, layer, checkDist);
        }

        /// <summary>The largest number of cascades a directional light has.</summary>
        const int MaxCascades = 4;
        /// <summary>How small a ray's slope against a plane may be for the ray to leave through it:
        /// a small guard; with the rest of the rule it matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/stripshadows --cascades, and no control isolates its own effect.</summary>
        const float GrazingSlope = 1e-6f;
        /// <summary>Keeps the shadow volume's length finite where its ray grazes the exit plane: a
        /// small guard, as <see cref="GrazingSlope"/>.</summary>
        const float LengthGuard = 1e-4f;

        /// <summary>Precomputed per-split shadow caster culling state, constructed once per
        /// shadow renderer list so cascade frame normalization, sphere projections, and split
        /// culling planes are not recomputed for every renderer.
        /// <para>Directional cascade sphere culling (Unity 6000.0.71f1,
        /// tests/projects/stripshadows --cascades; QualitySettings.shadowProjection does not
        /// change it: the close-fit controls draw the same atlas as their stable-fit ones): in the
        /// light's frame (its right and up axes across, its direction along), each cascade not
        /// excluded takes the caster's bounding sphere (its bounds' center, the length of their
        /// extents) when, across, the centers are no farther apart than the two radii together
        /// and, along the light, the caster's center does not lie beyond the cascade's sphere by
        /// more than their overlap allows. The cascades are taken in order, and the first whose
        /// culling sphere holds the caster's shadow volume (its sphere swept along the light until
        /// it leaves the camera's frustum cut at the shadow distance) ends the search: later
        /// cascades leave the caster out. The sphere that holds it is the culling sphere with its
        /// radius times the split's shadowCascadeBlendCullingFactor (the documented multiplier:
        /// lower values let cascades share more casters; URP gives 1, the measured case). With one
        /// cascade, or splits that are not a directional light's, every cascade takes it. Bounds
        /// that are not finite, and splits without a culling sphere (a pipeline's own splits;
        /// unmeasured), are left to the culling planes.</para></summary>
        internal struct SplitCullContext
        {
            [System.Runtime.CompilerServices.InlineArray(10)]
            struct Plane10 { Plane m_Element0; }

            [System.Runtime.CompilerServices.InlineArray(18)]
            struct Plane18 { Plane m_Element0; }

            [System.Runtime.CompilerServices.InlineArray(MaxCascades)]
            struct Vec4_4 { Vector4 m_Element0; }

            [System.Runtime.CompilerServices.InlineArray(MaxCascades)]
            struct Vec3_4 { Vector3 m_Element0; }

            [System.Runtime.CompilerServices.InlineArray(MaxCascades)]
            struct Float4 { float m_Element0; }

            internal bool Measured;
            internal bool Excluded;
            internal bool ExcludeLightmapped => m_ExcludeLightmapped;
            Light m_ShadowLight;
            float[] m_CameraDistances;
            bool m_Spherical;
            Vector3 m_CamPos;
            Vector3 m_CamForward;

            int m_PlaneCount;
            Plane10 m_Planes;

            int m_HullPlaneCount;
            Plane18 m_HullPlanes;
            bool m_IsPoint;
            bool m_IsSpot;
            Vector3 m_LightPos;
            float m_RangeSq;
            bool m_ExcludeLightmapped;

            bool m_CheckCascade;
            int m_Split;
            int m_ExclusionMask;
            Vector3 m_Right, m_Up, m_Along;
            Plane[] m_Frustum;
            Vec4_4 m_CascadeSpheres;
            Vec3_4 m_CascadeProjected;
            Float4 m_CascadeBlend;

            internal static SplitCullContext Create(CullingData data, int light, int split, in ShadowSplitData fallback,
                Light shadowLight, float[] cameraDistances, bool spherical, Vector3 camPos, Vector3 camForward)
            {
                var ctx = new SplitCullContext
                {
                    Measured = Compat.RenderingMeasured,
                    m_ShadowLight = shadowLight,
                    m_CameraDistances = cameraDistances,
                    m_Spherical = spherical,
                    m_CamPos = camPos,
                    m_CamForward = camForward,
                };
                if (!ctx.Measured) return ctx;

                ShadowSplitData activeSplit = fallback;
                if ((uint)light < (uint)data.ShadowLights.Count)
                {
                    var info = data.ShadowLights[light];
                    if (split >= 0 && split < info.splitRange.length)
                    {
                        if (split < 8 && (info.splitExclusionMask & (1 << split)) != 0)
                        {
                            ctx.Excluded = true;
                            return ctx;
                        }
                        long index = (long)info.splitRange.start + split;
                        if (index >= 0 && index < data.ShadowSplits.Count)
                        {
                            activeSplit = data.ShadowSplits[(int)index];
                            ctx.InitCascade(data, light, in info, split);
                        }
                    }
                }

                int planeCount = Math.Min(activeSplit.cullingPlaneCount, 10);
                ctx.m_PlaneCount = planeCount;
                for (int i = 0; i < planeCount; i++)
                    ctx.m_Planes[i] = activeSplit.GetCullingPlane(i);

                if (shadowLight != null)
                {
                    ctx.m_ExcludeLightmapped = BakedLighting.ExcludesLightmappedShadowCasters(shadowLight) && LightmapSettings.HasAnyLightmap;
                    var lightType = shadowLight.type;
                    if (lightType == LightType.Point || lightType == LightType.Spot)
                    {
                        ctx.m_IsPoint = lightType == LightType.Point;
                        ctx.m_IsSpot = lightType == LightType.Spot;
                        Vector3 lightPos = shadowLight.transform.position;
                        ctx.m_LightPos = lightPos;
                        float range = shadowLight.range;
                        ctx.m_RangeSq = range * range;
                        if (data.HasCamera && shadowLight.useViewFrustumForShadowCasterCull)
                        {
                            var faces = EnsureShadowFrustum(data);
                            if (faces == null)
                            {
                                ctx.Excluded = true;
                                return ctx;
                            }
                            Span<Plane> hullBuf = stackalloc Plane[18];
                            int hullCount = GetOrComputeSweptHull(data, light, faces, lightPos, positional: true, hullBuf);
                            ctx.m_HullPlaneCount = hullCount;
                            for (int i = 0; i < hullCount; i++)
                                ctx.m_HullPlanes[i] = hullBuf[i];
                        }
                    }
                }
                return ctx;
            }

            void InitCascade(CullingData data, int light, in LightShadowCasterCullingInfo info, int split)
            {
                int count = info.splitRange.length;
                if (count <= 1 || count > MaxCascades) return;
                if ((uint)light >= (uint)data.Lights.Length || data.Lights[light].lightType != LightType.Directional) return;
                if (info.splitRange.start < 0 || info.splitRange.start + count > data.ShadowSplits.Count) return;
                for (int s = 0; s < count; s++)
                {
                    var w = data.ShadowSplits[info.splitRange.start + s].cullingSphere.w;
                    if (!(w > 0f) || !float.IsFinite(w)) return;
                }
                var frustum = ShadowFrustumPlanes(data);
                if (frustum == null) return;

                var toWorld = data.Lights[light].localToWorldMatrix;
                Vector3 right = ((Vector3)toWorld.GetColumn(0)).normalized;
                Vector3 up = ((Vector3)toWorld.GetColumn(1)).normalized;
                Vector3 along = ((Vector3)toWorld.GetColumn(2)).normalized;

                m_CheckCascade = true;
                m_Split = split;
                m_ExclusionMask = info.splitExclusionMask;
                m_Right = right;
                m_Up = up;
                m_Along = along;
                m_Frustum = frustum;
                for (int s = 0; s <= split; s++)
                {
                    var cascade = data.ShadowSplits[info.splitRange.start + s];
                    var sphere = cascade.cullingSphere;
                    m_CascadeSpheres[s] = sphere;
                    m_CascadeBlend[s] = cascade.shadowCascadeBlendCullingFactor;
                    float sx = (sphere.z * right.z + sphere.y * right.y) + sphere.x * right.x;
                    float sy = (sphere.z * up.z + sphere.y * up.y) + sphere.x * up.x;
                    float sz = (sphere.z * along.z + sphere.y * along.y) + sphere.x * along.x;
                    m_CascadeProjected[s] = new Vector3(sx, sy, sz);
                }
            }

            internal void FillNativeParams(ref NativeShadowSplitCullParams p)
            {
                p.RenderingMeasured = Measured ? 1 : 0;
                p.SplitExcluded = Excluded ? 1 : 0;
                p.PlaneCount = (uint)m_PlaneCount;
                for (int i = 0; i < m_PlaneCount; i++) p.Planes[i] = NativePlane.From(in m_Planes[i]);
                p.CheckCascade = m_CheckCascade ? 1 : 0;
                p.CascadeSplit = m_Split;
                p.CascadeExclusionMask = m_ExclusionMask;
                p.CascadeRight = m_Right;
                p.CascadeUp = m_Up;
                p.CascadeAlong = m_Along;
                if (m_CheckCascade && m_Frustum != null)
                {
                    for (int i = 0; i < 6 && i < m_Frustum.Length; i++) p.ShadowFrustum[i] = NativePlane.From(in m_Frustum[i]);
                    for (int s = 0; s <= m_Split && s < MaxCascades; s++)
                    {
                        p.CascadeSpheres[s] = m_CascadeSpheres[s];
                        p.CascadeProjected[s] = m_CascadeProjected[s];
                        p.CascadeBlend[s] = m_CascadeBlend[s];
                    }
                }
                bool anyDist = false;
                bool hasLightLayerDists = m_ShadowLight != null && m_ShadowLight.type == LightType.Directional && m_ShadowLight.m_LayerShadowCullDistances != null;
                if (m_CameraDistances != null || hasLightLayerDists)
                {
                    var camDists = m_CameraDistances != null ? m_CameraDistances.AsSpan() : ReadOnlySpan<float>.Empty;
                    for (int layer = 0; layer < 32; layer++)
                    {
                        float d = EffectiveLayerDistance(camDists, m_ShadowLight, layer);
                        p.EffectiveLayerDistances[layer] = d;
                        if (d != 0f) anyDist = true;
                    }
                }
                p.HasLayerDistances = anyDist ? 1 : 0;
                p.LayerCullSpherical = m_Spherical ? 1 : 0;
                p.CamPos = m_CamPos;
                p.CamForward = m_CamForward;
                p.HullPlaneCount = (uint)m_HullPlaneCount;
                for (int i = 0; i < m_HullPlaneCount; i++) p.HullPlanes[i] = NativePlane.From(in m_HullPlanes[i]);
                p.IsPoint = m_IsPoint ? 1 : 0;
                p.IsSpot = m_IsSpot ? 1 : 0;
                p.LightPos = m_LightPos;
                p.RangeSq = m_RangeSq;
                p.ExcludeLightmapped = m_ExcludeLightmapped ? 1 : 0;
            }

            internal bool Sees(in Bounds bounds, int layer, bool checkLayerDistance, bool isLightmapped) =>
                (!m_ExcludeLightmapped || !isLightmapped) && Sees(in bounds, layer, checkLayerDistance);

            internal bool Sees(in Bounds bounds, int layer, bool checkLayerDistance)
            {
                if (!Measured) return true;
                if (Excluded) return false;
                if (checkLayerDistance && (uint)layer < 32u)
                {
                    if (!WithinLayerDistance(m_CameraDistances, m_Spherical, m_ShadowLight, layer, in bounds, m_CamPos, m_CamForward))
                        return false;
                }
                var extent = bounds.extents;
                if (extent.x <= 0 && extent.y <= 0 && extent.z <= 0) return true;
                var center = bounds.center;
                if (m_IsPoint && bounds.SqrDistanceUnchecked(m_LightPos) > m_RangeSq) return false;
                if (m_CheckCascade && !InCascadeSphereFast(center, extent)) return false;
                for (int i = 0; i < m_PlaneCount; i++)
                {
                    var plane = m_Planes[i];
                    var n = plane.normal;
                    float radius = MathF.Abs(n.x) * extent.x + MathF.Abs(n.y) * extent.y + MathF.Abs(n.z) * extent.z;
                    if (plane.GetDistanceToPoint(center) + radius < 0) return false;
                }
                for (int i = 0; i < m_HullPlaneCount; i++)
                {
                    var plane = m_HullPlanes[i];
                    var n = plane.normal;
                    float radius = MathF.Abs(n.x) * extent.x + MathF.Abs(n.y) * extent.y + MathF.Abs(n.z) * extent.z;
                    if (plane.GetDistanceToPoint(center) + radius < 0) return false;
                }
                return true;
            }

            bool InCascadeSphereFast(Vector3 center, Vector3 extent)
            {
                if (!float.IsFinite(center.x + center.y + center.z + extent.x + extent.y + extent.z)) return true;
                Vector3 right = m_Right, up = m_Up, along = m_Along;
                float radius = MathF.Sqrt((extent.z * extent.z + extent.y * extent.y) + extent.x * extent.x);
                float length = ShadowVolumeLength(radius, along, center, m_Frustum);
                var end = new Vector3(along.x * length + center.x, along.y * length + center.y, length * along.z + center.z);
                float x = (right.z * center.z + right.y * center.y) + right.x * center.x;
                float y = (up.z * center.z + up.y * center.y) + up.x * center.x;
                float depth = (along.x * center.x + along.y * center.y) + along.z * center.z;
                int mask = 0;
                for (int s = 0; s <= m_Split; s++)
                {
                    if ((m_ExclusionMask & (1 << s)) != 0) continue;
                    var sphere = m_CascadeSpheres[s];
                    var proj = m_CascadeProjected[s];
                    float dx = x - proj.x, dy = y - proj.y;
                    dx *= dx;
                    dy *= dy;
                    float reach = (sphere.w + radius) * (sphere.w + radius);
                    if (!(dx + dy <= reach)) continue;
                    float overlap = MathF.Sqrt((reach - dx) - dy);
                    if (!(depth <= proj.z + overlap)) continue;
                    mask |= 1 << s;
                    var holding = new Vector4(sphere.x, sphere.y, sphere.z, sphere.w * m_CascadeBlend[s]);
                    if (CapsuleInsideSphere(center, end, radius, holding)) break;
                }
                return (mask & (1 << m_Split)) != 0;
            }
        }

        /// <summary>The camera's frustum cut at the shadow distance, as inward planes (with cached
        /// corners and center on <paramref name="data"/>), computed once per culling (null when
        /// the shadow distance does not reach past the near plane).</summary>
        static Plane[] EnsureShadowFrustum(CullingData data)
        {
            if (!data.ShadowFrustumKnown)
            {
                data.ShadowFrustumKnown = true;
                var corners = data.ShadowFrustumCorners ??= new Vector3[8];
                if (ShadowFrustum(data, corners))
                {
                    var planes = data.ShadowFrustumStorage ??= new Plane[6];
                    FacePlanes(corners, planes, out var center);
                    data.ShadowFrustumCenter = center;
                    data.ShadowFrustum = planes;
                }
                else
                {
                    data.ShadowFrustum = null;
                }
            }
            return data.ShadowFrustum;
        }

        static Plane[] ShadowFrustumPlanes(CullingData data) => EnsureShadowFrustum(data);

        /// <summary>How far a caster's shadow reaches along the light before it leaves the frustum:
        /// the distance its center's ray travels to the first face it leaves through, plus its
        /// radius over the slope of that face (zero when the ray leaves through none).</summary>
        static float ShadowVolumeLength(float radius, Vector3 direction, Vector3 origin, Plane[] frustum)
        {
            int exit = -1;
            float best = float.PositiveInfinity;
            for (int i = 0; i < frustum.Length; i++)
            {
                var n = frustum[i].normal;
                float slope = (direction.z * n.z + direction.x * n.x) + direction.y * n.y;
                if (slope > 0f || !(Math.Abs(slope) > GrazingSlope)) continue;
                float t = (-((n.z * origin.z + n.y * origin.y) + n.x * origin.x) - frustum[i].distance) / slope;
                if (t > 0f && t < best)
                {
                    best = t;
                    exit = i;
                }
            }
            if (exit < 0) return 0f;
            var face = frustum[exit];
            float distance = Math.Abs((origin.z * face.normal.z + face.normal.x * origin.x + origin.y * face.normal.y) + face.distance);
            float ratio = distance / (LengthGuard + best);
            float across = MathF.Sqrt(1f - ratio * ratio);
            return best + radius / (ratio / across + LengthGuard);
        }

        /// <summary>Whether a capsule (a segment and a radius) lies inside a sphere (center and
        /// radius in w).</summary>
        static bool CapsuleInsideSphere(Vector3 a, Vector3 b, float radius, Vector4 sphere)
        {
            if (!(radius < sphere.w)) return false;
            float room = sphere.w - radius;
            room *= room;
            float ax = sphere.x - a.x, ay = sphere.y - a.y, az = sphere.z - a.z;
            if (!((ay * ay + ax * ax) + az * az < room)) return false;
            float bx = sphere.x - b.x, by = sphere.y - b.y, bz = sphere.z - b.z;
            return (bz * bz + by * by) + bx * bx < room;
        }

        internal static bool InsidePlanes(Bounds bounds, in ShadowSplitData split)
        {
            var extent = bounds.extents;
            if (extent.x <= 0 && extent.y <= 0 && extent.z <= 0) return true;
            var center = bounds.center;
            for (int i = 0; i < split.cullingPlaneCount; i++)
            {
                var plane = split.GetCullingPlane(i);
                var normal = plane.normal;
                float radius = Mathf.Abs(normal.x) * extent.x + Mathf.Abs(normal.y) * extent.y + Mathf.Abs(normal.z) * extent.z;
                if (plane.GetDistanceToPoint(center) + radius < 0) return false;
            }
            return true;
        }

        /// <summary>Whether a light lights anything inside the camera's culling planes.</summary>
        internal static bool LightVisible(Light light, ref ScriptableCullingParameters parameters)
        {
            int count = parameters.cullingPlaneCount;
            Span<Plane> planes = count <= 16 ? stackalloc Plane[count] : new Plane[count];
            for (int i = 0; i < count; i++) planes[i] = parameters.GetCullingPlane(i);
            return LightVisible(light, planes);
        }

        internal static bool LightVisible(Light light, ReadOnlySpan<Plane> planes)
        {
            switch (light.type)
            {
                case LightType.Point:
                    return !SphereOutside(planes, light.transform.position, light.range);
                case LightType.Spot:
                {
                    Span<Vector3> spot = stackalloc Vector3[5];
                    FillSpotPoints(light, spot);
                    return !PointsOutside(planes, spot);
                }
                default:
                    return true;
            }
        }

        static int GetOrComputeSweptHull(CullingData data, int lightIndex, Plane[] faces, Vector3 originOrDir, bool positional, Span<Plane> into)
        {
            const int MaxHullPlanes = 18;
            if (lightIndex >= 0 && data != null)
            {
                if (data.SweptHulls == null || data.SweptHulls.Length <= lightIndex)
                {
                    int newLen = Math.Max(lightIndex + 1, data.Lights.IsCreated ? data.Lights.Length : 16);
                    int oldLen = data.SweptHulls?.Length ?? 0;
                    Array.Resize(ref data.SweptHulls, newLen);
                    Array.Resize(ref data.SweptHullPlanes, newLen * MaxHullPlanes);
                    if (newLen > oldLen && data.SweptHullCount > oldLen) data.SweptHullCount = oldLen;
                }
                ref var slot = ref data.SweptHulls[lightIndex];
                int baseIdx = lightIndex * MaxHullPlanes;
                if (slot.Valid && slot.Positional == positional
                    && BitConverter.SingleToInt32Bits(slot.OriginOrDir.x) == BitConverter.SingleToInt32Bits(originOrDir.x)
                    && BitConverter.SingleToInt32Bits(slot.OriginOrDir.y) == BitConverter.SingleToInt32Bits(originOrDir.y)
                    && BitConverter.SingleToInt32Bits(slot.OriginOrDir.z) == BitConverter.SingleToInt32Bits(originOrDir.z))
                {
                    int c = slot.PlaneCount;
                    data.SweptHullPlanes.AsSpan(baseIdx, c).CopyTo(into);
                    return c;
                }
                int count = SweepTowardLight(faces, data.ShadowFrustumCorners, s_Edges, data.ShadowFrustumCenter, originOrDir, positional, into);
                into.Slice(0, count).CopyTo(data.SweptHullPlanes.AsSpan(baseIdx, count));
                slot.Valid = true;
                slot.Positional = positional;
                slot.OriginOrDir = originOrDir;
                slot.PlaneCount = count;
                if (lightIndex + 1 > data.SweptHullCount) data.SweptHullCount = lightIndex + 1;
                return count;
            }
            return SweepTowardLight(faces, data.ShadowFrustumCorners, s_Edges, data.ShadowFrustumCenter, originOrDir, positional, into);
        }

        /// <summary>CullingResults.GetShadowCasterBounds for one visible light.</summary>
        internal static bool CasterBounds(CullingData data, VisibleLight visible, out Bounds bounds, int lightIndex = -1)
        {
            bounds = default;
            var light = visible.light;
            if (data == null || data.Camera == null || light == null || light.shadows == LightShadows.None) return false;
            bool useViewFrustum = !Compat.RenderingMeasured || light.useViewFrustumForShadowCasterCull;
            Plane[] faces = null;
            if (useViewFrustum)
            {
                faces = EnsureShadowFrustum(data);
                if (faces == null) return false;
            }

            Span<Plane> volumeBuf = stackalloc Plane[5];
            int volumeCount = 0;
            Vector3 position = light.transform.position;
            switch (light.type)
            {
                case LightType.Point:
                    if (useViewFrustum && SphereOutside(faces, position, light.range)) return false;
                    break;
                case LightType.Spot:
                {
                    Span<Vector3> points = stackalloc Vector3[5];
                    FillSpotPoints(light, points);
                    if (useViewFrustum && PointsOutside(faces, points)) return false;
                    volumeCount = FillPyramidPlanes(points, volumeBuf);
                    break;
                }
                case LightType.Directional:
                    break;
                default:
                    return false;
            }
            ReadOnlySpan<Plane> volume = volumeBuf.Slice(0, volumeCount);
            Span<Plane> hullBuf = stackalloc Plane[6 + 12];
            int hullCount = 0;
            if (useViewFrustum)
            {
                hullCount = light.type == LightType.Directional
                    ? GetOrComputeSweptHull(data, lightIndex, faces, light.transform.forward, positional: false, hullBuf)
                    : GetOrComputeSweptHull(data, lightIndex, faces, position, positional: true, hullBuf);
            }
            ReadOnlySpan<Plane> hull = hullBuf.Slice(0, hullCount);

            int mask = light.cullingMask;
            bool checkLayer = Compat.RenderingMeasured;
            bool excludeLightmapped = checkLayer && BakedLighting.ExcludesLightmappedShadowCasters(light) && LightmapSettings.HasAnyLightmap;
            var camDistances = checkLayer ? data.LayerCullDistancesSnapshot : null;
            bool spherical = checkLayer && data.CameraLayerCullSpherical;
            var camPos = data.Parameters.origin;
            var camForward = checkLayer ? CameraForward(data) : Vector3.forward;
            float rangeSq = light.range * light.range;
            bool isPoint = light.type == LightType.Point;
            if (data.UsedNativeCull && RenderRegistry.Renderers.EnsureNativeSynced())
            {
                uint combinedMask = data.Parameters.cullingMask & (uint)mask;
                RenderWorldNative.SyncDynamicRenderers(combinedMask, useCullingBounds: false, prepare: false);
                var np = new NativeShadowCasterBoundsParams
                {
                    CameraCullingMask = data.Parameters.cullingMask,
                    LightCullingMask = (uint)mask,
                    Lod = NativeLodParams.From(data.HasCamera, in data.LodParams),
                    IsPoint = isPoint ? 1 : 0,
                    LightPos = position,
                    RangeSq = rangeSq,
                    VolumePlaneCount = (uint)volumeCount,
                    HullPlaneCount = (uint)hullCount,
                    CheckLayerDistance = checkLayer ? 1 : 0,
                    LayerCullSpherical = spherical ? 1 : 0,
                    CamPos = camPos,
                    CamForward = camForward,
                    TransformMeasured = Compat.TransformLocalPoseMatrixMeasured ? 1 : 0,
                    BoundsMeasured = Compat.BoundsTransformMeasured ? 1 : 0,
                    ExcludeLightmapped = excludeLightmapped ? 1 : 0,
                    SceneCullingMask = data.Camera != null ? data.Camera.EffectiveSceneCullingMask : SceneConstants.GameViewObjects,
                };
                for (int i = 0; i < volumeCount; i++) np.VolumePlanes[i] = NativePlane.From(in volume[i]);
                for (int i = 0; i < hullCount; i++) np.HullPlanes[i] = NativePlane.From(in hull[i]);
                if (checkLayer)
                {
                    bool hasLightLayerDists = light.type == LightType.Directional && light.m_LayerShadowCullDistances != null;
                    if (camDistances != null || hasLightLayerDists)
                    {
                        var camSpan = camDistances != null ? camDistances.AsSpan() : ReadOnlySpan<float>.Empty;
                        bool anyDist = false;
                        for (int layer = 0; layer < 32; layer++)
                        {
                            float d = EffectiveLayerDistance(camSpan, light, layer);
                            np.EffectiveLayerDistances[layer] = d;
                            if (d != 0f) anyDist = true;
                        }
                        if (!anyDist) np.CheckLayerDistance = 0;
                    }
                    else
                    {
                        np.CheckLayerDistance = 0;
                    }
                }
                return RenderWorldNative.ComputeShadowCasterBounds(in np, out bounds);
            }
            bool any = false;
            foreach (var renderer in data.Renderers)
            {
                if (!renderer || renderer.shadowCastingMode == ShadowCastingMode.Off) continue;
                if (excludeLightmapped && BakedLighting.IsLightmapIndex(renderer.lightmapIndex)) continue;
                int layer = renderer.gameObject.layer;
                if ((mask & (1 << layer)) == 0) continue;
                var b = renderer.bounds;
                if (checkLayer && !WithinLayerDistance(camDistances, spherical, light, layer, b, camPos, camForward)) continue;
                if (isPoint && b.SqrDistanceUnchecked(position) > rangeSq) continue;
                if (volumeCount > 0 && BoxOutside(volume, b)) continue;
                if (hullCount > 0 && BoxOutside(hull, b)) continue;
                if (!any) { bounds = b; any = true; }
                else bounds.Encapsulate(b);
            }
            return any;
        }

        /// <summary>The camera's culling frustum cut at the shadow distance: near corners
        /// (-x-y, +x-y, +x+y, -x+y), then the far ones.</summary>
        static bool ShadowFrustum(CullingData data, Span<Vector3> corners)
        {
            var camera = data.Camera;
            float near = camera.nearClipPlane;
            float distance = Mathf.Min(data.Parameters.shadowDistance, camera.farClipPlane);
            if (!(distance > near)) return false;
            var inverse = data.Parameters.cullingMatrix.inverseDoublePrecision;
            var view = camera.worldToCameraMatrix;
            for (int i = 0; i < 4; i++)
            {
                float x = i == 1 || i == 2 ? 1f : -1f, y = i >= 2 ? 1f : -1f;
                var a = inverse.MultiplyPoint(new Vector3(x, y, -1f));
                var b = inverse.MultiplyPoint(new Vector3(x, y, 1f));
                float da = -view.MultiplyPoint(a).z, db = -view.MultiplyPoint(b).z;
                float t = db > da ? Mathf.Clamp01((distance - da) / (db - da)) : 1f;
                corners[i] = a;
                corners[i + 4] = Vector3.Lerp(a, b, t);
            }
            return true;
        }

        static readonly int[][] s_Faces =
        {
            new[] { 0, 1, 2, 3 }, new[] { 4, 5, 6, 7 }, new[] { 0, 1, 5, 4 },
            new[] { 3, 2, 6, 7 }, new[] { 0, 3, 7, 4 }, new[] { 1, 2, 6, 5 },
        };

        /// <summary>The frustum's edges: their two corners and the two faces meeting there, 4 bits
        /// each (see <see cref="SweepTowardLight"/>).</summary>
        static readonly int[] s_Edges =
        {
            0x2010, 0x5021, 0x3032, 0x4003, 0x2154, 0x5165, 0x3176, 0x4147, 0x4240, 0x5251, 0x3562, 0x4373,
        };

        /// <summary>The frustum's six faces as planes facing inward.</summary>
        static void FacePlanes(ReadOnlySpan<Vector3> corners, Span<Plane> planes, out Vector3 center)
        {
            center = Vector3.zero;
            for (int i = 0; i < corners.Length; i++) center += corners[i];
            center /= corners.Length;
            for (int f = 0; f < 6; f++)
            {
                var q = s_Faces[f];
                // A face's widest triangle: the near face of a narrow frustum is tiny.
                planes[f] = Inward(corners[q[0]], corners[q[1]], corners[q[2]], center) ?? Inward(corners[q[0]], corners[q[2]], corners[q[3]], center) ?? new Plane(Vector3.zero, 0f);
            }
        }

        /// <summary>
        /// The planes of a frustum swept toward a light, into <paramref name="result"/> (as many as
        /// fit; the count is returned): the faces turned away from the light (a directional light's
        /// direction of travel, or a local light's position: <paramref name="positional"/>), in
        /// their order, then for each edge between such a face and one turned toward it, in the
        /// edges' order, the plane through the edge along the light, facing the frustum's middle
        /// (none for an edge along the light). An edge is its two corners and its two faces, 4
        /// bits each from the lowest. The cascades' caster culling planes and the shadow casters'
        /// bounds take it.
        /// </summary>
        internal static int SweepTowardLight(ReadOnlySpan<Plane> faces, ReadOnlySpan<Vector3> corners, ReadOnlySpan<int> edges, Vector3 middle,
            Vector3 light, bool positional, Span<Plane> result)
        {
            Span<bool> away = stackalloc bool[6];
            int count = 0;
            for (int f = 0; f < faces.Length; f++)
            {
                away[f] = positional ? faces[f].GetDistanceToPoint(light) > 0f : Vector3.Dot(faces[f].normal, light) < 0f;
                if (away[f] && count < result.Length) result[count++] = faces[f];
            }
            for (int e = 0; e < edges.Length && count < result.Length; e++)
            {
                int edge = edges[e];
                if (away[(edge >> 8) & 0xf] == away[(edge >> 12) & 0xf]) continue;
                var a = corners[edge & 0xf];
                var normal = Vector3.Cross(corners[(edge >> 4) & 0xf] - a, positional ? light - a : light);
                float length = normal.sqrMagnitude;
                if (length <= 1.1920929e-07f) continue;
                normal *= 1f / Mathf.Sqrt(length);
                if (Vector3.Dot(middle - a, normal) < 0f) normal = -normal;
                result[count++] = new Plane(normal, -Vector3.Dot(normal, a));
            }
            return count;
        }

        /// <summary>A spot light's cone as a square pyramid: its apex, then the far corners.</summary>
        static void FillSpotPoints(Light light, Span<Vector3> points)
        {
            var t = light.transform;
            Vector3 apex = t.position, forward = t.forward, right = t.right, up = t.up;
            float range = light.range;
            float half = range * Mathf.Tan(light.spotAngle * 0.5f * Mathf.Deg2Rad);
            var far = apex + forward * range;
            points[0] = apex;
            points[1] = far - right * half - up * half;
            points[2] = far + right * half - up * half;
            points[3] = far + right * half + up * half;
            points[4] = far - right * half + up * half;
        }

        static int FillPyramidPlanes(ReadOnlySpan<Vector3> p, Span<Plane> planes)
        {
            var center = (p[0] + p[1] + p[2] + p[3] + p[4]) / 5f;
            int count = 0;
            for (int i = 0; i < 4; i++)
                if (Inward(p[0], p[1 + i], p[1 + (i + 1) % 4], center) is Plane side) planes[count++] = side;
            if (Inward(p[1], p[2], p[3], center) is Plane far) planes[count++] = far;
            return count;
        }

        static Plane? Inward(Vector3 a, Vector3 b, Vector3 c, Vector3 inside)
        {
            var normal = Vector3.Cross(b - a, c - a);
            if (normal.sqrMagnitude < 1e-12f) return null;
            var plane = new Plane(normal.normalized, a);
            return plane.GetDistanceToPoint(inside) < 0f ? plane.flipped : plane;
        }

        static bool SphereOutside(ReadOnlySpan<Plane> planes, Vector3 center, float radius)
        {
            for (int i = 0; i < planes.Length; i++)
                if (planes[i].GetDistanceToPoint(center) < -radius) return true;
            return false;
        }

        static bool PointsOutside(ReadOnlySpan<Plane> planes, ReadOnlySpan<Vector3> points)
        {
            for (int i = 0; i < planes.Length; i++)
            {
                bool all = true;
                for (int j = 0; j < points.Length; j++)
                    if (planes[i].GetDistanceToPoint(points[j]) >= 0f) { all = false; break; }
                if (all) return true;
            }
            return false;
        }

        static bool BoxOutside(ReadOnlySpan<Plane> planes, Bounds bounds)
        {
            var c = bounds.center;
            var e = bounds.extents;
            for (int i = 0; i < planes.Length; i++)
            {
                var n = planes[i].normal;
                float radius = Mathf.Abs(n.x) * e.x + Mathf.Abs(n.y) * e.y + Mathf.Abs(n.z) * e.z;
                if (planes[i].GetDistanceToPoint(c) < -radius) return true;
            }
            return false;
        }
    }
}
