using System;
using System.Collections.Generic;
using System.Globalization;
using Unbound.Runtime;
using UnityEditor;

namespace UnityEditor
{
    /// <summary>
    /// What a texture's import gives its sprites as the Editor imports them (matches the Unity
    /// 6000.0.71f1 Editor, tests/projects/spritemeta): a Single sprite without a sprite ID gets the
    /// Editor's (<see cref="SingleSpriteId"/>), and its .meta is then written with it, without NPOT
    /// scaling (sprites are never scaled), in the release's layout; a sprite whose .meta has an ID
    /// is left as it is, NPOT scaling read as none. Measured at a project's open, for the textures
    /// its import found new or changed; an import later in the session (ImportAsset,
    /// SaveAndReimport) and Multiple sprites without IDs are not measured and keep their .meta.
    /// Other releases keep the previous model (<see cref="Compat.SpriteFirstImportMeasured"/>).
    /// </summary>
    internal static class SpriteImports
    {
        /// <summary>Unity's class name of a sprite, whose file id hash names its ID.</summary>
        const string SpriteClass = "Sprite";

        /// <summary>The sprite ID the Editor gives a sprite whose file id is <paramref name="fileId"/>:
        /// a GUID of the id's low and high words and 0x80, in Unity's GUID text.</summary>
        internal static string SpriteId(long fileId) => GUID.CreateGUIDFromSInt64(fileId).ToString();

        /// <summary>The ID of a texture's single sprite: that of a sprite of no name, whatever the
        /// texture (tests/projects/spritemeta sprites.EmptyId, sprites.Bare).</summary>
        internal static string SingleSpriteId =>
            SpriteId((long)ScriptedImports.XxHash64(System.Text.Encoding.UTF8.GetBytes("Type:" + SpriteClass + "->0")));

        /// <summary>Minimum texture count before batching `.meta` pre-filtering through a single native call.</summary>
        const int BatchFilterThreshold = 16;

        /// <summary>The project's import at the session's start found <paramref name="imported"/>:
        /// each Single sprite among them without a sprite ID gets it, and its .meta is written.</summary>
        internal static void Imported(IEnumerable<string> imported)
        {
            if (!Compat.SpriteFirstImportMeasured || UnityEngine.ProjectInfo.ReadOnly) return;
            IEnumerable<string> paths = imported;
            if (Native.IsReady)
            {
                var textures = new List<string>();
                foreach (var path in imported)
                {
                    if (AssetDatabase.Kind(path) == "texture" && !AssetDatabase.IsImmutablePackagePath(path)
                        && !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path)))
                        textures.Add(path);
                }
                if (textures.Count == 0) return;
                paths = textures.Count >= BatchFilterThreshold ? FilterCandidatesNative(textures) : textures;
            }
            Imported(paths, AssetDatabase.Kind, AssetDatabase.AssetPathToGUID, guid => Native.LoadDocuments("meta:" + guid),
                path => AssetImporter.GetAtPath(path) as TextureImporter, importer => ImporterMeta.Write(importer));
        }

        static List<string> FilterCandidatesNative(List<string> textures)
        {
            try
            {
                var reply = Native.Call("textures-needing-sprite-id",
                    System.Text.Json.JsonSerializer.Serialize(new { paths = textures }));
                using var doc = System.Text.Json.JsonDocument.Parse(reply);
                var result = new List<string>();
                foreach (var item in doc.RootElement.GetProperty("paths").EnumerateArray())
                    if (item.GetString() is { } p) result.Add(p);
                return result;
            }
            catch (Exception)
            {
                return textures;
            }
        }

        /// <summary><see cref="Imported(IEnumerable{string})"/> with the database's kind and GUID of a
        /// path, a .meta's documents by GUID, the session's importer of a path and the .meta write
        /// given (tests).</summary>
        internal static void Imported(IEnumerable<string> imported, Func<string, string> kindOf, Func<string, string> guidOf,
            Func<string, List<YDocument>> metaOf, Func<string, TextureImporter> importerAt, Func<AssetImporter, bool> write)
        {
            if (!Compat.SpriteFirstImportMeasured || UnityEngine.ProjectInfo.ReadOnly) return;
            foreach (var path in imported)
            {
                // Chosen by the database's listing and the .meta alone: no asset is loaded (a
                // first open lists every asset, whose loads would run scripts' callbacks;
                // tests/projects/assetloaded), and only a texture's .meta is read.
                if (kindOf(path) != "texture" || AssetDatabase.IsImmutablePackagePath(path)) continue;
                var guid = guidOf(path);
                if (string.IsNullOrEmpty(guid)) continue;
                List<YDocument> meta;
                try { meta = metaOf(guid); }
                catch (InvalidOperationException e)
                {
                    UnityEngine.Debug.LogWarning($"Unbound: the .meta of {path} cannot be read, so it is not given a sprite ID: {e.Message}");
                    continue;
                }
                if (meta == null || meta.Count == 0 || meta[0].TypeName != "TextureImporter" || !NeedsSpriteId(meta[0].Body)) continue;
                // The importer as the session holds it: a script may have changed it since.
                if (importerAt(path) is not TextureImporter importer || importer.m_Settings == null || !NeedsSpriteId(importer.m_Settings)) continue;
                MetaSettings.Set(importer.m_Settings, "spriteSheet.spriteID", SingleSpriteId);
                MetaSettings.SetInt(importer.m_Settings, "nPOTScale", (int)TextureImporterNPOTScale.None);
                importer.Changed();
                write(importer);
            }
        }

        /// <summary>Whether a texture importer's settings are a Single sprite's without a sprite ID.</summary>
        internal static bool NeedsSpriteId(YNode settings) =>
            MetaSettings.Int(settings, "textureType") == (int)TextureImporterType.Sprite
            && MetaSettings.Int(settings, "spriteMode") == (int)SpriteImportMode.Single
            && string.IsNullOrEmpty(MetaSettings.Find(settings, "spriteSheet.spriteID")?.AsString());

        /// <summary>The NPOT scaling a texture's settings read as: none for a sprite, whatever its
        /// .meta holds (tests/projects/spritemeta importer.IdNpot).</summary>
        internal static TextureImporterNPOTScale NpotScaleOf(TextureImporterType type, TextureImporterNPOTScale saved) =>
            type == TextureImporterType.Sprite && Compat.SpriteFirstImportMeasured ? TextureImporterNPOTScale.None : saved;
    }
}
