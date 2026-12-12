using System;
using UnityEngine;

namespace UnityEditor
{
    public partial class AnimationUtility
    {
        /// <summary>Sets one key's left mode bits only: the broken bit, the tangents and the
        /// weights stay, and the mode is not masked (measured: tests/projects/animinternal key.*;
        /// the VFX Graph editor calls these as it imports).</summary>
        internal static void SetKeyLeftTangentMode(ref Keyframe key, TangentMode tangentMode) =>
            key.tangentModeInternal = (key.tangentModeInternal & ~(k_ModeMask << k_LeftShift)) | ((int)tangentMode << k_LeftShift);

        internal static void SetKeyRightTangentMode(ref Keyframe key, TangentMode tangentMode) =>
            key.tangentModeInternal = (key.tangentModeInternal & ~(k_ModeMask << k_RightShift)) | ((int)tangentMode << k_RightShift);

        internal static void SetKeyBroken(ref Keyframe key, bool broken) =>
            key.tangentModeInternal = broken ? key.tangentModeInternal | k_BrokenMask : key.tangentModeInternal & ~k_BrokenMask;

        /// <summary>The rotation's angles for the order nearest the hint (the Timeline editor keeps
        /// its offsets' Euler angles with it); see <see cref="ClosestEulerAngles"/>. A release
        /// without the measurement reports it not implemented.</summary>
        internal static Vector3 GetClosestEuler(Quaternion q, Vector3 eulerHint, RotationOrder rotationOrder)
        {
            if (Unbound.Runtime.Compat.ClosestEulerMeasured) return ClosestEulerAngles.Of(q, eulerHint, rotationOrder);
            Unbound.Runtime.Stubs.NotImplemented("UnityEditor.AnimationUtility.GetClosestEuler");
            return default;
        }
    }

    public partial class AnimationMode
    {
        static bool s_InAnimationPlaybackMode;
        static bool s_InAnimationRecordMode;

        internal static event Action onAnimationRecordingStart;
        internal static event Action onAnimationRecordingStop;

        static Action s_OnAnimationPlaybackStart;
        static Action s_OnAnimationPlaybackStop;
        static Action s_OnAnimationSampleEnd;
        static Action s_OnAnimationModeStop;

        internal static event Action onAnimationPlaybackStart
        {
            add
            {
                if (!Unbound.Runtime.Compat.TextCoreAndAnimationEventsMeasured)
                {
                    Unbound.Runtime.Stubs.NotImplemented("UnityEditor.AnimationMode.onAnimationPlaybackStart");
                    return;
                }
                s_OnAnimationPlaybackStart += value;
            }
            remove
            {
                if (!Unbound.Runtime.Compat.TextCoreAndAnimationEventsMeasured) return;
                s_OnAnimationPlaybackStart -= value;
            }
        }

        internal static event Action onAnimationPlaybackStop
        {
            add
            {
                if (!Unbound.Runtime.Compat.TextCoreAndAnimationEventsMeasured)
                {
                    Unbound.Runtime.Stubs.NotImplemented("UnityEditor.AnimationMode.onAnimationPlaybackStop");
                    return;
                }
                s_OnAnimationPlaybackStop += value;
            }
            remove
            {
                if (!Unbound.Runtime.Compat.TextCoreAndAnimationEventsMeasured) return;
                s_OnAnimationPlaybackStop -= value;
            }
        }

        internal static event Action onAnimationSampleEnd
        {
            add
            {
                if (!Unbound.Runtime.Compat.TextCoreAndAnimationEventsMeasured)
                {
                    Unbound.Runtime.Stubs.NotImplemented("UnityEditor.AnimationMode.onAnimationSampleEnd");
                    return;
                }
                s_OnAnimationSampleEnd += value;
            }
            remove
            {
                if (!Unbound.Runtime.Compat.TextCoreAndAnimationEventsMeasured) return;
                s_OnAnimationSampleEnd -= value;
            }
        }

        internal static event Action onAnimationModeStop
        {
            add
            {
                if (!Unbound.Runtime.Compat.TextCoreAndAnimationEventsMeasured)
                {
                    Unbound.Runtime.Stubs.NotImplemented("UnityEditor.AnimationMode.onAnimationModeStop");
                    return;
                }
                s_OnAnimationModeStop += value;
            }
            remove
            {
                if (!Unbound.Runtime.Compat.TextCoreAndAnimationEventsMeasured) return;
                s_OnAnimationModeStop -= value;
            }
        }

        static void RaiseAnimationModeStop() => s_OnAnimationModeStop?.Invoke();
        static void RaiseAnimationSampleEnd() => s_OnAnimationSampleEnd?.Invoke();

        /// <summary>Unity's C#: a flag and its events, raised on every call, apart from Animation
        /// mode (measured on Unity 6000.0.71f1: <c>tests/projects/textcoreevents</c>
        /// <c>animplayback.*</c>).</summary>
        internal static bool InAnimationPlaybackMode()
        {
            if (!Unbound.Runtime.Compat.TextCoreAndAnimationEventsMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.AnimationMode.InAnimationPlaybackMode");
                return default;
            }
            return s_InAnimationPlaybackMode;
        }

        internal static void StartAnimationPlaybackMode()
        {
            if (!Unbound.Runtime.Compat.TextCoreAndAnimationEventsMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.AnimationMode.StartAnimationPlaybackMode");
                return;
            }
            s_InAnimationPlaybackMode = true;
            s_OnAnimationPlaybackStart?.Invoke();
        }

        internal static void StopAnimationPlaybackMode()
        {
            if (!Unbound.Runtime.Compat.TextCoreAndAnimationEventsMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.AnimationMode.StopAnimationPlaybackMode");
                return;
            }
            s_InAnimationPlaybackMode = false;
            s_OnAnimationPlaybackStop?.Invoke();
        }

        /// <summary>Unity's C#: a flag and its events, raised on every call, apart from Animation
        /// mode (measured: tests/projects/animinternal record.*).</summary>
        internal static bool InAnimationRecording() => s_InAnimationRecordMode;

        internal static void StartAnimationRecording()
        {
            s_InAnimationRecordMode = true;
            onAnimationRecordingStart?.Invoke();
        }

        internal static void StopAnimationRecording()
        {
            s_InAnimationRecordMode = false;
            onAnimationRecordingStop?.Invoke();
        }
    }
}
