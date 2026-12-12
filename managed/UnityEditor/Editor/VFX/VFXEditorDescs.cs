using System;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.VFX;
using Object = UnityEngine.Object;

// What the Visual Effect Graph package's compiler hands the engine: the descriptions of a
// compiled graph (expressions, values, systems, tasks, buffers, events, shader sources), as the
// Unity 6000.0 reference assemblies declare them.
namespace UnityEditor.VFX
{
    /// <summary>A named index: a buffer, value or parameter a system or task uses.</summary>
    internal partial struct VFXMapping
    {
        public string name;
        public int index;

        public VFXMapping(string name, int index)
        {
            this.name = name;
            this.index = index;
        }
    }

    /// <summary>A temporary buffer a task uses: which past frame of it, and whether per camera.</summary>
    internal partial struct VFXMappingTemporary
    {
        public VFXMapping mapping;
        public uint pastFrameIndex;
        public bool perCameraBuffer;

        public VFXMappingTemporary(VFXMapping mapping, uint pastFrameIndex, bool perCameraBuffer)
        {
            this.mapping = mapping;
            this.pastFrameIndex = pastFrameIndex;
            this.perCameraBuffer = perCameraBuffer;
        }
    }

    /// <summary>Where an element lives in a buffer: its bucket, the structure's size and its offset.</summary>
    internal partial struct VFXLayoutOffset
    {
        public uint bucket;
        public uint structure;
        public uint element;
    }

    /// <summary>A named element of a buffer's layout.</summary>
    internal partial struct VFXLayoutElementDesc
    {
        public string name;
        public VFXValueType type;
        public VFXLayoutOffset offset;
    }

    internal partial struct VFXGPUBufferDesc
    {
        public VFXLayoutElementDesc[] layout;
        public uint capacity;
        public GraphicsBuffer.Target target;
        public uint size;
        public uint stride;
        public ComputeBufferMode mode;
    }

    internal partial struct VFXTemporaryGPUBufferDesc
    {
        public VFXGPUBufferDesc desc;
        public uint frameCount;
    }

    internal partial struct VFXCPUBufferDesc
    {
        public VFXLayoutElementDesc[] layout;
        public uint capacity;
        public uint stride;
        public VFXCPUBufferData initialData;
    }

    /// <summary>The initial contents of a CPU buffer: 32-bit words in the order pushed.</summary>
    internal sealed partial class VFXCPUBufferData : IDisposable
    {
        internal readonly System.Collections.Generic.List<uint> m_Words = new System.Collections.Generic.List<uint>();

        public VFXCPUBufferData() { }

        /// <summary>Releases the words pushed (a graph taken from the compiler has its own copy).</summary>
        public void Dispose() => m_Words.Clear();

        public void PushUInt(uint v) => m_Words.Add(v);

        public void PushInt(int v) => m_Words.Add(unchecked((uint)v));

        public void PushFloat(float v) => m_Words.Add(BitConverter.SingleToUInt32Bits(v));

        public void PushBool(bool v) => m_Words.Add(v ? 1u : 0u);
    }

    internal partial struct VFXInstanceSplitDesc
    {
        public uint[] values;
    }

    /// <summary>A task of a system: one stage (a spawner block, an init, update or output pass)
    /// with what it reads. Its processor is the shader source it compiles to, or an object.</summary>
    internal partial struct VFXEditorTaskDesc
    {
        public VFXTaskType type;
        public VFXMapping[] buffers;
        public VFXMappingTemporary[] temporaryBuffers;
        public VFXMapping[] values;
        public VFXMapping[] parameters;
        Object processor;
        public uint instanceSplitIndex;
        int m_ShaderSourceIndex;
        public Object model;
        public bool usesMaterialVariant;

        /// <summary>The task's processor when it is an object (a spawner's callbacks); setting
        /// it clears the shader source.</summary>
        public Object externalProcessor
        {
            get => m_ShaderSourceIndex < 0 ? processor : null;
            set
            {
                m_ShaderSourceIndex = -1;
                processor = value;
            }
        }

        /// <summary>The task's processor as an index into the compiled shader sources; setting
        /// it clears the object.</summary>
        public int shaderSourceIndex
        {
            get => processor == null ? m_ShaderSourceIndex : -1;
            set
            {
                processor = null;
                m_ShaderSourceIndex = value;
            }
        }
    }

