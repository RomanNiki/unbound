using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unbound.Runtime;
using Unity.Collections;

namespace UnityEngine.Rendering
{
    public partial struct LODParameters : IEquatable<LODParameters>
    {
        int m_IsOrthographic;
        Vector3 m_CameraPosition;
        float m_FieldOfView;
        float m_OrthoSize;
        int m_CameraPixelHeight;

        public bool isOrthographic { get => m_IsOrthographic != 0; set => m_IsOrthographic = value ? 1 : 0; }
        public Vector3 cameraPosition { get => m_CameraPosition; set => m_CameraPosition = value; }
        public float fieldOfView { get => m_FieldOfView; set => m_FieldOfView = value; }
        public float orthoSize { get => m_OrthoSize; set => m_OrthoSize = value; }
        public int cameraPixelHeight { get => m_CameraPixelHeight; set => m_CameraPixelHeight = value; }

        public bool Equals(LODParameters other) =>
            m_IsOrthographic == other.m_IsOrthographic && m_CameraPosition == other.m_CameraPosition && m_FieldOfView == other.m_FieldOfView
            && m_OrthoSize == other.m_OrthoSize && m_CameraPixelHeight == other.m_CameraPixelHeight;
        public override bool Equals(object obj) => obj is LODParameters other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(m_IsOrthographic, m_CameraPosition, m_FieldOfView, m_OrthoSize, m_CameraPixelHeight);
        public static bool operator ==(LODParameters left, LODParameters right) => left.Equals(right);
        public static bool operator !=(LODParameters left, LODParameters right) => !left.Equals(right);
    }

    /// <summary>What a camera culls with: its matrix, planes, mask and shadow distance.</summary>
    public partial struct ScriptableCullingParameters : IEquatable<ScriptableCullingParameters>
    {
        public static readonly int maximumCullingPlaneCount = 10;
        public static readonly int layerCount = 32;

        LODParameters m_LODParameters;
        Plane m_Plane0, m_Plane1, m_Plane2, m_Plane3, m_Plane4, m_Plane5, m_Plane6, m_Plane7, m_Plane8, m_Plane9;
        int m_CullingPlaneCount;
        uint m_CullingMask;
        ulong m_SceneMask;
        internal unsafe fixed float m_LayerFarCullDistances[32];
        Matrix4x4 m_CullingMatrix;
        Vector3 m_Origin;
        float m_ShadowDistance;
        float m_ShadowNearPlaneOffset;
        CullingOptions m_CullingOptions;
        ReflectionProbeSortingCriteria m_ReflectionProbeSortingCriteria;
        float m_AccurateOcclusionThreshold;
        int m_MaximumPortalCullingJobs;
        Matrix4x4 m_StereoViewMatrix;
        Matrix4x4 m_StereoProjectionMatrix;
        float m_StereoSeparationDistance;
        int m_MaximumVisibleLights;
        bool m_ConservativeEnclosingSphere;
        int m_NumIterationsEnclosingSphere;
        /// <summary>The camera the parameters are for (Unbound's culling reads it).</summary>
        internal int m_CameraInstanceId;

        public int maximumVisibleLights { get => m_MaximumVisibleLights; set => m_MaximumVisibleLights = value; }
        public bool conservativeEnclosingSphere { get => m_ConservativeEnclosingSphere; set => m_ConservativeEnclosingSphere = value; }
        public int numIterationsEnclosingSphere { get => m_NumIterationsEnclosingSphere; set => m_NumIterationsEnclosingSphere = value; }

        public int cullingPlaneCount
        {
            get => m_CullingPlaneCount;
            set
            {
                if (value < 0 || value > 10) throw new ArgumentOutOfRangeException(nameof(value), "Value should range from 0 to 10.");
                m_CullingPlaneCount = value;
            }
        }

        public bool isOrthographic { get => m_LODParameters.isOrthographic; set => m_LODParameters.isOrthographic = value; }
        public LODParameters lodParameters { get => m_LODParameters; set => m_LODParameters = value; }
        public uint cullingMask { get => m_CullingMask; set => m_CullingMask = value; }
        public Matrix4x4 cullingMatrix { get => m_CullingMatrix; set => m_CullingMatrix = value; }
        public Vector3 origin { get => m_Origin; set => m_Origin = value; }
        public float shadowDistance { get => m_ShadowDistance; set => m_ShadowDistance = value; }
        public float shadowNearPlaneOffset { get => m_ShadowNearPlaneOffset; set => m_ShadowNearPlaneOffset = value; }
        public CullingOptions cullingOptions { get => m_CullingOptions; set => m_CullingOptions = value; }
        public ReflectionProbeSortingCriteria reflectionProbeSortingCriteria { get => m_ReflectionProbeSortingCriteria; set => m_ReflectionProbeSortingCriteria = value; }
        public Matrix4x4 stereoViewMatrix { get => m_StereoViewMatrix; set => m_StereoViewMatrix = value; }
        public Matrix4x4 stereoProjectionMatrix { get => m_StereoProjectionMatrix; set => m_StereoProjectionMatrix = value; }
        public float stereoSeparationDistance { get => m_StereoSeparationDistance; set => m_StereoSeparationDistance = value; }
        public float accurateOcclusionThreshold { get => m_AccurateOcclusionThreshold; set => m_AccurateOcclusionThreshold = value; }

        public int maximumPortalCullingJobs
        {
            get => m_MaximumPortalCullingJobs;
            set
            {
                if (value < 1 || value > 16) throw new ArgumentOutOfRangeException($"{nameof(maximumPortalCullingJobs)} was {value}, but must be in range 1 to 16");
                m_MaximumPortalCullingJobs = value;
            }
        }

        [Unbound.EditorFaithful("a constant in Unity too")]
        public static int cullingJobsLowerLimit => 1;
        [Unbound.EditorFaithful("a constant in Unity too")]
        public static int cullingJobsUpperLimit => 16;

        public unsafe float GetLayerCullingDistance(int layerIndex)
        {
            if (layerIndex < 0 || layerIndex >= 32) throw new ArgumentOutOfRangeException(nameof(layerIndex), "Layer index should range from 0 to 32.");
            fixed (float* d = m_LayerFarCullDistances) return d[layerIndex];
        }

        public unsafe void SetLayerCullingDistance(int layerIndex, float distance)
        {
            if (layerIndex < 0 || layerIndex >= 32) throw new ArgumentOutOfRangeException(nameof(layerIndex), "Layer index should range from 0 to 32.");
            fixed (float* d = m_LayerFarCullDistances) d[layerIndex] = distance;
        }

        public unsafe Plane GetCullingPlane(int index)
        {
            if (index < 0 || index >= m_CullingPlaneCount) throw new ArgumentOutOfRangeException(nameof(index), $"Index should range from 0 to {m_CullingPlaneCount}.");
            fixed (Plane* p = &m_Plane0) return p[index];
        }

        public unsafe void SetCullingPlane(int index, Plane plane)
        {
            if (index < 0 || index >= m_CullingPlaneCount) throw new ArgumentOutOfRangeException(nameof(index), $"Index should range from 0 to {m_CullingPlaneCount}.");
            fixed (Plane* p = &m_Plane0) p[index] = plane;
        }

        /// <summary>A stored culling plane whatever the plane count says (the cascades' slice takes
        /// the six the parameters hold even when a pipeline lowers the count).</summary>
        internal unsafe Plane StoredCullingPlane(int index)
        {
            fixed (Plane* p = &m_Plane0) return p[index];
        }

        public bool Equals(ScriptableCullingParameters other) =>
            m_LODParameters == other.m_LODParameters && m_CullingPlaneCount == other.m_CullingPlaneCount && m_CullingMask == other.m_CullingMask
            && m_CullingMatrix == other.m_CullingMatrix && m_Origin == other.m_Origin && m_ShadowDistance == other.m_ShadowDistance
            && m_CullingOptions == other.m_CullingOptions && m_CameraInstanceId == other.m_CameraInstanceId;
        public override bool Equals(object obj) => obj is ScriptableCullingParameters other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(m_LODParameters, m_CullingPlaneCount, m_CullingMask, m_CullingMatrix, m_Origin, m_ShadowDistance, m_CullingOptions);
        public static bool operator ==(ScriptableCullingParameters left, ScriptableCullingParameters right) => left.Equals(right);
        public static bool operator !=(ScriptableCullingParameters left, ScriptableCullingParameters right) => !left.Equals(right);
    }

    /// <summary>What a cull found: the visible lights, reflection probes and (for renderer lists)
    /// renderers.</summary>
    public partial struct CullingResults : IEquatable<CullingResults>
    {
        internal IntPtr ptr;

        internal CullingData Data => Culling.Get(ptr);

        /// <summary>A default instance has no results: its lists throw NullReferenceException and
        /// its other members InvalidOperationException, as in Unity 6000.0.71f1 (its C# validates
        /// the results pointer; tests/projects/defaultcontrols culling.default.*; other releases
        /// unmeasured, empty results).</summary>
        void ThrowIfInvalid()
        {
            if (ptr == IntPtr.Zero && Compat.DefaultConstructorStateMeasured)
                throw new InvalidOperationException("The CullingResults instance is invalid. This can happen if you construct an instance using the default constructor.");
        }

        CullingData Lists => ptr != IntPtr.Zero || !Compat.DefaultConstructorStateMeasured ? Data : throw MonoExceptions.NullReference();

        public NativeArray<VisibleLight> visibleLights => Lists?.Lights ?? default;
        public NativeArray<VisibleLight> visibleOffscreenVertexLights => Lists?.OffscreenVertexLights ?? default;
        public NativeArray<VisibleReflectionProbe> visibleReflectionProbes => Lists?.Probes ?? default;

        public int lightIndexCount
        {
            get
            {
                ThrowIfInvalid();
                if (!Compat.CullingIndexListsMeasured)
                {
                    Unbound.Runtime.Stubs.Ignored("CullingResults.lightIndexCount", "is not honoured yet: per-object light and reflection probe index lists are not built");
                    return 0;
                }
                return Culling.LightIndexCount(Data);
            }
        }

        public int reflectionProbeIndexCount
        {
            get
            {
                ThrowIfInvalid();
                if (!Compat.CullingIndexListsMeasured)
                {
                    Unbound.Runtime.Stubs.Ignored("CullingResults.reflectionProbeIndexCount", "is not honoured yet: per-object light and reflection probe index lists are not built");
                    return 0;
                }
                return Culling.ReflectionProbeIndexCount(Data);
            }
        }

        public int lightAndReflectionProbeIndexCount
        {
            get
            {
                ThrowIfInvalid();
                if (!Compat.CullingIndexListsMeasured)
                {
                    Unbound.Runtime.Stubs.Ignored("CullingResults.lightAndReflectionProbeIndexCount", "is not honoured yet: per-object light and reflection probe index lists are not built");
                    return 0;
                }
                return Culling.LightAndReflectionProbeIndexCount(Data);
            }
        }

        public void FillLightAndReflectionProbeIndices(ComputeBuffer computeBuffer)
        {
            ThrowIfInvalid();
            if (!Compat.CullingIndexListsMeasured)
            {
                Unbound.Runtime.Stubs.Ignored("CullingResults.FillLightAndReflectionProbeIndices", "is not honoured yet: per-object light and reflection probe index lists are not built");
                return;
            }
            Culling.FillIndices(Data, computeBuffer?.Storage);
        }

        public void FillLightAndReflectionProbeIndices(GraphicsBuffer buffer)
        {
            ThrowIfInvalid();
            if (!Compat.CullingIndexListsMeasured)
            {
                Unbound.Runtime.Stubs.Ignored("CullingResults.FillLightAndReflectionProbeIndices", "is not honoured yet: per-object light and reflection probe index lists are not built");
                return;
            }
            Culling.FillIndices(Data, buffer?.Storage);
        }

        public NativeArray<int> GetLightIndexMap(Allocator allocator)
        {
            ThrowIfInvalid();
            var data = Data;
            int n = data?.Lights.Length ?? 0;
            var map = new NativeArray<int>(n, allocator);
            for (int i = 0; i < n; i++) map[i] = data.GetLightIndexMapEntry(i);
            return map;
        }

        public void SetLightIndexMap(NativeArray<int> lightIndexMap)
        {
            ThrowIfInvalid();
            Data?.SetLightIndexMap(lightIndexMap);
        }

        public NativeArray<int> GetReflectionProbeIndexMap(Allocator allocator)
        {
            ThrowIfInvalid();
            var data = Data;
            int n = data?.Probes.Length ?? 0;
            var map = new NativeArray<int>(n, allocator);
            for (int i = 0; i < n; i++) map[i] = data.GetProbeIndexMapEntry(i);
            return map;
        }

        public void SetReflectionProbeIndexMap(NativeArray<int> lightIndexMap)
        {
            ThrowIfInvalid();
            if (!Compat.CullingIndexListsMeasured)
                Unbound.Runtime.Stubs.Ignored("CullingResults.SetReflectionProbeIndexMap", "is stored but not honoured yet: per-object reflection probes do not follow it");
            Data?.SetProbeIndexMap(lightIndexMap);
        }

        /// <summary>The world bounds of the visible light's shadow casters; false without any
        /// (see <see cref="ShadowCasterCulling"/>).</summary>
        public bool GetShadowCasterBounds(int lightIndex, out Bounds outBounds)
        {
            ThrowIfInvalid();
            outBounds = default;
            var data = Data;
            if (data == null || lightIndex < 0 || lightIndex >= data.Lights.Length) return false;
            return ShadowCasterCulling.CasterBounds(data, data.Lights[lightIndex], out outBounds, lightIndex);
        }

        /// <summary>
        /// A spot light's shadow camera, as the Editor computes it (measured in tests/projects/urp,
        /// local-shadow-matrices.jsonl): at the light looking along it (rotation only), a field of
        /// view of the spot angle, near at the light's shadow near plane and far at its range; the
        /// culling planes are the frustum's, with no culling sphere.
        /// </summary>
        public bool ComputeSpotShadowMatricesAndCullingPrimitives(int activeLightIndex, out Matrix4x4 viewMatrix, out Matrix4x4 projMatrix, out ShadowSplitData shadowSplitData)
        {
            ThrowIfInvalid();
            viewMatrix = projMatrix = Matrix4x4.identity;
            shadowSplitData = default;
            if (!LocalLight(activeLightIndex, LightType.Spot, out var light, out float near)) return false;
            var world = light.localToWorldMatrix;
            var position = new Vector3(world.m03, world.m13, world.m23);
            var rotation = QuaternionMath.LookRotation(world.GetColumn(2), world.GetColumn(1));
            viewMatrix = Matrix4x4.Scale(new Vector3(1, 1, -1)) * Matrix4x4.TRS(position, rotation, Vector3.one).inverseDoublePrecision;
            projMatrix = Matrix4x4.PerspectiveDoublePrecision(light.spotAngle, 1f, near, light.range);
            SetFrustumCulling(ref shadowSplitData, projMatrix * viewMatrix, near);
            return true;
        }

        /// <summary>
        /// A point light's shadow camera for a cube face, as the Editor computes it (measured in
        /// tests/projects/urp, local-shadow-matrices.jsonl): at the light, axis-aligned whatever the
        /// light's rotation, with Unity's cubemap face axes (y flipped); a field of view of 90° plus
        /// the bias, near at the light's shadow near plane and far at 1.01 ranges; the culling
        /// planes are the frustum's, with no culling sphere.
        /// </summary>
        public bool ComputePointShadowMatricesAndCullingPrimitives(int activeLightIndex, CubemapFace cubemapFace, float fovBias, out Matrix4x4 viewMatrix, out Matrix4x4 projMatrix, out ShadowSplitData shadowSplitData)
        {
            ThrowIfInvalid();
            viewMatrix = projMatrix = Matrix4x4.identity;
            shadowSplitData = default;
            if (!LocalLight(activeLightIndex, LightType.Point, out var light, out float near)) return false;
            // The view's rows (x', y', z') per face, from world axes.
            (Vector3 x, Vector3 y, Vector3 z) axes = cubemapFace switch
            {
                CubemapFace.PositiveX => (new Vector3(0, 0, -1), new Vector3(0, -1, 0), new Vector3(-1, 0, 0)),
                CubemapFace.NegativeX => (new Vector3(0, 0, 1), new Vector3(0, -1, 0), new Vector3(1, 0, 0)),
                CubemapFace.PositiveY => (new Vector3(1, 0, 0), new Vector3(0, 0, 1), new Vector3(0, -1, 0)),
                CubemapFace.NegativeY => (new Vector3(1, 0, 0), new Vector3(0, 0, -1), new Vector3(0, 1, 0)),
                CubemapFace.PositiveZ => (new Vector3(1, 0, 0), new Vector3(0, -1, 0), new Vector3(0, 0, -1)),
                CubemapFace.NegativeZ => (new Vector3(-1, 0, 0), new Vector3(0, -1, 0), new Vector3(0, 0, 1)),
                _ => default,
            };
            if (axes.x == Vector3.zero) return false;
            var world = light.localToWorldMatrix;
            var position = new Vector3(world.m03, world.m13, world.m23);
            viewMatrix = new Matrix4x4(
                new Vector4(axes.x.x, axes.y.x, axes.z.x, 0f),
                new Vector4(axes.x.y, axes.y.y, axes.z.y, 0f),
                new Vector4(axes.x.z, axes.y.z, axes.z.z, 0f),
                new Vector4(-Vector3.Dot(axes.x, position), -Vector3.Dot(axes.y, position), -Vector3.Dot(axes.z, position), 1f));
            projMatrix = Matrix4x4.PerspectiveDoublePrecision(90f + fovBias, 1f, near, light.range * 1.01f);
            SetFrustumCulling(ref shadowSplitData, projMatrix * viewMatrix, near);
            // The culling matrix keeps the face's vertical axis upright (the view above turns it
            // for the cube map), and on Vulkan also turns its depth axis: measured,
            // tests/projects/brg local_shadows on OpenGL Core and Vulkan only (a spot light's is
            // the same on both); that it follows the reversed depth, not another device property,
            // is assumed (other devices are unmeasured).
            shadowSplitData.cullingMatrix = (SystemInfo.usesReversedZBuffer ? s_FlipYZ : s_FlipY) * shadowSplitData.cullingMatrix;
            return true;
        }

        static readonly Matrix4x4 s_FlipY = Matrix4x4.Scale(new Vector3(1f, -1f, 1f)), s_FlipYZ = Matrix4x4.Scale(new Vector3(1f, -1f, -1f));

        /// <summary>A visible point or spot light of the given type and its shadow near plane.</summary>
        bool LocalLight(int activeLightIndex, LightType type, out VisibleLight light, out float near)
        {
            light = Data != null && activeLightIndex >= 0 && activeLightIndex < Data.Lights.Length ? Data.Lights[activeLightIndex] : default;
            near = light.light != null ? light.light.shadowNearPlane : 0.2f;
            return light.lightType == type && light.range > 0f;
        }

