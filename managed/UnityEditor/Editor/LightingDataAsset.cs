using System.Collections.Generic;
using Unbound.Runtime;

namespace UnityEditor
{
    /// <summary>A scene's baked lighting data as Lightmapping.lightingDataAsset names it: one
    /// object per asset, named as its file (the built-in one "LightingData", measured: Unity
    /// 6000.0.71f1 Editor, tests/projects/tiersettings). Its contents are read by the renderer
    /// (RenderSettings.ReadLightingData), not through this object.</summary>
    [ClassId(1120)]
    [UnityEngine.ExcludeFromPreset]
    public sealed partial class LightingDataAsset : UnityEngine.Object
    {
        /// <summary>The name of the built-in Lighting Data asset.</summary>
        const string BuiltinName = "LightingData";
        /// <summary>The GUID of the built-in extra resources, where the built-in one is.</summary>
        const string BuiltinExtraGuid = "0000000000000000f000000000000000";
        /// <summary>The serialized reference for the built-in Lighting Data asset (matches
        /// defaults.unity and tests/projects/graphicscore lm.init.b).</summary>
        internal static readonly ObjectRef BuiltinDefault = new ObjectRef(20201, BuiltinExtraGuid, 0);

        static readonly Dictionary<(string Guid, long FileId), LightingDataAsset> s_Assets = new Dictionary<(string, long), LightingDataAsset>();

        LightingDataAsset(string name, string projectGuid, ObjectRef reference)
        {
            IsPersistentAsset = true;
            m_Name = name;
            ProjectGuid = projectGuid;
            Reference = reference;
        }

        /// <summary>The GUID of the project asset this object is the main object of (the path
        /// AssetDatabase.GetAssetPath answers); null for the built-in one.</summary>
        internal string ProjectGuid { get; }

        /// <summary>The serialized reference identifying this lighting data asset.</summary>
        internal ObjectRef Reference { get; }

        /// <summary>The object of a scene's m_LightingDataAsset reference; null for none.</summary>
        internal static LightingDataAsset Of(ObjectRef reference)
        {
            if (reference.IsNull || string.IsNullOrEmpty(reference.Guid)) return null;
            var key = (reference.Guid, reference.FileId);
            if (s_Assets.TryGetValue(key, out var asset) && asset != null) return asset;
            string path = reference.Guid == BuiltinExtraGuid ? null : AssetDatabase.GUIDToAssetPath(reference.Guid);
            // An asset the project does not have is a missing reference.
            if (path != null && path.Length == 0) return null;
            string name = path == null ? BuiltinName : System.IO.Path.GetFileNameWithoutExtension(path);
            using (ObjectRegistry.AsAssets())
                asset = new LightingDataAsset(name, path == null ? null : reference.Guid, reference);
            s_Assets[key] = asset;
            return asset;
        }
    }
}
