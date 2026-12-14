using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;

namespace UnityEditor
{
    public partial class AssetImporter
    {
        /// <summary>Writes the settings into the asset's <c>.meta</c> and imports the asset again
        /// with them (preprocessors run again; the asset loads anew).</summary>
        public void SaveAndReimport()
        {
            CheckImporterState("SaveAndReimport");
            using var write = SessionImports.Write();
            ImporterMeta.Write(this);
            ImporterMeta.Reimport(this);
            // Reimported (and reported so) whether or not its settings changed.
            SessionImports.Imported(assetPath, includeScript: this is MonoImporter && Compat.MonoShaderImportersMeasured);
        }

        public void SetAssetBundleNameAndVariant(string assetBundleName, string assetBundleVariant)
        {
            CheckImporterState("SetAssetBundleNameAndVariant");
            SetBundle(assetBundleName, assetBundleVariant);
        }
    }

    public sealed partial class AssetDatabase
    {
        /// <summary>Writes the importer's changed settings into the asset's <c>.meta</c>; whether
        /// it wrote.</summary>
        public static bool WriteImportSettingsIfDirty(string path)
        {
            var importer = AssetImporter.GetAtPath(path);
            return importer != null && ImporterMeta.Write(importer);
        }
    }
}

namespace Unbound.Runtime
{
    /// <summary>
    /// An importer's settings saved into its asset's <c>.meta</c> as the Editor saves them
    /// (matches the Unity 6000.0.71f1 Editor, tests/projects/projectwrites 08.importer and
    /// 10.preprocessor, tests/projects/assetpostprocessors meta.*, tests/projects/importermeta,
    /// tests/projects/scenesave label-metas): the file's text with each changed setting's value
    /// replaced, the common <c>userData</c> and AssetBundle fields (the bundle names lowercased),
    /// and for a texture, audio or model importer the whole section then in the release's layout
    /// (<see cref="ImporterLayout"/>: the keys measured missing at their defaults), a texture's
    /// platform entries as its importer holds them (<see cref="UnityEditor.TextureImporter"/>,
    /// tests/projects/textureplatforms); a file whose settings did not change is not written.
    /// Saved by SaveAndReimport, WriteImportSettingsIfDirty, and by an
    /// import whose preprocessors changed the settings.
    /// </summary>
    internal static class ImporterMeta
    {
        internal static bool Write(AssetImporter importer, bool forceCustomWrite = false)
        {
            try { return WriteSettings(importer, forceCustomWrite); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Debug.LogError($"Unbound: writing the .meta of {importer.assetPath}: {e.Message}");
                return false;
            }
        }

        static bool WriteSettings(AssetImporter importer, bool forceCustomWrite)
        {
            if (importer?.m_Settings == null || string.IsNullOrEmpty(importer.m_SettingsType)) return false;
            var path = importer.assetPath;
            if (string.IsNullOrEmpty(path) || !AssetDatabase.Editable(path)) return false;
            var meta = AssetDatabase.FileOf(path) + ".meta";
            if (!File.Exists(meta)) return false;
            var text = File.ReadAllText(meta);
            // A texture's or a sound's .meta holding its GUID alone is written with the oldest
            // settings its importer reads there (tests/projects/guidonlymetas save.*), the change
            // patched in; the other importers' saves of such a file are not measured (not written).
            if ((importer.m_SettingsType == "TextureImporter" || importer.m_SettingsType == "AudioImporter")
                && AssetPaths.HoldsGuidAlone(text) && AssetDatabase.LabelMetaSection(path) is { Length: > 0 } added)
                text = AssetPaths.WithImporterSection(text, added);
            var root = UnityYamlText.ParseTopLevel(text);
            var sectionType = importer.m_SettingsType;
            var section = root.Get(sectionType);
            if ((section == null || section.Kind != YKind.Map) && !string.IsNullOrEmpty(importer.m_MetaSectionName))
            {
                sectionType = importer.m_MetaSectionName;
                section = root.Get(sectionType);
            }
            if ((section == null || section.Kind != YKind.Map) && importer is PluginImporter)
            {
                if (!EditorUtility.IsDirty(importer) && !importer.m_SettingsChanged
                    && !importer.m_UserDataChanged && !importer.m_BundleFieldsChanged && !forceCustomWrite)
                    return false;
                sectionType = "PluginImporter";
                section = YText.Map();
                section.Add("externalObjects", YText.Map(flow: true));
                section.Add("serializedVersion", YText.Scalar("3"));
                section.Add("iconMap", YText.Map(flow: true));
                section.Add("executionOrder", YText.Map(flow: true));
                section.Add("defineConstraints", YText.Seq(flow: true));
                section.Add("isPreloaded", YText.Scalar("0"));
                section.Add("isOverridable", YText.Scalar("0"));
                section.Add("isExplicitlyReferenced", YText.Scalar("0"));
                section.Add("validateReferences", YText.Scalar("1"));
                section.Add("platformData", YText.Map(flow: true));
                section.Add("userData", YText.Scalar(""));
                section.Add("assetBundleName", YText.Scalar(""));
                section.Add("assetBundleVariant", YText.Scalar(""));
                root.Set(sectionType, section);
            }
            if (section == null || section.Kind != YKind.Map) return false;
            // (The importer holds the AssetBundle names in lower case already.)
            var common = (importer.userData, importer.assetBundleName, importer.assetBundleVariant);
            if (importer.UsesDirtyFlagForWrite)
            {
                bool wasDirty = EditorUtility.IsDirty(importer) || importer.m_SettingsChanged;
                SetCommonScalars(section, common);
                MatchExternalObjects(section, importer.m_Settings);
                // An importer written for any change writes its own settings whole.
                if (wasDirty || forceCustomWrite || UnityYamlText.WriteTopLevel(root) != text.Replace("\r\n", "\n"))
                    importer.WriteCustomMeta(section);
                var customWritten = UnityYamlText.WriteTopLevel(root);
                bool textChanged = customWritten != text.Replace("\r\n", "\n");
                if (!textChanged && !wasDirty) return false;
                bool bundleChanged = importer.m_BundleFieldsChanged;
                if (textChanged)
                {
                    importer.m_Settings = section.ToNode();
                    importer.m_ImportedSettings = MetaSettings.ToJson(importer.m_Settings);
                    File.WriteAllText(meta, customWritten);
                    UnityEditor.ProjectImports.Wrote(meta);
                    ClearNativeImportSettings(path);
                    AssetDatabaseRuntime.InvalidateInfo(importer.m_Guid, path);
                    TextureImporter.InvalidateSourceCache(importer.m_Guid);
                    AssetDatabase.InvalidateMainTypeAndScriptForGuid(importer.m_Guid);
                }
                importer.ClearModifiedState();
                if (textChanged && bundleChanged && Native.IsReady)
                    AssetDatabase.BundleNameSet(path, importer.assetBundleName, importer.assetBundleVariant, true);
                return textChanged;
            }
            var unwritten = new List<string>();
            bool texture = sectionType == "TextureImporter";
            var layout = texture ? TextureLayout : ImporterLayout.Of(sectionType);
            var written = Rewritten(text, sectionType, importer.WrittenSettings(), importer.SavedSettings(), common, layout, unwritten,
                out var older, out bool laidOut, importer is TextureImporter oldestRead && oldestRead.ReadAsOldestChanged);
            importer.m_ImportedSettings = MetaSettings.ToJson(importer.m_Settings);
            if (older.Count > 0)
                Debug.LogWarning($"Unbound saves the {importer.m_SettingsType} settings of '{path}' in the layout the file has ({string.Join(", ", older)}): "
                    + "the Editor writes them in the release's layout after converting such settings, which is not measured");
            if (unwritten.Count > 0)
                Debug.LogWarning($"Unbound does not write these {importer.m_SettingsType} settings of '{path}' into its .meta yet (their place in it is not measured): {string.Join(", ", unwritten)}");
            bool syncBundle = importer.m_BundleFieldsChanged;
            importer.m_BundleFieldsChanged = false;
            importer.m_UserDataChanged = false;
            if (written == null) return false;
            // The importer then holds the settings as written (its getters and the import read
            // them, a later save compares with them).
            if (laidOut && UnityYamlText.ParseTopLevel(written).Get(sectionType) is { } savedSection)
            {
                importer.m_Settings = savedSection.ToNode();
                importer.m_ImportedSettings = MetaSettings.ToJson(importer.m_Settings);
            }
            File.WriteAllText(meta, written);
            UnityEditor.ProjectImports.Wrote(meta);
            ClearNativeImportSettings(path);
            AssetDatabaseRuntime.InvalidateInfo(importer.m_Guid, path);
            TextureImporter.InvalidateSourceCache(importer.m_Guid);
            AssetDatabase.InvalidateMainTypeAndScriptForGuid(importer.m_Guid);
            if (!unwritten.Contains("userData")) importer.m_LoadedUserData = common.userData ?? "";
            if (!unwritten.Contains("assetBundleName")) importer.m_LoadedAssetBundleName = common.assetBundleName ?? "";
            if (!unwritten.Contains("assetBundleVariant")) importer.m_LoadedAssetBundleVariant = common.assetBundleVariant ?? "";
            importer.SettingsWritten();
            EditorUtility.ClearDirty(importer);
            if (syncBundle && Native.IsReady)
                AssetDatabase.BundleNameSet(path, importer.assetBundleName, importer.assetBundleVariant, true);
            return true;
        }