    internal partial struct VFXEditorSystemDesc
    {
        public VFXSystemType type;
        public VFXSystemFlag flags;
        public uint capacity;
        public uint layer;
        public string name;
        public VFXMapping[] buffers;
        public VFXMapping[] values;
        public VFXEditorTaskDesc[] tasks;
        public VFXInstanceSplitDesc[] instanceSplitDescs;
    }

    internal partial struct VFXEventDesc
    {
        public string name;
        public uint[] startSystems;
        public uint[] stopSystems;
        public uint[] initSystems;
    }

    internal partial struct VFXExposedMapping
    {
        public VFXMapping mapping;
        public VFXSpace space;
    }

    /// <summary>An expression: its operation and four words (parents, a type, a component...).</summary>
    internal partial struct VFXExpressionDesc
    {
        public VFXExpressionOperation op;
        public int[] data;
    }

    internal abstract partial class VFXExpressionValueContainerDesc
    {
        public uint expressionIndex;

        protected VFXExpressionValueContainerDesc() { }
    }

    internal partial class VFXExpressionValueContainerDesc<T> : VFXExpressionValueContainerDesc
    {
        public T value;

        public VFXExpressionValueContainerDesc() { }
    }

    internal partial class VFXExpressionObjectValueContainerDesc<T> : VFXExpressionValueContainerDesc
    {
        public int instanceID;

        public VFXExpressionObjectValueContainerDesc() { }
    }

    internal partial struct VFXExpressionSheet
    {
        public VFXExpressionDesc[] expressions;
        public VFXExpressionDesc[] expressionsPerSpawnEventAttribute;
        public VFXExpressionValueContainerDesc[] values;
        public VFXExposedMapping[] exposed;
    }

    internal partial struct VFXRendererSettings
    {
        public MotionVectorGenerationMode motionVectorGenerationMode;
        public ShadowCastingMode shadowCastingMode;
        public RayTracingAccelerationStructure.RayTracingModeMask rayTracingMode;
        public bool receiveShadows;
        public ReflectionProbeUsage reflectionProbeUsage;
        public LightProbeUsage lightProbeUsage;
    }

    internal partial struct VFXShaderSourceDesc
    {
        public bool compute;
        public string name;
        public string source;
    }

    /// <summary>What a graph shows in the template window (kept in its .meta).</summary>
    internal partial struct VFXTemplate
    {
        public string name;
        public string category;
        public string description;
        public Texture2D icon;
        public Texture2D thumbnail;
    }

    internal static class VfxDescConverters
    {
        internal static Unbound.Runtime.Vfx.VFXRendererSettings ToRuntime(in VFXRendererSettings s) => new Unbound.Runtime.Vfx.VFXRendererSettings
        {
            motionVectorGenerationMode = s.motionVectorGenerationMode,
            shadowCastingMode = s.shadowCastingMode,
            rayTracingMode = s.rayTracingMode,
            receiveShadows = s.receiveShadows,
            reflectionProbeUsage = s.reflectionProbeUsage,
            lightProbeUsage = s.lightProbeUsage,
        };

        internal static VFXRendererSettings ToEditor(in Unbound.Runtime.Vfx.VFXRendererSettings s) => new VFXRendererSettings
        {
            motionVectorGenerationMode = s.motionVectorGenerationMode,
            shadowCastingMode = s.shadowCastingMode,
            rayTracingMode = s.rayTracingMode,
            receiveShadows = s.receiveShadows,
            reflectionProbeUsage = s.reflectionProbeUsage,
            lightProbeUsage = s.lightProbeUsage,
        };

        internal static Unbound.Runtime.Vfx.VFXMapping[] ToRuntime(VFXMapping[] src)
        {
            if (src == null) return null;
            var dst = new Unbound.Runtime.Vfx.VFXMapping[src.Length];
            for (int i = 0; i < src.Length; i++) dst[i] = new Unbound.Runtime.Vfx.VFXMapping(src[i].name, src[i].index);
            return dst;
        }

