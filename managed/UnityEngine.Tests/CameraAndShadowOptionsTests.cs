using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine.Rendering;
using Xunit;

namespace UnityEngine.Tests
{
    public class CameraAndShadowOptionsTests
    {
        [Fact]
        public void ForceIntoRenderTexture_RoutesScreenCameraToIntermediate_WithDirectControl()
        {
            var go = new GameObject("ForceRtCamera");
            var cam = go.AddComponent<Camera>();
            cam.targetTexture = null;
            cam.allowHDR = false;
            cam.allowMSAA = false;
            cam.clearFlags = CameraClearFlags.SolidColor;

            RenderTexture seenDirect = null;
            RenderTexture seenForced = null;
            RenderTexture seenExplicit = null;
            var explicitRt = new RenderTexture(32, 32, 24);
            var prevActive = RenderTexture.active;
            int prevAA = QualitySettings.antiAliasing;
            Camera.CameraCallback captureDirect = c => { if (c == cam) seenDirect = RenderTexture.active; };
            Camera.CameraCallback captureForced = c => { if (c == cam) seenForced = RenderTexture.active; };
            Camera.CameraCallback captureExplicit = c => { if (c == cam) seenExplicit = RenderTexture.active; };

            try
            {
                QualitySettings.antiAliasing = 0;

                // Control: screen camera without HDR/MSAA/image effects draws directly to screen (active == null).
                cam.forceIntoRenderTexture = false;
                Camera.onPostRender += captureDirect;
                try { cam.Render(); }
                finally { Camera.onPostRender -= captureDirect; }
                Assert.Null(seenDirect);
                Assert.Null(RenderTexture.active);

                // Enabled: forceIntoRenderTexture allocates an intermediate RenderTexture during rendering and resolves back to screen.
                cam.forceIntoRenderTexture = true;
                Camera.onPostRender += captureForced;
                try { cam.Render(); }
                finally { Camera.onPostRender -= captureForced; }
                Assert.NotNull(seenForced);
                Assert.Null(RenderTexture.active);

                // Edge case: command buffer on a forceIntoRenderTexture screen camera sees the intermediate RT, not ScreenStandIn.
                RenderTexture seenWithCb = null;
                RenderTexture seenStandInWithCb = null;
                using (var cb = new CommandBuffer { name = "ForceRtCheck" })
                {
                    cam.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, cb);
                    Camera.CameraCallback captureCb = c =>
                    {
                        if (c == cam)
                        {
                            seenWithCb = RenderTexture.active;
                            seenStandInWithCb = RenderTexture.ScreenStandIn;
                        }
                    };
                    Camera.onPostRender += captureCb;
                    try { cam.Render(); }
                    finally
                    {
                        Camera.onPostRender -= captureCb;
                        cam.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, cb);
                    }
                }
                Assert.NotNull(seenWithCb);
                Assert.Null(seenStandInWithCb);

