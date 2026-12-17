using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Unbound.Runtime;
using Unity.Profiling;
using Unity.Profiling.Editor;
using UnityEditor.Profiling;
using UnityEditor.VFX;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.VFX;
using Xunit;

namespace UnityEngine.Tests
{
    public class VfxProfTests
    {
        sealed class CapturingLogHandler : ILogHandler
        {
            public readonly List<string> Messages = new();
            public void LogFormat(LogType logType, UnityEngine.Object context, string format, params object[] args) =>
                Messages.Add(args != null && args.Length > 0 ? string.Format(format, args) : format);
            public void LogException(Exception exception, UnityEngine.Object context) =>
                Messages.Add(exception?.ToString() ?? "");
        }

        sealed class TestLocalizationResource : ProfilerModuleMetadataAttribute.IResource
        {
            public string GetLocalizedString(string key) => "Localized:" + key;
        }

        [Fact]
        public void VfxManager_BatchAndSettings()
        {
            uint origCap = VFXManager.maxCapacity;
            uint origLife = VFXManager.batchEmptyLifetime;
            bool origScene = VFXManager.renderInSceneView;
            try
            {
                Assert.Equal(100000000u, origCap);
                Assert.Equal(300u, origLife);
                Assert.True(origScene);
                Assert.Equal("", VFXManager.renderPipeSettingsPath);

                VFXManager.maxCapacity = 50000u;
                VFXManager.batchEmptyLifetime = 120u;
                VFXManager.renderInSceneView = false;
                Assert.Equal(50000u, VFXManager.maxCapacity);
                Assert.Equal(120u, VFXManager.batchEmptyLifetime);
                Assert.False(VFXManager.renderInSceneView);
            }
            finally
            {
                VFXManager.maxCapacity = origCap;
                VFXManager.batchEmptyLifetime = origLife;
                VFXManager.renderInSceneView = origScene;
            }

            // Load non-default ProjectSettings/VFXManager.asset fields
            var prevProject = ProjectInfo.ProjectPath;
            var temp = Path.Combine(Path.GetTempPath(), "unbound-vfxmgr-yaml-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(temp, "ProjectSettings"));
                const string yaml = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!193 &1\nVFXManager:\n  m_ObjectHideFlags: 0\n  m_RenderPipeSettingsPath: Assets/CustomRP\n  m_FixedTimeStep: 0.02\n  m_MaxDeltaTime: 0.1\n  m_MaxScrubTime: 45\n  m_MaxCapacity: 12345\n  m_BatchEmptyLifetime: 77\n";
                File.WriteAllText(Path.Combine(temp, "ProjectSettings", "VFXManager.asset"), yaml);
                ProjectInfo.ProjectPath = temp;
                SettingsAssets.Reset();
                VFXManager.ResetForTests();

                Assert.Equal(12345u, VFXManager.maxCapacity);
                Assert.Equal(77u, VFXManager.batchEmptyLifetime);
                Assert.Equal("Assets/CustomRP", VFXManager.renderPipeSettingsPath);
            }
            finally
            {
                ProjectInfo.ProjectPath = prevProject;
                SettingsAssets.Reset();
                VFXManager.ResetForTests();
                try { Directory.Delete(temp, true); } catch { }
            }

            Assert.Throws<ArgumentNullException>(() => VFXManager.GetBatchedEffectInfo(null));
            Assert.Throws<ArgumentNullException>(() => VFXManager.GetBatchedEffectInfos(null));
            var list = new List<VFXBatchedEffectInfo> { default };
            VFXManager.GetBatchedEffectInfos(list);
            Assert.Empty(list);
            VFXManager.FlushEmptyBatches();

            // Destroyed asset throws MissingReferenceException; unbacked asset throws ArgumentNullException; live asset emits Stubs.NotImplemented / Stubs.Ignored.
            var liveAsset = VisualEffectAsset.Create();
            var destroyedAsset = VisualEffectAsset.Create();
            UnityEngine.Object.DestroyImmediate(destroyedAsset);
            var go = new GameObject("VfxLiveBatchTest");
            var vfx = go.AddComponent<VisualEffect>();
            var prevLog = Debug.unityLogger.logHandler;
            var capture = new CapturingLogHandler();
            Debug.unityLogger.logHandler = capture;
            try
            {
                Assert.Throws<MissingReferenceException>(() => VFXManager.GetBatchedEffectInfo(destroyedAsset));
                if (Compat.UncreatedObjectWrappersMeasured)
                    Assert.Throws<ArgumentNullException>(() => VFXManager.GetBatchedEffectInfo(new VisualEffectAsset()));

                Stubs.Forget("UnityEngine.VFX.VFXManager.GetBatchedEffectInfo");
                _ = VFXManager.GetBatchedEffectInfo(liveAsset);
                Assert.Contains(capture.Messages, m => m.Contains("VFXManager.GetBatchedEffectInfo", StringComparison.Ordinal));

                vfx.visualEffectAsset = liveAsset;
                capture.Messages.Clear();
                Stubs.Forget("VFXManager.GetBatchedEffectInfos");
                VFXManager.GetBatchedEffectInfos(list);
                Assert.Empty(list);
                Assert.Contains(capture.Messages, m => m.Contains("VFXManager.GetBatchedEffectInfos", StringComparison.Ordinal));

                // Bound-asset VisualEffect profiling and marker queries emit loud Stubs.NotImplemented;
                // RecreateData is implemented and emits no stub warning.
                capture.Messages.Clear();
                Stubs.Forget("UnityEngine.VFX.VisualEffect.IsRegisteredForProfiling");
                Stubs.Forget("UnityEngine.VFX.VisualEffect.RegisterForProfiling");
                Stubs.Forget("UnityEngine.VFX.VisualEffect.UnregisterForProfiling");
                Stubs.Forget("UnityEngine.VFX.VisualEffect.RecreateData");
                Stubs.Forget("UnityEngine.VFX.VisualEffect.GetCPUEffectMarkerName");
                Stubs.Forget("UnityEngine.VFX.VisualEffect.GetCPUSystemMarkerName");
                Stubs.Forget("UnityEngine.VFX.VisualEffect.GetGPUTaskMarkerName");
                Assert.False(vfx.IsRegisteredForProfiling());
                vfx.RegisterForProfiling();
                Assert.False(vfx.IsRegisteredForProfiling());
                vfx.UnregisterForProfiling();
                Assert.False(vfx.IsRegisteredForProfiling());
                vfx.RecreateData();
                _ = vfx.GetCPUEffectMarkerName(0);
                _ = vfx.GetCPUEffectMarkerName(VisualEffect.VFXCPUEffectMarkers.FullUpdate);
                _ = vfx.GetCPUSystemMarkerName("SysA");
                _ = vfx.GetGPUTaskMarkerName("SysA", 0);
                Assert.Contains(capture.Messages, m => m.Contains("VisualEffect.IsRegisteredForProfiling", StringComparison.Ordinal));
                Assert.Contains(capture.Messages, m => m.Contains("VisualEffect.RegisterForProfiling", StringComparison.Ordinal));
                Assert.Contains(capture.Messages, m => m.Contains("VisualEffect.UnregisterForProfiling", StringComparison.Ordinal));
                Assert.DoesNotContain(capture.Messages, m => m.Contains("VisualEffect.RecreateData", StringComparison.Ordinal));
                Assert.Contains(capture.Messages, m => m.Contains("VisualEffect.GetCPUEffectMarkerName", StringComparison.Ordinal));
                Assert.Contains(capture.Messages, m => m.Contains("VisualEffect.GetCPUSystemMarkerName", StringComparison.Ordinal));
                Assert.Contains(capture.Messages, m => m.Contains("VisualEffect.GetGPUTaskMarkerName", StringComparison.Ordinal));
            }
            finally
            {
                Debug.unityLogger.logHandler = prevLog;
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(liveAsset);
            }
        }

