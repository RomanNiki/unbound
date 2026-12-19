using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unbound.Runtime;
using UnityEngine.Rendering;

namespace UnityEngine
{
    /// <summary>What RenderMesh and its kin draw with: the material, the layer and camera, the
    /// property block, shadow and probe settings.</summary>
    public partial struct RenderParams
    {
        public RenderParams(Material mat)
        {
            layer = 0;
            renderingLayerMask = RenderingLayerMask.defaultRenderingLayerMask;
            rendererPriority = 0;
            instanceID = 0;
            worldBounds = new Bounds(Vector3.zero, Vector3.zero);
            camera = null;
            motionVectorMode = MotionVectorGenerationMode.Camera;
            reflectionProbeUsage = ReflectionProbeUsage.Off;
            material = mat;
            matProps = null;
            shadowCastingMode = ShadowCastingMode.Off;
            receiveShadows = false;
            lightProbeUsage = LightProbeUsage.Off;
            overrideSceneCullingMask = false;
            sceneCullingMask = 0;
        }

        public int layer { get; set; }
        public uint renderingLayerMask { get; set; }
        public int rendererPriority { get; set; }
        public int instanceID { get; set; }
        public Bounds worldBounds { get; set; }
        public Camera camera { get; set; }
        public MotionVectorGenerationMode motionVectorMode { get; set; }
        public ReflectionProbeUsage reflectionProbeUsage { get; set; }
        public Material material { get; set; }
        public MaterialPropertyBlock matProps { get; set; }
        public ShadowCastingMode shadowCastingMode { get; set; }
        public bool receiveShadows { get; set; }
        public LightProbeUsage lightProbeUsage { get; set; }
        public bool overrideSceneCullingMask { get; set; }
        public ulong sceneCullingMask { get; set; }
    }

    /// <summary>
    /// Instanced and procedural draws queued for this frame's cameras. Unbound draws an instanced
    /// batch as one draw per instance, each with its matrix and, from the property block's arrays,
    /// its element of every array (what UNITY_ACCESS_INSTANCED_PROP reads).
    /// </summary>
    public partial class Graphics
    {
        internal static readonly int kMaxDrawMeshInstanceCount = 1023;

        /// <summary>The block's values for every draw of one instanced or multi-command call: its
        /// arrays copied once (<see cref="GfxStream.SharedArray"/>: the stream carries each once
        /// and the renderer gives each instance its element, GfxStream.MeshInstance), the rest as
        /// set; null for no values. Later changes to the block do not reach the queued draws.</summary>
        internal static Dictionary<int, object> InstanceProperties(MaterialPropertyBlock block)
        {
            if (block == null || block.isEmpty) return null;
            var values = new Dictionary<int, object>(block.m_Values.Count + 1);
            foreach (var p in block.m_Values) values[p.Key] = (object)GfxStream.SharedArray.Of(p.Value) ?? p.Value;
            return values;
        }

        static readonly int s_MeshInstanceBatchLimits = Shader.PropertyToID("<MeshInstanceBatchLimits>");

        // The property element remains submission-relative even when the shader ID restarts
        // at a native batch boundary. The compiled pass supplies its property-buffer layout.
        static Dictionary<int, object> MeshInstanceProperties(MaterialPropertyBlock block)
        {
            var values = InstanceProperties(block) ?? new Dictionary<int, object>(1);
            var limits = Compat.MeshInstanceBatchLimits;
            if (limits.x == 0) Stubs.Ignored("Graphics mesh-instancing batch ID limits", "are unmeasured for this Unity release; logical IDs remain sequential");
            values[s_MeshInstanceBatchLimits] = limits;
            return values;
        }

        static Bounds Transformed(Bounds local, Matrix4x4 matrix)
        {
            var center = matrix.MultiplyPoint3x4(local.center);
            var e = local.extents;
            var extents = new Vector3(
                Mathf.Abs(matrix.m00) * e.x + Mathf.Abs(matrix.m01) * e.y + Mathf.Abs(matrix.m02) * e.z,
                Mathf.Abs(matrix.m10) * e.x + Mathf.Abs(matrix.m11) * e.y + Mathf.Abs(matrix.m12) * e.z,
                Mathf.Abs(matrix.m20) * e.x + Mathf.Abs(matrix.m21) * e.y + Mathf.Abs(matrix.m22) * e.z);
            return new Bounds(center, extents * 2f);
        }

