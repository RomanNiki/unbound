using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using UnityEditor;
using UnityEditor.Android;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.Callbacks;
using Xunit;

namespace Unbound.Tests
{
    public class AndroidBuildCallbacksTests
    {
        static readonly List<string> s_Events = new();
        static string s_LastGradlePath;
        static BuildReport s_LastPreprocessReport;
        static BuildReport s_LastPostprocessReport;

        sealed class LatePreprocess : IPreprocessBuildWithReport
        {
            public int callbackOrder => 20;
            public void OnPreprocessBuild(BuildReport report)
            {
                s_Events.Add("pre:20");
                s_LastPreprocessReport = report;
            }
        }

        sealed class EarlyPreprocess : IPreprocessBuildWithReport
        {
            public int callbackOrder => -5;
            public void OnPreprocessBuild(BuildReport report)
            {
                s_Events.Add("pre:-5");
            }
        }

        sealed class GradleManifestPatcher : IPostGenerateGradleAndroidProject
        {
            public int callbackOrder => 10;
            public void OnPostGenerateGradleAndroidProject(string path)
            {
                s_Events.Add("gradle:10");
                s_LastGradlePath = path;
                string manifest = Path.Combine(path, "src", "main", "AndroidManifest.xml");
                if (File.Exists(manifest))
                {
                    string xml = File.ReadAllText(manifest);
                    xml = xml.Replace("</application>", "    <meta-data android:name=\"com.example.INJECTED\" android:value=\"true\" />\n  </application>");
                    File.WriteAllText(manifest, xml);
                }
            }
        }

        sealed class EarlyGradlePatcher : IPostGenerateGradleAndroidProject
        {
            public int callbackOrder => 0;
            public void OnPostGenerateGradleAndroidProject(string path)
            {
                s_Events.Add("gradle:0");
            }
        }

        sealed class PostprocessHandler : IPostprocessBuildWithReport
        {
            public int callbackOrder => 5;
            public void OnPostprocessBuild(BuildReport report)
            {
                s_Events.Add("post:5");
                s_LastPostprocessReport = report;
            }
        }

        static class AttributePostprocess
        {
            [PostProcessBuild(1)]
            public static void OnPostBuild(BuildTarget target, string path)
            {
                s_Events.Add($"attr:1:{target}");
            }
        }

        [Fact]
        public void BuildCallbackPipeline_OrdersAndInvokesAllAndroidHooksAndPopulatesReport()
        {
            s_Events.Clear();
            s_LastGradlePath = null;
            s_LastPreprocessReport = null;
            s_LastPostprocessReport = null;

            var asm = new[] { typeof(AndroidBuildCallbacksTests).Assembly };
            var discovered = BuildCallbackPipeline.Discover(asm);
            Assert.True(discovered.PreprocessCount >= 2);
            Assert.True(discovered.PostGenerateGradleCount >= 2);
            Assert.True(discovered.PostprocessCount >= 2);

            string tempRoot = Path.Combine(Path.GetTempPath(), "unbound-gradle-cb-" + Guid.NewGuid().ToString("N"));
            string manifestDir = Path.Combine(tempRoot, "src", "main");
            Directory.CreateDirectory(manifestDir);
            string manifestPath = Path.Combine(manifestDir, "AndroidManifest.xml");
            File.WriteAllText(manifestPath, "<manifest><application></application></manifest>");

            try
            {
                var preSummary = BuildSummary.Create(
                    BuildTarget.Android,
                    BuildTargetGroup.Android,
                    "/tmp/app.apk",
                    BuildOptions.None,
                    BuildResult.Unknown,
                    0,
                    TimeSpan.Zero,
                    DateTime.UtcNow);
                var preReport = BuildReport.Create(preSummary);

                var preInvoked = BuildCallbackPipeline.RunPreprocessBuild(asm, preReport);
                Assert.Contains(typeof(EarlyPreprocess).FullName, preInvoked);
                Assert.Contains(typeof(LatePreprocess).FullName, preInvoked);
                Assert.True(s_Events.IndexOf("pre:-5") < s_Events.IndexOf("pre:20"));
                Assert.NotNull(s_LastPreprocessReport);
                Assert.Equal(BuildTarget.Android, s_LastPreprocessReport.summary.platform);
                Assert.Equal(BuildTargetGroup.Android, s_LastPreprocessReport.summary.platformGroup);
                Assert.Equal("/tmp/app.apk", s_LastPreprocessReport.summary.outputPath);

                var gradleInvoked = BuildCallbackPipeline.RunPostGenerateGradleAndroidProject(asm, tempRoot);
                Assert.Contains(typeof(EarlyGradlePatcher).FullName, gradleInvoked);
                Assert.Contains(typeof(GradleManifestPatcher).FullName, gradleInvoked);
                Assert.True(s_Events.IndexOf("gradle:0") < s_Events.IndexOf("gradle:10"));
                Assert.Equal(tempRoot, s_LastGradlePath);
                Assert.Contains("com.example.INJECTED", File.ReadAllText(manifestPath));

                var postSummary = BuildSummary.Create(
                    BuildTarget.Android,
                    BuildTargetGroup.Android,
                    "/tmp/app.apk",
                    BuildOptions.None,
                    BuildResult.Succeeded,
                    4096,
                    TimeSpan.FromSeconds(12),
                    DateTime.UtcNow - TimeSpan.FromSeconds(12));
                var postReport = BuildReport.Create(postSummary, new[] { new BuildFile(1, "/tmp/app.apk", "AndroidApk", 4096) });

                var postInvoked = BuildCallbackPipeline.RunPostprocessBuild(asm, postReport);
                Assert.Contains(typeof(PostprocessHandler).FullName, postInvoked);
                Assert.True(s_Events.IndexOf("attr:1:Android") < s_Events.IndexOf("post:5"));
                Assert.NotNull(s_LastPostprocessReport);
                Assert.Equal(BuildResult.Succeeded, s_LastPostprocessReport.summary.result);
                Assert.Equal(4096UL, s_LastPostprocessReport.summary.totalSize);
                Assert.Single(s_LastPostprocessReport.GetFiles());
                Assert.Same(postReport, BuildReport.GetLatestReport());
            }
            finally
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
            }
        }