        static void SetFrustumCulling(ref ShadowSplitData split, Matrix4x4 worldToProjection, float near)
        {
            Span<Plane> planes = stackalloc Plane[6];
            Camera.FrustumPlanes(in worldToProjection, planes);
            split.cullingPlaneCount = planes.Length;
            for (int i = 0; i < planes.Length; i++) split.SetCullingPlane(i, planes[i]);
            split.cullingSphere = new Vector4(0f, 0f, 0f, float.NegativeInfinity);
            split.cullingNearPlane = near;
            // The light's own projection by view (measured: tests/projects/brg local_shadows, a
            // spot light and a point light's six faces through their light cullings).
            split.cullingMatrix = worldToProjection;
        }

        /// <summary>
        /// A directional light's cascade: as the Editor computes it (measured in
        /// tests/projects/urp, ShadowMatrixProbe). The shadow distance's slice covers the share
        /// <see cref="ShadowSliceShare"/> of the view frustum; cascades split it by the ratios. A
        /// cascade's culling sphere is the bounding sphere of its part of the slice (from the
        /// previous split). The light's camera looks along the light from 1.2 radii before the sphere's center,
        /// snapped to whole texels across, with an orthographic size of the radius (plus 5 texels
        /// each side with several cascades), far at 2.3 radii and near at 0.1 radii minus ten times
        /// the near plane offset (measured: tests/projects/urp with an offset of 3, tests/projects/brg
        /// with URP's 0.2, through the cascades' culling matrices; a negative offset is taken as none,
        /// unmeasured).
        /// </summary>
        public bool ComputeDirectionalShadowMatricesAndCullingPrimitives(int activeLightIndex, int splitIndex, int splitCount, Vector3 splitRatio, int shadowResolution,
            float shadowNearPlaneOffset, out Matrix4x4 viewMatrix, out Matrix4x4 projMatrix, out ShadowSplitData shadowSplitData)
        {
            ThrowIfInvalid();
            viewMatrix = projMatrix = Matrix4x4.identity;
            shadowSplitData = default;
            var data = Data;
            if (data == null || data.Camera == null || activeLightIndex < 0 || activeLightIndex >= data.Lights.Length) return false;
            var visible = data.Lights[activeLightIndex];
            if (visible.lightType != LightType.Directional) return false;
            var parameters = data.Parameters;
            if (!DirectionalShadowSlice(data.Camera, visible.localToWorldMatrix, splitIndex, splitCount, splitRatio, shadowResolution,
                parameters.shadowDistance, out viewMatrix, out projMatrix, out var sphere, out float cullingNear,
                conservative: parameters.conservativeEnclosingSphere, iterations: parameters.numIterationsEnclosingSphere,
                nearPlaneOffset: shadowNearPlaneOffset, sliceNearOffset: parameters.shadowNearPlaneOffset)) return false;
            shadowSplitData.cullingSphere = sphere;
            shadowSplitData.cullingNearPlane = cullingNear;
            shadowSplitData.cullingMatrix = projMatrix * viewMatrix;
            CasterCullingPlanes(ref parameters, data.Camera, cullingNear, sphere, ((Vector3)visible.localToWorldMatrix.GetColumn(2)).normalized, ref shadowSplitData);
            return true;
        }

        /// <summary>
        /// A directional cascade's caster culling planes: of the view slice's six planes (the
        /// culling planes, left, right, bottom, top, near and far), the ones facing against the
        /// light, then for each edge between one of those and one facing the light the plane
        /// through the edge along the light, turned towards the slice's middle, at most
        /// <see cref="ShadowSplitData.maximumCullingPlaneCount"/>. The slice reaches the culling
        /// sphere's far side or the shadow distance, whichever is nearer; its near plane is the
        /// culling plane moved back by the cascade's near plane (so from the second cascade on it
        /// lies behind the camera). Matches the Unity 6000.0.71f1 Editor, tests/projects/brg
        /// shadows (two cascades, eight planes each).
        /// </summary>
        internal static void CasterCullingPlanes(ref ScriptableCullingParameters parameters, Camera camera, float cullingNear, Vector4 sphere, Vector3 light,
            ref ShadowSplitData split) =>
            CasterCullingPlanes(ref parameters, camera.transform.position, camera.nearClipPlane, cullingNear, sphere, light, ref split);

        internal static void CasterCullingPlanes(ref ScriptableCullingParameters parameters, Vector3 eye, float cameraNearClip, float cullingNear, Vector4 sphere, Vector3 light,
            ref ShadowSplitData split)
        {
            Span<Plane> planes = stackalloc Plane[6];
            for (int i = 0; i < planes.Length; i++) planes[i] = parameters.StoredCullingPlane(i);
            var center = new Vector3(sphere.x, sphere.y, sphere.z);
            float depth = Math.Abs(Vector3.Dot(center - eye, planes[FarPlane].normal));
            float far = Math.Min(parameters.shadowDistance, depth + sphere.w);
            planes[NearPlane].distance += cullingNear - cameraNearClip;
            planes[FarPlane].distance = -Vector3.Dot(planes[FarPlane].normal, eye) + far;
            Span<Vector3> corners = stackalloc Vector3[8];
            var middle = Vector3.zero;
            for (int i = 0; i < 8; i++)
            {
                int c = s_SliceCorners[i];
                corners[i] = Intersection(planes[c & 0xf], planes[(c >> 4) & 0xf], planes[c >> 8]);
                middle += corners[i];
            }
            middle *= 0.125f;
            Span<Plane> result = stackalloc Plane[ShadowSplitData.maximumCullingPlaneCount];
            int count = Unbound.Runtime.ShadowCasterCulling.SweepTowardLight(planes, corners, s_SliceEdges, middle, light, false, result);
            split.cullingPlaneCount = count;
            for (int i = 0; i < count; i++) split.SetCullingPlane(i, result[i]);
        }

        const int NearPlane = 4, FarPlane = 5;

        /// <summary>The slice's corners, each the three planes it lies on (4 bits each: near or far,
        /// right or left, bottom or top): the near ones, then the far ones, round the slice.</summary>
        static readonly int[] s_SliceCorners = { 0x214, 0x314, 0x304, 0x204, 0x215, 0x315, 0x305, 0x205 };

        /// <summary>The slice's edges, each its two corners and its two planes (4 bits each), in the
        /// Editor's order: round the near face, round the far face, then from near to far.</summary>
        static readonly int[] s_SliceEdges =
        {
            0x1410, 0x3421, 0x0432, 0x2403, 0x1554, 0x3565, 0x0576, 0x2547, 0x1240, 0x3151, 0x0362, 0x2073,
        };

        /// <summary>The point on three planes.</summary>
        static Vector3 Intersection(in Plane a, in Plane b, in Plane c)
        {
            var bc = Vector3.Cross(b.normal, c.normal);
            float det = Vector3.Dot(a.normal, bc);
            return -(a.distance * bc + b.distance * Vector3.Cross(c.normal, a.normal) + c.distance * Vector3.Cross(a.normal, b.normal)) / det;
        }

        /// <summary>A directional light's shadow cascade (see
        /// <see cref="ComputeDirectionalShadowMatricesAndCullingPrimitives"/>; the built-in pipeline's
        /// cascades share this fit for perspective cameras; orthographic cameras use one map,
        /// tests/projects/lines shadowCascade.*): its
        /// view and projection, culling sphere and near plane.</summary>
        internal static bool DirectionalShadowSlice(Camera camera, Matrix4x4 lightLocalToWorld, int splitIndex, int splitCount, Vector3 splitRatio,
            int shadowResolution, float distance, out Matrix4x4 viewMatrix, out Matrix4x4 projMatrix, out Vector4 cullingSphere, out float cullingNear,
            bool conservative = false, int iterations = 0, float nearPlaneOffset = BuiltInNearPlaneOffset,
            float sliceNearOffset = 0f)
        {
            if (camera == null)
            {
                viewMatrix = projMatrix = Matrix4x4.identity;
                cullingSphere = default;
                cullingNear = 0f;
                return false;
            }
            return DirectionalShadowSlice(camera.projectionMatrix, camera.cameraToWorldMatrix, camera.orthographic, camera.fieldOfView,
                camera.nearClipPlane, camera.farClipPlane, lightLocalToWorld, splitIndex, splitCount, splitRatio, shadowResolution, distance,
                out viewMatrix, out projMatrix, out cullingSphere, out cullingNear, conservative, iterations, nearPlaneOffset, sliceNearOffset);
        }

        internal static bool DirectionalShadowSlice(Unbound.Runtime.FrameBuilder.CameraContext context, Matrix4x4 lightLocalToWorld, int splitIndex, int splitCount, Vector3 splitRatio,
            int shadowResolution, float distance, out Matrix4x4 viewMatrix, out Matrix4x4 projMatrix, out Vector4 cullingSphere, out float cullingNear,
            bool conservative = false, int iterations = 0, float nearPlaneOffset = BuiltInNearPlaneOffset,
            float sliceNearOffset = 0f)
        {
            if (context == null)
            {
                viewMatrix = projMatrix = Matrix4x4.identity;
                cullingSphere = default;
                cullingNear = 0f;
                return false;
            }
            return DirectionalShadowSlice(context.Projection, context.CameraToWorld, context.Orthographic, context.FieldOfView,
                context.NearClip, context.FarClip, lightLocalToWorld, splitIndex, splitCount, splitRatio, shadowResolution, distance,
                out viewMatrix, out projMatrix, out cullingSphere, out cullingNear, conservative, iterations, nearPlaneOffset, sliceNearOffset);
        }

        static bool DirectionalShadowSlice(in Matrix4x4 projectionMatrix, in Matrix4x4 cameraToWorldMatrix, bool orthographic, float fieldOfView,
            float near, float far, Matrix4x4 lightLocalToWorld, int splitIndex, int splitCount, Vector3 splitRatio,
            int shadowResolution, float distance, out Matrix4x4 viewMatrix, out Matrix4x4 projMatrix, out Vector4 cullingSphere, out float cullingNear,
            bool conservative, int iterations, float nearPlaneOffset, float sliceNearOffset)
        {
            viewMatrix = projMatrix = Matrix4x4.identity;
            cullingSphere = default;
            cullingNear = 0f;
            if (splitCount < 1 || splitIndex < 0 || splitIndex >= splitCount || shadowResolution <= 0) return false;
            if (distance <= near) return false;
            var inverseProjection = Matrix4x4.Inverse(projectionMatrix);
            // The share of the view frustum (from its near plane) the shadow distance's slice
            // covers; conservative enclosing spheres (ScriptableCullingParameters, URP's asset asks
            // for them) bound the view out to the shadow distance itself.
            float share = ShadowSliceShare(orthographic, fieldOfView, near, far, in inverseProjection, distance, sliceNearOffset, conservative, out float from);
            float Ratio(int i) => i >= splitCount - 1 ? 1f : i switch { 0 => splitRatio.x, 1 => splitRatio.y, _ => splitRatio.z };
            // Every cascade bounds its own part of the slice, from the previous split (measured:
            // tests/projects/lighting's globals for the built-in pipeline, tests/projects/urp
            // slice-shares' orthographic and narrow cameras, whose spheres do not reach the far
            // rectangle's, for a scriptable one).
            float fromRatio = splitIndex > 0 ? Ratio(splitIndex - 1) : 0f;
            float toRatio = Ratio(splitIndex);
            var sphere = conservative
                ? ConservativeSliceSphere(in cameraToWorldMatrix, far, in inverseProjection, fromRatio, toRatio, share, iterations)
                : SliceSphere(in cameraToWorldMatrix, far, in inverseProjection, fromRatio, toRatio, share);
            float radius = sphere.w;
            float half = splitCount > 1 ? radius * (1f + 10f / shadowResolution) : radius;
            float texel = 2f * half / shadowResolution;
            var rotation = lightLocalToWorld;
            Vector3 right = ((Vector3)rotation.GetColumn(0)).normalized, up = ((Vector3)rotation.GetColumn(1)).normalized, forward = ((Vector3)rotation.GetColumn(2)).normalized;
            var center = new Vector3(sphere.x, sphere.y, sphere.z);
            float u = Vector3.Dot(center, right), v = Vector3.Dot(center, up), w = Vector3.Dot(center, forward);
            u = (float)Math.Truncate(u / texel) * texel;
            v = (float)Math.Truncate(v / texel) * texel;
            var eye = u * right + v * up + (w - 1.2f * radius) * forward;
            viewMatrix = new Matrix4x4(
                new Vector4(right.x, up.x, -forward.x, 0f),
                new Vector4(right.y, up.y, -forward.y, 0f),
                new Vector4(right.z, up.z, -forward.z, 0f),
                new Vector4(-Vector3.Dot(right, eye), -Vector3.Dot(up, eye), Vector3.Dot(forward, eye), 1f));
            float zNear = 0.1f * radius - 10f * Math.Max(nearPlaneOffset, 0f), zFar = 2.3f * radius;
            projMatrix = Matrix4x4.Ortho(-half, half, -half, half, zNear, zFar);
            cullingSphere = sphere;
            // The culling starts where the cascade's part of the slice does, counted from `from`, the
            // near plane less the culling parameters' offset (tests/projects/urp slice-shares).
            cullingNear = from + (far - from) * (fromRatio * share);
            return true;
        }

        /// <summary>The near plane offset the built-in pipeline's cascades keep: 0.1 radii minus 30, as
        /// a scriptable pipeline's with an offset of 3 (whether the built-in pipeline derives it from
        /// Light.shadowNearPlane is not measured).</summary>
        internal const float BuiltInNearPlaneOffset = 3f;

        /// <summary>
        /// The share of the view frustum, from its near plane to its far one, that the shadow
        /// distance's slice covers: (d − e)·s / (f − e), with d the shadow distance, f the far plane
        /// and e the near plane less <paramref name="nearOffset"/> (a scriptable pipeline's culling
        /// parameters' shadowNearPlaneOffset, the built-in pipeline's none). s is 1 for conservative
        /// enclosing spheres; else, with L the length of the frustum's far corner ray per unit of
        /// view depth (from the projection inverted in single precision) and o the sphere offset
        /// (<see cref="ShadowSphereOffset"/>), s = (o + √(o² + L²(1 − o)² − L²o²)) / L², and 1 for a
        /// projection whose far corner lies at infinity. Matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/urp ShadowMatrixProbe (fields of view 30–90, aspects 0.5–1.8, near planes
        /// 0.3 and 2) and slice-shares (orthographic cameras, fields of view 20 and 170, far planes
        /// 50 and 200, offsets 5 and -2 with and without conservative spheres).
        /// </summary>
        internal static float ShadowSliceShare(Camera camera, float distance, float nearOffset, bool conservative, out float from)
        {
            var inverse = conservative ? default : Matrix4x4.Inverse(camera.projectionMatrix);
            return ShadowSliceShare(camera.orthographic, camera.fieldOfView, camera.nearClipPlane, camera.farClipPlane, in inverse, distance, nearOffset, conservative, out from);
        }

        static float ShadowSliceShare(bool orthographic, float fieldOfView, float near, float far, in Matrix4x4 inverse, float distance, float nearOffset, bool conservative, out float from)
        {
            from = near - nearOffset;
            float s = 1f;
            if (!conservative)
            {
                float w = inverse.m30 + inverse.m31 + inverse.m32 + inverse.m33;
                if (Math.Abs(w) > FarCornerEpsilon)
                {
                    float scale = 1f / w;
                    float x = (inverse.m00 + inverse.m01 + inverse.m02 + inverse.m03) * scale;
                    float y = (inverse.m10 + inverse.m11 + inverse.m12 + inverse.m13) * scale;
                    float z = scale * (inverse.m20 + inverse.m21 + inverse.m22 + inverse.m23);
                    float length = MathF.Sqrt(z * z + (y * y + x * x)) / far;
                    float squared = length * length;
                    float o = ShadowSphereOffset(orthographic, fieldOfView);
                    float rest = 1f - o;
                    s = (o + MathF.Sqrt(o * o + (squared * rest * rest - squared * o * o))) / squared;
                }
            }
            return (distance - from) * s / (far - from);
        }

        /// <summary>Below this the projection's far corner lies at infinity.</summary>
        const float FarCornerEpsilon = 1e-7f;

        /// <summary>The sphere offset of a camera's shadow slice: 0.4 for an orthographic camera,
        /// else 0.4·(1 − fov/180) with the vertical field of view in degrees, 0 from 180° on.</summary>
        static float ShadowSphereOffset(bool orthographic, float fieldOfView)
        {
            const float MaximumOffset = 0.4f;
            if (orthographic) return MaximumOffset;
            float share = fieldOfView / -180f + 1f;
            return share < 0f ? 0f : Math.Min(share, 1f) * MaximumOffset;
        }

        /// <summary>The eight view-space corners of a cascade's frustum slice from split ratios
        /// <paramref name="from"/> to <paramref name="to"/> of the shadow frustum share, from the
        /// camera's projection inverted in single precision (near face then far face, each
        /// left-bottom, right-bottom, right-top, left-top). When a custom projection places the far
        /// plane at infinity (<c>|v.w| &lt;= FarCornerEpsilon</c>), each far corner is reconstructed
        /// along its view ray at <paramref name="farClip"/> (unmeasured against the Editor).</summary>
        static void FrustumSlicePoints(in Matrix4x4 inverse, float farClip, float from, float to, float share, Span<Vector3> points)
        {
            Span<Vector3> frustum = stackalloc Vector3[8];
            for (int i = 0; i < 8; i++)
            {
                int corner = i & 3;
                var clip = new Vector4(corner == 0 || corner == 3 ? -1f : 1f, corner < 2 ? -1f : 1f, i < 4 ? -1f : 1f, 1f);
                var v = inverse * clip;
                if (Math.Abs(v.w) > FarCornerEpsilon)
                    frustum[i] = new Vector3(v.x, v.y, v.z) / v.w;
                else if (i >= 4 && Math.Abs(v.z) > FarCornerEpsilon)
                    frustum[i] = new Vector3(v.x, v.y, v.z) * (-farClip / v.z);
                else
                    frustum[i] = i >= 4 ? frustum[i - 4] : Vector3.zero;
            }
            float t0 = from * share, t1 = to * share;
            for (int i = 0; i < 4; i++)
            {
                points[i] = frustum[i] * (1f - t0) + frustum[i + 4] * t0;
                points[i + 4] = frustum[i] * (1f - t1) + frustum[i + 4] * t1;
            }
        }

