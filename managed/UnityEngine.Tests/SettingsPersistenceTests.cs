using System;
using System.Collections.Generic;
using System.IO;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection("Serial")]
    public sealed class SettingsPersistenceTests
    {
        sealed class CaptureLogs : ILogHandler
        {
            public readonly List<(LogType Type, string Message)> Entries = new List<(LogType, string)>();
            public void LogFormat(LogType logType, Object context, string format, params object[] args)
                => Entries.Add((logType, args == null || args.Length == 0 ? format : string.Format(format, args)));
            public void LogException(Exception exception, Object context)
                => Entries.Add((LogType.Exception, exception.Message));
        }

        static string Repo()
        {
            var dir = AppContext.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "Cargo.toml")))
                dir = Path.GetDirectoryName(dir);
            return dir ?? throw new InvalidOperationException("Could not locate repo root.");
        }

        static string CreateProjectCopy()
        {
            var root = Path.Combine(Path.GetTempPath(), "unbound-settings-persist-" + Guid.NewGuid().ToString("N"));
            var ps = Path.Combine(root, "ProjectSettings");
            Directory.CreateDirectory(ps);
            var src = Path.Combine(Repo(), "tests", "projects", "scenesave", "ProjectSettings");
            foreach (var name in new[] { "VersionControlSettings.asset", "EditorSettings.asset", "ProjectSettings.asset", "EditorBuildSettings.asset" })
                File.Copy(Path.Combine(src, name), Path.Combine(ps, name));
            return root;
        }

        [Fact]
        public void VersionControlEditorAndPlayerSettingsPersistInEditModeAndFollowPlayModeRules()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            var root = CreateProjectCopy();
            var beforeProject = ProjectInfo.ProjectPath;
            bool beforePlaying = EditorSession.IsPlaying;
            try
            {
                ProjectInfo.ProjectPath = root;
                EditorSession.IsPlaying = false;
                SettingsAssets.Reset();

                var vcsPath = Path.Combine(root, "ProjectSettings", "VersionControlSettings.asset");
                var esPath = Path.Combine(root, "ProjectSettings", "EditorSettings.asset");
                var psPath = Path.Combine(root, "ProjectSettings", "ProjectSettings.asset");

                // 1. VersionControlSettings.mode validation and Edit-mode persistence
                Assert.Equal("Visible Meta Files", VersionControlSettings.mode);
                foreach (var bad in new[] { null, "", "Generic", "Auto detect", "NoSuchMode", "hidden meta files", "PlasticSCM" })
                {
                    VersionControlSettings.mode = bad;
                    Assert.Equal("Visible Meta Files", VersionControlSettings.mode);
                }
                Assert.Empty(SettingsAssets.Unsaved());

                VersionControlSettings.mode = "Hidden Meta Files";
                Assert.Equal("Hidden Meta Files", VersionControlSettings.mode);
                Assert.Contains("m_Mode: Visible Meta Files", File.ReadAllText(vcsPath));
                AssetDatabase.SaveAssets();
                Assert.Contains("m_Mode: Hidden Meta Files", File.ReadAllText(vcsPath));

#pragma warning disable CS0618
                EditorSettings.externalVersionControl = "Perforce";
                Assert.Equal("Perforce", VersionControlSettings.mode);
                Assert.Equal("Perforce", EditorSettings.externalVersionControl);
                Assert.Throws<NotSupportedException>(() => AssetDatabase.SaveAssets());
                EditorSettings.externalVersionControl = "Visible Meta Files";
                Assert.Equal("Visible Meta Files", VersionControlSettings.mode);
#pragma warning restore CS0618
                AssetDatabase.SaveAssets();
                Assert.Contains("m_Mode: Visible Meta Files", File.ReadAllText(vcsPath));

                var vcsSo = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/VersionControlSettings.asset")[0]);
                vcsSo.FindProperty("m_Mode").stringValue = "Hidden Meta Files";
                Assert.True(vcsSo.ApplyModifiedProperties());
                Assert.Equal("Hidden Meta Files", VersionControlSettings.mode);
                AssetDatabase.SaveAssets();
                Assert.Contains("m_Mode: Hidden Meta Files", File.ReadAllText(vcsPath));
                VersionControlSettings.mode = "Visible Meta Files";
                AssetDatabase.SaveAssets();

                // 2. EditorSettings unified enterPlayModeOptionsEnabled + cached fields persistence
                Assert.False(EditorSettings.enterPlayModeOptionsEnabled);
                Assert.Equal(EnterPlayModeOptions.None, EditorSettings.enterPlayModeOptions);
                Assert.True(EditorSettings.forceAssetUnloadAndGCOnSceneLoad);
                Assert.False(EditorSettings.inspectorUseIMGUIDefaultInspector);

                EditorSettings.enterPlayModeOptionsEnabled = true;
                Assert.True(EditorSettings.enterPlayModeOptionsEnabled);
                Assert.Equal(EnterPlayModeOptions.DisableDomainReload | EnterPlayModeOptions.DisableSceneReload, EditorSettings.enterPlayModeOptions);

                EditorSettings.enterPlayModeOptionsEnabled = false;
                Assert.False(EditorSettings.enterPlayModeOptionsEnabled);
                Assert.Equal(EnterPlayModeOptions.None, EditorSettings.enterPlayModeOptions);

                EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
                Assert.True(EditorSettings.enterPlayModeOptionsEnabled);
                EditorSettings.enterPlayModeOptionsEnabled = true;
                Assert.Equal(EnterPlayModeOptions.DisableDomainReload, EditorSettings.enterPlayModeOptions);

                EditorSettings.forceAssetUnloadAndGCOnSceneLoad = false;
                EditorSettings.inspectorUseIMGUIDefaultInspector = true;
                AssetDatabase.SaveAssets();
                var savedEs = File.ReadAllText(esPath);
                Assert.Contains("m_EnterPlayModeOptionsEnabled: 1", savedEs);
                Assert.Contains("m_EnterPlayModeOptions: 1", savedEs);
                Assert.Contains("m_ForceAssetUnloadAndGCOnSceneLoad: 0", savedEs);
                Assert.Contains("m_InspectorUseIMGUIDefaultInspector: 1", savedEs);

                var esSo = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/EditorSettings.asset")[0]);
                esSo.FindProperty("m_EnterPlayModeOptionsEnabled").boolValue = false;
                esSo.FindProperty("m_EnterPlayModeOptions").intValue = (int)EnterPlayModeOptions.DisableSceneReload;
                Assert.True(esSo.ApplyModifiedProperties());
                Assert.True(EditorSettings.enterPlayModeOptionsEnabled);
                Assert.Equal(EnterPlayModeOptions.DisableSceneReload, EditorSettings.enterPlayModeOptions);
                AssetDatabase.SaveAssets();

                // 3. PlayerSettings properties + Application.runInBackground persistence
                Assert.False(PlayerSettings.runInBackground);
                Assert.False(Application.runInBackground);
                Assert.Equal(1920, PlayerSettings.defaultScreenWidth);
                Assert.Equal(1080, PlayerSettings.defaultScreenHeight);
                Assert.False(PlayerSettings.allowUnsafeCode);
                Assert.True(PlayerSettings.stripEngineCode);

                PlayerSettings.runInBackground = true;
                Assert.True(Application.runInBackground);
                PlayerSettings.defaultScreenWidth = -10;
                PlayerSettings.defaultScreenHeight = 0;
                Assert.Equal(-10, PlayerSettings.defaultScreenWidth);
                Assert.Equal(0, PlayerSettings.defaultScreenHeight);
                PlayerSettings.defaultScreenWidth = 1280;
                PlayerSettings.defaultScreenHeight = 720;
                PlayerSettings.allowUnsafeCode = true;
                PlayerSettings.stripEngineCode = false;
                AssetDatabase.SaveAssets();
                var savedPs = File.ReadAllText(psPath);
                Assert.Contains("runInBackground: 1", savedPs);
                Assert.Contains("defaultScreenWidth: 1280", savedPs);
                Assert.Contains("defaultScreenHeight: 720", savedPs);
                Assert.Contains("allowUnsafeCode: 1", savedPs);
                Assert.Contains("stripEngineCode: 0", savedPs);

                var psSo = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/ProjectSettings.asset")[0]);
                psSo.FindProperty("runInBackground").boolValue = false;
                psSo.FindProperty("defaultScreenWidth").intValue = 800;
                Assert.True(psSo.ApplyModifiedProperties());
                Assert.False(PlayerSettings.runInBackground);
                Assert.False(Application.runInBackground);
                Assert.Equal(800, PlayerSettings.defaultScreenWidth);
                AssetDatabase.SaveAssets();

                Application.runInBackground = true;
                Assert.True(PlayerSettings.runInBackground);
                AssetDatabase.SaveAssets();
                Assert.Contains("runInBackground: 1", File.ReadAllText(psPath));

                // 4. Play mode: SaveAssets & quit while playing write nothing; exiting Play mode
                // writes VersionControlSettings and EditorSettings, NOT ProjectSettings.
                EditorSession.IsPlaying = true;
                var vcsBeforePlay = File.ReadAllText(vcsPath);
                var esBeforePlay = File.ReadAllText(esPath);
                var psBeforePlay = File.ReadAllText(psPath);

                VersionControlSettings.mode = "Hidden Meta Files";
                EditorSettings.forceAssetUnloadAndGCOnSceneLoad = true;
                PlayerSettings.defaultScreenWidth = 640;
                PlayerSettings.runInBackground = false;
                AssetDatabase.SaveAssets();
                SettingsAssets.SaveOnQuit();
                Assert.Equal(vcsBeforePlay, File.ReadAllText(vcsPath));
                Assert.Equal(esBeforePlay, File.ReadAllText(esPath));
                Assert.Equal(psBeforePlay, File.ReadAllText(psPath));

                EditorSession.IsPlaying = false;
                SettingsAssets.RevertPlayModeEdits();
                Assert.Equal(800, PlayerSettings.defaultScreenWidth);
                Assert.True(PlayerSettings.runInBackground);
                SettingsAssets.SaveOnQuit();
                Assert.Contains("m_Mode: Hidden Meta Files", File.ReadAllText(vcsPath));
                Assert.Contains("m_ForceAssetUnloadAndGCOnSceneLoad: 1", File.ReadAllText(esPath));
                Assert.Equal(psBeforePlay, File.ReadAllText(psPath));

                // 5. Dirty-then-reverted Edit-mode settings stay in Unsaved() (preserving OnWillSaveAssets semantics).
                PlayerSettings.runInBackground = false;
                PlayerSettings.runInBackground = true;
                Assert.Contains(SettingsAssets.Unsaved(), f => f.Name == "ProjectSettings");
                AssetDatabase.SaveAssets();
                Assert.Empty(SettingsAssets.Unsaved());
            }
            finally
            {
                ProjectInfo.ProjectPath = beforeProject;
                EditorSession.IsPlaying = beforePlaying;
                SettingsAssets.Reset();
                Directory.Delete(root, true);
            }
        }

        [Fact]
        public void PlayModeExitPathMixedBuildSettingsSerializedObjectAndSiblingCachesStayConsistent()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            var root = CreateProjectCopy();
            var beforeProject = ProjectInfo.ProjectPath;
            bool beforePlaying = EditorSession.IsPlaying;
            Texture2D tmpTex = null;
            try
            {
                ProjectInfo.ProjectPath = root;
                EditorSession.IsPlaying = false;
                SettingsAssets.Reset();

                var ebsPath = Path.Combine(root, "ProjectSettings", "EditorBuildSettings.asset");
                var esPath = Path.Combine(root, "ProjectSettings", "EditorSettings.asset");
                var psPath = Path.Combine(root, "ProjectSettings", "ProjectSettings.asset");
                var psBeforePlay = File.ReadAllText(psPath);
                var preMinSdk = PlayerSettings.Android.minSdkVersion;
                var preIosVer = PlayerSettings.iOS.targetOSVersionString;
                var preCode = PlayerSettings.Android.bundleVersionCode;
                var preIosBuild = PlayerSettings.iOS.buildNumber;
                var preRunInBg = Application.runInBackground;

                EditorSession.IsPlaying = true;

                // Mixed non-kept then kept edit on EditorBuildSettings must keep scenes on exit (not clobbered by PrePlayText).
                EditorBuildSettings.UseParallelAssetBundleBuilding = true;
                EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene { path = "Assets/Scenes/Base.unity", enabled = true } };

                // Play-mode SerializedObject edit on ProjectSettings must revert and stay clean; on EditorSettings it must persist.
                var psObj = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/ProjectSettings.asset")[0];
                EditorUtility.ClearDirty(psObj);
                var psSo = new SerializedObject(psObj);
                psSo.FindProperty("defaultScreenWidth").intValue = 640;
                psSo.FindProperty("runInBackground").boolValue = !preRunInBg;
                Assert.True(psSo.ApplyModifiedProperties());
                Assert.False(EditorUtility.IsDirty(psObj));
                Assert.Equal(640, PlayerSettings.defaultScreenWidth);
                Assert.Equal(!preRunInBg, Application.runInBackground);

                var esObj = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/EditorSettings.asset")[0];
                EditorUtility.ClearDirty(esObj);
                var esSo = new SerializedObject(esObj);
                esSo.FindProperty("m_ForceAssetUnloadAndGCOnSceneLoad").boolValue = false;
                Assert.True(esSo.ApplyModifiedProperties());
                Assert.True(EditorUtility.IsDirty(esObj));

                // Sibling PlayerSettings static caches (including defines & activeInputHandler) mutated in Play mode must revert when EndLeavingPlayMode runs.
                var preDefines = PlayerSettings.GetScriptingDefineSymbols(UnityEditor.Build.NamedBuildTarget.Standalone);
                try { PlayerSettings.SetScriptingDefineSymbols(UnityEditor.Build.NamedBuildTarget.Standalone, "PLAY_ONLY_DEFINE"); }
                catch (InvalidOperationException) when (!Native.IsReady) { }
                Assert.Equal("PLAY_ONLY_DEFINE", PlayerSettings.GetScriptingDefineSymbols(UnityEditor.Build.NamedBuildTarget.Standalone));

                var psDirectSo = PlayerSettings.GetSerializedObject();
                var preInputHandler = psDirectSo.FindProperty("activeInputHandler").intValue;
                psDirectSo.FindProperty("activeInputHandler").intValue = preInputHandler == 2 ? 1 : 2;
                Assert.True(psDirectSo.ApplyModifiedProperties());
                Assert.Equal(preInputHandler == 2 ? 1 : 2, PlayerSettings.s_ActiveInputHandler);

                PlayerSettings.Android.minSdkVersion = AndroidSdkVersions.AndroidApiLevel30;
                PlayerSettings.iOS.targetOSVersionString = "17.0";
                PlayerSettings.Android.bundleVersionCode = 99;
                PlayerSettings.iOS.buildNumber = "42";
                tmpTex = new Texture2D(1, 1);
                PlayerSettings.SetPreloadedAssets(new Object[] { tmpTex });

                // EndLeavingPlayMode (used by both ExitPlayMode and PlayerLoopDriver.FinishQuit) reverts non-kept settings.
                EditorSession.EndLeavingPlayMode();
                Assert.False(EditorSession.IsPlaying);
                Assert.False(EditorUtility.IsDirty(psObj));
                Assert.Equal(1920, PlayerSettings.defaultScreenWidth);
                Assert.Equal(preRunInBg, Application.runInBackground);
                Assert.Equal(preRunInBg, PlayerSettings.runInBackground);
                Assert.Equal(preDefines, PlayerSettings.GetScriptingDefineSymbols(UnityEditor.Build.NamedBuildTarget.Standalone));
                Assert.Equal(preInputHandler, PlayerSettings.s_ActiveInputHandler);
                Assert.Equal(preMinSdk, PlayerSettings.Android.minSdkVersion);
                Assert.Equal(preIosVer, PlayerSettings.iOS.targetOSVersionString);
                Assert.Equal(preCode, PlayerSettings.Android.bundleVersionCode);
                Assert.Equal(preIosBuild, PlayerSettings.iOS.buildNumber);
                Assert.Empty(PlayerSettings.GetPreloadedAssets());

                SettingsAssets.SaveOnQuit();
                Assert.Equal(psBeforePlay, File.ReadAllText(psPath));
                Assert.Contains("Assets/Scenes/Base.unity", File.ReadAllText(ebsPath));
                Assert.Contains("m_ForceAssetUnloadAndGCOnSceneLoad: 0", File.ReadAllText(esPath));

                // Standalone non-kept EditorBuildSettings edit in Play mode reverts both file and cached getter on exit,
                // and Edit-mode SerializedObject edit on EditorBuildSettings invalidates the cached getter.
                bool preParallel = EditorBuildSettings.UseParallelAssetBundleBuilding;
                EditorSession.IsPlaying = true;
                EditorBuildSettings.UseParallelAssetBundleBuilding = !preParallel;
                Assert.Equal(!preParallel, EditorBuildSettings.UseParallelAssetBundleBuilding);
                EditorSession.EndLeavingPlayMode();
                Assert.Equal(preParallel, EditorBuildSettings.UseParallelAssetBundleBuilding);

                var ebsObj = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/EditorBuildSettings.asset")[0];
                var ebsSo = new SerializedObject(ebsObj);
                ebsSo.FindProperty("m_UseUCBPForAssetBundles").boolValue = !preParallel;
                Assert.True(ebsSo.ApplyModifiedProperties());
                Assert.Equal(!preParallel, EditorBuildSettings.UseParallelAssetBundleBuilding);

                // When ProjectSettings.asset omits activeInputHandler, Play-mode edit must revert s_ActiveInputHandler to default 0.
                var psLines = new List<string>(File.ReadAllLines(psPath));
                psLines.RemoveAll(l => l.TrimStart().StartsWith("activeInputHandler:", StringComparison.Ordinal));
                File.WriteAllLines(psPath, psLines);
                SettingsAssets.Reset();
                EditorSession.IsPlaying = true;
                var psOmittedSo = PlayerSettings.GetSerializedObject();
                psOmittedSo.FindProperty("activeInputHandler").intValue = 2;
                Assert.True(psOmittedSo.ApplyModifiedProperties());
                Assert.Equal(2, PlayerSettings.s_ActiveInputHandler);
                EditorSession.EndLeavingPlayMode();
                Assert.Equal(0, PlayerSettings.s_ActiveInputHandler);

                // SettingsAssets.Reset() clears both s_ActiveInputHandler and s_PreloadedRefs.
                PlayerSettings.s_ActiveInputHandler = 2;
                var preloadedRefsField = typeof(PlayerSettings).GetField("s_PreloadedRefs", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                var preloadedRefs = (List<(string Guid, long FileId)>)preloadedRefsField.GetValue(null);
                preloadedRefs.Add(("11111111111111111111111111111111", 2100000));
                SettingsAssets.Reset();
                Assert.Equal(0, PlayerSettings.s_ActiveInputHandler);
                Assert.Empty(preloadedRefs);
            }
            finally
            {
                if (tmpTex != null) Object.DestroyImmediate(tmpTex);
                ProjectInfo.ProjectPath = beforeProject;
                EditorSession.IsPlaying = beforePlaying;
                SettingsAssets.Reset();
                Directory.Delete(root, true);
            }
        }

        [Fact]
        public void MissingSettingsAssetsAndUnmeasuredReleaseKeepLoudNoticesAndFallbacks()
        {
            var emptyDir = Path.Combine(Path.GetTempPath(), "unbound-settings-empty-" + Guid.NewGuid().ToString("N"));
            var populatedDir = CreateProjectCopy();
            Directory.CreateDirectory(emptyDir);
            var beforeProject = ProjectInfo.ProjectPath;
            bool beforePlaying = EditorSession.IsPlaying;
            var prevHandler = Debug.unityLogger.logHandler;
            var logs = new CaptureLogs();
            Debug.unityLogger.logHandler = logs;
            try
            {
                using (TestRelease.Pin(TestRelease.Measured))
                {
                    ProjectInfo.ProjectPath = emptyDir;
                    EditorSession.IsPlaying = false;
                    SettingsAssets.Reset();

                    string[] keys =
                    {
                        "UnityEditor.VersionControlSettings.mode",
                        "UnityEditor.EditorSettings.m_EnterPlayModeOptions",
                        "UnityEditor.EditorSettings.m_ForceAssetUnloadAndGCOnSceneLoad",
                        "UnityEditor.EditorSettings.m_InspectorUseIMGUIDefaultInspector",
                        "UnityEditor.PlayerSettings.runInBackground",
                        "UnityEditor.PlayerSettings.defaultScreenWidth",
                        "UnityEditor.PlayerSettings.defaultScreenHeight",
                        "UnityEditor.PlayerSettings.allowUnsafeCode",
                        "UnityEditor.PlayerSettings.stripEngineCode",
                    };
                    foreach (var k in keys) Stubs.Forget(k);

                    VersionControlSettings.mode = "Hidden Meta Files";
                    Assert.Equal("Hidden Meta Files", VersionControlSettings.mode);
                    EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
                    Assert.Equal(EnterPlayModeOptions.DisableDomainReload, EditorSettings.enterPlayModeOptions);
                    EditorSettings.forceAssetUnloadAndGCOnSceneLoad = false;
                    Assert.False(EditorSettings.forceAssetUnloadAndGCOnSceneLoad);
                    EditorSettings.inspectorUseIMGUIDefaultInspector = true;
                    Assert.True(EditorSettings.inspectorUseIMGUIDefaultInspector);
                    PlayerSettings.runInBackground = false;
                    Assert.False(PlayerSettings.runInBackground);
                    PlayerSettings.defaultScreenWidth = 1000;
                    Assert.Equal(1000, PlayerSettings.defaultScreenWidth);
                    PlayerSettings.defaultScreenHeight = 500;
                    Assert.Equal(500, PlayerSettings.defaultScreenHeight);
                    PlayerSettings.allowUnsafeCode = true;
                    Assert.True(PlayerSettings.allowUnsafeCode);
                    PlayerSettings.stripEngineCode = true;
                    Assert.True(PlayerSettings.stripEngineCode);

                    foreach (var k in keys)
                        Assert.Contains(logs.Entries, e => e.Message.Contains(k, StringComparison.Ordinal));
                }

                // Unmeasured release: all newly persisted setters report loudly via Stubs.Ignored,
                // keep values for the session without writing files, and enterPlayModeOptionsEnabled
                // stays independent from enterPlayModeOptions.
                using (TestRelease.Pin(TestRelease.Unmeasured))
                {
                    ProjectInfo.ProjectPath = populatedDir;
                    EditorSession.IsPlaying = false;
                    SettingsAssets.Reset();
                    logs.Entries.Clear();
                    string[] unmeasuredKeys =
                    {
                        "UnityEditor.VersionControlSettings.mode setter",
                        "UnityEditor.EditorSettings.m_InspectorUseIMGUIDefaultInspector",
                        "UnityEditor.EditorSettings.enterPlayModeOptionsEnabled",
                        "UnityEditor.EditorSettings.m_EnterPlayModeOptions",
                        "UnityEditor.EditorSettings.m_ForceAssetUnloadAndGCOnSceneLoad",
                        "UnityEditor.PlayerSettings.runInBackground",
                        "UnityEditor.PlayerSettings.defaultScreenWidth",
                        "UnityEditor.PlayerSettings.defaultScreenHeight",
                        "UnityEditor.PlayerSettings.allowUnsafeCode",
                        "UnityEditor.PlayerSettings.stripEngineCode",
                    };
                    foreach (var k in unmeasuredKeys) Stubs.Forget(k);

                    var vcsPath = Path.Combine(populatedDir, "ProjectSettings", "VersionControlSettings.asset");
                    var esPath = Path.Combine(populatedDir, "ProjectSettings", "EditorSettings.asset");
                    var psPath = Path.Combine(populatedDir, "ProjectSettings", "ProjectSettings.asset");
                    var vcsOrig = File.ReadAllText(vcsPath);
                    var esOrig = File.ReadAllText(esPath);
                    var psOrig = File.ReadAllText(psPath);

                    VersionControlSettings.mode = "Hidden Meta Files";
                    EditorSettings.inspectorUseIMGUIDefaultInspector = true;
                    EditorSettings.enterPlayModeOptionsEnabled = false;
                    EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
                    EditorSettings.forceAssetUnloadAndGCOnSceneLoad = false;
                    Assert.False(EditorSettings.enterPlayModeOptionsEnabled);
                    Assert.Equal(EnterPlayModeOptions.DisableDomainReload, EditorSettings.enterPlayModeOptions);

                    PlayerSettings.runInBackground = true;
                    PlayerSettings.defaultScreenWidth = 640;
                    PlayerSettings.defaultScreenHeight = 480;
                    PlayerSettings.allowUnsafeCode = true;
                    PlayerSettings.stripEngineCode = true;
                    Assert.Equal(640, PlayerSettings.defaultScreenWidth);

                    foreach (var k in unmeasuredKeys)
                        Assert.Contains(logs.Entries, e => e.Message.Contains(k, StringComparison.Ordinal));

                    AssetDatabase.SaveAssets();
                    Assert.Equal(vcsOrig, File.ReadAllText(vcsPath));
                    Assert.Equal(esOrig, File.ReadAllText(esPath));
                    Assert.Equal(psOrig, File.ReadAllText(psPath));
                }
            }
            finally
            {
                Debug.unityLogger.logHandler = prevHandler;
                ProjectInfo.ProjectPath = beforeProject;
                EditorSession.IsPlaying = beforePlaying;
                SettingsAssets.Reset();
                Directory.Delete(emptyDir, true);
                Directory.Delete(populatedDir, true);
            }
        }

        [Fact]
        public void RepeatedSameValueRunInBackgroundIsNoOpAndPreservesCaches()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            var root = CreateProjectCopy();
            var beforeProject = ProjectInfo.ProjectPath;
            bool beforePlaying = EditorSession.IsPlaying;
            try
            {
                ProjectInfo.ProjectPath = root;
                EditorSession.IsPlaying = false;
                SettingsAssets.Reset();

                // Initial value in CreateProjectCopy is runInBackground: 0 (false).
                Assert.False(Application.runInBackground);
                // Setting the same value does not dirty ProjectSettings or trigger edits.
                Application.runInBackground = false;
                Assert.Empty(SettingsAssets.Unsaved());

                // Changing the value persists and updates ProjectSettings.
                Application.runInBackground = true;
                Assert.True(Application.runInBackground);
                Assert.True(PlayerSettings.runInBackground);
                Assert.Contains(SettingsAssets.Unsaved(), f => f.Name == "ProjectSettings");
                AssetDatabase.SaveAssets();
                Assert.Empty(SettingsAssets.Unsaved());

                // Repeated same-value writes in Play mode do not re-dirty or allocate per call.
                EditorSession.IsPlaying = true;
                _ = ProjectSettingsText.Text("runInBackground", "0");
                long beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 64; i++)
                {
                    Application.runInBackground = true;
                    _ = ProjectSettingsText.Text("runInBackground", "0");
                }
                long deltaAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeAlloc;
                Assert.Equal(0L, deltaAlloc);
                Assert.Empty(SettingsAssets.Unsaved());

                // External SerializedObject edit still invalidates and syncs the cached value.
                EditorSession.IsPlaying = false;
                var psSo = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/ProjectSettings.asset")[0]);
                psSo.FindProperty("runInBackground").boolValue = false;
                Assert.True(psSo.ApplyModifiedProperties());
                Assert.False(Application.runInBackground);
                Application.runInBackground = true;
                Assert.True(Application.runInBackground);
                Assert.True(PlayerSettings.runInBackground);
            }
            finally
            {
                ProjectInfo.ProjectPath = beforeProject;
                EditorSession.IsPlaying = beforePlaying;
                SettingsAssets.Reset();
                Directory.Delete(root, true);
            }
        }

        [Fact]
        public void PlayerSettingsGetSerializedObjectExposesFullTypeTreeAndEnumValueIndex()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            var root = CreateProjectCopy();
            var beforeProject = ProjectInfo.ProjectPath;
            bool beforePlaying = EditorSession.IsPlaying;
            try
            {
                // Seed iOSLaunchScreenType: 1 (ImageAndBackgroundRelative) in ProjectSettings.asset.
                var psPath = Path.Combine(root, "ProjectSettings", "ProjectSettings.asset");
                var text = File.ReadAllText(psPath);
                if (!text.Contains("iOSLaunchScreenType:", StringComparison.Ordinal))
                    text = text.TrimEnd() + "\n  iOSLaunchScreenType: 1\n";
                else
                    text = System.Text.RegularExpressions.Regex.Replace(text, @"iOSLaunchScreenType:\s*\d+", "iOSLaunchScreenType: 1");
                File.WriteAllText(psPath, text);

                ProjectInfo.ProjectPath = root;
                EditorSession.IsPlaying = false;
                SettingsAssets.Reset();

                using var so = PlayerSettings.GetSerializedObject();
                var launchType = so.FindProperty("iOSLaunchScreenType");
                Assert.NotNull(launchType);
                Assert.Equal(SerializedPropertyType.Enum, launchType.propertyType);
                Assert.Equal((int)iOSLaunchScreenType.ImageAndBackgroundRelative, launchType.enumValueIndex);
                Assert.Equal(1, launchType.enumValueFlag);
                Assert.Empty(launchType.enumNames);
                Assert.Empty(launchType.enumDisplayNames);

                // Round-trip write through enumValueIndex persists the exact integer enum value (not Int32.MaxValue).
                launchType.enumValueIndex = (int)iOSLaunchScreenType.ImageAndBackgroundConstant;
                Assert.True(so.ApplyModifiedProperties());
                Assert.Equal((int)iOSLaunchScreenType.ImageAndBackgroundConstant, launchType.enumValueIndex);
                AssetDatabase.SaveAssets();
                Assert.Contains("iOSLaunchScreenType: 4", File.ReadAllText(psPath));

                // Object reference splash slot on the same PlayerSettings SerializedObject is also present.
                var portrait = so.FindProperty("iOSLaunchScreenPortrait");
                Assert.NotNull(portrait);
                Assert.Equal(SerializedPropertyType.ObjectReference, portrait.propertyType);

                // Control: without a project on disk, GetSerializedObject falls back cleanly to PlayerSettings.Project.
                ProjectInfo.ProjectPath = null;
                SettingsAssets.Reset();
                using var fallbackSo = PlayerSettings.GetSerializedObject();
                Assert.NotNull(fallbackSo.FindProperty("activeInputHandler"));
            }
            finally
            {
                ProjectInfo.ProjectPath = beforeProject;
                EditorSession.IsPlaying = beforePlaying;
                SettingsAssets.Reset();
                Directory.Delete(root, true);
            }
        }
    }
}
