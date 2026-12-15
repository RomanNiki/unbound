using System;
using System.Collections.Generic;
using Unbound.Runtime;
using Unbound.Runtime.Humanoid;

namespace UnityEngine
{
    /// <summary>A Humanoid model's clip: its transform curves become muscle curves of the model's
    /// avatar the first time it is bound, as the model importer converts them.</summary>
    public sealed partial class AnimationClip
    {
        /// <summary>The avatar a Humanoid model's clip is converted with (its model's, or the one it
        /// copies).</summary>
        internal Avatar m_HumanAvatar { get => m_State.m_HumanAvatar; set => m_State.m_HumanAvatar = value; }
        /// <summary>Ephemeral descriptor for converting a CopyFromOther humanoid clip against its own
        /// model hierarchy and normalized HumanDescription without registering a UnityEngine.Avatar
        /// object in ObjectRegistry.</summary>
        internal ClipAvatarSpec m_ClipAvatar { get => m_State.m_ClipAvatar; set => m_State.m_ClipAvatar = value; }
        internal bool HasHumanAvatar => m_State.m_HumanAvatar != null || m_State.m_ClipAvatar != null;

        internal sealed class ClipAvatarSpec
        {
            public string Name;
            public GameObject Root;
            public Transform[] SkeletonOrder;
            public HumanDescription Description;

            public static ClipAvatarSpec Read(YNode body, IReferenceResolver resolver)
            {
                var human = body.Get("m_UnboundHumanDescription");
                if (human == null) return null;
                var rootRef = body.Ref("m_UnboundRoot");
                var root = rootRef.IsNull ? null : resolver.Resolve(rootRef, typeof(GameObject)) as GameObject;
                Transform[] order = null;
                if (body.Get("m_UnboundSkeletonOrder") is YNode orderNode)
                {
                    var transforms = new List<Transform>();
                    foreach (var item in orderNode.Seq())
                        transforms.Add(resolver.Resolve(item.AsRef(), typeof(Transform)) as Transform);
                    order = transforms.ToArray();
                }
                return new ClipAvatarSpec
                {
                    Name = body.Str("m_Name"),
                    Root = root,
                    SkeletonOrder = order,
                    Description = HumanDescription.Read(human),
                };
            }

            public AvatarConstant Build() =>
                Root != null ? AvatarBuild.Build(Root, Description, true, false, out _, SkeletonOrder) : null;
        }
        /// <summary>A model clip's start on its take (seconds; 0 for other clips): its curves' key
        /// times are the take's less this.</summary>
        internal float m_TakeStart { get => m_State.m_TakeStart; set => m_State.m_TakeStart = value; }
        internal bool m_HasHumanClipRange { get => m_State.m_HasHumanClipRange; set => m_State.m_HasHumanClipRange = value; }
        internal float m_HumanClipStart { get => m_State.m_HumanClipStart; set => m_State.m_HumanClipStart = value; }
        internal float m_HumanClipEnd { get => m_State.m_HumanClipEnd; set => m_State.m_HumanClipEnd = value; }
        const int AnimatorClassId = CurveBinding.AnimatorClassId;

        /// <summary>The index of a curve among the humanoid curves (-1: none): a curve on the
        /// Animator whose name is a humanoid curve's, at any path (a path below the root is
        /// unmeasured).</summary>
        static int HumanCurveIndexOf(CurveBinding b) =>
            b.ClassId == AnimatorClassId ? HumanClipImport.CurveIndex(b.Attribute) : -1;
        bool m_HumanConverted { get => m_State.m_HumanConverted; set => m_State.m_HumanConverted = value; }

        void EnsureHumanFlags()
        {
            EnsureHumanCurves();
            var st = m_State;
            if (st.m_HumanFlagsVersion == m_Version) return;
            bool hasHuman = false, hasMotion = false, hasRoot = false, hasMotionRoot = false;
            var curves = m_Curves;
            for (int i = 0; i < curves.Count; i++)
            {
                int idx = HumanCurveIndexOf(curves[i].Binding);
                if (idx < 0) continue;
                if (idx < HumanClipImport.RootFirst) hasMotionRoot = true;
                else
                {
                    hasHuman = true;
                    if (idx < HumanClipImport.GoalFirst) hasRoot = true;
                    else hasMotion = true;
                }
            }
            st.m_HasHumanCurvesCached = hasHuman;
            st.m_HumanMotionCached = hasMotion;
            st.m_HasBodyMotionCached = hasRoot && !hasMotionRoot;
            st.m_HumanFlagsVersion = m_Version;
        }

