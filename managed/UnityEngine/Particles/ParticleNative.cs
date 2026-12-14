using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using UnityEngine;

namespace Unbound.Runtime
{
    /// <summary>Packed <see cref="Keyframe"/> mirroring <c>NativeKeyframe</c> in <c>crates/unbound-world/src/particles.rs</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeParticleKeyframe
    {
        internal float Time;
        internal float Value;
        internal float InTangent;
        internal float OutTangent;
        internal float InWeight;
        internal float OutWeight;
        internal int WeightedMode;
    }

    /// <summary>Packed <see cref="ParticleSystem.ModuleCurve"/> mirroring <c>NativeCurve</c> in <c>crates/unbound-world/src/particles.rs</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeParticleCurve
    {
        internal float Scalar;
        internal float MinScalar;
        internal uint MaxOffset;
        internal uint MaxCount;
        internal uint MinOffset;
        internal uint MinCount;
        internal byte Mode;
        internal byte MaxPreWrap;
        internal byte MaxPostWrap;
        internal byte MinPreWrap;
        internal byte MinPostWrap;
        internal byte Pad0;
        internal byte Pad1;
        internal byte Pad2;
    }

    /// <summary>Per-step parameters mirroring <c>NativeStepConfig</c> in <c>crates/unbound-world/src/particles.rs</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeParticleStepConfig
    {
        internal uint Flags;
        internal float Dt;
        internal float Nt;
        internal int MaxParticles;
        internal uint CurveBase;
        internal byte SimSpace;
        internal byte ForceSpace;
        internal byte VelocitySpace;
        internal byte RingMode;
        internal float RingLoopStart;
        internal float RingLoopEnd;
        internal Vector3 Gravity;
        internal Vector3 Center;
        internal Vector3 EmitterVelocity;
        internal Quaternion WorldToSim;
        internal Quaternion EmitterRotation;
        internal Quaternion LimitToModule;
        internal Quaternion LimitFromModule;
        internal float LimitDampen;
        internal Vector3 NoiseOffset;
        internal float NoiseScroll;
        internal float NoiseFrequency;
        internal int NoiseQuality;
        internal int NoiseOctaveCount;
        internal float NoiseOctaveScale;
        internal float NoiseOctaveMultiplier;
        internal Vector2 SizeBySpeedRange;
        internal Vector2 RotBySpeedRange;
    }

    /// <summary>Per-system simulation batch job mirroring <c>NativeParticleStepBatchJob</c> in
    /// <c>crates/unbound-world/src/particles.rs</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct NativeParticleStepBatchJob
    {
        internal ParticleSystem.Particle* Particles;
        internal byte* Marks;
        internal Vector3* SlotPoints;
        internal UnityEngine.Random.State* ForceRandom;
        internal float* PreStepAges;
        internal uint Count;
        internal uint CfgIndex;
    }

    /// <summary>Parallel simulation batch request mirroring <c>NativeParticleStepBatchRequest</c> in
    /// <c>crates/unbound-world/src/particles.rs</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct NativeParticleStepBatchRequest
    {
        internal uint StructSize;
        internal uint JobSize;
        internal NativeParticleStepBatchJob* Jobs;
        internal uint JobCount;
        internal uint CfgCount;
        internal NativeParticleStepConfig* Cfgs;
        internal NativeParticleCurve* Curves;
        internal uint CurveCount;
        internal uint KeyCount;
        internal NativeParticleKeyframe* Keys;
        internal uint* OutResults;
    }

    /// <summary>Native particle simulation C function table (<c>crates/unbound-world/src/particles.rs</c>).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct ParticleApi
    {
        internal const uint CurrentVersion = 3;

        internal uint Version;
        internal uint ParticleSize;
        internal uint StepConfigSize;
        internal uint CurveSize;
        internal uint KeyframeSize;
        internal delegate* unmanaged[Cdecl]<float, float, float, float, float, int, int, float, float, float*, void> NoiseField;
        internal delegate* unmanaged[Cdecl]<ParticleSystem.Particle*, uint, NativeParticleStepConfig*, NativeParticleCurve*, uint, NativeParticleKeyframe*, uint, UnityEngine.Random.State*, byte*, Vector3*, float*, uint> StepParticles;
        internal delegate* unmanaged[Cdecl]<void*> MeshApi;
        internal delegate* unmanaged[Cdecl]<NativeParticleStepBatchRequest*, uint> StepParticlesBatch;
    }

