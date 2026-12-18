using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Unbound.Editor;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using Xunit;

namespace UnityEngine.Tests
{
    public enum UitkHostSampleMode { Fast, Balanced, Quality }

    public class UitkHostBoundData : ScriptableObject
    {
        public string label = "Initial";
        public bool active = true;
        public float intensity = 1.5f;
        public int count = 3;
        public Color tint = new Color(0.2f, 0.6f, 0.9f, 1f);
        public UitkHostSampleMode mode = UitkHostSampleMode.Balanced;
    }

    public class UitkHostTestWindow : EditorWindow
    {
        public int CreateGuiCount;
        public int UpdateCount;
        public int ButtonClicks;
        public int MenuActionRuns;
        public int CanvasPointerDowns;
        public int CanvasClicks;
        public int CanvasKeyDowns;
        public int ContextMenuPopulates;
        public int ScheduledTicks;
        public int ImguiDraws;

        public UitkHostBoundData BoundData;
        public SerializedObject Serialized;
        public ScrollView Scroll;
        public VisualElement GraphCanvas;
        public Foldout ParamsFoldout;
        public ToolbarToggle GridToggle;
        public ToolbarMenu PresetMenu;
        public Slider RoughnessSlider;
        public VisualElement FocusTarget;

        public void CreateGUI()
        {
            CreateGuiCount++;
            BoundData = ScriptableObject.CreateInstance<UitkHostBoundData>();
            Serialized = new SerializedObject(BoundData);

            var root = rootVisualElement;
            root.style.flexDirection = FlexDirection.Column;
            root.style.backgroundColor = new Color(0.12f, 0.13f, 0.15f, 1f);

            var toolbar = new UnityEditor.UIElements.Toolbar();
            toolbar.style.height = 26;
            toolbar.Add(new ToolbarButton(() => ButtonClicks++) { text = "Build" });
            GridToggle = new ToolbarToggle { text = "Grid", value = true };
            toolbar.Add(GridToggle);
            PresetMenu = new ToolbarMenu { text = "Presets" };
            PresetMenu.menu.AppendAction("Apply High", _ => MenuActionRuns++);
            toolbar.Add(PresetMenu);
            toolbar.Add(new ToolbarSearchField { value = "wave" });
            root.Add(toolbar);

            var split = new TwoPaneSplitView(0, 260, TwoPaneSplitViewOrientation.Horizontal);
            split.style.flexGrow = 1;

            Scroll = new ScrollView(ScrollViewMode.Vertical);
            ParamsFoldout = new Foldout { text = "Settings", value = true };
            ParamsFoldout.Add(new PropertyField { bindingPath = "label", label = "Label" });
            ParamsFoldout.Add(new PropertyField { bindingPath = "active", label = "Active" });
            ParamsFoldout.Add(new PropertyField { bindingPath = "intensity", label = "Intensity" });
            ParamsFoldout.Add(new PropertyField { bindingPath = "tint", label = "Tint" });
            ParamsFoldout.Add(new PropertyField { bindingPath = "mode", label = "Mode" });
            Scroll.Add(ParamsFoldout);

            RoughnessSlider = new Slider("Roughness", 0f, 1f) { value = 0.4f };
            Scroll.Add(RoughnessSlider);

            for (int i = 0; i < 16; i++)
            {
                var filler = new Label($"Row {i}");
                filler.style.height = 28;
                Scroll.Add(filler);
            }

            var imgui = new IMGUIContainer(() =>
            {
                ImguiDraws++;
                GUILayout.Label("Embedded IMGUI");
            });
            imgui.style.height = 36;
            Scroll.Add(imgui);

            Scroll.Bind(Serialized);
            split.Add(Scroll);

            GraphCanvas = new VisualElement();
            GraphCanvas.style.flexGrow = 1;
            GraphCanvas.style.overflow = Overflow.Hidden;
            GraphCanvas.style.borderTopWidth = 1;
            GraphCanvas.style.borderBottomWidth = 2;
            GraphCanvas.style.borderTopColor = Color.gray;
            GraphCanvas.style.borderBottomColor = Color.cyan;
            GraphCanvas.style.borderTopLeftRadius = 6;
            GraphCanvas.style.borderTopRightRadius = 6;
            GraphCanvas.focusable = true;
            FocusTarget = GraphCanvas;

            GraphCanvas.generateVisualContent += mgc =>
            {
                var p = mgc.painter2D;
                p.lineWidth = 3f;
                p.strokeColor = Color.cyan;
                p.BeginPath();
                p.MoveTo(new Vector2(20, 40));
                p.BezierCurveTo(new Vector2(90, 40), new Vector2(110, 140), new Vector2(200, 140));
                p.Stroke();

                p.fillColor = Color.yellow;
                p.BeginPath();
                p.Arc(new Vector2(20, 40), 5f, Angle.Degrees(0), Angle.Degrees(360));
                p.Fill();
            };

            GraphCanvas.RegisterCallback<PointerDownEvent>(_ => CanvasPointerDowns++);
            GraphCanvas.RegisterCallback<ClickEvent>(_ => CanvasClicks++);
            GraphCanvas.RegisterCallback<KeyDownEvent>(_ => CanvasKeyDowns++);
            GraphCanvas.RegisterCallback<ContextualMenuPopulateEvent>(evt =>
            {
                ContextMenuPopulates++;
                evt.menu.AppendAction("Add Node", _ => { });
            });
            GraphCanvas.schedule.Execute(() => ScheduledTicks++);

            split.Add(GraphCanvas);
            root.Add(split);
        }

