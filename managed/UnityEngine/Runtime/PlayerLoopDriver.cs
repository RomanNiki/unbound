using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Threading;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.SceneManagement;
using PL = UnityEngine.PlayerLoop;

namespace Unbound.Runtime
{
    /// <summary>Input the native side samples once per frame.</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    internal unsafe struct FrameInput
    {
        internal double RealDeltaTime;
        internal int ScreenWidth;
        internal int ScreenHeight;
        internal float MouseX;
        internal float MouseY;
        internal float ScrollX;
        internal float ScrollY;
        /// <summary>Bit i: mouse button i is down.</summary>
        internal uint MouseButtons;
        internal int Focused;
        /// <summary>512 bits, one per KeyCode below 512.</summary>
        internal byte* Keys;
        internal byte* Text;
        internal int TextLength;
        internal int QuitRequested;
        /// <summary>The frame's key presses (repeats included) and releases, in order.</summary>
        internal KeyEvent* KeyEvents;
        internal int KeyEventCount;
        /// <summary>Frames follow the wall clock in a window: keep <c>targetFrameRate</c>.</summary>
        internal int Paced;
        /// <summary>Marks measured Linux X11 locked-cursor motion in <see cref="RawMotion"/>
        /// (tests/projects/inputplatform linux_warp.py): legacy <c>Input.mousePositionDelta</c>
        /// scales by 0.25 while Input System <c>Mouse.delta</c> keeps 1.0.</summary>
        internal const int RawMotionLinuxX11Locked = 2;

        /// <summary>The mouse's raw motion since the last frame (right, down), when
        /// <see cref="RawMotion"/> is non-zero: what a locked cursor reports.</summary>
        internal float RawMotionX;
        internal float RawMotionY;
        internal int RawMotion;
        internal ulong DisplayVersion;
        internal ulong ImeVersion;
        /// <summary>Under a scripted fixed frame rate (<c>--fixed-fps</c>), the frame's step in
        /// seconds; 0 when frames follow the wall clock.</summary>
        internal double FixedStep;
        /// <summary>1 when MouseX/MouseY are where the system pointer is now; 0 when the host has
        /// no current position for it, whatever the reason (headless, a Linux window before the
        /// pointer moves or while it is outside, a locked cursor).</summary>
        internal int PointerKnown;
        /// <summary>1 when the host applied a measured cursor warp after the previous frame;
        /// <see cref="WarpX"/> and <see cref="WarpY"/> give the host-confirmed post-warp pointer
        /// position in window pixels from the top left so input backends exclude the warp jump
        /// while preserving subsequent physical mouse motion.</summary>
        internal int WarpApplied;
        internal float WarpX;
        internal float WarpY;
        /// <summary>macOS Cocoa tablet proximity and point events sampled since the last frame.</summary>
        internal PenEvent* PenEvents;
        internal int PenEventCount;
        /// <summary>Bit 0: Editor Scene View owns pointer, scroll, and keyboard input on this frame
        /// (including during Play Mode and Paused Play Mode), so Scene View navigation/picking/gizmos
        /// run without leaking input to the playing Game's Input / InputSystem.</summary>
        internal const uint EditorFlagSceneViewInput = 1u << 0;
        /// <summary>Bit 1: Editor GUI host overrides VSync pacing instead of
        /// <see cref="QualitySettings.vSyncCount"/> (matches Unity 6000.0 Editor).</summary>
        internal const uint EditorFlagVSyncOverride = 1u << 1;
        /// <summary>Bit 2: When <see cref="EditorFlagVSyncOverride"/> is set, 1 enables display-refresh
        /// pacing and 0 runs uncapped (Game View VSync OFF).</summary>
        internal const uint EditorFlagVSyncEnabled = 1u << 2;
        internal uint EditorFlags;
    }

    /// <summary>A macOS Cocoa tablet proximity or point event; matches Rust <c>PenEvent</c>.</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    internal struct PenEvent
    {
        internal const int KindProximity = 1;
        internal const int KindPoint = 2;

        internal int Kind;
        internal uint Flags;
        internal int Extra;
        internal float PosX;
        internal float PosY;
        internal float DeltaX;
        internal float DeltaY;
        internal float TiltX;
        internal float TiltY;
        internal float Pressure;
        internal float Twist;
    }

    /// <summary>A key press or release; <see cref="TextStart"/> and <see cref="TextLength"/> are
    /// the range of <see cref="FrameInput.Text"/> the press typed.</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    internal struct KeyEvent
    {
        internal int Key;
        internal int Pressed;
        internal int TextStart;
        internal int TextLength;
        internal bool IsKeyboardConfiguration => Key == -1;
        internal bool IsImeCommit => Key == -2;
        internal bool IsImeComposition => Key == -3;
        internal bool IsLegacyInputOverride => Key == -4;
    }

    /// <summary>
    /// Runs frames as a tree of player loop systems, as Unity does: the engine's systems are
    /// identified by their types (UnityEngine.PlayerLoop.*) and run engine code; systems scripts
    /// insert (UniTask does) run their update delegates. The FixedUpdate system runs once per fixed
    /// step the frame's time covers.
    /// </summary>
    internal static class PlayerLoopDriver
    {
        internal static int s_MainThreadId = -1;
        static bool s_QuitRequested;
        static int s_ExitCode;
        static bool s_Booted;
        static bool s_QuitDone;
        static bool s_EditorExit;
        static bool s_EnteredPlayMode;
        static bool s_DeferFirstEndOfFrame;
        static bool s_EndOfFrameAfterLoop;
        static bool s_AdvanceAfterLoop;
        static readonly List<Action> s_FrameCleanup = new List<Action>();
        static Action s_FrameRendering;
        static unsafe FrameInput* s_Input;
        static readonly Dictionary<Type, List<Action>> s_Engine = new Dictionary<Type, List<Action>>();
        static PlayerLoopSystem? s_Current;
        static int s_LoopVersion;
        static int s_EngineVersion;
        static int s_EngineKeyVersion;
        static bool s_HasDestroyDeliveryPointsValid;
        static bool s_HasDestroyDeliveryPoints;
        static PlayerLoopSystem[] s_HasDestroyDeliveryPointsSubSystems;

        readonly struct CompiledNode
        {
            internal readonly Type Type;
            internal readonly List<Action> Actions;
            internal readonly PlayerLoopSystem.UpdateFunction Delegate;
            internal readonly int FlatIndex;
            internal readonly byte ProfileBucket;

            internal CompiledNode(Type type, List<Action> actions, PlayerLoopSystem.UpdateFunction updateDelegate, int flatIndex)
            {
                Type = type;
                Actions = actions;
                Delegate = updateDelegate;
                FlatIndex = flatIndex;
                ProfileBucket = Profiling.ProfilerCore.ClassifyPlayerLoopNode(type);
            }
        }

        readonly struct CompiledPhase
        {
            internal readonly bool IsFixedUpdate;
            internal readonly CompiledNode[] Nodes;
            internal readonly PlayerLoopSystem[] FlatAll;
            internal readonly PlayerLoopSystem RawPhase;

            internal CompiledPhase(bool isFixedUpdate, CompiledNode[] nodes, PlayerLoopSystem[] flatAll, PlayerLoopSystem rawPhase)
            {
                IsFixedUpdate = isFixedUpdate;
                Nodes = nodes;
                FlatAll = flatAll;
                RawPhase = rawPhase;
            }
        }

        static CompiledPhase[] s_CompiledPhases;
        static PlayerLoopSystem[] s_PlanSubSystems;
        static int s_PlanLoopVersion = -1;
        static int s_PlanEngineVersion = -1;
        static int s_PlanEngineKeyVersion = -1;
        static int s_PlanEngineCount = -1;

        internal static bool IsMainThread
        {
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            get
            {
                int mainId = s_MainThreadId;
                return mainId < 0 || MainThreadCheck.CurrentThreadId == mainId;
            }
        }

        internal static int MainThreadId => s_MainThreadId;

        internal static bool IsPlayModeEntryFrame => s_Booted && Application.IsPlayingRuntime && !s_EnteredPlayMode;

        /// <summary>Runs an action on the main thread: now when called there, otherwise in the frame.</summary>
        internal static void RunOnMainThread(Action action)
        {
            if (IsMainThread) action();
            else MainThreadContext.Instance.Post(static s => ((Action)s)(), action);
        }
        internal static bool QuitRequested => s_QuitRequested;

        internal static void ResetQuitState()
        {
            s_QuitRequested = false;
            s_EditorExit = false;
            s_ExitCode = 0;
        }

        internal static int SetMainThreadToCurrent()
        {
            int previous = s_MainThreadId;
            s_MainThreadId = Thread.CurrentThread.ManagedThreadId;
            return previous;
        }

        internal static void RestoreMainThreadId(int previous)
        {
            s_MainThreadId = previous;
        }
        internal static int ExitCode => s_ExitCode;

        internal static PlayerLoopSystem CurrentLoop
        {
            get
            {
                if (!s_Current.HasValue)
                {
                    s_Current = DefaultLoop();
                    s_LoopVersion++;
                    s_HasDestroyDeliveryPointsValid = false;
                }
                return s_Current.Value;
            }
            set
            {
                s_Current = value;
                s_LoopVersion++;
                s_HasDestroyDeliveryPointsValid = false;
            }
        }

        internal static void ResetForDomainReload(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            s_Current = null;
            s_LoopVersion++;
            s_HasDestroyDeliveryPointsValid = false;
            s_HasDestroyDeliveryPointsSubSystems = null;
            s_CompiledPhases = null;
            s_PlanSubSystems = null;
            s_ReportedVSyncCount = int.MinValue;
            s_ReportedTargetFrameRate = int.MinValue;
            MainThreadContext.Instance.RemoveDomainItems(oldContext);
        }

        /// <summary>The measured manual Destroy delivery uses these three scripting points.
        /// Custom loops omitting one retain the prior end-of-frame drain instead of stranding
        /// requests. This fallback preserves our previous behavior; it is not a measured Unity
        /// contract for arbitrary custom loops. Inspect the current loop so a later replacement
        /// cannot leave an earlier request waiting on a node that no longer runs.</summary>
        internal static bool HasDestroyDeliveryPoints
        {
            get
            {
                var phases = CurrentLoop.subSystemList;
                if (!s_HasDestroyDeliveryPointsValid || !ReferenceEquals(phases, s_HasDestroyDeliveryPointsSubSystems))
                {
                    s_HasDestroyDeliveryPoints = HasPointInPhase(phases, typeof(PL.FixedUpdate), typeof(PL.FixedUpdate.ScriptRunDelayedFixedFrameRate))
                        && HasPointInPhase(phases, typeof(PL.Update), typeof(PL.Update.ScriptRunDelayedDynamicFrameRate))
                        && HasPointInPhase(phases, typeof(PL.PostLateUpdate), typeof(PL.PostLateUpdate.ScriptRunDelayedDynamicFrameRate));
                    s_HasDestroyDeliveryPointsSubSystems = phases;
                    s_HasDestroyDeliveryPointsValid = true;
                }
                return s_HasDestroyDeliveryPoints;
            }
        }