        internal static Unbound.Runtime.Vfx.VFXMappingTemporary[] ToRuntime(VFXMappingTemporary[] src)
        {
            if (src == null) return null;
            var dst = new Unbound.Runtime.Vfx.VFXMappingTemporary[src.Length];
            for (int i = 0; i < src.Length; i++)
                dst[i] = new Unbound.Runtime.Vfx.VFXMappingTemporary(
                    new Unbound.Runtime.Vfx.VFXMapping(src[i].mapping.name, src[i].mapping.index),
                    src[i].pastFrameIndex, src[i].perCameraBuffer);
            return dst;
        }

        internal static Unbound.Runtime.Vfx.VFXLayoutElementDesc[] ToRuntime(VFXLayoutElementDesc[] src)
        {
            if (src == null) return null;
            var dst = new Unbound.Runtime.Vfx.VFXLayoutElementDesc[src.Length];
            for (int i = 0; i < src.Length; i++)
                dst[i] = new Unbound.Runtime.Vfx.VFXLayoutElementDesc
                {
                    name = src[i].name,
                    type = src[i].type,
                    offset = new Unbound.Runtime.Vfx.VFXLayoutOffset
                    {
                        bucket = src[i].offset.bucket,
                        structure = src[i].offset.structure,
                        element = src[i].offset.element,
                    },
                };
            return dst;
        }

        internal static Unbound.Runtime.Vfx.VFXGPUBufferDesc ToRuntime(in VFXGPUBufferDesc src) => new Unbound.Runtime.Vfx.VFXGPUBufferDesc
        {
            layout = ToRuntime(src.layout),
            capacity = src.capacity,
            target = src.target,
            size = src.size,
            stride = src.stride,
            mode = src.mode,
        };

        internal static Unbound.Runtime.Vfx.VFXGPUBufferDesc[] ToRuntime(VFXGPUBufferDesc[] src)
        {
            if (src == null) return null;
            var dst = new Unbound.Runtime.Vfx.VFXGPUBufferDesc[src.Length];
            for (int i = 0; i < src.Length; i++) dst[i] = ToRuntime(in src[i]);
            return dst;
        }

        internal static Unbound.Runtime.Vfx.VFXTemporaryGPUBufferDesc[] ToRuntime(VFXTemporaryGPUBufferDesc[] src)
        {
            if (src == null) return null;
            var dst = new Unbound.Runtime.Vfx.VFXTemporaryGPUBufferDesc[src.Length];
            for (int i = 0; i < src.Length; i++)
                dst[i] = new Unbound.Runtime.Vfx.VFXTemporaryGPUBufferDesc { desc = ToRuntime(in src[i].desc), frameCount = src[i].frameCount };
            return dst;
        }

        internal static Unbound.Runtime.Vfx.VFXCPUBufferDesc[] ToRuntime(VFXCPUBufferDesc[] src)
        {
            if (src == null) return null;
            var dst = new Unbound.Runtime.Vfx.VFXCPUBufferDesc[src.Length];
            for (int i = 0; i < src.Length; i++)
            {
                Unbound.Runtime.Vfx.VFXCPUBufferData init = null;
                if (src[i].initialData != null)
                {
                    init = new Unbound.Runtime.Vfx.VFXCPUBufferData();
                    init.m_Words.AddRange(src[i].initialData.m_Words);
                }
                dst[i] = new Unbound.Runtime.Vfx.VFXCPUBufferDesc
                {
                    layout = ToRuntime(src[i].layout),
                    capacity = src[i].capacity,
                    stride = src[i].stride,
                    initialData = init,
                };
            }
            return dst;
        }

        internal static Unbound.Runtime.Vfx.VFXInstanceSplitDesc[] ToRuntime(VFXInstanceSplitDesc[] src)
        {
            if (src == null) return null;
            var dst = new Unbound.Runtime.Vfx.VFXInstanceSplitDesc[src.Length];
            for (int i = 0; i < src.Length; i++) dst[i] = new Unbound.Runtime.Vfx.VFXInstanceSplitDesc { values = src[i].values };
            return dst;
        }

        internal static Unbound.Runtime.Vfx.VFXEditorTaskDesc ToRuntime(in VFXEditorTaskDesc src)
        {
            var t = new Unbound.Runtime.Vfx.VFXEditorTaskDesc
            {
                type = src.type,
                buffers = ToRuntime(src.buffers),
                temporaryBuffers = ToRuntime(src.temporaryBuffers),
                values = ToRuntime(src.values),
                parameters = ToRuntime(src.parameters),
                instanceSplitIndex = src.instanceSplitIndex,
                model = src.model,
                usesMaterialVariant = src.usesMaterialVariant,
            };
            if (src.externalProcessor != null) t.externalProcessor = src.externalProcessor;
            else t.shaderSourceIndex = src.shaderSourceIndex;
            return t;
        }

