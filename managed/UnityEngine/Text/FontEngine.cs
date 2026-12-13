using System;
using System.Collections.Generic;
using System.Text.Json;
using Unbound.Runtime;

// TextCore's font engine: the face TextMeshPro's dynamic font assets load glyphs from, and the
// packing and rendering of those glyphs into their atlas textures. Faces and glyphs come from the
// native side (`font-open`, `font_render_glyph`), which loads and rasterizes them with FreeType as
// the Unity 6000.0.71f1 Editor does (tests/projects/textcore): whole pixel sizes, the caller's
// load flags, and per render mode its load flags and distance field.

namespace UnityEngine.TextCore.LowLevel
{
    public enum FontEngineError
    {
        Success = 0,
        Invalid_File_Path = 1,
        Invalid_File_Format = 2,
        Invalid_File_Structure = 3,
        Invalid_File = 4,
        Invalid_Table = 8,
        Invalid_Glyph_Index = 16,
        Invalid_Character_Code = 17,
        Invalid_Pixel_Size = 23,
        Invalid_Library = 33,
        Invalid_Face = 35,
        Invalid_Library_or_Face = 41,
        Atlas_Generation_Cancelled = 100,
        Invalid_SharedTextureData = 101,
        OpenTypeLayoutLookup_Mismatch = 116,
    }

    [Flags]
    public enum GlyphLoadFlags
    {
        LOAD_DEFAULT = 0,
        LOAD_NO_SCALE = 1,
        LOAD_NO_HINTING = 2,
        LOAD_RENDER = 4,
        LOAD_NO_BITMAP = 8,
        LOAD_FORCE_AUTOHINT = 32,
        LOAD_MONOCHROME = 4096,
        LOAD_NO_AUTOHINT = 32768,
        LOAD_COLOR = 1048576,
        LOAD_COMPUTE_METRICS = 2097152,
        LOAD_BITMAP_METRICS_ONLY = 4194304,
    }

    public enum GlyphPackingMode
    {
        BestShortSideFit = 0,
        BestLongSideFit = 1,
        BestAreaFit = 2,
        BottomLeftRule = 3,
        ContactPointRule = 4,
    }

    /// <summary>The bits are GlyphRasterModes: 1 8-bit, 2 mono, 8 hinted, 32 SDF, 64 SDFAA,
    /// 65536 color, 4096.. 32768 the SDF oversampling.</summary>
    public enum GlyphRenderMode
    {
        DEFAULT = 0,
        SMOOTH_HINTED = 4121,
        SMOOTH = 4117,
        COLOR_HINTED = 69656,
        COLOR = 69652,
        RASTER_HINTED = 4122,
        RASTER = 4118,
        SDF = 4134,
        SDF8 = 8230,
        SDF16 = 16422,
        SDF32 = 32806,
        SDFAA_HINTED = 4169,
        SDFAA = 4165,
    }

    internal partial struct FontReference
    {
        public string familyName;
        public string styleName;
        public int faceIndex;
        public string filePath;
    }

    public sealed partial class FontEngine
    {
        internal FontEngine() { }

        /// <summary>GlyphRasterModes.RASTER_MODE_BITMAP and RASTER_MODE_COLOR.</summary>
        const int k_RasterModeBitmap = 16;
        const int k_RasterModeColor = 65536;
        /// <summary>The size a face loads at when none is given.</summary>
        const int k_DefaultPointSize = 90;

        sealed class FaceJson
        {
            public int UnitsPerEm { get; set; }
            public int Ascender { get; set; }
            public int Descender { get; set; }
            public int LineGap { get; set; }
            public string Family { get; set; }
            public string Style { get; set; }
            public int[] Underline { get; set; }
            public int GlyphCount { get; set; }
            public int FaceCount { get; set; } = 1;
            /// <summary>Whether the face has colour glyphs.</summary>
            public bool Color { get; set; }
        }

        /// <summary>A loaded face: the native handle, where it came from (to open its other faces)
        /// and its description.</summary>
        sealed class LoadedFace
        {
            internal ulong Handle;
            internal string FilePath;
            internal byte[] Data;
            internal int FaceIndex;
            internal FaceJson Info;
        }

        static readonly Dictionary<ulong, FaceJson> s_Descriptions = new Dictionary<ulong, FaceJson>();
        static LoadedFace s_Face;
        /// <summary>The face size in whole pixels per em, as FreeType sizes it.</summary>
        static int s_PointSize = k_DefaultPointSize;

        /// <summary>A bitmap-only face's strike: its size and lines in pixels.</summary>
        sealed class StrikeJson
        {
            public int PointSize { get; set; }
            public float Ascender { get; set; }
            public float Descender { get; set; }
            public float LineHeight { get; set; }
        }

        /// <summary>The loaded face's strike at the current size; null for a scalable face.</summary>
        static StrikeJson s_Strike;

        /// <summary>The size the face is loaded at: the requested size (<see cref="s_PointSize"/>, which
        /// later loads without a size reuse), or a bitmap-only face's strike size.</summary>
        static int FaceSize => s_Strike != null ? s_Strike.PointSize : s_PointSize;
        static readonly Dictionary<(ulong, int), StrikeJson> s_Strikes = new Dictionary<(ulong, int), StrikeJson>();

        public static FontEngineError InitializeFontEngine() => FontEngineError.Success;

        public static FontEngineError DestroyFontEngine()
        {
            s_Face = null;
            return FontEngineError.Success;
        }

        internal static void SendCancellationRequest() { }

        internal static bool isProcessingDone => true;

        internal static float generationProgress => 1f;

