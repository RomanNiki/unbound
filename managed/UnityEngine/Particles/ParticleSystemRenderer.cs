using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine.Rendering;
using R = Unbound.Runtime.ParticleRandom;

namespace UnityEngine
{
    /// <summary>
    /// Draws its particle system's particles: every frame and camera it builds one world-space mesh
    /// of camera-facing quads (billboard, stretched, horizontal, vertical) or instanced meshes,
    /// sorted by the sort mode, with the particle colors as vertex colors and the texture sheet
    /// animation in the uvs, drawn with the first material; trails are ribbons drawn with the
    /// trail material.
    /// </summary>
    [ClassId(199)]
    [RequireComponent(typeof(Transform))]
    public sealed partial class ParticleSystemRenderer : Renderer
    {
        /// <summary>A flipped packed sprite in Texture Sheet Animation was reported.</summary>
        static bool s_WarnedFlippedSheetSprite;

        ParticleSystemRenderMode m_RenderMode;
        ParticleSystemSortMode m_SortMode;
        float m_MinParticleSize;
        float m_MaxParticleSize = 0.5f;
        float m_CameraVelocityScale;
        float m_VelocityScale;
        float m_LengthScale = 2f;
        float m_SortingFudge;
        float m_NormalDirection = 1f;
        float m_ShadowBias;
        ParticleSystemRenderSpace m_RenderAlignment;
        Vector3 m_Pivot;
        Vector3 m_Flip;
        SpriteMaskInteraction m_MaskInteraction;
        bool m_EnableGPUInstancing = true;
        internal bool m_ApplyActiveColorSpace = true;
        bool m_AllowRoll = true;
        bool m_FreeformStretching;
        bool m_RotateWithStretchDirection = true;
        ParticleSystemMeshDistribution m_MeshDistribution;
        internal readonly List<Mesh> m_Meshes = new List<Mesh>();
        readonly List<float> m_MeshWeightings = new List<float>();
        readonly List<ParticleSystemVertexStream> m_VertexStreams = new List<ParticleSystemVertexStream>
        {
            ParticleSystemVertexStream.Position, ParticleSystemVertexStream.Normal, ParticleSystemVertexStream.Color, ParticleSystemVertexStream.UV,
        };
        readonly List<ParticleSystemVertexStream> m_TrailVertexStreams = new List<ParticleSystemVertexStream>
        {
            ParticleSystemVertexStream.Position, ParticleSystemVertexStream.Normal, ParticleSystemVertexStream.Color, ParticleSystemVertexStream.UV,
        };
        bool m_CustomTrailStreams;
        /// <summary>The main streams were chosen (SetActiveVertexStreams or the serialized
        /// m_UseCustomVertexStreams); otherwise mesh particles take the mesh's own vertex layout.</summary>
        bool m_CustomVertexStreams;
        /// <summary>Serialized hex streams preserved from YAML when custom streams are disabled.</summary>
        string m_SerializedVertexStreamsHex;
        string m_SerializedTrailVertexStreamsHex;
        static readonly List<ParticleSystemVertexStream> s_TrailUnlitStreams = new List<ParticleSystemVertexStream>
        { ParticleSystemVertexStream.Position, ParticleSystemVertexStream.Color, ParticleSystemVertexStream.UV };
        static readonly List<ParticleSystemVertexStream> s_TrailLitStreams = new List<ParticleSystemVertexStream>
        { ParticleSystemVertexStream.Position, ParticleSystemVertexStream.Normal, ParticleSystemVertexStream.Tangent, ParticleSystemVertexStream.Color, ParticleSystemVertexStream.UV };

        ParticleSystem m_System;
        readonly Dictionary<Camera, Mesh> m_CameraMeshes = new Dictionary<Camera, Mesh>();
        readonly Dictionary<Camera, ulong> m_CameraMeshHandles = new Dictionary<Camera, ulong>();
        readonly Dictionary<Camera, ulong> m_TrailMeshHandles = new Dictionary<Camera, ulong>();
        Mesh m_FallbackMesh;
        Mesh m_FallbackTrailMesh;
        ulong m_FallbackMeshHandle;
        ulong m_FallbackTrailMeshHandle;
        internal ulong m_NativeMeshBufferId;
        long m_NativeMeshBufferEpoch = -1;
        internal ulong m_NativeTrailBufferId;
        long m_NativeTrailBufferEpoch = -1;
        static readonly List<Camera> s_DeadCameras = new List<Camera>();
        internal readonly Geometry m_Geometry = new Geometry();

        /// <summary>A renderer added by script neither casts nor receives shadows (6000.0.71f1,
        /// tests/projects/particlemeshshape component/*); serialized ones read their own.</summary>
        public ParticleSystemRenderer()
        {
            shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            receiveShadows = false;
            if (Compat.DefaultConstructorStateMeasured)
            {
                lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
                reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
            }
        }

        internal int m_SettingsVersion;

        public ParticleSystemRenderSpace alignment { get => m_RenderAlignment; set { m_RenderAlignment = value; m_SettingsVersion++; } }
        /// <summary>Mesh mode needs the particles' axes of rotation: a system switched to it turns
        /// the particles it already holds about up (6000.0.71f1, tests/projects/particlerender
        /// bake/mesh against meshrot/*); setting Mesh again changes nothing.</summary>
        public ParticleSystemRenderMode renderMode
        {
            get => m_RenderMode;
            set
            {
                bool switched = value == ParticleSystemRenderMode.Mesh && m_RenderMode != ParticleSystemRenderMode.Mesh;
                m_RenderMode = value;
                m_SettingsVersion++;
                if (switched) System?.MaterializeAxisOfRotation();
            }
        }

        public ParticleSystemMeshDistribution meshDistribution { get => m_MeshDistribution; set { m_MeshDistribution = value; m_SettingsVersion++; } }
        public ParticleSystemSortMode sortMode { get => m_SortMode; set { m_SortMode = value; m_SettingsVersion++; } }
        public float lengthScale { get => m_LengthScale; set { m_LengthScale = value; m_SettingsVersion++; } }
        public float velocityScale { get => m_VelocityScale; set { m_VelocityScale = value; m_SettingsVersion++; } }
        public float cameraVelocityScale { get => m_CameraVelocityScale; set { m_CameraVelocityScale = value; m_SettingsVersion++; } }
        public float normalDirection { get => m_NormalDirection; set { m_NormalDirection = value; m_SettingsVersion++; } }
        public float shadowBias { get => m_ShadowBias; set => m_ShadowBias = value; }
        public float sortingFudge { get => m_SortingFudge; set => m_SortingFudge = value; }
        public float minParticleSize { get => m_MinParticleSize; set { m_MinParticleSize = value; m_SettingsVersion++; } }
        public float maxParticleSize { get => m_MaxParticleSize; set { m_MaxParticleSize = value; m_SettingsVersion++; } }
        public Vector3 pivot { get => m_Pivot; set { m_Pivot = value; m_SettingsVersion++; } }
        public Vector3 flip { get => m_Flip; set { m_Flip = value; m_SettingsVersion++; } }
        public SpriteMaskInteraction maskInteraction { get => m_MaskInteraction; set => m_MaskInteraction = value; }
        internal override SpriteMaskInteraction MaskInteraction => m_MaskInteraction;
        public bool enableGPUInstancing { get => m_EnableGPUInstancing; set => m_EnableGPUInstancing = value; }
        public bool allowRoll { get => m_AllowRoll; set { m_AllowRoll = value; m_SettingsVersion++; } }
        public bool freeformStretching { get => m_FreeformStretching; set { m_FreeformStretching = value; m_SettingsVersion++; } }
        public bool rotateWithStretchDirection { get => m_RotateWithStretchDirection; set { m_RotateWithStretchDirection = value; m_SettingsVersion++; } }

        public Material trailMaterial
        {
            get => m_Materials.Length > 1 ? m_Materials[1] : null;
            set
            {
                var materials = m_Materials;
                if (materials.Length < 2)
                {
                    Array.Resize(ref materials, 2);
                    m_Materials = materials;
                }
                materials[1] = value;
            }
        }

