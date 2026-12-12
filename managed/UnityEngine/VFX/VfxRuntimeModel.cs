using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.VFX;
using Object = UnityEngine.Object;

namespace Unbound.Runtime.Vfx
{
    /// <summary>A named index: a buffer, value or parameter a system or task uses.</summary>
    internal struct VFXMapping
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
    internal struct VFXMappingTemporary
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
    internal struct VFXLayoutOffset
    {
        public uint bucket;
        public uint structure;
        public uint element;
    }

    /// <summary>A named element of a buffer's layout.</summary>
    internal struct VFXLayoutElementDesc
    {
        public string name;
        public VFXValueType type;
        public VFXLayoutOffset offset;
    }

    internal struct VFXGPUBufferDesc
    {
        public VFXLayoutElementDesc[] layout;
        public uint capacity;
        public GraphicsBuffer.Target target;
        public uint size;
        public uint stride;
        public ComputeBufferMode mode;
    }

    internal struct VFXTemporaryGPUBufferDesc
    {
        public VFXGPUBufferDesc desc;
        public uint frameCount;
    }

    internal struct VFXCPUBufferDesc
    {
        public VFXLayoutElementDesc[] layout;
        public uint capacity;
        public uint stride;
        public VFXCPUBufferData initialData;
    }

    /// <summary>The initial contents of a CPU buffer: 32-bit words in the order pushed.</summary>
    internal sealed class VFXCPUBufferData : IDisposable
    {
        internal readonly List<uint> m_Words = new List<uint>();

        public VFXCPUBufferData() { }

        public void Dispose() => m_Words.Clear();

        public void PushUInt(uint v) => m_Words.Add(v);
        public void PushInt(int v) => m_Words.Add(unchecked((uint)v));
        public void PushFloat(float v) => m_Words.Add(BitConverter.SingleToUInt32Bits(v));
        public void PushBool(bool v) => m_Words.Add(v ? 1u : 0u);
    }

    internal struct VFXInstanceSplitDesc
    {
        public uint[] values;
    }

    /// <summary>Runtime task description of a compiled VFX system.</summary>
    internal struct VFXEditorTaskDesc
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

        public Object externalProcessor
        {
            get => m_ShaderSourceIndex < 0 ? processor : null;
            set
            {
                m_ShaderSourceIndex = -1;
                processor = value;
            }
        }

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

    internal struct VFXEditorSystemDesc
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

    internal struct VFXEventDesc
    {
        public string name;
        public uint[] startSystems;
        public uint[] stopSystems;
        public uint[] initSystems;
    }

    internal struct VFXExposedMapping
    {
        public VFXMapping mapping;
        public VFXSpace space;
    }

    internal struct VFXExpressionDesc
    {
        public VFXExpressionOperation op;
        public int[] data;
    }

    internal abstract class VFXExpressionValueContainerDesc
    {
        public uint expressionIndex;

        protected VFXExpressionValueContainerDesc() { }
    }

    internal class VFXExpressionValueContainerDesc<T> : VFXExpressionValueContainerDesc
    {
        public T value;

        public VFXExpressionValueContainerDesc() { }
    }

    internal class VFXExpressionObjectValueContainerDesc<T> : VFXExpressionValueContainerDesc
    {
        public int instanceID;

        public VFXExpressionObjectValueContainerDesc() { }
    }

    internal struct VFXExpressionSheet
    {
        public VFXExpressionDesc[] expressions;
        public VFXExpressionDesc[] expressionsPerSpawnEventAttribute;
        public VFXExpressionValueContainerDesc[] values;
        public VFXExposedMapping[] exposed;
    }

    internal struct VFXRendererSettings
    {
        public MotionVectorGenerationMode motionVectorGenerationMode;
        public ShadowCastingMode shadowCastingMode;
        public RayTracingAccelerationStructure.RayTracingModeMask rayTracingMode;
        public bool receiveShadows;
        public ReflectionProbeUsage reflectionProbeUsage;
        public LightProbeUsage lightProbeUsage;
    }

    internal struct VFXShaderSourceDesc
    {
        public bool compute;
        public string name;
        public string source;
    }