        [Fact]
        public void VisualEffect_ProfilingAndMarkers()
        {
            var go = new GameObject("VfxProfTest");
            var vfx = go.AddComponent<VisualEffect>();
            try
            {
                Assert.True(vfx.IsRegisteredForProfiling());
                vfx.RegisterForProfiling();
                Assert.True(vfx.IsRegisteredForProfiling());
                vfx.UnregisterForProfiling();
                Assert.False(vfx.IsRegisteredForProfiling());
                vfx.RegisterForProfiling();
                Assert.False(vfx.IsRegisteredForProfiling());
                vfx.RecreateData();

                Assert.Throws<ArgumentException>(() => vfx.GetCPUEffectMarkerName(0));
                Assert.Throws<ArgumentException>(() => vfx.GetCPUEffectMarkerName(VisualEffect.VFXCPUEffectMarkers.FullUpdate));
                Assert.Throws<ArgumentException>(() => vfx.GetCPUSystemMarkerName("SysA"));
                Assert.Throws<ArgumentException>(() => vfx.GetGPUTaskMarkerName("SysA", 0));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }

            bool origRb = VisualEffectUtility.renderBounds;
            try
            {
                VisualEffectUtility.renderBounds = !origRb;
                Assert.Equal(!origRb, VisualEffectUtility.renderBounds);
            }
            finally
            {
                VisualEffectUtility.renderBounds = origRb;
            }
        }

