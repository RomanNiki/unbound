using System;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using Unbound.Runtime;
using Object = UnityEngine.Object;

namespace UnityEngine.U2D
{
    /// <summary>
    /// The sprite atlases the project's Sprite Packer mode packs for Play mode, as the Unity
    /// 6000.0.71f1 Editor packs them before it enters Play mode (tests/projects/spriteatlas): in Play
    /// mode an imported sprite of a packed atlas draws and reports from the atlas's page texture.
    /// The sprites of an atlas that is not included in builds bind late: they have no texture until
    /// an <see cref="SpriteAtlasManager.atlasRequested"/> listener registers the atlas. Outside
    /// Play mode sprites stay unpacked, as in the Editor.
    /// </summary>
    internal static class SpriteAtlasPacking
    {
        /// <summary>A page texture; its sprites' rects and UVs refer to the UV size (a variant's
        /// master's page size).</summary>
        sealed class Page
        {
            public string Key, Name;
            public int Width, Height, UvWidth, UvHeight;
            public Texture2D Texture;
            /// <summary>The secondary pages (the sprites' secondary textures laid out as this page),
            /// by the shader property they bind.</summary>
            public Page[] Secondary = Array.Empty<Page>();
            public string Property;
        }

        sealed class Atlas
        {
            public string Guid, Name, Tag, Master;
            public bool IncludeInBuild, Tight, Registered;
            /// <summary>Every sprite of its packables was packed (see <see cref="StorablePack"/>).</summary>
            public bool Complete = true;
            public float Scale = 1f;
            public Page[] Pages;
            public List<Binding> Sprites = new List<Binding>();
            public Dictionary<(string, long), Binding> ByKey = new Dictionary<(string, long), Binding>();
            /// <summary>First binding in packed order for each sprite name (O(1) GetSprite lookup).</summary>
            public Dictionary<string, Binding> ByName;
            /// <summary>Extra bindings for duplicate sprite names, allocated only when collisions occur.</summary>
            public Dictionary<string, List<Binding>> DuplicatesByName;
            /// <summary>True if any packed binding had an empty name, falling back to loaded Sprite.name.</summary>
            public bool HasEmptyBindingName;
            /// <summary>The loaded sprites in GetSprites order, once asked for.</summary>
            public List<Sprite> Loaded;
        }

        sealed class Binding
        {
            public Atlas Atlas;
            public string Texture;
            public long FileId;
            public string Name;
            public int Page, Rotation;
            public Rect Rect;
            public Vector4 UvTransform;
            /// <summary>The properties of the sprite's secondary textures its page's secondary pages hold.</summary>
            public IReadOnlyList<string> Secondary = Array.Empty<string>();
        }

        static Dictionary<(string, long), List<Binding>> s_BuiltInBySprite;
        static Dictionary<(string, long), List<Binding>> s_ExcludedBySprite;
        static Dictionary<string, Atlas> s_Atlases;
        static bool s_IndexLoaded;
        static bool s_PlayModeV1Packed;
        static Dictionary<string, bool> s_IndexedAtlases;
        static Dictionary<string, string> s_IndexedMasters;
        static Dictionary<string, List<string>> s_IndexedByTexture;
        static Dictionary<string, List<string>> s_IndexedTexturesByAtlas;
        static List<string> s_IndexedV1Guids;
        static readonly HashSet<string> s_FailedGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, List<Atlas>> s_RegisteredByTag = new Dictionary<string, List<Atlas>>(StringComparer.Ordinal);
        /// <summary>The build target each atlas in <see cref="s_Atlases"/> was last packed for.</summary>
        static readonly Dictionary<string, int> s_PackedTargets = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Atlases already packed by Play-mode startup packing.</summary>
        static readonly HashSet<string> s_PlayModePacked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>A sprite larger than its atlas's page cancelled the packing: every atlas is
        /// empty (measured: tests/projects/spriteatlas set `over`).</summary>
        static bool s_Cancelled;
        /// <summary>Late-binding sprites waiting for an atlas with one tag, each once, in the order
        /// they started waiting.</summary>
        sealed class Waiting
        {
            internal readonly List<Sprite> Sprites = new List<Sprite>();
            readonly HashSet<Sprite> m_Added = new HashSet<Sprite>(ReferenceEqualityComparer.Instance);

            internal void Add(Sprite sprite)
            {
                if (m_Added.Add(sprite)) Sprites.Add(sprite);
            }

            internal void RemoveDestroyed()
            {
                for (int i = Sprites.Count - 1; i >= 0; i--)
                {
                    var s = Sprites[i];
                    if (s == null || s.m_Destroyed)
                    {
                        m_Added.Remove(s);
                        Sprites.RemoveAt(i);
                    }
                }
            }

            internal void RemoveDestroyedOrTexture(string textureGuid)
            {
                for (int i = Sprites.Count - 1; i >= 0; i--)
                {
                    var s = Sprites[i];
                    if (s == null || s.m_Destroyed
                        || (s.m_AtlasBinding is (string tex, _) && string.Equals(tex, textureGuid, StringComparison.OrdinalIgnoreCase)))
                    {
                        m_Added.Remove(s);
                        Sprites.RemoveAt(i);
                    }
                }
            }
        }

        /// <summary>Late-binding sprites waiting for their atlas, by atlas tag.</summary>
        static readonly Dictionary<string, Waiting> s_Waiting = new Dictionary<string, Waiting>(StringComparer.Ordinal);
        /// <summary>Serialized AssetBundle atlases (with `m_RenderDataMap`) registered via
        /// <see cref="SpriteAtlasManager"/>, keyed by tag/name.</summary>
        static readonly Dictionary<string, List<SpriteAtlas>> s_RegisteredSerializedByTag = new Dictionary<string, List<SpriteAtlas>>(StringComparer.Ordinal);
        /// <summary>Serialized AssetBundle sprites waiting for a late-bound atlas by tag.</summary>
        static readonly Dictionary<string, Waiting> s_WaitingSerialized = new Dictionary<string, Waiting>(StringComparer.Ordinal);
        static readonly List<string> s_Requests = new List<string>();
        static readonly List<Sprite> s_None = new List<Sprite>();

        sealed class IndexJson
        {
            public List<IndexAtlasJson> Atlases { get; set; }
        }

        sealed class IndexAtlasJson
        {
            public string Guid { get; set; }
            public bool IsV1 { get; set; }
            public string Master { get; set; }
            public List<string> Textures { get; set; }
        }

        sealed class Json
        {
            public string Cancelled { get; set; }
            public List<AtlasJson> Atlases { get; set; }
        }

        sealed class AtlasJson
        {
            public string Guid { get; set; }
            public string Name { get; set; }
            public string Tag { get; set; }
            public bool IncludeInBuild { get; set; }
            public bool Tight { get; set; }
            /// <summary>Absent counts as incomplete: such a pack is never stored.</summary>
            public bool Complete { get; set; }
            public string Master { get; set; }
            public float Scale { get; set; }
            public List<PageJson> Pages { get; set; }
            public List<SpriteJson> Sprites { get; set; }
        }

        sealed class PageJson
        {
            public string Key { get; set; }
            public string Name { get; set; }
            public int Width { get; set; }
            public int Height { get; set; }
            public int UvWidth { get; set; }
            public int UvHeight { get; set; }
            public List<SecondaryJson> Secondary { get; set; }
        }

        sealed class SecondaryJson
        {
            public string Property { get; set; }
            public string Key { get; set; }
            public string Name { get; set; }
        }