        static bool HasPointInPhase(PlayerLoopSystem[] phases, Type phase, Type point)
        {
            if (phases != null)
                foreach (var system in phases)
                    if (system.type == phase && HasPoint(system.subSystemList, point)) return true;
            return false;
        }

        static bool HasPoint(PlayerLoopSystem[] systems, Type point)
        {
            if (systems != null)
                foreach (var system in systems)
                    if (system.type == point || HasPoint(system.subSystemList, point)) return true;
            return false;
        }

        static PlayerLoopDriver()
        {
            Register(typeof(PL.TimeUpdate.WaitForLastPresentationAndUpdateTime), UpdateTime);
            Register(typeof(PL.EarlyUpdate.ExecuteMainThreadJobs), LightProbes.ExecuteMainThreadJobs);
            Register(typeof(PL.EarlyUpdate.UpdatePreloading), SceneManagerInternal.ProcessPending);
            Register(typeof(PL.EarlyUpdate.RendererNotifyInvisible), Renderer.NotifyInvisible);
            Register(typeof(PL.EarlyUpdate.UpdateInputManager), UpdateInput);
            Register(typeof(PL.EarlyUpdate.ScriptRunDelayedStartupFrame), Lifecycle.RunPendingStarts);
            Register(typeof(PL.EarlyUpdate.UpdateStreamingManager), StreamingManager.Update);
            Register(typeof(PL.EarlyUpdate.UpdateTextureStreamingManager), TextureStreamingManager.Update);
            Register(typeof(PL.EarlyUpdate.SpriteAtlasManagerUpdate), UnityEngine.U2D.SpriteAtlasPacking.DispatchRequests);
            // The Input System's updates: in each fixed step, after the frame's start, before rendering.
            Register(typeof(PL.FixedUpdate.NewInputFixedUpdate), NativeInput.FixedUpdate);
            Register(typeof(PL.PreUpdate.IMGUISendQueuedEvents), GuiDispatch.SendQueuedEvents);
            Register(typeof(PL.PreUpdate.NewInputUpdate), NativeInput.DynamicUpdate);
            Register(typeof(PL.PreUpdate.InputForUIUpdate), UnityEngine.InputForUI.EventProvider.NotifyUpdate);
            // The Editor skips the cameras that render into textures.
            Register(typeof(PL.PreUpdate.SendMouseEvents), () => UnityEngine.SendMouseEvents.DoSendMouseEvents(1));
            Register(typeof(PL.PreUpdate.WindUpdate), SpeedTreeWindSystem.Update);
            ClothWorld.EnsureRegistered();
            Register(typeof(PL.FixedUpdate.ScriptRunBehaviourFixedUpdate), Lifecycle.RunFixedUpdate);
            // Destroy requests present on entry finish at these three scripting points. Starts
            // precede delivery, while requests made by Starts, OnDestroy and coroutines wait for
            // the next point (6000.0.71f1: destroyphases, destroycontract, instantiateasync).
            Register(typeof(PL.FixedUpdate.ScriptRunDelayedFixedFrameRate), Destruction.BeginDelivery);
            Register(typeof(PL.FixedUpdate.ScriptRunDelayedFixedFrameRate), Destruction.DeliverRequested);
            // Invokes come due at the fixed steps too (measured, tests/projects/waitforseconds:
            // Invoke(0.3) from Update runs inside a fixed step); see Invokes for the clock.
            Register(typeof(PL.FixedUpdate.ScriptRunDelayedFixedFrameRate), () =>
            {
                Invokes.Run();
                Coroutines.Run(Coroutines.Phase.FixedUpdate);
            });
            Register(typeof(PL.Update.ScriptRunBehaviourUpdate), Lifecycle.RunUpdate);
            // Objects enabled or created during Update start at this node, before coroutines
            // (measured: tests/projects/instantiateasync phase markers and lifecycle records).
            Register(typeof(PL.Update.ScriptRunDelayedDynamicFrameRate), Destruction.BeginDelivery);
            Register(typeof(PL.Update.ScriptRunDelayedDynamicFrameRate), Lifecycle.RunPendingStarts);
            Register(typeof(PL.Update.ScriptRunDelayedDynamicFrameRate), Destruction.DeliverRequested);
            Register(typeof(PL.Update.ScriptRunDelayedDynamicFrameRate), () =>
            {
                Invokes.Run();
                Coroutines.Run(Coroutines.Phase.Update);
            });
            Register(typeof(PL.Update.ScriptRunDelayedTasks), MainThreadContext.Instance.RunPending);
            Register(typeof(PL.PreLateUpdate.ScriptRunBehaviourLateUpdate), Lifecycle.RunLateUpdate);
            Register(typeof(PL.PostLateUpdate.UpdateCustomRenderTextures), CustomRenderTextureManager.UpdateAll);
            // Automatic stop actions and custom loops without the scripting pump retain their
            // end-of-frame fallback. Other releases keep their previous, unmeasured timing.
            Register(typeof(PL.PostLateUpdate.PlayerSendFrameStarted), () =>
            {
                if (!Compat.DestroyPhasesMeasured || !HasDestroyDeliveryPoints) Destruction.RunDelayed();
                Destruction.FlushEndOfFrame();
            });
            Register(typeof(PL.PostLateUpdate.ScriptRunDelayedDynamicFrameRate), Destruction.BeginDelivery);
            Register(typeof(PL.PostLateUpdate.ScriptRunDelayedDynamicFrameRate), () =>
            {
                if (Compat.PendingStartsAfterLateUpdate) Lifecycle.RunPendingStarts();
            });
            Register(typeof(PL.PostLateUpdate.ScriptRunDelayedDynamicFrameRate), Destruction.DeliverRequested);
            Register(typeof(PL.PostLateUpdate.ScriptRunDelayedDynamicFrameRate), () =>
            {
                if (Compat.InvokeTimingMeasured) Invokes.Run();
            });
            Register(typeof(PL.PostLateUpdate.UpdateAllRenderers), NativeInput.BeforeRenderUpdate);
            Register(typeof(PL.PostLateUpdate.UpdateAllRenderers), Application.Internal_BeforeRender);
            // A coroutine's WaitForEndOfFrame resumes only on a frame that renders the screen, as
            // the interval latched when the frame began decides (measured: tests/projects/coreapis).
            Register(typeof(PL.PostLateUpdate.TriggerEndOfFrameCallbacks), () =>
            {
                if (Compat.DestroyPhasesMeasured) s_EndOfFrameAfterLoop = true;
                else if (UnityEngine.Rendering.OnDemandRendering.RendersThisFrame) Coroutines.Run(Coroutines.Phase.EndOfFrame);
            });
            Register(typeof(PL.PostLateUpdate.PlayerSendFrameComplete), Destruction.FlushEndOfFrame);
            Register(typeof(PL.PostLateUpdate.InputEndFrame), Input.EndFrame);
            Register(typeof(PL.PostLateUpdate.ProfilerEndFrame), Unbound.Runtime.NativePlugins.EndFrame);
            RegisterFrameCleanup(Unbound.Runtime.GraphicsFences.EndFrame);
            Register(typeof(PL.EarlyUpdate.DispatchEventQueueEvents), Unbound.Runtime.NativePlugins.DispatchEvents);
            // Camera callbacks, OnGUI and WaitForEndOfFrame read the count of the frames before
            // this one, and the next Update reads it advanced; it advances on skipped frames too
            // (measured: tests/projects/coreapis). GUIClearEvents is the first node after the
            // end-of-frame callbacks; the exact point between them and the next Update is not measured.
            Register(typeof(PL.PostLateUpdate.GUIClearEvents), AdvanceRenderedFrameCount);
            Register(typeof(PL.PostLateUpdate.ObjectDispatcherPostLateUpdate), ObjectDispatch.PostLateUpdate);
        }

        static void AdvanceRenderedFrameCount()
        {
            if (Compat.DestroyPhasesMeasured) s_AdvanceAfterLoop = true;
            else
            {
                Time.s_RenderedFrameCount++;
                CleanupFrame();
            }
        }

        static void AfterLoop()
        {
            bool endOfFrame = s_EndOfFrameAfterLoop;
            bool advance = s_AdvanceAfterLoop;
            s_EndOfFrameAfterLoop = s_AdvanceAfterLoop = false;
            // Automatic cameras render outside the public loop, including custom tail systems.
            // Explicit Camera.Render calls remain synchronous at their caller's current point.
            if (Compat.RenderingAfterPublicLoop)
            {
                bool timed = Profiling.ProfilerCore.DetailedTimingActive;
                long t0 = timed ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                FrameTimings.BeginRendering();
                try { s_FrameRendering?.Invoke(); }
                catch (Exception e) { Debug.LogException(e); }
                FrameTimings.EndRendering();
                if (timed)
                    Profiling.ProfilerCore.AddBucketTicks(Profiling.ProfilerCore.BucketRendering, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
            }
            // In the measured Editor, these coroutine resumes follow every public loop leaf.
            // They still see the previous rendered-frame count (destroyphases, coreapis).
            // Opening a saved scene in Single mode and entering Play in the same Editor update
            // defers completion. A scene that was already open can complete in frame zero
            // (tests/projects/eofstartup).
            if (endOfFrame && UnityEngine.Rendering.OnDemandRendering.RendersThisFrame &&
                (!Compat.RenderingAfterPublicLoop || !s_DeferFirstEndOfFrame || s_EnteredPlayMode))
            {
                Coroutines.Run(Coroutines.Phase.EndOfFrame);
                if (Compat.RenderingAfterPublicLoop) AwaitableScheduler.RunEndOfFrame();
            }
            if (advance)
            {
                Time.s_RenderedFrameCount++;
                CleanupFrame();
            }
        }

        /// <summary>Drawing cleanup and screenshot writes follow end-of-frame coroutine drawing.
        /// Other releases retain their original GUIClearEvents delivery.</summary>
        internal static void RegisterFrameCleanup(Action action) => s_FrameCleanup.Add(action);

        internal static void RegisterFrameRendering(Action action) => s_FrameRendering += action;

        static void CleanupFrame()
        {
            for (int i = 0; i < s_FrameCleanup.Count; i++)
            {
                try { s_FrameCleanup[i](); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        /// <summary>Engine code that runs where Unity runs the system of the given type, after the
        /// actions already there. Copy-on-write: a registration while the node runs (a system
        /// first used inside another's action) leaves the list the run reads unchanged; the run
        /// still reaches the appended action (<see cref="RunActions"/>), as it would had the system
        /// been registered before, Unity's own systems all being there from the start.</summary>
        internal static void Register(Type system, Action action)
        {
            bool existed = s_Engine.TryGetValue(system, out var list);
            var next = existed ? new List<Action>(list) : new List<Action>();
            next.Add(action);
            s_Engine[system] = next;
            s_EngineVersion++;
            if (!existed) s_EngineKeyVersion++;
        }

        /// <summary>The engine actions registered at the system of the given type (for tests).</summary>
        internal static IReadOnlyList<Action> Registered(Type system) =>
            s_Engine.TryGetValue(system, out var list) ? list : Array.Empty<Action>();

        /// <summary>Runs an engine action before the existing actions at this same system node; a
        /// registration while the node runs takes effect from its next run.</summary>
        internal static void RegisterFirst(Type system, Action action)
        {
            // Keep any node invocation already enumerating its old list unchanged.
            var next = new List<Action> { action };
            bool existed = s_Engine.TryGetValue(system, out var list);
            if (existed) next.AddRange(list);
            s_Engine[system] = next;
            s_EngineVersion++;
            if (!existed) s_EngineKeyVersion++;
        }

        internal static PlayerLoopSystem DefaultLoop()
        {
            var phases = new[]
            {
                typeof(PL.TimeUpdate), typeof(PL.Initialization), typeof(PL.EarlyUpdate), typeof(PL.FixedUpdate),
                typeof(PL.PreUpdate), typeof(PL.Update), typeof(PL.PreLateUpdate), typeof(PL.PostLateUpdate),
            };
            if (Compat.DestroyPhasesMeasured) return MeasuredDefaultLoop(phases);
            var root = new PlayerLoopSystem { subSystemList = new PlayerLoopSystem[phases.Length] };
            for (int i = 0; i < phases.Length; i++)
            {
                var nested = GetPhaseNestedTypes(phases[i], BindingFlags.Public);
                var subs = new List<PlayerLoopSystem>();
                foreach (var t in nested)
                    if (t.GetCustomAttribute<ObsoleteAttribute>() == null)
                        subs.Add(new PlayerLoopSystem { type = t });
                root.subSystemList[i] = new PlayerLoopSystem { type = phases[i], subSystemList = subs.ToArray() };
            }
            return root;
        }

        static Type[] GetPhaseNestedTypes(
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicNestedTypes | DynamicallyAccessedMemberTypes.NonPublicNestedTypes)] Type phase,
            BindingFlags flags) => phase.GetNestedTypes(flags);

        static Type GetPhaseNestedType(
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicNestedTypes | DynamicallyAccessedMemberTypes.NonPublicNestedTypes)] Type phase,
            string name) => phase.GetNestedType(name, BindingFlags.Public | BindingFlags.NonPublic);