        public Mesh mesh
        {
            get => m_Meshes.Count > 0 ? m_Meshes[0] : null;
            set
            {
                if (m_Meshes.Count == 0) m_Meshes.Add(value);
                else m_Meshes[0] = value;
                m_SettingsVersion++;
            }
        }

        public int meshCount => m_Meshes.Count;
        public int activeVertexStreamsCount => m_VertexStreams.Count;
        public int activeTrailVertexStreamsCount => m_TrailVertexStreams.Count;
        /// <summary>Whether the material's shader can draw the particles instanced: a pass of its
        /// active SubShader declares procedural instancing (the built-in particle Standard
        /// shaders; Standard's ordinary instancing does not count), whatever the render mode
        /// (Unity 6000.0.71f1, tests/projects/particlerender instancing/*). Unbound still draws
        /// them one by one.</summary>
        public bool supportsMeshInstancing
        {
            get
            {
                var shader = sharedMaterial != null ? sharedMaterial.shader : null;
                if (shader == null) return false;
                return shader.HasProceduralInstancingPass("ParticleSystemRenderer.supportsMeshInstancing");
            }
        }

        public int GetMeshes([global::System.Runtime.InteropServices.Out] Mesh[] meshes)
        {
            if (meshes == null) throw new ArgumentNullException(nameof(meshes));
            int n = Math.Min(meshes.Length, m_Meshes.Count);
            for (int i = 0; i < n; i++) meshes[i] = m_Meshes[i];
            return n;
        }

        public void SetMeshes(Mesh[] meshes, int size)
        {
            m_Meshes.Clear();
            m_SettingsVersion++;
            if (meshes == null) return;
            for (int i = 0; i < size && i < meshes.Length; i++) m_Meshes.Add(meshes[i]);
        }

        public void SetMeshes(Mesh[] meshes) => SetMeshes(meshes, meshes?.Length ?? 0);

        public int GetMeshWeightings([global::System.Runtime.InteropServices.Out] float[] weightings)
        {
            if (weightings == null) throw new ArgumentNullException(nameof(weightings));
            int n = Math.Min(weightings.Length, m_MeshWeightings.Count);
            for (int i = 0; i < n; i++) weightings[i] = m_MeshWeightings[i];
            return n;
        }

        public void SetMeshWeightings(float[] weightings, int size)
        {
            m_MeshWeightings.Clear();
            m_SettingsVersion++;
            if (weightings == null) return;
            for (int i = 0; i < size && i < weightings.Length; i++) m_MeshWeightings.Add(weightings[i]);
        }

        public void SetMeshWeightings(float[] weightings) => SetMeshWeightings(weightings, weightings?.Length ?? 0);

        public void SetActiveVertexStreams(List<ParticleSystemVertexStream> streams)
        {
            m_VertexStreams.Clear();
            if (streams != null) m_VertexStreams.AddRange(streams);
            m_CustomVertexStreams = true;
            m_SerializedVertexStreamsHex = null;
            m_SettingsVersion++;
        }

        public void GetActiveVertexStreams(List<ParticleSystemVertexStream> streams)
        {
            if (streams == null) throw new ArgumentNullException(nameof(streams));
            streams.Clear();
            streams.AddRange(m_VertexStreams);
        }

        public void SetActiveTrailVertexStreams(List<ParticleSystemVertexStream> streams)
        {
            m_CustomTrailStreams = true;
            m_SerializedTrailVertexStreamsHex = null;
            m_TrailVertexStreams.Clear();
            if (streams != null) m_TrailVertexStreams.AddRange(streams);
            m_SettingsVersion++;
        }

        public void GetActiveTrailVertexStreams(List<ParticleSystemVertexStream> streams)
        {
            if (streams == null) throw new ArgumentNullException(nameof(streams));
            streams.Clear();
            streams.AddRange(m_TrailVertexStreams);
        }

#pragma warning disable CS0618
        /// <summary>The streams each of the obsolete flags stands for: the one that says whether
        /// the flag is on, the ones enabling it adds after it, and the ones disabling it removes
        /// (Random removes StableRandomXYZW, not the XYZ it adds). Unity 6000.0.71f1,
        /// tests/projects/particlerender streams/*.</summary>
        static readonly (ParticleSystemVertexStreams Flag, ParticleSystemVertexStream[] Added, ParticleSystemVertexStream[] Removed)[] s_LegacyStreams =
        {
            Same(ParticleSystemVertexStreams.Position, ParticleSystemVertexStream.Position),
            Same(ParticleSystemVertexStreams.Normal, ParticleSystemVertexStream.Normal),
            Same(ParticleSystemVertexStreams.Tangent, ParticleSystemVertexStream.Tangent),
            Same(ParticleSystemVertexStreams.Color, ParticleSystemVertexStream.Color),
            Same(ParticleSystemVertexStreams.UV, ParticleSystemVertexStream.UV),
            Same(ParticleSystemVertexStreams.UV2BlendAndFrame, ParticleSystemVertexStream.UV2, ParticleSystemVertexStream.AnimBlend, ParticleSystemVertexStream.AnimFrame),
            Same(ParticleSystemVertexStreams.CenterAndVertexID, ParticleSystemVertexStream.Center, ParticleSystemVertexStream.VertexID),
            Same(ParticleSystemVertexStreams.Size, ParticleSystemVertexStream.SizeXYZ),
            Same(ParticleSystemVertexStreams.Rotation, ParticleSystemVertexStream.Rotation3D),
            Same(ParticleSystemVertexStreams.Velocity, ParticleSystemVertexStream.Velocity),
            Same(ParticleSystemVertexStreams.Lifetime, ParticleSystemVertexStream.AgePercent, ParticleSystemVertexStream.InvStartLifetime),
            Same(ParticleSystemVertexStreams.Custom1, ParticleSystemVertexStream.Custom1XYZW),
            Same(ParticleSystemVertexStreams.Custom2, ParticleSystemVertexStream.Custom2XYZW),
            (ParticleSystemVertexStreams.Random,
                new[] { ParticleSystemVertexStream.StableRandomXYZ, ParticleSystemVertexStream.VaryingRandomX },
                new[] { ParticleSystemVertexStream.StableRandomXYZW, ParticleSystemVertexStream.VaryingRandomX }),
        };

        static (ParticleSystemVertexStreams, ParticleSystemVertexStream[], ParticleSystemVertexStream[]) Same(ParticleSystemVertexStreams flag, params ParticleSystemVertexStream[] streams) =>
            (flag, streams, streams);

        void SetLegacyStreams(ParticleSystemVertexStreams streams, bool enabled)
        {
            var list = new List<ParticleSystemVertexStream>(m_VertexStreams);
            foreach (var (flag, added, removed) in s_LegacyStreams)
            {
                if ((streams & flag) == 0) continue;
                if (!enabled)
                    foreach (var s in removed) list.Remove(s);
                else if (!list.Contains(added[0]))
                    list.AddRange(added);
            }
            SetActiveVertexStreams(list);
        }

        [global::System.@ObsoleteAttribute("EnableVertexStreams is deprecated. Use SetActiveVertexStreams instead.", false)]
        public void EnableVertexStreams(ParticleSystemVertexStreams streams) => SetLegacyStreams(streams, true);

        [global::System.@ObsoleteAttribute("DisableVertexStreams is deprecated. Use SetActiveVertexStreams instead.", false)]
        public void DisableVertexStreams(ParticleSystemVertexStreams streams) => SetLegacyStreams(streams, false);

        [global::System.@ObsoleteAttribute("AreVertexStreamsEnabled is deprecated. Use GetActiveVertexStreams instead.", false)]
        public bool AreVertexStreamsEnabled(ParticleSystemVertexStreams streams) => GetEnabledVertexStreams(streams) == streams;

        [global::System.@ObsoleteAttribute("GetEnabledVertexStreams is deprecated. Use GetActiveVertexStreams instead.", false)]
        public ParticleSystemVertexStreams GetEnabledVertexStreams(ParticleSystemVertexStreams streams)
        {
            var enabled = ParticleSystemVertexStreams.None;
            foreach (var (flag, added, _) in s_LegacyStreams)
                if (m_VertexStreams.Contains(added[0])) enabled |= flag;
            return enabled & streams;
        }
#pragma warning restore CS0618

