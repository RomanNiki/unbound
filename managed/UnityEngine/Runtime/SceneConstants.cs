namespace Unbound.Runtime
{
    /// <summary>
    /// Shared runtime constants and lightweight data types that do not belong to <c>UnityEditor</c>.
    /// </summary>
    internal static class SceneConstants
    {
        /// <summary>Default scene culling mask (matches <c>UnityEditor.SceneManagement.SceneCullingMasks.DefaultSceneCullingMask</c>).</summary>
        internal const ulong DefaultSceneCullingMask = 16140901064495857664UL;
        /// <summary>Game view scene culling mask bit (matches <c>SceneCullingMasks.GameViewObjects</c>).</summary>
        internal const ulong GameViewObjects = 9223372036854775808UL;
        /// <summary>Main stage Scene view mask (matches <c>SceneCullingMasks.MainStageSceneViewObjects</c>).</summary>
        internal const ulong MainStageSceneViewObjects = 6917529027641081856UL;

        /// <summary>Built-in default LightingDataAsset reference (matches <c>UnityEditor.LightingDataAsset.BuiltinDefault</c>).</summary>
        internal static readonly ObjectRef BuiltinLightingDataDefault = new ObjectRef(20201, "0000000000000000f000000000000000", 0);

        /// <summary>DefaultAsset fileID in Unity's asset database.</summary>
        internal const long DefaultAssetFileId = 102900000L;

        /// <summary>PackageManifest fileID in Unity's asset database.</summary>
        internal const long PackageManifestFileId = 8385607101436470782L;
    }

    /// <summary>Deferred Editor material-validation state stored on <see cref="UnityEngine.Material"/>.</summary>
    internal enum PendingValidation : byte
    {
        None = 0,
        Loaded = 1,
        Imported = 2,
    }
}
