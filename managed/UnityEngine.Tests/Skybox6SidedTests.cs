using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Unbound.Runtime;
using UnityEngine.Rendering;
using Xunit;

namespace UnityEngine.Tests
{
    public class Skybox6SidedTests : IDisposable
    {
        readonly Dictionary<string, string> m_Shaders = new Dictionary<string, string>();
        readonly Func<string, string, string> m_PrevDeclCall;
        readonly int? m_PrevDeclFrame;
        readonly Func<string, string> m_PrevPassCall;

        public Skybox6SidedTests()
        {
            m_PrevDeclCall = ShaderDeclarations.s_CallForTests;
            m_PrevDeclFrame = ShaderDeclarations.s_FrameForTests;
            m_PrevPassCall = ShaderPassInfo.s_CallForTests;
            ShaderDeclarations.ResetForTests();
            ShaderDeclarations.s_FrameForTests = 1;
            ShaderDeclarations.s_CallForTests = CallDecl;
            ShaderPassInfo.s_CallForTests = null;
        }

        public void Dispose()
        {
            ShaderDeclarations.s_CallForTests = m_PrevDeclCall;
            ShaderDeclarations.s_FrameForTests = m_PrevDeclFrame;
            ShaderDeclarations.ResetForTests();
            ShaderPassInfo.s_CallForTests = m_PrevPassCall;
        }

        string CallDecl(string method, string request)
        {
            using var doc = JsonDocument.Parse(request);
            if (method == "shader-declarations"
                && m_Shaders.TryGetValue(doc.RootElement.GetProperty("name").GetString(), out var json))
                return json;
            return "{\"found\":false,\"subshaders_known\":false,\"keywords_known\":false,\"transient\":false,\"reason\":\"\",\"subshaders\":[],\"keywords\":[]}";
        }

        void RegisterShader(string name, int passCount, params (string Key, string Value)[] tags)
        {
            string tagsJson = "[" + string.Join(",", tags.Select(t => $"[\"{t.Key}\",\"{t.Value}\"]")) + "]";
            string passesJson = "[" + string.Join(",", Enumerable.Range(0, passCount).Select(i => $"{{\"name\":\"Pass{i}\",\"tags\":[]}}")) + "]";
            m_Shaders[name] = $"{{\"found\":true,\"subshaders_known\":true,\"keywords_known\":true,\"transient\":false,\"reason\":\"\",\"subshaders\":[{{\"tags\":{tagsJson},\"passes\":{passesJson},\"lod\":0,\"runs\":true}}],\"keywords\":[]}}";
        }

