using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Unbound.Runtime;
using UnityEngine;

namespace Unbound.Runtime
{
    /// <summary>
    /// An importer's section of an asset's .meta as an editable tree: the settings the Texture,
    /// Model and Audio importers' properties read and write. Unbound writes no .meta file; changed
    /// settings are what the asset imports with in this session (see
    /// <see cref="UnityEditor.AssetPostprocessing"/>). Paths name map keys separated by dots; a
    /// segment <c>[key=value]</c> picks the entry of a sequence whose <c>key</c> is <c>value</c>.
    /// </summary>
    internal static class MetaSettings
    {
        /// <summary>A deep copy (the native tree is shared by every reader of the .meta).</summary>
        internal static YNode Clone(YNode node)
        {
            if (node == null) return null;
            switch (node.Kind)
            {
                case YKind.Map:
                    var values = new YNode[node.Values.Length];
                    for (int i = 0; i < values.Length; i++) values[i] = Clone(node.Values[i]);
                    return new YNode { Kind = YKind.Map, Keys = (string[])node.Keys.Clone(), Values = values };
                case YKind.Seq:
                    var items = new YNode[node.Items.Length];
                    for (int i = 0; i < items.Length; i++) items[i] = Clone(node.Items[i]);
                    return new YNode { Kind = YKind.Seq, Items = items };
                case YKind.Scalar:
                    return YNode.MakeScalar(node.Scalar);
                default:
                    return new YNode { Kind = YKind.Null };
            }
        }

        /// <summary>The node at <paramref name="path"/>, or null.</summary>
        internal static YNode Find(YNode root, string path)
        {
            var node = root;
            foreach (var segment in path.Split('.'))
            {
                if (node == null) return null;
                node = Step(node, segment, create: false);
            }
            return node;
        }

        static YNode Step(YNode node, string segment, bool create)
        {
            if (segment.Length > 0 && segment[0] == '[')
            {
                int eq = segment.IndexOf('=');
                string key = segment.Substring(1, eq - 1), value = segment.Substring(eq + 1, segment.Length - eq - 2);
                if (node.Kind != YKind.Seq) return null;
                foreach (var item in node.Items)
                    if (item.Get(key)?.AsString() == value) return item;
                return null;
            }
            var child = node.Get(segment);
            if (child != null || !create || node.Kind != YKind.Map) return child;
            child = new YNode { Kind = YKind.Map, Keys = Array.Empty<string>(), Values = Array.Empty<YNode>() };
            Append(node, segment, child);
            return child;
        }

        static void Append(YNode map, string key, YNode value)
        {
            int n = map.Keys.Length;
            var keys = new string[n + 1];
            var values = new YNode[n + 1];
            Array.Copy(map.Keys, keys, n);
            Array.Copy(map.Values, values, n);
            keys[n] = key;
            values[n] = value;
            map.Keys = keys;
            map.Values = values;
        }

        /// <summary>Sets the scalar at <paramref name="path"/>, adding the missing maps on the way
        /// (a missing sequence entry is not added: the setting then stays unset).</summary>
        internal static void Set(YNode root, string path, string scalar)
        {
            var segments = path.Split('.');
            var node = root;
            for (int i = 0; i < segments.Length - 1; i++)
            {
                node = Step(node, segments[i], create: true);
                if (node == null) return;
            }
            string last = segments[segments.Length - 1];
            if (node.Kind != YKind.Map) return;
            for (int i = 0; i < node.Keys.Length; i++)
                if (node.Keys[i] == last)
                {
                    node.Values[i] = YNode.MakeScalar(scalar);
                    return;
                }
            Append(node, last, YNode.MakeScalar(scalar));
        }

        /// <summary>Sets a literal map key directly on <paramref name="map"/> without splitting on
        /// <c>'.'</c> or interpreting <c>'['</c> filters.</summary>
        internal static void SetDirect(YNode map, string key, string scalar)
        {
            SetDirectNode(map, key, YNode.MakeScalar(scalar));
        }

        /// <summary>Sets a literal map key directly on <paramref name="map"/> to an arbitrary
        /// <see cref="YNode"/> without splitting on <c>'.'</c> or interpreting <c>'['</c> filters.</summary>
        internal static void SetDirectNode(YNode map, string key, YNode value)
        {
            if (map == null || map.Kind != YKind.Map || key == null) return;
            for (int i = 0; i < map.Keys.Length; i++)
                if (map.Keys[i] == key)
                {
                    map.Values[i] = value;
                    return;
                }
            Append(map, key, value);
        }

        /// <summary>Removes the key at <paramref name="path"/> (of map keys), and each map on the way
        /// that this leaves empty.</summary>
        internal static void Remove(YNode root, string path)
        {
            var segments = path.Split('.');
            var maps = new List<YNode> { root };
            for (int i = 0; i < segments.Length - 1; i++)
            {
                if (maps[^1].Get(segments[i]) is not { Kind: YKind.Map } next) return;
                maps.Add(next);
            }
            for (int i = segments.Length - 1; i >= 0; i--)
            {
                var map = maps[i];
                int at = Array.IndexOf(map.Keys, segments[i]);
                if (at < 0) return;
                var keys = new string[map.Keys.Length - 1];
                var values = new YNode[keys.Length];
                Array.Copy(map.Keys, keys, at);
                Array.Copy(map.Keys, at + 1, keys, at, keys.Length - at);
                Array.Copy(map.Values, values, at);
                Array.Copy(map.Values, at + 1, values, at, values.Length - at);
                map.Keys = keys;
                map.Values = values;
                if (i == 0 || map.Keys.Length > 0) return;
            }
        }

        internal static int Int(YNode root, string path, int fallback = 0) => Find(root, path)?.AsInt(fallback) ?? fallback;
        internal static float Float(YNode root, string path, float fallback = 0) => Find(root, path) is { } n ? (float)n.AsDouble(fallback) : fallback;
        internal static bool Bool(YNode root, string path, bool fallback = false) => Find(root, path) is { } n ? n.AsLong(fallback ? 1 : 0) != 0 : fallback;
        internal static string String(YNode root, string path, string fallback = "") => Find(root, path)?.AsString() ?? fallback;

        internal static void SetInt(YNode root, string path, long value) => Set(root, path, value.ToString(CultureInfo.InvariantCulture));
        internal static void SetBool(YNode root, string path, bool value) => Set(root, path, value ? "1" : "0");
        internal static void SetFloat(YNode root, string path, float value) => Set(root, path, value.ToString("R", CultureInfo.InvariantCulture));

        /// <summary>Sets the node at <paramref name="path"/>, creating intermediate maps as needed.</summary>
        internal static void SetNode(YNode root, string path, YNode value)
        {
            if (root == null) return;
            var segments = path.Split('.');
            var node = root;
            for (int i = 0; i < segments.Length - 1; i++)
            {
                node = Step(node, segments[i], create: true);
                if (node == null) return;
            }
            string last = segments[segments.Length - 1];
            if (node.Kind != YKind.Map) return;
            for (int i = 0; i < node.Keys.Length; i++)
                if (node.Keys[i] == last)
                {
                    node.Values[i] = value;
                    return;
                }
            Append(node, last, value);
        }

        /// <summary>Removes <paramref name="key"/> directly from <paramref name="map"/> without pruning ancestors.</summary>
        internal static bool RemoveKey(YNode map, string key)
        {
            if (map == null || map.Kind != YKind.Map) return false;
            int at = Array.IndexOf(map.Keys, key);
            if (at < 0) return false;
            var keys = new string[map.Keys.Length - 1];
            var values = new YNode[keys.Length];
            Array.Copy(map.Keys, keys, at);
            Array.Copy(map.Keys, at + 1, keys, at, keys.Length - at);
            Array.Copy(map.Values, values, at);
            Array.Copy(map.Values, at + 1, values, at, values.Length - at);
            map.Keys = keys;
            map.Values = values;
            return true;
        }

        internal static string[] StringArray(YNode root, string path)
        {
            if (Find(root, path) is not { Kind: YKind.Seq } node || node.Items == null || node.Items.Length == 0)
                return Array.Empty<string>();
            var result = new string[node.Items.Length];
            for (int i = 0; i < node.Items.Length; i++)
                result[i] = node.Items[i]?.AsString() ?? "";
            return result;
        }

        internal static void SetStringArray(YNode root, string path, string[] values)
        {
            if (values == null || values.Length == 0)
            {
                SetNode(root, path, new YNode { Kind = YKind.Seq, Items = Array.Empty<YNode>() });
                return;
            }
            var items = new YNode[values.Length];
            for (int i = 0; i < values.Length; i++)
                items[i] = YNode.MakeScalar(values[i] ?? "");
            SetNode(root, path, new YNode { Kind = YKind.Seq, Items = items });
        }

        /// <summary>The tree as JSON (maps as objects, sequences as arrays, scalars as strings), as
        /// the native side reads a .meta's tree.</summary>
        internal static string ToJson(YNode node)
        {
            var sb = new StringBuilder();
            Write(sb, node);
            return sb.ToString();
        }

        static void Write(StringBuilder sb, YNode node)
        {
            switch (node?.Kind ?? YKind.Null)
            {
                case YKind.Map:
                    sb.Append('{');
                    for (int i = 0; i < node.Keys.Length; i++)
                    {
                        if (i > 0) sb.Append(',');
                        String(sb, node.Keys[i]);
                        sb.Append(':');
                        Write(sb, node.Values[i]);
                    }
                    sb.Append('}');
                    break;
                case YKind.Seq:
                    sb.Append('[');
                    for (int i = 0; i < node.Items.Length; i++)
                    {
                        if (i > 0) sb.Append(',');
                        Write(sb, node.Items[i]);
                    }
                    sb.Append(']');
                    break;
                case YKind.Scalar:
                    String(sb, node.Scalar);
                    break;
                default:
                    sb.Append("null");
                    break;
            }
        }

        static void String(StringBuilder sb, string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                sb.Append("\"\"");
                return;
            }
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                // Match System.Text.Json's default JavaScriptEncoder escaping byte-for-byte.
                if (c < 0x20 || c > 0x7E || c == '"' || c == '\\' || c == '<' || c == '>' || c == '&' || c == '\'' || c == '+' || c == '`')
                {
                    sb.Append(System.Text.Json.JsonSerializer.Serialize(s));
                    return;
                }
            }
            sb.Append('"').Append(s).Append('"');
        }
    }
}

namespace UnityEditor
{
    public partial class AssetImporter
    {
        /// <summary>The importer's section of the .meta (a copy the properties edit), its key
        /// (TextureImporter, ...) and whether a property changed it.</summary>
        internal YNode m_Settings;
        internal string m_SettingsType;
        internal bool m_SettingsChanged;
        /// <summary>The settings the asset last imported with, as JSON (the .meta's until the
        /// settings a preprocessor leaves differ).</summary>
        internal string m_ImportedSettings;
        /// <summary>The asset's GUID, as its .meta names it.</summary>
        internal string m_Guid;

        internal void Changed()
        {
            m_SettingsChanged = true;
            PromoteCached();
        }
    }

    /// <summary>The texture importer's settings, read from and written to its .meta section (the
    /// default platform's for the per-platform ones).</summary>
    public sealed partial class TextureImporter : AssetImporter
    {
        const string Default = "platformSettings.[buildTarget=DefaultTexturePlatform].";

        internal static string defaultPlatformName
        {
            [Unbound.ImplementedIn(Compat.TextureImporterLegacyBindingsFamily)]
            get
            {
                if (Compat.TextureImporterLegacyBindingsMeasured) return TextureImporterPlatformSettings.DefaultPlatformName;
                Stubs.NotImplemented("UnityEditor.TextureImporter.defaultPlatformName");
                return null;
            }
        }

        internal static string GetTexturePlatformSerializationName(string platformName) =>
            TextureImporterPlatformSettings.NormalizePlatformName(platformName);

        int I(string path, int fallback = 0) => MetaSettings.Int(m_Settings, path, fallback);
        bool B(string path) => MetaSettings.Bool(m_Settings, path);
        void SetI(string path, long value) { NeedsPlatform(path); MetaSettings.SetInt(m_Settings, path, value); Changed(); }
        void SetB(string path, bool value) { NeedsPlatform(path); MetaSettings.SetBool(m_Settings, path, value); Changed(); }

        /// <summary>A default-platform setting of a .meta without that platform's entry is not kept.</summary>
        void NeedsPlatform(string path)
        {
            if (path.StartsWith(Default, StringComparison.Ordinal) && MetaSettings.Find(m_Settings, Default.TrimEnd('.')) == null)
                Debug.LogWarning($"Unbound: {assetPath}'s .meta has no DefaultTexturePlatform settings; {path.Substring(Default.Length)} set by a script is not kept");
        }

        /// <summary>Changing the type sets what the type implies, as
        /// <see cref="TextureImporterSettings.ApplyTextureType"/> does (matches the Unity 6000.0.71f1
        /// Editor, tests/projects/assetpostprocessors Sprite.png: a Default texture made a Sprite turns
        /// mip maps, non-power-of-two scaling and repeating off and alpha is transparency on). The
        /// sprite mode stays (a Sprite type without one gets Single), and setting the type a texture
        /// has changes nothing (both unmeasured).</summary>
        public TextureImporterType textureType
        {
            get { CheckImporterState("get_textureType"); return (TextureImporterType)Read(m_Settings, "textureType"); }
            set
            {
                CheckImporterState("set_textureType");
                if (value == (TextureImporterType)Read(m_Settings, "textureType")) return;
                int spriteMode = Read(m_Settings, "spriteMode");
                var settings = new TextureImporterSettings();
                ReadTextureSettings(settings);
                settings.ApplyTextureType(value);
                settings.spriteMode = value == TextureImporterType.Sprite && spriteMode == 0 ? (int)SpriteImportMode.Single : spriteMode;
                SetTextureSettings(settings);
            }
        }