        void Update() => UpdateCount++;
    }

    public class EditorUitkWindowHostTests
    {
        [Fact]
        public void CreateGuiRunsOnceAndPanelUsesDefaultEditorStyleSheetWithoutPollutingRoot()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var win = EditorWindow.GetWindow<UitkHostTestWindow>("UITK Test");
            try
            {
                Assert.Equal(1, win.CreateGuiCount);
                int rootSheetsBefore = win.rootVisualElement.styleSheets.count;

                var panel = win.EnsureEditorPanelReady(840f, 520f, 1f);
                Assert.NotNull(panel);
                Assert.Equal(ContextType.Editor, panel.contextType);
                Assert.Equal(1, win.CreateGuiCount); // must not invoke CreateGUI a second time
                Assert.Equal(rootSheetsBefore, win.rootVisualElement.styleSheets.count);
                Assert.True(panel.visualTree.styleSheets.count > 0);
                Assert.Equal(840f, win.rootVisualElement.worldBound.width, 1);
                Assert.Equal(520f, win.rootVisualElement.worldBound.height, 1);
            }
            finally
            {
                win.Close();
            }
        }

        static GuiStreamCommand FindLabeledControl(List<GuiStreamCommand> cmds, string kind, string label)
        {
            for (int i = 0; i < cmds.Count; i++)
            {
                var c = cmds[i];
                if (c.Kind == kind && c.Label == label)
                    return c;
                if (c.Kind == "label" && c.Text == label && i + 1 < cmds.Count && cmds[i + 1].Kind == kind)
                {
                    if (c.Rect.HasValue && cmds[i + 1].Rect.HasValue)
                        Assert.False(c.Rect.Value.Overlaps(cmds[i + 1].Rect.Value));
                    return cmds[i + 1];
                }
            }
            return null;
        }

