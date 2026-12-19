using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Unbound.Runtime;
using UnityEditor.Build;
using UnityEditor.Callbacks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityEditor
{
    /// <summary>
    /// What the Editor runs when it enters Play mode, before the game's own initialization: the
    /// editor domain loads while <c>isPlaying</c> is still false — <c>[InitializeOnLoad]</c> static
    /// constructors, <c>[InitializeOnEnterPlayMode]</c> methods, <c>[InitializeOnLoadMethod]</c>
    /// methods and <c>[DidReloadScripts]</c> methods by callback order, in that order (measured:
    /// tests/projects/editorcallbacks) — with <c>playModeStateChanged(ExitingEditMode)</c>, which the
    /// Editor sends from the domain before the reload, sent once the domain's handlers exist; after
    /// the first frame, <c>playModeStateChanged(EnteredPlayMode)</c>. Packages prepare their Play mode
    /// data here (Addressables builds its "Use Asset Database" locator, for one). The main window
    /// exists first, as the Editor's does. Each scene loaded in Play mode is processed by the
    /// <c>IProcessSceneWithReport</c>/<c>IProcessScene</c> implementations and
    /// <c>[PostProcessScene]</c> methods (<see cref="ProcessScene"/>).
    /// </summary>
    internal static class EditorInitialization
    {
        const string InitializeOnLoad = "UnityEditor.InitializeOnLoadAttribute";
        const string InitializeOnLoadMethod = "UnityEditor.InitializeOnLoadMethodAttribute";
        const string InitializeOnEnterPlayMode = "UnityEditor.InitializeOnEnterPlayModeAttribute";
        const string DidReloadScriptsName = "UnityEditor.Callbacks.DidReloadScripts";
        /// <summary>Set by the host for a session it relaunched for a script edit (crates/unbound).</summary>
        const string ScriptReloadVariable = "UNBOUND_SCRIPT_RELOAD";
        static bool? s_ContinuesScriptReload;

        /// <summary>Single-pass parallel reflection cache for the current domain's initialization
        /// callbacks, postprocessors, and ScriptedImporters, avoiding repeated full-domain
        /// <c>GetTypes</c>/<c>GetMethods</c>/<c>CustomAttributes</c> sweeps during startup and reload.</summary>
        internal sealed class DomainCallbackScan
        {
            internal readonly Dictionary<Assembly, List<Type>> InitializeOnLoadByAssembly = new Dictionary<Assembly, List<Type>>();
            internal readonly List<MethodInfo> InitializeOnLoadMethods = new List<MethodInfo>();
            internal readonly List<MethodInfo> EnterPlayModeMethods = new List<MethodInfo>();
            internal readonly List<OrderedMethod> DidReloadScripts = new List<OrderedMethod>();
            internal readonly List<Type> ScriptedImporterTypes = new List<Type>();

            sealed class AssemblyBucket
            {
                internal List<Type> InitTypes;
                internal List<MethodInfo> InitMethods;
                internal List<MethodInfo> EnterPlayMethods;
                internal List<OrderedMethod> DidReload;
                internal List<(RuntimeInitializeLoadType LoadType, MethodInfo Method)> RuntimeInits;
                internal List<Type> PostprocessorTypes;
                internal List<MethodInfo> PostprocessAllCallbacks;
                internal List<Type> ScriptedImporters;
            }

            static AssemblyBucket ScanAssembly(Assembly assembly)
            {
                var bucket = new AssemblyBucket();
                var postprocessorBase = typeof(AssetPostprocessor);
                var runtimeInitBase = typeof(RuntimeInitializeOnLoadMethodAttribute);
                foreach (var type in TypesOf(assembly))
                {
                    if (Has(type, InitializeOnLoad))
                        (bucket.InitTypes ??= new List<Type>()).Add(type);
                    if (postprocessorBase.IsAssignableFrom(type) && type != postprocessorBase && !type.IsDefined(typeof(Unbound.StubAttribute), false))
                    {
                        if (!type.IsAbstract)
                            (bucket.PostprocessorTypes ??= new List<Type>()).Add(type);
                        var allAssets = AssetPostprocessing.FindOnPostprocessAllAssetsMethod(type);
                        if (allAssets != null)
                            (bucket.PostprocessAllCallbacks ??= new List<MethodInfo>()).Add(allAssets);
                    }
                    if (Unbound.Runtime.ScriptedImports.IsScriptedImporterType(type))
                        (bucket.ScriptedImporters ??= new List<Type>()).Add(type);
                    if (type.IsEnum) continue;
                    foreach (var method in StaticMethods(type))
                    {
                        if (method.ContainsGenericParameters) continue;
                        bool hasLoadMethod = false, hasEnterPlay = false, hasDidReload = false, hasRuntimeInit = false;
                        try
                        {
                            var attrs = method.GetCustomAttributesData();
                            for (int a = 0; a < attrs.Count; a++)
                            {
                                var attrType = attrs[a].AttributeType;
                                var attrName = attrType.FullName;
                                if (attrName == InitializeOnLoadMethod) hasLoadMethod = true;
                                else if (attrName == InitializeOnEnterPlayMode) hasEnterPlay = true;
                                else if (attrName == DidReloadScriptsName) hasDidReload = true;
                                else if (runtimeInitBase.IsAssignableFrom(attrType)) hasRuntimeInit = true;
                            }
                        }
                        catch (Exception)
                        {
                            // An attribute type that does not load: not one of ours.
                        }
                        if (hasLoadMethod) (bucket.InitMethods ??= new List<MethodInfo>()).Add(method);
                        if (hasEnterPlay) (bucket.EnterPlayMethods ??= new List<MethodInfo>()).Add(method);
                        if (hasDidReload && TryGetAttribute(method, out DidReloadScripts attribute))
                            (bucket.DidReload ??= new List<OrderedMethod>()).Add(new OrderedMethod(attribute.callbackOrder, method));
                        if (hasRuntimeInit && method.GetParameters().Length == 0)
                        {
                            try
                            {
                                var rtAttr = method.GetCustomAttribute<RuntimeInitializeOnLoadMethodAttribute>();
                                if (rtAttr != null)
                                    (bucket.RuntimeInits ??= new List<(RuntimeInitializeLoadType, MethodInfo)>()).Add((rtAttr.loadType, method));
                            }
                            catch (Exception) { }
                        }
                    }
                }
                return bucket;
            }

            internal static DomainCallbackScan Collect()
            {
                var scan = new DomainCallbackScan();
                var runtimeByLoadType = new Dictionary<RuntimeInitializeLoadType, List<MethodInfo>>();
                var postprocessorTypes = new List<Type>();
                var assemblies = GameDomain.Assemblies();
                int gen = GameDomain.Generation;
                int count = assemblies.Count;
                var buckets = new AssemblyBucket[count];
                if (count >= 4 && Environment.ProcessorCount > 1)
                {
                    int workers = Math.Min(Environment.ProcessorCount, 12);
                    Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = workers },
                        i => buckets[i] = ScanAssembly(assemblies[i]));
                }
                else
                {
                    for (int i = 0; i < count; i++)
                        buckets[i] = ScanAssembly(assemblies[i]);
                }
                var callbacksByAssembly = new (Assembly Assembly, MethodInfo[] Callbacks)[count];
                for (int i = 0; i < count; i++)
                {
                    var assembly = assemblies[i];
                    var b = buckets[i];
                    if (b.InitTypes != null) scan.InitializeOnLoadByAssembly[assembly] = b.InitTypes;
                    if (b.InitMethods != null) scan.InitializeOnLoadMethods.AddRange(b.InitMethods);
                    if (b.EnterPlayMethods != null) scan.EnterPlayModeMethods.AddRange(b.EnterPlayMethods);
                    if (b.DidReload != null) scan.DidReloadScripts.AddRange(b.DidReload);
                    if (b.RuntimeInits != null)
                    {
                        foreach (var (loadType, method) in b.RuntimeInits)
                        {
                            if (!runtimeByLoadType.TryGetValue(loadType, out var list))
                                runtimeByLoadType[loadType] = list = new List<MethodInfo>();
                            list.Add(method);
                        }
                    }
                    if (b.PostprocessorTypes != null) postprocessorTypes.AddRange(b.PostprocessorTypes);
                    callbacksByAssembly[i] = (assembly, b.PostprocessAllCallbacks != null ? b.PostprocessAllCallbacks.ToArray() : Array.Empty<MethodInfo>());
                    if (b.ScriptedImporters != null) scan.ScriptedImporterTypes.AddRange(b.ScriptedImporters);
                }
                scan.DidReloadScripts.Sort(CompareOrder);
                RuntimeInitializers.SeedFromDomainScan(gen, count, runtimeByLoadType);
                AssetPostprocessing.SeedFromDomainScan(gen, count, postprocessorTypes, callbacksByAssembly);
                return scan;
            }
        }

        /// <summary>Whether this session was relaunched for a script edit: read once, and the variable
        /// cleared from the managed environment, so that processes started from managed code do not
        /// inherit it (native code and the host still see it; nothing else reads it).</summary>
        internal static bool ContinuesScriptReload()
        {
            if (s_ContinuesScriptReload is bool known) return known;
            s_ContinuesScriptReload = Environment.GetEnvironmentVariable(ScriptReloadVariable) == "1";
            Environment.SetEnvironmentVariable(ScriptReloadVariable, null);
            return s_ContinuesScriptReload.Value;
        }

        /// <summary>Direct Play's editor load, as the Editor's start in Edit mode and its entry into
        /// Play mode; Play mode's build list is fixed after it. <paramref name="startScene"/>: the
        /// scene Play mode starts with, which the start opens in Edit mode when the options keep
        /// the domain or the scene (EditorSession.OpensStartSceneInEditMode).</summary>
        internal static void BeforePlayMode(SceneData startScene = null)
        {
            try { LoadForPlayMode(startScene); }
            finally { if (EditorSession.IsPlaying) EditorSession.FixDirectPlayBuildList(); }
        }

        static void LoadForPlayMode(SceneData startScene)
        {
            // Enter Play Mode Options that keep the domain: the Editor's domain is the one it loaded
            // at its start, in Edit mode; entering Play mode then reloads nothing (matches the Unity
            // 6000.0.71f1 Editor, tests/projects/compileeventsnoreload start.load).
            if ((EditorSettings.ActiveEnterPlayModeOptions & EnterPlayModeOptions.DisableDomainReload) != 0)
            {
                // Read (and cleared) here too: nothing reloads, but the variable must not outlive the start.
                ContinuesScriptReload();
                // The start's load runs in Edit mode: isPlaying and isPlayingOrWillChangePlaymode false.
                EditorSession.IsPlaying = false;
                if (LoadEditorDomain(enteringPlayMode: false, startScene: null, abortOnStartupCompile: true, out _))
                {
                    AnimationSystem.EndPlayModeEntry();
                    return;
                }
                // The start scene is open in Edit mode once the start has loaded the domain.
                EditorSession.OpenStartSceneInEditMode(startScene);
                if (!EditorSession.CanStartDirectPlayFromEditMode(out var preProblem, out var preparedInitial))
                {
                    Debug.LogWarning(preProblem);
                    AnimationSystem.EndPlayModeEntry();
                    return;
                }
                EditorSession.BeginEnteringPlayMode();
                UnityEngine.U2D.SpriteAtlasPacking.PackV1ForPlayMode();
                try
                {
                    EditorApplication.Internal_PlayModeStateChanged(PlayModeStateChange.ExitingEditMode);
                    // [InitializeOnEnterPlayMode] runs as Play mode is entered, as on the reload path.
                    EnterPlayModeMethodsKeepingTheDomain();
                    EditorSession.RememberInitialVirtualPlayerEditScenes();
                    // Then the Edit-mode start ends (matches the Unity 6000.0.71f1 Editor,
                    // tests/projects/scenereloadoff domain.events, both.events).
                    EditorSession.EndEditModeStart(startScene, preparedInitial);
                }
                finally { EditorSession.EndEnteringPlayMode(); }
                return;
            }
            if (Compat.StartupImportDomainReloadMeasured && RunIsolatedEditStartupImport())
                return;
            EditorSession.BeginEnteringPlayMode();
            // Play mode's atlases are packed before its domain loads.
            UnityEngine.U2D.SpriteAtlasPacking.PackV1ForPlayMode();
            bool enteredReload = true;
            try
            {
                LoadEditorDomain(enteringPlayMode: true, startScene, abortOnStartupCompile: true, out enteredReload);
            }
            finally
            {
                if (EditorSession.IsEnteringPlayMode) EditorSession.EndEnteringPlayMode(enteredReload);
            }
        }

        /// <summary>When Direct Play reloads the domain on entering Play mode (Unity 6000.0,
        /// tests/projects/startupeditorupdates), runs the Edit-mode domain load and startup import
        /// in the initial collectible game domain first and reloads into a fresh Play domain, so
        /// static fields, delegates and scripted state from the Edit import do not leak into Play
        /// mode while imported engine assets stay loaded. Returns true only when startup import
        /// requested Editor exit.</summary>
        static bool RunIsolatedEditStartupImport()
        {
            if (ContinuesScriptReload())
            {
                EditStartupDomainReload.Reload();
                return false;
            }
            var start = ProjectImports.TakeStart();
            return RunIsolatedEditStartupImportForStart(start);
        }

        static string CallNativeForStartupCompile(string method, string request)
        {
            if (Native.IsReady) return Native.Call(method, request);
            return Native.CallOverride?.Invoke(method, request);
        }

        static bool TryAbortForStartupCompile()
        {
            if (EditorApplication.s_EditModeSession
                || EditorSession.InteractiveEditMode
                || EditorApplication.IsReloadLocked
                || AssetDatabase.Editing
                || PlayerLoopDriver.QuitRequested
                || (!Native.IsReady && Native.CallOverride == null))
                return false;
            try
            {
                string check = CallNativeForStartupCompile("has-pending-compile-request", "{}");
                if (string.IsNullOrEmpty(check)) return false;
                using var doc = System.Text.Json.JsonDocument.Parse(check);
                if (!doc.RootElement.TryGetProperty("pending", out var pending) || !pending.GetBoolean())
                    return false;
                if (doc.RootElement.TryGetProperty("canRestart", out var canRestart) && !canRestart.GetBoolean())
                {
                    // Drain the pending startup compile request on the native side without raising
                    // beforeAssemblyReload so the capped session enters and stays in Play mode
                    // instead of triggering a frame-1 mid-play restart loop.
                    CallNativeForStartupCompile("request-startup-compile-restart", "{}");
                    Debug.LogWarning("Unbound: startup script compilation relaunch limit reached; continuing into Play mode without restarting again");
                    return false;
                }
                UnityEditor.AssemblyReloadEvents.RaiseBefore();
                string payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    sessionState = SessionState.ExportSnapshot(),
                });
                string resp = CallNativeForStartupCompile("request-startup-compile-restart", payload);
                if (string.IsNullOrEmpty(resp)) return false;
                using var respDoc = System.Text.Json.JsonDocument.Parse(resp);
                if (!respDoc.RootElement.TryGetProperty("restarting", out var restarting) || !restarting.GetBoolean())
                    return false;
                Native.Log((int)LogType.Log, "Unbound: startup [InitializeOnLoad] requested script compilation; restarting before entering Play mode with updated scripting defines");
                EditorSession.IsPlaying = false;
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: failed to schedule startup compile restart: {e.Message}");
                return false;
            }
        }

        internal static bool RunIsolatedEditStartupImportForStart(ProjectImports.Changes start)
        {
            if (start == null)
            {
                EditStartupDomainReload.Reload();
                return false;
            }
            if (!HasProjectOpenedCallbacksForIsolatedStart(start))
            {
                if (!ProjectInfo.ReadOnly) SpriteImports.Imported(start.Imported);
                ProjectImports.CommitStart();
                EditStartupDomainReload.Reload();
                return false;
            }
            bool abortedForCompile = false;
            try
            {
                abortedForCompile = ExecuteIsolatedEditStartupImportBody(start);
                if (abortedForCompile || PlayerLoopDriver.QuitRequested)
                {
                    EditorSession.IsPlaying = false;
                    if (abortedForCompile) AnimationSystem.EndPlayModeEntry();
                    return true;
                }
                return false;
            }
            finally
            {
                if (!abortedForCompile && !PlayerLoopDriver.QuitRequested && GameDomain.CanReloadCollectible)
                    EditStartupDomainReload.Reload();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool HasProjectOpenedCallbacksForIsolatedStart(ProjectImports.Changes start)
        {
            GetOrCollectScan();
            return AssetPostprocessing.HasProjectOpenedCallbacks(start);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool ExecuteIsolatedEditStartupImportBody(ProjectImports.Changes start)
        {
            bool abortedForCompile = false;
            EditorSession.AsEditMode(() =>
            {
                AssetPostprocessing.ForgetOrder();
                var scan = GetOrCollectScan();
                Unbound.Runtime.ScriptedImports.RegisterExtensions(
                    rewriteStale: !s_ExtensionsRegistered && !ProjectInfo.ReadOnly,
                    scannedGameImporters: scan.ScriptedImporterTypes);
                s_ExtensionsRegistered = true;
                MainView.Open();
                DomainLoading = true;
                try
                {
                    RunInitializeOnLoad(scan);
                    foreach (var method in scan.InitializeOnLoadMethods) Invoke(method);
                    foreach (var m in scan.DidReloadScripts) Invoke(m.Method);
                }
                finally { DomainLoading = false; }
                UnityEditor.AssemblyReloadEvents.RaiseAfter();
                if (TryAbortForStartupCompile())
                {
                    abortedForCompile = true;
                    return;
                }
                HierarchyPostprocessing.Announce();
                var deferred = RunDeferredImports();
                if (!ProjectInfo.ReadOnly) SpriteImports.Imported(start.Imported);
                ProjectOpened(start, deferred);
                if (TryAbortForStartupCompile())
                {
                    abortedForCompile = true;
                    return;
                }
            });
            return abortedForCompile;
        }

        static void RunInitializeOnLoad(DomainCallbackScan scan)
        {
            // [InitializeOnLoad] classes by assembly: the assemblies by name, each after those
            // its code references (matches the Unity 6000.0.71f1 Editor,
            // tests/projects/initializeorder order.initializers).
            foreach (var assembly in InDependencyOrder(GameDomain.Assemblies()))
            {
                if (!scan.InitializeOnLoadByAssembly.TryGetValue(assembly, out var types)) continue;
                foreach (var type in types)
                {
                    try { RuntimeHelpers.RunClassConstructor(type.TypeHandle); }
                    catch (TypeInitializationException e) { Debug.LogException(e.InnerException ?? e); }
                    catch (Exception e) { Debug.LogException(e); }
                }
            }
        }

        static DomainCallbackScan s_CachedScan;
        static int s_CachedScanGeneration = -1;
        static int s_CachedScanAssemblyCount = -1;
        static int s_HeadlessInitGeneration = -1;

        /// <summary>Runs <c>[InitializeOnLoad]</c> static constructors,
        /// <c>[InitializeOnLoadMethod]</c>, <c>[DidReloadScripts]</c>, and
        /// <see cref="AssemblyReloadEvents.afterAssemblyReload"/> once per loaded
        /// <see cref="GameDomain"/> generation during headless build / <c>--execute-method</c>
        /// sessions.</summary>
        internal static void RunHeadlessInitializeOnLoad()
        {
            int gen = GameDomain.Generation;
            if (s_HeadlessInitGeneration == gen) return;
            s_HeadlessInitGeneration = gen;
            EditorSession.AsEditMode(() =>
            {
                var scan = GetOrCollectScan();
                DomainLoading = true;
                try
                {
                    RunInitializeOnLoad(scan);
                    foreach (var method in scan.InitializeOnLoadMethods) Invoke(method);
                    foreach (var m in scan.DidReloadScripts) Invoke(m.Method);
                }
                finally { DomainLoading = false; }
                UnityEditor.AssemblyReloadEvents.RaiseAfter();
            });
        }

        static DomainCallbackScan GetOrCollectScan()
        {
            var assemblies = GameDomain.Assemblies();
            int gen = GameDomain.Generation;
            int count = assemblies.Count;
            if (s_CachedScan != null && s_CachedScanGeneration == gen && s_CachedScanAssemblyCount == count)
                return s_CachedScan;
            var scan = DomainCallbackScan.Collect();
            s_CachedScan = scan;
            s_CachedScanGeneration = gen;
            s_CachedScanAssemblyCount = count;
            return scan;
        }

        internal static void ClearDomainCaches()
        {
            s_CachedScan = null;
            s_CachedScanGeneration = -1;
            s_CachedScanAssemblyCount = -1;
            s_SceneProcessors = null;
            s_Deferred.Clear();
            s_DeferredImported.Clear();
        }

        /// <summary>The editor domain loads: the main window, then [InitializeOnLoad] classes,
        /// (entering Play mode) [InitializeOnEnterPlayMode] methods, [InitializeOnLoadMethod]
        /// methods, (entering Play mode) ExitingEditMode, [DidReloadScripts] methods, and
        /// afterAssemblyReload.</summary>
        static bool s_ExtensionsRegistered;

        /// <paramref name="startScene"/> (entering Play mode with the scene kept): the start scene,
        /// which Unbound's one domain load for the Editor's start and its reload for Play mode
        /// opens in Edit mode before ExitingEditMode (EditorSession.OpenStartSceneInEditMode).
        internal static void LoadEditorDomain(bool enteringPlayMode = false, SceneData startScene = null, bool alreadyLeftEditMode = false) =>
            LoadEditorDomain(enteringPlayMode, startScene, alreadyLeftEditMode, abortOnStartupCompile: false, out _);

        static bool LoadEditorDomain(bool enteringPlayMode, SceneData startScene, bool abortOnStartupCompile, out bool enteredPlayMode) =>
            LoadEditorDomain(enteringPlayMode, startScene, alreadyLeftEditMode: false, abortOnStartupCompile, out enteredPlayMode);

        static bool LoadEditorDomain(bool enteringPlayMode, SceneData startScene, bool alreadyLeftEditMode, bool abortOnStartupCompile, out bool enteredPlayMode)
        {
            long tAll = EditorSession.PlayPerfNow();
            enteredPlayMode = enteringPlayMode;
            // A new domain orders its OnPostprocessAllAssets callbacks anew, as Unity's does.
            AssetPostprocessing.ForgetOrder();
            long t0 = EditorSession.PlayPerfNow();
            var scan = GetOrCollectScan();
            double msScan = EditorSession.PlayPerfMs(t0);
            // The project's ScriptedImporters pick their files by extension; the first load writes
            // the `.meta` files that name another one, as the Editor's import as the project opens.
            t0 = EditorSession.PlayPerfNow();
            Unbound.Runtime.ScriptedImports.RegisterExtensions(
                rewriteStale: !s_ExtensionsRegistered && !ProjectInfo.ReadOnly,
                scannedGameImporters: scan.ScriptedImporterTypes);
            s_ExtensionsRegistered = true;
            double msRegExt = EditorSession.PlayPerfMs(t0);
            MainView.Open();
            DomainLoading = true;
            string preProblem = null;
            UnityEditor.SceneManagement.EditorSceneManager.PreparedSceneSetup[] preparedInitial = null;
            bool preRefused = false;
            double msInitOnLoad = 0, msEnterPlay = 0, msInitMethods = 0;
            try
            {
                PlayModeDomainLoading = enteringPlayMode;
                t0 = EditorSession.PlayPerfNow();
                RunInitializeOnLoad(scan);
                msInitOnLoad = EditorSession.PlayPerfMs(t0);
                if (enteringPlayMode && abortOnStartupCompile)
                {
                    DomainLoading = false;
                    PlayModeDomainLoading = false;
                    if (TryAbortForStartupCompile())
                    {
                        enteredPlayMode = false;
                        EditorSession.EndEnteringPlayMode(entered: false);
                        return true;
                    }
                    DomainLoading = true;
                    PlayModeDomainLoading = true;
                }
                if (enteringPlayMode && !alreadyLeftEditMode && !EditorSession.KeepsScenesForPlay
                    && !EditorSession.CanStartDirectPlayFromEditMode(out preProblem, out preparedInitial))
                {
                    preRefused = true;
                    enteredPlayMode = false;
                    PlayModeDomainLoading = false;
                    EditorSession.EndEnteringPlayMode(entered: false);
                }
                t0 = EditorSession.PlayPerfNow();
                if (enteringPlayMode && !preRefused) InvokeEnterPlayModeMethods(scan.EnterPlayModeMethods);
                msEnterPlay = EditorSession.PlayPerfMs(t0);
                t0 = EditorSession.PlayPerfNow();
                foreach (var method in scan.InitializeOnLoadMethods) Invoke(method);
                msInitMethods = EditorSession.PlayPerfMs(t0);
            }
            catch
            {
                DomainLoading = false;
                throw;
            }
            finally { PlayModeDomainLoading = false; }
            // The Editor sends it before the domain reloads, in Edit mode, then beforeAssemblyReload when
            // entering Play mode reloads the domain (tests/projects/compileevents start.load).
            if (enteringPlayMode && !alreadyLeftEditMode)
            {
                // The Editor sends these before its reload, outside the domain load: their imports
                // run at once.
                DomainLoading = false;
                if (abortOnStartupCompile && TryAbortForStartupCompile())
                {
                    enteredPlayMode = false;
                    EditorSession.EndEnteringPlayMode(entered: false);
                    return true;
                }
                // The scene the options keep is open in Edit mode before Play mode (its domain is
                // reloaded: Unbound's single load stands for both).
                if (!preRefused && EditorSession.KeepsScenesForPlay)
                    EditorSession.AsEditMode(() => EditorSession.OpenStartSceneInEditMode(startScene));
                if (preRefused)
                {
                    Debug.LogWarning(preProblem);
                }
                else if (!EditorSession.CanStartDirectPlayFromEditMode(out preProblem, out preparedInitial, previousPrepared: preparedInitial))
                {
                    Debug.LogWarning(preProblem);
                    enteredPlayMode = false;
                    EditorSession.EndEnteringPlayMode(entered: false);
                }
                else
                {
                    EditorApplication.Internal_PlayModeStateChanged(PlayModeStateChange.ExitingEditMode);
                    // A session restarted for a script edit continues that reload (its old session raised
                    // beforeAssemblyReload). Options that keep the domain do not come here (BeforePlayMode).
                    if (!ContinuesScriptReload()) UnityEditor.AssemblyReloadEvents.RaiseBefore();
                    EditorSession.RememberInitialVirtualPlayerEditScenes();
                    // The reload stops the Edit-mode objects: the kept scene's scripts get OnDisable
                    // (matches the Unity 6000.0.71f1 Editor, tests/projects/scenereloadoff scene.events).
                    EditorSession.EndEditModeStart(startScene, preparedInitial);
                }
            }
            t0 = EditorSession.PlayPerfNow();
            try
            {
                PlayModeDomainLoading = enteredPlayMode;
                DomainLoading = true;
                foreach (var m in scan.DidReloadScripts) Invoke(m.Method);
            }
            finally
            {
                PlayModeDomainLoading = false;
                DomainLoading = false;
            }
            double msDidReload = EditorSession.PlayPerfMs(t0);
            // Every load of the editor domain ends with afterAssemblyReload, after its load callbacks,
            // [DidReloadScripts] included (and so after Play mode entry's ExitingEditMode, which the
            // Editor sends before the reload): the Editor's start, its Play mode entry, and a session
            // an edit restarted (matches the Unity 6000.0.71f1 Editor, tests/projects/compileevents
            // start.load and round*.order).
            t0 = EditorSession.PlayPerfNow();
            UnityEditor.AssemblyReloadEvents.RaiseAfter();
            double msRaiseAfter = EditorSession.PlayPerfMs(t0);
            if (abortOnStartupCompile && TryAbortForStartupCompile())
            {
                enteredPlayMode = false;
                if (EditorSession.IsEnteringPlayMode) EditorSession.EndEnteringPlayMode(entered: false);
                else EditorSession.IsPlaying = false;
                return true;
            }
            // The import of the opened project runs the models' preprocessors (scenes expand models
            // natively), then every domain load calls OnPostprocessAllAssets (didDomainReload),
            // before the runtime initializers (tests/projects/assetpostprocessors timeline).
            t0 = EditorSession.PlayPerfNow();
            AssetPostprocessing.PrepareImports();
            double msPrepImports = EditorSession.PlayPerfMs(t0);
            // Imports asked for while the domain loaded run now, after afterAssemblyReload, and
            // the domain load's OnPostprocessAllAssets lists the assets they imported (matches the
            // Unity 6000.0.71f1 Editor, tests/projects/initializeorder game.sequence).
            t0 = EditorSession.PlayPerfNow();
            var deferred = RunDeferredImports();
            double msDeferred = EditorSession.PlayPerfMs(t0);
            // The session's start: its domain load postprocesses what the project's import found
            // (every asset at a project's first open). Entering Play mode, this is the Editor's
            // start in Edit mode before Play mode, whose reload lists nothing of it (matches the
            // Unity 6000.0.71f1 Editor, tests/projects/firstimport).
            t0 = EditorSession.PlayPerfNow();
            bool tracePerf = Trace.PerfOn;
            long tp = tracePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            var start = ProjectImports.TakeStart();
            if (tracePerf) Trace.Perf("domainLoaded ProjectImports.TakeStart", tp);
            // The textures the import found give their sprites their IDs (written into their
            // .meta) before anything postprocesses them.
            tp = tracePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            if (start != null && !ProjectInfo.ReadOnly) SpriteImports.Imported(start.Imported);
            if (tracePerf) Trace.Perf("domainLoaded SpriteImports.Imported", tp);
            tp = tracePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            if (start == null) AssetPostprocessing.DomainLoaded(deferred);
            else if (!enteredPlayMode) ProjectOpened(start, deferred);
            else
            {
                // Unmeasured release families keep the single-domain Direct Play path.
                EditorSession.AsEditMode(() => ProjectOpened(start, null));
                AssetPostprocessing.DomainLoaded(deferred);
            }
            if (tracePerf) Trace.Perf("domainLoaded PostprocessAndCommit", tp);
            double msDomainLoaded = EditorSession.PlayPerfMs(t0);
            EditorSession.PlayPerfLog($"LoadEditorDomain total={EditorSession.PlayPerfMs(tAll):F1}ms regExt={msRegExt:F1}ms scan={msScan:F1}ms initOnLoad={msInitOnLoad:F1}ms enterPlay={msEnterPlay:F1}ms initMethods={msInitMethods:F1}ms didReload={msDidReload:F1}ms raiseAfter={msRaiseAfter:F1}ms prepImports={msPrepImports:F1}ms deferred={msDeferred:F1}ms domainLoaded={msDomainLoaded:F1}ms");
            if (abortOnStartupCompile && TryAbortForStartupCompile())
            {
                enteredPlayMode = false;
                if (EditorSession.IsEnteringPlayMode) EditorSession.EndEnteringPlayMode(entered: false);
                else EditorSession.IsPlaying = false;
                return true;
            }
            return false;
        }

        /// <summary>The start's OnPostprocessAllAssets; after a project's first open the Editor writes
        /// the assets its postprocessors changed: those an object of which was marked dirty during
        /// the call, after the asset was loaded (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/firstimport; assets dirty before the call or by their own load stay as
        /// they are, tests/projects/spriteatlaseditor v1wholewrite: the Editor answers the type
        /// queries postprocessors make without loading). On a later open they stay dirty. The
        /// import record is written after that save.</summary>
        static void ProjectOpened(ProjectImports.Changes start, string[] deferred)
        {
            try
            {
                if (!start.First)
                {
                    AssetPostprocessing.ProjectOpened(start, deferred);
                    return;
                }
                var files = ChangedDuring(() => AssetPostprocessing.ProjectOpened(start, deferred), o =>
                    o.IsPersistentAsset && AssetDatabaseRuntime.TryGetLocation(o, out var guid, out _) ? guid : null);
                // The saves are one import of those files (tests/projects/firstimport session.0;
                // dirty prefabs are written on first open too, tests/projects/startupimportdirty).
                if (files.Count > 0 && !ProjectInfo.ReadOnly)
                    using (SessionImports.Write()) AssetFiles.SaveDirty(onlyFiles: files, writePrefabs: Compat.StartupImportDomainReloadMeasured);
            }
            finally { ProjectImports.CommitStart(); }
        }

        /// <summary>The files (by <paramref name="fileOf"/>) holding an object marked dirty while
        /// <paramref name="action"/> ran, after the object's own load: dirtiness an asset had
        /// before, or that its load gave it (a file read whole re-baselines its objects), is not a
        /// change.</summary>
        internal static HashSet<string> ChangedDuring(Action action, Func<UnityEngine.Object, string> fileOf)
        {
            Undo.FlushDirtiness();
            var baseline = new Dictionary<int, int>();
            foreach (var id in EditorUtility.DirtyIds) baseline[id] = EditorUtility.GetDirtyCount(id);
            void Read(LoadedFile file)
            {
                foreach (var o in file.Objects.Values)
                    if (o is not null) baseline[o.GetInstanceID()] = EditorUtility.GetDirtyCount(o.GetInstanceID());
            }
            AssetDatabaseRuntime.FileRead += Read;
            try { action(); }
            finally { AssetDatabaseRuntime.FileRead -= Read; }
            Undo.FlushDirtiness();
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in new List<int>(EditorUtility.DirtyIds))
            {
                if (baseline.TryGetValue(id, out var count) && EditorUtility.GetDirtyCount(id) <= count) continue;
                var o = ObjectRegistry.FindById(id);
                if (o != null && fileOf(o) is string file) files.Add(file);
            }
            return files;
        }

        /// <summary>While the editor domain's load callbacks run (its initializers, on the reload path
        /// [InitializeOnEnterPlayMode], [InitializeOnLoadMethod] and [DidReloadScripts] methods; not
        /// ExitingEditMode or beforeAssemblyReload, which the Editor sends before its reload),
        /// imports wait until the load has ended.</summary>
        internal static bool DomainLoading { get; private set; }

        /// <summary>The work the domain load put off, in the order asked: imports, and the
        /// postprocessing of assets it loaded.</summary>
        static readonly List<Action> s_Deferred = new List<Action>();
        static readonly List<string> s_DeferredImported = new List<string>();

        /// <summary>Keeps an import asked for while the domain loads; false at any other time.</summary>
        internal static bool DeferImport(string path, ImportAssetOptions options)
        {
            if (!DomainLoading) return false;
            s_Deferred.Add(() =>
            {
                // An existing asset is imported again, with or without ForceUpdate (AssetDatabase.ImportAsset);
                // a new one only when forced, as before (unmeasured).
                bool existed = !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path));
                AssetDatabase.ImportAsset(path, options);
                if ((existed || (options & ImportAssetOptions.ForceUpdate) != 0) && !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path)) && !s_DeferredImported.Contains(path))
                    s_DeferredImported.Add(path);
            });
            return true;
        }

        /// <summary>Keeps the postprocessing of an asset Unbound loads while the domain loads (its
        /// replay of the asset's import: the Editor loads imported assets without postprocessing),
        /// so its postprocessors see every initializer's state, where the Editor runs the imports a
        /// load asks for; false at any other time.</summary>
        internal static bool DeferPostprocess(Action postprocess)
        {
            if (!DomainLoading) return false;
            s_Deferred.Add(postprocess);
            return true;
        }

        /// <summary>Runs the work the domain load put off, in the order asked; the paths of the
        /// assets its imports imported (of existing assets, and forced ones of new assets).</summary>
        static string[] RunDeferredImports()
        {
            if (s_Deferred.Count == 0) return Array.Empty<string>();
            var work = s_Deferred.ToArray();
            s_Deferred.Clear();
            s_DeferredImported.Clear();
            // (The domain load's own call reports what they import.)
            using (SessionImports.Muted())
                foreach (var action in work)
                {
                    try { action(); }
                    catch (Exception e) { Debug.LogException(e); }
                }
            var imported = s_DeferredImported.ToArray();
            s_DeferredImported.Clear();
            return imported;
        }

        /// <summary>The assemblies by name (ordinal), each moved after those it references among
        /// them (the references its compiled code keeps); a reference cycle is broken where it
        /// closes.</summary>
        internal static List<Assembly> InDependencyOrder(IReadOnlyList<Assembly> given)
        {
            var assemblies = new List<Assembly>(given);
            assemblies.Sort((a, b) => string.CompareOrdinal(a.GetName().Name, b.GetName().Name));
            var byName = new Dictionary<string, int>(assemblies.Count);
            for (int i = 0; i < assemblies.Count; i++) byName[assemblies[i].GetName().Name] = i;
            var state = new byte[assemblies.Count];
            var result = new List<Assembly>(assemblies.Count);
            void Visit(int index)
            {
                if (state[index] != 0) return;
                state[index] = 1;
                foreach (var reference in assemblies[index].GetReferencedAssemblies())
                    if (reference.Name != null && byName.TryGetValue(reference.Name, out var other)) Visit(other);
                state[index] = 2;
                result.Add(assemblies[index]);
            }
            for (int i = 0; i < assemblies.Count; i++) Visit(i);
            return result;
        }

        /// <summary>The editor domain's load callbacks run as Play mode is entered (in the Editor,
        /// in the domain reloaded for Play mode; not ExitingEditMode, which the Editor sends before
        /// the reload).</summary>
        internal static bool PlayModeDomainLoading { get; private set; }

        /// <summary>[InitializeOnEnterPlayMode] as Play mode is entered with the domain kept: as on
        /// the reload path, a Lightmapping bake from them is Play mode's (PlayModeDomainLoading).</summary>
        internal static void EnterPlayModeMethodsKeepingTheDomain()
        {
            PlayModeDomainLoading = true;
            try { EnterPlayModeMethods(); }
            finally { PlayModeDomainLoading = false; }
        }

        /// <summary>[InitializeOnEnterPlayMode] methods, as Play mode is entered.</summary>
        internal static void EnterPlayModeMethods() =>
            InvokeEnterPlayModeMethods(GetOrCollectScan().EnterPlayModeMethods);

        static void InvokeEnterPlayModeMethods(List<MethodInfo> methods)
        {
            foreach (var method in methods) InvokeEnterPlayModeMethod(method);
        }

        static void InvokeEnterPlayModeMethod(MethodInfo method)
        {
            var parameters = method.GetParameters();
            if (parameters.Length == 0) Invoke(method);
            else if (parameters.Length == 1 && parameters[0].ParameterType.IsEnum)
                Invoke(method, Enum.ToObject(parameters[0].ParameterType, (int)EditorSettings.ActiveEnterPlayModeOptions)); // the options Play mode is entered with
        }

        /// <summary>Play mode counts as entered at the end of its first frame, after LateUpdate and
        /// before the Editor's own updates (measured in tests/projects/input).</summary>
        internal static void AfterFirstFrame() =>
            EditorApplication.Internal_PlayModeStateChanged(PlayModeStateChange.EnteredPlayMode);

        interface IOrdered
        {
            int Order { get; }
        }

        internal readonly struct OrderedMethod : IOrdered
        {
            internal readonly MethodInfo Method;
            public int Order { get; }
            internal OrderedMethod(int order, MethodInfo method) { Order = order; Method = method; }
        }

        /// <summary>A scene processor: an IProcessSceneWithReport or IProcessScene instance, or a
        /// [PostProcessScene] method.</summary>
        readonly struct SceneProcessor : IOrdered
        {
            internal readonly object Instance;
            internal readonly MethodInfo Method;
            public int Order { get; }
            internal SceneProcessor(int order, object instance, MethodInfo method) { Order = order; Instance = instance; Method = method; }
        }

        static int CompareOrder<T>(T a, T b) where T : IOrdered => a.Order - b.Order;

        static List<SceneProcessor> s_SceneProcessors;

        /// <summary>
        /// A scene loaded in Play mode, after its objects' Awake and OnEnable and before
        /// activeSceneChanged and sceneLoaded: every IProcessSceneWithReport (with a null report) and
        /// IProcessScene implementation and [PostProcessScene] method, by callback order; of equal
        /// order, the implementations as the assemblies list them, then the methods. An exception is
        /// logged and the others still run (measured: tests/projects/editorcallbacks).
        /// </summary>
        internal static void ProcessScene(Scene scene)
        {
            s_SceneProcessors ??= SceneProcessors();
            foreach (var processor in s_SceneProcessors)
            {
                try
                {
                    if (processor.Instance is IProcessSceneWithReport withReport) withReport.OnProcessScene(scene, null);
#pragma warning disable 618
                    else if (processor.Instance is IProcessScene legacy) legacy.OnProcessScene(scene);
#pragma warning restore 618
                    else processor.Method.Invoke(null, null);
                }
                catch (TargetInvocationException e) { Debug.LogException(e.InnerException ?? e); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        static List<SceneProcessor> SceneProcessors()
        {
            var processors = new List<SceneProcessor>();
            ForEachType(type =>
            {
#pragma warning disable 618
                if (!type.IsClass || type.IsAbstract || type.ContainsGenericParameters
                    || !(typeof(IProcessSceneWithReport).IsAssignableFrom(type) || typeof(IProcessScene).IsAssignableFrom(type))) return;
#pragma warning restore 618
                try
                {
                    var instance = (IOrderedCallback)Activator.CreateInstance(type, nonPublic: true);
                    processors.Add(new SceneProcessor(instance.callbackOrder, instance, null));
                }
                catch (TargetInvocationException e) { Debug.LogException(e.InnerException ?? e); }
                catch (Exception e) { Debug.LogException(e); }
            });
            ForEachType(type =>
            {
                foreach (var method in StaticMethods(type))
                    if (TryGetAttribute(method, out PostProcessSceneAttribute attribute))
                        processors.Add(new SceneProcessor(attribute.callbackOrder, null, method));
            });
            processors.Sort(CompareOrder);
            return processors;
        }

        static bool TryGetAttribute<T>(MethodInfo method, out T attribute) where T : Attribute
        {
            attribute = null;
            if (method.ContainsGenericParameters) return false;
            try { attribute = method.GetCustomAttribute<T>(false); }
            catch (Exception)
            {
                // An attribute type that does not load: not one of ours.
            }
            return attribute != null;
        }

        static MethodInfo[] StaticMethods(Type type)
        {
            try { return type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); }
            catch (Exception) { return Array.Empty<MethodInfo>(); }
        }

        static void Invoke(MethodInfo method, params object[] arguments)
        {
            try { method.Invoke(null, arguments.Length == 0 ? null : arguments); }
            catch (TargetInvocationException e) { Debug.LogException(e.InnerException ?? e); }
            catch (Exception e) { Debug.LogException(e); }
        }

        static bool Has(MemberInfo member, string attribute)
        {
            try
            {
                var attrs = member.GetCustomAttributesData();
                for (int i = 0; i < attrs.Count; i++)
                    if (attrs[i].AttributeType.FullName == attribute) return true;
            }
            catch (Exception)
            {
                // An attribute type that does not load: not one of ours.
            }
            return false;
        }

        static void ForEachType(Action<Type> action)
        {
            foreach (var assembly in GameDomain.Assemblies())
                foreach (var type in TypesOf(assembly)) action(type);
        }

        static Type[] TypesOf(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { return Array.FindAll(e.Types, t => t != null); }
        }

        static void ForEachStaticMethod(string attribute, Action<MethodInfo> action)
        {
            ForEachType(type =>
            {
                foreach (var method in StaticMethods(type))
                    if (!method.ContainsGenericParameters && Has(method, attribute)) action(method);
            });
        }
    }
}