        [Fact]
        public void VfxExpressionMeshAndTexture_MatchMeasuredLayoutAndColor()
        {
            var mesh = new Mesh
            {
                vertices = new[] { new Vector3(1f, 2f, 3f), new Vector3(4f, 5f, 6f), new Vector3(7f, 8f, 9f) },
                normals = new[] { Vector3.up, Vector3.right, Vector3.forward },
                uv = new[] { new Vector2(0.25f, 0.75f), new Vector2(0.5f, 1f), new Vector2(0f, 0f) },
                colors = new[] { new Color(0.2f, 0.4f, 0.6f, 0.8f), Color.white, Color.black },
                triangles = new[] { 0, 2, 1 },
            };
            try
            {
                Assert.Equal(3u, VFXExpressionMesh.GetVertexCount(mesh));
                Assert.Equal(0u, VFXExpressionMesh.GetIndexFormat(mesh));
                Assert.Equal(3u, VFXExpressionMesh.GetIndexCount(mesh));
                Assert.Equal(2u, VFXExpressionMesh.GetIndex(mesh, 1u, 0u));

                uint stride = VFXExpressionMesh.GetVertexStride(mesh, 0u);
                uint posOff = VFXExpressionMesh.GetChannelOffset(mesh, 0u);
                uint posInfos = VFXExpressionMesh.GetChannelInfos(mesh, 0u);
                uint colOff = VFXExpressionMesh.GetChannelOffset(mesh, 3u);
                uint colInfos = VFXExpressionMesh.GetChannelInfos(mesh, 3u);
                uint uvOff = VFXExpressionMesh.GetChannelOffset(mesh, 4u);
                uint uvInfos = VFXExpressionMesh.GetChannelInfos(mesh, 4u);

                Assert.Equal(12u, stride);
                Assert.Equal(768u, posInfos);
                Assert.Equal(1024u, colInfos);
                Assert.Equal(512u, uvInfos);
                Assert.Equal(uint.MaxValue, VFXExpressionMesh.GetChannelInfos(mesh, 7u));

                Assert.Equal(4f, VFXExpressionMesh.GetFloat(mesh, stride + posOff, posInfos));
                Assert.Equal(new Vector3(4f, 5f, 6f), VFXExpressionMesh.GetFloat3(mesh, stride + posOff, posInfos));
                Assert.Equal(new Vector2(0.25f, 0.75f), VFXExpressionMesh.GetFloat2(mesh, uvOff, uvInfos));
                var f4 = VFXExpressionMesh.GetFloat4(mesh, colOff, colInfos);
                Assert.Equal(20f, Mathf.Round(f4.x * 100f));
                Assert.Equal(40f, Mathf.Round(f4.y * 100f));
                Assert.Equal(60f, Mathf.Round(f4.z * 100f));
                Assert.Equal(80f, Mathf.Round(f4.w * 100f));
                var c0 = VFXExpressionMesh.GetColor(mesh, colOff, colInfos);
                Assert.Equal(3f, Mathf.Round(c0.x * 100f));
                Assert.Equal(13f, Mathf.Round(c0.y * 100f));
                Assert.Equal(32f, Mathf.Round(c0.z * 100f));
                Assert.Equal(80f, Mathf.Round(c0.w * 100f));

                Assert.Equal(0u, VFXExpressionMesh.GetVertexCount(null));
                Assert.Equal(0u, VFXExpressionMesh.GetIndexCount(null));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(mesh);
            }

            var tRgba = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            var tFloat = new Texture2D(2, 2, TextureFormat.RGBAFloat, false);
            var t3d = new Texture3D(2, 2, 2, TextureFormat.RGBA32, false);
            var tCube = new Cubemap(2, TextureFormat.RGBA32, false);
            var t2dArr = new Texture2DArray(2, 2, 2, TextureFormat.RGBA32, false);
            var tCubeArr = new CubemapArray(2, 2, TextureFormat.RGBA32, false);
            var tDestroyed = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            UnityEngine.Object.DestroyImmediate(tDestroyed);
            var rtUnorm = new RenderTexture(4, 4, 0, GraphicsFormat.R8G8B8A8_UNorm);
            var rtDepth = new RenderTexture(4, 4, 24, GraphicsFormat.None);
            try
            {
                Assert.Equal((uint)TextureFormat.RGBA32, VFXExpressionTexture.GetTextureFormat(tRgba));
                Assert.Equal((uint)TextureFormat.RGBAFloat, VFXExpressionTexture.GetTextureFormat(tFloat));
                Assert.Equal((uint)TextureFormat.RGBA32, VFXExpressionTexture.GetTextureFormat(t3d));
                Assert.Equal((uint)TextureFormat.RGBA32, VFXExpressionTexture.GetTextureFormat(tCube));
                Assert.Equal(uint.MaxValue, VFXExpressionTexture.GetTextureFormat(t2dArr));
                Assert.Equal(uint.MaxValue, VFXExpressionTexture.GetTextureFormat(tCubeArr));
                Assert.Equal(uint.MaxValue, VFXExpressionTexture.GetTextureFormat(tDestroyed));
                Assert.Equal(uint.MaxValue, VFXExpressionTexture.GetTextureFormat(rtUnorm));
                Assert.Equal(uint.MaxValue, VFXExpressionTexture.GetTextureFormat(rtDepth));
                Assert.Equal(uint.MaxValue, VFXExpressionTexture.GetTextureFormat(null));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(tRgba);
                UnityEngine.Object.DestroyImmediate(tFloat);
                UnityEngine.Object.DestroyImmediate(t3d);
                UnityEngine.Object.DestroyImmediate(tCube);
                UnityEngine.Object.DestroyImmediate(t2dArr);
                UnityEngine.Object.DestroyImmediate(tCubeArr);
                UnityEngine.Object.DestroyImmediate(rtUnorm);
                UnityEngine.Object.DestroyImmediate(rtDepth);
            }
        }

