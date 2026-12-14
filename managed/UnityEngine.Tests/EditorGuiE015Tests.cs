#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using Unbound.Host;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public class EditorGuiE015Tests : IDisposable
    {
        const uint MagicOpReq = 0x31514255;       // "UBQ1"
        const uint MagicOpResp = 0x31524255;      // "UBR1"
        const uint MagicMenuList = 0x314D4255;    // "UBM1"
        const uint MagicCameraPatch = 0x31434255; // "UBC1"

        const int OpEditorCameraSet = 32;
        const int OpMenuList = 100;

        static int s_ExecutedCount;

        [MenuItem("E015Test/Build Tool %#k", false, 10)]
        static void MenuBuildTool() => s_ExecutedCount++;

        [MenuItem("E015Test/Quick Ping _g", false, 20)]
        static void MenuQuickPing() => s_ExecutedCount++;

        [MenuItem("E015Test/Arrow Left %LEFT", false, 30)]
        static void MenuArrowLeft() => s_ExecutedCount++;

        [MenuItem("E015Test/Func Five &F5", false, 40)]
        static void MenuFuncFive() => s_ExecutedCount++;

        [MenuItem("E015Test/Shift Space #SPACE", false, 50)]
        static void MenuShiftSpace() => s_ExecutedCount++;

        [MenuItem("E015Test/No Shortcut", false, 60)]
        static void MenuNoShortcut() => s_ExecutedCount++;

        readonly IDisposable m_Release = TestRelease.Pin(TestRelease.Measured);
        readonly bool m_PrevPlaying = EditorSession.IsPlaying;
        readonly bool m_PrevPaused = EditorApplication.isPaused;
        readonly bool m_PrevErrorPause = EditModeView.ConsoleErrorPause;
        readonly Vector3 m_PrevGridOffset = EditModeView.GridOffset;

        public EditorGuiE015Tests()
        {
            EditorSession.IsPlaying = false;
            EditorApplication.isPaused = false;
            EditModeView.ConsoleErrorPause = false;
            EditModeView.GridOffset = Vector3.zero;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }

        public void Dispose()
        {
            EditModeView.ConsoleErrorPause = m_PrevErrorPause;
            EditModeView.GridOffset = m_PrevGridOffset;
            EditorApplication.isPaused = m_PrevPaused;
            EditorSession.IsPlaying = m_PrevPlaying;
            Selection.objects = Array.Empty<Object>();
            EditModeView.DisposeBackingSceneView();
            m_Release.Dispose();
        }

        static byte[] BuildReq(Action<BinaryWriter> writeBody)
        {
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicOpReq);
                writeBody(w);
            }
            return ms.ToArray();
        }

        static string ReadUtf8(BinaryReader r)
        {
            int len = r.ReadInt32();
            return len <= 0 ? string.Empty : Encoding.UTF8.GetString(r.ReadBytes(len));
        }

        sealed record DecodedMenuItem(
            string Path,
            string DisplayLabel,
            int Priority,
            bool Enabled,
            bool Checked,
            bool IsBuiltin,
            byte Modifiers,
            ushort KeyCode);

        static List<DecodedMenuItem> DecodeMenuList(byte[] bytes)
        {
            using var ms = new MemoryStream(bytes);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            Assert.Equal(MagicOpResp, r.ReadUInt32());
            Assert.Equal((byte)0, r.ReadByte());
            Assert.Equal(MagicMenuList, r.ReadUInt32());
            int count = r.ReadInt32();
            var list = new List<DecodedMenuItem>(count);
            for (int i = 0; i < count; i++)
            {
                string path = ReadUtf8(r);
                string label = ReadUtf8(r);
                int prio = r.ReadInt32();
                byte flags = r.ReadByte();
                byte mods = r.ReadByte();
                ushort key = r.ReadUInt16();
                list.Add(new DecodedMenuItem(
                    path,
                    label,
                    prio,
                    (flags & 0x01) != 0,
                    (flags & 0x02) != 0,
                    (flags & 0x04) != 0,
                    mods,
                    key));
            }
            return list;
        }

        [Fact]
        public void MenuShortcutParserCoversAllUnityModifiersAndNamedKeys()
        {
            Assert.True(Menu.TryParseMenuShortcut("%#k", out byte m1, out ushort k1));
            Assert.Equal((byte)(Menu.ShortcutModCommand | Menu.ShortcutModShift), m1);
            Assert.Equal((ushort)11, k1); // K

            Assert.True(Menu.TryParseMenuShortcut("_g", out byte m2, out ushort k2));
            Assert.Equal((byte)0, m2);
            Assert.Equal((ushort)7, k2); // G

            Assert.True(Menu.TryParseMenuShortcut("&F12", out byte m3, out ushort k3));
            Assert.Equal(Menu.ShortcutModAlt, m3);
            Assert.Equal((ushort)52, k3); // F12

            var namedCases = new (string Token, ushort Expected)[]
            {
                ("_LEFT", 60),
                ("_RIGHT", 61),
                ("_UP", 62),
                ("_DOWN", 63),
                ("_HOME", 64),
                ("_END", 65),
                ("_PGUP", 66),
                ("_PGDN", 67),
                ("_INS", 68),
                ("_DEL", 69),
                ("_TAB", 70),
                ("_SPACE", 71),
                ("_F1", 41),
                ("_F9", 49),
            };
            foreach (var (token, expected) in namedCases)
            {
                Assert.True(Menu.TryParseMenuShortcut(token, out byte mods, out ushort code), token);
                Assert.Equal((byte)0, mods);
                Assert.Equal(expected, code);
            }

            Assert.False(Menu.TryParseMenuShortcut("", out _, out _));
            Assert.False(Menu.TryParseMenuShortcut("invalid", out _, out _));
            Assert.False(Menu.TryParseMenuShortcut("%#", out _, out _));
        }

        [Fact]
        public void OpMenuListEmitsCleanDisplayLabelsAndTypedBinaryShortcutChords()
        {
            using var engine = MainThreadCheck.Engine();
            var assemblies = (List<Assembly>)typeof(GameDomain)
                .GetField("s_Assemblies", BindingFlags.Static | BindingFlags.NonPublic)!
                .GetValue(null)!;
            var generation = typeof(GameDomain).GetField("s_Generation", BindingFlags.Static | BindingFlags.NonPublic)!;
            var original = assemblies.ToArray();
            int oldGeneration = (int)generation.GetValue(null)!;

            try
            {
                assemblies.Clear();
                assemblies.Add(typeof(EditorGuiE015Tests).Assembly);
                generation.SetValue(null, oldGeneration + 1);
                Menu.Clear();
                s_ExecutedCount = 0;

                var reqBytes = BuildReq(w => w.Write((byte)1));
                var respBytes = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpMenuList, reqBytes);
                var items = DecodeMenuList(respBytes);

                var buildTool = items.Find(i => i.Path == "E015Test/Build Tool");
                Assert.NotNull(buildTool);
                Assert.Equal("Build Tool", buildTool!.DisplayLabel);
                Assert.False(buildTool.IsBuiltin);
                Assert.Equal((byte)(Menu.ShortcutModCommand | Menu.ShortcutModShift), buildTool.Modifiers);
                Assert.Equal((ushort)11, buildTool.KeyCode);

                var quickPing = items.Find(i => i.Path == "E015Test/Quick Ping");
                Assert.NotNull(quickPing);
                Assert.Equal("Quick Ping", quickPing!.DisplayLabel);
                Assert.Equal((byte)0, quickPing.Modifiers);
                Assert.Equal((ushort)7, quickPing.KeyCode);

                var arrowLeft = items.Find(i => i.Path == "E015Test/Arrow Left");
                Assert.NotNull(arrowLeft);
                Assert.Equal("Arrow Left", arrowLeft!.DisplayLabel);
                Assert.Equal(Menu.ShortcutModCommand, arrowLeft.Modifiers);
                Assert.Equal((ushort)60, arrowLeft.KeyCode);

                var funcFive = items.Find(i => i.Path == "E015Test/Func Five");
                Assert.NotNull(funcFive);
                Assert.Equal("Func Five", funcFive!.DisplayLabel);
                Assert.Equal(Menu.ShortcutModAlt, funcFive.Modifiers);
                Assert.Equal((ushort)45, funcFive.KeyCode);

                var shiftSpace = items.Find(i => i.Path == "E015Test/Shift Space");
                Assert.NotNull(shiftSpace);
                Assert.Equal("Shift Space", shiftSpace!.DisplayLabel);
                Assert.Equal(Menu.ShortcutModShift, shiftSpace.Modifiers);
                Assert.Equal((ushort)71, shiftSpace.KeyCode);

                var noShortcut = items.Find(i => i.Path == "E015Test/No Shortcut");
                Assert.NotNull(noShortcut);
                Assert.Equal("No Shortcut", noShortcut!.DisplayLabel);
                Assert.Equal((byte)0, noShortcut.Modifiers);
                Assert.Equal((ushort)0, noShortcut.KeyCode);

                // Executing clean normalized path works
                Assert.True(EditorApplication.ExecuteMenuItem("E015Test/Build Tool"));
                Assert.Equal(1, s_ExecutedCount);
            }
            finally
            {
                assemblies.Clear();
                assemblies.AddRange(original);
                generation.SetValue(null, oldGeneration + 2);
                Menu.Clear();
            }
        }

        [Fact]
        public void ErrorPausePausesPlayModeOnLogErrorAndLogExceptionOnlyWhenEnabled()
        {
            using var engine = MainThreadCheck.Engine();

            // Enable Error Pause via typed binary UBC1 bit 45
            var enableReq = BuildReq(w =>
            {
                w.Write(MagicCameraPatch);
                w.Write(1UL << 45);
                w.Write((byte)1);
            });
            var resp = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpEditorCameraSet, enableReq);
            Assert.Equal((byte)0, resp[4]);
            Assert.True(EditModeView.ConsoleErrorPause);

            // In Edit Mode, LogError must NOT pause
            EditorSession.IsPlaying = false;
            EditorApplication.isPaused = false;
            Debug.LogError("Edit mode error should not pause");
            Assert.False(EditorApplication.isPaused);

            // In Play Mode, Log and LogWarning must NOT pause
            EditorSession.IsPlaying = true;
            EditorApplication.isPaused = false;
            Debug.Log("Regular info log");
            Debug.LogWarning("Regular warning log");
            Assert.False(EditorApplication.isPaused);

            // Debug.LogError MUST pause Play Mode immediately
            Debug.LogError("Play mode error triggers Error Pause");
            Assert.True(EditorApplication.isPaused);

            // Unpause and verify Debug.LogException also pauses Play Mode
            EditorApplication.isPaused = false;
            Debug.LogException(new InvalidOperationException("Boom in Play Mode"));
            Assert.True(EditorApplication.isPaused);

            // Unpause, disable Error Pause via binary UBC1 bit 45, verify LogError no longer pauses
            EditorApplication.isPaused = false;
            var disableReq = BuildReq(w =>
            {
                w.Write(MagicCameraPatch);
                w.Write(1UL << 45);
                w.Write((byte)0);
            });
            EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpEditorCameraSet, disableReq);
            Assert.False(EditModeView.ConsoleErrorPause);

            Debug.LogError("Error with Error Pause OFF must not pause");
            Assert.False(EditorApplication.isPaused);
        }

        [Fact]
        public void PushGridToSelectedAndResetGridRoundTripOverBinaryCameraPatch()
        {
            using var engine = MainThreadCheck.Engine();
            var target = new GameObject("GridTarget");
            target.transform.position = new Vector3(3.5f, 2.0f, -4.25f);
            Selection.activeGameObject = target;

            // Bit 44: push_grid_to_selected
            var pushReq = BuildReq(w =>
            {
                w.Write(MagicCameraPatch);
                w.Write(1UL << 44);
                w.Write((byte)1);
            });
            EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpEditorCameraSet, pushReq);
            Assert.Equal(new Vector3(3.5f, 2.0f, -4.25f), EditModeView.GridOffset);

            // Bit 43: explicit grid_offset reset to zero
            var resetReq = BuildReq(w =>
            {
                w.Write(MagicCameraPatch);
                w.Write(1UL << 43);
                w.Write(0f);
                w.Write(0f);
                w.Write(0f);
            });
            EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpEditorCameraSet, resetReq);
            Assert.Equal(Vector3.zero, EditModeView.GridOffset);

            Object.DestroyImmediate(target);
        }
    }
}
