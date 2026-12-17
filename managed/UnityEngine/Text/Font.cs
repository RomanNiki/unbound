using System;
using System.Collections.Generic;
using System.Text.Json;
using Unbound.Runtime;

namespace UnityEngine
{
    /// <summary>
    /// A font: a dynamic font renders glyphs from a TrueType/OpenType face (project font, the built-in
    /// LegacyRuntime.ttf or an OS font) into its texture on request, as Unity's FreeType-based dynamic
    /// fonts do; a custom (.fontsettings) font maps characters to rectangles of its own texture.
    /// </summary>
    [ClassId(128)]
    public sealed partial class Font : Object
    {
        public delegate void FontTextureRebuildCallback();

        /// <summary>Raised when any dynamic font's texture is rebuilt: glyph uvs obtained before are stale.</summary>
        public static event Action<Font> textureRebuilt;

        sealed class FontState : Unbound.Runtime.ISharedAssetState
        {
            internal float m_FontSize;
            internal float m_Ascent;
            internal float m_Descent;
            internal float m_LineSpacing;
            internal string[] m_FontNames = Array.Empty<string>();
            internal Material m_Material;
            internal Texture m_Texture;
            internal bool m_Dynamic;
            internal bool m_ShouldRoundAdvanceValue = true;
            internal int m_CharacterPadding = 1;
            internal int m_CharacterSpacing;
            internal int m_RenderingMode;
            internal int m_AsciiStartOffset;
            internal float m_Tracking = 1f;
            internal readonly List<CharacterInfo> m_CharacterRects = new List<CharacterInfo>();
            internal readonly List<Font> m_FallbackFonts = new List<Font>();
            internal string[] m_FallbackGuids = Array.Empty<string>();
            internal GlyphSource m_Source;
            internal FontAtlas m_Atlas;
            internal string m_ImportedGuid;
            internal long m_UaEditorResourceId;
            internal FontTextureRebuildCallback m_FontTextureRebuildCallback;
        }
        readonly FontState m_State = new FontState();

        event FontTextureRebuildCallback m_FontTextureRebuildCallback
        {
            add => m_State.m_FontTextureRebuildCallback += value;
            remove => m_State.m_FontTextureRebuildCallback -= value;
        }

        // Serialized state, as Unity's Font keeps it: metrics at m_FontSize.
        internal float m_FontSize { get => m_State.m_FontSize; set => m_State.m_FontSize = value; }
        internal float m_Ascent { get => m_State.m_Ascent; set => m_State.m_Ascent = value; }
        internal float m_Descent { get => m_State.m_Descent; set => m_State.m_Descent = value; }
        internal float m_LineSpacing { get => m_State.m_LineSpacing; set => m_State.m_LineSpacing = value; }
        internal string[] m_FontNames { get => m_State.m_FontNames; set => m_State.m_FontNames = value; }
        internal Material m_Material { get => m_State.m_Material; set => m_State.m_Material = value; }
        internal Texture m_Texture { get => m_State.m_Texture; set => m_State.m_Texture = value; }
        internal bool m_Dynamic { get => m_State.m_Dynamic; set => m_State.m_Dynamic = value; }
        internal bool m_ShouldRoundAdvanceValue { get => m_State.m_ShouldRoundAdvanceValue; set => m_State.m_ShouldRoundAdvanceValue = value; }
        internal int m_CharacterPadding { get => m_State.m_CharacterPadding; set => m_State.m_CharacterPadding = value; }
        /// <summary>Texels kept free beside each glyph's cell in a dynamic font texture.</summary>
        internal int m_CharacterSpacing { get => m_State.m_CharacterSpacing; set => m_State.m_CharacterSpacing = value; }
        /// <summary>The importer's FontRenderingMode (Smooth 0, HintedSmooth, HintedRaster, OSDefault).</summary>
        internal int m_RenderingMode { get => m_State.m_RenderingMode; set => m_State.m_RenderingMode = value; }
        internal int m_AsciiStartOffset { get => m_State.m_AsciiStartOffset; set => m_State.m_AsciiStartOffset = value; }
        internal float m_Tracking { get => m_State.m_Tracking; set => m_State.m_Tracking = value; }
        /// <summary>A custom font's characters (m_CharacterRects).</summary>
        internal List<CharacterInfo> m_CharacterRects => m_State.m_CharacterRects;
        internal List<Font> m_FallbackFonts => m_State.m_FallbackFonts;
        internal string[] m_FallbackGuids { get => m_State.m_FallbackGuids; set => m_State.m_FallbackGuids = value; }

