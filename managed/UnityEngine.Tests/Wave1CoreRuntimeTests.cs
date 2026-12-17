using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.Scripting.ScriptCompilation;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection("Engine")]
    public class Wave1CoreRuntimeTests : IDisposable
    {
        readonly bool m_PrevPlaying;
        readonly bool m_PrevBatchMode;
        readonly bool m_PrevAndroid;
        readonly bool m_PrevIos;
        readonly int m_PrevWidth;
        readonly int m_PrevHeight;
        readonly FullScreenMode m_PrevFullScreenMode;
        readonly Func<string, string, string> m_PrevResCall;

        public Wave1CoreRuntimeTests()
        {
            m_PrevPlaying = EditorSession.IsPlaying;
            m_PrevBatchMode = Application.s_BatchMode;
            m_PrevAndroid = ProjectInfo.IsAndroidPlayer;
            m_PrevIos = ProjectInfo.IsIosPlayer;
            m_PrevWidth = Screen.width;
            m_PrevHeight = Screen.height;
            m_PrevFullScreenMode = Screen.fullScreenMode;
            m_PrevResCall = Screen.s_ResolutionCallForTests;
        }

        public void Dispose()
        {
            EditorSession.IsPlaying = m_PrevPlaying;
            Application.s_BatchMode = m_PrevBatchMode;
            ProjectInfo.IsAndroidPlayer = m_PrevAndroid;
            ProjectInfo.IsIosPlayer = m_PrevIos;
            Screen.s_ResolutionCallForTests = m_PrevResCall;
            Screen.SetInitialSize(m_PrevWidth, m_PrevHeight);
            Screen.fullScreenMode = m_PrevFullScreenMode;
            CompilationPipeline.s_IsCompiling = false;
            CompilationPipeline.s_CompilationPending = false;
            TouchScreenKeyboard.s_Active = null;
        }

        [Fact]
        public void Application_IsPlaying_RespectsPlayModeAndPersistentAssets()
        {
            var go = new GameObject("RuntimeProbe");
            var asset = ScriptableObject.CreateInstance<TestAsset>();
            asset.IsPersistentAsset = true;
            try
            {
                ProjectInfo.IsAndroidPlayer = false;
                ProjectInfo.IsIosPlayer = false;

                EditorSession.IsPlaying = true;
                Assert.True(Application.IsPlaying(go));
                Assert.False(Application.IsPlaying(asset));
                Assert.False(Application.IsPlaying(null));

                // Edit mode control: runtime/scene objects are NOT playing in Edit Mode.
                EditorSession.IsPlaying = false;
                Assert.False(Application.IsPlaying(go));
                Assert.False(Application.IsPlaying(asset));
                Assert.False(Application.IsPlaying(null));

                // Standalone mobile players are always playing for runtime objects.
                ProjectInfo.IsAndroidPlayer = true;
                Assert.True(Application.IsPlaying(go));
                Assert.False(Application.IsPlaying(asset));
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(asset);
            }
        }

        [Fact]
        public void MobilePlatformIdentity_ReportsHandheldAndSandboxedForAndroidAndIos()
        {
            ProjectInfo.IsAndroidPlayer = false;
            ProjectInfo.IsIosPlayer = false;
            Assert.Equal(DeviceType.Desktop, SystemInfo.deviceType);
            Assert.Equal(ApplicationInstallMode.Editor, Application.installMode);
            Assert.Equal(ApplicationSandboxType.NotSandboxed, Application.sandboxType);

            ProjectInfo.IsAndroidPlayer = true;
            Assert.Equal(DeviceType.Handheld, SystemInfo.deviceType);
            Assert.Equal(ApplicationInstallMode.DeveloperBuild, Application.installMode);
            Assert.Equal(ApplicationSandboxType.Sandboxed, Application.sandboxType);

            ProjectInfo.IsAndroidPlayer = false;
            ProjectInfo.IsIosPlayer = true;
            Assert.Equal(DeviceType.Handheld, SystemInfo.deviceType);
            Assert.Equal(ApplicationInstallMode.DeveloperBuild, Application.installMode);
            Assert.Equal(ApplicationSandboxType.Sandboxed, Application.sandboxType);
        }

        [Fact]
        public void SystemInfo_SupportsRenderTextureFormat_RejectsInvalidAndMapsXrFormats()
        {
            Assert.True(SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGB32));
            Assert.True(SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.Depth));
            Assert.True(SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.Shadowmap));
            Assert.True(SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.DefaultHDR));
            Assert.True(SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.BGRA10101010_XR));
            Assert.True(SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.BGR101010_XR));

            Assert.False(SystemInfo.SupportsRenderTextureFormat((RenderTextureFormat)(-1)));
            Assert.False(SystemInfo.SupportsRenderTextureFormat((RenderTextureFormat)999));

            Assert.Equal(GraphicsFormat.A10R10G10B10_XRUNormPack32,
                GraphicsFormatUtility.GetGraphicsFormat(RenderTextureFormat.BGRA10101010_XR, false));
            Assert.Equal(GraphicsFormat.R10G10B10_XRUNormPack32,
                GraphicsFormatUtility.GetGraphicsFormat(RenderTextureFormat.BGR101010_XR, false));
            Assert.Equal(GraphicsFormat.None,
                GraphicsFormatUtility.GetGraphicsFormat((RenderTextureFormat)999, false));
        }

        [Fact]
        public void InternalEditorUtility_BatchModeAndHumanControl_FollowApplicationBatchMode()
        {
            Application.s_BatchMode = false;
            Assert.False(InternalEditorUtility.inBatchMode);
            Assert.True(InternalEditorUtility.isHumanControllingUs);

            Application.s_BatchMode = true;
            Assert.True(InternalEditorUtility.inBatchMode);
            Assert.False(InternalEditorUtility.isHumanControllingUs);
        }

        [Fact]
        public void EditorApplication_CompilationAndUpdatingFlags_TrackLiveOperations()
        {
            Assert.False(EditorApplication.isCompiling);
            Assert.False(EditorCompilationInterface.IsCompilationInProgress());
            Assert.False(EditorCompilationInterface.IsCompilationPending());

            CompilationPipeline.RequestScriptCompilation();
            Assert.True(EditorCompilationInterface.IsCompilationPending());
            Assert.False(EditorApplication.isCompiling);

            bool sawCompiling = false;
            bool sawInProgress = false;
            Action<object> onStart = _ =>
            {
                sawCompiling = EditorApplication.isCompiling;
                sawInProgress = EditorCompilationInterface.IsCompilationInProgress();
            };
            CompilationPipeline.compilationStarted += onStart;
            try
            {
                CompilationPipeline.RaiseCompilation(Array.Empty<CompilationPipeline.CompiledAssembly>());
            }
            finally
            {
                CompilationPipeline.compilationStarted -= onStart;
            }

            Assert.True(sawCompiling);
            Assert.True(sawInProgress);
            Assert.False(EditorApplication.isCompiling);
            Assert.False(EditorCompilationInterface.IsCompilationInProgress());
            Assert.False(EditorCompilationInterface.IsCompilationPending());

            Assert.False(EditorApplication.isUpdating);
            AssetDatabase.s_RefreshDepth++;
            try
            {
                Assert.True(EditorApplication.isUpdating);
            }
            finally
            {
                AssetDatabase.s_RefreshDepth--;
            }
            Assert.False(EditorApplication.isUpdating);
        }

        [Fact]
        public void Screen_SetResolution_SynchronizesDimensionsFullScreenModeAndHostRpc()
        {
            var calls = new List<(string Method, string Payload)>();
            Screen.s_ResolutionCallForTests = (m, p) =>
            {
                calls.Add((m, p));
                return "{}";
            };
            Screen.ResetRenderingResolutionForTests();
            Screen.fullScreenMode = FullScreenMode.Windowed;
            calls.Clear();

            Assert.False(Screen.fullScreen);
            Assert.Equal(FullScreenMode.Windowed, Screen.fullScreenMode);

            Screen.fullScreen = true;
            Assert.True(Screen.fullScreen);
            Assert.Equal(FullScreenMode.FullScreenWindow, Screen.fullScreenMode);
            Assert.Single(calls);
            Assert.Equal("screen-resolution", calls[0].Method);

            Screen.fullScreenMode = FullScreenMode.ExclusiveFullScreen;
            Assert.True(Screen.fullScreen);
            // Setting fullScreen = true while already in ExclusiveFullScreen preserves the mode.
            Screen.fullScreen = true;
            Assert.Equal(FullScreenMode.ExclusiveFullScreen, Screen.fullScreenMode);

            Screen.SetResolution(1600, 900, FullScreenMode.Windowed, new RefreshRate { numerator = 120, denominator = 1 });
            Assert.Equal(1600, Screen.width);
            Assert.Equal(900, Screen.height);
            Assert.False(Screen.fullScreen);
            Assert.Equal(FullScreenMode.Windowed, Screen.fullScreenMode);
            Assert.Contains("\"width\":1600,\"height\":900,\"fullScreenMode\":3,\"refreshNumerator\":120,\"refreshDenominator\":1",
                calls[^1].Payload);

            Screen.SetResolution(1920, 1080, true);
            Assert.Equal(1920, Screen.width);
            Assert.Equal(1080, Screen.height);
            Assert.True(Screen.fullScreen);
            Assert.Equal(FullScreenMode.FullScreenWindow, Screen.fullScreenMode);

            // Non-positive dimensions do not clobber Screen.width/height.
            Screen.SetResolution(0, -10, FullScreenMode.MaximizedWindow);
            Assert.Equal(1920, Screen.width);
            Assert.Equal(1080, Screen.height);
            Assert.True(Screen.fullScreen);
            Assert.Equal(FullScreenMode.MaximizedWindow, Screen.fullScreenMode);
        }

        [Fact]
        public void TouchScreenKeyboard_MobileSupportAndVisibility_FollowsPlatformAndActiveState()
        {
            ProjectInfo.IsAndroidPlayer = false;
            ProjectInfo.IsIosPlayer = false;
            Assert.False(TouchScreenKeyboard.isSupported);
            Assert.False(TouchScreenKeyboard.isInPlaceEditingAllowed);
            var desktopKb = TouchScreenKeyboard.Open("hello");
            Assert.False(TouchScreenKeyboard.visible);
            desktopKb.active = false;

            ProjectInfo.IsAndroidPlayer = true;
            Assert.True(TouchScreenKeyboard.isSupported);
            Assert.True(TouchScreenKeyboard.isInPlaceEditingAllowed);
            var mobileKb = TouchScreenKeyboard.Open("hello");
            Assert.True(TouchScreenKeyboard.visible);
            var secondKb = TouchScreenKeyboard.Open("world");
            Assert.False(mobileKb.active);
            Assert.Equal(TouchScreenKeyboard.Status.LostFocus, mobileKb.status);
            Assert.True(secondKb.active);
            Assert.True(TouchScreenKeyboard.visible);
            secondKb.active = false;
            Assert.False(TouchScreenKeyboard.visible);

            ProjectInfo.IsAndroidPlayer = false;
            ProjectInfo.IsIosPlayer = true;
            Assert.True(TouchScreenKeyboard.isSupported);
            Assert.False(TouchScreenKeyboard.isInPlaceEditingAllowed);
        }

        sealed class TestAsset : ScriptableObject { }
    }
}