    /// <summary>
    /// Expression metadata and compiled-graph validation shared by runtime VFX evaluation and
    /// <c>UnityEditor.VFX.VFXExpressionHelper</c>.
    /// </summary>
    internal static class VFXExpressionHelper
    {
        const VFXValueType TypeInData = (VFXValueType)(-1);
        const int TypeDataIndex = 3;
        const uint NoLayer = uint.MaxValue;
        const int ExtractComponentIndex = 2, ExtractParentSize = 3;
        const int MaxComponents = 4;

        readonly struct Operation
        {
            internal readonly VFXValueType Type;
            internal readonly int Parents;

            internal Operation(VFXValueType type, int parents)
            {
                Type = type;
                Parents = parents;
            }
        }

        static readonly Operation[] s_Operations = BuildOperations();

        static Operation[] BuildOperations()
        {
            var table = new Operation[(int)VFXExpressionOperation.SpawnerStateLoopCount + 1];
            void Set(VFXExpressionOperation op, VFXValueType type, int parents) => table[(int)op] = new Operation(type, parents);

            Set(VFXExpressionOperation.None, VFXValueType.None, 0);
            Set(VFXExpressionOperation.Value, TypeInData, 0);
            Set(VFXExpressionOperation.Combine2f, VFXValueType.Float2, 2);
            Set(VFXExpressionOperation.Combine3f, VFXValueType.Float3, 3);
            Set(VFXExpressionOperation.Combine4f, VFXValueType.Float4, 4);
            Set(VFXExpressionOperation.ExtractComponent, VFXValueType.Float, 1);
            Set(VFXExpressionOperation.DeltaTime, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.TotalTime, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.SystemSeed, VFXValueType.Uint32, 0);
            Set(VFXExpressionOperation.LocalToWorld, VFXValueType.Matrix4x4, 0);
            Set(VFXExpressionOperation.WorldToLocal, VFXValueType.Matrix4x4, 0);
            Set(VFXExpressionOperation.FrameIndex, VFXValueType.Uint32, 0);
            Set(VFXExpressionOperation.PlayRate, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.UnscaledDeltaTime, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.ManagerMaxDeltaTime, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.ManagerFixedTimeStep, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.GameDeltaTime, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.GameUnscaledDeltaTime, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.GameSmoothDeltaTime, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.GameTotalTime, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.GameUnscaledTotalTime, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.GameTotalTimeSinceSceneLoad, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.GameTimeScale, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.Sin, TypeInData, 1);
            Set(VFXExpressionOperation.Cos, TypeInData, 1);
            Set(VFXExpressionOperation.Tan, TypeInData, 1);
            Set(VFXExpressionOperation.ASin, TypeInData, 1);
            Set(VFXExpressionOperation.ACos, TypeInData, 1);
            Set(VFXExpressionOperation.ATan, TypeInData, 1);
            Set(VFXExpressionOperation.Abs, TypeInData, 1);
            Set(VFXExpressionOperation.Sign, TypeInData, 1);
            Set(VFXExpressionOperation.Saturate, TypeInData, 1);
            Set(VFXExpressionOperation.Ceil, TypeInData, 1);
            Set(VFXExpressionOperation.Round, TypeInData, 1);
            Set(VFXExpressionOperation.Frac, TypeInData, 1);
            Set(VFXExpressionOperation.Floor, TypeInData, 1);
            Set(VFXExpressionOperation.Log2, TypeInData, 1);
            Set(VFXExpressionOperation.Mul, TypeInData, 2);
            Set(VFXExpressionOperation.Divide, TypeInData, 2);
            Set(VFXExpressionOperation.Add, TypeInData, 2);
            Set(VFXExpressionOperation.Subtract, TypeInData, 2);
            Set(VFXExpressionOperation.Min, TypeInData, 2);
            Set(VFXExpressionOperation.Max, TypeInData, 2);
            Set(VFXExpressionOperation.Pow, TypeInData, 2);
            Set(VFXExpressionOperation.ATan2, TypeInData, 2);
            Set(VFXExpressionOperation.TRSToMatrix, VFXValueType.Matrix4x4, 3);
            Set(VFXExpressionOperation.InverseMatrix, VFXValueType.Matrix4x4, 1);
            Set(VFXExpressionOperation.InverseTRSMatrix, VFXValueType.Matrix4x4, 1);
            Set(VFXExpressionOperation.TransposeMatrix, VFXValueType.Matrix4x4, 1);
            Set(VFXExpressionOperation.ExtractPositionFromMatrix, VFXValueType.Float3, 1);
            Set(VFXExpressionOperation.ExtractAnglesFromMatrix, VFXValueType.Float3, 1);
            Set(VFXExpressionOperation.ExtractScaleFromMatrix, VFXValueType.Float3, 1);
            Set(VFXExpressionOperation.TransformMatrix, VFXValueType.Matrix4x4, 2);
            Set(VFXExpressionOperation.TransformPos, VFXValueType.Float3, 2);
            Set(VFXExpressionOperation.TransformVec, VFXValueType.Float3, 2);
            Set(VFXExpressionOperation.TransformDir, VFXValueType.Float3, 2);
            Set(VFXExpressionOperation.TransformVector4, VFXValueType.Float4, 2);
            Set(VFXExpressionOperation.RowToMatrix, VFXValueType.Matrix4x4, 4);
            Set(VFXExpressionOperation.ColumnToMatrix, VFXValueType.Matrix4x4, 4);
            Set(VFXExpressionOperation.AxisToMatrix, VFXValueType.Matrix4x4, 4);
            Set(VFXExpressionOperation.MatrixToRow, VFXValueType.Float4, 2);
            Set(VFXExpressionOperation.MatrixToColumn, VFXValueType.Float4, 2);
            Set(VFXExpressionOperation.MatrixToAxis, VFXValueType.Float3, 2);
            Set(VFXExpressionOperation.SampleCurve, VFXValueType.Float, 2);
            Set(VFXExpressionOperation.SampleGradient, VFXValueType.Float4, 2);
            Set(VFXExpressionOperation.SampleMeshVertexFloat, VFXValueType.Float, 3);
            Set(VFXExpressionOperation.SampleMeshVertexFloat2, VFXValueType.Float2, 3);
            Set(VFXExpressionOperation.SampleMeshVertexFloat3, VFXValueType.Float3, 3);
            Set(VFXExpressionOperation.SampleMeshVertexFloat4, VFXValueType.Float4, 3);
            Set(VFXExpressionOperation.SampleMeshVertexColor, VFXValueType.Float4, 3);
            Set(VFXExpressionOperation.SampleMeshIndex, VFXValueType.Uint32, 3);
            Set(VFXExpressionOperation.VertexBufferFromMesh, VFXValueType.Buffer, 2);
            Set(VFXExpressionOperation.VertexBufferFromSkinnedMeshRenderer, VFXValueType.Buffer, 2);
            Set(VFXExpressionOperation.IndexBufferFromMesh, VFXValueType.Buffer, 1);
            Set(VFXExpressionOperation.MeshFromSkinnedMeshRenderer, VFXValueType.Mesh, 1);
            Set(VFXExpressionOperation.RootBoneTransformFromSkinnedMeshRenderer, VFXValueType.Matrix4x4, 1);
            Set(VFXExpressionOperation.BakeCurve, VFXValueType.Float4, 1);
            Set(VFXExpressionOperation.BakeGradient, VFXValueType.Float3, 1);
            Set(VFXExpressionOperation.BitwiseLeftShift, VFXValueType.Uint32, 2);
            Set(VFXExpressionOperation.BitwiseRightShift, VFXValueType.Uint32, 2);
            Set(VFXExpressionOperation.BitwiseOr, VFXValueType.Uint32, 2);
            Set(VFXExpressionOperation.BitwiseAnd, VFXValueType.Uint32, 2);
            Set(VFXExpressionOperation.BitwiseXor, VFXValueType.Uint32, 2);
            Set(VFXExpressionOperation.BitwiseComplement, VFXValueType.Uint32, 1);
            Set(VFXExpressionOperation.CastUintToFloat, VFXValueType.Float, 1);
            Set(VFXExpressionOperation.CastIntToFloat, VFXValueType.Float, 1);
            Set(VFXExpressionOperation.CastFloatToUint, VFXValueType.Uint32, 1);
            Set(VFXExpressionOperation.CastIntToUint, VFXValueType.Uint32, 1);
            Set(VFXExpressionOperation.CastFloatToInt, VFXValueType.Int32, 1);
            Set(VFXExpressionOperation.CastUintToInt, VFXValueType.Int32, 1);
            Set(VFXExpressionOperation.CastIntToBool, VFXValueType.Boolean, 1);
            Set(VFXExpressionOperation.CastUintToBool, VFXValueType.Boolean, 1);
            Set(VFXExpressionOperation.CastFloatToBool, VFXValueType.Boolean, 1);
            Set(VFXExpressionOperation.CastBoolToInt, VFXValueType.Int32, 1);
            Set(VFXExpressionOperation.CastBoolToUint, VFXValueType.Uint32, 1);
            Set(VFXExpressionOperation.CastBoolToFloat, VFXValueType.Float, 1);
            Set(VFXExpressionOperation.RGBtoHSV, VFXValueType.Float3, 1);
            Set(VFXExpressionOperation.HSVtoRGB, VFXValueType.Float3, 1);
            Set(VFXExpressionOperation.Condition, VFXValueType.Boolean, 2);
            Set(VFXExpressionOperation.Branch, TypeInData, 2);
            Set(VFXExpressionOperation.GenerateRandom, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.GenerateFixedRandom, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.ExtractMatrixFromMainCamera, VFXValueType.Matrix4x4, 0);
            Set(VFXExpressionOperation.ExtractFOVFromMainCamera, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.ExtractNearPlaneFromMainCamera, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.ExtractFarPlaneFromMainCamera, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.ExtractAspectRatioFromMainCamera, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.ExtractPixelDimensionsFromMainCamera, VFXValueType.Float2, 0);
            Set(VFXExpressionOperation.ExtractScaledPixelDimensionsFromMainCamera, VFXValueType.Float2, 0);
            Set(VFXExpressionOperation.ExtractLensShiftFromMainCamera, VFXValueType.Float2, 0);
            Set(VFXExpressionOperation.GetBufferFromMainCamera, VFXValueType.CameraBuffer, 0);
            Set(VFXExpressionOperation.IsMainCameraOrthographic, VFXValueType.Boolean, 0);
            Set(VFXExpressionOperation.GetOrthographicSizeFromMainCamera, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.LogicalAnd, VFXValueType.Boolean, 2);
            Set(VFXExpressionOperation.LogicalOr, VFXValueType.Boolean, 2);
            Set(VFXExpressionOperation.LogicalNot, VFXValueType.Boolean, 1);
            Set(VFXExpressionOperation.ValueNoise1D, VFXValueType.Float2, 3);
            Set(VFXExpressionOperation.ValueNoise2D, VFXValueType.Float3, 3);
            Set(VFXExpressionOperation.ValueNoise3D, VFXValueType.Float4, 3);
            Set(VFXExpressionOperation.ValueCurlNoise2D, VFXValueType.Float2, 3);
            Set(VFXExpressionOperation.ValueCurlNoise3D, VFXValueType.Float3, 3);
            Set(VFXExpressionOperation.PerlinNoise1D, VFXValueType.Float2, 3);
            Set(VFXExpressionOperation.PerlinNoise2D, VFXValueType.Float3, 3);
            Set(VFXExpressionOperation.PerlinNoise3D, VFXValueType.Float4, 3);
            Set(VFXExpressionOperation.PerlinCurlNoise2D, VFXValueType.Float2, 3);
            Set(VFXExpressionOperation.PerlinCurlNoise3D, VFXValueType.Float3, 3);
            Set(VFXExpressionOperation.CellularNoise1D, VFXValueType.Float2, 3);
            Set(VFXExpressionOperation.CellularNoise2D, VFXValueType.Float3, 3);
            Set(VFXExpressionOperation.CellularNoise3D, VFXValueType.Float4, 3);
            Set(VFXExpressionOperation.CellularCurlNoise2D, VFXValueType.Float2, 3);
            Set(VFXExpressionOperation.CellularCurlNoise3D, VFXValueType.Float3, 3);
            Set(VFXExpressionOperation.VoroNoise2D, VFXValueType.Float, 2);
            Set(VFXExpressionOperation.MeshVertexCount, VFXValueType.Uint32, 1);
            Set(VFXExpressionOperation.MeshChannelOffset, VFXValueType.Uint32, 2);
            Set(VFXExpressionOperation.MeshChannelInfos, VFXValueType.Uint32, 2);
            Set(VFXExpressionOperation.MeshVertexStride, VFXValueType.Uint32, 2);
            Set(VFXExpressionOperation.MeshIndexCount, VFXValueType.Uint32, 1);
            Set(VFXExpressionOperation.MeshIndexFormat, VFXValueType.Uint32, 1);
            Set(VFXExpressionOperation.BufferStride, VFXValueType.Uint32, 1);
            Set(VFXExpressionOperation.BufferCount, VFXValueType.Uint32, 1);
            Set(VFXExpressionOperation.TextureWidth, VFXValueType.Uint32, 1);
            Set(VFXExpressionOperation.TextureHeight, VFXValueType.Uint32, 1);
            Set(VFXExpressionOperation.TextureDepth, VFXValueType.Uint32, 1);
            Set(VFXExpressionOperation.TextureFormat, VFXValueType.Uint32, 1);
            Set(VFXExpressionOperation.ReadEventAttribute, TypeInData, 0);
            Set(VFXExpressionOperation.SpawnerStateNewLoop, VFXValueType.Boolean, 0);
            Set(VFXExpressionOperation.SpawnerStateLoopState, VFXValueType.Uint32, 0);
            Set(VFXExpressionOperation.SpawnerStateSpawnCount, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.SpawnerStateDeltaTime, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.SpawnerStateTotalTime, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.SpawnerStateDelayBeforeLoop, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.SpawnerStateLoopDuration, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.SpawnerStateDelayAfterLoop, VFXValueType.Float, 0);
            Set(VFXExpressionOperation.SpawnerStateLoopIndex, VFXValueType.Int32, 0);
            Set(VFXExpressionOperation.SpawnerStateLoopCount, VFXValueType.Int32, 0);
            return table;
        }