        sealed class SpriteJson
        {
            public string Texture { get; set; }
            public long FileId { get; set; }
            public string Name { get; set; }
            public int Page { get; set; }
            public float[] Rect { get; set; }
            public float[] UvTransform { get; set; }
            public int Rotation { get; set; }
            /// <summary>The properties of the sprite's secondary textures its page's secondary pages hold.</summary>
            public List<string> Secondary { get; set; }
        }

        static readonly JsonSerializerOptions s_Options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        /// <summary>Whether sprites bind to packed atlases now: in Play mode, with the native side up.</summary>
        static bool Active => Application.isPlaying && Native.IsReady;

        /// <summary>Invalidates the cached YAML/meta atlas membership index so subsequent lazy
        /// packing queries pick up newly imported, edited, or refreshed atlases and folders.</summary>
        internal static void InvalidateIndex()
        {
            s_IndexLoaded = false;
            s_IndexedAtlases = null;
            s_IndexedMasters = null;
            s_IndexedByTexture = null;
            s_IndexedTexturesByAtlas = null;
            s_IndexedV1Guids = null;
            s_FailedGuids.Clear();
        }

        /// <summary>Drops cached <see cref="Sprite"/> references for a reimported texture or atlas
        /// GUID so subsequent lookups reload fresh assets and never retain destroyed objects.</summary>
        internal static void ClearSpriteReferences(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return;
            if (s_Atlases != null)
            {
                if (s_Atlases.TryGetValue(guid, out var direct))
                    direct.Loaded = null;
                foreach (var atlas in s_Atlases.Values)
                {
                    if (atlas.Loaded == null) continue;
                    for (int i = 0; i < atlas.Sprites.Count; i++)
                    {
                        if (string.Equals(atlas.Sprites[i].Texture, guid, StringComparison.OrdinalIgnoreCase))
                        {
                            atlas.Loaded = null;
                            break;
                        }
                    }
                }
            }
            if (s_Waiting.Count > 0)
            {
                foreach (var waiting in s_Waiting.Values)
                    waiting.RemoveDestroyedOrTexture(guid);
            }
        }

        /// <summary>Drops all cached <see cref="Sprite"/> references across domain reloads so
        /// evicted sprites (which may reference collectible domain ScriptableObjects) can never
        /// pin an unloading <c>AssemblyLoadContext</c>.</summary>
        internal static void ClearAllSpriteReferences()
        {
            if (s_Atlases != null)
                foreach (var atlas in s_Atlases.Values)
                    atlas.Loaded = null;
            if (s_Waiting.Count > 0)
            {
                foreach (var waiting in s_Waiting.Values)
                    waiting.RemoveDestroyed();
            }
            if (s_WaitingSerialized.Count > 0)
            {
                foreach (var waiting in s_WaitingSerialized.Values)
                    waiting.RemoveDestroyed();
            }
            s_RegisteredSerializedByTag.Clear();
        }

        /// <summary>Loads the lightweight YAML/meta atlas membership index from the native side
        /// without packing any atlas pages.</summary>
        static void EnsureIndex()
        {
            if (s_IndexLoaded) return;
            s_IndexLoaded = true;
            s_BuiltInBySprite ??= new Dictionary<(string, long), List<Binding>>();
            s_ExcludedBySprite ??= new Dictionary<(string, long), List<Binding>>();
            s_Atlases ??= new Dictionary<string, Atlas>(StringComparer.OrdinalIgnoreCase);
            s_IndexedAtlases = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            s_IndexedMasters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            s_IndexedByTexture = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            s_IndexedTexturesByAtlas = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            s_IndexedV1Guids = new List<string>();
            if (ProjectInfo.IsStandalonePlayer) return;
            var index = JsonSerializer.Deserialize<IndexJson>(Native.Call("sprite-atlases-index", "{}"), s_Options);
            if (index?.Atlases == null) return;
            foreach (var a in index.Atlases)
            {
                if (string.IsNullOrEmpty(a.Guid)) continue;
                s_IndexedAtlases[a.Guid] = a.IsV1;
                if (!string.IsNullOrEmpty(a.Master)) s_IndexedMasters[a.Guid] = a.Master;
                if (a.IsV1) s_IndexedV1Guids.Add(a.Guid);
                if (a.Textures == null) continue;
                s_IndexedTexturesByAtlas[a.Guid] = a.Textures;
                for (int i = 0; i < a.Textures.Count; i++)
                {
                    var tex = a.Textures[i];
                    if (string.IsNullOrEmpty(tex)) continue;
                    if (!s_IndexedByTexture.TryGetValue(tex, out var list))
                        s_IndexedByTexture[tex] = list = new List<string>(1);
                    if (!list.Contains(a.Guid)) list.Add(a.Guid);
                }
            }
        }

        /// <summary>Packs only the requested indexed Play-mode atlases (and any variant masters)
        /// that are not already loaded in <see cref="s_Atlases"/>.</summary>
        static void EnsurePacked(IReadOnlyList<string> guids)
        {
            EnsureIndex();
            if (s_Cancelled || guids == null || guids.Count == 0) return;
            List<string> missing = null;
            HashSet<string> queued = null;
            for (int i = 0; i < guids.Count; i++)
            {
                var g = guids[i];
                if (string.IsNullOrEmpty(g) || !s_IndexedAtlases.ContainsKey(g)) continue;
                if (s_IndexedMasters.TryGetValue(g, out var master)
                    && s_IndexedAtlases.ContainsKey(master)
                    && !s_Atlases.ContainsKey(master)
                    && !s_FailedGuids.Contains(master))
                {
                    queued ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (queued.Add(master)) (missing ??= new List<string>(2)).Add(master);
                }
                if (!s_Atlases.ContainsKey(g) && !s_FailedGuids.Contains(g))
                {
                    queued ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (queued.Add(g)) (missing ??= new List<string>(2)).Add(g);
                }
            }
            if (missing == null || missing.Count == 0) return;
            var payload = JsonSerializer.Serialize(new { guids = missing }, s_Options);
            var json = JsonSerializer.Deserialize<Json>(Native.Call("sprite-atlases-ensure", payload), s_Options);
            if (json?.Cancelled != null)
            {
                s_Cancelled = true;
                s_Atlases.Clear();
                s_BuiltInBySprite.Clear();
                s_ExcludedBySprite.Clear();
                return;
            }
            List<Atlas> newlyAdded = null;
            var activeTarget = EditorHooks.Current.ActiveBuildTarget;
            if (json?.Atlases != null)
            {
                foreach (var a in json.Atlases)
                {
                    if (string.IsNullOrEmpty(a.Guid)) continue;
                    s_FailedGuids.Remove(a.Guid);
                    if (s_Atlases.ContainsKey(a.Guid)) continue;
                    var atlas = BuildAtlas(a);
                    s_Atlases[a.Guid] = atlas;
                    s_PackedTargets[a.Guid] = activeTarget;
                    s_PlayModePacked.Add(a.Guid);
                    (newlyAdded ??= new List<Atlas>(json.Atlases.Count)).Add(atlas);
                }
            }
            for (int i = 0; i < missing.Count; i++)
                if (!s_Atlases.ContainsKey(missing[i]))
                    s_FailedGuids.Add(missing[i]);
            if (newlyAdded != null) AddAtlasesToSpriteTables(newlyAdded);
        }

        static void EnsureAtlasPacked(SpriteAtlas spriteAtlas)
        {
            EnsureIndex();
            if (s_Cancelled || spriteAtlas == null) return;
            if (!AssetDatabaseRuntime.TryGetLocation(spriteAtlas, out var guid, out _) || string.IsNullOrEmpty(guid))
                return;
            if (s_IndexedAtlases.ContainsKey(guid) && !s_Atlases.ContainsKey(guid) && !s_FailedGuids.Contains(guid))
                EnsurePacked(new[] { guid });
        }

