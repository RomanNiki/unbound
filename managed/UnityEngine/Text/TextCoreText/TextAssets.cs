using System;
using System.Collections.Generic;
using UnityEngine.Serialization;
using UnityEngine.TextCore.LowLevel;

// The assets of TextCore's text engine and their elements, with the serialized field names of
// Unity's (project .asset files deserialize into them).

namespace UnityEngine.TextCore.Text
{
    [Serializable]
    [global::UnityEngine.@ExcludeFromObjectFactoryAttribute] public abstract partial class TextAsset : ScriptableObject
    {
        [SerializeField] internal string m_Version;
        internal int m_InstanceID;
        internal int m_HashCode;
        [SerializeField] [FormerlySerializedAs("material")] internal Material m_Material;
        internal int m_MaterialHashCode;

        protected TextAsset() { }

        public string version
        {
            get => m_Version;
            internal set => m_Version = value;
        }

        public int instanceID
        {
            get
            {
                if (m_InstanceID == 0) m_InstanceID = GetInstanceID();
                return m_InstanceID;
            }
        }

        public int hashCode
        {
            get
            {
                if (m_HashCode == 0) m_HashCode = TextUtilities.GetHashCodeCaseInSensitive(name);
                return m_HashCode;
            }
            set => m_HashCode = value;
        }

        public Material material
        {
            get => m_Material;
            set => m_Material = value;
        }

        public int materialHashCode
        {
            get
            {
                if (m_MaterialHashCode == 0)
                {
                    if (m_Material == null) return 0;
                    m_MaterialHashCode = TextUtilities.GetHashCodeCaseInSensitive(m_Material.name);
                }
                return m_MaterialHashCode;
            }
            set => m_MaterialHashCode = value;
        }
    }

    /// <summary>A character or sprite of a text asset: its code point, glyph and scale.</summary>
    [Serializable]
    public abstract partial class TextElement
    {
        [SerializeField] protected TextElementType m_ElementType;
        [SerializeField] internal uint m_Unicode;
        internal TextAsset m_TextAsset;
        internal Glyph m_Glyph;
        [SerializeField] internal uint m_GlyphIndex;
        [SerializeField] internal float m_Scale;

        protected TextElement() { }

        public TextElementType elementType => m_ElementType;
        public uint unicode { get => m_Unicode; set => m_Unicode = value; }
        public TextAsset textAsset { get => m_TextAsset; set => m_TextAsset = value; }
        public Glyph glyph { get => m_Glyph; set => m_Glyph = value; }
        public uint glyphIndex { get => m_GlyphIndex; set => m_GlyphIndex = value; }
        public float scale { get => m_Scale; set => m_Scale = value; }
    }

    [Serializable]
    public partial class Character : TextElement
    {
        public Character()
        {
            m_ElementType = TextElementType.Character;
            m_Scale = 1f;
        }

        public Character(uint unicode, Glyph glyph) : this(unicode, null, glyph) { }

        public Character(uint unicode, FontAsset fontAsset, Glyph glyph)
        {
            m_ElementType = TextElementType.Character;
            m_Unicode = unicode;
            m_TextAsset = fontAsset;
            m_Glyph = glyph;
            m_GlyphIndex = glyph.index;
            m_Scale = 1f;
        }

        /// <summary>A character whose glyph is not loaded yet.</summary>
        internal Character(uint unicode, uint glyphIndex)
        {
            m_ElementType = TextElementType.Character;
            m_Unicode = unicode;
            m_GlyphIndex = glyphIndex;
            m_Scale = 1f;
        }
    }

    /// <summary>The font assets of a weight's regular and italic typefaces.</summary>
    [Serializable]
    public partial struct FontWeightPair
    {
        public FontAsset regularTypeface;
        public FontAsset italicTypeface;
    }

    [Serializable]
    public partial struct FontAssetCreationEditorSettings
    {
        public string sourceFontFileGUID;
        public int faceIndex;
        public int pointSizeSamplingMode;
        public float pointSize;
        public int padding;
        public int paddingMode;
        public int packingMode;
        public int atlasWidth;
        public int atlasHeight;
        public int characterSetSelectionMode;
        public string characterSequence;
        public string referencedFontAssetGUID;
        public string referencedTextAssetGUID;
        public int fontStyle;
        public float fontStyleModifier;
        public int renderMode;
        public bool includeFontFeatures;