        // ---- Faces ----

        public static FontEngineError LoadFontFace(string filePath) => LoadFontFace(filePath, (float)s_PointSize, 0);

        public static FontEngineError LoadFontFace(string filePath, int pointSize) => LoadFontFace(filePath, (float)pointSize, 0);

        public static FontEngineError LoadFontFace(string filePath, float pointSize, int faceIndex)
        {
            if (string.IsNullOrEmpty(filePath) || !System.IO.File.Exists(filePath)) return FontEngineError.Invalid_File_Path;
            var source = NativeGlyphSource.OpenFile(filePath, faceIndex, quiet: true);
            if (source == null) return FontEngineError.Invalid_File_Format;
            return Load(new LoadedFace { Handle = source.Handle, FilePath = filePath, FaceIndex = faceIndex }, pointSize);
        }

        public static FontEngineError LoadFontFace(byte[] sourceFontFile) => LoadFontFace(sourceFontFile, (float)s_PointSize, 0);

        public static FontEngineError LoadFontFace(byte[] sourceFontFile, int pointSize) => LoadFontFace(sourceFontFile, (float)pointSize, 0);

        public static FontEngineError LoadFontFace(byte[] sourceFontFile, float pointSize, int faceIndex)
        {
            if (sourceFontFile == null || sourceFontFile.Length == 0) return FontEngineError.Invalid_File;
            var source = NativeGlyphSource.OpenData(Convert.ToBase64String(sourceFontFile), faceIndex, quiet: true);
            if (source == null) return FontEngineError.Invalid_File_Format;
            return Load(new LoadedFace { Handle = source.Handle, Data = sourceFontFile, FaceIndex = faceIndex }, pointSize);
        }

        public static FontEngineError LoadFontFace(Font font) => LoadFontFace(font, (float)s_PointSize, 0);

        public static FontEngineError LoadFontFace(Font font, int pointSize) => LoadFontFace(font, (float)pointSize, 0);

        /// <summary>The face of a Font asset (its font file), or of the first OS font it stands for.</summary>
        public static FontEngineError LoadFontFace(Font font, float pointSize, int faceIndex)
        {
            if (font == null) return FontEngineError.Invalid_File;
            var source = font.m_Source as NativeGlyphSource ?? (font.m_Source as ChainGlyphSource)?.First as NativeGlyphSource;
            if (source == null) return FontEngineError.Invalid_File;
            return Load(new LoadedFace { Handle = source.Handle, FaceIndex = faceIndex }, pointSize);
        }

        public static FontEngineError LoadFontFace(string familyName, string styleName) => LoadFontFace(familyName, styleName, (float)s_PointSize);

        public static FontEngineError LoadFontFace(string familyName, string styleName, float pointSize)
        {
            if (!TryGetSystemFontReference(familyName, styleName, out var reference)) return FontEngineError.Invalid_Face;
            return LoadFontFace(reference.filePath, pointSize, reference.faceIndex);
        }

        static FontEngineError Load(LoadedFace face, float pointSize)
        {
            face.Info = Describe(face.Handle);
            if (face.Info == null) return FontEngineError.Invalid_Face;
            s_Face = face;
            return SetFaceSize(WholePixels(pointSize));
        }

        /// <summary>Fractional sizes load at the nearest whole size, halves away from zero.</summary>
        static int WholePixels(float pointSize) => (int)Math.Round(pointSize, MidpointRounding.AwayFromZero);

        static FaceJson Describe(ulong handle)
        {
            if (s_Descriptions.TryGetValue(handle, out var info)) return info;
            try
            {
                string reply = Native.Call("font-face", $"{{\"handle\":{handle}}}");
                using var doc = JsonDocument.Parse(reply);
                var r = doc.RootElement;
                info = new FaceJson();
                if (r.TryGetProperty("unitsPerEm", out var p) && p.ValueKind == JsonValueKind.Number) info.UnitsPerEm = p.GetInt32();
                if (r.TryGetProperty("ascender", out p) && p.ValueKind == JsonValueKind.Number) info.Ascender = p.GetInt32();
                if (r.TryGetProperty("descender", out p) && p.ValueKind == JsonValueKind.Number) info.Descender = p.GetInt32();
                if (r.TryGetProperty("lineGap", out p) && p.ValueKind == JsonValueKind.Number) info.LineGap = p.GetInt32();
                if (r.TryGetProperty("family", out p) && p.ValueKind == JsonValueKind.String) info.Family = p.GetString();
                if (r.TryGetProperty("style", out p) && p.ValueKind == JsonValueKind.String) info.Style = p.GetString();
                if (r.TryGetProperty("underline", out p) && p.ValueKind == JsonValueKind.Array)
                {
                    var arr = new int[p.GetArrayLength()];
                    int idx = 0;
                    foreach (var el in p.EnumerateArray()) arr[idx++] = el.GetInt32();
                    info.Underline = arr;
                }
                if (r.TryGetProperty("glyphCount", out p) && p.ValueKind == JsonValueKind.Number) info.GlyphCount = p.GetInt32();
                if (r.TryGetProperty("faceCount", out p) && p.ValueKind == JsonValueKind.Number) info.FaceCount = p.GetInt32();
                if (r.TryGetProperty("color", out p) && (p.ValueKind == JsonValueKind.True || p.ValueKind == JsonValueKind.False)) info.Color = p.GetBoolean();
            }
            catch (Exception)
            {
                return null;
            }
            return s_Descriptions[handle] = info;
        }

        public static FontEngineError UnloadFontFace()
        {
            if (s_Face == null) return FontEngineError.Invalid_Face;
            s_Face = null;
            return FontEngineError.Success;
        }

