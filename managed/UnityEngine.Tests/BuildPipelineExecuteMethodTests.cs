using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using Unbound.Host;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.Networking;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Serial")]
    public class BuildPipelineExecuteMethodTests
    {
        class SampleBuildEntryPoints
        {
            public static string LastTempDependenciesPath;
            public static bool DependencyFileExistedDuringBuild;
            public static string[] CapturedCommandLineArgs;
            public static int SyncCalls;
            public static int AsyncTicks;
            public static int NestedCalls;

            public static void Reset()
            {
                LastTempDependenciesPath = null;
                DependencyFileExistedDuringBuild = false;
                CapturedCommandLineArgs = null;
                SyncCalls = 0;
                AsyncTicks = 0;
                NestedCalls = 0;
            }

            public static void BuildWithTemporaryDependenciesXml()
            {
                SyncCalls++;
                CapturedCommandLineArgs = Unbound.EditorProcess.GetCommandLineArgs();
                string tempDir = Path.Combine(Path.GetTempPath(), "unbound-exec-deps-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                string depsPath = Path.Combine(tempDir, "Dependencies.xml");
                LastTempDependenciesPath = depsPath;
                try
                {
                    File.WriteAllText(depsPath, "<dependencies><iosPods><iosPod name=\"SamplePod\" version=\"1.0.0\" /></iosPods></dependencies>");
                    var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
                    {
                        scenes = new[] { "Assets/Scenes/Main.unity" },
                        locationPathName = Path.Combine(tempDir, "XcodeOut"),
                        target = BuildTarget.iOS,
                        targetGroup = BuildTargetGroup.iOS,
                        options = BuildOptions.None,
                        extraScriptingDefines = new[] { "CUSTOM_BUILD_DEFINE" },
                    });
                    Assert.Equal(BuildResult.Succeeded, report.summary.result);
                }
                finally
                {
                    if (File.Exists(depsPath)) File.Delete(depsPath);
                    if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
                }
            }

            public static void AsyncUpdatePipelineWithCleanup()
            {
                string tempDir = Path.Combine(Path.GetTempPath(), "unbound-async-pipe-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                string depsPath = Path.Combine(tempDir, "Dependencies.xml");
                LastTempDependenciesPath = depsPath;
                int stage = 0;

                EditorApplication.CallbackFunction tick = null;
                tick = () =>
                {
                    AsyncTicks++;
                    stage++;
                    if (stage == 1)
                    {
                        File.WriteAllText(depsPath, "<dependencies><iosPods><iosPod name=\"AsyncPod\" /></iosPods></dependencies>");
                    }
                    else if (stage == 2)
                    {
                        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
                        {
                            scenes = new[] { "Assets/Scenes/Main.unity" },
                            locationPathName = Path.Combine(tempDir, "Out"),
                            target = BuildTarget.iOS,
                        });
                        Assert.Equal(BuildResult.Succeeded, report.summary.result);
                    }
                    else
                    {
                        if (File.Exists(depsPath)) File.Delete(depsPath);
                        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
                        EditorApplication.update -= tick;
                    }
                };
                EditorApplication.update += tick;
            }

            public static void ExitWithCustomCode()
            {
                EditorApplication.CallbackFunction tick = null;
                tick = () =>
                {
                    AsyncTicks++;
                    EditorApplication.update -= tick;
                    EditorApplication.Exit(42);
                };
                EditorApplication.update += tick;
            }

            private static void PrivateStaticMethodWithOptionalParam(int optional = 7)
            {
                SyncCalls += optional;
            }

            public void InstanceMethod() { }
            public void OverloadedInstanceMethod() { }
            public void OverloadedInstanceMethod(int x) { }
            public static void MethodWithRequiredParam(string required) { }

            public static void ChainedDelayAndSwappedUpdateStages()
            {
                EditorApplication.delayCall += () =>
                {
                    AsyncTicks++;
                    EditorApplication.delayCall += () =>
                    {
                        AsyncTicks++;
                        EditorApplication.CallbackFunction stage1 = null;
                        EditorApplication.CallbackFunction stage2 = null;
                        stage2 = () =>
                        {
                            AsyncTicks++;
                            EditorApplication.update -= stage2;
                        };
                        stage1 = () =>
                        {
                            AsyncTicks++;
                            EditorApplication.update -= stage1;
                            EditorApplication.update += stage2;
                        };
                        EditorApplication.update += stage1;
                    };
                };
            }

            public static class NestedBuilder
            {
                public static void Run() => NestedCalls++;
            }
        }

        static BuildReport SucceededReport(BuildPlayerOptions opts, ulong totalSize = 4096)
        {
            var summary = BuildSummary.Create(
                platform: opts.target,
                platformGroup: opts.targetGroup,
                outputPath: opts.locationPathName ?? string.Empty,
                options: opts.options,
                result: BuildResult.Succeeded,
                totalSize: totalSize,
                totalTime: TimeSpan.FromMilliseconds(25),
                startedAt: DateTime.UtcNow);
            return BuildReport.Create(summary, new[] { new BuildFile(1, opts.locationPathName ?? "", "Player", totalSize) });
        }

        [Fact]
        public void BuildPlayerWindowHandler_InvokesDefaultBuildMethodsWithoutRecursion()
        {
            var prevNative = BuildPipeline.s_NativeBuildPlayer;
            var prevCompletion = BuildPlayerWindow.buildCompletionHandler;
            BuildPlayerOptions? receivedByNative = null;
            BuildReport completedReport = null;
            int handlerCalls = 0;
            bool wasBuildingInsideNative = false;
            BuildResult recursiveAttemptResult = BuildResult.Unknown;

            try
            {
                BuildPlayerWindow.RegisterBuildPlayerHandler(null);
                BuildPlayerWindow.RegisterGetBuildPlayerOptionsHandler(null);

                BuildPipeline.s_NativeBuildPlayer = opts =>
                {
                    wasBuildingInsideNative = BuildPipeline.isBuildingPlayer;
                    receivedByNative = opts;
                    // Control: recursive BuildPipeline.BuildPlayer while already building must fail cleanly instead of recursing.
                    recursiveAttemptResult = BuildPipeline.BuildPlayer(opts).summary.result;
                    return SucceededReport(opts, totalSize: 12345);
                };

                BuildPlayerWindow.buildCompletionHandler = report => completedReport = report;

                BuildPlayerWindow.RegisterGetBuildPlayerOptionsHandler(opts =>
                {
                    opts.extraScriptingDefines = new[] { "FROM_OPTIONS_HANDLER" };
                    return opts;
                });

                BuildPlayerWindow.RegisterBuildPlayerHandler(opts =>
                {
                    handlerCalls++;
                    // Calling DefaultBuildMethods.BuildPlayer must invoke native build without re-entering this handler.
                    BuildPlayerWindow.DefaultBuildMethods.BuildPlayer(opts);
                });

                Assert.False(BuildPipeline.isBuildingPlayer);
                BuildPlayerWindow.InvokeBuildPlayerHandler(new BuildPlayerOptions
                {
                    target = BuildTarget.iOS,
                    locationPathName = "/tmp/unbound-handler-test-out",
                    scenes = new[] { "Assets/Scenes/Main.unity" },
                    options = BuildOptions.Development,
                });

                Assert.Equal(1, handlerCalls);
                Assert.True(wasBuildingInsideNative);
                Assert.False(BuildPipeline.isBuildingPlayer);
                Assert.Equal(BuildResult.Failed, recursiveAttemptResult);
                Assert.True(receivedByNative.HasValue);
                Assert.Equal(BuildTarget.iOS, receivedByNative.Value.target);
                Assert.Equal(BuildTargetGroup.iOS, receivedByNative.Value.targetGroup);
                Assert.Equal("/tmp/unbound-handler-test-out", receivedByNative.Value.locationPathName);
                Assert.Equal(new[] { "FROM_OPTIONS_HANDLER" }, receivedByNative.Value.extraScriptingDefines);
                Assert.NotNull(completedReport);
                Assert.Equal(BuildResult.Succeeded, completedReport.summary.result);
                Assert.Equal(12345UL, completedReport.summary.totalSize);
                Assert.Equal("", new BuildPlayerWindow.BuildMethodException().Message);
                Assert.Equal("boom", new BuildPlayerWindow.BuildMethodException("boom").Message);
            }
            finally
            {
                BuildPlayerWindow.RegisterBuildPlayerHandler(null);
                BuildPlayerWindow.RegisterGetBuildPlayerOptionsHandler(null);
                BuildPlayerWindow.buildCompletionHandler = prevCompletion;
                BuildPipeline.s_NativeBuildPlayer = prevNative;
            }
        }

        [Fact]
        public void ExecuteMethod_GeneratesTemporaryDependenciesXml_VisibleDuringBuild_AndCleansUp()
        {
            SampleBuildEntryPoints.Reset();
            var prevNative = BuildPipeline.s_NativeBuildPlayer;
            var prevCmd = Unbound.EditorProcess.s_CommandLine;
            var prevTarget = EditorUserBuildSettingsInfo.ActiveBuildTarget;
            var prevGroup = EditorUserBuildSettingsInfo.ActiveGroup;
            var prevSelectedGroup = EditorUserBuildSettings.selectedBuildTargetGroup;
            var prevDev = EditorUserBuildSettings.development;
            var prevSwitch = EditorUserBuildSettingsInfo.AllowHeadlessTargetSwitch;
            var prevScenes = EditorBuildSettings.scenes;

            try
            {
                BuildPipelineHost.ConfigureSession(new ConfigureBuildSessionRequest
                {
                    ActiveBuildTarget = (int)BuildTarget.iOS,
                    Development = false,
                    CommandLineArgs = new List<string>
                    {
                        "/opt/Unity/Editor/Unity",
                        "-batchmode",
                        "-executeMethod",
                        typeof(SampleBuildEntryPoints).FullName + ".BuildWithTemporaryDependenciesXml",
                        "-customArg",
                        "hello-build",
                    },
                    RunInitializeOnLoad = false,
                });

                BuildPipeline.s_NativeBuildPlayer = opts =>
                {
                    SampleBuildEntryPoints.DependencyFileExistedDuringBuild =
                        !string.IsNullOrEmpty(SampleBuildEntryPoints.LastTempDependenciesPath)
                        && File.Exists(SampleBuildEntryPoints.LastTempDependenciesPath)
                        && File.ReadAllText(SampleBuildEntryPoints.LastTempDependenciesPath).Contains("SamplePod", StringComparison.Ordinal);
                    Assert.Equal(new[] { "CUSTOM_BUILD_DEFINE" }, opts.extraScriptingDefines);
                    return SucceededReport(opts);
                };

                var resp = BuildPipelineHost.ExecuteMethod(new ExecuteMethodRequest
                {
                    MethodName = typeof(SampleBuildEntryPoints).FullName + ".BuildWithTemporaryDependenciesXml",
                });

                Assert.Equal(1, SampleBuildEntryPoints.SyncCalls);
                Assert.True(SampleBuildEntryPoints.DependencyFileExistedDuringBuild);
                Assert.False(File.Exists(SampleBuildEntryPoints.LastTempDependenciesPath));
                Assert.Equal(1, resp.BuildInvokedCount);
                Assert.True(resp.LastBuildSucceeded);
                Assert.False(resp.QuitRequested);
                Assert.Equal(0, resp.ExitCode);
                Assert.Contains("-customArg", SampleBuildEntryPoints.CapturedCommandLineArgs);
                Assert.Contains("hello-build", SampleBuildEntryPoints.CapturedCommandLineArgs);
            }
            finally
            {
                BuildPipeline.s_NativeBuildPlayer = prevNative;
                BuildPipeline.ResetBuildInvocationTracking();
                Unbound.EditorProcess.s_CommandLine = prevCmd;
                EditorUserBuildSettingsInfo.ActiveBuildTarget = prevTarget;
                EditorUserBuildSettingsInfo.ActiveGroup = prevGroup;
                EditorUserBuildSettings.selectedBuildTargetGroup = prevSelectedGroup;
                EditorUserBuildSettings.development = prevDev;
                EditorUserBuildSettingsInfo.AllowHeadlessTargetSwitch = prevSwitch;
                EditorBuildSettings.scenes = prevScenes;
                PlayerLoopDriver.ResetQuitState();
            }
        }

        [Fact]
        public void ExecuteMethod_PumpsAsyncEditorUpdatePipeline_AndIgnoresPreexistingPermanentListeners()
        {
            SampleBuildEntryPoints.Reset();
            var prevNative = BuildPipeline.s_NativeBuildPlayer;
            int backgroundTicks = 0;
            EditorApplication.CallbackFunction permanentBackground = () => backgroundTicks++;
            EditorApplication.update += permanentBackground;

            try
            {
                BuildPipeline.s_NativeBuildPlayer = opts =>
                {
                    SampleBuildEntryPoints.DependencyFileExistedDuringBuild =
                        File.Exists(SampleBuildEntryPoints.LastTempDependenciesPath)
                        && File.ReadAllText(SampleBuildEntryPoints.LastTempDependenciesPath).Contains("AsyncPod", StringComparison.Ordinal);
                    return SucceededReport(opts);
                };

                var resp = BuildPipelineHost.ExecuteMethod(new ExecuteMethodRequest
                {
                    MethodName = typeof(SampleBuildEntryPoints).FullName + ".AsyncUpdatePipelineWithCleanup",
                    TimeoutMs = 10_000,
                });

                Assert.Equal(3, SampleBuildEntryPoints.AsyncTicks);
                Assert.True(backgroundTicks >= 3);
                Assert.True(SampleBuildEntryPoints.DependencyFileExistedDuringBuild);
                Assert.False(File.Exists(SampleBuildEntryPoints.LastTempDependenciesPath));
                Assert.Equal(1, resp.BuildInvokedCount);
                Assert.True(resp.LastBuildSucceeded);
            }
            finally
            {
                EditorApplication.update -= permanentBackground;
                BuildPipeline.s_NativeBuildPlayer = prevNative;
            }
        }

        [Fact]
        public void ExecuteMethod_HonorsEditorApplicationExitCode_AndResolvesNestedAndPrivateStaticMethods()
        {
            SampleBuildEntryPoints.Reset();
            try
            {
                var exitResp = BuildPipelineHost.ExecuteMethod(new ExecuteMethodRequest
                {
                    MethodName = typeof(SampleBuildEntryPoints).FullName + ".ExitWithCustomCode",
                    TimeoutMs = 5_000,
                });
                Assert.True(exitResp.QuitRequested);
                Assert.Equal(42, exitResp.ExitCode);
                Assert.Equal(1, SampleBuildEntryPoints.AsyncTicks);

                // Private static method with optional parameter.
                BuildPipelineHost.ExecuteMethod(new ExecuteMethodRequest
                {
                    MethodName = typeof(SampleBuildEntryPoints).FullName + ".PrivateStaticMethodWithOptionalParam",
                });
                Assert.Equal(7, SampleBuildEntryPoints.SyncCalls);

                // Nested type written in dot syntax (`Outer.Inner.Method`).
                string dotNested = typeof(SampleBuildEntryPoints).FullName.Replace('+', '.') + ".NestedBuilder.Run";
                BuildPipelineHost.ExecuteMethod(new ExecuteMethodRequest { MethodName = dotNested });
                Assert.Equal(1, SampleBuildEntryPoints.NestedCalls);

                // Negative controls: instance method (including overloaded), required parameter, and missing method fail loudly.
                Assert.Throws<InvalidOperationException>(() =>
                    BuildPipelineHost.ResolveStaticMethod(typeof(SampleBuildEntryPoints).FullName + ".InstanceMethod"));
                var overloadedEx = Assert.Throws<InvalidOperationException>(() =>
                    BuildPipelineHost.ResolveStaticMethod(typeof(SampleBuildEntryPoints).FullName + ".OverloadedInstanceMethod"));
                Assert.Contains("instance method", overloadedEx.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Throws<InvalidOperationException>(() =>
                    BuildPipelineHost.ResolveStaticMethod(typeof(SampleBuildEntryPoints).FullName + ".MethodWithRequiredParam"));
                Assert.Throws<InvalidOperationException>(() =>
                    BuildPipelineHost.ResolveStaticMethod("NoSuchNamespace.NoSuchType.Build"));
            }
            finally
            {
                PlayerLoopDriver.ResetQuitState();
            }
        }

        [Fact]
        public void ExecuteMethod_PumpsChainedDelayCallsAndSwappedUpdateStages_AndRecordsEarlyValidationFailure()
        {
            SampleBuildEntryPoints.Reset();
            var prevNative = BuildPipeline.s_NativeBuildPlayer;
            int permanentTicks = 0;
            EditorApplication.CallbackFunction permanent = () => permanentTicks++;
            EditorApplication.update += permanent;

            try
            {
                var resp = BuildPipelineHost.ExecuteMethod(new ExecuteMethodRequest
                {
                    MethodName = typeof(SampleBuildEntryPoints).FullName + ".ChainedDelayAndSwappedUpdateStages",
                    TimeoutMs = 5_000,
                });
                Assert.Equal(4, SampleBuildEntryPoints.AsyncTicks);
                Assert.True(permanentTicks >= 1);
                Assert.False(resp.QuitRequested);

                // Early validation failure (empty locationPathName) must still record invocation count and failed report.
                BuildPipeline.ResetBuildInvocationTracking();
                BuildPipeline.s_NativeBuildPlayer = opts => SucceededReport(opts);
                var invalid = BuildPipeline.BuildPlayer(new BuildPlayerOptions
                {
                    target = BuildTarget.iOS,
                    locationPathName = "",
                    scenes = new[] { "Assets/Scenes/Main.unity" },
                });
                Assert.Equal(BuildResult.Failed, invalid.summary.result);
                Assert.Equal(1, BuildPipeline.s_BuildInvocationCount);
                Assert.Same(invalid, BuildPipeline.s_LastBuildReport);
            }
            finally
            {
                EditorApplication.update -= permanent;
                BuildPipeline.s_NativeBuildPlayer = prevNative;
            }
        }

        [Fact]
        public void SwitchActiveBuildTarget_RespectsAllowHeadlessTargetSwitch_AndRejectsMismatchedGroup()
        {
            var prevTarget = EditorUserBuildSettingsInfo.ActiveBuildTarget;
            var prevGroup = EditorUserBuildSettingsInfo.ActiveGroup;
            var prevSwitch = EditorUserBuildSettingsInfo.AllowHeadlessTargetSwitch;
            try
            {
                EditorUserBuildSettingsInfo.ActiveBuildTarget = BuildTarget.StandaloneLinux64;
                EditorUserBuildSettingsInfo.ActiveGroup = BuildTargetGroup.Standalone;

                // Control: switching is rejected when AllowHeadlessTargetSwitch is false.
                EditorUserBuildSettingsInfo.AllowHeadlessTargetSwitch = false;
                Assert.False(EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.iOS, BuildTarget.iOS));
                Assert.Equal(BuildTarget.StandaloneLinux64, EditorUserBuildSettings.activeBuildTarget);

                // Enabled in headless build sessions: valid target switches cleanly; mismatched group is rejected.
                EditorUserBuildSettingsInfo.AllowHeadlessTargetSwitch = true;
                Assert.False(EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Android, BuildTarget.iOS));
                Assert.Equal(BuildTarget.StandaloneLinux64, EditorUserBuildSettings.activeBuildTarget);

                Assert.True(EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.iOS, BuildTarget.iOS));
                Assert.Equal(BuildTarget.iOS, EditorUserBuildSettings.activeBuildTarget);
                Assert.Equal(BuildTargetGroup.iOS, EditorUserBuildSettings.activeBuildTargetGroup);
            }
            finally
            {
                EditorUserBuildSettingsInfo.ActiveBuildTarget = prevTarget;
                EditorUserBuildSettingsInfo.ActiveGroup = prevGroup;
                EditorUserBuildSettingsInfo.AllowHeadlessTargetSwitch = prevSwitch;
            }
        }

        [Fact]
        public void BuildPipelineOverloads_ForwardScenesAndReturnValidBuildReport()
        {
            var prevNative = BuildPipeline.s_NativeBuildPlayer;
            BuildPlayerOptions? captured = null;
            try
            {
                BuildPipeline.s_NativeBuildPlayer = opts =>
                {
                    captured = opts;
                    return SucceededReport(opts, totalSize: 2048);
                };

                var scenes = new[]
                {
                    new EditorBuildSettingsScene("Assets/Scenes/Boot.unity", true),
                    new EditorBuildSettingsScene("Assets/Scenes/Disabled.unity", false),
                    new EditorBuildSettingsScene("Assets/Scenes/Game.unity", true),
                };

                var report = BuildPipeline.BuildPlayer(scenes, "/tmp/out.apk", BuildTarget.Android, BuildOptions.Development);
                Assert.Equal(BuildResult.Succeeded, report.summary.result);
                Assert.Equal("/tmp/out.apk", report.summary.outputPath);
                Assert.Equal(2048UL, report.summary.totalSize);
                Assert.True(captured.HasValue);
                Assert.Equal(new[] { "Assets/Scenes/Boot.unity", "Assets/Scenes/Game.unity" }, captured.Value.scenes);
                Assert.Equal(BuildTarget.Android, captured.Value.target);
                Assert.Equal(BuildTargetGroup.Android, captured.Value.targetGroup);

                var stringOverload = BuildPipeline.BuildPlayer(new[] { "Assets/Scenes/Only.unity" }, "/tmp/out-linux", BuildTarget.StandaloneLinux64, BuildOptions.None);
                Assert.Equal(BuildResult.Succeeded, stringOverload.summary.result);
                Assert.Equal(new[] { "Assets/Scenes/Only.unity" }, captured.Value.scenes);
                Assert.Equal(BuildTargetGroup.Standalone, captured.Value.targetGroup);
            }
            finally
            {
                BuildPipeline.s_NativeBuildPlayer = prevNative;
            }
        }

        [Fact]
        public void UnityWebRequestAsyncOperation_SpinPollIsDone_CompletesWithoutPlayerLoop()
        {
            string tempFile = Path.Combine(Path.GetTempPath(), "unbound-uwr-spin-" + Guid.NewGuid().ToString("N") + ".txt");
            const string payload = "postprocess-web-request-ok";
            File.WriteAllText(tempFile, payload);
            int prevMainThread = PlayerLoopDriver.SetMainThreadToCurrent();
            try
            {
                using var request = UnityWebRequest.Get(new Uri(tempFile).AbsoluteUri);
                var op = request.SendWebRequest();

                // First poll must not synchronously complete inside SendWebRequest.
                Assert.False(op.isDone);

                var sw = Stopwatch.StartNew();
                while (!op.isDone)
                {
                    Assert.True(sw.ElapsedMilliseconds < 5_000, "UnityWebRequestAsyncOperation.isDone spin-wait timed out.");
                    Thread.Sleep(5);
                }

                Assert.Equal(UnityWebRequest.Result.Success, request.result);
                Assert.Equal(payload, request.downloadHandler.text);
            }
            finally
            {
                PlayerLoopDriver.RestoreMainThreadId(prevMainThread);
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
        }
    }

    [Collection(CollectibleContexts.Name)]
    public class BuildPipelineCollectibleContextTests
    {
        [Fact]
        public void MonoAppDomainGetAssemblies_ExcludesTemporaryIlppCollectibleContexts_AndKeepsUserContexts()
        {
            byte[] ilppBytes = CompileTinyAssembly("UnboundTestIlppTemp");
            byte[] userBytes = CompileTinyAssembly("UnboundTestUserCollectible");

            CollectibleContexts.Use("ILPP context 999999", ilppAlc =>
            {
                CollectibleContexts.Use("UserCustomCollectible", userAlc =>
                {
                    var ilppAsm = ilppAlc.LoadFromStream(new MemoryStream(ilppBytes));
                    var userAsm = userAlc.LoadFromStream(new MemoryStream(userBytes));

                    // Control: raw AppDomain.CurrentDomain.GetAssemblies() includes both collectible contexts.
                    var raw = AppDomain.CurrentDomain.GetAssemblies();
                    Assert.Contains(ilppAsm, raw);
                    Assert.Contains(userAsm, raw);

                    // Filtered MonoAppDomain.GetAssemblies excludes temporary ILPP contexts while keeping user contexts.
                    var filtered = Unbound.MonoAppDomain.GetAssemblies(AppDomain.CurrentDomain);
                    Assert.DoesNotContain(ilppAsm, filtered);
                    Assert.Contains(userAsm, filtered);
                    Assert.Contains(typeof(BuildPipelineCollectibleContextTests).Assembly, filtered);
                });
            });
        }

        static byte[] CompileTinyAssembly(string name)
        {
            var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText($"public static class {name}Marker {{ }}");
            var refs = new Microsoft.CodeAnalysis.MetadataReference[]
            {
                Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            };
            var comp = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
                name,
                new[] { tree },
                refs,
                new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
            using var ms = new MemoryStream();
            var emit = comp.Emit(ms);
            Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
            return ms.ToArray();
        }

        [Fact]
        public void ScanPluginTypes_PreservesGenericPreserveTypesAndAlwaysLinkAssemblies()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-scan-preserve-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string preserveDll = Path.Combine(tempDir, "SamplePreservePkg.dll");
                string alwaysLinkDll = Path.Combine(tempDir, "SampleAlwaysLinkPkg.dll");

                EmitAssemblyWithUnityRef(preserveDll, "SamplePreservePkg", """
                    using UnityEngine;
                    using UnityEngine.Scripting;

                    namespace SamplePkg
                    {
                        [Preserve]
                        public class GenericOp<T> { }

                        public class InitializerHost
                        {
                            [RuntimeInitializeOnLoadMethod]
                            static void OnBoot() { }
                        }

                        public class PlainHelper { }
                    }
                    """);

                EmitAssemblyWithUnityRef(alwaysLinkDll, "SampleAlwaysLinkPkg", """
                    using UnityEngine.Scripting;
                    [assembly: AlwaysLinkAssembly]
                    namespace AlwaysLinked { public class Entry { } }
                    """);

                var resp = BuildCallbacksHost.ScanPluginTypes(new ScanPluginTypesRequest
                {
                    DllPaths = new List<string>(),
                    PreserveScanDllPaths = new List<string> { preserveDll, alwaysLinkDll },
                });

                var preserved = resp.Types
                    .Where(t => t.Assembly == "SamplePreservePkg")
                    .Select(t => t.FullName)
                    .ToList();
                Assert.Contains("SamplePkg.GenericOp`1", preserved);
                Assert.Contains("SamplePkg.InitializerHost", preserved);
                Assert.DoesNotContain("SamplePkg.PlainHelper", preserved);

                Assert.Contains("SamplePreservePkg", resp.InitializerAssemblies);
                Assert.Contains("SampleAlwaysLinkPkg", resp.RootAssemblies);
                Assert.DoesNotContain("SamplePreservePkg", resp.RootAssemblies);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void ScanPluginTypesPreservesAbstractAndGenericMonoBehaviourAncestorsAcrossAssemblies()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"unbound_scan_mb_base_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                string baseDll = Path.Combine(tempDir, "SampleBasePkg.dll");
                string derivedDll = Path.Combine(tempDir, "SampleGame.dll");

                EmitAssemblyWithUnityRef(baseDll, "SampleBasePkg", """
                    using UnityEngine;
                    namespace SampleBase
                    {
                        public abstract class BaseServiceBehaviour : MonoBehaviour
                        {
                            protected virtual void OnEnable() { }
                        }

                        public abstract class SingletonBase<T> : BaseServiceBehaviour where T : MonoBehaviour
                        {
                            protected virtual void Awake() { }
                            protected virtual void OnDestroy() { }
                        }

                        public abstract class PlainGenericBase<T>
                        {
                            public virtual void Touch() { }
                        }
                    }
                    """);

                EmitAssemblyWithUnityRef(derivedDll, "SampleGame", """
                    using SampleBase;
                    namespace SampleGame
                    {
                        public sealed class ConcreteManager : SingletonBase<ConcreteManager> { }
                        public sealed class PlainDerived : PlainGenericBase<PlainDerived> { }
                    }
                    """, extraRefs: new[] { baseDll });

                var resp = BuildCallbacksHost.ScanPluginTypes(new ScanPluginTypesRequest
                {
                    DllPaths = new List<string>(),
                    PreserveScanDllPaths = new List<string> { baseDll, derivedDll },
                });

                var baseTypes = resp.Types
                    .Where(t => t.Assembly == "SampleBasePkg")
                    .Select(t => t.FullName)
                    .ToList();

                Assert.Contains("SampleBase.BaseServiceBehaviour", baseTypes);
                Assert.Contains("SampleBase.SingletonBase`1", baseTypes);
                Assert.DoesNotContain("SampleBase.PlainGenericBase`1", baseTypes);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void ScanPluginTypesPreservesInteropGuidTypesSiblingRegistrarsAndAssemblyReferences()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"unbound_scan_guid_refs_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                string coreDll = Path.Combine(tempDir, "SampleSerializerCore.dll");
                string dataDll = Path.Combine(tempDir, "SampleDataPkg.dll");

                EmitAssemblyWithUnityRef(coreDll, "SampleSerializerCore", """
                    using System.Runtime.InteropServices;
                    using UnityEngine.Scripting;
                    namespace SampleSer
                    {
                        public abstract class BaseRegistrar { public abstract void Register(); }

                        [Preserve]
                        public sealed class DefaultRegistrar : BaseRegistrar
                        {
                            public override void Register() { }
                        }

                        [Guid("11111111-2222-3333-4444-555555555555")]
                        public abstract class AbstractGuidBase { }
                    }
                    """);

                EmitAssemblyWithUnityRef(dataDll, "SampleDataPkg", """
                    using System.Runtime.InteropServices;
                    using SampleSer;
                    namespace SampleData
                    {
                        [Guid("EFCD0F49-38B7-4A7F-9AD5-AE39F9DB557F")]
                        public sealed class BoardPayload { }

                        public sealed class UnmarkedSiblingRegistrar : BaseRegistrar
                        {
                            public override void Register() { }
                        }

                        public sealed class PlainUnrelatedType { }
                    }
                    """, extraRefs: new[] { coreDll });

                var resp = BuildCallbacksHost.ScanPluginTypes(new ScanPluginTypesRequest
                {
                    DllPaths = new List<string>(),
                    PreserveScanDllPaths = new List<string> { coreDll, dataDll },
                });

                var dataTypes = resp.Types
                    .Where(t => t.Assembly == "SampleDataPkg")
                    .Select(t => t.FullName)
                    .ToList();
                var coreTypes = resp.Types
                    .Where(t => t.Assembly == "SampleSerializerCore")
                    .Select(t => t.FullName)
                    .ToList();

                Assert.Contains("SampleData.BoardPayload", dataTypes);
                Assert.Contains("SampleData.UnmarkedSiblingRegistrar", dataTypes);
                Assert.DoesNotContain("SampleData.PlainUnrelatedType", dataTypes);
                Assert.DoesNotContain("SampleSer.AbstractGuidBase", coreTypes);

                Assert.True(resp.AssemblyReferences.TryGetValue("SampleDataPkg", out var refs));
                Assert.Contains(refs, r => r.StartsWith("SampleSerializerCore,", StringComparison.Ordinal));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void ScanPluginTypes_PreservesAssemblyQualifiedTypeLiteralsForDynamicTypeGetType()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-scan-aqn-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string targetDll = Path.Combine(tempDir, "SampleSdk.Module.dll");
                string loaderDll = Path.Combine(tempDir, "SampleSdk.Core.dll");

                EmitAssemblyWithUnityRef(targetDll, "SampleSdk.Module", """
                    namespace SampleSdk.Mod
                    {
                        public sealed class StaticOnlyEntry
                        {
                            public static void Enable() { }
                        }

                        public sealed class VersionedEntry
                        {
                            public static void Enable() { }
                        }

                        public sealed class UnreferencedHelper { }
                    }
                    """);

                EmitAssemblyWithUnityRef(loaderDll, "SampleSdk.Core", """
                    namespace SampleSdk
                    {
                        public static class ModuleLoader
                        {
                            public static readonly string[] Modules = new[]
                            {
                                "SampleSdk.Mod.StaticOnlyEntry, SampleSdk.Module",
                                "SampleSdk.Mod.VersionedEntry, SampleSdk.Module, Version=1.0.0.0, Culture=neutral",
                                "SampleSdk.Mod.MissingType, SampleSdk.Module",
                                "Other.Type, MissingAssembly",
                                "Not a type name, just prose",
                            };
                        }
                    }
                    """);

                var resp = BuildCallbacksHost.ScanPluginTypes(new ScanPluginTypesRequest
                {
                    DllPaths = new List<string> { targetDll, loaderDll },
                    PreserveScanDllPaths = new List<string> { targetDll, loaderDll },
                });

                var modTypes = resp.Types
                    .Where(t => t.Assembly == "SampleSdk.Module")
                    .Select(t => t.FullName)
                    .ToList();

                Assert.Contains("SampleSdk.Mod.StaticOnlyEntry", modTypes);
                Assert.Contains("SampleSdk.Mod.VersionedEntry", modTypes);
                Assert.DoesNotContain("SampleSdk.Mod.UnreferencedHelper", modTypes);
                Assert.DoesNotContain("SampleSdk.Mod.MissingType", modTypes);
                Assert.DoesNotContain(resp.Types, t => t.Assembly == "MissingAssembly");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void ScanPluginTypes_PreservesSerializableTypesAndReflectionAttributes()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-scan-ser-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string pluginDll = Path.Combine(tempDir, "SamplePlugin.Base.dll");
                EmitAssemblyWithUnityRef(pluginDll, "SamplePlugin.Base", """
                    using System;
                    namespace SamplePlugin
                    {
                        [Serializable]
                        public abstract class BaseEntity { public string Id; }

                        [Serializable]
                        public sealed class UnrelatedPluginDto { public int Unused; }
                    }
                    """);

                string playerDll = Path.Combine(tempDir, "SampleGame.Configs.dll");
                EmitAssemblyWithUnityRef(playerDll, "SampleGame.Configs", """
                    using System;
                    namespace UnityWeld.Binding
                    {
                        public sealed class BindingAttribute : Attribute { }
                        public sealed class AdapterAttribute : Attribute { }
                    }
                    namespace Unrelated
                    {
                        public sealed class BindingAttribute : Attribute { }
                    }
                    namespace SampleGame
                    {
                        [Serializable]
                        public sealed class ConcreteConfig : SamplePlugin.BaseEntity { public int Level; }

                        [Serializable]
                        public struct ItemRecord { public float Weight; }

                        [Serializable]
                        public sealed class GenericRecord<T> { public T Value; }

                        public delegate void SampleCallback();
                        public enum SampleEnum { A, B }

                        [UnityWeld.Binding.Binding]
                        public sealed class SampleViewModel { }

                        [UnityWeld.Binding.Adapter]
                        public sealed class SampleAdapter { }

                        [Unrelated.Binding]
                        public sealed class UnrelatedBoundType { }
                    }
                    """, extraRefs: new[] { pluginDll });

                var resp = BuildCallbacksHost.ScanPluginTypes(new ScanPluginTypesRequest
                {
                    DllPaths = new List<string> { pluginDll },
                    PreserveScanDllPaths = new List<string> { pluginDll, playerDll },
                });

                var fullTypes = resp.Types
                    .Where(t => t.Assembly == "SampleGame.Configs")
                    .Select(t => t.FullName)
                    .ToList();
                var playerSerTypes = resp.SerializableTypes
                    .Where(t => t.Assembly == "SampleGame.Configs")
                    .Select(t => t.FullName)
                    .ToList();
                var pluginSerTypes = resp.SerializableTypes
                    .Where(t => t.Assembly == "SamplePlugin.Base")
                    .Select(t => t.FullName)
                    .ToList();

                Assert.Contains("SampleGame.SampleViewModel", fullTypes);
                Assert.Contains("SampleGame.SampleAdapter", fullTypes);
                Assert.DoesNotContain("SampleGame.UnrelatedBoundType", fullTypes);

                Assert.Empty(playerSerTypes);
                Assert.Contains("SamplePlugin.BaseEntity", pluginSerTypes);
                Assert.DoesNotContain("SamplePlugin.UnrelatedPluginDto", pluginSerTypes);
                Assert.Empty(resp.BinaryFormatterRdTypes);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void ScanPluginTypes_CollectsClosedBinaryFormatterListRdTypesOnlyForBinaryFormatterAssemblies()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-scan-bf-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string pluginDll = Path.Combine(tempDir, "SamplePlugin.Base.dll");
                EmitAssemblyWithUnityRef(pluginDll, "SamplePlugin.Base", """
                    using System;
                    namespace SamplePlugin
                    {
                        [Serializable]
                        public abstract class BaseEntity { public string Id; }
                    }
                    """);

                string bfDll = Path.Combine(tempDir, "SampleGame.BfLoader.dll");
                EmitAssemblyWithUnityRef(bfDll, "SampleGame.BfLoader", """
                    using System;
                    using System.Collections.Generic;
                    using System.IO;
                    using System.Runtime.Serialization.Formatters.Binary;
                    namespace SampleGame
                    {
                        [Serializable]
                        public sealed class MapRow : SamplePlugin.BaseEntity
                        {
                            public List<SubItem> SubItems;
                            public List<NestedItem> NestedItems;
                            public List<NotSerializable> Ignored;

                            [Serializable]
                            public sealed class NestedItem { public string Name; }
                        }
                        [Serializable]
                        public sealed class SubItem { public int Id; }
                        public sealed class NotSerializable { }
                        public static class Loader
                        {
                            public static List<SamplePlugin.BaseEntity> Load(byte[] bytes)
                            {
                                return (List<SamplePlugin.BaseEntity>)new BinaryFormatter().Deserialize(new MemoryStream(bytes));
                            }
                        }
                    }
                    """, extraRefs: new[] { pluginDll, typeof(System.Runtime.Serialization.Formatters.Binary.BinaryFormatter).Assembly.Location });

                var resp = BuildCallbacksHost.ScanPluginTypes(new ScanPluginTypesRequest
                {
                    DllPaths = new List<string> { pluginDll },
                    PreserveScanDllPaths = new List<string> { pluginDll, bfDll },
                });

                Assert.Contains("System.Collections.Generic.List`1[[SamplePlugin.BaseEntity, SamplePlugin.Base]]", resp.BinaryFormatterRdTypes);
                Assert.Contains("System.Collections.Generic.List`1[[SampleGame.SubItem, SampleGame.BfLoader]]", resp.BinaryFormatterRdTypes);
                Assert.Contains("System.Collections.Generic.List`1[[SampleGame.MapRow+NestedItem, SampleGame.BfLoader]]", resp.BinaryFormatterRdTypes);
                Assert.DoesNotContain("System.Collections.Generic.List`1[[SampleGame.NotSerializable, SampleGame.BfLoader]]", resp.BinaryFormatterRdTypes);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void ScanPluginTypes_HandlesAbstractMultiLevelSerializableBasesNestedTypeLiteralsAndSplitModels()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-bf-split-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string pluginDll = Path.Combine(tempDir, "SamplePlugin.Hierarchy.dll");
                EmitAssemblyWithUnityRef(pluginDll, "SamplePlugin.Hierarchy", """
                    using System;
                    namespace SamplePlugin
                    {
                        [Serializable]
                        public abstract class GrandBase { public string GrandId; }
                        [Serializable]
                        public abstract class MidAbstract : GrandBase { public int MidId; }
                        [Serializable]
                        public abstract class ExcludedAbstractException : Exception { }
                        public sealed class OuterHost
                        {
                            public sealed class InnerTarget { }
                        }
                    }
                    """);

                string modelsDll = Path.Combine(tempDir, "SampleGame.Models.dll");
                EmitAssemblyWithUnityRef(modelsDll, "SampleGame.Models", """
                    using System;
                    using System.Collections.Generic;
                    namespace SampleGame
                    {
                        [Serializable]
                        public sealed class LeafDto : SamplePlugin.MidAbstract
                        {
                            public List<SplitSubItem> Items;
                        }
                        [Serializable]
                        public sealed class SplitSubItem { public string Name; }
                        public static class TypeProbe
                        {
                            public static Type Find() => Type.GetType("SamplePlugin.OuterHost+InnerTarget, SamplePlugin.Hierarchy");
                        }
                    }
                    """, extraRefs: new[] { pluginDll });

                string loaderDll = Path.Combine(tempDir, "SampleGame.Loader.dll");
                EmitAssemblyWithUnityRef(loaderDll, "SampleGame.Loader", """
                    using System.IO;
                    using System.Runtime.Serialization.Formatters.Binary;
                    namespace SampleGame
                    {
                        public static class Persistence
                        {
                            public static object Read(byte[] bytes) => new BinaryFormatter().Deserialize(new MemoryStream(bytes));
                        }
                    }
                    """, extraRefs: new[] { typeof(System.Runtime.Serialization.Formatters.Binary.BinaryFormatter).Assembly.Location });

                var resp = BuildCallbacksHost.ScanPluginTypes(new ScanPluginTypesRequest
                {
                    DllPaths = new List<string> { pluginDll },
                    PreserveScanDllPaths = new List<string> { pluginDll, modelsDll, loaderDll },
                });

                Assert.Contains(resp.SerializableTypes, t => t.Assembly == "SamplePlugin.Hierarchy" && t.FullName == "SamplePlugin.MidAbstract");
                Assert.Contains(resp.SerializableTypes, t => t.Assembly == "SamplePlugin.Hierarchy" && t.FullName == "SamplePlugin.GrandBase");
                Assert.DoesNotContain(resp.SerializableTypes, t => t.FullName == "SamplePlugin.ExcludedAbstractException");
                Assert.Contains(resp.Types, t => t.Assembly == "SamplePlugin.Hierarchy" && t.FullName == "SamplePlugin.OuterHost/InnerTarget");
                Assert.Contains("System.Collections.Generic.List`1[[SampleGame.SplitSubItem, SampleGame.Models]]", resp.BinaryFormatterRdTypes);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void ScanPluginTypes_CollectsOdinSerializerClosedGenericRdTypesWhenSirenixPresent()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-odin-rd-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string sirenixDll = Path.Combine(tempDir, "Sirenix.Serialization.dll");
                EmitAssemblyWithUnityRef(sirenixDll, "Sirenix.Serialization", """
                    namespace Sirenix.Serialization
                    {
                        public class DictionaryFormatter<TKey, TValue> { }
                        public class KeyValuePairFormatter<TKey, TValue> { }
                        public class ListFormatter<T> { }
                        public class ArrayFormatter<T> { }
                        public class EnumSerializer<T> { }
                        public class ComplexTypeSerializer<T> { }
                        public class ReflectionFormatter<T> { }
                        public class SerializableFormatter<T> { }
                        public class PrimitiveArrayFormatter<T> { }
                    }
                    """);

                string gameDll = Path.Combine(tempDir, "SampleGame.Odin.dll");
                EmitAssemblyWithUnityRef(gameDll, "SampleGame.Odin", """
                    using System;
                    using System.Collections.Generic;
                    namespace SampleGame
                    {
                        public enum ModeKind { Normal, Hard }
                        public enum UnusedKind { A, B }
                        public struct RewardEntry { public int Count; }
                        public struct NestedAnchor { public float X; public float Y; }
                        public class AssetRef { public NestedAnchor Anchor; }
                        [Serializable]
                        public class StaticFieldHolder { public static UnusedKind IgnoredStatic; }
                        public class Catalog
                        {
                            public Dictionary<ModeKind, AssetRef> Modes;
                            public List<RewardEntry> Rewards;
                            public UnityEngine.Color[] Palette;
                            public List<UnityEngine.Vector3> Waypoints;
                        }
                    }
                    """);

                // Control: without Sirenix.Serialization staged, no Odin directives are emitted.
                var control = BuildCallbacksHost.ScanPluginTypes(new ScanPluginTypesRequest
                {
                    DllPaths = new List<string>(),
                    PreserveScanDllPaths = new List<string> { gameDll },
                });
                Assert.Empty(control.OdinSerializerRdTypes);

                // With Sirenix.Serialization staged, closed formatters and value-type serializers are collected.
                var resp = BuildCallbacksHost.ScanPluginTypes(new ScanPluginTypesRequest
                {
                    DllPaths = new List<string> { sirenixDll },
                    PreserveScanDllPaths = new List<string> { sirenixDll, gameDll },
                });
                Assert.Contains("Sirenix.Serialization.DictionaryFormatter`2[[SampleGame.ModeKind, SampleGame.Odin],[SampleGame.AssetRef, SampleGame.Odin]]", resp.OdinSerializerRdTypes);
                Assert.Contains("Sirenix.Serialization.EnumSerializer`1[[SampleGame.ModeKind, SampleGame.Odin]]", resp.OdinSerializerRdTypes);
                Assert.Contains("System.Collections.Generic.EnumEqualityComparer`1[[SampleGame.ModeKind, SampleGame.Odin]]", resp.OdinSerializerRdTypes);
                Assert.Contains("Sirenix.Serialization.SerializableFormatter`1[[System.Collections.Generic.EnumEqualityComparer`1[[SampleGame.ModeKind, SampleGame.Odin]], System.Private.CoreLib]]", resp.OdinSerializerRdTypes);
                Assert.DoesNotContain("System.Collections.Generic.EnumEqualityComparer`1[[SampleGame.UnusedKind, SampleGame.Odin]]", resp.OdinSerializerRdTypes);
                Assert.DoesNotContain("Sirenix.Serialization.EnumSerializer`1[[SampleGame.UnusedKind, SampleGame.Odin]]", resp.OdinSerializerRdTypes);
                Assert.Contains("Sirenix.Serialization.ListFormatter`1[[SampleGame.RewardEntry, SampleGame.Odin]]", resp.OdinSerializerRdTypes);
                Assert.Contains("Sirenix.Serialization.ComplexTypeSerializer`1[[SampleGame.RewardEntry, SampleGame.Odin]]", resp.OdinSerializerRdTypes);
                Assert.Contains("Sirenix.Serialization.ReflectionFormatter`1[[SampleGame.RewardEntry, SampleGame.Odin]]", resp.OdinSerializerRdTypes);
                Assert.Contains("Sirenix.Serialization.ReflectionFormatter`1[[SampleGame.NestedAnchor, SampleGame.Odin]]", resp.OdinSerializerRdTypes);
                Assert.Contains("Sirenix.Serialization.PrimitiveArrayFormatter`1[[System.Int32, System.Private.CoreLib]]", resp.OdinSerializerRdTypes);
                Assert.Contains("Sirenix.Serialization.ArrayFormatter`1[[System.Object, System.Private.CoreLib]]", resp.OdinSerializerRdTypes);
                Assert.Contains("Sirenix.Serialization.ArrayFormatter`1[[UnityEngine.Color, UnityEngine.CoreModule]]", resp.OdinSerializerRdTypes);
                Assert.Contains("Sirenix.Serialization.ComplexTypeSerializer`1[[UnityEngine.Color, UnityEngine.CoreModule]]", resp.OdinSerializerRdTypes);
                Assert.Contains("Sirenix.Serialization.ListFormatter`1[[UnityEngine.Vector3, UnityEngine.CoreModule]]", resp.OdinSerializerRdTypes);
                Assert.Contains("Sirenix.Serialization.ComplexTypeSerializer`1[[UnityEngine.Vector3, UnityEngine.CoreModule]]", resp.OdinSerializerRdTypes);

                // Unity link.xml namespace/prefix wildcards expand to exact defined type names for NativeAOT.
                var wildResp = BuildCallbacksHost.ScanPluginTypes(new ScanPluginTypesRequest
                {
                    DllPaths = new List<string> { gameDll },
                    PreserveScanDllPaths = new List<string> { gameDll },
                    LinkXmlWildcards = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["samplegame.odin"] = new List<string> { "SampleGame.*", "OtherNs.*" },
                    },
                });
                Assert.True(wildResp.ExpandedLinkXmlTypes.TryGetValue("samplegame.odin", out var patMap));
                Assert.Contains("SampleGame.Catalog", patMap["SampleGame.*"]);
                Assert.Contains("SampleGame.NestedAnchor", patMap["SampleGame.*"]);
                Assert.Empty(patMap["OtherNs.*"]);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void ScanPluginTypes_PreservesNonSerializableGenericAndAbstractBaseClassesOfSerializableTypes()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-nonser-base-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string pluginDll = Path.Combine(tempDir, "SamplePlugin.Base.dll");
                EmitAssemblyWithUnityRef(pluginDll, "SamplePlugin.Base", """
                    namespace SamplePlugin
                    {
                        public abstract class PluginBaseBuffer<T> { public T[] SerializedContents; }
                        public class UnrelatedPluginHelper { public int Unused; }
                    }
                    """);

                string playerDll = Path.Combine(tempDir, "SampleGame.Core.dll");
                EmitAssemblyWithUnityRef(playerDll, "SampleGame.Core", """
                    using System;
                    using SamplePlugin;
                    namespace SampleGame
                    {
                        // Non-[Serializable] generic and non-generic abstract bases in player assembly
                        public abstract class NativeListBase<T> where T : struct { public T[] serializedContents; }
                        [Serializable]
                        public class NativeIntList : NativeListBase<int> { }

                        public abstract class ConstraintsBatchBase { public int activeCount; }
                        [Serializable]
                        public class ShapeBatch : ConstraintsBatchBase { }

                        // Inheriting a non-[Serializable] generic base from a precompiled plugin DLL
                        [Serializable]
                        public class PluginDerivedBuffer : PluginBaseBuffer<float> { }

                        // Control: uninherited non-[Serializable] player class should not be added
                        public class UnrelatedPlainClass { public int Value; }
                    }
                    """, new[] { pluginDll });

                var resp = BuildCallbacksHost.ScanPluginTypes(new ScanPluginTypesRequest
                {
                    DllPaths = new List<string> { pluginDll },
                    PreserveScanDllPaths = new List<string> { pluginDll, playerDll },
                });

                Assert.Contains(resp.SerializableTypes, t => t.Assembly == "SampleGame.Core" && t.FullName == "SampleGame.NativeListBase`1");
                Assert.Contains(resp.SerializableTypes, t => t.Assembly == "SampleGame.Core" && t.FullName == "SampleGame.ConstraintsBatchBase");
                Assert.Contains(resp.SerializableTypes, t => t.Assembly == "SamplePlugin.Base" && t.FullName == "SamplePlugin.PluginBaseBuffer`1");
                Assert.DoesNotContain(resp.SerializableTypes, t => t.FullName == "SamplePlugin.UnrelatedPluginHelper");
                Assert.DoesNotContain(resp.SerializableTypes, t => t.FullName == "SampleGame.UnrelatedPlainClass");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void ScanPluginTypes_ExpandsOdinGenericContainerFieldTemplatesAcrossAssemblies()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-odin-generic-tmpl-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string sirenixDll = Path.Combine(tempDir, "Sirenix.Serialization.dll");
                EmitAssemblyWithUnityRef(sirenixDll, "Sirenix.Serialization", """
                    namespace Sirenix.Serialization
                    {
                        public class DictionaryFormatter<TKey, TValue> { }
                        public class KeyValuePairFormatter<TKey, TValue> { }
                        public class ListFormatter<T> { }
                        public class ArrayFormatter<T> { }
                        public class EnumSerializer<T> { }
                        public class ComplexTypeSerializer<T> { }
                        public class ReflectionFormatter<T> { }
                        public class SerializableFormatter<T> { }
                        public class PrimitiveArrayFormatter<T> { }
                    }
                    """);

                string sharedDll = Path.Combine(tempDir, "SampleShared.Collections.dll");
                EmitAssemblyWithUnityRef(sharedDll, "SampleShared.Collections", """
                    using System;
                    using System.Collections.Generic;
                    namespace SampleShared
                    {
                        [Serializable]
                        public class SerializableMap<TKey, TValue>
                        {
                            public List<TKey> keysList;
                            public List<TValue> valuesList;
                        }

                        public class NestedMapWrapper<TKey, TValue> : SerializableMap<TKey, TValue>
                        {
                        }
                    }
                    """);

                string gameDll = Path.Combine(tempDir, "SampleGame.Maps.dll");
                EmitAssemblyWithUnityRef(gameDll, "SampleGame.Maps", """
                    using System;
                    using SampleShared;
                    namespace SampleGame
                    {
                        public enum StageKind { Intro, Main, Ending }
                        public enum UnusedStageKind { None }
                        public struct StageMeta { public int Order; }
                        public class StageRef { }

                        [Serializable]
                        public class StageMap : SerializableMap<StageKind, StageRef> { }

                        public class Holder
                        {
                            public NestedMapWrapper<StageKind, StageMeta> Nested;
                        }
                    }
                    """, new[] { sharedDll });

                var resp = BuildCallbacksHost.ScanPluginTypes(new ScanPluginTypesRequest
                {
                    DllPaths = new List<string> { sirenixDll },
                    PreserveScanDllPaths = new List<string> { sirenixDll, sharedDll, gameDll },
                });

                Assert.Contains("Sirenix.Serialization.ListFormatter`1[[SampleGame.StageKind, SampleGame.Maps]]", resp.OdinSerializerRdTypes);
                Assert.Contains("Sirenix.Serialization.EnumSerializer`1[[SampleGame.StageKind, SampleGame.Maps]]", resp.OdinSerializerRdTypes);
                Assert.Contains("Sirenix.Serialization.ListFormatter`1[[SampleGame.StageRef, SampleGame.Maps]]", resp.OdinSerializerRdTypes);
                Assert.Contains("Sirenix.Serialization.ListFormatter`1[[SampleGame.StageMeta, SampleGame.Maps]]", resp.OdinSerializerRdTypes);
                Assert.Contains("Sirenix.Serialization.ComplexTypeSerializer`1[[SampleGame.StageMeta, SampleGame.Maps]]", resp.OdinSerializerRdTypes);
                Assert.Contains("Sirenix.Serialization.ReflectionFormatter`1[[SampleGame.StageMeta, SampleGame.Maps]]", resp.OdinSerializerRdTypes);
                Assert.DoesNotContain("Sirenix.Serialization.ListFormatter`1[[SampleGame.UnusedStageKind, SampleGame.Maps]]", resp.OdinSerializerRdTypes);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void ScanPluginTypes_PreservesUnityJobAndNativeContainerStructFieldsTransitively()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-job-structs-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string mathDll = Path.Combine(tempDir, "Unity.Mathematics.dll");
                EmitAssemblyWithUnityRef(mathDll, "Unity.Mathematics", """
                    namespace Unity.Mathematics
                    {
                        public struct float4 { public float x, y, z, w; }
                        public struct UnusedMathStruct { public int a; }
                    }
                    """);

                string collectionsDll = Path.Combine(tempDir, "Unity.Collections.dll");
                EmitAssemblyWithUnityRef(collectionsDll, "Unity.Collections", """
                    using Unity.Collections.LowLevel.Unsafe;
                    using Unity.Jobs.LowLevel.Unsafe;
                    namespace Unity.Collections
                    {
                        public struct AllocHandle { public int Value; }
                        public struct UnsafeQueue<T> where T : unmanaged
                        {
                            public struct ParallelWriter
                            {
                                internal AllocHandle m_AllocatorLabel;
                                [NativeSetThreadIndex] internal int m_ThreadIndex;
                            }
                        }
                        [NativeContainer]
                        public struct NativeQueue<T> where T : unmanaged
                        {
                            [NativeContainer]
                            [NativeContainerIsAtomicWriteOnly]
                            public struct ParallelWriter
                            {
                                internal UnsafeQueue<T>.ParallelWriter unsafeWriter;
                            }
                        }
                        public struct UnusedCollectionStruct { public int Unused; }
                    }
                    namespace Unity.Jobs
                    {
                        [JobProducerType(typeof(object))]
                        public interface IJobCustomDefer { void Execute(int index); }
                    }
                    """);

                string solverDll = Path.Combine(tempDir, "SampleSolver.dll");
                EmitAssemblyWithUnityRef(solverDll, "SampleSolver", """
                    using Unity.Collections;
                    using Unity.Jobs;
                    using Unity.Mathematics;
                    namespace SampleSolver
                    {
                        public struct ContactItem { public float4 Normal; public int BodyA; }
                        public struct GridHeader { public int Count; }
                        public struct UnusedPlainStruct { public int Ignored; }

                        public class SolverHost
                        {
                            struct GenerateContactsJob : IJobParallelFor
                            {
                                [ReadOnly] public GridHeader Header;
                                [WriteOnly] public NativeQueue<ContactItem>.ParallelWriter ContactsQueue;
                                public void Execute(int index) { }
                            }
                            struct CustomDeferJob : IJobCustomDefer
                            {
                                public float4 Gravity;
                                public void Execute(int index) { }
                            }
                        }
                    }
                    """, new[] { mathDll, collectionsDll });

                var resp = BuildCallbacksHost.ScanPluginTypes(new ScanPluginTypesRequest
                {
                    DllPaths = new List<string>(),
                    PreserveScanDllPaths = new List<string> { mathDll, collectionsDll, solverDll },
                });

                Assert.Contains(resp.SerializableTypes, t => t.Assembly == "SampleSolver" && t.FullName == "SampleSolver.SolverHost/GenerateContactsJob");
                Assert.Contains(resp.SerializableTypes, t => t.Assembly == "SampleSolver" && t.FullName == "SampleSolver.SolverHost/CustomDeferJob");
                Assert.Contains(resp.SerializableTypes, t => t.Assembly == "SampleSolver" && t.FullName == "SampleSolver.GridHeader");
                Assert.Contains(resp.SerializableTypes, t => t.Assembly == "SampleSolver" && t.FullName == "SampleSolver.ContactItem");
                Assert.Contains(resp.SerializableTypes, t => t.Assembly == "Unity.Collections" && t.FullName == "Unity.Collections.NativeQueue`1/ParallelWriter");
                Assert.Contains(resp.SerializableTypes, t => t.Assembly == "Unity.Collections" && t.FullName == "Unity.Collections.UnsafeQueue`1/ParallelWriter");
                Assert.Contains(resp.SerializableTypes, t => t.Assembly == "Unity.Collections" && t.FullName == "Unity.Collections.AllocHandle");
                Assert.Contains(resp.SerializableTypes, t => t.Assembly == "Unity.Mathematics" && t.FullName == "Unity.Mathematics.float4");
                Assert.DoesNotContain(resp.SerializableTypes, t => t.FullName == "SampleSolver.UnusedPlainStruct");
                Assert.DoesNotContain(resp.SerializableTypes, t => t.FullName == "Unity.Collections.UnusedCollectionStruct");
                Assert.DoesNotContain(resp.SerializableTypes, t => t.FullName == "Unity.Mathematics.UnusedMathStruct");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        static void EmitAssemblyWithUnityRef(string outputPath, string assemblyName, string source, string[] extraRefs = null)
        {
            var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source);
            var refs = new List<Microsoft.CodeAnalysis.MetadataReference>
            {
                Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(Assembly.Load("System.Runtime").Location),
                Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(RuntimeInitializeOnLoadMethodAttribute).Assembly.Location),
            };
            if (extraRefs != null)
            {
                foreach (var r in extraRefs)
                    refs.Add(Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(r));
            }
            var comp = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
                assemblyName,
                new[] { tree },
                refs,
                new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
            using var fs = File.Create(outputPath);
            var emit = comp.Emit(fs);
            Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        }

        [Fact]
        public void BuildPlayerDurationIsExcludedFromPipelineIdleTimeout()
        {
            var prevNative = BuildPipeline.s_NativeBuildPlayer;
            long baseline = BuildPipeline.s_BuildPlayerElapsedMs;
            try
            {
                BuildPipeline.s_NativeBuildPlayer = opts =>
                {
                    Thread.Sleep(250);
                    return BuildReport.Create(
                        BuildSummary.Create(
                            platform: opts.target,
                            platformGroup: opts.targetGroup,
                            outputPath: opts.locationPathName ?? string.Empty,
                            options: opts.options,
                            result: BuildResult.Succeeded,
                            totalSize: 1024,
                            totalTime: TimeSpan.FromMilliseconds(250),
                            startedAt: DateTime.UtcNow),
                        Array.Empty<BuildFile>());
                };

                EditorApplication.CallbackFunction tick = null;
                int ticks = 0;
                tick = () =>
                {
                    ticks++;
                    if (ticks == 1)
                    {
                        BuildPipeline.BuildPlayer(new BuildPlayerOptions
                        {
                            scenes = new[] { "Assets/Main.unity" },
                            locationPathName = "Out",
                            target = BuildTarget.iOS,
                        });
                    }
                    else
                    {
                        EditorApplication.update -= tick;
                    }
                };
                EditorApplication.update += tick;

                // Timeout is 150ms, shorter than the 250ms synchronous BuildPlayer call;
                // because BuildPlayer duration is excluded, pumping completes without throwing.
                var pumpMethod = typeof(BuildPipelineHost).GetMethod(
                    "PumpEditorPipeline",
                    BindingFlags.NonPublic | BindingFlags.Static);
                Assert.NotNull(pumpMethod);
                pumpMethod.Invoke(null, new object[]
                {
                    new HashSet<Delegate>(),
                    new HashSet<Delegate>(),
                    typeof(BuildPipelineCollectibleContextTests).Assembly,
                    150,
                });

                Assert.Equal(2, ticks);
                Assert.True(BuildPipeline.s_BuildPlayerElapsedMs - baseline >= 200);
            }
            finally
            {
                BuildPipeline.s_NativeBuildPlayer = prevNative;
            }
        }

        [Fact]
        public void ScanPluginTypes_CollectsEcsClosedGenericDynamicDependenciesAndAutoReset()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-ecs-dyndep-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string ecsDll = Path.Combine(tempDir, "Leopotam.Ecs.dll");
                EmitAssemblyWithUnityRef(ecsDll, "Leopotam.Ecs", """
                    namespace Leopotam.Ecs
                    {
                        public interface IEcsSystem { }
                        public interface IEcsRunSystem : IEcsSystem { void Run(); }
                        public interface IEcsAutoReset<T> where T : struct { void AutoReset(ref T c); }
                        public class EcsFilter { }
                        public class EcsFilter<T> : EcsFilter where T : struct
                        {
                            public class Exclude<E> : EcsFilter<T> where E : struct { }
                        }
                        sealed class RemoveOneFrame<T> : IEcsRunSystem where T : struct
                        {
                            readonly EcsFilter<T> _oneFrames = null;
                            void IEcsRunSystem.Run() { }
                        }
                        public sealed class EcsSystems
                        {
                            public EcsSystems OneFrame<T>() where T : struct => this;
                            public EcsSystems Add(IEcsSystem s) => this;
                        }
                    }
                    """);

                string gameDll = Path.Combine(tempDir, "SampleGame.Ecs.dll");
                EmitAssemblyWithUnityRef(gameDll, "SampleGame.Ecs", """
                    using Leopotam.Ecs;
                    namespace SampleGame
                    {
                        public struct SampleSignal { }
                        public struct SampleFlag { }
                        public struct UnusedSignal { }
                        public struct ResettableComp : IEcsAutoReset<ResettableComp>
                        {
                            public void AutoReset(ref ResettableComp c) { }
                        }
                        public class FilteredSystem : IEcsRunSystem
                        {
                            readonly EcsFilter<SampleSignal>.Exclude<SampleFlag> _filter = null;
                            public void Run() { }
                        }
                        public class GenericSystem<T> : IEcsRunSystem where T : struct
                        {
                            readonly EcsFilter<T> _items = null;
                            public void Run() { }
                        }
                        public class Startup
                        {
                            public void Init(EcsSystems systems)
                            {
                                systems.OneFrame<SampleSignal>();
                                systems.Add(new FilteredSystem());
                                systems.Add(new GenericSystem<ResettableComp>());
                            }
                        }
                    }
                    """, extraRefs: new[] { ecsDll });

                string plainDll = Path.Combine(tempDir, "SampleGame.Plain.dll");
                EmitAssemblyWithUnityRef(plainDll, "SampleGame.Plain", """
                    namespace SampleGame { public class PlainClass { public int Value; } }
                    """);

                // Control: without Leopotam.Ecs staged, no ECS DynamicDependency entries are emitted.
                var control = BuildCallbacksHost.ScanPluginTypes(new ScanPluginTypesRequest
                {
                    DllPaths = new List<string>(),
                    PreserveScanDllPaths = new List<string> { plainDll },
                });
                Assert.Empty(control.DynamicDependencyTypes);

                var resp = BuildCallbacksHost.ScanPluginTypes(new ScanPluginTypesRequest
                {
                    DllPaths = new List<string>(),
                    PreserveScanDllPaths = new List<string> { ecsDll, gameDll },
                });
                Assert.Contains(resp.DynamicDependencyTypes,
                    d => d.Assembly == "Leopotam.Ecs"
                        && d.FullName == "Leopotam.Ecs.RemoveOneFrame`1[[SampleGame.SampleSignal, SampleGame.Ecs]]");
                Assert.Contains(resp.DynamicDependencyTypes,
                    d => d.Assembly == "Leopotam.Ecs"
                        && d.FullName == "Leopotam.Ecs.EcsFilter`1[[SampleGame.SampleSignal, SampleGame.Ecs]]");
                Assert.Contains(resp.DynamicDependencyTypes,
                    d => d.Assembly == "Leopotam.Ecs"
                        && d.FullName == "Leopotam.Ecs.EcsFilter`1+Exclude`1[[SampleGame.SampleSignal, SampleGame.Ecs],[SampleGame.SampleFlag, SampleGame.Ecs]]");
                Assert.Contains(resp.DynamicDependencyTypes,
                    d => d.Assembly == "SampleGame.Ecs"
                        && d.FullName == "SampleGame.GenericSystem`1[[SampleGame.ResettableComp, SampleGame.Ecs]]");
                Assert.Contains(resp.DynamicDependencyTypes,
                    d => d.Assembly == "Leopotam.Ecs"
                        && d.FullName == "Leopotam.Ecs.EcsFilter`1[[SampleGame.ResettableComp, SampleGame.Ecs]]");
                Assert.Contains(resp.Types,
                    t => t.Assembly == "SampleGame.Ecs" && t.FullName == "SampleGame.ResettableComp");
                Assert.DoesNotContain(resp.DynamicDependencyTypes,
                    d => d.FullName.Contains("UnusedSignal", StringComparison.Ordinal));

                // When Leopotam.Ecs is staged as a precompiled plugin DLL (in DllPaths),
                // closed generic filters and OneFrame systems must still be discovered.
                var pluginResp = BuildCallbacksHost.ScanPluginTypes(new ScanPluginTypesRequest
                {
                    DllPaths = new List<string> { ecsDll },
                    PreserveScanDllPaths = new List<string> { ecsDll, gameDll },
                });
                Assert.Contains(pluginResp.DynamicDependencyTypes,
                    d => d.Assembly == "Leopotam.Ecs"
                        && d.FullName == "Leopotam.Ecs.RemoveOneFrame`1[[SampleGame.SampleSignal, SampleGame.Ecs]]");
                Assert.Contains(pluginResp.DynamicDependencyTypes,
                    d => d.Assembly == "Leopotam.Ecs"
                        && d.FullName == "Leopotam.Ecs.EcsFilter`1+Exclude`1[[SampleGame.SampleSignal, SampleGame.Ecs],[SampleGame.SampleFlag, SampleGame.Ecs]]");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void ScanPluginTypes_PreservesSameAssemblyFieldAndPropertyModelTypesOfRootedComponents()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-model-root-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string splineDll = Path.Combine(tempDir, "SampleLib.Spline.dll");
                EmitAssemblyWithUnityRef(splineDll, "SampleLib.Spline", """
                    using System;
                    using UnityEngine;
                    namespace SampleLib
                    {
                        public class RuntimePolyline { public readonly float length; }
                        public class ControlCurve { public int segments; }
                        public class UnrelatedHelper { public int count; }
                        [Serializable]
                        public class SplineData { public ControlCurve curve; }
                        public class SplineComponent : MonoBehaviour
                        {
                            [SerializeField] SplineData data;
                            public RuntimePolyline Polyline { get; }
                        }
                    }
                    """);

                string unrelatedDll = Path.Combine(tempDir, "SampleLib.Unrelated.dll");
                EmitAssemblyWithUnityRef(unrelatedDll, "SampleLib.Unrelated", """
                    namespace SampleUnrelated
                    {
                        public class HiddenModel { public float length; }
                        public class PlainService { public HiddenModel Model { get; } }
                    }
                    """);

                var resp = BuildCallbacksHost.ScanPluginTypes(new ScanPluginTypesRequest
                {
                    DllPaths = new List<string>(),
                    PreserveScanDllPaths = new List<string> { splineDll, unrelatedDll },
                });

                Assert.Contains(resp.Types, t => t.Assembly == "SampleLib.Spline" && t.FullName == "SampleLib.RuntimePolyline");
                Assert.Contains(resp.Types, t => t.Assembly == "SampleLib.Spline" && t.FullName == "SampleLib.ControlCurve");
                Assert.DoesNotContain(resp.Types, t => t.Assembly == "SampleLib.Spline" && t.FullName == "SampleLib.UnrelatedHelper");
                Assert.DoesNotContain(resp.Types, t => t.Assembly == "SampleLib.Unrelated" && t.FullName == "SampleUnrelated.HiddenModel");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
