using Unbound.Runtime;

namespace UnityEngine.Rendering
{
    /// <summary>
    /// Bitmask of built-in shader defines for a shader compiler target (Unity 6000.0, measured in
    /// tests/projects/hdrreadbacksrp).
    /// </summary>
    public partial struct PlatformKeywordSet
    {
        internal ulong m_Bits;

        const int k_SizeInBits = 64;

        // Matches Unity 6000.0 PlatformKeywordSet.ComputeKeywordMask: 32-bit int shift cast to ulong
        // (verified on Unity 6000.0.71f1 in tests/projects/hdrreadbacksrp for defines 31 and 32).
        static ulong ComputeKeywordMask(BuiltinShaderDefine define) => (ulong)(1 << ((int)define % k_SizeInBits));

        [Unbound.ImplementedIn(Compat.HdrReadbackSrpFamily)]
        public bool IsEnabled(BuiltinShaderDefine define)
        {
            if (!Compat.HdrReadbackSrpMeasured) { Stubs.NotImplemented("UnityEngine.Rendering.PlatformKeywordSet.IsEnabled"); return default; }
            return (m_Bits & ComputeKeywordMask(define)) != 0UL;
        }

        [Unbound.ImplementedIn(Compat.HdrReadbackSrpFamily)]
        public void Enable(BuiltinShaderDefine define)
        {
            if (!Compat.HdrReadbackSrpMeasured) { Stubs.NotImplemented("UnityEngine.Rendering.PlatformKeywordSet.Enable"); return; }
            m_Bits |= ComputeKeywordMask(define);
        }

        [Unbound.ImplementedIn(Compat.HdrReadbackSrpFamily)]
        public void Disable(BuiltinShaderDefine define)
        {
            if (!Compat.HdrReadbackSrpMeasured) { Stubs.NotImplemented("UnityEngine.Rendering.PlatformKeywordSet.Disable"); return; }
            m_Bits &= ~ComputeKeywordMask(define);
        }
    }
}