        public static FontEngineError UnloadAllFontFaces()
        {
            s_Face = null;
            return FontEngineError.Success;
        }

        /// <summary>Sizes the face. A bitmap-only face takes the size of the strike the request
        /// selects, whatever was asked (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/textcolor: a face with one 109 ppem strike reports 109 at 12 to 150).</summary>
        public static FontEngineError SetFaceSize(int pointSize)
        {
            if (pointSize <= 0) return FontEngineError.Invalid_Pixel_Size;
            s_PointSize = pointSize;
            s_Strike = s_Face != null ? Strike(s_Face.Handle, pointSize) : null;
            return s_Face != null ? FontEngineError.Success : FontEngineError.Invalid_Face;
        }

        static StrikeJson Strike(ulong handle, int pixels)
        {
            if (s_Strikes.TryGetValue((handle, pixels), out var strike)) return strike;
            try
            {
                string reply = Native.Call("font-strike", System.FormattableString.Invariant($"{{\"handle\":{handle},\"pixels\":{pixels}}}"));
                using var doc = JsonDocument.Parse(reply);
                var r = doc.RootElement;
                if (r.ValueKind == JsonValueKind.Object)
                {
                    strike = new StrikeJson();
                    if (r.TryGetProperty("pointSize", out var p) && p.ValueKind == JsonValueKind.Number) strike.PointSize = p.GetInt32();
                    if (r.TryGetProperty("ascender", out p) && p.ValueKind == JsonValueKind.Number) strike.Ascender = p.GetSingle();
                    if (r.TryGetProperty("descender", out p) && p.ValueKind == JsonValueKind.Number) strike.Descender = p.GetSingle();
                    if (r.TryGetProperty("lineHeight", out p) && p.ValueKind == JsonValueKind.Number) strike.LineHeight = p.GetSingle();
                }
                else
                {
                    strike = null;
                }
            }
            catch (Exception)
            {
                strike = null;
            }
            return s_Strikes[(handle, pixels)] = strike;
        }

        internal static int GetFaceCount() => s_Face?.Info.FaceCount ?? 0;

        /// <summary>"Family - Style" of each face in the loaded font file.</summary>
        public static string[] GetFontFaces()
        {
            if (s_Face == null) return Array.Empty<string>();
            int count = s_Face.FilePath != null || s_Face.Data != null ? Math.Max(1, s_Face.Info.FaceCount) : 1;
            var names = new List<string>();
            for (int i = 0; i < count; i++)
            {
                var info = s_Face.Info;
                if (i != s_Face.FaceIndex)
                {
                    var source = s_Face.FilePath != null
                        ? NativeGlyphSource.OpenFile(s_Face.FilePath, i, quiet: true)
                        : NativeGlyphSource.OpenData(Convert.ToBase64String(s_Face.Data), i, quiet: true);
                    info = source != null ? Describe(source.Handle) : null;
                }
                if (info != null) names.Add(info.Family + " - " + info.Style);
            }
            return names.ToArray();
        }

        /// <summary>"Family - Style" of each installed OS font face.</summary>
        public static string[] GetSystemFontNames()
        {
            var faces = Font.OsFonts().Faces;
            var names = new string[faces.Length];
            for (int i = 0; i < faces.Length; i++) names[i] = faces[i].Family + " - " + faces[i].Style;
            return names;
        }

        internal static FontReference[] GetSystemFontReferences()
        {
            var faces = Font.OsFonts().Faces;
            var references = new FontReference[faces.Length];
            for (int i = 0; i < faces.Length; i++)
                references[i] = new FontReference { familyName = faces[i].Family, styleName = faces[i].Style, faceIndex = faces[i].Index, filePath = faces[i].Path };
            return references;
        }

        /// <summary>An installed face of the family: of the style when one is given, else the
        /// Regular face (Unity 6000.0.71f1 macOS Editor, tests/projects/osfontfallback: Arial is
        /// Arial.ttf and Helvetica Neue its face 0, not the first file or face listed). A family
        /// without a Regular face gives its first listed one; the Editor's choice there follows an
        /// unspecified listing order (Hiragino Sans W8, Futura Condensed ExtraBold).</summary>
        internal static bool TryGetSystemFontReference(string familyName, string styleName, out FontReference fontRef)
        {
            fontRef = default;
            if (string.IsNullOrEmpty(familyName)) return false;
            var candidates = Font.OsFonts().FacesOfFamily(familyName);
            if (candidates == null || candidates.Count == 0) return false;
            bool anyStyle = string.IsNullOrEmpty(styleName);
            string targetStyle = anyStyle ? RegularStyle : styleName;
            Font.OsFace found = null;
            for (int i = 0; i < candidates.Count; i++)
            {
                var face = candidates[i];
                if (!string.Equals(face.Style, targetStyle, StringComparison.OrdinalIgnoreCase))
                {
                    if (anyStyle) found ??= face;
                    continue;
                }
                found = face;
                break;
            }
            if (found == null) return false;
            fontRef = new FontReference { familyName = found.Family, styleName = found.Style, faceIndex = found.Index, filePath = found.Path };
            return true;
        }

        const string RegularStyle = "Regular";

        /// <summary>Whether the loaded face has colour glyphs (FreeType's colour face flag).</summary>
        internal static bool IsColorFontFace() => s_Face?.Info.Color == true;

