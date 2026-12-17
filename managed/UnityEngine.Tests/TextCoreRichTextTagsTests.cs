using System.Collections.Generic;
using UnityEngine;
using UnityEngine.TextCore;
using UnityEngine.TextCore.LowLevel;
using UnityEngine.TextCore.Text;
using Xunit;
using TextGenerationSettings = UnityEngine.TextCore.Text.TextGenerationSettings;
using TextGenerator = UnityEngine.TextCore.Text.TextGenerator;
using TextInfo = UnityEngine.TextCore.Text.TextInfo;

namespace Unbound.Tests
{
    public class TextCoreRichTextTagsTests
    {
        static FontAsset MakeFontAsset(string name, params uint[] unicodes)
        {
            var asset = ScriptableObject.CreateInstance<FontAsset>();
            asset.name = name;
            asset.version = "1.1.0";
            asset.faceInfo = new FaceInfo
            {
                familyName = name,
                styleName = "Regular",
                pointSize = 32f,
                scale = 1f,
                unitsPerEM = 1000,
                lineHeight = 40f,
                ascentLine = 28f,
                capLine = 24f,
                meanLine = 16f,
                baseline = 0f,
                descentLine = -8f,
                tabWidth = 16f,
            };
            asset.atlasPopulationMode = AtlasPopulationMode.Static;
            asset.atlasWidth = 256;
            asset.atlasHeight = 256;
            asset.atlasPadding = 4;
            asset.atlasRenderMode = GlyphRenderMode.SDFAA;
            var atlas = new Texture2D(256, 256, TextureFormat.Alpha8, false);
            asset.atlasTextures = new[] { atlas };
            var mat = new Material(TextShaderUtilities.ShaderRef_MobileSDF) { name = name + " Mat" };
            mat.SetTexture(TextShaderUtilities.ID_MainTex, atlas);
            mat.SetFloat(TextShaderUtilities.ID_GradientScale, 5f);
            asset.material = mat;

            uint glyphId = 1;
            foreach (uint u in unicodes)
            {
                var glyph = new Glyph(glyphId, new GlyphMetrics(16f, 20f, 1f, 20f, 18f), new GlyphRect((int)(glyphId * 20), 0, 16, 20), 1f, 0);
                asset.glyphTable.Add(glyph);
                asset.characterTable.Add(new Character(u, asset, glyph));
                glyphId++;
            }
            asset.ReadFontAssetDefinition();
            return asset;
        }

        static SpriteAsset MakeSpriteAsset(string name, string spriteName, uint unicode = 0xE000u)
        {
            var tex = new Texture2D(128, 64, TextureFormat.RGBA32, false);
            var mat = new Material(TextShaderUtilities.ShaderRef_Sprite) { name = name + " SpriteMat" };
            mat.SetTexture(TextShaderUtilities.ID_MainTex, tex);

            var spriteAsset = ScriptableObject.CreateInstance<SpriteAsset>();
            spriteAsset.name = name;
            spriteAsset.spriteSheet = tex;
            spriteAsset.material = mat;
            spriteAsset.faceInfo = new FaceInfo { pointSize = 32f, scale = 1f, ascentLine = 28f, descentLine = -8f, lineHeight = 36f };

            var glyph = new SpriteGlyph(0, new GlyphMetrics(32f, 32f, 0f, 26f, 32f), new GlyphRect(32, 16, 64, 32), 1f, 0);
            var ch = new SpriteCharacter(unicode, spriteAsset, glyph) { name = spriteName };
            spriteAsset.spriteGlyphTable.Add(glyph);
            spriteAsset.spriteCharacterTable.Add(ch);
            spriteAsset.UpdateLookupTables();
            return spriteAsset;
        }

        static TextGenerationSettings MakeSettings(FontAsset font, TextSettings textSettings, string text) => new TextGenerationSettings
        {
            screenRect = new Rect(0f, 0f, 400f, 100f),
            fontAsset = font,
            textSettings = textSettings,
            fontSize = 32f,
            color = Color.white,
            shouldConvertToLinearSpace = false,
            richText = true,
            text = text,
        };

