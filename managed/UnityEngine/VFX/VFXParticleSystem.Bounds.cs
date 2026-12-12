using System;
using UnityEngine;
using UnityEngine.VFX;

namespace Unbound.Runtime
{
    /// <summary>
    /// Bounds computed from a system's particles (an Initialize context whose bounds mode is
    /// Automatic). The last update kernel of such a system reduces, over the particles alive,
    /// the box around each one's sphere (in the effect's space, also of a system in world
    /// space) into six words of a buffer of the system: the least and the greatest corner, as
    /// bits that order like the floats they stand for. The buffer is emptied before the
    /// kernels of a frame's last step, so a frame's box is of the particles that step left
    /// alive, and it is read once a frame, when every effect's steps are done: the box read
    /// the frame before is taken then, grown by the padding the system has now. So scripts see
    /// the box of the frame before, and the renderer, whose bounds are taken during the steps,
    /// the one before that. With no particle alive the box is the padding around the
    /// effect's origin; a system asleep runs no kernel and is not read, so it keeps the box it
    /// had (none before it first wakes). Matches the Unity 6000.0.71f1 Editor (tests/projects/vfxbounds),
    /// but for effects of one instanced graph whose system kills no particle: there the Editor
    /// gives the first effect of a batch the particles of them all and the others none, and
    /// each effect here has its own.
    /// </summary>
    internal sealed partial class VFXParticleSystem
    {
        const string BoundsBufferName = "boundsBuffer";
        /// <summary>The words of a system's box: the least corner, then the greatest.</summary>
        const int BoundsWords = 6;

        /// <summary>The box of no particle: every least word the greatest value and every
        /// greatest word the least, which decode as no number.</summary>
        static readonly uint[] s_NoBounds = { uint.MaxValue, uint.MaxValue, uint.MaxValue, 0u, 0u, 0u };

        /// <summary>The systems that compute their bounds, read in turn after a frame's updates.</summary>
        static readonly System.Collections.Generic.List<VFXParticleSystem> s_Computing = new System.Collections.Generic.List<VFXParticleSystem>();

        int m_BoundsBuffer = -1;
        bool m_ComputesBounds, m_AutomaticBounds;
        Vector3 m_ComputedMin, m_ComputedMax;
        /// <summary>The words read after the last frame the system was updated in, and whether
        /// they are still to be taken.</summary>
        readonly uint[] m_BoundsWords = new uint[BoundsWords];
        bool m_BoundsRead;
        ulong m_PendingBoundsReadback;

        void SetUpBounds()
        {
            m_BoundsBuffer = Value(Desc.buffers, BoundsBufferName);
            m_ComputesBounds = (Desc.flags & VFXSystemFlag.SystemNeedsComputeBounds) != 0 && m_BoundsBuffer >= 0;
            m_AutomaticBounds = m_ComputesBounds && (Desc.flags & VFXSystemFlag.SystemAutomaticBounds) != 0;
            if (m_ComputesBounds) s_Computing.Add(this);
        }

        void ReleaseBounds()
        {
            CancelPendingBoundsReadback();
            if (m_ComputesBounds) s_Computing.Remove(this);
        }

        void CancelPendingBoundsReadback()
        {
            if (m_PendingBoundsReadback != 0)
            {
                Native.CancelAsyncReadback(m_PendingBoundsReadback);
                m_PendingBoundsReadback = 0;
            }
        }

        /// <summary>Why a system's computed bounds are not run, null when they are (or it
        /// computes none): the graph compiler gives such a system a buffer for them.</summary>
        internal static string BoundsRefusal(in Unbound.Runtime.Vfx.VFXEditorSystemDesc system)
        {
            const VFXSystemFlag Computed = VFXSystemFlag.SystemNeedsComputeBounds | VFXSystemFlag.SystemAutomaticBounds;
            if ((system.flags & Computed) == 0 || Value(system.buffers, BoundsBufferName) >= 0) return null;
            return $"the system '{system.name}' that computes its bounds without a buffer for them";
        }

        /// <summary>The box computed from the system's particles, grown by its padding: zero
        /// for a system that computes none.</summary>
        internal Bounds ComputedBounds => m_ComputesBounds ? Box(m_ComputedMin, m_ComputedMax) : default;

        /// <summary>The system's bounds padding now: zero without one, and until the system
        /// first runs awake (tests/projects/vfxbounds, `stopped padded` at frame 2).</summary>
        internal Vector3 BoundsPadding => m_BoundsPadding >= 0 && m_Stepped ? (Vector3)Effect.Values.GetVector(m_BoundsPadding, 3) : Vector3.zero;

        /// <summary>A box from its corners: its centre halfway, its extents half the way.</summary>
        internal static Bounds Box(Vector3 min, Vector3 max)
        {
            var box = default(Bounds);
            box.center = (min + max) * 0.5f;
            box.extents = (max - min) * 0.5f;
            return box;
        }

        void ResetBounds()
        {
            CancelPendingBoundsReadback();
            m_ComputedMin = m_ComputedMax = Vector3.zero;
            m_BoundsRead = false;
        }

        /// <summary>Before the kernels of a frame's last step: the box of no particle.</summary>
        void EmptyBounds()
        {
            if (!m_ComputesBounds || !m_HasRenderer) return;
            Effect.GpuBuffer(m_BoundsBuffer, BoundsWords).SetData(s_NoBounds, 0, 0, BoundsWords);
        }

        /// <summary>After a frame's updates of every effect: each system that computes its
        /// bounds and was updated in <paramref name="frame"/> takes the box read the frame
        /// before and reads the one its kernels computed in this frame.</summary>
        internal static void ReadComputedBounds(uint frame)
        {
            foreach (var system in s_Computing) system.ReadBounds(frame);
        }

        void ReadBounds(uint frame)
        {
            if (!m_HasRenderer || !m_KernelsUsable || m_UpdatedFrame != frame) return;
            var wordBytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(m_BoundsWords.AsSpan());
            if (m_PendingBoundsReadback != 0)
            {
                ulong pending = m_PendingBoundsReadback;
                m_PendingBoundsReadback = 0;
                m_BoundsRead = Native.WaitAsyncReadback(pending, wordBytes);
            }
            if (m_BoundsRead)
            {
                var padding = BoundsPadding;
                m_ComputedMin = new Vector3(Decoded(m_BoundsWords[0]), Decoded(m_BoundsWords[1]), Decoded(m_BoundsWords[2])) - padding;
                m_ComputedMax = new Vector3(Decoded(m_BoundsWords[3]), Decoded(m_BoundsWords[4]), Decoded(m_BoundsWords[5])) + padding;
                m_BoundsRead = false;
            }
            // A system asleep ran no kernel: nothing new to read, and it keeps its box.
            if (m_Sleeping || Capacity == 0) return;
            ulong handle = Effect.GpuBuffer(m_BoundsBuffer, BoundsWords).Handle;
            if (Native.HasAsyncReadback)
                m_PendingBoundsReadback = Native.ReadBufferAsync(handle, 0, wordBytes.Length);
            else
                m_BoundsRead = Native.ReadBuffer(handle, 0, wordBytes);
        }

        /// <summary>The float a word of the box stands for: the kernels flip a float's bits so
        /// that unsigned integers order as the floats do (the sign bit of a positive one, every
        /// bit of a negative one). What is no number (the box of no particle) is zero.</summary>
        internal static float Decoded(uint word)
        {
            float value = BitConverter.UInt32BitsToSingle(word ^ ((int)word < 0 ? 0x80000000u : uint.MaxValue));
            return float.IsNaN(value) ? 0f : value;
        }
    }
}
