using System;
using System.Collections.Generic;
using Unbound.Runtime;

namespace UnityEngine
{
    /// <summary>
    /// Animator feet pivot, foot stabilization, SetTarget target pose evaluation, and ring-buffered
    /// pose recording/playback.
    /// </summary>
    public partial class Animator
    {
        /// <summary>The recorder's times and the playback time without a recording.</summary>
        const float NoRecordingTime = -1f;

        internal float m_FeetPivotActive = 1f;
        internal bool m_StabilizeFeet;

        bool m_HasTarget;
        AvatarTarget m_TargetIndex;
        float m_TargetNormalizedTime;
        Vector3 m_TargetPosition;
        Quaternion m_TargetRotation = Quaternion.identity;

        AnimatorRecorder m_Recorder;

        public float feetPivotActive
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Animator.feetPivotActive");
                    return 0f;
                }
                return m_Initialized ? m_FeetPivotActive : 0f;
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Animator.feetPivotActive");
                    return;
                }
                if (!m_Initialized) return;
                m_FeetPivotActive = value;
            }
        }

        /// <summary>A hierarchy activation initializes the feet pivot again.</summary>
        void ResetFeetPivot() => m_FeetPivotActive = 1f;

        public bool stabilizeFeet
        {
            get => m_StabilizeFeet;
            set => m_StabilizeFeet = value;
        }

        public AnimatorRecorderMode recorderMode => m_Recorder?.Mode ?? AnimatorRecorderMode.Offline;

        public void SetTarget(AvatarTarget targetIndex, float targetNormalizedTime)
        {
            if ((uint)targetIndex > (uint)AvatarTarget.RightHand)
            {
                if (m_LogWarnings) Debug.LogWarning("Invalid AvatarTarget.", this);
                return;
            }
            if (!m_Initialized) return;
            m_HasTarget = true;
            m_TargetIndex = targetIndex;
            m_TargetNormalizedTime = targetNormalizedTime;
            EvaluateTargetPose();
        }

        internal void EvaluateTargetPose()
        {
            if (!m_HasTarget || m_Player == null) return;
            m_Player.EvaluateTarget(this, m_TargetIndex, m_TargetNormalizedTime, out m_TargetPosition, out m_TargetRotation);
        }

        public Quaternion targetRotation
        {
            get
            {
                if (Compat.DefaultConstructorStateMeasured) return m_TargetRotation;
                Stubs.NotImplemented("UnityEngine.Animator.targetRotation");
                return default;
            }
        }

        public Vector3 targetPosition
        {
            get
            {
                if (Compat.DefaultConstructorStateMeasured) return m_TargetPosition;
                Stubs.NotImplemented("UnityEngine.Animator.targetPosition");
                return default;
            }
        }

        public void StartRecording(int frameCount)
        {
            if (!m_Initialized) return;
            if (m_Recorder != null && m_Recorder.Mode == AnimatorRecorderMode.Playback)
            {
                if (m_LogWarnings) Debug.LogWarning("Can't call StartRecording while in playback mode. You must call StopPlayback.", this);
                return;
            }
            m_Recorder ??= new AnimatorRecorder();
            m_Recorder.StartRecording(frameCount);
        }

        public void StopRecording()
        {
            if (m_Recorder != null && m_Recorder.Mode == AnimatorRecorderMode.Record)
                m_Recorder.Mode = AnimatorRecorderMode.Offline;
        }

        public void StartPlayback()
        {
            if (!m_Initialized) return;
            if (m_Recorder == null || m_Recorder.Count == 0)
            {
                if (m_LogWarnings) Debug.LogWarning("Can't call StartPlayback before recording any frames.", this);
                return;
            }
            if (m_Recorder.Mode == AnimatorRecorderMode.Record)
            {
                if (m_LogWarnings) Debug.LogWarning("Can't call StartPlayback while in recording mode. You must call StopRecording.", this);
                return;
            }
            m_Recorder.StartPlayback();
        }

        public void StopPlayback()
        {
            if (m_Recorder != null && m_Recorder.Mode == AnimatorRecorderMode.Playback)
                m_Recorder.Mode = AnimatorRecorderMode.Offline;
        }

        public float playbackTime
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Animator.playbackTime");
                    return 0f;
                }
                if (m_Recorder == null || m_Recorder.Mode != AnimatorRecorderMode.Playback)
                {
                    Debug.LogWarning("Can't call GetPlaybackTime while not in playback mode. You must call StartPlayback before.");
                    return NoRecordingTime;
                }
                return m_Recorder.PlaybackTime;
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Animator.playbackTime");
                    return;
                }
                bool inPlayback = m_Recorder != null && m_Recorder.Mode == AnimatorRecorderMode.Playback;
                if (!inPlayback)
                {
                    if (!m_Initialized || m_Controller == null) return;
                    if (m_LogWarnings) Debug.LogWarning("Can't call SetPlaybackTime while not in playback mode. You must call StartPlayback before.", this);
                    return;
                }
                m_Recorder.SetPlaybackTime(value);
                ApplyRecordedPlayback();
            }
        }

        public float recorderStartTime
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Animator.recorderStartTime");
                    return 0f;
                }
                return m_Recorder != null && m_Recorder.Count > 0 ? m_Recorder.StartTime : NoRecordingTime;
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured) Stubs.NotImplemented("UnityEngine.Animator.recorderStartTime");
            }
        }

        public float recorderStopTime
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Animator.recorderStopTime");
                    return 0f;
                }
                return m_Recorder != null && m_Recorder.Count > 0 ? m_Recorder.StopTime : NoRecordingTime;
            }
            set
            {
                if (!Compat.DefaultConstructorStateMeasured) Stubs.NotImplemented("UnityEngine.Animator.recorderStopTime");
            }
        }

        internal bool IsInRecorderPlayback => m_Recorder != null && m_Recorder.Mode == AnimatorRecorderMode.Playback;

        internal void CaptureRecordedFrame(float deltaTime)
        {
            if (m_Recorder == null || m_Recorder.Mode != AnimatorRecorderMode.Record) return;
            m_Recorder.CaptureFrame(this, m_Player?.Bindings, deltaTime);
        }

        internal void ApplyRecordedPlayback()
        {
            if (m_Recorder == null || m_Recorder.Mode != AnimatorRecorderMode.Playback) return;
            m_Recorder.ApplyPlayback(this, m_Player?.Bindings);
        }

        /// <summary>
        /// Ring-buffered pose recorder storing bound property snapshots and root transform poses
        /// without per-frame allocations once capacity is reached.
        /// </summary>
        sealed class AnimatorRecorder
        {
            sealed class Frame
            {
                internal float Time;
                internal Vector3 RootPosition;
                internal Quaternion RootRotation;
                internal int FloatCount;
                internal float[] Floats = Array.Empty<float>();
                internal int ObjectCount;
                internal Object[] Objects = Array.Empty<Object>();
            }

            readonly List<Frame> m_Frames = new List<Frame>();
            float[] m_InterpFloats = Array.Empty<float>();
            int m_MaxFrames;
            int m_Head;
            int m_Count;
            float m_Elapsed;
            float m_PlaybackTime;

            internal AnimatorRecorderMode Mode = AnimatorRecorderMode.Offline;
            internal int Count => m_Count;
            internal float PlaybackTime => m_PlaybackTime;

            Frame At(int logicalIndex) => m_Frames[m_MaxFrames > 0 ? (m_Head + logicalIndex) % m_MaxFrames : logicalIndex];

            internal float StartTime => m_Count > 0 ? At(0).Time : NoRecordingTime;
            internal float StopTime => m_Count > 0 ? At(m_Count - 1).Time : NoRecordingTime;

            internal void StartRecording(int frameCount)
            {
                m_MaxFrames = frameCount;
                m_Head = 0;
                m_Count = 0;
                m_Elapsed = 0f;
                m_PlaybackTime = 0f;
                Mode = AnimatorRecorderMode.Record;
            }

            internal void StartPlayback()
            {
                Mode = AnimatorRecorderMode.Playback;
                m_PlaybackTime = StartTime;
            }

            internal void SetPlaybackTime(float time)
            {
                if (m_Count == 0)
                {
                    m_PlaybackTime = NoRecordingTime;
                    return;
                }
                m_PlaybackTime = Mathf.Clamp(time, StartTime, StopTime);
            }

            internal void CaptureFrame(Animator animator, AnimationBindings bindings, float deltaTime)
            {
                if (m_Count > 0 && deltaTime > 0f) m_Elapsed += deltaTime;
                Frame frame;
                if (m_MaxFrames > 0)
                {
                    if (m_Count < m_MaxFrames)
                    {
                        if (m_Count < m_Frames.Count) frame = m_Frames[m_Count];
                        else
                        {
                            frame = new Frame();
                            m_Frames.Add(frame);
                        }
                        m_Count++;
                    }
                    else
                    {
                        frame = m_Frames[m_Head];
                        m_Head = (m_Head + 1) % m_MaxFrames;
                    }
                }
                else
                {
                    if (m_Count < m_Frames.Count) frame = m_Frames[m_Count];
                    else
                    {
                        frame = new Frame();
                        m_Frames.Add(frame);
                    }
                    m_Count++;
                }

                frame.Time = m_Elapsed;
                var t = animator.transform;
                frame.RootPosition = t.localPosition;
                frame.RootRotation = t.localRotation;

                if (bindings != null)
                {
                    int fc = bindings.FloatCount;
                    int oc = bindings.ObjectCount;
                    frame.FloatCount = fc;
                    frame.ObjectCount = oc;
                    if (frame.Floats.Length < fc) frame.Floats = new float[fc];
                    if (frame.Objects.Length < oc) frame.Objects = new Object[oc];
                    var groups = bindings.Groups;
                    for (int i = 0; i < groups.Count; i++)
                    {
                        var g = groups[i];
                        if (!g.Alive) continue;
                        if (g.IsObject) frame.Objects[g.First] = g.ReadObject();
                        else g.Read(frame.Floats, g.First);
                    }
                }
                else
                {
                    frame.FloatCount = 0;
                    frame.ObjectCount = 0;
                }
            }

            internal void ApplyPlayback(Animator animator, AnimationBindings bindings)
            {
                if (m_Count == 0) return;
                float targetTime = Mathf.Clamp(m_PlaybackTime, StartTime, StopTime);

                // Binary search for the bracketing frames [lo, hi].
                int lo = 0, hi = m_Count - 1;
                while (lo + 1 < hi)
                {
                    int mid = lo + ((hi - lo) >> 1);
                    if (At(mid).Time <= targetTime) lo = mid;
                    else hi = mid;
                }
                var fa = At(lo);
                var fb = At(hi);
                float span = fb.Time - fa.Time;
                float alpha = span > 1e-6f ? Mathf.Clamp01((targetTime - fa.Time) / span) : 0f;

                var tr = animator.transform;
                if (animator.m_ApplyRootMotion)
                {
                    tr.localPosition = Vector3.Lerp(fa.RootPosition, fb.RootPosition, alpha);
                    tr.localRotation = Quaternion.Slerp(fa.RootRotation, fb.RootRotation, alpha);
                }

                if (bindings == null) return;
                int fc = Math.Min(bindings.FloatCount, Math.Min(fa.FloatCount, fb.FloatCount));
                if (m_InterpFloats.Length < fc) m_InterpFloats = new float[fc];

                var groups = bindings.Groups;
                bool wroteHuman = false;
                for (int i = 0; i < groups.Count; i++)
                {
                    var g = groups[i];
                    if (!g.Alive) continue;
                    if (g.IsObject)
                    {
                        if (g.First < fa.ObjectCount && g.First < fb.ObjectCount)
                            g.WriteObject(alpha < 0.5f ? fa.Objects[g.First] : fb.Objects[g.First]);
                        continue;
                    }
                    if (g.First + g.Width > fc) continue;
                    if (g.IsQuaternion && g.Width == 4)
                    {
                        int o = g.First;
                        var qa = new Quaternion(fa.Floats[o], fa.Floats[o + 1], fa.Floats[o + 2], fa.Floats[o + 3]);
                        var qb = new Quaternion(fb.Floats[o], fb.Floats[o + 1], fb.Floats[o + 2], fb.Floats[o + 3]);
                        var q = Quaternion.Slerp(qa, qb, alpha);
                        m_InterpFloats[o] = q.x;
                        m_InterpFloats[o + 1] = q.y;
                        m_InterpFloats[o + 2] = q.z;
                        m_InterpFloats[o + 3] = q.w;
                    }
                    else
                    {
                        for (int k = 0; k < g.Width; k++)
                        {
                            int idx = g.First + k;
                            m_InterpFloats[idx] = fa.Floats[idx] + (fb.Floats[idx] - fa.Floats[idx]) * alpha;
                        }
                    }
                    g.Write(m_InterpFloats, g.First);
                    if (g.HumanCurve >= 0) wroteHuman = true;
                }
                bindings.Skeleton?.Apply();
                if (wroteHuman && animator.m_Human != null)
                    animator.m_Human.Apply(animator.m_Player, playableIK: false);
            }
        }
    }
}