        /// <summary>Whether the clip animates a human (root, goal or muscle curves on the Animator);
        /// MotionT/MotionQ alone are a generic root node's motion.</summary>
        internal bool HasHumanCurves
        {
            get
            {
                EnsureHumanFlags();
                return m_State.m_HasHumanCurvesCached;
            }
        }

        /// <summary>AnimationClip.humanMotion: the clip animates a human beyond its body's position
        /// and rotation (goal, muscle, finger or translation curves). Body curves (RootT/RootQ)
        /// alone, as Editor-authored generic clips with root motion carry them, do not count (Unity
        /// 6000.0.71f1, tests/projects/rootcurves stats.*).</summary>
        public bool humanMotion
        {
            get
            {
                EnsureHumanFlags();
                return m_State.m_HumanMotionCached;
            }
        }

        HumanClipMotion m_HumanClipMotion { get => m_State.m_HumanClipMotion; set => m_State.m_HumanClipMotion = value; }
        int m_HumanClipMotionVersion { get => m_State.m_HumanClipMotionVersion; set => m_State.m_HumanClipMotionVersion = value; }
        bool[] m_HumanPresent { get => m_State.m_HumanPresent; set => m_State.m_HumanPresent = value; }
        ClipCurve[] m_HumanCurves { get => m_State.m_HumanCurves; set => m_State.m_HumanCurves = value; }

        /// <summary>Per muscle curve index, the clip's curve (null when it has none).</summary>
        internal ClipCurve[] HumanCurves
        {
            get
            {
                EnsureHumanCurves();
                if (m_HumanCurves != null && m_HumanClipMotionVersion == m_Version) return m_HumanCurves;
                m_HumanCurves = new ClipCurve[HumanClipImport.CurveCount];
                m_HumanPresent = new bool[HumanClipImport.CurveCount];
                foreach (var c in m_Curves)
                {
                    int i = HumanCurveIndexOf(c.Binding);
                    if (i < 0) continue;
                    m_HumanCurves[i] = c;
                    m_HumanPresent[i] = true;
                }
                m_HumanClipMotion = null;
                m_HumanClipMotionVersion = m_Version;
                return m_HumanCurves;
            }
        }

        internal bool[] HumanPresent
        {
            get
            {
                _ = HumanCurves;
                return m_HumanPresent;
            }
        }

        /// <summary>Fills a missing goal component from the identity in the source clip's frame.</summary>
        internal float HumanGoalDefault(int curve)
        {
            if (!m_HumanMirrored || !Compat.HumanClipMirroredGoalDefaults) return AnimatorHuman.DefaultValue(curve);
            // The mirror mapping is its own inverse. A missing output component takes the
            // default of the input component it comes from, with the same sign as its keys.
            int source = HumanClipImport.MirrorCurve[curve];
            return source < 0 ? -AnimatorHuman.DefaultValue(~source) : AnimatorHuman.DefaultValue(source);
        }

        /// <summary>The humanoid curve values at a clip time, including defaults for missing curves.</summary>
        internal void SampleHuman(float time, float[] values)
        {
            var curves = HumanCurves;
            SampleHumanRange(curves, time, values, 0, curves.Length);
        }

        /// <summary>Samples a slice [first..end) of the humanoid curves (e.g. body + feet for root motion),
        /// avoiding evaluating unrelated muscle/finger/TDoF curves. When <paramref name="loopPose"/> is
        /// set, goal curves (LeftFoot/RightFoot/LeftHand/RightHand) receive loop-pose blending matching
        /// curve evaluation under <c>m_LoopBlend</c>.</summary>
        internal void SampleHumanRange(float time, float[] values, int first, int end, bool loopPose = false)
        {
            var curves = HumanCurves;
            int limit = Math.Min(end, curves.Length);
            SampleHumanRange(curves, time, values, first, limit);
            if (loopPose) ApplyHumanGoalLoopPose(curves, time, values, first, limit);
        }

        internal void SampleHumanRange(float time, float[] values, int first, int end, int[] hints, bool loopPose = false)
        {
            var curves = HumanCurves;
            int limit = Math.Min(end, curves.Length);
            for (int i = first; i < limit; i++)
            {
                var c = curves[i];
                values[i] = c != null ? c.Evaluate(time, ref hints[i])
                    : i >= HumanClipImport.GoalFirst && i < HumanClipImport.MuscleFirst ? HumanGoalDefault(i)
                    : AnimatorHuman.DefaultValue(i);
            }
            if (loopPose) ApplyHumanGoalLoopPose(curves, time, values, first, limit);
        }