        public int maxTextureSize
        {
            get { CheckImporterState("get_maxTextureSize"); return I(Default + "maxTextureSize", 2048); }
            set { CheckImporterState("set_maxTextureSize"); SetI(Default + "maxTextureSize", value); }
        }

        public TextureImporterCompression textureCompression
        {
            get { CheckImporterState("get_textureCompression"); return (TextureImporterCompression)I(Default + "textureCompression", 1); }
            set { CheckImporterState("set_textureCompression"); SetI(Default + "textureCompression", (int)value); }
        }

        public int compressionQuality
        {
            get { CheckImporterState("get_compressionQuality"); return I(Default + "compressionQuality", 50); }
            set { CheckImporterState("set_compressionQuality"); SetI(Default + "compressionQuality", value); }
        }

        public bool crunchedCompression
        {
            get { CheckImporterState("get_crunchedCompression"); return B(Default + "crunchedCompression"); }
            set { CheckImporterState("set_crunchedCompression"); SetB(Default + "crunchedCompression", value); }
        }

        public FilterMode filterMode
        {
            get { CheckImporterState("get_filterMode"); return (FilterMode)Read(m_Settings, "textureSettings.filterMode"); }
            set { CheckImporterState("set_filterMode"); SetI("textureSettings.filterMode", (int)value); }
        }

        /// <summary>Mipmap streaming (the .meta's streamingMipmaps).</summary>
        public bool streamingMipmaps
        {
            get { CheckImporterState("get_streamingMipmaps"); return B("streamingMipmaps"); }
            set { CheckImporterState("set_streamingMipmaps"); SetB("streamingMipmaps", value); }
        }

        /// <summary>Mipmap streaming's priority (the .meta's streamingMipmapsPriority).</summary>
        public int streamingMipmapsPriority
        {
            get { CheckImporterState("get_streamingMipmapsPriority"); return I("streamingMipmapsPriority"); }
            set { CheckImporterState("set_streamingMipmapsPriority"); SetI("streamingMipmapsPriority", value); }
        }

        public string mipmapLimitGroupName
        {
            get { CheckImporterState("get_mipmapLimitGroupName"); return MetaSettings.Find(m_Settings, "mipmapLimitGroupName")?.AsString() ?? ""; }
            set
            {
                CheckImporterState("set_mipmapLimitGroupName");
                if (m_Settings == null) return;
                MetaSettings.Set(m_Settings, "mipmapLimitGroupName", value ?? "");
                Changed();
            }
        }

        public int anisoLevel
        {
            get { CheckImporterState("get_anisoLevel"); return Read(m_Settings, "textureSettings.aniso"); }
            set { CheckImporterState("set_anisoLevel"); SetI("textureSettings.aniso", value); }
        }

        public float mipMapBias
        {
            get { CheckImporterState("get_mipMapBias"); return MetaSettings.Float(m_Settings, "textureSettings.mipBias"); }
            set { CheckImporterState("set_mipMapBias"); MetaSettings.SetFloat(m_Settings, "textureSettings.mipBias", value); Changed(); }
        }

        /// <summary>The U wrap mode; setting it sets all three.</summary>
        public TextureWrapMode wrapMode
        {
            get { CheckImporterState("get_wrapMode"); return (TextureWrapMode)Read(m_Settings, "textureSettings.wrapU"); }
            set
            {
                CheckImporterState("set_wrapMode");
                SetI("textureSettings.wrapU", (int)value);
                SetI("textureSettings.wrapV", (int)value);
                SetI("textureSettings.wrapW", (int)value);
            }
        }

        public TextureWrapMode wrapModeU
        {
            get { CheckImporterState("get_wrapModeU"); return (TextureWrapMode)Read(m_Settings, "textureSettings.wrapU"); }
            set { CheckImporterState("set_wrapModeU"); SetI("textureSettings.wrapU", (int)value); }
        }

        public TextureWrapMode wrapModeV
        {
            get { CheckImporterState("get_wrapModeV"); return (TextureWrapMode)Read(m_Settings, "textureSettings.wrapV"); }
            set { CheckImporterState("set_wrapModeV"); SetI("textureSettings.wrapV", (int)value); }
        }

        public TextureWrapMode wrapModeW
        {
            get { CheckImporterState("get_wrapModeW"); return (TextureWrapMode)Read(m_Settings, "textureSettings.wrapW"); }
            set { CheckImporterState("set_wrapModeW"); SetI("textureSettings.wrapW", (int)value); }
        }

        public bool mipmapEnabled
        {
            get { CheckImporterState("get_mipmapEnabled"); return Read(m_Settings, "mipmaps.enableMipMap") != 0; }
            set { CheckImporterState("set_mipmapEnabled"); SetB("mipmaps.enableMipMap", value); }
        }

        public bool isReadable
        {
            get { CheckImporterState("get_isReadable"); return Read(m_Settings, "isReadable") != 0; }
            set { CheckImporterState("set_isReadable"); SetB("isReadable", value); }
        }

        public bool sRGBTexture
        {
            get { CheckImporterState("get_sRGBTexture"); return Read(m_Settings, "mipmaps.sRGBTexture") != 0; }
            set { CheckImporterState("set_sRGBTexture"); SetB("mipmaps.sRGBTexture", value); }
        }

        public TextureImporterNPOTScale npotScale
        {
            get
            {
                CheckImporterState("get_npotScale");
                return SpriteImports.NpotScaleOf((TextureImporterType)Read(m_Settings, "textureType"), (TextureImporterNPOTScale)Read(m_Settings, "nPOTScale"));
            }
            set { CheckImporterState("set_npotScale"); SetI("nPOTScale", (int)value); }
        }

        public bool alphaIsTransparency
        {
            get { CheckImporterState("get_alphaIsTransparency"); return Read(m_Settings, "alphaIsTransparency") != 0; }
            set { CheckImporterState("set_alphaIsTransparency"); SetB("alphaIsTransparency", value); }
        }

        public TextureImporterAlphaSource alphaSource
        {
            get { CheckImporterState("get_alphaSource"); return (TextureImporterAlphaSource)Read(m_Settings, "alphaUsage"); }
            set { CheckImporterState("set_alphaSource"); SetI("alphaUsage", (int)value); }
        }

        [global::System.Obsolete("Use UnityEditor.TextureImporter.alphaSource instead.")]
        public bool grayscaleToAlpha
        {
            [Unbound.ImplementedIn(Compat.TextureImporterLegacyBindingsFamily)]
            get
            {
                if (Compat.TextureImporterLegacyBindingsMeasured) return alphaSource == TextureImporterAlphaSource.FromGrayScale;
                Stubs.NotImplemented("UnityEditor.TextureImporter.grayscaleToAlpha");
                return false;
            }
            [Unbound.ImplementedIn(Compat.TextureImporterLegacyBindingsFamily)]
            set
            {
                if (Compat.TextureImporterLegacyBindingsMeasured)
                    alphaSource = value ? TextureImporterAlphaSource.FromGrayScale : TextureImporterAlphaSource.FromInput;
                else
                    Stubs.NotImplemented("UnityEditor.TextureImporter.grayscaleToAlpha");
            }
        }

        public SpriteImportMode spriteImportMode
        {
            get { CheckImporterState("get_spriteImportMode"); return (SpriteImportMode)Read(m_Settings, "spriteMode"); }
            set { CheckImporterState("set_spriteImportMode"); SetI("spriteMode", (int)value); }
        }

        public float spritePixelsPerUnit
        {
            get { CheckImporterState("get_spritePixelsPerUnit"); return MetaSettings.Float(m_Settings, "spritePixelsToUnits", 100); }
            set { CheckImporterState("set_spritePixelsPerUnit"); MetaSettings.SetFloat(m_Settings, "spritePixelsToUnits", value); Changed(); }
        }

        /// <summary>A single sprite's pivot (<c>spritePivot</c> in the .meta; matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/projectwrites 08.importer.pivot).</summary>
        public Vector2 spritePivot
        {
            get { CheckImporterState("get_spritePivot"); return new Vector2(MetaSettings.Float(m_Settings, "spritePivot.x", DefaultPivot), MetaSettings.Float(m_Settings, "spritePivot.y", DefaultPivot)); }
            set
            {
                CheckImporterState("set_spritePivot");
                MetaSettings.SetFloat(m_Settings, "spritePivot.x", value.x);
                MetaSettings.SetFloat(m_Settings, "spritePivot.y", value.y);
                Changed();
            }
        }

        /// <summary>A single sprite's border, left, bottom, right, top (<c>spriteBorder</c> in the
        /// .meta; tests/projects/projectwrites 08.importer.pivot).</summary>
        public Vector4 spriteBorder
        {
            get
            {
                CheckImporterState("get_spriteBorder");
                return new Vector4(MetaSettings.Float(m_Settings, "spriteBorder.x"), MetaSettings.Float(m_Settings, "spriteBorder.y"),
                    MetaSettings.Float(m_Settings, "spriteBorder.z"), MetaSettings.Float(m_Settings, "spriteBorder.w"));
            }
            set
            {
                CheckImporterState("set_spriteBorder");
                MetaSettings.SetFloat(m_Settings, "spriteBorder.x", value.x);
                MetaSettings.SetFloat(m_Settings, "spriteBorder.y", value.y);
                MetaSettings.SetFloat(m_Settings, "spriteBorder.z", value.z);
                MetaSettings.SetFloat(m_Settings, "spriteBorder.w", value.w);
                Changed();
            }
        }

        /// <summary>The pivot of a .meta without one: the sprite's centre, as a new texture's
        /// .meta has it (crates/unbound-assets/src/new_meta/emit.rs).</summary>
        const float DefaultPivot = 0.5f;

        public bool convertToNormalmap
        {
            get { CheckImporterState("get_convertToNormalmap"); return Read(m_Settings, "bumpmap.convertToNormalMap") != 0; }
            set { CheckImporterState("set_convertToNormalmap"); SetB("bumpmap.convertToNormalMap", value); }
        }

        public TextureImporterMipFilter mipmapFilter
        {
            get { CheckImporterState("get_mipmapFilter"); return (TextureImporterMipFilter)Read(m_Settings, "mipmaps.mipMapMode"); }
            set { CheckImporterState("set_mipmapFilter"); SetI("mipmaps.mipMapMode", (int)value); }
        }

        /// <summary>How a cube map is made from the image (the .meta's <c>generateCubemap</c>;
        /// tests/projects/guidonlymetas texture.*.importer).</summary>
        public TextureImporterGenerateCubemap generateCubemap
        {
            get { CheckImporterState("get_generateCubemap"); return (TextureImporterGenerateCubemap)Read(m_Settings, "generateCubemap"); }
            set { CheckImporterState("set_generateCubemap"); SetI("generateCubemap", (int)value); }
        }

        public TextureImporterShape textureShape
        {
            get { CheckImporterState("get_textureShape"); return (TextureImporterShape)Read(m_Settings, "textureShape"); }
            set { CheckImporterState("set_textureShape"); SetI("textureShape", (int)value); }
        }

        public bool mipMapsPreserveCoverage
        {
            get { CheckImporterState("get_mipMapsPreserveCoverage"); return Read(m_Settings, "mipmaps.mipMapsPreserveCoverage") != 0; }
            set { CheckImporterState("set_mipMapsPreserveCoverage"); SetB("mipmaps.mipMapsPreserveCoverage", value); }
        }

        public float alphaTestReferenceValue
        {
            get { CheckImporterState("get_alphaTestReferenceValue"); return MetaSettings.Float(m_Settings, "mipmaps.alphaTestReferenceValue", AlphaTestReference); }
            set { CheckImporterState("set_alphaTestReferenceValue"); MetaSettings.SetFloat(m_Settings, "mipmaps.alphaTestReferenceValue", value); Changed(); }
        }

        /// <summary>The settings <see cref="TextureImporterSettings"/> holds, from this importer's.</summary>
        public void ReadTextureSettings(TextureImporterSettings dest)
        {
            if (dest == null) throw new ArgumentNullException(nameof(dest));
            foreach (var (path, read, _) in s_SettingsFields) read(dest, m_Settings, path);
        }

        /// <summary>Writes the settings that differ from the importer's own (a sparse .meta keeps
        /// the keys it leaves out).</summary>
        public void SetTextureSettings(TextureImporterSettings src)
        {
            if (src == null) throw new ArgumentNullException(nameof(src));
            var current = new TextureImporterSettings();
            ReadTextureSettings(current);
            var before = new YNode { Kind = YKind.Map, Keys = Array.Empty<string>(), Values = Array.Empty<YNode>() };
            var after = new YNode { Kind = YKind.Map, Keys = Array.Empty<string>(), Values = Array.Empty<YNode>() };
            foreach (var (path, _, write) in s_SettingsFields)
            {
                write(current, before, path);
                write(src, after, path);
                if (MetaSettings.Find(before, path)?.AsString() != MetaSettings.Find(after, path)?.AsString())
                    write(src, m_Settings, path);
            }
            // A missing key whose reading the written settings changed (a wrap mode under a new
            // type) is written as asked.
            var check = new TextureImporterSettings();
            ReadTextureSettings(check);
            var read = new YNode { Kind = YKind.Map, Keys = Array.Empty<string>(), Values = Array.Empty<YNode>() };
            foreach (var (path, _, write) in s_SettingsFields)
            {
                write(check, read, path);
                if (MetaSettings.Find(read, path)?.AsString() != MetaSettings.Find(after, path)?.AsString())
                    write(src, m_Settings, path);
            }
            Changed();
        }