        internal static void ClearNativeImportSettings(string assetPath)
        {
            Unbound.Editor.EditorSession.InvalidatePlayModeRamCache();
            if (!Compat.ImporterReimportMeasured || !Native.IsReady || string.IsNullOrEmpty(assetPath)) return;
            var guid = AssetDatabase.AssetPathToGUID(assetPath);
            if (string.IsNullOrEmpty(guid)) return;
            Unbound.Editor.EditorSession.InvalidatePlayModeRamCache();
            try
            {
                Native.Call("clear-import-settings", "{\"guid\":" + System.Text.Json.JsonSerializer.Serialize(guid) + "}");
                TextureImporter.InvalidateSourceCache(guid);
            }
            catch (Exception) { }
        }

        /// <summary>The <c>.meta</c> text with the importer's settings patched into its section
        /// (<paramref name="type"/>), or null when nothing is to be written; the settings whose
        /// place is not known go to <paramref name="unwritten"/>. <paramref name="textureTemplate"/>:
        /// the texture section at its defaults with its platforms ("" but for a texture of a
        /// measured release); <paramref name="saved"/>: the settings without what the importer
        /// added itself (<see cref="AssetImporter.SavedSettings"/>).</summary>
        internal static string Rewritten(string text, string type, YNode settings, YNode saved, (string UserData, string Bundle, string Variant) common,
            string textureTemplate, List<string> unwritten) =>
            Rewritten(text, type, settings, saved, common, type == "TextureImporter" ? ImporterLayout.ForTexture(textureTemplate) : null,
                unwritten, out _, out _);

        /// <summary>The same with the importer's <paramref name="layout"/> (null where it is not
        /// measured); in <paramref name="older"/> what kept the file's layout, whether the section
        /// was laid out.</summary>
        internal static string Rewritten(string text, string type, YNode settings, YNode saved, (string UserData, string Bundle, string Variant) common,
            ImporterLayout layout, List<string> unwritten, out List<string> older, out bool laidOut, bool readChanged = false)
        {
            older = new List<string>();
            laidOut = false;
            // What the importer added itself on loading its settings (a texture's platforms) is no
            // change: without one the file is not written (tests/projects/importermeta same.*).
            // A change of what it read as the Editor reads an oldest section (readChanged) is one,
            // even to the file's own value.
            if (saved != null && !ReferenceEquals(saved, settings) && !readChanged)
            {
                var unchanged = new List<string>();
                if (Rewritten(text, type, saved, null, common, layout, unchanged, out older, out _) == null)
                {
                    unwritten.AddRange(unchanged);
                    return null;
                }
                older = new List<string>();
            }
            var root = UnityYamlText.ParseTopLevel(text);
            var section = root.Get(type);
            if (section == null || section.Kind != YKind.Map) return null;
            // An oldest-layout sprite section of a measured shape is converted whole by any write
            // (ImporterMeta.LayOut); the file's own section is what that conversion reads.
            var fileSection = section.Clone();
            bool oldest = type == "TextureImporter" && layout != null && layout.ConvertsOldest(section);
            if (type == "TextureImporter")
            {
                MatchPlatforms(section, settings);
                MatchSpriteSheetSprites(section, settings);
            }
            else if (type == "AudioImporter") MatchAudioPlatformOverrides(section, settings);
            else if (type == "ModelImporter") MatchModelDynamicFields(section, settings);
            MatchExternalObjects(section, settings);
            Patch(section, settings, "", unwritten);
            SetCommonScalars(section, common);
            // A common setting the file lacks is not patched in: said, unless the section is laid
            // out (the layout places it).
            foreach (var (key, value) in CommonScalars(common))
                if (!string.IsNullOrEmpty(value) && section.Get(key) == null) unwritten.Add(key);
            var original = text.Replace("\r\n", "\n");
            var written = UnityYamlText.WriteTopLevel(root);
            // Settings that did not change write nothing (tests/projects/projectwrites 06.crlf
            // unchanged), and neither do settings the file lacks where it is not laid out.
            if (written == original && !(layout != null && (unwritten.Count > 0 || readChanged))) return null;
            if (layout != null)
            {
                // A save writes the importer's settings whole in the release's layout
                // (tests/projects/importermeta, tests/projects/scenesave label-metas); a file of a
                // structure that is not measured keeps its layout (ImporterMeta.LayOut).
                var missing = new List<string>(unwritten);
                older = LayOut(root, type, layout, settings, s => SetCommonScalars(s, common), unwritten,
                    oldest ? new OldestSource(fileSection, saved ?? settings) : null);
                if (older.Count > 0)
                {
                    if (written == original) return null;
                }
                else
                {
                    laidOut = true;
                    if (written == original && !readChanged)
                    {
                        // A missing setting given the value its default reads is no change (unmeasured).
                        var plain = UnityYamlText.ParseTopLevel(text);
                        // (With the file's own common settings: a given one it lacks is a change;
                        // an oldest section read as its importer reads it, with the entries it adds.)
                        var plainSettings = plain.Get(type).ToNode();
                        if (oldest)
                        {
                            foreach (var (path, value) in layout.OldestReadValues(plainSettings)) MetaSettings.Set(plainSettings, path, value);
                            TextureImporter.AddMissingPlatforms(plainSettings, TextureImportPlatforms);
                        }
                        LayOut(plain, type, layout, plainSettings, _ => { }, new List<string>(),
                            oldest ? new OldestSource(plain.Get(type).Clone(), plain.Get(type).ToNode()) : null);
                        if (UnityYamlText.WriteTopLevel(root) == UnityYamlText.WriteTopLevel(plain))
                        {
                            // Still reported: whether the Editor writes the section then is not known.
                            foreach (var key in missing)
                                if (!unwritten.Contains(key)) unwritten.Add(key + " (given the value its default reads)");
                            laidOut = false;
                            return null;
                        }
                    }
                }
            }
            written = UnityYamlText.WriteTopLevel(root);
            return written == original ? null : written;
        }

        /// <summary>The asset imported again with the importer's settings: its loaded objects
        /// dropped, the import given the settings, the preprocessors run again on the next load.</summary>
        internal static void Reimport(AssetImporter importer)
        {
            var path = importer.assetPath;
            var guid = AssetDatabase.AssetPathToGUID(path);
            if (string.IsNullOrEmpty(guid)) return;
            if (importer is UnityEditor.U2D.SpriteAtlasImporter)
            {
                UnityEditor.U2D.SpriteAtlasImporter.ReimportAsset(path, guid);
                AssetDatabase.InvalidateDependencyHash(guid, path);
                AssetPostprocessing.ForgetPreprocessed(path);
                return;
            }
            Unbound.Editor.EditorSession.InvalidatePlayModeRamCache();
            if (Native.IsReady)
            {
                Unbound.Editor.EditorSession.InvalidatePlayModeRamCache();
                try
                {
                    Native.Call("import-settings", "{\"guid\":" + System.Text.Json.JsonSerializer.Serialize(guid) + ",\"importer\":"
                        + System.Text.Json.JsonSerializer.Serialize(importer.m_SettingsType) + ",\"settings\":" + MetaSettings.ToJson(importer.m_Settings) + "}");
                    TextureImporter.InvalidateSourceCache(guid);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound: {path} imports with its .meta's settings: {e.Message}");
                }
            }
            AssetDatabase.InvalidateDependencyHash(guid, path);
            AssetPostprocessing.ForgetPreprocessed(path);
            importer.Reimported();
            if (Compat.ImporterReimportMeasured && importer is TextureImporter texImporter && AssetDatabaseRuntime.IsLoaded(guid))
            {
                // In-place texture reimport only updates imported 2D textures (and their non-atlas
                // sprites). Cubemaps, Texture2DArray, Texture3D, shape changes (e.g. 2D <-> Cube),
                // and atlas-packed sprites fall back to invalidation so the next load imports the
                // new settings instead of keeping stale objects (tests/projects/guidonlymetas
                // save/TexSaved, tests/projects/bakeenvironment).
                if (texImporter.textureShape == TextureImporterShape.Texture2D
                    && AssetDatabaseRuntime.LoadedRefusal(guid) == null
                    && AssetDatabaseRuntime.ReimportInPlace(guid, changed: true))
                    return;
            }
            if (Compat.ImporterReimportMeasured && importer is ModelImporter && AssetDatabaseRuntime.IsLoaded(guid))
            {
                AssetDatabaseRuntime.ReimportModelInPlace(guid);
                return;
            }
            AssetDatabaseRuntime.Invalidate(guid);
        }

