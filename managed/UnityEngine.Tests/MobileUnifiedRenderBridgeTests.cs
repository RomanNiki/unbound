using System;
using Unbound.Runtime;
using UnityEngine;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>
    /// Verifies that Android and iOS players drive the unified <see cref="FrameBuilder"/> ->
    /// <see cref="GfxStream"/> (<c>CommandStream</c>) pipeline rather than a separate mobile
    /// draw-list bridge, and that NativeAOT-safe sprite metadata parsing works without reflection.
    /// </summary>
    [Collection("Frames")]
    public class MobileUnifiedRenderBridgeTests
    {
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public void StandaloneMobilePlayersDriveUnifiedFrameBuilderAndCommandStream(bool isAndroid, bool isIos)
        {
            bool prevAndroid = ProjectInfo.IsAndroidPlayer;
            bool prevIos = ProjectInfo.IsIosPlayer;

            GameObject camGo = null;
            GameObject cubeGo = null;
            Mesh mesh = null;
            Material mat = null;
            try
            {
                ProjectInfo.IsAndroidPlayer = isAndroid;
                ProjectInfo.IsIosPlayer = isIos;
                Assert.True(ProjectInfo.IsStandalonePlayer);

                Screen.SetInitialSize(720, 1280);
                FrameBuilder.EnsureRegistered();

                camGo = new GameObject("MobileUnifiedCam");
                var cam = camGo.AddComponent<Camera>();
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.2f, 0.3f, 0.4f, 1f);
                camGo.transform.position = new Vector3(0f, 0f, -5f);

                cubeGo = new GameObject("MobileUnifiedMesh");
                var mf = cubeGo.AddComponent<MeshFilter>();
                var mr = cubeGo.AddComponent<MeshRenderer>();
                mesh = new Mesh
                {
                    vertices = new[] { Vector3.zero, Vector3.right, Vector3.up },
                    normals = new[] { Vector3.back, Vector3.back, Vector3.back },
                };
                mesh.SetTriangles(new[] { 0, 1, 2 }, 0);
                mf.sharedMesh = mesh;
                mat = new Material(Shader.Create("Standard", 2000));
                mr.sharedMaterial = mat;

                long flushesBefore = GfxStream.FlushCount;
                PlayerLoopDriver.StepStandaloneFrame(1f / 60f);
                long flushesAfter = GfxStream.FlushCount;

                Assert.True(flushesAfter > flushesBefore, "Expected unified GfxStream flush on mobile player.");
                Assert.True(FrameBuilder.s_DrawCount >= 1, "Expected FrameBuilder to emit MeshRenderer draw on mobile.");
            }
            finally
            {
                if (cubeGo != null) Object.DestroyImmediate(cubeGo);
                if (camGo != null) Object.DestroyImmediate(camGo);
                if (mesh != null) Object.DestroyImmediate(mesh);
                if (mat != null) Object.DestroyImmediate(mat);
                ProjectInfo.IsAndroidPlayer = prevAndroid;
                ProjectInfo.IsIosPlayer = prevIos;
            }
        }

        [Fact]
        public void ParseImportedSpritesAotHandlesAtlasEntriesAndEmptyLists()
        {
            const string json = """
                {
                  "name": "HeroAtlas",
                  "sprites": [
                    {
                      "fileId": 21300000,
                      "name": "Hero_Idle_0",
                      "spriteId": "abc123",
                      "rect": [0, 0, 64, 64],
                      "pivot": [0.5, 0.25],
                      "border": [2, 3, 4, 5],
                      "pixelsPerUnit": 32,
                      "meshType": 1,
                      "polygon": false
                    }
                  ]
                }
                """;
            var tex = new Texture2D(64, 64);
            try
            {
                var parsed = AssetImporters.ParseImportedSpritesAot(tex, "Fallback", json);
                Assert.Single(parsed);
                var (fileId, sprite) = parsed[0];
                Assert.Equal(21300000L, fileId);
                Assert.Equal("Hero_Idle_0", sprite.name);
                Assert.Equal(new Rect(0f, 0f, 64f, 64f), sprite.rect);
                Assert.Equal(32f, sprite.pixelsPerUnit);
                Assert.Equal(new Vector4(2f, 3f, 4f, 5f), sprite.border);

                // Control: empty sprite payload returns cleanly without reflection exceptions.
                var empty = AssetImporters.ParseImportedSpritesAot(tex, "Empty", """{"name":"Empty","sprites":[]}""");
                Assert.Empty(empty);
            }
            finally
            {
                Object.DestroyImmediate(tex);
            }
        }
    }
}