        /// <summary>The .meta key of each setting <see cref="TextureImporterSettings"/> holds that
        /// the import reads, read as the import reads it (<see cref="Read"/>).</summary>
        static readonly (string, Action<TextureImporterSettings, YNode, string>, Action<TextureImporterSettings, YNode, string>)[] s_SettingsFields =
        {
            Int("textureType", s => (int)s.textureType, (s, v) => s.textureType = (TextureImporterType)v),
            Int("textureShape", s => (int)s.textureShape, (s, v) => s.textureShape = (TextureImporterShape)v),
            Int("mipmaps.enableMipMap", s => s.mipmapEnabled ? 1 : 0, (s, v) => s.mipmapEnabled = v != 0),
            Int("mipmaps.sRGBTexture", s => s.sRGBTexture ? 1 : 0, (s, v) => s.sRGBTexture = v != 0),
            Int("mipmaps.mipMapMode", s => (int)s.mipmapFilter, (s, v) => s.mipmapFilter = (TextureImporterMipFilter)v),
            Int("mipmaps.borderMipMap", s => s.borderMipmap ? 1 : 0, (s, v) => s.borderMipmap = v != 0),
            Int("mipmaps.fadeOut", s => s.fadeOut ? 1 : 0, (s, v) => s.fadeOut = v != 0),
            Int("mipmaps.mipMapsPreserveCoverage", s => s.mipMapsPreserveCoverage ? 1 : 0, (s, v) => s.mipMapsPreserveCoverage = v != 0),
            Float("mipmaps.alphaTestReferenceValue", AlphaTestReference, s => s.alphaTestReferenceValue, (s, v) => s.alphaTestReferenceValue = v),
            Int("streamingMipmaps", s => s.streamingMipmaps ? 1 : 0, (s, v) => s.streamingMipmaps = v != 0),
            Int("bumpmap.convertToNormalMap", s => s.convertToNormalMap ? 1 : 0, (s, v) => s.convertToNormalMap = v != 0),
            Float("bumpmap.heightScale", 0.25f, s => s.heightmapScale, (s, v) => s.heightmapScale = v),
            Int("bumpmap.flipGreenChannel", s => s.flipGreenChannel ? 1 : 0, (s, v) => s.flipGreenChannel = v != 0),
            Int("isReadable", s => s.readable ? 1 : 0, (s, v) => s.readable = v != 0),
            Int("nPOTScale", s => (int)s.npotScale, (s, v) => s.npotScale = (TextureImporterNPOTScale)v),
            Int("alphaUsage", s => (int)s.alphaSource, (s, v) => s.alphaSource = (TextureImporterAlphaSource)v),
            Int("alphaIsTransparency", s => s.alphaIsTransparency ? 1 : 0, (s, v) => s.alphaIsTransparency = v != 0),
            Int("spriteMode", s => s.spriteMode, (s, v) => s.spriteMode = v),
            Int("spriteMeshType", s => (int)s.spriteMeshType, (s, v) => s.spriteMeshType = (SpriteMeshType)v),
            Int("spriteExtrude", s => (int)s.spriteExtrude, (s, v) => s.spriteExtrude = (uint)Math.Max(0, v)),
            Int("spriteGenerateFallbackPhysicsShape", s => s.spriteGenerateFallbackPhysicsShape ? 1 : 0, (s, v) => s.spriteGenerateFallbackPhysicsShape = v != 0),
            Int("singleChannelComponent", s => (int)s.singleChannelComponent, (s, v) => s.singleChannelComponent = (TextureImporterSingleChannelComponent)v),
            Int("textureSettings.filterMode", s => (int)s.filterMode, (s, v) => s.filterMode = (FilterMode)v),
            Int("textureSettings.aniso", s => s.aniso, (s, v) => s.aniso = v),
            Float("textureSettings.mipBias", 0f, s => s.mipmapBias, (s, v) => s.mipmapBias = v),
            Int("textureSettings.wrapU", s => (int)s.wrapModeU, (s, v) => s.wrapModeU = (TextureWrapMode)v),
            Int("textureSettings.wrapV", s => (int)s.wrapModeV, (s, v) => s.wrapModeV = (TextureWrapMode)v),
            Int("textureSettings.wrapW", s => (int)s.wrapModeW, (s, v) => s.wrapModeW = (TextureWrapMode)v),
            Int("generateCubemap", s => (int)s.generateCubemap, (s, v) => s.generateCubemap = (TextureImporterGenerateCubemap)v),
            Int("cubemapConvolution", s => (int)s.cubemapConvolution, (s, v) => s.cubemapConvolution = (TextureImporterCubemapConvolution)v),
            Int("seamlessCubemap", s => s.seamlessCubemap ? 1 : 0, (s, v) => s.seamlessCubemap = v != 0),
            Int("flipbookRows", s => s.flipbookRows, (s, v) => s.flipbookRows = v),
            Int("flipbookColumns", s => s.flipbookColumns, (s, v) => s.flipbookColumns = v),
            Int("ignorePngGamma", s => s.ignorePngGamma ? 1 : 0, (s, v) => s.ignorePngGamma = v != 0),
            Float("spritePixelsToUnits", 100, s => s.spritePixelsPerUnit, (s, v) => s.spritePixelsPerUnit = v),
            Float("spritePivot.x", DefaultPivot, s => s.spritePivot.x, (s, v) => s.spritePivot = new Vector2(v, s.spritePivot.y)),
            Float("spritePivot.y", DefaultPivot, s => s.spritePivot.y, (s, v) => s.spritePivot = new Vector2(s.spritePivot.x, v)),
            Float("spriteBorder.x", 0, s => s.spriteBorder.x, (s, v) => s.spriteBorder = new Vector4(v, s.spriteBorder.y, s.spriteBorder.z, s.spriteBorder.w)),
            Float("spriteBorder.y", 0, s => s.spriteBorder.y, (s, v) => s.spriteBorder = new Vector4(s.spriteBorder.x, v, s.spriteBorder.z, s.spriteBorder.w)),
            Float("spriteBorder.z", 0, s => s.spriteBorder.z, (s, v) => s.spriteBorder = new Vector4(s.spriteBorder.x, s.spriteBorder.y, v, s.spriteBorder.w)),
            Float("spriteBorder.w", 0, s => s.spriteBorder.w, (s, v) => s.spriteBorder = new Vector4(s.spriteBorder.x, s.spriteBorder.y, s.spriteBorder.z, v)),
        };


        /// <summary>The <c>alphaTestReferenceValue</c> of a .meta without one.</summary>
        const float AlphaTestReference = 0.5f;

        /// <summary>An integer setting as Unbound's texture import reads it
        /// (crates/unbound-assets/src/texture.rs): its key, else (missing or -1) the type's default;
        /// a wrap reads <see cref="Wrap"/>, a missing sRGB flag the older <c>linearTexture</c>, a
        /// missing alpha source the older <c>grayScaleToAlpha</c>.</summary>
        internal static int Read(YNode root, string path)
        {
            if (path is "textureSettings.wrapU" or "textureSettings.wrapV" or "textureSettings.wrapW")
            {
                int wrap = Wrap(root, path);
                return wrap < 0 ? TypeDefault(root, path) : wrap;
            }
            var node = MetaSettings.Find(root, path);
            if (node == null)
            {
                switch (path)
                {
                    case "mipmaps.sRGBTexture":
                        return MetaSettings.Bool(root, "mipmaps.linearTexture") ? 0 : 1;
                    case "alphaUsage":
                        return MetaSettings.Bool(root, "grayScaleToAlpha") ? 2 : 1;
                }
                return TypeDefault(root, path);
            }
            int value = node.AsInt(-1);
            return value < 0 ? TypeDefault(root, path) : value;
        }

        /// <summary>A wrap setting as the import reads it, -1 for the type's default: its key, else the
        /// older per-texture <c>wrapMode</c>, else Repeat whatever the type in settings of the
        /// release's serialized version or of none (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/importermeta change.GuiNoWrap, tests/projects/spritemeta importer/Bare,
        /// KeepWrapV2), the type's default in older ones (not measured). Settings of version 1 are
        /// read as version 2 when the importer loads them (<see cref="ImporterLayout.VersionOneReadValues"/>).</summary>
        static int Wrap(YNode root, string path)
        {
            var node = MetaSettings.Find(root, path) ?? MetaSettings.Find(root, "textureSettings.wrapMode");
            return node != null ? node.AsInt(-1) : MissingWrap(root);
        }

        /// <summary>A wrap no settings hold (<see cref="Wrap"/>): Repeat, -1 (the type's default) in a
        /// section of an older serialized version than the release's.</summary>
        internal static int MissingWrap(YNode root) =>
            MetaSettings.Find(root, "serializedVersion") is { } version && version.AsInt(CurrentSerializedVersion) < CurrentSerializedVersion ? -1 : 0;

        /// <summary>The TextureImporter's serialized version in the 6000.0 Editor's .meta files
        /// (crates/unbound-assets/src/new_meta/emit.rs).</summary>
        const int CurrentSerializedVersion = 13;

        /// <summary>What a missing or -1 setting means: Clamp wrapping for the UI types (Sprite,
        /// GUI, Cursor) and Repeat for the others; bilinear filtering, anisotropy 1, mip maps,
        /// sRGB, power-of-two scaling to the nearest, alpha from the input, the 2D shape and the
        /// six-frame cubemap layout, a flipbook of one cell (tests/projects/importermeta
        /// change.Missing); 0 (off) for the rest.</summary>
        static int TypeDefault(YNode root, string path) => path switch
        {
            "textureSettings.wrapU" or "textureSettings.wrapV" or "textureSettings.wrapW" =>
                MetaSettings.Int(root, "textureType") is 8 or 2 or 7 ? 1 : 0,
            "textureSettings.filterMode" or "textureSettings.aniso" or "mipmaps.enableMipMap" or "mipmaps.sRGBTexture"
                or "nPOTScale" or "alphaUsage" or "textureShape" or "spriteMeshType" or "spriteExtrude"
                or "spriteGenerateFallbackPhysicsShape" or "flipbookRows" or "flipbookColumns" => 1,
            "generateCubemap" => 6,
            _ => 0,
        };

        static (string, Action<TextureImporterSettings, YNode, string>, Action<TextureImporterSettings, YNode, string>) Int(
            string path, Func<TextureImporterSettings, int> get, Action<TextureImporterSettings, int> set) =>
            (path, (s, node, p) => set(s, Read(node, p)), (s, node, p) => MetaSettings.SetInt(node, p, get(s)));

        static (string, Action<TextureImporterSettings, YNode, string>, Action<TextureImporterSettings, YNode, string>) Float(
            string path, float missing, Func<TextureImporterSettings, float> get, Action<TextureImporterSettings, float> set) =>
            (path, (s, node, p) => set(s, MetaSettings.Find(node, p) is { } v ? (float)v.AsDouble(missing) : missing), (s, node, p) => MetaSettings.SetFloat(node, p, get(s)));
    }

    /// <summary>The model importer's settings, read from and written to its .meta section.</summary>
    public partial class ModelImporter : AssetImporter
    {
        Avatar m_LiveSourceAvatar;
        bool m_HasLiveSourceAvatar;
        bool m_AvatarSetupExplicit;
        string m_AutoMapDiskValue;
        bool m_AutoMapResetOnReimport;

        internal override bool HasPendingInMemoryEdits =>
            base.HasPendingInMemoryEdits || m_HasLiveSourceAvatar || m_AutoMapResetOnReimport;

        int I(string path, int fallback = 0) => MetaSettings.Int(m_Settings, path, fallback);
        float Flt(string path, float fallback = 0f) => MetaSettings.Float(m_Settings, path, fallback);
        bool B(string path, bool fallback = false) => MetaSettings.Bool(m_Settings, path, fallback);
        void SetI(string path, long value) { MetaSettings.SetInt(m_Settings, path, value); Changed(); }
        void SetF(string path, float value) { MetaSettings.SetFloat(m_Settings, path, value); Changed(); }
        void SetB(string path, bool value) { MetaSettings.SetBool(m_Settings, path, value); Changed(); }

        /// <summary>Matches crates/unbound-assets/src/model.rs: metas since Unity 2019.3
        /// (serializedVersion >= 19300) use current defaults when keys are omitted.</summary>
        bool IsCurrentMetaVersion => I("serializedVersion", 22200) >= 19300;

        int ReadMeshOptimizationFlags()
        {
            if (MetaSettings.Find(m_Settings, "meshes.meshOptimizationFlags") is { } flagsNode)
                return flagsNode.AsInt((int)MeshOptimizationFlags.Everything);
            if (MetaSettings.Find(m_Settings, "meshes.optimizeMeshForGPU") is { } legacy)
                return legacy.AsLong(1) == 0 ? (int)MeshOptimizationFlags.PolygonOrder : (int)MeshOptimizationFlags.Everything;
            return (int)MeshOptimizationFlags.Everything;
        }

        static bool Measured(string member)
        {
            if (Compat.ModelAudioImportersMeasured) return true;
            Stubs.NotImplemented("UnityEditor.ModelImporter." + member);
            return false;
        }

        internal override void ReadSettings(YNode body)
        {
            m_LiveSourceAvatar = null;
            m_HasLiveSourceAvatar = false;
            m_AvatarSetupExplicit = false;
            m_AutoMapDiskValue = null;
            m_AutoMapResetOnReimport = false;
        }

