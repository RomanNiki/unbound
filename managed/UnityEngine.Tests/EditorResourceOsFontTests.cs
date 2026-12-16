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
    }
}