    /// <summary>
    /// Managed bridge to native particle noise and simulation kernels in <c>crates/unbound-world</c>.
    /// Falls back transparently to the managed implementation when no native table is installed.
    /// </summary>
    internal static unsafe class ParticleNative
    {
        internal const uint StepResultAnyDead = 1u << 0;
        internal const uint StepResultAnyTrailCarrier = 1u << 1;

        internal const uint CfgHasGravity = 1u << 0;
        internal const uint CfgForceEnabled = 1u << 1;
        internal const uint CfgForceRandomized = 1u << 2;
        internal const uint CfgForceRandomMode = 1u << 3;
        internal const uint CfgVelocityEnabled = 1u << 4;
        internal const uint CfgVelLinValid = 1u << 5;
        internal const uint CfgVelOrbValid = 1u << 6;
        internal const uint CfgNoiseEnabled = 1u << 7;
        internal const uint CfgNoiseSeparateAxes = 1u << 8;
        internal const uint CfgNoiseDamping = 1u << 9;
        internal const uint CfgNoiseRemapEnabled = 1u << 10;
        internal const uint CfgNoiseSumEnabled = 1u << 11;
        internal const uint CfgHas3DRotations = 1u << 12;
        internal const uint CfgHasNonUniformSizes = 1u << 13;
        internal const uint CfgInheritCurrent = 1u << 14;
        internal const uint CfgInheritInitialOverLifetime = 1u << 15;
        internal const uint CfgLimitVelocityEnabled = 1u << 16;
        internal const uint CfgLimitSeparateAxes = 1u << 17;
        internal const uint CfgLimitConvert = 1u << 18;
        internal const uint CfgLimitDragBySize = 1u << 19;
        internal const uint CfgLimitDragByVelocity = 1u << 20;
        internal const uint CfgSizeEnabled = 1u << 21;
        internal const uint CfgSizeSeparateAxes = 1u << 22;
        internal const uint CfgSizeBySpeedEnabled = 1u << 23;
        internal const uint CfgSizeBySpeedSeparateAxes = 1u << 24;
        internal const uint CfgRotationEnabled = 1u << 25;
        internal const uint CfgRotationSeparateAxes = 1u << 26;
        internal const uint CfgRotationBySpeedEnabled = 1u << 27;
        internal const uint CfgRotationBySpeedSeparateAxes = 1u << 28;
        internal const uint CfgDeathSubs = 1u << 29;
        internal const uint CfgStorage3DSize = 1u << 30;
        internal const uint CfgSavePreStep = 1u << 31;

        internal const int CurveGravity = 0;
        internal const int CurveForceX = 1;
        internal const int CurveForceY = 2;
        internal const int CurveForceZ = 3;
        internal const int CurveVelX = 4;
        internal const int CurveVelY = 5;
        internal const int CurveVelZ = 6;
        internal const int CurveVelSpeedMod = 7;
        internal const int CurveVelOrbX = 8;
        internal const int CurveVelOrbY = 9;
        internal const int CurveVelOrbZ = 10;
        internal const int CurveVelOrbOffX = 11;
        internal const int CurveVelOrbOffY = 12;
        internal const int CurveVelOrbOffZ = 13;
        internal const int CurveVelRadial = 14;
        internal const int CurveNoiseStrengthX = 15;
        internal const int CurveNoiseStrengthY = 16;
        internal const int CurveNoiseStrengthZ = 17;
        internal const int CurveNoiseRemapX = 18;
        internal const int CurveNoiseRemapY = 19;
        internal const int CurveNoiseRemapZ = 20;
        internal const int CurveNoisePosAmount = 21;
        internal const int CurveNoiseRotAmount = 22;
        internal const int CurveNoiseSizeAmount = 23;
        internal const int CurveInheritVelocity = 24;
        internal const int CurveLimitScalar = 25;
        internal const int CurveLimitX = 26;
        internal const int CurveLimitY = 27;
        internal const int CurveLimitZ = 28;
        internal const int CurveLimitDrag = 29;
        internal const int CurveSizeX = 30;
        internal const int CurveSizeY = 31;
        internal const int CurveSizeZ = 32;
        internal const int CurveSizeBySpeedX = 33;
        internal const int CurveSizeBySpeedY = 34;
        internal const int CurveSizeBySpeedZ = 35;
        internal const int CurveRotX = 36;
        internal const int CurveRotY = 37;
        internal const int CurveRotZ = 38;
        internal const int CurveRotBySpeedX = 39;
        internal const int CurveRotBySpeedY = 40;
        internal const int CurveRotBySpeedZ = 41;
        internal const int CurveSlotsPerSystem = 42;