        internal FontAssetCreationEditorSettings(string sourceFontFileGUID, float pointSize, int pointSizeSamplingMode, int padding, int packingMode, int atlasWidth, int atlasHeight, int characterSelectionMode, string characterSet, int renderMode)
        {
            this.sourceFontFileGUID = sourceFontFileGUID;
            faceIndex = 0;
            this.pointSize = pointSize;
            this.pointSizeSamplingMode = pointSizeSamplingMode;
            this.padding = padding;
            paddingMode = 2;
            this.packingMode = packingMode;
            this.atlasWidth = atlasWidth;
            this.atlasHeight = atlasHeight;
            characterSequence = characterSet;
            characterSetSelectionMode = characterSelectionMode;
            this.renderMode = renderMode;
            referencedFontAssetGUID = string.Empty;
            referencedTextAssetGUID = string.Empty;
            fontStyle = 0;
            fontStyleModifier = 0f;
            includeFontFeatures = false;
        }
    }

    /// <summary>The ordered substitutions and positioning records of a font asset.</summary>
    [Serializable]
    public partial class FontFeatureTable
    {
        [SerializeField] List<GlyphPairAdjustmentRecord> m_GlyphPairAdjustmentRecords;
        [SerializeField] internal List<LigatureSubstitutionRecord> m_LigatureSubstitutionRecords;
        [SerializeField] internal List<MarkToBaseAdjustmentRecord> m_MarkToBaseAdjustmentRecords;
        [SerializeField] internal List<MarkToMarkAdjustmentRecord> m_MarkToMarkAdjustmentRecords;
        internal Dictionary<uint, GlyphPairAdjustmentRecord> m_GlyphPairAdjustmentRecordLookup;
        internal Dictionary<uint, List<LigatureSubstitutionRecord>> m_LigatureSubstitutionRecordLookup;
        internal Dictionary<uint, MarkToBaseAdjustmentRecord> m_MarkToBaseAdjustmentRecordLookup;
        internal Dictionary<uint, MarkToMarkAdjustmentRecord> m_MarkToMarkAdjustmentRecordLookup;
        // Candidate base marks for each combining glyph, built when the feature table changes.
        internal readonly Dictionary<uint, List<MarkToMarkAdjustmentRecord>> markCandidates = new();

        internal FontFeatureTable()
        {
            m_GlyphPairAdjustmentRecords = new();
            m_LigatureSubstitutionRecords = new();
            m_MarkToBaseAdjustmentRecords = new();
            m_MarkToMarkAdjustmentRecords = new();
            m_GlyphPairAdjustmentRecordLookup = new();
            m_LigatureSubstitutionRecordLookup = new();
            m_MarkToBaseAdjustmentRecordLookup = new();
            m_MarkToMarkAdjustmentRecordLookup = new();
        }

        internal List<GlyphPairAdjustmentRecord> glyphPairAdjustmentRecords => m_GlyphPairAdjustmentRecords ??= new();
        internal List<LigatureSubstitutionRecord> ligatureRecords { get => m_LigatureSubstitutionRecords; set => m_LigatureSubstitutionRecords = value; }
        internal List<MarkToBaseAdjustmentRecord> MarkToBaseAdjustmentRecords { get => m_MarkToBaseAdjustmentRecords; set => m_MarkToBaseAdjustmentRecords = value; }
        internal List<MarkToMarkAdjustmentRecord> MarkToMarkAdjustmentRecords { get => m_MarkToMarkAdjustmentRecords; set => m_MarkToMarkAdjustmentRecords = value; }

        public void SortGlyphPairAdjustmentRecords() => m_GlyphPairAdjustmentRecords = StableSort(m_GlyphPairAdjustmentRecords,
            (a, b) => CompareIDs(a.firstAdjustmentRecord.glyphIndex, a.secondAdjustmentRecord.glyphIndex, b.firstAdjustmentRecord.glyphIndex, b.secondAdjustmentRecord.glyphIndex));
        public void SortMarkToBaseAdjustmentRecords() => m_MarkToBaseAdjustmentRecords = StableSort(m_MarkToBaseAdjustmentRecords,
            (a, b) => CompareIDs(a.baseGlyphID, a.markGlyphID, b.baseGlyphID, b.markGlyphID));
        public void SortMarkToMarkAdjustmentRecords() => m_MarkToMarkAdjustmentRecords = StableSort(m_MarkToMarkAdjustmentRecords,
            (a, b) => CompareIDs(a.baseMarkGlyphID, a.combiningMarkGlyphID, b.baseMarkGlyphID, b.combiningMarkGlyphID));

