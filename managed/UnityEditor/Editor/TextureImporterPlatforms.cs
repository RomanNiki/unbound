using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor
{
    /// <summary>
    /// A texture importer's per-platform settings: the entries of its .meta's
    /// <c>platformSettings</c> list, found by their <c>buildTarget</c> (matches the Unity 6000.0.71f1
    /// Editor, tests/projects/textureplatforms). The importer adds the entries of the platforms it
    /// imports for that its .meta lacks when it loads (Standalone and the installation's platform
    /// modules as copies of the default entry as loaded, the default entry at its defaults), and one
    /// such entry a read asks for; Set stores an entry in its place or after the others, whatever
    /// platform it names; Clear removes one. The public methods are Unity's own C# around these.
    /// </summary>
    public sealed partial class TextureImporter
    {
        const string PlatformList = "platformSettings";

        /// <summary>The entries the importer added itself (not the .meta's), each as it was added:
        /// while unchanged they are no change to save (tests/projects/importermeta same.*); one changed
        /// since (its default edited through a property, any entry through a SerializedObject) is.</summary>
        readonly Dictionary<string, string> m_AddedPlatforms = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>Whether the platform list is one the importer made for the entries it added (the
        /// file has none).</summary>
        bool m_CreatedList;

        /// <summary>The settings read as the Editor reads an oldest-layout sprite section
        /// (<see cref="ImporterLayout.OldestReadValues"/>) or texture settings of version 1
        /// (<see cref="ImporterLayout.VersionOneReadValues"/>), each with the file's own value (null: the
        /// file lacks it) and the value read: while unchanged they are no change to save
        /// (tests/projects/spritemeta importer.Save*, save.SaveKeep).</summary>
        readonly Dictionary<string, (YNode File, string Read)> m_ReadAsOldest = new Dictionary<string, (YNode, string)>(StringComparer.Ordinal);

        /// <summary>The last value assigned to the obsolete <see cref="textureFormat"/> property
        /// (stored in memory only, initialized to 0; matches Unity 6000.0.71f1,
        /// tests/projects/assetdbtexturerest tex/format/*).</summary>
        TextureImporterFormat m_LastSetTextureFormat;

        internal override bool HasPendingInMemoryEdits =>
            base.HasPendingInMemoryEdits || m_LastSetTextureFormat != 0;

        internal override void ReadSettings(YNode body)
        {
            m_LastSetTextureFormat = 0;
            m_AddedPlatforms.Clear();
            m_ReadAsOldest.Clear();
            m_ReadAsVersionOne.Clear();
            void ReadAs(List<(string Path, string Value)> values, bool versionOne = false)
            {
                foreach (var (path, value) in values)
                {
                    m_ReadAsOldest[path] = (MetaSettings.Clone(MetaSettings.Find(m_Settings, path)), value);
                    MetaSettings.Set(m_Settings, path, value);
                    if (versionOne) m_ReadAsVersionOne.Add(path);
                }
            }
            if (ImporterMeta.TextureLayout is { } layout && m_Settings != null) ReadAs(layout.OldestReadValues(m_Settings));
            if (m_Settings != null) ReadAs(ImporterLayout.VersionOneReadValues(m_Settings), versionOne: true);
            m_CreatedList = false;
            if (ImporterMeta.TextureLayout?.OldestReadEntry(m_Settings) is { } oldestDefault)
            {
                m_CreatedList = List() == null;
                Append(m_Settings, List() ?? SetList(m_Settings, Array.Empty<YNode>()), oldestDefault);
                Added(TextureImporterPlatformSettings.DefaultPlatformName);
            }
            foreach (var name in AddMissingPlatforms(m_Settings, ImporterMeta.TextureImportPlatforms)) Added(name);
            // The settings the asset imported with hold the added entries too (a preprocessor's
            // save compares with them).
            m_ImportedSettings = MetaSettings.ToJson(m_Settings);
        }

        void Added(string name)
        {
            if (Find(List(), name) is { } entry) m_AddedPlatforms[name] = MetaSettings.ToJson(entry);
        }

        /// <summary>The settings without the entries the importer added itself and nothing changed
        /// since: what the .meta holds unless something changed.</summary>
        internal override YNode SavedSettings()
        {
            bool platforms = m_AddedPlatforms.Count > 0 && m_Settings?.Get(PlatformList) is { Kind: YKind.Seq };
            if (m_Settings == null || (!platforms && m_ReadAsOldest.Count == 0)) return m_Settings;
            var copy = MetaSettings.Clone(m_Settings);
            if (platforms)
            {
                var kept = new List<YNode>();
                foreach (var item in m_Settings.Get(PlatformList).Items)
                    if (!(NameOf(item) is { } name && m_AddedPlatforms.TryGetValue(name, out var added) && added == MetaSettings.ToJson(item)))
                        kept.Add(MetaSettings.Clone(item));
                // A list the importer made for its own entries is not the file's.
                if (kept.Count == 0 && m_CreatedList) MetaSettings.Remove(copy, PlatformList);
                else SetList(copy, kept.ToArray());
            }
            Unread(copy, m_ReadAsOldest.Keys);
            return copy;
        }

        /// <summary>The paths of <see cref="m_ReadAsOldest"/> read so from settings of version 1
        /// (<see cref="ImporterLayout.VersionOneReadValues"/>): a section the layout keeps.</summary>
        readonly HashSet<string> m_ReadAsVersionOne = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>The settings with what was read differently from the file and is unchanged since
        /// back at the file's own (removed where the file lacks it), at <paramref name="paths"/>.</summary>
        void Unread(YNode settings, IEnumerable<string> paths)
        {
            foreach (var path in paths)
                if (m_ReadAsOldest.TryGetValue(path, out var entry) && MetaSettings.Find(settings, path) is { Kind: YKind.Scalar } now && now.Scalar == entry.Read)
                {
                    if (entry.File is { Kind: YKind.Scalar }) MetaSettings.Set(settings, path, entry.File.Scalar);
                    else MetaSettings.Remove(settings, path);
                }
        }

        /// <summary>The settings with the version-1 sampler settings read and unchanged since at the
        /// file's own: a save of another setting does not write them.</summary>
        internal override YNode WrittenSettings()
        {
            if (m_Settings == null || m_ReadAsVersionOne.Count == 0) return m_Settings;
            var copy = MetaSettings.Clone(m_Settings);
            Unread(copy, m_ReadAsVersionOne);
            return copy;
        }

        /// <summary>Whether a setting read as the Editor reads an oldest section was changed since,
        /// to whatever value (the file's own among them).</summary>
        internal bool ReadAsOldestChanged
        {
            get
            {
                foreach (var (path, (_, read)) in m_ReadAsOldest)
                    if (MetaSettings.Find(m_Settings, path)?.Scalar != read) return true;
                return false;
            }
        }

        internal override void SettingsWritten()
        {
            m_AddedPlatforms.Clear();
            m_CreatedList = false;
            // Settings of version 1 stay in the file as they were (such a section keeps its layout):
            // still read so.
            foreach (var path in new List<string>(m_ReadAsOldest.Keys))
                if (!m_ReadAsVersionOne.Contains(path)) m_ReadAsOldest.Remove(path);
        }

        /// <summary>Adds to <paramref name="settings"/> the entries its platform list lacks of the
        /// platforms in <paramref name="platforms"/> (null: none, where that is not measured), then
        /// the default entry; the names added. Each is the default entry as it is then, renamed
        /// (tests/projects/textureplatforms load.copy, load.order); the default entry at its
        /// defaults (load.nodefault). A missing default and a missing platform together are not
        /// measured (the default comes last). Settings without a platform list are left as they are.</summary>
        internal static List<string> AddMissingPlatforms(YNode settings, IReadOnlyList<string> platforms)
        {
            var added = new List<string>();
            if (platforms == null || settings == null || !(settings.Get(PlatformList) is { Kind: YKind.Seq } list)) return added;
            var defaults = Find(list, TextureImporterPlatformSettings.DefaultPlatformName);
            foreach (var name in platforms)
                if (Find(list, name) == null && added.IndexOf(name) < 0)
                {
                    list = Append(settings, list, NewEntry(defaults, name));
                    added.Add(name);
                }
            if (defaults == null)
            {
                Append(settings, list, NewEntry(null, TextureImporterPlatformSettings.DefaultPlatformName));
                added.Add(TextureImporterPlatformSettings.DefaultPlatformName);
            }
            return added;
        }

        static string NameOf(YNode entry) => entry?.Kind == YKind.Map ? entry.Get("buildTarget")?.AsString() : null;

        static YNode Find(YNode list, string name)
        {
            if (list == null || list.Kind != YKind.Seq) return null;
            foreach (var item in list.Items)
                if (NameOf(item) == name) return item;
            return null;
        }

        /// <summary>A new entry named <paramref name="name"/>: a copy of <paramref name="defaults"/>,
        /// or the platform settings' defaults without it.</summary>
        static YNode NewEntry(YNode defaults, string name)
        {
            var entry = defaults != null ? MetaSettings.Clone(defaults) : new TextureImporterPlatformSettings().ToYText(prefixed: false).ToNode();
            MetaSettings.Set(entry, "buildTarget", name);
            return entry;
        }

        static YNode Append(YNode settings, YNode list, YNode entry)
        {
            var items = new YNode[list.Items.Length + 1];
            Array.Copy(list.Items, items, list.Items.Length);
            items[^1] = entry;
            return SetList(settings, items);
        }

        static YNode SetList(YNode settings, YNode[] items)
        {
            var list = new YNode { Kind = YKind.Seq, Items = items };
            for (int i = 0; i < settings.Keys.Length; i++)
                if (settings.Keys[i] == PlatformList)
                {
                    settings.Values[i] = list;
                    return list;
                }
            var keys = new string[settings.Keys.Length + 1];
            var values = new YNode[settings.Values.Length + 1];
            Array.Copy(settings.Keys, keys, settings.Keys.Length);
            Array.Copy(settings.Values, values, settings.Values.Length);
            keys[^1] = PlatformList;
            values[^1] = list;
            settings.Keys = keys;
            settings.Values = values;
            return list;
        }

        YNode List() => m_Settings?.Get(PlatformList) is { Kind: YKind.Seq } list ? list : null;

        /// <summary>The entry read as the list's first entry's serialized version reads it (as
        /// <see cref="TextureImporterPlatformSettings.ReadList"/>).</summary>
        static TextureImporterPlatformSettings Read(YNode list, YNode entry)
        {
            int version = 1;
            foreach (var item in list.Items)
                if (item?.Kind == YKind.Map) { version = item.Int("serializedVersion", 1); break; }
            return TextureImporterPlatformSettings.ReadEntry(entry, prefixed: false, version);
        }

        /// <summary>The settings of <paramref name="platform"/> (a serialization name): its entry; a
        /// platform the importer imports for without one gets one, a copy of the default entry
        /// (tests/projects/textureplatforms clear.*, clear.DefaultTexturePlatform); any other
        /// platform reads the default entry (get.*).</summary>
        TextureImporterPlatformSettings PlatformSettings(string platform)
        {
            var list = List();
            var entry = Find(list, platform);
            if (entry == null && list != null && IsImportPlatform(platform))
            {
                entry = NewEntry(Find(list, TextureImporterPlatformSettings.DefaultPlatformName), platform);
                list = Append(m_Settings, list, entry);
                Added(platform);
            }
            entry ??= Find(list, TextureImporterPlatformSettings.DefaultPlatformName);
            return entry == null ? new TextureImporterPlatformSettings() : Read(list, entry);
        }

        static bool IsImportPlatform(string platform)
        {
            if (platform == TextureImporterPlatformSettings.DefaultPlatformName) return ImporterMeta.TextureImportPlatforms != null;
            var platforms = ImporterMeta.TextureImportPlatforms;
            if (platforms == null) return false;
            foreach (var name in platforms)
                if (name == platform) return true;
            return false;
        }

        /// <summary>Stores <paramref name="settings"/> (its name a serialization name) in the entry of
        /// its name, else after the others, overridden or not and whatever the platform
        /// (tests/projects/textureplatforms set.*, setoff.*); the importer is dirty.</summary>
        void StorePlatformSettings(TextureImporterPlatformSettings settings)
        {
            var name = settings.name ?? "";
            var node = settings.ToYText(prefixed: false).ToNode();
            var list = List();
            var entry = Find(list, name);
            if (entry != null)
            {
                // The entry keeps its place, serialized version and other keys.
                for (int i = 0; i < node.Keys.Length; i++)
                    if (node.Keys[i] != "serializedVersion") MetaSettings.Set(entry, node.Keys[i], node.Values[i].Scalar);
            }
            else if (list != null) Append(m_Settings, list, node);
            else if (m_Settings != null) SetList(m_Settings, new[] { node });
            m_AddedPlatforms.Remove(name);
            Changed();
            EditorUtility.SetDirty(this);
        }

        /// <summary>Removes the entry of <paramref name="platform"/> (a serialization name); the
        /// importer is dirty, whether it had one or not (tests/projects/textureplatforms clear.*,
        /// clear.missing).</summary>
        void RemovePlatformSettings(string platform)
        {
            var list = List();
            var entry = Find(list, platform);
            if (entry != null)
            {
                var items = new List<YNode>(list.Items);
                items.Remove(entry);
                SetList(m_Settings, items.ToArray());
                m_AddedPlatforms.Remove(platform);
                Changed();
            }
            EditorUtility.SetDirty(this);
        }

        // Public TextureImporter platform settings wrappers (Unity 6000.0) over the methods above.

        public bool GetPlatformTextureSettings(string platform, out int maxTextureSize, out TextureImporterFormat textureFormat, out int compressionQuality, out bool etc1AlphaSplitEnabled)
        {
            TextureImporterPlatformSettings settings = GetPlatformTextureSettings(platform);
            maxTextureSize = settings.maxTextureSize;
            textureFormat = settings.format;
            compressionQuality = settings.compressionQuality;
            etc1AlphaSplitEnabled = settings.allowsAlphaSplitting;
            return settings.overridden;
        }

        public bool GetPlatformTextureSettings(string platform, out int maxTextureSize, out TextureImporterFormat textureFormat, out int compressionQuality) =>
            GetPlatformTextureSettings(platform, out maxTextureSize, out textureFormat, out compressionQuality, out _);

        public bool GetPlatformTextureSettings(string platform, out int maxTextureSize, out TextureImporterFormat textureFormat) =>
            GetPlatformTextureSettings(platform, out maxTextureSize, out textureFormat, out _, out _);

        /// <summary>A copy of the platform's settings, named after the platform; a platform read from
        /// another entry's is not overridden.</summary>
        public TextureImporterPlatformSettings GetPlatformTextureSettings(string platform)
        {
            platform = GetTexturePlatformSerializationName(platform);
            CheckImporterState("GetPlatformTextureSetting_Internal");
            TextureImporterPlatformSettings dest = PlatformSettings(platform);
            if (platform != dest.name)
            {
                dest.name = platform;
                dest.overridden = false;
            }
            return dest;
        }

        public TextureImporterPlatformSettings GetDefaultPlatformTextureSettings() =>
            GetPlatformTextureSettings(TextureImporterInspector.s_DefaultPlatformName);

        [Obsolete("Use UnityEditor.TextureImporter.SetPlatformTextureSettings(TextureImporterPlatformSettings) instead.")]
        public void SetPlatformTextureSettings(string platform, int maxTextureSize, TextureImporterFormat textureFormat, int compressionQuality, bool allowsAlphaSplit)
        {
            TextureImporterPlatformSettings dest = GetPlatformTextureSettings(platform);
            dest.overridden = true;
            dest.maxTextureSize = maxTextureSize;
            dest.format = textureFormat;
            dest.compressionQuality = compressionQuality;
            dest.allowsAlphaSplitting = allowsAlphaSplit;
            SetPlatformTextureSettings(dest);
        }

        [Obsolete("Use UnityEditor.TextureImporter.SetPlatformTextureSettings(TextureImporterPlatformSettings) instead.")]
        public void SetPlatformTextureSettings(string platform, int maxTextureSize, TextureImporterFormat textureFormat) =>
            SetPlatformTextureSettings(platform, maxTextureSize, textureFormat, false);

        [Obsolete("Use UnityEditor.TextureImporter.SetPlatformTextureSettings(TextureImporterPlatformSettings) instead.")]
        public void SetPlatformTextureSettings(string platform, int maxTextureSize, TextureImporterFormat textureFormat, [System.ComponentModel.DefaultValue(false)] bool allowsAlphaSplit)
        {
            TextureImporterPlatformSettings dest = GetPlatformTextureSettings(platform);
            dest.overridden = true;
            dest.maxTextureSize = maxTextureSize;
            dest.format = textureFormat;
            dest.allowsAlphaSplitting = allowsAlphaSplit;
            SetPlatformTextureSettings(dest);
        }

        public void SetPlatformTextureSettings(TextureImporterPlatformSettings platformSettings)
        {
            platformSettings.name = GetTexturePlatformSerializationName(platformSettings.name);
            CheckImporterState("SetPlatformTextureSettings_Internal");
            StorePlatformSettings(platformSettings);
        }

        public void ClearPlatformTextureSettings(string platform)
        {
            platform = GetTexturePlatformSerializationName(platform);
            CheckImporterState("ClearPlatformTextureSettings_Internal");
            RemovePlatformSettings(platform);
        }

        /// <summary>Whether a PNG's gamma (its gAMA chunk) is left out of the import (the .meta's
        /// <c>ignorePngGamma</c>; tests/projects/textureplatforms gamma.*).</summary>
        public bool ignorePngGamma
        {
            get { CheckImporterState("get_ignorePngGamma"); return B("ignorePngGamma"); }
            set { CheckImporterState("set_ignorePngGamma"); SetB("ignorePngGamma", value); }
        }

        public bool allowAlphaSplitting
        {
            get { CheckImporterState("get_allowAlphaSplitting"); return B(Default + "allowsAlphaSplitting"); }
            set { CheckImporterState("set_allowAlphaSplitting"); SetB(Default + "allowsAlphaSplitting", value); }
        }

        public AndroidETC2FallbackOverride androidETC2FallbackOverride
        {
            get { CheckImporterState("get_androidETC2FallbackOverride"); return (AndroidETC2FallbackOverride)I(Default + "androidETC2FallbackOverride"); }
            set { CheckImporterState("set_androidETC2FallbackOverride"); SetI(Default + "androidETC2FallbackOverride", (int)value); }
        }

        /// <summary>The sprite sheet's slices (<c>spriteSheet.sprites</c> in the .meta; matches
        /// Unity 6000.0.71f1, tests/projects/assetdbtexturerest tex/spritesheet/* and
        /// tests/projects/importerserialized edit/importer.spritesheet).</summary>
        [global::System.Obsolete("Support for accessing sprite meta data through spritesheet has been removed. Please use the UnityEditor.U2D.Sprites.ISpriteEditorDataProvider interface instead.")]
        public SpriteMetaData[] spritesheet
        {
            [Unbound.ImplementedIn(Compat.AssetDbTextureRestFamily)]
            get
            {
                CheckImporterState("get_spritesheet");
                if (!Compat.AssetDbTextureRestMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TextureImporter.spritesheet");
                    return Array.Empty<SpriteMetaData>();
                }
                if (MetaSettings.Find(m_Settings, "spriteSheet.sprites") is not { Kind: YKind.Seq } list || list.Items == null || list.Items.Length == 0)
                    return Array.Empty<SpriteMetaData>();
                var result = new SpriteMetaData[list.Items.Length];
                for (int i = 0; i < list.Items.Length; i++)
                {
                    var item = list.Items[i];
                    if (item == null || item.Kind != YKind.Map) continue;
                    result[i] = new SpriteMetaData
                    {
                        name = item.Get("name")?.AsString() ?? "",
                        rect = new Rect(
                            MetaSettings.Float(item, "rect.x"),
                            MetaSettings.Float(item, "rect.y"),
                            MetaSettings.Float(item, "rect.width"),
                            MetaSettings.Float(item, "rect.height")),
                        alignment = MetaSettings.Int(item, "alignment"),
                        pivot = new Vector2(
                            MetaSettings.Float(item, "pivot.x"),
                            MetaSettings.Float(item, "pivot.y")),
                        border = new Vector4(
                            MetaSettings.Float(item, "border.x"),
                            MetaSettings.Float(item, "border.y"),
                            MetaSettings.Float(item, "border.z"),
                            MetaSettings.Float(item, "border.w")),
                        customData = item.Get("customData")?.AsString() ?? "",
                    };
                }
                return result;
            }
            [Unbound.ImplementedIn(Compat.AssetDbTextureRestFamily)]
            set
            {
                CheckImporterState("set_spritesheet");
                if (!Compat.AssetDbTextureRestMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TextureImporter.spritesheet");
                    return;
                }
                if (m_Settings == null) return;
                var sprites = value ?? Array.Empty<SpriteMetaData>();
                var existingByName = new Dictionary<string, Queue<YNode>>(StringComparer.Ordinal);
                if (MetaSettings.Find(m_Settings, "spriteSheet.sprites") is { Kind: YKind.Seq } oldList && oldList.Items != null)
                {
                    foreach (var entry in oldList.Items)
                    {
                        var entryName = entry?.Kind == YKind.Map ? entry.Get("name")?.AsString() : null;
                        if (string.IsNullOrEmpty(entryName)) continue;
                        if (!existingByName.TryGetValue(entryName, out var queue))
                            existingByName[entryName] = queue = new Queue<YNode>();
                        queue.Enqueue(entry);
                    }
                }
                var nameTable = MetaSettings.Find(m_Settings, "spriteSheet.nameFileIdTable");
                var usedIds = new HashSet<string>(StringComparer.Ordinal);
                var nodes = new YNode[sprites.Length];
                var newTableEntries = new List<(string Name, string Id)>();
                for (int i = 0; i < sprites.Length; i++)
                {
                    var s = sprites[i];
                    string spriteName = s.name ?? "";
                    YNode node;
                    string internalId;
                    if (!string.IsNullOrEmpty(spriteName) && existingByName.TryGetValue(spriteName, out var queue) && queue.Count > 0)
                    {
                        node = MetaSettings.Clone(queue.Dequeue());
                        internalId = node.Get("internalID")?.AsString();
                        if (string.IsNullOrEmpty(internalId) || internalId == "0" || !usedIds.Add(internalId))
                        {
                            internalId = AllocateSpriteInternalId(spriteName, i, usedIds);
                            MetaSettings.Set(node, "internalID", internalId);
                        }
                        if (string.IsNullOrEmpty(node.Get("spriteID")?.AsString()))
                            MetaSettings.Set(node, "spriteID", GUID.Generate().ToString());
                    }
                    else
                    {
                        internalId = null;
                        if (!string.IsNullOrEmpty(spriteName) && nameTable?.Kind == YKind.Map
                            && nameTable.Get(spriteName)?.AsString() is { Length: > 0 } mappedId
                            && mappedId != "0" && usedIds.Add(mappedId))
                            internalId = mappedId;
                        internalId ??= AllocateSpriteInternalId(spriteName, i, usedIds);
                        node = NewSpriteEntry(GUID.Generate().ToString(), internalId);
                    }
                    ApplySpriteMetaData(node, s);
                    nodes[i] = node;
                    if (!string.IsNullOrEmpty(spriteName))
                        newTableEntries.Add((spriteName, internalId));
                }
                MetaSettings.SetNode(m_Settings, "spriteSheet.sprites", new YNode { Kind = YKind.Seq, Items = nodes });
                if (newTableEntries.Count > 0)
                {
                    if (nameTable == null || nameTable.Kind != YKind.Map)
                    {
                        nameTable = new YNode { Kind = YKind.Map, Keys = Array.Empty<string>(), Values = Array.Empty<YNode>() };
                        MetaSettings.SetNode(m_Settings, "spriteSheet.nameFileIdTable", nameTable);
                    }
                    foreach (var (entryName, entryId) in newTableEntries)
                    {
                        if (nameTable.Get(entryName) == null)
                            MetaSettings.SetDirect(nameTable, entryName, entryId);
                    }
                }
                Changed();
            }
        }

        static string AllocateSpriteInternalId(string spriteName, int index, HashSet<string> usedIds)
        {
            for (int attempt = 0; ; attempt++)
            {
                byte[] input = System.Text.Encoding.UTF8.GetBytes($"Sprite:{spriteName}:{index}:{attempt}");
                byte[] digest = System.Security.Cryptography.SHA256.HashData(input);
                long id = BitConverter.ToInt64(digest, 0);
                if (id == 0) id = 1;
                string text = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (usedIds.Add(text)) return text;
            }
        }

        static YNode NewSpriteEntry(string spriteId, string internalId) => new YNode
        {
            Kind = YKind.Map,
            Keys = new[]
            {
                "serializedVersion", "name", "rect", "alignment", "pivot", "border",
                "customData", "outline", "physicsShape", "tessellationDetail", "bones",
                "spriteID", "internalID", "vertices", "indices", "edges", "weights",
            },
            Values = new[]
            {
                YNode.MakeScalar("2"),
                YNode.MakeScalar(""),
                new YNode
                {
                    Kind = YKind.Map,
                    Keys = new[] { "serializedVersion", "x", "y", "width", "height" },
                    Values = new[]
                    {
                        YNode.MakeScalar("2"),
                        YNode.MakeScalar("0"),
                        YNode.MakeScalar("0"),
                        YNode.MakeScalar("0"),
                        YNode.MakeScalar("0"),
                    },
                },
                YNode.MakeScalar("0"),
                new YNode
                {
                    Kind = YKind.Map,
                    Keys = new[] { "x", "y" },
                    Values = new[] { YNode.MakeScalar("0"), YNode.MakeScalar("0") },
                },
                new YNode
                {
                    Kind = YKind.Map,
                    Keys = new[] { "x", "y", "z", "w" },
                    Values = new[] { YNode.MakeScalar("0"), YNode.MakeScalar("0"), YNode.MakeScalar("0"), YNode.MakeScalar("0") },
                },
                YNode.MakeScalar(""),
                new YNode { Kind = YKind.Seq, Items = Array.Empty<YNode>() },
                new YNode { Kind = YKind.Seq, Items = Array.Empty<YNode>() },
                YNode.MakeScalar("-1"),
                new YNode { Kind = YKind.Seq, Items = Array.Empty<YNode>() },
                YNode.MakeScalar(spriteId),
                YNode.MakeScalar(internalId),
                new YNode { Kind = YKind.Seq, Items = Array.Empty<YNode>() },
                YNode.MakeScalar(""),
                new YNode { Kind = YKind.Seq, Items = Array.Empty<YNode>() },
                new YNode { Kind = YKind.Seq, Items = Array.Empty<YNode>() },
            },
        };

        static void ApplySpriteMetaData(YNode node, SpriteMetaData s)
        {
            MetaSettings.Set(node, "name", s.name ?? "");
            MetaSettings.SetFloat(node, "rect.x", s.rect.x);
            MetaSettings.SetFloat(node, "rect.y", s.rect.y);
            MetaSettings.SetFloat(node, "rect.width", s.rect.width);
            MetaSettings.SetFloat(node, "rect.height", s.rect.height);
            MetaSettings.SetInt(node, "alignment", s.alignment);
            MetaSettings.SetFloat(node, "pivot.x", s.pivot.x);
            MetaSettings.SetFloat(node, "pivot.y", s.pivot.y);
            MetaSettings.SetFloat(node, "border.x", s.border.x);
            MetaSettings.SetFloat(node, "border.y", s.border.y);
            MetaSettings.SetFloat(node, "border.z", s.border.z);
            MetaSettings.SetFloat(node, "border.w", s.border.w);
            MetaSettings.Set(node, "customData", s.customData ?? "");
        }

        /// <summary>Legacy texture format property: stores the last value set in memory and maps
        /// compressed formats to the default platform's <see cref="textureCompression"/> and
        /// <see cref="crunchedCompression"/> without changing uncompressed formats (matches Unity
        /// 6000.0.71f1, tests/projects/assetdbtexturerest tex/format/*).</summary>
        [global::System.Obsolete("textureFormat is no longer accessible at the TextureImporter level. For old 'simple' formats use the textureCompression property for the equivalent automatic choice (Uncompressed for TrueColor, Compressed and HQCommpressed for 16 bits). For platform specific formats use the [[PlatformTextureSettings]] API. Using this setter will setup various parameters to match the new automatic system as well as possible. Getter will return the last value set.")]
        public TextureImporterFormat textureFormat
        {
            [Unbound.ImplementedIn(Compat.AssetDbTextureRestFamily)]
            get
            {
                CheckImporterState("get_textureFormat");
                if (!Compat.AssetDbTextureRestMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TextureImporter.textureFormat");
                    return default;
                }
                return m_LastSetTextureFormat;
            }
            [Unbound.ImplementedIn(Compat.AssetDbTextureRestFamily)]
            set
            {
                CheckImporterState("set_textureFormat");
                if (!Compat.AssetDbTextureRestMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TextureImporter.textureFormat");
                    return;
                }
                m_LastSetTextureFormat = value;
                if (value != 0) PromoteCached();
                int raw = (int)value;
                switch (raw)
                {
                    // Crunched formats: Compressed + crunchedCompression = true
                    case -5: // AutomaticCrunched
                    case (int)TextureImporterFormat.DXT1Crunched:
                    case (int)TextureImporterFormat.DXT5Crunched:
                    case (int)TextureImporterFormat.ETC_RGB4Crunched:
                    case (int)TextureImporterFormat.ETC2_RGBA8Crunched:
                        textureCompression = TextureImporterCompression.Compressed;
                        crunchedCompression = true;
                        break;
                    // High-quality compressed formats: CompressedHQ (leaves crunchedCompression unchanged)
                    case -2: // Automatic16bit
                    case (int)TextureImporterFormat.BC7:
                        textureCompression = TextureImporterCompression.CompressedHQ;
                        break;
                    // Other compressed formats: Compressed (leaves crunchedCompression unchanged)
                    case (int)TextureImporterFormat.Automatic: // -1 / AutomaticCompressed
                    case -7: // AutomaticCompressedHDR
                    case (int)TextureImporterFormat.DXT1:
                    case (int)TextureImporterFormat.DXT5:
                    case (int)TextureImporterFormat.BC6H:
                    case (int)TextureImporterFormat.BC4:
                    case (int)TextureImporterFormat.BC5:
                    case (int)TextureImporterFormat.PVRTC_RGB2:
                    case (int)TextureImporterFormat.PVRTC_RGBA2:
                    case (int)TextureImporterFormat.PVRTC_RGB4:
                    case (int)TextureImporterFormat.PVRTC_RGBA4:
                    case (int)TextureImporterFormat.ETC_RGB4:
                    case 35: // ATC_RGB4
                    case 36: // ATC_RGBA8
                    case (int)TextureImporterFormat.EAC_R:
                    case (int)TextureImporterFormat.EAC_R_SIGNED:
                    case (int)TextureImporterFormat.EAC_RG:
                    case (int)TextureImporterFormat.EAC_RG_SIGNED:
                    case (int)TextureImporterFormat.ETC2_RGB4:
                    case (int)TextureImporterFormat.ETC2_RGB4_PUNCHTHROUGH_ALPHA:
                    case (int)TextureImporterFormat.ETC2_RGBA8:
                    case (int)TextureImporterFormat.ASTC_4x4:
                    case (int)TextureImporterFormat.ASTC_5x5:
                    case (int)TextureImporterFormat.ASTC_6x6:
                    case (int)TextureImporterFormat.ASTC_8x8:
                    case (int)TextureImporterFormat.ASTC_10x10:
                    case (int)TextureImporterFormat.ASTC_12x12:
                    case (int)TextureImporterFormat.ASTC_HDR_4x4:
                    case (int)TextureImporterFormat.ASTC_HDR_5x5:
                    case (int)TextureImporterFormat.ASTC_HDR_6x6:
                    case (int)TextureImporterFormat.ASTC_HDR_8x8:
                    case (int)TextureImporterFormat.ASTC_HDR_10x10:
                    case (int)TextureImporterFormat.ASTC_HDR_12x12:
                    case >= -61 and <= -48: // Obsolete ASTC_RGB_*, ASTC_RGBA_*, ETC_*_3DS
                        textureCompression = TextureImporterCompression.Compressed;
                        break;
                    // Uncompressed formats leave textureCompression and crunchedCompression unchanged.
                }
            }
        }
    }
}