        static ParticleApi* s_Api;
        // Internal test toggles to compare native Rust kernels against the managed reference paths.
        internal static bool ForceManagedFallback;

        [ThreadStatic] static NativeParticleCurve[] t_Curves;
        [ThreadStatic] static NativeParticleKeyframe[] t_Keys;

        internal static bool HasNative => s_Api != null;
        internal static bool Enabled => s_Api != null && !ForceManagedFallback;
        internal static bool HasStepBatch => Enabled && s_Api->StepParticlesBatch != null;

        internal static void Install(void* table)
        {
            if (table == null) return;
            var api = (ParticleApi*)table;
            if (api->Version != ParticleApi.CurrentVersion)
                throw new InvalidOperationException($"native particle API version {api->Version}, managed expects {ParticleApi.CurrentVersion}");
            int managedSize = Unsafe.SizeOf<ParticleSystem.Particle>();
            if (api->ParticleSize != (uint)managedSize)
                throw new InvalidOperationException($"native particle size {api->ParticleSize}, managed Particle size is {managedSize}");
            int cfgSize = Unsafe.SizeOf<NativeParticleStepConfig>();
            if (api->StepConfigSize != (uint)cfgSize)
                throw new InvalidOperationException($"native step config size {api->StepConfigSize}, managed size is {cfgSize}");
            int curveSize = Unsafe.SizeOf<NativeParticleCurve>();
            if (api->CurveSize != (uint)curveSize)
                throw new InvalidOperationException($"native curve size {api->CurveSize}, managed size is {curveSize}");
            int keySize = Unsafe.SizeOf<NativeParticleKeyframe>();
            if (api->KeyframeSize != (uint)keySize)
                throw new InvalidOperationException($"native keyframe size {api->KeyframeSize}, managed size is {keySize}");
            s_Api = api;
            if (api->MeshApi != null)
                ParticleMeshNative.Install(api->MeshApi());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Vector3 EvaluateNoiseField(Vector3 q, float scroll, float frequency, int quality, int octaveCount, float octaveScale, float octaveMultiplier)
        {
            Vector3 result = default;
            s_Api->NoiseField(q.x, q.y, q.z, scroll, frequency, quality, octaveCount, octaveScale, octaveMultiplier, (float*)&result);
            return result;
        }

        internal static NativeParticleCurve[] EnsureCurves(int required)
        {
            var buf = t_Curves;
            if (buf == null || buf.Length < required)
                t_Curves = buf = new NativeParticleCurve[Math.Max(required, CurveSlotsPerSystem)];
            return buf;
        }

        internal static NativeParticleKeyframe[] EnsureKeys(int required)
        {
            var buf = t_Keys;
            if (buf == null)
                t_Keys = buf = new NativeParticleKeyframe[Math.Max(required, 64)];
            else if (buf.Length < required)
            {
                Array.Resize(ref buf, Math.Max(required, buf.Length * 2));
                t_Keys = buf;
            }
            return buf;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static byte PackWrap(WrapMode mode) => mode switch
        {
            WrapMode.Loop => 1,
            WrapMode.PingPong => 2,
            _ => 0,
        };

        internal static void PackAnimationCurve(AnimationCurve curve, ref NativeParticleKeyframe[] keys, ref int keyCount, out uint offset, out uint count, out byte preWrap, out byte postWrap)
        {
            if (curve == null)
            {
                offset = 0;
                count = 0;
                preWrap = 0;
                postWrap = 0;
                return;
            }
            int len = curve.length;
            preWrap = PackWrap(curve.preWrapMode);
            postWrap = PackWrap(curve.postWrapMode);
            if (len == 0)
            {
                offset = 0;
                count = 0;
                return;
            }
            offset = (uint)keyCount;
            count = (uint)len;
            int needed = keyCount + len;
            if (keys == null || keys.Length < needed)
                keys = EnsureKeys(needed);
            for (int i = 0; i < len; i++)
            {
                Keyframe k = curve[i];
                keys[keyCount++] = new NativeParticleKeyframe
                {
                    Time = k.time,
                    Value = k.value,
                    InTangent = k.inTangent,
                    OutTangent = k.outTangent,
                    InWeight = k.inWeight,
                    OutWeight = k.outWeight,
                    WeightedMode = (int)k.weightedMode,
                };
            }
        }

        internal static void PackModuleCurve(in ParticleSystem.ModuleCurve src, ParticleSystemCurveMode effectiveMode, ref NativeParticleCurve dst, ref NativeParticleKeyframe[] keys, ref int keyCount)
        {
            dst.Mode = (byte)effectiveMode;
            dst.Scalar = src.scalar;
            dst.MinScalar = src.minScalar;
            if (effectiveMode == ParticleSystemCurveMode.Constant || effectiveMode == ParticleSystemCurveMode.TwoConstants)
            {
                dst.MaxOffset = 0;
                dst.MaxCount = 0;
                dst.MinOffset = 0;
                dst.MinCount = 0;
                dst.MaxPreWrap = 0;
                dst.MaxPostWrap = 0;
                dst.MinPreWrap = 0;
                dst.MinPostWrap = 0;
                return;
            }
            PackAnimationCurve(src.maxCurve, ref keys, ref keyCount, out dst.MaxOffset, out dst.MaxCount, out dst.MaxPreWrap, out dst.MaxPostWrap);
            if (effectiveMode == ParticleSystemCurveMode.TwoCurves)
                PackAnimationCurve(src.minCurve, ref keys, ref keyCount, out dst.MinOffset, out dst.MinCount, out dst.MinPreWrap, out dst.MinPostWrap);
            else
            {
                dst.MinOffset = 0;
                dst.MinCount = 0;
                dst.MinPreWrap = 0;
                dst.MinPostWrap = 0;
            }
        }

        internal static uint StepParticles(
            ParticleSystem.Particle[] particles,
            int count,
            in NativeParticleStepConfig config,
            NativeParticleCurve[] curves,
            int curveCount,
            NativeParticleKeyframe[] keys,
            int keyCount,
            UnityEngine.Random.State[] forceRandom,
            bool passForceRandom,
            byte* slotMarks,
            Vector3[] slotPoints,
            bool passSlotPoints,
            float[] preStepAges,
            bool passPreStepAges)
        {
            NativeParticleStepConfig cfg = config;
            fixed (ParticleSystem.Particle* pPtr = particles)
            fixed (NativeParticleCurve* cPtr = curves)
            fixed (NativeParticleKeyframe* kPtr = keys)
            fixed (UnityEngine.Random.State* fPtr = passForceRandom ? forceRandom : null)
            fixed (Vector3* ptPtr = passSlotPoints ? slotPoints : null)
            fixed (float* agePtr = passPreStepAges ? preStepAges : null)
            {
                return s_Api->StepParticles(
                    pPtr,
                    (uint)count,
                    &cfg,
                    cPtr,
                    (uint)curveCount,
                    kPtr,
                    (uint)keyCount,
                    fPtr,
                    slotMarks,
                    ptPtr,
                    agePtr);
            }
        }

        internal static bool StepParticlesBatch(in NativeParticleStepBatchRequest request)
        {
            if (!HasStepBatch) return false;
            var copy = request;
            return s_Api->StepParticlesBatch(&copy) != 0;
        }
    }
}

namespace UnityEngine
{
    using Unbound.Runtime;