        static int CompareIDs(uint first, uint second, uint otherFirst, uint otherSecond)
        {
            int order = first.CompareTo(otherFirst);
            return order != 0 ? order : second.CompareTo(otherSecond);
        }
        static List<T> StableSort<T>(List<T> records, Comparison<T> compare)
        {
            if (records == null || records.Count < 2) return records;
            var entries = new (T value, int order)[records.Count];
            for (int i = 0; i < entries.Length; i++) entries[i] = (records[i], i);
            Array.Sort(entries, (a, b) => { int order = compare(a.value, b.value); return order != 0 ? order : a.order.CompareTo(b.order); });
            var sorted = new List<T>(entries.Length);
            foreach (var entry in entries) sorted.Add(entry.value);
            return sorted;
        }
        internal void AddMarkCandidate(MarkToMarkAdjustmentRecord record)
        {
            if (!markCandidates.TryGetValue(record.combiningMarkGlyphID, out var records))
                markCandidates.Add(record.combiningMarkGlyphID, records = new());
            records.Add(record);
        }
        internal static uint PairKey(uint first, uint second) => (second << 16) | first;
    }

    /// <summary>A named pair of opening and closing tag sequences a &lt;style&gt; tag expands to.</summary>
    [Serializable]
    public partial class TextStyle
    {
        internal static TextStyle k_NormalStyle;

        [SerializeField] string m_Name;
        [SerializeField] int m_HashCode;
        [SerializeField] string m_OpeningDefinition;
        [SerializeField] string m_ClosingDefinition;
        [SerializeField] uint[] m_OpeningTagArray;
        [SerializeField] uint[] m_ClosingTagArray;
        [SerializeField] internal uint[] m_OpeningTagUnicodeArray;
        [SerializeField] internal uint[] m_ClosingTagUnicodeArray;

        internal TextStyle(string styleName, string styleOpeningDefinition, string styleClosingDefinition)
        {
            m_Name = styleName;
            m_OpeningDefinition = styleOpeningDefinition;
            m_ClosingDefinition = styleClosingDefinition;
            RefreshStyle();
        }

        public static TextStyle NormalStyle => k_NormalStyle ??= new TextStyle("Normal", string.Empty, string.Empty);

        public string name { get => m_Name; set => m_Name = value; }
        public int hashCode { get => m_HashCode; set => m_HashCode = value; }
        public string styleOpeningDefinition => m_OpeningDefinition;
        public string styleClosingDefinition => m_ClosingDefinition;
        public uint[] styleOpeningTagArray => m_OpeningTagArray;
        public uint[] styleClosingTagArray => m_ClosingTagArray;

        public void RefreshStyle()
        {
            m_HashCode = TextUtilities.GetHashCodeCaseInSensitive(m_Name ?? "");
            m_OpeningTagArray = ToCodes(m_OpeningDefinition);
            m_OpeningTagUnicodeArray = ToCodes(m_OpeningDefinition);
            m_ClosingTagArray = ToCodes(m_ClosingDefinition);
            m_ClosingTagUnicodeArray = ToCodes(m_ClosingDefinition);
        }

        static uint[] ToCodes(string s)
        {
            var codes = new uint[s?.Length ?? 0];
            for (int i = 0; i < codes.Length; i++) codes[i] = s[i];
            return codes;
        }
    }

    [global::UnityEngine.@ExcludeFromPresetAttribute] [Serializable]
    [global::UnityEngine.@ExcludeFromObjectFactoryAttribute] public partial class TextStyleSheet : ScriptableObject
    {
        [SerializeField] List<TextStyle> m_StyleList = new List<TextStyle>(1);
        Dictionary<int, TextStyle> m_StyleLookupDictionary;
        readonly object m_LookupLock = new object();

        internal List<TextStyle> styles => m_StyleList;

        public TextStyle GetStyle(int hashCode)
        {
            if (m_StyleLookupDictionary == null)
                lock (m_LookupLock)
                    if (m_StyleLookupDictionary == null) LoadStyleDictionary();
            return m_StyleLookupDictionary.TryGetValue(hashCode, out var style) ? style : null;
        }

        public TextStyle GetStyle(string name) => GetStyle(TextUtilities.GetHashCodeCaseInSensitive(name));

        public void RefreshStyles() => LoadStyleDictionary();

        /// <summary>The styles by name hash, with a "Normal" style that adds nothing.</summary>
        void LoadStyleDictionary()
        {
            var lookup = new Dictionary<int, TextStyle>();
            m_StyleList ??= new List<TextStyle>();
            foreach (var style in m_StyleList)
            {
                if (style == null) continue;
                style.RefreshStyle();
                lookup.TryAdd(style.hashCode, style);
            }
            int normal = TextUtilities.GetHashCodeCaseInSensitive("Normal");
            if (!lookup.ContainsKey(normal))
            {
                var style = new TextStyle("Normal", string.Empty, string.Empty);
                m_StyleList.Add(style);
                lookup.Add(normal, style);
            }
            m_StyleLookupDictionary = lookup;
        }
    }