        [Fact]
        public void ProfilerDescriptorsAndSelection_MatchMeasuredBehavior()
        {
            var c1 = new ProfilerCounterDescriptor("MyCounter", "Scripts");
            Assert.Equal("MyCounter", c1.Name);
            Assert.Equal("Scripts", c1.CategoryName);
            Assert.Equal("MyCounter (Scripts)", c1.ToString());

            var c2 = new ProfilerCounterDescriptor("DrawCalls", ProfilerCategory.Render);
            Assert.Equal("DrawCalls", c2.Name);
            Assert.Equal("Render", c2.CategoryName);

            var attrDefault = new ProfilerModuleMetadataAttribute("Default Module");
            Assert.Equal("Profiler.Custom", attrDefault.IconPath);
            Assert.Throws<ArgumentNullException>(() => new ProfilerModuleMetadataAttribute("X", null));
            Assert.Throws<ArgumentException>(() => new ProfilerModuleMetadataAttribute("X", typeof(object)));
            var attrLoc = new ProfilerModuleMetadataAttribute("MyKey", typeof(TestLocalizationResource));
            Assert.Equal("Localized:MyKey", attrLoc.DisplayName);

            var attr = new ProfilerModuleMetadataAttribute("Custom Module") { IconPath = "Icons/Test.png" };
            Assert.Equal("Custom Module", attr.DisplayName);
            Assert.Equal("Icons/Test.png", attr.IconPath);

            Assert.True(ProfilerModuleChartType.StackedArea.IsStackedChartType());
            Assert.True(ProfilerModuleChartType.StackedTimeArea.IsStackedChartType());
            Assert.False(ProfilerModuleChartType.Line.IsStackedChartType());

            var sel1 = new ProfilerTimeSampleSelection(5, null, "Main Thread", 1234UL, 7, "MySample");
            Assert.Equal(5, sel1.frameIndex);
            Assert.Equal("", sel1.threadGroupName);
            Assert.Equal("Main Thread", sel1.threadName);
            Assert.Equal(1234UL, sel1.threadId);
            Assert.Equal(7, sel1.rawSampleIndex);
            Assert.Single(sel1.rawSampleIndices);
            Assert.Equal("MySample", sel1.sampleDisplayName);
            Assert.Null(sel1.markerNamePath);
            Assert.Null(sel1.markerIdPath);
            Assert.Equal(0, sel1.markerPathDepth);

            var sel2 = new ProfilerTimeSampleSelection(9, "", "Worker 0", 99UL, new[] { 3, 5, 8 }, "BatchSample");
            Assert.Equal(3, sel2.rawSampleIndex);
            Assert.Equal(new[] { 3, 5, 8 }, sel2.rawSampleIndices);
            sel2.frameIndexIsSafe = true;
            Assert.Equal(9, sel2.safeFrameIndex);

            var copy = new ProfilerTimeSampleSelection(sel2);
            Assert.Equal(9, copy.frameIndex);
            Assert.Equal(3, copy.rawSampleIndex);
            Assert.Equal("BatchSample", copy.sampleDisplayName);
            Assert.False(copy.frameIndexIsSafe);
            Assert.Equal(-1, copy.safeFrameIndex);

            // Matching-length paths compute markerPathDepth; mismatched or one-sided null paths throw ArgumentException (matching Unity SampleSelection.cs).
            var nameField = typeof(ProfilerTimeSampleSelection).GetField("m_MarkerNamePath", BindingFlags.Instance | BindingFlags.NonPublic);
            var idField = typeof(ProfilerTimeSampleSelection).GetField("m_MarkerIdPath", BindingFlags.Instance | BindingFlags.NonPublic);
            nameField.SetValue(sel2, new List<string> { "A", "B" });
            idField.SetValue(sel2, new List<int> { 1, 2 });
            var copyPaths = new ProfilerTimeSampleSelection(sel2);
            Assert.Equal(2, copyPaths.markerPathDepth);
            idField.SetValue(sel2, new List<int> { 1 });
            Assert.Throws<ArgumentException>(() => new ProfilerTimeSampleSelection(sel2));
            idField.SetValue(sel2, null);
            Assert.Throws<ArgumentException>(() => new ProfilerTimeSampleSelection(sel2));
            nameField.SetValue(sel2, null);
            idField.SetValue(sel2, new List<int> { 1 });
            Assert.Throws<ArgumentException>(() => new ProfilerTimeSampleSelection(sel2));

            Assert.Throws<ArgumentOutOfRangeException>(() => new ProfilerTimeSampleSelection(-1, "", "Main", 0, 0));
            Assert.Throws<ArgumentNullException>(() => new ProfilerTimeSampleSelection(0, "", null, 0, 0));
            Assert.Throws<ArgumentException>(() => new ProfilerTimeSampleSelection(0, "", "", 0, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ProfilerTimeSampleSelection(0, "", "Main", 0, -1));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ProfilerTimeSampleSelection(0, "", "Main", 0, new[] { 0, -2 }));
            Assert.Throws<ArgumentNullException>(() => new ProfilerTimeSampleSelection(0, "", "Main", 0, (IList<int>)null));
            Assert.Throws<ArgumentException>(() => new ProfilerTimeSampleSelection(0, "", "Main", 0, Array.Empty<int>()));
            Assert.Throws<ArgumentNullException>(() => new ProfilerTimeSampleSelection(null));
        }
    }
}
