using System;
using System.Collections.Generic;
using System.Linq;
using Unbound.Runtime;
using Object = UnityEngine.Object;

namespace UnityEngine.U2D
{
    /// <summary>
    /// A sprite atlas: its sprites are those of its packables (sprites, textures and folders; a
    /// variant's are its master's). Read from a `.spriteatlas` (SpriteAtlas, its `m_EditorData`)
    /// or a `.spriteatlasv2` (SpriteAtlasAsset, its `m_ImporterData`). When the project's Sprite
    /// Packer mode packs it for Play mode (see SpriteAtlasPacking), GetSprite and GetSprites give
    /// clones on its pages, in its packed order (by texture GUID; on one texture by name hash);
    /// otherwise clones of the unpacked sprites in name order (unmeasured outside Play mode).
    /// Measured on the 6000.0 Editor: the name is the file's name, the tag V1's `m_Tag` (a
    /// variant's is its master's name), GetSprite returns a new clone named `name(Clone)` (the
    /// exact name, else null) (tests/projects/spriteatlas).
    /// </summary>
    [ClassId(687078895)]
    [ClassId(612988286)]
    public partial class SpriteAtlas : Object
    {
        /// <summary>The main object's fileID in a `.spriteatlasv2` (made by its importer; the file's
        /// own document is &amp;1).</summary>
        internal const long ImportedFileId = 100100200;

        /// <summary>A packable entry: a serialized reference as read from disk, plus the live
        /// object added via <see cref="SpriteAtlasExtensions.Add"/> when present.</summary>
        internal readonly struct PackableEntry
        {
            internal readonly ObjectRef Reference;
            internal readonly Object Live;

            internal PackableEntry(ObjectRef reference, Object live)
            {
                Reference = reference;
                Live = live;
            }

            /// <summary>The reference written for the entry: as read, else the live object's
            /// (none once it is destroyed or when it is not an asset).</summary>
            internal ObjectRef CurrentRef => ReferenceEquals(Live, null)
                ? Reference
                : Live == null ? default : ResolvePackableRef(Live);
        }

        /// <summary>Minimum and maximum variant scale clamped by
        /// <see cref="SpriteAtlasExtensions.SetVariantScale"/> (matches Unity 6000.0.71f1 Editor,
        /// tests/projects/spriteatlaseditor v1variantscale/v2variantscale).</summary>
        internal const float MinVariantScale = 0.1f;
        internal const float MaxVariantScale = 1f;

        readonly List<PackableEntry> m_Packables = new List<PackableEntry>();
        bool m_PackablesModified;
        bool m_IsVariant;
        bool m_IsVariantModified;
        // The Editor settings: opaque slots owned by UnityEditor.CoreModule (SpriteAtlasEditorData).
        internal object m_EditorSettings;
        internal object m_ImportedPacking;
        bool m_FromImporter;
        ObjectRef m_MasterRef;
        SpriteAtlas m_Master;
        bool m_MasterAtlasModified;
        string m_Tag;
        bool m_TagModified;
        internal sealed class SerializedRenderData
        {
            internal Texture2D Texture;
            internal Rect TextureRect;
            internal Vector2 TextureRectOffset;
            internal Vector4 UvTransform;
            internal float DownscaleMultiplier = 1f;
            internal int SettingsRaw;
            internal SecondarySpriteTexture[] SecondaryTextures;
        }

        readonly List<ObjectRef> m_SerializedPackedSprites = new List<ObjectRef>();
        readonly List<string> m_SerializedPackedSpriteNames = new List<string>();
        Dictionary<(string Guid, long InternalId), SerializedRenderData> m_SerializedRenderDataMap;
        List<Sprite> m_SerializedBundleSprites;
        bool m_PackedDataModified;
        List<Sprite> m_Sprites;
        List<Sprite> m_IndexedSprites;
        Dictionary<string, Sprite> m_SpritesByName;
        Dictionary<string, List<Sprite>> m_DuplicateSpritesByName;
        HashSet<Sprite> m_SpriteSet;

        public SpriteAtlas()
        {
            EditorHooks.Current.SetDirty(this);
        }

        public bool isVariant => m_IsVariant;