        static ParticleSystemBakeMeshOptions LegacyBakeOptions(bool useTransform) =>
            !useTransform ? ParticleSystemBakeMeshOptions.Default
            : Compat.ParticleTrailsAndBakeMeasured ? ParticleSystemBakeMeshOptions.BakeRotationAndScale
            : ParticleSystemBakeMeshOptions.BakeRotationAndScale | ParticleSystemBakeMeshOptions.BakePosition;

        [Obsolete("BakeMesh with useTransform is deprecated. Use BakeMesh with ParticleSystemBakeMeshOptions instead.", false)]
        public void BakeMesh(Mesh mesh, bool useTransform = false) =>
            BakeMesh(mesh, Camera.main, LegacyBakeOptions(useTransform));

        [Obsolete("BakeMesh with useTransform is deprecated. Use BakeMesh with ParticleSystemBakeMeshOptions instead.", false)]
        public void BakeMesh(Mesh mesh, Camera camera, bool useTransform = false) =>
            BakeMesh(mesh, camera, LegacyBakeOptions(useTransform));

        [Obsolete("BakeTrailsMesh with useTransform is deprecated. Use BakeTrailsMesh with ParticleSystemBakeMeshOptions instead.", false)]
        public void BakeTrailsMesh(Mesh mesh, bool useTransform = false) =>
            BakeTrailsMesh(mesh, Camera.main, LegacyBakeOptions(useTransform));

        [Obsolete("BakeTrailsMesh with useTransform is deprecated. Use BakeTrailsMesh with ParticleSystemBakeMeshOptions instead.", false)]
        public void BakeTrailsMesh(Mesh mesh, Camera camera, bool useTransform = false) =>
            BakeTrailsMesh(mesh, camera, LegacyBakeOptions(useTransform));

        public void BakeMesh(Mesh mesh, ParticleSystemBakeMeshOptions options) => BakeMesh(mesh, Camera.main, options);

        /// <summary>The camera-facing geometry with the selected parts of the simulation pose.
        /// World-space systems already contain their world pose.</summary>
        internal bool BuildDirectGeometry(Camera camera, out Geometry geometry)
        {
            geometry = null;
            var ps = System;
            if (ps == null || ps.m_DrawPending || ps.m_Count == 0 || m_RenderMode == ParticleSystemRenderMode.None)
                return false;
            if (!m_Geometry.Build(this, ps, View.Of(camera)) || m_Geometry.VertexCount == 0 || m_Geometry.IndexCount < 3)
                return false;
            geometry = m_Geometry;
            return true;
        }

        internal bool BuildDirectTrailsGeometry(Camera camera, out Geometry geometry)
        {
            geometry = null;
            var ps = System;
            if (ps == null || ps.m_DrawPending || !ps.m_Trails.enabled) return false;
            if (!m_TrailGeometry.BuildTrails(ps, View.Of(camera), TrailStreams(ps)) || m_TrailGeometry.VertexCount == 0 || m_TrailGeometry.IndexCount < 3)
                return false;
            geometry = m_TrailGeometry;
            return true;
        }