    /// <summary>The characters a line may not start with (leading) or end with (following), for
    /// CJK line breaking: the text assets "LineBreaking Leading Characters" and "LineBreaking
    /// Following Characters" from Resources, else none.</summary>
    [Serializable]
    public partial class UnicodeLineBreakingRules
    {
        [SerializeField] UnityEngine.TextAsset m_UnicodeLineBreakingRules;
        [SerializeField] UnityEngine.TextAsset m_LeadingCharacters;
        [SerializeField] UnityEngine.TextAsset m_FollowingCharacters;
        [SerializeField] bool m_UseModernHangulLineBreakingRules;
        HashSet<uint> m_LeadingCharactersLookup;
        HashSet<uint> m_FollowingCharactersLookup;

        public UnityEngine.TextAsset lineBreakingRules => m_UnicodeLineBreakingRules;
        public UnityEngine.TextAsset leadingCharacters => m_LeadingCharacters;
        public UnityEngine.TextAsset followingCharacters => m_FollowingCharacters;

        internal HashSet<uint> leadingCharactersLookup
        {
            get
            {
                if (m_LeadingCharactersLookup == null) LoadLineBreakingRules();
                return m_LeadingCharactersLookup;
            }
            set => m_LeadingCharactersLookup = value;
        }

        internal HashSet<uint> followingCharactersLookup
        {
            get
            {
                if (m_LeadingCharactersLookup == null) LoadLineBreakingRules();
                return m_FollowingCharactersLookup;
            }
            set => m_FollowingCharactersLookup = value;
        }

        public bool useModernHangulLineBreakingRules
        {
            get => m_UseModernHangulLineBreakingRules;
            set => m_UseModernHangulLineBreakingRules = value;
        }

        internal void LoadLineBreakingRules() => LoadLineBreakingRules(m_LeadingCharacters, m_FollowingCharacters);

        internal void LoadLineBreakingRules(UnityEngine.TextAsset leadingRules, UnityEngine.TextAsset followingRules)
        {
            if (m_LeadingCharactersLookup != null) return;
            leadingRules ??= Load("LineBreaking Leading Characters");
            followingRules ??= Load("LineBreaking Following Characters");
            m_LeadingCharacters ??= leadingRules;
            m_FollowingCharacters ??= followingRules;
            m_LeadingCharactersLookup = Characters(leadingRules);
            m_FollowingCharactersLookup = Characters(followingRules);
        }

        static UnityEngine.TextAsset Load(string name)
        {
            try
            {
                return Resources.Load<UnityEngine.TextAsset>(name);
            }
            catch (Exception)
            {
                return null;
            }
        }

        static HashSet<uint> Characters(UnityEngine.TextAsset file)
        {
            var set = new HashSet<uint>();
            var text = file != null ? file.text : null;
            if (text != null)
                foreach (var c in text) set.Add(c);
            return set;
        }
    }

    /// <summary>Four-corner (or single / horizontal / vertical) vertex color gradient preset for
    /// TextCore &lt;gradient&gt; tags.</summary>
    [Serializable]
    [ExcludeFromPreset]
    [ExcludeFromObjectFactory]
    public partial class TextColorGradient : ScriptableObject
    {
        public ColorGradientMode colorMode;
        public Color topLeft;
        public Color topRight;
        public Color bottomLeft;
        public Color bottomRight;

        const ColorGradientMode k_DefaultColorMode = ColorGradientMode.FourCornersGradient;
        static readonly Color k_DefaultColor = Color.white;

        public TextColorGradient()
        {
            colorMode = k_DefaultColorMode;
            topLeft = k_DefaultColor;
            topRight = k_DefaultColor;
            bottomLeft = k_DefaultColor;
            bottomRight = k_DefaultColor;
        }

        public TextColorGradient(Color color)
        {
            colorMode = ColorGradientMode.Single;
            topLeft = color;
            topRight = color;
            bottomLeft = color;
            bottomRight = color;
        }

        public TextColorGradient(Color color0, Color color1, Color color2, Color color3)
        {
            colorMode = ColorGradientMode.FourCornersGradient;
            topLeft = color0;
            topRight = color1;
            bottomLeft = color2;
            bottomRight = color3;
        }
    }
}