        [Fact]
        public void RecordVisualElementCanvasEmitsPainter2dMeshesRoundedBordersClipsAndBoundControls()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var win = EditorWindow.GetWindow<UitkHostTestWindow>("UITK Canvas");
            try
            {
                var panel = win.EnsureEditorPanelReady(840f, 520f, 1f);
                var cmds = EditorUitkHost.RecordVisualElementCanvas(
                    win.rootVisualElement,
                    panel,
                    840f,
                    520f,
                    null,
                    win.GetInstanceID(),
                    Array.Empty<GuiStreamEvent>(),
                    out _);

                Assert.NotEmpty(cmds);
                Assert.Equal("canvas_begin", cmds[0].Kind);
                Assert.Equal("__uitk_root__", cmds[0].Id);
                Assert.Equal("canvas_end", cmds[^1].Kind);

                // Painter2D Bezier + Arc mesh emitted with valid panel-space vertices and indices
                var meshCmd = cmds.Find(c => c.Kind == "mesh");
                Assert.NotNull(meshCmd);
                Assert.NotNull(meshCmd.Mesh);
                Assert.True(meshCmd.Mesh.Positions.Length >= 6);
                Assert.True(meshCmd.Mesh.Indices.Length >= 6);
                Assert.Equal(meshCmd.Mesh.Positions.Length, meshCmd.Mesh.Colors.Length);

                // Rounded corners & per-side borders on GraphCanvas
                Assert.Contains(cmds, c => c.Kind == "rect_fill" && c.CornerRadii.x >= 5.5f && c.BorderWidths.HasValue);

                // Overflow: hidden emitted clip_begin / clip_end
                Assert.Contains(cmds, c => c.Kind == "clip_begin");
                Assert.Contains(cmds, c => c.Kind == "clip_end");

                // Bound SerializedObject PropertyFields + Toolbar + Foldout + Slider + IMGUIContainer
                Assert.Contains(cmds, c => c.Kind == "toolbar_button" && c.Text == "Build");
                Assert.Contains(cmds, c => c.Kind == "toolbar_toggle" && c.Text == "Grid");
                Assert.Contains(cmds, c => c.Kind == "popup" && c.Text == "Presets" && c.Options != null && c.Options.Length == 1);
                Assert.Contains(cmds, c => c.Kind == "foldout" && c.Label == "Settings");
                Assert.NotNull(FindLabeledControl(cmds, "slider", "Roughness"));
                Assert.Contains(cmds, c => c.Kind == "imgui_substream_begin");
                Assert.True(win.ImguiDraws >= 1);
            }
            finally
            {
                win.Close();
            }
        }

        [Fact]
        public void InteractiveEventsMutateBoundSerializedObjectToolbarAndDispatchRealPanelEvents()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var win = EditorWindow.GetWindow<UitkHostTestWindow>("UITK Events");
            try
            {
                var panel = win.EnsureEditorPanelReady(840f, 520f, 1f);
                var initial = EditorUitkHost.RecordVisualElementCanvas(
                    win.rootVisualElement,
                    panel,
                    840f,
                    520f,
                    null,
                    win.GetInstanceID(),
                    Array.Empty<GuiStreamEvent>(),
                    out _);

                var buildBtn = initial.Find(c => c.Kind == "toolbar_button" && c.Text == "Build");
                var presetMenu = initial.Find(c => c.Kind == "popup" && c.Text == "Presets");
                var intensityField = FindLabeledControl(initial, "float", "Intensity");
                Assert.NotNull(buildBtn);
                Assert.NotNull(presetMenu);
                Assert.NotNull(intensityField);

                // Click toolbar button, execute ToolbarMenu action, and edit SerializedObject-bound FloatField.
                var controlEvents = new List<GuiStreamEvent>
                {
                    new GuiStreamEvent { ControlId = buildBtn.Id, Kind = "click", Value = JsonValue.Create(true) },
                    new GuiStreamEvent { ControlId = presetMenu.Id, Kind = "change", Value = JsonValue.Create(0) },
                    new GuiStreamEvent { ControlId = intensityField.Id, Kind = "change", Value = JsonValue.Create(4.25f) },
                };
                EditorUitkHost.RecordVisualElementCanvas(
                    win.rootVisualElement,
                    panel,
                    840f,
                    520f,
                    null,
                    win.GetInstanceID(),
                    controlEvents,
                    out bool changed);

                Assert.True(changed);
                Assert.Equal(1, win.ButtonClicks);
                Assert.Equal(1, win.MenuActionRuns);
                Assert.Equal(4.25f, win.BoundData.intensity, 3);

                // Dispatch real IPanel pointer_down, pointer_up (synthesizing ClickEvent), key_down, context_menu, and wheel.
                var canvasCenter = win.GraphCanvas.worldBound.center;
                var scrollCenter = win.Scroll.worldBound.center;
                float scrollBefore = win.Scroll.scrollOffset.y;

                var panelEvents = new List<GuiStreamEvent>
                {
                    new GuiStreamEvent
                    {
                        ControlId = "__uitk__",
                        Kind = "pointer_down",
                        Value = new JsonObject { ["x"] = canvasCenter.x, ["y"] = canvasCenter.y, ["button"] = 0, ["clickCount"] = 1, ["mods"] = 0 },
                    },
                    new GuiStreamEvent
                    {
                        ControlId = "__uitk__",
                        Kind = "pointer_up",
                        Value = new JsonObject { ["x"] = canvasCenter.x, ["y"] = canvasCenter.y, ["button"] = 0, ["clickCount"] = 1, ["mods"] = 0 },
                    },
                    new GuiStreamEvent
                    {
                        ControlId = "__uitk__",
                        Kind = "key_down",
                        Value = new JsonObject { ["keyCode"] = (int)KeyCode.Space, ["char"] = " ", ["mods"] = 0 },
                    },
                    new GuiStreamEvent
                    {
                        ControlId = "__uitk__",
                        Kind = "context_menu",
                        Value = new JsonObject { ["x"] = canvasCenter.x, ["y"] = canvasCenter.y, ["mods"] = 0 },
                    },
                    new GuiStreamEvent
                    {
                        ControlId = "__uitk__",
                        Kind = "wheel",
                        Value = new JsonObject { ["x"] = scrollCenter.x, ["y"] = scrollCenter.y, ["dx"] = 0f, ["dy"] = 6f, ["mods"] = 0 },
                    },
                };

                bool dispatched = EditorUitkHost.DispatchPanelEvents(panel, win.rootVisualElement, panelEvents);
                Assert.True(dispatched);
                Assert.Equal(1, win.CanvasPointerDowns);
                Assert.Equal(1, win.CanvasClicks);
                Assert.Equal(1, win.CanvasKeyDowns);
                Assert.Equal(1, win.ContextMenuPopulates);
                Assert.True(win.Scroll.scrollOffset.y > scrollBefore,
                    $"Expected wheel event to scroll ScrollView (before={scrollBefore}, after={win.Scroll.scrollOffset.y})");
            }
            finally
            {
                win.Close();
            }
        }

        [Fact]
        public void TickOpenPanelsRunsScheduledItemsAndUpdateAndIsZeroWorkWhenClosed()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            // Zero open windows: safe no-op fast path.
            EditorWindow.TickOpenPanels();

            var win = EditorWindow.GetWindow<UitkHostTestWindow>("UITK Timers");
            try
            {
                win.EnsureEditorPanelReady(640f, 400f, 1f);
                int updatesBefore = win.UpdateCount;
                EditorWindow.TickOpenPanels();
                Assert.True(win.UpdateCount > updatesBefore);
                Assert.True(win.ScheduledTicks >= 1);
            }
            finally
            {
                win.Close();
            }
            Assert.DoesNotContain(win, EditorWindow.OpenWindows);
            EditorWindow.TickOpenPanels();
        }

        [Fact]
        public void ExpandingFoldoutViaEventImmediatelyReLayoutsAndEmitsChildrenSameFrame()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var win = EditorWindow.GetWindow<UitkHostTestWindow>("UITK Foldout");
            try
            {
                win.ParamsFoldout.value = false;
                var panel = win.EnsureEditorPanelReady(840f, 520f, 1f);
                var collapsed = EditorUitkHost.RecordVisualElementCanvas(
                    win.rootVisualElement, panel, 840f, 520f, null, win.GetInstanceID(),
                    Array.Empty<GuiStreamEvent>(), out _);

                var foldCmd = collapsed.Find(c => c.Kind == "foldout" && c.Label == "Settings");
                Assert.NotNull(foldCmd);
                Assert.DoesNotContain(collapsed, c => c.Kind == "float" && c.Label == "Intensity");

                var expanded = EditorUitkHost.RecordVisualElementCanvas(
                    win.rootVisualElement, panel, 840f, 520f, null, win.GetInstanceID(),
                    new[] { new GuiStreamEvent { ControlId = foldCmd.Id, Kind = "change", Value = JsonValue.Create(true) } },
                    out bool changed);

                Assert.True(changed);
                Assert.True(win.ParamsFoldout.value);
                Assert.NotNull(FindLabeledControl(expanded, "float", "Intensity"));
            }
            finally
            {
                win.Close();
            }
        }

        private class SelfClosingUitkWindow : EditorWindow
        {
            public int UpdateTicks;
            void Update()
            {
                UpdateTicks++;
                Close();
            }
        }

        [Fact]
        public void TickOpenPanelsHandlesWindowSelfCloseWithoutSkippingSiblings()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var closing = EditorWindow.CreateInstance<SelfClosingUitkWindow>();
            closing.Show();
            var sibling = EditorWindow.CreateInstance<UitkHostTestWindow>();
            sibling.Show();
            try
            {
                sibling.EnsureEditorPanelReady(640f, 400f, 1f);
                int siblingUpdatesBefore = sibling.UpdateCount;
                EditorWindow.TickOpenPanels();
                Assert.Equal(1, closing.UpdateTicks);
                Assert.DoesNotContain(closing, EditorWindow.OpenWindows);
                Assert.Equal(siblingUpdatesBefore + 1, sibling.UpdateCount);
            }
            finally
            {
                closing.Close();
                sibling.Close();
            }
        }
    }
}
