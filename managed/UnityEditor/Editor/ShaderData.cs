using System;
using Unbound.Runtime;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Assertions;
using UnityEngine.Rendering;

namespace UnityEditor.Rendering
{
    public enum ShaderType
    {
        Vertex = 1,
        Fragment = 2,
        Geometry = 3,
        Hull = 4,
        Domain = 5,
        RayTracing = 6,
        [Obsolete("Please use ShaderType.RayTracing instead. ShaderType.Surface was added incorrectly, and is not supposed to be part of this enumeration. (UnityUpgradable) -> ShaderType.RayTracing", false)]
        Surface = 6,
        Count = 7,
    }

    [Flags]
    public enum ShaderRequirements : long
    {
        None = 0L,
        BaseShaders = 1L,
        Interpolators10 = 2L,
        Interpolators32 = 4L,
        MRT4 = 8L,
        MRT8 = 16L,
        Derivatives = 32L,
        SampleLOD = 64L,
        FragCoord = 128L,
        FragClipDepth = 256L,
        Interpolators15Integers = 512L,
        Texture2DArray = 1024L,
        Instancing = 2048L,
        Geometry = 4096L,
        CubeArray = 8192L,
        Compute = 16384L,
        RandomWrite = 32768L,
        TessellationCompute = 65536L,
        TessellationShaders = 131072L,
        SparseTexelResident = 262144L,
        FramebufferFetch = 524288L,
        MSAATextureSamples = 1048576L,
        SetRTArrayIndexFromAnyShader = 2097152L,
    }

    /// <summary>
    /// Per-variant shader compiler metadata passed to <c>IPreprocessShaders</c> /
    /// <c>IPreprocessComputeShaders</c> (Unity 6000.0, measured in tests/projects/hdrreadbacksrp).
    /// </summary>
    public partial struct ShaderCompilerData
    {
        public ShaderKeywordSet shaderKeywordSet;
        public PlatformKeywordSet platformKeywordSet;
        internal ShaderRequirements m_ShaderRequirements;
        internal GraphicsTier m_GraphicsTier;
        internal ShaderCompilerPlatform m_ShaderCompilerPlatform;
        internal BuildTarget m_BuildTarget;

        public ShaderRequirements shaderRequirements
        {
            [Unbound.ImplementedIn(Compat.HdrReadbackSrpFamily)]
            get
            {
                if (!Compat.HdrReadbackSrpMeasured) { Stubs.NotImplemented("UnityEditor.Rendering.ShaderCompilerData.shaderRequirements"); return default; }
                return m_ShaderRequirements;
            }
        }

        public GraphicsTier graphicsTier
        {
            [Unbound.ImplementedIn(Compat.HdrReadbackSrpFamily)]
            get
            {
                if (!Compat.HdrReadbackSrpMeasured) { Stubs.NotImplemented("UnityEditor.Rendering.ShaderCompilerData.graphicsTier"); return default; }
                return m_GraphicsTier;
            }
        }

        public ShaderCompilerPlatform shaderCompilerPlatform
        {
            [Unbound.ImplementedIn(Compat.HdrReadbackSrpFamily)]
            get
            {
                if (!Compat.HdrReadbackSrpMeasured) { Stubs.NotImplemented("UnityEditor.Rendering.ShaderCompilerData.shaderCompilerPlatform"); return default; }
                return m_ShaderCompilerPlatform;
            }
        }

        public BuildTarget buildTarget
        {
            [Unbound.ImplementedIn(Compat.HdrReadbackSrpFamily)]
            get
            {
                if (!Compat.HdrReadbackSrpMeasured) { Stubs.NotImplemented("UnityEditor.Rendering.ShaderCompilerData.buildTarget"); return default; }
                return m_BuildTarget;
            }
        }
    }

    /// <summary>
    /// Shader snippet metadata passed to <c>IPreprocessShaders</c> (Unity 6000.0, measured in
    /// tests/projects/hdrreadbacksrp).
    /// </summary>
    public partial struct ShaderSnippetData
    {
        internal ShaderType m_ShaderType;
        internal PassType m_PassType;
        internal string m_PassName;
        internal PassIdentifier m_Pass;

        public ShaderType shaderType
        {
            [Unbound.ImplementedIn(Compat.HdrReadbackSrpFamily)]
            get
            {
                if (!Compat.HdrReadbackSrpMeasured) { Stubs.NotImplemented("UnityEditor.Rendering.ShaderSnippetData.shaderType"); return default; }
                return m_ShaderType;
            }
        }

        public PassType passType
        {
            [Unbound.ImplementedIn(Compat.HdrReadbackSrpFamily)]
            get
            {
                if (!Compat.HdrReadbackSrpMeasured) { Stubs.NotImplemented("UnityEditor.Rendering.ShaderSnippetData.passType"); return default; }
                return m_PassType;
            }
        }

        public string passName
        {
            [Unbound.ImplementedIn(Compat.HdrReadbackSrpFamily)]
            get
            {
                if (!Compat.HdrReadbackSrpMeasured) { Stubs.NotImplemented("UnityEditor.Rendering.ShaderSnippetData.passName"); return default; }
                return m_PassName;
            }
        }

        public PassIdentifier pass
        {
            [Unbound.ImplementedIn(Compat.HdrReadbackSrpFamily)]
            get
            {
                if (!Compat.HdrReadbackSrpMeasured) { Stubs.NotImplemented("UnityEditor.Rendering.ShaderSnippetData.pass"); return default; }
                return m_Pass;
            }
        }
    }
}

namespace UnityEditor
{
    [Serializable]
    public partial struct ShaderInfo
    {
        [SerializeField] internal string m_Name;
        [SerializeField] internal bool m_Supported;
        [SerializeField] internal bool m_HasErrors;
        [SerializeField] internal bool m_HasWarnings;

