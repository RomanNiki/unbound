using System;
using System.Collections.Generic;
using Unbound.Runtime;
using Xunit;

namespace UnityEngine.Tests
{
    public class EditorResourceOsFontTests
    {
        [Fact]
        public void EditorResourceOsFontWithoutEmbeddedDataOpensByFontNamesWithoutError()
        {
            var prevCall = NativeGlyphSource.s_CallForTests;
            var calls = new List<string>();
            try
            {
                NativeGlyphSource.ClearCache();
                NativeGlyphSource.s_CallForTests = req =>
                {
                    calls.Add(req);
                    if (req.Contains("\"editorResource\"", StringComparison.Ordinal))
                        throw new InvalidOperationException("must not call editorResource open when m_FontData is empty");
                    return "{\"handle\":77,\"unitsPerEm\":2048,\"ascender\":1854,\"descender\":-434,\"lineGap\":67,\"yMax\":2048,\"yMin\":-434,\"family\":\"Liberation Sans\",\"style\":\"Regular\",\"path\":\"/usr/share/fonts/LiberationSans.ttf\",\"found\":true}";
                };

                var names = new[] { "Unity", "Verdana", "Lucida Grande", "Arial", "Liberation Sans" };
                var font = Font.UaFromEditorResource(90001, "System Warning", 24f, names, hasEmbeddedData: false);
                try
                {
                    Assert.Equal("System Warning", font.name);
                    Assert.Equal(90001, font.m_UaEditorResourceId);
                    Assert.Equal(names, font.fontNames);
                    Assert.True(font.dynamic);
                    Assert.Single(calls);
                    Assert.Contains("\"names\"", calls[0]);
                }
                finally
                {
                    Object.DestroyImmediate(font);
                }
            }
            finally
            {
                NativeGlyphSource.s_CallForTests = prevCall;
                NativeGlyphSource.ClearCache();
            }
        }