        /// <summary>The loaded face at the current size. Lines come from the face's ascender,
        /// descender and gap; the cap and mean lines are the bearings of 'H' and 'x' and the tab width
        /// the advance of the space, loaded with hinting (0 when the face lacks the character); the
        /// strikethrough sits at 2/5 of the mean line, as Unity places it.</summary>
        public static FaceInfo GetFaceInfo()
        {
            var face = new FaceInfo();
            if (s_Face == null) return face;
            var info = s_Face.Info;
            float size = FaceSize;
            // Font units per pixel; each face value in font units is divided by it.
            float unitsPerPixel = (float)Math.Max(1, info.UnitsPerEm) / size;
            float ascent = info.Ascender / unitsPerPixel;
            float descent = info.Descender / unitsPerPixel;
            float lineHeight = (info.Ascender - info.Descender + info.LineGap) / unitsPerPixel;
            float underlinePosition = info.Underline != null && info.Underline.Length == 2 ? info.Underline[0] : 0;
            float underlineThickness = info.Underline != null && info.Underline.Length == 2 ? info.Underline[1] : 0;
            if (s_Strike != null)
            {
                // A bitmap-only face: the strike's lines, no underline (as measured).
                ascent = s_Strike.Ascender;
                descent = s_Strike.Descender;
                lineHeight = s_Strike.LineHeight;
                underlinePosition = underlineThickness = 0f;
            }
            float capLine = HintedMetrics('H').BearingY;
            float meanLine = HintedMetrics('x').BearingY;
            face.faceIndex = s_Face.FaceIndex;
            face.familyName = info.Family;
            face.styleName = info.Style;
            face.pointSize = size;
            face.scale = 1f;
            face.unitsPerEM = info.UnitsPerEm;
            face.lineHeight = lineHeight;
            face.ascentLine = ascent;
            face.capLine = capLine;
            face.meanLine = meanLine;
            face.baseline = 0f;
            face.descentLine = descent;
            face.superscriptOffset = ascent;
            face.superscriptSize = 0.5f;
            face.subscriptOffset = descent;
            face.subscriptSize = 0.5f;
            // FreeType's underline position is the line's center: the table's top edge minus half
            // the thickness (in whole font units).
            face.underlineOffset = (underlinePosition - (int)underlineThickness / 2) / unitsPerPixel;
            face.underlineThickness = underlineThickness / unitsPerPixel;
            face.strikethroughOffset = meanLine / 2.5f;
            face.strikethroughThickness = face.underlineThickness;
            face.tabWidth = HintedMetrics(' ').Advance;
            return face;
        }

        /// <summary>A character's metrics loaded with hinting (FreeType's default load), as the face
        /// info reads them; zero when the face lacks it.</summary>
        static TextCoreGlyphInfo HintedMetrics(char c)
        {
            uint index = Native.FontGlyphIndex(s_Face.Handle, c);
            return index != 0 && Native.FontRenderGlyph(s_Face.Handle, index, FaceSize, (int)GlyphLoadFlags.LOAD_COMPUTE_METRICS, 0, 0, out var metrics, out _)
                ? metrics
                : default;
        }

        // ---- Glyphs ----

        internal static uint GetGlyphIndex(uint unicode) => s_Face != null ? Native.FontGlyphIndex(s_Face.Handle, unicode) : 0;

        /// <summary>Variation sequences (`cmap` format 14) are not read: there is never a variant,
        /// and TextMeshPro uses the base character's glyph.</summary>
        internal static uint GetVariantGlyphIndex(uint unicode, uint variantSelectorUnicode) => 0;

        public static bool TryGetGlyphIndex(uint unicode, out uint glyphIndex)
        {
            glyphIndex = GetGlyphIndex(unicode);
            return glyphIndex != 0;
        }

        public static bool TryGetGlyphWithUnicodeValue(uint unicode, GlyphLoadFlags flags, out Glyph glyph)
        {
            glyph = null;
            uint index = GetGlyphIndex(unicode);
            return index != 0 && TryGetGlyphWithIndexValue(index, flags, out glyph);
        }

        /// <summary>The glyph's metrics at the current size loaded with <paramref name="flags"/>
        /// (FreeType's load flags; LOAD_NO_SCALE gives font units, divided by 64 like pixels), and a
        /// glyph rect at the origin the size of its bitmap.</summary>
        public static bool TryGetGlyphWithIndexValue(uint glyphIndex, GlyphLoadFlags flags, out Glyph glyph)
        {
            glyph = null;
            if (s_Face == null || glyphIndex >= (uint)Math.Max(0, s_Face.Info.GlyphCount)) return false;
            if (!Native.FontRenderGlyph(s_Face.Handle, glyphIndex, FaceSize, (int)flags, 0, 0, out var info, out _)) return false;
            glyph = MakeGlyph(glyphIndex, info);
            return true;
        }

        static Glyph MakeGlyph(uint index, in TextCoreGlyphInfo info) =>
            new Glyph(index, new GlyphMetrics(info.Width, info.Height, info.BearingX, info.BearingY, info.Advance),
                new GlyphRect(0, 0, info.RectWidth, info.RectHeight), 1f, 0);

        // ---- Atlas packing (MaxRects over TextMeshPro's free and used rect lists) ----

        /// <summary>The atlas space a glyph takes: its bitmap with the padding around it, plus a
        /// one-pixel gutter on the left and bottom (where Unity places glyphs in their rect).</summary>
        static int Packed(int size, int padding, int gutter) => size + padding * 2 + gutter;

        /// <summary>The distance field modes keep a one-pixel gutter on the left and bottom of each
        /// glyph's atlas space; the bitmap modes (raster mode bit 16) pack glyphs with their padding
        /// alone.</summary>
        static int Gutter(GlyphRenderMode renderMode) => ((int)renderMode & k_RasterModeBitmap) != 0 ? 0 : 1;