        public static VFXValueType GetTypeOfOperation(VFXExpressionOperation op, int data0, int data1, int data2, int data3)
        {
            if ((uint)op >= (uint)s_Operations.Length) return VFXValueType.None;
            var type = s_Operations[(int)op].Type;
            return type == TypeInData ? (VFXValueType)data3 : type;
        }

        internal static VFXValueType TypeOf(VFXExpressionOperation op, int[] data) =>
            GetTypeOfOperation(op, 0, 0, 0, data != null && data.Length > TypeDataIndex ? data[TypeDataIndex] : 0);

        internal static int ParentCount(VFXExpressionOperation op) =>
            (uint)op < (uint)s_Operations.Length ? s_Operations[(int)op].Parents : -1;

        public static int GetSizeOfType(VFXValueType type)
        {
            switch (type)
            {
                case VFXValueType.Float2: return 2;
                case VFXValueType.Float3: return 3;
                case VFXValueType.Float4: return 4;
                case VFXValueType.Matrix4x4: return 16;
                case VFXValueType.Buffer: return 4;
                case VFXValueType.None:
                case VFXValueType.Spline:
                    Debug.LogError("Invalid value type: " + (int)type);
                    return -1;
                default:
                    if ((uint)type > (uint)VFXValueType.SkinnedMeshRenderer)
                    {
                        Debug.LogError("Invalid value type: " + (int)type);
                        return -1;
                    }
                    return 1;
            }
        }