        sealed class BrokenParamMethodInfo : MethodInfo
        {
            readonly MethodInfo _inner;
            readonly bool _hasPostProcessAttr;

            public BrokenParamMethodInfo(MethodInfo inner, bool hasPostProcessAttr)
            {
                _inner = inner;
                _hasPostProcessAttr = hasPostProcessAttr;
            }

            public override ParameterInfo[] GetParameters() =>
                throw new FileNotFoundException("Could not load file or assembly 'MissingOptional, Version=2.0.0.0'.");

            public override object[] GetCustomAttributes(Type attributeType, bool inherit) =>
                _hasPostProcessAttr && attributeType.IsAssignableFrom(typeof(PostProcessBuildAttribute))
                    ? new object[] { new PostProcessBuildAttribute(0) }
                    : Array.Empty<object>();

            public override object[] GetCustomAttributes(bool inherit) =>
                _hasPostProcessAttr ? new object[] { new PostProcessBuildAttribute(0) } : Array.Empty<object>();

            public override bool IsDefined(Type attributeType, bool inherit) =>
                _hasPostProcessAttr && attributeType.IsAssignableFrom(typeof(PostProcessBuildAttribute));

            public override ICustomAttributeProvider ReturnTypeCustomAttributes => _inner.ReturnTypeCustomAttributes;
            public override MethodAttributes Attributes => _inner.Attributes;
            public override RuntimeMethodHandle MethodHandle => _inner.MethodHandle;
            public override Type DeclaringType => _inner.DeclaringType;
            public override string Name => _inner.Name;
            public override Type ReflectedType => _inner.ReflectedType;
            public override MethodInfo GetBaseDefinition() => _inner.GetBaseDefinition();
            public override MethodImplAttributes GetMethodImplementationFlags() => _inner.GetMethodImplementationFlags();
            public override object Invoke(object obj, BindingFlags invokeAttr, Binder binder, object[] parameters, System.Globalization.CultureInfo culture) => null;
        }

        sealed class MixedMethodsType : TypeDelegator
        {
            readonly MethodInfo[] _methods;

            public MixedMethodsType(Type delegatingType, MethodInfo[] methods) : base(delegatingType)
            {
                _methods = methods;
            }

            public override MethodInfo[] GetMethods(BindingFlags bindingAttr) => _methods;
        }

        sealed class MixedMethodsAssembly : Assembly
        {
            readonly Type[] _types;
            public MixedMethodsAssembly(params Type[] types) => _types = types;
            public override Type[] GetTypes() => _types;
        }

