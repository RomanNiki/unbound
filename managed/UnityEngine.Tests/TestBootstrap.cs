using System.Runtime.CompilerServices;

namespace UnityEngine.Tests
{
    /// <summary>Ensures Editor and MCP hooks are registered before any managed test runs.</summary>
    internal static class TestBootstrap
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