        void ApplyHumanGoalLoopPose(ClipCurve[] curves, float time, float[] values, int first, int end)
        {
            float len = length;
            if (len <= 0f) return;
            int gFirst = HumanClipImport.GoalFirst;
            int gEnd = HumanClipImport.MuscleFirst;
            if (end <= gFirst || first >= gEnd) return;
            var st = m_State;
            const int goalCount = HumanClipImport.MuscleFirst - HumanClipImport.GoalFirst;
            if (st.m_HumanGoalLoopVersion != m_Version || st.m_HumanGoalLoopStart == null)
            {
                var starts = st.m_HumanGoalLoopStart ?? new float[goalCount];
                var stops = st.m_HumanGoalLoopStop ?? new float[goalCount];
                float t0 = StartTime, t1 = t0 + len;
                for (int i = 0; i < goalCount; i++)
                {
                    var c = curves[gFirst + i];
                    if (c != null)
                    {
                        starts[i] = c.Evaluate(t0);
                        stops[i] = c.Evaluate(t1);
                    }
                    else
                    {
                        float def = HumanGoalDefault(gFirst + i);
                        starts[i] = def;
                        stops[i] = def;
                    }
                }
                st.m_HumanGoalLoopStart = starts;
                st.m_HumanGoalLoopStop = stops;
                st.m_HumanGoalLoopVersion = m_Version;
            }
            float phase = Math.Clamp((time - StartTime) / len, 0f, 1f);
            if (phase == 0f) return;
            var loopStart = st.m_HumanGoalLoopStart;
            var loopStop = st.m_HumanGoalLoopStop;
            for (int g = 0; g < 4; g++)
            {
                int baseIdx = gFirst + 7 * g;
                if (baseIdx + 7 <= first || baseIdx >= end) continue;
                int lo = 7 * g;
                for (int a = 0; a < 3; a++)
                {
                    int idx = baseIdx + a;
                    if (idx >= first && idx < end && curves[idx] != null)
                        values[idx] += (loopStart[lo + a] - loopStop[lo + a]) * phase;
                }
                if (baseIdx + 6 < end && baseIdx + 3 >= first
                    && (curves[baseIdx + 3] != null || curves[baseIdx + 4] != null || curves[baseIdx + 5] != null || curves[baseIdx + 6] != null))
                {
                    var q = new Quaternion(values[baseIdx + 3], values[baseIdx + 4], values[baseIdx + 5], values[baseIdx + 6]);
                    var s = Unit(loopStart, lo + 3);
                    var e = Unit(loopStop, lo + 3);
                    var d = new Quaternion(-e.x, -e.y, -e.z, e.w) * s;
                    float x = d.x * phase, y = d.y * phase, z = d.z * phase, w = d.w;
                    float m = MathF.Sqrt(x * x + y * y + z * z + w * w);
                    if (m >= 1e-12f)
                    {
                        var r = q * new Quaternion(x / m, y / m, z / m, w / m);
                        values[baseIdx + 3] = r.x;
                        values[baseIdx + 4] = r.y;
                        values[baseIdx + 5] = r.z;
                        values[baseIdx + 6] = r.w;
                    }
                }
            }
        }

        void SampleHumanRange(ClipCurve[] curves, float time, float[] values, int first, int end)
        {
            for (int i = first; i < end; i++)
            {
                var c = curves[i];
                values[i] = c != null ? c.Evaluate(time)
                    : i >= HumanClipImport.GoalFirst && i < HumanClipImport.MuscleFirst ? HumanGoalDefault(i)
                    : AnimatorHuman.DefaultValue(i);
            }
        }

        /// <summary>The clip's root motion constants (humanoid clips).</summary>
        internal HumanClipMotion HumanClipMotion
        {
            get
            {
                if (!HasHumanCurves) return null;
                var curves = HumanCurves;
                if (m_HumanClipMotion != null) return m_HumanClipMotion;
                var settings = HumanSettings();
                float start = StartTime, stop = StartTime + length;
                m_HumanClipMotion = HumanClipMotion.Build(SampleHuman, m_HumanPresent, start, stop, settings);
                return m_HumanClipMotion;
            }
        }