        internal static bool TryPackGlyphInAtlas(Glyph glyph, int padding, GlyphPackingMode packingMode, GlyphRenderMode renderMode, int width, int height, List<GlyphRect> freeGlyphRects, List<GlyphRect> usedGlyphRects)
        {
            if (glyph == null) return false;
            var rect = glyph.glyphRect;
            if (rect.width <= 0 || rect.height <= 0)
            {
                glyph.glyphRect = GlyphRect.zero;
                return true;
            }
            int gutter = Gutter(renderMode);
            if (!GlyphPacker.TryPack(Packed(rect.width, padding, gutter), Packed(rect.height, padding, gutter), packingMode, freeGlyphRects, usedGlyphRects, out var placed))
                return false;
            glyph.glyphRect = new GlyphRect(placed.x + padding + gutter, placed.y + padding + gutter, rect.width, rect.height);
            return true;
        }

        internal static bool TryPackGlyphsInAtlas(List<Glyph> glyphsToAdd, List<Glyph> glyphsAdded, int padding, GlyphPackingMode packingMode, GlyphRenderMode renderMode, int width, int height, List<GlyphRect> freeGlyphRects, List<GlyphRect> usedGlyphRects)
        {
            for (int i = 0; i < glyphsToAdd.Count; i++)
            {
                if (!TryPackGlyphInAtlas(glyphsToAdd[i], padding, packingMode, renderMode, width, height, freeGlyphRects, usedGlyphRects)) continue;
                glyphsAdded.Add(glyphsToAdd[i]);
                glyphsToAdd.RemoveAt(i--);
            }
            return glyphsToAdd.Count == 0;
        }

        // ---- Rendering into atlas textures ----

        internal static void SetTextureUploadMode(bool shouldUploadImmediately) { }

        /// <summary>Clears an atlas texture to transparent.</summary>
        internal static void ResetAtlasTexture(Texture2D texture)
        {
            if (texture == null) return;
            texture.EnsurePixels();
            texture.m_Pixels = new Color32[texture.width * texture.height];
            if (texture.format == TextureFormat.Alpha8)
                for (int i = 0; i < texture.m_Pixels.Length; i++) texture.m_Pixels[i] = new Color32(255, 255, 255, 0);
            texture.m_PixelsDirty = true;
        }

        internal static FontEngineError RenderGlyphToTexture(Glyph glyph, int padding, GlyphRenderMode renderMode, Texture2D texture)
        {
            if (s_Face == null) return FontEngineError.Invalid_Face;
            if (texture == null) return FontEngineError.Invalid_File;
            var pixels = AtlasPixels(texture);
            var error = Render(glyph, padding, renderMode, texture.width, texture.height, AtlasWriter(pixels, renderMode));
            texture.m_PixelsDirty = true;
            return error;
        }

        internal static FontEngineError RenderGlyphsToTexture(List<Glyph> glyphs, int padding, GlyphRenderMode renderMode, Texture2D texture)
        {
            foreach (var glyph in glyphs)
            {
                var error = RenderGlyphToTexture(glyph, padding, renderMode, texture);
                if (error != FontEngineError.Success) return error;
            }
            return FontEngineError.Success;
        }

        /// <summary>Into an alpha buffer, rows bottom first (a colour tile gives its alpha).</summary>
        internal static FontEngineError RenderGlyphsToTexture(List<Glyph> glyphs, int padding, GlyphRenderMode renderMode, byte[] texBuffer, int texWidth, int texHeight)
        {
            if (s_Face == null) return FontEngineError.Invalid_Face;
            if (texBuffer == null || texBuffer.Length < texWidth * texHeight) return FontEngineError.Invalid_File;
            foreach (var glyph in glyphs)
            {
                var error = Render(glyph, padding, renderMode, texWidth, texHeight, (i, tile, at, bytes) => texBuffer[i] = tile[at + bytes - 1]);
                if (error != FontEngineError.Success) return error;
            }
            return FontEngineError.Success;
        }

        internal static bool TryAddGlyphToTexture(uint glyphIndex, int padding, GlyphPackingMode packingMode, List<GlyphRect> freeGlyphRects, List<GlyphRect> usedGlyphRects, GlyphRenderMode renderMode, Texture2D texture, out Glyph glyph)
        {
            // The glyph's metrics and rect are those of the render mode's load.
            glyph = null;
            if (s_Face == null || texture == null) return false;
            if (!Native.FontRenderGlyph(s_Face.Handle, glyphIndex, FaceSize, 0, (int)renderMode, padding, out var info, out var pixels))
            {
                WarnUnknownMode(renderMode);
                return false;
            }
            var loaded = MakeGlyph(glyphIndex, info);
            if (!TryPackGlyphInAtlas(loaded, padding, packingMode, renderMode, texture.width, texture.height, freeGlyphRects, usedGlyphRects)) return false;
            if (loaded.glyphRect.width > 0)
            {
                var atlas = AtlasPixels(texture);
                Place(loaded.glyphRect, info, pixels, texture.width, texture.height, AtlasWriter(atlas, renderMode));
                texture.m_PixelsDirty = true;
            }
            glyph = loaded;
            return true;
        }

