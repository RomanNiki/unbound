using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection(CollectibleContexts.Name)]
    public class EditStartupDomainReloadTests
    {
        [Fact]
        public void CompatGateIsEnabledForMeasured6000_0AndDisabledForUnmeasuredFamilies()
        {
            using (TestRelease.Pin(TestRelease.Measured))
                Assert.True(Compat.StartupImportDomainReloadMeasured);
            using (TestRelease.Pin(TestRelease.Unmeasured))
                Assert.False(Compat.StartupImportDomainReloadMeasured);
        }

        [Fact]
        public void HasCallbacksForMatchesPostprocessAllAssetsDispatchRules()
        {
            var fourArg = typeof(FourArgPostprocessor).GetMethod("OnPostprocessAllAssets", BindingFlags.Static | BindingFlags.NonPublic);
            var fiveArg = typeof(FiveArgPostprocessor).GetMethod("OnPostprocessAllAssets", BindingFlags.Static | BindingFlags.NonPublic);
            var empty = new ProjectImports.Changes();
            var withImported = new ProjectImports.Changes { Imported = new[] { "Assets/A.txt" } };

            Assert.False(AssetPostprocessing.HasCallbacksFor(new List<MethodInfo>(), withImported));
            Assert.False(AssetPostprocessing.HasCallbacksFor(new List<MethodInfo> { fourArg }, empty));
            Assert.True(AssetPostprocessing.HasCallbacksFor(new List<MethodInfo> { fourArg }, withImported));
            Assert.True(AssetPostprocessing.HasCallbacksFor(new List<MethodInfo> { fiveArg }, empty));
        }

        [Fact]
        public void CollectibleDomainReloadUnloadsOldContextResetsStaticsAndDelegatesAndKeepsEngineAssetsAndDirtyScriptedYaml()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-domain-reload-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevUpdate = EditorApplication.update;
            var prevFilter = GameDomain.ImageFilter;
            const BindingFlags k_Static = BindingFlags.NonPublic | BindingFlags.Static;
            var epValuesField = typeof(EditorPrefs).GetField("s_Values", k_Static);
            var epDeletedField = typeof(EditorPrefs).GetField("s_Deleted", k_Static);
            var prevEpValues = epValuesField.GetValue(null);
            var prevEpDeleted = epDeletedField.GetValue(null);
            var prevEpDir = Environment.GetEnvironmentVariable("UNBOUND_EDITOR_PREFS");
            var epTempDir = Path.Combine(tempDir, "editor-prefs");
            Directory.CreateDirectory(epTempDir);
            try
            {
                Environment.SetEnvironmentVariable("UNBOUND_EDITOR_PREFS", epTempDir);
                epValuesField.SetValue(null, null);
                epDeletedField.SetValue(null, null);
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);
                Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
                GameDomain.ImageFilter = null;

                var asmName = "ReloadProbe_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var dllPath = CompileProbeAssembly(tempDir, asmName);
                var scriptGuid = "11111111111111111111111111111111";
                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/Editor/Probe.cs",
                    Editor = true,
                    Sources = new[] { "Assets/Editor/Probe.cs" },
                };
                gameAsm.Scripts.Add(("StartupProbeAsset", scriptGuid, "", "StartupProbeAsset"));

                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);
                GameDomain.SetExecutionOrders(new Dictionary<string, int> { { scriptGuid, -25 } });

                var engineGuid = "22222222222222222222222222222222";
                var createdGuid = "33333333333333333333333333333333";
                var createdPath = "Assets/StartupProbeAsset.asset";
                File.WriteAllText(Path.Combine(tempDir, createdPath), "");
                var cleanCreatedGuid = "33333333333333333333333333333334";
                var cleanCreatedPath = "Assets/CleanStartupProbeAsset.asset";
                File.WriteAllText(Path.Combine(tempDir, cleanCreatedPath), "");

                var scriptObj = new MonoScript(Array.Empty<byte>(), "StartupProbeAsset", scriptGuid) { IsPersistentAsset = true };
                var scriptFile = new LoadedFile { Guid = scriptGuid, Path = "Assets/Editor/StartupProbeAsset.cs", MainObject = scriptObj };
                scriptFile.Objects[11500000] = scriptObj;
                AssetDatabaseRuntime.AddLoaded(scriptFile);

                var tex = new Texture2D(4, 4) { name = "KeptTexture" };
                var engineFile = new LoadedFile { Guid = engineGuid, Path = "Assets/Kept.png", MainObject = tex };
                engineFile.Objects[2800000] = tex;
                AssetDatabaseRuntime.AddLoaded(engineFile);

                int hostUpdateRuns = 0;
                EditorApplication.CallbackFunction hostHandler = () => hostUpdateRuns++;
                EditorApplication.update = hostHandler;
                int hostSrpRuns = 0;
                Action<UnityEditor.Rendering.RenderingLayersLimitSettings, string> hostSrpHandler = (_, _) => hostSrpRuns++;
                Action<ProbeSrpSettings, string> hostProbeSrpHandler = (_, _) => hostSrpRuns++;
                SessionState.SetInt("q861.domain1.runs", 0);

                RunEditStartupInDomain1(asmName, createdGuid, createdPath, cleanCreatedGuid, cleanCreatedPath, hostSrpHandler, hostProbeSrpHandler);

                bool collected = EditStartupDomainReload.Reload();
                Assert.True(collected);

                // AssetPreview.ClearTypeThumbnailCache ran during domain reload and cleared s_TypeThumbnails.
                var thumbCaches = (Dictionary<Type, Texture2D>[])typeof(AssetPreview)
                    .GetField("s_TypeThumbnails", BindingFlags.Static | BindingFlags.NonPublic)
                    .GetValue(null);
                Assert.Empty(thumbCaches[0]);
                Assert.Empty(thumbCaches[1]);

                // No duplicate copies of the probe assembly remain in the AppDomain.
                var loadedCopies = AppDomain.CurrentDomain.GetAssemblies()
                    .Where(a => a.GetName().Name == asmName)
                    .ToList();
                Assert.Single(loadedCopies);

                var domain2Asm = GameDomain.Find(asmName);
                Assert.NotNull(domain2Asm);
                Assert.False(AssemblyLoadContext.GetLoadContext(domain2Asm).IsCollectible);

                // Execution orders survive the reload and rebind to Domain 2 types.
                var domain2AssetType = domain2Asm.GetType("StartupProbeAsset");
                Assert.True(ScriptMessages.ExecutionOrders.TryGetValue(domain2AssetType, out int order));
                Assert.Equal(-25, order);

                // Domain 1 static fields reset in Domain 2.
                var holder = domain2Asm.GetType("StartupHolder");
                Assert.Same(holder, Type.GetType($"StartupHolder, {asmName}", throwOnError: false));
                Assert.Same(domain2Asm.GetType("StartupUxmlData"), UnityEngine.UIElements.UxmlUtility.ParseType($"StartupUxmlData, {asmName}"));
                Assert.False((bool)holder.GetField("StaticFlag").GetValue(null));
                Assert.False((bool)holder.GetField("UpdateQueued").GetValue(null));
                Assert.Equal(0, (int)holder.GetField("UpdateRuns").GetValue(null));

                // Domain 1 delegates, wrapped SRP subscribers, DragAndDrop handlers, PlayerLoop, InputForUI, Lightmapping, and MainThreadContext state were cleared; host delegate preserved.
                EditorApplication.update?.Invoke();
                EditorUserBuildSettings.Internal_ActiveBuildTargetChanged();
                EditorUtility.audioMasterMute = !EditorUtility.audioMasterMute;
                EditorUtility.audioMasterMute = !EditorUtility.audioMasterMute;
                EditorGUIUtility.ContextualPropertyMenuCallback(new GenericMenu(), null);
                EditorPrefs.SetInt("q861.reload.pref", 1);
                EditorPrefs.DeleteKey("q861.reload.pref");
                BeforeRenderHelper.Invoke();
                EditorApplication.RunEditorCallbacksNow();
                UnityEngine.Rendering.GraphicsSettings.CallOnIRenderPipelineGraphicsSettingsChange(
                    new ProbeSrpSettings(), "maxLightRenderingLayers");
                Assert.Equal(2, hostUpdateRuns);
                Assert.Equal(1, hostSrpRuns);
                UnityEngine.Rendering.GraphicsSettings.Unsubscribe(hostSrpHandler);
                UnityEngine.Rendering.GraphicsSettings.Unsubscribe(hostProbeSrpHandler);
                Assert.Equal(0, SessionState.GetInt("q861.domain1.runs", 0));
                Assert.False(PostprocessBuildPlayer.GetProjectBootConfigKeyValue("domain1-key", out _));
                Assert.DoesNotContain(UnityEditor.MPE.ChannelService.s_Handlers.Values, list => list.Count > 0);
                Assert.Null(PlayerLoopDriver.CurrentLoop.subSystemList?.FirstOrDefault().updateDelegate);
                Assert.False(DragAndDrop.HasHandler(DragAndDropWindowTarget.sceneView));
                Assert.True(DragAndDrop.HasHandler(DragAndDropWindowTarget.projectBrowser));
                Assert.NotNull(Lightmapping.GetAdditionalBakeDelegate());
                Assert.True(Lightmapping.IsDefaultAdditionalBakeDelegate);
                float bakeProgress = 0f;
                bool bakeDone = false;
                Lightmapping.AdditionalBake(ref bakeProgress, ref bakeDone);
                Assert.True(bakeDone);
                Assert.False(UnityEngine.Experimental.GlobalIllumination.Lightmapping.HasCustomDelegate);
                MainThreadContext.Instance.RunPending();
                Assert.Equal(0, SessionState.GetInt("q861.domain1.runs", 0));

                // SessionState survived the domain reload.
                Assert.Equal("kept-value", SessionState.GetString("q861.reload.test", ""));

                // Pure engine-type loaded file stayed intact in AssetDatabaseRuntime without re-import.
                Assert.Same(engineFile, AssetDatabaseRuntime.LoadedOrNull(engineGuid));

                // Dirty scripted asset round-tripped in memory with Domain 2's CLR type and dirty state.
                var restoredFile = AssetDatabaseRuntime.LoadedOrNull(createdGuid);
                Assert.NotNull(restoredFile);
                var restoredAsset = restoredFile.MainObject;
                Assert.NotNull(restoredAsset);
                Assert.Same(domain2Asm, restoredAsset.GetType().Assembly);
                Assert.Equal(42, (int)restoredAsset.GetType().GetField("Value").GetValue(restoredAsset));
                Assert.True(EditorUtility.IsDirty(restoredAsset));

                // Clean CreateAsset entry also stayed tracked in s_Created with Domain 2's CLR type.
                Assert.True(AssetDatabase.IsCreated(cleanCreatedGuid));
                var restoredCleanFile = AssetDatabaseRuntime.LoadedOrNull(cleanCreatedGuid);
                Assert.NotNull(restoredCleanFile);
                Assert.NotNull(restoredCleanFile.MainObject);
                Assert.Same(domain2Asm, restoredCleanFile.MainObject.GetType().Assembly);
                Assert.False(EditorUtility.IsDirty(restoredCleanFile.MainObject));

                AssetDatabase.RemoveCreatedForDomainReload(cleanCreatedGuid);
                AssetDatabaseRuntime.EvictForDomainReload(cleanCreatedGuid);
                AssetDatabase.RemoveCreatedForDomainReload(createdGuid);
                AssetDatabaseRuntime.EvictForDomainReload(createdGuid);
                AssetDatabaseRuntime.EvictForDomainReload(engineGuid);
                AssetDatabaseRuntime.EvictForDomainReload(scriptGuid);
                Object.DestroyImmediate(tex);
                Object.DestroyImmediate(scriptObj);
            }
            finally
            {
                Environment.SetEnvironmentVariable("UNBOUND_EDITOR_PREFS", prevEpDir);
                epValuesField.SetValue(null, prevEpValues);
                epDeletedField.SetValue(null, prevEpDeleted);
                EditorApplication.update = prevUpdate;
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                UnityEditor.MPE.ChannelService.CloseChannel("q861-test");
                SessionState.EraseString("q861.reload.test");
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ExistingDirtyYamlAssetRoundTripsAndNonYamlLogsWarningAcrossReload()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-yaml-reload-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            var prevLog = Debug.unityLogger.logHandler;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);
                Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
                GameDomain.ImageFilter = null;

                var asmName = "YamlReloadProbe_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var dllPath = CompileProbeAssembly(tempDir, asmName);
                var scriptGuid = "44444444444444444444444444444444";
                var yamlGuid = "55555555555555555555555555555555";
                var yamlRel = "Assets/ExistingProbe.asset";
                var yamlDisk = Path.Combine(tempDir, yamlRel);
                File.WriteAllText(yamlDisk,
                    "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" +
                    "--- !u!114 &11400000\nMonoBehaviour:\n" +
                    "  m_ObjectHideFlags: 0\n  m_CorrespondingSourceObject: {fileID: 0}\n" +
                    "  m_PrefabInstance: {fileID: 0}\n  m_PrefabAsset: {fileID: 0}\n" +
                    "  m_GameObject: {fileID: 0}\n  m_Enabled: 1\n  m_EditorHideFlags: 0\n" +
                    $"  m_Script: {{fileID: 11500000, guid: {scriptGuid}, type: 3}}\n" +
                    "  m_Name: ExistingProbe\n  m_EditorClassIdentifier: \n  Value: 7\n");

                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/Editor/Probe.cs",
                    Editor = true,
                    Sources = new[] { "Assets/Editor/Probe.cs" },
                };
                gameAsm.Scripts.Add(("StartupProbeAsset", scriptGuid, "", "StartupProbeAsset"));

                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);

                var scriptObj = new MonoScript(Array.Empty<byte>(), "StartupProbeAsset", scriptGuid) { IsPersistentAsset = true };
                var scriptFile = new LoadedFile { Guid = scriptGuid, Path = "Assets/Editor/StartupProbeAsset.cs", MainObject = scriptObj };
                scriptFile.Objects[11500000] = scriptObj;
                AssetDatabaseRuntime.AddLoaded(scriptFile);

                var log = new CapturingLogHandler();
                Debug.unityLogger.logHandler = log;

                var captured = CaptureExistingYamlAndNonYamlInDomain1(asmName, yamlGuid, yamlDisk, yamlRel);
                Assert.NotNull(captured);
                Assert.Contains(log.Warnings, w => w.Contains("dirty binary asset 'Assets/ExistingBinary.bin'", StringComparison.Ordinal));

                bool collected = EditStartupDomainReload.Reload();
                Assert.True(collected);

                EditStartupDomainReload.RestoreCapturedAssets(new List<EditStartupDomainReload.CapturedAsset> { captured });

                var domain2Asm = GameDomain.Find(asmName);
                var restoredFile = AssetDatabaseRuntime.LoadedOrNull(yamlGuid);
                Assert.NotNull(restoredFile);
                var restoredObj = restoredFile.MainObject;
                Assert.NotNull(restoredObj);
                Assert.Same(domain2Asm, restoredObj.GetType().Assembly);
                Assert.Equal(99, (int)restoredObj.GetType().GetField("Value").GetValue(restoredObj));
                Assert.True(EditorUtility.IsDirty(restoredObj));

                AssetDatabaseRuntime.EvictForDomainReload(yamlGuid);
                AssetDatabaseRuntime.EvictForDomainReload(scriptGuid);
                Object.DestroyImmediate(scriptObj);
            }
            finally
            {
                Debug.unityLogger.logHandler = prevLog;
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void IsolatedEditStartupRunsSeparateInitializersBeforePostprocessAllAssetsAndReloads()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-initorder-reload-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevReadOnly = ProjectInfo.ReadOnly;
            var prevFilter = GameDomain.ImageFilter;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);
                ProjectInfo.ReadOnly = true;
                Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
                GameDomain.ImageFilter = null;
                SessionState.EraseString("q861.sep.seen");

                var asmName = "SepInitProbe_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var dllPath = CompileSeparateInitAssembly(tempDir, asmName);
                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/Editor/SepInit.cs",
                    Editor = true,
                    Sources = new[] { "Assets/Editor/SepInit.cs" },
                };

                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);
                var changes = new ProjectImports.Changes { Imported = new[] { "Assets/Startup.txt" }, First = false };
                bool quit = EditorInitialization.RunIsolatedEditStartupImportForStart(changes);
                Assert.False(quit);

                // Separate [InitializeOnLoad], [InitializeOnLoadMethod], and [DidReloadScripts] all ran in Domain 1 before OnPostprocessAllAssets.
                Assert.Equal("ctor=True,method=True,reloaded=True,after=True,playing=False", SessionState.GetString("q861.sep.seen", ""));

                // Domain 1 was unloaded and replaced with non-collectible Domain 2 with fresh statics.
                var domain2Asm = GameDomain.Find(asmName);
                Assert.NotNull(domain2Asm);
                Assert.False(AssemblyLoadContext.GetLoadContext(domain2Asm).IsCollectible);
                Assert.False((bool)domain2Asm.GetType("SeparateInit").GetField("AfterReload").GetValue(null));
                Assert.False((bool)domain2Asm.GetType("SeparateMethodInit").GetField("Ready").GetValue(null));
            }
            finally
            {
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                ProjectInfo.ReadOnly = prevReadOnly;
                SessionState.EraseString("q861.sep.seen");
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void IsolatedEditStartupExitLeavesSessionNotPlayingWithoutReload()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-exit-startup-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevReadOnly = ProjectInfo.ReadOnly;
            var prevFilter = GameDomain.ImageFilter;
            var prevPlaying = EditorSession.IsPlaying;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);
                ProjectInfo.ReadOnly = true;
                Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
                GameDomain.ImageFilter = null;
                EditorSession.IsPlaying = true;

                RunIsolatedEditStartupExitScenario(tempDir);
            }
            finally
            {
                typeof(PlayerLoopDriver).GetField("s_QuitRequested", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, false);
                typeof(PlayerLoopDriver).GetField("s_EditorExit", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, false);
                EditorSession.IsPlaying = prevPlaying;
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                ProjectInfo.ReadOnly = prevReadOnly;
                var unloaded = GameDomain.CurrentContext?.IsCollectible == true ? GameDomain.UnloadCurrent() : null;
                if (unloaded != null) CollectibleContexts.WaitForCollection(unloaded);
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void RunIsolatedEditStartupExitScenario(string tempDir)
        {
            var asmName = "ExitStartupProbe_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var dllPath = EmitAssembly(tempDir, asmName, @"
using UnityEditor;
public class ExitPostprocessor : AssetPostprocessor
{
    static void OnPostprocessAllAssets(string[] i, string[] d, string[] m, string[] mf, bool r) => EditorApplication.Exit(0);
}");
            var gameAsm = new GameAssembly
            {
                Name = asmName,
                Dll = dllPath,
                SourcePath = "Assets/Editor/ExitPostprocessor.cs",
                Editor = true,
                Sources = new[] { "Assets/Editor/ExitPostprocessor.cs" },
            };

            GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);
            var changes = new ProjectImports.Changes { Imported = new[] { "Assets/Startup.txt" }, First = false };
            bool quit = EditorInitialization.RunIsolatedEditStartupImportForStart(changes);
            Assert.True(quit);
            Assert.False(EditorSession.IsPlaying);
            Assert.True(AssemblyLoadContext.GetLoadContext(GameDomain.Find(asmName)).IsCollectible);
            EditStartupDomainReload.ClearDomainState(GameDomain.CurrentContext);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static EditStartupDomainReload.CapturedAsset CaptureExistingYamlAndNonYamlInDomain1(string asmName, string yamlGuid, string yamlDisk, string yamlRel)
        {
            var docs = EditStartupDomainReload.ParseYamlDocuments(File.ReadAllText(yamlDisk));
            var file = AssetDatabaseRuntime.LoadYamlFromDocuments(yamlGuid, yamlRel, 11400000, docs);
            Assert.NotNull(file);
            var asset = file.MainObject;
            Assert.NotNull(asset);
            asset.GetType().GetField("Value").SetValue(asset, 99);
            EditorUtility.SetDirty(asset);

            var binCaptured = EditStartupDomainReload.CaptureExistingDirtyAsset(yamlGuid, file, "binary", yamlDisk, "Assets/ExistingBinary.bin", 11400000);
            Assert.Null(binCaptured);
            var yamlCaptured = EditStartupDomainReload.CaptureExistingDirtyAsset(yamlGuid, file, "yaml", yamlDisk, yamlRel, 11400000);
            AssetDatabaseRuntime.EvictForDomainReload(yamlGuid);
            return yamlCaptured;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void RunEditStartupInDomain1(string asmName, string createdGuid, string createdPath, string cleanCreatedGuid, string cleanCreatedPath,
            Action<UnityEditor.Rendering.RenderingLayersLimitSettings, string> hostSrpHandler,
            Action<ProbeSrpSettings, string> hostProbeSrpHandler)
        {
            var domain1Asm = GameDomain.Find(asmName);
            Assert.NotNull(domain1Asm);
            Assert.True(AssemblyLoadContext.GetLoadContext(domain1Asm).IsCollectible);
            Assert.NotNull(GameDomain.ResolveType($"StartupHolder, {asmName}"));
            Assert.NotNull(GameDomain.ResolveType($"System.Collections.Generic.List`1[[StartupHolder, {asmName}]], System.Collections"));
            Assert.Null(Type.GetType($"StartupHolder, {asmName}", throwOnError: false));

            var holder = domain1Asm.GetType("StartupHolder");
            holder.GetMethod("RunStartup").Invoke(null, new object[] { hostSrpHandler });
            var domainProbeSrp = (Action<ProbeSrpSettings, string>)Delegate.CreateDelegate(
                typeof(Action<ProbeSrpSettings, string>), holder.GetMethod("OnSrpChanged", BindingFlags.Static | BindingFlags.NonPublic));
            UnityEngine.Rendering.GraphicsSettings.Subscribe(domainProbeSrp + hostProbeSrpHandler);
            Assert.True((bool)holder.GetField("StaticFlag").GetValue(null));
            Assert.True((bool)holder.GetField("UpdateQueued").GetValue(null));

            var delayedAction = (EditorApplication.CallbackFunction)Delegate.CreateDelegate(
                typeof(EditorApplication.CallbackFunction), holder.GetMethod("OnDelayed", BindingFlags.Static | BindingFlags.NonPublic));
            EditorApplication.CallDelayed(delayedAction, 0d);

            var chanHandler = (Action<int, byte[]>)Delegate.CreateDelegate(
                typeof(Action<int, byte[]>), holder.GetMethod("OnChannel", BindingFlags.Static | BindingFlags.NonPublic));
            UnityEditor.MPE.ChannelService.GetOrCreateChannel("q861-test", chanHandler);

            var inputMethod = typeof(EditStartupDomainReloadTests)
                .GetMethod(nameof(ConsumeInputFor), BindingFlags.Static | BindingFlags.NonPublic)
                .MakeGenericMethod(holder);
            var inputHandler = (UnityEngine.InputForUI.EventConsumer)Delegate.CreateDelegate(
                typeof(UnityEngine.InputForUI.EventConsumer), inputMethod);
            UnityEngine.InputForUI.EventProvider.Subscribe(inputHandler);

            var missingCharMethod = typeof(EditStartupDomainReloadTests)
                .GetMethod(nameof(OnMissingCharFor), BindingFlags.Static | BindingFlags.NonPublic)
                .MakeGenericMethod(holder);
            var missingCharHandler = (UnityEngine.TextCore.Text.TextGenerator.MissingCharacterEventCallback)Delegate.CreateDelegate(
                typeof(UnityEngine.TextCore.Text.TextGenerator.MissingCharacterEventCallback), missingCharMethod);
            UnityEngine.TextCore.Text.TextGenerator.OnMissingCharacter += missingCharHandler;

            // Also test UxmlUtility.ParseType honoring explicit non-game assembly qualifier and generic collectible-domain types.
            Assert.Same(typeof(System.Collections.Generic.List<>).MakeGenericType(domain1Asm.GetType("StartupUxmlData")),
                UnityEngine.UIElements.UxmlUtility.ParseType($"System.Collections.Generic.List`1[[StartupUxmlData, {asmName}]], System.Collections"));
            Assert.Same(typeof(EditStartupDomainReloadTests),
                UnityEngine.UIElements.UxmlUtility.ParseType(typeof(EditStartupDomainReloadTests).AssemblyQualifiedName));

            // Post Domain-1 continuations via direct Post, MainThreadAwaitable.OnCompleted, and PlayerLoopDriver.RunOnMainThread.
            var postMethod = (System.Threading.SendOrPostCallback)Delegate.CreateDelegate(
                typeof(System.Threading.SendOrPostCallback), holder.GetMethod("OnPosted", BindingFlags.Static | BindingFlags.NonPublic));
            MainThreadContext.Instance.Post(postMethod, null);
            var mainAction = (Action)Delegate.CreateDelegate(
                typeof(Action), holder.GetMethod("OnMainThreadAction", BindingFlags.Static | BindingFlags.NonPublic));
            new MainThreadAwaitable(MainThreadContext.Instance, -1).OnCompleted(mainAction);
            var mainThreadField = typeof(PlayerLoopDriver).GetField("s_MainThreadId", BindingFlags.Static | BindingFlags.NonPublic);
            int prevMainThreadId = (int)mainThreadField.GetValue(null);
            try
            {
                mainThreadField.SetValue(null, Environment.CurrentManagedThreadId);
                var bg = new System.Threading.Thread(() => PlayerLoopDriver.RunOnMainThread(mainAction));
                bg.Start();
                bg.Join();
            }
            finally
            {
                mainThreadField.SetValue(null, prevMainThreadId);
            }
            Assert.Equal(0, SessionState.GetInt("q861.domain1.runs", 0));

            Assert.NotEmpty(Unity.Properties.TypeUtility.GetTypeDisplayName(holder));
            var uxmlData = Activator.CreateInstance(domain1Asm.GetType("StartupUxmlData"));
            Assert.NotNull(UnityEngine.UIElements.UxmlSerializedDataUtility.CopySerialized(uxmlData));

            var assetType = domain1Asm.GetType("StartupProbeAsset");
            var closedGenericAssetType = typeof(ScriptableSingleton<>).MakeGenericType(assetType);
            Assert.NotNull(AssetPreview.GetMiniTypeThumbnail(typeof(Camera)));
            Assert.NotNull(AssetPreview.GetMiniTypeThumbnail(assetType));
            Assert.NotNull(AssetPreview.GetMiniTypeThumbnail(closedGenericAssetType));
            var thumbCaches = (Dictionary<Type, Texture2D>[])typeof(AssetPreview)
                .GetField("s_TypeThumbnails", BindingFlags.Static | BindingFlags.NonPublic)
                .GetValue(null);
            int skinIndex = EditorGUIUtility.isProSkin ? 1 : 0;
            Assert.True(thumbCaches[skinIndex].ContainsKey(typeof(Camera)));
            Assert.False(thumbCaches[skinIndex].ContainsKey(assetType));
            Assert.False(thumbCaches[skinIndex].ContainsKey(closedGenericAssetType));

            var asset = ScriptableObject.CreateInstance(assetType);
            asset.name = "StartupProbeAsset";
            assetType.GetField("Value").SetValue(asset, 42);
            AssetDatabase.TrackCreated(createdGuid, createdPath, asset);
            EditorUtility.SetDirty(asset);

            var cleanAsset = ScriptableObject.CreateInstance(assetType);
            cleanAsset.name = "CleanStartupProbeAsset";
            AssetDatabase.TrackCreated(cleanCreatedGuid, cleanCreatedPath, cleanAsset);
            EditorUtility.ClearDirty(cleanAsset);
        }

        static string CompileProbeAssembly(string dir, string asmName)
        {
            const string source = @"
using System;
using Unity.Collections;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Experimental.GlobalIllumination;
using UnityEngine.LowLevel;
using UnityEngine.Rendering;

public class StartupProbeAsset : ScriptableObject
{
    public int Value = 7;
}

[Serializable]
public class StartupUxmlData
{
    public int Number = 3;
}

public static class StartupHolder
{
    public static bool StaticFlag;
    public static bool UpdateQueued;
    public static int UpdateRuns;
    public static int DelayedRuns;
    public static int BeforeRenderRuns;
    public static int PostedRuns;

    public static void RunStartup(Action<RenderingLayersLimitSettings, string> hostSrpHandler)
    {
        StaticFlag = true;
        UpdateQueued = true;
        SessionState.SetString(""q861.reload.test"", ""kept-value"");
        EditorApplication.update += OnUpdate;
#pragma warning disable 618
        EditorUserBuildSettings.activeBuildTargetChanged += OnUpdate;
#pragma warning restore 618
        Application.onBeforeRender += OnBeforeRender;
        GraphicsSettings.Subscribe<RenderingLayersLimitSettings>(OnSrpChanged);
        GraphicsSettings.Subscribe<RenderingLayersLimitSettings>((Action<RenderingLayersLimitSettings, string>)OnSrpChanged + hostSrpHandler);
        AudioSettings.Mobile.OnMuteStateChanged += OnMuteChanged;
        var muteEvt = typeof(EditorUtility).GetEvent(""onAudioMasterMuteWasUpdated"", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        if (muteEvt != null)
        {
            Action<bool> muteCb = OnMuteChanged;
            var muteDel = Delegate.CreateDelegate(muteEvt.EventHandlerType, muteCb.Target, muteCb.Method);
            muteEvt.GetAddMethod(true).Invoke(null, new object[] { muteDel });
        }
        var pbpType = typeof(EditorUtility).Assembly.GetType(""UnityEditor.PostprocessBuildPlayer"");
        pbpType?.GetMethod(""AddProjectBootConfigKeyValue"", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
            ?.Invoke(null, new object[] { ""domain1-key"", ""1"" });
        var ctxEvt = typeof(EditorGUIUtility).GetEvent(""contextualPropertyMenu"", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        if (ctxEvt != null)
        {
            Action<GenericMenu, SerializedProperty> ctxCb = (gm, p) => OnUpdate();
            ctxEvt.GetAddMethod(true).Invoke(null, new object[] { ctxCb });
        }
        var prefEvt = typeof(EditorPrefs).GetEvent(""onValueWasUpdated"", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        if (prefEvt != null)
        {
            Action<string> prefCb = k => OnUpdate();
            var prefDel = Delegate.CreateDelegate(prefEvt.EventHandlerType, prefCb.Target, prefCb.Method);
            prefEvt.GetAddMethod(true).Invoke(null, new object[] { prefDel });
        }
        RemoteSettings.Completed += OnRemoteCompleted;
        CustomRenderTextureManager.textureLoaded += OnCustomTexLoaded;
        UnityEditor.Lightmapping.SetAdditionalBakeDelegate(OnAdditionalBake);
        UnityEngine.Experimental.GlobalIllumination.Lightmapping.SetDelegate(
            (UnityEngine.Experimental.GlobalIllumination.Lightmapping.RequestLightsDelegate)OnRequestLights
            + UnityEngine.Experimental.GlobalIllumination.Lightmapping.GetDelegate());
        DragAndDrop.AddDropHandler(OnProjectDrop);
        DragAndDrop.AddDropHandler(OnSceneDrop);
        DragAndDrop.AddDropHandler((DragAndDrop.SceneDropHandler)null);
        var loop = PlayerLoop.GetDefaultPlayerLoop();
        loop.subSystemList[0].updateDelegate += OnLoopTick;
        PlayerLoop.SetPlayerLoop(loop);
    }

    static void BumpDomain1Run() => SessionState.SetInt(""q861.domain1.runs"", SessionState.GetInt(""q861.domain1.runs"", 0) + 1);

    static void OnUpdate()
    {
        UpdateQueued = false;
        UpdateRuns++;
        BumpDomain1Run();
    }

    static void OnDelayed() { DelayedRuns++; BumpDomain1Run(); }
    static void OnBeforeRender() { BeforeRenderRuns++; BumpDomain1Run(); }
    static void OnPosted(object state) { PostedRuns++; BumpDomain1Run(); }
    static void OnMainThreadAction() { PostedRuns++; BumpDomain1Run(); }
    static void OnChannel(int id, byte[] data) => BumpDomain1Run();
    static void OnSrpChanged(RenderingLayersLimitSettings s, string p) => BumpDomain1Run();
    static void OnMuteChanged(bool muted) { }
    static void OnRemoteCompleted(bool wasUpdated, bool settingsChanged, int response) { }
    static void OnCustomTexLoaded(CustomRenderTexture tex) { }
    static void OnAdditionalBake(ref float progress, ref bool done) { progress = 1f; done = true; }
    static void OnRequestLights(Light[] requests, NativeArray<LightDataGI> output) { }
    static DragAndDropVisualMode OnProjectDrop(int id, string path, bool perform) => DragAndDropVisualMode.None;
    static DragAndDropVisualMode OnSceneDrop(UnityEngine.Object dropUpon, Vector3 wp, Vector2 vp, Transform parent, bool perform) => DragAndDropVisualMode.None;
    static void OnLoopTick() { }
}";
            return EmitAssembly(dir, asmName, source);
        }

        static bool ConsumeInputFor<T>(in UnityEngine.InputForUI.Event ev) => false;
        static void OnMissingCharFor<T>(uint unicode, int stringIndex, UnityEngine.TextCore.Text.TextInfo text, UnityEngine.TextCore.Text.FontAsset fontAsset) { }

        static string CompileSeparateInitAssembly(string dir, string asmName)
        {
            const string source = @"
using UnityEditor;
using UnityEditor.Callbacks;

[InitializeOnLoad]
public static class SeparateInit
{
    public static bool Ready;
    public static bool AfterReload;

    static SeparateInit()
    {
        Ready = true;
        AssemblyReloadEvents.afterAssemblyReload += () => AfterReload = true;
    }
}

public static class SeparateMethodInit
{
    public static bool Ready;
    public static bool Reloaded;

    [InitializeOnLoadMethod]
    static void OnLoad() => Ready = true;

    [DidReloadScripts]
    static void OnReload() => Reloaded = true;
}

public class SeparatePostprocessor : AssetPostprocessor
{
    static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom, bool didDomainReload)
    {
        SessionState.SetString(""q861.sep.seen"",
            $""ctor={SeparateInit.Ready},method={SeparateMethodInit.Ready},reloaded={SeparateMethodInit.Reloaded},after={SeparateInit.AfterReload},playing={EditorApplication.isPlayingOrWillChangePlaymode}"");
    }
}";
            return EmitAssembly(dir, asmName, source);
        }

        static string EmitAssembly(string dir, string asmName, string source)
        {
            var tree = CSharpSyntaxTree.ParseText(source);
            var refs = new List<MetadataReference>
            {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(UnityEngine.Object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(UnityEditor.Editor).Assembly.Location),
            };
            var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
            var sysRuntime = Path.Combine(runtimeDir, "System.Runtime.dll");
            if (File.Exists(sysRuntime)) refs.Add(MetadataReference.CreateFromFile(sysRuntime));

            var compilation = CSharpCompilation.Create(
                asmName,
                new[] { tree },
                refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
            var dllPath = Path.Combine(dir, asmName + ".dll");
            var emit = compilation.Emit(dllPath);
            Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
            return dllPath;
        }

        [Fact]
        public void EventProviderClearDomainStateReinitializesWhenEngineRegistrationsRemain()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-eventprovider-reload-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevFilter = GameDomain.ImageFilter;
            UnityEngine.InputForUI.EventConsumer engineConsumer = (in UnityEngine.InputForUI.Event ev) => false;
            try
            {
                GameDomain.ImageFilter = null;
                RunEventProviderClearDomainStateScenario(tempDir, engineConsumer);
            }
            finally
            {
                UnityEngine.InputForUI.EventProvider.Unsubscribe(engineConsumer);
                GameDomain.ImageFilter = prevFilter;
                var unloaded = GameDomain.CurrentContext?.IsCollectible == true ? GameDomain.UnloadCurrent() : null;
                if (unloaded != null) CollectibleContexts.WaitForCollection(unloaded);
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void RunEventProviderClearDomainStateScenario(string tempDir, UnityEngine.InputForUI.EventConsumer engineConsumer)
        {
            var asmName = "InputProviderProbe_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var dllPath = EmitAssembly(tempDir, asmName, "public sealed class InputDomainMarker {}");
            var gameAsm = new GameAssembly { Name = asmName, Dll = dllPath, SourcePath = "Assets/Marker.cs", Editor = false, Sources = new[] { "Assets/Marker.cs" } };
            GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);
            var oldContext = GameDomain.CurrentContext;
            var markerType = GameDomain.Find(asmName).GetType("InputDomainMarker");

            UnityEngine.InputForUI.EventProvider.Subscribe(engineConsumer);
            var domainImpl = (UnityEngine.InputForUI.IEventProviderImpl)Activator.CreateInstance(typeof(DomainScopedProvider<>).MakeGenericType(markerType));
            // Case 1: SetMockProvider(domainImpl) over default engine InputManagerProvider clears stale engine s_implMockBackup too.
            UnityEngine.InputForUI.EventProvider.SetMockProvider(domainImpl);
            UnityEngine.InputForUI.EventProvider.ClearDomainState(oldContext);

            var implField = typeof(UnityEngine.InputForUI.EventProvider).GetField("s_impl", BindingFlags.Static | BindingFlags.NonPublic);
            var backupField = typeof(UnityEngine.InputForUI.EventProvider).GetField("s_implMockBackup", BindingFlags.Static | BindingFlags.NonPublic);
            var initField = typeof(UnityEngine.InputForUI.EventProvider).GetField("m_IsInitialized", BindingFlags.Static | BindingFlags.NonPublic);
            var enabledField = typeof(UnityEngine.InputForUI.EventProvider).GetField("m_IsEnabled", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.Null(backupField.GetValue(null));
            Assert.IsType<UnityEngine.InputForUI.InputManagerProvider>(implField.GetValue(null));
            Assert.True((bool)initField.GetValue(null));
            Assert.True((bool)enabledField.GetValue(null));

            // Case 2: Domain-1 SetEnabled(false) while an engine consumer remains registered is restored to enabled + initialized on reload.
            UnityEngine.InputForUI.EventProvider.SetEnabled(false);
            Assert.False((bool)enabledField.GetValue(null));
            Assert.False((bool)initField.GetValue(null));
            UnityEngine.InputForUI.EventProvider.ClearDomainState(oldContext);
            Assert.True((bool)enabledField.GetValue(null));
            Assert.True((bool)initField.GetValue(null));
        }

        [Fact]
        public void GraphicsSettingsSubscribeUnsubscribeAndDispatchHonorMulticastAndDuplicateSemantics()
        {
            var settings = new ProbeSrpSettings();
            int aCalls = 0, bCalls = 0;
            Action<ProbeSrpSettings, string> a = (_, p) => { if (p == "prop") aCalls++; };
            Action<ProbeSrpSettings, string> b = (_, p) => { if (p == "prop") bCalls++; };
            try
            {
                // Duplicate + multicast subscribe and partial unsubscribe match Unity's event -= semantics.
                UnityEngine.Rendering.GraphicsSettings.Subscribe(a);
                UnityEngine.Rendering.GraphicsSettings.Subscribe(a + b);
                UnityEngine.Rendering.GraphicsSettings.CallOnIRenderPipelineGraphicsSettingsChange(settings, "prop");
                Assert.Equal(2, aCalls);
                Assert.Equal(1, bCalls);

                UnityEngine.Rendering.GraphicsSettings.Unsubscribe(a);
                UnityEngine.Rendering.GraphicsSettings.CallOnIRenderPipelineGraphicsSettingsChange(settings, "prop");
                Assert.Equal(3, aCalls);
                Assert.Equal(2, bCalls);

                UnityEngine.Rendering.GraphicsSettings.Unsubscribe(a);
                UnityEngine.Rendering.GraphicsSettings.Unsubscribe(b);
                UnityEngine.Rendering.GraphicsSettings.CallOnIRenderPipelineGraphicsSettingsChange(settings, "prop");
                Assert.Equal(3, aCalls);
                Assert.Equal(2, bCalls);
            }
            finally
            {
                UnityEngine.Rendering.GraphicsSettings.Unsubscribe(a);
                UnityEngine.Rendering.GraphicsSettings.Unsubscribe(a);
                UnityEngine.Rendering.GraphicsSettings.Unsubscribe(b);
            }
        }

        sealed class ProbeSrpSettings : UnityEditor.Rendering.RenderingLayersLimitSettings
        {
            protected override int maxRenderingLayersForPipeline => 32;
        }

        [Fact]
        public void UxmlParseTypePrefersActiveDomainOverPinnedStaleCollectibleAndHonorsAssemblyQualifier()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-uxml-reload-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            var prevLogger = Debug.unityLogger.logHandler;
            WeakReference staleContext = null;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);
                Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
                GameDomain.ImageFilter = null;

                RunPinnedUxmlParseTypeScenario(tempDir, out staleContext);
                Assert.NotNull(staleContext);
                Assert.True(CollectibleContexts.WaitForCollection(staleContext));
            }
            finally
            {
                Debug.unityLogger.logHandler = prevLogger;
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                bool currentCollectible = GameDomain.CurrentContext?.IsCollectible == true;
                var currentUnloaded = currentCollectible ? GameDomain.UnloadCurrent() : null;
                if (staleContext != null && staleContext.IsAlive) CollectibleContexts.WaitForCollection(staleContext);
                if (currentUnloaded != null) CollectibleContexts.WaitForCollection(currentUnloaded);
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void RunPinnedUxmlParseTypeScenario(string tempDir, out WeakReference staleContext)
        {
            staleContext = null;
            var asmName = "UxmlShadowProbe_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var dllPath = EmitAssembly(tempDir, asmName, @"
using UnityEngine.UIElements;
namespace UnityEngine.Tests
{
    public sealed class ShadowProbeType {}
}
public sealed class ReloadedUxmlOnlyType {}
[UxmlElement(""Q861PinnedCustomTag"")]
public partial class ReloadedUxmlElement : VisualElement {}");
            var gameAsm = new GameAssembly { Name = asmName, Dll = dllPath, SourcePath = "Assets/UxmlShadow.cs", Editor = false, Sources = new[] { "Assets/UxmlShadow.cs" } };
            GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);
            staleContext = new WeakReference(GameDomain.CurrentContext);
            var pinnedDomain1 = GameDomain.Find(asmName);
            Assert.NotNull(pinnedDomain1);

            // Reload while keeping pinnedDomain1 alive so stale collectible Domain 1 stays in AppDomain.
            EditStartupDomainReload.Reload();
            var domain2Asm = GameDomain.Find(asmName);
            Assert.NotNull(domain2Asm);
            Assert.NotSame(pinnedDomain1, domain2Asm);

            // Unqualified type resolves to active Domain 2 rather than pinned stale collectible Domain 1.
            Assert.Same(domain2Asm.GetType("ReloadedUxmlOnlyType"),
                UnityEngine.UIElements.UxmlUtility.ParseType("ReloadedUxmlOnlyType"));
            // Explicit non-game assembly qualifier resolves to UnityEngine.Tests' ShadowProbeType, not GameDomain's colliding type.
            var hostTypeName = $"{typeof(ShadowProbeType).FullName}, {typeof(ShadowProbeType).Assembly.GetName().Name}";
            Assert.Same(typeof(ShadowProbeType), UnityEngine.UIElements.UxmlUtility.ParseType(hostTypeName));
            // Explicit game assembly qualifier resolves to Domain 2's colliding type.
            Assert.Same(domain2Asm.GetType("UnityEngine.Tests.ShadowProbeType"),
                UnityEngine.UIElements.UxmlUtility.ParseType($"UnityEngine.Tests.ShadowProbeType, {asmName}"));

            // Sibling UXML lookup paths (UxmlTypeIndex.FindCustomName and UxmlBuilder.FindType via VisualTreeAsset)
            // also skip the pinned stale collectible Domain 1 and instantiate Domain 2's type without duplicate-name errors.
            var vta = ScriptableObject.CreateInstance<UnityEngine.UIElements.VisualTreeAsset>();
            vta.name = "Q861PinnedProbe";
            Unbound.UIElements.UxmlImporter.Import("Assets/Q861PinnedProbe.uxml",
                "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\"><Q861PinnedCustomTag /><ReloadedUxmlElement /></ui:UXML>", vta);
            var root = new UnityEngine.UIElements.VisualElement();
            vta.CloneTree(root);
            Assert.Equal(2, root.childCount);
            Assert.Same(domain2Asm.GetType("ReloadedUxmlElement"), root[0].GetType());
            Assert.Same(domain2Asm.GetType("ReloadedUxmlElement"), root[1].GetType());
            Object.DestroyImmediate(vta);

            // Sibling engine GetAssemblies() scanners (TypeResolver.Find, PresetType.ResolveManagedType,
            // Unsupported.GetTypeFromFullName, and AssetDatabaseRuntime.Reachability.Walk) also skip pinned stale collectible Domain 1.
            Assert.Same(domain2Asm.GetType("ReloadedUxmlOnlyType"),
                TypeResolver.Find("ReloadedUxmlOnlyType", "", "NonMatchingAssemblyName"));
            Assert.Same(domain2Asm.GetType("ReloadedUxmlOnlyType"),
                Unsupported.GetTypeFromFullName("ReloadedUxmlOnlyType"));
            var resolveManaged = typeof(UnityEditor.Presets.PresetType)
                .GetMethod("ResolveManagedType", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.Same(domain2Asm.GetType("ReloadedUxmlOnlyType"),
                resolveManaged.Invoke(null, new object[] { "ReloadedUxmlOnlyType" }));
            var reachabilityType = typeof(AssetDatabaseRuntime).GetNestedType("Reachability", BindingFlags.NonPublic);
            var staticsField = reachabilityType.GetField("s_Statics", BindingFlags.Static | BindingFlags.NonPublic);
            var staticsCache = (System.Collections.IDictionary)staticsField.GetValue(null);
            staticsCache.Clear();
            var walkMethod = reachabilityType.GetMethod("Walk", BindingFlags.Static | BindingFlags.NonPublic);
            _ = walkMethod.Invoke(null, null);
            Assert.False(staticsCache.Contains(pinnedDomain1));

            // Missing type hits UxmlUtility.ParseType's TypeLoadException log path and returns defaultType.
            var logCapture = new CapturingLogHandler();
            Debug.unityLogger.logHandler = logCapture;
            Assert.Same(typeof(Object), UnityEngine.UIElements.UxmlUtility.ParseType("Missing.Q861.Type, MissingAsm", typeof(Object)));
            Assert.Contains(logCapture.Exceptions, e => e is TypeLoadException && e.Message.Contains("Missing.Q861.Type"));
            GC.KeepAlive(pinnedDomain1);
        }

        [Fact]
        public void DomainReloadEvictsStageNavigationStagesAndStripsStageAndHierarchyDelegates()
        {
            var prevSubScenes = UnityEditor.SceneManagement.SceneHierarchyHooks.provideSubScenes;
            var snm = UnityEditor.SceneManagement.StageNavigationManager.instance;
            var weakAlc = RunDomainStageReloadScenario();
            try
            {
                for (int i = 0; i < 20 && weakAlc.IsAlive; i++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                }
                Assert.IsType<UnityEditor.SceneManagement.MainStage>(snm.currentStage);
                Assert.Single(snm.stageHistory);
                Assert.Null(UnityEditor.SceneManagement.SceneHierarchyHooks.provideSubScenes);
                Assert.False(weakAlc.IsAlive);
            }
            finally
            {
                UnityEditor.SceneManagement.SceneHierarchyHooks.provideSubScenes = prevSubScenes;
                UnityEditor.SceneManagement.StageUtility.GoToMainStage();
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference RunDomainStageReloadScenario()
        {
            var alc = new System.Runtime.Loader.AssemblyLoadContext("StageReloadTestAlc", isCollectible: true);
            var weak = new WeakReference(alc, trackResurrection: true);
            var source = @"
using System;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
public sealed class DomainReloadTestStage : PreviewSceneStage
{
    public static int DelegateHits;
    public static void Install()
    {
        var st = ScriptableObject.CreateInstance<DomainReloadTestStage>();
        StageUtility.GoToStage(st, true);
        SceneHierarchyHooks.provideSubScenes += Provide;
    }
    static SceneHierarchyHooks.SubSceneInfo[] Provide() { DelegateHits++; return Array.Empty<SceneHierarchyHooks.SubSceneInfo>(); }
}
";
            var bytes = CompileCollectibleAssembly("StageReloadTestAsm", source);
            using var ms = new MemoryStream(bytes);
            var asm = alc.LoadFromStream(ms);
            var t = asm.GetType("DomainReloadTestStage");
            t.GetMethod("Install", BindingFlags.Static | BindingFlags.Public).Invoke(null, null);
            var snm = UnityEditor.SceneManagement.StageNavigationManager.instance;
            Action<UnityEditor.SceneManagement.Stage, UnityEditor.SceneManagement.Stage> stageCb =
                (Action<UnityEditor.SceneManagement.Stage, UnityEditor.SceneManagement.Stage>)Delegate.CreateDelegate(
                    typeof(Action<UnityEditor.SceneManagement.Stage, UnityEditor.SceneManagement.Stage>),
                    Activator.CreateInstance(typeof(DomainStageCallbackHolder<>).MakeGenericType(t)),
                    typeof(DomainStageCallbackHolder<>).MakeGenericType(t).GetMethod("OnChanged"));
            snm.stageChanged += stageCb;

            EditStartupDomainReload.StripAllDomainDelegates(alc);
            UnityEditor.SceneManagement.StageNavigationManager.ClearDomainState(alc);
            ObjectRegistry.UnregisterDomainObjects(alc);
            ScriptMessages.ClearCache();
            alc.Unload();
            return weak;
        }

        [Fact]
        public void DomainReloadClosesOpenPrefabStageHoldingDomainBehaviour()
        {
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            var prevLogger = Debug.unityLogger.logHandler;
            var project = Path.Combine(Path.GetTempPath(), "unbound-prefabstage-reload-" + Guid.NewGuid().ToString("N"));
            var guid = "prefab-reload-domain-guid";
            var closingKey = "unbound.test.prefabstage.closing." + Guid.NewGuid().ToString("N");
            GameObject assetRoot = null;
            try
            {
                Directory.CreateDirectory(Path.Combine(project, "Assets"));
                ProjectInfo.ProjectPath = project;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(project, ProjectInfo.UnboundFolder);
                GameDomain.ImageFilter = null;
                UnityEditor.SessionState.EraseInt(closingKey);
                const string pfPath = "Assets/DomainBehaviour.prefab";
                var file = new LoadedFile { Path = pfPath, Guid = guid };
                using (ObjectRegistry.AsAssets())
                {
                    assetRoot = new GameObject("DomainPrefabRoot") { m_IsPrefabAsset = true, IsPersistentAsset = true };
                    file.MainObject = assetRoot;
                    file.Roots.Add(assetRoot);
                    file.Objects[100] = assetRoot;
                }
                AssetDatabaseRuntime.AddLoaded(file);
                using var listing = UnityEditor.AssetDatabase.ListForTests(
                    "[{\"guid\":\"prefab-reload-domain-guid\",\"path\":\"Assets/DomainBehaviour.prefab\",\"kind\":\"prefab\",\"importer\":\"PrefabImporter\",\"bundle\":\"\",\"variant\":\"\",\"labels\":[]}]");

                var asmName = "PrefabStageReloadTestAsm_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var dllPath = EmitAssembly(project, asmName, $@"
using System;
using UnityEngine;
using UnityEditor;
using UnityEditor.SceneManagement;
public sealed class DomainPrefabMarker : MonoBehaviour {{ }}
public static class DomainClosingListener
{{
    public static void OnClosing(PrefabStage _)
    {{
        SessionState.SetInt(""{closingKey}"", SessionState.GetInt(""{closingKey}"", 0) + 1);
        throw new InvalidOperationException(""domain closing listener should have been stripped before stage teardown"");
    }}
    public static void Subscribe() => PrefabStage.prefabStageClosing += OnClosing;
}}
");
                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/Editor/DomainPrefabMarker.cs",
                    Editor = true,
                    Sources = new[] { "Assets/Editor/DomainPrefabMarker.cs" },
                };
                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);
                OpenPrefabStageWithDomainBehaviour(asmName, pfPath);

                var logCapture = new CapturingLogHandler();
                Debug.unityLogger.logHandler = logCapture;
                bool collected = EditStartupDomainReload.Reload();
                Assert.True(collected);
                Assert.Empty(logCapture.Exceptions);
                Assert.Equal(0, UnityEditor.SessionState.GetInt(closingKey, 0));
                Assert.Null(UnityEditor.SceneManagement.PrefabStageUtility.GetCurrentPrefabStage());
                Assert.IsType<UnityEditor.SceneManagement.MainStage>(UnityEditor.SceneManagement.StageNavigationManager.instance.currentStage);
            }
            finally
            {
                Debug.unityLogger.logHandler = prevLogger;
                UnityEditor.SessionState.EraseInt(closingKey);
                UnityEditor.SceneManagement.StageUtility.GoToMainStage();
                if (assetRoot != null) Object.DestroyImmediate(assetRoot, true);
                AssetDatabaseRuntime.Invalidate(guid);
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(project, true); } catch { }
            }
        }

        [Fact]
        public void DomainReloadCollectsDomainBehaviourWhenMotionTrackingIsSeeded()
        {
            // Regression test: once FrameBuilder seeds incremental motion tracking, any moved/instantiated
            // Transform is queued in FrameBuilder.s_MotionDirtyTransforms until the next EndFrameMotion().
            // ClearDomainState must drop those references so a destroyed PrefabStage holding a collectible-domain
            // MonoBehaviour does not pin the unloading AssemblyLoadContext.
            FrameBuilder.s_MotionRendered = true;
            FrameBuilder.EndFrameMotion();
            FrameBuilder.s_MotionRendered = true;
            try
            {
                DomainReloadClosesOpenPrefabStageHoldingDomainBehaviour();
                Assert.False(FrameBuilder.s_MotionRendered);
            }
            finally
            {
                FrameBuilder.s_MotionRendered = false;
                FrameBuilder.EndFrameMotion();
            }
        }

        [Fact]
        public void DomainReloadCollectsDomainBehaviourAfterCameraRenderAndPendingMotionRenderer()
        {
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            var prevMvMode = UnityEngine.Rendering.GraphicsSettings.GetShaderMode(UnityEngine.Rendering.BuiltinShaderType.MotionVectors);
            var prevMvShader = UnityEngine.Rendering.GraphicsSettings.GetCustomShader(UnityEngine.Rendering.BuiltinShaderType.MotionVectors);
            var project = Path.Combine(Path.GetTempPath(), "unbound-render-reload-" + Guid.NewGuid().ToString("N"));
            Shader mvShader = null;
            try
            {
                Directory.CreateDirectory(Path.Combine(project, "Assets"));
                ProjectInfo.ProjectPath = project;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(project, ProjectInfo.UnboundFolder);
                GameDomain.ImageFilter = null;

                mvShader = ShaderUtil.CreateShaderAsset("Shader \"Tests/ReloadMotionVectors\" { SubShader { Pass { } } }");
                UnityEngine.Rendering.GraphicsSettings.SetCustomShader(UnityEngine.Rendering.BuiltinShaderType.MotionVectors, mvShader);
                UnityEngine.Rendering.GraphicsSettings.SetShaderMode(UnityEngine.Rendering.BuiltinShaderType.MotionVectors, UnityEngine.Rendering.BuiltinShaderMode.UseCustom);

                var asmName = "RenderReloadTestAsm_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var dllPath = EmitAssembly(project, asmName, @"
using UnityEngine;
public sealed class DomainRenderedMarker : MonoBehaviour { }
");
                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/Editor/DomainRenderedMarker.cs",
                    Editor = true,
                    Sources = new[] { "Assets/Editor/DomainRenderedMarker.cs" },
                };
                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);

                FrameBuilder.s_MotionRendered = true;
                FrameBuilder.EndFrameMotion();
                FrameBuilder.s_MotionRendered = true;

                RenderAndDestroyDomainMeshRenderer(asmName, mvShader);

                bool collected = EditStartupDomainReload.Reload();
                Assert.True(collected);
                Assert.False(FrameBuilder.s_MotionRendered);
            }
            finally
            {
                UnityEngine.Rendering.GraphicsSettings.SetShaderMode(UnityEngine.Rendering.BuiltinShaderType.MotionVectors, prevMvMode);
                UnityEngine.Rendering.GraphicsSettings.SetCustomShader(UnityEngine.Rendering.BuiltinShaderType.MotionVectors, prevMvShader);
                if (mvShader != null) Object.DestroyImmediate(mvShader);
                FrameBuilder.s_MotionRendered = false;
                FrameBuilder.EndFrameMotion();
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(project, true); } catch { }
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void RenderAndDestroyDomainMeshRenderer(string asmName, Shader shader)
        {
            var asm = GameDomain.Find(asmName);
            Assert.NotNull(asm);
            var markerType = asm.GetType("DomainRenderedMarker");
            var projMat = new Material(shader);
            var flareAsset = new Flare();
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.AddComponent(markerType);
            var dirLightGo = new GameObject("ReloadRenderDirLight");
            var dirLight = dirLightGo.AddComponent<Light>();
            dirLight.type = LightType.Directional;
            dirLight.shadows = LightShadows.Hard;
            dirLightGo.AddComponent(markerType);
            var pointLightGo = new GameObject("ReloadRenderPointLight");
            pointLightGo.transform.position = new Vector3(0f, 1.5f, 0f);
            var pointLight = pointLightGo.AddComponent<Light>();
            pointLight.type = LightType.Point;
            pointLight.range = 10f;
            pointLight.intensity = 1f;
            pointLightGo.AddComponent(markerType);
            var probeGo = new GameObject("ReloadRenderProbe");
            var probe = probeGo.AddComponent<ReflectionProbe>();
            probe.mode = UnityEngine.Rendering.ReflectionProbeMode.Realtime;
            probe.size = new Vector3(10f, 10f, 10f);
            probeGo.AddComponent(markerType);
            var projGo = new GameObject("ReloadRenderProjector");
            projGo.transform.position = new Vector3(0f, 0f, -3f);
            var proj = projGo.AddComponent<Projector>();
            proj.material = projMat;
            Assert.NotNull(proj.material);
            projGo.AddComponent(markerType);
            var flareGo = new GameObject("ReloadRenderFlare");
            var lensFlare = flareGo.AddComponent<LensFlare>();
            lensFlare.flare = flareAsset;
            flareGo.AddComponent(markerType);
            var camGo = new GameObject("ReloadRenderCam");
            camGo.transform.position = new Vector3(0f, 0f, -5f);
            camGo.AddComponent(markerType);
            var cam = camGo.AddComponent<Camera>();
            camGo.AddComponent<FlareLayer>();
            cam.depthTextureMode = DepthTextureMode.MotionVectors;
            try
            {
                cam.Render();
                Assert.True(ForwardLights.Any);

                Graphics.DrawMesh(cube.GetComponent<MeshFilter>().sharedMesh, Matrix4x4.identity, projMat, 0, cam);
                Assert.NotEmpty(Immediate.Queued);

                using (UnityEngine.Rendering.ScriptableRenderContext.EnterRender(new List<Camera> { cam }, out var srpCtx))
                {
                    srpCtx.SetupCameraProperties(cam);
                    Assert.True(cam.TryGetCullingParameters(out var cullParams));
                    srpCtx.Cull(ref cullParams);
                    var attachments = new Unity.Collections.NativeArray<UnityEngine.Rendering.AttachmentDescriptor>(1, Unity.Collections.Allocator.Temp);
                    var colors = new Unity.Collections.NativeArray<int>(1, Unity.Collections.Allocator.Temp);
                    try
                    {
                        attachments[0] = new UnityEngine.Rendering.AttachmentDescriptor(UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_UNorm);
                        colors[0] = 0;
                        srpCtx.BeginRenderPass(4, 4, 1, attachments, -1);
                        srpCtx.BeginSubPass(colors);
                        srpCtx.EndSubPass();
                        srpCtx.EndRenderPass();
                        // Leave a second pass open to also exercise Culling.ClearDomainState() -> RenderPasses.End().
                        srpCtx.BeginRenderPass(4, 4, 1, attachments, -1);
                        srpCtx.BeginSubPass(colors);
                    }
                    finally
                    {
                        attachments.Dispose();
                        colors.Dispose();
                    }
                    srpCtx.Submit();
                }

                using (var cb = new UnityEngine.Rendering.CommandBuffer())
                {
                    cb.SetupCameraProperties(cam);
                    Graphics.ExecuteCommandBuffer(cb);
                }
            }
            finally
            {
                Object.DestroyImmediate(cube);
                Object.DestroyImmediate(dirLightGo);
                Object.DestroyImmediate(pointLightGo);
                Object.DestroyImmediate(probeGo);
                Object.DestroyImmediate(projGo);
                Object.DestroyImmediate(flareGo);
                Object.DestroyImmediate(camGo);
                Object.DestroyImmediate(projMat);
                Object.DestroyImmediate(flareAsset);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void OpenPrefabStageWithDomainBehaviour(string asmName, string pfPath)
        {
            var asm = GameDomain.Find(asmName);
            Assert.NotNull(asm);
            var markerType = asm.GetType("DomainPrefabMarker");
            var listenerType = asm.GetType("DomainClosingListener");
            var stage = UnityEditor.SceneManagement.PrefabStageUtility.OpenPrefab(pfPath);
            Assert.NotNull(stage);
            stage.prefabContentsRoot.AddComponent(markerType);
            listenerType.GetMethod("Subscribe").Invoke(null, null);
        }

        [Fact]
        public void DomainReloadReleasesUnfreedDomainGCHandlesAndAllowsFinalizerFree()
        {
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            var project = Path.Combine(Path.GetTempPath(), "unbound-gchandle-reload-" + Guid.NewGuid().ToString("N"));
            const string finalizerKey = "q863.gchandle.finalized";
            try
            {
                Directory.CreateDirectory(Path.Combine(project, "Assets"));
                ProjectInfo.ProjectPath = project;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(project, ProjectInfo.UnboundFolder);
                SessionState.EraseInt(finalizerKey);
                GameDomain.ImageFilter = (image, pdb) => (Unbound.Host.FrameworkShims.Redirect(image), pdb);

                var asmName = "GCHandleReloadAsm_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var dllPath = EmitAssembly(project, asmName, """
using System;
using System.Runtime.InteropServices;
using UnityEditor;

public sealed class DomainGCHandleLeak
{
    delegate void Callback();
    static void OnCallback() { }

    sealed class FinalizableHolder
    {
        GCHandle m_Self;
        public FinalizableHolder() { m_Self = GCHandle.Alloc(this); }
        ~FinalizableHolder()
        {
            if (m_Self.IsAllocated) m_Self.Free();
            SessionState.SetInt("q863.gchandle.finalized", 1);
        }
    }

    public static void Seed()
    {
        // Unfreed delegate handle (same pattern as BurstCompiler's static constructor).
        GCHandle.Alloc((Callback)OnCallback);
        // Unfreed pinned handle.
        GCHandle.Alloc(new byte[16], GCHandleType.Pinned);
        // Immediately freed handle (must untrack cleanly).
        var temp = GCHandle.Alloc((Callback)OnCallback);
        temp.Free();
        // UnsafeUtility pinned handles: one released immediately, two left unfreed across reload.
        unsafe
        {
            Unity.Collections.LowLevel.Unsafe.UnsafeUtility.PinGCObjectAndGetAddress(new DomainGCHandleLeak(), out ulong releasedObj);
            Unity.Collections.LowLevel.Unsafe.UnsafeUtility.ReleaseGCObject(releasedObj);
            Unity.Collections.LowLevel.Unsafe.UnsafeUtility.PinGCObjectAndGetAddress(new DomainGCHandleLeak(), out _);
            Unity.Collections.LowLevel.Unsafe.UnsafeUtility.PinGCArrayAndGetDataAddress(new byte[8], out _);
        }
        // Self-rooted object whose finalizer calls GCHandle.Free during WaitForPendingFinalizers.
        _ = new FinalizableHolder();
    }
}
""");
                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/Editor/DomainGCHandleLeak.cs",
                    Editor = true,
                    Sources = new[] { "Assets/Editor/DomainGCHandleLeak.cs" },
                };
                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);
                SeedDomainGCHandles(asmName);
                Assert.True(Unbound.MonoGCHandle.TrackedCount >= 5);

                bool collected = EditStartupDomainReload.Reload();
                Assert.True(collected);
                Assert.Equal(0, Unbound.MonoGCHandle.TrackedCount);
                Assert.Equal(1, SessionState.GetInt(finalizerKey, 0));
            }
            finally
            {
                SessionState.EraseInt(finalizerKey);
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(project, true); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SeedDomainGCHandles(string asmName)
        {
            var asm = GameDomain.Find(asmName);
            Assert.NotNull(asm);
            asm.GetType("DomainGCHandleLeak").GetMethod("Seed").Invoke(null, null);
        }

        [Fact]
        public void DomainReloadEvictsSceneDetachedResurrectingComponentsAndDestroyedLifecycleBehaviours()
        {
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            var project = Path.Combine(Path.GetTempPath(), "unbound-scene-evict-" + Guid.NewGuid().ToString("N"));
            GameObject sceneGo = null;
            GameObject ddolGo = null;
            try
            {
                Directory.CreateDirectory(Path.Combine(project, "Assets"));
                ProjectInfo.ProjectPath = project;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(project, ProjectInfo.UnboundFolder);
                GameDomain.ImageFilter = null;

                var asmName = "SceneEvictAsm_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var dllPath = EmitAssembly(project, asmName, """
using UnityEngine;

public sealed class DomainLifecycleBehaviour : MonoBehaviour
{
    void Start() { }
    void Update() { }
    void LateUpdate() { }
    void FixedUpdate() { }
    void OnGUI() { }
    void OnRenderObject() { }
}

public sealed class ResurrectingUpdater : MonoBehaviour
{
    static bool s_Resurrected;
    void Update() { }
    void OnDestroy()
    {
        if (s_Resurrected) return;
        s_Resurrected = true;
        var go = new GameObject("ResurrectedHelper") { hideFlags = HideFlags.HideAndDontSave };
        go.AddComponent<ResurrectingUpdater>();
    }
}

public sealed class RequiredBaseBehaviour : MonoBehaviour { }

[RequireComponent(typeof(RequiredBaseBehaviour))]
public sealed class RequiringDependentBehaviour : MonoBehaviour { }
""");
                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/Editor/SceneEvict.cs",
                    Editor = true,
                    Sources = new[] { "Assets/Editor/SceneEvict.cs" },
                };
                var prevLog = Debug.unityLogger.logHandler;
                var errorCapture = new CapturingErrorLogHandler();
                Debug.unityLogger.logHandler = errorCapture;
                try
                {
                    GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);
                    SeedSceneAndLifecycleBehaviours(asmName, out sceneGo, out ddolGo);

                    bool collected = EditStartupDomainReload.Reload();
                    Assert.True(collected);
                    // Both Pass 1 (InitialResurrector) and Pass 2 (ResurrectedHelper) empty helper GOs cleaned up.
                    Assert.Null(GameObject.Find("InitialResurrector"));
                    Assert.Null(GameObject.Find("ResurrectedHelper"));
                    // [RequireComponent] eviction must not log "Can't remove ... depends on it".
                    Assert.Empty(errorCapture.Errors);
                }
                finally
                {
                    Debug.unityLogger.logHandler = prevLog;
                }
            }
            finally
            {
                if (sceneGo != null) Object.DestroyImmediate(sceneGo);
                if (ddolGo != null) Object.DestroyImmediate(ddolGo);
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(project, true); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SeedSceneAndLifecycleBehaviours(string asmName, out GameObject sceneGo, out GameObject ddolGo)
        {
            var asm = GameDomain.Find(asmName);
            Assert.NotNull(asm);
            var lifeType = asm.GetType("DomainLifecycleBehaviour");
            var resType = asm.GetType("ResurrectingUpdater");
            var reqBaseType = asm.GetType("RequiredBaseBehaviour");
            var reqDepType = asm.GetType("RequiringDependentBehaviour");

            sceneGo = new GameObject("ReloadSceneHost");
            var liveComp = sceneGo.AddComponent(lifeType);
            var deadComp = sceneGo.AddComponent(lifeType);
            // Leave deadComp destroyed before reload to exercise `is not null` eviction in Lifecycle.
            Object.DestroyImmediate(deadComp);
            // Put [RequireComponent] base before dependent so Pass 1 would log an error if unordered.
            var reqBase = sceneGo.AddComponent(reqBaseType);
            var reqDep = sceneGo.AddComponent(reqDepType);
            // Record a domain component in SceneData.FileIds & StrippedIds to verify map eviction.
            var sceneData = SceneRegistry.Get(sceneGo.m_Scene);
            Assert.NotNull(sceneData);
            sceneData.FileIds[liveComp] = 11400001L;
            sceneData.StrippedIds[reqBase] = 11400002L;
            // Enqueue a deferred Destroy on a domain component without flushing the frame.
            var deferredComp = sceneGo.AddComponent(lifeType);
            Object.Destroy(deferredComp);
            var delayedComp = sceneGo.AddComponent(lifeType);
            Object.Destroy(delayedComp, 60f);

            ddolGo = new GameObject("ReloadDdolHost");
            Object.DontDestroyOnLoad(ddolGo);
            ddolGo.AddComponent(lifeType);

            var detachedGo = new GameObject("InitialResurrector") { hideFlags = HideFlags.HideAndDontSave };
            detachedGo.AddComponent(resType);
            Assert.NotNull(liveComp);
            Assert.NotNull(reqDep);
        }

        [Fact]
        public void DomainReloadClearsEditorHooksPropertyBagsConvertersUxmlJobsAndEventManagers()
        {
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            var project = Path.Combine(Path.GetTempPath(), "unbound-caches-reload-" + Guid.NewGuid().ToString("N"));
            const string hostGroupId = "q863.host.kept.group";
            const string hostEmptyGroupId = "q863.host.empty.kept.group";
            const string domainGroupId = "q863.domain.removed.group";
            const string domainEmptyGroupId = "q863.domain.empty.removed.group";
            const string fakePluginPath = "Assets/Plugins/Q863Fake.dll";
            const string canvasCallbackKey = "q863.prefab.canvas.hierarchy.calls";
            PluginImporter fakeImporter = null;
            int hostPluginCalls = 0;
            PluginImporter.IncludeInBuildDelegate hostPluginDelegate = _ => { hostPluginCalls++; return true; };
            var hostGroup = new UnityEngine.UIElements.ConverterGroup(hostGroupId);
            hostGroup.AddConverter((ref int v) => v + 100);
            var hostEmptyGroup = new UnityEngine.UIElements.ConverterGroup(hostEmptyGroupId);
            try
            {
                Directory.CreateDirectory(Path.Combine(project, "Assets"));
                ProjectInfo.ProjectPath = project;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(project, ProjectInfo.UnboundFolder);
                SessionState.EraseInt(canvasCallbackKey);
                GameDomain.ImageFilter = null;

                UnityEngine.UIElements.ConverterGroups.RegisterConverterGroup(hostGroup);
                UnityEngine.UIElements.ConverterGroups.RegisterConverterGroup(hostEmptyGroup);
                fakeImporter = new PluginImporter();
                fakeImporter.SetIncludeInBuildDelegate(hostPluginDelegate);
                var byPath = (Dictionary<string, AssetImporter>)typeof(AssetImporter)
                    .GetField("s_ByPath", BindingFlags.Static | BindingFlags.NonPublic)
                    .GetValue(null);
                byPath[fakePluginPath] = fakeImporter;

                var asmName = "CachesReloadAsm_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var dllPath = EmitAssembly(project, asmName, """
using System;
using Unity.Burst;
using Unity.Burst.LowLevel;
using Unity.Collections;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;
using Unity.Properties;
using Unity.Properties.Internal;
using Unity.CodeEditor;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.UI;
using UnityEditor.Remote;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.UIElements;

public struct DomainReloadJob : IJob
{
    public NativeArray<int> Output;
    public int Seed;
    public void Execute() => Output[0] = Seed * 2 + 5;
}

public sealed class DomainCodeEditor : IExternalCodeEditor
{
    public bool TryGetInstallationForPath(string p, out CodeEditor.Installation i) { i = default; return false; }
    public void OnGUI() { }
    public void SyncIfNeeded(string[] a, string[] d, string[] m, string[] mf, string[] imp) { }
    public void SyncAll() { }
    public void Initialize(string p) { }
    public bool OpenProject(string f = "", int l = -1, int c = -1) => false;
    public CodeEditor.Installation[] Installations => Array.Empty<CodeEditor.Installation>();
}

public sealed class DomainPmExt : IPackageManagerExtension
{
    public void OnPackageSelectionChange(UnityEditor.PackageManager.PackageInfo info) { }
    public void OnPackageAddedOrUpdated(UnityEditor.PackageManager.PackageInfo info) { }
    public void OnPackageRemoved(UnityEditor.PackageManager.PackageInfo info) { }
}

public sealed class DomainVisualElement : VisualElement { }
public sealed class DomainLodMarker : MonoBehaviour
{
    void OnCanvasHierarchyChanged()
    {
        SessionState.SetInt("q863.prefab.canvas.hierarchy.calls", SessionState.GetInt("q863.prefab.canvas.hierarchy.calls", 0) + 1);
    }
}
public struct DomainPropContainer { public int V; }
public sealed class DomainPropBagForHost : ContainerPropertyBag<RangeInt> { }
public sealed class DomainVersionPropertyBag : ContainerPropertyBag<Version> { }

public static class DomainCacheSeeder
{
    static void OnCloudState() { }
    static void OnDomainUnload(object s, EventArgs e) { }
    static System.Reflection.Assembly OnAssemblyResolve(object s, ResolveEventArgs e) => null;
    static void OnUnhandled(object s, UnhandledExceptionEventArgs e) { }
    public static bool OnRemote(IntPtr p) => false;
    static bool OnPlugin(string p) => false;

    public static void Seed(PluginImporter importer, string domainGroupId, string domainEmptyGroupId, ConverterGroup hostEmptyGroup)
    {
        CodeEditor.Register(new DomainCodeEditor());
        PackageManagerExtensions.RegisterExtension(new DomainPmExt());
        CloudProjectSettingsEventManager.instance.projectStateChanged += OnCloudState;
        AppDomain.CurrentDomain.DomainUnload += OnDomainUnload;
        AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandled;

        var prev = (PluginImporter.IncludeInBuildDelegate)typeof(PluginImporter)
            .GetField("m_IncludeInBuildDelegate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .GetValue(importer);
        importer.SetIncludeInBuildDelegate((PluginImporter.IncludeInBuildDelegate)Delegate.Combine(prev, (PluginImporter.IncludeInBuildDelegate)OnPlugin));

        PropertyBag.Register(new DomainPropBagForHost());
        PropertyBag.Register(new DomainVersionPropertyBag());
        PropertyBag.GetPropertyBag<DomainPropContainer>();
        TypeConversion.Register((ref DomainPropContainer c) => c.V);
        TypeUtility.SetExplicitInstantiationMethod(() => new RangeInt(1, 2));
        TypeUtility.SetExplicitInstantiationMethod(() => "domain-override");
        ConverterGroups.RegisterGlobalConverter((ref DomainPropContainer c) => c.V.ToString());
        var g = new ConverterGroup(domainGroupId);
        g.AddConverter((ref DomainPropContainer c) => c.V);
        ConverterGroups.RegisterConverterGroup(g);
        ConverterGroups.RegisterConverterGroup(new ConverterGroup(domainEmptyGroupId));
        hostEmptyGroup.AddConverter((ref DomainPropContainer c) => c.V);

        UxmlDescriptionCache.RegisterType(typeof(DomainVisualElement), Array.Empty<UxmlAttributeNames>());

        RunJob(10);
    }

    public static int RunJob(int seed)
    {
        var arr = new NativeArray<int>(1, Allocator.TempJob);
        try
        {
            new DomainReloadJob { Output = arr, Seed = seed }.Schedule().Complete();
            return arr[0];
        }
        finally
        {
            arr.Dispose();
        }
    }
}
""");
                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/Editor/DomainCacheSeeder.cs",
                    Editor = true,
                    Sources = new[] { "Assets/Editor/DomainCacheSeeder.cs" },
                };
                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);
                const string lodPrefabGuid = "99999999999999999999999999999991";
                SeedDomainCaches(asmName, fakeImporter, domainGroupId, domainEmptyGroupId, hostEmptyGroup, lodPrefabGuid);

                bool collected = EditStartupDomainReload.Reload();
                Assert.True(collected);

                // Evicting a UI prefab asset holding Canvas + domain MonoBehaviour must not invoke OnCanvasHierarchyChanged.
                Assert.Equal(0, SessionState.GetInt(canvasCallbackKey, 0));

                // Built-in TypeUtility string constructor and System.Version property bag must be restored after domain overrides are evicted.
                Assert.True(Unity.Properties.TypeUtility.CanBeInstantiated<string>());
                Assert.Equal(string.Empty, Unity.Properties.TypeUtility.Instantiate<string>());
                var versionBag = Unity.Properties.PropertyBag.GetPropertyBag<Version>();
                Assert.NotNull(versionBag);
                Assert.Equal(typeof(Unity.Properties.Internal.SystemVersionPropertyBag), versionBag.GetType());

                // Host converter groups (including empty ones temporarily given a domain converter)
                // survive while domain groups (empty or non-empty) are removed.
                Assert.True(UnityEngine.UIElements.ConverterGroups.TryGetConverterGroup(hostGroupId, out var keptGroup));
                int v = 5;
                Assert.True(keptGroup.TryConvert(ref v, out int converted));
                Assert.Equal(105, converted);
                Assert.True(UnityEngine.UIElements.ConverterGroups.TryGetConverterGroup(hostEmptyGroupId, out _));
                Assert.False(UnityEngine.UIElements.ConverterGroups.TryGetConverterGroup(domainGroupId, out _));
                Assert.False(UnityEngine.UIElements.ConverterGroups.TryGetConverterGroup(domainEmptyGroupId, out _));

                // Host PluginImporter delegate survived while domain delegate was stripped.
                var keptPluginDel = (PluginImporter.IncludeInBuildDelegate)typeof(PluginImporter)
                    .GetField("m_IncludeInBuildDelegate", BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(fakeImporter);
                Assert.NotNull(keptPluginDel);
                Assert.Single(keptPluginDel.GetInvocationList());
                keptPluginDel("x");
                Assert.Equal(1, hostPluginCalls);

                // Domain 2 cleanly re-initializes SharedStatic JobReflectionData and runs the same IJob.
                var domain2Asm = GameDomain.Find(asmName);
                Assert.NotNull(domain2Asm);
                int result = (int)domain2Asm.GetType("DomainCacheSeeder").GetMethod("RunJob").Invoke(null, new object[] { 20 });
                Assert.Equal(45, result);
            }
            finally
            {
                AssetImporter.Evict(fakePluginPath);
                if (fakeImporter != null) Object.DestroyImmediate(fakeImporter);
                var groupsField = (Dictionary<string, UnityEngine.UIElements.ConverterGroup>)typeof(UnityEngine.UIElements.ConverterGroups)
                    .GetField("s_Groups", BindingFlags.Static | BindingFlags.NonPublic)
                    .GetValue(null);
                groupsField?.Remove(hostGroupId);
                groupsField?.Remove(hostEmptyGroupId);
                groupsField?.Remove(domainGroupId);
                groupsField?.Remove(domainEmptyGroupId);
                SessionState.EraseInt(canvasCallbackKey);
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(project, true); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SeedDomainCaches(
            string asmName,
            PluginImporter importer,
            string domainGroupId,
            string domainEmptyGroupId,
            UnityEngine.UIElements.ConverterGroup hostEmptyGroup,
            string lodPrefabGuid)
        {
            var asm = GameDomain.Find(asmName);
            Assert.NotNull(asm);
            var seeder = asm.GetType("DomainCacheSeeder");
            seeder.GetMethod("Seed").Invoke(null, new object[] { importer, domainGroupId, domainEmptyGroupId, hostEmptyGroup });

            // Seed internal GenericRemote and BCL TypeDescriptor caches with domain references.
            var remoteHandler = (Func<IntPtr, bool>)Delegate.CreateDelegate(typeof(Func<IntPtr, bool>), seeder.GetMethod("OnRemote"));
            UnityEditor.Remote.GenericRemote.AddMessageHandler(remoteHandler);
            var veType = asm.GetType("DomainVisualElement");
            _ = ((UnityEngine.UIElements.VisualElement)Activator.CreateInstance(veType)).typeName;
            _ = System.ComponentModel.TypeDescriptor.GetAttributes(veType);
            _ = System.ComponentModel.TypeDescriptor.GetProperties(veType);

            // Persistent asset LoadedFile holding an engine LODGroup (registered in LODGroup.s_Live
            // on attach), a Canvas (whose OnEngineDestroy would send OnCanvasHierarchyChanged if
            // m_GameObject.m_Destroyed were false), and a domain MonoBehaviour.
            var prefabGo = new GameObject("LodPrefabRoot") { IsPersistentAsset = true };
            var lod = prefabGo.AddComponent<LODGroup>();
            var canvas = prefabGo.AddComponent<Canvas>();
            Assert.NotNull(canvas);
            var mb = prefabGo.AddComponent(asm.GetType("DomainLodMarker"));
            UnityEditorInternal.InternalEditorUtility.SetIsInspectorExpanded(mb, true);
            Assert.Contains(lod, LODGroup.s_Live);
            var lf = new LoadedFile { Guid = lodPrefabGuid, Path = "Assets/LodPrefab.prefab", MainObject = prefabGo };
            lf.Objects[100000] = prefabGo;
            lf.Objects[400000] = prefabGo.transform;
            lf.Objects[20500000] = lod;
            lf.Objects[22300000] = canvas;
            lf.Objects[11400000] = mb;
            AssetDatabaseRuntime.AddLoaded(lf);
        }

        [Fact]
        public void DeserializingRenderersAndScriptedImporterOutputsStayClean()
        {
            var go = new GameObject("DeserializingRendererHost");
            var controlGo = new GameObject("ControlRendererHost");
            var importedSo = ScriptableObject.CreateInstance<ScriptableObject>();
            var importedGo = new GameObject("ImportedHierarchy");
            try
            {
                EditorUtility.ClearDirty(go);
                EditorUtility.ClearDirty(controlGo);

                // Deserializing SpriteRenderer & ParticleSystemRenderer (whose constructors touch
                // receiveShadows) must stay clean.
                var sr = (SpriteRenderer)ComponentFactory.Create(typeof(SpriteRenderer), go, deserializing: true);
                var psr = (ParticleSystemRenderer)ComponentFactory.Create(typeof(ParticleSystemRenderer), go, deserializing: true);
                Assert.False(EditorUtility.IsDirty(go));
                Assert.False(EditorUtility.IsDirty(sr));
                Assert.False(EditorUtility.IsDirty(psr));

                // Control: mutating receiveShadows outside deserialization marks the component dirty.
                var controlSr = controlGo.AddComponent<SpriteRenderer>();
                EditorUtility.ClearDirty(controlSr);
                controlSr.receiveShadows = !controlSr.receiveShadows;
                Assert.True(EditorUtility.IsDirty(controlSr));

                // ScriptedImports.MarkImported clears dirtiness left by OnImportAsset / OnEnable.
                EditorUtility.SetDirty(importedSo);
                Assert.True(EditorUtility.IsDirty(importedSo));
                ScriptedImports.MarkImported(importedSo);
                Assert.False(EditorUtility.IsDirty(importedSo));

                var importedSr = importedGo.AddComponent<SpriteRenderer>();
                EditorUtility.SetDirty(importedGo);
                EditorUtility.SetDirty(importedSr);
                Assert.True(EditorUtility.IsDirty(importedGo));
                Assert.True(EditorUtility.IsDirty(importedSr));
                ScriptedImports.MarkImported(importedGo);
                Assert.False(EditorUtility.IsDirty(importedGo));
                Assert.False(EditorUtility.IsDirty(importedSr));
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(controlGo);
                Object.DestroyImmediate(importedSo);
                Object.DestroyImmediate(importedGo);
            }
        }

        [Fact]
        public void DomainReloadPartiallyEvictsEditorMetadataSubAssetWhileKeepingShaderAndCollectingContext()
        {
            const string guid = "f1a50000000000000000000000009911";
            const string shaderName = "Tests/ShaderGraphEvictedAcrossReload";
            var shader = Shader.Create(shaderName, 2450);
            Shader.Register(shader);
            var weakAlc = AttachDomainMetadataSubAssetAndReload(guid, shader, domainMainObject: false);
            try
            {
                for (int i = 0; i < 20 && weakAlc.IsAlive; i++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                }
                Assert.False(weakAlc.IsAlive);
                // Pure-engine Shader main object stays live and registered while the domain metadata
                // sub-asset is surgically evicted so Materials/Prefabs referencing the shader are
                // not transitively evicted across domain reload.
                Assert.True((bool)shader);
                Assert.Same(shader, Shader.Find(shaderName));
                var loaded = AssetDatabaseRuntime.LoadedOrNull(guid);
                Assert.NotNull(loaded);
                Assert.Same(shader, loaded.MainObject);
                Assert.DoesNotContain(11400001L, loaded.Objects.Keys);
                Assert.NotNull(loaded.DomainEvictedSubAssets);
                Assert.Contains(11400001L, loaded.DomainEvictedSubAssets);
            }
            finally
            {
                Shader.Unregister(shader);
                AssetDatabaseRuntime.EvictForDomainReload(guid);
                if (shader) Object.DestroyImmediate(shader);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference AttachDomainMetadataSubAssetAndReload(string guid, Shader shader, bool domainMainObject)
        {
            var alc = new System.Runtime.Loader.AssemblyLoadContext("ShaderGraphMetaReloadAlc", isCollectible: true);
            var weak = new WeakReference(alc, trackResurrection: true);
            const string source = @"
using UnityEngine;
public sealed class FakeShaderGraphMetadata : ScriptableObject
{
    public string shaderName = ""Tests/ShaderGraphEvictedAcrossReload"";
}
";
            var bytes = CompileCollectibleAssembly("ShaderGraphMetaReloadAsm", source);
            using var ms = new MemoryStream(bytes);
            var asm = alc.LoadFromStream(ms);
            var metaType = asm.GetType("FakeShaderGraphMetadata");
            var meta = ScriptableObject.CreateInstance(metaType);

            var file = new LoadedFile
            {
                Guid = guid,
                Path = "Assets/Fake.shadergraph",
                MainObject = domainMainObject ? (Object)meta : shader,
                SourceObjects = new HashSet<Object> { shader, meta },
            };
            file.Objects[4800000] = shader;
            file.Objects[11400001] = meta;
            AssetDatabaseRuntime.AddLoaded(file);

            var captureAndEvict = typeof(EditStartupDomainReload).GetMethod(
                "CaptureAndEvictDomainAssets", BindingFlags.Static | BindingFlags.NonPublic);
            captureAndEvict.Invoke(null, new object[] { alc });
            EditStartupDomainReload.ClearDomainState(alc);
            alc.Unload();
            return weak;
        }

        [Fact]
        public void EvictForDomainReloadUnregistersEvictedShaderAndAllowsReplacement()
        {
            const string guid = "f1a50000000000000000000000009912";
            const string shaderName = "Tests/ShaderEvictedOnDomainReload";
            var first = Shader.Create(shaderName, 2450);
            Shader.Register(first);
            Shader replacement = null;
            try
            {
                var file = new LoadedFile { Guid = guid, Path = "Assets/Evicted.shadergraph", MainObject = first };
                file.Objects[4800000] = first;
                AssetDatabaseRuntime.AddLoaded(file);
                Assert.Same(first, Shader.Find(shaderName));

                AssetDatabaseRuntime.EvictForDomainReload(guid);

                Assert.False((bool)first);
                Assert.Null(Shader.Find(shaderName));

                replacement = Shader.Create(shaderName, 2450);
                Shader.Register(replacement);
                Assert.Same(replacement, Shader.Find(shaderName));
            }
            finally
            {
                if (replacement is not null)
                {
                    Shader.Unregister(replacement);
                    Object.DestroyImmediate(replacement);
                }
                Shader.Unregister(first);
                AssetDatabaseRuntime.EvictForDomainReload(guid);
                if (first) Object.DestroyImmediate(first);
            }
        }

        [Fact]
        public void DomainReloadEvictsRetainedAssetsTransitivelyReferencingEvictedShader()
        {
            const string shaderGuid = "f1a50000000000000000000000009921";
            const string matGuid = "f1a50000000000000000000000009922";
            const string prefabGuid = "f1a50000000000000000000000009923";
            const string inlineMatPrefabGuid = "f1a50000000000000000000000009926";
            const string unrelatedShaderGuid = "f1a50000000000000000000000009924";
            const string unrelatedMatGuid = "f1a50000000000000000000000009925";
            const string shaderName = "Tests/ShaderGraphDependentEviction";
            const string unrelatedShaderName = "Tests/UnrelatedPureEngineShader";

            var shader = Shader.Create(shaderName, 2450);
            shader.IsPersistentAsset = true;
            Shader.Register(shader);
            var mat = new Material(shader) { name = "DependentMat", IsPersistentAsset = true };
            var prefabGo = new GameObject("DependentPrefab") { IsPersistentAsset = true };
            var mr = prefabGo.AddComponent<MeshRenderer>();
            mr.IsPersistentAsset = true;
            mr.sharedMaterials = new[] { mat };

            // A loaded prefab holding an unpersisted (runtime-created) Material that references the
            // evicted shader must also be evicted across domain reload.
            var inlineMat = new Material(shader) { name = "UnpersistedInlineMat", IsPersistentAsset = false };
            var inlinePrefabGo = new GameObject("InlineMatPrefab") { IsPersistentAsset = true };
            var inlineMr = inlinePrefabGo.AddComponent<MeshRenderer>();
            inlineMr.IsPersistentAsset = true;
            inlineMr.sharedMaterials = new[] { inlineMat };

            var unrelatedShader = Shader.Create(unrelatedShaderName, 2000);
            unrelatedShader.IsPersistentAsset = true;
            Shader.Register(unrelatedShader);
            var unrelatedMat = new Material(unrelatedShader) { name = "UnrelatedMat", IsPersistentAsset = true };

            try
            {
                var matFile = new LoadedFile { Guid = matGuid, Path = "Assets/DependentMat.mat", MainObject = mat };
                matFile.Objects[2100000] = mat;
                AssetDatabaseRuntime.AddLoaded(matFile);

                var prefabFile = new LoadedFile { Guid = prefabGuid, Path = "Assets/DependentPrefab.prefab", MainObject = prefabGo };
                prefabFile.Objects[100000] = prefabGo;
                prefabFile.Objects[400000] = prefabGo.transform;
                prefabFile.Objects[2300000] = mr;
                AssetDatabaseRuntime.AddLoaded(prefabFile);

                var inlinePrefabFile = new LoadedFile { Guid = inlineMatPrefabGuid, Path = "Assets/InlineMatPrefab.prefab", MainObject = inlinePrefabGo };
                inlinePrefabFile.Objects[100000] = inlinePrefabGo;
                inlinePrefabFile.Objects[400000] = inlinePrefabGo.transform;
                inlinePrefabFile.Objects[2300000] = inlineMr;
                AssetDatabaseRuntime.AddLoaded(inlinePrefabFile);

                var unrelatedShaderFile = new LoadedFile { Guid = unrelatedShaderGuid, Path = "Assets/Unrelated.shader", MainObject = unrelatedShader };
                unrelatedShaderFile.Objects[4800000] = unrelatedShader;
                AssetDatabaseRuntime.AddLoaded(unrelatedShaderFile);

                var unrelatedMatFile = new LoadedFile { Guid = unrelatedMatGuid, Path = "Assets/UnrelatedMat.mat", MainObject = unrelatedMat };
                unrelatedMatFile.Objects[2100000] = unrelatedMat;
                AssetDatabaseRuntime.AddLoaded(unrelatedMatFile);

                var weak = AttachDomainMetadataSubAssetAndReload(shaderGuid, shader, domainMainObject: true);
                for (int i = 0; i < 10 && weak.IsAlive; i++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                }

                Assert.False(weak.IsAlive);
                Assert.Null(AssetDatabaseRuntime.LoadedOrNull(shaderGuid));
                Assert.Null(AssetDatabaseRuntime.LoadedOrNull(matGuid));
                Assert.Null(AssetDatabaseRuntime.LoadedOrNull(prefabGuid));
                Assert.Null(AssetDatabaseRuntime.LoadedOrNull(inlineMatPrefabGuid));
                Assert.False((bool)shader);
                Assert.False((bool)mat);
                Assert.False((bool)prefabGo);
                Assert.False((bool)inlinePrefabGo);
                Assert.Null(Shader.Find(shaderName));

                // Pure-engine assets that do not depend on evicted objects remain cached and alive.
                Assert.NotNull(AssetDatabaseRuntime.LoadedOrNull(unrelatedShaderGuid));
                Assert.NotNull(AssetDatabaseRuntime.LoadedOrNull(unrelatedMatGuid));
                Assert.True((bool)unrelatedShader);
                Assert.True((bool)unrelatedMat);
                Assert.Same(unrelatedShader, unrelatedMat.shader);
            }
            finally
            {
                Shader.Unregister(shader);
                Shader.Unregister(unrelatedShader);
                AssetDatabaseRuntime.EvictForDomainReload(inlineMatPrefabGuid);
                AssetDatabaseRuntime.EvictForDomainReload(prefabGuid);
                AssetDatabaseRuntime.EvictForDomainReload(matGuid);
                AssetDatabaseRuntime.EvictForDomainReload(shaderGuid);
                AssetDatabaseRuntime.EvictForDomainReload(unrelatedMatGuid);
                AssetDatabaseRuntime.EvictForDomainReload(unrelatedShaderGuid);
                if (inlinePrefabGo) Object.DestroyImmediate(inlinePrefabGo);
                if (inlineMat) Object.DestroyImmediate(inlineMat);
                if (prefabGo) Object.DestroyImmediate(prefabGo);
                if (mat) Object.DestroyImmediate(mat);
                if (shader) Object.DestroyImmediate(shader);
                if (unrelatedMat) Object.DestroyImmediate(unrelatedMat);
                if (unrelatedShader) Object.DestroyImmediate(unrelatedShader);
            }
        }

        sealed class ControlGizmoAndAudioBehaviour : MonoBehaviour
        {
            void OnDrawGizmos() { }
            void OnAudioFilterRead(float[] data, int channels) { }
        }

        [Fact]
        public void DomainReloadEvictsAnimationClipWithDomainCurveBindingAndCollectsContext()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            const string scriptClipGuid = "f1a50000000000000000000000009941";
            const string controllerGuid = "f1a50000000000000000000000009942";
            const string engineClipGuid = "f1a50000000000000000000000009943";
            const string pptrClipGuid = "f1a50000000000000000000000009944";
            const string eventClipGuid = "f1a50000000000000000000000009945";

            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-anim-domain-reload-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            AnimationClip engineClip = null;
            GameObject domainGo = null;
            GameObject controlGo = null;
            MaterialEditor materialEditor = null;
            Material material = null;
            Shader shader = null;
            int progressId = -1;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);
                Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
                GameDomain.ImageFilter = null;

                var asmName = "AnimClipReload_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var dllPath = Path.Combine(tempDir, asmName + ".dll");
                File.WriteAllBytes(dllPath, CompileCollectibleAssembly(asmName, @"
using System;
using UnityEditor;
using UnityEngine;
public enum DomainAnimatedEnum { Alpha, Beta }
public class DomainClipPayload : ScriptableObject { }
public class DomainCustomShaderGUI : ShaderGUI { }
public class DomainAnimatedBehaviour : MonoBehaviour
{
    public float Weight;
    void OnDidApplyAnimationProperties() { }
    void OnAudioFilterRead(float[] data, int channels) { }
    void OnDrawGizmos() { }
    public static int RegisterProgress()
    {
        int id = Progress.Start(""DomainTask"");
        Progress.RegisterCancelCallback(id, () => true);
        return id;
    }
}
"));
                var scriptGuid = "44444444444444444444444444444441";
                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/DomainAnimatedBehaviour.cs",
                    Editor = false,
                    Sources = new[] { "Assets/DomainAnimatedBehaviour.cs" },
                };
                gameAsm.Scripts.Add(("DomainAnimatedBehaviour", scriptGuid, "", "DomainAnimatedBehaviour"));

                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);

                // Populate clips referencing collectible domain types/objects (float curve binding,
                // PPtr curve value, and AnimationEvent object reference), an AnimatorController
                // referencing a domain clip, a pure-engine control clip, and stateful domain caches
                // (Gizmos, AudioFilters, PoseWriter, MaterialEditor, Progress, EditorGUI, PrefabContents).
                // Keep no strong stack reference to evicted domain objects across Reload().
                shader = Shader.Create("Unbound/TestDomainCustomGui", 2000);
                shader.m_CustomEditor = "DomainCustomShaderGUI";
                material = new Material(shader) { name = "TestDomainMat" };
                controlGo = new GameObject("ControlAudioGizmoHost");
                var controlScript = controlGo.AddComponent<ControlGizmoAndAudioBehaviour>();
                Gizmos.Track(controlScript);

                (engineClip, domainGo, materialEditor, progressId) = SeedAnimationClipAndCachesInDomain1(
                    asmName, scriptClipGuid, controllerGuid, engineClipGuid, pptrClipGuid, eventClipGuid, material);

                bool collected = EditStartupDomainReload.Reload();

                Assert.True(collected);
                Assert.Null(AssetDatabaseRuntime.LoadedOrNull(scriptClipGuid));
                Assert.Null(AssetDatabaseRuntime.LoadedOrNull(controllerGuid));
                Assert.Null(AssetDatabaseRuntime.LoadedOrNull(pptrClipGuid));
                Assert.Null(AssetDatabaseRuntime.LoadedOrNull(eventClipGuid));

                // Control: a clip animating only pure-engine Transform curves stays cached.
                Assert.NotNull(AssetDatabaseRuntime.LoadedOrNull(engineClipGuid));
                Assert.True((bool)engineClip);

                // AudioFilters clears domain listener plans (including ListenerPlan) while a non-domain
                // control filter still works after reload.
                Assert.Equal(0u, AudioFilters.ListenerPlan);
                var controlListener = controlGo.AddComponent<AudioListener>();
                Assert.True(AudioFilters.UpdateListeners(new[] { controlListener }));
                Assert.NotEqual(0u, AudioFilters.ListenerPlan);

                // Gizmos evicts domain scripts while keeping non-domain tracked scripts intact.
                var gizmoScripts = (List<MonoBehaviour>)typeof(Gizmos).GetField("s_Scripts", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
                Assert.Contains(controlScript, gizmoScripts);
                Assert.DoesNotContain(gizmoScripts, s => s != null && s.GetType().Name == "DomainAnimatedBehaviour");

                // MaterialEditor keeps surviving built-in editors, clears their domain ShaderGUI,
                // and resets m_CustomEditorClassName so DetectShaderEditorNeedsUpdate can recreate
                // the ShaderGUI from the newly loaded domain.
                Assert.True((bool)materialEditor);
                Assert.Null(materialEditor.customShaderGUI);
                var editorClassName = (string)typeof(MaterialEditor).GetField("m_CustomEditorClassName", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(materialEditor);
                Assert.Equal("", editorClassName);
                typeof(MaterialEditor).GetMethod("DetectShaderEditorNeedsUpdate", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(materialEditor, null);
                Assert.NotNull(materialEditor.customShaderGUI);
                Assert.Equal("DomainCustomShaderGUI", materialEditor.customShaderGUI.GetType().Name);
            }
            finally
            {
                if (progressId >= 0) Progress.Remove(progressId);
                AudioFilters.ResetListenerPlansForTests();
                if (materialEditor)
                {
                    materialEditor.OnDisable();
                    Object.DestroyImmediate(materialEditor);
                }
                if (material) Object.DestroyImmediate(material);
                if (shader) Object.DestroyImmediate(shader);
                if (domainGo) Object.DestroyImmediate(domainGo);
                if (controlGo) Object.DestroyImmediate(controlGo);
                AssetDatabaseRuntime.EvictForDomainReload(controllerGuid);
                AssetDatabaseRuntime.EvictForDomainReload(scriptClipGuid);
                AssetDatabaseRuntime.EvictForDomainReload(pptrClipGuid);
                AssetDatabaseRuntime.EvictForDomainReload(eventClipGuid);
                AssetDatabaseRuntime.EvictForDomainReload(engineClipGuid);
                if (engineClip) Object.DestroyImmediate(engineClip);
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (AnimationClip EngineClip, GameObject DomainGo, MaterialEditor MaterialEditor, int ProgressId) SeedAnimationClipAndCachesInDomain1(
            string asmName, string scriptClipGuid, string controllerGuid, string engineClipGuid, string pptrClipGuid, string eventClipGuid, Material material)
        {
            var asm = GameDomain.Find(asmName);
            Assert.NotNull(asm);
            var behaviourType = asm.GetType("DomainAnimatedBehaviour", throwOnError: true);
            var payloadType = asm.GetType("DomainClipPayload", throwOnError: true);
            var enumType = asm.GetType("DomainAnimatedEnum", throwOnError: true);

            var scriptClip = new AnimationClip { name = "ScriptAnimated", IsPersistentAsset = true };
            scriptClip.SetCurve("", behaviourType, "Weight", AnimationCurve.Linear(0f, 0f, 1f, 1f));
            var scriptClipFile = new LoadedFile { Guid = scriptClipGuid, Path = "Assets/ScriptAnimated.anim", MainObject = scriptClip };
            scriptClipFile.Objects[7400000] = scriptClip;
            AssetDatabaseRuntime.AddLoaded(scriptClipFile);

            var controller = new UnityEditor.Animations.AnimatorController { name = "Ctrl", IsPersistentAsset = true };
            controller.AddLayer("Base");
            var state = controller.layers[0].stateMachine.AddState("S");
            state.motion = scriptClip;
            var ctrlFile = new LoadedFile { Guid = controllerGuid, Path = "Assets/Ctrl.controller", MainObject = controller };
            ctrlFile.Objects[9100000] = controller;
            AssetDatabaseRuntime.AddLoaded(ctrlFile);

            var payload = ScriptableObject.CreateInstance(payloadType);
            var pptrClip = new AnimationClip { name = "PptrAnimated", IsPersistentAsset = true };
            pptrClip.m_ObjectCurves.Add(new ClipObjectCurve
            {
                Binding = CurveBinding.ForType("", "m_Payload", typeof(Transform)),
                Times = new[] { 0f },
                Values = new Object[] { payload },
            });
            var pptrClipFile = new LoadedFile { Guid = pptrClipGuid, Path = "Assets/PptrAnimated.anim", MainObject = pptrClip };
            pptrClipFile.Objects[7400000] = pptrClip;
            AssetDatabaseRuntime.AddLoaded(pptrClipFile);

            var eventClip = new AnimationClip { name = "EventAnimated", IsPersistentAsset = true };
            eventClip.AddEvent(new AnimationEvent { time = 0.5f, functionName = "OnPing", objectReferenceParameter = payload });
            var eventClipFile = new LoadedFile { Guid = eventClipGuid, Path = "Assets/EventAnimated.anim", MainObject = eventClip };
            eventClipFile.Objects[7400000] = eventClip;
            AssetDatabaseRuntime.AddLoaded(eventClipFile);

            var engineClip = new AnimationClip { name = "EngineAnimated", IsPersistentAsset = true };
            engineClip.SetCurve("", typeof(Transform), "localPosition.x", AnimationCurve.Linear(0f, 0f, 1f, 1f));
            var engineClipFile = new LoadedFile { Guid = engineClipGuid, Path = "Assets/EngineAnimated.anim", MainObject = engineClip };
            engineClipFile.Objects[7400000] = engineClip;
            AssetDatabaseRuntime.AddLoaded(engineClipFile);

            // Exercise stateful domain caches: Gizmos, AudioFilters, PoseWriter, MaterialEditor,
            // Progress, EditorGUI, and PrefabContents.
            var domainGo = new GameObject("DomainAudioGizmoHost");
            var domainBehaviour = (MonoBehaviour)domainGo.AddComponent(behaviourType);
            var listener = domainGo.AddComponent<AudioListener>();
            Gizmos.Track(domainBehaviour);
            Assert.True(AudioFilters.UpdateListeners(new[] { listener }));
            AudioFilters.InstalledListenerPlan(AudioFilters.ListenerPlan);
            scriptClip.SampleAnimation(domainGo, 0.5f);

            var materialEditor = (MaterialEditor)Editor.CreateEditor(material, typeof(MaterialEditor));
            materialEditor.OnEnable();

            var enumData = EnumDataUtility.GetCachedEnumData(enumType, EnumDataUtility.CachedType.IncludeObsoleteExceptErrors);
            EditorGUI.EnumOptions(enumType, false, enumData);
            PrefabContents.ComponentCopySupport(behaviourType);
            int progressId = (int)behaviourType.GetMethod("RegisterProgress", BindingFlags.Public | BindingFlags.Static).Invoke(null, null);

            // Assert pre-reload domain state inside this NoInlining helper so Debug JIT
            // does not root materialEditor.customShaderGUI in the caller's stack frame across Reload().
            Assert.NotEqual(0u, AudioFilters.ListenerPlan);
            Assert.NotNull(materialEditor.customShaderGUI);

            return (engineClip, domainGo, materialEditor, progressId);
        }

        [Fact]
        public void DomainReloadEvictsDomainComponentsFromSceneDataFileAndCollectsContext()
        {
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-domain-scenefile-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
            var asmName = "SceneFileDomainAsm_" + Guid.NewGuid().ToString("N");
            var dllPath = Path.Combine(tempDir, asmName + ".dll");
            SceneData scene = null;
            GameObject go = null;
            MeshRenderer mr = null;
            Light light = null;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);
                GameDomain.ImageFilter = null;

                File.WriteAllBytes(dllPath, CompileCollectibleAssembly(asmName, @"
using UnityEngine;
public class SceneFileDomainBehaviour : MonoBehaviour { }
public class SceneFileDomainAsset : ScriptableObject { }
"));
                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/SceneFileDomainBehaviour.cs",
                    Editor = false,
                    Sources = new[] { "Assets/SceneFileDomainBehaviour.cs" },
                };
                gameAsm.Scripts.Add(("SceneFileDomainBehaviour", "55555555555555555555555555555551", "", "SceneFileDomainBehaviour"));
                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);

                (scene, go, mr, light) = SeedSceneDataFileInDomain1(asmName);

                bool collected = EditStartupDomainReload.Reload();

                Assert.True(collected);
                Assert.NotNull(scene.File);
                Assert.Null(scene.File.MainObject);
                Assert.DoesNotContain(1003L, scene.File.Objects.Keys);
                Assert.DoesNotContain(1004L, scene.File.UnloadedObjects.Keys);
                Assert.Empty(scene.File.SourceObjects);
                // Pure-engine scene objects remain mapped for live lighting reloads after domain reload.
                Assert.Same(mr, scene.File.Objects[1001L]);
                Assert.Same(light, scene.File.Objects[1002L]);
            }
            finally
            {
                if (go) Object.DestroyImmediate(go);
                if (scene != null) SceneRegistry.Forget(scene);
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (SceneData Scene, GameObject Go, MeshRenderer Renderer, Light Light) SeedSceneDataFileInDomain1(string asmName)
        {
            var asm = GameDomain.Find(asmName);
            Assert.NotNull(asm);
            var behaviourType = asm.GetType("SceneFileDomainBehaviour", throwOnError: true);
            var assetType = asm.GetType("SceneFileDomainAsset", throwOnError: true);

            var created = UnityEngine.SceneManagement.SceneManager.CreateScene("SceneFileDomain");
            var scene = SceneRegistry.Get(new SceneHandle(created.handle));
            Assert.NotNull(scene);
            var go = new GameObject("SceneFileHost");
            UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(go, created);
            var mr = go.AddComponent<MeshRenderer>();
            var light = go.AddComponent<Light>();
            var behaviour = go.AddComponent(behaviourType);
            var domainAsset = ScriptableObject.CreateInstance(assetType);

            var file = new LoadedFile { Path = scene.Path, MainObject = domainAsset };
            file.Objects[1001L] = mr;
            file.Objects[1002L] = light;
            file.Objects[1003L] = behaviour;
            file.SourceObjects = new HashSet<Object>(ReferenceEqualityComparer.Instance) { behaviour, domainAsset };
            file.UnloadedObjects = new Dictionary<long, Type> { [1004L] = assetType };
            scene.File = file;
            return (scene, go, mr, light);
        }

        [Fact]
        public void DomainReloadInvokesDomainUnloadHandlersAndPreservesHostHandlers()
        {
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            var prevLog = Debug.unityLogger.logHandler;
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-domain-unload-cb-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
            var asmName = "DomainUnloadProbe_" + Guid.NewGuid().ToString("N");
            var dllPath = Path.Combine(tempDir, asmName + ".dll");
            const string unloadKey = "unbound.test.domainUnload.calls";
            int hostCalls = 0;
            EventHandler hostHandler = (_, _) => hostCalls++;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);
                GameDomain.ImageFilter = null;
                SessionState.SetInt(unloadKey, 0);
                var exceptionMessages = new List<string>();
                Debug.unityLogger.logHandler = new CapturingMessageLogHandler(exceptionMessages);
                AppDomain.CurrentDomain.DomainUnload += hostHandler;

                File.WriteAllBytes(dllPath, CompileCollectibleAssembly(asmName, @"
using System;
using UnityEditor;
public static class DomainUnloadSeeder
{
    static void OnUnload1(object s, EventArgs e)
    {
        SessionState.SetInt(""unbound.test.domainUnload.calls"", SessionState.GetInt(""unbound.test.domainUnload.calls"", 0) + 1);
        throw new InvalidOperationException(""expected-unload-exception"");
    }
    static void OnUnload2(object s, EventArgs e)
    {
        SessionState.SetInt(""unbound.test.domainUnload.calls"", SessionState.GetInt(""unbound.test.domainUnload.calls"", 0) + 10);
    }
    public static void Seed()
    {
        AppDomain.CurrentDomain.DomainUnload += OnUnload1;
        AppDomain.CurrentDomain.DomainUnload += OnUnload2;
    }
}
"));
                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/DomainUnloadSeeder.cs",
                    Editor = true,
                    Sources = new[] { "Assets/DomainUnloadSeeder.cs" },
                };
                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);
                SeedDomainUnloadInDomain1(asmName);

                bool collected = EditStartupDomainReload.Reload();

                Assert.True(collected);
                Assert.Equal(11, SessionState.GetInt(unloadKey, 0));
                Assert.Equal(0, hostCalls);
                Assert.Contains(exceptionMessages, msg => msg.Contains("expected-unload-exception", StringComparison.Ordinal));

                // Host handler must remain subscribed on AppDomain.CurrentDomain.DomainUnload.
                var field = typeof(AppDomain).GetField(nameof(AppDomain.DomainUnload), BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                var current = field?.GetValue(AppDomain.CurrentDomain) as EventHandler;
                Assert.NotNull(current);
                Assert.Contains(hostHandler, current.GetInvocationList().Cast<EventHandler>());
            }
            finally
            {
                AppDomain.CurrentDomain.DomainUnload -= hostHandler;
                Debug.unityLogger.logHandler = prevLog;
                SessionState.EraseInt(unloadKey);
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SeedDomainUnloadInDomain1(string asmName)
        {
            var asm = GameDomain.Find(asmName);
            Assert.NotNull(asm);
            asm.GetType("DomainUnloadSeeder", throwOnError: true).GetMethod("Seed").Invoke(null, null);
        }

        [Fact]
        public void DomainReloadPinsPInvokeNativeCallbacksWhileReleasingMarshalRoots()
        {
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            var prevLog = Debug.unityLogger.logHandler;
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-domain-native-cb-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
            var asmName = "NativeCbProbe_" + Guid.NewGuid().ToString("N");
            var dllPath = Path.Combine(tempDir, asmName + ".dll");
            AssemblyLoadContext pinnedContext = null;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);
                GameDomain.ImageFilter = null;
                var log = new CapturingLogHandler();
                Debug.unityLogger.logHandler = log;

                File.WriteAllBytes(dllPath, CompileCollectibleAssembly(asmName, @"
using System;
public static class NativeCbSeeder
{
    public delegate void Callback();
    static void OnCallback() { }
    public static void SeedMarshalOnly() => Unbound.MonoMarshal.GetFunctionPointerForDelegate((Callback)OnCallback);
    public static void SeedPInvoke() => Unbound.NativeCallbackRoots.Keep((Callback)OnCallback);
}
"));
                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/NativeCbSeeder.cs",
                    Editor = false,
                    Sources = new[] { "Assets/NativeCbSeeder.cs" },
                };

                // Part A: Marshal.GetFunctionPointerForDelegate (e.g. Burst) is released and collects cleanly.
                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);
                SeedNativeCb(asmName, "SeedMarshalOnly");
                Assert.True(EditStartupDomainReload.ReloadInProcess(collectible: true));

                // Part B: Direct [DllImport] P/Invoke callback stays pinned with no false leak warning.
                pinnedContext = GameDomain.CurrentContext;
                SeedNativeCb(asmName, "SeedPInvoke");
                log.Warnings.Clear();
                bool collected = EditStartupDomainReload.Reload();
                Assert.False(collected);
                Assert.True(Unbound.NativeCallbackRoots.HasPInvokeDelegates(pinnedContext));
                Assert.DoesNotContain(log.Warnings, w => w.Contains("stayed referenced", StringComparison.Ordinal));
            }
            finally
            {
                if (pinnedContext != null)
                    Unbound.NativeCallbackRoots.RemovePInvokeDelegatesForTests(pinnedContext);
                Debug.unityLogger.logHandler = prevLog;
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SeedNativeCb(string asmName, string methodName)
        {
            var asm = GameDomain.Find(asmName);
            Assert.NotNull(asm);
            asm.GetType("NativeCbSeeder", throwOnError: true).GetMethod(methodName).Invoke(null, null);
        }

        [Fact]
        public void DomainReloadClearsTransformAccessArrayPartialSubAssetsClipBindingsAndConcurrentBag()
        {
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-domain-partial-sub-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
            var asmName = "PartialSubProbe_" + Guid.NewGuid().ToString("N");
            var dllPath = Path.Combine(tempDir, asmName + ".dll");
            const string scriptGuid = "66666666666666666666666666666661";
            const string sharedFileGuid = "66666666666666666666666666666662";
            const string resolvableClipGuid = "66666666666666666666666666666663";
            const string runtimeClipGuid = "66666666666666666666666666666664";
            Texture2D keptMainTex = null;
            AnimationClip resolvableClip = null;
            GameObject hostGo = null;
            var hostArray = new UnityEngine.Jobs.TransformAccessArray(2);
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);
                GameDomain.ImageFilter = null;

                File.WriteAllBytes(dllPath, CompileCollectibleAssembly(asmName, @"
using System;
using System.Collections.Concurrent;
using UnityEngine;
using UnityEngine.Jobs;
public class PartialSubBehaviour : MonoBehaviour { public float Weight; }
public class PartialSubAsset : ScriptableObject { }
public static class PartialSubBagHolder
{
    public static readonly ConcurrentBag<Type> s_Bag = new ConcurrentBag<Type>();
    public static TransformAccessArray s_LeakedArray;
    public static void Seed()
    {
        s_Bag.Add(typeof(PartialSubBehaviour));
        var go = new GameObject(""LeakedTransformHost"");
        go.AddComponent<PartialSubBehaviour>();
        s_LeakedArray = new TransformAccessArray(2);
        s_LeakedArray.Add(go.transform);
    }
}
"));
                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/PartialSubBehaviour.cs",
                    Editor = false,
                    Sources = new[] { "Assets/PartialSubBehaviour.cs" },
                };
                gameAsm.Scripts.Add(("PartialSubBehaviour", scriptGuid, "", "PartialSubBehaviour"));
                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);

                hostGo = new GameObject("LiveHostTransform");
                (keptMainTex, resolvableClip) = SeedPartialSubReloadFixtureInDomain1(
                    asmName, scriptGuid, sharedFileGuid, resolvableClipGuid, runtimeClipGuid, hostGo, hostArray);

                bool collected = EditStartupDomainReload.Reload();

                Assert.True(collected);

                // Pure-engine main asset stays cached while its domain sub-asset is surgically evicted.
                var keptFile = AssetDatabaseRuntime.LoadedOrNull(sharedFileGuid);
                Assert.NotNull(keptFile);
                Assert.Same(keptMainTex, keptFile.MainObject);
                Assert.DoesNotContain(2002L, keptFile.Objects.Keys);
                Assert.NotNull(keptFile.DomainEvictedSubAssets);
                Assert.Contains(2002L, keptFile.DomainEvictedSubAssets);

                // Disk-loaded AnimationClip with resolvable Script.Guid stays cached and re-resolves to Domain 2.
                Assert.NotNull(AssetDatabaseRuntime.LoadedOrNull(resolvableClipGuid));
                Assert.False(resolvableClip.m_Destroyed);
                var domain2Asm = GameDomain.Find(asmName);
                Assert.NotNull(domain2Asm);
                var domain2Behaviour = domain2Asm.GetType("PartialSubBehaviour", throwOnError: true);
                Assert.Equal(domain2Behaviour, resolvableClip.m_Curves[0].Binding.ResolveType());

                // Runtime AnimationClip with non-resolvable domain binding (no script GUID) is evicted.
                Assert.Null(AssetDatabaseRuntime.LoadedOrNull(runtimeClipGuid));

                // Host TransformAccessArray pruned the destroyed domain transform while preserving the live host transform.
                Assert.Equal(1, hostArray.length);
                Assert.Same(hostGo.transform, hostArray[0]);
            }
            finally
            {
                if (hostArray.isCreated) hostArray.Dispose();
                if (hostGo) Object.DestroyImmediate(hostGo);
                AssetDatabaseRuntime.EvictForDomainReload(sharedFileGuid);
                AssetDatabaseRuntime.EvictForDomainReload(resolvableClipGuid);
                AssetDatabaseRuntime.EvictForDomainReload(runtimeClipGuid);
                if (keptMainTex) Object.DestroyImmediate(keptMainTex);
                if (resolvableClip) Object.DestroyImmediate(resolvableClip);
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (Texture2D KeptMainTex, AnimationClip ResolvableClip) SeedPartialSubReloadFixtureInDomain1(
            string asmName, string scriptGuid, string sharedFileGuid, string resolvableClipGuid, string runtimeClipGuid,
            GameObject hostGo, UnityEngine.Jobs.TransformAccessArray hostArray)
        {
            var asm = GameDomain.Find(asmName);
            Assert.NotNull(asm);
            var behaviourType = asm.GetType("PartialSubBehaviour", throwOnError: true);
            var subAssetType = asm.GetType("PartialSubAsset", throwOnError: true);
            asm.GetType("PartialSubBagHolder", throwOnError: true).GetMethod("Seed").Invoke(null, null);

            // Seed host TransformAccessArray with one live host transform + one destroyed domain transform.
            var doomedGo = new GameObject("DoomedTransformHost");
            doomedGo.AddComponent(behaviourType);
            hostArray.Add(hostGo.transform);
            hostArray.Add(doomedGo.transform);
            Object.DestroyImmediate(doomedGo);

            // Seed a LoadedFile with a pure-engine Texture2D main asset + a domain ScriptableObject sub-asset.
            var mainTex = new Texture2D(4, 4) { name = "KeptMainTex" };
            var domainSub = ScriptableObject.CreateInstance(subAssetType);
            var sharedFile = new LoadedFile { Guid = sharedFileGuid, Path = "Assets/SharedAsset.png", MainObject = mainTex };
            sharedFile.Objects[2001L] = mainTex;
            sharedFile.Objects[2002L] = domainSub;
            AssetDatabaseRuntime.AddLoaded(sharedFile);

            // Seed a disk-loaded AnimationClip with a resolvable script binding (valid Script.Guid).
            var resolvableClip = new AnimationClip { name = "ResolvableClip" };
            var resolvableBinding = new CurveBinding
            {
                Path = "",
                Attribute = "Weight",
                ClassId = EngineTypes.MonoBehaviourId,
                Script = new ObjectRef(11500000, scriptGuid, 3),
            };
            Assert.Equal(behaviourType, resolvableBinding.ResolveType());
            resolvableClip.m_Curves.Add(new ClipCurve { Binding = resolvableBinding, Curve = AnimationCurve.Linear(0f, 0f, 1f, 1f) });
            var resolvableFile = new LoadedFile { Guid = resolvableClipGuid, Path = "Assets/Resolvable.anim", MainObject = resolvableClip };
            resolvableFile.Objects[7400000L] = resolvableClip;
            AssetDatabaseRuntime.AddLoaded(resolvableFile);

            // Seed a runtime AnimationClip with a non-resolvable domain binding (no script GUID).
            var runtimeClip = new AnimationClip { name = "RuntimeClip" };
            runtimeClip.SetCurve("", behaviourType, "Weight", AnimationCurve.Linear(0f, 0f, 1f, 1f));
            var runtimeFile = new LoadedFile { Guid = runtimeClipGuid, Path = "Assets/Runtime.anim", MainObject = runtimeClip };
            runtimeFile.Objects[7400000L] = runtimeClip;
            AssetDatabaseRuntime.AddLoaded(runtimeFile);

            return (mainTex, resolvableClip);
        }

        [Fact]
        public void DomainReloadPartialSubAssetRehydrationPreservesInstanceIdRemapsIntraFileRefsAndAllowsReimport()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            var prevInfo = AssetDatabaseRuntime.InfoOverride;
            var prevDocLoader = Native.DocumentLoaderOverride;
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-domain-rehydrate-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
            var asmName = "RehydrateSubProbe_" + Guid.NewGuid().ToString("N");
            var dllPath = Path.Combine(tempDir, asmName + ".dll");
            const string scriptGuid = "77777777777777777777777777777771";
            const string assetGuid = "77777777777777777777777777777772";
            var assetRel = "Assets/MultiObj.mat";
            var assetDisk = Path.Combine(tempDir, assetRel);
            Material mainMat = null;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);
                GameDomain.ImageFilter = null;

                File.WriteAllBytes(dllPath, CompileCollectibleAssembly(asmName, @"
using UnityEngine;
public class RehydrateSubMeta : ScriptableObject
{
    public Material Owner;
    public int Revision;
}
"));
                static string BuildYaml(string sGuid, int revision) =>
                    "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" +
                    "--- !u!21 &2100000\nMaterial:\n" +
                    "  m_ObjectHideFlags: 0\n  m_Name: MainPureMat\n" +
                    "--- !u!114 &11400001\nMonoBehaviour:\n" +
                    "  m_ObjectHideFlags: 0\n  m_CorrespondingSourceObject: {fileID: 0}\n" +
                    "  m_PrefabInstance: {fileID: 0}\n  m_PrefabAsset: {fileID: 0}\n" +
                    "  m_GameObject: {fileID: 0}\n  m_Enabled: 1\n  m_EditorHideFlags: 0\n" +
                    $"  m_Script: {{fileID: 11500000, guid: {sGuid}, type: 3}}\n" +
                    "  m_Name: SubMeta\n  m_EditorClassIdentifier: \n" +
                    "  Owner: {fileID: 2100000}\n" +
                    $"  Revision: {revision}\n";

                File.WriteAllText(assetDisk, BuildYaml(scriptGuid, 1));
                AssetDatabaseRuntime.InfoOverride = g =>
                    string.Equals(g, assetGuid, StringComparison.OrdinalIgnoreCase)
                        ? new AssetDatabaseRuntime.AssetInfo { Guid = assetGuid, Path = assetRel, File = assetDisk, Kind = "yaml", MainFileId = 2100000 }
                        : prevInfo?.Invoke(g);
                Native.DocumentLoaderOverride = g =>
                    string.Equals(g, assetGuid, StringComparison.OrdinalIgnoreCase)
                        ? EditStartupDomainReload.ParseYamlDocuments(File.ReadAllText(assetDisk))
                        : prevDocLoader?.Invoke(g);

                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/RehydrateSubMeta.cs",
                    Editor = false,
                    Sources = new[] { "Assets/RehydrateSubMeta.cs" },
                };
                gameAsm.Scripts.Add(("RehydrateSubMeta", scriptGuid, "", "RehydrateSubMeta"));
                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);

                int subId;
                (mainMat, subId) = LoadMultiObjInDomain1(assetGuid);

                bool collected1 = EditStartupDomainReload.ReloadInProcess(collectible: true);
                Assert.True(collected1);

                // Surviving main asset kept identity; evicted sub-asset retains its persistent ID mapping.
                var loaded = AssetDatabaseRuntime.LoadedOrNull(assetGuid);
                Assert.NotNull(loaded);
                Assert.Same(mainMat, loaded.MainObject);
                Assert.False(mainMat.m_Destroyed);
                Assert.DoesNotContain(11400001L, loaded.Objects.Keys);
                Assert.NotNull(loaded.DomainEvictedSubAssets);
                Assert.Contains(11400001L, loaded.DomainEvictedSubAssets);
                Assert.True(AssetDatabaseRuntime.HasPersistentId(subId));
                Assert.True(AssetDatabaseRuntime.TryGetPersistentLocation(subId, out var locGuid, out var locFileId));
                Assert.Equal(assetGuid, locGuid);
                Assert.Equal(11400001L, locFileId);

                // Re-hydrating via FindOrReloadById restores the sub-asset with Domain 2's type,
                // same stable instance ID, and intra-file reference remapped to the surviving mainMat.
                VerifyRehydratedSubInDomain2(asmName, subId, mainMat);

                // Second reload evicts the sub-asset again, then ReimportInPlace must succeed on
                // the partially evicted file and restore the updated sub-asset pointing to mainMat.
                bool collected2 = EditStartupDomainReload.Reload();
                Assert.True(collected2);
                Assert.NotNull(loaded.DomainEvictedSubAssets);
                Assert.Contains(11400001L, loaded.DomainEvictedSubAssets);

                File.WriteAllText(assetDisk, BuildYaml(scriptGuid, 2));
                Assert.True(AssetDatabaseRuntime.ReimportInPlace(assetGuid));
                Assert.Null(loaded.DomainEvictedSubAssets);
                Assert.True(loaded.Objects.TryGetValue(11400001L, out var reimportedSub));
                Assert.NotNull(reimportedSub);
                Assert.False(reimportedSub.m_Destroyed);
                Assert.Equal(subId, reimportedSub.GetInstanceID());
                Assert.Equal(2, (int)reimportedSub.GetType().GetField("Revision").GetValue(reimportedSub));
                Assert.Same(mainMat, reimportedSub.GetType().GetField("Owner").GetValue(reimportedSub));
            }
            finally
            {
                Native.DocumentLoaderOverride = prevDocLoader;
                AssetDatabaseRuntime.InfoOverride = prevInfo;
                AssetDatabaseRuntime.EvictForDomainReload(assetGuid);
                if (mainMat is not null && !mainMat.m_Destroyed) Object.DestroyImmediate(mainMat);
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void VerifyRehydratedSubInDomain2(string asmName, int subId, Material mainMat)
        {
            var restoredSub = AssetDatabaseRuntime.FindOrReloadById(subId);
            Assert.NotNull(restoredSub);
            Assert.False(restoredSub.m_Destroyed);
            Assert.Equal(subId, restoredSub.GetInstanceID());
            Assert.Same(GameDomain.Find(asmName), restoredSub.GetType().Assembly);
            Assert.Equal(1, (int)restoredSub.GetType().GetField("Revision").GetValue(restoredSub));
            var ownerAfterHydrate = (Material)restoredSub.GetType().GetField("Owner").GetValue(restoredSub);
            Assert.Same(mainMat, ownerAfterHydrate);
            Assert.False(ownerAfterHydrate.m_Destroyed);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (Material MainMat, int SubId) LoadMultiObjInDomain1(string assetGuid)
        {
            var loaded = AssetDatabaseRuntime.LoadFile(assetGuid);
            Assert.NotNull(loaded);
            var mainMat = Assert.IsType<Material>(loaded.MainObject);
            Assert.True(loaded.Objects.TryGetValue(11400001L, out var sub));
            Assert.NotNull(sub);
            Assert.Same(mainMat, sub.GetType().GetField("Owner").GetValue(sub));
            return (mainMat, sub.GetInstanceID());
        }

        [Fact]
        public void ClearDomainStatePrunesDestroyedObjectsAndSurvivingTransformAccessArraySnapshot()
        {
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            var prevCurrentCam = Camera.current;
            var prevSun = RenderSettings.sun;
            var prevSkybox = RenderSettings.skybox;
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-domain-destroyed-refs-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
            var asmName = "DestroyedRefsProbe_" + Guid.NewGuid().ToString("N");
            var dllPath = Path.Combine(tempDir, asmName + ".dll");
            GameObject camGo = null;
            GameObject lightGo = null;
            GameObject audioGo = null;
            GameObject hostGo = null;
            var hostArray = new UnityEngine.Jobs.TransformAccessArray(2);
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);
                GameDomain.ImageFilter = null;

                // Camera.current and RenderSettings.sun must be cleared even though UnityEngine.Object != null is false for destroyed objects.
                camGo = new GameObject("DestroyedCamGo");
                var cam = camGo.AddComponent<Camera>();
                Camera.Internal_SetCurrent(cam);
                Object.DestroyImmediate(camGo);
                camGo = null;
                Camera.ClearDomainState();
                Assert.True(Camera.current is null);

                lightGo = new GameObject("DestroyedSunGo");
                var sun = lightGo.AddComponent<Light>();
                RenderSettings.sun = sun;
                Object.DestroyImmediate(lightGo);
                lightGo = null;
                RenderSettings.ClearDomainState();
                Assert.True(RenderSettings.sun is null);

                // AudioSystem.ClearDomainState must decrement fixed-mode counters for destroyed sources/listeners.
                var fixedSourcesField = typeof(AudioSystem).GetField("s_FixedModeSources", BindingFlags.Static | BindingFlags.NonPublic);
                var fixedListenersField = typeof(AudioSystem).GetField("s_FixedModeListeners", BindingFlags.Static | BindingFlags.NonPublic);
                int beforeSources = (int)fixedSourcesField.GetValue(null);
                int beforeListeners = (int)fixedListenersField.GetValue(null);
                audioGo = new GameObject("DestroyedAudioGo");
                var src = audioGo.AddComponent<AudioSource>();
                var listener = audioGo.AddComponent<AudioListener>();
                src.velocityUpdateMode = AudioVelocityUpdateMode.Fixed;
                listener.velocityUpdateMode = AudioVelocityUpdateMode.Fixed;
                AudioSystem.Add(src);
                AudioSystem.Add(listener);
                src.m_Destroyed = true;
                listener.m_Destroyed = true;
                AudioSystem.ClearDomainState();
                Assert.Equal(beforeSources, (int)fixedSourcesField.GetValue(null));
                Assert.Equal(beforeListeners, (int)fixedListenersField.GetValue(null));
                src.m_Destroyed = false;
                listener.m_Destroyed = false;
                Object.DestroyImmediate(audioGo);
                audioGo = null;

                // Surviving host TransformAccessArray that removed a domain transform via RemoveAtSwapBack
                // after building a cached snapshot must release its snapshot on reload so the ALC collects.
                File.WriteAllBytes(dllPath, CompileCollectibleAssembly(asmName, @"
using UnityEngine;
public class SnapshotPinBehaviour : MonoBehaviour { }
"));
                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/SnapshotPinBehaviour.cs",
                    Editor = false,
                    Sources = new[] { "Assets/SnapshotPinBehaviour.cs" },
                };
                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);
                hostGo = new GameObject("HostSnapshotTransform");
                SeedRemovedTransformSnapshotInDomain1(asmName, hostGo, hostArray);

                bool collected = EditStartupDomainReload.Reload();
                Assert.True(collected);
                Assert.Equal(1, hostArray.length);
                Assert.Same(hostGo.transform, hostArray[0]);
            }
            finally
            {
                if (hostArray.isCreated) hostArray.Dispose();
                if (hostGo) Object.DestroyImmediate(hostGo);
                if (camGo) Object.DestroyImmediate(camGo);
                if (lightGo) Object.DestroyImmediate(lightGo);
                if (audioGo) Object.DestroyImmediate(audioGo);
                Camera.Internal_SetCurrent(prevCurrentCam);
                RenderSettings.sun = prevSun;
                RenderSettings.skybox = prevSkybox;
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        struct NoOpTransformJob : UnityEngine.Jobs.IJobParallelForTransform
        {
            public void Execute(int index, UnityEngine.Jobs.TransformAccess transform) { }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SeedRemovedTransformSnapshotInDomain1(string asmName, GameObject hostGo, UnityEngine.Jobs.TransformAccessArray hostArray)
        {
            var asm = GameDomain.Find(asmName);
            Assert.NotNull(asm);
            var behaviourType = asm.GetType("SnapshotPinBehaviour", throwOnError: true);
            var domainGo = new GameObject("RemovedSnapshotDomainGo");
            domainGo.AddComponent(behaviourType);
            hostArray.Add(hostGo.transform);
            hostArray.Add(domainGo.transform);
            // Scheduling populates m_CachedSnapshot (with TransformsHandle holding domainGo.transform).
            UnityEngine.Jobs.IJobParallelForTransformExtensions.Schedule(new NoOpTransformJob(), hostArray).Complete();
            // RemoveAtSwapBack marks m_Dirty without releasing m_CachedSnapshot, then destroy domainGo.
            hostArray.RemoveAtSwapBack(1);
            Object.DestroyImmediate(domainGo);
        }

        [Fact]
        public void ReloadInProcess_Collects_AfterLifecycleBox2DArrayPoolPlayablesParticlesAndTrails()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound_alc_roots_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string prevProject = ProjectInfo.ProjectPath;
            string prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, "Library", "Unbound");
                GameDomain.ImageFilter = null;

                string asmName = "AlcRoots_" + Guid.NewGuid().ToString("N");
                string dllPath = Path.Combine(tempDir, asmName + ".dll");
                File.WriteAllBytes(dllPath, CompileCollectibleAssembly(asmName, @"
using System;
using UnityEngine;
using UnityEngine.Playables;
public sealed class AlcRootBehaviour : MonoBehaviour { }
public sealed class AlcPooledItem { public int Value; }
public sealed class AlcPlayableBehaviour : PlayableBehaviour { }
public sealed class AlcQueryClosure
{
    public readonly AlcRootBehaviour Owner;
    public AlcQueryClosure(AlcRootBehaviour owner) => Owner = owner;
    public bool OnFixture(object f) => Owner != null;
}
"));
                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/AlcRoots.cs",
                    Editor = false,
                    Sources = new[] { "Assets/AlcRoots.cs" },
                };

                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);
                var survivingWorld = new Unbound.Box2D.Dynamics.World(new System.Numerics.Vector2(0f, -9.81f));
                SeedAllSixAlcRoots(asmName, survivingWorld);

                // Control: non-collectible element type still delegates to ArrayPool<int>.Shared.
                Assert.Same(System.Buffers.ArrayPool<int>.Shared, Unbound.MonoArrayPool.GetShared<int>());

                bool collected = EditStartupDomainReload.Reload();
                GC.KeepAlive(survivingWorld);
                Assert.True(collected);
            }
            finally
            {
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        sealed class CapturingQueryCallback : Unbound.Box2D.Dynamics.IQueryCallback
        {
            public readonly object Target;
            public CapturingQueryCallback(object target) => Target = target;
            public bool QueryCallback(Unbound.Box2D.Dynamics.Fixture fixture, int childIndex) => Target != null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SeedAllSixAlcRoots(string asmName, Unbound.Box2D.Dynamics.World world)
        {
            var asm = GameDomain.Find(asmName);
            Assert.NotNull(asm);
            var behaviourType = asm.GetType("AlcRootBehaviour", throwOnError: true);
            var pooledType = asm.GetType("AlcPooledItem", throwOnError: true);
            var playableType = asm.GetType("AlcPlayableBehaviour", throwOnError: true);
            var closureType = asm.GetType("AlcQueryClosure", throwOnError: true);

            // 1. Lifecycle: destroyed pure-engine MonoBehaviour (UIDocument) on a GameObject carrying a domain behaviour.
            var uiGo = new GameObject("DestroyedUiDocGo");
            uiGo.AddComponent<UnityEngine.UIElements.UIDocument>();
            uiGo.AddComponent(behaviourType);
            Object.DestroyImmediate(uiGo);

            // 2. Box2D.Dynamics.World.QueryAABB: callback capturing a domain behaviour on a surviving world.
            var boxGo = new GameObject("Box2DQueryGo");
            var boxOwner = (MonoBehaviour)boxGo.AddComponent(behaviourType);
            var closure = Activator.CreateInstance(closureType, new object[] { boxOwner });
            var aabb = new Unbound.Box2D.Collision.AABB
            {
                LowerBound = new System.Numerics.Vector2(-1f, -1f),
                UpperBound = new System.Numerics.Vector2(1f, 1f),
            };
            Unbound.Box2D.Dynamics.IQueryCallback cb = new CapturingQueryCallback(closure);
            world.QueryAABB(in cb, in aabb);
            Object.DestroyImmediate(boxGo);

            // 3. MonoArrayPool.GetShared<T>: returns standalone pool (not ArrayPool<T>.Shared) for collectible T.
            var getShared = typeof(Unbound.MonoArrayPool).GetMethod(nameof(Unbound.MonoArrayPool.GetShared))!.MakeGenericMethod(pooledType);
            var pool = getShared.Invoke(null, null);
            var bclShared = typeof(System.Buffers.ArrayPool<>).MakeGenericType(pooledType).GetProperty("Shared")!.GetValue(null);
            Assert.NotNull(pool);
            Assert.NotSame(bclShared, pool);
            var rent = pool.GetType().GetMethod("Rent", new[] { typeof(int) })!;
            var ret = pool.GetType().GetMethod("Return", new[] { pooledType.MakeArrayType(), typeof(bool) })!;
            var arr = rent.Invoke(pool, new object[] { 16 });
            ret.Invoke(pool, new[] { arr, false });

            // 4. Playables: PlayableGraph with collectible PlayableBehaviour + AnimationPlayableOutput + AudioPlayableOutput.
            var animGo = new GameObject("PlayableDomainGo");
            animGo.AddComponent(behaviourType);
            var animator = animGo.AddComponent<Animator>();
            var audioSrc = animGo.AddComponent<AudioSource>();
            var graph = UnityEngine.Playables.PlayableGraph.Create("AlcTestGraph");
            var createMethod = typeof(UnityEngine.Playables.ScriptPlayable<>).MakeGenericType(playableType)
                .GetMethod("Create", new[] { typeof(UnityEngine.Playables.PlayableGraph), typeof(int) })!;
            createMethod.Invoke(null, new object[] { graph, 0 });
            var animOut = UnityEngine.Animations.AnimationPlayableOutput.Create(graph, "AnimOut", animator);
            UnityEngine.Playables.PlayableOutputExtensions.SetUserData(animOut, animGo);
            var audioOut = UnityEngine.Audio.AudioPlayableOutput.Create(graph, "AudioOut", audioSrc);
            UnityEngine.Playables.PlayableOutputExtensions.SetUserData(audioOut, animGo);
            graph.Evaluate(0f);
            Object.DestroyImmediate(animGo);

            // 5. ParticleSystemManager: UpdateAll leaves s_Updated populated before domain reload.
            var psGo = new GameObject("ParticleDomainGo");
            psGo.AddComponent(behaviourType);
            psGo.AddComponent<ParticleSystem>();
            ParticleSystemManager.UpdateAll();
            Object.DestroyImmediate(psGo);

            // 6. TrailRenderer: TrailSystem.UpdateAll + ClearDomainState must not retain destroyed trails.
            var trailGo = new GameObject("TrailDomainGo");
            trailGo.AddComponent(behaviourType);
            var trail = trailGo.AddComponent<TrailRenderer>();
            trail.emitting = true;
            var trailSys = typeof(TrailRenderer).GetNestedType("TrailSystem", BindingFlags.NonPublic);
            trailSys?.GetMethod("UpdateAll", BindingFlags.Static | BindingFlags.NonPublic)?.Invoke(null, null);
            Object.DestroyImmediate(trailGo);

            // 7. Vehicles.ClearDomainCaches: verify s_Bodies is cleared on domain reload.
            var rbGo = new GameObject("VehicleDomainGo");
            rbGo.AddComponent(behaviourType);
            var rb = rbGo.AddComponent<Rigidbody>();
            var bodiesField = typeof(Vehicles).GetField("s_Bodies", BindingFlags.Static | BindingFlags.NonPublic);
            ((List<Rigidbody>)bodiesField!.GetValue(null)!).Add(rb);
            Object.DestroyImmediate(rbGo);
        }

        sealed class CapturingMessageLogHandler : ILogHandler
        {
            readonly List<string> m_ExceptionMessages;
            internal CapturingMessageLogHandler(List<string> exceptionMessages) => m_ExceptionMessages = exceptionMessages;
            public void LogFormat(LogType logType, Object context, string format, params object[] args) { }
            public void LogException(Exception exception, Object context) =>
                m_ExceptionMessages.Add(exception?.Message ?? string.Empty);
        }

        sealed class DomainStageCallbackHolder<T>
        {
            public void OnChanged(UnityEditor.SceneManagement.Stage a, UnityEditor.SceneManagement.Stage b) { }
        }

        static byte[] CompileCollectibleAssembly(string name, string source, params string[] extraRefDlls)
        {
            var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source);
            var refs = new List<Microsoft.CodeAnalysis.MetadataReference>();
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                if (!a.IsDynamic && !string.IsNullOrEmpty(a.Location) && File.Exists(a.Location))
                    refs.Add(Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(a.Location));
            if (extraRefDlls != null)
                foreach (var dll in extraRefDlls)
                    if (!string.IsNullOrEmpty(dll))
                        refs.Add(Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(dll));
            var comp = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
                name,
                new[] { tree },
                refs,
                new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
            using var pe = new MemoryStream();
            var emit = comp.Emit(pe);
            Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
            return pe.ToArray();
        }

        sealed class DomainScopedProvider<T> : UnityEngine.InputForUI.IEventProviderImpl
        {
            public uint playerCount => 0;
            public void Initialize() { }
            public void Shutdown() { }
            public void Update() { }
            public void OnFocusChanged(bool focus) { }
            public bool RequestCurrentState(UnityEngine.InputForUI.Event.Type type) => false;
        }

        [Fact]
        public void ReloadInProcess_Collects_AfterEditorGuiNativeBridgeCachesCustomEditorAndDrawerType()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-alc-gui-bridge-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);

                string asmName = "AlcGuiBridgeProbe_" + Guid.NewGuid().ToString("N");
                string dllPath = Path.Combine(tempDir, asmName + ".dll");
                byte[] bytes = CompileCollectibleAssembly(asmName, @"
using UnityEngine;
using UnityEditor;

public class GuiBridgeProbeBehaviour : MonoBehaviour
{
    public int counter = 42;
}

[CustomEditor(typeof(GuiBridgeProbeBehaviour))]
public class GuiBridgeProbeEditor : Editor
{
    public override void OnInspectorGUI()
    {
        EditorGUILayout.LabelField(""Probe"", ((GuiBridgeProbeBehaviour)target).counter.ToString());
    }
}
");
                File.WriteAllBytes(dllPath, bytes);
                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/GuiBridgeProbe.cs",
                    Editor = true,
                    Sources = new[] { "Assets/GuiBridgeProbe.cs" },
                };

                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);
                SeedEditorGuiBridgeCustomEditor(asmName);

                bool collected = EditStartupDomainReload.ReloadInProcess(collectible: true);
                Assert.True(collected, "Collectible game domain must unload cleanly after EditorGuiNativeBridge caches a custom Editor and drawer type.");
            }
            finally
            {
                GameDomain.UnloadCurrent();
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ReloadInProcess_Collects_AfterToolbarWindowBackendImguiHandlerAdded()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-alc-toolbar-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string prevProject = ProjectInfo.ProjectPath;
            string prevUnbound = ProjectInfo.UnboundDirectoryPath;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, "Library", "Unbound");
                Directory.CreateDirectory(ProjectInfo.UnboundDirectoryPath);
                MainView.Open();
                Assert.NotNull(Toolbar.get);

                string asmName = "AlcToolbarProbe_" + Guid.NewGuid().ToString("N");
                string dllPath = Path.Combine(tempDir, asmName + ".dll");
                byte[] bytes = CompileCollectibleAssembly(asmName, @"
using System;
using UnityEngine.UIElements;

public static class ToolbarExtenderProbe
{
    public static int Calls;
    public static void Attach(IMGUIContainer rootContainer)
    {
        rootContainer.onGUIHandler += OnGui;
        rootContainer.RegisterCallback<MouseDownEvent>(OnMouseDown);
    }
    static void OnGui() { Calls++; }
    static void OnMouseDown(MouseDownEvent e) { Calls++; }
}
");
                File.WriteAllBytes(dllPath, bytes);
                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    SourcePath = "Assets/ToolbarExtenderProbe.cs",
                    Editor = true,
                    Sources = new[] { "Assets/ToolbarExtenderProbe.cs" },
                };

                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);
                AttachToolbarWindowBackendProbe(asmName);

                bool collected = EditStartupDomainReload.ReloadInProcess(collectible: true);
                Assert.True(collected, "Collectible game domain must unload cleanly after a domain script appends to Toolbar.windowBackend's root IMGUIContainer.onGUIHandler.");

                // Control: the backend's built-in root IMGUIContainer stays attached with its engine handler intact.
                var backend = Assert.IsType<UnityEditor.UIElements.DefaultWindowBackend>(Toolbar.get.ExistingWindowBackend);
                Assert.NotNull(backend.RootImguiContainer);
                Assert.NotNull(backend.RootImguiContainer.hierarchy.parent);
                Assert.NotNull(backend.RootImguiContainer.onGUIHandler);
            }
            finally
            {
                GameDomain.UnloadCurrent();
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void AttachToolbarWindowBackendProbe(string asmName)
        {
            var vt = Assert.IsAssignableFrom<UnityEngine.UIElements.VisualElement>(Toolbar.get.windowBackend.visualTree);
            Assert.True(vt.hierarchy.childCount > 0);
            var rootImgui = Assert.IsType<UnityEngine.UIElements.IMGUIContainer>(vt.hierarchy[0]);
            var asm = GameDomain.Find(asmName);
            Assert.NotNull(asm);
            var probeType = asm.GetType("ToolbarExtenderProbe", throwOnError: true);
            probeType.GetMethod("Attach", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, new object[] { rootImgui });
        }

        [Fact]
        public void ReloadAfterScriptPathChange_ReusesUnchangedPluginResolvedCache()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-domain-cache-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string prevProject = ProjectInfo.ProjectPath;
            string prevUnbound = ProjectInfo.UnboundDirectoryPath;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, "Library", "Unbound");
                Directory.CreateDirectory(ProjectInfo.UnboundDirectoryPath);

                string pluginName = "UnchangedPlugin_" + Guid.NewGuid().ToString("N");
                string pluginDll = Path.Combine(tempDir, pluginName + ".dll");
                File.WriteAllBytes(pluginDll, CompileCollectibleAssembly(pluginName, "public static class PluginMarker { public static int Value => 7; }"));

                string scriptName = "RebuiltScript_" + Guid.NewGuid().ToString("N");
                string scriptDllV1 = Path.Combine(tempDir, scriptName + "_v1.dll");
                string scriptDllV2 = Path.Combine(tempDir, scriptName + "_v2.dll");
                File.WriteAllBytes(scriptDllV1, CompileCollectibleAssembly(scriptName, "public static class ScriptMarker { public static int Version => 1; }"));
                File.WriteAllBytes(scriptDllV2, CompileCollectibleAssembly(scriptName, "public static class ScriptMarker { public static int Version => 2; }"));

                // Control plugin that directly references the compiled script assembly.
                string depPluginName = "ScriptDepPlugin_" + Guid.NewGuid().ToString("N");
                string depPluginDll = Path.Combine(tempDir, depPluginName + ".dll");
                File.WriteAllBytes(depPluginDll, CompileCollectibleAssembly(
                    depPluginName,
                    "public static class DepPluginMarker { public static int ReadScriptVersion() => ScriptMarker.Version; }",
                    scriptDllV1));

                var v1List = new List<GameAssembly>
                {
                    new GameAssembly { Name = pluginName, Dll = pluginDll, PluginGuid = "11111111111111111111111111111111", SourcePath = "Assets/Plugins/UnchangedPlugin.dll" },
                    new GameAssembly { Name = depPluginName, Dll = depPluginDll, PluginGuid = "22222222222222222222222222222222", SourcePath = "Assets/Plugins/ScriptDepPlugin.dll" },
                    new GameAssembly { Name = scriptName, Dll = scriptDllV1, SourcePath = "Assets/ScriptMarker.cs", Sources = new[] { "Assets/ScriptMarker.cs" } },
                };
                var prevFilter = GameDomain.ImageFilter;
                int filterCalls = 0;
                GameDomain.ImageFilter = (bytes, pdb) => { System.Threading.Interlocked.Increment(ref filterCalls); return (bytes, pdb); };
                try
                {
                    GameDomain.Load(v1List, facadeDir: null, collectible: true);
                    var layoutField = typeof(GameDomain).GetField("s_LastLoadLayoutHash", BindingFlags.Static | BindingFlags.NonPublic);
                    var resolvedField = typeof(GameDomain).GetField("s_LastLoadResolved", BindingFlags.Static | BindingFlags.NonPublic);
                    Assert.NotNull(layoutField);
                    Assert.NotNull(resolvedField);
                    string layoutV1 = (string)layoutField!.GetValue(null);
                    Assert.False(string.IsNullOrEmpty(layoutV1));

                    // Incremental script edit moves the compiled script DLL to a new content-hashed path
                    // while leaving scriptDllV1 untouched on disk.
                    Assert.True(File.Exists(scriptDllV1));
                    filterCalls = 0;
                    var v2List = new List<GameAssembly>
                    {
                        new GameAssembly { Name = pluginName, Dll = pluginDll, PluginGuid = "11111111111111111111111111111111", SourcePath = "Assets/Plugins/UnchangedPlugin.dll" },
                        new GameAssembly { Name = depPluginName, Dll = depPluginDll, PluginGuid = "22222222222222222222222222222222", SourcePath = "Assets/Plugins/ScriptDepPlugin.dll" },
                        new GameAssembly { Name = scriptName, Dll = scriptDllV2, SourcePath = "Assets/ScriptMarker.cs", Sources = new[] { "Assets/ScriptMarker.cs" } },
                    };
                    bool collected = EditStartupDomainReload.ReloadInProcess(collectible: true, v2List);
                    Assert.True(collected);
                    string layoutV2 = (string)layoutField.GetValue(null);
                    Assert.Equal(layoutV1, layoutV2);
                    // Unrelated plugin reused its cache; rebuilt script + script-dependent plugin adapted (2 calls, not 3).
                    Assert.Equal(2, filterCalls);

                    var resolvedDict = (System.Collections.IDictionary)resolvedField!.GetValue(null)!;
                    var depEntry = resolvedDict[Path.GetFullPath(depPluginDll)];
                    Assert.NotNull(depEntry);
                    var depStamps = (List<(string FullPath, long Length, long LastWriteTicks)>)depEntry!.GetType()
                        .GetField("DependencyStamps", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(depEntry)!;
                    Assert.Contains(depStamps, s => string.Equals(s.FullPath, Path.GetFullPath(scriptDllV2), StringComparison.Ordinal));
                    Assert.DoesNotContain(depStamps, s => string.Equals(s.FullPath, Path.GetFullPath(scriptDllV1), StringComparison.Ordinal));

                    var reloadedScript = GameDomain.Find(scriptName);
                    Assert.NotNull(reloadedScript);
                    int ver = (int)reloadedScript.GetType("ScriptMarker", throwOnError: true)!.GetProperty("Version")!.GetValue(null)!;
                    Assert.Equal(2, ver);

                    // Control: adding a new script assembly changes the layout hash so plugin caches re-validate.
                    string extraName = "ExtraScript_" + Guid.NewGuid().ToString("N");
                    string extraDll = Path.Combine(tempDir, extraName + ".dll");
                    File.WriteAllBytes(extraDll, CompileCollectibleAssembly(extraName, "public static class ExtraMarker { }"));
                    var v3List = new List<GameAssembly>(v2List)
                    {
                        new GameAssembly { Name = extraName, Dll = extraDll, SourcePath = "Assets/ExtraMarker.cs", Sources = new[] { "Assets/ExtraMarker.cs" } },
                    };
                    EditStartupDomainReload.ReloadInProcess(collectible: true, v3List);
                    string layoutV3 = (string)layoutField.GetValue(null);
                    Assert.NotEqual(layoutV2, layoutV3);
                }
                finally
                {
                    GameDomain.ImageFilter = prevFilter;
                }
            }
            finally
            {
                GameDomain.UnloadCurrent();
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ReloadInProcess_Collects_AfterPluginMonoScriptCachedInAssetDatabaseObjects()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-alc-plugin-ms-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string prevProject = ProjectInfo.ProjectPath;
            string prevUnbound = ProjectInfo.UnboundDirectoryPath;
            const string pluginGuid = "44444444444444444444444444444444";
            const long scriptFileId = 11500000;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, "Library", "Unbound");
                Directory.CreateDirectory(ProjectInfo.UnboundDirectoryPath);

                string asmName = "AlcPluginMonoScript_" + Guid.NewGuid().ToString("N");
                string dllPath = Path.Combine(tempDir, asmName + ".dll");
                File.WriteAllBytes(dllPath, CompileCollectibleAssembly(asmName, @"
using UnityEngine;
public class PluginScriptProbe : MonoBehaviour { }
"));
                var gameAsm = new GameAssembly
                {
                    Name = asmName,
                    Dll = dllPath,
                    PluginGuid = pluginGuid,
                    SourcePath = "Assets/Plugins/PluginScriptProbe.dll",
                };
                GameDomain.Load(new List<GameAssembly> { gameAsm }, facadeDir: null, collectible: true);
                SeedPluginMonoScriptInObjectCache(asmName, pluginGuid, scriptFileId);

                bool collected = EditStartupDomainReload.ReloadInProcess(collectible: true);
                Assert.True(collected, "Collectible game domain must unload cleanly when a plugin MonoScript was cached directly in AssetDatabaseRuntime.s_Objects without a LoadedFile.");
            }
            finally
            {
                GameDomain.UnloadCurrent();
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SeedPluginMonoScriptInObjectCache(string asmName, string pluginGuid, long scriptFileId)
        {
            var asm = GameDomain.Find(asmName);
            Assert.NotNull(asm);
            var probeType = asm.GetType("PluginScriptProbe", throwOnError: true);
            var ms = MonoScript.ForPluginClass(probeType, pluginGuid, scriptFileId);
            Assert.NotNull(ms);
            Assert.Same(probeType, ms.GetClass());
            AssetDatabaseRuntime.SetCachedObjectForTests(pluginGuid, scriptFileId, ms);
        }

        [Fact]
        public void ReloadInProcess_Collects_AfterBclWrappedCallbackPostedToDomainSynchronizationContext()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-domain-sync-ctx-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string prevProject = ProjectInfo.ProjectPath;
            string prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevSync = System.Threading.SynchronizationContext.Current;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, "Library", "Unbound");
                Directory.CreateDirectory(ProjectInfo.UnboundDirectoryPath);
                string asmName = "DomainSyncCtxProbe_" + Guid.NewGuid().ToString("N");
                string dllPath = Path.Combine(tempDir, asmName + ".dll");
                File.WriteAllBytes(dllPath, CompileCollectibleAssembly(asmName, @"
using System;
public sealed class SyncCtxProbeTarget
{
    public static int Invocations;
    public void OnDone(object sender, EventArgs e) => Invocations++;
}
"));

                GameDomain.Load(new List<GameAssembly>
                {
                    new GameAssembly { Name = asmName, Dll = dllPath },
                }, facadeDir: null, collectible: true);

                MainThreadContext.Instance.InstallCurrentDomainContext(force: true);
                var capturedDomain1Sync = System.Threading.SynchronizationContext.Current;
                Assert.NotNull(capturedDomain1Sync);
                Assert.NotSame(MainThreadContext.Instance, capturedDomain1Sync);

                int hostRuns = 0;
                MainThreadContext.Instance.Post(_ => hostRuns++, null);

                int bclWrapperRuns = 0;
                PostBclWrappedDomainCallback(asmName, capturedDomain1Sync, () => bclWrapperRuns++);

                bool collected = EditStartupDomainReload.ReloadInProcess(collectible: true);
                Assert.True(collected, "Collectible game domain must unload cleanly when a BCL wrapper (such as WebClient/AsyncOperation) queued a callback via the domain SynchronizationContext.");

                // A late post to the disposed Domain 1 SynchronizationContext must be dropped.
                int lateRuns = 0;
                capturedDomain1Sync.Post(_ => lateRuns++, null);

                // The reloaded domain gets a fresh SynchronizationContext and engine-internal
                // generation-0 posts on MainThreadContext.Instance still execute.
                var domain2Sync = System.Threading.SynchronizationContext.Current;
                Assert.NotNull(domain2Sync);
                Assert.NotSame(capturedDomain1Sync, domain2Sync);
                int domain2Runs = 0;
                domain2Sync.Post(_ => domain2Runs++, null);

                MainThreadContext.Instance.RunPending();
                Assert.Equal(1, hostRuns);
                Assert.Equal(0, bclWrapperRuns);
                Assert.Equal(0, lateRuns);
                Assert.Equal(1, domain2Runs);
            }
            finally
            {
                System.Threading.SynchronizationContext.SetSynchronizationContext(prevSync);
                GameDomain.UnloadCurrent();
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        sealed class HostAsyncWrapper
        {
            public event EventHandler Completed;
            readonly Action m_OnDispatch;
            public HostAsyncWrapper(Action onDispatch) => m_OnDispatch = onDispatch;
            public void Dispatch(object state)
            {
                m_OnDispatch?.Invoke();
                Completed?.Invoke(this, EventArgs.Empty);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void PostBclWrappedDomainCallback(string asmName, System.Threading.SynchronizationContext domainSync, Action onDispatch)
        {
            var asm = GameDomain.Find(asmName);
            Assert.NotNull(asm);
            var targetType = asm.GetType("SyncCtxProbeTarget", throwOnError: true);
            var target = Activator.CreateInstance(targetType);
            var handler = (EventHandler)Delegate.CreateDelegate(
                typeof(EventHandler), target, targetType.GetMethod("OnDone", BindingFlags.Public | BindingFlags.Instance));
            var wrapper = new HostAsyncWrapper(onDispatch);
            wrapper.Completed += handler;
            // SendOrPostCallback targets HostAsyncWrapper (non-domain type), matching
            // System.Net.WebClient / AsyncOperation posting its own completion method while
            // transitively holding a domain event handler.
            domainSync.Post(wrapper.Dispatch, null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SeedEditorGuiBridgeCustomEditor(string asmName)
        {
            var asm = GameDomain.Find(asmName);
            Assert.NotNull(asm);
            var behaviourType = asm.GetType("GuiBridgeProbeBehaviour", throwOnError: true);
            var go = new GameObject("GuiBridgeProbeGo");
            var comp = go.AddComponent(behaviourType);
            try
            {
                byte[] bytes = Unbound.Host.EditorGuiNativeBridge.ReadInspectorCustomGuiBytesForTests(comp.GetInstanceID());
                Assert.NotEmpty(bytes);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        sealed class CapturingLogHandler : ILogHandler
        {
            internal readonly List<string> Warnings = new List<string>();
            internal readonly List<Exception> Exceptions = new List<Exception>();
            public void LogFormat(LogType logType, Object context, string format, params object[] args)
            {
                if (logType == LogType.Warning) Warnings.Add(args.Length == 0 ? format : string.Format(format, args));
            }
            public void LogException(Exception exception, Object context) => Exceptions.Add(exception);
        }

        sealed class CapturingErrorLogHandler : ILogHandler
        {
            internal readonly List<string> Errors = new List<string>();
            public void LogFormat(LogType logType, Object context, string format, params object[] args)
            {
                if (logType == LogType.Error) Errors.Add(args.Length == 0 ? format : string.Format(format, args));
            }
            public void LogException(Exception exception, Object context) => Errors.Add(exception.ToString());
        }

        sealed class FourArgPostprocessor : AssetPostprocessor
        {
            static void OnPostprocessAllAssets(string[] i, string[] d, string[] m, string[] mf) { }
        }

        sealed class FiveArgPostprocessor : AssetPostprocessor
        {
            static void OnPostprocessAllAssets(string[] i, string[] d, string[] m, string[] mf, bool r) { }
        }
    }

    public sealed class ShadowProbeType { }
}