        [Fact]
        public void SkyboxCubeMeshMatchesUnity6000_0SixFacesAndInwardWinding()
        {
            var mesh = FrameBuilder.SkyboxCubeMesh();
            try
            {
                Assert.Equal(6, mesh.subMeshCount);
                Assert.Equal(24, mesh.vertices.Length);
                Assert.Equal(24, mesh.uv.Length);
                Assert.Equal(24, mesh.colors32.Length);

                // Expected face plane normals pointing inward toward origin (0,0,0):
                // 0: Front (+Z -> inward -Z), 1: Back (-Z -> +Z), 2: Left (+X -> -X),
                // 3: Right (-X -> +X), 4: Up (+Y -> -Y), 5: Down (-Y -> +Y).
                var expectedInward = new[]
                {
                    new Vector3(0f, 0f, -1f),
                    new Vector3(0f, 0f, 1f),
                    new Vector3(-1f, 0f, 0f),
                    new Vector3(1f, 0f, 0f),
                    new Vector3(0f, -1f, 0f),
                    new Vector3(0f, 1f, 0f),
                };

                var verts = mesh.vertices;
                var uvs = mesh.uv;
                var cols = mesh.colors32;
                for (int face = 0; face < 6; face++)
                {
                    var tris = mesh.GetTriangles(face);
                    Assert.Equal(6, tris.Length);

                    // Unity left-handed CW winding: Cross(v1 - v0, v2 - v0) points toward viewer (inward).
                    var n0 = Vector3.Cross(verts[tris[1]] - verts[tris[0]], verts[tris[2]] - verts[tris[0]]).normalized;
                    var n1 = Vector3.Cross(verts[tris[4]] - verts[tris[3]], verts[tris[5]] - verts[tris[3]]).normalized;
                    Assert.True(Vector3.Dot(n0, expectedInward[face]) > 0.999f, $"face {face} tri 0 normal {n0}");
                    Assert.True(Vector3.Dot(n1, expectedInward[face]) > 0.999f, $"face {face} tri 1 normal {n1}");

                    int b = face * 4;
                    Assert.Equal(new Vector2(0f, 1f), uvs[b + 0]);
                    Assert.Equal(new Vector2(1f, 1f), uvs[b + 1]);
                    Assert.Equal(new Vector2(1f, 0f), uvs[b + 2]);
                    Assert.Equal(new Vector2(0f, 0f), uvs[b + 3]);
                    for (int k = 0; k < 4; k++)
                        Assert.Equal(new Color32(255, 255, 255, 255), cols[b + k]);
                }
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        [Fact]
        public void UseSixFaceSkyboxSelectsByBackgroundAndPassCountWithoutHardcodedName()
        {
            RegisterShader("Custom/SixPassQueueBg", 6, ("Queue", "Background"));
            RegisterShader("Custom/SixPassRenderTypeBg", 6, ("Queue", "Geometry"), ("RenderType", "Background"));
            RegisterShader("Custom/SixPassPreviewSky", 6, ("Queue", "Geometry"), ("PreviewType", "Skybox"));
            RegisterShader("Custom/SkyboxNameOnly", 6, ("Queue", "Geometry"), ("RenderType", "Opaque"));
            RegisterShader("Custom/SixPassOpaque", 6, ("Queue", "Geometry"), ("RenderType", "Opaque"));
            RegisterShader("Custom/OnePassBg", 1, ("Queue", "Background"), ("RenderType", "Background"));
            RegisterShader("Custom/FourPassBg", 4, ("Queue", "Background"), ("RenderType", "Background"));

            var queueBg = new Material(Shader.Create("Custom/SixPassQueueBg", 1000));
            var rtBg = new Material(Shader.Create("Custom/SixPassRenderTypeBg", 2000));
            var previewSky = new Material(Shader.Create("Custom/SixPassPreviewSky", 2000));
            var skyboxName = new Material(Shader.Create("Custom/SkyboxNameOnly", 2000));
            var opaqueSix = new Material(Shader.Create("Custom/SixPassOpaque", 2000));
            var onePassBg = new Material(Shader.Create("Custom/OnePassBg", 1000));
            var fourPassBg = new Material(Shader.Create("Custom/FourPassBg", 1000));
            try
            {
                Assert.True(FrameBuilder.UseSixFaceSkybox(queueBg, out int p1));
                Assert.Equal(6, p1);

                // Even with custom renderQueue overridden to 2000, RenderType=Background still selects 6-face cube.
                rtBg.renderQueue = 2000;
                Assert.True(FrameBuilder.UseSixFaceSkybox(rtBg, out int p2));
                Assert.Equal(6, p2);

                Assert.True(FrameBuilder.UseSixFaceSkybox(previewSky, out int p3));
                Assert.Equal(6, p3);

                // Name containing "Skybox" with 6 passes also selects 6-face cube (verified in Unity 6000.0.71f1
                // tests/projects/skybox6sided classify.skyName.* vs classify.nonSky.*).
                Assert.True(FrameBuilder.UseSixFaceSkybox(skyboxName, out int pName));
                Assert.Equal(6, pName);

                // Control: 6-pass non-background shader does NOT select 6-face cube.
                Assert.False(FrameBuilder.UseSixFaceSkybox(opaqueSix, out int p4));
                Assert.Equal(6, p4);

                // Control: 1-pass and 4-pass background shaders use the sky sphere, not 6-face cube.
                Assert.False(FrameBuilder.UseSixFaceSkybox(onePassBg, out int p5));
                Assert.Equal(1, p5);
                Assert.False(FrameBuilder.UseSixFaceSkybox(fourPassBg, out int p6));
                Assert.Equal(4, p6);
            }
            finally
            {
                Object.DestroyImmediate(queueBg);
                Object.DestroyImmediate(rtBg);
                Object.DestroyImmediate(previewSky);
                Object.DestroyImmediate(skyboxName);
                Object.DestroyImmediate(opaqueSix);
                Object.DestroyImmediate(onePassBg);
                Object.DestroyImmediate(fourPassBg);
            }
        }

        [Fact]
        public void BuildSkyboxProjectionKeepsCubeCornersInClipRangeAndBehindSceneGeometry()
        {
            var go = new GameObject("SkyProjCam");
            try
            {
                var cam = go.AddComponent<Camera>();
                cam.orthographic = false;
                cam.fieldOfView = 90f;
                cam.aspect = 1f;
                cam.nearClipPlane = 0.3f;
                cam.farClipPlane = 100f;

                var regularProj = Matrix4x4.Perspective(90f, 1f, 0.3f, 100f);
                var skyProj = FrameBuilder.BuildSkyboxProjection(cam, regularProj);
                Assert.Equal(regularProj.m00, skyProj.m00);
                Assert.Equal(regularProj.m11, skyProj.m11);
                Assert.Equal(-1f, skyProj.m22);
                Assert.Equal(-1f, skyProj.m32);
                Assert.Equal(0f, skyProj.m33);

                // Skybox cube scaled by 10 * far: both face center and corner must project to z/w <= 1
                // and strictly behind an opaque object at 0.85 * farClipPlane.
                float scale = cam.farClipPlane * 10f;
                Vector4 faceClip = skyProj * new Vector4(0f, 0f, -scale, 1f);
                Vector4 cornerClip = skyProj * new Vector4(scale, scale, -scale, 1f);
                Vector4 objClip = regularProj * new Vector4(0f, 0f, -85f, 1f);
                float faceZ = faceClip.z / faceClip.w;
                float cornerZ = cornerClip.z / cornerClip.w;
                float objZ = objClip.z / objClip.w;
                Assert.InRange(faceZ, 0.99f, 1f);
                Assert.InRange(cornerZ, 0.99f, 1f);
                Assert.True(faceZ > objZ, $"skybox faceZ ({faceZ}) must be behind object at 0.85*far ({objZ})");

                // Custom perspective projection (e.g. 45-deg FOV via CreateSkyboxRendererList) preserves m00/m11.
                var fov45Proj = Matrix4x4.Perspective(45f, 1f, 0.3f, 100f);
                var customSkyProj = FrameBuilder.BuildSkyboxProjection(cam, fov45Proj);
                Assert.Equal(fov45Proj.m00, customSkyProj.m00);
                Assert.Equal(fov45Proj.m11, customSkyProj.m11);
                Assert.Equal(0f, customSkyProj.m33);

                // Orthographic control: Unity 6000.0.71f1 starts from identity (m00=1, m11=1, m33=1) even for
                // non-square aspect or custom projection (tests/projects/skybox6sided ortho.far1.*, ortho.wide.*,
                // srp.customMatrices.orthoCam.*).
                cam.orthographic = true;
                var orthoSkyProj = FrameBuilder.BuildSkyboxProjection(cam, fov45Proj);
                Assert.Equal(1f, orthoSkyProj.m00);
                Assert.Equal(1f, orthoSkyProj.m11);
                Assert.Equal(-1f, orthoSkyProj.m22);
                Assert.Equal(-1f, orthoSkyProj.m32);
                Assert.Equal(1f, orthoSkyProj.m33);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void DrawSkyboxAndCustomMatrixRendererListRestoreGfxStreamCameraState()
        {
            RegisterShader("Custom/SixSidedRestore", 6, ("Queue", "Background"), ("RenderType", "Background"));
            var mat = new Material(Shader.Create("Custom/SixSidedRestore", 1000));
            var go = new GameObject("SkyRestoreCam");
            var prevSky = RenderSettings.skybox;
            try
            {
                var cam = go.AddComponent<Camera>();
                cam.nearClipPlane = 0.3f;
                cam.farClipPlane = 100f;
                RenderSettings.skybox = mat;

                var origView = Matrix4x4.LookAt(Vector3.zero, Vector3.forward, Vector3.up);
                var origProj = Matrix4x4.Perspective(60f, 1.5f, 0.3f, 100f);
                GfxStream.Camera(origView, origProj, 0u, 0.3f, 100f, true);

                FrameBuilder.DrawSkybox(cam);
                Assert.Equal(origView, GfxStream.Current.View);
                Assert.Equal(origProj, GfxStream.Current.Projection);

                // SRP CreateSkyboxRendererList with custom matrices also restores GfxStream state.
                var customView = Matrix4x4.LookAt(Vector3.zero, Vector3.right, Vector3.up);
                var customProj = Matrix4x4.Perspective(90f, 1f, 0.5f, 200f);
                var list = RendererLists.Skybox(cam, customProj, customView);
                RendererLists.Draw(list);
                Assert.Equal(origView, GfxStream.Current.View);
                Assert.Equal(origProj, GfxStream.Current.Projection);
            }
            finally
            {
                RendererLists.EndFrame();
                RenderSettings.skybox = prevSky;
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(mat);
            }
        }
    }
}