        static class WrongSignaturePostprocess
        {
            [PostProcessBuild(2)]
            public static void OnPostBuildWrongSignature(string onlyPath)
            {
                s_Events.Add("wrong-sig");
            }
        }

        sealed class ThrowingCtorPreprocess : IPreprocessBuildWithReport
        {
            public ThrowingCtorPreprocess() => throw new FileNotFoundException("Missing optional runtime assembly.");
            public int callbackOrder => 0;
            public void OnPreprocessBuild(BuildReport report) => s_Events.Add("throwing-ctor");
        }

        sealed class BrokenInterfacesType : TypeDelegator
        {
            public BrokenInterfacesType(Type delegatingType) : base(delegatingType) { }
            public override Type UnderlyingSystemType =>
                throw new FileNotFoundException("Could not load file or assembly 'MissingBase, Version=1.0.0.0'.");
        }

        sealed class BrokenAttributesType : TypeDelegator
        {
            public BrokenAttributesType(Type delegatingType) : base(delegatingType) { }
            protected override TypeAttributes GetAttributeFlagsImpl() =>
                throw new FileNotFoundException("Could not load file or assembly 'MissingAttr, Version=1.0.0.0'.");
        }

        [Fact]
        public void BuildCallbackPipeline_SkipsMethodsWhoseParametersReferenceMissingAssemblies()
        {
            MethodInfo validPost = typeof(AttributePostprocess).GetMethod(
                nameof(AttributePostprocess.OnPostBuild),
                BindingFlags.Public | BindingFlags.Static)!;
            MethodInfo wrongSigPost = typeof(WrongSignaturePostprocess).GetMethod(
                nameof(WrongSignaturePostprocess.OnPostBuildWrongSignature),
                BindingFlags.Public | BindingFlags.Static)!;
            var brokenUnattributed = new BrokenParamMethodInfo(validPost, hasPostProcessAttr: false);
            var brokenAttributed = new BrokenParamMethodInfo(validPost, hasPostProcessAttr: true);
            var syntheticType = new MixedMethodsType(
                typeof(AttributePostprocess),
                new MethodInfo[] { brokenUnattributed, brokenAttributed, wrongSigPost, validPost });
            var brokenInterfacesType = new BrokenInterfacesType(typeof(EarlyPreprocess));
            var brokenAttributesType = new BrokenAttributesType(typeof(EarlyPreprocess));
            var syntheticAsm = new MixedMethodsAssembly(
                syntheticType,
                brokenInterfacesType,
                brokenAttributesType,
                typeof(ThrowingCtorPreprocess),
                typeof(EarlyPreprocess));

            var discovered = BuildCallbackPipeline.Discover(new[] { syntheticAsm });
            Assert.Equal(2, discovered.PreprocessCount);
            Assert.Equal(1, discovered.PostprocessCount);

            s_Events.Clear();
            var summary = BuildSummary.Create(
                BuildTarget.Android,
                BuildTargetGroup.Android,
                "/tmp/app.apk",
                BuildOptions.None,
                BuildResult.Succeeded,
                1024,
                TimeSpan.Zero,
                DateTime.UtcNow);
            var report = BuildReport.Create(summary);
            var preInvoked = BuildCallbackPipeline.RunPreprocessBuild(new[] { syntheticAsm }, report);
            Assert.Single(preInvoked);
            Assert.Contains("pre:-5", s_Events);
            Assert.DoesNotContain("throwing-ctor", s_Events);

            var postInvoked = BuildCallbackPipeline.RunPostprocessBuild(new[] { syntheticAsm }, report);
            Assert.Single(postInvoked);
            Assert.Contains("attr:1:Android", s_Events);
            Assert.DoesNotContain("wrong-sig", s_Events);
        }

        static readonly List<string> s_InitTrace = new();
        static bool s_ActivatorRegistered;

        // Generic test fixtures keep UnityEngine.Tests.dll's Assembly.GetTypes() from exposing
        // closed [InitializeOnLoad] / [InitializeOnLoadMethod] holders to unrelated tests that
        // invoke EditorInitialization.BeforePlayMode() / LoadEditorDomain() earlier in the same
        // process (which would pre-run static constructors once per process before this test).
        [InitializeOnLoad]
        static class ThrowingInitOnLoad<TMarker>
        {
            static ThrowingInitOnLoad()
            {
                s_InitTrace.Add("ctor:throwing");
                throw new InvalidOperationException("simulated unrelated editor initializer failure");
            }
        }