        public static TextureDimension GetTextureDimension(VFXValueType type)
        {
            switch (type)
            {
                case VFXValueType.Texture2D: return TextureDimension.Tex2D;
                case VFXValueType.Texture2DArray: return TextureDimension.Tex2DArray;
                case VFXValueType.Texture3D: return TextureDimension.Tex3D;
                case VFXValueType.TextureCube: return TextureDimension.Cube;
                case VFXValueType.TextureCubeArray: return TextureDimension.CubeArray;
                default: return TextureDimension.Unknown;
            }
        }

        internal static VisualEffectCompiledData CompiledData(VFXExpressionSheet sheet, VFXEditorSystemDesc[] systemDesc, VFXEventDesc[] eventDesc,
            VFXGPUBufferDesc[] gpuBufferDesc, VFXCPUBufferDesc[] cpuBufferDesc, VFXTemporaryGPUBufferDesc[] temporaryBufferDesc,
            ShadowCastingMode shadowCastingMode, MotionVectorGenerationMode motionVectorGenerationMode, VFXInstancingDisabledReason instancingDisabledReason,
            uint version)
        {
            systemDesc ??= Array.Empty<VFXEditorSystemDesc>();
            var expressions = sheet.expressions ?? Array.Empty<VFXExpressionDesc>();
            var perEvent = sheet.expressionsPerSpawnEventAttribute ?? Array.Empty<VFXExpressionDesc>();

            uint layer = 0;
            foreach (var system in systemDesc)
            {
                if (system.layer == NoLayer) continue;
                if (system.layer < layer) throw new ArgumentException("System in wrong order: " + system.name);
                layer = system.layer;
            }
            int total = expressions.Length + perEvent.Length;
            foreach (var expression in expressions)
                if (!ValidExpression(expression, expressions, perEvent, total)) throw new ArgumentException("Invalid expression sheet");
            foreach (var expression in perEvent)
                if (!ValidExpression(expression, expressions, perEvent, total)) throw new ArgumentException("Invalid expression sheet");

            return new VisualEffectCompiledData
            {
                Expressions = expressions,
                ExpressionsPerSpawnEventAttribute = perEvent,
                Values = sheet.values ?? Array.Empty<VFXExpressionValueContainerDesc>(),
                Exposed = sheet.exposed ?? Array.Empty<VFXExposedMapping>(),
                Systems = systemDesc,
                Events = eventDesc ?? Array.Empty<VFXEventDesc>(),
                GpuBuffers = gpuBufferDesc ?? Array.Empty<VFXGPUBufferDesc>(),
                CpuBuffers = cpuBufferDesc ?? Array.Empty<VFXCPUBufferDesc>(),
                CpuInitialWords = InitialWords(cpuBufferDesc),
                TemporaryBuffers = temporaryBufferDesc ?? Array.Empty<VFXTemporaryGPUBufferDesc>(),
                ShadowCastingMode = shadowCastingMode,
                MotionVectorGenerationMode = motionVectorGenerationMode,
                InstancingDisabledReason = instancingDisabledReason,
                CompiledVersion = version,
            };
        }