        [Fact]
        public void SerializedBundleFontWithEmbeddedFontDataOpensDynamicGlyphSource()
        {
            var prevCall = NativeGlyphSource.s_CallForTests;
            var calls = new List<string>();
            try
            {
                NativeGlyphSource.ClearCache();
                NativeGlyphSource.s_CallForTests = req =>
                {
                    calls.Add(req);
                    return "{\"handle\":88,\"unitsPerEm\":1000,\"ascender\":850,\"descender\":-150,\"lineGap\":100,\"yMax\":850,\"yMin\":-150,\"family\":\"BundleDisplay\",\"style\":\"Bold\",\"found\":true}";
                };

                byte[] sampleSfnt = { 0x4F, 0x54, 0x54, 0x4F, 0x00, 0x01, 0x02, 0x03 };
                var body = new YNode
                {
                    Kind = YKind.Map,
                    Keys = new[] { "m_Name", "m_FontData" },
                    Values = new[]
                    {
                        new YNode { Kind = YKind.Scalar, Scalar = "BundleDisplay-Bold" },
                        new YNode { Kind = YKind.Scalar, RawBytes = sampleSfnt },
                    },
                };
                var font = new Font { name = "BundleDisplay-Bold" };
                try
                {
                    font.ReadSerialized(body, NullReferenceResolver.Instance);
                    Assert.True(font.dynamic);
                    Assert.NotNull(font.m_Source);
                    Assert.IsType<NativeGlyphSource>(font.m_Source);
                    Assert.Single(calls);
                    Assert.Contains("\"data\":\"T1RUTwABAgM=\"", calls[0]);
                }
                finally
                {
                    Object.DestroyImmediate(font);
                }

                // Control: custom font without m_FontData stays non-dynamic with no native open call.
                var customBody = new YNode
                {
                    Kind = YKind.Map,
                    Keys = new[] { "m_Name", "m_FontSize" },
                    Values = new[]
                    {
                        new YNode { Kind = YKind.Scalar, Scalar = "BitmapFont" },
                        new YNode { Kind = YKind.Scalar, Scalar = "24" },
                    },
                };
                var customFont = new Font { name = "BitmapFont" };
                try
                {
                    customFont.ReadSerialized(customBody, NullReferenceResolver.Instance);
                    Assert.False(customFont.dynamic);
                    Assert.Null(customFont.m_Source);
                    Assert.Single(calls);
                }
                finally
                {
                    Object.DestroyImmediate(customFont);
                }

                // Dynamic bundled font with resolved m_DefaultMaterial + placeholder m_Texture:
                // EnsureMaterial must still create m_Atlas and bind Atlas.Texture onto m_Material.
                var placeholderTex = new Texture2D(2, 2);
                var bundledMat = new Material(Shader.Find("GUI/Text Shader") ?? Shader.Create("GUI/Text Shader", 3000))
                {
                    name = "Font Material",
                    mainTexture = placeholderTex,
                };
                var matBody = new YNode
                {
                    Kind = YKind.Map,
                    Keys = new[] { "m_Name", "m_DefaultMaterial", "m_Texture", "m_FontData" },
                    Values = new[]
                    {
                        new YNode { Kind = YKind.Scalar, Scalar = "BundleDisplay-WithMat" },
                        new YNode { Kind = YKind.Map, Keys = new[] { "fileID" }, Values = new[] { new YNode { Kind = YKind.Scalar, Scalar = "2100000" } } },
                        new YNode { Kind = YKind.Map, Keys = new[] { "fileID" }, Values = new[] { new YNode { Kind = YKind.Scalar, Scalar = "2800000" } } },
                        new YNode { Kind = YKind.Scalar, RawBytes = sampleSfnt },
                    },
                };
                var fontWithMat = new Font { name = "BundleDisplay-WithMat" };
                try
                {
                    var resolver = new FixedResolver(new Dictionary<long, Object>
                    {
                        [2100000] = bundledMat,
                        [2800000] = placeholderTex,
                    });
                    fontWithMat.ReadSerialized(matBody, resolver);
                    Assert.True(fontWithMat.dynamic);
                    Assert.NotNull(fontWithMat.Atlas);
                    Assert.Same(bundledMat, fontWithMat.material);
                    Assert.Same(fontWithMat.Atlas.Texture, bundledMat.mainTexture);
                    Assert.NotNull(fontWithMat.characterInfo);
                    fontWithMat.RequestCharactersInTexture("A");
                    fontWithMat.GetCharacterInfo('A', out _);
                }
                finally
                {
                    Object.DestroyImmediate(fontWithMat);
                    Object.DestroyImmediate(bundledMat);
                    Object.DestroyImmediate(placeholderTex);
                }

                // Baked/static font with non-empty m_CharacterRects and retained m_FontData:
                // must remain non-dynamic and preserve serialized m_CharacterRects without opening m_Source.
                int callsBeforeBaked = calls.Count;
                var bakedBody = new YNode
                {
                    Kind = YKind.Map,
                    Keys = new[] { "m_Name", "m_FontData", "m_CharacterRects" },
                    Values = new[]
                    {
                        new YNode { Kind = YKind.Scalar, Scalar = "BakedFont" },
                        new YNode { Kind = YKind.Scalar, RawBytes = sampleSfnt },
                        new YNode
                        {
                            Kind = YKind.Seq,
                            Items = new[]
                            {
                                new YNode
                                {
                                    Kind = YKind.Map,
                                    Keys = new[] { "index", "advance" },
                                    Values = new[]
                                    {
                                        new YNode { Kind = YKind.Scalar, Scalar = "65" },
                                        new YNode { Kind = YKind.Scalar, Scalar = "12" },
                                    },
                                },
                            },
                        },
                    },
                };
                var bakedFont = new Font { name = "BakedFont" };
                try
                {
                    bakedFont.ReadSerialized(bakedBody, NullReferenceResolver.Instance);
                    Assert.False(bakedFont.dynamic);
                    Assert.Null(bakedFont.m_Source);
                    Assert.Equal(callsBeforeBaked, calls.Count);
                    var ci = Assert.Single(bakedFont.characterInfo);
                    Assert.Equal(65, ci.index);
                }
                finally
                {
                    Object.DestroyImmediate(bakedFont);
                }
            }
            finally
            {
                NativeGlyphSource.s_CallForTests = prevCall;
                NativeGlyphSource.ClearCache();
            }
        }

        sealed class NullReferenceResolver : IReferenceResolver
        {
            internal static readonly NullReferenceResolver Instance = new NullReferenceResolver();
            public Object Resolve(ObjectRef reference, Type expectedType) => null;
        }

        sealed class FixedResolver : IReferenceResolver
        {
            readonly Dictionary<long, Object> m_ById;
            internal FixedResolver(Dictionary<long, Object> byId) => m_ById = byId;
            public Object Resolve(ObjectRef reference, Type expectedType) =>
                m_ById.TryGetValue(reference.FileId, out var obj) ? obj : null;
        }
    }
}
