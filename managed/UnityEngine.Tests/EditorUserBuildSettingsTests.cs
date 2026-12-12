using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Serial")]
    public class EditorUserBuildSettingsTests
    {
        const BindingFlags k_AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        static int StubHits(string member) =>
            Stubs.HitReport().FirstOrDefault(h => h.Key == member).Value;

        sealed class WarningCapture : ILogHandler
        {
            public readonly List<(LogType Type, string Message)> Entries = new List<(LogType, string)>();
            public void LogFormat(LogType logType, Object context, string format, params object[] args) =>
                Entries.Add((logType, args.Length == 0 ? format : string.Format(format, args)));
            public void LogException(Exception exception, Object context) =>
                Entries.Add((LogType.Exception, exception.ToString()));
        }

        [Fact]
        public void BuildPipelineTargetAndGroupMappingsMatchMeasuredUnity6000()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);

            Assert.Equal("OSXUniversal", BuildPipeline.GetBuildTargetName(BuildTarget.StandaloneOSX));
            Assert.Equal("Win", BuildPipeline.GetBuildTargetName(BuildTarget.StandaloneWindows));
            Assert.Equal("Win64", BuildPipeline.GetBuildTargetName(BuildTarget.StandaloneWindows64));
            Assert.Equal("Linux64", BuildPipeline.GetBuildTargetName(BuildTarget.StandaloneLinux64));
            Assert.Equal("WindowsStoreApps", BuildPipeline.GetBuildTargetName(BuildTarget.WSAPlayer));
            Assert.Equal("CloudRendering", BuildPipeline.GetBuildTargetName(BuildTarget.LinuxHeadlessSimulation));
            Assert.Equal("GameCoreScarlett", BuildPipeline.GetBuildTargetName(BuildTarget.GameCoreXboxSeries));
            Assert.Equal("", BuildPipeline.GetBuildTargetName(BuildTarget.NoTarget));
            Assert.Equal("", BuildPipeline.GetBuildTargetName((BuildTarget)999));

            Assert.Equal(BuildTargetGroup.WSA, BuildPipeline.GetBuildTargetGroup(BuildTarget.WSAPlayer));
            Assert.Equal(BuildTargetGroup.PS5, BuildPipeline.GetBuildTargetGroup(BuildTarget.PS5));
            Assert.Equal(BuildTargetGroup.Switch2, BuildPipeline.GetBuildTargetGroup(BuildTarget.Switch2));
            Assert.Equal(BuildTargetGroup.GameCoreXboxSeries, BuildPipeline.GetBuildTargetGroup(BuildTarget.GameCoreXboxSeries));
            Assert.Equal(BuildTargetGroup.Unknown, BuildPipeline.GetBuildTargetGroup(BuildTarget.NoTarget));

            Assert.Equal(BuildTarget.StandaloneWindows64, BuildPipeline.GetBuildTargetByName("win64"));
            Assert.Equal(BuildTarget.StandaloneWindows64, BuildPipeline.GetBuildTargetByName("StandaloneWindows64"));
            Assert.Equal(BuildTarget.StandaloneOSX, BuildPipeline.GetBuildTargetByName("osx"));
            var expectedHost = OperatingSystem.IsMacOS() ? BuildTarget.StandaloneOSX
                : OperatingSystem.IsWindows() ? BuildTarget.StandaloneWindows64
                : BuildTarget.StandaloneLinux64;
            Assert.Equal(expectedHost, BuildPipeline.GetBuildTargetByName("Standalone"));
            Assert.Equal(BuildTarget.NoTarget, BuildPipeline.GetBuildTargetByName("osxintel64"));
            Assert.Equal(BuildTarget.NoTarget, BuildPipeline.GetBuildTargetByName("osxarm64"));
            Assert.Equal(BuildTarget.NoTarget, BuildPipeline.GetBuildTargetByName("Server"));
            Assert.Equal(BuildTarget.iOS, BuildPipeline.GetBuildTargetByName("iPhone"));
            Assert.Equal(BuildTarget.NoTarget, BuildPipeline.GetBuildTargetByName(""));
            Assert.Equal(BuildTarget.NoTarget, BuildPipeline.GetBuildTargetByName(null));

            Assert.Equal(BuildTargetGroup.iOS, BuildPipeline.GetBuildTargetGroupByName("iOS"));
            Assert.Equal(BuildTargetGroup.iOS, BuildPipeline.GetBuildTargetGroupByName("iPhone"));
            Assert.Equal(BuildTargetGroup.WSA, BuildPipeline.GetBuildTargetGroupByName("Windows Store Apps"));
            Assert.Equal(BuildTargetGroup.WSA, BuildPipeline.GetBuildTargetGroupByName("WindowsStoreApps"));
            Assert.Equal(BuildTargetGroup.Switch, BuildPipeline.GetBuildTargetGroupByName("Nintendo Switch"));
            Assert.Equal(BuildTargetGroup.Switch2, BuildPipeline.GetBuildTargetGroupByName("Nintendo Switch 2"));
            Assert.Equal(BuildTargetGroup.GameCoreXboxSeries, BuildPipeline.GetBuildTargetGroupByName("GameCoreScarlett"));
            Assert.Equal(BuildTargetGroup.Unknown, BuildPipeline.GetBuildTargetGroupByName("Server"));
            Assert.Equal(BuildTargetGroup.Unknown, BuildPipeline.GetBuildTargetGroupByName(null));

            Assert.Equal("iPhone", BuildPipeline.GetBuildTargetGroupName(BuildTargetGroup.iOS));
            Assert.Equal("Windows Store Apps", BuildPipeline.GetBuildTargetGroupName(BuildTarget.WSAPlayer));
            Assert.Equal("Nintendo Switch 2", BuildPipeline.GetBuildTargetGroupName(BuildTargetGroup.Switch2));
            Assert.Equal("Web", BuildPipeline.GetBuildTargetGroupDisplayName(BuildTargetGroup.WebGL));
            Assert.Equal("Windows, Mac, Linux", BuildPipeline.GetBuildTargetGroupDisplayName(BuildTargetGroup.Standalone));
            Assert.Equal("visionOS", BuildPipeline.GetBuildTargetGroupDisplayName(BuildTargetGroup.VisionOS));
            Assert.Equal("Xbox Series X|S", BuildPipeline.GetBuildTargetGroupDisplayName(BuildTargetGroup.GameCoreXboxSeries));
            Assert.Equal("", BuildPipeline.GetBuildTargetGroupDisplayName(BuildTargetGroup.Unknown));
            Assert.Equal("Editor", BuildPipeline.GetEditorTargetName());

            Assert.Equal("Android", PlayerSettings.GetPlatformName(BuildTargetGroup.Android));
            Assert.Equal("iPhone", PlayerSettings.GetPlatformName(BuildTargetGroup.iOS));
            Assert.Equal("Standalone", PlayerSettings.GetPlatformName(BuildTargetGroup.Standalone));
            Assert.Equal("", PlayerSettings.GetPlatformName(BuildTargetGroup.Unknown));

            Assert.Equal("Android", UnityEditor.Modules.ModuleManager.GetTargetStringFromBuildTargetGroup(BuildTargetGroup.Android));
            Assert.Equal("iOS", UnityEditor.Modules.ModuleManager.GetTargetStringFromBuildTargetGroup(BuildTargetGroup.iOS));
            Assert.Equal("Metro", UnityEditor.Modules.ModuleManager.GetTargetStringFromBuildTargetGroup(BuildTargetGroup.WSA));
            Assert.Equal("", UnityEditor.Modules.ModuleManager.GetTargetStringFromBuildTargetGroup(BuildTargetGroup.Unknown));
            Assert.Equal("WindowsStandalone", UnityEditor.Modules.ModuleManager.GetTargetStringFromBuildTarget(BuildTarget.StandaloneWindows64));
            Assert.Equal("LinuxStandalone", UnityEditor.Modules.ModuleManager.GetTargetStringFromBuildTarget(BuildTarget.StandaloneLinux64));
            Assert.Equal("OSXStandalone", UnityEditor.Modules.ModuleManager.GetTargetStringFromBuildTarget(BuildTarget.StandaloneOSX));

            // Reflection pattern validating every BuildTargetGroup enum value via ModuleManager + PlayerSettings.GetPlatformName.
            var moduleManagerType = Unbound.MonoType.GetType("UnityEditor.Modules.ModuleManager, UnityEditor.dll");
            Assert.NotNull(moduleManagerType);
            var getTargetStr = moduleManagerType.GetMethod("GetTargetStringFromBuildTargetGroup", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var getPlatformName = typeof(PlayerSettings).GetMethod("GetPlatformName", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(getTargetStr);
            Assert.NotNull(getPlatformName);

            bool IsValidGroup(BuildTargetGroup group)
            {
                if (group == BuildTargetGroup.Unknown) return false;
                var targetStr = (string)getTargetStr.Invoke(null, new object[] { group });
                var platformName = (string)getPlatformName.Invoke(null, new object[] { group });
                return !string.IsNullOrEmpty(targetStr) || !string.IsNullOrEmpty(platformName);
            }

            Assert.False(IsValidGroup(BuildTargetGroup.Unknown));
            Assert.True(IsValidGroup(BuildTargetGroup.Standalone));
            Assert.True(IsValidGroup(BuildTargetGroup.Android));
            Assert.True(IsValidGroup(BuildTargetGroup.iOS));
            Assert.True(IsValidGroup(BuildTargetGroup.WebGL));
            foreach (BuildTargetGroup g in Enum.GetValues(typeof(BuildTargetGroup)))
                IsValidGroup(g);
        }

        [Fact]
        public void EditorUserBuildSettingsPlatformSettingsBase64AndForwardingPairsWork()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);

            // Platform settings are case-sensitive and null-safe.
            Assert.Equal("", EditorUserBuildSettings.GetPlatformSettings(null, null));
            EditorUserBuildSettings.SetPlatformSettings("Standalone", "UnitTestKey", "UnitTestVal");
            Assert.Equal("UnitTestVal", EditorUserBuildSettings.GetPlatformSettings("Standalone", "UnitTestKey"));
            Assert.Equal("UnitTestVal", EditorUserBuildSettings.GetPlatformSettings("Ignored", "Standalone", "UnitTestKey"));
            Assert.Equal("", EditorUserBuildSettings.GetPlatformSettings("standalone", "UnitTestKey"));
            Assert.Equal("", EditorUserBuildSettings.GetPlatformSettings("Standalone", "unittestkey"));
            EditorUserBuildSettings.SetPlatformSettings("Ignored", "Standalone", "UnitTestKey", null);
            Assert.Equal("", EditorUserBuildSettings.GetPlatformSettings("Standalone", "UnitTestKey"));

            // Base64 helpers
            Assert.Equal("", EditorUserBuildSettings.EncodeBase64(null));
            Assert.Equal("aGVsbG8=", EditorUserBuildSettings.EncodeBase64("hello"));
            Assert.Equal("hello", EditorUserBuildSettings.DecodeBase64("aGVsbG8="));
            Assert.Equal("", EditorUserBuildSettings.DecodeBase64("!!!invalid!!!"));

            // Managed debugger settings & port validation
            var savedWait = EditorUserBuildSettings.waitForManagedDebugger;
            var savedPort = EditorUserBuildSettings.managedDebuggerFixedPort;
            try
            {
                EditorUserBuildSettings.waitForManagedDebugger = true;
                Assert.True(EditorUserBuildSettings.waitForManagedDebugger);
                Assert.Equal("true", EditorUserBuildSettings.GetPlatformSettings("Editor", "WaitForManagedDebugger"));
                EditorUserBuildSettings.waitForManagedDebugger = false;
                Assert.False(EditorUserBuildSettings.waitForManagedDebugger);

                EditorUserBuildSettings.managedDebuggerFixedPort = 1;
                Assert.Equal(1, EditorUserBuildSettings.managedDebuggerFixedPort);
                EditorUserBuildSettings.managedDebuggerFixedPort = 65535;
                Assert.Equal(65535, EditorUserBuildSettings.managedDebuggerFixedPort);
                EditorUserBuildSettings.managedDebuggerFixedPort = 65536;
                Assert.Equal(0, EditorUserBuildSettings.managedDebuggerFixedPort);
                EditorUserBuildSettings.managedDebuggerFixedPort = 0;
                Assert.Equal(0, EditorUserBuildSettings.managedDebuggerFixedPort);
                EditorUserBuildSettings.managedDebuggerFixedPort = -42;
                Assert.Equal(0, EditorUserBuildSettings.managedDebuggerFixedPort);
            }
            finally
            {
                EditorUserBuildSettings.waitForManagedDebugger = savedWait;
                EditorUserBuildSettings.managedDebuggerFixedPort = savedPort;
            }

            // selectedStandaloneTarget sets Architecture defaults for Win/Win64 while preserving arm64.
            var savedTarget = EditorUserBuildSettings.selectedStandaloneTarget;
            var savedWinArch = EditorUserBuildSettings.GetPlatformSettings("Win", "Architecture");
            var savedWin64Arch = EditorUserBuildSettings.GetPlatformSettings("Win64", "Architecture");
            try
            {
                EditorUserBuildSettings.SetPlatformSettings("Win", "Architecture", "");
                EditorUserBuildSettings.selectedStandaloneTarget = BuildTarget.StandaloneWindows;
                Assert.Equal("x86", EditorUserBuildSettings.GetPlatformSettings("Win", "Architecture"));

                EditorUserBuildSettings.SetPlatformSettings("Win64", "Architecture", "");
                EditorUserBuildSettings.selectedStandaloneTarget = BuildTarget.StandaloneWindows64;
                Assert.Equal("x64", EditorUserBuildSettings.GetPlatformSettings("Win64", "Architecture"));

                EditorUserBuildSettings.SetPlatformSettings("Win64", "Architecture", "arm64");
                EditorUserBuildSettings.selectedStandaloneTarget = BuildTarget.StandaloneWindows64;
                Assert.Equal("arm64", EditorUserBuildSettings.GetPlatformSettings("Win64", "Architecture"));
            }
            finally
            {
                EditorUserBuildSettings.SetPlatformSettings("Win", "Architecture", savedWinArch);
                EditorUserBuildSettings.SetPlatformSettings("Win64", "Architecture", savedWin64Arch);
                EditorUserBuildSettings.selectedStandaloneTarget = savedTarget;
            }

            // Forwarding pairs
            var savedSub = EditorUserBuildSettings.standaloneBuildSubtarget;
            var savedSym = EditorUserBuildSettings.symlinkSources;
            var savedHeavy = EditorUserBuildSettings.switchNVNDrawValidation_Heavy;
            var savedHostIO = EditorUserBuildSettings.switchEnableHostIO;
            var savedPass = EditorUserBuildSettings.windowsDevicePortalPassword;
            var savedMinDbg = PlayerSettings.Android.minifyDebug;
            var savedMinRel = PlayerSettings.Android.minifyRelease;
