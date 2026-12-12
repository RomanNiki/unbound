using System.Runtime.CompilerServices;

namespace Unbound.Host
{
    /// <summary>Ensures Editor and MCP hooks are registered before any desktop host entry point runs.</summary>
    internal static class HostBootstrap
    {
#pragma warning disable CA2255
        [ModuleInitializer]
#pragma warning restore CA2255
        internal static void Init()
        {
            UnityEditor.EditorBootstrap.EnsureRegistered();
            Unbound.Mcp.McpBootstrap.EnsureRegistered();
        }
    }
}
