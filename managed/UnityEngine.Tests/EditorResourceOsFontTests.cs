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
    }
}