        /// <summary>Incrementally inserts newly packed Play-mode atlases into the per-sprite lookup
        /// tables without clearing and re-scanning all previously packed atlases (O(new sprites)
        /// instead of O(total atlases * total sprites)).</summary>
        static void AddAtlasesToSpriteTables(List<Atlas> newlyAdded)
        {
            s_BuiltInBySprite ??= new Dictionary<(string, long), List<Binding>>();
            s_ExcludedBySprite ??= new Dictionary<(string, long), List<Binding>>();
            // Keep variant tags synced with their master atlas tag (master may have arrived now).
            foreach (var atlas in s_Atlases.Values)
                if (atlas.Master != null && s_Atlases.TryGetValue(atlas.Master, out var master) && !string.IsNullOrEmpty(master.Tag))
                    atlas.Tag = master.Tag;
            bool playModePacking = EditorHooks.Current.IsPlayModeAtlasPackingActive;
            for (int a = 0; a < newlyAdded.Count; a++)
            {
                var atlas = newlyAdded[a];
                if (!playModePacking && !s_PlayModePacked.Contains(atlas.Guid)) continue;
                var target = atlas.IncludeInBuild ? s_BuiltInBySprite : s_ExcludedBySprite;
                for (int i = 0; i < atlas.Sprites.Count; i++)
                {
                    var binding = atlas.Sprites[i];
                    var key = (binding.Texture, binding.FileId);
                    if (!target.TryGetValue(key, out var list))
                        target[key] = list = new List<Binding>(1);
                    list.Add(binding);
                    if (atlas.IncludeInBuild && list.Count > 1)
                        list.Sort(CompareBuiltInBinding);
                }
            }
        }

        /// <summary>Rebuilds the per-sprite built-in and excluded atlas lookup tables from
        /// <see cref="s_Atlases"/>. Which of several built-in (<c>IncludeInBuild == true</c>) atlases
        /// a sprite binds to Unity leaves open (the Manual: it chooses at random between a master and
        /// its variant); Unbound sorts them deterministically, masters before variants, then by the
        /// GUID's four nibble-reversed 32-bit words, which agrees with every case of
        /// tests/projects/spriteatlasmultibind (asset path order agrees with them too).</summary>
        static void RebuildSpriteTables()
        {
            s_BuiltInBySprite ??= new Dictionary<(string, long), List<Binding>>();
            s_ExcludedBySprite ??= new Dictionary<(string, long), List<Binding>>();
            s_BuiltInBySprite.Clear();
            s_ExcludedBySprite.Clear();
            if (s_Atlases == null) return;
            // A variant atlas shares its master's tag (V2 .spriteatlasv2 omits m_Tag, so resolve
            // it from the master atlas here as SpriteAtlas.ReadSerialized does).
            foreach (var atlas in s_Atlases.Values)
                if (atlas.Master != null && s_Atlases.TryGetValue(atlas.Master, out var master) && !string.IsNullOrEmpty(master.Tag))
                    atlas.Tag = master.Tag;
            // Sprites bind only to atlases packed for Play mode: what SpriteAtlasUtility packs
            // outside the Play-mode packing modes leaves sprites loaded later, a reimported texture's
            // too, on their own textures (matches the Unity 6000.0.71f1 Editor,
            // tests/projects/spriteatlaspack afterPack.lateLoadedSprite). The mode is read when the
            // tables are built.
            bool playModePacking = EditorHooks.Current.IsPlayModeAtlasPackingActive;
            foreach (var atlas in s_Atlases.Values)
            {
                if (!playModePacking && !s_PlayModePacked.Contains(atlas.Guid)) continue;
                var target = atlas.IncludeInBuild ? s_BuiltInBySprite : s_ExcludedBySprite;
                for (int i = 0; i < atlas.Sprites.Count; i++)
                {
                    var binding = atlas.Sprites[i];
                    var key = (binding.Texture, binding.FileId);
                    if (!target.TryGetValue(key, out var list))
                        target[key] = list = new List<Binding>(1);
                    list.Add(binding);
                }
            }
            foreach (var list in s_BuiltInBySprite.Values)
                if (list.Count > 1) list.Sort(CompareBuiltInBinding);
        }

        static int CompareBuiltInBinding(Binding a, Binding b) =>
            CompareBuiltInAtlas(a.Atlas.Master != null, a.Atlas.Guid, b.Atlas.Master != null, b.Atlas.Guid);

        /// <summary>Unbound's order among several <c>Include in Build</c> atlases holding the same
        /// sprite: master (<c>false</c>) before variant (<c>true</c>), then ascending by the GUID's
        /// four 32-bit words (see <see cref="RebuildSpriteTables"/>; Unity leaves the order open).</summary>
        internal static int CompareBuiltInAtlas(bool aIsVariant, string aGuid, bool bIsVariant, string bGuid)
        {
            int byVariant = (aIsVariant ? 1 : 0).CompareTo(bIsVariant ? 1 : 0);
            if (byVariant != 0) return byVariant;
            return CompareUnityGuid(aGuid, bGuid);
        }

        /// <summary>Compares two 32-hex-digit Unity asset GUID strings in Unity's four unsigned
        /// 32-bit word order, falling back to ordinal case-insensitive comparison for non-GUID strings.</summary>
        internal static int CompareUnityGuid(string a, string b)
        {
            if (AssetGuid.TryParseWords(a, out var ga) && AssetGuid.TryParseWords(b, out var gb))
                return ga.CompareTo(gb);
            return StringComparer.OrdinalIgnoreCase.Compare(a, b);
        }

        static Atlas BuildAtlas(AtlasJson a)
        {
            var atlas = new Atlas
            {
                Guid = a.Guid, Name = a.Name, Tag = a.Tag, Master = a.Master,
                IncludeInBuild = a.IncludeInBuild, Tight = a.Tight, Complete = a.Complete, Scale = a.Scale,
                Pages = a.Pages.ConvertAll(p => new Page
                {
                    Key = p.Key, Name = p.Name, Width = p.Width, Height = p.Height, UvWidth = p.UvWidth, UvHeight = p.UvHeight,
                    Secondary = p.Secondary?.ConvertAll(q => new Page { Key = q.Key, Name = q.Name, Property = q.Property, Width = p.Width, Height = p.Height }).ToArray()
                        ?? Array.Empty<Page>(),
                }).ToArray(),
            };
            var spriteCount = a.Sprites?.Count ?? 0;
            atlas.Sprites = new List<Binding>(spriteCount);
            atlas.ByKey = new Dictionary<(string, long), Binding>(spriteCount);
            atlas.ByName = new Dictionary<string, Binding>(spriteCount, StringComparer.Ordinal);
            if (a.Sprites != null)
            {
                foreach (var s in a.Sprites)
                {
                    var texLower = (s.Texture ?? "").ToLowerInvariant();
                    var spriteName = s.Name ?? "";
                    if (spriteName.Length == 0) atlas.HasEmptyBindingName = true;
                    var binding = new Binding
                    {
                        Atlas = atlas, Texture = texLower, FileId = s.FileId, Name = spriteName, Page = s.Page, Rotation = s.Rotation,
                        Rect = new Rect(s.Rect[0], s.Rect[1], s.Rect[2], s.Rect[3]),
                        Secondary = (IReadOnlyList<string>)s.Secondary ?? Array.Empty<string>(),
                        UvTransform = new Vector4(s.UvTransform[0], s.UvTransform[1], s.UvTransform[2], s.UvTransform[3]),
                    };
                    atlas.Sprites.Add(binding);
                    atlas.ByKey[(texLower, s.FileId)] = binding;
                    if (spriteName.Length > 0 && !atlas.ByName.TryAdd(spriteName, binding))
                    {
                        atlas.DuplicatesByName ??= new Dictionary<string, List<Binding>>(StringComparer.Ordinal);
                        if (!atlas.DuplicatesByName.TryGetValue(spriteName, out var extra))
                            atlas.DuplicatesByName[spriteName] = extra = new List<Binding>(1);
                        extra.Add(binding);
                    }
                }
            }
            return atlas;
        }