    public sealed partial class ParticleSystem
    {
        /// <summary>Returns whether this system's existing-particle integration is eligible for the
        /// native Rust kernel (no collisions, triggers, external forces, unready noise random, or
        /// mismatched velocity curve modes).</summary>
        internal bool CanStepParticlesNative()
        {
            if (!ParticleNative.Enabled) return false;
            if (m_Collision.enabled || m_Trigger.enabled || m_ExternalForces.enabled)
                return false;
            // Defer to managed when noise is enabled before playback random is initialized so
            // steps where no particle enters Move() never prematurely call EnsureModuleRandom().
            if (m_Noise.enabled && !m_InitialRandomReady)
                return false;
            var V = m_Velocity;
            if (V.enabled)
            {
                bool linValid = V.x.mode == V.y.mode && V.y.mode == V.z.mode;
                bool orbValid = V.orbitalX.mode == V.orbitalY.mode && V.orbitalY.mode == V.orbitalZ.mode;
                if (!linValid || !orbValid)
                    return false;
            }
            return true;
        }

        /// <summary>Packs <see cref="NativeParticleStepConfig"/> and its module curves into
        /// <paramref name="curves"/> starting at <paramref name="curveBase"/>.</summary>
        internal void PackNativeStepConfig(
            float dt,
            bool deathSubs,
            bool savePreStep,
            NativeParticleCurve[] curves,
            int curveBase,
            ref NativeParticleKeyframe[] keys,
            ref int keyCount,
            out NativeParticleStepConfig cfg,
            out bool passForceRandom)
        {
            uint flags = 0;
            if (deathSubs) flags |= ParticleNative.CfgDeathSubs;
            if (savePreStep) flags |= ParticleNative.CfgSavePreStep;
            if (m_Storage3DRotation) flags |= ParticleNative.CfgHas3DRotations;
            if (m_Storage3DSize) flags |= ParticleNative.CfgHasNonUniformSizes | ParticleNative.CfgStorage3DSize;

            if (m_Context.HasGravity)
            {
                flags |= ParticleNative.CfgHasGravity;
                ParticleNative.PackModuleCurve(in m_Main.gravityModifier, m_Main.gravityModifier.mode, ref curves[curveBase + ParticleNative.CurveGravity], ref keys, ref keyCount);
            }

            passForceRandom = false;
            var F = m_Force;
            if (F.enabled)
            {
                flags |= ParticleNative.CfgForceEnabled;
                if (F.randomized)
                {
                    flags |= ParticleNative.CfgForceRandomized;
                    if (F.x.IsRandom)
                    {
                        flags |= ParticleNative.CfgForceRandomMode;
                        EnsureModuleRandom();
                        passForceRandom = true;
                    }
                }
                var mode = F.x.mode;
                ParticleNative.PackModuleCurve(in F.x, mode, ref curves[curveBase + ParticleNative.CurveForceX], ref keys, ref keyCount);
                ParticleNative.PackModuleCurve(in F.y, mode, ref curves[curveBase + ParticleNative.CurveForceY], ref keys, ref keyCount);
                ParticleNative.PackModuleCurve(in F.z, mode, ref curves[curveBase + ParticleNative.CurveForceZ], ref keys, ref keyCount);
            }

            var V = m_Velocity;
            if (V.enabled)
            {
                flags |= ParticleNative.CfgVelocityEnabled | ParticleNative.CfgVelLinValid | ParticleNative.CfgVelOrbValid;
                ParticleNative.PackModuleCurve(in V.x, V.x.mode, ref curves[curveBase + ParticleNative.CurveVelX], ref keys, ref keyCount);
                ParticleNative.PackModuleCurve(in V.y, V.y.mode, ref curves[curveBase + ParticleNative.CurveVelY], ref keys, ref keyCount);
                ParticleNative.PackModuleCurve(in V.z, V.z.mode, ref curves[curveBase + ParticleNative.CurveVelZ], ref keys, ref keyCount);
                ParticleNative.PackModuleCurve(in V.speedModifier, V.speedModifier.mode, ref curves[curveBase + ParticleNative.CurveVelSpeedMod], ref keys, ref keyCount);
                ParticleNative.PackModuleCurve(in V.orbitalX, V.orbitalX.mode, ref curves[curveBase + ParticleNative.CurveVelOrbX], ref keys, ref keyCount);
                ParticleNative.PackModuleCurve(in V.orbitalY, V.orbitalY.mode, ref curves[curveBase + ParticleNative.CurveVelOrbY], ref keys, ref keyCount);
                ParticleNative.PackModuleCurve(in V.orbitalZ, V.orbitalZ.mode, ref curves[curveBase + ParticleNative.CurveVelOrbZ], ref keys, ref keyCount);
                ParticleNative.PackModuleCurve(in V.orbitalOffsetX, V.orbitalOffsetX.mode, ref curves[curveBase + ParticleNative.CurveVelOrbOffX], ref keys, ref keyCount);
                ParticleNative.PackModuleCurve(in V.orbitalOffsetY, V.orbitalOffsetY.mode, ref curves[curveBase + ParticleNative.CurveVelOrbOffY], ref keys, ref keyCount);
                ParticleNative.PackModuleCurve(in V.orbitalOffsetZ, V.orbitalOffsetZ.mode, ref curves[curveBase + ParticleNative.CurveVelOrbOffZ], ref keys, ref keyCount);
                ParticleNative.PackModuleCurve(in V.radial, V.radial.mode, ref curves[curveBase + ParticleNative.CurveVelRadial], ref keys, ref keyCount);
            }

            Vector3 noiseOffset = default;
            float noiseFrequency = 0.5f;
            var N = m_Noise;
            if (N.enabled)
            {
                flags |= ParticleNative.CfgNoiseEnabled;
                if (N.separateAxes) flags |= ParticleNative.CfgNoiseSeparateAxes;
                if (N.damping) flags |= ParticleNative.CfgNoiseDamping;
                if (N.remapEnabled) flags |= ParticleNative.CfgNoiseRemapEnabled;
                if (m_NoiseSumEnabled) flags |= ParticleNative.CfgNoiseSumEnabled;
                noiseFrequency = Mathf.Max(N.frequency, .000001f);
                noiseOffset = GetStepNoiseOffset();
                ParticleNative.PackModuleCurve(in N.strengthX, N.strengthX.mode, ref curves[curveBase + ParticleNative.CurveNoiseStrengthX], ref keys, ref keyCount);
                if (N.separateAxes)
                {
                    ParticleNative.PackModuleCurve(in N.strengthY, N.strengthY.mode, ref curves[curveBase + ParticleNative.CurveNoiseStrengthY], ref keys, ref keyCount);
                    ParticleNative.PackModuleCurve(in N.strengthZ, N.strengthZ.mode, ref curves[curveBase + ParticleNative.CurveNoiseStrengthZ], ref keys, ref keyCount);
                }
                if (N.remapEnabled)
                {
                    ParticleNative.PackModuleCurve(in N.remapX, N.remapX.mode, ref curves[curveBase + ParticleNative.CurveNoiseRemapX], ref keys, ref keyCount);
                    if (N.separateAxes)
                    {
                        ParticleNative.PackModuleCurve(in N.remapY, N.remapY.mode, ref curves[curveBase + ParticleNative.CurveNoiseRemapY], ref keys, ref keyCount);
                        ParticleNative.PackModuleCurve(in N.remapZ, N.remapZ.mode, ref curves[curveBase + ParticleNative.CurveNoiseRemapZ], ref keys, ref keyCount);
                    }
                }
                ParticleNative.PackModuleCurve(in N.positionAmount, N.positionAmount.mode, ref curves[curveBase + ParticleNative.CurveNoisePosAmount], ref keys, ref keyCount);
                ParticleNative.PackModuleCurve(in N.rotationAmount, N.rotationAmount.mode, ref curves[curveBase + ParticleNative.CurveNoiseRotAmount], ref keys, ref keyCount);
                if (m_LimitVelocity.enabled && m_LimitVelocity.multiplyDragByParticleSize)
                    ParticleNative.PackModuleCurve(in N.sizeAmount, N.sizeAmount.mode, ref curves[curveBase + ParticleNative.CurveNoiseSizeAmount], ref keys, ref keyCount);
            }

            if (m_Context.InheritCurrent)
            {
                flags |= ParticleNative.CfgInheritCurrent;
                ParticleNative.PackModuleCurve(in m_InheritVelocity.curve, m_InheritVelocity.curve.mode, ref curves[curveBase + ParticleNative.CurveInheritVelocity], ref keys, ref keyCount);
            }
            else if (m_Context.InheritInitialOverLifetime)
            {
                flags |= ParticleNative.CfgInheritInitialOverLifetime;
                ParticleNative.PackModuleCurve(in m_InheritVelocity.curve, m_InheritVelocity.curve.mode, ref curves[curveBase + ParticleNative.CurveInheritVelocity], ref keys, ref keyCount);
            }

            Quaternion limitToModule = Quaternion.identity;
            Quaternion limitFromModule = Quaternion.identity;
            var L = m_LimitVelocity;
            if (L.enabled)
            {
                flags |= ParticleNative.CfgLimitVelocityEnabled;
                if (L.separateAxes)
                {
                    flags |= ParticleNative.CfgLimitSeparateAxes;
                    ParticleNative.PackModuleCurve(in L.limitX, L.limitX.mode, ref curves[curveBase + ParticleNative.CurveLimitX], ref keys, ref keyCount);
                    ParticleNative.PackModuleCurve(in L.limitY, L.limitY.mode, ref curves[curveBase + ParticleNative.CurveLimitY], ref keys, ref keyCount);
                    ParticleNative.PackModuleCurve(in L.limitZ, L.limitZ.mode, ref curves[curveBase + ParticleNative.CurveLimitZ], ref keys, ref keyCount);
                    bool convert = (L.space == ParticleSystemSimulationSpace.World) != (m_Main.simulationSpace == ParticleSystemSimulationSpace.World);
                    if (convert)
                    {
                        flags |= ParticleNative.CfgLimitConvert;
                        limitToModule = L.space == ParticleSystemSimulationSpace.World ? Quaternion.Inverse(m_Context.WorldToSim) : m_Context.WorldToSim;
                        limitFromModule = Quaternion.Inverse(limitToModule);
                    }
                }
                else
                {
                    ParticleNative.PackModuleCurve(in L.limit, L.limit.mode, ref curves[curveBase + ParticleNative.CurveLimitScalar], ref keys, ref keyCount);
                }
                ParticleNative.PackModuleCurve(in L.drag, L.drag.mode, ref curves[curveBase + ParticleNative.CurveLimitDrag], ref keys, ref keyCount);
                if (L.multiplyDragByParticleSize)
                {
                    flags |= ParticleNative.CfgLimitDragBySize;
                    if (m_Size.enabled)
                    {
                        flags |= ParticleNative.CfgSizeEnabled;
                        ParticleNative.PackModuleCurve(in m_Size.x, m_Size.x.mode, ref curves[curveBase + ParticleNative.CurveSizeX], ref keys, ref keyCount);
                        if (m_Size.separateAxes)
                        {
                            flags |= ParticleNative.CfgSizeSeparateAxes;
                            ParticleNative.PackModuleCurve(in m_Size.y, m_Size.y.mode, ref curves[curveBase + ParticleNative.CurveSizeY], ref keys, ref keyCount);
                            ParticleNative.PackModuleCurve(in m_Size.z, m_Size.z.mode, ref curves[curveBase + ParticleNative.CurveSizeZ], ref keys, ref keyCount);
                        }
                    }
                    if (m_SizeBySpeed.enabled)
                    {
                        flags |= ParticleNative.CfgSizeBySpeedEnabled;
                        ParticleNative.PackModuleCurve(in m_SizeBySpeed.x, m_SizeBySpeed.x.mode, ref curves[curveBase + ParticleNative.CurveSizeBySpeedX], ref keys, ref keyCount);
                        if (m_SizeBySpeed.separateAxes)
                        {
                            flags |= ParticleNative.CfgSizeBySpeedSeparateAxes;
                            ParticleNative.PackModuleCurve(in m_SizeBySpeed.y, m_SizeBySpeed.y.mode, ref curves[curveBase + ParticleNative.CurveSizeBySpeedY], ref keys, ref keyCount);
                            ParticleNative.PackModuleCurve(in m_SizeBySpeed.z, m_SizeBySpeed.z.mode, ref curves[curveBase + ParticleNative.CurveSizeBySpeedZ], ref keys, ref keyCount);
                        }
                    }
                }
                if (L.multiplyDragByParticleVelocity)
                    flags |= ParticleNative.CfgLimitDragByVelocity;
            }

            if (m_Rotation.enabled)
            {
                flags |= ParticleNative.CfgRotationEnabled;
                ParticleNative.PackModuleCurve(in m_Rotation.z, m_Rotation.z.mode, ref curves[curveBase + ParticleNative.CurveRotZ], ref keys, ref keyCount);
                if (m_Rotation.separateAxes)
                {
                    flags |= ParticleNative.CfgRotationSeparateAxes;
                    ParticleNative.PackModuleCurve(in m_Rotation.x, m_Rotation.x.mode, ref curves[curveBase + ParticleNative.CurveRotX], ref keys, ref keyCount);
                    ParticleNative.PackModuleCurve(in m_Rotation.y, m_Rotation.y.mode, ref curves[curveBase + ParticleNative.CurveRotY], ref keys, ref keyCount);
                }
            }
            if (m_RotationBySpeed.enabled)
            {
                flags |= ParticleNative.CfgRotationBySpeedEnabled;
                ParticleNative.PackModuleCurve(in m_RotationBySpeed.z, m_RotationBySpeed.z.mode, ref curves[curveBase + ParticleNative.CurveRotBySpeedZ], ref keys, ref keyCount);
                if (m_RotationBySpeed.separateAxes)
                {
                    flags |= ParticleNative.CfgRotationBySpeedSeparateAxes;
                    ParticleNative.PackModuleCurve(in m_RotationBySpeed.x, m_RotationBySpeed.x.mode, ref curves[curveBase + ParticleNative.CurveRotBySpeedX], ref keys, ref keyCount);
                    ParticleNative.PackModuleCurve(in m_RotationBySpeed.y, m_RotationBySpeed.y.mode, ref curves[curveBase + ParticleNative.CurveRotBySpeedY], ref keys, ref keyCount);
                }
            }

            var ringRange = m_Main.ringBufferLoopRange;
            cfg = new NativeParticleStepConfig
            {
                Flags = flags,
                Dt = dt,
                Nt = m_Context.Nt,
                MaxParticles = m_Main.maxParticles,
                CurveBase = (uint)curveBase,
                SimSpace = (byte)m_Main.simulationSpace,
                ForceSpace = (byte)F.space,
                VelocitySpace = (byte)V.space,
                RingMode = (byte)m_Main.ringBufferMode,
                RingLoopStart = Mathf.Clamp01(Mathf.Min(ringRange.x, ringRange.y)),
                RingLoopEnd = Mathf.Clamp01(Mathf.Max(ringRange.x, ringRange.y)),
                Gravity = m_Context.Gravity,
                Center = m_Context.Center,
                EmitterVelocity = m_EmitterVelocity,
                WorldToSim = m_Context.WorldToSim,
                EmitterRotation = m_GameObject != null ? m_GameObject.m_Transform.rotation : Quaternion.identity,
                LimitToModule = limitToModule,
                LimitFromModule = limitFromModule,
                LimitDampen = L.dampen,
                NoiseOffset = noiseOffset,
                NoiseScroll = m_Context.NoiseTime,
                NoiseFrequency = noiseFrequency,
                NoiseQuality = (int)N.quality,
                NoiseOctaveCount = N.octaveCount,
                NoiseOctaveScale = N.octaveScale,
                NoiseOctaveMultiplier = N.octaveMultiplier,
                SizeBySpeedRange = m_SizeBySpeed.range,
                RotBySpeedRange = m_RotationBySpeed.range,
            };
        }