        [InitializeOnLoad]
        static class GoodInitOnLoad<TMarker>
        {
            static GoodInitOnLoad()
            {
                s_InitTrace.Add("ctor:good");
                s_ActivatorRegistered = true;
            }
        }

        static class InitOnLoadMethodHolders<TMarker>
        {
            [InitializeOnLoadMethod]
            static void ThrowingInitMethod()
            {
                s_InitTrace.Add("method:throwing");
                throw new InvalidOperationException("simulated unrelated init method failure");
            }

            [InitializeOnLoadMethod]
            static void GoodInitMethod()
            {
                s_InitTrace.Add("method:good");
            }

            [InitializeOnLoadMethod]
            static void ParameterizedIgnoredMethod(int ignored)
            {
                s_InitTrace.Add("method:parameterized");
            }
        }

        [InitializeOnLoad]
        static class OpenGenericInitOnLoad<T>
        {
            static OpenGenericInitOnLoad()
            {
                s_InitTrace.Add("ctor:generic");
            }
        }

        [InitializeOnLoad]
        static class ParentAssemblyInitOnLoad<TMarker>
        {
            static ParentAssemblyInitOnLoad()
            {
                s_InitTrace.Add("dep:parent");
            }
        }

        [InitializeOnLoad]
        static class ChildAssemblyInitOnLoad<TMarker>
        {
            static ChildAssemblyInitOnLoad()
            {
                s_InitTrace.Add("dep:child");
            }
        }

        sealed class ActivatorDependentPreprocess : IPreprocessBuildWithReport
        {
            public int callbackOrder => 0;
            public void OnPreprocessBuild(BuildReport report)
            {
                s_InitTrace.Add(s_ActivatorRegistered ? "preprocess:activator-ready" : "preprocess:activator-missing");
            }
        }

        sealed class NamedMixedAssembly : Assembly
        {
            readonly AssemblyName _name;
            readonly AssemblyName[] _refs;
            readonly Type[] _types;
            public NamedMixedAssembly(string name, params Type[] types)
                : this(name, Array.Empty<AssemblyName>(), types)
            {
            }
            public NamedMixedAssembly(string name, AssemblyName[] refs, params Type[] types)
            {
                _name = new AssemblyName(name);
                _refs = refs;
                _types = types;
            }
            public override AssemblyName GetName() => _name;
            public override AssemblyName[] GetReferencedAssemblies() => _refs;
            public override Type[] GetTypes() => _types;
        }

