using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>
    /// Edits of animator controllers and of the objects they play. Each edit takes the next version;
    /// a controller whose objects changed after its graph was built compiles again.
    /// </summary>
    internal static class ControllerEdits
    {
        internal static int Version;
        internal static int Next() => ++Version;
    }

    internal struct ChildMotionData
    {
        internal Motion motion;
        internal float threshold;
        internal Vector2 position;
        internal float timeScale;
        internal float cycleOffset;
        internal string directBlendParameter;
        internal bool mirror;
    }

    /// <summary>Extracts runtime animator model data from runtime or Editor objects without adding
    /// non-Unity interfaces to <c>UnityEditor.Animations.*</c> types.</summary>
    internal static class AnimatorModelAdapters
    {
        internal static Func<Object, AnimatorStateMachineData> ExtractStateMachine =
            static o => (o as RuntimeAnimatorStateMachine)?.Data;
        internal static Func<Object, AnimatorStateData> ExtractState =
            static o => (o as RuntimeAnimatorState)?.Data;
        internal static Func<Object, AnimatorTransitionData> ExtractTransition =
            static o => (o as RuntimeAnimatorStateTransition)?.Data ?? (o as RuntimeAnimatorTransition)?.Data;
        internal static Func<Motion, BlendTreeData> ExtractBlendTree =
            static m => (m as RuntimeBlendTree)?.Data;
        internal static Action<RuntimeAnimatorController> SyncController;
    }

    internal sealed class AnimatorStateMachineData
    {
        internal readonly Object Owner;
        internal readonly List<AnimatorStateData> States = new List<AnimatorStateData>();
        internal readonly List<AnimatorStateMachineData> Machines = new List<AnimatorStateMachineData>();
        internal readonly List<AnimatorTransitionData> AnyStateTransitions = new List<AnimatorTransitionData>();
        internal readonly List<AnimatorTransitionData> EntryTransitions = new List<AnimatorTransitionData>();
        internal readonly List<(AnimatorStateMachineData Source, List<AnimatorTransitionData> Transitions)> MachineTransitions =
            new List<(AnimatorStateMachineData, List<AnimatorTransitionData>)>();
        internal readonly List<StateMachineBehaviour> Behaviours = new List<StateMachineBehaviour>();
        internal AnimatorStateData DefaultState;

        internal AnimatorStateMachineData(Object owner) => Owner = owner;

        internal string Name
        {
            get => Owner != null ? Owner.m_Name : "";
            set { if (Owner != null) Owner.m_Name = value; }
        }

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            States.Clear();
            foreach (var entry in body.Get("m_ChildStates")?.Seq() ?? Array.Empty<YNode>())
            {
                if (AnimatorModelAdapters.ExtractState(RuntimeAnimatorController.Resolve<Object>(resolver, entry.Ref("m_State"))) is AnimatorStateData sd)
                    States.Add(sd);
            }
            Machines.Clear();
            foreach (var entry in body.Get("m_ChildStateMachines")?.Seq() ?? Array.Empty<YNode>())
            {
                if (AnimatorModelAdapters.ExtractStateMachine(RuntimeAnimatorController.Resolve<Object>(resolver, entry.Ref("m_StateMachine"))) is AnimatorStateMachineData md)
                    Machines.Add(md);
            }
            AnyStateTransitions.Clear();
            foreach (var item in body.Get("m_AnyStateTransitions")?.Seq() ?? Array.Empty<YNode>())
            {
                if (AnimatorModelAdapters.ExtractTransition(RuntimeAnimatorController.Resolve<Object>(resolver, item.AsRef())) is AnimatorTransitionData td)
                    AnyStateTransitions.Add(td);
            }
            EntryTransitions.Clear();
            foreach (var item in body.Get("m_EntryTransitions")?.Seq() ?? Array.Empty<YNode>())
            {
                if (AnimatorModelAdapters.ExtractTransition(RuntimeAnimatorController.Resolve<Object>(resolver, item.AsRef())) is AnimatorTransitionData td)
                    EntryTransitions.Add(td);
            }
            MachineTransitions.Clear();
            if (body.Get("m_StateMachineTransitions") is YNode map)
            {
                foreach (var pair in map.Seq())
                {
                    var key = pair.Get("first");
                    var val = pair.Get("second");
                    if (key == null || val == null) continue;
                    var src = AnimatorModelAdapters.ExtractStateMachine(RuntimeAnimatorController.Resolve<Object>(resolver, key.AsRef()));
                    if (src == null) continue;
                    var list = new List<AnimatorTransitionData>();
                    foreach (var t in val.Seq())
                        if (AnimatorModelAdapters.ExtractTransition(RuntimeAnimatorController.Resolve<Object>(resolver, t.AsRef())) is AnimatorTransitionData td)
                            list.Add(td);
                    MachineTransitions.Add((src, list));
                }
            }
            Behaviours.Clear();
            foreach (var item in body.Get("m_StateMachineBehaviours")?.Seq() ?? Array.Empty<YNode>())
                if (RuntimeAnimatorController.Resolve<StateMachineBehaviour>(resolver, item.AsRef()) is StateMachineBehaviour smb)
                    Behaviours.Add(smb);
            DefaultState = AnimatorModelAdapters.ExtractState(RuntimeAnimatorController.Resolve<Object>(resolver, body.Ref("m_DefaultState")));
        }
    }

    internal sealed class AnimatorStateData
    {
        internal readonly Object Owner;
        internal float Speed = 1f;
        internal float CycleOffset;
        internal readonly List<AnimatorTransitionData> Transitions = new List<AnimatorTransitionData>();
        internal readonly List<StateMachineBehaviour> Behaviours = new List<StateMachineBehaviour>();
        internal bool IKOnFeet;
        internal bool WriteDefaults = true;
        internal bool Mirror;
        internal string Tag = "";
        internal Motion Motion;
        internal string SpeedParameter;
        internal string CycleOffsetParameter;
        internal string TimeParameter;
        internal string MirrorParameter;

        internal AnimatorStateData(Object owner) => Owner = owner;

        internal string Name
        {
            get => Owner != null ? Owner.m_Name : "";
            set { if (Owner != null) Owner.m_Name = value; }
        }

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            Speed = body.Float("m_Speed", 1f);
            CycleOffset = body.Float("m_CycleOffset");
            Transitions.Clear();
            foreach (var t in body.Get("m_Transitions")?.Seq() ?? Array.Empty<YNode>())
                if (AnimatorModelAdapters.ExtractTransition(RuntimeAnimatorController.Resolve<Object>(resolver, t.AsRef())) is AnimatorTransitionData td)
                    Transitions.Add(td);
            Behaviours.Clear();
            foreach (var b in body.Get("m_StateMachineBehaviours")?.Seq() ?? Array.Empty<YNode>())
                if (RuntimeAnimatorController.Resolve<StateMachineBehaviour>(resolver, b.AsRef()) is StateMachineBehaviour smb)
                    Behaviours.Add(smb);
            IKOnFeet = body.Bool("m_IKOnFeet");
            WriteDefaults = body.Bool("m_WriteDefaultValues", true);
            Mirror = body.Bool("m_Mirror");
            Tag = body.Str("m_Tag");
            var motionRef = body.Ref("m_Motion");
            Motion = RuntimeAnimatorController.Resolve<Motion>(resolver, motionRef);
            if (Motion == null && !motionRef.IsNull) MissingMotion.Report(motionRef, $"state '{Name}'");
            SpeedParameter = body.Bool("m_SpeedParameterActive") ? body.Str("m_SpeedParameter") : null;
            CycleOffsetParameter = body.Bool("m_CycleOffsetParameterActive") ? body.Str("m_CycleOffsetParameter") : null;
            TimeParameter = body.Bool("m_TimeParameterActive") ? body.Str("m_TimeParameter") : null;
            MirrorParameter = body.Bool("m_MirrorParameterActive") ? body.Str("m_MirrorParameter") : null;
        }
    }

    internal sealed class AnimatorTransitionData
    {
        internal readonly Object Owner;
        internal readonly List<(int Mode, string Parameter, float Threshold)> Conditions =
            new List<(int, string, float)>();
        internal AnimatorStateData DstState;
        internal AnimatorStateMachineData DstStateMachine;
        internal bool IsExit;
        internal bool Solo;
        internal bool Mute;
        internal float Duration;
        internal float Offset;
        internal float ExitTime = 0.75f;
        internal bool HasExitTime;
        internal bool HasFixedDuration = true;
        internal int InterruptionSource;
        internal bool OrderedInterruption = true;
        internal bool CanTransitionToSelf = true;

        internal AnimatorTransitionData(Object owner) => Owner = owner;

        internal string Name
        {
            get => Owner != null ? Owner.m_Name : "";
            set { if (Owner != null) Owner.m_Name = value; }
        }

        internal void ReadSerialized(YNode body, IReferenceResolver resolver, bool isStateTransition)
        {
            Conditions.Clear();
            foreach (var c in body.Get("m_Conditions")?.Seq() ?? Array.Empty<YNode>())
                Conditions.Add((c.Int("m_ConditionMode"), c.Str("m_ConditionEvent"), c.Float("m_EventTreshold")));
            DstState = AnimatorModelAdapters.ExtractState(RuntimeAnimatorController.Resolve<Object>(resolver, body.Ref("m_DstState")));
            DstStateMachine = AnimatorModelAdapters.ExtractStateMachine(RuntimeAnimatorController.Resolve<Object>(resolver, body.Ref("m_DstStateMachine")));
            IsExit = body.Bool("m_IsExit");
            Solo = body.Bool("m_Solo");
            Mute = body.Bool("m_Mute");
            if (isStateTransition)
            {
                Duration = body.Float("m_TransitionDuration");
                Offset = body.Float("m_TransitionOffset");
                ExitTime = body.Float("m_ExitTime", 0.75f);
                HasExitTime = body.Bool("m_HasExitTime");
                HasFixedDuration = body.Bool("m_HasFixedDuration", true);
                InterruptionSource = body.Int("m_InterruptionSource");
                OrderedInterruption = body.Bool("m_OrderedInterruption", true);
                CanTransitionToSelf = body.Bool("m_CanTransitionToSelf", true);
            }
        }
    }

    internal sealed class BlendTreeData
    {
        const string k_DefaultParameter = "Blend";

        internal readonly Motion Owner;
        internal readonly List<ChildMotionData> Children = new List<ChildMotionData>();
        internal string Parameter = k_DefaultParameter;
        internal string ParameterY = k_DefaultParameter;
        /// <summary>0 Simple1D, 1 SimpleDirectional2D, 2 FreeformDirectional2D, 3 FreeformCartesian2D, 4 Direct.</summary>
        internal int BlendType;
        internal bool NormalizedBlendValues;
        internal bool UseAutomaticThresholds = true;
        internal float MinThreshold;
        internal float MaxThreshold = 1f;
        internal int m_EditStamp;

        int m_Order1DStamp = -1, m_Order1DCount = -1;
        int[] m_Order1D;
        int m_DirCacheStamp = -1, m_DirCacheCount = -1;
        int m_DirCenter = -1;
        int[] m_DirIndices;
        double[] m_DirAngles;

        internal BlendTreeData(Motion owner) => Owner = owner;

        internal void InvalidateCaches()
        {
            m_Order1DStamp = -1;
            m_DirCacheStamp = -1;
        }

        internal int[] Order1D()
        {
            int n = Children.Count;
            if (m_Order1D != null && m_Order1DStamp == m_EditStamp && m_Order1DCount == n)
                return m_Order1D;
            var order = new int[n];
            for (int i = 0; i < n; i++) order[i] = i;
            Array.Sort(order, (a, b) => Children[a].threshold.CompareTo(Children[b].threshold));
            m_Order1D = order;
            m_Order1DStamp = m_EditStamp;
            m_Order1DCount = n;
            return order;
        }

        internal void SimpleDirectionalCache(out int center, out int[] directions, out double[] angles)
        {
            int n = Children.Count;
            if (m_DirIndices != null && m_DirCacheStamp == m_EditStamp && m_DirCacheCount == n)
            {
                center = m_DirCenter;
                directions = m_DirIndices;
                angles = m_DirAngles;
                return;
            }
            int c = -1;
            int dirCount = 0;
            for (int i = 0; i < n; i++)
                if (Children[i].position.sqrMagnitude < 1e-12f) c = i; else dirCount++;
            var dirs = dirCount == 0 ? Array.Empty<int>() : new int[dirCount];
            var angs = dirCount == 0 ? Array.Empty<double>() : new double[dirCount];
            int k = 0;
            for (int i = 0; i < n; i++)
            {
                var pos = Children[i].position;
                if (pos.sqrMagnitude < 1e-12f) continue;
                dirs[k] = i;
                angs[k] = Math.Atan2(pos.y, pos.x);
                k++;
            }
            if (dirCount > 1) Array.Sort(angs, dirs);
            m_DirCenter = center = c;
            m_DirIndices = directions = dirs;
            m_DirAngles = angles = angs;
            m_DirCacheStamp = m_EditStamp;
            m_DirCacheCount = n;
        }

        internal float GetAverageDuration()
        {
            float sum = 0f;
            int count = 0;
            Clips(this, new HashSet<BlendTreeData>(), ref sum, ref count);
            return count == 0 ? 0f : sum / count;

            static void Clips(BlendTreeData tree, HashSet<BlendTreeData> seen, ref float sum, ref int count)
            {
                if (!seen.Add(tree)) return;
                foreach (var child in tree.Children)
                {
                    if (AnimatorModelAdapters.ExtractBlendTree(child.motion) is BlendTreeData nested)
                        Clips(nested, seen, ref sum, ref count);
                    else if (child.motion is AnimationClip clip && clip != null && !clip.legacy)
                    {
                        sum += clip.averageDuration;
                        count++;
                    }
                }
            }
        }

        internal (Vector3 Speed, float AngularSpeed, float ApparentSpeed) GetMotionStats()
        {
            var speedSum = Vector3.zero;
            float angularSum = 0f, apparentSum = 0f;
            int count = 0;
            Accumulate(this, new HashSet<BlendTreeData>(), ref speedSum, ref angularSum, ref apparentSum, ref count);
            if (count == 0) return (Vector3.zero, 0f, 0f);
            float inv = 1f / count;
            return (new Vector3(speedSum.x * inv, speedSum.y * inv, speedSum.z * inv), angularSum * inv, apparentSum * inv);

            static void Accumulate(BlendTreeData tree, HashSet<BlendTreeData> seen, ref Vector3 speedSum,
                ref float angularSum, ref float apparentSum, ref int count)
            {
                if (!seen.Add(tree)) return;
                foreach (var child in tree.Children)
                {
                    if (AnimatorModelAdapters.ExtractBlendTree(child.motion) is BlendTreeData nested)
                        Accumulate(nested, seen, ref speedSum, ref angularSum, ref apparentSum, ref count);
                    else if (child.motion is AnimationClip clip && clip != null && !clip.legacy)
                    {
                        var (s, ang, app) = clip.GetMotionStats();
                        speedSum += s;
                        angularSum += ang;
                        apparentSum += app;
                        count++;
                    }
                }
            }
        }

        internal bool GetIsLooping()
        {
            foreach (var c in Children)
                if (c.motion == null || !c.motion.isLooping) return false;
            return true;
        }

        internal bool GetIsHumanMotion()
        {
            foreach (var c in Children)
                if (c.motion == null || !c.motion.isHumanMotion) return false;
            return true;
        }

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            Children.Clear();
            foreach (var c in body.Get("m_Childs")?.Seq() ?? Array.Empty<YNode>())
            {
                var reference = c.Ref("m_Motion");
                var resolved = RuntimeAnimatorController.Resolve<Motion>(resolver, reference);
                if (resolved == null && !reference.IsNull) MissingMotion.Report(reference, $"blend tree '{Owner?.m_Name}'");
                Children.Add(new ChildMotionData
                {
                    motion = resolved,
                    threshold = c.Float("m_Threshold"),
                    position = c.Vector2("m_Position"),
                    timeScale = c.Float("m_TimeScale", 1f),
                    cycleOffset = c.Float("m_CycleOffset"),
                    mirror = c.Bool("m_Mirror"),
                    directBlendParameter = c.Str("m_DirectBlendParameter"),
                });
            }
            Parameter = body.Str("m_BlendParameter");
            ParameterY = body.Str("m_BlendParameterY");
            BlendType = body.Int("m_BlendType");
            NormalizedBlendValues = body.Bool("m_NormalizedBlendValues");
            UseAutomaticThresholds = body.Bool("m_UseAutomaticThresholds", true);
            MinThreshold = body.Float("m_MinThreshold");
            MaxThreshold = body.Float("m_MaxThreshold", 1f);
            InvalidateCaches();
        }
    }

    // Standalone runtime asset classes used when UnityEditor.CoreModule is absent (e.g. Android/iOS)
    // and by CompiledController for player AssetBundle controllers.
    [ClassId(1107)]
    internal sealed class RuntimeAnimatorStateMachine : Object
    {
        internal readonly AnimatorStateMachineData Data;
        public RuntimeAnimatorStateMachine() => Data = new AnimatorStateMachineData(this);
        internal void ReadSerialized(YNode body, IReferenceResolver resolver) => Data.ReadSerialized(body, resolver);
    }

    [ClassId(1102)]
    internal sealed class RuntimeAnimatorState : Object
    {
        internal readonly AnimatorStateData Data;
        public RuntimeAnimatorState() => Data = new AnimatorStateData(this);
        internal void ReadSerialized(YNode body, IReferenceResolver resolver) => Data.ReadSerialized(body, resolver);
    }

    [ClassId(1101)]
    internal sealed class RuntimeAnimatorStateTransition : Object
    {
        internal readonly AnimatorTransitionData Data;
        public RuntimeAnimatorStateTransition() => Data = new AnimatorTransitionData(this);
        internal void ReadSerialized(YNode body, IReferenceResolver resolver) => Data.ReadSerialized(body, resolver, isStateTransition: true);
    }

    [ClassId(1109)]
    internal sealed class RuntimeAnimatorTransition : Object
    {
        internal readonly AnimatorTransitionData Data;
        public RuntimeAnimatorTransition() => Data = new AnimatorTransitionData(this);
        internal void ReadSerialized(YNode body, IReferenceResolver resolver) => Data.ReadSerialized(body, resolver, isStateTransition: false);
    }

    [ClassId(206)]
    internal sealed class RuntimeBlendTree : Motion
    {
        internal readonly BlendTreeData Data;
        public RuntimeBlendTree() => Data = new BlendTreeData(this);
        internal void ReadSerialized(YNode body, IReferenceResolver resolver) => Data.ReadSerialized(body, resolver);
        internal override float GetAverageDuration() => Data.GetAverageDuration();
        internal override (Vector3 Speed, float AngularSpeed, float ApparentSpeed) GetMotionStats() => Data.GetMotionStats();
        internal override bool GetIsLooping() => Data.GetIsLooping();
        internal override bool GetIsHumanMotion() => Data.GetIsHumanMotion();
    }
}

namespace UnityEngine
{
    /// <summary>A component that names clips it plays (AnimationUtility.GetAnimationClips lists them).</summary>
    public partial interface IAnimationClipSource
    {
        void GetAnimationClips(System.Collections.Generic.List<AnimationClip> results);
    }
}
