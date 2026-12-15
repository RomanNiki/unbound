using System;
using System.Collections.Generic;
using System.Text.Json;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine.U2D;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public sealed class RuntimeCachingAndSpriteAtlasPerfTests
    {
        static string AssetInfoJson(string guid, string path, string kind = "yaml", long mainFileId = 11400000) =>
            JsonSerializer.Serialize(new
            {
                guid,
                path,
                file = "/tmp/" + path,
                kind,
                mainFileId,
                importer = (string)null,
                importerFileId = 0L,
                listedKind = kind,
                importerOverride = false,
                managed = false,
            });

        [Fact]
        public void AssetInfoPositiveAndNegativeCachesHitAndInvalidateAcrossAddModifyDelete()
        {
            var prevOverride = Native.CallOverride;
            var prevInfoOverride = AssetDatabaseRuntime.InfoOverride;
            AssetDatabaseRuntime.InfoOverride = null;
            AssetDatabaseRuntime.ClearInfoCache();
            var db = new Dictionary<string, (string Path, string Kind, long MainFileId)>(StringComparer.OrdinalIgnoreCase)
            {
                ["11111111111111111111111111111111"] = ("Assets/Existing.mat", "yaml", 2100000),
            };
            int calls = 0;
            Native.CallOverride = (method, req) =>
            {
                if (method != "asset-info") return null;
                calls++;
                using var doc = JsonDocument.Parse(req);
                var root = doc.RootElement;
                if (root.TryGetProperty("guid", out var gEl) && gEl.ValueKind == JsonValueKind.String)
                {
                    var g = gEl.GetString();
                    if (db.TryGetValue(g, out var entry))
                        return AssetInfoJson(g, entry.Path, entry.Kind, entry.MainFileId);
                    throw new InvalidOperationException($"native `asset-info` failed: no asset {g}");
                }
                if (root.TryGetProperty("path", out var pEl) && pEl.ValueKind == JsonValueKind.String)
                {
                    var p = pEl.GetString();
                    foreach (var kv in db)
                        if (string.Equals(kv.Value.Path, p, StringComparison.OrdinalIgnoreCase))
                            return AssetInfoJson(kv.Key, kv.Value.Path, kv.Value.Kind, kv.Value.MainFileId);
                    throw new InvalidOperationException($"native `asset-info` failed: no asset {p}");
                }
                throw new InvalidOperationException("native `asset-info` failed: missing key");
            };

            try
            {
                const string existingGuid = "11111111111111111111111111111111";
                const string missingGuid = "22222222222222222222222222222222";

                // Positive cache hit + cross-population between GUID and path (case-insensitive).
                var first = AssetDatabaseRuntime.Info(existingGuid);
                Assert.NotNull(first);
                Assert.Equal("Assets/Existing.mat", first.Path);
                Assert.Equal(2100000, first.MainFileId);
                Assert.Equal(1, calls);

                Assert.True(AssetDatabaseRuntime.TryInfo(existingGuid.ToUpperInvariant(), out var second));
                Assert.Same(first, second);
                Assert.True(AssetDatabaseRuntime.TryInfoByPath("assets/existing.mat", out var byPath));
                Assert.Same(first, byPath);
                Assert.Equal(1, calls);

                // Negative cache hit (no extra native calls; TryInfo does not throw; Info throws exact message).
                Assert.False(AssetDatabaseRuntime.TryInfo(missingGuid, out var missingInfo));
                Assert.Null(missingInfo);
                Assert.Equal(2, calls);

                Assert.False(AssetDatabaseRuntime.TryInfo(missingGuid, out _));
                var ex = Assert.Throws<InvalidOperationException>(() => AssetDatabaseRuntime.Info(missingGuid));
                Assert.Contains(missingGuid, ex.Message);
                Assert.Equal(2, calls);

                Assert.False(AssetDatabaseRuntime.TryInfoByPath("Assets/NewAsset.prefab", out _));
                Assert.False(AssetDatabaseRuntime.TryInfoByPath("Assets/NewAsset.prefab", out _));
                Assert.Equal(3, calls);

                // Control 1 (newly added asset): InvalidateMissingInfo clears negative entries so added asset resolves.
                db[missingGuid] = ("Assets/NewAsset.prefab", "prefab", 0);
                AssetDatabaseRuntime.InvalidateMissingInfo();
                Assert.True(AssetDatabaseRuntime.TryInfo(missingGuid, out var added));
                Assert.Equal("Assets/NewAsset.prefab", added.Path);
                Assert.Equal("prefab", added.Kind);
                Assert.Equal(4, calls);
                Assert.True(AssetDatabaseRuntime.TryInfoByPath("Assets/NewAsset.prefab", out var addedByPath));
                Assert.Same(added, addedByPath);
                Assert.Equal(4, calls);

                // Control 2 (modified / reimported asset): InvalidateInfo forces fresh read with updated metadata.
                db[existingGuid] = ("Assets/Existing.mat", "scripted", 9999999);
                AssetDatabaseRuntime.InvalidateInfo(existingGuid);
                var updated = AssetDatabaseRuntime.Info(existingGuid);
                Assert.Equal("scripted", updated.Kind);
                Assert.Equal(9999999, updated.MainFileId);
                Assert.Equal(5, calls);

                // WithKind never mutates the cached AssetInfo instance.
                var overridden = updated.WithKind("yaml");
                Assert.Equal("yaml", overridden.Kind);
                Assert.Equal("scripted", AssetDatabaseRuntime.Info(existingGuid).Kind);
                Assert.Equal(5, calls);

                // Control 3 (deleted asset): InvalidateInfo removes both GUID and path entries cleanly.
                db.Remove(existingGuid);
                AssetDatabaseRuntime.InvalidateInfo(existingGuid, "Assets/Existing.mat");
                Assert.False(AssetDatabaseRuntime.TryInfo(existingGuid, out _));
                Assert.False(AssetDatabaseRuntime.TryInfoByPath("Assets/Existing.mat", out _));
                Assert.Equal(7, calls);

                // Control 4 (InfoOverride bypasses cache completely).
                AssetDatabaseRuntime.InfoOverride = g => new AssetDatabaseRuntime.AssetInfo { Guid = g, Path = "Assets/Override.txt", Kind = "text" };
                Assert.Equal("Assets/Override.txt", AssetDatabaseRuntime.Info(existingGuid).Path);
                Assert.Equal(7, calls);
            }
            finally
            {
                AssetDatabaseRuntime.InfoOverride = prevInfoOverride;
                Native.CallOverride = prevOverride;
                AssetDatabaseRuntime.ClearInfoCache();
            }
        }

        [Fact]
        public void TextureSourceCacheHitsAndInvalidatesOnReimportAndClear()
        {
            var prevOverride = Native.CallOverride;
            AssetDatabaseRuntime.ClearInfoCache();
            TextureImporter.InvalidateSourceCache(null);

            const string texGuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            int width = 512, height = 256, importedWidth = 256, importedHeight = 128;
            bool alpha = true;
            int? compressedFormat = 48;
            int calls = 0;

            Native.CallOverride = (method, req) =>
            {
                if (method != "texture-source") return null;
                calls++;
                return JsonSerializer.Serialize(new
                {
                    width,
                    height,
                    alpha,
                    importedWidth,
                    importedHeight,
                    compressedFormat,
                });
            };

            try
            {
                var body = TestYaml.DocumentBody("TextureImporter:\n  maxTextureSize: 2048\n");
                var importer = (TextureImporter)AssetImporter.FromMeta("Assets/Test.png", texGuid, "TextureImporter", body);

                // Repeated queries (GetSourceTextureWidthAndHeight, DoesSourceTextureHaveAlpha, SourceInfo)
                // collapse to a single native call.
                importer.GetSourceTextureWidthAndHeight(out int w1, out int h1);
                bool a1 = importer.DoesSourceTextureHaveAlpha();
                var info1 = importer.SourceInfo();
                Assert.Equal((512, 256), (w1, h1));
                Assert.True(a1);
                Assert.NotNull(info1);
                Assert.Equal((256, 128, 48), (info1.Value.ImportedWidth, info1.Value.ImportedHeight, info1.Value.CompressedFormat));
                Assert.Equal(1, calls);

                // Control 1 (reimport invalidation): changing texture dimensions + invalidating refreshes cache.
                width = 1024;
                height = 1024;
                alpha = false;
                importedWidth = 512;
                importedHeight = 512;
                compressedFormat = 12;
                TextureImporter.InvalidateSourceCache(texGuid);

                importer.GetSourceTextureWidthAndHeight(out int w2, out int h2);
                bool a2 = importer.DoesSourceTextureHaveAlpha();
                Assert.Equal((1024, 1024), (w2, h2));
                Assert.False(a2);
                Assert.Equal(2, calls);

                // Control 2 (global AssetDatabaseRuntime.ClearInfoCache bumps generation and clears texture-source cache).
                width = 64;
                height = 64;
                AssetDatabaseRuntime.ClearInfoCache();
                importer.GetSourceTextureWidthAndHeight(out int w3, out int h3);
                Assert.Equal((64, 64), (w3, h3));
                Assert.Equal(3, calls);
            }
            finally
            {
                Native.CallOverride = prevOverride;
                TextureImporter.InvalidateSourceCache(null);
                AssetDatabaseRuntime.ClearInfoCache();
            }
        }

        [Fact]
        public void PackedSpriteAtlasLookupIsO1LazyHandlesDuplicatesCaseMissingAndDomainCleanup()
        {
            const string atlasGuid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
            const string texGuidA = "cccccccccccccccccccccccccccccccc";
            const string texGuidB = "dddddddddddddddddddddddddddddddd";
            const string unloadedTexGuid = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";

            var texA = new Texture2D(64, 64) { name = "TexA" };
            var texB = new Texture2D(64, 64) { name = "TexB" };
            var pageTex = new Texture2D(256, 256) { name = "AtlasPage" };

            var spriteAlpha = Sprite.Create(texA, new Rect(0, 0, 16, 16), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect);
            spriteAlpha.name = "Hero";
            var spriteDup = Sprite.Create(texB, new Rect(0, 0, 32, 32), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect);
            spriteDup.name = "Hero";
            var spriteOther = Sprite.Create(texA, new Rect(16, 0, 16, 16), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect);
            spriteOther.name = "Villain";
            var outsider = Sprite.Create(texA, new Rect(32, 0, 16, 16), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect);
            outsider.name = "Outsider";

            var atlas = new SpriteAtlas { name = "GameAtlas", IsPersistentAsset = true };

            var fileA = new LoadedFile { Guid = texGuidA, Path = "Assets/TexA.png", MainObject = texA };
            fileA.Objects[2800000] = texA;
            fileA.Objects[21300001] = spriteAlpha;
            fileA.Objects[21300002] = spriteOther;
            var fileB = new LoadedFile { Guid = texGuidB, Path = "Assets/TexB.png", MainObject = texB };
            fileB.Objects[2800000] = texB;
            fileB.Objects[21300001] = spriteDup;
            var atlasFile = new LoadedFile { Guid = atlasGuid, Path = "Assets/GameAtlas.spriteatlas", MainObject = atlas };
            atlasFile.Objects[687078895] = atlas;

            AssetDatabaseRuntime.RegisterFileForTests(texGuidA, fileA);
            AssetDatabaseRuntime.RegisterFileForTests(texGuidB, fileB);
            AssetDatabaseRuntime.RegisterFileForTests(atlasGuid, atlasFile);

            using var scope = SpriteAtlasPacking.ScopeForTests();
            try
            {
                // Include an unloaded sprite entry whose texture GUID is never registered:
                // O(1) lookup of "Hero" / "Missing" / spriteCount / CanBindTo must NEVER load it.
                var atlasJson = JsonSerializer.Serialize(new
                {
                    guid = atlasGuid,
                    name = "GameAtlas",
                    tag = "GameAtlas",
                    includeInBuild = true,
                    complete = true,
                    tight = false,
                    master = (string)null,
                    scale = 1.0f,
                    pages = new[]
                    {
                        new { key = $"atlas:{atlasGuid}:0", name = "AtlasPage", width = 256, height = 256, uvWidth = 256, uvHeight = 256, secondary = Array.Empty<object>() },
                    },
                    sprites = new object[]
                    {
                        new { texture = texGuidA, fileId = 21300001L, name = "Hero", page = 0, rect = new[] { 0f, 0f, 16f, 16f }, uvTransform = new[] { 100f, 8f, 100f, 8f }, rotation = 0, secondary = Array.Empty<string>() },
                        new { texture = texGuidB, fileId = 21300001L, name = "Hero", page = 0, rect = new[] { 16f, 0f, 32f, 32f }, uvTransform = new[] { 100f, 32f, 100f, 16f }, rotation = 0, secondary = Array.Empty<string>() },
                        new { texture = unloadedTexGuid, fileId = 21300099L, name = "NeverLoaded", page = 0, rect = new[] { 64f, 0f, 16f, 16f }, uvTransform = new[] { 100f, 72f, 100f, 8f }, rotation = 0, secondary = Array.Empty<string>() },
                        new { texture = texGuidA, fileId = 21300002L, name = "Villain", page = 0, rect = new[] { 96f, 0f, 16f, 16f }, uvTransform = new[] { 100f, 104f, 100f, 8f }, rotation = 0, secondary = Array.Empty<string>() },
                    },
                });
                SpriteAtlasPacking.RegisterPackedAtlasForTests(atlasJson, pageTex);

                // spriteCount is O(1) without eagerly populating Loaded or touching unloadedTexGuid.
                Assert.Equal(4, atlas.spriteCount);
                Assert.False(SpriteAtlasPacking.HasLoadedListForTests(atlasGuid));
                Assert.False(AssetDatabaseRuntime.IsFileLoaded(unloadedTexGuid));

                // GetSprite returns first match for duplicate name, cloned onto atlas page.
                var heroClone = atlas.GetSprite("Hero");
                Assert.NotNull(heroClone);
                Assert.Equal("Hero(Clone)", heroClone.name);
                Assert.Equal(new Rect(0, 0, 16, 16), heroClone.rect);
                Assert.Same(pageTex, heroClone.texture);
                Assert.False(SpriteAtlasPacking.HasLoadedListForTests(atlasGuid));
                Assert.False(AssetDatabaseRuntime.IsFileLoaded(unloadedTexGuid));

                // Exact ordinal case sensitivity & missing/null names return null without loading.
                Assert.Null(atlas.GetSprite("hero"));
                Assert.Null(atlas.GetSprite("DoesNotExist"));
                Assert.Null(atlas.GetSprite(null));
                Assert.False(AssetDatabaseRuntime.IsFileLoaded(unloadedTexGuid));

                // GetSprites(arr, "Hero") returns BOTH duplicate entries in packed order.
                var dupOut = new Sprite[4];
                int dupCount = atlas.GetSprites(dupOut, "Hero");
                Assert.Equal(2, dupCount);
                Assert.Equal(new Rect(0, 0, 16, 16), dupOut[0].rect);
                Assert.Equal(new Rect(0, 0, 32, 32), dupOut[1].rect);
                Assert.Null(dupOut[2]);

                // Destination array smaller than match count caps cleanly.
                var oneSlot = new Sprite[1];
                Assert.Equal(1, atlas.GetSprites(oneSlot, "Hero"));
                Assert.Equal(new Rect(0, 0, 16, 16), oneSlot[0].rect);

                // Null array throws ArgumentNullException; empty array returns 0.
                Assert.Throws<ArgumentNullException>(() => atlas.GetSprites(null));
                Assert.Equal(0, atlas.GetSprites(Array.Empty<Sprite>(), "Hero"));

                // CanBindTo is O(1): true for canonical member sprites, false for clone, outsider, null.
                Assert.True(atlas.CanBindTo(spriteAlpha));
                Assert.True(atlas.CanBindTo(spriteDup));
                Assert.True(atlas.CanBindTo(spriteOther));
                Assert.False(atlas.CanBindTo(heroClone));
                Assert.False(atlas.CanBindTo(outsider));
                Assert.False(atlas.CanBindTo(null));
                Assert.False(AssetDatabaseRuntime.IsFileLoaded(unloadedTexGuid));

                // Domain reload cleanup drops waiting sprites from evicted LoadedFiles even when
                // they were still alive when EvictForDomainReload / EvictForDomainReloadBatch began.
                var waitingSpriteBatch = Sprite.Create(texA, new Rect(0, 0, 8, 8), new Vector2(0.5f, 0.5f));
                fileA.Objects[21300050] = waitingSpriteBatch;
                SpriteAtlasPacking.AddWaitingSpriteForTests("LateTag", waitingSpriteBatch);
                Assert.Equal(1, SpriteAtlasPacking.WaitingCountForTests("LateTag"));
                AssetDatabaseRuntime.EvictForDomainReloadBatch(new HashSet<string> { texGuidA });
                Assert.Equal(0, SpriteAtlasPacking.WaitingCountForTests("LateTag"));
                Assert.False(SpriteAtlasPacking.HasLoadedListForTests(atlasGuid));

                var waitingSpriteSingle = Sprite.Create(texB, new Rect(0, 0, 8, 8), new Vector2(0.5f, 0.5f));
                fileB.Objects[21300051] = waitingSpriteSingle;
                SpriteAtlasPacking.AddWaitingSpriteForTests("SingleLateTag", waitingSpriteSingle);
                Assert.Equal(1, SpriteAtlasPacking.WaitingCountForTests("SingleLateTag"));
                AssetDatabaseRuntime.EvictForDomainReload(texGuidB);
                Assert.Equal(0, SpriteAtlasPacking.WaitingCountForTests("SingleLateTag"));
            }
            finally
            {
                AssetDatabaseRuntime.Invalidate(texGuidA, invalidateArtifactCache: false);
                AssetDatabaseRuntime.Invalidate(texGuidB, invalidateArtifactCache: false);
                AssetDatabaseRuntime.Invalidate(atlasGuid, invalidateArtifactCache: false);
            }
        }

        [Fact]
        public void UnpackedSpriteAtlasIndicesMatchDuplicatesCaseAndInvalidateCleanly()
        {
            const string texGuid = "ffffffffffffffffffffffffffffffff";
            var tex = new Texture2D(64, 64) { name = "UnpackedTex" };
            var s1 = Sprite.Create(tex, new Rect(0, 0, 10, 10), new Vector2(0.5f, 0.5f));
            s1.name = "Icon";
            var s2 = Sprite.Create(tex, new Rect(10, 0, 20, 20), new Vector2(0.5f, 0.5f));
            s2.name = "Icon";
            var s3 = Sprite.Create(tex, new Rect(30, 0, 12, 12), new Vector2(0.5f, 0.5f));
            s3.name = "Badge";

            var file = new LoadedFile { Guid = texGuid, Path = "Assets/UnpackedTex.png", MainObject = tex };
            file.Objects[2800000] = tex;
            file.Objects[101] = s1;
            file.Objects[102] = s2;
            file.Objects[103] = s3;
            AssetDatabaseRuntime.RegisterFileForTests(texGuid, file);

            try
            {
                var atlas = new SpriteAtlas { name = "UnpackedAtlas", IsPersistentAsset = true };
                atlas.ApplyPackedSprites(
                    new List<ObjectRef>
                    {
                        new ObjectRef(101, texGuid, 3),
                        new ObjectRef(102, texGuid, 3),
                        new ObjectRef(103, texGuid, 3),
                    },
                    new List<string> { "Icon", "Icon", "Badge" },
                    markModified: false);

                Assert.Equal(3, atlas.spriteCount);
                Assert.True(atlas.CanBindTo(s1));
                Assert.True(atlas.CanBindTo(s3));

                var first = atlas.GetSprite("Icon");
                Assert.NotNull(first);
                Assert.Equal(new Rect(0, 0, 10, 10), first.rect);
                Assert.False(atlas.CanBindTo(first));
                Assert.Null(atlas.GetSprite("icon"));
                Assert.Null(atlas.GetSprite("Missing"));

                var matches = new Sprite[3];
                Assert.Equal(2, atlas.GetSprites(matches, "Icon"));
                Assert.Equal(new Rect(0, 0, 10, 10), matches[0].rect);
                Assert.Equal(new Rect(10, 0, 20, 20), matches[1].rect);

                // Invalidation control: replacing packed sprites updates O(1) indices.
                atlas.ApplyPackedSprites(
                    new List<ObjectRef> { new ObjectRef(103, texGuid, 3) },
                    new List<string> { "Badge" },
                    markModified: false);
                Assert.Equal(1, atlas.spriteCount);
                Assert.Null(atlas.GetSprite("Icon"));
                Assert.NotNull(atlas.GetSprite("Badge"));
                Assert.False(atlas.CanBindTo(s1));
                Assert.True(atlas.CanBindTo(s3));
            }
            finally
            {
                AssetDatabaseRuntime.Invalidate(texGuid, invalidateArtifactCache: false);
            }
        }

        [Fact]
        public void SpriteClonePreservesStateWithoutSharingMutableLists()
        {
            var tex = new Texture2D(32, 32) { name = "CloneTex" };
            var orig = Sprite.Create(tex, new Rect(2, 4, 16, 12), new Vector2(0.25f, 0.75f), 50f, 2, SpriteMeshType.FullRect, new Vector4(1, 2, 3, 4));
            orig.name = "OrigSprite";
            var page = new Texture2D(64, 64) { name = "PageTex" };
            orig.BindAtlas(page, new Rect(8, 8, 16, 12), new Vector4(50f, 12f, 50f, 17f), SpritePackingMode.Rectangle, SpritePackingRotation.FlipHorizontal, new Vector2(64, 64), 0.5f);

            var clone = (Sprite)Object.Instantiate(orig);
            Assert.NotSame(orig, clone);
            Assert.Equal("OrigSprite(Clone)", clone.name);
            Assert.Same(page, clone.texture);
            Assert.Equal(orig.rect, clone.rect);
            Assert.Equal(orig.pivot, clone.pivot);
            Assert.Equal(orig.border, clone.border);
            Assert.Equal(orig.pixelsPerUnit, clone.pixelsPerUnit);
            Assert.Equal(orig.textureRect, clone.textureRect);
            Assert.Equal(orig.packed, clone.packed);
            Assert.Equal(orig.packingMode, clone.packingMode);
            Assert.Equal(orig.packingRotation, clone.packingRotation);
            Assert.Equal(orig.spriteAtlasTextureScale, clone.spriteAtlasTextureScale);
            Assert.Equal(orig.uv, clone.uv);
        }

        [Fact]
        public void AssetInfoSeedFromAssetListServesPositiveAndMissingWithoutFfiAndInvalidates()
        {
            var prevOverride = Native.CallOverride;
            var prevInfoOverride = AssetDatabaseRuntime.InfoOverride;
            AssetDatabaseRuntime.InfoOverride = null;
            AssetDatabaseRuntime.ClearInfoCache();

            const string completeGuid = "12121212121212121212121212121212";
            const string lazyGuid = "34343434343434343434343434343434";
            const string missingGuid = "56565656565656565656565656565656";
            int calls = 0;
            bool missingAdded = false;

            Native.CallOverride = (method, req) =>
            {
                if (method != "asset-info") return null;
                calls++;
                if (req.Contains(lazyGuid, StringComparison.OrdinalIgnoreCase))
                    return AssetInfoJson(lazyGuid, "Assets/Plugin.dll", "plugin", 0);
                if (missingAdded && req.Contains(missingGuid, StringComparison.OrdinalIgnoreCase))
                    return AssetInfoJson(missingGuid, "Assets/Added.mat", "yaml", 2100000);
                if (req.Contains(completeGuid, StringComparison.OrdinalIgnoreCase))
                    return AssetInfoJson(completeGuid, "Assets/Updated.mat", "yaml", 9999);
                throw new InvalidOperationException("native `asset-info` failed: no asset");
            };

            try
            {
                AssetDatabaseRuntime.SeedFromAssetList(2, add =>
                {
                    add(completeGuid, new AssetDatabaseRuntime.AssetInfo
                    {
                        Guid = completeGuid,
                        Path = "Assets/Seeded.mat",
                        File = "/tmp/Assets/Seeded.mat",
                        Kind = "yaml",
                        ListedKind = "yaml",
                        MainFileId = 2100000,
                    }, true);
                    add(lazyGuid, null, false);
                });

                // Complete entry & missing 32-hex GUID both resolve with ZERO FFI calls.
                Assert.True(AssetDatabaseRuntime.TryInfo(completeGuid, out var seeded));
                Assert.Equal("Assets/Seeded.mat", seeded.Path);
                Assert.False(AssetDatabaseRuntime.TryInfo(missingGuid, out _));
                Assert.Equal(0, calls);

                // Incomplete (lazy) entry falls through to native once, then caches.
                Assert.True(AssetDatabaseRuntime.TryInfo(lazyGuid, out var lazyInfo));
                Assert.Equal("plugin", lazyInfo.Kind);
                Assert.Equal(1, calls);
                Assert.True(AssetDatabaseRuntime.TryInfo(lazyGuid, out _));
                Assert.Equal(1, calls);

                // Invalidation control 1 (modified seeded asset): re-queries native, does not falsely report missing.
                AssetDatabaseRuntime.InvalidateInfo(completeGuid, "Assets/Seeded.mat");
                Assert.True(AssetDatabaseRuntime.TryInfo(completeGuid, out var refreshed));
                Assert.Equal("Assets/Updated.mat", refreshed.Path);
                Assert.Equal(9999, refreshed.MainFileId);
                Assert.Equal(2, calls);

                // Invalidation control 2 (newly added asset): InvalidateMissingInfo clears complete-guid assumption.
                missingAdded = true;
                AssetDatabaseRuntime.InvalidateMissingInfo();
                Assert.True(AssetDatabaseRuntime.TryInfo(missingGuid, out var added));
                Assert.Equal("Assets/Added.mat", added.Path);
                Assert.Equal(3, calls);
            }
            finally
            {
                AssetDatabaseRuntime.InfoOverride = prevInfoOverride;
                Native.CallOverride = prevOverride;
                AssetDatabaseRuntime.ClearInfoCache();
            }
        }

        sealed class WarningCaptureHandler : ILogHandler
        {
            readonly ILogHandler m_Inner;
            readonly List<string> m_Warnings;

            public WarningCaptureHandler(ILogHandler inner, List<string> warnings)
            {
                m_Inner = inner;
                m_Warnings = warnings;
            }

            public void LogFormat(LogType logType, UnityEngine.Object context, string format, params object[] args)
            {
                if (logType == LogType.Warning)
                    m_Warnings.Add(args != null && args.Length > 0 ? string.Format(format, args) : format);
                m_Inner.LogFormat(logType, context, format, args);
            }

            public void LogException(Exception exception, UnityEngine.Object context) =>
                m_Inner.LogException(exception, context);
        }

        [Fact]
        public void LoadFile_DoesNotWarnOnDanglingMissingGuid_StillWarnsOnUnexpectedAssetInfoError()
        {
            var prevOverride = Native.CallOverride;
            var prevInfoOverride = AssetDatabaseRuntime.InfoOverride;
            var prevHandler = Debug.unityLogger.logHandler;
            var warnings = new List<string>();
            const string missingGuid = "a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4";
            const string brokenGuid = "b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4e5";
            AssetDatabaseRuntime.InfoOverride = null;
            AssetDatabaseRuntime.ClearInfoCache();
            AssetDatabaseRuntime.Clear();
            Native.CallOverride = (method, req) =>
            {
                if (method != "asset-info") return null;
                if (req.Contains(missingGuid, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"native `asset-info` failed: no asset {missingGuid}");
                if (req.Contains(brokenGuid, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("native `asset-info` failed: io error");
                return null;
            };
            Debug.unityLogger.logHandler = new WarningCaptureHandler(prevHandler, warnings);
            try
            {
                // Dangling missing GUID resolves silently to null (matches Unity 6000.0.71f1).
                Assert.Null(AssetDatabaseRuntime.LoadFile(missingGuid));
                Assert.Empty(warnings);

                // Control: genuine unexpected asset-info failure still logs a warning.
                Assert.Null(AssetDatabaseRuntime.LoadFile(brokenGuid));
                var warning = Assert.Single(warnings);
                Assert.Contains("io error", warning);
            }
            finally
            {
                Debug.unityLogger.logHandler = prevHandler;
                AssetDatabaseRuntime.InfoOverride = prevInfoOverride;
                Native.CallOverride = prevOverride;
                AssetDatabaseRuntime.ClearInfoCache();
                AssetDatabaseRuntime.Clear();
            }
        }
    }
}