        [Fact]
        public void BuildCallbackPipeline_RunsInitializeOnLoadAndMethodsBeforePreprocessWithResilience()
        {
            s_InitTrace.Clear();
            s_ActivatorRegistered = false;

            var asm = new NamedMixedAssembly(
                "TestInitOnLoadAssembly",
                typeof(ThrowingInitOnLoad<int>),
                typeof(GoodInitOnLoad<int>),
                typeof(OpenGenericInitOnLoad<>),
                typeof(InitOnLoadMethodHolders<int>),
                typeof(ActivatorDependentPreprocess));

            var discovered = BuildCallbackPipeline.Discover(new[] { asm });
            Assert.Equal(4, discovered.InitializeOnLoadCount);
            Assert.Equal(1, discovered.PreprocessCount);

            var initInvoked = BuildCallbackPipeline.RunInitializeOnLoad(new[] { asm });
            Assert.Contains(typeof(GoodInitOnLoad<int>).FullName, initInvoked);
            Assert.Contains($"{typeof(InitOnLoadMethodHolders<int>).FullName}.GoodInitMethod", initInvoked);
            Assert.DoesNotContain(typeof(ThrowingInitOnLoad<int>).FullName, initInvoked);
            Assert.DoesNotContain($"{typeof(InitOnLoadMethodHolders<int>).FullName}.ThrowingInitMethod", initInvoked);
            Assert.DoesNotContain("method:parameterized", s_InitTrace);
            Assert.DoesNotContain("ctor:generic", s_InitTrace);

            // Both [InitializeOnLoad] static constructors run before [InitializeOnLoadMethod] methods,
            // and throwing initializers do not block subsequent initializers or preprocess callbacks.
            int ctorIdx = s_InitTrace.IndexOf("ctor:good");
            int methodIdx = s_InitTrace.IndexOf("method:good");
            Assert.True(ctorIdx >= 0, "Good [InitializeOnLoad] static constructor must run.");
            Assert.True(methodIdx > ctorIdx, "[InitializeOnLoadMethod] must run after [InitializeOnLoad] static constructors.");
            Assert.True(s_ActivatorRegistered);

            var summary = BuildSummary.Create(
                BuildTarget.iOS,
                BuildTargetGroup.iOS,
                "/tmp/xcode",
                BuildOptions.None,
                BuildResult.Unknown,
                0,
                TimeSpan.Zero,
                DateTime.UtcNow);
            var report = BuildReport.Create(summary);
            var preInvoked = BuildCallbackPipeline.RunPreprocessBuild(new[] { asm }, report);
            Assert.Contains(typeof(ActivatorDependentPreprocess).FullName, preInvoked);
            Assert.Contains("preprocess:activator-ready", s_InitTrace);
            Assert.True(s_InitTrace.IndexOf("preprocess:activator-ready") > methodIdx);

            // Two-assembly dependency-order control: ChildAssembly (named alphabetically earlier)
            // references ParentAssembly, so ParentAssembly must initialize first.
            var parentAsm = new NamedMixedAssembly("ZParentAsm", typeof(ParentAssemblyInitOnLoad<int>));
            var childAsm = new NamedMixedAssembly("AChildAsm", new[] { new AssemblyName("ZParentAsm") }, typeof(ChildAssemblyInitOnLoad<int>));
            BuildCallbackPipeline.RunInitializeOnLoad(new[] { childAsm, parentAsm });
            int parentIdx = s_InitTrace.IndexOf("dep:parent");
            int childIdx = s_InitTrace.IndexOf("dep:child");
            Assert.True(parentIdx >= 0 && childIdx > parentIdx, "Referenced assembly must run [InitializeOnLoad] before dependent assembly.");
        }

        [Fact]
        public void BuildCallbacksHost_ApplyTargetBuildContext_SetsActiveTargetAndIosSdkVersion()
        {
            var prevTarget = EditorUserBuildSettingsInfo.ActiveBuildTarget;
            var prevGroup = EditorUserBuildSettingsInfo.ActiveGroup;
            var prevSdkOverride = PlayerSettings.iOS.s_BuildSdkVersionOverride;
            try
            {
                Unbound.Host.BuildCallbacksHost.ApplyTargetBuildContext("iOS", "SimulatorSDK");
                Assert.Equal(BuildTarget.iOS, EditorUserBuildSettings.activeBuildTarget);
                Assert.Equal(BuildTargetGroup.iOS, EditorUserBuildSettingsInfo.ActiveGroup);
                Assert.Equal(iOSSdkVersion.SimulatorSDK, PlayerSettings.iOS.sdkVersion);

                Unbound.Host.BuildCallbacksHost.ApplyTargetBuildContext("iOS", "DeviceSDK");
                Assert.Equal(BuildTarget.iOS, EditorUserBuildSettings.activeBuildTarget);
                Assert.Equal(iOSSdkVersion.DeviceSDK, PlayerSettings.iOS.sdkVersion);

                // Switching to Android or passing null iosSdk clears the in-memory iOS SDK override.
                Unbound.Host.BuildCallbacksHost.ApplyTargetBuildContext("Android", null);
                Assert.Equal(BuildTarget.Android, EditorUserBuildSettings.activeBuildTarget);
                Assert.Equal(BuildTargetGroup.Android, EditorUserBuildSettingsInfo.ActiveGroup);
                Assert.Null(PlayerSettings.iOS.s_BuildSdkVersionOverride);

                Unbound.Host.BuildCallbacksHost.ApplyTargetBuildContext("iOS", "SimulatorSDK");
                Assert.Equal(iOSSdkVersion.SimulatorSDK, PlayerSettings.iOS.s_BuildSdkVersionOverride);
                Unbound.Host.BuildCallbacksHost.ApplyTargetBuildContext("iOS", null);
                Assert.Null(PlayerSettings.iOS.s_BuildSdkVersionOverride);
            }
            finally
            {
                EditorUserBuildSettingsInfo.ActiveBuildTarget = prevTarget;
                EditorUserBuildSettingsInfo.ActiveGroup = prevGroup;
                PlayerSettings.iOS.s_BuildSdkVersionOverride = prevSdkOverride;
            }
        }