        /// <summary>Preserves nested PlayerLoop leaf types under AOT trimming and seeds the current
        /// loop plus canvas systems for standalone mobile hosts that drive frames without desktop
        /// FrameInput.</summary>
        internal static void EnsureInitializedForStandalone()
        {
            _ = GetPhaseNestedTypes(typeof(PL.TimeUpdate), BindingFlags.Public | BindingFlags.NonPublic);
            _ = GetPhaseNestedTypes(typeof(PL.Initialization), BindingFlags.Public | BindingFlags.NonPublic);
            _ = GetPhaseNestedTypes(typeof(PL.EarlyUpdate), BindingFlags.Public | BindingFlags.NonPublic);
            _ = GetPhaseNestedTypes(typeof(PL.FixedUpdate), BindingFlags.Public | BindingFlags.NonPublic);
            _ = GetPhaseNestedTypes(typeof(PL.PreUpdate), BindingFlags.Public | BindingFlags.NonPublic);
            _ = GetPhaseNestedTypes(typeof(PL.Update), BindingFlags.Public | BindingFlags.NonPublic);
            _ = GetPhaseNestedTypes(typeof(PL.PreLateUpdate), BindingFlags.Public | BindingFlags.NonPublic);
            _ = GetPhaseNestedTypes(typeof(PL.PostLateUpdate), BindingFlags.Public | BindingFlags.NonPublic);
            CanvasSystem.EnsureRegistered();
            FrameBuilder.EnsureRegistered();
            GuiDispatch.EnsureRegistered();
            _ = CurrentLoop;
            s_Booted = true;
            SyncPacingToNative();
        }

        /// <summary>Executes one standalone player-loop frame (including custom script-inserted
        /// PlayerLoopSystem delegates, fixed steps, coroutines, invokes, canvases, and end-of-frame
        /// callbacks) without requiring desktop FrameInput.</summary>
        internal static void StepStandaloneFrame(double deltaTime)
        {
            FrameTimings.BeginFrame();
            Time.BeginFrame(deltaTime);
            ReflectionProbe.BeginFrame();
            SceneManagerInternal.PreparePending();

            var loop = CurrentLoop;
            if (loop.subSystemList != null)
            {
                var phases = EnsureCompiledPhases(loop, out int planEngineVersion, out int planKeyVersion);
                for (int i = 0; i < phases.Length; i++)
                {
                    ref readonly var phase = ref phases[i];
                    if (s_EngineKeyVersion != planKeyVersion)
                    {
                        if (phase.IsFixedUpdate) RunFixedSteps(phase.RawPhase);
                        else RunSystem(phase.RawPhase);
                    }
                    else
                    {
                        if (phase.IsFixedUpdate) RunFixedStepsCompiled(in phase, planEngineVersion, planKeyVersion);
                        else RunCompiledNodes(in phase, planEngineVersion, planKeyVersion);
                    }
                    Jobs.JobSystem.Flush();
                }
            }
            AfterLoop();
            if (EditorSession.InteractiveEditMode && EditModeView.RenderSceneInPlayMode)
                EditModeView.RenderSceneViewOnly();
            if (!s_EnteredPlayMode)
            {
                AnimationSystem.EndPlayModeEntry();
                s_EnteredPlayMode = true;
                if (EditorSession.PlayPerfEnabled)
                    EditorSession.PlayPerfLog($"FirstPlayFrameDone frame={Time.frameCount}");
            }
            Safety.EndFrame();
            Jobs.JobSystem.ReclaimFinishedRecords();
            FrameTimings.Present();
        }

        static string[] s_MeasuredLoopLeaves;

        // The active loop is not the set of public API structs. Its order and internal leaves
        // come from destroycontract's loop.leaves reference for this compatibility profile.
        static PlayerLoopSystem MeasuredDefaultLoop(Type[] phases)
        {
            if (s_MeasuredLoopLeaves == null)
            {
                using var stream = typeof(PlayerLoopDriver).Assembly.GetManifestResourceStream($"Unbound.PlayerLoop.unity-{Compat.Measured6000_0}.json");
                if (stream == null) throw new InvalidOperationException("The measured player-loop profile is missing.");
                s_MeasuredLoopLeaves = System.Text.Json.JsonSerializer.Deserialize<string[]>(stream);
            }
            var root = new PlayerLoopSystem { subSystemList = new PlayerLoopSystem[phases.Length] };
            for (int i = 0; i < phases.Length; i++)
            {
                var subs = new List<PlayerLoopSystem>();
                string prefix = phases[i].Name + ".";
                foreach (string name in s_MeasuredLoopLeaves)
                {
                    if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    var type = GetPhaseNestedType(phases[i], name.Substring(prefix.Length));
                    if (type == null)
                    {
                        if (ProjectInfo.IsAndroidPlayer) continue;
                        throw new InvalidOperationException("The player-loop profile requires " + name + ". Regenerate the compatibility API.");
                    }
                    subs.Add(new PlayerLoopSystem { type = type });
                }
                root.subSystemList[i] = new PlayerLoopSystem { type = phases[i], subSystemList = subs.ToArray() };
            }
            return root;
        }

        static int s_SignalQuit;
        static System.Runtime.InteropServices.PosixSignalRegistration s_SigTerm, s_SigInt;