        static Texture2D PageTexture(Page page)
        {
            if (page.Texture != null) return page.Texture;
            ulong handle = RenderHandles.Next();
            if (!Native.ImportTexture(handle, page.Key, out var imported))
                throw new InvalidOperationException($"the sprite atlas page {page.Name} could not be imported");
            // The page key stands for its GUID: readable pages read their texels by it.
            page.Texture = Texture2D.FromImport(handle, page.Key, page.Name, imported);
            return page.Texture;
        }

        static void Bind(Sprite sprite, Binding binding, bool reportAsPacked = true)
        {
            var page = binding.Atlas.Pages[binding.Page];
            sprite.BindAtlas(PageTexture(page), binding.Rect, binding.UvTransform,
                binding.Atlas.Tight ? SpritePackingMode.Tight : SpritePackingMode.Rectangle, (SpritePackingRotation)binding.Rotation,
                new Vector2(page.UvWidth, page.UvHeight), binding.Atlas.Scale, reportAsPacked);
            // The sprite's packed secondary textures become the page's secondary pages of the same
            // properties (matches the Unity 6000.0.71f1 Editor, tests/projects/spriteatlassecondary).
            if (binding.Secondary.Count == 0)
            {
                sprite.BindAtlasSecondary(Array.Empty<string>(), null);
            }
            else
            {
                sprite.BindAtlasSecondary(binding.Secondary, property =>
                {
                    foreach (var secondary in page.Secondary)
                        if (secondary.Property == property) return PageTexture(secondary);
                    return null;
                });
            }
        }

        /// <summary>Binds an imported sprite (its texture's GUID and its file id) to its packed atlas
        /// in Play mode (matches the Unity 6000.0.71f1 Editor, tests/projects/spriteatlas and
        /// tests/projects/spriteatlasmultibind).</summary>
        internal static void Apply(Sprite sprite, string textureGuid, long fileId)
        {
            if (!Active) return;
            EnsureIndex();
            if (s_Cancelled) return;
            var texLower = textureGuid.ToLowerInvariant();
            if (s_IndexedByTexture.TryGetValue(texLower, out var candidateAtlases))
            {
                EnsurePacked(candidateAtlases);
                if (s_Cancelled) return;
            }
            var key = (texLower, fileId);
            if (s_BuiltInBySprite.TryGetValue(key, out var builtIn) && builtIn.Count > 0)
            {
                sprite.m_AtlasBinding = key;
                if (builtIn.Count > 1)
                    Debug.LogWarning($"Sprite {sprite.name} matches more than one built-in atlases. Default to use the first available atlas.");
                Bind(sprite, builtIn[0]);
                return;
            }
            if (!s_ExcludedBySprite.TryGetValue(key, out var excluded) || excluded.Count == 0) return;
            sprite.m_AtlasBinding = key;

            var tags = new List<string>(excluded.Count);
            for (int i = 0; i < excluded.Count; i++)
            {
                var tag = excluded[i].Atlas.Tag;
                if (!string.IsNullOrEmpty(tag) && !tags.Contains(tag)) tags.Add(tag);
            }
            tags.Sort(StringComparer.Ordinal);

            // If one or more matching atlases were already registered via SpriteAtlasManager, bind now.
            List<Binding> registeredMatches = null;
            for (int i = 0; i < tags.Count; i++)
            {
                if (!s_RegisteredByTag.TryGetValue(tags[i], out var registered)) continue;
                for (int j = 0; j < registered.Count; j++)
                {
                    if (registered[j].ByKey.TryGetValue(key, out var regBinding))
                    {
                        registeredMatches ??= new List<Binding>(1);
                        if (!registeredMatches.Contains(regBinding)) registeredMatches.Add(regBinding);
                    }
                }
            }
            if (registeredMatches != null && registeredMatches.Count > 0)
            {
                // Which of several registered atlases a sprite loaded after their registration takes,
                // and what the Editor logs then, is unmeasured: Unbound takes the first by tag order.
                Bind(sprite, registeredMatches[0]);
                return;
            }

            // Late binding: no texture until an atlas for one of its tags is registered.
            sprite.UnbindTexture();
            for (int i = 0; i < tags.Count; i++)
            {
                var tag = tags[i];
                if (!s_Waiting.TryGetValue(tag, out var waiting))
                    s_Waiting[tag] = waiting = new Waiting();
                waiting.Add(sprite);
                if (!s_Requests.Contains(tag)) s_Requests.Add(tag);
            }
        }

        /// <summary>Asks the listeners for the atlases late-binding sprites wait for, in ordinal tag
        /// order (PlayerLoop EarlyUpdate.SpriteAtlasManagerUpdate).</summary>
        internal static void DispatchRequests()
        {
            if (s_Requests.Count == 0) return;
            s_Requests.Sort(StringComparer.Ordinal);
            var tags = s_Requests.ToArray();
            s_Requests.Clear();
            foreach (var tag in tags)
                if (!SpriteAtlasManager.RequestAtlas(tag))
                    Debug.LogWarning($"SpriteAtlasManager.atlasRequested wasn't listened to while {tag} requested.");
        }

        /// <summary>Binds a serialized AssetBundle sprite against an already-registered
        /// <see cref="SpriteAtlas"/> if available, or enqueues a late-binding request on
        /// <see cref="SpriteAtlasManager.atlasRequested"/> for its atlas tag(s).</summary>
        internal static void BindOrQueueSerializedSprite(Sprite sprite, (string Guid, long InternalId) key, string[] tags)
        {
            if (sprite == null || tags == null || tags.Length == 0) return;
            for (int i = 0; i < tags.Length; i++)
            {
                var tag = tags[i];
                if (string.IsNullOrEmpty(tag)) continue;
                if (s_RegisteredSerializedByTag.TryGetValue(tag, out var registered))
                {
                    for (int j = registered.Count - 1; j >= 0; j--)
                    {
                        var atlas = registered[j];
                        if (atlas == null)
                        {
                            registered.RemoveAt(j);
                            continue;
                        }
                        if (atlas.TryBindSerializedSprite(sprite, key))
                            return;
                    }
                    if (registered.Count == 0)
                        s_RegisteredSerializedByTag.Remove(tag);
                }
            }
            for (int i = 0; i < tags.Length; i++)
            {
                var tag = tags[i];
                if (string.IsNullOrEmpty(tag)) continue;
                if (!s_WaitingSerialized.TryGetValue(tag, out var waiting))
                    s_WaitingSerialized[tag] = waiting = new Waiting();
                waiting.Add(sprite);
                if (!s_Requests.Contains(tag)) s_Requests.Add(tag);
            }
        }

        static void RegisterSerializedTag(string tag, SpriteAtlas spriteAtlas)
        {
            if (string.IsNullOrEmpty(tag)) return;
            if (!s_RegisteredSerializedByTag.TryGetValue(tag, out var list))
                s_RegisteredSerializedByTag[tag] = list = new List<SpriteAtlas>(1);
            for (int i = list.Count - 1; i >= 0; i--)
                if (list[i] == null) list.RemoveAt(i);
            if (!list.Contains(spriteAtlas)) list.Add(spriteAtlas);
            if (!s_WaitingSerialized.TryGetValue(tag, out var waiting)) return;
            s_WaitingSerialized.Remove(tag);
            for (int i = 0; i < waiting.Sprites.Count; i++)
            {
                var sprite = waiting.Sprites[i];
                if (sprite != null && sprite.m_SerializedRenderDataKey is { } key)
                    spriteAtlas.TryBindSerializedSprite(sprite, key);
            }
        }

