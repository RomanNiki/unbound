using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Unbound.Runtime;
using UnityEngine.Rendering;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    /// <summary>
    /// ScreenSpaceOverlay canvas draw matrices emitted by <see cref="FrameBuilder.DrawOverlayCanvases"/>:
    /// <c>unity_ObjectToWorld</c> is identity while <c>UNITY_MATRIX_P</c> carries
    /// <c>ortho * rootCanvas.localToWorldMatrix</c> (matching Unity 6000.0.71f1), coalescing camera
    /// commands per root canvas and re-driving root rects when rendering into a resized target.
    /// </summary>
    [Collection("Frames")]
    public unsafe class CanvasOverlayMatricesTests : IDisposable
    {
        const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
        static readonly FieldInfo s_NativeApi = typeof(Native).GetField("s_Api", PrivateStatic);
        static readonly FieldInfo s_NativeReady = typeof(Native).GetField("s_Ready", PrivateStatic);
        static readonly FieldInfo s_PassInfoCache = typeof(ShaderPassInfo).GetField("s_Cache", PrivateStatic);

        const byte SetTargetOp = 3;
        const byte ClearOp = 4;
        const byte ViewportOp = 5;
        const byte CameraOp = 6;
        const byte DrawOp = 9;
        const byte DrawSetupOp = 22;
        const byte DefaultRenderingLayerOp = 41;
        const byte DefineStringOp = 44;
        const byte DrawFlagReuseProperties = 32;

        record struct CameraRecord(Matrix4x4 View, Matrix4x4 Projection, uint Flags);
        record struct DrawRecord(ulong Mesh, ulong Material, Matrix4x4 Model, int CameraIndex);

        static readonly List<CameraRecord> s_Cameras = new();
        static readonly List<DrawRecord> s_Draws = new();
        static int s_ShaderSeq;

        readonly object m_PreviousApi, m_PreviousReady;
        readonly List<Object> m_Owned = new();
        readonly Material m_Material;
        readonly string m_ShaderDrawnName;

        static CanvasOverlayMatricesTests()
        {
            foreach (var type in new[] { typeof(FrameBuilder), typeof(Material), typeof(CanvasSystem) })
                RuntimeHelpers.RunClassConstructor(type.TypeHandle);
        }

        public CanvasOverlayMatricesTests()
        {
            s_Cameras.Clear();
            s_Draws.Clear();
            m_PreviousApi = s_NativeApi.GetValue(null);
            m_PreviousReady = s_NativeReady.GetValue(null);
            try
            {
                var api = new NativeApi
                {
                    Version = NativeApi.CurrentVersion,
                    Call = &Call,
                    FreeBuffer = &Free,
                    SubmitCommands = &Submit,
                    ReleaseMaterial = &Release,
                    ReleaseTexture = &Release,
                    ReleaseMesh = &Release,
                    UploadMesh = &UploadMesh,
                    UpdateMaterial = &UpdateMaterial,
                    UploadTexture = &UploadTexture,
                };
                Native.Initialize(&api);
                string shaderName = $"Tests/CanvasOverlayMatrices/S{++s_ShaderSeq}";
                var shader = Shader.Create(shaderName, 3000);
                m_ShaderDrawnName = shader.DrawnName;
                var info = new ShaderPassInfo { Found = true, DrawnShader = shader.name };
                info.Passes.Add(("", new Dictionary<string, string>()));
                ((IDictionary)s_PassInfoCache.GetValue(null))[(m_ShaderDrawnName, Shader.globalRenderPipeline)] = info;
                m_Material = Own(new Material(shader) { name = shaderName, m_Handle = 9400 + (ulong)s_ShaderSeq, m_Dirty = false });
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            GfxStream.Flush();
            for (int i = m_Owned.Count - 1; i >= 0; i--)
                if (m_Owned[i]) Object.DestroyImmediate(m_Owned[i], true);
            if (m_ShaderDrawnName != null)
                ((IDictionary)s_PassInfoCache.GetValue(null)).Remove((m_ShaderDrawnName, Shader.globalRenderPipeline));
            s_NativeReady.SetValue(null, m_PreviousReady);
            s_NativeApi.SetValue(null, m_PreviousApi);
        }

        T Own<T>(T o) where T : Object
        {
            m_Owned.Add(o);
            return o;
        }

        Canvas CreateOverlayCanvas(string name, float scaleFactor, int sortingOrder, params string[] childNames)
        {
            var go = Own(new GameObject(name, typeof(RectTransform)));
            var canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.scaleFactor = scaleFactor;
            canvas.sortingOrder = sortingOrder;
            foreach (var childName in childNames)
            {
                var child = new GameObject(childName, typeof(RectTransform), typeof(CanvasRenderer));
                child.transform.SetParent(canvas.transform, false);
                var cr = child.GetComponent<CanvasRenderer>();
                var mesh = Own(new Mesh());
                mesh.vertices = new[] { Vector3.zero, new Vector3(0, 10, 0), new Vector3(10, 10, 0), new Vector3(10, 0, 0) };
                mesh.triangles = new[] { 0, 1, 2, 2, 3, 0 };
                cr.SetMesh(mesh);
                cr.materialCount = 1;
                cr.SetMaterial(m_Material, 0);
            }
            return canvas;
        }

        static void AssertMatrixNear(Matrix4x4 expected, Matrix4x4 actual, float eps = 1e-4f)
        {
            for (int i = 0; i < 16; i++)
                Assert.True(Mathf.Abs(expected[i] - actual[i]) <= eps,
                    $"Matrix element [{i}] mismatch: expected {expected[i]}, got {actual[i]}");
        }

        [Fact]
        public void OverlayCanvasEmitsIdentityModelAndCanvasToWorldInProjection()
        {
            var prevScreen = Screen.PushTemporarySize(1280, 720);
            try
            {
                var canvas = CreateOverlayCanvas("OverlayMain", 1.6f, 0, "QuadA", "QuadB");
                CanvasSystem.DriveRootRects();
                Canvas.ForceUpdateCanvases();
                CanvasSystem.UpdateDepths();

                var expectedCanvasToWorld = canvas.transform.localToWorldMatrix;
                Assert.NotEqual(Matrix4x4.identity, expectedCanvasToWorld);
                var expectedProj = Matrix4x4.Ortho(0, 1280, 0, 720, -100000f, 100000f) * expectedCanvasToWorld;

                GfxStream.Flush();
                s_Cameras.Clear();
                s_Draws.Clear();

                FrameBuilder.DrawOverlayCanvases(null, UISubset.UIToolkit_UGUI);
                GfxStream.Flush();

                var matchingDraws = s_Draws.FindAll(d => d.Material == m_Material.m_Handle);
                Assert.Equal(2, matchingDraws.Count);
                // Both draws share one CameraOp for their root canvas and carry identity unity_ObjectToWorld.
                Assert.Equal(matchingDraws[0].CameraIndex, matchingDraws[1].CameraIndex);
                foreach (var draw in matchingDraws)
                {
                    AssertMatrixNear(Matrix4x4.identity, draw.Model);
                    var cam = s_Cameras[draw.CameraIndex];
                    AssertMatrixNear(Matrix4x4.identity, cam.View);
                    AssertMatrixNear(expectedProj, cam.Projection);
                    Assert.NotEqual(0u, cam.Flags & GfxStream.CameraOverlay);
                }
            }
            finally
            {
                Screen.PopTemporarySize(prevScreen);
            }
        }

        [Fact]
        public void DistinctOverlayCanvasesEmitSeparateProjectionsWithIdentityModel()
        {
            var prevScreen = Screen.PushTemporarySize(1000, 600);
            try
            {
                var canvasA = CreateOverlayCanvas("OverlayA", 1.0f, 1, "A");
                var canvasB = CreateOverlayCanvas("OverlayB", 2.5f, 2, "B");
                CanvasSystem.DriveRootRects();
                Canvas.ForceUpdateCanvases();
                CanvasSystem.UpdateDepths();

                var ortho = Matrix4x4.Ortho(0, 1000, 0, 600, -100000f, 100000f);
                var projA = ortho * canvasA.transform.localToWorldMatrix;
                var projB = ortho * canvasB.transform.localToWorldMatrix;

                GfxStream.Flush();
                s_Cameras.Clear();
                s_Draws.Clear();

                FrameBuilder.DrawOverlayCanvases(null, UISubset.UIToolkit_UGUI);
                GfxStream.Flush();

                var draws = s_Draws.FindAll(d => d.Material == m_Material.m_Handle);
                Assert.Equal(2, draws.Count);
                Assert.NotEqual(draws[0].CameraIndex, draws[1].CameraIndex);
                AssertMatrixNear(Matrix4x4.identity, draws[0].Model);
                AssertMatrixNear(Matrix4x4.identity, draws[1].Model);
                AssertMatrixNear(projA, s_Cameras[draws[0].CameraIndex].Projection);
                AssertMatrixNear(projB, s_Cameras[draws[1].CameraIndex].Projection);
            }
            finally
            {
                Screen.PopTemporarySize(prevScreen);
            }
        }

        [Fact]
        public void ResizedOverlayTargetDrivesRootRectToTargetSizeAndRestoresAfterward()
        {
            var prevScreen = Screen.PushTemporarySize(1280, 720);
            var target = Own(new RenderTexture(880, 550, 0));
            try
            {
                var canvas = CreateOverlayCanvas("OverlayResized", 2.0f, 0, "Quad");
                CanvasSystem.DriveRootRects();
                Canvas.ForceUpdateCanvases();
                CanvasSystem.UpdateDepths();

                Assert.Equal(new Vector3(640f, 360f, 0f), canvas.transform.position);

                GfxStream.Flush();
                s_Cameras.Clear();
                s_Draws.Clear();

                FrameBuilder.DrawOverlayCanvases(null, UISubset.UIToolkit_UGUI, target);
                GfxStream.Flush();

                // During the offscreen draw, the root canvas was centered on 880x550 -> (440, 275, 0) with scale 2.
                var expectedAtTarget = Matrix4x4.TRS(new Vector3(440f, 275f, 0f), Quaternion.identity, Vector3.one * 2.0f);
                var expectedProj = Matrix4x4.Ortho(0, 880, 0, 550, -100000f, 100000f) * expectedAtTarget;

                var draw = Assert.Single(s_Draws.FindAll(d => d.Material == m_Material.m_Handle));
                AssertMatrixNear(Matrix4x4.identity, draw.Model);
                AssertMatrixNear(expectedProj, s_Cameras[draw.CameraIndex].Projection);

                // After returning, Screen and root canvas position are restored to 1280x720.
                Assert.Equal(1280, Screen.width);
                Assert.Equal(720, Screen.height);
                Assert.Equal(new Vector3(640f, 360f, 0f), canvas.transform.position);
            }
            finally
            {
                Screen.PopTemporarySize(prevScreen);
            }
        }

        [UnmanagedCallersOnly]
        static void Submit(byte* commands, long length)
        {
            if (commands == null || length <= 0) return;
            var span = new ReadOnlySpan<byte>(commands, (int)length);
            int p = 0;
            while (p < span.Length)
            {
                byte op = span[p++];
                switch (op)
                {
                    case SetTargetOp:
                        if (p + 24 > span.Length) return;
                        p += 24;
                        break;
                    case ClearOp:
                        if (p + 25 > span.Length) return;
                        p += 25;
                        break;
                    case ViewportOp:
                        if (p + 16 > span.Length) return;
                        p += 16;
                        break;
                    case CameraOp:
                        if (p + 132 > span.Length) return;
                        var view = MemoryMarshal.Read<Matrix4x4>(span.Slice(p, 64));
                        var proj = MemoryMarshal.Read<Matrix4x4>(span.Slice(p + 64, 64));
                        uint flags = BitConverter.ToUInt32(span.Slice(p + 128, 4));
                        int camSize = 132 + ((flags & GfxStream.CameraClipPlanes) != 0 ? 8 : 0);
                        if (p + camSize > span.Length) return;
                        s_Cameras.Add(new CameraRecord(view, proj, flags));
                        p += camSize;
                        break;
                    case DefineStringOp:
                        if (p + 8 > span.Length) return;
                        int len = (int)BitConverter.ToUInt32(span.Slice(p + 4, 4));
                        p += 8 + len;
                        if (p > span.Length) return;
                        break;
                    case DrawOp:
                        if (p + 129 > span.Length) return;
                        ulong mesh = BitConverter.ToUInt64(span.Slice(p, 8));
                        ulong mat = BitConverter.ToUInt64(span.Slice(p + 12, 8));
                        var model = MemoryMarshal.Read<Matrix4x4>(span.Slice(p + 24, 64));
                        byte drawFlags = span[p + 112];
                        bool reuseProps = (drawFlags & DrawFlagReuseProperties) != 0;
                        s_Draws.Add(new DrawRecord(mesh, mat, model, s_Cameras.Count - 1));
                        if (reuseProps)
                        {
                            p += 129;
                            break;
                        }
                        if (p + 133 > span.Length) return;
                        uint propCount = BitConverter.ToUInt32(span.Slice(p + 129, 4));
                        p += 133;
                        for (uint i = 0; i < propCount; i++)
                        {
                            if (p + 5 > span.Length) return;
                            p += 4;
                            byte kind = span[p++];
                            p += kind switch
                            {
                                GfxStream.FloatKind or GfxStream.IntKind or GfxStream.ArrayRefKind => 4,
                                GfxStream.VectorKind => 16,
                                GfxStream.MatrixKind => 64,
                                GfxStream.TextureKind => 24,
                                GfxStream.BufferKind => 8,
                                _ => span.Length,
                            };
                            if (p > span.Length) return;
                        }
                        break;
                    case DrawSetupOp:
                        if (p + 17 > span.Length) return;
                        p += 17;
                        break;
                    case DefaultRenderingLayerOp:
                        if (p + 4 > span.Length) return;
                        p += 4;
                        break;
                    default:
                        return;
                }
            }
        }

        [UnmanagedCallersOnly]
        static int Call(byte* method, int methodLength, byte* request, int requestLength, NativeBuffer* response)
        {
            *response = default;
            return 1;
        }
        [UnmanagedCallersOnly] static void Free(NativeBuffer buffer) { }
        [UnmanagedCallersOnly] static void Release(ulong handle) { }
        [UnmanagedCallersOnly] static void UploadMesh(ulong handle, MeshPacket* mesh) { }
        [UnmanagedCallersOnly] static void UpdateMaterial(ulong handle, MaterialPacket* material) { }
        [UnmanagedCallersOnly] static void UploadTexture(ulong handle, TexturePacket* texture) { }
    }
}