        public string tag => string.IsNullOrEmpty(m_Tag) ? name : m_Tag;

        public int spriteCount => SpriteAtlasPacking.TryGetSpriteCount(this, out int packedCount)
            ? packedCount
            : Sprites().Count;

        public bool CanBindTo(Sprite sprite)
        {
            if (sprite == null) return false;
            if (m_SerializedRenderDataMap != null
                && sprite.m_SerializedRenderDataKey is { } rdKey
                && m_SerializedRenderDataMap.ContainsKey(rdKey))
                return true;
            if (SpriteAtlasPacking.TryCanBindTo(this, sprite, out bool packedBind))
                return packedBind;
            var list = Sprites();
            if (list.Count == 0) return false;
            EnsureUnpackedIndices(list);
            return m_SpriteSet.Contains(sprite);
        }

        internal bool HasSerializedRenderData =>
            m_SerializedRenderDataMap != null && m_SerializedRenderDataMap.Count > 0;

        internal bool TryBindSerializedSprite(Sprite sprite, (string Guid, long InternalId) key)
        {
            if (sprite == null || m_SerializedRenderDataMap == null) return false;
            if (!m_SerializedRenderDataMap.TryGetValue(key, out var entry) || entry.Texture == null)
                return false;
            var mode = (SpritePackingMode)((entry.SettingsRaw >> 1) & 1);
            var rotation = (SpritePackingRotation)((entry.SettingsRaw >> 2) & 0xF);
            float scale = entry.DownscaleMultiplier > 0f ? entry.DownscaleMultiplier : 1f;
            sprite.m_SerializedTextureRectOffset = entry.TextureRectOffset;
            sprite.BindAtlas(
                entry.Texture,
                entry.TextureRect,
                entry.UvTransform,
                mode,
                rotation,
                new Vector2(entry.Texture.width / scale, entry.Texture.height / scale),
                scale,
                reportAsPacked: true);
            if (entry.SecondaryTextures is { Length: > 0 } sec)
            {
                var names = new string[sec.Length];
                for (int i = 0; i < sec.Length; i++) names[i] = sec[i].name ?? "";
                sprite.BindAtlasSecondary(names, prop =>
                {
                    for (int i = 0; i < sec.Length; i++)
                        if (string.Equals(sec[i].name, prop, StringComparison.Ordinal))
                            return sec[i].texture;
                    return null;
                });
            }
            return true;
        }

        void EnsureSerializedSpriteBound(Sprite sprite)
        {
            if (sprite != null && sprite.texture == null && sprite.m_SerializedRenderDataKey is { } key)
                TryBindSerializedSprite(sprite, key);
        }

        public Sprite GetSprite(string name)
        {
            if (SpriteAtlasPacking.TryGetSprite(this, name, out var packedSprite))
                return packedSprite;
            if (name == null) return null;
            var list = Sprites();
            if (list.Count == 0) return null;
            EnsureUnpackedIndices(list);
            if (!m_SpritesByName.TryGetValue(name, out var sprite)) return null;
            EnsureSerializedSpriteBound(sprite);
            return SpriteAtlasPacking.Clone(this, sprite);
        }

        public int GetSprites(Sprite[] sprites) => GetSprites(sprites, null);

        public int GetSprites(Sprite[] sprites, string name)
        {
            if (sprites == null) throw new ArgumentNullException(nameof(sprites));
            if (SpriteAtlasPacking.TryGetSprites(this, sprites, name, out int packedCount))
                return packedCount;
            if (sprites.Length == 0) return 0;
            var list = Sprites();
            if (list.Count == 0) return 0;
            int count = 0;
            if (name != null)
            {
                EnsureUnpackedIndices(list);
                if (!m_SpritesByName.TryGetValue(name, out var first)) return 0;
                EnsureSerializedSpriteBound(first);
                sprites[count++] = SpriteAtlasPacking.Clone(this, first);
                if (count < sprites.Length && m_DuplicateSpritesByName != null
                    && m_DuplicateSpritesByName.TryGetValue(name, out var extras))
                {
                    for (int i = 0; i < extras.Count && count < sprites.Length; i++)
                    {
                        EnsureSerializedSpriteBound(extras[i]);
                        sprites[count++] = SpriteAtlasPacking.Clone(this, extras[i]);
                    }
                }
                return count;
            }
            for (int i = 0; i < list.Count && count < sprites.Length; i++)
            {
                EnsureSerializedSpriteBound(list[i]);
                sprites[count++] = SpriteAtlasPacking.Clone(this, list[i]);
            }
            return count;
        }