        /// <summary>An atlas given to an atlasRequested callback: its waiting sprites bind to it
        /// (whether master or variant; a sprite waiting on multiple excluded tags re-binds to each
        /// matching atlas registered, matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/spriteatlasmultibind).</summary>
        internal static void Register(SpriteAtlas spriteAtlas)
        {
            if (spriteAtlas == null) return;
            if (spriteAtlas.HasSerializedRenderData)
            {
                var primaryTag = spriteAtlas.tag;
                RegisterSerializedTag(primaryTag, spriteAtlas);
                if (!string.IsNullOrEmpty(spriteAtlas.name)
                    && !string.Equals(spriteAtlas.name, primaryTag, StringComparison.Ordinal))
                    RegisterSerializedTag(spriteAtlas.name, spriteAtlas);
            }
            if (!Active) return;
            EnsureAtlasPacked(spriteAtlas);
            var atlas = Find(spriteAtlas);
            if (atlas == null) return;
            atlas.Registered = true;
            if (!s_RegisteredByTag.TryGetValue(atlas.Tag, out var registered))
                s_RegisteredByTag[atlas.Tag] = registered = new List<Atlas>(1);
            if (!registered.Contains(atlas)) registered.Add(atlas);
            if (!s_Waiting.TryGetValue(atlas.Tag, out var waiting)) return;
            s_Waiting.Remove(atlas.Tag);
            foreach (var sprite in waiting.Sprites)
                if (sprite != null && sprite.m_AtlasBinding is (string Texture, long FileId) key
                    && atlas.ByKey.TryGetValue(key, out var binding))
                    Bind(sprite, binding);
        }

        static Atlas Find(SpriteAtlas spriteAtlas)
        {
            if (s_Atlases == null || !AssetDatabaseRuntime.TryGetLocation(spriteAtlas, out var guid, out _)) return null;
            return s_Atlases.TryGetValue(guid, out var atlas) ? atlas : null;
        }

        static Sprite CloneBinding(Binding binding, Sprite sprite)
        {
            var copy = (Sprite)Object.Instantiate(sprite);
            Bind(copy, binding, reportAsPacked: EditorHooks.Current.IsPlayModeAtlasPackingActive);
            return copy;
        }

        /// <summary>Returns a packed atlas's sprite count in O(1) without eagerly loading every
        /// source texture/sprite asset in the atlas.</summary>
        internal static bool TryGetSpriteCount(SpriteAtlas spriteAtlas, out int count)
        {
            if (Active) EnsureAtlasPacked(spriteAtlas);
            if (s_Atlases == null) { count = 0; return false; }
            if (s_Cancelled) { count = 0; return true; }
            var atlas = Find(spriteAtlas);
            if (atlas == null) { count = 0; return false; }
            count = atlas.Loaded != null ? atlas.Loaded.Count : atlas.Sprites.Count;
            return true;
        }

        /// <summary>Checks whether <paramref name="sprite"/> belongs to a packed atlas in O(1)
        /// via <see cref="Atlas.ByKey"/> without eagerly loading other sprites in the atlas.</summary>
        internal static bool TryCanBindTo(SpriteAtlas spriteAtlas, Sprite sprite, out bool canBind)
        {
            if (Active) EnsureAtlasPacked(spriteAtlas);
            if (s_Atlases == null) { canBind = false; return false; }
            if (s_Cancelled) { canBind = false; return true; }
            var atlas = Find(spriteAtlas);
            if (atlas == null) { canBind = false; return false; }
            if (sprite == null
                || !AssetDatabaseRuntime.TryGetLocation(sprite, out var guid, out var fileId)
                || string.IsNullOrEmpty(guid))
            {
                canBind = false;
                return true;
            }
            canBind = atlas.ByKey.ContainsKey((guid.ToLowerInvariant(), fileId));
            return true;
        }

        /// <summary>Looks up a single sprite by exact ordinal name in O(1), loading and cloning
        /// only the matched sprite instead of eagerly importing every sprite in the atlas.</summary>
        internal static bool TryGetSprite(SpriteAtlas spriteAtlas, string name, out Sprite result)
        {
            if (Active) EnsureAtlasPacked(spriteAtlas);
            if (s_Atlases == null) { result = null; return false; }
            if (s_Cancelled) { result = null; return true; }
            var atlas = Find(spriteAtlas);
            if (atlas == null || atlas.HasEmptyBindingName) { result = null; return false; }
            if (name == null || atlas.ByName == null || !atlas.ByName.TryGetValue(name, out var binding))
            {
                result = null;
                return true;
            }
            if (AssetDatabaseRuntime.Load(binding.Texture, binding.FileId, typeof(Sprite)) is Sprite sprite)
            {
                result = CloneBinding(binding, sprite);
                return true;
            }
            if (atlas.DuplicatesByName != null && atlas.DuplicatesByName.TryGetValue(name, out var extras))
            {
                for (int i = 0; i < extras.Count; i++)
                {
                    var dup = extras[i];
                    if (AssetDatabaseRuntime.Load(dup.Texture, dup.FileId, typeof(Sprite)) is Sprite dupSprite)
                    {
                        result = CloneBinding(dup, dupSprite);
                        return true;
                    }
                }
            }
            result = null;
            return true;
        }

        /// <summary>Fills <paramref name="sprites"/> with clones from a packed atlas without
        /// scanning unrelated sprites when <paramref name="name"/> is specified.</summary>
        internal static bool TryGetSprites(SpriteAtlas spriteAtlas, Sprite[] sprites, string name, out int count)
        {
            if (Active) EnsureAtlasPacked(spriteAtlas);
            if (s_Atlases == null) { count = 0; return false; }
            if (s_Cancelled) { count = 0; return true; }
            var atlas = Find(spriteAtlas);
            if (atlas == null || atlas.HasEmptyBindingName) { count = 0; return false; }
            count = 0;
            if (sprites.Length == 0) return true;
            if (name != null)
            {
                if (atlas.ByName == null || !atlas.ByName.TryGetValue(name, out var first))
                    return true;
                if (AssetDatabaseRuntime.Load(first.Texture, first.FileId, typeof(Sprite)) is Sprite firstSprite)
                    sprites[count++] = CloneBinding(first, firstSprite);
                if (count < sprites.Length && atlas.DuplicatesByName != null
                    && atlas.DuplicatesByName.TryGetValue(name, out var extras))
                {
                    for (int i = 0; i < extras.Count && count < sprites.Length; i++)
                    {
                        var dup = extras[i];
                        if (AssetDatabaseRuntime.Load(dup.Texture, dup.FileId, typeof(Sprite)) is Sprite dupSprite)
                            sprites[count++] = CloneBinding(dup, dupSprite);
                    }
                }
                return true;
            }
            for (int i = 0; i < atlas.Sprites.Count && count < sprites.Length; i++)
            {
                var binding = atlas.Sprites[i];
                if (AssetDatabaseRuntime.Load(binding.Texture, binding.FileId, typeof(Sprite)) is Sprite sprite)
                    sprites[count++] = CloneBinding(binding, sprite);
            }
            return true;
        }