        static string[] s_TextureImportPlatforms;
        static bool? s_TextureFilesMeasured;

        /// <summary>For tests: the platforms <see cref="TextureImportPlatforms"/> answers.</summary>
        internal static string[] s_TextureImportPlatformsForTests;

        /// <summary>The platforms a texture imports for besides the default: Standalone, then the
        /// installation's platform modules (matches the Unity 6000.0.71f1 Editor, whose importer adds
        /// their missing entries, tests/projects/textureplatforms load.*, scenesave label-metas
        /// kept.*); null where that is not measured (another release family, no native side).</summary>
        internal static IReadOnlyList<string> TextureImportPlatforms
        {
            get
            {
                if (s_TextureImportPlatformsForTests != null) return s_TextureImportPlatformsForTests;
                if (!Native.IsReady) return null;
                s_TextureFilesMeasured ??= TextureTemplate().Length > 0;
                if (s_TextureFilesMeasured != true) return null;
                if (s_TextureImportPlatforms == null)
                {
                    using var modules = System.Text.Json.JsonDocument.Parse(Native.Call("texture-platforms", "{}"));
                    var names = new List<string> { "Standalone" };
                    foreach (var module in modules.RootElement.EnumerateArray())
                        if (module.GetProperty("name").GetString() is { } name && !names.Contains(name)) names.Add(name);
                    s_TextureImportPlatforms = names.ToArray();
                }
                return s_TextureImportPlatforms;
            }
        }

        /// <summary>The section's platform entries made those of <paramref name="settings"/>, in
        /// their order by <c>buildTarget</c>: an entry the file has keeps its text (the values are
        /// patched in after), one it lacks is added as the settings hold it, one the settings lack
        /// is removed (tests/projects/textureplatforms set.*, clear.*, load.*).</summary>
        static void MatchPlatforms(YText section, YNode settings)
        {
            if (settings?.Get("platformSettings") is not { Kind: YKind.Seq } wanted || section.Get("platformSettings") is not { Kind: YKind.Seq } list) return;
            var remaining = new List<YText>(list.Items);
            var items = new List<YText>(wanted.Items.Length);
            foreach (var entry in wanted.Items)
            {
                var name = entry.Kind == YKind.Map ? entry.Get("buildTarget")?.AsString() : null;
                int at = name == null ? -1 : remaining.FindIndex(item => item.Kind == YKind.Map && item.Get("buildTarget")?.Text == name);
                if (at >= 0)
                {
                    items.Add(remaining[at]);
                    remaining.RemoveAt(at);
                }
                else items.Add(FromNode(entry));
            }
            list.Items.Clear();
            list.Items.AddRange(items);
            list.Flow = items.Count == 0;
        }

        /// <summary>Syncs <c>TextureImporter.spriteSheet.sprites</c> and
        /// <c>spriteSheet.nameFileIdTable</c> from <paramref name="settings"/> into
        /// <paramref name="section"/> only when they differ, keeping untouched sprite entries and
        /// unchanged files verbatim (matches Unity 6000.0.71f1, tests/projects/assetdbtexturerest).</summary>
        static void MatchSpriteSheetSprites(YText section, YNode settings)
        {
            if (settings?.Get("spriteSheet") is not { Kind: YKind.Map } setSheet
                || section.Get("spriteSheet") is not { Kind: YKind.Map } secSheet)
                return;

            if (setSheet.Get("sprites") is { Kind: YKind.Seq } wantedSprites)
            {
                var existingSprites = secSheet.Get("sprites");
                bool unchanged = (existingSprites != null && SameNode(existingSprites, wantedSprites))
                    || (existingSprites == null && wantedSprites.Items.Length == 0);
                if (!unchanged)
                {
                    var existingByName = new Dictionary<string, Queue<YText>>(StringComparer.Ordinal);
                    if (existingSprites is { Kind: YKind.Seq })
                    {
                        foreach (var item in existingSprites.Items)
                        {
                            var name = item?.Kind == YKind.Map ? item.Get("name")?.Text : null;
                            if (string.IsNullOrEmpty(name)) continue;
                            if (!existingByName.TryGetValue(name, out var q))
                                existingByName[name] = q = new Queue<YText>();
                            q.Enqueue(item);
                        }
                    }

                    var seq = YText.Seq(flow: wantedSprites.Items.Length == 0);
                    foreach (var wantedItem in wantedSprites.Items)
                    {
                        var wantedName = wantedItem?.Kind == YKind.Map ? wantedItem.Get("name")?.AsString() : null;
                        if (!string.IsNullOrEmpty(wantedName)
                            && existingByName.TryGetValue(wantedName, out var q)
                            && q.Count > 0)
                        {
                            var prev = q.Dequeue();
                            if (SameNode(prev, wantedItem))
                            {
                                seq.Items.Add(prev.Clone());
                                continue;
                            }
                            seq.Items.Add(MergeSpriteEntry(prev, wantedItem));
                            continue;
                        }
                        seq.Items.Add(SpriteSubNodeToYText(null, wantedItem));
                    }
                    secSheet.Set("sprites", seq);
                }
            }

            if (setSheet.Get("nameFileIdTable") is { Kind: YKind.Map } wantedTable)
            {
                var existingTable = secSheet.Get("nameFileIdTable");
                bool tableUnchanged = (existingTable != null && SameNode(existingTable, wantedTable))
                    || (existingTable == null && wantedTable.Keys.Length == 0);
                if (!tableUnchanged)
                {
                    if (wantedTable.Keys.Length == 0)
                    {
                        secSheet.Set("nameFileIdTable", YText.Map(flow: true));
                    }
                    else
                    {
                        var map = YText.Map(flow: false);
                        for (int i = 0; i < wantedTable.Keys.Length; i++)
                            map.Add(QuoteYamlMapKey(wantedTable.Keys[i]), SpriteSubNodeToYText(wantedTable.Keys[i], wantedTable.Values[i]));
                        secSheet.Set("nameFileIdTable", map);
                    }
                }
            }
        }

        /// <summary>Merges changed fields from <paramref name="wanted"/> onto a clone of
        /// <paramref name="existing"/> so untouched sub-fields (e.g. flow <c>outline</c>,
        /// <c>vertices</c>, <c>bones</c>, quoted <c>'weight[0]'</c> entries) keep their original YAML
        /// formatting.</summary>
        static YText MergeSpriteEntry(YText existing, YNode wanted)
        {
            if (existing?.Kind != YKind.Map || wanted?.Kind != YKind.Map)
                return SpriteSubNodeToYText(null, wanted);
            var copy = existing.Clone();
            var wantedKeys = new HashSet<string>(wanted.Keys, StringComparer.Ordinal);
            for (int i = copy.Keys.Count - 1; i >= 0; i--)
            {
                if (!wantedKeys.Contains(YText.UnquoteKey(copy.Keys[i])))
                {
                    copy.Keys.RemoveAt(i);
                    copy.Values.RemoveAt(i);
                }
            }
            for (int i = 0; i < wanted.Keys.Length; i++)
            {
                string key = wanted.Keys[i];
                var wantedVal = wanted.Values[i];
                var rawKey = copy.FindRawKey(key, out var existingChild);
                if (existingChild != null)
                {
                    if (!SameNode(existingChild, wantedVal))
                        copy.Set(rawKey, SpriteSubNodeToYText(key, wantedVal));
                }
                else
                {
                    copy.Add(QuoteYamlMapKey(key), SpriteSubNodeToYText(key, wantedVal));
                }
            }
            return copy;
        }