        /// <summary>SIGTERM and SIGINT end the run like closing the window (the game's quit
        /// callbacks run, OnApplicationQuit saves); a second signal ends the process at once.</summary>
        internal static void HandleTerminationSignals()
        {
            if (s_SigTerm != null) return;
            void OnSignal(System.Runtime.InteropServices.PosixSignalContext context)
            {
                if (System.Threading.Interlocked.Increment(ref s_SignalQuit) == 1) context.Cancel = true;
            }
            s_SigTerm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, OnSignal);
            s_SigInt = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGINT, OnSignal);
        }

        internal static void RequestQuit(int exitCode, bool editorExit = false)
        {
            s_EditorExit = editorExit;
            s_QuitRequested = true;
            s_ExitCode = exitCode;
        }

        /// <summary>Runs the game's start: runtime initializers around the first scene load.</summary>
        internal static void Boot(string firstScene) => Boot(firstScene, false);

        /// <summary>Starts the Editor in Edit mode (`unbound test`): the editor domain loads and the
        /// scene, if any, opens without playing; editor code enters Play mode itself.</summary>
        internal static void BootEditMode(string firstScene)
        {
            s_MainThreadId = Thread.CurrentThread.ManagedThreadId;
            MainThreadContext.Instance.InstallCurrentDomainContext(force: true);
            FrameBuilder.EnsureRegistered();
            AssetImporters.EnsureRegistered();
            CanvasSystem.EnsureRegistered();
            GuiDispatch.EnsureRegistered();
            EditorHooks.Current.EnsureEditorApplicationRegistered();
            EditorSession.StartedInEditMode = true;
            EditorSession.IsPlaying = false;
            if (EditorHooks.Current.VirtualPlayerSynchronizesPlayMode)
            {
                LoadNativePlugins();
                PrepareEditorPipelineTag();
            }
            EditorHooks.Current.OnBeforeEditModeBoot();
            if (!string.IsNullOrEmpty(firstScene))
            {
                try
                {
                    SceneManagerInternal.LoadPath(firstScene);
                    EditorSession.NoteSingleSceneOpened();
                    EditorSession.QueuePlayerLoopUpdate();
                    if (EditorSession.InteractiveEditMode)
                    {
                        // Clear any dirtiness recorded by [ExecuteAlways] Awake/OnEnable during
                        // initial Edit-mode scene open so unmodified scenes start clean (matching
                        // EditorSession.RestoreOpenScenesSnapshot).
                        EditorHooks.Current.FlushUndoDirtiness();
                        foreach (var scene in SceneRegistry.Loaded)
                        {
                            if (scene != null && !SceneRegistry.IsDontDestroyOnLoad(scene))
                            {
                                scene.IsDirty = false;
                                scene.DirtyID = 0;
                            }
                        }
                    }
                }
                catch (Exception e) { Debug.LogException(e); }
            }
            s_Booted = true;
        }

        /// <summary>Play mode was entered from Edit mode: EnteredPlayMode follows its first frame.</summary>
        internal static void RestartPlayMode(bool deferFirstEndOfFrame)
        {
            s_EnteredPlayMode = false;
            s_DeferFirstEndOfFrame = deferFirstEndOfFrame;
            UnityEngine.Analytics.AnalyticsSessionInfo.BeginPlaySession();
            AnimationSystem.BeginPlayMode();
            CustomRenderTextureManager.BeginPlayMode();
            UnityEngine.SendMouseEvents.Reset();
        }

        /// <summary>Direct Play's startup scene (none without one), its build index from Play mode's
        /// list as the file has it, which holds the scene the Editor has open as Play mode starts (a
        /// stale path answered by its GUID); EditorInitialization.BeforePlayMode fixes the list
        /// again after the editor code of the start has run.</summary>
        internal static SceneData PrepareStartupScene(string firstScene)
        {
            if (!ProjectInfo.IsAndroidPlayer)
                EditorHooks.Current.BeginPlayModeBuildSceneList(string.IsNullOrEmpty(firstScene) ? Array.Empty<string>() : new[] { firstScene });
            return string.IsNullOrEmpty(firstScene) ? null : SceneManagerInternal.PreparePlayModeScene(firstScene);
        }

        static void Boot(string firstScene, bool unused)
        {
            var swBoot = ProjectInfo.IsAndroidPlayer ? System.Diagnostics.Stopwatch.StartNew() : null;
            // Direct Play opens its startup scene and starts it in the same setup.
            s_DeferFirstEndOfFrame = !string.IsNullOrEmpty(firstScene);
            AnimationSystem.BeginPlayMode();
            CustomRenderTextureManager.BeginPlayMode();
            var initialScene = PrepareStartupScene(firstScene);
            long tPrep = swBoot?.ElapsedMilliseconds ?? 0;
            s_MainThreadId = Thread.CurrentThread.ManagedThreadId;
            LoadNativePlugins();
            MainThreadContext.Instance.InstallCurrentDomainContext(force: true);
            AssetImporters.EnsureRegistered();
            FrameBuilder.EnsureRegistered();
            CanvasSystem.EnsureRegistered();
            // UnityGUI draws after the overlay canvases.
            GuiDispatch.EnsureRegistered();
            PrepareEditorPipelineTag();
            long tReg = swBoot?.ElapsedMilliseconds ?? 0;
            if (!ProjectInfo.IsStandalonePlayer)
            {
                // Play mode runs inside the Editor: its editor code prepares Play mode first.
                EditorHooks.Current.OnBeforePlayModeBoot(initialScene);
                if (s_QuitRequested) return;
                if (!Application.IsPlayingRuntime)
                {
                    // Direct Play refused entry (for example unsaved edits with scene reload enabled);
                    // preserve the open Edit-mode scene and stay in Edit mode without launching clones.
                    EditorSession.StartedInEditMode = true;
                    s_Booted = true;
                    return;
                }
                // Activate any Multiplayer Play Mode virtual players requested via --virtual-player.
                EditorHooks.Current.ActivateRequestedVirtualPlayers();
            }
            // Each Play mode is an analytics session, counted in the project's preferences.
            UnityEngine.Analytics.AnalyticsSessionInfo.BeginPlaySession();
            UnityEngine.Time.PlayStarting();
            if (ProjectInfo.IsStandalonePlayer)
                PreloadPlayerAssets();
            long tPreload = swBoot?.ElapsedMilliseconds ?? 0;
            RuntimeInitializers.Run(RuntimeInitializeLoadType.SubsystemRegistration);
            RuntimeInitializers.Run(RuntimeInitializeLoadType.AfterAssembliesLoaded);
            RuntimeInitializers.Run(RuntimeInitializeLoadType.BeforeSplashScreen);
            long tInits = swBoot?.ElapsedMilliseconds ?? 0;
            long firstSceneStart = StageProfile.BeginTimestamp();
            if (EditorSession.PlaysStartSceneAsOpened)
            {
                // Options that keep the scene: the one Edit mode opened plays, not loaded again;
                // what its Edit mode drew was validated first, as for a loaded start scene.
                EditorHooks.Current.ValidateDrawnMaterialsBeforePlay(initialScene);
                RuntimeInitializers.Run(RuntimeInitializeLoadType.BeforeSceneLoad);
                EditorSession.PlayOpenScenes(reloaded: false);
            }
            else if (EditorSession.TakeDirectPlayReload(out var directReload, out var directFirstScene))
            {
                try
                {
                    EditorHooks.Current.OpenPreparedSceneSetup(
                        directReload, playModeEntry: true, firstPrepared: directFirstScene ?? initialScene);
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                }
            }
            else if (!string.IsNullOrEmpty(firstScene))
            {
                try
                {
                    SceneManagerInternal.LoadPath(firstScene, playModeEntry: true, prepared: initialScene);
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                }
            }
            else RuntimeInitializers.Run(RuntimeInitializeLoadType.BeforeSceneLoad);
            long tScene = swBoot?.ElapsedMilliseconds ?? 0;
            SendPlayModeStart();
            RuntimeInitializers.Run(RuntimeInitializeLoadType.AfterSceneLoad);
            if (firstSceneStart != 0L)
            {
                string loadedSceneName = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
                if (string.IsNullOrEmpty(loadedSceneName) && !string.IsNullOrEmpty(firstScene))
                    loadedSceneName = System.IO.Path.GetFileNameWithoutExtension(firstScene);
                StageProfile.EmitFirstSceneLoad(loadedSceneName, StageProfile.ElapsedMsSince(firstSceneStart));
            }
            long tAfter = swBoot?.ElapsedMilliseconds ?? 0;
            if (swBoot != null)
            {
                Native.Log(0, $"Unbound: PlayerLoopDriver.Boot prep={tPrep}ms reg={tReg - tPrep}ms preload={tPreload - tReg}ms inits={tInits - tPreload}ms scene={tScene - tInits}ms after={tAfter - tScene}ms");
            }
            if (!ProjectInfo.IsStandalonePlayer) EditorHooks.Current.MarkActiveEditorTrackersDirtyForPlayMode();
            s_Booted = true;
        }

        static void LoadNativePlugins()
        {
            NativePlugins.Boot();
            NativePlugins.Preload(GameDomain.PreloadedNativePlugins);
        }

        /// <summary>Loads PlayerSettings.preloadedAssets before RuntimeInitializeOnLoadMethod
        /// callbacks and the first scene in standalone Android players, keeping strong references
        /// in PlayerSettings.s_Preloaded so singleton ScriptableObjects (e.g. LocalizationSettings)
        /// stay live for Object.FindFirstObjectByType.</summary>
        internal static void PreloadPlayerAssets()
        {
            var refs = PreloadedAssets.Refs;
            if (refs == null || refs.Count == 0) return;
            var loaded = new List<UnityEngine.Object>(refs.Count);
            foreach (var (guid, fileId) in refs)
            {
                if (string.IsNullOrEmpty(guid) || fileId == 0) continue;
                try
                {
                    var obj = AssetDatabaseRuntime.Load(guid, fileId, typeof(UnityEngine.Object));
                    if (obj != null) loaded.Add(obj);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound: failed preloading PlayerSettings asset {guid} ({fileId}): {e.Message}");
                }
            }
            PreloadedAssets.Loaded = loaded.ToArray();
        }

        static void PrepareEditorPipelineTag()
        {
            try { UnityEngine.Rendering.RenderPipelineManager.ActivateConfiguredPipelineTag(); }
            catch (Exception e) { Debug.LogException(e); }
        }

        /// <summary>Entering Play mode, after the first scene's objects woke up and before the
        /// AfterSceneLoad initializers, the Editor sends OnApplicationPause(false) and then
        /// OnApplicationFocus(true) to every behaviour of the active objects, disabled ones too
        /// (measured: tests/projects/messages).</summary>
        internal static void SendPlayModeStart()
        {
            Application.Internal_SetFocusState(true);
            Lifecycle.BroadcastByObject(m => m.OnApplicationPause, false);
            Lifecycle.BroadcastByObject(m => m.OnApplicationFocus, true);
        }

        /// <summary>The window gained or lost the focus: between frames, the Editor sends
        /// OnApplicationFocus to every behaviour of the active objects (disabled ones too) and no
        /// OnApplicationPause (measured: tests/projects/messages).</summary>
        static void FocusChanged(bool focused)
        {
            Application.Internal_FocusChanged(focused);
            Lifecycle.BroadcastByObject(m => m.OnApplicationFocus, focused);
        }

        internal static unsafe void Tick(FrameInput* input)
        {
            if (!s_Booted) return;
            bool stagePerf = StageProfile.IsEnabled;
            long stageTickStart = stagePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            FrameTimings.BeginFrame();
            if ((input->QuitRequested != 0 || System.Threading.Volatile.Read(ref s_SignalQuit) != 0) && Application.Internal_WantsToQuit())
                s_QuitRequested = true;
            s_Input = input;
            EditorSession.ApplyRequest();
            if (!Application.IsPlayingRuntime)
            {
                EditModeFrame(input);
                return;
            }
            if (EditorSession.InteractiveEditMode && !EditModeView.NativeOverlayOwnsShortcuts && EditModeView.IsPlayToggleShortcut(input))
            {
                EditModeView.TogglePlayModeShortcut();
                Jobs.JobSystem.Flush();
                Safety.EndFrame();
                Jobs.JobSystem.ReclaimFinishedRecords();
                s_Input = null;
                FrameTimings.Present();
                if (s_QuitRequested) Quit();
                return;
            }
            if ((input->Focused != 0) != Application.isFocused) FocusChanged(input->Focused != 0);
            if (PauseShortcut(input)) EditorHooks.Current.IsPaused = !EditorHooks.Current.IsPaused;
            if (EditorHooks.Current.IsPaused && !EditorHooks.Current.TakeStep())
            {
                PausedFrame(input);
                return;
            }
            if (EditorSession.InteractiveEditMode)
            {
                if (IsSceneViewInputOwned(input))
                    EditModeView.ProcessPlayModeInput(input);
                else
                    EditModeView.ResetPlayModeInputState();
            }
            var loop = CurrentLoop;
            if (loop.subSystemList != null)
            {
                var phases = EnsureCompiledPhases(loop, out int planEngineVersion, out int planKeyVersion);
                for (int i = 0; i < phases.Length; i++)
                {
                    ref readonly var phase = ref phases[i];
                    if (s_EngineKeyVersion != planKeyVersion)
                    {
                        if (phase.IsFixedUpdate) RunFixedSteps(phase.RawPhase);
                        else RunSystem(phase.RawPhase);
                    }
                    else
                    {
                        if (phase.IsFixedUpdate) RunFixedStepsCompiled(in phase, planEngineVersion, planKeyVersion);
                        else RunCompiledNodes(in phase, planEngineVersion, planKeyVersion);
                    }
                    // The engine hands the jobs scheduled in a phase to the workers.
                    Jobs.JobSystem.Flush();
                }
            }
            AfterLoop();
            if (EditorSession.InteractiveEditMode && EditModeView.RenderSceneInPlayMode)
                EditModeView.RenderSceneViewOnly();
            if (!s_EnteredPlayMode)
            {
                AnimationSystem.EndPlayModeEntry();
                s_EnteredPlayMode = true;
                if (!ProjectInfo.IsStandalonePlayer)
                {
                    EditorHooks.Current.OnAfterFirstFrame();
                    EditorHooks.Current.RunEditorCallbacksNow();
                }
            }
            // The Editor runs its own input update after each frame of Play mode.
            if (Application.isEditor) NativeInput.EditorUpdate();
            // Allocator.Temp memory lives until the end of the frame; recorders take their sample.
            Safety.EndFrame();
            Jobs.JobSystem.ReclaimFinishedRecords();
            Profiling.ProfilerCore.EndFrame();
            if (stagePerf)
                StageProfile.RecordFrameEnd(System.Diagnostics.Stopwatch.GetTimestamp() - stageTickStart);
            bool paced = input->Paced != 0;
            uint editorFlags = input->EditorFlags;
            Trace.Memory();
            s_Input = null;
            FrameTimings.Present();
            SyncPacingToNative();
            if (s_QuitRequested) Quit();
            else if (paced) Pace(editorFlags);
        }

        /// <summary>A frame of paused Play mode: the Editor's updates run, the game does not.</summary>
        static unsafe void PausedFrame(FrameInput* input)
        {
            Time.HostFrameOutsidePlay(input->FixedStep);
            if (EditorSession.InteractiveEditMode)
            {
                if (IsSceneViewInputOwned(input))
                    EditModeView.ProcessPlayModeInput(input);
                else
                    EditModeView.ResetPlayModeInputState();
            }
            NativeInput.QueuePausedKeyboardConfiguration(input);
            // Input System runs an Editor update before each Editor tick, including during a pause.
            if (Application.isEditor) NativeInput.EditorUpdate();
            MainThreadContext.Instance.RunPending();
            EditorHooks.Current.RunEditorCallbacksNow();
            if (EditorSession.InteractiveEditMode && EditModeView.RenderSceneInPlayMode)
            {
                var prevScreen = Screen.PushTemporarySize(input->ScreenWidth, input->ScreenHeight);
                try { EditModeView.RenderSceneViewOnly(); }
                finally { Screen.PopTemporarySize(prevScreen); }
            }
            Jobs.JobSystem.Flush();
            Safety.EndFrame();
            Jobs.JobSystem.ReclaimFinishedRecords();
            bool paced = input->Paced != 0;
            uint editorFlags = input->EditorFlags;
            s_Input = null;
            FrameTimings.Present();
            SyncPacingToNative();
            if (s_QuitRequested) Quit();
            else if (paced) Pace(editorFlags);
        }

        const int KeyP = 112, KeyLeftShift = 304, KeyRightShift = 303, KeyLeftControl = 306, KeyRightControl = 305;

        /// <summary>The Editor's pause shortcut, Ctrl+Shift+P, pressed this frame.</summary>
        static unsafe bool PauseShortcut(FrameInput* input)
        {
            if (input->Keys == null || input->KeyEvents == null) return false;
            bool Held(int key) => (input->Keys[key >> 3] & (1 << (key & 7))) != 0;
            if (!(Held(KeyLeftControl) || Held(KeyRightControl)) || !(Held(KeyLeftShift) || Held(KeyRightShift))) return false;
            for (int i = 0; i < input->KeyEventCount; i++)
                if (input->KeyEvents[i].Key == KeyP && input->KeyEvents[i].Pressed != 0) return true;
            return false;
        }

        /// <summary>Runs queued Edit-mode script updates, auto-queuing each interactive frame when
        /// Scene View Always Refresh (<see cref="EditModeView.ShowAnimatedMaterials"/>) is enabled.</summary>
        internal static void RunEditModeScriptUpdate()
        {
            if (EditorSession.InteractiveEditMode && EditModeView.ShowAnimatedMaterials)
                EditorSession.QueuePlayerLoopUpdate();
            EditorSession.RunQueuedEditModeUpdate();
        }

        /// <summary>An Edit mode frame: the Editor's own updates and editor callbacks; no scene plays.</summary>
        static unsafe void EditModeFrame(FrameInput* input)
        {
            EditorSession.BeginEditModeFrame();
            Time.HostFrameOutsidePlay(input->FixedStep);
            UpdateInput();
            if (EditorSession.InteractiveEditMode)
                EditModeView.ProcessInput(input);
            MainThreadContext.Instance.RunPending();
            if (!Application.IsPlayingRuntime)
            {
                bool timed = Profiling.ProfilerCore.DetailedTimingActive;
                long t0 = timed ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                RunEditModeScriptUpdate();
                EditorHooks.Current.RunEditorCallbacksNow();
                if (timed)
                {
                    long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                    Profiling.ProfilerCore.AddBucketTicks(Profiling.ProfilerCore.BucketScripts, t1 - t0);
                    t0 = t1;
                }
                if (EditorSession.InteractiveEditMode)
                    EditModeView.RenderFrame();
                if (timed)
                {
                    long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
                    Profiling.ProfilerCore.AddBucketTicks(Profiling.ProfilerCore.BucketRendering, t2 - t0);
                }
            }
            Jobs.JobSystem.Flush();
            Safety.EndFrame();
            Jobs.JobSystem.ReclaimFinishedRecords();
            Profiling.ProfilerCore.EndFrame();
            s_Input = null;
            FrameTimings.Present();
            SyncPacingToNative();
            if (s_QuitRequested) Quit();
        }

        static readonly System.Diagnostics.Stopwatch s_FrameClock = System.Diagnostics.Stopwatch.StartNew();
        static double s_NextFrameAt;

        /// <summary>The vertical sync last asked of the window: 0 off, 1 on, -1 not yet.</summary>
        static int s_PresentedVSync = -1;
        /// <summary>Last pacing tuple pushed via lock-free native FFI (unset sentinel = <see cref="int.MinValue"/>).</summary>
        static int s_ReportedVSyncCount = int.MinValue;
        static int s_ReportedTargetFrameRate = int.MinValue;

        /// <summary>Pushes <see cref="QualitySettings.vSyncCount"/> and
        /// <see cref="Application.targetFrameRate"/> to the native host when either changes so the
        /// desktop host can pace frames after swapchain presentation without sleeping inside
        /// <see cref="Tick"/>. Steady-state frames perform zero FFI calls and zero allocations.</summary>
        internal static void SyncPacingToNative()
        {
            int vSyncCount = QualitySettings.vSyncCount;
            int target = Application.targetFrameRate;
            if (vSyncCount == s_ReportedVSyncCount && target == s_ReportedTargetFrameRate)
                return;
            if (Native.SetPresentationPacing(vSyncCount, target))
            {
                s_ReportedVSyncCount = vSyncCount;
                s_ReportedTargetFrameRate = target;
            }
        }

        /// <summary>Resets cached native pacing sync state (for unit tests).</summary>
        internal static void ResetPacingSyncCache()
        {
            s_ReportedVSyncCount = int.MinValue;
            s_ReportedTargetFrameRate = int.MinValue;
        }

        /// <summary>The window's vertical sync for <paramref name="vSyncCount"/>, when it differs
        /// from the one last asked (<paramref name="presented"/>, updated): frames wait for the
        /// vertical sync only while vSyncCount is above 0 (Unity 6000.0 QualitySettings.vSyncCount:
        /// with 0, rendering is not synchronized; the count's divisor is paced here).</summary>
        internal static string VSyncRequest(ref int presented, int vSyncCount)
        {
            int vsync = vSyncCount != 0 ? 1 : 0;
            if (vsync == presented) return null;
            presented = vsync;
            return vsync == 1 ? "1" : "0";
        }

        /// <summary>Effective VSync count for frame pacing: standalone players honor
        /// <see cref="QualitySettings.vSyncCount"/>; Editor GUI Play Mode follows the Game View VSync
        /// toggle passed through <see cref="FrameInput.EditorFlags"/> (leaving
        /// <see cref="QualitySettings.vSyncCount"/> unchanged for scripts).</summary>
        internal static int EffectiveVSyncCount(int qualityVSyncCount, uint editorFlags)
        {
            if ((editorFlags & FrameInput.EditorFlagVSyncOverride) != 0)
                return (editorFlags & FrameInput.EditorFlagVSyncEnabled) != 0 ? 1 : 0;
            return qualityVSyncCount;
        }

        /// <summary>Unity's frame rate cap: without vertical sync (<c>vSyncCount</c> 0) a frame
        /// lasts at least <c>1 / targetFrameRate</c>; the wait is at the end of the frame.</summary>
        static void Pace(uint editorFlags)
        {
            int effectiveVSync = EffectiveVSyncCount(QualitySettings.vSyncCount, editorFlags);
            if (VSyncRequest(ref s_PresentedVSync, effectiveVSync) is string vsync)
                Native.Call("vsync", vsync);
            int target = Application.targetFrameRate;
            double now = s_FrameClock.Elapsed.TotalSeconds;
            double period = FramePeriod(target, effectiveVSync);
            if (period == 0)
            {
                s_NextFrameAt = now;
                return;
            }
            // A late frame starts the schedule again rather than racing to catch up.
            s_NextFrameAt = Math.Max(s_NextFrameAt + period, now);
            double wait = s_NextFrameAt - now;
            // Sleep most of the wait, then yield the last millisecond away for precision.
            if (wait > 0.002) System.Threading.Thread.Sleep(TimeSpan.FromSeconds(wait - 0.0015));
            while (s_FrameClock.Elapsed.TotalSeconds < s_NextFrameAt) System.Threading.Thread.Yield();
        }

        /// <summary>Uses the physical host refresh for pacing. Screen's public resolution
        /// answer independently follows the Editor. Present is scheduled 5% early so it does
        /// not miss the compositor's refresh deadline.</summary>
        internal static double FramePeriod(int target, int vSyncCount)
        {
            if (vSyncCount != 0) return vSyncCount / Screen.HostRefreshRate * 0.95;
            return target > 0 ? 1.0 / target : 0;
        }

        /// <summary>The fixed steps the game clock has reached: the first at fixed time 0 in the
        /// first frame, then one each time the fixed clock plus a step is not past the game clock
        /// (whose frame delta maximumDeltaTime already clamps: no other limit). Measured:
        /// tests/projects/messages, 17 steps after a 0.7 s frame, the fixed clock within a step
        /// behind the game clock after every frame's steps.</summary>
        static CompiledPhase[] EnsureCompiledPhases(PlayerLoopSystem loop, out int engineVersion, out int keyVersion)
        {
            engineVersion = s_EngineVersion;
            keyVersion = s_EngineKeyVersion;
            if (s_CompiledPhases != null
                && s_PlanLoopVersion == s_LoopVersion
                && ReferenceEquals(s_PlanSubSystems, loop.subSystemList)
                && s_PlanEngineVersion == engineVersion
                && s_PlanEngineKeyVersion == keyVersion
                && s_PlanEngineCount == s_Engine.Count
                && PlanMatchesEngine(s_CompiledPhases))
                return s_CompiledPhases;

            var subs = loop.subSystemList;
            var phases = new CompiledPhase[subs.Length];
            var activeScratch = new List<CompiledNode>(32);
            var flatScratch = new List<PlayerLoopSystem>(64);
            for (int i = 0; i < subs.Length; i++)
            {
                activeScratch.Clear();
                flatScratch.Clear();
                CollectCompiledNodes(subs[i], activeScratch, flatScratch);
                phases[i] = new CompiledPhase(
                    subs[i].type == typeof(PL.FixedUpdate),
                    activeScratch.Count == 0 ? Array.Empty<CompiledNode>() : activeScratch.ToArray(),
                    flatScratch.Count == 0 ? Array.Empty<PlayerLoopSystem>() : flatScratch.ToArray(),
                    subs[i]);
            }
            s_CompiledPhases = phases;
            s_PlanSubSystems = subs;
            s_PlanLoopVersion = s_LoopVersion;
            s_PlanEngineVersion = engineVersion;
            s_PlanEngineKeyVersion = keyVersion;
            s_PlanEngineCount = s_Engine.Count;
            return phases;
        }

        // Detects direct reflection restores of s_Engine that preserve Count and versions.
        static bool PlanMatchesEngine(CompiledPhase[] phases)
        {
            for (int i = 0; i < phases.Length; i++)
            {
                var nodes = phases[i].Nodes;
                for (int j = 0; j < nodes.Length; j++)
                {
                    ref readonly var node = ref nodes[j];
                    if (node.Actions == null)
                    {
                        if (node.Type != null && s_Engine.ContainsKey(node.Type))
                            return false;
                        continue;
                    }
                    if (!s_Engine.TryGetValue(node.Type, out var current) || !ReferenceEquals(current, node.Actions))
                        return false;
                }
            }
            return true;
        }

        static void CollectCompiledNodes(PlayerLoopSystem system, List<CompiledNode> activeInto, List<PlayerLoopSystem> flatInto)
        {
            int flatIndex = flatInto.Count;
            flatInto.Add(system);
            List<Action> actions = null;
            if (system.type != null) s_Engine.TryGetValue(system.type, out actions);
            if (actions != null || system.updateDelegate != null)
                activeInto.Add(new CompiledNode(system.type, actions, system.updateDelegate, flatIndex));
            if (system.subSystemList != null)
            {
                for (int i = 0; i < system.subSystemList.Length; i++)
                    CollectCompiledNodes(system.subSystemList[i], activeInto, flatInto);
            }
        }

        static void RunFixedStepsCompiled(in CompiledPhase phase, int planEngineVersion, int planKeyVersion)
        {
            bool first = !Time.s_FixedStarted;
            Time.s_FixedStarted = true;
            while (first || Time.s_FixedTime + Time.FixedClockDuration <= Time.s_Time + 1e-7)
            {
                if (!first)
                {
                    Time.s_FixedTime += Time.FixedClockDuration;
                    Time.s_FixedUnscaledTime = Time.s_UnscaledTime - (Time.s_Time - Time.s_FixedTime);
                }
                first = false;
                Time.s_InFixedTimeStep = true;
                try
                {
                    if (s_EngineKeyVersion != planKeyVersion) RunSystem(phase.RawPhase);
                    else RunCompiledNodes(in phase, planEngineVersion, planKeyVersion);
                }
                finally
                {
                    Time.s_InFixedTimeStep = false;
                }
            }
        }

        static void RunCompiledNodes(in CompiledPhase phase, int planEngineVersion, int planKeyVersion)
        {
            var nodes = phase.Nodes;
            bool timed = Profiling.ProfilerCore.DetailedTimingActive;
            for (int i = 0; i < nodes.Length; i++)
            {
                ref readonly var node = ref nodes[i];
                var actions = node.Actions;
                if (s_EngineVersion != planEngineVersion && node.Type != null)
                    s_Engine.TryGetValue(node.Type, out actions);
                long t0 = timed ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                if (actions != null)
                    RunActions(node.Type, actions);
                if (node.Delegate != null)
                {
                    try { node.Delegate(); }
                    catch (Exception e) { Debug.LogException(e); }
                }
                if (timed)
                {
                    long dt = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                    Profiling.ProfilerCore.AddBucketTicks(node.ProfileBucket, dt);
                }
                // A mid-phase registration of a new engine node key may target a later node in this
                // same phase that was omitted from the compiled active list: finish via the full
                // pre-order node array from the next position onward.
                if (s_EngineKeyVersion != planKeyVersion)
                {
                    RunFlatRemainder(phase.FlatAll, node.FlatIndex + 1);
                    return;
                }
            }
        }

        static void RunFlatRemainder(PlayerLoopSystem[] flatAll, int startIndex)
        {
            for (int i = startIndex; i < flatAll.Length; i++)
            {
                ref readonly var sys = ref flatAll[i];
                if (sys.type != null && s_Engine.TryGetValue(sys.type, out var actions))
                    RunActions(sys.type, actions);
                if (sys.updateDelegate != null)
                {
                    try { sys.updateDelegate(); }
                    catch (Exception e) { Debug.LogException(e); }
                }
            }
        }

        static void RunFixedSteps(PlayerLoopSystem system)
        {
            bool first = !Time.s_FixedStarted;
            Time.s_FixedStarted = true;
            while (first || Time.s_FixedTime + Time.FixedClockDuration <= Time.s_Time + 1e-7)
            {
                if (!first)
                {
                    Time.s_FixedTime += Time.FixedClockDuration;
                    // The unscaled fixed clock is the unscaled clock less the step's lag behind
                    // the game clock (measured at timeScale 1, tests/projects/inputframes: under a
                    // capture rate too, where the unscaled clock keeps real time).
                    Time.s_FixedUnscaledTime = Time.s_UnscaledTime - (Time.s_Time - Time.s_FixedTime);
                }
                first = false;
                Time.s_InFixedTimeStep = true;
                try
                {
                    RunSystem(system);
                }
                finally
                {
                    Time.s_InFixedTimeStep = false;
                }
            }
        }

        static void RunSystem(PlayerLoopSystem system)
        {
            if (system.type != null && s_Engine.TryGetValue(system.type, out var actions))
                RunActions(system.type, actions);
            if (system.updateDelegate != null)
            {
                try { system.updateDelegate(); }
                catch (Exception e) { Debug.LogException(e); }
            }
            if (system.subSystemList != null)
                foreach (var sub in system.subSystemList)
                    RunSystem(sub);
        }

        /// <summary>Runs a node's engine actions. Registrations replace the node's list instead of
        /// changing it (<see cref="Register"/>, <see cref="RegisterFirst"/>), so the run reads a
        /// list no action changes; actions appended meanwhile (the run's list followed by more in
        /// the node's new list) run after it in the same pass, actions put first wait for the next
        /// run.</summary>
        static void RunActions(Type node, List<Action> actions)
        {
            int next = 0;
            while (true)
            {
                for (; next < actions.Count; next++)
                {
                    try { actions[next](); }
                    catch (Exception e) { Debug.LogException(e); }
                }
                if (!s_Engine.TryGetValue(node, out var now) || ReferenceEquals(now, actions)) return;
                int at = Offset(now, actions);
                if (at < 0) return;
                next = at + actions.Count;
                actions = now;
            }
        }

        /// <summary>Where <paramref name="part"/> lies in <paramref name="list"/> as a contiguous run
        /// of the same actions (-1: nowhere). Engine systems register each delegate once per node,
        /// so the first match is the run's list.</summary>
        static int Offset(List<Action> list, List<Action> part)
        {
            for (int at = 0; at + part.Count <= list.Count; at++)
            {
                int i = 0;
                while (i < part.Count && ReferenceEquals(list[at + i], part[i])) i++;
                if (i == part.Count) return at;
            }
            return -1;
        }

        static unsafe void UpdateTime()
        {
            if (s_Input == null) return;
            Time.BeginFrame(s_Input->RealDeltaTime, s_Input->FixedStep);
            ReflectionProbe.BeginFrame();
            SceneManagerInternal.PreparePending();
        }

        internal static unsafe bool IsSceneViewInputOwned(FrameInput* input) =>
            input != null && (input->EditorFlags & FrameInput.EditorFlagSceneViewInput) != 0;

        static unsafe void UpdateInput()
        {
            if (s_Input == null) return;
            Screen.BeginFrame(s_Input);
            Screen.UpdateDisplayVersion(s_Input->DisplayVersion);
            Input.UpdateImeVersion(s_Input->ImeVersion);
            Gamepads.Poll();
            if (Application.IsPlayingRuntime && EditorSession.InteractiveEditMode && IsSceneViewInputOwned(s_Input))
            {
                // Scene View owns this frame's input: keep Game's pointer position stationary and
                // feed zeroed buttons/scroll/keys so Scene View navigation never leaks into the game.
                byte* emptyKeys = stackalloc byte[64];
                var preserved = NativeInput.PreservedWindowMouse;
                var empty = new FrameInput
                {
                    RealDeltaTime = s_Input->RealDeltaTime,
                    ScreenWidth = s_Input->ScreenWidth,
                    ScreenHeight = s_Input->ScreenHeight,
                    MouseX = preserved.x,
                    MouseY = preserved.y,
                    Focused = s_Input->Focused,
                    Keys = emptyKeys,
                    Paced = s_Input->Paced,
                    DisplayVersion = s_Input->DisplayVersion,
                    ImeVersion = s_Input->ImeVersion,
                    FixedStep = s_Input->FixedStep,
                };
                Input.BeginFrame(&empty);
                NativeInput.BeginFrame(&empty);
                return;
            }
            Input.BeginFrame(s_Input);
            NativeInput.BeginFrame(s_Input);
        }

        internal static void Quit()
        {
            Trace.ReportPerf();
            Trace.DumpHierarchy();
            Trace.ReportUnread();
            if (s_QuitDone) return;
            s_QuitDone = true;
            // A session that ends with Play mode ends it as the Editor leaves it, then the Editor quits.
            bool leavesPlayMode = !ProjectInfo.IsStandalonePlayer && EditorSession.IsPlaying && !s_EditorExit;
            try { RaiseQuitCallbacks(s_EditorExit); }
            finally { FinishQuit(s_EditorExit, PlayerPrefs.SaveOnQuit, NativePlugins.Shutdown, () => ReportedExitSave(EditorHooks.Current.SaveDirtyAssetsOnQuit), leavesPlayMode); }
        }

        /// <summary>The callbacks of the session's end before the Editor quits. Leaving Play mode
        /// (the session ends with Play mode on) raises ExitingPlayMode, OnApplicationQuit and
        /// Application.quitting with Play mode still on and <c>isPlayingOrWillChangePlaymode</c>
        /// false (tests/projects/tmpatlas quit.*, tests/projects/unchangedsaves open4.leaving). The
        /// Editor's exit, in Edit mode or with Play mode on, raises no Application.quitting and no
        /// Play mode message; no end raises Application.unloading (matches the Unity 6000.0.71f1
        /// Editor, tests/projects/unchangedsaves leaving). Other release families: quitting and
        /// unloading at every end (unmeasured). Standalone mobile players are not in the Editor:
        /// they broadcast OnApplicationQuit and raise Application.quitting without Editor play-mode
        /// transitions.</summary>
        internal static void RaiseQuitCallbacks(bool editorExit)
        {
            if (ProjectInfo.IsStandalonePlayer)
            {
                Lifecycle.Broadcast(m => m.OnApplicationQuit, null);
                Application.Internal_Quitting();
                return;
            }
            bool leavesPlayMode = EditorSession.IsPlaying && !editorExit;
            if (leavesPlayMode) EditorSession.BeginLeavingPlayMode();
            if (leavesPlayMode && Compat.QuitCallbacksMeasured) EditorHooks.Current.RaisePlayModeStateChanged(3); // PlayModeStateChange.ExitingPlayMode
            if (leavesPlayMode) Lifecycle.Broadcast(m => m.OnApplicationQuit, null);
            if (!Compat.QuitCallbacksMeasured) Application.Internal_Quitting();
            else if (leavesPlayMode) Application.Internal_PlayModeQuitting();
            else Application.Internal_Exiting();
        }

        /// <summary>The exit's save, reported as the Editor imports what it writes: one
        /// OnPostprocessAllAssets call after EditorApplication.quitting (matches the Unity 6000.0.71f1
        /// Editor, tests/projects/unchangedsaves leaving: the exit with Play mode on, and in Edit mode
        /// after leaving Play mode).</summary>
        internal static void ReportedExitSave(Action save)
        {
            EditorHooks.Current.OnQuitSaveAssets(save);
        }

        /// <param name="saveAssets">The Editor's exit writes the assets still dirty (measured:
        /// tests/projects/scenesave, Edit and Play mode edits), after EditorApplication.quitting:
        /// after Play mode has ended when the session leaves it first (tests/projects/tmpatlas
        /// quit.*, exit.*), with Play mode on at the Editor's exit before its scenes close
        /// (tests/projects/unchangedsaves leaving).</param>
        /// <param name="leftPlayMode">The session ended with Play mode: EnteredEditMode follows its
        /// teardown, in Edit mode.</param>
        internal static void FinishQuit(bool editorExit, Action savePreferences, Action shutdownPlugins, Action saveAssets = null, bool leftPlayMode = false)
        {
            bool standalone = ProjectInfo.IsStandalonePlayer;
            bool saved = standalone;
            try
            {
                if (standalone)
                {
                    EditorSession.DestroyPlayModeObjects(destroyDetached: true);
                    SceneRegistry.ResetToUntitled();
                }
                else if (editorExit)
                {
                    // The Editor's exit: EditorApplication.quitting while its scenes are open. With
                    // Play mode on it saves before it closes them: the scene objects' OnDisable and
                    // OnDestroy come after the save and its report (matches the Unity 6000.0.71f1
                    // Editor, tests/projects/unchangedsaves leaving; an exit in Edit mode keeps the
                    // save after closing them, unmeasured).
                    if (Compat.QuitCallbacksMeasured) EditorHooks.Current.RaiseEditorQuitting();
                    if (Compat.QuitCallbacksMeasured && Application.IsPlayingRuntime)
                    {
                        saved = true;
                        try { saveAssets?.Invoke(); }
                        catch (Exception e) { Debug.LogException(e); }
                    }
                    SceneManagerInternal.CloseEditorScenes();
                }
                else
                {
                    if (Compat.QuitCallbacksMeasured && !leftPlayMode) EditorHooks.Current.RaiseEditorQuitting();
                    EditorSession.DestroyPlayModeObjects(destroyDetached: true);
                    SceneRegistry.ResetToUntitled();
                    if (Compat.QuitCallbacksMeasured && leftPlayMode)
                    {
                        EditorSession.EndLeavingPlayMode();
                        EditorHooks.Current.RaisePlayModeStateChanged(0); // PlayModeStateChange.EnteredEditMode
                        EditorHooks.Current.RaiseEditorQuitting();
                    }
                }
            }
            finally
            {
                if (!saved)
                {
                    try { saveAssets?.Invoke(); }
                    catch (Exception e) { Debug.LogException(e); }
                }
                try
                {
                    if (!standalone) EditorHooks.Current.SaveSettingsAssetsOnQuit();
                    savePreferences();
                    // What the session wrote is not imported again at the next start.
                    if (!standalone) EditorHooks.Current.SettleProjectImports();
                }
                finally { shutdownPlugins(); }
            }
        }
    }

    /// <summary>The main thread's SynchronizationContext: continuations of awaits started on the main
    /// thread run there, during the frame after Update, like UnitySynchronizationContext.</summary>
    internal sealed class MainThreadContext : SynchronizationContext
    {
        private sealed class DomainSynchronizationContext : SynchronizationContext
        {
            readonly MainThreadContext m_Owner;
            internal readonly int Generation;
            volatile bool m_Disposed;

            internal DomainSynchronizationContext(MainThreadContext owner, int generation)
            {
                m_Owner = owner;
                Generation = generation;
            }

            internal bool IsDisposed => m_Disposed;
            internal void Dispose() => m_Disposed = true;

            public override void Post(SendOrPostCallback d, object state)
            {
                if (m_Disposed || d == null) return;
                m_Owner.PostForGeneration(Generation, d, state);
            }

            public override void Send(SendOrPostCallback d, object state)
            {
                if (m_Disposed || d == null) return;
                m_Owner.SendForGeneration(Generation, d, state);
            }

            public override SynchronizationContext CreateCopy() => this;
        }

        internal static readonly MainThreadContext Instance = new MainThreadContext();
        static readonly DomainSynchronizationContext s_DisposedContext = CreateDisposedContext();
        readonly Queue<(SendOrPostCallback Callback, object State, int Generation, ManualResetEventSlim CancelSignal)> m_Queue =
            new Queue<(SendOrPostCallback, object, int, ManualResetEventSlim)>();
        readonly object m_Lock = new object();
        volatile DomainSynchronizationContext m_CurrentDomainContext;
        int m_ActiveGeneration;
        int m_MaxDeactivatedGeneration;

        static DomainSynchronizationContext CreateDisposedContext()
        {
            var ctx = new DomainSynchronizationContext(null, 0);
            ctx.Dispose();
            return ctx;
        }

        internal SynchronizationContext GetCurrentDomainContext()
        {
            int gen = GameDomain.CurrentCollectibleGeneration;
            if (gen <= 0) return this;
            var existing = m_CurrentDomainContext;
            if (existing != null && existing.Generation == gen && !existing.IsDisposed)
                return existing;
            lock (m_Lock)
            {
                if (gen <= m_MaxDeactivatedGeneration)
                    return s_DisposedContext;
                if (m_CurrentDomainContext == null || m_CurrentDomainContext.Generation != gen || m_CurrentDomainContext.IsDisposed)
                {
                    m_CurrentDomainContext?.Dispose();
                    m_ActiveGeneration = gen;
                    m_CurrentDomainContext = new DomainSynchronizationContext(this, gen);
                }
                return m_CurrentDomainContext;
            }
        }

        internal void InstallCurrentDomainContext(bool force = false)
        {
            var current = SynchronizationContext.Current;
            if (!force && current != null && !ReferenceEquals(current, this) && current is not DomainSynchronizationContext)
                return;
            SynchronizationContext.SetSynchronizationContext(GetCurrentDomainContext());
        }

        public override void Post(SendOrPostCallback d, object state)
        {
            if (d == null) return;
            lock (m_Lock) m_Queue.Enqueue((d, state, 0, null));
        }

        public override void Send(SendOrPostCallback d, object state) => SendForGeneration(0, d, state);

        internal void PostForGeneration(int generation, SendOrPostCallback d, object state)
        {
            if (d == null) return;
            lock (m_Lock)
            {
                if (generation != 0 && generation != m_ActiveGeneration) return;
                m_Queue.Enqueue((d, state, generation, null));
            }
        }

        internal void SendForGeneration(int generation, SendOrPostCallback d, object state)
        {
            if (d == null) return;
            if (PlayerLoopDriver.IsMainThread)
            {
                d(state);
                return;
            }
            using var done = new ManualResetEventSlim();
            bool enqueued = false;
            lock (m_Lock)
            {
                if (generation == 0 || generation == m_ActiveGeneration)
                {
                    m_Queue.Enqueue((s => { try { d(s); } finally { done.Set(); } }, state, generation, done));
                    enqueued = true;
                }
            }
            if (enqueued) done.Wait();
        }

        public override SynchronizationContext CreateCopy() => this;

        /// <summary>Invalidates the per-domain SynchronizationContext wrapper for
        /// <paramref name="oldGeneration"/> and drops every queued continuation posted through it
        /// (including BCL-wrapped callbacks such as WebClient/AsyncOperation completions whose
        /// direct delegate target is a BCL type rather than a domain type), while preserving
        /// engine-internal items queued directly on <see cref="Instance"/> (generation 0).</summary>
        internal void DeactivateDomainGeneration(int oldGeneration)
        {
            if (oldGeneration <= 0) return;
            DomainSynchronizationContext disposed = null;
            List<ManualResetEventSlim> canceled = null;
            lock (m_Lock)
            {
                if (oldGeneration > m_MaxDeactivatedGeneration)
                    m_MaxDeactivatedGeneration = oldGeneration;
                if (m_ActiveGeneration == oldGeneration)
                    m_ActiveGeneration = 0;
                if (m_CurrentDomainContext != null && m_CurrentDomainContext.Generation == oldGeneration)
                {
                    disposed = m_CurrentDomainContext;
                    disposed.Dispose();
                    m_CurrentDomainContext = null;
                }
                int count = m_Queue.Count;
                for (int i = 0; i < count; i++)
                {
                    var item = m_Queue.Dequeue();
                    if (item.Generation == oldGeneration)
                    {
                        if (item.CancelSignal != null)
                            (canceled ??= new List<ManualResetEventSlim>()).Add(item.CancelSignal);
                        continue;
                    }
                    m_Queue.Enqueue(item);
                }
            }
            if (disposed != null && ReferenceEquals(SynchronizationContext.Current, disposed))
                SynchronizationContext.SetSynchronizationContext(this);
            if (canceled != null)
            {
                for (int i = 0; i < canceled.Count; i++)
                {
                    try { canceled[i].Set(); } catch (ObjectDisposedException) { }
                }
            }
        }

        internal void RemoveDomainItems(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            List<ManualResetEventSlim> canceled = null;
            lock (m_Lock)
            {
                int count = m_Queue.Count;
                for (int i = 0; i < count; i++)
                {
                    var item = m_Queue.Dequeue();
                    bool belongs = GameDomain.BelongsTo(item.Callback, oldContext)
                        || (item.State is Delegate del && GameDomain.BelongsTo(del, oldContext))
                        || (item.State != null && GameDomain.BelongsTo(item.State.GetType(), oldContext));
                    if (!belongs)
                    {
                        m_Queue.Enqueue(item);
                    }
                    else if (item.CancelSignal != null)
                    {
                        (canceled ??= new List<ManualResetEventSlim>()).Add(item.CancelSignal);
                    }
                }
            }
            if (canceled != null)
            {
                for (int i = 0; i < canceled.Count; i++)
                {
                    try { canceled[i].Set(); } catch (ObjectDisposedException) { }
                }
            }
        }

        /// <summary>Drops continuations posted from background threads belonging to any already
        /// unloaded collectible domain so late async completions cannot re-pin an unloading ALC.</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal void RemoveStaleCollectibleItems()
        {
            static bool IsStaleType(Type type)
            {
                if (type == null) return false;
                if (GameDomain.IsStaleCollectible(type.Assembly)) return true;
                if (type.HasElementType && IsStaleType(type.GetElementType())) return true;
                if (type.IsGenericType)
                {
                    foreach (var arg in type.GetGenericArguments())
                        if (IsStaleType(arg)) return true;
                }
                return false;
            }
            static bool IsStaleDelegate(Delegate d)
            {
                if (d == null) return false;
                if (IsStaleType(d.GetType())) return true;
                foreach (var single in d.GetInvocationList())
                {
                    if (single.Method != null)
                    {
                        if (IsStaleType(single.Method.DeclaringType)) return true;
                        if (single.Method.IsGenericMethod)
                            foreach (var arg in single.Method.GetGenericArguments())
                                if (IsStaleType(arg)) return true;
                    }
                    if (single.Target != null && IsStaleType(single.Target.GetType())) return true;
                }
                return false;
            }
            List<ManualResetEventSlim> canceled = null;
            lock (m_Lock)
            {
                int count = m_Queue.Count;
                for (int i = 0; i < count; i++)
                {
                    var item = m_Queue.Dequeue();
                    bool stale = (item.Generation != 0 && item.Generation != m_ActiveGeneration)
                        || IsStaleDelegate(item.Callback)
                        || (item.State is Delegate del && IsStaleDelegate(del))
                        || (item.State != null && IsStaleType(item.State.GetType()));
                    if (!stale)
                    {
                        m_Queue.Enqueue(item);
                    }
                    else if (item.CancelSignal != null)
                    {
                        (canceled ??= new List<ManualResetEventSlim>()).Add(item.CancelSignal);
                    }
                }
            }
            if (canceled != null)
            {
                for (int i = 0; i < canceled.Count; i++)
                {
                    try { canceled[i].Set(); } catch (ObjectDisposedException) { }
                }
            }
        }

        internal void RunPending()
        {
            int count;
            lock (m_Lock) count = m_Queue.Count;
            // Only what was queued before this pass: continuations that queue more run next frame.
            for (int i = 0; i < count; i++)
            {
                (SendOrPostCallback Callback, object State, int Generation, ManualResetEventSlim CancelSignal) item;
                bool run;
                lock (m_Lock)
                {
                    if (m_Queue.Count == 0) break;
                    item = m_Queue.Dequeue();
                    run = item.Generation == 0 || item.Generation == m_ActiveGeneration;
                }
                if (!run)
                {
                    if (item.CancelSignal != null)
                    {
                        try { item.CancelSignal.Set(); } catch (ObjectDisposedException) { }
                    }
                    continue;
                }
                try { item.Callback(item.State); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }
    }

    /// <summary>[RuntimeInitializeOnLoadMethod] methods of the game's assemblies, by load type.</summary>
    internal static class RuntimeInitializers
    {
        internal static Action<RuntimeInitializeLoadType> BeforeRunForTests;

        static int s_CachedGeneration = -1;
        static int s_CachedAssemblyCount = -1;
        static Dictionary<RuntimeInitializeLoadType, List<MethodInfo>> s_ByLoadType;

        internal static void SeedFromDomainScan(int generation, int assemblyCount,
            Dictionary<RuntimeInitializeLoadType, List<MethodInfo>> byLoadType)
        {
            s_ByLoadType = byLoadType;
            s_CachedGeneration = generation;
            s_CachedAssemblyCount = assemblyCount;
        }

        /// <summary>Seeds `[RuntimeInitializeOnLoadMethod]` methods from a build-time pre-baked
        /// candidate manifest without scanning every type/method across all loaded assemblies.
        /// Preserves exact `GameDomain.Assemblies()` ordering and attribute reflection semantics;
        /// if new assemblies are loaded later (`assemblies.Count != s_CachedAssemblyCount`),
        /// <see cref="GetOrCollect"/> automatically falls back to the full dynamic scan.</summary>
        internal static void SeedFromPrebakedManifest(
            IReadOnlyList<(string AssemblyName, string TypeFullName, string MethodName)> candidates)
        {
            var assemblies = GameDomain.Assemblies();
            int gen = GameDomain.Generation;
            int count = assemblies.Count;
            var byLoadType = new Dictionary<RuntimeInitializeLoadType, List<MethodInfo>>();
            if (candidates != null && candidates.Count > 0 && count > 0)
            {
                var byAsmName = new Dictionary<string, List<(string TypeFullName, string MethodName)>>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < candidates.Count; i++)
                {
                    var c = candidates[i];
                    if (string.IsNullOrEmpty(c.AssemblyName) || string.IsNullOrEmpty(c.TypeFullName) || string.IsNullOrEmpty(c.MethodName))
                        continue;
                    if (!byAsmName.TryGetValue(c.AssemblyName, out var list))
                        byAsmName[c.AssemblyName] = list = new List<(string, string)>();
                    list.Add((c.TypeFullName, c.MethodName));
                }

                var seenMethods = new HashSet<MethodInfo>();
                for (int ai = 0; ai < assemblies.Count; ai++)
                {
                    var assembly = assemblies[ai];
                    var asmName = assembly?.GetName().Name;
                    if (string.IsNullOrEmpty(asmName) || !byAsmName.TryGetValue(asmName, out var entries))
                        continue;
                    for (int ei = 0; ei < entries.Count; ei++)
                    {
                        var (typeFullName, methodName) = entries[ei];
                        Type type;
                        try { type = assembly.GetType(typeFullName, throwOnError: false, ignoreCase: false); }
                        catch (Exception) { continue; }
                        if (type == null || type.IsInterface || type.IsEnum || typeof(MulticastDelegate).IsAssignableFrom(type))
                            continue;
                        MethodInfo[] methods;
                        try
                        {
                            methods = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                        }
                        catch (Exception)
                        {
                            continue;
                        }
                        for (int mi = 0; mi < methods.Length; mi++)
                        {
                            var method = methods[mi];
                            if (!string.Equals(method.Name, methodName, StringComparison.Ordinal))
                                continue;
                            if (method.IsAbstract || method.IsSpecialName)
                                continue;
                            try
                            {
                                if (method.ContainsGenericParameters || method.GetParameters().Length != 0)
                                    continue;
                            }
                            catch (Exception)
                            {
                                continue;
                            }
                            if (!seenMethods.Add(method))
                                continue;
                            RuntimeInitializeOnLoadMethodAttribute attribute;
                            try { attribute = method.GetCustomAttribute<RuntimeInitializeOnLoadMethodAttribute>(); }
                            catch (Exception) { continue; }
                            if (attribute == null) continue;
                            if (!byLoadType.TryGetValue(attribute.loadType, out var list))
                                byLoadType[attribute.loadType] = list = new List<MethodInfo>();
                            list.Add(method);
                        }
                    }
                }
            }
            SeedFromDomainScan(gen, count, byLoadType);
        }

        internal static void ClearDomainCaches()
        {
            s_CachedGeneration = -1;
            s_CachedAssemblyCount = -1;
            s_ByLoadType = null;
        }

        static Dictionary<RuntimeInitializeLoadType, List<MethodInfo>> GetOrCollect()
        {
            var assemblies = GameDomain.Assemblies();
            int gen = GameDomain.Generation;
            int count = assemblies.Count;
            if (s_ByLoadType != null && s_CachedGeneration == gen && s_CachedAssemblyCount == count)
                return s_ByLoadType;

            var byLoadType = new Dictionary<RuntimeInitializeLoadType, List<MethodInfo>>();
            foreach (var assembly in assemblies)
            {
                var types = GameDomain.SafeTypes(assembly);
                foreach (var type in types)
                {
                    MethodInfo[] methods;
                    try
                    {
                        if (type.IsInterface || type.IsEnum || typeof(MulticastDelegate).IsAssignableFrom(type))
                            continue;
                        methods = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    foreach (var method in methods)
                    {
                        if (method.IsAbstract || method.IsSpecialName)
                            continue;
                        bool hasAttr = false;
                        try
                        {
                            if (method.ContainsGenericParameters)
                                continue;
                            foreach (var data in method.CustomAttributes)
                            {
                                if (typeof(RuntimeInitializeOnLoadMethodAttribute).IsAssignableFrom(data.AttributeType))
                                {
                                    hasAttr = true;
                                    break;
                                }
                            }
                        }
                        catch (Exception)
                        {
                            continue;
                        }
                        if (!hasAttr) continue;
                        try
                        {
                            if (method.GetParameters().Length != 0) continue;
                        }
                        catch (Exception)
                        {
                            continue;
                        }
                        RuntimeInitializeOnLoadMethodAttribute attribute;
                        try { attribute = method.GetCustomAttribute<RuntimeInitializeOnLoadMethodAttribute>(); }
                        catch (Exception) { continue; }
                        if (attribute == null) continue;
                        if (!byLoadType.TryGetValue(attribute.loadType, out var list))
                            byLoadType[attribute.loadType] = list = new List<MethodInfo>();
                        list.Add(method);
                    }
                }
            }
            s_ByLoadType = byLoadType;
            s_CachedGeneration = gen;
            s_CachedAssemblyCount = count;
            return byLoadType;
        }

        internal static void Run(RuntimeInitializeLoadType loadType)
        {
            BeforeRunForTests?.Invoke(loadType);
            var byLoadType = GetOrCollect();
            if (!byLoadType.TryGetValue(loadType, out var methods)) return;
            for (int i = 0; i < methods.Count; i++)
            {
                var method = methods[i];
                try
                {
                    method.Invoke(null, null);
                }
                catch (TargetInvocationException e)
                {
                    Debug.LogException(e.InnerException ?? e);
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                }
            }
        }
    }
}