        /// <summary>
        /// A conservative enclosing sphere of a cascade's view slice, from the split ratios
        /// <paramref name="from"/> to <paramref name="to"/> of the view up to the shadow distance (the
        /// frustum's <paramref name="share"/>, <see cref="ShadowSliceShare"/>):
        /// the slice's corners lie between the view frustum's (from its projection inverted in
        /// single precision), near ones then far ones, each left-bottom, right-bottom, right-top,
        /// left-top. The sphere starts around their mean through the farthest; each of
        /// <paramref name="iterations"/> rounds shrinks it (from 0.7 of the size up to the whole)
        /// and grows it again over the corners from a corner one further on, and the smallest is
        /// kept. Matches the Unity 6000.0.71f1 Editor, tests/projects/brg shadows.
        /// </summary>
        internal static Vector4 ConservativeSliceSphere(Camera camera, float from, float to, float share, int iterations)
        {
            var inverse = Matrix4x4.Inverse(camera.projectionMatrix);
            var cameraToWorld = camera.cameraToWorldMatrix;
            return ConservativeSliceSphere(in cameraToWorld, camera.farClipPlane, in inverse, from, to, share, iterations);
        }

        static Vector4 ConservativeSliceSphere(in Matrix4x4 cameraToWorld, float farClip, in Matrix4x4 inverse, float from, float to, float share, int iterations)
        {
            Span<Vector3> points = stackalloc Vector3[8];
            FrustumSlicePoints(in inverse, farClip, from, to, share, points);
            var center = (points[0] + points[1] + points[2] + points[3] + points[4] + points[5] + points[6] + points[7]) * 0.125f;
            float radius = 0f;
            for (int i = 0; i < 8; i++) radius = Math.Max(radius, (points[i] - center).magnitude);
            var best = center;
            float bestRadius = radius;
            float scale = 0.7f, step = 0.3f / (iterations - 1);
            for (int round = 0; round < iterations; round++)
            {
                radius *= scale;
                for (int i = 0; i < 8; i++)
                {
                    var offset = points[(round + i) & 7] - center;
                    float d = offset.magnitude;
                    if (radius < d)
                    {
                        float grown = (radius + d) * 0.5f;
                        center += offset * ((grown - radius) / d);
                        radius = grown;
                    }
                }
                if (radius < bestRadius)
                {
                    bestRadius = radius;
                    best = center;
                }
                scale += step;
            }
            // The centre's coordinates are kept within a million units (no probe reaches the limit).
            const float Bound = 1e6f;
            best = new Vector3(Mathf.Clamp(best.x, -Bound, Bound), Mathf.Clamp(best.y, -Bound, Bound), Mathf.Clamp(best.z, -Bound, Bound));
            var world = cameraToWorld.MultiplyPoint(best);
            return new Vector4(world.x, world.y, world.z, bestRadius);
        }

        /// <summary>The enclosing sphere of a cascade's frustum slice from its eight view-space
        /// corners: the far-face or near-face sphere when it encloses the opposite face, else the
        /// equal-radius sphere along the segment between <c>nearCenter</c> and <c>farCenter</c>
        /// (bounded by the eight-point centroid sphere), transformed to world space. Matches the
        /// Unity 6000.0.71f1 Editor on symmetric perspective and orthographic cameras
        /// (tests/projects/lighting and tests/projects/urp); asymmetric and oblique projections are
        /// unmeasured and stay mirror-symmetric and bounded by the centroid sphere.</summary>
        internal static Vector4 SliceSphere(Camera camera, float from, float to, float share)
        {
            var inverse = Matrix4x4.Inverse(camera.projectionMatrix);
            var cameraToWorld = camera.cameraToWorldMatrix;
            return SliceSphere(in cameraToWorld, camera.farClipPlane, in inverse, from, to, share);
        }

        static Vector4 SliceSphere(in Matrix4x4 cameraToWorld, float farClip, in Matrix4x4 inverse, float from, float to, float share)
        {
            Span<Vector3> points = stackalloc Vector3[8];
            FrustumSlicePoints(in inverse, farClip, from, to, share, points);
            Vector3 center;
            float radius;
            var farCenter = (points[4] + points[5] + points[6] + points[7]) * 0.25f;
            float farR2 = MaxSquaredDistance(points.Slice(4, 4), farCenter);
            if (MaxSquaredDistance(points.Slice(0, 4), farCenter) <= farR2)
            {
                center = farCenter;
                radius = MathF.Sqrt(Math.Max(0f, farR2));
            }
            else
            {
                var nearCenter = (points[0] + points[1] + points[2] + points[3]) * 0.25f;
                float nearR2 = MaxSquaredDistance(points.Slice(0, 4), nearCenter);
                if (MaxSquaredDistance(points.Slice(4, 4), nearCenter) <= nearR2)
                {
                    center = nearCenter;
                    radius = MathF.Sqrt(Math.Max(0f, nearR2));
                }
                else
                {
                    SliceAxisSphere(nearCenter, nearR2, farCenter, farR2, points, out center, out radius);
                }
            }
            var world = cameraToWorld.MultiplyPoint(center);
            return new Vector4(world.x, world.y, world.z, radius);
        }

        static float MaxSquaredDistance(ReadOnlySpan<Vector3> points, Vector3 center)
        {
            float maxR2 = 0f;
            for (int i = 0; i < points.Length; i++)
            {
                float d2 = (points[i] - center).sqrMagnitude;
                if (d2 > maxR2) maxR2 = d2;
            }
            return maxR2;
        }

        static void SliceAxisSphere(Vector3 nearCenter, float nearR2, Vector3 farCenter, float farR2,
            ReadOnlySpan<Vector3> points, out Vector3 center, out float radius)
        {
            var centroid = (nearCenter + farCenter) * 0.5f;
            float centroidR2 = MaxSquaredDistance(points, centroid);
            double dx = farCenter.x - (double)nearCenter.x;
            double dy = farCenter.y - (double)nearCenter.y;
            double dz = farCenter.z - (double)nearCenter.z;
            double axisLen2 = dx * dx + dy * dy + dz * dz;
            if (axisLen2 > 0.0)
            {
                double t = Math.Clamp(0.5 + ((double)farR2 - nearR2) / (2.0 * axisLen2), 0.0, 1.0);
                var candidate = new Vector3(
                    (float)(nearCenter.x + t * dx),
                    (float)(nearCenter.y + t * dy),
                    (float)(nearCenter.z + t * dz));
                if (float.IsFinite(candidate.x) && float.IsFinite(candidate.y) && float.IsFinite(candidate.z))
                {
                    float r2 = MaxSquaredDistance(points, candidate);
                    if (float.IsFinite(r2) && r2 <= centroidR2)
                    {
                        center = candidate;
                        radius = MathF.Sqrt(Math.Max(0f, r2));
                        return;
                    }
                }
            }
            center = centroid;
            radius = MathF.Sqrt(Math.Max(0f, centroidR2));
        }

        [global::System.Diagnostics.Conditional("ENABLE_UNITY_COLLECTIONS_CHECKS")]
        internal void Validate() => ThrowIfInvalid();

        public bool Equals(CullingResults other) => ptr == other.ptr;
        public override bool Equals(object obj) => obj is CullingResults other && Equals(other);
        public override int GetHashCode() => ptr.GetHashCode();
        public static bool operator ==(CullingResults left, CullingResults right) => left.Equals(right);
        public static bool operator !=(CullingResults left, CullingResults right) => !left.Equals(right);
    }

    public partial struct ShadowSplitData : IEquatable<ShadowSplitData>
    {
        public static readonly int maximumCullingPlaneCount = 10;

        int m_CullingPlaneCount;
        Plane m_Plane0, m_Plane1, m_Plane2, m_Plane3, m_Plane4, m_Plane5, m_Plane6, m_Plane7, m_Plane8, m_Plane9;
        Vector4 m_CullingSphere;
        float m_ShadowCascadeBlendCullingFactor;
        float m_CullingNearPlane;
        Matrix4x4 m_CullingMatrix;

        public int cullingPlaneCount
        {
            get => m_CullingPlaneCount;
            set
            {
                if (value < 0 || value > 10) throw new ArgumentException("Value should range from 0 to 10.");
                m_CullingPlaneCount = value;
            }
        }

        public Vector4 cullingSphere { get => m_CullingSphere; set => m_CullingSphere = value; }
        public Matrix4x4 cullingMatrix { get => m_CullingMatrix; set => m_CullingMatrix = value; }
        public float cullingNearPlane { get => m_CullingNearPlane; set => m_CullingNearPlane = value; }

        public float shadowCascadeBlendCullingFactor
        {
            get => m_ShadowCascadeBlendCullingFactor;
            set
            {
                if (value < 0f || value > 1f) throw new ArgumentException($"Value should range from 0 to 1, but was {value}.");
                m_ShadowCascadeBlendCullingFactor = value;
            }
        }

        public unsafe Plane GetCullingPlane(int index)
        {
            if (index < 0 || index >= m_CullingPlaneCount) throw new ArgumentException("index", $"Index should be at least 0 and less than cullingPlaneCount ({m_CullingPlaneCount}).");
            fixed (Plane* p = &m_Plane0) return p[index];
        }

        public unsafe void SetCullingPlane(int index, Plane plane)
        {
            if (index < 0 || index >= m_CullingPlaneCount) throw new ArgumentException("index", $"Index should be at least 0 and less than cullingPlaneCount ({m_CullingPlaneCount}).");
            fixed (Plane* p = &m_Plane0) p[index] = plane;
        }

        public bool Equals(ShadowSplitData other) =>
            m_CullingPlaneCount == other.m_CullingPlaneCount && m_CullingSphere == other.m_CullingSphere
            && m_ShadowCascadeBlendCullingFactor == other.m_ShadowCascadeBlendCullingFactor && m_CullingNearPlane == other.m_CullingNearPlane
            && m_CullingMatrix == other.m_CullingMatrix;
        public override bool Equals(object obj) => obj is ShadowSplitData other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(m_CullingPlaneCount, m_CullingSphere, m_ShadowCascadeBlendCullingFactor, m_CullingNearPlane, m_CullingMatrix);
        public static bool operator ==(ShadowSplitData left, ShadowSplitData right) => left.Equals(right);
        public static bool operator !=(ShadowSplitData left, ShadowSplitData right) => !left.Equals(right);
    }

    /// <summary>A global shader keyword: one of the engine's built-in keywords, or one made by
    /// <see cref="Create"/> or by enabling a keyword by name. Shaders' declarations make no global
    /// keywords (canonical tests/projects/shaderkeywords global.*). For a release whose registry is
    /// not measured every name is one (see <see cref="Shader.GlobalKeywordIndex"/>).</summary>
    public readonly partial struct GlobalKeyword
    {
        internal readonly string m_Name;
        internal readonly uint m_Index;

        /// <summary>An existing global keyword; for another name an error is logged and the keyword
        /// stands for nothing (canonical global.ctor.log).</summary>
        public GlobalKeyword(string name)
        {
            m_Name = name;
            m_Index = Shader.GlobalKeywordIndex(name);
            if (m_Index == uint.MaxValue && Unbound.Runtime.Compat.BuiltinGlobalKeywords != null)
                UnityEngine.Debug.LogError("Global keyword " + name + " doesn't exist.");
        }

        GlobalKeyword(string name, uint index)
        {
            m_Name = name;
            m_Index = index;
        }

        /// <summary>A keyword of the registry (no error).</summary>
        internal static GlobalKeyword Existing(string name) => new GlobalKeyword(name, Shader.GlobalKeywordIndex(name));

        public string name => m_Name;

        /// <summary>The global keyword by the name, made when there is none (canonical
        /// global.create.*).</summary>
        public static GlobalKeyword Create(string name) => new GlobalKeyword(name, Shader.RegisterGlobalKeyword(name));

        public override string ToString() => m_Name;
    }

    /// <summary>A shader's (or compute shader's) keyword space: the keywords it declares, in the
    /// order Unity lists them (see <see cref="Unbound.Runtime.ShaderDeclarations"/>). When the host
    /// does not know them, the space answers by name as before declarations were read: every
    /// non-empty name is in it, and it lists nothing.</summary>
    public readonly partial struct LocalKeywordSpace : IEquatable<LocalKeywordSpace>
    {
        readonly IntPtr m_KeywordSpace;

        internal LocalKeywordSpace(int id) => m_KeywordSpace = (IntPtr)id;

        internal bool IsInitialized => m_KeywordSpace != IntPtr.Zero;

        /// <summary>The declarations of the shader or compute shader the space is, when its keywords
        /// are known (they may be known and none); null when they are not.</summary>
        internal Unbound.Runtime.ShaderDeclarations Declarations
        {
            get
            {
                if (!IsInitialized) return null;
                var d = Unbound.Runtime.ObjectRegistry.FindById((int)m_KeywordSpace) switch
                {
                    Shader shader => Unbound.Runtime.ShaderDeclarations.Of(shader),
                    ComputeShader compute => Unbound.Runtime.ShaderDeclarations.OfCompute(compute),
                    _ => null,
                };
                return d != null && d.KeywordsKnown ? d : null;
            }
        }

        internal int IndexOf(string name) => Declarations?.IndexOf(name) ?? -1;

        /// <summary>Whether the space has the keyword (unknown declarations: every non-empty name).</summary>
        internal bool Has(string name) => Declarations is Unbound.Runtime.ShaderDeclarations d ? d.IndexOf(name) >= 0 : !string.IsNullOrEmpty(name);

        public LocalKeyword[] keywords
        {
            get
            {
                var d = Declarations;
                if (d == null)
                {
                    Unbound.Runtime.Stubs.Ignored("LocalKeywordSpace.keywords", "is empty: the shader's keyword declarations are not known");
                    return Array.Empty<LocalKeyword>();
                }
                var list = new LocalKeyword[d.Keywords.Count];
                for (int i = 0; i < list.Length; i++) list[i] = new LocalKeyword(this, d.Keywords[i].Name, i);
                return list;
            }
        }

        public string[] keywordNames
        {
            get
            {
                var d = Declarations;
                if (d == null)
                {
                    Unbound.Runtime.Stubs.Ignored("LocalKeywordSpace.keywordNames", "is empty: the shader's keyword declarations are not known");
                    return Array.Empty<string>();
                }
                var names = new string[d.Keywords.Count];
                for (int i = 0; i < names.Length; i++) names[i] = d.Keywords[i].Name;
                return names;
            }
        }

        public uint keywordCount
        {
            get
            {
                var d = Declarations;
                if (d != null) return (uint)d.Keywords.Count;
                Unbound.Runtime.Stubs.Ignored("LocalKeywordSpace.keywordCount", "is 0: the shader's keyword declarations are not known");
                return 0;
            }
        }

        /// <summary>The keyword by name; not valid when the space does not declare it.</summary>
        public LocalKeyword FindKeyword(string name) => new LocalKeyword(this, name, IndexOf(name));

        public override bool Equals(object o) => o is LocalKeywordSpace other && Equals(other);
        public bool Equals(LocalKeywordSpace rhs) => m_KeywordSpace == rhs.m_KeywordSpace;
        public static bool operator ==(LocalKeywordSpace lhs, LocalKeywordSpace rhs) => lhs.Equals(rhs);
        public static bool operator !=(LocalKeywordSpace lhs, LocalKeywordSpace rhs) => !lhs.Equals(rhs);
        public override int GetHashCode() => m_KeywordSpace.GetHashCode();
    }

    /// <summary>A keyword of a shader's or compute shader's keyword space.</summary>
    public readonly partial struct LocalKeyword : IEquatable<LocalKeyword>
    {
        internal readonly LocalKeywordSpace m_SpaceInfo;
        internal readonly string m_Name;
        internal readonly uint m_Index;

        internal LocalKeyword(LocalKeywordSpace space, string name, int index)
        {
            m_SpaceInfo = space;
            m_Name = name;
            m_Index = index < 0 ? uint.MaxValue : (uint)index;
        }

        /// <summary>The shader's keyword by name (canonical local.construct: an error for a null
        /// shader, which then throws, and for a name a known space does not declare).</summary>
        public LocalKeyword(Shader shader, string name)
        {
            if (shader == null)
            {
                // Then the native side's null reference (canonical local.ctor(null shader).exception).
                UnityEngine.Debug.LogError("Cannot initialize a LocalKeyword with a null Shader.");
                throw new NullReferenceException("Object reference not set to an instance of an object");
            }
            m_SpaceInfo = shader.keywordSpace;
            m_Name = name;
            int index = m_SpaceInfo.IndexOf(name);
            m_Index = index < 0 ? uint.MaxValue : (uint)index;
            if (index < 0 && m_SpaceInfo.Declarations != null) UnityEngine.Debug.LogError("Local keyword " + name + " doesn't exist in the shader.");
        }

        public LocalKeyword(ComputeShader shader, string name)
        {
            if (shader == null)
            {
                // Then the native side's null reference (canonical local.ctor(null shader).exception).
                UnityEngine.Debug.LogError("Cannot initialize a LocalKeyword with a null ComputeShader.");
                throw new NullReferenceException("Object reference not set to an instance of an object");
            }
            m_SpaceInfo = shader.keywordSpace;
            m_Name = name;
            int index = m_SpaceInfo.IndexOf(name);
            m_Index = index < 0 ? uint.MaxValue : (uint)index;
            if (index < 0 && m_SpaceInfo.Declarations != null) UnityEngine.Debug.LogError("Local keyword " + name + " doesn't exist in the compute shader.");
        }

        /// <summary>Its declaration in a known space (null: not declared, or not known).</summary>
        Unbound.Runtime.DeclaredKeyword? Declared
        {
            get
            {
                var d = m_SpaceInfo.Declarations;
                return d != null && m_Index < (uint)d.Keywords.Count && d.Keywords[(int)m_Index].Name == m_Name
                    ? d.Keywords[(int)m_Index] : (Unbound.Runtime.DeclaredKeyword?)null;
            }
        }

        public string name => m_Name;

        /// <summary>Whether it is a <c>dynamic_branch</c> keyword.</summary>
        public bool isDynamic
        {
            get
            {
                if (m_SpaceInfo.Declarations == null)
                {
                    Unbound.Runtime.Stubs.Ignored("LocalKeyword.isDynamic", "is false: the shader's keyword declarations are not known");
                    return false;
                }
                return Declared?.Dynamic ?? false;
            }
        }

        /// <summary>Whether global keyword state overrides it: declared global (not <c>_local</c>).</summary>
        public bool isOverridable
        {
            get
            {
                if (m_SpaceInfo.Declarations == null)
                {
                    Unbound.Runtime.Stubs.Ignored("LocalKeyword.isOverridable", "is false: the shader's keyword declarations are not known");
                    return false;
                }
                return Declared is Unbound.Runtime.DeclaredKeyword k && !k.Local;
            }
        }

        /// <summary>Whether its space declares it (canonical local.default: a keyword of no space
        /// logs "LocalKeyword not initialized."). Unknown declarations: every non-empty name.</summary>
        public bool isValid
        {
            get
            {
                if (!m_SpaceInfo.IsInitialized)
                {
                    UnityEngine.Debug.LogError("LocalKeyword not initialized.");
                    return false;
                }
                return m_SpaceInfo.Declarations == null ? !string.IsNullOrEmpty(m_Name) : Declared.HasValue;
            }
        }

        /// <summary>Built-in for the stereo keywords every shader's space starts with, user-defined
        /// for the declared ones, built-in sets such as the light pass keywords included (canonical
        /// *.space.keywords, for the measured release; otherwise user-defined).</summary>
        public ShaderKeywordType type =>
            Declared.HasValue && Unbound.Runtime.Compat.ImplicitShaderKeywords is string[] implicitKeywords && Array.IndexOf(implicitKeywords, m_Name) >= 0
                ? ShaderKeywordType.BuiltinDefault : ShaderKeywordType.UserDefined;

        public override string ToString() => m_Name;
        public override bool Equals(object o) => o is LocalKeyword other && Equals(other);
        public bool Equals(LocalKeyword rhs) => m_SpaceInfo == rhs.m_SpaceInfo && m_Name == rhs.m_Name;
        public static bool operator ==(LocalKeyword lhs, LocalKeyword rhs) => lhs.Equals(rhs);
        public static bool operator !=(LocalKeyword lhs, LocalKeyword rhs) => !lhs.Equals(rhs);
        public override int GetHashCode() => HashCode.Combine(m_SpaceInfo, m_Name);
    }