        /// <summary>Whether the clip has body curves (RootT, RootQ) and no root node motion
        /// (MotionT, MotionQ): the motion a generic Animator's root takes from it.</summary>
        internal bool HasBodyMotion
        {
            get
            {
                EnsureHumanFlags();
                return m_State.m_HasBodyMotionCached;
            }
        }

        /// <summary>The clip's body curves move <paramref name="animator"/>'s root: it has
        /// <see cref="HasBodyMotion"/> and the Animator no human, whether it plays the clip through
        /// its controller, a controller playable or a clip playable (Unity 6000.0.71f1,
        /// tests/projects/rootcurves).</summary>
        internal bool BodyMovesRoot(Animator animator) => animator.Human == null && HasBodyMotion;

        float[] m_BodyValues { get => m_State.m_BodyValues; set => m_State.m_BodyValues = value; }

        /// <summary>The body's motion at a clip time (<see cref="HumanRootMotion.MotionX"/>: its
        /// position and yaw with the clip's Bake Into Pose and Based Upon settings), in the clip's
        /// units. Only for clips with <see cref="HasBodyMotion"/>.</summary>
        internal (Vector3, Quaternion) BodyMotionPose(float time)
        {
            var values = m_BodyValues ??= new float[HumanClipImport.CurveCount];
            // BodyMotionPose reads RootT/RootQ and (when HeightFromFeet) LeftFoot/RightFoot.
            // Access HumanClipMotion through the property so HumanCurves validates m_Version first.
            var motion = HumanClipMotion;
            int end = motion.HeightFromFeet ? HumanClipImport.GoalFirst + 14 : HumanClipImport.GoalFirst;
            SampleHumanRange(time, values, HumanClipImport.RootFirst, end);
            var present = HumanPresent;
            var body = HumanRootMotion.ReadRoot(values, present);
            var x = HumanRootMotion.MotionX(motion, body.t, body.q, motion.HeightFromFeet ? HumanRootMotion.FeetY(values, body) : 0f);
            return (new Vector3(x.t.x, x.t.y, x.t.z), new Quaternion(x.q.x, x.q.y, x.q.z, x.q.w));
        }

        /// <summary>The clip's settings (AnimationClipSettings, from the model's meta or the
        /// `.anim` file) as the humanoid conversion and root motion read them.</summary>
        HumanClipSettings HumanSettings()
        {
            var settings = HumanClipSettings.Default;
            settings.LoopTime = m_LoopTime;
            settings.LoopBlend = m_LoopBlend;
            settings.CycleOffset = m_CycleOffset;
            settings.LoopBlendOrientation = m_LoopBlendOrientation;
            settings.LoopBlendPositionY = m_LoopBlendPositionY;
            settings.LoopBlendPositionXZ = m_LoopBlendPositionXZ;
            settings.KeepOriginalOrientation = m_KeepOriginalOrientation;
            settings.KeepOriginalPositionY = m_KeepOriginalPositionY;
            settings.KeepOriginalPositionXZ = m_KeepOriginalPositionXZ;
            settings.HeightFromFeet = m_HeightFromFeet;
            settings.Mirror = m_Mirror;
            settings.OrientationOffsetY = m_OrientationOffsetY;
            settings.Level = m_Level;
            settings.PartsOff = m_HumanPartsOff;
            return settings;
        }

                internal override bool TryHumanMotion(out HumanClipMotion motion)
        {
            motion = HasHumanCurves ? HumanClipMotion : null;
            return motion != null;
        }

        internal override bool GetIsHumanMotion() => humanMotion;

        /// <summary>The humanoid curves in m_Curves are mirrored.</summary>
        internal bool m_HumanMirrored { get => m_State.m_HumanMirrored; set => m_State.m_HumanMirrored = value; }

        /// <summary>Converts a Humanoid model's transform curves into muscle curves (once), then
        /// mirrors the humanoid curves of a mirrored clip (again when the setting changes back:
        /// mirroring twice gives the curves back).</summary>
        internal void EnsureHumanCurves()
        {
            ConvertHumanCurves();
            if (m_HumanMirrored == m_Mirror || (HasHumanAvatar && !m_HumanConverted)) return;
            m_HumanMirrored = m_Mirror;
            MirrorHumanCurves();
            if (m_Mirror && !Compat.HumanClipMirroredGoalDefaults) NoteMirroredWithoutFootGoals();
        }