        internal override void SettingsWritten()
        {
            m_AutoMapDiskValue = null;
            m_AutoMapResetOnReimport = false;
        }

        internal override YNode SavedSettings()
        {
            if (!m_AutoMapResetOnReimport || m_Settings == null) return m_Settings;
            var copy = MetaSettings.Clone(m_Settings);
            if (m_AutoMapDiskValue != null)
                MetaSettings.Set(copy, "autoGenerateAvatarMappingIfUnspecified", m_AutoMapDiskValue);
            else
                MetaSettings.Remove(copy, "autoGenerateAvatarMappingIfUnspecified");
            return copy;
        }

        internal override void Reimported()
        {
            m_LiveSourceAvatar = null;
            m_HasLiveSourceAvatar = false;
            if (Compat.ModelAudioImportersMeasured && m_Settings != null)
            {
                // Unity 6000.0 resets autoGenerateAvatarMappingIfUnspecified to true in memory
                // after import without marking the importer dirty on disk
                // (tests/projects/modelaudioimporters model/save/writeIfDirty, model/save/reloaded).
                var prev = MetaSettings.Find(m_Settings, "autoGenerateAvatarMappingIfUnspecified")?.Scalar;
                if (prev != "1")
                {
                    m_AutoMapDiskValue = prev;
                    m_AutoMapResetOnReimport = true;
                    PromoteCached();
                    MetaSettings.SetBool(m_Settings, "autoGenerateAvatarMappingIfUnspecified", true);
                    m_ImportedSettings = MetaSettings.ToJson(m_Settings);
                }
            }
        }

        string AssetExtension => string.IsNullOrEmpty(assetPath) ? "" : System.IO.Path.GetExtension(assetPath);

        public float globalScale
        {
            get { CheckImporterState("get_globalScale"); return MetaSettings.Float(m_Settings, "meshes.globalScale", 1); }
            set
            {
                CheckImporterState("set_globalScale");
                MetaSettings.SetFloat(m_Settings, "meshes.globalScale", value);
                // The human description keeps the model's scale too (tests/projects/projectwrites 08.importer.model).
                MetaSettings.SetFloat(m_Settings, "humanDescription.globalScale", value);
                Changed();
            }
        }

        public bool useFileScale
        {
            get { CheckImporterState("get_useFileScale"); return MetaSettings.Bool(m_Settings, "meshes.useFileScale", true); }
            set { CheckImporterState("set_useFileScale"); SetB("meshes.useFileScale", value); }
        }

