using System;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.U2D;
using UnityEngine;
using UnityEngine.U2D;

namespace Unbound.Runtime
{
    /// <summary>Editor-side SpriteAtlas settings accessors backed by opaque slots on <see cref="SpriteAtlas"/>.</summary>
    internal static class SpriteAtlasEditorData
    {
        internal static SpriteAtlasEditorSettings SettingsOf(this SpriteAtlas atlas)
        {
            if (atlas.m_EditorSettings is not SpriteAtlasEditorSettings s)
                atlas.m_EditorSettings = s = new SpriteAtlasEditorSettings();
            return s;
        }

        internal static bool IncludeInBuildOf(this SpriteAtlas atlas) => atlas.SettingsOf().IncludeInBuild;

        internal static float VariantScaleOf(this SpriteAtlas atlas) => atlas.SettingsOf().VariantScale;

        internal static void WriteIncludeInBuild(this SpriteAtlas atlas, bool value)
        {
            var s = atlas.SettingsOf();
            if (s.IncludeInBuild == value) return;
            s.IncludeInBuild = value;
            EditorUtility.SetDirty(atlas);
        }

        internal static SpriteAtlasPackingSettings PackingSettingsOf(this SpriteAtlas atlas) => atlas.SettingsOf().Packing;

        internal static void WritePackingSettings(this SpriteAtlas atlas, SpriteAtlasPackingSettings src)
        {
            atlas.SettingsOf().Packing = src;
            EditorUtility.SetDirty(atlas);
        }

        internal static SpriteAtlasTextureSettings TextureSettingsOf(this SpriteAtlas atlas) => atlas.SettingsOf().Texture;

        internal static void WriteTextureSettings(this SpriteAtlas atlas, SpriteAtlasTextureSettings src)
        {
            atlas.SettingsOf().Texture = src;
            EditorUtility.SetDirty(atlas);
        }

        internal static TextureImporterPlatformSettings ReadPlatformSettings(this SpriteAtlas atlas, string buildTarget) =>
            atlas.SettingsOf().PlatformSettings(buildTarget);

        internal static void WritePlatformSettings(this SpriteAtlas atlas, TextureImporterPlatformSettings src)
        {
            atlas.SettingsOf().SetPlatformSettings(src);
            EditorUtility.SetDirty(atlas);
        }

        internal static void WriteVariantScale(this SpriteAtlas atlas, float value)
        {
            atlas.SettingsOf().VariantScale = SpriteAtlas.ClampVariantScaleValue(value);
            EditorUtility.SetDirty(atlas);
        }

        internal static bool ClampVariantScale(this SpriteAtlas atlas)
        {
            var s = atlas.SettingsOf();
            float scale = s.VariantScale;
            float clamped = SpriteAtlas.ClampVariantScaleValue(scale);
            if (clamped == scale || float.IsNaN(scale)) return false;
            s.VariantScale = clamped;
            return true;
        }

        internal static void ReadSerializedSettings(SpriteAtlas atlas, YNode data, bool fromImporter)
        {
            var settings = fromImporter ? new SpriteAtlasEditorSettings() : SpriteAtlasEditorSettings.Read(data, prefixed: true);
            atlas.m_EditorSettings = settings;
            atlas.m_ImportedPacking = settings.Packing;
        }

        internal static void ImportSettings(SpriteAtlas atlas, string guid)
        {
            if (!atlas.IsFromImporter) return;
            var settings = ReadImporterSettings(guid, atlas.name) ?? new SpriteAtlasEditorSettings();
            atlas.m_EditorSettings = settings;
            var master = atlas.MasterAtlas;
            if (atlas.isVariant && master != null && !ReferenceEquals(master, atlas) && !master.isVariant)
            {
                var masterImported = master.m_ImportedPacking is SpriteAtlasPackingSettings mp ? mp : SpriteAtlasPackingSettings.Default;
                settings.Packing = SpriteAtlas.s_Reimporting ? master.SettingsOf().Packing : masterImported;
            }
            atlas.m_ImportedPacking = settings.Packing;
        }

        static SpriteAtlasEditorSettings ReadImporterSettings(string guid, string atlasName)
        {
            try
            {
                var docs = Native.LoadDocuments("meta:" + guid);
                return docs.Count > 0 && docs[0].TypeName == "SpriteAtlasImporter"
                    ? SpriteAtlasEditorSettings.Read(docs[0].Body, prefixed: false)
                    : null;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: the import settings of sprite atlas {atlasName} could not be read ({e.Message}); it reports default settings");
                return null;
            }
        }
    }
}