        static bool IsFlowSpriteMap(string key, YNode node)
        {
            if (node == null || node.Kind != YKind.Map || node.Keys.Length == 0) return false;
            for (int i = 0; i < node.Values.Length; i++)
                if (node.Values[i]?.Kind is not (YKind.Scalar or YKind.Null)) return false;
            if (key is "pivot" or "border" or "position" or "rotation") return true;
            if (node.Keys.Length == 1 && node.Keys[0] == "rgba") return true;
            if (node.Keys.Length == 2 && node.Keys[0] == "x" && node.Keys[1] == "y") return true;
            if (node.Keys.Length == 3 && node.Keys[0] == "x" && node.Keys[1] == "y" && node.Keys[2] == "z") return true;
            if (node.Keys.Length == 4 && node.Keys[0] == "x" && node.Keys[1] == "y" && node.Keys[2] == "z" && node.Keys[3] == "w") return true;
            return false;
        }

        internal static string QuoteYamlMapKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return "''";
            bool needsDoubleQuotes = false;
            bool needsSingleQuotes = char.IsWhiteSpace(key[0]) || char.IsWhiteSpace(key[key.Length - 1])
                || key[0] is '-' or '?' or '&' or '*' or '!' or '|' or '>' or '%' or '@' or '`';
            for (int i = 0; i < key.Length; i++)
            {
                char c = key[i];
                if (c is '\r' or '\n' || char.IsControl(c))
                {
                    needsDoubleQuotes = true;
                    break;
                }
                if (c is '[' or ']' or '{' or '}' or ':' or '#' or ',' or '\'' or '"')
                    needsSingleQuotes = true;
            }
            if (needsDoubleQuotes)
            {
                var sb = new StringBuilder(key.Length + 4);
                sb.Append('"');
                for (int i = 0; i < key.Length; i++)
                {
                    char c = key[i];
                    switch (c)
                    {
                        case '\\': sb.Append("\\\\"); break;
                        case '"': sb.Append("\\\""); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\t': sb.Append("\\t"); break;
                        case '\0': sb.Append("\\0"); break;
                        default:
                            if (char.IsControl(c))
                                sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                            else
                                sb.Append(c);
                            break;
                    }
                }
                sb.Append('"');
                return sb.ToString();
            }
            return needsSingleQuotes ? "'" + key.Replace("'", "''") + "'" : key;
        }

        static YText SpriteSubNodeToYText(string key, YNode node)
        {
            switch (node?.Kind ?? YKind.Null)
            {
                case YKind.Null:
                    return YText.Scalar("");
                case YKind.Scalar:
                    return YText.Scalar(Plain(node.Scalar ?? ""));
                case YKind.Seq:
                    var seq = YText.Seq(flow: node.Items.Length == 0);
                    foreach (var item in node.Items) seq.Items.Add(SpriteSubNodeToYText(null, item));
                    return seq;
                case YKind.Map:
                    bool flow = node.Keys.Length == 0 || IsFlowSpriteMap(key, node);
                    var map = YText.Map(flow: flow);
                    if (flow) map.Raw = null;
                    for (int i = 0; i < node.Keys.Length; i++)
                        map.Add(QuoteYamlMapKey(node.Keys[i]), SpriteSubNodeToYText(node.Keys[i], node.Values[i]));
                    return map;
                default:
                    return YText.Scalar("");
            }
        }

        static bool SameNode(YText existing, YNode wanted)
        {
            if (existing == null || wanted == null) return existing == null && wanted == null;
            if (wanted.Kind == YKind.Null && existing.Kind == YKind.Scalar && string.IsNullOrEmpty(existing.Text))
                return true;
            if (existing.Kind == YKind.Null && wanted.Kind == YKind.Scalar && string.IsNullOrEmpty(wanted.Scalar))
                return true;
            if (existing.Kind != wanted.Kind) return false;
            switch (wanted.Kind)
            {
                case YKind.Scalar:
                    return existing.Text == (wanted.Scalar ?? "");
                case YKind.Seq:
                    if (existing.Items.Count != wanted.Items.Length) return false;
                    for (int i = 0; i < wanted.Items.Length; i++)
                        if (!SameNode(existing.Items[i], wanted.Items[i])) return false;
                    return true;
                case YKind.Map:
                    if (existing.Keys.Count != wanted.Keys.Length) return false;
                    for (int i = 0; i < wanted.Keys.Length; i++)
                        if (YText.UnquoteKey(existing.Keys[i]) != wanted.Keys[i] || !SameNode(existing.Values[i], wanted.Values[i]))
                            return false;
                    return true;
                default:
                    return true;
            }
        }

        /// <summary>Syncs <c>externalObjects</c> from <paramref name="settings"/> into
        /// <paramref name="section"/> when remaps were added or removed, matching Unity 6000.0.71f1
        /// (<c>tests/projects/packageextractcompress</c>). Untouched files keep their original text.</summary>
        static void MatchExternalObjects(YText section, YNode settings)
        {
            var wanted = settings?.Get("externalObjects");
            if (wanted == null) return;
            var existing = section.Get("externalObjects");
            if (existing != null && SameNode(existing, wanted)) return;
            if (wanted.Kind == YKind.Map && wanted.Keys.Length == 0)
            {
                if (existing != null)
                    section.Set("externalObjects", YText.Map(flow: true));
                return;
            }
            if (wanted.Kind != YKind.Seq) return;
            if (wanted.Items.Length == 0)
            {
                if (existing != null)
                    section.Set("externalObjects", YText.Map(flow: true));
                return;
            }
            var seq = YText.Seq();
            foreach (var item in wanted.Items)
            {
                if (item.Kind != YKind.Map) continue;
                var pair = YText.Map();
                var firstNode = item.Get("first");
                if (firstNode is { Kind: YKind.Map })
                {
                    var first = YText.Map();
                    for (int i = 0; i < firstNode.Keys.Length; i++)
                        first.Add(firstNode.Keys[i], YText.Scalar(Plain(firstNode.Values[i].Scalar ?? "")));
                    pair.Add("first", first);
                }
                var secondNode = item.Get("second");
                if (secondNode is { Kind: YKind.Map })
                {
                    var second = YText.Map(flow: true);
                    second.Raw = null;
                    for (int i = 0; i < secondNode.Keys.Length; i++)
                        second.Add(secondNode.Keys[i], YText.Scalar(Plain(secondNode.Values[i].Scalar ?? "")));
                    pair.Add("second", second);
                }
                seq.Items.Add(pair);
            }
            section.Set("externalObjects", seq);
        }

        /// <summary>Syncs <c>AudioImporter.platformSettingOverrides</c> from <paramref name="settings"/>
        /// into <paramref name="section"/> in sorted platform-name order (empty map writes <c>{}</c>;
        /// matches Unity 6000.0.71f1, tests/projects/modelaudioimporters).</summary>
        static void MatchAudioPlatformOverrides(YText section, YNode settings)
        {
            if (settings?.Get("platformSettingOverrides") is not { Kind: YKind.Map } wanted
                || section.Get("platformSettingOverrides") is not { Kind: YKind.Map } existing)
                return;
            if (SameAudioOverrides(existing, wanted)) return;
            if (wanted.Keys.Length == 0)
            {
                section.Set("platformSettingOverrides", YText.Map(flow: true));
                return;
            }
            var order = new int[wanted.Keys.Length];
            for (int i = 0; i < order.Length; i++) order[i] = i;
            Array.Sort(order, (a, b) => StringComparer.Ordinal.Compare(wanted.Keys[a], wanted.Keys[b]));
            var map = YText.Map(flow: false);
            for (int i = 0; i < order.Length; i++)
            {
                int idx = order[i];
                map.Add(wanted.Keys[idx], FromNode(wanted.Values[idx]));
            }
            section.Set("platformSettingOverrides", map);
        }

        static bool SameAudioOverrides(YText existing, YNode wanted)
        {
            if (existing.Keys.Count != wanted.Keys.Length) return false;
            if (existing.Keys.Count == 0) return true;
            for (int i = 0; i < existing.Keys.Count; i++)
            {
                var key = existing.Keys[i];
                var wantedVal = wanted.Get(key);
                if (wantedVal == null || existing.Values[i].Kind != wantedVal.Kind) return false;
                if (wantedVal.Kind == YKind.Map)
                {
                    var exMap = existing.Values[i];
                    if (exMap.Keys.Count != wantedVal.Keys.Length) return false;
                    for (int j = 0; j < wantedVal.Keys.Length; j++)
                    {
                        var child = exMap.Get(wantedVal.Keys[j]);
                        if (child == null || child.Kind != YKind.Scalar || child.Text != wantedVal.Values[j].Scalar)
                            return false;
                    }
                }
            }
            return true;
        }