        internal static Unbound.Runtime.Vfx.VFXEditorTaskDesc[] ToRuntime(VFXEditorTaskDesc[] src)
        {
            if (src == null) return null;
            var dst = new Unbound.Runtime.Vfx.VFXEditorTaskDesc[src.Length];
            for (int i = 0; i < src.Length; i++) dst[i] = ToRuntime(in src[i]);
            return dst;
        }

        internal static Unbound.Runtime.Vfx.VFXEditorSystemDesc[] ToRuntime(VFXEditorSystemDesc[] src)
        {
            if (src == null) return null;
            var dst = new Unbound.Runtime.Vfx.VFXEditorSystemDesc[src.Length];
            for (int i = 0; i < src.Length; i++)
                dst[i] = new Unbound.Runtime.Vfx.VFXEditorSystemDesc
                {
                    type = src[i].type,
                    flags = src[i].flags,
                    capacity = src[i].capacity,
                    layer = src[i].layer,
                    name = src[i].name,
                    buffers = ToRuntime(src[i].buffers),
                    values = ToRuntime(src[i].values),
                    tasks = ToRuntime(src[i].tasks),
                    instanceSplitDescs = ToRuntime(src[i].instanceSplitDescs),
                };
            return dst;
        }

        internal static Unbound.Runtime.Vfx.VFXEventDesc[] ToRuntime(VFXEventDesc[] src)
        {
            if (src == null) return null;
            var dst = new Unbound.Runtime.Vfx.VFXEventDesc[src.Length];
            for (int i = 0; i < src.Length; i++)
                dst[i] = new Unbound.Runtime.Vfx.VFXEventDesc
                {
                    name = src[i].name,
                    startSystems = src[i].startSystems,
                    stopSystems = src[i].stopSystems,
                    initSystems = src[i].initSystems,
                };
            return dst;
        }

        internal static Unbound.Runtime.Vfx.VFXExpressionDesc[] ToRuntime(VFXExpressionDesc[] src)
        {
            if (src == null) return null;
            var dst = new Unbound.Runtime.Vfx.VFXExpressionDesc[src.Length];
            for (int i = 0; i < src.Length; i++) dst[i] = new Unbound.Runtime.Vfx.VFXExpressionDesc { op = src[i].op, data = src[i].data };
            return dst;
        }

        internal static Unbound.Runtime.Vfx.VFXExposedMapping[] ToRuntime(VFXExposedMapping[] src)
        {
            if (src == null) return null;
            var dst = new Unbound.Runtime.Vfx.VFXExposedMapping[src.Length];
            for (int i = 0; i < src.Length; i++)
                dst[i] = new Unbound.Runtime.Vfx.VFXExposedMapping
                {
                    mapping = new Unbound.Runtime.Vfx.VFXMapping(src[i].mapping.name, src[i].mapping.index),
                    space = src[i].space,
                };
            return dst;
        }