        /// <summary>A packed atlas's sprites in GetSprites order (a variant's are its master's), or
        /// null when the atlas is not packed now.</summary>
        internal static List<Sprite> PackedSprites(SpriteAtlas spriteAtlas)
        {
            if (Active) EnsureAtlasPacked(spriteAtlas);
            if (s_Atlases == null) return null;
            if (s_Cancelled) return s_None;
            var atlas = Find(spriteAtlas);
            if (atlas == null) return null;
            if (atlas.Loaded != null) return atlas.Loaded;
            var sprites = new List<Sprite>(atlas.Sprites.Count);
            foreach (var b in atlas.Sprites)
                if (AssetDatabaseRuntime.Load(b.Texture, b.FileId, typeof(Sprite)) is Sprite s) sprites.Add(s);
            return atlas.Loaded = sprites;
        }

        /// <summary>A copy of a packed atlas's sprite as SpriteAtlas.GetSprite gives it: on that atlas's
        /// page (a variant's scaled page), also before a late-binding atlas is registered.</summary>
        internal static Sprite Clone(SpriteAtlas spriteAtlas, Sprite sprite)
        {
            var copy = (Sprite)Object.Instantiate(sprite);
            if (Active) EnsureAtlasPacked(spriteAtlas);
            if (s_Atlases == null) return copy;
            (string Texture, long FileId) key;
            if (sprite.m_AtlasBinding is (string boundTex, long boundId))
                key = (boundTex, boundId);
            else if (EditorHooks.Current.TryGetGUIDAndLocalFileIdentifier(sprite, out var guid, out var fileId) && !string.IsNullOrEmpty(guid))
                key = (guid.ToLowerInvariant(), fileId);
            else
                return copy;
            var atlas = Find(spriteAtlas);
            // On the pages of the atlas it comes from, whichever atlas the sprite itself binds to
            // (measured: a master left out of builds gives clones on its own pages; outside Play-mode
            // packing modes the clone binds its texture to the packed page while `packed` stays false
            // and `spriteAtlasTextureScale` stays 1, tests/projects/spriteatlaspack).
            if (atlas != null && atlas.ByKey.TryGetValue(key, out var binding))
                Bind(copy, binding, reportAsPacked: EditorHooks.Current.IsPlayModeAtlasPackingActive);
            return copy;
        }

        /// <summary>Packs persistent V1 <see cref="SpriteAtlas"/> assets through the native sprite
        /// atlas packer, refreshes in-memory packed atlas state, and persists updated V1 packed
        /// sprite lists to disk (matches the Unity 6000.0.71f1 Editor, tests/projects/spriteatlaspack).</summary>
        internal static void PackV1(IReadOnlyList<SpriteAtlas> requestedOrder, int target)
        {
            if (requestedOrder == null || requestedOrder.Count == 0 || !Native.IsReady) return;
            EnsureIndex();
            if (EditorHooks.Current.IsPlayModeAtlasPackingActive)
            {
                var toEnsure = new List<string>(requestedOrder.Count);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < requestedOrder.Count; i++)
                {
                    if (requestedOrder[i] != null
                        && AssetDatabaseRuntime.TryGetLocation(requestedOrder[i], out var g, out _)
                        && s_IndexedAtlases.ContainsKey(g))
                    {
                        if (seen.Add(g)) toEnsure.Add(g);
                        // Also ensure any other indexed Play-mode atlases sharing textures with
                        // this atlas so duplicate built-in atlas warnings see all overlapping atlases.
                        if (s_IndexedTexturesByAtlas != null && s_IndexedTexturesByAtlas.TryGetValue(g, out var texList))
                        {
                            for (int t = 0; t < texList.Count; t++)
                                if (s_IndexedByTexture.TryGetValue(texList[t], out var peers))
                                    for (int p = 0; p < peers.Count; p++)
                                        if (seen.Add(peers[p])) toEnsure.Add(peers[p]);
                        }
                    }
                }
                if (toEnsure.Count > 0) EnsurePacked(toEnsure);
            }

            var entriesByGuid = new Dictionary<string, (SpriteAtlas Atlas, string Guid, string Path, bool WasDirty, bool HadPlayModePack, List<(string, long)> PrevKeys)>(StringComparer.OrdinalIgnoreCase);
            var uniquePaths = new List<string>();
            for (int i = 0; i < requestedOrder.Count; i++)
            {
                var sa = requestedOrder[i];
                if (sa == null || !AssetDatabaseRuntime.TryGetLocation(sa, out var guid, out _) || string.IsNullOrEmpty(guid))
                    continue;
                if (entriesByGuid.ContainsKey(guid)) continue;
                var path = AssetDatabaseRuntime.PathOf(guid);
                if (string.IsNullOrEmpty(path)) continue;
                bool wasDirty = EditorHooks.Current.IsDirty(sa);
                bool hadPlayModePack = s_PlayModePacked.Contains(guid);
                List<(string, long)> prevKeys = null;
                if (s_Atlases.TryGetValue(guid, out var existing))
                {
                    prevKeys = new List<(string, long)>(existing.Sprites.Count);
                    for (int k = 0; k < existing.Sprites.Count; k++)
                        prevKeys.Add((existing.Sprites[k].Texture, existing.Sprites[k].FileId));
                }
                entriesByGuid[guid] = (sa, guid, path, wasDirty, hadPlayModePack, prevKeys);
                uniquePaths.Add(path);
            }
            if (uniquePaths.Count == 0) return;

            // In Play-mode packing (AlwaysOnAtlas), packing atlases whose cached pack already matches
            // the target reconciles their packed sprites (masters first, then variants, without
            // deduplicating the input array), resetting and re-resolving sprites against built-in
            // atlases and warning when a sprite matches more than one built-in atlas.
            if (EditorHooks.Current.IsPlayModeAtlasPackingActive)
            {
                var resetSprites = new HashSet<(string, long)>();
                for (int pass = 0; pass < 2; pass++)
                {
                    bool wantVariant = pass == 1;
                    for (int i = 0; i < requestedOrder.Count; i++)
                    {
                        var sa = requestedOrder[i];
                        if (sa == null || sa.isVariant != wantVariant) continue;
                        if (!AssetDatabaseRuntime.TryGetLocation(sa, out var guid, out _) || !entriesByGuid.TryGetValue(guid, out var entry))
                            continue;
                        if (entry.WasDirty) continue;
                        if (!s_PackedTargets.TryGetValue(guid, out var prevTarget) || prevTarget != target) continue;
                        if (!s_Atlases.TryGetValue(guid, out var existing)) continue;
                        for (int k = 0; k < existing.Sprites.Count; k++)
                        {
                            var b = existing.Sprites[k];
                            var key = (b.Texture, b.FileId);
                            if (resetSprites.Contains(key) && CountBuiltInAtlasesContaining(key) > 1)
                            {
                                var sprite = AssetDatabaseRuntime.Load(b.Texture, b.FileId, typeof(Sprite)) as Sprite;
                                Debug.LogWarning($"Sprite {(sprite != null ? sprite.name : "")} matches more than one built-in atlases. Default to use the first available atlas.");
                            }
                            resetSprites.Add(key);
                        }
                    }
                }
            }

            // Flush any pending in-memory edits on the V1 atlases to disk so the native packer reads
            // their updated packables and settings.
            foreach (var entry in entriesByGuid.Values)
                if (entry.WasDirty)
                    EditorHooks.Current.SaveDirtyAsset(entry.Atlas, unchangedStays: false, muted: true);

            var payload = JsonSerializer.Serialize(new { paths = uniquePaths }, s_Options);
            var json = JsonSerializer.Deserialize<Json>(Native.Call("sprite-atlases-pack", payload), s_Options);
            if (json?.Cancelled != null || json?.Atlases == null) return;