        /// <summary>Syncs <c>ModelImporter</c> dynamic string sequences
        /// (<c>animations.extraExposedTransformPaths</c>, <c>animations.extraUserProperties</c>) and
        /// <c>lastHumanDescriptionAvatarSource</c> flow object reference from <paramref name="settings"/>
        /// into <paramref name="section"/> (matches Unity 6000.0.71f1, tests/projects/modelaudioimporters).</summary>
        static void MatchModelDynamicFields(YText section, YNode settings)
        {
            if (settings == null) return;
            if (section.Get("animations") is { Kind: YKind.Map } secAnim
                && settings.Get("animations") is { Kind: YKind.Map } setAnim)
            {
                MatchScalarSequence(secAnim, setAnim, "extraExposedTransformPaths");
                MatchScalarSequence(secAnim, setAnim, "extraUserProperties");
                MatchNodeSequence(secAnim, setAnim, "clipAnimations");
            }
            if (settings.Get("lastHumanDescriptionAvatarSource") is { Kind: YKind.Map } wantedRef
                && section.Get("lastHumanDescriptionAvatarSource") is { Kind: YKind.Map } existingRef
                && !SameRefMap(existingRef, wantedRef))
            {
                var refMap = YText.Map(flow: true);
                var parts = new string[wantedRef.Keys.Length];
                for (int i = 0; i < wantedRef.Keys.Length; i++)
                {
                    var val = Plain(wantedRef.Values[i].Scalar ?? "");
                    refMap.Add(wantedRef.Keys[i], YText.Scalar(val));
                    parts[i] = wantedRef.Keys[i] + ": " + val;
                }
                refMap.Raw = "{" + string.Join(", ", parts) + "}";
                section.Set("lastHumanDescriptionAvatarSource", refMap);
            }
        }

        static void MatchScalarSequence(YText secMap, YNode setMap, string key)
        {
            if (setMap.Get(key) is not { Kind: YKind.Seq } wantedSeq
                || secMap.Get(key) is not { Kind: YKind.Seq } existingSeq)
                return;
            if (existingSeq.Items.Count == wantedSeq.Items.Length)
            {
                bool same = true;
                for (int i = 0; i < wantedSeq.Items.Length; i++)
                {
                    if (existingSeq.Items[i].Kind != YKind.Scalar || existingSeq.Items[i].Text != (wantedSeq.Items[i].Scalar ?? ""))
                    {
                        same = false;
                        break;
                    }
                }
                if (same) return;
            }
            secMap.Set(key, FromNode(wantedSeq));
        }

        static void MatchNodeSequence(YText secMap, YNode setMap, string key)
        {
            if (setMap.Get(key) is not { Kind: YKind.Seq } wantedSeq) return;
            var existing = secMap.Get(key);
            if (existing == null && wantedSeq.Items.Length == 0) return;
            if (existing != null && MetaSettings.ToJson(existing.ToNode()) == MetaSettings.ToJson(wantedSeq)) return;
            secMap.Set(key, FromNode(wantedSeq));
        }

        static bool SameRefMap(YText existing, YNode wanted)
        {
            if (existing.Keys.Count != wanted.Keys.Length) return false;
            for (int i = 0; i < wanted.Keys.Length; i++)
            {
                if (existing.Keys[i] != wanted.Keys[i]
                    || existing.Values[i].Kind != YKind.Scalar
                    || existing.Values[i].Text != (wanted.Values[i].Scalar ?? ""))
                    return false;
            }
            return true;
        }

        /// <summary>The text of a block map or sequence of scalars as the managed reader holds it.</summary>
        internal static YText FromNode(YNode node)
        {
            switch (node?.Kind ?? YKind.Null)
            {
                case YKind.Map:
                    var map = YText.Map();
                    for (int i = 0; i < node.Keys.Length; i++) map.Add(node.Keys[i], FromNode(node.Values[i]));
                    return map;
                case YKind.Seq:
                    var seq = YText.Seq(flow: node.Items.Length == 0);
                    foreach (var item in node.Items) seq.Items.Add(FromNode(item));
                    return seq;
                case YKind.Scalar:
                    return YText.Scalar(Plain(node.Scalar));
                default:
                    return YText.Scalar("");
            }
        }

        static void SetCommonScalars(YText section, (string UserData, string Bundle, string Variant) common)
        {
            foreach (var (key, value) in CommonScalars(common)) SetScalar(section, key, value);
        }

        /// <summary>The settings every importer's section ends with, by key.</summary>
        internal static (string Key, string Value)[] CommonScalars((string UserData, string Bundle, string Variant) common) =>
            new[] { ("userData", common.UserData), ("assetBundleName", common.Bundle), ("assetBundleVariant", common.Variant) };

        static string s_TextureTemplate;
        static ImporterLayout s_TextureLayout;
        static bool s_TextureLayoutKnown;

        /// <summary>For tests: the texture section <see cref="TextureLayout"/> is made of.</summary>
        internal static string s_TextureTemplateForTests;

        /// <summary>The release's texture layout; null where it is not measured (another release
        /// family) or there is no native side.</summary>
        internal static ImporterLayout TextureLayout
        {
            get
            {
                if (s_TextureTemplateForTests != null) return ImporterLayout.ForTexture(s_TextureTemplateForTests);
                if (!Native.IsReady) return null;
                if (!s_TextureLayoutKnown)
                {
                    s_TextureLayout = ImporterLayout.ForTexture(TextureTemplate());
                    s_TextureLayoutKnown = true;
                }
                return s_TextureLayout;
            }
        }

        static string TextureTemplate() =>
            s_TextureTemplate ??= System.Text.Json.JsonDocument.Parse(Native.Call("texture-meta-template", "{}")).RootElement.GetProperty("section").GetString() ?? "";

        /// <summary>Each scalar of <paramref name="settings"/> (the importer's tree) into the same
        /// place of <paramref name="text"/> where it differs; entries the file does not have stay
        /// out (their place in the Editor's layout is not known).</summary>
        internal static void Patch(YText text, YNode settings, string at, List<string> unwritten)
        {
            PatchChanged(text, settings, at, unwritten);
        }

        static bool PatchChanged(YText text, YNode settings, string at, List<string> unwritten)
        {
            if (text == null || settings == null) return false;
            bool changed = false;
            switch (settings.Kind)
            {
                case YKind.Map when text.Kind == YKind.Map:
                    for (int i = 0; i < settings.Keys.Length; i++)
                    {
                        var key = settings.Keys[i];
                        var rawKey = text.FindRawKey(key, out var child);
                        if (child == null)
                        {
                            unwritten.Add(at + key);
                            continue;
                        }
                        if (child.Kind == YKind.Scalar && settings.Values[i].Kind == YKind.Scalar)
                        {
                            if (child.Text != settings.Values[i].Scalar)
                            {
                                Replace(text, rawKey, settings.Values[i].Scalar);
                                changed = true;
                            }
                        }
                        else if (PatchChanged(child, settings.Values[i], at + key + ".", unwritten))
                        {
                            changed = true;
                        }
                    }
                    if (changed && text.Flow) text.Raw = null;
                    break;
                case YKind.Seq when text.Kind == YKind.Seq:
                    for (int i = 0; i < settings.Items.Length; i++)
                    {
                        if (i >= text.Items.Count)
                        {
                            unwritten.Add(at + "[" + i + "]");
                            continue;
                        }
                        if (text.Items[i].Kind == YKind.Scalar && settings.Items[i].Kind == YKind.Scalar)
                        {
                            if (text.Items[i].Text != settings.Items[i].Scalar)
                            {
                                text.Items[i] = YText.Scalar(Plain(settings.Items[i].Scalar));
                                changed = true;
                            }
                        }
                        else if (PatchChanged(text.Items[i], settings.Items[i], at + "[" + i + "].", unwritten))
                        {
                            changed = true;
                        }
                    }
                    break;
            }
            return changed;
        }

        static void Replace(YText map, string key, string value)
        {
            map.Set(key, YText.Scalar(Plain(value)));
            if (map.Flow) map.Raw = null;
        }