        internal static Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc[] ToRuntimeValues(VFXExpressionValueContainerDesc[] src, bool copyCurves = false)
        {
            if (src == null) return null;
            var dst = new System.Collections.Generic.List<Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc>(src.Length);
            for (int i = 0; i < src.Length; i++)
            {
                var entry = src[i];
                if (entry == null)
                {
                    if (copyCurves) throw new NullReferenceException();
                    continue;
                }
                switch (entry)
                {
                    case VFXExpressionValueContainerDesc<int> v:
                        dst.Add(new Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<int> { expressionIndex = v.expressionIndex, value = v.value });
                        break;
                    case VFXExpressionValueContainerDesc<uint> v:
                        dst.Add(new Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<uint> { expressionIndex = v.expressionIndex, value = v.value });
                        break;
                    case VFXExpressionValueContainerDesc<float> v:
                        dst.Add(new Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<float> { expressionIndex = v.expressionIndex, value = v.value });
                        break;
                    case VFXExpressionValueContainerDesc<Vector2> v:
                        dst.Add(new Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<Vector2> { expressionIndex = v.expressionIndex, value = v.value });
                        break;
                    case VFXExpressionValueContainerDesc<Vector3> v:
                        dst.Add(new Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<Vector3> { expressionIndex = v.expressionIndex, value = v.value });
                        break;
                    case VFXExpressionValueContainerDesc<Vector4> v:
                        dst.Add(new Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<Vector4> { expressionIndex = v.expressionIndex, value = v.value });
                        break;
                    case VFXExpressionValueContainerDesc<Matrix4x4> v:
                        dst.Add(new Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<Matrix4x4> { expressionIndex = v.expressionIndex, value = v.value });
                        break;
                    case VFXExpressionValueContainerDesc<bool> v:
                        dst.Add(new Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<bool> { expressionIndex = v.expressionIndex, value = v.value });
                        break;
                    case VFXExpressionValueContainerDesc<AnimationCurve> v:
                        dst.Add(new Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<AnimationCurve> { expressionIndex = v.expressionIndex, value = copyCurves ? VisualEffect.Copy(v.value) : v.value });
                        break;
                    case VFXExpressionValueContainerDesc<Gradient> v:
                        dst.Add(new Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<Gradient> { expressionIndex = v.expressionIndex, value = copyCurves ? VisualEffect.Copy(v.value) : v.value });
                        break;
                    case VFXExpressionValueContainerDesc<Texture> v:
                        if (copyCurves) dst.Add(new Unbound.Runtime.Vfx.VFXExpressionObjectValueContainerDesc<Texture> { expressionIndex = v.expressionIndex, instanceID = v.value != null ? v.value.GetInstanceID() : 0 });
                        else dst.Add(new Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<Texture> { expressionIndex = v.expressionIndex, value = v.value });
                        break;
                    case VFXExpressionValueContainerDesc<Mesh> v:
                        if (copyCurves) dst.Add(new Unbound.Runtime.Vfx.VFXExpressionObjectValueContainerDesc<Mesh> { expressionIndex = v.expressionIndex, instanceID = v.value != null ? v.value.GetInstanceID() : 0 });
                        else dst.Add(new Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<Mesh> { expressionIndex = v.expressionIndex, value = v.value });
                        break;
                    case VFXExpressionValueContainerDesc<SkinnedMeshRenderer> v:
                        if (copyCurves) throw new InvalidOperationException("Unknown VFXExpressionValueContainerDesc type : " + entry.GetType());
                        dst.Add(new Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<SkinnedMeshRenderer> { expressionIndex = v.expressionIndex, value = v.value });
                        break;
                    case VFXExpressionObjectValueContainerDesc<Texture> v:
                        dst.Add(new Unbound.Runtime.Vfx.VFXExpressionObjectValueContainerDesc<Texture> { expressionIndex = v.expressionIndex, instanceID = v.instanceID });
                        break;
                    case VFXExpressionObjectValueContainerDesc<Mesh> v:
                        dst.Add(new Unbound.Runtime.Vfx.VFXExpressionObjectValueContainerDesc<Mesh> { expressionIndex = v.expressionIndex, instanceID = v.instanceID });
                        break;
                    case VFXExpressionObjectValueContainerDesc<SkinnedMeshRenderer> v:
                        dst.Add(new Unbound.Runtime.Vfx.VFXExpressionObjectValueContainerDesc<SkinnedMeshRenderer> { expressionIndex = v.expressionIndex, instanceID = v.instanceID });
                        break;
                    case VFXExpressionValueContainerDesc<GraphicsBuffer> v:
                        if (!copyCurves) dst.Add(new Unbound.Runtime.Vfx.VFXExpressionValueContainerDesc<GraphicsBuffer> { expressionIndex = v.expressionIndex, value = v.value });
                        break;
                    default:
                        throw new InvalidOperationException("Unknown VFXExpressionValueContainerDesc type : " + entry.GetType());
                }
            }
            return dst.ToArray();
        }

        internal static Unbound.Runtime.Vfx.VFXExpressionSheet ToRuntime(in VFXExpressionSheet src) => new Unbound.Runtime.Vfx.VFXExpressionSheet
        {
            expressions = ToRuntime(src.expressions),
            expressionsPerSpawnEventAttribute = ToRuntime(src.expressionsPerSpawnEventAttribute),
            values = ToRuntimeValues(src.values),
            exposed = ToRuntime(src.exposed),
        };
    }
}
