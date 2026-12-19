using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Rendering;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    /// <summary>
    /// Built-in pipeline OnGUI immediate draws (GL, Graphics.DrawTexture, Graphics.DrawMeshNow)
    /// interleaved with GUI.* draws, and no-camera screen clear suppression (Unity 6000.0.71f1,
    /// tests/projects/onguiimmediate).
    /// </summary>
    [Collection("Frames")]
    public unsafe class OnGuiImmediateTests : IDisposable
    {
        const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
        static readonly FieldInfo s_NativeApi = typeof(Native).GetField("s_Api", PrivateStatic);
        static readonly FieldInfo s_NativeReady = typeof(Native).GetField("s_Ready", PrivateStatic);
        static readonly FieldInfo s_CameraCount = typeof(FrameBuilder).GetField("s_CameraCount", PrivateStatic);

        // CommandStream opcodes (managed/UnityEngine/Graphics/CommandStream.cs).
        const byte SetTargetOp = 3;
        const byte ClearOp = 4;
        const byte ViewportOp = 5;
        const byte CameraOp = 6;
        const byte DrawOp = 9;
        const byte DefineStringOp = 44;
        const byte DrawSetupOp = 22;
        const byte DefaultRenderingLayerOp = 41;

        static readonly List<(byte Op, ulong Arg0, ulong Arg1, int Arg2)> s_Ops = new();

        readonly object m_PreviousApi, m_PreviousReady;
        readonly List<Action> m_Restore = new();
        readonly Material[] m_GuiMaterials = new Material[4];
        readonly Material m_ImmediateMat;
        readonly Texture2D m_Tex;
        readonly Mesh m_Quad;

        static OnGuiImmediateTests()
        {
            foreach (var type in new[] { typeof(FrameBuilder), typeof(Material) })
                RuntimeHelpers.RunClassConstructor(type.TypeHandle);
        }

        public OnGuiImmediateTests()
        {
            s_Ops.Clear();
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

                Save(typeof(GUIClip), "s_Stack", "s_Matrix", "s_Inverse", "s_Enabled");
                Save(typeof(GUI), "s_Color", "s_Enabled");
                Save(typeof(Event), "s_Current", "s_Handled", "s_MasterEvent");
                Save(typeof(BuiltinGuiSkin), "s_Skin");
                Save(typeof(GuiRender), "s_Materials", "s_ToGamma");
                Save(typeof(FrameBuilder), "s_CameraCount");
                GuiRender.Clear();
                m_Restore.Add(GuiRender.Clear);

                var testSkin = ScriptableObject.CreateInstance<GUISkin>();
                testSkin.Apply();
                Field(typeof(BuiltinGuiSkin), "s_Skin").SetValue(null, testSkin);
                m_Restore.Add(() => Object.DestroyImmediate(testSkin));

                var materials = (Material[])Field(typeof(GuiRender), "s_Materials").GetValue(null);
                for (int i = 0; i < m_GuiMaterials.Length; i++)
                    materials[i] = m_GuiMaterials[i] = FakeMaterial($"IMGUI {i}", 3000, 9101 + (ulong)i);
                m_ImmediateMat = FakeMaterial("ImmediateMat", 3000, 9200);

                m_Tex = (Texture2D)Activator.CreateInstance(typeof(Texture2D), true);
                m_Tex.m_Width = m_Tex.m_Height = 4;
                m_Tex.m_NativeHandle = 9301;

                m_Quad = new Mesh { name = "TestQuad" };
                m_Quad.vertices = new[] { Vector3.zero, Vector3.right, Vector3.one, Vector3.up };
                m_Quad.triangles = new[] { 0, 1, 2, 0, 2, 3 };
                m_Quad.RecalculateBounds();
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
            for (int i = m_Restore.Count - 1; i >= 0; i--) m_Restore[i]();
            s_NativeReady.SetValue(null, m_PreviousReady);
            s_NativeApi.SetValue(null, m_PreviousApi);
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
                        if (p + 24 <= span.Length)
                        {
                            ulong color = BitConverter.ToUInt64(span.Slice(p, 8));
                            ulong depth = BitConverter.ToUInt64(span.Slice(p + 8, 8));
                            s_Ops.Add((op, color, depth, 0));
                            p += 24;
                        }
                        else return;
                        break;
                    case ClearOp:
                        if (p + 25 <= span.Length)
                        {
                            s_Ops.Add((op, span[p], 0, 0));
                            p += 25;
                        }
                        else return;
                        break;
                    case ViewportOp:
                        if (p + 16 <= span.Length)
                        {
                            int w = (int)BitConverter.ToSingle(span.Slice(p + 8, 4));
                            int h = (int)BitConverter.ToSingle(span.Slice(p + 12, 4));
                            s_Ops.Add((op, (ulong)w, (ulong)h, 0));
                            p += 16;
                        }
                        else return;
                        break;
                    case CameraOp:
                        if (p + 132 <= span.Length)
                        {
                            uint flags = BitConverter.ToUInt32(span.Slice(p + 128, 4));
                            int size = 132 + ((flags & GfxStream.CameraClipPlanes) != 0 ? 8 : 0);
                            if (p + size > span.Length) return;
                            s_Ops.Add((op, flags, 0, 0));
                            p += size;
                        }
                        else return;
                        break;
                    case DefineStringOp:
                        if (p + 8 <= span.Length)
                        {
                            int len = (int)BitConverter.ToUInt32(span.Slice(p + 4, 4));
                            p += 8 + len;
                            if (p > span.Length) return;
                        }
                        else return;
                        break;
                    case DrawOp:
                        // DrawOp layout: mesh(8) + submesh(4) + material(8) + pass(4) + model(64)
                        // + color(16) + mainTex(8) + flags(1) + clip(16) + propCount(4) = 133 bytes.
                        if (p + 133 <= span.Length)
                        {
                            ulong mesh = BitConverter.ToUInt64(span.Slice(p, 8));
                            int submesh = BitConverter.ToInt32(span.Slice(p + 8, 4));
                            ulong mat = BitConverter.ToUInt64(span.Slice(p + 12, 8));
                            uint propCount = BitConverter.ToUInt32(span.Slice(p + 129, 4));
                            s_Ops.Add((op, mesh, mat, submesh));
                            p += 133;
                            for (uint i = 0; i < propCount; i++)
                            {
                                if (p + 5 > span.Length) return;
                                p += 4; // interned string id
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
                        }
                        else return;
                        break;
                    case DrawSetupOp:
                        if (p + 17 <= span.Length)
                        {
                            uint instances = BitConverter.ToUInt32(span.Slice(p, 4));
                            s_Ops.Add((op, instances, 0, 0));
                            p += 17;
                        }
                        else return;
                        break;
                    case DefaultRenderingLayerOp:
                        if (p + 4 <= span.Length) p += 4;
                        else return;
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

        sealed class InterleaveBehaviour : MonoBehaviour
        {
            public Action OnRepaint;
            void OnGUI()
            {
                if (Event.current.type == EventType.Repaint) OnRepaint?.Invoke();
            }
        }

        [Fact]
        public void BuiltInOverlayBindsScreenWithoutClearAndInterleavesGuiWithImmediateDraws()
        {
            var go = new GameObject("GuiInterleave");
            try
            {
                var mb = go.AddComponent<InterleaveBehaviour>();
                mb.OnRepaint = () =>
                {
                    GUI.DrawTexture(new Rect(10, 10, 40, 40), m_Tex);
                    m_ImmediateMat.SetPass(0);
                    GL.Begin(GL.QUADS);
                    GL.Vertex3(20, 20, 0);
                    GL.Vertex3(60, 20, 0);
                    GL.Vertex3(60, 60, 0);
                    GL.Vertex3(20, 60, 0);
                    GL.End();
                    GUI.DrawTexture(new Rect(30, 30, 40, 40), m_Tex);
                    m_ImmediateMat.SetPass(0);
                    Graphics.DrawMeshNow(m_Quad, Matrix4x4.identity);
                };

                s_CameraCount.SetValue(null, 0);
                GfxStream.Flush();
                s_Ops.Clear();

                FrameBuilder.DrawOverlayCanvases(null, UISubset.All);
                GfxStream.Flush();

                int firstTarget = s_Ops.FindIndex(o => o.Op == SetTargetOp && o.Arg0 == 0);
                int firstDraw = s_Ops.FindIndex(o => o.Op == DrawOp);
                Assert.True(firstTarget >= 0, "Expected SetTarget(0) before OnGUI draws.");
                Assert.True(firstDraw > firstTarget, "Expected SetTarget(0) before the first draw.");
                Assert.DoesNotContain(s_Ops, o => o.Op == ClearOp);

                var draws = s_Ops.Where(o => o.Op == DrawOp).ToList();
                Assert.Equal(4, draws.Count);
                // Strict call order: GUI1 (m_GuiMaterials[0]) -> GL (m_ImmediateMat) -> GUI2 (m_GuiMaterials[0]) -> MeshNow (m_ImmediateMat).
                Assert.Equal(m_GuiMaterials[0].m_Handle, draws[0].Arg1);
                Assert.Equal(m_ImmediateMat.m_Handle, draws[1].Arg1);
                Assert.Equal(m_GuiMaterials[0].m_Handle, draws[2].Arg1);
                Assert.Equal(m_ImmediateMat.m_Handle, draws[3].Arg1);
                // Pooled IMGUI meshes: consecutive flushes in the same frame do not overwrite one mesh handle.
                Assert.NotEqual(draws[0].Arg0, draws[2].Arg0);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void OffscreenRenderTextureImmediateDrawInOnGuiDoesNotFlushScreenGui()
        {
            var go = new GameObject("GuiOffscreenRt");
            var rt = new RenderTexture(32, 32, 0);
            var previousActive = RenderTexture.ActiveTarget;
            try
            {
                ulong rtHandle = rt.EnsureCreated();
                var mb = go.AddComponent<InterleaveBehaviour>();
                mb.OnRepaint = () =>
                {
                    GUI.DrawTexture(new Rect(0, 0, 20, 20), m_Tex);
                    RenderTexture.active = rt;
                    m_ImmediateMat.SetPass(0);
                    Graphics.DrawMeshNow(m_Quad, Matrix4x4.identity);
                    RenderTexture.active = null;
                    GUI.DrawTexture(new Rect(20, 0, 20, 20), m_Tex);
                };

                GfxStream.Flush();
                s_Ops.Clear();

                FrameBuilder.DrawOverlayCanvases(null, UISubset.All);
                GfxStream.Flush();

                var draws = s_Ops.Where(o => o.Op == DrawOp).ToList();
                // Offscreen DrawMeshNow runs to rt without flushing the first screen GUI draw;
                // both screen GUI draws merge into one flush on screen target 0 at the end.
                Assert.Equal(2, draws.Count);
                Assert.Equal(m_ImmediateMat.m_Handle, draws[0].Arg1);
                Assert.Equal(m_GuiMaterials[0].m_Handle, draws[1].Arg1);
                Assert.Contains(s_Ops, o => o.Op == SetTargetOp && o.Arg0 == rtHandle);
            }
            finally
            {
                RenderTexture.SetActiveQuietly(previousActive);
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(rt);
            }
        }

        [Fact]
        public void DrawProceduralNowInOnGuiFlushesGuiBeforeEmittingDrawSetup()
        {
            var go = new GameObject("GuiProcedural");
            try
            {
                var mb = go.AddComponent<InterleaveBehaviour>();
                mb.OnRepaint = () =>
                {
                    GUI.DrawTexture(new Rect(0, 0, 20, 20), m_Tex);
                    m_ImmediateMat.SetPass(0);
                    Graphics.DrawProceduralNow(MeshTopology.Triangles, 3, 4);
                };

                GfxStream.Flush();
                s_Ops.Clear();

                FrameBuilder.DrawOverlayCanvases(null, UISubset.All);
                GfxStream.Flush();

                int guiDraw = s_Ops.FindIndex(o => o.Op == DrawOp && o.Arg1 == m_GuiMaterials[0].m_Handle);
                int setup = s_Ops.FindIndex(o => o.Op == DrawSetupOp && o.Arg0 == 4);
                int procDraw = s_Ops.FindIndex(o => o.Op == DrawOp && o.Arg1 == m_ImmediateMat.m_Handle);
                Assert.True(guiDraw >= 0, "Expected flushed GUI draw.");
                Assert.True(setup > guiDraw, "Expected DrawSetup after flushed GUI draw so GUI does not steal DrawSetup.");
                Assert.True(procDraw > setup, "Expected procedural draw immediately after its DrawSetup.");
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void PreExistingActiveRenderTextureInOnGuiIsNotRedirectedToScreen()
        {
            var go = new GameObject("GuiPreActiveRt");
            var rt = new RenderTexture(32, 32, 0);
            var previousActive = RenderTexture.ActiveTarget;
            try
            {
                ulong rtHandle = rt.EnsureCreated();
                RenderTexture.SetActiveQuietly(rt);

                var mb = go.AddComponent<InterleaveBehaviour>();
                mb.OnRepaint = () =>
                {
                    GUI.DrawTexture(new Rect(0, 0, 20, 20), m_Tex);
                    RenderTexture.active = rt;
                    m_ImmediateMat.SetPass(0);
                    Graphics.DrawMeshNow(m_Quad, Matrix4x4.identity);
                };

                GfxStream.Flush();
                s_Ops.Clear();

                FrameBuilder.DrawOverlayCanvases(null, UISubset.All);
                GfxStream.Flush();

                int rtBind = s_Ops.FindIndex(o => o.Op == SetTargetOp && o.Arg0 == rtHandle);
                int meshDraw = s_Ops.FindIndex(o => o.Op == DrawOp && o.Arg1 == m_ImmediateMat.m_Handle);
                int guiDraw = s_Ops.FindIndex(o => o.Op == DrawOp && o.Arg1 == m_GuiMaterials[0].m_Handle);
                Assert.True(rtBind >= 0 && meshDraw > rtBind, "Expected DrawMeshNow to target rt, not screen 0.");
                Assert.True(guiDraw > meshDraw, "Offscreen DrawMeshNow into rt must not flush screen GUI early.");
            }
            finally
            {
                RenderTexture.SetActiveQuietly(previousActive);
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(rt);
            }
        }

        [Fact]
        public void GlClearAndExecuteCommandBufferInOnGuiFlushPrecedingGuiDraws()
        {
            var go = new GameObject("GuiClearAndCb");
            var cb = new CommandBuffer();
            try
            {
                cb.DrawMesh(m_Quad, Matrix4x4.identity, m_ImmediateMat);
                var mb = go.AddComponent<InterleaveBehaviour>();
                mb.OnRepaint = () =>
                {
                    GUI.DrawTexture(new Rect(0, 0, 20, 20), m_Tex);
                    GL.Clear(false, true, Color.blue);
                    GUI.DrawTexture(new Rect(20, 0, 20, 20), m_Tex);
                    Graphics.ExecuteCommandBuffer(cb);
                };

                GfxStream.Flush();
                s_Ops.Clear();

                FrameBuilder.DrawOverlayCanvases(null, UISubset.All);
                GfxStream.Flush();

                int gui1 = s_Ops.FindIndex(o => o.Op == DrawOp && o.Arg1 == m_GuiMaterials[0].m_Handle);
                int clear = s_Ops.FindIndex(o => o.Op == ClearOp);
                int gui2 = s_Ops.FindIndex(clear + 1, o => o.Op == DrawOp && o.Arg1 == m_GuiMaterials[0].m_Handle);
                int cbDraw = s_Ops.FindIndex(o => o.Op == DrawOp && o.Arg1 == m_ImmediateMat.m_Handle);
                Assert.True(gui1 >= 0 && clear > gui1, "Expected GUI1 flushed before GL.Clear.");
                Assert.True(gui2 > clear && cbDraw > gui2, "Expected GUI2 flushed before Graphics.ExecuteCommandBuffer.");
            }
            finally
            {
                cb.Dispose();
                Object.DestroyImmediate(go);
            }
        }

        static Material FakeMaterial(string name, int queue, ulong handle)
        {
            var shader = Shader.Create(name, queue);
            var info = new ShaderPassInfo { Found = true, DrawnShader = shader.name };
            info.Passes.Add(("", new Dictionary<string, string>()));
            ((IDictionary)Field(typeof(ShaderPassInfo), "s_Cache").GetValue(null))[(shader.DrawnName, Shader.globalRenderPipeline)] = info;
            return new Material(shader) { name = name, m_Handle = handle, m_Dirty = false };
        }

        static FieldInfo Field(Type type, string name) => type.GetField(name,
            BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new InvalidOperationException($"Missing field {type.Name}.{name}");

        void Save(Type type, params string[] names)
        {
            foreach (var name in names)
            {
                var field = Field(type, name);
                var value = field.GetValue(null);
                if (value is Array array)
                {
                    var copy = (Array)array.Clone();
                    m_Restore.Add(() => Array.Copy(copy, array, copy.Length));
                }
                else if (value is IDictionary dictionary)
                {
                    var entries = dictionary.Keys.Cast<object>().Select(key => new DictionaryEntry(key, dictionary[key])).ToArray();
                    m_Restore.Add(() =>
                    {
                        dictionary.Clear();
                        foreach (var entry in entries) dictionary.Add(entry.Key, entry.Value);
                    });
                }
                else if (value is IList list)
                {
                    var entries = list.Cast<object>().ToArray();
                    m_Restore.Add(() =>
                    {
                        list.Clear();
                        foreach (var entry in entries) list.Add(entry);
                    });
                }
                else m_Restore.Add(() => field.SetValue(null, value));
            }
        }
    }
}