        [Fact]
        public void SpriteTag_GeneratesSpriteSubmeshUVsTintAndPreferredWidth()
        {
            var font = MakeFontAsset("SpriteTagFont", 'A', 'B', ' ', '_', 0x25A1, 0x2026);
            var spriteAsset = MakeSpriteAsset("IconsSheet", "star");
            var settingsObj = ScriptableObject.CreateInstance<TextSettings>();
            settingsObj.defaultSpriteAsset = spriteAsset;
            MaterialReferenceManager.AddSpriteAsset(spriteAsset);

            var gen = new TextGenerator();
            var info = new TextInfo();

            // Inline sprite by name with explicit color vs tint=1 under <color=#ff0000>.
            var tgs = MakeSettings(font, settingsObj, "A<sprite name=\"star\">B");
            gen.GenerateText(tgs, info);

            Assert.Equal(3, info.characterCount);
            Assert.Equal(1, info.spriteCount);
            Assert.Equal(2, info.materialCount);
            Assert.Equal(TextElementType.Character, info.textElementInfo[0].elementType);
            Assert.Equal(TextElementType.Sprite, info.textElementInfo[1].elementType);
            Assert.Equal(TextElementType.Character, info.textElementInfo[2].elementType);
            Assert.Same(spriteAsset.material, info.meshInfo[1].material);
            Assert.False(info.meshInfo[1].applySDF);
            Assert.Equal(4, info.meshInfo[1].vertexCount);

            // GlyphRect(32, 16, 64, 32) on 128x64 texture -> U in [0.25, 0.75], V in [0.25, 0.75].
            var spriteMesh = info.meshInfo[1];
            Assert.Equal(0.25f, spriteMesh.vertexData[0].uv0.x, 4);
            Assert.Equal(0.25f, spriteMesh.vertexData[0].uv0.y, 4);
            Assert.Equal(0.75f, spriteMesh.vertexData[2].uv0.x, 4);
            Assert.Equal(0.75f, spriteMesh.vertexData[2].uv0.y, 4);
            // Untinted sprite stays white.
            Assert.Equal(new Color32(255, 255, 255, 255), spriteMesh.vertexData[0].color);

            // Control: tint=1 multiplies by active <color>, while tint=0 stays white.
            var tintedInfo = new TextInfo();
            gen.GenerateText(MakeSettings(font, settingsObj, "<color=#FF0000><sprite=\"IconsSheet\" name=\"star\" tint=1></color>"), tintedInfo);
            Assert.Equal(1, tintedInfo.spriteCount);
            Assert.Equal(new Color32(255, 0, 0, 255), tintedInfo.meshInfo[1].vertexData[0].color);

            var untintedInfo = new TextInfo();
            gen.GenerateText(MakeSettings(font, settingsObj, "<color=#FF0000><sprite=0></color>"), untintedInfo);
            Assert.Equal(1, untintedInfo.spriteCount);
            Assert.Equal(new Color32(255, 255, 255, 255), untintedInfo.meshInfo[1].vertexData[0].color);

            // Preferred width includes sprite advance.
            var prefPlain = gen.GetPreferredValues(MakeSettings(font, settingsObj, "AB"), new TextInfo());
            var prefWithSprite = gen.GetPreferredValues(MakeSettings(font, settingsObj, "A<sprite=0>B"), new TextInfo());
            Assert.True(prefWithSprite.x > prefPlain.x + 20f, $"Expected sprite to widen preferred size: {prefWithSprite.x} vs {prefPlain.x}");

            // Invalid sprite index falls back to literal tag text (matching Unity).
            var invalidInfo = new TextInfo();
            gen.GenerateText(MakeSettings(font, settingsObj, "<sprite=99>"), invalidInfo);
            Assert.Equal(0, invalidInfo.spriteCount);
            Assert.True(invalidInfo.characterCount > 1);
        }

        [Fact]
        public void MaterialTag_SwitchesSubmeshAndRestoresOnClose()
        {
            var font = MakeFontAsset("MatTagFont", 'A', 'B', 'C', ' ', '_', 0x25A1, 0x2026);
            var altMat = new Material(font.material) { name = "GlowPreset" };
            int presetHash = TextUtilities.GetHashCodeCaseInSensitive("GlowPreset");
            MaterialReferenceManager.AddFontMaterial(presetHash, altMat);

            var settingsObj = ScriptableObject.CreateInstance<TextSettings>();
            var gen = new TextGenerator();
            var info = new TextInfo();
            gen.GenerateText(MakeSettings(font, settingsObj, "A<material=\"GlowPreset\">B</material>C"), info);

            Assert.Equal(3, info.characterCount);
            Assert.Equal(2, info.materialCount);
            Assert.Equal(0, info.textElementInfo[0].materialReferenceIndex);
            Assert.Equal(1, info.textElementInfo[1].materialReferenceIndex);
            Assert.Equal(0, info.textElementInfo[2].materialReferenceIndex);
            Assert.Same(font.material, info.meshInfo[0].material);
            Assert.Same(altMat, info.meshInfo[1].material);
            Assert.Equal(8, info.meshInfo[0].vertexCount); // A and C
            Assert.Equal(4, info.meshInfo[1].vertexCount); // B
        }