        /// <summary>The importer's section of <paramref name="root"/> (its settings already patched
        /// in) replaced by the same settings in the release's layout, with the settings the file
        /// lacked placed and <paramref name="unwritten"/> left with those of neither; unless the
        /// file's structure is one the layout is not measured for (a serialized version that is
        /// neither the release's nor a measured older one, or none, a missing key other than the
        /// measured ones, a value of another kind, no platform list): the section then stays as it
        /// is, and what was found is returned.</summary>
        /// <param name="oldest">The file's section, an oldest-layout sprite's (<see cref="ImporterLayout.ConvertsOldest"/>),
        /// and the importer's settings without the entries it added itself: the section is then
        /// converted from the file's own as the Editor reads it, with the importer's changes.</param>
        internal static List<string> LayOut(YText root, string importerType, ImporterLayout layout, YNode settings, Action<YText> common, List<string> unwritten,
            OldestSource oldest = null)
        {
            var older = new List<string>();
            var arranged = layout.Arrange((oldest != null ? oldest.File : root.Get(importerType)).Clone(), older, oldest != null);
            var placed = new List<string>();
            if (importerType == "TextureImporter") MatchSpriteSheetSprites(arranged, settings);
            // The oldest layout's settings are written as the Editor converts them.
            Patch(arranged, oldest != null ? ImporterLayout.WithoutPlatforms(settings) : settings, "", placed);
            common(arranged);
            if (oldest != null) layout.OldestPlatforms(arranged, oldest.File, oldest.Saved, settings, older);
            older.AddRange(layout.Normalize(arranged));
            if (older.Count > 0) return older;
            root.Set(importerType, arranged);
            // Settings of neither the file nor the release's layout (the file's own others are left out).
            unwritten.RemoveAll(key => !placed.Contains(key));
            return older;
        }

        /// <summary>What an oldest-layout section's conversion reads: the file's section, and the
        /// importer's settings without the entries it added itself (<see cref="AssetImporter.SavedSettings"/>).</summary>
        internal sealed record OldestSource(YText File, YNode Saved);

        static void SetScalar(YText map, string key, string value)
        {
            var current = map.Get(key);
            if (current == null || current.Kind != YKind.Scalar || current.Text == (value ?? "")) return;
            map.Set(key, YText.Scalar(Plain(value ?? "")));
        }