#pragma warning disable 618
            var savedSymEnum = EditorUserBuildSettings.androidCreateSymbols;
            try
            {
                EditorUserBuildSettings.enableHeadlessMode = true;
                Assert.Equal(StandaloneBuildSubtarget.Server, EditorUserBuildSettings.standaloneBuildSubtarget);
                Assert.Equal((int)StandaloneBuildSubtarget.Server, EditorUserBuildSettings.GetActiveSubtargetFor(BuildTarget.StandaloneLinux64));
                EditorUserBuildSettings.enableHeadlessMode = false;
                Assert.Equal(StandaloneBuildSubtarget.Player, EditorUserBuildSettings.standaloneBuildSubtarget);
                Assert.Equal((int)StandaloneBuildSubtarget.Player, EditorUserBuildSettings.GetActiveSubtargetFor(BuildTarget.StandaloneLinux64));

                // Subtarget accessors across Standalone, Android, WebGL, and unsupported targets (PS4).
                var savedSelStandaloneSub = EditorUserBuildSettings.selectedStandaloneBuildSubtarget;
                var savedAndroidSub = EditorUserBuildSettings.androidBuildSubtarget;
                var savedWebGLSub = EditorUserBuildSettings.webGLBuildSubtarget;
                var savedPs4Sub = EditorUserBuildSettings.ps4BuildSubtarget;
                try
                {
                    EditorUserBuildSettings.SetSelectedSubtargetFor(BuildTarget.StandaloneWindows64, (int)StandaloneBuildSubtarget.Server);
                    Assert.Equal(StandaloneBuildSubtarget.Server, EditorUserBuildSettings.selectedStandaloneBuildSubtarget);
                    Assert.Equal((int)StandaloneBuildSubtarget.Server, EditorUserBuildSettings.GetSelectedSubtargetFor(BuildTarget.StandaloneOSX));
                    EditorUserBuildSettings.SetSelectedSubtargetFor(BuildTarget.StandaloneWindows64, (int)StandaloneBuildSubtarget.Default);
                    Assert.Equal(StandaloneBuildSubtarget.Default, EditorUserBuildSettings.selectedStandaloneBuildSubtarget);

                    EditorUserBuildSettings.SetSelectedSubtargetFor(BuildTarget.Android, (int)MobileTextureSubtarget.ETC2);
                    Assert.Equal(MobileTextureSubtarget.ETC2, EditorUserBuildSettings.androidBuildSubtarget);
                    Assert.Equal((int)MobileTextureSubtarget.ETC2, EditorUserBuildSettings.GetSelectedSubtargetFor(BuildTarget.Android));
                    Assert.Equal((int)MobileTextureSubtarget.ETC2, EditorUserBuildSettings.GetActiveSubtargetFor(BuildTarget.Android));

                    EditorUserBuildSettings.SetSelectedSubtargetFor(BuildTarget.WebGL, (int)WebGLTextureSubtarget.ASTC);
                    Assert.Equal(WebGLTextureSubtarget.ASTC, EditorUserBuildSettings.webGLBuildSubtarget);
                    Assert.Equal((int)WebGLTextureSubtarget.ASTC, EditorUserBuildSettings.GetSelectedSubtargetFor(BuildTarget.WebGL));
                    Assert.Equal((int)WebGLTextureSubtarget.ASTC, EditorUserBuildSettings.GetActiveSubtargetFor(BuildTarget.WebGL));

                    EditorUserBuildSettings.SetSelectedSubtargetFor(BuildTarget.PS4, (int)PS4BuildSubtarget.Iso);
                    Assert.Equal(0, EditorUserBuildSettings.GetSelectedSubtargetFor(BuildTarget.PS4));
                    Assert.Equal(0, EditorUserBuildSettings.GetActiveSubtargetFor(BuildTarget.PS4));
                    Assert.Equal(PS4BuildSubtarget.PCHosted, EditorUserBuildSettings.ps4BuildSubtarget);
                }
                finally
                {
                    EditorUserBuildSettings.selectedStandaloneBuildSubtarget = savedSelStandaloneSub;
                    EditorUserBuildSettings.androidBuildSubtarget = savedAndroidSub;
                    EditorUserBuildSettings.webGLBuildSubtarget = savedWebGLSub;
                    EditorUserBuildSettings.ps4BuildSubtarget = savedPs4Sub;
                }

                EditorUserBuildSettings.symlinkLibraries = true;
                Assert.True(EditorUserBuildSettings.symlinkSources);
                EditorUserBuildSettings.symlinkLibraries = false;
                Assert.False(EditorUserBuildSettings.symlinkSources);

                EditorUserBuildSettings.androidCreateSymbolsZip = true;
                Assert.Equal(AndroidCreateSymbols.Public, EditorUserBuildSettings.androidCreateSymbols);
                EditorUserBuildSettings.androidCreateSymbols = AndroidCreateSymbols.Debugging;
                Assert.True(EditorUserBuildSettings.androidCreateSymbolsZip);
                EditorUserBuildSettings.androidCreateSymbolsZip = false;
                Assert.Equal(AndroidCreateSymbols.Disabled, EditorUserBuildSettings.androidCreateSymbols);

                EditorUserBuildSettings.switchNVNDrawValidation = true;
                Assert.True(EditorUserBuildSettings.switchNVNDrawValidation_Heavy);
                EditorUserBuildSettings.switchRedirectWritesToHostMount = false;
                Assert.False(EditorUserBuildSettings.switchEnableHostIO);

                EditorUserBuildSettings.windowsDevicePortalPassword = "p@ss/word";
                Assert.Equal("p@ss/word", EditorUserBuildSettings.windowsDevicePortalPassword);
                EditorUserBuildSettings.windowsDevicePortalPassword = null;
                Assert.Equal("", EditorUserBuildSettings.windowsDevicePortalPassword);

                // Compression defaults to -1 and round-trips.
                Assert.Equal((Compression)(-1), EditorUserBuildSettings.GetCompressionType(BuildTargetGroup.PS5));
                EditorUserBuildSettings.SetCompressionType(BuildTargetGroup.PS5, Compression.Lz4HC);
                Assert.Equal(Compression.Lz4HC, EditorUserBuildSettings.GetCompressionType(BuildTargetGroup.PS5));
                EditorUserBuildSettings.SetCompressionType(BuildTargetGroup.PS5, (Compression)(-1));

                // il2CppCodeGeneration logs warning on set and always gets OptimizeSpeed.
                var capture = new WarningCapture();
                var prevLogger = Debug.unityLogger.logHandler;
                Debug.unityLogger.logHandler = capture;
                try
                {
                    var prop = typeof(EditorUserBuildSettings).GetProperty("il2CppCodeGeneration", k_AnyStatic);
                    Assert.Equal(Il2CppCodeGeneration.OptimizeSpeed, prop.GetValue(null));
                    prop.SetValue(null, Il2CppCodeGeneration.OptimizeSize);
                    Assert.Equal(Il2CppCodeGeneration.OptimizeSpeed, prop.GetValue(null));
                    Assert.Contains(capture.Entries, e => e.Type == LogType.Warning && e.Message.Contains("il2CppCodeGeneration is obsolete"));

                    // SwitchActiveBuildTarget mismatch & subtarget checks log error and return false.
                    var actTarget = EditorUserBuildSettings.activeBuildTarget;
                    var actGroup = BuildPipeline.GetBuildTargetGroup(actTarget);
                    Assert.True(EditorUserBuildSettings.SwitchActiveBuildTarget(actTarget));
                    Assert.True(EditorUserBuildSettings.SwitchActiveBuildTargetAsync(actGroup, actTarget));
                    Assert.False(EditorUserBuildSettings.SwitchActiveBuildTarget(NamedBuildTarget.Android, BuildTarget.StandaloneLinux64));
                    Assert.Contains(capture.Entries, e => e.Type == LogType.Error && e.Message.Contains("must be part of"));
                    Assert.Throws<NullReferenceException>(() => EditorUserBuildSettings.SwitchActiveBuildTarget(NamedBuildTarget.Unknown, actTarget));

                    if (actGroup == BuildTargetGroup.Standalone)
                    {
                        EditorUserBuildSettings.standaloneBuildSubtarget = StandaloneBuildSubtarget.Player;
                        Assert.True(EditorUserBuildSettings.SwitchActiveBuildTarget(NamedBuildTarget.Standalone, actTarget));
                        capture.Entries.Clear();
                        Assert.False(EditorUserBuildSettings.SwitchActiveBuildTarget(NamedBuildTarget.Server, actTarget));
                        Assert.Equal(StandaloneBuildSubtarget.Player, EditorUserBuildSettings.standaloneBuildSubtarget);
                        Assert.Contains(capture.Entries, e => e.Type == LogType.Error && e.Message.Contains("not supported"));

                        EditorUserBuildSettings.standaloneBuildSubtarget = StandaloneBuildSubtarget.Server;
                        Assert.True(EditorUserBuildSettings.SwitchActiveBuildTarget(NamedBuildTarget.Server, actTarget));
                        capture.Entries.Clear();
                        Assert.False(EditorUserBuildSettings.SwitchActiveBuildTarget(NamedBuildTarget.Standalone, actTarget));
                        Assert.Equal(StandaloneBuildSubtarget.Server, EditorUserBuildSettings.standaloneBuildSubtarget);
                        Assert.Contains(capture.Entries, e => e.Type == LogType.Error && e.Message.Contains("not supported"));
                    }
                }
                finally
                {
                    Debug.unityLogger.logHandler = prevLogger;
                }

                // Internal_ActiveBuildTargetChanged invokes activeBuildTargetChanged.
                int changedCount = 0;
                Action handler = () => changedCount++;
                EditorUserBuildSettings.activeBuildTargetChanged += handler;
                try
                {
                    EditorUserBuildSettings.Internal_ActiveBuildTargetChanged();
                    Assert.Equal(1, changedCount);
                }
                finally
                {
                    EditorUserBuildSettings.activeBuildTargetChanged -= handler;
                }
            }
            finally
            {
                EditorUserBuildSettings.standaloneBuildSubtarget = savedSub;
                EditorUserBuildSettings.symlinkSources = savedSym;
                EditorUserBuildSettings.androidCreateSymbols = savedSymEnum;
                EditorUserBuildSettings.switchNVNDrawValidation_Heavy = savedHeavy;
                EditorUserBuildSettings.switchEnableHostIO = savedHostIO;
                EditorUserBuildSettings.windowsDevicePortalPassword = savedPass;
                PlayerSettings.Android.minifyDebug = savedMinDbg;
                PlayerSettings.Android.minifyRelease = savedMinRel;
            }