        /// <summary>Finishes managed post-step work (orphan trail carrier expiry and Birth
        /// sub-emitter emissions) after native Rust particle integration.</summary>
        void FinishNativeStep(float dt, int count, SlotMark[] marks, uint result, out bool anyDead)
        {
            anyDead = (result & ParticleNative.StepResultAnyDead) != 0;
            if ((result & ParticleNative.StepResultAnyTrailCarrier) != 0)
            {
                for (int i = 0; i < count; i++)
                {
                    if (m_Particles[i].IsTrailCarrier && CarriedTrailSpent(m_Particles[i].m_TrailId))
                    {
                        marks[i] = SlotMark.Dead;
                        anyDead = true;
                    }
                }
            }
            if (m_Context.BirthSubs)
            {
                var preAges = m_PreStepAges;
                var prePoints = m_SlotPoints;
                for (int i = 0; i < count; i++)
                {
                    if (marks[i] != 0 || m_Particles[i].IsTrailCarrier) continue;
                    ref var p = ref m_Particles[i];
                    if (p.m_AgePercent < 100f || m_Context.BirthsInFinalStep)
                        BirthSubEmitters(ref p, preAges[i], p.m_StartLifetime - p.m_Lifetime, dt, prePoints[i], in m_Context.SimToWorld);
                }
            }
        }