        public string name => m_Name;
        public bool supported => m_Supported;
        public bool hasErrors => m_HasErrors;
        public bool hasWarnings => m_HasWarnings;
    }

    /// <summary>
    /// Editor shader metadata wrapper exposing subshaders, passes, tags, LOD, stages, and source code
    /// (Unity 6000.0 <c>ShaderData</c>, measured in tests/projects/graphicsrest).
    /// </summary>
    public partial class ShaderData
    {
        public partial class Subshader
        {
            internal enum Type
            {
                Runtime = 0,
                Serialized = 1,
            }

            internal ShaderData m_Data;
            internal int m_SubshaderIndex;
            readonly Func<Shader, int, ShaderTagId, ShaderTagId> m_FindTagValue;

            internal Subshader(ShaderData data, int subshaderIndex, Type type = Type.Runtime)
            {
                m_Data = data;
                m_SubshaderIndex = subshaderIndex;
                m_FindTagValue = type == Type.Serialized ? s_SerializedFindTagValue : s_RuntimeFindTagValue;
            }

            internal Shader SourceShader => m_Data.SourceShader;

            public int PassCount => ShaderUtil.GetShaderTotalPassCount(m_Data.SourceShader, m_SubshaderIndex);

            public int LevelOfDetail => ShaderUtil.GetSubshaderLOD(m_Data.SourceShader, m_SubshaderIndex);

            static readonly Func<Shader, int, ShaderTagId, ShaderTagId> s_SerializedFindTagValue = (sourceShader, subshaderIndex, tag) =>
                new ShaderTagId { id = ShaderUtil.FindSerializedSubShaderTagValue(sourceShader, subshaderIndex, tag.id) };

            static readonly Func<Shader, int, ShaderTagId, ShaderTagId> s_RuntimeFindTagValue = (sourceShader, subshaderIndex, tag) =>
            {
                if (subshaderIndex < 0 || subshaderIndex >= sourceShader.subshaderCount)
                {
                    Debug.LogErrorFormat("Subshader index is incorrect: {0}, shader {1} has {2} subshaders.", subshaderIndex, sourceShader, sourceShader.subshaderCount);
                    return ShaderTagId.none;
                }
                return sourceShader.FindSubshaderTagValue(subshaderIndex, tag);
            };

            public ShaderTagId FindTagValue(ShaderTagId tag) => m_FindTagValue(SourceShader, m_SubshaderIndex, tag);

            public Pass GetPass(int passIndex)
            {
                if (passIndex < 0 || passIndex >= PassCount)
                {
                    Debug.LogErrorFormat("Pass index is incorrect: {0}, shader {1} has {2} passes.", passIndex, SourceShader, PassCount);
                    return null;
                }
                return new Pass(this, passIndex);
            }
        }

        public partial class Pass
        {
            readonly Subshader m_Subshader;
            readonly int m_PassIndex;

            internal static GraphicsTier kNoGraphicsTier = (GraphicsTier)(-1);

            internal Pass(Subshader subshader, int passIndex)
            {
                m_Subshader = subshader;
                m_PassIndex = passIndex;
            }

            internal Shader SourceShader => m_Subshader.m_Data.SourceShader;
            internal int SubshaderIndex => m_Subshader.m_SubshaderIndex;

            public string SourceCode => ShaderUtil.GetShaderPassSourceCode(SourceShader, SubshaderIndex, m_PassIndex);
            public string Name => ShaderUtil.GetShaderPassName(SourceShader, SubshaderIndex, m_PassIndex);
            public bool IsGrabPass => ShaderUtil.IsGrabPass(SourceShader, SubshaderIndex, m_PassIndex);

            public ShaderTagId FindTagValue(ShaderTagId tagName)
            {
                int id = ShaderUtil.FindPassTagValue(SourceShader, m_Subshader.m_SubshaderIndex, m_PassIndex, tagName.id);
                return new ShaderTagId { id = id };
            }

            public bool HasShaderStage(ShaderType shaderType) =>
                ShaderUtil.PassHasShaderStage(SourceShader, SubshaderIndex, m_PassIndex, shaderType);
        }

        public int ActiveSubshaderIndex => ShaderUtil.GetShaderActiveSubshaderIndex(SourceShader);
        public int SubshaderCount => ShaderUtil.GetShaderSubshaderCount(SourceShader);
        public int SerializedSubshaderCount => ShaderUtil.GetShaderSerializedSubshaderCount(SourceShader);

        public Shader SourceShader { get; private set; }

        public Subshader ActiveSubshader
        {
            get
            {
                var index = ActiveSubshaderIndex;
                if (index < 0 || index >= SubshaderCount) return null;
                return new Subshader(this, index);
            }
        }

        internal ShaderData(Shader sourceShader)
        {
            Assert.IsNotNull(sourceShader);
            SourceShader = sourceShader;
        }

        public Subshader GetSubshader(int index)
        {
            if (index < 0 || index >= SubshaderCount)
            {
                Debug.LogErrorFormat("Subshader index is incorrect: {0}, shader {1} has {2} subshaders.", index, SourceShader, SubshaderCount);
                return null;
            }
            return new Subshader(this, index);
        }

        public Subshader GetSerializedSubshader(int index)
        {
            if (index < 0 || index >= SerializedSubshaderCount)
            {
                Debug.LogErrorFormat("Serialized Subshader index is incorrect: {0}, shader {1} has {2} serialized subshaders.", index, SourceShader, SerializedSubshaderCount);
                return null;
            }
            return new Subshader(this, index, Subshader.Type.Serialized);
        }
    }
}