    /// <summary>
    /// What a scriptable pipeline renders through: it culls, makes renderer lists, executes command
    /// buffers and sets up cameras. Unbound records its work onto the rendering command stream as it
    /// is asked, so Submit has nothing left to send.
    /// </summary>
    public partial struct ScriptableRenderContext : IEquatable<ScriptableRenderContext>
    {
        IntPtr m_Ptr;

        /// <summary>Adds one more copy of the camera's UI geometry (its world space canvases and
        /// the screen space canvases that render with it) to the camera's cullings that follow in
        /// the pipeline's render: a Preview
        /// camera, whose cullings draw no canvases, draws them once, any other camera once more
        /// than it would. Null is taken and does nothing. Matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/emitgeometry and tests/projects/runtimeapis context.emit_geometry_*.</summary>
        public static void EmitGeometryForCamera(Camera camera) => Culling.EmitUI(camera);

        /// <summary>As <see cref="EmitGeometryForCamera"/> (with a Scene view camera it would show the
        /// Scene view's UI; Unbound has no Scene view): each call adds one more copy of the camera's
        /// UI geometry to its cullings that follow in the render (tests/projects/emitgeometry).</summary>
        public static void EmitWorldGeometryForSceneView(Camera cullingCamera) => Culling.EmitUI(cullingCamera);

        static int s_Next;
        static List<Camera> s_Cameras = new List<Camera>();
        static Camera s_Camera;
        static readonly List<Material> s_ProfilerDrawMaterials = new List<Material>();
        static IntPtr s_ProfilerContext;
        static int s_ProfilerDrawStart;

        internal static ScriptableRenderContext Begin(List<Camera> cameras = null)
        {
            s_Cameras = cameras ?? new List<Camera>();
            s_Camera = null;
            return new ScriptableRenderContext { m_Ptr = (IntPtr)(++s_Next) };
        }

        internal static RenderScope EnterRender(List<Camera> cameras, out ScriptableRenderContext context)
        {
            var scope = new RenderScope(s_Cameras, s_Camera, Culling.PushRender());
            context = Begin(cameras);
            return scope;
        }

        internal readonly struct RenderScope : IDisposable
        {
            readonly List<Camera> m_PreviousCameras;
            readonly Camera m_PreviousCamera;
            readonly List<(Camera Camera, int Count)> m_PreviousEmitting;

            internal RenderScope(List<Camera> previousCameras, Camera previousCamera, List<(Camera Camera, int Count)> previousEmitting)
            {
                m_PreviousCameras = previousCameras;
                m_PreviousCamera = previousCamera;
                m_PreviousEmitting = previousEmitting;
            }

            public void Dispose()
            {
                Culling.EndRender(m_PreviousEmitting);
                s_Cameras = m_PreviousCameras;
                s_Camera = m_PreviousCamera;
            }
        }

        /// <summary>The camera the last SetupCameraProperties set up.</summary>
        internal static Camera CurrentCamera => s_Camera;

        /// <summary>Clears static SRP camera and profiler draw state during Edit-startup domain
        /// reload so cameras set outside <see cref="EnterRender"/> (e.g. via
        /// <see cref="CommandBuffer.SetupCameraProperties"/>) cannot pin an unloading collectible
        /// domain.</summary>
        internal static void ClearDomainState()
        {
            s_Camera = null;
            s_Cameras = new List<Camera>();
            s_ProfilerContext = IntPtr.Zero;
            s_ProfilerDrawStart = 0;
            s_ProfilerDrawMaterials.Clear();
        }

        internal void GetCameras(List<Camera> results)
        {
            results.Clear();
            results.AddRange(s_Cameras);
        }

        // The renderer receives its commands when scheduled. A queued draw material's measured
        // allocation changes on submission, including when the requested pass cannot draw.
        public void Submit()
        {
            if (s_ProfilerContext == IntPtr.Zero || m_Ptr != s_ProfilerContext) return;
            for (int i = s_ProfilerDrawStart; i < s_ProfilerDrawMaterials.Count; i++)
            {
                var material = s_ProfilerDrawMaterials[i];
                if (material != null) material.RealizeProfilerPropertyStorage();
            }
            ClearProfilerDraws();
        }

        internal static void ObserveQueuedProfilerMaterial(Material material)
        {
            if (!material.HasPendingProfilerStorage) return;
            if (s_ProfilerContext == IntPtr.Zero) material.MarkProfilerDrawEmitted();
            else s_ProfilerDrawMaterials.Add(material);
        }

        static void ClearProfilerDraws() => s_ProfilerDrawMaterials.RemoveRange(s_ProfilerDrawStart,
            s_ProfilerDrawMaterials.Count - s_ProfilerDrawStart);

        internal ProfilerDrawScope TrackProfilerDraws() => new ProfilerDrawScope(m_Ptr);

        internal readonly struct ProfilerDrawScope : IDisposable
        {
            readonly IntPtr m_PreviousContext;
            readonly int m_PreviousStart;

            internal ProfilerDrawScope(IntPtr context)
            {
                m_PreviousContext = s_ProfilerContext;
                m_PreviousStart = s_ProfilerDrawStart;
                s_ProfilerContext = context;
                s_ProfilerDrawStart = s_ProfilerDrawMaterials.Count;
            }

            public void Dispose()
            {
                ClearProfilerDraws();
                s_ProfilerDrawStart = m_PreviousStart;
                s_ProfilerContext = m_PreviousContext;
            }
        }

        [Unbound.EditorFaithful("no-op is equivalent: render passes are always valid to submit on the Editor's device")]
        public bool SubmitForRenderPassValidation() => true;

        public bool HasInvokeOnRenderObjectCallbacks() => Lifecycle.RenderObjectBehaviours.Count > 0;

        public void InvokeOnRenderObjectCallback() => FrameBuilder.InvokeOnRenderObject();

        public void ExecuteCommandBuffer(CommandBuffer commandBuffer)
        {
            if (commandBuffer == null) throw new ArgumentNullException(nameof(commandBuffer));
            var ctx = CommandBuffer.Context.Rent(s_Camera, s_Camera != null ? s_Camera.targetTexture : null, keepShadowSamplingMode: true);
            try { commandBuffer.ExecuteIn(ctx); }
            finally { CommandBuffer.Context.Return(ctx); }
        }

        public void ExecuteCommandBufferAsync(CommandBuffer commandBuffer, ComputeQueueType queueType) => ExecuteCommandBuffer(commandBuffer);

        /// <summary>The camera's matrices and built-in camera variables for what draws next.</summary>
        public void SetupCameraProperties(Camera camera, [Internal.DefaultValue("false")] bool stereoSetup = false) => SetupCameraProperties(camera, stereoSetup, 0);

        public void SetupCameraProperties(Camera camera, bool stereoSetup, int eye) => SetupCamera(camera, bindTarget: true);

        /// <summary>The camera's built-in variables for what draws next. The context's call also
        /// binds the camera's target, whatever the pipeline set before, with the camera's pixel
        /// rectangle as the viewport, which a clear then keeps to (matches the Unity 6000.0.71f1
        /// Editor, tests/projects/emitgeometry target.otherBeforeSetup and viewport.setup; a
        /// SetRenderTarget(BuiltinRenderTextureType.CameraTarget) after it covers the whole target
        /// again, viewport.cameraTarget); a command buffer's (<paramref name="bindTarget"/> false:
        /// the render graph runs it inside a pass) keeps the target and viewport (unmeasured).</summary>
        internal static void SetupCamera(Camera camera, bool bindTarget)
        {
            if (camera == null) throw new ArgumentNullException(nameof(camera));
            s_Camera = camera;
            Camera.Internal_SetCurrent(camera);
            if (bindTarget)
            {
                CommandBuffer.BindCameraTarget(camera);
                GfxStream.Viewport(camera.pixelRect);
            }
            bool hasClip = camera.TryGetExactClipPlanes(out float nearClip, out float farClip);
            GfxStream.Camera(camera.worldToCameraMatrix, camera.projectionMatrix,
                GfxStream.CameraProperties | (camera.m_CubeFaceCamera ? GfxStream.CameraInvertCulling : 0u),
                nearClip, farClip, hasClip);
        }

        [Unbound.EditorFaithful("no XR device in the Editor: there is no stereo rendering to end or start (tests/projects/xr)")]
        public void StereoEndRender(Camera camera) { }
        [Unbound.EditorFaithful("no XR device in the Editor: there is no stereo rendering to end or start (tests/projects/xr)")]
        public void StereoEndRender(Camera camera, int eye) { }
        [Unbound.EditorFaithful("no XR device in the Editor: there is no stereo rendering to end or start (tests/projects/xr)")]
        public void StereoEndRender(Camera camera, int eye, bool isFinalPass) { }
        [Unbound.EditorFaithful("no XR device in the Editor: there is no stereo rendering to end or start (tests/projects/xr)")]
        public void StartMultiEye(Camera camera) { }
        [Unbound.EditorFaithful("no XR device in the Editor: there is no stereo rendering to end or start (tests/projects/xr)")]
        public void StartMultiEye(Camera camera, int eye) { }
        [Unbound.EditorFaithful("no XR device in the Editor: there is no stereo rendering to end or start (tests/projects/xr)")]
        public void StopMultiEye(Camera camera) { }

        [global::System.@ObsoleteAttribute("DrawSkybox is obsolete and replaced with the RendererList API: construct a RendererList using ScriptableRenderContext.CreateSkyboxRendererList and execture it using CommandBuffer.DrawRendererList.", false)] public void DrawSkybox(Camera camera) => FrameBuilder.DrawSkybox(camera);
        public void DrawUIOverlay(Camera camera) => RendererLists.DrawUIOverlay(camera);
        [Unbound.EditorFaithful("the Game view draws no gizmos unless its Gizmos toggle is on (off by default; batch mode has none)")]
        public void DrawGizmos(Camera camera, GizmoSubset gizmoSubset) { }
        [Unbound.EditorFaithful("wireframe overlays are drawn in the Scene view only, never in the Game view")]
        public void DrawWireOverlay(Camera camera) { }

        public CullingResults Cull(ref ScriptableCullingParameters parameters) => new CullingResults { ptr = Culling.Cull(ref parameters) };

        /// <summary>Shadow caster culling: the BatchRendererGroups' light cullings (renderers'
        /// casters are not culled per split: shadow lists draw every caster, which gives the same
        /// shadow map).</summary>
        public void CullShadowCasters(CullingResults cullingResults, ShadowCastersCullingInfos infos)
        {
            ShadowCasterCulling.StoreSplits(cullingResults.Data, infos);
            Unbound.Runtime.BatchCulling.CullShadows(cullingResults.Data, infos);
        }

        public RendererList CreateRendererList(RendererUtils.RendererListDesc desc)
        {
            var p = RendererUtils.RendererListDesc.ConvertToParameters(desc);
            return CreateRendererList(ref p);
        }

        public RendererList CreateRendererList(ref RendererListParams param) => RendererLists.Create(param);

        public RendererList CreateShadowRendererList(ref ShadowDrawingSettings settings) => RendererLists.Shadows(settings);

        public RendererList CreateSkyboxRendererList(Camera camera, Matrix4x4 projectionMatrixL, Matrix4x4 viewMatrixL, Matrix4x4 projectionMatrixR, Matrix4x4 viewMatrixR) =>
            RendererLists.Skybox(camera, projectionMatrixL, viewMatrixL);
        public RendererList CreateSkyboxRendererList(Camera camera, Matrix4x4 projectionMatrix, Matrix4x4 viewMatrix) => RendererLists.Skybox(camera, projectionMatrix, viewMatrix);
        public RendererList CreateSkyboxRendererList(Camera camera) => RendererLists.Skybox(camera);

        [Unbound.EditorFaithful("the Game view draws no gizmos unless its Gizmos toggle is on (off by default; batch mode has none)")]
        public RendererList CreateGizmoRendererList(Camera camera, GizmoSubset gizmoSubset) => RendererLists.Empty();
        public RendererList CreateUIOverlayRendererList(Camera camera) => RendererLists.UIOverlay(camera, UISubset.All);
        public RendererList CreateUIOverlayRendererList(Camera camera, UISubset uiSubset) => RendererLists.UIOverlay(camera, uiSubset);
        [Unbound.EditorFaithful("wireframe overlays are drawn in the Scene view only, never in the Game view")]
        public RendererList CreateWireOverlayRendererList(Camera camera) => RendererLists.Empty();

        [Unbound.EditorFaithful("no-op is equivalent: renderer lists are ready when created")]
        public void PrepareRendererListsAsync(List<RendererList> rendererLists) { }

        public RendererListStatus QueryRendererListStatus(RendererList rendererList) => RendererLists.Status(rendererList);

        [global::System.@ObsoleteAttribute("DrawRenderers is obsolete and replaced with the RendererList API: construct a RendererList using ScriptableRenderContext.CreateRendererList and execture it using CommandBuffer.DrawRendererList.", false)] public void DrawRenderers(CullingResults cullingResults, ref DrawingSettings drawingSettings, ref FilteringSettings filteringSettings)
        {
            var list = RendererLists.Create(new RendererListParams(cullingResults, drawingSettings, filteringSettings));
            RendererLists.Draw(list);
        }

        [global::System.@ObsoleteAttribute("DrawRenderers is obsolete and replaced with the RendererList API: construct a RendererList using ScriptableRenderContext.CreateRendererList and execture it using CommandBuffer.DrawRendererList.", false)] public void DrawRenderers(CullingResults cullingResults, ref DrawingSettings drawingSettings, ref FilteringSettings filteringSettings, ref RenderStateBlock stateBlock)
        {
            var p = new RendererListParams(cullingResults, drawingSettings, filteringSettings);
            RendererLists.Draw(RendererLists.Create(p, stateBlock));
        }

        [global::System.@ObsoleteAttribute("DrawShadows is obsolete and replaced with the RendererList API: construct a RendererList using ScriptableRenderContext.CreateShadowRendererList and execture it using CommandBuffer.DrawRendererList.", false)] public void DrawShadows(ref ShadowDrawingSettings settings) => RendererLists.Draw(RendererLists.Shadows(settings));

        public void BeginRenderPass(int width, int height, int volumeDepth, int samples, NativeArray<AttachmentDescriptor> attachments, [Internal.DefaultValue("-1")] int depthAttachmentIndex = -1) =>
            RenderPasses.Begin(attachments, depthAttachmentIndex, width, height, samples);

        public void BeginRenderPass(int width, int height, int samples, NativeArray<AttachmentDescriptor> attachments, [Internal.DefaultValue("-1")] int depthAttachmentIndex = -1) =>
            RenderPasses.Begin(attachments, depthAttachmentIndex, width, height, samples);

        public void BeginSubPass(NativeArray<int> colors, NativeArray<int> inputs, bool isDepthReadOnly, bool isStencilReadOnly) => RenderPasses.SubPass(colors.AsReadOnlySpan(), inputs.AsReadOnlySpan());
        public void BeginSubPass(NativeArray<int> colors, NativeArray<int> inputs, [Internal.DefaultValue("false")] bool isDepthStencilReadOnly = false) => RenderPasses.SubPass(colors.AsReadOnlySpan(), inputs.AsReadOnlySpan());
        public void BeginSubPass(NativeArray<int> colors, bool isDepthReadOnly, bool isStencilReadOnly) => RenderPasses.SubPass(colors.AsReadOnlySpan());
        public void BeginSubPass(NativeArray<int> colors, [Internal.DefaultValue("false")] bool isDepthStencilReadOnly = false) => RenderPasses.SubPass(colors.AsReadOnlySpan());
        [Unbound.EditorFaithful("no-op is equivalent: the next BeginSubPass or EndRenderPass sets the targets")]
        public void EndSubPass() { }
        public void EndRenderPass() => RenderPasses.End();

        /// <summary>The context's identity (the release returns its pointer); the GPU Resident
        /// Drawer pairs a context's begin and end rendering by it.</summary>
        internal IntPtr Internal_GetPtr() => m_Ptr;

        public bool Equals(ScriptableRenderContext other) => m_Ptr == other.m_Ptr;
        public override bool Equals(object obj) => obj is ScriptableRenderContext other && Equals(other);
        public override int GetHashCode() => m_Ptr.GetHashCode();
        public static bool operator ==(ScriptableRenderContext left, ScriptableRenderContext right) => left.Equals(right);
        public static bool operator !=(ScriptableRenderContext left, ScriptableRenderContext right) => !left.Equals(right);
    }
}

namespace Unbound.Runtime
{
    using UnityEngine;
    using UnityEngine.Rendering;

    /// <summary>A cull's results, kept for the frame.</summary>
    internal sealed class CullingData
    {
        internal Camera Camera;
        internal ScriptableCullingParameters Parameters;
        readonly List<Renderer> m_Renderers = new List<Renderer>();
        bool m_RenderersMaterialized;