            foreach (var a in json.Atlases)
            {
                var atlas = BuildAtlas(a);
                s_Atlases[a.Guid] = atlas;
                s_FailedGuids.Remove(a.Guid);
                s_PackedTargets[a.Guid] = target;
                if (!entriesByGuid.TryGetValue(a.Guid, out var entry)) continue;
                if (!StorablePack(atlas)) continue;

                var (newKeys, packedRefs, packedNames) = PackedSpriteLists(atlas);

                bool serializedMatches = KeysEqual(entry.Atlas.SerializedPackedSprites, newKeys);
                bool needWrite = entry.WasDirty
                    || (!entry.HadPlayModePack && !serializedMatches)
                    || (entry.HadPlayModePack && !KeysEqual(entry.PrevKeys, newKeys));

                entry.Atlas.ApplyPackedSprites(packedRefs, packedNames, markModified: needWrite);
                if (needWrite)
                {
                    EditorHooks.Current.SetDirty(entry.Atlas);
                    EditorHooks.Current.SaveDirtyAsset(entry.Atlas, unchangedStays: false, muted: true);
                }
                else
                {
                    EditorHooks.Current.ClearDirty(entry.Atlas);
                }
                entry.Atlas.InvalidateCachedSprites();
            }
            InvalidateIndex();
            RebuildSpriteTables();
        }

        /// <summary>Whether a pack may be stored into the atlas's file: not when Unbound left some of
        /// its packables, textures or its master out, nor over unsaved changes (unmeasured), which
        /// it then reports.</summary>
        internal static bool MayStorePack(string atlasName, bool complete, bool unsavedChanges)
        {
            if (!complete)
                Debug.LogWarning($"Unbound: sprite atlas {atlasName} is packed only in part (see the packing warnings); its stored packed sprites are left as they are");
            else if (unsavedChanges)
                Debug.LogWarning($"Unbound: sprite atlas {atlasName} has unsaved changes; entering Play mode does not store its pack");
            return complete && !unsavedChanges;
        }

        static bool StorablePack(Atlas atlas) => MayStorePack(atlas.Name, atlas.Complete, unsavedChanges: false);

        /// <summary>Whether a pack's JSON says it is complete (for tests).</summary>
        internal static bool PackJsonIsComplete(string atlasJson) =>
            JsonSerializer.Deserialize<AtlasJson>(atlasJson, s_Options)?.Complete == true;

        /// <summary>A packed atlas's sprites as its `.spriteatlas` stores them: their keys, references
        /// and names (from the pack, so no sprite is loaded), in packed order.</summary>
        static (List<(string, long)> Keys, List<ObjectRef> Refs, List<string> Names) PackedSpriteLists(Atlas atlas)
        {
            var keys = new List<(string, long)>(atlas.Sprites.Count);
            var refs = new List<ObjectRef>(atlas.Sprites.Count);
            var names = new List<string>(atlas.Sprites.Count);
            foreach (var b in atlas.Sprites)
            {
                var key = (b.Texture, b.FileId);
                keys.Add(key);
                refs.Add(new ObjectRef(b.FileId, key.Item1, 3));
                names.Add(b.Name);
            }
            return (keys, refs, names);
        }

        /// <summary>Whether entering Play mode packs and stores the V1 atlases: only when nothing was
        /// packed before (<paramref name="earlierAtlases"/>, the V1 atlases an earlier pack holds; null: no earlier pack). Once atlases were packed (an earlier
        /// entry, or SpriteAtlasUtility in Edit mode) an entry stores nothing; atlas files restored
        /// between two entries stay as they are, as in the Unity 6000.0.71f1 Editor
        /// (tests/projects/spriteatlaseditor v1replay). An entry after sprites changed is
        /// unmeasured: their atlases keep the earlier pack, with a warning when there are any.</summary>
        internal static bool FirstPlayModePack(int? earlierAtlases, bool cancelled)
        {
            if (earlierAtlases == null) return true;
            if (earlierAtlases > 0 && !cancelled)
                Debug.LogWarning("Unbound: entering Play mode again does not pack V1 sprite atlases again; an atlas whose sprites changed since keeps its earlier pack");
            return false;
        }

        /// <summary>Entering Play mode in "Sprite Atlas V1 - Always Enabled" or "Sprite Atlas V2 -
        /// Enabled" packs every V1 atlas of the project and writes each one whose file then differs
        /// (a file with CRLF line endings too): its packed sprites, its settings at their current
        /// serialized versions, a variant's master's tag, a non-variant's out-of-range variant scale
        /// clamped; a variant's out-of-range variant scale is clamped after that, the atlas left dirty
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/spriteatlaseditor v1wholewrite,
        /// v1wholewritev2, v1wholewritecrlf; in the other modes nothing is packed or written,
        /// v1wholewritedisabled, v1wholewritev2build).</summary>
        internal static void PackV1ForPlayMode()
        {
            if (!EditorHooks.Current.IsPlayModeAtlasPackingActive || !Native.IsReady) return;
            // The V1 atlases an earlier pack holds (in mode 5 V2 atlases stay unpacked until used).
            int? earlierV1 = !s_PlayModeV1Packed && (s_Atlases == null || s_Atlases.Count == 0)
                ? null
                : s_Atlases.Values.Count(a =>
                    EditorHooks.Current.GUIDToAssetPath(a.Guid).EndsWith(".spriteatlas", StringComparison.OrdinalIgnoreCase));
            if (!FirstPlayModePack(earlierV1, s_Cancelled)) return;
            s_PlayModeV1Packed = true;
            EnsureIndex();
            if (s_IndexedV1Guids.Count == 0) return;
            EnsurePacked(s_IndexedV1Guids);
            if (s_Cancelled || s_Atlases == null) return;
            var variants = new List<SpriteAtlas>();
            foreach (var packed in new List<Atlas>(s_Atlases.Values))
            {
                var path = EditorHooks.Current.GUIDToAssetPath(packed.Guid);
                var atlas = string.IsNullOrEmpty(path) ? null : EditorHooks.Current.LoadAssetAtPath(path, typeof(SpriteAtlas)) as SpriteAtlas;
                if (atlas == null || atlas.IsFromImporter) continue;
                // Every variant's scale is clamped once the packs are stored, also a variant whose
                // pack is not stored (one without a master: tests/projects/spriteatlaseditor
                // v1wholewrite ScaledAlone).
                if (atlas.isVariant) variants.Add(atlas);
                // A variant takes its master's tag: not while the master has unsaved changes.
                var master = atlas.isVariant ? atlas.MasterAtlas : null;
                bool unsaved = HasUnsavedChanges(atlas) || (master != null && HasUnsavedChanges(master));
                if (!MayStorePack(atlas.name, packed.Complete, unsaved)) continue;
                if (atlas.isVariant) atlas.TakeMasterTag();
                else atlas.ClampVariantScale();
                var (_, refs, names) = PackedSpriteLists(packed);
                atlas.ApplyPackedSprites(refs, names, markModified: true);
                EditorHooks.Current.SetDirty(atlas);
                EditorHooks.Current.SaveDirtyAsset(atlas, unchangedStays: true, muted: true);
                EditorHooks.Current.ClearDirty(atlas);
                atlas.InvalidateCachedSprites();
            }
            foreach (var variant in variants)
                if (variant.ClampVariantScale()) EditorHooks.Current.SetDirty(variant);
        }

        static bool HasUnsavedChanges(SpriteAtlas atlas) => EditorHooks.Current.IsDirty(atlas);

        static int CountBuiltInAtlasesContaining((string, long) key)
        {
            int count = 0;
            foreach (var atlas in s_Atlases.Values)
                if (atlas.IncludeInBuild && atlas.ByKey.ContainsKey(key))
                    count++;
            return count;
        }

