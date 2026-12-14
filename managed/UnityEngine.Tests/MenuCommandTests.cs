using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Unbound.Host;
using Unbound.Mcp;
using Unbound.Runtime;
using UnityEditor;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>
    /// MenuCommand and menu methods that take one, as the Unity 6000.0.71f1 Editor runs them by path
    /// (tests/projects/menucommand): the command and its validator each get a new MenuCommand with
    /// no context and user data 0, a validator answering false keeps the command from running, and
    /// a method with another parameter is not run (a control outside the measured signatures).
    /// </summary>
    [Collection("Frames")]
    public sealed class MenuCommandTests
    {
        const string CommandPath = "Tools/Menu command/With command";
        const string ValidatedPath = "Tools/Menu command/Validated";
        const string OtherPath = "Tools/Menu command/Other parameter";
        const string ContextNrePath = "CONTEXT/Transform/Require context target";
        const string InternalPath = "internal:Menu command/Hidden validator";
        static readonly List<string> s_Calls = new List<string>();
        static bool s_Allow;
        static int s_ContextValidateCalls;
        static int s_InternalValidateCalls;

        static string Describe(MenuCommand c) => c == null ? "<null>" : $"{(c.context == null ? "<null>" : c.context.name)}/{c.userData}";

        [MenuItem(CommandPath)] static void WithCommand(MenuCommand command) => s_Calls.Add("run " + Describe(command));
        [MenuItem(ValidatedPath)] static void Validated(MenuCommand command) => s_Calls.Add("run " + Describe(command));
        [MenuItem(ValidatedPath, true)] static bool ValidateValidated(MenuCommand command) { s_Calls.Add("validate " + Describe(command)); return s_Allow; }
        [MenuItem(OtherPath)] static void OtherParameter(int value) => s_Calls.Add("other " + value);
        [MenuItem(ContextNrePath)] static void ContextAction(MenuCommand command) => s_Calls.Add("context " + Describe(command));
        [MenuItem(ContextNrePath, true)]
        static bool ValidateContextAction(MenuCommand command)
        {
            s_ContextValidateCalls++;
            // Matches standard Unity component context-menu validators that assume non-null context.
            return !string.IsNullOrEmpty(command.context.name);
        }
        [MenuItem(InternalPath)] static void InternalAction() => s_Calls.Add("internal");
        [MenuItem(InternalPath, true)]
        static bool ValidateInternalAction()
        {
            s_InternalValidateCalls++;
            return true;
        }

        [Fact]
        public void TheConstructorsKeepTheContextAndUserData()
        {
            var target = new GameObject("Target");
            try
            {
                Assert.Equal("Target/7", Describe(new MenuCommand(target, 7)));
                Assert.Equal("Target/0", Describe(new MenuCommand(target)));
                Assert.Equal("<null>/0", Describe(new MenuCommand(null)));
                Assert.Equal("Target/2", Describe(new MenuCommand(null, 1) { context = target, userData = 2 }));
            }
            finally { Object.DestroyImmediate(target); }
        }

        [Fact]
        public void CommandsRunByPathGetAnEmptyCommand()
        {
            using var engine = MainThreadCheck.Engine();
            var assemblies = (List<Assembly>)typeof(GameDomain).GetField("s_Assemblies", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var generation = typeof(GameDomain).GetField("s_Generation", BindingFlags.Static | BindingFlags.NonPublic);
            var original = assemblies.ToArray(); int oldGeneration = (int)generation.GetValue(null);
            try
            {
                assemblies.Clear(); assemblies.Add(typeof(MenuCommandTests).Assembly);
                generation.SetValue(null, oldGeneration + 1);
                s_Calls.Clear();
                Assert.True(EditorApplication.ExecuteMenuItem(CommandPath));
                Assert.True(Menu.GetEnabled(CommandPath));
                Assert.Equal(new[] { "run <null>/0" }, s_Calls);

                s_Calls.Clear();
                s_Allow = true;
                Assert.True(EditorApplication.ExecuteMenuItem(ValidatedPath));
                Assert.Equal(new[] { "validate <null>/0", "run <null>/0" }, s_Calls);
                s_Calls.Clear();
                s_Allow = false;
                Assert.False(Menu.GetEnabled(ValidatedPath));
                Assert.False(EditorApplication.ExecuteMenuItem(ValidatedPath));
                Assert.Equal(new[] { "validate <null>/0", "validate <null>/0" }, s_Calls);

                // Control: another parameter type is not a signature the menu runs.
                s_Calls.Clear();
                Assert.False(Menu.GetEnabled(OtherPath));
                Assert.False(EditorApplication.ExecuteMenuItem(OtherPath));
                Assert.Empty(s_Calls);
            }
            finally
            {
                assemblies.Clear(); assemblies.AddRange(original); generation.SetValue(null, oldGeneration);
            }
        }

        [Fact]
        public void MenuListSkipsContextAndInternalValidatorsWhileDirectGetEnabledPreservesContract()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            using var engine = MainThreadCheck.Engine();
            var assemblies = (List<Assembly>)typeof(GameDomain).GetField("s_Assemblies", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var generation = typeof(GameDomain).GetField("s_Generation", BindingFlags.Static | BindingFlags.NonPublic);
            var original = assemblies.ToArray();
            int oldGeneration = (int)generation.GetValue(null);
            var loggedExceptions = new List<string>();
            Application.LogCallback onLog = (condition, _, type) =>
            {
                if (type == LogType.Exception) loggedExceptions.Add(condition);
            };
            Application.logMessageReceived += onLog;
            try
            {
                assemblies.Clear();
                assemblies.Add(typeof(MenuCommandTests).Assembly);
                generation.SetValue(null, oldGeneration + 1);
                Menu.Clear();
                s_Allow = true;
                s_Calls.Clear();
                s_ContextValidateCalls = 0;
                s_InternalValidateCalls = 0;

                // 1. Native Editor GUI OpMenuList (GuiOp.MenuList = 100) must skip CONTEXT/... and
                // internal:... items without invoking their validators or logging NREs, while
                // validating normal top-level menu items.
                const int OpMenuList = 100;
                var reqBytes = new byte[] { (byte)'U', (byte)'B', (byte)'Q', (byte)'1', 1 };
                var guiBytes = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpMenuList, reqBytes);
                Assert.True(guiBytes.Length >= 5 && guiBytes[0] == (byte)'U' && guiBytes[1] == (byte)'B' && guiBytes[2] == (byte)'R' && guiBytes[3] == (byte)'1' && guiBytes[4] == 0);
                Assert.Equal(0, s_ContextValidateCalls);
                Assert.Equal(0, s_InternalValidateCalls);
                Assert.Empty(loggedExceptions);
                Assert.Contains("validate <null>/0", s_Calls);

                // Verify CONTEXT/... and internal:... paths are omitted from the GUI menu list
                // while normal Tools/... items are present.
                var guiText = System.Text.Encoding.UTF8.GetString(guiBytes);
                Assert.Contains(ValidatedPath, guiText);
                Assert.DoesNotContain(ContextNrePath, guiText);
                Assert.DoesNotContain(InternalPath, guiText);

                // 2. MCP HandleMenuList (empty prefix and explicit CONTEXT prefix) must never
                // invoke CONTEXT/... validators with a null MenuCommand.context.
                s_Calls.Clear();
                using (var allDoc = JsonDocument.Parse(EditMcpBridge.Execute(System.Text.Encoding.UTF8.GetBytes("{\"tool\":\"menu_list\",\"arguments\":{\"includeDisabled\":true}}"))))
                {
                    Assert.True(allDoc.RootElement.GetProperty("ok").GetBoolean());
                    var items = allDoc.RootElement.GetProperty("result").GetProperty("items").EnumerateArray().ToList();
                    var validated = items.First(i => i.GetProperty("path").GetString() == ValidatedPath);
                    Assert.True(validated.GetProperty("enabled").GetBoolean());
                    var ctxItem = items.First(i => i.GetProperty("path").GetString() == ContextNrePath);
                    Assert.False(ctxItem.GetProperty("enabled").GetBoolean());
                }
                using (var ctxDoc = JsonDocument.Parse(EditMcpBridge.Execute(System.Text.Encoding.UTF8.GetBytes("{\"tool\":\"menu_list\",\"arguments\":{\"prefix\":\"CONTEXT\",\"includeDisabled\":false}}"))))
                {
                    Assert.True(ctxDoc.RootElement.GetProperty("ok").GetBoolean());
                    Assert.Empty(ctxDoc.RootElement.GetProperty("result").GetProperty("items").EnumerateArray());
                }
                Assert.Equal(0, s_ContextValidateCalls);
                Assert.Equal(0, s_InternalValidateCalls);
                Assert.Empty(loggedExceptions);
                Assert.Contains("validate <null>/0", s_Calls);

                // 3. Path helpers handle leading slashes and case insensitivity.
                Assert.True(Menu.IsContextMenuPath("CONTEXT/Transform/Reset"));
                Assert.True(Menu.IsContextMenuPath("/context/RuleOverrideTile/Populate"));
                Assert.False(Menu.IsContextMenuPath("Tools/CONTEXT/Item"));
                Assert.True(Menu.IsInternalMenuPath("internal:Foo/Bar"));
                Assert.True(Menu.IsInternalMenuPath("/internal/Foo"));
                Assert.False(Menu.IsInternalMenuPath("Tools/Internal/Item"));

                // 4. Control (Unity 6000.0.71f1 contract, tests/projects/menucommand): explicit
                // Menu.GetEnabled("CONTEXT/...") still invokes the validator with an empty MenuCommand,
                // logs the NRE, and returns false.
                Assert.False(Menu.GetEnabled(ContextNrePath));
                Assert.Equal(1, s_ContextValidateCalls);
                Assert.Single(loggedExceptions);
            }
            finally
            {
                Application.logMessageReceived -= onLog;
                assemblies.Clear();
                assemblies.AddRange(original);
                generation.SetValue(null, oldGeneration);
                Menu.Clear();
            }
        }
    }
}