        /// <summary>Reports missing goal defaults for mirrored clips in unmeasured release families.</summary>
        void NoteMirroredWithoutFootGoals()
        {
            bool any = false, left = false, right = false;
            foreach (var c in m_Curves)
            {
                int i = c.Curve != null ? HumanCurveIndexOf(c.Binding) : -1;
                if (i < 0) continue;
                any = true;
                left |= i >= HumanClipImport.GoalFirst && i < HumanClipImport.GoalFirst + 7;
                right |= i >= HumanClipImport.GoalFirst + 7 && i < HumanClipImport.GoalFirst + 14;
            }
            // Only the clip without either foot's goals is measured; one foot's goals alone is not.
            if (any && !(left && right))
                Unbound.Runtime.Stubs.Ignored("AnimationClip mirrored humanoid clip without foot goal curves",
                    "uses unmirrored defaults for the missing goal components in this Unity release family; Foot IK can place the legs differently");
        }

        AnimationClip m_StateMirrored { get => m_State.m_StateMirrored; set => m_State.m_StateMirrored = value; }
        int m_StateMirroredVersion { get => m_State.m_StateMirroredVersion; set => m_State.m_StateMirroredVersion = value; }
        /// <summary>The clip a <see cref="StateMirrored"/> copy plays for.</summary>
        AnimationClip m_StateMirrorSource { get => m_State.m_StateMirrorSource; set => m_State.m_StateMirrorSource = value; }

        /// <summary>The clip as game code sees it: a mirrored state's playback copy stands for the
        /// clip it was made from (events, clip infos, parameter curves).</summary>
        internal AnimationClip Asset => m_StateMirrorSource ?? this;

        /// <summary>The <see cref="StateMirrored"/> copy if one was made, else null (without making one).</summary>
        internal AnimationClip StateMirroredIfMade => m_StateMirrored;

        /// <summary>The humanoid clip as a mirrored Animator state or blend tree child plays it: its
        /// Mirror setting toggled, so a mirrored clip plays unmirrored (measured,
        /// tests/projects/humanoid).</summary>
        internal AnimationClip StateMirrored
        {
            get
            {
                EnsureHumanCurves();
                if (m_StateMirrored != null && m_StateMirroredVersion == m_Version) return m_StateMirrored;
                var clip = Clone();
                // A playback copy, not an object of its own (FindObjectsOfTypeAll, instance IDs).
                Unbound.Runtime.ObjectRegistry.Unregister(clip);
                clip.m_StateMirrorSource = this;
                clip.m_Mirror = !m_Mirror;
                // On an additive layer it adds its difference from the clip's own reference pose,
                // unmirrored (measured for an unmirrored clip and its first frame).
                if (!(m_HasAdditiveReferencePose && m_AdditiveReferencePoseClip != null))
                {
                    clip.m_HasAdditiveReferencePose = true;
                    clip.m_AdditiveReferencePoseClip = this;
                    clip.m_AdditiveReferencePoseTime = m_HasAdditiveReferencePose ? m_AdditiveReferencePoseTime : 0f;
                }
                clip.EnsureHumanCurves();
                m_StateMirrored = clip;
                m_StateMirroredVersion = m_Version;
                return clip;
            }
        }

        /// <summary>Mirror: each humanoid curve plays on its <see cref="HumanClipImport.MirrorCurve"/>,
        /// as a new curve (negated where that says so; measured, tests/projects/humanoid).</summary>
        void MirrorHumanCurves()
        {
            bool changed = false;
            var goalRotations = new int[4];
            for (int k = 0; k < m_Curves.Count; k++)
            {
                var c = m_Curves[k];
                int i = c.Curve != null ? HumanCurveIndexOf(c.Binding) : -1;
                if (i < 0) continue;
                if (i >= HumanClipImport.GoalFirst && i < HumanClipImport.MuscleFirst && (i - HumanClipImport.GoalFirst) % 7 >= 3)
                    goalRotations[(i - HumanClipImport.GoalFirst) / 7]++;
                var mirrored = MirroredHumanCurve(c, i);
                if (ReferenceEquals(mirrored, c)) continue;
                m_Curves[k] = mirrored;
                changed = true;
            }
            if (changed) m_Version++;
            // A goal rotation's components trade places: one without all four curves mixes in defaults.
            if (!Compat.HumanClipMirroredGoalDefaults && Array.Exists(goalRotations, n => n != 0 && n != 4))
                Unbound.Runtime.Stubs.Ignored("AnimationClip mirrored humanoid goal rotation without all four curves",
                    "a mirrored humanoid clip's goal rotation with some of its curves takes the defaults for the others before mirroring (not measured)");
        }

