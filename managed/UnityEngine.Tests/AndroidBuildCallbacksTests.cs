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
    }
}
