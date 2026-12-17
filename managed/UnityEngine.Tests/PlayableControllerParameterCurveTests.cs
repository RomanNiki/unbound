using System.Collections.Generic;
using System.Linq;
using Unbound.Runtime;
using Unbound.Tests;
using UnityEngine.Animations;
using UnityEngine.Playables;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>
    /// Clip curves named after a controller parameter, played by an AnimatorControllerPlayable on an
    /// Animator, and Animation.SyncLayer. Documented (6000.0 Scripting API) and measured in
    /// tests/projects/animrest (playablecurve.*, synclayer.*): IsParameterControlledByCurve returns
    /// false before the playable has been bound/evaluated, true while playing and after the Animator
    /// swaps its controller; SyncLayer synchronizes layer time and speed without an Unbound notice.
    /// Outer graph mixers, multi-Animator graphs, SyncLayer persistence/Once/negative speeds and
    /// thread enforcement are measured in tests/projects/animsynccurve (6000.0.71f1). Created
    /// objects and graphs are destroyed in <see cref="Dispose"/>, which also fails on unexpected
    /// warnings.
    /// </summary>
    [Collection("Animation")]
    public class PlayableControllerParameterCurveTests : System.IDisposable
    {
        readonly List<string> m_Logs = new List<string>();
        readonly List<string> m_Expected = new List<string>();
        readonly List<Object> m_Created = new List<Object>();
        readonly List<PlayableGraph> m_Graphs = new List<PlayableGraph>();
        readonly ILogger m_Logger = Debug.unityLogger;
        readonly ILogHandler m_PreviousHandler;
        readonly bool m_PreviousLogEnabled;
        readonly LogType m_PreviousFilter;

        public PlayableControllerParameterCurveTests()
        {
            m_PreviousHandler = m_Logger.logHandler;
            m_PreviousLogEnabled = m_Logger.logEnabled;
            m_PreviousFilter = m_Logger.filterLogType;
            m_Logger.logHandler = new CaptureHandler(m_PreviousHandler, m_Logs);
            m_Logger.logEnabled = true;
            m_Logger.filterLogType = LogType.Log;
        }

        sealed class CaptureHandler : ILogHandler
        {
            readonly ILogHandler m_Inner;
            readonly List<string> m_Logs;

            internal CaptureHandler(ILogHandler inner, List<string> logs)
            {
                m_Inner = inner;
                m_Logs = logs;
            }

            public void LogFormat(LogType type, Object context, string format, params object[] args)
            {
                if (type != LogType.Log)
                {
                    string message = args == null || args.Length == 0 ? format
                        : string.Format(System.Globalization.CultureInfo.InvariantCulture, format, args);
                    m_Logs.Add($"{type}: {message}");
                }
                m_Inner.LogFormat(type, context, format, args);
            }

            public void LogException(System.Exception exception, Object context)
            {
                if (exception != null) m_Logs.Add($"Exception: {exception}");
                m_Inner.LogException(exception, context);
            }
        }

        public void Dispose()
        {
            try
            {
                foreach (var g in m_Graphs)
                    if (g.IsValid()) g.Destroy();
                foreach (var o in m_Created)
                    if (o != null) Object.DestroyImmediate(o);
            }
            finally
            {
                m_Logger.logHandler = m_PreviousHandler;
                m_Logger.logEnabled = m_PreviousLogEnabled;
                m_Logger.filterLogType = m_PreviousFilter;
            }
            var unexpected = m_Logs.FindAll(l => !m_Expected.Exists(e => l.Contains(e)));
            Assert.True(unexpected.Count == 0, string.Join("\n", unexpected));
        }

        T Keep<T>(T o) where T : Object
        {
            m_Created.Add(o);
            return o;
        }

        PlayableGraph Graph(string name)
        {
            var g = PlayableGraph.Create(name);
            m_Graphs.Add(g);
            return g;
        }

        static int Hits(string member) => Stubs.HitReport().FirstOrDefault(h => h.Key == member).Value;

        // ------------------------------------------------------------------ fixtures

        static LoadedFile Load(string yaml) =>
            ObjectGraphBuilder.Build(UnityYaml.Parse(yaml), "test.asset", null, ObjectGraphBuilder.Kind.Asset, null);

        /// <summary>A fresh locomotion controller: floats Speed (default 0.5), bool Run, trigger
        /// Jump; it rests in Idle (Run and Jump stay false). Its clips drive no parameter.</summary>
        static RuntimeAnimatorController Locomotion() => (RuntimeAnimatorController)Load(AnimationFixtures.Locomotion).Objects[9100000];

        /// <summary>A fresh locomotion controller whose Idle clip also has an Animator curve Speed
        /// (constant <paramref name="value"/>, 0.8 by default): the clip curve of its float
        /// parameter Speed.</summary>
        static RuntimeAnimatorController SpeedCurveController(out AnimationClip idle, float value = 0.8f)
        {
            var file = Load(AnimationFixtures.Locomotion);
            idle = (AnimationClip)file.Objects[7400001];
            idle.m_Curves.Add(new ClipCurve
            {
                Binding = new CurveBinding { Path = "", Attribute = "Speed", ClassId = 95 },
                Curve = AnimationCurve.Constant(0f, 1f, value),
            });
            idle.m_Version++;
            return (RuntimeAnimatorController)file.Objects[9100000];
        }

        static RuntimeAnimatorController SpeedCurveController() => SpeedCurveController(out _);

        static RuntimeAnimatorController SpeedCurveController(float value) => SpeedCurveController(out _, value);

        /// <summary>A controller without parameters (one state; its clip animates a path the test
        /// hierarchy lacks).</summary>
        static RuntimeAnimatorController NoParameters() => (RuntimeAnimatorController)Load(AnimationFixtures.PopupButton).Objects[9100000];

        Animator Character(RuntimeAnimatorController own)
        {
            var go = Keep(new GameObject("Character"));
            new GameObject("Body").transform.SetParent(go.transform, false);
            var animator = go.AddComponent<Animator>();
            if (own != null) animator.runtimeAnimatorController = own;
            return animator;
        }

        /// <summary>A graph whose animation output on <paramref name="animator"/> plays a controller
        /// playable of <paramref name="controller"/>.</summary>
        AnimatorControllerPlayable Play(Animator animator, RuntimeAnimatorController controller, out PlayableGraph g)
        {
            g = Graph("controller");
            var output = AnimationPlayableOutput.Create(g, "anim", animator);
            var playable = AnimatorControllerPlayable.Create(g, controller);
            output.SetSourcePlayable(playable);
            return playable;
        }

        // ------------------------------------------------------------------ playable controllers

        /// <summary>The reviewed case. Documented: the playable's query is true when a curve controls
        /// its parameter; here its own clip's curve Speed controls its float Speed although the
        /// Animator's own controller has no parameter Speed, so the query is true and the curve
        /// drives the playable's Speed (0.8 after one evaluation: Unbound's choice of value,
        /// unmeasured). The Animator's own query stays false (its controller has no Speed).
        /// RED at 0f003eed: the playable answers false (with the interim not-honoured warning) and
        /// its Speed stays 0.5.</summary>
        [Fact]
        public void APlayablesCurveDrivesItsFloatWhenTheAnimatorsControllerLacksIt()
        {
            var animator = Character(NoParameters());
            var playable = Play(animator, SpeedCurveController(), out var g);
            Assert.False(playable.IsParameterControlledByCurve("Speed"));
            Assert.False(playable.IsParameterControlledByCurve(Animator.StringToHash("Speed")));
            g.Evaluate(0f);
            Near.Equal(0.8f, playable.GetFloat("Speed"));
            Assert.True(playable.IsParameterControlledByCurve("Speed"));
            Assert.True(playable.IsParameterControlledByCurve(Animator.StringToHash("Speed")));
            Assert.False(animator.IsParameterControlledByCurve("Speed"));
        }

        /// <summary>As above with the curve's clip also humanoid (a muscle curve) and played by a
        /// mirrored state, which plays a mirrored copy of it: the curve still controls and drives
        /// the playable's Speed (Unbound's choice of value, unmeasured). The copy's parameter curve
        /// is the clip's own (PlayableParameters.Plays sees the clip itself).</summary>
        [Fact]
        public void AMirroredStatesHumanoidClipCurveDrivesThePlayablesFloat()
        {
            // The muscle curve itself is not played on this generic Animator.
            m_Expected.Add("Arm Down-Up is not supported yet (clip 'IdleClip')");
            // The mirrored copy has a muscle curve and no foot goals.
            m_Expected.Add("mirrored humanoid clip without foot goal curves");
            var animator = Character(NoParameters());
            var file = Load(AnimationFixtures.Locomotion);
            var idle = (AnimationClip)file.Objects[7400001];
            idle.m_Curves.Add(new ClipCurve
            {
                Binding = new CurveBinding { Path = "", Attribute = "Speed", ClassId = 95 },
                Curve = AnimationCurve.Constant(0f, 1f, 0.8f),
            });
            idle.m_Curves.Add(new ClipCurve
            {
                Binding = new CurveBinding { Path = "", Attribute = "Left Arm Down-Up", ClassId = 95 },
                Curve = AnimationCurve.Constant(0f, 1f, 0.3f),
            });
            idle.m_Version++;
            foreach (var state in file.Objects.Values.OfType<UnityEditor.Animations.AnimatorState>()) state.Mirror = true;
            var playable = Play(animator, (RuntimeAnimatorController)file.Objects[9100000], out var g);
            g.Evaluate(0f);
            Assert.NotNull(idle.StateMirroredIfMade);
            Assert.True(playable.IsParameterControlledByCurve("Speed"));
            Near.Equal(0.8f, playable.GetFloat("Speed"));
        }

        /// <summary>As above, on an Animator with no controller of its own (documented contract;
        /// value Unbound's choice, unmeasured). RED at 0f003eed: false, and Speed stays 0.5.</summary>
        [Fact]
        public void APlayablesCurveDrivesItsFloatWhenTheAnimatorHasNoController()
        {
            var animator = Character(null);
            var playable = Play(animator, SpeedCurveController(), out var g);
            Assert.False(playable.IsParameterControlledByCurve("Speed"));
            g.Evaluate(0f);
            Assert.True(playable.IsParameterControlledByCurve("Speed"));
            Near.Equal(0.8f, playable.GetFloat("Speed"));
            Assert.False(animator.IsParameterControlledByCurve("Speed"));
        }

        /// <summary>The Animator's own controller is a distinct one that also has a float Speed
        /// (but no curve of it): the playable's own clip curve still drives the playable's own
        /// Speed (documented contract; measured in tests/projects/animrest playablecurve.*).</summary>
        [Fact]
        public void ADistinctPlayableControllerHasItsOwnParameterDriven()
        {
            var animator = Character(Locomotion());
            var playable = Play(animator, SpeedCurveController(), out var g);
            Assert.False(playable.IsParameterControlledByCurve("Speed"));
            g.Evaluate(0f);
            Assert.True(playable.IsParameterControlledByCurve("Speed"));
            Near.Equal(0.8f, playable.GetFloat("Speed"));
        }

        /// <summary>The Animator's own controller's clip has the curve Speed; the playable's
        /// controller has the float Speed but none of its clips has the curve. On Unity 6000.0.71f1
        /// (tests/projects/animsynccurve <c>playablecurve.multi.ownCtrl.*</c>), the curve bound on
        /// the Animator marks the playable's parameter as curve-controlled after evaluation while
        /// leaving the playable's parameter value at its own default 0.5; unmeasured release
        /// families retain false.</summary>
        [Fact]
        public void TheAnimatorsOwnCurveDoesNotClaimThePlayablesParameter()
        {
            var animator = Character(SpeedCurveController());
            var playable = Play(animator, Locomotion(), out var g);
            Assert.True(animator.IsParameterControlledByCurve("Speed"));
            Assert.False(playable.IsParameterControlledByCurve("Speed"));
            Assert.False(playable.IsParameterControlledByCurve(Animator.StringToHash("Speed")));
            animator.Update(0f);
            g.Evaluate(0f);
            Near.Equal(0.8f, animator.GetFloat("Speed"));
            Near.Equal(0.5f, playable.GetFloat("Speed"));
            Assert.Equal(Compat.AnimSyncAndPlayableCurveMeasured, playable.IsParameterControlledByCurve("Speed"));
        }

        /// <summary>Two controller playables mixed on one output of an Animator without a
        /// controller: on Unity 6000.0.71f1 (tests/projects/animsynccurve
        /// <c>playablecurve.mixer.sibCtrl.*</c>), both playables report Speed as curve-controlled
        /// because Speed is bound on the target Animator, while the plain playable keeps its own
        /// default 0.5; unmeasured release families retain false for the plain playable.</summary>
        [Fact]
        public void AnotherPlayablesCurveDoesNotClaimItsParameter()
        {
            var animator = Character(null);
            var g = Graph("mixed");
            var output = AnimationPlayableOutput.Create(g, "anim", animator);
            var plain = AnimatorControllerPlayable.Create(g, Locomotion());
            var curved = AnimatorControllerPlayable.Create(g, SpeedCurveController());
            var mixer = AnimationMixerPlayable.Create(g, 2);
            g.Connect(plain, 0, mixer, 0);
            g.Connect(curved, 0, mixer, 1);
            mixer.SetInputWeight(0, 0.5f);
            mixer.SetInputWeight(1, 0.5f);
            output.SetSourcePlayable(mixer);
            g.Evaluate(0f);
            Assert.True(curved.IsParameterControlledByCurve("Speed"));
            Assert.Equal(Compat.AnimSyncAndPlayableCurveMeasured, plain.IsParameterControlledByCurve("Speed"));
            Near.Equal(0.5f, plain.GetFloat("Speed"));
        }

        /// <summary>The playable's clip was bound on the Animator before the playable existed (a
        /// clip playable played it, when no controller claimed its curve Speed, which is reported as
        /// not supported): once the controller playable plays it, the curve drives the playable's
        /// Speed (documented contract; value Unbound's choice, unmeasured). RED at 0f003eed: false,
        /// and Speed stays 0.5.</summary>
        [Fact]
        public void AClipBoundBeforeThePlayableExistedBindsForIt()
        {
            m_Expected.Add("animating Animator.Speed is not supported yet"); // the clip playable's curve, once per process
            var animator = Character(null);
            var controller = SpeedCurveController(out var idle);
            var first = Graph("clip");
            var clipOutput = AnimationPlayableOutput.Create(first, "anim", animator);
            clipOutput.SetSourcePlayable(AnimationClipPlayable.Create(first, idle));
            first.Evaluate(0f);
            first.Destroy();
            var playable = Play(animator, controller, out var g);
            Assert.False(playable.IsParameterControlledByCurve("Speed"));
            g.Evaluate(0f);
            Assert.True(playable.IsParameterControlledByCurve("Speed"));
            Near.Equal(0.8f, playable.GetFloat("Speed"));
        }

        /// <summary>Guard, not a red (green at 0f003eed too): an Animator playing its own controller,
        /// without any graph, answers and is driven as before (curve Speed 0.8; Run is a bool, Jump a
        /// trigger: no curve).</summary>
        [Fact]
        public void TheAnimatorsOwnControllerPathIsUnchanged()
        {
            var animator = Character(SpeedCurveController());
            Assert.True(animator.IsParameterControlledByCurve("Speed"));
            Assert.True(animator.IsParameterControlledByCurve(Animator.StringToHash("Speed")));
            Assert.False(animator.IsParameterControlledByCurve("Run"));
            Assert.False(animator.IsParameterControlledByCurve("Missing"));
            Near.Equal(0.5f, animator.GetFloat("Speed"));
            animator.Update(0f);
            Near.Equal(0.8f, animator.GetFloat("Speed"));
        }

        // ------------------------------------------------------------------ controller-local samples

        /// <summary>A playable's parameter takes its own controller's sample, not the graph's mix
        /// (documented: the parameter takes the value of the curve; clips of the same controller
        /// blend; nothing documents an outer graph weight scaling it, so not scaling is Unbound's
        /// reading, unmeasured). The curved playable at 0.5 in a 0.5/0.5 mixer keeps its own 0.8;
        /// the plain one (no curve) keeps its default 0.5. No warning. RED at fae056c2: the curved
        /// playable's Speed is the mixed channel, 0.5 * 0.8 + 0.5 * 0.5 = 0.65.</summary>
        [Fact]
        public void AnOuterMixDoesNotBlendAPlayablesOwnParameter()
        {
            var animator = Character(null);
            var g = Graph("mixed");
            var output = AnimationPlayableOutput.Create(g, "anim", animator);
            var plain = AnimatorControllerPlayable.Create(g, Locomotion());
            var curved = AnimatorControllerPlayable.Create(g, SpeedCurveController());
            var mixer = AnimationMixerPlayable.Create(g, 2);
            g.Connect(plain, 0, mixer, 0);
            g.Connect(curved, 0, mixer, 1);
            mixer.SetInputWeight(0, 0.5f);
            mixer.SetInputWeight(1, 0.5f);
            output.SetSourcePlayable(mixer);
            g.Evaluate(0f);
            Near.Equal(0.8f, curved.GetFloat("Speed"));
            Near.Equal(0.5f, plain.GetFloat("Speed"));
        }

        /// <summary>Two controller playables mixed 0.5/0.5, each with its own clip curve Speed (0.2 and
        /// 1.0): each parameter takes its own controller's curve (documented contract per controller;
        /// values Unbound's reading, unmeasured). RED at fae056c2: both get the mixed channel, 0.6.</summary>
        [Fact]
        public void TwoControllersKeepTheirOwnCurveValues()
        {
            var animator = Character(null);
            var g = Graph("two");
            var output = AnimationPlayableOutput.Create(g, "anim", animator);
            var low = AnimatorControllerPlayable.Create(g, SpeedCurveController(0.2f));
            var high = AnimatorControllerPlayable.Create(g, SpeedCurveController(1f));
            var mixer = AnimationMixerPlayable.Create(g, 2);
            g.Connect(low, 0, mixer, 0);
            g.Connect(high, 0, mixer, 1);
            mixer.SetInputWeight(0, 0.5f);
            mixer.SetInputWeight(1, 0.5f);
            output.SetSourcePlayable(mixer);
            g.Evaluate(0f);
            Assert.True(low.IsParameterControlledByCurve("Speed"));
            Assert.True(high.IsParameterControlledByCurve("Speed"));
            Near.Equal(0.2f, low.GetFloat("Speed"));
            Near.Equal(1f, high.GetFloat("Speed"));
        }

        /// <summary>A controller playable of the graph that no output reaches (its player made by a
        /// GetFloat call) is not evaluated, so its parameter keeps its default 0.5 while the played
        /// one takes its own 1.0 (Unbound's choice, unmeasured: an unevaluated controller samples
        /// nothing). RED at fae056c2: the unconnected playable's Speed becomes the played one's 1.0.</summary>
        [Fact]
        public void AnUnconnectedPlayableKeepsItsParameters()
        {
            var animator = Character(null);
            var g = Graph("unconnected");
            var output = AnimationPlayableOutput.Create(g, "anim", animator);
            var played = AnimatorControllerPlayable.Create(g, SpeedCurveController(1f));
            var idle = AnimatorControllerPlayable.Create(g, SpeedCurveController(0.2f));
            output.SetSourcePlayable(played);
            Near.Equal(0.5f, idle.GetFloat("Speed"));
            g.Evaluate(0f);
            Near.Equal(1f, played.GetFloat("Speed"));
            Near.Equal(0.5f, idle.GetFloat("Speed"));
        }

        /// <summary>An unrelated controller playable (float Speed with default 0.3, no curve of it,
        /// never played) comes first in the graph: the Speed channel's default comes from the
        /// controller whose clip curve made it (0.5), never from the unrelated one (Unbound's choice,
        /// unmeasured; the channel default is what mixers fill with). RED at fae056c2: the channel's
        /// default is the unrelated controller's 0.3.</summary>
        [Fact]
        public void AnUnrelatedControllersDefaultIsNotTheChannels()
        {
            var animator = Character(null);
            var g = Graph("unrelated");
            var output = AnimationPlayableOutput.Create(g, "anim", animator);
            var unrelatedController = Locomotion();
            var graph = unrelatedController.Graph;
            graph.Parameters[graph.ParameterIndex("Speed")].DefaultFloat = 0.3f;
            AnimatorControllerPlayable.Create(g, unrelatedController);
            var curved = AnimatorControllerPlayable.Create(g, SpeedCurveController());
            output.SetSourcePlayable(curved);
            g.Evaluate(0f);
            var bindings = animator.StreamBindings;
            var channel = bindings.Groups.OfType<ParameterCurveGroup>().Single(p => p.Name == "Speed");
            Near.Equal(0.5f, bindings.Defaults[channel.First]);
            Near.Equal(0.8f, curved.GetFloat("Speed"));
        }

        /// <summary>A stream write of the Animator's float Speed (OpenAnimationStream, a property
        /// stream handle, CloseAnimationStream) drives the Animator's own parameter as before (not
        /// asserted here) and does not reach a controller playable's parameter: it keeps its own
        /// curve's 0.8 (Unbound's choice, unmeasured). RED at fae056c2: the playable's Speed becomes
        /// the written 0.3.</summary>
        [Fact]
        public void StreamWritesDoNotReachAPlayablesParameters()
        {
            var animator = Character(Locomotion());
            var playable = Play(animator, SpeedCurveController(), out var g);
            g.Evaluate(0f);
            Near.Equal(0.8f, playable.GetFloat("Speed"));
            var handle = animator.BindStreamProperty(animator.transform, typeof(Animator), "Speed");
            var stream = default(AnimationStream);
            Assert.True(animator.OpenAnimationStream(ref stream));
            handle.SetFloat(stream, 0.3f);
            animator.CloseAnimationStream(ref stream);
            Near.Equal(0.8f, playable.GetFloat("Speed"));
        }

        /// <summary>The Animator's own controller has the curve Speed (0.8) and a playable's
        /// controller another (0.2). Evaluating the default-values playable output updates the
        /// playable's own Speed to 0.2 while leaving the Animator's own controller-driven Speed at
        /// 0.8 (matches the Unity 6000.0.71f1 Editor).</summary>
        [Fact]
        public void TheAnimatorsOwnParameterKeepsItsPathBesideAPlayable()
        {
            var animator = Character(SpeedCurveController());
            var playable = Play(animator, SpeedCurveController(0.2f), out var g);
            animator.Update(0f);
            Near.Equal(0.8f, animator.GetFloat("Speed"));
            g.Evaluate(0f);
            Near.Equal(0.8f, animator.GetFloat("Speed"));
            Near.Equal(0.2f, playable.GetFloat("Speed"));
            Assert.True(animator.IsParameterControlledByCurve("Speed"));
            Assert.True(playable.IsParameterControlledByCurve("Speed"));
        }

        // ------------------------------------------------------------------ SyncLayer notice

        /// <summary>Animation.SyncLayer is measured in tests/projects/animrest (synclayer.*):
        /// calling it logs no Unbound warning and records no Stubs.Ignored hits.</summary>
        [Fact]
        public void SyncLayerLogsNoUnboundWarning()
        {
            int before = Hits("Animation.SyncLayer");
            var animation = Keep(new GameObject("Legacy")).AddComponent<Animation>();
            animation.SyncLayer(1);
            animation.SyncLayer(1);
            animation.SyncLayer(2);
            Assert.Equal(before, Hits("Animation.SyncLayer"));
            Assert.DoesNotContain(m_Logs, l => l.Contains("Animation.SyncLayer"));
        }

        // ------------------------------------------------------------------ SyncLayer Once / negative / drop / thread

        [Fact]
        public void SyncLayerOnceMixedSignsStopEachStateByItsOwnSpeedDirection()
        {
            var shortClip = Keep(new AnimationClip { legacy = true, wrapMode = WrapMode.Once, name = "Short" });
            shortClip.SetCurve("", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0f, 1f, 1f));
            var longClip = Keep(new AnimationClip { legacy = true, wrapMode = WrapMode.Once, name = "Long" });
            longClip.SetCurve("", typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0f, 0f, 2f, 2f));
            var zeroClip = Keep(new AnimationClip { legacy = true, wrapMode = WrapMode.Once, name = "Zero" });
            zeroClip.SetCurve("", typeof(Transform), "m_LocalPosition.z", new AnimationCurve(new Keyframe(0f, 0f)));
            Assert.Equal(0f, zeroClip.length);

            var go = Keep(new GameObject("OnceMixed"));
            var anim = go.AddComponent<Animation>();
            anim.AddClip(shortClip, "Short");
            anim.AddClip(longClip, "Long");
            anim.AddClip(zeroClip, "Zero");
            var s = anim["Short"]; s.layer = 0; s.weight = 0.75f; s.speed = 3f; s.time = 0.6f; s.enabled = true;
            var l = anim["Long"]; l.layer = 0; l.weight = 0.25f; l.speed = -1f; l.time = 1.2f; l.enabled = true;
            var z = anim["Zero"]; z.layer = 0; z.weight = 1f; z.speed = 1f; z.enabled = true; // degenerate zero-length clip
            anim.SyncLayer(0);

            anim.Step(0f);
            anim.Step(0.125f);
            Assert.True(s.enabled);
            Assert.True(l.enabled);
            Assert.False(float.IsNaN(s.time));
            Assert.False(float.IsNaN(l.time));

            // Next step pushes both past normalizedTime 1.0: Short (speed > 0) stops, Long (speed < 0) stays alive.
            anim.Step(0.125f);
            Assert.False(s.enabled);
            Assert.True(l.enabled);
            Assert.True(l.time > 2f);

            // Once Short has stopped, Long owns 100% of layer weight and reverses using its own negative speed.
            float beforeReverse = l.time;
            anim.Step(0.125f);
            Assert.True(l.enabled);
            Assert.True(l.time < beforeReverse);
        }

        [Fact]
        public void SyncLayerPersistsSyncedSpeedAcrossZeroWeightsAndResetsOnSpeedWrite()
        {
            var shortClip = Keep(new AnimationClip { legacy = true, wrapMode = WrapMode.Loop, name = "DropS" });
            shortClip.SetCurve("", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0f, 1f, 1f));
            var longClip = Keep(new AnimationClip { legacy = true, wrapMode = WrapMode.Loop, name = "DropL" });
            longClip.SetCurve("", typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0f, 0f, 2f, 2f));

            var go = Keep(new GameObject("DropZero"));
            var anim = go.AddComponent<Animation>();
            anim.AddClip(shortClip, "Short");
            anim.AddClip(longClip, "Long");
            var s = anim["Short"]; s.layer = 0; s.weight = 0.25f; s.speed = 1f; s.time = 0.1f; s.enabled = true;
            var l = anim["Long"]; l.layer = 0; l.weight = 0.75f; l.speed = 3f; l.time = 1.0f; l.enabled = true;
            anim.SyncLayer(0);

            anim.Step(0f);
            anim.Step(0.125f); // avgNormTime = 0.4, avgNormSpeed = 1.375 -> Short=0.571875, Long=1.14375
            Near.Equal(0.571875f, s.time, 1e-4f);
            Near.Equal(1.14375f, l.time, 1e-4f);

            s.weight = 0f;
            l.weight = 0f;
            anim.Step(0.125f);
            if (Compat.AnimSyncAndPlayableCurveMeasured)
            {
                Near.Equal(0.571875f + 0.125f * 1.375f, s.time, 1e-4f);
                Near.Equal(1.14375f + 0.125f * 2.75f, l.time, 1e-4f);
            }
            else
            {
                Near.Equal(0.571875f + 0.125f * 1f, s.time, 1e-4f);
                Near.Equal(1.14375f + 0.125f * 3f, l.time, 1e-4f);
            }

            // Reassigning speed resets synced speed for Short only.
            float sBefore = s.time;
            float lBefore = l.time;
            s.speed = 1f;
            anim.Step(0.125f);
            Near.Equal(sBefore + 0.125f * 1f, s.time, 1e-4f);
            Near.Equal(lBefore + 0.125f * (Compat.AnimSyncAndPlayableCurveMeasured ? 2.75f : 3f), l.time, 1e-4f);
        }

        [Fact]
        public void SyncLayerEnforcesMainThreadOnMeasuredRelease()
        {
            var go = Keep(new GameObject("SyncThread"));
            var anim = go.AddComponent<Animation>();
            var mainThreadField = typeof(PlayerLoopDriver).GetField("s_MainThreadId",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            int prevMainThreadId = (int)mainThreadField.GetValue(null);
            mainThreadField.SetValue(null, System.Environment.CurrentManagedThreadId);
            System.Exception caught = null;
            try
            {
                var thread = new System.Threading.Thread(() =>
                {
                    try { anim.SyncLayer(0); }
                    catch (System.Exception ex) { caught = ex; }
                });
                thread.Start();
                thread.Join();
            }
            finally
            {
                mainThreadField.SetValue(null, prevMainThreadId);
            }

            if (Compat.AnimSyncAndPlayableCurveMeasured)
            {
                Assert.IsType<UnityException>(caught);
                Assert.Contains("SyncLayer can only be called from the main thread.", caught.Message);
            }
            else
            {
                Assert.Null(caught);
            }
        }

        // ------------------------------------------------------------------ outer mixers & multi-Animator graphs

        [Fact]
        public void OuterMixerWeightZeroFreezesPlayableCurveValueAndSiblingClipMarksCurveControlAndGuardsWrites()
        {
            var animator = Character(null);
            var g = Graph("outerMixer");
            var output = AnimationPlayableOutput.Create(g, "anim", animator);
            var mixer = AnimationMixerPlayable.Create(g, 2);

            var ctrl = SpeedCurveController(out var ownClip, 0.8f);
            // Add a sibling clip with curves for a bool/int-like parameter ("Run") and a float parameter ("Speed")
            var sibClip = Keep(new AnimationClip { name = "Sib" });
            sibClip.SetCurve("", typeof(Animator), "Run", AnimationCurve.Constant(0f, 1f, 1f));
            sibClip.SetCurve("", typeof(Animator), "RootT.x", AnimationCurve.Constant(0f, 1f, 5f)); // humanoid name must not match

            var acp = AnimatorControllerPlayable.Create(g, ctrl);
            var cp = AnimationClipPlayable.Create(g, sibClip);
            g.Connect(acp, 0, mixer, 0);
            g.Connect(cp, 0, mixer, 1);
            mixer.SetInputWeight(0, 0.5f);
            mixer.SetInputWeight(1, 0.5f);
            output.SetSourcePlayable(mixer);

            m_Expected.Add("Parameter 'Speed' is controlled by a curve.");
            m_Expected.Add("Parameter 'Run' is controlled by a curve.");
            m_Expected.Add("Parameter type 'Run' does not match.");
            m_Expected.Add("animating Animator.Run is not supported yet");

            g.Evaluate(0f);
            Assert.True(acp.IsParameterControlledByCurve("Speed"));
            Near.Equal(0.8f, acp.GetFloat("Speed"));
            Assert.Equal(Compat.AnimSyncAndPlayableCurveMeasured, acp.IsParameterControlledByCurve("Run"));

            // Writing a curve-controlled parameter is refused with warning before type-mismatch check on 6000.0.
            acp.SetFloat("Speed", 99f);
            if (Compat.AnimSyncAndPlayableCurveMeasured)
            {
                Near.Equal(0.8f, acp.GetFloat("Speed"));
                Assert.Contains(m_Logs, l => l.Contains("Parameter 'Speed' is controlled by a curve."));
            }
            else
            {
                Near.Equal(99f, acp.GetFloat("Speed"));
            }

            // Calling SetFloat on curve-controlled bool parameter "Run" logs curve warning before type mismatch on 6000.0.
            int logsBefore = m_Logs.Count;
            acp.SetFloat("Run", 1f);
            if (Compat.AnimSyncAndPlayableCurveMeasured)
                Assert.Contains(m_Logs.Skip(logsBefore), l => l.Contains("Parameter 'Run' is controlled by a curve."));
            else
                Assert.Contains(m_Logs.Skip(logsBefore), l => l.Contains("Parameter type 'Run' does not match."));

            // Drop mixer weight of acp to 0 and change curve to verify parameter value freezes on 6000.0.
            ownClip.m_Curves[ownClip.m_Curves.Count - 1].Curve = AnimationCurve.Constant(0f, 1f, 2.5f);
            ownClip.m_Version++;
            mixer.SetInputWeight(0, 0f);
            mixer.SetInputWeight(1, 1f);
            g.Evaluate(0.1f);
            Assert.True(acp.IsParameterControlledByCurve("Speed"));
            if (Compat.AnimSyncAndPlayableCurveMeasured)
                Near.Equal(0.8f, acp.GetFloat("Speed"));
            else
                Near.Equal(2.5f, acp.GetFloat("Speed"));
        }

        [Fact]
        public void MultiAnimatorGraphBindsEachPlayableToItsOwnOutputAndSupportsRebind()
        {
            var animA = Character(null);
            var animB = Character(null);
            var g = Graph("multiAnim");

            var ctrlA = SpeedCurveController(1.2f);
            var ctrlB = Locomotion();
            var sibClipB = Keep(new AnimationClip { name = "SibB" });
            sibClipB.SetCurve("", typeof(Animator), "Run", AnimationCurve.Constant(0f, 1f, 1f));
            m_Expected.Add("animating Animator.Run is not supported yet");

            var acpA = AnimatorControllerPlayable.Create(g, ctrlA);
            var acpB = AnimatorControllerPlayable.Create(g, ctrlB);
            var acpFree = AnimatorControllerPlayable.Create(g, ctrlA);
            var cpB = AnimationClipPlayable.Create(g, sibClipB);
            var mixerB = AnimationMixerPlayable.Create(g, 2);
            g.Connect(acpB, 0, mixerB, 0);
            g.Connect(cpB, 0, mixerB, 1);
            mixerB.SetInputWeight(0, 0.5f);
            mixerB.SetInputWeight(1, 0.5f);

            var outA = AnimationPlayableOutput.Create(g, "OutA", animA);
            var outB = AnimationPlayableOutput.Create(g, "OutB", animB);
            outA.SetSourcePlayable(acpA);
            outB.SetSourcePlayable(mixerB);

            g.Evaluate(0.1f);
            Assert.True(acpA.IsParameterControlledByCurve("Speed"));
            Assert.False(acpA.IsParameterControlledByCurve("Run"));
            Near.Equal(1.2f, acpA.GetFloat("Speed"));
            Assert.False(acpFree.IsParameterControlledByCurve("Speed"));

            if (Compat.AnimSyncAndPlayableCurveMeasured)
            {
                Assert.False(acpB.IsParameterControlledByCurve("Speed"));
                Assert.True(acpB.IsParameterControlledByCurve("Run"));

                // Move acpA from outA (animA) into mixerB (animB): it rebinds to animB and sees Run too.
                outA.SetSourcePlayable(Playable.Null);
                g.Disconnect(mixerB, 0);
                g.Connect(acpA, 0, mixerB, 0);
                g.Evaluate(0.1f);
                Assert.True(acpA.IsParameterControlledByCurve("Speed"));
                Assert.True(acpA.IsParameterControlledByCurve("Run"));
            }
        }

        [Fact]
        public void HasAnimatorParameterCurveMatchesHashedPlayerClipBindingsAndExcludesHumanoidCurves()
        {
            var clip = Keep(new AnimationClip { name = "HashedClip" });
            clip.m_Curves.Add(new ClipCurve
            {
                Binding = new CurveBinding
                {
                    Hashed = true,
                    PathHash = 0,
                    Path = "",
                    ClassId = 95,
                    Attribute = "",
                    AttributeHash = HashedBindings.Crc32("Speed"),
                },
                Curve = AnimationCurve.Constant(0f, 1f, 3f),
            });
            clip.m_Curves.Add(new ClipCurve
            {
                Binding = new CurveBinding
                {
                    Hashed = true,
                    PathHash = 0,
                    Path = "",
                    ClassId = 95,
                    Attribute = "",
                    AttributeHash = HashedBindings.Crc32("RootT.x"),
                },
                Curve = AnimationCurve.Constant(0f, 1f, 1f),
            });
            clip.m_Curves.Add(new ClipCurve
            {
                Binding = new CurveBinding
                {
                    Hashed = true,
                    PathHash = HashedBindings.Crc32("Child"),
                    Path = "#child",
                    ClassId = 95,
                    Attribute = "",
                    AttributeHash = HashedBindings.Crc32("ChildParam"),
                },
                Curve = AnimationCurve.Constant(0f, 1f, 2f),
            });
            clip.m_Version++;

            Assert.True(clip.HasAnimatorParameterCurve("Speed"));
            Assert.False(clip.HasAnimatorParameterCurve("RootT.x"));
            Assert.False(clip.HasAnimatorParameterCurve("ChildParam"));
            Assert.False(clip.HasAnimatorParameterCurve("Missing"));

            // Also verify end-to-end via AnimatorControllerPlayable on a hashed sibling clip.
            m_Expected.Add("that could not be identified; the curve is ignored");
            var anim = Character(null);
            var g = Graph("hashedSib");
            var ctrl = Locomotion();
            var acp = AnimatorControllerPlayable.Create(g, ctrl);
            var cp = AnimationClipPlayable.Create(g, clip);
            var mixer = AnimationMixerPlayable.Create(g, 2);
            g.Connect(acp, 0, mixer, 0);
            g.Connect(cp, 0, mixer, 1);
            mixer.SetInputWeight(0, 0.5f);
            mixer.SetInputWeight(1, 0.5f);
            var output = AnimationPlayableOutput.Create(g, "Out", anim);
            output.SetSourcePlayable(mixer);
            g.Evaluate(0.1f);
            if (Compat.AnimSyncAndPlayableCurveMeasured)
                Assert.True(acp.IsParameterControlledByCurve("Speed"));
            Assert.False(acp.IsParameterControlledByCurve("Run"));
        }

        struct ReadCustomCurveJob : IAnimationJob
        {
            public PropertyStreamHandle CurveA;
            public PropertyStreamHandle CurveBoolName;
            internal static float SeenA, SeenBoolName;
            public void ProcessRootMotion(AnimationStream stream) { }
            public void ProcessAnimation(AnimationStream stream)
            {
                SeenA = CurveA.IsValid(stream) ? CurveA.GetFloat(stream) : float.NaN;
                SeenBoolName = CurveBoolName.IsValid(stream) ? CurveBoolName.GetFloat(stream) : float.NaN;
            }
        }

        [Fact]
        public void CustomAnimatorCurvesBlendIntoStreamForJobsWithoutMutatingNonFloatParameters()
        {
            var animator = Character(Locomotion());
            var g = Graph("customCurves");
            var clipA = Keep(new AnimationClip { name = "CustomA" });
            clipA.SetCurve("", typeof(Animator), "CustomMask", AnimationCurve.Constant(0f, 1f, 0.25f));
            clipA.SetCurve("", typeof(Animator), "Run", AnimationCurve.Constant(0f, 1f, 1f));
            var clipB = Keep(new AnimationClip { name = "CustomB" });
            clipB.SetCurve("", typeof(Animator), "CustomMask", AnimationCurve.Constant(0f, 1f, 0.75f));

            var handleA = animator.BindStreamProperty(animator.transform, typeof(Animator), "CustomMask");
            var handleBool = animator.BindStreamProperty(animator.transform, typeof(Animator), "Run");

            var mixer = AnimationMixerPlayable.Create(g, 2);
            g.Connect(AnimationClipPlayable.Create(g, clipA), 0, mixer, 0);
            g.Connect(AnimationClipPlayable.Create(g, clipB), 0, mixer, 1);
            mixer.SetInputWeight(0, 0.25f);
            mixer.SetInputWeight(1, 0.75f);

            var job = AnimationScriptPlayable.Create(g, new ReadCustomCurveJob { CurveA = handleA, CurveBoolName = handleBool }, 1);
            g.Connect(mixer, 0, job, 0);
            job.SetInputWeight(0, 1f);
            var output = AnimationPlayableOutput.Create(g, "Out", animator);
            output.SetSourcePlayable(job);

            ReadCustomCurveJob.SeenA = ReadCustomCurveJob.SeenBoolName = float.NaN;
            g.Evaluate(0f);

            // Blended value: 0.25 * 0.25 + 0.75 * 0.75 = 0.625; bool parameter "Run" stays false.
            Near.Equal(0.625f, ReadCustomCurveJob.SeenA);
            Near.Equal(0.25f, ReadCustomCurveJob.SeenBoolName);
            Assert.False(animator.GetBool("Run"));
            Assert.DoesNotContain(m_Logs, l => l.Contains("is not supported yet"));
        }

        [Fact]
        public void DefaultValuesOutputClipDoesNotOverwriteAnimatorsControllerFloatParameter()
        {
            var animator = Character(SpeedCurveController(2.5f));
            var overlayClip = Keep(new AnimationClip { name = "OverlayIdle" });
            overlayClip.SetCurve("", typeof(Animator), "Speed", AnimationCurve.Constant(0f, 1f, 0.1f));

            var graph = animator.playableGraph;
            var output = AnimationPlayableOutput.Create(graph, "Overlay", animator);
            UnityEngine.Experimental.Animations.AnimationPlayableOutputExtensions.SetAnimationStreamSource(
                output, UnityEngine.Experimental.Animations.AnimationStreamSource.DefaultValues);
            output.SetWeight(1f);
            output.SetSourcePlayable(AnimationClipPlayable.Create(graph, overlayClip));

            // Advance the Animator with its deferred controller pose and extra playable output:
            // the overlay clip's Speed curve must not clobber the controller's own Speed (2.5).
            Time.s_DeltaTime = 0.016f;
            Unbound.Runtime.Playables.PlayableGraphData.UpdateAll();
            AnimationSystem.UpdateAnimators(fixedStep: false);
            AnimationPhases.WritePoses();
            Near.Equal(2.5f, animator.GetFloat("Speed"));
        }
    }
}