        [Fact]
        public void GradientTag_AppliesCornerColorsAndRestoresOnClose()
        {
            var font = MakeFontAsset("GradTagFont", 'A', 'B', ' ', '_', 0x25A1, 0x2026);
            var gradient = ScriptableObject.CreateInstance<TextColorGradient>();
            gradient.colorMode = ColorGradientMode.FourCornersGradient;
            gradient.topLeft = Color.red;
            gradient.topRight = Color.green;
            gradient.bottomLeft = Color.blue;
            gradient.bottomRight = Color.yellow;
            MaterialReferenceManager.AddColorGradientPreset(TextUtilities.GetHashCodeCaseInSensitive("FourCorner"), gradient);

            var settingsObj = ScriptableObject.CreateInstance<TextSettings>();
            var gen = new TextGenerator();
            var info = new TextInfo();
            gen.GenerateText(MakeSettings(font, settingsObj, "<gradient=\"FourCorner\">A</gradient>B"), info);

            Assert.Equal(2, info.characterCount);
            Assert.True(info.hasMultipleColors);
            var v = info.meshInfo[0].vertexData;
            // Vertex order: 0=BL, 1=TL, 2=TR, 3=BR.
            Assert.Equal(new Color32(0, 0, 255, 255), v[0].color);
            Assert.Equal(new Color32(255, 0, 0, 255), v[1].color);
            Assert.Equal(new Color32(0, 255, 0, 255), v[2].color);
            Assert.Equal((Color32)Color.yellow, v[3].color);
            // After </gradient>, 'B' reverts to white.
            Assert.Equal(new Color32(255, 255, 255, 255), v[4].color);
            Assert.Equal(new Color32(255, 255, 255, 255), v[5].color);

            // Control: under non-white <color>, untinted <gradient> preserves preset RGB while tint=1 multiplies.
            var untintedInfo = new TextInfo();
            gen.GenerateText(MakeSettings(font, settingsObj, "<color=#ff0000><gradient=\"FourCorner\">A</gradient></color>"), untintedInfo);
            Assert.Equal(new Color32(0, 255, 0, 255), untintedInfo.meshInfo[0].vertexData[2].color);

            var tintedInfo = new TextInfo();
            gen.GenerateText(MakeSettings(font, settingsObj, "<color=#ff0000><gradient=\"FourCorner\" tint=1>A</gradient></color>"), tintedInfo);
            Assert.Equal(new Color32(0, 0, 0, 255), tintedInfo.meshInfo[0].vertexData[2].color);
        }

        [Fact]
        public void TextSettings_EnableEmojiSupportControlsEmojiFallbackLookup()
        {
            const uint grinningFace = 0x1F600u;
            var mainFont = MakeFontAsset("EmojiMainFont", 'A', ' ', '_', 0x25A1, 0x2026);
            var emojiFont = MakeFontAsset("EmojiFallbackFont", grinningFace);
            var settingsObj = ScriptableObject.CreateInstance<TextSettings>();
            settingsObj.emojiFallbackTextAssets = new List<UnityEngine.TextCore.Text.TextAsset> { emojiFont };

            var gen = new TextGenerator();
            string emojiStr = char.ConvertFromUtf32((int)grinningFace);

            // Control: enableEmojiSupport = false ignores emojiFallbackTextAssets and falls back to missing glyph.
            settingsObj.enableEmojiSupport = false;
            var disabledInfo = new TextInfo();
            gen.GenerateText(MakeSettings(mainFont, settingsObj, emojiStr), disabledInfo);
            Assert.Equal(1, disabledInfo.characterCount);
            Assert.Same(mainFont, disabledInfo.textElementInfo[0].fontAsset);
            Assert.Equal(0x25A1u, disabledInfo.textElementInfo[0].character);

            // Enabled: enableEmojiSupport = true resolves from emojiFallbackTextAssets.
            settingsObj.enableEmojiSupport = true;
            var enabledInfo = new TextInfo();
            gen.GenerateText(MakeSettings(mainFont, settingsObj, emojiStr), enabledInfo);
            Assert.Equal(1, enabledInfo.characterCount);
            Assert.Same(emojiFont, enabledInfo.textElementInfo[0].fontAsset);
            Assert.Equal(grinningFace, enabledInfo.textElementInfo[0].character);
        }
    }
}
