using System.Runtime.CompilerServices;

namespace Unbound.Mcp
{
    /// <summary>Wires MCP-side lifecycle callbacks into <see cref="Unbound.Editor.EditorSession"/>.</summary>
    internal static class McpBootstrap
    {
        static bool s_Registered;

#pragma warning disable CA2255
        [ModuleInitializer]
#pragma warning restore CA2255
        internal static void EnsureRegistered()
        {
            if (s_Registered) return;
            s_Registered = true;
            Unbound.Editor.EditorSession.OnClosePrefabEditSessions = EditMcpBridge.CloseAllPrefabEditSessions;
            Unbound.Editor.EditorSession.OnClearCustomEditorCache = EditMcpBridge.ClearCustomEditorCache;
        }
    }
}