        /// <summary>What the camera's mask lets through: shadow casters come from these (a caster
        /// out of view can shade what is in view). Materialized lazily when native culling was used,
        /// since native shadow culling queries RenderWorld directly.</summary>
        internal List<Renderer> Renderers
        {
            get
            {
                if (UsedNativeCull && !m_RenderersMaterialized)
                {
                    m_RenderersMaterialized = true;
                    m_Renderers.Clear();
                    uint mask = Parameters.cullingMask;
                    ulong sceneMask = Camera != null ? Camera.EffectiveSceneCullingMask : SceneConstants.GameViewObjects;
                    int lodPass = HasCamera ? LODGroup.NextCullPass() : 0;
                    foreach (var renderer in RenderRegistry.Renderers)
                    {
                        if (!renderer || renderer.forceRenderingOff || !renderer.m_Enabled) continue;
                        var go = renderer.m_GameObject;
                        if (go == null || !go.ActiveInHierarchyNoThrow) continue;
                        if ((go.EffectiveSceneCullingMask & sceneMask) == 0UL) continue;
                        if (renderer.m_GpuDriven) continue;
                        if ((mask & (1u << go.m_Layer)) == 0) continue;
                        if (HasCamera && renderer.m_LODGroup is { } lodGroup && lodGroup && !lodGroup.Draws(renderer, in LodParams, lodPass)) continue;
                        m_Renderers.Add(renderer);
                    }
                }
                return m_Renderers;
            }
        }
        /// <summary>Of those, the ones inside the culling planes: what the camera's lists draw.</summary>
        internal readonly List<Renderer> Visible = new List<Renderer>();
        internal uint[] VisibleSlots = Array.Empty<uint>();
        internal int VisibleSlotCount;
        internal int VisibleSlotsLayoutEpoch = -1;
        /// <summary>The Graphics.DrawMesh / RenderMesh draws queued for the camera (or every
        /// camera) that its mask lets through, as <see cref="Renderers"/>, and the ones of them
        /// inside the culling planes, as <see cref="Visible"/>.</summary>
        internal readonly List<Unbound.Runtime.Immediate.QueuedMesh> Queued = new List<Unbound.Runtime.Immediate.QueuedMesh>();
        internal readonly List<Unbound.Runtime.Immediate.QueuedMesh> QueuedVisible = new List<Unbound.Runtime.Immediate.QueuedMesh>();
        internal NativeArray<VisibleLight> Lights;
        internal NativeArray<VisibleLight> OffscreenVertexLights;
        internal NativeArray<VisibleReflectionProbe> Probes;
        internal int[] LightIndexMap;
        internal int LightIndexMapCount;
        internal bool HasLightIndexMap;
        internal int[] ProbeIndexMap;
        internal int ProbeIndexMapCount;
        internal bool HasProbeIndexMap;
        /// <summary>Per-object light and reflection probe index lists built lazily on demand
        /// (tests/projects/cullindexlists): all visible non-ShadowsOnly renderers' (and queued
        /// meshes') light indices, and visible non-ShadowsOnly renderers' reflection probe indices,
        /// plus each renderer's/queued draw's slice in <see cref="LightIndices"/>.</summary>
        internal readonly List<int> LightIndices = new List<int>();
        /// <summary>Parallel to <see cref="LightIndices"/> when <see cref="HasSubtractiveLight"/>
        /// is true: non-zero when the entry's light is baked into the Subtractive lightmap.</summary>
        internal readonly List<byte> LightInLightmap = new List<byte>();
        internal LightImportance.PreparedLight[] PreparedLights;
        internal int PreparedLightCount;
        internal bool PreparedLightsBuilt;
        internal readonly List<int> ProbeIndices = new List<int>();
        internal readonly Dictionary<Renderer, (int Offset, int Count)> RendererLightRanges = new Dictionary<Renderer, (int, int)>();
        internal readonly Dictionary<int, (int Offset, int Count)> QueuedLightRanges = new Dictionary<int, (int, int)>();
        internal bool LightIndicesBuilt;
        internal bool ProbeIndicesBuilt;
        internal bool HasSubtractiveLight;

        internal int GetLightIndexMapEntry(int i) => HasLightIndexMap && i < LightIndexMapCount ? LightIndexMap[i] : i;
        internal int MapLightIndex(int i) => HasLightIndexMap ? (i < LightIndexMapCount ? LightIndexMap[i] : -1) : i;
        internal int GetProbeIndexMapEntry(int i) => HasProbeIndexMap && i < ProbeIndexMapCount ? ProbeIndexMap[i] : i;
        internal int MapProbeIndex(int i) => HasProbeIndexMap ? (i < ProbeIndexMapCount ? ProbeIndexMap[i] : -1) : i;

        internal void SetLightIndexMap(NativeArray<int> map)
        {
            if (HasLightIndexMap && Compat.CullingIndexListsMeasured)
                Stubs.Ignored("CullingResults.SetLightIndexMap(repeated)", "is unmeasured when called more than once on the same CullingResults; rebuilding from original visible light indices");
            CopyIndexMap(ref LightIndexMap, ref LightIndexMapCount, map);
            HasLightIndexMap = true;
            LightIndicesBuilt = false;
        }

        internal void SetProbeIndexMap(NativeArray<int> map)
        {
            if (HasProbeIndexMap && Compat.CullingIndexListsMeasured)
                Stubs.Ignored("CullingResults.SetReflectionProbeIndexMap(repeated)", "is unmeasured when called more than once on the same CullingResults; rebuilding from original visible reflection probe indices");
            CopyIndexMap(ref ProbeIndexMap, ref ProbeIndexMapCount, map);
            HasProbeIndexMap = true;
            ProbeIndicesBuilt = false;
        }

        static void CopyIndexMap(ref int[] storage, ref int count, NativeArray<int> map)
        {
            int n = map.IsCreated ? map.Length : 0;
            if (n > 0)
            {
                if (storage == null || storage.Length < n) storage = new int[n];
                map.AsReadOnlySpan().CopyTo(storage);
            }
            count = n;
        }
        /// <summary>The BatchRendererGroup callbacks' outputs for this culling.</summary>
        internal readonly List<Unbound.Runtime.BatchCulling.Output> Batches = new List<Unbound.Runtime.BatchCulling.Output>();
        /// <summary>Per visible light, the shadow renderer lists made without a split index so
        /// far: the next one's split.</summary>
        internal readonly Dictionary<int, int> ShadowListsMade = new Dictionary<int, int>();
        internal readonly List<ShadowSplitData> ShadowSplits = new List<ShadowSplitData>();
        internal readonly List<LightShadowCasterCullingInfo> ShadowLights = new List<LightShadowCasterCullingInfo>();
        /// <summary>The camera's frustum cut at the shadow distance (inward planes), found once per
        /// culling for the cascades' caster selection.</summary>
        internal Plane[] ShadowFrustum;
        /// <summary>Reusable 6-plane backing storage for <see cref="ShadowFrustum"/> across pooled cullings.</summary>
        internal Plane[] ShadowFrustumStorage;
        /// <summary>Reusable 8-corner backing storage for the camera's shadow frustum.</summary>
        internal Vector3[] ShadowFrustumCorners;
        internal Vector3 ShadowFrustumCenter;
        internal bool ShadowFrustumKnown;
        internal struct CachedSweptHull
        {
            internal bool Valid;
            internal bool Positional;
            internal Vector3 OriginOrDir;
            internal int PlaneCount;
        }
        internal CachedSweptHull[] SweptHulls;
        internal Plane[] SweptHullPlanes;
        internal int SweptHullCount;
        /// <summary>Snapshot of <see cref="Camera.layerCullDistances"/> and
        /// <see cref="Camera.layerCullSpherical"/> captured at <see cref="Culling.Cull"/> time
        /// (measured on Unity 6000.0.71f1, tests/projects/lightlayershadowcull postCullMutate).
        /// Reused across cullings to avoid per-cull allocations.</summary>
        internal float[] CameraLayerCullDistances;
        internal bool HasCameraLayerCullDistances;
        internal bool CameraLayerCullSpherical;
        internal float[] LayerCullDistancesSnapshot => HasCameraLayerCullDistances ? CameraLayerCullDistances : null;
        internal LODGroup.CameraLodParams LodParams;
        internal bool HasCamera;
        internal bool UsedNativeCull;
        internal bool HasCachedCameraForward;
        internal Vector3 CachedCameraForward;
        /// <summary>How many times the culling's lists draw the camera's canvases (see
        /// <see cref="Culling.EmitUI"/>).</summary>
        internal int CanvasCopies;

        internal void Dispose()
        {
            if (Lights.IsCreated) Lights.Dispose();
            if (OffscreenVertexLights.IsCreated) OffscreenVertexLights.Dispose();
            if (Probes.IsCreated) Probes.Dispose();
        }

        /// <summary>Disposed and emptied, as a new one, for a later culling to fill (its lists keep
        /// their capacity).</summary>
        internal void Reset()
        {
            Dispose();
            Camera = null;
            Parameters = default;
            ShadowFrustum = null;
            ShadowFrustumCenter = default;
            ShadowFrustumKnown = false;
            if (SweptHulls != null && SweptHullCount > 0)
            {
                Array.Clear(SweptHulls, 0, SweptHullCount);
                SweptHullCount = 0;
            }
            HasCameraLayerCullDistances = false;
            CameraLayerCullSpherical = false;
            LodParams = default;
            HasCamera = false;
            UsedNativeCull = false;
            HasCachedCameraForward = false;
            CachedCameraForward = default;
            m_RenderersMaterialized = false;
            CanvasCopies = 0;
            m_Renderers.Clear();
            Visible.Clear();
            VisibleSlotCount = 0;
            VisibleSlotsLayoutEpoch = -1;
            Queued.Clear();
            QueuedVisible.Clear();
            ShadowListsMade.Clear();
            ShadowSplits.Clear();
            ShadowLights.Clear();
            Lights = default;
            OffscreenVertexLights = default;
            Probes = default;
            HasLightIndexMap = false;
            LightIndexMapCount = 0;
            HasProbeIndexMap = false;
            ProbeIndexMapCount = 0;
            LightIndices.Clear();
            LightInLightmap.Clear();
            PreparedLightCount = 0;
            PreparedLightsBuilt = false;
            ProbeIndices.Clear();
            RendererLightRanges.Clear();
            QueuedLightRanges.Clear();
            LightIndicesBuilt = false;
            ProbeIndicesBuilt = false;
            HasSubtractiveLight = false;
            Unbound.Runtime.BatchCulling.Release(Batches);
        }
    }

    /// <summary>Culling: the renderers a camera's mask sees and the enabled lights that reach the
    /// view (directional ones first, brightest first), kept until the frame ends.</summary>
    internal static class Culling
    {
        static readonly Dictionary<IntPtr, CullingData> s_Results = new Dictionary<IntPtr, CullingData>();
        static int s_Next;

        static readonly Dictionary<uint, int> s_InstancedLightObjectSlot = new Dictionary<uint, int>();
        static int[] s_CombinedIndices = Array.Empty<int>();
        static NativePreparedLight[] s_NativeLights = new NativePreparedLight[64];
        static NativeLightObject[] s_NativeLightObjects = new NativeLightObject[256];
        static Renderer[] s_NativeLightRenderers = new Renderer[256];
        static int[] s_NativeLightQueuedIndices = new int[256];
        static (int QueuedIdx, int Slot)[] s_NativeQueuedAliases = new (int, int)[64];
        static NativePreparedProbe[] s_NativeProbes = new NativePreparedProbe[32];
        static NativeProbeObject[] s_NativeProbeObjects = new NativeProbeObject[256];

        /// <summary>Resolves <see cref="DrawingSettings.mainLightIndex"/>: an explicit non-negative
        /// index stays as given; the default (-1) selects the visible non-ForceVertex directional
        /// light with the highest <see cref="LightImportance.SunRank"/> (luminance 0.3r+0.59g+0.11b
        /// times intensity, 16x when casting shadows) on Unity 6000.0 (tests/projects/cullindexlists
        /// single.drawDefaultMain, dirMasked.defaultMain, twoDirShadow, twoDirLuma, twoDirSun,
        /// twoDirForceVertex; other release families keep -1).</summary>
        internal static int ResolveMainLightIndex(CullingData data, int mainLight)
        {
            if (data == null || !data.Lights.IsCreated) return -1;
            if (mainLight >= 0) return mainLight < data.Lights.Length ? mainLight : -1;
            if (!Compat.CullingIndexListsMeasured) return -1;
            int best = -1;
            float bestRank = -1f;
            for (int i = 0; i < data.Lights.Length; i++)
            {
                var vl = data.Lights[i];
                if (vl.lightType != LightType.Directional) break;
                var l = vl.light;
                if (l == null || l.renderMode == LightRenderMode.ForceVertex) continue;
                float rank = LightImportance.SunRank(l);
                if (rank > bestRank) { bestRank = rank; best = i; }
            }
            return best;
        }

        /// <summary>Builds per-object light indices for all visible non-ShadowsOnly renderers and
        /// queued draws, matching Unity 6000.0.71f1 (tests/projects/cullindexlists): ranked by
        /// <see cref="LightImportance"/> and mapped through <see cref="CullingData.MapLightIndex"/>
        /// (uncapped past 8).</summary>
        internal static ReadOnlySpan<LightImportance.PreparedLight> EnsurePreparedLights(CullingData data, out bool hasSubtractiveLight)
        {
            if (data == null || !data.Lights.IsCreated || data.Lights.Length == 0)
            {
                hasSubtractiveLight = false;
                return ReadOnlySpan<LightImportance.PreparedLight>.Empty;
            }
            if (!data.PreparedLightsBuilt)
            {
                int n = data.Lights.Length;
                if (data.PreparedLights == null || data.PreparedLights.Length < n)
                    data.PreparedLights = new LightImportance.PreparedLight[Math.Max(n, 16)];
                int count = 0;
                bool anySub = false;
                for (int i = 0; i < n; i++)
                {
                    var vl = data.Lights[i];
                    bool inLm = FrameBuilder.InLightmap(vl.light);
                    if (inLm) anySub = true;
                    if (LightImportance.Prepare(i, in vl, inLm, out var prep))
                        data.PreparedLights[count++] = prep;
                }
                data.PreparedLightCount = count;
                data.HasSubtractiveLight = anySub;
                data.PreparedLightsBuilt = true;
            }
            hasSubtractiveLight = data.HasSubtractiveLight;
            return data.PreparedLights.AsSpan(0, data.PreparedLightCount);
        }

        internal static void EnsureLightIndices(CullingData data)
        {
            if (data == null || data.LightIndicesBuilt) return;
            data.LightIndices.Clear();
            data.LightInLightmap.Clear();
            data.RendererLightRanges.Clear();
            data.QueuedLightRanges.Clear();
            var prepared = EnsurePreparedLights(data, out bool hasSubtractiveLight);
            bool hasLights = prepared.Length > 0;
            if (!RenderWorldNative.HasLightIndexing)
                throw new InvalidOperationException("Unbound: native light indexing is not available.");
            EnsureLightIndicesNative(data, prepared, hasLights, hasSubtractiveLight);
            data.LightIndicesBuilt = true;
        }

        static void EnsureLightIndicesNative(
            CullingData data,
            ReadOnlySpan<LightImportance.PreparedLight> prepared,
            bool hasLights,
            bool hasSubtractiveLight)
        {
            int nativeLightCount = 0;
            if (hasLights)
            {
                if (s_NativeLights.Length < prepared.Length)
                    s_NativeLights = new NativePreparedLight[Math.Max(prepared.Length, s_NativeLights.Length * 2)];
                for (int i = 0; i < prepared.Length; i++)
                {
                    ref readonly var p = ref prepared[i];
                    int mapped = data.MapLightIndex(p.Index);
                    if (mapped < 0) continue;
                    var nl = new NativePreparedLight
                    {
                        MappedIndex = mapped,
                        LightType = (int)p.Type,
                        CullingMask = p.CullingMask,
                        InLightmap = p.InLightmap ? 1u : 0u,
                        Position = p.Position,
                        RangeSq = p.RangeSq,
                        FalloffFactor = p.FalloffFactor,
                        Brightness = p.Brightness,
                        DirectionalImportance = p.DirectionalImportance,
                        RenderModeBias = p.RenderModeBiasValue,
                    };
                    if (p.Type == LightType.Spot)
                    {
                        nl.PlaneN[0] = p.P0N; nl.PlaneAbsN[0] = p.P0A; nl.PlaneD[0] = p.P0D;
                        nl.PlaneN[1] = p.P1N; nl.PlaneAbsN[1] = p.P1A; nl.PlaneD[1] = p.P1D;
                        nl.PlaneN[2] = p.P2N; nl.PlaneAbsN[2] = p.P2A; nl.PlaneD[2] = p.P2D;
                        nl.PlaneN[3] = p.P3N; nl.PlaneAbsN[3] = p.P3A; nl.PlaneD[3] = p.P3D;
                        nl.PlaneN[4] = p.P4N; nl.PlaneAbsN[4] = p.P4A; nl.PlaneD[4] = p.P4D;
                        nl.PlaneN[5] = p.P5N; nl.PlaneAbsN[5] = p.P5A; nl.PlaneD[5] = p.P5D;
                    }
                    s_NativeLights[nativeLightCount++] = nl;
                }
            }

            int visibleCount = data.Visible.Count;
            int queuedCount = data.QueuedVisible.Count;
            int maxObjects = visibleCount + queuedCount;
            if (maxObjects == 0) return;

            if (s_NativeLightObjects.Length < maxObjects)
            {
                int cap = Math.Max(maxObjects, s_NativeLightObjects.Length * 2);
                s_NativeLightObjects = new NativeLightObject[cap];
                s_NativeLightRenderers = new Renderer[cap];
                s_NativeLightQueuedIndices = new int[cap];
            }

            int objCount = 0;
            for (int rIdx = 0; rIdx < visibleCount; rIdx++)
            {
                var r = data.Visible[rIdx];
                if (!r || r.shadowCastingMode == ShadowCastingMode.ShadowsOnly) continue;
                if (hasLights && hasSubtractiveLight && r.lightmapIndex >= 0 && r.lightmapIndex < 0xFFFE)
                    Stubs.Ignored("CullingResults.lightIndexCount(subtractive lightmap)", "is unmeasured for lightmapped renderers under Subtractive mixed lighting");
                var bounds = r.BoundsFast;
                s_NativeLightObjects[objCount] = new NativeLightObject
                {
                    BoundsCenter = bounds.center,
                    BoundsExtents = bounds.extents,
                    LayerBit = 1 << r.m_GameObject.m_Layer,
                };
                s_NativeLightRenderers[objCount] = r;
                objCount++;
            }
            int rendererObjCount = objCount;

            int aliasCount = 0;
            s_InstancedLightObjectSlot.Clear();
            for (int qIdx = 0; qIdx < queuedCount; qIdx++)
            {
                var q = data.QueuedVisible[qIdx];
                if (q.Lighting.Cast == ShadowCastingMode.ShadowsOnly) continue;
                uint instCall = q.Setup?.MeshInstanceCall ?? 0;
                if (instCall != 0 && s_InstancedLightObjectSlot.TryGetValue(instCall, out int sharedSlot))
                {
                    if (aliasCount >= s_NativeQueuedAliases.Length)
                        Array.Resize(ref s_NativeQueuedAliases, s_NativeQueuedAliases.Length * 2);
                    s_NativeQueuedAliases[aliasCount++] = (qIdx, sharedSlot);
                    continue;
                }
                var bounds = q.WorldBounds ?? FrameBuilder.WorldBounds(q.Mesh.bounds, q.Matrix);
                s_NativeLightObjects[objCount] = new NativeLightObject
                {
                    BoundsCenter = bounds.center,
                    BoundsExtents = bounds.extents,
                    LayerBit = 1 << q.Layer,
                };
                s_NativeLightQueuedIndices[objCount] = qIdx;
                if (instCall != 0) s_InstancedLightObjectSlot[instCall] = objCount;
                objCount++;
            }
            s_InstancedLightObjectSlot.Clear();

            if (objCount == 0) return;

            if (nativeLightCount == 0)
            {
                for (int i = 0; i < rendererObjCount; i++)
                {
                    data.RendererLightRanges[s_NativeLightRenderers[i]] = (0, 0);
                    s_NativeLightRenderers[i] = null;
                }
                for (int i = rendererObjCount; i < objCount; i++)
                    data.QueuedLightRanges[s_NativeLightQueuedIndices[i]] = (0, 0);
                for (int i = 0; i < aliasCount; i++)
                    data.QueuedLightRanges[s_NativeQueuedAliases[i].QueuedIdx] = (0, 0);
                return;
            }

            if (RenderWorldNative.TryAssignObjectLights(
                s_NativeLights.AsSpan(0, nativeLightCount),
                s_NativeLightObjects.AsSpan(0, objCount),
                maxLightsPerObject: 0u,
                writeInLightmap: hasSubtractiveLight,
                out var ranges,
                out var indices,
                out var inLm))
            {
                if (indices.Length > 0)
                {
                    CollectionsMarshal.SetCount(data.LightIndices, indices.Length);
                    indices.CopyTo(CollectionsMarshal.AsSpan(data.LightIndices));
                    if (hasSubtractiveLight)
                    {
                        CollectionsMarshal.SetCount(data.LightInLightmap, inLm.Length);
                        inLm.CopyTo(CollectionsMarshal.AsSpan(data.LightInLightmap));
                    }
                }
                for (int i = 0; i < rendererObjCount; i++)
                {
                    ref readonly var rg = ref ranges[i];
                    data.RendererLightRanges[s_NativeLightRenderers[i]] = ((int)rg.Offset, (int)rg.Count);
                    s_NativeLightRenderers[i] = null;
                }
                for (int i = rendererObjCount; i < objCount; i++)
                {
                    ref readonly var rg = ref ranges[i];
                    data.QueuedLightRanges[s_NativeLightQueuedIndices[i]] = ((int)rg.Offset, (int)rg.Count);
                }
                for (int i = 0; i < aliasCount; i++)
                {
                    var (qIdx, slot) = s_NativeQueuedAliases[i];
                    ref readonly var rg = ref ranges[slot];
                    data.QueuedLightRanges[qIdx] = ((int)rg.Offset, (int)rg.Count);
                }
                return;
            }

            // Clear cached references if native assignment ever failed unexpectedly.
            Array.Clear(s_NativeLightRenderers, 0, rendererObjCount);
        }