        internal static bool TryAddGlyphsToTexture(List<Glyph> glyphsToAdd, List<Glyph> glyphsAdded, int padding, GlyphPackingMode packingMode, List<GlyphRect> freeGlyphRects, List<GlyphRect> usedGlyphRects, GlyphRenderMode renderMode, Texture2D texture)
        {
            if (texture == null) return false;
            for (int i = 0; i < glyphsToAdd.Count; i++)
            {
                var glyph = glyphsToAdd[i];
                if (!TryPackGlyphInAtlas(glyph, padding, packingMode, renderMode, texture.width, texture.height, freeGlyphRects, usedGlyphRects)) continue;
                if (glyph.glyphRect.width > 0) RenderGlyphToTexture(glyph, padding, renderMode, texture);
                glyphsAdded.Add(glyph);
                glyphsToAdd.RemoveAt(i--);
            }
            return glyphsToAdd.Count == 0;
        }

        /// <summary>Adds the glyphs that fit; <paramref name="glyphs"/> lists them first, in order,
        /// followed by nulls for those that did not.</summary>
        internal static bool TryAddGlyphsToTexture(List<uint> glyphIndexes, int padding, GlyphPackingMode packingMode, List<GlyphRect> freeGlyphRects, List<GlyphRect> usedGlyphRects, GlyphRenderMode renderMode, Texture2D texture, out Glyph[] glyphs)
        {
            glyphs = new Glyph[glyphIndexes?.Count ?? 0];
            if (glyphIndexes == null || texture == null) return false;
            int added = 0;
            foreach (var index in glyphIndexes)
                if (TryAddGlyphToTexture(index, padding, packingMode, freeGlyphRects, usedGlyphRects, renderMode, texture, out var glyph))
                    glyphs[added++] = glyph;
            return added == glyphIndexes.Count;
        }

        /// <summary>Writes one texel of a tile (<paramref name="bytes"/> per pixel at
        /// <paramref name="at"/>) to texel <paramref name="index"/> of an atlas.</summary>
        delegate void TexelWriter(int index, byte[] tile, int at, int bytes);

        /// <summary>Writes a glyph's texels into atlas pixels: an Alpha8 atlas reads back white with
        /// the coverage as alpha; a color mode's atlas takes a colour bitmap's premultiplied RGBA as
        /// it is and gray coverage in every channel.</summary>
        static TexelWriter AtlasWriter(Color32[] pixels, GlyphRenderMode renderMode)
        {
            if (((int)renderMode & k_RasterModeColor) != 0)
                return (i, tile, at, bytes) => pixels[i] = bytes == 4
                    ? new Color32(tile[at], tile[at + 1], tile[at + 2], tile[at + 3])
                    : new Color32(tile[at], tile[at], tile[at], tile[at]);
            return (i, tile, at, bytes) => pixels[i] = new Color32(255, 255, 255, tile[at + bytes - 1]);
        }

        static Color32[] AtlasPixels(Texture2D texture)
        {
            texture.EnsurePixels();
            if (texture.m_Pixels == null || texture.m_Pixels.Length != texture.width * texture.height)
                ResetAtlasTexture(texture);
            return texture.m_Pixels;
        }

        static readonly HashSet<GlyphRenderMode> s_WarnedModes = new HashSet<GlyphRenderMode>();

        /// <summary>Glyphs in a render mode the font engine does not know are not rendered: said
        /// once per mode.</summary>
        static void WarnUnknownMode(GlyphRenderMode renderMode)
        {
            if (Enum.IsDefined(typeof(GlyphRenderMode), renderMode) || !s_WarnedModes.Add(renderMode)) return;
            Debug.LogWarning($"Unbound: TextCore render mode {(int)renderMode} is not supported; its glyphs are not rendered.");
        }

        /// <summary>Renders a glyph at its glyph rect's position (rows bottom first, as the rect
        /// counts them): the render mode's tile, the distance fields with the padding around them.</summary>
        static FontEngineError Render(Glyph glyph, int padding, GlyphRenderMode renderMode, int width, int height, TexelWriter write)
        {
            if (glyph == null) return FontEngineError.Invalid_Glyph_Index;
            var rect = glyph.glyphRect;
            if (rect.width <= 0 || rect.height <= 0) return FontEngineError.Success;
            if (!Native.FontRenderGlyph(s_Face.Handle, glyph.index, FaceSize, 0, (int)renderMode, padding, out var info, out var pixels))
            {
                WarnUnknownMode(renderMode);
                return FontEngineError.Invalid_Glyph_Index;
            }
            Place(rect, info, pixels, width, height, write);
            return FontEngineError.Success;
        }

        /// <summary>Writes a rendered tile (rows top first; one coverage byte per pixel, or four for
        /// a colour bitmap) with its bitmap's bottom-left corner at the rect's position: the tile's own
        /// size places it, not the rect's.</summary>
        static void Place(GlyphRect rect, in TextCoreGlyphInfo info, byte[] pixels, int width, int height, TexelWriter write)
        {
            if (pixels == null) return;
            int grow = info.Padding;
            int w = info.RectWidth + grow * 2;
            int h = info.RectHeight + grow * 2;
            if (w <= 0 || h <= 0 || pixels.Length < w * h) return;
            int bytes = pixels.Length == w * h * 4 ? 4 : 1;
            int left = rect.x - grow;
            int bottom = rect.y - grow;
            for (int row = 0; row < h; row++)
            {
                int y = bottom + (h - 1 - row);
                if (y < 0 || y >= height) continue;
                for (int column = 0; column < w; column++)
                {
                    int x = left + column;
                    if (x < 0 || x >= width) continue;
                    write(y * width + x, pixels, (row * w + column) * bytes, bytes);
                }
            }
        }

        // ---- Kerning ----