        /// <summary>The face a dynamic font renders from; null for custom fonts.</summary>
        internal GlyphSource m_Source { get => m_State.m_Source; set => m_State.m_Source = value; }
        FontAtlas m_Atlas { get => m_State.m_Atlas; set => m_State.m_Atlas = value; }
        internal string m_ImportedGuid { get => m_State.m_ImportedGuid; set => m_State.m_ImportedGuid = value; }

        public Font()
        {
        }

        /// <summary>A font named <paramref name="name"/>: an empty custom font (not dynamic, no
        /// characters, ascent 0, line spacing <see cref="NewFontLineSpacing"/>; measured, a script
        /// fills it through characterInfo and material, tests/projects/textmesh), or for a path, a
        /// dynamic font of that file.</summary>
        public Font(string name)
        {
            m_Name = name ?? "";
            if (string.IsNullOrEmpty(System.IO.Path.GetDirectoryName(name ?? "")))
                m_LineSpacing = NewFontLineSpacing;
            else
                InitFromSource(NativeGlyphSource.OpenFile(name), 16, System.IO.Path.GetFileNameWithoutExtension(name));
        }

        /// <summary>The line spacing of a font made by <c>new Font(name)</c>, in pixels (measured:
        /// TextMesh lines of such a font step 0.1 font pixels apart, tests/projects/textmesh).</summary>
        internal const float NewFontLineSpacing = 0.1f;

        /// <summary>A dynamic font over a face (the importers and tests).</summary>
        internal Font(GlyphSource source, int fontSize, string name)
        {
            m_Name = name ?? "";
            InitFromSource(source, fontSize, name);
        }

        internal void InitFromSource(GlyphSource source, int fontSize, string familyName, int ascentCalculationMode = 1)
        {
            m_Source = source;
            m_Dynamic = source != null;
            m_FontSize = fontSize;
            if (source != null)
            {
                float scale = fontSize / (float)Math.Max(1, source.UnitsPerEm);
                float ascender = ascentCalculationMode == 1 ? source.Ascender : source.YMax;
                m_Ascent = ascender * scale;
                m_Descent = source.Descender * scale;
                m_LineSpacing = (source.Ascender - source.Descender + source.LineGap) * scale;
                if (m_FontNames.Length == 0)
                    m_FontNames = new[] { string.IsNullOrEmpty(source.Family) ? familyName ?? "" : source.Family };
            }
            EnsureMaterial();
        }

        void EnsureMaterial()
        {
            if (m_Source == null) return;
            m_Atlas ??= new FontAtlas(this);
            if (m_Material == null)
            {
                var shader = Shader.Find("GUI/Text Shader") ?? Shader.Create("GUI/Text Shader", 3000);
                m_Material = new Material(shader) { name = "Font Material", mainTexture = m_Atlas.Texture };
                m_Material.IsPersistentAsset = IsPersistentAsset;
            }
            else if (m_Material.mainTexture == null || m_Material.mainTexture == m_Texture)
            {
                m_Material.mainTexture = m_Atlas.Texture;
            }
            m_Texture = m_Atlas.Texture;
        }

        internal FontAtlas Atlas
        {
            get
            {
                if (m_Atlas == null && m_Source != null) EnsureMaterial();
                return m_Atlas;
            }
        }

        public Material material
        {
            get => m_Material;
            set => m_Material = value;
        }

        public string[] fontNames
        {
            get => (string[])m_FontNames.Clone();
            set => m_FontNames = value != null ? (string[])value.Clone() : Array.Empty<string>();
        }

        public bool dynamic => m_Dynamic;

        public int ascent => (int)m_Ascent;

        public int fontSize => (int)m_FontSize;

        public int lineHeight => (int)m_LineSpacing;

        public CharacterInfo[] characterInfo
        {
            get => m_Source != null ? Atlas.CharacterInfos() : m_CharacterRects.ToArray();
            set
            {
                m_CharacterRects.Clear();
                if (value != null) m_CharacterRects.AddRange(value);
            }
        }