        static bool KeysEqual(List<(string, long)> a, List<(string, long)> b)
        {
            if (a == null || b == null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (a[i].Item2 != b[i].Item2 || !string.Equals(a[i].Item1, b[i].Item1, StringComparison.OrdinalIgnoreCase))
                    return false;
            return true;
        }

        static bool KeysEqual(IReadOnlyList<ObjectRef> a, List<(string, long)> b)
        {
            if (a == null || b == null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (a[i].FileId != b[i].Item2 || !string.Equals(a[i].Guid, b[i].Item1, StringComparison.OrdinalIgnoreCase))
                    return false;
            return true;
        }

        internal static IDisposable ScopeForTests()
        {
            var saved = (
                s_BuiltInBySprite, s_ExcludedBySprite, s_Atlases,
                s_IndexLoaded, s_PlayModeV1Packed, s_Cancelled,
                s_IndexedAtlases, s_IndexedMasters, s_IndexedByTexture,
                s_IndexedTexturesByAtlas, s_IndexedV1Guids,
                Failed: new HashSet<string>(s_FailedGuids, StringComparer.OrdinalIgnoreCase),
                Registered: new Dictionary<string, List<Atlas>>(s_RegisteredByTag, StringComparer.Ordinal),
                Targets: new Dictionary<string, int>(s_PackedTargets, StringComparer.OrdinalIgnoreCase),
                PlayPacked: new HashSet<string>(s_PlayModePacked, StringComparer.OrdinalIgnoreCase),
                Waiting: new Dictionary<string, Waiting>(s_Waiting, StringComparer.Ordinal),
                RegisteredSerialized: new Dictionary<string, List<SpriteAtlas>>(s_RegisteredSerializedByTag, StringComparer.Ordinal),
                WaitingSerialized: new Dictionary<string, Waiting>(s_WaitingSerialized, StringComparer.Ordinal),
                Requests: new List<string>(s_Requests));
            s_BuiltInBySprite = new Dictionary<(string, long), List<Binding>>();
            s_ExcludedBySprite = new Dictionary<(string, long), List<Binding>>();
            s_Atlases = new Dictionary<string, Atlas>(StringComparer.OrdinalIgnoreCase);
            s_IndexLoaded = true;
            s_PlayModeV1Packed = false;
            s_Cancelled = false;
            s_IndexedAtlases = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            s_IndexedMasters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            s_IndexedByTexture = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            s_IndexedTexturesByAtlas = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            s_IndexedV1Guids = new List<string>();
            s_FailedGuids.Clear();
            s_RegisteredByTag.Clear();
            s_PackedTargets.Clear();
            s_PlayModePacked.Clear();
            s_Waiting.Clear();
            s_RegisteredSerializedByTag.Clear();
            s_WaitingSerialized.Clear();
            s_Requests.Clear();
            return new TestScope(saved);
        }

        sealed class TestScope : IDisposable
        {
            readonly (
                Dictionary<(string, long), List<Binding>> BuiltIn,
                Dictionary<(string, long), List<Binding>> Excluded,
                Dictionary<string, Atlas> Atlases,
                bool IndexLoaded, bool PlayV1, bool Cancelled,
                Dictionary<string, bool> IndexedAtlases,
                Dictionary<string, string> IndexedMasters,
                Dictionary<string, List<string>> IndexedByTexture,
                Dictionary<string, List<string>> IndexedTexturesByAtlas,
                List<string> IndexedV1Guids,
                HashSet<string> Failed,
                Dictionary<string, List<Atlas>> Registered,
                Dictionary<string, int> Targets,
                HashSet<string> PlayPacked,
                Dictionary<string, Waiting> Waiting,
                Dictionary<string, List<SpriteAtlas>> RegisteredSerialized,
                Dictionary<string, Waiting> WaitingSerialized,
                List<string> Requests) m_Saved;

            internal TestScope((
                Dictionary<(string, long), List<Binding>>,
                Dictionary<(string, long), List<Binding>>,
                Dictionary<string, Atlas>,
                bool, bool, bool,
                Dictionary<string, bool>,
                Dictionary<string, string>,
                Dictionary<string, List<string>>,
                Dictionary<string, List<string>>,
                List<string>,
                HashSet<string>,
                Dictionary<string, List<Atlas>>,
                Dictionary<string, int>,
                HashSet<string>,
                Dictionary<string, Waiting>,
                Dictionary<string, List<SpriteAtlas>>,
                Dictionary<string, Waiting>,
                List<string>) saved) => m_Saved = saved;

            public void Dispose()
            {
                s_BuiltInBySprite = m_Saved.BuiltIn;
                s_ExcludedBySprite = m_Saved.Excluded;
                s_Atlases = m_Saved.Atlases;
                s_IndexLoaded = m_Saved.IndexLoaded;
                s_PlayModeV1Packed = m_Saved.PlayV1;
                s_Cancelled = m_Saved.Cancelled;
                s_IndexedAtlases = m_Saved.IndexedAtlases;
                s_IndexedMasters = m_Saved.IndexedMasters;
                s_IndexedByTexture = m_Saved.IndexedByTexture;
                s_IndexedTexturesByAtlas = m_Saved.IndexedTexturesByAtlas;
                s_IndexedV1Guids = m_Saved.IndexedV1Guids;
                s_FailedGuids.Clear();
                foreach (var g in m_Saved.Failed) s_FailedGuids.Add(g);
                s_RegisteredByTag.Clear();
                foreach (var kv in m_Saved.Registered) s_RegisteredByTag[kv.Key] = kv.Value;
                s_PackedTargets.Clear();
                foreach (var kv in m_Saved.Targets) s_PackedTargets[kv.Key] = kv.Value;
                s_PlayModePacked.Clear();
                foreach (var g in m_Saved.PlayPacked) s_PlayModePacked.Add(g);
                s_Waiting.Clear();
                foreach (var kv in m_Saved.Waiting) s_Waiting[kv.Key] = kv.Value;
                s_RegisteredSerializedByTag.Clear();
                foreach (var kv in m_Saved.RegisteredSerialized) s_RegisteredSerializedByTag[kv.Key] = kv.Value;
                s_WaitingSerialized.Clear();
                foreach (var kv in m_Saved.WaitingSerialized) s_WaitingSerialized[kv.Key] = kv.Value;
                s_Requests.Clear();
                s_Requests.AddRange(m_Saved.Requests);
            }
        }

        internal static void RegisterPackedAtlasForTests(string atlasJson, Texture2D pageTexture)
        {
            var dto = JsonSerializer.Deserialize<AtlasJson>(atlasJson, s_Options);
            var atlas = BuildAtlas(dto);
            if (pageTexture != null && atlas.Pages != null)
                for (int i = 0; i < atlas.Pages.Length; i++)
                    atlas.Pages[i].Texture = pageTexture;
            s_Atlases ??= new Dictionary<string, Atlas>(StringComparer.OrdinalIgnoreCase);
            s_Atlases[atlas.Guid] = atlas;
            s_PlayModePacked.Add(atlas.Guid);
            AddAtlasesToSpriteTables(new List<Atlas> { atlas });
        }

        internal static void AddWaitingSpriteForTests(string tag, Sprite sprite)
        {
            if (!s_Waiting.TryGetValue(tag, out var waiting))
                s_Waiting[tag] = waiting = new Waiting();
            waiting.Add(sprite);
        }

        internal static int WaitingCountForTests(string tag) =>
            s_Waiting.TryGetValue(tag, out var waiting) ? waiting.Sprites.Count : 0;

        internal static bool HasLoadedListForTests(string atlasGuid) =>
            s_Atlases != null && s_Atlases.TryGetValue(atlasGuid, out var atlas) && atlas.Loaded != null;
    }
}