                // Edge case: when targetTexture is already set, forceIntoRenderTexture keeps using it directly.
                cam.targetTexture = explicitRt;
                Camera.onPostRender += captureExplicit;
                try { cam.Render(); }
                finally { Camera.onPostRender -= captureExplicit; }
                Assert.Same(explicitRt, seenExplicit);
            }
            finally
            {
                cam.targetTexture = null;
                QualitySettings.antiAliasing = prevAA;
                RenderTexture.active = prevActive;
                Object.DestroyImmediate(explicitRt);
                Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void UseJitteredProjectionMatrixForTransparentRendering_SwapsAndRestoresProjection()
        {
            var go = new GameObject("JitterCamera");
            var cam = go.AddComponent<Camera>();
            var rt = new RenderTexture(32, 32, 24);
            cam.targetTexture = rt;
            cam.allowHDR = false;
            cam.allowMSAA = false;

            var baseProj = Matrix4x4.Perspective(60f, 1f, 0.3f, 100f);
            var jitteredProj = baseProj;
            jitteredProj.m02 += 0.05f;
            jitteredProj.m12 -= 0.03f;
            cam.nonJitteredProjectionMatrix = baseProj;
            cam.projectionMatrix = jitteredProj;

            Matrix4x4 opaqueProj = default;
            Matrix4x4 transparentProj = default;
            Matrix4x4 postRenderProj = default;
            bool sawOpaque = false, sawTransparent = false, sawPost = false;

            Action<Camera, bool> onPlanes = (c, transparent) =>
            {
                if (c != cam) return;
                if (!transparent) { opaqueProj = Immediate.Projection; sawOpaque = true; }
                else { transparentProj = Immediate.Projection; sawTransparent = true; }
            };
            Camera.CameraCallback onPost = c =>
            {
                if (c != cam) return;
                postRenderProj = Immediate.Projection;
                sawPost = true;
            };

            var prevPlanes = FrameBuilder.CameraPlanes;
            FrameBuilder.CameraPlanes += onPlanes;
            Camera.onPostRender += onPost;
            try
            {
                // Control: default true keeps the jittered projection through both opaque and transparent passes.
                Assert.True(cam.useJitteredProjectionMatrixForTransparentRendering);
                cam.Render();
                Assert.True(sawOpaque && sawTransparent && sawPost);
                Assert.Equal(jitteredProj, opaqueProj);
                Assert.Equal(jitteredProj, transparentProj);
                Assert.Equal(jitteredProj, postRenderProj);

                // Disabled: opaque keeps jittered projection, transparent swaps to nonJitteredProjectionMatrix,
                // and post-render restores jittered projection.
                sawOpaque = sawTransparent = sawPost = false;
                cam.useJitteredProjectionMatrixForTransparentRendering = false;
                cam.Render();
                Assert.True(sawOpaque && sawTransparent && sawPost);
                Assert.Equal(jitteredProj, opaqueProj);
                Assert.Equal(baseProj, transparentProj);
                Assert.Equal(jitteredProj, postRenderProj);
            }
            finally
            {
                FrameBuilder.CameraPlanes = prevPlanes;
                Camera.onPostRender -= onPost;
                cam.targetTexture = null;
                Object.DestroyImmediate(rt);
                Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void ShadowNearPlaneOffset_ChangesDirectionalCascadeProjection_AndClampsNegative()
        {
            var go = new GameObject("ShadowCam");
            var cam = go.AddComponent<Camera>();
            cam.transform.position = Vector3.zero;
            cam.transform.rotation = Quaternion.identity;
            cam.fieldOfView = 60f;
            cam.nearClipPlane = 0.3f;
            cam.farClipPlane = 100f;

            var lightRot = Matrix4x4.TRS(Vector3.zero, Quaternion.Euler(50f, -30f, 0f), Vector3.one);
            try
            {
                Assert.True(CullingResults.DirectionalShadowSlice(
                    cam, lightRot, 0, 1, new Vector3(1f, 0f, 0f), 512, 50f,
                    out _, out var projDefault, out var sphere, out _, nearPlaneOffset: 3f));
                Assert.True(CullingResults.DirectionalShadowSlice(
                    cam, lightRot, 0, 1, new Vector3(1f, 0f, 0f), 512, 50f,
                    out _, out var projLarge, out _, out _, nearPlaneOffset: 10f));
                Assert.True(CullingResults.DirectionalShadowSlice(
                    cam, lightRot, 0, 1, new Vector3(1f, 0f, 0f), 512, 50f,
                    out _, out var projZero, out _, out _, nearPlaneOffset: 0f));
                Assert.True(CullingResults.DirectionalShadowSlice(
                    cam, lightRot, 0, 1, new Vector3(1f, 0f, 0f), 512, 50f,
                    out _, out var projNegative, out _, out _, nearPlaneOffset: -5f));

                float r = sphere.w;
                float expectedDefaultRange = 2.3f * r - (0.1f * r - 30f);
                float expectedLargeRange = 2.3f * r - (0.1f * r - 100f);

                // Ortho m22 = -2 / (zFar - zNear). Larger nearPlaneOffset pushes zNear further back, increasing depth range.
                Assert.Equal(-2f / expectedDefaultRange, projDefault.m22, 5);
                Assert.Equal(-2f / expectedLargeRange, projLarge.m22, 5);
                Assert.NotEqual(projDefault.m22, projLarge.m22);
                Assert.Equal(projZero, projNegative);

                // Built-in shadow renderer uses QualitySettings.shadowNearPlaneOffset without emitting a stub warning.
                float prevOffset = QualitySettings.shadowNearPlaneOffset;
                var prevShadows = QualitySettings.shadows;
                var lightGo = new GameObject("DirLight");
                var light = lightGo.AddComponent<Light>();
                light.type = LightType.Directional;
                light.shadows = LightShadows.Hard;
                var rt = new RenderTexture(32, 32, 24);
                cam.targetTexture = rt;
                var warnings = new List<string>();
                Application.LogCallback capture = (msg, _, type) =>
                {
                    if (type == LogType.Warning && msg.Contains("QualitySettings.shadowNearPlaneOffset"))
                        warnings.Add(msg);
                };
                Application.logMessageReceived += capture;
                try
                {
                    QualitySettings.shadows = ShadowQuality.All;
                    QualitySettings.shadowNearPlaneOffset = 10f;
                    cam.Render();
                    Assert.Empty(warnings);
                }
                finally
                {
                    Application.logMessageReceived -= capture;
                    QualitySettings.shadowNearPlaneOffset = prevOffset;
                    QualitySettings.shadows = prevShadows;
                    cam.targetTexture = null;
                    Object.DestroyImmediate(rt);
                    Object.DestroyImmediate(lightGo);
                }
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }
    }
}
