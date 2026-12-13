using System.IO;
using UnityEditor;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    /// <summary>What the PluginImporter answers from its settings (matches the Unity 6000.0.71f1
    /// Editor, tests/projects/plugindefaults Assets/Controls/*: hand-written sections).</summary>
    public class PluginImporterAnswerTests
    {
        static PluginImporter Importer(string section)
        {
            var importer = (PluginImporter)Unbound.Runtime.ObjectConstruction.CreateWithBacking(typeof(PluginImporter));
            importer.ReadSettings(TestYaml.DocumentBody(section));
            return importer;
        }

        const string AnyExcluding = @"
PluginImporter:
  isOverridable: 0
  platformData:
    Any:
      enabled: 1
      settings:
        Exclude Android: 1
        Exclude Editor: 1
    Editor:
      enabled: 0
      settings:
        DefaultValueInitialized: true
    WindowsStoreApps:
      enabled: 0
      settings:
        CPU: AnyCPU
";

        /// <summary>A platform's own setting answers, "Any Platform" aside (AnyExcluding.dll:
        /// compatible "Any", editor 0; AnyOnly.dll the same without exclusions).</summary>
        [Fact]
        public void CompatibilityIsThePlatformsOwnSetting()
        {
            using var engine = Unbound.Runtime.MainThreadCheck.Engine();
            var importer = Importer(AnyExcluding);
            try
            {
                Assert.True(importer.GetCompatibleWithAnyPlatform());
                Assert.True(importer.GetCompatibleWithPlatform("Any"));
                Assert.False(importer.GetCompatibleWithPlatform("Win64"));
                Assert.False(importer.GetCompatibleWithEditor());
                Assert.False(importer.GetCompatibleWithEditor("OSXUniversal"));
                Assert.True(importer.GetExcludeEditorFromAnyPlatform());
                Assert.True(importer.GetExcludeFromAnyPlatform("Android"));
                Assert.False(importer.GetExcludeFromAnyPlatform("Win64"));
                // GetImporters: "Any Platform" unless excluded.
                Assert.True(importer.GetCompatibleWithPlatformOrAnyPlatformBuildTarget("Win64"));
                Assert.False(importer.GetCompatibleWithPlatformOrAnyPlatformBuildTarget("Editor"));
                Assert.False(importer.GetCompatibleWithPlatformOrAnyPlatformBuildTarget("Android"));
            }
            finally
            {
                Object.DestroyImmediate(importer);
            }
        }

        /// <summary>An enabled platform is compatible without "Any Platform" (EditorOnly.dll:
        /// compatible "Editor"; AnyAndAndroid.dll: compatible "Any,Android", Win64 excluded).</summary>
        [Fact]
        public void AnEnabledPlatformIsCompatibleWithoutAnyPlatform()
        {
            using var engine = Unbound.Runtime.MainThreadCheck.Engine();
            var editorOnly = Importer(@"
PluginImporter:
  platformData:
    Any:
      enabled: 0
      settings: {}
    Editor:
      enabled: 1
      settings:
        DefaultValueInitialized: true
        OS: Windows
");
            var anyAndAndroid = Importer(@"
PluginImporter:
  platformData:
    Android:
      enabled: 1
      settings: {}
    Any:
      enabled: 1
      settings:
        Exclude Win64: 1
");
            try
            {
                Assert.True(editorOnly.GetCompatibleWithEditor());
                Assert.True(editorOnly.GetCompatibleWithPlatformOrAnyPlatformBuildTarget("Editor"));
                Assert.False(editorOnly.GetCompatibleWithPlatformOrAnyPlatformBuildTarget("Android"));
                Assert.True(anyAndAndroid.GetCompatibleWithPlatform("Android"));
                Assert.False(anyAndAndroid.GetCompatibleWithPlatformOrAnyPlatformBuildTarget("Win64"));
                Assert.True(anyAndAndroid.GetCompatibleWithPlatformOrAnyPlatformBuildTarget("WebGL"));
            }
            finally
            {
                Object.DestroyImmediate(editorOnly);
                Object.DestroyImmediate(anyAndAndroid);
            }
        }

        /// <summary>GetPlatformData answers for build targets; "Any" and "Editor" give "" and the
        /// Editor's settings are read with GetEditorData (plugindefaults *.data, *.editorData).</summary>
        [Fact]
        public void PlatformDataIsABuildTargetsAndEditorDataTheEditors()
        {
            using var engine = Unbound.Runtime.MainThreadCheck.Engine();
            var importer = Importer(@"
PluginImporter:
  isOverridable: 1
  platformData:
    Any:
      enabled: 1
      settings:
        Exclude Editor: 1
    Editor:
      enabled: 0
      settings:
        CPU: x86
        DefaultValueInitialized: true
    Win:
      enabled: 1
      settings:
        CPU: x86
");
            try
            {
                Assert.Equal("x86", importer.GetPlatformData("Win", "CPU"));
                Assert.Equal("x86", importer.GetPlatformData(BuildTarget.StandaloneWindows, "CPU"));
                Assert.Equal("", importer.GetPlatformData("Editor", "CPU"));
                Assert.Equal("", importer.GetPlatformData("Any", "Exclude Editor"));
                Assert.Equal("x86", importer.GetEditorData("CPU"));
                Assert.Equal("true", importer.GetEditorData("DefaultValueInitialized"));
                // A package's plug-in (its .meta's isOverridable: 1).
                Assert.True(importer.GetIsOverridable());
            }
            finally
            {
                Object.DestroyImmediate(importer);
            }
        }

        static PluginImporter At(string path, string cpuPlatform = null, string cpu = null, bool overridable = false)
        {
            var settings = "\nPluginImporter:\n  isOverridable: " + (overridable ? 1 : 0) + "\n  platformData:\n    Any:\n      enabled: 1\n      settings: {}\n";
            if (cpuPlatform != null) settings += "    " + cpuPlatform + ":\n      enabled: 1\n      settings:\n        CPU: " + cpu + "\n";
            var importer = Importer(settings);
            importer.m_AssetPath = path;
            return importer;
        }

        /// <summary>Verifies standalone player final plugin output path resolution (Unity 6000.0).</summary>
        [Fact]
        public void TheStandalonePlayersPutAPluginByItsKindAndCpu()
        {
            using var engine = Unbound.Runtime.MainThreadCheck.Engine();
            var managed = typeof(object).Assembly.Location;
            var cases = new (PluginImporter Importer, string Platform, BuildTarget Target, string Expected)[]
            {
                (At("Assets/Plugins/libmac.dylib"), "OSXUniversal", BuildTarget.StandaloneOSX, "libmac.dylib"),
                (At("Assets/Plugins/Kit.bundle", "OSXUniversal", "ARM64"), "OSXUniversal", BuildTarget.StandaloneOSX, Path.Combine("ARM64", "Kit.bundle")),
                (At("Assets/Plugins/Kit.bundle", "OSXUniversal", "AnyCPU"), "OSXUniversal", BuildTarget.StandaloneOSX, "Kit.bundle"),
                (At("Assets/Plugins/libstatic.a"), "OSXUniversal", BuildTarget.StandaloneOSX, ""),
                (At("Assets/Plugins/libnative.so.1"), "OSXUniversal", BuildTarget.StandaloneOSX, "libnative.so.1"),
                (At("Assets/Plugins/native.dll", "Win64", "x86_64"), "Win64", BuildTarget.StandaloneWindows64, Path.Combine("x86_64", "native.dll")),
                (At("Assets/Plugins/native.dll", "Win64", "ARM64"), "Win64", BuildTarget.StandaloneWindows64, Path.Combine("ARM64", "native.dll")),
                (At("Assets/Plugins/native.dll", "Win", "x86"), "Win", BuildTarget.StandaloneWindows, Path.Combine("x86", "native.dll")),
                (At("Assets/Plugins/native.dll", "Win64", "None"), "Win64", BuildTarget.StandaloneWindows64, ""),
                (At("Assets/Plugins/libmac.dylib"), "Win64", BuildTarget.StandaloneWindows64, ""),
                (At("Assets/Plugins/Source.cpp"), "Win64", BuildTarget.StandaloneWindows64, Path.Combine("x86_64", "Source.cpp")),
                (At("Assets/Plugins/libnative.so"), "Linux64", BuildTarget.StandaloneLinux64, "libnative.so"),
                (At("Assets/Plugins/libmac.dylib"), "Linux64", BuildTarget.StandaloneLinux64, ""),
                // A managed plug-in is usable on every player.
                (At(managed), "Linux64", BuildTarget.StandaloneLinux64, Path.GetFileName(managed)),
            };
            try
            {
                foreach (var (importer, platform, target, expected) in cases)
                    Assert.True(expected == PluginImporter.DesktopFinalPath(importer, platform, target), importer.assetPath + " " + platform + ": " + PluginImporter.DesktopFinalPath(importer, platform, target));
            }
            finally
            {
                foreach (var c in cases) Object.DestroyImmediate(c.Importer);
            }
        }

        /// <summary>Android's final path is known only for a static library without a CPU
        /// (tests/projects/plugindefaults `importers.Android`): any other Android plug-in is compared
        /// with no other, and an overridable one, which the Android module might leave out, is
        /// reported.</summary>
        [Fact]
        public void OnlyAnAndroidStaticLibraryWithoutCpuGoesByItsName()
        {
            using var engine = Unbound.Runtime.MainThreadCheck.Engine();
            const string notice = "PluginImporter.GetImporters(Android)";
            int Notices()
            {
                foreach (var hit in Unbound.Runtime.Stubs.HitReport())
                    if (hit.Key == notice) return hit.Value;
                return 0;
            }
            var cases = new (PluginImporter Importer, string Expected)[]
            {
                (At("Assets/Plugins/libstatic.a"), "libstatic.a"),
                (At("Assets/Plugins/Android/libs/arm64-v8a/libstatic.a", "Android", "ARM64"), ""),
                (At("Assets/Plugins/Android/libs/arm64-v8a/libnative.so", "Android", "ARM64"), ""),
                (At("Assets/Plugins/Android/library.aar"), ""),
                (At("Assets/Plugins/Android/Native.java"), ""),
            };
            var overridable = At("Packages/p/Plugins/Android/libs/arm64-v8a/libnative.so", "Android", "ARM64", overridable: true);
            try
            {
                var before = Notices();
                foreach (var (importer, expected) in cases)
                    Assert.True(expected == PluginImporter.AndroidFinalPath(importer, "Android"), importer.assetPath + ": " + PluginImporter.AndroidFinalPath(importer, "Android"));
                Assert.Equal(before, Notices());
                Assert.Equal("", PluginImporter.AndroidFinalPath(overridable, "Android"));
                Assert.Equal(before + 1, Notices());
            }
            finally
            {
                foreach (var c in cases) Object.DestroyImmediate(c.Importer);
                Object.DestroyImmediate(overridable);
            }
        }

        /// <summary>Unity's own loop (PluginImporter.GetImporters): of two plug-ins going to one
        /// place an overridable one is left out, in either order; two that are not overridable both
        /// stay, and so does one without a final path (tests/projects/plugindefaults
        /// `importers.Android`).</summary>
        [Fact]
        public void AnOverridablePluginGoingWhereAnotherGoesIsLeftOut()
        {
            using var engine = Unbound.Runtime.MainThreadCheck.Engine();
            var project = At("Assets/Foo/libstatic.a");
            var package = At("Packages/p/libstatic.a", overridable: true);
            var other = At("Assets/Bar/libstatic.a");
            var unplaced = At("Packages/p/Unplaced.a", overridable: true);
            try
            {
                string Path(PluginImporter i) => i == unplaced ? "" : System.IO.Path.GetFileName(i.assetPath);
                Assert.Equal(new[] { project }, PluginImporter.LeaveOutOverridden(new[] { project, package }, Path));
                Assert.Equal(new[] { project }, PluginImporter.LeaveOutOverridden(new[] { package, project }, Path));
                Assert.Equal(new[] { project, other }, PluginImporter.LeaveOutOverridden(new[] { project, other }, Path));
                Assert.Equal(new[] { unplaced, project }, PluginImporter.LeaveOutOverridden(new[] { unplaced, project }, Path));
            }
            finally
            {
                foreach (var i in new[] { project, package, other, unplaced }) Object.DestroyImmediate(i);
            }
        }

        [Fact]
        public void TheImporterSectionOfAMetaIsReplacedOrAdded()
        {
            const string section = "PluginImporter:\n  platformData:\n";
            // A GUID-only .meta (no final line break) gets it after its GUID.
            Assert.Equal("fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\n" + section,
                Unbound.Runtime.AssetPaths.WithImporterSection("fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef", section));
            // Another importer's section is replaced, labels kept.
            Assert.Equal("fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\nlabels:\n- a\n" + section,
                Unbound.Runtime.AssetPaths.WithImporterSection("fileFormatVersion: 2\r\nguid: 0123456789abcdef0123456789abcdef\r\nlabels:\r\n- a\r\nDefaultImporter:\r\n  externalObjects: {}\r\n  userData: \r\n", section));
            Assert.True(PluginImporter.IsPluginPath("Assets/Plugins/Kit.BUNDLE"));
            Assert.True(PluginImporter.IsPluginPath("Assets/Plugins/Bridge.mm"));
            Assert.False(PluginImporter.IsPluginPath("Assets/Plugins/Managed.pdb"));
        }

        [Fact]
        public void SaveAndReimportPersistsPlatformCompatibilityAndDataToMeta()
        {
            using var engine = Unbound.Runtime.MainThreadCheck.Engine();
            string tempRoot = Path.Combine(Path.GetTempPath(), "unbound-plugin-meta-" + System.Guid.NewGuid().ToString("N"));
            string prevProjectPath = UnityEngine.ProjectInfo.ProjectPath;
            string prevAssetsPath = UnityEngine.ProjectInfo.AssetsPath;
            var prevDocLoader = Unbound.Runtime.Native.DocumentLoaderOverride;

            string simRel = "Assets/Plugins/iOS/iphonesimulator/libAudio.a";
            string devRel = "Assets/Plugins/iOS/iphoneos/libAudio.a";
            string androidRel = "Assets/Plugins/Android/arm64-v8a/libAudio.so";
            string unchangedRel = "Assets/Plugins/iOS/Unchanged.a";
            string frameworkRel = "Assets/Plugins/iOS/NativeKit.framework";

            try
            {
                Directory.CreateDirectory(Path.Combine(tempRoot, "Assets/Plugins/iOS/iphonesimulator"));
                Directory.CreateDirectory(Path.Combine(tempRoot, "Assets/Plugins/iOS/iphoneos"));
                Directory.CreateDirectory(Path.Combine(tempRoot, "Assets/Plugins/Android/arm64-v8a"));
                Directory.CreateDirectory(Path.Combine(tempRoot, "Assets/Plugins/iOS/NativeKit.framework"));

                File.WriteAllText(Path.Combine(tempRoot, simRel), "sim");
                File.WriteAllText(Path.Combine(tempRoot, simRel + ".meta"),
                    "fileFormatVersion: 2\n" +
                    "guid: 11111111111111111111111111111111\n" +
                    "PluginImporter:\n" +
                    "  externalObjects: {}\n" +
                    "  serializedVersion: 3\n" +
                    "  iconMap: {}\n" +
                    "  executionOrder: {}\n" +
                    "  defineConstraints: []\n" +
                    "  isPreloaded: 0\n" +
                    "  isOverridable: 0\n" +
                    "  isExplicitlyReferenced: 0\n" +
                    "  validateReferences: 1\n" +
                    "  platformData:\n" +
                    "    Any:\n" +
                    "      enabled: 0\n" +
                    "      settings: {}\n" +
                    "    Editor:\n" +
                    "      enabled: 0\n" +
                    "      settings:\n" +
                    "        DefaultValueInitialized: true\n" +
                    "  userData: \n" +
                    "  assetBundleName: \n" +
                    "  assetBundleVariant: \n");

                File.WriteAllText(Path.Combine(tempRoot, devRel), "dev");
                File.WriteAllText(Path.Combine(tempRoot, devRel + ".meta"),
                    "fileFormatVersion: 2\n" +
                    "guid: 22222222222222222222222222222222\n" +
                    "PluginImporter:\n" +
                    "  externalObjects: {}\n" +
                    "  serializedVersion: 3\n" +
                    "  iconMap: {}\n" +
                    "  executionOrder: {}\n" +
                    "  defineConstraints: []\n" +
                    "  isPreloaded: 0\n" +
                    "  isOverridable: 0\n" +
                    "  isExplicitlyReferenced: 0\n" +
                    "  validateReferences: 1\n" +
                    "  platformData:\n" +
                    "    Any:\n" +
                    "      enabled: 0\n" +
                    "      settings: {}\n" +
                    "    iOS:\n" +
                    "      enabled: 1\n" +
                    "      settings:\n" +
                    "        CPU: AnyCPU\n" +
                    "  userData: \n" +
                    "  assetBundleName: \n" +
                    "  assetBundleVariant: \n");

                File.WriteAllText(Path.Combine(tempRoot, androidRel), "so");
                File.WriteAllText(Path.Combine(tempRoot, androidRel + ".meta"),
                    "fileFormatVersion: 2\nguid: 33333333333333333333333333333333\n");

                string unchangedMeta =
                    "fileFormatVersion: 2\n" +
                    "guid: 44444444444444444444444444444444\n" +
                    "PluginImporter:\n" +
                    "  externalObjects: {}\n" +
                    "  serializedVersion: 2\n" +
                    "  iconMap: {}\n" +
                    "  executionOrder: {}\n" +
                    "  isPreloaded: 0\n" +
                    "  isOverridable: 0\n" +
                    "  platformData:\n" +
                    "  - first:\n" +
                    "      Any: \n" +
                    "    second:\n" +
                    "      enabled: 0\n" +
                    "      settings: {}\n" +
                    "  userData: \n" +
                    "  assetBundleName: \n" +
                    "  assetBundleVariant: \n";
                File.WriteAllText(Path.Combine(tempRoot, unchangedRel), "unchanged");
                File.WriteAllText(Path.Combine(tempRoot, unchangedRel + ".meta"), unchangedMeta);

                File.WriteAllText(Path.Combine(tempRoot, frameworkRel + ".meta"),
                    "fileFormatVersion: 2\n" +
                    "guid: 55555555555555555555555555555555\n" +
                    "folderAsset: yes\n" +
                    "PluginImporter:\n" +
                    "  externalObjects: {}\n" +
                    "  serializedVersion: 3\n" +
                    "  platformData:\n" +
                    "    Any:\n" +
                    "      enabled: 0\n" +
                    "      settings: {}\n" +
                    "  userData: \n" +
                    "  assetBundleName: \n" +
                    "  assetBundleVariant: \n");

                UnityEngine.ProjectInfo.ProjectPath = tempRoot;
                UnityEngine.ProjectInfo.AssetsPath = Path.Combine(tempRoot, "Assets");
                AssetDatabase.SetRootsForTests(("Assets", true));
                AssetDatabase.Invalidate();
                Unbound.Runtime.Native.DocumentLoaderOverride = key =>
                {
                    if (string.IsNullOrEmpty(key) || !key.StartsWith("meta:", System.StringComparison.Ordinal))
                        return null;
                    string guid = key.Substring(5);
                    string rel = AssetDatabase.GUIDToAssetPath(guid);
                    if (string.IsNullOrEmpty(rel)) return new System.Collections.Generic.List<Unbound.Runtime.YDocument>();
                    string metaPath = Path.Combine(tempRoot, rel + ".meta");
                    if (!File.Exists(metaPath)) return new System.Collections.Generic.List<Unbound.Runtime.YDocument>();
                    var top = Unbound.Runtime.UnityYamlText.ParseTopLevel(File.ReadAllText(metaPath)).ToNode();
                    var docs = new System.Collections.Generic.List<Unbound.Runtime.YDocument>();
                    for (int i = 0; i < top.Keys.Length; i++)
                    {
                        string k = top.Keys[i];
                        if (k is "fileFormatVersion" or "guid" or "folderAsset" or "timeCreated" or "licenseType" or "labels")
                            continue;
                        if (top.Values[i]?.Kind == Unbound.Runtime.YKind.Map)
                        {
                            docs.Add(new Unbound.Runtime.YDocument { TypeName = k, Body = top.Values[i] });
                            return docs;
                        }
                    }
                    docs.Add(new Unbound.Runtime.YDocument
                    {
                        TypeName = "PluginImporter",
                        Body = new Unbound.Runtime.YNode { Kind = Unbound.Runtime.YKind.Map, Keys = System.Array.Empty<string>(), Values = System.Array.Empty<Unbound.Runtime.YNode>() },
                    });
                    return docs;
                };

                var all = PluginImporter.GetAllImporters();
                Assert.Contains(all, i => i.assetPath == simRel);
                Assert.Contains(all, i => i.assetPath == devRel);
                Assert.Contains(all, i => i.assetPath == androidRel);
                Assert.Contains(all, i => i.assetPath == unchangedRel);
                Assert.Contains(all, i => i.assetPath == frameworkRel);

                var sim = (PluginImporter)AssetImporter.GetAtPath(simRel);
                var dev = (PluginImporter)AssetImporter.GetAtPath(devRel);
                var android = (PluginImporter)AssetImporter.GetAtPath(androidRel);
                var unchanged = (PluginImporter)AssetImporter.GetAtPath(unchangedRel);

                Assert.False(sim.GetCompatibleWithPlatform(BuildTarget.iOS));
                Assert.True(dev.GetCompatibleWithPlatform(BuildTarget.iOS));

                sim.SetCompatibleWithAnyPlatform(false);
                sim.SetPlatformData(BuildTarget.iOS, "CPU", "AnyCPU");
                sim.SetCompatibleWithPlatform(BuildTarget.iOS, true);
                sim.SaveAndReimport();

                dev.SetCompatibleWithPlatform(BuildTarget.iOS, false);
                dev.SaveAndReimport();

                android.SetCompatibleWithAnyPlatform(false);
                android.SetPlatformData(BuildTarget.Android, "CPU", "ARM64");
                android.SetCompatibleWithPlatform(BuildTarget.Android, true);
                android.SaveAndReimport();

                // Negative control: unmodified PluginImporter must not rewrite its .meta on disk.
                unchanged.SaveAndReimport();
                Assert.Equal(unchangedMeta, File.ReadAllText(Path.Combine(tempRoot, unchangedRel + ".meta")));

                // Evict cached importers and reload directly from disk to verify persistence.
                AssetImporter.Evict(simRel);
                AssetImporter.Evict(devRel);
                AssetImporter.Evict(androidRel);

                var simReloaded = (PluginImporter)AssetImporter.GetAtPath(simRel);
                var devReloaded = (PluginImporter)AssetImporter.GetAtPath(devRel);
                var androidReloaded = (PluginImporter)AssetImporter.GetAtPath(androidRel);

                Assert.True(simReloaded.GetCompatibleWithPlatform(BuildTarget.iOS));
                Assert.Equal("AnyCPU", simReloaded.GetPlatformData(BuildTarget.iOS, "CPU"));
                Assert.False(simReloaded.GetCompatibleWithAnyPlatform());
                Assert.Equal("true", simReloaded.GetEditorData("DefaultValueInitialized"));

                Assert.False(devReloaded.GetCompatibleWithPlatform(BuildTarget.iOS));

                Assert.True(androidReloaded.GetCompatibleWithPlatform(BuildTarget.Android));
                Assert.Equal("ARM64", androidReloaded.GetPlatformData(BuildTarget.Android, "CPU"));

                string simWritten = File.ReadAllText(Path.Combine(tempRoot, simRel + ".meta"));
                Assert.Contains("serializedVersion: 3", simWritten);
                Assert.Contains("iOS:\n      enabled: 1", simWritten);
                Assert.Contains("CPU: AnyCPU", simWritten);
            }
            finally
            {
                AssetImporter.Evict(simRel);
                AssetImporter.Evict(devRel);
                AssetImporter.Evict(androidRel);
                AssetImporter.Evict(unchangedRel);
                AssetImporter.Evict(frameworkRel);
                Unbound.Runtime.Native.DocumentLoaderOverride = prevDocLoader;
                UnityEngine.ProjectInfo.ProjectPath = prevProjectPath;
                UnityEngine.ProjectInfo.AssetsPath = prevAssetsPath;
                AssetDatabase.SetRootsForTests(null);
                AssetDatabase.Invalidate();
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Fact]
        public void LegacySerializedVersion2LayoutsRoundTripCleanlyOnSaveAndReimport()
        {
            using var engine = Unbound.Runtime.MainThreadCheck.Engine();
            string tempRoot = Path.Combine(Path.GetTempPath(), "unbound-plugin-v2-" + System.Guid.NewGuid().ToString("N"));
            string prevProjectPath = UnityEngine.ProjectInfo.ProjectPath;
            string prevAssetsPath = UnityEngine.ProjectInfo.AssetsPath;
            var prevDocLoader = Unbound.Runtime.Native.DocumentLoaderOverride;

            string dualSeqRel = "Assets/Plugins/DualSeq.dll";
            string repeatedDataRel = "Assets/Plugins/LegacyData.a";

            try
            {
                Directory.CreateDirectory(Path.Combine(tempRoot, "Assets/Plugins"));

                // Unity serializedVersion 2 with modern group entry BEFORE legacy empty-group entry.
                File.WriteAllText(Path.Combine(tempRoot, dualSeqRel), "dll");
                File.WriteAllText(Path.Combine(tempRoot, dualSeqRel + ".meta"),
                    "fileFormatVersion: 2\n" +
                    "guid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\n" +
                    "PluginImporter:\n" +
                    "  externalObjects: {}\n" +
                    "  serializedVersion: 2\n" +
                    "  iconMap: {}\n" +
                    "  executionOrder: {}\n" +
                    "  isPreloaded: 0\n" +
                    "  isOverridable: 0\n" +
                    "  platformData:\n" +
                    "  - first:\n" +
                    "      Any: \n" +
                    "    second:\n" +
                    "      enabled: 1\n" +
                    "      settings: {}\n" +
                    "  - first:\n" +
                    "      '': Any\n" +
                    "    second:\n" +
                    "      enabled: 0\n" +
                    "      settings:\n" +
                    "        Exclude iOS: 1\n" +
                    "  - first:\n" +
                    "      iPhone: iOS\n" +
                    "    second:\n" +
                    "      enabled: 0\n" +
                    "      settings: {}\n" +
                    "  userData: \n" +
                    "  assetBundleName: \n" +
                    "  assetBundleVariant: \n");

                // Legacy Unity 5/2017 repeated `data:` map entries under platformData.
                File.WriteAllText(Path.Combine(tempRoot, repeatedDataRel), "a");
                File.WriteAllText(Path.Combine(tempRoot, repeatedDataRel + ".meta"),
                    "fileFormatVersion: 2\n" +
                    "guid: bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\n" +
                    "PluginImporter:\n" +
                    "  serializedVersion: 2\n" +
                    "  platformData:\n" +
                    "    data:\n" +
                    "      first:\n" +
                    "        iPhone: iOS\n" +
                    "      second:\n" +
                    "        enabled: 1\n" +
                    "        settings:\n" +
                    "          CPU: AnyCPU\n" +
                    "  userData: \n" +
                    "  assetBundleName: \n" +
                    "  assetBundleVariant: \n");

                UnityEngine.ProjectInfo.ProjectPath = tempRoot;
                UnityEngine.ProjectInfo.AssetsPath = Path.Combine(tempRoot, "Assets");
                AssetDatabase.SetRootsForTests(("Assets", true));
                AssetDatabase.Invalidate();
                Unbound.Runtime.Native.DocumentLoaderOverride = key =>
                {
                    if (string.IsNullOrEmpty(key) || !key.StartsWith("meta:", System.StringComparison.Ordinal))
                        return null;
                    string guid = key.Substring(5);
                    string rel = AssetDatabase.GUIDToAssetPath(guid);
                    if (string.IsNullOrEmpty(rel)) return new System.Collections.Generic.List<Unbound.Runtime.YDocument>();
                    string metaPath = Path.Combine(tempRoot, rel + ".meta");
                    if (!File.Exists(metaPath)) return new System.Collections.Generic.List<Unbound.Runtime.YDocument>();
                    var top = Unbound.Runtime.UnityYamlText.ParseTopLevel(File.ReadAllText(metaPath)).ToNode();
                    var docs = new System.Collections.Generic.List<Unbound.Runtime.YDocument>();
                    for (int i = 0; i < top.Keys.Length; i++)
                    {
                        string k = top.Keys[i];
                        if (k is "fileFormatVersion" or "guid" or "folderAsset" or "timeCreated" or "licenseType" or "labels")
                            continue;
                        if (top.Values[i]?.Kind == Unbound.Runtime.YKind.Map)
                        {
                            docs.Add(new Unbound.Runtime.YDocument { TypeName = k, Body = top.Values[i] });
                            return docs;
                        }
                    }
                    return docs;
                };

                var dual = (PluginImporter)AssetImporter.GetAtPath(dualSeqRel);
                // Exact `{Any: }` (enabled: 1) must win over legacy `{'': Any}` (enabled: 0, Exclude iOS: 1).
                Assert.True(dual.GetCompatibleWithAnyPlatform());
                Assert.False(dual.GetExcludeFromAnyPlatform(BuildTarget.iOS));
                dual.SetCompatibleWithPlatform(BuildTarget.iOS, true);
                dual.SaveAndReimport();

                string dualWritten = File.ReadAllText(Path.Combine(tempRoot, dualSeqRel + ".meta"));
                Assert.Contains("serializedVersion: 3", dualWritten);
                Assert.True(dualWritten.IndexOf("defineConstraints:", System.StringComparison.Ordinal)
                    < dualWritten.IndexOf("userData:", System.StringComparison.Ordinal),
                    "Canonical key order should place defineConstraints before userData.");

                var legacy = (PluginImporter)AssetImporter.GetAtPath(repeatedDataRel);
                Assert.True(legacy.GetCompatibleWithPlatform(BuildTarget.iOS));
                Assert.Equal("AnyCPU", legacy.GetPlatformData(BuildTarget.iOS, "CPU"));
                legacy.SetPlatformData(BuildTarget.iOS, "SDK", "SimulatorSDK");
                legacy.SaveAndReimport();

                string legacyWritten = File.ReadAllText(Path.Combine(tempRoot, repeatedDataRel + ".meta"));
                Assert.DoesNotContain("\n    data:\n", legacyWritten);
                Assert.Contains("SDK: SimulatorSDK", legacyWritten);

                AssetImporter.Evict(repeatedDataRel);
                var legacyReloaded = (PluginImporter)AssetImporter.GetAtPath(repeatedDataRel);
                Assert.True(legacyReloaded.GetCompatibleWithPlatform(BuildTarget.iOS));
                Assert.Equal("AnyCPU", legacyReloaded.GetPlatformData(BuildTarget.iOS, "CPU"));
                Assert.Equal("SimulatorSDK", legacyReloaded.GetPlatformData(BuildTarget.iOS, "SDK"));
            }
            finally
            {
                AssetImporter.Evict(dualSeqRel);
                AssetImporter.Evict(repeatedDataRel);
                Unbound.Runtime.Native.DocumentLoaderOverride = prevDocLoader;
                UnityEngine.ProjectInfo.ProjectPath = prevProjectPath;
                UnityEngine.ProjectInfo.AssetsPath = prevAssetsPath;
                AssetDatabase.SetRootsForTests(null);
                AssetDatabase.Invalidate();
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