        /// <summary>Attempts to run the step's existing-particle integration loop in native Rust.
        /// Returns false when modules requiring managed scene queries (collisions, triggers,
        /// external force fields, or invalid mismatched velocity curve modes) are active or
        /// native support is unavailable.</summary>
        unsafe bool TryStepParticlesNative(float dt, int count, SlotMark[] marks, bool deathSubs, out bool anyDead)
        {
            anyDead = false;
            if (!CanStepParticlesNative()) return false;

            bool savePreStep = m_Context.BirthSubs;
            var preAges = savePreStep ? EnsurePreStepAges(count) : null;

            var curves = ParticleNative.EnsureCurves(ParticleNative.CurveSlotsPerSystem);
            var keys = ParticleNative.EnsureKeys(0);
            int keyCount = 0;

            PackNativeStepConfig(dt, deathSubs, savePreStep, curves, 0, ref keys, ref keyCount,
                out var cfg, out bool passForceRandom);

            uint result;
            fixed (SlotMark* mPtr = marks)
            {
                result = ParticleNative.StepParticles(
                    m_Particles,
                    count,
                    in cfg,
                    curves,
                    ParticleNative.CurveSlotsPerSystem,
                    keys,
                    keyCount,
                    m_ForceRandom,
                    passForceRandom,
                    (byte*)mPtr,
                    m_SlotPoints,
                    deathSubs || savePreStep,
                    preAges,
                    savePreStep);
            }

            FinishNativeStep(dt, count, marks, result, out anyDead);
            return true;
        }
    }
}