        [Obsolete("Font.textureRebuildCallback has been deprecated. Use Font.textureRebuilt instead.")]
        public FontTextureRebuildCallback textureRebuildCallback
        {
            get => m_State.m_FontTextureRebuildCallback;
            set => m_State.m_FontTextureRebuildCallback = value;
        }

        public static Font CreateDynamicFontFromOSFont(string fontname, int size) => CreateDynamicFontFromOSFont(new[] { fontname }, size);

        public static Font CreateDynamicFontFromOSFont(string[] fontnames, int size)
        {
            var names = fontnames ?? Array.Empty<string>();
            var font = new Font(NativeGlyphSource.OpenNames(names), size, names.Length > 0 ? names[0] : "");
            font.m_FontNames = (string[])names.Clone();
            return font;
        }

        internal static void InvokeTextureRebuilt_Internal(Font font)
        {
            textureRebuilt?.Invoke(font);
            font.m_State.m_FontTextureRebuildCallback?.Invoke();
        }

        public static int GetMaxVertsForString(string str) => str.Length * 4 + 4;

        internal static Font GetDefault() => BuiltinFonts.LegacyRuntime;

        public bool HasCharacter(char c) => HasCharacter((int)c);

        /// <summary>A dynamic font answers true for every character above U+001F, whether a face
        /// has it or not (Unity 6000.0.71f1, tests/projects/glyphraster); a font with a fixed
        /// character set looks in its characters.</summary>
        internal bool HasCharacter(int c)
        {
            if (m_Dynamic && Compat.LegacyGlyphRasterMeasured) return c > 0x1F;
            if (m_Source != null) return m_Source.HasCharacter(c);
            foreach (var info in m_CharacterRects)
                if (info.index == c) return true;
            return false;
        }

        public static string[] GetOSInstalledFontNames() => OsFonts().Names ?? Array.Empty<string>();

        public static string[] GetPathsToOSFonts() => OsFonts().Paths ?? Array.Empty<string>();

        internal static string[] GetOSFallbacks() => (string[])NativeGlyphSource.OsFallbackNames.Clone();

        internal sealed class OsFontList
        {
            public string[] Names { get; set; } = Array.Empty<string>();
            public string[] Paths { get; set; } = Array.Empty<string>();
            public OsFace[] Faces { get; set; } = Array.Empty<OsFace>();

            Dictionary<string, List<OsFace>> m_FacesByFamily;

            internal List<OsFace> FacesOfFamily(string family)
            {
                if (string.IsNullOrEmpty(family)) return null;
                var map = m_FacesByFamily;
                if (map == null)
                {
                    var faces = Faces ?? Array.Empty<OsFace>();
                    map = new Dictionary<string, List<OsFace>>(Math.Max(16, faces.Length / 2), StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < faces.Length; i++)
                    {
                        var face = faces[i];
                        if (face == null || string.IsNullOrEmpty(face.Family)) continue;
                        if (!map.TryGetValue(face.Family, out var list))
                            map[face.Family] = list = new List<OsFace>(2);
                        list.Add(face);
                    }
                    m_FacesByFamily = map;
                }
                return map.TryGetValue(family, out var found) ? found : null;
            }
        }

        internal sealed class OsFace
        {
            public string Family { get; set; }
            public string Style { get; set; }
            public string Path { get; set; }
            public int Index { get; set; }
        }

        static OsFontList s_OsFonts;

