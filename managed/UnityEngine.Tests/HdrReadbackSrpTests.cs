#pragma warning disable 612, 618
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Unbound.Runtime;
using Unity.Collections;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEditor.Rendering.Analytics;
using UnityEngine;
using UnityEngine.Analytics;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection(CollectibleContexts.Name)]
    public class HdrReadbackSrpTests
    {
        sealed class CollectingLogHandler : ILogHandler
        {
            readonly List<string> m_Messages;
            public CollectingLogHandler(List<string> messages) => m_Messages = messages;
            public void LogFormat(LogType logType, Object context, string format, params object[] args)
                => m_Messages.Add(args == null || args.Length == 0 ? format : string.Format(format, args));
            public void LogException(Exception exception, Object context)
                => m_Messages.Add(exception?.ToString() ?? "");
        }

        [Fact]
        public void ColorPickerHDRConfig_StoresAllFourFields()
        {
            using (TestRelease.Pin(TestRelease.Measured))
            {
                var cfg = new ColorPickerHDRConfig(0.125f, 99f, -10f, 10f);
                Assert.Equal(0.125f, cfg.minBrightness);
                Assert.Equal(99f, cfg.maxBrightness);
                Assert.Equal(-10f, cfg.minExposureValue);
                Assert.Equal(10f, cfg.maxExposureValue);
            }
        }

        [Fact]
        public void ShaderSnippetCompilerAndPlatformKeywordSet_WorkOnMeasuredRelease()
        {
            using (TestRelease.Pin(TestRelease.Measured))
            {
                var snippet = new ShaderSnippetData
                {
                    m_ShaderType = ShaderType.Fragment,
                    m_PassType = PassType.ForwardBase,
                    m_PassName = "Forward",
                    m_Pass = new PassIdentifier(1, 2),
                };
                Assert.Equal(ShaderType.Fragment, snippet.shaderType);
                Assert.Equal(PassType.ForwardBase, snippet.passType);
                Assert.Equal("Forward", snippet.passName);
                Assert.Equal(1u, snippet.pass.SubshaderIndex);
                Assert.Equal(2u, snippet.pass.PassIndex);

                var defSnippet = default(ShaderSnippetData);
                Assert.Equal((ShaderType)0, defSnippet.shaderType);
                Assert.Equal(PassType.Normal, defSnippet.passType);
                Assert.Null(defSnippet.passName);

                var compiler = new ShaderCompilerData
                {
                    m_ShaderRequirements = ShaderRequirements.Compute,
                    m_GraphicsTier = GraphicsTier.Tier3,
                    m_ShaderCompilerPlatform = ShaderCompilerPlatform.Vulkan,
                    m_BuildTarget = BuildTarget.StandaloneLinux64,
                };
                Assert.Equal(ShaderRequirements.Compute, compiler.shaderRequirements);
                Assert.Equal(GraphicsTier.Tier3, compiler.graphicsTier);
                Assert.Equal(ShaderCompilerPlatform.Vulkan, compiler.shaderCompilerPlatform);
                Assert.Equal(BuildTarget.StandaloneLinux64, compiler.buildTarget);

                var pks = default(PlatformKeywordSet);
                Assert.False(pks.IsEnabled(BuiltinShaderDefine.UNITY_NO_DXT5nm));
                pks.Enable(BuiltinShaderDefine.UNITY_NO_DXT5nm);
                pks.Enable(BuiltinShaderDefine.UNITY_ENABLE_REFLECTION_BUFFERS);
                Assert.True(pks.IsEnabled(BuiltinShaderDefine.UNITY_NO_DXT5nm));
                Assert.True(pks.IsEnabled(BuiltinShaderDefine.UNITY_ENABLE_REFLECTION_BUFFERS));
                pks.Disable(BuiltinShaderDefine.UNITY_NO_DXT5nm);
                Assert.False(pks.IsEnabled(BuiltinShaderDefine.UNITY_NO_DXT5nm));
                Assert.True(pks.IsEnabled(BuiltinShaderDefine.UNITY_ENABLE_REFLECTION_BUFFERS));

                // Matches Unity 6000.0 PlatformKeywordSet.ComputeKeywordMask: 32-bit int shift cast to ulong
                var pks32 = default(PlatformKeywordSet);
                pks32.Enable(BuiltinShaderDefine.SHADER_API_GLES31);
                Assert.True(pks32.IsEnabled(BuiltinShaderDefine.SHADER_API_GLES31));
                Assert.True(pks32.IsEnabled(BuiltinShaderDefine.UNITY_NO_DXT5nm));
            }
        }

        [Fact]
        public void GraphicsToolAnalytics_WorkAndHaveExpectedAttributes()
        {
            using (TestRelease.Pin(TestRelease.Measured))
            {
                var l = new GraphicsToolLifetimeAnalytic();
                Assert.NotNull(l);
                GraphicsToolLifetimeAnalytic.WindowOpened<EditorWindow>();
                GraphicsToolLifetimeAnalytic.WindowClosed<EditorWindow>();
                GraphicsToolLifetimeAnalytic.WindowClosed<EditorWindow>();

                var u = new GraphicsToolUsageAnalytic();
                Assert.NotNull(u);
                GraphicsToolUsageAnalytic.ActionPerformed<EditorWindow>("click", new[] { "a", "b" });
                GraphicsToolUsageAnalytic.ActionPerformed<EditorWindow>(null, null);
                GraphicsToolUsageAnalytic.ActionPerformed<EditorWindow>("", null);

                // Null editorWindowType throws NullReferenceException eagerly in Analytic ctor (Unity 6000.0 C#)
                Assert.Throws<NullReferenceException>(() => new GraphicsToolLifetimeAnalytic.Analytic(default));

                var meta = new GraphicsToolLifetimeAnalytic.WindowOpenedMetadata
                {
                    editorWindowType = typeof(EditorWindow),
                    openEditorWindows = new List<string> { "InspectorWindow" },
                    openedTime = DateTime.Now - TimeSpan.FromSeconds(5),
                };
                var la = new GraphicsToolLifetimeAnalytic.Analytic(meta);
                Assert.True(la.TryGatherData(out var lData, out var lErr));
                Assert.NotNull(lData);
                Assert.Null(lErr);
                string lJson = JsonUtility.ToJson(lData);
                Assert.Contains("\"window_id\":\"EditorWindow\"", lJson);
                Assert.Contains("\"seconds_opened\":5", lJson);
                Assert.Contains("\"other_open_windows\":", lJson);
                Assert.Contains("\"InspectorWindow\"", lJson);
                var lAttr = typeof(GraphicsToolLifetimeAnalytic.Analytic).GetCustomAttribute<AnalyticInfoAttribute>();
                Assert.NotNull(lAttr);
                Assert.Equal("uGraphicsToolLifetimeAnalytic", lAttr.eventName);
                Assert.Equal("unity.graphics", lAttr.vendorKey);
                Assert.Equal(2, lAttr.version);
                Assert.Equal(100, lAttr.maxEventsPerHour);
                Assert.Equal(1000, lAttr.maxNumberOfElements);
                Assert.Equal(AnalyticsResult.Ok, EditorAnalytics.SendAnalytic(la));

                var ua = new GraphicsToolUsageAnalytic.Analytic<EditorWindow>("act", new[] { "ctx" });
                Assert.True(ua.TryGatherData(out var uData, out var uErr));
                Assert.NotNull(uData);
                Assert.Null(uErr);
                Assert.Equal("{\"window_id\":\"EditorWindow\",\"action\":\"act\",\"context\":[\"ctx\"]}", JsonUtility.ToJson(uData));
                var uAttr = typeof(GraphicsToolUsageAnalytic.Analytic<EditorWindow>).GetCustomAttribute<AnalyticInfoAttribute>();
                Assert.NotNull(uAttr);
                Assert.Equal("uGraphicsToolUsageAnalytic", uAttr.eventName);
                Assert.Equal("unity.graphics", uAttr.vendorKey);
                Assert.Equal(1, uAttr.version);
                Assert.Equal(100, uAttr.maxEventsPerHour);
                Assert.Equal(1000, uAttr.maxNumberOfElements);
                Assert.Equal(AnalyticsResult.Ok, EditorAnalytics.SendAnalytic(ua));

                // Duplicate WindowOpened<T> preserves original metadata, GatherCurrentlyOpenWindowNames filters
                // internal vs user-assembly windows (even in namespace UnityEditor), and ClearDomainState strips
                // collectible-domain entries while keeping host entries.
                const string dynWinSrc = @"
public sealed class DynAnalyticWindow : UnityEditor.EditorWindow {}
namespace UnityEditor { public sealed class UserSpoofedNsWindow : EditorWindow {} }
";
                var refs = new List<MetadataReference>
                {
                    MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                    MetadataReference.CreateFromFile(typeof(UnityEngine.Object).Assembly.Location),
                    MetadataReference.CreateFromFile(typeof(EditorWindow).Assembly.Location),
                };
                var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
                foreach (var name in new[] { "System.Runtime.dll", "netstandard.dll" })
                {
                    var p = Path.Combine(runtimeDir, name);
                    if (File.Exists(p)) refs.Add(MetadataReference.CreateFromFile(p));
                }
                using var pe = new MemoryStream();
                var emit = CSharpCompilation.Create("DynAnalyticWinAsm",
                    new[] { CSharpSyntaxTree.ParseText(dynWinSrc) }, refs,
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(pe);
                Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
                pe.Position = 0;

                CollectibleContexts.Use("HdrReadbackSrpDomain", domainAlc =>
                    CollectibleContexts.Use("HdrReadbackSrpOther", otherAlc =>
                    {
                        var openDictField = typeof(GraphicsToolLifetimeAnalytic).GetField("s_WindowOpenedMetadata", BindingFlags.Static | BindingFlags.NonPublic);
                        var openDict = (System.Collections.IDictionary)openDictField.GetValue(null);
                        EditorWindow internalWin = null;
                        EditorWindow postOpenInternalWin = null;
                        EditorWindow selfWin = null;
                        EditorWindow userWin = null;
                        EditorWindow userNsWin = null;
                        try
                        {
                            var dynAsm = domainAlc.LoadFromStream(pe);
                    var dynType = dynAsm.GetType("DynAnalyticWindow");
                    var userNsType = dynAsm.GetType("UnityEditor.UserSpoofedNsWindow");

                    // Exercise GatherCurrentlyOpenWindowNames + IsInternalAssembly directly:
                    // internal built-in window included, T itself excluded, user-assembly windows excluded
                    // even when declared inside namespace UnityEditor.
                    internalWin = ScriptableObject.CreateInstance<InspectorWindow>();
                    internalWin.titleContent = new GUIContent("BuiltinInspectorTitle");
                    selfWin = ScriptableObject.CreateInstance<EditorWindow>();
                    selfWin.titleContent = new GUIContent("SelfEditorWindowTitle");
                    userWin = (EditorWindow)ScriptableObject.CreateInstance(dynType);
                    userWin.titleContent = new GUIContent("UserGlobalTitle");
                    userNsWin = (EditorWindow)ScriptableObject.CreateInstance(userNsType);
                    userNsWin.titleContent = new GUIContent("UserSpoofedNsTitle");

                    var openMethod = typeof(GraphicsToolLifetimeAnalytic).GetMethod("WindowOpened").MakeGenericMethod(dynType);
                    GraphicsToolLifetimeAnalytic.WindowOpened<EditorWindow>();
                    var firstEntry = (GraphicsToolLifetimeAnalytic.WindowOpenedMetadata)openDict[typeof(EditorWindow)];
                    Assert.Contains("BuiltinInspectorTitle", firstEntry.openEditorWindows);
                    Assert.DoesNotContain("SelfEditorWindowTitle", firstEntry.openEditorWindows);
                    Assert.DoesNotContain("UserGlobalTitle", firstEntry.openEditorWindows);
                    Assert.DoesNotContain("UserSpoofedNsTitle", firstEntry.openEditorWindows);

                    // Analytic ctor unions GatherCurrentlyOpenWindowNames (including post-open built-in
                    // windows) without duplicating already-recorded window titles.
                    postOpenInternalWin = ScriptableObject.CreateInstance<InspectorWindow>();
                    postOpenInternalWin.titleContent = new GUIContent("BuiltinSecondInspectorTitle");
                    var filteredAnalytic = new GraphicsToolLifetimeAnalytic.Analytic(firstEntry);
                    Assert.True(filteredAnalytic.TryGatherData(out var filteredData, out _));
                    string filteredJson = JsonUtility.ToJson(filteredData);
                    int firstIdx = filteredJson.IndexOf("\"BuiltinInspectorTitle\"", StringComparison.Ordinal);
                    Assert.True(firstIdx >= 0);
                    Assert.Equal(firstIdx, filteredJson.LastIndexOf("\"BuiltinInspectorTitle\"", StringComparison.Ordinal));
                    Assert.Contains("\"BuiltinSecondInspectorTitle\"", filteredJson);
                    Assert.DoesNotContain("\"SelfEditorWindowTitle\"", filteredJson);
                    Assert.DoesNotContain("\"UserGlobalTitle\"", filteredJson);
                    Assert.DoesNotContain("\"UserSpoofedNsTitle\"", filteredJson);

                    GraphicsToolLifetimeAnalytic.WindowOpened<EditorWindow>();
                    var secondEntry = (GraphicsToolLifetimeAnalytic.WindowOpenedMetadata)openDict[typeof(EditorWindow)];
                    Assert.Equal(firstEntry.openedTime, secondEntry.openedTime);

                    openMethod.Invoke(null, null);
                    Assert.True(openDict.Contains(typeof(EditorWindow)));
                    Assert.True(openDict.Contains(dynType));

                    GraphicsToolLifetimeAnalytic.ClearDomainState(otherAlc);
                    Assert.True(openDict.Contains(typeof(EditorWindow)));
                    Assert.True(openDict.Contains(dynType));

                    GraphicsToolLifetimeAnalytic.ClearDomainState(domainAlc);
                    Assert.True(openDict.Contains(typeof(EditorWindow)));
                    Assert.False(openDict.Contains(dynType));

                    GraphicsToolLifetimeAnalytic.WindowClosed<EditorWindow>();
                    Assert.False(openDict.Contains(typeof(EditorWindow)));
                }
                        finally
                        {
                            if (internalWin != null) Object.DestroyImmediate(internalWin);
                            if (postOpenInternalWin != null) Object.DestroyImmediate(postOpenInternalWin);
                            if (selfWin != null) Object.DestroyImmediate(selfWin);
                            if (userWin != null) Object.DestroyImmediate(userWin);
                            if (userNsWin != null) Object.DestroyImmediate(userNsWin);
                            GraphicsToolLifetimeAnalytic.WindowClosed<EditorWindow>();
                            GraphicsToolLifetimeAnalytic.ClearDomainState(domainAlc);
                        }
                    }));
            }
        }

        [Fact]
        public void AsyncGPUReadback_IntoNativeAsync_NullBufferAndCancelSafetyOnMeasured()
        {
            using (TestRelease.Pin(TestRelease.Measured))
            {
                var arr = new NativeArray<uint>(4, Allocator.Persistent);
                try
                {
                    var slice = new NativeSlice<uint>(arr);
                    Assert.Throws<ArgumentNullException>(() => AsyncGPUReadback.RequestIntoNativeArrayAsync(ref arr, (ComputeBuffer)null));
                    Assert.Throws<ArgumentNullException>(() => AsyncGPUReadback.RequestIntoNativeSliceAsync(ref slice, (GraphicsBuffer)null));

                    // Canceling an Awaitable<AsyncGPUReadbackRequest> before SetResult does not throw.
                    var aw = new Awaitable<AsyncGPUReadbackRequest>();
                    aw.Cancel();
                    aw.SetResult(default);
                    Assert.True(aw.GetAwaiter().IsCompleted);
                    Assert.Throws<OperationCanceledException>(() => aw.GetAwaiter().GetResult());

                    // A second SetResult after completion preserves the first result.
                    var awFirstWins = new Awaitable<int>();
                    awFirstWins.SetResult(42);
                    awFirstWins.SetResult(99);
                    Assert.Equal(42, awFirstWins.GetAwaiter().GetResult());
                }
                finally { arr.Dispose(); }
            }
        }

        [Fact]
        public void UnmeasuredRelease_ReportsNotImplementedForAllNewMembers()
        {
            var expectedKeys = new[]
            {
                "UnityEditor.ColorPickerHDRConfig.ctor",
                "UnityEditor.EditorGUI.ColorField",
                "UnityEditor.EditorGUILayout.ColorField",
                "UnityEditor.MaterialEditor.TexturePropertyWithHDRColor",
                "UnityEngine.Rendering.AsyncGPUReadback.RequestIntoNativeArrayAsync",
                "UnityEngine.Rendering.AsyncGPUReadback.RequestIntoNativeSliceAsync",
                "UnityEngine.Rendering.PlatformKeywordSet.Enable",
                "UnityEngine.Rendering.PlatformKeywordSet.IsEnabled",
                "UnityEngine.Rendering.PlatformKeywordSet.Disable",
                "UnityEditor.Rendering.ShaderSnippetData.shaderType",
                "UnityEditor.Rendering.ShaderSnippetData.passType",
                "UnityEditor.Rendering.ShaderSnippetData.passName",
                "UnityEditor.Rendering.ShaderSnippetData.pass",
                "UnityEditor.Rendering.ShaderCompilerData.shaderRequirements",
                "UnityEditor.Rendering.ShaderCompilerData.graphicsTier",
                "UnityEditor.Rendering.ShaderCompilerData.shaderCompilerPlatform",
                "UnityEditor.Rendering.ShaderCompilerData.buildTarget",
                "UnityEditor.Rendering.Analytics.GraphicsToolLifetimeAnalytic.ctor",
                "UnityEditor.Rendering.Analytics.GraphicsToolLifetimeAnalytic.WindowOpened",
                "UnityEditor.Rendering.Analytics.GraphicsToolLifetimeAnalytic.WindowClosed",
                "UnityEditor.Rendering.Analytics.GraphicsToolLifetimeAnalytic.Analytic.ctor",
                "UnityEditor.Rendering.Analytics.GraphicsToolLifetimeAnalytic.Analytic.TryGatherData",
                "UnityEditor.Rendering.Analytics.GraphicsToolUsageAnalytic.ctor",
                "UnityEditor.Rendering.Analytics.GraphicsToolUsageAnalytic.ActionPerformed",
                "UnityEditor.Rendering.Analytics.GraphicsToolUsageAnalytic.Analytic<T>.ctor",
                "UnityEditor.Rendering.Analytics.GraphicsToolUsageAnalytic.Analytic<T>.TryGatherData",
            };
            foreach (var k in expectedKeys) Stubs.Forget(k);

            var messages = new List<string>();
            var prevHandler = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = new CollectingLogHandler(messages);
            try
            {
                using (TestRelease.Pin(TestRelease.Unmeasured))
                {
                    var cfg = new ColorPickerHDRConfig(1f, 2f, 3f, 4f);
                    Assert.Equal(0f, cfg.minBrightness);

                    Assert.Equal(default, EditorGUI.ColorField(new Rect(0, 0, 100, 18), GUIContent.none, Color.red, true, true, true, null));
                    Assert.Equal(default, EditorGUILayout.ColorField(GUIContent.none, Color.red, true, true, true, (ColorPickerHDRConfig)null, GUILayout.Height(40f)));

                    var me = ScriptableObject.CreateInstance<MaterialEditor>();
                    try { Assert.Equal(default, me.TexturePropertyWithHDRColor(GUIContent.none, null, null, null, true)); }
                    finally { Object.DestroyImmediate(me); }

                    var arr = new NativeArray<uint>(4, Allocator.Persistent);
                    try
                    {
                        var slice = new NativeSlice<uint>(arr);
                        Assert.Null(AsyncGPUReadback.RequestIntoNativeArrayAsync(ref arr, (ComputeBuffer)null));
                        Assert.Null(AsyncGPUReadback.RequestIntoNativeSliceAsync(ref slice, (ComputeBuffer)null));
                    }
                    finally { arr.Dispose(); }

                    var pks = default(PlatformKeywordSet);
                    pks.Enable(BuiltinShaderDefine.UNITY_NO_DXT5nm);
                    Assert.False(pks.IsEnabled(BuiltinShaderDefine.UNITY_NO_DXT5nm));
                    pks.Disable(BuiltinShaderDefine.UNITY_NO_DXT5nm);

                    var snippet = new ShaderSnippetData { m_ShaderType = ShaderType.Vertex, m_PassType = PassType.ForwardBase, m_PassName = "P" };
                    Assert.Equal(default, snippet.shaderType);
                    Assert.Equal(default, snippet.passType);
                    Assert.Null(snippet.passName);
                    Assert.Equal(default, snippet.pass);

                    var compiler = new ShaderCompilerData { m_ShaderRequirements = ShaderRequirements.Compute, m_GraphicsTier = GraphicsTier.Tier3, m_ShaderCompilerPlatform = ShaderCompilerPlatform.Vulkan, m_BuildTarget = BuildTarget.StandaloneLinux64 };
                    Assert.Equal(default, compiler.shaderRequirements);
                    Assert.Equal(default, compiler.graphicsTier);
                    Assert.Equal(default, compiler.shaderCompilerPlatform);
                    Assert.Equal(default, compiler.buildTarget);

                    _ = new GraphicsToolLifetimeAnalytic();
                    GraphicsToolLifetimeAnalytic.WindowOpened<EditorWindow>();
                    GraphicsToolLifetimeAnalytic.WindowClosed<EditorWindow>();
                    var la = new GraphicsToolLifetimeAnalytic.Analytic(default);
                    Assert.False(la.TryGatherData(out _, out _));

                    _ = new GraphicsToolUsageAnalytic();
                    GraphicsToolUsageAnalytic.ActionPerformed<EditorWindow>("a", null);
                    var ua = new GraphicsToolUsageAnalytic.Analytic<EditorWindow>("a", null);
                    Assert.False(ua.TryGatherData(out _, out _));
                }

                foreach (var k in expectedKeys)
                    Assert.Contains(messages, m => m.Contains(k, StringComparison.Ordinal));
            }
            finally
            {
                Debug.unityLogger.logHandler = prevHandler;
                foreach (var k in expectedKeys) Stubs.Forget(k);
            }
        }
    }
}