        public void BakeMesh(Mesh mesh, Camera camera, ParticleSystemBakeMeshOptions options)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh), "The mesh to bake into is null.");
            if (camera == null) throw new ArgumentNullException(nameof(camera), "The camera used for baking is null.");
            var view = View.Of(camera);
            mesh.Clear(false);
            var system = System;
            if (system == null) return;
            var pose = Matrix4x4.identity;
            if (system.m_Main.simulationSpace != ParticleSystemSimulationSpace.World
                && (options & ParticleSystemBakeMeshOptions.BakeRotationAndScale) != 0)
            {
                pose = system.SimulationToWorld();
                if ((options & ParticleSystemBakeMeshOptions.BakePosition) == 0) pose.m03 = pose.m13 = pose.m23 = 0f;
            }
            m_Geometry.Baking = true;
            try
            {
                if (!m_Geometry.Build(this, system, view, pose)) return;
            }
            finally { m_Geometry.Baking = false; }
            // The Editor gathers the baked vertices' bounds in order, a NaN vertex replacing them
            // and the next finite one replacing that again: a mesh whose last vertex is NaN (a
            // freeform particle at rest drawn last) has no valid bounds and bakes empty
            // (6000.0.71f1, tests/projects/particlerender freemove/*/rest*, stretch/*freeform*).
            if (m_Geometry.VertexCount > 0 && !IsFinite(m_Geometry.Positions[m_Geometry.VertexCount - 1])) return;
            m_Geometry.WriteTo(mesh, Matrix4x4.identity);
        }

        static bool IsFinite(Vector3 v) => float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);

        public void BakeTrailsMesh(Mesh mesh, ParticleSystemBakeMeshOptions options) => BakeTrailsMesh(mesh, Camera.main, options);

        internal List<ParticleSystemVertexStream> TrailStreams(ParticleSystem ps) => m_CustomTrailStreams ? m_TrailVertexStreams
            : ps.m_Trails.generateLightingData ? s_TrailLitStreams : s_TrailUnlitStreams;

        public void BakeTrailsMesh(Mesh mesh, Camera camera, ParticleSystemBakeMeshOptions options)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh), "The mesh to bake into is null.");
            if (camera == null) throw new ArgumentNullException(nameof(camera), "The camera used for baking is null.");
            mesh.Clear(false);
            var ps = System;
            if (ps == null || !ps.m_Trails.enabled) return;
            var pose = Matrix4x4.identity;
            if (!ps.m_Trails.worldSpace && ps.m_Main.simulationSpace != ParticleSystemSimulationSpace.World
                && (options & ParticleSystemBakeMeshOptions.BakeRotationAndScale) != 0)
            {
                pose = ps.SimulationToWorld();
                if ((options & ParticleSystemBakeMeshOptions.BakePosition) == 0) pose.m03 = pose.m13 = pose.m23 = 0f;
            }
            bool built = m_TrailGeometry.BuildTrails(ps, View.Of(camera), TrailStreams(ps), pose);
            if (ps.m_Trails.mode == ParticleSystemTrailMode.Ribbon && ps.m_Trails.ribbonCount > 1
                && ps.m_Count > 1 && Compat.ParticleRibbonBakeRejectsMultipleStrips)
            {
                Debug.LogError($"Failed setting triangles. Some indices are referencing out of bounds vertices. IndexCount: {(ps.m_Count - 1) * 6}, VertexCount: {ps.m_Count * 2}");
                m_TrailGeometry.IndexCount = 0;
            }
            if (built)
            {
                m_TrailGeometry.WriteTo(mesh, Matrix4x4.identity);
                mesh.m_SubMeshes[0].Measure(mesh.m_Vertices);
            }
            else if (ps.m_Count > 0)
                m_TrailGeometry.WriteEmptyStreamLayout(mesh);
        }

        public int BakeTexture(ref Texture2D verticesTexture, ParticleSystemBakeTextureOptions options) =>
            BakeTexture(ref verticesTexture, Camera.main, options);

        /// <summary>Mesh particles are only baked with an indices texture: without one the Editor
        /// throws (6000.0.71f1, tests/projects/particlerender meshrot/*/texture/noindices).</summary>
        public int BakeTexture(ref Texture2D verticesTexture, Camera camera, ParticleSystemBakeTextureOptions options)
        {
            if (m_RenderMode == ParticleSystemRenderMode.Mesh)
                throw new InvalidOperationException("Baking mesh particles to texture requires supplying an indices texture");
            Texture2D none = null;
            return BakeTextures(ref verticesTexture, ref none, false, camera, options, trails: false);
        }

        public int BakeTexture(ref Texture2D verticesTexture, ref Texture2D indicesTexture, ParticleSystemBakeTextureOptions options) =>
            BakeTexture(ref verticesTexture, ref indicesTexture, Camera.main, options);

        public int BakeTexture(ref Texture2D verticesTexture, ref Texture2D indicesTexture, Camera camera, ParticleSystemBakeTextureOptions options) =>
            BakeTextures(ref verticesTexture, ref indicesTexture, true, camera, options, trails: false);

        public int BakeTrailsTexture(ref Texture2D verticesTexture, ref Texture2D indicesTexture, ParticleSystemBakeTextureOptions options) =>
            BakeTrailsTexture(ref verticesTexture, ref indicesTexture, Camera.main, options);

        public int BakeTrailsTexture(ref Texture2D verticesTexture, ref Texture2D indicesTexture, Camera camera, ParticleSystemBakeTextureOptions options) =>
            BakeTextures(ref verticesTexture, ref indicesTexture, true, camera, options, trails: true);

        // ------------------------------------------------------------------ rendering

        ParticleSystem System
        {
            get
            {
                if (m_System == null || m_System.m_GameObject != m_GameObject)
                    m_System = m_GameObject != null ? m_GameObject.GetComponent<ParticleSystem>() : null;
                return m_System;
            }
        }

        ParticleSystem m_CachedLocalBoundsSystem;
        Transform m_CachedLocalBoundsTransform;
        int m_CachedLocalBoundsVersion = -1;
        int m_CachedLocalBoundsCount = -1;
        int m_CachedLocalBoundsTransformVersion = -1;
        Matrix4x4 m_CachedLocalBoundsToWorld;
        Vector3 m_CachedLocalBoundsScale;
        Bounds m_CachedLocalBounds;

        static bool SameMatrixBits(in Matrix4x4 a, in Matrix4x4 b) =>
            FloatBits.Same(a.m00, b.m00) && FloatBits.Same(a.m10, b.m10) && FloatBits.Same(a.m20, b.m20) && FloatBits.Same(a.m30, b.m30)
            && FloatBits.Same(a.m01, b.m01) && FloatBits.Same(a.m11, b.m11) && FloatBits.Same(a.m21, b.m21) && FloatBits.Same(a.m31, b.m31)
            && FloatBits.Same(a.m02, b.m02) && FloatBits.Same(a.m12, b.m12) && FloatBits.Same(a.m22, b.m22) && FloatBits.Same(a.m32, b.m32)
            && FloatBits.Same(a.m03, b.m03) && FloatBits.Same(a.m13, b.m13) && FloatBits.Same(a.m23, b.m23) && FloatBits.Same(a.m33, b.m33);

        internal override Bounds GetLocalBounds()
        {
            var ps = System;
            if (ps == null || ps.m_Count == 0) return default;
            var toWorld = ps.SimulationToWorld();
            var scale = ps.EmitterScale();
            var t = m_GameObject.m_Transform;
            int tVer = t.SyncedVersion;
            int psVer = ps.m_ParticleStateVersion;
            int count = ps.m_Count;
            if (ReferenceEquals(ps, m_CachedLocalBoundsSystem)
                && ReferenceEquals(t, m_CachedLocalBoundsTransform)
                && psVer == m_CachedLocalBoundsVersion
                && count == m_CachedLocalBoundsCount
                && tVer == m_CachedLocalBoundsTransformVersion
                && FloatBits.Same(scale, m_CachedLocalBoundsScale)
                && SameMatrixBits(in toWorld, in m_CachedLocalBoundsToWorld))
            {
                return m_CachedLocalBounds;
            }
            var world = WorldBounds(ps, in toWorld, scale);
            // The world box back in the transform's space (its corners' box).
            var inv = t.worldToLocalMatrix;
            var c = inv.MultiplyPoint3x4(world.center);
            var e = world.extents;
            var x = inv.MultiplyVector(new Vector3(e.x, 0, 0));
            var y = inv.MultiplyVector(new Vector3(0, e.y, 0));
            var z = inv.MultiplyVector(new Vector3(0, 0, e.z));
            var extents = new Vector3(
                Mathf.Abs(x.x) + Mathf.Abs(y.x) + Mathf.Abs(z.x),
                Mathf.Abs(x.y) + Mathf.Abs(y.y) + Mathf.Abs(z.y),
                Mathf.Abs(x.z) + Mathf.Abs(y.z) + Mathf.Abs(z.z));
            var local = new Bounds(c, extents * 2f);
            m_CachedLocalBoundsSystem = ps;
            m_CachedLocalBoundsTransform = t;
            m_CachedLocalBoundsVersion = psVer;
            m_CachedLocalBoundsCount = count;
            m_CachedLocalBoundsTransformVersion = tVer;
            m_CachedLocalBoundsToWorld = toWorld;
            m_CachedLocalBoundsScale = scale;
            m_CachedLocalBounds = local;
            return local;
        }

        // ------------------------------------------------------------------ culling bounds

        Bounds m_CullingBounds;
        bool m_CullingBoundsCoverDraw, m_ComputedApproximateBounds;
        /// <summary>The system's bounds generation and simulation-to-world matrix the culling
        /// bounds were computed with: frozen bounds follow the emitter's pose since then.</summary>
        int m_CullingBoundsGeneration = -1;
        Matrix4x4 m_CullingBoundsToWorld;
        Bounds m_ComputedCullingBounds;
        int m_CullingBoundsFrame = -1, m_CullingBoundsCount = -1;
        float m_CullingBoundsTime = -1f;

        /// <summary>Half the diagonal of a unit cube: a quad of a particle's size, at any rotation,
        /// lies within this many sizes of its centre.</summary>
        const float HalfCubeDiagonal = 0.8660254f;

        internal override Bounds CullingBounds => m_CullingBounds;

        internal bool UsesMeasuredAnimationVisibility
        {
            get
            {
                if (!Compat.RenderingMeasured || GraphicsSettings.currentRenderPipeline != null || RenderPipelineManager.currentPipeline != null)
                    return false;
                bool trailOnly = m_RenderMode == ParticleSystemRenderMode.None;
                if (!trailOnly && m_RenderMode != ParticleSystemRenderMode.Billboard
                    && (m_RenderMode != ParticleSystemRenderMode.Stretch || m_FreeformStretching))
                    return false;

                var ps = System;
                if (ps == null || ps.m_Main.simulationSpace == ParticleSystemSimulationSpace.Custom) return false;
                var trails = ps.m_Trails;
                if (!trails.enabled && !ps.HasAliveTrails) return !trailOnly;
                // Visibility follows the trail centerline and particle size with renderMode None
                // as well. Wide and narrow width curves produce the same edges (particleanimvisibility).
                return trails.mode == ParticleSystemTrailMode.PerParticle && trails.sizeAffectsWidth
                    && !(ps.m_BoundsFrozen && trails.worldSpace);
            }
        }

        internal override bool NothingToDraw => System is ParticleSystem ps && ps.m_DrawPending;

        internal bool CachedCullingBoundsCoverDraw => m_CullingBoundsCoverDraw;

        /// <summary>Whether <see cref="CullingBounds"/> cover everything the renderer draws, so
        /// cameras may cull it by them (see <see cref="ParticleSystem.CullingFrameUpdate"/>).</summary>
        internal bool CullingBoundsCoverDraw
        {
            get
            {
                PrepareCullingBounds();
                return m_CullingBoundsCoverDraw;
            }
        }

        // The simulation diagnostic checks eligibility without preparing a renderer that no camera has seen.
        internal bool DrawNeedsApproximateBounds => !BoundsCoverDraw(System);

        bool BoundsCoverDraw(ParticleSystem ps) =>
            ps != null && !ps.m_Trails.enabled && !ps.HasAliveTrails && !(m_MinParticleSize > 0f)
            && !(m_RenderMode == ParticleSystemRenderMode.Stretch && m_CameraVelocityScale != 0f);

        /// <summary>Computes the renderer's visibility bounds once per frame and simulation state.
        /// The conservative draw bounds include render mode reach, size and pivot. Trails, minimum
        /// screen size and camera-velocity stretching use approximate visibility bounds.</summary>
        internal override void PrepareCullingBounds()
        {
            var ps = System;
            int frame = Time.frameCount;
            if (ps != null)
            {
                // Frames with zero frame time keep the bounds the system had (see
                // ParticleSystem.m_HasBounds); a render before any update gives it bounds.
                if (ps.m_BoundsFrozen && m_CullingBoundsFrame >= 0 && m_CullingBoundsGeneration == ps.m_BoundsGeneration)
                {
                    // The kept bounds move with the emitter (a local-space system moved while time
                    // stands still; world-space ones stay put).
                    if (m_CullingBoundsCoverDraw || (m_ComputedApproximateBounds && UsesMeasuredApproximateBounds))
                    {
                        var moved = ps.SimulationToWorld() * m_CullingBoundsToWorld.inverseDoublePrecision;
                        m_CullingBounds = TransformBounds(m_ComputedCullingBounds, moved);
                    }
                    else
                        m_CullingBounds = bounds;
                    return;
                }
                if (!ps.m_HasBounds && !ps.m_DrawPending) ps.m_HasBounds = true;
                m_CullingBoundsGeneration = ps.m_BoundsGeneration;
            }
            if (ps != null && frame == m_CullingBoundsFrame && ps.m_TotalTime == m_CullingBoundsTime && ps.m_Count == m_CullingBoundsCount) return;
            m_CullingBoundsFrame = frame;
            m_CullingBoundsTime = ps != null ? ps.m_TotalTime : -1f;
            m_CullingBoundsCount = ps != null ? ps.m_Count : -1;
            m_CullingBoundsCoverDraw = BoundsCoverDraw(ps);
            m_ComputedApproximateBounds = !m_CullingBoundsCoverDraw && ps != null && UsesMeasuredApproximateBounds;
            if (!m_CullingBoundsCoverDraw)
            {
                if (m_ComputedApproximateBounds)
                {
                    m_CullingBoundsToWorld = ps.SimulationToWorld();
                    m_CullingBounds = m_ComputedCullingBounds = ApproximateCullingBounds(ps, m_CullingBoundsToWorld);
                }
                else
                    m_CullingBounds = bounds;
                return;
            }
            float reach;
            switch (m_RenderMode)
            {
                case ParticleSystemRenderMode.Stretch: reach = HalfCubeDiagonal + Mathf.Abs(m_LengthScale); break;
                case ParticleSystemRenderMode.Mesh: reach = MeshReach(); break;
                case ParticleSystemRenderMode.None: reach = 0f; break;
                default: reach = HalfCubeDiagonal; break;
            }
            // A stretched quad's pivot moves it pivot.x sizes along and 2·pivot.y sizes across
            // (see Geometry.AddStretched); other quads move by the pivot in sizes. For 6000.0
            // meshes, MeshReach already includes the mesh-bounds-scaled pivot offset.
            if (!(Compat.ParticleTrailsAndBakeMeasured && m_RenderMode == ParticleSystemRenderMode.Mesh))
                reach += m_RenderMode == ParticleSystemRenderMode.Stretch ? Mathf.Abs(m_Pivot.x) + 2f * Mathf.Abs(m_Pivot.y) : m_Pivot.magnitude;
            // The speed part of a stretched length is the simulation-space speed, unscaled.
            float speedReach = m_RenderMode == ParticleSystemRenderMode.Stretch ? Mathf.Abs(m_VelocityScale) : 0f;
            var toWorld = ps.SimulationToWorld();
            var scale = ps.EmitterScale();
            float maxScale = LargestAxis(scale);
            bool hierarchyLocalAligned = Compat.ParticleTrailsAndBakeMeasured
                && ps.m_Main.scalingMode == ParticleSystemScalingMode.Hierarchy
                && ps.m_Main.simulationSpace == ParticleSystemSimulationSpace.Local
                && m_RenderAlignment == ParticleSystemRenderSpace.Local
                && (m_RenderMode == ParticleSystemRenderMode.Billboard || m_RenderMode == ParticleSystemRenderMode.Mesh);
            var linearScale = hierarchyLocalAligned
                ? new Vector3(RowLength(toWorld, 0), RowLength(toWorld, 1), RowLength(toWorld, 2))
                : Vector3.zero;
            // The particles' bounds; a system without one is a point at its emitter (6000.0.71f1,
            // particlerender firstvis/paused/stale: particles out of view, emitter in view, unseen).
            var emitter = m_GameObject.m_Transform.position;
            Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), max = -min;
            bool any = false;
            bool constantSize = !ps.m_Size.enabled && !ps.m_SizeBySpeed.enabled && !ps.m_Noise.enabled;
            bool storage3DSize = ps.m_Storage3DSize;
            var particles = ps.m_Particles;
            int count = ps.m_Count;
            for (int i = 0; i < count; i++)
            {
                ref var p = ref particles[i];
                if (p.IsTrailCarrier) continue;
                var w = toWorld.MultiplyPoint3x4(p.m_Position);
                float largestSize;
                if (constantSize)
                {
                    largestSize = storage3DSize ? LargestAxis(p.m_StartSize) : Mathf.Abs(p.m_StartSize.x);
                }
                else
                {
                    largestSize = LargestAxis(ps.CurrentSize3D(ref p));
                }
                float baseReach = reach * largestSize;
                float r = baseReach * maxScale;
                if (speedReach > 0f)
                {
                    var vel = p.m_Velocity + p.m_AnimatedVelocity;
                    r += speedReach * (Compat.ParticleTrailsAndBakeMeasured ? toWorld.MultiplyVector(vel).magnitude : vel.magnitude);
                }
                var ext = hierarchyLocalAligned
                    ? Vector3.Max(new Vector3(r, r, r), linearScale * baseReach)
                    : new Vector3(r, r, r);
                min = Vector3.Min(min, w - ext);
                max = Vector3.Max(max, w + ext);
                any = true;
            }
            if (!any) min = max = emitter;
            // Cameras treat bounds without extent as unknown (always seen); an empty system's
            // point at its emitter is seen only in view (6000.0.71f1, tests/projects/particlerender
            // firstvis/*_empty_*), so the point keeps a minimal extent.
            m_CullingBounds = new Bounds((min + max) * 0.5f, Vector3.Max(max - min, new Vector3(MinCullingExtent, MinCullingExtent, MinCullingExtent)));
            m_ComputedCullingBounds = m_CullingBounds;
            m_CullingBoundsToWorld = toWorld;
        }

        bool UsesMeasuredApproximateBounds => UsesMeasuredAnimationVisibility && !HasCustomBounds;

        // The measured bounds enclose particle positions and expand by a uniform margin from the
        // largest configured start size or sampled live size (particleanimvisibility).
        Bounds ApproximateCullingBounds(ParticleSystem ps, Matrix4x4 toWorld)
        {
            var scale = ps.EmitterScale();
            float largest = Mathf.Abs(ps.m_Main.startSizeX.MaxValue);
            if (ps.m_Main.startSize3D)
                largest = Mathf.Max(largest, Mathf.Max(Mathf.Abs(ps.m_Main.startSizeY.MaxValue), Mathf.Abs(ps.m_Main.startSizeZ.MaxValue)));

            Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), max = -min;
            void Include(Vector3 point)
            {
                min = Vector3.Min(min, point);
                max = Vector3.Max(max, point);
            }

            for (int i = 0; i < ps.m_Count; i++)
            {
                ref var particle = ref ps.m_Particles[i];
                if (particle.IsTrailCarrier) continue;
                var position = toWorld.MultiplyPoint3x4(particle.m_Position);
                Include(position);
                var size = ps.CurrentSize3D(ref particle);
                largest = Mathf.Max(largest, LargestAxis(size));
                if (m_RenderMode == ParticleSystemRenderMode.Stretch)
                {
                    var velocity = particle.m_Velocity + particle.m_AnimatedVelocity;
                    var worldVelocity = toWorld.MultiplyVector(velocity);
                    var direction = worldVelocity.normalized;
                    float length = size.y * Mathf.Abs(scale.x) * m_LengthScale
                        + (Compat.ParticleTrailsAndBakeMeasured ? worldVelocity.magnitude : velocity.magnitude) * m_VelocityScale;
                    Include(position - direction * length);
                }
            }

            if (ps.HasAliveTrails)
            {
                var trailToWorld = ps.m_Trails.worldSpace ? Matrix4x4.identity : toWorld;
                foreach (var trail in ps.m_TrailList)
                {
                    if (trail == null || trail.Points.Count == 0) continue;
                    Include(trailToWorld.MultiplyPoint3x4(trail.Head));
                    foreach (var point in trail.Points)
                        Include(trailToWorld.MultiplyPoint3x4(point));
                }
            }

            if (min.x > max.x) min = max = m_GameObject.m_Transform.position;
            float margin = Mathf.Max(MinCullingExtent, 2f * VisibilityRadiusPerSize * largest * LargestAxis(scale));
            return new Bounds((min + max) * .5f, max - min + margin * Vector3.one);
        }

        static float LargestAxis(Vector3 v) => Mathf.Max(Mathf.Abs(v.x), Mathf.Max(Mathf.Abs(v.y), Mathf.Abs(v.z)));

        static float RowLength(in Matrix4x4 m, int row) =>
            Mathf.Sqrt(m[row, 0] * m[row, 0] + m[row, 1] * m[row, 1] + m[row, 2] * m[row, 2]);

        const float VisibilityRadiusPerSize = .71f;

        /// <summary>The smallest size of particle culling bounds (see PrepareCullingBounds).</summary>
        const float MinCullingExtent = 1e-4f;

        /// <summary>How far from a particle's centre its mesh reaches, in particle sizes: the
        /// farthest corner of any of the renderer's meshes.</summary>
        float MeshReach()
        {
            float reach = 0f;
            bool scaledPivot = Compat.ParticleTrailsAndBakeMeasured && m_Pivot != Vector3.zero;
            foreach (var mesh in m_Meshes)
            {
                if (mesh == null) continue;
                var b = mesh.bounds;
                var center = b.center;
                if (scaledPivot)
                {
                    var s = b.size;
                    center += new Vector3(m_Pivot.x * s.x, m_Pivot.y * s.y, -m_Pivot.z * s.z);
                }
                reach = Mathf.Max(reach, center.magnitude + b.extents.magnitude);
            }
            return reach;
        }

        static Bounds WorldBounds(ParticleSystem ps, in Matrix4x4 toWorld, Vector3 scale)
        {
            float halfMaxScale = 0.5f * LargestAxis(scale);
            bool worldSpace = ps.m_Main.simulationSpace == ParticleSystemSimulationSpace.World;
            bool simpleSize = !ps.m_Size.enabled && !ps.m_SizeBySpeed.enabled && !ps.m_Noise.enabled;
            bool size3D = ps.m_Storage3DSize;
            float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
            float maxX = -float.MaxValue, maxY = -float.MaxValue, maxZ = -float.MaxValue;
            var particles = ps.m_Particles;
            int count = ps.m_Count;
            for (int i = 0; i < count; i++)
            {
                ref var p = ref particles[i];
                Vector3 w = worldSpace ? p.m_Position : toWorld.MultiplyPoint3x4(p.m_Position);
                float maxAxisSize;
                if (simpleSize)
                {
                    maxAxisSize = size3D ? LargestAxis(p.m_StartSize) : Mathf.Abs(p.m_StartSize.x);
                }
                else
                {
                    maxAxisSize = LargestAxis(ps.CurrentSize3D(ref p));
                }
                float r = halfMaxScale * maxAxisSize;
                float lx = w.x - r, ly = w.y - r, lz = w.z - r;
                float hx = w.x + r, hy = w.y + r, hz = w.z + r;
                if (lx < minX) minX = lx;
                if (ly < minY) minY = ly;
                if (lz < minZ) minZ = lz;
                if (hx > maxX) maxX = hx;
                if (hy > maxY) maxY = hy;
                if (hz > maxZ) maxZ = hz;
            }
            var b = new Bounds();
            b.SetMinMax(new Vector3(minX, minY, minZ), new Vector3(maxX, maxY, maxZ));
            return b;
        }

        internal override void CollectDraws(FrameBuilder.CameraContext camera, List<FrameBuilder.DrawItem> into)
        {
            var ps = System;
            if (ps == null || ps.m_DrawPending) return;
            CollectTrails(ps, camera, into);
            if (ps.m_Count == 0 || m_RenderMode == ParticleSystemRenderMode.None) return;
            // Without a material the particles draw with the error material (measured: magenta).
            var material = m_Materials.Length > 0 ? m_Materials[0] : null;
            if (material == null) material = Material.Error;
            if (material == null) return;
            // A renderer list that leaves the draw out gets no geometry built for it (the system
            // still requests its streams, as building them would).
            if (FrameBuilder.CollectingListDrops(material))
            {
                RequestStreams(ps);
                return;
            }
            ulong meshHandle;
            long tris, verts;
            if (Native.HasUploadParticleMeshNative && ParticleMeshNative.HasNativeBuffers)
            {
                if (!m_Geometry.BuildAndUploadNative(this, ps, View.Of(camera), camera.Camera, out meshHandle)) return;
                tris = m_Geometry.IndexCount / 3;
                verts = m_Geometry.VertexCount;
            }
            else
            {
                if (!m_Geometry.BuildAndWriteStreaming(this, ps, View.Of(camera), camera.Camera, out var mesh)) return;
                Unbound.Runtime.Profiling.RenderStats.MeasureMesh(mesh, 0, 1, out tris, out verts);
                meshHandle = mesh.Sync();
            }
            float distance = FrameBuilder.Distance(camera, m_Geometry.Center);
            if (m_SortingFudge != 0f)
            {
                // Fudge moves the system's sorting distance (lower draws later, over other transparents).
                if (camera.Orthographic) distance += m_SortingFudge;
                else
                {
                    float d = Mathf.Max(0f, Mathf.Sqrt(Mathf.Max(0f, distance)) + m_SortingFudge);
                    distance = d * d;
                }
            }
            into.Add(new FrameBuilder.DrawItem
            {
                Mesh = meshHandle,
                Submesh = 0,
                Triangles = tris,
                Vertices = verts,
                Material = material,
                Model = Matrix4x4.identity,
                Color = Color.white,
                MainTexture = m_Geometry.Texture != null ? TextureHandles.Of(m_Geometry.Texture) : 0,
                Queue = material.renderQueue,
                SortingLayer = SortingLayer.GetLayerValueFromID(m_SortingLayerID),
                SortingOrder = m_SortingOrder,
                Distance = distance,
                Sequence = FrameBuilder.NextSequence(),
                Masked = this,
                Groups = FrameBuilder.GroupsOf(this, camera),
            });
        }

        /// <summary>The system keeps the optional per-particle sums the renderer's vertex streams
        /// request: native allocates them when geometry first requests them, and they keep
        /// accumulating if a later layout omits the stream, until restart.</summary>
        internal void RequestStreams(ParticleSystem ps)
        {
            foreach (var stream in m_VertexStreams)
                if (stream >= ParticleSystemVertexStream.NoiseSumX && stream <= ParticleSystemVertexStream.NoiseSumXYZ)
                    ps.m_NoiseSumEnabled = true;
        }

        internal readonly Geometry m_TrailGeometry = new Geometry();
        readonly Dictionary<Camera, Mesh> m_TrailMeshes = new Dictionary<Camera, Mesh>();

        void CollectTrails(ParticleSystem ps, FrameBuilder.CameraContext camera, List<FrameBuilder.DrawItem> into)
        {
            if (!ps.m_Trails.enabled || (ps.m_Trails.mode == ParticleSystemTrailMode.PerParticle && ps.m_TrailList.Count == 0)) return;
            var material = trailMaterial;
            if (material == null || FrameBuilder.CollectingListDrops(material)) return;
            ulong trailMeshHandle;
            long trailTris, trailVerts;
            if (Native.HasUploadParticleMeshNative && ParticleMeshNative.HasNativeBuffers)
            {
                if (!m_TrailGeometry.BuildTrailsAndUploadNative(this, ps, View.Of(camera), TrailStreams(ps), camera.Camera, out trailMeshHandle)) return;
                trailTris = m_TrailGeometry.IndexCount / 3;
                trailVerts = m_TrailGeometry.VertexCount;
            }
            else
            {
                if (!m_TrailGeometry.BuildTrailsAndWriteStreaming(this, ps, View.Of(camera), TrailStreams(ps), camera.Camera, out var mesh)) return;
                Unbound.Runtime.Profiling.RenderStats.MeasureMesh(mesh, 0, 1, out trailTris, out trailVerts);
                trailMeshHandle = mesh.Sync();
            }
            into.Add(new FrameBuilder.DrawItem
            {
                Mesh = trailMeshHandle,
                Submesh = 0,
                Triangles = trailTris,
                Vertices = trailVerts,
                Material = material,
                Model = Matrix4x4.identity,
                Color = Color.white,
                Queue = material.renderQueue,
                SortingLayer = SortingLayer.GetLayerValueFromID(m_SortingLayerID),
                SortingOrder = m_SortingOrder,
                Distance = FrameBuilder.Distance(camera, m_TrailGeometry.Center),
                Sequence = FrameBuilder.NextSequence(),
                Masked = this,
                Groups = FrameBuilder.GroupsOf(this, camera),
            });
        }

        internal ulong EnsureNativeMeshBuffer()
        {
            long epoch = ParticleMeshNative.BufferResetEpoch;
            if (m_NativeMeshBufferId != 0 && m_NativeMeshBufferEpoch == epoch)
                return m_NativeMeshBufferId;
            ulong id = ParticleMeshNative.CreateBuffer();
            if (id != 0)
            {
                m_NativeMeshBufferId = id;
                m_NativeMeshBufferEpoch = epoch;
            }
            return id;
        }

        internal ulong EnsureNativeTrailBuffer()
        {
            long epoch = ParticleMeshNative.BufferResetEpoch;
            if (m_NativeTrailBufferId != 0 && m_NativeTrailBufferEpoch == epoch)
                return m_NativeTrailBufferId;
            ulong id = ParticleMeshNative.CreateBuffer();
            if (id != 0)
            {
                m_NativeTrailBufferId = id;
                m_NativeTrailBufferEpoch = epoch;
            }
            return id;
        }

        internal ulong MeshHandleFor(Camera camera)
        {
            if (camera == null)
            {
                if (m_FallbackMeshHandle == 0) m_FallbackMeshHandle = RenderHandles.Next();
                return m_FallbackMeshHandle;
            }
            if (m_CameraMeshHandles.TryGetValue(camera, out ulong handle) && handle != 0) return handle;
            PruneDeadCameraHandles(m_CameraMeshHandles);
            handle = RenderHandles.Next();
            m_CameraMeshHandles[camera] = handle;
            return handle;
        }

        internal ulong TrailMeshHandleFor(Camera camera)
        {
            if (camera == null)
            {
                if (m_FallbackTrailMeshHandle == 0) m_FallbackTrailMeshHandle = RenderHandles.Next();
                return m_FallbackTrailMeshHandle;
            }
            if (m_TrailMeshHandles.TryGetValue(camera, out ulong handle) && handle != 0) return handle;
            PruneDeadCameraHandles(m_TrailMeshHandles);
            handle = RenderHandles.Next();
            m_TrailMeshHandles[camera] = handle;
            return handle;
        }

        static void PruneDeadCameraHandles(Dictionary<Camera, ulong> map)
        {
            if (map.Count <= 8) return;
            s_DeadCameras.Clear();
            foreach (var pair in map)
                if (pair.Key == null) s_DeadCameras.Add(pair.Key);
            for (int i = 0; i < s_DeadCameras.Count; i++)
            {
                var c = s_DeadCameras[i];
                if (map[c] != 0) Native.ReleaseMesh(map[c]);
                map.Remove(c);
            }
            s_DeadCameras.Clear();
        }

        /// <summary>The mesh drawn for one camera (used in headless streaming paths without a native render backend).</summary>
        Mesh MeshFor(Camera camera)
        {
            if (camera == null)
            {
                m_FallbackMesh ??= new Mesh { name = "ParticleSystemRenderer" };
                return m_FallbackMesh;
            }
            if (m_CameraMeshes.TryGetValue(camera, out var mesh) && mesh != null) return mesh;
            PruneDeadCameraMeshes(m_CameraMeshes);
            mesh = new Mesh { name = "ParticleSystemRenderer" };
            m_CameraMeshes[camera] = mesh;
            return mesh;
        }

        Mesh TrailMeshFor(Camera camera)
        {
            if (camera == null)
            {
                m_FallbackTrailMesh ??= new Mesh { name = "ParticleSystemRenderer Trails" };
                return m_FallbackTrailMesh;
            }
            if (m_TrailMeshes.TryGetValue(camera, out var mesh) && mesh != null) return mesh;
            PruneDeadCameraMeshes(m_TrailMeshes);
            mesh = new Mesh { name = "ParticleSystemRenderer Trails" };
            m_TrailMeshes[camera] = mesh;
            return mesh;
        }

        static void PruneDeadCameraMeshes(Dictionary<Camera, Mesh> map)
        {
            if (map.Count <= 8) return;
            s_DeadCameras.Clear();
            foreach (var pair in map)
                if (pair.Key == null) s_DeadCameras.Add(pair.Key);
            for (int i = 0; i < s_DeadCameras.Count; i++)
            {
                var c = s_DeadCameras[i];
                if (map[c] != null) DestroyImmediate(map[c]);
                map.Remove(c);
            }
            s_DeadCameras.Clear();
        }

        internal override void OnEngineDestroy()
        {
            base.OnEngineDestroy();
            foreach (var mesh in m_CameraMeshes.Values)
                if (mesh != null) DestroyImmediate(mesh);
            m_CameraMeshes.Clear();
            foreach (var mesh in m_TrailMeshes.Values)
                if (mesh != null) DestroyImmediate(mesh);
            m_TrailMeshes.Clear();
            foreach (var handle in m_CameraMeshHandles.Values)
                if (handle != 0) Native.ReleaseMesh(handle);
            m_CameraMeshHandles.Clear();
            foreach (var handle in m_TrailMeshHandles.Values)
                if (handle != 0) Native.ReleaseMesh(handle);
            m_TrailMeshHandles.Clear();
            if (m_FallbackMesh != null) DestroyImmediate(m_FallbackMesh);
            m_FallbackMesh = null;
            if (m_FallbackTrailMesh != null) DestroyImmediate(m_FallbackTrailMesh);
            m_FallbackTrailMesh = null;
            if (m_FallbackMeshHandle != 0) { Native.ReleaseMesh(m_FallbackMeshHandle); m_FallbackMeshHandle = 0; }
            if (m_FallbackTrailMeshHandle != 0) { Native.ReleaseMesh(m_FallbackTrailMeshHandle); m_FallbackTrailMeshHandle = 0; }
            if (m_NativeMeshBufferId != 0)
            {
                if (m_NativeMeshBufferEpoch == ParticleMeshNative.BufferResetEpoch)
                    ParticleMeshNative.DestroyBuffer(m_NativeMeshBufferId);
                m_NativeMeshBufferId = 0;
                m_NativeMeshBufferEpoch = -1;
            }
            if (m_NativeTrailBufferId != 0)
            {
                if (m_NativeTrailBufferEpoch == ParticleMeshNative.BufferResetEpoch)
                    ParticleMeshNative.DestroyBuffer(m_NativeTrailBufferId);
                m_NativeTrailBufferId = 0;
                m_NativeTrailBufferEpoch = -1;
            }
        }

        /// <summary>What a camera contributes to particle geometry.</summary>
        internal struct View
        {
            internal Vector3 Position;
            internal Vector3 Right;
            internal Vector3 Up;
            internal Vector3 Forward;
            internal bool Orthographic;
            internal float OrthographicSize;
            internal float TanHalfFov;
            /// <summary>The camera's world-space velocity (stretched particles' camera velocity scale).</summary>
            internal Vector3 Velocity;
            /// <summary>The camera's width over height.</summary>
            internal float Aspect;

            internal static View Of(FrameBuilder.CameraContext camera) => FromMatrix(camera.View, camera.Position, camera.Orthographic, camera.Camera);

            internal static View Of(Camera camera) => FromMatrix(camera.worldToCameraMatrix, camera.transform.position, camera.orthographic, camera);

            /// <summary>The camera axes are the rows of the world-to-camera matrix (it looks down -Z).</summary>
            internal static View FromMatrix(Matrix4x4 worldToCamera, Vector3 position, bool orthographic, Camera camera)
            {
                var right = new Vector3(worldToCamera.m00, worldToCamera.m01, worldToCamera.m02).normalized;
                var up = new Vector3(worldToCamera.m10, worldToCamera.m11, worldToCamera.m12).normalized;
                var back = new Vector3(worldToCamera.m20, worldToCamera.m21, worldToCamera.m22).normalized;
                return new View
                {
                    Position = position,
                    Right = right,
                    Up = up,
                    Forward = -back,
                    Orthographic = orthographic,
                    OrthographicSize = camera != null ? camera.orthographicSize : 5f,
                    TanHalfFov = Mathf.Tan((camera != null ? camera.fieldOfView : 60f) * 0.5f * Mathf.Deg2Rad),
                    Velocity = camera != null ? camera.velocity : Vector3.zero,
                    Aspect = camera != null ? camera.aspect : 1f,
                };
            }

            internal static bool SameFloatBits(float a, float b) =>
                BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

            internal static bool SameVector3Bits(in Vector3 a, in Vector3 b) =>
                SameFloatBits(a.x, b.x) && SameFloatBits(a.y, b.y) && SameFloatBits(a.z, b.z);

            internal static bool SameMatrixBits(in Matrix4x4 a, in Matrix4x4 b) =>
                SameFloatBits(a.m00, b.m00) && SameFloatBits(a.m01, b.m01) && SameFloatBits(a.m02, b.m02) && SameFloatBits(a.m03, b.m03)
                && SameFloatBits(a.m10, b.m10) && SameFloatBits(a.m11, b.m11) && SameFloatBits(a.m12, b.m12) && SameFloatBits(a.m13, b.m13)
                && SameFloatBits(a.m20, b.m20) && SameFloatBits(a.m21, b.m21) && SameFloatBits(a.m22, b.m22) && SameFloatBits(a.m23, b.m23)
                && SameFloatBits(a.m30, b.m30) && SameFloatBits(a.m31, b.m31) && SameFloatBits(a.m32, b.m32) && SameFloatBits(a.m33, b.m33);

            internal bool ExactEquals(in View other) =>
                SameVector3Bits(in Position, in other.Position)
                && SameVector3Bits(in Right, in other.Right)
                && SameVector3Bits(in Up, in other.Up)
                && SameVector3Bits(in Forward, in other.Forward)
                && Orthographic == other.Orthographic
                && SameFloatBits(OrthographicSize, other.OrthographicSize)
                && SameFloatBits(TanHalfFov, other.TanHalfFov)
                && SameVector3Bits(in Velocity, in other.Velocity)
                && SameFloatBits(Aspect, other.Aspect);
        }

        /// <summary>Builds the particles' vertices for one view, reusing its buffers.</summary>
        internal sealed partial class Geometry
        {
            /// <summary>The build is for a bake (BakeMesh, BakeTexture), not for drawing.</summary>
            internal bool Baking;
            internal Vector3[] Positions = new Vector3[64];
            internal Vector3[] Normals = new Vector3[64];
            internal Color32[] Colors = new Color32[64];
            internal Vector4[] Uvs = new Vector4[64];
            internal Vector4[] Tangents = new Vector4[64];
            internal int[] Indices = new int[96];
            internal int VertexCount;
            internal int IndexCount;
            internal Vector3 Center;
            internal Texture Texture;

            void Reserve(int vertices, int indices)
            {
                if (Positions.Length < vertices)
                {
                    int n = Math.Max(vertices, Positions.Length * 2);
                    Array.Resize(ref Positions, n);
                    Array.Resize(ref Normals, n);
                    Array.Resize(ref Colors, n);
                    Array.Resize(ref Uvs, n);
                    Array.Resize(ref Tangents, n);
                }
                if (Indices.Length < indices) Array.Resize(ref Indices, Math.Max(indices, Indices.Length * 2));
            }

            // Scratch lists reused by every build (per frame and per camera).
            readonly List<Mesh> m_LiveMeshes = new List<Mesh>();
            /// <summary>Whether a particle mesh of the last build has 32-bit indices.</summary>
            bool m_SourceIndex32;

            /// <summary>Whether the built geometry takes a 32-bit index buffer: more than 65534
            /// vertices on Unity 6000.0 (65535 on unmeasured releases), or a particle mesh with
            /// 32-bit indices (6000.0.71f1, tests/projects/particlerender meshindex/*,
            /// tests/projects/particletrailsbake baketrails.*).</summary>
            internal bool Index32 => VertexCount > (Compat.ParticleTrailsAndBakeMeasured ? 65534 : 65535) || m_SourceIndex32;
            readonly List<ParticleSystem.Trail> m_DrawTrails = new List<ParticleSystem.Trail>();

            internal bool BuildTrails(ParticleSystem ps, View view, List<ParticleSystemVertexStream> streams, Matrix4x4? simulationPose = null)
            {
                if (!TryBuildTrailsNative(ps, in view, streams, simulationPose, out bool nativeBuilt))
                    throw new InvalidOperationException("Unbound: native particle trail builder is not available.");
                return nativeBuilt;
            }

            internal bool Build(ParticleSystemRenderer r, ParticleSystem ps, View view, Matrix4x4? simulationPose = null)
            {
                if (!TryBuildNative(r, ps, in view, simulationPose, out bool nativeBuilt))
                    throw new InvalidOperationException("Unbound: native particle mesh builder is not available.");
                return nativeBuilt;
            }

            static Matrix4x4 LinearPart(Matrix4x4 m)
            {
                m.m03 = m.m13 = m.m23 = 0f;
                return m;
            }

            /// <summary>Writes the built geometry into a mesh (vertices transformed by `transform`).
            /// A draw mesh (<paramref name="streaming"/>) keeps its arrays at a capacity that only
            /// grows and uploads the built counts, so a mesh rebuilt every frame allocates nothing
            /// once its capacity covers the geometry; a baked mesh gets exact arrays.</summary>
            internal void WriteTo(Mesh mesh, Matrix4x4 transform, bool streaming = false)
            {
                bool identity = transform == Matrix4x4.identity;
                int n = VertexCount;
                int length = streaming ? Mesh.StreamCapacity(mesh.m_Vertices.Length, n) : n;
                var positions = mesh.m_Vertices.Length == length ? mesh.m_Vertices : new Vector3[length];
                if (identity) Array.Copy(Positions, positions, n);
                else for (int i = 0; i < n; i++) positions[i] = transform.MultiplyPoint3x4(Positions[i]);
                mesh.m_Vertices = positions;
                // A channel exists when its stream does (a streamed mesh keeps it across empty
                // frames; a baked one has none without vertices).
                if (m_StreamNormals && (n > 0 || streaming))
                {
                    var normals = mesh.m_Normals != null && mesh.m_Normals.Length == length ? mesh.m_Normals : new Vector3[length];
                    if (identity) Array.Copy(Normals, normals, n);
                    else for (int i = 0; i < n; i++) normals[i] = transform.MultiplyVector(Normals[i]).normalized;
                    mesh.m_Normals = normals;
                }
                else mesh.m_Normals = null;
                if (m_StreamColors && (n > 0 || streaming))
                {
                    var colors = mesh.m_Colors != null && mesh.m_Colors.Length == length ? mesh.m_Colors : new Color32[length];
                    Array.Copy(Colors, colors, n);
                    mesh.m_Colors = colors;
                }
                else mesh.m_Colors = null;
                WriteStreamAttributes(mesh, transform, identity, length, streaming);
                mesh.WriteStreamedTriangles(Indices, IndexCount, Index32, streaming);
                // A draw mesh's bounds are not used (its draw is culled by the particles').
                if (!streaming) mesh.UpdateBounds();
                mesh.FinishStreamedWrite(n, IndexCount, streaming);
            }
        }
    }
}
