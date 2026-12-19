using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public sealed class CustomEditorGuiStreamTests : IDisposable
    {
        readonly IDisposable m_Release = TestRelease.Pin(TestRelease.Measured);

        public void Dispose() => m_Release.Dispose();
        // ── Sample Types for CustomEditor, PropertyDrawer, EditorWindow, MenuItem ─────────────

        sealed class SampleComponent : MonoBehaviour
        {
            public float speed = 5.0f;
            public bool turbo = false;
            public int buttonClicks = 0;
        }

        [CustomEditor(typeof(SampleComponent))]
        sealed class SampleComponentEditor : Editor
        {
            public override void OnInspectorGUI()
            {
                serializedObject.Update();
                var speedProp = serializedObject.FindProperty("speed");
                var turboProp = serializedObject.FindProperty("turbo");

                EditorGUILayout.HelpBox("Custom Sample Inspector", MessageType.Warning);
                EditorGUI.BeginChangeCheck();
                float nextSpeed = EditorGUILayout.FloatField("Move Speed", speedProp.floatValue);
                bool nextTurbo = EditorGUILayout.Toggle("Turbo Mode", turboProp.boolValue);
                if (EditorGUI.EndChangeCheck())
                {
                    speedProp.floatValue = nextSpeed;
                    turboProp.boolValue = nextTurbo;
                    serializedObject.ApplyModifiedProperties();
                }

                if (GUILayout.Button("Boost Speed"))
                {
                    var comp = (SampleComponent)target;
                    Undo.RecordObject(comp, "Boost Speed");
                    comp.buttonClicks++;
                    comp.speed += 10f;
                }
            }
        }

        sealed class SampleUitkComponent : MonoBehaviour
        {
            public float power = 2.5f;
            public bool armed = false;
            public int firedCount = 0;
        }

        [CustomEditor(typeof(SampleUitkComponent))]
        sealed class SampleUitkEditor : Editor
        {
            public override VisualElement CreateInspectorGUI()
            {
                var comp = (SampleUitkComponent)target;
                var root = new VisualElement();
                root.Add(new Label("UITK Panel"));

                var fold = new Foldout { text = "Advanced", value = true };
                var powerField = new FloatField("Power") { value = comp.power };
                powerField.RegisterValueChangedCallback(evt => comp.power = evt.newValue);
                fold.Add(powerField);

                var armedToggle = new Toggle("Armed") { value = comp.armed };
                armedToggle.RegisterValueChangedCallback(evt => comp.armed = evt.newValue);
                fold.Add(armedToggle);
                root.Add(fold);

                var btn = new Button(() => comp.firedCount++) { text = "Fire" };
                root.Add(btn);
                return root;
            }
        }

        sealed class SampleAttr : PropertyAttribute
        {
            public readonly string Tag;
            public SampleAttr(string tag) => Tag = tag;
        }

        [CustomPropertyDrawer(typeof(SampleAttr))]
        sealed class SampleAttrDrawer : PropertyDrawer
        {
            public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
            {
                var attr = (SampleAttr)attribute;
                EditorGUI.HelpBox(position, $"Drawer:{attr.Tag}", MessageType.Info);
                EditorGUI.BeginChangeCheck();
                int updated = EditorGUI.IntField(position, $"{label.text} ({attr.Tag})", property.intValue);
                if (EditorGUI.EndChangeCheck())
                    property.intValue = updated;
            }
        }

        sealed class SampleDrawerHost : MonoBehaviour
        {
            [SampleAttr("XP")]
            public int level = 3;
        }

        sealed class SampleWindow : EditorWindow
        {
            public string note = "hello";
            public int clicks = 0;
            public static bool Destroyed;

            void OnGUI()
            {
                EditorGUILayout.LabelField("Window Header", EditorStyles.boldLabel);
                note = EditorGUILayout.TextField("Note", note);
                if (GUILayout.Button("Run Action"))
                    clicks++;
            }

            void OnDestroy()
            {
                Destroyed = true;
            }
        }

        static class SampleMenuHooks
        {
            public static bool CanRun;
            public static int ExecutedCount;

            [MenuItem("Tools/Sample Test Action", true)]
            static bool ValidateSampleAction() => CanRun;

            [MenuItem("Tools/Sample Test Action")]
            static void RunSampleAction() => ExecutedCount++;
        }

        // ── Helpers ──────────────────────────────────────────────────────────────────────────

        static JsonDocument Exec(string tool, object arguments = null)
        {
            var payload = JsonSerializer.Serialize(new { tool, arguments = arguments ?? new { } });
            var raw = EditMcpBridge.Execute(Encoding.UTF8.GetBytes(payload));
            return JsonDocument.Parse(raw);
        }

        static IDisposable WithTestAssemblyRegistered()
        {
            var asmField = typeof(GameDomain).GetField("s_Assemblies", BindingFlags.Static | BindingFlags.NonPublic);
            var genField = typeof(GameDomain).GetField("s_Generation", BindingFlags.Static | BindingFlags.NonPublic);
            var assemblies = (List<Assembly>)asmField.GetValue(null);
            var original = assemblies.ToArray();
            int oldGen = (int)genField.GetValue(null);

            if (!assemblies.Contains(typeof(CustomEditorGuiStreamTests).Assembly))
                assemblies.Add(typeof(CustomEditorGuiStreamTests).Assembly);
            genField.SetValue(null, oldGen + 1);
            CustomEditorAttributes.Rebuild();
            DrawerDispatch.ClearDomainCaches();
            TypeCache.Clear();
            EditMcpBridge.ClearCustomEditorCache();

            return new RestoreScope(() =>
            {
                assemblies.Clear();
                assemblies.AddRange(original);
                genField.SetValue(null, oldGen);
                CustomEditorAttributes.Rebuild();
                DrawerDispatch.ClearDomainCaches();
                TypeCache.Clear();
                EditMcpBridge.ClearCustomEditorCache();
            });
        }

        sealed class RestoreScope : IDisposable
        {
            readonly Action m_OnDispose;
            public RestoreScope(Action onDispose) => m_OnDispose = onDispose;
            public void Dispose() => m_OnDispose?.Invoke();
        }

        static void CleanupOpenScenes()
        {
            foreach (var scene in SceneRegistry.Loaded.ToArray())
            {
                if (scene == null || SceneRegistry.IsDontDestroyOnLoad(scene)) continue;
                foreach (var root in scene.Roots.ToArray())
                    if (root != null && !root.m_Destroyed) Object.DestroyImmediate(root);
            }
            Selection.objects = Array.Empty<Object>();
            foreach (var win in EditorWindow.OpenWindows.ToArray())
                if (win != null && !win.m_Destroyed) win.Close();
            EditMcpBridge.ClearCustomEditorCache();
            EditModeView.RenderGameViewInEditMode = false;
            Undo.ClearAll();
        }

        static JsonElement FindCommand(JsonElement commands, string kind, string labelOrText = null)
        {
            foreach (var cmd in commands.EnumerateArray())
            {
                if (cmd.GetProperty("kind").GetString() != kind) continue;
                if (labelOrText == null) return cmd;
                if (cmd.GetProperty("label").GetString() == labelOrText
                    || cmd.GetProperty("text").GetString() == labelOrText)
                    return cmd;
            }
            throw new Xunit.Sdk.XunitException($"Command kind='{kind}' labelOrText='{labelOrText}' not found in {commands.GetRawText()}");
        }

        // ── Tests ────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void CustomEditorStreamsCommandsReplaysEventsAndSupportsUndo()
        {
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            EditorSession.IsPlaying = false;
            EditorSession.InteractiveEditMode = true;
            using var _asm = WithTestAssemblyRegistered();
            try
            {
                using var _scene = Exec("scene_new", new { setup = "EmptyScene", mode = "Single" });
                var go = new GameObject("SampleTarget");
                var comp = go.AddComponent<SampleComponent>();
                var collider = go.AddComponent<BoxCollider>();

                string compId = EditMcpBridge.MakeHandle(comp);
                string colId = EditMcpBridge.MakeHandle(collider);

                // Plain component without custom editor or drawer returns hasCustomEditor=false fast.
                using var plainDoc = Exec("_editor_gui_inspector", new { targetId = colId });
                Assert.True(plainDoc.RootElement.GetProperty("ok").GetBoolean());
                var plainRes = plainDoc.RootElement.GetProperty("result");
                Assert.False(plainRes.GetProperty("hasCustomEditor").GetBoolean());
                Assert.Equal(0, plainRes.GetProperty("commands").GetArrayLength());

                // First render pass on SampleComponent streams HelpBox, FloatField, Toggle, Button.
                using var renderDoc = Exec("_editor_gui_inspector", new { targetId = compId });
                Assert.True(renderDoc.RootElement.GetProperty("ok").GetBoolean());
                var res = renderDoc.RootElement.GetProperty("result");
                Assert.True(res.GetProperty("hasCustomEditor").GetBoolean());
                Assert.Contains(nameof(SampleComponentEditor), res.GetProperty("editorType").GetString());

                var cmds = res.GetProperty("commands");
                var helpBox = FindCommand(cmds, "help_box", "Custom Sample Inspector");
                Assert.Equal("warning", helpBox.GetProperty("messageType").GetString());
                var floatCmd = FindCommand(cmds, "float", "Move Speed");
                Assert.Equal(5.0, floatCmd.GetProperty("value").GetDouble(), 3);
                var toggleCmd = FindCommand(cmds, "toggle", "Turbo Mode");
                Assert.False(toggleCmd.GetProperty("value").GetBoolean());
                var buttonCmd = FindCommand(cmds, "button", "Boost Speed");

                string floatId = floatCmd.GetProperty("id").GetString();
                string toggleId = toggleCmd.GetProperty("id").GetString();
                string buttonId = buttonCmd.GetProperty("id").GetString();

                // Replay float edit + toggle edit via SerializedObject.ApplyModifiedProperties() (with Undo).
                Undo.IncrementCurrentGroup();
                using var editDoc = Exec("_editor_gui_inspector", new
                {
                    targetId = compId,
                    events = new object[]
                    {
                        new { controlId = floatId, kind = "change", value = 12.5 },
                        new { controlId = toggleId, kind = "change", value = true },
                    },
                });
                Assert.True(editDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal(12.5f, comp.speed, 3);
                Assert.True(comp.turbo);

                // Replay button click -> Undo.RecordObject + mutation.
                Undo.IncrementCurrentGroup();
                using var clickDoc = Exec("_editor_gui_inspector", new
                {
                    targetId = compId,
                    events = new object[]
                    {
                        new { controlId = buttonId, kind = "click", value = true },
                    },
                });
                Assert.True(clickDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal(1, comp.buttonClicks);
                Assert.Equal(22.5f, comp.speed, 3);

                // Undo restores pre-click state, then second Undo restores original speed/turbo.
                Undo.PerformUndo();
                Assert.Equal(0, comp.buttonClicks);
                Assert.Equal(12.5f, comp.speed, 3);

                Undo.PerformUndo();
                Assert.Equal(5.0f, comp.speed, 3);
                Assert.False(comp.turbo);
            }
            finally
            {
                CleanupOpenScenes();
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.InteractiveEditMode = prevInteractive;
            }
        }

        [Fact]
        public void CustomUiToolkitInspectorStreamsVisualElementsAndDispatchesCallbacks()
        {
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            EditorSession.IsPlaying = false;
            EditorSession.InteractiveEditMode = true;
            using var _asm = WithTestAssemblyRegistered();
            try
            {
                using var _scene = Exec("scene_new", new { setup = "EmptyScene", mode = "Single" });
                var go = new GameObject("UitkTarget");
                var comp = go.AddComponent<SampleUitkComponent>();
                string compId = EditMcpBridge.MakeHandle(comp);

                using var renderDoc = Exec("_editor_gui_inspector", new { targetId = compId });
                Assert.True(renderDoc.RootElement.GetProperty("ok").GetBoolean());
                var res = renderDoc.RootElement.GetProperty("result");
                Assert.True(res.GetProperty("hasCustomEditor").GetBoolean());
                var cmds = res.GetProperty("commands");

                FindCommand(cmds, "label", "UITK Panel");
                FindCommand(cmds, "foldout_begin", "Advanced");
                var powerCmd = FindCommand(cmds, "float", "Power");
                var armedCmd = FindCommand(cmds, "toggle", "Armed");
                var fireCmd = FindCommand(cmds, "button", "Fire");

                using var eventDoc = Exec("_editor_gui_inspector", new
                {
                    targetId = compId,
                    events = new object[]
                    {
                        new { controlId = powerCmd.GetProperty("id").GetString(), kind = "change", value = 9.75 },
                        new { controlId = armedCmd.GetProperty("id").GetString(), kind = "change", value = true },
                        new { controlId = fireCmd.GetProperty("id").GetString(), kind = "click", value = true },
                    },
                });
                Assert.True(eventDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal(9.75f, comp.power, 3);
                Assert.True(comp.armed);
                Assert.Equal(1, comp.firedCount);
            }
            finally
            {
                CleanupOpenScenes();
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.InteractiveEditMode = prevInteractive;
            }
        }

        [Fact]
        public void CustomPropertyDrawerRendersThroughPropertyFieldAndMutatesValue()
        {
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            EditorSession.IsPlaying = false;
            EditorSession.InteractiveEditMode = true;
            using var _asm = WithTestAssemblyRegistered();
            try
            {
                using var _scene = Exec("scene_new", new { setup = "EmptyScene", mode = "Single" });
                var go = new GameObject("DrawerTarget");
                var host = go.AddComponent<SampleDrawerHost>();
                string hostId = EditMcpBridge.MakeHandle(host);

                using var renderDoc = Exec("_editor_gui_inspector", new { targetId = hostId });
                Assert.True(renderDoc.RootElement.GetProperty("ok").GetBoolean());
                var res = renderDoc.RootElement.GetProperty("result");
                Assert.True(res.GetProperty("hasCustomEditor").GetBoolean());
                var cmds = res.GetProperty("commands");

                FindCommand(cmds, "help_box", "Drawer:XP");
                var intCmd = FindCommand(cmds, "int", "Level (XP)");
                Assert.Equal(3, intCmd.GetProperty("value").GetInt32());

                using var editDoc = Exec("_editor_gui_inspector", new
                {
                    targetId = hostId,
                    events = new object[]
                    {
                        new { controlId = intCmd.GetProperty("id").GetString(), kind = "change", value = 42 },
                    },
                });
                Assert.True(editDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal(42, host.level);
            }
            finally
            {
                CleanupOpenScenes();
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.InteractiveEditMode = prevInteractive;
            }
        }

        [Fact]
        public void CustomEditorWindowListsRendersHandlesClicksAndClosesCleanly()
        {
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            EditorSession.IsPlaying = false;
            EditorSession.InteractiveEditMode = true;
            SampleWindow.Destroyed = false;
            try
            {
                var win = EditorWindow.GetWindow<SampleWindow>("My Sample Window");
                Assert.NotNull(win);

                using var listDoc = Exec("_editor_gui_windows");
                Assert.True(listDoc.RootElement.GetProperty("ok").GetBoolean());
                var windows = listDoc.RootElement.GetProperty("result").GetProperty("windows");
                JsonElement found = default;
                bool matched = false;
                foreach (var w in windows.EnumerateArray())
                {
                    if (w.GetProperty("title").GetString() == "My Sample Window")
                    {
                        found = w;
                        matched = true;
                        break;
                    }
                }
                Assert.True(matched, $"Expected 'My Sample Window' in {windows.GetRawText()}");
                string windowId = found.GetProperty("windowId").GetString();
                Assert.StartsWith("win:", windowId);

                using var renderDoc = Exec("_editor_gui_window_render", new { windowId });
                Assert.True(renderDoc.RootElement.GetProperty("ok").GetBoolean());
                var res = renderDoc.RootElement.GetProperty("result");
                Assert.True(res.GetProperty("hasCustomEditor").GetBoolean());
                Assert.Equal("My Sample Window", res.GetProperty("title").GetString());

                var cmds = res.GetProperty("commands");
                var lbl = FindCommand(cmds, "label", "Window Header");
                Assert.True(lbl.GetProperty("bold").GetBoolean());
                var txt = FindCommand(cmds, "text", "Note");
                Assert.Equal("hello", txt.GetProperty("value").GetString());
                var btn = FindCommand(cmds, "button", "Run Action");

                using var clickDoc = Exec("_editor_gui_window_render", new
                {
                    windowId,
                    events = new object[]
                    {
                        new { controlId = txt.GetProperty("id").GetString(), kind = "change", value = "updated" },
                        new { controlId = btn.GetProperty("id").GetString(), kind = "click", value = true },
                    },
                });
                Assert.True(clickDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("updated", win.note);
                Assert.Equal(1, win.clicks);

                using var closeDoc = Exec("_editor_gui_window_close", new { windowId });
                Assert.True(closeDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(closeDoc.RootElement.GetProperty("result").GetProperty("closed").GetBoolean());
                Assert.True(SampleWindow.Destroyed);

                using var afterCloseDoc = Exec("_editor_gui_windows");
                foreach (var w in afterCloseDoc.RootElement.GetProperty("result").GetProperty("windows").EnumerateArray())
                    Assert.NotEqual(windowId, w.GetProperty("windowId").GetString());
            }
            finally
            {
                CleanupOpenScenes();
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.InteractiveEditMode = prevInteractive;
            }
        }

        [Fact]
        public void MenuItemWithValidateFunctionReportsEnabledAndExecutes()
        {
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            EditorSession.IsPlaying = false;
            EditorSession.InteractiveEditMode = true;
            SampleMenuHooks.CanRun = false;
            SampleMenuHooks.ExecutedCount = 0;
            using var _asm = WithTestAssemblyRegistered();
            try
            {
                using var disabledDoc = Exec("menu_list", new { prefix = "Tools", includeDisabled = true });
                Assert.True(disabledDoc.RootElement.GetProperty("ok").GetBoolean());
                var disabledItem = disabledDoc.RootElement.GetProperty("result").GetProperty("items")
                    .EnumerateArray()
                    .First(i => i.GetProperty("path").GetString() == "Tools/Sample Test Action");
                Assert.False(disabledItem.GetProperty("enabled").GetBoolean());

                SampleMenuHooks.CanRun = true;
                using var enabledDoc = Exec("menu_list", new { prefix = "Tools", includeDisabled = false });
                Assert.True(enabledDoc.RootElement.GetProperty("ok").GetBoolean());
                var enabledItem = enabledDoc.RootElement.GetProperty("result").GetProperty("items")
                    .EnumerateArray()
                    .First(i => i.GetProperty("path").GetString() == "Tools/Sample Test Action");
                Assert.True(enabledItem.GetProperty("enabled").GetBoolean());

                using var execDoc = Exec("menu_execute", new { path = "Tools/Sample Test Action" });
                Assert.True(execDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(execDoc.RootElement.GetProperty("result").GetProperty("executed").GetBoolean());
                Assert.Equal(1, SampleMenuHooks.ExecutedCount);
            }
            finally
            {
                CleanupOpenScenes();
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.InteractiveEditMode = prevInteractive;
            }
        }

        [Fact]
        public void EditorCameraSetSupportsViewportModeAndRectTransformTools()
        {
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            Tool prevTool = Tools.current;
            bool prevGameView = EditModeView.RenderGameViewInEditMode;
            EditorSession.IsPlaying = false;
            EditorSession.InteractiveEditMode = true;
            try
            {
                Assert.True(EditModeView.SetToolByName("rect"));
                Assert.Equal(Tool.Rect, Tools.current);
                Assert.Equal("rect", EditModeView.CurrentToolName());

                Assert.True(EditModeView.SetToolByName("transform"));
                Assert.Equal(Tool.Transform, Tools.current);
                Assert.Equal("transform", EditModeView.CurrentToolName());

                using var gameDoc = Exec("editor_camera_set", new { tool = "rect", viewportMode = "game" });
                Assert.True(gameDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(EditModeView.RenderGameViewInEditMode);
                Assert.Equal("game", gameDoc.RootElement.GetProperty("result").GetProperty("viewportMode").GetString());
                Assert.Equal("rect", gameDoc.RootElement.GetProperty("result").GetProperty("tool").GetString());

                using var sceneDoc = Exec("editor_camera_set", new { tool = "transform", viewportMode = "scene" });
                Assert.True(sceneDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.False(EditModeView.RenderGameViewInEditMode);
                Assert.Equal("scene", sceneDoc.RootElement.GetProperty("result").GetProperty("viewportMode").GetString());
                Assert.Equal("transform", sceneDoc.RootElement.GetProperty("result").GetProperty("tool").GetString());

                using var badDoc = Exec("editor_camera_set", new { viewportMode = "invalid" });
                Assert.False(badDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("invalid_argument", badDoc.RootElement.GetProperty("error").GetProperty("code").GetString());
            }
            finally
            {
                CleanupOpenScenes();
                Tools.current = prevTool;
                EditModeView.RenderGameViewInEditMode = prevGameView;
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.InteractiveEditMode = prevInteractive;
            }
        }

        sealed class SampleMultiComponent : MonoBehaviour
        {
            public float hp = 50f;
        }

        [CustomEditor(typeof(SampleMultiComponent))]
        [CanEditMultipleObjects]
        sealed class SampleMultiEditor : Editor
        {
            public override void OnInspectorGUI()
            {
                serializedObject.Update();
                EditorGUILayout.HelpBox($"Multi:{targets.Length}", MessageType.Info);
                if (GUILayout.Button("Add10"))
                {
                    var hpProp = serializedObject.FindProperty("hp");
                    hpProp.floatValue += 10f;
                    serializedObject.ApplyModifiedProperties();
                }
            }
        }

        [Fact]
        public void EditorGuiStreamRestoresStateOnExceptionAndExitGui()
        {
            var prevEvent = Event.current;
            bool prevEnabled = GUI.enabled;
            int prevIndent = EditorGUI.indentLevel;

            Assert.Throws<InvalidOperationException>(() =>
                EditorGuiStream.Record(12345, null, () =>
                {
                    EditorGUILayout.BeginHorizontal();
                    EditorGUI.indentLevel = 3;
                    GUI.enabled = false;
                    throw new InvalidOperationException("boom");
                }, out _));

            Assert.False(EditorGuiStream.IsRecording);
            Assert.Same(prevEvent, Event.current);
            Assert.Equal(prevEnabled, GUI.enabled);
            Assert.Equal(prevIndent, EditorGUI.indentLevel);

            var cmds = EditorGuiStream.Record(12346, null, () =>
            {
                EditorGUILayout.BeginVertical();
                EditorGUILayout.LabelField("BeforeExit");
                GUIUtility.ExitGUI();
            }, out _);

            Assert.False(EditorGuiStream.IsRecording);
            Assert.Same(prevEvent, Event.current);
            Assert.Equal(prevEnabled, GUI.enabled);
            Assert.Equal(prevIndent, EditorGUI.indentLevel);
            Assert.NotEmpty(cmds);
        }

        [Fact]
        public void MultiObjectCustomEditorSupportedAndUnsupportedPathsWorkOverNativeBridge()
        {
            using var _asm = WithTestAssemblyRegistered();
            var go1 = new GameObject("Multi1");
            var go2 = new GameObject("Multi2");
            try
            {
                // Unsupported multi-edit: SampleComponentEditor lacks [CanEditMultipleObjects]
                var s1 = go1.AddComponent<SampleComponent>();
                var s2 = go2.AddComponent<SampleComponent>();
                var unsupportedBytes = Unbound.Host.EditorGuiNativeBridge.ReadInspectorCustomGuiBytesForTests(
                    new[] { s1.GetInstanceID(), s2.GetInstanceID() }, 360f);
                Assert.NotEmpty(unsupportedBytes);
                Assert.Contains("Multi-object editing not supported.", Encoding.UTF8.GetString(unsupportedBytes));

                // Supported multi-edit: SampleMultiEditor has [CanEditMultipleObjects]
                var m1 = go1.AddComponent<SampleMultiComponent>();
                var m2 = go2.AddComponent<SampleMultiComponent>();
                var supportedBytes = Unbound.Host.EditorGuiNativeBridge.ReadInspectorCustomGuiBytesForTests(
                    new[] { m1.GetInstanceID(), m2.GetInstanceID() }, 360f);
                Assert.NotEmpty(supportedBytes);
                Assert.Contains("Multi:2", Encoding.UTF8.GetString(supportedBytes));
            }
            finally
            {
                Object.DestroyImmediate(go1);
                Object.DestroyImmediate(go2);
            }
        }

        [Fact]
        public void UssParserHandlesUtf8BomAndImportantDeclarations()
        {
            var sheet = ScriptableObject.CreateInstance<StyleSheet>();
            try
            {
                new Unbound.UIElements.UssImporter("test.uss").Import(sheet, "\uFEFF.test-cls { width: 120px !important; opacity: 0.5 !IMPORTANT; }");
                Assert.NotNull(sheet.rules);
                Assert.NotEmpty(sheet.rules);
                Assert.Equal(2, sheet.rules[0].properties.Length);
            }
            finally
            {
                Object.DestroyImmediate(sheet);
            }
        }

        [Fact]
        public void EditorGuiStreamEmitsBoxContainerForStyledBeginVertical()
        {
            var cmds = EditorGuiStream.Record(12347, null, () =>
            {
                GUILayout.BeginVertical(GUI.skin.box);
                EditorGUILayout.LabelField("InsideBox");
                GUILayout.EndVertical();
            }, out _);

            Assert.Contains(cmds, c => c.Kind == "box_begin");
            Assert.Contains(cmds, c => c.Kind == "box_end");
            Assert.Contains(cmds, c => c.Kind == "label" && (c.Text == "InsideBox" || c.Label == "InsideBox"));
        }

        [Fact]
        public void PositionedCurveFieldPreservesTightCanvasBoundsAndNormalizedPoints()
        {
            var curve = AnimationCurve.EaseInOut(0f, 0f, 1f, 1f);
            var cmds = EditorGuiStream.Record(12348, null, () =>
            {
                using (EditorGuiStream.ExplicitRectScope())
                {
                    EditorGUI.CurveField(new Rect(40f, 200f, 200f, 18f), "Speed", curve);
                    EditorGUI.CurveField(new Rect(40f, 224f, 200f, 18f), curve);
                }
                EditorGUILayout.CurveField("LayoutCurve", curve);
            }, out _);

            var canvasBegin = cmds.Find(c => c.Kind == "canvas_begin");
            Assert.NotNull(canvasBegin);
            Assert.True(canvasBegin.Rect.HasValue);
            // Canvas height should cover y=200..242 (~42px), NOT y=0..242 (~242px)!
            Assert.InRange(canvasBegin.Rect.Value.height, 24f, 60f);

            var curveCmds = cmds.FindAll(c => c.Kind == "curve");
            Assert.Equal(3, curveCmds.Count);
            foreach (var cc in curveCmds)
            {
                Assert.NotNull(cc.Points);
                Assert.True(cc.Points.Length >= 4);
                for (int i = 0; i < cc.Points.Length; i++)
                    Assert.InRange(cc.Points[i], -0.01f, 1.01f);
            }
        }

        [Fact]
        public void GuiLayoutUtilityGetRectRespectsFixedWidthExpandWidthAndNonFiniteOptions()
        {
            EditorGuiStream.SetCurrentWindowSize(360f, 600f);
            Rect rFixed = default, rDefaultStretch = default, rExpanded = default, rAfterNan = default;
            EditorGuiStream.Record(12349, null, () =>
            {
                rFixed = GUILayoutUtility.GetRect(100f, 24f, GUILayout.Width(100f));
                rDefaultStretch = GUILayoutUtility.GetRect(100f, 24f);
                rExpanded = GUILayoutUtility.GetRect(100f, 24f, GUILayout.ExpandWidth(true));
                _ = GUILayoutUtility.GetRect(100f, 24f, GUILayout.Height(float.NaN), GUILayout.Width(float.PositiveInfinity));
                rAfterNan = GUILayoutUtility.GetRect(120f, 20f, GUILayout.ExpandWidth(false));
            }, out _);

            Assert.Equal(100f, rFixed.width, 1);
            Assert.Equal(24f, rFixed.height, 1);
            // GUIStyle.none has stretchWidth = true in Unity, so without Width/ExpandWidth(false)
            // a vertical group stretches the rect to the container width.
            Assert.Equal(360f, rDefaultStretch.width, 1);
            Assert.Equal(360f, rExpanded.width, 1);
            Assert.True(float.IsFinite(rAfterNan.y) && rAfterNan.y > rExpanded.y);
            Assert.Equal(120f, rAfterNan.width, 1);
        }

        [Fact]
        public void TwoPassLayoutProducesCompactEmptyVerticalAndAlignedMixedHorizontalToolbar()
        {
            EditorGuiStream.SetCurrentWindowSize(320f, 600f);
            Rect headerRect = default, btnRect = default, emptyBodyRect = default, populatedBodyRect = default;

            var cmds = EditorGuiStream.Record(12350, null, () =>
            {
                // Mixed horizontal toolbar header (flow labels + positioned button + border rects).
                headerRect = EditorGUILayout.BeginHorizontal();
                GUILayout.Label("Scriptable Object Installers");
                GUILayout.Label("Empty");
                btnRect = GUILayoutUtility.GetRect(22f, 18f, GUILayout.Width(22f), GUILayout.Height(18f));
                GUI.Button(btnRect, "");
                EditorGUI.DrawRect(new Rect(headerRect.x, headerRect.y, headerRect.width, 1f), Color.gray);
                EditorGUI.DrawRect(new Rect(headerRect.x, headerRect.yMax - 1f, headerRect.width, 1f), Color.gray);
                EditorGUILayout.EndHorizontal();

                // Empty collection body: must have 0 height (no ~260px blowup) and emit no background box.
                emptyBodyRect = EditorGUILayout.BeginVertical();
                EditorGUI.DrawRect(emptyBodyRect, new Color(0.15f, 0.15f, 0.15f, 1f));
                EditorGUILayout.EndVertical();

                // Control 1: populated vertical body has compact content height (neither 0 nor 260)
                // and promotes its background rect_fill together with its child labels.
                populatedBodyRect = EditorGUILayout.BeginVertical();
                EditorGUI.DrawRect(populatedBodyRect, new Color(0.15f, 0.15f, 0.15f, 1f));
                GUILayout.Label("Item 0");
                GUILayout.Label("Item 1");
                EditorGUILayout.EndVertical();

                // Control 2: pure flow horizontal group without positioned draws stays native flow.
                EditorGUILayout.BeginHorizontal();
                GUILayout.Label("PlainFlow");
                GUILayout.Button("FlowBtn");
                EditorGUILayout.EndHorizontal();
            }, out _);

            Assert.Equal(0f, emptyBodyRect.height, 1);
            Assert.InRange(headerRect.width, 200f, 320f);
            Assert.InRange(headerRect.height, 14f, 30f);
            Assert.True(btnRect.x > 40f, $"Toolbar button must sit right of labels, got x={btnRect.x}");
            Assert.True(MathF.Abs(btnRect.y - headerRect.y) <= 6f, $"Toolbar button must share header row y={headerRect.y}, got {btnRect.y}");

            // Populated body control has real compact height for two labels.
            Assert.InRange(populatedBodyRect.height, 24f, 64f);

            // Header canvas is compact, transparent, and contains both promoted labels and button.
            var canvases = cmds.FindAll(c => c.Kind == "canvas_begin");
            Assert.Equal(2, canvases.Count);
            Assert.True(canvases[0].Rect.HasValue);
            Assert.InRange(canvases[0].Rect.Value.width, 200f, 320f);
            Assert.InRange(canvases[0].Rect.Value.height, 16f, 30f);
            Assert.True(canvases[0].Color.HasValue && canvases[0].Color.Value.a == 0f);
            Assert.Contains(cmds, c => c.Kind == "label" && c.Text == "Scriptable Object Installers" && c.Rect.HasValue);
            Assert.Contains(cmds, c => c.Kind == "label" && c.Text == "Empty" && c.Rect.HasValue);
            Assert.Contains(cmds, c => c.Kind == "button" && c.Rect.HasValue);

            // Zero ~260px empty box blowup anywhere in the command stream.
            Assert.DoesNotContain(cmds, c => c.Rect.HasValue && c.Rect.Value.height > 100f);

            // Pure flow control remains unpromoted native flow commands.
            Assert.Contains(cmds, c => c.Kind == "horizontal_begin");
            Assert.Contains(cmds, c => c.Kind == "label" && c.Text == "PlainFlow" && !c.Rect.HasValue);
            Assert.Contains(cmds, c => c.Kind == "button" && c.Text == "FlowBtn" && !c.Rect.HasValue);
        }

        [Fact]
        public void TwoPassLayoutPromotesFoldoutInMixedHeaderAndSurvivesDivergentRepaint()
        {
            EditorGuiStream.SetCurrentWindowSize(340f, 600f);
            bool foldoutState = false;
            Rect extraRepaintRect = default;

            var cmds = EditorGuiStream.Record(12351, null, () =>
            {
                var row = EditorGUILayout.BeginHorizontal();
                foldoutState = EditorGUILayout.Foldout(foldoutState, "Populated Items");
                GUILayout.Label("2 items");
                var addBtn = GUILayoutUtility.GetRect(22f, 18f, GUILayout.Width(22f), GUILayout.Height(18f));
                GUI.Button(addBtn, "");
                EditorGUI.DrawRect(new Rect(row.x, row.yMax - 1f, row.width, 1f), Color.gray);
                EditorGUILayout.EndHorizontal();

                // Edge case: script calls an extra GetRect only during Repaint (divergent from Layout).
                if (Event.current.type == EventType.Repaint)
                    extraRepaintRect = GUILayoutUtility.GetRect(40f, 20f);
            }, out _);

            // Adjacent foldout_begin/foldout_end promoted into a positioned "foldout" command.
            var foldoutCmd = cmds.Find(c => c.Kind == "foldout" && c.Label == "Populated Items");
            Assert.NotNull(foldoutCmd);
            Assert.True(foldoutCmd.Rect.HasValue);
            Assert.True(float.IsFinite(extraRepaintRect.width) && extraRepaintRect.width > 0f);
            Assert.True(float.IsFinite(extraRepaintRect.height) && extraRepaintRect.height > 0f);

            // Replay click event on the promoted foldout control to verify interactive state updates.
            var evs = new List<GuiStreamEvent>
            {
                new GuiStreamEvent { ControlId = foldoutCmd.Id, Kind = "change", Value = System.Text.Json.Nodes.JsonValue.Create(true) },
            };
            EditorGuiStream.Record(12351, evs, () =>
            {
                var row = EditorGUILayout.BeginHorizontal();
                foldoutState = EditorGUILayout.Foldout(foldoutState, "Populated Items");
                GUILayout.Label("2 items");
                var addBtn = GUILayoutUtility.GetRect(22f, 18f, GUILayout.Width(22f), GUILayout.Height(18f));
                GUI.Button(addBtn, "");
                EditorGUI.DrawRect(new Rect(row.x, row.yMax - 1f, row.width, 1f), Color.gray);
                EditorGUILayout.EndHorizontal();
            }, out bool changed);

            Assert.True(changed);
            Assert.True(foldoutState);
        }

        [Fact]
        public void RuntimeCreateShaderAssetWithProgramRegistersGeneratedSourceAndKeepsDrawnName()
        {
            string prevProject = ProjectInfo.ProjectPath;
            string tempProject = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "unbound-cb104-shader-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(tempProject);
            ProjectInfo.ProjectPath = tempProject;
            Shader programShader = null;
            Shader stubShader = null;
            try
            {
                const string programSource =
                    "Shader \"Hidden/Tests/RuntimeIconShader\" { SubShader { Pass { CGPROGRAM\n"
                    + "#pragma vertex vert\n#pragma fragment frag\n"
                    + "float4 vert(float4 v : POSITION) : SV_POSITION { return v; }\n"
                    + "float4 frag() : SV_Target { return float4(1,1,1,1); }\n"
                    + "ENDCG } } }";
                programShader = ShaderUtil.CreateShaderAsset(programSource);
                Assert.Equal("Hidden/Tests/RuntimeIconShader", programShader.name);
                Assert.Equal(programShader.name, programShader.DrawnName);
                string genFile = GeneratedShaders.FileOf(programShader);
                Assert.False(string.IsNullOrEmpty(genFile));
                Assert.True(System.IO.File.Exists(genFile));

                // Control: empty pass without CGPROGRAM/HLSLPROGRAM writes no generated shader file.
                stubShader = ShaderUtil.CreateShaderAsset("Shader \"Hidden/Tests/StubOnly\" { SubShader { Pass { } } }");
                Assert.Null(GeneratedShaders.FileOf(stubShader));
            }
            finally
            {
                if (programShader != null) Object.DestroyImmediate(programShader);
                if (stubShader != null) Object.DestroyImmediate(stubShader);
                ProjectInfo.ProjectPath = prevProject;
                try { System.IO.Directory.Delete(tempProject, true); } catch { }
            }
        }

        [Fact]
        public void GraphicsDrawTextureQuadUsesClockwiseWindingAndSilentlyBindsUndeclaredMainTex()
        {
            var shader = ShaderUtil.CreateShaderAsset("Shader \"Hidden/Tests/NoMainTexProp\" { SubShader { Pass { } } }");
            var mat = new Material(shader);
            var tex = new Texture2D(4, 4, TextureFormat.Alpha8, false);
            var errors = new List<string>();
            Application.LogCallback onLog = (msg, _, type) => { if (type == LogType.Error) errors.Add(msg); };
            Application.logMessageReceived += onLog;
            try
            {
                // Draw twice into a non-recording path (no active EditorGuiStream) to verify
                // Graphics.DrawTexture binds _MainTex silently without missing-property errors.
                Graphics.DrawTexture(new Rect(0f, 0f, 16f, 16f), tex, mat);
                Graphics.DrawTexture(new Rect(0f, 0f, 16f, 16f), tex, mat);

                Assert.Empty(errors);
                var quadField = typeof(Graphics).GetField("s_TextureQuad", BindingFlags.Static | BindingFlags.NonPublic);
                var quad = (Mesh)quadField.GetValue(null);
                Assert.NotNull(quad);
                // Clockwise in GUI top-down pixel projection: (0->3->2, 0->2->1) so Cull Back renders.
                Assert.Equal(new[] { 0, 3, 2, 0, 2, 1 }, quad.triangles);
            }
            finally
            {
                Application.logMessageReceived -= onLog;
                Object.DestroyImmediate(tex);
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(shader);
            }
        }

        [Fact]
        public void GuiMaterialRenderTexturePoolRegistersAsAssetAndUnregistersOnResizeAndEviction()
        {
            Graphics.ClearGuiMaterialRtPoolsForTest();
            try
            {
                Graphics.ResetGuiMaterialRtPool(90001);
                var rt1 = Graphics.AcquireGuiMaterialRtForTest(90001, 32, 32);
                Assert.NotNull(rt1);
                int id1 = rt1.GetInstanceID();
                Assert.True(id1 > 0);
                Assert.Equal(HideFlags.HideAndDontSave, rt1.hideFlags);
                Assert.Same(rt1, ObjectRegistry.FindById(id1));

                // Reusing same scope & dimensions returns the exact pooled RT without allocating.
                Graphics.ResetGuiMaterialRtPool(90001);
                var rt1Reused = Graphics.AcquireGuiMaterialRtForTest(90001, 32, 32);
                Assert.Same(rt1, rt1Reused);

                // Resizing destroys and unregisters the replaced RT cleanly.
                Graphics.ResetGuiMaterialRtPool(90001);
                var rt1Resized = Graphics.AcquireGuiMaterialRtForTest(90001, 64, 64);
                Assert.NotSame(rt1, rt1Resized);
                Assert.True(rt1.m_Destroyed);
                Assert.Null(ObjectRegistry.FindById(id1));
                Assert.DoesNotContain(rt1, Object.FindObjectsByType<RenderTexture>(FindObjectsSortMode.None));
                Assert.DoesNotContain(rt1, Resources.FindObjectsOfTypeAll<RenderTexture>());
                int id1Resized = rt1Resized.GetInstanceID();
                Assert.Same(rt1Resized, ObjectRegistry.FindById(id1Resized));

                // Filling past the 16-scope cap evicts the oldest scope (90001) and unregisters its RT.
                for (int i = 0; i < 16; i++)
                {
                    int scopeId = 90010 + i;
                    Graphics.ResetGuiMaterialRtPool(scopeId);
                    var scopedRt = Graphics.AcquireGuiMaterialRtForTest(scopeId, 16, 16);
                    Assert.NotNull(scopedRt);
                }
                Assert.True(rt1Resized.m_Destroyed);
                Assert.Null(ObjectRegistry.FindById(id1Resized));
                Assert.DoesNotContain(rt1Resized, Object.FindObjectsByType<RenderTexture>(FindObjectsSortMode.None));
                Assert.DoesNotContain(rt1Resized, Resources.FindObjectsOfTypeAll<RenderTexture>());
            }
            finally
            {
                Graphics.ClearGuiMaterialRtPoolsForTest();
            }
        }

        [Fact]
        public void RecordingWordWrappedLabelFieldAndNonWideHelpBoxLeavesNoPendingPrefix()
        {
            EditorGuiStream.SetCurrentWindowSize(360f, 600f);
            var wrappedStyle = new GUIStyle { wordWrap = true };
            var exceptions = new List<string>();
            Application.LogCallback onLog = (msg, _, type) =>
            {
                if (type == LogType.Exception || type == LogType.Error)
                    exceptions.Add(msg);
            };
            Color savedColor = GUI.color;
            Application.logMessageReceived += onLog;
            try
            {
                GUI.color = new Color(0.25f, 0.5f, 0.75f, 1f);
                var cmds = EditorGuiStream.Record(12355, null, () =>
                {
                    EditorGUILayout.LabelField("WrappedPrefix", "Wrapped body text", wrappedStyle);
                    EditorGUILayout.HelpBox("Non-wide help message", MessageType.Warning, wide: false);
                }, out _);

                Assert.Contains(cmds, c => c.Kind == "label" && c.Label == "WrappedPrefix");
                Assert.Contains(cmds, c => c.Kind == "help_box" && c.Text == "Non-wide help message");

                // Outside OnGUI (Event.current == null), taking a control ID must not trip a stale pending prefix.
                Assert.Null(Event.current);
                GUI.color = new Color(0.1f, 0.2f, 0.3f, 1f);
                _ = GUIUtility.GetControlID(FocusType.Passive);
                Assert.Empty(exceptions);
                Assert.Equal(new Color(0.1f, 0.2f, 0.3f, 1f), GUI.color);

                // Control: an actual dangling EditorGUILayout.PrefixLabel DOES trip the exception outside OnGUI.
                try
                {
                    EditorGuiStream.Record(12357, null, () =>
                    {
                        EditorGUILayout.PrefixLabel(new GUIContent("Dangling"));
                    }, out _);
                    Assert.Null(Event.current);
                    _ = GUIUtility.GetControlID(FocusType.Passive);
                    Assert.NotEmpty(exceptions);
                }
                finally
                {
                    // Drain the control's intentionally dangling pending prefix inside a valid Layout event.
                    var prevEvent = Event.current;
                    Event.current = new Event { type = EventType.Layout };
                    _ = GUIUtility.GetControlID(FocusType.Passive);
                    Event.current = prevEvent;
                }
            }
            finally
            {
                GUI.color = savedColor;
                Application.logMessageReceived -= onLog;
            }
        }

        [Fact]
        public void GraphicsDrawTextureSkipsImmediateDrawDuringMeasuringLayoutPass()
        {
            EditorGuiStream.SetCurrentWindowSize(320f, 400f);
            var tex = new Texture2D(8, 8, TextureFormat.RGBA32, false);
            var quadField = typeof(Graphics).GetField("s_TextureQuad", BindingFlags.Static | BindingFlags.NonPublic);
            var prevQuad = (Mesh)quadField.GetValue(null);
            quadField.SetValue(null, null);
            try
            {
                int callsSeen = 0;
                var cmds = EditorGuiStream.Record(12356, null, () =>
                {
                    callsSeen++;
                    // Unguarded DrawTexture (called in both Layout and Repaint passes).
                    var r = GUILayoutUtility.GetRect(24f, 24f, GUILayout.Width(24f), GUILayout.Height(24f));
                    Graphics.DrawTexture(r, tex);
                }, out _);

                Assert.Equal(2, callsSeen);
                // Measuring Layout pass returned early without touching immediate s_TextureQuad;
                // Repaint pass recorded the texture into the stream.
                Assert.Null(quadField.GetValue(null));
                Assert.Contains(cmds, c => c.Kind == "texture" && c.Texture != null && c.Texture.Handle == TextureHandles.Of(tex));
            }
            finally
            {
                if (quadField.GetValue(null) == null)
                    quadField.SetValue(null, prevQuad);
                Object.DestroyImmediate(tex);
            }
        }

        sealed class CyclicTestDropdown : UnityEditor.IMGUI.Controls.AdvancedDropdown
        {
            public CyclicTestDropdown() : base(new UnityEditor.IMGUI.Controls.AdvancedDropdownState()) { }

            protected override UnityEditor.IMGUI.Controls.AdvancedDropdownItem BuildRoot()
            {
                var root = new UnityEditor.IMGUI.Controls.AdvancedDropdownItem("Root");
                var a = new UnityEditor.IMGUI.Controls.AdvancedDropdownItem("A");
                var b = new UnityEditor.IMGUI.Controls.AdvancedDropdownItem("B");
                a.AddChild(a); // self-cycle must be ignored
                a.AddChild(b);
                b.AddChild(a); // 2-node cycle must not stack-overflow
                root.AddChild(a);
                root.SortChildren((x, y) => string.CompareOrdinal(x.name, y.name), recursive: true);
                return root;
            }
        }

        [Fact]
        public void AdvancedDropdownSurvivesCyclesWithoutLeakingWindow()
        {
            int openBefore = EditorWindow.OpenWindows.Count;
            var dd = new CyclicTestDropdown();
            dd.Show(new Rect(10f, 10f, 120f, 20f));
            Assert.Equal(openBefore, EditorWindow.OpenWindows.Count);
        }

        [Fact]
        public void AssetDatabaseFindAssetsMatchesStyleSheetUssTssUxmlAndWildcardNames()
        {
            const string listing =
                "[" +
                "{\"guid\":\"00000000000000002000000000000001\",\"path\":\"Assets/UI\",\"kind\":\"folder\",\"labels\":[]}," +
                "{\"guid\":\"00000000000000002000000000000002\",\"path\":\"Assets/UI/MyThemeStyle.uss\",\"kind\":\"unknown\",\"labels\":[]}," +
                "{\"guid\":\"00000000000000002000000000000003\",\"path\":\"Assets/UI/DarkTheme.tss\",\"kind\":\"unknown\",\"labels\":[]}," +
                "{\"guid\":\"00000000000000002000000000000004\",\"path\":\"Assets/UI/MainView.uxml\",\"kind\":\"unknown\",\"labels\":[]}" +
                "]";
            using var _ = AssetDatabase.ListForTests(listing);

            var styleSheets = AssetDatabase.FindAssets("t:StyleSheet", new[] { "Assets/UI" });
            Assert.Equal(2, styleSheets.Length);

            var themeSheets = AssetDatabase.FindAssets("t:ThemeStyleSheet", new[] { "Assets/UI" });
            Assert.Single(themeSheets);

            var uxmls = AssetDatabase.FindAssets("t:VisualTreeAsset", new[] { "Assets/UI" });
            Assert.Single(uxmls);

            var wildcard = AssetDatabase.FindAssets("*Theme* t:StyleSheet", new[] { "Assets/UI" });
            Assert.Equal(2, wildcard.Length);

            var singleChar = AssetDatabase.FindAssets("Dark?????.tss", new[] { "Assets/UI" });
            Assert.Single(singleChar);
        }

        static List<GuiStreamCommand> RecordExplicitRectCollection(
            int scopeId,
            bool drawOuterBackground,
            GameObject[] items,
            bool spaceBetweenItems = false)
        {
            EditorGuiStream.SetCurrentWindowSize(340f, 600f);
            return EditorGuiStream.Record(scopeId, null, () =>
            {
                var listRect = EditorGUILayout.BeginVertical();
                if (drawOuterBackground)
                    EditorGUI.DrawRect(listRect, new Color(0.14f, 0.14f, 0.14f, 1f));

                for (int i = 0; i < items.Length; i++)
                {
                    if (spaceBetweenItems && i > 0)
                        EditorGUILayout.Space(2f);

                    var itemRect = EditorGUILayout.BeginVertical();
                    var rowBg = (i & 1) == 0
                        ? new Color(0.18f, 0.18f, 0.18f, 1f)
                        : new Color(0.20f, 0.20f, 0.20f, 1f);
                    EditorGUI.DrawRect(itemRect, rowBg);

                    // Left drag handle (explicit rect at x+4).
                    var handleRect = new Rect(itemRect.x + 4f, itemRect.y + 2f, 18f, 18f);
                    GUI.Label(handleRect, "≡");

                    // Nested item-value container containing only an explicit-rect object field.
                    EditorGUILayout.BeginVertical();
                    var reserved = GUILayoutUtility.GetRect(240f, 22f, GUILayout.ExpandWidth(true));
                    var fieldRect = new Rect(itemRect.x + 30f, reserved.y + 2f, MathF.Max(120f, itemRect.width - 64f), 18f);
                    using (EditorGuiStream.ExplicitRectScope())
                    {
                        EditorGUI.ObjectField(fieldRect, GUIContent.none, items[i], typeof(GameObject), true);
                    }
                    EditorGUILayout.EndVertical();

                    // Right remove button (explicit rect near xMax).
                    var removeRect = new Rect(itemRect.xMax - 24f, itemRect.y + 2f, 20f, 18f);
                    GUI.Button(removeRect, "X");

                    EditorGUILayout.EndVertical();
                }

                EditorGUILayout.EndVertical();
            }, out _);
        }

        [Fact]
        public void PopulatedExplicitRectCollectionPromotesIntoUnifiedTransparentCanvasAndAlignsRows()
        {
            var go0 = new GameObject("InstallerA");
            var go1 = new GameObject("InstallerB");
            try
            {
                // Case 1: Outer background + nested explicit-rect-only item rows (zero flow leaves).
                var cmds = RecordExplicitRectCollection(12360, drawOuterBackground: true, new[] { go0, go1 });

                var canvases = cmds.FindAll(c => c.Kind == "canvas_begin");
                Assert.Single(canvases);
                Assert.True(canvases[0].Rect.HasValue);
                Assert.True(canvases[0].Color.HasValue && canvases[0].Color.Value.a == 0f);
                // Two ~22px rows must stay compact (~44px), with no ~48-50px extra empty dark strip.
                Assert.InRange(canvases[0].Rect.Value.height, 40f, 64f);
                Assert.DoesNotContain(cmds, c => c.Kind == "vertical_begin" || c.Kind == "vertical_end");

                var handles = cmds.FindAll(c => c.Kind == "label" && c.Text == "≡");
                var fields = cmds.FindAll(c => c.Kind == "object_field");
                var removes = cmds.FindAll(c => c.Kind == "button" && c.Text == "X");
                Assert.Equal(2, handles.Count);
                Assert.Equal(2, fields.Count);
                Assert.Equal(2, removes.Count);

                for (int i = 0; i < 2; i++)
                {
                    Assert.True(handles[i].Rect.HasValue);
                    Assert.True(fields[i].Rect.HasValue);
                    Assert.True(removes[i].Rect.HasValue);
                    var hr = handles[i].Rect.Value;
                    var fr = fields[i].Rect.Value;
                    var rr = removes[i].Rect.Value;
                    // Drag handle, object field, and remove button share the exact same horizontal row.
                    Assert.True(MathF.Abs(hr.y - fr.y) <= 2f, $"Item {i} handle y={hr.y} vs field y={fr.y}");
                    Assert.True(MathF.Abs(rr.y - fr.y) <= 2f, $"Item {i} remove y={rr.y} vs field y={fr.y}");
                    Assert.True(hr.x < fr.x && fr.x < rr.x, $"Item {i} x order broken: handle={hr.x}, field={fr.x}, remove={rr.x}");
                    Assert.True(rr.x >= 280f, $"Item {i} remove button must sit on the right edge, got x={rr.x}");
                }
                Assert.True(fields[1].Rect.Value.y >= fields[0].Rect.Value.y + 18f);
                // First item starts near the top of the unified canvas (behind the outer background rect_fill, not pushed down by ~48px).
                Assert.InRange(fields[0].Rect.Value.y, 0f, 8f);

                // Control A: drawOuterBackground = false keeps outer vertical flow and promotes each item row cleanly
                // (adjacent promoted rows coalesce into one tight transparent canvas inside the outer vertical).
                var noBgCmds = RecordExplicitRectCollection(12361, drawOuterBackground: false, new[] { go0, go1 });
                Assert.Single(noBgCmds.FindAll(c => c.Kind == "vertical_begin"));
                var coalescedCanvases = noBgCmds.FindAll(c => c.Kind == "canvas_begin");
                Assert.Single(coalescedCanvases);
                Assert.True(coalescedCanvases[0].Rect.HasValue);
                Assert.True(coalescedCanvases[0].Color.HasValue && coalescedCanvases[0].Color.Value.a == 0f);
                Assert.InRange(coalescedCanvases[0].Rect.Value.height, 40f, 64f);
                var noBgHandles = noBgCmds.FindAll(c => c.Kind == "label" && c.Text == "≡");
                var noBgFields = noBgCmds.FindAll(c => c.Kind == "object_field");
                var noBgRemoves = noBgCmds.FindAll(c => c.Kind == "button" && c.Text == "X");
                Assert.Equal(2, noBgHandles.Count);
                Assert.Equal(2, noBgFields.Count);
                Assert.Equal(2, noBgRemoves.Count);
                for (int i = 0; i < 2; i++)
                {
                    var hr = noBgHandles[i].Rect.Value;
                    var fr = noBgFields[i].Rect.Value;
                    var rr = noBgRemoves[i].Rect.Value;
                    Assert.True(MathF.Abs(hr.y - fr.y) <= 2f);
                    Assert.True(MathF.Abs(rr.y - fr.y) <= 2f);
                    Assert.True(hr.x < fr.x && fr.x < rr.x);
                }
                Assert.True(noBgFields[1].Rect.Value.y >= noBgFields[0].Rect.Value.y + 18f);

                // Control B: drawOuterBackground = false with a flow space between rows promotes each item row into its own transparent canvas.
                var spacedCmds = RecordExplicitRectCollection(12365, drawOuterBackground: false, new[] { go0, go1 }, spaceBetweenItems: true);
                Assert.Single(spacedCmds.FindAll(c => c.Kind == "vertical_begin"));
                var rowCanvases = spacedCmds.FindAll(c => c.Kind == "canvas_begin");
                Assert.Equal(2, rowCanvases.Count);
                foreach (var rc in rowCanvases)
                {
                    Assert.True(rc.Rect.HasValue);
                    Assert.True(rc.Color.HasValue && rc.Color.Value.a == 0f);
                    Assert.InRange(rc.Rect.Value.height, 18f, 32f);
                }
            }
            finally
            {
                Object.DestroyImmediate(go0);
                Object.DestroyImmediate(go1);
            }
        }

        [Fact]
        public void StandalonePositionedContainerAndDisallowedNestedContainersAreNotPromoted()
        {
            EditorGuiStream.SetCurrentWindowSize(340f, 600f);

            // Negative control 1: standalone positioned BeginVertical { DrawRect(...); } stays unpromoted (Color == null).
            var standaloneCmds = EditorGuiStream.Record(12362, null, () =>
            {
                var boxRect = EditorGUILayout.BeginVertical();
                var r = GUILayoutUtility.GetRect(120f, 40f, GUILayout.Width(120f), GUILayout.Height(40f));
                EditorGUI.DrawRect(r, new Color(0.2f, 0.3f, 0.4f, 1f));
                // Also an empty nested container with zero drawables must not trigger promotion.
                EditorGUILayout.BeginVertical();
                EditorGUILayout.EndVertical();
                EditorGUILayout.EndVertical();
                _ = boxRect;
            }, out _);

            Assert.Contains(standaloneCmds, c => c.Kind == "vertical_begin");
            var standaloneCanvases = standaloneCmds.FindAll(c => c.Kind == "canvas_begin");
            Assert.Single(standaloneCanvases);
            Assert.Null(standaloneCanvases[0].Color);

            // Negative control 2: container with nested scroll_begin is NOT promoted.
            Vector2 scrollPos = Vector2.zero;
            var scrollCmds = EditorGuiStream.Record(12363, null, () =>
            {
                var outer = EditorGUILayout.BeginVertical();
                EditorGUI.DrawRect(outer, new Color(0.15f, 0.15f, 0.15f, 1f));
                scrollPos = EditorGUILayout.BeginScrollView(scrollPos);
                using (EditorGuiStream.ExplicitRectScope())
                {
                    var r = GUILayoutUtility.GetRect(100f, 20f);
                    GUI.Label(r, "Scrolled");
                }
                EditorGUILayout.EndScrollView();
                EditorGUILayout.EndVertical();
            }, out _);

            Assert.Contains(scrollCmds, c => c.Kind == "scroll_begin");
            Assert.Contains(scrollCmds, c => c.Kind == "vertical_begin");
            Assert.DoesNotContain(scrollCmds, c => c.Kind == "canvas_begin" && c.Color.HasValue && c.Color.Value.a == 0f);

            // Negative control 3: container with nested multi-line foldout_begin (FoldoutHeaderGroup) is NOT promoted.
            var multiFoldoutCmds = EditorGuiStream.Record(12364, null, () =>
            {
                var outer = EditorGUILayout.BeginVertical();
                EditorGUI.DrawRect(outer, new Color(0.15f, 0.15f, 0.15f, 1f));
                EditorGUILayout.BeginFoldoutHeaderGroup(true, "MultiLineGroup");
                using (EditorGuiStream.ExplicitRectScope())
                {
                    var r = GUILayoutUtility.GetRect(100f, 20f);
                    GUI.Label(r, "ChildInsideFoldout");
                }
                EditorGUILayout.EndFoldoutHeaderGroup();
                EditorGUILayout.EndVertical();
            }, out _);

            Assert.Contains(multiFoldoutCmds, c => c.Kind == "foldout_begin" && c.Label == "MultiLineGroup");
            Assert.Contains(multiFoldoutCmds, c => c.Kind == "vertical_begin");
            Assert.DoesNotContain(multiFoldoutCmds, c => c.Kind == "canvas_begin" && c.Color.HasValue && c.Color.Value.a == 0f);
        }
    }
}