        /// <summary>Builds per-object reflection probe indices for all visible non-ShadowsOnly
        /// renderers in <see cref="CullingData.Probes"/> order, matching Unity 6000.0.71f1
        /// (tests/projects/cullindexlists): skips <see cref="ReflectionProbeUsage.Off"/>, tests
        /// <see cref="Renderer.probeAnchor"/> position when set against each probe's axis-aligned
        /// bounds (probeRot.*), includes Simple and unbaked probes, and applies
        /// <see cref="CullingData.MapProbeIndex"/>.</summary>
        internal static void EnsureProbeIndices(CullingData data)
        {
            if (data == null || data.ProbeIndicesBuilt) return;
            data.ProbeIndices.Clear();
            int probeCount = data.Probes.IsCreated ? data.Probes.Length : 0;
            if (probeCount > 0)
            {
                if (!RenderWorldNative.HasLightIndexing)
                    throw new InvalidOperationException("Unbound: native reflection probe indexing is not available.");
                EnsureProbeIndicesNative(data, probeCount);
            }
            data.ProbeIndicesBuilt = true;
        }

        static void EnsureProbeIndicesNative(CullingData data, int probeCount)
        {
            if (s_NativeProbes.Length < probeCount)
                s_NativeProbes = new NativePreparedProbe[Math.Max(probeCount, s_NativeProbes.Length * 2)];
            int nativeProbeCount = 0;
            for (int i = 0; i < probeCount; i++)
            {
                int mapped = data.MapProbeIndex(i);
                if (mapped < 0) continue;
                var b = data.Probes[i].bounds;
                s_NativeProbes[nativeProbeCount++] = new NativePreparedProbe
                {
                    MappedIndex = mapped,
                    Min = b.min,
                    Max = b.max,
                };
            }
            if (nativeProbeCount == 0) return;

            int visibleCount = data.Visible.Count;
            if (visibleCount == 0) return;
            if (s_NativeProbeObjects.Length < visibleCount)
                s_NativeProbeObjects = new NativeProbeObject[Math.Max(visibleCount, s_NativeProbeObjects.Length * 2)];

            int objCount = 0;
            for (int rIdx = 0; rIdx < visibleCount; rIdx++)
            {
                var r = data.Visible[rIdx];
                if (!r || r.shadowCastingMode == ShadowCastingMode.ShadowsOnly || r.reflectionProbeUsage == ReflectionProbeUsage.Off) continue;
                var probeBounds = r.probeAnchor is { } anchor && anchor
                    ? new Bounds(anchor.position, Vector3.zero)
                    : r.bounds;
                s_NativeProbeObjects[objCount++] = new NativeProbeObject
                {
                    Min = probeBounds.min,
                    Max = probeBounds.max,
                };
            }
            if (objCount == 0) return;

            if (RenderWorldNative.TryAssignObjectProbes(
                s_NativeProbes.AsSpan(0, nativeProbeCount),
                s_NativeProbeObjects.AsSpan(0, objCount),
                maxProbesPerObject: 0u,
                out var indices) && indices.Length > 0)
            {
                CollectionsMarshal.SetCount(data.ProbeIndices, indices.Length);
                indices.CopyTo(CollectionsMarshal.AsSpan(data.ProbeIndices));
            }
        }

        internal static int LightIndexCount(CullingData data)
        {
            if (data == null) return 0;
            EnsureLightIndices(data);
            return data.LightIndices.Count;
        }

        internal static int ReflectionProbeIndexCount(CullingData data)
        {
            if (data == null) return 0;
            EnsureProbeIndices(data);
            return data.ProbeIndices.Count;
        }

        internal static int LightAndReflectionProbeIndexCount(CullingData data)
        {
            if (data == null) return 0;
            EnsureLightIndices(data);
            EnsureProbeIndices(data);
            return data.LightIndices.Count + data.ProbeIndices.Count;
        }

        internal static bool TryGetRendererLights(CullingData data, Renderer renderer, out int offset, out int count)
        {
            if (data != null && renderer != null)
            {
                EnsureLightIndices(data);
                if (data.RendererLightRanges.TryGetValue(renderer, out var range))
                {
                    offset = range.Offset;
                    count = range.Count;
                    return true;
                }
            }
            offset = count = 0;
            return false;
        }

        internal static bool TryGetQueuedLights(CullingData data, int queuedIndex, out int offset, out int count)
        {
            if (data != null && queuedIndex >= 0)
            {
                EnsureLightIndices(data);
                if (data.QueuedLightRanges.TryGetValue(queuedIndex, out var range))
                {
                    offset = range.Offset;
                    count = range.Count;
                    return true;
                }
            }
            offset = count = 0;
            return false;
        }

        internal static int RendererLightOffset(CullingData data, Renderer renderer) =>
            TryGetRendererLights(data, renderer, out int offset, out _) ? offset : 0;

        internal static void FillIndices(CullingData data, GpuBufferStorage storage)
        {
            int lightCount = 0, probeCount = 0;
            if (data != null)
            {
                EnsureLightIndices(data);
                EnsureProbeIndices(data);
                lightCount = data.LightIndices.Count;
                probeCount = data.ProbeIndices.Count;
            }
            int total = lightCount + probeCount;
            long requiredBytes = (long)total * sizeof(int);
            long sizeBytes = storage != null && !storage.Released ? storage.Size : 0L;
            if (storage == null || storage.Released || sizeBytes < requiredBytes)
            {
                UnityEngine.Debug.LogError(
                    $"FillLightAndReflectionProbeIndices GraphicsBuffer size must be big enough to hold the full light and reflection probe index count. Size was: {sizeBytes} bytes, size required: {requiredBytes} bytes (light count: {lightCount}, probe count: {probeCount})");
                return;
            }
            if (total == 0) return;
            if (s_CombinedIndices.Length < total)
                s_CombinedIndices = new int[Math.Max(total, s_CombinedIndices.Length * 2)];
            if (lightCount > 0)
                CollectionsMarshal.AsSpan(data.LightIndices).CopyTo(s_CombinedIndices.AsSpan(0, lightCount));
            if (probeCount > 0)
                CollectionsMarshal.AsSpan(data.ProbeIndices).CopyTo(s_CombinedIndices.AsSpan(lightCount, probeCount));
            storage.Write(0, MemoryMarshal.AsBytes(s_CombinedIndices.AsSpan(0, total)));
        }

        internal static CullingData Get(IntPtr id) => s_Results.TryGetValue(id, out var data) ? data : null;

        internal static IntPtr Cull(ref ScriptableCullingParameters parameters)
        {
            var camera = ObjectRegistry.FindById(parameters.m_CameraInstanceId) as Camera;
            // Results live until the frame ends (they are found only by their id), then serve
            // later cullings.
            var data = s_Free.Count > 0 ? s_Free.Pop() : new CullingData();
            data.Camera = camera;
            data.Parameters = parameters;
            data.CameraLayerCullSpherical = camera != null && camera.layerCullSpherical;
            data.HasCameraLayerCullDistances = false;
            var camLayerDists = camera?.layerCullDistances;
            if (camLayerDists != null && camLayerDists.Length > 0)
            {
                int count = Math.Min(32, camLayerDists.Length);
                bool any = false;
                for (int i = 0; i < count; i++)
                {
                    if (camLayerDists[i] != 0f) { any = true; break; }
                }
                if (any)
                {
                    data.CameraLayerCullDistances ??= new float[32];
                    Array.Copy(camLayerDists, data.CameraLayerCullDistances, count);
                    if (count < 32) Array.Clear(data.CameraLayerCullDistances, count, 32 - count);
                    data.HasCameraLayerCullDistances = true;
                }
            }
            data.CanvasCopies = TakeCanvasCopies(camera);
            uint mask = parameters.cullingMask;
            // Measured on Unity 6000.0.71f1 (tests/projects/terrainautoconnect srp.*): SRP triggers
            // Terrain.ConnectTiles() during ScriptableRenderContext.Cull (before culling callbacks).
            if (Compat.TerrainAutoConnectMeasured && (camera == null || !camera.m_EnvironmentCapture)) Terrain.ConnectTiles();
            // As in the built-in pipeline's culling (not measured in a scriptable pipeline).
            CullingGroup.EvaluateForCamera(camera);
            Renderer.SendWillRenderObject(camera != null ? camera.projectionMatrix * camera.worldToCameraMatrix : Matrix4x4.zero, (int)mask);
            Transform.SyncJobs();
            int planeCount = Math.Clamp(parameters.cullingPlaneCount, 0, ScriptableCullingParameters.maximumCullingPlaneCount);
            Span<Plane> planes = stackalloc Plane[planeCount];
            Span<Vector3> absNormals = stackalloc Vector3[planeCount];
            for (int i = 0; i < planeCount; i++)
            {
                var p = parameters.GetCullingPlane(i);
                planes[i] = p;
                var n = p.normal;
                absNormals[i] = new Vector3(Mathf.Abs(n.x), Mathf.Abs(n.y), Mathf.Abs(n.z));
            }
            bool hasCamera = camera != null;
            var lodParams = hasCamera ? LODGroup.CameraLodParams.For(camera) : default;
            data.HasCamera = hasCamera;
            data.LodParams = lodParams;
            var anchored = s_AnchoredProbes;
            anchored.Clear();

            ulong cameraSceneMask = camera != null ? camera.EffectiveSceneCullingMask : SceneConstants.GameViewObjects;
            if (RenderRegistry.Renderers.EnsureNativeSynced())
            {
                data.UsedNativeCull = true;
                int frameCount = Time.frameCount;
                RenderWorldNative.SyncDynamicRenderers(mask, useCullingBounds: false, prepare: true);
                var cullParams = new NativeSrpCullParams
                {
                    CullingMask = mask,
                    PlaneCount = (uint)planeCount,
                    Lod = NativeLodParams.From(hasCamera, in lodParams),
                    FrameCount = frameCount,
                    MarkVisible = 1,
                    TransformMeasured = Compat.TransformLocalPoseMatrixMeasured ? 1 : 0,
                    BoundsMeasured = Compat.BoundsTransformMeasured ? 1 : 0,
                    ForceBruteForce = 0,
                    SceneCullingMask = cameraSceneMask,
                };
                for (int i = 0; i < planeCount; i++) cullParams.Planes[i] = NativePlane.From(in planes[i]);
                var counts = RenderWorldNative.CullCameraSrp(
                    in cullParams,
                    out var visBuf,
                    out var newVisBuf,
                    out var gpuNewBuf,
                    out var anchorBuf);

                for (int i = 0; i < (int)counts.ProbeAnchorCount; i++)
                {
                    var r = RenderRegistry.Renderers.SlotAt((int)anchorBuf[i]);
                    if (r && r.m_ProbeAnchor is { } anchor && anchor && anchor.TryGetComponent<ReflectionProbe>(out var anchorProbe))
                        anchored.Add(anchorProbe);
                }

                // Populate data.Visible and snapshot all newly-visible lists before invoking any
                // OnBecameVisible callback, which may trigger nested culling/rendering and reuse
                // native scratch buffers.
                int visCount = (int)counts.VisibleCount;
                if (data.VisibleSlots.Length < visCount)
                    data.VisibleSlots = new uint[Math.Max(visCount, Math.Max(64, data.VisibleSlots.Length * 2))];
                if (visCount > 0) Array.Copy(visBuf, 0, data.VisibleSlots, 0, visCount);
                data.VisibleSlotCount = visCount;
                data.VisibleSlotsLayoutEpoch = RenderRegistry.Renderers.SlotLayoutEpoch;
                for (int i = 0; i < visCount; i++)
                {
                    var r = RenderRegistry.Renderers.SlotAt((int)visBuf[i]);
                    if (!r) continue;
                    data.Visible.Add(r);
                    if (r.shadowCastingMode != ShadowCastingMode.ShadowsOnly)
                    {
                        r.m_RenderedFrame = frameCount;
                        Sprite.RetainVisibleGeometry(r);
                    }
                }
                RenderWorldNative.StampGpuDrivenRenderedFrame(frameCount);

                bool lodChanged = false;
                int gpuNewCount = (int)counts.GpuDrivenNewlyVisibleCount;
                int newCount = (int)counts.NewlyVisibleCount;
                if (gpuNewCount > 0 || newCount > 0)
                {
                    var snapNew = RenderWorldNative.RentRendererList();
                    try
                    {
                        for (int i = 0; i < gpuNewCount; i++)
                        {
                            var r = RenderRegistry.Renderers.SlotAt((int)gpuNewBuf[i]);
                            if (r) snapNew.Add(r);
                        }
                        for (int i = 0; i < newCount; i++)
                        {
                            var r = RenderRegistry.Renderers.SlotAt((int)newVisBuf[i]);
                            if (r) snapNew.Add(r);
                        }
                        for (int i = 0; i < snapNew.Count; i++)
                        {
                            var r = snapNew[i];
                            if (r && r.DeliverVisibleFromNative(frameCount) && hasCamera)
                                lodChanged = true;
                        }
                    }
                    finally
                    {
                        RenderWorldNative.ReturnRendererList(snapNew);
                    }
                }

                // If an OnBecameVisible callback moved the camera or changed LOD bias, re-evaluate once.
                if (lodChanged)
                {
                    var updatedLod = LODGroup.CameraLodParams.For(camera);
                    if (updatedLod.CameraPosition != lodParams.CameraPosition
                        || updatedLod.DistanceOrScaleSq != lodParams.DistanceOrScaleSq
                        || updatedLod.MinLevel != lodParams.MinLevel
                        || updatedLod.Orthographic != lodParams.Orthographic)
                    {
                        lodParams = updatedLod;
                        data.LodParams = lodParams;
                        cullParams.Lod = NativeLodParams.From(true, in lodParams);
                        cullParams.MarkVisible = 1;
                        RenderWorldNative.SyncDynamicRenderers(mask, useCullingBounds: false, prepare: true);
                        counts = RenderWorldNative.CullCameraSrp(
                            in cullParams,
                            out visBuf,
                            out newVisBuf,
                            out _,
                            out _);
                        data.Visible.Clear();
                        visCount = (int)counts.VisibleCount;
                        if (data.VisibleSlots.Length < visCount)
                            data.VisibleSlots = new uint[Math.Max(visCount, Math.Max(64, data.VisibleSlots.Length * 2))];
                        if (visCount > 0) Array.Copy(visBuf, 0, data.VisibleSlots, 0, visCount);
                        data.VisibleSlotCount = visCount;
                        data.VisibleSlotsLayoutEpoch = RenderRegistry.Renderers.SlotLayoutEpoch;
                        for (int i = 0; i < visCount; i++)
                        {
                            var r = RenderRegistry.Renderers.SlotAt((int)visBuf[i]);
                            if (!r) continue;
                            data.Visible.Add(r);
                            if (r.shadowCastingMode != ShadowCastingMode.ShadowsOnly)
                            {
                                r.m_RenderedFrame = frameCount;
                                Sprite.RetainVisibleGeometry(r);
                            }
                        }
                        int reNewCount = (int)counts.NewlyVisibleCount;
                        if (reNewCount > 0)
                        {
                            var snapReNew = RenderWorldNative.RentRendererList();
                            try
                            {
                                for (int i = 0; i < reNewCount; i++)
                                {
                                    var r = RenderRegistry.Renderers.SlotAt((int)newVisBuf[i]);
                                    if (r) snapReNew.Add(r);
                                }
                                for (int i = 0; i < snapReNew.Count; i++)
                                {
                                    var r = snapReNew[i];
                                    if (r) r.DeliverVisibleFromNative(frameCount);
                                }
                            }
                            finally
                            {
                                RenderWorldNative.ReturnRendererList(snapReNew);
                            }
                        }
                    }
                }
            }
            else
            {
                int lodPass = hasCamera ? LODGroup.NextCullPass() : 0;
                foreach (var renderer in RenderRegistry.Renderers)
                {
                    // A live renderer's state read directly (the culling runs on the main thread).
                    if (!renderer || renderer.forceRenderingOff || !renderer.m_Enabled) continue;
                    var go = renderer.m_GameObject;
                    if (!go.ActiveInHierarchyNoThrow) continue;
                    if ((go.EffectiveSceneCullingMask & cameraSceneMask) == 0UL) continue;
                    // The reflection probe a renderer is anchored to is listed whether or not the
                    // renderer is seen (measured: tests/projects/reflprobecull anchor.*).
                    if (renderer.probeAnchor is { } anchor && anchor && anchor.TryGetComponent<ReflectionProbe>(out var anchorProbe)) anchored.Add(anchorProbe);
                    if (renderer.m_GpuDriven)
                    {
                        // GPU-driven rendering draws it and decides what is seen: every culling marks
                        // it visible, whatever its layer, its place and its LOD level (measured:
                        // tests/projects/residentdrawer, every level of a drawer's LOD group, a
                        // renderer on a layer the camera does not draw, and renderers behind the
                        // camera casting no shadows are all visible).
                        if (renderer.MarkRendered() && hasCamera)
                        {
                            // OnBecameVisible scripts may move the camera or change LOD state.
                            lodParams = LODGroup.CameraLodParams.For(camera);
                            lodPass = LODGroup.NextCullPass();
                        }
                        continue;
                    }
                    if ((mask & (1u << go.m_Layer)) == 0) continue;
                    if (hasCamera && renderer.m_LODGroup is { } lodGroup && lodGroup && !lodGroup.Draws(renderer, in lodParams, lodPass)) continue;
                    data.Renderers.Add(renderer);
                    renderer.PrepareCullingBounds();
                    bool inView = InsidePlanes(planes, absNormals, renderer.bounds);
                    if (inView || !FrameBuilder.Culler.TrustsBounds(renderer))
                    {
                        data.Visible.Add(renderer);
                        if (!inView || renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly) continue;
                        // Visible from the culling on, as with the built-in pipeline.
                        if (renderer.MarkRendered() && hasCamera)
                        {
                            // OnBecameVisible scripts may move the camera or change LOD state.
                            lodParams = LODGroup.CameraLodParams.For(camera);
                            lodPass = LODGroup.NextCullPass();
                        }
                        Sprite.RetainVisibleGeometry(renderer);
                    }
                }
            }
            // Meshes queued with Graphics.DrawMesh and its kin are culled as renderers are, by
            // their world bounds (set ones, else their mesh's). A draw queued for this camera
            // alone is taken by this culling, as the built-in pipeline's next render of the
            // camera takes it.
            foreach (var q in Unbound.Runtime.Immediate.Queued)
            {
                if (q.Camera != null && q.Camera != camera) continue;
                if ((mask & (1u << q.Layer)) == 0) continue;
                data.Queued.Add(q);
                if (InsidePlanes(planes, absNormals, q.WorldBounds ?? FrameBuilder.WorldBounds(q.Mesh.bounds, q.Matrix))) data.QueuedVisible.Add(q);
            }
            Unbound.Runtime.Immediate.TakeCameraDraws(camera);
            Unbound.Runtime.BatchCulling.CullCamera(data, ref parameters, camera);
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            var lights = s_VisibleLights;
            CollectVisibleLights(ref parameters, camera != null ? cameraSceneMask : LightingGlobals.ActiveSceneCullingMask, lights);
            data.Lights = new NativeArray<VisibleLight>(lights.Count, Allocator.Persistent);
            for (int i = 0; i < lights.Count; i++)
            {
                var rect = camera != null ? new Rect(0, 0, camera.pixelWidth, camera.pixelHeight) : default;
                data.Lights[i] = new VisibleLight(lights[i], rect, linear, lights[i].type != LightType.Directional, false);
            }
            data.OffscreenVertexLights = new NativeArray<VisibleLight>(0, Allocator.Persistent);
            // The enabled reflection probes whose boxes, rotated with the probe, touch the view, and
            // those a renderer is anchored to, with or without a texture, whatever the camera's
            // culling mask, in the probes' order (ReflectionProbe.s_CullOrder) and then by the
            // parameters' sorting (measured: tests/projects/reflprobecull grid.*, anchor.*,
            // notexture, layer.maskedOut, sort.*).
            var probes = s_Probes;
            probes.Clear();
            foreach (var probe in ReflectionProbe.s_CullOrder)
                if (probe && probe.isActiveAndEnabled && (anchored.Contains(probe) || ProbeInsidePlanes(planes, probe.Drawn))) probes.Add(probe);
            anchored.Clear();
            SortProbes(probes, parameters.reflectionProbeSortingCriteria);
            data.Probes = new NativeArray<VisibleReflectionProbe>(probes.Count, Allocator.Persistent);
            for (int i = 0; i < probes.Count; i++)
            {
                var p = probes[i];
                data.Probes[i] = new VisibleReflectionProbe(p);
            }
            if (SkinningNative.HasBatch && data.Visible.Count > 1)
            {
                s_SkinBatchScratch.Clear();
                for (int i = 0; i < data.Visible.Count; i++)
                    if (data.Visible[i] is SkinnedMeshRenderer smr && smr.NeedsSkinForCurrentPass)
                        s_SkinBatchScratch.Add(smr);
                if (s_SkinBatchScratch.Count >= 2)
                    SkinnedMeshRenderer.SkinBatch(CollectionsMarshal.AsSpan(s_SkinBatchScratch));
                s_SkinBatchScratch.Clear();
            }
            var id = (IntPtr)(++s_Next);
            s_Results[id] = data;
            return id;
        }