        /// <summary>Pairs from the native face: first glyph, second glyph, x advance in font units.</summary>
        static List<int[]> Kerning(IEnumerable<uint> firsts, IEnumerable<uint> seconds)
        {
            if (s_Face == null) return new List<int[]>();
            try
            {
                using var ms = new System.IO.MemoryStream(128);
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteNumber("handle", s_Face.Handle);
                    w.WriteStartArray("firsts");
                    foreach (var v in firsts) w.WriteNumberValue(v);
                    w.WriteEndArray();
                    w.WriteStartArray("seconds");
                    foreach (var v in seconds) w.WriteNumberValue(v);
                    w.WriteEndArray();
                    w.WriteEndObject();
                }
                var request = System.Text.Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                var reply = Native.Call("font-kerning", request);
                var list = new List<int[]>();
                using var doc = JsonDocument.Parse(reply);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in doc.RootElement.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Array) continue;
                        var pair = new int[item.GetArrayLength()];
                        int idx = 0;
                        foreach (var n in item.EnumerateArray()) pair[idx++] = n.GetInt32();
                        list.Add(pair);
                    }
                }
                return list;
            }
            catch (Exception)
            {
                return new List<int[]>();
            }
        }

        static GlyphPairAdjustmentRecord[] Records(List<int[]> pairs, float scale)
        {
            var records = new GlyphPairAdjustmentRecord[pairs.Count];
            for (int i = 0; i < records.Length; i++)
            {
                var p = pairs[i];
                records[i] = new GlyphPairAdjustmentRecord(
                    new GlyphAdjustmentRecord((uint)p[0], new GlyphValueRecord(0f, 0f, p[2] * scale, 0f)),
                    new GlyphAdjustmentRecord((uint)p[1], default));
            }
            return records;
        }

        /// <summary>Scales font units to the current size (the older, pixel-valued queries).</summary>
        static float PixelScale => s_Face != null ? (float)FaceSize / Math.Max(1, s_Face.Info.UnitsPerEm) : 1f;

        internal static GlyphPairAdjustmentRecord[] GetGlyphPairAdjustmentTable(uint[] glyphIndexes) =>
            Compat.FontPairQueriesMeasured ? LegacyPairRecords(glyphIndexes) : glyphIndexes == null ? Array.Empty<GlyphPairAdjustmentRecord>() : Records(Kerning(glyphIndexes, glyphIndexes), PixelScale);

        internal static GlyphPairAdjustmentRecord[] GetGlyphPairAdjustmentRecords(List<uint> glyphIndexes, out int recordCount)
        {
            var records = Compat.FontPairQueriesMeasured ? LegacyPairRecords(FeatureGlyphList(glyphIndexes)) : glyphIndexes == null ? Array.Empty<GlyphPairAdjustmentRecord>() : Records(Kerning(glyphIndexes, glyphIndexes), PixelScale);
            recordCount = Compat.FontPairQueriesMeasured ? s_LegacyPairQuery.Count : records.Length;
            return records;
        }

        internal static GlyphPairAdjustmentRecord[] GetGlyphPairAdjustmentRecords(uint glyphIndex, out int recordCount)
        {
            var records = Compat.FontPairQueriesMeasured ? LegacyPairRecords(glyphIndex) : Records(Kerning(new[] { glyphIndex }, null), PixelScale);
            recordCount = Compat.FontPairQueriesMeasured ? s_LegacyPairQuery.Count : records.Length;
            return records;
        }

        internal static GlyphPairAdjustmentRecord[] GetGlyphPairAdjustmentRecords(List<uint> newGlyphIndexes, List<uint> allGlyphIndexes)
        {
            if (Compat.FontPairQueriesMeasured) return LegacyPairRecords(newGlyphIndexes, allGlyphIndexes);
            if (newGlyphIndexes == null || allGlyphIndexes == null) return Array.Empty<GlyphPairAdjustmentRecord>();
            var pairs = Kerning(newGlyphIndexes, allGlyphIndexes);
            pairs.AddRange(Kerning(allGlyphIndexes, newGlyphIndexes));
            var seen = new HashSet<(int, int)>();
            pairs.RemoveAll(p => !seen.Add((p[0], p[1])));
            return Records(pairs, PixelScale);
        }

        internal static GlyphPairAdjustmentRecord GetGlyphPairAdjustmentRecord(uint firstGlyphIndex, uint secondGlyphIndex)
        {
            if (Compat.FontPairQueriesMeasured) return LegacyPairRecord(firstGlyphIndex, secondGlyphIndex);
            var records = Records(Kerning(new[] { firstGlyphIndex }, new[] { secondGlyphIndex }), PixelScale);
            return records.Length > 0 ? records[0] : default;
        }

        /// <summary>Every pair whose first glyph is <paramref name="glyphIndex"/>, in font units.</summary>
        internal static GlyphPairAdjustmentRecord[] GetPairAdjustmentRecords(uint glyphIndex) => Compat.FontPairQueriesMeasured ? PairRecords(new[] { glyphIndex }, null, true) : Records(Kerning(new[] { glyphIndex }, null), 1f);

        internal static GlyphPairAdjustmentRecord GetPairAdjustmentRecord(uint firstGlyphIndex, uint secondGlyphIndex)
        {
            if (Compat.FontPairQueriesMeasured) return ScaledPairRecord(firstGlyphIndex, secondGlyphIndex);
            var records = Records(Kerning(new[] { firstGlyphIndex }, new[] { secondGlyphIndex }), 1f);
            return records.Length > 0 ? records[0] : default;
        }

        internal static GlyphPairAdjustmentRecord[] GetAllPairAdjustmentRecords() => Compat.FontPairQueriesMeasured ? PairRecords(null, null, true) : Records(Kerning(null, null), 1f);

        /// <summary>GPOS records starting at the requested glyphs, or on an empty selection the
        /// incoming and outgoing KERN records, in font units (tests/projects/fontpairs).</summary>
        internal static GlyphPairAdjustmentRecord[] GetPairAdjustmentRecords(List<uint> glyphIndexes) =>
            Compat.FontPairQueriesMeasured ? UnindexedPairRecords(glyphIndexes) : glyphIndexes == null || glyphIndexes.Count == 0 ? Array.Empty<GlyphPairAdjustmentRecord>() : Records(Kerning(glyphIndexes, null), 1f);
    }

    /// <summary>MaxRects bin packing (Jylänki) on lists of free and used rects, y up.</summary>
    internal static class GlyphPacker
    {
        internal static bool TryPack(int width, int height, GlyphPackingMode mode, List<GlyphRect> free, List<GlyphRect> used, out GlyphRect placed)
        {
            placed = default;
            if (free == null || used == null) return false;
            int best = -1;
            long bestScore = long.MaxValue, bestTie = long.MaxValue;
            for (int i = 0; i < free.Count; i++)
            {
                var f = free[i];
                if (f.width < width || f.height < height) continue;
                int leftoverX = f.width - width, leftoverY = f.height - height;
                long score, tie;
                switch (mode)
                {
                    case GlyphPackingMode.BestLongSideFit:
                        score = Math.Max(leftoverX, leftoverY);
                        tie = Math.Min(leftoverX, leftoverY);
                        break;
                    case GlyphPackingMode.BestAreaFit:
                        score = (long)f.width * f.height - (long)width * height;
                        tie = Math.Min(leftoverX, leftoverY);
                        break;
                    case GlyphPackingMode.BottomLeftRule:
                        score = f.y + height;
                        tie = f.x;
                        break;
                    case GlyphPackingMode.ContactPointRule:
                        score = -Contact(f.x, f.y, width, height, free, used);
                        tie = 0;
                        break;
                    default:
                        score = Math.Min(leftoverX, leftoverY);
                        tie = Math.Max(leftoverX, leftoverY);
                        break;
                }
                if (score < bestScore || (score == bestScore && tie < bestTie))
                {
                    best = i;
                    bestScore = score;
                    bestTie = tie;
                }
            }
            if (best < 0) return false;
            placed = new GlyphRect(free[best].x, free[best].y, width, height);
            int count = free.Count;
            for (int i = 0; i < count; i++)
            {
                if (!Split(free[i], placed, free)) continue;
                free.RemoveAt(i);
                i--;
                count--;
            }
            Prune(free);
            used.Add(placed);
            return true;
        }

        static int Contact(int x, int y, int width, int height, List<GlyphRect> free, List<GlyphRect> used)
        {
            // Edges along the atlas bounds count too: the bounds are the union of the rects.
            int maxX = 0, maxY = 0;
            foreach (var r in free) { maxX = Math.Max(maxX, r.x + r.width); maxY = Math.Max(maxY, r.y + r.height); }
            foreach (var r in used) { maxX = Math.Max(maxX, r.x + r.width); maxY = Math.Max(maxY, r.y + r.height); }
            int score = 0;
            if (x == 0 || x + width == maxX) score += height;
            if (y == 0 || y + height == maxY) score += width;
            foreach (var r in used)
            {
                if (r.x == x + width || r.x + r.width == x) score += Overlap(r.y, r.y + r.height, y, y + height);
                if (r.y == y + height || r.y + r.height == y) score += Overlap(r.x, r.x + r.width, x, x + width);
            }
            return score;
        }

        static int Overlap(int a0, int a1, int b0, int b1) => a1 < b0 || b1 < a0 ? 0 : Math.Min(a1, b1) - Math.Max(a0, b0);

        /// <summary>Replaces a free rect the placed one overlaps by the free parts around it.</summary>
        static bool Split(GlyphRect f, GlyphRect p, List<GlyphRect> free)
        {
            if (p.x >= f.x + f.width || p.x + p.width <= f.x || p.y >= f.y + f.height || p.y + p.height <= f.y) return false;
            if (p.x < f.x + f.width && p.x + p.width > f.x)
            {
                if (p.y > f.y && p.y < f.y + f.height) free.Add(new GlyphRect(f.x, f.y, f.width, p.y - f.y));
                if (p.y + p.height < f.y + f.height) free.Add(new GlyphRect(f.x, p.y + p.height, f.width, f.y + f.height - (p.y + p.height)));
            }
            if (p.y < f.y + f.height && p.y + p.height > f.y)
            {
                if (p.x > f.x && p.x < f.x + f.width) free.Add(new GlyphRect(f.x, f.y, p.x - f.x, f.height));
                if (p.x + p.width < f.x + f.width) free.Add(new GlyphRect(p.x + p.width, f.y, f.x + f.width - (p.x + p.width), f.height));
            }
            return true;
        }

        /// <summary>Drops free rects contained in others.</summary>
        static void Prune(List<GlyphRect> free)
        {
            for (int i = 0; i < free.Count; i++)
            {
                for (int j = i + 1; j < free.Count; j++)
                {
                    if (Contains(free[j], free[i]))
                    {
                        free.RemoveAt(i--);
                        break;
                    }
                    if (Contains(free[i], free[j])) free.RemoveAt(j--);
                }
            }
        }

        static bool Contains(GlyphRect outer, GlyphRect inner) =>
            inner.x >= outer.x && inner.y >= outer.y && inner.x + inner.width <= outer.x + outer.width && inner.y + inner.height <= outer.y + outer.height;
    }
}