        [global::System.Obsolete("Use useFileScale instead")]
        public bool isFileScaleUsed
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_isFileScaleUsed");
                if (!Measured(nameof(isFileScaleUsed))) return default;
                return B("meshes.useFileScale", true);
            }
        }

        public bool useFileUnits
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_useFileUnits");
                if (!Measured(nameof(useFileUnits))) return default;
                return B("meshes.useFileUnits", true);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_useFileUnits");
                if (!Measured(nameof(useFileUnits))) return;
                SetB("meshes.useFileUnits", value);
            }
        }

        public bool isUseFileUnitsSupported
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_isUseFileUnitsSupported");
                if (!Measured(nameof(isUseFileUnitsSupported))) return default;
                // Unity 6000.0 Scripting API: UseFileUnits is supported only on .max files.
                return AssetExtension.Equals(".max", StringComparison.OrdinalIgnoreCase);
            }
        }

        public bool importAnimation
        {
            get { CheckImporterState("get_importAnimation"); return MetaSettings.Bool(m_Settings, "importAnimation", true); }
            set { CheckImporterState("set_importAnimation"); SetB("importAnimation", value); }
        }

        public ModelImporterMaterialImportMode materialImportMode
        {
            get { CheckImporterState("get_materialImportMode"); return (ModelImporterMaterialImportMode)I("materials.materialImportMode", 2); }
            set { CheckImporterState("set_materialImportMode"); SetI("materials.materialImportMode", (int)value); }
        }

        public ModelImporterMaterialName materialName
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_materialName");
                if (!Measured(nameof(materialName))) return default;
                return (ModelImporterMaterialName)I("materials.materialName", 0);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_materialName");
                if (!Measured(nameof(materialName))) return;
                SetI("materials.materialName", (int)value);
            }
        }

        public ModelImporterMaterialSearch materialSearch
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_materialSearch");
                if (!Measured(nameof(materialSearch))) return default;
                return (ModelImporterMaterialSearch)I("materials.materialSearch", 1);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_materialSearch");
                if (!Measured(nameof(materialSearch))) return;
                SetI("materials.materialSearch", (int)value);
            }
        }

        public ModelImporterMaterialLocation materialLocation
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_materialLocation");
                if (!Measured(nameof(materialLocation))) return default;
                int fallback = IsCurrentMetaVersion ? (int)ModelImporterMaterialLocation.InPrefab : (int)ModelImporterMaterialLocation.External;
                return (ModelImporterMaterialLocation)I("materials.materialLocation", fallback);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_materialLocation");
                if (!Measured(nameof(materialLocation))) return;
                SetI("materials.materialLocation", (int)value);
            }
        }

        bool HasSerializedVersion => MetaSettings.Find(m_Settings, "serializedVersion") != null;

        /// <summary>Read/Write: the meshes section's in older .meta layouts (or unversioned metas
        /// that set it), else the animations section's. An empty/guid-only section without
        /// <c>serializedVersion</c> defaults to true (matches Unity 6000.0.71f1,
        /// tests/projects/metayamlresilience).</summary>
        string ReadableKey => (!HasSerializedVersion || I("serializedVersion") < 19300)
            && MetaSettings.Find(m_Settings, "meshes.isReadable") != null
            ? "meshes.isReadable"
            : "animations.isReadable";

        public bool isReadable
        {
            get { CheckImporterState("get_isReadable"); return B(ReadableKey, !HasSerializedVersion); }
            set { CheckImporterState("set_isReadable"); SetB(ReadableKey, value); }
        }

        public bool addCollider
        {
            get { CheckImporterState("get_addCollider"); return B("meshes.addColliders"); }
            set { CheckImporterState("set_addCollider"); SetB("meshes.addColliders", value); }
        }

        public bool importVisibility
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_importVisibility");
                if (!Measured(nameof(importVisibility))) return default;
                return B("meshes.importVisibility", true);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_importVisibility");
                if (!Measured(nameof(importVisibility))) return;
                SetB("meshes.importVisibility", value);
            }
        }

        public bool useSRGBMaterialColor
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_useSRGBMaterialColor");
                if (!Measured(nameof(useSRGBMaterialColor))) return default;
                return B("meshes.useSRGBMaterialColor", true);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_useSRGBMaterialColor");
                if (!Measured(nameof(useSRGBMaterialColor))) return;
                SetB("meshes.useSRGBMaterialColor", value);
            }
        }

        public bool sortHierarchyByName
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_sortHierarchyByName");
                if (!Measured(nameof(sortHierarchyByName))) return default;
                return B("meshes.sortHierarchyByName", true);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_sortHierarchyByName");
                if (!Measured(nameof(sortHierarchyByName))) return;
                SetB("meshes.sortHierarchyByName", value);
            }
        }

        public bool swapUVChannels
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_swapUVChannels");
                if (!Measured(nameof(swapUVChannels))) return default;
                return B("meshes.swapUVChannels");
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_swapUVChannels");
                if (!Measured(nameof(swapUVChannels))) return;
                SetB("meshes.swapUVChannels", value);
            }
        }

        public bool keepQuads
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_keepQuads");
                if (!Measured(nameof(keepQuads))) return default;
                return B("meshes.keepQuads");
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_keepQuads");
                if (!Measured(nameof(keepQuads))) return;
                SetB("meshes.keepQuads", value);
            }
        }

        public bool weldVertices
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_weldVertices");
                if (!Measured(nameof(weldVertices))) return default;
                return B("meshes.weldVertices", true);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_weldVertices");
                if (!Measured(nameof(weldVertices))) return;
                SetB("meshes.weldVertices", value);
            }
        }

        public bool bakeAxisConversion
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_bakeAxisConversion");
                if (!Measured(nameof(bakeAxisConversion))) return default;
                return B("meshes.bakeAxisConversion");
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_bakeAxisConversion");
                if (!Measured(nameof(bakeAxisConversion))) return;
                SetB("meshes.bakeAxisConversion", value);
            }
        }

        public bool preserveHierarchy
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_preserveHierarchy");
                if (!Measured(nameof(preserveHierarchy))) return default;
                return B("meshes.preserveHierarchy");
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_preserveHierarchy");
                if (!Measured(nameof(preserveHierarchy))) return;
                SetB("meshes.preserveHierarchy", value);
            }
        }

        public bool strictVertexDataChecks
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_strictVertexDataChecks");
                if (!Measured(nameof(strictVertexDataChecks))) return default;
                return B("meshes.strictVertexDataChecks");
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_strictVertexDataChecks");
                if (!Measured(nameof(strictVertexDataChecks))) return;
                SetB("meshes.strictVertexDataChecks", value);
            }
        }

        public ModelImporterIndexFormat indexFormat
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_indexFormat");
                if (!Measured(nameof(indexFormat))) return default;
                return (ModelImporterIndexFormat)I("meshes.indexFormat", 0);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_indexFormat");
                if (!Measured(nameof(indexFormat))) return;
                SetI("meshes.indexFormat", (int)value);
            }
        }

        public MeshOptimizationFlags meshOptimizationFlags
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_meshOptimizationFlags");
                if (!Measured(nameof(meshOptimizationFlags))) return default;
                return (MeshOptimizationFlags)ReadMeshOptimizationFlags();
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_meshOptimizationFlags");
                if (!Measured(nameof(meshOptimizationFlags))) return;
                SetI("meshes.meshOptimizationFlags", (int)value);
            }
        }

        public bool optimizeMeshPolygons
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_optimizeMeshPolygons");
                if (!Measured(nameof(optimizeMeshPolygons))) return default;
                return (ReadMeshOptimizationFlags() & (int)MeshOptimizationFlags.PolygonOrder) != 0;
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_optimizeMeshPolygons");
                if (!Measured(nameof(optimizeMeshPolygons))) return;
                int flags = ReadMeshOptimizationFlags();
                flags = value ? (flags | (int)MeshOptimizationFlags.PolygonOrder) : (flags & ~(int)MeshOptimizationFlags.PolygonOrder);
                SetI("meshes.meshOptimizationFlags", flags);
            }
        }

        public bool optimizeMeshVertices
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_optimizeMeshVertices");
                if (!Measured(nameof(optimizeMeshVertices))) return default;
                return (ReadMeshOptimizationFlags() & (int)MeshOptimizationFlags.VertexOrder) != 0;
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_optimizeMeshVertices");
                if (!Measured(nameof(optimizeMeshVertices))) return;
                int flags = ReadMeshOptimizationFlags();
                flags = value ? (flags | (int)MeshOptimizationFlags.VertexOrder) : (flags & ~(int)MeshOptimizationFlags.VertexOrder);
                SetI("meshes.meshOptimizationFlags", flags);
            }
        }

        [global::System.Obsolete("optimizeMesh is deprecated. Use optimizeMeshPolygons and/or optimizeMeshVertices instead.  Note that optimizeMesh false equates to optimizeMeshPolygons true and optimizeMeshVertices false while optimizeMesh true equates to both true")]
        public bool optimizeMesh
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_optimizeMesh");
                if (!Measured(nameof(optimizeMesh))) return default;
                return ReadMeshOptimizationFlags() != 0;
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_optimizeMesh");
                if (!Measured(nameof(optimizeMesh))) return;
                int flags = value
                    ? (int)MeshOptimizationFlags.Everything
                    : ((ReadMeshOptimizationFlags() | (int)MeshOptimizationFlags.PolygonOrder) & ~(int)MeshOptimizationFlags.VertexOrder);
                SetI("meshes.meshOptimizationFlags", flags);
            }
        }

        public ModelImporterSkinWeights skinWeights
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_skinWeights");
                if (!Measured(nameof(skinWeights))) return default;
                return (ModelImporterSkinWeights)I("meshes.skinWeightsMode", 0);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_skinWeights");
                if (!Measured(nameof(skinWeights))) return;
                SetI("meshes.skinWeightsMode", (int)value);
            }
        }

        public int maxBonesPerVertex
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_maxBonesPerVertex");
                if (!Measured(nameof(maxBonesPerVertex))) return default;
                return I("meshes.maxBonesPerVertex", 4);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_maxBonesPerVertex");
                if (!Measured(nameof(maxBonesPerVertex))) return;
                if (value < 1 || value > 255)
                    throw new ArgumentOutOfRangeException("maxBonesPerVertex", value, "Value must be in the range 1 - 255.");
                if (skinWeights != ModelImporterSkinWeights.Custom)
                    Debug.LogWarning("ModelImporter.maxBonesPerVertex is ignored unless ModelImporter.skinWeights is set to ModelImporterSkinWeights.Custom.");
                SetI("meshes.maxBonesPerVertex", value);
            }
        }

        public float minBoneWeight
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_minBoneWeight");
                if (!Measured(nameof(minBoneWeight))) return default;
                return Flt("meshes.minBoneWeight", 0.001f);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_minBoneWeight");
                if (!Measured(nameof(minBoneWeight))) return;
                if (!(value >= 0f && value <= 1f))
                    throw new ArgumentOutOfRangeException("minBoneWeight", value, "Value must be in the range 0 - 1.");
                if (skinWeights != ModelImporterSkinWeights.Custom)
                    Debug.LogWarning("ModelImporter.minBoneWeight is ignored unless ModelImporter.skinWeights is set to ModelImporterSkinWeights.Custom.");
                SetF("meshes.minBoneWeight", value);
            }
        }

        public bool optimizeBones
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_optimizeBones");
                if (!Measured(nameof(optimizeBones))) return default;
                return B("meshes.optimizeBones", true);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_optimizeBones");
                if (!Measured(nameof(optimizeBones))) return;
                SetB("meshes.optimizeBones", value);
            }
        }

        public bool importBlendShapeDeformPercent
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_importBlendShapeDeformPercent");
                if (!Measured(nameof(importBlendShapeDeformPercent))) return default;
                return B("importBlendShapeDeformPercent", true);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_importBlendShapeDeformPercent");
                if (!Measured(nameof(importBlendShapeDeformPercent))) return;
                SetB("importBlendShapeDeformPercent", value);
            }
        }

        public float secondaryUVAngleDistortion
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_secondaryUVAngleDistortion");
                if (!Measured(nameof(secondaryUVAngleDistortion))) return default;
                return Flt("meshes.secondaryUVAngleDistortion", 8f);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_secondaryUVAngleDistortion");
                if (!Measured(nameof(secondaryUVAngleDistortion))) return;
                SetF("meshes.secondaryUVAngleDistortion", value);
            }
        }

        public float secondaryUVAreaDistortion
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_secondaryUVAreaDistortion");
                if (!Measured(nameof(secondaryUVAreaDistortion))) return default;
                return Flt("meshes.secondaryUVAreaDistortion", 15.000001f);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_secondaryUVAreaDistortion");
                if (!Measured(nameof(secondaryUVAreaDistortion))) return;
                SetF("meshes.secondaryUVAreaDistortion", value);
            }
        }

        public float secondaryUVHardAngle
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_secondaryUVHardAngle");
                if (!Measured(nameof(secondaryUVHardAngle))) return default;
                return Flt("meshes.secondaryUVHardAngle", 88f);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_secondaryUVHardAngle");
                if (!Measured(nameof(secondaryUVHardAngle))) return;
                SetF("meshes.secondaryUVHardAngle", value);
            }
        }

        public ModelImporterSecondaryUVMarginMethod secondaryUVMarginMethod
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_secondaryUVMarginMethod");
                if (!Measured(nameof(secondaryUVMarginMethod))) return default;
                return (ModelImporterSecondaryUVMarginMethod)I("meshes.secondaryUVMarginMethod", 0);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_secondaryUVMarginMethod");
                if (!Measured(nameof(secondaryUVMarginMethod))) return;
                SetI("meshes.secondaryUVMarginMethod", (int)value);
            }
        }

        public float secondaryUVPackMargin
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_secondaryUVPackMargin");
                if (!Measured(nameof(secondaryUVPackMargin))) return default;
                return Flt("meshes.secondaryUVPackMargin", 4f);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_secondaryUVPackMargin");
                if (!Measured(nameof(secondaryUVPackMargin))) return;
                SetF("meshes.secondaryUVPackMargin", value);
            }
        }

        public float secondaryUVMinLightmapResolution
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_secondaryUVMinLightmapResolution");
                if (!Measured(nameof(secondaryUVMinLightmapResolution))) return default;
                return Flt("meshes.secondaryUVMinLightmapResolution", 40f);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_secondaryUVMinLightmapResolution");
                if (!Measured(nameof(secondaryUVMinLightmapResolution))) return;
                SetF("meshes.secondaryUVMinLightmapResolution", value);
            }
        }

        public float secondaryUVMinObjectScale
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_secondaryUVMinObjectScale");
                if (!Measured(nameof(secondaryUVMinObjectScale))) return default;
                return Flt("meshes.secondaryUVMinObjectScale", 1f);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_secondaryUVMinObjectScale");
                if (!Measured(nameof(secondaryUVMinObjectScale))) return;
                SetF("meshes.secondaryUVMinObjectScale", value);
            }
        }

        public ModelImporterAnimationType animationType
        {
            get { CheckImporterState("get_animationType"); return (ModelImporterAnimationType)I("animationType", 2); }
            set
            {
                CheckImporterState("set_animationType");
                var prevSetup = ReadAvatarSetup();
                MetaSettings.SetInt(m_Settings, "animationType", (int)value);
                if (Compat.ModelAudioImportersMeasured)
                {
                    if (value == ModelImporterAnimationType.None || value == ModelImporterAnimationType.Legacy)
                    {
                        MetaSettings.SetInt(m_Settings, "avatarSetup", (int)ModelImporterAvatarSetup.NoAvatar);
                        m_AvatarSetupExplicit = true;
                    }
                    else if (value == ModelImporterAnimationType.Human && prevSetup == ModelImporterAvatarSetup.NoAvatar)
                    {
                        MetaSettings.SetInt(m_Settings, "avatarSetup", (int)ModelImporterAvatarSetup.CreateFromThisModel);
                        m_AvatarSetupExplicit = true;
                    }
                }
                Changed();
            }
        }

        const int LastCopyAvatarImporterVersion = 26;

        bool HasStoredSourceAvatar()
        {
            if (m_HasLiveSourceAvatar) return m_LiveSourceAvatar != null;
            var node = MetaSettings.Find(m_Settings, "lastHumanDescriptionAvatarSource")
                ?? MetaSettings.Find(m_Settings, "sourceAvatar");
            return node != null && !node.AsRef().IsNull;
        }

        /// <summary>Matches crates/unbound-assets/src/model.rs and Unity 6000.0.71f1: when reading
        /// from a .meta before in-memory mutations, legacy metas (<c>serializedVersion &lt;= 26</c>)
        /// with an explicit <c>copyAvatar</c> upgrade into <c>CreateFromThisModel</c> /
        /// <c>CopyFromOther</c>, Humanoid promotes <c>NoAvatar</c> based on source avatar presence,
        /// and None/Legacy force <c>NoAvatar</c>.</summary>
        ModelImporterAvatarSetup ReadAvatarSetup()
        {
            int setup = I("avatarSetup", (int)ModelImporterAvatarSetup.NoAvatar);
            if (m_AvatarSetupExplicit)
                return (ModelImporterAvatarSetup)setup;
            int animType = I("animationType", 2);
            if (MetaSettings.Find(m_Settings, "serializedVersion") is { } verNode
                && verNode.AsInt(int.MaxValue) <= LastCopyAvatarImporterVersion
                && MetaSettings.Find(m_Settings, "copyAvatar") is { } copyNode)
            {
                setup = copyNode.AsInt() != 0
                    ? (int)ModelImporterAvatarSetup.CopyFromOther
                    : (int)ModelImporterAvatarSetup.CreateFromThisModel;
            }
            if (animType == (int)ModelImporterAnimationType.Human)
            {
                if (setup == (int)ModelImporterAvatarSetup.NoAvatar)
                    setup = HasStoredSourceAvatar()
                        ? (int)ModelImporterAvatarSetup.CopyFromOther
                        : (int)ModelImporterAvatarSetup.CreateFromThisModel;
            }
            else if (animType != (int)ModelImporterAnimationType.Generic)
            {
                setup = (int)ModelImporterAvatarSetup.NoAvatar;
            }
            return (ModelImporterAvatarSetup)setup;
        }

        public ModelImporterGenerateAnimations generateAnimations
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_generateAnimations");
                if (!Measured(nameof(generateAnimations))) return default;
                return (ModelImporterGenerateAnimations)I("animations.legacyGenerateAnimations", 4);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_generateAnimations");
                if (!Measured(nameof(generateAnimations))) return;
                SetI("animations.legacyGenerateAnimations", (int)value);
            }
        }

        public bool bakeIK
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_bakeIK");
                if (!Measured(nameof(bakeIK))) return default;
                return B("animations.bakeSimulation");
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_bakeIK");
                if (!Measured(nameof(bakeIK))) return;
                SetB("animations.bakeSimulation", value);
            }
        }

        public bool resampleCurves
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_resampleCurves");
                if (!Measured(nameof(resampleCurves))) return default;
                return B("animations.resampleCurves", true);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_resampleCurves");
                if (!Measured(nameof(resampleCurves))) return;
                SetB("animations.resampleCurves", value);
            }
        }

        [global::System.Obsolete("use resampleCurves instead.")]
        public bool resampleRotations
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_resampleRotations");
                if (!Measured(nameof(resampleRotations))) return default;
                return B("animations.resampleCurves", true);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_resampleRotations");
                if (!Measured(nameof(resampleRotations))) return;
                SetB("animations.resampleCurves", value);
            }
        }

        public bool removeConstantScaleCurves
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_removeConstantScaleCurves");
                if (!Measured(nameof(removeConstantScaleCurves))) return default;
                return B("animations.removeConstantScaleCurves");
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_removeConstantScaleCurves");
                if (!Measured(nameof(removeConstantScaleCurves))) return;
                SetB("animations.removeConstantScaleCurves", value);
            }
        }

        public bool optimizeGameObjects
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_optimizeGameObjects");
                if (!Measured(nameof(optimizeGameObjects))) return default;
                return B("animations.optimizeGameObjects");
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_optimizeGameObjects");
                if (!Measured(nameof(optimizeGameObjects))) return;
                SetB("animations.optimizeGameObjects", value);
            }
        }

        public string[] extraExposedTransformPaths
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_extraExposedTransformPaths");
                if (!Measured(nameof(extraExposedTransformPaths))) return Array.Empty<string>();
                return MetaSettings.StringArray(m_Settings, "animations.extraExposedTransformPaths");
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_extraExposedTransformPaths");
                if (!Measured(nameof(extraExposedTransformPaths))) return;
                MetaSettings.SetStringArray(m_Settings, "animations.extraExposedTransformPaths", value);
                Changed();
            }
        }

        public string[] extraUserProperties
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_extraUserProperties");
                if (!Measured(nameof(extraUserProperties))) return Array.Empty<string>();
                return MetaSettings.StringArray(m_Settings, "animations.extraUserProperties");
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_extraUserProperties");
                if (!Measured(nameof(extraUserProperties))) return;
                MetaSettings.SetStringArray(m_Settings, "animations.extraUserProperties", value);
                Changed();
            }
        }

        public ModelImporterAnimationCompression animationCompression
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_animationCompression");
                if (!Measured(nameof(animationCompression))) return default;
                return (ModelImporterAnimationCompression)I("animations.animationCompression", 1);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_animationCompression");
                if (!Measured(nameof(animationCompression))) return;
                SetI("animations.animationCompression", (int)value);
            }
        }

        public bool importAnimatedCustomProperties
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_importAnimatedCustomProperties");
                if (!Measured(nameof(importAnimatedCustomProperties))) return default;
                return B("animations.importAnimatedCustomProperties");
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_importAnimatedCustomProperties");
                if (!Measured(nameof(importAnimatedCustomProperties))) return;
                SetB("animations.importAnimatedCustomProperties", value);
            }
        }

        public bool importConstraints
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_importConstraints");
                if (!Measured(nameof(importConstraints))) return default;
                return B("animations.importConstraints");
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_importConstraints");
                if (!Measured(nameof(importConstraints))) return;
                SetB("animations.importConstraints", value);
            }
        }

        public float animationRotationError
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_animationRotationError");
                if (!Measured(nameof(animationRotationError))) return default;
                return Flt("animations.animationRotationError", 0.5f);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_animationRotationError");
                if (!Measured(nameof(animationRotationError))) return;
                SetF("animations.animationRotationError", value);
            }
        }

        public float animationPositionError
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_animationPositionError");
                if (!Measured(nameof(animationPositionError))) return default;
                return Flt("animations.animationPositionError", 0.5f);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_animationPositionError");
                if (!Measured(nameof(animationPositionError))) return;
                SetF("animations.animationPositionError", value);
            }
        }

        public float animationScaleError
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_animationScaleError");
                if (!Measured(nameof(animationScaleError))) return default;
                return Flt("animations.animationScaleError", 0.5f);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_animationScaleError");
                if (!Measured(nameof(animationScaleError))) return;
                SetF("animations.animationScaleError", value);
            }
        }

        public WrapMode animationWrapMode
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_animationWrapMode");
                if (!Measured(nameof(animationWrapMode))) return default;
                return (WrapMode)I("animations.animationWrapMode", 0);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_animationWrapMode");
                if (!Measured(nameof(animationWrapMode))) return;
                SetI("animations.animationWrapMode", (int)value);
            }
        }

        public ModelImporterHumanoidOversampling humanoidOversampling
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_humanoidOversampling");
                if (!Measured(nameof(humanoidOversampling))) return default;
                return (ModelImporterHumanoidOversampling)I("humanoidOversampling", 1);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_humanoidOversampling");
                if (!Measured(nameof(humanoidOversampling))) return;
                SetI("humanoidOversampling", (int)value);
            }
        }

        public string motionNodeName
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_motionNodeName");
                if (!Measured(nameof(motionNodeName))) return default;
                return MetaSettings.String(m_Settings, "animations.motionNodeName", "");
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_motionNodeName");
                if (!Measured(nameof(motionNodeName))) return;
                MetaSettings.Set(m_Settings, "animations.motionNodeName", value ?? "");
                Changed();
            }
        }

        public ModelImporterAvatarSetup avatarSetup
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_avatarSetup");
                if (!Measured(nameof(avatarSetup))) return default;
                return ReadAvatarSetup();
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_avatarSetup");
                if (!Measured(nameof(avatarSetup))) return;
                var animType = (ModelImporterAnimationType)I("animationType", 2);
                var effective = animType == ModelImporterAnimationType.None || animType == ModelImporterAnimationType.Legacy
                    ? ModelImporterAvatarSetup.NoAvatar
                    : value;
                m_AvatarSetupExplicit = true;
                SetI("avatarSetup", (int)effective);
            }
        }

        public Avatar sourceAvatar
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_sourceAvatar");
                if (!Measured(nameof(sourceAvatar))) return default;
                if (m_HasLiveSourceAvatar)
                    return m_LiveSourceAvatar != null ? m_LiveSourceAvatar : null;
                if (!m_AvatarSetupExplicit && ReadAvatarSetup() != ModelImporterAvatarSetup.CopyFromOther)
                    return null;
                var node = MetaSettings.Find(m_Settings, "lastHumanDescriptionAvatarSource")
                    ?? MetaSettings.Find(m_Settings, "sourceAvatar");
                if (node == null) return null;
                return ImporterMetaRefs.ResolveStored(node.AsRef(), typeof(Avatar)) as Avatar;
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_sourceAvatar");
                if (!Measured(nameof(sourceAvatar))) return;
                m_LiveSourceAvatar = value;
                m_HasLiveSourceAvatar = true;
                var formatted = ImporterMetaRefs.FormatObjectRef(value, default, hasLive: true);
                MetaSettings.SetNode(m_Settings, "lastHumanDescriptionAvatarSource", formatted.ToNode());
                if (value != null)
                {
                    if (value.isHuman
                        || (value.humanDescription.human != null && value.humanDescription.human.Length > 0)
                        || (value.humanDescription.skeleton != null && value.humanDescription.skeleton.Length > 0))
                    {
                        Stubs.Ignored("UnityEditor.ModelImporter.sourceAvatar.HumanDescription",
                            $"ModelImporter.sourceAvatar: copying HumanDescription from '{value.name}' into '{assetPath}' is not implemented.");
                    }
                    MetaSettings.SetInt(m_Settings, "avatarSetup", (int)ModelImporterAvatarSetup.CopyFromOther);
                    m_AvatarSetupExplicit = true;
                }
                else if (ReadAvatarSetup() == ModelImporterAvatarSetup.CopyFromOther)
                {
                    MetaSettings.SetInt(m_Settings, "avatarSetup", (int)ModelImporterAvatarSetup.CreateFromThisModel);
                    m_AvatarSetupExplicit = true;
                }
                Changed();
            }
        }

        public bool autoGenerateAvatarMappingIfUnspecified
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_autoGenerateAvatarMappingIfUnspecified");
                if (!Measured(nameof(autoGenerateAvatarMappingIfUnspecified))) return default;
                return B("autoGenerateAvatarMappingIfUnspecified", true);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_autoGenerateAvatarMappingIfUnspecified");
                if (!Measured(nameof(autoGenerateAvatarMappingIfUnspecified))) return;
                m_AutoMapResetOnReimport = false;
                m_AutoMapDiskValue = null;
                SetB("autoGenerateAvatarMappingIfUnspecified", value);
            }
        }

        public string[] referencedClips
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_referencedClips");
                if (!Measured(nameof(referencedClips))) return Array.Empty<string>();
                return MetaSettings.StringArray(m_Settings, "referencedClips");
            }
        }

        public bool importBlendShapes
        {
            get { CheckImporterState("get_importBlendShapes"); return MetaSettings.Bool(m_Settings, "meshes.importBlendShapes", true); }
            set { CheckImporterState("set_importBlendShapes"); SetB("meshes.importBlendShapes", value); }
        }

        public ModelImporterMeshCompression meshCompression
        {
            get { CheckImporterState("get_meshCompression"); return (ModelImporterMeshCompression)I("meshes.meshCompression"); }
            set { CheckImporterState("set_meshCompression"); SetI("meshes.meshCompression", (int)value); }
        }

        public ModelImporterNormals importNormals
        {
            get { CheckImporterState("get_importNormals"); return (ModelImporterNormals)I("tangentSpace.normalImportMode"); }
            set { CheckImporterState("set_importNormals"); SetI("tangentSpace.normalImportMode", (int)value); }
        }

        [global::System.Obsolete("normalImportMode is deprecated. Use importNormals instead")]
        public ModelImporterTangentSpaceMode normalImportMode
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_normalImportMode");
                if (!Measured(nameof(normalImportMode))) return default;
                return (ModelImporterTangentSpaceMode)I("tangentSpace.normalImportMode");
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_normalImportMode");
                if (!Measured(nameof(normalImportMode))) return;
                SetI("tangentSpace.normalImportMode", (int)value);
            }
        }

        public ModelImporterTangents importTangents
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_importTangents");
                if (!Measured(nameof(importTangents))) return default;
                return (ModelImporterTangents)I("tangentSpace.tangentImportMode", 3);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_importTangents");
                if (!Measured(nameof(importTangents))) return;
                SetI("tangentSpace.tangentImportMode", (int)value);
            }
        }

        [global::System.Obsolete("tangentImportMode is deprecated. Use importTangents instead")]
        public ModelImporterTangentSpaceMode tangentImportMode
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_tangentImportMode");
                if (!Measured(nameof(tangentImportMode))) return default;
                return (ModelImporterTangentSpaceMode)I("tangentSpace.tangentImportMode", 3);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_tangentImportMode");
                if (!Measured(nameof(tangentImportMode))) return;
                SetI("tangentSpace.tangentImportMode", (int)value);
            }
        }

        [global::System.Obsolete("Please use tangentImportMode instead")]
        public bool splitTangentsAcrossSeams
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_splitTangentsAcrossSeams");
                if (!Measured(nameof(splitTangentsAcrossSeams))) return default;
                return (ModelImporterTangents)I("tangentSpace.tangentImportMode", 3) == ModelImporterTangents.CalculateLegacyWithSplitTangents;
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_splitTangentsAcrossSeams");
                if (!Measured(nameof(splitTangentsAcrossSeams))) return;
                var cur = (ModelImporterTangents)I("tangentSpace.tangentImportMode", 3);
                if (cur == ModelImporterTangents.CalculateLegacy && value)
                    SetI("tangentSpace.tangentImportMode", (int)ModelImporterTangents.CalculateLegacyWithSplitTangents);
                else if (cur == ModelImporterTangents.CalculateLegacyWithSplitTangents && !value)
                    SetI("tangentSpace.tangentImportMode", (int)ModelImporterTangents.CalculateLegacy);
            }
        }

        public float normalSmoothingAngle
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_normalSmoothingAngle");
                if (!Measured(nameof(normalSmoothingAngle))) return default;
                return Flt("tangentSpace.normalSmoothAngle", 60f);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_normalSmoothingAngle");
                if (!Measured(nameof(normalSmoothingAngle))) return;
                SetF("tangentSpace.normalSmoothAngle", value);
            }
        }

        public ModelImporterNormalCalculationMode normalCalculationMode
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_normalCalculationMode");
                if (!Measured(nameof(normalCalculationMode))) return default;
                return (ModelImporterNormalCalculationMode)I("tangentSpace.normalCalculationMode", 4);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_normalCalculationMode");
                if (!Measured(nameof(normalCalculationMode))) return;
                SetI("tangentSpace.normalCalculationMode", (int)value);
            }
        }

        public ModelImporterNormalSmoothingSource normalSmoothingSource
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_normalSmoothingSource");
                if (!Measured(nameof(normalSmoothingSource))) return default;
                return (ModelImporterNormalSmoothingSource)I("tangentSpace.normalSmoothingSource", 0);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_normalSmoothingSource");
                if (!Measured(nameof(normalSmoothingSource))) return;
                SetI("tangentSpace.normalSmoothingSource", (int)value);
            }
        }

        public ModelImporterNormals importBlendShapeNormals
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_importBlendShapeNormals");
                if (!Measured(nameof(importBlendShapeNormals))) return default;
                return (ModelImporterNormals)I("tangentSpace.blendShapeNormalImportMode", 1);
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_importBlendShapeNormals");
                if (!Measured(nameof(importBlendShapeNormals))) return;
                SetI("tangentSpace.blendShapeNormalImportMode", (int)value);
            }
        }

        internal bool legacyComputeAllNormalsFromSmoothingGroupsWhenMeshHasBlendShapes
        {
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            get
            {
                CheckImporterState("get_legacyComputeAllNormalsFromSmoothingGroupsWhenMeshHasBlendShapes");
                if (!Measured(nameof(legacyComputeAllNormalsFromSmoothingGroupsWhenMeshHasBlendShapes))) return default;
                return B("tangentSpace.legacyComputeAllNormalsFromSmoothingGroupsWhenMeshHasBlendShapes");
            }
            [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
            set
            {
                CheckImporterState("set_legacyComputeAllNormalsFromSmoothingGroupsWhenMeshHasBlendShapes");
                if (!Measured(nameof(legacyComputeAllNormalsFromSmoothingGroupsWhenMeshHasBlendShapes))) return;
                SetB("tangentSpace.legacyComputeAllNormalsFromSmoothingGroupsWhenMeshHasBlendShapes", value);
            }
        }

        public bool importCameras
        {
            get { CheckImporterState("get_importCameras"); return MetaSettings.Bool(m_Settings, "meshes.importCameras", true); }
            set { CheckImporterState("set_importCameras"); SetB("meshes.importCameras", value); }
        }

        public bool importLights
        {
            get { CheckImporterState("get_importLights"); return MetaSettings.Bool(m_Settings, "meshes.importLights", true); }
            set { CheckImporterState("set_importLights"); SetB("meshes.importLights", value); }
        }

        public bool generateSecondaryUV
        {
            get { CheckImporterState("get_generateSecondaryUV"); return B("meshes.generateSecondaryUV"); }
            set { CheckImporterState("set_generateSecondaryUV"); SetB("meshes.generateSecondaryUV", value); }
        }

        [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
        public bool ExtractTextures(string folderPath)
        {
            CheckImporterState(nameof(ExtractTextures));
            if (!Measured(nameof(ExtractTextures))) return default;
            if (string.IsNullOrEmpty(folderPath))
                throw new ArgumentException("The path cannot be empty", folderPath);
            if (HasEmbeddedFbxTextures())
            {
                Stubs.Ignored("UnityEditor.ModelImporter.ExtractTextures.Embedded",
                    $"ModelImporter.ExtractTextures: embedded texture extraction for '{assetPath}' into '{folderPath}' is not implemented.");
                return false;
            }
            return true;
        }

        static readonly byte[] s_FbxBinaryMagic = Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0");

        bool HasEmbeddedFbxTextures()
        {
            if (!AssetExtension.Equals(".fbx", StringComparison.OrdinalIgnoreCase)) return false;
            var file = string.IsNullOrEmpty(assetPath) ? null : AssetDatabase.FileOf(assetPath);
            if (string.IsNullOrEmpty(file) || !System.IO.File.Exists(file)) return false;
            try
            {
                var bytes = System.IO.File.ReadAllBytes(file);
                if (IsBinaryFbx(bytes))
                    return BinaryFbxHasVideoContent(bytes);
                return AsciiFbxHasVideoContent(Encoding.UTF8.GetString(bytes));
            }
            catch (Exception)
            {
                return false;
            }
        }

        static bool IsBinaryFbx(byte[] data)
        {
            if (data == null || data.Length < 27) return false;
            for (int i = 0; i < s_FbxBinaryMagic.Length; i++)
                if (data[i] != s_FbxBinaryMagic[i]) return false;
            return true;
        }

        static bool BinaryFbxHasVideoContent(byte[] data)
        {
            uint version = BitConverter.ToUInt32(data, 23);
            bool wide = version >= 7500;
            return BinaryFbxScanRange(data, 27UL, (ulong)data.Length, wide, depth: 0);
        }

        static bool BinaryFbxScanRange(byte[] data, ulong pos, ulong end, bool wide, int depth)
        {
            ulong hdr = wide ? 25UL : 13UL;
            while (pos <= end && end - pos >= hdr)
            {
                ulong endOffset, numProps, propListLen;
                int nameLen;
                if (wide)
                {
                    endOffset = BitConverter.ToUInt64(data, (int)pos);
                    numProps = BitConverter.ToUInt64(data, (int)pos + 8);
                    propListLen = BitConverter.ToUInt64(data, (int)pos + 16);
                    nameLen = data[(int)pos + 24];
                }
                else
                {
                    endOffset = BitConverter.ToUInt32(data, (int)pos);
                    numProps = BitConverter.ToUInt32(data, (int)pos + 4);
                    propListLen = BitConverter.ToUInt32(data, (int)pos + 8);
                    nameLen = data[(int)pos + 12];
                }
                if ((endOffset | numProps | propListLen | (ulong)nameLen) == 0)
                    break; // null sentinel record
                ulong nameStart = pos + hdr;
                if (endOffset < nameStart || endOffset > end)
                    break;
                if (endOffset - nameStart < (ulong)nameLen)
                    break;
                ulong propsStart = nameStart + (ulong)nameLen;
                if (propListLen > endOffset - propsStart)
                    break;
                ulong childrenStart = propsStart + propListLen;

                if (depth == 2)
                {
                    if (nameLen == 7 && numProps > 0 && MatchAscii(data, (int)nameStart, "Content")
                        && BinaryPropListHasNonEmptyPayload(data, (int)propsStart, (int)propListLen))
                        return true;
                }
                else if (depth == 0)
                {
                    if (nameLen == 7 && MatchAscii(data, (int)nameStart, "Objects") && childrenStart < endOffset)
                    {
                        if (BinaryFbxScanRange(data, childrenStart, endOffset, wide, depth: 1))
                            return true;
                    }
                }
                else if (depth == 1)
                {
                    if (nameLen == 5 && MatchAscii(data, (int)nameStart, "Video") && childrenStart < endOffset)
                    {
                        if (BinaryFbxScanRange(data, childrenStart, endOffset, wide, depth: 2))
                            return true;
                    }
                }
                pos = endOffset;
            }
            return false;
        }

        static bool BinaryPropListHasNonEmptyPayload(byte[] data, int start, int len)
        {
            int pos = start;
            int end = start + len;
            while (pos < end)
            {
                byte tag = data[pos++];
                switch ((char)tag)
                {
                    case 'R':
                    case 'S':
                        if (end - pos < 4) return false;
                        uint byteLen = BitConverter.ToUInt32(data, pos);
                        pos += 4;
                        if (byteLen > (uint)(end - pos)) return false;
                        if (byteLen > 0) return true;
                        break;
                    case 'f':
                    case 'd':
                    case 'l':
                    case 'i':
                    case 'b':
                        if (end - pos < 12) return false;
                        uint arrLen = BitConverter.ToUInt32(data, pos);
                        uint compLen = BitConverter.ToUInt32(data, pos + 8);
                        pos += 12;
                        if (compLen > (uint)(end - pos)) return false;
                        if (arrLen > 0) return true;
                        pos += (int)compLen;
                        break;
                    case 'C': pos += 1; break;
                    case 'Y': pos += 2; break;
                    case 'I':
                    case 'F': pos += 4; break;
                    case 'D':
                    case 'L': pos += 8; break;
                    default:
                        return false;
                }
            }
            return false;
        }

        static bool MatchAscii(byte[] data, int offset, string token)
        {
            if (offset < 0 || offset + token.Length > data.Length) return false;
            for (int i = 0; i < token.Length; i++)
                if (data[offset + i] != (byte)token[i]) return false;
            return true;
        }

        static bool AsciiFbxHasVideoContent(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            bool pendingVideo = false;
            bool pendingContent = false;
            int videoDepth = -1;
            int depth = 0;
            using var reader = new System.IO.StringReader(text);
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith(";", StringComparison.Ordinal)) continue;
                if (pendingVideo && !trimmed.StartsWith("{", StringComparison.Ordinal))
                    pendingVideo = false;
                if (videoDepth >= 0 && pendingContent)
                {
                    if (trimmed[0] == '"' || trimmed[0] == ',')
                    {
                        var cont = trimmed.TrimStart(',').Trim();
                        if (cont.Length > 0 && cont != "\"\"")
                            return true;
                    }
                    else
                    {
                        pendingContent = false;
                    }
                }
                if (videoDepth < 0 && trimmed.StartsWith("Video:", StringComparison.Ordinal))
                    pendingVideo = true;
                if (videoDepth >= 0 && trimmed.StartsWith("Content:", StringComparison.Ordinal))
                {
                    var payload = trimmed.Substring("Content:".Length).Trim().TrimStart(',').Trim();
                    if (payload.Length > 0 && payload != "\"\"")
                        return true;
                    pendingContent = true;
                }
                bool inQuotes = false;
                for (int i = 0; i < trimmed.Length; i++)
                {
                    char c = trimmed[i];
                    if (c == '"') inQuotes = !inQuotes;
                    else if (!inQuotes)
                    {
                        if (c == '{')
                        {
                            if (pendingVideo)
                            {
                                videoDepth = depth;
                                pendingVideo = false;
                            }
                            depth++;
                        }
                        else if (c == '}')
                        {
                            depth--;
                            if (videoDepth >= 0 && depth <= videoDepth)
                            {
                                videoDepth = -1;
                                pendingContent = false;
                            }
                        }
                    }
                }
            }
            return false;
        }
    }

    /// <summary>The audio importer's settings, read from and written to its .meta section (the
    /// default sample settings are its <c>defaultSettings</c>).</summary>
    public sealed partial class AudioImporter : AssetImporter
    {
        bool B(string path) => MetaSettings.Bool(m_Settings, path);
        void SetB(string path, bool value) { MetaSettings.SetBool(m_Settings, path, value); Changed(); }

        static bool Measured(string member)
        {
            if (Compat.ModelAudioImportersMeasured) return true;
            Stubs.NotImplemented("UnityEditor.AudioImporter." + member);
            return false;
        }

        public bool forceToMono
        {
            get { CheckImporterState("get_forceToMono"); return B("forceToMono"); }
            set { CheckImporterState("set_forceToMono"); SetB("forceToMono", value); }
        }

        internal bool NormalizeSetting
        {
            get { CheckImporterState("get_normalize"); return MetaSettings.Bool(m_Settings, "normalize", true); }
            set { CheckImporterState("set_normalize"); SetB("normalize", value); }
        }

        public bool loadInBackground
        {
            get { CheckImporterState("get_loadInBackground"); return B("loadInBackground"); }
            set { CheckImporterState("set_loadInBackground"); SetB("loadInBackground", value); }
        }

        public bool ambisonic
        {
            get { CheckImporterState("get_ambisonic"); return B("ambisonic"); }
            set { CheckImporterState("set_ambisonic"); SetB("ambisonic", value); }
        }

        public AudioImporterSampleSettings defaultSampleSettings
        {
            get
            {
                CheckImporterState("get_defaultSampleSettings");
                return ReadSampleSettings(MetaSettings.Find(m_Settings, "defaultSettings"));
            }
            set
            {
                CheckImporterState("set_defaultSampleSettings");
                WriteSampleSettingsToPath("defaultSettings", value);
                Changed();
            }
        }

        static AudioImporterSampleSettings ReadSampleSettings(YNode node) => new AudioImporterSampleSettings
        {
            loadType = (AudioClipLoadType)(node?.Get("loadType")?.AsInt(0) ?? 0),
            sampleRateSetting = (AudioSampleRateSetting)(node?.Get("sampleRateSetting")?.AsInt(0) ?? 0),
            sampleRateOverride = (uint)(node?.Get("sampleRateOverride")?.AsInt(44100) ?? 44100),
            compressionFormat = (AudioCompressionFormat)(node?.Get("compressionFormat")?.AsInt(1) ?? 1),
            quality = node?.Get("quality") is { } q ? (float)q.AsDouble(1.0) : 1f,
            conversionMode = node?.Get("conversionMode")?.AsInt(0) ?? 0,
            preloadAudioData = node?.Get("preloadAudioData") is { } p && p.AsLong(0) != 0,
        };

        void WriteSampleSettingsToPath(string prefix, AudioImporterSampleSettings value)
        {
            MetaSettings.SetInt(m_Settings, prefix + ".loadType", (int)value.loadType);
            MetaSettings.SetInt(m_Settings, prefix + ".sampleRateSetting", (int)value.sampleRateSetting);
            MetaSettings.SetInt(m_Settings, prefix + ".sampleRateOverride", value.sampleRateOverride);
            MetaSettings.SetInt(m_Settings, prefix + ".compressionFormat", (int)value.compressionFormat);
            MetaSettings.SetFloat(m_Settings, prefix + ".quality", value.quality);
            MetaSettings.SetInt(m_Settings, prefix + ".conversionMode", value.conversionMode);
            MetaSettings.SetBool(m_Settings, prefix + ".preloadAudioData", value.preloadAudioData);
        }

        static YNode MakeOverrideNode(AudioImporterSampleSettings value) => new YNode
        {
            Kind = YKind.Map,
            Keys = new[]
            {
                "serializedVersion",
                "loadType",
                "sampleRateSetting",
                "sampleRateOverride",
                "compressionFormat",
                "quality",
                "conversionMode",
                "preloadAudioData",
            },
            Values = new[]
            {
                YNode.MakeScalar("2"),
                YNode.MakeScalar(((int)value.loadType).ToString(CultureInfo.InvariantCulture)),
                YNode.MakeScalar(((int)value.sampleRateSetting).ToString(CultureInfo.InvariantCulture)),
                YNode.MakeScalar(value.sampleRateOverride.ToString(CultureInfo.InvariantCulture)),
                YNode.MakeScalar(((int)value.compressionFormat).ToString(CultureInfo.InvariantCulture)),
                YNode.MakeScalar(value.quality.ToString("R", CultureInfo.InvariantCulture)),
                YNode.MakeScalar(value.conversionMode.ToString(CultureInfo.InvariantCulture)),
                YNode.MakeScalar(value.preloadAudioData ? "1" : "0"),
            },
        };

        static bool TryResolvePlatform(string platform, out string canonical, out BuildTargetGroup group)
        {
            group = BuildPipeline.GetBuildTargetGroupByName(platform);
            if (group == BuildTargetGroup.Unknown)
            {
                canonical = null;
                return false;
            }
            canonical = BuildPipeline.GetBuildTargetGroupName(group);
            return !string.IsNullOrEmpty(canonical);
        }

        static bool TryResolveGroup(BuildTargetGroup group, out string canonical)
        {
            if (group == BuildTargetGroup.Unknown)
            {
                canonical = null;
                return false;
            }
            canonical = BuildPipeline.GetBuildTargetGroupName(group);
            return !string.IsNullOrEmpty(canonical);
        }

        static bool ValidatePlatform(string platform, string methodName, out string canonical, out BuildTargetGroup group)
        {
            if (TryResolvePlatform(platform, out canonical, out group))
                return true;
            Debug.LogErrorFormat("Unknown platform passed to {0} ({1})", methodName, group);
            return false;
        }

        static bool ValidateGroup(BuildTargetGroup group, string methodName, out string canonical)
        {
            if (TryResolveGroup(group, out canonical))
                return true;
            Debug.LogErrorFormat("Unknown platform passed to {0} ({1})", methodName, group);
            return false;
        }

        /// <summary>Matches the Unity 6000.0.71f1 capability matrix measured in
        /// tests/projects/modelaudioimporters (audio/overrides/capabilityMatrix).</summary>
        static bool IsSupportedSampleSettings(BuildTargetGroup group, AudioImporterSampleSettings settings)
        {
            switch (group)
            {
                case BuildTargetGroup.Standalone:
                case BuildTargetGroup.WSA:
                case BuildTargetGroup.Switch:
                case BuildTargetGroup.tvOS:
                case BuildTargetGroup.VisionOS:
                    return settings.compressionFormat == AudioCompressionFormat.PCM
                        || settings.compressionFormat == AudioCompressionFormat.Vorbis
                        || settings.compressionFormat == AudioCompressionFormat.ADPCM;
                case BuildTargetGroup.Android:
                case BuildTargetGroup.iOS:
                    return settings.compressionFormat == AudioCompressionFormat.PCM
                        || settings.compressionFormat == AudioCompressionFormat.Vorbis
                        || settings.compressionFormat == AudioCompressionFormat.ADPCM
                        || settings.compressionFormat == AudioCompressionFormat.MP3;
                case BuildTargetGroup.WebGL:
                    return settings.sampleRateSetting == AudioSampleRateSetting.OverrideSampleRate
                        && settings.sampleRateOverride == 44100
                        && (settings.compressionFormat == AudioCompressionFormat.PCM
                            || settings.compressionFormat == AudioCompressionFormat.Vorbis
                            || settings.compressionFormat == AudioCompressionFormat.MP3
                            || settings.compressionFormat == AudioCompressionFormat.AAC);
                case BuildTargetGroup.PS4:
                case BuildTargetGroup.PS5:
                    return settings.compressionFormat == AudioCompressionFormat.PCM
                        || settings.compressionFormat == AudioCompressionFormat.Vorbis
                        || settings.compressionFormat == AudioCompressionFormat.ADPCM
                        || settings.compressionFormat == AudioCompressionFormat.MP3
                        || settings.compressionFormat == AudioCompressionFormat.ATRAC9;
                case BuildTargetGroup.XboxOne:
                    return settings.compressionFormat == AudioCompressionFormat.PCM
                        || settings.compressionFormat == AudioCompressionFormat.Vorbis
                        || settings.compressionFormat == AudioCompressionFormat.ADPCM
                        || settings.compressionFormat == AudioCompressionFormat.MP3
                        || settings.compressionFormat == AudioCompressionFormat.XMA;
                default:
                    if (settings.compressionFormat == AudioCompressionFormat.PCM
                        || settings.compressionFormat == AudioCompressionFormat.Vorbis
                        || settings.compressionFormat == AudioCompressionFormat.ADPCM)
                        return true;
                    Stubs.Ignored($"UnityEditor.AudioImporter.SetOverrideSampleSettings.UnmeasuredPlatform.{group}",
                        $"AudioImporter.SetOverrideSampleSettings: format {settings.compressionFormat} validation for platform {group} is not measured.");
                    return false;
            }
        }

        static AudioImporterSampleSettings AdjustDefaultForPlatform(BuildTargetGroup group, AudioImporterSampleSettings defaults)
        {
            // Measured across all 11 platforms in Unity 6000.0.71f1 (tests/projects/modelaudioimporters
            // audio/overrides/defaultAdjustments, audio/overrides/translatedDefaults).
            switch (group)
            {
                case BuildTargetGroup.WebGL:
                    defaults.sampleRateSetting = AudioSampleRateSetting.OverrideSampleRate;
                    defaults.sampleRateOverride = 44100;
                    defaults.compressionFormat = AudioCompressionFormat.AAC;
                    return defaults;
                case BuildTargetGroup.XboxOne:
                    if (defaults.compressionFormat == AudioCompressionFormat.XMA)
                    {
                        defaults.sampleRateSetting = AudioSampleRateSetting.OverrideSampleRate;
                        defaults.sampleRateOverride = 48000;
                    }
                    return defaults;
                case BuildTargetGroup.Standalone:
                case BuildTargetGroup.Android:
                case BuildTargetGroup.iOS:
                case BuildTargetGroup.WSA:
                case BuildTargetGroup.Switch:
                case BuildTargetGroup.PS4:
                case BuildTargetGroup.PS5:
                case BuildTargetGroup.tvOS:
                case BuildTargetGroup.VisionOS:
                case BuildTargetGroup.Unknown:
                    return defaults;
                default:
                    // Unmeasured platforms assume PCM/Vorbis/ADPCM passthrough (matching
                    // IsSupportedSampleSettings; 10 of 11 measured platforms leave them unchanged)
                    // and log loudly for non-base codecs.
                    if (defaults.compressionFormat != AudioCompressionFormat.PCM
                        && defaults.compressionFormat != AudioCompressionFormat.Vorbis
                        && defaults.compressionFormat != AudioCompressionFormat.ADPCM)
                    {
                        Stubs.Ignored($"UnityEditor.AudioImporter.GetOverrideSampleSettings.UnmeasuredPlatform.{group}",
                            $"AudioImporter.GetOverrideSampleSettings: default sample translation for platform {group} and format {defaults.compressionFormat} is not measured.");
                    }
                    return defaults;
            }
        }

        YNode FindPlatformOverride(string canonical, BuildTargetGroup group)
        {
            var map = m_Settings?.Get("platformSettingOverrides");
            if (map == null || map.Kind != YKind.Map) return null;
            if (map.Get(canonical) is { Kind: YKind.Map } byName) return byName;
            if (group != BuildTargetGroup.Unknown)
            {
                string numeric = ((int)group).ToString(CultureInfo.InvariantCulture);
                if (map.Get(numeric) is { Kind: YKind.Map } byId) return byId;
            }
            return null;
        }

        bool ContainsOverrideCore(string canonical, BuildTargetGroup group) =>
            FindPlatformOverride(canonical, group) != null;

        AudioImporterSampleSettings GetOverrideCore(string canonical, BuildTargetGroup group)
        {
            if (FindPlatformOverride(canonical, group) is { } found)
                return ReadSampleSettings(found);
            return AdjustDefaultForPlatform(group, ReadSampleSettings(MetaSettings.Find(m_Settings, "defaultSettings")));
        }

        bool SetOverrideCore(string canonical, BuildTargetGroup group, AudioImporterSampleSettings settings)
        {
            if (!IsSupportedSampleSettings(group, settings)) return false;
            var map = m_Settings?.Get("platformSettingOverrides");
            if (map == null || map.Kind != YKind.Map)
            {
                map = new YNode { Kind = YKind.Map, Keys = Array.Empty<string>(), Values = Array.Empty<YNode>() };
                MetaSettings.SetNode(m_Settings, "platformSettingOverrides", map);
            }
            if (group != BuildTargetGroup.Unknown)
                MetaSettings.RemoveKey(map, ((int)group).ToString(CultureInfo.InvariantCulture));
            MetaSettings.SetNode(map, canonical, MakeOverrideNode(settings));
            Changed();
            return true;
        }

        bool ClearOverrideCore(string canonical, BuildTargetGroup group)
        {
            var map = m_Settings?.Get("platformSettingOverrides");
            if (map == null || map.Kind != YKind.Map) return false;
            bool removed = MetaSettings.RemoveKey(map, canonical);
            if (group != BuildTargetGroup.Unknown)
                removed |= MetaSettings.RemoveKey(map, ((int)group).ToString(CultureInfo.InvariantCulture));
            if (removed) Changed();
            return removed;
        }

        [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
        public bool ContainsSampleSettingsOverride(string platform)
        {
            CheckImporterState(nameof(ContainsSampleSettingsOverride));
            if (!Measured(nameof(ContainsSampleSettingsOverride))) return default;
            if (!ValidatePlatform(platform, "AudioImporter.ContainsSampleSettingsOverride", out var canonical, out var group))
                return false;
            return ContainsOverrideCore(canonical, group);
        }

        [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
        public bool ContainsSampleSettingsOverride(BuildTargetGroup platformGroup)
        {
            CheckImporterState(nameof(ContainsSampleSettingsOverride));
            if (!Measured(nameof(ContainsSampleSettingsOverride))) return default;
            if (!ValidateGroup(platformGroup, "AudioImporter.ContainsSampleSettingsOverride", out var canonical))
                return false;
            return ContainsOverrideCore(canonical, platformGroup);
        }

        [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
        internal bool Internal_ContainsSampleSettingsOverride(string platform)
        {
            CheckImporterState(nameof(Internal_ContainsSampleSettingsOverride));
            if (!Measured(nameof(Internal_ContainsSampleSettingsOverride))) return default;
            return TryResolvePlatform(platform, out var canonical, out var group) && ContainsOverrideCore(canonical, group);
        }

        [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
        public AudioImporterSampleSettings GetOverrideSampleSettings(string platform)
        {
            CheckImporterState(nameof(GetOverrideSampleSettings));
            if (!Measured(nameof(GetOverrideSampleSettings))) return default;
            if (!ValidatePlatform(platform, "AudioImporter.GetOverrideSampleSettings", out var canonical, out var group))
                return ReadSampleSettings(MetaSettings.Find(m_Settings, "defaultSettings"));
            return GetOverrideCore(canonical, group);
        }

        [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
        public AudioImporterSampleSettings GetOverrideSampleSettings(BuildTargetGroup platformGroup)
        {
            CheckImporterState(nameof(GetOverrideSampleSettings));
            if (!Measured(nameof(GetOverrideSampleSettings))) return default;
            if (!ValidateGroup(platformGroup, "AudioImporter.GetOverrideSampleSettings", out var canonical))
                return ReadSampleSettings(MetaSettings.Find(m_Settings, "defaultSettings"));
            return GetOverrideCore(canonical, platformGroup);
        }

        [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
        internal AudioImporterSampleSettings Internal_GetOverrideSampleSettings(string platform)
        {
            CheckImporterState(nameof(Internal_GetOverrideSampleSettings));
            if (!Measured(nameof(Internal_GetOverrideSampleSettings))) return default;
            if (!TryResolvePlatform(platform, out var canonical, out var group))
                return ReadSampleSettings(MetaSettings.Find(m_Settings, "defaultSettings"));
            return GetOverrideCore(canonical, group);
        }

        [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
        public bool SetOverrideSampleSettings(string platform, AudioImporterSampleSettings settings)
        {
            CheckImporterState(nameof(SetOverrideSampleSettings));
            if (!Measured(nameof(SetOverrideSampleSettings))) return default;
            if (!ValidatePlatform(platform, "AudioImporter.SetOverrideSampleSettings", out var canonical, out var group))
                return false;
            return SetOverrideCore(canonical, group, settings);
        }

        [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
        public bool SetOverrideSampleSettings(BuildTargetGroup platformGroup, AudioImporterSampleSettings settings)
        {
            CheckImporterState(nameof(SetOverrideSampleSettings));
            if (!Measured(nameof(SetOverrideSampleSettings))) return default;
            if (!ValidateGroup(platformGroup, "AudioImporter.SetOverrideSampleSettings", out var canonical))
                return false;
            return SetOverrideCore(canonical, platformGroup, settings);
        }

        [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
        internal bool Internal_SetOverrideSampleSettings(string platform, AudioImporterSampleSettings settings)
        {
            CheckImporterState(nameof(Internal_SetOverrideSampleSettings));
            if (!Measured(nameof(Internal_SetOverrideSampleSettings))) return default;
            return TryResolvePlatform(platform, out var canonical, out var group) && SetOverrideCore(canonical, group, settings);
        }

        [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
        public bool ClearSampleSettingOverride(string platform)
        {
            CheckImporterState(nameof(ClearSampleSettingOverride));
            if (!Measured(nameof(ClearSampleSettingOverride))) return default;
            if (!ValidatePlatform(platform, "AudioImporter.ClearSampleSettingOverride", out var canonical, out var group))
                return false;
            return ClearOverrideCore(canonical, group);
        }

        [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
        public bool ClearSampleSettingOverride(BuildTargetGroup platformGroup)
        {
            CheckImporterState(nameof(ClearSampleSettingOverride));
            if (!Measured(nameof(ClearSampleSettingOverride))) return default;
            if (!ValidateGroup(platformGroup, "AudioImporter.ClearSampleSettingOverride", out var canonical))
                return false;
            return ClearOverrideCore(canonical, platformGroup);
        }

        [Unbound.ImplementedIn(Compat.ModelAudioImportersFamily)]
        internal bool Internal_ClearSampleSettingOverride(string platformGroup)
        {
            CheckImporterState(nameof(Internal_ClearSampleSettingOverride));
            if (!Measured(nameof(Internal_ClearSampleSettingOverride))) return default;
            return TryResolvePlatform(platformGroup, out var canonical, out var group) && ClearOverrideCore(canonical, group);
        }
    }

    public enum ModelImporterMaterialImportMode
    {
        [Tooltip("Do not import materials")] None = 0,
        [InspectorName("Standard (Legacy)")] [Tooltip("Use the standard Material import method.")] ImportStandard = 1,
        [InspectorName("Import via MaterialDescription")] [Tooltip("Use AssetPostprocessor.OnPreprocessMaterialDescription.")] ImportViaMaterialDescription = 2,
        [global::System.Obsolete("Use ImportStandard (UnityUpgradable) -> ImportStandard")] LegacyImport = 1,
        [global::System.Obsolete("Use ImportViaMaterialDescription (UnityUpgradable) -> ImportViaMaterialDescription")] Import = 2,
    }

    public enum ModelImporterAnimationType
    {
        None = 0,
        Legacy = 1,
        Generic = 2,
        Human = 3,
    }

    public enum ModelImporterMeshCompression
    {
        Off = 0,
        Low = 1,
        Medium = 2,
        High = 3,
    }

    public enum ModelImporterNormals
    {
        Import = 0,
        Calculate = 1,
        None = 2,
    }

    [global::System.Flags]
    public enum MeshOptimizationFlags
    {
        PolygonOrder = 1,
        VertexOrder = 2,
        Everything = -1,
    }

    public enum ModelImporterAnimationCompression
    {
        Off = 0,
        KeyframeReduction = 1,
        KeyframeReductionAndCompression = 2,
        Optimal = 3,
    }

    public enum ModelImporterAvatarSetup
    {
        NoAvatar = 0,
        [Tooltip("Create an Avatar based on the model from this file.")] CreateFromThisModel = 1,
        [InspectorName("Copy From Other Avatar")] [Tooltip("Copy an Avatar from another file to import muscle clip. No avatar will be created.")] CopyFromOther = 2,
    }

    public enum ModelImporterGenerateAnimations
    {
        None = 0,
        GenerateAnimations = 4,
        InRoot = 3,
        InOriginalRoots = 1,
        InNodes = 2,
    }

    public enum ModelImporterHumanoidOversampling
    {
        X1 = 1,
        X2 = 2,
        X4 = 4,
        X8 = 8,
    }

    public enum ModelImporterIndexFormat
    {
        Auto = 0,
        [InspectorName("16 bits")] UInt16 = 1,
        [InspectorName("32 bits")] UInt32 = 2,
    }

    public enum ModelImporterMaterialLocation
    {
        [InspectorName("Use External Materials (Legacy)")] [Tooltip("Use external materials if found in the project.")] External = 0,
        [InspectorName("Use Embedded Materials")] [Tooltip("Embed the material inside the imported asset.")] InPrefab = 1,
    }

    public enum ModelImporterMaterialName
    {
        BasedOnTextureName = 0,
        BasedOnMaterialName = 1,
        BasedOnModelNameAndMaterialName = 2,
        [global::System.Obsolete("You should use ModelImporterMaterialName.BasedOnTextureName instead, because it it less complicated and behaves in more consistent way.")] BasedOnTextureName_Or_ModelNameAndMaterialName = 3,
    }

    public enum ModelImporterMaterialSearch
    {
        Local = 0,
        RecursiveUp = 1,
        Everywhere = 2,
    }

    public enum ModelImporterNormalCalculationMode
    {
        [InspectorName("Unweighted (Legacy)")] Unweighted_Legacy = 0,
        Unweighted = 1,
        AreaWeighted = 2,
        AngleWeighted = 3,
        AreaAndAngleWeighted = 4,
    }

    public enum ModelImporterNormalSmoothingSource
    {
        PreferSmoothingGroups = 0,
        FromSmoothingGroups = 1,
        FromAngle = 2,
        None = 3,
    }

    public enum ModelImporterSecondaryUVMarginMethod
    {
        Manual = 0,
        Calculate = 1,
    }

    public enum ModelImporterSkinWeights
    {
        Standard = 0,
        Custom = 1,
    }

    public enum ModelImporterTangentSpaceMode
    {
        [global::System.Obsolete("Use ModelImporterNormals.Import instead")] Import = 0,
        [global::System.Obsolete("Use ModelImporterNormals.Calculate instead")] Calculate = 1,
        [global::System.Obsolete("Use ModelImporterNormals.None instead")] None = 2,
    }

    public enum ModelImporterTangents
    {
        Import = 0,
        CalculateLegacy = 1,
        CalculateLegacyWithSplitTangents = 4,
        [InspectorName("Calculate Mikktspace")] CalculateMikk = 3,
        None = 2,
    }

    public enum AudioSampleRateSetting
    {
        PreserveSampleRate = 0,
        OptimizeSampleRate = 1,
        OverrideSampleRate = 2,
    }

    [global::System.Serializable]
    public partial struct AudioImporterSampleSettings
    {
        public AudioClipLoadType loadType;
        public AudioSampleRateSetting sampleRateSetting;
        public uint sampleRateOverride;
        public AudioCompressionFormat compressionFormat;
        public float quality;
        public int conversionMode;
        public bool preloadAudioData;
    }
}