        [Serializable]
        struct SampleModifierPayload
        {
            public string CustomActivity;
        }

        sealed class SampleAndroidProjectFilesModifier : AndroidProjectFilesModifier
        {
            public override int callbackOrder => 7;

            public override AndroidProjectFilesModifierContext Setup()
            {
                var ctx = new AndroidProjectFilesModifierContext();
                ctx.SetData("Payload", new SampleModifierPayload { CustomActivity = "com.unity3d.player.UnityPlayerActivity" });
                ctx.Outputs.AddManifestFile("unityLibrary/mobilenotifications.androidlib/src/main/AndroidManifest.xml");
                ctx.Outputs.AddFileWithContents("unityLibrary/src/main/res/drawable-mdpi/test_icon.png");
                return ctx;
            }

            public override void OnModifyAndroidProjectFiles(AndroidProjectFiles projectFiles)
            {
                var payload = projectFiles.GetData<SampleModifierPayload>("Payload");
                var manifestFile = new Unity.Android.Gradle.Manifest.AndroidManifestFile();
                var manifest = manifestFile.Manifest;
                manifest.SetCustomAttribute("xmlns:android", "http://schemas.android.com/apk/res/android");

                var receiver = new Unity.Android.Gradle.Manifest.Receiver();
                receiver.Attributes.Name.Set("com.unity.androidnotifications.UnityNotificationManager");
                receiver.Attributes.Exported.Set(false);
                manifest.Application.ReceiverList.AddElement(receiver);

                var bootReceiver = manifest.Application.AddReceiver("com.unity.androidnotifications.UnityNotificationRestartReceiver");
                bootReceiver.Attributes.Exported.Set(false);
                var filter = new Unity.Android.Gradle.Manifest.IntentFilter();
                var action = new Unity.Android.Gradle.Manifest.Action();
                action.Attributes.Name.Set("android.intent.action.BOOT_COMPLETED");
                filter.ActionList.AddElement(action);
                bootReceiver.IntentFilterList.AddElement(filter);

                manifest.Application.AddMetaDataValue("custom_notification_android_activity", payload.CustomActivity);
                manifest.Application.AddMetaDataValue("com.unity.androidnotifications.exact_scheduling", "0");
                var perm = manifest.AddUsesPermission("android.permission.SCHEDULE_EXACT_ALARM");
                perm.Attributes.MaxSdkVersion.Set(32);
                manifest.AddUsesPermissionSdk23("android.permission.REQUEST_IGNORE_BATTERY_OPTIMIZATIONS");

                projectFiles.SetManifestFile("unityLibrary/mobilenotifications.androidlib/src/main/AndroidManifest.xml", manifestFile);
                projectFiles.SetFileContents("unityLibrary/src/main/res/drawable-mdpi/test_icon.png", new byte[] { 1, 2, 3, 4 });
            }
        }