        /// <summary>The cameras with emitted UI geometry in the pipeline's current render.</summary>
        static readonly List<Camera> s_Emitting = new List<Camera>();
        static readonly List<SkinnedMeshRenderer> s_SkinBatchScratch = new List<SkinnedMeshRenderer>();

        /// <summary>One more copy of the camera's canvases in its cullings that follow in this
        /// render (ScriptableRenderContext.EmitGeometryForCamera, EmitWorldGeometryForSceneView).</summary>
        internal static void EmitUI(Camera camera)
        {
            if (camera is null) return;
            if (camera.m_EmittedUI++ == 0) s_Emitting.Add(camera);
        }

        /// <summary>How many times a culling of <paramref name="camera"/> draws its canvases: once
        /// for every camera type but Preview, whose cullings draw none, plus once per emission
        /// made before it in this render: an emission after a culling is not in it, and every
        /// later culling of the camera takes it too (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/emitgeometry: Game, Reflection, Preview and SceneView cameras,
        /// Game.emitAfterCull and Game.cullTwice; nothing emitted carries over to the next render).</summary>
        static int TakeCanvasCopies(Camera camera)
        {
            if (camera is null) return 0;
            return (camera.cameraType == CameraType.Preview ? 0 : 1) + camera.m_EmittedUI;
        }

        /// <summary>Saves any outer render's emitted UI state before a nested pipeline render.</summary>
        internal static List<(Camera Camera, int Count)> PushRender()
        {
            if (s_Emitting.Count == 0) return null;
            var saved = new List<(Camera, int)>(s_Emitting.Count);
            foreach (var camera in s_Emitting)
            {
                saved.Add((camera, camera.m_EmittedUI));
                camera.m_EmittedUI = 0;
            }
            s_Emitting.Clear();
            return saved;
        }

        /// <summary>Drops the emissions no culling took when a pipeline's render ends, restoring
        /// any outer render's emissions when nested.</summary>
        internal static void EndRender(List<(Camera Camera, int Count)> restore = null)
        {
            foreach (var camera in s_Emitting) camera.m_EmittedUI = 0;
            s_Emitting.Clear();
            if (restore != null)
            {
                foreach (var (camera, count) in restore)
                {
                    if (count > 0)
                    {
                        camera.m_EmittedUI = count;
                        s_Emitting.Add(camera);
                    }
                }
            }
        }

        static readonly List<Light> s_VisibleLights = new List<Light>();
        static readonly List<(Light Light, float Distance, int Order)> s_LocalLights = new List<(Light, float, int)>();
        /// <summary>The nearest first; equal distances in the enabling order.</summary>
        static readonly Comparison<(Light Light, float Distance, int Order)> s_NearestFirst = (a, b) =>
        {
            int c = a.Distance.CompareTo(b.Distance);
            return c != 0 ? c : a.Order.CompareTo(b.Order);
        };

        /// <summary>
        /// The visible lights: the enabled realtime lights of at least 0.001 intensity whose culling
        /// mask shares a layer with the culling's and that reach the view; directional ones first
        /// (their order among themselves is unspecified: brightest first here), then the spot
        /// lights, then the point lights. With a maximum (maximumVisibleLights ≥ 0) the local
        /// lights nearest the culling origin are kept, as many as the directional ones leave, and
        /// each kind is in that order, the nearest first. Matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/urp light-order.jsonl (visible_order, visible_limit, culling_mask).
        /// </summary>
        static void CollectVisibleLights(ref ScriptableCullingParameters parameters, ulong activeLightSceneMask, List<Light> lights)
        {
            lights.Clear();
            if (Unbound.Runtime.LightingGlobals.UseSceneHeadlight)
                return;
            var local = s_LocalLights;
            local.Clear();
            var origin = parameters.origin;
            // The light's own layer does not matter (measured: the URP probe's camera_stack, an
            // overlay camera that sees one layer is lit by a light on another); its culling mask does.
            // Lights baked alone are not visible lights (they light through lightmaps and probes).
            // Local lights outside the frustum are not visible (measured: ShadowCasterCulling).
            int camPlaneCount = parameters.cullingPlaneCount;
            Span<Plane> camPlanes = camPlaneCount <= 16 ? stackalloc Plane[camPlaneCount] : new Plane[camPlaneCount];
            for (int pi = 0; pi < camPlaneCount; pi++) camPlanes[pi] = parameters.GetCullingPlane(pi);
            foreach (var l in Light.s_Enabled)
            {
                if (!l || !l.isActiveAndEnabled || l.IsFullyBaked || l.intensity < Unbound.Runtime.LightImportance.MinimumVisibleIntensity) continue;
                if (l.m_GameObject != null && (l.m_GameObject.EffectiveStageSceneCullingMask & activeLightSceneMask) == 0UL) continue;
                if ((l.cullingMask & (int)parameters.cullingMask) == 0 || !ShadowCasterCulling.LightVisible(l, camPlanes)) continue;
                if (l.type == LightType.Directional) lights.Add(l);
                else local.Add((l, (l.transform.position - origin).sqrMagnitude, local.Count));
            }
            lights.Sort(s_BrightestFirst);
            int max = parameters.maximumVisibleLights;
            if (max >= 0)
            {
                if (lights.Count > max) lights.RemoveRange(max, lights.Count - max);
                local.Sort(s_NearestFirst);
                int keep = Math.Max(0, max - lights.Count);
                if (local.Count > keep) local.RemoveRange(keep, local.Count - keep);
            }
            foreach (var (l, _, _) in local) if (l.type == LightType.Spot) lights.Add(l);
            foreach (var (l, _, _) in local) if (l.type == LightType.Point) lights.Add(l);
            foreach (var (l, _, _) in local) if (l.type != LightType.Spot && l.type != LightType.Point) lights.Add(l);
            local.Clear();
        }

        static readonly Comparison<Light> s_BrightestFirst = (a, b) => (b.intensity * b.color.grayscale).CompareTo(a.intensity * a.color.grayscale);

        static readonly HashSet<ReflectionProbe> s_AnchoredProbes = new HashSet<ReflectionProbe>();
        static readonly List<ReflectionProbe> s_Probes = new List<ReflectionProbe>();

        /// <summary>Whether a probe's box, placed and rotated as the probe (its center offset
        /// rotated too, its scale ignored), is on the inner side of every plane, tested plane by
        /// plane as the renderers' boxes are (measured: tests/projects/reflprobecull grid.*, 2793
        /// placements of seven boxes and rotations).</summary>
        static bool ProbeInsidePlanes(ReadOnlySpan<Plane> planes, in ReflectionProbe.Placement placement)
        {
            var rotation = placement.Rotation;
            var center = placement.Position + rotation * placement.Offset;
            var half = placement.Size * 0.5f;
            var x = rotation * Vector3.right;
            var y = rotation * Vector3.up;
            var z = rotation * Vector3.forward;
            for (int i = 0; i < planes.Length; i++)
            {
                var n = planes[i].normal;
                float radius = Mathf.Abs(Vector3.Dot(n, x)) * half.x + Mathf.Abs(Vector3.Dot(n, y)) * half.y + Mathf.Abs(Vector3.Dot(n, z)) * half.z;
                if (Vector3.Dot(n, center) + planes[i].distance < -radius) return false;
            }
            return true;
        }

        /// <summary>Sorts culled probes stably by the criteria: importance from the least
        /// important, size from the largest box (by its extents' squared length), both
        /// importance then size, or none (measured: tests/projects/reflprobecull sort.*,
        /// sort.Size.metric, anchor.order.*).</summary>
        static void SortProbes(List<ReflectionProbe> probes, ReflectionProbeSortingCriteria criteria)
        {
            bool importance = criteria is ReflectionProbeSortingCriteria.Importance or ReflectionProbeSortingCriteria.ImportanceThenSize;
            bool size = criteria is ReflectionProbeSortingCriteria.Size or ReflectionProbeSortingCriteria.ImportanceThenSize;
            if (!importance && !size) return;
            // Insertion sort: stable, and the lists are short.
            for (int i = 1; i < probes.Count; i++)
            {
                var probe = probes[i];
                var placement = probe.Drawn;
                int j = i - 1;
                while (j >= 0 && After(probes[j].Drawn, placement))
                {
                    probes[j + 1] = probes[j];
                    j--;
                }
                probes[j + 1] = probe;
            }

            bool After(in ReflectionProbe.Placement a, in ReflectionProbe.Placement b)
            {
                if (importance && a.Importance != b.Importance) return a.Importance > b.Importance;
                return size && (a.Size * 0.5f).sqrMagnitude < (b.Size * 0.5f).sqrMagnitude;
            }
        }

        /// <summary>Whether bounds touch the inside of every culling plane (planes face inwards).</summary>
        static bool InsidePlanes(ReadOnlySpan<Plane> planes, ReadOnlySpan<Vector3> absNormals, Bounds bounds)
        {
            var c = bounds.center;
            var e = bounds.extents;
            for (int i = 0; i < planes.Length; i++)
            {
                var plane = planes[i];
                var n = plane.normal;
                var an = absNormals[i];
                float radius = an.x * e.x + an.y * e.y + an.z * e.z;
                if (Vector3.Dot(n, c) + plane.distance < -radius) return false;
            }
            return true;
        }

        static readonly Stack<CullingData> s_Free = new Stack<CullingData>();

        /// <summary>Frees the frame's culling results (each frame's end). Renderers no culling
        /// and no shadow caster list took become invisible early in the next frame
        /// (<see cref="Renderer.NotifyInvisible"/>).</summary>
        internal static void EndFrame()
        {
            // Emissions no scriptable render took (the built-in pipeline renders) end too.
            EndRender();
            Unbound.Runtime.BatchCulling.DeliverErrors();
            foreach (var data in s_Results.Values)
            {
                data.Reset();
                s_Free.Push(data);
            }
            s_Results.Clear();
            RendererLists.EndFrame();
            FrameBuilder.EndFrameShadowSlotCache();
        }

        /// <summary>Clears culling results and scratch light/probe lists during Edit-startup domain
        /// reload so destroyed lights, probes, or cameras cannot pin an unloading collectible
        /// domain.</summary>
        internal static void ClearDomainState()
        {
            EndFrame();
            RenderPasses.End();
            RendererLists.ClearDomainState();
            ScriptableRenderContext.ClearDomainState();
            s_VisibleLights.Clear();
            s_LocalLights.Clear();
            s_Probes.Clear();
            s_AnchoredProbes.Clear();
            s_InstancedLightObjectSlot.Clear();
            Array.Clear(s_NativeLightRenderers, 0, s_NativeLightRenderers.Length);
        }
    }

    /// <summary>Renderer lists: what a pipeline asked to draw, drawn when a command buffer draws
    /// the list (the draws pick passes by LightMode, sorted as the drawing settings say).</summary>
    internal static class RendererLists
    {
        enum Kind : byte { Renderers, Skybox, UIOverlay, Empty, Shadows }

        struct Entry
        {
            internal Kind Kind;
            internal RendererListParams Params;
            internal RenderStateBlock? StateBlock;
            /// <summary>Per-tag state blocks (<see cref="RendererListParams.tagValues"/>): a draw
            /// takes the block of its material's tag value, else of the empty tag; null without.</summary>
            internal TaggedStates Tagged;
            internal Camera Camera;
            /// <summary>Optional view/projection override for skybox renderer lists.</summary>
            internal bool HasCustomSkyboxMatrices;
            internal Matrix4x4 CustomSkyboxView;
            internal Matrix4x4 CustomSkyboxProjection;
            /// <summary>A UI overlay list's part of the UI.</summary>
            internal UISubset UISubset;
            internal ShadowDrawingSettings ShadowSettings;
            /// <summary>A shadow list's culling split (-1: none known).</summary>
            internal int Split;
        }

        static readonly List<Entry> s_Lists = new List<Entry>();
        static readonly List<TaggedStates> s_TaggedPool = new List<TaggedStates>();
        static int s_TaggedUsed;
        static readonly Stack<List<ShaderTagId>> s_PassNamePool = new Stack<List<ShaderTagId>>();

        static RendererList Add(in Entry entry)
        {
            s_Lists.Add(entry);
            return new RendererList(UIntPtr.Zero, (uint)(s_Lists.Count - 1));
        }

        internal static bool IsValid(RendererList list) => list.index < s_Lists.Count;

        /// <summary>The culling split a shadow list draws (-1: none known).</summary>
        internal static int SplitOf(RendererList list) => IsValid(list) ? s_Lists[(int)list.index].Split : -1;

        internal static RendererList Empty() => Add(new Entry { Kind = Kind.Empty });
        internal static RendererList Skybox(Camera camera) => Add(new Entry { Kind = Kind.Skybox, Camera = camera });
        internal static RendererList Skybox(Camera camera, in Matrix4x4 projection, in Matrix4x4 view) =>
            Add(new Entry { Kind = Kind.Skybox, Camera = camera, HasCustomSkyboxMatrices = true, CustomSkyboxProjection = projection, CustomSkyboxView = view });
        internal static RendererList UIOverlay(Camera camera, UISubset subset) => Add(new Entry { Kind = Kind.UIOverlay, Camera = camera, UISubset = subset });
        /// <summary>A light's shadow caster list. Settings without a split index (URP makes one
        /// list per cascade or cube face from the same settings) take the light's splits in the
        /// order its lists are made in the culling: the first list the first split (measured:
        /// tests/projects/brg split_masks, URP's two cascades, whose lists the Editor draws with
        /// the first and the second split's casters).</summary>
        internal static RendererList Shadows(ShadowDrawingSettings settings)
        {
            int split = settings.splitIndex;
            var data = settings.cullingResults.Data;
            if (split < 0 && data != null)
            {
                data.ShadowListsMade.TryGetValue(settings.lightIndex, out split);
                data.ShadowListsMade[settings.lightIndex] = split + 1;
            }
            return Add(new Entry { Kind = Kind.Shadows, ShadowSettings = settings, Split = split });
        }