        /// <summary>The release's checks, in its order, with its runtime's messages: the count must
        /// lie within the matrices given (tests/projects/srpmembers instanced.*).</summary>
        static void CheckInstanced(Mesh mesh, int submeshIndex, Material material, Matrix4x4[] matrices, int count,
            LightProbeUsage lightProbeUsage, LightProbeProxyVolume lightProbeProxyVolume)
        {
            if (!SystemInfo.supportsInstancing) throw new InvalidOperationException("Instancing is not supported.");
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));
            if (submeshIndex < 0 || submeshIndex >= mesh.subMeshCount) throw new ArgumentOutOfRangeException(nameof(submeshIndex), "submeshIndex out of range.");
            if (material == null) throw new ArgumentNullException(nameof(material));
            if (!material.enableInstancing) throw new InvalidOperationException("Material needs to enable instancing for use with DrawMeshInstanced.");
            if (matrices == null) throw new ArgumentNullException(nameof(matrices));
            int most = Math.Min(kMaxDrawMeshInstanceCount, matrices.Length);
            if (count < 0 || count > most) throw new ArgumentOutOfRangeException(nameof(count), $"Count must be in the range of 0 to {most}.");
            if (lightProbeUsage == LightProbeUsage.UseProxyVolume && lightProbeProxyVolume == null)
                throw new ArgumentException("Argument lightProbeProxyVolume must not be null if lightProbeUsage is set to UseProxyVolume.", nameof(lightProbeProxyVolume));
        }

        /// <summary>The instances culled and sorted as a group ("Unity culls and sorts instanced
        /// Meshes as a group. It creates an axis-aligned bounding box that contains all the
        /// Meshes, calculates the center point, then uses this information to cull and sort the
        /// Mesh instances", DrawMeshInstanced 6000.0): every instance carries the box around the
        /// mesh's bounds through each drawn matrix as its world bounds, so cameras keep or cull
        /// them together and sort them at its centre, in the call's order among themselves (Unbound's
        /// choice, unmeasured; "does
        /// not further cull individual instances ... does not sort individual instances"). Each
        /// instance is still lit, probed and shadowed as before.</summary>
        public static void DrawMeshInstanced(Mesh mesh, int submeshIndex, Material material, Matrix4x4[] matrices, int count, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows, bool receiveShadows, int layer, Camera camera, LightProbeUsage lightProbeUsage, LightProbeProxyVolume lightProbeProxyVolume)
        {
            CheckInstanced(mesh, submeshIndex, material, matrices, count, lightProbeUsage, lightProbeProxyVolume);
            if (count == 0) return;
            // A proxy volume lights the instances as Blend Probes does, as it lights renderers
            // (LightProbeProxyVolume; rendering through the volume itself is not measured).
            if (lightProbeUsage == LightProbeUsage.UseProxyVolume) lightProbeUsage = LightProbeUsage.BlendProbes;
            var lighting = ImmediateLighting.Of(castShadows, receiveShadows, lightProbeUsage);
            // The box around every drawn instance's mesh bounds (the union of each instance's
            // bounds through its matrix: Unbound's choice of how the box is built, unmeasured).
            var bounds = default(Bounds);
            if (count > 0)
            {
                bounds = Transformed(mesh.bounds, matrices[0]);
                for (int i = 1; i < count; i++) bounds.Encapsulate(Transformed(mesh.bounds, matrices[i]));
            }
            if (lightProbeUsage == LightProbeUsage.BlendProbes && count > 0)
            {
                // One probe lights the whole batch: the one at the instances' bounds centre
                // (measured: tests/projects/lightprobes, a row of instances all lit alike).
                lighting = new ImmediateLighting { Cast = lighting.Cast, Receive = lighting.Receive, Probes = lighting.Probes, Reflections = lighting.Reflections };
                lighting.ProbePosition = bounds.center;
            }
            int queued = Immediate.Queued.Count;
            var values = MeshInstanceProperties(properties);
            uint call = Unbound.Runtime.Profiling.RenderStats.NewInstancingCall();
            for (int i = 0; i < count; i++)
                Immediate.Queue(mesh, matrices[i], material, layer, camera, submeshIndex, values, new DrawSetup { Instances = 1, MeshInstance = (uint)i, MeshInstanceCount = (uint)count, MeshInstanceCall = call }, lighting);
            // The group's sort key is the box's centre, ties within the call kept in call order
            // (Unbound's choice, unmeasured).
            WithWorldBounds(queued, bounds);
        }

        public static void DrawMeshInstanced(Mesh mesh, int submeshIndex, Material material, Matrix4x4[] matrices, int count, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows, bool receiveShadows, int layer, Camera camera, LightProbeUsage lightProbeUsage) =>
            DrawMeshInstanced(mesh, submeshIndex, material, matrices, count, properties, castShadows, receiveShadows, layer, camera, lightProbeUsage, null);
        public static void DrawMeshInstanced(Mesh mesh, int submeshIndex, Material material, Matrix4x4[] matrices, int count, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows, bool receiveShadows, int layer, Camera camera) =>
            DrawMeshInstanced(mesh, submeshIndex, material, matrices, count, properties, castShadows, receiveShadows, layer, camera, LightProbeUsage.BlendProbes);
        public static void DrawMeshInstanced(Mesh mesh, int submeshIndex, Material material, Matrix4x4[] matrices, int count, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows, bool receiveShadows, int layer) =>
            DrawMeshInstanced(mesh, submeshIndex, material, matrices, count, properties, castShadows, receiveShadows, layer, null);
        public static void DrawMeshInstanced(Mesh mesh, int submeshIndex, Material material, Matrix4x4[] matrices, int count, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows, bool receiveShadows) =>
            DrawMeshInstanced(mesh, submeshIndex, material, matrices, count, properties, castShadows, receiveShadows, 0);
        public static void DrawMeshInstanced(Mesh mesh, int submeshIndex, Material material, Matrix4x4[] matrices, int count, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows) => DrawMeshInstanced(mesh, submeshIndex, material, matrices, count, properties, castShadows, true);
        public static void DrawMeshInstanced(Mesh mesh, int submeshIndex, Material material, Matrix4x4[] matrices, int count, MaterialPropertyBlock properties) =>
            DrawMeshInstanced(mesh, submeshIndex, material, matrices, count, properties, ShadowCastingMode.On);
        public static void DrawMeshInstanced(Mesh mesh, int submeshIndex, Material material, Matrix4x4[] matrices, int count) =>
            DrawMeshInstanced(mesh, submeshIndex, material, matrices, count, null);
        /// <summary>Reads matrices.Length first, as the release does: null is Mono's NullReferenceException.</summary>
        public static void DrawMeshInstanced(Mesh mesh, int submeshIndex, Material material, Matrix4x4[] matrices) =>
            DrawMeshInstanced(mesh, submeshIndex, material, matrices,
                matrices?.Length ?? throw new NullReferenceException("Object reference not set to an instance of an object"));

        public static void DrawMeshInstanced(Mesh mesh, int submeshIndex, Material material, List<Matrix4x4> matrices, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows, bool receiveShadows, int layer, Camera camera, LightProbeUsage lightProbeUsage, LightProbeProxyVolume lightProbeProxyVolume)
        {
            if (matrices == null) throw new ArgumentNullException(nameof(matrices));
            DrawMeshInstanced(mesh, submeshIndex, material, matrices.ToArray(), matrices.Count, properties, castShadows, receiveShadows, layer, camera, lightProbeUsage, lightProbeProxyVolume);
        }

        public static void DrawMeshInstanced(Mesh mesh, int submeshIndex, Material material, List<Matrix4x4> matrices, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows, bool receiveShadows, int layer, Camera camera, LightProbeUsage lightProbeUsage) =>
            DrawMeshInstanced(mesh, submeshIndex, material, matrices, properties, castShadows, receiveShadows, layer, camera, lightProbeUsage, null);

        public static void DrawMeshInstanced(Mesh mesh, int submeshIndex, Material material, List<Matrix4x4> matrices, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows, bool receiveShadows, int layer, Camera camera) =>
            DrawMeshInstanced(mesh, submeshIndex, material, matrices, properties, castShadows, receiveShadows, layer, camera, LightProbeUsage.BlendProbes);
        public static void DrawMeshInstanced(Mesh mesh, int submeshIndex, Material material, List<Matrix4x4> matrices, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows, bool receiveShadows, int layer) =>
            DrawMeshInstanced(mesh, submeshIndex, material, matrices, properties, castShadows, receiveShadows, layer, null);
        public static void DrawMeshInstanced(Mesh mesh, int submeshIndex, Material material, List<Matrix4x4> matrices, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows, bool receiveShadows) =>
            DrawMeshInstanced(mesh, submeshIndex, material, matrices, properties, castShadows, receiveShadows, 0);
        public static void DrawMeshInstanced(Mesh mesh, int submeshIndex, Material material, List<Matrix4x4> matrices, MaterialPropertyBlock properties,
            ShadowCastingMode castShadows) => DrawMeshInstanced(mesh, submeshIndex, material, matrices, properties, castShadows, true);
        public static void DrawMeshInstanced(Mesh mesh, int submeshIndex, Material material, List<Matrix4x4> matrices, MaterialPropertyBlock properties) =>
            DrawMeshInstanced(mesh, submeshIndex, material, matrices, properties, ShadowCastingMode.On);
        public static void DrawMeshInstanced(Mesh mesh, int submeshIndex, Material material, List<Matrix4x4> matrices) =>
            DrawMeshInstanced(mesh, submeshIndex, material, matrices, null);

        // ------------------------------------------------------------------ RenderMesh

        public static void RenderMesh(in RenderParams rparams, Mesh mesh, int submeshIndex, Matrix4x4 objectToWorld, Matrix4x4? prevObjectToWorld = null)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));
            Render(rparams, mesh, submeshIndex, objectToWorld, null, null, prevObjectToWorld);
        }

        static int EffectiveLayer(in RenderParams rparams)
        {
            if (Compat.RenderingMeasured && (uint)rparams.layer >= 32u)
            {
                Debug.LogAssertion("DrawMesh layer has to be from in [0..31] range!");
                return 0;
            }
            return rparams.layer;
        }

        /// <summary>A RenderParams draw queued for this frame's cameras: its material, layer, camera,
        /// property block (or <paramref name="properties"/> in its place), shadow and probe
        /// settings; <paramref name="setup"/> for instanced or indirect draws. Set world bounds go
        /// with the draw: cameras cull and sort it by them ("Used to cull and sort the rendered
        /// geometry", RenderParams.worldBounds), each draw of one call alike.</summary>
        static void Render(in RenderParams rparams, Mesh mesh, int submeshIndex, Matrix4x4 objectToWorld, DrawSetup? setup,
            Dictionary<int, object> properties = null, Matrix4x4? prevObjectToWorld = null, bool strictWorldBounds = false, int? layerOverride = null)
        {
            if (rparams.material == null) throw new ArgumentNullException("rparams.material");
            int layer = layerOverride ?? EffectiveLayer(rparams);
            int queued = Immediate.Queued.Count;
            Immediate.Queue(mesh, objectToWorld, rparams.material, layer, rparams.camera, submeshIndex, properties ?? Immediate.Values(rparams.matProps), setup, Lighting(rparams));
            if (Immediate.Queued.Count == queued + 1)
            {
                if (strictWorldBounds && Compat.RenderingMeasured)
                {
                    // RenderMeshPrimitives and indirect RenderParams draws always cull against
                    // rparams.worldBounds, including default(Bounds) (matches the Unity 6000.0.71f1
                    // Editor, tests/projects/renderindirectwrapw).
                    var entry = Immediate.Queued[queued];
                    entry.WorldBounds = rparams.worldBounds;
                    entry.StrictWorldBounds = true;
                    Immediate.Queued[queued] = entry;
                }
                else if (!rparams.worldBounds.Equals(default(Bounds)))
                {
                    // Bounds left at the constructor's zero value are not set for RenderMesh: the
                    // draw keeps its mesh's bounds (tests/projects/graphics renderMesh).
                    var entry = Immediate.Queued[queued];
                    entry.WorldBounds = rparams.worldBounds;
                    Immediate.Queued[queued] = entry;
                }
            }
            WithRenderParams(queued, rparams, prevObjectToWorld);
        }

        /// <summary>Stamps a RenderParams call's renderingLayerMask, rendererPriority,
        /// motionVectorMode, and optional prevObjectToWorld onto every draw it queued (from
        /// <paramref name="from"/> on): measured on Unity 6000.0.71f1,
        /// tests/projects/renderparams.</summary>
        static void WithRenderParams(int from, in RenderParams rparams, Matrix4x4? prevObjectToWorld = null)
        {
            for (int i = from; i < Immediate.Queued.Count; i++)
            {
                var entry = Immediate.Queued[i];
                entry.RenderingLayerMask = rparams.renderingLayerMask;
                if (Compat.RenderingMeasured)
                {
                    entry.RendererPriority = rparams.rendererPriority;
                    entry.MotionVectorMode = rparams.motionVectorMode;
                    entry.PrevObjectToWorld = prevObjectToWorld;
                }
                Immediate.Queued[i] = entry;
            }
        }

        static ImmediateLighting Lighting(in RenderParams rparams) =>
            ImmediateLighting.Of(rparams.shadowCastingMode, rparams.receiveShadows, rparams.lightProbeUsage, null, rparams.reflectionProbeUsage);

        /// <summary>Instances whose data starts with their object-to-world matrix (Matrix4x4 or a
        /// struct led by one). Cameras cull and sort all the instances of the call by one set of
        /// bounds, as one entity ("Unity automatically calculates bounds for all the instances of
        /// this Mesh unless you override the bounds using RenderParams.worldBounds. Unity uses the
        /// bounds to cull and sort all the instances of this Mesh as a single entity",
        /// RenderMeshInstanced 6000.0): set world bounds, or, when they are left at the
        /// constructor's zero value, the box around every drawn instance's mesh bounds. Each
        /// instance is still lit, probed and shadowed as before.</summary>
        static void RenderInstances(in RenderParams rparams, Mesh mesh, int submeshIndex, ReadOnlySpan<byte> data, int stride, int instanceCount, int startInstance)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));
            if (rparams.material == null) throw new ArgumentNullException("rparams.material");
            if (!rparams.material.enableInstancing) throw new InvalidOperationException("Material needs to enable instancing for use with RenderMeshInstanced.");
            if (stride < 64) throw new InvalidOperationException("The instance data must start with an object-to-world Matrix4x4.");
            if (Compat.RenderingMeasured && stride > 64 && rparams.motionVectorMode != MotionVectorGenerationMode.Camera)
                Stubs.Ignored("Graphics.RenderMeshInstanced custom struct prevObjectToWorld", "per-instance prevObjectToWorld fields in custom instance structs are unmeasured");
            int available = data.Length / stride;
            if (instanceCount < 0) instanceCount = available - startInstance;
            if (startInstance < 0 || startInstance + instanceCount > available) throw new ArgumentOutOfRangeException(nameof(startInstance), "instance range out of the data's bounds");
            var lighting = Lighting(rparams);
            // Unset world bounds: the box around each drawn instance's mesh bounds through its
            // matrix (Unbound's choice of how the automatic bounds are built, unmeasured).
            bool automatic = rparams.worldBounds.Equals(default(Bounds));
            var bounds = default(Bounds);
            int queued = Immediate.Queued.Count;
            var values = MeshInstanceProperties(rparams.matProps);
            uint call = Unbound.Runtime.Profiling.RenderStats.NewInstancingCall();
            for (int i = 0; i < instanceCount; i++)
            {
                var matrix = System.Runtime.InteropServices.MemoryMarshal.Read<Matrix4x4>(data.Slice((startInstance + i) * stride, 64));
                Immediate.Queue(mesh, matrix, rparams.material, rparams.layer, rparams.camera, submeshIndex, values, new DrawSetup { Instances = 1, MeshInstance = (uint)i, MeshInstanceCount = (uint)instanceCount, MeshInstanceCall = call }, lighting);
                if (!automatic) continue;
                if (i == 0) bounds = Transformed(mesh.bounds, matrix);
                else bounds.Encapsulate(Transformed(mesh.bounds, matrix));
            }
            // The entity's sort key is the bounds' centre, ties within the call kept in call
            // order (Unbound's choice, unmeasured).
            WithWorldBounds(queued, automatic ? bounds : rparams.worldBounds);
            WithRenderParams(queued, rparams);
        }

        public static void RenderMeshInstanced<T>(in RenderParams rparams, Mesh mesh, int submeshIndex, T[] instanceData, int instanceCount = -1, int startInstance = 0) where T : unmanaged
        {
            if (instanceData == null) throw new ArgumentNullException(nameof(instanceData));
            RenderInstances(rparams, mesh, submeshIndex, System.Runtime.InteropServices.MemoryMarshal.AsBytes(instanceData.AsSpan()), UnsafeUtility.SizeOf<T>(), instanceCount, startInstance);
        }

        public static void RenderMeshInstanced<T>(in RenderParams rparams, Mesh mesh, int submeshIndex, List<T> instanceData, int instanceCount = -1, int startInstance = 0) where T : unmanaged
        {
            if (instanceData == null) throw new ArgumentNullException(nameof(instanceData));
            RenderInstances(rparams, mesh, submeshIndex, System.Runtime.InteropServices.MemoryMarshal.AsBytes(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(instanceData)), UnsafeUtility.SizeOf<T>(), instanceCount, startInstance);
        }

        public static unsafe void RenderMeshInstanced<T>(RenderParams rparams, Mesh mesh, int submeshIndex, NativeArray<T> instanceData, int instanceCount = -1, int startInstance = 0) where T : unmanaged
        {
            int size = UnsafeUtility.SizeOf<T>();
            var bytes = new ReadOnlySpan<byte>(NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(instanceData), instanceData.Length * size);
            RenderInstances(rparams, mesh, submeshIndex, bytes, size, instanceCount, startInstance);
        }

        // ------------------------------------------------------------------ RenderPrimitives, RenderMeshIndirect, RenderMeshPrimitives

        /// <summary>The RenderParams settings unmeasured release families do not act on yet, each
        /// warned once: non-default rendering layer mask, renderer priority and motion vector mode.
        /// Measured for Unity 6000.0.71f1 in tests/projects/renderparams.
        /// The instance ID (Scene view picking) and the Scene culling mask are Editor scene-view
        /// settings a game's cameras do not observe.</summary>
        static void WarnUnhonoured(in RenderParams rparams, string method)
        {
            if (Compat.RenderingMeasured) return;
            uint defaultMask = RenderingLayerMask.defaultRenderingLayerMask;
            if (rparams.renderingLayerMask != defaultMask) Stubs.Ignored("Graphics.Render* RenderParams.renderingLayerMask");
            if (rparams.rendererPriority != 0) Stubs.Ignored("Graphics.Render* RenderParams.rendererPriority");
            if (rparams.motionVectorMode != MotionVectorGenerationMode.Camera) Stubs.Ignored("Graphics.Render* RenderParams.motionVectorMode");
        }

        /// <summary>Non-indexed primitives without a mesh (the shader builds them from SV_VertexID
        /// and SV_InstanceID): DrawProcedural with RenderParams.</summary>
        public static void RenderPrimitives(in RenderParams rparams, MeshTopology topology, int vertexCount, int instanceCount = 1)
        {
            if (rparams.material == null) throw new ArgumentNullException("rparams.material");
            WarnUnhonoured(rparams, nameof(RenderPrimitives));
            if (vertexCount <= 0 || !ProceduralMeshes.TryResolveDirectInstances(instanceCount, out var setup)) return;
            Render(rparams, ProceduralMeshes.Get(topology, vertexCount), 0, Matrix4x4.identity, setup);
        }

        /// <summary>Instances of a mesh's submesh whose per-instance data the shader reads itself
        /// (SV_InstanceID): matches the Unity 6000.0.71f1 Editor
        /// (tests/projects/renderindirectwrapw).</summary>
        public static void RenderMeshPrimitives(in RenderParams rparams, Mesh mesh, int submeshIndex, int instanceCount = 1)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));
            if (!Compat.RenderingMeasured && rparams.material == null) throw new ArgumentNullException("rparams.material");
            WarnUnhonoured(rparams, nameof(RenderMeshPrimitives));
            if (rparams.material == null) return;
            if (instanceCount < 0) return;
            if (instanceCount == 0)
            {
                if (!Compat.RenderingMeasured) return;
                instanceCount = 1;
            }
            int layer = EffectiveLayer(rparams);
            if (Compat.RenderingMeasured)
            {
                if (mesh.subMeshCount == 0 || mesh.vertexCount == 0) return;
                if ((uint)submeshIndex >= (uint)mesh.subMeshCount) submeshIndex = mesh.subMeshCount - 1;
            }
            var matrix = Compat.RenderingMeasured ? Matrix4x4.Translate(rparams.worldBounds.center) : Matrix4x4.identity;
            Render(rparams, mesh, submeshIndex, matrix, new DrawSetup { Instances = (uint)instanceCount },
                strictWorldBounds: true, layerOverride: layer);
        }

        /// <summary>Non-indexed primitives whose counts the GPU reads from
        /// <paramref name="commandBuffer"/>'s GraphicsBuffer.IndirectDrawArgs (16 bytes each):
        /// commands <paramref name="startCommand"/> to startCommand + commandCount − 1, one
        /// DrawProceduralIndirect each.</summary>
        public static void RenderPrimitivesIndirect(in RenderParams rparams, MeshTopology topology, GraphicsBuffer commandBuffer, int commandCount = 1, int startCommand = 0)
        {
            if (commandBuffer == null) throw new ArgumentNullException(nameof(commandBuffer));
            if (!Compat.RenderingMeasured && rparams.material == null) throw new ArgumentNullException("rparams.material");
            if (!CheckIndirectArgBuffer(nameof(RenderPrimitivesIndirect), commandBuffer, commandCount, startCommand, GraphicsBuffer.IndirectDrawArgs.size)) return;
            WarnUnhonoured(rparams, nameof(RenderPrimitivesIndirect));
            if (rparams.material == null) return;
            QueueCommands(rparams, ProceduralMeshes.Get(topology, ProceduralMeshes.IndirectVertices), Matrix4x4.identity,
                commandBuffer, commandCount, startCommand,
                new DrawSetup { Instances = 1, Args = commandBuffer.Handle, Indexed = false });
        }

        /// <summary>Instances of a mesh whose counts, first index and base vertex (into the whole
        /// mesh's indices, as Mesh.GetIndexStart and GetBaseVertex give them) the GPU reads from
        /// <paramref name="commandBuffer"/>'s GraphicsBuffer.IndirectDrawIndexedArgs (20 bytes
        /// each): one DrawMeshInstancedIndirect per command.</summary>
        public static void RenderMeshIndirect(in RenderParams rparams, Mesh mesh, GraphicsBuffer commandBuffer, int commandCount = 1, int startCommand = 0)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));
            if (commandBuffer == null) throw new ArgumentNullException(nameof(commandBuffer));
            if (!Compat.RenderingMeasured && rparams.material == null) throw new ArgumentNullException("rparams.material");
            if (!CheckIndirectArgBuffer(nameof(RenderMeshIndirect), commandBuffer, commandCount, startCommand, GraphicsBuffer.IndirectDrawIndexedArgs.size)) return;
            WarnUnhonoured(rparams, nameof(RenderMeshIndirect));
            if (rparams.material == null) return;
            var matrix = Compat.RenderingMeasured ? Matrix4x4.Translate(rparams.worldBounds.center) : Matrix4x4.identity;
            QueueCommands(rparams, mesh, matrix, commandBuffer, commandCount, startCommand,
                new DrawSetup { Instances = 1, Args = commandBuffer.Handle, Indexed = true });
        }

        /// <summary>Validates an indirect command buffer and range: matches the Unity 6000.0.71f1
        /// Editor (tests/projects/renderindirectwrapw), logging the exact Error and returning false
        /// on failure; unmeasured release families retain the earlier exceptions.</summary>
        static bool CheckIndirectArgBuffer(string method, GraphicsBuffer commandBuffer, int commandCount, int startCommand, int size, bool logMissingTargetWhenUnmeasured = false)
        {
            if ((commandBuffer.target & GraphicsBuffer.Target.IndirectArguments) == 0)
            {
                if (Compat.RenderingMeasured || logMissingTargetWhenUnmeasured)
                {
                    Debug.LogError($"{method}: GraphicsBuffer argument is missing IndirectArguments flag at creation time");
                    return false;
                }
                throw new ArgumentException($"Graphics.{method}: the command buffer must be created with GraphicsBuffer.Target.IndirectArguments.", nameof(commandBuffer));
            }
            if (!Compat.RenderingMeasured)
            {
                CheckCommandsLegacy(method, commandBuffer, commandCount, startCommand, size);
                return true;
            }
            if ((commandBuffer.stride & 3) != 0)
            {
                Debug.LogError($"{method}: GraphicsBuffer argument stride is not multiple of 4 bytes (stride={commandBuffer.stride})");
                return false;
            }
            long startBytes = (long)startCommand * size;
            long endBytes = startBytes + (long)commandCount * size;
            long totalBytes = (long)commandBuffer.count * commandBuffer.stride;
            if (startCommand < 0 || commandCount < 0 || endBytes > totalBytes)
            {
                uint reportedOffset = unchecked((uint)(startCommand * size));
                Debug.LogError($"{method}: GraphicsBuffer argument offset reads out of bound (offset=0x{reportedOffset:x})");
                return false;
            }
            return true;
        }

        /// <summary>Legacy unmeasured range checks: commands <paramref name="startCommand"/> to
        /// startCommand + commandCount − 1 of <paramref name="size"/> bytes each must lie in the
        /// command buffer.</summary>
        static void CheckCommandsLegacy(string method, GraphicsBuffer commandBuffer, int commandCount, int startCommand, int size)
        {
            if (commandCount < 0) throw new ArgumentOutOfRangeException(nameof(commandCount), $"Graphics.{method}: commandCount must not be negative.");
            if (startCommand < 0) throw new ArgumentOutOfRangeException(nameof(startCommand), $"Graphics.{method}: startCommand must not be negative.");
            long bytes = (long)commandBuffer.count * commandBuffer.stride;
            if (((long)startCommand + commandCount) * size > bytes)
                throw new ArgumentOutOfRangeException(nameof(commandCount),
                    $"Graphics.{method}: commands {startCommand} to {(long)startCommand + commandCount - 1} of {size} bytes each do not fit the command buffer's {bytes} bytes.");
        }

        static readonly int s_IndirectDrawArgs = Shader.PropertyToID("unity_IndirectDrawArgs");

        /// <summary>One draw of <paramref name="setup"/> per command, each with its arguments'
        /// offset and its command index; the property block is copied once for all of them (or
        /// reuses the buffer's cached map when <c>matProps</c> is empty).</summary>
        static void QueueCommands(in RenderParams rparams, Mesh mesh, Matrix4x4 objectToWorld, GraphicsBuffer commandBuffer, int commandCount, int startCommand, DrawSetup setup)
        {
            if (commandCount == 0) return;
            int layer = EffectiveLayer(rparams);
            int size = setup.Indexed ? GraphicsBuffer.IndirectDrawIndexedArgs.size : GraphicsBuffer.IndirectDrawArgs.size;
            Dictionary<int, object> values;
            if (rparams.matProps == null || rparams.matProps.isEmpty)
            {
                values = commandBuffer.IndirectArgsProperties;
                if (values == null)
                {
                    values = new Dictionary<int, object>(1);
                    values[s_IndirectDrawArgs] = commandBuffer;
                    commandBuffer.IndirectArgsProperties = values;
                }
            }
            else
            {
                values = InstanceProperties(rparams.matProps);
                values[s_IndirectDrawArgs] = commandBuffer;
            }
            for (int i = 0; i < commandCount; i++)
            {
                int command = startCommand + i;
                setup.Offset = checked((uint)((long)command * size));
                setup.Command = command;
                Render(rparams, mesh, 0, objectToWorld, setup, values, strictWorldBounds: true, layerOverride: layer);
            }
        }

        // ------------------------------------------------------------------ RenderPrimitivesIndexed, RenderPrimitivesIndexedIndirect

        const string k_Indexed = "UnityEngine.Graphics.RenderPrimitivesIndexed";

        /// <summary>Primitives whose SV_VertexID comes from 16- or 32-bit GPU indices.
        /// The indexed dispatch binds no vertex buffer for procedural shaders, so indices are
        /// not limited by the metadata mesh's vertex count.</summary>
        public static void RenderPrimitivesIndexed(in RenderParams rparams, MeshTopology topology, GraphicsBuffer indexBuffer, int indexCount, int startIndex = 0, int instanceCount = 1)
        {
            const string method = "Graphics.RenderPrimitivesIndexed";
            if (indexBuffer == null) throw new ArgumentNullException(nameof(indexBuffer));
            if (startIndex < 0) throw new ArgumentOutOfRangeException(nameof(startIndex), $"{method}: startIndex must not be negative.");
            int stride = indexBuffer.stride;
            if ((stride == 2 || stride == 4) && indexCount > 0 && (long)startIndex + indexCount > indexBuffer.count)
                throw new ArgumentOutOfRangeException(nameof(indexCount),
                    $"{method}: indices {startIndex} to {(long)startIndex + indexCount - 1} do not fit the index buffer's {indexBuffer.count} indices.");
            if (rparams.material == null) return;
            WarnUnhonoured(rparams, nameof(RenderPrimitivesIndexed));
            if (indexCount <= 0 || !ProceduralMeshes.TryResolveIndexedInstances(ref instanceCount)) return;
            if (!IndexedDraws.Supported(indexBuffer, topology, k_Indexed)) return;
            Render(rparams, IndexedDraws.StandIn(topology), 0, Matrix4x4.identity, IndexedDraws.Direct(indexBuffer, startIndex, indexCount, instanceCount));
        }

        /// <summary>Indexed GPU draws using IndirectDrawIndexedArgs and UnityIndirect.cginc.
        /// Each command reads both GPU buffers when the frame's camera executes the draw.</summary>
        public static void RenderPrimitivesIndexedIndirect(in RenderParams rparams, MeshTopology topology, GraphicsBuffer indexBuffer, GraphicsBuffer commandBuffer, int commandCount = 1, int startCommand = 0)
        {
            if (indexBuffer == null) throw new ArgumentNullException(nameof(indexBuffer));
            if (commandBuffer == null) throw new ArgumentNullException(nameof(commandBuffer));
            if (!CheckIndirectArgBuffer(nameof(RenderPrimitivesIndexedIndirect), commandBuffer, commandCount, startCommand, GraphicsBuffer.IndirectDrawIndexedArgs.size, logMissingTargetWhenUnmeasured: true)) return;
            if (rparams.material == null) return;
            WarnUnhonoured(rparams, nameof(RenderPrimitivesIndexedIndirect));
            if (commandCount == 0) return;
            if (!IndexedDraws.Supported(indexBuffer, topology, k_Indexed + "Indirect")) return;
            QueueCommands(rparams, IndexedDraws.StandIn(topology), Matrix4x4.identity, commandBuffer, commandCount, startCommand,
                IndexedDraws.Indirect(indexBuffer, commandBuffer.Handle, 0));
        }

        // ------------------------------------------------------------------ procedural

        /// <summary>Procedural primitives culled and sorted by <paramref name="bounds"/> ("The
        /// bounding volume surrounding the instances you intend to draw") as one entity
        /// (inferred from DrawMeshInstanced's "culls and sorts instanced Meshes as a group" and the replacements' "cull and sort ... as a single entity"; unmeasured); bounds equal to default(Bounds) are not set (see WithWorldBounds).</summary>
        public static void DrawProcedural(Material material, Bounds bounds, MeshTopology topology, int vertexCount, int instanceCount = 1, Camera camera = null,
            MaterialPropertyBlock properties = null, ShadowCastingMode castShadows = ShadowCastingMode.On, bool receiveShadows = true, int layer = 0)
        {
            if (material == null) throw new ArgumentNullException(nameof(material));
            if (vertexCount <= 0 || !ProceduralMeshes.TryResolveDirectInstances(instanceCount, out var setup)) return;
            int queued = Immediate.Queued.Count;
            Immediate.Queue(ProceduralMeshes.Get(topology, vertexCount), Matrix4x4.identity, material, layer, camera, 0, properties,
                setup, ImmediateLighting.Of(castShadows, receiveShadows));
            WithWorldBounds(queued, bounds);
        }

        // ------------------------------------------------------------------ DrawTexture

        static readonly int s_MainTexId = Shader.PropertyToID("_MainTex");
        static Mesh s_TextureQuad;
        static Vector3[] s_TextureQuadVerts;
        static Vector2[] s_TextureQuadUvs;
        static Color[] s_TextureQuadColors;
        static Material s_TextureMaterial;
        static bool s_WarnedBorders;
        const int MaxGuiMaterialRtPerScope = 64;
        const int MaxGuiMaterialRtScopes = 16;
        sealed class GuiMaterialRtScopePool
        {
            internal readonly List<RenderTexture> Rts = new List<RenderTexture>(8);
            internal int NextSlot;
            internal ulong LastUseStamp;
        }
        static readonly Dictionary<int, GuiMaterialRtScopePool> s_GuiMaterialRtPools = new Dictionary<int, GuiMaterialRtScopePool>();
        static ulong s_GuiMaterialRtStamp;

        internal static void ResetGuiMaterialRtPool(int scopeId)
        {
            if (s_GuiMaterialRtPools.TryGetValue(scopeId, out var pool))
            {
                pool.NextSlot = 0;
                pool.LastUseStamp = ++s_GuiMaterialRtStamp;
            }
        }

        static GuiMaterialRtScopePool GetOrCreateGuiMaterialRtPool(int scopeId)
        {
            if (!s_GuiMaterialRtPools.TryGetValue(scopeId, out var pool))
            {
                if (s_GuiMaterialRtPools.Count >= MaxGuiMaterialRtScopes)
                {
                    int oldestKey = 0;
                    ulong oldestStamp = ulong.MaxValue;
                    foreach (var kv in s_GuiMaterialRtPools)
                    {
                        if (kv.Value.LastUseStamp < oldestStamp)
                        {
                            oldestStamp = kv.Value.LastUseStamp;
                            oldestKey = kv.Key;
                        }
                    }
                    if (s_GuiMaterialRtPools.Remove(oldestKey, out var evicted))
                    {
                        for (int i = 0; i < evicted.Rts.Count; i++)
                        {
                            var oldRt = evicted.Rts[i];
                            if ((object)oldRt != null && !oldRt.m_Destroyed)
                                Object.DestroyImmediate(oldRt);
                        }
                    }
                }
                pool = new GuiMaterialRtScopePool();
                s_GuiMaterialRtPools[scopeId] = pool;
            }
            pool.LastUseStamp = ++s_GuiMaterialRtStamp;
            return pool;
        }

        internal static RenderTexture AcquireGuiMaterialRtForTest(int scopeId, int rtW, int rtH)
            => AcquireGuiMaterialRt(scopeId, rtW, rtH);

        internal static void ClearGuiMaterialRtPoolsForTest()
        {
            foreach (var pool in s_GuiMaterialRtPools.Values)
            {
                for (int i = 0; i < pool.Rts.Count; i++)
                {
                    var oldRt = pool.Rts[i];
                    if ((object)oldRt != null && !oldRt.m_Destroyed)
                        Object.DestroyImmediate(oldRt);
                }
            }
            s_GuiMaterialRtPools.Clear();
            s_GuiMaterialRtStamp = 0;
        }

        static RenderTexture AcquireGuiMaterialRt(int scopeId, int rtW, int rtH)
        {
            var pool = GetOrCreateGuiMaterialRtPool(scopeId);
            if (pool.NextSlot >= MaxGuiMaterialRtPerScope)
                return null;

            int slot = pool.NextSlot++;
            RenderTexture rt = slot < pool.Rts.Count ? pool.Rts[slot] : null;
            if ((object)rt == null || rt.m_Destroyed || rt.width != rtW || rt.height != rtH)
            {
                if ((object)rt != null && !rt.m_Destroyed)
                    Object.DestroyImmediate(rt);
                using (ObjectRegistry.AsAssets())
                {
                    rt = new RenderTexture(rtW, rtH, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default)
                    {
                        name = $"UnboundGuiMaterialRt_{scopeId}_{slot}",
                        hideFlags = HideFlags.HideAndDontSave,
                        filterMode = FilterMode.Bilinear,
                        wrapMode = TextureWrapMode.Clamp,
                    };
                }
                rt.Create();
                if (slot < pool.Rts.Count) pool.Rts[slot] = rt;
                else pool.Rts.Add(rt);
            }
            return rt;
        }

        /// <summary>Renders a custom-material <see cref="DrawTexture"/> call into a pooled
        /// offscreen <see cref="RenderTexture"/> on the GPU (zero CPU readback, zero per-frame
        /// allocation) so custom inspector shaders (SDF icon atlases, gradients, graphs) composite
        /// natively inside the Editor UI.</summary>
        static bool TryRenderMaterialTextureForGuiStream(
            Rect screenRect, Texture texture, Rect sourceRect,
            int leftBorder, int rightBorder, int topBorder, int bottomBorder,
            Color color, Material mat, int pass, out RenderTexture resultRt)
        {
            resultRt = null;
            if (!float.IsFinite(screenRect.width) || !float.IsFinite(screenRect.height)
                || screenRect.width <= 0.5f || screenRect.height <= 0.5f)
                return false;
            int scopeId = EditorGuiStream.ActiveScopeId;
            float scale = (screenRect.width <= 64f && screenRect.height <= 64f) ? 2f : 1f;
            int rtW = Math.Clamp((int)MathF.Ceiling(screenRect.width * scale), 4, 512);
            int rtH = Math.Clamp((int)MathF.Ceiling(screenRect.height * scale), 4, 512);

            RenderTexture rt = AcquireGuiMaterialRt(scopeId, rtW, rtH);
            if ((object)rt == null)
                return false;

            var prevRt = RenderTexture.active;
            RenderTexture.active = rt;
            GL.PushMatrix();
            GL.LoadPixelMatrix(0f, rtW, rtH, 0f);
            GL.Clear(clearDepth: false, clearColor: true, backgroundColor: Color.clear);
            try
            {
                DrawTextureImpl(new Rect(0f, 0f, rtW, rtH), texture, sourceRect,
                    leftBorder, rightBorder, topBorder, bottomBorder, color, mat, pass);
            }
            finally
            {
                GL.PopMatrix();
                RenderTexture.active = prevRt;
            }
            resultRt = rt;
            return true;
        }

        /// <summary>A textured quad over <paramref name="screenRect"/> in the current GL matrices
        /// (GL.LoadPixelMatrix's pixels): the texture's top at the rect's y (GUI's orientation,
        /// measured), <paramref name="sourceRect"/> its part, the color neutral at 0.5 (doubled).</summary>
        static void DrawTextureImpl(Rect screenRect, Texture texture, Rect sourceRect, int leftBorder, int rightBorder, int topBorder, int bottomBorder,
            Color color, Material mat, int pass)
        {
            if (texture == null) throw new ArgumentNullException(nameof(texture));
            if (EditorGuiStream.IsMeasuringLayoutPass && RenderTexture.active == null)
                return;
            if (EditorGuiStream.IsRecording && RenderTexture.active == null)
            {
                if (mat != null && Native.IsReady
                    && TryRenderMaterialTextureForGuiStream(screenRect, texture, sourceRect,
                        leftBorder, rightBorder, topBorder, bottomBorder, color, mat, pass, out var renderedRt))
                {
                    EditorGuiStream.RecordDrawTexture(screenRect, renderedRt, new Rect(0f, 0f, 1f, 1f), Color.white, channelMask: 6, mipLevel: 0f);
                    return;
                }
                var recTint = new Color(
                    Mathf.Clamp01(color.r * 2f),
                    Mathf.Clamp01(color.g * 2f),
                    Mathf.Clamp01(color.b * 2f),
                    Mathf.Clamp01(color.a * 2f));
                EditorGuiStream.RecordDrawTexture(screenRect, texture, sourceRect, recTint, channelMask: 6, mipLevel: 0f);
                return;
            }
            if ((leftBorder | rightBorder | topBorder | bottomBorder) != 0 && !s_WarnedBorders)
            {
                s_WarnedBorders = true;
                Debug.LogWarning("Unbound: Graphics.DrawTexture borders are not drawn yet; the whole rect is.");
            }
            if (s_TextureQuad == null)
            {
                s_TextureQuad = new Mesh { name = "Unbound DrawTexture" };
                s_TextureQuadVerts = new Vector3[4];
                s_TextureQuadUvs = new Vector2[4];
                s_TextureQuadColors = new Color[4];
                s_TextureQuad.vertices = s_TextureQuadVerts;
                s_TextureQuad.uv = s_TextureQuadUvs;
                s_TextureQuad.colors = s_TextureQuadColors;
                // Clockwise in GUI top-down pixel projection (v0=TL, v3=TR, v2=BR, v1=BL) so
                // shaders with default Cull Back (such as custom editor SDF icon shaders) render.
                s_TextureQuad.triangles = new[] { 0, 3, 2, 0, 2, 1 };
            }
            s_TextureQuadVerts[0] = new Vector3(screenRect.xMin, screenRect.yMin, 0f);
            s_TextureQuadVerts[1] = new Vector3(screenRect.xMin, screenRect.yMax, 0f);
            s_TextureQuadVerts[2] = new Vector3(screenRect.xMax, screenRect.yMax, 0f);
            s_TextureQuadVerts[3] = new Vector3(screenRect.xMax, screenRect.yMin, 0f);
            s_TextureQuad.vertices = s_TextureQuadVerts;
            s_TextureQuad.UpdateBounds();
            s_TextureQuadUvs[0] = new Vector2(sourceRect.xMin, sourceRect.yMax);
            s_TextureQuadUvs[1] = new Vector2(sourceRect.xMin, sourceRect.yMin);
            s_TextureQuadUvs[2] = new Vector2(sourceRect.xMax, sourceRect.yMin);
            s_TextureQuadUvs[3] = new Vector2(sourceRect.xMax, sourceRect.yMax);
            s_TextureQuad.uv = s_TextureQuadUvs;
            var tint = color * 2f;
            s_TextureQuadColors[0] = tint;
            s_TextureQuadColors[1] = tint;
            s_TextureQuadColors[2] = tint;
            s_TextureQuadColors[3] = tint;
            s_TextureQuad.colors = s_TextureQuadColors;
            var material = mat;
            if (material == null)
            {
                if (s_TextureMaterial == null) s_TextureMaterial = new Material(Shader.Find("UI/Default")) { hideFlags = HideFlags.HideAndDontSave };
                s_TextureMaterial.SetVector("_TextureSampleAdd", texture is Texture2D t2 && t2.format == TextureFormat.Alpha8 ? new Vector4(1f, 1f, 1f, 0f) : Vector4.zero);
                material = s_TextureMaterial;
            }
            var prevMainTex = mat != null ? mat.SlotTexture(s_MainTexId) : null;
            material.SetBlitSource(s_MainTexId, texture);
            try
            {
                if (pass < 0)
                {
                    int passCount = Math.Max(1, material.passCount);
                    for (int p = 0; p < passCount; p++)
                    {
                        if (material.SetPass(p))
                            DrawMeshNow(s_TextureQuad, Matrix4x4.identity);
                    }
                }
                else if (material.SetPass(pass))
                {
                    DrawMeshNow(s_TextureQuad, Matrix4x4.identity);
                }
            }
            finally
            {
                if (mat != null && prevMainTex != null && !ReferenceEquals(prevMainTex, texture))
                    mat.SetBlitSource(s_MainTexId, prevMainTex);
            }
        }

        /// <summary>What Graphics.DrawTexture and the GUI's textures draw (Unity's C# fills the
        /// arguments; packages call it directly). The GUI's border widths, colours and corner radii
        /// are not drawn: the plain rect is, with a warning.</summary>
        internal static void Internal_DrawTexture(ref Internal_DrawTextureArguments args)
        {
            if (args.borderWidths != Vector4.zero || args.cornerRadiuses != Vector4.zero)
                Unbound.Runtime.Stubs.Ignored("Graphics.Internal_DrawTexture border widths and corner radii", "draws the plain rect");
            DrawTextureImpl(args.screenRect, args.texture, args.sourceRect, args.leftBorder, args.rightBorder, args.topBorder, args.bottomBorder, args.color, args.mat, args.pass);
        }

        public static void DrawTexture(Rect screenRect, Texture texture, Rect sourceRect, int leftBorder, int rightBorder, int topBorder, int bottomBorder, Color color, Material mat, int pass) =>
            DrawTextureImpl(screenRect, texture, sourceRect, leftBorder, rightBorder, topBorder, bottomBorder, color, mat, pass);
        public static void DrawTexture(Rect screenRect, Texture texture, Rect sourceRect, int leftBorder, int rightBorder, int topBorder, int bottomBorder, Color color, Material mat) =>
            DrawTextureImpl(screenRect, texture, sourceRect, leftBorder, rightBorder, topBorder, bottomBorder, color, mat, -1);
        public static void DrawTexture(Rect screenRect, Texture texture, Rect sourceRect, int leftBorder, int rightBorder, int topBorder, int bottomBorder, Color color) =>
            DrawTextureImpl(screenRect, texture, sourceRect, leftBorder, rightBorder, topBorder, bottomBorder, color, null, -1);
        public static void DrawTexture(Rect screenRect, Texture texture, Rect sourceRect, int leftBorder, int rightBorder, int topBorder, int bottomBorder, Material mat, int pass) =>
            DrawTextureImpl(screenRect, texture, sourceRect, leftBorder, rightBorder, topBorder, bottomBorder, new Color(0.5f, 0.5f, 0.5f, 0.5f), mat, pass);
        public static void DrawTexture(Rect screenRect, Texture texture, Rect sourceRect, int leftBorder, int rightBorder, int topBorder, int bottomBorder, Material mat) =>
            DrawTextureImpl(screenRect, texture, sourceRect, leftBorder, rightBorder, topBorder, bottomBorder, new Color(0.5f, 0.5f, 0.5f, 0.5f), mat, -1);
        public static void DrawTexture(Rect screenRect, Texture texture, Rect sourceRect, int leftBorder, int rightBorder, int topBorder, int bottomBorder) =>
            DrawTextureImpl(screenRect, texture, sourceRect, leftBorder, rightBorder, topBorder, bottomBorder, new Color(0.5f, 0.5f, 0.5f, 0.5f), null, -1);
        public static void DrawTexture(Rect screenRect, Texture texture, int leftBorder, int rightBorder, int topBorder, int bottomBorder, Material mat, int pass) =>
            DrawTextureImpl(screenRect, texture, new Rect(0, 0, 1, 1), leftBorder, rightBorder, topBorder, bottomBorder, new Color(0.5f, 0.5f, 0.5f, 0.5f), mat, pass);
        public static void DrawTexture(Rect screenRect, Texture texture, int leftBorder, int rightBorder, int topBorder, int bottomBorder, Material mat) =>
            DrawTextureImpl(screenRect, texture, new Rect(0, 0, 1, 1), leftBorder, rightBorder, topBorder, bottomBorder, new Color(0.5f, 0.5f, 0.5f, 0.5f), mat, -1);
        public static void DrawTexture(Rect screenRect, Texture texture, int leftBorder, int rightBorder, int topBorder, int bottomBorder) =>
            DrawTextureImpl(screenRect, texture, new Rect(0, 0, 1, 1), leftBorder, rightBorder, topBorder, bottomBorder, new Color(0.5f, 0.5f, 0.5f, 0.5f), null, -1);
        public static void DrawTexture(Rect screenRect, Texture texture, Material mat, int pass) =>
            DrawTextureImpl(screenRect, texture, new Rect(0, 0, 1, 1), 0, 0, 0, 0, new Color(0.5f, 0.5f, 0.5f, 0.5f), mat, pass);
        public static void DrawTexture(Rect screenRect, Texture texture, Material mat) =>
            DrawTextureImpl(screenRect, texture, new Rect(0, 0, 1, 1), 0, 0, 0, 0, new Color(0.5f, 0.5f, 0.5f, 0.5f), mat, -1);
        public static void DrawTexture(Rect screenRect, Texture texture) =>
            DrawTextureImpl(screenRect, texture, new Rect(0, 0, 1, 1), 0, 0, 0, 0, new Color(0.5f, 0.5f, 0.5f, 0.5f), null, -1);
    }
}

namespace UnityEngine
{
    /// <summary>The arguments of Graphics.Internal_DrawTexture, as Unity declares them.</summary>
    [UnityEngine.Bindings.VisibleToOtherModules("UnityEngine.IMGUIModule")]
    internal partial struct Internal_DrawTextureArguments
    {
        public Rect screenRect;
        public Rect sourceRect;
        public int leftBorder;
        public int rightBorder;
        public int topBorder;
        public int bottomBorder;
        public Color leftBorderColor;
        public Color rightBorderColor;
        public Color topBorderColor;
        public Color bottomBorderColor;
        public Color color;
        public Vector4 borderWidths;
        public Vector4 cornerRadiuses;
        public bool smoothCorners;
        public int pass;
        public Texture texture;
        public Material mat;
    }
}