        void EnsureUnpackedIndices(List<Sprite> list)
        {
            if (m_SpritesByName != null && ReferenceEquals(m_IndexedSprites, list)) return;
            var byName = new Dictionary<string, Sprite>(list.Count, StringComparer.Ordinal);
            Dictionary<string, List<Sprite>> duplicates = null;
            var set = new HashSet<Sprite>(list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                var sprite = list[i];
                if (sprite == null) continue;
                set.Add(sprite);
                var spriteName = sprite.name;
                if (spriteName == null) continue;
                if (!byName.TryAdd(spriteName, sprite))
                {
                    duplicates ??= new Dictionary<string, List<Sprite>>(StringComparer.Ordinal);
                    if (!duplicates.TryGetValue(spriteName, out var extra))
                        duplicates[spriteName] = extra = new List<Sprite>(1);
                    extra.Add(sprite);
                }
            }
            m_IndexedSprites = list;
            m_SpritesByName = byName;
            m_DuplicateSpritesByName = duplicates;
            m_SpriteSet = set;
        }

        void ResetSpriteCache()
        {
            m_Sprites = null;
            m_IndexedSprites = null;
            m_SpritesByName = null;
            m_DuplicateSpritesByName = null;
            m_SpriteSet = null;
        }

        List<Sprite> Sprites()
        {
            var packed = SpriteAtlasPacking.PackedSprites(this);
            if (packed != null) return packed;
            if (m_SerializedBundleSprites != null && m_SerializedBundleSprites.Count > 0)
                return m_SerializedBundleSprites;
            if (m_Sprites != null) return m_Sprites;
            if (!IsPersistentAsset || m_SerializedPackedSprites.Count == 0)
                return s_EmptySprites;
            var found = new List<Sprite>(m_SerializedPackedSprites.Count);
            foreach (var r in m_SerializedPackedSprites)
            {
                if (string.IsNullOrEmpty(r.Guid) || r.FileId == 0) continue;
                if (AssetDatabaseRuntime.Load(r.Guid, r.FileId, typeof(Sprite)) is Sprite s)
                    found.Add(s);
            }
            return m_Sprites = found;
        }

        static readonly List<Sprite> s_EmptySprites = new List<Sprite>();

        internal IReadOnlyList<ObjectRef> SerializedPackedSprites => m_SerializedPackedSprites;
        internal bool PackedDataModified => m_PackedDataModified;

        internal void ApplyPackedSprites(List<ObjectRef> refs, List<string> names, bool markModified)
        {
            m_SerializedPackedSprites.Clear();
            if (refs != null) m_SerializedPackedSprites.AddRange(refs);
            m_SerializedPackedSpriteNames.Clear();
            if (names != null) m_SerializedPackedSpriteNames.AddRange(names);
            if (markModified) m_PackedDataModified = true;
            ResetSpriteCache();
        }

        internal void ClearPackedDataModified() => m_PackedDataModified = false;

        internal void InvalidateCachedSprites() => ResetSpriteCache();