        static TaggedStates RentTagged(ShaderTagId tag, bool passTag, NativeArray<ShaderTagId> values, NativeArray<RenderStateBlock> blocks)
        {
            TaggedStates state;
            if (s_TaggedUsed < s_TaggedPool.Count) state = s_TaggedPool[s_TaggedUsed];
            else s_TaggedPool.Add(state = new TaggedStates());
            s_TaggedUsed++;
            state.Set(tag, passTag, values, blocks);
            return state;
        }

        internal static RendererList Create(RendererListParams p, RenderStateBlock? stateBlock = null)
        {
            if (p == RendererListParams.Invalid) return RendererList.nullRendererList;
            TaggedStates tagged = null;
            if (!stateBlock.HasValue && p.stateBlocks.HasValue && p.stateBlocks.Value.IsCreated && p.stateBlocks.Value.Length > 0)
            {
                // Without tag values the first block is every draw's; with them, each draw takes
                // the block of its tag (the arrays may be disposed once the list is made).
                if (p.tagValues.HasValue && p.tagValues.Value.IsCreated && p.tagName != ShaderTagId.none)
                    tagged = RentTagged(p.tagName, p.isPassTagName, p.tagValues.Value, p.stateBlocks.Value);
                else
                    stateBlock = p.stateBlocks.Value[0];
            }
            return Add(new Entry { Kind = Kind.Renderers, Params = p, StateBlock = stateBlock, Tagged = tagged });
        }

        /// <summary>A renderer list's state blocks by tag value (RendererListParams.tagName,
        /// tagValues, stateBlocks): as the DrawRenderers documentation gives it, a draw takes the
        /// block of the first value that is its tag's (its SubShader's tag, or with isPassTagName
        /// its drawn pass's), the default (empty) value matching any draw. A draw no value
        /// matches has no override (inferred: unmeasured).</summary>
        internal sealed class TaggedStates
        {
            string m_Tag;
            ShaderTagId m_TagId;
            string[] m_Values = Array.Empty<string>();
            RenderStateBlock[] m_Blocks = Array.Empty<RenderStateBlock>();
            int m_Count;
            internal bool PassTag;

            internal TaggedStates() { }

            internal TaggedStates(ShaderTagId tag, bool passTag, ShaderTagId[] values, RenderStateBlock[] blocks)
            {
                m_Tag = tag.name;
                m_TagId = tag;
                PassTag = passTag;
                int n = Math.Min(values.Length, blocks.Length);
                m_Count = n;
                m_Values = new string[n];
                m_Blocks = new RenderStateBlock[n];
                for (int i = 0; i < n; i++)
                {
                    m_Values[i] = values[i].name ?? "";
                    m_Blocks[i] = blocks[i];
                }
            }

            internal void Set(ShaderTagId tag, bool passTag, NativeArray<ShaderTagId> values, NativeArray<RenderStateBlock> blocks)
            {
                m_Tag = tag.name;
                m_TagId = tag;
                PassTag = passTag;
                int n = Math.Min(values.Length, blocks.Length);
                m_Count = n;
                if (m_Values.Length < n)
                {
                    m_Values = new string[n];
                    m_Blocks = new RenderStateBlock[n];
                }
                for (int i = 0; i < n; i++)
                {
                    m_Values[i] = values[i].name ?? "";
                    m_Blocks[i] = blocks[i];
                }
            }

            internal void Reset()
            {
                m_Tag = null;
                m_TagId = default;
                Array.Clear(m_Values, 0, m_Count);
                m_Count = 0;
                PassTag = false;
            }

            /// <summary>The index of the first of <paramref name="values"/> that is
            /// <paramref name="value"/> or empty (any draw's); -1 for none.</summary>
            internal static int Match(string value, string[] values) => Match(value, values, values.Length);

            static int Match(string value, string[] values, int count)
            {
                for (int i = 0; i < count; i++)
                    if (values[i].Length == 0 || values[i] == value) return i;
                return -1;
            }

            /// <summary>The block index for a draw of <paramref name="material"/> (the drawn one:
            /// an override material where the list has one) with its pass <paramref name="pass"/>
            /// (-1 when unknown, which only a pass tag needs), -1 for no override.</summary>
            internal int IndexFor(Material material, int pass)
            {
                string value = PassTag
                    ? (pass >= 0 && material.shader != null ? material.shader.FindPassTagValue(pass, m_TagId).name ?? "" : "")
                    : material.DrawnSubShaderTag(m_Tag) ?? "";
                return Match(value, m_Values, m_Count);
            }

            internal RenderStateBlock? Block(int index) =>
                index >= 0 && index < m_Count && m_Blocks[index].mask != RenderStateMask.Nothing ? m_Blocks[index] : null;
        }

        internal static RendererListStatus Status(RendererList list)
        {
            if (list.index >= s_Lists.Count) return RendererListStatus.kRendererListInvalid;
            var e = s_Lists[(int)list.index];
            if (e.Kind == Kind.Empty) return RendererListStatus.kRendererListEmpty;
            if (e.Kind == Kind.Renderers)
            {
                var data = e.Params.cullingResults.Data;
                if (data == null || data.Visible.Count == 0 && data.QueuedVisible.Count == 0 && data.Batches.Count == 0) return RendererListStatus.kRendererListEmpty;
            }
            return RendererListStatus.kRendererListPopulated;
        }

        internal static void EndFrame()
        {
            s_Lists.Clear();
            for (int i = 0; i < s_TaggedUsed; i++) s_TaggedPool[i].Reset();
            s_TaggedUsed = 0;
        }

        internal static void ClearDomainState()
        {
            EndFrame();
            s_TaggedPool.Clear();
            s_PassNamePool.Clear();
        }

        internal static void DrawUIOverlay(Camera camera, UISubset subset = UISubset.All) => FrameBuilder.DrawOverlayCanvases(camera, subset);

        /// <summary>Draws a list now (on the stream).</summary>
        internal static void Draw(RendererList list)
        {
            if (list.index >= s_Lists.Count) return;
            var e = s_Lists[(int)list.index];
            switch (e.Kind)
            {
                case Kind.Renderers: DrawRenderers(in e); break;
                case Kind.UIOverlay: DrawUIOverlay(e.Camera, e.UISubset); break;
                case Kind.Skybox:
                    if (e.HasCustomSkyboxMatrices) FrameBuilder.DrawSkybox(e.Camera, e.CustomSkyboxView, e.CustomSkyboxProjection);
                    else FrameBuilder.DrawSkybox(e.Camera);
                    break;
                case Kind.Shadows: DrawShadowCasters(e.ShadowSettings, e.Split); break;
            }
        }

        static readonly ShaderTagId s_ShadowCaster = new ShaderTagId("ShadowCaster");
        static readonly List<ShaderTagId> s_ShadowCasterPassNames = new List<ShaderTagId> { s_ShadowCaster };

        /// <summary>A light's shadow casters: the culled renderers that cast shadows, with their
        /// ShadowCaster pass (front to back, by queue).</summary>
        static void DrawShadowCasters(ShadowDrawingSettings settings, int split)
        {
            var data = settings.cullingResults.Data;
            if (data == null || data.Camera == null) return;
            var drawing = new DrawingSettings(s_ShadowCaster, new SortingSettings(data.Camera) { criteria = SortingCriteria.CommonOpaque });
            int lightLayerMask = -1;
            uint renderingMask = uint.MaxValue;
            if (Compat.RenderingMeasured
                && settings.lightIndex >= 0 && settings.lightIndex < data.Lights.Length
                && data.Lights[settings.lightIndex].light is { } light)
            {
                lightLayerMask = light.cullingMask;
                if (settings.useRenderingLayerMaskTest)
                    renderingMask = (uint)light.renderingLayerMask;
            }
            var filtering = new FilteringSettings(RenderQueueRange.all, lightLayerMask)
            {
                renderingLayerMask = renderingMask,
                batchLayerMask = Compat.RenderingMeasured ? settings.batchLayerMask : uint.MaxValue,
            };
            FrameBuilder.DrawRendererList(data, drawing, filtering, s_ShadowCasterPassNames, shadows: settings.objectsFilter, shadowLight: settings.lightIndex, shadowSplit: split, shadowCulling: settings.splitData);
        }

        static void DrawRenderers(in Entry e)
        {
            var data = e.Params.cullingResults.Data;
            if (data == null || data.Camera == null) return;
            var block = e.StateBlock.HasValue && e.StateBlock.Value.mask != RenderStateMask.Nothing ? e.StateBlock : null;
            if (block.HasValue) GfxStream.StateOverride(block);
            var drawing = e.Params.drawSettings;
            var filtering = e.Params.filteringSettings;
            var passNames = s_PassNamePool.Count > 0 ? s_PassNamePool.Pop() : new List<ShaderTagId>(4);
            try
            {
                drawing.FillPassNames(passNames);
                FrameBuilder.DrawRendererList(data, drawing, filtering, passNames, tagged: e.Tagged);
            }
            finally
            {
                passNames.Clear();
                s_PassNamePool.Push(passNames);
                if (block.HasValue) GfxStream.StateOverride(null);
            }
        }
    }

    /// <summary>Render passes (BeginRenderPass/subpasses): each subpass draws into its color
    /// outputs (several at once: the fragment program's outputs in order) and the depth
    /// attachment, each attachment cleared as its load action says the first time a subpass
    /// uses it. Its inputs are read as textures: input i is the global `_UnityFBInput{i}`,
    /// which programs read framebuffer input i from (their own fallback where the device has no
    /// subpass inputs; the shader compiler's on devices that do).</summary>
    internal static class RenderPasses
    {
        static AttachmentDescriptor[] s_Attachments = new AttachmentDescriptor[AttachmentIndexArray.MaxAttachments + 1];
        /// <summary>Per attachment, the temporary texture of one without a target (see <see cref="Target"/>).</summary>
        static RenderTexture[] s_Transient = new RenderTexture[AttachmentIndexArray.MaxAttachments + 1];
        static int s_Width, s_Height, s_Samples = 1;
        static int s_AttachmentCount;
        static int s_Depth = -1;
        /// <summary>The attachments cleared so far in this pass, one bit per index.</summary>
        static ulong s_Cleared;
        static readonly int[] s_Colors = new int[AttachmentIndexArray.MaxAttachments];
        static readonly int[] s_Inputs = new int[AttachmentIndexArray.MaxAttachments];
        static readonly string[] s_InputNames = InputNames();

        static string[] InputNames()
        {
            var names = new string[AttachmentIndexArray.MaxAttachments];
            for (int i = 0; i < names.Length; i++) names[i] = "_UnityFBInput" + i;
            return names;
        }
        /// <summary>The context attachments resolve in (reused by every subpass).</summary>
        static readonly CommandBuffer.Context s_Context = new CommandBuffer.Context();
        /// <summary>The attachment index of each bound output of the current subpass.</summary>
        static readonly int[] s_Outputs = new int[AttachmentIndexArray.MaxAttachments];
        /// <summary>Per output count, a handle array (SetTargets takes its own copy).</summary>
        static readonly ulong[][] s_Handles = NewHandles();

        static ulong[][] NewHandles()
        {
            var handles = new ulong[AttachmentIndexArray.MaxAttachments + 1][];
            for (int i = 0; i < handles.Length; i++) handles[i] = new ulong[i];
            return handles;
        }

        internal static void Begin(NativeArray<AttachmentDescriptor> attachments, int depthAttachmentIndex, int width, int height, int samples = 1) =>
            Begin(attachments.IsCreated ? attachments.AsReadOnlySpan() : ReadOnlySpan<AttachmentDescriptor>.Empty, depthAttachmentIndex, width, height, samples);

        internal static void Begin(ReadOnlySpan<AttachmentDescriptor> attachments, int depthAttachmentIndex, int width, int height, int samples = 1)
        {
            ReleaseTransient();
            if (s_Attachments.Length < attachments.Length)
            {
                s_Attachments = new AttachmentDescriptor[attachments.Length];
                s_Transient = new RenderTexture[attachments.Length];
            }
            attachments.CopyTo(s_Attachments);
            s_AttachmentCount = attachments.Length;
            s_Depth = depthAttachmentIndex;
            s_Cleared = 0;
            s_Width = width;
            s_Height = height;
            s_Samples = Math.Max(samples, 1);
        }

        internal static void Begin(NativeArray<AttachmentDescriptor> attachments, int depthAttachmentIndex, NativeArray<SubPassDescriptor> subPasses, int width, int height, int samples) =>
            Begin(attachments.IsCreated ? attachments.AsReadOnlySpan() : ReadOnlySpan<AttachmentDescriptor>.Empty,
                depthAttachmentIndex,
                subPasses.IsCreated ? subPasses.AsReadOnlySpan() : ReadOnlySpan<SubPassDescriptor>.Empty,
                width, height, samples);

        internal static void Begin(ReadOnlySpan<AttachmentDescriptor> attachments, int depthAttachmentIndex, ReadOnlySpan<SubPassDescriptor> subPasses, int width, int height, int samples)
        {
            Begin(attachments, depthAttachmentIndex, width, height, samples);
            if (subPasses.Length > 0) SubPass(subPasses[0].colorOutputs, subPasses[0].inputs);
        }

        internal static void Next(NativeArray<SubPassDescriptor> subPasses, ref int index) =>
            Next(subPasses.IsCreated ? subPasses.AsReadOnlySpan() : ReadOnlySpan<SubPassDescriptor>.Empty, ref index);

        internal static void Next(ReadOnlySpan<SubPassDescriptor> subPasses, ref int index)
        {
            index++;
            if (index < subPasses.Length) SubPass(subPasses[index].colorOutputs, subPasses[index].inputs);
        }

        static void SubPass(in AttachmentIndexArray colors, in AttachmentIndexArray inputs)
        {
            int count = Math.Min(colors.Length, s_Colors.Length);
            for (int i = 0; i < count; i++) s_Colors[i] = colors[i];
            int inputCount = Math.Min(inputs.Length, s_Inputs.Length);
            for (int i = 0; i < inputCount; i++) s_Inputs[i] = inputs[i];
            SubPass(new ReadOnlySpan<int>(s_Colors, 0, count), new ReadOnlySpan<int>(s_Inputs, 0, inputCount));
        }

        static bool Valid(int index) => index >= 0 && index < s_AttachmentCount;

        /// <summary>An attachment's texture: its target, else (an attachment without one, which
        /// lives only inside the pass, as the render graph leaves the G-buffer when its subpasses
        /// read it as inputs) a temporary texture of its format and the pass's size, kept until the
        /// pass ends.</summary>
        static Texture Target(int index, CommandBuffer.Context context)
        {
            var target = s_Attachments[index].loadStoreTarget;
            if (target.Type != BuiltinRenderTextureType.None)
                return CommandBuffer.Resolve(target, context);
            if (s_Transient[index] == null)
            {
                var format = s_Attachments[index].graphicsFormat;
                bool depth = UnityEngine.Experimental.Rendering.GraphicsFormatUtility.IsDepthStencilFormat(format);
                var none = UnityEngine.Experimental.Rendering.GraphicsFormat.None;
                var desc = new RenderTextureDescriptor(s_Width, s_Height, depth ? none : format, depth ? format : none)
                {
                    msaaSamples = s_Samples,
                };
                s_Transient[index] = RenderTexture.GetTemporary(desc);
            }
            return s_Transient[index];
        }

        static void ReleaseTransient()
        {
            for (int i = 0; i < s_Transient.Length; i++)
            {
                if (s_Transient[i] != null) RenderTexture.ReleaseTemporary(s_Transient[i]);
                s_Transient[i] = null;
            }
        }

        /// <summary>Whether the attachment clears now: its load action is Clear and no subpass of
        /// this pass used it yet.</summary>
        static bool ClearsNow(int index)
        {
            if (!Valid(index) || s_Attachments[index].loadAction != RenderBufferLoadAction.Clear) return false;
            ulong bit = 1UL << Math.Min(index, 63);
            if ((s_Cleared & bit) != 0) return false;
            s_Cleared |= bit;
            return true;
        }

        internal static void SubPass(ReadOnlySpan<int> colors) => SubPass(colors, ReadOnlySpan<int>.Empty);

        internal static void SubPass(ReadOnlySpan<int> colors, ReadOnlySpan<int> inputs)
        {
            var context = s_Context;
            context.Camera = ScriptableRenderContext.CurrentCamera;
            context.CameraTarget = context.Camera != null ? context.Camera.targetTexture : null;
            ulong depth = Valid(s_Depth) ? TextureHandles.Of(Target(s_Depth, context)) : GfxStream.NoTexture;
            for (int i = 0; i < inputs.Length && i < s_InputNames.Length; i++)
                if (Valid(inputs[i]))
                    GfxStream.GlobalTexture(s_InputNames[i], TextureHandles.Of(Target(inputs[i], context)));
            int outputs = 0;
            Texture first = null;
            foreach (int index in colors)
                if (Valid(index) && outputs < s_Colors.Length) outputs++;
            var handles = s_Handles[outputs];
            // The outputs that clear now, one bit per output.
            int n = 0, clearing = 0, clears = 0, cleared = -1;
            foreach (int index in colors)
            {
                if (!Valid(index) || n >= outputs) continue;
                var texture = Target(index, context);
                first ??= texture;
                if (ClearsNow(index))
                {
                    clearing |= 1 << n;
                    clears++;
                    cleared = index;
                }
                s_Outputs[n] = index;
                handles[n++] = TextureHandles.Of(texture);
            }
            // Each clearing output to its own color, before the outputs are bound together; a
            // single clear of several outputs to its color on the measured device.
            bool fill = clears == 1 && outputs > 1 && Compat.SingleSubpassClearFillsOutputs;
            for (int i = 0; i < outputs && clears > 0; i++)
            {
                if (!fill && (clearing & (1 << i)) == 0) continue;
                GfxStream.SetTarget(handles[i], 0);
                GfxStream.Clear(GfxStream.ClearColor, s_Attachments[fill ? cleared : s_Outputs[i]].clearColor);
            }
            if (outputs == 0 && Valid(s_Depth))
            {
                // A depth-only pass draws into the depth attachment's own texture.
                first = Target(s_Depth, context);
                RenderTexture.SetActiveQuietly(first as RenderTexture);
                GfxStream.SetTarget(depth, 0);
            }
            else
            {
                RenderTexture.SetActiveQuietly(first as RenderTexture);
                if (outputs <= 1) GfxStream.SetTarget(outputs == 0 ? 0 : handles[0], depth);
                else GfxStream.SetTargets(handles, depth);
            }
            if (ClearsNow(s_Depth))
                GfxStream.Clear((byte)(GfxStream.ClearDepth | GfxStream.ClearStencil), Color.black, s_Attachments[s_Depth].clearDepth, s_Attachments[s_Depth].clearStencil);
        }

        internal static void End()
        {
            ReleaseTransient();
            s_Context.Camera = null;
            s_Context.CameraTarget = null;
            s_AttachmentCount = 0;
            s_Depth = -1;
        }
    }
}
