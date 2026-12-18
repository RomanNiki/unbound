using System;
using UnityEngine.U2D;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>
    /// A sprite bound to a packed atlas page (UVs mirrored as the packer flipped it, a variant's
    /// scale), late binding through SpriteAtlasManager, and Sprites.DataUtility's rect rules (the
    /// values the 6000.0.71f1 Editor gives in tests/projects/spriteatlas; the sprites here are
    /// stand-ins of their shapes).
    /// </summary>
    public class SpriteAtlasPackingTests
    {
        /// <summary>A V1 atlas file a Play-entry pack stores is left as it is only when its text is
        /// the same: one that differs only in CRLF line endings is written (with LF), as in the
        /// Editor (tests/projects/spriteatlaseditor v1wholewritecrlf).</summary>
        [Fact]
        public void AFileThatDiffersOnlyInItsLineEndingsIsWritten()
        {
            const string written = "%YAML 1.1\n--- !u!687078895 &1\nSpriteAtlas:\n  m_Name: A\n";
            Assert.True(Unbound.Runtime.AssetFiles.Unchanged(written, written));
            Assert.False(Unbound.Runtime.AssetFiles.Unchanged(written.Replace("\n", "\r\n"), written));
            Assert.False(Unbound.Runtime.AssetFiles.Unchanged(written + "\n", written));
        }

        static Sprite Quad() => Sprite.Create(new Texture2D(8, 4), new Rect(0, 0, 4, 4), new Vector2(0.5f, 0.5f), 1f, 0, SpriteMeshType.FullRect);

        [Fact]
        public void BindingMovesTheUvsToThePageAndMirrorsFlippedSprites()
        {
            var page = new Texture2D(16, 8);
            // The quad's left edge is at -2 units; the page rect starts at 10, so the UV transform's
            // offset is 12 (the pivot 2 pixels in).
            var transform = new Vector4(1f, 12f, 1f, 4f);
            var plain = Quad();
            plain.BindAtlas(page, new Rect(10, 2, 4, 4), transform, SpritePackingMode.Rectangle, SpritePackingRotation.None, new Vector2(16, 8), 1f);
            Assert.True(plain.packed);
            Assert.Same(page, plain.texture);
            Assert.Equal(new Rect(10, 2, 4, 4), plain.textureRect);
            Assert.Equal(10f / 16f, plain.uv[0].x);
            Assert.Equal(6f / 8f, plain.uv[0].y);
            var flipped = Quad();
            flipped.BindAtlas(page, new Rect(10, 2, 4, 4), transform, SpritePackingMode.Tight, SpritePackingRotation.Rotate180, new Vector2(16, 8), 1f);
            Assert.Equal(SpritePackingMode.Tight, flipped.packingMode);
            Assert.Equal(SpritePackingRotation.Rotate180, flipped.packingRotation);
            // Mirrored within the page rect on both axes: the top-left corner samples the bottom-right.
            Assert.Equal(14f / 16f, flipped.uv[0].x, 6);
            Assert.Equal(2f / 8f, flipped.uv[0].y, 6);
            // A variant's half-size page keeps the master's rects and UVs.
            var half = Quad();
            half.BindAtlas(new Texture2D(8, 4), new Rect(10, 2, 4, 4), transform, SpritePackingMode.Rectangle, SpritePackingRotation.None, new Vector2(16, 8), 0.5f);
            Assert.Equal(plain.uv, half.uv);
            Assert.Equal(0.5f, half.spriteAtlasTextureScale);
            Assert.Equal(UnityEngine.Sprites.DataUtility.GetOuterUV(plain), UnityEngine.Sprites.DataUtility.GetOuterUV(half));
        }

        [Fact]
        public void LateBindingSpritesHaveNoTextureAndZeroUvs()
        {
            var sprite = Quad();
            sprite.UnbindTexture();
            Assert.Null(sprite.texture);
            Assert.All(sprite.uv, uv => Assert.Equal(Vector2.zero, uv));
            Assert.False(sprite.packed);
            Assert.Equal(new Vector4(0, 0, 1, 1), UnityEngine.Sprites.DataUtility.GetOuterUV(sprite));
            Assert.Equal(new Vector4(0, 0, 1, 1), UnityEngine.Sprites.DataUtility.GetInnerUV(sprite));
        }

        [Fact]
        public void AtlasRequestsReachListenersAndRegisterTheGivenAtlas()
        {
            Assert.False(SpriteAtlasManager.RequestAtlas("Nobody"));
            string requested = null;
            SpriteAtlas registered = null;
            Action<string, Action<SpriteAtlas>> listener = (tag, register) => { requested = tag; register(null); };
            Action<SpriteAtlas> onRegistered = atlas => registered = atlas;
            SpriteAtlasManager.atlasRequested += listener;
            SpriteAtlasManager.atlasRegistered += onRegistered;
            try
            {
                Assert.True(SpriteAtlasManager.RequestAtlas("Late"));
                Assert.Equal("Late", requested);
                Assert.Null(registered);
            }
            finally
            {
                SpriteAtlasManager.atlasRequested -= listener;
                SpriteAtlasManager.atlasRegistered -= onRegistered;
            }
        }

        [Fact]
        public void PaddingAndOuterUvFollowTheTextureRect()
        {
            // A sprite whose texture rect is its rect: no padding, the rect's UVs.
            var sprite = Quad();
            Assert.Equal(Vector4.zero, UnityEngine.Sprites.DataUtility.GetPadding(sprite));
            Assert.Equal(new Vector4(0, 0, 0.5f, 1f), UnityEngine.Sprites.DataUtility.GetOuterUV(sprite));
        }

        [Fact]
        public void BuiltInMultiAtlasSelectionPrefersMasterThenUnityGuidWordOrder()
        {
            // Unbound's deterministic order among several built-in atlases (Unity leaves it open;
            // it agrees with every case of tests/projects/spriteatlasmultibind).
            // Nibble-reversed 32-bit word order: "90000001..." -> word0 0x10000009 < "10000009..." -> word0 0x90000001,
            // even though ASCII order puts "10000009..." first.
            Assert.True(SpriteAtlasPacking.CompareUnityGuid(
                "90000001000000000000000000000001",
                "10000009000000000000000000000001") < 0);
            Assert.True(SpriteAtlasPacking.CompareUnityGuid(
                "10000009000000000000000000000001",
                "90000001000000000000000000000001") > 0);
            // Case-insensitive equality and tie-break in word 3 (last 8 hex digits).
            Assert.Equal(0, SpriteAtlasPacking.CompareUnityGuid(
                "a1b2c3d4e5f60718293a4b5c6d7e8f90",
                "A1B2C3D4E5F60718293A4B5C6D7E8F90"));
            Assert.True(SpriteAtlasPacking.CompareUnityGuid(
                "000000000000000000000000f0000001",
                "00000000000000000000000010000002") < 0);

            // Master (isVariant == false) always beats variant (isVariant == true) regardless of GUID.
            Assert.True(SpriteAtlasPacking.CompareBuiltInAtlas(
                aIsVariant: false, aGuid: "1000000f000000000000000000000003",
                bIsVariant: true, bGuid: "10000001000000000000000000000003") < 0);

            // Two variants break ties by UnityGUID word order.
            Assert.True(SpriteAtlasPacking.CompareBuiltInAtlas(
                aIsVariant: true, aGuid: "90000002000000000000000000000004",
                bIsVariant: true, bGuid: "10000008000000000000000000000004") < 0);
        }

        sealed class WarningCapture : ILogHandler
        {
            internal readonly System.Collections.Generic.List<string> Warnings = new System.Collections.Generic.List<string>();
            public void LogFormat(LogType type, Object context, string format, params object[] args)
            {
                if (type == LogType.Warning) Warnings.Add(args == null || args.Length == 0 ? format : string.Format(format, args));
            }
            public void LogException(Exception exception, Object context) { }
        }

        [Fact]
        public void OnlyAFirstPlayModeEntryPacksAndALaterOneWarnsWhenAtlasesWerePacked()
        {
            var previous = Debug.unityLogger.logHandler;
            var capture = new WarningCapture();
            Debug.unityLogger.logHandler = capture;
            try
            {
                // Nothing packed before: the entry packs and stores, silently.
                Assert.True(SpriteAtlasPacking.FirstPlayModePack(null, cancelled: false));
                Assert.Empty(capture.Warnings);
                // Packed before (an earlier entry, or an Edit-mode pack): nothing is stored again.
                Assert.False(SpriteAtlasPacking.FirstPlayModePack(3, cancelled: false));
                Assert.Single(capture.Warnings);
                Assert.Contains("does not pack V1 sprite atlases again", capture.Warnings[0]);
                // No atlas packed, or a cancelled pack: nothing stored and nothing to warn about.
                Assert.False(SpriteAtlasPacking.FirstPlayModePack(0, cancelled: false));
                Assert.False(SpriteAtlasPacking.FirstPlayModePack(3, cancelled: true));
                Assert.Single(capture.Warnings);
            }
            finally
            {
                Debug.unityLogger.logHandler = previous;
            }
        }

        [Fact]
        public void APackIsStoredOnlyWhenCompleteAndOverNoUnsavedChanges()
        {
            var previous = Debug.unityLogger.logHandler;
            var capture = new WarningCapture();
            Debug.unityLogger.logHandler = capture;
            try
            {
                Assert.True(SpriteAtlasPacking.MayStorePack("A", complete: true, unsavedChanges: false));
                Assert.Empty(capture.Warnings);
                Assert.False(SpriteAtlasPacking.MayStorePack("B", complete: false, unsavedChanges: false));
                Assert.False(SpriteAtlasPacking.MayStorePack("C", complete: true, unsavedChanges: true));
                Assert.Equal(2, capture.Warnings.Count);
                Assert.Contains("sprite atlas B is packed only in part", capture.Warnings[0]);
                Assert.Contains("sprite atlas C has unsaved changes", capture.Warnings[1]);
            }
            finally
            {
                Debug.unityLogger.logHandler = previous;
            }
            // A pack whose JSON does not say it is complete is not.
            Assert.True(SpriteAtlasPacking.PackJsonIsComplete("{\"guid\":\"a\",\"complete\":true}"));
            Assert.False(SpriteAtlasPacking.PackJsonIsComplete("{\"guid\":\"a\",\"complete\":false}"));
            Assert.False(SpriteAtlasPacking.PackJsonIsComplete("{\"guid\":\"a\"}"));
        }

        sealed class DictResolver : Unbound.Runtime.IReferenceResolver
        {
            readonly System.Collections.Generic.Dictionary<long, Object> m_ById = new System.Collections.Generic.Dictionary<long, Object>();
            public void Add(long id, Object obj) => m_ById[id] = obj;
            public Object Resolve(Unbound.Runtime.ObjectRef reference, Type expected) =>
                m_ById.TryGetValue(reference.FileId, out var obj) && (expected == null || expected.IsInstanceOfType(obj)) ? obj : null;
        }

        [Fact]
        public void SerializedBundleSpriteAtlasLateBindsWaitingSpriteAndAnswersCanBindTo()
        {
            using var scope = SpriteAtlasPacking.ScopeForTests();
            var page = new Texture2D(64, 32) { hideFlags = HideFlags.HideAndDontSave };
            var resolver = new DictResolver();
            resolver.Add(100, page);

            // A late-bound AssetBundle sprite with m_RD.texture == null, m_AtlasTags, and binary GUID m_RenderDataKey.
            // 4 quad vertices: stream 0 = 4x float3 positions (48 bytes), stream 1 = 4x float2 UVs (32 bytes) = 80 bytes.
            string vertHex =
                "00000000" + "00000000" + "00000000" +
                "0000803f" + "00000000" + "00000000" +
                "00000000" + "0000803f" + "00000000" +
                "0000803f" + "0000803f" + "00000000" +
                new string('0', 64);
            string emptyChannel =
                "      - stream: 0\n" +
                "        offset: 0\n" +
                "        format: 0\n" +
                "        dimension: 0\n";
            string uv0Channel =
                "      - stream: 1\n" +
                "        offset: 0\n" +
                "        format: 0\n" +
                "        dimension: 2\n";
            string channelsYaml =
                "      - stream: 0\n" +
                "        offset: 0\n" +
                "        format: 0\n" +
                "        dimension: 3\n" +
                string.Concat(System.Linq.Enumerable.Repeat(emptyChannel, 3)) +
                uv0Channel +
                string.Concat(System.Linq.Enumerable.Repeat(emptyChannel, 9));
            string spriteYaml = @"Sprite:
  m_Name: SkipFrame
  m_Rect:
    serializedVersion: 2
    x: 0
    y: 0
    width: 16
    height: 8
  m_Pivot: {x: 0.5, y: 0.5}
  m_Border: {x: 2, y: 2, z: 2, w: 2}
  m_PixelsToUnits: 100
  m_Extrude: 0
  m_IsPolygon: 0
  m_RenderDataKey:
    first:
      data[0]: 173707566
      data[1]: 287454020
      data[2]: 305419896
      data[3]: 4022250974
    second: 21300000
  m_AtlasTags:
  - CommonReusableUIAtlas
  m_SpriteAtlas: {fileID: 0}
  m_RD:
    serializedVersion: 3
    texture: {fileID: 0}
    alphaTexture: {fileID: 0}
    textureRect:
      serializedVersion: 2
      x: 0
      y: 0
      width: 16
      height: 8
    textureRectOffset: {x: 0, y: 0}
    atlasRectOffset: {x: -1, y: -1}
    settingsRaw: 64
    uvTransform: {x: 100, y: 8, z: 100, w: 4}
    downscaleMultiplier: 1
    m_IndexBuffer: 000001000200020001000300
    m_SubMeshes:
    - serializedVersion: 2
      firstByte: 0
      indexCount: 6
      topology: 0
      baseVertex: 0
      firstVertex: 0
      vertexCount: 4
    m_VertexData:
      serializedVersion: 3
      m_VertexCount: 4
      m_Channels:
" + channelsYaml + "      m_DataSize: 80\n      _typelessdata: " + vertHex + "\n";

            string otherSpriteYaml = spriteYaml.Replace("second: 21300000", "second: 99999999");

            string atlasYaml = @"SpriteAtlas:
  m_Name: CommonReusableUIAtlas
  m_Tag: CommonReusableUIAtlas
  m_IsVariant: 0
  m_MasterAtlas: {fileID: 0}
  m_PackedSprites: []
  m_PackedSpriteNamesToIndex: []
  m_RenderDataMap:
  - first:
      first:
        data[0]: 173707566
        data[1]: 287454020
        data[2]: 305419896
        data[3]: 4022250974
      second: 21300000
    second:
      texture: {fileID: 100}
      alphaTexture: {fileID: 0}
      textureRect:
        x: 16
        y: 8
        width: 16
        height: 8
      textureRectOffset: {x: 0, y: 0}
      uvTransform: {x: 100, y: 24, z: 100, w: 12}
      downscaleMultiplier: 1
      settingsRaw: 1
";

            var sprite = (Sprite)System.Activator.CreateInstance(typeof(Sprite), nonPublic: true);
            var otherSprite = (Sprite)System.Activator.CreateInstance(typeof(Sprite), nonPublic: true);
            var atlas = new SpriteAtlas { name = "CommonReusableUIAtlas", hideFlags = HideFlags.HideAndDontSave };
            sprite.hideFlags = HideFlags.HideAndDontSave;
            otherSprite.hideFlags = HideFlags.HideAndDontSave;

            string requestedTag = null;
            SpriteAtlas registeredAtlas = null;
            void Listener(string tag, Action<SpriteAtlas> register)
            {
                requestedTag = tag;
                atlas.ReadSerialized(TestYaml.DocumentBody(atlasYaml), resolver);
                register(atlas);
            }
            void OnRegistered(SpriteAtlas a) => registeredAtlas = a;

            SpriteAtlasManager.atlasRequested += Listener;
            SpriteAtlasManager.atlasRegistered += OnRegistered;
            try
            {
                sprite.ReadSerialized(TestYaml.DocumentBody(spriteYaml), resolver);
                otherSprite.ReadSerialized(TestYaml.DocumentBody(otherSpriteYaml), resolver);
                Assert.Null(sprite.texture);
                Assert.False(sprite.packed);

                SpriteAtlasPacking.DispatchRequests();

                Assert.Equal("CommonReusableUIAtlas", requestedTag);
                Assert.Same(atlas, registeredAtlas);
                Assert.Same(page, sprite.texture);
                Assert.True(sprite.packed);
                Assert.True(atlas.CanBindTo(sprite));
                Assert.Equal(new Rect(16, 8, 16, 8), sprite.textureRect);
                Assert.Equal(new Vector4(16f / 64f, 8f / 32f, 32f / 64f, 16f / 32f),
                    UnityEngine.Sprites.DataUtility.GetOuterUV(sprite));

                // Control: sprite with an absent render-data key stays unbound.
                Assert.Null(otherSprite.texture);
                Assert.False(atlas.CanBindTo(otherSprite));
            }
            finally
            {
                SpriteAtlasManager.atlasRequested -= Listener;
                SpriteAtlasManager.atlasRegistered -= OnRegistered;
                Object.DestroyImmediate(sprite);
                Object.DestroyImmediate(otherSprite);
                Object.DestroyImmediate(atlas);
                Object.DestroyImmediate(page);
            }
        }
    }
}