        /// <summary>A humanoid curve mirrored: the curve of the other side's name, negated where
        /// the mirror flips it; the curve itself when it mirrors onto itself unchanged.</summary>
        /// <param name="index">The curve's index among the humanoid curves.</param>
        static ClipCurve MirroredHumanCurve(ClipCurve c, int index)
        {
            int j = HumanClipImport.MirrorCurve[index];
            if (j == index) return c;
            float sign = j < 0 ? -1f : 1f;
            if (j < 0) j = ~j;
            var keys = c.Curve.keys;
            for (int n = 0; n < keys.Length; n++) keys[n] = AnimationCurve.Negated(keys[n], sign);
            return new ClipCurve
            {
                Binding = c.Binding.WithAttribute(HumanClipImport.CurveNames[j]),
                Curve = new AnimationCurve(keys) { preWrapMode = c.Curve.preWrapMode, postWrapMode = c.Curve.postWrapMode },
            };
        }

        /// <summary>The index of a stored curve among the humanoid curves, or -1.</summary>
        static int HumanCurveIndex(ClipCurve c) =>
            c.Curve != null ? HumanCurveIndexOf(c.Binding) : -1;

        /// <summary>The clip's float curves as the Editor's curve queries show them: a clip with
        /// the Mirror setting shows its curves as imported, not mirrored, after it has played
        /// mirrored (tests/projects/humanoid tdof.curves, the clip named Mirror). Mirroring a
        /// curve twice gives it back, so the stored mirrored curves are mirrored again for the
        /// view. Before the clip plays the stored curves are the imported ones.</summary>
        internal List<ClipCurve> CurvesAsImported()
        {
            ConvertHumanCurves();
            if (!m_HumanMirrored) return m_Curves;
            var view = new List<ClipCurve>(m_Curves.Count);
            foreach (var c in m_Curves)
            {
                int i = HumanCurveIndex(c);
                view.Add(i < 0 ? c : MirroredHumanCurve(c, i));
            }
            return view;
        }

        /// <summary>One curve of <see cref="CurvesAsImported"/> by its path, name and type, or
        /// null: a mirrored clip's is found under its mirror name and only that one is mirrored
        /// back.</summary>
        internal ClipCurve CurveAsImported(string path, string attribute, Type type)
        {
            ConvertHumanCurves();
            foreach (var c in m_Curves)
            {
                if (c.Binding.Path != path) continue;
                int i = m_HumanMirrored ? HumanCurveIndex(c) : -1;
                if (i < 0)
                {
                    if (c.Binding.Attribute == attribute && c.Binding.ResolveType() == type) return c;
                    continue;
                }
                int j = HumanClipImport.MirrorCurve[i];
                if (HumanClipImport.CurveNames[j < 0 ? ~j : j] == attribute && c.Binding.ResolveType() == type) return MirroredHumanCurve(c, i);
            }
            return null;
        }

        /// <summary>Puts the stored curves back as imported before they are edited: a clip that
        /// has played mirrored holds its curves mirrored, and an edit names the imported ones
        /// (what the curve queries show). The next use mirrors them again.</summary>
        internal void RestoreImportedCurves()
        {
            if (!m_HumanMirrored) return;
            MirrorHumanCurves();
            m_HumanMirrored = false;
        }

        /// <summary>A humanoid motion or body curve (MotionT/MotionQ, RootT/RootQ): loop pose moves
        /// the body relative to the motion instead (<see cref="HumanClipMotion.LoopBlendX"/>), not
        /// these curves' raw values.</summary>
        static bool IsHumanBodyCurve(ClipCurve c)
        {
            int i = HumanCurveIndexOf(c.Binding);
            return i >= 0 && i < HumanClipImport.GoalFirst;
        }

        /// <summary>Whether a Humanoid model clip keeps the given transform channel of a transform
        /// that is not a bone of the human skeleton (<see cref="m_HumanTransformPaths"/>).</summary>
        bool KeepsTransformCurves(string path, int channelBit = 7)
        {
            if (m_HumanTransformPaths == null) return true;
            if (!m_HumanTransformPaths.Contains(path)) return false;
            return m_HumanTransformChannels == null
                || !m_HumanTransformChannels.TryGetValue(path, out int mask)
                || (mask & channelBit) != 0;
        }

        /// <summary>Converts a Humanoid model's transform curves into muscle curves (once).</summary>
        internal void ConvertHumanCurves()
        {
            if (m_HumanConverted || !HasHumanAvatar) return;
            m_HumanConverted = true;
            ConvertHumanCurvesOnce();
        }