        internal YText ToPackedRenderDataKeysYText()
        {
            var seq = YText.Seq(flow: m_SerializedPackedSprites.Count == 0);
            for (int i = 0; i < m_SerializedPackedSprites.Count; i++)
            {
                var r = m_SerializedPackedSprites[i];
                var entry = YText.Map();
                entry.Set(r.Guid ?? "", YText.Scalar(r.FileId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                seq.Items.Add(entry);
            }
            return seq;
        }

        internal YText ToPackedSpritesYText()
        {
            var seq = YText.Seq(flow: m_SerializedPackedSprites.Count == 0);
            for (int i = 0; i < m_SerializedPackedSprites.Count; i++)
                seq.Items.Add(EditorHooks.Current.FlowValue(UnityYamlWriter.Writer.ReferenceText(m_SerializedPackedSprites[i])));
            return seq;
        }

        internal YText ToPackedSpriteNamesYText()
        {
            var seq = YText.Seq(flow: m_SerializedPackedSpriteNames.Count == 0);
            for (int i = 0; i < m_SerializedPackedSpriteNames.Count; i++)
                seq.Items.Add(YText.Scalar(UnityYamlWriter.Scalar(m_SerializedPackedSpriteNames[i] ?? "")));
            return seq;
        }

        /// <summary>The packables as stored, in order.</summary>
        internal IReadOnlyList<PackableEntry> Packables => m_Packables;

        /// <summary>Whether Add has updated this atlas's packables in memory.</summary>
        internal bool PackablesModified => m_PackablesModified;

        /// <summary>Appends valid packable objects (Texture2D, Sprite, or folder DefaultAsset) in
        /// input order without deduplication, logs warnings for null or invalid entries, and
        /// unconditionally marks the atlas dirty (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/spriteatlaseditor v1add/v2add).</summary>
        internal void AddPackables(Object[] objects)
        {
            if (AddPackableItems(m_Packables, objects, "Sprite Atlas")) ResetSpriteCache();
            m_PackablesModified = true;
            EditorHooks.Current.SetDirty(this);
        }

        internal static bool AddPackableItems(List<PackableEntry> list, Object[] objects, string targetLabel)
        {
            bool added = false;
            if (objects == null) return false;
            for (int i = 0; i < objects.Length; i++)
            {
                var obj = objects[i];
                if (obj == null)
                {
                    Debug.LogWarning($"Attempted to add null object into a {targetLabel}.");
                    continue;
                }
                bool valid = obj is Texture2D || obj is Sprite;
                if (!valid && EditorHooks.Current.IsDefaultAsset(obj))
                {
                    var path = EditorHooks.Current.GetAssetPath(obj);
                    valid = !string.IsNullOrEmpty(path) && EditorHooks.Current.IsValidFolder(path);
                }
                if (!valid)
                {
                    Debug.LogWarning($"Attempted to add invalid object into a {targetLabel}. {obj.name} was a {obj.GetType().Name}. Only Folder, Texture and Sprite are valid.");
                    continue;
                }
                list.Add(new PackableEntry(ResolvePackableRef(obj), obj));
                added = true;
            }
            return added;
        }

        /// <summary>Removes all occurrences of each object in <paramref name="objects"/> by
        /// swapping each matched entry with the last entry (preserving exact object identity,
        /// including destroyed runtime objects, while ignoring null and unmatched inputs with no
        /// warnings), marking the atlas dirty once per element plus once after the loop (matches
        /// the Unity 6000.0.71f1 Editor, tests/projects/spriteatlaseditor v1remove/v2remove).</summary>
        internal void RemovePackables(Object[] objects)
        {
            if (RemovePackableItems(m_Packables, objects, this)) ResetSpriteCache();
            m_PackablesModified = true;
            EditorHooks.Current.SetDirty(this);
        }

        internal static bool RemovePackableItems(List<PackableEntry> list, Object[] objects, Object dirtyTarget)
        {
            bool removed = false;
            if (objects == null) return false;
            for (int i = 0; i < objects.Length; i++)
            {
                var target = objects[i];
                if (!ReferenceEquals(target, null))
                {
                    string targetGuid = null;
                    long targetFileId = 0;
                    bool hasAssetRef = target != null
                        && EditorHooks.Current.TryGetGUIDAndLocalFileIdentifier(target, out targetGuid, out targetFileId)
                        && !string.IsNullOrEmpty(targetGuid);

                    int j = 0;
                    while (j < list.Count)
                    {
                        var entry = list[j];
                        bool matches = (!ReferenceEquals(entry.Live, null) && ReferenceEquals(entry.Live, target))
                            || (hasAssetRef
                                && !string.IsNullOrEmpty(entry.Reference.Guid)
                                && entry.Reference.FileId == targetFileId
                                && string.Equals(entry.Reference.Guid, targetGuid, StringComparison.OrdinalIgnoreCase));
                        if (matches)
                        {
                            int last = list.Count - 1;
                            list[j] = list[last];
                            list.RemoveAt(last);
                            removed = true;
                        }
                        else
                        {
                            j++;
                        }
                    }
                }
                EditorHooks.Current.SetDirty(dirtyTarget);
            }
            return removed;
        }

        internal static ObjectRef ResolvePackableRef(Object obj)
        {
            if (obj != null && EditorHooks.Current.TryGetGUIDAndLocalFileIdentifier(obj, out string guid, out long localId) && !string.IsNullOrEmpty(guid))
                return new ObjectRef(localId, guid, UnityYamlWriter.Writer.IsBuiltinGuid(guid) ? 0 : EditorHooks.Current.IsNativeAsset(obj) ? 2 : 3);
            return default;
        }

        internal YText ToPackablesYText()
        {
            var seq = YText.Seq(flow: m_Packables.Count == 0);
            foreach (var entry in m_Packables)
                seq.Items.Add(EditorHooks.Current.FlowValue(UnityYamlWriter.Writer.ReferenceText(entry.CurrentRef)));
            return seq;
        }

        /// <summary>The master atlas of a variant (null for an atlas without one), re-resolving
        /// its serialized reference if the master asset was reimported.</summary>
        internal SpriteAtlas MasterAtlas
        {
            get
            {
                if (!string.IsNullOrEmpty(m_MasterRef.Guid) && m_MasterRef.FileId != 0
                    && (m_Master == null || !AssetDatabaseRuntime.TryGetLocation(m_Master, out _, out _)))
                {
                    var current = AssetDatabaseRuntime.Load(m_MasterRef.Guid, m_MasterRef.FileId, typeof(SpriteAtlas)) as SpriteAtlas;
                    if (current != null) m_Master = current;
                }
                return m_Master;
            }
        }

        /// <summary>The master atlas reference as stored.</summary>
        internal ObjectRef MasterAtlasRef => m_MasterAtlasModified
            ? (m_Master != null ? ResolveMasterRef(m_Master) : default)
            : m_MasterRef;

        /// <summary>Whether m_MasterAtlas has been updated in memory.</summary>
        internal bool MasterAtlasModified => m_MasterAtlasModified;

        internal static ObjectRef ResolveMasterRef(SpriteAtlas atlas)
        {
            if (atlas != null
                && EditorHooks.Current.TryGetGUIDAndLocalFileIdentifier(atlas, out string guid, out long localId)
                && !string.IsNullOrEmpty(guid))
                return new ObjectRef(atlas.m_FromImporter ? ImportedFileId : localId, guid, atlas.m_FromImporter ? 3 : 2);
            return default;
        }

        /// <summary>Sets the master atlas of a variant atlas; warns and leaves non-variant atlases
        /// unchanged and clean, returns without dirtying when unchanged, clears the master with a
        /// warning on self-assignment or a variant master (preserving tag and marking dirty), copies
        /// the valid master's tag (leaving tag unchanged when cleared), clamps the variant scale to
        /// [0.1, 1], and marks the atlas dirty once (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/spriteatlaseditor v1masteratlas/v2masteratlas, v1wholewritedisabled Scaled).</summary>
        internal void WriteMasterAtlas(SpriteAtlas value)
        {
            if (value == null) value = null;
            if (!m_IsVariant)
            {
                Debug.LogWarning("Cannot set a master to this atlas because it was not set as a variant atlas.");
                return;
            }
            var current = MasterAtlas;
            if (current == value) return;
            m_Master = value;
            m_MasterRef = ResolveMasterRef(value);
            if (ReferenceEquals(m_Master, this))
            {
                Debug.LogWarning("Cannot set itself as the master atlas.");
                m_Master = null;
                m_MasterRef = default;
            }
            else if (m_Master != null && m_Master.m_IsVariant)
            {
                Debug.LogWarning("Cannot set a variant atlas as a master atlas.");
                m_Master = null;
                m_MasterRef = default;
            }
            if (m_Master != null)
            {
                m_Tag = m_Master.tag;
                m_TagModified = true;
            }
            ClampVariantScale();
            m_MasterAtlasModified = true;
            ResetSpriteCache();
            EditorHooks.Current.SetDirty(this);
        }

        /// <summary>The serialized tag string.</summary>
        internal string RawTag => m_Tag;

        /// <summary>Whether m_Tag has been updated in memory.</summary>
        internal bool TagModified => m_TagModified;

        /// <summary>Whether SetIsVariant has updated m_IsVariant in memory.</summary>
        internal bool IsVariantModified => m_IsVariantModified;

        /// <summary>Sets whether this atlas is a variant; no-op when unchanged (does not dirty).
        /// Clearing variant mode clears the master atlas reference and resets the tag to this
        /// atlas's name while preserving packables, variant scale and all settings (matches the
        /// Unity 6000.0.71f1 Editor, tests/projects/spriteatlaseditor v1isvariant/v2isvariant).</summary>
        internal void WriteIsVariant(bool value)
        {
            if (m_IsVariant == value) return;
            m_IsVariant = value;
            m_IsVariantModified = true;
            if (!value)
            {
                m_Master = null;
                m_MasterRef = default;
                m_MasterAtlasModified = true;
                m_Tag = name;
                m_TagModified = true;
            }
            ResetSpriteCache();
            EditorHooks.Current.SetDirty(this);
        }

        /// <summary>The variant scale multiplier (default 1 when omitted or on a new atlas).</summary>
        internal float VariantScale => EditorHooks.Current.GetSpriteAtlasVariantScale(this);

        /// <summary>A variant scale within [0.1, 1] (NaN stays NaN).</summary>
        internal static float ClampVariantScaleValue(float value) =>
            value < MinVariantScale ? MinVariantScale : value > MaxVariantScale ? MaxVariantScale : value;

        /// <summary>Takes a variant's master's tag (as packing a variant does); false when it had it.</summary>
        internal bool TakeMasterTag()
        {
            var master = m_IsVariant ? MasterAtlas : null;
            if (master == null || ReferenceEquals(master, this) || m_Tag == master.tag) return false;
            m_Tag = master.tag;
            m_TagModified = true;
            return true;
        }

        /// <summary>Clamps the stored variant scale to [0.1, 1]; true when it changed.</summary>
        internal bool ClampVariantScale() => EditorHooks.Current.ClampSpriteAtlasVariantScale(this);

        /// <summary>Whether the atlas was imported from a V2 `.spriteatlasv2` asset rather than a
        /// V1 native `.spriteatlas` file.</summary>
        internal bool IsFromImporter => m_FromImporter;

        /// <summary>Whether builds include the atlas ("Include in Build").</summary>
        internal bool IncludeInBuild => EditorHooks.Current.GetSpriteAtlasIncludeInBuild(this);

        /// <summary>Set while SpriteAtlasImporter imports an atlas again (ImportAsset, a master's
        /// reimport), as opposed to its first load.</summary>
        [ThreadStatic] internal static bool s_Reimporting;

        /// <summary>Takes a V2 atlas's settings from its importer's `.meta` as the atlas is imported.</summary>
        internal void Import(string guid) => EditorHooks.Current.ImportSpriteAtlasEditorSettings(this, guid);

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_Packables.Clear();
            var data = body.Get("m_ImporterData") ?? body.Get("m_EditorData");
            foreach (var packable in data?.Get("packables")?.Seq() ?? Array.Empty<YNode>())
                m_Packables.Add(new PackableEntry(packable.AsRef(), null));
            m_PackablesModified = false;
            m_FromImporter = body.Get("m_ImporterData") != null;
            EditorHooks.Current.ReadSpriteAtlasEditorSettings(this, data, m_FromImporter);
            m_IsVariant = body.Bool("m_IsVariant");
            m_IsVariantModified = false;
            m_Tag = body.Str("m_Tag", null);
            m_TagModified = false;
            var master = body.Ref("m_MasterAtlas");
            m_MasterRef = master;
            m_Master = master.FileId != 0 ? resolver.Resolve(master, typeof(SpriteAtlas)) as SpriteAtlas : null;
            m_MasterAtlasModified = false;
            if (string.IsNullOrEmpty(m_Tag) && m_IsVariant && m_Master != null)
                m_Tag = m_Master.tag;
            m_SerializedPackedSprites.Clear();
            foreach (var packedSprite in body.Get("m_PackedSprites")?.Seq() ?? Array.Empty<YNode>())
                m_SerializedPackedSprites.Add(packedSprite.AsRef());
            m_SerializedPackedSpriteNames.Clear();
            foreach (var packedName in body.Get("m_PackedSpriteNamesToIndex")?.Seq() ?? Array.Empty<YNode>())
                m_SerializedPackedSpriteNames.Add(packedName.Scalar ?? "");
            m_SerializedRenderDataMap = null;
            if (body.Get("m_RenderDataMap") is YNode rdmNode && rdmNode.Kind == YKind.Seq && rdmNode.Count > 0 && resolver != null)
            {
                var rdMap = new Dictionary<(string Guid, long InternalId), SerializedRenderData>(rdmNode.Count);
                foreach (var item in rdmNode.Items)
                {
                    if (item == null || item.Kind != YKind.Map) continue;
                    if (!Sprite.TryReadRenderDataKey(item.Get("first"), out var rdKey)) continue;
                    var sec = item.Get("second");
                    if (sec == null || sec.Kind != YKind.Map) continue;
                    var texRef = sec.Ref("texture");
                    if (texRef.IsNull) continue;
                    if (resolver.Resolve(texRef, typeof(Texture2D)) is not Texture2D pageTex) continue;
                    var trNode = sec.Get("textureRect");
                    var tr = trNode != null
                        ? new Rect(trNode.Float("x"), trNode.Float("y"), trNode.Float("width"), trNode.Float("height"))
                        : new Rect(0f, 0f, pageTex.width, pageTex.height);
                    var troNode = sec.Get("textureRectOffset");
                    var tro = troNode != null ? new Vector2(troNode.Float("x"), troNode.Float("y")) : Vector2.zero;
                    var uvNode = sec.Get("uvTransform");
                    var uv = uvNode != null
                        ? new Vector4(uvNode.Float("x"), uvNode.Float("y"), uvNode.Float("z"), uvNode.Float("w"))
                        : new Vector4(100f, 0f, 100f, 0f);
                    float downscale = sec.Float("downscaleMultiplier", 1f);
                    int settingsRaw = sec.Int("settingsRaw");
                    SecondarySpriteTexture[] secTex = null;
                    if (sec.Get("secondaryTextures") is YNode stNode && stNode.Kind == YKind.Seq && stNode.Count > 0)
                    {
                        secTex = new SecondarySpriteTexture[stNode.Count];
                        for (int i = 0; i < stNode.Count; i++)
                        {
                            var st = stNode.Items[i];
                            var stRef = st.Ref("texture");
                            secTex[i] = new SecondarySpriteTexture
                            {
                                name = st.Str("name"),
                                texture = stRef.IsNull ? null : resolver.Resolve(stRef, typeof(Texture2D)) as Texture2D,
                            };
                        }
                    }
                    rdMap[rdKey] = new SerializedRenderData
                    {
                        Texture = pageTex,
                        TextureRect = tr,
                        TextureRectOffset = tro,
                        UvTransform = uv,
                        DownscaleMultiplier = downscale > 0f ? downscale : 1f,
                        SettingsRaw = settingsRaw,
                        SecondaryTextures = secTex,
                    };
                }
                if (rdMap.Count > 0) m_SerializedRenderDataMap = rdMap;
            }
            m_SerializedBundleSprites = null;
            if (m_SerializedRenderDataMap != null && m_SerializedPackedSprites.Count > 0 && resolver != null)
            {
                var resolved = new List<Sprite>(m_SerializedPackedSprites.Count);
                for (int i = 0; i < m_SerializedPackedSprites.Count; i++)
                {
                    var r = m_SerializedPackedSprites[i];
                    if (r.IsNull) continue;
                    if (resolver.Resolve(r, typeof(Sprite)) is Sprite s)
                    {
                        if (s.m_SerializedRenderDataKey is { } sKey && s.texture == null)
                            TryBindSerializedSprite(s, sKey);
                        resolved.Add(s);
                    }
                }
                if (resolved.Count > 0) m_SerializedBundleSprites = resolved;
            }
            m_PackedDataModified = false;
            ResetSpriteCache();
            EditorHooks.Current.ClearDirty(this);
        }
    }
}
