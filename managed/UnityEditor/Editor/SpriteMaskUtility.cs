namespace UnityEditorInternal
{
    /// <summary>Editor debug toggle for SpriteMask SceneView overlay (measured on Unity 6000.0.71f1,
    /// <c>tests/projects/terraintoolsstatic</c>).</summary>
    public static partial class SpriteMaskUtility
    {
        internal static bool s_DebugModeEnabled;

        internal static void ClearDomainState() => s_DebugModeEnabled = false;

        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("records the SpriteMask SceneView debug overlay flag (tests/projects/terraintoolsstatic smu.*); Unbound draws no Scene view overlay, no exception and no log as in the Editor")]
        public static void EnableDebugMode(bool enable)
        {
            if (!Unbound.Runtime.Compat.EditorTerrainToolsStaticMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditorInternal.SpriteMaskUtility.EnableDebugMode");
                return;
            }
            s_DebugModeEnabled = enable;
        }
    }
}