        /// <summary>A value as a plain YAML scalar, quoted where the plain form would read as
        /// something else.</summary>
        static string Plain(string value) => UnityYamlWriter.Scalar(value);
    }

    /// <summary>
    /// The layout of an importer's settings the Editor writes whenever it saves them: its keys in
    /// the release's order, a key the file lacks at its default (for the keys measured missing,
    /// <see cref="s_MeasuredMissing"/>), a key the release does not have left out, each per-platform texture entry laid out alike, the release's serialized versions
    /// and platform names (matches the Unity 6000.0.71f1 Editor, tests/projects/importermeta: texture,
    /// audio and model importers). Values of the file's keys are kept as read, sequences other than
    /// the texture's platform entries (sprites, clips, name tables) and the entries of empty
    /// collections (external objects) as the file has them. The layouts are those of a new asset's
    /// .meta (crates/unbound-assets new_meta), for the measured family; a file of an older serialized
    /// version than measured is not laid out (<see cref="ImporterMeta"/>).
    /// </summary>
    internal sealed class ImporterLayout
    {
        /// <summary>Platform names of older releases the Editor writes by their current name
        /// (tests/projects/importermeta change.SwitchName).</summary>
        static readonly Dictionary<string, string> s_PlatformNames = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Nintendo Switch"] = "Switch",
        };

        /// <summary>Older serialized versions whose settings the Editor writes in the release's
        /// layout unchanged, by importer and version (tests/projects/importermeta change.Version12).</summary>
        static readonly HashSet<(string, long)> s_MeasuredVersions = new HashSet<(string, long)> { ("TextureImporter", 12) };

        /// <summary>Keys a file of the release's serialized version may lack that the Editor then
        /// writes at the layout's default, by importer and path (a platform entry's keys as
        /// "platformSettings[]."): those the release's older patches did not write and those
        /// measured (tests/projects/importermeta change.Missing, change.GuiNoWrap, change.DefaultNoWrap,
        /// change.Assets/Audio/Missing.wav, change.Assets/Models/Missing.obj; tests/projects/scenesave
        /// label-metas kept.*, missingSetting.*). A file lacking
        /// another key, or of an older version lacking any, keeps its layout: what the Editor and
        /// the import read for it is not measured.</summary>
        static readonly HashSet<(string, string)> s_MeasuredMissing = new HashSet<(string, string)>
        {
            ("TextureImporter", "mipmaps.mipMapsPreserveCoverage"),
            ("TextureImporter", "flipbookRows"),
            ("TextureImporter", "flipbookColumns"),
            ("TextureImporter", "swizzle"),
            ("TextureImporter", "streamingMipmaps"),
            ("TextureImporter", "ignorePngGamma"),
            ("TextureImporter", "platformSettings[].forceMaximumCompressionQuality_BC6H_BC7"),
            ("TextureImporter", "spriteSheet.spriteCustomMetadata"),
            ("TextureImporter", "textureSettings.wrapU"),
            ("TextureImporter", "textureSettings.wrapV"),
            ("TextureImporter", "textureSettings.wrapW"),
            ("AudioImporter", "loadInBackground"),
            ("AudioImporter", "defaultSettings.preloadAudioData"),
            ("ModelImporter", "animations.removeConstantScaleCurves"),
            ("ModelImporter", "animations.importConstraints"),
        };

        static readonly System.Text.RegularExpressions.Regex s_EntryIndex = new System.Text.RegularExpressions.Regex(@"\[\d+\]");

        static readonly Dictionary<string, ImporterLayout> s_Layouts = new Dictionary<string, ImporterLayout>(StringComparer.Ordinal);

        readonly string m_Importer;
        readonly YText m_Section;
        readonly YText m_PlatformEntry;

        /// <param name="platformEntry">One per-platform entry of the layout; null: the first of the
        /// section's own platform list, if it has one.</param>
        internal ImporterLayout(string importer, string section, string platformEntry)
        {
            m_Importer = importer;
            m_Section = UnityYamlText.ParseTopLevel(section).Get(importer)
                ?? throw new FormatException($"the layout of {importer} has no {importer} section");
            var own = m_Section.Get("platformSettings");
            if (platformEntry != null)
                m_PlatformEntry = UnityYamlText.ParseTopLevel("platformSettings:\n" + platformEntry).Get("platformSettings")?.Items.FirstOrDefault()
                    ?? throw new FormatException($"the layout of {importer} has no platform entry");
            else m_PlatformEntry = own?.Kind == YKind.Seq ? own.Items.FirstOrDefault(entry => entry.Kind == YKind.Map) : null;
        }

        /// <summary>A texture's layout from its new-asset section with its platforms
        /// (<c>texture-meta-template</c>); null for "" (a release family whose files are not measured).</summary>
        internal static ImporterLayout ForTexture(string template) =>
            string.IsNullOrEmpty(template) ? null : new ImporterLayout("TextureImporter", template, null);

        /// <summary>The release's layout of the importer's settings; null for an importer whose
        /// layout is not measured, and for another release family.</summary>
        internal static ImporterLayout Of(string importer)
        {
            if (string.IsNullOrEmpty(importer)) return null;
            if (s_Layouts.TryGetValue(importer, out var known)) return known;
            if (!Native.IsReady) return null;
            using var reply = System.Text.Json.JsonDocument.Parse(Native.Call("importer-layout",
                System.Text.Json.JsonSerializer.Serialize(new { importer })));
            var section = reply.RootElement.GetProperty("section");
            var entry = reply.RootElement.GetProperty("platformEntry");
            var layout = section.ValueKind == System.Text.Json.JsonValueKind.String
                ? new ImporterLayout(importer, section.GetString(), entry.ValueKind == System.Text.Json.JsonValueKind.String ? entry.GetString() : null)
                : null;
            s_Layouts[importer] = layout;
            return layout;
        }

        /// <summary>The settings <paramref name="file"/> holds, in the release's layout; in
        /// <paramref name="unmeasured"/> what of the file's structure that is not measured for (a
        /// missing key other than the measured ones of a file of the release's version, among
        /// them a missing serialized version or platform list, a value of another kind than the
        /// release's), as "at: what".</summary>
        internal YText Arrange(YText file, List<string> unmeasured, bool oldestSprite = false)
        {
            bool current = file.Get("serializedVersion") is { Kind: YKind.Scalar } version && m_Section.Get("serializedVersion") is { } own
                && version.Text == own.Text;
            // A sprite's texture section without a serialized version (the oldest layout, a
            // hand-written .meta of a few keys) as the Editor reads it: its missing keys at the
            // layout's defaults, its textureSettings without their own version as defaults, the keys
            // the release lacks left out (matches the Unity 6000.0.71f1 Editor,
            // tests/projects/spritemeta Bare*, Save*); its platform list is the importer's
            // (OldestPlatforms). Another such section keeps its layout (unmeasured).
            bool oldest = oldestSprite && ConvertsOldest(file);
            return Arrange(file, m_Section, null, "", current, unmeasured, oldest);
        }

        /// <summary>Whether an oldest-layout texture section is of a shape whose conversion is
        /// measured (tests/projects/spritemeta Bare*, Save*): a sprite's (<see cref="IsOldestSprite"/>),
        /// of no older texture format than the release's default (another one changes more,
        /// BareLegacy's alpha usage: not implemented), each platform entry of a serialized version
        /// (one without reads other defaults, BarePlat: not implemented), and its other maps
        /// without the serialized version the release gives them only where they hold the
        /// release's defaults (whether their values are kept is not measured).</summary>
        internal bool ConvertsOldest(YText section)
        {
            if (m_Importer != "TextureImporter" || !IsOldestSprite(section)) return false;
            if (section.Get("textureFormat") is { } format && (format.Kind != YKind.Scalar || format.Text != m_Section.Get("textureFormat")?.Text)) return false;
            if (section.Get("platformSettings") is { Kind: YKind.Seq } list)
                foreach (var entry in list.Items)
                    if (entry.Kind != YKind.Map || entry.Get("serializedVersion") == null || entry.Get("buildTarget") == null) return false;
            for (int i = 0; i < section.Keys.Count; i++)
            {
                var key = section.Keys[i];
                if (key == "textureSettings" || section.Values[i] is not { Kind: YKind.Map } map || map.Get("serializedVersion") != null) continue;
                if (m_Section.Get(key) is not { Kind: YKind.Map } own || own.Get("serializedVersion") == null) continue;
                foreach (var inner in map.Keys)
                    if (own.Get(inner) is not { } given || TextOf(given) != TextOf(map.Get(inner))) return false;
            }
            return true;
        }

        static string TextOf(YText value)
        {
            var root = YText.Map();
            root.Add("v", value);
            return UnityYamlText.WriteTopLevel(root);
        }

        /// <summary>An oldest-layout section's platform list as the Editor's importer holds it and a
        /// save writes it (tests/projects/spritemeta Bare*, Save*): the file's entries (laid out,
        /// those the importer cleared left out, its values patched in), then a default entry,
        /// uncompressed with the file's maximum size and compression quality, and each platform the
        /// import adds that the file lacks, unless the importer cleared it, as a copy of the first
        /// default entry as read (the file's, else the added one; the installed modules' entries,
        /// end.BareFull.modules, save.SaveClear/meta.modules). An entry the importer set or changed
        /// that the file lacks is not measured: named in <paramref name="unmeasured"/>.</summary>
        internal void OldestPlatforms(YText arranged, YText file, YNode saved, YNode settings, List<string> unmeasured)
        {
            if (m_PlatformEntry == null || arranged.Get("platformSettings") is not { Kind: YKind.Seq } list) return;
            var own = new HashSet<string>(StringComparer.Ordinal);
            var entries = new List<YText>();
            YText firstDefault = null;
            var unplaced = new List<string>();
            foreach (var item in list.Items)
            {
                var name = item.Kind == YKind.Map ? item.Get("buildTarget")?.Text : null;
                if (name == null) continue;
                own.Add(name);
                if (name == TextureImporterPlatformSettings.DefaultPlatformName) firstDefault ??= item.Clone();
                if (FindEntry(saved, name) is not { } kept) continue;
                ImporterMeta.Patch(item, kept, "platformSettings[" + name + "].", unplaced);
                entries.Add(item);
            }
            unmeasured.AddRange(unplaced.Select(path => path + ": not in the release's entry"));
            bool listed = settings?.Get("platformSettings") is { Kind: YKind.Seq };
            void Add(string name)
            {
                if (own.Contains(name)) return;
                if (FindEntry(saved, name) != null) unmeasured.Add("platformSettings: " + name + " set or changed on an oldest-layout section");
                else if (!listed || FindEntry(settings, name) != null)
                {
                    var copy = firstDefault.Clone();
                    copy.Set("buildTarget", YText.Scalar(name));
                    entries.Add(copy);
                }
            }
            // The default entry is added even when the file has one (BareFull).
            var addedDefault = OldestEntry(file);
            if (FindEntry(saved, TextureImporterPlatformSettings.DefaultPlatformName) != null && !own.Contains(TextureImporterPlatformSettings.DefaultPlatformName))
                unmeasured.Add("platformSettings: " + TextureImporterPlatformSettings.DefaultPlatformName + " set or changed on an oldest-layout section");
            else entries.Add(addedDefault);
            firstDefault ??= addedDefault;
            foreach (var name in ImporterMeta.TextureImportPlatforms ?? Array.Empty<string>()) Add(name);
            if (saved?.Get("platformSettings") is { Kind: YKind.Seq } given)
                foreach (var entry in given.Items)
                    if (entry.Kind == YKind.Map && entry.Get("buildTarget")?.AsString() is { } name && !own.Contains(name)
                        && name != TextureImporterPlatformSettings.DefaultPlatformName && !(ImporterMeta.TextureImportPlatforms?.Contains(name) ?? false))
                        unmeasured.Add("platformSettings: " + name + " set or changed on an oldest-layout section");
            list.Items.Clear();
            list.Items.AddRange(entries);
            list.Flow = entries.Count == 0;
        }

        static YNode FindEntry(YNode settings, string name)
        {
            if (settings?.Get("platformSettings") is not { Kind: YKind.Seq } list) return null;
            foreach (var item in list.Items)
                if (item.Kind == YKind.Map && item.Get("buildTarget")?.AsString() == name) return item;
            return null;
        }

        /// <summary>Whether a texture section is the measured slice of the oldest layout: no
        /// serialized version, a sprite (textureType 8), and textureSettings, if any, of their own
        /// version or of the wrap keys alone (spritemeta BareWrap; the older textureSettings' other
        /// keys are not measured).</summary>
        internal static bool IsOldestSprite(YText section)
        {
            if (section == null || section.Kind != YKind.Map || section.Get("serializedVersion") != null) return false;
            if (section.Get("textureType")?.Text != "8") return false;
            if (section.Get("textureSettings") is { Kind: YKind.Map } settings && settings.Get("serializedVersion") == null)
                foreach (var key in settings.Keys)
                    if (key is not ("wrapU" or "wrapV" or "wrapW")) return false;
            return true;
        }

        /// <summary>The default platform entry an oldest-layout section's importer adds: the
        /// release's entry without compression, of the file's maximum size and compression quality
        /// (tests/projects/spritemeta BareSize).</summary>
        YText OldestEntry(YText file)
        {
            var entry = m_PlatformEntry.Clone();
            entry.Set("buildTarget", YText.Scalar(TextureImporterPlatformSettings.DefaultPlatformName));
            if (entry.Get("textureCompression") != null) entry.Set("textureCompression", YText.Scalar("0"));
            foreach (var key in s_OldestEntryKeys)
                if (entry.Get(key) != null && file.Get(key) is { Kind: YKind.Scalar } value) entry.Set(key, value.Clone());
            return entry;
        }

        /// <summary>The default platform entry the importer reads a section of the oldest layout (no
        /// serialized version) with when its platform list holds none: the one it adds, uncompressed
        /// (<see cref="OldestEntry"/>; matches the Unity 6000.0.71f1 Editor, tests/projects/spritemeta
        /// platform/Save*, KeepWrap*, BareDefault, KeepDefaultWrap and texture/ of them), as the
        /// texture import reads it (crates/unbound-assets/src/texture.rs platform_compression). Null
        /// for another section.</summary>
        internal YNode OldestReadEntry(YNode settings)
        {
            if (m_PlatformEntry == null || settings == null || settings.Kind != YKind.Map || settings.Get("serializedVersion") != null
                || FindEntry(settings, TextureImporterPlatformSettings.DefaultPlatformName) != null)
                return null;
            return OldestEntry(ImporterMeta.FromNode(settings)).ToNode();
        }

        /// <summary>The section's settings an oldest-layout section's added platform entries take.</summary>
        static readonly string[] s_OldestEntryKeys = { "maxTextureSize", "compressionQuality" };

        /// <summary>Keys the Editor writes with these values into a texture section of the oldest
        /// layout, whatever the file holds (the settings of textures older than the keys:
        /// tests/projects/spritemeta Bare*, BareFull's are 0 in its file).</summary>
        static readonly Dictionary<string, string> s_OldestDefaults = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["applyGammaDecoding"] = "1",
            ["cookieLightType"] = "1",
        };

        /// <summary>The values an importer reads an oldest-layout sprite section of a measured shape
        /// (<see cref="ConvertsOldest"/>) with where they differ from its keys, by path (matches the
        /// Unity 6000.0.71f1 Editor, tests/projects/spritemeta importer.Save*, end.BareWrap,
        /// end.BareFull): textureSettings without their own serialized version, or none, at the
        /// release's defaults and version (so that a wrap a script sets reads back), and the keys of
        /// <see cref="s_OldestDefaults"/> with those values.
        /// None for another section.</summary>
        internal List<(string Path, string Value)> OldestReadValues(YNode settings)
        {
            var values = new List<(string, string)>();
            if (settings == null || settings.Kind != YKind.Map || !ConvertsOldest(ImporterMeta.FromNode(settings))) return values;
            if ((settings.Get("textureSettings") is not { Kind: YKind.Map } own || own.Get("serializedVersion") == null)
                && m_Section.Get("textureSettings") is { Kind: YKind.Map } defaults)
                for (int i = 0; i < defaults.Keys.Count; i++)
                    if (defaults.Values[i].Kind == YKind.Scalar)
                        values.Add(("textureSettings." + defaults.Keys[i], defaults.Values[i].Text));
            foreach (var (key, value) in s_OldestDefaults) values.Add((key, value));
            return values;
        }

        /// <summary>The release's serialized version of a texture's sampler settings
        /// (crates/unbound-assets/src/new_meta/emit.rs textureSettings).</summary>
        const string TextureSettingsVersion = "2";

        /// <summary>The values an importer reads texture settings without their own serialized version
        /// with (version 1, in any section): its <c>wrapMode</c> (else a missing wrap's reading) is every axis's wrap, its
        /// per-axis keys are not read (matches the Unity 6000.0.71f1 Editor, tests/projects/spritemeta
        /// importer/ and texture/ KeepWrap, KeepWrapMode, KeepDefaultWrap, CurrentWrap,
        /// CurrentWrapMode); they are then of the release's version. None for other settings.</summary>
        internal static List<(string Path, string Value)> VersionOneReadValues(YNode settings)
        {
            var values = new List<(string, string)>();
            if (settings?.Get("textureSettings") is not { Kind: YKind.Map } own || own.Get("serializedVersion") != null) return values;
            // Without a wrapMode: a wrap no settings hold.
            var wrap = own.Get("wrapMode") is { Kind: YKind.Scalar } mode ? mode.Scalar
                : TextureImporter.MissingWrap(settings).ToString(System.Globalization.CultureInfo.InvariantCulture);
            values.Add(("textureSettings.serializedVersion", TextureSettingsVersion));
            foreach (var axis in new[] { "wrapU", "wrapV", "wrapW" }) values.Add(("textureSettings." + axis, wrap));
            return values;
        }

        /// <summary>The settings without their platform list (an oldest-layout section's is laid
        /// out apart, <see cref="OldestPlatforms"/>).</summary>
        internal static YNode WithoutPlatforms(YNode body)
        {
            if (body == null || body.Kind != YKind.Map || body.Get("platformSettings") == null) return body;
            var copy = MetaSettings.Clone(body);
            MetaSettings.Remove(copy, "platformSettings");
            return copy;
        }

        /// <param name="current">Whether the file is of the release's serialized version.</param>
        /// <param name="oldest">Whether it is a texture section of no serialized version.</param>
        YText Arrange(YText file, YText layout, string key, string at, bool current, List<string> unmeasured, bool oldest = false)
        {
            if (oldest && key == "textureSettings" && file.Kind == YKind.Map && file.Get("serializedVersion") == null) return layout.Clone();
            // A map of the release's serialized version inside an oldest section is read alike (its
            // missing keys at the defaults, spritemeta SaveClear, SaveData); one of another is laid out as any.
            if (oldest && file.Kind == YKind.Map && file.Get("serializedVersion") is { } inner
                && !ReferenceEquals(layout, m_Section) && layout.Get("serializedVersion")?.Text != inner.Text) oldest = false;
            if (key == "platformSettings" && file.Kind == YKind.Seq && m_PlatformEntry != null)
            {
                var entries = YText.Seq(flow: file.Flow);
                for (int k = 0; k < file.Items.Count; k++)
                {
                    var item = file.Items[k];
                    entries.Items.Add(item.Kind == YKind.Map ? Arrange(item, m_PlatformEntry, null, at + "[" + k + "]", current, unmeasured, oldest) : item);
                }
                return entries;
            }
            // An empty collection holds entries of either form (a map's entries are written as a
            // list of pairs, `externalObjects`; an empty one as {}): the file's are kept.
            if (layout.Kind is YKind.Map or YKind.Seq && layout.Keys.Count == 0 && layout.Items.Count == 0) return file;
            if (file.Kind != layout.Kind)
            {
                unmeasured.Add(at + ": a " + file.Kind + " where the release has a " + layout.Kind);
                return layout.Clone();
            }
            if (layout.Kind != YKind.Map || layout.Flow) return file;
            var map = YText.Map();
            for (int i = 0; i < layout.Keys.Count; i++)
            {
                var name = layout.Keys[i];
                var value = file.Get(name);
                var path = at.Length == 0 ? name : at + "." + name;
                if (value == null && !oldest && (!current || !s_MeasuredMissing.Contains((m_Importer, s_EntryIndex.Replace(path, "[]")))))
                    unmeasured.Add(path + ": missing");
                // The oldest layout's platform list is the file's (none: empty), then the importer's (OldestPlatforms).
                if (value == null && oldest && name == "platformSettings" && m_PlatformEntry != null) value = YText.Seq(flow: true);
                if (oldest && at.Length == 0 && s_OldestDefaults.TryGetValue(name, out var oldestValue)) value = YText.Scalar(oldestValue);
                // A sprite's NPOT scaling the file lacks is none (spritemeta save.SaveData, SaveClear, SaveBundle).
                if (value == null && oldest && at.Length == 0 && name == "nPOTScale") value = YText.Scalar(((int)TextureImporterNPOTScale.None).ToString());
                map.Add(name, value == null ? layout.Values[i].Clone() : Arrange(value, layout.Values[i], name, path, current, unmeasured, oldest));
            }
            return map;
        }

        /// <summary>The release's serialized versions and platform names in an arranged section;
        /// each version that is neither the release's nor a measured older one, as "at
        /// serializedVersion from -> to".</summary>
        internal List<string> Normalize(YText section)
        {
            var unmeasured = new List<string>();
            Normalize(section, m_Section, "", unmeasured);
            return unmeasured;
        }

        void Normalize(YText map, YText layout, string at, List<string> unmeasured)
        {
            if (map.Kind != YKind.Map || layout.Kind != YKind.Map) return;
            for (int i = 0; i < map.Keys.Count; i++)
            {
                var key = map.Keys[i];
                var value = map.Values[i];
                if (key == "serializedVersion" && layout.Get(key) is { Kind: YKind.Scalar } version && value.Kind == YKind.Scalar && value.Text != version.Text)
                {
                    long.TryParse(value.Text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var from);
                    if (!(at.Length == 0 && s_MeasuredVersions.Contains((m_Importer, from))))
                        unmeasured.Add($"{(at.Length == 0 ? "" : at + ".")}serializedVersion {value.Text} -> {version.Text}");
                    map.Values[i] = version.Clone();
                }
                else if (key == "buildTarget" && value.Kind == YKind.Scalar && s_PlatformNames.TryGetValue(value.Text, out var current))
                    map.Values[i] = YText.Scalar(current);
                else if (key == "platformSettings" && value.Kind == YKind.Seq && m_PlatformEntry != null)
                    for (int k = 0; k < value.Items.Count; k++) Normalize(value.Items[k], m_PlatformEntry, at + key + "[" + k + "]", unmeasured);
                else if (layout.Get(key) is { Kind: YKind.Map } child)
                    Normalize(value, child, (at.Length == 0 ? "" : at + ".") + key, unmeasured);
            }
        }
    }
}