#pragma warning restore 618
        }

        [Fact]
        public void EditorUserSettingsReadsProjectAssetMasksPrivateValuesAndSoftResets()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            var tmpProject = Path.Combine(Path.GetTempPath(), "unbound-eus-props-" + System.Guid.NewGuid().ToString("N"));
            var userSettingsDir = Path.Combine(tmpProject, "UserSettings");
            Directory.CreateDirectory(userSettingsDir);
            var assetPath = Path.Combine(userSettingsDir, "EditorUserSettings.asset");
            const string yaml =
                "%YAML 1.1\n" +
                "%TAG !u! tag:unity3d.com,2011:\n" +
                "--- !u!162 &1\n" +
                "EditorUserSettings:\n" +
                "  m_ObjectHideFlags: 0\n" +
                "  serializedVersion: 4\n" +
                "  m_ConfigSettings:\n" +
                "    SeededPrivate:\n" +
                "      value: 3054571400413f5a01\n" +
                "      flags: 1\n" +
                "    SeededPublic:\n" +
                "      value: 3344560a0c563f5a01\n" +
                "      flags: 0\n" +
                "  m_VCAutomaticAdd: 0\n" +
                "  m_SemanticMergeMode: 1\n" +
                "  m_DesiredImportWorkerCount: 6\n" +
                "  m_StandbyImportWorkerCount: 5\n" +
                "  m_IdleImportWorkerShutdownDelay: 12345\n" +
                "  m_CompressAssetsOnImport: 0\n" +
                "  m_VCDebugCmd: 1\n";
            File.WriteAllText(assetPath, yaml);

            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            try
            {
                ProjectInfo.ProjectPath = tmpProject;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tmpProject, ProjectInfo.UnboundFolder);
                EditorUserSettings.ResetCacheForTests();

                Assert.False(EditorUserSettings.AutomaticAdd);
                Assert.Equal(SemanticMergeMode.Premerge, EditorUserSettings.semanticMergeMode);
                Assert.False(EditorUserSettings.compressAssetsOnImport);
                Assert.True(EditorUserSettings.DebugCmd);
                Assert.Equal(6, EditorUserSettings.desiredImportWorkerCount);
                Assert.Equal(5, EditorUserSettings.standbyImportWorkerCount);
                Assert.Equal(12345, EditorUserSettings.idleImportWorkerShutdownDelayMilliseconds);
                // Seeded flags: 1 entry from UnityFile masks as "********"; flags: 0 reads plaintext.
                Assert.Equal("********", EditorUserSettings.GetConfigValue("SeededPrivate"));
                Assert.Equal("PublicVal", EditorUserSettings.GetConfigValue("SeededPublic"));
                // Unspecified keys use Unity 6000.0.71f1 defaults.
                Assert.True(EditorUserSettings.artifactGarbageCollection);
                Assert.True(EditorUserSettings.overlayIcons);
                Assert.False(EditorUserSettings.WorkOffline);

                // Mutating settings does NOT overwrite UserSettings/EditorUserSettings.asset.
                EditorUserSettings.AutomaticAdd = true;
                Assert.True(EditorUserSettings.AutomaticAdd);
                Assert.Equal(yaml, File.ReadAllText(assetPath));

                // Private config values mask non-empty values as "********" and persist flags: 1 to OwnFile across sessions.
                EditorUserSettings.SetPrivateConfigValue("SecretKey", "TopSecret");
                Assert.Equal("********", EditorUserSettings.GetConfigValue("SecretKey"));
                EditorUserSettings.SetPrivateConfigValue("EmptySecret", "");
                Assert.Equal("", EditorUserSettings.GetConfigValue("EmptySecret"));
                EditorUserSettings.SetPrivateConfigValue("NullSecret", null);
                Assert.Equal("", EditorUserSettings.GetConfigValue("NullSecret"));

                // Simulate a new session reloading OwnFile from disk: SecretKey stays masked via flags: 1.
                EditorUserSettings.ResetCacheForTests();
                Assert.Equal("********", EditorUserSettings.GetConfigValue("SecretKey"));
                Assert.Equal("", EditorUserSettings.GetConfigValue("EmptySecret"));

                // Cold-cache SetConfigValue on a persisted private key (different value) clears flags: 1
                // immediately and across reload.
                EditorUserSettings.ResetCacheForTests();
                EditorUserSettings.SetConfigValue("SecretKey", "NowPublic");
                Assert.Equal("NowPublic", EditorUserSettings.GetConfigValue("SecretKey"));
                EditorUserSettings.ResetCacheForTests();
                Assert.Equal("NowPublic", EditorUserSettings.GetConfigValue("SecretKey"));

                // Cold-cache SetConfigValue with the SAME plaintext as a seeded private key still clears
                // flags: 1 (must not short-circuit on old == value before clearing privacy).
                EditorUserSettings.ResetCacheForTests();
                EditorUserSettings.SetConfigValue("SeededPrivate", "SecretVal");
                Assert.Equal("SecretVal", EditorUserSettings.GetConfigValue("SeededPrivate"));
                EditorUserSettings.ResetCacheForTests();
                Assert.Equal("SecretVal", EditorUserSettings.GetConfigValue("SeededPrivate"));

                // SoftReset clears config values and restores built-in defaults for all serialized settings
                // (including import worker settings, ignoring non-default on-disk values), while preserving
                // non-serialized WorkOffline and leaving UserSettings/EditorUserSettings.asset untouched.
                EditorUserSettings.WorkOffline = true;
                EditorUserSettings.SoftReset();
                Assert.Null(EditorUserSettings.GetConfigValue("SecretKey"));
                Assert.Null(EditorUserSettings.GetConfigValue("EmptySecret"));
                Assert.Null(EditorUserSettings.GetConfigValue("SeededPrivate"));
                Assert.Null(EditorUserSettings.GetConfigValue("SeededPublic"));
                Assert.True(EditorUserSettings.AutomaticAdd);
                Assert.True(EditorUserSettings.WorkOffline);
                Assert.Equal(SemanticMergeMode.Ask, EditorUserSettings.semanticMergeMode);
                Assert.Equal(2, EditorUserSettings.standbyImportWorkerCount);
                Assert.Equal(60000, EditorUserSettings.idleImportWorkerShutdownDelayMilliseconds);
                Assert.Equal(EditorUserSettings.DefaultDesiredImportWorkerCount(SystemInfo.processorCount), EditorUserSettings.desiredImportWorkerCount);
                Assert.Equal(yaml, File.ReadAllText(assetPath));
            }
            finally
            {
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                EditorUserSettings.ResetCacheForTests();
                try { Directory.Delete(tmpProject, true); } catch { }
            }
        }

        [Fact]
        public void UnmeasuredReleaseReportsNotImplementedAcrossUserBuildAndUserSettings()
        {
            using var release = TestRelease.Pin(TestRelease.Unmeasured);

            int targetName = StubHits("UnityEditor.BuildPipeline.GetBuildTargetName");
            int byName = StubHits("UnityEditor.BuildPipeline.GetBuildTargetByName");
            int grpByName = StubHits("UnityEditor.BuildPipeline.GetBuildTargetGroupByName");
            int grpName = StubHits("UnityEditor.BuildPipeline.GetBuildTargetGroupName");
            int grpDisplay = StubHits("UnityEditor.BuildPipeline.GetBuildTargetGroupDisplayName");
            int edName = StubHits("UnityEditor.BuildPipeline.GetEditorTargetName");
            Assert.Null(BuildPipeline.GetBuildTargetName(BuildTarget.Android));
            Assert.Equal(targetName + 1, StubHits("UnityEditor.BuildPipeline.GetBuildTargetName"));
            Assert.Equal(default(BuildTarget), BuildPipeline.GetBuildTargetByName("Android"));
            Assert.Equal(byName + 1, StubHits("UnityEditor.BuildPipeline.GetBuildTargetByName"));
            Assert.Equal(default(BuildTargetGroup), BuildPipeline.GetBuildTargetGroupByName("Android"));
            Assert.Equal(grpByName + 1, StubHits("UnityEditor.BuildPipeline.GetBuildTargetGroupByName"));
            Assert.Null(BuildPipeline.GetBuildTargetGroupName(BuildTargetGroup.Android));
            Assert.Equal(grpName + 1, StubHits("UnityEditor.BuildPipeline.GetBuildTargetGroupName"));
            Assert.Null(BuildPipeline.GetBuildTargetGroupDisplayName(BuildTargetGroup.Android));
            Assert.Equal(grpDisplay + 1, StubHits("UnityEditor.BuildPipeline.GetBuildTargetGroupDisplayName"));
            Assert.Null(BuildPipeline.GetEditorTargetName());
            Assert.Equal(edName + 1, StubHits("UnityEditor.BuildPipeline.GetEditorTargetName"));

            int platName = StubHits("UnityEditor.PlayerSettings.GetPlatformName");
            int modTarget = StubHits("UnityEditor.Modules.ModuleManager.GetTargetStringFromBuildTarget");
            int modGroup = StubHits("UnityEditor.Modules.ModuleManager.GetTargetStringFromBuildTargetGroup");
            Assert.Null(PlayerSettings.GetPlatformName(BuildTargetGroup.Android));
            Assert.Equal(platName + 1, StubHits("UnityEditor.PlayerSettings.GetPlatformName"));
            Assert.Null(UnityEditor.Modules.ModuleManager.GetTargetStringFromBuildTarget(BuildTarget.Android));
            Assert.Equal(modTarget + 1, StubHits("UnityEditor.Modules.ModuleManager.GetTargetStringFromBuildTarget"));
            Assert.Null(UnityEditor.Modules.ModuleManager.GetTargetStringFromBuildTargetGroup(BuildTargetGroup.Android));
            Assert.Equal(modGroup + 1, StubHits("UnityEditor.Modules.ModuleManager.GetTargetStringFromBuildTargetGroup"));

            int getPlat = StubHits("UnityEditor.EditorUserBuildSettings.GetPlatformSettings");
            int setPlat = StubHits("UnityEditor.EditorUserBuildSettings.SetPlatformSettings");
            int waitDbg = StubHits("UnityEditor.EditorUserBuildSettings.waitForManagedDebugger");
            int selStandalone = StubHits("UnityEditor.EditorUserBuildSettings.selectedStandaloneTarget");
            int ovrTex = StubHits("UnityEditor.EditorUserBuildSettings.overrideMaxTextureSize");
            int androidSys = StubHits("UnityEditor.EditorUserBuildSettings.androidBuildSystem");
            int autoAdd = StubHits("UnityEditor.EditorUserSettings.AutomaticAdd");
            int softReset = StubHits("UnityEditor.EditorUserSettings.SoftReset");
            int setPriv = StubHits("UnityEditor.EditorUserSettings.SetPrivateConfigValue");

            Assert.Null(EditorUserBuildSettings.GetPlatformSettings("Standalone", "k"));
            Assert.Equal(getPlat + 1, StubHits("UnityEditor.EditorUserBuildSettings.GetPlatformSettings"));
            EditorUserBuildSettings.SetPlatformSettings("Standalone", "k", "v");
            Assert.Equal(setPlat + 1, StubHits("UnityEditor.EditorUserBuildSettings.SetPlatformSettings"));
            Assert.False(EditorUserBuildSettings.waitForManagedDebugger);
            Assert.Equal(waitDbg + 1, StubHits("UnityEditor.EditorUserBuildSettings.waitForManagedDebugger"));
            _ = EditorUserBuildSettings.selectedStandaloneTarget;
            Assert.Equal(selStandalone + 1, StubHits("UnityEditor.EditorUserBuildSettings.selectedStandaloneTarget"));
            Assert.Equal(0, EditorUserBuildSettings.overrideMaxTextureSize);
            Assert.Equal(ovrTex + 1, StubHits("UnityEditor.EditorUserBuildSettings.overrideMaxTextureSize"));
            _ = EditorUserBuildSettings.androidBuildSystem;
            Assert.Equal(androidSys + 1, StubHits("UnityEditor.EditorUserBuildSettings.androidBuildSystem"));
            Assert.False(EditorUserSettings.AutomaticAdd);
            Assert.Equal(autoAdd + 1, StubHits("UnityEditor.EditorUserSettings.AutomaticAdd"));
            EditorUserSettings.SoftReset();
            Assert.Equal(softReset + 1, StubHits("UnityEditor.EditorUserSettings.SoftReset"));
            EditorUserSettings.SetPrivateConfigValue("k", "v");
            Assert.Equal(setPriv + 1, StubHits("UnityEditor.EditorUserSettings.SetPrivateConfigValue"));
        }
    }
}