        /// <summary>The OS's installed font faces, listed once.</summary>
        internal static OsFontList OsFonts()
        {
            if (s_OsFonts != null) return s_OsFonts;
            try
            {
                string reply = Native.Call("font-os-fonts", "{}");
                using var doc = JsonDocument.Parse(reply);
                var r = doc.RootElement;
                var list = new OsFontList();
                if (r.TryGetProperty("names", out var p) && p.ValueKind == JsonValueKind.Array)
                {
                    var arr = new string[p.GetArrayLength()];
                    int i = 0;
                    foreach (var el in p.EnumerateArray()) arr[i++] = el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "") : "";
                    list.Names = arr;
                }
                if (r.TryGetProperty("paths", out p) && p.ValueKind == JsonValueKind.Array)
                {
                    var arr = new string[p.GetArrayLength()];
                    int i = 0;
                    foreach (var el in p.EnumerateArray()) arr[i++] = el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "") : "";
                    list.Paths = arr;
                }
                if (r.TryGetProperty("faces", out p) && p.ValueKind == JsonValueKind.Array)
                {
                    var arr = new OsFace[p.GetArrayLength()];
                    int i = 0;
                    foreach (var el in p.EnumerateArray())
                    {
                        var f = new OsFace();
                        if (el.TryGetProperty("family", out var fp) && fp.ValueKind == JsonValueKind.String) f.Family = fp.GetString();
                        if (el.TryGetProperty("style", out fp) && fp.ValueKind == JsonValueKind.String) f.Style = fp.GetString();
                        if (el.TryGetProperty("path", out fp) && fp.ValueKind == JsonValueKind.String) f.Path = fp.GetString();
                        if (el.TryGetProperty("index", out fp) && fp.ValueKind == JsonValueKind.Number) f.Index = fp.GetInt32();
                        arr[i++] = f;
                    }
                    list.Faces = arr;
                }
                s_OsFonts = list;
            }
            catch (Exception)
            {
                s_OsFonts = new OsFontList();
            }
            return s_OsFonts;
        }

        public bool GetCharacterInfo(char ch, out CharacterInfo info, int size, FontStyle style)
        {
            if (m_Source == null)
            {
                foreach (var c in m_CharacterRects)
                {
                    if (c.index == ch)
                    {
                        info = c;
                        return true;
                    }
                }
                info = default;
                return false;
            }
            return Atlas.TryGetCharacterInfo(ch, TextureRequestPixelSize(size), size, style, out info);
        }

        public bool GetCharacterInfo(char ch, out CharacterInfo info, int size) => GetCharacterInfo(ch, out info, size, FontStyle.Normal);

        public bool GetCharacterInfo(char ch, out CharacterInfo info) => GetCharacterInfo(ch, out info, 0, FontStyle.Normal);

        public void RequestCharactersInTexture(string characters, int size, FontStyle style)
        {
            if (m_Source == null || string.IsNullOrEmpty(characters)) return;
            var keys = new List<GlyphKey>(characters.Length);
            int pixelSize = TextureRequestPixelSize(size);
            for (int i = 0; i < characters.Length; i++)
            {
                int c = characters[i];
                if (char.IsHighSurrogate(characters, i) && i + 1 < characters.Length && char.IsLowSurrogate(characters[i + 1]))
                    c = char.ConvertToUtf32(characters[i], characters[++i]);
                keys.Add(new GlyphKey(c, pixelSize, style));
            }
            // Characters without pixels (a space) get a cell of padding too (measured: their
            // CharacterInfo has the padding's uvs, tests/projects/textmesh).
            Atlas.Request(keys);
        }

        public void RequestCharactersInTexture(string characters, int size) => RequestCharactersInTexture(characters, size, FontStyle.Normal);

        public void RequestCharactersInTexture(string characters) => RequestCharactersInTexture(characters, 0, FontStyle.Normal);

        /// <summary>The pixel size a request renders at: 0 is the font's own size.</summary>
        internal int PixelSize(int size) => size <= 0 || !m_Dynamic ? Math.Max(1, (int)m_FontSize) : size;

        int TextureRequestPixelSize(int size)
        {
            int pixels = PixelSize(size);
            return m_Dynamic ? Compat.LegacyFontAtlasPixelSize(pixels) : pixels;
        }

        /// <summary>Ascent, descent and line spacing at a pixel size (Unity scales its m_FontSize metrics).</summary>
        internal float AscentAt(int size) => m_Dynamic ? m_Ascent * size / Math.Max(1f, m_FontSize) : m_Ascent;
        internal float DescentAt(int size) => m_Dynamic ? m_Descent * size / Math.Max(1f, m_FontSize) : m_Descent;
        internal float LineSpacingAt(int size) => m_Dynamic ? m_LineSpacing * size / Math.Max(1f, m_FontSize) : m_LineSpacing;

        /// <summary>The glyph sources to try for a character, first one having it: the face, the
        /// fallback fonts, then OS faces of the font names and the OS fallback families.</summary>
        internal IEnumerable<GlyphSource> Sources()
        {
            var own = m_Source as NativeGlyphSource;
            bool ownGlyphs = m_Source != null && (own == null || own.HasGlyphData);
            if (ownGlyphs) yield return m_Source;
            ResolveFallbacks();
            foreach (var fallback in m_FallbackFonts)
                if (fallback != null && fallback != this && fallback.m_Source != null)
                    yield return fallback.m_Source;
            if (!Compat.LegacyGlyphRasterMeasured)
            {
                var os = NativeGlyphSource.OsFallback;
                if (os != null) yield return os;
                yield break;
            }
            // The font's own face answers to its family name before an installed face of that name.
            foreach (var name in m_FontNames)
            {
                if (ownGlyphs && string.Equals(name, m_Source.Family, StringComparison.OrdinalIgnoreCase)) continue;
                var face = NativeGlyphSource.OsFace(name);
                if (face != null && face != m_Source) yield return face;
            }
            var fallbacks = NativeGlyphSource.LegacyOsFallback;
            if (fallbacks != null) yield return fallbacks;
        }

        void ResolveFallbacks()
        {
            if (m_FallbackGuids.Length == 0) return;
            var guids = m_FallbackGuids;
            m_FallbackGuids = Array.Empty<string>();
            foreach (var guid in guids)
            {
                try
                {
                    if (AssetDatabaseRuntime.LoadMain(guid, typeof(Font)) is Font f) m_FallbackFonts.Add(f);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound: fallback font {guid} of '{m_Name}': {e.Message}");
                }
            }
        }

        /// <summary>A custom font (.fontsettings) or a font serialized in an asset file.</summary>
        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_Source = null;
            m_Atlas = null;
            m_ImportedGuid = null;
            m_FallbackFonts.Clear();
            m_FallbackGuids = Array.Empty<string>();
            m_LineSpacing = body.Float("m_LineSpacing");
            m_FontSize = body.Float("m_FontSize", 16f);
            m_Ascent = body.Float("m_Ascent");
            m_Descent = body.Float("m_Descent");
            m_AsciiStartOffset = body.Int("m_AsciiStartOffset");
            m_Tracking = body.Float("m_Tracking", 1f);
            m_CharacterPadding = body.Int("m_CharacterPadding", 1);
            m_CharacterSpacing = body.Int("m_CharacterSpacing");
            m_ShouldRoundAdvanceValue = body.Bool("m_ShouldRoundAdvanceValue", true);
            m_Material = resolver.Resolve(body.Ref("m_DefaultMaterial"), typeof(Material)) as Material;
            m_Texture = resolver.Resolve(body.Ref("m_Texture"), typeof(Texture)) as Texture;
            var names = new List<string>();
            foreach (var n in body.Get("m_FontNames")?.Seq() ?? Array.Empty<YNode>()) names.Add(n.AsString());
            m_FontNames = names.ToArray();
            m_CharacterRects.Clear();
            foreach (var rect in body.Get("m_CharacterRects")?.Seq() ?? Array.Empty<YNode>())
            {
                var info = new CharacterInfo
                {
                    index = rect.Int("index"),
#pragma warning disable 618
                    uv = ReadRect(rect.Get("uv")),
                    vert = ReadRect(rect.Get("vert")),
                    width = rect.Float("advance", rect.Float("width")),
                    flipped = rect.Bool("flipped"),
#pragma warning restore 618
                };
                m_CharacterRects.Add(info);
            }
            m_Dynamic = false;
            bool isDynamicData = m_CharacterRects.Count == 0 && body.Int("m_ConvertCase", -2) == -2;
            var fontData = isDynamicData ? body.HexBytes("m_FontData") : Array.Empty<byte>();
            if (fontData.Length > 0)
            {
                var source = NativeGlyphSource.OpenData(Convert.ToBase64String(fontData), quiet: true);
                if (source != null)
                {
                    float serializedAscent = m_Ascent;
                    float serializedDescent = m_Descent;
                    float serializedLineSpacing = m_LineSpacing;
                    int fontSize = Math.Max(1, (int)Math.Round(m_FontSize > 0f ? m_FontSize : 16f));
                    using (ObjectRegistry.AsAssets())
                        InitFromSource(source, fontSize, m_Name);
                    if (serializedAscent != 0f) m_Ascent = serializedAscent;
                    if (serializedDescent != 0f) m_Descent = serializedDescent;
                    if (serializedLineSpacing != 0f) m_LineSpacing = serializedLineSpacing;
                    m_Dynamic = true;
                }
            }
        }

        static Rect ReadRect(YNode node) =>
            node == null ? default : new Rect(node.Float("x"), node.Float("y"), node.Float("width"), node.Float("height"));
    }

    /// <summary>A character of a font texture: its uv rectangle and its metrics in pixels.</summary>
    public partial struct CharacterInfo
    {
        public int index;
        [Obsolete("CharacterInfo.uv is deprecated. Use uvBottomLeft, uvBottomRight, uvTopRight or uvTopLeft instead.")]
        public Rect uv;
        [Obsolete("CharacterInfo.vert is deprecated. Use minX, maxX, minY, maxY instead.")]
        public Rect vert;
        [Obsolete("CharacterInfo.width is deprecated. Use advance instead.")]
        public float width;
        public int size;
        public FontStyle style;
        [Obsolete("CharacterInfo.flipped is deprecated. Use uvBottomLeft, uvBottomRight, uvTopRight or uvTopLeft instead, which will be correct regardless of orientation.")]
        public bool flipped;

#pragma warning disable 618
        public int advance
        {
            get => (int)Math.Round(width, MidpointRounding.AwayFromZero);
            set => width = value;
        }

        public int glyphWidth
        {
            get => (int)vert.width;
            set => vert.width = value;
        }

        public int glyphHeight
        {
            get => (int)-vert.height;
            set
            {
                var old = vert.height;
                vert.height = -value;
                vert.y += old - vert.height;
            }
        }

        public int bearing
        {
            get => (int)vert.x;
            set => vert.x = value;
        }

        public int minY
        {
            get => (int)(vert.y + vert.height);
            set => vert.height = value - vert.y;
        }

        public int maxY
        {
            get => (int)vert.y;
            set
            {
                float delta = vert.y - value;
                vert.y = value;
                vert.height += delta;
            }
        }

        public int minX
        {
            get => (int)vert.x;
            set
            {
                float delta = vert.x - value;
                vert.x = value;
                vert.width += delta;
            }
        }

        public int maxX
        {
            get => (int)(vert.x + vert.width);
            set => vert.width = value - vert.x;
        }

        internal Vector2 uvBottomLeftUnFlipped
        {
            get => new Vector2(uv.x, uv.y);
            set
            {
                var topRight = uvTopRightUnFlipped;
                uv.x = value.x;
                uv.y = value.y;
                uv.width = topRight.x - uv.x;
                uv.height = topRight.y - uv.y;
            }
        }

        internal Vector2 uvBottomRightUnFlipped
        {
            get => new Vector2(uv.x + uv.width, uv.y);
            set
            {
                var topRight = uvTopRightUnFlipped;
                uv.width = value.x - uv.x;
                uv.y = value.y;
                uv.height = topRight.y - uv.y;
            }
        }

        internal Vector2 uvTopRightUnFlipped
        {
            get => new Vector2(uv.x + uv.width, uv.y + uv.height);
            set
            {
                uv.width = value.x - uv.x;
                uv.height = value.y - uv.y;
            }
        }

        internal Vector2 uvTopLeftUnFlipped
        {
            get => new Vector2(uv.x, uv.y + uv.height);
            set
            {
                var topRight = uvTopRightUnFlipped;
                uv.x = value.x;
                uv.height = value.y - uv.y;
                uv.width = topRight.x - uv.x;
            }
        }

        public Vector2 uvBottomLeft
        {
            get => uvBottomLeftUnFlipped;
            set => uvBottomLeftUnFlipped = value;
        }

        public Vector2 uvBottomRight
        {
            get => flipped ? uvTopLeftUnFlipped : uvBottomRightUnFlipped;
            set
            {
                if (flipped) uvTopLeftUnFlipped = value;
                else uvBottomRightUnFlipped = value;
            }
        }

        public Vector2 uvTopRight
        {
            get => uvTopRightUnFlipped;
            set => uvTopRightUnFlipped = value;
        }

        public Vector2 uvTopLeft
        {
            get => flipped ? uvBottomRightUnFlipped : uvTopLeftUnFlipped;
            set
            {
                if (flipped) uvBottomRightUnFlipped = value;
                else uvTopLeftUnFlipped = value;
            }
        }
#pragma warning restore 618
    }
}
