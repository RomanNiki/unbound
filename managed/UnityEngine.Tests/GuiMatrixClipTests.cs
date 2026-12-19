using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Unbound.Runtime;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>
    /// IMGUI clipping, <see cref="GUI.matrix"/>, <see cref="GUIUtility.RotateAroundPivot"/>, and
    /// <see cref="GUIUtility.ScaleAroundPivot"/> parity with the Unity 6000.0.71f1 Editor.
    /// </summary>
    [Collection("Serial")]
    public sealed class GuiMatrixClipTests
    {
        static GuiMatrixClipTests()
        {
            foreach (var type in new[] { typeof(FrameBuilder), typeof(Material) })
                RuntimeHelpers.RunClassConstructor(type.TypeHandle);
        }

        [Fact]
        public void ScaledGuiMatrixDoesNotDoubleScaleRootClipRect()
        {
            using var f = new Fixture(1280f, 720f);
            var tex = f.Texture(901);
            Rect visible = default, topmost = default;
            f.Repaint(() =>
            {
                GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(0.8f, 0.8f, 1f));
                visible = GUIClip.visibleRect;
                topmost = GUIClip.topmostRect;
                GUI.DrawTexture(new Rect(0f, 0f, 1600f, 900f), tex);
            });

            var item = Assert.Single(f.Collect());
            Assert.True(item.ClipEnabled);
            Assert.Equal(0f, item.Clip.x, 3);
            Assert.Equal(0f, item.Clip.y, 3);
            Assert.Equal(1280f, item.Clip.width, 3);
            Assert.Equal(720f, item.Clip.height, 3);

            var positions = f.Positions();
            Assert.Equal(4, positions.Count);
            Assert.Equal(new Vector3(0f, 0f, 0f), positions[0]);
            Assert.Equal(new Vector3(1280f, 0f, 0f), positions[1]);
            Assert.Equal(new Vector3(1280f, 720f, 0f), positions[2]);
            Assert.Equal(new Vector3(0f, 720f, 0f), positions[3]);

            Assert.Equal(-12500f, visible.x, 2);
            Assert.Equal(-12500f, visible.y, 2);
            Assert.Equal(50000f, visible.width, 2);
            Assert.Equal(50000f, visible.height, 2);
            Assert.Equal(new Rect(-10000f, -10000f, 40000f, 40000f), topmost);
        }

        [Fact]
        public void NestedBeginGroupClipsInScaledGuiSpaceAndClampsToScreen()
        {
            using var f = new Fixture(1280f, 720f);
            var tex = f.Texture(902);
            f.Repaint(() =>
            {
                GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(0.8f, 0.8f, 1f));

                // Group inside virtual space: (100..500, 400..600) -> screen (80..400, 320..480).
                GUI.BeginGroup(new Rect(100f, 400f, 400f, 200f));
                GUI.DrawTexture(new Rect(0f, 0f, 500f, 300f), tex);
                GUI.EndGroup();

                // Group crossing x=1280 in virtual space: (1000..1500, 400..700) -> screen (800..1200, 320..560).
                GUI.BeginGroup(new Rect(1000f, 400f, 500f, 300f));
                GUI.DrawTexture(new Rect(0f, 0f, 500f, 300f), tex);
                GUI.EndGroup();

                // Group extending past screen bounds: (1500..1800, 800..1100) -> clamped to (1200..1280, 640..720).
                GUI.BeginGroup(new Rect(1500f, 800f, 300f, 300f));
                GUI.DrawTexture(new Rect(0f, 0f, 300f, 300f), tex);
                GUI.EndGroup();

                // Disjoint nested group: empty clip must emit no draw.
                GUI.BeginGroup(new Rect(100f, 100f, 50f, 50f));
                GUI.BeginGroup(new Rect(200f, 0f, 50f, 50f));
                GUI.DrawTexture(new Rect(0f, 0f, 50f, 50f), tex);
                GUI.EndGroup();
                GUI.EndGroup();
            });

            var items = f.Collect();
            Assert.Equal(3, items.Count);

            // DrawItem.Clip uses bottom-left origin: y = height - topLeftYMax.
            AssertRectClose(new Rect(80f, 720f - 480f, 320f, 160f), items[0].Clip);
            AssertRectClose(new Rect(800f, 720f - 560f, 400f, 240f), items[1].Clip);
            AssertRectClose(new Rect(1200f, 0f, 80f, 80f), items[2].Clip);
        }

        [Fact]
        public void RotateAroundPivotMatchesUnityMatrixAndDoesNotClipOnScreenDraws()
        {
            using var f = new Fixture(1280f, 720f);
            var tex = f.Texture(903);
            Matrix4x4 mIdentity = default, mScaled = default, mGroup = default;
            f.Repaint(() =>
            {
                // Identity matrix: pivot (200, 200) stays invariant under 30 deg rotation.
                GUI.matrix = Matrix4x4.identity;
                GUIUtility.RotateAroundPivot(30f, new Vector2(200f, 200f));
                mIdentity = GUI.matrix;
                GUI.DrawTexture(new Rect(200f, 200f, 120f, 40f), tex);

                // Rotated 90 deg around (100, 100): source rect at y=-300 lands on screen around x=460..500, y=100..180.
                GUI.matrix = Matrix4x4.identity;
                GUIUtility.RotateAroundPivot(90f, new Vector2(100f, 100f));
                GUI.DrawTexture(new Rect(100f, -300f, 80f, 40f), tex);

                // Non-identity scale(0.8) then RotateAroundPivot(30, (600, 200)).
                GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(0.8f, 0.8f, 1f));
                GUIUtility.RotateAroundPivot(30f, new Vector2(600f, 200f));
                mScaled = GUI.matrix;

                // Inside BeginGroup(600, 400, 300, 200): local pivot (100, 100) stays at screen (700, 500).
                GUI.matrix = Matrix4x4.identity;
                GUI.BeginGroup(new Rect(600f, 400f, 300f, 200f));
                GUIUtility.RotateAroundPivot(45f, new Vector2(100f, 100f));
                mGroup = GUI.matrix;
                GUI.DrawTexture(new Rect(100f, 100f, 100f, 40f), tex);
                GUI.EndGroup();
            });

            var items = f.Collect();
            Assert.Equal(2, items.Count); // First two share full-screen clip batch, third is inside group.
            AssertRectClose(new Rect(0f, 0f, 1280f, 720f), items[0].Clip);

            var positions = f.Positions();
            // Quad 0 corner 0: pivot (200, 200) is invariant.
            Assert.Equal(200f, positions[0].x, 3);
            Assert.Equal(200f, positions[0].y, 3);
            // Quad 1 (90 deg around (100, 100)): (100, -300) -> (500, 100), (180, -260) -> (460, 180).
            Assert.Equal(500f, positions[4].x, 3);
            Assert.Equal(100f, positions[4].y, 3);
            Assert.Equal(460f, positions[6].x, 3);
            Assert.Equal(180f, positions[6].y, 3);
            // Quad 2 (inside group (600, 400)): local pivot (100, 100) -> screen (700, 500).
            Assert.Equal(700f, positions[8].x, 3);
            Assert.Equal(500f, positions[8].y, 3);

            // Matrix entries verified against Unity 6000.0.71f1.
            Assert.Equal(0.8660f, mIdentity.m00, 3);
            Assert.Equal(-0.5000f, mIdentity.m01, 3);
            Assert.Equal(126.7949f, mIdentity.m03, 3);
            Assert.Equal(-73.2051f, mIdentity.m13, 3);

            Assert.Equal(0.6928f, mScaled.m00, 3);
            Assert.Equal(-0.4000f, mScaled.m01, 3);
            Assert.Equal(180.3848f, mScaled.m03, 3);
            Assert.Equal(-273.2051f, mScaled.m13, 3);

            Assert.Equal(0.7071f, mGroup.m00, 3);
            Assert.Equal(-0.7071f, mGroup.m01, 3);
            Assert.Equal(558.5787f, mGroup.m03, 3);
            Assert.Equal(-348.5281f, mGroup.m13, 3);
        }

        [Fact]
        public void ScaleAroundPivotPreservesExistingMatrixAndPivotPoint()
        {
            using var f = new Fixture(1280f, 720f);
            var tex = f.Texture(904);
            Matrix4x4 mAfterScale = default;
            Vector2 screenPivotInGroup = default;
            f.Repaint(() =>
            {
                // Existing scale(0.8) then ScaleAroundPivot((2, 0.5), (1000, 200)):
                // pivot unclips to (800, 160), stays fixed at (800, 160) on screen.
                GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(0.8f, 0.8f, 1f));
                GUIUtility.ScaleAroundPivot(new Vector2(2f, 0.5f), new Vector2(1000f, 200f));
                mAfterScale = GUI.matrix;
                GUI.DrawTexture(new Rect(1000f, 200f, 80f, 80f), tex);

                // Inside BeginGroup(100, 50, 400, 300) with identity matrix: local pivot (50, 40) stays at (150, 90).
                GUI.matrix = Matrix4x4.identity;
                GUI.BeginGroup(new Rect(100f, 50f, 400f, 300f));
                GUIUtility.ScaleAroundPivot(new Vector2(2f, 2f), new Vector2(50f, 40f));
                screenPivotInGroup = GUIUtility.GUIToScreenPoint(new Vector2(50f, 40f));
                GUI.EndGroup();
            });

            Assert.Equal(1.6f, mAfterScale.m00, 4);
            Assert.Equal(0.4f, mAfterScale.m11, 4);
            Assert.Equal(-800f, mAfterScale.m03, 3);
            Assert.Equal(80f, mAfterScale.m13, 3);

            var positions = f.Positions();
            Assert.Equal(800f, positions[0].x, 3);
            Assert.Equal(160f, positions[0].y, 3);
            Assert.Equal(928f, positions[2].x, 3);
            Assert.Equal(192f, positions[2].y, 3);

            Assert.Equal(150f, screenPivotInGroup.x, 3);
            Assert.Equal(90f, screenPivotInGroup.y, 3);
        }

        [Fact]
        public void GuiClipUnclipClipAndMousePositionFollowGuiMatrix()
        {
            using var f = new Fixture(1280f, 720f);
            Vector2 rootUnclip = default, rootClip = default, groupUnclip = default, groupClip = default, groupMouse = default;
            f.Repaint(() =>
            {
                GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(0.8f, 0.8f, 1f));
                rootUnclip = GUIClip.Unclip(new Vector2(100f, 50f));
                rootClip = GUIClip.Clip(new Vector2(100f, 50f));

                GUI.BeginGroup(new Rect(100f, 400f, 400f, 200f));
                groupUnclip = GUIClip.Unclip(new Vector2(20f, 30f));
                groupClip = GUIClip.Clip(new Vector2(20f, 30f));
                groupMouse = Event.current.mousePosition;
                GUI.EndGroup();
            }, mousePosition: new Vector2(160f, 400f));

            Assert.Equal(new Vector2(80f, 40f), rootUnclip);
            Assert.Equal(new Vector2(125f, 62.5f), rootClip);
            Assert.Equal(new Vector2(116f, 424f), groupUnclip);
            Assert.Equal(new Vector2(-75f, -362.5f), groupClip);
            // Window mouse (160, 400) -> inverse scale 0.8 -> (200, 500) -> minus group offset (100, 400) -> (100, 100).
            Assert.Equal(new Vector2(100f, 100f), groupMouse);
        }

        [Fact]
        public void RoundedDrawAndContainerClipDoNotDoubleApplyGuiMatrix()
        {
            using var f = new Fixture(1280f, 720f);
            var tex = f.Texture(905);
            f.Repaint(() =>
            {
                GUI.matrix = Matrix4x4.TRS(new Vector3(30f, 40f, 0f), Quaternion.identity, new Vector3(0.8f, 0.8f, 1f));
                GUI.BeginGroup(new Rect(100f, 50f, 300f, 200f));
                GUI.DrawTexture(new Rect(10f, 20f, 60f, 40f), tex, ScaleMode.StretchToFill, true, 0f, Color.white, 0f, 6f);
                GUI.EndGroup();
            });
            var rounded = Assert.Single(f.Collect());
            // Local (10, 20) + group (100, 50) = (110, 70), scaled 0.8 + (30, 40) = (118, 96).
            var placed = rounded.Model.MultiplyPoint(new Vector3(10f, 20f, 0f));
            Assert.Equal(118f, placed.x, 3);
            Assert.Equal(720f - 96f, placed.y, 3);

            // IMGUIContainer root draw bounds stay in screen space when GUI.matrix is scaled.
            GuiRender.Clear();
            Event.current = new Event { type = EventType.Repaint };
            GUIClip.BeginContainer(new Vector2(100f, 50f), new Rect(100f, 50f, 400f, 300f));
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(0.8f, 0.8f, 1f));
            GUI.DrawTexture(new Rect(0f, 0f, 500f, 375f), tex);
            var containerItem = Assert.Single(f.Collect());
            AssertRectClose(new Rect(100f, 720f - 350f, 400f, 300f), containerItem.Clip);
        }

        [Fact]
        public void RootDrawBoundsDoNotCullLargeTranslationsOrSmallScales()
        {
            using var f = new Fixture(1280f, 720f);
            var tex = f.Texture(906);
            f.Repaint(() =>
            {
                // Large translation past k_RootClip: draw lands on screen (100..300, 100..300).
                GUI.matrix = Matrix4x4.Translate(new Vector3(-35000f, 0f, 0f));
                GUI.DrawTexture(new Rect(35100f, 100f, 200f, 200f), tex);

                // Small scale where k_RootClip * 0.01 would shrink inside the viewport: draw lands on (500..700, 100..300).
                GUI.matrix = Matrix4x4.Scale(new Vector3(0.01f, 0.01f, 1f));
                GUI.DrawTexture(new Rect(50000f, 10000f, 20000f, 20000f), tex);
            });

            var item = Assert.Single(f.Collect());
            AssertRectClose(new Rect(0f, 0f, 1280f, 720f), item.Clip);
            var positions = f.Positions();
            Assert.Equal(8, positions.Count);
            Assert.Equal(100f, positions[0].x, 3);
            Assert.Equal(300f, positions[2].x, 3);
            Assert.Equal(500f, positions[4].x, 3);
            Assert.Equal(700f, positions[6].x, 3);
        }

        [Fact]
        public void UnclipAndClipRectOverloadsAndPushClipFollowGuiMatrix()
        {
            using var f = new Fixture(1280f, 720f);
            var tex = f.Texture(907);
            Rect unclippedScaled = default, clippedScaled = default, unclippedRot = default, clippedRot = default;
            f.Repaint(() =>
            {
                GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(0.8f, 0.8f, 1f));
                GUI.BeginGroup(new Rect(100f, 400f, 400f, 200f));
                unclippedScaled = GUIClip.Unclip(new Rect(20f, 30f, 50f, 40f));
                clippedScaled = GUIClip.Clip(new Rect(20f, 30f, 50f, 40f));

                // PushClip under scale(0.8) + group must apply GUI.matrix once:
                // local (10..110, 20..70) + offset (100, 400) = (110..210, 420..470) * 0.8 = (88..168, 336..376).
                GuiRender.PushClip(new Rect(10f, 20f, 100f, 50f));
                GUI.DrawTexture(new Rect(0f, 0f, 200f, 100f), tex);
                GuiRender.PopClip();
                GUI.EndGroup();

                // 90 deg rotation around origin: min (10, 20) -> (-20, 10), max (50, 40) -> (-40, 50), size (-20, 40).
                GUI.matrix = Matrix4x4.Rotate(Quaternion.Euler(0f, 0f, 90f));
                unclippedRot = GUIClip.Unclip(new Rect(10f, 20f, 40f, 20f));
                clippedRot = GUIClip.Clip(unclippedRot);
            });

            AssertRectClose(new Rect(116f, 424f, 40f, 32f), unclippedScaled);
            AssertRectClose(new Rect(-75f, -362.5f, 62.5f, 50f), clippedScaled);
            AssertRectClose(new Rect(-20f, 10f, -20f, 40f), unclippedRot);
            AssertRectClose(new Rect(10f, 20f, 40f, 20f), clippedRot);

            var item = Assert.Single(f.Collect());
            AssertRectClose(new Rect(88f, 720f - 376f, 80f, 40f), item.Clip);
        }

        [Fact]
        public void SingularScaleAroundPivotPreservesMatrixAndSaveRestorePreservesContainerMode()
        {
            using var f = new Fixture(1280f, 720f);
            var tex = f.Texture(908);
            var expectedMatrix = Matrix4x4.TRS(new Vector3(15f, 25f, 0f), Quaternion.identity, new Vector3(0.8f, 0.8f, 1f));
            Matrix4x4 afterSingular = default;
            f.Repaint(() =>
            {
                GUI.matrix = expectedMatrix;
                GUIUtility.ScaleAroundPivot(Vector2.zero, new Vector2(100f, 50f));
                afterSingular = GUI.matrix;
            });
            Assert.Equal(expectedMatrix, afterSingular);

            // Save container state, interrupt with a regular OnGUI Begin(), restore, and verify container clip is kept.
            GuiRender.Clear();
            Event.current = new Event { type = EventType.Repaint };
            GUIClip.BeginContainer(new Vector2(100f, 50f), new Rect(100f, 50f, 400f, 300f));
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(0.8f, 0.8f, 1f));
            var saved = GUIClip.Save();
            GUIClip.Begin(new Rect(0f, 0f, 1280f, 720f));
            GUIClip.Restore(saved);
            GUI.DrawTexture(new Rect(0f, 0f, 500f, 375f), tex);
            var restoredItem = Assert.Single(f.Collect());
            AssertRectClose(new Rect(100f, 720f - 350f, 400f, 300f), restoredItem.Clip);
        }

        static void AssertRectClose(Rect expected, Rect actual)
        {
            Assert.Equal(expected.x, actual.x, 3);
            Assert.Equal(expected.y, actual.y, 3);
            Assert.Equal(expected.width, actual.width, 3);
            Assert.Equal(expected.height, actual.height, 3);
        }

        sealed class Fixture : IDisposable
        {
            readonly float width;
            readonly float height;
            readonly List<Action> restore = new List<Action>();

            internal Fixture(float width, float height)
            {
                this.width = width;
                this.height = height;
                try
                {
                    Assert.False(Native.IsReady);
                    Save(typeof(ObjectRegistry), "s_Objects", "s_NextRuntimeId", "s_NextAssetId");
                    Save(typeof(ShaderPassInfo), "s_Cache");
                    Save(typeof(FrameBuilder), "s_Sequence");
                    Save(typeof(GUIClip), "s_Stack", "s_Matrix", "s_Inverse", "s_WindowMouse", "s_DrawBounds", "s_IsContainer", "s_Enabled");
                    Save(typeof(GUI), "s_Color", "s_Enabled");
                    Save(typeof(Event), "s_Current", "s_Handled", "s_MasterEvent");
                    Save(typeof(GuiRender), "s_Materials", "s_ToGamma");
                    GuiRender.Clear();
                    restore.Add(GuiRender.Clear);
                    var materials = (Material[])Field(typeof(GuiRender), "s_Materials").GetValue(null);
                    for (int i = 0; i < materials.Length; i++) materials[i] = MakeMaterial(3000, 951 + (ulong)i);
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            internal Texture2D Texture(ulong handle)
            {
                var texture = (Texture2D)Activator.CreateInstance(typeof(Texture2D), true);
                texture.m_Width = texture.m_Height = 4;
                texture.m_NativeHandle = handle;
                texture.m_Format = TextureFormat.RGBA32;
                return texture;
            }

            internal void Repaint(Action draw, Vector2 mousePosition = default)
            {
                Event.current = new Event { type = EventType.Repaint, mousePosition = mousePosition };
                GUIClip.Begin(new Rect(0f, 0f, width, height));
                GUI.color = Color.white;
                GUI.enabled = true;
                GUI.matrix = Matrix4x4.identity;
                draw();
            }

            internal List<FrameBuilder.DrawItem> Collect()
            {
                var items = new List<FrameBuilder.DrawItem>();
                GuiRender.CollectItems(2001, height, items);
                return items;
            }

            internal List<Vector3> Positions() => (List<Vector3>)Field(typeof(GuiRender), "s_Positions").GetValue(null);

            static Material MakeMaterial(int queue, ulong handle)
            {
                var shader = Shader.Create("IMGUI matrix fixture", queue);
                var info = new ShaderPassInfo { Found = true, DrawnShader = shader.name };
                info.Passes.Add(("", new Dictionary<string, string>()));
                ((IDictionary)Field(typeof(ShaderPassInfo), "s_Cache").GetValue(null))[(shader.DrawnName, Shader.globalRenderPipeline)] = info;
                return new Material(shader) { m_Handle = handle, m_Dirty = false };
            }

            static FieldInfo Field(Type type, string name) => type.GetField(name,
                BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                ?? throw new InvalidOperationException($"Missing fixture field {type.Name}.{name}");

            void Save(Type type, params string[] names)
            {
                foreach (var name in names)
                {
                    var field = Field(type, name);
                    var value = field.GetValue(null);
                    if (value is Array array)
                    {
                        var copy = (Array)array.Clone();
                        restore.Add(() => Array.Copy(copy, array, copy.Length));
                    }
                    else if (value is IDictionary dictionary)
                    {
                        var entries = dictionary.Keys.Cast<object>().Select(key => new DictionaryEntry(key, dictionary[key])).ToArray();
                        restore.Add(() =>
                        {
                            dictionary.Clear();
                            foreach (var entry in entries) dictionary.Add(entry.Key, entry.Value);
                        });
                    }
                    else if (value is IList list)
                    {
                        var entries = list.Cast<object>().ToArray();
                        restore.Add(() =>
                        {
                            list.Clear();
                            foreach (var entry in entries) list.Add(entry);
                        });
                    }
                    else restore.Add(() => field.SetValue(null, value));
                }
            }

            public void Dispose()
            {
                for (int i = restore.Count - 1; i >= 0; i--) restore[i]();
            }
        }
    }
}