        [Fact]
        public void AndroidProjectFilesModifier_WritesAndroidlibManifestAndResFiles()
        {
            string gradleRoot = Path.Combine(Path.GetTempPath(), "unbound-gradle-mod-" + Guid.NewGuid().ToString("N"));
            string appDir = Path.Combine(gradleRoot, "app");
            string androidlibDir = Path.Combine(gradleRoot, "androidlib_2_mobilenotifications");
            Directory.CreateDirectory(Path.Combine(appDir, "src", "main"));
            Directory.CreateDirectory(Path.Combine(androidlibDir, "src", "main"));

            try
            {
                var asm = new[] { typeof(AndroidBuildCallbacksTests).Assembly };
                var discovered = BuildCallbackPipeline.Discover(asm);
                Assert.True(discovered.PostGenerateGradleCount >= 3);

                var invoked = BuildCallbackPipeline.RunPostGenerateGradleAndroidProject(asm, appDir);
                Assert.Contains(typeof(SampleAndroidProjectFilesModifier).FullName, invoked);

                string outManifest = Path.Combine(androidlibDir, "src", "main", "AndroidManifest.xml");
                Assert.True(File.Exists(outManifest), $"Expected manifest at {outManifest}");
                string xml = File.ReadAllText(outManifest);
                Assert.Contains("xmlns:android=\"http://schemas.android.com/apk/res/android\"", xml);
                Assert.Contains("com.unity.androidnotifications.UnityNotificationManager", xml);
                Assert.Contains("android:exported=\"false\"", xml);
                Assert.Contains("custom_notification_android_activity", xml);
                Assert.Contains("com.unity3d.player.UnityPlayerActivity", xml);
                Assert.Contains("android.intent.action.BOOT_COMPLETED", xml);
                Assert.Contains("android:maxSdkVersion=\"32\"", xml);
                Assert.Contains("uses-permission-sdk-23", xml);

                string outIcon = Path.Combine(appDir, "src", "main", "res", "drawable-mdpi", "test_icon.png");
                Assert.True(File.Exists(outIcon), $"Expected resource file at {outIcon}");
                Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(outIcon));
            }
            finally
            {
                if (Directory.Exists(gradleRoot)) Directory.Delete(gradleRoot, recursive: true);
            }
        }

        [Fact]
        public void AndroidManifestModel_PreservesToolsNamespaceAndDeepClonesWithoutMutation()
        {
            var original = new Unity.Android.Gradle.Manifest.AndroidManifestFile();
            original.Manifest.SetCustomAttribute("xmlns:tools", "http://schemas.android.com/tools");
            var perm = original.Manifest.AddUsesPermission("android.permission.AD_ID");
            perm.SetCustomAttribute("tools:node", "remove");
            var receiver = original.Manifest.Application.AddReceiver("com.example.MyReceiver");
            receiver.Attributes.Exported.Set(false);
            receiver.SetCustomAttribute("tools:replace", "android:exported");

            // GetXmlString must preserve tools: prefixes and must not mutate Manifest custom attributes.
            Assert.Null(original.Manifest.GetCustomAttribute("xmlns:android"));
            string xml = Unity.Android.Gradle.Manifest.AndroidManifestUtils.GetXmlString(original);
            Assert.Null(original.Manifest.GetCustomAttribute("xmlns:android"));
            Assert.Contains("xmlns:android=\"http://schemas.android.com/apk/res/android\"", xml);
            Assert.Contains("xmlns:tools=\"http://schemas.android.com/tools\"", xml);
            Assert.Contains("tools:node=\"remove\"", xml);
            Assert.Contains("tools:replace=\"android:exported\"", xml);

            // Deep copy constructor preserves all data and isolates mutations from the original.
            var clone = new Unity.Android.Gradle.Manifest.AndroidManifestFile(original);
            Assert.Single(clone.Manifest.UsesPermissionList);
            Assert.Equal("android.permission.AD_ID", clone.Manifest.UsesPermissionList[0].Attributes.Name.Get());
            Assert.Equal("remove", clone.Manifest.UsesPermissionList[0].GetCustomAttribute("tools:node")?.Value);
            Assert.Single(clone.Manifest.Application.ReceiverList);
            Assert.Equal("com.example.MyReceiver", clone.Manifest.Application.ReceiverList[0].Attributes.Name.Get());
            Assert.Equal(false, clone.Manifest.Application.ReceiverList[0].Attributes.Exported.Get());

            clone.Manifest.Application.ReceiverList[0].Attributes.Name.Set("com.example.ClonedReceiver");
            Assert.Equal("com.example.MyReceiver", original.Manifest.Application.ReceiverList[0].Attributes.Name.Get());
        }

        sealed class SanitizedLibAndCopyModifier : AndroidProjectFilesModifier
        {
            public override int callbackOrder => 8;

            public override AndroidProjectFilesModifierContext Setup()
            {
                var ctx = new AndroidProjectFilesModifierContext();
                ctx.AddFileToCopy("Assets/Extra/config.txt", "unityLibrary/src/main/assets/config.txt");
                ctx.Outputs.AddManifestFile("unityLibrary/my-sdk.androidlib/src/main/AndroidManifest.xml");
                ctx.Outputs.AddManifestFile("unityLibrary/src/main/AndroidManifest.xml");
                return ctx;
            }

            public override void OnModifyAndroidProjectFiles(AndroidProjectFiles projectFiles)
            {
                var libManifest = new Unity.Android.Gradle.Manifest.AndroidManifestFile();
#pragma warning disable CS0618
                libManifest.Manifest.Attributes.Package.Set("com.example.legacy.lib");
#pragma warning restore CS0618
                libManifest.Manifest.Application.AddMetaDataValue("sdk.key", "sdk.val");
                projectFiles.SetManifestFile("unityLibrary/my-sdk.androidlib/src/main/AndroidManifest.xml", libManifest);

                var appFragment = new Unity.Android.Gradle.Manifest.AndroidManifestFile();
                appFragment.Manifest.SetCustomAttribute("xmlns:tools", "http://schemas.android.com/tools");
                appFragment.Manifest.Application.Attributes.Debuggable.Set(false);
                appFragment.Manifest.Application.SetCustomAttribute("tools:replace", "android:debuggable");
                projectFiles.SetManifestFile("unityLibrary/src/main/AndroidManifest.xml", appFragment);
            }
        }

        [Fact]
        public void AndroidProjectFilesModifier_RoutesSanitizedAndroidlibStripsPackageAndResolvesProjectRelativeCopy()
        {
            string root = Path.Combine(Path.GetTempPath(), "unbound-gradle-sanitized-" + Guid.NewGuid().ToString("N"));
            string projectDir = Path.Combine(root, "proj");
            string gradleRoot = Path.Combine(root, "gradle");
            string appDir = Path.Combine(gradleRoot, "app");
            string sanitizedLibDir = Path.Combine(gradleRoot, "androidlib_0_my_sdk");
            string decoyLibDir = Path.Combine(gradleRoot, "androidlib_1_foo_bar");
            Directory.CreateDirectory(Path.Combine(projectDir, "Assets", "Extra"));
            Directory.CreateDirectory(Path.Combine(appDir, "src", "main"));
            Directory.CreateDirectory(Path.Combine(sanitizedLibDir, "src", "main"));
            Directory.CreateDirectory(Path.Combine(decoyLibDir, "src", "main"));
            File.WriteAllText(Path.Combine(projectDir, "Assets", "Extra", "config.txt"), "hello-copy");
            File.WriteAllText(
                Path.Combine(appDir, "src", "main", "AndroidManifest.xml"),
                "<manifest xmlns:android=\"http://schemas.android.com/apk/res/android\"><application /></manifest>");

            string prevProjectPath = UnityEngine.ProjectInfo.ProjectPath;
            try
            {
                UnityEngine.ProjectInfo.ProjectPath = projectDir;

                // Ensure suffix false-match is prevented (`bar.androidlib` must NOT match `androidlib_1_foo_bar`).
                string barOut = BuildCallbackPipeline.ResolveAndroidGradleOutputPath(
                    appDir, gradleRoot, "unityLibrary/bar.androidlib/src/main/AndroidManifest.xml");
                Assert.DoesNotContain("androidlib_1_foo_bar", barOut);

                // Ensure sanitized match works (`my-sdk.androidlib` -> `androidlib_0_my_sdk`).
                string sdkOut = BuildCallbackPipeline.ResolveAndroidGradleOutputPath(
                    appDir, gradleRoot, "unityLibrary/my-sdk.androidlib/src/main/AndroidManifest.xml");
                Assert.Equal(Path.Combine(sanitizedLibDir, "src", "main", "AndroidManifest.xml"), sdkOut);

                var asm = new[] { typeof(AndroidBuildCallbacksTests).Assembly };
                BuildCallbackPipeline.RunPostGenerateGradleAndroidProject(asm, appDir);

                // Library manifest must be written to sanitized dir with AGP 8 `package` stripped.
                Assert.True(File.Exists(sdkOut));
                string libXml = File.ReadAllText(sdkOut);
                Assert.Contains("sdk.key", libXml);
                Assert.DoesNotContain("package=", libXml);

                // Project-relative AddFileToCopy source must resolve via ProjectInfo.ProjectPath.
                string copied = Path.Combine(appDir, "src", "main", "assets", "config.txt");
                Assert.True(File.Exists(copied));
                Assert.Equal("hello-copy", File.ReadAllText(copied));

                // Main app manifest merge must preserve xmlns:tools and application attributes.
                string mergedAppXml = File.ReadAllText(Path.Combine(appDir, "src", "main", "AndroidManifest.xml"));
                Assert.Contains("xmlns:tools=\"http://schemas.android.com/tools\"", mergedAppXml);
                Assert.Contains("android:debuggable=\"false\"", mergedAppXml);
                Assert.Contains("tools:replace=\"android:debuggable\"", mergedAppXml);
            }
            finally
            {
                UnityEngine.ProjectInfo.ProjectPath = prevProjectPath;
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        }
    }
}