        // Separate from the per-sample guard above: its lambdas capture locals, whose closure
        // would otherwise be allocated on every call.
        void ConvertHumanCurvesOnce()
        {
            AvatarConstant constant = null;
            string avatarName = null;
            if (m_ClipAvatar != null)
            {
                avatarName = m_ClipAvatar.Name;
                constant = m_ClipAvatar.Build();
            }
            if ((constant == null || !constant.IsHuman) && m_HumanAvatar != null)
            {
                avatarName = m_HumanAvatar.name;
                constant = m_HumanAvatar.Constant;
            }
            if (constant == null || !constant.IsHuman)
            {
                Debug.LogWarning($"AnimationClip '{name}': its avatar '{avatarName}' is not a valid human; the clip keeps its transform curves");
                return;
            }
            var skel = constant.AvatarSkeleton;
            // The transform curves per avatar node: position (3), rotation (4), scale (3).
            var position = new Dictionary<int, AnimationCurve[]>();
            var rotation = new Dictionary<int, AnimationCurve[]>();
            var scale = new Dictionary<int, AnimationCurve[]>();
            float start = float.MaxValue, stop = float.MinValue;
            var kept = new List<ClipCurve>();
            foreach (var c in m_Curves)
            {
                var b = c.Binding;
                int node = b.ClassId == EngineTypes.TransformId && c.Curve != null ? skel.FindNode(HashedBindings.Crc32(b.Path)) : -1;
                Dictionary<int, AnimationCurve[]> group = null;
                int component = -1, width = 3;
                if (node >= 0)
                {
                    var a = b.Attribute;
                    if (a.StartsWith("m_LocalPosition.", StringComparison.Ordinal)) group = position;
                    else if (a.StartsWith("m_LocalRotation.", StringComparison.Ordinal)) { group = rotation; width = 4; }
                    else if (a.StartsWith("m_LocalScale.", StringComparison.Ordinal)) group = scale;
                    if (group != null) component = "xyzw".IndexOf(a[a.Length - 1]);
                }
                if (group == null || component < 0)
                {
                    // Curves of other kinds stay; a transform outside the avatar's skeleton
                    // keeps its animated curves like any transform that is not a human bone.
                    int bit = b.Attribute.StartsWith("m_LocalPosition.", StringComparison.Ordinal) ? 1
                        : b.Attribute.StartsWith("m_LocalRotation.", StringComparison.Ordinal) ? 2
                        : b.Attribute.StartsWith("m_LocalScale.", StringComparison.Ordinal) ? 4 : 7;
                    if (b.ClassId != EngineTypes.TransformId || KeepsTransformCurves(b.Path, bit)) kept.Add(c);
                    continue;
                }
                if (!group.TryGetValue(node, out var curves)) group[node] = curves = new AnimationCurve[width];
                curves[component] = c.Curve;
                int n = c.Curve.length;
                if (n > 0)
                {
                    start = Math.Min(start, c.Curve[0].time);
                    stop = Math.Max(stop, c.Curve[n - 1].time);
                }
                // Curves of the human skeleton's nodes become muscle curves; of the others, the
                // channels the take animates and the clip's mask leaves on stay.
                int channelBit = group == position ? 1 : group == rotation ? 2 : 4;
                if (constant.HumanSkeletonReverseIndexArray[node] < 0 && KeepsTransformCurves(b.Path, channelBit)) kept.Add(c);
            }
            if (!(start <= stop) || !float.IsFinite(start) || !float.IsFinite(stop)) return;
            // The samples span the curves' keys, stepping on the take's times from the clip's
            // start (see HumanClipImport.SampleTimes). For some counts the span, divided by the
            // frame length, rounds past the count, and there is one sample more: 31 frames at 30
            // a second are sampled 33 times (tests/projects/modelclips HumanLong; other lengths in
            // HumanClipSampleRangeTests).
            HumanClipImport.SampleTimesWithTake(start, stop, m_SampleRate, 1, m_TakeStart, out var times, out var takeTimes);
            var settings = HumanSettings();
            var curvesOut = HumanClipImport.Convert(constant, times, (frame, time, pose) =>
            {
                foreach (var (node, c) in position) pose.X[node].t = Sample(c, time, pose.X[node].t);
                foreach (var (node, c) in scale) pose.X[node].s = Sample(c, time, pose.X[node].s);
                foreach (var (node, c) in rotation)
                {
                    var q = pose.X[node].q;
                    var v = new F4(c[0]?.Evaluate(time) ?? q.x, c[1]?.Evaluate(time) ?? q.y, c[2]?.Evaluate(time) ?? q.z, c[3]?.Evaluate(time) ?? q.w);
                    pose.X[node].q = HumanClipImport.NormalizeCurveQ(v);
                }
            }, settings, applyOffset: !m_HasHumanClipRange);
            // A sample after the last key shapes that key's slope (the mean of the slopes on
            // both sides, the far one flat) and gives no key itself.
            int inRange = times.Length;
            while (inRange > 0 && times[inRange - 1] > stop) inRange--;
            curvesOut.Keep(inRange);
            if (inRange < takeTimes.Length) Array.Resize(ref takeTimes, inRange);
            if (m_HasHumanClipRange)
            {
                var slicedKept = new List<ClipCurve>(kept.Count);
                foreach (var c in kept)
                {
                    if (c.Binding.ClassId == EngineTypes.TransformId && c.Curve != null)
                    {
                        var srcKeys = c.Curve.keys;
                        for (int k = 0; k < srcKeys.Length; k++) srcKeys[k].time += m_TakeStart;
                        var clipped = HumanClipImport.ClipKeyframes(srcKeys, m_HumanClipStart, m_HumanClipEnd);
                        if (clipped.Length > 0)
                            slicedKept.Add(new ClipCurve { Binding = c.Binding, Curve = new AnimationCurve(clipped) });
                    }
                    else
                    {
                        slicedKept.Add(c);
                    }
                }
                m_Curves = slicedKept;
            }
            else
            {
                m_Curves = kept;
            }
            var keptKeys = m_HumanKeyReduction > 0f ? new List<int>() : null;
            for (int i = 0; i < HumanClipImport.CurveCount; i++)
            {
                var values = curvesOut.Values[i];
                if (values == null) continue;
                if (i >= HumanClipImport.TDoFFirst && !HumanClipImport.KeepsTDoFCurve(values)) continue;
                // Reduce on the full take first (matching Unity 6000.0.71f1, tests/projects/humanpartial
                // PartialReduced/PartialOptimal), then slice to the partial clip's take range and wrap
                // body muscles into [-pi, pi].
                var keys = HumanClipReduction.Keys(
                    m_HasHumanClipRange ? takeTimes : curvesOut.Times,
                    values, curvesOut.Slopes[i], 1f / m_SampleRate,
                    m_HumanKeyReduction, keptKeys);
                if (m_HasHumanClipRange)
                {
                    keys = HumanClipImport.ClipKeyframes(keys, m_HumanClipStart, m_HumanClipEnd);
                    if (keys.Length == 0) continue;
                    if (i >= HumanClipImport.MuscleFirst && i < HumanClipImport.LeftHandFirst)
                        HumanClipImport.OffsetKeyframes(constant.Human, i - HumanClipImport.MuscleFirst, keys);
                }
                m_Curves.Add(new ClipCurve
                {
                    Binding = new CurveBinding { Path = "", Attribute = HumanClipImport.CurveNames[i], ClassId = AnimatorClassId },
                    Curve = new AnimationCurve(keys),
                });
            }
            // The clip ends at its last key or event: its muscle curves' (stepping from the
            // clip's start, 0.99999994 for frames 1 to 31 of a take at 30 a second), the
            // transform curves' it keeps (their rotations and scales end at 1.00000012 there),
            // its parameter curves' and its events' (placed on the range's span, 1 there).
            // Matches the Unity 6000.0.71f1 Editor, tests/projects/modelclips keys.HumanLate
            // (0.99999994), ends.HumanTwistLate (1.00000012), ends.HumanLateEvents and
            // ends.HumanLateCurve (an event and a parameter key at 1: 1).
            if (m_HasRange)
            {
                float last = float.NegativeInfinity;
                foreach (var c in m_Curves)
                    if (c.Curve != null && c.Curve.length > 0) last = Math.Max(last, c.Curve[c.Curve.length - 1].time);
                foreach (var e in m_Events) last = Math.Max(last, e.m_Time);
                if (last > 0f) m_StopTime = m_StartTime + last;
            }
            m_Version++;
        }

        static F4 Sample(AnimationCurve[] c, float time, F4 rest) =>
            new F4(c[0]?.Evaluate(time) ?? rest.x, c[1]?.Evaluate(time) ?? rest.y, c[2]?.Evaluate(time) ?? rest.z, 0f);
    }
}