        static uint[][] InitialWords(VFXCPUBufferDesc[] buffers)
        {
            if (buffers == null) return Array.Empty<uint[]>();
            var words = new uint[buffers.Length][];
            for (int i = 0; i < buffers.Length; i++) words[i] = buffers[i].initialData?.m_Words.ToArray() ?? Array.Empty<uint>();
            return words;
        }

        static bool ValidExpression(VFXExpressionDesc expression, VFXExpressionDesc[] expressions, VFXExpressionDesc[] perEvent, int total)
        {
            var op = expression.op;
            var data = expression.data ?? Array.Empty<int>();
            uint Word(int i) => i < data.Length ? unchecked((uint)data[i]) : uint.MaxValue;
            int parents = ParentCount(op);
            if (parents < 0)
            {
                Debug.LogError($"Invalid VFX expression opcode: {(uint)op}");
                return false;
            }
            if (op != VFXExpressionOperation.None)
            {
                var type = TypeOf(op, data);
                if (type == VFXValueType.None || type > VFXValueType.SkinnedMeshRenderer)
                {
                    Debug.LogError($"Invalid VFX expression return type: {(uint)type} for expression {(uint)op}");
                    return false;
                }
            }
            for (int i = 0; i < parents; i++)
            {
                if (Word(i) >= (uint)total)
                {
                    Debug.LogError($"Invalid VFX expression parent index: {Word(i)} for expression {(uint)op}");
                    return false;
                }
            }
            if (op == VFXExpressionOperation.ExtractComponent)
            {
                if (Word(ExtractComponentIndex) < Word(ExtractParentSize) && Word(ExtractParentSize) <= MaxComponents) return true;
                Debug.LogError("Invalid VFX expression extract operands");
                return false;
            }
            if (op == VFXExpressionOperation.SampleCurve || op == VFXExpressionOperation.SampleGradient)
            {
                int index = data[0];
                var sampled = index < expressions.Length
                    ? TypeOf(expressions[index].op, expressions[index].data)
                    : TypeOf(perEvent[index - expressions.Length].op, perEvent[index - expressions.Length].data);
                bool curve = op == VFXExpressionOperation.SampleCurve;
                if (sampled != (curve ? VFXValueType.Curve : VFXValueType.ColorGradient))
                {
                    Debug.LogError($"Invalid VFX parent for sample {(curve ? "Curve" : "Gradient")} : {(uint)sampled}");
                    return false;
                }
            }
            return true;
        }
    }
}
